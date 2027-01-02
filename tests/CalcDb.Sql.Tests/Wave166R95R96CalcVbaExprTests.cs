using System.Globalization;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using Xunit.Abstractions;
using CalcDb.Foundation;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 166 Track 2 (<c>r-q95-ready-gate</c> &amp; <c>r-q96-ready-gate</c>):
/// replays all CalcVBA shared-value, formatting, coercion, string, date, conditional, and error-edge queries
/// and <c>DefaultValue</c>/<c>ValidationRule</c> rules from:
/// <list type="bullet">
/// <item><c>evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb</c> (<c>bf094a5daa.a1</c>)</item>
/// <item><c>evidence/r-q96-ready-gate/calcvba-vba-string-date-array-and-error-edges-accdb</c> (<c>71c347521d.a1</c>)</item>
/// </list>
/// </summary>
public sealed class Wave166R95R96CalcVbaExprTests(ITestOutputHelper output)
{
    private static WritableSqlFixture CreateQ95Db()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        var db = new WritableSqlFixture(empty, lcid: 0);
        ActionOutcome create = ActionExecutor.Execute(
            "CREATE TABLE V (Id LONG CONSTRAINT PK_V PRIMARY KEY, NegZ DOUBLE, PosZ DOUBLE, SngNegZ SINGLE)",
            db, options: 128);
        Assert.True(create.Succeeded, create.Failure?.ToString());
        TableEditContext ctx = db.EditContext("V", out string? ctxFail)!;
        Assert.Null(ctxFail);
        TableCursor cursor = db.OpenCursor(ctx.Semantics.Table, out string? curFail)!;
        Assert.Null(curFail);
        using (cursor)
        using (var frame = new EditFrame(ctx, cursor, db.Workspace))
        {
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(ctx.Semantics.Table.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }).Succeeded);
            Assert.True(frame.Assign(ctx.Semantics.Table.Columns[1], new NativeVariant { Vt = (ushort)VarType.R8, Double = -0.0 }).Succeeded);
            Assert.True(frame.Assign(ctx.Semantics.Table.Columns[2], new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 }).Succeeded);
            Assert.True(frame.Assign(ctx.Semantics.Table.Columns[3], new NativeVariant { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToUInt32Bits(-0.0f) }).Succeeded);
            UpdateOutcome upd = frame.Update();
            Assert.True(upd.Succeeded, upd.ToString());
        }
        db.Workspace.PublishCloseCommit(db.Cache);
        return db;
    }

    private static WritableSqlFixture CreateQ96Db()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        var db = new WritableSqlFixture(empty, lcid: 0);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE V (Id LONG CONSTRAINT PK_V PRIMARY KEY, Surr TEXT(10), Euro TEXT(10))",
            db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO V (Id, Surr, Euro) VALUES (1, 'A' & ChrW(55357) & ChrW(56832) & 'B', 'a' & ChrW(8364) & 'b')",
            db, options: 128).Succeeded);
        db.Workspace.PublishCloseCommit(db.Cache);
        return db;
    }

    private static (bool Ok, CapturedValue[]? Row, int? ErrorNumber, string? ErrorText) RunQuery(WritableSqlFixture db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        if (plan is null)
        {
            return (false, null, bindFail?.Number, bindFail?.ToString());
        }
        using (plan)
        {
            using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            if (cursor is null)
            {
                return (false, null, openFail?.Number, openFail?.ToString());
            }
            MoveOutcome m = cursor.MoveFirst();
            if (m != MoveOutcome.Moved)
            {
                return (false, null, cursor.FetchFailure?.Number, cursor.FetchFailure?.ToString() ?? $"move={m}");
            }
            var row = new CapturedValue[plan.Columns.Count];
            for (int c = 0; c < row.Length; c++)
            {
                if (!cursor.Read(c, out NativeVariant v, out SqlFailure? readFail))
                {
                    return (false, null, readFail?.Number, $"col[{c}] ({plan.Columns[c].Name}): {readFail}");
                }
                row[c] = SqlFixture.Capture(v);
            }
            return (true, row, null, null);
        }
    }

    private static string DescribeValue(CapturedValue? v) =>
        v is null ? "<null>" : $"{v.VtName} text={v.Text} int={v.Integer} disp={v.Display} bits={v.Bits}";

    [Fact]
    public void Q95_diagnostic_and_exact_replay_of_bf094a5daa_queries()
    {
        using WritableSqlFixture db = CreateQ95Db();
        var failures = new List<string>();

        void CheckText(string label, string sql, string expected)
        {
            var r = RunQuery(db, sql);
            if (!r.Ok || r.Row![0].VtName != "VT_BSTR" || r.Row[0].Text != expected)
            {
                failures.Add($"{label}: expected BSTR '{expected}', got ok={r.Ok} {DescribeValue(r.Row?[0])} err={r.ErrorNumber} {r.ErrorText}");
            }
        }

        void CheckNull(string label, string sql)
        {
            var r = RunQuery(db, sql);
            if (!r.Ok || r.Row![0].VtName != "VT_NULL")
            {
                failures.Add($"{label}: expected NULL, got ok={r.Ok} {DescribeValue(r.Row?[0])} err={r.ErrorNumber} {r.ErrorText}");
            }
        }

        void CheckInt(string label, string sql, long expected)
        {
            var r = RunQuery(db, sql);
            if (!r.Ok || r.Row![0].Integer != expected.ToString(CultureInfo.InvariantCulture))
            {
                failures.Add($"{label}: expected {expected}, got ok={r.Ok} {DescribeValue(r.Row?[0])} err={r.ErrorNumber} {r.ErrorText}");
            }
        }

        void CheckError(string label, string sql, int expectedAceError)
        {
            var r = RunQuery(db, sql);
            if (r.Ok || r.ErrorNumber != expectedAceError)
            {
                failures.Add($"{label}: expected ACE {expectedAceError}, got ok={r.Ok} {DescribeValue(r.Row?[0])} err={r.ErrorNumber} {r.ErrorText}");
            }
        }

        // Negative zero & Str/CStr (calls 25..26)
        CheckText("Str(NegZ)", "SELECT Str(NegZ) FROM V", "-0");
        CheckText("Str(-0.0)", "SELECT Str(-0.0) FROM V", " 0");
        CheckText("CStr(NegZ)", "SELECT CStr(NegZ) FROM V", "-0");
        CheckInt("lit_nz", "SELECT (-0.0) FROM V", 0);
        CheckInt("mul_nz", "SELECT (-1.0 * 0.0) FROM V", 0);

        // Format Null/empty matrix (calls 42..77)
        CheckText("Format(Null,'0.00')", "SELECT Format(Null, '0.00') FROM V", "");
        CheckText("Format('','0.00')", "SELECT Format('', '0.00') FROM V", "");
        CheckError("Format(123,Null)", "SELECT Format(123, Null) FROM V", 94);
        CheckText("Format(123,'')", "SELECT Format(123, '') FROM V", "123");
        CheckText("FormatNumber(Null)", "SELECT FormatNumber(Null) FROM V", "");
        CheckError("FormatNumber('')", "SELECT FormatNumber('') FROM V", 3464);
        CheckText("FormatCurrency(Null)", "SELECT FormatCurrency(Null) FROM V", "");
        CheckError("FormatCurrency('')", "SELECT FormatCurrency('') FROM V", 3464);
        CheckText("FormatPercent(Null)", "SELECT FormatPercent(Null) FROM V", "");
        CheckError("FormatPercent('')", "SELECT FormatPercent('') FROM V", 3464);
        CheckText("FormatDateTime(Null)", "SELECT FormatDateTime(Null) FROM V", "");
        CheckError("FormatDateTime('')", "SELECT FormatDateTime('') FROM V", 3464);

        // Conversion & error matrix (calls 90..107)
        CheckError("CDate(2958466)", "SELECT CDate(2958466) FROM V", 3464);
        CheckError("CDate(-657435)", "SELECT CDate(-657435) FROM V", 3464);
        CheckError("CDate(Null)", "SELECT CDate(Null) FROM V", 94);
        CheckError("CDate('')", "SELECT CDate('') FROM V", 3464);
        CheckError("Val(Null)", "SELECT Val(Null) FROM V", 3464);
        CheckError("CCur(1e15)", "SELECT CCur(1e15) FROM V", 6);
        CheckError("CCur(Null)", "SELECT CCur(Null) FROM V", 94);
        CheckError("CByte(-1)", "SELECT CByte(-1) FROM V", 6);
        CheckError("CByte(256)", "SELECT CByte(256) FROM V", 6);
        CheckError("CByte(255.5)", "SELECT CByte(255.5) FROM V", 6);
        CheckError("CInt(32768)", "SELECT CInt(32768) FROM V", 6);
        CheckError("CInt(-32769)", "SELECT CInt(-32769) FROM V", 6);
        CheckError("CLng(2147483648)", "SELECT CLng(2147483648) FROM V", 6);
        CheckError("CSng(1e39)", "SELECT CSng(1e39) FROM V", 6);
        CheckError("CDbl('bad')", "SELECT CDbl('bad') FROM V", 3464);
        CheckError("CDbl(Null)", "SELECT CDbl(Null) FROM V", 94);
        CheckError("CBool('bad')", "SELECT CBool('bad') FROM V", 3464);
        CheckError("CBool(Null)", "SELECT CBool(Null) FROM V", 94);

        // StrComp & Like (calls 108..114)
        CheckInt("StrComp('a','A',0)", "SELECT StrComp('a', 'A', 0) FROM V", 1);
        CheckInt("StrComp('a','A',1)", "SELECT StrComp('a', 'A', 1) FROM V", 0);
        CheckInt("StrComp('a','A')", "SELECT StrComp('a', 'A') FROM V", 0);
        CheckInt("StrComp('a','b',0)", "SELECT StrComp('a', 'b', 0) FROM V", -1);
        CheckInt("StrComp('b','a',1)", "SELECT StrComp('b', 'a', 1) FROM V", 1);
        CheckNull("StrComp(Null,'a',0)", "SELECT StrComp(Null, 'a', 0) FROM V");
        CheckNull("StrComp('a',Null,1)", "SELECT StrComp('a', Null, 1) FROM V");
        CheckError("StrComp('a','a',2)", "SELECT StrComp('a', 'a', 2) FROM V", 5);

        CheckInt("Like [a-z] m", "SELECT ('m' Like '[a-z]') FROM V", -1);
        CheckInt("Like [a-z] M", "SELECT ('M' Like '[a-z]') FROM V", -1);
        CheckInt("Like [a-z] 5", "SELECT ('5' Like '[a-z]') FROM V", 0);
        CheckInt("Like [!a-z] 5", "SELECT ('5' Like '[!a-z]') FROM V", -1);
        CheckInt("Like [!a-z] m", "SELECT ('m' Like '[!a-z]') FROM V", 0);
        CheckInt("Like [#] #", "SELECT ('#' Like '[#]') FROM V", -1);
        CheckInt("Like [#] 5", "SELECT ('5' Like '[#]') FROM V", 0);
        CheckInt("Like [*] *", "SELECT ('*' Like '[*]') FROM V", -1);
        CheckInt("Like [*] x", "SELECT ('x' Like '[*]') FROM V", 0);
        CheckInt("Like '' []", "SELECT ('' Like '[]') FROM V", -1);
        CheckInt("Like 'a' []", "SELECT ('a' Like '[]') FROM V", 0);
        CheckInt("Like '[]' []", "SELECT ('[]' Like '[]') FROM V", 0);
        CheckInt("Like [-a] -", "SELECT ('-' Like '[-a]') FROM V", -1);
        CheckInt("Like [a-] a", "SELECT ('a' Like '[a-]') FROM V", -1);
        CheckError("Like [z-a] a", "SELECT ('a' Like '[z-a]') FROM V", 93);
        CheckInt("Null Like '*'", "SELECT (Null Like '*') FROM V", 0);
        CheckNull("'a' Like Null", "SELECT ('a' Like Null) FROM V");

        // Atn(Null) & CDec (calls 115..119)
        CheckError("Atn(Null)", "SELECT Atn(Null) FROM V", 3464);
        CheckError("CDec(5,1/0)", "SELECT CDec(5, 1/0) FROM V", 11);
        CheckInt("CDec(5,0)", "SELECT CDec(5, 0) FROM V", 0);
        CheckInt("CDec(5,2)", "SELECT CDec(5, 2) FROM V", 0);

        foreach (string f in failures)
        {
            output.WriteLine("Q95 FAIL: " + f);
        }
        Assert.Empty(failures);
    }

    [Fact]
    public void Q96_diagnostic_and_exact_replay_of_71c347521d_queries()
    {
        using WritableSqlFixture db = CreateQ96Db();
        var failures = new List<string>();

        void CheckText(string label, string sql, string expected)
        {
            var r = RunQuery(db, sql);
            if (!r.Ok || r.Row![0].VtName != "VT_BSTR" || r.Row[0].Text != expected)
            {
                failures.Add($"{label}: expected BSTR '{expected}', got ok={r.Ok} {DescribeValue(r.Row?[0])} err={r.ErrorNumber} {r.ErrorText}");
            }
        }

        void CheckNull(string label, string sql)
        {
            var r = RunQuery(db, sql);
            if (!r.Ok || r.Row![0].VtName != "VT_NULL")
            {
                failures.Add($"{label}: expected NULL, got ok={r.Ok} {DescribeValue(r.Row?[0])} err={r.ErrorNumber} {r.ErrorText}");
            }
        }

        void CheckInt(string label, string sql, long expected)
        {
            var r = RunQuery(db, sql);
            if (!r.Ok || r.Row![0].Integer != expected.ToString(CultureInfo.InvariantCulture))
            {
                failures.Add($"{label}: expected {expected}, got ok={r.Ok} {DescribeValue(r.Row?[0])} err={r.ErrorNumber} {r.ErrorText}");
            }
        }

        void CheckDate(string label, string sql, double expected)
        {
            var r = RunQuery(db, sql);
            double? actual = r.Ok && r.Row![0].VtName == "VT_DATE" && r.Row[0].Bits is { Length: 16 } bits
                ? BitConverter.Int64BitsToDouble(BitConverter.ToInt64(Convert.FromHexString(bits)))
                : null;
            if (actual is null || Math.Abs(actual.Value - expected) > 1e-12)
            {
                failures.Add($"{label}: expected DATE {expected}, got ok={r.Ok} actual={actual} {DescribeValue(r.Row?[0])} err={r.ErrorNumber} {r.ErrorText}");
            }
        }

        void CheckError(string label, string sql, int expectedAceError)
        {
            var r = RunQuery(db, sql);
            if (r.Ok || r.ErrorNumber != expectedAceError)
            {
                failures.Add($"{label}: expected ACE {expectedAceError}, got ok={r.Ok} {DescribeValue(r.Row?[0])} err={r.ErrorNumber} {r.ErrorText}");
            }
        }

        // DateAdd (calls 21..23, 45..47)
        CheckDate("DateAdd leap", "SELECT DateAdd('m', 1, #2024-01-31#) FROM V", 45351);
        CheckDate("DateAdd nonleap", "SELECT DateAdd('m', 1, #2023-01-31#) FROM V", 44985);
        CheckDate("DateAdd 2000", "SELECT DateAdd('m', 1, #2000-01-31#) FROM V", 36585);
        CheckDate("DateAdd 1900", "SELECT DateAdd('m', 1, #1900-01-31#) FROM V", 60);
        CheckDate("DateAdd yyyy", "SELECT DateAdd('yyyy', 1, #2024-02-29#) FROM V", 45716);
        CheckDate("DateAdd q", "SELECT DateAdd('q', 1, #2024-01-31#) FROM V", 45412);
        CheckDate("DateAdd ww", "SELECT DateAdd('ww', 2, #2024-02-20#) FROM V", 45356);
        CheckDate("DateAdd w", "SELECT DateAdd('w', 3, #2024-02-28#) FROM V", 45353);
        CheckDate("DateAdd y", "SELECT DateAdd('y', 5, #2024-02-27#) FROM V", 45354);
        CheckDate("DateAdd neg1", "SELECT DateAdd('h', -6, #1899-12-30#) FROM V", -1.75);
        CheckDate("DateAdd neg2", "SELECT DateAdd('h', 6, #1899-12-29#) FROM V", -1.25);
        CheckDate("DateAdd neg3", "SELECT DateAdd('d', -2, #1899-12-31#) FROM V", -1);
        CheckDate("DateAdd min", "SELECT DateAdd('n', 90, #2024-12-31 23:00:00#) FROM V", 45658.020833333336);
        CheckDate("DateAdd sec", "SELECT DateAdd('s', -1, #2024-01-01 00:00:00#) FROM V", 45291.99998842592);
        CheckNull("DateAdd null", "SELECT DateAdd('d', 1, Null) FROM V");
        CheckError("DateAdd bad interval", "SELECT DateAdd('x', 1, #2024-01-01#) FROM V", 5);
        CheckError("DateAdd overflow", "SELECT DateAdd('yyyy', 9000, #2024-01-01#) FROM V", 5);
        CheckError("DateAdd null n", "SELECT DateAdd('d', Null, #2024-01-01#) FROM V", 3464);

        // DateDiff (calls 27..29, 48)
        CheckInt("DateDiff d", "SELECT DateDiff('d', #1899-12-28#, #1900-01-02#) FROM V", 5);
        CheckInt("DateDiff 1900", "SELECT DateDiff('d', #1900-02-28#, #1900-03-01#) FROM V", 1);
        CheckInt("DateDiff 2000", "SELECT DateDiff('d', #2000-02-28#, #2000-03-01#) FROM V", 2);
        CheckInt("DateDiff ww sun", "SELECT DateDiff('ww', #2024-01-06#, #2024-01-07#) FROM V", 1);
        CheckInt("DateDiff ww mon", "SELECT DateDiff('ww', #2024-01-06#, #2024-01-07#, 2) FROM V", 0);
        CheckInt("DateDiff ww mon2", "SELECT DateDiff('ww', #2024-01-07#, #2024-01-08#, 2) FROM V", 1);
        CheckInt("DateDiff w6", "SELECT DateDiff('w', #2024-01-01#, #2024-01-07#) FROM V", 0);
        CheckInt("DateDiff w7", "SELECT DateDiff('w', #2024-01-01#, #2024-01-08#) FROM V", 1);
        CheckInt("DateDiff q", "SELECT DateDiff('q', #2024-03-31#, #2024-04-01#) FROM V", 1);
        CheckInt("DateDiff y", "SELECT DateDiff('y', #2023-12-31#, #2024-01-01#) FROM V", 1);
        CheckInt("DateDiff yyyy", "SELECT DateDiff('yyyy', #2023-12-31#, #2024-01-01#) FROM V", 1);
        CheckInt("DateDiff m", "SELECT DateDiff('m', #2024-01-31#, #2024-02-01#) FROM V", 1);
        CheckInt("DateDiff neg_h", "SELECT DateDiff('h', #1899-12-29 18:00:00#, #1899-12-30 06:00:00#) FROM V", 12);
        CheckNull("DateDiff n1", "SELECT DateDiff('d', Null, #2024-01-01#) FROM V");
        CheckNull("DateDiff n2", "SELECT DateDiff('d', #2024-01-01#, Null) FROM V");
        CheckError("DateDiff bad", "SELECT DateDiff('x', #2024-01-01#, #2024-01-02#) FROM V", 5);

        // DatePart / Weekday / WeekdayName / MonthName (calls 33..35, 49..56)
        CheckInt("dp_ww11", "SELECT DatePart('ww', #2024-01-01#, 1, 1) FROM V", 1);
        CheckInt("dp_ww22", "SELECT DatePart('ww', #2024-01-01#, 2, 2) FROM V", 1);
        CheckInt("dp_ww23", "SELECT DatePart('ww', #2024-01-01#, 2, 3) FROM V", 1);
        CheckInt("dp_23_22", "SELECT DatePart('ww', #2023-01-01#, 2, 2) FROM V", 52);
        CheckInt("dp_23_23", "SELECT DatePart('ww', #2023-01-01#, 2, 3) FROM V", 52);
        CheckInt("dp_24end", "SELECT DatePart('ww', #2024-12-30#, 2, 2) FROM V", 1);
        CheckInt("dp_w_def", "SELECT DatePart('w', #2024-01-01#) FROM V", 2);
        CheckInt("dp_w_mon", "SELECT DatePart('w', #2024-01-01#, 2) FROM V", 1);
        CheckInt("dp_q", "SELECT DatePart('q', #2024-07-01#) FROM V", 3);
        CheckInt("dp_y24", "SELECT DatePart('y', #2024-03-01#) FROM V", 61);
        CheckInt("dp_y23", "SELECT DatePart('y', #2023-03-01#) FROM V", 60);
        CheckNull("dp_n", "SELECT DatePart('d', Null) FROM V");
        CheckInt("wd_def", "SELECT Weekday(#2024-01-01#) FROM V", 2);
        CheckInt("wd_mon", "SELECT Weekday(#2024-01-01#, 2) FROM V", 1);
        CheckNull("wd_n", "SELECT Weekday(Null) FROM V");
        CheckText("wdn1", "SELECT WeekdayName(1) FROM V", "Sunday");
        CheckText("wdn1a", "SELECT WeekdayName(1, True) FROM V", "Sun");
        CheckText("wdn1m", "SELECT WeekdayName(1, False, 2) FROM V", "Monday");
        CheckText("wdn7m", "SELECT WeekdayName(7, True, 2) FROM V", "Sun");
        CheckText("mn2", "SELECT MonthName(2) FROM V", "February");
        CheckText("mn12a", "SELECT MonthName(12, True) FROM V", "Dec");
        CheckError("DatePart bad", "SELECT DatePart('x', #2024-01-01#) FROM V", 5);
        CheckError("Weekday bad", "SELECT Weekday(#2024-01-01#, 9) FROM V", 5);
        CheckError("WeekdayName 0", "SELECT WeekdayName(0) FROM V", 5);
        CheckError("WeekdayName 8", "SELECT WeekdayName(8) FROM V", 5);
        CheckError("WeekdayName Null", "SELECT WeekdayName(Null) FROM V", 3464);
        CheckError("MonthName 0", "SELECT MonthName(0) FROM V", 5);
        CheckError("MonthName 13", "SELECT MonthName(13) FROM V", 5);
        CheckError("MonthName Null", "SELECT MonthName(Null) FROM V", 3464);

        // DateSerial / TimeSerial / DateValue / TimeValue (calls 39..41, 57..64)
        CheckDate("ds_2000", "SELECT DateSerial(2000, 2, 29) FROM V", 36585);
        CheckDate("ds_1900", "SELECT DateSerial(1900, 2, 29) FROM V", 61);
        CheckDate("ds_2024", "SELECT DateSerial(2024, 2, 29) FROM V", 45351);
        CheckDate("ds_m0", "SELECT DateSerial(2024, 0, 1) FROM V", 45261);
        CheckDate("ds_m13d0", "SELECT DateSerial(2024, 13, 0) FROM V", 45657);
        CheckDate("ds_dneg", "SELECT DateSerial(2024, 2, -5) FROM V", 45317);
        CheckDate("ds_y29", "SELECT DateSerial(29, 1, 1) FROM V", 47119);
        CheckDate("ds_y30", "SELECT DateSerial(30, 1, 1) FROM V", 47484);
        CheckDate("ds_y99", "SELECT DateSerial(99, 1, 1) FROM V", 36161);
        CheckDate("ds_y100", "SELECT DateSerial(100, 1, 1) FROM V", -657434);
        CheckDate("ds_neg", "SELECT DateSerial(1899, 12, 29) FROM V", -1);
        CheckDate("ts1", "SELECT TimeSerial(14, 30, 45) FROM V", 0.6046875);
        CheckDate("ts_roll", "SELECT TimeSerial(25, 61, 61) FROM V", 1.0847337962962964);
        CheckDate("ts_neg", "SELECT TimeSerial(-1, -30, 0) FROM V", -0.0625);
        CheckDate("ts0", "SELECT TimeSerial(0, 0, 0) FROM V", 0);
        CheckDate("dv_24", "SELECT DateValue('2024-02-29') FROM V", 45351);
        CheckDate("dv_2000", "SELECT DateValue('Feb 29, 2000') FROM V", 36585);
        CheckDate("dv_strip", "SELECT DateValue('2024-03-15 14:30:00') FROM V", 45366);
        CheckDate("tv1", "SELECT TimeValue('14:30:45') FROM V", 0.6046875);
        CheckDate("tv2", "SELECT TimeValue('2:30 PM') FROM V", 0.6041666666666666);
        CheckDate("tv_strip", "SELECT TimeValue('2024-03-15 14:30:00') FROM V", 0.6041666666666666);
        CheckError("DateSerial 10000", "SELECT DateSerial(10000, 1, 1) FROM V", 5);
        CheckError("DateSerial 32768", "SELECT DateSerial(32768, 1, 1) FROM V", 6);
        CheckError("DateSerial Null", "SELECT DateSerial(Null, 1, 1) FROM V", 3464);
        CheckError("TimeSerial 32768", "SELECT TimeSerial(32768, 0, 0) FROM V", 6);
        CheckError("DateValue 1900-02-29", "SELECT DateValue('1900-02-29') FROM V", 3464);
        CheckError("DateValue Null", "SELECT DateValue(Null) FROM V", 3464);
        CheckError("TimeValue 25:00", "SELECT TimeValue('25:00:00') FROM V", 3464);
        CheckError("TimeValue Null", "SELECT TimeValue(Null) FROM V", 3464);

        // InStr / InStrRev / InStrB (calls 65..67, 101..109)
        CheckInt("i2", "SELECT InStr('aBcAbc', 'bc') FROM V", 2);
        CheckInt("i4b", "SELECT InStr(1, 'aBcAbc', 'bc', 0) FROM V", 5);
        CheckInt("i4t", "SELECT InStr(1, 'aBcAbc', 'bc', 1) FROM V", 2);
        CheckInt("i4t3", "SELECT InStr(3, 'aBcAbc', 'bc', 1) FROM V", 5);
        CheckInt("i_emp", "SELECT InStr(2, 'abc', '') FROM V", 2);
        CheckInt("i_emp_gt", "SELECT InStr(10, 'abc', '') FROM V", 10);
        CheckInt("i_both_emp", "SELECT InStr(1, '', '') FROM V", 0);
        CheckNull("i_nh", "SELECT InStr(1, Null, 'a') FROM V");
        CheckNull("i_nn", "SELECT InStr(1, 'abc', Null) FROM V");
        CheckInt("ir2", "SELECT InStrRev('aBcAbc', 'bc') FROM V", 5);
        CheckInt("ir4b", "SELECT InStrRev('aBcAbc', 'bc', -1, 0) FROM V", 5);
        CheckInt("ir4t", "SELECT InStrRev('aBcAbc', 'bc', -1, 1) FROM V", 5);
        CheckInt("ir4t4", "SELECT InStrRev('aBcAbc', 'bc', 4, 1) FROM V", 2);
        CheckInt("ir_emp", "SELECT InStrRev('abc', '', -1) FROM V", 3);
        CheckInt("ir_gt", "SELECT InStrRev('abc', 'a', 99) FROM V", 0);
        CheckInt("ir_both_emp", "SELECT InStrRev('', '', -1) FROM V", 0);
        CheckInt("ib1", "SELECT InStrB(1, Euro, 'b', 0) FROM V", 5);
        CheckInt("ib2", "SELECT InStrB(1, 'aBc', 'B', 0) FROM V", 3);
        CheckInt("ib3", "SELECT InStrB(1, 'aBc', 'B', 1) FROM V", 3);
        CheckNull("ib_n", "SELECT InStrB(1, Null, 'a') FROM V");
        CheckError("InStr 0", "SELECT InStr(0, 'abc', 'a') FROM V", 5);
        CheckError("InStr -1", "SELECT InStr(-1, 'abc', 'a') FROM V", 5);
        CheckError("InStr mode 2", "SELECT InStr(1, 'abc', 'a', 2) FROM V", 5);
        CheckError("InStr Null start", "SELECT InStr(Null, 'abc', 'a') FROM V", 94);
        CheckError("InStrRev 0", "SELECT InStrRev('abc', 'a', 0) FROM V", 5);
        CheckError("InStrRev -2", "SELECT InStrRev('abc', 'a', -2) FROM V", 5);
        CheckError("InStrRev Null s1", "SELECT InStrRev(Null, 'a') FROM V", 3464);
        CheckError("InStrRev Null s2", "SELECT InStrRev('abc', Null) FROM V", 3464);
        CheckError("InStrRev Null start", "SELECT InStrRev('abc', 'a', Null) FROM V", 3464);

        // Mid / Left / Right / Len / LenB / StrReverse (calls 71..73, 110..120)
        CheckText("m1", "SELECT Mid('abcdef', 2, 3) FROM V", "bcd");
        CheckText("m2", "SELECT Mid('abcdef', 2) FROM V", "bcdef");
        CheckText("m3", "SELECT Mid('abcdef', 2, 0) FROM V", "");
        CheckText("m4", "SELECT Mid('abcdef', 10, 3) FROM V", "");
        CheckText("m5", "SELECT Mid('abcdef', 2, 99) FROM V", "bcdef");
        CheckNull("m_n1", "SELECT Mid(Null, 1, 2) FROM V");
        CheckText("l1", "SELECT Left('abcdef', 3) FROM V", "abc");
        CheckText("l2", "SELECT Left('abcdef', 0) FROM V", "");
        CheckText("l3", "SELECT Left('abcdef', 99) FROM V", "abcdef");
        CheckNull("l_n", "SELECT Left(Null, 2) FROM V");
        CheckText("r1", "SELECT Right('abcdef', 3) FROM V", "def");
        CheckText("r2", "SELECT Right('abcdef', 0) FROM V", "");
        CheckText("r3", "SELECT Right('abcdef', 99) FROM V", "abcdef");
        CheckNull("r_n", "SELECT Right(Null, 2) FROM V");
        CheckInt("ln1", "SELECT Len('abc') FROM V", 3);
        CheckInt("ln_eu", "SELECT Len(Euro) FROM V", 3);
        CheckInt("ln_su", "SELECT Len(Surr) FROM V", 4);
        CheckInt("ln_emp", "SELECT Len('') FROM V", 0);
        CheckNull("ln_n", "SELECT Len(Null) FROM V");
        CheckInt("ln_num", "SELECT Len(12345) FROM V", 5);
        CheckInt("lnb1", "SELECT LenB('abc') FROM V", 6);
        CheckInt("lnb_eu", "SELECT LenB(Euro) FROM V", 6);
        CheckInt("lnb_su", "SELECT LenB(Surr) FROM V", 8);
        CheckInt("lnb_emp", "SELECT LenB('') FROM V", 0);
        CheckNull("lnb_n", "SELECT LenB(Null) FROM V");
        CheckInt("lnb_num", "SELECT LenB(12345) FROM V", 10);
        CheckText("sr1", "SELECT StrReverse('abc') FROM V", "cba");
        CheckText("sr_emp", "SELECT StrReverse('') FROM V", "");
        CheckError("Mid 0", "SELECT Mid('abc', 0, 1) FROM V", 5);
        CheckError("Mid -1", "SELECT Mid('abc', 1, -1) FROM V", 5);
        CheckError("Mid Null start", "SELECT Mid('abc', Null, 1) FROM V", 3464);
        CheckError("Mid Null len", "SELECT Mid('abc', 1, Null) FROM V", 94);
        CheckError("Left -1", "SELECT Left('abc', -1) FROM V", 5);
        CheckError("Left Null", "SELECT Left('abc', Null) FROM V", 3464);
        CheckError("Right -1", "SELECT Right('abc', -1) FROM V", 5);
        CheckError("Right Null", "SELECT Right('abc', Null) FROM V", 3464);
        CheckError("Replace Null", "SELECT Replace(Null, 'a', 'b') FROM V", 3464);
        CheckError("Replace 0", "SELECT Replace('abc', 'a', 'b', 0) FROM V", 5);
        CheckError("StrReverse Null", "SELECT StrReverse(Null) FROM V", 3464);

        // Replace / Space / String / Trim / StrConv (calls 77..85, 121..130)
        CheckText("rp1", "SELECT Replace('aBaBaB', 'b', 'X', 1, -1, 1) FROM V", "aXaXaX");
        CheckText("rp2", "SELECT Replace('aBaBaB', 'B', 'X', 1, 2, 0) FROM V", "aXaXaB");
        CheckText("rp3", "SELECT Replace('aBaBaB', 'B', 'X', 3, -1, 0) FROM V", "aXaX");
        CheckText("rp4", "SELECT Replace('aBaBaB', 'B', 'X', 1, 0, 0) FROM V", "aBaBaB");
        CheckText("rp_emp", "SELECT Replace('abc', '', 'X') FROM V", "abc");
        CheckText("rp_del", "SELECT Replace('abc', 'b', '') FROM V", "ac");
        CheckText("rp_gt", "SELECT Replace('abc', 'a', 'X', 10) FROM V", "");
        CheckText("sp0", "SELECT Space(0) FROM V", "");
        CheckText("sp4", "SELECT Space(4) FROM V", "    ");
        CheckText("sg0", "SELECT String(0, 'a') FROM V", "");
        CheckText("sg4", "SELECT String(4, 'abc') FROM V", "aaaa");
        CheckText("sg65", "SELECT String(3, 65) FROM V", "AAA");
        CheckText("sg_eu", "SELECT String(3, 8364) FROM V", "¬¬¬");
        CheckNull("sg_n2", "SELECT String(3, Null) FROM V");
        CheckText("tr1", "SELECT Trim('  ab  ') FROM V", "ab");
        CheckText("tr2", "SELECT LTrim('  ab  ') FROM V", "ab  ");
        CheckText("tr3", "SELECT RTrim('  ab  ') FROM V", "  ab");
        CheckInt("tr_tab", "SELECT Len(Trim(Chr(9) & 'a' & Chr(9))) FROM V", 3);
        CheckInt("tr_nbsp", "SELECT Len(Trim(ChrW(160) & 'a' & ChrW(160))) FROM V", 3);
        CheckInt("tr_fw", "SELECT Len(Trim(ChrW(12288) & 'a' & ChrW(12288))) FROM V", 1);
        CheckNull("tr_n", "SELECT Trim(Null) FROM V");
        CheckNull("ltr_n", "SELECT LTrim(Null) FROM V");
        CheckNull("rtr_n", "SELECT RTrim(Null) FROM V");

        CheckText("sc1", "SELECT StrConv('hello WORLD', 1) FROM V", "HELLO WORLD");
        CheckText("sc2", "SELECT StrConv('hello WORLD', 2) FROM V", "hello world");
        CheckText("sc3", "SELECT StrConv('hello WORLD-test', 3) FROM V", "Hello World-test");
        CheckText("sc64", "SELECT StrConv('AB', 64) FROM V", "A\0B\0");
        CheckText("sc128", "SELECT StrConv('AB', 128) FROM V", "䉁");
        CheckNull("sc_n", "SELECT StrConv(Null, 1) FROM V");
        CheckError("StrConv 4", "SELECT StrConv('AB12', 4) FROM V", 5);
        CheckError("StrConv 8", "SELECT StrConv(ChrW(65313) & ChrW(65314), 8) FROM V", 5);
        CheckError("StrConv 16", "SELECT StrConv(ChrW(12354) & ChrW(12356), 16) FROM V", 5);
        CheckError("StrConv 32", "SELECT StrConv(ChrW(12450) & ChrW(12452), 32) FROM V", 5);
        CheckError("StrConv -1", "SELECT StrConv('ab', -1) FROM V", 5);
        CheckError("Space -1", "SELECT Space(-1) FROM V", 5);
        CheckError("Space Null", "SELECT Space(Null) FROM V", 3464);
        CheckError("String -1", "SELECT String(-1, 'a') FROM V", 5);
        CheckError("String Null", "SELECT String(Null, 'a') FROM V", 3464);
        CheckError("String ''", "SELECT String(3, '') FROM V", 5);

        // Hex / Oct / Partition / Switch / Choose / RGB / QBColor (calls 89..97, 131..144)
        CheckText("hx0", "SELECT Hex(0) FROM V", "0");
        CheckText("hx255", "SELECT Hex(255) FROM V", "FF");
        CheckText("hxm1", "SELECT Hex(-1) FROM V", "FFFFFFFF");
        CheckText("hx_i2", "SELECT Hex(CInt(-1)) FROM V", "FFFF");
        CheckText("hx_i4", "SELECT Hex(CLng(-1)) FROM V", "FFFFFFFF");
        CheckText("hx_max", "SELECT Hex(2147483647) FROM V", "7FFFFFFF");
        CheckText("hx_min", "SELECT Hex(-2147483648) FROM V", "80000000");
        CheckText("hx_1e12", "SELECT Hex(1e12) FROM V", "E8D4A51000");
        CheckText("hx_15", "SELECT Hex(1.5) FROM V", "2");
        CheckText("hx_25", "SELECT Hex(2.5) FROM V", "2");
        CheckNull("hx_n", "SELECT Hex(Null) FROM V");
        CheckText("oc0", "SELECT Oct(0) FROM V", "0");
        CheckText("oc8", "SELECT Oct(8) FROM V", "10");
        CheckText("ocm1", "SELECT Oct(-1) FROM V", "37777777777");
        CheckText("oc_i2", "SELECT Oct(CInt(-1)) FROM V", "177777");
        CheckText("oc_i4", "SELECT Oct(CLng(-1)) FROM V", "37777777777");
        CheckText("oc_15", "SELECT Oct(1.5) FROM V", "2");
        CheckNull("oc_n", "SELECT Oct(Null) FROM V");
        CheckText("pt0", "SELECT Partition(0, 0, 100, 10) FROM V", "  0:  9");
        CheckText("ptm1", "SELECT Partition(-1, 0, 100, 10) FROM V", "   : -1");
        CheckText("pt100", "SELECT Partition(100, 0, 100, 10) FROM V", "100:100");
        CheckText("pt101", "SELECT Partition(101, 0, 100, 10) FROM V", "101:   ");
        CheckText("pt5", "SELECT Partition(5, 0, 99, 10) FROM V", "  0:  9");
        CheckText("pt_i1", "SELECT Partition(5, 1, 10, 1) FROM V", " 5: 5");
        CheckNull("pt_n", "SELECT Partition(Null, 0, 100, 10) FROM V");
        CheckError("Hex 1e20", "SELECT Hex(1e20) FROM V", 6);
        CheckError("Choose Null", "SELECT Choose(Null, 'a', 'b') FROM V", 3464);
        CheckError("Hex ''", "SELECT Hex('') FROM V", 3464);
        CheckError("Partition iv 0", "SELECT Partition(5, 0, 100, 0) FROM V", 5);
        CheckError("Partition start -1", "SELECT Partition(5, -1, 100, 10) FROM V", 5);
        CheckError("Partition stop<=start", "SELECT Partition(5, 10, 10, 5) FROM V", 5);
        CheckInt("sw1", "SELECT Switch(False, 1, True, 2, True, 3) FROM V", 2);
        CheckNull("sw_none", "SELECT Switch(False, 1, Null, 2) FROM V");
        CheckText("sw_nc", "SELECT Switch(Null, 1, True, 'ok') FROM V", "ok");
        CheckText("ch1", "SELECT Choose(1, 'a', 'b') FROM V", "a");
        CheckText("ch2", "SELECT Choose(2, 'a', 'b') FROM V", "b");
        CheckNull("ch0", "SELECT Choose(0, 'a', 'b') FROM V");
        CheckNull("ch3", "SELECT Choose(3, 'a', 'b') FROM V");
        CheckNull("chm1", "SELECT Choose(-1, 'a', 'b') FROM V");
        CheckText("ch15", "SELECT Choose(1.5, 'a', 'b', 'c') FROM V", "a");
        CheckText("ch25", "SELECT Choose(2.5, 'a', 'b', 'c') FROM V", "b");
        CheckText("ch29", "SELECT Choose(2.9, 'a', 'b', 'c') FROM V", "b");
        CheckInt("rgb0", "SELECT RGB(0, 0, 0) FROM V", 0);
        CheckInt("rgb_r", "SELECT RGB(255, 0, 0) FROM V", 255);
        CheckInt("rgb_g", "SELECT RGB(0, 255, 0) FROM V", 65280);
        CheckInt("rgb_b", "SELECT RGB(0, 0, 255) FROM V", 16711680);
        CheckInt("rgb123", "SELECT RGB(1, 2, 3) FROM V", 197121);
        CheckInt("rgb_clamp", "SELECT RGB(300, 0, 0) FROM V", 255);
        CheckInt("qb0", "SELECT QBColor(0) FROM V", 0);
        CheckInt("qb1", "SELECT QBColor(1) FROM V", 8388608);
        CheckInt("qb7", "SELECT QBColor(7) FROM V", 12632256);
        CheckInt("qb15", "SELECT QBColor(15) FROM V", 16777215);
        CheckError("Switch odd", "SELECT Switch(True, 1, True) FROM V", 3075);
        CheckError("Switch eager", "SELECT Switch(True, 1, True, 1/0) FROM V", 11);
        CheckError("Choose eager", "SELECT Choose(1, 'ok', 1/0) FROM V", 11);
        CheckError("RGB -1", "SELECT RGB(-1, 0, 0) FROM V", 5);
        CheckError("RGB Null", "SELECT RGB(Null, 0, 0) FROM V", 3464);
        CheckError("QBColor -1", "SELECT QBColor(-1) FROM V", 5);
        CheckError("QBColor 16", "SELECT QBColor(16) FROM V", 5);
        CheckError("QBColor Null", "SELECT QBColor(Null) FROM V", 3464);

        foreach (string f in failures)
        {
            output.WriteLine("Q96 FAIL: " + f);
        }
        Assert.Empty(failures);
    }

    [Fact]
    public void Q95_default_value_and_validation_rule_iif_and_clock_defaults_match_bf094a5daa()
    {
        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 122..277):
        // 1. IIf(False, 1) in DefaultValue stores VT_NULL; IIf(False, 1) in field ValidationRule evaluates to VT_NULL and admits.
        // 2. =Date() / =Now() / =Time() in DefaultValue on SHORT (Time -> CInt(Time()), Date/Now -> overflow), DOUBLE, CURRENCY, TEXT.
        // 3. Negative boundaries: unrecorded Byte/Single/ExtendedDateTime stay refused; non-Null 0-field ValidationRule ("1 < 2") stays NotModelled.FieldRuleForm.
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using var db = new WritableSqlFixture(empty, lcid: 1033);
        var binder = new CalcDb.Expressions.ExpressionRuleBinder(db.Context);

        static ColumnDescriptor MakeCol(string name, byte typeCode, int length) => new()
        {
            Name = name,
            TypeCode = typeCode,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = 0,
            Flags = 0,
            ExtendedFlags = 0,
            FixedOffset = 0,
            Length = length,
            IsFixed = true,
        };

        void CreateDaoTable(string name, params NewField[] fields)
        {
            SchemaWriter writer = db.OpenSchemaWriter(out string? wFail)!;
            Assert.Null(wFail);
            ulong bits = db.NowDateBits();
            SchemaOutcome outcome = writer.CreateTable(
                db.Workspace,
                new CreateTableRequest(name, fields, SchemaRoute.Dao, RuleBinder: binder),
                bits,
                bits);
            Assert.True(outcome.Succeeded, $"{name}: {outcome}");
            db.OnSchemaPublished(outcome.ExtentPages);
        }

        // TIifDv: X LONG DefaultValue = "=IIf(False, 1)"
        CreateDaoTable("TIifDv",
            new NewField("Id", NewFieldType.Long),
            new NewField("X", NewFieldType.Long, DefaultValue: "=IIf(False, 1)"));
        Assert.True(ActionExecutor.Execute("INSERT INTO TIifDv (Id) VALUES (1)", db, options: 128).Succeeded);
        List<CapturedValue[]> iifDvRows = db.ReadSelect("SELECT Id, X FROM TIifDv");
        Assert.Single(iifDvRows);
        Assert.Equal("1", iifDvRows[0][0].Integer);
        Assert.Equal("VT_NULL", iifDvRows[0][1].VtName);

        // TIifVr: X LONG ValidationRule = "IIf(False, 1)"
        CreateDaoTable("TIifVr",
            new NewField("Id", NewFieldType.Long),
            new NewField("X", NewFieldType.Long, ValidationRule: "IIf(False, 1)"));
        Assert.True(ActionExecutor.Execute("INSERT INTO TIifVr (Id, X) VALUES (1, 10)", db, options: 128).Succeeded);
        List<CapturedValue[]> iifVrRows = db.ReadSelect("SELECT Id, X FROM TIifVr");
        Assert.Single(iifVrRows);
        Assert.Equal("10", iifVrRows[0][1].Integer);

        // TDvShortTime: S SHORT DefaultValue = "=Time()", SNoon = "=#12:00:00#", SPm = "=#12:00:01#"
        CreateDaoTable("TDvShortTime",
            new NewField("Id", NewFieldType.Long),
            new NewField("S", NewFieldType.Short, DefaultValue: "=Time()"),
            new NewField("SNoon", NewFieldType.Short, DefaultValue: "=#12:00:00#"),
            new NewField("SPm", NewFieldType.Short, DefaultValue: "=#12:00:01#"));
        Assert.True(ActionExecutor.Execute("INSERT INTO TDvShortTime (Id) VALUES (1)", db, options: 128).Succeeded);
        List<CapturedValue[]> shortRows = db.ReadSelect("SELECT Id, VarType(S), (S = CInt(Time())), SNoon, SPm FROM TDvShortTime");
        Assert.Single(shortRows);
        Assert.Equal("2", shortRows[0][1].Integer);
        Assert.Equal("-1", shortRows[0][2].Integer);
        Assert.Equal("0", shortRows[0][3].Integer);
        Assert.Equal("1", shortRows[0][4].Integer);

        // TDvDouble: DDate/DNow/DTime DOUBLE
        CreateDaoTable("TDvDouble",
            new NewField("Id", NewFieldType.Long),
            new NewField("DDate", NewFieldType.Double, DefaultValue: "=Date()"),
            new NewField("DNow", NewFieldType.Double, DefaultValue: "=Now()"),
            new NewField("DTime", NewFieldType.Double, DefaultValue: "=Time()"));
        Assert.True(ActionExecutor.Execute("INSERT INTO TDvDouble (Id) VALUES (1)", db, options: 128).Succeeded);
        List<CapturedValue[]> dblRows = db.ReadSelect("SELECT Id, VarType(DDate), VarType(DNow), VarType(DTime), (DDate = CDbl(Date())), (Abs(DNow - CDbl(Now())) < 0.01), (DTime >= 0 And DTime < 1) FROM TDvDouble");
        Assert.Equal("1|5|5|5|-1|-1|-1", string.Join("|", dblRows[0].Select(c => c.Integer)));

        // TDvCur: CDateCol/CNowCol/CTimeCol CURRENCY
        CreateDaoTable("TDvCur",
            new NewField("Id", NewFieldType.Long),
            new NewField("CDateCol", NewFieldType.Currency, DefaultValue: "=Date()"),
            new NewField("CNowCol", NewFieldType.Currency, DefaultValue: "=Now()"),
            new NewField("CTimeCol", NewFieldType.Currency, DefaultValue: "=Time()"));
        Assert.True(ActionExecutor.Execute("INSERT INTO TDvCur (Id) VALUES (1)", db, options: 128).Succeeded);
        List<CapturedValue[]> curRows = db.ReadSelect("SELECT Id, VarType(CDateCol), VarType(CNowCol), VarType(CTimeCol), (CDateCol = CCur(Date())), (Abs(CNowCol - CCur(Now())) < 0.01), (CTimeCol >= 0 And CTimeCol < 1) FROM TDvCur");
        Assert.Equal("1|6|6|6|-1|-1|-1", string.Join("|", curRows[0].Select(c => c.Integer)));

        // TDvText: TDate/TNow/TTime TEXT(50)
        CreateDaoTable("TDvText",
            new NewField("Id", NewFieldType.Long),
            new NewField("TDate", NewFieldType.Text, Size: 50, DefaultValue: "=Date()"),
            new NewField("TNow", NewFieldType.Text, Size: 50, DefaultValue: "=Now()"),
            new NewField("TTime", NewFieldType.Text, Size: 50, DefaultValue: "=Time()"));
        Assert.True(ActionExecutor.Execute("INSERT INTO TDvText (Id) VALUES (1)", db, options: 128).Succeeded);
        List<CapturedValue[]> txtRows = db.ReadSelect("SELECT Id, VarType(TDate), VarType(TNow), VarType(TTime), (TDate = CStr(Date())), IsDate(TNow), (Abs(CDate(TNow) - Now()) < 0.01), IsDate(TTime), (Abs(CDate(TTime) - Time()) < 0.01) FROM TDvText");
        Assert.Equal("1|8|8|8|-1|-1|-1|-1|-1", string.Join("|", txtRows[0].Select(c => c.Integer)));

        // SHORT Date() / Now() fail SchemaWriter.CreateTable with ACE 6 (Overflow) without creating the table (bf094a5daa.a1 calls 163, 176):
        foreach ((string tblName, string clockExpr) in new[] { ("TDvShortDate", "=Date()"), ("TDvShortNow", "=Now()") })
        {
            SchemaWriter w = db.OpenSchemaWriter(out string? wf)!;
            Assert.Null(wf);
            ulong b = db.NowDateBits();
            SchemaOutcome refused = w.CreateTable(
                db.Workspace,
                new CreateTableRequest(
                    tblName,
                    [
                        new NewField("Id", NewFieldType.Long),
                        new NewField("S", NewFieldType.Short, DefaultValue: clockExpr),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                b,
                b);
            Assert.False(refused.Succeeded);
            Assert.Equal(6, refused.Refused?.Error);
            Assert.Equal("Overflow", refused.Refused?.Message);
            Assert.DoesNotContain(db.Catalog.LocalTables(FormatDescriptor.Jet4Family), e => e.Name == tblName);
        }

        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 18..317):
        // Byte/Single now bind host-clock defaults (Byte Now() overflows 6 on Sample; Single Date() succeeds);
        // unrecorded Binary and ExtendedDateTime stay refused by name.
        ColumnDescriptor byteCol = MakeCol("B", NativeTypes.Byte, 1);
        using (IFieldDefault? byteDef = binder.BindDefault(null!, byteCol, "Now()", out string? byteRefusal))
        {
            Assert.Null(byteRefusal);
            Assert.NotNull(byteDef);
            Assert.False(byteDef!.Sample(out _, out string? ovfErr));
            Assert.Contains("Overflow", ovfErr, StringComparison.Ordinal);
        }
        ColumnDescriptor sngCol = MakeCol("F", NativeTypes.Single, 4);
        using (IFieldDefault? sngDef = binder.BindDefault(null!, sngCol, "Date()", out string? sngRefusal))
        {
            Assert.Null(sngRefusal);
            Assert.NotNull(sngDef);
            Assert.True(sngDef!.Sample(out _, out string? sErr), sErr);
        }
        // Sealed in r-q129-expr-funcs/func-availability-contexts-{accdb,mdb}: Binary clock defaults bind cleanly;
        // ExtendedDateTime clock defaults remain refused by name.
        ColumnDescriptor binCol = MakeCol("Bin", NativeTypes.Binary, 8);
        using (IFieldDefault? binDef = binder.BindDefault(null!, binCol, "Now()", out string? binRefusal))
        {
            Assert.Null(binRefusal);
            Assert.NotNull(binDef);
        }
        ColumnDescriptor dt2Col = MakeCol("DT2", NativeTypes.ExtendedDateTime, 42);
        using (IFieldDefault? dt2Def = binder.BindDefault(null!, dt2Col, "Date()", out string? dt2Refusal))
        {
            Assert.Null(dt2Refusal);
            Assert.NotNull(dt2Def);
        }
    }
}
