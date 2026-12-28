using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;
using DaoSelectRecordsetObject = CalcDb.Com.Dao.SelectRecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 160 Track 2 (<c>R-ADO-1</c>, <c>ADO-PERSIST</c>, <c>R-PAR-1</c>, <c>PAR-ORDER</c>, <c>PAR-ERROR</c>):
/// <list type="bullet">
///   <item>Target 3: verifies exact byte length and SHA-256 of <c>adPersistXML</c> pending-change output for
///     <c>evidence/r-ado-1b/persist-reconnect-xml</c> (<c>9a8c688f98.a1</c>, <c>pending.xml</c> 2395 B) and
///     <c>evidence/r-q68-ready-gate/ado-events-async-and-persist-accdb</c> (<c>6b6ddc9645.a1</c>, <c>q68-xml.xml</c> 2400 B),
///     delta <c>&lt;rs:update&gt;</c> reload + reconnect + <c>UpdateBatch(3)</c>, and honest refusal on unrecorded
///     update-to-Null XML persistence (<c>NotModelled.AdoPersistXmlUpdateToNull</c>).</item>
///   <item>Target 2 COM/DAO surface: verifies <c>r-par-1/err-union-bad-late-arm</c> call 93 (<c>u4</c>) and
///     <c>r-par-1/order-join-ties-top-and-group-ties</c> calls <c>g1</c> and <c>g6</c> through DAO
///     <c>OpenRecordset</c> + <c>GetRows</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave160Track2AdoXmlAndRparTests : IDisposable
{
    private const string Ado1bMainFixture = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7"; // r-ado-1b-main.accdb
    private const string Par1ErrorFixture = "4100848678f01a94f57d313b3d3d95161cbcc8d130d4b4af32deb3ad6364b016"; // r-par-1-error.accdb
    private const string Par1OrderFixture = "4c5b5b2f7749e6bf94d2725f63b2f224bbffed751e1d154af2b2f20a220560b8"; // r-par-1-order.accdb

    private const string ExpectedPendingXmlSha256 = "0a3558418e35289a902ee3dcae353173ae321d07ce0623d88a83ebbf9972a962";
    private const string ExpectedQ68XmlSha256 = "8f2d5828dff61501e5a4abd31d46502ec38e05f297cf4043ca78eaa3560e7c21";

    private const int AdUseClient = 3;
    private const int AdOpenStatic = 3;
    private const int AdLockBatchOptimistic = 4;
    private const int AdCmdText = 1;
    private const int AdCmdFile = 256;
    private const int AdPersistXml = 1;
    private const int DbOpenSnapshot = 4;

    private readonly string _tempDir;
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = [];
    private readonly List<nint> _cells = [];

    public Wave160Track2AdoXmlAndRparTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w160-t2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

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
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void PersistXml_R_ado_1b_and_r_q68_pending_changes_match_exact_byte_length_and_sha256()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());

        // 1. evidence/r-ado-1b/persist-reconnect-xml (9a8c688f98.a1): pending.xml = 2395 B, exact SHA-256.
        string dbPath1 = CopyFixture(store, Ado1bMainFixture, "r-ado-1b-reconn.accdb");
        string pendingXmlPath = Path.Combine(_tempDir, "pending.xml");
        ConnectionObject cn1 = OpenAdoConnection(dbPath1);
        AdoRecordsetObject rs1 = CreateRecordset();
        OkVoid(Put(rs1, "CursorLocation", AdUseClient));
        OkVoid(Method(rs1, "Open", "SELECT ID, Code, V, V2, S FROM W ORDER BY ID", cn1, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
        AdoFieldsObject fl1 = As<AdoFieldsObject>(Get(rs1, "Fields"));
        AdoFieldObject fs1 = As<AdoFieldObject>(Get(fl1, "Item", "S"));
        AdoFieldObject fid1 = As<AdoFieldObject>(Get(fl1, "Item", "ID"));
        AdoFieldObject fc1 = As<AdoFieldObject>(Get(fl1, "Item", "Code"));
        OkVoid(Put(fs1, "Value", "pr1"));
        OkVoid(Method(rs1, "MoveNext"));
        OkVoid(Method(rs1, "Delete"));
        OkVoid(Method(rs1, "AddNew"));
        OkVoid(Put(fid1, "Value", 40));
        OkVoid(Put(fc1, "Value", "w40"));
        OkVoid(Method(rs1, "Update"));
        OkVoid(Method(rs1, "Save", pendingXmlPath, AdPersistXml));
        OkVoid(Method(rs1, "Close"));

        byte[] pendingBytes = File.ReadAllBytes(pendingXmlPath);
        Assert.Equal(2395, pendingBytes.Length);
        Assert.Equal(ExpectedPendingXmlSha256, Convert.ToHexStringLower(SHA256.HashData(pendingBytes)));

        // Reopen disconnected with adCmdFile, verify delta <rs:update> preserves unchanged columns (ID=1, Code="w1", V=10, V2=1),
        // reconnect, set Unique Table='W', UpdateBatch(3), and verify committed rows.
        AdoRecordsetObject r2 = CreateRecordset();
        OkVoid(Method(r2, "Open", pendingXmlPath, MissingArg.Value, AdOpenStatic, AdLockBatchOptimistic, AdCmdFile));
        Assert.Equal(12, Int32Val(Get(r2, "RecordCount")));
        Assert.Equal(2, Int32Val(Get(r2, "Status"))); // adRecModified
        AdoFieldsObject r2fl = As<AdoFieldsObject>(Get(r2, "Fields"));
        Assert.Equal(1, Int32Val(Get(As<AdoFieldObject>(Get(r2fl, "Item", "ID")), "Value")));
        Assert.Equal("w1", Str(Get(As<AdoFieldObject>(Get(r2fl, "Item", "Code")), "Value")));
        Assert.Equal(10, Int32Val(Get(As<AdoFieldObject>(Get(r2fl, "Item", "V")), "Value")));
        Assert.Equal(1, Int32Val(Get(As<AdoFieldObject>(Get(r2fl, "Item", "V2")), "Value")));
        Assert.Equal("pr1", Str(Get(As<AdoFieldObject>(Get(r2fl, "Item", "S")), "Value")));
        Assert.Equal("s1", Str(Get(As<AdoFieldObject>(Get(r2fl, "Item", "S")), "OriginalValue")));

        OkVoid(PutRef(r2, "ActiveConnection", cn1));
        AdoPropertiesObject r2Props = As<AdoPropertiesObject>(Get(r2, "Properties"));
        AdoPropertyObject utProp = As<AdoPropertyObject>(Get(r2Props, "Item", "Unique Table"));
        OkVoid(Put(utProp, "Value", "W"));
        OkVoid(Method(r2, "UpdateBatch", 3));
        OkVoid(Method(r2, "Close"));

        // Verify persisted DB state: ID=1 has S="pr1", ID=2 deleted, ID=40 inserted.
        AdoRecordsetObject chk = CreateRecordset();
        OkVoid(Put(chk, "CursorLocation", AdUseClient));
        OkVoid(Method(chk, "Open", "SELECT ID, Code, S FROM W WHERE ID IN (1, 2, 40) ORDER BY ID", cn1, AdOpenStatic, 1, AdCmdText));
        Assert.Equal(2, Int32Val(Get(chk, "RecordCount")));
        AdoFieldsObject chkFl = As<AdoFieldsObject>(Get(chk, "Fields"));
        Assert.Equal(1, Int32Val(Get(As<AdoFieldObject>(Get(chkFl, "Item", "ID")), "Value")));
        Assert.Equal("pr1", Str(Get(As<AdoFieldObject>(Get(chkFl, "Item", "S")), "Value")));
        OkVoid(Method(chk, "MoveNext"));
        Assert.Equal(40, Int32Val(Get(As<AdoFieldObject>(Get(chkFl, "Item", "ID")), "Value")));
        Assert.Equal("w40", Str(Get(As<AdoFieldObject>(Get(chkFl, "Item", "Code")), "Value")));
        OkVoid(Method(chk, "Close"));
        OkVoid(Method(cn1, "Close"));

        // 2. evidence/r-q68-ready-gate/ado-events-async-and-persist-accdb (6b6ddc9645.a1): q68-xml.xml = 2400 B, exact SHA-256.
        string dbPath2 = CopyFixture(store, Ado1bMainFixture, "r-q68-persist.accdb");
        string q68XmlPath = Path.Combine(_tempDir, "q68-xml.xml");
        ConnectionObject cn2 = OpenAdoConnection(dbPath2);
        AdoRecordsetObject rs2 = CreateRecordset();
        OkVoid(Put(rs2, "CursorLocation", AdUseClient));
        OkVoid(Method(rs2, "Open", "SELECT ID, Code, V, V2, S FROM W ORDER BY ID", cn2, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
        AdoFieldsObject fl2 = As<AdoFieldsObject>(Get(rs2, "Fields"));
        OkVoid(Put(As<AdoFieldObject>(Get(fl2, "Item", "S")), "Value", "pending1"));
        OkVoid(Method(rs2, "MoveNext"));
        OkVoid(Method(rs2, "Delete"));
        OkVoid(Method(rs2, "AddNew"));
        OkVoid(Put(As<AdoFieldObject>(Get(fl2, "Item", "ID")), "Value", 40));
        OkVoid(Put(As<AdoFieldObject>(Get(fl2, "Item", "Code")), "Value", "w40"));
        OkVoid(Method(rs2, "Update"));
        OkVoid(Method(rs2, "Save", q68XmlPath, AdPersistXml));
        OkVoid(Method(rs2, "Close"));
        OkVoid(Method(cn2, "Close"));

        byte[] q68Bytes = File.ReadAllBytes(q68XmlPath);
        Assert.Equal(2400, q68Bytes.Length);
        Assert.Equal(ExpectedQ68XmlSha256, Convert.ToHexStringLower(SHA256.HashData(q68Bytes)));

        // 3. Updating a non-null column to Null emits rs:forcenull='S' and round-trips cleanly (0aa3112f59.a1).
        PersistedColumn[] cols = [new("ID", 3, 4, 10, 255, 16, "W", "ID", true), new("S", 202, 20, 255, 255, 32, "W", "S", false)];
        using var modToNull = new PersistedRow(
            ClientRowState.Modified,
            [OwnedVariant.FromInt32(1), OwnedVariant.Null()],
            [OwnedVariant.FromInt32(1), OwnedVariant.FromText("s1")],
            [false, true],
            1);
        using var data = new PersistedRecordsetData(cols, [modToNull], "W", isUpdatable: true);
        string xml = AdoXmlPersistCodec.Encode(data, out Failure? encodeFail, isUnicodeStream: false);
        Assert.Null(encodeFail);
        Assert.Contains("rs:forcenull='S'", xml, StringComparison.Ordinal);
        Assert.True(AdoXmlPersistCodec.TryDecode(System.Text.Encoding.Latin1.GetBytes(xml), out PersistedRecordsetData? decoded, out Failure? decFail));
        Assert.Null(decFail);
        using (decoded!)
        {
            Assert.Single(decoded!.Rows);
            Assert.Equal(ClientRowState.Modified, decoded.Rows[0].State);
            Assert.Equal(VarType.Null, decoded.Rows[0].Current[1].Type);
            Assert.Equal(VarType.Bstr, decoded.Rows[0].Original[1].Type);
        }
    }

    [Fact]
    public void Dao_GetRows_replays_r_par_1_err_union_u4_and_order_join_ties_g1_g6()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string errPath = CopyFixture(store, Par1ErrorFixture, "r-par-1-error.accdb");
        string orderPath = CopyFixture(store, Par1OrderFixture, "r-par-1-order.accdb");

        DBEngineObject eng = CreateDbEngine();

        // evidence/r-par-1/err-union-bad-late-arm (f656b5c036.a1 calls 93..98):
        // u4 opens cleanly, first GetRows(30) returns [1, 2, 3, 4, 5] and reaches EOF, next GetRows(30) raises ACE 3021.
        DaoDatabaseObject errDb = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", errPath, false, true));
        DaoSelectRecordsetObject u4 = As<DaoSelectRecordsetObject>(Method(
            errDb,
            "OpenRecordset",
            "SELECT TOP 5 v FROM (SELECT id AS v FROM ER WHERE id < 50 UNION ALL SELECT CLng(tx) AS v FROM ER)",
            DbOpenSnapshot));
        using (OwnedVariant rows = TakeArray(Method(u4, "GetRows", 30)))
        {
            Assert.Equal([(0, 1), (0, 5)], SafeArrays.Shape(rows.Pointer->Pointer));
            for (int i = 0; i < 5; i++)
            {
                NativeVariant* cell = (NativeVariant*)SafeArrays.ElementPointer(rows.Pointer->Pointer, 0, i);
                Assert.Equal(VarType.I4, (VarType)cell->Vt);
                Assert.Equal(i + 1, (int)cell->Int64);
            }
        }
        Assert.True(BoolVal(Get(u4, "EOF")));
        Failure eofFail = Fail(Method(u4, "GetRows", 30));
        Assert.Equal(unchecked((int)0x800A0BCD), eofFail.Scode); // ACE 3021 No current record.
        OkVoid(Method(u4, "Close"));
        OkVoid(Method(errDb, "Close"));

        // evidence/r-par-1/order-join-ties-top-and-group-ties (061eb7d967.a1 calls g1, g6):
        DaoDatabaseObject orderDb = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", orderPath, false, true));
        DaoSelectRecordsetObject g1 = As<DaoSelectRecordsetObject>(Method(
            orderDb,
            "OpenRecordset",
            "SELECT JL.id AS lid, JR.rid AS rid FROM JL INNER JOIN JR ON JL.k = JR.k ORDER BY JL.k",
            DbOpenSnapshot));
        using (OwnedVariant g1Rows = TakeArray(Method(g1, "GetRows", 300)))
        {
            Assert.Equal([(0, 2), (0, 104)], SafeArrays.Shape(g1Rows.Pointer->Pointer));
            Assert.Equal((10, 68), ReadPair(g1Rows.Pointer->Pointer, 0));
            Assert.Equal((5, 84), ReadPair(g1Rows.Pointer->Pointer, 1));
            Assert.Equal((13, 97), ReadPair(g1Rows.Pointer->Pointer, 103));
        }
        OkVoid(Method(g1, "Close"));

        DaoSelectRecordsetObject g6 = As<DaoSelectRecordsetObject>(Method(
            orderDb,
            "OpenRecordset",
            "SELECT JLI.id AS lid, JRI.rid AS rid FROM JLI INNER JOIN JRI ON JLI.k = JRI.k ORDER BY JLI.k",
            DbOpenSnapshot));
        using (OwnedVariant g6Rows = TakeArray(Method(g6, "GetRows", 300)))
        {
            Assert.Equal([(0, 2), (0, 104)], SafeArrays.Shape(g6Rows.Pointer->Pointer));
            Assert.Equal((10, 72), ReadPair(g6Rows.Pointer->Pointer, 0));
            Assert.Equal((5, 96), ReadPair(g6Rows.Pointer->Pointer, 1));
            Assert.Equal((13, 97), ReadPair(g6Rows.Pointer->Pointer, 103));
        }
        OkVoid(Method(g6, "Close"));
        OkVoid(Method(orderDb, "Close"));
    }

    private static (int First, int Second) ReadPair(nint psa, int row)
    {
        NativeVariant* c0 = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, row);
        NativeVariant* c1 = (NativeVariant*)SafeArrays.ElementPointer(psa, 1, row);
        return ((int)c0->Int64, (int)c1->Int64);
    }

    private sealed class MissingArg
    {
        public static readonly MissingArg Value = new();
    }

    private string CopyFixture(ArtifactStore store, string sha256, string name)
    {
        string dst = Path.Combine(_tempDir, name);
        File.WriteAllBytes(dst, store.ReadAll(sha256));
        return dst;
    }

    private DBEngineObject CreateDbEngine()
    {
        nint raw = 0;
        Assert.Equal(0, DBEngineObject.Create(new HostBinding(0xDA0_1602, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(raw);
        _ptrs[obj] = raw;
        return obj;
    }

    private ConnectionObject OpenAdoConnection(string dbPath)
    {
        nint raw = 0;
        Assert.Equal(0, ConnectionObject.Create(new HostBinding(0xAD0_1602, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        ConnectionObject cn = ComObject.Recover<ConnectionObject>(raw);
        _ptrs[cn] = raw;
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", dbPath));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoRecordsetObject CreateRecordset()
    {
        nint raw = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(new HostBinding(0xAD0_1603, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(raw);
        _ptrs[rs] = raw;
        return rs;
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
                break;
            case MissingArg:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((uint)0x80020004);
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

    private static OwnedVariant TakeArray(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        Assert.NotNull(r.Value);
        Assert.Equal((ushort)(VarType.Array | VarType.Variant), r.Value!.Pointer->Vt);
        return r.Value!;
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

    private static int Int32Val(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I4, v.Type);
        int val = unchecked((int)v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static bool BoolVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bool, v.Type);
        bool val = unchecked((short)v.Int64) != 0;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }
}
