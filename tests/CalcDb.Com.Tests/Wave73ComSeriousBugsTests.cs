using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 73 COM/ADO/DAO serious bug regression tests:
/// BUG-REV-078 (<c>ADODB.Stream</c> UTF-8 <c>CopyTo</c>/<c>ReadText(0)</c>/surrogates, <c>Open</c>/<c>WriteText</c> ByRef/null BSTR),
/// BUG-REV-057 Part 2 (<c>CompactDatabase</c> shared <c>Ace2010</c> hold -> 3704),
/// BUG-REV-060 (<c>DatabaseObject</c> release locker ordering, complex overlay extent/catalog, linked path 3024 &amp; <c>encryptedFile</c> dispose),
/// BUG-REV-062 (<c>UnpublishedChanges</c> <c>WeakReference&lt;PageCache&gt;</c> + coalescing, <c>GetChunk</c> <c>ByRef</c>),
/// BUG-REV-063 (<c>QueryDef</c>/<c>TableDef.OpenRecordset</c> <c>ByRef</c> missing args &amp; held <c>QueryFieldsObject</c> refresh).
/// </summary>
public sealed unsafe class Wave73ComSeriousBugsTests : ComManagedTestBase
{
    private const string Ace2010Fixture = "434dad97c7467e3f184605cdf99af3b007d2a99fa8ab8f4c892c8484a8dbcad3";
    private const string MvTextFixture = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba";

    private AdoStreamObject CreateAdoStream()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<AdoStreamObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private nint AllocNullBstrCell()
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.Bstr;
        cell->Pointer = 0;
        return (nint)cell;
    }

    private nint AllocByRefVariantCell(VarType innerVt, long innerInt64 = 0, nint innerPointer = 0)
    {
        var inner = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        inner->Vt = (ushort)innerVt;
        inner->Int64 = innerInt64;
        if (innerPointer != 0)
        {
            inner->Pointer = innerPointer;
        }
        var outer = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        outer->Vt = (ushort)(VarType.ByRef | VarType.Variant);
        outer->Pointer = (nint)inner;
        return (nint)outer;
    }

    private nint AllocByRefInt32Cell(int value)
    {
        int* ptr = (int*)NativeMemory.AllocZeroed((nuint)sizeof(int));
        *ptr = value;
        var outer = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        outer->Vt = (ushort)(VarType.ByRef | VarType.I4);
        outer->Pointer = (nint)ptr;
        return (nint)outer;
    }

    private nint AllocByRefInt16Cell(short value)
    {
        short* ptr = (short*)NativeMemory.AllocZeroed((nuint)sizeof(short));
        *ptr = value;
        var outer = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        outer->Vt = (ushort)(VarType.ByRef | VarType.I2);
        outer->Pointer = (nint)ptr;
        return (nint)outer;
    }

    private static void FreeManualCell(nint cellPtr)
    {
        if (cellPtr == 0)
        {
            return;
        }
        var cell = (NativeVariant*)cellPtr;
        if (((VarType)cell->Vt & VarType.ByRef) != 0 && cell->Pointer != 0)
        {
            NativeMemory.Free((void*)cell->Pointer);
        }
        NativeMemory.Free(cell);
    }

    // -------------------------------------------------------------------------
    // 1. BUG-REV-078: ADODB.Stream UTF-8 & COM marshalling fixes
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev078_AdoStreamUtf8CopyTo_ReadText0_And_LoneSurrogate()
    {
        // Build a UTF-8 stream containing BOM + "a" + invalid UTF-8 byte 0xFF (via Type=1 Write, then Type=2 utf-8).
        AdoStreamObject src = CreateAdoStream();
        Ok(Put(src, "Type", 1)); // adTypeBinary
        Ok(Method(src, "Open"));
        Ok(Method(src, "Write", new byte[] { 0xEF, 0xBB, 0xBF, (byte)'a', 0xFF }));
        Ok(Put(src, "Position", 0));
        Ok(Put(src, "Type", 2)); // adTypeText
        Ok(Put(src, "Charset", "utf-8"));

        // ReadText(0) skips BOM (Position 0 -> 3) and returns "" (matching ReadUnicodeText).
        Assert.Equal("", TextValue(Ok(Method(src, "ReadText", 0))));
        Assert.Equal(3, Int32Value(Ok(Get(src, "Position"))));
        Ok(Put(src, "Position", 0));

        // CopyTo(dest, 0) must not mutate Position (stays 0) or fail on trailing invalid UTF-8 bytes.
        AdoStreamObject dest0 = CreateAdoStream();
        Ok(Put(dest0, "Charset", "utf-8"));
        Ok(Method(dest0, "Open"));
        Ok(Method(src, "CopyTo", dest0, 0));
        Assert.Equal(0, Int32Value(Ok(Get(src, "Position"))));
        Assert.Equal(0, Int32Value(Ok(Get(dest0, "Size"))));
        Ok(Method(dest0, "Close"));

        // CopyTo(dest, 1) decodes only 1 UTF-8 char ("a") without failing on 0xFF past charNumber.
        AdoStreamObject dest1 = CreateAdoStream();
        Ok(Put(dest1, "Charset", "utf-8"));
        Ok(Method(dest1, "Open"));
        Ok(Method(src, "CopyTo", dest1, 1));
        Assert.Equal(4, Int32Value(Ok(Get(src, "Position"))));
        Ok(Put(dest1, "Position", 0));
        Assert.Equal("a", TextValue(Ok(Method(dest1, "ReadText", -1))));
        Ok(Method(dest1, "Close"));

        // CopyTo(dest, 2) from Position=0 hits 0xFF within charNumber -> 0x80070057 and leaves Position=0.
        Ok(Put(src, "Position", 0));
        AdoStreamObject dest2 = CreateAdoStream();
        Ok(Put(dest2, "Charset", "utf-8"));
        Ok(Method(dest2, "Open"));
        Failure badUtf8 = Fail(Method(src, "CopyTo", dest2, 2));
        Assert.Equal(unchecked((int)0x80070057), badUtf8.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(src, "Position"))));
        Ok(Method(dest2, "Close"));
        Ok(Method(src, "Close"));

        // Split surrogate in UTF-8 CopyTo leaves Position=0 (does not skip BOM on failure).
        AdoStreamObject surSrc = CreateAdoStream();
        Ok(Put(surSrc, "Charset", "utf-8"));
        Ok(Method(surSrc, "Open"));
        Ok(Method(surSrc, "WriteText", "\uD834\uDD1E", 0));
        Ok(Put(surSrc, "Position", 0));

        AdoStreamObject surDest = CreateAdoStream();
        Ok(Put(surDest, "Charset", "utf-8"));
        Ok(Method(surDest, "Open"));
        Failure split = Fail(Method(surSrc, "CopyTo", surDest, 1));
        Assert.StartsWith("NotModelled.AdoStreamCopyToSplitSurrogate", split.Description, StringComparison.Ordinal);
        Assert.Equal(0, Int32Value(Ok(Get(surSrc, "Position"))));
        Assert.Equal(0, Int32Value(Ok(Get(surDest, "Size"))));
        Ok(Method(surDest, "Close"));
        Ok(Method(surSrc, "Close"));

        // WriteText with lone UTF-16 surrogate under Charset="utf-8" refuses cleanly (no BOM or U+FFFD written).
        AdoStreamObject badWrite = CreateAdoStream();
        Ok(Put(badWrite, "Charset", "utf-8"));
        Ok(Method(badWrite, "Open"));
        Failure loneSurr = Fail(Method(badWrite, "WriteText", "ok\uD800", 0));
        Assert.StartsWith("NotModelled.AdoStreamWriteTextLoneSurrogate", loneSurr.Description, StringComparison.Ordinal);
        Assert.Equal(0, Int32Value(Ok(Get(badWrite, "Size"))));
        Assert.Equal(0, Int32Value(Ok(Get(badWrite, "Position"))));
        Ok(Method(badWrite, "Close"));
    }

    [Fact]
    public void BugRev078_AdoStreamOpenByRefEmptyAndNullBstr_And_WriteTextNullBstr()
    {
        AdoStreamObject st = CreateAdoStream();
        MemberDecl openDecl = st.Declaration.Member("Open", InvokeKind.Method);
        nint srcRef = AllocByRefVariantCell(VarType.Empty);
        nint modeRef = AllocByRefVariantCell(VarType.Error, unchecked((int)0x80020004));
        nint optsRef = AllocByRefVariantCell(VarType.Error, unchecked((int)0x80020004));
        nint userNull = AllocNullBstrCell();
        nint passRefEmpty = AllocByRefVariantCell(VarType.Empty);
        try
        {
            Ok(st.Run(openDecl, [srcRef, modeRef, optsRef, userNull, passRefEmpty]));
            Assert.Equal(1, Int32Value(Ok(Get(st, "State"))));
        }
        finally
        {
            FreeManualCell(srcRef);
            FreeManualCell(modeRef);
            FreeManualCell(optsRef);
            FreeManualCell(userNull);
            FreeManualCell(passRefEmpty);
        }

        // WriteText with null BSTR (VT_BSTR Pointer==0) + adWriteLine (1) writes LineSeparator cleanly.
        MemberDecl writeTextDecl = st.Declaration.Member("WriteText", InvokeKind.Method);
        nint blankBstr = AllocNullBstrCell();
        nint lineOpt = AllocArg(1);
        try
        {
            Ok(st.Run(writeTextDecl, [blankBstr, lineOpt]));
        }
        finally
        {
            FreeManualCell(blankBstr);
        }
        Ok(Put(st, "Position", 0));
        Assert.Equal("\r\n", TextValue(Ok(Method(st, "ReadText", -1))));
        Ok(Method(st, "Close"));

        // Non-BSTR VT_NULL credential must still refuse as NotModelled.AdoStreamOpenCredentials (not confused with null BSTR).
        AdoStreamObject stCred = CreateAdoStream();
        Failure nullUser = Fail(Method(stCred, "Open", Missing(), 0, -1, DbNull(), ""));
        Assert.StartsWith("NotModelled.AdoStreamOpenCredentials", nullUser.Description, StringComparison.Ordinal);

        // ByRef non-empty Variant Source refuses as NotModelled.AdoStreamOpenSource.
        AdoStreamObject stSrc = CreateAdoStream();
        nint badSrc = AllocByRefInt32Cell(42);
        try
        {
            Failure f = Fail(stSrc.Run(openDecl, [badSrc]));
            Assert.StartsWith("NotModelled.AdoStreamOpenSource", f.Description, StringComparison.Ordinal);
        }
        finally
        {
            FreeManualCell(badSrc);
        }
    }

    // -------------------------------------------------------------------------
    // 2. BUG-REV-057 Part 2: DBEngine.CompactDatabase shared Ace2010 hold -> 3704
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev057_CompactDatabaseSharedAce2010Hold_ReturnsDao3704()
    {
        string srcAce2010 = CopyFixture(Ace2010Fixture, ".accdb");
        string dstPath = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject sharedDb = OpenDaoPath(srcAce2010, exclusive: false, readOnly: false, engine: eng);
        Assert.Equal("14.0", TextValue(Ok(Get(sharedDb, "Version"))));

        Failure f = Fail(Method(eng, "CompactDatabase", srcAce2010, dstPath));
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(3704, f.Number);
        Assert.False(File.Exists(dstPath));

        Ok(Method(sharedDb, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. BUG-REV-060: DatabaseObject session release, complex overlay, linked path & dispose
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev060_NonLastCloseWithActiveTransaction_DefersUnregisterUntilCommitOrRollback()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 10)", DbVersion120));
        Ok(Method(seed, "Close"));

        DBEngineObject eng = CreateDaoEngine();
        WorkspaceObject ws0 = eng.Engine.DefaultWorkspace!;
        WorkspaceObject ws2 = Recover<WorkspaceObject>(Ok(Method(eng, "CreateWorkspace", "W2", "admin", "")));

        DatabaseObject db1 = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(ws2, "OpenDatabase", path, false, false)));
        InProcessFileCoordinator coordinator = db2.Session.FileCoordinator!;

        // 1. CommitTrans path: non-last close keeps locker registered until CommitTrans settles.
        Ok(Method(ws0, "BeginTrans"));
        Ok(Method(db1, "Execute", "UPDATE T SET V = 20 WHERE ID = 1", DbVersion120));
        Ok(Method(db1, "Close"));
        Assert.True(coordinator.TryGetLockerOwner(ws0.Transactions.Locker, out _));

        Ok(Method(ws0, "CommitTrans"));
        Assert.False(coordinator.TryGetLockerOwner(ws0.Transactions.Locker, out _));

        // 2. Rollback path: non-last close keeps locker registered until Rollback settles.
        DatabaseObject db1b = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        Ok(Method(ws0, "BeginTrans"));
        Ok(Method(db1b, "Execute", "UPDATE T SET V = 30 WHERE ID = 1", DbVersion120));
        Ok(Method(db1b, "Close"));
        Assert.True(coordinator.TryGetLockerOwner(ws0.Transactions.Locker, out _));

        Ok(Method(ws0, "Rollback"));
        Assert.False(coordinator.TryGetLockerOwner(ws0.Transactions.Locker, out _));

        Ok(Method(db2, "Close"));
    }

    [Fact]
    public void BugRev060_ResolveComplexColumnsAndDaoType_UseOverlayCatalogAndExtent()
    {
        // Start from a fixture with MSysComplexColumns/MSysComplexType_* (MvTextFixture), then
        // grow the overlay past committed PageCount inside BeginTrans and verify ResolveComplexColumns
        // and ResolveComplexColumnDaoType read through OverlayExtentPages and overlay Catalog.
        string path = CopyFixture(MvTextFixture, ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        WorkspaceObject ws = eng.Engine.DefaultWorkspace!;
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject td = Item(tdfs, "T");
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        DispatchObject mvField = Item(flds, "Tags");
        int baseType = Int16Value(Ok(Get(mvField, "Type")));
        Assert.Equal(109, baseType); // dbComplexText

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(db, "Execute", "CREATE TABLE TPad (ID LONG CONSTRAINT PK_TPad PRIMARY KEY, P MEMO)", DbVersion120));
        for (int i = 1; i <= 12; i++)
        {
            string big = new('x', 2000);
            Ok(Method(db, "Execute", $"INSERT INTO TPad VALUES ({i}, '{big}')", DbVersion120));
        }

        ulong committedPages = db.PageCount;
        ulong overlayPages = PageAllocator.ExtentOf(db.Cache, committedPages, ws.Transactions.OverlayOf(db.Cache)!);
        Assert.True(overlayPages > committedPages);

        int tableId = db.Catalog.LocalTables(db.Format).First(e => string.Equals(e.Name, "T", StringComparison.OrdinalIgnoreCase)).Id;
        IReadOnlyList<ComplexColumnInfo>? infos = db.ResolveComplexColumns(tableId, out string? failure);
        Assert.Null(failure);
        Assert.NotNull(infos);
        Assert.Contains(infos!, c => string.Equals(c.ColumnName, "Tags", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(109, db.ResolveComplexColumnDaoType(tableId, "Tags"));

        Ok(Method(ws, "Rollback"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void BugRev060_LinkedInvalidPathReturnsDao3024_And_FailedOpenDisposesFile()
    {
        // 1. OpenDatabase failing CatalogBootstrap.Open disposes file/encryptedFile so immediate delete succeeds.
        string corruptPath = TempPath(".accdb");
        File.WriteAllBytes(corruptPath, new byte[4096]);
        DBEngineObject eng = CreateDaoEngine();
        Failure openFail = Fail(Method(eng, "OpenDatabase", corruptPath, false, false));
        Assert.Equal(FailureKind.NotImplemented, openFail.Kind);
        File.Delete(corruptPath);
        Assert.False(File.Exists(corruptPath));

        // 2. AppendLinkedTableDef & RefreshLinkedTable guard Path.GetFullPath invalid chars -> DAO 3024.
        string hostPath = TempPath(".accdb");
        DatabaseObject host = CreateDaoDatabase(hostPath);
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(host, "TableDefs")));

        DispatchObject draft = Recover<DispatchObject>(Ok(Method(host, "CreateTableDef", "BadLink", 0, "Src", ";DATABASE=bad\0path.accdb")));
        AssertDaoError(Method(tdfs, "Append", draft), 3024);

        string targetPath = TempPath(".accdb");
        DatabaseObject target = CreateDaoDatabase(targetPath);
        Ok(Method(target, "Execute", "CREATE TABLE Src (ID LONG CONSTRAINT PK_Src PRIMARY KEY)", DbVersion120));
        Ok(Method(target, "Close"));

        DispatchObject goodDraft = Recover<DispatchObject>(Ok(Method(host, "CreateTableDef", "GoodLink", 0, "Src", $";DATABASE={targetPath}")));
        Ok(Method(tdfs, "Append", goodDraft));
        DispatchObject linkTd = Item(tdfs, "GoodLink");
        Ok(Put(linkTd, "Connect", ";DATABASE=bad\0path.accdb"));
        AssertDaoError(Method(linkTd, "RefreshLink"), 3024);

        Ok(Method(host, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. BUG-REV-062: UnpublishedChanges PageCache leak & GetChunk ByRef
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev062_UnpublishedChangesReleasesClosedPageCacheAndCoalescesDeadEntries()
    {
        var changes = new UnpublishedChanges();
        WeakReference<PageCache> weak1 = RegisterDisposableCacheCounter(changes, @"C:\w73\an.accdb", "T", 10, issueCount: 1, out AutoNumberCounter c1);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weak1.TryGetTarget(out _));

        // Counter continuity preserved after PageCache collection.
        var probe = new AutoNumberCounter(10);
        Assert.True(changes.CounterAhead(@"C:\w73\an.accdb", "T", probe));

        // Second dead ahead entry with higher Last coalesces the earlier dead entry on next Register.
        WeakReference<PageCache> weak2 = RegisterDisposableCacheCounter(changes, @"C:\w73\an.accdb", "T", 10, issueCount: 3, out _);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weak2.TryGetTarget(out _));

        // Registering another table triggers PruneDeadCounters, coalescing dead ahead entries while keeping max Last (13).
        changes.Register(@"C:\w73\other.accdb", "Other", new AutoNumberCounter(1), 1);
        Assert.True(changes.CounterAhead(@"C:\w73\an.accdb", "T", probe));

        // Publishing floor 11 still leaves 13 ahead, then floor 13 clears CounterAhead.
        changes.MarkAutoNumberPublished(@"C:\w73\an.accdb", "T", 11);
        Assert.True(changes.CounterAhead(@"C:\w73\an.accdb", "T", probe));
        changes.MarkAutoNumberPublished(@"C:\w73\an.accdb", "T", 13);
        Assert.False(changes.CounterAhead(@"C:\w73\an.accdb", "T", probe));
        GC.KeepAlive(c1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<PageCache> RegisterDisposableCacheCounter(
        UnpublishedChanges changes,
        string filePath,
        string table,
        uint stored,
        int issueCount,
        out AutoNumberCounter counter)
    {
        using var memFile = new MemoryDatabaseFile(new byte[4096 * 4], 4096);
        var cache = new PageCache(memFile, memFile.Incarnation, 4096, 4);
        counter = new AutoNumberCounter(stored);
        for (int i = 0; i < issueCount; i++)
        {
            counter.Issue();
        }
        changes.Register(filePath, table, counter, stored, cache, tableDefPage: 5);
        return new WeakReference<PageCache>(cache);
    }

    [Fact]
    public void BugRev062_FieldGetChunkAcceptsByRefOffsetAndBytes()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE TMemo (ID LONG CONSTRAINT PK_TMemo PRIMARY KEY, M MEMO)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TMemo VALUES (1, 'abcdefg')", DbVersion120));

        // Exercise both table cursor FieldObject and SELECT cursor SelectFieldObject directly with VT_BYREF cells.
        DispatchObject rsTable = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "TMemo", DbOpenTable)));
        Ok(Method(rsTable, "MoveFirst"));
        DispatchObject tableMemo = Item(Recover<DispatchObject>(Ok(Get(rsTable, "Fields"))), "M");

        DispatchObject rsSelect = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, M FROM TMemo ORDER BY ID", DbOpenSnapshot)));
        Ok(Method(rsSelect, "MoveFirst"));
        DispatchObject selectMemo = Item(Recover<DispatchObject>(Ok(Get(rsSelect, "Fields"))), "M");

        foreach (DispatchObject field in new[] { tableMemo, selectMemo })
        {
            MemberDecl getChunk = field.Declaration.Member("GetChunk", InvokeKind.Method);
            nint offRef = AllocByRefInt32Cell(2);
            nint lenRef = AllocByRefVariantCell(VarType.I4, 3);
            nint missRef = AllocByRefVariantCell(VarType.Error, unchecked((int)0x80020004));
            nint zeroI2Ref = AllocByRefInt16Cell(0);
            try
            {
                Assert.Equal("cde", TextValue(Ok(field.Run(getChunk, [offRef, lenRef]))));
                Assert.Equal("abc", TextValue(Ok(field.Run(getChunk, [zeroI2Ref, lenRef]))));
                AssertDaoError(field.Run(getChunk, [missRef, lenRef]), 3001);
            }
            finally
            {
                FreeManualCell(offRef);
                FreeManualCell(lenRef);
                FreeManualCell(missRef);
                FreeManualCell(zeroI2Ref);
            }
        }

        Ok(Method(rsSelect, "Close"));
        Ok(Method(rsTable, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. BUG-REV-063: QueryDef/TableDef.OpenRecordset ByRef missing args & QueryFields refresh
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev063_QueryDefAndTableDefOpenRecordsetAcceptByRefMissingAndTypedArgs()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = CreateDaoDatabase(path, engine: eng);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'alpha')", DbVersion120));

        DispatchObject qd = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "Q1", "SELECT ID, V FROM T ORDER BY ID")));
        MemberDecl qdOpen = qd.Declaration.Member("OpenRecordset", InvokeKind.Method);

        nint byRefMissing1 = AllocByRefVariantCell(VarType.Error, unchecked((int)0x80020004));
        nint byRefMissing2 = AllocByRefVariantCell(VarType.Error, unchecked((int)0x80020004));
        nint byRefSnapshot = AllocByRefInt32Cell(DbOpenSnapshot);
        try
        {
            DispatchObject rsQ1 = Recover<DispatchObject>(Ok(qd.Run(qdOpen, [byRefMissing1, byRefMissing2])));
            Ok(Method(rsQ1, "MoveFirst"));
            Assert.Equal("alpha", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsQ1, "Fields"))), "V"), "Value"))));
            Ok(Method(rsQ1, "Close"));

            DispatchObject rsQ2 = Recover<DispatchObject>(Ok(qd.Run(qdOpen, [byRefSnapshot, byRefMissing2])));
            Assert.Equal(DbOpenSnapshot, (int)Int16Value(Ok(Get(rsQ2, "Type"))));
            Ok(Method(rsQ2, "Close"));

            DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            DispatchObject td = Item(tdfs, "T");
            MemberDecl tdOpen = td.Declaration.Member("OpenRecordset", InvokeKind.Method);

            DispatchObject rsT1 = Recover<DispatchObject>(Ok(td.Run(tdOpen, [byRefSnapshot, byRefMissing2])));
            Assert.Equal(DbOpenSnapshot, (int)Int16Value(Ok(Get(rsT1, "Type"))));
            Ok(Method(rsT1, "Close"));

            // DroppedByPeer TableDef with ByRef dbOpenSnapshot and ByRef Missing Options returns DAO 3078.
            DatabaseObject peer = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
            Ok(Method(peer, "Execute", "DROP TABLE T", DbVersion120));
            Ok(Method(peer, "Close"));
            AssertDaoError(td.Run(tdOpen, [byRefSnapshot, byRefMissing2]), 3078);
        }
        finally
        {
            FreeManualCell(byRefMissing1);
            FreeManualCell(byRefMissing2);
            FreeManualCell(byRefSnapshot);
        }

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void BugRev063_HeldQueryFieldsRefreshesOnSqlRewriteAndPreservesNewHeldWrappers()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (A LONG, B TEXT(20), C LONG)", DbVersion120));

        DispatchObject qd = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT A FROM T")));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(qd, "Fields")));

        nint oldF0Ptr = Ok(Get(flds, "Item", 0)).Scalar.Pointer;
        DispatchObject oldF0 = ComObject.Recover<DispatchObject>(oldF0Ptr);
        Assert.Equal("A", TextValue(Ok(Get(oldF0, "Name"))));

        // Rewrite QueryDef.SQL while holding both flds and oldF0.
        Ok(Put(qd, "SQL", "SELECT B, C FROM T"));

        // Old held field wrapper reports NotModelled.HeldQueryFieldAfterSqlPut.
        Failure oldAccess = Fail(Get(oldF0, "Name"));
        Assert.StartsWith("NotModelled.HeldQueryFieldAfterSqlPut", oldAccess.Description, StringComparison.Ordinal);

        // Held Fields collection must return a fresh generation wrapper for ordinal 0 ("B"), not stale oldF0.
        Assert.Equal(2, (int)Int16Value(Ok(Get(flds, "Count"))));
        nint newF0Ptr = Ok(Get(flds, "Item", 0)).Scalar.Pointer;
        Assert.NotEqual(oldF0Ptr, newF0Ptr);
        DispatchObject newF0 = ComObject.Recover<DispatchObject>(newF0Ptr);
        Assert.Equal("B", TextValue(Ok(Get(newF0, "Name"))));
        DispatchObject newF1 = Item(flds, 1);
        Assert.Equal("C", TextValue(Ok(Get(newF1, "Name"))));

        // Releasing oldF0 must not evict newF0 from _held (ReferenceEquals check in Released).
        Marshal.Release(oldF0Ptr);
        nint newF0AgainPtr = Ok(Get(flds, "Item", 0)).Scalar.Pointer;
        Assert.Equal(newF0Ptr, newF0AgainPtr);
        Marshal.Release(newF0AgainPtr);
        Marshal.Release(newF0Ptr);

        // Also verify unresolved QueryDef.Fields across SQL rewrite preserves identity within generation and refreshes on SQL rewrite.
        Ok(Put(qd, "SQL", "SELECT Missing1, A FROM T"));
        nint u0Ptr = Ok(Get(flds, "Item", 0)).Scalar.Pointer;
        nint u0SamePtr = Ok(Get(flds, "Item", 0)).Scalar.Pointer;
        Assert.Equal(u0Ptr, u0SamePtr);
        Marshal.Release(u0SamePtr);
        Assert.Equal("Missing1", TextValue(Ok(Get(ComObject.Recover<DispatchObject>(u0Ptr), "Name"))));

        Ok(Put(qd, "SQL", "SELECT Missing2 FROM T"));
        nint u1Ptr = Ok(Get(flds, "Item", 0)).Scalar.Pointer;
        Assert.NotEqual(u0Ptr, u1Ptr);
        Assert.Equal("Missing2", TextValue(Ok(Get(ComObject.Recover<DispatchObject>(u1Ptr), "Name"))));
        Marshal.Release(u0Ptr);
        nint u1AgainPtr = Ok(Get(flds, "Item", 0)).Scalar.Pointer;
        Assert.Equal(u1Ptr, u1AgainPtr);
        Marshal.Release(u1AgainPtr);
        Marshal.Release(u1Ptr);

        Ok(Method(db, "Close"));
    }
}
