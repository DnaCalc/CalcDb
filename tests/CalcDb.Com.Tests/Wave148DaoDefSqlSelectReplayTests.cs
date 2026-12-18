using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

using Xunit.Abstractions;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 148 Track 1 managed DAO COM replay tests (<c>R-SQL-1</c>, <c>W-06/parser-binder-scan</c>) grounded in 5 sealed ACE 16 records:
/// <list type="bullet">
///   <item><c>evidence/r-def-expr-sql/sql-foreign-identifier-quoting</c> (<c>3c65830983.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/sql-nonstandard-clauses-select</c> (<c>995228bf04.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/sql-select-modifier-order</c> (<c>91a29d217e.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/sql-text-framing-forms</c> (<c>851f4c3811.a1</c>)</item>
///   <item><c>evidence/r-def-expr-sql/str-group-distinct-order-union</c> (<c>1b97fd21ef.a1</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave148DaoDefSqlSelectReplayTests(ITestOutputHelper output) : ComManagedTestBase
{
    private const string DefExprSqlMainFixture = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70"; // r-def-expr-sql-main.accdb

    private static string RepoRoot() => DeclarationGenerationTests.Root();

    private static EvidenceRecord LoadRecord(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
        string file = Directory.EnumerateFiles(dir, "*.json").Single();
        return EvidenceJson.Read<EvidenceRecord>(file);
    }

    [Theory]
    [InlineData("sql-foreign-identifier-quoting")]
    [InlineData("sql-nonstandard-clauses-select")]
    [InlineData("sql-select-modifier-order")]
    [InlineData("sql-text-framing-forms")]
    public void R_def_expr_sql_select_record_replays_every_openrecordset_row_and_error_verbatim(string question) =>
        ReplayRecord(question, expectedNotModelledCalls: null);

    [Fact]
    public void Str_group_distinct_order_union_replays_all_11_deterministic_queries_and_keeps_4_unstable_sort_distinct_union_refused()
    {
        // evidence/r-def-expr-sql/str-group-distinct-order-union (1b97fd21ef.a1):
        // Calls 7, 28, 35, 42, 49, 56, 63, 77, 84, 91, 105 match ACE verbatim (including GROUP BY Text/Memo <= 255 and Min/Max).
        // Calls 14, 21, 70, 98 (SELECT DISTINCT over 38 rows and UNION over 76 rows) hit ACE's >= 16-row unstable sort
        // (r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold) and stay honestly refused as NotModelled.RepresentativeSpelling.
        ReplayRecord("str-group-distinct-order-union", expectedNotModelledCalls: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["14"] = "NotModelled.RepresentativeSpelling",
            ["21"] = "NotModelled.RepresentativeSpelling",
            ["70"] = "NotModelled.RepresentativeSpelling",
            ["98"] = "NotModelled.RepresentativeSpelling",
        });
    }

    private void ReplayRecord(string question, IReadOnlyDictionary<string, string>? expectedNotModelledCalls)
    {
        EvidenceRecord record = LoadRecord("r-def-expr-sql", question);
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string path = CopyFixture(DefExprSqlMainFixture, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: true);

        List<string> mismatches = [];
        int checkedCount = 0;

        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent openCall
                || openCall.Member != "OpenRecordset"
                || openCall.Args.Count < 1
                || openCall.Args[0].Vt != (int)VarType.Bstr
                || openCall.Args[0].Text is not { } sql)
            {
                continue;
            }

            checkedCount++;
            CallResult actual = Method(db, "OpenRecordset", sql, DbOpenSnapshot);
            bool expectedFail = openCall.InvokeHresult is { } hr && !string.Equals(hr, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase);
            if (expectedFail)
            {
                int expectedNum = ParseScodeNumber(openCall.ExcepInfo?.Scode);
                string expectedSource = openCall.ExcepInfo?.Source?.Text ?? "";
                string expectedDesc = openCall.ExcepInfo?.Description?.Text ?? "";
                bool expectedErrorInfo = openCall.ErrorInfo?.Present == true;
                if (actual.Failure is null)
                {
                    mismatches.Add($"[{openCall.ProgramPath}] {Escape(sql)}: expected fail {expectedNum} \"{expectedDesc}\", got S_OK");
                    actual.ReleaseUntaken();
                    continue;
                }
                if (actual.Failure.Kind != FailureKind.Dao
                    || actual.Failure.Number != expectedNum
                    || actual.Failure.Source != expectedSource
                    || actual.Failure.Description != expectedDesc
                    || actual.Failure.PublishesErrorInfo != expectedErrorInfo)
                {
                    mismatches.Add($"[{openCall.ProgramPath}] {Escape(sql)}: expected DAO {expectedNum} {expectedSource} (ei={expectedErrorInfo}) \"{expectedDesc}\", got {actual.Failure.Kind} {actual.Failure.Number} {actual.Failure.Source} (ei={actual.Failure.PublishesErrorInfo}) \"{actual.Failure.Description}\"");
                }
                continue;
            }

            if (expectedNotModelledCalls is not null && expectedNotModelledCalls.TryGetValue(openCall.ProgramPath ?? "", out string? expectedNm))
            {
                if (actual.Failure is null || actual.Failure.Kind != FailureKind.NotModelled
                    || !(actual.Failure.Description?.StartsWith(expectedNm, StringComparison.Ordinal) ?? false))
                {
                    mismatches.Add($"[{openCall.ProgramPath}] {Escape(sql)}: expected {expectedNm}, got {(actual.Failure is null ? "S_OK" : $"{actual.Failure.Kind} \"{actual.Failure.Description}\"")}");
                    actual.ReleaseUntaken();
                }
                continue;
            }

            if (actual.Failure is not null)
            {
                mismatches.Add($"[{openCall.ProgramPath}] {Escape(sql)}: expected S_OK, got {actual.Failure.Kind} {actual.Failure.Number} \"{actual.Failure.Description}\"");
                continue;
            }

            DispatchObject rs = Recover<DispatchObject>(actual);
            try
            {
                int rowIdx = 0;
                int fieldIdx = 0;
                DispatchObject? flds = null;
                bool rsBroken = false;
                for (int j = i + 1; j < events.Count; j++)
                {
                    if (events[j] is not InvokeEvent ce)
                    {
                        continue;
                    }
                    if (ce.Member == "OpenRecordset")
                    {
                        break;
                    }
                    if (ce.Member == "Close" && ce.Target == openCall.Bind)
                    {
                        break;
                    }
                    if (rsBroken)
                    {
                        continue;
                    }
                    if (ce.Member == "EOF" && ce.Flags == 2 && ce.Result?.Integer is { } expEofStr)
                    {
                        bool expEof = expEofStr != "0";
                        CallResult eofRes = Get(rs, "EOF");
                        if (eofRes.Failure is not null)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {Escape(sql)} row {rowIdx}: EOF failed {eofRes.Failure.Kind} {eofRes.Failure.Number} \"{eofRes.Failure.Description}\"");
                            rsBroken = true;
                            continue;
                        }
                        bool actEof = BoolValue(eofRes);
                        if (actEof != expEof)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {Escape(sql)} row {rowIdx}: expected EOF={expEof}, got EOF={actEof}");
                            rsBroken = true;
                            continue;
                        }
                        if (!actEof)
                        {
                            flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                            fieldIdx = 0;
                        }
                    }
                    else if (ce.Member == "Count" && ce.Flags == 2 && flds is not null && ce.Target.EndsWith('f')
                        && short.TryParse(ce.Result?.Integer, CultureInfo.InvariantCulture, out short expCount))
                    {
                        short actCount = Int16Value(Ok(Get(flds, "Count")));
                        if (actCount != expCount)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {Escape(sql)} row {rowIdx}: expected Fields.Count={expCount}, got {actCount}");
                            rsBroken = true;
                        }
                    }
                    else if (ce.Member == "Name" && ce.Flags == 2 && flds is not null && ce.Result?.Text is { } expectedName)
                    {
                        DispatchObject field = Item(flds, fieldIdx);
                        string actualName = TextValue(Ok(Get(field, "Name")));
                        if (actualName != expectedName)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {Escape(sql)} row {rowIdx} col {fieldIdx}: expected Name \"{expectedName}\", got \"{actualName}\"");
                        }
                    }
                    else if (ce.Member == "Type" && ce.Flags == 2 && flds is not null
                        && short.TryParse(ce.Result?.Integer, CultureInfo.InvariantCulture, out short expectedType))
                    {
                        DispatchObject field = Item(flds, fieldIdx);
                        short actualType = Int16Value(Ok(Get(field, "Type")));
                        if (actualType != expectedType)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {Escape(sql)} row {rowIdx} col {fieldIdx}: expected Type {expectedType}, got {actualType}");
                        }
                    }
                    else if (ce.Member == "Value" && ce.Flags == 2 && flds is not null)
                    {
                        DispatchObject field = Item(flds, fieldIdx++);
                        CallResult valRes = Get(field, "Value");
                        if (valRes.Failure is not null)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {Escape(sql)} row {rowIdx} col {fieldIdx - 1}: expected {DescribeExpected(ce.Result)}, got fail {valRes.Failure.Kind} {valRes.Failure.Number} \"{valRes.Failure.Description}\"");
                        }
                        else if (!ValuesMatch(ce.Result, valRes))
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {Escape(sql)} row {rowIdx} col {fieldIdx - 1}: expected {DescribeExpected(ce.Result)}, got {DescribeActual(valRes)}");
                        }
                        valRes.ReleaseUntaken();
                    }
                    else if (ce.Member == "MoveNext")
                    {
                        CallResult moveRes = Method(rs, "MoveNext");
                        if (moveRes.Failure is not null)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {Escape(sql)} row {rowIdx}: MoveNext failed {moveRes.Failure.Kind} {moveRes.Failure.Number} \"{moveRes.Failure.Description}\"");
                            rsBroken = true;
                        }
                        rowIdx++;
                    }
                }
            }
            finally
            {
                Method(rs, "Close").ReleaseUntaken();
            }
        }

        output.WriteLine($"{question}: {checkedCount} queries checked, {mismatches.Count} mismatches");
        foreach (string m in mismatches)
        {
            output.WriteLine("  " + m);
        }
        Assert.Empty(mismatches);
    }

    private static string Escape(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (ch < 0x20 || ch > 0x7E)
            {
                sb.Append($"\\u{(int)ch:X4}");
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static int ParseScodeNumber(string? scode)
    {
        if (string.IsNullOrEmpty(scode))
        {
            return 0;
        }
        string hex = scode.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? scode[2..] : scode;
        return uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint raw)
            ? (int)(raw & 0xFFFF)
            : 0;
    }

    private static bool ValuesMatch(CapturedValue? expected, CallResult actual)
    {
        if (expected is null || (!actual.HasScalar && actual.Value is null))
        {
            return false;
        }
        NativeVariant v = actual.HasScalar ? actual.Scalar : *actual.Value!.Pointer;
        if (v.Vt != expected.Vt)
        {
            return false;
        }
        return (VarType)expected.Vt switch
        {
            VarType.Null => true,
            VarType.I2 => long.TryParse(expected.Integer, CultureInfo.InvariantCulture, out long i2) && unchecked((short)v.Int64) == i2,
            VarType.I4 => long.TryParse(expected.Integer, CultureInfo.InvariantCulture, out long i4) && unchecked((int)v.Int64) == i4,
            VarType.R8 or VarType.Date => expected.Bits is { } bits && BitConverter.DoubleToInt64Bits(v.Double) == BitConverter.ToInt64(Convert.FromHexString(bits)),
            VarType.Bstr => BstrMatches(v.Pointer, expected),
            _ => false,
        };
    }

    private static bool BstrMatches(nint bstr, CapturedValue expected)
    {
        if (expected.Bytes is { } hex)
        {
            byte[] expBytes = Convert.FromHexString(hex);
            ReadOnlySpan<char> chars = Bstrs.Chars(bstr);
            ReadOnlySpan<byte> actBytes = MemoryMarshal.AsBytes(chars);
            return actBytes.SequenceEqual(expBytes);
        }
        return Bstrs.Chars(bstr).SequenceEqual(expected.Text);
    }

    private static string DescribeExpected(CapturedValue? expected) =>
        expected is null ? "<null>" : $"{expected.VtName}:{expected.Integer ?? expected.Display ?? (expected.Text is not null ? "\"" + Escape(expected.Text) + "\"" : expected.Bytes)}";

    private static string DescribeActual(CallResult actual)
    {
        if (!actual.HasScalar && actual.Value is null)
        {
            return "<null>";
        }
        NativeVariant v = actual.HasScalar ? actual.Scalar : *actual.Value!.Pointer;
        return (VarType)v.Vt switch
        {
            VarType.Null => "VT_NULL",
            VarType.I2 => $"VT_I2:{unchecked((short)v.Int64)}",
            VarType.I4 => $"VT_I4:{unchecked((int)v.Int64)}",
            VarType.R8 => $"VT_R8:{v.Double}",
            VarType.Date => $"VT_DATE:{v.Double}",
            VarType.Bstr => $"VT_BSTR:\"{Escape(Bstrs.Chars(v.Pointer).ToString())}\" (hex={Convert.ToHexStringLower(MemoryMarshal.AsBytes(Bstrs.Chars(v.Pointer)))})",
            _ => $"VT_{v.Vt}",
        };
    }
}
