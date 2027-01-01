using System.Globalization;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

using Xunit.Abstractions;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 146 Track 2 managed DAO COM replay tests (<c>R-EXPR-1</c>, <c>W-06/restricted-scalar</c>) grounded in sealed ACE 16 records:
/// <list type="bullet">
///   <item><c>evidence/r-expr-locale/invoke-1033</c> (<c>3507a7cb0a.a1</c>) and sibling locale variants: initially-empty dynaset <c>AddNew</c>/<c>Update</c> followed by <c>FindFirst</c> (calls 120..143) and locale-invariant SQL expression evaluation (calls 153..198).</item>
///   <item><c>evidence/r-def-expr-sql/expr-literals-date-forms</c> (<c>0073d8d417.a1</c>): date literal grammar and 3075 date syntax excerpts.</item>
///   <item><c>evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix</c> (<c>4cbddc6477.a1</c>): numeric suffix, radix, exponent, and decimal/double literal grammar and 3075 excerpts.</item>
///   <item><c>evidence/r-def-expr-sql/expr-operator-spellings</c> (<c>85baddffce.a1</c>): operator spellings, chaining, trailing-comma <c>IN</c>, and 3075 excerpts.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave146ExprLocaleReplayTests(ITestOutputHelper output) : ComManagedTestBase
{
    private const string DefExprSqlMainFixture = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70"; // r-def-expr-sql-main.accdb

    private static string RepoRoot() => DeclarationGenerationTests.Root();

    private static EvidenceRecord LoadRecord(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
        string file = Directory.EnumerateFiles(dir, "*.json").Single();
        return EvidenceJson.Read<EvidenceRecord>(file);
    }

    private static void AssertDaoFailure(CallResult result, int expectedNumber, string expectedSource, string expectedDescription, bool expectedErrorInfo)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(expectedNumber, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        Assert.Equal(expectedDescription, result.Failure.Description);
        Assert.Equal(expectedErrorInfo, result.Failure.PublishesErrorInfo);
    }

    [Fact]
    public void R_expr_locale_invoke_1033_replays_findfirst_and_sql_through_end()
    {
        // evidence/r-expr-locale/invoke-1033 (3507a7cb0a.a1 calls 3..202):
        // CreateDatabase -> CREATE TABLE L -> OpenRecordset("L", dbOpenDynaset) on empty table ->
        // AddNew/Update rows -> 8 FindFirst calls (120..143) -> 10 scalar SELECTs (153..196).
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);

        Ok(Method(db, "Execute", "CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, D DOUBLE, C CURRENCY, T DATETIME, B BIT, S TEXT(30))", 128));
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "L", DbOpenDynaset)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fID = Item(flds, "ID");
        DispatchObject fD = Item(flds, "D");
        DispatchObject fC = Item(flds, "C");
        DispatchObject fT = Item(flds, "T");
        DispatchObject fB = Item(flds, "B");
        DispatchObject fS = Item(flds, "S");

        // Row 1: "1,5" fails 3421 for D, C, B; succeeds for T.
        Ok(Method(rs, "AddNew"));
        Ok(Put(fID, "Value", 1));
        AssertDaoFailure(Put(fD, "Value", "1,5"), 3421, "DAO.Field", "Data type conversion error.", expectedErrorInfo: true);
        AssertDaoFailure(Put(fC, "Value", "1,5"), 3421, "DAO.Field", "Data type conversion error.", expectedErrorInfo: true);
        Ok(Put(fT, "Value", "1,5"));
        AssertDaoFailure(Put(fB, "Value", "1,5"), 3421, "DAO.Field", "Data type conversion error.", expectedErrorInfo: true);
        Ok(Method(rs, "Update"));

        // Row 2: "1.5" succeeds for D, C, T, B.
        Ok(Method(rs, "AddNew"));
        Ok(Put(fID, "Value", 2));
        Ok(Put(fD, "Value", "1.5"));
        Ok(Put(fC, "Value", "1.5"));
        Ok(Put(fT, "Value", "1.5"));
        Ok(Put(fB, "Value", "1.5"));
        Ok(Method(rs, "Update"));

        // Row 100: S = 1.5 (VT_R8)
        Ok(Method(rs, "AddNew"));
        Ok(Put(fID, "Value", 100));
        Ok(Put(fS, "Value", 1.5d));
        Ok(Method(rs, "Update"));

        // Calls 120..122: FindFirst("D = '1,5'") -> 3464, NoMatch = False, fID = 1.
        AssertDaoFailure(Method(rs, "FindFirst", "D = '1,5'"), 3464, "DAO.Recordset", "Data type mismatch in criteria expression.", expectedErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(fID, "Value"))));

        // Calls 123..125: FindFirst("D = '1.5'") -> 3464, NoMatch = False, fID = 1.
        AssertDaoFailure(Method(rs, "FindFirst", "D = '1.5'"), 3464, "DAO.Recordset", "Data type mismatch in criteria expression.", expectedErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(fID, "Value"))));

        // Calls 126..128: FindFirst("D = 1.5") -> S_OK, NoMatch = False, fID = 2.
        Ok(Method(rs, "FindFirst", "D = 1.5"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(fID, "Value"))));

        // Calls 129..131: FindFirst("C = '1,5'") -> 3464, NoMatch = False, fID = 1.
        AssertDaoFailure(Method(rs, "FindFirst", "C = '1,5'"), 3464, "DAO.Recordset", "Data type mismatch in criteria expression.", expectedErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(fID, "Value"))));

        // Calls 132..134: FindFirst("T = '2020/03/04'") -> 3464, NoMatch = False, fID = 1.
        AssertDaoFailure(Method(rs, "FindFirst", "T = '2020/03/04'"), 3464, "DAO.Recordset", "Data type mismatch in criteria expression.", expectedErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(fID, "Value"))));

        // Calls 135..137: FindFirst("T = '3/4/2020'") -> 3464, NoMatch = False, fID = 1.
        AssertDaoFailure(Method(rs, "FindFirst", "T = '3/4/2020'"), 3464, "DAO.Recordset", "Data type mismatch in criteria expression.", expectedErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(fID, "Value"))));

        // Calls 138..140: FindFirst("S = 1.5") -> 3464, NoMatch = False, fID = 1.
        AssertDaoFailure(Method(rs, "FindFirst", "S = 1.5"), 3464, "DAO.Recordset", "Data type mismatch in criteria expression.", expectedErrorInfo: false);
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(fID, "Value"))));

        // Calls 141..143: FindFirst("S = '1,5'") -> S_OK, NoMatch = True, fID = 1.
        Ok(Method(rs, "FindFirst", "S = '1,5'"));
        Assert.True(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(fID, "Value"))));

        Ok(Method(rs, "Close"));

        // Calls 153..196: SQL expression queries.
        AssertDaoFailure(Method(db, "OpenRecordset", "SELECT CDbl('1,5') FROM L WHERE ID = 1", DbOpenSnapshot), 3464, "DAO.Database", "Data type mismatch in criteria expression.", expectedErrorInfo: false);

        DispatchObject rx1 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT CDbl('1.5') FROM L WHERE ID = 1", DbOpenSnapshot)));
        Assert.Equal(1.5d, DoubleValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rx1, "Fields"))), 0), "Value"))));
        Ok(Method(rx1, "Close"));

        AssertDaoFailure(Method(db, "OpenRecordset", "SELECT CCur('1,5') FROM L WHERE ID = 1", DbOpenSnapshot), 3464, "DAO.Database", "Data type mismatch in criteria expression.", expectedErrorInfo: false);

        DispatchObject rx2 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT CDate('3/4/2020') FROM L WHERE ID = 1", DbOpenSnapshot)));
        Assert.Equal(43894.0d, OleDateValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rx2, "Fields"))), 0), "Value"))));
        Ok(Method(rx2, "Close"));

        DispatchObject rx3 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT CDate('2020/03/04') FROM L WHERE ID = 1", DbOpenSnapshot)));
        Assert.Equal(43894.0d, OleDateValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rx3, "Fields"))), 0), "Value"))));
        Ok(Method(rx3, "Close"));

        DispatchObject rx4 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT CStr(1.5) FROM L WHERE ID = 1", DbOpenSnapshot)));
        Assert.Equal("1.5", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rx4, "Fields"))), 0), "Value"))));
        Ok(Method(rx4, "Close"));

        // Call 177: SELECT CStr(#2020-03-04 13:30#) uses user-default short date format (host-locale dependent; "2020/03/04 13:30:00" on en-ZA).
        DispatchObject rxDateStr = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT CStr(#2020-03-04 13:30#) FROM L WHERE ID = 1", DbOpenSnapshot)));
        Assert.Contains("13:30:00", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rxDateStr, "Fields"))), 0), "Value"))));
        Ok(Method(rxDateStr, "Close"));

        AssertDaoFailure(Method(db, "OpenRecordset", "SELECT CBool('Wahr') FROM L WHERE ID = 1", DbOpenSnapshot), 3464, "DAO.Database", "Data type mismatch in criteria expression.", expectedErrorInfo: false);

        // Call 185..186: SELECT '1,5' + 0 opens S_OK, Field.Value fails 3464 with IErrorInfo.
        DispatchObject rx5 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT '1,5' + 0 FROM L WHERE ID = 1", DbOpenSnapshot)));
        AssertDaoFailure(Get(Item(Recover<DispatchObject>(Ok(Get(rx5, "Fields"))), 0), "Value"), 3464, "DAO.Field", "Data type mismatch in criteria expression.", expectedErrorInfo: true);
        Ok(Method(rx5, "Close"));

        DispatchObject rx6 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT Format(1.5) FROM L WHERE ID = 1", DbOpenSnapshot)));
        Assert.Equal("1.5", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rx6, "Fields"))), 0), "Value"))));
        Ok(Method(rx6, "Close"));

        DispatchObject rx7 = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT Val('1,5') FROM L WHERE ID = 1", DbOpenSnapshot)));
        Assert.Equal(1.0d, DoubleValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rx7, "Fields"))), 0), "Value"))));
        Ok(Method(rx7, "Close"));
    }

    [Theory]
    [InlineData("expr-literals-date-forms")]
    [InlineData("expr-literals-numeric-suffix-radix")]
    [InlineData("expr-operator-spellings")]
    public void R_def_expr_sql_record_replays_every_openrecordset_and_error_verbatim(string question)
    {
        EvidenceRecord record = LoadRecord("r-def-expr-sql", question);
        int captureYear = record.RetainedUtc.ToLocalTime().Year;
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
                    mismatches.Add($"[{openCall.ProgramPath}] {sql}: expected fail {expectedNum} \"{expectedDesc}\", got S_OK");
                    actual.ReleaseUntaken();
                    continue;
                }
                if (actual.Failure.Kind != FailureKind.Dao
                    || actual.Failure.Number != expectedNum
                    || actual.Failure.Source != expectedSource
                    || actual.Failure.Description != expectedDesc
                    || actual.Failure.PublishesErrorInfo != expectedErrorInfo)
                {
                    mismatches.Add($"[{openCall.ProgramPath}] {sql}: expected DAO {expectedNum} {expectedSource} (ei={expectedErrorInfo}) \"{expectedDesc}\", got {actual.Failure.Kind} {actual.Failure.Number} {actual.Failure.Source} (ei={actual.Failure.PublishesErrorInfo}) \"{actual.Failure.Description}\"");
                }
                continue;
            }

            if (actual.Failure is not null)
            {
                mismatches.Add($"[{openCall.ProgramPath}] {sql}: expected S_OK, got {actual.Failure.Kind} {actual.Failure.Number} \"{actual.Failure.Description}\"");
                continue;
            }

            DispatchObject rs = Recover<DispatchObject>(actual);
            try
            {
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                int fieldIdx = 0;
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
                    if (ce.Member == "Name" && ce.Flags == 2 && ce.Result?.Text is { } expectedName)
                    {
                        DispatchObject field = Item(flds, fieldIdx);
                        string actualName = TextValue(Ok(Get(field, "Name")));
                        if (actualName != expectedName)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {sql} col {fieldIdx}: expected Name \"{expectedName}\", got \"{actualName}\"");
                        }
                    }
                    else if (ce.Member == "Type" && ce.Flags == 2 && short.TryParse(ce.Result?.Integer, CultureInfo.InvariantCulture, out short expectedType))
                    {
                        DispatchObject field = Item(flds, fieldIdx);
                        CallResult typeRes = Get(field, "Type");
                        if (typeRes.Failure is not null)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {sql} col {fieldIdx}: expected Type {expectedType}, got {typeRes.Failure.Kind} {typeRes.Failure.Number} \"{typeRes.Failure.Description}\"");
                        }
                        else
                        {
                            short actualType = Int16Value(typeRes);
                            if (actualType != expectedType)
                            {
                                mismatches.Add($"[{ce.ProgramPath}] {sql} col {fieldIdx}: expected Type {expectedType}, got {actualType}");
                            }
                        }
                    }
                    else if (ce.Member == "Value" && ce.Flags == 2)
                    {
                        DispatchObject field = Item(flds, fieldIdx++);
                        CallResult valRes = Get(field, "Value");
                        bool expValFail = ce.InvokeHresult is { } vhr && !string.Equals(vhr, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase);
                        if (expValFail)
                        {
                            int expNum = ParseScodeNumber(ce.ExcepInfo?.Scode);
                            string expSource = ce.ExcepInfo?.Source?.Text ?? "";
                            string expDesc = ce.ExcepInfo?.Description?.Text ?? "";
                            bool expValEi = ce.ErrorInfo?.Present == true;
                            if (valRes.Failure is null
                                || valRes.Failure.Kind != FailureKind.Dao
                                || valRes.Failure.Number != expNum
                                || valRes.Failure.Source != expSource
                                || valRes.Failure.Description != expDesc
                                || valRes.Failure.PublishesErrorInfo != expValEi)
                            {
                                mismatches.Add($"[{ce.ProgramPath}] {sql} col {fieldIdx - 1}: expected Value fail DAO {expNum} {expSource} (ei={expValEi}) \"{expDesc}\", got {valRes.Failure?.Kind} {valRes.Failure?.Number} {valRes.Failure?.Source} (ei={valRes.Failure?.PublishesErrorInfo}) \"{valRes.Failure?.Description}\"");
                            }
                        }
                        else if (valRes.Failure is not null)
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {sql} col {fieldIdx - 1}: expected Value OK ({ce.Result?.VtName}), got fail {valRes.Failure.Kind} {valRes.Failure.Number} \"{valRes.Failure.Description}\"");
                        }
                        else if (!ValuesMatch(ce.Result, valRes, sql, captureYear))
                        {
                            mismatches.Add($"[{ce.ProgramPath}] {sql} col {fieldIdx - 1}: expected {DescribeExpected(ce.Result)}, got {DescribeActual(valRes)}");
                        }
                        valRes.ReleaseUntaken();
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

    private static bool ValuesMatch(CapturedValue? expected, CallResult actual, string sql, int captureYear)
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
            VarType.R8 or VarType.Date => DateOrDoubleMatches(expected.Bits, v.Double, sql, captureYear),
            VarType.Bstr => Bstrs.Chars(v.Pointer).SequenceEqual(expected.Text),
            VarType.Decimal => expected.Decimal is { } d && DecimalMatches(v, d),
            _ when expected.Vt == (int)(VarType.Array | VarType.UI1) => ByteArrayMatches(v.Pointer, expected.Array),
            _ => false,
        };
    }

    private static bool DateOrDoubleMatches(string? expectedBitsHex, double actual, string sql, int captureYear)
    {
        if (expectedBitsHex is null)
        {
            return false;
        }
        long expectedBits = BitConverter.ToInt64(Convert.FromHexString(expectedBitsHex));
        if (BitConverter.DoubleToInt64Bits(actual) == expectedBits)
        {
            return true;
        }
        // Yearless date literals (#Mar 5#, #3/5#) resolve against the host OS calendar year via oleaut32!VariantChangeTypeEx,
        // matching live ACE 16. When replaying a historical capture in a later year, verify the exact bit-level date shifted
        // from captureYear to the current local calendar year.
        int currentYear = DateTime.Now.Year;
        if (currentYear != captureYear
            && (sql.Contains("#Mar 5#", StringComparison.Ordinal) || sql.Contains("#3/5#", StringComparison.Ordinal)))
        {
            DateTime capturedDate = DateTime.FromOADate(BitConverter.Int64BitsToDouble(expectedBits));
            if (capturedDate.Year == captureYear)
            {
                double shifted = new DateTime(currentYear, capturedDate.Month, capturedDate.Day, capturedDate.Hour, capturedDate.Minute, capturedDate.Second, capturedDate.Millisecond).ToOADate();
                return BitConverter.DoubleToInt64Bits(actual) == BitConverter.DoubleToInt64Bits(shifted);
            }
        }
        return false;
    }

    private static bool DecimalMatches(in NativeVariant v, DecimalParts expected)
    {
        var raw = *(RawDecimal*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref System.Runtime.CompilerServices.Unsafe.AsRef(in v));
        ulong lo64 = ((ulong)raw.Mid32 << 32) | raw.Lo32;
        return raw.Scale == expected.Scale
            && raw.Sign == expected.Sign
            && raw.Hi32 == expected.Hi32
            && lo64 == expected.Lo64;
    }

    private static bool ByteArrayMatches(nint psa, ArrayValue? expected)
    {
        if (expected?.Bytes is null || psa == 0 || !SafeArrays.TryGetShape(psa, out (int Lower, int Count)[] shape, out _, out _) || shape.Length != 1)
        {
            return false;
        }
        byte[] expBytes = Convert.FromHexString(expected.Bytes);
        if (shape[0].Count != expBytes.Length)
        {
            return false;
        }
        ReadOnlySpan<byte> actual = new((byte*)SafeArrays.ElementPointer(psa, shape[0].Lower), expBytes.Length);
        return actual.SequenceEqual(expBytes);
    }

    private static string DescribeExpected(CapturedValue? expected) =>
        expected is null ? "<null>" : $"{expected.VtName}:{expected.Integer ?? expected.Display ?? expected.Text ?? expected.Decimal?.ToString() ?? expected.Array?.Bytes}";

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
            VarType.Bstr => $"VT_BSTR:\"{Bstrs.Chars(v.Pointer)}\"",
            VarType.Decimal => "VT_DECIMAL",
            _ => $"VT_{v.Vt}",
        };
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RawDecimal
    {
        public ushort Reserved;
        public byte Scale;
        public byte Sign;
        public uint Hi32;
        public uint Lo32;
        public uint Mid32;
    }

    private static double OleDateValue(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal(VarType.Date, (VarType)v.Vt);
            return v.Double;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    [Fact]
    public void Initially_empty_dynaset_find_negative_boundaries_are_enforced()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE E (ID LONG CONSTRAINT PK_E PRIMARY KEY, D DOUBLE)", 128));

        // Still-empty dynaset: FindFirst sets NoMatch = True without error.
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "E", DbOpenDynaset)));
        Ok(Method(rs, "FindFirst", "D = 1.5"));
        Assert.True(BoolValue(Ok(Get(rs, "NoMatch"))));

        // After AddNew/Update on an initially-empty dynaset (without moving):
        // FindLast/FindNext/FindPrevious have no retained record and stay cleanly refused (NotModelled).
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(flds, "ID"), "Value", 1));
        Ok(Put(Item(flds, "D"), "Value", 1.5d));
        Ok(Method(rs, "Update"));

        CallResult findLast = Method(rs, "FindLast", "D = 1.5");
        Assert.NotNull(findLast.Failure);
        Assert.Equal(FailureKind.NotModelled, findLast.Failure!.Kind);

        CallResult findNext = Method(rs, "FindNext", "D = 1.5");
        Assert.NotNull(findNext.Failure);
        Assert.Equal(FailureKind.NotModelled, findNext.Failure!.Kind);

        CallResult findPrev = Method(rs, "FindPrevious", "D = 1.5");
        Assert.NotNull(findPrev.Failure);
        Assert.Equal(FailureKind.NotModelled, findPrev.Failure!.Kind);

        // FindFirst works and positions on the inserted row (evidence/r-expr-locale/invoke-1033 call 126).
        Ok(Method(rs, "FindFirst", "D = 1.5"));
        Assert.False(BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(1, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));

        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void Gate4_hash_suffix_before_later_date_literal_does_not_corrupt_excerpt_in_select_or_update()
    {
        // Gate 4 Major #1: '&HFF#' followed by a later date literal with no intervening ',' or ';'
        // must stop at AS / FROM / comma rather than jumping across clauses to the later '#'.
        string path = CopyFixture(DefExprSqlMainFixture, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);

        CallResult sel = Method(db, "OpenRecordset", "SELECT &HFF# AS v FROM One WHERE ID = #2024-03-05#", DbOpenSnapshot);
        AssertDaoFailure(sel, 3075, "DAO.Database", "Syntax error (missing operator) in query expression '&HFF#'.", expectedErrorInfo: false);

        CallResult upd = Method(db, "Execute", "UPDATE One SET ID = &HFF#, ID = #2024-03-05#", 128);
        AssertDaoFailure(upd, 3075, "DAO.Database", "Syntax error (missing operator) in query expression '&HFF#'.", expectedErrorInfo: false);
    }
}
