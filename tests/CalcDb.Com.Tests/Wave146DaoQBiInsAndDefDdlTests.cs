using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 146 Track 1 managed COM DAO tests (<c>R-DAO-1</c>, <c>R-SQL-2</c>, <c>R-CAT-1</c>, <c>W-07/ddl-full-coverage</c>):
/// verifies saved ACCDB <c>QBiIns.Execute(128)</c> negative boundaries across routes, options, transactions, session modes,
/// statement kinds, and parameter values (<c>evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb</c>,
/// <c>20a9cbf2ff.a2</c> calls 184–230).
/// </summary>
public sealed unsafe class Wave146DaoQBiInsAndDefDdlTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;
    private const int DbOpenSnapshot = 4;

    private static long s_nextHost = 0xDA0_1460;
    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w146-t1-").FullName;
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
            case bool b: v->Vt = (ushort)VarType.Bool; v->Int64 = b ? 0xFFFF : 0; break;
            case string text: v->Vt = (ushort)VarType.Bstr; v->Pointer = Marshal.StringToBSTR(text); break;
            case DBNull: v->Vt = (ushort)VarType.Null; break;
            case DispatchArg arg: v->Vt = (ushort)VarType.Dispatch; v->Pointer = arg.Ptr; break;
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private (T Obj, nint Ptr) Take<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        nint p = result.OwnsScalar ? result.Scalar.Pointer : result.Value!.Pointer->Pointer;
        _held.Add(p);
        return (ComObject.Recover<T>(p), p);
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

    private string CreateBigIntFixture(DBEngineObject eng, string fileName)
    {
        string path = Path.Combine(_dir, fileName);
        DatabaseObject created = Recover<DatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(created, "Close").Failure);

        DatabaseObject db0 = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        Assert.Null(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B BIGINT)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Execute", "INSERT INTO T VALUES (1, 10)", DbFailOnError).Failure);
        Assert.Null(Method(db0, "Close").Failure);
        return path;
    }

    [Fact]
    public void QBiIns_dao_execute_preserves_parameter_value_and_refuses_unrecorded_neighbours()
    {
        DBEngineObject eng = CreateEngine();
        string path = CreateBigIntFixture(eng, "qbiins-boundaries.accdb");

        DatabaseObject db = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, false, false));
        try
        {
            const string insSql = "PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, pv);";
            QueryDefObject qins = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "QBiIns", insSql));
            QueryDefObject qtemp = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "", insSql));
            QueryDefObject qupdTemp = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "", "PARAMETERS pid Long, pv BigInt; UPDATE T SET B = pv WHERE ID = pid;"));
            QueryDefObject qdelTemp = Recover<QueryDefObject>(Method(db, "CreateQueryDef", "", "PARAMETERS pv BigInt; DELETE FROM T WHERE B = pv;"));

            // Saved UPDATE/DELETE with BigInt param are already refused at CreateQueryDef (unrecorded MSysQueries shape).
            Failure? savedUpdFail = Method(db, "CreateQueryDef", "QBiUpd", "PARAMETERS pid Long, pv BigInt; UPDATE T SET B = pv WHERE ID = pid;").Failure;
            Assert.Equal(FailureKind.NotModelled, savedUpdFail?.Kind);
            Assert.StartsWith("NotModelled.QueryDefParameterType", savedUpdFail?.Description);
            Failure? savedDelFail = Method(db, "CreateQueryDef", "QBiDel", "PARAMETERS pv BigInt; DELETE FROM T WHERE B = pv;").Failure;
            Assert.Equal(FailureKind.NotModelled, savedDelFail?.Kind);
            Assert.StartsWith("NotModelled.QueryDefParameterType", savedDelFail?.Description);

            // 1. Saved QBiIns.Execute(128) succeeds, writes (99, 0), keeps pv = 9223372036854775806.
            DefinitionCollection iprs = Recover<DefinitionCollection>(Get(qins, "Parameters"));
            ParameterObject ipid = Recover<ParameterObject>(Get(iprs, "Item", "pid"));
            ParameterObject ipv = Recover<ParameterObject>(Get(iprs, "Item", "pv"));
            Assert.Null(Put(ipid, "Value", 99).Failure);
            Assert.Null(Put(ipv, "Value", "9223372036854775806").Failure);
            Assert.Null(Method(qins, "Execute", DbFailOnError).Failure);
            Assert.Equal(1, IntOf(Get(qins, "RecordsAffected")));
            Assert.Equal(9223372036854775806L, LongOf(Get(ipv, "Value")));

            // 2. Options == 0 (without dbFailOnError) stays refused by name.
            Assert.Null(Put(ipid, "Value", 100).Failure);
            Failure? opt0 = Method(qins, "Execute", 0).Failure;
            Assert.Equal(FailureKind.NotModelled, opt0?.Kind);
            Assert.StartsWith("NotModelled.BigIntParameterExecution", opt0?.Description);

            // 3. VT_NULL bound to BigInt param stays refused by name.
            Assert.Null(Put(ipv, "Value", DBNull.Value).Failure);
            Failure? nullFail = Method(qins, "Execute", DbFailOnError).Failure;
            Assert.Equal(FailureKind.NotModelled, nullFail?.Kind);
            Assert.StartsWith("NotModelled.BigIntParameterExecution", nullFail?.Description);
            Assert.Null(Put(ipv, "Value", "9223372036854775806").Failure);

            // 4. Temporary QueryDef stays refused by name.
            DefinitionCollection tprs = Recover<DefinitionCollection>(Get(qtemp, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(tprs, "Item", "pid")), "Value", 101).Failure);
            Assert.Null(Put(Recover<ParameterObject>(Get(tprs, "Item", "pv")), "Value", "9223372036854775806").Failure);
            Failure? tempFail = Method(qtemp, "Execute", DbFailOnError).Failure;
            Assert.Equal(FailureKind.NotModelled, tempFail?.Kind);
            Assert.StartsWith("NotModelled.BigIntParameterExecution", tempFail?.Description);

            // 5. Temporary UPDATE / DELETE with BigInt param stay refused by name at Execute.
            DefinitionCollection uprs = Recover<DefinitionCollection>(Get(qupdTemp, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(uprs, "Item", "pid")), "Value", 1).Failure);
            Assert.Null(Put(Recover<ParameterObject>(Get(uprs, "Item", "pv")), "Value", "55").Failure);
            Failure? updFail = Method(qupdTemp, "Execute", DbFailOnError).Failure;
            Assert.Equal(FailureKind.NotModelled, updFail?.Kind);
            Assert.StartsWith("NotModelled.BigIntParameterExecution", updFail?.Description);

            DefinitionCollection dprs = Recover<DefinitionCollection>(Get(qdelTemp, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(dprs, "Item", "pv")), "Value", "10").Failure);
            Failure? delFail = Method(qdelTemp, "Execute", DbFailOnError).Failure;
            Assert.Equal(FailureKind.NotModelled, delFail?.Kind);
            Assert.StartsWith("NotModelled.BigIntParameterExecution", delFail?.Description);

            // 6. Inside BeginTrans (depth 1) stays refused by name.
            WorkspacesObject wss = Recover<WorkspacesObject>(Get(eng, "Workspaces"));
            WorkspaceObject ws = Recover<WorkspaceObject>(Get(wss, "Item", 0));
            Assert.Null(Method(ws, "BeginTrans").Failure);
            try
            {
                Assert.Null(Put(ipid, "Value", 102).Failure);
                Failure? txnFail = Method(qins, "Execute", DbFailOnError).Failure;
                Assert.Equal(FailureKind.NotModelled, txnFail?.Kind);
                Assert.StartsWith("NotModelled.BigIntParameterExecution", txnFail?.Description);
            }
            finally
            {
                Assert.Null(Method(ws, "Rollback").Failure);
            }
        }
        finally
        {
            Assert.Null(Method(db, "Close").Failure);
        }

        // 7. Exclusive open stays refused by name.
        DatabaseObject dbExcl = Recover<DatabaseObject>(Method(eng, "OpenDatabase", path, true, false));
        try
        {
            DefinitionCollection qds = Recover<DefinitionCollection>(Get(dbExcl, "QueryDefs"));
            QueryDefObject qinsExcl = Recover<QueryDefObject>(Get(qds, "Item", "QBiIns"));
            DefinitionCollection prs = Recover<DefinitionCollection>(Get(qinsExcl, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(prs, "Item", "pid")), "Value", 103).Failure);
            Assert.Null(Put(Recover<ParameterObject>(Get(prs, "Item", "pv")), "Value", "9223372036854775806").Failure);
            Failure? exclFail = Method(qinsExcl, "Execute", DbFailOnError).Failure;
            Assert.Equal(FailureKind.NotModelled, exclFail?.Kind);
            Assert.StartsWith("NotModelled.BigIntParameterExecution", exclFail?.Description);

            // Verify only rows 1 and 99 exist (no unrecorded boundary wrote a row).
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Method(dbExcl, "OpenRecordset", "SELECT ID, B FROM T ORDER BY ID", DbOpenSnapshot));
            SelectFieldsObject fs = Recover<SelectFieldsObject>(Get(rs, "Fields"));
            Assert.False(BoolOf(Get(rs, "EOF")));
            Assert.Equal(1, IntOf(Get(Recover<SelectFieldObject>(Get(fs, "Item", 0)), "Value")));
            Assert.Equal(10L, LongOf(Get(Recover<SelectFieldObject>(Get(fs, "Item", 1)), "Value")));
            Assert.Null(Method(rs, "MoveNext").Failure);
            Assert.False(BoolOf(Get(rs, "EOF")));
            Assert.Equal(99, IntOf(Get(Recover<SelectFieldObject>(Get(fs, "Item", 0)), "Value")));
            Assert.Equal(0L, LongOf(Get(Recover<SelectFieldObject>(Get(fs, "Item", 1)), "Value")));
            Assert.Null(Method(rs, "MoveNext").Failure);
            Assert.True(BoolOf(Get(rs, "EOF")));
            Assert.Null(Method(rs, "Close").Failure);
        }
        finally
        {
            Assert.Null(Method(dbExcl, "Close").Failure);
        }

        // 8. Linked target table stays refused by name (Gate 4 Finding #1).
        string fePath = Path.Combine(_dir, "qbiins-fe.accdb");
        DatabaseObject feCreated = Recover<DatabaseObject>(Method(eng, "CreateDatabase", fePath, DbLangGeneral, DbVersion120));
        Assert.Null(Method(feCreated, "Close").Failure);

        DatabaseObject fe = Recover<DatabaseObject>(Method(eng, "OpenDatabase", fePath, false, false));
        try
        {
            (NewTableDefObject linkTd, nint linkPtr) = Take<NewTableDefObject>(Method(fe, "CreateTableDef", "TLk"));
            Assert.Null(Put(linkTd, "Connect", $";DATABASE={path}").Failure);
            Assert.Null(Put(linkTd, "SourceTableName", "T").Failure);
            DefinitionCollection feTdfs = Recover<DefinitionCollection>(Get(fe, "TableDefs"));
            Assert.Null(Method(feTdfs, "Append", new DispatchArg(linkPtr)).Failure);

            QueryDefObject qLink = Recover<QueryDefObject>(Method(fe, "CreateQueryDef", "QBiInsLink", "PARAMETERS pid Long, pv BigInt; INSERT INTO TLk (ID, B) VALUES (pid, pv);"));
            DefinitionCollection lprs = Recover<DefinitionCollection>(Get(qLink, "Parameters"));
            Assert.Null(Put(Recover<ParameterObject>(Get(lprs, "Item", "pid")), "Value", 104).Failure);
            Assert.Null(Put(Recover<ParameterObject>(Get(lprs, "Item", "pv")), "Value", "9223372036854775806").Failure);
            Failure? linkFail = Method(qLink, "Execute", DbFailOnError).Failure;
            Assert.Equal(FailureKind.NotModelled, linkFail?.Kind);
            Assert.StartsWith("NotModelled.BigIntParameterExecution", linkFail?.Description);
        }
        finally
        {
            Assert.Null(Method(fe, "Close").Failure);
        }
    }
}
