using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 134 managed COM DAO tests for <c>evidence/r-q79-ready-gate/querydef-bigint-dt2-sql-readback</c>
/// (<c>121853796c.a1</c>; <c>R-CAT-1</c>, <c>R-SQL-3</c>): saved <c>PARAMETERS p BigInt</c> and
/// <c>PARAMETERS p DateTime2</c> QueryDef <c>SQL</c> readback after close/reopen, <c>Parameter.Type</c> (<c>19</c>/<c>20</c>),
/// <c>Parameter.Value</c> put/get (including <c>VT_I4 -> VT_DECIMAL</c> on <c>DateTime2</c> followed by <c>3061</c> at
/// <c>OpenRecordset</c>), and ACE 16's zero-evaluation contract on saved <c>BigInt</c> snapshot execution (<c>QBi</c> /
/// <c>QBiProj</c> calls 45–64).
/// </summary>
public sealed unsafe class Wave134QueryDefBigIntDateTime2Tests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int DbOpenSnapshot = 4;

    private static long s_nextHost = 0xDA0_1340;
    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w134-q79-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly EngineState _engine = new(new HostBinding(checked((nuint)Interlocked.Increment(ref s_nextHost)), Standalone: true, 0, 0, 0, 0, 0));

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
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case int i: v->Vt = (ushort)VarType.I4; v->Int64 = (uint)i; break;
            case long l: v->Vt = (ushort)VarType.I8; v->Int64 = l; break;
            case double d: v->Vt = (ushort)VarType.R8; v->Double = d; break;
            case bool b: v->Vt = (ushort)VarType.Bool; v->Int64 = b ? 0xFFFF : 0; break;
            case string text: v->Vt = (ushort)VarType.Bstr; v->Pointer = Marshal.StringToBSTR(text); break;
            case DBNull: v->Vt = (ushort)VarType.Null; break;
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

    [Fact]
    public void Saved_QueryDef_BigInt_and_DateTime2_SQL_readback_and_Parameter_contract_matches_121853796c()
    {
        // Replays evidence/r-q79-ready-gate/querydef-bigint-dt2-sql-readback (121853796c.a1 calls 7-88):
        // Create table T + saved QueryDefs QBi, QBiProj, QDt -> Close -> Reopen -> verify TableDef Field.Type,
        // QueryDef.SQL readback, Parameter.Name/Type/Value, and execution/refusal contracts.
        string path = Path.Combine(_dir, "q79-readback.accdb");
        DBEngineObject eng = CreateEngine();
        DatabaseObject created = Recover<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(created, "Close").Failure);

        DatabaseObject db = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Assert.Null(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B BIGINT, D DATETIME2)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO T (ID, B, D) VALUES (1, 5000000000, '2026-06-15 12:34:56.1234567')", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO T (ID, B, D) VALUES (2, 42, '2026-06-15 00:00:00.0000000')", DbFailOnError).Failure);

        QueryDefObject q1 = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QBi", "PARAMETERS p BigInt; SELECT ID, B, p AS pv FROM T WHERE B = p ORDER BY ID;"));
        QueryDefObject q1p = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QBiProj", "PARAMETERS p BigInt; SELECT ID, B, p AS pv FROM T ORDER BY ID;"));
        QueryDefObject q2 = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QDt", "PARAMETERS p DateTime2; SELECT ID, D, p AS pv FROM T WHERE D = p ORDER BY ID;"));
        Assert.Null(Method(q1, "Close").Failure);
        Assert.Null(Method(q1p, "Close").Failure);
        Assert.Null(Method(q2, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);

        // Reopen database so QueryDef.SQL renders from persisted MSysQueries rows (not session _savedSqlOverride).
        DatabaseObject db2 = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        try
        {
            // Calls 23-29: TableDef field types (B -> 16 dbBigInt, D -> 26 dbDateTimeExtended).
            DefinitionCollection tds = Recover<DefinitionCollection>(Get(db2, "TableDefs"));
            TableDefObject td = Recover<TableDefObject>(Get(tds, "Item", "T"));
            DefinitionCollection tdf = Recover<DefinitionCollection>(Get(td, "Fields"));
            Assert.Equal(16, IntOf(Get(Recover<DefinitionFieldObject>(Get(tdf, "Item", "B")), "Type")));
            Assert.Equal(26, IntOf(Get(Recover<DefinitionFieldObject>(Get(tdf, "Item", "D")), "Type")));

            // Calls 35-51: Saved QBi (PARAMETERS p BigInt;).
            DefinitionCollection qds = Recover<DefinitionCollection>(Get(db2, "QueryDefs"));
            QueryDefObject qbi = Recover<QueryDefObject>(Get(qds, "Item", "QBi"));
            Assert.Equal(
                "PARAMETERS p BigInt;\r\nSELECT ID, B, p AS pv\r\nFROM T\r\nWHERE B = p\r\nORDER BY ID;\r\n",
                TextOf(Get(qbi, "SQL")));

            DefinitionCollection qbip = Recover<DefinitionCollection>(Get(qbi, "Parameters"));
            Assert.Equal(1, IntOf(Get(qbip, "Count")));
            ParameterObject pb0 = Recover<ParameterObject>(Get(qbip, "Item", 0));
            Assert.Equal("p", TextOf(Get(pb0, "Name")));
            Assert.Equal(19, IntOf(Get(pb0, "Type")));

            // Calls 43-47: BSTR "5000000000" coerces to VT_I8 5000000000; OpenRecordset(4) evaluates p as VT_I8 0 -> EOF=-1.
            Assert.Null(Put(pb0, "Value", "5000000000").Failure);
            Assert.Equal(5000000000L, LongOf(Get(pb0, "Value")));
            SelectRecordsetObject rsb1 = Recover<SelectRecordsetObject>(Method(qbi, "OpenRecordset", DbOpenSnapshot));
            Assert.True(BoolOf(Get(rsb1, "EOF")));
            Assert.Null(Method(rsb1, "Close").Failure);

            // Calls 49-53: VT_I4 42 coerces to VT_I8 42; OpenRecordset(4) evaluates p as VT_I8 0 -> EOF=-1.
            Assert.Null(Put(pb0, "Value", 42).Failure);
            Assert.Equal(42L, LongOf(Get(pb0, "Value")));
            SelectRecordsetObject rsb2 = Recover<SelectRecordsetObject>(Method(qbi, "OpenRecordset", DbOpenSnapshot));
            Assert.True(BoolOf(Get(rsb2, "EOF")));
            Assert.Null(Method(rsb2, "Close").Failure);

            // Calls 58-64: Saved QBiProj opens 2 rows with pv = VT_I8 0 (Type 16, Size 8).
            QueryDefObject qbipr = Recover<QueryDefObject>(Get(qds, "Item", "QBiProj"));
            DefinitionCollection qprp = Recover<DefinitionCollection>(Get(qbipr, "Parameters"));
            ParameterObject ppr0 = Recover<ParameterObject>(Get(qprp, "Item", 0));
            Assert.Equal(19, IntOf(Get(ppr0, "Type")));
            Assert.Null(Put(ppr0, "Value", "5000000000").Failure);
            Assert.Equal(5000000000L, LongOf(Get(ppr0, "Value")));
            SelectRecordsetObject rspr = Recover<SelectRecordsetObject>(Method(qbipr, "OpenRecordset", DbOpenSnapshot));
            SelectFieldsObject rsprf = Recover<SelectFieldsObject>(Get(rspr, "Fields"));
            Assert.Equal(3, IntOf(Get(rsprf, "Count")));
            Assert.False(BoolOf(Get(rspr, "EOF")));
            Assert.Equal(1, IntOf(Get(Recover<SelectFieldObject>(Get(rsprf, "Item", 0)), "Value")));
            Assert.Equal(5000000000L, LongOf(Get(Recover<SelectFieldObject>(Get(rsprf, "Item", 1)), "Value")));
            SelectFieldObject pv0 = Recover<SelectFieldObject>(Get(rsprf, "Item", 2));
            Assert.Equal(16, IntOf(Get(pv0, "Type")));
            Assert.Equal(8, IntOf(Get(pv0, "Size")));
            Assert.Equal(0L, LongOf(Get(pv0, "Value")));
            Assert.Null(Method(rspr, "MoveNext").Failure);
            Assert.False(BoolOf(Get(rspr, "EOF")));
            Assert.Equal(2, IntOf(Get(Recover<SelectFieldObject>(Get(rsprf, "Item", 0)), "Value")));
            Assert.Equal(42L, LongOf(Get(Recover<SelectFieldObject>(Get(rsprf, "Item", 1)), "Value")));
            Assert.Equal(0L, LongOf(Get(Recover<SelectFieldObject>(Get(rsprf, "Item", 2)), "Value")));
            Assert.Null(Method(rspr, "MoveNext").Failure);
            Assert.True(BoolOf(Get(rspr, "EOF")));
            Assert.Null(Method(rspr, "Close").Failure);

            // Calls 69-80: Saved QDt (PARAMETERS p DateTime2;).
            QueryDefObject qdt = Recover<QueryDefObject>(Get(qds, "Item", "QDt"));
            Assert.Equal(
                "PARAMETERS p DateTime2;\r\nSELECT ID, D, p AS pv\r\nFROM T\r\nWHERE D = p\r\nORDER BY ID;\r\n",
                TextOf(Get(qdt, "SQL")));

            DefinitionCollection qdtp = Recover<DefinitionCollection>(Get(qdt, "Parameters"));
            Assert.Equal(1, IntOf(Get(qdtp, "Count")));
            ParameterObject pd0 = Recover<ParameterObject>(Get(qdtp, "Item", 0));
            Assert.Equal("p", TextOf(Get(pd0, "Name")));
            Assert.Equal(20, IntOf(Get(pd0, "Type")));

            // Calls 76-77: BSTR puts fail DAO 3421 from DAO.Parameter without IErrorInfo.
            Failure? dtBstr1 = Put(pd0, "Value", "2026-06-15 12:34:56.1234567").Failure;
            Assert.Equal(3421, dtBstr1?.Number);
            Assert.Equal("DAO.Parameter", dtBstr1?.Source);
            Assert.False(dtBstr1?.PublishesErrorInfo);

            Failure? dtBstr2 = Put(pd0, "Value", "2026-06-15").Failure;
            Assert.Equal(3421, dtBstr2?.Number);
            Assert.Equal("DAO.Parameter", dtBstr2?.Source);

            // Calls 78-79: VT_I4 42 coerces to VT_DECIMAL 42 (scale 0, sign 0, hi32 0, mid32 0, lo32 42).
            Assert.Null(Put(pd0, "Value", 42).Failure);
            NativeVariant dtDec = ReadVariant(Get(pd0, "Value"));
            Assert.Equal((ushort)VarType.Decimal, dtDec.Vt);
            Assert.Equal((byte)0, (byte)(dtDec.Reserved1 & 0xFF)); // scale
            Assert.Equal((byte)0, (byte)(dtDec.Reserved1 >> 8));   // sign
            Assert.Equal(0u, (uint)dtDec.Reserved2 | ((uint)dtDec.Reserved3 << 16)); // hi32
            Assert.Equal(0u, (uint)((ulong)dtDec.Int64 >> 32));    // mid32
            Assert.Equal(42u, (uint)dtDec.Int64);                  // lo32

            // Call 80: OpenRecordset(4) fails 3061 "Too few parameters. Expected 1." from DAO.Database without IErrorInfo.
            Failure? dtOpenFail = Method(qdt, "OpenRecordset", DbOpenSnapshot).Failure;
            Assert.Equal(3061, dtOpenFail?.Number);
            Assert.Equal("DAO.Database", dtOpenFail?.Source);
            Assert.Equal("Too few parameters. Expected 1.", dtOpenFail?.Description);
            Assert.False(dtOpenFail?.PublishesErrorInfo);

            // Guardrail: a failing BSTR put (3421) preserves the prior VT_DECIMAL 42 value, and unrecorded scalar
            // types (e.g. VT_R8) on DateTime2 parameters stay refused with NotModelled.ParameterValue.
            Assert.Equal(3421, Put(pd0, "Value", "not-a-date").Failure?.Number);
            NativeVariant preserved = ReadVariant(Get(pd0, "Value"));
            Assert.Equal((ushort)VarType.Decimal, preserved.Vt);
            Assert.Equal(42u, (uint)preserved.Int64);

            Failure? dtR8Fail = Put(pd0, "Value", 42.5d).Failure;
            Assert.Equal(FailureKind.NotModelled, dtR8Fail?.Kind);
            Assert.StartsWith("NotModelled.ParameterValue", dtR8Fail?.Description);
        }
        finally
        {
            Assert.Null(Method(db2, "Close").Failure);
        }
    }
}
