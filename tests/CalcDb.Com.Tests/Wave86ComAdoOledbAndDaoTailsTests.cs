using System.Runtime.InteropServices;
using System.Text;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;
using DaoQueryDefObject = CalcDb.Com.Dao.QueryDefObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 86 Track 2 COM/ADO/DAO ACE 16 parity tests (W-08 / R-ADO-1 / R-DAO-1 / R-ERR-1):
/// <list type="bullet">
/// <item>Cluster 1 (ADO <c>r-oledb-odbc</c> + <c>r-str-ado-act</c>):
/// <c>Field.Properties</c> (<c>buffer-typed-server</c> #16-44, <c>act-describe-adodb</c> #30, <c>buffer-typed-client</c> #19-47);
/// full 88-property server <c>Recordset.Properties</c> and cursor matrix (<c>prop-rowset-requests</c> q1..q8, <c>update-others-visible</c> k1..k4);
/// <c>prop-modes</c> (#102, #112-114, #240, #286, #332);
/// <c>ado-async</c> (#26-29 <c>Recordset.Cancel</c> on <c>State=1</c>);
/// <c>ado-open-provider-property</c> (#28 <c>MSDASQL</c> remains <c>NotModelled.AdoProvider</c>);
/// <c>error-ado-origin</c> (#37-39 <c>Options=123456</c>);
/// <c>error-open-failures</c> (#50-55, #66-71 <c>Extended Properties</c> 3274 / 3044 + stripped failed <c>ConnectionString</c>);
/// <c>error-record-channels</c> (#122-127 <c>Connection.Execute</c> unbound <c>?</c> -&gt; <c>0x80040E10</c>);
/// <c>fetch-batches</c> (#27-49, #70-92 <c>GetRows(0)</c> -&gt; <c>0x800A0C93</c> + ForwardOnly <c>CacheSize=-1</c> next <c>EOF()</c> -&gt; <c>0x80040E24</c>);
/// <c>schema-others</c> (#220 zero-GUID <c>SchemaID</c> -&gt; <c>0x800A0CB3</c>);
/// <c>param-types-insert</c> (#202 <c>CreateParameter</c> R8-&gt;I4 overflow -&gt; <c>0x8002000A</c>).</item>
/// <item>Cluster 2 (DAO):
/// <c>r-expr-1/a-optional-arguments</c> (<c>7b1e2e3cf6.a1</c> #84.count, #85, #123.count, #124 SELECT <c>QueryDef.Parameters</c> bind failure -&gt; DAO 3085);
/// <c>r-def-expr-sql/str-sql-text-edge-bytes</c> (<c>ce1931d13d.a1</c> #7, #14, #21, #28, #84, #91, #98, #105, #126, #180, #185 odd-byte &amp; NUL-truncated SQL BSTR decoding).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave86ComAdoOledbAndDaoTailsTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w86-com-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_0860, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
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
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
    }

    private ConnectionObject CreateAdoConnection()
    {
        nint ptr;
        Assert.Equal(0, ConnectionObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        ConnectionObject obj = ComObject.Recover<ConnectionObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(0, AdoRecordsetObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        AdoRecordsetObject obj = ComObject.Recover<AdoRecordsetObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private AdoCommandObject CreateAdoCommand()
    {
        nint ptr;
        Assert.Equal(0, AdoCommandObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        AdoCommandObject obj = ComObject.Recover<AdoCommandObject>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private sealed class MissingMarker;

    private static readonly MissingMarker Missing = new();

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
                break;
            case MissingMarker:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND);
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case double d:
                v->Vt = (ushort)VarType.R8;
                v->Int64 = BitConverter.DoubleToInt64Bits(d);
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new InvalidOperationException($"Unsupported test arg {value.GetType().Name}");
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private nint RawBstrCell(byte[] rawBytes)
    {
        OwnedVariant ov = OwnedVariant.FromBstrBytes(rawBytes);
        _ownedVariants.Add(ov);
        return (nint)ov.Pointer;
    }

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(member, padded);
    }

    private CallResult MethodCells(DispatchObject target, string name, params nint[] cells)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(cells.Length, member.Parameters.Count)];
        Array.Copy(cells, padded, cells.Length);
        return target.Run(member, padded);
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [Arg(value)]);

    private CallResult PutRef(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPutRef), [Arg(value)]);

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        return r.Failure!;
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        Assert.NotEqual(0, ptr);
        if (!r.OwnsScalar)
        {
            Marshal.AddRef(ptr);
            r.Value!.Dispose();
        }
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static string Str(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint bstr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = bstr == 0 ? "" : new(Bstrs.Chars(bstr));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return s;
    }

    private static int IntVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        VarType vt = r.HasScalar ? (VarType)r.Scalar.Vt : r.Value!.Type;
        long raw = r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return vt switch
        {
            VarType.I4 => (int)raw,
            VarType.I2 => (short)raw,
            _ => throw new Xunit.Sdk.XunitException($"Expected I4/I2, got {vt}"),
        };
    }

    private static bool BoolVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        VarType vt = r.HasScalar ? (VarType)r.Scalar.Vt : r.Value!.Type;
        long raw = r.HasScalar ? r.Scalar.Int64 : r.Value!.Pointer->Int64;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        Assert.Equal(VarType.Bool, vt);
        return (short)raw != 0;
    }

    private static void AssertNullVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        VarType vt = r.HasScalar ? (VarType)r.Scalar.Vt : r.Value!.Type;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        Assert.Equal(VarType.Null, vt);
    }

    private string CreateSeededAccdb(string name)
    {
        string path = Path.Combine(_dir, name);
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        OkVoid(Method(db, "Execute", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, Code TEXT(10), Txt TEXT(50))", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Items (Code, Txt) VALUES ('a1', 'alpha')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Items (Code, Txt) VALUES ('a2', NULL)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Items (Code, Txt) VALUES ('b3', '')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Items (Code, Txt) VALUES ('b4', 'beta')", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO Items (Code, Txt) VALUES ('c5', 'gamma')", DbFailOnError));
        OkVoid(Method(db, "Execute", "CREATE TABLE One (X LONG)", DbFailOnError));
        OkVoid(Method(db, "Execute", "INSERT INTO One (X) VALUES (1)", DbFailOnError));
        OkVoid(Method(db, "Execute", "CREATE TABLE U (ID LONG PRIMARY KEY, K TEXT(50))", DbFailOnError));
        OkVoid(Method(db, "Close"));
        return path;
    }

    private ConnectionObject OpenAce(string path, int? mode = null)
    {
        ConnectionObject cn = CreateAdoConnection();
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", path));
        if (mode is int m)
        {
            OkVoid(Put(cn, "Mode", m));
        }
        OkVoid(Method(cn, "Open", Missing, Missing, Missing, Missing));
        return cn;
    }

    [Fact]
    public void FieldProperties_ServerAndClientReadOnly_MatchRecordedInventories()
    {
        string path = CreateSeededAccdb("field-props.accdb");
        ConnectionObject cn = OpenAce(path, mode: 1);

        // 1) Server cursor Field.Properties (evidence/r-oledb-odbc/buffer-typed-server #16-44, act-describe-adodb #30):
        //    5 properties with Attributes=1, BASECOLUMNNAME, BASETABLENAME, ISAUTOINCREMENT, ISCASESENSITIVE, COLLATINGSEQUENCE.
        AdoRecordsetObject srv = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT ID, Code, Txt FROM Items ORDER BY ID", Missing, 1));
        AdoFieldsObject srvFields = As<AdoFieldsObject>(Get(srv, "Fields"));
        AdoFieldObject fId = As<AdoFieldObject>(Get(srvFields, "Item", "ID"));
        AdoPropertiesObject pId = As<AdoPropertiesObject>(Get(fId, "Properties"));
        Assert.Equal(5, IntVal(Get(pId, "Count")));

        (string Name, int Type, object Val)[] expectedId =
        [
            ("BASECOLUMNNAME", 202, "ID"),
            ("BASETABLENAME", 202, "Items"),
            ("ISAUTOINCREMENT", 11, true),
            ("ISCASESENSITIVE", 11, false),
            ("COLLATINGSEQUENCE", 3, 1033),
        ];
        for (int i = 0; i < expectedId.Length; i++)
        {
            AdoPropertyObject pr = As<AdoPropertyObject>(Get(pId, "Item", i));
            Assert.Equal(expectedId[i].Name, Str(Get(pr, "Name")));
            Assert.Equal(expectedId[i].Type, IntVal(Get(pr, "Type")));
            Assert.Equal(1, IntVal(Get(pr, "Attributes")));
            if (expectedId[i].Val is string s)
            {
                Assert.Equal(s, Str(Get(pr, "Value")));
            }
            else if (expectedId[i].Val is bool b)
            {
                Assert.Equal(b, BoolVal(Get(pr, "Value")));
            }
            else
            {
                Assert.Equal((int)expectedId[i].Val, IntVal(Get(pr, "Value")));
            }
            // Putting a Field.Property value is unrecorded -> refused by name.
            Assert.Equal(HResults.E_NOTIMPL, Fail(Put(pr, "Value", 0)).Scode);
        }

        AdoFieldObject fTxt = As<AdoFieldObject>(Get(srvFields, "Item", "Txt"));
        AdoPropertiesObject pTxt = As<AdoPropertiesObject>(Get(fTxt, "Properties"));
        AdoPropertyObject txtAuto = As<AdoPropertyObject>(Get(pTxt, "Item", "ISAUTOINCREMENT"));
        Assert.False(BoolVal(Get(txtAuto, "Value")));

        // Closing Recordset invalidates held Field.Properties with 0x800A0D5C.
        OkVoid(Method(srv, "Close"));
        Assert.Equal(unchecked((int)0x800A0D5C), Fail(Get(pId, "Count")).Scode);

        // Server Keyset read-only Field.Properties (evidence/r-oledb-odbc/act-describe-adodb #24-31):
        AdoRecordsetObject ksRo = CreateAdoRecordset();
        OkVoid(Put(ksRo, "CursorLocation", 2));
        OkVoid(Method(ksRo, "Open", "SELECT ID, Code FROM Items ORDER BY ID", cn, 1, 1, 1));
        AdoPropertiesObject ksProps = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(ksRo, "Fields")), "Item", 0)), "Properties"));
        Assert.Equal(5, IntVal(Get(ksProps, "Count")));
        OkVoid(Method(ksRo, "Close"));

        // Single-column expression on server Connection.Execute propagates BASECOLUMNNAME/BASETABLENAME with ISAUTOINCREMENT=False
        // (evidence/r-q121-ado-field-props-and-binary-getrows/field-props-server-accdb 82ffda6a77.a1).
        AdoRecordsetObject exprRs = As<AdoRecordsetObject>(Method(cn, "Execute", "SELECT ID + 1 AS NextId FROM Items", Missing, 1));
        AdoFieldsObject exprFields = As<AdoFieldsObject>(Get(exprRs, "Fields"));
        AdoFieldObject fExpr = As<AdoFieldObject>(Get(exprFields, "Item", 0));
        AdoPropertiesObject exprProps = As<AdoPropertiesObject>(Get(fExpr, "Properties"));
        Assert.Equal(5, IntVal(Get(exprProps, "Count")));
        Assert.Equal("ID", Str(Get(As<AdoPropertyObject>(Get(exprProps, "Item", "BASECOLUMNNAME")), "Value")));
        Assert.Equal("Items", Str(Get(As<AdoPropertyObject>(Get(exprProps, "Item", "BASETABLENAME")), "Value")));
        Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(exprProps, "Item", "ISAUTOINCREMENT")), "Value")));
        OkVoid(Method(exprRs, "Close"));

        // 2) Client read-only Field.Properties (evidence/r-oledb-odbc/buffer-typed-client #19-47):
        //    9 properties with Attributes=1, all string/binary values VT_NULL and bool values False.
        AdoRecordsetObject cli = CreateAdoRecordset();
        OkVoid(Put(cli, "CursorLocation", 3));
        OkVoid(Method(cli, "Open", "SELECT ID, Code FROM Items ORDER BY ID", cn, 3, 1, 1));
        AdoFieldsObject cliFields = As<AdoFieldsObject>(Get(cli, "Fields"));
        AdoFieldObject cfId = As<AdoFieldObject>(Get(cliFields, "Item", "ID"));
        AdoPropertiesObject cpId = As<AdoPropertiesObject>(Get(cfId, "Properties"));
        Assert.Equal(9, IntVal(Get(cpId, "Count")));

        (string Name, int Type, bool IsBool)[] expectedClient =
        [
            ("BASECOLUMNNAME", 202, false),
            ("BASETABLENAME", 202, false),
            ("BASECATALOGNAME", 202, false),
            ("BASESCHEMANAME", 202, false),
            ("KEYCOLUMN", 11, true),
            ("ISAUTOINCREMENT", 11, true),
            ("RELATIONCONDITIONS", 204, false),
            ("CALCULATIONINFO", 204, false),
            ("OPTIMIZE", 11, true),
        ];
        for (int i = 0; i < expectedClient.Length; i++)
        {
            AdoPropertyObject pr = As<AdoPropertyObject>(Get(cpId, "Item", i));
            Assert.Equal(expectedClient[i].Name, Str(Get(pr, "Name")));
            Assert.Equal(expectedClient[i].Type, IntVal(Get(pr, "Type")));
            Assert.Equal(1, IntVal(Get(pr, "Attributes")));
            if (expectedClient[i].IsBool)
            {
                Assert.False(BoolVal(Get(pr, "Value")));
            }
            else
            {
                AssertNullVal(Get(pr, "Value"));
            }
        }
        OkVoid(Method(cli, "Close"));
        OkVoid(Method(cn, "Close"));

        // Client Batch (3, 3, 4) Field.Properties exposes the same 9-slot inventory as Client Optimistic (3, 3, 3)
        // (evidence/r-q121-ado-field-props-and-binary-getrows/field-props-client-accdb 2c3b6f3497.a1).
        ConnectionObject cnRw = OpenAce(path);
        AdoRecordsetObject cliRw = CreateAdoRecordset();
        OkVoid(Put(cliRw, "CursorLocation", 3));
        OkVoid(Method(cliRw, "Open", "SELECT ID, Code FROM Items ORDER BY ID", cnRw, 3, 4, 1));
        AdoFieldsObject cliRwFields = As<AdoFieldsObject>(Get(cliRw, "Fields"));
        AdoFieldObject fRw = As<AdoFieldObject>(Get(cliRwFields, "Item", 0));
        AdoPropertiesObject rwProps = As<AdoPropertiesObject>(Get(fRw, "Properties"));
        Assert.Equal(9, IntVal(Get(rwProps, "Count")));
        Assert.Equal("ID", Str(Get(As<AdoPropertyObject>(Get(rwProps, "Item", "BASECOLUMNNAME")), "Value")));
        Assert.Equal("Items", Str(Get(As<AdoPropertyObject>(Get(rwProps, "Item", "BASETABLENAME")), "Value")));
        Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(rwProps, "Item", "KEYCOLUMN")), "Value")));
        Assert.True(BoolVal(Get(As<AdoPropertyObject>(Get(rwProps, "Item", "ISAUTOINCREMENT")), "Value")));
        OkVoid(Method(cliRw, "Close"));
        OkVoid(Method(cnRw, "Close"));
    }

    [Fact]
    public void ServerAndClientReadOnlyRecordsetProperties_MatchPropRowsetRequestsAndUpdateOthersVisible()
    {
        string path = CreateSeededAccdb("rowset-props.accdb");
        ConnectionObject cn = OpenAce(path);

        // evidence/r-oledb-odbc/prop-rowset-requests (2862dd72da.a1 q1..q4, q6..q8):
        (string Source, int ReqCur, int ReqLock, int CmdType, int EffCur, int EffLock, bool Bm, bool OthersVis, int Upd, int LockMode, int Grbit, bool IsTd)[] cases =
        [
            ("SELECT ID, Code, Txt FROM Items ORDER BY ID", 0, 1, 1, 0, 1, false, false, 0, 1, 128, false), // q1
            ("SELECT ID, Code, Txt FROM Items ORDER BY ID", 1, 3, 1, 1, 3, true, true, 7, 1, 176, false),   // q2
            ("SELECT ID, Code, Txt FROM Items ORDER BY ID", 3, 1, 1, 3, 1, true, false, 0, 1, 160, false),  // q3
            ("SELECT ID, Code, Txt FROM Items ORDER BY ID", 2, 2, 1, 1, 2, false, true, 7, 2, 176, false),  // q4
            ("SELECT ID, Code, Txt FROM Items ORDER BY ID", 0, 4, 1, 1, 4, false, true, 7, 1, 176, false),  // q6
            ("SELECT ID, Code, Txt FROM Items ORDER BY ID", 0, 2, 1, 1, 2, false, true, 7, 2, 176, false),  // q7
            ("Items", 1, 3, 512, 1, 3, true, true, 7, 1, 176, true),                                         // q8
        ];

        foreach (var c in cases)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            OkVoid(Put(rs, "CursorLocation", 2));
            OkVoid(Method(rs, "Open", c.Source, cn, c.ReqCur, c.ReqLock, c.CmdType));
            Assert.Equal(c.EffCur, IntVal(Get(rs, "CursorType")));
            Assert.Equal(c.EffLock, IntVal(Get(rs, "LockType")));
            Assert.Equal(c.Bm, BoolVal(Method(rs, "Supports", 8192)));
            Assert.Equal(c.IsTd, BoolVal(Method(rs, "Supports", 4194304)));
            Assert.Equal(!c.IsTd, BoolVal(Method(rs, "Supports", 262144)));

            AdoPropertiesObject props = As<AdoPropertiesObject>(Get(rs, "Properties"));
            Assert.Equal(88, IntVal(Get(props, "Count")));
            Assert.Equal(c.EffCur != 0, BoolVal(Get(As<AdoPropertyObject>(Get(props, "Item", "Use Bookmarks")), "Value")));
            Assert.Equal(c.EffCur != 0 ? 0 : 1, IntVal(Get(As<AdoPropertyObject>(Get(props, "Item", "Maximum Open Rows")), "Value")));
            Assert.Equal(c.OthersVis, BoolVal(Get(As<AdoPropertyObject>(Get(props, "Item", "Others' Changes Visible")), "Value")));
            Assert.Equal(c.Upd, IntVal(Get(As<AdoPropertyObject>(Get(props, "Item", "Updatability")), "Value")));
            Assert.Equal(!c.IsTd, BoolVal(Get(As<AdoPropertyObject>(Get(props, "Item", "IConnectionPointContainer")), "Value")));
            Assert.Equal(c.Bm, BoolVal(Get(As<AdoPropertyObject>(Get(props, "Item", "IRowsetLocate")), "Value")));
            Assert.Equal(c.IsTd, BoolVal(Get(As<AdoPropertyObject>(Get(props, "Item", "IRowsetIndex")), "Value")));
            Assert.Equal(c.LockMode, IntVal(Get(As<AdoPropertyObject>(Get(props, "Item", "Lock Mode")), "Value")));
            Assert.Equal(c.IsTd, BoolVal(Get(As<AdoPropertyObject>(Get(props, "Item", "IRowsetCurrentIndex")), "Value")));
            Assert.Equal(c.Grbit, IntVal(Get(As<AdoPropertyObject>(Get(props, "Item", "Jet OLEDB:Grbit Value")), "Value")));
            Assert.Equal(c.Bm, BoolVal(Get(As<AdoPropertyObject>(Get(props, "Item", 87)), "Value")));
            if (c.IsTd)
            {
                // Writable TableDirect (1, 3) editing is unrecorded -> refused by name (NotModelled.AdoTableDirectEdit).
                Failure tdEditFail = Fail(Method(rs, "AddNew", Missing, Missing));
                Assert.Equal(HResults.E_NOTIMPL, tdEditFail.Scode);
                Assert.Contains("NotModelled.AdoTableDirectEdit", tdEditFail.Description, StringComparison.Ordinal);
            }
            OkVoid(Method(rs, "Close"));
        }

        // evidence/r-oledb-odbc/update-others-visible (dd3de677e8.a1 k1..k4):
        (int Loc, int Cur, int ExpectedCount, bool ExpectedOthersVis, int ExpectedAttr, bool IsClient, bool VisibilityOnly)[] visCases =
        [
            (2, 1, 5, true, 1537, false, true),   // k1
            (2, 3, 5, false, 1537, false, false), // k2
            (2, 2, -1, false, 1537, false, true), // k3
            (3, 3, 5, false, 513, true, true),    // k4
        ];
        foreach (var vc in visCases)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            OkVoid(Put(rs, "CursorLocation", vc.Loc));
            OkVoid(Method(rs, "Open", "SELECT ID, Code, Txt FROM Items ORDER BY ID", cn, vc.Cur, 1, 1));
            Assert.Equal(vc.ExpectedCount, IntVal(Get(rs, "RecordCount")));

            AdoPropertiesObject props = As<AdoPropertiesObject>(Get(rs, "Properties"));
            if (vc.VisibilityOnly)
            {
                // k1, k3, k4 never record Count or non-visibility names -> refused by name.
                Assert.Equal(HResults.E_NOTIMPL, Fail(Get(props, "Count")).Scode);
            }
            else
            {
                Assert.Equal(88, IntVal(Get(props, "Count")));
            }
            AdoPropertyObject pOthers = As<AdoPropertyObject>(Get(props, "Item", "Others' Changes Visible"));
            Assert.Equal(vc.ExpectedOthersVis, BoolVal(Get(pOthers, "Value")));
            Assert.Equal(vc.ExpectedAttr, IntVal(Get(pOthers, "Attributes")));
            AdoPropertyObject pOwn = As<AdoPropertyObject>(Get(props, "Item", "Own Changes Visible"));
            Assert.True(BoolVal(Get(pOwn, "Value")));
            AdoPropertyObject pDel = As<AdoPropertyObject>(Get(props, "Item", "Remove Deleted Rows"));
            Assert.True(BoolVal(Get(pDel, "Value")));
            Assert.Equal(513, IntVal(Get(pDel, "Attributes")));

            AdoFieldsObject flds = As<AdoFieldsObject>(Get(rs, "Fields"));
            AdoFieldObject fTxt = As<AdoFieldObject>(Get(flds, "Item", "Txt"));
            Failure undFail = Fail(Get(fTxt, "UnderlyingValue"));
            Failure resFail = Fail(Method(rs, "Resync", 3, 2));
            if (vc.IsClient)
            {
                Assert.Equal(unchecked((int)0x80004005), undFail.Scode);
                Assert.Equal("Microsoft Cursor Engine", undFail.Source);
                Assert.Equal(unchecked((int)0x80004005), resFail.Scode);
                Assert.Equal("Microsoft Cursor Engine", resFail.Source);
                DispatchObject errs = As<DispatchObject>(Get(cn, "Errors"));
                Assert.Equal(1, IntVal(Get(errs, "Count")));
                DispatchObject err0 = As<DispatchObject>(Get(errs, "Item", 0));
                Assert.Equal(1006, IntVal(Get(err0, "NativeError")));
            }
            else
            {
                Assert.Equal(unchecked((int)0x800A0CB3), undFail.Scode);
                Assert.Equal("ADODB.Field", undFail.Source);
                Assert.Equal(1240648, undFail.HelpContext);
                Assert.Equal(unchecked((int)0x800A0CB3), resFail.Scode);
                Assert.Equal("ADODB.Recordset", resFail.Source);
            }
            OkVoid(Method(rs, "Close"));
        }

        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void PropModes_ClosedPropertiesAfterFailedOpen_AndClosedExecuteClearsErrors()
    {
        string path = CreateSeededAccdb("prop-modes.accdb");

        // evidence/r-oledb-odbc/prop-modes (#102, #112-114, #240, #286, #332):
        foreach (int badMode in new[] { 2, 5, 11, 15 })
        {
            ConnectionObject cn = CreateAdoConnection();
            OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
            AdoPropertiesObject initProps = As<AdoPropertiesObject>(Get(cn, "Properties"));
            AdoPropertyObject ds = As<AdoPropertyObject>(Get(initProps, "Item", "Data Source"));
            OkVoid(Put(ds, "Value", path));
            OkVoid(Put(cn, "Mode", badMode));

            Failure openFail = Fail(Method(cn, "Open", Missing, Missing, Missing, Missing));
            Assert.Equal(unchecked((int)0x80040E21), openFail.Scode);
            Assert.Equal(0, IntVal(Get(cn, "State")));
            Assert.Equal(badMode, IntVal(Get(cn, "Mode")));

            AdoPropertiesObject closedProps = As<AdoPropertiesObject>(Get(cn, "Properties"));
            AdoPropertyObject pMode = As<AdoPropertyObject>(Get(closedProps, "Item", "Mode"));
            Assert.Equal(badMode, IntVal(Get(pMode, "Value")));
            Assert.Equal(1537, IntVal(Get(pMode, "Attributes")));
            AdoPropertyObject pLock = As<AdoPropertyObject>(Get(closedProps, "Item", "Jet OLEDB:Database Locking Mode"));
            Assert.Equal(1, IntVal(Get(pLock, "Value")));
            Assert.Equal(1537, IntVal(Get(pLock, "Attributes")));

            // Reading ConnectionString after Properties on an unrecorded failed-open Mode stays refused by name.
            Assert.Equal(HResults.E_NOTIMPL, Fail(Get(cn, "ConnectionString")).Scode);

            // Closed Connection.Execute fails 0x800A0E78 and clears Connection.Errors (prop-modes #112-114).
            Failure execFail = Fail(Method(cn, "Execute", "UPDATE Items SET Txt = Txt WHERE ID = 1", Missing, 129));
            Assert.Equal(unchecked((int)0x800A0E78), execFail.Scode);
            DispatchObject errs = As<DispatchObject>(Get(cn, "Errors"));
            Assert.Equal(0, IntVal(Get(errs, "Count")));
        }
    }

    [Fact]
    public void RecordsetCancel_OnOpenIdleRecordset_AndMsdasqlRemainsRefused()
    {
        string path = CreateSeededAccdb("async-cancel.accdb");
        ConnectionObject cn = OpenAce(path, mode: 1);

        // evidence/r-str-ado-act/ado-async (#26-29): Recordset.Cancel on open idle Recordset (State=1) returns S_OK.
        AdoRecordsetObject rf = CreateAdoRecordset();
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rf, "Cancel")).Scode); // closed Cancel unrecorded
        OkVoid(Put(rf, "CursorLocation", 3));
        OkVoid(Method(rf, "Open", "SELECT COUNT(*) AS Cnt FROM One AS a, One AS b", cn, 3, 1, 33));
        Assert.Equal(1, IntVal(Get(rf, "State")));
        Assert.Equal(1, IntVal(Get(rf, "RecordCount")));
        OkVoid(Method(rf, "Cancel"));
        Assert.Equal(1, IntVal(Get(rf, "State")));
        DispatchObject errs = As<DispatchObject>(Get(cn, "Errors"));
        Assert.Equal(0, IntVal(Get(errs, "Count")));
        OkVoid(Method(rf, "Close"));
        OkVoid(Method(cn, "Close"));

        // evidence/r-str-ado-act/ado-open-provider-property (#28) + Book II-12 §15/16 PRD-03/PRW-53/T-OBJ-31:
        // Default MSDASQL provider MUST remain refused with NotModelled.AdoProvider.
        ConnectionObject msdasql = CreateAdoConnection();
        OkVoid(Put(msdasql, "Mode", 1));
        Failure provFail = Fail(Method(msdasql, "Open", Missing, Missing, Missing, Missing));
        Assert.Equal(HResults.E_NOTIMPL, provFail.Scode);
        Assert.Contains("NotModelled.AdoProvider", provFail.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void ErrorAdoOrigin_OpenFailures_RecordChannels_FetchBatches_SchemaOthers_AndParamOverflow()
    {
        string path = CreateSeededAccdb("oledb-matrix.accdb");

        // 1) error-open-failures (#50-55, #66-71): Extended Properties Excel 12.0 Xml (3274) and Text (3044) on existing file,
        //    stripping Extended Properties from failed ConnectionString.
        {
            ConnectionObject fd = CreateAdoConnection();
            OkVoid(Put(fd, "ConnectionString", "Provider=Microsoft.ACE.OLEDB.12.0;Extended Properties=\"Excel 12.0 Xml;HDR=Yes\""));
            AdoPropertiesObject fdProps = As<AdoPropertiesObject>(Get(fd, "Properties"));
            AdoPropertyObject fdDs = As<AdoPropertyObject>(Get(fdProps, "Item", "Data Source"));
            OkVoid(Put(fdDs, "Value", path));
            Failure f3274 = Fail(Method(fd, "Open", Missing, Missing, Missing, Missing));
            Assert.Equal(unchecked((int)0x80004005), f3274.Scode);
            Assert.Equal("External table is not in the expected format.", f3274.Description);
            Assert.Equal(5003274, f3274.HelpContext);
            Assert.Equal("Provider=Microsoft.ACE.OLEDB.12.0;", Str(Get(fd, "ConnectionString")));
            DispatchObject fdErrs = As<DispatchObject>(Get(fd, "Errors"));
            DispatchObject fdErr0 = As<DispatchObject>(Get(fdErrs, "Item", 0));
            Assert.Equal("3274", Str(Get(fdErr0, "SQLState")));
            Assert.Equal(-328602519, IntVal(Get(fdErr0, "NativeError")));

            ConnectionObject fe = CreateAdoConnection();
            OkVoid(Put(fe, "ConnectionString", "Provider=Microsoft.ACE.OLEDB.12.0;Extended Properties=Text"));
            AdoPropertiesObject feProps = As<AdoPropertiesObject>(Get(fe, "Properties"));
            AdoPropertyObject feDs = As<AdoPropertyObject>(Get(feProps, "Item", "Data Source"));
            OkVoid(Put(feDs, "Value", path));
            Failure f3044 = Fail(Method(fe, "Open", Missing, Missing, Missing, Missing));
            Assert.Equal(unchecked((int)0x80004005), f3044.Scode);
            Assert.Contains("is not a valid path", f3044.Description, StringComparison.Ordinal);
            Assert.Equal(5003044, f3044.HelpContext);
            Assert.Equal("Provider=Microsoft.ACE.OLEDB.12.0;", Str(Get(fe, "ConnectionString")));
            DispatchObject feErrs = As<DispatchObject>(Get(fe, "Errors"));
            DispatchObject feErr0 = As<DispatchObject>(Get(feErrs, "Item", 0));
            Assert.Equal("3044", Str(Get(feErr0, "SQLState")));
            Assert.Equal(-534774783, IntVal(Get(feErr0, "NativeError")));
        }

        ConnectionObject cn = OpenAce(path, mode: 1);

        // 2) error-ado-origin (#37-39): Connection.Execute(..., 123456) -> 0x800A0BB9 ADODB.Connection, clears Errors.
        Failure optFail = Fail(Method(cn, "Execute", "SELECT ID FROM Items", Missing, 123456));
        Assert.Equal(unchecked((int)0x800A0BB9), optFail.Scode);
        Assert.Equal("ADODB.Connection", optFail.Source);
        Assert.Equal(1240641, optFail.HelpContext);
        DispatchObject cnErrs = As<DispatchObject>(Get(cn, "Errors"));
        Assert.Equal(0, IntVal(Get(cnErrs, "Count")));

        // 3) error-record-channels (#122-127): Connection.Execute with unbound '?' -> 0x80040E10, 5000000, NativeError=0, SQLState="".
        Failure qmFail = Fail(Method(cn, "Execute", "SELECT ID FROM Items WHERE Code = ?", Missing, 1));
        Assert.Equal(unchecked((int)0x80040E10), qmFail.Scode);
        Assert.Equal("No value given for one or more required parameters.", qmFail.Description);
        Assert.Equal(5000000, qmFail.HelpContext);
        Assert.Equal(1, IntVal(Get(cnErrs, "Count")));
        DispatchObject qmErr0 = As<DispatchObject>(Get(cnErrs, "Item", 0));
        Assert.Equal("", Str(Get(qmErr0, "SQLState")));
        Assert.Equal(0, IntVal(Get(qmErr0, "NativeError")));

        // 4) schema-others (#220): OpenSchema(-1, Missing, zero-GUID) -> 0x800A0CB3; non-zero GUID stays NotModelled.AdoOpenSchemaId.
        Failure zeroSchemaFail = Fail(Method(cn, "OpenSchema", -1, Missing, "{00000000-0000-0000-0000-000000000000}"));
        Assert.Equal(unchecked((int)0x800A0CB3), zeroSchemaFail.Scode);
        Assert.Equal("ADODB.Connection", zeroSchemaFail.Source);
        Assert.Equal(1240648, zeroSchemaFail.HelpContext);
        Failure otherSchemaFail = Fail(Method(cn, "OpenSchema", -1, Missing, "{11111111-1111-1111-1111-111111111111}"));
        Assert.Equal(HResults.E_NOTIMPL, otherSchemaFail.Scode);
        Assert.Contains("NotModelled.AdoOpenSchemaId", otherSchemaFail.Description, StringComparison.Ordinal);

        // 5) param-types-insert (#202): Command.CreateParameter("q1", adInteger=3, 1, 0, 3000000000.0) -> 0x8002000A Provider "Out of present range.".
        AdoCommandObject cmd = CreateAdoCommand();
        OkVoid(PutRef(cmd, "ActiveConnection", cn));
        Failure ovfFail = Fail(Method(cmd, "CreateParameter", "q1", 3, 1, 0, 3000000000.0));
        Assert.Equal(unchecked((int)0x8002000A), ovfFail.Scode);
        Assert.Equal("Provider", ovfFail.Source);
        Assert.Equal("Out of present range.", ovfFail.Description);
        Assert.Equal(1240640, ovfFail.HelpContext);
        Assert.Equal(cmd.Declaration.Iid, ovfFail.ErrorInfoIid);

        // 6) fetch-batches (#27-49 ForwardOnly CacheSize=-1, #70-92 Keyset CacheSize=3),
        //    evidence/r-q121-ado-field-props-and-binary-getrows/getrows-zero-and-edges-accdb (d04897bb98.a1):
        AdoRecordsetObject fw = CreateAdoRecordset();
        OkVoid(Put(fw, "CursorLocation", 2));
        OkVoid(Method(fw, "Open", "SELECT ID FROM Items ORDER BY ID", cn, 0, 1, 1));
        OkVoid(Put(fw, "CacheSize", -1));
        Failure fwZero = Fail(Method(fw, "GetRows", 0, Missing, Missing));
        Assert.Equal(unchecked((int)0x800A0C93), fwZero.Scode);
        // Unrecorded navigation (MoveFirst) before consuming the pending ForwardOnly GetRows(0) state still refuses by name.
        Failure fwPendingMoveFirst = Fail(Method(fw, "MoveFirst"));
        Assert.Equal(HResults.E_NOTIMPL, fwPendingMoveFirst.Scode);
        Assert.Contains("NotModelled.AdoForwardGetRowsZeroPending", fwPendingMoveFirst.Description, StringComparison.Ordinal);
        Failure fwEofBack = Fail(Get(fw, "EOF"));
        Assert.Equal(unchecked((int)0x80040E24), fwEofBack.Scode);
        Assert.Equal("Rowset does not support fetching backward.", fwEofBack.Description);
        Assert.Equal(AdoObject.IidRowset, fwEofBack.ErrorInfoIid);
        Assert.True(BoolVal(Get(fw, "BOF")));
        Assert.Equal(-1, IntVal(Get(fw, "AbsolutePosition")));
        Failure fwOne = Fail(Method(fw, "GetRows", 1, Missing, Missing));
        Assert.Equal(unchecked((int)0x800A0BCD), fwOne.Scode);
        Assert.True(BoolVal(Get(fw, "EOF")));
        Assert.Equal(0, IntVal(Get(cnErrs, "Count")));
        OkVoid(Method(fw, "Close"));

        AdoRecordsetObject ks = CreateAdoRecordset();
        OkVoid(Put(ks, "CursorLocation", 2));
        OkVoid(Method(ks, "Open", "SELECT ID FROM Items ORDER BY ID", cn, 1, 1, 1));
        OkVoid(Put(ks, "CacheSize", 3));
        Failure ksZero = Fail(Method(ks, "GetRows", 0, Missing, Missing));
        Assert.Equal(unchecked((int)0x800A0C93), ksZero.Scode);
        Assert.False(BoolVal(Get(ks, "EOF")));
        Assert.False(BoolVal(Get(ks, "BOF")));
        Assert.Equal(1, IntVal(Get(ks, "AbsolutePosition")));
        OkVoid(Method(ks, "GetRows", 1, Missing, Missing));
        Assert.Equal(2, IntVal(Get(ks, "AbsolutePosition")));
        OkVoid(Method(ks, "GetRows", 2, Missing, Missing));
        Assert.Equal(4, IntVal(Get(ks, "AbsolutePosition")));
        OkVoid(Method(ks, "GetRows", 100, Missing, Missing));
        Assert.True(BoolVal(Get(ks, "EOF")));
        Assert.Equal(-3, IntVal(Get(ks, "AbsolutePosition")));
        Failure ksEof = Fail(Method(ks, "GetRows", 1, Missing, Missing));
        Assert.Equal(unchecked((int)0x800A0BCD), ksEof.Scode);
        OkVoid(Method(ks, "Close"));

        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void DaoSelectQueryDefParameters_UndefinedFunction_FailsAce3085()
    {
        // evidence/r-expr-1/a-optional-arguments (7b1e2e3cf6.a1 #81-89, #120-128):
        string path = CreateSeededAccdb("dao-qd-3085.accdb");
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", path, false, false));

        DaoQueryDefObject qd = As<DaoQueryDefObject>(Method(db, "CreateQueryDef", "", "SELECT Nz([pv]) AS v FROM One"));
        DispatchObject prms = As<DispatchObject>(Get(qd, "Parameters"));

        Failure cntFail = Fail(Get(prms, "Count"));
        Assert.Equal(unchecked((int)0x800A0C0D), cntFail.Scode);
        Assert.Equal("DAO.Parameters", cntFail.Source);
        Assert.Equal("Undefined function 'Nz' in expression.", cntFail.Description);
        Assert.Equal(5003085, cntFail.HelpContext);

        Failure itemFail = Fail(Get(prms, "Item", "pv"));
        Assert.Equal(unchecked((int)0x800A0C0D), itemFail.Scode);
        Assert.Equal("DAO.Parameters", itemFail.Source);
        Assert.Equal("Undefined function 'Nz' in expression.", itemFail.Description);

        // RebindParameters path: mutating SQL to another failing SELECT preserves ACE 3085 denial.
        OkVoid(Put(qd, "SQL", "SELECT Nz([pv], 7) AS v FROM One"));
        Failure rebindFail = Fail(Get(prms, "Count"));
        Assert.Equal(unchecked((int)0x800A0C0D), rebindFail.Scode);
        Assert.Equal("DAO.Parameters", rebindFail.Source);

        OkVoid(Method(db, "Close"));
    }

    [Fact]
    public void DaoSqlTextEdgeBytes_OddByteAndEmbeddedNul_MatchAceLpcwstrSemantics()
    {
        // evidence/r-def-expr-sql/str-sql-text-edge-bytes (ce1931d13d.a1 #7, #14, #21, #28, #84, #91, #98, #105, #126, #180, #185):
        string path = CreateSeededAccdb("dao-sql-edge-bytes.accdb");
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", path, false, false));

        static byte[] Utf16PlusOdd(string s, byte odd)
        {
            byte[] utf16 = Encoding.Unicode.GetBytes(s);
            byte[] res = new byte[utf16.Length + 1];
            Buffer.BlockCopy(utf16, 0, res, 0, utf16.Length);
            res[^1] = odd;
            return res;
        }

        // #7: 45B "SELECT 1 AS v FROM One" + 0x00 -> S_OK, v=1
        DispatchObject rs0 = As<DispatchObject>(MethodCells(db, "OpenRecordset", RawBstrCell(Utf16PlusOdd("SELECT 1 AS v FROM One", 0x00)), Arg(4)));
        DispatchObject f0 = As<DispatchObject>(Get(As<DispatchObject>(Get(rs0, "Fields")), "Item", 0));
        Assert.Equal(1, IntVal(Get(f0, "Value")));
        OkVoid(Method(rs0, "Close"));

        // #14: 45B "SELECT 1 AS v FROM One" + 0x20 -> S_OK, v=1
        DispatchObject rs1 = As<DispatchObject>(MethodCells(db, "OpenRecordset", RawBstrCell(Utf16PlusOdd("SELECT 1 AS v FROM One", 0x20)), Arg(4)));
        DispatchObject f1 = As<DispatchObject>(Get(As<DispatchObject>(Get(rs1, "Fields")), "Item", 0));
        Assert.Equal(1, IntVal(Get(f1, "Value")));
        OkVoid(Method(rs1, "Close"));

        // #21: 45B "SELECT 1 AS v FROM One" + 0x41 -> 3078 ('OneA')
        Failure oddA = Fail(MethodCells(db, "OpenRecordset", RawBstrCell(Utf16PlusOdd("SELECT 1 AS v FROM One", 0x41)), Arg(4)));
        Assert.Equal(unchecked((int)0x800A0C06), oddA.Scode);
        Assert.Contains("'OneA'", oddA.Description, StringComparison.Ordinal);

        // #28: 1B 0x53 -> 3078 ('S')
        Failure oddS = Fail(MethodCells(db, "OpenRecordset", RawBstrCell([0x53]), Arg(4)));
        Assert.Equal(unchecked((int)0x800A0C06), oddS.Scode);
        Assert.Contains("'S'", oddS.Description, StringComparison.Ordinal);

        // #84, #91, #98: NUL-terminated / embedded NUL SQL truncation -> v=1
        foreach (string nulSql in new[] { "SELECT 1 AS v FROM One\0", "SELECT 1 AS v\0 FROM One", "SELECT 1 AS v FROM One;\0SELECT 2 AS v FROM One" })
        {
            DispatchObject rsn = As<DispatchObject>(Method(db, "OpenRecordset", nulSql, 4));
            DispatchObject fn = As<DispatchObject>(Get(As<DispatchObject>(Get(rsn, "Fields")), "Item", 0));
            Assert.Equal(1, IntVal(Get(fn, "Value")));
            OkVoid(Method(rsn, "Close"));
        }

        // #105: "\0" -> 3078 ('')
        Failure emptyNul = Fail(Method(db, "OpenRecordset", "\0", 4));
        Assert.Equal(unchecked((int)0x800A0C06), emptyNul.Scode);
        Assert.Contains("''", emptyNul.Description, StringComparison.Ordinal);

        // #126: "SELECT 'a\0b' AS v FROM One" -> 3075 (truncated inside string literal)
        Failure midLit = Fail(Method(db, "OpenRecordset", "SELECT 'a\0b' AS v FROM One", 4));
        Assert.Equal(unchecked((int)0x800A0C03), midLit.Scode);

        // #180: Execute 75B "INSERT INTO U (ID, K) VALUES (2, 'b')" + 0x00 -> S_OK, RecordsAffected=1
        OkVoid(MethodCells(db, "Execute", RawBstrCell(Utf16PlusOdd("INSERT INTO U (ID, K) VALUES (2, 'b')", 0x00)), Arg(DbFailOnError)));
        Assert.Equal(1, IntVal(Get(db, "RecordsAffected")));

        // #185: Execute "INSERT INTO U (ID, K) VALUES (3, 'c\0d')" -> 3075, RecordsAffected=0
        Failure execNul = Fail(Method(db, "Execute", "INSERT INTO U (ID, K) VALUES (3, 'c\0d')", DbFailOnError));
        Assert.Equal(unchecked((int)0x800A0C03), execNul.Scode);
        Assert.Equal(0, IntVal(Get(db, "RecordsAffected")));

        OkVoid(Method(db, "Close"));
    }
}
