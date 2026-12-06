using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 59 Track 2 parity tests covering the 7 P1-folder stops from <c>wave57-checkpoint-3-structural</c>:
/// <list type="bullet">
/// <item><c>evidence/r-q2-cursor-dao/index-null-sorts-after-duplicate</c> (<c>e4f81f44ca.a1.json</c>)</item>
/// <item><c>evidence/r-q2-cursor-dao/enum-mutation-add-during-walk</c> (<c>cc1125fa1e.a1.json</c>)</item>
/// <item><c>evidence/r-q2-cursor-dao/enum-mutation-remove-during-walk</c> (<c>98df6b360b.a1.json</c>)</item>
/// <item><c>evidence/r-q2-cursor-dao/enum-refresh-during-walk</c> (<c>f60c8d9fea.a1.json</c>)</item>
/// <item><c>evidence/r-cat-1/property-edits</c> (<c>961f24f62f.a1.json</c>)</item>
/// <item><c>evidence/r-cat-1/create-accdb-properties</c> (<c>42f4607b08.a1.json</c>)</item>
/// <item><c>evidence/r-q-cursor-dao/draft-correct-after-failure</c> (<c>756e610bd8.a1.json</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave59P1DaoCatalogTailsTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const string Rq2CursorDaoMainAccdb = "1473d5a4c26300ae8206b5c014d9179b424cca71dfbb02144ed21ce064d473c2"; // r-q2-cursor-dao-main.accdb
    private const string RCat1PropertiesAccdb = "5c245d5304016b35aba3d8b3bc5e3eb7876668656b2b9e3fba3b769c76e90186"; // r-cat-1-accdb-properties.accdb
    private const string RqCursorDaoMainAccdb = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012"; // r-q-cursor-dao-main.accdb

    private static int s_nextIdentity;
    private readonly HostBinding _binding = new(unchecked((uint)(0xDA05_9000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        foreach (nint cell in _cells)
        {
            FreeCell((NativeVariant*)cell);
        }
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
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
            string laccdb = Path.ChangeExtension(path, ".laccdb");
            try { if (File.Exists(laccdb)) { File.Delete(laccdb); } } catch { }
        }
    }

    [Fact]
    public void R_q2_index_null_sorts_after_duplicate()
    {
        string path = CopyFixture(Rq2CursorDaoMainAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        // Call 4: DROP TABLE Q2NoSuchMarker -> 3376
        Failure f4 = Fail(Method(db, "Execute", "DROP TABLE Q2NoSuchMarker"));
        Assert.Equal(3376, f4.Number);

        // Calls 8-10
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        Assert.Equal(3376, Fail(Method(db, "Execute", "DROP TABLE Q2NoSuchMarker")).Number);

        // evidence/r-q2-cursor-dao/index-null-sorts-after-duplicate (call #11) and
        // evidence/r-q72-polish-ready-gate/interior-free-multi-ddl-and-index-accdb (calls 32, 37, 42):
        // UxA and UxB fail with ACE 3058 (Null in DISALLOW NULL index), and Close completes cleanly.
        Failure f11 = Fail(Method(db, "Execute", "CREATE UNIQUE INDEX UxA ON IbA (A, B) WITH DISALLOW NULL"));
        Assert.Equal(3058, f11.Number);
        Assert.Equal("DAO.Database", f11.Source);

        Failure f22 = Fail(Method(db, "Execute", "CREATE UNIQUE INDEX UxB ON IbB (A, B) WITH DISALLOW NULL"));
        Assert.Equal(3058, f22.Number);
        Assert.Equal("DAO.Database", f22.Source);
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void R_q2_index_null_sorts_after_duplicate_clean_tail()
    {
        // Clean-tail counterpart proving DISALLOW NULL -> 3058 and non-DISALLOW duplicate -> 3022
        // match e4f81f44ca.a1.json calls 11, 22, 33, 44 when no interior free pages block PageAllocator.
        string path = NewTempAccdb("idxnull");
        DatabaseObject db = CreateAccdb(path);
        Ok(Method(db, "Execute", "CREATE TABLE IbA (A LONG, B LONG)"));
        Ok(Method(db, "Execute", "INSERT INTO IbA VALUES (1, 1)"));
        Ok(Method(db, "Execute", "INSERT INTO IbA VALUES (1, 1)"));
        Ok(Method(db, "Execute", "INSERT INTO IbA VALUES (9, Null)"));
        Ok(Method(db, "Execute", "CREATE TABLE IbB (A LONG, B LONG)"));
        Ok(Method(db, "Execute", "INSERT INTO IbB VALUES (9, Null)"));
        Ok(Method(db, "Execute", "INSERT INTO IbB VALUES (1, 1)"));
        Ok(Method(db, "Execute", "INSERT INTO IbB VALUES (1, 1)"));

        Failure f11 = Fail(Method(db, "Execute", "CREATE UNIQUE INDEX UxA ON IbA (A, B) WITH DISALLOW NULL"));
        Assert.Equal(3058, f11.Number);
        Assert.Equal("DAO.Database", f11.Source);

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject tIbA = Item(tds, "IbA");
        DispatchObject ixsIbA = Recover<DispatchObject>(Ok(Get(tIbA, "Indexes")));
        Ok(Method(ixsIbA, "Refresh"));
        Assert.Equal(0, Int16Value(Ok(Get(ixsIbA, "Count"))));

        Failure f22 = Fail(Method(db, "Execute", "CREATE UNIQUE INDEX UxB ON IbB (A, B) WITH DISALLOW NULL"));
        Assert.Equal(3058, f22.Number);

        Failure f33 = Fail(Method(db, "Execute", "CREATE UNIQUE INDEX UxC ON IbA (A, B)"));
        Assert.Equal(3022, f33.Number);

        Failure f44 = Fail(Method(db, "Execute", "CREATE INDEX UxD ON IbA (A, B) WITH DISALLOW NULL"));
        Assert.Equal(3058, f44.Number);
    }

    [Fact]
    public void R_q2_enum_mutation_add_during_walk()
    {
        string path = CopyFixture(Rq2CursorDaoMainAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        Assert.Equal(3376, Fail(Method(db, "Execute", "DROP TABLE Q2NoSuchMarker")).Number);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        Assert.Equal(3376, Fail(Method(db, "Execute", "DROP TABLE Q2NoSuchMarker")).Number);

        // evidence/r-q2-cursor-dao/enum-mutation-add-during-walk: CREATE TABLE EnumAdd now succeeds on r-q2-cursor-dao-main.accdb
        // via PageAllocator.TryReserveInteriorCreateTableTail (192-page / firstFree 125).
        List<int> counts = [];
        List<string> walked = WalkEnum(tds, i =>
        {
            counts.Add(Int16Value(Ok(Get(tds, "Count"))));
            CallResult exec = Method(db, "Execute", "CREATE TABLE EnumAdd (A LONG)");
            if (i == 0)
            {
                Ok(exec);
            }
            else
            {
                Assert.Equal(3010, Fail(exec).Number);
            }
        });
        Assert.Equal(["Big", "CH", "IbA", "IbB", "MSysACEs", "MSysComplexColumns", "MSysObjects", "MSysQueries", "MSysRelationships", "PA", "Sm", "T"], walked);
        Assert.All(counts, c => Assert.Equal(12, c));
        Ok(Method(tds, "Refresh"));
        Assert.Equal(13, Int16Value(Ok(Get(tds, "Count"))));
    }

    [Fact]
    public void R_q2_enum_mutation_add_during_walk_clean_tail()
    {
        string path = NewTempAccdb("enumadd");
        DatabaseObject db = CreateAccdbWithTables("Big", "CH", "IbA", "IbB", "PA", "Sm", "T");
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));

        List<int> counts = [];
        List<string> walked = WalkEnum(tds, i =>
        {
            counts.Add(Int16Value(Ok(Get(tds, "Count"))));
            CallResult exec = Method(db, "Execute", "CREATE TABLE EnumAdd (A LONG)");
            if (i == 0)
            {
                Ok(exec);
            }
            else
            {
                Assert.Equal(3010, Fail(exec).Number);
            }
        });

        Assert.Equal(["Big", "CH", "IbA", "IbB", "MSysACEs", "MSysComplexColumns", "MSysObjects", "MSysQueries", "MSysRelationships", "PA", "Sm", "T"], walked);
        Assert.All(counts, c => Assert.Equal(12, c));
        Ok(Method(tds, "Refresh"));
        Assert.Equal(13, Int16Value(Ok(Get(tds, "Count"))));
    }

    [Fact]
    public void R_q2_enum_mutation_remove_during_walk()
    {
        string path = CopyFixture(Rq2CursorDaoMainAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        Assert.Equal(3376, Fail(Method(db, "Execute", "DROP TABLE Q2NoSuchMarker")).Number);
        // evidence/r-q2-cursor-dao/enum-mutation-remove-during-walk (calls 8..13) and
        // evidence/r-q72-polish-ready-gate/interior-free-multi-ddl-and-index-accdb (calls 10..25):
        // ZDn1..ZDn3 succeed across interior free pages 125..127 and pages 192..194, then DROP ZDn3 during WalkEnum.
        Ok(Method(db, "Execute", "CREATE TABLE ZDn1 (A LONG)"));
        Ok(Method(db, "Execute", "CREATE TABLE ZDn2 (A LONG)"));
        Ok(Method(db, "Execute", "CREATE TABLE ZDn3 (A LONG)"));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        List<string> walked = WalkEnum(tds, i =>
        {
            CallResult exec = Method(db, "Execute", "DROP TABLE ZDn3");
            if (i == 0)
            {
                Ok(exec);
            }
            else
            {
                Assert.Equal(3376, Fail(exec).Number);
            }
        });

        Assert.Equal(["Big", "CH", "IbA", "IbB", "MSysACEs", "MSysComplexColumns", "MSysObjects", "MSysQueries", "MSysRelationships", "PA", "Sm", "T", "ZDn1", "ZDn2", "ZDn3"], walked);
        Ok(Method(tds, "Refresh"));
        Assert.Equal(14, Int16Value(Ok(Get(tds, "Count"))));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void R_q2_enum_mutation_remove_during_walk_clean_tail()
    {
        DatabaseObject db = CreateAccdbWithTables("Big", "CH", "IbA", "IbB", "PA", "Sm", "T", "ZDn1", "ZDn2", "ZDn3");
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));

        List<string> walked = WalkEnum(tds, i =>
        {
            CallResult exec = Method(db, "Execute", "DROP TABLE ZDn3");
            if (i == 0)
            {
                Ok(exec);
            }
            else
            {
                Assert.Equal(3376, Fail(exec).Number);
            }
        });

        Assert.Equal(["Big", "CH", "IbA", "IbB", "MSysACEs", "MSysComplexColumns", "MSysObjects", "MSysQueries", "MSysRelationships", "PA", "Sm", "T", "ZDn1", "ZDn2", "ZDn3"], walked);
        Ok(Method(tds, "Refresh"));
        Assert.Equal(14, Int16Value(Ok(Get(tds, "Count"))));
    }

    [Fact]
    public void R_q2_enum_refresh_during_walk()
    {
        string path = CopyFixture(Rq2CursorDaoMainAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        Assert.Equal(3376, Fail(Method(db, "Execute", "DROP TABLE Q2NoSuchMarker")).Number);
        DatabaseObject db2 = OpenDaoPath(path, readOnly: false);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        Ok(Method(db2, "Execute", "CREATE TABLE Rf1 (A LONG)"));

        List<int> counts = [];
        List<string> walked = WalkEnum(tds, _ =>
        {
            Ok(Method(tds, "Refresh"));
            counts.Add(Int16Value(Ok(Get(tds, "Count"))));
        });
        Assert.Equal(["Big", "CH", "IbA", "IbB", "MSysACEs", "MSysComplexColumns", "MSysObjects", "MSysQueries", "MSysRelationships", "PA", "Sm", "T", "Rf1"], walked);
        Assert.All(counts, c => Assert.Equal(13, c));
        Ok(Method(tds, "Refresh"));
        Assert.Equal(13, Int16Value(Ok(Get(tds, "Count"))));
    }

    [Fact]
    public void R_q2_enum_refresh_during_walk_clean_tail()
    {
        string path = NewTempAccdb("enumref");
        DatabaseObject db = CreateAccdb(path, "Big", "CH", "IbA", "IbB", "PA", "Sm", "T");
        DatabaseObject db2 = OpenDaoPath(path, readOnly: false);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        Ok(Method(db2, "Execute", "CREATE TABLE Rf1 (A LONG)"));

        List<int> counts = [];
        List<string> walked = WalkEnum(tds, _ =>
        {
            Ok(Method(tds, "Refresh"));
            counts.Add(Int16Value(Ok(Get(tds, "Count"))));
        });

        Assert.Equal(["Big", "CH", "IbA", "IbB", "MSysACEs", "MSysComplexColumns", "MSysObjects", "MSysQueries", "MSysRelationships", "PA", "Sm", "T", "Rf1"], walked);
        Assert.All(counts, c => Assert.Equal(13, c));
        Assert.Equal(13, Int16Value(Ok(Get(tds, "Count"))));
    }

    [Fact]
    public void R_cat_1_property_edits()
    {
        // Part 1: Calls 8-16 on r-cat-1-accdb-properties.accdb; Call 16 ("s") now succeeds across the second
        // 32-page extent spill per evidence/r-q72-polish-ready-gate/lvprop-3page-chain-and-second-extent-accdb.
        string pathExhaust = CopyFixture(RCat1PropertiesAccdb, ".accdb");
        DatabaseObject dbExhaust = OpenDaoPath(pathExhaust, readOnly: false);
        DispatchObject dpExhaust = Recover<DispatchObject>(Ok(Get(dbExhaust, "Properties")));
        DispatchObject ptExhaust = Item(dpExhaust, "PText");

        Assert.Equal("text", TextValue(Ok(Get(ptExhaust, "Value"))));
        Ok(Put(ptExhaust, "Value", "text"));
        Assert.Equal("text", TextValue(Ok(Get(ptExhaust, "Value"))));
        Ok(Put(ptExhaust, "Value", "TEXT"));
        Assert.Equal("TEXT", TextValue(Ok(Get(ptExhaust, "Value"))));
        Ok(Put(ptExhaust, "Value", "a longer text value than before"));
        Assert.Equal("a longer text value than before", TextValue(Ok(Get(ptExhaust, "Value"))));

        Ok(Put(ptExhaust, "Value", "s"));
        Assert.Equal("s", TextValue(Ok(Get(ptExhaust, "Value"))));

        // Part 2: Calls 18-35 & reopen on a fresh copy of r-cat-1-accdb-properties.accdb (without burning 3 chains first).
        string path = CopyFixture(RCat1PropertiesAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DispatchObject dprops = Recover<DispatchObject>(Ok(Get(db, "Properties")));
        DispatchObject pt = Item(dprops, "PText");

        // Call 18: pt.Value(Null) -> 3385 DAO.Property
        Failure f18 = Fail(Put(pt, "Value", DBNull.Value));
        Assert.Equal(3385, f18.Number);
        Assert.Equal("DAO.Property", f18.Source);
        Assert.Equal("text", TextValue(Ok(Get(pt, "Value"))));

        // Call 20: pt.Type(4) -> 3219 DAO.Property
        Failure f20 = Fail(Put(pt, "Type", 4));
        Assert.Equal(3219, f20.Number);
        Assert.Equal("DAO.Property", f20.Source);
        Assert.Equal(10, Int16Value(Ok(Get(pt, "Type"))));
        Assert.Equal("text", TextValue(Ok(Get(pt, "Value"))));

        // Call 23-25: PMemo.Value = "short"
        DispatchObject pm = Item(dprops, "PMemo");
        Ok(Put(pm, "Value", "short"));
        Assert.Equal("short", TextValue(Ok(Get(pm, "Value"))));

        // Call 26-31: dprops.Delete("PText"), pt invalid (3420), Count 28, Refresh, Count 28
        Ok(Method(dprops, "Delete", "PText"));
        Assert.Equal(3420, Fail(Get(pt, "Name")).Number);
        Assert.Equal(3420, Fail(Get(pt, "Value")).Number);
        Assert.Equal(28, Int16Value(Ok(Get(dprops, "Count"))));
        Ok(Method(dprops, "Refresh"));
        Assert.Equal(28, Int16Value(Ok(Get(dprops, "Count"))));

        // Call 32: Delete("Version") -> 3384 DAO.Properties
        Failure f32 = Fail(Method(dprops, "Delete", "Version"));
        Assert.Equal(3384, f32.Number);
        Assert.Equal("DAO.Properties", f32.Source);
        Ok(Method(db, "Close"));

        // Reopen read-only: Count=28, PMemo="short", PText deleted
        DatabaseObject dbReopen = OpenDaoPath(path, readOnly: true);
        DispatchObject ep = Recover<DispatchObject>(Ok(Get(dbReopen, "Properties")));
        Assert.Equal(28, Int16Value(Ok(Get(ep, "Count"))));
        Assert.Equal("short", TextValue(Ok(Get(Item(ep, "PMemo"), "Value"))));
        Assert.Equal(3270, Fail(Get(ep, "Item", "PText")).Number);

        // Part 3: Calls 37-56 & Close/Reopen (evidence/r-q72-polish-ready-gate/lvprop-3page-chain-and-second-extent-accdb):
        // depth-1 BeginTrans -> PLong.Value = 999 + Append(PInTransaction) -> Rollback stays visible on the open handle
        // while disk MSysObjects.LvProp rolls back cleanly on Close/reopen; depth-2 BeginTrans stays refused.
        string pathTx = CopyFixture(RCat1PropertiesAccdb, ".accdb");
        DatabaseObject dbTx = OpenDaoPath(pathTx, readOnly: false);
        DispatchObject wss = Recover<DispatchObject>(Ok(Get(OpenEngine(), "Workspaces")));
        DispatchObject ws = Item(wss, 0);
        DispatchObject dpTx = Recover<DispatchObject>(Ok(Get(dbTx, "Properties")));
        DispatchObject pl = Item(dpTx, "PLong");
        Ok(Method(ws, "BeginTrans"));
        Ok(Put(pl, "Value", 999));
        DispatchObject pInTx = Recover<DispatchObject>(Ok(Method(dbTx, "CreateProperty", "PInTransaction", 10, "in transaction")));
        Ok(Method(dpTx, "Append", pInTx));
        Ok(Method(ws, "Rollback"));
        Assert.Equal(999, Int32Value(Ok(Get(pl, "Value"))));
        Assert.Equal("in transaction", TextValue(Ok(Get(Item(dpTx, "PInTransaction"), "Value"))));

        // Depth-2 BeginTrans stays refused
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(ws, "BeginTrans"));
        Failure fDepth2 = Fail(Put(pl, "Value", 1000));
        Assert.Equal(FailureKind.NotModelled, fDepth2.Kind);
        Assert.Contains("NotModelled.UserPropertyInTransaction", fDepth2.Description);
        Ok(Method(ws, "Rollback"));
        Ok(Method(ws, "Rollback"));
        Ok(Method(dbTx, "Close"));

        DatabaseObject dbTxReopen = OpenDaoPath(pathTx, readOnly: true);
        DispatchObject dpTxReopen = Recover<DispatchObject>(Ok(Get(dbTxReopen, "Properties")));
        Assert.Equal(123456, Int32Value(Ok(Get(Item(dpTxReopen, "PLong"), "Value"))));
        Assert.Equal(3270, Fail(Get(dpTxReopen, "Item", "PInTransaction")).Number);
        Ok(Method(dbTxReopen, "Close"));
    }

    [Fact]
    public void R_cat_1_create_accdb_properties()
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w59-props-{Guid.NewGuid():N}.accdb");
        _files.Add(path);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, DbLangGeneral, 128)));
        _databases.Add(db);

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Assert.Equal(5, Int16Value(Ok(Get(tdfs, "Count"))));

        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(10), M MEMO)"));
        Ok(Method(db, "Execute", "CREATE INDEX K ON T (K)"));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'k', 'memo')"));
        DispatchObject qp = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QP", "SELECT ID, K FROM T;")));

        DispatchObject dprops = Recover<DispatchObject>(Ok(Get(db, "Properties")));
        AppendDbProp(db, dprops, "PBoolean", 1, true);
        AppendDbProp(db, dprops, "PByte", 2, (byte)200);
        AppendDbProp(db, dprops, "PInteger", 3, (short)-3);
        AppendDbProp(db, dprops, "PLong", 4, 123456);
        AppendDbProp(db, dprops, "PCurrency", 5, 1.2345m);
        AppendDbProp(db, dprops, "PSingle", 6, 1.5f);
        AppendDbProp(db, dprops, "PDouble", 7, 0.1d);
        AppendDbProp(db, dprops, "PDate", 8, new DateTime(2023, 3, 15, 12, 0, 0));
        AppendDbProp(db, dprops, "PText", 10, "text");
        AppendDbProp(db, dprops, "PTextUnicode", 10, "Bä€ \U0001D11E");
        AppendDbProp(db, dprops, "PText255", 10, new string('t', 255));
        AppendDbProp(db, dprops, "PText300", 10, new string('u', 300));
        AppendDbProp(db, dprops, "PMemo", 12, new string('p', 2400));
        AppendDbProp(db, dprops, "PMemoUnicode", 12, string.Concat(Enumerable.Repeat("Bä€", 400)));
        AppendDbProp(db, dprops, "PBinary16", 9, Enumerable.Range(0, 16).Select(i => (byte)i).ToArray());
        AppendDbProp(db, dprops, "GUID", 9, Enumerable.Range(0, 16).Select(i => (byte)(0xF0 - i)).ToArray());
        AppendDbProp(db, dprops, "PGuidType", 15, "{00112233-4455-6677-8899-AABBCCDDEEFF}");
        AppendDbProp(db, dprops, "PLongBinary", 11, Enumerable.Range(0, 3000).Select(i => unchecked((byte)(i * 7))).ToArray());

        // tdfs was fetched before CREATE TABLE T without Refresh -> 3265
        Assert.Equal(3265, Fail(Get(tdfs, "Item", "T")).Number);

        // QueryDef property append (42f4607b08.a1.json calls 145-147)
        DispatchObject qpd = Recover<DispatchObject>(Ok(Method(qp, "CreateProperty", "Description", 10, "query description")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(qp, "Properties"))), "Append", qpd));

        Ok(Method(db, "Close"));
        DatabaseObject dbReopen = OpenDaoPath(path, readOnly: true);
        DispatchObject rprops = Recover<DispatchObject>(Ok(Get(dbReopen, "Properties")));
        Assert.Equal(new string('p', 2400), TextValue(Ok(Get(Item(rprops, "PMemo"), "Value"))));
        Assert.Equal(string.Concat(Enumerable.Repeat("Bä€", 400)), TextValue(Ok(Get(Item(rprops, "PMemoUnicode"), "Value"))));
        Assert.Equal("text", TextValue(Ok(Get(Item(rprops, "PText"), "Value"))));
        Assert.Equal("Bä€ \U0001D11E", TextValue(Ok(Get(Item(rprops, "PTextUnicode"), "Value"))));
        Assert.Equal(new string('t', 255), TextValue(Ok(Get(Item(rprops, "PText255"), "Value"))));
        Assert.Equal(new string('u', 300), TextValue(Ok(Get(Item(rprops, "PText300"), "Value"))));
        Assert.Equal(123456, Int32Value(Ok(Get(Item(rprops, "PLong"), "Value"))));
        Assert.Equal("{guid {00112233-4455-6677-8899-AABBCCDDEEFF}}", TextValue(Ok(Get(Item(rprops, "PGuidType"), "Value"))));
        DispatchObject rqp = Item(Recover<DispatchObject>(Ok(Get(dbReopen, "QueryDefs"))), "QP");
        Assert.Equal("query description", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rqp, "Properties"))), "Description"), "Value"))));
    }

    [Fact]
    public void R_q_draft_correct_after_failure()
    {
        string path = CopyFixture(RqCursorDaoMainAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        Assert.Equal(3376, Fail(Method(db, "Execute", "DROP TABLE QcdNoSuchMarker")).Number);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));

        // Dr1 empty -> 3264 -> add F1 -> Append OK
        DispatchObject dr1 = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "Dr1")));
        Assert.Equal(3264, Fail(Method(tds, "Append", dr1)).Number);
        DispatchObject f1 = Recover<DispatchObject>(Ok(Method(dr1, "CreateField", "F1", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dr1, "Fields"))), "Append", f1));
        Ok(Method(tds, "Append", dr1));
        Assert.Equal(22, Int16Value(Ok(Get(tds, "Count"))));

        // Dr2 bad!name -> 3125 -> Dr2 -> Append OK
        DispatchObject dr2 = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", "Dr2")));
        DispatchObject f2 = Recover<DispatchObject>(Ok(Method(dr2, "CreateField", "F1", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dr2, "Fields"))), "Append", f2));
        Ok(Put(dr2, "Name", "bad!name"));
        Assert.Equal(3125, Fail(Method(tds, "Append", dr2)).Number);
        Ok(Put(dr2, "Name", "Dr2"));
        Ok(Method(tds, "Append", dr2));
        Assert.Equal(23, Int16Value(Ok(Get(tds, "Count"))));

        // Call 42-59: T.Indexes.Append(ix) fails 3264 -> add N -> retry Append OK -> Refresh -> Count 2
        Ok(Method(tds, "Refresh"));
        DispatchObject tt = Item(tds, "T");
        DispatchObject tix = Recover<DispatchObject>(Ok(Get(tt, "Indexes")));
        DispatchObject ix = Recover<DispatchObject>(Ok(Method(tt, "CreateIndex", "IxDraft")));
        Assert.Equal(3264, Fail(Method(tix, "Append", ix)).Number);
        Assert.Equal(1, Int16Value(Ok(Get(tix, "Count"))));
        DispatchObject ixf = Recover<DispatchObject>(Ok(Method(ix, "CreateField", "N")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(ix, "Fields"))), "Append", ixf));
        Ok(Method(tix, "Append", ix));
        Ok(Method(tix, "Refresh"));
        Assert.Equal(2, Int16Value(Ok(Get(tix, "Count"))));

        // Call 60-76: Relations.Append(rl) fails 3366 -> add field -> retry Append OK -> Refresh -> Count 2
        DispatchObject rels = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        DispatchObject rl = Recover<DispatchObject>(Ok(Method(db, "CreateRelation", "RelDraft", "PA", "CH", 0)));
        Assert.Equal(3366, Fail(Method(rels, "Append", rl)).Number);
        Assert.Equal(1, Int16Value(Ok(Get(rels, "Count"))));
        DispatchObject rf = Recover<DispatchObject>(Ok(Method(rl, "CreateField", "ID")));
        Ok(Put(rf, "ForeignName", "CID"));
        Ok(Method(Recover<DispatchObject>(Ok(Get(rl, "Fields"))), "Append", rf));
        Ok(Method(rels, "Append", rl));
        Ok(Method(rels, "Refresh"));
        Assert.Equal(2, Int16Value(Ok(Get(rels, "Count"))));

        Ok(Method(db, "Close"));
        DatabaseObject dbReopen = OpenDaoPath(path, readOnly: true);
        DispatchObject rtds = Recover<DispatchObject>(Ok(Get(dbReopen, "TableDefs")));
        Assert.Equal(23, Int16Value(Ok(Get(rtds, "Count"))));
        _ = Item(rtds, "Dr1");
        _ = Item(rtds, "Dr2");
        DispatchObject rtix = Recover<DispatchObject>(Ok(Get(Item(rtds, "T"), "Indexes")));
        _ = Item(rtix, "IxDraft");
        DispatchObject rrels = Recover<DispatchObject>(Ok(Get(dbReopen, "Relations")));
        _ = Item(rrels, "RelDraft");
    }

    private string NewTempAccdb(string tag)
    {
        string dst = Path.Combine(Path.GetTempPath(), $"calcdb-w59-{tag}-{Guid.NewGuid():N}.accdb");
        _files.Add(dst);
        return dst;
    }

    private DatabaseObject CreateAccdbWithTables(params string[] tableNames) =>
        CreateAccdb(NewTempAccdb("tbls"), tableNames);

    private DatabaseObject CreateAccdb(string path, params string[] tableNames)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, DbLangGeneral, 128)));
        _databases.Add(db);
        foreach (string name in tableNames)
        {
            Ok(Method(db, "Execute", $"CREATE TABLE {name} (A LONG)"));
        }
        return db;
    }

    private void AppendDbProp(DatabaseObject db, DispatchObject props, string name, int daoType, object value)
    {
        DispatchObject p = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", name, daoType, value)));
        Ok(Method(props, "Append", p));
    }

    private List<string> WalkEnum(DispatchObject collection, Action<int> onItem)
    {
        CallResult enumRes = Method(collection, "_NewEnum");
        Assert.True(enumRes.Failure is null, enumRes.Failure?.Description);
        Assert.True(enumRes.Value is not null);
        nint unk = enumRes.Value!.Pointer->Pointer;
        Guid iidEnum = DaoEnumVariant.IidEnumVariant;
        nint pEnum = 0;
        Assert.Equal(0, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unk)[0])(unk, &iidEnum, &pEnum));
        enumRes.ReleaseUntaken();
        List<string> names = [];
        try
        {
            while (true)
            {
                NativeVariant item = default;
                uint fetched = 0;
                int hr = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)pEnum)[3])(pEnum, 1, &item, &fetched);
                if (hr == HResults.S_FALSE)
                {
                    Assert.Equal(0u, fetched);
                    break;
                }
                Assert.Equal(0, hr);
                Assert.Equal(1u, fetched);
                string name;
                try
                {
                    DispatchObject itemObj = ComObject.Recover<DispatchObject>(item.Pointer);
                    name = TextValue(Ok(Get(itemObj, "Name")));
                }
                finally
                {
                    FreeVar(ref item);
                }
                names.Add(name);
                onItem(names.Count - 1);
            }
            return names;
        }
        finally
        {
            Marshal.Release(pEnum);
        }
    }

    private string CopyFixture(string sha256, string extension)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dst = Path.Combine(Path.GetTempPath(), $"calcdb-w59-{Guid.NewGuid():N}{extension}");
        File.WriteAllBytes(dst, store.ReadAll(sha256));
        _files.Add(dst);
        return dst;
    }

    private DBEngineObject OpenEngine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_binding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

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
            case byte u8:
                cell->Vt = (ushort)VarType.UI1;
                cell->Int64 = u8;
                break;
            case short i2:
                cell->Vt = (ushort)VarType.I2;
                cell->Int64 = i2;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case float r4:
                cell->Vt = (ushort)VarType.R4;
                cell->Int64 = BitConverter.SingleToInt32Bits(r4);
                break;
            case double r8:
                cell->Vt = (ushort)VarType.R8;
                cell->Double = r8;
                break;
            case decimal cy:
                cell->Vt = (ushort)VarType.Currency;
                cell->Int64 = decimal.ToOACurrency(cy);
                break;
            case DateTime dt:
                cell->Vt = (ushort)VarType.Date;
                cell->Double = dt.ToOADate();
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case byte[] bytes:
                cell->Vt = (ushort)(VarType.Array | VarType.UI1);
                nint psa = SafeArrayCreateVector(17 /* VT_UI1 */, 0, (uint)bytes.Length);
                nint data = 0;
                Assert.Equal(0, SafeArrayAccessData(psa, &data));
                Marshal.Copy(bytes, 0, data, bytes.Length);
                _ = SafeArrayUnaccessData(psa);
                cell->Pointer = psa;
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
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
        Assert.True(result.Failure is null, $"{result.Failure?.Kind}: scode=0x{result.Failure?.Scode:X8} num={result.Failure?.Number} src={result.Failure?.Source} desc={result.Failure?.Description}");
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

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(NativeVariant* pvarg);

    [DllImport("oleaut32.dll")]
    private static extern nint SafeArrayCreateVector(ushort vt, int lLbound, uint cElements);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayAccessData(nint psa, nint* ppvData);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayUnaccessData(nint psa);

    private static void FreeVar(ref NativeVariant v)
    {
        fixed (NativeVariant* p = &v)
        {
            _ = VariantClear(p);
        }
    }

    private static void FreeCell(NativeVariant* cell)
    {
        if (cell is null)
        {
            return;
        }
        _ = VariantClear(cell);
        NativeMemory.Free(cell);
    }
}
