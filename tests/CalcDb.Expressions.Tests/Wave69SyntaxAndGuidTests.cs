using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

public sealed unsafe class Wave69SyntaxAndGuidTests
{
    private static readonly ExpressionContext Ctx =
        new(7177, TextCompareMode.Database, new DatabaseCollation(SortDescriptors.General, "1033/1"));

    private static ColumnDescriptor Col(string name, int phys, int fixedOffset) => new()
    {
        Name = name,
        TypeCode = NativeTypes.Long,
        PhysicalNumber = phys,
        VariableIndex = 0,
        ColumnId = phys,
        TypeInfo = 0,
        Flags = 1,
        ExtendedFlags = 0,
        FixedOffset = fixedOffset,
        Length = 4,
        IsFixed = true,
    };

    private static TableDefinition TableWithBracketedKeywordColumns() => new()
    {
        FirstPage = 2,
        Segments = [],
        RowCount = 0,
        TableType = 0x4E,
        MaxColumns = 3,
        VariableColumns = 0,
        ColumnCount = 3,
        LogicalIndexCount = 0,
        RealIndexCount = 0,
        OwnedMap = default,
        FreeMap = default,
        Columns =
        [
            Col("Select", 0, 0),
            Col("Exists", 1, 4),
            Col("ALike", 2, 8),
        ],
    };

    private sealed class ArrayRow(params NativeVariant[] values) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => values[slot];
    }

    private sealed class TestSchema(TableDefinition table) : ExpressionSchema(table)
    {
        private readonly IReadOnlyList<ColumnDescriptor> _columns = table.Columns;

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Name && node.Text is { } name)
            {
                for (int i = 0; i < _columns.Count; i++)
                {
                    if (string.Equals(_columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return new SlotBinding(i, VarType.I4, StaticType.Value, OperandOrigin.Field);
                    }
                }
            }
            return null;
        }
    }

    [Theory]
    [InlineData("[Select]")]
    [InlineData("[Exists]")]
    [InlineData("[ALike]")]
    [InlineData("`Select`")]
    [InlineData("[Select] = 1")]
    [InlineData("([Select])")]
    [InlineData("1 IN ([Select])")]
    [InlineData("[Exists] > 0")]
    [InlineData("1 = [ALike]")]
    [InlineData("[Select] = [Exists]")]
    public void Bracketed_or_backticked_keyword_identifiers_parse_and_bind_as_names(string expr)
    {
        // BUG-SMP-102: bracketed/backticked [Select], [Exists], [ALike] must not be classified as subquery/ALIKE keywords.
        using ExpressionSyntax syn = ExpressionSyntax.Parse(expr);
        Assert.NotNull(syn.Root);
        var schema = new TestSchema(TableWithBracketedKeywordColumns());
        using BoundExpression? bound = BoundExpression.Bind(syn.Root!, schema, Ctx, out ExpressionFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(bound);

        var row = new ArrayRow(
            new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 },
            new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 },
            new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 });
        Assert.True(bound!.Evaluate(row), bound.LastFailure?.ToString());
    }

    [Theory]
    [InlineData("Select", "NotModelled.Subquery")]
    [InlineData("Exists", "NotModelled.Subquery")]
    [InlineData("Exists (1)", "NotModelled.Subquery")]
    [InlineData("1 ALike 'a'", "NotModelled.Alike")]
    public void Unbracketed_subquery_and_alike_keywords_remain_refused(string expr, string expectedNotModelled)
    {
        using ExpressionSyntax syn = ExpressionSyntax.Parse(expr);
        Assert.NotNull(syn.Failure);
        Assert.Equal(expectedNotModelled, syn.Failure!.NotModelled);
    }

    [Fact]
    public void ValueIsGuid_tracks_runtime_guid_tag_through_conditionals_and_rejects_quoted_guid_text()
    {
        // BUG-REV-089: runtime ValueIsGuid tracks true {guid {...}} literals through IIf/Switch/Choose/CVar
        // without corrupting wrapped expressions or falsely admitting quoted '{guid {...}}' strings.
        var schema = new ExpressionSchema(TableWithBracketedKeywordColumns());
        var row = new ArrayRow();

        static (bool Ok, bool IsGuid, VarType Vt, string? Str) EvalExpr(string expr, ExpressionSchema s, IExpressionRow r)
        {
            using ExpressionSyntax syn = ExpressionSyntax.Parse(expr);
            using BoundExpression? b = BoundExpression.Bind(syn.Root!, s, Ctx, out ExpressionFailure? f);
            Assert.Null(f);
            bool ok = b!.Evaluate(r);
            string? str = ok && b.Value.Vt == (ushort)VarType.Bstr ? Bstrs.Chars(b.Value.Pointer).ToString() : null;
            return (ok, b.ValueIsGuid, (VarType)b.Value.Vt, str);
        }

        var direct = EvalExpr("{guid {11111111-2222-3333-4444-555555555555}}", schema, row);
        Assert.True(direct.Ok);
        Assert.True(direct.IsGuid);

        var iifTrue = EvalExpr("IIf(True, {guid {11111111-2222-3333-4444-555555555555}}, Null)", schema, row);
        Assert.True(iifTrue.Ok);
        Assert.True(iifTrue.IsGuid);

        var iifMixedBranch = EvalExpr("IIf(False, {guid {11111111-2222-3333-4444-555555555555}}, '{guid {11111111-2222-3333-4444-555555555555}}')", schema, row);
        Assert.True(iifMixedBranch.Ok);
        Assert.False(iifMixedBranch.IsGuid);

        var sw = EvalExpr("Switch(False, 1, True, {guid {11111111-2222-3333-4444-555555555555}})", schema, row);
        Assert.True(sw.Ok);
        Assert.True(sw.IsGuid);

        var ch = EvalExpr("Choose(2, '{guid {11111111-2222-3333-4444-555555555555}}', {guid {11111111-2222-3333-4444-555555555555}})", schema, row);
        Assert.True(ch.Ok);
        Assert.True(ch.IsGuid);

        var chText = EvalExpr("Choose(1, '{guid {11111111-2222-3333-4444-555555555555}}', {guid {11111111-2222-3333-4444-555555555555}})", schema, row);
        Assert.True(chText.Ok);
        Assert.False(chText.IsGuid);

        var cvar = EvalExpr("CVar({guid {11111111-2222-3333-4444-555555555555}})", schema, row);
        Assert.True(cvar.Ok);
        Assert.True(cvar.IsGuid);

        var quoted = EvalExpr("'{guid {11111111-2222-3333-4444-555555555555}}'", schema, row);
        Assert.True(quoted.Ok);
        Assert.False(quoted.IsGuid);
    }
}
