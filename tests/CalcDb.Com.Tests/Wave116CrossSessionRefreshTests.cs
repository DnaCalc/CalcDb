using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Storage;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 116 Track 1 cross-session refresh &amp; coherence regression tests (<c>BUG-CRB-068</c>;
/// <c>I-03 / II-03 §§3.1, 4.2</c>, <c>I-07 / II-07 §14</c>, <c>I-09 / II-09 §§10–16, 22, 28</c>, <c>R-LOCK-3</c>, <c>R-TXN-1</c>):
/// <list type="bullet">
///   <item><see cref="ComDatabaseSession.RefreshTableBeforeWrite"/> refreshes <see cref="TableDefinition.LongValueMaps"/>
///     (LVAL owned/free maps and LVAL pages) across peer Memo/OLE writes so cross-session writes never overwrite peer LVAL pages.</item>
///   <item><see cref="ComDatabaseSession.RefreshTableBeforeWrite"/> retires cached <c>_editContexts[entry.Id]</c> whenever
///     TableDef, index/map pages, or extent advance so <see cref="AutoNumberCounter"/>, <see cref="TableFootprints.PageCount"/>,
///     and split B-tree <see cref="PhysicalIndex.RootPage"/> rebind cleanly.</item>
///   <item><see cref="ComDatabaseSession.RefreshExternallyModifiedPages"/> and
///     <see cref="ComDatabaseSession.RefreshConflictInvalidatedPages"/> re-queue
///     <see cref="ExternalInvalidationReceipt.SkippedActiveLoadPages"/> in <see cref="InProcessFileCoordinator"/> so
///     active-load skipped pages are never permanently dropped.</item>
/// </list>
/// </summary>
public sealed class Wave116CrossSessionRefreshTests : ComManagedTestBase
{
    [Theory]
    [InlineData(".accdb", 500)]
    [InlineData(".mdb", 3600)]
    public void BugCrb068_RefreshTableBeforeWrite_RefreshesLongValueMaps_AcrossDaoAndAdoMemoWrites(string extension, int memoBodyLength)
    {
        string path = TempPath(extension);
        string memo1Initial = new string('A', memoBodyLength) + "-row1-init";
        string memo1Updated = new string('B', memoBodyLength + 100) + "-row1-ado-updated";
        string memo2Ado = new string('C', memoBodyLength + 200) + "-row2-ado-inserted";
        string memo3Dao = new string('D', memoBodyLength + 200) + "-row3-dao-inserted";

        int version = extension == ".mdb" ? DbVersion40 : DbVersion120;
        DatabaseObject seed = CreateDaoDatabase(path, version);
        Ok(Method(seed, "Execute", "CREATE TABLE Docs (ID LONG PRIMARY KEY, Body MEMO)", 128));
        Ok(Method(seed, "Execute", $"INSERT INTO Docs VALUES (1, '{memo1Initial}')", 128));
        Ok(Method(seed, "Close"));

        // Open independent in-process DAO and ADO sessions on the same file.
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), "Item", 0)));
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        AdoConnectionObject cn = OpenAceConnection(path);

        bool multiPageLval = memoBodyLength >= 3000;
        bool adoClosed = false;
        string expectedMemo1 = multiPageLval ? memo1Initial : memo1Updated;
        try
        {
            // Prime BOTH sessions' caches (TDEF, data page, LVAL owned/free maps, and LVAL payload pages).
            Assert.Equal(memo1Initial, ReadDaoMemo(db, 1));
            Assert.Equal(memo1Initial, ReadAdoMemo(cn, 1));

            // Verify Docs actually has LongValueMaps on disk.
            CatalogEntry docsEntry = db.Session.Catalog.LocalTables(db.Session.Format)
                .First(e => CatalogRelationshipContext.NamesEqual(e.Name, "Docs"));
            TableDefinition? docsDef = db.Session.Definition(docsEntry, out string? defFail);
            Assert.Null(defFail);
            Assert.NotNull(docsDef);
            Assert.NotEmpty(docsDef!.LongValueMaps);

            // ADO writes LVAL Memo mutations (in-page LVAL slot update+insert for 500-char, or multi-page LVAL
            // allocation for 3600-char), updating LongValueMaps and LVAL payload pages on disk.
            if (!multiPageLval)
            {
                Ok(Method(cn, "Execute", $"UPDATE Docs SET Body = '{memo1Updated}' WHERE ID = 1", Missing(), 128));
            }
            Ok(Method(cn, "Execute", $"INSERT INTO Docs VALUES (2, '{memo2Ado}')", Missing(), 128));

            // For multi-page LVAL allocations, close ADO to settle its page-1 extent reservation while leaving DAO
            // stale (no DBEngine.Idle(8)), so DAO must refresh LongValueMaps before allocating its own LVAL page.
            if (multiPageLval)
            {
                Ok(Method(cn, "Close"));
                adoClosed = true;
            }

            // DAO inserts row 3 with a large LVAL Memo WITHOUT calling DBEngine.Idle(8):
            // RefreshTableBeforeWrite("Docs") must refresh LongValueMaps + LVAL pages before allocating/writing LVAL chunks.
            Ok(Method(db, "Execute", $"INSERT INTO Docs VALUES (3, '{memo3Dao}')", 128));

            Ok(Method(eng, "Idle", 8));
            Assert.Equal(expectedMemo1, ReadDaoMemo(db, 1));
            Assert.Equal(memo2Ado, ReadDaoMemo(db, 2));
            Assert.Equal(memo3Dao, ReadDaoMemo(db, 3));
        }
        finally
        {
            if (!adoClosed)
            {
                Ok(Method(cn, "Close"));
            }
            Ok(Method(db, "Close"));
        }

        // Fresh opener verifies on-disk integrity of all 3 LVAL rows (no peer LVAL overwrite/corruption).
        DBEngineObject verifyEng = CreateDaoEngine(fresh: true);
        WorkspaceObject verifyWs = Recover<WorkspaceObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(verifyEng, "Workspaces"))), "Item", 0)));
        DatabaseObject verifyDb = Recover<DatabaseObject>(Ok(Method(verifyWs, "OpenDatabase", path, false, true)));
        try
        {
            Assert.Equal(expectedMemo1, ReadDaoMemo(verifyDb, 1));
            Assert.Equal(memo2Ado, ReadDaoMemo(verifyDb, 2));
            Assert.Equal(memo3Dao, ReadDaoMemo(verifyDb, 3));
        }
        finally
        {
            Ok(Method(verifyDb, "Close"));
        }
    }

    [Fact]
    public void BugCrb068_RefreshTableBeforeWrite_InvalidatesCachedEditContext_ForAutoNumberExtentAndIndexSplit()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, K TEXT(80))", 128));
        Ok(Method(seed, "Execute", "CREATE INDEX IX_Items_K ON Items (K)", 128));
        Ok(Method(seed, "Close"));

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), "Item", 0)));
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        AdoConnectionObject cn = OpenAceConnection(path);

        try
        {
            // DAO inserts row 1 -> populates _editContexts[entry.Id] with AutoNumber=1, initial extent, and initial TableDef.
            Ok(Method(db, "Execute", "INSERT INTO Items (K) VALUES ('dao-initial-0001')", 128));

            CatalogEntry itemsEntry = db.Session.Catalog.LocalTables(db.Session.Format)
                .First(e => CatalogRelationshipContext.NamesEqual(e.Name, "Items"));
            TableEditContext initialCtx = db.Session.EditContext(itemsEntry, out string? ctxFail)!;
            Assert.Null(ctxFail);
            Assert.NotNull(initialCtx);
            ulong initialExtent = initialCtx.Footprints!.PageCount;
            PhysicalIndex initialKeyIndex = initialCtx.Semantics.Table.PhysicalIndexes
                .First(ix => ix.Columns.Any(c => initialCtx.Semantics.Table.Columns.Any(col => col.PhysicalNumber == c.PhysicalNumber && col.Name == "K")));
            int initialKeyIndexPages = UsageMaps.Pages(new PageSource(db.Session.Cache), db.Session.Format, initialKeyIndex.OwnedMap, db.Session.PageCount, out _)?.Count ?? 0;

            // ADO inserts 80 wide-key rows to advance AutoNumber to 81, grow file extent, and split IX_Items_K B-tree.
            for (int i = 2; i <= 81; i++)
            {
                string key = $"{i:D4}-ado-key-" + new string((char)('A' + (i % 26)), 60);
                Ok(Method(cn, "Execute", $"INSERT INTO Items (K) VALUES ('{key}')", Missing(), 128));
            }

            // DAO inserts another row WITHOUT calling DBEngine.Idle(8):
            // RefreshTableBeforeWrite("Items") must retire stale _editContexts[entry.Id] so AutoNumberCounter,
            // TableFootprints.PageCount, and split index state rebind cleanly!
            Ok(Method(db, "Execute", "INSERT INTO Items (K) VALUES ('0082-dao-after-split')", 128));

            TableEditContext reboundCtx = db.Session.EditContext(itemsEntry, out string? reboundFail)!;
            Assert.Null(reboundFail);
            Assert.NotSame(initialCtx, reboundCtx);
            Assert.True(reboundCtx.Footprints!.PageCount > initialExtent, $"Expected rebound Footprints.PageCount ({reboundCtx.Footprints.PageCount}) > initial ({initialExtent}).");
            Assert.Equal(81u, reboundCtx.Semantics.Table.AutoNumber);

            PhysicalIndex reboundKeyIndex = reboundCtx.Semantics.Table.PhysicalIndexes
                .First(ix => ix.Columns.Any(c => reboundCtx.Semantics.Table.Columns.Any(col => col.PhysicalNumber == c.PhysicalNumber && col.Name == "K")));
            int reboundKeyIndexPages = UsageMaps.Pages(new PageSource(db.Session.Cache), db.Session.Format, reboundKeyIndex.OwnedMap, db.Session.PageCount, out _)?.Count ?? 0;
            Assert.True(reboundKeyIndexPages > initialKeyIndexPages, $"Expected IX_Items_K B-tree split ({reboundKeyIndexPages} pages > initial {initialKeyIndexPages}).");

            Ok(Method(eng, "Idle", 8));
            Assert.Equal(82, ReadDaoInt(db, "SELECT ID FROM Items WHERE K = '0082-dao-after-split'"));
            Assert.Equal(82, ReadDaoInt(db, "SELECT COUNT(*) FROM Items"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
            Ok(Method(db, "Close"));
        }

        // Fresh opener confirms index and table consistency for all 82 rows.
        DBEngineObject verifyEng = CreateDaoEngine(fresh: true);
        WorkspaceObject verifyWs = Recover<WorkspaceObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(verifyEng, "Workspaces"))), "Item", 0)));
        DatabaseObject verifyDb = Recover<DatabaseObject>(Ok(Method(verifyWs, "OpenDatabase", path, false, true)));
        try
        {
            Assert.Equal(82, ReadDaoInt(verifyDb, "SELECT COUNT(*) FROM Items"));
            Assert.Equal(82, ReadDaoInt(verifyDb, "SELECT ID FROM Items WHERE K = '0082-dao-after-split'"));
            Assert.Equal(1, ReadDaoInt(verifyDb, "SELECT ID FROM Items WHERE K = 'dao-initial-0001'"));
        }
        finally
        {
            Ok(Method(verifyDb, "Close"));
        }
    }

    [Fact]
    public async Task BugCrb068_RefreshExternallyModifiedPages_AndConflictRefresh_RequeueSkippedActiveLoadPages()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE T1 (ID LONG PRIMARY KEY, V LONG)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO T1 VALUES (1, 10)", 128));
        Ok(Method(seed, "Execute", "CREATE TABLE T2 (ID LONG PRIMARY KEY, V LONG)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO T2 VALUES (1, 20)", 128));
        Ok(Method(seed, "Close"));

        InProcessFileCoordinator coord = FileSessionPool.GetOrCreateCoordinator(path);
        try
        {
            ComDatabaseSession writer = OpenRawSession(path, out _, useGate: false, out _);
            ComDatabaseSession reader = OpenRawSession(path, out GatedFileSource? readerGate, useGate: true, out byte[] readerBackingOverride);
            try
            {
                Assert.True(writer.TryAttachFileCoordinator(coord, EngineKind.Ado, out _, out _, out _, out _));
                Assert.True(reader.TryAttachFileCoordinator(coord, EngineKind.Dao, out _, out _, out _, out _));

                // Pick two table pages that CatalogBootstrap.Open did not touch so Pin() starts a real native load.
                ulong pageA = (ulong)(uint)reader.Catalog.LocalTables(reader.Format).First(e => e.Name == "T1").Id;
                ulong pageB = (ulong)(uint)reader.Catalog.LocalTables(reader.Format).First(e => e.Name == "T2").Id;
                Assert.False(reader.Cache.IsResident(reader.Cache.CurrentImage(pageA)));
                Assert.False(reader.Cache.IsResident(reader.Cache.CurrentImage(pageB)));

                // ---------------------------------------------------------
                // Part 1: RefreshExternallyModifiedPages re-queues SkippedActiveLoadPages
                // ---------------------------------------------------------
                readerGate!.BlockPage = pageA;
                Task<PinResult> blockedLoad = Task.Factory.StartNew(
                    () => reader.Cache.Pin(pageA),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                Assert.True(readerGate.LoadStarted.Wait(TimeSpan.FromSeconds(30)));

                // Peer session writes pageA to disk while reader has an active load on pageA.
                coord.RecordDiskWrite(writer, [pageA], writer.PageCount);
                Assert.True(coord.HasPendingExternalPages(reader, [pageA]));

                // Refresh skips pageA due to active load and MUST re-queue it on coordinator.
                bool refreshedWhileLoading = reader.RefreshExternallyModifiedPages(filterPages: [pageA]);
                Assert.False(refreshedWhileLoading);
                Assert.True(coord.HasPendingExternalPages(reader, [pageA]));

                // Unblock the active load so pageA settles in reader's cache with old bytes.
                readerGate.AllowFinish.Set();
                using (PagePin stalePin = (await blockedLoad.WaitAsync(TimeSpan.FromSeconds(30))).Pin!)
                {
                    Assert.NotNull(stalePin);
                }

                // Now update the bytes seen by future loads and refresh again: re-queued pageA invalidates cleanly!
                readerBackingOverride[0] = 0x5A;
                readerGate.UseOverride = true;
                readerGate.BlockPage = null;

                bool refreshedAfterLoad = reader.RefreshExternallyModifiedPages(filterPages: [pageA]);
                Assert.True(refreshedAfterLoad);
                Assert.False(coord.HasPendingExternalPages(reader, [pageA]));

                using (PagePin freshPin = reader.Cache.Pin(pageA).Pin!)
                {
                    Assert.Equal((byte)0x5A, freshPin.Bytes[0]);
                }

                // ---------------------------------------------------------
                // Part 2: RefreshConflictInvalidatedPages re-queues SkippedActiveLoadPages
                // ---------------------------------------------------------
                LockerId writerLocker = ComDatabaseSession.NextLocker();
                coord.RegisterLocker(writerLocker, EngineKind.Ado, "Admin", writer);
                coord.RecordCrossEngineLockConflict(reader, writerLocker);

                readerGate.UseOverride = false;
                readerGate.LoadStarted.Reset();
                readerGate.AllowFinish.Reset();
                readerGate.BlockPage = pageB;

                Task<PinResult> blockedConflictLoad = Task.Factory.StartNew(
                    () => reader.Cache.Pin(pageB),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default);
                Assert.True(readerGate.LoadStarted.Wait(TimeSpan.FromSeconds(30)));

                // Conflicting writer commits pageB while reader has an active load on pageB.
                coord.RecordDiskWrite(writer, [pageB], writer.PageCount, writerLocker);
                Assert.True(coord.HasPendingExternalPages(reader, [pageB]));

                // Conflict refresh skips pageB due to active load and MUST re-queue it for next conflict refresh.
                reader.RefreshConflictInvalidatedPages();
                Assert.True(coord.HasPendingExternalPages(reader, [pageB]));

                readerGate.AllowFinish.Set();
                using (PagePin stalePinB = (await blockedConflictLoad.WaitAsync(TimeSpan.FromSeconds(30))).Pin!)
                {
                    Assert.NotNull(stalePinB);
                }

                readerBackingOverride[0] = 0x7E;
                readerGate.UseOverride = true;
                readerGate.BlockPage = null;
                reader.RefreshConflictInvalidatedPages();
                Assert.False(coord.HasPendingExternalPages(reader, [pageB]));

                using (PagePin freshPinB = reader.Cache.Pin(pageB).Pin!)
                {
                    Assert.Equal((byte)0x7E, freshPinB.Bytes[0]);
                }

                coord.UnregisterLocker(writerLocker);
            }
            finally
            {
                reader.DisposeAll();
                writer.DisposeAll();
            }
        }
        finally
        {
            FileSessionPool.ReleaseCoordinatorIfEmpty(coord);
        }
    }

    private static ComDatabaseSession OpenRawSession(
        string path,
        out GatedFileSource? gate,
        bool useGate,
        out byte[] overridePage)
    {
        SessionFile file = SessionFile.OpenReader(path, out _)!;
        byte[] header = new byte[4096];
        Assert.Equal(TransferStatus.Complete, file.ReadAt(0, header).Status);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(header, out FileProfile? profile));
        FormatDescriptor fmt = profile!.Descriptor;
        Assert.True(DatabaseProtection.TryAuthenticate(header, null, out _, out IFormatPageCipher cipher, out _, fmt));
        ulong pages = file.GetExtent() / (ulong)fmt.PageSize;

        overridePage = new byte[fmt.PageSize];
        PageCache cache;
        EncryptedDatabaseFile? enc;
        if (useGate)
        {
            var baseSource = new FilePageSource(file, (uint)fmt.PageSize, pages, file.GetExtent());
            gate = new GatedFileSource(baseSource, overridePage);
            cache = new PageCache(gate, file.Incarnation, fmt.PageSize, 16);
            enc = null;
        }
        else
        {
            gate = null;
            cache = file.CreateCache(fmt.PageSize, 16, null, cipher, out enc);
        }

        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, fmt, pages, out _, readProperties: true)!;
        return new ComDatabaseSession(file, null, cache, profile, DatabaseHeader.Decode(header, fmt), pages, catalog, readOnly: false, "Wave116Test", exclusive: false, encryptedFile: enc);
    }

    private string ReadDaoMemo(DatabaseObject db, int id)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", $"SELECT Body FROM Docs WHERE ID = {id}")));
        try
        {
            return TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Body"), "Value")));
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }

    private string ReadAdoMemo(AdoConnectionObject cn, int id)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(cn, "Execute", $"SELECT Body FROM Docs WHERE ID = {id}")));
        try
        {
            return TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Body"), "Value")));
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }

    private int ReadDaoInt(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql)));
        try
        {
            return Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), 0), "Value")));
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }

    private sealed class GatedFileSource(IPageSource inner, byte[] overridePage) : IPageSource
    {
        public ulong? BlockPage { get; set; }
        public bool UseOverride { get; set; }
        public ManualResetEventSlim LoadStarted { get; } = new(false);
        public ManualResetEventSlim AllowFinish { get; } = new(false);

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            if (BlockPage == image.Page.PageNumber)
            {
                LoadStarted.Set();
                AllowFinish.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            }
            if (UseOverride)
            {
                overridePage.CopyTo(frame.Span);
                return PageLoad.Complete;
            }
            return inner.Load(image, frame, unwanted);
        }
    }

    [Fact]
    public void BugCrb068_UnrelatedTableExtentGrowth_DoesNotResetCachedEditContextOrAutoNumber()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, K TEXT(40))", 128));
        Ok(Method(seed, "Execute", "CREATE TABLE Other (ID LONG PRIMARY KEY, Pad TEXT(200))", 128));
        Ok(Method(seed, "Close"));

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), "Item", 0)));
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", path, false, false)));
        AdoConnectionObject cn = OpenAceConnection(path);

        try
        {
            // DAO inserts row 1 (ID=1), then burns ID=2 via AddNew + CancelUpdate so in-memory Counter.Last == 2 > disk 1.
            Ok(Method(db, "Execute", "INSERT INTO Items (K) VALUES ('first')", 128));
            DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "Items", 1)));
            Ok(Method(rs, "AddNew"));
            Assert.Equal(2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID"), "Value"))));
            Ok(Method(rs, "CancelUpdate"));
            Ok(Method(rs, "Close"));

            CatalogEntry itemsEntry = db.Session.Catalog.LocalTables(db.Session.Format)
                .First(e => CatalogRelationshipContext.NamesEqual(e.Name, "Items"));
            TableEditContext beforeCtx = db.Session.EditContext(itemsEntry, out string? beforeFail)!;
            Assert.Null(beforeFail);
            ulong extentBefore = db.Session.PageCount;

            // Peer ADO writes enough rows to UNRELATED table Other to grow file extent without touching Items.
            for (int i = 1; i <= 40; i++)
            {
                string pad = new string((char)('A' + (i % 26)), 180);
                Ok(Method(cn, "Execute", $"INSERT INTO Other VALUES ({i}, '{pad}')", Missing(), 128));
            }

            // DAO inserts into Items: RefreshTableBeforeWrite("Items") must update extent WITHOUT retiring Items'
            // TableEditContext or resetting burned AutoNumberCounter (next ID must be 3, not 2!).
            Ok(Method(db, "Execute", "INSERT INTO Items (K) VALUES ('after-other-growth')", 128));
            Assert.True(db.Session.PageCount > extentBefore);
            Assert.Same(beforeCtx, db.Session.EditContext(itemsEntry, out _));
            Assert.Equal(3, ReadDaoInt(db, "SELECT ID FROM Items WHERE K = 'after-other-growth'"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
            Ok(Method(db, "Close"));
        }
    }
}
