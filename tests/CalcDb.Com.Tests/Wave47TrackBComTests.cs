using System.Buffers.Binary;
using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 47 Track B Phase 2 DAO/SQL COM parity tests covering <c>evidence/r-q65-ready-gate/</c>:
/// <list type="bullet">
/// <item><c>percent-position-small-and-outer-rollback-accdb</c> (<c>6f38ad30ea.a1</c>): single-leaf indexed <c>PercentPosition</c> steps (<c>S4</c>/<c>S6</c>/<c>S8</c>/<c>S10</c>) + post-<c>Delete</c> peek and nested non-AutoNumber outer <c>Rollback</c> (<c>TNonAuto</c>).</item>
/// <item><c>edit-publication-counter-and-rules-accdb-mdb</c> (<c>e3b7830578.a1</c>): <c>DX1</c> <c>3022</c> Counter ticket consumption, exclusive/shared ACCDB <c>CreateQueryDef</c> + <c>Properties.Append</c>, and stale <c>ValidationRule</c> <c>3799</c>.</item>
/// <item><c>schemawriter-mdb-props-and-validation-accdb-mdb</c> (<c>4b4dd3ec69.a1</c>): exclusive/shared MDB <c>Properties.Append</c>.</item>
/// <item><c>complex-fields-bookmark-and-appendonly-edges-accdb</c> (<c>18c6720253.a1</c>): populated <c>Field.AppendOnly = True</c> backfill + updates + <c>AppendOnly = False</c>.</item>
/// <item><c>lithuanian-collation-like-order-and-czech-compact-accdb</c> (<c>61637487c6.a1</c>): Lithuanian <c>0x0427</c> <c>IX_K</c>, <c>LIKE 'a*'</c>, range <c>&gt;= 'i' AND &lt; 'k'</c>, and Czech <c>0x0405</c> compact.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave47TrackBComTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const string DbLangLithuanian = ";LANGID=0x0427;CP=1257;COUNTRY=0";
    private const string DbLangCzech = ";LANGID=0x0405;CP=1250;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbBoolean = 1;
    private const int DbLong = 4;
    private const int DbText = 10;

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDB47_8000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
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
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            try
            {
                string laccdb = Path.ChangeExtension(path, ".laccdb");
                if (File.Exists(laccdb)) File.Delete(laccdb);
                string ldb = Path.ChangeExtension(path, ".ldb");
                if (File.Exists(ldb)) File.Delete(ldb);
            }
            catch { }
        }
    }

    [Fact]
    public void Stale_tabledef_validation_rule_raises_3799_after_field_rename()
    {
        // evidence/r-q65-ready-gate/edit-publication-counter-and-rules-accdb-mdb (e3b7830578.a1 calls 203-256).
        DBEngineObject eng = Engine();
        string path = TempPath("rename-rule.accdb");

        DatabaseObject db0 = CreateDb(eng, path);
        Ok(Method(db0, "Execute", "CREATE TABLE TP (ID COUNTER CONSTRAINT PK_TP PRIMARY KEY, Req TEXT(20) NOT NULL, Qty LONG)", 128));
        Ok(Method(db0, "Close"));

        DatabaseObject db1 = OpenDb(eng, path);
        TableDefObject tp1 = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(db1, "TableDefs")), "Item", "TP"));
        Ok(Put(tp1, "ValidationRule", "[Qty] < 1000"));
        Ok(Put(tp1, "ValidationText", "bad row"));
        Ok(Method(db1, "Close"));

        DatabaseObject db2 = OpenDb(eng, path);
        TableDefObject tp2 = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(db2, "TableDefs")), "Item", "TP"));
        DispatchObject qtyField = Recover<DispatchObject>(Method(Recover<DefinitionCollection>(Get(tp2, "Fields")), "Item", "Qty"));
        Ok(Put(qtyField, "Name", "Qty2"));
        Assert.Equal("[Qty] < 1000", TextValue(Get(tp2, "ValidationRule")));

        foreach (int qty in new[] { 5000, 5 })
        {
            Failure err = Fail(Method(db2, "Execute", $"INSERT INTO TP (Req, Qty2) VALUES ('r', {qty})", 128));
            Assert.Equal(3799, err.Number);
            Assert.Equal(unchecked((int)0x800A0ED7), err.Scode);
            Assert.Equal("DAO.Database", err.Source);
            Assert.Equal("Could not find field 'Qty'.", err.Description);
            Assert.Equal(5003799, err.HelpContext);
            Assert.False(err.PublishesErrorInfo);
        }
        Ok(Method(db2, "Close"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unique_index_3022_consumes_sql_insert_counter_ticket_on_accdb_and_mdb(bool mdb)
    {
        // evidence/r-q65-ready-gate/edit-publication-counter-and-rules-accdb-mdb (e3b7830578.a1 calls 60-143).
        DBEngineObject eng = Engine();
        string path = TempPath(mdb ? "counter-dx1.mdb" : "counter-dx1.accdb");
        int options = mdb ? DbVersion40 : DbVersion120;

        DatabaseObject db0 = CreateDb(eng, path, DbLangGeneral, options);
        Ok(Method(db0, "Execute", "CREATE TABLE DX1 (S COUNTER, K TEXT(20), N LONG)", 128));
        Ok(Method(db0, "Close"));

        DatabaseObject db1 = OpenDb(eng, path);
        TableDefObject t = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(db1, "TableDefs")), "Item", "DX1"));
        NewIndexObject ix = Recover<NewIndexObject>(Method(t, "CreateIndex", "IX"));
        Ok(Put(ix, "Unique", true));
        Ok(Put(ix, "IgnoreNulls", true));
        DispatchObject ixFields = Recover<DispatchObject>(Get(ix, "Fields"));
        Ok(Method(ixFields, "Append", Recover<DispatchObject>(Method(ix, "CreateField", "K"))));
        Ok(Method(Recover<DefinitionCollection>(Get(t, "Indexes")), "Append", ix));

        Ok(Method(db1, "Execute", "INSERT INTO DX1 (K, N) VALUES (Null, Null)", 128));
        Ok(Method(db1, "Execute", "INSERT INTO DX1 (K, N) VALUES ('a', 1)", 128));
        Failure dup = Fail(Method(db1, "Execute", "INSERT INTO DX1 (K, N) VALUES ('a', 1)", 128));
        Assert.Equal(3022, dup.Number);
        Assert.Equal("DAO.Database", dup.Source);
        Assert.False(dup.PublishesErrorInfo);

        Ok(Method(db1, "Execute", "INSERT INTO DX1 (K, N) VALUES ('b', 2)", 128));

        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Method(db1, "OpenRecordset", "SELECT S FROM DX1 ORDER BY S", 4));
        List<int> ids = [];
        while (!BoolValue(Get(rs, "EOF")))
        {
            DispatchObject f = Recover<DispatchObject>(Method(Recover<DispatchObject>(Get(rs, "Fields")), "Item", 0));
            ids.Add(Int32Value(Get(f, "Value")));
            Ok(Method(rs, "MoveNext"));
        }
        Ok(Method(rs, "Close"));
        Assert.Equal([1, 2, 4], ids);
        Ok(Method(db1, "Close"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Properties_append_and_create_querydef_persist_in_exclusive_and_shared_sessions(bool mdb)
    {
        // evidence/r-q65-ready-gate/edit-publication-counter-and-rules-accdb-mdb (e3b7830578.a1 calls 1-58)
        // and schemawriter-mdb-props-and-validation-accdb-mdb (4b4dd3ec69.a1 calls 1-42).
        DBEngineObject eng = Engine();
        int options = mdb ? DbVersion40 : DbVersion120;
        foreach (bool exclusive in new[] { true, false })
        {
            string path = TempPath($"props-{(mdb ? "mdb" : "accdb")}-{(exclusive ? "excl" : "sh")}.{(mdb ? "mdb" : "accdb")}");
            DatabaseObject d0 = CreateDb(eng, path, DbLangGeneral, options);
            Ok(Method(d0, "Execute", "CREATE TABLE TP (ID LONG CONSTRAINT PK_TP PRIMARY KEY, N LONG)", 128));
            Ok(Method(d0, "Close"));

            DatabaseObject d1 = OpenDb(eng, path, exclusive: exclusive);
            if (!mdb)
            {
                DispatchObject qd = Recover<DispatchObject>(Method(d1, "CreateQueryDef", "Q1", "SELECT ID FROM TP"));
                Ok(Method(qd, "Close"));
            }
            PropertiesObject dbProps = Recover<PropertiesObject>(Get(d1, "Properties"));
            DispatchObject pDb = Recover<DispatchObject>(Method(d1, "CreateProperty", "P_DB", DbText, "vdb"));
            Ok(Method(dbProps, "Append", pDb));

            TableDefObject tdf = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(d1, "TableDefs")), "Item", "TP"));
            PropertiesObject tdfProps = Recover<PropertiesObject>(Get(tdf, "Properties"));
            DispatchObject pTdf = Recover<DispatchObject>(Method(tdf, "CreateProperty", "P_TDF", DbBoolean, true));
            Ok(Method(tdfProps, "Append", pTdf));

            DispatchObject fld = Recover<DispatchObject>(Method(Recover<DefinitionCollection>(Get(tdf, "Fields")), "Item", "N"));
            PropertiesObject fldProps = Recover<PropertiesObject>(Get(fld, "Properties"));
            DispatchObject pFld = Recover<DispatchObject>(Method(fld, "CreateProperty", "P_FLD", DbLong, 42));
            Ok(Method(fldProps, "Append", pFld));
            Ok(Method(d1, "Close"));

            DatabaseObject d2 = OpenDb(eng, path, readOnly: true);
            PropertiesObject dbProps2 = Recover<PropertiesObject>(Get(d2, "Properties"));
            Assert.Equal("vdb", TextValue(Get(Recover<DispatchObject>(Method(dbProps2, "Item", "P_DB")), "Value")));
            TableDefObject tdf2 = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(d2, "TableDefs")), "Item", "TP"));
            PropertiesObject tdfProps2 = Recover<PropertiesObject>(Get(tdf2, "Properties"));
            Assert.True(BoolValue(Get(Recover<DispatchObject>(Method(tdfProps2, "Item", "P_TDF")), "Value")));
            DispatchObject fld2 = Recover<DispatchObject>(Method(Recover<DefinitionCollection>(Get(tdf2, "Fields")), "Item", "N"));
            PropertiesObject fldProps2 = Recover<PropertiesObject>(Get(fld2, "Properties"));
            Assert.Equal(42, Int32Value(Get(Recover<DispatchObject>(Method(fldProps2, "Item", "P_FLD")), "Value")));
            Ok(Method(d2, "Close"));
        }
    }

    [Fact]
    public void Populated_field_appendonly_true_backfills_version_history_and_clears_back_to_false()
    {
        // evidence/r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb (18c6720253.a1 calls 186-240).
        DBEngineObject eng = Engine();
        string path = TempPath("hist-pop.accdb");

        DatabaseObject dh0 = CreateDb(eng, path);
        Ok(Method(dh0, "Execute", "CREATE TABLE H (ID COUNTER CONSTRAINT PK_H PRIMARY KEY, M MEMO)", 128));
        Ok(Method(dh0, "Execute", "INSERT INTO H (M) VALUES ('v1')", 128));
        Ok(Method(dh0, "Close"));

        DatabaseObject dh1 = OpenDb(eng, path);
        TableDefObject th1 = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(dh1, "TableDefs")), "Item", "H"));
        DispatchObject m1 = Recover<DispatchObject>(Method(Recover<DefinitionCollection>(Get(th1, "Fields")), "Item", "M"));
        DispatchObject ao1 = Recover<DispatchObject>(Method(Recover<PropertiesObject>(Get(m1, "Properties")), "Item", "AppendOnly"));
        Assert.False(BoolValue(Get(ao1, "Value")));
        Ok(Put(ao1, "Value", true));
        Assert.True(BoolValue(Get(ao1, "Value")));
        Ok(Method(dh1, "Close"));

        // Reopen: TableDef.ComplexAutoNumber is 1 (matching pgh1) and UPDATEs + AppendOnly=False succeed.
        DatabaseObject dh2 = OpenDb(eng, path);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(ReadSharedBytes(path).AsSpan((th1.Entry.Id * 4096) + 0x1C, 4)));
        Ok(Method(dh2, "Execute", "UPDATE H SET M = 'v2'", 128));
        Ok(Method(dh2, "Execute", "UPDATE H SET M = 'v3'", 128));
        Ok(Method(dh2, "Execute", "UPDATE H SET M = 'v4'", 128));

        TableDefObject th2 = Recover<TableDefObject>(Method(Recover<DefinitionCollection>(Get(dh2, "TableDefs")), "Item", "H"));
        DispatchObject m2 = Recover<DispatchObject>(Method(Recover<DefinitionCollection>(Get(th2, "Fields")), "Item", "M"));
        DispatchObject ao2 = Recover<DispatchObject>(Method(Recover<PropertiesObject>(Get(m2, "Properties")), "Item", "AppendOnly"));
        Assert.True(BoolValue(Get(ao2, "Value")));
        Ok(Put(ao2, "Value", false));
        Assert.False(BoolValue(Get(ao2, "Value")));
        Ok(Method(dh2, "Close"));

        DatabaseObject dh3 = OpenDb(eng, path, readOnly: true);
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Method(dh3, "OpenRecordset", "SELECT M FROM H", 4));
        DispatchObject f = Recover<DispatchObject>(Method(Recover<DispatchObject>(Get(rs, "Fields")), "Item", 0));
        Assert.Equal("v4", TextValue(Get(f, "Value")));
        Ok(Method(rs, "Close"));
        Ok(Method(dh3, "Close"));
    }

    [Fact]
    public void Lithuanian_0427_index_like_range_and_czech_0405_compact_match_oracle()
    {
        // evidence/r-q65-ready-gate/lithuanian-collation-like-order-and-czech-compact-accdb (61637487c6.a1 calls 30-74).
        DBEngineObject eng = Engine();
        string ltPath = TempPath("lt-0427.accdb");

        DatabaseObject d0 = CreateDb(eng, ltPath, DbLangLithuanian, DbVersion120);
        Assert.Equal(1063, Int32Value(Get(d0, "CollatingOrder")));
        Ok(Method(d0, "Execute", "CREATE TABLE TL (ID LONG CONSTRAINT PK_TL PRIMARY KEY, K TEXT(20))", 128));
        (int id, string k)[] rows =
        [
            (1, "a"), (2, "ą"), (3, "c"), (4, "č"), (5, "i"),
            (6, "y"), (7, "j"), (8, "k"), (9, "s"), (10, "š"),
        ];
        foreach ((int id, string k) in rows)
        {
            Ok(Method(d0, "Execute", $"INSERT INTO TL VALUES ({id}, '{k}')", 128));
        }
        Ok(Method(d0, "Execute", "CREATE INDEX IX_K ON TL (K)", 128));
        Ok(Method(d0, "Close"));

        DatabaseObject d1 = OpenDb(eng, ltPath, readOnly: true);
        RecordsetObject rt = Recover<RecordsetObject>(Method(d1, "OpenRecordset", "TL", 1));
        Ok(Put(rt, "Index", "IX_K"));
        Ok(Method(rt, "MoveFirst"));
        List<int> idxOrder = [];
        while (!BoolValue(Get(rt, "EOF")))
        {
            DispatchObject idF = Recover<DispatchObject>(Method(Recover<DispatchObject>(Get(rt, "Fields")), "Item", "ID"));
            idxOrder.Add(Int32Value(Get(idF, "Value")));
            Ok(Method(rt, "MoveNext"));
        }
        Ok(Method(rt, "Close"));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], idxOrder);

        Assert.Equal([1], ReadQueryIds(d1, "SELECT ID FROM TL WHERE K LIKE 'a*' ORDER BY K, ID"));
        Assert.Equal([5, 6, 7], ReadQueryIds(d1, "SELECT ID FROM TL WHERE K >= 'i' AND K < 'k' ORDER BY K, ID"));
        Ok(Method(d1, "Close"));

        // Czech 0x0405 CompactDatabase on r-sort-3-corpus-accdb succeeds per evidence/r-sort-3/compact-accdb-to-accdb-czech (12e34cd2).
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string corpusSrc = TempPath("sort3-src.accdb");
        File.WriteAllBytes(corpusSrc, store.ReadAll("433b610ae464f91cac0b1c0fe1b261b3db57b1e01e0177cd2045591ead422f3a"));
        string czCorpusDst = TempPath("czech-corpus-0405.accdb");
        Ok(Method(eng, "CompactDatabase", corpusSrc, czCorpusDst, DbLangCzech, DbVersion120));
        DatabaseObject dczCorpus = OpenDb(eng, czCorpusDst, readOnly: true);
        Assert.Equal(1029, Int32Value(Get(dczCorpus, "CollatingOrder")));
        Ok(Method(dczCorpus, "Close"));

        string czSimpleSrc = TempPath("czech-simple-src.accdb");
        string czDst = TempPath("czech-0405.accdb");
        DatabaseObject dcs0 = CreateDb(eng, czSimpleSrc);
        Ok(Method(dcs0, "Execute", "CREATE TABLE TC (ID LONG CONSTRAINT PK_TC PRIMARY KEY, K TEXT(20))", 128));
        Ok(Method(dcs0, "Execute", "CREATE INDEX IX_K ON TC (K)", 128));
        Ok(Method(dcs0, "Execute", "INSERT INTO TC VALUES (1, 'česk')", 128));
        Ok(Method(dcs0, "Close"));
        Ok(Method(eng, "CompactDatabase", czSimpleSrc, czDst, DbLangCzech, DbVersion120));
        DatabaseObject dcz = OpenDb(eng, czDst, readOnly: true);
        Assert.Equal(1029, Int32Value(Get(dcz, "CollatingOrder")));
        Ok(Method(dcz, "Close"));
    }

    [Fact]
    public void Small_table_percent_position_steps_post_delete_peek_and_nested_non_auto_outer_rollback()
    {
        // evidence/r-q65-ready-gate/percent-position-small-and-outer-rollback-accdb (6f38ad30ea.a1 calls 1-274).
        DBEngineObject eng = Engine();
        string pctPath = TempPath("pct-small.accdb");

        DatabaseObject dp0 = CreateDb(eng, pctPath);
        Ok(Method(dp0, "Execute", "CREATE TABLE S4 (ID LONG CONSTRAINT PK_S4 PRIMARY KEY, V TEXT(10))", 128));
        Ok(Method(dp0, "Execute", "CREATE TABLE S6 (ID LONG CONSTRAINT PK_S6 PRIMARY KEY, V TEXT(10))", 128));
        for (int i = 1; i <= 4; i++)
        {
            Ok(Method(dp0, "Execute", $"INSERT INTO S4 VALUES ({i}, 'r{i}')", 128));
        }
        for (int i = 1; i <= 6; i++)
        {
            Ok(Method(dp0, "Execute", $"INSERT INTO S6 VALUES ({i}, 'r{i}')", 128));
        }
        Ok(Method(dp0, "Close"));

        DatabaseObject dp1 = OpenDb(eng, pctPath);
        RecordsetObject rs4 = Recover<RecordsetObject>(Method(dp1, "OpenRecordset", "S4", 1));
        Ok(Put(rs4, "Index", "PK_S4"));
        Ok(Method(rs4, "MoveFirst"));
        List<float> s4Steps = [];
        while (!BoolValue(Get(rs4, "EOF")))
        {
            s4Steps.Add(SingleValue(Get(rs4, "PercentPosition")));
            Ok(Method(rs4, "MoveNext"));
        }
        Assert.Equal([0f, 0f, 25f, 50f], s4Steps);

        // Delete row 3 on S6 and check PercentPosition() peek advances cursor before MoveNext() (calls 156-162).
        RecordsetObject rs6 = Recover<RecordsetObject>(Method(dp1, "OpenRecordset", "S6", 1));
        Ok(Put(rs6, "Index", "PK_S6"));
        Ok(Method(rs6, "Seek", "=", 3));
        Assert.Equal(33.333332f, SingleValue(Get(rs6, "PercentPosition")));
        Ok(Method(rs6, "Delete"));
        float postDeletePct = SingleValue(Get(rs6, "PercentPosition"));
        Assert.Equal(40f, postDeletePct);
        Ok(Method(rs6, "MoveNext"));
        DispatchObject fId6 = Recover<DispatchObject>(Method(Recover<DispatchObject>(Get(rs6, "Fields")), "Item", "ID"));
        Assert.Equal(5, Int32Value(Get(fId6, "Value")));
        Assert.Equal(60f, SingleValue(Get(rs6, "PercentPosition")));
        Ok(Method(rs6, "Close"));
        Ok(Method(rs4, "Close"));
        Ok(Method(dp1, "Close"));

        // Nested non-AutoNumber outer Rollback (TNonAuto calls 223-274).
        string rbPath = TempPath("nested-rb-nonauto.accdb");
        DatabaseObject dr0 = CreateDb(eng, rbPath);
        Ok(Method(dr0, "Execute", "CREATE TABLE TNonAuto (ID LONG CONSTRAINT PK_TNA PRIMARY KEY, V TEXT(20))", 128));
        for (int i = 1; i <= 5; i++)
        {
            Ok(Method(dr0, "Execute", $"INSERT INTO TNonAuto VALUES ({i}, 'v{i}')", 128));
        }
        Ok(Method(dr0, "Close"));

        DatabaseObject dr1 = OpenDb(eng, rbPath);
        WorkspaceObject ws = DefaultWorkspace(eng);
        RecordsetObject dna = Recover<RecordsetObject>(Method(dr1, "OpenRecordset", "TNonAuto", 2));
        DispatchObject dnaId = Recover<DispatchObject>(Method(Recover<DispatchObject>(Get(dna, "Fields")), "Item", "ID"));

        Ok(Method(ws, "BeginTrans"));
        Ok(Method(dna, "AddNew"));
        Ok(Put(dnaId, "Value", 9000));
        Ok(Method(dna, "Update"));
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(dna, "AddNew"));
        Ok(Put(dnaId, "Value", 9001));
        Ok(Method(dna, "Update"));
        Assert.Equal(7, Int32Value(Get(dna, "RecordCount")));
        Ok(Method(ws, "Rollback"));
        Assert.Equal(6, Int32Value(Get(dna, "RecordCount")));
        Ok(Method(ws, "Rollback"));
        Assert.Equal(1, Int32Value(Get(dna, "RecordCount")));
        Ok(Method(dna, "MoveFirst"));
        Assert.Equal(1, Int32Value(Get(dnaId, "Value")));
        Ok(Method(dna, "Close"));
        Ok(Method(dr1, "Close"));
    }

    private List<int> ReadQueryIds(DatabaseObject db, string sql)
    {
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Method(db, "OpenRecordset", sql, 4));
        List<int> ids = [];
        while (!BoolValue(Get(rs, "EOF")))
        {
            DispatchObject f = Recover<DispatchObject>(Method(Recover<DispatchObject>(Get(rs, "Fields")), "Item", 0));
            ids.Add(Int32Value(Get(f, "Value")));
            Ok(Method(rs, "MoveNext"));
        }
        Ok(Method(rs, "Close"));
        return ids;
    }

    private DBEngineObject Engine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private WorkspaceObject DefaultWorkspace(DBEngineObject eng) =>
        Recover<WorkspaceObject>(Method(Recover<WorkspacesObject>(Get(eng, "Workspaces")), "Item", 0));

    private string TempPath(string fileName)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w47b-{Guid.NewGuid():N}-{fileName}");
        _files.Add(path);
        return path;
    }

    private DatabaseObject CreateDb(DBEngineObject eng, string path, string locale = DbLangGeneral, int options = DbVersion120)
    {
        DatabaseObject db = Recover<DatabaseObject>(Method(eng, "CreateDatabase", path, locale, options));
        _databases.Add(db);
        return db;
    }

    private DatabaseObject OpenDb(DBEngineObject eng, string path, bool exclusive = false, bool readOnly = false)
    {
        DatabaseObject db = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, exclusive, readOnly));
        _databases.Add(db);
        return db;
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)v);
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Empty;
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
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)v;
    }

    private CallResult Get(DispatchObject target, string name)
    {
        MemberDecl decl = target.Declaration.Members.First(m => m.Kind == InvokeKind.PropertyGet && m.Parameters.Count == 0 && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        return target.Run(decl, []);
    }

    private CallResult Put(DispatchObject target, string name, object? value)
    {
        MemberDecl decl = target.Declaration.Members.First(m => m.Kind == InvokeKind.PropertyPut && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        Span<nint> cells = stackalloc nint[1];
        cells[0] = Arg(value);
        return target.Run(decl, cells);
    }

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Members.First(m => (m.Kind == InvokeKind.Method || (m.Kind == InvokeKind.PropertyGet && args.Length > 0)) && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        Span<nint> cells = args.Length == 0 ? [] : stackalloc nint[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.Null(result.Failure);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int value = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static float SingleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        float value = BitConverter.UInt32BitsToSingle(unchecked((uint)v.Int64));
        result.ReleaseUntaken();
        return value;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool value = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }

    private static byte[] ReadSharedBytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] data = new byte[fs.Length];
        fs.ReadExactly(data);
        return data;
    }
}
