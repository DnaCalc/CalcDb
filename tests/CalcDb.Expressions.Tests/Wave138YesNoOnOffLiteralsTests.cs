using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 138 Track 2 expression tests for <c>BUG-HRV-111</c> (<c>R-EXPR-1</c>, <c>R-CURSOR-1</c>):
/// Jet/Access boolean literal keywords <c>Yes</c>, <c>No</c>, <c>On</c>, and <c>Off</c> alongside
/// <c>True</c> and <c>False</c>, column-shadowing resolution (<c>Yes</c>/<c>No</c> literals vs
/// bracketed <c>[Yes]</c>/<c>[No]</c> and qualified <c>T.Yes</c>/<c>T.On</c> names), and
/// <see cref="FindCriteria"/> predicates backed by
/// <c>evidence/r-q82-ready-gate/yes-no-on-off-boolean-literals-accdb</c> (<c>ffb0ab8a4c.a1</c>).
/// </summary>
public sealed class Wave138YesNoOnOffLiteralsTests
{
    private static ExpressionContext QueryContext() => new(
        1033u,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033u) : PortableTextCollation.For(1033u));

    private static ExpressionContext FindContext() => new(
        1033u,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Find,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033u) : PortableTextCollation.For(1033u));

    private static ColumnDescriptor MakeCol(string name, int ordinal, byte typeCode, int length, bool isFixed, int fixedOffset = 0, int varIdx = 0) => new()
    {
        Ordinal = ordinal,
        Name = name,
        TypeCode = typeCode,
        PhysicalNumber = ordinal,
        VariableIndex = varIdx,
        ColumnId = ordinal,
        TypeInfo = 0,
        Flags = (byte)(isFixed ? 1 : 0),
        ExtendedFlags = 0,
        FixedOffset = fixedOffset,
        Length = length,
        IsFixed = isFixed,
    };

    private static TableDefinition MakeTable(params ColumnDescriptor[] columns) => new()
    {
        FirstPage = 2,
        Segments = [],
        RowCount = 0,
        TableType = 0x4E,
        MaxColumns = columns.Length,
        VariableColumns = columns.Count(static c => !c.IsFixed),
        ColumnCount = columns.Length,
        LogicalIndexCount = 0,
        RealIndexCount = 0,
        OwnedMap = default,
        FreeMap = default,
        Columns = columns,
    };

    [Theory]
    [InlineData("Yes", (short)-1)]
    [InlineData("yes", (short)-1)]
    [InlineData("YES", (short)-1)]
    [InlineData("No", (short)0)]
    [InlineData("no", (short)0)]
    [InlineData("NO", (short)0)]
    [InlineData("On", (short)-1)]
    [InlineData("on", (short)-1)]
    [InlineData("ON", (short)-1)]
    [InlineData("Off", (short)0)]
    [InlineData("off", (short)0)]
    [InlineData("OFF", (short)0)]
    [InlineData("True", (short)-1)]
    [InlineData("False", (short)0)]
    public void Unbracketed_boolean_literal_keywords_parse_and_evaluate_as_VT_I2(string literal, short expected)
    {
        // evidence/r-q82-ready-gate/yes-no-on-off-boolean-literals-accdb (ffb0ab8a4c.a1 call 29, 31):
        // Yes/On/True evaluate to VT_I2 -1; No/Off/False evaluate to VT_I2 0.
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(literal);
        Assert.Null(syntax.Failure);
        Assert.NotNull(syntax.Root);
        Assert.Equal(SyntaxKind.Literal, syntax.Root!.Kind);
        Assert.Equal(LiteralKind.Boolean, syntax.Root.Literal);
        Assert.Equal((ushort)VarType.I2, syntax.Root.Value.Vt);
        Assert.Equal(expected, (short)syntax.Root.Value.Int64);

        TableDefinition table = MakeTable(MakeCol("ID", 0, NativeTypes.Long, 4, true, 0));
        using BoundExpression? bound = BoundExpression.Compile(literal, new ExpressionSchema(table), QueryContext(), out ExpressionFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(bound);
        Assert.Equal(StaticType.Boolean, bound!.Type);
        Assert.True(bound.Evaluate(EmptyRow.Instance), bound.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I2, bound.Value.Vt);
        Assert.Equal(expected, (short)bound.Value.Int64);
    }

    [Theory]
    [InlineData("[Yes]", "Yes", true)]
    [InlineData("[No]", "No", true)]
    [InlineData("[On]", "On", true)]
    [InlineData("[Off]", "Off", true)]
    [InlineData("`Yes`", "Yes", true)]
    [InlineData("`On`", "On", true)]
    [InlineData("Shadow.Yes", "Shadow.Yes", false)]
    [InlineData("Shadow.No", "Shadow.No", false)]
    [InlineData("Shadow.On", "Shadow.On", false)]
    [InlineData("Shadow.Off", "Shadow.Off", false)]
    [InlineData("[Shadow].[Yes]", "Shadow.Yes", true)]
    [InlineData("[Shadow].On", "Shadow.On", false)]
    public void Bracketed_backticked_and_qualified_boolean_words_parse_as_names(string text, string expectedName, bool expectedBracketed)
    {
        // evidence/r-q82-ready-gate/yes-no-on-off-boolean-literals-accdb (ffb0ab8a4c.a1 call 35, 37):
        // bracketed [Yes]/[No] and qualified T.Yes/T.On remain SyntaxKind.Name, not boolean literals.
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(text);
        Assert.Null(syntax.Failure);
        Assert.NotNull(syntax.Root);
        Assert.Equal(SyntaxKind.Name, syntax.Root!.Kind);
        Assert.Equal(expectedName, syntax.Root.Text);
        Assert.Equal(expectedBracketed, syntax.Root.Bracketed);
    }

    [Fact]
    public void Unbracketed_Yes_No_win_over_same_named_columns_while_bracketed_resolve_to_columns()
    {
        // evidence/r-q82-ready-gate/yes-no-on-off-boolean-literals-accdb (ffb0ab8a4c.a1 call 35, 37):
        // Shadow(ID LONG, [Yes] LONG, [No] LONG) row (1, 10, 20):
        // Yes -> VT_I2 -1, No -> VT_I2 0, [Yes] -> VT_I4 10, [No] -> VT_I4 20.
        TableDefinition shadow = MakeTable(
            MakeCol("ID", 0, NativeTypes.Long, 4, true, 0),
            MakeCol("Yes", 1, NativeTypes.Long, 4, true, 4),
            MakeCol("No", 2, NativeTypes.Long, 4, true, 8));
        var schema = new ExpressionSchema(shadow);
        var cursor = new DictionaryCursor(shadow, new Dictionary<int, NativeValue>
        {
            [0] = new(NativeKind.Long) { Integer = 1, Bits = 1 },
            [1] = new(NativeKind.Long) { Integer = 10, Bits = 10 },
            [2] = new(NativeKind.Long) { Integer = 20, Bits = 20 },
        });
        var row = new SingleRow(cursor);

        using (BoundExpression yesLit = BoundExpression.Compile("Yes", schema, QueryContext(), out ExpressionFailure? f1)!)
        {
            Assert.Null(f1);
            Assert.Empty(yesLit.Fields);
            Assert.True(yesLit.Evaluate(row));
            Assert.Equal((ushort)VarType.I2, yesLit.Value.Vt);
            Assert.Equal((short)-1, (short)yesLit.Value.Int64);
        }

        using (BoundExpression noLit = BoundExpression.Compile("No", schema, QueryContext(), out ExpressionFailure? f2)!)
        {
            Assert.Null(f2);
            Assert.Empty(noLit.Fields);
            Assert.True(noLit.Evaluate(row));
            Assert.Equal((ushort)VarType.I2, noLit.Value.Vt);
            Assert.Equal((short)0, (short)noLit.Value.Int64);
        }

        using (BoundExpression yesCol = BoundExpression.Compile("[Yes]", schema, QueryContext(), out ExpressionFailure? f3)!)
        {
            Assert.Null(f3);
            Assert.Single(yesCol.Fields);
            Assert.True(yesCol.Evaluate(row));
            Assert.Equal((ushort)VarType.I4, yesCol.Value.Vt);
            Assert.Equal(10, (int)yesCol.Value.Int64);
        }

        using (BoundExpression noCol = BoundExpression.Compile("[No]", schema, QueryContext(), out ExpressionFailure? f4)!)
        {
            Assert.Null(f4);
            Assert.Single(noCol.Fields);
            Assert.True(noCol.Evaluate(row));
            Assert.Equal((ushort)VarType.I4, noCol.Value.Vt);
            Assert.Equal(20, (int)noCol.Value.Int64);
        }
    }

    [Fact]
    public void FindCriteria_accepts_Discontinued_compared_to_No_Yes_Off_On()
    {
        // evidence/r-q82-ready-gate/yes-no-on-off-boolean-literals-accdb (ffb0ab8a4c.a1 calls 45-60):
        // Products rows: (1, 'Chai', False), (2, 'Chang', True), (3, 'Aniseed Syrup', False).
        // FindFirst("Discontinued = No") -> ProductID 1; "Discontinued = Yes" -> 2;
        // "Discontinued = Off" -> 1; "Discontinued = On" -> 2.
        TableDefinition products = MakeTable(
            MakeCol("ProductID", 0, NativeTypes.Long, 4, true, 0),
            MakeCol("ProductName", 1, NativeTypes.Text, 80, false, 0, 0),
            MakeCol("Discontinued", 2, NativeTypes.Boolean, 1, true, 4));
        var schema = new ExpressionSchema(products);

        DictionaryCursor[] rows =
        [
            new(products, new Dictionary<int, NativeValue>
            {
                [0] = new(NativeKind.Long) { Integer = 1, Bits = 1 },
                [1] = new(NativeKind.Text) { Text = "Chai" },
                [2] = new(NativeKind.Boolean) { Boolean = false },
            }),
            new(products, new Dictionary<int, NativeValue>
            {
                [0] = new(NativeKind.Long) { Integer = 2, Bits = 2 },
                [1] = new(NativeKind.Text) { Text = "Chang" },
                [2] = new(NativeKind.Boolean) { Boolean = true },
            }),
            new(products, new Dictionary<int, NativeValue>
            {
                [0] = new(NativeKind.Long) { Integer = 3, Bits = 3 },
                [1] = new(NativeKind.Text) { Text = "Aniseed Syrup" },
                [2] = new(NativeKind.Boolean) { Boolean = false },
            }),
        ];

        (string Criteria, int ExpectedFirstId, bool ExpectedDiscontinued)[] cases =
        [
            ("Discontinued = No", 1, false),
            ("Discontinued = Yes", 2, true),
            ("Discontinued = Off", 1, false),
            ("Discontinued = On", 2, true),
        ];

        foreach ((string criteriaText, int expectedFirstId, bool expectedDiscontinued) in cases)
        {
            using FindCriteria? criteria = FindCriteria.Bind(criteriaText, schema, FindContext(), out ExpressionFailure? fail);
            Assert.Null(fail);
            Assert.NotNull(criteria);

            DictionaryCursor? firstMatch = rows.FirstOrDefault(r => criteria!.Test(r) == RowTest.Match);
            Assert.NotNull(firstMatch);
            Assert.Equal(expectedFirstId, firstMatch!.Read(products.Columns[0]).Value.Integer);
            Assert.Equal(expectedDiscontinued, firstMatch.Read(products.Columns[2]).Value.Boolean);
        }
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SingleRow(IRecordCursor cursor) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? cursor : null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class DictionaryCursor(TableDefinition table, Dictionary<int, NativeValue> values) : IRecordCursor
    {
        public TableDefinition Table => table;
        public bool HasCurrent => true;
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
        public FieldResult Read(ColumnDescriptor column) =>
            values.TryGetValue(column.Ordinal, out NativeValue v) ? new(v, null) : new(NativeValue.Null, null);
        public TextFieldRead ReadText(ColumnDescriptor column) => new(Read(column));
        public void Dispose() { }
    }
}
