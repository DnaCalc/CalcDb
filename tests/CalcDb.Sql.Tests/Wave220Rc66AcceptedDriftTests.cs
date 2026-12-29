using System.Globalization;

using CalcDb.Evidence;
using CalcDb.Values;
using CalcDb.Foundation;
using CalcDb.Isam;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Flagged live-ACE 16 drift witness suite for owner-approved Book v1.3 <c>RC-66</c> (<c>II-11 &amp; A-03</c>)
/// accepted differences, grounded in <c>evidence/r-q123-rc66-accepted-drift/rc66-accepted-drift-accdb</c>
/// (<c>f3c9872cd8.a1</c>) and <c>evidence/r-q123-rc66-accepted-drift/rc66-accepted-drift-mdb</c> (<c>f0ff317e1e.a1</c>).
/// Every <c>[Trait("Category", "AcceptedDifference")]</c> test here is strictly governed by
/// <see cref="AcceptedDifferenceRegistry"/> and asserts BOTH the exact bounded divergence from ACE 16 and all
/// mandatory relational invariants.
/// </summary>
public sealed unsafe class Wave220Rc66AcceptedDriftTests
{
    private const string DriftAccdbSha = "3373e2a5ed1166006e0e4b13dd28ec16c5cd0c21ed142c69ae58fdd79a8d36de";
    private const string DriftMdbSha = "9d4941789ea125946c8d9b132f7f12ddebbf11f52b493449dce87a8bcda6b220";

    private const string AccdbRecordRelativePath =
        "evidence/r-q123-rc66-accepted-drift/rc66-accepted-drift-accdb/r-q123-rc66-accepted-drift.rc66-accepted-drift-accdb.f3c9872cd8.a1.json";

    private const string MdbRecordRelativePath =
        "evidence/r-q123-rc66-accepted-drift/rc66-accepted-drift-mdb/r-q123-rc66-accepted-drift.rc66-accepted-drift-mdb.f0ff317e1e.a1.json";

    private const string Q1Sql =
        "SELECT Grp, SUM(Val) AS S, FIRST(Val) AS F, LAST(Val) AS L FROM FactF WHERE Tag = 'A' GROUP BY Grp ORDER BY Grp";

    private const string Q2aSql =
        "SELECT D.GId, SUM(F.Val) AS S, FIRST(F.Val) AS F, LAST(F.Val) AS L FROM DimG AS D INNER JOIN FactJ AS F ON D.GId = F.GId GROUP BY D.GId ORDER BY D.GId";

    private const string Q2bSql =
        "SELECT D.Bucket, SUM(F.Val) AS S FROM DimG AS D INNER JOIN FactJ AS F ON D.GId = F.GId GROUP BY D.Bucket ORDER BY D.Bucket";

    private const string Q2cSql =
        "SELECT F.GId, SUM(F.Val) AS S FROM DimG AS D RIGHT JOIN FactJ AS F ON D.GId = F.GId GROUP BY F.GId ORDER BY F.GId";

    private const string Q2dSql =
        "SELECT R.GId, SUM(R.RVal) AS S, FIRST(R.RVal) AS F, LAST(R.RVal) AS L FROM DimG AS D RIGHT JOIN RightDim AS R ON D.GId = R.GId GROUP BY R.GId ORDER BY R.GId";

    private const string Q3aSql =
        "SELECT Grp, SUM(Val) AS S, FIRST(Val) AS F, LAST(Val) AS L FROM (SELECT Grp, Seq, Val FROM FactF WHERE Tag = 'A' ORDER BY Seq ASC) AS sub GROUP BY Grp ORDER BY Grp";

    private const string Q3bSql =
        "SELECT Grp, SUM(Val) AS S, FIRST(Val) AS F, LAST(Val) AS L FROM (SELECT Grp, Seq, Val FROM FactF WHERE Tag = 'A' ORDER BY Seq DESC) AS sub GROUP BY Grp ORDER BY Grp";

    private const string Q4Sql =
        "SELECT D.Bucket, D.GId, F.FId FROM DimG AS D INNER JOIN FactJ AS F ON D.GId = F.GId ORDER BY D.Bucket ASC";

    private const string Q5Sql =
        "SELECT TOP 5 D.GId, F.FId FROM DimG AS D INNER JOIN FactJ AS F ON D.GId = F.GId";

    private const string Q6aSql =
        "SELECT A.Code, SUM(A.Amt) AS TotalAmt FROM SpellA AS A INNER JOIN SpellB AS B ON A.Id = B.SId GROUP BY A.Code ORDER BY A.Code";

    private const string Q6bSql =
        "SELECT DISTINCT A.Code FROM SpellA AS A INNER JOIN SpellB AS B ON A.Id = B.SId ORDER BY A.Code";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "AcceptedDifference")]
    public void RC66_AD_05_Derived_order_by_float_cancellation_differs_from_ACE_elision(bool isMdb)
    {
        (SqlFixture db, EvidenceRecord record) = OpenFixtureAndRecord(isMdb);

        // ACE 16 sealed answers for Q3a (ORDER BY Seq ASC) and Q3b (ORDER BY Seq DESC).
        var aceQ3a = ExtractGetRows(record, Q3aSql, daoCursorType: 4);
        var aceQ3b = ExtractGetRows(record, Q3bSql, daoCursorType: 4);

        Assert.Equal(3, aceQ3a.Length);
        Assert.Equal(3, aceQ3b.Length);

        // ACE 16 elides both derived ORDER BYs on the filtered derived subquery (Grp 1 -> 1.0, Grp 2 -> 0.0 for both Q3a and Q3b).
        double aceQ3aSumGrp1 = aceQ3a[0][1].AsDouble();
        double aceQ3aSumGrp2 = aceQ3a[1][1].AsDouble();
        double aceQ3aSumGrp3 = aceQ3a[2][1].AsDouble();
        Assert.Equal(1.0, aceQ3aSumGrp1);
        Assert.Equal(0.0, aceQ3aSumGrp2);
        Assert.Equal(aceQ3aSumGrp1, aceQ3b[0][1].AsDouble());
        Assert.Equal(aceQ3aSumGrp2, aceQ3b[1][1].AsDouble());

        // CalcDb honors derived ORDER BY when WHERE is present: Q3a yields Grp 1 -> 0.0, Grp 2 -> 1.0.
        List<object?[]> calcQ3a = ExecuteSql(db, Q3aSql, ResultKind.Snapshot);
        List<object?[]> calcQ3b = ExecuteSql(db, Q3bSql, ResultKind.Snapshot);

        Assert.Equal(3, calcQ3a.Count);
        Assert.Equal(3, calcQ3b.Count);

        double calcQ3aSumGrp1 = (double)calcQ3a[0][1]!;
        double calcQ3aSumGrp2 = (double)calcQ3a[1][1]!;
        double calcQ3aSumGrp3 = (double)calcQ3a[2][1]!;

        // Explicit bounded divergence from ACE 16 elision:
        Assert.NotEqual(aceQ3aSumGrp1, calcQ3aSumGrp1);
        Assert.NotEqual(aceQ3aSumGrp2, calcQ3aSumGrp2);
        Assert.Equal(0.0, calcQ3aSumGrp1);
        Assert.Equal(1.0, calcQ3aSumGrp2);

        // Mandatory relational invariants match ACE 16 100%: exact group keys (1, 2, 3) and exact dyadic Grp=3 control bit-for-bit.
        int[] aceGroupKeys = aceQ3a.Select(static r => AsInt32(r[0])).ToArray();
        Assert.Equal(aceGroupKeys, calcQ3a.Select(static r => (int)r[0]!).ToArray());
        Assert.Equal(aceGroupKeys, calcQ3b.Select(static r => (int)r[0]!).ToArray());
        Assert.Equal(BitConverter.DoubleToInt64Bits(aceQ3aSumGrp3), BitConverter.DoubleToInt64Bits(calcQ3aSumGrp3));
        Assert.Equal(BitConverter.DoubleToInt64Bits(aceQ3b[2][1].AsDouble()), BitConverter.DoubleToInt64Bits((double)calcQ3b[2][1]!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "AcceptedDifference")]
    public void RC66_AD_01_Joined_order_by_ties_differs_from_ACE_unstable_quicksort(bool isMdb)
    {
        (SqlFixture db, EvidenceRecord record) = OpenFixtureAndRecord(isMdb);

        // Snapshot (q4_snap, cursor=4) hits the recorded r-par-1 ApplyAceQuicksort rule and preserves ACE's exact sequence.
        (int Bucket, int GId, int FId)[] aceSnapRows = ExtractGetRows(record, Q4Sql, daoCursorType: 4)
            .Select(static r => (AsInt32(r[0]), AsInt32(r[1]), AsInt32(r[2])))
            .ToArray();
        Assert.Equal(60, aceSnapRows.Length);

        (int Bucket, int GId, int FId)[] calcSnapRows = ExecuteSql(db, Q4Sql, ResultKind.Snapshot)
            .Select(static r => ((int)r[0]!, (int)r[1]!, (int)r[2]!))
            .ToArray();
        Assert.Equal(aceSnapRows, calcSnapRows);

        // Dynaset (q4_dyna, cursor=2) is outside the recorded Snapshot path and falls under RC66-AD-01 deterministic order.
        (int Bucket, int GId, int FId)[] aceDynaRows = ExtractGetRows(record, Q4Sql, daoCursorType: 2)
            .Select(static r => (AsInt32(r[0]), AsInt32(r[1]), AsInt32(r[2])))
            .ToArray();
        Assert.Equal(60, aceDynaRows.Length);

        (int Bucket, int GId, int FId)[] calcDynaRows = ExecuteSql(db, Q4Sql, ResultKind.Dynaset)
            .Select(static r => ((int)r[0]!, (int)r[1]!, (int)r[2]!))
            .ToArray();
        Assert.Equal(60, calcDynaRows.Length);

        // Explicit divergence on Dynaset: ACE 16's unstable quicksort scrambles tied rows within Bucket ASC, whereas CalcDb is deterministic.
        Assert.NotEqual(aceDynaRows, calcDynaRows);

        // Mandatory relational invariants: exact 60-row multiset equality and exact monotonic Bucket ASC (18 zeros, 21 ones, 21 twos).
        Assert.Equal(
            aceDynaRows.OrderBy(static r => r.Bucket).ThenBy(static r => r.GId).ThenBy(static r => r.FId).ToArray(),
            calcDynaRows.OrderBy(static r => r.Bucket).ThenBy(static r => r.GId).ThenBy(static r => r.FId).ToArray());

        for (int i = 1; i < calcDynaRows.Length; i++)
        {
            Assert.True(calcDynaRows[i - 1].Bucket <= calcDynaRows[i].Bucket, $"Bucket order violated at index {i}.");
        }
        Assert.Equal(18, calcDynaRows.Count(static r => r.Bucket == 0));
        Assert.Equal(21, calcDynaRows.Count(static r => r.Bucket == 1));
        Assert.Equal(21, calcDynaRows.Count(static r => r.Bucket == 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "AcceptedDifference")]
    public void RC66_AD_07_Joined_representative_spelling_invariants_against_ACE(bool isMdb)
    {
        (SqlFixture db, EvidenceRecord record) = OpenFixtureAndRecord(isMdb);

        var aceQ6a = ExtractGetRows(record, Q6aSql, daoCursorType: 4);
        var aceQ6b = ExtractGetRows(record, Q6bSql, daoCursorType: 4);

        Assert.Equal(3, aceQ6a.Length);
        Assert.Equal(3, aceQ6b.Length);

        string[] aceQ6aSpellings = aceQ6a.Select(static r => r[0].Text!).ToArray();
        double[] aceQ6aSums = aceQ6a.Select(static r => r[1].AsDouble()).ToArray();
        string[] aceQ6bSpellings = aceQ6b.Select(static r => r[0].Text!).ToArray();

        // Even ACE 16 itself returns different representative spellings between GROUP BY and SELECT DISTINCT on the same 24-row join.
        Assert.NotEqual(aceQ6aSpellings, aceQ6bSpellings);

        HashSet<string> actualSpellACodes = ExecuteSql(db, "SELECT Code FROM SpellA", ResultKind.Snapshot)
            .Select(static r => (string)r[0]!)
            .ToHashSet(StringComparer.Ordinal);

        List<object?[]> calcQ6a = ExecuteSql(db, Q6aSql, ResultKind.Snapshot);
        List<object?[]> calcQ6b = ExecuteSql(db, Q6bSql, ResultKind.Snapshot);

        Assert.Equal(3, calcQ6a.Count);
        Assert.Equal(3, calcQ6b.Count);

        string[] calcQ6aSpellings = calcQ6a.Select(static r => (string)r[0]!).ToArray();
        double[] calcQ6aSums = calcQ6a.Select(static r => (double)r[1]!).ToArray();
        string[] calcQ6bSpellings = calcQ6b.Select(static r => (string)r[0]!).ToArray();

        // Exact integer sums (360, 320, 400) match ACE 16.
        Assert.Equal(aceQ6aSums, calcQ6aSums);

        // Case-insensitive equality to ACE 16 and every returned spelling is an actual SpellA.Code input value.
        for (int i = 0; i < 3; i++)
        {
            Assert.True(
                string.Equals(aceQ6aSpellings[i], calcQ6aSpellings[i], StringComparison.OrdinalIgnoreCase),
                $"Q6a[{i}] expected '{aceQ6aSpellings[i]}' (OrdinalIgnoreCase), got '{calcQ6aSpellings[i]}'.");
            Assert.True(
                string.Equals(aceQ6bSpellings[i], calcQ6bSpellings[i], StringComparison.OrdinalIgnoreCase),
                $"Q6b[{i}] expected '{aceQ6bSpellings[i]}' (OrdinalIgnoreCase), got '{calcQ6bSpellings[i]}'.");
            Assert.Contains(calcQ6aSpellings[i], actualSpellACodes);
            Assert.Contains(calcQ6bSpellings[i], actualSpellACodes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "AcceptedDifference")]
    public void RC66_AD_03_04_06_Indexed_and_joined_float_sum_and_top_invariants(bool isMdb)
    {
        (SqlFixture db, EvidenceRecord record) = OpenFixtureAndRecord(isMdb);

        // Q1 (FeedOrderIndex): exact group keys (1, 2, 3), exact non-cancellation Grp=3 control bit-for-bit, finite float folds on cancellation groups.
        var aceQ1 = ExtractGetRows(record, Q1Sql, daoCursorType: 4);
        List<object?[]> calcQ1 = ExecuteSql(db, Q1Sql, ResultKind.Snapshot);
        Assert.Equal(aceQ1.Length, calcQ1.Count);
        Assert.Equal(aceQ1.Select(static r => AsInt32(r[0])).ToArray(), calcQ1.Select(static r => (int)r[0]!).ToArray());
        Assert.All(calcQ1, static r => Assert.True(double.IsFinite((double)r[1]!)));
        Assert.Equal(BitConverter.DoubleToInt64Bits(aceQ1[2][1].AsDouble()), BitConverter.DoubleToInt64Bits((double)calcQ1[2][1]!));

        // Q2a (FeedOrderJoin INNER GROUP BY D.GId): exact 20 groups (1..20) and finite float sums.
        var aceQ2a = ExtractGetRows(record, Q2aSql, daoCursorType: 4);
        List<object?[]> calcQ2a = ExecuteSql(db, Q2aSql, ResultKind.Snapshot);
        Assert.Equal(aceQ2a.Length, calcQ2a.Count);
        Assert.Equal(aceQ2a.Select(static r => AsInt32(r[0])).ToArray(), calcQ2a.Select(static r => (int)r[0]!).ToArray());
        Assert.All(calcQ2a, static r => Assert.True(double.IsFinite((double)r[1]!)));

        // Q2b (FeedOrderJoin INNER GROUP BY D.Bucket): ACE 16 cancels all 3 buckets to (0, 0, 0) while CalcDb preserves buckets (0, 1, 2) with finite folds.
        var aceQ2b = ExtractGetRows(record, Q2bSql, daoCursorType: 4);
        Assert.Equal([0.0, 0.0, 0.0], aceQ2b.Select(static r => r[1].AsDouble()).ToArray());
        List<object?[]> calcQ2b = ExecuteSql(db, Q2bSql, ResultKind.Snapshot);
        Assert.Equal(aceQ2b.Length, calcQ2b.Count);
        Assert.Equal(aceQ2b.Select(static r => AsInt32(r[0])).ToArray(), calcQ2b.Select(static r => (int)r[0]!).ToArray());
        Assert.All(calcQ2b, static r => Assert.True(double.IsFinite((double)r[1]!)));

        // Q2c (FeedOrderJoin RIGHT JOIN FactJ GROUP BY F.GId): exact 20 groups (1..20) and finite float sums.
        var aceQ2c = ExtractGetRows(record, Q2cSql, daoCursorType: 4);
        List<object?[]> calcQ2c = ExecuteSql(db, Q2cSql, ResultKind.Snapshot);
        Assert.Equal(aceQ2c.Length, calcQ2c.Count);
        Assert.Equal(aceQ2c.Select(static r => AsInt32(r[0])).ToArray(), calcQ2c.Select(static r => (int)r[0]!).ToArray());
        Assert.All(calcQ2c, static r => Assert.True(double.IsFinite((double)r[1]!)));

        // Q2d (FeedOrderJoin RIGHT JOIN RightDim GROUP BY R.GId): exact 9 groups (1..9), finite cancellation groups, and exact GId=9 control 42.5 bit-for-bit.
        var aceQ2d = ExtractGetRows(record, Q2dSql, daoCursorType: 4);
        List<object?[]> calcQ2d = ExecuteSql(db, Q2dSql, ResultKind.Snapshot);
        Assert.Equal(aceQ2d.Length, calcQ2d.Count);
        Assert.Equal(aceQ2d.Select(static r => AsInt32(r[0])).ToArray(), calcQ2d.Select(static r => (int)r[0]!).ToArray());
        Assert.All(calcQ2d, static r => Assert.True(double.IsFinite((double)r[1]!)));
        Assert.Equal(BitConverter.DoubleToInt64Bits(aceQ2d[8][1].AsDouble()), BitConverter.DoubleToInt64Bits((double)calcQ2d[8][1]!));

        // Q5 (JoinTop): exact TOP 5 count and every returned (GId, FId) pair is a valid member of the full 60-row join.
        var aceQ5 = ExtractGetRows(record, Q5Sql, daoCursorType: 4);
        Assert.Equal(5, aceQ5.Length);

        HashSet<(int GId, int FId)> fullJoinPairs = ExtractGetRows(record, Q4Sql, daoCursorType: 4)
            .Select(static r => (AsInt32(r[1]), AsInt32(r[2])))
            .ToHashSet();
        Assert.Equal(60, fullJoinPairs.Count);

        List<object?[]> calcQ5 = ExecuteSql(db, Q5Sql, ResultKind.Snapshot);
        Assert.Equal(aceQ5.Length, calcQ5.Count);
        foreach (object?[] row in calcQ5)
        {
            Assert.Contains(((int)row[0]!, (int)row[1]!), fullJoinPairs);
        }
    }

    private static (SqlFixture Db, EvidenceRecord Record) OpenFixtureAndRecord(bool isMdb)
    {
        string fixtureSha = isMdb ? DriftMdbSha : DriftAccdbSha;
        string recordRelPath = isMdb ? MdbRecordRelativePath : AccdbRecordRelativePath;
        string recordPath = Path.Combine(SqlFixture.Root(), recordRelPath.Replace('/', Path.DirectorySeparatorChar));

        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        FileObservation input = record.Capture!.Events.OfType<FilesEvent>().First().Files.Single();
        Assert.Equal(fixtureSha, input.Sha256);

        return (new SqlFixture(fixtureSha), record);
    }

    private static CapturedValue[][] ExtractGetRows(EvidenceRecord record, string sql, int daoCursorType)
    {
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string cursorTypeText = daoCursorType.ToString(CultureInfo.InvariantCulture);

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent open
                || open.Member != "OpenRecordset"
                || open.Args.Count < 2
                || !string.Equals(open.Args[0].Text, sql, StringComparison.Ordinal)
                || !string.Equals(open.Args[1].Integer, cursorTypeText, StringComparison.Ordinal))
            {
                continue;
            }

            string handle = open.Bind!;
            for (int j = i + 1; j < events.Count; j++)
            {
                if (events[j] is InvokeEvent getRows
                    && getRows.Target == handle
                    && getRows.Member == "GetRows"
                    && getRows.Result?.Array is { } array)
                {
                    int colCount = checked((int)array.Bounds[0].Count);
                    int rowCount = checked((int)array.Bounds[1].Count);
                    IReadOnlyList<CapturedValue> elements = array.Elements!;
                    Assert.Equal(colCount * rowCount, elements.Count);

                    var rows = new CapturedValue[rowCount][];
                    for (int r = 0; r < rowCount; r++)
                    {
                        var row = new CapturedValue[colCount];
                        for (int c = 0; c < colCount; c++)
                        {
                            row[c] = elements[r * colCount + c];
                        }
                        rows[r] = row;
                    }
                    return rows;
                }
            }
        }

        throw new InvalidOperationException($"Sealed record '{record.RecordId}' missing GetRows for cursor={daoCursorType}, SQL: {sql}");
    }

    private static int AsInt32(CapturedValue value) =>
        int.Parse(value.Integer!, CultureInfo.InvariantCulture);

    private static List<object?[]> ExecuteSql(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, $"{sql}: bind failed {bindFail}");
        Assert.NotNull(plan);

        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, out SqlFailure? openFail);
        Assert.True(openFail is null, $"{sql} ({kind}): open failed {openFail}");
        Assert.NotNull(cursor);

        var rows = new List<object?[]>();
        for (MoveOutcome m = cursor!.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
        {
            var row = new object?[cursor.Columns.Count];
            for (int c = 0; c < row.Length; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? readFail), $"{sql}: {readFail}");
                row[c] = (VarType)v.Vt switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.I2 => (int)(short)v.Int64,
                    VarType.I4 => (int)v.Int64,
                    VarType.R8 => v.Double,
                    VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
                    VarType.Bool => (short)v.Int64 != 0,
                    _ => throw new NotSupportedException($"Unexpected variant type {(VarType)v.Vt} in {sql}."),
                };
            }
            rows.Add(row);
        }

        Assert.Null(cursor.FetchFailure);
        return rows;
    }
}
