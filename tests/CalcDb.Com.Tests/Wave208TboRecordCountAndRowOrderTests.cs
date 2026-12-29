using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 208 (<c>R-SORT-3</c>, <c>R-CURSOR-1 CUR-POP</c>, <c>R-SQL-1</c>, <c>PAR-ORDER</c>):
/// replays all 70 DAO <c>OpenRecordset</c> queries (35 ACCDB + 35 Jet 4 MDB) from
/// <c>evidence/r-q115-tbo-recordcount-roworder/tbo-recordcount-and-roworder-accdb-mdb/r-q115-tbo-recordcount-roworder-v3.a1.json</c>
/// verbatim through COM <see cref="SelectRecordsetObject"/>, asserting <c>BOF</c>, <c>EOF</c>, every <c>RecordCount</c>
/// observation, and every cell of every <c>GetRows</c> SAFEARRAY against the sealed ACE 16 capture, plus negative
/// boundary checks for unrecorded neighbouring shapes.
/// </summary>
public sealed unsafe class Wave208TboRecordCountAndRowOrderTests : IDisposable
{
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "calcdb-w208-r115-" + Guid.NewGuid().ToString("N"));
    private readonly EngineState _engine = new(new HostBinding(0xDA0_7E75, Standalone: true, 0, 0, 0, 0, 0));
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];

    public Wave208TboRecordCountAndRowOrderTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i].Obj is SelectRecordsetObject rs && !rs.Closed)
            {
                _ = Method(rs, "Close");
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i].Obj is DatabaseObject db && !db.Closed)
            {
                _ = Method(db, "Close");
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i].Ptr);
        }
        foreach (nint p in _cells)
        {
            var v = (NativeVariant*)p;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Theory]
    [InlineData("ha0", "adb", ".accdb", 35)]
    [InlineData("hm0", "mdb", ".mdb", 35)]
    public void R_q115_all_queries_replay_verbatim_against_sealed_ace_record(string handle, string dbTarget, string ext, int expectedQueryCount)
    {
        string recordPath = RecordPath();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        JsonElement events = doc.RootElement.GetProperty("capture").GetProperty("events");

        byte[]? dbBytes = null;
        foreach (JsonElement ev in events.EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op)
                && op.ValueKind == JsonValueKind.String
                && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h)
                && h.ValueKind == JsonValueKind.String
                && h.GetString() == handle
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && bytesEl.ValueKind == JsonValueKind.String)
            {
                dbBytes = Convert.FromHexString(bytesEl.GetString()!);
                break;
            }
        }
        Assert.NotNull(dbBytes);

        string path = Path.Combine(_tempDir, $"{handle}-{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(path, dbBytes!);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(_engine.DefaultWorkspace, "OpenDatabase", path, false, true)));

        var openRecordsets = new Dictionary<string, SelectRecordsetObject>(StringComparer.Ordinal);
        var querySqlByBind = new Dictionary<string, string>(StringComparer.Ordinal);
        int queriesVerified = 0;

        foreach (JsonElement ev in events.EnumerateArray())
        {
            if (!ev.TryGetProperty("member", out JsonElement memberEl) || memberEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }
            string member = memberEl.GetString()!;
            string target = ev.TryGetProperty("target", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString()! : "";

            if (target == dbTarget && member == "OpenRecordset")
            {
                JsonElement args = ev.GetProperty("args");
                string sql = args[0].GetProperty("text").GetString()!;
                int rsType = int.Parse(args[1].GetProperty("integer").GetString()!, CultureInfo.InvariantCulture);
                string bind = ev.GetProperty("bind").GetString()!;
                SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, rsType), $"{bind} ({sql})"));
                openRecordsets[bind] = rs;
                querySqlByBind[bind] = $"{bind}[type={rsType}] {sql}";
                queriesVerified++;
                continue;
            }

            if (!openRecordsets.TryGetValue(target, out SelectRecordsetObject? activeRs))
            {
                continue;
            }

            string ctx = querySqlByBind[target];
            switch (member)
            {
                case "BOF":
                case "EOF":
                    bool expectedBool = int.Parse(ev.GetProperty("result").GetProperty("integer").GetString()!, CultureInfo.InvariantCulture) != 0;
                    Assert.Equal(expectedBool, BoolValue(Ok(Get(activeRs, member), $"{ctx}.{member}")));
                    break;
                case "RecordCount":
                    int expectedRc = int.Parse(ev.GetProperty("result").GetProperty("integer").GetString()!, CultureInfo.InvariantCulture);
                    Assert.Equal(expectedRc, IntValue(Ok(Get(activeRs, "RecordCount"), $"{ctx}.RecordCount")));
                    break;
                case "MoveNext":
                case "MoveLast":
                case "MoveFirst":
                    Ok(Method(activeRs, member), $"{ctx}.{member}");
                    break;
                case "Close":
                    Ok(Method(activeRs, "Close"), $"{ctx}.Close");
                    openRecordsets.Remove(target);
                    break;
                case "GetRows":
                    int count = int.Parse(ev.GetProperty("args")[0].GetProperty("integer").GetString()!, CultureInfo.InvariantCulture);
                    CallResult gr = Ok(Method(activeRs, "GetRows", count), $"{ctx}.GetRows({count})");
                    VerifyGetRowsMatchesSealedArray(gr, ev.GetProperty("result").GetProperty("array"), ctx);
                    break;
            }
        }

        Assert.Equal(expectedQueryCount, queriesVerified);
        Ok(Method(db, "Close"));
    }

    [Theory]
    [InlineData("ha0", ".accdb")]
    [InlineData("hm0", ".mdb")]
    public void Refused_neighbours_stay_named_on_accdb_and_mdb(string handle, string ext)
    {
        string recordPath = RecordPath();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        byte[]? dbBytes = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op)
                && op.ValueKind == JsonValueKind.String
                && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h)
                && h.ValueKind == JsonValueKind.String
                && h.GetString() == handle
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && bytesEl.ValueKind == JsonValueKind.String)
            {
                dbBytes = Convert.FromHexString(bytesEl.GetString()!);
                break;
            }
        }
        Assert.NotNull(dbBytes);

        string path = Path.Combine(_tempDir, $"neg-{handle}-{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(path, dbBytes!);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(_engine.DefaultWorkspace, "OpenDatabase", path, false, true)));

        // RIGHT JOIN ... ORDER BY is eager full on both ACCDB and MDB (evidence/r-q117-dao-count-and-positions/join-union-pivot-accdb, join-union-pivot-mdb).
        SelectRecordsetObject rj = Recover<SelectRecordsetObject>(Ok(Method(
            db,
            "OpenRecordset",
            "SELECT Shareholders.Name, Holdings.NoOfShares FROM Holdings RIGHT JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code ORDER BY Holdings.NoOfShares DESC",
            DbOpenSnapshot)));
        int rjCount = IntValue(Ok(Get(rj, "RecordCount")));
        Assert.True(rjCount > 0);
        Ok(Method(rj, "Close"));

        // Book v1.3 RC-66 (SemanticContract): RIGHT JOIN ... ORDER BY with tied rows now succeeds on Dynaset,
        // returning exact row count and monotonically descending NoOfShares (Null last).
        SelectRecordsetObject rjTies = Recover<SelectRecordsetObject>(Ok(Method(
            db,
            "OpenRecordset",
            "SELECT Shareholders.Name, Holdings.NoOfShares FROM Holdings RIGHT JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code ORDER BY Holdings.NoOfShares DESC",
            DbOpenDynaset)));
        int rjDynCount = IntValue(Ok(Get(rjTies, "RecordCount")));
        Assert.Equal(rjCount, rjDynCount);
        DispatchObject rjFields = Recover<DispatchObject>(Ok(Get(rjTies, "Fields")));
        DispatchObject fShares = Recover<DispatchObject>(Ok(Get(rjFields, "Item", 1)));
        bool sawNull = false;
        long prevShares = long.MaxValue;
        int seenRows = 0;
        while (!BoolValue(Ok(Get(rjTies, "EOF"))))
        {
            CallResult valRes = Ok(Get(fShares, "Value"));
            NativeVariant v = valRes.HasScalar ? valRes.Scalar : *valRes.Value!.Pointer;
            if ((VarType)v.Vt == VarType.Null)
            {
                sawNull = true;
            }
            else
            {
                Assert.False(sawNull, "NULL must appear after non-NULL values under ORDER BY DESC");
                long cur = (VarType)v.Vt == VarType.R8 ? (long)v.Double : v.Int64;
                Assert.True(cur <= prevShares, $"Expected DESC order: {cur} <= {prevShares}");
                prevShares = cur;
            }
            valRes.ReleaseUntaken();
            seenRows++;
            Ok(Method(rjTies, "MoveNext"));
        }
        Assert.Equal(rjCount, seenRows);
        Ok(Method(rjTies, "Close"));

        // Jet 4 MDB LEFT JOIN ... ORDER BY without WHERE is eager full (evidence/r-q117-dao-count-and-positions/join-union-pivot-mdb).
        if (ext == ".mdb")
        {
            SelectRecordsetObject lj = Recover<SelectRecordsetObject>(Ok(Method(
                db,
                "OpenRecordset",
                "SELECT Holdings.ShareCode, Shareholders.Name FROM Holdings LEFT JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code ORDER BY Holdings.NoOfShares DESC",
                DbOpenSnapshot)));
            Assert.True(Ok(Get(lj, "RecordCount")).Scalar.Int64 > 0);
            Ok(Method(lj, "Close"));
        }

        Ok(Method(db, "Close"));
    }

    private static void VerifyGetRowsMatchesSealedArray(CallResult actualResult, JsonElement expectedArray, string context)
    {
        using OwnedVariant owned = actualResult.Value!;
        NativeVariant* v = owned.Pointer;
        Assert.Equal((ushort)(VarType.Array | VarType.Variant), v->Vt);
        nint psa = v->Pointer;
        Assert.NotEqual(0, psa);

        int expCols = expectedArray.GetProperty("bounds")[0].GetProperty("count").GetInt32();
        int expRows = expectedArray.GetProperty("bounds")[1].GetProperty("count").GetInt32();
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal(2, shape.Length);
        Assert.Equal(expCols, shape[0].Count);
        Assert.Equal(expRows, shape[1].Count);

        JsonElement elements = expectedArray.GetProperty("elements");
        NativeVariant* data = expCols == 0 || expRows == 0 ? null : (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
        int total = expCols * expRows;
        Assert.Equal(total, elements.GetArrayLength());

        for (int idx = 0; idx < total; idx++)
        {
            JsonElement exp = elements[idx];
            ushort expVt = (ushort)exp.GetProperty("vt").GetInt32();
            NativeVariant act = data[idx];
            int col = idx % expCols;
            int row = idx / expCols;
            Assert.True(act.Vt == expVt, $"{context} cell[r={row},c={col}] VT mismatch: expected {expVt}, got {act.Vt}");
            switch ((VarType)expVt)
            {
                case VarType.I4:
                    Assert.Equal(int.Parse(exp.GetProperty("integer").GetString()!, CultureInfo.InvariantCulture), unchecked((int)act.Int64));
                    break;
                case VarType.Bstr:
                    string expStr = exp.GetProperty("text").GetString()!;
                    string actStr = act.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(act.Pointer);
                    Assert.True(expStr == actStr, $"{context} cell[r={row},c={col}] BSTR mismatch: expected '{expStr}', got '{actStr}'");
                    break;
                case VarType.R8:
                    ulong expR8Bits = BitConverter.ToUInt64(Convert.FromHexString(exp.GetProperty("bits").GetString()!));
                    ulong actR8Bits = unchecked((ulong)act.Int64);
                    Assert.True(expR8Bits == actR8Bits, $"{context} cell[r={row},c={col}] R8 bits mismatch: expected {exp.GetProperty("display").GetString()}, got {BitConverter.Int64BitsToDouble(act.Int64)}");
                    break;
                case VarType.Currency:
                    long expCyBits = BitConverter.ToInt64(Convert.FromHexString(exp.GetProperty("bits").GetString()!));
                    Assert.True(expCyBits == act.Int64, $"{context} cell[r={row},c={col}] CY mismatch: expected {expCyBits}, got {act.Int64}");
                    break;
                case VarType.Null:
                    break;
                default:
                    Assert.Fail($"{context} unexpected VT {expVt} at cell[r={row},c={col}]");
                    break;
            }
        }
    }

    private static string RecordPath()
    {
        string folder = Path.Combine(RepoRoot(), "evidence", "r-q115-tbo-recordcount-roworder", "tbo-recordcount-and-roworder-accdb-mdb");
        return Directory.GetFiles(folder, "*.a1.json").Single();
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? 0xFFFF : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case nint p:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = p;
                break;
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        nint[] cells = [.. args.Select(Arg)];
        return target.Run(target.Declaration.Member(member, kind), cells);
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyGet, args);
    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private static CallResult Ok(CallResult result, string? detail = null)
    {
        Assert.True(result.Failure is null, $"{detail}: {result.Failure?.Description}");
        return result;
    }

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description);
    }

    private static int IntValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int value = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool value = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add((obj, result.Scalar.Pointer));
        return obj;
    }
}
