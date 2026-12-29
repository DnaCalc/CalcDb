using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 83 Track 2 COM/DAO wire parity tests (W-08 / R-DAO-1 / R-ERR-1), replaying all 12 sealed
/// <c>r-wire/opt-*</c> (8 cases) and <c>r-wire/ident-*</c> (4 cases) ACE 16 records through <c>IDispatch::Invoke</c>
/// against the frozen repository fixtures (<c>r-wire-blank.accdb</c> and <c>r-wire-dao.accdb</c>):
/// <list type="bullet">
/// <item><c>r-wire/opt-createfield</c> (<c>5ce6417244.a1</c> calls 4–114)</item>
/// <item><c>r-wire/opt-createtabledef</c> (<c>019b129e73.a1</c> calls 4–64)</item>
/// <item><c>r-wire/opt-createworkspace</c> (<c>d39aaed582.a1</c> calls 3–68)</item>
/// <item><c>r-wire/opt-execute</c> (<c>22802202ad.a1</c> calls 4–34)</item>
/// <item><c>r-wire/opt-querydef-calls</c> (<c>6684d05932.a1</c> calls 4–57)</item>
/// <item><c>r-wire/opt-move</c> (<c>dbdd33fb9e.a1</c> calls 4–95)</item>
/// <item><c>r-wire/opt-seek</c> (<c>1d467c55a9.a1</c> calls 4–82)</item>
/// <item><c>r-wire/opt-find-criteria</c> (<c>407916148f.a1</c> calls 4–62)</item>
/// <item><c>r-wire/ident-across-movement</c> (<c>318a1bd53b.a1</c> calls 4–42)</item>
/// <item><c>r-wire/ident-clone-sharing</c> (<c>ad19b325ba.a1</c> calls 4–27)</item>
/// <item><c>r-wire/ident-collections</c> (<c>4aa9e69bd8.a1</c> calls 4–40)</item>
/// <item><c>r-wire/ident-properties</c> (<c>879837c944.a1</c> calls 4–40)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave83ComDaoWireOptIdentTests : IDisposable
{
    private const string WireBlankSha256 = "6ac3ae9f64871e1a452e80f3164207d81c15619222251c524c527783c76090ef";
    private const string WireDaoSha256 = "76ceb0c44e385678689da7e1bdb328c9c25230c28e1c18475ca13e7b01db85b7";

    private sealed class MissingArg;
    private sealed class EmptyArg;
    private sealed class NullArg;
    private sealed class RawBstrArg(byte[] bytes)
    {
        public byte[] Bytes { get; } = bytes;
    }

    private static readonly MissingArg Missing = new();
    private static readonly EmptyArg Empty = new();
    private static readonly NullArg Null = new();

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w83-com-").FullName;
    private readonly List<nint> _held = [];
    private readonly List<OwnedVariant> _owned = [];
    private readonly List<nint> _bstrs = [];

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int GetErrorInfo(uint reserved, out nint errorInfo);

    [DllImport("oleaut32.dll", ExactSpelling = true)]
    private static extern int VariantClear(NativeVariant* pvarg);

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (OwnedVariant ov in _owned)
        {
            ov.Dispose();
        }
        foreach (nint bstr in _bstrs)
        {
            Marshal.FreeBSTR(bstr);
        }
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private DBEngineObject CreateEngine(ulong token)
    {
        var binding = new HostBinding(token, Standalone: true, 0, 0, 0, 0, 0);
        nint enginePtr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(binding, 0, NativeRoute.IidIDispatch, &enginePtr));
        _held.Add(enginePtr);
        return ComObject.Recover<DBEngineObject>(enginePtr);
    }

    private string MaterializeFixture(string sha256, string name)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(sha256));
        return path;
    }

    private DatabaseObject OpenFixture(DBEngineObject engine, string sha256, string name, bool readOnly)
    {
        string path = MaterializeFixture(sha256, name);
        return InvokeObject<DatabaseObject>(engine, "OpenDatabase", InvokeKind.Method, path, false, readOnly);
    }

    private NativeVariant MakeVariant(object? value)
    {
        NativeVariant v = default;
        switch (value)
        {
            case null:
            case EmptyArg:
                v.Vt = (ushort)VarType.Empty;
                break;
            case NullArg:
                v.Vt = (ushort)VarType.Null;
                break;
            case MissingArg:
                v.Vt = (ushort)VarType.Error;
                v.Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND);
                break;
            case byte b:
                v.Vt = (ushort)VarType.UI1;
                v.Int64 = b;
                break;
            case short s:
                v.Vt = (ushort)VarType.I2;
                v.Int64 = (ushort)s;
                break;
            case int i:
                v.Vt = (ushort)VarType.I4;
                v.Int64 = (uint)i;
                break;
            case double d:
                v.Vt = (ushort)VarType.R8;
                v.Double = d;
                break;
            case bool flag:
                v.Vt = (ushort)VarType.Bool;
                v.Int64 = flag ? 0xFFFF : 0;
                break;
            case string text:
                v.Vt = (ushort)VarType.Bstr;
                nint bstr = Marshal.StringToBSTR(text);
                _bstrs.Add(bstr);
                v.Pointer = bstr;
                break;
            case RawBstrArg raw:
                OwnedVariant ov = OwnedVariant.FromBstrBytes(raw.Bytes);
                _owned.Add(ov);
                v = *ov.Pointer;
                break;
            case byte[] bytes:
                nint arr = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
                if (bytes.Length > 0)
                {
                    bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(arr, 0), bytes.Length));
                }
                OwnedVariant arrOv = OwnedVariant.TakeArray(arr, VarType.UI1);
                _owned.Add(arrOv);
                v = *arrOv.Pointer;
                break;
            default:
                throw new NotSupportedException($"Unsupported test argument type {value.GetType()}");
        }
        return v;
    }

    private static void ClearErrorInfo()
    {
        if (GetErrorInfo(0, out nint stale) == HResults.S_OK && stale != 0)
        {
            Marshal.Release(stale);
        }
    }

    private int InvokeRaw(DispatchObject target, string member, InvokeKind kind, NativeVariant* result, ExcepInfo* excep, out bool hasErrorInfo, params object?[] args)
    {
        ClearErrorInfo();
        NativeVariant* reversed = args.Length == 0 ? null : (NativeVariant*)NativeMemory.AllocZeroed((nuint)(args.Length * sizeof(NativeVariant)));
        int propPutId = -3;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                reversed[args.Length - 1 - i] = MakeVariant(args[i]);
            }
            DispParams dp = new()
            {
                Args = (nint)reversed,
                ArgCount = (uint)args.Length,
                NamedArgs = kind == InvokeKind.PropertyPut ? (nint)(&propPutId) : 0,
                NamedArgCount = kind == InvokeKind.PropertyPut ? 1u : 0u,
            };
            uint argErr = 0;
            MemberDecl decl = target.Declaration.Member(member, kind);
            int hr = target.Invoke(decl.MemberId, (ushort)kind, &dp, result, excep, &argErr);
            hasErrorInfo = GetErrorInfo(0, out nint errInfo) == HResults.S_OK && errInfo != 0;
            if (errInfo != 0)
            {
                Marshal.Release(errInfo);
            }
            return hr;
        }
        finally
        {
            if (reversed is not null)
            {
                NativeMemory.Free(reversed);
            }
        }
    }

    private NativeVariant InvokeOk(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        NativeVariant result = default;
        ExcepInfo excep = default;
        int hr = InvokeRaw(target, member, kind, &result, &excep, out _, args);
        if (hr != HResults.S_OK)
        {
            string desc = excep.Description != 0 ? Marshal.PtrToStringBSTR(excep.Description) : "";
            FreeExcep(&excep);
            Assert.Fail($"{target.Declaration.Name}.{member} failed hr=0x{hr:X8} scode=0x{excep.Scode:X8}: {desc}");
        }
        return result;
    }

    private void InvokeVoid(DispatchObject target, string member, InvokeKind kind = InvokeKind.Method, params object?[] args)
    {
        NativeVariant res = InvokeOk(target, member, kind, args);
        Assert.Equal((ushort)VarType.Empty, res.Vt);
    }

    private T InvokeObject<T>(DispatchObject target, string member, InvokeKind kind, params object?[] args) where T : ComObject
    {
        nint ptr = InvokeDispatchPtr(target, member, kind, args);
        return ComObject.Recover<T>(ptr);
    }

    private nint InvokeDispatchPtr(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        NativeVariant res = InvokeOk(target, member, kind, args);
        Assert.Equal((ushort)VarType.Dispatch, res.Vt);
        Assert.NotEqual(0, res.Pointer);
        _held.Add(res.Pointer);
        return res.Pointer;
    }

    private static nint IdentityOf(nint dispatchPtr)
    {
        Guid iidUnknown = ComIids.IUnknown;
        nint unk = 0;
        Assert.Equal(HResults.S_OK, Marshal.QueryInterface(dispatchPtr, in iidUnknown, out unk));
        Marshal.Release(unk);
        return unk;
    }

    private string InvokeText(DispatchObject target, string member, InvokeKind kind = InvokeKind.PropertyGet, params object?[] args)
    {
        NativeVariant res = InvokeOk(target, member, kind, args);
        try
        {
            Assert.Equal((ushort)VarType.Bstr, res.Vt);
            return res.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(res.Pointer);
        }
        finally
        {
            _ = VariantClear(&res);
        }
    }

    private short InvokeInt16(DispatchObject target, string member, InvokeKind kind = InvokeKind.PropertyGet, params object?[] args)
    {
        NativeVariant res = InvokeOk(target, member, kind, args);
        Assert.Equal((ushort)VarType.I2, res.Vt);
        return (short)res.Int64;
    }

    private int InvokeInt32(DispatchObject target, string member, InvokeKind kind = InvokeKind.PropertyGet, params object?[] args)
    {
        NativeVariant res = InvokeOk(target, member, kind, args);
        Assert.Equal((ushort)VarType.I4, res.Vt);
        return (int)res.Int64;
    }

    private bool InvokeBool(DispatchObject target, string member, InvokeKind kind = InvokeKind.PropertyGet, params object?[] args)
    {
        NativeVariant res = InvokeOk(target, member, kind, args);
        Assert.Equal((ushort)VarType.Bool, res.Vt);
        return (short)res.Int64 != 0;
    }

    private byte[] InvokeBytes(DispatchObject target, string member, InvokeKind kind = InvokeKind.PropertyGet, params object?[] args)
    {
        NativeVariant res = InvokeOk(target, member, kind, args);
        try
        {
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), res.Vt);
            Assert.NotEqual(0, res.Pointer);
            (int Lower, int Count)[] shape = SafeArrays.Shape(res.Pointer);
            Assert.Single(shape);
            Assert.Equal(0, shape[0].Lower);
            var copy = new byte[shape[0].Count];
            if (copy.Length > 0)
            {
                new ReadOnlySpan<byte>(SafeArrays.ElementPointer(res.Pointer, 0), copy.Length).CopyTo(copy);
            }
            return copy;
        }
        finally
        {
            _ = VariantClear(&res);
        }
    }

    private void AssertDaoFailure(
        DispatchObject target,
        string member,
        InvokeKind kind,
        int expectedNumber,
        string expectedSource,
        string expectedDescription,
        bool expectErrorInfo,
        string? expectedHelpFile = "jeterr40.chm",
        uint? expectedHelpContext = null,
        params object?[] args)
    {
        NativeVariant result = default;
        ExcepInfo excep = default;
        int hr = InvokeRaw(target, member, kind, &result, &excep, out bool hasErrorInfo, args);
        try
        {
            Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
            Assert.Equal(unchecked((int)0x800A0000) | expectedNumber, excep.Scode);
            Assert.Equal(expectedSource, excep.Source == 0 ? null : Marshal.PtrToStringBSTR(excep.Source));
            Assert.Equal(expectedDescription, excep.Description == 0 ? null : Marshal.PtrToStringBSTR(excep.Description));
            Assert.Equal(expectedHelpFile, excep.HelpFile == 0 ? null : Marshal.PtrToStringBSTR(excep.HelpFile));
            Assert.Equal(expectedHelpContext ?? (uint)(5000000 + expectedNumber), excep.HelpContext);
            Assert.Equal(expectErrorInfo, hasErrorInfo);
        }
        finally
        {
            FreeExcep(&excep);
            _ = VariantClear(&result);
        }
    }

    private void AssertNotModelledInvoke(DispatchObject target, string member, InvokeKind kind, string expectedPrefix, params object?[] args)
    {
        NativeVariant result = default;
        ExcepInfo excep = default;
        int hr = InvokeRaw(target, member, kind, &result, &excep, out _, args);
        try
        {
            Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
            Assert.Equal(HResults.E_NOTIMPL, excep.Scode);
            string desc = excep.Description == 0 ? "" : Marshal.PtrToStringBSTR(excep.Description);
            Assert.StartsWith(expectedPrefix + ":", desc, StringComparison.Ordinal);
        }
        finally
        {
            FreeExcep(&excep);
            _ = VariantClear(&result);
        }
    }

    private static void FreeExcep(ExcepInfo* excep)
    {
        if (excep->Source != 0)
        {
            Marshal.FreeBSTR(excep->Source);
        }
        if (excep->Description != 0)
        {
            Marshal.FreeBSTR(excep->Description);
        }
        if (excep->HelpFile != 0)
        {
            Marshal.FreeBSTR(excep->HelpFile);
        }
    }

    [Fact]
    public void OptCreateField_MatchesOracleWireRecord()
    {
        // evidence/r-wire/opt-createfield/r-wire.opt-createfield.5ce6417244.a1.json calls 4..114
        DBEngineObject eng = CreateEngine(0xDA0_0831);
        DatabaseObject db = OpenFixture(eng, WireBlankSha256, "opt-createfield.accdb", readOnly: false);
        NewTableDefObject tx = InvokeObject<NewTableDefObject>(db, "CreateTableDef", InvokeKind.Method, "TX");

        void AssertFieldOk(string expectedName, short expectedType, int expectedSize, params object?[] args)
        {
            NewFieldObject f = InvokeObject<NewFieldObject>(tx, "CreateField", InvokeKind.Method, args);
            Assert.Equal(expectedName, InvokeText(f, "Name"));
            Assert.Equal(expectedType, InvokeInt16(f, "Type"));
            Assert.Equal(expectedSize, InvokeInt32(f, "Size"));
            Assert.Equal(0, InvokeInt32(f, "Attributes"));
        }

        // #5..#15: omitted and DISP_E_PARAMNOTFOUND
        AssertFieldOk("F0", 0, 0, "F0");
        AssertFieldOk("F1", 0, 0, "F1", Missing, Missing);
        // #17, #23: VT_EMPTY and VT_NULL Type -> 3421 from DAO.TableDef without IErrorInfo
        AssertDaoFailure(tx, "CreateField", InvokeKind.Method, 3421, "DAO.TableDef", "Data type conversion error.", expectErrorInfo: false, args: ["F2", Empty, Empty]);
        AssertDaoFailure(tx, "CreateField", InvokeKind.Method, 3421, "DAO.TableDef", "Data type conversion error.", expectErrorInfo: false, args: ["F3", Null, Null]);
        // #29..#39: Type=10 with omitted/Missing Size
        AssertFieldOk("F4", 10, 0, "F4", 10);
        AssertFieldOk("F5", 10, 0, "F5", 10, Missing);
        // #41, #47: Type=10 with VT_EMPTY / VT_NULL Size -> 3421
        AssertDaoFailure(tx, "CreateField", InvokeKind.Method, 3421, "DAO.TableDef", "Data type conversion error.", expectErrorInfo: false, args: ["F6", 10, Empty]);
        AssertDaoFailure(tx, "CreateField", InvokeKind.Method, 3421, "DAO.TableDef", "Data type conversion error.", expectErrorInfo: false, args: ["F7", 10, Null]);
        // #53..#63: numeric and BSTR Type/Size
        AssertFieldOk("F8", 10, 20, "F8", 10, 20);
        AssertFieldOk("F9", 10, 20, "F9", "10", "20");
        // #65..#69: Missing Type with Size=20 keeps Type=0, Size=0!
        AssertFieldOk("F10", 0, 0, "F10", Missing, 20);
        // #71: VT_EMPTY Type with Size=20 -> 3421
        AssertDaoFailure(tx, "CreateField", InvokeKind.Method, 3421, "DAO.TableDef", "Data type conversion error.", expectErrorInfo: false, args: ["F11", Empty, 20]);
        // #77..#93: fixed-size Long, Memo, OLE
        AssertFieldOk("F12", 4, 4, "F12", 4, 20);
        AssertFieldOk("F13", 12, 0, "F13", 12, 5);
        AssertFieldOk("F14", 11, 0, "F14", 11, Missing);
        // #95, #101: Name = VT_EMPTY / VT_NULL -> 3001
        AssertDaoFailure(tx, "CreateField", InvokeKind.Method, 3001, "DAO.TableDef", "Invalid argument.", expectErrorInfo: false, args: [Empty]);
        AssertDaoFailure(tx, "CreateField", InvokeKind.Method, 3001, "DAO.TableDef", "Invalid argument.", expectErrorInfo: false, args: [Null]);
        // #107..#111: Name = Missing -> ""
        AssertFieldOk("", 0, 0, Missing);

        InvokeVoid(db, "Close");
    }

    [Fact]
    public void OptCreateTableDef_MatchesOracleWireRecord()
    {
        // evidence/r-wire/opt-createtabledef/r-wire.opt-createtabledef.019b129e73.a1.json calls 4..64
        DBEngineObject eng = CreateEngine(0xDA0_0832);
        DatabaseObject db = OpenFixture(eng, WireBlankSha256, "opt-createtabledef.accdb", readOnly: false);

        void AssertDraftOk(string expectedName, params object?[] args)
        {
            NewTableDefObject td = InvokeObject<NewTableDefObject>(db, "CreateTableDef", InvokeKind.Method, args);
            Assert.Equal(expectedName, InvokeText(td, "Name"));
            Assert.Equal(0, InvokeInt32(td, "Attributes"));
            Assert.Equal("", InvokeText(td, "SourceTableName"));
            Assert.Equal("", InvokeText(td, "Connect"));
        }

        AssertDraftOk("T0", "T0");
        AssertDraftOk("T1", "T1", Missing, Missing, Missing);
        // #16, #22: VT_EMPTY / VT_NULL Attributes -> 3001
        AssertDaoFailure(db, "CreateTableDef", InvokeKind.Method, 3001, "DAO.Database", "Invalid argument.", expectErrorInfo: false, args: ["T2", Empty, Empty, Empty]);
        AssertDaoFailure(db, "CreateTableDef", InvokeKind.Method, 3001, "DAO.Database", "Invalid argument.", expectErrorInfo: false, args: ["T3", Null, Null, Null]);
        AssertDraftOk("T4", "T4", 0);
        AssertDraftOk("T5", "T5", 0, "");
        AssertDraftOk("T6", "T6", "0");
        // #46: Name = VT_EMPTY -> ""
        AssertDraftOk("", Empty);
        // #52: Name = VT_NULL -> 3421
        AssertDaoFailure(db, "CreateTableDef", InvokeKind.Method, 3421, "DAO.Database", "Data type conversion error.", expectErrorInfo: false, args: [Null]);
        // #58: Name = Missing -> ""
        AssertDraftOk("", Missing);

        InvokeVoid(db, "Close");
    }

    [Fact]
    public void OptCreateWorkspace_MatchesOracleWireRecord()
    {
        // evidence/r-wire/opt-createworkspace/r-wire.opt-createworkspace.d39aaed582.a1.json calls 3..68
        DBEngineObject eng = CreateEngine(0xDA0_0833);

        void AssertWsOk(string expectedName, params object?[] args)
        {
            WorkspaceObject ws = InvokeObject<WorkspaceObject>(eng, "CreateWorkspace", InvokeKind.Method, args);
            Assert.Equal(expectedName, InvokeText(ws, "Name"));
            Assert.Equal("admin", InvokeText(ws, "UserName"));
            Assert.Equal((short)0, InvokeInt16(ws, "IsolateODBCTrans"));
        }

        // #3..#11: omitted and Missing UseType
        AssertWsOk("w0", "w0", "admin", "");
        AssertWsOk("w1", "w1", "admin", "", Missing);
        // #13: UseType = VT_EMPTY -> 3001 from DAO.DbEngine without IErrorInfo
        AssertDaoFailure(eng, "CreateWorkspace", InvokeKind.Method, 3001, "DAO.DbEngine", "Invalid argument.", expectErrorInfo: false, args: ["w2", "admin", "", Empty]);
        // #18: UseType = VT_NULL -> succeeds as Jet workspace
        AssertWsOk("w3", "w3", "admin", "", Null);
        // #23: Password = Missing -> 3001 with IErrorInfo
        AssertDaoFailure(eng, "CreateWorkspace", InvokeKind.Method, 3001, "DAO.DbEngine", "Invalid argument.", expectErrorInfo: true, args: ["w4", "admin", Missing]);
        // #28: Password = VT_EMPTY -> coerces to "" -> succeeds
        AssertWsOk("w5", "w5", "admin", Empty);
        // #33: Password = VT_NULL -> 3421 with IErrorInfo
        AssertDaoFailure(eng, "CreateWorkspace", InvokeKind.Method, 3421, "DAO.DbEngine", "Data type conversion error.", expectErrorInfo: true, args: ["w6", "admin", Null]);
        // #38: UserName = Missing -> 3001 with IErrorInfo
        AssertDaoFailure(eng, "CreateWorkspace", InvokeKind.Method, 3001, "DAO.DbEngine", "Invalid argument.", expectErrorInfo: true, args: ["w7", Missing, ""]);
        // #43: UserName = VT_EMPTY -> coerces to "" -> 3029 from DAO.Workspace without IErrorInfo
        AssertDaoFailure(eng, "CreateWorkspace", InvokeKind.Method, 3029, "DAO.Workspace", "Not a valid account name or password.", expectErrorInfo: false, args: ["w8", Empty, ""]);
        // #48: UserName = VT_NULL -> 3421 with IErrorInfo
        AssertDaoFailure(eng, "CreateWorkspace", InvokeKind.Method, 3421, "DAO.DbEngine", "Data type conversion error.", expectErrorInfo: true, args: ["w9", Null, ""]);
        // #53..#61: UseType = 2 and "2"
        AssertWsOk("w10", "w10", "admin", "", 2);
        AssertWsOk("w11", "w11", "admin", "", "2");
        // #63: UseType = 1 (dbUseODBC) -> 3847 with HelpFile absent and HelpContext = -1 (4294967295), no IErrorInfo
        AssertDaoFailure(
            eng,
            "CreateWorkspace",
            InvokeKind.Method,
            3847,
            "DAO.DbEngine",
            "ODBCDirect is no longer supported. Rewrite the code to use ADO instead of DAO.",
            expectErrorInfo: false,
            expectedHelpFile: null,
            expectedHelpContext: uint.MaxValue,
            args: ["w12", "admin", "", 1]);
    }

    [Fact]
    public void OptExecute_MatchesOracleWireRecord()
    {
        // evidence/r-wire/opt-execute/r-wire.opt-execute.22802202ad.a1.json calls 4..34
        DBEngineObject eng = CreateEngine(0xDA0_0834);
        DatabaseObject db = OpenFixture(eng, WireBlankSha256, "opt-execute.accdb", readOnly: false);

        InvokeVoid(db, "Execute", args: ["INSERT INTO One (ID) VALUES (10)"]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));
        InvokeVoid(db, "Execute", args: ["INSERT INTO One (ID) VALUES (11)", Missing]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));
        InvokeVoid(db, "Execute", args: ["INSERT INTO One (ID) VALUES (12)", Empty]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));

        // #10..#11: Options = VT_NULL -> 3421 without IErrorInfo, RecordsAffected stays 1
        AssertDaoFailure(db, "Execute", InvokeKind.Method, 3421, "DAO.Database", "Data type conversion error.", expectErrorInfo: false, args: ["INSERT INTO One (ID) VALUES (13)", Null]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));

        InvokeVoid(db, "Execute", args: ["INSERT INTO One (ID) VALUES (14)", 128]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));
        InvokeVoid(db, "Execute", args: ["INSERT INTO One (ID) VALUES (15)", (short)128]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));
        InvokeVoid(db, "Execute", args: ["INSERT INTO One (ID) VALUES (16)", "128"]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));

        // #18..#19: Options = VT_BOOL -1 -> 3001 without IErrorInfo, RecordsAffected stays 1
        AssertDaoFailure(db, "Execute", InvokeKind.Method, 3001, "DAO.Database", "Invalid argument.", expectErrorInfo: false, args: ["INSERT INTO One (ID) VALUES (17)", true]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));

        InvokeVoid(db, "Execute", args: ["INSERT INTO One (ID) VALUES (18)", 0]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));
        InvokeVoid(db, "Execute", args: ["INSERT INTO One (ID) VALUES (19)", 128.0]);
        Assert.Equal(1, InvokeInt32(db, "RecordsAffected"));

        // #24..#25: Query = VT_EMPTY -> coerces to "" -> 3078 without IErrorInfo, RecordsAffected becomes 0
        AssertDaoFailure(
            db,
            "Execute",
            InvokeKind.Method,
            3078,
            "DAO.Database",
            "The Microsoft Access database engine cannot find the input table or query ''. Make sure it exists and that its name is spelled correctly.",
            expectErrorInfo: false,
            args: [Empty]);
        Assert.Equal(0, InvokeInt32(db, "RecordsAffected"));

        // #26..#29: Query = VT_NULL -> 3421 with IErrorInfo; Query = Missing -> 3001 with IErrorInfo
        AssertDaoFailure(db, "Execute", InvokeKind.Method, 3421, "DAO.Database", "Data type conversion error.", expectErrorInfo: true, args: [Null]);
        Assert.Equal(0, InvokeInt32(db, "RecordsAffected"));
        AssertDaoFailure(db, "Execute", InvokeKind.Method, 3001, "DAO.Database", "Invalid argument.", expectErrorInfo: true, args: [Missing]);
        Assert.Equal(0, InvokeInt32(db, "RecordsAffected"));

        // #30..#31: verify inserted rows (13 and 17 were not inserted)
        SelectRecordsetObject rr = InvokeObject<SelectRecordsetObject>(db, "OpenRecordset", InvokeKind.Method, "SELECT ID FROM One ORDER BY ID", 4);
        var ids = new List<int>();
        while (!InvokeBool(rr, "EOF"))
        {
            SelectFieldsObject flds = InvokeObject<SelectFieldsObject>(rr, "Fields", InvokeKind.PropertyGet);
            SelectFieldObject f = InvokeObject<SelectFieldObject>(flds, "Item", InvokeKind.PropertyGet, 0);
            ids.Add(InvokeInt32(f, "Value"));
            InvokeVoid(rr, "MoveNext");
        }
        Assert.Equal([1, 10, 11, 12, 14, 15, 16, 18, 19], ids);
        InvokeVoid(rr, "Close");
        InvokeVoid(db, "Close");
    }

    [Fact]
    public void OptQueryDefCalls_MatchesOracleWireRecord()
    {
        // evidence/r-wire/opt-querydef-calls/r-wire.opt-querydef-calls.6684d05932.a1.json calls 4..57
        DBEngineObject eng = CreateEngine(0xDA0_0835);
        DatabaseObject db = OpenFixture(eng, WireBlankSha256, "opt-querydef-calls.accdb", readOnly: false);

        QueryDefObject qi = InvokeObject<QueryDefObject>(db, "CreateQueryDef", InvokeKind.Method, "", "INSERT INTO One (ID) VALUES (900)");
        InvokeVoid(qi, "Execute");
        Assert.Equal(1, InvokeInt32(qi, "RecordsAffected"));
        InvokeVoid(qi, "Execute", args: [Missing]);
        Assert.Equal(1, InvokeInt32(qi, "RecordsAffected"));
        InvokeVoid(qi, "Execute", args: [Empty]);
        Assert.Equal(1, InvokeInt32(qi, "RecordsAffected"));
        // #11..#12: Options = VT_NULL -> 3421 from DAO.QueryDef without IErrorInfo, RecordsAffected stays 1
        AssertDaoFailure(qi, "Execute", InvokeKind.Method, 3421, "DAO.QueryDef", "Data type conversion error.", expectErrorInfo: false, args: [Null]);
        Assert.Equal(1, InvokeInt32(qi, "RecordsAffected"));
        InvokeVoid(qi, "Execute", args: [128]);
        Assert.Equal(1, InvokeInt32(qi, "RecordsAffected"));
        InvokeVoid(qi, "Execute", args: ["128"]);
        Assert.Equal(1, InvokeInt32(qi, "RecordsAffected"));
        InvokeVoid(qi, "Close");

        QueryDefObject qs = InvokeObject<QueryDefObject>(db, "CreateQueryDef", InvokeKind.Method, "", "SELECT ID FROM One");
        void AssertOpenOk(short expectedType, bool expectedUpdatable, params object?[] args)
        {
            SelectRecordsetObject rs = InvokeObject<SelectRecordsetObject>(qs, "OpenRecordset", InvokeKind.Method, args);
            Assert.Equal(expectedType, InvokeInt16(rs, "Type"));
            Assert.Equal(expectedUpdatable, InvokeBool(rs, "Updatable"));
            InvokeVoid(rs, "Close");
        }

        AssertOpenOk(2, true);
        AssertOpenOk(2, true, Missing, Missing, Missing);
        // #30, #35: VT_EMPTY -> 3001, VT_NULL -> 3421 from DAO.QueryDef without IErrorInfo
        AssertDaoFailure(qs, "OpenRecordset", InvokeKind.Method, 3001, "DAO.QueryDef", "Invalid argument.", expectErrorInfo: false, args: [Empty, Empty, Empty]);
        AssertDaoFailure(qs, "OpenRecordset", InvokeKind.Method, 3421, "DAO.QueryDef", "Data type conversion error.", expectErrorInfo: false, args: [Null, Null, Null]);
        AssertOpenOk(4, false, 4);
        AssertOpenOk(4, false, 4, Missing, Missing);
        AssertOpenOk(2, true, Missing, 0);

        InvokeVoid(qs, "Close");
        InvokeVoid(db, "Close");
    }

    [Fact]
    public void OptMove_MatchesOracleWireRecord()
    {
        // evidence/r-wire/opt-move/r-wire.opt-move.dbdd33fb9e.a1.json calls 4..95
        DBEngineObject eng = CreateEngine(0xDA0_0836);
        DatabaseObject db = OpenFixture(eng, WireDaoSha256, "opt-move.accdb", readOnly: true);
        SelectRecordsetObject rs = InvokeObject<SelectRecordsetObject>(db, "OpenRecordset", InvokeKind.Method, "SELECT ID FROM W ORDER BY ID", 4);
        SelectFieldsObject fl = InvokeObject<SelectFieldsObject>(rs, "Fields", InvokeKind.PropertyGet);
        SelectFieldObject fid = InvokeObject<SelectFieldObject>(fl, "Item", InvokeKind.PropertyGet, "ID");

        void AssertRow(int expectedAbsPos, int expectedId)
        {
            Assert.False(InvokeBool(rs, "BOF"));
            Assert.False(InvokeBool(rs, "EOF"));
            Assert.Equal(expectedAbsPos, InvokeInt32(rs, "AbsolutePosition"));
            Assert.Equal(expectedId, InvokeInt32(fid, "Value"));
        }

        void AssertBof()
        {
            Assert.True(InvokeBool(rs, "BOF"));
            Assert.False(InvokeBool(rs, "EOF"));
            Assert.Equal(-1, InvokeInt32(rs, "AbsolutePosition"));
            AssertDaoFailure(fid, "Value", InvokeKind.PropertyGet, 3021, "DAO.Field", "No current record.", expectErrorInfo: true);
        }

        // #7..#30: Move(2), Move(2, Missing), Move(2, Empty), Move(2, Null)
        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [2]);
        AssertRow(2, 102);

        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [2, Missing]);
        AssertRow(2, 102);

        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [2, Empty]);
        AssertRow(2, 102);

        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [2, Null]);
        AssertRow(2, 102);

        // #31..#36: Move(-1) -> BOF
        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [-1]);
        AssertBof();

        // #37..#54: Move(Missing) -> 3001 + IErrorInfo; Move(Empty) -> 0; Move(Null) -> 3421 + IErrorInfo
        InvokeVoid(rs, "MoveFirst");
        AssertDaoFailure(rs, "Move", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: true, args: [Missing]);
        AssertRow(0, 100);

        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [Empty]);
        AssertRow(0, 100);

        InvokeVoid(rs, "MoveFirst");
        AssertDaoFailure(rs, "Move", InvokeKind.Method, 3421, "DAO.Recordset", "Data type conversion error.", expectErrorInfo: true, args: [Null]);
        AssertRow(0, 100);

        // #55..#78: R8 1.5/2.5 (banker's rounding -> 2), "2" -> 2, Bool -1 -> BOF
        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [1.5]);
        AssertRow(2, 102);

        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [2.5]);
        AssertRow(2, 102);

        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: ["2"]);
        AssertRow(2, 102);

        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [true]);
        AssertBof();

        // #79..#90: empty byte array [0+0] -> omitted; VT_I4 1 -> 3159 without IErrorInfo, stays on row 0
        InvokeVoid(rs, "MoveFirst");
        InvokeVoid(rs, "Move", args: [2, Array.Empty<byte>()]);
        AssertRow(2, 102);

        InvokeVoid(rs, "MoveFirst");
        AssertDaoFailure(rs, "Move", InvokeKind.Method, 3159, "DAO.Recordset", "Not a valid bookmark.", expectErrorInfo: false, args: [2, 1]);
        AssertRow(0, 100);

        InvokeVoid(rs, "Close");
        InvokeVoid(db, "Close");
    }

    [Fact]
    public void OptSeek_MatchesOracleWireRecord()
    {
        // evidence/r-wire/opt-seek/r-wire.opt-seek.1d467c55a9.a1.json calls 4..82
        DBEngineObject eng = CreateEngine(0xDA0_0837);
        DatabaseObject db = OpenFixture(eng, WireDaoSha256, "opt-seek.accdb", readOnly: true);
        RecordsetObject rs = InvokeObject<RecordsetObject>(db, "OpenRecordset", InvokeKind.Method, "W", 1);
        InvokeVoid(rs, "Index", InvokeKind.PropertyPut, "PK_W");
        FieldsObject fl = InvokeObject<FieldsObject>(rs, "Fields", InvokeKind.PropertyGet);
        FieldObject fid = InvokeObject<FieldObject>(fl, "Item", InvokeKind.PropertyGet, "ID");
        Assert.Equal("PK_W", InvokeText(rs, "Index"));

        void AssertFound(int expectedId, params object?[] args)
        {
            InvokeVoid(rs, "Seek", args: args);
            Assert.False(InvokeBool(rs, "NoMatch"));
            Assert.Equal(expectedId, InvokeInt32(fid, "Value"));
        }

        void AssertMiss(params object?[] args)
        {
            InvokeVoid(rs, "Seek", args: args);
            Assert.True(InvokeBool(rs, "NoMatch"));
            AssertDaoFailure(fid, "Value", InvokeKind.PropertyGet, 3021, "DAO.Field", "No current record.", expectErrorInfo: true);
        }

        // #9..#23: I4, BSTR, R8, I2, UI1 matches
        AssertFound(300, "=", 300);
        AssertFound(300, "=", "300");
        AssertFound(300, "=", 300.0);
        AssertFound(300, "=", (short)300);
        AssertFound(100, "=", (byte)100);

        // #24..#35: Null, Empty, Missing (sole key!), Bool -1 -> NoMatch = True, Field.Value -> 3021
        AssertMiss("=", Null);
        AssertMiss("=", Empty);
        AssertMiss("=", Missing);
        AssertMiss("=", true);

        // #36..#41: trailing Missing OK; extra key -> 3250 leaving position 300
        AssertFound(300, "=", 300, Missing, Missing);
        AssertDaoFailure(rs, "Seek", InvokeKind.Method, 3250, "DAO.Recordset", "Could not build key.", expectErrorInfo: false, args: ["=", 300, 1]);
        Assert.False(InvokeBool(rs, "NoMatch"));
        Assert.Equal(300, InvokeInt32(fid, "Value"));

        // #42..#53: >=, >, <=, <
        AssertFound(300, ">=", 300);
        AssertFound(301, ">", 300);
        AssertFound(300, "<=", 300);
        AssertFound(205, "<", 300);

        // #54..#77: bad comparisons leave NoMatch=False and row=205
        AssertDaoFailure(rs, "Seek", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: false, args: ["==", 300]);
        Assert.Equal(205, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "Seek", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: false, args: ["", 300]);
        Assert.Equal(205, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "Seek", InvokeKind.Method, 3421, "DAO.Recordset", "Data type conversion error.", expectErrorInfo: true, args: [Null, 300]);
        Assert.Equal(205, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "Seek", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: false, args: [Empty, 300]);
        Assert.Equal(205, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "Seek", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: true, args: [Missing, 300]);
        Assert.Equal(205, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "Seek", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: false, args: [0, 300]);
        Assert.Equal(205, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "Seek", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: false, args: ["= ", 300]);
        Assert.Equal(205, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "Seek", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: false, args: [new RawBstrArg([0x3D]), 300]);
        Assert.False(InvokeBool(rs, "NoMatch"));
        Assert.Equal(205, InvokeInt32(fid, "Value"));

        InvokeVoid(rs, "Close");
        InvokeVoid(db, "Close");
    }

    [Fact]
    public void OptFindCriteria_MatchesOracleWireRecord()
    {
        // evidence/r-wire/opt-find-criteria/r-wire.opt-find-criteria.407916148f.a1.json calls 4..62
        DBEngineObject eng = CreateEngine(0xDA0_0838);
        DatabaseObject db = OpenFixture(eng, WireDaoSha256, "opt-find-criteria.accdb", readOnly: true);
        SelectRecordsetObject rs = InvokeObject<SelectRecordsetObject>(db, "OpenRecordset", InvokeKind.Method, "SELECT ID, FText FROM W ORDER BY ID", 2);
        SelectFieldsObject fl = InvokeObject<SelectFieldsObject>(rs, "Fields", InvokeKind.PropertyGet);
        SelectFieldObject fid = InvokeObject<SelectFieldObject>(fl, "Item", InvokeKind.PropertyGet, "ID");

        // #7..#9: FindFirst("ID = 305") -> 305
        InvokeVoid(rs, "FindFirst", args: ["ID = 305"]);
        Assert.False(InvokeBool(rs, "NoMatch"));
        Assert.Equal(305, InvokeInt32(fid, "Value"));

        // #10..#12: FindFirst("") -> 3077 without IErrorInfo; NoMatch stays False and cursor moves to first row (100)!
        AssertDaoFailure(rs, "FindFirst", InvokeKind.Method, 3077, "DAO.Recordset", "Syntax error (missing operator) in expression.", expectErrorInfo: false, args: [""]);
        Assert.False(InvokeBool(rs, "NoMatch"));
        Assert.Equal(100, InvokeInt32(fid, "Value"));

        // #13..#33: Null (3421+EI), Empty (3077), Missing (3001+EI), 305 (3001), ID='x' (3464), "ID = 305 AND" (3077), 1-byte BSTR 0x49 (3077)
        AssertDaoFailure(rs, "FindFirst", InvokeKind.Method, 3421, "DAO.Recordset", "Data type conversion error.", expectErrorInfo: true, args: [Null]);
        Assert.Equal(100, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "FindFirst", InvokeKind.Method, 3077, "DAO.Recordset", "Syntax error (missing operator) in expression.", expectErrorInfo: false, args: [Empty]);
        Assert.Equal(100, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "FindFirst", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: true, args: [Missing]);
        Assert.Equal(100, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "FindFirst", InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: false, args: [305]);
        Assert.Equal(100, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "FindFirst", InvokeKind.Method, 3464, "DAO.Recordset", "Data type mismatch in criteria expression.", expectErrorInfo: false, args: ["ID = 'x'"]);
        Assert.Equal(100, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "FindFirst", InvokeKind.Method, 3077, "DAO.Recordset", "Syntax error (missing operator) in expression.", expectErrorInfo: false, args: ["ID = 305 AND"]);
        Assert.Equal(100, InvokeInt32(fid, "Value"));
        AssertDaoFailure(rs, "FindFirst", InvokeKind.Method, 3077, "DAO.Recordset", "Syntax error (missing operator) in expression.", expectErrorInfo: false, args: [new RawBstrArg([0x49])]);
        Assert.Equal(100, InvokeInt32(fid, "Value"));

        // #34..#39: Chr(0) and literal match
        InvokeVoid(rs, "FindFirst", args: ["FText = 'a' & Chr(0) & 'b'"]);
        Assert.False(InvokeBool(rs, "NoMatch"));
        Assert.Equal(803, InvokeInt32(fid, "Value"));

        InvokeVoid(rs, "FindFirst", args: ["FText = 'alpha'"]);
        Assert.False(InvokeBool(rs, "NoMatch"));
        Assert.Equal(801, InvokeInt32(fid, "Value"));

        // #40..#57: FindNext / FindPrevious / FindLast with Null (3421+EI) and Missing (3001+EI) preserve 801
        foreach (string method in new[] { "FindNext", "FindPrevious", "FindLast" })
        {
            AssertDaoFailure(rs, method, InvokeKind.Method, 3421, "DAO.Recordset", "Data type conversion error.", expectErrorInfo: true, args: [Null]);
            Assert.False(InvokeBool(rs, "NoMatch"));
            Assert.Equal(801, InvokeInt32(fid, "Value"));
            AssertDaoFailure(rs, method, InvokeKind.Method, 3001, "DAO.Recordset", "Invalid argument.", expectErrorInfo: true, args: [Missing]);
            Assert.False(InvokeBool(rs, "NoMatch"));
            Assert.Equal(801, InvokeInt32(fid, "Value"));
        }

        InvokeVoid(rs, "Close");
        InvokeVoid(db, "Close");
    }

    [Fact]
    public void IdentAcrossMovement_MatchesOracleWireRecord()
    {
        // evidence/r-wire/ident-across-movement/r-wire.ident-across-movement.318a1bd53b.a1.json calls 4..42
        DBEngineObject eng = CreateEngine(0xDA0_0839);
        DatabaseObject db = OpenFixture(eng, WireDaoSha256, "ident-across-movement.accdb", readOnly: true);
        const string sql = "SELECT ID, FLong FROM W WHERE ID BETWEEN 300 AND 311 ORDER BY ID";

        SelectRecordsetObject rs = InvokeObject<SelectRecordsetObject>(db, "OpenRecordset", InvokeKind.Method, sql, 4);
        nint flPtr = InvokeDispatchPtr(rs, "Fields", InvokeKind.PropertyGet);
        SelectFieldsObject fl = ComObject.Recover<SelectFieldsObject>(flPtr);
        nint faPtr = InvokeDispatchPtr(fl, "Item", InvokeKind.PropertyGet, "FLong");
        SelectFieldObject fa = ComObject.Recover<SelectFieldObject>(faPtr);
        Assert.Equal(int.MinValue, InvokeInt32(fa, "Value"));

        // #8..#27: MoveNext, MoveLast, MoveFirst, Requery all preserve Fields and Field COM identity
        InvokeVoid(rs, "MoveNext");
        nint fl0Ptr = InvokeDispatchPtr(rs, "Fields", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(flPtr), IdentityOf(fl0Ptr));
        nint fa0Ptr = InvokeDispatchPtr(ComObject.Recover<SelectFieldsObject>(fl0Ptr), "Item", InvokeKind.PropertyGet, "FLong");
        Assert.Equal(IdentityOf(faPtr), IdentityOf(fa0Ptr));
        Assert.Equal(int.MaxValue, InvokeInt32(fa, "Value"));
        Assert.Equal(int.MaxValue, InvokeInt32(ComObject.Recover<SelectFieldObject>(fa0Ptr), "Value"));

        InvokeVoid(rs, "MoveLast");
        nint fl1Ptr = InvokeDispatchPtr(rs, "Fields", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(flPtr), IdentityOf(fl1Ptr));
        nint fa1Ptr = InvokeDispatchPtr(ComObject.Recover<SelectFieldsObject>(fl1Ptr), "Item", InvokeKind.PropertyGet, "FLong");
        Assert.Equal(IdentityOf(faPtr), IdentityOf(fa1Ptr));
        Assert.Equal(2, InvokeInt32(fa, "Value"));
        Assert.Equal(2, InvokeInt32(ComObject.Recover<SelectFieldObject>(fa1Ptr), "Value"));

        InvokeVoid(rs, "MoveFirst");
        nint fl2Ptr = InvokeDispatchPtr(rs, "Fields", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(flPtr), IdentityOf(fl2Ptr));
        nint fa2Ptr = InvokeDispatchPtr(ComObject.Recover<SelectFieldsObject>(fl2Ptr), "Item", InvokeKind.PropertyGet, "FLong");
        Assert.Equal(IdentityOf(faPtr), IdentityOf(fa2Ptr));
        Assert.Equal(int.MinValue, InvokeInt32(fa, "Value"));

        InvokeVoid(rs, "Requery");
        nint fl3Ptr = InvokeDispatchPtr(rs, "Fields", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(flPtr), IdentityOf(fl3Ptr));
        nint fa3Ptr = InvokeDispatchPtr(ComObject.Recover<SelectFieldsObject>(fl3Ptr), "Item", InvokeKind.PropertyGet, "FLong");
        Assert.Equal(IdentityOf(faPtr), IdentityOf(fa3Ptr));
        Assert.Equal(int.MinValue, InvokeInt32(fa, "Value"));

        // #28..#31: Clone has distinct Recordset, Fields, and Field identities
        nint rcPtr = InvokeDispatchPtr(rs, "Clone", InvokeKind.Method);
        SelectRecordsetObject rc = ComObject.Recover<SelectRecordsetObject>(rcPtr);
        nint flcPtr = InvokeDispatchPtr(rc, "Fields", InvokeKind.PropertyGet);
        Assert.NotEqual(IdentityOf(flPtr), IdentityOf(flcPtr));
        nint facPtr = InvokeDispatchPtr(ComObject.Recover<SelectFieldsObject>(flcPtr), "Item", InvokeKind.PropertyGet, "FLong");
        Assert.NotEqual(IdentityOf(faPtr), IdentityOf(facPtr));
        Assert.Equal(int.MinValue, InvokeInt32(ComObject.Recover<SelectFieldObject>(facPtr), "Value"));

        // #32..#35: Close invalidates fa (Name 3420 no EI, Value 3420 with EI); rs.Fields() still returns same u4
        InvokeVoid(rs, "Close");
        AssertDaoFailure(fa, "Name", InvokeKind.PropertyGet, 3420, "DAO.Field", "Object invalid or no longer set.", expectErrorInfo: false);
        AssertDaoFailure(fa, "Value", InvokeKind.PropertyGet, 3420, "DAO.Field", "Object invalid or no longer set.", expectErrorInfo: true);
        nint flAfterClose = InvokeDispatchPtr(rs, "Fields", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(flPtr), IdentityOf(flAfterClose));

        // #36..#41: second OpenRecordset has distinct identity; rc still works and closes cleanly
        nint r2Ptr = InvokeDispatchPtr(db, "OpenRecordset", InvokeKind.Method, sql, 4);
        SelectRecordsetObject r2 = ComObject.Recover<SelectRecordsetObject>(r2Ptr);
        nint r2flPtr = InvokeDispatchPtr(r2, "Fields", InvokeKind.PropertyGet);
        Assert.NotEqual(IdentityOf(flPtr), IdentityOf(r2flPtr));
        nint r2faPtr = InvokeDispatchPtr(ComObject.Recover<SelectFieldsObject>(r2flPtr), "Item", InvokeKind.PropertyGet, "FLong");
        Assert.Equal(int.MinValue, InvokeInt32(ComObject.Recover<SelectFieldObject>(r2faPtr), "Value"));

        InvokeVoid(r2, "Close");
        InvokeVoid(rc, "Close");
        InvokeVoid(db, "Close");
    }

    [Fact]
    public void IdentCloneSharing_MatchesOracleWireRecord()
    {
        // evidence/r-wire/ident-clone-sharing/r-wire.ident-clone-sharing.ad19b325ba.a1.json calls 4..27
        DBEngineObject eng = CreateEngine(0xDA0_083A);
        DatabaseObject db = OpenFixture(eng, WireDaoSha256, "ident-clone-sharing.accdb", readOnly: true);
        const string sql = "SELECT ID, FLong FROM W WHERE ID BETWEEN 300 AND 311 ORDER BY ID";

        nint rsPtr = InvokeDispatchPtr(db, "OpenRecordset", InvokeKind.Method, sql, 4);
        SelectRecordsetObject rs = ComObject.Recover<SelectRecordsetObject>(rsPtr);
        nint rcPtr = InvokeDispatchPtr(rs, "Clone", InvokeKind.Method);
        SelectRecordsetObject rc = ComObject.Recover<SelectRecordsetObject>(rcPtr);
        Assert.NotEqual(IdentityOf(rsPtr), IdentityOf(rcPtr));

        // #6..#11: distinct Fields, Field, Properties on parent vs clone
        nint sfPtr = InvokeDispatchPtr(rs, "Fields", InvokeKind.PropertyGet);
        nint cfPtr = InvokeDispatchPtr(rc, "Fields", InvokeKind.PropertyGet);
        Assert.NotEqual(IdentityOf(sfPtr), IdentityOf(cfPtr));
        nint sidPtr = InvokeDispatchPtr(ComObject.Recover<SelectFieldsObject>(sfPtr), "Item", InvokeKind.PropertyGet, "ID");
        nint cidPtr = InvokeDispatchPtr(ComObject.Recover<SelectFieldsObject>(cfPtr), "Item", InvokeKind.PropertyGet, "ID");
        Assert.NotEqual(IdentityOf(sidPtr), IdentityOf(cidPtr));
        nint spPtr = InvokeDispatchPtr(rs, "Properties", InvokeKind.PropertyGet);
        nint cpPtr = InvokeDispatchPtr(rc, "Properties", InvokeKind.PropertyGet);
        Assert.NotEqual(IdentityOf(spPtr), IdentityOf(cpPtr));

        SelectFieldObject sid = ComObject.Recover<SelectFieldObject>(sidPtr);
        SelectFieldObject cid = ComObject.Recover<SelectFieldObject>(cidPtr);

        // #12..#13: initial bookmarks are 01000000 on both
        Assert.Equal([0x01, 0x00, 0x00, 0x00], InvokeBytes(rs, "Bookmark"));
        Assert.Equal([0x01, 0x00, 0x00, 0x00], InvokeBytes(rc, "Bookmark"));

        // #14..#19: independent cursor movement
        InvokeVoid(rs, "MoveLast");
        Assert.Equal(306, InvokeInt32(sid, "Value"));
        Assert.Equal(300, InvokeInt32(cid, "Value"));
        InvokeVoid(rc, "MoveFirst");
        Assert.Equal(306, InvokeInt32(sid, "Value"));
        Assert.Equal(300, InvokeInt32(cid, "Value"));

        // #20..#21: rs Bookmark at last row is 02000000; rc Bookmark at row 0 stays 01000000
        Assert.Equal([0x02, 0x00, 0x00, 0x00], InvokeBytes(rs, "Bookmark"));
        Assert.Equal([0x01, 0x00, 0x00, 0x00], InvokeBytes(rc, "Bookmark"));

        // #22..#27: closing rs invalidates rs (Name -> 3420) while clone rc stays alive and keeps Name = sql
        InvokeVoid(rs, "Close");
        Assert.Equal(300, InvokeInt32(cid, "Value"));
        AssertDaoFailure(rs, "Name", InvokeKind.PropertyGet, 3420, "DAO.Recordset", "Object invalid or no longer set.", expectErrorInfo: false);
        Assert.Equal(sql, InvokeText(rc, "Name"));

        InvokeVoid(rc, "Close");
        InvokeVoid(db, "Close");
    }

    [Fact]
    public void IdentCollections_MatchesOracleWireRecord()
    {
        // evidence/r-wire/ident-collections/r-wire.ident-collections.4aa9e69bd8.a1.json calls 4..40
        DBEngineObject eng = CreateEngine(0xDA0_083B);
        string path = MaterializeFixture(WireDaoSha256, "ident-collections.accdb");
        nint dbPtr = InvokeDispatchPtr(eng, "OpenDatabase", InvokeKind.Method, path, false, true);
        DatabaseObject db = ComObject.Recover<DatabaseObject>(dbPtr);

        // #4..#12: Workspaces, Workspace, Databases, Database identity
        nint ws1Ptr = InvokeDispatchPtr(eng, "Workspaces", InvokeKind.PropertyGet);
        nint ws2Ptr = InvokeDispatchPtr(eng, "Workspaces", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(ws1Ptr), IdentityOf(ws2Ptr));
        WorkspacesObject ws1 = ComObject.Recover<WorkspacesObject>(ws1Ptr);
        WorkspacesObject ws2 = ComObject.Recover<WorkspacesObject>(ws2Ptr);

        nint w1Ptr = InvokeDispatchPtr(ws1, "Item", InvokeKind.PropertyGet, 0);
        nint w2Ptr = InvokeDispatchPtr(ws1, "Item", InvokeKind.PropertyGet, 0);
        nint w3Ptr = InvokeDispatchPtr(ws2, "Item", InvokeKind.PropertyGet, 0);
        Assert.Equal(IdentityOf(w1Ptr), IdentityOf(w2Ptr));
        Assert.Equal(IdentityOf(w1Ptr), IdentityOf(w3Ptr));

        WorkspaceObject w1 = ComObject.Recover<WorkspaceObject>(w1Ptr);
        nint dbs1Ptr = InvokeDispatchPtr(w1, "Databases", InvokeKind.PropertyGet);
        nint dbs2Ptr = InvokeDispatchPtr(w1, "Databases", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(dbs1Ptr), IdentityOf(dbs2Ptr));
        DatabasesObject dbs1 = ComObject.Recover<DatabasesObject>(dbs1Ptr);
        Assert.Equal((short)1, InvokeInt16(dbs1, "Count"));
        nint d0Ptr = InvokeDispatchPtr(dbs1, "Item", InvokeKind.PropertyGet, 0);
        Assert.Equal(IdentityOf(dbPtr), IdentityOf(d0Ptr));

        // #13..#20: QueryDefs, Relations, Errors, Engine.Properties identity
        nint qd1Ptr = InvokeDispatchPtr(db, "QueryDefs", InvokeKind.PropertyGet);
        nint qd2Ptr = InvokeDispatchPtr(db, "QueryDefs", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(qd1Ptr), IdentityOf(qd2Ptr));

        nint rl1Ptr = InvokeDispatchPtr(db, "Relations", InvokeKind.PropertyGet);
        nint rl2Ptr = InvokeDispatchPtr(db, "Relations", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(rl1Ptr), IdentityOf(rl2Ptr));

        nint er1Ptr = InvokeDispatchPtr(eng, "Errors", InvokeKind.PropertyGet);
        nint er2Ptr = InvokeDispatchPtr(eng, "Errors", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(er1Ptr), IdentityOf(er2Ptr));

        nint ep1Ptr = InvokeDispatchPtr(eng, "Properties", InvokeKind.PropertyGet);
        nint ep2Ptr = InvokeDispatchPtr(eng, "Properties", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(ep1Ptr), IdentityOf(ep2Ptr));

        // #21..#27: QueryDef Parameters, Fields, Properties identity (calls 24-25!)
        QueryDefObject q = InvokeObject<QueryDefObject>(db, "CreateQueryDef", InvokeKind.Method, "", "SELECT ID FROM W");
        nint qp1Ptr = InvokeDispatchPtr(q, "Parameters", InvokeKind.PropertyGet);
        nint qp2Ptr = InvokeDispatchPtr(q, "Parameters", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(qp1Ptr), IdentityOf(qp2Ptr));

        nint qf1Ptr = InvokeDispatchPtr(q, "Fields", InvokeKind.PropertyGet);
        nint qf2Ptr = InvokeDispatchPtr(q, "Fields", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(qf1Ptr), IdentityOf(qf2Ptr));

        nint qr1Ptr = InvokeDispatchPtr(q, "Properties", InvokeKind.PropertyGet);
        nint qr2Ptr = InvokeDispatchPtr(q, "Properties", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(qr1Ptr), IdentityOf(qr2Ptr));

        // #28..#36: Counts
        Assert.Equal((short)1, InvokeInt16(ws1, "Count"));
        Assert.Equal((short)1, InvokeInt16(dbs1, "Count"));
        Assert.Equal((short)0, InvokeInt16(ComObject.Recover<DispatchObject>(qd1Ptr), "Count"));
        Assert.Equal((short)0, InvokeInt16(ComObject.Recover<DispatchObject>(rl1Ptr), "Count"));
        Assert.Equal((short)0, InvokeInt16(ComObject.Recover<DispatchObject>(er1Ptr), "Count"));
        Assert.Equal((short)7, InvokeInt16(ComObject.Recover<DispatchObject>(ep1Ptr), "Count"));
        Assert.Equal((short)0, InvokeInt16(ComObject.Recover<DispatchObject>(qp1Ptr), "Count"));
        Assert.Equal((short)1, InvokeInt16(ComObject.Recover<DispatchObject>(qf1Ptr), "Count"));
        Assert.Equal((short)14, InvokeInt16(ComObject.Recover<DispatchObject>(qr1Ptr), "Count"));

        InvokeVoid(q, "Close");
        Assert.Equal(InvokeText(db, "Name"), InvokeText(ComObject.Recover<DispatchObject>(d0Ptr), "Name"));
        InvokeVoid(db, "Close");
    }

    [Fact]
    public void IdentProperties_MatchesOracleWireRecord()
    {
        // evidence/r-wire/ident-properties/r-wire.ident-properties.879837c944.a1.json calls 4..40
        DBEngineObject eng = CreateEngine(0xDA0_083C);
        DatabaseObject db = OpenFixture(eng, WireDaoSha256, "ident-properties.accdb", readOnly: true);

        SelectRecordsetObject rs = InvokeObject<SelectRecordsetObject>(db, "OpenRecordset", InvokeKind.Method, "SELECT ID, FLong FROM W WHERE ID BETWEEN 300 AND 311 ORDER BY ID", 4);
        SelectFieldsObject fl = InvokeObject<SelectFieldsObject>(rs, "Fields", InvokeKind.PropertyGet);
        SelectFieldObject fa = InvokeObject<SelectFieldObject>(fl, "Item", InvokeKind.PropertyGet, "ID");

        // #7..#14: fa.Properties identity, Count 24, Item("Name") shared identity, Item(0)
        nint p1Ptr = InvokeDispatchPtr(fa, "Properties", InvokeKind.PropertyGet);
        nint p2Ptr = InvokeDispatchPtr(fa, "Properties", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(p1Ptr), IdentityOf(p2Ptr));
        PropertiesObject p1 = ComObject.Recover<PropertiesObject>(p1Ptr);
        PropertiesObject p2 = ComObject.Recover<PropertiesObject>(p2Ptr);
        Assert.Equal((short)24, InvokeInt16(p1, "Count"));
        Assert.Equal((short)24, InvokeInt16(p2, "Count"));

        nint pn1Ptr = InvokeDispatchPtr(p1, "Item", InvokeKind.PropertyGet, "Name");
        nint pn2Ptr = InvokeDispatchPtr(p1, "Item", InvokeKind.PropertyGet, "Name");
        nint pn3Ptr = InvokeDispatchPtr(p2, "Item", InvokeKind.PropertyGet, "Name");
        Assert.Equal(IdentityOf(pn1Ptr), IdentityOf(pn2Ptr));
        Assert.Equal(IdentityOf(pn1Ptr), IdentityOf(pn3Ptr));
        nint poPtr = InvokeDispatchPtr(p1, "Item", InvokeKind.PropertyGet, 0);
        Assert.NotEqual(IdentityOf(pn1Ptr), IdentityOf(poPtr));

        // #15..#27: TableDef.Field.Properties, Database.Properties, TableDef.Properties
        DefinitionCollection tds = InvokeObject<DefinitionCollection>(db, "TableDefs", InvokeKind.PropertyGet);
        TableDefObject td = InvokeObject<TableDefObject>(tds, "Item", InvokeKind.PropertyGet, "W");
        DefinitionCollection tfl = InvokeObject<DefinitionCollection>(td, "Fields", InvokeKind.PropertyGet);
        DefinitionFieldObject tfa = InvokeObject<DefinitionFieldObject>(tfl, "Item", InvokeKind.PropertyGet, "ID");
        nint tpPtr = InvokeDispatchPtr(tfa, "Properties", InvokeKind.PropertyGet);
        Assert.NotEqual(IdentityOf(p1Ptr), IdentityOf(tpPtr));
        nint tpnPtr = InvokeDispatchPtr(ComObject.Recover<PropertiesObject>(tpPtr), "Item", InvokeKind.PropertyGet, "Name");
        Assert.NotEqual(IdentityOf(pn1Ptr), IdentityOf(tpnPtr));

        nint dp1Ptr = InvokeDispatchPtr(db, "Properties", InvokeKind.PropertyGet);
        nint dp2Ptr = InvokeDispatchPtr(db, "Properties", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(dp1Ptr), IdentityOf(dp2Ptr));
        nint dn1Ptr = InvokeDispatchPtr(ComObject.Recover<PropertiesObject>(dp1Ptr), "Item", InvokeKind.PropertyGet, "Name");
        nint dn2Ptr = InvokeDispatchPtr(ComObject.Recover<PropertiesObject>(dp1Ptr), "Item", InvokeKind.PropertyGet, "Name");
        nint dn3Ptr = InvokeDispatchPtr(ComObject.Recover<PropertiesObject>(dp2Ptr), "Item", InvokeKind.PropertyGet, "Name");
        Assert.Equal(IdentityOf(dn1Ptr), IdentityOf(dn2Ptr));
        Assert.Equal(IdentityOf(dn1Ptr), IdentityOf(dn3Ptr));

        nint tdp1Ptr = InvokeDispatchPtr(td, "Properties", InvokeKind.PropertyGet);
        nint tdp2Ptr = InvokeDispatchPtr(td, "Properties", InvokeKind.PropertyGet);
        Assert.Equal(IdentityOf(tdp1Ptr), IdentityOf(tdp2Ptr));

        // #28..#29: rs.Properties() -> Count = 32 on ad-hoc SELECT snapshot
        PropertiesObject rp = InvokeObject<PropertiesObject>(rs, "Properties", InvokeKind.PropertyGet);
        Assert.Equal((short)32, InvokeInt16(rp, "Count"));

        // #30..#37: Names
        Assert.Equal("Name", InvokeText(ComObject.Recover<PropertyObject>(pn1Ptr), "Name"));
        Assert.Equal("Name", InvokeText(ComObject.Recover<PropertyObject>(pn2Ptr), "Name"));
        Assert.Equal("Name", InvokeText(ComObject.Recover<PropertyObject>(pn3Ptr), "Name"));
        Assert.Equal("Value", InvokeText(ComObject.Recover<PropertyObject>(poPtr), "Name"));
        Assert.Equal("Name", InvokeText(ComObject.Recover<PropertyObject>(tpnPtr), "Name"));
        Assert.Equal("Name", InvokeText(ComObject.Recover<PropertyObject>(dn1Ptr), "Name"));
        Assert.Equal("Name", InvokeText(ComObject.Recover<PropertyObject>(dn2Ptr), "Name"));
        Assert.Equal("Name", InvokeText(ComObject.Recover<PropertyObject>(dn3Ptr), "Name"));

        // #38[0..23]: exact 24 built-in names and types
        (string Name, short Type)[] expected =
        [
            ("Value", 4), ("Attributes", 4), ("CollatingOrder", 3), ("Type", 3),
            ("Name", 12), ("OrdinalPosition", 3), ("Size", 4), ("SourceField", 12),
            ("SourceTable", 12), ("ValidateOnSet", 1), ("DataUpdatable", 1), ("ForeignName", 12),
            ("DefaultValue", 12), ("ValidationRule", 12), ("ValidationText", 12), ("Required", 1),
            ("AllowZeroLength", 1), ("AppendOnly", 1), ("Expression", 12), ("FieldSize", 4),
            ("OriginalValue", 4), ("VisibleValue", 4), ("Precision", 4), ("Scale", 4),
        ];
        Assert.Equal((short)expected.Length, InvokeInt16(p1, "Count"));
        for (int i = 0; i < expected.Length; i++)
        {
            PropertyObject prop = InvokeObject<PropertyObject>(p1, "Item", InvokeKind.PropertyGet, i);
            Assert.Equal(expected[i].Name, InvokeText(prop, "Name"));
            Assert.Equal(expected[i].Type, InvokeInt16(prop, "Type"));
        }

        InvokeVoid(rs, "Close");
        InvokeVoid(db, "Close");
    }

    [Fact]
    public void UnrecordedNeighbours_RefusedByName()
    {
        DBEngineObject eng = CreateEngine(0xDA0_083D);
        DatabaseObject db = OpenFixture(eng, WireDaoSha256, "unrecorded-neighbours.accdb", readOnly: true);

        // Attached TableDef.CreateField with VT_EMPTY / VT_NULL refuses by name; draft explicit Type=0 with non-zero Size refuses by name
        DefinitionCollection tds = InvokeObject<DefinitionCollection>(db, "TableDefs", InvokeKind.PropertyGet);
        TableDefObject td = InvokeObject<TableDefObject>(tds, "Item", InvokeKind.PropertyGet, "W");
        AssertNotModelledInvoke(td, "CreateField", InvokeKind.Method, "NotModelled.DaoAttachedCreateFieldArgType", "X", Empty);
        AssertNotModelledInvoke(td, "CreateField", InvokeKind.Method, "NotModelled.DaoAttachedCreateFieldArgType", Empty);
        NewTableDefObject draftTd = InvokeObject<NewTableDefObject>(db, "CreateTableDef", InvokeKind.Method, "DraftZero");
        AssertNotModelledInvoke(draftTd, "CreateField", InvokeKind.Method, "NotModelled.DaoCreateFieldExplicitZeroTypeSize", "X", 0, 20);

        // QueryDef.OpenRecordset with non-missing LockEdit refuses by name
        QueryDefObject q = InvokeObject<QueryDefObject>(db, "CreateQueryDef", InvokeKind.Method, "", "SELECT ID FROM W");
        AssertNotModelledInvoke(q, "OpenRecordset", InvokeKind.Method, "NotModelled.QueryDefOpenRecordsetLockEdit", 4, 0, 2);
        InvokeVoid(q, "Close");

        // Seek(">=", Missing) sole key is recorded in evidence/r-q119-dao-find-seek-recovery/find-empty-args-seek-accdb
        // (empty 0-column key prefix matching first index entry); unrecorded Seek("<", Missing) stays refused by name.
        RecordsetObject tbl = InvokeObject<RecordsetObject>(db, "OpenRecordset", InvokeKind.Method, "W", 1);
        InvokeVoid(tbl, "Index", InvokeKind.PropertyPut, "PK_W");
        InvokeVoid(tbl, "Seek", InvokeKind.Method, ">=", Missing);
        Assert.False(InvokeBool(tbl, "NoMatch"));
        AssertNotModelledInvoke(tbl, "Seek", InvokeKind.Method, "NotModelled.SeekMissingSoleKey", "<", Missing);
        InvokeVoid(tbl, "Close");

        // SelectRecordset Move with non-empty byte-array or BSTR StartBookmark, or Empty/Null on forward-only/dynaset, refuses by name
        SelectRecordsetObject snap = InvokeObject<SelectRecordsetObject>(db, "OpenRecordset", InvokeKind.Method, "SELECT ID, FLong FROM W WHERE ID BETWEEN 300 AND 311 ORDER BY ID", 4);
        AssertNotModelledInvoke(snap, "Move", InvokeKind.Method, "NotModelled.QueryRecordsetMoveStartBookmark", 1, new byte[] { 1, 0, 0, 0 });
        AssertNotModelledInvoke(snap, "Move", InvokeKind.Method, "NotModelled.QueryRecordsetMoveStartBookmark", 1, "");

        // Ordered SELECT snapshot Bookmark on intermediate row or on last row reached by walking intermediate rows refuses by name
        Assert.Equal([0x01, 0x00, 0x00, 0x00], InvokeBytes(snap, "Bookmark"));
        InvokeVoid(snap, "MoveNext");
        AssertNotModelledInvoke(snap, "Bookmark", InvokeKind.PropertyGet, "NotModelled.QueryRecordsetBookmark");
        InvokeVoid(snap, "MoveLast");
        AssertNotModelledInvoke(snap, "Bookmark", InvokeKind.PropertyGet, "NotModelled.QueryRecordsetBookmark");
        InvokeVoid(snap, "Close");

        // Forward-only SELECT Move with non-Missing StartBookmark refuses by name
        SelectRecordsetObject fwd = InvokeObject<SelectRecordsetObject>(db, "OpenRecordset", InvokeKind.Method, "SELECT ID FROM W ORDER BY ID", 8);
        AssertNotModelledInvoke(fwd, "Move", InvokeKind.Method, "NotModelled.QueryRecordsetMoveStartBookmark", 1, Empty);
        InvokeVoid(fwd, "Close");

        // Ad-hoc SELECT dynaset Properties and Move with non-Missing StartBookmark refuse by name
        SelectRecordsetObject dyn = InvokeObject<SelectRecordsetObject>(db, "OpenRecordset", InvokeKind.Method, "SELECT ID FROM W ORDER BY ID", 2);
        AssertNotModelledInvoke(dyn, "Properties", InvokeKind.PropertyGet, "NotModelled.QueryRecordsetProperties");
        AssertNotModelledInvoke(dyn, "Move", InvokeKind.Method, "NotModelled.QueryRecordsetMoveStartBookmark", 1, Empty);
        InvokeVoid(dyn, "Close");

        InvokeVoid(db, "Close");
    }
}
