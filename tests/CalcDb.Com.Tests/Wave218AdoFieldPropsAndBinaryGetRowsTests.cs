using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 218 Track 2 (<c>R-ADO-1</c>, <c>ADO-CURSOR</c>): replays all 12 sealed ACCDB and Jet 4 MDB records of
/// <c>evidence/r-q121-ado-field-props-and-binary-getrows/</c>:
/// <list type="bullet">
/// <item><c>evidence/r-q121-ado-field-props-and-binary-getrows/field-props-server-accdb</c> (<c>82ffda6a77.a1</c>) and <c>field-props-server-mdb</c> (<c>723240074f.a1</c>)</item>
/// <item><c>evidence/r-q121-ado-field-props-and-binary-getrows/field-props-client-accdb</c> (<c>2c3b6f3497.a1</c>) and <c>field-props-client-mdb</c> (<c>9f017a74b5.a1</c>)</item>
/// <item><c>evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-accdb</c> (<c>f1639a74eb.a1</c>) and <c>field-props-keys-and-miss-mdb</c> (<c>ee8a3c19db.a1</c>)</item>
/// <item><c>evidence/r-q121-ado-field-props-and-binary-getrows/binary-getrows-alltypes-accdb</c> (<c>28879229d7.a1</c>) and <c>binary-getrows-alltypes-mdb</c> (<c>903d4e2167.a1</c>)</item>
/// <item><c>evidence/r-q121-ado-field-props-and-binary-getrows/binary-getrows-items-routes-accdb</c> (<c>4f957f0be1.a1</c>) and <c>binary-getrows-items-routes-mdb</c> (<c>bfacb77f51.a1</c>)</item>
/// <item><c>evidence/r-q121-ado-field-props-and-binary-getrows/getrows-zero-and-edges-accdb</c> (<c>d04897bb98.a1</c>) and <c>getrows-zero-and-edges-mdb</c> (<c>95642c8ea4.a1</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave218AdoFieldPropsAndBinaryGetRowsTests : IDisposable
{
    private const string OledbV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";
    private const string OledbV2MdbSha = "7bd7ceb48b5ea4897446fa758617b0f44b31a4aa4fe744c07dcb05ddbc8a523c";
    private const string Cat1AccdbSha = "539d0ab1aae940f21988c78da32ac02cd7d07c2c8c4a79814157ea2d443b203c";
    private const string Cat1MdbSha = "3bf69bb7d2a529c8be3ca4cc705aec1924489790023b3ec58ee4ebf836c2810e";
    private const string Q54SrcAccdbSha = "b27a9ac05b04914b27c6e94a6ad41c311670f007b88a57c15680cdbaa8997490";
    private const string Q54SrcMdbSha = "8c6762bb9f4c637c71fb515e2d934a1ed7be9ab0b65c61a4893269763cacb554";

    private const int ItemNotFoundHelpContext = 1240649;
    private const int NotAllowedHelpContext = 1240646;
    private const int BookmarksNotSupportedHelpContext = 1240648;
    private const int NoCurrentRecordHelpContext = 1240645;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w218-ado-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_2180, Standalone: true, 0, 0, 0, 0, 0));

    private sealed class MissingMarker;

    private static readonly MissingMarker Missing = new();
    private static readonly string[] IdBnFields = ["ID", "BN"];
    private static readonly string[] VbOlFields = ["VB", "OL"];
    private static readonly string[] UnknownFieldArray = ["ID", "NoSuchCol"];
    private static readonly int[] IntFieldArray = [0, 1];

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(NativeVariant* pvarg);

    public void Dispose()
    {
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            _ = VariantClear(v);
            NativeMemory.Free((void*)cell);
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string CopyFixture(string sha256, string fileName)
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dst = Path.Combine(_dir, fileName);
        if (!File.Exists(dst))
        {
            return AdoTestHarness.CopyFixture(store, sha256, _dir, fileName);
        }
        return dst;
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
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case string[] arr:
                {
                    nint psa = SafeArrays.Create(VarType.Variant, (0, arr.Length));
                    for (int idx = 0; idx < arr.Length; idx++)
                    {
                        NativeVariant* elem = (NativeVariant*)SafeArrays.ElementPointer(psa, idx);
                        elem->Vt = (ushort)VarType.Bstr;
                        elem->Pointer = Marshal.StringToBSTR(arr[idx]);
                    }
                    v->Vt = (ushort)(VarType.Array | VarType.Variant);
                    v->Pointer = psa;
                    break;
                }
            case int[] intArr:
                {
                    nint psa = SafeArrays.Create(VarType.Variant, (0, intArr.Length));
                    for (int idx = 0; idx < intArr.Length; idx++)
                    {
                        NativeVariant* elem = (NativeVariant*)SafeArrays.ElementPointer(psa, idx);
                        elem->Vt = (ushort)VarType.I4;
                        elem->Int64 = (uint)intArr[idx];
                    }
                    v->Vt = (ushort)(VarType.Array | VarType.Variant);
                    v->Pointer = psa;
                    break;
                }
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                Marshal.AddRef(v->Pointer);
                break;
            default:
                throw new NotSupportedException($"Unsupported argument type {value.GetType()}");
        }
        _cells.Add((nint)v);
        return (nint)v;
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

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [Arg(value)]);

    private CallResult PutRef(DispatchObject target, string name, ComObject value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPutRef), [Arg(value)]);

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint p = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        Assert.NotEqual(0, p);
        if (!r.OwnsScalar)
        {
            Marshal.AddRef(p);
            r.Value!.Dispose();
        }
        _held.Add(p);
        T obj = ComObject.Recover<T>(p);
        _ptrs[obj] = p;
        return obj;
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        return r.Failure!;
    }

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static int IntVal(CallResult r)
    {
        Assert.Null(r.Failure);
        if (r.Value is null)
        {
            Assert.Equal(VarType.I4, (VarType)r.Scalar.Vt);
            return (int)r.Scalar.Int64;
        }
        using OwnedVariant v = r.Value;
        Assert.Equal(VarType.I4, v.Type);
        return (int)v.Pointer->Int64;
    }

    private static bool BoolVal(CallResult r)
    {
        Assert.Null(r.Failure);
        if (r.Value is null)
        {
            Assert.Equal(VarType.Bool, (VarType)r.Scalar.Vt);
            return (short)r.Scalar.Int64 != 0;
        }
        using OwnedVariant v = r.Value;
        Assert.Equal(VarType.Bool, v.Type);
        return (short)v.Pointer->Int64 != 0;
    }

    private static string? StrOrNullVal(CallResult r)
    {
        Assert.Null(r.Failure);
        if (r.Value is null)
        {
            VarType svt = (VarType)r.Scalar.Vt;
            if (svt == VarType.Null)
            {
                return null;
            }
            Assert.Equal(VarType.Bstr, svt);
            string text = Marshal.PtrToStringBSTR(r.Scalar.Pointer);
            Marshal.FreeBSTR(r.Scalar.Pointer);
            return text;
        }
        using OwnedVariant v = r.Value;
        if (v.Type == VarType.Null)
        {
            return null;
        }
        Assert.Equal(VarType.Bstr, v.Type);
        return Marshal.PtrToStringBSTR(v.Pointer->Pointer);
    }

    private static byte[]? BytesOrNullVal(CallResult r)
    {
        Assert.Null(r.Failure);
        if (r.Value is null)
        {
            Assert.Equal(VarType.Null, (VarType)r.Scalar.Vt);
            return null;
        }
        using OwnedVariant v = r.Value;
        if (v.Type == VarType.Null)
        {
            return null;
        }
        Assert.Equal(VarType.Array | VarType.UI1, v.Type);
        return ReadByteSafeArray(v.Pointer->Pointer);
    }

    private static byte[] ReadByteSafeArray(nint psa)
    {
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Single(shape);
        byte[] result = new byte[shape[0].Count];
        if (result.Length > 0)
        {
            ReadOnlySpan<byte> src = new(SafeArrays.ElementPointer(psa, shape[0].Lower), result.Length);
            src.CopyTo(result);
        }
        return result;
    }

    private static object?[,] GridVal(CallResult r)
    {
        Assert.Null(r.Failure);
        Assert.NotNull(r.Value);
        using OwnedVariant v = r.Value!;
        Assert.Equal(VarType.Array | VarType.Variant, v.Type);
        nint psa = v.Pointer->Pointer;
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal(2, shape.Length);
        int cols = shape[0].Count;
        int rows = shape[1].Count;
        var grid = new object?[cols, rows];
        for (int row = 0; row < rows; row++)
        {
            for (int col = 0; col < cols; col++)
            {
                NativeVariant* elem = (NativeVariant*)SafeArrays.ElementPointer(psa, shape[0].Lower + col, shape[1].Lower + row);
                grid[col, row] = (VarType)elem->Vt switch
                {
                    VarType.Null => DBNull.Value,
                    VarType.I4 => (int)elem->Int64,
                    VarType.I2 => (short)elem->Int64,
                    VarType.UI1 => (byte)elem->Int64,
                    VarType.Bool => (short)elem->Int64 != 0,
                    VarType.R4 => BitConverter.Int32BitsToSingle((int)elem->Int64),
                    VarType.R8 => BitConverter.Int64BitsToDouble(elem->Int64),
                    VarType.Bstr => elem->Pointer == 0 ? "" : Marshal.PtrToStringBSTR(elem->Pointer),
                    VarType.Array | VarType.UI1 => ReadByteSafeArray(elem->Pointer),
                    _ => elem->Vt,
                };
            }
        }
        return grid;
    }

    private ConnectionObject OpenAce(string path, int? mode = null, int? cursorLocation = null)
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
        if (cursorLocation is int loc)
        {
            OkVoid(Put(cn, "CursorLocation", loc));
        }
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private int ErrorsCount(ConnectionObject cn)
    {
        DispatchObject errs = As<DispatchObject>(Get(cn, "Errors"));
        return IntVal(Get(errs, "Count"));
    }

    private void AssertServerFieldProps(AdoFieldObject field, string? expectedCol, string? expectedTable, bool expectedAutoInc)
    {
        AdoPropertiesObject fp = As<AdoPropertiesObject>(Get(field, "Properties"));
        Assert.Equal(5, IntVal(Get(fp, "Count")));

        AdoPropertyObject p0 = As<AdoPropertyObject>(Get(fp, "Item", 0));
        Assert.Equal("BASECOLUMNNAME", StrOrNullVal(Get(p0, "Name")));
        Assert.Equal(202, IntVal(Get(p0, "Type")));
        Assert.Equal(1, IntVal(Get(p0, "Attributes")));
        Assert.Equal(expectedCol, StrOrNullVal(Get(p0, "Value")));

        AdoPropertyObject p1 = As<AdoPropertyObject>(Get(fp, "Item", 1));
        Assert.Equal("BASETABLENAME", StrOrNullVal(Get(p1, "Name")));
        Assert.Equal(202, IntVal(Get(p1, "Type")));
        Assert.Equal(1, IntVal(Get(p1, "Attributes")));
        Assert.Equal(expectedTable, StrOrNullVal(Get(p1, "Value")));

        AdoPropertyObject p2 = As<AdoPropertyObject>(Get(fp, "Item", 2));
        Assert.Equal("ISAUTOINCREMENT", StrOrNullVal(Get(p2, "Name")));
        Assert.Equal(11, IntVal(Get(p2, "Type")));
        Assert.Equal(1, IntVal(Get(p2, "Attributes")));
        Assert.Equal(expectedAutoInc, BoolVal(Get(p2, "Value")));

        AdoPropertyObject p3 = As<AdoPropertyObject>(Get(fp, "Item", 3));
        Assert.Equal("ISCASESENSITIVE", StrOrNullVal(Get(p3, "Name")));
        Assert.Equal(11, IntVal(Get(p3, "Type")));
        Assert.Equal(1, IntVal(Get(p3, "Attributes")));
        Assert.False(BoolVal(Get(p3, "Value")));

        AdoPropertyObject p4 = As<AdoPropertyObject>(Get(fp, "Item", 4));
        Assert.Equal("COLLATINGSEQUENCE", StrOrNullVal(Get(p4, "Name")));
        Assert.Equal(3, IntVal(Get(p4, "Type")));
        Assert.Equal(1, IntVal(Get(p4, "Attributes")));
        Assert.Equal(1033, IntVal(Get(p4, "Value")));
    }

    private void AssertClientFieldProps(AdoFieldObject field, string? expectedCol, string? expectedTable, bool expectedKey, bool expectedAutoInc)
    {
        AdoPropertiesObject fp = As<AdoPropertiesObject>(Get(field, "Properties"));
        Assert.Equal(9, IntVal(Get(fp, "Count")));

        Assert.Equal("BASECOLUMNNAME", StrOrNullVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 0)), "Name")));
        Assert.Equal(expectedCol, StrOrNullVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 0)), "Value")));
        Assert.Equal("BASETABLENAME", StrOrNullVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 1)), "Name")));
        Assert.Equal(expectedTable, StrOrNullVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 1)), "Value")));
        Assert.Null(StrOrNullVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 2)), "Value"))); // BASECATALOGNAME
        Assert.Null(StrOrNullVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 3)), "Value"))); // BASESCHEMANAME
        Assert.Equal(expectedKey, BoolVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 4)), "Value"))); // KEYCOLUMN
        Assert.Equal(expectedAutoInc, BoolVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 5)), "Value"))); // ISAUTOINCREMENT
        Assert.Null(BytesOrNullVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 6)), "Value"))); // RELATIONCONDITIONS
        Assert.Null(BytesOrNullVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 7)), "Value"))); // CALCULATIONINFO
        Assert.False(BoolVal(Get(As<AdoPropertyObject>(Get(fp, "Item", 8)), "Value"))); // OPTIMIZE
    }

    private static void AssertItemNotFoundMiss(Failure f)
    {
        Assert.Equal(unchecked((int)0x800A0CC1), f.Scode);
        Assert.Equal("ADODB.Properties", f.Source);
        Assert.Equal(ItemNotFoundHelpContext, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);
    }

    [Theory]
    [InlineData(OledbV2AccdbSha, "w218-srv-v2.accdb")]
    [InlineData(OledbV2MdbSha, "w218-srv-v2.mdb")]
    public void FieldProperties_ServerCursors_AllFourTuples_AndRoutes_MatchAccdbAndMdb(string sha, string fileName)
    {
        // Replays evidence/r-q121-ado-field-props-and-binary-getrows/field-props-server-accdb (82ffda6a77.a1)
        // and evidence/r-q121-ado-field-props-and-binary-getrows/field-props-server-mdb (723240074f.a1).
        string path = CopyFixture(sha, fileName);
        ConnectionObject cn = OpenAce(path);

        foreach ((int cur, int lck) in new[] { (0, 1), (1, 1), (1, 3), (3, 1) })
        {
            // Base + Alias + Literals + Single-col expressions + Multi-col same-table expression + DISTINCT + Agg + GROUP BY + JOIN + adCmdTable + QSel + SELECT * FROM QSel.
            void CheckQuery(string source, int cmdType, (string? Col, string? Tbl, bool AutoInc)[] expected)
            {
                AdoRecordsetObject rs = CreateAdoRecordset();
                OkVoid(Put(rs, "CursorLocation", 2));
                OkVoid(Method(rs, "Open", source, cn, cur, lck, cmdType));
                AdoFieldsObject fields = As<AdoFieldsObject>(Get(rs, "Fields"));
                Assert.Equal(expected.Length, IntVal(Get(fields, "Count")));
                for (int i = 0; i < expected.Length; i++)
                {
                    AdoFieldObject f = As<AdoFieldObject>(Get(fields, "Item", i));
                    AssertServerFieldProps(f, expected[i].Col, expected[i].Tbl, expected[i].AutoInc);
                }
                OkVoid(Method(rs, "Close"));
            }

            CheckQuery("SELECT ID, Code, L, Txt FROM Items ORDER BY ID", 1,
                [("ID", "Items", true), ("Code", "Items", false), ("L", "Items", false), ("Txt", "Items", false)]);
            CheckQuery("SELECT ID AS CId, Txt AS FullName, C AS Amt FROM Items", 1,
                [("ID", "Items", true), ("Txt", "Items", false), ("C", "Items", false)]);
            CheckQuery("SELECT 1 AS OneVal, 1 + 1 AS ConstVal FROM Items", 1,
                [(null, null, false), (null, null, false)]);
            CheckQuery("SELECT ID + 1 AS NextId, L * 2 AS DoubleL, Left(Txt, 3) AS ShortTxt, L + L AS Twice FROM Items", 1,
                [("ID", "Items", false), ("L", "Items", false), ("Txt", "Items", false), ("L", "Items", false)]);
            // Same-table multi-column expression: Server sets BASECOLUMNNAME=NULL while keeping BASETABLENAME="Items".
            CheckQuery("SELECT Txt & CStr(L) AS Combined FROM Items", 1,
                [(null, "Items", false)]);
            CheckQuery("SELECT DISTINCT ID FROM Items", 1,
                [("ID", "Items", true)]);
            CheckQuery("SELECT DISTINCT Txt FROM Items", 1,
                [("Txt", "Items", false)]);
            CheckQuery("SELECT Count(*) AS Cnt, Sum(L) AS SumL FROM Items", 1,
                [(null, null, false), (null, null, false)]);
            CheckQuery("SELECT Code, Count(*) AS C FROM Items GROUP BY Code", 1,
                [("Code", "Items", false), (null, null, false)]);
            CheckQuery("SELECT a.ID, b.ID AS Cid, a.Txt, a.ID + b.ID AS SumId FROM Items AS a INNER JOIN Child AS b ON a.ID = b.TID", 1,
                [("ID", "Items", true), ("ID", "Child", false), ("Txt", "Items", false), (null, null, false)]);
            CheckQuery("QSel", 2,
                [("ID", "Items", true), ("Code", "Items", false)]);
            CheckQuery("SELECT * FROM QSel", 1,
                [("ID", "Items", true), ("Code", "Items", false)]);

            // adCmdTable "Items" (16 columns: ID is AutoNumber).
            AdoRecordsetObject tblRs = CreateAdoRecordset();
            OkVoid(Put(tblRs, "CursorLocation", 2));
            OkVoid(Method(tblRs, "Open", "Items", cn, cur, lck, 2));
            AdoFieldsObject tblFields = As<AdoFieldsObject>(Get(tblRs, "Fields"));
            Assert.Equal(16, IntVal(Get(tblFields, "Count")));
            AssertServerFieldProps(As<AdoFieldObject>(Get(tblFields, "Item", "ID")), "ID", "Items", true);
            AssertServerFieldProps(As<AdoFieldObject>(Get(tblFields, "Item", "Code")), "Code", "Items", false);
            AssertServerFieldProps(As<AdoFieldObject>(Get(tblFields, "Item", "Bin")), "Bin", "Items", false);
            AssertServerFieldProps(As<AdoFieldObject>(Get(tblFields, "Item", "B")), "B", "Items", false);
            OkVoid(Method(tblRs, "Close"));
        }

        // Default Connection.Execute and Mode=Read (1) Connection.Execute.
        foreach (int? mode in new int?[] { null, 1 })
        {
            ConnectionObject execCn = OpenAce(path, mode: mode);
            AdoRecordsetObject exBase = As<AdoRecordsetObject>(Method(execCn, "Execute", "SELECT ID, Code, Txt FROM Items ORDER BY ID", Missing, 1));
            AdoFieldsObject exFields = As<AdoFieldsObject>(Get(exBase, "Fields"));
            AssertServerFieldProps(As<AdoFieldObject>(Get(exFields, "Item", 0)), "ID", "Items", true);
            AssertServerFieldProps(As<AdoFieldObject>(Get(exFields, "Item", 1)), "Code", "Items", false);
            AssertServerFieldProps(As<AdoFieldObject>(Get(exFields, "Item", 2)), "Txt", "Items", false);
            OkVoid(Method(exBase, "Close"));

            AdoRecordsetObject exExpr = As<AdoRecordsetObject>(Method(execCn, "Execute", "SELECT ID + 1 AS NextId, Txt & CStr(L) AS Combined FROM Items", Missing, 1));
            AdoFieldsObject exExprFields = As<AdoFieldsObject>(Get(exExpr, "Fields"));
            AssertServerFieldProps(As<AdoFieldObject>(Get(exExprFields, "Item", 0)), "ID", "Items", false);
            AssertServerFieldProps(As<AdoFieldObject>(Get(exExprFields, "Item", 1)), null, "Items", false);
            OkVoid(Method(exExpr, "Close"));
            OkVoid(Method(execCn, "Close"));
        }

        OkVoid(Method(cn, "Close"));
    }

    [Theory]
    [InlineData(OledbV2AccdbSha, "w218-cli-v2.accdb")]
    [InlineData(OledbV2MdbSha, "w218-cli-v2.mdb")]
    public void FieldProperties_ClientCursors_AllThreeTuples_KeyColumn_AndOptimizePut_MatchAccdbAndMdb(string sha, string fileName)
    {
        // Replays evidence/r-q121-ado-field-props-and-binary-getrows/field-props-client-accdb (2c3b6f3497.a1)
        // and evidence/r-q121-ado-field-props-and-binary-getrows/field-props-client-mdb (9f017a74b5.a1).
        string path = CopyFixture(sha, fileName);
        ConnectionObject cn = OpenAce(path);

        foreach (int lck in new[] { 1, 3, 4 })
        {
            bool ro = lck == 1;

            void CheckQuery(string source, int cmdType, (string? Col, string? Tbl, bool Key, bool AutoInc)[] expected)
            {
                AdoRecordsetObject rs = CreateAdoRecordset();
                OkVoid(Put(rs, "CursorLocation", 3));
                OkVoid(Method(rs, "Open", source, cn, 3, lck, cmdType));
                AdoFieldsObject fields = As<AdoFieldsObject>(Get(rs, "Fields"));
                Assert.Equal(expected.Length, IntVal(Get(fields, "Count")));
                for (int i = 0; i < expected.Length; i++)
                {
                    AdoFieldObject f = As<AdoFieldObject>(Get(fields, "Item", i));
                    if (ro)
                    {
                        AssertClientFieldProps(f, null, null, false, false);
                    }
                    else
                    {
                        AssertClientFieldProps(f, expected[i].Col, expected[i].Tbl, expected[i].Key, expected[i].AutoInc);
                    }
                }
                OkVoid(Method(rs, "Close"));
            }

            CheckQuery("SELECT ID, Code, L, Txt FROM Items ORDER BY ID", 1,
                [("ID", "Items", true, true), ("Code", "Items", false, false), ("L", "Items", false, false), ("Txt", "Items", false, false)]);
            CheckQuery("SELECT ID AS CId, Txt AS FullName, C AS Amt FROM Items", 1,
                [("ID", "Items", true, true), ("Txt", "Items", false, false), ("C", "Items", false, false)]);
            CheckQuery("SELECT 1 AS OneVal, 1 + 1 AS ConstVal FROM Items", 1,
                [(null, null, false, false), (null, null, false, false)]);
            CheckQuery("SELECT ID + 1 AS NextId, L * 2 AS DoubleL, Left(Txt, 3) AS ShortTxt, L + L AS Twice FROM Items", 1,
                [("ID", "Items", true, false), ("L", "Items", false, false), ("Txt", "Items", false, false), ("L", "Items", false, false)]);
            // Client clears BOTH BASECOLUMNNAME and BASETABLENAME on same-table multi-col expression (unlike server!).
            CheckQuery("SELECT Txt & CStr(L) AS Combined FROM Items", 1,
                [(null, null, false, false)]);
            CheckQuery("SELECT DISTINCT ID FROM Items", 1,
                [("ID", "Items", true, true)]);
            CheckQuery("SELECT DISTINCT Txt FROM Items", 1,
                [("Txt", "Items", false, false)]);
            CheckQuery("SELECT Count(*) AS Cnt, Sum(L) AS SumL FROM Items", 1,
                [(null, null, false, false), (null, null, false, false)]);
            // GROUP BY Code (Code has non-PK UNIQUE index; PK ID absent -> Code wins KEYCOLUMN=True!).
            CheckQuery("SELECT Code, Count(*) AS C FROM Items GROUP BY Code", 1,
                [("Code", "Items", true, false), (null, null, false, false)]);
            // INNER JOIN evaluates each base table's key independently; cross-table expr clears both.
            CheckQuery("SELECT a.ID, b.ID AS Cid, a.Txt, a.ID + b.ID AS SumId FROM Items AS a INNER JOIN Child AS b ON a.ID = b.TID", 1,
                [("ID", "Items", true, true), ("ID", "Child", true, false), ("Txt", "Items", false, false), (null, null, false, false)]);
            // Non-PK UNIQUE index wins when PK is not projected; PK wins in either projection order.
            CheckQuery("SELECT Code FROM Items", 1,
                [("Code", "Items", true, false)]);
            CheckQuery("SELECT Code, ID FROM Items", 1,
                [("Code", "Items", false, false), ("ID", "Items", true, true)]);
            CheckQuery("SELECT ID, [Note] FROM Child", 1,
                [("ID", "Child", true, false), ("Note", "Child", false, false)]);
            CheckQuery("SELECT ID + 1 AS NextId FROM Child", 1,
                [("ID", "Child", true, false)]);
            CheckQuery("SELECT ID, V FROM Seq", 1,
                [("ID", "Seq", true, true), ("V", "Seq", false, false)]);
            CheckQuery("QSel", 2,
                [("ID", "Items", true, true), ("Code", "Items", false, false)]);
            CheckQuery("SELECT * FROM QSel", 1,
                [("ID", "Items", true, true), ("Code", "Items", false, false)]);
            // Repeated projections of key column all mark True.
            CheckQuery("SELECT ID, ID + 1 AS NextId FROM Items", 1,
                [("ID", "Items", true, true), ("ID", "Items", true, false)]);
            CheckQuery("SELECT ID + 1 AS NextId, ID FROM Items", 1,
                [("ID", "Items", true, false), ("ID", "Items", true, true)]);
            CheckQuery("SELECT ID AS K1, ID AS K2 FROM Items", 1,
                [("ID", "Items", true, true), ("ID", "Items", true, true)]);
            CheckQuery("SELECT Code AS AliasCode FROM Items", 1,
                [("Code", "Items", true, false)]);

            // adCmdTable "Items" on all three client cursors (including 3,3,3 & 3,3,4 with Binary/OLE columns!).
            AdoRecordsetObject tblRs = CreateAdoRecordset();
            OkVoid(Put(tblRs, "CursorLocation", 3));
            OkVoid(Method(tblRs, "Open", "Items", cn, 3, lck, 2));
            AdoFieldsObject tblFields = As<AdoFieldsObject>(Get(tblRs, "Fields"));
            Assert.Equal(16, IntVal(Get(tblFields, "Count")));
            AssertClientFieldProps(As<AdoFieldObject>(Get(tblFields, "Item", "ID")), ro ? null : "ID", ro ? null : "Items", !ro, !ro);
            AssertClientFieldProps(As<AdoFieldObject>(Get(tblFields, "Item", "Code")), ro ? null : "Code", ro ? null : "Items", false, false);
            OkVoid(Method(tblRs, "Close"));

            // OPTIMIZE writability (True -> -1, False -> 0, hr=0, Errors.Count=0) across all 3 client cursors & all 3 column roles.
            AdoRecordsetObject optRs = CreateAdoRecordset();
            OkVoid(Put(optRs, "CursorLocation", 3));
            OkVoid(Method(optRs, "Open", "SELECT ID, Code, Txt FROM Items ORDER BY ID", cn, 3, lck, 1));
            AdoFieldsObject optFields = As<AdoFieldsObject>(Get(optRs, "Fields"));
            foreach (string colName in new[] { "Txt", "Code", "ID" })
            {
                AdoPropertiesObject fp = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(optFields, "Item", colName)), "Properties"));
                AdoPropertyObject op = As<AdoPropertyObject>(Get(fp, "Item", "OPTIMIZE"));
                Assert.False(BoolVal(Get(op, "Value")));
                OkVoid(Put(op, "Value", true));
                Assert.True(BoolVal(Get(op, "Value")));
                OkVoid(Put(op, "Value", false));
                Assert.False(BoolVal(Get(op, "Value")));
                Assert.Equal(0, ErrorsCount(cn));
            }
            OkVoid(Method(optRs, "Close"));
        }

        // Client Connection.Execute (CursorLocation=3 -> 3,3,1 -> all NULL/False).
        ConnectionObject cnCli = OpenAce(path, cursorLocation: 3);
        AdoRecordsetObject execCli = As<AdoRecordsetObject>(Method(cnCli, "Execute", "SELECT ID, Code, Txt FROM Items ORDER BY ID", Missing, 1));
        AdoFieldsObject execCliFields = As<AdoFieldsObject>(Get(execCli, "Fields"));
        AssertClientFieldProps(As<AdoFieldObject>(Get(execCliFields, "Item", 0)), null, null, false, false);
        AssertClientFieldProps(As<AdoFieldObject>(Get(execCliFields, "Item", 1)), null, null, false, false);
        AssertClientFieldProps(As<AdoFieldObject>(Get(execCliFields, "Item", 2)), null, null, false, false);
        OkVoid(Method(execCli, "Close"));
        OkVoid(Method(cnCli, "Close"));

        OkVoid(Method(cn, "Close"));
    }

    [Theory]
    [InlineData(Cat1AccdbSha, "w218-keys-cat1.accdb")]
    [InlineData(Cat1MdbSha, "w218-keys-cat1.mdb")]
    public void FieldProperties_CompositeKeys_Heap_AndLookupMisses_MatchAccdbAndMdb(string sha, string fileName)
    {
        // Replays evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-accdb (f1639a74eb.a1)
        // and evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-mdb (ee8a3c19db.a1).
        string path = CopyFixture(sha, fileName);
        ConnectionObject cn = OpenAce(path);

        // Composite 2-col PK (P2: K1, K2), heap (H: ID), single-PK (T: ID, A), saved query (QSel) on Client (3,3,3) & (3,3,4).
        foreach (int lck in new[] { 3, 4 })
        {
            void Check(string src, int cmdType, (string? Col, string? Tbl, bool Key, bool AutoInc)[] expected)
            {
                AdoRecordsetObject rs = CreateAdoRecordset();
                OkVoid(Put(rs, "CursorLocation", 3));
                OkVoid(Method(rs, "Open", src, cn, 3, lck, cmdType));
                AdoFieldsObject flds = As<AdoFieldsObject>(Get(rs, "Fields"));
                Assert.Equal(expected.Length, IntVal(Get(flds, "Count")));
                for (int i = 0; i < expected.Length; i++)
                {
                    AssertClientFieldProps(As<AdoFieldObject>(Get(flds, "Item", i)), expected[i].Col, expected[i].Tbl, expected[i].Key, expected[i].AutoInc);
                }
                OkVoid(Method(rs, "Close"));
            }

            // All 2 PK cols projected -> both KEYCOLUMN=True.
            Check("SELECT K1, K2 FROM P2", 1, [("K1", "P2", true, false), ("K2", "P2", true, false)]);
            // Partial PK projection -> KEYCOLUMN=False!
            Check("SELECT K1 FROM P2", 1, [("K1", "P2", false, false)]);
            Check("SELECT K2 FROM P2", 1, [("K2", "P2", false, false)]);
            // Aliased & reordered composite PK -> both KEYCOLUMN=True.
            Check("SELECT K2 AS Y, K1 AS X FROM P2", 1, [("K2", "P2", true, false), ("K1", "P2", true, false)]);
            // Single-col expression on K1 + K2 -> both KEYCOLUMN=True!
            Check("SELECT K1 + 1 AS NextK1, K2 FROM P2", 1, [("K1", "P2", true, false), ("K2", "P2", true, false)]);
            // Heap table H -> KEYCOLUMN=False.
            Check("SELECT ID FROM H", 1, [("ID", "H", false, false)]);
            // Single-PK table T (manual Long PK, ISAUTOINCREMENT=False) + expression + saved query QSel.
            Check("SELECT ID, A FROM T", 1, [("ID", "T", true, false), ("A", "T", false, false)]);
            Check("SELECT ID + 1 AS NextId, A FROM T", 1, [("ID", "T", true, false), ("A", "T", false, false)]);
            Check("QSel", 2, [("ID", "T", true, false), ("A", "T", false, false)]);
        }

        // Missing lookups Item(-1), Item(Count), Item("NoSuchProp") across all 7 cursor tuples -> 0x800A0CC1 (IErrorInfo absent, Errors.Count=0).
        (int Loc, int Cur, int Lck, int ExpectedCount)[] tuples =
        [
            (2, 0, 1, 5),
            (2, 1, 1, 5),
            (2, 1, 3, 5),
            (2, 3, 1, 5),
            (3, 3, 1, 9),
            (3, 3, 3, 9),
            (3, 3, 4, 9),
        ];
        foreach (var t in tuples)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            OkVoid(Put(rs, "CursorLocation", t.Loc));
            OkVoid(Method(rs, "Open", "SELECT ID, A FROM T ORDER BY ID", cn, t.Cur, t.Lck, 1));
            AdoPropertiesObject fp = As<AdoPropertiesObject>(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(rs, "Fields")), "Item", 0)), "Properties"));
            Assert.Equal(t.ExpectedCount, IntVal(Get(fp, "Count")));

            AssertItemNotFoundMiss(Fail(Get(fp, "Item", -1)));
            Assert.Equal(0, ErrorsCount(cn));
            AssertItemNotFoundMiss(Fail(Get(fp, "Item", t.ExpectedCount)));
            Assert.Equal(0, ErrorsCount(cn));
            AssertItemNotFoundMiss(Fail(Get(fp, "Item", "NoSuchProp")));
            Assert.Equal(0, ErrorsCount(cn));

            // Server ForwardOnly Recordset.Properties("NoSuchProp") also fails 0x800A0CC1 (IErrorInfo absent) on ACCDB & MDB.
            if (t.Loc == 2 && t.Cur == 0 && t.Lck == 1)
            {
                AdoPropertiesObject rp = As<AdoPropertiesObject>(Get(rs, "Properties"));
                AssertItemNotFoundMiss(Fail(Get(rp, "Item", "NoSuchProp")));
                Assert.Equal(0, ErrorsCount(cn));
            }
            OkVoid(Method(rs, "Close"));
        }

        OkVoid(Method(cn, "Close"));
    }

    [Theory]
    [InlineData(Q54SrcAccdbSha, "w218-bin-q54.accdb", OledbV2AccdbSha, "w218-bin-v2.accdb")]
    [InlineData(Q54SrcMdbSha, "w218-bin-q54.mdb", OledbV2MdbSha, "w218-bin-v2.mdb")]
    public void BinaryAndOle_Value_ActualSize_AndGetRows_AllCursorsAndRoutes_MatchAccdbAndMdb(
        string q54Sha,
        string q54File,
        string v2Sha,
        string v2File)
    {
        // Replays evidence/r-q121-ado-field-props-and-binary-getrows/binary-getrows-alltypes-accdb (28879229d7.a1),
        // binary-getrows-alltypes-mdb (903d4e2167.a1), binary-getrows-items-routes-accdb (4f957f0be1.a1),
        // and binary-getrows-items-routes-mdb (bfacb77f51.a1).
        byte[] expectedBn1 = [0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB, 0xCC, 0xDD];
        byte[] expectedVb1 = [0xDE, 0xAD, 0xBE, 0xEF];
        byte[] expectedOl1 = [0x10, 0x20, 0x30, 0x40, 0x50, 0x60];

        string q54Path = CopyFixture(q54Sha, q54File);
        ConnectionObject cnQ54 = OpenAce(q54Path, mode: 1);

        (int Loc, int Cur, int Lck, bool HasBm)[] fiveCursors =
        [
            (2, 0, 1, false),
            (2, 1, 1, true),
            (2, 3, 1, true),
            (3, 3, 1, true),
            (3, 3, 4, true),
        ];

        foreach (var c in fiveCursors)
        {
            // 1) Row-by-row ActualSize + Value across row 1 (non-null), row 2 (SQL NULL), row 3 (empty 0-byte -> VT_NULL/0).
            AdoRecordsetObject walk = CreateAdoRecordset();
            OkVoid(Put(walk, "CursorLocation", c.Loc));
            OkVoid(Method(walk, "Open", "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID", cnQ54, c.Cur, c.Lck, 1));
            AdoFieldsObject wf = As<AdoFieldsObject>(Get(walk, "Fields"));
            AdoFieldObject fId = As<AdoFieldObject>(Get(wf, "Item", "ID"));
            AdoFieldObject fBn = As<AdoFieldObject>(Get(wf, "Item", "BN"));
            AdoFieldObject fVb = As<AdoFieldObject>(Get(wf, "Item", "VB"));
            AdoFieldObject fOl = As<AdoFieldObject>(Get(wf, "Item", "OL"));

            Assert.Equal(1, IntVal(Get(fId, "Value")));
            Assert.Equal(8, IntVal(Get(fBn, "ActualSize")));
            Assert.Equal(expectedBn1, BytesOrNullVal(Get(fBn, "Value")));
            Assert.Equal(4, IntVal(Get(fVb, "ActualSize")));
            Assert.Equal(expectedVb1, BytesOrNullVal(Get(fVb, "Value")));
            Assert.Equal(6, IntVal(Get(fOl, "ActualSize")));
            Assert.Equal(expectedOl1, BytesOrNullVal(Get(fOl, "Value")));

            for (int expectedId = 2; expectedId <= 3; expectedId++)
            {
                OkVoid(Method(walk, "MoveNext"));
                Assert.Equal(expectedId, IntVal(Get(fId, "Value")));
                Assert.Equal(0, IntVal(Get(fBn, "ActualSize")));
                Assert.Null(BytesOrNullVal(Get(fBn, "Value")));
                Assert.Equal(0, IntVal(Get(fVb, "ActualSize")));
                Assert.Null(BytesOrNullVal(Get(fVb, "Value")));
                Assert.Equal(0, IntVal(Get(fOl, "ActualSize")));
                Assert.Null(BytesOrNullVal(Get(fOl, "Value")));
            }
            OkVoid(Method(walk, "Close"));

            // 2) GetRows() default, GetRows(1)+GetRows(-1), GetRows(2)+GetRows(4), single named field, VariantArray field lists, and Start=adBookmarkFirst(1).
            AdoRecordsetObject defRs = CreateAdoRecordset();
            OkVoid(Put(defRs, "CursorLocation", c.Loc));
            OkVoid(Method(defRs, "Open", "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID", cnQ54, c.Cur, c.Lck, 1));
            object?[,] defGrid = GridVal(Method(defRs, "GetRows"));
            Assert.Equal(4, defGrid.GetLength(0));
            Assert.Equal(3, defGrid.GetLength(1));
            Assert.Equal(expectedBn1, (byte[])defGrid[1, 0]!);
            Assert.Equal(expectedVb1, (byte[])defGrid[2, 0]!);
            Assert.Equal(expectedOl1, (byte[])defGrid[3, 0]!);
            Assert.Same(DBNull.Value, defGrid[1, 1]);
            Assert.Same(DBNull.Value, defGrid[1, 2]);
            Assert.True(BoolVal(Get(defRs, "EOF")));
            Assert.False(BoolVal(Get(defRs, "BOF")));
            Assert.Equal(-3, IntVal(Get(defRs, "AbsolutePosition")));
            OkVoid(Method(defRs, "Close"));

            AdoRecordsetObject splitRs = CreateAdoRecordset();
            OkVoid(Put(splitRs, "CursorLocation", c.Loc));
            OkVoid(Method(splitRs, "Open", "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID", cnQ54, c.Cur, c.Lck, 1));
            object?[,] p1 = GridVal(Method(splitRs, "GetRows", 1));
            Assert.Equal(1, p1.GetLength(1));
            Assert.Equal(expectedBn1, (byte[])p1[1, 0]!);
            Assert.False(BoolVal(Get(splitRs, "EOF")));
            object?[,] p2 = GridVal(Method(splitRs, "GetRows", -1));
            Assert.Equal(2, p2.GetLength(1));
            Assert.Equal(2, p2[0, 0]);
            Assert.Equal(3, p2[0, 1]);
            Assert.True(BoolVal(Get(splitRs, "EOF")));
            Assert.Equal(-3, IntVal(Get(splitRs, "AbsolutePosition")));
            OkVoid(Method(splitRs, "Close"));

            AdoRecordsetObject bmRs = CreateAdoRecordset();
            OkVoid(Put(bmRs, "CursorLocation", c.Loc));
            OkVoid(Method(bmRs, "Open", "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID", cnQ54, c.Cur, c.Lck, 1));
            if (!c.HasBm)
            {
                Failure bmFail = Fail(Method(bmRs, "GetRows", 2, 1, IdBnFields));
                Assert.Equal(unchecked((int)0x800A0CB3), bmFail.Scode);
                Assert.Equal(BookmarksNotSupportedHelpContext, bmFail.HelpContext);
                Assert.False(BoolVal(Get(bmRs, "EOF")));
                // Single named field & VariantArray without Start succeed on ForwardOnly too.
                object?[,] arrNoStart = GridVal(Method(bmRs, "GetRows", 2, Missing, VbOlFields));
                Assert.Equal(2, arrNoStart.GetLength(0));
                Assert.Equal(2, arrNoStart.GetLength(1));
                Assert.Equal(expectedVb1, (byte[])arrNoStart[0, 0]!);
                Assert.Equal(expectedOl1, (byte[])arrNoStart[1, 0]!);
                Assert.Same(DBNull.Value, arrNoStart[0, 1]);
            }
            else
            {
                object?[,] arr1 = GridVal(Method(bmRs, "GetRows", 2, 1, IdBnFields));
                Assert.Equal(2, arr1.GetLength(0));
                Assert.Equal(2, arr1.GetLength(1));
                Assert.Equal(1, arr1[0, 0]);
                Assert.Equal(expectedBn1, (byte[])arr1[1, 0]!);
                Assert.Equal(2, arr1[0, 1]);
                Assert.Same(DBNull.Value, arr1[1, 1]);

                object?[,] arr2 = GridVal(Method(bmRs, "GetRows", 2, 1, VbOlFields));
                Assert.Equal(expectedVb1, (byte[])arr2[0, 0]!);
                Assert.Equal(expectedOl1, (byte[])arr2[1, 0]!);
            }
            OkVoid(Method(bmRs, "Close"));
        }
        OkVoid(Method(cnQ54, "Close"));

        // 3) Items (fixed BINARY(16) zero-padding + 12000-byte LONGBINARY + adCmdTable + Server/Client Connection.Execute).
        string v2Path = CopyFixture(v2Sha, v2File);
        ConnectionObject cnV2 = OpenAce(v2Path, mode: 1);
        byte[] expectedBin1 = [0x00, 0x03, 0x06, 0x09, 0x0C, 0x0F, 0x12, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        byte[] expectedOle1 = [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09];

        foreach (var c in fiveCursors)
        {
            AdoRecordsetObject tblRs = CreateAdoRecordset();
            OkVoid(Put(tblRs, "CursorLocation", c.Loc));
            OkVoid(Method(tblRs, "Open", "Items", cnV2, c.Cur, c.Lck, 2));
            object?[,] g1 = GridVal(Method(tblRs, "GetRows", 2));
            Assert.Equal(16, g1.GetLength(0));
            Assert.Equal(2, g1.GetLength(1));
            Assert.Equal(expectedOle1, (byte[])g1[8, 0]!);
            Assert.Equal(expectedBin1, (byte[])g1[9, 0]!);
            Assert.Same(DBNull.Value, g1[8, 1]);
            Assert.Same(DBNull.Value, g1[9, 1]);
            object?[,] g2 = GridVal(Method(tblRs, "GetRows", 16));
            Assert.Equal(3, g2.GetLength(1));
            Assert.Same(DBNull.Value, g2[8, 0]); // row 3 empty -> VT_NULL
            Assert.Same(DBNull.Value, g2[9, 0]);
            Assert.Equal(12000, ((byte[])g2[8, 1]!).Length); // row 4 12000-byte LVAL
            Assert.Equal(16, ((byte[])g2[9, 1]!).Length);
            Assert.Same(DBNull.Value, g2[8, 2]); // row 5 empty -> VT_NULL
            Assert.Equal(16, ((byte[])g2[9, 2]!).Length);
            Assert.True(BoolVal(Get(tblRs, "EOF")));
            Assert.Equal(-3, IntVal(Get(tblRs, "AbsolutePosition")));
            OkVoid(Method(tblRs, "Close"));
        }

        // Server & Client Connection.Execute GetRows over Items Bin & B.
        foreach (int loc in new[] { 2, 3 })
        {
            ConnectionObject exCn = OpenAce(v2Path, mode: 1, cursorLocation: loc);
            AdoRecordsetObject exBin = As<AdoRecordsetObject>(Method(exCn, "Execute", "SELECT ID, Bin FROM Items ORDER BY ID", Missing, 1));
            object?[,] eb = GridVal(Method(exBin, "GetRows", -1));
            Assert.Equal(2, eb.GetLength(0));
            Assert.Equal(5, eb.GetLength(1));
            Assert.Equal(expectedBin1, (byte[])eb[1, 0]!);
            Assert.Same(DBNull.Value, eb[1, 1]);
            Assert.Same(DBNull.Value, eb[1, 2]);
            Assert.Equal(-3, IntVal(Get(exBin, "AbsolutePosition")));
            OkVoid(Method(exBin, "Close"));

            AdoRecordsetObject exOle = As<AdoRecordsetObject>(Method(exCn, "Execute", "SELECT ID, B FROM Items ORDER BY ID", Missing, 1));
            object?[,] eo = GridVal(Method(exOle, "GetRows", -1));
            Assert.Equal(expectedOle1, (byte[])eo[1, 0]!);
            Assert.Equal(12000, ((byte[])eo[1, 3]!).Length);
            Assert.Same(DBNull.Value, eo[1, 4]);
            OkVoid(Method(exOle, "Close"));
            OkVoid(Method(exCn, "Close"));
        }

        OkVoid(Method(cnV2, "Close"));
    }

    [Theory]
    [InlineData(Q54SrcAccdbSha, "w218-gz-q54.accdb")]
    [InlineData(Q54SrcMdbSha, "w218-gz-q54.mdb")]
    public void GetRowsZero_AllSixCursors_AllFourStates_AndForwardCacheSizeNeg1_MatchAccdbAndMdb(string sha, string fileName)
    {
        // Replays evidence/r-q121-ado-field-props-and-binary-getrows/getrows-zero-and-edges-accdb (d04897bb98.a1)
        // and evidence/r-q121-ado-field-props-and-binary-getrows/getrows-zero-and-edges-mdb (95642c8ea4.a1).
        string path = CopyFixture(sha, fileName);
        ConnectionObject cn = OpenAce(path);

        (int Loc, int Cur, int Lck, bool Scrollable)[] sixTuples =
        [
            (2, 0, 1, false),
            (2, 1, 1, true),
            (2, 1, 3, true),
            (2, 3, 1, true),
            (3, 3, 1, true),
            (3, 3, 4, true),
        ];

        foreach (var t in sixTuples)
        {
            // Live row: GetRows(0) -> 0x800A0C93, state unchanged, GetRows(1) succeeds.
            AdoRecordsetObject live = CreateAdoRecordset();
            OkVoid(Put(live, "CursorLocation", t.Loc));
            OkVoid(Method(live, "Open", "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID", cn, t.Cur, t.Lck, 1));
            int expectedPos = t.Scrollable ? 1 : -1;
            Assert.Equal(expectedPos, IntVal(Get(live, "AbsolutePosition")));
            Failure fLive = Fail(Method(live, "GetRows", 0));
            Assert.Equal(unchecked((int)0x800A0C93), fLive.Scode);
            Assert.Equal(NotAllowedHelpContext, fLive.HelpContext);
            Assert.False(BoolVal(Get(live, "EOF")));
            Assert.False(BoolVal(Get(live, "BOF")));
            Assert.Equal(expectedPos, IntVal(Get(live, "AbsolutePosition")));
            object?[,] g1 = GridVal(Method(live, "GetRows", 1));
            Assert.Equal(1, g1.GetLength(1));
            Assert.Equal(1, g1[0, 0]);
            OkVoid(Method(live, "Close"));

            // EOF: GetRows(0) -> 0x800A0C93 (not 0x800A0BCD!), EOF=True/BOF=False/AbsPos=-3 unchanged;
            // Start=1 fails 0x800A0CB3 on ForwardOnly and succeeds on scrollable cursors!
            AdoRecordsetObject eofRs = CreateAdoRecordset();
            OkVoid(Put(eofRs, "CursorLocation", t.Loc));
            OkVoid(Method(eofRs, "Open", "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID", cn, t.Cur, t.Lck, 1));
            _ = GridVal(Method(eofRs, "GetRows", -1));
            Assert.True(BoolVal(Get(eofRs, "EOF")));
            Assert.False(BoolVal(Get(eofRs, "BOF")));
            Assert.Equal(-3, IntVal(Get(eofRs, "AbsolutePosition")));
            Failure fEofZero = Fail(Method(eofRs, "GetRows", 0));
            Assert.Equal(unchecked((int)0x800A0C93), fEofZero.Scode);
            Assert.True(BoolVal(Get(eofRs, "EOF")));
            Assert.Equal(-3, IntVal(Get(eofRs, "AbsolutePosition")));
            if (!t.Scrollable)
            {
                Assert.Equal(unchecked((int)0x800A0CB3), Fail(Method(eofRs, "GetRows", -1, 1)).Scode);
            }
            else
            {
                object?[,] restarted = GridVal(Method(eofRs, "GetRows", -1, 1));
                Assert.Equal(3, restarted.GetLength(1));
            }
            OkVoid(Method(eofRs, "Close"));

            // Empty: GetRows(0) -> 0x800A0C93, BOF=True/EOF=True/AbsPos=-1 unchanged, GetRows(-1) -> 0x800A0BCD.
            AdoRecordsetObject emptyRs = CreateAdoRecordset();
            OkVoid(Put(emptyRs, "CursorLocation", t.Loc));
            OkVoid(Method(emptyRs, "Open", "SELECT ID, BN, VB, OL FROM AllTypes WHERE ID < 0 ORDER BY ID", cn, t.Cur, t.Lck, 1));
            Failure fEmpty = Fail(Method(emptyRs, "GetRows", 0));
            Assert.Equal(unchecked((int)0x800A0C93), fEmpty.Scode);
            Assert.True(BoolVal(Get(emptyRs, "EOF")));
            Assert.True(BoolVal(Get(emptyRs, "BOF")));
            Assert.Equal(-1, IntVal(Get(emptyRs, "AbsolutePosition")));
            Assert.Equal(unchecked((int)0x800A0BCD), Fail(Method(emptyRs, "GetRows", -1)).Scode);
            OkVoid(Method(emptyRs, "Close"));

            // BOF (scrollable cursors): MovePrevious -> BOF=True/AbsPos=-2, GetRows(0) -> 0x800A0C93, unchanged.
            if (t.Scrollable)
            {
                AdoRecordsetObject bofRs = CreateAdoRecordset();
                OkVoid(Put(bofRs, "CursorLocation", t.Loc));
                OkVoid(Method(bofRs, "Open", "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID", cn, t.Cur, t.Lck, 1));
                OkVoid(Method(bofRs, "MovePrevious"));
                Assert.True(BoolVal(Get(bofRs, "BOF")));
                Assert.False(BoolVal(Get(bofRs, "EOF")));
                Assert.Equal(-2, IntVal(Get(bofRs, "AbsolutePosition")));
                Assert.Equal(unchecked((int)0x800A0C93), Fail(Method(bofRs, "GetRows", 0)).Scode);
                Assert.Equal(-2, IntVal(Get(bofRs, "AbsolutePosition")));
                Assert.Equal(unchecked((int)0x800A0BCD), Fail(Method(bofRs, "GetRows", -1)).Scode);
                OkVoid(Method(bofRs, "Close"));
            }
        }

        // ForwardOnly CacheSize=-1: each of the 6 first-after-GetRows(0) calls (EOF, BOF, AbsolutePosition, GetRows(1),
        // MoveNext, Field.Value) fails 0x80040E24 (IID_IRowset, Errors.Count=1) and transitions to BOF=True, EOF=True,
        // AbsPos=-1, after which retry GetRows(1) fails 0x800A0BCD (Errors.Count=0).
        foreach (string firstCall in new[] { "EOF", "BOF", "AbsolutePosition", "GetRows", "MoveNext", "FieldValue" })
        {
            AdoRecordsetObject fw = CreateAdoRecordset();
            OkVoid(Put(fw, "CursorLocation", 2));
            OkVoid(Method(fw, "Open", "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID", cn, 0, 1, 1));
            OkVoid(Put(fw, "CacheSize", -1));
            Assert.Equal(unchecked((int)0x800A0C93), Fail(Method(fw, "GetRows", 0)).Scode);

            Failure firstFail = firstCall switch
            {
                "EOF" => Fail(Get(fw, "EOF")),
                "BOF" => Fail(Get(fw, "BOF")),
                "AbsolutePosition" => Fail(Get(fw, "AbsolutePosition")),
                "GetRows" => Fail(Method(fw, "GetRows", 1)),
                "MoveNext" => Fail(Method(fw, "MoveNext")),
                "FieldValue" => Fail(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(fw, "Fields")), "Item", "ID")), "Value")),
                _ => throw new InvalidOperationException(),
            };
            Assert.Equal(unchecked((int)0x80040E24), firstFail.Scode);
            Assert.Equal(AdoObject.IidRowset, firstFail.ErrorInfoIid);
            Assert.Equal(1, ErrorsCount(cn));

            Assert.True(BoolVal(Get(fw, "BOF")));
            Assert.True(BoolVal(Get(fw, "EOF")));
            Assert.Equal(-1, IntVal(Get(fw, "AbsolutePosition")));

            Failure retryFail = Fail(Method(fw, "GetRows", 1));
            Assert.Equal(unchecked((int)0x800A0BCD), retryFail.Scode);
            Assert.Equal(NoCurrentRecordHelpContext, retryFail.HelpContext);
            Assert.Equal(0, ErrorsCount(cn));

            OkVoid(Method(fw, "Close"));
        }

        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void NegativeBoundaries_UnrecordedShapesAndCursors_StayRefusedByName()
    {
        string path = CopyFixture(OledbV2AccdbSha, "w218-neg-v2.accdb");
        ConnectionObject cn = OpenAce(path);

        // 1) Field.Properties unrecorded sources: UNION, Open(Command), adCmdTableDirect, fabricated.
        {
            AdoRecordsetObject unionRs = CreateAdoRecordset();
            OkVoid(Put(unionRs, "CursorLocation", 3));
            OkVoid(Method(unionRs, "Open", "SELECT ID FROM Items UNION SELECT ID FROM Child", cn, 3, 3, 1));
            Failure f = Fail(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(unionRs, "Fields")), "Item", 0)), "Properties"));
            Assert.Equal(HResults.E_NOTIMPL, f.Scode);
            Assert.Contains("NotModelled.AdoFieldPropertiesSource", f.Description, StringComparison.Ordinal);
            OkVoid(Method(unionRs, "Close"));
        }
        {
            AdoCommandObject cmd = CreateAdoCommand();
            OkVoid(PutRef(cmd, "ActiveConnection", cn));
            OkVoid(Put(cmd, "CommandText", "SELECT ID, Bin FROM Items ORDER BY ID"));
            OkVoid(Put(cmd, "CommandType", 1));
            AdoRecordsetObject cmdRs = CreateAdoRecordset();
            OkVoid(Put(cmdRs, "CursorLocation", 3));
            OkVoid(Method(cmdRs, "Open", cmd, Missing, 3, 1));
            Failure fpFail = Fail(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(cmdRs, "Fields")), "Item", 0)), "Properties"));
            Assert.Equal(HResults.E_NOTIMPL, fpFail.Scode);
            Assert.Contains("NotModelled.AdoFieldPropertiesSource", fpFail.Description, StringComparison.Ordinal);
            Failure grFail = Fail(Method(cmdRs, "GetRows", -1));
            Assert.Equal(HResults.E_NOTIMPL, grFail.Scode);
            Assert.Contains("NotModelled.AdoGetRowsBinaryCursor", grFail.Description, StringComparison.Ordinal);
            OkVoid(Method(cmdRs, "Close"));
        }
        {
            AdoRecordsetObject tdRs = CreateAdoRecordset();
            OkVoid(Put(tdRs, "CursorLocation", 2));
            OkVoid(Method(tdRs, "Open", "Items", cn, 1, 3, 512));
            Failure f = Fail(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(tdRs, "Fields")), "Item", 0)), "Properties"));
            Assert.Equal(HResults.E_NOTIMPL, f.Scode);
            Assert.Contains("NotModelled.AdoFieldPropertiesSource", f.Description, StringComparison.Ordinal);
            OkVoid(Method(tdRs, "Close"));
        }

        // 2) Binary GetRows on Client Optimistic (3,3,3) stays NotModelled.AdoGetRowsBinaryCursor.
        {
            AdoRecordsetObject optBin = CreateAdoRecordset();
            OkVoid(Put(optBin, "CursorLocation", 3));
            OkVoid(Method(optBin, "Open", "SELECT ID, Bin FROM Items ORDER BY ID", cn, 3, 3, 1));
            Failure grFail = Fail(Method(optBin, "GetRows", -1));
            Assert.Equal(HResults.E_NOTIMPL, grFail.Scode);
            Assert.Contains("NotModelled.AdoGetRowsBinaryCursor", grFail.Description, StringComparison.Ordinal);
            OkVoid(Method(optBin, "Close"));
        }

        // 3) Unrecorded cursor tuple for Field.Properties: Server Keyset Pessimistic (2, 1, 2).
        {
            AdoRecordsetObject pess = CreateAdoRecordset();
            OkVoid(Put(pess, "CursorLocation", 2));
            OkVoid(Method(pess, "Open", "SELECT ID FROM Items ORDER BY ID", cn, 1, 2, 1));
            Failure f = Fail(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(pess, "Fields")), "Item", 0)), "Properties"));
            Assert.Equal(HResults.E_NOTIMPL, f.Scode);
            Assert.Contains("NotModelled.AdoServerFieldPropertiesCursor", f.Description, StringComparison.Ordinal);
            OkVoid(Method(pess, "Close"));
        }

        // 4) Subquery aliased to a saved query name ("QSel") stays refused (NotModelled.AdoFieldPropertiesSource).
        {
            AdoRecordsetObject subRs = CreateAdoRecordset();
            OkVoid(Put(subRs, "CursorLocation", 3));
            OkVoid(Method(subRs, "Open", "SELECT * FROM (SELECT ID FROM Items) AS QSel", cn, 3, 3, 1));
            Failure f = Fail(Get(As<AdoFieldObject>(Get(As<AdoFieldsObject>(Get(subRs, "Fields")), "Item", 0)), "Properties"));
            Assert.Equal(HResults.E_NOTIMPL, f.Scode);
            Assert.Contains("NotModelled.AdoFieldPropertiesSource", f.Description, StringComparison.Ordinal);
            OkVoid(Method(subRs, "Close"));
        }

        // 5) adCmdTable Binary GetRows on Server Keyset Optimistic (2, 1, 3) stays refused (NotModelled.AdoGetRowsBinaryCursor).
        {
            AdoRecordsetObject tblOpt = CreateAdoRecordset();
            OkVoid(Put(tblOpt, "CursorLocation", 2));
            OkVoid(Method(tblOpt, "Open", "Items", cn, 1, 3, 2));
            Failure grFail = Fail(Method(tblOpt, "GetRows", -1));
            Assert.Equal(HResults.E_NOTIMPL, grFail.Scode);
            Assert.Contains("NotModelled.AdoGetRowsBinaryCursor", grFail.Description, StringComparison.Ordinal);
            OkVoid(Method(tblOpt, "Close"));
        }

        // 6) Unrecorded VariantArray Fields elements (integer ordinals, unknown BSTR) stay E_NOTIMPL.
        {
            AdoRecordsetObject arrRs = CreateAdoRecordset();
            OkVoid(Put(arrRs, "CursorLocation", 3));
            OkVoid(Method(arrRs, "Open", "SELECT ID, Code FROM Items ORDER BY ID", cn, 3, 1, 1));
            Assert.Equal(HResults.E_NOTIMPL, Fail(Method(arrRs, "GetRows", 2, Missing, IntFieldArray)).Scode);
            Assert.Equal(HResults.E_NOTIMPL, Fail(Method(arrRs, "GetRows", 2, Missing, UnknownFieldArray)).Scode);
            OkVoid(Method(arrRs, "Close"));
        }

        // 7) ForwardOnly CacheSize=-1 GetRows(0) at EOF stays NotModelled.AdoGetRowsZero; MDB Keyset (2,1,1) CacheSize=3 GetRows(0) stays NotModelled.AdoGetRowsZero.
        {
            AdoRecordsetObject fwEof = CreateAdoRecordset();
            OkVoid(Put(fwEof, "CursorLocation", 2));
            OkVoid(Method(fwEof, "Open", "SELECT ID FROM Items ORDER BY ID", cn, 0, 1, 1));
            _ = GridVal(Method(fwEof, "GetRows", -1));
            OkVoid(Put(fwEof, "CacheSize", -1));
            Failure f = Fail(Method(fwEof, "GetRows", 0));
            Assert.Equal(HResults.E_NOTIMPL, f.Scode);
            Assert.Contains("NotModelled.AdoGetRowsZero", f.Description, StringComparison.Ordinal);
            OkVoid(Method(fwEof, "Close"));
        }
        {
            string mdbPath = CopyFixture(Q54SrcMdbSha, "w218-neg-q54.mdb");
            ConnectionObject mdbCn = OpenAce(mdbPath);
            AdoRecordsetObject mdbKs = CreateAdoRecordset();
            OkVoid(Put(mdbKs, "CursorLocation", 2));
            OkVoid(Method(mdbKs, "Open", "SELECT ID FROM AllTypes ORDER BY ID", mdbCn, 1, 1, 1));
            OkVoid(Put(mdbKs, "CacheSize", 3));
            Failure f = Fail(Method(mdbKs, "GetRows", 0));
            Assert.Equal(HResults.E_NOTIMPL, f.Scode);
            Assert.Contains("NotModelled.AdoGetRowsZero", f.Description, StringComparison.Ordinal);
            OkVoid(Method(mdbKs, "Close"));
            OkVoid(Method(mdbCn, "Close"));
        }

        // 8) Self-join single-column expression does not falsely merge into source 0's composite key group.
        {
            string catPath = CopyFixture(Cat1AccdbSha, "w218-neg-selfjoin.accdb");
            ConnectionObject catCn = OpenAce(catPath);
            AdoRecordsetObject sj = CreateAdoRecordset();
            OkVoid(Put(sj, "CursorLocation", 3));
            OkVoid(Method(sj, "Open", "SELECT a.K2, b.K1 + 1 AS NextK1 FROM P2 AS a INNER JOIN P2 AS b ON a.K1 = b.K1", catCn, 3, 3, 1));
            AdoFieldsObject sjFields = As<AdoFieldsObject>(Get(sj, "Fields"));
            AssertClientFieldProps(As<AdoFieldObject>(Get(sjFields, "Item", 0)), "K2", "P2", false, false);
            AssertClientFieldProps(As<AdoFieldObject>(Get(sjFields, "Item", 1)), "K1", "P2", false, false);
            OkVoid(Method(sj, "Close"));
            OkVoid(Method(catCn, "Close"));
        }

        OkVoid(Method(cn, "Close"));
    }
}
