using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Values;
using CalcDb.Foundation;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 201 Track 2c (<c>R-CURSOR-1 CUR-POP</c>, <c>W-09</c>):
/// replays all Part A DAO <c>SelectRecordset.RecordCount</c> assertions from
/// <c>evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb</c> (<c>765275189b.a1</c>,
/// calls 53..246 ACCDB &amp; 471..664 Jet 4 MDB) through the COM <see cref="SelectRecordsetObject"/> dispatch surface,
/// verifying <c>ForwardOnly (8)</c> <c>-1</c> preservation at <c>EOF</c> and strict negative boundaries for unrecorded
/// ACCDB and Jet 4 MDB shapes.
/// </summary>
public sealed unsafe class Wave201R109DaoRecordCountMatrixTests : IDisposable
{
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;
    private const int DbOpenForwardOnly = 8;

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "calcdb-w201-r109-" + Guid.NewGuid().ToString("N"));
    private readonly EngineState _engine = new(new HostBinding(0xDA0_7E72, Standalone: true, 0, 0, 0, 0, 0));
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];

    public Wave201R109DaoRecordCountMatrixTests() => Directory.CreateDirectory(_tempDir);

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
    [InlineData("ha0", ".accdb")]
    [InlineData("hm0", ".mdb")]
    public void R_q109_part_a_recordcount_matrix_replays_cleanly_through_com_dao_on_accdb_and_mdb(string handle, string ext)
    {
        DatabaseObject db = OpenKeptR109Snapshot(handle, ext);

        // 1. ForwardOnly (8): plain ORDER BY (calls 53..58 ACCDB & 471..476 MDB): 1 -> 2 -> -1 at EOF.
        SelectRecordsetObject fwd = OpenSelect(db, "SELECT ID, V FROM T ORDER BY ID", DbOpenForwardOnly);
        Assert.Equal(1, IntValue(Ok(Get(fwd, "RecordCount"))));
        Ok(Method(fwd, "MoveNext"));
        Assert.Equal(2, IntValue(Ok(Get(fwd, "RecordCount"))));
        while (!BoolValue(Ok(Get(fwd, "EOF"))))
        {
            Ok(Method(fwd, "MoveNext"));
        }
        Assert.Equal(-1, IntValue(Ok(Get(fwd, "RecordCount"))));
        Ok(Method(fwd, "Close"));

        // 2. ForwardOnly (8): plain derived table (calls 125..130 ACCDB & 543..548 MDB): 1 -> 2 -> -1 at EOF.
        SelectRecordsetObject drvFwd = OpenSelect(db, "SELECT * FROM (SELECT ID, V FROM T) AS D", DbOpenForwardOnly);
        Assert.Equal(1, IntValue(Ok(Get(drvFwd, "RecordCount"))));
        Ok(Method(drvFwd, "MoveNext"));
        Assert.Equal(2, IntValue(Ok(Get(drvFwd, "RecordCount"))));
        while (!BoolValue(Ok(Get(drvFwd, "EOF"))))
        {
            Ok(Method(drvFwd, "MoveNext"));
        }
        Assert.Equal(-1, IntValue(Ok(Get(drvFwd, "RecordCount"))));
        Ok(Method(drvFwd, "Close"));

        // 3. ForwardOnly (8): FROM-less SELECT 1 AS X (calls 145..148 ACCDB & 563..566 MDB): 1 -> -1 at EOF.
        SelectRecordsetObject flFwd = OpenSelect(db, "SELECT 1 AS X", DbOpenForwardOnly);
        Assert.Equal(1, IntValue(Ok(Get(flFwd, "RecordCount"))));
        Ok(Method(flFwd, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(flFwd, "EOF"))));
        Assert.Equal(-1, IntValue(Ok(Get(flFwd, "RecordCount"))));
        Ok(Method(flFwd, "Close"));

        foreach (int rsType in new[] { DbOpenSnapshot, DbOpenDynaset })
        {
            // 4. UNION ALL (calls 61..76 ACCDB & 479..494 MDB): 1 -> 2 -> 8.
            AssertRecordCountSequence(db, "SELECT ID, V FROM T UNION ALL SELECT ID, V FROM T", rsType, openCount: 1, afterMoveNext: 2, afterMoveLast: 8);

            // 5. 2-arm distinct UNION with ORDER BY (calls 77..92 ACCDB & 495..510 MDB): 4 -> 4 -> 4.
            AssertRecordCountSequence(db, "SELECT ID, V FROM T UNION SELECT ID, V FROM T ORDER BY ID DESC", rsType, openCount: 4, afterMoveNext: 4, afterMoveLast: 4);

            // 6. 3-arm distinct UNION (calls 93..108 ACCDB & 511..526 MDB): 3 -> 3 -> 3.
            AssertRecordCountSequence(
                db,
                "SELECT ID, V FROM T WHERE ID = 1 UNION SELECT ID, V FROM T WHERE ID = 2 UNION SELECT ID, V FROM T WHERE ID = 3",
                rsType,
                openCount: 3,
                afterMoveNext: 3,
                afterMoveLast: 3);

            // 7. Derived table (calls 109..124 ACCDB & 527..542 MDB): 1 -> 4 -> 4.
            AssertRecordCountSequence(db, "SELECT * FROM (SELECT ID, V FROM T) AS D", rsType, openCount: 1, afterMoveNext: 4, afterMoveLast: 4);

            // 8. FROM-less SELECT 1 AS X (calls 133..144 ACCDB & 551..562 MDB): 1 -> MoveLast -> 1.
            SelectRecordsetObject fl = OpenSelect(db, "SELECT 1 AS X", rsType);
            Assert.Equal(1, IntValue(Ok(Get(fl, "RecordCount"))));
            Ok(Method(fl, "MoveLast"));
            Assert.Equal(1, IntValue(Ok(Get(fl, "RecordCount"))));
            Ok(Method(fl, "Close"));

            // 9. INNER JOIN without ORDER BY (calls 151..166 ACCDB & 569..584 MDB): 1 -> 2 -> 2.
            AssertRecordCountSequence(db, "SELECT T.ID, T2.W FROM T INNER JOIN T2 ON T.ID = T2.FK", rsType, openCount: 1, afterMoveNext: 2, afterMoveLast: 2);

            // 10. LEFT JOIN ... WHERE ... ORDER BY (calls 167..182 ACCDB & 585..600 MDB): 4 -> 4 -> 4.
            AssertRecordCountSequence(
                db,
                "SELECT T.ID, T2.W FROM T LEFT JOIN T2 ON T.ID = T2.FK WHERE T.ID >= 1 ORDER BY T.ID",
                rsType,
                openCount: 4,
                afterMoveNext: 4,
                afterMoveLast: 4);

            // 11. GROUP BY ... TOP 2 (calls 183..198 ACCDB & 601..616 MDB): 1 -> 2 -> 2.
            AssertRecordCountSequence(
                db,
                "SELECT TOP 2 Tag, Sum(V) AS S FROM T GROUP BY Tag ORDER BY Tag",
                rsType,
                openCount: 1,
                afterMoveNext: 2,
                afterMoveLast: 2);

            // 12. GROUP BY + DISTINCT (calls 199..214 ACCDB & 617..632 MDB): 3 -> 3 -> 3.
            AssertRecordCountSequence(
                db,
                "SELECT DISTINCT Tag, Count(*) AS C FROM T GROUP BY Tag",
                rsType,
                openCount: 3,
                afterMoveNext: 3,
                afterMoveLast: 3);

            // 13. TRANSFORM Sum(V) SELECT K FROM TX GROUP BY K PIVOT P (calls 215..230 ACCDB & 633..648 MDB): 1 -> 2 -> 3.
            AssertRecordCountSequence(
                db,
                "TRANSFORM Sum(V) SELECT K FROM TX GROUP BY K PIVOT P",
                rsType,
                openCount: 1,
                afterMoveNext: 2,
                afterMoveLast: 3);

            // 14. TRANSFORM Sum(V) SELECT DISTINCT K FROM TX GROUP BY K PIVOT P (calls 231..246 ACCDB & 649..664 MDB): 1 -> 2 -> 3.
            AssertRecordCountSequence(
                db,
                "TRANSFORM Sum(V) SELECT DISTINCT K FROM TX GROUP BY K PIVOT P",
                rsType,
                openCount: 1,
                afterMoveNext: 2,
                afterMoveLast: 3);
        }

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Unrecorded_accdb_and_mdb_recordcount_neighbours_stay_refused_by_name()
    {
        DatabaseObject accdb = OpenKeptR109Snapshot("ha0", ".accdb");
        DatabaseObject mdb = OpenKeptR109Snapshot("hm0", ".mdb");

        // Mid-stream row 3 (>2) on recorded ForwardOnly refuses on BOTH ACCDB and MDB (not bypassed on ACCDB).
        foreach (DatabaseObject db in new[] { accdb, mdb })
        {
            SelectRecordsetObject midFwd = OpenSelect(db, "SELECT ID, V FROM T ORDER BY ID", DbOpenForwardOnly);
            Assert.Equal(1, IntValue(Ok(Get(midFwd, "RecordCount"))));
            Ok(Method(midFwd, "MoveNext"));
            Assert.Equal(2, IntValue(Ok(Get(midFwd, "RecordCount"))));
            Ok(Method(midFwd, "MoveNext"));
            AssertNotModelled(Get(midFwd, "RecordCount"), "NotModelled.QueryRecordCount.ForwardOnly");
            Ok(Method(midFwd, "Close"));
        }

        // ForwardOnly with WHERE or unordered or empty refuses honestly on ACCDB and MDB.
        foreach (string sql in new[]
        {
            "SELECT ID, V FROM T",
            "SELECT ID, V FROM T WHERE ID > 0 ORDER BY ID",
            "SELECT ID, V FROM T WHERE ID < 0 ORDER BY ID",
        })
        {
            SelectRecordsetObject aRs = OpenSelect(accdb, sql, DbOpenForwardOnly);
            AssertNotModelled(Get(aRs, "RecordCount"), "NotModelled.QueryRecordCount.ForwardOnly");
            Ok(Method(aRs, "Close"));

            SelectRecordsetObject mRs = OpenSelect(mdb, sql, DbOpenForwardOnly);
            AssertNotModelled(Get(mRs, "RecordCount"), "NotModelled.QueryRecordCount.Mdb");
            Ok(Method(mRs, "Close"));
        }

        // Unrecorded Jet 4 MDB shapes stay refused as NotModelled.QueryRecordCount.Mdb (never silently widened).
        foreach (string mdbUnrecordedSql in new[]
        {
            "SELECT ID, V FROM T UNION ALL SELECT ID, V FROM T ORDER BY ID",
            "SELECT ID, V FROM T WHERE ID = 1 UNION SELECT ID, V FROM T WHERE ID = 2",
            "SELECT Tag, Sum(V) AS S FROM T GROUP BY Tag ORDER BY Tag",
            "SELECT TOP 2 ID, V FROM T ORDER BY ID",
            "SELECT TOP 50 PERCENT Tag, Sum(V) AS S FROM T GROUP BY Tag ORDER BY Tag",
            "SELECT T.ID, T2.W FROM T RIGHT JOIN T2 ON T.ID = T2.FK ORDER BY T2.ID",
        })
        {
            foreach (int rsType in new[] { DbOpenSnapshot, DbOpenDynaset })
            {
                SelectRecordsetObject rs = OpenSelect(mdb, mdbUnrecordedSql, rsType);
                AssertNotModelled(Get(rs, "RecordCount"), "NotModelled.QueryRecordCount.Mdb");
                Ok(Method(rs, "Close"));
            }
        }

        // Unrecorded Jet 4 MDB ordered LEFT JOIN without WHERE: Snapshot (4) refuses at open and Dynaset (2) refuses after MoveNext
        // (unmoved updatable-join Dynaset RecordCount is separately recorded by evidence/r-q50-jk44-ddl-vis/dao-opt-join-seechanges-mdb;
        // MDB INNER JOIN ... ORDER BY is now recorded by evidence/r-q115-tbo-recordcount-roworder).
        foreach (string mdbJoinOrderSql in new[]
        {
            "SELECT T.ID, T2.W FROM T LEFT JOIN T2 ON T.ID = T2.FK ORDER BY T.ID",
        })
        {
            SelectRecordsetObject snap = OpenSelect(mdb, mdbJoinOrderSql, DbOpenSnapshot);
            AssertNotModelled(Get(snap, "RecordCount"), "NotModelled.QueryRecordCount.Mdb");
            Ok(Method(snap, "Close"));

            SelectRecordsetObject dyn = OpenSelect(mdb, mdbJoinOrderSql, DbOpenDynaset);
            Ok(Method(dyn, "MoveNext"));
            AssertNotModelled(Get(dyn, "RecordCount"), "NotModelled.QueryRecordCount.Mdb");
            Ok(Method(dyn, "Close"));
        }

        Ok(Method(accdb, "Close"));
        Ok(Method(mdb, "Close"));
    }

    private void AssertRecordCountSequence(DatabaseObject db, string sql, int rsType, int openCount, int afterMoveNext, int afterMoveLast)
    {
        SelectRecordsetObject rs = OpenSelect(db, sql, rsType);
        Assert.Equal(openCount, IntValue(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(afterMoveNext, IntValue(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MoveLast"));
        Assert.Equal(afterMoveLast, IntValue(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "Close"));
    }

    private DatabaseObject OpenKeptR109Snapshot(string handle, string ext)
    {
        byte[] bytes = ReadKeptSnapshot(
            "r-q109-ready-gate",
            "vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb",
            handle);
        string path = Path.Combine(_tempDir, $"{handle}-{Guid.NewGuid():N}{ext}");
        File.WriteAllBytes(path, bytes);
        return Recover<DatabaseObject>(Ok(Method(_engine.DefaultWorkspace, "OpenDatabase", path, false, false)));
    }

    private static byte[] ReadKeptSnapshot(string card, string question, string handle)
    {
        string folder = Path.Combine(RepoRoot(), "evidence", card, question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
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
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept snapshot handle '{handle}' not found in {record}.");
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

    private SelectRecordsetObject OpenSelect(DatabaseObject db, string sql, int type) =>
        Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, type)));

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

    private static CallResult Ok(CallResult result)
    {
        Assert.Null(result.Failure);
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
