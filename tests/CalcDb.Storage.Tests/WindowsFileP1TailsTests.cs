using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CalcDb.Storage.Windows;
using Microsoft.Win32.SafeHandles;

namespace CalcDb.Storage.Tests;

/// <summary>
/// P1 tails for W-03/positioned-native (v5sb) and W-03/read-cache (kncn):
/// Unlock admission ref-counting, genuinely pending Win32 OVERLAPPED I/O (T-PAGER-07),
/// and native partial-I/O failure / short-read / short-write through WindowsFile, FilePageSource, and PageCache (T-PAGER-13).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsFileP1TailsTests : IDisposable
{
    private const int PageSize = 4096;
    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w03-tails-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string NewFile(string name, int bytes)
    {
        string path = Path.Combine(_dir, name);
        byte[] content = new byte[bytes];
        for (int i = 0; i < bytes; i++)
        {
            content[i] = (byte)((i * 37) + 11);
        }
        File.WriteAllBytes(path, content);
        return path;
    }

    private static WindowsFile OpenOk(string path, Admission admission)
    {
        OpenResult r = WindowsFile.Open(path, admission);
        Assert.True(r.Succeeded, $"open failed with {r.NativeError}");
        return r.File!;
    }

    private static (NamedPipeServerStream Server, WindowsFile Client, SafeFileHandle ClientHandle) OpenOverlappedPipePair()
    {
        string pipeName = $"calcdb-w03-t07-{Guid.NewGuid():N}";
        string pipePath = $@"\\.\pipe\{pipeName}";
        var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 8192,
            outBufferSize: 8192);
        Task connectTask = server.WaitForConnectionAsync();

        SafeFileHandle clientHandle = WindowsFile.CreateOverlappedHandleForTest(pipePath);
        connectTask.GetAwaiter().GetResult();
        WindowsFile client = WindowsFile.FromOverlappedHandle(clientHandle, pipePath, Admission.Exclusive);
        return (server, client, clientHandle);
    }

    [WindowsOnlyFact]
    public async Task Unlock_participates_in_admission_and_drains_cleanly_on_Dispose()
    {
        string path = NewFile("unlock-admit.bin", PageSize);
        using (WindowsFile file = OpenOk(path, Admission.SharedReadWrite))
        {
            LockReceipt grant = file.Lock(64, 16, exclusive: true, failImmediately: true);
            Assert.Equal(LockOutcome.Granted, grant.Outcome);
            Assert.True(file.Unlock(grant));
            Assert.Equal(0, file.OutstandingCount);

            // Dispose once; post-Dispose Unlock refuses cleanly via Admit() and sets ERROR_INVALID_HANDLE (6) without throwing ObjectDisposedException.
            file.Dispose();
            Assert.True(file.IsClosing);
            Assert.False(file.Unlock(grant));
            Assert.Equal(6, Marshal.GetLastPInvokeError());
            Assert.Equal(0, file.OutstandingCount);
        }

        // Concurrent Lock/Unlock loop racing Dispose must settle every admitted Unlock before handle disposal.
        for (int round = 0; round < 20; round++)
        {
            WindowsFile raceFile = OpenOk(path, Admission.SharedReadWrite);
            using var started = new ManualResetEventSlim();
            Task worker = Task.Factory.StartNew(() =>
            {
                started.Set();
                for (int i = 0; i < 200; i++)
                {
                    LockReceipt r = raceFile.Lock((ulong)(i % 8) * 16, 8, exclusive: true, failImmediately: true);
                    if (r.Outcome != LockOutcome.Granted)
                    {
                        break;
                    }
                    _ = raceFile.Unlock(r);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
            raceFile.Dispose();
            await worker.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, raceFile.OutstandingCount);
        }
    }

    [WindowsOnlyFact]
    public async Task T_PAGER_07_pending_overlapped_read_completes_when_peer_writes_and_recycles_slot()
    {
        (NamedPipeServerStream server, WindowsFile client, _) = OpenOverlappedPipePair();
        using (server)
        using (client)
        {
            using var pendingSeen = new ManualResetEventSlim();
            client.OnIoPending = _ => pendingSeen.Set();

            byte[] readBuf1 = new byte[PageSize];
            Task<TransferReceipt> readTask1 = Task.Factory.StartNew(
                () => client.ReadAt(0, readBuf1),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(pendingSeen.Wait(TimeSpan.FromSeconds(30)), "Expected ReadFile on empty overlapped pipe to return ERROR_IO_PENDING.");
            Assert.Equal(1, client.OutstandingCount);
            Assert.False(readTask1.IsCompleted);

            byte[] payload1 = Enumerable.Range(0, PageSize).Select(i => (byte)((i * 13) + 3)).ToArray();
            await server.WriteAsync(payload1);

            TransferReceipt r1 = await readTask1.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(TransferStatus.Complete, r1.Status);
            Assert.Equal((ulong)PageSize, r1.BackendReportedCount);
            Assert.Equal((ulong)PageSize, r1.ProvenPrefixBytes);
            Assert.Null(r1.NativeError);
            Assert.Equal(1UL, r1.RequestGeneration);
            Assert.Equal(payload1, readBuf1);
            Assert.Equal(0, client.OutstandingCount);

            // Second pending read reuses the settled RequestSlot and advances its generation.
            pendingSeen.Reset();
            byte[] readBuf2 = new byte[PageSize];
            Task<TransferReceipt> readTask2 = Task.Factory.StartNew(
                () => client.ReadAt(PageSize, readBuf2),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(pendingSeen.Wait(TimeSpan.FromSeconds(30)), "Expected second ReadFile on empty pipe to return ERROR_IO_PENDING.");

            byte[] payload2 = Enumerable.Range(0, PageSize).Select(i => (byte)((i * 29) + 7)).ToArray();
            await server.WriteAsync(payload2);

            TransferReceipt r2 = await readTask2.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(TransferStatus.Complete, r2.Status);
            Assert.Equal((ulong)PageSize, r2.ProvenPrefixBytes);
            Assert.Equal(2UL, r2.RequestGeneration);
            Assert.NotEqual(r1.RequestId, r2.RequestId);
            Assert.Equal(payload2, readBuf2);
            Assert.Equal(0, client.OutstandingCount);
        }
    }

    [WindowsOnlyFact]
    public async Task T_PAGER_07_pending_overlapped_read_cancelled_via_CancelIoEx_settles_with_995_and_slot_survives()
    {
        (NamedPipeServerStream server, WindowsFile client, _) = OpenOverlappedPipePair();
        using (server)
        using (client)
        {
            using var pendingSeen = new ManualResetEventSlim();
            client.OnIoPending = _ => pendingSeen.Set();

            using var cts = new CancellationTokenSource();
            byte[] buf = new byte[PageSize];
            Task<TransferReceipt> cancelledTask = Task.Factory.StartNew(
                () => client.ReadAt(0, buf, cts.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(pendingSeen.Wait(TimeSpan.FromSeconds(30)));
            Assert.Equal(1, client.OutstandingCount);

            cts.Cancel();

            TransferReceipt cancelled = await cancelledTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(TransferStatus.Cancelled, cancelled.Status);
            Assert.Equal(995, cancelled.NativeError); // ERROR_OPERATION_ABORTED
            Assert.Equal(0UL, cancelled.ProvenPrefixBytes);
            Assert.Null(cancelled.PossibleEffect);
            Assert.Equal(1UL, cancelled.RequestGeneration);
            Assert.Equal(0, client.OutstandingCount);

            // Cancelled request's slot is returned cleanly and serves a subsequent transfer.
            pendingSeen.Reset();
            byte[] nextBuf = new byte[64];
            Task<TransferReceipt> nextTask = Task.Factory.StartNew(
                () => client.ReadAt(0, nextBuf),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(pendingSeen.Wait(TimeSpan.FromSeconds(30)));

            byte[] expected = Enumerable.Range(0, 64).Select(i => (byte)(i + 1)).ToArray();
            await server.WriteAsync(expected);

            TransferReceipt next = await nextTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(TransferStatus.Complete, next.Status);
            Assert.Equal(64UL, next.ProvenPrefixBytes);
            Assert.Equal(2UL, next.RequestGeneration);
            Assert.Equal(expected, nextBuf);
        }
    }

    [WindowsOnlyFact]
    public async Task T_PAGER_07_pending_overlapped_read_cancellation_loses_when_peer_completes_first()
    {
        (NamedPipeServerStream server, WindowsFile client, _) = OpenOverlappedPipePair();
        using (server)
        using (client)
        {
            // Case A: peer completes a genuinely pending read, then Cancel is triggered before/during settlement.
            using var pendingSeen = new ManualResetEventSlim();
            client.OnIoPending = _ => pendingSeen.Set();

            using var cts = new CancellationTokenSource();
            byte[] buf = new byte[256];
            Task<TransferReceipt> readTask = Task.Factory.StartNew(
                () => client.ReadAt(0, buf, cts.Token),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(pendingSeen.Wait(TimeSpan.FromSeconds(30)));

            byte[] expected = Enumerable.Range(0, 256).Select(i => (byte)(255 - i)).ToArray();
            await server.WriteAsync(expected);
            await server.FlushAsync();
            cts.Cancel();

            TransferReceipt receipt = await readTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(TransferStatus.Complete, receipt.Status);
            Assert.Equal(256UL, receipt.ProvenPrefixBytes);
            Assert.Equal(expected, buf);

            // Case B: ready data in the pipe with an already-cancelled token invokes CancelIoEx synchronously before GetOverlappedResult,
            // and still completes with full bytes because the immediate ReadFile already won.
            byte[] readyExpected = Enumerable.Range(0, 128).Select(i => (byte)(i ^ 0x33)).ToArray();
            await server.WriteAsync(readyExpected);
            using var preCancelled = new CancellationTokenSource();
            preCancelled.Cancel();
            byte[] readyBuf = new byte[128];
            TransferReceipt readyReceipt = client.ReadAt(0, readyBuf, preCancelled.Token);
            Assert.Equal(TransferStatus.Complete, readyReceipt.Status);
            Assert.Equal(128UL, readyReceipt.ProvenPrefixBytes);
            Assert.Equal(readyExpected, readyBuf);
        }
    }

    [WindowsOnlyFact]
    public async Task T_PAGER_07_dispose_while_pending_waits_for_settlement_and_refuses_new_submissions()
    {
        // Case A: Dispose waits until peer completes the in-flight pending request.
        {
            (NamedPipeServerStream server, WindowsFile client, SafeFileHandle rawHandle) = OpenOverlappedPipePair();
            using (server)
            {
                using var pendingSeen = new ManualResetEventSlim();
                client.OnIoPending = _ => pendingSeen.Set();

                byte[] buf = new byte[512];
                Task<TransferReceipt> pendingRead = Task.Factory.StartNew(
                    () => client.ReadAt(0, buf),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                Assert.True(pendingSeen.Wait(TimeSpan.FromSeconds(30)));

                Task disposeTask = Task.Factory.StartNew(
                    () => client.Dispose(),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                Assert.True(SpinWait.SpinUntil(() => client.IsClosing, TimeSpan.FromSeconds(30)));
                Assert.False(disposeTask.IsCompleted);
                Assert.False(rawHandle.IsClosed);

                // New submissions while Dispose is draining are refused immediately with ERROR_INVALID_HANDLE (6).
                TransferReceipt rejected = client.ReadAt(0, new byte[64]);
                Assert.Equal(TransferStatus.Failed, rejected.Status);
                Assert.Equal(6, rejected.NativeError);
                Assert.Equal(0UL, rejected.ProvenPrefixBytes);

                byte[] payload = Enumerable.Range(0, 512).Select(i => (byte)(i ^ 0x5A)).ToArray();
                await server.WriteAsync(payload);

                TransferReceipt settled = await pendingRead.WaitAsync(TimeSpan.FromSeconds(30));
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(30));

                Assert.Equal(TransferStatus.Complete, settled.Status);
                Assert.Equal(512UL, settled.ProvenPrefixBytes);
                Assert.Equal(payload, buf);
                Assert.True(rawHandle.IsClosed);
                Assert.Equal(0, client.OutstandingCount);
            }
        }

        // Case B: Dispose waits until CancelIoEx settles the in-flight pending request.
        {
            (NamedPipeServerStream server, WindowsFile client, SafeFileHandle rawHandle) = OpenOverlappedPipePair();
            using (server)
            {
                using var pendingSeen = new ManualResetEventSlim();
                client.OnIoPending = _ => pendingSeen.Set();

                using var cts = new CancellationTokenSource();
                byte[] buf = new byte[512];
                Task<TransferReceipt> pendingRead = Task.Factory.StartNew(
                    () => client.ReadAt(0, buf, cts.Token),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                Assert.True(pendingSeen.Wait(TimeSpan.FromSeconds(30)));

                Task disposeTask = Task.Factory.StartNew(
                    () => client.Dispose(),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                Assert.True(SpinWait.SpinUntil(() => client.IsClosing, TimeSpan.FromSeconds(30)));
                Assert.False(disposeTask.IsCompleted);

                cts.Cancel();

                TransferReceipt settled = await pendingRead.WaitAsync(TimeSpan.FromSeconds(30));
                await disposeTask.WaitAsync(TimeSpan.FromSeconds(30));

                Assert.Equal(TransferStatus.Cancelled, settled.Status);
                Assert.Equal(995, settled.NativeError);
                Assert.True(rawHandle.IsClosed);
                Assert.Equal(0, client.OutstandingCount);
            }
        }
    }

    [WindowsOnlyFact]
    public void T_PAGER_13_short_read_at_EOF_preserves_progress_and_refuses_cache_publication()
    {
        // Real truncated disk file: page 0 is complete (4096 bytes), page 1 has only 1536 bytes before EOF.
        string path = NewFile("truncated.bin", PageSize + 1536);
        using WindowsFile file = OpenOk(path, Admission.ReaderOnly);

        byte[] page1Buf = new byte[PageSize];
        TransferReceipt shortRead = file.ReadAt(PageSize, page1Buf);
        Assert.Equal(TransferStatus.Complete, shortRead.Status);
        Assert.Equal(1536UL, shortRead.BackendReportedCount);
        Assert.Equal(1536UL, shortRead.ProvenPrefixBytes);
        Assert.Null(shortRead.NativeError);

        TransferReceipt atEof = file.ReadAt(PageSize + 1536, page1Buf.AsMemory(1536));
        Assert.Equal(TransferStatus.EndOfFile, atEof.Status);
        Assert.Equal(0UL, atEof.BackendReportedCount);
        Assert.Equal(0UL, atEof.ProvenPrefixBytes);
        Assert.Equal(38, atEof.NativeError); // ERROR_HANDLE_EOF

        // ReadFullPage refuses to publish a short page and preserves the exact 1536-byte count + ERROR_HANDLE_EOF.
        var receipts = new List<TransferReceipt>();
        PageReadResult full = PageReads.ReadFullPage(file, new ByteRange(PageSize, 2 * PageSize), new byte[PageSize], receipts);
        Assert.Equal(PageReadOutcome.Truncated, full.Outcome);
        Assert.Equal(1536UL, full.BytesReceived);
        Assert.Equal(2, full.Transfers);
        Assert.Equal(TransferStatus.EndOfFile, full.LastReceipt!.Status);
        Assert.Equal(38, full.LastReceipt.NativeError);

        // FilePageSource + PageCache: page 0 loads cleanly, page 1 is refused and never cached.
        var cache = new PageCache(new FilePageSource(file, PageSize, 16, 16UL * PageSize), file.Incarnation, PageSize, 4);
        PinResult p0 = cache.Pin(0);
        Assert.True(p0.Succeeded);
        p0.Pin!.Dispose();
        PinResult p1 = cache.Pin(1);
        Assert.False(p1.Succeeded);
        Assert.Equal(PinFailureKind.LoadFailed, p1.Failure);
        Assert.Equal(1, cache.Counters.LoadFailures);
        Conservation.Settled(cache);
    }

    [WindowsOnlyFact]
    public void T_PAGER_13_concurrent_shrink_race_refuses_torn_page_into_PageCache()
    {
        // Real WindowsFile shrink race between GetExtent() and ReadFullPage: FilePageSource refuses torn page into PageCache.
        string shrinkPath = NewFile("shrink-race.bin", 2 * PageSize);
        using WindowsFile reader = OpenOk(shrinkPath, Admission.SharedReadWrite);
        using WindowsFile shrinker = OpenOk(shrinkPath, Admission.SharedReadWrite);

        var raceFile = new ShrinkBeforePageRead(reader, shrinker, PageSize + 1536);
        var cache = new PageCache(new FilePageSource(raceFile, PageSize, 16, 16UL * PageSize), reader.Incarnation, PageSize, 4);
        PinResult p1 = cache.Pin(1);
        Assert.False(p1.Succeeded);
        Assert.Equal(PinFailureKind.LoadFailed, p1.Failure);
        Assert.Equal(1, cache.Counters.LoadFailures);
        // Retry still fails; no partial/zero-filled frame was published into the cache.
        PinResult p1Again = cache.Pin(1);
        Assert.False(p1Again.Succeeded);
        Assert.Equal(PinFailureKind.LoadFailed, p1Again.Failure);
        Conservation.Settled(cache);
    }

    [WindowsOnlyFact]
    public async Task T_PAGER_13_partial_pipe_read_and_write_failure_preserve_progress_and_possible_effect()
    {
        // Real WindowsFile partial read (1536 bytes) then ERROR_BROKEN_PIPE (109) failure through FilePageSource / PageCache.
        (NamedPipeServerStream server, WindowsFile pipeClient, _) = OpenOverlappedPipePair();
        using (pipeClient)
        {
            using var pendingSeen = new ManualResetEventSlim();
            pipeClient.OnIoPending = _ => pendingSeen.Set();

            var pipeSourceFile = new ReportedExtentWrapper(pipeClient, PageSize);
            var cache = new PageCache(new FilePageSource(pipeSourceFile, PageSize, 16, 16UL * PageSize), pipeClient.Incarnation, PageSize, 4);
            Task<PinResult> pinTask = Task.Factory.StartNew(
                () => cache.Pin(0),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            Assert.True(pendingSeen.Wait(TimeSpan.FromSeconds(30)), "Expected initial pipe ReadAt to pend.");

            byte[] partial = Enumerable.Range(0, 1536).Select(i => (byte)(i & 0xFF)).ToArray();
            await server.WriteAsync(partial).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            // Give the first ReadAt a moment to consume the 1536 bytes and pend on the remaining 2560,
            // or close immediately so the second ReadAt fails with ERROR_BROKEN_PIPE (109).
            Assert.True(SpinWait.SpinUntil(() => !pipeSourceFile.CapturedReceipts.IsEmpty, TimeSpan.FromSeconds(30)));
            server.Dispose();

            PinResult p0 = await pinTask.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(p0.Succeeded);
            Assert.Equal(PinFailureKind.LoadFailed, p0.Failure);
            Assert.Equal(1, cache.Counters.LoadFailures);
            TransferReceipt[] receipts = pipeSourceFile.CapturedReceipts.ToArray();
            Assert.Equal(2, receipts.Length);
            Assert.Equal(TransferStatus.Complete, receipts[0].Status);
            Assert.Equal(1536UL, receipts[0].BackendReportedCount);
            Assert.Equal(1536UL, receipts[0].ProvenPrefixBytes);
            Assert.Equal(TransferStatus.Failed, receipts[1].Status);
            Assert.Equal(0UL, receipts[1].BackendReportedCount);
            Assert.Equal(0UL, receipts[1].ProvenPrefixBytes);
            Assert.Equal(109, receipts[1].NativeError); // ERROR_BROKEN_PIPE
            Conservation.Settled(cache);

            // Writing to the disconnected pipe produces Failed with zero proven bytes and full Attempted as PossibleEffect.
            var writeAttempt = new ByteRange(0, PageSize);
            TransferReceipt writeFail = pipeClient.WriteAt(0, new byte[PageSize]);
            Assert.Equal(TransferStatus.Failed, writeFail.Status);
            Assert.Equal(0UL, writeFail.ProvenPrefixBytes);
            Assert.Equal(writeAttempt, writeFail.PossibleEffect);
            Assert.NotNull(writeFail.NativeError);
        }
    }

    private sealed class ShrinkBeforePageRead(WindowsFile reader, WindowsFile shrinker, ulong targetExtent) : IPositionedFile
    {
        private bool _shrank;

        public ulong Incarnation => reader.Incarnation;

        public FileIdentity Identity => reader.Identity;

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            if (!_shrank)
            {
                _shrank = true;
                Assert.True(shrinker.SetExtent(targetExtent).Succeeded);
            }
            return reader.ReadAt(offset, buffer, cancellation);
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
            reader.WriteAt(offset, buffer, cancellation);

        public FileOperationResult Flush() => reader.Flush();

        public ulong GetExtent() => reader.GetExtent();

        public FileOperationResult SetExtent(ulong extent) => reader.SetExtent(extent);

        public void Dispose()
        {
        }
    }

    private sealed class ReportedExtentWrapper(WindowsFile inner, ulong reportedExtent) : IPositionedFile
    {
        public ConcurrentQueue<TransferReceipt> CapturedReceipts { get; } = new();

        public ulong Incarnation => inner.Incarnation;

        public FileIdentity Identity => inner.Identity;

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            TransferReceipt r = inner.ReadAt(offset, buffer, cancellation);
            CapturedReceipts.Enqueue(r);
            return r;
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default) =>
            inner.WriteAt(offset, buffer, cancellation);

        public FileOperationResult Flush() => inner.Flush();

        public ulong GetExtent() => reportedExtent;

        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);

        public void Dispose()
        {
        }
    }
}
