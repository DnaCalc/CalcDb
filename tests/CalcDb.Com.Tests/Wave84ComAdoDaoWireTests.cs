using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoParameterObject = CalcDb.Com.Ado.ParameterObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 84 Track 2 COM/ADO/DAO wire parity tests (W-08 / R-ADO-1 / R-DAO-1 / R-WIRE-1):
/// <list type="bullet">
/// <item><c>r-wire/param-select-binary</c> (<c>a1ca51f2e2.a1</c> #4-#107): DAO <c>Parameter.Value</c> &amp; SELECT byte-array
/// readback (including null <c>VT_ARRAY|VT_UI1</c> pointer 0 for empty binary and <c>3061</c> on empty <c>LongBinary</c>).</item>
/// <item><c>r-wire/ado-command-parameters</c> (<c>d94068a715.a1</c> #4-#646): ADO <c>Command</c> typed parameters
/// (<c>adUnsignedTinyInt</c> modulo-256 bind, <c>adSingle</c>/<c>adCurrency</c> overflow &amp; non-finite, <c>adDate</c>
/// range/NaN/second-rounding/<c>-0.25 -> 0.25</c>, odd-byte BSTR truncation on Text/Memo/Binary/Ole, oversize
/// <c>0x800A0D5D -> 0x80040E57</c>, and <c>adBoolean</c> reuse mismatch).</item>
/// <item><c>r-wire/ado-getrows-tags</c> (<c>72efebadee.a1</c> #133-#140): client-cursor Precision-38 Scale-0 <c>DECIMAL</c>
/// 32-bit left-shift readback (with server-cursor non-Lo32 kept refused as <c>NotModelled.AdoPrecision38Decimal</c>).</item>
/// <item><c>r-wire/ado-write-values</c> (<c>68812187b4.a1</c> #268-#396, #454/#464/#474): poisoned <c>AddNew</c> buffer
/// failing subsequent <c>AddNew()</c> (<c>0x80040E21</c> <c>5003020</c> <c>IidRowsetUpdate</c>), valid field puts
/// (<c>0x80040E21</c> <c>5003020</c> <c>IidRowset</c>), and client-conversion failures (<c>0x80040E21</c> <c>1240640</c> Field IID).</item>
/// <item><c>r-q-ado-misc/schema-ids-no-restrictions</c> (<c>f1f79a0408.a1</c> #344, #355): <c>OpenSchema</c>
/// <c>RecordCount</c> = <c>67</c> for <c>adSchemaDBInfoKeywords(30)</c>, <c>16</c> for <c>adSchemaDBInfoLiterals(31)</c>,
/// and <c>-1</c> for other schema rowsets.</item>
/// <item><c>r-expr-1b/route-recordset-filter-sort</c> (<c>b1c42194d1.a1</c> #7-#165): derived DAO <c>Filter</c>/<c>Sort</c>
/// on PK-ordered single-table Dynaset, including per-row <c>CInt(T) = 7</c> <c>3071</c> on <c>MoveNext</c>, <c>Val(T) = 12</c>
/// <c>3464</c> at open, and <c>1/0 = 1</c> <c>11</c> at open.</item>
/// <item><c>r-ado-1b/conn-cs-bare-path</c> (<c>683780018e.a1</c> #4-#39): explicit ACE provider + bare path succeeds,
/// bare path (&gt; 32 chars) under default MSDASQL fails <c>0x80004005</c> (<c>IM010</c>), and short DSNs (&lt;= 32 chars)
/// remain refused as <c>NotModelled.AdoProvider</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave84ComAdoDaoWireTests : ComManagedTestBase
{
    private const string WireParamSha256 = "91890f7a6d18182e1f6588bfc005030f2dfce36c1364c9342b17840a56dfbf56";
    private const string WireBlankSha256 = "6ac3ae9f64871e1a452e80f3164207d81c15619222251c524c527783c76090ef";
    private const string WireDaoSha256 = "76ceb0c44e385678689da7e1bdb328c9c25230c28e1c18475ca13e7b01db85b7";
    private const string AdoMiscMainSha256 = "8ce44b486c3496e0903cdeae890bbe83fc1709ca82f353ca7c0175c34a91fbea";
    private const string Expr1bMainSha256 = "6f70f90da3388c4a27c3c518ba774019a9419ae45c5e5a060bdae5ccc039c337";
    private const string Ado1bMainSha256 = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7";

    private static readonly Guid IidParameter = new("0000150C-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidField = new("00001569-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidCommand = new("0C733A63-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidRowset = new("0C733A7C-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidRowsetUpdate = new("0C733A6D-2A1C-11CE-ADE5-00AA0044773D");

    private static CallResult PutRawVariant(DispatchObject target, string member, NativeVariant value)
    {
        MemberDecl decl = target.Declaration.Member(member, InvokeKind.PropertyPut);
        NativeVariant* slot = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        try
        {
            *slot = value;
            return target.Run(decl, [(nint)slot]);
        }
        finally
        {
            NativeMemory.Free(slot);
        }
    }

    private static CallResult PutByte(DispatchObject target, byte value)
    {
        using OwnedVariant ov = OwnedVariant.FromByte(value);
        return PutRawVariant(target, "Value", *ov.Pointer);
    }

    private static CallResult PutSingle(DispatchObject target, float value)
    {
        using OwnedVariant ov = OwnedVariant.FromSingle(value);
        return PutRawVariant(target, "Value", *ov.Pointer);
    }

    private static CallResult PutOddBstr(DispatchObject target, byte[] rawBytes)
    {
        using OwnedVariant bstr = OwnedVariant.FromBstrBytes(rawBytes);
        return PutRawVariant(target, "Value", *bstr.Pointer);
    }

    private static CallResult PutDateRaw(DispatchObject target, double rawDate)
    {
        using OwnedVariant dv = OwnedVariant.FromDate(rawDate);
        return PutRawVariant(target, "Value", *dv.Pointer);
    }

    private static byte[]? ReadByteArrayResult(CallResult result)
    {
        Assert.Null(result.Failure);
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        try
        {
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
            if (v.Pointer == 0)
            {
                return null;
            }
            (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
            Assert.Single(shape);
            Assert.Equal(0, shape[0].Lower);
            return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, 0), shape[0].Count).ToArray();
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int VariantClear(NativeVariant* pvarg);

    private static object?[,] ExtractGetRowsAllViaDispatch(AdoRecordsetObject rs)
    {
        nint disp;
        Assert.Equal(HResults.S_OK, rs.QueryInterface(ComIids.IDispatch, &disp));
        try
        {
            NativeVariant arg = default;
            arg.Vt = (ushort)VarType.I4;
            arg.Int64 = -1;
            DispParams dp = new() { Args = (nint)(&arg), ArgCount = 1 };
            NativeVariant res = default;
            ExcepInfo excep = default;
            uint argErr = 0;
            Guid iidNull = Guid.Empty;
            var invoke = (delegate* unmanaged[Stdcall]<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint*)(*(nint*)disp + 6 * sizeof(nint)));
            int hr = invoke(disp, 1016, &iidNull, 1033, 1, &dp, &res, &excep, &argErr);
            Assert.Equal(HResults.S_OK, hr);
            try
            {
                Assert.Equal(VarType.Array | VarType.Variant, res.Type);
                nint psa = res.Pointer;
                (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
                Assert.Equal(2, shape.Length);
                int cols = shape[0].Count;
                int rows = shape[1].Count;
                var grid = new object?[cols, rows];
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        NativeVariant* elem = (NativeVariant*)SafeArrays.ElementPointer(psa, c, r);
                        grid[c, r] = DecodeVariant(*elem);
                    }
                }
                return grid;
            }
            finally
            {
                _ = VariantClear(&res);
            }
        }
        finally
        {
            Marshal.Release(disp);
        }
    }

    private static object?[,] ExtractGetRows(CallResult result)
    {
        Assert.Null(result.Failure);
        Assert.NotNull(result.Value);
        try
        {
            NativeVariant* vp = result.Value!.Pointer;
            Assert.Equal(VarType.Array | VarType.Variant, vp->Type);
            nint psa = vp->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            int cols = shape[0].Count;
            int rows = shape[1].Count;
            var grid = new object?[cols, rows];
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    NativeVariant* elem = (NativeVariant*)SafeArrays.ElementPointer(psa, c, r);
                    grid[c, r] = DecodeVariant(*elem);
                }
            }
            return grid;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    private static object? DecodeVariant(NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Null => DBNull.Value,
        VarType.Empty => null,
        VarType.UI1 => *(byte*)&v.Int64,
        VarType.I2 => *(short*)&v.Int64,
        VarType.I4 => *(int*)&v.Int64,
        VarType.R4 => *(float*)&v.Int64,
        VarType.R8 => v.Double,
        VarType.Date => v.Double,
        VarType.Currency => decimal.FromOACurrency(v.Int64),
        VarType.Bool => *(short*)&v.Int64 != 0,
        VarType.Bstr => new string(Bstrs.Chars(v.Pointer)),
        VarType.Decimal => new DecimalValue(
            (byte)v.Reserved1,
            ((byte)(v.Reserved1 >> 8) & 0x80) != 0,
            (uint)(v.Reserved2 | ((uint)v.Reserved3 << 16)),
            unchecked((ulong)v.Int64)),
        VarType.Array | VarType.UI1 => v.Pointer == 0
            ? null
            : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, 0), SafeArrays.Shape(v.Pointer)[0].Count).ToArray(),
        var other => throw new InvalidOperationException($"Unexpected VT {other}"),
    };

    private CallResult FieldValue(DispatchObject recordset, object fieldKey)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(recordset, "Fields")));
        DispatchObject field = Item(fields, fieldKey);
        return Get(field, "Value");
    }

    private static void AssertNotModelled(CallResult res, string expectedName)
    {
        Failure f = Fail(res);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.Contains(expectedName, f.Description);
    }

    private static void AssertProviderFailure(CallResult res, int expectedScode, string expectedSource, int expectedHelpContext, Guid expectedGuid, string? descriptionContains = null)
    {
        Failure f = Fail(res);
        Assert.Equal(expectedScode, f.Scode);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(expectedHelpContext, f.HelpContext);
        Assert.Equal(expectedGuid, f.ErrorInfoIid);
        if (descriptionContains is not null)
        {
            Assert.Contains(descriptionContains, f.Description);
        }
    }

    [Fact]
    public void ParamSelectBinary_Replays_r_wire_param_select_binary()
    {
        // evidence/r-wire/param-select-binary/r-wire.param-select-binary.a1ca51f2e2.a1.json calls #4-#107
        string path = CopyFixture(WireParamSha256, ".accdb");
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: true);

        // 1) PARAMETERS p Binary; SELECT p AS V (DaoType 9, #7-#62)
        DispatchObject qn = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS p Binary; SELECT p AS V")));
        DispatchObject qnp = Recover<DispatchObject>(Ok(Get(qn, "Parameters")));
        DispatchObject qnpv = Item(qnp, 0);
        Assert.Equal(9, Int16Value(Ok(Get(qnpv, "Type"))));

        // #9-#12: empty byte array [0+0] -> Parameter.Value and field V both return null VT_ARRAY|VT_UI1 (pointer 0).
        Ok(Put(qnpv, "Value", Array.Empty<byte>()));
        Assert.Null(ReadByteArrayResult(Get(qnpv, "Value")));
        DispatchObject rs0 = Recover<DispatchObject>(Ok(Method(qn, "OpenRecordset", 4)));
        DispatchObject f0 = Item(Recover<DispatchObject>(Ok(Get(rs0, "Fields"))), 0);
        Assert.Null(ReadByteArrayResult(Get(f0, "Value")));
        Ok(Method(rs0, "Close"));

        // #15-#18: [0+3] 000001
        byte[] b3 = [0x00, 0x00, 0x01];
        Ok(Put(qnpv, "Value", b3));
        Assert.Equal(b3, ReadByteArrayResult(Get(qnpv, "Value")));
        DispatchObject rs1 = Recover<DispatchObject>(Ok(Method(qn, "OpenRecordset", 4)));
        DispatchObject f1 = Item(Recover<DispatchObject>(Ok(Get(rs1, "Fields"))), 0);
        Assert.Equal(b3, ReadByteArrayResult(Get(f1, "Value")));
        Ok(Method(rs1, "Close"));

        // #27-#30: [0+255]
        byte[] b255 = new byte[255];
        for (int i = 0; i < b255.Length; i++)
        {
            b255[i] = (byte)i;
        }
        Ok(Put(qnpv, "Value", b255));
        Assert.Equal(b255, ReadByteArrayResult(Get(qnpv, "Value")));
        DispatchObject rs2 = Recover<DispatchObject>(Ok(Method(qn, "OpenRecordset", 4)));
        DispatchObject f2 = Item(Recover<DispatchObject>(Ok(Get(rs2, "Fields"))), 0);
        Assert.Equal(b255, ReadByteArrayResult(Get(f2, "Value")));
        Ok(Method(rs2, "Close"));

        // #39-#42: VT_BSTR "AB" -> 41 00 42 00
        byte[] abBytes = [0x41, 0x00, 0x42, 0x00];
        Ok(Put(qnpv, "Value", "AB"));
        Assert.Equal(abBytes, ReadByteArrayResult(Get(qnpv, "Value")));
        DispatchObject rs3 = Recover<DispatchObject>(Ok(Method(qn, "OpenRecordset", 4)));
        DispatchObject f3 = Item(Recover<DispatchObject>(Ok(Get(rs3, "Fields"))), 0);
        Assert.Equal(abBytes, ReadByteArrayResult(Get(f3, "Value")));
        Ok(Method(rs3, "Close"));

        // #45-#48: odd-byte VT_BSTR 41 00 42 (3 B) -> raw 3 bytes 41 00 42
        byte[] odd3 = [0x41, 0x00, 0x42];
        Ok(PutOddBstr(qnpv, odd3));
        Assert.Equal(odd3, ReadByteArrayResult(Get(qnpv, "Value")));
        DispatchObject rs4 = Recover<DispatchObject>(Ok(Method(qn, "OpenRecordset", 4)));
        DispatchObject f4 = Item(Recover<DispatchObject>(Ok(Get(rs4, "Fields"))), 0);
        Assert.Equal(odd3, ReadByteArrayResult(Get(f4, "Value")));
        Ok(Method(rs4, "Close"));

        // 2) PARAMETERS p LongBinary; SELECT p AS V (DaoType 11, #63-#105)
        DispatchObject qo = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS p LongBinary; SELECT p AS V")));
        DispatchObject qop = Recover<DispatchObject>(Ok(Get(qo, "Parameters")));
        DispatchObject qopv = Item(qop, 0);
        Assert.Equal(11, Int16Value(Ok(Get(qopv, "Type"))));

        // #66-#68: empty byte array [0+0] -> Parameter.Value returns null SAFEARRAY, OpenRecordset(4) fails DAO 3061 ("DAO.Database").
        Ok(Put(qopv, "Value", Array.Empty<byte>()));
        Assert.Null(ReadByteArrayResult(Get(qopv, "Value")));
        Failure emptyLongBinFail = Fail(Method(qo, "OpenRecordset", 4));
        Assert.Equal(FailureKind.Dao, emptyLongBinFail.Kind);
        Assert.Equal(3061, emptyLongBinFail.Number);
        Assert.Equal("DAO.Database", emptyLongBinFail.Source);
        Assert.Equal("Too few parameters. Expected 1.", emptyLongBinFail.Description);

        // #71-#74: [0+3] 000001
        Ok(Put(qopv, "Value", b3));
        Assert.Equal(b3, ReadByteArrayResult(Get(qopv, "Value")));
        DispatchObject rs5 = Recover<DispatchObject>(Ok(Method(qo, "OpenRecordset", 4)));
        DispatchObject f5 = Item(Recover<DispatchObject>(Ok(Get(rs5, "Fields"))), 0);
        Assert.Equal(b3, ReadByteArrayResult(Get(f5, "Value")));
        Ok(Method(rs5, "Close"));

        // #93-#96: odd-byte VT_BSTR 01 02 03 (3 B) -> raw 3 bytes 01 02 03
        byte[] oddOle = [0x01, 0x02, 0x03];
        Ok(PutOddBstr(qopv, oddOle));
        Assert.Equal(oddOle, ReadByteArrayResult(Get(qopv, "Value")));
        DispatchObject rs6 = Recover<DispatchObject>(Ok(Method(qo, "OpenRecordset", 4)));
        DispatchObject f6 = Item(Recover<DispatchObject>(Ok(Get(rs6, "Fields"))), 0);
        Assert.Equal(oddOle, ReadByteArrayResult(Get(f6, "Value")));
        Ok(Method(rs6, "Close"));

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void AdoCommandParameters_Replays_r_wire_ado_command_parameters()
    {
        // evidence/r-wire/ado-command-parameters/r-wire.ado-command-parameters.d94068a715.a1.json calls #4-#646
        string path = CopyFixture(WireBlankSha256, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path);

        (AdoCommandObject Cmd, AdoParameterObject PId, AdoParameterObject PVal) MakeInsert(string col, int adoType, int? size = null)
        {
            AdoCommandObject cmd = CreateAdoCommand();
            Ok(Put(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandText", $"INSERT INTO W (ID, {col}) VALUES (?, ?)"));
            Ok(Put(cmd, "CommandType", 1));
            DispatchObject ps = Recover<DispatchObject>(Ok(Get(cmd, "Parameters")));
            AdoParameterObject pi = Recover<AdoParameterObject>(Ok(Method(cmd, "CreateParameter", "pI", 3, 1)));
            Ok(Method(ps, "Append", pi));
            AdoParameterObject pv = size is int sz
                ? Recover<AdoParameterObject>(Ok(Method(cmd, "CreateParameter", "pV", adoType, 1, sz)))
                : Recover<AdoParameterObject>(Ok(Method(cmd, "CreateParameter", "pV", adoType, 1)));
            Ok(Method(ps, "Append", pv));
            return (cmd, pi, pv);
        }

        object?[,] ReadBand(string col, int lo, int hi)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", $"SELECT ID, {col} FROM W WHERE ID BETWEEN {lo} AND {hi} ORDER BY ID", cn, 3, 1, 1));
            object?[,] grid = ExtractGetRowsAllViaDispatch(rs);
            Ok(Method(rs, "Close"));
            return grid;
        }

        // 1) adUnsignedTinyInt (17) (#16-#35, #532)
        {
            var (cmd, pi, pv) = MakeInsert("FByte", 17);
            Ok(Put(pi, "Value", 100)); Ok(PutByte(pv, 0)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 101)); Ok(PutByte(pv, 255)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 102)); Ok(Put(pv, "Value", (short)256)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 103)); Ok(Put(pv, "Value", (short)-1)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 104)); Ok(Put(pv, "Value", 1.5)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 105)); Ok(Put(pv, "Value", 2.5)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));

            object?[,] grid = ReadBand("FByte", 100, 199);
            Assert.Equal(6, grid.GetLength(1));
            Assert.Equal((byte)0, grid[1, 0]);
            Assert.Equal((byte)255, grid[1, 1]);
            Assert.Equal((byte)0, grid[1, 2]);
            Assert.Equal((byte)255, grid[1, 3]);
            Assert.Equal((byte)2, grid[1, 4]);
            Assert.Equal((byte)2, grid[1, 5]);
        }

        // 2) adSingle (4) (#109-#158, #562)
        {
            var (cmd, pi, pv) = MakeInsert("FSingle", 4);
            Ok(Put(pi, "Value", 400)); Ok(PutSingle(pv, 0.0f)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 406)); Ok(PutSingle(pv, float.PositiveInfinity));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            Ok(Put(pi, "Value", 407)); Ok(PutSingle(pv, float.NegativeInfinity));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            Ok(Put(pi, "Value", 408)); Ok(PutSingle(pv, float.NaN));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            // #151-#152: 1E+39 overflows adSingle with 0x8002000A Provider, keeping previous NaN so Execute fails 0x80040E21.
            Ok(Put(pi, "Value", 412));
            AssertProviderFailure(Put(pv, "Value", 1e39), unchecked((int)0x8002000A), AdoObject.ProviderSource, 1240640, IidParameter, "Out of present range.");
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            Ok(Put(pi, "Value", 413)); Ok(Put(pv, "Value", 1e-50)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 414)); Ok(Put(pv, "Value", 0.1)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));

            object?[,] grid = ReadBand("FSingle", 400, 499);
            Assert.Equal(3, grid.GetLength(1));
            Assert.Equal(0.0f, grid[1, 0]);
            Assert.Equal(0.0f, grid[1, 1]);
            Assert.Equal(0.1f, grid[1, 2]);
        }

        // 3) adDouble (5) (#170-#216, #572)
        {
            var (cmd, pi, pv) = MakeInsert("FDouble", 5);
            Ok(Put(pi, "Value", 506)); Ok(Put(pv, "Value", double.PositiveInfinity));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            Ok(Put(pi, "Value", 507)); Ok(Put(pv, "Value", double.NegativeInfinity));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            Ok(Put(pi, "Value", 508)); Ok(Put(pv, "Value", double.NaN));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            Ok(Put(pi, "Value", 513)); Ok(PutSingle(pv, 0.1f)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            object?[,] grid = ReadBand("FDouble", 500, 599);
            Assert.Equal(1, grid.GetLength(1));
            Assert.Equal((double)0.1f, grid[1, 0]);
        }

        // 4) adCurrency (6) (#228-#253, #582)
        {
            var (cmd, pi, pv) = MakeInsert("FCurr", 6);
            Ok(Put(pi, "Value", 605)); Ok(Put(pv, "Value", 0.00015)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            // #249-#250: 1e15 overflows adCurrency with 0x8002000A Provider, keeping previous 0.0001 so Execute inserts 606 with 0.0001.
            Ok(Put(pi, "Value", 606));
            AssertProviderFailure(Put(pv, "Value", 1e15), unchecked((int)0x8002000A), AdoObject.ProviderSource, 1240640, IidParameter, "Out of present range.");
            Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 607)); Ok(Put(pv, "Value", "1.23456")); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            object?[,] grid = ReadBand("FCurr", 600, 699);
            Assert.Equal(3, grid.GetLength(1));
            Assert.Equal(0.0001m, grid[1, 0]);
            Assert.Equal(0.0001m, grid[1, 1]);
            Assert.Equal(1.2346m, grid[1, 2]);
        }

        // 5) adDate (7) (#265-#308, #592)
        {
            var (cmd, pi, pv) = MakeInsert("FDate", 7);
            Ok(Put(pi, "Value", 700)); Ok(PutDateRaw(pv, 0.0)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 701)); Ok(PutDateRaw(pv, -657434.0)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 702)); Ok(PutDateRaw(pv, 2958465.999988426)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            // #278 (-657435), #281 (2958466), #302 (Infinity) -> 0x80040E21; #299 (NaN) -> 0x80040E07 (5003071).
            Ok(Put(pi, "Value", 703)); Ok(PutDateRaw(pv, -657435.0));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            // Boundary guard: -657435.999999 (below min date) must also fail 0x80040E21 rather than rolling over to -657434.
            Ok(PutDateRaw(pv, -657435.999999));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            Ok(Put(pi, "Value", 704)); Ok(PutDateRaw(pv, 2958466.0));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            Ok(Put(pi, "Value", 705)); Ok(PutDateRaw(pv, -1.5)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 706)); Ok(PutDateRaw(pv, -0.25)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 707)); Ok(PutDateRaw(pv, 1.5)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 708)); Ok(PutDateRaw(pv, 1.0000000115740741)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 709)); Ok(PutDateRaw(pv, 1.0000057870370371)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 710)); Ok(PutDateRaw(pv, double.NaN));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E07), AdoObject.AceEngineSource, 5003071, IidCommand, "Data type mismatch");
            Ok(Put(pi, "Value", 711)); Ok(PutDateRaw(pv, double.PositiveInfinity));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5000000, IidCommand);
            Ok(Put(pi, "Value", 713)); Ok(Put(pv, "Value", "2024-01-02 03:04:05")); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));

            object?[,] grid = ReadBand("FDate", 700, 799);
            Assert.Equal(9, grid.GetLength(1));
            Assert.Equal(0.0, (double)grid[1, 0]!);
            Assert.Equal(-657434.0, (double)grid[1, 1]!);
            Assert.Equal(2958465.999988426, (double)grid[1, 2]!);
            Assert.Equal(-1.5, (double)grid[1, 3]!);
            Assert.Equal(0.25, (double)grid[1, 4]!);
            Assert.Equal(1.5, (double)grid[1, 5]!);
            Assert.Equal(1.0, (double)grid[1, 6]!);
            Assert.Equal(1.0 + (1.0 / 86400.0), (double)grid[1, 7]!);
            Assert.Equal(45293.0 + (11045.0 / 86400.0), (double)grid[1, 8]!);
        }

        // 6) adVarWChar (202, Size=255) & adLongVarWChar (203, Size=10000) (#320-#409, #602/#612)
        {
            var (cmd, pi, pv) = MakeInsert("FText", 202, 255);
            Ok(Put(pi, "Value", 810)); Ok(PutOddBstr(pv, [0x41])); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 811)); Ok(PutOddBstr(pv, [0x41, 0x00, 0x42])); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 812)); Ok(PutOddBstr(pv, [0xFF, 0xFE, 0xFD])); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 813)); Ok(Put(pv, "Value", new string('x', 255))); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            // #365-#366: 256 chars -> Value fails 0x800A0D5D (ADODB.Parameter), then Execute fails 0x80040E57 (5003163, IidCommand).
            Ok(Put(pi, "Value", 814));
            Failure tooBigPut = Fail(Put(pv, "Value", new string('x', 256)));
            Assert.Equal(unchecked((int)0x800A0D5D), tooBigPut.Scode);
            Assert.Equal("ADODB.Parameter", tooBigPut.Source);
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E57), AdoObject.AceEngineSource, 5003163, IidCommand, "field is too small");

            object?[,] grid = ReadBand("FText", 800, 899);
            Assert.Equal(4, grid.GetLength(1));
            Assert.Equal("", grid[1, 0]);
            Assert.Equal("A", grid[1, 1]);
            // #359/#602: [FF FE FD] truncates to [FF FE], which SQL SELECT QueryTextRoundTrip decodes as "" (empty string).
            Assert.Equal("", grid[1, 2]);
            Assert.Equal(new string('x', 255), grid[1, 3]);

            var (mCmd, mPi, mPv) = MakeInsert("FMemo", 203, 10000);
            Ok(Put(mPi, "Value", 904)); Ok(PutOddBstr(mPv, [0x41])); Ok(Method(mCmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(mPi, "Value", 905)); Ok(PutOddBstr(mPv, [0x41, 0x00, 0x42, 0x00, 0x43])); Ok(Method(mCmd, "Execute", Missing(), Missing(), 129));
            object?[,] mGrid = ReadBand("FMemo", 900, 999);
            Assert.Equal(2, mGrid.GetLength(1));
            Assert.Equal("", mGrid[1, 0]);
            Assert.Equal("AB", mGrid[1, 1]);
        }

        // 7) adVarBinary (204, Size=255) & adLongVarBinary (205, Size=10000) (#421-#477, #622/#632)
        {
            var (cmd, pi, pv) = MakeInsert("FBin", 204, 255);
            Ok(Put(pi, "Value", 1000)); Ok(Put(pv, "Value", Array.Empty<byte>())); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 1001)); Ok(Put(pv, "Value", new byte[] { 0x00, 0x00, 0x01 })); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            // #436-#437: 256 bytes -> Value fails 0x800A0D5D (ADODB.Parameter), then Execute fails 0x80040E57 (5003163, IidCommand).
            Ok(Put(pi, "Value", 1004));
            Failure binTooBig = Fail(Put(pv, "Value", new byte[256]));
            Assert.Equal(unchecked((int)0x800A0D5D), binTooBig.Scode);
            Assert.Equal("ADODB.Parameter", binTooBig.Source);
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E57), AdoObject.AceEngineSource, 5003163, IidCommand, "field is too small");
            // #439-#443: VT_BSTR "AB" -> 41 00 42 00; odd-byte 41 00 42 -> 41 00 (trailing odd byte dropped).
            Ok(Put(pi, "Value", 1005)); Ok(Put(pv, "Value", "AB")); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 1006)); Ok(PutOddBstr(pv, [0x41, 0x00, 0x42])); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));

            object?[,] bGrid = ReadBand("FBin", 1000, 1099);
            Assert.Equal(4, bGrid.GetLength(1));
            Assert.Equal(new byte[255], (byte[])bGrid[1, 0]!);
            Assert.Equal(new byte[] { 0x00, 0x00, 0x01, 0x00 }, ((byte[])bGrid[1, 1]!)[..4]);
            Assert.Equal(new byte[] { 0x41, 0x00, 0x42, 0x00 }, ((byte[])bGrid[1, 2]!)[..4]);
            Assert.Equal(new byte[] { 0x41, 0x00, 0x00, 0x00 }, ((byte[])bGrid[1, 3]!)[..4]);

            var (oCmd, oPi, oPv) = MakeInsert("FOle", 205, 10000);
            // #461/#632: empty [0+0] on adLongVarBinary requires non-null 0-byte LVAL write in CalcDb.Isam; honestly refused.
            Ok(Put(oPi, "Value", 1100)); Ok(Put(oPv, "Value", Array.Empty<byte>()));
            AssertNotModelled(Method(oCmd, "Execute", Missing(), Missing(), 129), "NotModelled.AdoCommandEmptyLongBinary");
            Ok(Put(oPi, "Value", 1101)); Ok(Put(oPv, "Value", new byte[] { 0x00, 0x00, 0x01 })); Ok(Method(oCmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(oPi, "Value", 1104)); Ok(Put(oPv, "Value", "AB")); Ok(Method(oCmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(oPi, "Value", 1105)); Ok(PutOddBstr(oPv, [0x01, 0x02, 0x03])); Ok(Method(oCmd, "Execute", Missing(), Missing(), 129));
            object?[,] oGrid = ReadBand("FOle", 1100, 1199);
            Assert.Equal(3, oGrid.GetLength(1));
            Assert.Equal(new byte[] { 0x00, 0x00, 0x01 }, (byte[])oGrid[1, 0]!);
            Assert.Equal(new byte[] { 0x41, 0x00, 0x42, 0x00 }, (byte[])oGrid[1, 1]!);
            Assert.Equal(new byte[] { 0x01, 0x02 }, (byte[])oGrid[1, 2]!);
        }

        // 8) adBoolean (11) (#489-#523, #642)
        {
            var (cmd, pi, pv) = MakeInsert("FBool", 11);
            Ok(Put(pi, "Value", 1200)); Ok(Put(pv, "Value", true)); Ok(Method(cmd, "Execute", Missing(), Missing(), 129));
            Ok(Put(pi, "Value", 1201)); Ok(Put(pv, "Value", false));
            AssertProviderFailure(Method(cmd, "Execute", Missing(), Missing(), 129), unchecked((int)0x80040E07), AdoObject.AceEngineSource, 5003071, IidCommand, "Data type mismatch");
            DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
            Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
            DispatchObject e0 = Item(errs, 0);
            Assert.Equal(-2147217913, Int32Value(Ok(Get(e0, "Number"))));
            Assert.Equal("3464", TextValue(Ok(Get(e0, "SQLState"))));
            Assert.Equal(-539888598, Int32Value(Ok(Get(e0, "NativeError"))));
        }

        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void AdoGetRowsTags_Precision38ClientCursor_Replays_r_wire_ado_getrows_tags()
    {
        // evidence/r-wire/ado-getrows-tags/r-wire.ado-getrows-tags.72efebadee.a1.json calls #133-#140
        string path = CopyFixture(WireDaoSha256, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT ID, FDec FROM W WHERE ID BETWEEN 1300 AND 1399 ORDER BY ID", cn, 3, 1, 1));
        object?[,] grid = ExtractGetRows(Method(rs, "GetRows", -1));
        Assert.Equal(2, grid.GetLength(0));
        Assert.Equal(10, grid.GetLength(1));

        for (int r = 0; r < 10; r++)
        {
            Assert.Equal(1300 + r, (int)grid[0, r]!);
        }
        Assert.Same(DBNull.Value, grid[1, 0]);
        Assert.Same(DBNull.Value, grid[1, 1]);
        Assert.Same(DBNull.Value, grid[1, 2]);
        Assert.Same(DBNull.Value, grid[1, 3]);
        Assert.Equal(new DecimalValue(0, false, 0xFFFF_FFFFu, 0xFFFF_FFFF_0000_0000UL), (DecimalValue)grid[1, 4]!);
        Assert.Same(DBNull.Value, grid[1, 5]);
        Assert.Equal(new DecimalValue(0, false, 0u, 0UL), (DecimalValue)grid[1, 6]!);
        Assert.Same(DBNull.Value, grid[1, 7]);
        Assert.Same(DBNull.Value, grid[1, 8]);
        Assert.Equal(new DecimalValue(0, false, 0u, 7UL << 32), (DecimalValue)grid[1, 9]!);

        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void AdoWriteValues_PoisonedAddNew_Replays_r_wire_ado_write_values()
    {
        // evidence/r-wire/ado-write-values/r-wire.ado-write-values.68812187b4.a1.json calls #268-#396, #454/#464/#474
        string path = CopyFixture(WireBlankSha256, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject ars = CreateAdoRecordset();
        Ok(Put(ars, "CursorLocation", 2));
        Ok(Method(ars, "Open", "W", cn, 1, 3, 2));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(ars, "Fields")));
        DispatchObject aid = Item(flds, "ID");
        DispatchObject aFText = Item(flds, "FText");
        DispatchObject aFBin = Item(flds, "FBin");
        DispatchObject aFOle = Item(flds, "FOle");

        // #269-#272: odd-byte BSTR on FText fails 5004043 and poisons AddNew; Update fails 5003020 on IidRowsetUpdate.
        Ok(Method(ars, "AddNew"));
        Ok(Put(aid, "Value", 810));
        AssertProviderFailure(PutOddBstr(aFText, [0x41]), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5004043, IidRowset, "UNICODE string is not even");
        AssertProviderFailure(Method(ars, "Update"), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5003020, IidRowsetUpdate, "Update or CancelUpdate without AddNew or Edit.");

        // #273-#276: subsequent AddNew() fails 5003020 on IidRowsetUpdate; field puts (including odd-byte BSTR on FText) fail 5003020 on IidRowset.
        AssertProviderFailure(Method(ars, "AddNew"), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5003020, IidRowsetUpdate, "Update or CancelUpdate without AddNew or Edit.");
        AssertProviderFailure(Put(aid, "Value", 811), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5003020, IidRowset, "Update or CancelUpdate without AddNew or Edit.");
        AssertProviderFailure(PutOddBstr(aFText, [0x41, 0x00, 0x42]), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5003020, IidRowset, "Update or CancelUpdate without AddNew or Edit.");
        AssertProviderFailure(Method(ars, "Update"), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5003020, IidRowsetUpdate);

        // #353, #379, #383: FBin odd-byte hex prefix and FOle "AB" pass client conversion -> 5003020 on IidRowset;
        // FOle non-hex odd-byte BSTR 010203 (#383) fails client conversion -> Provider 0x80040E21 (1240640, Field IID).
        AssertProviderFailure(PutOddBstr(aFBin, [0x41, 0x00, 0x42]), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5003020, IidRowset);
        AssertProviderFailure(Put(aFOle, "Value", "AB"), unchecked((int)0x80040E21), AdoObject.AceEngineSource, 5003020, IidRowset);
        AssertProviderFailure(PutOddBstr(aFOle, [0x01, 0x02, 0x03]), unchecked((int)0x80040E21), AdoObject.ProviderSource, 1240640, IidField, "Multiple-step OLE DB");

        // #395: Close while EditMode == 2 fails 0x800A0C93 (ADODB.Recordset).
        Failure closeFail = Fail(Method(ars, "Close"));
        Assert.Equal(unchecked((int)0x800A0C93), closeFail.Scode);
        Assert.Equal("ADODB.Recordset", closeFail.Source);

        // CancelUpdate cleanly exits AddNew and allows Close.
        Ok(Method(ars, "CancelUpdate"));
        Ok(Method(ars, "Close"));

        // #454/#464/#474: GetRows(-1) on empty band returns 0x800A0BCD.
        AdoRecordsetObject rEmpty = CreateAdoRecordset();
        Ok(Put(rEmpty, "CursorLocation", 3));
        Ok(Method(rEmpty, "Open", "SELECT ID, FOle FROM W WHERE ID BETWEEN 1100 AND 1199 ORDER BY ID", cn, 3, 1, 1));
        Failure emptyRows = Fail(Method(rEmpty, "GetRows", -1));
        Assert.Equal(unchecked((int)0x800A0BCD), emptyRows.Scode);
        Assert.Equal("ADODB.Recordset", emptyRows.Source);
        Ok(Method(rEmpty, "Close"));
        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void OpenSchema_RecordCount_Replays_r_q_ado_misc_schema_ids_no_restrictions()
    {
        // evidence/r-q-ado-misc/schema-ids-no-restrictions/r-q-ado-misc.schema-ids-no-restrictions.f1f79a0408.a1.json #344, #355
        string path = CopyFixture(AdoMiscMainSha256, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path);

        // adSchemaDBInfoKeywords (30) -> RecordCount = 67 (#344)
        AdoRecordsetObject rsKw = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 30)));
        Assert.Equal(67, Int32Value(Ok(Get(rsKw, "RecordCount"))));
        Ok(Method(rsKw, "Close"));

        // adSchemaDBInfoLiterals (31) -> RecordCount = 16 (#355)
        AdoRecordsetObject rsLit = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 31)));
        Assert.Equal(16, Int32Value(Ok(Get(rsLit, "RecordCount"))));
        Ok(Method(rsLit, "Close"));

        // Other schema rowsets keep RecordCount = -1.
        foreach (int schemaId in new[] { 4, 12, 20, 22, 23, 27, 28 })
        {
            AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", schemaId)));
            Assert.Equal(-1, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "Close"));
        }

        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void DaoFilterSort_Replays_r_expr_1b_route_recordset_filter_sort()
    {
        // evidence/r-expr-1b/route-recordset-filter-sort/r-expr-1b.route-recordset-filter-sort.b1c42194d1.a1.json calls #7-#165
        string path = CopyFixture(Expr1bMainSha256, ".accdb");
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: true);
        DispatchObject fr = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, N, T FROM Mx ORDER BY ID", 2)));

        int[] DrainIds(DispatchObject rs)
        {
            List<int> ids = [];
            while (!BoolValue(Ok(Get(rs, "EOF"))))
            {
                ids.Add(Int32Value(Ok(FieldValue(rs, "ID"))));
                Ok(Method(rs, "MoveNext"));
            }
            Ok(Method(rs, "Close"));
            return [.. ids];
        }

        // #8-#13: IsNull(N) -> [2]
        Ok(Put(fr, "Filter", "IsNull(N)"));
        Assert.Equal([2], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));

        // #14-#16: Nz(N, 0) > 0 -> 3085
        Ok(Put(fr, "Filter", "Nz(N, 0) > 0"));
        Failure fNz = Fail(Method(fr, "OpenRecordset"));
        Assert.Equal(3085, fNz.Number);
        Assert.Equal("DAO.Recordset", fNz.Source);

        // #20-#37: Len, InStr, Mid
        Ok(Put(fr, "Filter", "Len(T) > 1"));
        Assert.Equal([2, 5], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Filter", "InStr(T, 'b') > 0"));
        Assert.Equal([2], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Filter", "Mid(T, 1, 1) = 'a'"));
        Assert.Equal([2], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));

        // #38-#40: Format(D, '0') = '3' (unknown field D) -> 3061 Expected 2
        Ok(Put(fr, "Filter", "Format(D, '0') = '3'"));
        Failure fFmt = Fail(Method(fr, "OpenRecordset"));
        Assert.Equal(3061, fFmt.Number);
        Assert.Equal("Too few parameters. Expected 2.", fFmt.Description);

        // #44-#49: CInt(T) = 7 -> opens on ID=1; 3x MoveNext fail 3071 staying on ID=1; 4th MoveNext reaches EOF.
        Ok(Put(fr, "Filter", "CInt(T) = 7"));
        DispatchObject flt6 = Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")));
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Assert.False(BoolValue(Ok(Get(flt6, "EOF"))));
            Assert.Equal(1, Int32Value(Ok(FieldValue(flt6, "ID"))));
            Assert.Equal(7, Int32Value(Ok(FieldValue(flt6, "N"))));
            Assert.Equal("7", TextValue(Ok(FieldValue(flt6, "T"))));
            Failure moveErr = Fail(Method(flt6, "MoveNext"));
            Assert.Equal(FailureKind.Dao, moveErr.Kind);
            Assert.Equal(3071, moveErr.Number);
            Assert.Equal("DAO.Recordset", moveErr.Source);
            Assert.Equal(5003071, moveErr.HelpContext);
            Assert.Contains("typed incorrectly", moveErr.Description);
        }
        Assert.False(BoolValue(Ok(Get(flt6, "EOF"))));
        Assert.Equal(1, Int32Value(Ok(FieldValue(flt6, "ID"))));
        Ok(Method(flt6, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(flt6, "EOF"))));
        Ok(Method(flt6, "Close"));

        // #50-#67: NoSuchFunc, CurDir, Environ -> 3085
        foreach (string undefFilter in new[] { "NoSuchFunc(N) = 1", "CurDir() <> ''", "Environ('R_EXPR_1B_NOVAR') = ''" })
        {
            Ok(Put(fr, "Filter", undefFilter));
            Assert.Equal(3085, Fail(Method(fr, "OpenRecordset")).Number);
        }

        // #68-#73: IIf(IsNull(N), 0, N) < 1 -> [2, 3, 4]
        Ok(Put(fr, "Filter", "IIf(IsNull(N), 0, N) < 1"));
        Assert.Equal([2, 3, 4], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));

        // #74-#76: DateDiff with unknown field DT -> 3061 Expected 2
        Ok(Put(fr, "Filter", "DateDiff('d', DT, #2024-03-05#) > 0"));
        Assert.Equal(3061, Fail(Method(fr, "OpenRecordset")).Number);

        // #80-#82: Val(T) = 12 -> 3464 at OpenRecordset
        Ok(Put(fr, "Filter", "Val(T) = 12"));
        Failure fVal = Fail(Method(fr, "OpenRecordset"));
        Assert.Equal(3464, fVal.Number);
        Assert.Equal("DAO.Recordset", fVal.Source);
        Assert.Equal("Data type mismatch in criteria expression.", fVal.Description);

        // #86-#115: T='', T Is Null, Between, In, Not
        Ok(Put(fr, "Filter", "T = ''"));
        Assert.Equal([3], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Filter", "T Is Null"));
        Assert.Equal([4], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Filter", "N Between -5 And 5"));
        Assert.Equal([3, 4], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Filter", "N In (7, 0)"));
        Assert.Equal([1, 3], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Filter", "Not (N > 0)"));
        Assert.Equal([3, 4], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));

        // #116-#118: 1/0 = 1 -> DAO 11 Division by zero (HelpFile null, HelpContext -1)
        Ok(Put(fr, "Filter", "1/0 = 1"));
        Failure fDiv0 = Fail(Method(fr, "OpenRecordset"));
        Assert.Equal(11, fDiv0.Number);
        Assert.Equal("DAO.Recordset", fDiv0.Source);
        Assert.Equal("Division by zero", fDiv0.Description);
        Assert.Null(fDiv0.HelpFile);
        Assert.Equal(-1, fDiv0.HelpContext);

        // #122-#161: Sort variants
        Ok(Put(fr, "Filter", ""));
        Ok(Put(fr, "Sort", "N"));
        Assert.Equal([2, 4, 3, 1, 5], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Sort", "N DESC"));
        Assert.Equal([5, 1, 3, 4, 2], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Sort", "T, N"));
        Assert.Equal([4, 3, 5, 1, 2], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Sort", "T DESC, ID"));
        Assert.Equal([2, 1, 5, 3, 4], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Sort", "Len(T)"));
        Assert.Equal([4, 3, 1, 2, 5], DrainIds(Recover<DispatchObject>(Ok(Method(fr, "OpenRecordset")))));
        Ok(Put(fr, "Sort", "Nz(N, 0)"));
        Assert.Equal(3085, Fail(Method(fr, "OpenRecordset")).Number);
        Ok(Put(fr, "Sort", "NoSuchField"));
        Failure fNoField = Fail(Method(fr, "OpenRecordset"));
        Assert.Equal(3061, fNoField.Number);
        Assert.Equal("Too few parameters. Expected 2.", fNoField.Description);

        Ok(Method(fr, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void ConnCsBarePath_BookScopeBoundary_r_ado_1b_conn_cs_bare_path()
    {
        // evidence/r-ado-1b/conn-cs-bare-path/r-ado-1b.conn-cs-bare-path.683780018e.a1.json calls #4-#39:
        // Explicit ACE provider + bare path (#16-#29) opens; bare path (> 32 chars) under default MSDASQL (#7, #31)
        // fails 0x80004005 (SQLState="IM010", "Data source name too long", IDBInitialize IErrorInfo), resets
        // ConnectionString to "", keeps State=0 and Provider="MSDASQL", and populates Connection.Errors.
        // Short DSNs (<= 32 chars) stay refused as NotModelled.AdoProvider.
        string path = CopyFixture(Ado1bMainSha256, ".accdb");

        AdoConnectionObject ca = CreateAdoConnection();
        Ok(Put(ca, "ConnectionString", path));
        CallResult caOpen = Method(ca, "Open");
        Assert.NotNull(caOpen.Failure);
        Assert.Equal(FailureKind.Ado, caOpen.Failure!.Kind);
        Assert.Equal(unchecked((int)0x80004005), caOpen.Failure.Scode);
        Assert.Equal("Microsoft OLE DB Provider for ODBC Drivers", caOpen.Failure.Source);
        Assert.Equal("[Microsoft][ODBC Driver Manager] Data source name too long", caOpen.Failure.Description);
        Assert.Equal("", TextValue(Ok(Get(ca, "ConnectionString"))));
        Assert.Equal("MSDASQL", TextValue(Ok(Get(ca, "Provider"))));
        Assert.Equal(0, Int32Value(Ok(Get(ca, "State"))));
        DispatchObject caErrs = Recover<DispatchObject>(Ok(Get(ca, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(caErrs, "Count"))));
        Assert.Equal("IM010", TextValue(Ok(Get(Item(caErrs, 0), "SQLState"))));

        AdoConnectionObject cb = CreateAdoConnection();
        Ok(Put(cb, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        Ok(Put(cb, "ConnectionString", path));
        Ok(Method(cb, "Open"));
        Assert.Equal(1, Int32Value(Ok(Get(cb, "State"))));
        Assert.Equal("Microsoft.ACE.OLEDB.12.0", TextValue(Ok(Get(cb, "Provider"))));
        Assert.Contains($"Data Source={path}", TextValue(Ok(Get(cb, "ConnectionString"))));
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cb, "Errors")));
        Assert.Equal(0, Int32Value(Ok(Get(errs, "Count"))));
        Ok(Method(cb, "Close"));

        AdoConnectionObject cc = CreateAdoConnection();
        CallResult ccOpen = Method(cc, "Open", path, "Admin", "");
        Assert.NotNull(ccOpen.Failure);
        Assert.Equal(FailureKind.Ado, ccOpen.Failure!.Kind);
        Assert.Equal(unchecked((int)0x80004005), ccOpen.Failure.Scode);
        Assert.Equal("Microsoft OLE DB Provider for ODBC Drivers", ccOpen.Failure.Source);
        Assert.Equal("[Microsoft][ODBC Driver Manager] Data source name too long", ccOpen.Failure.Description);
        Assert.Equal("", TextValue(Ok(Get(cc, "ConnectionString"))));
        Assert.Equal("MSDASQL", TextValue(Ok(Get(cc, "Provider"))));
        Assert.Equal(0, Int32Value(Ok(Get(cc, "State"))));

        AdoConnectionObject shortDsn = CreateAdoConnection();
        AssertNotModelled(Method(shortDsn, "Open", "ShortDsnName"), "NotModelled.AdoProvider");
    }
}
