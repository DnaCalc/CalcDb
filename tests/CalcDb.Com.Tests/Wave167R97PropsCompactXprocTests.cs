using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 167 Track 1 COM tests for sealed <c>r-q97-ready-gate</c> records (plus <c>r-def-cat-txn</c> and
/// <c>r-fix-cat-txn</c> cross-process catalog visibility and property records):
/// <list type="bullet">
/// <item><c>evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb</c> (<c>e0c88af29b.a1</c> Part A),
/// <c>evidence/r-def-cat-txn/cat-xproc-catalog-visibility</c> (<c>8e9a69fe3c.a1</c>), and
/// <c>evidence/r-fix-cat-txn/cat-xproc-catalog-visibility</c> (<c>8a01a7b908.a1</c>).</item>
/// <item><c>evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb</c> (<c>b99afe390d.a1</c>).</item>
/// <item><c>evidence/r-q97-ready-gate/createproperty-user-defined-props-and-lvprop-bytes-accdb-mdb</c> (<c>35889c4407.a1</c>) and
/// <c>evidence/r-fix-cat-txn/create-props-accdb</c> (<c>97dfb05fb8.a1</c>).</item>
/// <item><c>evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb</c> (<c>0d00124a46.a1</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave167R97PropsCompactXprocTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const string DbLangGerman = ";LANGID=0x0407;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w167-r97-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private ulong _nextEngineIdentity = 0xDA0_0167_0001;

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private DBEngineObject CreateEngine()
    {
        var binding = new HostBinding(_nextEngineIdentity++, Standalone: true, 0, 0, 0, 0, 0);
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
    }

    private string TempPath(string fileName) => Path.Combine(_dir, fileName);

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case byte u8: v->Vt = (ushort)VarType.UI1; v->Int64 = u8; break;
            case int i: v->Vt = (ushort)VarType.I4; v->Int64 = (uint)i; break;
            case bool b: v->Vt = (ushort)VarType.Bool; v->Int64 = b ? 0xFFFF : 0; break;
            case string text: v->Vt = (ushort)VarType.Bstr; v->Pointer = Marshal.StringToBSTR(text); break;
            case DispatchObject obj:
                nint ptr = _ptrs[obj];
                Marshal.AddRef(ptr);
                _held.Add(ptr);
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = ptr;
                break;
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyPut), [.. args.Select(Arg)]);

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.Method), [.. args.Select(Arg)]);

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static string TextOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = Marshal.PtrToStringBSTR(ptr);
        r.ReleaseUntaken();
        return s;
    }

    private static int IntOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        int v = (int)(r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64);
        r.ReleaseUntaken();
        return v;
    }

    private static byte ByteOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.UI1, (VarType)v.Vt);
        byte b = (byte)v.Int64;
        r.ReleaseUntaken();
        return b;
    }

    private static void AssertDaoError(CallResult r, int expectedNumber, string expectedSource, string? expectedDescription = null)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(FailureKind.Dao, r.Failure!.Kind);
        Assert.Equal(expectedNumber, r.Failure.Number);
        Assert.Equal(expectedSource, r.Failure.Source);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, r.Failure.Description);
        }
    }

    private static void AssertNotModelled(CallResult r, string expectedTag)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(FailureKind.NotModelled, r.Failure!.Kind);
        Assert.StartsWith(expectedTag, r.Failure.Description, StringComparison.Ordinal);
    }

    private List<object?[]> ReadAllRows(DatabaseObject db, string sql)
    {
        DispatchObject rs = As<DispatchObject>(Method(db, "OpenRecordset", sql, 4));
        var rows = new List<object?[]>();
        try
        {
            while (IntOf(Get(rs, "EOF")) == 0)
            {
                DispatchObject fields = As<DispatchObject>(Get(rs, "Fields"));
                int count = IntOf(Get(fields, "Count"));
                object?[] row = new object?[count];
                for (int i = 0; i < count; i++)
                {
                    DispatchObject f = As<DispatchObject>(Get(fields, "Item", i));
                    CallResult val = Get(f, "Value");
                    Assert.True(val.Failure is null, val.Failure?.Description);
                    NativeVariant v = val.HasScalar ? val.Scalar : *val.Value!.Pointer;
                    row[i] = (VarType)v.Vt switch
                    {
                        VarType.Null => null,
                        VarType.I2 => (int)(short)v.Int64,
                        VarType.I4 => (int)v.Int64,
                        VarType.Bstr => Marshal.PtrToStringBSTR(v.Pointer),
                        _ => v.Int64,
                    };
                    val.ReleaseUntaken();
                }
                rows.Add(row);
                Assert.Null(Method(rs, "MoveNext").Failure);
            }
        }
        finally
        {
            Assert.Null(Method(rs, "Close").Failure);
        }
        return rows;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Xproc_catalog_visibility_Idle8_TableDefs_QueryDefs_and_Properties_Refresh_matches_r_q97_and_r_def_cat_txn(bool mdb)
    {
        // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1 Part A),
        // evidence/r-def-cat-txn/cat-xproc-catalog-visibility (8e9a69fe3c.a1),
        // evidence/r-fix-cat-txn/cat-xproc-catalog-visibility (8a01a7b908.a1).
        DBEngineObject engA = CreateEngine();
        DBEngineObject engB = CreateEngine(); // Distinct HostBinding identity -> unpooled second session.
        int version = mdb ? DbVersion40 : DbVersion120;
        int expectedBaseTableCount = mdb ? 6 : 7;
        string labelFromB = mdb ? "from-b-mdb" : "from-b-accdb";

        string path = TempPath(mdb ? "xvis-q97.mdb" : "xvis-q97.accdb");
        DatabaseObject seed = As<DatabaseObject>(Method(engA, "CreateDatabase", path, DbLangGeneral, version));
        Assert.Null(Method(seed, "Execute", "CREATE TABLE BaseT (Id LONG CONSTRAINT PK_BaseT PRIMARY KEY, V LONG)", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "CREATE TABLE DropT (Id LONG CONSTRAINT PK_DropT PRIMARY KEY)", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "INSERT INTO BaseT (Id, V) VALUES (1, 10)", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "INSERT INTO DropT (Id) VALUES (1)", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Close").Failure);

        // Participant A opens DB and caches TableDefs, QueryDefs, Properties.
        DatabaseObject dbA = As<DatabaseObject>(Method(engA, "OpenDatabase", path, false, false));
        DefinitionCollection tdsA = As<DefinitionCollection>(Get(dbA, "TableDefs"));
        DefinitionCollection qdsA = As<DefinitionCollection>(Get(dbA, "QueryDefs"));
        PropertiesObject prsA = As<PropertiesObject>(Get(dbA, "Properties"));
        Assert.Equal(expectedBaseTableCount, IntOf(Get(tdsA, "Count")));
        Assert.Equal(0, IntOf(Get(qdsA, "Count")));
        Assert.Equal(11, IntOf(Get(prsA, "Count")));

        // Participant B creates NewT, inserts row, drops DropT, creates Q9, appends ProbeProp, closes.
        DatabaseObject dbB = As<DatabaseObject>(Method(engB, "OpenDatabase", path, false, false));
        Assert.Null(Method(dbB, "Execute", "CREATE TABLE NewT (Id LONG CONSTRAINT PK_NewT PRIMARY KEY, Label TEXT(20))", DbFailOnError).Failure);
        Assert.Null(Method(dbB, "Execute", $"INSERT INTO NewT (Id, Label) VALUES (1, '{labelFromB}')", DbFailOnError).Failure);
        Assert.Null(Method(dbB, "Execute", "DROP TABLE DropT", DbFailOnError).Failure);
        _ = As<QueryDefObject>(Method(dbB, "CreateQueryDef", "Q9", "SELECT Id, Label FROM NewT ORDER BY Id;"));
        PropertiesObject prsB = As<PropertiesObject>(Get(dbB, "Properties"));
        Assert.Null(Method(prsB, "Append", As<PropertyObject>(Method(dbB, "CreateProperty", "ProbeProp", 10, "x"))).Failure);
        Assert.Null(Method(dbB, "Close").Failure);

        // Before Idle(8): TableDefs/QueryDefs/Properties stay stale even across Refresh().
        Assert.Equal(expectedBaseTableCount, IntOf(Get(tdsA, "Count")));
        AssertDaoError(Get(tdsA, "Item", "NewT"), 3265, "DAO.TableDefs");
        Assert.Equal("DropT", TextOf(Get(As<TableDefObject>(Get(tdsA, "Item", "DropT")), "Name")));
        Assert.Equal(0, IntOf(Get(qdsA, "Count")));
        AssertDaoError(Get(qdsA, "Item", "Q9"), 3265, "DAO.QueryDefs");
        Assert.Equal(11, IntOf(Get(prsA, "Count")));
        AssertDaoError(Get(prsA, "Item", "ProbeProp"), 3270, "DAO.Properties", DaoErrors.PropertyNotFound);

        Assert.Null(Method(tdsA, "Refresh").Failure);
        Assert.Null(Method(qdsA, "Refresh").Failure);
        Assert.Null(Method(prsA, "Refresh").Failure);
        Assert.Equal(expectedBaseTableCount, IntOf(Get(tdsA, "Count")));
        AssertDaoError(Get(tdsA, "Item", "NewT"), 3265, "DAO.TableDefs");
        Assert.Equal("DropT", TextOf(Get(As<TableDefObject>(Get(tdsA, "Item", "DropT")), "Name")));
        Assert.Equal(0, IntOf(Get(qdsA, "Count")));
        Assert.Equal(11, IntOf(Get(prsA, "Count")));

        // DBEngine.Idle(8) refreshes disk cache: QueryDefs updates immediately (8e9a69fe3c.a1 call 36),
        // while TableDefs and Properties stay cached until their Refresh() runs.
        Assert.Null(Method(engA, "Idle", 8).Failure);
        Assert.Equal(1, IntOf(Get(qdsA, "Count")));
        Assert.Equal("Q9", TextOf(Get(As<QueryDefObject>(Get(qdsA, "Item", "Q9")), "Name")));
        Assert.Equal(11, IntOf(Get(prsA, "Count")));
        AssertDaoError(Get(tdsA, "Item", "NewT"), 3265, "DAO.TableDefs");

        // TableDefs.Refresh() + Properties.Refresh() now expose NewT, drop DropT, and expose ProbeProp!
        Assert.Null(Method(tdsA, "Refresh").Failure);
        Assert.Null(Method(prsA, "Refresh").Failure);
        Assert.Equal(expectedBaseTableCount, IntOf(Get(tdsA, "Count")));
        Assert.Equal("NewT", TextOf(Get(As<TableDefObject>(Get(tdsA, "Item", "NewT")), "Name")));
        AssertDaoError(Get(tdsA, "Item", "DropT"), 3265, "DAO.TableDefs");
        Assert.Equal(12, IntOf(Get(prsA, "Count")));
        Assert.Equal("x", TextOf(Get(As<PropertyObject>(Get(prsA, "Item", "ProbeProp")), "Value")));

        List<object?[]> newRows = ReadAllRows(dbA, "SELECT Id, Label FROM NewT ORDER BY Id");
        Assert.Single(newRows);
        Assert.Equal(1, newRows[0][0]);
        Assert.Equal(labelFromB, newRows[0][1]);
        AssertDaoError(Method(dbA, "OpenRecordset", "SELECT * FROM DropT", 4), 3078, "DAO.Database");

        // Gate 4 Major 1: a held QueryDefObject whose saved query is externally deleted stays readable across Idle(8)
        // alone and becomes invalid (DAO 3420) once QueryDefs.Refresh() runs.
        QueryDefObject heldQ9 = As<QueryDefObject>(Get(qdsA, "Item", "Q9"));
        DatabaseObject dbB2 = As<DatabaseObject>(Method(engB, "OpenDatabase", path, false, false));
        DefinitionCollection qdsB2 = As<DefinitionCollection>(Get(dbB2, "QueryDefs"));
        Assert.Null(Method(qdsB2, "Delete", "Q9").Failure);
        Assert.Null(Method(dbB2, "Close").Failure);
        Assert.Null(Method(engA, "Idle", 8).Failure);
        Assert.Equal(0, IntOf(Get(qdsA, "Count")));
        Assert.Equal("Q9", TextOf(Get(heldQ9, "Name")));
        Assert.Null(Method(qdsA, "Refresh").Failure);
        AssertDaoError(Get(heldQ9, "SQL"), 3420, "DAO.QueryDef", DaoErrors.ObjectInvalid);

        Assert.Null(Method(dbA, "Close").Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactDatabase_password_add_change_preserve_remove_and_German_locale_matches_r_q97(bool mdb)
    {
        // evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb (b99afe390d.a1).
        DBEngineObject eng = CreateEngine();
        int version = mdb ? DbVersion40 : DbVersion120;
        string ext = mdb ? ".mdb" : ".accdb";

        string src = TempPath($"q97-p1-src{ext}");
        DatabaseObject seed = As<DatabaseObject>(Method(eng, "CreateDatabase", src, DbLangGeneral, version));
        Assert.Null(Method(seed, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, K TEXT(30), V LONG, M MEMO)", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "CREATE INDEX IX_K ON T (K)", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "INSERT INTO T (K, V, M) VALUES ('äpfel', 10, String(2600, 'a'))", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "INSERT INTO T (K, V, M) VALUES ('apfel', 20, String(2600, 'b'))", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "INSERT INTO T (K, V, M) VALUES ('straße', 30, String(2600, 'c'))", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "INSERT INTO T (K, V, M) VALUES ('strasse', 40, String(2600, 'd'))", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "INSERT INTO T (K, V, M) VALUES ('del5', 50, String(2600, 'e'))", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "INSERT INTO T (K, V, M) VALUES ('del6', 60, String(2600, 'f'))", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "DELETE FROM T WHERE ID >= 5", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Close").Failure);

        // 1. Plain compact reclaims deleted rows and resets next Counter to 5.
        string plain = TempPath($"q97-p1-plain{ext}");
        Assert.Null(Method(eng, "CompactDatabase", src, plain, DbLangGeneral, version).Failure);
        DatabaseObject dbPlain = As<DatabaseObject>(Method(eng, "OpenDatabase", plain, false, false));
        Assert.Equal(mdb ? "4.0" : "12.0", TextOf(Get(dbPlain, "Version")));
        Assert.Equal(1033, IntOf(Get(dbPlain, "CollatingOrder")));
        TableDefObject tdPlain = As<TableDefObject>(Get(As<DefinitionCollection>(Get(dbPlain, "TableDefs")), "Item", "T"));
        Assert.Equal(4, IntOf(Get(tdPlain, "RecordCount")));
        Assert.Null(Method(dbPlain, "Execute", "INSERT INTO T (K, V, M) VALUES ('ae', 99, 'short')", DbFailOnError).Failure);
        List<object?[]> plainRows = ReadAllRows(dbPlain, "SELECT ID, K, V, Len(M) AS MLen FROM T ORDER BY ID");
        Assert.Equal(5, plainRows.Count);
        Assert.Equal(5, plainRows[4][0]);
        Assert.Equal("ae", plainRows[4][1]);
        Assert.Equal(5, plainRows[4][3]);
        Assert.Null(Method(dbPlain, "Close").Failure);

        // 2. Add password (;pwd=secret).
        string pwd1 = TempPath($"q97-p1-pwd1{ext}");
        Assert.Null(Method(eng, "CompactDatabase", plain, pwd1, DbLangGeneral + ";pwd=secret", version).Failure);
        AssertDaoError(Method(eng, "OpenDatabase", pwd1, false, true), 3031, "DAO.Workspace", "Not a valid password.");
        DatabaseObject dbPwd1 = As<DatabaseObject>(Method(eng, "OpenDatabase", pwd1, false, true, ";pwd=secret"));
        Assert.Equal(5, ReadAllRows(dbPwd1, "SELECT COUNT(*) FROM T")[0][0]);
        Assert.Null(Method(dbPwd1, "Close").Failure);

        // 3. Change password (;pwd=secret -> ;pwd=newpwd).
        string pwd2 = TempPath($"q97-p1-pwd2{ext}");
        Assert.Null(Method(eng, "CompactDatabase", pwd1, pwd2, DbLangGeneral + ";pwd=newpwd", version, ";pwd=secret").Failure);
        AssertDaoError(Method(eng, "OpenDatabase", pwd2, false, true, ";pwd=secret"), 3031, "DAO.Workspace", "Not a valid password.");
        DatabaseObject dbPwd2 = As<DatabaseObject>(Method(eng, "OpenDatabase", pwd2, false, true, ";pwd=newpwd"));
        Assert.Equal(5, ReadAllRows(dbPwd2, "SELECT COUNT(*) FROM T")[0][0]);
        Assert.Null(Method(dbPwd2, "Close").Failure);

        // 4. Preserve password when dstLocale omits ;pwd= (b99afe390d.a1 calls 112-115, 226-229).
        string keepPwd = TempPath($"q97-p1-keeppwd{ext}");
        Assert.Null(Method(eng, "CompactDatabase", pwd2, keepPwd, DbLangGeneral, version, ";pwd=newpwd").Failure);
        AssertDaoError(Method(eng, "OpenDatabase", keepPwd, false, true), 3031, "DAO.Workspace", "Not a valid password.");
        DatabaseObject dbKeep = As<DatabaseObject>(Method(eng, "OpenDatabase", keepPwd, false, true, ";pwd=newpwd"));
        Assert.Equal(5, ReadAllRows(dbKeep, "SELECT COUNT(*) FROM T")[0][0]);
        Assert.Null(Method(dbKeep, "Close").Failure);

        // 5. Remove password when dstLocale carries explicit empty ;pwd= (b99afe390d.a1 calls 121-128, 235-242).
        string noPwd = TempPath($"q97-p1-nopwd{ext}");
        Assert.Null(Method(eng, "CompactDatabase", pwd2, noPwd, DbLangGeneral + ";pwd=", version, ";pwd=newpwd").Failure);
        DatabaseObject dbNoPwd = As<DatabaseObject>(Method(eng, "OpenDatabase", noPwd, false, true));
        Assert.Equal(5, ReadAllRows(dbNoPwd, "SELECT COUNT(*) FROM T")[0][0]);
        Assert.Null(Method(dbNoPwd, "Close").Failure);

        // 6. German locale conversion (;LANGID=0x0407;CP=1252;COUNTRY=0 -> CollatingOrder = 1031; calls 133-150, 247-264).
        string de = TempPath($"q97-p1-de{ext}");
        Assert.Null(Method(eng, "CompactDatabase", plain, de, DbLangGerman, version).Failure);
        DatabaseObject dbDe = As<DatabaseObject>(Method(eng, "OpenDatabase", de, false, true));
        Assert.Equal(1031, IntOf(Get(dbDe, "CollatingOrder")));
        TableDefObject tdDe = As<TableDefObject>(Get(As<DefinitionCollection>(Get(dbDe, "TableDefs")), "Item", "T"));
        DefinitionFieldObject fK = As<DefinitionFieldObject>(Get(As<DefinitionCollection>(Get(tdDe, "Fields")), "Item", "K"));
        Assert.Equal(1031, IntOf(Get(fK, "CollatingOrder")));
        List<object?[]> deRows = ReadAllRows(dbDe, "SELECT ID, K FROM T ORDER BY K");
        Assert.Equal(["ae", "apfel", "äpfel", "strasse", "straße"], deRows.Select(r => (string)r[1]!).ToArray());
        Assert.Null(Method(dbDe, "Close").Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateProperty_lifecycle_and_error_parity_matches_r_q97_and_r_fix_cat_txn(bool mdb)
    {
        // evidence/r-q97-ready-gate/createproperty-user-defined-props-and-lvprop-bytes-accdb-mdb (35889c4407.a1),
        // evidence/r-fix-cat-txn/create-props-accdb (97dfb05fb8.a1).
        DBEngineObject eng = CreateEngine();
        int version = mdb ? DbVersion40 : DbVersion120;
        string path = TempPath(mdb ? "q97-p2-props.mdb" : "q97-p2-props.accdb");

        DatabaseObject seed = As<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, version));
        Assert.Null(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(20), Amt DOUBLE)", DbFailOnError).Failure);
        Assert.Null(Method(seed, "Execute", "CREATE INDEX K ON T (K)", DbFailOnError).Failure);
        _ = As<QueryDefObject>(Method(seed, "CreateQueryDef", "Q1", "SELECT ID, K, Amt FROM T;"));
        Assert.Null(Method(seed, "Close").Failure);

        // Database: Append -> reopen -> Update -> reopen -> Delete -> Item fails 3270.
        DatabaseObject db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        PropertiesObject dbProps = As<PropertiesObject>(Get(db, "Properties"));
        Assert.Null(Method(dbProps, "Append", As<PropertyObject>(Method(db, "CreateProperty", "AppProp", 10, "hello"))).Failure);
        Assert.Equal("hello", TextOf(Get(As<PropertyObject>(Get(dbProps, "Item", "AppProp")), "Value")));
        Assert.Null(Method(db, "Close").Failure);

        db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        dbProps = As<PropertiesObject>(Get(db, "Properties"));
        PropertyObject appProp = As<PropertyObject>(Get(dbProps, "Item", "AppProp"));
        Assert.Equal("hello", TextOf(Get(appProp, "Value")));
        Assert.Null(Put(appProp, "Value", "world-updated").Failure);
        Assert.Equal("world-updated", TextOf(Get(appProp, "Value")));
        Assert.Null(Method(db, "Close").Failure);

        db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        dbProps = As<PropertiesObject>(Get(db, "Properties"));
        Assert.Null(Method(dbProps, "Delete", "AppProp").Failure);
        AssertDaoError(Get(dbProps, "Item", "AppProp"), 3270, "DAO.Properties", DaoErrors.PropertyNotFound);
        Assert.Null(Method(db, "Close").Failure);

        // TableDef, Field (including VT_UI1 DecimalPlaces), Index (97dfb05fb8.a1), and QueryDef lifecycle + persistence.
        db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        TableDefObject td = As<TableDefObject>(Get(As<DefinitionCollection>(Get(db, "TableDefs")), "Item", "T"));
        PropertiesObject tdProps = As<PropertiesObject>(Get(td, "Properties"));
        Assert.Null(Method(tdProps, "Append", As<PropertyObject>(Method(td, "CreateProperty", "Description", 10, "Table desc"))).Failure);
        Assert.Null(Method(tdProps, "Append", As<PropertyObject>(Method(td, "CreateProperty", "TagLong", 4, 42))).Failure);

        DefinitionFieldObject amt = As<DefinitionFieldObject>(Get(As<DefinitionCollection>(Get(td, "Fields")), "Item", "Amt"));
        PropertiesObject amtProps = As<PropertiesObject>(Get(amt, "Properties"));
        Assert.Null(Method(amtProps, "Append", As<PropertyObject>(Method(amt, "CreateProperty", "Description", 10, "Col desc"))).Failure);
        Assert.Null(Method(amtProps, "Append", As<PropertyObject>(Method(amt, "CreateProperty", "Format", 10, "#,##0.00"))).Failure);
        Assert.Null(Method(amtProps, "Append", As<PropertyObject>(Method(amt, "CreateProperty", "DecimalPlaces", 2, (byte)2))).Failure);

        IndexObject ixK = As<IndexObject>(Get(As<DefinitionCollection>(Get(td, "Indexes")), "Item", "K"));
        if (!mdb)
        {
            // evidence/r-fix-cat-txn/create-props-accdb (97dfb05fb8.a1 calls 45-47): Index.CreateProperty is recorded on ACCDB only.
            PropertiesObject ixProps = As<PropertiesObject>(Get(ixK, "Properties"));
            Assert.Null(Method(ixProps, "Append", As<PropertyObject>(Method(ixK, "CreateProperty", "CalcDbProp", 4, 2))).Failure);
        }
        else
        {
            AssertNotModelled(Method(ixK, "CreateProperty", "CalcDbProp", 4, 2), "NotModelled.IndexCreatePropertyMdb");
        }

        // Inherited Description on Q1 from T causes duplicate Append -> 3367 (97dfb05fb8.a1 call 51).
        QueryDefObject q1 = As<QueryDefObject>(Get(As<DefinitionCollection>(Get(db, "QueryDefs")), "Item", "Q1"));
        PropertiesObject q1Props = As<PropertiesObject>(Get(q1, "Properties"));
        AssertDaoError(Method(q1Props, "Append", As<PropertyObject>(Method(q1, "CreateProperty", "Description", 10, "Query desc"))), 3367, "DAO.Property", DaoErrors.AlreadyInCollection);
        Assert.Null(Method(db, "Close").Failure);

        // Reopen and verify all persisted properties, then delete TableDef/Field/Index properties and test QueryDef Description.
        db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        td = As<TableDefObject>(Get(As<DefinitionCollection>(Get(db, "TableDefs")), "Item", "T"));
        tdProps = As<PropertiesObject>(Get(td, "Properties"));
        Assert.Equal("Table desc", TextOf(Get(As<PropertyObject>(Get(tdProps, "Item", "Description")), "Value")));
        Assert.Equal(42, IntOf(Get(As<PropertyObject>(Get(tdProps, "Item", "TagLong")), "Value")));

        amt = As<DefinitionFieldObject>(Get(As<DefinitionCollection>(Get(td, "Fields")), "Item", "Amt"));
        amtProps = As<PropertiesObject>(Get(amt, "Properties"));
        Assert.Equal("Col desc", TextOf(Get(As<PropertyObject>(Get(amtProps, "Item", "Description")), "Value")));
        Assert.Equal("#,##0.00", TextOf(Get(As<PropertyObject>(Get(amtProps, "Item", "Format")), "Value")));
        PropertyObject decPlaces = As<PropertyObject>(Get(amtProps, "Item", "DecimalPlaces"));
        Assert.Equal(2, IntOf(Get(decPlaces, "Type")));
        Assert.Equal((byte)2, ByteOf(Get(decPlaces, "Value")));

        IndexObject? ixK2 = null;
        PropertiesObject? ixProps2 = null;
        if (!mdb)
        {
            ixK2 = As<IndexObject>(Get(As<DefinitionCollection>(Get(td, "Indexes")), "Item", "K"));
            ixProps2 = As<PropertiesObject>(Get(ixK2, "Properties"));
            Assert.Equal(2, IntOf(Get(As<PropertyObject>(Get(ixProps2, "Item", "CalcDbProp")), "Value")));
        }

        q1 = As<QueryDefObject>(Get(As<DefinitionCollection>(Get(db, "QueryDefs")), "Item", "Q1"));
        q1Props = As<PropertiesObject>(Get(q1, "Properties"));
        Assert.Equal("Table desc", TextOf(Get(As<PropertyObject>(Get(q1Props, "Item", "Description")), "Value")));

        Assert.Null(Method(tdProps, "Delete", "Description").Failure);
        Assert.Null(Method(tdProps, "Delete", "TagLong").Failure);
        Assert.Null(Method(amtProps, "Delete", "Description").Failure);
        Assert.Null(Method(amtProps, "Delete", "Format").Failure);
        Assert.Null(Method(amtProps, "Delete", "DecimalPlaces").Failure);
        if (ixProps2 is not null)
        {
            Assert.Null(Method(ixProps2, "Delete", "CalcDbProp").Failure);
        }
        Assert.Null(Method(db, "Close").Failure);

        // QueryDef own Description append -> reopen -> delete (35889c4407.a1 calls 173-196, 413-436).
        db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        q1 = As<QueryDefObject>(Get(As<DefinitionCollection>(Get(db, "QueryDefs")), "Item", "Q1"));
        q1Props = As<PropertiesObject>(Get(q1, "Properties"));
        Assert.Null(Method(q1Props, "Append", As<PropertyObject>(Method(q1, "CreateProperty", "Description", 10, "Query desc"))).Failure);
        Assert.Equal("Query desc", TextOf(Get(As<PropertyObject>(Get(q1Props, "Item", "Description")), "Value")));
        Assert.Null(Method(db, "Close").Failure);

        db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        q1 = As<QueryDefObject>(Get(As<DefinitionCollection>(Get(db, "QueryDefs")), "Item", "Q1"));
        q1Props = As<PropertiesObject>(Get(q1, "Properties"));
        Assert.Equal("Query desc", TextOf(Get(As<PropertyObject>(Get(q1Props, "Item", "Description")), "Value")));
        Assert.Null(Method(q1Props, "Delete", "Description").Failure);
        AssertDaoError(Get(q1Props, "Item", "Description"), 3270, "DAO.Properties", DaoErrors.PropertyNotFound);

        // Full 35889c4407.a1 error matrix across Database, TableDef, Field, QueryDef.
        dbProps = As<PropertiesObject>(Get(db, "Properties"));
        Assert.Null(Method(dbProps, "Append", As<PropertyObject>(Method(db, "CreateProperty", "DupP", 10, "v1"))).Failure);
        AssertDaoError(Method(dbProps, "Append", As<PropertyObject>(Method(db, "CreateProperty", "DupP", 10, "v2"))), 3367, "DAO.Property", DaoErrors.AlreadyInCollection);
        AssertDaoError(Method(dbProps, "Delete", "Name"), 3384, "DAO.Properties", DaoErrors.CannotDeleteBuiltInProperty);
        AssertDaoError(Method(dbProps, "Delete", "NoSuchProp"), 3265, "DAO.Properties", DaoErrors.ItemNotFound);

        td = As<TableDefObject>(Get(As<DefinitionCollection>(Get(db, "TableDefs")), "Item", "T"));
        tdProps = As<PropertiesObject>(Get(td, "Properties"));
        AssertDaoError(Method(tdProps, "Delete", "Name"), 3384, "DAO.Properties", DaoErrors.CannotDeleteBuiltInProperty);
        AssertDaoError(Method(tdProps, "Delete", "NoSuchProp"), 3265, "DAO.Properties", DaoErrors.ItemNotFound);

        amt = As<DefinitionFieldObject>(Get(As<DefinitionCollection>(Get(td, "Fields")), "Item", "Amt"));
        amtProps = As<PropertiesObject>(Get(amt, "Properties"));
        AssertDaoError(Method(amtProps, "Delete", "Name"), 3384, "DAO.Properties", DaoErrors.CannotDeleteBuiltInProperty);
        AssertDaoError(Method(amtProps, "Delete", "NoSuchProp"), 3265, "DAO.Properties", DaoErrors.ItemNotFound);

        AssertDaoError(Method(q1Props, "Delete", "SQL"), 3384, "DAO.Properties", DaoErrors.CannotDeleteBuiltInProperty);
        AssertDaoError(Method(q1Props, "Delete", "NoSuchProp"), 3265, "DAO.Properties", DaoErrors.ItemNotFound);
        Assert.Null(Method(db, "Close").Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Linked_table_RefreshLink_DDL_and_IN_clause_error_parity_matches_r_q97(bool mdb)
    {
        // evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb (0d00124a46.a1).
        DBEngineObject eng = CreateEngine();
        int version = mdb ? DbVersion40 : DbVersion120;
        string ext = mdb ? ".mdb" : ".accdb";
        string otherExt = mdb ? ".accdb" : ".mdb";

        string src = TempPath($"q97-p3-src{ext}");
        DatabaseObject dbSrc = As<DatabaseObject>(Method(eng, "CreateDatabase", src, DbLangGeneral, version));
        Assert.Null(Method(dbSrc, "Execute", "CREATE TABLE SrcT (Id LONG CONSTRAINT PK_SrcT PRIMARY KEY, V LONG, S TEXT(20))", DbFailOnError).Failure);
        Assert.Null(Method(dbSrc, "Execute", "INSERT INTO SrcT (Id, V, S) VALUES (1, 10, 'one')", DbFailOnError).Failure);
        Assert.Null(Method(dbSrc, "Execute", "INSERT INTO SrcT (Id, V, S) VALUES (2, 20, 'two')", DbFailOnError).Failure);
        Assert.Null(Method(dbSrc, "Execute", "INSERT INTO SrcT (Id, V, S) VALUES (3, 30, 'three')", DbFailOnError).Failure);
        Assert.Null(Method(dbSrc, "Close").Failure);

        string src2 = TempPath($"q97-p3-src2{ext}");
        DatabaseObject dbSrc2 = As<DatabaseObject>(Method(eng, "CreateDatabase", src2, DbLangGeneral, version));
        Assert.Null(Method(dbSrc2, "Execute", "CREATE TABLE SrcT (Id LONG CONSTRAINT PK_SrcT PRIMARY KEY, V LONG, S TEXT(20), Extra TEXT(15))", DbFailOnError).Failure);
        Assert.Null(Method(dbSrc2, "Execute", "INSERT INTO SrcT (Id, V, S, Extra) VALUES (10, 100, 'ten', 'ex10')", DbFailOnError).Failure);
        Assert.Null(Method(dbSrc2, "Execute", "INSERT INTO SrcT (Id, V, S, Extra) VALUES (20, 200, 'twenty', 'ex20')", DbFailOnError).Failure);
        Assert.Null(Method(dbSrc2, "Close").Failure);

        // Cross-format neighbor file to verify negative boundary stays refused by name.
        string crossFmt = TempPath($"q97-p3-cross{otherExt}");
        DatabaseObject dbCross = As<DatabaseObject>(Method(eng, "CreateDatabase", crossFmt, DbLangGeneral, mdb ? DbVersion120 : DbVersion40));
        Assert.Null(Method(dbCross, "Execute", "CREATE TABLE SrcT (Id LONG CONSTRAINT PK_SrcT PRIMARY KEY)", DbFailOnError).Failure);
        Assert.Null(Method(dbCross, "Close").Failure);

        string host = TempPath($"q97-p3-host{ext}");
        DatabaseObject h0 = As<DatabaseObject>(Method(eng, "CreateDatabase", host, DbLangGeneral, version));
        if (!mdb)
        {
            DispatchObject lk0 = As<DispatchObject>(Method(h0, "CreateTableDef", "LnkT", 0, "SrcT", $";DATABASE={src}"));
            DefinitionCollection tds0 = As<DefinitionCollection>(Get(h0, "TableDefs"));
            Assert.Null(Method(tds0, "Append", lk0).Failure);
            Assert.Null(Method(tds0, "Refresh").Failure);
            Assert.Equal(1073741824, IntOf(Get(lk0, "Attributes")));
            Assert.Equal($";DATABASE={src}", TextOf(Get(lk0, "Connect")));
            Assert.Equal("SrcT", TextOf(Get(lk0, "SourceTableName")));
        }
        Assert.Null(Method(h0, "Close").Failure);

        // Phase 1: SQL IN-clause error parity on BOTH ACCDB and Jet 4 MDB (0d00124a46.a1 calls 37-43, 154-160).
        DatabaseObject h1 = As<DatabaseObject>(Method(eng, "OpenDatabase", host, false, false));
        string missing = TempPath($"q97-p3-missing{ext}");
        AssertDaoError(Method(h1, "OpenRecordset", $"SELECT * FROM SrcT IN '{src}' ORDER BY Id", 4), 3251, "DAO.Database", DaoErrors.NotSupportedForType);
        AssertDaoError(Method(h1, "OpenRecordset", $"SELECT * FROM SrcT IN '{src}' ORDER BY Id", 2), 3251, "DAO.Database", DaoErrors.NotSupportedForType);
        AssertDaoError(Method(h1, "OpenRecordset", $"SELECT * FROM [;DATABASE={src}].SrcT ORDER BY Id", 4), 3251, "DAO.Database", DaoErrors.NotSupportedForType);
        AssertDaoError(Method(h1, "OpenRecordset", $"SELECT * FROM [MS Access;DATABASE={src}].SrcT ORDER BY Id", 4), 3251, "DAO.Database", DaoErrors.NotSupportedForType);
        AssertDaoError(Method(h1, "Execute", $"INSERT INTO SrcT (Id, V, S) IN '{src}' VALUES (4, 40, 'four')", DbFailOnError), 3251, "DAO.Database", DaoErrors.NotSupportedForType);
        AssertDaoError(Method(h1, "Execute", $"UPDATE SrcT IN '{src}' SET V = 44, S = 'four-u' WHERE Id = 4", DbFailOnError), 3251, "DAO.Database", DaoErrors.NotSupportedForType);
        AssertDaoError(Method(h1, "OpenRecordset", $"SELECT * FROM SrcT IN '{missing}'", 4), 3024, "DAO.Database", DaoErrors.FileNotFound(missing));

        // Negative boundaries stay refused by name (cross-format IN, Type=2 BracketDot, DELETE IN, Options=0 INSERT...VALUES/UPDATE, MDB InEmptyWithConnect).
        AssertNotModelled(Method(h1, "OpenRecordset", $"SELECT * FROM SrcT IN '{crossFmt}' ORDER BY Id", 4), "NotModelled.ExternalSource");
        AssertNotModelled(Method(h1, "OpenRecordset", $"SELECT * FROM [;DATABASE={src}].SrcT ORDER BY Id", 2), "NotModelled.ExternalSource");
        AssertNotModelled(Method(h1, "Execute", $"DELETE FROM SrcT IN '{src}' WHERE Id = 1", DbFailOnError), "NotModelled.ExternalDatabaseAction");
        AssertNotModelled(Method(h1, "Execute", $"INSERT INTO SrcT (Id, V, S) IN '{src}' VALUES (4, 40, 'four')", 0), "NotModelled.ExternalDatabaseAction");
        AssertNotModelled(Method(h1, "Execute", $"UPDATE SrcT IN '{src}' SET V = 44, S = 'four-u' WHERE Id = 4", 0), "NotModelled.ExternalDatabaseAction");
        if (mdb)
        {
            AssertNotModelled(Method(h1, "OpenRecordset", $"SELECT * FROM SrcT IN '' [;DATABASE={src}] ORDER BY Id", 4), "NotModelled.ExternalSource");
            // Jet 4 MDB linked-table catalog append/refresh is gated in CalcDb.Catalog/SchemaWriter.
            Assert.Null(Method(h1, "Close").Failure);
            return;
        }

        // Gate 4 Major 3: Index.CreateProperty on a linked TableDef is refused as NotModelled.LinkedTable.
        TableDefObject lnkTd = As<TableDefObject>(Get(As<DefinitionCollection>(Get(h1, "TableDefs")), "Item", "LnkT"));
        IndexObject lnkIx = As<IndexObject>(Get(As<DefinitionCollection>(Get(lnkTd, "Indexes")), "Item", "PK_SrcT"));
        AssertNotModelled(Method(lnkIx, "CreateProperty", "P", 4, 1), "NotModelled.LinkedTable");

        // ALTER TABLE on linked table -> 3611; DELETE -> 1 row; DROP TABLE -> link-only removal preserving SrcT.
        AssertDaoError(Method(h1, "Execute", "ALTER TABLE LnkT ADD COLUMN X LONG", DbFailOnError), 3611, "DAO.Database", "Cannot execute data definition statements on linked data sources.");
        Assert.Null(Method(h1, "Execute", "DELETE FROM LnkT WHERE Id = 1", DbFailOnError).Failure);
        Assert.Equal(1, IntOf(Get(h1, "RecordsAffected")));
        List<object?[]> afterDel = ReadAllRows(h1, "SELECT * FROM LnkT ORDER BY Id");
        Assert.Equal(2, afterDel.Count);
        Assert.Equal(2, afterDel[0][0]);
        Assert.Equal(3, afterDel[1][0]);

        Assert.Null(Method(h1, "Execute", "DROP TABLE LnkT", DbFailOnError).Failure);
        DefinitionCollection tds1 = As<DefinitionCollection>(Get(h1, "TableDefs"));
        Assert.Null(Method(tds1, "Refresh").Failure);
        AssertDaoError(Get(tds1, "Item", "LnkT"), 3265, "DAO.TableDefs");
        Assert.Null(Method(h1, "Close").Failure);

        DatabaseObject srcChk = As<DatabaseObject>(Method(eng, "OpenDatabase", src, false, true));
        Assert.Equal(2, ReadAllRows(srcChk, "SELECT Id, V, S FROM SrcT ORDER BY Id").Count);
        Assert.Null(Method(srcChk, "Close").Failure);

        // Phase 2: Re-link, ALTER target SrcT (ADD COLUMN AddedCol), RefreshLink picks up 4th column, then switch to src2.
        DatabaseObject h2 = As<DatabaseObject>(Method(eng, "OpenDatabase", host, false, false));
        DefinitionCollection tds2 = As<DefinitionCollection>(Get(h2, "TableDefs"));
        Assert.Null(Method(tds2, "Append", As<DispatchObject>(Method(h2, "CreateTableDef", "LnkT", 0, "SrcT", $";DATABASE={src}"))).Failure);
        Assert.Null(Method(tds2, "Refresh").Failure);
        TableDefObject lkr = As<TableDefObject>(Get(tds2, "Item", "LnkT"));
        Assert.Equal(3, IntOf(Get(As<DefinitionCollection>(Get(lkr, "Fields")), "Count")));

        // Query once so _linkedSessions caches src, then alter src via a separate unpooled engine to test RefreshLink cache refresh too!
        Assert.Equal(2, ReadAllRows(h2, "SELECT * FROM LnkT ORDER BY Id").Count);
        DBEngineObject engTarget = CreateEngine();
        DatabaseObject srcAlt = As<DatabaseObject>(Method(engTarget, "OpenDatabase", src, false, false));
        Assert.Null(Method(srcAlt, "Execute", "ALTER TABLE SrcT ADD COLUMN AddedCol TEXT(12)", DbFailOnError).Failure);
        Assert.Null(Method(srcAlt, "Execute", "UPDATE SrcT SET AddedCol = 'new'", DbFailOnError).Failure);
        Assert.Null(Method(srcAlt, "Close").Failure);

        Assert.Null(Method(lkr, "RefreshLink").Failure);
        DefinitionCollection fields1 = As<DefinitionCollection>(Get(lkr, "Fields"));
        Assert.Equal(4, IntOf(Get(fields1, "Count")));
        Assert.Equal("AddedCol", TextOf(Get(As<DefinitionFieldObject>(Get(fields1, "Item", 3)), "Name")));
        List<object?[]> rows1 = ReadAllRows(h2, "SELECT * FROM LnkT ORDER BY Id");
        Assert.Equal(2, rows1.Count);
        Assert.Equal("new", rows1[0][3]);
        Assert.Equal("new", rows1[1][3]);

        // Switch Connect to src2 and RefreshLink.
        Assert.Null(Put(lkr, "Connect", $";DATABASE={src2}").Failure);
        Assert.Null(Method(lkr, "RefreshLink").Failure);
        Assert.Equal($";DATABASE={src2}", TextOf(Get(lkr, "Connect")));
        DefinitionCollection fields2 = As<DefinitionCollection>(Get(lkr, "Fields"));
        Assert.Equal(4, IntOf(Get(fields2, "Count")));
        Assert.Equal("Extra", TextOf(Get(As<DefinitionFieldObject>(Get(fields2, "Item", 3)), "Name")));
        List<object?[]> rows2 = ReadAllRows(h2, "SELECT * FROM LnkT ORDER BY Id");
        Assert.Equal(2, rows2.Count);
        Assert.Equal([10, 100, "ten", "ex10"], rows2[0]);
        Assert.Equal([20, 200, "twenty", "ex20"], rows2[1]);
        Assert.Null(Method(h2, "Close").Failure);
    }
}
