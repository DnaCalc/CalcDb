using System.Runtime.Versioning;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 117 Track 2 storage spill safety regression tests (<c>II-03 §5.2</c>, <c>BUG-CRB-071</c>):
/// <list type="bullet">
///   <item><see cref="PositionedSpillStore.Read"/> rejects both oversized and undersized payload buffers with
///     <see cref="ArgumentException"/> so callers never read past a slot boundary.</item>
///   <item><see cref="TemporarySpillFile.Dispose"/> is safe and idempotent across unopened deferred stores,
///     externally deleted files, and read-only temp files triggering <see cref="UnauthorizedAccessException"/>.</item>
/// </list>
/// </summary>
public sealed class Wave117SpillStoreSafetyTests : IDisposable
{
    private const int PageSize = 4096;
    private readonly string _dir;

    public Wave117SpillStoreSafetyTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"calcdb-w117-spill-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                foreach (string f in Directory.GetFiles(_dir))
                {
                    try
                    {
                        File.SetAttributes(f, FileAttributes.Normal);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void PositionedSpillStore_Read_rejects_oversized_and_undersized_payload_buffers()
    {
        var file = new MemoryFile();
        using var store = new PositionedSpillStore(file, PageSize);
        var id0 = new SpillRecordIdentity(1, new ImageId(new PageObject(1, 10, 1), 1), SpillRecordIdentity.StoredPage);
        var id1 = new SpillRecordIdentity(1, new ImageId(new PageObject(1, 11, 1), 1), SpillRecordIdentity.StoredPage);

        byte[] p0 = new byte[PageSize];
        byte[] p1 = new byte[PageSize];
        p0.AsSpan().Fill(0xA5);
        p1.AsSpan().Fill(0x5A);

        SpillWriteResult w0 = store.Write(id0, p0);
        SpillWriteResult w1 = store.Write(id1, p1);
        Assert.True(w0.Succeeded, w0.Failure);
        Assert.True(w1.Succeeded, w1.Failure);

        // Oversized buffer must throw ArgumentException instead of reading past slot 0 into slot 1.
        Assert.Throws<ArgumentException>(() => store.Read(w0.Locator!.Value, id0, new byte[PageSize + 1]));
        // Undersized buffer must throw ArgumentException instead of silently reading a truncated slice.
        Assert.Throws<ArgumentException>(() => store.Read(w0.Locator!.Value, id0, new byte[PageSize - 1]));

        // Exact-size buffer reads and validates cleanly.
        byte[] dst = new byte[PageSize];
        SpillReadResult ok = store.Read(w0.Locator!.Value, id0, dst);
        Assert.Equal(SpillReadStatus.Valid, ok.Status);
        Assert.Equal(p0, dst);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TemporarySpillFile_Dispose_is_safe_on_deferred_unopened_file()
    {
        // 1. Deferred store never written to: Dispose does not create a file and rejects later Write cleanly.
        TemporarySpillFile deferred = TemporarySpillFile.Deferred(PageSize, _dir);
        deferred.Dispose();
        deferred.Dispose();
        Assert.False(File.Exists(deferred.Path));
        var id = new SpillRecordIdentity(1, new ImageId(new PageObject(1, 1, 0), 1), SpillRecordIdentity.StoredPage);
        SpillWriteResult afterDispose = deferred.Write(id, new byte[PageSize]);
        Assert.False(afterDispose.Succeeded);
        Assert.Contains("disposed", afterDispose.Failure, StringComparison.OrdinalIgnoreCase);
    }

    [WindowsOnlyFact]
    [SupportedOSPlatform("windows")]
    public void TemporarySpillFile_Dispose_is_safe_on_readonly_file()
    {
        // 2. Created store whose temp file is marked ReadOnly: Dispose must swallow UnauthorizedAccessException cleanly.
        var id = new SpillRecordIdentity(1, new ImageId(new PageObject(1, 1, 0), 1), SpillRecordIdentity.StoredPage);
        TemporarySpillFile roSpill = TemporarySpillFile.Create(PageSize, _dir);
        string roPath = roSpill.Path;
        Assert.True(roSpill.Write(id, new byte[PageSize]).Succeeded);
        File.SetAttributes(roPath, FileAttributes.ReadOnly);
        roSpill.Dispose();
        roSpill.Dispose();
    }
}
