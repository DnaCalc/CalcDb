using System.Text.Json;

using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 187 Track 1 (<c>R-EXPR-1</c>, <c>R-SQL-1</c>, <c>W-06</c>):
/// full record-driven replays of the two retained <c>r-q100-ready-gate</c> ACE 16 records
/// (<c>expr-agg-types-and-indexed-like-accdb</c> and <c>sql-mixed-order-subquery-and-distinct-memo-accdb</c>)
/// plus explicit negative-boundary assertions for unrecorded neighbours.
/// </summary>
public sealed class Wave187R100AggLikeMixedSubqTests
{
    private const int DbFailOnError = 128;

    private static string RepoRoot() => SqlFixture.Root();

    [Fact]
    public void Replay_r_q100_expr_agg_types_and_indexed_like_accdb_matches_every_recorded_query_bit_for_bit()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q100-ready-gate",
            "expr-agg-types-and-indexed-like-accdb",
            "r-q100-ready-gate.expr-agg-types-and-indexed-like-accdb.c4f1f292cf.a1.json");
        byte[] image = ReadKeptSnapshot(recordPath, "q100-p1-agg-like.accdb");
        using var db = new WritableSqlFixture(image);

        (int queries, int assertions) = ReplayRecordSelects(recordPath, db, startAfterEventLabel: "after-setup");
        Assert.True(queries >= 40, $"Expected >= 40 replayed queries in expr-agg-types-and-indexed-like-accdb, got {queries}");
        Assert.True(assertions >= 200, $"Expected >= 200 verified assertions, got {assertions}");
    }

    [Fact]
    public void Replay_r_q100_sql_mixed_order_subquery_and_distinct_memo_accdb_matches_every_recorded_query_bit_for_bit()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q100-ready-gate",
            "sql-mixed-order-subquery-and-distinct-memo-accdb",
            "r-q100-ready-gate.sql-mixed-order-subquery-and-distinct-memo-accdb.d1cd977115.a1.json");
        byte[] image = ReadKeptSnapshot(recordPath, "q100-p4-sql.accdb");
        using var db = new WritableSqlFixture(image);

        (int queries, int assertions) = ReplayRecordSelects(recordPath, db, startAfterEventLabel: "after-setup");
        Assert.True(queries >= 40, $"Expected >= 40 replayed queries in sql-mixed-order-subquery-and-distinct-memo-accdb, got {queries}");
        Assert.True(assertions >= 150, $"Expected >= 150 verified assertions, got {assertions}");
    }

    [Fact]
    public void R_q100_unrecorded_neighbours_stay_refused_by_name()
    {
        string p1Path = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q100-ready-gate",
            "expr-agg-types-and-indexed-like-accdb",
            "r-q100-ready-gate.expr-agg-types-and-indexed-like-accdb.c4f1f292cf.a1.json");
        using var db1 = new WritableSqlFixture(ReadKeptSnapshot(p1Path, "q100-p1-agg-like.accdb"));

        // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1):
        // StDevP/VarP(BigInt) return Double (Type 7); StDevP/VarP(GUID) fail ACE 3600; StDevP/VarP(Binary) fail ACE 3464.
        using (BoundSelect? sdpB = BoundSelect.Prepare("SELECT StDevP(B) AS x FROM A", db1, out SqlFailure? sdpBFail))
        {
            Assert.Null(sdpBFail);
            Assert.Equal(7, sdpB!.Columns[0].FieldType);
        }
        using (BoundSelect? vpB = BoundSelect.Prepare("SELECT VarP(B) AS x FROM A", db1, out SqlFailure? vpBFail))
        {
            Assert.Null(vpBFail);
            Assert.Equal(7, vpB!.Columns[0].FieldType);
        }
        Assert.Null(BoundSelect.Prepare("SELECT StDevP(G) AS x FROM A", db1, out SqlFailure? sdpGFail));
        Assert.Equal(3600, sdpGFail?.Number);
        Assert.Null(BoundSelect.Prepare("SELECT VarP(G) AS x FROM A", db1, out SqlFailure? vpGFail));
        Assert.Equal(3600, vpGFail?.Number);
        Assert.Null(BoundSelect.Prepare("SELECT StDevP(Bin) AS x FROM A", db1, out SqlFailure? sdpBinFail));
        Assert.Equal(3464, sdpBinFail?.Number);

        // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a25, a26):
        // Sum(Text) / Avg(Text) over numeric-only bare Text columns parse as Double (Field.Type 7, Size 8).
        Assert.True(ActionExecutor.Execute("CREATE TABLE TN (ID LONG PRIMARY KEY, S TEXT(20))", db1, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TN VALUES (1, '10')", db1, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TN VALUES (2, '20')", db1, DbFailOnError).Succeeded);
        using (BoundSelect? sumTxt = BoundSelect.Prepare("SELECT Sum(S) AS total, Avg(S) AS avgVal FROM TN", db1, out SqlFailure? stBind))
        {
            Assert.Null(stBind);
            using SelectCursor? stCur = SelectCursor.Open(sumTxt!, db1, ResultKind.Snapshot, out SqlFailure? stOpen);
            Assert.Null(stOpen);
            Assert.True(stCur!.Read(0, out NativeVariant sVal, out _));
            Assert.True(stCur.Read(1, out NativeVariant aVal, out _));
            Assert.Equal(30.0, sVal.Double);
            Assert.Equal(15.0, aVal.Double);
        }

        // Indexed NOT LIKE / LIKE Null unrecorded neighbours: ANSI-92 / ALIKE, consecutive '**', non-ASCII patterns.
        AssertPrepareNotModelled(db1, "SELECT ID FROM SA WHERE S NOT LIKE 'a**'", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(db1, "SELECT ID FROM SA WHERE S NOT LIKE '\u00E4*'", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(db1, "SELECT ID FROM SA WHERE S NOT ALIKE 'a%'", "NotModelled.NotAlike");
        AssertPrepareNotModelled(db1, "SELECT ID FROM SA WHERE S ALIKE Null", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(db1, "SELECT ID FROM SA WHERE S NOT ALIKE Null", "NotModelled.NotAlike");

        string p4Path = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q100-ready-gate",
            "sql-mixed-order-subquery-and-distinct-memo-accdb",
            "r-q100-ready-gate.sql-mixed-order-subquery-and-distinct-memo-accdb.d1cd977115.a1.json");
        using var db4 = new WritableSqlFixture(ReadKeptSnapshot(p4Path, "q100-p4-sql.accdb"));

        // Non-DISTINCT derived Binary / GUID and derived expression-typed Binary DISTINCT stay refused.
        AssertPrepareNotModelled(db4, "SELECT Bin FROM (SELECT Bin FROM DM) AS Sub", "NotModelled.FieldType");
        AssertPrepareNotModelled(db4, "SELECT G FROM (SELECT G FROM DM) AS Sub", "NotModelled.FieldType");
        AssertPrepareNotModelled(db4, "SELECT DISTINCT * FROM (SELECT Bin FROM DM) AS Sub", "NotModelled.DistinctLongBinary");
        AssertPrepareNotModelled(db4, "SELECT DISTINCT * FROM (SELECT G FROM DM) AS Sub", "NotModelled.FieldType");
        AssertPrepareNotModelled(db4, "SELECT DISTINCT V FROM (SELECT Switch(ID=1, 10, ID=4, Null) AS V FROM MO) AS Sub", "NotModelled.FieldType");

        // Switch mixed non-text Binary projection with unrecorded Currency arm stays NotModelled.ExpressionFieldType;
        // Text+Double+Null Switch now binds as Text (Field.Type 10) per r-q126 (m07, m25).
        using (BoundSelect? curPlan = BoundSelect.Prepare("SELECT ID, Switch(ID=1, 10, ID=2, CCur(5), ID=4, Null) AS V FROM MO ORDER BY 2, ID", db4, out SqlFailure? curBindFail))
        {
            Assert.Null(curBindFail);
            Assert.NotNull(curPlan);
            Assert.Equal(ColumnTypeRule.NotModelled, curPlan!.Columns[1].TypeRule);
            Assert.Equal("NotModelled.ExpressionFieldType", curPlan.Columns[1].TypeOpen);
            Assert.Null(curPlan.Columns[1].FieldType);
        }
        using (BoundSelect? dblTextPlan = BoundSelect.Prepare("SELECT ID, Switch(ID=1, 'b', ID=2, 1.5E+2, ID=4, Null) AS V FROM MO", db4, out SqlFailure? dblBindFail))
        {
            Assert.Null(dblBindFail);
            Assert.NotNull(dblTextPlan);
            Assert.Equal(10, dblTextPlan!.Columns[1].FieldType);
        }
    }

    private static void AssertPrepareNotModelled(ISqlDatabase db, string sql, string expected)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.True(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(expected, fail.NotModelled);
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expected, bool allowBindNotModelled = false)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        if (bindFail is not null)
        {
            Assert.True(allowBindNotModelled, $"Unexpected bind failure for '{sql}': {bindFail}");
            Assert.True(bindFail.IsNotModelled, bindFail.ToString());
            return;
        }
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(cur);
        Assert.NotNull(openFail);
        Assert.True(openFail!.IsNotModelled, openFail.ToString());
        Assert.Equal(expected, openFail.NotModelled);
    }

    private static byte[] ReadKeptSnapshot(string recordPath, string fileName)
    {
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.GetProperty("event").GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept snapshot for '{fileName}' not found in '{recordPath}'.");
    }

    private sealed class ActiveRs(BoundSelect plan, SelectCursor cursor) : IDisposable
    {
        public BoundSelect Plan { get; } = plan;
        public SelectCursor Cursor { get; } = cursor;
        public bool Positioned { get; set; }
        public void Dispose()
        {
            Cursor.Dispose();
            Plan.Dispose();
        }
    }

    private sealed class ActiveFields(ActiveRs rs)
    {
        public ActiveRs Rs { get; } = rs;
    }

    private sealed class ActiveField(ActiveRs rs, int ordinal)
    {
        public ActiveRs Rs { get; } = rs;
        public int Ordinal { get; } = ordinal;
    }

    private static (int Queries, int Assertions) ReplayRecordSelects(string recordPath, ISqlDatabase db, string startAfterEventLabel)
    {
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(rec.Capture);

        bool started = false;
        int queries = 0;
        int assertions = 0;
        var objects = new Dictionary<string, object>(StringComparer.Ordinal);
        var openCursors = new List<ActiveRs>();
        try
        {
            foreach (CaptureEvent ev in rec.Capture!.Events)
            {
                if (!started)
                {
                    if (ev is FilesEvent fe && fe.Label == startAfterEventLabel)
                    {
                        started = true;
                    }
                    continue;
                }
                if (ev is not InvokeEvent e)
                {
                    continue;
                }
                if (e.Target == "db" && e.Member == "OpenRecordset" && e.Args.Count > 0 && e.Args[0].Text is { } sql)
                {
                    queries++;
                    int mode = e.Args.Count > 1 && int.TryParse(e.Args[1].Integer, out int parsedMode) ? parsedMode : 4;
                    ResultKind kind = mode == 4 ? ResultKind.Snapshot : ResultKind.Dynaset;

                    BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
                    if (e.ExcepInfo is { } ex)
                    {
                        int expectedErr = Convert.ToInt32(ex.Scode, 16) & 0xFFFF;
                        if (bindFail is not null)
                        {
                            Assert.False(bindFail.IsNotModelled, $"#{e.Seq} '{sql}': unexpected NotModelled {bindFail}");
                            Assert.Equal(expectedErr, bindFail.Number);
                            assertions++;
                            continue;
                        }
                        using (plan!)
                        {
                            using SelectCursor? failCur = SelectCursor.Open(plan!, db, kind, out SqlFailure? openFail);
                            Assert.Null(failCur);
                            Assert.NotNull(openFail);
                            Assert.False(openFail!.IsNotModelled, $"#{e.Seq} '{sql}': unexpected NotModelled {openFail}");
                            Assert.Equal(expectedErr, openFail.Number);
                            assertions++;
                            continue;
                        }
                    }

                    Assert.True(plan is not null && bindFail is null, $"#{e.Seq} '{sql}': bind failed: {bindFail}");
                    SelectCursor? cur = SelectCursor.Open(plan!, db, kind, out SqlFailure? openErr);
                    Assert.True(cur is not null && openErr is null, $"#{e.Seq} '{sql}': open failed: {openErr}");
                    var active = new ActiveRs(plan!, cur!);
                    if (cur!.MoveFirst() == MoveOutcome.Moved)
                    {
                        active.Positioned = true;
                    }
                    openCursors.Add(active);
                    if (e.Bind is { } bindName)
                    {
                        objects[bindName] = active;
                    }
                    assertions++;
                    continue;
                }

                if (!objects.TryGetValue(e.Target, out object? target))
                {
                    continue;
                }

                switch (target)
                {
                    case ActiveRs rs:
                        switch (e.Member)
                        {
                            case "Fields":
                                if (e.Bind is { } fldsBind)
                                {
                                    objects[fldsBind] = new ActiveFields(rs);
                                }
                                break;
                            case "EOF":
                                bool expectedEof = e.Result?.Integer != "0";
                                Assert.True(expectedEof == rs.Cursor.Eof, $"#{e.Seq} {e.Target}.EOF: expected {expectedEof}, actual {rs.Cursor.Eof}");
                                assertions++;
                                break;
                            case "MoveNext":
                                rs.Cursor.MoveNext();
                                break;
                            case "Collect":
                                {
                                    int ord = ResolveOrdinal(rs.Plan, e.Args[0]);
                                    Assert.True(rs.Cursor.Read(ord, out NativeVariant actual, out SqlFailure? readFail), $"#{e.Seq} {e.Target}.Collect({ord}): {readFail}");
                                    AssertVariantExact($"#{e.Seq} {e.Target}.Collect({ord})", e.Result!, actual);
                                    assertions++;
                                    break;
                                }
                            case "Close":
                                rs.Dispose();
                                objects.Remove(e.Target);
                                break;
                        }
                        break;
                    case ActiveFields flds:
                        switch (e.Member)
                        {
                            case "Count":
                                Assert.Equal(int.Parse(e.Result!.Integer!), flds.Rs.Plan.Columns.Count);
                                assertions++;
                                break;
                            case "Item":
                                {
                                    int ord = ResolveOrdinal(flds.Rs.Plan, e.Args[0]);
                                    if (e.Bind is { } fldBind)
                                    {
                                        objects[fldBind] = new ActiveField(flds.Rs, ord);
                                    }
                                    break;
                                }
                        }
                        break;
                    case ActiveField fld:
                        ResultColumn col = fld.Rs.Plan.Columns[fld.Ordinal];
                        switch (e.Member)
                        {
                            case "Name":
                                Assert.Equal(e.Result!.Text, col.Name);
                                assertions++;
                                break;
                            case "Type":
                                Assert.Equal(int.Parse(e.Result!.Integer!), col.FieldType);
                                assertions++;
                                break;
                            case "Size":
                                Assert.Equal(int.Parse(e.Result!.Integer!), col.Size);
                                assertions++;
                                break;
                            case "Value":
                                Assert.True(fld.Rs.Cursor.Read(fld.Ordinal, out NativeVariant actual, out SqlFailure? readFail), $"#{e.Seq} {e.Target}.Value: {readFail}");
                                AssertVariantExact($"#{e.Seq} {e.Target}.Value", e.Result!, actual);
                                assertions++;
                                break;
                        }
                        break;
                }
            }
        }
        finally
        {
            foreach (ActiveRs rs in openCursors)
            {
                rs.Dispose();
            }
        }
        return (queries, assertions);
    }

    private static int ResolveOrdinal(BoundSelect plan, CapturedValue arg)
    {
        if (arg.Integer is { } s && int.TryParse(s, out int ord))
        {
            return ord;
        }
        if (arg.Text is { } name)
        {
            for (int i = 0; i < plan.Columns.Count; i++)
            {
                if (string.Equals(plan.Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }
        throw new InvalidOperationException($"Cannot resolve column ordinal from {arg}.");
    }

    private static unsafe void AssertVariantExact(string where, CapturedValue expected, NativeVariant actual)
    {
        ushort expectedVt = (ushort)expected.Vt;
        Assert.True(expectedVt == actual.Vt, $"{where}: expected VT=0x{expectedVt:X4} ({expected.VtName}), actual VT=0x{actual.Vt:X4}");
        switch ((VarType)expectedVt)
        {
            case VarType.Null or VarType.Empty:
                break;
            case VarType.Bool:
                short expBool = short.Parse(expected.Integer!);
                short actBool = unchecked((short)actual.Int64);
                Assert.True(expBool == actBool, $"{where}: expected bool {expBool}, actual {actBool}");
                break;
            case VarType.I2:
                short actI2 = unchecked((short)actual.Int64);
                Assert.True(short.Parse(expected.Integer!) == actI2, $"{where}: expected I2 {expected.Integer}, actual {actI2}");
                break;
            case VarType.I4:
                int actI4 = unchecked((int)actual.Int64);
                Assert.True(int.Parse(expected.Integer!) == actI4, $"{where}: expected I4 {expected.Integer}, actual {actI4}");
                break;
            case VarType.I8:
                Assert.True(long.Parse(expected.Integer!) == actual.Int64, $"{where}: expected I8 {expected.Integer}, actual {actual.Int64}");
                break;
            case VarType.Currency:
                byte[] expCyBits = Convert.FromHexString(expected.Bits!);
                long expCy = BitConverter.ToInt64(expCyBits, 0);
                Assert.True(expCy == actual.Int64, $"{where}: expected CY bits={expected.Bits} ({expCy}), actual {actual.Int64}");
                break;
            case VarType.Date or VarType.R8:
                byte[] expBits = Convert.FromHexString(expected.Bits!);
                long expI64 = BitConverter.ToInt64(expBits, 0);
                long actI64 = BitConverter.DoubleToInt64Bits(actual.Double);
                Assert.True(
                    expI64 == actI64,
                    $"{where}: expected R8/Date bits={expected.Bits} ({BitConverter.Int64BitsToDouble(expI64):G17}), actual bits={Convert.ToHexStringLower(BitConverter.GetBytes(actI64))} ({actual.Double:G17})");
                break;
            case VarType.Bstr:
                string actStr = Bstrs.Chars(actual.Pointer).ToString();
                Assert.True(expected.Text == actStr, $"{where}: expected BSTR '{expected.Text}', actual '{actStr}'");
                break;
            case VarType.Decimal:
                DecimalValue actDec = OwnedVariant.ReadDecimal(actual);
                byte expScale = (byte)expected.Decimal!.Scale;
                bool expNeg = expected.Decimal.Sign != 0;
                ulong expLo64 = expected.Decimal.Lo64;
                Assert.True(
                    expScale == actDec.Scale && expNeg == actDec.Negative && expected.Decimal.Hi32 == actDec.High32 && expLo64 == actDec.Low64,
                    $"{where}: expected DECIMAL(s={expScale},neg={expNeg},hi={expected.Decimal.Hi32:X8},lo64={expLo64:X16}), actual(s={actDec.Scale},neg={actDec.Negative},hi={actDec.High32:X8},lo64={actDec.Low64:X16})");
                break;
            case VarType.Array | VarType.UI1:
                byte[] expBytes = Convert.FromHexString(expected.Array?.Bytes ?? "");
                (int Lower, int Count)[] shape = SafeArrays.Shape(actual.Pointer);
                Assert.Single(shape);
                byte[] actBytes = shape[0].Count == 0
                    ? []
                    : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(actual.Pointer, shape[0].Lower), shape[0].Count).ToArray();
                Assert.True(
                    expBytes.SequenceEqual(actBytes),
                    $"{where}: expected bytes {Convert.ToHexStringLower(expBytes)}, actual {Convert.ToHexStringLower(actBytes)}");
                break;
            default:
                throw new InvalidOperationException($"{where}: unhandled VT=0x{expectedVt:X4}");
        }
    }
}
