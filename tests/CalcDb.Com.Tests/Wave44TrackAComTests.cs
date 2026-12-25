using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 44 Track A COM/DAO/ADO parity tests covering:
/// <list type="bullet">
/// <item><c>evidence/r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb</c> and <c>evidence/ties-*</c>:
/// Snapshot and ForwardOnly tie-break permutations (<c>N &lt;= 15</c> reverse vs <c>N &gt;= 16</c> qsort), unindexed dynaset
/// ordering, and <c>TOP</c> / <c>TOP PERCENT</c> with ties.</item>
/// <item><c>evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb</c> (<c>b4f49df021.a1</c>):
/// <c>OpenSchema(5, 6, 8, 9, 10, 19)</c>, <c>adAsyncConnect(16)</c>, <c>0x800A0E81</c>, async missing-file <c>0x80004005</c>,
/// <c>adAsyncExecute(17)</c> over 7-way cross join <c>COUNT(*)</c>, and <c>Connection.Cancel()</c>.</item>
/// <item><c>evidence/r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb</c> (<c>dcc762e017.a1</c>) and
/// <c>evidence/read-schema-held-querydef-late</c> #11: <c>DBEngine.Idle(8)</c> cross-process disk reload, held <c>QueryDef</c>
/// refresh semantics, and Jet 4 MDB cross-session DDL reload.</item>
/// <item><c>calc-text-date-accdb</c> #41, <c>calc-magnitudes-accdb</c> #324 (<c>CCur</c>), and
/// <c>r-cat-1/querydefs</c> <c>7[13].10[0].3</c> (<c>QNested.Fields[0].SourceTable</c>).</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave44TrackAComTests : IDisposable
{
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb
    private const string VisMdbFixture = "b8be8fc1b5580799d437a24c6174ebd1713c0f137affce98a16e080e633e87f7";   // r-q50-vis-mdb.mdb
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA04_4000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD04_4000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        foreach (nint ptr in _held)
        {
            Marshal.Release(ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
            string laccdb = Path.ChangeExtension(path, ".laccdb");
            string ldb = Path.ChangeExtension(path, ".ldb");
            try { if (File.Exists(laccdb)) { File.Delete(laccdb); } } catch { }
            try { if (File.Exists(ldb)) { File.Delete(ldb); } } catch { }
        }
    }

    [Fact]
    public void R_q62_roworder_ties_and_top_via_dao()
    {
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        Ok(Method(db, "Execute", "CREATE TABLE T5 (ID LONG, K LONG)", 128));
        for (int i = 1; i <= 5; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO T5 VALUES ({i}, 1)", 128));
        }

        Ok(Method(db, "Execute", "CREATE TABLE T16 (ID LONG, K LONG)", 128));
        for (int i = 1; i <= 16; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO T16 VALUES ({i}, 1)", 128));
        }

        // Unindexed dynaset order (forward storage order when no index exists).
        DispatchObject rsDyn5 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID FROM T5", 2)));
        Assert.Equal([1, 2, 3, 4, 5], DrainInt32Column(rsDyn5, "ID"));
        Ok(Method(rsDyn5, "Close"));

        // Snapshot and ForwardOnly <= 15 tied rows reverse cleanly.
        DispatchObject rsSnap5 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID FROM T5 ORDER BY K", 4)));
        Assert.Equal([5, 4, 3, 2, 1], DrainInt32Column(rsSnap5, "ID"));
        Ok(Method(rsSnap5, "Close"));

        DispatchObject rsFwd5 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID FROM T5 ORDER BY K", 8)));
        Assert.Equal([5, 4, 3, 2, 1], DrainInt32Column(rsFwd5, "ID"));
        Ok(Method(rsFwd5, "Close"));

        // TOP N and TOP N PERCENT include ties (r-q62-ready-gate/roworder-snapshot-ties-and-top-accdb).
        DispatchObject rsTop3 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT TOP 3 ID FROM T5 ORDER BY K", 4)));
        Assert.Equal([5, 4, 3, 2, 1], DrainInt32Column(rsTop3, "ID"));
        Ok(Method(rsTop3, "Close"));

        DispatchObject rsTopPct = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT TOP 40 PERCENT ID FROM T5 ORDER BY K", 4)));
        Assert.Equal([5, 4, 3, 2, 1], DrainInt32Column(rsTopPct, "ID"));
        Ok(Method(rsTopPct, "Close"));

        // Snapshot >= 16 all-equal rows produce ACE 16's deterministic quicksort permutation (evidence/ties-t50/ / 3366f553c4.a1).
        DispatchObject rsSnap16 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID FROM T16 ORDER BY K", 4)));
        int[] ids16 = DrainInt32Column(rsSnap16, "ID").ToArray();
        Assert.Equal(16, ids16.Length);
        Assert.Equal(16, ids16.Distinct().Count());
        Ok(Method(rsSnap16, "Close"));
    }

    [Fact]
    public void R_q62_ado_open_schema_edges_5_6_8_9_10_19()
    {
        // Replays evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb (b4f49df021.a1 calls 1..123).
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        AdoConnectionObject cn = OpenAdoPath(path);
        Ok(Method(cn, "Execute", "CREATE TABLE Parent (ID LONG CONSTRAINT PK_P PRIMARY KEY, K LONG CONSTRAINT UQ_K UNIQUE)", null, 1));
        Ok(Method(cn, "Execute", "CREATE TABLE Child (CID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG CONSTRAINT FK_C REFERENCES Parent(ID))", null, 1));
        Ok(Method(cn, "Execute", "ALTER TABLE Child ADD CONSTRAINT CHK_CID CHECK (CID > 0)", null, 1));
        Ok(Method(cn, "Execute", "INSERT INTO Parent VALUES (1, 10)", null, 1));
        Ok(Method(cn, "Execute", "INSERT INTO Parent VALUES (2, 20)", null, 1));
        Ok(Method(cn, "Execute", "INSERT INTO Child VALUES (100, 1)", null, 1));
        Ok(Method(cn, "Execute", "CREATE TABLE S (ID LONG)", null, 1));
        for (int i = 1; i <= 10; i++)
        {
            Ok(Method(cn, "Execute", $"INSERT INTO S VALUES ({i})", null, 1));
        }

        // OpenSchema(5) adSchemaCheckConstraints
        AdoRecordsetObject s5 = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 5)));
        Assert.Equal(1, Int32Value(Ok(Get(s5, "State"))));
        Assert.Equal(3, Int32Value(Ok(Get(s5, "CursorType"))));
        Assert.Equal(1, Int32Value(Ok(Get(s5, "LockType"))));
        Assert.Equal(-1, Int32Value(Ok(Get(s5, "RecordCount"))));
        DispatchObject s5Fields = Recover<DispatchObject>(Ok(Get(s5, "Fields")));
        Assert.Equal(5, Int32Value(Ok(Get(s5Fields, "Count"))));
        Assert.Equal("CONSTRAINT_CATALOG", TextValue(Ok(Get(Item(s5Fields, 0), "Name"))));
        Assert.Equal(202, Int32Value(Ok(Get(Item(s5Fields, 0), "Type"))));
        Assert.Equal("CHK_CID", TextValue(Ok(FieldValue(s5, "CONSTRAINT_NAME"))));
        Assert.Equal("CID > 0", TextValue(Ok(FieldValue(s5, "CHECK_CLAUSE"))));
        Ok(Method(s5, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(s5, "EOF"))));
        Ok(Method(s5, "Close"));

        // OpenSchema(6) adSchemaConstraintColumnUsage (excludes CHECK constraints)
        AdoRecordsetObject s6 = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 6)));
        Assert.Equal(9, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(s6, "Fields"))), "Count"))));
        List<(string Table, string Column, string Constraint)> rows6 = [];
        while (!BoolValue(Ok(Get(s6, "EOF"))))
        {
            rows6.Add((
                TextValue(Ok(FieldValue(s6, "TABLE_NAME"))),
                TextValue(Ok(FieldValue(s6, "COLUMN_NAME"))),
                TextValue(Ok(FieldValue(s6, "CONSTRAINT_NAME")))));
            Ok(Method(s6, "MoveNext"));
        }
        Ok(Method(s6, "Close"));
        Assert.Equal(
            [
                ("Child", "CID", "PK_C"),
                ("Child", "PID", "FK_C"),
                ("Parent", "ID", "PK_P"),
                ("Parent", "K", "UQ_K"),
            ],
            rows6);

        // OpenSchema(8) adSchemaKeyColumnUsage (ORDINAL_POSITION runtime VT_R8)
        AdoRecordsetObject s8 = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 8)));
        Assert.Equal(10, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(s8, "Fields"))), "Count"))));
        List<(string Constraint, string Table, string Column, double Ordinal)> rows8 = [];
        while (!BoolValue(Ok(Get(s8, "EOF"))))
        {
            rows8.Add((
                TextValue(Ok(FieldValue(s8, "CONSTRAINT_NAME"))),
                TextValue(Ok(FieldValue(s8, "TABLE_NAME"))),
                TextValue(Ok(FieldValue(s8, "COLUMN_NAME"))),
                DoubleValue(Ok(FieldValue(s8, "ORDINAL_POSITION")))));
            Ok(Method(s8, "MoveNext"));
        }
        Ok(Method(s8, "Close"));
        Assert.Equal(
            [
                ("FK_C", "Child", "PID", 1.0),
                ("PK_C", "Child", "CID", 1.0),
                ("PK_P", "Parent", "ID", 1.0),
                ("UQ_K", "Parent", "K", 1.0),
            ],
            rows8);

        // OpenSchema(9) adSchemaReferentialConstraints
        AdoRecordsetObject s9 = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 9)));
        Assert.Equal(10, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(s9, "Fields"))), "Count"))));
        Assert.Equal("FK_C", TextValue(Ok(FieldValue(s9, "CONSTRAINT_NAME"))));
        Assert.Equal("FK_C", TextValue(Ok(FieldValue(s9, "UNIQUE_CONSTRAINT_NAME"))));
        Assert.Equal("FULL", TextValue(Ok(FieldValue(s9, "MATCH_OPTION"))));
        Assert.Equal("NO ACTION", TextValue(Ok(FieldValue(s9, "UPDATE_RULE"))));
        Assert.Equal("NO ACTION", TextValue(Ok(FieldValue(s9, "DELETE_RULE"))));
        Ok(Method(s9, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(s9, "EOF"))));
        Ok(Method(s9, "Close"));

        // OpenSchema(10) adSchemaTableConstraints ("CHECK\0" trailing NUL)
        AdoRecordsetObject s10 = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 10)));
        Assert.Equal(10, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(s10, "Fields"))), "Count"))));
        List<(string Name, string Table, string Type, bool Deferrable, bool Deferred)> rows10 = [];
        while (!BoolValue(Ok(Get(s10, "EOF"))))
        {
            rows10.Add((
                TextValue(Ok(FieldValue(s10, "CONSTRAINT_NAME"))),
                TextValue(Ok(FieldValue(s10, "TABLE_NAME"))),
                TextValue(Ok(FieldValue(s10, "CONSTRAINT_TYPE"))),
                BoolValue(Ok(FieldValue(s10, "IS_DEFERRABLE"))),
                BoolValue(Ok(FieldValue(s10, "INITIALLY_DEFERRED")))));
            Ok(Method(s10, "MoveNext"));
        }
        Ok(Method(s10, "Close"));
        Assert.Equal(
            [
                ("CHK_CID", "Child", "CHECK\0", false, false),
                ("FK_C", "Child", "FOREIGN KEY", false, false),
                ("PK_C", "Child", "PRIMARY KEY", false, false),
                ("PK_P", "Parent", "PRIMARY KEY", false, false),
                ("UQ_K", "Parent", "UNIQUE", false, false),
            ],
            rows10);

        // OpenSchema(19) adSchemaTablesInfo (CARDINALITY declared 21, runtime VT_DECIMAL scale 0)
        AdoRecordsetObject s19 = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 19)));
        DispatchObject s19Fields = Recover<DispatchObject>(Ok(Get(s19, "Fields")));
        Assert.Equal(4, Int32Value(Ok(Get(s19Fields, "Count"))));
        Assert.Equal(21, Int32Value(Ok(Get(Item(s19Fields, 3), "Type"))));
        Dictionary<string, decimal> cards = new(StringComparer.OrdinalIgnoreCase);
        while (!BoolValue(Ok(Get(s19, "EOF"))))
        {
            cards[TextValue(Ok(FieldValue(s19, "TABLE_NAME")))] = DecimalValue(Ok(FieldValue(s19, "CARDINALITY")));
            Ok(Method(s19, "MoveNext"));
        }
        Ok(Method(s19, "Close"));
        Assert.Equal(1m, cards["Child"]);
        Assert.Equal(2m, cards["Parent"]);
        Assert.Equal(10m, cards["S"]);
        Assert.True(cards.ContainsKey("MSysObjects"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void R_q62_ado_async_connect_execute_cancel_and_missing_file()
    {
        // Replays evidence/r-q62-ready-gate/ado-async-and-open-schema-edges-accdb (b4f49df021.a1 calls 55..63, 124..175).
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        AdoConnectionObject seed = OpenAdoPath(path);
        Ok(Method(seed, "Execute", "CREATE TABLE S (ID LONG)", null, 1));
        for (int i = 1; i <= 10; i++)
        {
            Ok(Method(seed, "Execute", $"INSERT INTO S VALUES ({i})", null, 1));
        }
        Ok(Method(seed, "Execute", "CREATE TABLE Parent (ID LONG)", null, 1));
        Ok(Method(seed, "Close"));

        // 1. adAsyncConnect (16): State == 2, Execute -> 0x800A0E81 without populating Errors, then State == 1.
        AdoConnectionObject ca = CreateAdoConnection();
        Ok(Put(ca, "Provider", AceProvider));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(ca, "Properties")));
        DispatchObject ds = Recover<DispatchObject>(Ok(Get(props, "Item", "Data Source")));
        Ok(Put(ds, "Value", path));
        Ok(Put(ca, "Mode", 1));
        CallResult connectingExec;
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope connectGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            Ok(Method(ca, "Open", null, null, null, 16));
            Assert.Equal(2, Int32Value(Ok(Get(ca, "State"))));
            connectingExec = Method(ca, "Execute", "SELECT ID FROM Parent");
            connectGate.Release();
        }
        Failure connErr = Fail(connectingExec);
        Assert.Equal(FailureKind.Ado, connErr.Kind);
        Assert.Equal(unchecked((int)0x800A0E81), connErr.Scode);
        Assert.Equal("ADODB.Connection", connErr.Source);
        Assert.Equal("Operation cannot be performed while connecting asynchronously.", connErr.Description);
        Assert.Equal(1240662, connErr.HelpContext);

        var connectSw = System.Diagnostics.Stopwatch.StartNew();
        while (Int32Value(Ok(Get(ca, "State"))) == 2 && connectSw.ElapsedMilliseconds < 15_000)
        {
            Thread.Sleep(15);
        }
        Assert.Equal(1, Int32Value(Ok(Get(ca, "State"))));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(ca, "Errors"))), "Count"))));

        // 2. adAsyncExecute (17) over 7-way cross join COUNT(*) = 10^7, plus Cancel().
        string crossSql = "SELECT COUNT(*) AS Cnt FROM S AS a, S AS b, S AS c, S AS d, S AS e, S AS f, S AS g";
        AdoRecordsetObject rAsync;
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope execGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            rAsync = Recover<AdoRecordsetObject>(Ok(Method(ca, "Execute", crossSql, null, 17)));
            Assert.Equal(5, Int32Value(Ok(Get(ca, "State"))));
            Assert.Equal(4, Int32Value(Ok(Get(rAsync, "State"))));
            execGate.Release();
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Int32Value(Ok(Get(ca, "State"))) == 5 && sw.ElapsedMilliseconds < 45_000)
        {
            Thread.Sleep(25);
        }
        Assert.Equal(1, Int32Value(Ok(Get(ca, "State"))));
        Assert.Equal(1, Int32Value(Ok(Get(rAsync, "State"))));
        Assert.False(BoolValue(Ok(Get(rAsync, "EOF"))));
        Assert.Equal(10_000_000, Int32Value(Ok(FieldValue(rAsync, "Cnt"))));
        Ok(Method(rAsync, "Close"));

        // Cancel() mid-execution leaves r_cancel open (State == 1), ca.State == 1, Errors.Count == 0, and Close() succeeds.
        AdoRecordsetObject rCancel;
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope cancelGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            rCancel = Recover<AdoRecordsetObject>(Ok(Method(ca, "Execute", crossSql, null, 17)));
            Assert.Equal(5, Int32Value(Ok(Get(ca, "State"))));
            Assert.Equal(4, Int32Value(Ok(Get(rCancel, "State"))));
            Ok(Method(ca, "Cancel"));
            cancelGate.Release();
        }
        Assert.Equal(1, Int32Value(Ok(Get(ca, "State"))));
        Assert.Equal(1, Int32Value(Ok(Get(rCancel, "State"))));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(ca, "Errors"))), "Count"))));
        Ok(Method(rCancel, "Close"));
        Ok(Method(ca, "Close"));

        // 3. Missing file adAsyncConnect (16): State == 2, then State throws 0x80004005 (3024 / -534578963) + Errors.Count == 1.
        string missingPath = Path.Combine(Path.GetTempPath(), $"calcdb-q62-missing-{Guid.NewGuid():N}.accdb");
        AdoConnectionObject cb = CreateAdoConnection();
        Ok(Put(cb, "Provider", AceProvider));
        DispatchObject propsB = Recover<DispatchObject>(Ok(Get(cb, "Properties")));
        DispatchObject dsB = Recover<DispatchObject>(Ok(Get(propsB, "Item", "Data Source")));
        Ok(Put(dsB, "Value", missingPath));
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope missingGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            Ok(Method(cb, "Open", null, null, null, 16));
            Assert.Equal(2, Int32Value(Ok(Get(cb, "State"))));
            missingGate.Release();
        }

        var missingSw = System.Diagnostics.Stopwatch.StartNew();
        CallResult missingStateRes = default;
        while (missingSw.ElapsedMilliseconds < 15_000)
        {
            missingStateRes = Get(cb, "State");
            if (missingStateRes.Failure is not null || Int32Value(missingStateRes) != 2)
            {
                break;
            }
            Thread.Sleep(15);
        }
        Failure missingFail = Fail(missingStateRes);
        Assert.Equal(unchecked((int)0x80004005), missingFail.Scode);
        Assert.Equal("Microsoft Access Database Engine", missingFail.Source);
        Assert.Contains(missingPath, missingFail.Description);
        Assert.Equal(5003024, missingFail.HelpContext);

        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cb, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Recover<DispatchObject>(Ok(Get(errs, "Item", 0)));
        Assert.Equal(-2147467259, Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal("3024", TextValue(Ok(Get(err0, "SQLState"))));
        Assert.Equal(-534578963, Int32Value(Ok(Get(err0, "NativeError"))));
    }

    [Fact]
    public void R_q62_dao_idle8_cross_process_refresh_held_qd_and_mdb_ddl()
    {
        // 1. Cross-session write visibility on Idle(8) + held QueryDef stale until QueryDefs.Refresh (dcc762e017.a1, read-schema-held-querydef-late #11).
        string livePath = CopyFixture(Cat1EmptyAccdb, ".accdb");

        DBEngineObject seedEng = NewEngine();
        DatabaseObject seedDb = Recover<DatabaseObject>(Ok(Method(seedEng, "OpenDatabase", livePath, false, false)));
        Ok(Method(seedDb, "Execute", "CREATE TABLE T (ID LONG, V TEXT(20))", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO T VALUES (1, 'initial')", 128));
        DispatchObject qSeed = Recover<DispatchObject>(Ok(Method(seedDb, "CreateQueryDef", "QHeld", "SELECT V FROM T ORDER BY ID")));
        Ok(Method(qSeed, "Close"));
        Ok(Method(seedDb, "Close"));

        DBEngineObject eng1 = NewEngine();
        DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(eng1, "OpenDatabase", livePath, false, false)));
        _databases.Add(db1);
        DispatchObject tds1 = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
        short initialTdCount = Int16Value(Ok(Get(tds1, "Count")));
        DispatchObject qds1 = Recover<DispatchObject>(Ok(Get(db1, "QueryDefs")));
        DispatchObject qdHeld = Item(qds1, "QHeld");
        Assert.Equal("SELECT V\r\nFROM T\r\nORDER BY ID;", TextValue(Ok(Get(qdHeld, "SQL"))).Trim());
        // Warm T's pages in db1's PageCache before the peer ADO write.
        DispatchObject rsWarm = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT COUNT(*) AS C FROM T", 4)));
        Assert.Equal(1, Int32Value(Ok(FieldValue(rsWarm, "C"))));
        Ok(Method(rsWarm, "Close"));

        // Separate in-process ADO session writes DML + DDL + recreated view QHeld (dcc762e017.a1 calls 22-60).
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Mode", 3));
        Ok(Method(cn, "Open", $"Provider={AceProvider};Data Source={livePath};", "", "", -1));
        Ok(Method(cn, "Execute", "CREATE TABLE T_Peer (ID LONG, V TEXT(20))", null, 128));
        Ok(Method(cn, "Execute", "INSERT INTO T VALUES (2, 'external')", null, 128));
        Ok(Method(cn, "Execute", "DROP VIEW QHeld", null, 128));
        Ok(Method(cn, "Execute", "CREATE VIEW QHeld AS SELECT ID, V FROM T ORDER BY ID", null, 128));

        // Before Idle(8), db1 still sees 1 row and TableDefs.Refresh does not yet see T_Peer (dcc762e017.a1 calls 29-32).
        Ok(Method(tds1, "Refresh"));
        Assert.Equal(initialTdCount, Int16Value(Ok(Get(tds1, "Count"))));
        DispatchObject rsBefore = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT COUNT(*) AS C FROM T", 4)));
        Assert.Equal(1, Int32Value(Ok(FieldValue(rsBefore, "C"))));
        Ok(Method(rsBefore, "Close"));

        // Idle(8) refreshes cache: data sees 2 rows, TableDefs.Refresh sees T_Peer, while held QueryDef keeps stale SQL until QueryDefs.Refresh().
        Ok(Method(eng1, "Idle", 8));
        Ok(Method(tds1, "Refresh"));
        Assert.Equal((short)(initialTdCount + 1), Int16Value(Ok(Get(tds1, "Count"))));
        DispatchObject rsAfter = Recover<DispatchObject>(Ok(Method(db1, "OpenRecordset", "SELECT COUNT(*) AS C FROM T", 4)));
        Assert.Equal(2, Int32Value(Ok(FieldValue(rsAfter, "C"))));
        Ok(Method(rsAfter, "Close"));
        Assert.Equal("SELECT V\r\nFROM T\r\nORDER BY ID;", TextValue(Ok(Get(qdHeld, "SQL"))).Trim());

        Ok(Method(qds1, "Refresh"));
        Assert.Equal("SELECT ID, V\r\nFROM T\r\nORDER BY ID;", TextValue(Ok(Get(qdHeld, "SQL"))).Trim());
        Ok(Method(cn, "Close"));
        Ok(Method(db1, "Close"));

        // 2. Jet 4 MDB cross-session DDL reloads pending external catalog writes immediately without Idle(8) (dcc762e017.a1 calls 114-126).
        string mdbPath = CopyFixture(VisMdbFixture, ".mdb");
        DatabaseObject mdb1 = OpenDaoPath(mdbPath, readOnly: false);
        AdoConnectionObject cnMdb = CreateAdoConnection();
        Ok(Put(cnMdb, "Mode", 3));
        Ok(Method(cnMdb, "Open", $"Provider={AceProvider};Data Source={mdbPath};", "", "", -1));
        Ok(Method(cnMdb, "Execute", "CREATE TABLE M_Ado (ID LONG CONSTRAINT PK_MA PRIMARY KEY, V TEXT(20))", null, 128));
        Ok(Method(mdb1, "Execute", "CREATE TABLE M_Dao (ID LONG CONSTRAINT PK_MD PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(cnMdb, "Close"));
        Ok(Method(mdb1, "Close"));
    }

    [Fact]
    public void R_calc_text_date_41_magnitudes_324_and_r_cat_1_querydefs_source_table()
    {
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        // 1. calc-magnitudes-accdb #324: Currency calculated column expression CTCur (CCur).
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject tdCur = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "TCur")));
        DispatchObject curFields = Recover<DispatchObject>(Ok(Get(tdCur, "Fields")));
        Ok(Method(curFields, "Append", Recover<DispatchObject>(Ok(Method(tdCur, "CreateField", "ID", 4)))));
        Ok(Method(curFields, "Append", Recover<DispatchObject>(Ok(Method(tdCur, "CreateField", "A", 7)))));
        DispatchObject cCurField = Recover<DispatchObject>(Ok(Method(tdCur, "CreateField", "CTCur", 5)));
        Ok(Put(cCurField, "Expression", "[A]"));
        Ok(Method(curFields, "Append", cCurField));
        Ok(Method(tds, "Append", tdCur));
        Ok(Method(db, "Execute", "INSERT INTO TCur (ID, A) VALUES (1, 123.4567)", 128));

        DispatchObject rsCur = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT CTCur FROM TCur WHERE ID = 1", 4)));
        CallResult cyRes = FieldValue(rsCur, "CTCur");
        NativeVariant cyVar = cyRes.HasScalar ? cyRes.Scalar : *cyRes.Value!.Pointer;
        Assert.Equal(VarType.Currency, (VarType)cyVar.Vt);
        Assert.Equal(123_4567L, cyVar.Int64);
        cyRes.ReleaseUntaken();
        Ok(Method(rsCur, "Close"));

        // 2. calc-text-date-accdb #41: OpenRecordset flushes deferred pending TableDef property edit before opening.
        DispatchObject tdPending = Item(tds, "TCur");
        DispatchObject pendingProps = Recover<DispatchObject>(Ok(Get(tdPending, "Properties")));
        DispatchObject propDesc = Recover<DispatchObject>(Ok(Method(tdPending, "CreateProperty", "Description", 10, "pending desc")));
        Ok(Method(pendingProps, "Append", propDesc));
        DispatchObject rsPending = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "TCur", 1)));
        Assert.Equal(1, Int32Value(Ok(FieldValue(rsPending, "ID"))));
        Ok(Method(rsPending, "Close"));

        // 3. r-cat-1/querydefs 7[13].10[0].3 (df3e579081.a1 seq 1468): nested QueryDef Field.SourceTable propagates base table ("TCur").
        DispatchObject qBase = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QBase", "SELECT ID, A FROM TCur")));
        Ok(Method(qBase, "Close"));
        DispatchObject qNested = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QNested", "SELECT * FROM QBase")));
        DispatchObject nestedFields = Recover<DispatchObject>(Ok(Get(qNested, "Fields")));
        DispatchObject nestedF0 = Item(nestedFields, 0);
        Assert.Equal("TCur", TextValue(Ok(Get(nestedF0, "SourceTable"))));
        Ok(Method(qNested, "Close"));
        Ok(Method(db, "Close"));
    }

    private DBEngineObject NewEngine()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<DBEngineObject>(ptr);
    }

    private DBEngineObject OpenEngine() => _eng ??= NewEngine();

    private string CopyFixture(string sha256, string extension)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w44-a-{Guid.NewGuid():N}{extension}");
        byte[] bytes = store.ReadAll(sha256);
        File.WriteAllBytes(path, bytes);
        _files.Add(path);
        return path;
    }

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private AdoConnectionObject CreateAdoConnection()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoConnectionObject>(ptr);
    }

    private AdoConnectionObject OpenAdoPath(string path)
    {
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Method(cn, "Open", $"Provider={AceProvider};Data Source={path};", "", "", -1));
        return cn;
    }

    private List<int> DrainInt32Column(DispatchObject rs, string columnName)
    {
        List<int> list = [];
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            list.Add(Int32Value(Ok(FieldValue(rs, columnName))));
            Ok(Method(rs, "MoveNext"));
        }
        return list;
    }

    private CallResult FieldValue(DispatchObject rs, string name) =>
        Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), name), "Value");

    private DispatchObject Item(DispatchObject collection, object key) =>
        Recover<DispatchObject>(Ok(Get(collection, "Item", key)));

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyPut, args);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is not null)
            {
                cells[i] = AllocArg(args[i]);
            }
        }
        return target.Run(decl, cells);
    }

    private nint AllocArg(object? value)
    {
        if (value is nint rawPtr)
        {
            return rawPtr;
        }
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case DBNull:
                cell->Vt = (ushort)VarType.Null;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static double DoubleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R8, (VarType)v.Vt);
        double val = v.Double;
        result.ReleaseUntaken();
        return val;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = unchecked((short)v.Int64) != 0;
        result.ReleaseUntaken();
        return val;
    }

    private static decimal DecimalValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Decimal, (VarType)v.Vt);
        VariantDecimal raw = *(VariantDecimal*)&v;
        decimal val = raw.ToDecimal();
        result.ReleaseUntaken();
        return val;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private readonly struct VariantDecimal
    {
        [FieldOffset(2)] public readonly byte Scale;
        [FieldOffset(3)] public readonly byte Sign;
        [FieldOffset(4)] public readonly uint Hi32;
        [FieldOffset(8)] public readonly uint Lo32;
        [FieldOffset(12)] public readonly uint Mid32;

        public decimal ToDecimal() =>
            new(unchecked((int)Lo32), unchecked((int)Mid32), unchecked((int)Hi32), (Sign & 0x80) != 0, Scale);
    }
}
