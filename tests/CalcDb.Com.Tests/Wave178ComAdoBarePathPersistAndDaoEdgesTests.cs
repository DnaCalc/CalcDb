using System.Runtime.InteropServices;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Com.Activation;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 178 Track 2 (<c>R-ADO-1</c>, <c>R-LOCK-3</c>/<c>TXN-VIEW</c>, <c>OLE-ACT</c>):
/// <list type="bullet">
///   <item><c>evidence/r-ado-1b/conn-cs-bare-path</c> (<c>683780018e.a1</c>) &amp;
///     <c>evidence/r-q67-ready-gate/ado-provider-async-and-errors-accdb</c> (<c>de045d3da9.a1</c> calls 50-75):
///     bare file path (&gt; 32 chars, no <c>=</c> or <c>;</c>) under default unpinned <c>MSDASQL</c> fails
///     <c>0x80004005</c> (<c>SQLState = "IM010"</c>, <c>IDBInitialize</c> IErrorInfo), resets <c>ConnectionString</c>
///     to <c>""</c>, keeps <c>State = 0</c> and <c>Provider = "MSDASQL"</c>, and populates <c>Connection.Errors</c>;
///     short DSNs (&lt;= 32 chars) and other unrecorded <c>MSDASQL</c> forms stay refused as
///     <c>NotModelled.AdoProvider</c>.</item>
///   <item><c>evidence/r-fix-cat-txn/txn-view-readers-late</c> (<c>e1bba430ef.a1</c>),
///     <c>evidence/r-lock-3-4-txn/txn-view-readers</c> (<c>5db43aafd5.a1</c>), &amp;
///     <c>evidence/r-q-cat-txn-lock/txn-view-refresh-boundary</c> (<c>02e7d081f1.a1</c>):
///     after <c>dbPageTimeout</c> (5000 ms) expires without <c>DBEngine.Idle(8)</c>, ACCDB Dynaset and Table-type
///     <c>Move(0)</c> (and <c>Requery</c>) refresh externally committed disk pages (including uncoordinated
///     cross-process OS writes) to observe <c>1010</c>, while Snapshot and ForwardOnly keep their frozen pre-commit
///     value <c>10</c>; before <c>dbPageTimeout</c> expires, all held cursors still read <c>10</c>.</item>
///   <item><c>evidence/r-oledb-odbc/act-describe-companion-libraries</c> (<c>e074bad337.a1</c> event 4):
///     the generated <c>ADOX</c> 6.0 companion TypeLib (<c>Adox.g.cs</c>) exposes all 40 captured types in exact
///     library order with matching <c>TYPEKIND</c>, GUIDs, and member/enum counts.</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave178ComAdoBarePathPersistAndDaoEdgesTests : IDisposable
{
    private const string Ado1bMainAccdbSha = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7";
    private const string RLock34TxnMainAccdbSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";

    private const int DbOpenTable = 1;
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;
    private const int DbOpenForwardOnly = 8;

    private static readonly Guid IidDbInitialize = new("0C733A8B-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidConnection = new("00001550-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid ClsidJroJetEngine = new("DE88C160-FF2C-11D1-BB6F-00C04FAE22DA");

    private readonly string _tempDir;
    private readonly List<nint> _held = [];
    private readonly List<nint> _cells = [];
    private readonly List<DBEngineObject> _engines = [];

    public Wave178ComAdoBarePathPersistAndDaoEdgesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w178-t2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i] != 0)
            {
                Marshal.Release(_held[i]);
            }
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt != VarType.Dispatch)
            {
                _ = VariantClear(v);
            }
            NativeMemory.Free(v);
        }
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    // =========================================================================
    // 1. r-ado-1b/conn-cs-bare-path (683780018e.a1)
    // =========================================================================

    [Fact]
    public void R_ado_1b_conn_cs_bare_path_exact_683780018e_and_negative_neighbours()
    {
        // evidence/r-ado-1b/conn-cs-bare-path/r-ado-1b.conn-cs-bare-path.683780018e.a1.json calls 4..39,
        // evidence/r-q67-ready-gate/ado-provider-async-and-errors-accdb/r-q67-ready-gate.ado-provider-async-and-errors-accdb.de045d3da9.a1.json calls 50..75.
        string path = CopyFixture(Ado1bMainAccdbSha, "r-ado-1b-main.accdb");
        Assert.True(path.Length > 32, $"Expected fixture path > 32 chars, got {path.Length}: {path}");

        // (a) ca: bare path set via ConnectionString while Provider defaults to MSDASQL.
        AdoConnectionObject ca = CreateAdoConnection();
        OkVoid(Put(ca, "ConnectionString", path));
        Assert.Equal(path, TextValue(Ok(Get(ca, "ConnectionString"))));
        Assert.Equal("MSDASQL", TextValue(Ok(Get(ca, "Provider"))));

        Failure caOpen = Fail(Method(ca, "Open"));
        AssertOdbcDsnTooLong(caOpen);
        Assert.Equal(0, Int32Value(Ok(Get(ca, "State"))));
        Assert.Equal("MSDASQL", TextValue(Ok(Get(ca, "Provider"))));
        CallResult caCs = Ok(Get(ca, "ConnectionString"));
        Assert.True(caCs.HasScalar && (VarType)caCs.Scalar.Vt == VarType.Bstr);
        Assert.NotEqual(0, caCs.Scalar.Pointer); // non-null empty BSTR (byteLength 0, text "")
        Assert.Equal("", TextValue(caCs));
        VerifySingleIm010Error(ca);
        Failure caClose = Fail(Method(ca, "Close"));
        Assert.Equal(FailureKind.Ado, caClose.Kind);
        Assert.Equal(unchecked((int)0x800A0E78), caClose.Scode);
        Assert.Equal("ADODB.Connection", caClose.Source);
        Assert.Equal(IidConnection, caClose.ErrorInfoIid);

        // (b) cb: explicit ACE Provider + bare path succeeds.
        AdoConnectionObject cb = CreateAdoConnection();
        OkVoid(Put(cb, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        OkVoid(Put(cb, "ConnectionString", path));
        Assert.Equal("Microsoft.ACE.OLEDB.12.0", TextValue(Ok(Get(cb, "Provider"))));
        Assert.Equal(path, TextValue(Ok(Get(cb, "ConnectionString"))));
        OkVoid(Method(cb, "Open"));
        Assert.Equal(1, Int32Value(Ok(Get(cb, "State"))));
        Assert.Equal("Microsoft.ACE.OLEDB.12.0", TextValue(Ok(Get(cb, "Provider"))));
        string expanded = TextValue(Ok(Get(cb, "ConnectionString")));
        Assert.StartsWith("Provider=Microsoft.ACE.OLEDB.12.0;User ID=Admin;Data Source=" + path, expanded, StringComparison.Ordinal);
        DispatchObject cbErrs = Recover<DispatchObject>(Ok(Get(cb, "Errors")));
        Assert.Equal(0, Int32Value(Ok(Get(cbErrs, "Count"))));
        OkVoid(Method(cb, "Close"));

        // (c) cc: Open(barePath, "Admin", "") with default MSDASQL fails identically to ca.
        AdoConnectionObject cc = CreateAdoConnection();
        Failure ccOpen = Fail(Method(cc, "Open", path, "Admin", ""));
        AssertOdbcDsnTooLong(ccOpen);
        Assert.Equal(0, Int32Value(Ok(Get(cc, "State"))));
        Assert.Equal("MSDASQL", TextValue(Ok(Get(cc, "Provider"))));
        CallResult ccCs = Ok(Get(cc, "ConnectionString"));
        Assert.True(ccCs.HasScalar && (VarType)ccCs.Scalar.Vt == VarType.Bstr);
        Assert.NotEqual(0, ccCs.Scalar.Pointer);
        Assert.Equal("", TextValue(ccCs));
        VerifySingleIm010Error(cc);
        Failure ccClose = Fail(Method(cc, "Close"));
        Assert.Equal(unchecked((int)0x800A0E78), ccClose.Scode);

        // Named negative neighbour refusals (NotModelled.AdoProvider):
        // 1. Exact 32-char boundary DSN (<= SQL_MAX_DSN_LENGTH) and short path.
        AdoConnectionObject n32 = CreateAdoConnection();
        AssertNotModelled(Method(n32, "Open", "12345678901234567890123456789012"), "NotModelled.AdoProvider");
        AdoConnectionObject nShort = CreateAdoConnection();
        OkVoid(Put(nShort, "ConnectionString", @"C:\nowhere\x.accdb"));
        AssertNotModelled(Method(nShort, "Open"), "NotModelled.AdoProvider");

        // 2. Empty ConnectionString under default MSDASQL.
        AdoConnectionObject nEmpty = CreateAdoConnection();
        AssertNotModelled(Method(nEmpty, "Open"), "NotModelled.AdoProvider");

        // 3. Key=value ODBC connection string > 32 chars.
        AdoConnectionObject nKv = CreateAdoConnection();
        AssertNotModelled(Method(nKv, "Open", "DSN=SomeVeryLongOdbcDataSourceNameThatExceeds32Chars;"), "NotModelled.AdoProvider");

        // 4. Explicit Provider = "MSDASQL" + bare path > 32 chars.
        AdoConnectionObject nExplicit = CreateAdoConnection();
        OkVoid(Put(nExplicit, "Provider", "MSDASQL"));
        OkVoid(Put(nExplicit, "ConnectionString", path));
        AssertNotModelled(Method(nExplicit, "Open"), "NotModelled.AdoProvider");

        // 5. Non-default Mode = 1 + bare path > 32 chars.
        AdoConnectionObject nMode = CreateAdoConnection();
        OkVoid(Put(nMode, "Mode", 1));
        OkVoid(Put(nMode, "ConnectionString", path));
        AssertNotModelled(Method(nMode, "Open"), "NotModelled.AdoProvider");

        // 6. Non-Admin UserID, non-empty Password, or adAsyncConnect Options=16.
        AdoConnectionObject nUser = CreateAdoConnection();
        AssertNotModelled(Method(nUser, "Open", path, "OtherUser", ""), "NotModelled.AdoProvider");
        AdoConnectionObject nPwd = CreateAdoConnection();
        AssertNotModelled(Method(nPwd, "Open", path, "Admin", "secret"), "NotModelled.AdoProvider");
        AdoConnectionObject nAsync = CreateAdoConnection();
        AssertNotModelled(Method(nAsync, "Open", path, "Admin", "", 16), "NotModelled.AdoProvider");

        // 7. Gate 4 Minor 1-3 boundaries: whitespace-only / padded string > 32 chars, Open(barePath) over
        // pre-populated ConnectionString, and non-integer Options (VT_BOOL True / VT_BSTR "-1") stay refused.
        AdoConnectionObject nWs = CreateAdoConnection();
        AssertNotModelled(Method(nWs, "Open", new string(' ', 40)), "NotModelled.AdoProvider");
        AdoConnectionObject nPad = CreateAdoConnection();
        AssertNotModelled(Method(nPad, "Open", "  " + path + "  "), "NotModelled.AdoProvider");
        AdoConnectionObject nPreSet = CreateAdoConnection();
        OkVoid(Put(nPreSet, "ConnectionString", "Provider=Microsoft.ACE.OLEDB.12.0;Data Source=" + path));
        AssertNotModelled(Method(nPreSet, "Open", path), "NotModelled.AdoProvider");
        AdoConnectionObject nBoolOpt = CreateAdoConnection();
        AssertNotModelled(Method(nBoolOpt, "Open", path, "Admin", "", true), "NotModelled.AdoProvider");
        AdoConnectionObject nStrOpt = CreateAdoConnection();
        AssertNotModelled(Method(nStrOpt, "Open", path, "Admin", "", "-1"), "NotModelled.AdoProvider");
    }

    // =========================================================================
    // 2. r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1)
    // =========================================================================

    [Fact]
    public void R_fix_cat_txn_txn_view_readers_late_page_timeout_refresh_without_idle8_inproc_and_external_os()
    {
        // evidence/r-fix-cat-txn/txn-view-readers-late (e1bba430ef.a1 calls b:5..b:116),
        // evidence/r-lock-3-4-txn/txn-view-readers (5db43aafd5.a1 calls b:78..b:98),
        // evidence/r-q-cat-txn-lock/txn-view-refresh-boundary (02e7d081f1.a1 calls b:21..b:108).
        const string sql = "SELECT ID, N, V FROM T WHERE ID IN (1, 2, 64) ORDER BY ID";

        // Part A: Two distinct engines (separate sessions); writer commits, reader NEVER calls Idle(8).
        string accdbPath = CopyFixture(RLock34TxnMainAccdbSha, "txn-view-late-a.accdb");
        DBEngineObject engA = CreateDaoEngine();
        DatabaseObject dbA = OpenDaoPath(accdbPath, engA);
        DispatchObject wsA = Item(Recover<DispatchObject>(Ok(Get(engA, "Workspaces"))), 0);

        DBEngineObject engB = CreateDaoEngine();
        DatabaseObject dbB = OpenDaoPath(accdbPath, engB);
        DispatchObject wsB = Item(Recover<DispatchObject>(Ok(Get(engB, "Workspaces"))), 0);

        DispatchObject hs = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", sql, DbOpenSnapshot)));
        DispatchObject hd = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", sql, DbOpenDynaset)));
        DispatchObject hf = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", sql, DbOpenForwardOnly)));
        DispatchObject ht = Recover<DispatchObject>(Ok(Method(dbB, "OpenRecordset", "T", DbOpenTable)));
        OkVoid(Put(ht, "Index", "PK_T"));
        OkVoid(Method(ht, "MoveFirst"));

        // Separate reader holding ONLY ht, and separate reader holding ONLY hs (tests independent refresh paths).
        DBEngineObject engTableOnly = CreateDaoEngine();
        DatabaseObject dbTableOnly = OpenDaoPath(accdbPath, engTableOnly);
        DispatchObject htOnly = Recover<DispatchObject>(Ok(Method(dbTableOnly, "OpenRecordset", "T", DbOpenTable)));
        OkVoid(Put(htOnly, "Index", "PK_T"));
        OkVoid(Method(htOnly, "MoveFirst"));

        DBEngineObject engSnapOnly = CreateDaoEngine();
        DatabaseObject dbSnapOnly = OpenDaoPath(accdbPath, engSnapOnly);
        DispatchObject hsOnly = Recover<DispatchObject>(Ok(Method(dbSnapOnly, "OpenRecordset", sql, DbOpenSnapshot)));

        Assert.Equal(10, ReadFieldInt32(hs, 1));
        Assert.Equal(10, ReadFieldInt32(hd, 1));
        Assert.Equal(10, ReadFieldInt32(hf, 1));
        Assert.Equal(10, ReadFieldInt32(ht, 1));
        Assert.Equal(10, ReadFieldInt32(htOnly, 1));
        Assert.Equal(10, ReadFieldInt32(hsOnly, 1));

        // Writer commits N = N + 1000 on ID = 1.
        OkVoid(Method(wsA, "BeginTrans"));
        OkVoid(Method(dbA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        OkVoid(Method(wsA, "CommitTrans"));

        // Before dbPageTimeout (4000 ms < 5000 ms): matches r-lock-3-4-txn/txn-view-readers & refresh-boundary 4s -> all stay 10.
        dbB.Session.AdvanceDiskRefreshClockForTest(4000);
        OkVoid(Method(hs, "Move", 0));
        Assert.Equal(10, ReadFieldInt32(hs, 1));
        OkVoid(Method(hd, "Move", 0));
        Assert.Equal(10, ReadFieldInt32(hd, 1));
        OkVoid(Method(hf, "Move", 0));
        Assert.Equal(10, ReadFieldInt32(hf, 1));
        OkVoid(Method(ht, "Move", 0));
        Assert.Equal(10, ReadFieldInt32(ht, 1));

        // After dbPageTimeout (additional 3000 ms -> 7000 ms >= 5000 ms), NO Idle(8):
        // hs stays 10, hd refreshes to 1010, hf stays 10, ht sees 1010 (e1bba430ef.a1 calls b:80..b:100).
        dbB.Session.AdvanceDiskRefreshClockForTest(3000);
        OkVoid(Method(hs, "Move", 0));
        Assert.Equal(10, ReadFieldInt32(hs, 1));
        OkVoid(Method(hd, "Move", 0));
        Assert.Equal(1010, ReadFieldInt32(hd, 1));
        OkVoid(Method(hf, "Move", 0));
        Assert.Equal(10, ReadFieldInt32(hf, 1));
        OkVoid(Method(ht, "Move", 0));
        Assert.Equal(1010, ReadFieldInt32(ht, 1));

        // Independent Table-type Move(0) refreshes without a preceding Dynaset Move(0) or Idle(8).
        dbTableOnly.Session.AdvanceDiskRefreshClockForTest(7000);
        OkVoid(Method(htOnly, "Move", 0));
        Assert.Equal(1010, ReadFieldInt32(htOnly, 1));

        // Independent Snapshot Requery refreshes without a preceding Dynaset Move(0) or Idle(8).
        dbSnapOnly.Session.AdvanceDiskRefreshClockForTest(7000);
        OkVoid(Method(hsOnly, "Requery"));
        Assert.Equal(1010, ReadFieldInt32(hsOnly, 1));

        // Named negative boundary: inside an active transaction (Depth > 0), Dynaset Move(0) does NOT run
        // depth-0 PageTimeout disk refresh (a second committed write by A is not auto-pulled while B is in a txn).
        OkVoid(Method(wsB, "BeginTrans"));
        OkVoid(Method(wsA, "BeginTrans"));
        OkVoid(Method(dbA, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        OkVoid(Method(wsA, "CommitTrans"));
        dbB.Session.AdvanceDiskRefreshClockForTest(7000);
        OkVoid(Method(hd, "Move", 0));
        Assert.Equal(1010, ReadFieldInt32(hd, 1));
        OkVoid(Method(wsB, "Rollback"));

        // Gate 4 Minor 4 boundary: Move(0) at EOF fails DAO 3021 without refreshing disk cache.
        OkVoid(Method(hd, "MoveLast"));
        OkVoid(Method(hd, "MoveNext")); // now at EOF
        dbB.Session.AdvanceDiskRefreshClockForTest(7000);
        Failure eofMove0 = Fail(Method(hd, "Move", 0));
        Assert.Equal(FailureKind.Dao, eofMove0.Kind);
        Assert.Equal(3021, eofMove0.Number);
        Assert.True(dbB.Session.IsPageTimeoutExpired(EngineState.DefaultPageTimeoutMs));

        OkVoid(Method(hs, "Close"));
        OkVoid(Method(hd, "Close"));
        OkVoid(Method(hf, "Close"));
        OkVoid(Method(ht, "Close"));
        OkVoid(Method(dbB, "Close"));
        OkVoid(Method(htOnly, "Close"));
        OkVoid(Method(dbTableOnly, "Close"));
        OkVoid(Method(hsOnly, "Close"));
        OkVoid(Method(dbSnapOnly, "Close"));
        OkVoid(Method(dbA, "Close"));

        // Part B: Uncoordinated external OS file write (simulates separate OS process bypassing InProcessFileCoordinator).
        string sharedPath = CopyFixture(RLock34TxnMainAccdbSha, "txn-view-late-xproc.accdb");
        string externalStaging = CopyFixture(RLock34TxnMainAccdbSha, "txn-view-late-staging.accdb");

        DBEngineObject engExtReader = CreateDaoEngine();
        DatabaseObject dbExtReader = OpenDaoPath(sharedPath, engExtReader);
        DispatchObject xHs = Recover<DispatchObject>(Ok(Method(dbExtReader, "OpenRecordset", sql, DbOpenSnapshot)));
        DispatchObject xHd = Recover<DispatchObject>(Ok(Method(dbExtReader, "OpenRecordset", sql, DbOpenDynaset)));
        DispatchObject xHf = Recover<DispatchObject>(Ok(Method(dbExtReader, "OpenRecordset", sql, DbOpenForwardOnly)));
        DispatchObject xHt = Recover<DispatchObject>(Ok(Method(dbExtReader, "OpenRecordset", "T", DbOpenTable)));
        OkVoid(Put(xHt, "Index", "PK_T"));
        OkVoid(Method(xHt, "MoveFirst"));
        Assert.Equal(10, ReadFieldInt32(xHd, 1));
        Assert.Equal(10, ReadFieldInt32(xHt, 1));

        // Produce a committed ACCDB image on a completely separate path, then overwrite sharedPath via raw OS FileStream
        // so dbExtReader's process-local InProcessFileCoordinator receives zero notifications.
        DBEngineObject engExternalWriter = CreateDaoEngine();
        DatabaseObject dbStaging = OpenDaoPath(externalStaging, engExternalWriter);
        DispatchObject wsStaging = Item(Recover<DispatchObject>(Ok(Get(engExternalWriter, "Workspaces"))), 0);
        OkVoid(Method(wsStaging, "BeginTrans"));
        OkVoid(Method(dbStaging, "Execute", "UPDATE T SET N = N + 1000 WHERE ID = 1", 128));
        OkVoid(Method(wsStaging, "CommitTrans"));
        OkVoid(Method(dbStaging, "Close"));

        byte[] committedImage = File.ReadAllBytes(externalStaging);
        using (var fs = new FileStream(sharedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            fs.Position = 0;
            fs.Write(committedImage, 0, committedImage.Length);
            fs.Flush(flushToDisk: true);
        }

        // Before PageTimeout: still cached 10.
        OkVoid(Method(xHd, "Move", 0));
        Assert.Equal(10, ReadFieldInt32(xHd, 1));

        // After PageTimeout (>= 5000 ms), NO Idle(8): DetectExternalOsWrite + Cache.RefreshFromFile(null) fires!
        dbExtReader.Session.AdvanceDiskRefreshClockForTest(7000);
        OkVoid(Method(xHs, "Move", 0));
        Assert.Equal(10, ReadFieldInt32(xHs, 1));
        OkVoid(Method(xHd, "Move", 0));
        Assert.Equal(1010, ReadFieldInt32(xHd, 1));
        OkVoid(Method(xHf, "Move", 0));
        Assert.Equal(10, ReadFieldInt32(xHf, 1));
        OkVoid(Method(xHt, "Move", 0));
        Assert.Equal(1010, ReadFieldInt32(xHt, 1));

        OkVoid(Method(xHs, "Close"));
        OkVoid(Method(xHd, "Close"));
        OkVoid(Method(xHf, "Close"));
        OkVoid(Method(xHt, "Close"));
        OkVoid(Method(dbExtReader, "Close"));
    }

    // =========================================================================
    // 3. r-oledb-odbc/act-describe-companion-libraries (e074bad337.a1)
    // =========================================================================

    [Fact]
    public void R_oledb_odbc_act_describe_companion_libraries_adox_typelib_matches_all_40_captured_types()
    {
        // evidence/r-oledb-odbc/act-describe-companion-libraries/r-oledb-odbc.act-describe-companion-libraries.e074bad337.a1.json
        string recordPath = Path.Combine(DeclarationGenerationTests.Root(), DeclarationGenerationTests.AdoxRecord);
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        TypeEvent expectedEvent = record.Capture!.Events.OfType<TypeEvent>().Single(t => t.Library is not null);
        Assert.Equal(40, expectedEvent.Types.Count);

        ComLibraries.EnsureRegistered();
        var binding = new HostBinding(0xAD0_1784, Standalone: true, 0, 0, 0, 0, 0);
        nint catalogPtr = 0;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(binding, 0, ComIids.IDispatch, &catalogPtr));
        Assert.NotEqual(0, catalogPtr);
        try
        {
            nint ti = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, uint, nint*, int>)(*(nint**)catalogPtr)[4])(catalogPtr, 0, 0, &ti));
            Assert.NotEqual(0, ti);
            try
            {
                nint lib = 0;
                uint catalogIdx = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, uint*, int>)(*(nint**)ti)[18])(ti, &lib, &catalogIdx));
                Assert.NotEqual(0, lib);
                try
                {
                    uint actualCount = ((delegate* unmanaged<nint, uint>)(*(nint**)lib)[3])(lib); // ITypeLib::GetTypeInfoCount
                    Assert.Equal(40u, actualCount);

                    for (uint i = 0; i < actualCount; i++)
                    {
                        TypeView expectedType = expectedEvent.Types[(int)i];
                        nint nameBstr = 0;
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, nint*, nint*, uint*, nint*, int>)(*(nint**)lib)[9])(lib, (int)i, &nameBstr, null, null, null));
                        string actualName = Marshal.PtrToStringBSTR(nameBstr);
                        Marshal.FreeBSTR(nameBstr);
                        Assert.Equal(expectedType.Name, actualName);

                        int actualKind = -1;
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, int*, int>)(*(nint**)lib)[5])(lib, i, &actualKind)); // GetTypeInfoType
                        Assert.Equal(expectedType.TypeKind, actualKind);

                        nint itemTi = 0;
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, nint*, int>)(*(nint**)lib)[4])(lib, i, &itemTi)); // GetTypeInfo
                        try
                        {
                            nint typeAttr = 0;
                            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)itemTi)[3])(itemTi, &typeAttr)); // GetTypeAttr
                            try
                            {
                                // x64 TYPEATTR layout: guid(0..15), lcid(16..19), dwReserved(20..23), memidConstructor(24..27),
                                // memidDestructor(28..31), lpstrSchema(32..39), cbSizeInstance(40..43), typekind(44..47),
                                // cFuncs(48..49), cVars(50..51), cImplTypes(52..53).
                                Guid actualGuid = *(Guid*)typeAttr;
                                ushort actualFuncs = *(ushort*)(typeAttr + 48);
                                ushort actualVars = *(ushort*)(typeAttr + 50);
                                Assert.Equal(Guid.Parse(expectedType.Guid), actualGuid);
                                Assert.Equal(expectedType.Functions.Count, actualFuncs);
                                Assert.Equal(expectedType.Variables.Count, actualVars);
                            }
                            finally
                            {
                                ((delegate* unmanaged<nint, nint, void>)(*(nint**)itemTi)[19])(itemTi, typeAttr); // ReleaseTypeAttr
                            }
                        }
                        finally
                        {
                            ((delegate* unmanaged<nint, uint>)(*(nint**)itemTi)[2])(itemTi);
                        }
                    }
                }
                finally
                {
                    ((delegate* unmanaged<nint, uint>)(*(nint**)lib)[2])(lib);
                }
            }
            finally
            {
                ((delegate* unmanaged<nint, uint>)(*(nint**)ti)[2])(ti);
            }
        }
        finally
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)catalogPtr)[2])(catalogPtr);
        }

        // Negative neighbour: JRO.JetEngine stays unexposed (e074bad337.a1 event 7: class not registered/available).
        nint jroPtr = 0;
        Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.GetClassObject(in ClsidJroJetEngine, in ComIids.IClassFactory, &jroPtr));
        Assert.Equal(0, jroPtr);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static void AssertOdbcDsnTooLong(Failure failure)
    {
        Assert.Equal(FailureKind.Ado, failure.Kind);
        Assert.Equal(unchecked((int)0x80004005), failure.Scode);
        Assert.Equal("Microsoft OLE DB Provider for ODBC Drivers", failure.Source);
        Assert.Equal("[Microsoft][ODBC Driver Manager] Data source name too long", failure.Description);
        Assert.Null(failure.HelpFile);
        Assert.Equal(0, failure.HelpContext);
        Assert.True(failure.PublishesErrorInfo);
        Assert.Equal(IidDbInitialize, failure.ErrorInfoIid);
    }

    private void VerifySingleIm010Error(AdoConnectionObject cn)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Item(errs, 0);
        Assert.Equal(-2147467259, Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal("[Microsoft][ODBC Driver Manager] Data source name too long", TextValue(Ok(Get(err0, "Description"))));
        Assert.Equal("Microsoft OLE DB Provider for ODBC Drivers", TextValue(Ok(Get(err0, "Source"))));
        Assert.Equal("IM010", TextValue(Ok(Get(err0, "SQLState"))));
        Assert.Equal(0, Int32Value(Ok(Get(err0, "NativeError"))));
    }

    private AdoConnectionObject CreateAdoConnection()
    {
        nint ptr = 0;
        var binding = new HostBinding(0xAD0_1781, Standalone: true, 0, 0, 0, 0, 0);
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(binding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoConnectionObject>(ptr);
    }

    private DBEngineObject CreateDaoEngine()
    {
        nint ptr = 0;
        var binding = new HostBinding((ulong)(0xDA0_1780 + _engines.Count), Standalone: true, 0, 0, 0, 0, 0);
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(binding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        DBEngineObject eng = ComObject.Recover<DBEngineObject>(ptr);
        _engines.Add(eng);
        return eng;
    }

    private DatabaseObject OpenDaoPath(string path, DBEngineObject eng) =>
        Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));

    private string CopyFixture(string sha256, string fileName)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dst = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(dst, store.ReadAll(sha256));
        return dst;
    }

    private int ReadFieldInt32(DispatchObject rs, int ordinal)
    {
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fld = Item(flds, ordinal);
        return Int32Value(Ok(Get(fld, "Value")));
    }

    private DispatchObject Item(DispatchObject collection, object key) =>
        Recover<DispatchObject>(Ok(Get(collection, "Item", key)));

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        Invoke(target, name, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string name, params object?[] args) =>
        Invoke(target, name, InvokeKind.PropertyPut, args);

    private CallResult Method(DispatchObject target, string name, params object?[] args) =>
        Invoke(target, name, InvokeKind.Method, args);

    private CallResult Invoke(DispatchObject target, string name, InvokeKind kind, params object?[] args)
    {
        MemberDecl member = target.Declaration.Members.First(m => m.Name == name && m.Kind == kind);
        nint[] cells = new nint[member.Parameters.Count];
        for (int i = 0; i < cells.Length; i++)
        {
            cells[i] = i < args.Length ? Pack(args[i]) : 0;
        }
        return target.Run(member, cells);
    }

    private nint Pack(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)v);
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? -1 : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            default:
                throw new NotSupportedException($"Unsupported test argument type {value.GetType()}.");
        }
        return (nint)v;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Kind} 0x{result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        return result;
    }

    private static void OkVoid(CallResult result)
    {
        _ = Ok(result);
        result.ReleaseUntaken();
        result.Value?.Dispose();
    }

    private static Failure Fail(CallResult result)
    {
        Assert.True(result.Failure is not null, "Expected failure but call succeeded.");
        return result.Failure!;
    }

    private static void AssertNotModelled(CallResult result, string expectedPrefix)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.StartsWith(expectedPrefix, f.Description, StringComparison.Ordinal);
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch);
        nint ptr = result.Scalar.Pointer;
        Assert.NotEqual(0, ptr);
        _held.Add(ptr);
        return ComObject.Recover<T>(ptr);
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        int val = (VarType)v.Vt switch
        {
            VarType.I4 => (int)v.Int64,
            VarType.I2 => (short)v.Int64,
            _ => throw new InvalidOperationException($"Expected I4/I2, got {(VarType)v.Vt}."),
        };
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return val;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return text;
    }

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(NativeVariant* pvarg);
}
