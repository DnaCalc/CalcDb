using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 30 COM DAO/ADO behavioral parity tests covering:
/// <list type="bullet">
/// <item><c>r-cursor-1b/edit-pending-ops</c> (#961-#976): <c>AddNew</c> + <c>BeginTrans</c> + <c>Rollback</c> discards buffer, sets <c>EditMode = 0</c>, leaves <c>Field.Value</c> returning <c>VT_NULL</c>, and fails <c>CancelUpdate</c> <c>3020</c>; <c>MoveNext</c> clears the post-<c>AddNew</c> null state per the <c>#690</c> navigation rule.</item>
/// <item><c>r-dao-1b/property-append-all-types</c> (#148, #159): <c>CreateProperty(..., 16 /*dbBigInt*/, ...)</c> and <c>Property.Type = 16</c> fail <c>3035</c> (<c>0x800A0BDB</c>) from <c>DAO.Property</c> with <c>helpFile = null</c>, <c>helpContext = 0xFFFFFFFF</c> (<c>-1</c>), and no <c>IErrorInfo</c>; <c>dbDecimal</c> (<c>20</c>) encodes 16-byte <c>tagDEC</c> and reads back <c>VT_DECIMAL 0</c>.</item>
/// <item><c>r-fix-wire-ado/ado-write-values-text-binary</c> (#948-#1029, #1204-#1245) &amp; <c>r-ado-1b/fields-assign-conversion</c> (#183): oversized 256-byte <c>UI1[]</c> <c>3163</c> + <c>Update()</c> <c>Provider</c> <c>0x80040E21</c>; hex <c>VT_BSTR "AB"</c> into <c>FBin</c>/<c>FOle</c> decodes to <c>0xAB</c>; odd-byte hex-prefix BSTR <c>410042</c> into <c>FBin</c> stores <c>VT_NULL</c>; non-hex/odd-hex BSTRs fail <c>Provider</c> <c>0x80040E21</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave30ComDaoAdoBehTests : IDisposable
{
    private const string Cursor1bMainAccdb = "47f8fa36bfcd0df6185061dc39e47fd46cdac20f372942f9a8ff3a177a8bfbf6";
    private const string Dao1bRichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95";
    private const string WireBlankAccdb = "6ac3ae9f64871e1a452e80f3164207d81c15619222251c524c527783c76090ef";

    private static readonly Guid IidRowset = new("0C733A7C-2A1C-11CE-ADE5-00AA0044773D");
    private static readonly Guid IidFieldAdo = new("00001569-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidRecordsetAdo = new("00001556-0000-0010-8000-00AA006D2EA4");

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA03_0000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD03_0000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _adoConnections = [];
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _adoConnections.Count - 1; i >= 0; i--)
        {
            _ = Method(_adoConnections[i], "Close");
        }
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        foreach (nint ptr in _held)
        {
            Marshal.Release(ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
        }
    }

    [Fact]
    public void AddNew_then_BeginTrans_Rollback_reads_Null_then_clears_on_MoveNext()
    {
        // Replays r-cursor-1b/edit-pending-ops (#961-#976):
        // OpenRecordset("F", 2) -> AddNew -> assign -> BeginTrans -> Rollback -> EditMode=0 (#970),
        // e_N.Value=VT_NULL (#974), CancelUpdate=3020 (#975), EditMode=0 (#976);
        // then generalizes via the MoveNext rule (#690) to confirm stored row 1 (ID=2, N=20).
        DatabaseObject db = OpenDao(Cursor1bMainAccdb, readOnly: false);
        DBEngineObject eng = OpenEngine();
        RecordsetObject rs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "F", 2)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Item(flds, "ID");
        DispatchObject fN = Item(flds, "N");

        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 20));
        Ok(Put(fN, "Value", 999));
        Ok(Method(eng, "BeginTrans"));
        Ok(Method(eng, "Rollback"));

        Assert.Equal((short)0, Int16Value(Ok(Get(rs, "EditMode"))));
        Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(VarType.Null, ResultVarType(Ok(Get(fId, "Value"))));
        Assert.Equal(VarType.Null, ResultVarType(Ok(Get(fN, "Value"))));
        AssertDaoError(Method(rs, "CancelUpdate"), 3020, "DAO.Recordset", errorInfo: false);

        Ok(Method(rs, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(fId, "Value"))));
        Assert.Equal(20, Int32Value(Ok(Get(fN, "Value"))));
    }

    [Fact]
    public void CreateProperty_dbBigInt_3035_publishes_null_helpFile_and_uint_max_helpContext()
    {
        // Replays r-dao-1b/property-append-all-types (#148) and draft Property.Type = 16:
        // 3035 (0x800A0BDB) from DAO.Property with helpFile = null, helpContext = 0xFFFFFFFF (-1), no IErrorInfo.
        DatabaseObject db = OpenDao(Dao1bRichAccdb, readOnly: false);

        Failure createFail = Fail(Method(db, "CreateProperty", "AP_bigint", 16, 5));
        Assert.Equal(FailureKind.Dao, createFail.Kind);
        Assert.Equal(3035, createFail.Number);
        Assert.Equal(unchecked((int)0x800A0BDB), createFail.Scode);
        Assert.Equal("DAO.Property", createFail.Source);
        Assert.Equal("System resource exceeded.", createFail.Description);
        Assert.Null(createFail.HelpFile);
        Assert.Equal(unchecked((int)0xFFFFFFFF), createFail.HelpContext);
        Assert.False(createFail.PublishesErrorInfo);

        DispatchObject draft = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "AP_draft")));
        Failure typeFail = Fail(Put(draft, "Type", 16));
        Assert.Equal(FailureKind.Dao, typeFail.Kind);
        Assert.Equal(3035, typeFail.Number);
        Assert.Equal(unchecked((int)0x800A0BDB), typeFail.Scode);
        Assert.Equal("DAO.Property", typeFail.Source);
        Assert.Equal("System resource exceeded.", typeFail.Description);
        Assert.Null(typeFail.HelpFile);
        Assert.Equal(unchecked((int)0xFFFFFFFF), typeFail.HelpContext);
        Assert.False(typeFail.PublishesErrorInfo);

        // #159 dbDecimal (20) encodes tagDEC and reads VT_DECIMAL 0 (Wave 32).
        DispatchObject apDecimal = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "AP_decimal", 20, 1.25)));
        Assert.Equal((short)20, Int16Value(Ok(Get(apDecimal, "Type"))));
        CallResult decVal = Ok(Get(apDecimal, "Value"));
        NativeVariant* decPtr = decVal.Value!.Pointer;
        Assert.Equal((ushort)VarType.Decimal, decPtr->Vt);
        Assert.Equal(0, decPtr->Reserved1);
        Assert.Equal(0, decPtr->Reserved2);
        Assert.Equal(0, decPtr->Reserved3);
        Assert.Equal(0L, decPtr->Int64);
        decVal.ReleaseUntaken();
    }

    [Fact]
    public void Ado_binary_and_ole_bstr_puts_and_oversized_ui1_match_oracle()
    {
        // Replays r-fix-wire-ado/ado-write-values-text-binary (#948-#1029, #1204-#1245, #1287, #1297)
        // and r-ado-1b/fields-assign-conversion (#183).
        AdoConnectionObject cn = OpenAdo(WireBlankAccdb);
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));

        // 1. #948-#965: 256-byte UI1[] into FBin(255) -> 0x80040E21 (3163), wv.Value() = VT_EMPTY,
        //    Update() -> 0x80040E21 Provider 1240640, EditMode == 2, cn.Errors.Count == 1.
        {
            AdoRecordsetObject w = CreateAdoRecordset();
            Ok(Method(w, "Open", "W", cn, 1, 3, 2));
            Ok(Method(w, "AddNew"));
            Ok(PutField(w, "ID", 1004));
            DispatchObject wv = FieldObj(w, "FBin");
            byte[] over256 = new byte[256];
            for (int i = 0; i < over256.Length; i++)
            {
                over256[i] = (byte)i;
            }
            Failure putFail = Fail(Put(wv, "Value", over256));
            Assert.Equal(unchecked((int)0x80040E21), putFail.Scode);
            Assert.Equal("Microsoft Access Database Engine", putFail.Source);
            Assert.Equal(5003163, putFail.HelpContext);
            Assert.Equal(IidRowset, putFail.ErrorInfoIid);

            Assert.Equal(VarType.Empty, ResultVarType(Ok(Get(wv, "Value"))));
            Failure updFail = Fail(Method(w, "Update"));
            Assert.Equal(unchecked((int)0x80040E21), updFail.Scode);
            Assert.Equal("Provider", updFail.Source);
            Assert.Equal(1240640, updFail.HelpContext);
            Assert.Equal(IidRecordsetAdo, updFail.ErrorInfoIid);
            Assert.Equal(2, Int32Value(Ok(Get(w, "EditMode"))));
            Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
            Ok(Method(errs, "Clear"));
            Ok(Method(w, "CancelUpdate"));
            Ok(Method(w, "Close"));
        }

        // 2. #980-#985: VT_BSTR "AB" into FBin(255) -> 0xAB zero-padded to 255 bytes, Update succeeds.
        {
            AdoRecordsetObject w = CreateAdoRecordset();
            Ok(Method(w, "Open", "W", cn, 1, 3, 2));
            Ok(Method(w, "AddNew"));
            Ok(PutField(w, "ID", 1005));
            DispatchObject wv = FieldObj(w, "FBin");
            Ok(Put(wv, "Value", "AB"));
            byte[] read = ByteArrayValue(Ok(Get(wv, "Value")));
            Assert.Equal(255, read.Length);
            Assert.Equal((byte)0xAB, read[0]);
            Assert.All(read.Skip(1), b => Assert.Equal((byte)0, b));
            Ok(Method(w, "Update"));
            Assert.Equal(0, Int32Value(Ok(Get(w, "EditMode"))));
            Assert.Equal(0, Int32Value(Ok(Get(errs, "Count"))));
            Ok(Method(w, "Close"));
        }

        // 3. #1012-#1017: odd-byte BSTR 41 00 42 (3 B) into FBin(255) -> succeeds, reads VT_NULL, stores Null.
        {
            AdoRecordsetObject w = CreateAdoRecordset();
            Ok(Method(w, "Open", "W", cn, 1, 3, 2));
            Ok(Method(w, "AddNew"));
            Ok(PutField(w, "ID", 1006));
            DispatchObject wv = FieldObj(w, "FBin");
            Ok(PutBstrBytes(wv, "Value", [0x41, 0x00, 0x42]));
            Assert.Equal(VarType.Null, ResultVarType(Ok(Get(wv, "Value"))));
            Ok(Method(w, "Update"));
            Assert.Equal(0, Int32Value(Ok(Get(w, "EditMode"))));
            Assert.Equal(0, Int32Value(Ok(Get(errs, "Count"))));
            Ok(Method(w, "Close"));
        }

        // 4. #1204-#1209: VT_BSTR "AB" into FOle -> [0xAB] (1 byte), Update succeeds.
        {
            AdoRecordsetObject w = CreateAdoRecordset();
            Ok(Method(w, "Open", "W", cn, 1, 3, 2));
            Ok(Method(w, "AddNew"));
            Ok(PutField(w, "ID", 1104));
            DispatchObject wv = FieldObj(w, "FOle");
            Ok(Put(wv, "Value", "AB"));
            Assert.Equal([0xAB], ByteArrayValue(Ok(Get(wv, "Value"))));
            Ok(Method(w, "Update"));
            Assert.Equal(0, Int32Value(Ok(Get(w, "EditMode"))));
            Assert.Equal(0, Int32Value(Ok(Get(errs, "Count"))));
            Ok(Method(w, "Close"));
        }

        // 5. #183 (r-ado-1b/fields-assign-conversion): odd-length hex BSTR "abc" into FBin -> Provider 0x80040E21.
        {
            AdoRecordsetObject w = CreateAdoRecordset();
            Ok(Method(w, "Open", "W", cn, 1, 3, 2));
            Ok(Method(w, "AddNew"));
            Ok(PutField(w, "ID", 1008));
            DispatchObject wv = FieldObj(w, "FBin");
            Failure putFail = Fail(Put(wv, "Value", "abc"));
            Assert.Equal(unchecked((int)0x80040E21), putFail.Scode);
            Assert.Equal("Provider", putFail.Source);
            Assert.Equal(IidFieldAdo, putFail.ErrorInfoIid);
            Ok(Method(errs, "Clear"));
            Ok(Method(w, "CancelUpdate"));
            Ok(Method(w, "Close"));
        }

        // 6. Verify persisted rows 1005 and 1006 via client static SELECT (#1287) and row 1104 (#1297).
        {
            AdoRecordsetObject rCheck = CreateAdoRecordset();
            Ok(Put(rCheck, "CursorLocation", 3));
            Ok(Method(rCheck, "Open", "SELECT ID, FBin, FOle FROM W WHERE ID IN (1005, 1006, 1104) ORDER BY ID", cn, 3, 1, 1));
            Assert.Equal(1005, Int32Value(Ok(FieldValue(rCheck, "ID"))));
            Assert.Equal((byte)0xAB, ByteArrayValue(Ok(FieldValue(rCheck, "FBin")))[0]);
            Ok(Method(rCheck, "MoveNext"));
            Assert.Equal(1006, Int32Value(Ok(FieldValue(rCheck, "ID"))));
            Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(rCheck, "FBin"))));
            Ok(Method(rCheck, "MoveNext"));
            Assert.Equal(1104, Int32Value(Ok(FieldValue(rCheck, "ID"))));
            Assert.Equal([0xAB], ByteArrayValue(Ok(FieldValue(rCheck, "FOle"))));
            Ok(Method(rCheck, "Close"));
        }
    }

    private DBEngineObject OpenEngine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private DatabaseObject OpenDao(string sha256, bool readOnly) =>
        OpenDaoPath(CopyFixture(sha256, ".accdb"), readOnly);

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "OpenDatabase", path, false, readOnly)));
        _databases.Add(db);
        return db;
    }

    private AdoConnectionObject OpenAdo(string sha256)
    {
        string path = CopyFixture(sha256, ".accdb");
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};"));
        _adoConnections.Add(cn);
        return cn;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoRecordsetObject>(ptr);
    }

    private string CopyFixture(string sha256, string extension)
    {
        string path = TempPath(extension);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return path;
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w30-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
        return path;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("CalcDb.slnx not found");
    }

    private DispatchObject Item(DispatchObject coll, object key) =>
        Recover<DispatchObject>(Ok(Get(coll, "Item", key)));

    private DispatchObject FieldObj(DispatchObject owner, string name) =>
        Item(Recover<DispatchObject>(Ok(Get(owner, "Fields"))), name);

    private CallResult FieldValue(DispatchObject owner, string name) => Get(FieldObj(owner, name), "Value");

    private CallResult PutField(DispatchObject owner, string name, object? value) => Put(FieldObj(owner, name), "Value", value);

    private CallResult PutBstrBytes(DispatchObject target, string member, byte[] bstrBytes)
    {
        OwnedVariant ov = OwnedVariant.FromBstrBytes(bstrBytes);
        _ownedVariants.Add(ov);
        return target.Run(target.Declaration.Member(member, InvokeKind.PropertyPut), [(nint)ov.Pointer]);
    }

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, object? value) =>
        Call(target, member, InvokeKind.PropertyPut, value);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case double d:
                cell->Vt = (ushort)VarType.R8;
                cell->Double = d;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case byte[] bytes:
                nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
                if (bytes.Length > 0)
                {
                    bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
                }
                OwnedVariant ov = OwnedVariant.TakeArray(psa, VarType.UI1);
                _ownedVariants.Add(ov);
                *cell = *ov.Pointer;
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return val;
    }

    private static byte[] ByteArrayValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
        if (v.Pointer == 0)
        {
            return [];
        }
        int count = SafeArrays.Shape(v.Pointer)[0].Count;
        byte[] copy = new byte[count];
        if (count > 0)
        {
            new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, 0), count).CopyTo(copy);
        }
        result.ReleaseUntaken();
        return copy;
    }

    private static VarType ResultVarType(CallResult result) =>
        (VarType)(result.HasScalar ? result.Scalar.Vt : result.Value!.Pointer->Vt);

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description);
    }

    private static void AssertDaoError(CallResult result, int number, string expectedSource, bool errorInfo, string? expectedDescription = null)
    {
        Assert.NotNull(result.Failure);
        Assert.True(result.Failure!.Kind == FailureKind.Dao, $"Expected Dao {number}, got {result.Failure.Kind}: {result.Failure.Description}");
        Assert.Equal(number, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        Assert.Equal(errorInfo, result.Failure.PublishesErrorInfo);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, result.Failure.Description);
        }
    }
}
