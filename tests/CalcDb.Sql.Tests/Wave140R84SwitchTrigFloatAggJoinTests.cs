using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 140 Track 2 SQL &amp; QueryDef replay tests covering all three <c>r-q84-ready-gate</c> records:
/// <list type="bullet">
/// <item><c>BUG-SMP-067</c> (<c>evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb</c>, <c>380a351e88.a1</c>):
/// <c>Switch</c> with 8/10/12 args, <c>Tan</c> / <c>FV</c> / <c>PV</c> / <c>SLN</c> exact <c>VT_R8</c> bit patterns,
/// literal-Null &amp; column-Null DAO 3464, and <c>SLN(..., 0)</c> DAO 5 (<c>Invalid procedure call</c>).</item>
/// <item><c>BUG-SMP-064</c> (<c>evidence/r-q84-ready-gate/sql-floating-sum-avg-over-join-accdb</c>, <c>803ab4daf6.a1</c>):
/// <c>Sum</c>/<c>Avg</c> of <c>DOUBLE</c>/<c>SINGLE</c> (<c>dbDouble</c>, Type 7) and <c>CURRENCY</c> (<c>dbCurrency</c>, Type 5)
/// over <c>INNER JOIN</c> and <c>LEFT JOIN</c> with 1-col and 2-col <c>GROUP BY</c>, plus <c>First</c>/<c>Var</c>/<c>RIGHT JOIN</c>
/// and &gt;16-row join aggregates (Book v1.3 <c>RC-66</c>).</item>
/// <item><c>BUG-HRV-103</c> + <c>BUG-HRV-057</c>
/// (<c>evidence/r-q84-ready-gate/sql-inner-over-chained-left-join-and-qdef-right-join-accdb</c>, <c>4cd1e8028b.a1</c>):
/// <c>INNER JOIN</c> over nullable side of <c>LEFT JOIN</c> refused 3296 in both <c>CreateQueryDef</c> and <c>OpenRecordset</c>,
/// preserved-side admitted, aliased <c>RIGHT JOIN</c> and 3-way nested <c>INNER JOIN</c> <c>CreateQueryDef</c> with 0
/// <see cref="NativeImageComparison"/> findings against ACE 16's <c>p1</c> kept image.</item>
/// </list>
/// </summary>
public sealed class Wave140R84SwitchTrigFloatAggJoinTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R84SwitchTanFinRelPath =
        "evidence/r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb/" +
        "r-q84-ready-gate.switch-arity-and-tan-fv-pv-sln-accdb.380a351e88.a1.json";

    private const string R84FloatAggJoinRelPath =
        "evidence/r-q84-ready-gate/sql-floating-sum-avg-over-join-accdb/" +
        "r-q84-ready-gate.sql-floating-sum-avg-over-join-accdb.803ab4daf6.a1.json";

    private const string R84JoinChainRightQdRelPath =
        "evidence/r-q84-ready-gate/sql-inner-over-chained-left-join-and-qdef-right-join-accdb/" +
        "r-q84-ready-gate.sql-inner-over-chained-left-join-and-qdef-right-join-accdb.4cd1e8028b.a1.json";

    [Fact]
    public void R84_switch_arity_and_tan_fv_pv_sln_replays_all_calls_of_380a351e88()
    {
        byte[] p0 = ReadHandle(R84SwitchTanFinRelPath, "p0");
        using var db = new WritableSqlFixture(p0);

        // Call 17: Switch with 8 args (4 pairs), matched + no-match -> VT_NULL, Field.Type=10 (Expression Size=null -> DAO Size 0).
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, Switch(Credit >= 1000, 'Gold', Credit >= 100, 'Silver', Credit > 0, 'Bronze', True, 'Zero') AS Tier4, " +
            "Switch(Credit >= 1000, 'Gold', Credit >= 100, 'Silver', Credit > 0, 'Bronze', Credit < 0, 'Neg') AS Tier4NoMatch " +
            "FROM Accounts ORDER BY ID",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("ID", 4, (int?)4), ("Tier4", 10, (int?)null), ("Tier4NoMatch", 10, (int?)null)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(
                ["1|Gold|Gold", "2|Silver|Silver", "3|Bronze|Bronze", "4|Zero|NULL", "5|Zero|NULL"],
                ReadRows(cur!));
        }

        // Call 24: Switch with 10 args (5 pairs) and 12 args (6 pairs), Field.Type=10 (Expression Size=null -> DAO Size 0).
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, Switch(Credit >= 1000, 'P1', Credit >= 500, 'P2', Credit >= 100, 'P3', Credit > 0, 'P4', True, 'P5') AS Sw10, " +
            "Switch(Credit >= 2000, 'S1', Credit >= 1000, 'S2', Credit >= 500, 'S3', Credit >= 100, 'S4', Credit > 0, 'S5', True, 'S6') AS Sw12 " +
            "FROM Accounts ORDER BY ID",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("ID", 4, (int?)4), ("Sw10", 10, (int?)null), ("Sw12", 10, (int?)null)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(
                ["1|P1|S2", "2|P3|S4", "3|P4|S5", "4|P5|S6", "5|P5|S6"],
                ReadRows(cur!));
        }

        // Call 31: Tan(0.5), Round(Tan(0.5), 6), Tan(0) -> Type=7 (Expression Size=null -> DAO Size 8) exact VT_R8 bits.
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, Tan(0.5) AS TRaw, Round(Tan(0.5), 6) AS T1, Tan(0) AS T0 FROM Accounts WHERE ID = 1",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("ID", 4, (int?)4), ("TRaw", 7, (int?)null), ("T1", 7, (int?)null), ("T0", 7, (int?)null)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            cur!.MoveFirst();
            Assert.False(cur.Eof);
            Assert.True(cur.Read(0, out NativeVariant vId, out _));
            Assert.Equal(1, (int)vId.Int64);
            Assert.True(cur.Read(1, out NativeVariant tRaw, out _));
            Assert.Equal(0x3FE1_7B4F_5BF3_474AUL, BitConverter.DoubleToUInt64Bits(tRaw.Double));
            Assert.True(cur.Read(2, out NativeVariant t1, out _));
            Assert.Equal(BitConverter.DoubleToUInt64Bits(0.546302), BitConverter.DoubleToUInt64Bits(t1.Double));
            Assert.True(cur.Read(3, out NativeVariant t0, out _));
            Assert.Equal(0x0000_0000_0000_0000UL, BitConverter.DoubleToUInt64Bits(t0.Double));
        }

        // Call 37: literal Tan(Null) fails DAO 3464 at OpenRecordset.
        AssertOpenAce(db, "SELECT Tan(Null) AS TN FROM Accounts WHERE ID = 1", 3464, SqlMessages.DataTypeMismatch);

        // Calls 38..40: column-Null Tan(Credit) opens with Type=7 (Expression Size=null -> DAO Size 8), then fails 3464 at Field.Value read.
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, Tan(Credit) AS TColNull FROM Accounts WHERE ID = 5",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("ID", 4, (int?)4), ("TColNull", 7, (int?)null)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            cur!.MoveFirst();
            Assert.False(cur.Eof);
            Assert.True(cur.Read(0, out NativeVariant vId, out _));
            Assert.Equal(5, (int)vId.Int64);
            Assert.False(cur.Read(1, out _, out SqlFailure? readFail));
            Assert.NotNull(readFail);
            Assert.False(readFail!.IsNotModelled);
            Assert.Equal(3464, readFail.Number);
        }

        // Call 44: FV(3, 5, zero-rate, raw) -> Type=7 (Expression Size=null -> DAO Size 8) exact values.
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT Round(FV(0.05/12, 12, -100), 4) AS Fv3, Round(FV(0.05/12, 12, -100, -500, 1), 4) AS Fv5, " +
            "Round(FV(0, 12, -100, -500, 0), 4) AS FvZeroRate, FV(0.05/12, 12, -100) AS Fv3Raw FROM Accounts WHERE ID = 1",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("Fv3", 7, (int?)null), ("Fv5", 7, (int?)null), ("FvZeroRate", 7, (int?)null), ("Fv3Raw", 7, (int?)null)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            cur!.MoveFirst();
            Assert.False(cur.Eof);
            Assert.True(cur.Read(0, out NativeVariant fv3, out _));
            Assert.Equal(1227.8855, fv3.Double);
            Assert.True(cur.Read(1, out NativeVariant fv5, out _));
            Assert.Equal(1758.5827, fv5.Double);
            Assert.True(cur.Read(2, out NativeVariant fv0, out _));
            Assert.Equal(1700.0, fv0.Double);
            Assert.True(cur.Read(3, out NativeVariant fvRaw, out _));
            Assert.Equal(BitConverter.DoubleToInt64Bits(1227.8855491615914), BitConverter.DoubleToInt64Bits(fvRaw.Double));
        }

        // Call 50: literal FV(Null, 12, -100) fails DAO 3464 at OpenRecordset.
        AssertOpenAce(db, "SELECT FV(Null, 12, -100) AS FvNull FROM Accounts WHERE ID = 1", 3464, SqlMessages.DataTypeMismatch);

        // Calls 51..53: column-Null FV(Rate, NPer, Pmt) opens with Type=7 (Expression Size=null -> DAO Size 8), then fails 3464 at Field.Value read.
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, FV(Rate, NPer, Pmt) AS FvColNull FROM Accounts WHERE ID = 5",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("ID", 4, (int?)4), ("FvColNull", 7, (int?)null)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            cur!.MoveFirst();
            Assert.False(cur.Eof);
            Assert.True(cur.Read(0, out NativeVariant vId, out _));
            Assert.Equal(5, (int)vId.Int64);
            Assert.False(cur.Read(1, out _, out SqlFailure? readFail));
            Assert.NotNull(readFail);
            Assert.False(readFail!.IsNotModelled);
            Assert.Equal(3464, readFail.Number);
        }

        // Call 57: PV(3, 5, zero-rate, raw) -> Type=7 (Expression Size=null -> DAO Size 8) exact values.
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT Round(PV(0.05/12, 12, -100), 4) AS Pv3, Round(PV(0.05/12, 12, -100, 500, 1), 4) AS Pv5, " +
            "Round(PV(0, 12, -100, 500, 0), 4) AS PvZeroRate, PV(0.05/12, 12, -100) AS Pv3Raw FROM Accounts WHERE ID = 1",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("Pv3", 7, (int?)null), ("Pv5", 7, (int?)null), ("PvZeroRate", 7, (int?)null), ("Pv3Raw", 7, (int?)null)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            cur!.MoveFirst();
            Assert.False(cur.Eof);
            Assert.True(cur.Read(0, out NativeVariant pv3, out _));
            Assert.Equal(1168.1222, pv3.Double);
            Assert.True(cur.Read(1, out NativeVariant pv5, out _));
            Assert.Equal(697.3253, pv5.Double);
            Assert.True(cur.Read(2, out NativeVariant pv0, out _));
            Assert.Equal(700.0, pv0.Double);
            Assert.True(cur.Read(3, out NativeVariant pvRaw, out _));
            Assert.Equal(BitConverter.DoubleToInt64Bits(1168.1222004298158), BitConverter.DoubleToInt64Bits(pvRaw.Double));
        }

        // Call 63: column-driven FV(Rate/12, NPer, Pmt) and PV(Rate/12, NPer, Pmt) for ID IN (1, 2).
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, Round(FV(Rate/12, NPer, Pmt), 4) AS FvCol, Round(PV(Rate/12, NPer, Pmt), 4) AS PvCol " +
            "FROM Accounts WHERE ID IN (1, 2) ORDER BY ID",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("ID", 4, (int?)4), ("FvCol", 7, (int?)null), ("PvCol", 7, (int?)null)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["1|1227.8855|1168.1222", "2|1200|1200"], ReadRows(cur!));
        }

        // Call 70: SLN literals & columns -> Type=7 (Expression Size=null -> DAO Size 8).
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT ID, Round(SLN(1000, 100, 9), 4) AS Sln1, Round(SLN(1000, 100, 4), 4) AS Sln2, SLN(Cost, Salvage, Life) AS SlnCol " +
            "FROM Accounts WHERE ID IN (1, 2) ORDER BY ID",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("ID", 4, (int?)4), ("Sln1", 7, (int?)null), ("Sln2", 7, (int?)null), ("SlnCol", 7, (int?)null)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["1|100|225|100", "2|100|225|225"], ReadRows(cur!));
        }

        // Call 77: SLN(1000, 100, 0) fails DAO 5 ("Invalid procedure call") at OpenRecordset.
        AssertOpenAce(db, "SELECT SLN(1000, 100, 0) AS SlnDiv0 FROM Accounts WHERE ID = 1", 5, "Invalid procedure call");
    }

    [Fact]
    public void R84_floating_sum_avg_over_join_replays_all_calls_of_803ab4daf6_and_guards_boundaries()
    {
        byte[] p0 = ReadHandle(R84FloatAggJoinRelPath, "p0");
        using var db = new WritableSqlFixture(p0);

        // Call 21: INNER JOIN + GROUP BY e.Dept across DOUBLE (Hours), SINGLE (Bonus), CURRENCY (Pay).
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT e.Dept, Sum(t.Hours) AS TotalHrs, Avg(t.Hours) AS AvgHrs, Sum(t.Bonus) AS TotalBonus, Sum(t.Pay) AS TotalPay " +
            "FROM Employees AS e INNER JOIN Timesheets AS t ON e.EmpId = t.EmpId GROUP BY e.Dept ORDER BY e.Dept",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("Dept", 10, 20), ("TotalHrs", 7, 8), ("AvgHrs", 7, 8), ("TotalBonus", 7, 8), ("TotalPay", 5, 8)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["Eng|31.25|7.8125|36.5|1371.5"], ReadRows(cur!));
        }

        // Call 28: LEFT JOIN + 2-col GROUP BY (e.EmpId, e.EmpName), unmatched Carol returns VT_NULL.
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT e.EmpId, e.EmpName, Sum(t.Hours) AS TotalHrs, Avg(t.Hours) AS AvgHrs " +
            "FROM Employees AS e LEFT JOIN Timesheets AS t ON e.EmpId = t.EmpId GROUP BY e.EmpId, e.EmpName ORDER BY e.EmpId",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("EmpId", 4, 4), ("EmpName", 10, 30), ("TotalHrs", 7, 8), ("AvgHrs", 7, 8)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(
                ["1|Alice|15.75|7.875", "2|Bob|15.5|7.75", "3|Carol|NULL|NULL"],
                ReadRows(cur!));
        }

        // Call 35: LEFT JOIN + GROUP BY e.EmpId across SINGLE (Bonus -> Type 7) and CURRENCY (Pay -> Type 5).
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT e.EmpId, Sum(t.Bonus) AS TotalBonus, Avg(t.Bonus) AS AvgBonus, Sum(t.Pay) AS TotalPay, Avg(t.Pay) AS AvgPay " +
            "FROM Employees AS e LEFT JOIN Timesheets AS t ON e.EmpId = t.EmpId GROUP BY e.EmpId ORDER BY e.EmpId",
            db,
            out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("EmpId", 4, 4), ("TotalBonus", 7, 8), ("AvgBonus", 7, 8), ("TotalPay", 5, 8), ("AvgPay", 5, 8)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(
                ["1|27.75|9.25|750.75|250.25", "2|8.75|8.75|620.75|310.375", "3|NULL|NULL|NULL|NULL"],
                ReadRows(cur!));
        }

        // Book v1.3 RC-66: strict-order aggregates (First/Last/Var/StDev), RIGHT JOIN, and >16 joined rows execute
        // deterministically in join scan order; MixedFrom stays refused.
        List<string> joinHoursRaw = [];
        List<double> joinHoursNonNull = [];
        using (BoundSelect? hrsPlan = BoundSelect.Prepare(
            "SELECT t.Hours FROM Employees AS e INNER JOIN Timesheets AS t ON e.EmpId = t.EmpId",
            db,
            out SqlFailure? hrsBindFail))
        {
            Assert.Null(hrsBindFail);
            using SelectCursor? cur = SelectCursor.Open(hrsPlan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            foreach (string row in ReadRows(cur!))
            {
                joinHoursRaw.Add(row);
                if (row != "NULL")
                {
                    joinHoursNonNull.Add(double.Parse(row, CultureInfo.InvariantCulture));
                }
            }
        }
        Assert.Equal(4, joinHoursNonNull.Count);
        double hrsSum = 0.0, hrsSumSq = 0.0;
        foreach (double h in joinHoursNonNull)
        {
            hrsSum += h;
            hrsSumSq += h * h;
        }
        double expectedVarHrs = (hrsSumSq - ((hrsSum * hrsSum) / joinHoursNonNull.Count)) / (joinHoursNonNull.Count - 1);

        using (BoundSelect? firstPlan = BoundSelect.Prepare(
            "SELECT e.Dept, First(t.Hours) AS FirstHrs FROM Employees AS e INNER JOIN Timesheets AS t ON e.EmpId = t.EmpId GROUP BY e.Dept",
            db,
            out SqlFailure? firstBindFail))
        {
            Assert.Null(firstBindFail);
            using SelectCursor? cur = SelectCursor.Open(firstPlan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal([$"Eng|{joinHoursRaw[0]}"], ReadRows(cur!));
        }

        using (BoundSelect? varPlan = BoundSelect.Prepare(
            "SELECT e.Dept, Var(t.Hours) AS VarHrs FROM Employees AS e INNER JOIN Timesheets AS t ON e.EmpId = t.EmpId GROUP BY e.Dept",
            db,
            out SqlFailure? varBindFail))
        {
            Assert.Null(varBindFail);
            using SelectCursor? cur = SelectCursor.Open(varPlan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal([$"Eng|{expectedVarHrs.ToString("R", CultureInfo.InvariantCulture)}"], ReadRows(cur!));
        }

        using (BoundSelect? rightPlan = BoundSelect.Prepare(
            "SELECT e.Dept, Sum(t.Hours) AS TotalHrs FROM Employees AS e RIGHT JOIN Timesheets AS t ON e.EmpId = t.EmpId GROUP BY e.Dept",
            db,
            out SqlFailure? rightBindFail))
        {
            Assert.Null(rightBindFail);
            using SelectCursor? cur = SelectCursor.Open(rightPlan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Contains("Eng|31.25", ReadRows(cur!));
        }

        using (BoundSelect? mixedRightPlan = BoundSelect.Prepare(
            "SELECT e.Dept, Sum(t.Hours) AS TotalHrs FROM Employees AS e2, (Employees AS e RIGHT JOIN Timesheets AS t ON e.EmpId = t.EmpId) GROUP BY e.Dept",
            db,
            out SqlFailure? mixedRightFail))
        {
            Assert.Null(mixedRightPlan);
            Assert.Equal("NotModelled.MixedFrom", mixedRightFail?.NotModelled);
        }

        // Push joined row count above 16 (19 joined rows) and verify exact floating Sum over join.
        for (int i = 0; i < 15; i++)
        {
            ActionOutcome ins = ActionExecutor.Execute(
                "INSERT INTO Timesheets (EmpId, Hours, Bonus, Pay) VALUES (1, 1.0, 1.0, 10.00)",
                db,
                options: 128);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
        }
        using (BoundSelect? largePlan = BoundSelect.Prepare(
            "SELECT e.Dept, Sum(t.Hours) AS TotalHrs FROM Employees AS e INNER JOIN Timesheets AS t ON e.EmpId = t.EmpId GROUP BY e.Dept",
            db,
            out SqlFailure? largeBindFail))
        {
            Assert.Null(largeBindFail);
            using SelectCursor? cur = SelectCursor.Open(largePlan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["Eng|46.25"], ReadRows(cur!));
        }
    }

    [Fact]
    public void R84_inner_over_chained_left_join_and_qdef_right_join_matches_4cd1e8028b_structurally()
    {
        byte[] p0 = ReadHandle(R84JoinChainRightQdRelPath, "p0");
        byte[] p1 = ReadHandle(R84JoinChainRightQdRelPath, "p1");

        using var db = new WritableSqlFixture(p0);

        // Calls 24, 26, 28: three admitted QueryDefs.
        (string Name, string CreateSql, string ExpectedSql)[] defs =
        [
            (
                "qRightAliased",
                "SELECT a.Id, b.Tag FROM A AS a RIGHT JOIN B AS b ON a.Id = b.AId ORDER BY b.Id",
                "SELECT a.Id, b.Tag\r\nFROM A AS a RIGHT JOIN B AS b ON a.Id = b.AId\r\nORDER BY b.Id;\r\n"
            ),
            (
                "qNested3Aliased",
                "SELECT a.Id, b.Tag, c.Label FROM (A AS a INNER JOIN B AS b ON a.Id = b.AId) INNER JOIN C AS c ON b.CId = c.Id ORDER BY a.Id",
                "SELECT a.Id, b.Tag, c.Label\r\nFROM (A AS a INNER JOIN B AS b ON a.Id = b.AId) INNER JOIN C AS c ON b.CId = c.Id\r\nORDER BY a.Id;\r\n"
            ),
            (
                "qLeftThenInnerPreserved",
                "SELECT A.Id, B.Tag, C.Label FROM (A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON A.Id = C.Id ORDER BY A.Id",
                "SELECT A.Id, B.Tag, C.Label\r\nFROM (A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON A.Id = C.Id\r\nORDER BY A.Id;\r\n"
            ),
        ];

        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 18, 6, 40, 25));
        foreach ((string name, string sql, _) in defs)
        {
            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
            Assert.True(compiled.Succeeded, $"{name}: {compiled.Failure}");
            SchemaWriter writer = db.OpenSchemaWriter(out string? wFail)!;
            Assert.Null(wFail);
            SchemaOutcome created = writer.CreateQueryDef(
                db.Workspace,
                new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!),
                ts,
                ts,
                out int createdId);
            Assert.True(created.Succeeded, $"{name}: {created.Refused?.NotWritten ?? created.Accepted.Detail}");
            Assert.True(createdId < 0);
            db.OnSchemaPublished(created.ExtentPages);
        }

        // Calls 30 & 31: CreateQueryDef of INNER JOIN referencing nullable side B of inner LEFT JOIN -> DAO 3296.
        const string sqlLeftThenInner =
            "SELECT A.Id, B.Tag, C.Label FROM (A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON B.CId = C.Id ORDER BY A.Id";
        const string sqlInnerThenLeft =
            "SELECT A.Id, B.Tag, C.Label FROM C INNER JOIN (A LEFT JOIN B ON A.Id = B.AId) ON C.Id = B.CId ORDER BY A.Id";

        foreach (string badJoinSql in new[]
        {
            sqlLeftThenInner,
            sqlInnerThenLeft,
            // Compound ON where a secondary conjunct references nullable side B also fails 3296.
            "SELECT A.Id, B.Tag, C.Label FROM (A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON A.Id = C.Id AND B.CId = C.Id ORDER BY A.Id",
        })
        {
            QueryDefinitionCompilation badCompiled = QueryDefinitionCompiler.Compile(badJoinSql);
            Assert.False(badCompiled.Succeeded);
            Assert.NotNull(badCompiled.Failure);
            Assert.False(badCompiled.Failure!.IsNotModelled);
            Assert.Equal(3296, badCompiled.Failure.Number);
            Assert.Equal("JOIN expression not supported.", badCompiled.Failure.Message);
        }

        // Negative boundaries (Entry 101 + Gate 4 Finding 1): unrecorded CreateQueryDef shapes stay NotModelled.QueryDefJoin.
        foreach (string unrecordedJoinSql in new[]
        {
            "SELECT A.Id, B.Tag, C.Label FROM (A RIGHT JOIN B ON A.Id = B.AId) INNER JOIN C ON A.Id = C.Id",
            "SELECT A.Id, B.Tag, C.Label FROM (A RIGHT JOIN B ON A.Id = B.AId) INNER JOIN C ON B.CId = C.Id",
            "SELECT A.Id, B.Tag, C.Label FROM (A LEFT JOIN B ON A.Id = B.AId) INNER JOIN (C RIGHT JOIN A AS a2 ON C.Id = a2.Id) ON A.Id = a2.Id",
            "SELECT A.Id, B.Tag, C.Label FROM ((A LEFT JOIN B ON A.Id = B.AId) INNER JOIN C ON A.Id = C.Id) INNER JOIN C AS c2 ON A.Id = c2.Id",
        })
        {
            QueryDefinitionCompilation unrecorded = QueryDefinitionCompiler.Compile(unrecordedJoinSql);
            Assert.False(unrecorded.Succeeded, unrecordedJoinSql);
            Assert.Equal("NotModelled.QueryDefJoin", unrecorded.Failure?.NotModelled);
        }

        // Flush deferred catalog commit and verify 0 structural findings against ACE 16's p1 kept image.
        (MutationOpen flushOpen, string? flushDetail) = db.Workspace.FlushDeferredCatalogCommit(db.Cache);
        Assert.Equal(MutationOpen.None, flushOpen);
        Assert.Null(flushDetail);
        db.OnSchemaPublished(Math.Max(db.PageCount, db.Cache.KnownExtentPages));

        byte[] candidateBytes = db.Image.Snapshot();
        NativeImageVerdict verdict = NativeImageComparison.Compare(p1, candidateBytes);
        Assert.True(
            verdict.Matched,
            $"Expected structural match against 4cd1e8028b.a1 p1, got {verdict.Status}:\n" +
            string.Join("\n", verdict.Findings.Select(f => $"  [{f.Code}] {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));

        // Calls 40..41: exact QueryDef.SQL readback for all 3 saved queries.
        QueryCatalog queries = ReadQueries(candidateBytes);
        Assert.Equal(3, queries.Queries.Count);
        Assert.Empty(queries.Orphans);
        foreach ((string name, _, string expectedSql) in defs)
        {
            SavedQuery sq = Assert.Single(queries.Queries, q => q.Name == name);
            RenderedSql rendered = QuerySql.Render(sq);
            Assert.Null(rendered.NotModelled);
            Assert.Equal(expectedSql, rendered.Text);
        }

        // Calls 43..47: execute qRightAliased.
        using (BoundSelect? plan = BoundSelect.Prepare(defs[0].ExpectedSql, db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("Id", 4, 4), ("Tag", 10, 20)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["1|B1-C100", "2|B2-no-C", "NULL|B3-no-A"], ReadRows(cur!));
        }

        // Calls 50..54: execute qNested3Aliased.
        using (BoundSelect? plan = BoundSelect.Prepare(defs[1].ExpectedSql, db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("Id", 4, 4), ("Tag", 10, 20), ("Label", 10, 20)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["1|B1-C100|C100"], ReadRows(cur!));
        }

        // Calls 57..61: execute qLeftThenInnerPreserved.
        using (BoundSelect? plan = BoundSelect.Prepare(defs[2].ExpectedSql, db, out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.Equal([("Id", 4, 4), ("Tag", 10, 20), ("Label", 10, 20)],
                plan!.Columns.Select(c => (c.Name, c.FieldType, c.Size)).ToArray());
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.Equal(["1|B1-C100|C1-on-A", "3|NULL|C3-on-A"], ReadRows(cur!));
        }

        // Calls 64 & 65: OpenRecordset of INNER JOIN over nullable side B of inner LEFT JOIN -> DAO 3296.
        foreach (string badSql in new[] { sqlLeftThenInner, sqlInnerThenLeft })
        {
            using BoundSelect? badPlan = BoundSelect.Prepare(badSql, db, out SqlFailure? badBind);
            Assert.Null(badPlan);
            Assert.NotNull(badBind);
            Assert.False(badBind!.IsNotModelled);
            Assert.Equal(3296, badBind.Number);
            Assert.Equal("JOIN expression not supported.", badBind.Message);
        }
    }

    private static void AssertOpenAce(ISqlDatabase db, string sql, int expectedError, string expectedMessage)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(cur);
        Assert.NotNull(openFail);
        Assert.False(openFail!.IsNotModelled);
        Assert.Equal(expectedError, openFail.Number);
        Assert.Equal(expectedMessage, openFail.Message);
    }

    private static List<string> ReadRows(SelectCursor cursor)
    {
        var rows = new List<string>();
        cursor.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            string[] cells = new string[cursor.Columns.Count];
            for (int c = 0; c < cursor.Columns.Count; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                Assert.Null(rf);
                cells[c] = FormatCell(v);
            }
            rows.Add(string.Join("|", cells));
            cursor.MoveNext();
        }
        return rows;
    }

    private static string FormatCell(NativeVariant v) => v.Type switch
    {
        VarType.Null => "NULL",
        VarType.I4 => ((int)v.Int64).ToString(CultureInfo.InvariantCulture),
        VarType.R8 => v.Double.ToString("R", CultureInfo.InvariantCulture),
        VarType.Currency => (v.Int64 / 10000m).ToString("0.####", CultureInfo.InvariantCulture),
        VarType.Bstr => Marshal.PtrToStringBSTR(v.Pointer),
        VarType.Bool => ((short)v.Int64).ToString(CultureInfo.InvariantCulture),
        _ => $"{v.Type}:{v.Int64}",
    };

    private static QueryCatalog ReadQueries(byte[] fileBytes)
    {
        using var file = new MemoryDatabaseFile(fileBytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail, readProperties: true)
            ?? throw new InvalidOperationException($"CatalogBootstrap.Open failed: {catFail}");
        return QueryCatalog.Read(cache, D, cat, file.PageCount, out string? qFail)
            ?? throw new InvalidOperationException($"QueryCatalog.Read failed: {qFail}");
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }
}
