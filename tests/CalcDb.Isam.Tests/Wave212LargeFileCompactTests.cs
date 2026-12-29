using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Catalog.Repair;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using Microsoft.Win32.SafeHandles;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 212 Track 1 (<c>W-13/large-file-compact</c>, Book v1.2 Extension Addendum <c>A-04</c> §§3.2, 6.4, 7–9;
/// <c>P1</c>, <c>P6</c>, <c>P7</c>, <c>P10</c>, <c>P14</c>, <c>O4</c>, <c>T-LARGE-09</c>, <c>T-LARGE-10</c>,
/// <c>T-LARGE-12</c>, <c>T-LARGE-17</c>, plus <c>SchemaWriter</c> negative <c>MSysObjects.Id</c> reuse from
/// <c>evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb</c> <c>86a16034a8.a1</c>).
/// </summary>
public sealed class Wave212LargeFileCompactTests : IDisposable
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTime = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Unspecified);
    private static readonly ulong FixedDateBits = (ulong)BitConverter.DoubleToInt64Bits(FixedTime.ToOADate());
    private const uint FsctlSetSparse = 0x000900C4;

    private readonly string _tempDir;

    public Wave212LargeFileCompactTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CalcDb_W212_Isam_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private string TempPath(string name) => Path.Combine(_tempDir, name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    private static byte[] SynthesizeTestImage(FileFormat format, string? password = null, bool largeFileMode = false)
    {
        if (format == FileFormat.Jet4)
        {
            return NewDatabaseSynthesizer.SynthesizeImage(
                NewDatabaseRequest.Jet4MdbGeneral(FixedTime) with { Password = password, LargeFileMode = largeFileMode },
                D);
        }
        if (format == FileFormat.Ace2010)
        {
            return NewDatabaseSynthesizer.SynthesizeImage(
                new NewDatabaseRequest(
                    FileFormat.Ace2010,
                    NewDatabaseRequest.GeneralSort,
                    NewDatabaseRequest.WesternCodePage,
                    FixedDateBits,
                    Password: password,
                    LargeFileMode: largeFileMode),
                D);
        }
        // Synthesize Ace2007 (or Ace2010 when Agile-encrypted) and stamp modern Page 0 version byte for Ace2016/Ace2019 fixtures.
        byte[] img = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(FixedTime) with { Password = password, LargeFileMode = largeFileMode },
            D);
        if (format == FileFormat.Ace2016)
        {
            img[D.Header.Version.Offset] = 0x05;
        }
        else if (format == FileFormat.Ace2019)
        {
            img[D.Header.Version.Offset] = 0x06;
        }
        return img;
    }

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static unsafe NativeVariant Bstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    /// <summary>
    /// Real OS sparse <see cref="IPositionedFile"/> backed by <see cref="RandomAccess"/> (taking &lt; 3 MiB on NTFS
    /// even for a 40 GiB logical extent, and cleaning up in <see cref="Dispose"/>).
    /// </summary>
    private static void WriteDataPage(Span<byte> page, uint owner, IReadOnlyList<byte[]> rows)
    {
        const int SlotTableStart = 14;
        page.Clear();
        page[D.DataPage.Kind.Offset] = 0x01;
        page[D.DataPage.Kind.Offset + 1] = 0x01;
        D.DataPage.Owner.Write(page, owner);
        int cursor = D.PageSize;
        D.DataPage.RowCount.Write(page, (ushort)rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            byte[] row = rows[i];
            cursor -= row.Length;
            row.CopyTo(page.Slice(cursor, row.Length));
            int slotOff = SlotTableStart + (i * 2);
            BinaryPrimitives.WriteUInt16LittleEndian(page.Slice(slotOff, 2), (ushort)cursor);
        }
        int freeBytes = cursor - (SlotTableStart + (rows.Count * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(page.Slice(2, 2), (ushort)freeBytes);
    }

    private sealed class OsSparsePositionedFile : IPositionedFile, IPageSource
    {
        private readonly SafeFileHandle _handle;
        private ulong _requestSeq;

        public OsSparsePositionedFile(string path, bool createSparse)
        {
            Path = path;
            FileMode mode = createSparse ? FileMode.Create : FileMode.Open;
            _handle = File.OpenHandle(path, mode, FileAccess.ReadWrite, FileShare.None, FileOptions.RandomAccess);
            if (createSparse && OperatingSystem.IsWindows())
            {
                _ = DeviceIoControl(_handle, FsctlSetSparse, 0, 0, 0, 0, out _, 0);
            }
            Identity = new FileIdentity("SPARSE-TEST", System.IO.Path.GetFileName(path), "OsSparse");
        }

        public string Path { get; }
        public ulong Incarnation => 1;
        public FileIdentity Identity { get; }

        public ulong GetExtent() => (ulong)RandomAccess.GetLength(_handle);

        public FileOperationResult SetExtent(ulong bytes)
        {
            RandomAccess.SetLength(_handle, checked((long)bytes));
            return FileOperationResult.Ok("SetExtent");
        }

        public FileOperationResult Flush()
        {
            RandomAccess.FlushToDisk(_handle);
            return FileOperationResult.Ok("Flush");
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong reqId = ++_requestSeq;
            int read = RandomAccess.Read(_handle, buffer.Span, checked((long)offset));
            TransferStatus status = read == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile;
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = reqId,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = status,
                BackendReportedCount = (ulong)read,
                ProvenPrefixBytes = (ulong)read,
            };
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong reqId = ++_requestSeq;
            RandomAccess.Write(_handle, buffer.Span, checked((long)offset));
            return new TransferReceipt
            {
                FileIncarnation = Incarnation,
                RequestId = reqId,
                RequestGeneration = 1,
                Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                Status = TransferStatus.Complete,
                BackendReportedCount = (ulong)buffer.Length,
                ProvenPrefixBytes = (ulong)buffer.Length,
            };
        }

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken cancellation)
        {
            TransferReceipt r = ReadAt(image.Page.PageNumber * (ulong)D.PageSize, frame, cancellation);
            return r.Status == TransferStatus.Complete && r.ProvenPrefixBytes == (ulong)frame.Length
                ? PageLoad.Complete
                : new PageLoad(false, $"sparse read failed at page {image.Page.PageNumber}: {r.Status}");
        }

        public void Dispose() => _handle.Dispose();
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        private readonly IPositionedFile _targetFile;
        private readonly MemoryDatabaseFile _rawFile;
        private readonly EncryptedDatabaseFile? _encFile;
        private readonly bool _exclusive;

        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public EncryptedDatabaseFile? EncryptedFile => _encFile;

        public MemorySession(byte[] startBytes, IFormatPageCipher? cipher = null, bool exclusive = true)
        {
            _exclusive = exclusive;
            _rawFile = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            if (cipher is not null)
            {
                _encFile = new EncryptedDatabaseFile(_rawFile, _rawFile, D.PageSize, cipher);
                _targetFile = _encFile;
                Cache = new PageCache(_encFile, _encFile.Incarnation, D.PageSize, 512);
            }
            else
            {
                _targetFile = _rawFile;
                Cache = new PageCache(_rawFile, _rawFile.Incarnation, D.PageSize, 512);
            }
            Pages = _rawFile.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Clock = static () => TimeSpan.Zero,
            };
        }

        public bool IsExclusiveSession(PageCache cache) => _exclusive;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return _targetFile;
        }

        public void SyncExtent() => Pages = Math.Max(Pages, Math.Max(_rawFile.PageCount, Cache.KnownExtentPages));

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            SyncExtent();
        }

        public SchemaWriter Writer()
        {
            SyncExtent();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public (TableDefinition Table, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name)
        {
            SyncExtent();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            CatalogEntry entry = cat.Entries.Single(e =>
                string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
            TableDefSegmentView seg = TableDefSegmentView.Open((uint)entry.Id, page =>
            {
                using PagePin pin = Cache.Pin(page).Pin!;
                return pin.Bytes.ToArray();
            }, D, 32, out string? segFail)!;
            Assert.Null(segFail);
            TableDefinition raw = TableDefDecoder.Decode(seg, (uint)entry.Id, D, out string? decFail)!;
            Assert.Null(decFail);
            PropertyBlob? props = entry.Properties is { Length: > 0 } rawProps ? PropertyBlob.Read(rawProps, out _) : null;
            var binder = new ExpressionRuleBinder(new ExpressionContext(
                7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
            MutationSemantics sem = MutationSemantics.Compile(name, raw, props, binder, D.IndexDescriptor);
            var footprints = new TableFootprints(Cache, D, raw, Pages);
            var probe = new StoredUniqueProbe(Cache, D, raw, Pages);
            var ctx = new TableEditContext(sem, probe, 7177, hasRelationships: false, footprints: footprints);
            return (raw, ctx, sem);
        }

        public byte[] Snapshot() => _rawFile.Snapshot();

        public void Dispose()
        {
            Workspace.Dispose();
            _encFile?.Dispose();
            _rawFile.Dispose();
        }
    }

    private sealed class RecordingScratchFile(bool failOnWrite = false) : IPositionedFile
    {
        private readonly MemoryDatabaseFile _inner = new([], D.PageSize);
        private int _writeCalls;

        public bool WasDisposed { get; private set; }
        public List<byte[]> WrittenBuffers { get; } = [];
        public ulong Incarnation => _inner.Incarnation;
        public FileIdentity Identity => _inner.Identity;
        public ulong GetExtent() => _inner.GetExtent();
        public FileOperationResult SetExtent(ulong bytes) => _inner.SetExtent(bytes);
        public FileOperationResult Flush() => _inner.Flush();
        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            _inner.ReadAt(offset, buffer, cancellation);

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            _writeCalls++;
            WrittenBuffers.Add(buffer.ToArray());
            if (failOnWrite)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = (ulong)_writeCalls,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, offset + (ulong)buffer.Length),
                    Status = TransferStatus.Failed,
                    BackendReportedCount = 0,
                    ProvenPrefixBytes = 0,
                    NativeError = 112,
                };
            }
            return _inner.WriteAt(offset, buffer, cancellation);
        }

        public void Dispose()
        {
            WasDisposed = true;
            _inner.Dispose();
        }
    }

    private static TableDefinition DecodeTableDefFromCache(PageCache cache, uint tdefPage)
    {
        TableDefSegmentView seg = TableDefSegmentView.Open(tdefPage, page =>
        {
            using PagePin pin = cache.Pin(page).Pin!;
            return pin.Bytes.ToArray();
        }, D, 32, out string? segFail)!;
        Assert.Null(segFail);
        TableDefinition def = TableDefDecoder.Decode(seg, tdefPage, D, out string? decFail)!;
        Assert.Null(decFail);
        return def;
    }

    /// <summary>
    /// Builds a clean, spec-valid <c>40 GiB</c> (<c>10,485,760</c> pages) OS sparse <see cref="LargeFileState.LargeActive"/>
    /// ACCDB on disk with live rows placed near <c>2 GiB</c> (page <c>524,300</c>), <c>32 GiB</c> (page <c>8,388,610</c>),
    /// and <c>39 GiB</c> (page <c>10,223,620</c>), <c>Type 0x01</c> UsageMaps containing sparse <c>bmpPageNum == 0</c>
    /// zero-holes, a secondary index <c>IX_Tag</c>, and a multi-chunk chained LVAL Memo (&gt; 5 KiB).
    /// </summary>
    private static (string Path, string ExpectedLongMemo) BuildSparse40GiBLargeActiveAccdb(
        string path,
        FileFormat format = FileFormat.Ace2007,
        bool sealPage0 = true,
        bool corruptSecondaryIndex = false)
    {
        const uint VirtualPageCount = 10_485_760u; // 40 GiB
        const uint PageNear2GiB = 524_300u;        // block 16
        const uint PageNear32GiB = 8_388_610u;     // block 256
        const uint PageNear39GiB = 10_223_620u;    // block 312
        int pagesPerBlock = (D.PageSize - D.Map.BitmapPageBodyOffset) * 8; // 32,736

        byte[] seed = SynthesizeTestImage(format, largeFileMode: true);
        string longMemo = string.Concat(Enumerable.Repeat("LARGE-SPARSE-MEMO-CHUNK-", 220)); // 5,280 chars (> 10 KiB UTF-16)
        byte[] baseImg;
        using (var session = new MemorySession(seed))
        {
            SchemaOutcome ct = session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(
                    "BigItems",
                    [
                        new NewField("Id", NewFieldType.Long, Required: true),
                        new NewField("Tag", NewFieldType.Text, Size: 50),
                        new NewField("Notes", NewFieldType.Memo),
                    ],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_BigItems", ["Id"], PrimaryKey: true)]),
                FixedDateBits, FixedDateBits);
            Assert.True(ct.Succeeded, ct.Refused?.Message ?? ct.Refused?.NotWritten);
            session.Close();

            SchemaOutcome ci = session.Writer().CreateIndex(
                session.Workspace,
                new CreateIndexRequest("BigItems", new NewIndex("IX_Tag", ["Tag"], PrimaryKey: false, Unique: false), SchemaRoute.Sql),
                FixedDateBits);
            Assert.True(ci.Succeeded, ci.Refused?.Message ?? ci.Refused?.NotWritten);
            session.Close();

            (TableDefinition def0, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("BigItems");
            using (sem)
            using (var cursor = TableCursor.Open(session.Cache, D, def0, session.Pages, 1, out _)!)
            {
                var frame = new EditFrame(ctx, cursor, session.Workspace);
                var ownedCleanup = new List<OwnedVariant>();
                try
                {
                    (int Id, string Tag, string Notes)[] seedRows =
                    [
                        (10, "Near-2GiB", "Row at 2 GiB"),
                        (20, "Near-32GiB", longMemo),
                        (30, "Near-39GiB", "Row at 39 GiB"),
                    ];
                    foreach ((int id, string tag, string notes) in seedRows)
                    {
                        Assert.True(frame.AddNew().Succeeded);
                        Assert.True(frame.Assign(def0.Columns[0], I4(id)).Succeeded);
                        Assert.True(frame.Assign(def0.Columns[1], Bstr(tag, ownedCleanup)).Succeeded);
                        Assert.True(frame.Assign(def0.Columns[2], Bstr(notes, ownedCleanup)).Succeeded);
                        Assert.True(frame.Update().Succeeded);
                    }
                }
                finally
                {
                    foreach (OwnedVariant ov in ownedCleanup)
                    {
                        ov.Dispose();
                    }
                }
            }
            session.Close();
            baseImg = session.Snapshot();
        }

        uint basePageCount = (uint)(baseImg.Length / D.PageSize);
        using var baseMem = new MemoryDatabaseFile(baseImg, D.PageSize);
        var baseCache = new PageCache(baseMem, baseMem.Incarnation, D.PageSize, 256);
        CatalogSnapshot baseSnap = CatalogBootstrap.Open(baseCache, D, basePageCount, out _, readProperties: false)!;
        CatalogEntry entry = baseSnap.LocalTables(D).Single(t => t.Name == "BigItems");
        TableDefinition def = DecodeTableDefFromCache(baseCache, (uint)entry.Id);

        var rawRows = new List<byte[]>();
        uint origDataPage = 0;
        foreach (RowView rv in RowResolver.Scan(new PageSource(baseCache), D, def, basePageCount, []))
        {
            using (rv)
            {
                origDataPage = rv.Root.Page;
                rawRows.Add(rv.Body.ToArray());
            }
        }
        Assert.Equal(3, rawRows.Count);
        Assert.True(origDataPage > 0);

        using var sparse = new OsSparsePositionedFile(path, createSparse: true);
        sparse.SetExtent((ulong)VirtualPageCount * (ulong)D.PageSize);

        var pages = new Dictionary<uint, byte[]>();
        for (uint p = 0; p < basePageCount; p++)
        {
            pages[p] = baseImg.AsSpan((int)(p * D.PageSize), D.PageSize).ToArray();
        }

        // Build 3 fresh data pages at PageNear2GiB, PageNear32GiB, PageNear39GiB — 1 row each (slot 0).
        uint[] targetDataPages = [PageNear2GiB, PageNear32GiB, PageNear39GiB];
        for (int i = 0; i < 3; i++)
        {
            byte[] dp = new byte[D.PageSize];
            WriteDataPage(dp, def.FirstPage, [rawRows[i]]);
            pages[targetDataPages[i]] = dp;
        }

        // Allocate 3 Type-0x05 bitmap pages for BigItems's Type-0x01 OwnedMap (blocks 16, 256, 312; all others = 0 sparse holes!).
        uint nextAlloc = basePageCount;
        uint bmpData16 = nextAlloc++;
        uint bmpData256 = nextAlloc++;
        uint bmpData312 = nextAlloc++;

        byte[] MakeOwnedBitmapPage(uint memberPage)
        {
            byte[] bmp = new byte[D.PageSize];
            bmp[0] = 0x05;
            bmp[1] = 0x01;
            int bit = (int)(memberPage % (uint)pagesPerBlock);
            bmp[D.Map.BitmapPageBodyOffset + (bit >> 3)] |= (byte)(1 << (bit & 7));
            return bmp;
        }

        pages[bmpData16] = MakeOwnedBitmapPage(PageNear2GiB);
        pages[bmpData256] = MakeOwnedBitmapPage(PageNear32GiB);
        pages[bmpData312] = MakeOwnedBitmapPage(PageNear39GiB);

        // Relocate BigItems OwnedMap to a dedicated D-LARGE-5 owner=0 map page with a Type-0x01 map of 313 pointers.
        uint dedicatedOwnedMapPage = nextAlloc++;
        int ptrCount = (int)(PageNear39GiB / (uint)pagesPerBlock) + 1;
        byte[] type1Owned = new byte[1 + (ptrCount * 4)];
        type1Owned[0] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(type1Owned.AsSpan(1 + (16 * 4)), bmpData16);
        BinaryPrimitives.WriteUInt32LittleEndian(type1Owned.AsSpan(1 + (256 * 4)), bmpData256);
        BinaryPrimitives.WriteUInt32LittleEndian(type1Owned.AsSpan(1 + (312 * 4)), bmpData312);
        byte[] mapPageBytes = new byte[D.PageSize];
        WriteDataPage(mapPageBytes, owner: 0, [type1Owned]);
        pages[dedicatedOwnedMapPage] = mapPageBytes;

        // Point BigItems TableDef.OwnedMap (offset 55..58) to (dedicatedOwnedMapPage, slot 0).
        new RowLocator(dedicatedOwnedMapPage, 0).Encode(pages[def.FirstPage].AsSpan(D.TableDef.OwnedMap.Offset, 4));
        byte[] oldMapPage = pages[def.OwnedMap.Page];
        SlotView oldFreeSlot = DataPages.CheckedSlot(oldMapPage, def.FreeMap.Row, D, out _)!.Value;
        oldMapPage.AsSpan(oldFreeSlot.Start, oldFreeSlot.Length).Clear();
        new DataPageDeleteDelta(def.OwnedMap.Row, D).Apply(oldMapPage);

        // Update BigItems's 2 index leaf pages (PK_BigItems & IX_Tag) so their RowLocators point to the 3 high pages.
        foreach (PhysicalIndex phys in def.PhysicalIndexes)
        {
            byte[] leaf = pages[phys.RootPage];
            if (corruptSecondaryIndex && phys.Number == 1)
            {
                leaf[0] = 0xFF;
                continue;
            }
            byte origHi = (byte)((origDataPage >> 16) & 0xFF);
            byte origMid = (byte)((origDataPage >> 8) & 0xFF);
            byte origLo = (byte)(origDataPage & 0xFF);
            for (int off = 27; off + 3 < D.PageSize; off++)
            {
                if (leaf[off] == origHi && leaf[off + 1] == origMid && leaf[off + 2] == origLo && leaf[off + 3] < 3)
                {
                    byte srcSlot = leaf[off + 3];
                    uint dstPg = targetDataPages[srcSlot];
                    leaf[off] = (byte)((dstPg >> 16) & 0xFF);
                    leaf[off + 1] = (byte)((dstPg >> 8) & 0xFF);
                    leaf[off + 2] = (byte)(dstPg & 0xFF);
                    leaf[off + 3] = 0;
                    off += 3;
                }
            }
        }

        // Remove origDataPage (now freed in GlobalMap).
        pages.Remove(origDataPage);

        // Build complete Page 1 GlobalMap covering all 10,485,760 pages (321 bitmap pages = 1.28 MiB)!
        int totalGlobalBlocks = (int)((VirtualPageCount + (uint)pagesPerBlock - 1u) / (uint)pagesPerBlock);
        uint[] globalBmpPages = new uint[totalGlobalBlocks];
        for (int b = 0; b < totalGlobalBlocks; b++)
        {
            globalBmpPages[b] = nextAlloc++;
        }

        var allocatedSet = new HashSet<uint>(pages.Keys);
        foreach (uint gb in globalBmpPages)
        {
            allocatedSet.Add(gb);
        }

        for (int b = 0; b < totalGlobalBlocks; b++)
        {
            byte[] bmp = new byte[D.PageSize];
            bmp[0] = 0x05;
            bmp[1] = 0x01;
            uint blockStart = (uint)b * (uint)pagesPerBlock;
            uint blockEnd = Math.Min(VirtualPageCount, blockStart + (uint)pagesPerBlock);
            int bitCount = (int)(blockEnd - blockStart);
            int fullBytes = bitCount >> 3;
            bmp.AsSpan(D.Map.BitmapPageBodyOffset, fullBytes).Fill(0xFF);
            int remBits = bitCount & 7;
            if (remBits > 0)
            {
                bmp[D.Map.BitmapPageBodyOffset + fullBytes] = (byte)((1 << remBits) - 1);
            }
            for (uint pg = blockStart; pg < blockEnd; pg++)
            {
                if (allocatedSet.Contains(pg))
                {
                    int bit = (int)(pg - blockStart);
                    bmp[D.Map.BitmapPageBodyOffset + (bit >> 3)] &= (byte)~(1 << (bit & 7));
                }
            }
            pages[globalBmpPages[b]] = bmp;
        }

        byte[] globalMapRow = new byte[1 + (totalGlobalBlocks * 4)];
        globalMapRow[0] = 0x01;
        for (int b = 0; b < totalGlobalBlocks; b++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(globalMapRow.AsSpan(1 + (b * 4)), globalBmpPages[b]);
        }
        byte[] page1 = new byte[D.PageSize];
        WriteDataPage(page1, owner: 1, [globalMapRow]);
        pages[1] = page1;

        if (sealPage0)
        {
            pages[0][D.Header.Version.Offset] |= LargeFileMode.LargeSealBit;
        }

        foreach ((uint pg, byte[] data) in pages)
        {
            TransferReceipt w = sparse.WriteAt((ulong)pg * (ulong)D.PageSize, data);
            Assert.Equal(TransferStatus.Complete, w.Status);
        }
        sparse.Flush();
        return (path, longMemo);
    }

    private static List<(int Id, string Tag, string Notes)> ReadBigItemsRows(IPositionedFile file, IPageSource pageSource)
    {
        uint pageCount = checked((uint)(file.GetExtent() / (ulong)D.PageSize));
        var cache = new PageCache(pageSource, file.Incarnation, D.PageSize, 512);
        var source = new PageSource(cache);
        CatalogSnapshot snap = CatalogBootstrap.Open(cache, D, pageCount, out CatalogFailure? fail, readProperties: false)!;
        Assert.Null(fail);
        CatalogEntry entry = snap.LocalTables(D).Single(t => t.Name == "BigItems");
        TableDefinition def = DecodeTableDefFromCache(cache, (uint)entry.Id);

        ColumnDescriptor cId = def.Columns.Single(c => c.Name == "Id");
        ColumnDescriptor cTag = def.Columns.Single(c => c.Name == "Tag");
        ColumnDescriptor cNotes = def.Columns.Single(c => c.Name == "Notes");

        var rows = new List<(int, string, string)>();
        var scanFailures = new List<TraversalFailure>();
        foreach (RowView rv in RowResolver.Scan(source, D, def, pageCount, scanFailures))
        {
            using (rv)
            {
                int id = (int)FieldDecoder.Read(rv, def, cId, source, D).Integer;
                string tag = FieldDecoder.Read(rv, def, cTag, source, D).Text!;
                string notes = FieldDecoder.Read(rv, def, cNotes, source, D).Text!;
                rows.Add((id, tag, notes));
            }
        }
        Assert.Empty(scanFailures);
        rows.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return rows;
    }

    // -------------------------------------------------------------------------
    // 1. T-LARGE-09: Streaming CompactFile on 40 GiB OS sparse LargeActive ACCDB
    // -------------------------------------------------------------------------

    [Fact]
    public void T_LARGE_09_CompactFile_40GiB_sparse_LargeActive_Disable_downconverts_to_Standard_and_Preserve_to_LargeCapable()
    {
        (string srcPath, string expectedMemo) = BuildSparse40GiBLargeActiveAccdb(TempPath("sparse40g.accdb"));
        Assert.Equal(40L * 1024 * 1024 * 1024, new FileInfo(srcPath).Length);

        using (var srcRo = new OsSparsePositionedFile(srcPath, createSparse: false))
        {
            // (a) DamageClassifier.AuditFile accepts 40 GiB sparse LargeActive ACCDB with 0 findings (T-LARGE-12).
            DamageAuditReport audit = DamageClassifier.AuditFile(srcRo);
            Assert.False(audit.IsUnrecoverable);
            Assert.False(audit.HasAnyDamage, string.Join("; ", audit.Entries.Select(e => e.DefectEvidence)));
            Assert.Empty(audit.Entries);

            // (b) CompactFile(..., Disable) -> Standard (<= 524,287 pages, 0x80 cleared, CalcDbLargeFile stripped).
            string dstDisablePath = TempPath("compacted-standard.accdb");
            using (var dstDisable = new OsSparsePositionedFile(dstDisablePath, createSparse: true))
            {
                CompactFileResult disableRes = DatabaseCompactor.CompactFile(
                    srcRo,
                    dstDisable,
                    new CompactRequest(FileFormat.Ace2007, TargetLargeFileMode: TargetLargeFileMode.Disable),
                    descriptor: D);
                Assert.True(disableRes.Succeeded, $"{disableRes.FailureKind}: {disableRes.Detail}");
                Assert.Equal(LargeFileState.Standard, disableRes.ResultingState);
                Assert.True(disableRes.FinalPageCount <= LargeFileMode.StandardMaxPages);
                Assert.True(disableRes.FinalPageCount < 128u);

                byte[] p0 = new byte[D.PageSize];
                Assert.Equal(TransferStatus.Complete, dstDisable.ReadAt(0, p0).Status);
                Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(p0, out FileProfile? prof, D));
                Assert.False(prof!.IsLargeFileSealed);
                Assert.Equal(FileFormat.Ace2007, prof.Format);

                uint dstPages = checked((uint)(dstDisable.GetExtent() / (ulong)D.PageSize));
                var dstCache = new PageCache(dstDisable, dstDisable.Incarnation, D.PageSize, 128);
                Assert.True(LargeFileProperty.TryRead(dstCache, D, dstPages, out bool? propVal, out string? propFail), propFail);
                Assert.Null(propVal);

                DamageAuditReport dstAudit = DamageClassifier.AuditFile(dstDisable);
                Assert.Empty(dstAudit.Entries);
                List<(int Id, string Tag, string Notes)> rows = ReadBigItemsRows(dstDisable, dstDisable);
                Assert.Equal(3, rows.Count);
                Assert.Equal((10, "Near-2GiB", "Row at 2 GiB"), rows[0]);
                Assert.Equal((20, "Near-32GiB", expectedMemo), rows[1]);
                Assert.Equal((30, "Near-39GiB", "Row at 39 GiB"), rows[2]);
            }

            // (c) CompactFile(..., Preserve) -> auto-downgrades LargeActive -> LargeCapable (0x80 cleared, CalcDbLargeFile=True).
            string dstPreservePath = TempPath("compacted-preserve.accdb");
            using (var dstPreserve = new OsSparsePositionedFile(dstPreservePath, createSparse: true))
            {
                CompactFileResult preserveRes = DatabaseCompactor.CompactFile(
                    srcRo,
                    dstPreserve,
                    new CompactRequest(FileFormat.Ace2007, TargetLargeFileMode: TargetLargeFileMode.Preserve),
                    descriptor: D);
                Assert.True(preserveRes.Succeeded, $"{preserveRes.FailureKind}: {preserveRes.Detail}");
                Assert.Equal(LargeFileState.LargeCapable, preserveRes.ResultingState);
                Assert.True(preserveRes.FinalPageCount <= LargeFileMode.StandardMaxPages);

                byte[] p0 = new byte[D.PageSize];
                Assert.Equal(TransferStatus.Complete, dstPreserve.ReadAt(0, p0).Status);
                Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(p0, out FileProfile? prof, D));
                Assert.False(prof!.IsLargeFileSealed);

                uint dstPages = checked((uint)(dstPreserve.GetExtent() / (ulong)D.PageSize));
                var dstCache = new PageCache(dstPreserve, dstPreserve.Incarnation, D.PageSize, 128);
                Assert.True(LargeFileProperty.TryRead(dstCache, D, dstPages, out bool? propVal, out _));
                Assert.True(propVal);
                Assert.Empty(DamageClassifier.AuditFile(dstPreserve).Entries);
                Assert.Equal(3, ReadBigItemsRows(dstPreserve, dstPreserve).Count);
            }

            // (d) P7 live-page disk-space preflight: 10 MiB available succeeds on 40 GiB sparse file; 4 KiB fails InsufficientSpace!
            using (var dstP7Ok = new MemoryDatabaseFile([], D.PageSize))
            {
                CompactFileResult p7Ok = DatabaseCompactor.CompactFile(
                    srcRo,
                    dstP7Ok,
                    new CompactRequest(
                        FileFormat.Ace2007,
                        TargetLargeFileMode: TargetLargeFileMode.Disable,
                        AvailableDestinationBytes: 10L * 1024 * 1024),
                    descriptor: D);
                Assert.True(p7Ok.Succeeded, p7Ok.Detail);
                Assert.True(p7Ok.EstimatedLiveBytes < 10L * 1024 * 1024);
            }
            using (var dstP7Fail = new MemoryDatabaseFile([], D.PageSize))
            {
                CompactFileResult p7Fail = DatabaseCompactor.CompactFile(
                    srcRo,
                    dstP7Fail,
                    new CompactRequest(
                        FileFormat.Ace2007,
                        TargetLargeFileMode: TargetLargeFileMode.Disable,
                        AvailableDestinationBytes: 4096L),
                    descriptor: D);
                Assert.False(p7Fail.Succeeded);
                Assert.Equal(CompactFailureKind.InsufficientSpace, p7Fail.FailureKind);
            }
        }
    }

    [Fact]
    public void T_LARGE_09_CompactFile_Enable_on_Standard_ACCDB_refuses_Jet4_MDB_and_preserves_Ace2016_Ace2019()
    {
        // (a) Standard Ace2007 -> Enable -> LargeCapable.
        byte[] stdImg = SynthesizeTestImage(FileFormat.Ace2007);
        using (var src = new MemoryDatabaseFile(stdImg, D.PageSize))
        using (var dst = new MemoryDatabaseFile([], D.PageSize))
        {
            CompactFileResult res = DatabaseCompactor.CompactFile(
                src, dst, new CompactRequest(FileFormat.Ace2007, TargetLargeFileMode: TargetLargeFileMode.Enable), descriptor: D);
            Assert.True(res.Succeeded, res.Detail);
            Assert.Equal(LargeFileState.LargeCapable, res.ResultingState);
        }

        // (b) Jet 4 MDB refuses TargetLargeFileMode.Enable (A-04 D-LARGE-1).
        byte[] mdbImg = SynthesizeTestImage(FileFormat.Jet4);
        using (var src = new MemoryDatabaseFile(mdbImg, D.PageSize))
        using (var dst = new MemoryDatabaseFile([], D.PageSize))
        {
            CompactFileResult res = DatabaseCompactor.CompactFile(
                src, dst, new CompactRequest(FileFormat.Jet4, TargetLargeFileMode: TargetLargeFileMode.Enable), descriptor: D);
            Assert.False(res.Succeeded);
            Assert.Equal(CompactFailureKind.InvalidArgument, res.FailureKind);
        }

        // (c) Ace2016 & Ace2019 plaintext AND Agile-encrypted preserve format version across CompactFile!
        foreach (FileFormat fmt in new[] { FileFormat.Ace2016, FileFormat.Ace2019 })
        {
            byte[] plainImg = SynthesizeTestImage(fmt, largeFileMode: true);
            using (var src = new MemoryDatabaseFile(plainImg, D.PageSize))
            using (var dst = new MemoryDatabaseFile([], D.PageSize))
            {
                CompactFileResult res = DatabaseCompactor.CompactFile(
                    src, dst, new CompactRequest(fmt, TargetLargeFileMode: TargetLargeFileMode.Preserve), descriptor: D);
                Assert.True(res.Succeeded, $"{fmt} plain: {res.Detail}");
                Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(dst.Snapshot().AsSpan(0, D.PageSize), out FileProfile? prof, D));
                Assert.Equal(fmt, prof!.Format);
                Assert.Empty(DamageClassifier.AuditFile(dst).Entries);
            }

            byte[] encImg = SynthesizeTestImage(fmt, password: "pw212", largeFileMode: true);
            using (var src = new MemoryDatabaseFile(encImg, D.PageSize))
            using (var dst = new MemoryDatabaseFile([], D.PageSize))
            {
                CompactFileResult res = DatabaseCompactor.CompactFile(
                    src,
                    dst,
                    new CompactRequest(fmt, SourcePassword: "pw212", TargetPassword: "pw212", TargetLargeFileMode: TargetLargeFileMode.Preserve),
                    descriptor: D);
                Assert.True(res.Succeeded, $"{fmt} enc: {res.Detail}");
                byte[] outImg = dst.Snapshot();
                Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(outImg.AsSpan(0, D.PageSize), out FileProfile? prof, D));
                Assert.Equal(fmt, prof!.Format);
                Assert.True(DatabaseProtection.TryAuthenticate(outImg.AsSpan(0, D.PageSize), "pw212", out _, out _, out string? authFail, D), authFail);
            }
        }
    }

    [Fact]
    public void T_LARGE_09_P14_encrypted_external_sort_spill_leaks_zero_plaintext_and_cleans_up_on_success_and_failure()
    {
        // Build an Agile-encrypted ACCDB with 180 indexed rows carrying unmistakable sentinel strings.
        byte[] seed = SynthesizeTestImage(FileFormat.Ace2016, password: "topsecret");
        Assert.True(DatabaseProtection.TryAuthenticate(seed.AsSpan(0, D.PageSize), "topsecret", out _, out IFormatPageCipher? cipher, out string? seedAuthFail, D), seedAuthFail);
        byte[] encSourceBytes;
        using (var session = new MemorySession(seed, cipher))
        {
            Assert.True(session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest(
                    "Secrets",
                    [
                        new NewField("Id", NewFieldType.Long, Required: true),
                        new NewField("Token", NewFieldType.Text, Size: 60),
                    ],
                    SchemaRoute.Sql,
                    Indexes: [new NewIndex("PK_Secrets", ["Id"], PrimaryKey: true)]),
                FixedDateBits, FixedDateBits).Succeeded);
            session.Close();

            Assert.True(session.Writer().CreateIndex(
                session.Workspace,
                new CreateIndexRequest("Secrets", new NewIndex("IX_Token", ["Token"], PrimaryKey: false, Unique: false), SchemaRoute.Sql),
                FixedDateBits).Succeeded);
            session.Close();

            (TableDefinition tbl, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("Secrets");
            using (sem)
            using (var cursor = TableCursor.Open(session.Cache, D, tbl, session.Pages, 1, out _)!)
            {
                var frame = new EditFrame(ctx, cursor, session.Workspace);
                var cleanup = new List<OwnedVariant>();
                try
                {
                    for (int i = 180; i >= 1; i--)
                    {
                        Assert.True(frame.AddNew().Succeeded);
                        Assert.True(frame.Assign(tbl.Columns[0], I4(i)).Succeeded);
                        Assert.True(frame.Assign(tbl.Columns[1], Bstr($"SENTINEL-SECRET-KEY-{i:D4}-CONFIDENTIAL", cleanup)).Succeeded);
                        Assert.True(frame.Update().Succeeded);
                    }
                }
                finally
                {
                    foreach (OwnedVariant ov in cleanup)
                    {
                        ov.Dispose();
                    }
                }
            }
            session.Close();
            encSourceBytes = session.Snapshot();
        }

        // (a) Compact with tiny 4 KiB sort budget -> forces multiple encrypted external sort spill runs!
        var createdScratches = new List<RecordingScratchFile>();
        using (var src = new MemoryDatabaseFile(encSourceBytes, D.PageSize))
        using (var dst = new MemoryDatabaseFile([], D.PageSize))
        {
            CompactFileResult res = DatabaseCompactor.CompactFile(
                src,
                dst,
                new CompactRequest(
                    FileFormat.Ace2016,
                    SourcePassword: "topsecret",
                    TargetPassword: "topsecret",
                    SortMemoryBudgetBytes: 4096),
                scratchFactory: () =>
                {
                    var s = new RecordingScratchFile();
                    createdScratches.Add(s);
                    return s;
                },
                descriptor: D);

            Assert.True(res.Succeeded, $"{res.FailureKind}: {res.Detail}");
            Assert.True(res.ExternalSortSpillRuns >= 2, $"Expected >= 2 spill runs, got {res.ExternalSortSpillRuns}");
            Assert.NotEmpty(createdScratches);
            Assert.All(createdScratches, static s => Assert.True(s.WasDisposed));

            byte[] asciiSentinel = Encoding.ASCII.GetBytes("SENTINEL");
            byte[] utf16Sentinel = Encoding.Unicode.GetBytes("SENTINEL");
            byte[] asciiConf = Encoding.ASCII.GetBytes("CONFIDENTIAL");
            foreach (RecordingScratchFile sc in createdScratches)
            {
                Assert.NotEmpty(sc.WrittenBuffers);
                foreach (byte[] buf in sc.WrittenBuffers)
                {
                    Assert.True(buf.AsSpan().IndexOf(asciiSentinel) < 0, "Plaintext ASCII sentinel leaked to sort spill file!");
                    Assert.True(buf.AsSpan().IndexOf(utf16Sentinel) < 0, "Plaintext UTF-16 sentinel leaked to sort spill file!");
                    Assert.True(buf.AsSpan().IndexOf(asciiConf) < 0, "Plaintext CONFIDENTIAL leaked to sort spill file!");
                }
            }

            byte[] outBytes = dst.Snapshot();
            Assert.True(DatabaseProtection.TryAuthenticate(outBytes.AsSpan(0, D.PageSize), "topsecret", out _, out IFormatPageCipher? outCipher, out string? outAuthFail, D), outAuthFail);
            using var outRaw = new MemoryDatabaseFile(outBytes, D.PageSize);
            using var outEnc = new EncryptedDatabaseFile(outRaw, outRaw, D.PageSize, outCipher!);
            var outCache = new PageCache(outEnc, outEnc.Incarnation, D.PageSize, 128);
            CatalogSnapshot outSnap = CatalogBootstrap.Open(outCache, D, outRaw.PageCount, out CatalogFailure? oFail, readProperties: false)!;
            Assert.Null(oFail);
            TableDefinition outTbl = DecodeTableDefFromCache(outCache, (uint)outSnap.LocalTables(D).Single(t => t.Name == "Secrets").Id);
            Assert.Equal(180u, outTbl.RowCount);
        }

        // (b) Simulated I/O failure during scratch spill disposes/cleans up every scratch file cleanly!
        var failScratches = new List<RecordingScratchFile>();
        using (var src = new MemoryDatabaseFile(encSourceBytes, D.PageSize))
        using (var dst = new MemoryDatabaseFile([], D.PageSize))
        {
            CompactFileResult failRes = DatabaseCompactor.CompactFile(
                src,
                dst,
                new CompactRequest(
                    FileFormat.Ace2016,
                    SourcePassword: "topsecret",
                    TargetPassword: "topsecret",
                    SortMemoryBudgetBytes: 4096),
                scratchFactory: () =>
                {
                    var s = new RecordingScratchFile(failOnWrite: true);
                    failScratches.Add(s);
                    return s;
                },
                descriptor: D);

            Assert.False(failRes.Succeeded);
            Assert.NotEmpty(failScratches);
            Assert.All(failScratches, static s => Assert.True(s.WasDisposed));
        }
    }

    [Fact]
    public void T_LARGE_09_O4_multi_table_catalog_placement_and_multi_page_TableDef_compact_cleanly()
    {
        byte[] seed = SynthesizeTestImage(FileFormat.Ace2010);
        byte[] builtImg;
        using (var session = new MemorySession(seed))
        {
            for (int t = 0; t < 40; t++)
            {
                Assert.True(session.Writer().CreateTable(
                    session.Workspace,
                    new CreateTableRequest(
                        $"Tbl_{t:D2}",
                        [new NewField("Id", NewFieldType.Long, Required: true)],
                        SchemaRoute.Sql,
                        Indexes: [new NewIndex($"PK_Tbl_{t:D2}", ["Id"], PrimaryKey: true)]),
                    FixedDateBits, FixedDateBits).Succeeded);
                session.Close();
            }

            var wideCols = new List<NewField> { new("Id", NewFieldType.Long, Required: true) };
            for (int c = 1; c <= 130; c++)
            {
                wideCols.Add(new NewField($"VeryLongColumnNameNumber_{c:D3}", NewFieldType.Long));
            }
            SchemaOutcome wideRes = session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest("WideMultiPage", wideCols, SchemaRoute.Sql, Indexes: [new NewIndex("PK_Wide", ["Id"], PrimaryKey: true)]),
                FixedDateBits, FixedDateBits);
            Assert.True(wideRes.Succeeded, wideRes.Refused?.Message ?? wideRes.Refused?.NotWritten);
            session.Close();

            (TableDefinition wideDef, TableEditContext ctx, MutationSemantics sem) = session.OpenTable("WideMultiPage");
            Assert.True(wideDef.Segments.Count >= 2, $"Expected multi-page TableDef (>= 2 pages), got {wideDef.Segments.Count}");
            using (sem)
            using (var cursor = TableCursor.Open(session.Cache, D, wideDef, session.Pages, 1, out _)!)
            {
                var frame = new EditFrame(ctx, cursor, session.Workspace);
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(wideDef.Columns[0], I4(777)).Succeeded);
                Assert.True(frame.Assign(wideDef.Columns[1], I4(111)).Succeeded);
                Assert.True(frame.Assign(wideDef.Columns[130], I4(999)).Succeeded);
                Assert.True(frame.Update().Succeeded);
            }
            session.Close();
            builtImg = session.Snapshot();
        }

        using var src = new MemoryDatabaseFile(builtImg, D.PageSize);
        using var dst = new MemoryDatabaseFile([], D.PageSize);
        CompactFileResult res = DatabaseCompactor.CompactFile(
            src,
            dst,
            new CompactRequest(FileFormat.Ace2010, TargetLargeFileMode: TargetLargeFileMode.Enable),
            descriptor: D);

        Assert.True(res.Succeeded, $"{res.FailureKind}: {res.Detail}");
        Assert.Equal(LargeFileState.LargeCapable, res.ResultingState);
        Assert.Empty(DamageClassifier.AuditFile(dst).Entries);

        var dstCache = new PageCache(dst, dst.Incarnation, D.PageSize, 256);
        uint dstPages = checked((uint)(dst.GetExtent() / (ulong)D.PageSize));
        CatalogSnapshot dstSnap = CatalogBootstrap.Open(dstCache, D, dstPages, out CatalogFailure? oFail, readProperties: false)!;
        Assert.Null(oFail);
        Assert.Equal(40, dstSnap.LocalTables(D).Count(t => t.Name.StartsWith("Tbl_", StringComparison.Ordinal)));
        TableDefinition dstWide = DecodeTableDefFromCache(dstCache, (uint)dstSnap.LocalTables(D).Single(x => x.Name == "WideMultiPage").Id);
        Assert.Equal(131, dstWide.Columns.Count);
        Assert.True(dstWide.Segments.Count >= 2);
        Assert.Equal(1u, dstWide.RowCount);
    }

    // -------------------------------------------------------------------------
    // 2. T-LARGE-10: Streaming 4 MiB re-key preserves 0x80 seal & Ace2016/Ace2019
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FileFormat.Ace2016, (byte)0x85)]
    [InlineData(FileFormat.Ace2019, (byte)0x86)]
    public void T_LARGE_10_streaming_4MiB_password_rekey_preserves_0x80_seal_and_modern_version(
        FileFormat format,
        byte expectedSealedVersionByte)
    {
        byte[] seed = SynthesizeTestImage(format, password: "old-pw", largeFileMode: true);
        const int TargetPages = 1100; // > 4.4 MiB -> exercises multi-chunk 4 MiB streaming re-key!
        byte[] grown = new byte[TargetPages * D.PageSize];
        seed.CopyTo(grown, 0);
        grown[D.Header.Version.Offset] |= LargeFileMode.LargeSealBit;
        Assert.Equal(expectedSealedVersionByte, grown[D.Header.Version.Offset]);

        Assert.True(DatabaseProtection.TryAuthenticate(grown.AsSpan(0, D.PageSize), "old-pw", out _, out IFormatPageCipher? c0, out string? a0, D), a0);
        using var session = new MemorySession(grown, c0);

        // 1. Change password "old-pw" -> "new-pw" across 1,100 pages (> 4 MiB chunk boundary).
        CatalogSnapshot cat1 = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: true)!;
        NewPasswordOutcome r1 = DatabasePasswordService.ChangePassword(
            session.Cache, session.Workspace, cat1, session.Pages, D,
            readOnly: false, exclusiveSession: true, "old-pw", "new-pw", encryptedFile: session.EncryptedFile);
        Assert.True(r1.Succeeded, r1.NotModelledDetail ?? r1.ErrorDescription ?? r1.Accepted.Detail);
        session.Close();

        byte[] after1 = session.Snapshot();
        Assert.Equal(expectedSealedVersionByte, after1[D.Header.Version.Offset]);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(after1.AsSpan(0, D.PageSize), out FileProfile? p1, D));
        Assert.Equal(format, p1!.Format);
        Assert.True(p1.IsLargeFileSealed);
        Assert.True(DatabaseProtection.TryAuthenticate(after1.AsSpan(0, D.PageSize), "new-pw", out _, out _, out _, D));
        Assert.False(DatabaseProtection.TryAuthenticate(after1.AsSpan(0, D.PageSize), "old-pw", out _, out _, out _, D));

        // 2. Clear password "new-pw" -> "" (plaintext sealed, still 0x85 / 0x86!).
        CatalogSnapshot cat2 = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: true)!;
        NewPasswordOutcome r2 = DatabasePasswordService.ChangePassword(
            session.Cache, session.Workspace, cat2, session.Pages, D,
            readOnly: false, exclusiveSession: true, "new-pw", "", encryptedFile: session.EncryptedFile);
        Assert.True(r2.Succeeded, r2.NotModelledDetail ?? r2.ErrorDescription ?? r2.Accepted.Detail);
        session.Close();

        byte[] after2 = session.Snapshot();
        Assert.Equal(expectedSealedVersionByte, after2[D.Header.Version.Offset]);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(after2.AsSpan(0, D.PageSize), out FileProfile? p2, D));
        Assert.Equal(format, p2!.Format);
        Assert.True(p2.IsLargeFileSealed);

        // 3. Re-encrypt "" -> "third-pw" (still 0x85 / 0x86!).
        CatalogSnapshot cat3 = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: true)!;
        NewPasswordOutcome r3 = DatabasePasswordService.ChangePassword(
            session.Cache, session.Workspace, cat3, session.Pages, D,
            readOnly: false, exclusiveSession: true, "", "third-pw", encryptedFile: session.EncryptedFile);
        Assert.True(r3.Succeeded, r3.NotModelledDetail ?? r3.ErrorDescription ?? r3.Accepted.Detail);
        session.Close();

        byte[] after3 = session.Snapshot();
        Assert.Equal(expectedSealedVersionByte, after3[D.Header.Version.Offset]);
        Assert.True(DatabaseProtection.TryAuthenticate(after3.AsSpan(0, D.PageSize), "third-pw", out _, out _, out _, D));
    }

    // -------------------------------------------------------------------------
    // 3. T-LARGE-12: Streaming DamageClassifier & ConservativeRepairer on > 2 GiB
    // -------------------------------------------------------------------------

    [Fact]
    public void T_LARGE_12_DamageClassifier_detects_unsealed_oversized_and_Block512_tail_and_missing_property()
    {
        // (a) Unsealed oversized (Astra C1): 40 GiB sparse ACCDB without Page 0 0x80 seal.
        (string unsealedPath, _) = BuildSparse40GiBLargeActiveAccdb(TempPath("unsealed40g.accdb"), sealPage0: false);
        using (var f = new OsSparsePositionedFile(unsealedPath, createSparse: false))
        {
            DamageAuditReport rep = DamageClassifier.AuditFile(f);
            Assert.False(rep.IsUnrecoverable);
            Assert.Contains(rep.Entries, static e => e.RecoveryAction == "ReportUnsealedOversizedAccdb");
        }

        // (b) Missing CalcDbLargeFile on sealed file.
        byte[] std = SynthesizeTestImage(FileFormat.Ace2007);
        std[D.Header.Version.Offset] |= LargeFileMode.LargeSealBit;
        using (var sealedNoProp = new MemoryDatabaseFile(std, D.PageSize))
        {
            DamageAuditReport rep = DamageClassifier.AuditFile(sealedNoProp);
            Assert.Contains(rep.Entries, static e => e.RecoveryAction == "ReportMissingCalcDbLargeFileOnSealedFile");
        }

        // (c) Block 512 non-zero tail bit detection (bit 16,384 set on block 512 bitmap page).
        string tailPath = TempPath("block512-tail.accdb");
        using (var tailFile = new OsSparsePositionedFile(tailPath, createSparse: true))
        {
            byte[] seed64 = SynthesizeTestImage(FileFormat.Ace2007, largeFileMode: true);
            seed64[D.Header.Version.Offset] |= LargeFileMode.LargeSealBit;
            tailFile.SetExtent(LargeFileMode.LargeFileMaxExtentBytes);
            tailFile.WriteAt(0, seed64);

            byte[] dirtyBmp512 = new byte[D.PageSize];
            dirtyBmp512[0] = 0x05;
            dirtyBmp512[1] = 0x01;
            dirtyBmp512[D.Map.BitmapPageBodyOffset + (16_384 >> 3)] = 0x01;
            tailFile.WriteAt(50UL * (ulong)D.PageSize, dirtyBmp512);

            byte[] global513 = new byte[1 + (513 * 4)];
            global513[0] = 0x01;
            BinaryPrimitives.WriteUInt32LittleEndian(global513.AsSpan(1 + (512 * 4)), 50u);
            byte[] p1 = new byte[D.PageSize];
            WriteDataPage(p1, owner: 1, [global513]);
            tailFile.WriteAt((ulong)D.PageSize, p1);
            tailFile.Flush();

            DamageAuditReport rep = DamageClassifier.AuditFile(tailFile);
            Assert.Contains(rep.Entries, static e => e.RecoveryAction == "ReportBlock512TailBitsSet");
        }
    }

    [Fact]
    public void T_LARGE_12_ConservativeRepairer_streaming_SalvageFile_handles_40GiB_clean_and_damaged_files()
    {
        // (a) Clean 40 GiB sparse LargeActive -> SalvageFile(src, dst) -> CleanNoRepairNeeded, lossless, 0 findings!
        (string cleanPath, string expectedMemo) = BuildSparse40GiBLargeActiveAccdb(TempPath("salvage-clean-40g.accdb"));
        using (var src = new OsSparsePositionedFile(cleanPath, createSparse: false))
        using (var dst = new OsSparsePositionedFile(TempPath("salvage-clean-out.accdb"), createSparse: true))
        {
            SalvageManifest manifest = ConservativeRepairer.SalvageFile(src, dst, descriptor: D);
            Assert.Equal(RepairStatus.CleanNoRepairNeeded, manifest.Status);
            Assert.True(manifest.IsLossless);
            Assert.Empty(DamageClassifier.AuditFile(dst).Entries);
            List<(int Id, string Tag, string Notes)> rows = ReadBigItemsRows(dst, dst);
            Assert.Equal(3, rows.Count);
            Assert.Equal(expectedMemo, rows[1].Notes);
        }

        // (b) Damaged 40 GiB sparse LargeActive (corrupted secondary index leaf) -> SalvageFile(src, dst) -> SalvagedWithManifest!
        (string damagedPath, string expectedMemo2) = BuildSparse40GiBLargeActiveAccdb(
            TempPath("salvage-damaged-40g.accdb"),
            corruptSecondaryIndex: true);
        using (var src = new OsSparsePositionedFile(damagedPath, createSparse: false))
        using (var dst = new OsSparsePositionedFile(TempPath("salvage-damaged-out.accdb"), createSparse: true))
        {
            SalvageManifest manifest = ConservativeRepairer.SalvageFile(src, dst, descriptor: D);
            Assert.Equal(RepairStatus.SalvagedWithManifest, manifest.Status);
            Assert.NotEmpty(manifest.Entries);
            Assert.Empty(DamageClassifier.AuditFile(dst).Entries);
            List<(int Id, string Tag, string Notes)> rows = ReadBigItemsRows(dst, dst);
            Assert.Equal(3, rows.Count);
            Assert.Equal(expectedMemo2, rows[1].Notes);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Deliverable 5 & T-LARGE-17: SchemaWriter negative-Id reuse (86a16034a8.a1) & Large-File DROP TABLE
    // -------------------------------------------------------------------------

    [Fact]
    public void SchemaWriter_reuses_0x80000000_after_deleting_sole_relation_on_ACCDB_matching_86a16034a8_a1()
    {
        // Reproduces evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1):
        // seq 168 deletes sole relation FK_Child2_Parent (Id = 0x80000000), seq 187 appends FK_ChildT_Parent -> reuses 0x80000000!
        byte[] accdbSeed = SynthesizeTestImage(FileFormat.Ace2007);
        using (var session = new MemorySession(accdbSeed, exclusive: false))
        {
            void RunDdl(Func<SchemaWriter, SchemaOutcome> action)
            {
                SchemaOutcome res = action(session.Writer());
                Assert.True(res.Succeeded, res.ToString());
                session.Close();
            }

            RunDdl(sw => sw.CreateTable(session.Workspace, new CreateTableRequest("Parent", [new NewField("Id", NewFieldType.Long, Required: true)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_Parent", ["Id"], PrimaryKey: true)]), FixedDateBits, FixedDateBits));
            RunDdl(sw => sw.CreateTable(session.Workspace, new CreateTableRequest("Child2", [new NewField("Id", NewFieldType.Long, Required: true), new NewField("ParentId", NewFieldType.Long)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_Child2", ["Id"], PrimaryKey: true)]), FixedDateBits, FixedDateBits));
            RunDdl(sw => sw.CreateTable(session.Workspace, new CreateTableRequest("ChildT", [new NewField("Id", NewFieldType.Long, Required: true), new NewField("ParentId", NewFieldType.Long)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_ChildT", ["Id"], PrimaryKey: true)]), FixedDateBits, FixedDateBits));

            RunDdl(sw => sw.AddForeignKey(session.Workspace, new AddForeignKeyRequest("Child2", new NewForeignKey("FK_Child2_Parent", ["ParentId"], "Parent", ["Id"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits));
            // Same live session without close-commit between seq 168 Delete and seq 187 Append, matching 86a16034a8.a1!
            SchemaOutcome delRes = session.Writer().DeleteRelation(session.Workspace, new DeleteRelationRequest("FK_Child2_Parent", SchemaRoute.Dao), FixedDateBits);
            Assert.True(delRes.Succeeded, delRes.ToString());
            SchemaOutcome addRes = session.Writer().AddForeignKey(session.Workspace, new AddForeignKeyRequest("ChildT", new NewForeignKey("FK_ChildT_Parent", ["ParentId"], "Parent", ["Id"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits);
            Assert.True(addRes.Succeeded, addRes.ToString());
            session.Close();

            CatalogSnapshot finalSnap = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: false)!;
            CatalogEntry fkEntry = finalSnap.Entries.Single(e => string.Equals(e.Name, "FK_ChildT_Parent", StringComparison.Ordinal));
            Assert.Equal(unchecked((int)0x80000000), fkEntry.Id);

            using var verifyFile = new MemoryDatabaseFile(session.Snapshot(), D.PageSize);
            Assert.Empty(DamageClassifier.AuditFile(verifyFile).Entries);
        }

        // Unprobed Jet 4 MDB neighbor stays explicitly refused!
        byte[] mdbSeed = SynthesizeTestImage(FileFormat.Jet4);
        using (var mdbSession = new MemorySession(mdbSeed, exclusive: false))
        {
            void RunMdb(Func<SchemaWriter, SchemaOutcome> action)
            {
                SchemaOutcome res = action(mdbSession.Writer());
                Assert.True(res.Succeeded, res.Refused?.Message ?? res.Refused?.NotWritten);
                mdbSession.Close();
            }

            RunMdb(sw => sw.CreateTable(mdbSession.Workspace, new CreateTableRequest("Parent", [new NewField("Id", NewFieldType.Long, Required: true)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_Parent", ["Id"], PrimaryKey: true)]), FixedDateBits, FixedDateBits));
            RunMdb(sw => sw.CreateTable(mdbSession.Workspace, new CreateTableRequest("Child2", [new NewField("Id", NewFieldType.Long, Required: true), new NewField("ParentId", NewFieldType.Long)], SchemaRoute.Sql, Indexes: [new NewIndex("PK_Child2", ["Id"], PrimaryKey: true)]), FixedDateBits, FixedDateBits));
            RunMdb(sw => sw.AddForeignKey(mdbSession.Workspace, new AddForeignKeyRequest("Child2", new NewForeignKey("FK_Child2_Parent", ["ParentId"], "Parent", ["Id"]), SchemaRoute.Dao), FixedDateBits, FixedDateBits));
            RunMdb(sw => sw.DeleteRelation(mdbSession.Workspace, new DeleteRelationRequest("FK_Child2_Parent", SchemaRoute.Dao), FixedDateBits));

            SchemaOutcome mdbRefusal = mdbSession.Writer().AddForeignKey(
                mdbSession.Workspace,
                new AddForeignKeyRequest("Child2", new NewForeignKey("FK_ChildT_Parent", ["ParentId"], "Parent", ["Id"]), SchemaRoute.Dao),
                FixedDateBits, FixedDateBits);
            Assert.False(mdbRefusal.Succeeded);
            Assert.Contains("Jet 4 MDB", mdbRefusal.Refused?.NotWritten ?? string.Empty);
        }
    }

    [Fact]
    public void T_LARGE_17_SchemaWriter_DropTable_in_LargeFileMode_releases_multi_segment_TDef_Type1_FreeMap_and_relocated_maps()
    {
        byte[] seed = SynthesizeTestImage(FileFormat.Ace2007, largeFileMode: true);
        byte[] img;
        TableDefinition def;
        using (var session = new MemorySession(seed))
        {
            var cols = new List<NewField> { new("Id", NewFieldType.Long, Required: true) };
            for (int c = 1; c <= 130; c++)
            {
                cols.Add(new NewField($"DropWideColumnName_{c:D3}", NewFieldType.Long));
            }
            SchemaOutcome ct = session.Writer().CreateTable(
                session.Workspace,
                new CreateTableRequest("WideToDrop", cols, SchemaRoute.Sql, Indexes: [new NewIndex("PK_WideToDrop", ["Id"], PrimaryKey: true)]),
                FixedDateBits, FixedDateBits);
            Assert.True(ct.Succeeded, ct.Refused?.Message ?? ct.Refused?.NotWritten);
            session.Close();

            CatalogSnapshot snap = CatalogBootstrap.Open(session.Cache, D, session.Pages, out _, readProperties: false)!;
            def = DecodeTableDefFromCache(session.Cache, (uint)snap.LocalTables(D).Single(t => t.Name == "WideToDrop").Id);
            Assert.True(def.Segments.Count >= 2);
            img = session.Snapshot();
        }

        // Promote WideToDrop.FreeMap to a Type 0x01 reference UsageMap on a dedicated D-LARGE-5 owner=0 page!
        uint oldPages = (uint)(img.Length / D.PageSize);
        uint freeBmpPage = oldPages;
        uint relocatedFreeMapPage = oldPages + 1;
        Array.Resize(ref img, (int)((oldPages + 2) * D.PageSize));

        img[freeBmpPage * D.PageSize] = 0x05;
        img[freeBmpPage * D.PageSize + 1] = 0x01;

        byte[] type1Free = new byte[5];
        type1Free[0] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(type1Free.AsSpan(1), freeBmpPage);
        WriteDataPage(img.AsSpan((int)(relocatedFreeMapPage * D.PageSize), D.PageSize), owner: 0, [type1Free]);

        new RowLocator(relocatedFreeMapPage, 0).Encode(img.AsSpan((int)(def.FirstPage * D.PageSize) + D.TableDef.FreeMap.Offset, 4));
        new DataPageDeleteDelta(def.FreeMap.Row, D).Apply(img.AsSpan((int)(def.FreeMap.Page * D.PageSize), D.PageSize));

        Span<byte> page1Span = img.AsSpan(D.PageSize, D.PageSize);
        SlotView gSlot = DataPages.CheckedSlot(page1Span, D.Map.GlobalFreeSlot, D, out _)!.Value;
        Span<byte> gBody = page1Span.Slice(gSlot.Start + 5, gSlot.Length - 5);
        gBody[(int)(freeBmpPage >> 3)] &= (byte)~(1 << (int)(freeBmpPage & 7));
        gBody[(int)(relocatedFreeMapPage >> 3)] &= (byte)~(1 << (int)(relocatedFreeMapPage & 7));

        using (var dropSession = new MemorySession(img))
        {
            SchemaOutcome dropRes = dropSession.Writer().DropTable(
                dropSession.Workspace,
                new DropTableRequest("WideToDrop", SchemaRoute.Sql));
            Assert.True(dropRes.Succeeded, dropRes.Refused?.Message ?? dropRes.Refused?.NotWritten);
            dropSession.Close();

            using var verifyFile = new MemoryDatabaseFile(dropSession.Snapshot(), D.PageSize);
            DamageAuditReport afterDropAudit = DamageClassifier.AuditFile(verifyFile);
            Assert.Empty(afterDropAudit.Entries);
        }
    }
}
