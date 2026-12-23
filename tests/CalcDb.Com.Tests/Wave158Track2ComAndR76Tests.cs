using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 158 Track 2 end-to-end COM DAO parity replay tests:
/// <list type="bullet">
/// <item><c>evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete</c> (<c>6e2891041b.a1</c>)</item>
/// <item><c>evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb</c> (<c>a2871bf4f5.a1</c>) and
/// <c>evidence/r-fix-cat-txn/cx-drop-complex-column-refreshed</c> (<c>fbd01cceae.a1</c>)</item>
/// <item><c>evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb</c> (<c>5fb76f825f.a1</c>)</item>
/// <item><c>evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union</c> (<c>589e0df79e.a1</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave158Track2ComAndR76Tests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int DbOpenTable = 1;
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;

    private static int s_nextIdentity;
    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w158-t2-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);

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

    private DBEngineObject CreateEngine()
    {
        nint engine;
        var binding = new HostBinding(unchecked((uint)(0xDA15_8200 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
        Assert.Equal(0, DBEngineObject.Create(binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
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
            default:
                throw new InvalidOperationException($"Unsupported test arg type {value.GetType()}.");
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

    private CallResult Item(DispatchObject collection, object indexOrName)
    {
        MemberDecl decl = collection.Declaration.Member("Item", InvokeKind.PropertyGet);
        return collection.Run(decl, [Arg(indexOrName)]);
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

    private static void Ok(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        r.ReleaseUntaken();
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

    private static double DoubleOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.True((VarType)v.Vt is VarType.Date or VarType.R8, $"Expected Date/R8, got {(VarType)v.Vt}.");
        double val = BitConverter.Int64BitsToDouble(v.Int64);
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

    private static void AssertDecimal(NativeVariant v, byte scale, byte sign, uint hi, uint mid, uint lo)
    {
        Assert.Equal((ushort)VarType.Decimal, v.Vt);
        byte* raw = (byte*)&v;
        Assert.Equal(scale, raw[2]);
        Assert.Equal(sign, raw[3]);
        Assert.Equal(hi, *(uint*)(raw + 4));
        Assert.Equal(lo, *(uint*)(raw + 8));
        Assert.Equal(mid, *(uint*)(raw + 12));
    }

    [Fact]
    public void Target1_r_q76_calc_decimal00_avg_currency_and_joined_delete_full_com_replay()
    {
        // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1).
        string accdbPath = Path.Combine(_dir, "q76-q5.accdb");
        DBEngineObject eng = CreateEngine();

        DatabaseObject da0 = As<DatabaseObject>(Method(eng, "CreateDatabase", accdbPath, DbLangGeneral, DbVersion120));
        DispatchObject tds0 = As<DispatchObject>(Get(da0, "TableDefs"));

        // Calls 5-12: TCalcCDecFail with CDec(12) -> 0x800A0F6E (3950), DAO.TableDef, "Syntax error in expression.", HelpFile=null, HelpContext=-1
        {
            DispatchObject tcf = As<DispatchObject>(Method(da0, "CreateTableDef", "TCalcCDecFail"));
            DispatchObject tcff = As<DispatchObject>(Get(tcf, "Fields"));
            DispatchObject fi = As<DispatchObject>(Method(tcf, "CreateField", "ID", 4));
            Ok(Method(tcff, "Append", fi));
            DispatchObject fd = As<DispatchObject>(Method(tcf, "CreateField", "CDec12", 20));
            Ok(Put(fd, "Expression", "CDec(12)"));
            Ok(Method(tcff, "Append", fd));
            CallResult fail = Method(tds0, "Append", tcf);
            Assert.NotNull(fail.Failure);
            Assert.Equal(unchecked((int)0x800A0F6E), fail.Failure!.Scode);
            Assert.Equal("DAO.TableDef", fail.Failure.Source);
            Assert.Equal("Syntax error in expression.", fail.Failure.Description);
            Assert.Null(fail.Failure.HelpFile);
            Assert.Equal(-1, fail.Failure.HelpContext);
            Assert.False(fail.Failure.PublishesErrorInfo);
        }

        // Calls 17-26: TDMul with [A] * 2 -> succeeds
        {
            DispatchObject tdm = As<DispatchObject>(Method(da0, "CreateTableDef", "TDMul"));
            DispatchObject tdmf = As<DispatchObject>(Get(tdm, "Fields"));
            Ok(Method(tdmf, "Append", As<DispatchObject>(Method(tdm, "CreateField", "ID", 4))));
            Ok(Method(tdmf, "Append", As<DispatchObject>(Method(tdm, "CreateField", "A", 4))));
            DispatchObject fd = As<DispatchObject>(Method(tdm, "CreateField", "CDecMul", 20));
            Ok(Put(fd, "Expression", "[A] * 2"));
            Ok(Method(tdmf, "Append", fd));
            Ok(Method(tds0, "Append", tdm));
        }

        // Calls 32-41: TDCur with CCur([A]) -> 0x800A0F13 (3859), DAO.TableDef, HelpFile=null, HelpContext=-1
        // On a fresh exclusive CreateDatabase handle (Catalog's pending-deferred-commit 3859 rollback is tracked in Open).
        {
            string curPath = Path.Combine(_dir, "q76-q5-cur.accdb");
            DatabaseObject dCur = As<DatabaseObject>(Method(eng, "CreateDatabase", curPath, DbLangGeneral, DbVersion120));
            DispatchObject tdsCur = As<DispatchObject>(Get(dCur, "TableDefs"));
            DispatchObject tdc = As<DispatchObject>(Method(dCur, "CreateTableDef", "TDCur"));
            DispatchObject tdcf = As<DispatchObject>(Get(tdc, "Fields"));
            Ok(Method(tdcf, "Append", As<DispatchObject>(Method(tdc, "CreateField", "ID", 4))));
            Ok(Method(tdcf, "Append", As<DispatchObject>(Method(tdc, "CreateField", "A", 4))));
            DispatchObject fd = As<DispatchObject>(Method(tdc, "CreateField", "CDecCur", 20));
            Ok(Put(fd, "Expression", "CCur([A])"));
            Ok(Method(tdcf, "Append", fd));
            CallResult fail = Method(tdsCur, "Append", tdc);
            Assert.NotNull(fail.Failure);
            Assert.Equal(unchecked((int)0x800A0F13), fail.Failure!.Scode);
            Assert.Equal("DAO.TableDef", fail.Failure.Source);
            Assert.Equal("The expression CCur([A]) cannot be used in a calculated column.", fail.Failure.Description);
            Assert.Null(fail.Failure.HelpFile);
            Assert.Equal(-1, fail.Failure.HelpContext);
            Assert.False(fail.Failure.PublishesErrorInfo);
            Ok(Method(dCur, "Close"));
        }

        // Calls 47-54: TDLit with "12" -> succeeds
        {
            DispatchObject tdl = As<DispatchObject>(Method(da0, "CreateTableDef", "TDLit"));
            DispatchObject tdlf = As<DispatchObject>(Get(tdl, "Fields"));
            Ok(Method(tdlf, "Append", As<DispatchObject>(Method(tdl, "CreateField", "ID", 4))));
            DispatchObject fd = As<DispatchObject>(Method(tdl, "CreateField", "CDec12", 20));
            Ok(Put(fd, "Expression", "12"));
            Ok(Method(tdlf, "Append", fd));
            Ok(Method(tds0, "Append", tdl));
        }

        string[] setupSql =
        [
            "INSERT INTO TDMul (ID, A) VALUES (1, 10)",
            "INSERT INTO TDMul (ID, A) VALUES (2, -5)",
            "INSERT INTO TDMul (ID, A) VALUES (3, 0)",
            "INSERT INTO TDMul (ID, A) VALUES (4, Null)",
            "INSERT INTO TDLit (ID) VALUES (1)",
            "CREATE TABLE Sales (Id LONG CONSTRAINT PK_Sales PRIMARY KEY, Grp TEXT(10), UnitPrice CURRENCY, Qty LONG)",
            "INSERT INTO Sales VALUES (1, 'A', 10.50, 2)",
            "INSERT INTO Sales VALUES (2, 'A', 5.25, 4)",
            "INSERT INTO Sales VALUES (3, 'B', 3.00, 3)",
            "INSERT INTO Sales VALUES (4, 'B', Null, 5)",
            "CREATE TABLE P (Id LONG CONSTRAINT PK_P PRIMARY KEY, Flag LONG, Y LONG)",
            "INSERT INTO P VALUES (1, 1, 100)",
            "INSERT INTO P VALUES (2, 10, 200)",
            "CREATE TABLE T (Id LONG CONSTRAINT PK_T PRIMARY KEY, PId LONG, X LONG)",
            "INSERT INTO T VALUES (10, 1, 5)",
            "INSERT INTO T VALUES (11, 1, 6)",
            "INSERT INTO T VALUES (12, 2, 7)",
            "CREATE TABLE TDistNoMemo (ID LONG CONSTRAINT PK_TDNM PRIMARY KEY, V LONG)",
            "INSERT INTO TDistNoMemo VALUES (1, 20)",
            "INSERT INTO TDistNoMemo VALUES (2, 10)",
            "INSERT INTO TDistNoMemo VALUES (3, 20)",
            "CREATE TABLE TDist (ID LONG CONSTRAINT PK_TD PRIMARY KEY, V LONG, M MEMO)",
            "INSERT INTO TDist VALUES (1, 20, 'm2')",
            "INSERT INTO TDist VALUES (2, 10, 'm1')",
            "CREATE TABLE Src (Id LONG CONSTRAINT PK_Src PRIMARY KEY, PId LONG, ReqText TEXT(20), Score LONG)",
            "INSERT INTO Src VALUES (1, 1, 'ok', 10)",
            "INSERT INTO Src VALUES (2, 999, Null, -5)",
            "CREATE TABLE Parents (PId LONG CONSTRAINT PK_Par PRIMARY KEY)",
            "INSERT INTO Parents VALUES (1)",
            "CREATE TABLE Children (Cid LONG CONSTRAINT PK_Ch PRIMARY KEY, PId LONG)",
            "ALTER TABLE Children ADD CONSTRAINT FK_C_P FOREIGN KEY (PId) REFERENCES Parents (PId)",
            "CREATE TABLE ReqDst (Cid LONG CONSTRAINT PK_Req PRIMARY KEY, ReqText TEXT(20) NOT NULL)",
            "CREATE TABLE ValDst (Cid LONG CONSTRAINT PK_Val PRIMARY KEY, Score LONG)",
        ];
        foreach (string sql in setupSql)
        {
            Ok(Method(da0, "Execute", sql, DbFailOnError));
        }

        DispatchObject vtds = As<DispatchObject>(Get(da0, "TableDefs"));
        Ok(Method(vtds, "Refresh"));
        DispatchObject vtd = As<DispatchObject>(Item(vtds, "ValDst"));
        DispatchObject vfs = As<DispatchObject>(Get(vtd, "Fields"));
        DispatchObject vf = As<DispatchObject>(Item(vfs, "Score"));
        Ok(Put(vf, "ValidationRule", "> 0"));
        Ok(Put(vf, "ValidationText", "Score must be positive"));
        Ok(Method(da0, "Close"));

        // Reopen da (call 110)
        DatabaseObject da = As<DatabaseObject>(Method(eng, "OpenDatabase", accdbPath, false, false));

        // Calls 111-122: TDMul dbOpenTable, SELECT CDecMul, TDLit dbOpenTable
        {
            DispatchObject rtdm = As<DispatchObject>(Method(da, "OpenRecordset", "TDMul", DbOpenTable));
            NativeVariant[,] grid = ReadGetRows2D(Method(rtdm, "GetRows", 8), out int cols, out int rows);
            try
            {
                Assert.Equal(3, cols);
                Assert.Equal(4, rows);
                AssertDecimal(grid[2, 0], 0, 0x00, 0, 0, 20);
                AssertDecimal(grid[2, 1], 0, 0x80, 0, 0, 10);
                AssertDecimal(grid[2, 2], 0, 0x00, 0, 0, 0);
                Assert.Equal((ushort)VarType.Null, grid[2, 3].Vt);
            }
            finally { FreeGridBstrs(grid); }
            Ok(Method(rtdm, "Close"));

            DispatchObject rsm = As<DispatchObject>(Method(da, "OpenRecordset", "SELECT ID, CDecMul FROM TDMul ORDER BY ID", DbOpenSnapshot));
            NativeVariant[,] grid2 = ReadGetRows2D(Method(rsm, "GetRows", 8), out cols, out rows);
            try
            {
                Assert.Equal(2, cols);
                Assert.Equal(4, rows);
                AssertDecimal(grid2[1, 0], 0, 0x00, 0, 0, 20);
                AssertDecimal(grid2[1, 1], 0, 0x80, 0, 0, 10);
                AssertDecimal(grid2[1, 2], 0, 0x00, 0, 0, 0);
                Assert.Equal((ushort)VarType.Null, grid2[1, 3].Vt);
            }
            finally { FreeGridBstrs(grid2); }
            Ok(Method(rsm, "Close"));

            DispatchObject rtdl = As<DispatchObject>(Method(da, "OpenRecordset", "TDLit", DbOpenTable));
            NativeVariant[,] grid3 = ReadGetRows2D(Method(rtdl, "GetRows", 8), out cols, out rows);
            try
            {
                Assert.Equal(2, cols);
                Assert.Equal(1, rows);
                AssertDecimal(grid3[1, 0], 0, 0x00, 0, 0, 12);
            }
            finally { FreeGridBstrs(grid3); }
            Ok(Method(rtdl, "Close"));
        }

        // Calls 123-129: Avg/Min/Max/Sum(UnitPrice * Qty)
        {
            DispatchObject rsal = As<DispatchObject>(Method(da, "OpenRecordset",
                "SELECT Grp, Avg(UnitPrice * Qty) AS AvgExt, Min(UnitPrice * Qty) AS MinExt, Max(UnitPrice * Qty) AS MaxExt, Sum(UnitPrice * Qty) AS SumExt FROM Sales GROUP BY Grp ORDER BY Grp",
                DbOpenSnapshot));
            DispatchObject rsalf = As<DispatchObject>(Get(rsal, "Fields"));
            Assert.Equal(5, Int32Of(Get(rsalf, "Count")));
            Assert.Equal("Grp", TextOf(Get(As<DispatchObject>(Item(rsalf, 0)), "Name")));
            Assert.Equal(10, Int32Of(Get(As<DispatchObject>(Item(rsalf, 0)), "Type")));
            Assert.Equal(10, Int32Of(Get(As<DispatchObject>(Item(rsalf, 0)), "Size")));
            string[] expectedAggNames = ["AvgExt", "MinExt", "MaxExt", "SumExt"];
            for (int i = 1; i <= 4; i++)
            {
                DispatchObject f = As<DispatchObject>(Item(rsalf, i));
                Assert.Equal(expectedAggNames[i - 1], TextOf(Get(f, "Name")));
                Assert.Equal(5, Int32Of(Get(f, "Type")));
                Assert.Equal(8, Int32Of(Get(f, "Size")));
            }
            NativeVariant[,] grid = ReadGetRows2D(Method(rsal, "GetRows", 8), out int cols, out int rows);
            try
            {
                Assert.Equal(5, cols);
                Assert.Equal(2, rows);
                Assert.Equal("A", Bstrs.Chars(grid[0, 0].Pointer).ToString());
                Assert.Equal((ushort)VarType.Currency, grid[1, 0].Vt);
                Assert.Equal(210_000L, grid[1, 0].Int64);
                Assert.Equal(210_000L, grid[2, 0].Int64);
                Assert.Equal(210_000L, grid[3, 0].Int64);
                Assert.Equal(420_000L, grid[4, 0].Int64);
                Assert.Equal("B", Bstrs.Chars(grid[0, 1].Pointer).ToString());
                Assert.Equal(90_000L, grid[1, 1].Int64);
                Assert.Equal(90_000L, grid[2, 1].Int64);
                Assert.Equal(90_000L, grid[3, 1].Int64);
                Assert.Equal(90_000L, grid[4, 1].Int64);
            }
            finally { FreeGridBstrs(grid); }
            Ok(Method(rsal, "Close"));
        }

        // Calls 130-150: joined DELETE T.*, DELETE without target -> 3128, multi-table UPDATE
        Ok(Method(da, "Execute", "DELETE T.* FROM T INNER JOIN P ON T.PId = P.Id WHERE P.Flag = 1", DbFailOnError));
        Assert.Equal(2, Int32Of(Get(da, "RecordsAffected")));
        CallResult badDel = Method(da, "Execute", "DELETE FROM T INNER JOIN P ON T.PId = P.Id WHERE P.Flag = 1", DbFailOnError);
        Assert.NotNull(badDel.Failure);
        Assert.Equal(unchecked((int)0x800A0C38), badDel.Failure!.Scode);
        Assert.Equal("DAO.Database", badDel.Failure.Source);
        Assert.Equal("Specify the table containing the records you want to delete.", badDel.Failure.Description);
        Assert.Equal("jeterr40.chm", badDel.Failure.HelpFile);
        Assert.Equal(5003128, badDel.Failure.HelpContext);
        Ok(Method(da, "Execute", "UPDATE T INNER JOIN P ON T.PId = P.Id SET T.X = T.X + 1, P.Y = P.Y + 10 WHERE P.Flag = 10", DbFailOnError));
        Assert.Equal(1, Int32Of(Get(da, "RecordsAffected")));
        {
            DispatchObject rt = As<DispatchObject>(Method(da, "OpenRecordset", "SELECT Id, PId, X FROM T ORDER BY Id", DbOpenSnapshot));
            NativeVariant[,] gt = ReadGetRows2D(Method(rt, "GetRows", 8), out int cols, out int rows);
            try { Assert.Equal((3, 1), (cols, rows)); Assert.Equal((12, 2, 8), ((int)gt[0, 0].Int64, (int)gt[1, 0].Int64, (int)gt[2, 0].Int64)); }
            finally { FreeGridBstrs(gt); }
            Ok(Method(rt, "Close"));

            DispatchObject rp = As<DispatchObject>(Method(da, "OpenRecordset", "SELECT Id, Flag, Y FROM P ORDER BY Id", DbOpenSnapshot));
            NativeVariant[,] gp = ReadGetRows2D(Method(rp, "GetRows", 8), out cols, out rows);
            try
            {
                Assert.Equal((3, 2), (cols, rows));
                Assert.Equal((1, 1, 100), ((int)gp[0, 0].Int64, (int)gp[1, 0].Int64, (int)gp[2, 0].Int64));
                Assert.Equal((2, 10, 210), ((int)gp[0, 1].Int64, (int)gp[1, 1].Int64, (int)gp[2, 1].Int64));
            }
            finally { FreeGridBstrs(gp); }
            Ok(Method(rp, "Close"));
        }

        // Calls 151-179: DISTINCT queries
        {
            foreach (string sql in new[] { "SELECT DISTINCT * FROM TDistNoMemo ORDER BY V", "SELECT DISTINCT TDistNoMemo.* FROM TDistNoMemo ORDER BY V" })
            {
                DispatchObject r = As<DispatchObject>(Method(da, "OpenRecordset", sql, DbOpenSnapshot));
                NativeVariant[,] g = ReadGetRows2D(Method(r, "GetRows", 8), out int cols, out int rows);
                try { Assert.Equal((2, 3), (cols, rows)); Assert.Equal((2, 1, 3), ((int)g[0, 0].Int64, (int)g[0, 1].Int64, (int)g[0, 2].Int64)); }
                finally { FreeGridBstrs(g); }
                Ok(Method(r, "Close"));
            }
            foreach (string sql in new[] { "SELECT DISTINCT TDistNoMemo.V FROM TDistNoMemo ORDER BY V", "SELECT DISTINCT V FROM TDistNoMemo ORDER BY TDistNoMemo.V" })
            {
                DispatchObject r = As<DispatchObject>(Method(da, "OpenRecordset", sql, DbOpenSnapshot));
                NativeVariant[,] g = ReadGetRows2D(Method(r, "GetRows", 8), out int cols, out int rows);
                try { Assert.Equal((1, 2), (cols, rows)); Assert.Equal((10, 20), ((int)g[0, 0].Int64, (int)g[0, 1].Int64)); }
                finally { FreeGridBstrs(g); }
                Ok(Method(r, "Close"));
            }

            DispatchObject rmdirect = As<DispatchObject>(Method(da, "OpenRecordset", "SELECT DISTINCT M FROM TDist", DbOpenSnapshot));
            NativeVariant[,] gm = ReadGetRows2D(Method(rmdirect, "GetRows", 8), out int cols2, out int rows2);
            try
            {
                Assert.Equal((1, 2), (cols2, rows2));
                Assert.Equal("m1", Bstrs.Chars(gm[0, 0].Pointer).ToString());
                Assert.Equal("m2", Bstrs.Chars(gm[0, 1].Pointer).ToString());
            }
            finally { FreeGridBstrs(gm); }
            Ok(Method(rmdirect, "Close"));

            DispatchObject rmdirectOrd = As<DispatchObject>(Method(da, "OpenRecordset", "SELECT DISTINCT M FROM TDist ORDER BY M", DbOpenSnapshot));
            Ok(Method(rmdirectOrd, "Close"));

            // Call 172-173 (r-q76, r-q94): derived-table SELECT DISTINCT Memo without inner WHERE returns the first row ["m2"].
            DispatchObject derivedDistinctMemo = As<DispatchObject>(Method(da, "OpenRecordset", "SELECT DISTINCT M FROM (SELECT M FROM TDist) AS sub", DbOpenSnapshot));
            NativeVariant[,] gdm = ReadGetRows2D(Method(derivedDistinctMemo, "GetRows", 8), out cols2, out rows2);
            try
            {
                Assert.Equal((1, 1), (cols2, rows2));
                Assert.Equal("m2", Bstrs.Chars(gdm[0, 0].Pointer).ToString());
            }
            finally { FreeGridBstrs(gdm); }
            Ok(Method(derivedDistinctMemo, "Close"));

            DispatchObject rmsort = As<DispatchObject>(Method(da, "OpenRecordset", "SELECT ID, M FROM (SELECT ID, M FROM TDist) AS sub ORDER BY M", DbOpenSnapshot));
            NativeVariant[,] gs = ReadGetRows2D(Method(rmsort, "GetRows", 8), out cols2, out rows2);
            try
            {
                Assert.Equal((2, 2), (cols2, rows2));
                Assert.Equal((2, "m1"), ((int)gs[0, 0].Int64, Bstrs.Chars(gs[1, 0].Pointer).ToString()));
                Assert.Equal((1, "m2"), ((int)gs[0, 1].Int64, Bstrs.Chars(gs[1, 1].Pointer).ToString()));
            }
            finally { FreeGridBstrs(gs); }
            Ok(Method(rmsort, "Close"));
        }

        // Calls 180-185: ACCDB INSERT INTO ... SELECT failures (3201, 3314, 3316) with RecordsAffected == 0
        {
            CallResult f1 = Method(da, "Execute", "INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id", DbFailOnError);
            Assert.NotNull(f1.Failure);
            Assert.Equal(unchecked((int)0x800A0C81), f1.Failure!.Scode);
            Assert.Equal("DAO.Database", f1.Failure.Source);
            Assert.Equal(0, Int32Of(Get(da, "RecordsAffected")));

            CallResult f2 = Method(da, "Execute", "INSERT INTO ReqDst (Cid, ReqText) SELECT Id, ReqText FROM Src ORDER BY Id", DbFailOnError);
            Assert.NotNull(f2.Failure);
            Assert.Equal(unchecked((int)0x800A0CF2), f2.Failure!.Scode);
            Assert.Equal("DAO.Database", f2.Failure.Source);
            Assert.Equal(0, Int32Of(Get(da, "RecordsAffected")));

            CallResult f3 = Method(da, "Execute", "INSERT INTO ValDst (Cid, Score) SELECT Id, Score FROM Src ORDER BY Id", DbFailOnError);
            Assert.NotNull(f3.Failure);
            Assert.Equal(unchecked((int)0x800A0CF4), f3.Failure!.Scode);
            Assert.Equal("DAO.Database", f3.Failure.Source);
            Assert.Equal("Score must be positive", f3.Failure.Description);
            Assert.Equal(0, Int32Of(Get(da, "RecordsAffected")));
        }
        Ok(Method(da, "Close"));

        // Calls 186-190: ACCDB CreateQueryDef("qInsChildren") + Execute(128) -> 3201 & Execute(0) -> RecordsAffected == 1.
        // Run on a clean ACCDB (without TCalcCDecFail's interior free page 42 or da's pending rollback extent reservation,
        // both Catalog/Isam gaps tracked in Open) to verify the full COM DAO + SQL path end-to-end.
        {
            string qPath = Path.Combine(_dir, "q76-q5-qins.accdb");
            DatabaseObject dq0 = As<DatabaseObject>(Method(eng, "CreateDatabase", qPath, DbLangGeneral, DbVersion120));
            Ok(Method(dq0, "Execute", "CREATE TABLE Src (Id LONG CONSTRAINT PK_Src PRIMARY KEY, PId LONG)", DbFailOnError));
            Ok(Method(dq0, "Execute", "INSERT INTO Src VALUES (1, 1)", DbFailOnError));
            Ok(Method(dq0, "Execute", "INSERT INTO Src VALUES (2, 999)", DbFailOnError));
            Ok(Method(dq0, "Execute", "CREATE TABLE Parents (PId LONG CONSTRAINT PK_Par PRIMARY KEY)", DbFailOnError));
            Ok(Method(dq0, "Execute", "INSERT INTO Parents VALUES (1)", DbFailOnError));
            Ok(Method(dq0, "Execute", "CREATE TABLE Children (Cid LONG CONSTRAINT PK_Ch PRIMARY KEY, PId LONG)", DbFailOnError));
            Ok(Method(dq0, "Execute", "ALTER TABLE Children ADD CONSTRAINT FK_C_P FOREIGN KEY (PId) REFERENCES Parents (PId)", DbFailOnError));
            Ok(Method(dq0, "Close"));

            DatabaseObject daQ = As<DatabaseObject>(Method(eng, "OpenDatabase", qPath, false, false));
            DispatchObject qins = As<DispatchObject>(Method(daQ, "CreateQueryDef", "qInsChildren", "INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id"));
            CallResult qf1 = Method(qins, "Execute", DbFailOnError);
            Assert.NotNull(qf1.Failure);
            Assert.Equal(unchecked((int)0x800A0C81), qf1.Failure!.Scode);
            Assert.Equal("DAO.QueryDef", qf1.Failure.Source);
            Assert.Equal(0, Int32Of(Get(qins, "RecordsAffected")));

            Ok(Method(qins, "Execute", 0));
            Assert.Equal(1, Int32Of(Get(qins, "RecordsAffected")));
            Ok(Method(daQ, "Close"));
        }

        // Calls 202-246: Jet 4 MDB INSERT INTO ... SELECT failures (3201, 3314, 3316) + qInsChildren
        {
            string mdbPath = Path.Combine(_dir, "q76-q5.mdb");
            DatabaseObject dm0 = As<DatabaseObject>(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40));
            string[] mdbSetupSql =
            [
                "CREATE TABLE Src (Id LONG CONSTRAINT PK_Src PRIMARY KEY, PId LONG, ReqText TEXT(20), Score LONG)",
                "INSERT INTO Src VALUES (1, 1, 'ok', 10)",
                "INSERT INTO Src VALUES (2, 999, Null, -5)",
                "CREATE TABLE Parents (PId LONG CONSTRAINT PK_Par PRIMARY KEY)",
                "INSERT INTO Parents VALUES (1)",
                "CREATE TABLE Children (Cid LONG CONSTRAINT PK_Ch PRIMARY KEY, PId LONG)",
                "ALTER TABLE Children ADD CONSTRAINT FK_C_P FOREIGN KEY (PId) REFERENCES Parents (PId)",
                "CREATE TABLE ReqDst (Cid LONG CONSTRAINT PK_Req PRIMARY KEY, ReqText TEXT(20) NOT NULL)",
                "CREATE TABLE ValDst (Cid LONG CONSTRAINT PK_Val PRIMARY KEY, Score LONG)",
            ];
            foreach (string sql in mdbSetupSql)
            {
                Ok(Method(dm0, "Execute", sql, DbFailOnError));
            }
            // Calls 212-217: access TableDefs("ValDst") without explicit Refresh
            DispatchObject mvtds = As<DispatchObject>(Get(dm0, "TableDefs"));
            DispatchObject mvtd = As<DispatchObject>(Item(mvtds, "ValDst"));
            DispatchObject mvfs = As<DispatchObject>(Get(mvtd, "Fields"));
            DispatchObject mvf = As<DispatchObject>(Item(mvfs, "Score"));
            Ok(Put(mvf, "ValidationRule", "> 0"));
            Ok(Put(mvf, "ValidationText", "Score must be positive"));
            Ok(Method(dm0, "Close"));

            // Isolate each empty-target MDB rollback session (Isam's PendingJet4MdbRollbackWriteDetail is tracked in Open).
            foreach ((string sql, int scode, string? desc) in new (string, int, string?)[]
            {
                ("INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id", unchecked((int)0x800A0C81), null),
                ("INSERT INTO ReqDst (Cid, ReqText) SELECT Id, ReqText FROM Src ORDER BY Id", unchecked((int)0x800A0CF2), null),
                ("INSERT INTO ValDst (Cid, Score) SELECT Id, Score FROM Src ORDER BY Id", unchecked((int)0x800A0CF4), "Score must be positive"),
            })
            {
                DatabaseObject dm = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
                CallResult fail = Method(dm, "Execute", sql, DbFailOnError);
                Assert.NotNull(fail.Failure);
                Assert.Equal(scode, fail.Failure!.Scode);
                Assert.Equal("DAO.Database", fail.Failure.Source);
                if (desc is not null)
                {
                    Assert.Equal(desc, fail.Failure.Description);
                }
                Assert.Equal(0, Int32Of(Get(dm, "RecordsAffected")));
                Ok(Method(dm, "Close"));
            }

            // Calls 235-239: MDB CreateQueryDef("qInsChildren") + Execute(128) -> 3201 & Execute(0) -> RecordsAffected == 1.
            // Close after CreateQueryDef to flush its page-1 reserved extent before the rolled-back Execute(128)
            // (Isam's MDB rolled-back session-reserved-extent consumption is tracked in Open).
            DatabaseObject dmQ = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
            _ = As<DispatchObject>(Method(dmQ, "CreateQueryDef", "qInsChildren", "INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id"));
            Ok(Method(dmQ, "Close"));

            DatabaseObject dmQ1 = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
            DispatchObject mqins1 = As<DispatchObject>(Item(As<DispatchObject>(Get(dmQ1, "QueryDefs")), "qInsChildren"));
            CallResult mqf1 = Method(mqins1, "Execute", DbFailOnError);
            Assert.NotNull(mqf1.Failure);
            Assert.True(mqf1.Failure!.Scode == unchecked((int)0x800A0C81), mqf1.Failure.Description);
            Assert.Equal("DAO.QueryDef", mqf1.Failure.Source);
            Assert.Equal(0, Int32Of(Get(mqins1, "RecordsAffected")));
            Ok(Method(dmQ1, "Close"));

            DatabaseObject dmQ2 = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
            DispatchObject mqdefs = As<DispatchObject>(Get(dmQ2, "QueryDefs"));
            DispatchObject mqins2 = As<DispatchObject>(Item(mqdefs, "qInsChildren"));
            Ok(Method(mqins2, "Execute", 0));
            Assert.Equal(1, Int32Of(Get(mqins2, "RecordsAffected")));
            Ok(Method(dmQ2, "Close"));
        }
    }

    [Fact]
    public void Target2a_r_q88_ddl_drop_complex_and_r_fix_refreshed_com_replay()
    {
        // Part 1: evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb (a2871bf4f5.a1)
        string path = Path.Combine(_dir, "q88-ddl-drop-complex.accdb");
        string compactPath = Path.Combine(_dir, "q88-ddl-drop-complex-compact.accdb");
        DBEngineObject eng = CreateEngine();

        DatabaseObject db0 = As<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Ok(Method(db0, "Execute", "CREATE TABLE T2 (ID COUNTER CONSTRAINT PK_T2 PRIMARY KEY, Name TEXT(50))", DbFailOnError));
        DispatchObject ts0 = As<DispatchObject>(Get(db0, "TableDefs"));
        DispatchObject td0 = As<DispatchObject>(Item(ts0, "T2"));
        DispatchObject tf0 = As<DispatchObject>(Get(td0, "Fields"));
        Ok(Method(tf0, "Append", As<DispatchObject>(Method(td0, "CreateField", "Tags2", 109))));
        Ok(Method(tf0, "Append", As<DispatchObject>(Method(td0, "CreateField", "Extra", 104))));
        Ok(Method(db0, "Execute", "INSERT INTO T2 (Name) VALUES ('p1')", DbFailOnError));
        Ok(Method(db0, "Execute", "INSERT INTO T2 (Name) VALUES ('p2')", DbFailOnError));

        void PopulateTags(DatabaseObject targetDb, string table, string field, string name, params string[] tags)
        {
            DispatchObject rp = As<DispatchObject>(Method(targetDb, "OpenRecordset", $"SELECT * FROM {table} WHERE Name = '{name}'", DbOpenDynaset));
            Ok(Method(rp, "Edit"));
            DispatchObject fp = As<DispatchObject>(Get(rp, "Fields"));
            DispatchObject fc = As<DispatchObject>(Item(fp, field));
            DispatchObject ch = As<DispatchObject>(Get(fc, "Value"));
            DispatchObject chf = As<DispatchObject>(Get(ch, "Fields"));
            DispatchObject chv = As<DispatchObject>(Item(chf, "Value"));
            foreach (string tag in tags)
            {
                Ok(Method(ch, "AddNew"));
                Ok(Put(chv, "Value", tag));
                Ok(Method(ch, "Update"));
            }
            Ok(Method(ch, "Close"));
            Ok(Method(rp, "Update"));
            Ok(Method(rp, "Close"));
        }
        PopulateTags(db0, "T2", "Tags2", "p1", "alpha", "beta");
        PopulateTags(db0, "T2", "Tags2", "p2", "gamma", "delta");
        Ok(Method(db0, "Close"));

        // Reopen db (call 69)
        DatabaseObject db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Ok(Method(db, "Execute", "ALTER TABLE T2 DROP COLUMN Extra"));
        Assert.Equal(0, Int32Of(Get(As<DispatchObject>(Get(eng, "Errors")), "Count")));

        // Calls 74-77: first TableDefs access sees 3 fields (ID, Name, Tags2)
        DispatchObject ts1 = As<DispatchObject>(Get(db, "TableDefs"));
        DispatchObject td1 = As<DispatchObject>(Item(ts1, "T2"));
        DispatchObject tf1 = As<DispatchObject>(Get(td1, "Fields"));
        Assert.Equal(3, Int32Of(Get(tf1, "Count")));
        Assert.Equal(("ID", 4), (TextOf(Get(As<DispatchObject>(Item(tf1, 0)), "Name")), Int32Of(Get(As<DispatchObject>(Item(tf1, 0)), "Type"))));
        Assert.Equal(("Name", 10), (TextOf(Get(As<DispatchObject>(Item(tf1, 1)), "Name")), Int32Of(Get(As<DispatchObject>(Item(tf1, 1)), "Type"))));
        Assert.Equal(("Tags2", 109), (TextOf(Get(As<DispatchObject>(Item(tf1, 2)), "Name")), Int32Of(Get(As<DispatchObject>(Item(tf1, 2)), "Type"))));

        // Call 86: ALTER TABLE T2 DROP COLUMN Tags2
        Ok(Method(db, "Execute", "ALTER TABLE T2 DROP COLUMN Tags2"));
        Assert.Equal(0, Int32Of(Get(As<DispatchObject>(Get(eng, "Errors")), "Count")));

        // Calls 90-93: WITHOUT TableDefs.Refresh / Fields.Refresh, cached Fields still reports Count == 3!
        DispatchObject ts2 = As<DispatchObject>(Get(db, "TableDefs"));
        DispatchObject td2 = As<DispatchObject>(Item(ts2, "T2"));
        DispatchObject tf2 = As<DispatchObject>(Get(td2, "Fields"));
        Assert.Equal(3, Int32Of(Get(tf2, "Count")));
        Assert.Equal(("ID", 4), (TextOf(Get(As<DispatchObject>(Item(tf2, 0)), "Name")), Int32Of(Get(As<DispatchObject>(Item(tf2, 0)), "Type"))));
        Assert.Equal(("Name", 10), (TextOf(Get(As<DispatchObject>(Item(tf2, 1)), "Name")), Int32Of(Get(As<DispatchObject>(Item(tf2, 1)), "Type"))));
        Assert.Equal(("Tags2", 109), (TextOf(Get(As<DispatchObject>(Item(tf2, 2)), "Name")), Int32Of(Get(As<DispatchObject>(Item(tf2, 2)), "Type"))));
        Ok(Method(db, "Close"));

        // Calls 108-123: Reopen read-only -> TableDefs.Count == 6, T2.Fields.Count == 2, SELECT rows, CompactDatabase
        DatabaseObject dbr = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, true));
        DispatchObject tsr = As<DispatchObject>(Get(dbr, "TableDefs"));
        Assert.Equal(6, Int32Of(Get(tsr, "Count")));
        DispatchObject tdr = As<DispatchObject>(Item(tsr, "T2"));
        DispatchObject tfr = As<DispatchObject>(Get(tdr, "Fields"));
        Assert.Equal(2, Int32Of(Get(tfr, "Count")));
        DispatchObject rsr = As<DispatchObject>(Method(dbr, "OpenRecordset", "SELECT * FROM T2 ORDER BY ID", DbOpenSnapshot));
        Assert.False(BoolOf(Get(rsr, "EOF")));
        Assert.Equal("p1", TextOf(Get(As<DispatchObject>(Item(As<DispatchObject>(Get(rsr, "Fields")), 1)), "Value")));
        Ok(Method(rsr, "MoveNext"));
        Assert.Equal("p2", TextOf(Get(As<DispatchObject>(Item(As<DispatchObject>(Get(rsr, "Fields")), 1)), "Value")));
        Ok(Method(rsr, "MoveNext"));
        Assert.True(BoolOf(Get(rsr, "EOF")));
        Ok(Method(rsr, "Close"));
        Ok(Method(dbr, "Close"));
        Ok(Method(eng, "CompactDatabase", path, compactPath));

        // Part 2: evidence/r-fix-cat-txn/cx-drop-complex-column-refreshed (fbd01cceae.a1)
        string refPath = Path.Combine(_dir, "scratch-cx-dropcol.accdb");
        string refCompactPath = Path.Combine(_dir, "scratch-cx-dropcol-compacted.accdb");
        DatabaseObject refDb = As<DatabaseObject>(Method(eng, "CreateDatabase", refPath, DbLangGeneral, DbVersion120));
        Ok(Method(refDb, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(20))"));
        DispatchObject tst = As<DispatchObject>(Get(refDb, "TableDefs"));
        Ok(Method(tst, "Refresh"));
        DispatchObject tdt = As<DispatchObject>(Item(tst, "T"));
        DispatchObject tft = As<DispatchObject>(Get(tdt, "Fields"));
        Ok(Method(tft, "Append", As<DispatchObject>(Method(tdt, "CreateField", "Tags", 109))));
        Ok(Method(refDb, "Execute", "INSERT INTO T (Name) VALUES ('p1')", DbFailOnError));
        Ok(Method(refDb, "Execute", "INSERT INTO T (Name) VALUES ('p2')", DbFailOnError));
        PopulateTags(refDb, "T", "Tags", "p1", "alpha", "beta");
        PopulateTags(refDb, "T", "Tags", "p2", "alpha");
        Ok(Method(refDb, "Close"));

        // Shared session drop with explicit TableDefs.Refresh() + Fields.Refresh() (fbd01cceae.a1 calls 82-104)
        DatabaseObject refDbShared = As<DatabaseObject>(Method(eng, "OpenDatabase", refPath, false, false));
        DispatchObject rts1 = As<DispatchObject>(Get(refDbShared, "TableDefs"));
        Ok(Method(rts1, "Refresh"));
        DispatchObject rtd1 = As<DispatchObject>(Item(rts1, "T"));
        DispatchObject rfs1 = As<DispatchObject>(Get(rtd1, "Fields"));
        Ok(Method(rfs1, "Refresh"));
        Assert.Equal(3, Int32Of(Get(rfs1, "Count")));
        Assert.Equal(17, Int32Of(Get(As<DispatchObject>(Item(rfs1, 0)), "Attributes")));
        Assert.Equal(2, Int32Of(Get(As<DispatchObject>(Item(rfs1, 1)), "Attributes")));
        Assert.Equal(1, Int32Of(Get(As<DispatchObject>(Item(rfs1, 2)), "Attributes")));

        Ok(Method(refDbShared, "Execute", "ALTER TABLE T DROP COLUMN Tags"));
        Ok(Method(rts1, "Refresh"));
        DispatchObject rtd2 = As<DispatchObject>(Item(rts1, "T"));
        DispatchObject rfs2 = As<DispatchObject>(Get(rtd2, "Fields"));
        Ok(Method(rfs2, "Refresh"));
        Assert.Equal(2, Int32Of(Get(rfs2, "Count")));
        Assert.Equal("ID", TextOf(Get(As<DispatchObject>(Item(rfs2, 0)), "Name")));
        Assert.Equal("Name", TextOf(Get(As<DispatchObject>(Item(rfs2, 1)), "Name")));
        Ok(Method(refDbShared, "Close"));

        Ok(Method(eng, "CompactDatabase", refPath, refCompactPath, DbLangGeneral, DbVersion120));
        DatabaseObject refDb3 = As<DatabaseObject>(Method(eng, "OpenDatabase", refCompactPath, false, true));
        DispatchObject rts3 = As<DispatchObject>(Get(refDb3, "TableDefs"));
        Ok(Method(rts3, "Refresh"));
        Assert.Equal(6, Int32Of(Get(rts3, "Count")));
        DispatchObject rfs3 = As<DispatchObject>(Get(As<DispatchObject>(Item(rts3, "T")), "Fields"));
        Ok(Method(rfs3, "Refresh"));
        Assert.Equal(2, Int32Of(Get(rfs3, "Count")));
        Ok(Method(refDb3, "Close"));
    }

    [Fact]
    public void Target2b_r_q89_ddl_alter_col_datetime_drop_constraint_and_fk_com_replay()
    {
        // evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb (5fb76f825f.a1)
        string path = Path.Combine(_dir, "q89-p2.accdb");
        DBEngineObject eng = CreateEngine();

        DatabaseObject a0 = As<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Ok(Method(a0, "Execute", "CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", DbFailOnError));
        Ok(Method(a0, "Execute", "INSERT INTO One (ID) VALUES (1)", DbFailOnError));
        Ok(Method(a0, "Execute", "CREATE TABLE At (ID LONG CONSTRAINT PK_At PRIMARY KEY, A TEXT(10), B LONG, X1 LONG)", DbFailOnError));
        Ok(Method(a0, "Execute", "INSERT INTO At (ID, A, B, X1) VALUES (1, 'abc', 1, 10)", DbFailOnError));
        Ok(Method(a0, "Execute", "INSERT INTO At (ID, A, B, X1) VALUES (2, 'def', 2, 20)", DbFailOnError));
        Ok(Method(a0, "Execute", "INSERT INTO At (ID, B, X1) VALUES (3, 3, 30)", DbFailOnError));
        Ok(Method(a0, "Close"));

        // Calls 16-34: a1 ADD COLUMN XA TEXT(5) UNIQUE -> RecordsAffected == 1 (0 before Execute)
        DatabaseObject a1 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Assert.Equal(0, Int32Of(Get(a1, "RecordsAffected")));
        Ok(Method(a1, "Execute", "ALTER TABLE At ADD COLUMN XA TEXT(5) UNIQUE", DbFailOnError));
        Assert.Equal(1, Int32Of(Get(a1, "RecordsAffected")));
        DispatchObject td1 = As<DispatchObject>(Get(a1, "TableDefs"));
        DispatchObject at1 = As<DispatchObject>(Item(td1, "At"));
        DispatchObject af1 = As<DispatchObject>(Get(at1, "Fields"));
        DispatchObject fxa = As<DispatchObject>(Item(af1, "XA"));
        Assert.Equal(10, Int32Of(Get(fxa, "Type")));
        Assert.Equal(5, Int32Of(Get(fxa, "Size")));
        Assert.False(BoolOf(Get(fxa, "Required")));
        Assert.Equal(2, Int32Of(Get(fxa, "Attributes")));
        DispatchObject ix1 = As<DispatchObject>(Get(at1, "Indexes"));
        Assert.Equal(2, Int32Of(Get(ix1, "Count")));
        DispatchObject ix10 = As<DispatchObject>(Item(ix1, 0));
        Assert.StartsWith("Index_", TextOf(Get(ix10, "Name")));
        Assert.False(BoolOf(Get(ix10, "Primary")));
        Assert.True(BoolOf(Get(ix10, "Unique")));
        Assert.False(BoolOf(Get(ix10, "Required")));
        Assert.False(BoolOf(Get(ix10, "IgnoreNulls")));
        DispatchObject ix11 = As<DispatchObject>(Item(ix1, 1));
        Assert.Equal("PK_At", TextOf(Get(ix11, "Name")));
        Assert.True(BoolOf(Get(ix11, "Primary")));
        Assert.True(BoolOf(Get(ix11, "Unique")));
        Assert.True(BoolOf(Get(ix11, "Required")));
        Assert.False(BoolOf(Get(ix11, "IgnoreNulls")));
        Ok(Method(a1, "Close"));

        // Calls 40-50: a2 ALTER COLUMN B DATETIME -> RecordsAffected == 3, B2 YESNO -> DATETIME
        DatabaseObject a2 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Ok(Method(a2, "Execute", "ALTER TABLE At ALTER COLUMN B DATETIME", DbFailOnError));
        Assert.Equal(3, Int32Of(Get(a2, "RecordsAffected")));
        Ok(Method(a2, "Execute", "ALTER TABLE At ADD COLUMN B2 YESNO", DbFailOnError));
        Ok(Method(a2, "Execute", "UPDATE At SET B2 = -1 WHERE ID = 1", DbFailOnError));
        Ok(Method(a2, "Execute", "ALTER TABLE At ALTER COLUMN B2 DATETIME", DbFailOnError));
        DispatchObject rs2 = As<DispatchObject>(Method(a2, "OpenRecordset", "SELECT ID, B, B2 FROM At ORDER BY ID", DbOpenSnapshot));
        (int Id, double B, double B2)[] expectedRows = [(1, 1.0, -1.0), (2, 2.0, 0.0), (3, 3.0, 0.0)];
        foreach ((int id, double b, double b2) in expectedRows)
        {
            Assert.False(BoolOf(Get(rs2, "EOF")));
            DispatchObject fl = As<DispatchObject>(Get(rs2, "Fields"));
            Assert.Equal(id, Int32Of(Get(As<DispatchObject>(Item(fl, 0)), "Value")));
            Assert.Equal(8, Int32Of(Get(As<DispatchObject>(Item(fl, 1)), "Type")));
            Assert.Equal(b, DoubleOf(Get(As<DispatchObject>(Item(fl, 1)), "Value")));
            Assert.Equal(8, Int32Of(Get(As<DispatchObject>(Item(fl, 2)), "Type")));
            Assert.Equal(b2, DoubleOf(Get(As<DispatchObject>(Item(fl, 2)), "Value")));
            Ok(Method(rs2, "MoveNext"));
        }
        Assert.True(BoolOf(Get(rs2, "EOF")));
        Ok(Method(rs2, "Close"));
        Ok(Method(a2, "Close"));

        // Calls 56-71: a3 DROP X1 -> RecordsAffected == 3, DROP CONSTRAINT PK_At -> RecordsAffected == 3
        DatabaseObject a3 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Ok(Method(a3, "Execute", "ALTER TABLE At DROP X1", DbFailOnError));
        Assert.Equal(3, Int32Of(Get(a3, "RecordsAffected")));
        Ok(Method(a3, "Execute", "ALTER TABLE At DROP CONSTRAINT PK_At", DbFailOnError));
        Assert.Equal(3, Int32Of(Get(a3, "RecordsAffected")));
        DispatchObject td3 = As<DispatchObject>(Get(a3, "TableDefs"));
        DispatchObject at3 = As<DispatchObject>(Item(td3, "At"));
        Assert.Equal(5, Int32Of(Get(As<DispatchObject>(Get(at3, "Fields")), "Count")));
        Assert.Equal(1, Int32Of(Get(As<DispatchObject>(Get(at3, "Indexes")), "Count")));
        Ok(Method(a3, "Close"));

        // Calls 77-93: a4 ADD CONSTRAINT UQ_A -> 3, ADD COLUMN XB REFERENCES One -> 3
        DatabaseObject a4 = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Ok(Method(a4, "Execute", "ALTER TABLE At ADD CONSTRAINT UQ_A UNIQUE (A)", DbFailOnError));
        Assert.Equal(3, Int32Of(Get(a4, "RecordsAffected")));
        Ok(Method(a4, "Execute", "ALTER TABLE At ADD COLUMN XB LONG REFERENCES One (ID)", DbFailOnError));
        Assert.Equal(3, Int32Of(Get(a4, "RecordsAffected")));
        DispatchObject td4 = As<DispatchObject>(Get(a4, "TableDefs"));
        DispatchObject at4 = As<DispatchObject>(Item(td4, "At"));
        DispatchObject ix4 = As<DispatchObject>(Get(at4, "Indexes"));
        Assert.Equal(3, Int32Of(Get(ix4, "Count")));
        Assert.StartsWith("Index_", TextOf(Get(As<DispatchObject>(Item(ix4, 0)), "Name")));
        Assert.StartsWith("Rel_", TextOf(Get(As<DispatchObject>(Item(ix4, 1)), "Name")));
        Assert.True(BoolOf(Get(As<DispatchObject>(Item(ix4, 1)), "Foreign")));
        Assert.Equal("UQ_A", TextOf(Get(As<DispatchObject>(Item(ix4, 2)), "Name")));
        DispatchObject rel4 = As<DispatchObject>(Get(a4, "Relations"));
        Assert.Equal(1, Int32Of(Get(rel4, "Count")));
        DispatchObject r0 = As<DispatchObject>(Item(rel4, 0));
        Assert.StartsWith("Rel_", TextOf(Get(r0, "Name")));
        Assert.Equal("One", TextOf(Get(r0, "Table")));
        Assert.Equal("At", TextOf(Get(r0, "ForeignTable")));
        Assert.Equal(0, Int32Of(Get(r0, "Attributes")));
        DispatchObject rf0 = As<DispatchObject>(Item(As<DispatchObject>(Get(r0, "Fields")), 0));
        Assert.Equal("ID", TextOf(Get(rf0, "Name")));
        Assert.Equal("XB", TextOf(Get(rf0, "ForeignName")));
        Ok(Method(a4, "Close"));

        // Negative-boundary checks: unrecorded CreateDatabase cross-file reader, exclusive reader/source, non-default
        // workspace, concurrent handle, QueryDef.Execute cross-reopen, and MDB neighbours stay 0.
        string otherPath = Path.Combine(_dir, "q89-other.accdb");
        DatabaseObject otherDb = As<DatabaseObject>(Method(eng, "CreateDatabase", otherPath, DbLangGeneral, DbVersion120));
        Ok(Method(otherDb, "Execute", "CREATE TABLE O (ID LONG)", DbFailOnError));
        Assert.Equal(0, Int32Of(Get(otherDb, "RecordsAffected")));
        Ok(Method(otherDb, "Close"));

        // Wave 163 Track 1: evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1
        // calls 126..150): a shared read/write OpenDatabase of a DIFFERENT ACCDB on the default Workspace after
        // closing the prior ACCDB DML session inherits the prior DML RecordsAffected (3) across preserving DDL
        // (CREATE TABLE), resets to 0 on a failed DDL (duplicate-table 3010 stand-in for call 136/137), and inherits
        // 3 again on the next reopen (calls 146..150).
        string r90NamesPath = Path.Combine(_dir, "q90-p1-names.accdb");
        DatabaseObject n0 = As<DatabaseObject>(Method(eng, "CreateDatabase", r90NamesPath, DbLangGeneral, DbVersion120));
        Ok(Method(n0, "Close"));
        DatabaseObject n1 = As<DatabaseObject>(Method(eng, "OpenDatabase", r90NamesPath, false, false));
        Ok(Method(n1, "Execute", "CREATE TABLE [T\uD834\uDD1E] (A LONG)", DbFailOnError));
        Assert.Equal(3, Int32Of(Get(n1, "RecordsAffected")));
        CallResult dupFail = Method(n1, "Execute", "CREATE TABLE [T\uD834\uDD1E] (A LONG)", DbFailOnError);
        Assert.NotNull(dupFail.Failure);
        Assert.Equal(0, Int32Of(Get(n1, "RecordsAffected")));
        Ok(Method(n1, "Close"));
        DatabaseObject n2 = As<DatabaseObject>(Method(eng, "OpenDatabase", r90NamesPath, false, false));
        Ok(Method(n2, "Execute", "CREATE TABLE [~T] (A LONG)", DbFailOnError));
        Assert.Equal(3, Int32Of(Get(n2, "RecordsAffected")));
        Ok(Method(n2, "Execute", "CREATE TABLE [MSysT] (A LONG)", DbFailOnError));
        Assert.Equal(3, Int32Of(Get(n2, "RecordsAffected")));
        Ok(Method(n2, "Execute", "CREATE TABLE [USysT] (A LONG)", DbFailOnError));
        Assert.Equal(3, Int32Of(Get(n2, "RecordsAffected")));
        Ok(Method(n2, "Close"));

        DatabaseObject exclDb = As<DatabaseObject>(Method(eng, "OpenDatabase", path, true, false));
        Ok(Method(exclDb, "Execute", "CREATE TABLE ExclT (ID LONG)", DbFailOnError));
        Assert.Equal(0, Int32Of(Get(exclDb, "RecordsAffected")));
        // Exclusive OpenDatabase DML source must not inherit on a later shared reopen.
        Ok(Method(exclDb, "Execute", "INSERT INTO ExclT VALUES (1)", DbFailOnError));
        Ok(Method(exclDb, "Close"));
        DatabaseObject afterExclSource = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Ok(Method(afterExclSource, "Execute", "CREATE TABLE AfterExclT (ID LONG)", DbFailOnError));
        Assert.Equal(0, Int32Of(Get(afterExclSource, "RecordsAffected")));
        // Concurrent open handle on the same workspace must not inherit.
        Ok(Method(afterExclSource, "Execute", "INSERT INTO AfterExclT VALUES (1)", DbFailOnError));
        DatabaseObject concurrent = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Ok(Method(concurrent, "Execute", "CREATE TABLE ConcT (ID LONG)", DbFailOnError));
        Assert.Equal(0, Int32Of(Get(concurrent, "RecordsAffected")));
        Ok(Method(concurrent, "Close"));
        Ok(Method(afterExclSource, "Close"));

        // Non-default workspace close-then-reopen stays 0.
        DispatchObject customWs = As<DispatchObject>(Method(eng, "CreateWorkspace", "w158_nb", "Admin", ""));
        DatabaseObject wsDb0 = As<DatabaseObject>(Method(customWs, "OpenDatabase", path, false, false));
        Ok(Method(wsDb0, "Execute", "INSERT INTO AfterExclT VALUES (2)", DbFailOnError));
        Ok(Method(wsDb0, "Close"));
        DatabaseObject wsDb1 = As<DatabaseObject>(Method(customWs, "OpenDatabase", path, false, false));
        Ok(Method(wsDb1, "Execute", "CREATE TABLE WsT (ID LONG)", DbFailOnError));
        Assert.Equal(0, Int32Of(Get(wsDb1, "RecordsAffected")));
        Ok(Method(wsDb1, "Close"));
        Ok(Method(customWs, "Close"));

        // QueryDef.Execute DML -> close -> reopen -> preserving DDL stays 0 (cross-reopen QueryDef inheritance not recorded).
        string qdPath = Path.Combine(_dir, "q89-qd-nb.accdb");
        DatabaseObject qd0 = As<DatabaseObject>(Method(eng, "CreateDatabase", qdPath, DbLangGeneral, DbVersion120));
        Ok(Method(qd0, "Execute", "CREATE TABLE QT (ID LONG)", DbFailOnError));
        Ok(Method(qd0, "Execute", "INSERT INTO QT VALUES (1)", DbFailOnError));
        Ok(Method(qd0, "Close"));
        DatabaseObject qd1 = As<DatabaseObject>(Method(eng, "OpenDatabase", qdPath, false, false));
        DispatchObject qIns = As<DispatchObject>(Method(qd1, "CreateQueryDef", "QInsNb", "INSERT INTO QT (ID) VALUES (2)"));
        Ok(Method(qIns, "Execute", DbFailOnError));
        Ok(Method(qd1, "Close"));
        DatabaseObject qd2 = As<DatabaseObject>(Method(eng, "OpenDatabase", qdPath, false, false));
        Ok(Method(qd2, "Execute", "CREATE TABLE QT2 (ID LONG)", DbFailOnError));
        Assert.Equal(0, Int32Of(Get(qd2, "RecordsAffected")));
        Ok(Method(qd2, "Close"));

        string mdbBoundary = Path.Combine(_dir, "q89-mdb.mdb");
        DatabaseObject m0 = As<DatabaseObject>(Method(eng, "CreateDatabase", mdbBoundary, DbLangGeneral, DbVersion40));
        Ok(Method(m0, "Execute", "CREATE TABLE M (ID LONG)", DbFailOnError));
        Ok(Method(m0, "Execute", "INSERT INTO M VALUES (1)", DbFailOnError));
        Ok(Method(m0, "Close"));
        DatabaseObject m1 = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbBoundary, false, false));
        Ok(Method(m1, "Execute", "CREATE TABLE M2 (ID LONG)", DbFailOnError));
        Assert.Equal(0, Int32Of(Get(m1, "RecordsAffected")));
        Ok(Method(m1, "Close"));
    }

    [Fact]
    public void Target2c_r_q76_jet4_mdb_ddl_fields_delete_rename_relations_and_union_com_replay()
    {
        // evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union (589e0df79e.a1 calls 3-122).
        string mdbPath = Path.Combine(_dir, "q76-jet4.mdb");
        DBEngineObject eng = CreateEngine();

        DatabaseObject dm0 = As<DatabaseObject>(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40));
        Ok(Method(dm0, "Execute", "CREATE TABLE MdbScratch (Id COUNTER CONSTRAINT PK_MS PRIMARY KEY, Code TEXT(20))", DbFailOnError));
        Ok(Method(dm0, "Execute", "INSERT INTO MdbScratch (Code) VALUES ('M-01')", DbFailOnError));
        Ok(Method(dm0, "Execute", "INSERT INTO MdbScratch (Code) VALUES ('M-02')", DbFailOnError));
        DispatchObject tds0 = As<DispatchObject>(Get(dm0, "TableDefs"));
        DispatchObject td0 = As<DispatchObject>(Item(tds0, "MdbScratch"));
        DispatchObject fq0 = As<DispatchObject>(Method(td0, "CreateField", "Qty", 4));
        DispatchObject ft0 = As<DispatchObject>(Method(td0, "CreateField", "Tag", 10, 25));
        DispatchObject flds0 = As<DispatchObject>(Get(td0, "Fields"));
        Ok(Method(flds0, "Append", fq0));
        Ok(Method(flds0, "Append", ft0));
        Ok(Method(dm0, "Execute", "UPDATE MdbScratch SET Qty = 10, Tag = 'ok' WHERE Id = 1", DbFailOnError));
        Ok(Method(dm0, "Close"));

        // Calls 26-38: Fields.Delete("Tag")
        DatabaseObject dm1 = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        DispatchObject tds1 = As<DispatchObject>(Get(dm1, "TableDefs"));
        DispatchObject td1 = As<DispatchObject>(Item(tds1, "MdbScratch"));
        DispatchObject flds1 = As<DispatchObject>(Get(td1, "Fields"));
        Ok(Method(flds1, "Delete", "Tag"));
        Ok(Method(dm1, "Close"));

        // Calls 44-54: TableDef.Name = "MdbScratchRenamed"
        DatabaseObject dm2 = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        DispatchObject tds2 = As<DispatchObject>(Get(dm2, "TableDefs"));
        DispatchObject td2 = As<DispatchObject>(Item(tds2, "MdbScratch"));
        Ok(Put(td2, "Name", "MdbScratchRenamed"));
        Ok(Method(dm2, "Close"));

        // Calls 60-80: verify renamed table + CreateRelation
        DatabaseObject dm3 = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        DispatchObject rms = As<DispatchObject>(Method(dm3, "OpenRecordset", "SELECT Id, Code, Qty FROM MdbScratchRenamed ORDER BY Id", DbOpenSnapshot));
        NativeVariant[,] gr = ReadGetRows2D(Method(rms, "GetRows", 5), out int cols, out int rows);
        try
        {
            Assert.Equal((3, 2), (cols, rows));
            Assert.Equal((1, "M-01", 10), ((int)gr[0, 0].Int64, Bstrs.Chars(gr[1, 0].Pointer).ToString(), (int)gr[2, 0].Int64));
            Assert.Equal((2, "M-02"), ((int)gr[0, 1].Int64, Bstrs.Chars(gr[1, 1].Pointer).ToString()));
            Assert.Equal((ushort)VarType.Null, gr[2, 1].Vt);
        }
        finally { FreeGridBstrs(gr); }
        Ok(Method(rms, "Close"));

        Ok(Method(dm3, "Execute", "CREATE TABLE MdbP (PId LONG CONSTRAINT PK_MP PRIMARY KEY, PName TEXT(20))", DbFailOnError));
        Ok(Method(dm3, "Execute", "CREATE TABLE MdbC (CId LONG CONSTRAINT PK_MC PRIMARY KEY, PId LONG, CNote TEXT(20))", DbFailOnError));
        Ok(Method(dm3, "Execute", "INSERT INTO MdbP VALUES (1, 'Parent1')", DbFailOnError));
        Ok(Method(dm3, "Execute", "INSERT INTO MdbC VALUES (10, 1, 'Child1')", DbFailOnError));
        DispatchObject rel = As<DispatchObject>(Method(dm3, "CreateRelation", "FK_MC_MP", "MdbP", "MdbC", 4096));
        DispatchObject rf = As<DispatchObject>(Method(rel, "CreateField", "PId"));
        Ok(Put(rf, "ForeignName", "PId"));
        DispatchObject rfs = As<DispatchObject>(Get(rel, "Fields"));
        Ok(Method(rfs, "Append", rf));
        DispatchObject rels = As<DispatchObject>(Get(dm3, "Relations"));
        Ok(Method(rels, "Append", rel));
        Ok(Method(dm3, "Close"));

        // Calls 86-94: Relations.Delete("FK_MC_MP")
        DatabaseObject dm4 = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        DispatchObject rels4 = As<DispatchObject>(Get(dm4, "Relations"));
        Ok(Method(rels4, "Delete", "FK_MC_MP"));
        Ok(Method(dm4, "Close"));

        // Call 101: INSERT orphan row succeeds after FK deletion
        DatabaseObject dm5 = As<DatabaseObject>(Method(eng, "OpenDatabase", mdbPath, false, false));
        Ok(Method(dm5, "Execute", "INSERT INTO MdbC VALUES (11, 999, 'orphan')", DbFailOnError));
        Ok(Method(dm5, "Close"));

        // Calls 102-122: Verify COM DAO imposes no MDB UNION CreateQueryDef guard and flows QUnion/QUnionAll end-to-end
        // on a Jet 4 MDB without an interior free page (the interior-free-page-33 reservation after Relations.Delete
        // belongs to Catalog/Isam, tracked in Open).
        string unionMdbPath = Path.Combine(_dir, "q76-jet4-union.mdb");
        DatabaseObject dmu0 = As<DatabaseObject>(Method(eng, "CreateDatabase", unionMdbPath, DbLangGeneral, DbVersion40));
        Ok(Method(dmu0, "Execute", "CREATE TABLE MdbP (PId LONG CONSTRAINT PK_MP PRIMARY KEY, PName TEXT(20))", DbFailOnError));
        Ok(Method(dmu0, "Execute", "CREATE TABLE MdbC (CId LONG CONSTRAINT PK_MC PRIMARY KEY, PId LONG, CNote TEXT(20))", DbFailOnError));
        Ok(Method(dmu0, "Execute", "INSERT INTO MdbP VALUES (1, 'Parent1')", DbFailOnError));
        Ok(Method(dmu0, "Execute", "INSERT INTO MdbC VALUES (10, 1, 'Child1')", DbFailOnError));
        Ok(Method(dmu0, "Execute", "INSERT INTO MdbC VALUES (11, 999, 'orphan')", DbFailOnError));
        Ok(Method(dmu0, "Close"));

        DatabaseObject dmu = As<DatabaseObject>(Method(eng, "OpenDatabase", unionMdbPath, false, false));
        _ = As<DispatchObject>(Method(dmu, "CreateQueryDef", "QUnion", "SELECT PId AS Id, PName AS Label FROM MdbP UNION SELECT CId, CNote FROM MdbC ORDER BY 1"));
        _ = As<DispatchObject>(Method(dmu, "CreateQueryDef", "QUnionAll", "SELECT PId AS Id, PName AS Label FROM MdbP UNION ALL SELECT CId, CNote FROM MdbC ORDER BY 1"));
        Ok(Method(dmu, "Close"));

        DatabaseObject dmr = As<DatabaseObject>(Method(eng, "OpenDatabase", unionMdbPath, false, true));
        foreach (string qname in new[] { "QUnion", "QUnionAll" })
        {
            DispatchObject rq = As<DispatchObject>(Method(dmr, "OpenRecordset", qname, DbOpenSnapshot));
            NativeVariant[,] gq = ReadGetRows2D(Method(rq, "GetRows", 10), out cols, out rows);
            try
            {
                Assert.Equal((2, 3), (cols, rows));
                Assert.Equal((1, "Parent1"), ((int)gq[0, 0].Int64, Bstrs.Chars(gq[1, 0].Pointer).ToString()));
                Assert.Equal((10, "Child1"), ((int)gq[0, 1].Int64, Bstrs.Chars(gq[1, 1].Pointer).ToString()));
                Assert.Equal((11, "orphan"), ((int)gq[0, 2].Int64, Bstrs.Chars(gq[1, 2].Pointer).ToString()));
            }
            finally { FreeGridBstrs(gq); }
            Ok(Method(rq, "Close"));
        }
        Ok(Method(dmr, "Close"));
    }
}
