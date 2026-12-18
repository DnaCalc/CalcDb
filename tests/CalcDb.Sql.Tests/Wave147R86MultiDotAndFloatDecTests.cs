using System.Security.Cryptography;

using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Full SQL replay of <c>evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb</c>
/// (<c>753b8196ea.a1</c>) and <c>evidence/r-expr-1b/num-sqr-exp-log-trig</c> (<c>d02a976b9a.a1</c> call 195),
/// serving <c>R-EXPR-1</c>, <c>W-02/685w</c>, and <c>W-06/restricted-scalar</c>.
/// </summary>
public sealed class Wave147R86MultiDotAndFloatDecTests
{
    private const string R86RelPath =
        "evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb/" +
        "r-q86-ready-gate.multi-dot-numeric-and-float-decimal-compare-accdb.753b8196ea.a1.json";

    private const string TrigRelPath =
        "r-expr-1b/num-sqr-exp-log-trig/r-expr-1b.num-sqr-exp-log-trig.d02a976b9a.a1.json";

    [Fact]
    public void R86_replays_every_openrecordset_call_of_753b8196ea_exactly()
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), R86RelPath));
        HandleEvent readEv = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == "p0" && e.Bytes is { Length: > 0 });
        byte[] p0 = Convert.FromHexString(readEv.Bytes!);
        Assert.Equal(readEv.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(p0)));

        IReadOnlyList<CaptureEvent> events = record.Capture.Events;
        using var db = new WritableSqlFixture(p0);
        int succeededQueries = 0;
        int failedQueries = 0;

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent openEv
                || openEv.Target != "db"
                || openEv.Member != "OpenRecordset"
                || openEv.Args is not { Count: > 0 })
            {
                continue;
            }

            string sql = openEv.Args[0].Text!;
            if (openEv.ExcepInfo is { } ex)
            {
                failedQueries++;
                uint scode = Convert.ToUInt32(ex.Scode, 16);
                int expectedErr = (int)(scode & 0xFFFFU);
                string expectedDesc = ex.Description?.Text ?? string.Empty;

                using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
                SqlFailure? actualFail = bindFail;
                if (actualFail is null)
                {
                    using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
                    actualFail = openFail;
                }
                Assert.NotNull(actualFail);
                Assert.False(actualFail!.IsNotModelled, $"[{openEv.ProgramPath}] {sql}: expected ACE {expectedErr}, got {actualFail}");
                Assert.Equal(expectedErr, actualFail.Number);
                Assert.Equal(expectedDesc, actualFail.Message);
                continue;
            }

            succeededQueries++;
            using BoundSelect? okPlan = BoundSelect.Prepare(sql, db, out SqlFailure? okBindFail);
            Assert.True(okBindFail is null, $"[{openEv.ProgramPath}] {sql}: bind failed: {okBindFail}");
            using SelectCursor? okCur = SelectCursor.Open(okPlan!, db, ResultKind.Snapshot, null, out SqlFailure? okOpenFail);
            Assert.True(okOpenFail is null, $"[{openEv.ProgramPath}] {sql}: open failed: {okOpenFail}");
            okCur!.MoveFirst();
            Assert.False(okCur.Eof);

            // Collect this query's recorded fields (Name, optional Type, Value) until the next OpenRecordset / Close.
            var expectedCols = new List<(string Name, short? DaoType, CapturedValue Value)>();
            string? curName = null;
            short? curType = null;
            for (int j = i + 1; j < events.Count; j++)
            {
                if (events[j] is not InvokeEvent ce)
                {
                    continue;
                }
                if (ce.Member == "OpenRecordset" || (ce.Member == "Close" && ce.Target == openEv.Bind))
                {
                    break;
                }
                if (ce.Member == "Name" && ce.Result?.Text is { } name)
                {
                    curName = name;
                    curType = null;
                }
                else if (ce.Member == "Type" && ce.Result?.Integer is { } typeStr)
                {
                    curType = short.Parse(typeStr, System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (ce.Member == "Value" && ce.Result is { } val && curName is not null)
                {
                    expectedCols.Add((curName, curType, val));
                    curName = null;
                    curType = null;
                }
            }

            Assert.Equal(expectedCols.Count, okPlan!.Columns.Count);
            for (int c = 0; c < expectedCols.Count; c++)
            {
                (string expName, short? expDaoType, CapturedValue expVal) = expectedCols[c];
                Assert.Equal(expName, okPlan.Columns[c].Name);
                if (expDaoType.HasValue)
                {
                    int? actualFieldType = okCur.FieldType(c, out string? typeOpen);
                    Assert.True(actualFieldType.HasValue, $"{sql}[{expName}] FieldType open: {typeOpen}");
                    Assert.Equal(expDaoType.Value, actualFieldType.Value);
                }
                Assert.True(okCur.Read(c, out NativeVariant actual, out SqlFailure? readFail), $"{sql}[{expName}]: {readFail}");
                Assert.Equal((ushort)expVal.Vt, actual.Vt);
                switch ((VarType)expVal.Vt)
                {
                    case VarType.I2:
                        Assert.Equal(short.Parse(expVal.Integer!, System.Globalization.CultureInfo.InvariantCulture), unchecked((short)actual.Int64));
                        break;
                    case VarType.I4:
                        Assert.Equal(int.Parse(expVal.Integer!, System.Globalization.CultureInfo.InvariantCulture), unchecked((int)actual.Int64));
                        break;
                    case VarType.Bstr:
                        Assert.Equal(expVal.Text, Bstrs.Chars(actual.Pointer).ToString());
                        break;
                    default:
                        Assert.Fail($"Unexpected recorded VarType {(VarType)expVal.Vt} for {sql}[{expName}]");
                        break;
                }
            }
        }

        Assert.Equal(12, succeededQueries);
        Assert.Equal(10, failedQueries);
    }

    [Fact]
    public void R_expr_1b_num_sqr_exp_log_trig_replays_with_zero_open_and_zero_mismatched()
    {
        // evidence/r-expr-1b/num-sqr-exp-log-trig (d02a976b9a.a1 call 195: Atn(1) * 4 = 3.141592653589793 -> VT_I2 0).
        var replay = new SelectReplayTests.Replay(TrigRelPath);
        replay.Run();
        Assert.Empty(replay.Mismatches);
        Assert.Empty(replay.Open);
        Assert.True(replay.Matched > 0);
    }

    [Fact]
    public void Negative_boundaries_non_sql_multidot_remains_guarded()
    {
        // Unprobed non-SQL contexts refuse multi-dot numeric literals by name.
        using ExpressionSyntax findSyntax = ExpressionSyntax.Parse("1.2.3");
        Assert.Equal("NotModelled.MultiDotNumericLiteral", findSyntax.Failure?.NotModelled);
    }
}
