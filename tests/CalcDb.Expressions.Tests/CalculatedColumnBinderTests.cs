using System.Runtime.InteropServices;

using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Calculated-column expression admission and evaluation tests over <see cref="ExpressionRuleBinder.BindCalculated"/>
/// (evidence/r-q59-ready-gate/calc-field-expression-accdb, r-q-fmt-sort/calc-types-accdb, calc-dependency-accdb,
/// r-q2-fmt-sort/calc-magnitudes-accdb, calc-recompute-accdb, calc-text-date-accdb, r-cplx-rebuild/calc-admission).
/// </summary>
public sealed class CalculatedColumnBinderTests
{
    private static readonly ExpressionContext Context = new(
        7177,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
        ExpressionUse.Query);

    private static (TableDefinition Table, ColumnDescriptor A, ColumnDescriptor B, ColumnDescriptor CalcText, ColumnDescriptor CalcLong, ColumnDescriptor CalcOther) BuildTable()
    {
        var cols = new ColumnDescriptor[]
        {
            new() { Ordinal = 0, Name = "ID", TypeCode = NativeTypes.Long, PhysicalNumber = 0, VariableIndex = 0, ColumnId = 0, TypeInfo = 0, Flags = 0x03, ExtendedFlags = 0, FixedOffset = 0, IsFixed = true, Length = 4 },
            new() { Ordinal = 1, Name = "A", TypeCode = NativeTypes.Long, PhysicalNumber = 1, VariableIndex = 0, ColumnId = 1, TypeInfo = 0, Flags = 0x03, ExtendedFlags = 0, FixedOffset = 4, IsFixed = true, Length = 4 },
            new() { Ordinal = 2, Name = "B", TypeCode = NativeTypes.Text, PhysicalNumber = 2, VariableIndex = 0, ColumnId = 2, TypeInfo = 0, Flags = 0x02, ExtendedFlags = 0, FixedOffset = 0, IsFixed = false, Length = 40 },
            new() { Ordinal = 3, Name = "C", TypeCode = NativeTypes.Text, PhysicalNumber = 3, VariableIndex = 1, ColumnId = 3, TypeInfo = 0, Flags = 0x02, ExtendedFlags = 0xC0, FixedOffset = 0, IsFixed = false, Length = 509, CalculatedResultType = NativeTypes.Text },
            new() { Ordinal = 4, Name = "D", TypeCode = NativeTypes.Long, PhysicalNumber = 4, VariableIndex = 2, ColumnId = 4, TypeInfo = 0, Flags = 0x02, ExtendedFlags = 0xC0, FixedOffset = 0, IsFixed = false, Length = 39, CalculatedResultType = NativeTypes.Long },
            new() { Ordinal = 5, Name = "Dt", TypeCode = NativeTypes.DateTime, PhysicalNumber = 5, VariableIndex = 3, ColumnId = 5, TypeInfo = 0, Flags = 0x03, ExtendedFlags = 0, FixedOffset = 8, IsFixed = true, Length = 8 },
        };
        var table = new TableDefinition
        {
            FirstPage = 42,
            Segments = [],
            RowCount = 0,
            TableType = 0x4E,
            MaxColumns = cols.Length,
            VariableColumns = 3,
            ColumnCount = cols.Length,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = default,
            FreeMap = default,
            Columns = cols,
        };
        return (table, cols[1], cols[2], cols[3], cols[4], cols[5]);
    }

    [Theory]
    [InlineData("[B] & '-' & [A]")]
    [InlineData("[A] * 1000")]
    [InlineData("[A] * 100000000000000")]
    [InlineData("[A] > 3")]
    [InlineData("[A] / 3")]
    [InlineData("String(300, 'm')")]
    [InlineData("UCase([B])")]
    [InlineData("Left([B], 1)")]
    [InlineData("[Dt] + 1")]
    [InlineData("#1/1/2000# + [A]")]
    [InlineData("DateSerial(2000, 1, [A])")]
    [InlineData("[A] ^ 5")]
    public void Admits_recorded_calculated_column_expressions(string expression)
    {
        var binder = new ExpressionRuleBinder(Context);
        (TableDefinition table, _, _, ColumnDescriptor calcC, _, _) = BuildTable();
        using ICalculatedExpression? bound = binder.BindCalculated(table, calcC, expression, admissionOnly: true, out CalculatedBindStatus status, out string? detail);
        Assert.Equal(CalculatedBindStatus.Admitted, status);
        Assert.Null(detail);
        Assert.NotNull(bound);
    }

    [Theory]
    [InlineData("Now()")]
    [InlineData("Date()")]
    [InlineData("Time()")]
    [InlineData("Timer()")]
    [InlineData("Rnd()")]
    [InlineData("GenGUID()")]
    [InlineData("CStr([A])")]
    [InlineData("CCur([A])")]
    [InlineData("Format([A], '000')")]
    [InlineData("DateAdd('d', [A], #1/1/2000#)")]
    [InlineData("DateDiff('d', [Dt], #1/1/2000#)")]
    [InlineData("DatePart('yyyy', [Dt])")]
    [InlineData("DLookup('A', 'T')")]
    [InlineData("Eval('1 + 1')")]
    [InlineData("[C]")]
    [InlineData("[T].[A]")]
    [InlineData("[Missing]")]
    [InlineData("Input(1)")]
    [InlineData("NoSuchFunction()")]
    public void Refuses_disallowed_expressions_with_3859_at_admission(string expression)
    {
        var binder = new ExpressionRuleBinder(Context);
        (TableDefinition table, _, _, ColumnDescriptor calcC, _, _) = BuildTable();
        using ICalculatedExpression? bound = binder.BindCalculated(table, calcC, expression, admissionOnly: true, out CalculatedBindStatus status, out _);
        Assert.Null(bound);
        Assert.Equal(CalculatedBindStatus.Disallowed, status);
    }

    [Fact]
    public void Admits_chained_calculated_column_reference_and_reports_referenced_ordinals()
    {
        // evidence/r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb (0ed0144840.a1 calls 15, 19):
        // ACE 16 admits calculated columns referencing earlier calculated columns of the same table (2-deep and 3-deep),
        // while refusing self-references (call 23 -> 3866). At admission time, forward references to a later-ordinal
        // calculated column stay NotModelled so draft TableDefs.Append cannot admit circular graphs without catalog validation.
        var binder = new ExpressionRuleBinder(Context);
        (TableDefinition table, ColumnDescriptor a, ColumnDescriptor b, ColumnDescriptor calcC, ColumnDescriptor calcD, _) = BuildTable();

        // Backward chained reference (calcD ordinal 4 -> calcC ordinal 3): admitted at both admission and open time.
        using ICalculatedExpression? chained = binder.BindCalculated(table, calcD, "Len([C]) + [A]", admissionOnly: true, out CalculatedBindStatus chainStatus, out string? chainDetail);
        Assert.Equal(CalculatedBindStatus.Admitted, chainStatus);
        Assert.Null(chainDetail);
        Assert.NotNull(chained);
        Assert.Equal([calcC.Ordinal, a.Ordinal], chained!.ReferencedColumnOrdinals);

        // Runtime evaluation against a candidate row reads the upstream calculated column's value cleanly.
        var row = new ArrayCursor(table);
        row.Set(a.Ordinal, new NativeValue(NativeKind.Long) { Integer = 10, Bits = 10 });
        row.Set(calcC.Ordinal, new NativeValue(NativeKind.Text) { Text = "ada" });
        Assert.True(chained.TryEvaluate(row, out NativeVariant v, out int? aceErr, out string? open));
        Assert.Null(aceErr);
        Assert.Null(open);
        Assert.Equal((ushort)VarType.I4, v.Vt);
        Assert.Equal(13, (int)v.Int64);

        // Forward reference (calcC ordinal 3 -> calcD ordinal 4): NotModelled at admission, admitted when opening on disk.
        using ICalculatedExpression? fwdAdm = binder.BindCalculated(table, calcC, "[B] & '=' & [D]", admissionOnly: true, out CalculatedBindStatus fwdAdmStatus, out string? fwdAdmDetail);
        Assert.Null(fwdAdm);
        Assert.Equal(CalculatedBindStatus.NotModelled, fwdAdmStatus);
        Assert.Contains("NotModelled.ForwardCalculatedColumnReference", fwdAdmDetail);

        using ICalculatedExpression? fwdOpen = binder.BindCalculated(table, calcC, "[B] & '=' & [D]", admissionOnly: false, out CalculatedBindStatus fwdOpenStatus, out string? fwdOpenDetail);
        Assert.Equal(CalculatedBindStatus.Admitted, fwdOpenStatus);
        Assert.Null(fwdOpenDetail);
        Assert.NotNull(fwdOpen);
        Assert.Equal([b.Ordinal, calcD.Ordinal], fwdOpen!.ReferencedColumnOrdinals);
        row.Set(b.Ordinal, new NativeValue(NativeKind.Text) { Text = "ada" });
        row.Set(calcD.Ordinal, new NativeValue(NativeKind.Long) { Integer = 42, Bits = 42 });
        Assert.True(fwdOpen.TryEvaluate(row, out NativeVariant vFwd, out _, out _));
        Assert.Equal((ushort)VarType.Bstr, vFwd.Vt);
        Assert.Equal("ada=42", new string(Bstrs.Chars(vFwd.Pointer)));

        // Self-reference stays Disallowed (3859 -> 3866 on attached Fields.Append) at admission and InvalidExpression (3883) on open.
        using ICalculatedExpression? selfAdm = binder.BindCalculated(table, calcC, "[C] & 'x'", admissionOnly: true, out CalculatedBindStatus selfAdmStatus, out string? selfAdmDetail);
        Assert.Null(selfAdm);
        Assert.Equal(CalculatedBindStatus.Disallowed, selfAdmStatus);
        Assert.Equal("Calculated column 'C' cannot be referenced in a calculated column.", selfAdmDetail);

        using ICalculatedExpression? selfOpen = binder.BindCalculated(table, calcC, "[C] & 'x'", admissionOnly: false, out CalculatedBindStatus selfOpenStatus, out _);
        Assert.Null(selfOpen);
        Assert.Equal(CalculatedBindStatus.InvalidExpression, selfOpenStatus);

        // Deduplicated referenced ordinals when a column appears more than once.
        using ICalculatedExpression? multi = binder.BindCalculated(table, calcD, "[A] + [A]", admissionOnly: false, out CalculatedBindStatus multiStatus, out _);
        Assert.Equal(CalculatedBindStatus.Admitted, multiStatus);
        Assert.Equal([a.Ordinal], multi!.ReferencedColumnOrdinals);
    }

    [Fact]
    public void Evaluates_null_concatenation_arithmetic_and_runtime_errors()
    {
        var binder = new ExpressionRuleBinder(Context);
        (TableDefinition table, ColumnDescriptor a, ColumnDescriptor b, ColumnDescriptor calcC, ColumnDescriptor calcD, _) = BuildTable();

        using ICalculatedExpression exprC = binder.BindCalculated(table, calcC, "[B] & '-' & [A]", admissionOnly: false, out CalculatedBindStatus sC, out _)!;
        Assert.Equal(CalculatedBindStatus.Admitted, sC);
        var row = new ArrayCursor(table);
        row.Set(a.Ordinal, new NativeValue(NativeKind.Long) { Integer = 5, Bits = 5 });
        row.Set(b.Ordinal, NativeValue.Null);
        Assert.True(exprC.TryEvaluate(row, out NativeVariant v1, out _, out _));
        Assert.Equal((ushort)VarType.Bstr, v1.Vt);
        Assert.Equal("-5", new string(Bstrs.Chars(v1.Pointer)));

        row.Set(a.Ordinal, NativeValue.Null);
        Assert.True(exprC.TryEvaluate(row, out NativeVariant v2, out _, out _));
        Assert.Equal("-", new string(Bstrs.Chars(v2.Pointer)));

        // Div0 runtime error (11)
        using ICalculatedExpression divZero = binder.BindCalculated(table, calcD, "[A] / 0", admissionOnly: false, out _, out _)!;
        row.Set(a.Ordinal, new NativeValue(NativeKind.Long) { Integer = 5, Bits = 5 });
        Assert.False(divZero.TryEvaluate(row, out _, out int? errDiv0, out _));
        Assert.Equal(11, errDiv0);

        // Missing column when opening an existing table returns InvalidExpression (3883).
        using ICalculatedExpression? broken = binder.BindCalculated(table, calcC, "[DroppedCol] & '-x'", admissionOnly: false, out CalculatedBindStatus sBroken, out _);
        Assert.Null(broken);
        Assert.Equal(CalculatedBindStatus.InvalidExpression, sBroken);

        // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 call 26):
        // CDec(12) in a calculated column returns SyntaxError (3950).
        using ICalculatedExpression? cdec = binder.BindCalculated(table, calcC, "CDec(12)", admissionOnly: true, out CalculatedBindStatus sCDec, out _);
        Assert.Null(cdec);
        Assert.Equal(CalculatedBindStatus.SyntaxError, sCDec);
    }

    [Fact]
    public void BindCalculated_folds_overflow_widening_for_target_conversion()
    {
        // r-q2-fmt-sort/calc-magnitudes-accdb call 324[2].1[4].0: [A] * 100000 with A = -2147483647 on CTCur
        // widens VT_I4 * VT_I4 -> VT_R8 so AssignmentConversion.ConvertCalculated can produce VT_CY -214748364700000.
        var binder = new ExpressionRuleBinder(Context);
        (TableDefinition table, ColumnDescriptor a, _, _, ColumnDescriptor calcD, _) = BuildTable();
        ColumnDescriptor calcCur = new()
        {
            Ordinal = calcD.Ordinal,
            Name = "CCur",
            TypeCode = NativeTypes.Currency,
            PhysicalNumber = calcD.PhysicalNumber,
            VariableIndex = calcD.VariableIndex,
            ColumnId = calcD.ColumnId,
            TypeInfo = 0,
            Flags = 0x02,
            ExtendedFlags = 0xC0,
            FixedOffset = 0,
            IsFixed = false,
            Length = 39,
            CalculatedResultType = NativeTypes.Currency,
        };
        using ICalculatedExpression expr = binder.BindCalculated(table, calcCur, "[A] * 100000", admissionOnly: false, out CalculatedBindStatus status, out _)!;
        Assert.Equal(CalculatedBindStatus.Admitted, status);
        var row = new ArrayCursor(table);
        row.Set(a.Ordinal, new NativeValue(NativeKind.Long) { Integer = -2147483647, Bits = unchecked((ulong)(uint)(-2147483647)) });
        Assert.True(expr.TryEvaluate(row, out NativeVariant v, out int? aceError, out string? openReason), openReason);
        Assert.Null(aceError);
        Assert.Equal((ushort)VarType.R8, v.Vt);
        Assert.Equal(-214748364700000.0, v.Double);
    }

    private sealed class ArrayCursor(TableDefinition table) : IRecordCursor
    {
        private readonly NativeValue[] _values = [.. Enumerable.Repeat(NativeValue.Null, table.Columns.Count)];

        public void Set(int ordinal, NativeValue value) => _values[ordinal] = value;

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
        public FieldResult Read(ColumnDescriptor c) => FieldResult.Of(_values[c.Ordinal]);
        public TextFieldRead ReadText(ColumnDescriptor c)
        {
            NativeValue v = _values[c.Ordinal];
            if (v.Kind == NativeKind.Text && v.Text is { } text)
            {
                return new TextFieldRead(MemoryMarshal.AsBytes(text.AsSpan()), new TextShape(text.Length, Compressed: false, Failure: null));
            }
            return new TextFieldRead(Read(c));
        }
        public void Dispose() { }
    }
}
