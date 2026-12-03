using System.Buffers.Binary;
using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;
using Xunit;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 48 Track B COM/DAO parity tests for <c>evidence/r-q66-ready-gate/</c> and <c>evidence/r-q-ado-misc/</c>:
/// <list type="bullet">
/// <item><c>216d483f43.a1</c>: French <c>0x040C</c> <c>FR_T</c> + multi-column indexes, <c>0x0809</c>/<c>0x0427</c> unique <c>3022</c>, and <c>0x0419</c>/<c>0x0408</c> <c>GROUP BY / ORDER BY</c>.</item>
/// <item><c>93a1983f9e.a1</c> and <c>161c1bec14.a1</c>: Jet 4 MDB <c>;pwd=</c> exclusive/shared DDL + <c>NewPassword</c> errors, ACCDB <c>03 01</c> held <c>Dynaset</c> across <c>NewPassword</c>, and <c>CompactDatabase</c> options omitted/<c>0</c>/<c>128</c>/<c>64</c>.</item>
/// <item><c>69b549cbae.a1</c>: Duplicate SQL <c>CREATE TABLE</c> <c>3010</c> across shared and exclusive ACCDB/MDB.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave48TrackBComTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const string DbLangFrench = ";LANGID=0x040C;CP=1252;COUNTRY=0";
    private const string DbLangUkEnglish = ";LANGID=0x0809;CP=1252;COUNTRY=0";
    private const string DbLangLithuanian = ";LANGID=0x0427;CP=1257;COUNTRY=0";
    private const string DbLangRussian = ";LANGID=0x0419;CP=1252;COUNTRY=0";
    private const string DbLangGreek = ";LANGID=0x0408;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;

    private static int s_nextIdentity;
    private readonly HostBinding _binding = new(unchecked((uint)(0xDB48_8000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];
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
            _held[i].Obj.Release();
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            else if (v->Vt == (ushort)VarType.Dispatch && v->Pointer != 0)
            {
                Marshal.Release(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { File.Delete(path); } catch { }
            try { File.Delete(Path.ChangeExtension(path, ".laccdb")); } catch { }
            try { File.Delete(Path.ChangeExtension(path, ".ldb")); } catch { }
        }
    }

    [Fact]
    public void R_q66_french_040c_lu_unique_3022_and_russian_greek_group_order_match_216d483f43()
    {
        DBEngineObject eng = OpenEngine();

        // 1. French 0x040C: CollatingOrder=1036, FR_T seed rows, IX_FKN3 / IX_FKdN / IX_FDK (216d483f43.a1 calls 6-34).
        string frPath = TempPath("q66-fr-040c.accdb");
        DatabaseObject dfr = CreateDb(eng, frPath, DbLangFrench, DbVersion120);
        Assert.Equal(1036, Int32Value(Ok(Get(dfr, "CollatingOrder"))));
        Ok(Method(dfr, "Execute", "CREATE TABLE FR_T (ID LONG CONSTRAINT PK_FR PRIMARY KEY, K TEXT(20), N LONG, D DOUBLE)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (1, Null, Null, Null)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (2, '', 0, 0)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (3, 'a', 1, 1.5)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (4, 'A', 256, 256.5)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (5, 'à', -1, -1.5)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (6, 'é', 1, 1.5)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (7, 'è', 1, 2.5)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (8, 'c', 0, 0)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (9, 'ç', 0, 1.0)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (10, 'oe', 2, 2.0)", 128));
        Ok(Method(dfr, "Execute", "INSERT INTO FR_T VALUES (11, 'œ', 2, 1.0)", 128));
        Ok(Method(dfr, "Close"));

        DatabaseObject dfr1 = OpenDb(eng, frPath, exclusive: false, readOnly: false);
        Ok(Method(dfr1, "Execute", "CREATE INDEX IX_FKN3 ON FR_T (K, N, D)", 128));
        Ok(Method(dfr1, "Execute", "CREATE INDEX IX_FKdN ON FR_T (K DESC, N)", 128));
        Ok(Method(dfr1, "Execute", "CREATE INDEX IX_FDK ON FR_T (D, K)", 128));
        Ok(Method(dfr1, "Close"));

        // 2. UK English 0x0809 unique index 3022 collisions (216d483f43.a1 calls 41-58).
        string ukPath = TempPath("q66-uk-0809-uq.accdb");
        DatabaseObject duk = CreateDb(eng, ukPath, DbLangUkEnglish, DbVersion120);
        Ok(Method(duk, "Execute", "CREATE TABLE UQ3 (ID LONG CONSTRAINT PK_UQ3 PRIMARY KEY, K TEXT(40))", 128));
        Ok(Method(duk, "Execute", "CREATE UNIQUE INDEX UX_K ON UQ3 (K)", 128));
        Ok(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (1, Null)", 128));
        Ok(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (2, Null)", 128));
        Ok(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (3, '')", 128));
        AssertDao3022(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (4, ' ')", 128));
        Ok(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (101, 'ae')", 128));
        AssertDao3022(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (102, 'æ')", 128));
        Ok(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (103, 'ss')", 128));
        AssertDao3022(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (104, 'ß')", 128));
        Ok(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (105, 'Fé')", 128));
        AssertDao3022(Method(duk, "Execute", "INSERT INTO UQ3 VALUES (106, 'Fe\u0301')", 128));
        Ok(Method(duk, "Close"));

        // 3. Lithuanian 0x0427 unique index 3022 collisions (216d483f43.a1 calls 64-82).
        string ltPath = TempPath("q66-lt-0427-uq.accdb");
        DatabaseObject dlt = CreateDb(eng, ltPath, DbLangLithuanian, DbVersion120);
        Assert.Equal(1063, Int32Value(Ok(Get(dlt, "CollatingOrder"))));
        Ok(Method(dlt, "Execute", "CREATE TABLE UQLT (ID LONG CONSTRAINT PK_UQLT PRIMARY KEY, K TEXT(40))", 128));
        Ok(Method(dlt, "Execute", "CREATE UNIQUE INDEX UX_K ON UQLT (K)", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (1, Null)", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (2, Null)", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (3, '')", 128));
        AssertDao3022(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (4, ' ')", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (5, 'a')", 128));
        AssertDao3022(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (6, 'A')", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (7, 'ą')", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (8, 'i')", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (9, 'y')", 128));
        AssertDao3022(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (10, 'Y')", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (11, 'c')", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (12, 'č')", 128));
        Ok(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (13, 'ae')", 128));
        AssertDao3022(Method(dlt, "Execute", "INSERT INTO UQLT VALUES (14, 'æ')", 128));
        Ok(Method(dlt, "Close"));

        // 4. Russian 0x0419 GROUP BY K ORDER BY K (216d483f43.a1 calls 88-103).
        string ruPath = TempPath("q66-ru-0419.accdb");
        DatabaseObject dru = CreateDb(eng, ruPath, DbLangRussian, DbVersion120);
        Assert.Equal(1049, Int32Value(Ok(Get(dru, "CollatingOrder"))));
        Ok(Method(dru, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(255))", 128));
        Ok(Method(dru, "Execute", "INSERT INTO T VALUES (1, 'а')", 128));
        Ok(Method(dru, "Execute", "INSERT INTO T VALUES (2, 'б')", 128));
        Ok(Method(dru, "Execute", "INSERT INTO T VALUES (3, 'е')", 128));
        Ok(Method(dru, "Execute", "INSERT INTO T VALUES (4, 'ё')", 128));
        Ok(Method(dru, "Execute", "INSERT INTO T VALUES (5, 'я')", 128));
        Ok(Method(dru, "Execute", "INSERT INTO T VALUES (6, 'А')", 128));
        Ok(Method(dru, "Execute", "INSERT INTO T VALUES (7, 'Я')", 128));
        Ok(Method(dru, "Execute", "CREATE INDEX IX_K ON T (K)", 128));
        AssertPairs(
            ReadIntPairs(dru, "SELECT MIN(ID), COUNT(*) FROM T GROUP BY K ORDER BY K"),
            (1, 2), (2, 1), (3, 1), (4, 1), (5, 2));
        Ok(Method(dru, "Close"));

        // 5. Greek 0x0408 GROUP BY K ORDER BY K (216d483f43.a1 calls 109-122).
        string elPath = TempPath("q66-el-0408.accdb");
        DatabaseObject del = CreateDb(eng, elPath, DbLangGreek, DbVersion120);
        Assert.Equal(1032, Int32Value(Ok(Get(del, "CollatingOrder"))));
        Ok(Method(del, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(255))", 128));
        Ok(Method(del, "Execute", "INSERT INTO T VALUES (1, 'α')", 128));
        Ok(Method(del, "Execute", "INSERT INTO T VALUES (2, 'ά')", 128));
        Ok(Method(del, "Execute", "INSERT INTO T VALUES (3, 'σ')", 128));
        Ok(Method(del, "Execute", "INSERT INTO T VALUES (4, 'ς')", 128));
        Ok(Method(del, "Execute", "INSERT INTO T VALUES (5, 'Ω')", 128));
        Ok(Method(del, "Execute", "CREATE INDEX IX_K ON T (K)", 128));
        AssertPairs(
            ReadIntPairs(del, "SELECT MIN(ID), COUNT(*) FROM T GROUP BY K ORDER BY K"),
            (1, 1), (2, 1), (3, 2), (5, 1));
        Ok(Method(del, "Close"));
    }

    [Fact]
    public void R_q66_mdb_password_ddl_held_dynaset_and_compact_0301_options_match_93a1983f9e()
    {
        DBEngineObject eng = OpenEngine();

        // 1. Jet 4 MDB ;pwd= exclusive/shared DDL and NewPassword error parity (93a1983f9e.a1 calls 3-40, 161c1bec14.a1 calls 5-35).
        string mdbPath = TempPath("q66-enc-mdb.mdb");
        DatabaseObject dm0 = CreateDb(eng, mdbPath, DbLangGeneral, DbVersion40);
        Ok(Method(dm0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(dm0, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(dm0, "Execute", "INSERT INTO T VALUES (2, 'b')", 128));
        Ok(Method(dm0, "Close"));

        DatabaseObject dm1 = OpenDb(eng, mdbPath, exclusive: true, readOnly: false);
        Ok(Method(dm1, "NewPassword", "", "pw-a"));
        Ok(Method(dm1, "Close"));

        AssertDaoError(Method(eng, "OpenDatabase", mdbPath, false, true), 3031, "DAO.Workspace", "Not a valid password.");

        DatabaseObject dmRo = OpenDb(eng, mdbPath, exclusive: true, readOnly: true, ";pwd=pw-a");
        AssertDaoError(Method(dmRo, "NewPassword", "pw-a", "pw-b"), 3027, "DAO.Database", "Cannot update. Database or object is read-only.");
        Ok(Method(dmRo, "Close"));

        DatabaseObject dm2 = OpenDb(eng, mdbPath, exclusive: true, readOnly: false, ";pwd=pw-a");
        Ok(Method(dm2, "Execute", "CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, X TEXT(10))", 128));
        Ok(Method(dm2, "Execute", "INSERT INTO T2 VALUES (1, 'x')", 128));
        Ok(Method(dm2, "Execute", "ALTER TABLE T ADD COLUMN W LONG", 128));
        Ok(Method(dm2, "Execute", "CREATE INDEX IX_V ON T (V)", 128));
        Ok(Method(dm2, "Close"));

        DatabaseObject dm3 = OpenDb(eng, mdbPath, exclusive: false, readOnly: false, ";pwd=pw-a");
        Ok(Method(dm3, "Execute", "INSERT INTO T (ID, V, W) VALUES (3, 'c', 30)", 128));
        Ok(Method(dm3, "Execute", "CREATE TABLE T3 (ID LONG)", 128));
        AssertDaoError(Method(dm3, "NewPassword", "pw-a", "pw-b"), 3621, "DAO.Database", "Cannot change password on a shared open database.");
        Ok(Method(dm3, "Close"));

        DatabaseObject dm4 = OpenDb(eng, mdbPath, exclusive: true, readOnly: false, ";pwd=pw-a");
        Ok(Method(dm4, "NewPassword", "pw-a", ""));
        Ok(Method(dm4, "Close"));

        DatabaseObject dmPlain = OpenDb(eng, mdbPath, exclusive: false, readOnly: true);
        Assert.Equal(3, QueryScalarInt(dmPlain, "SELECT COUNT(*) FROM T"));
        Assert.Equal(1, QueryScalarInt(dmPlain, "SELECT COUNT(*) FROM T2"));
        Ok(Method(dmPlain, "Close"));

        // 2. 03 01 ACCDB held_d Dynaset across NewPassword and CompactDatabase options omitted/0/128/64 (93a1983f9e.a1 calls 46-120).
        string accdbPath = TempPath("q66-agile-enc.accdb");
        DatabaseObject da0 = CreateDb(eng, accdbPath, DbLangGeneral, DbVersion120);
        Ok(Method(da0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(da0, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(da0, "Execute", "INSERT INTO T VALUES (2, 'b')", 128));
        Ok(Method(da0, "Execute", "INSERT INTO T VALUES (3, 'c')", 128));
        Ok(Method(da0, "Close"));

        DatabaseObject da1 = OpenDb(eng, accdbPath, exclusive: true, readOnly: false);
        DispatchObject heldD = Recover<DispatchObject>(Ok(Method(da1, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", 2)));
        Assert.Equal("a", TextValue(Ok(FieldValue(heldD, "V"))));
        Ok(Method(da1, "NewPassword", "", "pwl"));
        Ok(Method(heldD, "MoveNext"));
        Assert.Equal("b", TextValue(Ok(FieldValue(heldD, "V"))));
        Ok(Method(da1, "Execute", "UPDATE T SET V = 'after' WHERE ID = 3", 128));
        Ok(Method(heldD, "MoveNext"));
        Assert.Equal("after", TextValue(Ok(FieldValue(heldD, "V"))));
        Ok(Method(heldD, "Close"));
        Ok(Method(da1, "Close"));

        string encOpt0 = TempPath("q66-cmp-enc-opt0.accdb");
        string encOpt128 = TempPath("q66-cmp-enc-opt128.accdb");
        Ok(Method(eng, "CompactDatabase", accdbPath, encOpt0, DbLangGeneral, 0, ";pwd=pwl"));
        Ok(Method(eng, "CompactDatabase", accdbPath, encOpt128, DbLangGeneral, DbVersion120, ";pwd=pwl"));
        AssertHeaderVersion(encOpt0, 0x0103u);
        AssertHeaderVersion(encOpt128, 0x0103u);

        DatabaseObject da2 = OpenDb(eng, accdbPath, exclusive: true, readOnly: false, ";pwd=pwl");
        Ok(Method(da2, "NewPassword", "pwl", ""));
        Ok(Method(da2, "Close"));

        // Clear-password 03 01 ACCDB compacts cleanly for 2-arg, 3-arg, Options=0, Options=128 (03 01) and Options=64 (Jet 4 01 00).
        string cmp2 = TempPath("q66-cmp-0301-2arg.accdb");
        string cmp3 = TempPath("q66-cmp-0301-3arg.accdb");
        string cmp0 = TempPath("q66-cmp-0301-opt0.accdb");
        string cmp128 = TempPath("q66-cmp-0301-opt128.accdb");
        string cmp64 = TempPath("q66-cmp-0301-opt64.mdb");
        Ok(Method(eng, "CompactDatabase", accdbPath, cmp2));
        Ok(Method(eng, "CompactDatabase", accdbPath, cmp3, DbLangGeneral));
        Ok(Method(eng, "CompactDatabase", accdbPath, cmp0, DbLangGeneral, 0));
        Ok(Method(eng, "CompactDatabase", accdbPath, cmp128, DbLangGeneral, DbVersion120));
        Ok(Method(eng, "CompactDatabase", accdbPath, cmp64, DbLangGeneral, DbVersion40));

        AssertHeaderVersion(cmp2, 0x0103u);
        AssertHeaderVersion(cmp3, 0x0103u);
        AssertHeaderVersion(cmp0, 0x0103u);
        AssertHeaderVersion(cmp128, 0x0103u);
        AssertHeaderVersion(cmp64, 0x0001u);

        DatabaseObject d64 = OpenDb(eng, cmp64, exclusive: false, readOnly: true);
        Assert.Equal(3, QueryScalarInt(d64, "SELECT COUNT(*) FROM T"));
        Ok(Method(d64, "Close"));
    }

    [Fact]
    public void R_q66_dup_create_sql_3010_shared_and_excl_accdb_mdb_match_69b549cbae()
    {
        // 69b549cbae.a1 calls 113-165: duplicate SQL CREATE TABLE T raises 3010 on both shared and exclusive ACCDB/MDB.
        DBEngineObject eng = OpenEngine();
        foreach ((string ext, int version) in new[] { (".accdb", DbVersion120), (".mdb", DbVersion40) })
        {
            string path = TempPath($"q66-dup{ext}");
            DatabaseObject d0 = CreateDb(eng, path, DbLangGeneral, version);
            Ok(Method(d0, "Close"));

            DatabaseObject d1 = OpenDb(eng, path, exclusive: false, readOnly: false);
            Ok(Method(d1, "Execute", "CREATE TABLE T (n LONG)", 128));
            Ok(Method(d1, "Close"));

            DatabaseObject dSh = OpenDb(eng, path, exclusive: false, readOnly: false);
            AssertDaoError(Method(dSh, "Execute", "CREATE TABLE T (n LONG)", 128), 3010, "DAO.Database", "Table 'T' already exists.");
            Ok(Method(dSh, "Close"));

            DatabaseObject dEx = OpenDb(eng, path, exclusive: true, readOnly: false);
            AssertDaoError(Method(dEx, "Execute", "CREATE TABLE T (n LONG)", 128), 3010, "DAO.Database", "Table 'T' already exists.");
            Ok(Method(dEx, "Close"));
        }
    }

    private DBEngineObject OpenEngine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint p = 0;
        Assert.Equal(0, DBEngineObject.Create(_binding, outer: 0, DaoTypes.DBEngine.Iid, &p));
        _eng = ComObject.Recover<DBEngineObject>(p);
        _held.Add((_eng, p));
        return _eng;
    }

    private string TempPath(string name)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w48b-{Guid.NewGuid():N}-{name}");
        _files.Add(path);
        return path;
    }

    private DatabaseObject CreateDb(DBEngineObject eng, string path, string locale, int options)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, locale, options)));
        _databases.Add(db);
        return db;
    }

    private DatabaseObject OpenDb(DBEngineObject eng, string path, bool exclusive, bool readOnly, string? connect = null)
    {
        CallResult r = connect is null
            ? Method(eng, "OpenDatabase", path, exclusive, readOnly)
            : Method(eng, "OpenDatabase", path, exclusive, readOnly, connect);
        DatabaseObject db = Recover<DatabaseObject>(Ok(r));
        _databases.Add(db);
        return db;
    }

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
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
            case string text:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(text);
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().Name);
        }
        return (nint)cell;
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        nint[] cells = new nint[args.Length];
        for (int i = 0; i < args.Length; i++) cells[i] = Arg(args[i]);
        return target.Run(target.Declaration.Member(member, kind), cells);
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyGet, args);
    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private CallResult FieldValue(DispatchObject rs, string name)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject field = Recover<DispatchObject>(Ok(Get(fields, "Item", name)));
        return Get(field, "Value");
    }

    private int QueryScalarInt(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, 4)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fld = Recover<DispatchObject>(Ok(Get(flds, "Item", 0)));
        int val = Int32Value(Ok(Get(fld, "Value")));
        Ok(Method(rs, "Close"));
        return val;
    }

    private List<(int First, int Second)> ReadIntPairs(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, 4)));
        var rows = new List<(int, int)>();
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            int a = Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(flds, "Item", 0))), "Value")));
            int b = Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(flds, "Item", 1))), "Value")));
            rows.Add((a, b));
            Ok(Method(rs, "MoveNext"));
        }
        Ok(Method(rs, "Close"));
        return rows;
    }

    private static void AssertPairs(List<(int First, int Second)> actual, params (int First, int Second)[] expected)
    {
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], actual[i]);
        }
    }

    private static void AssertHeaderVersion(string path, uint expectedVersionWord)
    {
        byte[] page0 = new byte[24];
        using FileStream fs = File.OpenRead(path);
        Assert.Equal(24, fs.Read(page0));
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(page0.AsSpan(0x14, 4));
        Assert.Equal(expectedVersionWord, version);
    }

    private static void AssertDao3022(CallResult result)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(3022, result.Failure.Number);
        Assert.Equal("DAO.Database", result.Failure.Source);
    }

    private static void AssertDaoError(CallResult result, int number, string source, string description)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(number, result.Failure.Number);
        Assert.Equal(source, result.Failure.Source);
        Assert.Equal(description, result.Failure.Description);
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add((obj, result.Scalar.Pointer));
        return obj;
    }

    private static int Int32Value(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.I4); return (int)result.Scalar.Int64; }
    private static bool BoolValue(CallResult result) { Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Bool); return (short)result.Scalar.Int64 != 0; }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }
}
