using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;
using ParameterObject = CalcDb.Com.Dao.ParameterObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 156 Track 2 end-to-end COM (DAO + ADO) parity tests for <c>r-q76-lab-ready-gate</c>:
/// <list type="bullet">
/// <item><c>evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts</c> (<c>60c3603df0.a1</c>)</item>
/// <item><c>evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion</c> (<c>b14a7ad016.a1</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave156R76ComTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int DbOpenSnapshot = 4;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w156-com-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1562, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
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

    private DBEngineObject CreateEngine(ulong bindingIdentity = 0xDA0_1562)
    {
        nint engine;
        var binding = bindingIdentity == 0xDA0_1562
            ? _engine.Binding
            : new HostBinding(bindingIdentity, Standalone: true, 0, 0, 0, 0, 0);
        Assert.Equal(0, DBEngineObject.Create(binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
    }

    private StreamObject CreateAdoStream()
    {
        nint stm;
        Assert.Equal(0, StreamObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &stm));
        _held.Add(stm);
        StreamObject obj = ComObject.Recover<StreamObject>(stm);
        _ptrs[obj] = stm;
        return obj;
    }

    private CalcDb.Com.Ado.RecordsetObject CreateAdoRecordset()
    {
        nint rs;
        Assert.Equal(0, CalcDb.Com.Ado.RecordsetObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &rs));
        _held.Add(rs);
        CalcDb.Com.Ado.RecordsetObject obj = ComObject.Recover<CalcDb.Com.Ado.RecordsetObject>(rs);
        _ptrs[obj] = rs;
        return obj;
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Empty;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? 0xFFFF : 0;
                break;
            case string text:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(text);
                break;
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

    private CallResult Method(DispatchObject target, string member, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, InvokeKind.Method);
        int count = Math.Max(args.Length, decl.Parameters.Count);
        nint[] padded = new nint[count];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(decl, padded);
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static int Int32Of(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        int val = (VarType)v.Vt switch
        {
            VarType.I2 => (short)v.Int64,
            VarType.I4 => (int)v.Int64,
            _ => throw new InvalidOperationException($"Expected integer variant, got {(VarType)v.Vt}."),
        };
        r.ReleaseUntaken();
        return val;
    }

    private static string TextOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string text = Bstrs.Chars(ptr).ToString();
        r.ReleaseUntaken();
        return text;
    }

    private static bool BoolOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal((ushort)VarType.Bool, v.Vt);
        bool val = (short)v.Int64 != 0;
        r.ReleaseUntaken();
        return val;
    }

    private static NativeVariant[,] ReadGetRows2D(CallResult r, out int cols, out int rows)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        using OwnedVariant owned = r.Value!;
        Assert.Equal((ushort)(VarType.Array | VarType.Variant), owned.Pointer->Vt);
        nint psa = owned.Pointer->Pointer;
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal(2, shape.Length);
        cols = shape[0].Count;
        rows = shape[1].Count;
        var grid = new NativeVariant[cols, rows];
        for (int row = 0; row < rows; row++)
        {
            for (int col = 0; col < cols; col++)
            {
                NativeVariant cell = *(NativeVariant*)SafeArrays.ElementPointer(psa, shape[0].Lower + col, shape[1].Lower + row);
                if ((VarType)cell.Vt == VarType.Bstr && cell.Pointer != 0)
                {
                    cell.Pointer = Marshal.StringToBSTR(Bstrs.Chars(cell.Pointer).ToString());
                }
                grid[col, row] = cell;
            }
        }
        return grid;
    }

    private static void FreeGridBstrs(NativeVariant[,] grid)
    {
        for (int c = 0; c < grid.GetLength(0); c++)
        {
            for (int r = 0; r < grid.GetLength(1); r++)
            {
                if ((VarType)grid[c, r].Vt == VarType.Bstr && grid[c, r].Pointer != 0)
                {
                    Marshal.FreeBSTR(grid[c, r].Pointer);
                }
            }
        }
    }

    [Fact]
    public void Target2_full_dao_and_ado_replay_including_identity_getrows_and_structural_parity()
    {
        // evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion (b14a7ad016.a1 calls 3-126).
        string path = Path.Combine(_dir, "q76-q4.accdb");
        DBEngineObject eng = CreateEngine(0xDA0_1562);

        DatabaseObject d0 = As<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        string[] setupSql =
        [
            "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, Tag TEXT(20))",
            "INSERT INTO T VALUES (1, 10, 'a')",
            "INSERT INTO T VALUES (2, 20, 'b')",
            "CREATE TABLE AutoT (AId COUNTER CONSTRAINT PK_AutoT PRIMARY KEY, Title TEXT(20))",
            "CREATE TABLE DtT (ID LONG CONSTRAINT PK_DtT PRIMARY KEY, D DATETIME2, D2 DATETIME2)",
            "INSERT INTO DtT VALUES (1, '0001-01-01 00:00:00.0000000', '0001-01-01 00:00:00.0000000')",
            "INSERT INTO DtT VALUES (2, '2024-01-01 00:00:00.0000000', '2024-01-01 00:00:00.0000000')",
            "INSERT INTO DtT VALUES (3, '2026-03-05 13:45:01.1234567', Null)",
            "INSERT INTO DtT VALUES (4, Null, '2024-01-01 00:00:00.0000000')",
            "CREATE TABLE DelT (ID LONG CONSTRAINT PK_DelT PRIMARY KEY, V TEXT(20))",
            "INSERT INTO DelT VALUES (1, 'x')",
            "INSERT INTO DelT VALUES (2, 'y')",
            "INSERT INTO DelT VALUES (3, 'z')",
        ];
        foreach (string s in setupSql)
        {
            Assert.Null(Method(d0, "Execute", s, DbFailOnError).Failure);
        }
        Assert.Null(Method(d0, "Close").Failure);

        DatabaseObject db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));

        // Calls 24-29: Null-first UNION ALL with shadowing alias Id in WHERE.
        DispatchObject ru1 = As<DispatchObject>(Method(db, "OpenRecordset",
            "SELECT 1 AS Id, Null AS Tag FROM T WHERE ID = 1 UNION ALL SELECT 2, 'x' FROM T WHERE ID = 1", DbOpenSnapshot));
        DispatchObject ru1f = As<DispatchObject>(Get(ru1, "Fields"));
        Assert.Equal(2, Int32Of(Get(ru1f, "Count")));
        DispatchObject f0 = As<DispatchObject>(Get(ru1f, "Item", 0));
        Assert.Equal("Id", TextOf(Get(f0, "Name")));
        Assert.Equal(4, Int32Of(Get(f0, "Type")));
        Assert.Equal(4, Int32Of(Get(f0, "Size")));
        DispatchObject f1 = As<DispatchObject>(Get(ru1f, "Item", 1));
        Assert.Equal("Tag", TextOf(Get(f1, "Name")));
        Assert.Equal(10, Int32Of(Get(f1, "Type")));
        Assert.Equal(255, Int32Of(Get(f1, "Size")));

        NativeVariant[,] g1 = ReadGetRows2D(Method(ru1, "GetRows", 5), out int g1Cols, out int g1Rows);
        try
        {
            Assert.Equal((2, 2), (g1Cols, g1Rows));
            Assert.Equal(1, (int)g1[0, 0].Int64);
            Assert.Equal((ushort)VarType.Null, g1[1, 0].Vt);
            Assert.Equal(2, (int)g1[0, 1].Int64);
            Assert.Equal("x", Bstrs.Chars(g1[1, 1].Pointer).ToString());
        }
        finally
        {
            FreeGridBstrs(g1);
        }
        Assert.Null(Method(ru1, "Close").Failure);

        // Calls 47-59: QueryDef parameter coercion + 3421 on invalid DateTime.
        DispatchObject qd = As<DispatchObject>(Method(db, "CreateQueryDef", "",
            "PARAMETERS pLong Long, pTxt Text(30), pDt DateTime; SELECT pLong AS L, pTxt AS T, pDt AS D FROM T WHERE ID = 1"));
        DispatchObject qps = As<DispatchObject>(Get(qd, "Parameters"));
        ParameterObject pl = As<ParameterObject>(Get(qps, "Item", "pLong"));
        ParameterObject pt = As<ParameterObject>(Get(qps, "Item", "pTxt"));
        ParameterObject pd = As<ParameterObject>(Get(qps, "Item", "pDt"));
        Assert.Null(Put(pl, "Value", "2").Failure);
        Assert.Null(Put(pt, "Value", 123).Failure);
        Assert.Null(Put(pd, "Value", "2026-01-15").Failure);
        DispatchObject rqp = As<DispatchObject>(Method(qd, "OpenRecordset", DbOpenSnapshot));
        NativeVariant[,] gp = ReadGetRows2D(Method(rqp, "GetRows", 2), out int gpCols, out int gpRows);
        try
        {
            Assert.Equal((3, 1), (gpCols, gpRows));
            Assert.Equal(2, (int)gp[0, 0].Int64);
            Assert.Equal("123", Bstrs.Chars(gp[1, 0].Pointer).ToString());
            Assert.Equal((ushort)VarType.Date, gp[2, 0].Vt);
            Assert.Equal(46037.0, gp[2, 0].Double);
        }
        finally
        {
            FreeGridBstrs(gp);
        }
        Assert.Null(Method(rqp, "Close").Failure);
        CallResult badDate = Put(pd, "Value", "not-a-date");
        Assert.Equal(3421, badDate.Failure?.Number);
        Assert.Null(Method(qd, "Close").Failure);

        // Calls 79-86: 3 AutoT inserts -> SELECT @@IDENTITY -> GetRows(2) returns [0+1, 0+1] = VT_I4 3 and advances to EOF.
        Assert.Null(Method(db, "Execute", "INSERT INTO AutoT (Title) VALUES ('r1')", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO AutoT (Title) VALUES ('r2')", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO AutoT (Title) VALUES ('r3')", DbFailOnError).Failure);

        IdentityRecordsetObject rid0 = As<IdentityRecordsetObject>(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS IdBeforeClose", DbOpenSnapshot));
        NativeVariant[,] gi0 = ReadGetRows2D(Method(rid0, "GetRows", 2), out int gi0Cols, out int gi0Rows);
        Assert.Equal((1, 1), (gi0Cols, gi0Rows));
        Assert.Equal((ushort)VarType.I4, gi0[0, 0].Vt);
        Assert.Equal(3, (int)gi0[0, 0].Int64);
        Assert.True(BoolOf(Get(rid0, "EOF")));
        Assert.Null(Method(rid0, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);

        // Calls 92-119: Reopen -> @@IDENTITY persists (3) across reopen, UPDATE, and failed INSERT; DELETE specifier checks.
        DatabaseObject db2 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        IdentityRecordsetObject rid1 = As<IdentityRecordsetObject>(Method(db2, "OpenRecordset", "SELECT @@IDENTITY AS IdAfterReopen", DbOpenSnapshot));
        NativeVariant[,] gi1 = ReadGetRows2D(Method(rid1, "GetRows", 2), out int gi1Cols, out int gi1Rows);
        Assert.Equal((1, 1), (gi1Cols, gi1Rows));
        Assert.Equal(3, (int)gi1[0, 0].Int64);
        Assert.Null(Method(rid1, "Close").Failure);

        Assert.Null(Method(db2, "Execute", "UPDATE T SET V = 11 WHERE ID = 1", DbFailOnError).Failure);
        Assert.Equal(3134, Method(db2, "Execute", "INSERT INTO MissingTbl (ID, NOTE) VALUES (1, 'x')", DbFailOnError).Failure?.Number);

        IdentityRecordsetObject rid2 = As<IdentityRecordsetObject>(Method(db2, "OpenRecordset", "SELECT @@IDENTITY AS IdAfterUpdAndFail", DbOpenSnapshot));
        NativeVariant[,] gi2 = ReadGetRows2D(Method(rid2, "GetRows", 2), out int gi2Cols, out int gi2Rows);
        Assert.Equal((1, 1), (gi2Cols, gi2Rows));
        Assert.Equal(3, (int)gi2[0, 0].Int64);
        Assert.Null(Method(rid2, "Close").Failure);

        Assert.Equal(3134, Method(db2, "Execute", "INSERT INTO T (ID, NOTE) VALUES (9, 'x')", DbFailOnError).Failure?.Number);
        Assert.Equal(3061, Method(db2, "OpenRecordset", "SELECT ID, NOTE FROM T", DbOpenSnapshot).Failure?.Number);

        Assert.Null(Method(db2, "Execute", "DELETE WrongTable.* FROM DelT WHERE ID = 1", DbFailOnError).Failure);
        Assert.Equal(1, Int32Of(Get(db2, "RecordsAffected")));
        Assert.Null(Method(db2, "Execute", "DELETE NoSuchCol FROM DelT WHERE ID = 2", DbFailOnError).Failure);
        Assert.Equal(1, Int32Of(Get(db2, "RecordsAffected")));
        Assert.Null(Method(db2, "Execute", "DELETE DelT.NoSuchCol FROM DelT WHERE ID = 3", DbFailOnError).Failure);
        Assert.Equal(1, Int32Of(Get(db2, "RecordsAffected")));
        Assert.Null(Method(db2, "Execute", "INSERT INTO DelT VALUES (4, 'w')", DbFailOnError).Failure);
        Assert.Null(Method(db2, "Execute", "DELETE DelT.* FROM DelT AS d", DbFailOnError).Failure);
        Assert.Equal(1, Int32Of(Get(db2, "RecordsAffected")));
        Assert.Null(Method(db2, "Close").Failure);

        // Calls 124-126: ADODB.Recordset.Open(closedStream) -> 0x800A0BB9.
        StreamObject stmClosed = CreateAdoStream();
        CalcDb.Com.Ado.RecordsetObject rsClosed = CreateAdoRecordset();
        CallResult openClosed = Method(rsClosed, "Open", stmClosed);
        Assert.NotNull(openClosed.Failure);
        Assert.Equal(unchecked((int)0x800A0BB9), openClosed.Failure!.Scode);
        Assert.Equal("ADODB.Recordset", openClosed.Failure.Source);
    }

    [Fact]
    public void IdentityRecordset_GetRows_refuses_unrecorded_boundaries_honestly()
    {
        // Negative-boundary checks for IdentityRecordsetObject.GetRows:
        // EOF, omitted/non-I4/non-positive/over-ceiling NumRows, Closed (3420), and Jet 4 MDB.
        string accdbPath = Path.Combine(_dir, "id-bounds.accdb");
        string mdbPath = Path.Combine(_dir, "id-bounds.mdb");
        DBEngineObject eng = CreateEngine(0xDA0_1563);

        DatabaseObject accdb = As<DatabaseObject>(Method(eng, "CreateDatabase", accdbPath, DbLangGeneral, DbVersion120));
        IdentityRecordsetObject rs = As<IdentityRecordsetObject>(Method(accdb, "OpenRecordset", "SELECT @@IDENTITY AS Id", DbOpenSnapshot));

        // Omitted, non-I4, non-positive, and ceiling-band counts refuse by name without advancing EOF.
        Assert.Contains("NotModelled.IdentityGetRowsCount", Method(rs, "GetRows").Failure!.Description);
        Assert.Contains("NotModelled.IdentityGetRowsCount", Method(rs, "GetRows", "2").Failure!.Description);
        Assert.Contains("NotModelled.IdentityGetRowsCount", Method(rs, "GetRows", 0).Failure!.Description);
        Assert.Contains("NotModelled.IdentityGetRowsCount", Method(rs, "GetRows", -1).Failure!.Description);
        Assert.Contains("NotModelled.IdentityGetRowsCount", Method(rs, "GetRows", 1_000_001).Failure!.Description);
        Assert.False(BoolOf(Get(rs, "EOF")));

        // Positive VT_I4 succeeds and advances to EOF; a second GetRows at EOF refuses by name.
        NativeVariant[,] grid = ReadGetRows2D(Method(rs, "GetRows", 2), out int cols, out int rows);
        Assert.Equal((1, 1), (cols, rows));
        Assert.Equal(0, (int)grid[0, 0].Int64);
        Assert.True(BoolOf(Get(rs, "EOF")));
        Assert.Contains("NotModelled.IdentityGetRowsAtEof", Method(rs, "GetRows", 2).Failure!.Description);

        // Closed recordset fails DAO 3420.
        Assert.Null(Method(rs, "Close").Failure);
        Assert.Equal(3420, Method(rs, "GetRows", 2).Failure?.Number);
        Assert.Null(Method(accdb, "Close").Failure);

        // Jet 4 MDB SELECT @@IDENTITY GetRows stays refused by name.
        DatabaseObject mdb = As<DatabaseObject>(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40));
        IdentityRecordsetObject rsMdb = As<IdentityRecordsetObject>(Method(mdb, "OpenRecordset", "SELECT @@IDENTITY AS Id", DbOpenSnapshot));
        Assert.Contains("NotModelled.IdentityGetRowsMdb", Method(rsMdb, "GetRows", 2).Failure!.Description);
        Assert.Null(Method(rsMdb, "Close").Failure);
        Assert.Null(Method(mdb, "Close").Failure);
    }
}
