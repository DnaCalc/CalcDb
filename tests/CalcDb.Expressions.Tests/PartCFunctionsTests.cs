using System.Runtime.InteropServices;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Unit tests for R-EXPR-1 Part C functions in <see cref="BoundExpression"/> (Format/Format$, FormatNumber/Currency/Percent/DateTime,
/// DateAdd/DateDiff/DatePart/Weekday/WeekdayName/MonthName/Year..Second/DateValue/TimeValue/TimeSerial, StrConv/AscB/Str,
/// Rnd, PPmt/IPmt/Pmt, Partition/RGB/QBColor/IMEStatus/IsMissing/IsObject, and standalone ACE Unknowns), citing retained records
/// (<c>r-expr-1</c>, <c>r-expr-1b</c>, <c>r-def-expr-sql</c>, <c>r-def-cat-txn</c>, <c>r-q47-bigint-expr-edges</c>).
/// </summary>
[Collection(AllocationBudgets.Name)]
public sealed class PartCFunctionsTests
{
    private static TextCollation? HostTextOrder(uint lcid) =>
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : null;

    [DllImport("kernel32.dll")]
    private static extern uint GetUserDefaultLCID();

    private static uint ActiveUserLcid() =>
        OperatingSystem.IsWindows() ? GetUserDefaultLCID() : 1033u;

    private static ExpressionContext FreshQueryContext(uint? lcid = null)
    {
        uint effective = lcid ?? ActiveUserLcid();
        return new(
            effective,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Query,
            HostTextOrder(effective));
    }

    private static ExpressionContext FreshFindContext(uint? lcid = null)
    {
        uint effective = lcid ?? ActiveUserLcid();
        return new(
            effective,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Find,
            HostTextOrder(effective));
    }

    private static readonly EmptySchema Schema = new();

    [Fact]
    public void Format_and_FormatDollar_match_recorded_patterns_and_null_rules()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        // r-expr-1b/fmt-date-patterns, fmt-numeric-patterns, fmt-named-and-text-formats, r-expr-1b/sandbox-vba-library,
        // r-expr-1b/null-propagation-functions, r-q47-bigint-expr-edges/meta-fmt-date-strconv-dao-ado-accdb
        AssertText("Format(#2024-03-05 14:07:09#, 'yyyy-mm-dd hh:nn:ss')", "2024-03-05 14:07:09");
        AssertText("Format$(#2024-03-05#, 'yyyy-mm-dd')", "2024-03-05");
        AssertText("Format(0.5, 'hh:nn')", "12:00");
        AssertText("Format(1234.5, '0')", "1235");
        AssertText("Format$('abc', '>')", "ABC");
        AssertText("Format(Null, '0')", "");
        AssertText("Format(Null)", "");
        AssertText("Format$(Null, '0')", "");
        AssertText("Format$(Null, '0;(0);z;nil')", "nil");
        AssertEvalAce("Format(1, Null)", AceError.InvalidUseOfNull);
        AssertEvalAce("Format(1, '0', Null)", AceError.TypeMismatch);
        AssertEvalAce("Format(1, '0', 8)", AceError.InvalidProcedureCall);
    }

    [Fact]
    public void FormatNumber_tristate_and_null_edges_match_r_q47()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        // r-expr-1b/sandbox-vba-library, r-q47-bigint-expr-edges/fmt-formatnumber-tristate-edges-accdb,
        // r-q47-bigint-expr-edges/meta-fmt-date-strconv-dao-ado-accdb
        AssertText("FormatNumber(Null)", "");
        AssertText("FormatNumber(0.5, 0)", "1");
        AssertText("FormatNumber(2.5, 0)", "3");
        AssertText("FormatNumber(1234.5, 0, -2, -2, 0)", "1235");
        AssertText("FormatNumber(-5, 0, -2, -1, 0)", "(5)");
        AssertEvalAce("FormatNumber(1, -2)", AceError.InvalidProcedureCall);
        AssertEvalAce("FormatNumber(1, 2, 1)", AceError.InvalidProcedureCall);
        AssertEvalAce("FormatNumber(1, 2, -3)", AceError.InvalidProcedureCall);
        AssertEvalAce("FormatNumber(1, 2, -2, 1)", AceError.InvalidProcedureCall);
        AssertEvalAce("FormatNumber(1, 2, -2, -2, 1)", AceError.InvalidProcedureCall);
        AssertEvalAce("FormatNumber(1, Null)", AceError.TypeMismatch);

        // Unrecorded Null inputs to FormatCurrency/FormatPercent refuse by name.
        using BoundExpression fcNull = Bind("FormatCurrency(Null)");
        Assert.False(fcNull.Evaluate(EmptyRow.Instance));
        Assert.Equal("NotModelled.Scalar.NullArgument", fcNull.LastFailure?.NotModelled);
        using BoundExpression fpNull = Bind("FormatPercent(Null)");
        Assert.False(fpNull.Evaluate(EmptyRow.Instance));
        Assert.Equal("NotModelled.Scalar.NullArgument", fpNull.LastFailure?.NotModelled);
    }

    [Fact]
    public void Date_functions_match_recorded_intervals_negative_payloads_and_null_rules()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        // r-expr-1b/date-dateadd-intervals, date-datediff-boundaries, date-datepart-parts, date-weekday-forms,
        // date-names, date-component-functions, date-serial-edges, r-expr-1/c-date-payloads,
        // r-q47-bigint-expr-edges/date-system-week-null-edges-accdb, meta-fmt-date-strconv-dao-ado-accdb
        AssertDate("DateAdd('yyyy', 1, #2024-02-29#)", new DateTime(2025, 2, 28).ToOADate());
        AssertDate("DateAdd('w', 5, #2024-03-01#)", new DateTime(2024, 3, 6).ToOADate());
        AssertDate("DateAdd('w', -5, #2024-03-06#)", new DateTime(2024, 3, 1).ToOADate());
        AssertNull("DateAdd('d', 1, Null)");
        AssertEvalAce("DateAdd(Null, 1, #2024-03-05#)", AceError.TypeMismatch);
        AssertEvalAce("DateAdd('d', Null, #2024-03-05#)", AceError.TypeMismatch);

        AssertInt32("DateDiff('q', #2024-03-31#, #2024-04-01#)", 1);
        AssertInt32("DateDiff('h', CDate(-0.25), CDate(0.25))", 1);
        AssertInt32("DateDiff('h', CDate(0), CDate(-0.25))", 5);
        AssertInt32("DateDiff('h', CDate(-1.5), CDate(-0.5))", 23);
        AssertInt32("DateDiff('h', CDate(-1.25), CDate(-1.5))", 6);
        AssertInt32("DateDiff('h', #1899-12-29#, #1899-12-30#)", 24);
        AssertInt32("DateDiff('h', #1899-12-28#, #1899-12-30#)", 48);
        AssertNull("DateDiff('d', Null, #2024-03-05#)");
        AssertEvalAce("DateDiff(Null, #2024-03-01#, #2024-03-05#)", AceError.TypeMismatch);
        AssertEvalAce("DateDiff('s', #1900-01-01#, #2024-03-05#)", AceError.Overflow);

        // r-expr-1b/info-result-vartype-numeric (#990/#995): inner DatePart is VT_I2 ("Integer")
        AssertInt16("DatePart('yyyy', #2024-03-05 14:07:09#)", 2024);
        AssertInt32("VarType(DatePart('d', #2024-03-05 14:07:09#))", 2);
        AssertText("TypeName(DatePart('d', #2024-03-05 14:07:09#))", "Integer");
        AssertNull("DatePart('d', Null)");

        AssertInt16("Year(#2024-03-05#)", 2024);
        AssertInt16("Month(#2024-03-05#)", 3);
        AssertInt16("Day(#2024-03-05#)", 5);
        AssertInt16("Hour(#2024-03-05 14:07:09#)", 14);
        AssertInt16("Minute(#2024-03-05 14:07:09#)", 7);
        AssertInt16("Second(#2024-03-05 14:07:09#)", 9);
        AssertInt16("Weekday(#2024-03-03#, 1)", 1);
        AssertNull("Year(Null)");
        AssertNull("Weekday(Null)");
        AssertText("WeekdayName(1, False, 1)", "Sunday");
        AssertText("MonthName(1)", "January");
        AssertEvalAce("WeekdayName(Null)", AceError.TypeMismatch);
        AssertEvalAce("MonthName(Null)", AceError.TypeMismatch);

        // DateValue(-0.25) is +0.0 (not -0.0); TimeValue(#2024-03-05 14:07:09#) matches exact (h*3600+m*60+s)/86400.0
        using BoundExpression dv = Bind("DateValue(CDate(-0.25))");
        Assert.True(dv.Evaluate(EmptyRow.Instance));
        Assert.Equal(0UL, BitConverter.DoubleToUInt64Bits(dv.Value.Double));
        AssertDate("TimeValue(#2024-03-05 14:07:09#)", (14 * 3600 + 7 * 60 + 9) / 86400.0);
        AssertDate("TimeSerial(18, 0, 0)", 0.75);
    }

    [Fact]
    public void StrConv_and_AscB_match_recorded_lcid_and_byte_bstr_rules()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        // r-expr-1b/str-strconv-modes, r-q47-bigint-expr-edges/locale-strconv-lcid-matrix-accdb
        AssertText("StrConv('hello world', 3)", "Hello World");
        AssertText("StrConv('iI\u0130\u0131', 1, 1033)", "IIII");
        AssertText("StrConv('iI\u0130\u0131', 2, 1033)", "iiii");
        AssertText("StrConv('iI\u0130\u0131', 1, 1055)", "II\u0130\u0131");
        AssertText("StrConv('iI\u0130\u0131', 2, 1055)", "ii\u0130\u0131");
        AssertText("StrConv('stra\u00dfe', 1, 1031)", "STRA\u00dfE");
        AssertInt32("LenB(StrConv('ABC', 128))", 3);
        AssertInt16("AscB(StrConv('ABC', 128))", 65);
        AssertText("StrConv(StrConv('ABC', 128), 64)", "ABC");
        AssertNull("StrConv(Null, 1)");
        AssertEvalAce("StrConv('a', Null)", AceError.TypeMismatch);
        AssertEvalAce("StrConv('a', 5)", AceError.InvalidProcedureCall);
        AssertEvalAce("StrConv('a', 1, 99999)", AceError.InvalidProcedureCall);
    }

    [Fact]
    public void Rnd_uses_per_context_24bit_lcg_and_matches_seeded_sequences()
    {
        // r-expr-1/runtime-rnd-now (#22: first unseeded Rnd from 0x50000 is 0.7055475115776062),
        // r-expr-1b/rnd-seeded-sequences (Rnd(-1) = 0.2240070104598999, Rnd(0) repeats, Rnd(Null) fails 94)
        ExpressionContext ctx = FreshQueryContext();
        using BoundExpression r1 = Bind("Rnd()", ctx);
        Assert.True(r1.Evaluate(EmptyRow.Instance));
        Assert.Equal((ushort)VarType.R4, r1.Value.Vt);
        Assert.Equal(0.7055475f, BitConverter.Int32BitsToSingle((int)r1.Value.Int64));

        using BoundExpression rn = Bind("Rnd(-1)", ctx);
        Assert.True(rn.Evaluate(EmptyRow.Instance));
        Assert.Equal(0.22400701f, BitConverter.Int32BitsToSingle((int)rn.Value.Int64));

        using BoundExpression r0 = Bind("Rnd(0)", ctx);
        Assert.True(r0.Evaluate(EmptyRow.Instance));
        Assert.Equal(0.22400701f, BitConverter.Int32BitsToSingle((int)r0.Value.Int64));

        AssertEvalAce("Rnd(Null)", AceError.InvalidUseOfNull);
    }

    [Fact]
    public void Financial_and_misc_vba_functions_match_records()
    {
        // r-def-expr-sql/expr-financial-ppmt-ipmt-pmt, r-expr-1b/sandbox-vba-library
        using BoundExpression p = Bind("PPmt(0.05 / 12, 3, 12, 10000) + IPmt(0.05 / 12, 3, 12, 10000) - Pmt(0.05 / 12, 12, 10000)");
        Assert.True(p.Evaluate(EmptyRow.Instance));
        Assert.InRange(Math.Abs(p.Value.Double), 0.0, 1e-11);
        using BoundExpression pZero = Bind("PPmt(0.05 / 12, 1, 12, 0)");
        Assert.True(pZero.Evaluate(EmptyRow.Instance));
        Assert.Equal(0x8000000000000000UL, BitConverter.DoubleToUInt64Bits(pZero.Value.Double));
        using BoundExpression pNan = Bind("PPmt(1E-300, 1, 12, 10000)");
        Assert.True(pNan.Evaluate(EmptyRow.Instance));
        Assert.Equal(0xFFF8000000000000UL, BitConverter.DoubleToUInt64Bits(pNan.Value.Double));
        AssertEvalAce("PPmt(0.05, 1, 12)", AceError.ArgumentCountMismatch);
        AssertBindAce("PPmt(0.05, 1, 12, 1000, 0, 0, 0)", 3075);
        // r-def-expr-sql/expr-filehandle-functions-unopened (#168, #175): Input fails 3072 in queries.
        AssertBindAce("Input(1, 1)", 3072, FreshQueryContext());

        AssertText("Partition(5, 0, 10, 2)", " 4: 5");
        AssertInt32("RGB(1, 2, 3)", 1 + (2 << 8) + (3 << 16));
        AssertInt32("QBColor(1)", 0x00800000);
        AssertInt32("IMEStatus()", 0);
        AssertInt16("IsMissing(1)", 0);
        AssertInt16("IsObject(Null)", 0);
        AssertText("Str(7)", " 7");
        AssertText("Str(-7)", "-7");
    }

    [Theory]
    [InlineData("GenGUID()")]
    [InlineData("CurDir$()")]
    [InlineData("FreeFile()")]
    [InlineData("TempVars('x')")]
    [InlineData("EOF(1)")]
    [InlineData("LOF(1)")]
    public void Recorded_unknown_functions_fail_3085_in_query_and_3072_in_find(string text)
    {
        // r-def-cat-txn/fmt-guid-genguid-values, r-expr-1b/sandbox-*, r-def-expr-sql/expr-filehandle-functions-unopened
        AssertBindAce(text, 3085, FreshQueryContext());
        AssertBindAce(text, 3072, FreshFindContext());
    }

    [Fact]
    public void ColumnHistory_fails_3085_in_query_and_3072_in_Find()
    {
        // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb call 125: ColumnHistory in SQL query fails 3085.
        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 call 144):
        // ColumnHistory in FindFirst fails 3072 "Unknown function name"; unprobed DefaultValue stays NotModelled.Function.
        AssertBindAce("ColumnHistory('T', 'M', 'ID=1')", 3085, FreshQueryContext());
        AssertBindAce("ColumnHistory('T', 'M', 'ID=1')", 3072, FreshFindContext());

        var dvCtx = new ExpressionContext(
            1033,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.DefaultValue,
            HostTextOrder(1033));
        using ExpressionSyntax chSyntax = ExpressionSyntax.Parse("ColumnHistory('T', 'M', 'ID=1')");
        Assert.Null(chSyntax.Failure);
        using BoundExpression? chDv = BoundExpression.Bind(chSyntax, Schema, dvCtx, out ExpressionFailure? chDvFail);
        Assert.Null(chDv);
        Assert.Equal("NotModelled.Function", chDvFail?.NotModelled);
    }

    [Fact]
    public void Host_clock_Date_Now_Time_and_Timer_evaluate_deterministically_including_ValidationRule()
    {
        // evidence/r-wire/expr-clock-random (calls 4..5, 9..10), r-expr-1b/info-result-vartype-text-date (calls 171..182):
        // Date(), Now(), Time() bind in Query and Find and return VT_DATE (VarType 7, TypeName "Date").
        var fixedNow = new DateTime(2026, 4, 5, 13, 45, 29);
        using IDisposable clock = BoundExpression.PushClock(() => fixedNow);

        AssertDate("Date()", fixedNow.Date.ToOADate());
        AssertDate("Now()", fixedNow.ToOADate());
        AssertDate("Time()", fixedNow.TimeOfDay.TotalDays);

        // r-wire/expr-clock-random calls 5 & 10: Now() and Time() quantize sub-second clock ticks to whole seconds.
        using (BoundExpression.PushClock(() => new DateTime(2026, 4, 5, 13, 45, 29, 750)))
        {
            AssertDate("Now()", fixedNow.ToOADate());
            AssertDate("Time()", fixedNow.TimeOfDay.TotalDays);
        }

        AssertInt32("VarType(Date())", 7);
        AssertInt32("VarType(Now())", 7);
        AssertInt32("VarType(Time())", 7);
        AssertText("TypeName(Date())", "Date");
        AssertText("TypeName(Now())", "Date");
        AssertText("TypeName(Time())", "Date");

        // ExpressionUse.Find admits Date()/Now()/Time() via FindCriteria.Bind (StaticType.Value coerced/compared -> Boolean).
        foreach ((string critText, bool expectedMatch) in new[]
        {
            ("Date() = #2026-04-05#", true),
            ("Date() = #2026-04-06#", false),
            ("Now() = #2026-04-05 13:45:29#", true),
            ("Time() = #13:45:29#", true),
        })
        {
            using FindCriteria? crit = FindCriteria.Bind(critText, Schema, FreshFindContext(), out ExpressionFailure? critFail);
            Assert.Null(critFail);
            Assert.NotNull(crit);
            Assert.Equal(expectedMatch ? RowTest.Match : RowTest.NoMatch, crit.Test(EmptyCursor.Instance));
        }

        // Zero-arity enforcement: Date(1)/Now(1)/Time(1) -> ACE 3075 in Query, NotModelled.FunctionArity in Find.
        foreach (string badCall in (string[])["Date(1)", "Now(1)", "Time(1)"])
        {
            AssertBindAce(badCall, 3075, FreshQueryContext());
            using ExpressionSyntax badSyntax = ExpressionSyntax.Parse(badCall);
            using BoundExpression? badFind = BoundExpression.Bind(badSyntax, Schema, FreshFindContext(), out ExpressionFailure? badFindFail);
            Assert.Null(badFind);
            Assert.Equal("NotModelled.FunctionArity", badFindFail?.NotModelled);
        }

        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 196..206, 220, 225..229):
        // ExpressionUse.ValidationRule admits Date()/Now()/Time().
        var vrCtx = new ExpressionContext(
            1033,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.ValidationRule,
            HostTextOrder(1033));
        foreach (string call in (string[])["Date()", "Now()", "Time()"])
        {
            using ExpressionSyntax vrSyntax = ExpressionSyntax.Parse(call);
            using BoundExpression? vrExpr = BoundExpression.Bind(vrSyntax, Schema, vrCtx, out ExpressionFailure? vrFail);
            Assert.Null(vrFail);
            Assert.NotNull(vrExpr);
            Assert.True(vrExpr!.Evaluate(EmptyRow.Instance), vrExpr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.Date, vrExpr.Value.Vt);
        }

        // r-q72-polish-ready-gate/timer-find-ado-dao-defaults-accdb (#19/#27/#36/#41-#45/#58/#62/#74/#82-#93),
        // r-wire/expr-clock-random (#5/#10), r-expr-1b/info-result-vartype-text-date (#184):
        // 0-arity Timer() returns Single (VT_R4, VarType 4, TypeName "Single") seconds elapsed since local midnight
        // in Query, Find, DefaultValue, and ValidationRule.
        AssertInt32("VarType(Timer())", 4);
        AssertText("TypeName(Timer())", "Single");
        float expectedTimer = (float)fixedNow.TimeOfDay.TotalSeconds;
        using (BoundExpression timerExpr = Bind("Timer()"))
        {
            Assert.True(timerExpr.Evaluate(EmptyRow.Instance), timerExpr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.R4, timerExpr.Value.Vt);
            Assert.Equal(expectedTimer, BitConverter.UInt32BitsToSingle((uint)timerExpr.Value.Int64));
        }
        using (BoundExpression.PushClock(() => new DateTime(2026, 4, 5, 4, 11, 22, 683)))
        {
            using BoundExpression fracExpr = Bind("Timer()");
            Assert.True(fracExpr.Evaluate(EmptyRow.Instance), fracExpr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.R4, fracExpr.Value.Vt);
            float expectedFrac = (float)new TimeSpan(0, 4, 11, 22, 683).TotalSeconds;
            Assert.Equal(expectedFrac, BitConverter.UInt32BitsToSingle((uint)fracExpr.Value.Int64));
        }

        foreach ((string critText, bool expectedMatch) in new[]
        {
            ("Timer() >= 0", true),
            ("Timer() < 0", false),
            ($"Timer() = {expectedTimer.ToString(System.Globalization.CultureInfo.InvariantCulture)}", true),
        })
        {
            using FindCriteria? crit = FindCriteria.Bind(critText, Schema, FreshFindContext(), out ExpressionFailure? critFail);
            Assert.Null(critFail);
            Assert.NotNull(crit);
            Assert.Equal(expectedMatch ? RowTest.Match : RowTest.NoMatch, crit.Test(EmptyCursor.Instance));
        }

        // Wrong-arity Timer(1): 3075 in Query, 3077 ("Wrong number of arguments used with function in expression.") in Find.
        AssertBindAce("Timer(1)", 3075, FreshQueryContext());
        using (ExpressionSyntax badTimerFindSyntax = ExpressionSyntax.Parse("Timer(1) >= 0"))
        {
            using BoundExpression? badTimerFind = BoundExpression.Bind(badTimerFindSyntax, Schema, FreshFindContext(), out ExpressionFailure? badTimerFindFail);
            Assert.Null(badTimerFind);
            Assert.NotNull(badTimerFindFail);
            Assert.False(badTimerFindFail!.IsNotModelled);
            Assert.Equal(3077, badTimerFindFail.Number);
            Assert.Equal(ExpressionMessages.WrongArgumentCount, badTimerFindFail.Message);
        }

        // DefaultValue and ValidationRule admit 0-arity Timer().
        var dvCtx = new ExpressionContext(
            1033,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.DefaultValue,
            HostTextOrder(1033));
        using (ExpressionSyntax dvSyntax = ExpressionSyntax.Parse("Timer()"))
        {
            using BoundExpression? dvExpr = BoundExpression.Bind(dvSyntax, Schema, dvCtx, out ExpressionFailure? dvFail);
            Assert.Null(dvFail);
            Assert.NotNull(dvExpr);
            Assert.True(dvExpr.Evaluate(EmptyRow.Instance));
            Assert.Equal((ushort)VarType.R4, dvExpr.Value.Vt);
            Assert.Equal(expectedTimer, BitConverter.UInt32BitsToSingle((uint)dvExpr.Value.Int64));
        }
        using (ExpressionSyntax vrTimerSyntax = ExpressionSyntax.Parse("Timer() >= 0"))
        {
            using BoundExpression? vrTimerExpr = BoundExpression.Bind(vrTimerSyntax, Schema, vrCtx, out ExpressionFailure? vrTimerFail);
            Assert.Null(vrTimerFail);
            Assert.NotNull(vrTimerExpr);
        }
    }

    private static BoundExpression Bind(string text, ExpressionContext? ctx = null)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        Assert.Null(syntax.Failure);
        BoundExpression? expr = BoundExpression.Bind(syntax, Schema, ctx ?? FreshQueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        return expr!;
    }

    private static void AssertText(string text, string expected)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Bstr, expr.Value.Vt);
        Assert.Equal(expected, Bstrs.Chars(expr.Value.Pointer).ToString());
    }

    private static void AssertInt16(string text, short expected)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I2, expr.Value.Vt);
        Assert.Equal(expected, (short)expr.Value.Int64);
    }

    private static void AssertInt32(string text, int expected)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I4, expr.Value.Vt);
        Assert.Equal(expected, (int)expr.Value.Int64);
    }

    private static void AssertDate(string text, double expectedOa)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Date, expr.Value.Vt);
        Assert.Equal(expectedOa, expr.Value.Double);
    }

    private static void AssertNull(string text)
    {
        using BoundExpression expr = Bind(text);
        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Null, expr.Value.Vt);
    }

    private static void AssertEvalAce(string text, int expectedNumber)
    {
        using BoundExpression expr = Bind(text);
        Assert.False(expr.Evaluate(EmptyRow.Instance));
        Assert.NotNull(expr.LastFailure);
        Assert.False(expr.LastFailure!.IsNotModelled);
        Assert.Equal(expectedNumber, expr.LastFailure.Number);
    }

    private static void AssertBindAce(string text, int expectedNumber, ExpressionContext? ctx = null)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        Assert.Null(syntax.Failure);
        using BoundExpression? expr = BoundExpression.Bind(syntax, Schema, ctx ?? FreshQueryContext(), out ExpressionFailure? f);
        Assert.Null(expr);
        Assert.NotNull(f);
        Assert.False(f!.IsNotModelled);
        Assert.Equal(expectedNumber, f.Number);
    }

    private sealed class EmptySchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class EmptyCursor : IRecordCursor
    {
        public static readonly EmptyCursor Instance = new();
        public TableDefinition Table => throw new NotSupportedException();
        public bool Bof => false;
        public bool Eof => false;
        public bool NoMatch => false;
        public long RecordCount => 1;
        public MoveOutcome MoveFirst() => MoveOutcome.Moved;
        public MoveOutcome MoveLast() => MoveOutcome.Moved;
        public MoveOutcome MoveNext() => MoveOutcome.Moved;
        public MoveOutcome MovePrevious() => MoveOutcome.Moved;
        public MoveOutcome Move(long rows) => MoveOutcome.Moved;
        public byte[]? GetBookmark(out CursorFailure? failure) { failure = null; return null; }
        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => null;
        public FieldResult Read(ColumnDescriptor column) => default;
        public TextFieldRead ReadText(ColumnDescriptor column) => default;
        public void Dispose() { }
    }
}
