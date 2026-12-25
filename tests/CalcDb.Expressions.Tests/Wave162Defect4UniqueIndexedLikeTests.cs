using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 162 Track 2 (Defect 4 / W-06 / R-EXPR-1 / EXPR-LIKE / R-SORT-3):
/// <see cref="ExpressionSchema.ClassifyIndexedTextLike"/> and <see cref="BoundExpression"/> query <c>LIKE</c> /
/// <c>NOT LIKE</c> on single-column ascending unique, primary-key, and unique <c>IgnoreNulls</c> Text indexes,
/// backed by <c>evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb</c> (<c>38d083008c.a1</c>),
/// keeping all unrecorded index and pattern neighbours honestly refused by name (<c>NotModelled.IndexedLike</c>).
/// </summary>
public sealed unsafe class Wave162Defect4UniqueIndexedLikeTests
{
    private static readonly IndexDescriptorRules IdxRules = FormatDescriptor.Jet4Family.IndexDescriptor;

    private static ExpressionContext QueryContext(
        DatabaseCollation? collation = null,
        bool ansi92Like = false) => new(
        1033u,
        TextCompareMode.Database,
        collation ?? DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
        ExpressionUse.Query,
        OperatingSystem.IsWindows() ? WindowsTextCollation.For(1033u) : PortableTextCollation.For(1033u),
        ansi92Like);

    private static ColumnDescriptor MakeCol(string name, int ordinal, byte typeCode, int length, bool isFixed, int fixedOffset = 0, int varIdx = 0) => new()
    {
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

    private static TableDefinition MakeTable(byte codeTypeCode, PhysicalIndex[] indexes, LogicalIndex[]? logicalIndexes = null) => new()
    {
        FirstPage = 2,
        Segments = [],
        RowCount = 0,
        TableType = 0x4E,
        MaxColumns = 2,
        VariableColumns = 2,
        ColumnCount = 2,
        LogicalIndexCount = logicalIndexes?.Length ?? indexes.Length,
        RealIndexCount = indexes.Length,
        OwnedMap = default,
        FreeMap = default,
        Columns =
        [
            MakeCol("Code", 0, codeTypeCode, codeTypeCode == NativeTypes.Memo ? 0 : 40, isFixed: false, varIdx: 0),
            MakeCol("Other", 1, NativeTypes.Text, 40, isFixed: false, varIdx: 1),
        ],
        PhysicalIndexes = indexes,
        LogicalIndexes = logicalIndexes ?? indexes.Select((p, i) => new LogicalIndex($"IX_{i}", i, p.Number, 0, 0, 0, 0)).ToArray(),
    };

    private static TableDefinition MakeTable(byte codeTypeCode, params PhysicalIndex[] indexes) =>
        MakeTable(codeTypeCode, indexes, logicalIndexes: null);

    private static TableDefinition MakePkTable()
    {
        PhysicalIndex pkPhys = MakeIndex(0, (byte)(IdxRules.UniqueFlag | IdxRules.RequiredFlag), (0, true));
        LogicalIndex pkLog = new("PK_MasterPk", 0, 0, IdxRules.PrimaryKeyType, 0, 0, 0);
        return MakeTable(NativeTypes.Text, [pkPhys], [pkLog]);
    }

    private static PhysicalIndex MakeIndex(int number, byte flags, params (int ColNum, bool Ascending)[] cols) =>
        new(
            number,
            cols.Select(c => new IndexColumn(c.ColNum, c.Ascending, (byte)(c.Ascending ? 1 : 0))).ToArray(),
            default,
            0,
            flags,
            0);

    private sealed class TwoTextCursor(TableDefinition table, string? code) : IRecordCursor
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
            column.PhysicalNumber == 0 && code is not null
                ? new FieldResult(new NativeValue(NativeKind.Text) { Text = code }, null)
                : new FieldResult(NativeValue.Null, null);

        public TextFieldRead ReadText(ColumnDescriptor column) => new(Read(column));
        public void Dispose() { }
    }

    private sealed class SingleRow(IRecordCursor cursor) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? cursor : null;

        public NativeVariant Slot(int index) => default;
    }

    private static NativeVariant EvalCode(string expr, TableDefinition table, string? codeValue, ExpressionContext? ctx = null)
    {
        var schema = new ExpressionSchema(table);
        using BoundExpression? bound = BoundExpression.Compile(expr, schema, ctx ?? QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(bound);
        using var cur = new TwoTextCursor(table, codeValue);
        Assert.True(bound!.Evaluate(new SingleRow(cur)), bound.LastFailure?.ToString());
        return bound.Value;
    }

    private static void AssertCompileNotModelled(string expr, TableDefinition table, ExpressionContext? ctx = null)
    {
        var schema = new ExpressionSchema(table);
        using BoundExpression? bound = BoundExpression.Compile(expr, schema, ctx ?? QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bound);
        Assert.NotNull(bf);
        Assert.Equal("NotModelled.IndexedLike", bf!.NotModelled);
    }

    [Fact]
    public void ClassifyIndexedTextLike_admits_recorded_shapes_and_marks_unrecorded_neighbours()
    {
        // Unindexed Text -> None
        TableDefinition unindexed = MakeTable(NativeTypes.Text);
        Assert.Equal(IndexedTextLikeKind.None, ExpressionSchema.ClassifyIndexedTextLike(unindexed, unindexed.Columns[0]));

        // Single-column descending non-unique non-IgnoreNulls Text -> None (r-q-fmt-sort/like-index-accdb State 4)
        TableDefinition descNonUnique = MakeTable(NativeTypes.Text, MakeIndex(0, 0, (0, false)));
        Assert.Equal(IndexedTextLikeKind.None, ExpressionSchema.ClassifyIndexedTextLike(descNonUnique, descNonUnique.Columns[0]));

        // Single-column ascending non-unique non-IgnoreNulls Text -> AscendingSingleNonUnique
        TableDefinition ascNonUnique = MakeTable(NativeTypes.Text, MakeIndex(0, 0, (0, true)));
        Assert.Equal(IndexedTextLikeKind.AscendingSingleNonUnique, ExpressionSchema.ClassifyIndexedTextLike(ascNonUnique, ascNonUnique.Columns[0]));

        // Recorded in evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb (38d083008c.a1):
        // 1. Unique non-PK IgnoreNulls=False (Master)
        TableDefinition ascUnique = MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.UniqueFlag, (0, true)));
        Assert.Equal(IndexedTextLikeKind.AscendingSingleUnique, ExpressionSchema.ClassifyIndexedTextLike(ascUnique, ascUnique.Columns[0]));

        // 2. PrimaryKey (Unique + Required + PrimaryKeyType logical index, IgnoreNulls=False; MasterPk)
        TableDefinition ascPk = MakePkTable();
        Assert.Equal(IndexedTextLikeKind.AscendingSingleUnique, ExpressionSchema.ClassifyIndexedTextLike(ascPk, ascPk.Columns[0]));

        // 3. Unique IgnoreNulls=True (MasterIgn)
        TableDefinition ascUniqueIgn = MakeTable(NativeTypes.Text, MakeIndex(0, (byte)(IdxRules.UniqueFlag | IdxRules.IgnoreNullsFlag), (0, true)));
        Assert.Equal(IndexedTextLikeKind.AscendingSingleUnique, ExpressionSchema.ClassifyIndexedTextLike(ascUniqueIgn, ascUniqueIgn.Columns[0]));

        // Unrecorded neighbours -> Unrecorded:
        // Non-PK UNIQUE WITH DISALLOW NULL (Unique | Required without PrimaryKeyType)
        TableDefinition nonPkDisallowNull = MakeTable(NativeTypes.Text, MakeIndex(0, (byte)(IdxRules.UniqueFlag | IdxRules.RequiredFlag), (0, true)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(nonPkDisallowNull, nonPkDisallowNull.Columns[0]));

        // Unique | Required | IgnoreNulls (0x8B)
        TableDefinition uniqueReqIgn = MakeTable(
            NativeTypes.Text,
            MakeIndex(0, (byte)(IdxRules.UniqueFlag | IdxRules.RequiredFlag | IdxRules.IgnoreNullsFlag), (0, true)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(uniqueReqIgn, uniqueReqIgn.Columns[0]));

        // Two unique ascending indexes on the same column
        TableDefinition twoUnique = MakeTable(
            NativeTypes.Text,
            MakeIndex(0, IdxRules.UniqueFlag, (0, true)),
            MakeIndex(1, (byte)(IdxRules.UniqueFlag | IdxRules.IgnoreNullsFlag), (0, true)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(twoUnique, twoUnique.Columns[0]));
        // Compound unique & non-unique indexes
        TableDefinition compoundUnique = MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.UniqueFlag, (0, true), (1, true)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(compoundUnique, compoundUnique.Columns[0]));

        TableDefinition compoundNonUnique = MakeTable(NativeTypes.Text, MakeIndex(0, 0, (0, true), (1, true)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(compoundNonUnique, compoundNonUnique.Columns[0]));

        // Indexed Memo (unique & non-unique)
        TableDefinition indexedMemo = MakeTable(NativeTypes.Memo, MakeIndex(0, IdxRules.UniqueFlag, (0, true)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(indexedMemo, indexedMemo.Columns[0]));

        // Non-unique IgnoreNulls (ascending & descending)
        TableDefinition ascNonUniqueIgn = MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.IgnoreNullsFlag, (0, true)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(ascNonUniqueIgn, ascNonUniqueIgn.Columns[0]));

        TableDefinition descNonUniqueIgn = MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.IgnoreNullsFlag, (0, false)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(descNonUniqueIgn, descNonUniqueIgn.Columns[0]));

        // Descending unique (plain & IgnoreNulls)
        TableDefinition descUnique = MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.UniqueFlag, (0, false)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(descUnique, descUnique.Columns[0]));

        TableDefinition descUniqueIgn = MakeTable(NativeTypes.Text, MakeIndex(0, (byte)(IdxRules.UniqueFlag | IdxRules.IgnoreNullsFlag), (0, false)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(descUniqueIgn, descUniqueIgn.Columns[0]));

        // Mixed unique + non-unique ascending, or unique ascending + descending non-unique on same column
        TableDefinition mixedAsc = MakeTable(
            NativeTypes.Text,
            MakeIndex(0, IdxRules.UniqueFlag, (0, true)),
            MakeIndex(1, 0, (0, true)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(mixedAsc, mixedAsc.Columns[0]));

        TableDefinition mixedDesc = MakeTable(
            NativeTypes.Text,
            MakeIndex(0, IdxRules.UniqueFlag, (0, true)),
            MakeIndex(1, 0, (0, false)));
        Assert.Equal(IndexedTextLikeKind.Unrecorded, ExpressionSchema.ClassifyIndexedTextLike(mixedDesc, mixedDesc.Columns[0]));
    }

    [Fact]
    public void Unique_ascending_text_index_admits_recorded_like_and_not_like_with_sql_null_semantics()
    {
        // evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb (38d083008c.a1):
        // Master (unique non-PK), MasterPk (PK), MasterIgn (unique IgnoreNulls).
        TableDefinition[] tables =
        [
            MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.UniqueFlag, (0, true))),
            MakePkTable(),
            MakeTable(NativeTypes.Text, MakeIndex(0, (byte)(IdxRules.UniqueFlag | IdxRules.IgnoreNullsFlag), (0, true))),
        ];

        foreach (TableDefinition table in tables)
        {
            // Leading-wildcard suffix LIKE '*.JO'
            Assert.Equal((short)-1, (short)EvalCode("Code LIKE '*.JO'", table, "NED.JO").Int64);
            Assert.Equal((short)0, (short)EvalCode("Code LIKE '*.JO'", table, "Bank1").Int64);
            Assert.Equal((ushort)VarType.Null, EvalCode("Code LIKE '*.JO'", table, null).Vt);

            // Contains LIKE '*bank*' (case-insensitive)
            Assert.Equal((short)-1, (short)EvalCode("Code LIKE '*bank*'", table, "Bank1").Int64);
            Assert.Equal((short)0, (short)EvalCode("Code LIKE '*bank*'", table, "NED.JO").Int64);
            Assert.Equal((ushort)VarType.Null, EvalCode("Code LIKE '*bank*'", table, null).Vt);

            // Prefix LIKE 'NED*' and 'NOPE*' (collation prefix via Op.LikeCollationPrefix)
            Assert.Equal((short)-1, (short)EvalCode("Code LIKE 'NED*'", table, "NED.JO").Int64);
            Assert.Equal((short)-1, (short)EvalCode("Code LIKE 'NED*'", table, "ned.us").Int64);
            Assert.Equal((short)0, (short)EvalCode("Code LIKE 'NED*'", table, "Bank1").Int64);
            Assert.Equal((ushort)VarType.Null, EvalCode("Code LIKE 'NED*'", table, null).Vt);
            Assert.Equal((short)0, (short)EvalCode("Code LIKE 'NOPE*'", table, "NED.JO").Int64);

            // Leading-wildcard suffix NOT LIKE '*.JO' (excludes NULL under 3-valued logic)
            Assert.Equal((short)0, (short)EvalCode("Code NOT LIKE '*.JO'", table, "NED.JO").Int64);
            Assert.Equal((short)-1, (short)EvalCode("Code NOT LIKE '*.JO'", table, "Bank1").Int64);
            Assert.Equal((short)-1, (short)EvalCode("Code NOT LIKE '*.JO'", table, "ned.us").Int64);
            Assert.Equal((ushort)VarType.Null, EvalCode("Code NOT LIKE '*.JO'", table, null).Vt);
        }

        // Control: unindexed Text column still admits NOT (Code LIKE ...) (r-q4-values/like-ranges:
        // NOT (c LIKE '*') returns True (-1, VT_I2) on Null; NOT (c LIKE '*.JO') returns VT_NULL on Null).
        TableDefinition unindexed = MakeTable(NativeTypes.Text);
        Assert.Equal((short)0, (short)EvalCode("NOT (Code LIKE '*')", unindexed, "Bank1").Int64);
        NativeVariant notStarNull = EvalCode("NOT (Code LIKE '*')", unindexed, null);
        Assert.Equal((ushort)VarType.I2, notStarNull.Vt);
        Assert.Equal((short)-1, (short)notStarNull.Int64);
        Assert.Equal((short)-1, (short)EvalCode("NOT (Code LIKE '*.JO')", unindexed, "Bank1").Int64);
        Assert.Equal((ushort)VarType.Null, EvalCode("NOT (Code LIKE '*.JO')", unindexed, null).Vt);
    }

    [Fact]
    public void Unrecorded_unique_indexed_like_and_not_like_neighbours_refuse_with_NotModelled_IndexedLike()
    {
        TableDefinition ascUnique = MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.UniqueFlag, (0, true)));
        TableDefinition ascNonUnique = MakeTable(NativeTypes.Text, MakeIndex(0, 0, (0, true)));

        // Unrecorded positive LIKE shapes on ascending unique index (beyond '<prefix>*', '*<lit>', '*<lit>*')
        AssertCompileNotModelled("Code LIKE '*'", ascUnique);
        AssertCompileNotModelled("Code LIKE ''", ascUnique);
        AssertCompileNotModelled("Code LIKE 'NED.JO'", ascUnique);
        AssertCompileNotModelled("Code LIKE 'a?'", ascUnique);
        AssertCompileNotModelled("Code LIKE 'a*b'", ascUnique);
        AssertCompileNotModelled("Code LIKE '[a-c]*'", ascUnique);
        AssertCompileNotModelled("Code LIKE '*a?b*'", ascUnique);
        AssertCompileNotModelled("Code LIKE '*[a-z]*'", ascUnique);

        // Unrecorded NOT LIKE forms on ascending unique index (beyond '*<lit>')
        AssertCompileNotModelled("Code NOT LIKE 'NED*'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE '*bank*'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE '*'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE 'NED.JO'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE 'a?'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE '[a-c]*'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE 'a*b'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE '*?'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE '*[a-z]'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE '*a*b'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE Other", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE '**.JO'", ascUnique);

        // Unary NOT (<indexed Text> LIKE ...) stays refused on both unique and non-unique ascending indexes
        AssertCompileNotModelled("NOT (Code LIKE 'NED*')", ascUnique);
        AssertCompileNotModelled("NOT (Code LIKE '*.JO')", ascUnique);
        AssertCompileNotModelled("NOT (NOT (Code LIKE '*.JO'))", ascUnique);
        AssertCompileNotModelled("NOT (Code LIKE 'a*')", ascNonUnique);
        AssertCompileNotModelled("NOT (Code LIKE '*.JO')", ascNonUnique);

        // NOT LIKE with literal patterns on a non-unique ascending index is admitted under GeneralLegacy Jet LIKE
        // (evidence/r-q100-ready-gate/expr-agg-types-and-indexed-like-accdb c4f1f292cf.a1 calls 138, 174..198);
        // unrecorded '**' and unsupported prefix characters stay refused.
        Assert.NotNull(BoundExpression.Compile("Code NOT LIKE 'NED*'", new ExpressionSchema(ascNonUnique), QueryContext(), out ExpressionFailure? nonUniqueNotLikePrefixFail));
        Assert.Null(nonUniqueNotLikePrefixFail);
        Assert.NotNull(BoundExpression.Compile("Code NOT LIKE '*.JO'", new ExpressionSchema(ascNonUnique), QueryContext(), out ExpressionFailure? nonUniqueNotLikeSuffixFail));
        Assert.Null(nonUniqueNotLikeSuffixFail);
        AssertCompileNotModelled("Code NOT LIKE 'NED**'", ascNonUnique);
        AssertCompileNotModelled("Code NOT LIKE 'a *'", ascNonUnique);

        // Non-literal patterns & consecutive '**' on unique index
        AssertCompileNotModelled("Code LIKE Other", ascUnique);
        AssertCompileNotModelled("Code LIKE '*' & '.JO'", ascUnique);
        AssertCompileNotModelled("Code LIKE '**.JO'", ascUnique);
        AssertCompileNotModelled("Code LIKE 'NED**'", ascUnique);

        // ANSI-92 / ALIKE on unique index (unrecorded in 38d083008c.a1)
        AssertCompileNotModelled("Code ALIKE '%.JO'", ascUnique);
        AssertCompileNotModelled("Code ALIKE 'NED%'", ascUnique);
        AssertCompileNotModelled("Code LIKE '%.JO'", ascUnique, QueryContext(ansi92Like: true));
        AssertCompileNotModelled("Code NOT LIKE '%.JO'", ascUnique, QueryContext(ansi92Like: true));

        // Unsupported collations refuse ALL LIKE / NOT LIKE on unique index (not only prefix LIKE)
        var generalCollation = new DatabaseCollation(SortDescriptors.General, "1033/1");
        AssertCompileNotModelled("Code LIKE 'NED*'", ascUnique, QueryContext(generalCollation));
        AssertCompileNotModelled("Code LIKE '*.JO'", ascUnique, QueryContext(generalCollation));
        AssertCompileNotModelled("Code LIKE '*bank*'", ascUnique, QueryContext(generalCollation));
        AssertCompileNotModelled("Code NOT LIKE '*.JO'", ascUnique, QueryContext(generalCollation));
        DatabaseCollation? lithuanianCollation = DatabaseCollation.For(new TextSortOrder(0x0427, 0, 0));
        Assert.NotNull(lithuanianCollation);
        AssertCompileNotModelled("Code LIKE 'NED*'", ascUnique, QueryContext(lithuanianCollation));
        AssertCompileNotModelled("Code LIKE '*.JO'", ascUnique, QueryContext(lithuanianCollation));
        AssertCompileNotModelled("Code NOT LIKE '*.JO'", ascUnique, QueryContext(lithuanianCollation));

        // Non-ASCII patterns and unsupported prefix characters refuse on unique index
        AssertCompileNotModelled("Code LIKE '\u00E9*'", ascUnique);
        AssertCompileNotModelled("Code LIKE '*\u00E9*'", ascUnique);
        AssertCompileNotModelled("Code NOT LIKE '*\u00E9'", ascUnique);
        AssertCompileNotModelled("Code LIKE 'a *'", ascUnique);
        AssertCompileNotModelled("Code LIKE 'a-b*'", ascUnique);
        AssertCompileNotModelled("Code LIKE '\u3099a*'", ascUnique);

        // Unrecorded index shapes refuse all LIKE / NOT LIKE
        TableDefinition compound = MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.UniqueFlag, (0, true), (1, true)));
        TableDefinition memo = MakeTable(NativeTypes.Memo, MakeIndex(0, IdxRules.UniqueFlag, (0, true)));
        TableDefinition descUnique = MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.UniqueFlag, (0, false)));
        TableDefinition nonUniqueIgn = MakeTable(NativeTypes.Text, MakeIndex(0, IdxRules.IgnoreNullsFlag, (0, true)));

        foreach (TableDefinition t in new[] { compound, memo, descUnique, nonUniqueIgn })
        {
            AssertCompileNotModelled("Code LIKE '*.JO'", t);
            AssertCompileNotModelled("Code LIKE 'NED*'", t);
            AssertCompileNotModelled("Code NOT LIKE '*.JO'", t);
        }
    }
}
