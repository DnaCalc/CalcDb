using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 145 Track 1 managed COM DAO replay and negative-boundary tests (<c>R-DAO-1</c>, <c>R-SQL-1</c>, <c>R-CAT-1</c>,
/// <c>W-08/dao-inventory</c>):
/// <list type="bullet">
///   <item><c>evidence/r-q79-ready-gate/querydef-bigint-dt2-sql-readback</c> (<c>121853796c.a1</c> calls 7–88)</item>
///   <item><c>evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb</c> (<c>20a9cbf2ff.a2</c> calls 7–230, including <c>QBiIns.Execute(128)</c>)</item>
///   <item><c>evidence/r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb</c> (<c>28265f92f3.a2</c> calls 7–236)</item>
///   <item><c>evidence/r-q49-dt2-draftprops/held-tabledefs-dao-mutations-accdb</c> (<c>546194ac37.a2</c> calls 7–141) and <c>evidence/r-q49-dt2-draftprops/held-tabledefs-dao-mutations-mdb</c> (<c>48a1866035.a2</c> calls 7–141)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave145DaoBigIntDt2ParamsHeldTdefsTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;
    private const int DbOpenForwardOnly = 8;
    private const int DbReadOnly = 4;

    private static long s_nextHost = 0xDA0_1450;
    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w145-t1-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly EngineState _engine = new(new HostBinding(checked((nuint)Interlocked.Increment(ref s_nextHost)), Standalone: true, 0, 0, 0, 0, 0));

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
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
    }

    private readonly record struct DispatchArg(nint Ptr);

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case int i: v->Vt = (ushort)VarType.I4; v->Int64 = (uint)i; break;
            case long l: v->Vt = (ushort)VarType.I8; v->Int64 = l; break;
            case double d: v->Vt = (ushort)VarType.R8; v->Double = d; break;
            case bool b: v->Vt = (ushort)VarType.Bool; v->Int64 = b ? 0xFFFF : 0; break;
            case DateTime dt: v->Vt = (ushort)VarType.Date; v->Double = dt.ToOADate(); break;
            case string text: v->Vt = (ushort)VarType.Bstr; v->Pointer = Marshal.StringToBSTR(text); break;
            case DBNull: v->Vt = (ushort)VarType.Null; break;
            case DispatchArg arg: v->Vt = (ushort)VarType.Dispatch; v->Pointer = arg.Ptr; break;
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

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        nint p = result.OwnsScalar ? result.Scalar.Pointer : result.Value!.Pointer->Pointer;
        _held.Add(p);
        return ComObject.Recover<T>(p);
    }

    private static (T Obj, nint Ptr) Take<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        nint p = result.OwnsScalar ? result.Scalar.Pointer : result.Value!.Pointer->Pointer;
        return (ComObject.Recover<T>(p), p);
    }

    private static NativeVariant ReadVariant(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        NativeVariant cell = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        result.ReleaseUntaken();
        return cell;
    }

    private static int IntOf(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        int value = (VarType)v.Vt switch
        {
            VarType.I2 => (short)v.Int64,
            VarType.I4 => (int)v.Int64,
            _ => throw new InvalidOperationException($"Expected integer, got {(VarType)v.Vt}"),
        };
        result.ReleaseUntaken();
        return value;
    }

    private static long LongOf(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal((ushort)VarType.I8, v.Vt);
        long value = v.Int64;
        result.ReleaseUntaken();
        return value;
    }

    private static bool BoolOf(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal((ushort)VarType.Bool, v.Vt);
        bool value = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private static string TextOf(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal((ushort)VarType.Bstr, v.Vt);
        string text = new(Bstrs.Chars(v.Pointer));
        result.ReleaseUntaken();
        return text;
    }

    private void VerifyFieldMeta(SelectFieldsObject fields, int ordinal, string name, int type, int size, int attributes)
    {
        SelectFieldObject f = Recover<SelectFieldObject>(Get(fields, "Item", ordinal));
        Assert.Equal(name, TextOf(Get(f, "Name")));
        Assert.Equal(type, IntOf(Get(f, "Type")));
        Assert.Equal(size, IntOf(Get(f, "Size")));
        Assert.Equal(attributes, IntOf(Get(f, "Attributes")));
    }

    [Fact]
    public void Replay_bi_params_dao_querydef_accdb_QBiSel_and_QBiRange_matches_20a9cbf2ff()
    {
        // Replays evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb (20a9cbf2ff.a2 calls 7-230):
        // QBiSel (6 opens: 0, 2147483647, "2147483648", "9223372036854775807", "-9223372036854775808", Null + 3 overflow/bad 3421 puts),
        // QBiRange (BETWEEN pLo AND pHi -> empty snapshot with bound metadata),
        // QBiIns (Execute(128) -> RecordsAffected=1, persists (99, 0) verified on read-only reopen).
        string path = Path.Combine(_dir, "bi-params-dao.accdb");
        DBEngineObject eng = CreateEngine();
        DatabaseObject created = Recover<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(created, "Close").Failure);

        DatabaseObject db0 = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Assert.Null(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B BIGINT)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (1, -9223372036854775808)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (2, 0)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (3, 1)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (4, 2147483647)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (5, 2147483648)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (6, 9223372036854775807)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (7, Null)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (8, -2147483648)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Close").Failure);

        DatabaseObject db = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        try
        {
            QueryDefObject qsel = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QBiSel", "PARAMETERS p BigInt; SELECT ID, B, p AS pv, VarType(p) AS vt, TypeName(p) AS tn FROM T WHERE B = p ORDER BY ID;"));
            QueryDefObject qmr = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QBiRange", "PARAMETERS pLo BigInt, pHi BigInt; SELECT ID, B FROM T WHERE B BETWEEN pLo AND pHi ORDER BY ID;"));
            QueryDefObject qins = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QBiIns", "PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, pv);"));

            // QBiSel (calls 39-154)
            DefinitionCollection qps = Recover<DefinitionCollection>(Get(qsel, "Parameters"));
            Assert.Equal(1, IntOf(Get(qps, "Count")));
            ParameterObject qp = Recover<ParameterObject>(Get(qps, "Item", "p"));
            Assert.Equal("p", TextOf(Get(qp, "Name")));
            Assert.Equal(19, IntOf(Get(qp, "Type")));

            (object Input, long ExpectedReadback)[] nonNullCases =
            [
                (0, 0L),
                (2147483647, 2147483647L),
                ("2147483648", 2147483648L),
                ("9223372036854775807", long.MaxValue),
                ("-9223372036854775808", long.MinValue),
            ];

            foreach ((object input, long expectedReadback) in nonNullCases)
            {
                Assert.Null(Put(qp, "Value", input).Failure);
                Assert.Equal(expectedReadback, LongOf(Get(qp, "Value")));

                SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Method(qsel, "OpenRecordset", DbOpenSnapshot));
                SelectFieldsObject fs = Recover<SelectFieldsObject>(Get(rs, "Fields"));
                Assert.Equal(5, IntOf(Get(fs, "Count")));
                VerifyFieldMeta(fs, 0, "ID", 4, 4, 1);
                VerifyFieldMeta(fs, 1, "B", 16, 8, 2);
                VerifyFieldMeta(fs, 2, "pv", 16, 8, 2);
                VerifyFieldMeta(fs, 3, "vt", 4, 4, 1);
                VerifyFieldMeta(fs, 4, "tn", 10, 0, 2);

                // ACE 16 evaluates non-Null BigInt parameters as VT_I8 0, matching row ID=2 (B=0) with pv=0, vt=20, tn="LongLong".
                Assert.False(BoolOf(Get(rs, "EOF")));
                Assert.Equal(2, IntOf(Get(Recover<SelectFieldObject>(Get(fs, "Item", 0)), "Value")));
                Assert.Equal(0L, LongOf(Get(Recover<SelectFieldObject>(Get(fs, "Item", 1)), "Value")));
                Assert.Equal(0L, LongOf(Get(Recover<SelectFieldObject>(Get(fs, "Item", 2)), "Value")));
                Assert.Equal(20, IntOf(Get(Recover<SelectFieldObject>(Get(fs, "Item", 3)), "Value")));
                Assert.Equal("LongLong", TextOf(Get(Recover<SelectFieldObject>(Get(fs, "Item", 4)), "Value")));
                Assert.Null(Method(rs, "MoveNext").Failure);
                Assert.True(BoolOf(Get(rs, "EOF")));
                Assert.Null(Method(rs, "Close").Failure);
            }

            // Calls 124-139: VT_NULL keeps exact metadata and returns 0 rows (EOF=-1).
            Assert.Null(Put(qp, "Value", DBNull.Value).Failure);
            Assert.Equal((ushort)VarType.Null, ReadVariant(Get(qp, "Value")).Vt);
            SelectRecordsetObject qrs6 = Recover<SelectRecordsetObject>(Method(qsel, "OpenRecordset", DbOpenSnapshot));
            SelectFieldsObject qrs6f = Recover<SelectFieldsObject>(Get(qrs6, "Fields"));
            Assert.Equal(5, IntOf(Get(qrs6f, "Count")));
            VerifyFieldMeta(qrs6f, 0, "ID", 4, 4, 1);
            VerifyFieldMeta(qrs6f, 1, "B", 16, 8, 2);
            VerifyFieldMeta(qrs6f, 2, "pv", 16, 8, 2);
            VerifyFieldMeta(qrs6f, 3, "vt", 4, 4, 1);
            VerifyFieldMeta(qrs6f, 4, "tn", 10, 0, 2);
            Assert.True(BoolOf(Get(qrs6, "EOF")));
            Assert.Null(Method(qrs6, "Close").Failure);

            // Calls 140-154: overflow and non-numeric strings fail 3421 from DAO.Parameter and preserve VT_NULL.
            foreach (string bad in new[] { "9223372036854775808", "-9223372036854775809", "abc" })
            {
                Failure? f = Put(qp, "Value", bad).Failure;
                Assert.Equal(3421, f?.Number);
                Assert.Equal("DAO.Parameter", f?.Source);
                Assert.Equal("Data type conversion error.", f?.Description);
                Assert.False(f?.PublishesErrorInfo);
                Assert.Equal((ushort)VarType.Null, ReadVariant(Get(qp, "Value")).Vt);
            }

            // Calls 158-179: QBiRange (BETWEEN pLo AND pHi) opens empty snapshot with bound metadata (ID, B).
            DefinitionCollection rprs = Recover<DefinitionCollection>(Get(qmr, "Parameters"));
            ParameterObject rlo = Recover<ParameterObject>(Get(rprs, "Item", "pLo"));
            ParameterObject rhi = Recover<ParameterObject>(Get(rprs, "Item", "pHi"));
            Assert.Null(Put(rlo, "Value", 2147483647).Failure);
            Assert.Null(Put(rhi, "Value", "9223372036854775807").Failure);
            SelectRecordsetObject rrs = Recover<SelectRecordsetObject>(Method(qmr, "OpenRecordset", DbOpenSnapshot));
            SelectFieldsObject rrsf = Recover<SelectFieldsObject>(Get(rrs, "Fields"));
            Assert.Equal(2, IntOf(Get(rrsf, "Count")));
            VerifyFieldMeta(rrsf, 0, "ID", 4, 4, 1);
            VerifyFieldMeta(rrsf, 1, "B", 16, 8, 2);
            Assert.True(BoolOf(Get(rrs, "EOF")));
            Assert.Null(Method(rrs, "Close").Failure);

            // Calls 184-200: QBiIns binds pid=99 and pv="9223372036854775806" (stored as VT_I8 9223372036854775806);
            // Execute(128) succeeds with RecordsAffected=1 and writes (99, 0) per ACE 16.0.20625.20044 (20a9cbf2ff.a2 #192-#225).
            DefinitionCollection iprs = Recover<DefinitionCollection>(Get(qins, "Parameters"));
            ParameterObject ipid = Recover<ParameterObject>(Get(iprs, "Item", "pid"));
            ParameterObject ipv = Recover<ParameterObject>(Get(iprs, "Item", "pv"));
            Assert.Null(Put(ipid, "Value", 99).Failure);
            Assert.Null(Put(ipv, "Value", "9223372036854775806").Failure);
            Assert.Equal(9223372036854775806L, LongOf(Get(ipv, "Value")));
            Assert.Null(Method(qins, "Execute", DbFailOnError).Failure);
            Assert.Equal(1, IntOf(Get(qins, "RecordsAffected")));
            Assert.Equal(9223372036854775806L, LongOf(Get(ipv, "Value")));
        }
        finally
        {
            Assert.Null(Method(db, "Close").Failure);
        }

        // Calls 216-229: reopen read-only and verify row ID=99 was persisted with B = VT_I8 0 (20a9cbf2ff.a2 #216-#228).
        DatabaseObject dbr7 = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, true));
        try
        {
            SelectRecordsetObject drs8 = Recover<SelectRecordsetObject>(Method(dbr7, "OpenRecordset", "SELECT ID, B FROM T WHERE ID = 99", DbOpenSnapshot));
            SelectFieldsObject drs8f = Recover<SelectFieldsObject>(Get(drs8, "Fields"));
            Assert.Equal(2, IntOf(Get(drs8f, "Count")));
            VerifyFieldMeta(drs8f, 0, "ID", 4, 4, 1);
            VerifyFieldMeta(drs8f, 1, "B", 16, 8, 2);
            Assert.False(BoolOf(Get(drs8, "EOF")));
            Assert.Equal(99, IntOf(Get(Recover<SelectFieldObject>(Get(drs8f, "Item", 0)), "Value")));
            Assert.Equal(0L, LongOf(Get(Recover<SelectFieldObject>(Get(drs8f, "Item", 1)), "Value")));
            Assert.Null(Method(drs8, "MoveNext").Failure);
            Assert.True(BoolOf(Get(drs8, "EOF")));
            Assert.Null(Method(drs8, "Close").Failure);
        }
        finally
        {
            Assert.Null(Method(dbr7, "Close").Failure);
        }
    }

    [Fact]
    public void Replay_dt2_params_dao_querydef_accdb_matches_28265f92f3()
    {
        // Replays evidence/r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb (28265f92f3.a2 calls 7-236).
        string path = Path.Combine(_dir, "dt2-params-dao.accdb");
        DBEngineObject eng = CreateEngine();
        DatabaseObject created = Recover<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(created, "Close").Failure);

        DatabaseObject db0 = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Assert.Null(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, D DATETIME2)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (1, '0001-01-01 00:00:00.0000000')", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (2, '1899-12-30 00:00:00.0000000')", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (3, '2026-03-05 13:45:01.1234567')", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (4, '2026-03-05 13:45:01.1234568')", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (5, '9999-12-31 23:59:59.9999999')", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (6, Null)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Close").Failure);

        DatabaseObject db = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        try
        {
            QueryDefObject qsel = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QDtSel", "PARAMETERS p DateTime2; SELECT ID, D, p AS pv, VarType(p) AS vt, TypeName(p) AS tn FROM T WHERE D = p ORDER BY ID;"));

            // Call 25: DateTimeExtended fails 3139 from DAO.QueryDefs.
            Failure? extFail = Method(db, "CreateQueryDef", "QDtExt", "PARAMETERS p DateTimeExtended; SELECT ID, D FROM T WHERE D = p;").Failure;
            Assert.Equal(3139, extFail?.Number);
            Assert.Equal("DAO.QueryDefs", extFail?.Source);
            Assert.Equal("Syntax error in PARAMETER clause.", extFail?.Description);

            QueryDefObject qmr = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QDtRange", "PARAMETERS pLo DateTime2, pHi DateTime2; SELECT ID, D FROM T WHERE D BETWEEN pLo AND pHi ORDER BY ID;"));
            QueryDefObject qins = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QDtIns", "PARAMETERS pid Long, pv DateTime2; INSERT INTO T (ID, D) VALUES (pid, pv);"));
            QueryDefObject qdt = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QDtOld", "PARAMETERS p DateTime; SELECT ID, D FROM T WHERE D = p ORDER BY ID;"));

            // QDtSel (calls 46-141)
            DefinitionCollection qps = Recover<DefinitionCollection>(Get(qsel, "Parameters"));
            Assert.Equal(1, IntOf(Get(qps, "Count")));
            ParameterObject qp = Recover<ParameterObject>(Get(qps, "Item", "p"));
            Assert.Equal("p", TextOf(Get(qp, "Name")));
            Assert.Equal(20, IntOf(Get(qp, "Type")));
            Assert.Equal(1, IntOf(Get(qp, "Direction")));

            foreach (string dtStr in new[] { "0001-01-01 00:00:00.0000000", "2026-03-05 13:45:01.1234567", "9999-12-31 23:59:59.9999999" })
            {
                Failure? f = Put(qp, "Value", dtStr).Failure;
                Assert.Equal(3421, f?.Number);
                Assert.Equal("DAO.Parameter", f?.Source);
                Assert.Equal((ushort)VarType.Empty, ReadVariant(Get(qp, "Value")).Vt);
                Failure? openFail = Method(qsel, "OpenRecordset", DbOpenSnapshot).Failure;
                Assert.Equal(3061, openFail?.Number);
                Assert.Equal("DAO.Database", openFail?.Source);
                Assert.Equal("Too few parameters. Expected 1.", openFail?.Description);
            }

            // Calls 100-105: VT_DATE 0 coerces to VT_DECIMAL 0 and still fails 3061 at OpenRecordset.
            Assert.Null(Put(qp, "Value", DateTime.FromOADate(0.0)).Failure);
            NativeVariant dec0 = ReadVariant(Get(qp, "Value"));
            Assert.Equal((ushort)VarType.Decimal, dec0.Vt);
            Assert.Equal(0u, (uint)dec0.Int64);
            Failure? decOpenFail = Method(qsel, "OpenRecordset", DbOpenSnapshot).Failure;
            Assert.Equal(3061, decOpenFail?.Number);
            Assert.Equal("DAO.Database", decOpenFail?.Source);

            // Calls 116-121: VT_NULL stays VT_NULL and fails 3464 from DAO.Database.
            Assert.Null(Put(qp, "Value", DBNull.Value).Failure);
            Assert.Equal((ushort)VarType.Null, ReadVariant(Get(qp, "Value")).Vt);
            Failure? nullOpenFail = Method(qsel, "OpenRecordset", DbOpenSnapshot).Failure;
            Assert.Equal(3464, nullOpenFail?.Number);
            Assert.Equal("DAO.Database", nullOpenFail?.Source);
            Assert.Equal("Data type mismatch in criteria expression.", nullOpenFail?.Description);

            // Calls 132-141: invalid strings fail 3421 and keep VT_NULL.
            Assert.Equal(3421, Put(qp, "Value", "not-a-date").Failure?.Number);
            Assert.Equal((ushort)VarType.Null, ReadVariant(Get(qp, "Value")).Vt);
            Assert.Equal(3421, Put(qp, "Value", "0000-01-01 00:00:00").Failure?.Number);
            Assert.Equal((ushort)VarType.Null, ReadVariant(Get(qp, "Value")).Vt);

            // Calls 145-156: QDtRange -> 3421 on both puts, 3061 "Expected 2." from DAO.Database.
            DefinitionCollection rprs = Recover<DefinitionCollection>(Get(qmr, "Parameters"));
            Assert.Equal(3421, Put(Recover<ParameterObject>(Get(rprs, "Item", "pLo")), "Value", "1899-12-30 00:00:00.0000000").Failure?.Number);
            Assert.Equal(3421, Put(Recover<ParameterObject>(Get(rprs, "Item", "pHi")), "Value", "2026-03-05 13:45:01.1234567").Failure?.Number);
            Failure? rangeFail = Method(qmr, "OpenRecordset", DbOpenSnapshot).Failure;
            Assert.Equal(3061, rangeFail?.Number);
            Assert.Equal("DAO.Database", rangeFail?.Source);
            Assert.Equal("Too few parameters. Expected 2.", rangeFail?.Description);

            // Calls 171-180: QDtIns -> pid=99 ok, pv=3421, Execute(128) -> 3061 "Expected 2." from DAO.QueryDef, RecordsAffected=0.
            DefinitionCollection iprs = Recover<DefinitionCollection>(Get(qins, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(iprs, "Item", "pid")), "Value", 99).Failure);
            Assert.Equal(3421, Put(Recover<ParameterObject>(Get(iprs, "Item", "pv")), "Value", "2026-03-05 13:45:01.9876543").Failure?.Number);
            Failure? insFail = Method(qins, "Execute", DbFailOnError).Failure;
            Assert.Equal(3061, insFail?.Number);
            Assert.Equal("DAO.QueryDef", insFail?.Source);
            Assert.Equal("Too few parameters. Expected 2.", insFail?.Description);
            Assert.Equal(0, IntOf(Get(qins, "RecordsAffected")));

            // Calls 188-203: QDtOld (PARAMETERS p DateTime) matches ID=2, D="12/30/1899 00:00:00.0000000".
            DefinitionCollection oprs = Recover<DefinitionCollection>(Get(qdt, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(oprs, "Item", "p")), "Value", DateTime.FromOADate(0.0)).Failure);
            SelectRecordsetObject ors = Recover<SelectRecordsetObject>(Method(qdt, "OpenRecordset", DbOpenSnapshot));
            SelectFieldsObject orsf = Recover<SelectFieldsObject>(Get(ors, "Fields"));
            Assert.Equal(2, IntOf(Get(orsf, "Count")));
            VerifyFieldMeta(orsf, 0, "ID", 4, 4, 1);
            VerifyFieldMeta(orsf, 1, "D", 26, 42, 1);
            Assert.False(BoolOf(Get(ors, "EOF")));
            Assert.Equal(2, IntOf(Get(Recover<SelectFieldObject>(Get(orsf, "Item", 0)), "Value")));
            Assert.Equal("12/30/1899 00:00:00.0000000", TextOf(Get(Recover<SelectFieldObject>(Get(orsf, "Item", 1)), "Value")));
            Assert.Null(Method(ors, "MoveNext").Failure);
            Assert.True(BoolOf(Get(ors, "EOF")));
            Assert.Null(Method(ors, "Close").Failure);
        }
        finally
        {
            Assert.Null(Method(db, "Close").Failure);
        }
    }

    [Theory]
    [InlineData(DbVersion120, ".accdb", 5)]
    [InlineData(DbVersion40, ".mdb", 4)]
    public void Replay_held_tabledefs_dao_mutations_preserves_COM_identity_across_Append_Rename_Refresh(
        int dbVersion,
        string ext,
        int baseSystemTableCount)
    {
        // Replays evidence/r-q49-dt2-draftprops/held-tabledefs-dao-mutations-accdb (546194ac37.a2 calls 7-141) and
        // evidence/r-q49-dt2-draftprops/held-tabledefs-dao-mutations-mdb (48a1866035.a2 calls 7-141):
        // - TableDefs returns the same COM identity while held (calls 7-8, 77).
        // - T1 appended and released (call 21) -> Item("T1") creates a fresh wrapper (call 27), preserved across
        //   ordinal Item and Refresh (calls 35, 38), then invalidated (3420) on Delete (calls 47, 61, 72).
        // - T2 appended while td2 stays held (calls 78-84) -> tds.Item("T2") returns the EXACT SAME COM wrapper
        //   identity as td2 (call 94), preserved across t2h.Name = "T2Ren" (calls 102, 112) and tds.Refresh()
        //   (calls 117, 124); once all refs to td2 are released, a subsequent Item("T2Ren") creates a fresh wrapper.
        string path = Path.Combine(_dir, $"held-tdefs{ext}");
        DBEngineObject eng = CreateEngine();
        DatabaseObject created = Recover<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, dbVersion));
        Assert.Null(Method(created, "Close").Failure);

        DatabaseObject db = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        try
        {
            (DefinitionCollection tds, nint tdsPtr) = Take<DefinitionCollection>(Get(db, "TableDefs"));
            (DefinitionCollection tdsCheck, nint tdsCheckPtr) = Take<DefinitionCollection>(Get(db, "TableDefs"));
            Assert.Equal(tdsPtr, tdsCheckPtr);
            Assert.True(ReferenceEquals(tds, tdsCheck));
            Marshal.Release(tdsCheckPtr);

            Assert.Equal(baseSystemTableCount, IntOf(Get(tds, "Count")));

            // Calls 11-21: create T1, append to tds, and release td1 completely before Item("T1").
            (NewTableDefObject td1, nint td1Ptr) = Take<NewTableDefObject>(Method(db, "CreateTableDef", "T1"));
            (NewFieldObject f1, nint f1Ptr) = Take<NewFieldObject>(Method(td1, "CreateField", "ID", 4));
            (NewFieldsObject fs1, nint fs1Ptr) = Take<NewFieldsObject>(Get(td1, "Fields"));
            Assert.Null(Method(fs1, "Append", new DispatchArg(f1Ptr)).Failure);
            Marshal.Release(f1Ptr);
            Marshal.Release(fs1Ptr);
            Assert.Null(Method(tds, "Append", new DispatchArg(td1Ptr)).Failure);
            Marshal.Release(td1Ptr);

            // Calls 26-46: T1 released -> Item("T1") returns fresh wrapper, kept across ordinal Item and Refresh.
            Assert.Equal(baseSystemTableCount + 1, IntOf(Get(tds, "Count")));
            (DispatchObject t1b, nint t1bPtr) = Take<DispatchObject>(Get(tds, "Item", "T1"));
            Assert.Equal("T1", TextOf(Get(t1b, "Name")));

            (DispatchObject t1ByIdx, nint t1ByIdxPtr) = Take<DispatchObject>(Get(tds, "Item", baseSystemTableCount));
            Assert.Equal(t1bPtr, t1ByIdxPtr);
            Assert.True(ReferenceEquals(t1b, t1ByIdx));
            Marshal.Release(t1ByIdxPtr);

            Assert.Null(Method(tds, "Refresh").Failure);
            Assert.Equal(baseSystemTableCount + 1, IntOf(Get(tds, "Count")));
            (DispatchObject t1a, nint t1aPtr) = Take<DispatchObject>(Get(tds, "Item", "T1"));
            Assert.Equal(t1bPtr, t1aPtr);
            Assert.True(ReferenceEquals(t1b, t1a));
            Assert.Equal("T1", TextOf(Get(t1a, "Name")));
            Marshal.Release(t1aPtr);

            // Calls 47-76: Delete("T1") removes T1 immediately (3265) and invalidates held t1b (3420), even after Refresh.
            Assert.Null(Method(tds, "Delete", "T1").Failure);
            Assert.Equal(baseSystemTableCount, IntOf(Get(tds, "Count")));
            Failure? itemT1Fail = Get(tds, "Item", "T1").Failure;
            Assert.Equal(3265, itemT1Fail?.Number);
            Assert.Equal("DAO.TableDefs", itemT1Fail?.Source);
            Failure? nameT1Fail = Get(t1b, "Name").Failure;
            Assert.Equal(3420, nameT1Fail?.Number);
            Assert.Equal("DAO.TableDef", nameT1Fail?.Source);

            Assert.Null(Method(tds, "Refresh").Failure);
            Assert.Equal(baseSystemTableCount, IntOf(Get(tds, "Count")));
            Assert.Equal(3265, Get(tds, "Item", "T1").Failure?.Number);
            Assert.Equal(3420, Get(t1b, "Name").Failure?.Number);
            Marshal.Release(t1bPtr);

            // Calls 77-88: create T2, append via second TableDefs fetch (same identity), and KEEP td2 held.
            (DefinitionCollection tds2, nint tds2Ptr) = Take<DefinitionCollection>(Get(db, "TableDefs"));
            Assert.Equal(tdsPtr, tds2Ptr);
            (NewTableDefObject td2, nint td2Ptr) = Take<NewTableDefObject>(Method(db, "CreateTableDef", "T2"));
            (NewFieldObject f2, nint f2Ptr) = Take<NewFieldObject>(Method(td2, "CreateField", "ID", 4));
            (NewFieldsObject fs2, nint fs2Ptr) = Take<NewFieldsObject>(Get(td2, "Fields"));
            Assert.Null(Method(fs2, "Append", new DispatchArg(f2Ptr)).Failure);
            Marshal.Release(f2Ptr);
            Marshal.Release(fs2Ptr);
            Assert.Null(Method(tds2, "Append", new DispatchArg(td2Ptr)).Failure);
            Marshal.Release(tds2Ptr);

            // Call 93-98: tds.Item("T2") MUST return the exact same COM identity as held td2!
            Assert.Equal(baseSystemTableCount + 1, IntOf(Get(tds, "Count")));
            (DispatchObject t2h, nint t2hPtr) = Take<DispatchObject>(Get(tds, "Item", "T2"));
            Assert.Equal(td2Ptr, t2hPtr);
            Assert.True(ReferenceEquals(td2, t2h));
            Assert.Equal("T2", TextOf(Get(t2h, "Name")));

            // Calls 102-116: rename T2 -> T2Ren via t2h; old name 3265, new name returns SAME COM identity, and C# Name reflects rename!
            Assert.Null(Put(t2h, "Name", "T2Ren").Failure);
            Assert.Equal("T2Ren", td2.Name);
            Assert.Equal(baseSystemTableCount + 1, IntOf(Get(tds, "Count")));
            Assert.Equal(3265, Get(tds, "Item", "T2").Failure?.Number);
            (DispatchObject t2new, nint t2newPtr) = Take<DispatchObject>(Get(tds, "Item", "T2Ren"));
            Assert.Equal(td2Ptr, t2newPtr);
            Assert.True(ReferenceEquals(td2, t2new));
            Marshal.Release(t2newPtr);

            // Gate 4 Finding #1 guardrail: re-appending a live attached TableDef (even after rename) fails 3010
            // using the renamed name without creating a duplicate table or leaking the attached TableDefObject.
            Failure? reappendFail = Method(tds, "Append", new DispatchArg(t2hPtr)).Failure;
            Assert.Equal(3010, reappendFail?.Number);
            Assert.Equal("DAO.TableDefs", reappendFail?.Source);
            Assert.Equal(baseSystemTableCount + 1, IntOf(Get(tds, "Count")));

            // Calls 117-128: tds.Refresh() preserves exact COM identity under "T2Ren".
            Assert.Null(Method(tds, "Refresh").Failure);
            Assert.Equal(baseSystemTableCount + 1, IntOf(Get(tds, "Count")));
            Assert.Equal(3265, Get(tds, "Item", "T2").Failure?.Number);
            (DispatchObject t2new2, nint t2new2Ptr) = Take<DispatchObject>(Get(tds, "Item", "T2Ren"));
            Assert.Equal(td2Ptr, t2new2Ptr);
            Assert.True(ReferenceEquals(td2, t2new2));

            // Calls 128-130: release all three references to td2; next Item("T2Ren") creates a fresh TableDefObject wrapper.
            Marshal.Release(t2new2Ptr);
            Marshal.Release(t2hPtr);
            Marshal.Release(td2Ptr);

            (TableDefObject t2Fresh, nint t2FreshPtr) = Take<TableDefObject>(Get(tds, "Item", "T2Ren"));
            Assert.Equal("T2Ren", TextOf(Get(t2Fresh, "Name")));
            Marshal.Release(t2FreshPtr);
            Marshal.Release(tdsPtr);
        }
        finally
        {
            Assert.Null(Method(db, "Close").Failure);
        }
    }

    [Fact]
    public void Negative_boundaries_BigInt_parameter_SELECT_refuses_every_unrecorded_neighbour_by_name()
    {
        // Review #12 negative-boundary verification: only saved ACCDB DAO QueryDef.OpenRecordset(dbOpenSnapshot, 0)
        // on the 3 recorded shapes (QBiProj, QBi/QBiSel, QBiRange) is admitted; every unrecorded neighbour refuses
        // with NotModelled.BigIntParameterExecution.
        string path = Path.Combine(_dir, "bi-neg.accdb");
        DBEngineObject eng = CreateEngine();
        DatabaseObject created = Recover<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(created, "Close").Failure);

        DatabaseObject db = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        try
        {
            Assert.Null(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B BIGINT)", DbFailOnError).Failure);
            Assert.Null(Method(db, "Execute", "INSERT INTO T VALUES (1, 0)", DbFailOnError).Failure);
            Assert.Null(Method(db, "Execute", "INSERT INTO T VALUES (2, 100)", DbFailOnError).Failure);

            // Linked backend table prepared before CreateQueryDef so no deferred QueryDef commit is pending.
            string backendPath = Path.Combine(_dir, "bi-neg-backend.accdb");
            DatabaseObject beCreated = Recover<DatabaseObject>(Method(eng, "CreateDatabase", backendPath, DbLangGeneral, DbVersion120));
            Assert.Null(Method(beCreated, "Execute", "CREATE TABLE TB (ID LONG CONSTRAINT PK_TB PRIMARY KEY, B BIGINT)", DbFailOnError).Failure);
            Assert.Null(Method(beCreated, "Execute", "INSERT INTO TB VALUES (1, 0)", DbFailOnError).Failure);
            Assert.Null(Method(beCreated, "Close").Failure);

            (NewTableDefObject lk, nint lkPtr) = Take<NewTableDefObject>(Method(db, "CreateTableDef", "TLk"));
            Assert.Null(Put(lk, "Connect", ";DATABASE=" + backendPath).Failure);
            Assert.Null(Put(lk, "SourceTableName", "TB").Failure);
            DefinitionCollection tds = Recover<DefinitionCollection>(Get(db, "TableDefs"));
            Assert.Null(Method(tds, "Append", new DispatchArg(lkPtr)).Failure);
            Marshal.Release(lkPtr);

            // 1. Temporary QueryDef (not saved) stays refused.
            QueryDefObject qTemp = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "", "PARAMETERS p BigInt; SELECT ID, B FROM T WHERE B = p ORDER BY ID;"));
            Assert.Null(Put(Recover<ParameterObject>(Get(Recover<DefinitionCollection>(Get(qTemp, "Parameters")), "Item", "p")), "Value", 100).Failure);
            AssertRefusedBigInt(Method(qTemp, "OpenRecordset", DbOpenSnapshot));

            // 2. Non-Snapshot cursor types (Dynaset, ForwardOnly, omitted) and non-zero Options (dbReadOnly) stay refused.
            QueryDefObject qSavedEq = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QEq", "PARAMETERS p BigInt; SELECT ID, B, p AS pv FROM T WHERE B = p ORDER BY ID;"));
            ParameterObject pEq = Recover<ParameterObject>(Get(Recover<DefinitionCollection>(Get(qSavedEq, "Parameters")), "Item", "p"));
            Assert.Null(Put(pEq, "Value", 100).Failure);
            AssertRefusedBigInt(Method(qSavedEq, "OpenRecordset", DbOpenDynaset));
            AssertRefusedBigInt(Method(qSavedEq, "OpenRecordset", DbOpenForwardOnly));
            AssertRefusedBigInt(Method(qSavedEq, "OpenRecordset"));
            AssertRefusedBigInt(Method(qSavedEq, "OpenRecordset", DbOpenSnapshot, DbReadOnly));

            // 3. WHERE-less QBiProj with VT_NULL stays refused.
            QueryDefObject qProj = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QProj", "PARAMETERS p BigInt; SELECT ID, B, p AS pv FROM T ORDER BY ID;"));
            ParameterObject pProj = Recover<ParameterObject>(Get(Recover<DefinitionCollection>(Get(qProj, "Parameters")), "Item", "p"));
            Assert.Null(Put(pProj, "Value", DBNull.Value).Failure);
            AssertRefusedBigInt(Method(qProj, "OpenRecordset", DbOpenSnapshot));

            // 4. Non-BigInt column in WHERE, reversed equality, non-equality, compound WHERE, unrecorded expression, ORDER BY p.
            (string Name, string Sql)[] refusedSingleParamQueries =
            [
                ("QNonBiCol", "PARAMETERS p BigInt; SELECT ID, B FROM T WHERE ID = p ORDER BY ID;"),
                ("QRevEq", "PARAMETERS p BigInt; SELECT ID, B FROM T WHERE p = B ORDER BY ID;"),
                ("QGt", "PARAMETERS p BigInt; SELECT ID, B FROM T WHERE B > p ORDER BY ID;"),
                ("QAnd", "PARAMETERS p BigInt; SELECT ID, B FROM T WHERE B = p AND ID > 0 ORDER BY ID;"),
                ("QArithProj", "PARAMETERS p BigInt; SELECT ID, B, p + 1 AS pv FROM T WHERE B = p ORDER BY ID;"),
                ("QDistinct", "PARAMETERS p BigInt; SELECT DISTINCT ID, B FROM T WHERE B = p ORDER BY ID;"),
                ("QTop", "PARAMETERS p BigInt; SELECT TOP 1 ID, B FROM T WHERE B = p ORDER BY ID;"),
                ("QOrderParam", "PARAMETERS p BigInt; SELECT ID, B FROM T WHERE B = p ORDER BY p;"),
                ("QUnusedParam", "PARAMETERS p BigInt; SELECT ID, B FROM T ORDER BY ID;"),
            ];
            foreach ((string qName, string sql) in refusedSingleParamQueries)
            {
                QueryDefObject q = Recover<QueryDefObject>(Method(db, "CreateQueryDef", qName, sql));
                ParameterObject p = Recover<ParameterObject>(Get(Recover<DefinitionCollection>(Get(q, "Parameters")), "Item", "p"));
                Assert.Null(Put(p, "Value", 100).Failure);
                AssertRefusedBigInt(Method(q, "OpenRecordset", DbOpenSnapshot));
            }

            // 5. Mixed BigInt + non-BigInt parameter SELECT stays refused.
            QueryDefObject qMix = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QMix", "PARAMETERS p BigInt, q Long; SELECT ID, B FROM T WHERE B = p ORDER BY ID;"));
            DefinitionCollection mixPs = Recover<DefinitionCollection>(Get(qMix, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(mixPs, "Item", "p")), "Value", 100).Failure);
            Assert.Null(Put(Recover<ParameterObject>(Get(mixPs, "Item", "q")), "Value", 1).Failure);
            AssertRefusedBigInt(Method(qMix, "OpenRecordset", DbOpenSnapshot));

            // 6. QBiRange neighbours: unrecorded positive range (1, 10), non-positive (0, 0), inverted (10, 5), Null bound, NOT BETWEEN, projected param.
            QueryDefObject qRange = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QRange", "PARAMETERS pLo BigInt, pHi BigInt; SELECT ID, B FROM T WHERE B BETWEEN pLo AND pHi ORDER BY ID;"));
            DefinitionCollection rPs = Recover<DefinitionCollection>(Get(qRange, "Parameters"));
            ParameterObject pLo = Recover<ParameterObject>(Get(rPs, "Item", "pLo"));
            ParameterObject pHi = Recover<ParameterObject>(Get(rPs, "Item", "pHi"));

            Assert.Null(Put(pLo, "Value", 1).Failure);
            Assert.Null(Put(pHi, "Value", 10).Failure);
            AssertRefusedBigInt(Method(qRange, "OpenRecordset", DbOpenSnapshot));

            Assert.Null(Put(pLo, "Value", 0).Failure);
            Assert.Null(Put(pHi, "Value", 0).Failure);
            AssertRefusedBigInt(Method(qRange, "OpenRecordset", DbOpenSnapshot));

            Assert.Null(Put(pLo, "Value", 10).Failure);
            Assert.Null(Put(pHi, "Value", 5).Failure);
            AssertRefusedBigInt(Method(qRange, "OpenRecordset", DbOpenSnapshot));

            Assert.Null(Put(pLo, "Value", DBNull.Value).Failure);
            Assert.Null(Put(pHi, "Value", 100).Failure);
            AssertRefusedBigInt(Method(qRange, "OpenRecordset", DbOpenSnapshot));

            QueryDefObject qNotBw = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QNotBw", "PARAMETERS pLo BigInt, pHi BigInt; SELECT ID, B FROM T WHERE B NOT BETWEEN pLo AND pHi ORDER BY ID;"));
            DefinitionCollection nbPs = Recover<DefinitionCollection>(Get(qNotBw, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(nbPs, "Item", "pLo")), "Value", 2147483647).Failure);
            Assert.Null(Put(Recover<ParameterObject>(Get(nbPs, "Item", "pHi")), "Value", "9223372036854775807").Failure);
            AssertRefusedBigInt(Method(qNotBw, "OpenRecordset", DbOpenSnapshot));

            QueryDefObject qRangeProj = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QRangeProj", "PARAMETERS pLo BigInt, pHi BigInt; SELECT ID, B, pLo AS lo FROM T WHERE B BETWEEN pLo AND pHi ORDER BY ID;"));
            DefinitionCollection rpPs = Recover<DefinitionCollection>(Get(qRangeProj, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(rpPs, "Item", "pLo")), "Value", 2147483647).Failure);
            Assert.Null(Put(Recover<ParameterObject>(Get(rpPs, "Item", "pHi")), "Value", "9223372036854775807").Failure);
            AssertRefusedBigInt(Method(qRangeProj, "OpenRecordset", DbOpenSnapshot));

            // 7. Gate 4 Finding #3: linked table source stays refused.
            QueryDefObject qLk = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QLkBi", "PARAMETERS p BigInt; SELECT ID, B FROM TLk WHERE B = p ORDER BY ID;"));
            Assert.Null(Put(Recover<ParameterObject>(Get(Recover<DefinitionCollection>(Get(qLk, "Parameters")), "Item", "p")), "Value", 100).Failure);
            AssertRefusedBigInt(Method(qLk, "OpenRecordset", DbOpenSnapshot));

            // Close so deferred QueryDef catalog commits flush cleanly before reopening for BeginTrans & ReadOnly checks.
            Assert.Null(Method(db, "Close").Failure);

            // 8. Gate 4 Finding #3: non-zero BeginTrans depth stays refused.
            DatabaseObject dbTxn = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
            try
            {
                QueryDefObject qTxn = Recover<QueryDefObject>(Get(Recover<DefinitionCollection>(Get(dbTxn, "QueryDefs")), "Item", "QEq"));
                Assert.Null(Put(Recover<ParameterObject>(Get(Recover<DefinitionCollection>(Get(qTxn, "Parameters")), "Item", "p")), "Value", 100).Failure);
                WorkspaceObject ws = Recover<WorkspaceObject>(Get(Recover<WorkspacesObject>(Get(eng, "Workspaces")), "Item", 0));
                Assert.Null(Method(ws, "BeginTrans").Failure);
                try
                {
                    AssertRefusedBigInt(Method(qTxn, "OpenRecordset", DbOpenSnapshot));
                }
                finally
                {
                    Assert.Null(Method(ws, "Rollback").Failure);
                }
            }
            finally
            {
                Assert.Null(Method(dbTxn, "Close").Failure);
            }

            // 9. Gate 4 Finding #3: ReadOnly Database stays refused.
            DatabaseObject dbRo = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, true));
            try
            {
                QueryDefObject qRo = Recover<QueryDefObject>(Get(Recover<DefinitionCollection>(Get(dbRo, "QueryDefs")), "Item", "QEq"));
                Assert.Null(Put(Recover<ParameterObject>(Get(Recover<DefinitionCollection>(Get(qRo, "Parameters")), "Item", "p")), "Value", 100).Failure);
                AssertRefusedBigInt(Method(qRo, "OpenRecordset", DbOpenSnapshot));
            }
            finally
            {
                Assert.Null(Method(dbRo, "Close").Failure);
            }
        }
        finally
        {
            if (!db.Closed)
            {
                Assert.Null(Method(db, "Close").Failure);
            }
        }
    }

    private static void AssertRefusedBigInt(CallResult result)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith("NotModelled.BigIntParameterExecution", result.Failure.Description);
    }
}
