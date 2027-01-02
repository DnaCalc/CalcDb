using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 198 Track 1 (<c>R-EXPR-1</c>, <c>W-06</c>):
/// record-driven replay of Part A of
/// <c>evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb</c>
/// (<c>1e75b79cd3.a1</c>, ACCDB and Jet 4 MDB) across <c>FindFirst</c>, field <c>ValidationRule</c>,
/// <c>DefaultValue</c>, and ACCDB <c>Calculated</c> columns, plus negative-boundary guards.
/// </summary>
public sealed class Wave198R108ExprFunctionsContextsTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DatabaseCollation GeneralLegacy = new(SortDescriptors.GeneralLegacy, "1033/0");
    private static TextCollation HostTextOrder(uint lcid) =>
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid);

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static byte[] ReadKeptSnapshot(string fileName)
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q108-ready-gate",
            "expr-functions-contexts-and-complex-edges-accdb-mdb",
            "r-q108-ready-gate.expr-functions-contexts-and-complex-edges-accdb-mdb.1e75b79cd3.a1.json");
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
        throw new InvalidOperationException($"Kept snapshot for '{fileName}' not found.");
    }

    private static (PageCache Cache, ulong PageCount, TableDefinition Table) OpenTable(byte[] fileBytes, string tableName)
    {
        var image = new ImagePageSource(fileBytes, D.PageSize);
        var cache = new PageCache(image, 1, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, image.PageCount, out _, readProperties: true)!;
        CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition td = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p =>
            {
                using PagePin pin = cache.Pin(p).Pin!;
                return pin.Bytes.ToArray();
            }, D, 8, out _)!,
            (uint)entry.Id,
            D,
            out _)!;
        return (cache, image.PageCount, td);
    }

    [Theory]
    [InlineData("q108-p3.accdb")]
    [InlineData("q108-p3.mdb")]
    public void FindFirst_functions_and_errors_match_r_q108_on_accdb_and_mdb(string fileName)
    {
        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1
        // calls 25..147 ACCDB & 607..693 MDB): TF rows (1, 0.5, 'abc', #2025-01-01#), (2, -0.5, 'xyz', #2025-06-15#).
        byte[] bytes = ReadKeptSnapshot(fileName);
        (PageCache cache, ulong pageCount, TableDefinition tf) = OpenTable(bytes, "TF");
        var schema = new ExpressionSchema(tf);
        var findCtx = new ExpressionContext(7177, TextCompareMode.Database, GeneralLegacy, ExpressionUse.Find, HostTextOrder(7177));
        ColumnDescriptor idCol = tf.Columns.Single(c => c.Name == "ID");

        (string Criteria, int ExpectedId)[] cases =
        [
            ("Timer() >= 0", 1),
            ("Sin(X) > 0", 1),
            ("Cos(0) = 1", 1),
            ("Tan(0) = 0", 1),
            ("Exp(0) = 1", 1),
            ("Log(1) = 0", 1),
            ("Atn(0) = 0", 1),
            ("Round(X, 1) = 1.5", 2),
            ("Switch(ID=1, 'a', ID=2, 'b') = 'b'", 2),
            ("Choose(ID, 'a', 'b') = 'b'", 2),
            ("FV(0.05, 10, -100) > 0", 1),
            ("PV(0.05, 10, -100) > 0", 1),
            ("SLN(1000, 100, 5) = 180", 1),
            ("StrReverse(S) = 'cba'", 1),
            ("Replace(S, 'a', 'z') = 'zbc'", 1),
            ("InStrRev(S, 'b') = 2", 1),
            ("DateAdd('d', 1, D) > #2025-01-01#", 1),
        ];

        foreach ((string criteria, int expectedId) in cases)
        {
            using FindCriteria? bound = FindCriteria.Bind(criteria, schema, findCtx, out ExpressionFailure? fail);
            Assert.True(bound is not null && fail is null, $"{fileName} FindFirst(\"{criteria}\"): {fail}");
            using TableCursor cursor = TableCursor.Open(cache, D, tf, pageCount, 0, out _)!;
            int matchedId = -1;
            for (MoveOutcome m = cursor.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
            {
                RowTest test = bound!.Test(cursor);
                Assert.True(test is RowTest.Match or RowTest.NoMatch, $"{fileName} FindFirst(\"{criteria}\"): {bound.LastFailure}");
                if (test == RowTest.Match)
                {
                    FieldResult idRes = cursor.Read(idCol);
                    Assert.True(idRes.Succeeded);
                    matchedId = (int)idRes.Value.Integer;
                    break;
                }
            }
            Assert.Equal(expectedId, matchedId);
        }

        // CDec('12.34') > 10 fails ACE 3077 ("Wrong number of arguments used with function in expression.").
        using (FindCriteria? badCdec = FindCriteria.Bind("CDec('12.34') > 10", schema, findCtx, out ExpressionFailure? cdecFail))
        {
            Assert.Null(badCdec);
            Assert.NotNull(cdecFail);
            Assert.False(cdecFail!.IsNotModelled);
            Assert.Equal(3077, cdecFail.Number);
            Assert.Equal(ExpressionMessages.WrongArgumentCount, cdecFail.Message);
        }

        // [Abs](-1) = 1 fails ACE 3072 ("Unknown function name").
        using (FindCriteria? badAbs = FindCriteria.Bind("[Abs](-1) = 1", schema, findCtx, out ExpressionFailure? absFail))
        {
            Assert.Null(badAbs);
            Assert.NotNull(absFail);
            Assert.False(absFail!.IsNotModelled);
            Assert.Equal(3072, absFail.Number);
            Assert.Equal(ExpressionMessages.UnknownFunction, absFail.Message);
        }

        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (FindFirst [Len]/VBA.Abs):
        // bracketed functions in FindFirst fail ACE 3072 ("Unknown function name").
        using (FindCriteria? badSin = FindCriteria.Bind("[Sin](0) = 0", schema, findCtx, out ExpressionFailure? sinBracketFail))
        {
            Assert.Null(badSin);
            Assert.NotNull(sinBracketFail);
            Assert.False(sinBracketFail!.IsNotModelled);
            Assert.Equal(3072, sinBracketFail.Number);
            Assert.Equal(ExpressionMessages.UnknownFunction, sinBracketFail.Message);
        }
    }

    [Theory]
    [InlineData("q108-p3.accdb")]
    [InlineData("q108-p3.mdb")]
    public void ValidationRule_functions_and_errors_match_r_q108_on_accdb_and_mdb(string fileName)
    {
        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1
        // calls 165..312 ACCDB & 709..856 MDB): TV1..TV7 rules + TV5 CDec([X]) > 0 -> 3320.
        byte[] bytes = ReadKeptSnapshot(fileName);
        (_, _, TableDefinition tv1) = OpenTable(bytes, "TV1");
        ColumnDescriptor xCol = tv1.Columns.Single(c => c.Name == "X");
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, GeneralLegacy, ExpressionUse.ValidationRule));

        // TV1: Sin([X]) >= 0 admits 0.5, rejects -0.5.
        using (IMutationRule? r1 = binder.BindFieldRule(tv1, xCol, "Sin([X]) >= 0", out string? na1))
        {
            Assert.NotNull(r1);
            Assert.Null(na1);
            Assert.Equal(RuleVerdict.Admit, r1!.Evaluate(new SingleDoubleCursor(tv1, xCol, 0.5)).Verdict);
            Assert.Equal(RuleVerdict.Reject, r1.Evaluate(new SingleDoubleCursor(tv1, xCol, -0.5)).Verdict);
        }

        // TV2: Round([X], 0) = [X] admits 2.0, rejects 2.5.
        using (IMutationRule? r2 = binder.BindFieldRule(tv1, xCol, "Round([X], 0) = [X]", out string? na2))
        {
            Assert.NotNull(r2);
            Assert.Null(na2);
            Assert.Equal(RuleVerdict.Admit, r2!.Evaluate(new SingleDoubleCursor(tv1, xCol, 2.0)).Verdict);
            Assert.Equal(RuleVerdict.Reject, r2.Evaluate(new SingleDoubleCursor(tv1, xCol, 2.5)).Verdict);
        }

        // TV3: bare Switch([X]>0, True, True, False) expands to [X] = (Switch(...)), rejecting BOTH 5 and -1!
        string expanded = ExpressionRuleBinder.ExpandFieldRule("Switch([X]>0, True, True, False)", "X", out FieldRuleForm form);
        Assert.Equal(FieldRuleForm.SingleImplied, form);
        Assert.Equal("[X] = (Switch([X]>0, True, True, False))", expanded);
        using (IMutationRule? r3 = binder.BindFieldRule(tv1, xCol, "Switch([X]>0, True, True, False)", out string? na3))
        {
            Assert.NotNull(r3);
            Assert.Null(na3);
            Assert.Equal(RuleVerdict.Reject, r3!.Evaluate(new SingleDoubleCursor(tv1, xCol, 5.0)).Verdict);
            Assert.Equal(RuleVerdict.Reject, r3.Evaluate(new SingleDoubleCursor(tv1, xCol, -1.0)).Verdict);
            Assert.Equal(RuleVerdict.Admit, r3.Evaluate(new SingleDoubleCursor(tv1, xCol, 0.0)).Verdict);
        }

        // TV4: Timer() >= 0 admits 1.0.
        using (IMutationRule? r4 = binder.BindFieldRule(tv1, xCol, "Timer() >= 0", out string? na4))
        {
            Assert.NotNull(r4);
            Assert.Null(na4);
            Assert.Equal(RuleVerdict.Admit, r4!.Evaluate(new SingleDoubleCursor(tv1, xCol, 1.0)).Verdict);
        }

        // TV5: CDec([X]) > 0 fails ACE 3320 ("Wrong number of arguments used with function in table-level validation expression.").
        var valCtx = new ExpressionContext(7177, TextCompareMode.Database, GeneralLegacy, ExpressionUse.ValidationRule);
        using (BoundExpression? cdecVal = BoundExpression.Compile("CDec([X]) > 0", new ExpressionSchema(tv1), valCtx, out ExpressionFailure? cdecFail))
        {
            Assert.Null(cdecVal);
            Assert.NotNull(cdecFail);
            Assert.False(cdecFail!.IsNotModelled);
            Assert.Equal(3320, cdecFail.Number);
            Assert.Equal("Wrong number of arguments used with function in table-level validation expression.", cdecFail.Message);
        }

        // TV6: Date() >= #2020-01-01# admits 1.0.
        using (IMutationRule? r6 = binder.BindFieldRule(tv1, xCol, "Date() >= #2020-01-01#", out string? na6))
        {
            Assert.NotNull(r6);
            Assert.Null(na6);
            Assert.Equal(RuleVerdict.Admit, r6!.Evaluate(new SingleDoubleCursor(tv1, xCol, 1.0)).Verdict);
        }

        // TV7: Now() > #2020-01-01# admits 1.0.
        using (IMutationRule? r7 = binder.BindFieldRule(tv1, xCol, "Now() > #2020-01-01#", out string? na7))
        {
            Assert.NotNull(r7);
            Assert.Null(na7);
            Assert.Equal(RuleVerdict.Admit, r7!.Evaluate(new SingleDoubleCursor(tv1, xCol, 1.0)).Verdict);
        }

        // Negative boundaries (Gate 4 Finding 5): 0-field bare Switch(True, 1) and 0-field Date() >= 0 stay NotModelled.FieldRuleForm.
        Assert.Equal("Switch(True, 1)", ExpressionRuleBinder.ExpandFieldRule("Switch(True, 1)", "X", out FieldRuleForm zeroSwitchForm));
        Assert.Equal(FieldRuleForm.Direct, zeroSwitchForm);
        using (IMutationRule? badSwitch = binder.BindFieldRule(tv1, xCol, "Switch(True, 1)", out string? naBadSwitch))
        {
            Assert.NotNull(badSwitch);
            Assert.Null(naBadSwitch);
            RuleResult resSwitch = badSwitch!.Evaluate(new SingleDoubleCursor(tv1, xCol, 1.0));
            Assert.Equal(RuleVerdict.NotModelled, resSwitch.Verdict);
            Assert.Contains("NotModelled.FieldRuleForm", resSwitch.Detail);
        }
        using (IMutationRule? badClock = binder.BindFieldRule(tv1, xCol, "Date() >= 0", out string? naBad))
        {
            Assert.NotNull(badClock);
            Assert.Null(naBad);
            RuleResult res = badClock!.Evaluate(new SingleDoubleCursor(tv1, xCol, 1.0));
            Assert.Equal(RuleVerdict.NotModelled, res.Verdict);
            Assert.Contains("NotModelled.FieldRuleForm", res.Detail);
        }
    }

    [Theory]
    [InlineData("q108-p3.accdb")]
    [InlineData("q108-p3.mdb")]
    public void DefaultValue_functions_match_r_q108_on_accdb_and_mdb(string fileName)
    {
        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1
        // calls 321..339 ACCDB & 865..883 MDB): TD.C1..C7 DefaultValue expressions.
        byte[] bytes = ReadKeptSnapshot(fileName);
        (_, _, TableDefinition td) = OpenTable(bytes, "TD");
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, GeneralLegacy, ExpressionUse.DefaultValue));

        (string ColName, string Expr, Action<NativeVariant> Check)[] cases =
        [
            ("C1", "=Sin(0)", v => { Assert.Equal((ushort)VarType.R8, v.Vt); Assert.Equal(0.0, v.Double); }),
            ("C2", "=Round(1.23, 1)", v => { Assert.Equal((ushort)VarType.Decimal, v.Vt); Assert.True(OwnedVariant.TryReadDecimal(v, out DecimalValue dv, out _)); Assert.Equal(1.2m, dv.ToDecimal()); }),
            ("C3", "=Date()", v => { Assert.Equal((ushort)VarType.Date, v.Vt); Assert.True(v.Double >= 43831.0); }),
            ("C4", "=Now()", v => { Assert.Equal((ushort)VarType.Date, v.Vt); Assert.True(v.Double >= 43831.0); }),
            ("C5", "=Time()", v => { Assert.Equal((ushort)VarType.Date, v.Vt); Assert.InRange(v.Double, 0.0, 1.0); }),
            ("C6", "=Timer()", v => { Assert.Equal((ushort)VarType.R4, v.Vt); float secs = BitConverter.UInt32BitsToSingle((uint)v.Int64); Assert.InRange(secs, 0f, 86400f); }),
            ("C7", "=Switch(True, 7)", v => { Assert.Equal((ushort)VarType.I4, v.Vt); Assert.Equal(7, (int)v.Int64); }),
        ];

        foreach ((string colName, string expr, Action<NativeVariant> check) in cases)
        {
            ColumnDescriptor col = td.Columns.Single(c => c.Name == colName);
            string stripped = expr.StartsWith('=') ? expr[1..] : expr;
            using IFieldDefault? def = binder.BindDefault(td, col, stripped, out string? notAdmitted);
            Assert.True(def is not null && notAdmitted is null, $"{fileName} {colName} DefaultValue '{expr}': {notAdmitted}");
            Assert.True(def!.Sample(out NativeVariant val, out string? evalErr), $"{fileName} {colName} eval: {evalErr}");
            check(val);
        }
    }

    [Fact]
    public void Calculated_column_functions_and_3859_refusals_match_r_q108_on_accdb()
    {
        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1
        // calls 345..392 ACCDB): TC calculated columns C_Sin, C_Round, C_Choose, C_IIf admitted;
        // C_Switch, C_DateAdd, C_Replace, C_Timer, C_Now, C_Date fail ACE 3859.
        byte[] bytes = ReadKeptSnapshot("q108-p3.accdb");
        (PageCache cache, ulong pageCount, TableDefinition tc) = OpenTable(bytes, "TC");
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, GeneralLegacy, ExpressionUse.ValidationRule));

        (string ColName, string Expr)[] admitted =
        [
            ("C_Sin", "Sin([X])"),
            ("C_Round", "Round([X], 1)"),
            ("C_Choose", "Choose([ID], 'A', 'B')"),
            ("C_IIf", "IIf([X]>0, [X], 0)"),
        ];

        using TableCursor cursor = TableCursor.Open(cache, D, tc, pageCount, 0, out _)!;
        Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst()); // Row 1: ID=1, X=1.54

        foreach ((string colName, string expr) in admitted)
        {
            ColumnDescriptor col = tc.Columns.Single(c => c.Name == colName);
            using ICalculatedExpression? calc = binder.BindCalculated(tc, col, expr, admissionOnly: false, out CalculatedBindStatus status, out string? detail);
            Assert.Equal(CalculatedBindStatus.Admitted, status);
            Assert.NotNull(calc);
            Assert.Null(detail);
            Assert.True(calc!.TryEvaluate(cursor, out NativeVariant val, out int? aceErr, out string? notModelled), $"{colName}: ace={aceErr}, nm={notModelled}");
            switch (colName)
            {
                case "C_Sin":
                    Assert.Equal((ushort)VarType.R8, val.Vt);
                    Assert.Equal(Math.Sin(1.54), val.Double, precision: 14);
                    break;
                case "C_Round":
                    Assert.Equal((ushort)VarType.R8, val.Vt);
                    Assert.Equal(1.5, val.Double);
                    break;
                case "C_Choose":
                    Assert.Equal((ushort)VarType.Bstr, val.Vt);
                    Assert.Equal("A", new string(Bstrs.Chars(val.Pointer)));
                    break;
                case "C_IIf":
                    Assert.Equal((ushort)VarType.R8, val.Vt);
                    Assert.Equal(1.54, val.Double);
                    break;
            }
        }

        ColumnDescriptor dummyCol = tc.Columns.Single(c => c.Name == "C_Sin");
        string[] disallowed3859 =
        [
            "Switch([ID]=1, 'A', True, 'B')",
            "DateAdd('d', 1, [D])",
            "Replace([S], 'a', 'z')",
            "Timer()",
            "Now()",
            "Date()",
        ];
        foreach (string expr in disallowed3859)
        {
            using ICalculatedExpression? calc = binder.BindCalculated(tc, dummyCol, expr, admissionOnly: true, out CalculatedBindStatus status, out string? detail);
            Assert.Null(calc);
            Assert.Equal(CalculatedBindStatus.Disallowed, status);
            Assert.Contains("cannot be used in a calculated column", detail);
        }
    }

    private sealed class SingleDoubleCursor(TableDefinition table, ColumnDescriptor column, double value) : IRecordCursor
    {
        public TableDefinition Table => table;
        public bool Bof => false;
        public bool Eof => false;
        public bool NoMatch => false;
        public long RecordCount => 1;
        public MoveOutcome MoveFirst() => MoveOutcome.NotSupported;
        public MoveOutcome MoveLast() => MoveOutcome.NotSupported;
        public MoveOutcome MoveNext() => MoveOutcome.NotSupported;
        public MoveOutcome MovePrevious() => MoveOutcome.NotSupported;
        public MoveOutcome Move(long rows) => MoveOutcome.NotSupported;
        public byte[]? GetBookmark(out CursorFailure? failure) { failure = CursorFailure.NotObserved; return null; }
        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => CursorFailure.NotObserved;
        public FieldResult Read(ColumnDescriptor c) =>
            c.Ordinal == column.Ordinal
                ? FieldResult.Of(new NativeValue(NativeKind.Double) { Bits = BitConverter.DoubleToUInt64Bits(value) })
                : FieldResult.Of(new NativeValue(NativeKind.Null));
        public TextFieldRead ReadText(ColumnDescriptor c) => new(Read(c));
        public void Dispose() { }
    }
}
