using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;
using CalcDb.Foundation;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 84 ACE 16 expression parity tests (<c>W-05/W-06/R-EXPR-1</c>):
/// <list type="bullet">
///   <item>Bare boolean literal field <c>ValidationRule</c> (<c>"True"</c>, <c>"False"</c>) on LONG columns
///     (<c>evidence/r-expr-1/mut-validation-rules</c> <c>0c02b9534a.a1</c> #135..#165,
///     <c>evidence/r-fix-expr-sql/validation-rule-literals</c> <c>e7c3545cec.a1</c> Vr6/Vr7).</item>
///   <item>Undeclared parameter equality against numeric literals (<c>[u] = 0</c>)
///     (<c>evidence/r-expr-1/b-floating-fidelity</c> <c>b3769829ab.a1</c> #95..#155).</item>
/// </list>
/// </summary>
public sealed class Wave84ExprAceParityTests
{
    private const string PlainAccdbSha = "5bd002eaf9f69ab1719d0ebf7e263e6853327f1c42c82f906966dca4854cb0f1"; // r-q37-plain-accdb.accdb

    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033) : PortableTextCollation.For(1033));

    [Theory]
    [InlineData("True", -1, RuleVerdict.Admit)]
    [InlineData("True", null, RuleVerdict.Admit)]
    [InlineData("True", 5, RuleVerdict.Reject)]
    [InlineData("True", 0, RuleVerdict.Reject)]
    [InlineData("True", 2, RuleVerdict.Reject)]
    [InlineData("False", 0, RuleVerdict.Admit)]
    [InlineData("False", null, RuleVerdict.Admit)]
    [InlineData("False", 5, RuleVerdict.Reject)]
    [InlineData("False", -1, RuleVerdict.Reject)]
    [InlineData("False", 2, RuleVerdict.Reject)]
    public void Bare_boolean_field_validation_rule_on_long_column_compares_numerically(string ruleText, int? value, RuleVerdict expected)
    {
        // evidence/r-expr-1/mut-validation-rules (0c02b9534a.a1 #135..#165) and
        // evidence/r-fix-expr-sql/validation-rule-literals (e7c3545cec.a1 Vr6/Vr7).
        (TableDefinition table, ExpressionContext ctx) = LoadTable(PlainAccdbSha, FormatDescriptor.Jet4Family, "T");
        ColumnDescriptor colV = table.Columns.First(c => string.Equals(c.Name, "V", StringComparison.OrdinalIgnoreCase));
        var binder = new ExpressionRuleBinder(ctx);
        using IMutationRule? rule = binder.BindFieldRule(table, colV, ruleText, out string? notAdmitted);
        Assert.Null(notAdmitted);
        Assert.NotNull(rule);

        NativeValue nv = value.HasValue
            ? new NativeValue(NativeKind.Long) { Integer = value.Value, Bits = (uint)value.Value }
            : new NativeValue(NativeKind.Null);
        RuleResult verdict = rule!.Evaluate(new SingleFieldCursor(table, colV, nv));
        Assert.Equal(expected, verdict.Verdict);
    }

    [Theory]
    [InlineData("-0", (short)-1)]
    [InlineData("0", (short)-1)]
    [InlineData("4.94065645841247E-324", (short)0)]
    [InlineData("1.401298E-45", (short)0)]
    [InlineData("1", (short)0)]
    public unsafe void Undeclared_parameter_equal_numeric_literal_parses_bstr_via_cdbl(string rawParam, short expected)
    {
        // evidence/r-expr-1/b-floating-fidelity (b3769829ab.a1 #95..#155): SELECT [u] = 0 AS z FROM One.
        var schema = new SingleParamSchema("u", isDeclared: false, declaredType: VarType.Empty);
        using BoundExpression? expr = BoundExpression.Compile("[u] = 0", schema, QueryContext, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(expr);

        using OwnedVariant bstr = OwnedVariant.FromText(rawParam);
        Assert.True(expr!.Evaluate(new SingleSlotRow(*bstr.Pointer)), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I2, expr.Value.Vt);
        Assert.Equal(expected, (short)expr.Value.Int64);
    }

    [Theory]
    [InlineData("nan")]
    [InlineData("inf")]
    [InlineData("-inf")]
    public unsafe void Undeclared_parameter_equal_numeric_literal_fails_3464_on_non_numeric_text(string rawParam)
    {
        // evidence/r-expr-1/b-floating-fidelity (b3769829ab.a1 #115, #125, #135): "nan"/"inf"/"-inf" -> 3464.
        var schema = new SingleParamSchema("u", isDeclared: false, declaredType: VarType.Empty);
        using BoundExpression? expr = BoundExpression.Compile("[u] = 0", schema, QueryContext, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(expr);

        using OwnedVariant bstr = OwnedVariant.FromText(rawParam);
        Assert.False(expr!.Evaluate(new SingleSlotRow(*bstr.Pointer)));
        Assert.NotNull(expr.LastFailure);
        Assert.False(expr.LastFailure!.IsNotModelled);
        Assert.Equal(3464, expr.LastFailure.Number);
    }

    [Fact]
    public unsafe void Declared_text_parameter_equal_numeric_literal_still_fails_3464_even_for_numeric_text()
    {
        // Guardrail: declared Text parameter [pt] = 0 must NOT adopt undeclared-parameter CDbl parsing.
        var schema = new SingleParamSchema("pt", isDeclared: true, declaredType: VarType.Bstr);
        using BoundExpression? expr = BoundExpression.Compile("[pt] = 0", schema, QueryContext, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(expr);

        using OwnedVariant bstr = OwnedVariant.FromText("0");
        Assert.False(expr!.Evaluate(new SingleSlotRow(*bstr.Pointer)));
        Assert.NotNull(expr.LastFailure);
        Assert.False(expr.LastFailure!.IsNotModelled);
        Assert.Equal(3464, expr.LastFailure.Number);
    }

    [Fact]
    public unsafe void Undeclared_parameter_equal_numeric_literal_refuses_overflow_by_name()
    {
        // Gate 4 guardrail: overflow ("1E999") in [u] = 0 has no retained record and stays NotModelled.ParameterComparison.
        var schema = new SingleParamSchema("u", isDeclared: false, declaredType: VarType.Empty);
        using BoundExpression? expr = BoundExpression.Compile("[u] = 0", schema, QueryContext, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(expr);

        using OwnedVariant bstr = OwnedVariant.FromText("1E999");
        Assert.False(expr!.Evaluate(new SingleSlotRow(*bstr.Pointer)));
        Assert.True(expr.LastFailure?.IsNotModelled);
        Assert.Equal("NotModelled.ParameterComparison", expr.LastFailure?.NotModelled);
    }

    [Fact]
    public void InStr_interior_bom_stays_refused_as_variable_length_collation()
    {
        // Gate 4 guardrail: only leading BOM at index 0 is recorded (InStr("\uFEFFbom", "b") = 1); interior BOM stays refused.
        if (QueryContext.TextOrder is null)
        {
            return;
        }
        var schema = new SingleParamSchema("_unused", isDeclared: false, declaredType: VarType.Empty);
        using BoundExpression? expr = BoundExpression.Compile("InStr('x\uFEFFbom', 'b')", schema, QueryContext, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.False(expr!.Evaluate(new SingleSlotRow(default)));
        Assert.True(expr.LastFailure?.IsNotModelled);
        Assert.Equal("NotModelled.InStrVariableLengthCollation", expr.LastFailure?.NotModelled);
    }

    private static (TableDefinition Table, ExpressionContext Context) LoadTable(string fixtureSha, FormatDescriptor d, string tableName)
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        byte[] file = ArtifactStore.ForRepository(root).ReadAll(fixtureSha);
        var image = new ImagePageSource(file, d.PageSize);
        var cache = new PageCache(image, 1, d.PageSize, 256);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, d, image.PageCount, out _)!;
        CatalogEntry entry = catalog.LocalTables(d).First(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition table = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p =>
            {
                using PagePin pin = cache.Pin(p).Pin!;
                return pin.Bytes.ToArray();
            }, d, 8, out _)!,
            (uint)entry.Id,
            d,
            out _)!;
        DatabaseHeader header = DatabaseHeader.Decode(file.AsSpan(0, d.PageSize), d);
        var ctx = new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(header.SortOrder), ExpressionUse.Query);
        return (table, ctx);
    }

    private sealed class SingleFieldCursor(TableDefinition table, ColumnDescriptor column, NativeValue value) : IRecordCursor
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
        public FieldResult Read(ColumnDescriptor c) => c.Ordinal == column.Ordinal ? FieldResult.Of(value) : FieldResult.Of(new NativeValue(NativeKind.Null));
        public TextFieldRead ReadText(ColumnDescriptor c)
        {
            if (c.Ordinal == column.Ordinal && value.Kind == NativeKind.Text)
            {
                string text = value.Text ?? "";
                return new TextFieldRead(MemoryMarshal.AsBytes(text.AsSpan()), new TextShape(text.Length, Compressed: false, Failure: null));
            }
            return new TextFieldRead(Read(c));
        }
        public void Dispose() { }
    }

    private sealed class SingleParamSchema(string name, bool isDeclared, VarType declaredType) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node is { Kind: SyntaxKind.Name, Text: { } text } && text.Equals(name, StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, declaredType, StaticType.Value, OperandOrigin.Parameter, IsDeclaredParameter: isDeclared)
                : null;
    }

    private sealed class SingleSlotRow(NativeVariant value) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => slot == 0 ? value : default;
    }
}
