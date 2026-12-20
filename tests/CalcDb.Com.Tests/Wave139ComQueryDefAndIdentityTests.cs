using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using ParameterObject = CalcDb.Com.Dao.ParameterObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 139 Track 2 COM DAO &amp; ADO parity tests replaying all four ready-gate records:
/// <list type="bullet">
/// <item><c>evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb</c> (<c>8117ccb851.a1</c>)</item>
/// <item><c>evidence/r-q83-ready-gate/sql-joined-delete-inner-join-accdb</c> (<c>e290aeb894.a1</c>)</item>
/// <item><c>evidence/r-q83-ready-gate/sql-union-dup-name-null-text-and-yesno-null-accdb</c> (<c>7fd8c95899.a1</c>)</item>
/// <item><c>evidence/r-q83-ready-gate/select-identity-dao-and-ado-accdb</c> (<c>30b822f478.a1</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave139ComQueryDefAndIdentityTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w139-com-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1392, Standalone: true, 0, 0, 0, 0, 0));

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

    private DBEngineObject CreateEngine(ulong bindingIdentity = 0xDA0_1392)
    {
        nint engine;
        var binding = bindingIdentity == 0xDA0_1392
            ? _engine.Binding
            : new HostBinding(bindingIdentity, Standalone: true, 0, 0, 0, 0, 0);
        Assert.Equal(0, DBEngineObject.Create(binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
    }

    private ConnectionObject CreateConnection()
    {
        nint conn;
        Assert.Equal(0, ConnectionObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &conn));
        _held.Add(conn);
        ConnectionObject obj = ComObject.Recover<ConnectionObject>(conn);
        _ptrs[obj] = conn;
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
            case OleDate d:
                v->Vt = (ushort)VarType.Date;
                v->Double = d.Days;
                break;
            case MissingArg:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND);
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

    private readonly record struct OleDate(double Days);
    private readonly record struct MissingArg;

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

    private static NativeVariant ReadCell(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant cell = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        return cell;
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
        NativeVariant cell = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        int v = cell.Type switch
        {
            VarType.UI1 => (byte)cell.Int64,
            VarType.I2 => (short)cell.Int64,
            VarType.I4 => (int)cell.Int64,
            _ => (int)cell.Int64,
        };
        r.ReleaseUntaken();
        return v;
    }

    private static byte ByteOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant cell = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.UI1, cell.Type);
        byte v = (byte)cell.Int64;
        r.ReleaseUntaken();
        return v;
    }

    private static bool BoolOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        bool v = (r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64) != 0;
        r.ReleaseUntaken();
        return v;
    }

    private static decimal CurrencyOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant cell = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Currency, cell.Type);
        decimal v = cell.Int64 / 10000m;
        r.ReleaseUntaken();
        return v;
    }

    private static bool IsNullCell(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        NativeVariant cell = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        bool isNull = cell.Type == VarType.Null;
        r.ReleaseUntaken();
        return isNull;
    }

    private static void AssertNotModelled(CallResult r, string expectedToken)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(FailureKind.NotModelled, r.Failure!.Kind);
        Assert.Contains(expectedToken, r.Failure.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void R82_dao_querydef_bracketed_params_form_paths_and_pivot_in_replay()
    {
        // Replays every call of evidence/r-q82-ready-gate/querydef-bracketed-params-form-path-and-pivot-in-accdb (8117ccb851.a1).
        DBEngineObject eng = CreateEngine();
        string path = Path.Combine(_dir, "q82-qd-params-pivot.accdb");

        DatabaseObject db = As<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(db, "Execute", "CREATE TABLE Orders (OrderID LONG CONSTRAINT PK_Orders PRIMARY KEY, OrderDate DATETIME, Category TEXT(20), Qtr TEXT(10), Amt CURRENCY)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Orders (OrderID, OrderDate, Category, Qtr, Amt) VALUES (1, #2025-01-15#, 'Beverages', 'Q1', 100.00)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Orders (OrderID, OrderDate, Category, Qtr, Amt) VALUES (2, #2025-04-20#, 'Beverages', 'Q2', 200.00)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Orders (OrderID, OrderDate, Category, Qtr, Amt) VALUES (3, #2025-07-10#, 'Condiments', 'Q3', 150.00)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Orders (OrderID, OrderDate, Category, Qtr, Amt) VALUES (4, #2025-02-05#, 'Condiments', 'Q1', 50.00)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Close").Failure);

        DatabaseObject dbq = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        _ = As<QueryDefObject>(Method(dbq, "CreateQueryDef", "qDateRange",
            "PARAMETERS [Beginning Date] DateTime, [Ending Date] DateTime; SELECT OrderID, Amt FROM Orders WHERE OrderDate Between [Beginning Date] And [Ending Date] ORDER BY OrderID"));
        _ = As<QueryDefObject>(Method(dbq, "CreateQueryDef", "qFormBang",
            "PARAMETERS Forms![Sales Dialog]!StartDate DateTime; SELECT OrderID FROM Orders WHERE OrderDate >= Forms![Sales Dialog]!StartDate"));
        _ = As<QueryDefObject>(Method(dbq, "CreateQueryDef", "qFormDotBang",
            "PARAMETERS [__Subform1].Form!OrderID Value; SELECT OrderID FROM Orders WHERE [__Subform1].Form!OrderID = OrderID"));
        _ = As<QueryDefObject>(Method(dbq, "CreateQueryDef", "qPivotIn",
            "TRANSFORM Sum(Orders.Amt) AS SumOfAmt SELECT Orders.Category FROM Orders GROUP BY Orders.Category PIVOT Orders.Qtr In (\"Q1\",\"Q2\",\"Q3\",\"Q4\")"));
        Assert.Null(Method(dbq, "Close").Failure);

        // Reopen read-only and verify QueryDefs metadata, SQL, Parameters, and Recordsets.
        DatabaseObject dbr = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, true));
        DefinitionCollection qds = As<DefinitionCollection>(Get(dbr, "QueryDefs"));
        Assert.Equal(4, IntOf(Get(qds, "Count")));

        // 33[0]: qDateRange
        QueryDefObject q0 = As<QueryDefObject>(Get(qds, "Item", 0));
        Assert.Equal("qDateRange", TextOf(Get(q0, "Name")));
        Assert.Equal(0, IntOf(Get(q0, "Type")));
        Assert.Equal(
            "PARAMETERS [Beginning Date] DateTime, [Ending Date] DateTime;\r\nSELECT OrderID, Amt\r\nFROM Orders\r\nWHERE OrderDate Between [Beginning Date] And [Ending Date]\r\nORDER BY OrderID;\r\n",
            TextOf(Get(q0, "SQL")));
        DefinitionCollection p0 = As<DefinitionCollection>(Get(q0, "Parameters"));
        Assert.Equal(2, IntOf(Get(p0, "Count")));
        ParameterObject p00 = As<ParameterObject>(Get(p0, "Item", 0));
        Assert.Equal("[Beginning Date]", TextOf(Get(p00, "Name")));
        Assert.Equal(8, IntOf(Get(p00, "Type")));
        ParameterObject p01 = As<ParameterObject>(Get(p0, "Item", 1));
        Assert.Equal("[Ending Date]", TextOf(Get(p01, "Name")));
        Assert.Equal(8, IntOf(Get(p01, "Type")));

        // 33[1]: qFormBang
        QueryDefObject q1 = As<QueryDefObject>(Get(qds, "Item", 1));
        Assert.Equal("qFormBang", TextOf(Get(q1, "Name")));
        Assert.Equal(0, IntOf(Get(q1, "Type")));
        Assert.Equal(
            "PARAMETERS Forms![Sales Dialog]!StartDate DateTime;\r\nSELECT OrderID\r\nFROM Orders\r\nWHERE OrderDate >= Forms![Sales Dialog]!StartDate;\r\n",
            TextOf(Get(q1, "SQL")));
        DefinitionCollection p1 = As<DefinitionCollection>(Get(q1, "Parameters"));
        Assert.Equal(1, IntOf(Get(p1, "Count")));
        ParameterObject p10 = As<ParameterObject>(Get(p1, "Item", 0));
        Assert.Equal("Forms![Sales Dialog]!StartDate", TextOf(Get(p10, "Name")));
        Assert.Equal(8, IntOf(Get(p10, "Type")));

        // 33[2]: qFormDotBang
        QueryDefObject q2 = As<QueryDefObject>(Get(qds, "Item", 2));
        Assert.Equal("qFormDotBang", TextOf(Get(q2, "Name")));
        Assert.Equal(0, IntOf(Get(q2, "Type")));
        Assert.Equal(
            "PARAMETERS [__Subform1].Form!OrderID Value;\r\nSELECT OrderID\r\nFROM Orders\r\nWHERE [__Subform1].Form!OrderID = OrderID;\r\n",
            TextOf(Get(q2, "SQL")));
        DefinitionCollection p2 = As<DefinitionCollection>(Get(q2, "Parameters"));
        Assert.Equal(1, IntOf(Get(p2, "Count")));
        ParameterObject p20 = As<ParameterObject>(Get(p2, "Item", 0));
        Assert.Equal("[__Subform1].Form!OrderID", TextOf(Get(p20, "Name")));
        Assert.Equal(10, IntOf(Get(p20, "Type")));

        // 33[3]: qPivotIn
        QueryDefObject q3 = As<QueryDefObject>(Get(qds, "Item", 3));
        Assert.Equal("qPivotIn", TextOf(Get(q3, "Name")));
        Assert.Equal(16, IntOf(Get(q3, "Type")));
        Assert.Equal(
            "TRANSFORM Sum(Orders.Amt) AS SumOfAmt\r\nSELECT Orders.Category\r\nFROM Orders\r\nGROUP BY Orders.Category\r\nPIVOT Orders.Qtr In (\"Q1\",\"Q2\",\"Q3\",\"Q4\");\r\n",
            TextOf(Get(q3, "SQL")));
        DefinitionCollection p3 = As<DefinitionCollection>(Get(q3, "Parameters"));
        Assert.Equal(0, IntOf(Get(p3, "Count")));

        // Calls 34-51: qDateRange unbracketed AND bracketed lookup + bind VT_DATE + execute.
        QueryDefObject qdDr = As<QueryDefObject>(Get(qds, "Item", "qDateRange"));
        DefinitionCollection drps = As<DefinitionCollection>(Get(qdDr, "Parameters"));
        ParameterObject pUnbr = As<ParameterObject>(Get(drps, "Item", "Beginning Date"));
        Assert.Equal("[Beginning Date]", TextOf(Get(pUnbr, "Name")));
        Assert.Equal(8, IntOf(Get(pUnbr, "Type")));
        ParameterObject pBr1 = As<ParameterObject>(Get(drps, "Item", "[Beginning Date]"));
        Assert.Equal("[Beginning Date]", TextOf(Get(pBr1, "Name")));
        Assert.Equal(8, IntOf(Get(pBr1, "Type")));
        Assert.Null(Put(pBr1, "Value", new OleDate(45658.0)).Failure);
        ParameterObject pBr2 = As<ParameterObject>(Get(drps, "Item", "[Ending Date]"));
        Assert.Null(Put(pBr2, "Value", new OleDate(45778.0)).Failure);

        SelectRecordsetObject rsDr = As<SelectRecordsetObject>(Method(qdDr, "OpenRecordset", 4));
        (int Id, decimal Amt)[] expectedDr = [(1, 100m), (2, 200m), (4, 50m)];
        for (int i = 0; i < expectedDr.Length; i++)
        {
            Assert.False(BoolOf(Get(rsDr, "EOF")));
            SelectFieldsObject fs = As<SelectFieldsObject>(Get(rsDr, "Fields"));
            Assert.Equal(2, IntOf(Get(fs, "Count")));
            SelectFieldObject f0 = As<SelectFieldObject>(Get(fs, "Item", 0));
            SelectFieldObject f1 = As<SelectFieldObject>(Get(fs, "Item", 1));
            Assert.Equal("OrderID", TextOf(Get(f0, "Name")));
            Assert.Equal(4, IntOf(Get(f0, "Type")));
            Assert.Equal(expectedDr[i].Id, IntOf(Get(f0, "Value")));
            Assert.Equal("Amt", TextOf(Get(f1, "Name")));
            Assert.Equal(5, IntOf(Get(f1, "Type")));
            Assert.Equal(expectedDr[i].Amt, CurrencyOf(Get(f1, "Value")));
            Assert.Null(Method(rsDr, "MoveNext").Failure);
        }
        Assert.True(BoolOf(Get(rsDr, "EOF")));
        Assert.Null(Method(rsDr, "Close").Failure);

        // Calls 54-69: named lookup on qFormBang and qFormDotBang.
        QueryDefObject qdFb = As<QueryDefObject>(Get(qds, "Item", "qFormBang"));
        ParameterObject pFb = As<ParameterObject>(Get(As<DefinitionCollection>(Get(qdFb, "Parameters")), "Item", "Forms![Sales Dialog]!StartDate"));
        Assert.Equal("Forms![Sales Dialog]!StartDate", TextOf(Get(pFb, "Name")));
        Assert.Equal(8, IntOf(Get(pFb, "Type")));

        QueryDefObject qdFdb = As<QueryDefObject>(Get(qds, "Item", "qFormDotBang"));
        ParameterObject pFdb = As<ParameterObject>(Get(As<DefinitionCollection>(Get(qdFdb, "Parameters")), "Item", "[__Subform1].Form!OrderID"));
        Assert.Equal("[__Subform1].Form!OrderID", TextOf(Get(pFdb, "Name")));
        Assert.Equal(10, IntOf(Get(pFdb, "Type")));

        // Calls 71-76: OpenRecordset("qPivotIn", 4) -> 5 columns, 2 rows.
        SelectRecordsetObject rsPiv = As<SelectRecordsetObject>(Method(dbr, "OpenRecordset", "qPivotIn", 4));
        SelectFieldsObject fsPiv = As<SelectFieldsObject>(Get(rsPiv, "Fields"));
        Assert.Equal(5, IntOf(Get(fsPiv, "Count")));
        (string Name, int Type, int Size)[] expectedPivMeta =
        [
            ("Category", 10, 20),
            ("Q1", 5, 8),
            ("Q2", 5, 8),
            ("Q3", 5, 8),
            ("Q4", 5, 8),
        ];
        for (int c = 0; c < expectedPivMeta.Length; c++)
        {
            SelectFieldObject f = As<SelectFieldObject>(Get(fsPiv, "Item", c));
            Assert.Equal(expectedPivMeta[c].Name, TextOf(Get(f, "Name")));
            Assert.Equal(expectedPivMeta[c].Type, IntOf(Get(f, "Type")));
            Assert.Equal(expectedPivMeta[c].Size, IntOf(Get(f, "Size")));
        }

        // Row 0: Beverages, 100, 200, Null, Null
        Assert.False(BoolOf(Get(rsPiv, "EOF")));
        Assert.Equal("Beverages", TextOf(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 0)), "Value")));
        Assert.Equal(100m, CurrencyOf(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 1)), "Value")));
        Assert.Equal(200m, CurrencyOf(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 2)), "Value")));
        Assert.True(IsNullCell(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 3)), "Value")));
        Assert.True(IsNullCell(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 4)), "Value")));
        Assert.Null(Method(rsPiv, "MoveNext").Failure);

        // Row 1: Condiments, 50, Null, 150, Null
        Assert.False(BoolOf(Get(rsPiv, "EOF")));
        Assert.Equal("Condiments", TextOf(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 0)), "Value")));
        Assert.Equal(50m, CurrencyOf(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 1)), "Value")));
        Assert.True(IsNullCell(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 2)), "Value")));
        Assert.Equal(150m, CurrencyOf(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 3)), "Value")));
        Assert.True(IsNullCell(Get(As<SelectFieldObject>(Get(fsPiv, "Item", 4)), "Value")));
        Assert.Null(Method(rsPiv, "MoveNext").Failure);
        Assert.True(BoolOf(Get(rsPiv, "EOF")));
        Assert.Null(Method(rsPiv, "Close").Failure);
        Assert.Null(Method(dbr, "Close").Failure);

        // Negative-boundary checks: ACCDB QueryDef.SQL put and Jet 4 MDB CreateQueryDef stay refused for r-q82 shapes.
        DatabaseObject dbEdit = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        QueryDefObject qEdit = As<QueryDefObject>(Method(dbEdit, "CreateQueryDef", "qPlain", "SELECT OrderID FROM Orders"));
        AssertNotModelled(Put(qEdit, "SQL", "PARAMETERS [__Subform1].Form!OrderID Value; SELECT OrderID FROM Orders WHERE [__Subform1].Form!OrderID = OrderID"), "NotModelled.QueryDefValueParameter");
        AssertNotModelled(Put(qEdit, "SQL", "PARAMETERS Forms![Sales Dialog]!StartDate DateTime; SELECT OrderID FROM Orders WHERE OrderDate >= Forms![Sales Dialog]!StartDate"), "NotModelled.QueryDefFormPathParameter");
        AssertNotModelled(Put(qEdit, "SQL", "TRANSFORM Sum(Orders.Amt) AS SumOfAmt SELECT Orders.Category FROM Orders GROUP BY Orders.Category PIVOT Orders.Qtr In (\"Q1\",\"Q2\")"), "NotModelled.QueryDefPivotIn");
        // Gate 4 Finding 4: multi-segment path with bracketed first AND last segments preserves intact lookup name.
        QueryDefObject qBothBracketed = As<QueryDefObject>(Method(dbEdit, "CreateQueryDef", "qBothBracketed",
            "PARAMETERS [__Subform1].Form![Order ID] DateTime; SELECT OrderID FROM Orders WHERE OrderDate >= [__Subform1].Form![Order ID]"));
        DefinitionCollection pBoth = As<DefinitionCollection>(Get(qBothBracketed, "Parameters"));
        ParameterObject pBothItem = As<ParameterObject>(Get(pBoth, "Item", "[__Subform1].Form![Order ID]"));
        Assert.Equal("[__Subform1].Form![Order ID]", TextOf(Get(pBothItem, "Name")));
        Assert.Null(Method(dbEdit, "Close").Failure);

        string mdbPath = Path.Combine(_dir, "q82-mdb-boundary.mdb");
        DatabaseObject mdb = As<DatabaseObject>(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40));
        Assert.Null(Method(mdb, "Execute", "CREATE TABLE Orders (OrderID LONG PRIMARY KEY, OrderDate DATETIME, Category TEXT(20), Qtr TEXT(10), Amt CURRENCY)", DbFailOnError).Failure);
        AssertNotModelled(Method(mdb, "CreateQueryDef", "qMdbVal", "PARAMETERS [__Subform1].Form!OrderID Value; SELECT OrderID FROM Orders WHERE [__Subform1].Form!OrderID = OrderID"), "NotModelled.QueryDefValueParameterMdb");
        AssertNotModelled(Method(mdb, "CreateQueryDef", "qMdbBang", "PARAMETERS Forms![Sales Dialog]!StartDate DateTime; SELECT OrderID FROM Orders WHERE OrderDate >= Forms![Sales Dialog]!StartDate"), "NotModelled.QueryDefFormPathParameterMdb");
        AssertNotModelled(Method(mdb, "CreateQueryDef", "qMdbPiv", "TRANSFORM Sum(Orders.Amt) AS SumOfAmt SELECT Orders.Category FROM Orders GROUP BY Orders.Category PIVOT Orders.Qtr In (\"Q1\",\"Q2\")"), "NotModelled.QueryDefPivotInMdb");
        Assert.Null(Method(mdb, "Close").Failure);
    }

    [Fact]
    public void R83_dao_joined_delete_bare_star_3128_and_union_yesno_null_replay()
    {
        // Replays evidence/r-q83-ready-gate/sql-joined-delete-inner-join-accdb (e290aeb894.a1 call 46)
        // and evidence/r-q83-ready-gate/sql-union-dup-name-null-text-and-yesno-null-accdb (7fd8c95899.a1 calls 38-49).
        DBEngineObject eng = CreateEngine();
        string path = Path.Combine(_dir, "q83-del-union.accdb");
        DatabaseObject db = As<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));

        Assert.Null(Method(db, "Execute", "CREATE TABLE Prices (Sku LONG PRIMARY KEY, Name TEXT(20), Price CURRENCY, Active YESNO)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Prices (Sku, Name, Price, Active) VALUES (1, 'Bolt', 12.50, True)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Prices (Sku, Name, Price, Active) VALUES (2, 'Nut', 5.00, True)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE TABLE Adjustments (Sku LONG PRIMARY KEY, Delta CURRENCY, DropMe YESNO)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Adjustments (Sku, Delta, DropMe) VALUES (1, 2.50, False)", DbFailOnError).Failure);

        // Call 46: DELETE * FROM Prices INNER JOIN Adjustments ... -> DAO 3128 (0x800A0C38, DAO.Database, no IErrorInfo, RecordsAffected=0).
        CallResult delErr = Method(db, "Execute", "DELETE * FROM Prices INNER JOIN Adjustments ON Prices.Sku = Adjustments.Sku WHERE Adjustments.Sku = 1", DbFailOnError);
        Assert.NotNull(delErr.Failure);
        Assert.Equal(FailureKind.Dao, delErr.Failure!.Kind);
        Assert.Equal(3128, delErr.Failure.Number);
        Assert.Equal("DAO.Database", delErr.Failure.Source);
        Assert.Equal("Specify the table containing the records you want to delete.", delErr.Failure.Description);
        Assert.False(delErr.Failure.PublishesErrorInfo);
        Assert.Equal(0, IntOf(Get(db, "RecordsAffected")));

        // UNION Yes/No + Null (rs5 vs rs6 in 7fd8c95899.a1).
        Assert.Null(Method(db, "Execute", "CREATE TABLE A (Id LONG PRIMARY KEY, Name TEXT(20), Flag YESNO)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO A (Id, Name, Flag) VALUES (1, 'Alpha', True)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO A (Id, Name, Flag) VALUES (2, 'Beta', False)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE TABLE B (Id LONG PRIMARY KEY, Name TEXT(20), Flag YESNO)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO B (Id, Name, Flag) VALUES (2, 'Beta', False)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO B (Id, Name, Flag) VALUES (3, 'Gamma', True)", DbFailOnError).Failure);

        // rs5 (calls 38-42): [VT_BOOL 0, VT_BOOL -1, VT_BOOL 0]
        SelectRecordsetObject rs5 = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT Flag AS F FROM A UNION SELECT Null FROM B WHERE Id = 2 ORDER BY 1", 4));
        SelectFieldsObject fs5 = As<SelectFieldsObject>(Get(rs5, "Fields"));
        SelectFieldObject f5 = As<SelectFieldObject>(Get(fs5, "Item", 0));
        Assert.Equal("F", TextOf(Get(f5, "Name")));
        Assert.Equal(1, IntOf(Get(f5, "Type")));
        Assert.Equal(1, IntOf(Get(f5, "Size")));
        var rs5Vals = new List<(VarType Vt, short Val)>();
        while (!BoolOf(Get(rs5, "EOF")))
        {
            CallResult vr = Get(f5, "Value");
            NativeVariant cell = ReadCell(vr);
            rs5Vals.Add((cell.Type, (short)cell.Int64));
            vr.ReleaseUntaken();
            Assert.Null(Method(rs5, "MoveNext").Failure);
        }
        Assert.Equal([(VarType.Bool, (short)0), (VarType.Bool, (short)-1), (VarType.Bool, (short)0)], rs5Vals);
        Assert.Null(Method(rs5, "Close").Failure);

        // rs6 (calls 45-49): [VT_NULL, VT_BOOL -1, VT_BOOL 0]
        SelectRecordsetObject rs6 = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT Flag AS F FROM A UNION ALL SELECT Null FROM B WHERE Id = 2 ORDER BY 1", 4));
        SelectFieldsObject fs6 = As<SelectFieldsObject>(Get(rs6, "Fields"));
        SelectFieldObject f6 = As<SelectFieldObject>(Get(fs6, "Item", 0));
        var rs6Vals = new List<(VarType Vt, short Val)>();
        while (!BoolOf(Get(rs6, "EOF")))
        {
            CallResult vr = Get(f6, "Value");
            NativeVariant cell = ReadCell(vr);
            rs6Vals.Add((cell.Type, (short)cell.Int64));
            vr.ReleaseUntaken();
            Assert.Null(Method(rs6, "MoveNext").Failure);
        }
        Assert.Equal([(VarType.Null, (short)0), (VarType.Bool, (short)-1), (VarType.Bool, (short)0)], rs6Vals);
        Assert.Null(Method(rs6, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);
    }

    [Fact]
    public void R83_select_identity_dao_and_ado_full_replay()
    {
        // Replays every DAO and ADO call of evidence/r-q83-ready-gate/select-identity-dao-and-ado-accdb (30b822f478.a1).
        DBEngineObject eng = CreateEngine();
        string path = Path.Combine(_dir, "q83-select-identity.accdb");

        DatabaseObject db0 = As<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(db0, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, Label TEXT(20))", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Close").Failure);

        // DAO route (calls 11-51)
        DatabaseObject db = As<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        AssertDaoIdentity(db, "SELECT @@IDENTITY", "Expr1000", 0);
        AssertDaoIdentity(db, "SELECT @@IDENTITY AS NewId", "NewId", 0);
        Assert.Null(Method(db, "Execute", "INSERT INTO Items (Label) VALUES ('One')", DbFailOnError).Failure);
        AssertDaoIdentity(db, "SELECT @@IDENTITY", "Expr1000", 1);
        AssertDaoIdentity(db, "SELECT @@IDENTITY AS NewId", "NewId", 1);
        Assert.Null(Method(db, "Execute", "INSERT INTO Items (Label) VALUES ('Two')", DbFailOnError).Failure);
        AssertDaoIdentity(db, "SELECT @@IDENTITY", "Expr1000", 2);
        AssertDaoIdentity(db, "SELECT @@IDENTITY AS NewId", "NewId", 2);
        Assert.Null(Method(db, "Close").Failure);

        // ADO route (calls 57-110)
        ConnectionObject cn = CreateConnection();
        Assert.Null(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0").Failure);
        AdoPropertiesObject cnp = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject cds = As<AdoPropertyObject>(Get(cnp, "Item", "Data Source"));
        Assert.Null(Put(cds, "Value", path).Failure);
        Assert.Null(Method(cn, "Open").Failure);

        // Before insert on cn -> 0 across cn.Execute, Server Keyset (2, 1, 3), and Client Static (3, 3, 3, 1).
        AssertAdoIdentityExecute(cn, "SELECT @@IDENTITY", "Expr1000", 0);
        AssertAdoIdentityOpen(cn, cursorLocation: 2, cursorType: 1, lockType: 3, options: null, "SELECT @@IDENTITY AS NewId", "NewId", 0);
        AssertAdoIdentityOpen(cn, cursorLocation: 3, cursorType: 3, lockType: 3, options: 1, "SELECT @@IDENTITY AS NewId", "NewId", 0);

        // Call 87: cn.Execute("INSERT INTO Items (Label) VALUES ('Three')", Missing, 128)
        CallResult ins = Method(cn, "Execute", "INSERT INTO Items (Label) VALUES ('Three')", new MissingArg(), 128);
        Assert.Null(ins.Failure);
        ins.ReleaseUntaken();

        // After insert on cn -> 3 across all 3 ADO routes.
        AssertAdoIdentityExecute(cn, "SELECT @@IDENTITY", "Expr1000", 3);
        AssertAdoIdentityOpen(cn, cursorLocation: 2, cursorType: 1, lockType: 3, options: null, "SELECT @@IDENTITY AS NewId", "NewId", 3);
        AssertAdoIdentityOpen(cn, cursorLocation: 3, cursorType: 3, lockType: 3, options: 1, "SELECT @@IDENTITY AS NewId", "NewId", 3);

        // Gate 4 Finding 2: aliased SELECT @@IDENTITY via Connection.Execute refuses by name; reserved/overlong aliases stay refused.
        AssertNotModelled(Method(cn, "Execute", "SELECT @@IDENTITY AS NewId"), "NotModelled.AdoSelectIdentityAliasRoute");
        Assert.False(AdoSqlText.TryParseSelectIdentity("SELECT @@IDENTITY AS SELECT", out _, out _));
        Assert.False(AdoSqlText.TryParseSelectIdentity("SELECT @@IDENTITY AS " + new string('A', 65), out _, out _));

        // Gate 4 Finding 6A: non-empty string lookup on unaliased DAO SELECT @@IDENTITY refuses by name instead of silent 3265.
        DBEngineObject engCheck = CreateEngine(0xDA0_1392_0001);
        DatabaseObject dbCheck = As<DatabaseObject>(Method(engCheck, "OpenDatabase", path, false, true));
        IdentityRecordsetObject rsUnaliased = As<IdentityRecordsetObject>(Method(dbCheck, "OpenRecordset", "SELECT @@IDENTITY", 4));
        IdentityFieldsObject fsUnaliased = As<IdentityFieldsObject>(Get(rsUnaliased, "Fields"));
        AssertNotModelled(Get(fsUnaliased, "Item", "Expr1000"), "NotModelled.IdentityFieldLookupByName");
        Assert.Null(Method(rsUnaliased, "Close").Failure);
        Assert.Null(Method(dbCheck, "Close").Failure);

        Assert.Null(Method(cn, "Close").Failure);

        // Negative boundaries: Jet 4 MDB DAO unaliased Name/Size and ADO SELECT @@IDENTITY AS NewId refuse by name (Gate 4 Finding 1 & 2).
        DBEngineObject engMdb = CreateEngine(0xDA0_1392_0002);
        string mdbPath = Path.Combine(_dir, "q83-identity-mdb.mdb");
        DatabaseObject mdb = As<DatabaseObject>(Method(engMdb, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40));
        Assert.Null(Method(mdb, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, Label TEXT(20))", DbFailOnError).Failure);
        IdentityRecordsetObject rsMdbDao = As<IdentityRecordsetObject>(Method(mdb, "OpenRecordset", "SELECT @@IDENTITY", 4));
        IdentityFieldObject fMdbDao = As<IdentityFieldObject>(Get(As<IdentityFieldsObject>(Get(rsMdbDao, "Fields")), "Item", 0));
        AssertNotModelled(Get(fMdbDao, "Name"), "NotModelled.IdentityFieldNameMdb");
        AssertNotModelled(Get(fMdbDao, "Size"), "NotModelled.IdentityFieldMemberMdb");
        Assert.Null(Method(rsMdbDao, "Close").Failure);
        Assert.Null(Method(mdb, "Close").Failure);

        ConnectionObject cnMdb = CreateConnection();
        Assert.Null(Put(cnMdb, "Provider", "Microsoft.ACE.OLEDB.12.0").Failure);
        AdoPropertiesObject cnpMdb = As<AdoPropertiesObject>(Get(cnMdb, "Properties"));
        Assert.Null(Put(As<AdoPropertyObject>(Get(cnpMdb, "Item", "Data Source")), "Value", mdbPath).Failure);
        Assert.Null(Method(cnMdb, "Open").Failure);
        CalcDb.Com.Ado.RecordsetObject rsMdb = CreateAdoRecordset();
        Assert.Null(Put(rsMdb, "CursorLocation", 2).Failure);
        AssertNotModelled(Method(rsMdb, "Open", "SELECT @@IDENTITY AS NewId", cnMdb, 1, 3), "NotModelled.AdoSelectIdentityAliasMdb");
        Assert.Null(Method(cnMdb, "Close").Failure);
    }

    private void AssertDaoIdentity(DatabaseObject db, string sql, string expectedName, int expectedValue)
    {
        IdentityRecordsetObject rs = As<IdentityRecordsetObject>(Method(db, "OpenRecordset", sql, 4));
        IdentityFieldsObject fs = As<IdentityFieldsObject>(Get(rs, "Fields"));
        Assert.Equal(1, IntOf(Get(fs, "Count")));
        IdentityFieldObject f = As<IdentityFieldObject>(Get(fs, "Item", 0));
        Assert.Equal(expectedName, TextOf(Get(f, "Name")));
        Assert.Equal(4, IntOf(Get(f, "Type")));
        Assert.Equal(4, IntOf(Get(f, "Size")));
        Assert.Equal(expectedValue, IntOf(Get(f, "Value")));
        Assert.Null(Method(rs, "Close").Failure);
    }

    private void AssertAdoIdentityExecute(ConnectionObject cn, string sql, string expectedName, int expectedValue)
    {
        CalcDb.Com.Ado.RecordsetObject rs = As<CalcDb.Com.Ado.RecordsetObject>(Method(cn, "Execute", sql));
        AssertAdoIdentityFields(rs, expectedName, expectedValue);
        Assert.Null(Method(rs, "Close").Failure);
    }

    private void AssertAdoIdentityOpen(ConnectionObject cn, int cursorLocation, int cursorType, int lockType, int? options, string sql, string expectedName, int expectedValue)
    {
        CalcDb.Com.Ado.RecordsetObject rs = CreateAdoRecordset();
        Assert.Null(Put(rs, "CursorLocation", cursorLocation).Failure);
        CallResult open = options is int opt
            ? Method(rs, "Open", sql, cn, cursorType, lockType, opt)
            : Method(rs, "Open", sql, cn, cursorType, lockType);
        Assert.Null(open.Failure);
        AssertAdoIdentityFields(rs, expectedName, expectedValue);
        Assert.Null(Method(rs, "Close").Failure);
    }

    private void AssertAdoIdentityFields(CalcDb.Com.Ado.RecordsetObject rs, string expectedName, int expectedValue)
    {
        AdoFieldsObject fs = As<AdoFieldsObject>(Get(rs, "Fields"));
        Assert.Equal(1, IntOf(Get(fs, "Count")));
        AdoFieldObject f = As<AdoFieldObject>(Get(fs, "Item", 0));
        Assert.Equal(expectedName, TextOf(Get(f, "Name")));
        Assert.Equal(3, IntOf(Get(f, "Type")));
        Assert.Equal(4, IntOf(Get(f, "DefinedSize")));
        Assert.Equal((byte)10, ByteOf(Get(f, "Precision")));
        Assert.Equal((byte)255, ByteOf(Get(f, "NumericScale")));
        Assert.Equal(114, IntOf(Get(f, "Attributes")));
        Assert.Equal(expectedValue, IntOf(Get(f, "Value")));
    }
}
