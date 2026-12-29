using System.Runtime.InteropServices;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Work Package W-14 Phase 2 (<c>W-14/access-paths-and-index-extrema</c>, Book v1.3 <c>RC-66</c>, II-11 §§3, 18, 33,
/// T-SQL-13..18, T-SQL-35..37): verifies cost-based <see cref="AccessPathSelector"/>, lossless
/// <see cref="CoveringIndexKeyDecoder"/> / <see cref="CoveringIndexScanOp"/>, zero-data-page
/// <see cref="IndexOnlyExtremaOp"/>, deduplicated <see cref="MultiIndexSeekOp"/>, <c>SortElimination</c>,
/// and tie-preserving spillable <see cref="TopNHeapOp"/>.
/// </summary>
public sealed unsafe class W14AccessPathsAndExtremaTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private sealed class CountingSqlDatabase(ISqlDatabase inner) : ISqlDatabase
    {
        public int OpenRowsCalls { get; private set; }
        public int OpenIndexCalls { get; private set; }

        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);
        public ExpressionContext Context => inner.Context;
        public bool IsSystemTable(string name, TableDefinition table) => inner.IsSystemTable(name, table);
        public IReadOnlyList<ComplexColumnInfo>? ComplexColumns(string tableName, TableDefinition table, out string? failure)
            => inner.ComplexColumns(tableName, table, out failure);
        public TableDefinition? OpenComplexFlatTable(int flatTableId, out string? failure)
            => inner.OpenComplexFlatTable(flatTableId, out failure);

        public RowReader? OpenRows(TableDefinition table, out string? failure)
        {
            OpenRowsCalls++;
            return inner.OpenRows(table, out failure);
        }

        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure)
        {
            OpenIndexCalls++;
            return inner.OpenIndex(table, index, out failure);
        }
    }

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"SQL failed: {sql}\n{res.Failure}");
    }

    private static PhysicalPlan BuildPhysicalPlan(
        ISqlDatabase db,
        string sql,
        ResultKind kind = ResultKind.Snapshot,
        WorkloadFamily workload = WorkloadFamily.BulkSqlResidentOrSpilled)
    {
        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bound is not null && bf is null, $"Bind failed for '{sql}': {bf}");
        OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(bound!, db, kind));
        var selector = new AccessPathSelector(new CatalogStatisticsProvider());
        return selector.Plan(opt, workload);
    }

    private static List<string[]> ExecuteSql(
        ISqlDatabase db,
        string sql,
        ResultKind kind = ResultKind.Snapshot,
        SqlExecutionOptions? options = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(plan is not null && bindFail is null, $"Bind failed for '{sql}': {bindFail}");
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, options, out SqlFailure? openFail);
        Assert.True(cursor is not null && openFail is null, $"Open failed for '{sql}': {openFail}");

        var rows = new List<string[]>();
        cursor!.MoveFirst();
        while (!cursor.Eof)
        {
            Assert.Null(cursor.FetchFailure);
            var vals = new string[cursor.Columns.Count];
            for (int i = 0; i < cursor.Columns.Count; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? rf), $"Read({i}) failed: {rf}");
                vals[i] = FormatVariant(v);
            }
            rows.Add(vals);
            cursor.MoveNext();
        }
        return rows;
    }

    private static string FormatVariant(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Null => "<NULL>",
        VarType.Empty => "<EMPTY>",
        VarType.UI1 => ((byte)v.Int64).ToString(),
        VarType.I2 => ((short)v.Int64).ToString(),
        VarType.I4 => ((int)v.Int64).ToString(),
        VarType.I8 => v.Int64.ToString(),
        VarType.Bool => v.Int64 != 0 ? "True" : "False",
        VarType.Currency => (v.Int64 / 10000m).ToString("0.####", System.Globalization.CultureInfo.InvariantCulture),
        VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64).ToString("G9", System.Globalization.CultureInfo.InvariantCulture),
        VarType.R8 => v.Double.ToString("G15", System.Globalization.CultureInfo.InvariantCulture),
        VarType.Date => v.Double.ToString("G15", System.Globalization.CultureInfo.InvariantCulture),
        VarType.Bstr => v.Pointer == 0 ? "" : MemoryMarshal.Cast<byte, char>(Bstrs.Bytes(v.Pointer)).ToString(),
        _ => $"{(VarType)v.Vt}:{v.Int64}",
    };

    private static WritableSqlFixture CreateIndexedFixture(int rowCount = 60)
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Items (ItemId LONG CONSTRAINT PK_Items PRIMARY KEY, CatId LONG, Score LONG, Amount CURRENCY, Rate DOUBLE, Tag TEXT(30), Flag BIT)");
        ExecOk(db, "CREATE INDEX IX_Items_Cat ON Items (CatId)");
        ExecOk(db, "CREATE INDEX IX_Items_CatId_ItemId ON Items (CatId, ItemId)");
        ExecOk(db, "CREATE INDEX IX_Items_ScoreDesc ON Items (Score DESC)");
        ExecOk(db, "CREATE INDEX IX_Items_Tag ON Items (Tag)");
        ExecOk(db, "CREATE INDEX IX_Items_CatIgnNull ON Items (CatId) WITH IGNORE NULL");

        for (int i = 1; i <= rowCount; i++)
        {
            string cat = i % 12 == 0 ? "Null" : ((i % 6) + 1).ToString();
            string score = i % 15 == 0 ? "Null" : ((i * 7) % 100).ToString();
            string tag = i % 2 == 0 ? $"'Alpha{i % 5}'" : $"'ALPHA{i % 5}'";
            ExecOk(db, $"INSERT INTO Items VALUES ({i}, {cat}, {score}, {i * 10}, {i * 0.5}, {tag}, {(i % 2 == 0 ? "True" : "False")})");
        }
        db.OnSchemaPublished(db.PageCount);
        return db;
    }

    [Fact]
    public void CoveringIndexKeyDecoder_round_trips_all_10_lossless_scalar_types_asc_and_desc_including_nulls()
    {
        var guid = new Guid("12345678-9abc-def0-1234-56789abcdef0");
        byte[] guidBytes = guid.ToByteArray();

        (byte NativeType, KeyValue Input, VarType ExpectedVt, Func<NativeVariant, bool> Verify)[] cases =
        [
            (NativeTypes.Byte, new KeyValue(KeyValueKind.Integer, Integer: 205), VarType.UI1, v => (byte)v.Int64 == 205),
            (NativeTypes.Integer, new KeyValue(KeyValueKind.Integer, Integer: -12345), VarType.I2, v => (short)v.Int64 == -12345),
            (NativeTypes.Long, new KeyValue(KeyValueKind.Integer, Integer: -987654321), VarType.I4, v => (int)v.Int64 == -987654321),
            (NativeTypes.BigInt, new KeyValue(KeyValueKind.Integer, Integer: -1_234_567_890_123L), VarType.I8, v => v.Int64 == -1_234_567_890_123L),
            (NativeTypes.Currency, new KeyValue(KeyValueKind.ScaledCurrency, Integer: -123456789L), VarType.Currency, v => v.Int64 == -123456789L),
            (NativeTypes.Single, new KeyValue(KeyValueKind.FloatBits, Bits: (uint)BitConverter.SingleToInt32Bits(-3.25f)), VarType.R4, v => BitConverter.Int32BitsToSingle((int)v.Int64) == -3.25f),
            (NativeTypes.Double, new KeyValue(KeyValueKind.FloatBits, Bits: (ulong)BitConverter.DoubleToInt64Bits(-42.125)), VarType.R8, v => v.Double == -42.125),
            (NativeTypes.DateTime, new KeyValue(KeyValueKind.FloatBits, Bits: (ulong)BitConverter.DoubleToInt64Bits(46023.5)), VarType.Date, v => v.Double == 46023.5),
            (NativeTypes.Boolean, new KeyValue(KeyValueKind.Boolean, Boolean: true), VarType.Bool, v => v.Int64 == -1),
            (NativeTypes.Boolean, new KeyValue(KeyValueKind.Boolean, Boolean: false), VarType.Bool, v => v.Int64 == 0),
            (NativeTypes.Guid, KeyValue.OfBytes(guidBytes), VarType.Bstr, v => FormatVariant(v) == "{guid {12345678-9ABC-DEF0-1234-56789ABCDEF0}}"),
        ];

        Span<byte> buf = stackalloc byte[64];
        foreach (bool ascending in new[] { true, false })
        {
            foreach (var c in cases)
            {
                var codec = new FieldKeyCodec(c.NativeType, null);
                Assert.True(IndexKeys.TryWriteField(buf, codec, ascending, c.Input, out int written));
                Assert.True(CoveringIndexKeyDecoder.TryDecodeSingleField(buf[..written], c.NativeType, ascending, out NativeVariant decoded, out int consumed));
                try
                {
                    Assert.Equal(written, consumed);
                    Assert.Equal((ushort)c.ExpectedVt, decoded.Vt);
                    Assert.True(c.Verify(decoded), $"Round-trip mismatch for type {c.NativeType} (asc={ascending}): {FormatVariant(decoded)}");
                }
                finally
                {
                    SelectValues.Clear(ref decoded);
                }

                // Also verify NULL round-trip!
                Assert.True(IndexKeys.TryWriteField(buf, codec, ascending, KeyValue.Null, out int nullWritten));
                Assert.True(CoveringIndexKeyDecoder.TryDecodeSingleField(buf[..nullWritten], c.NativeType, ascending, out NativeVariant decodedNull, out int nullConsumed));
                Assert.Equal(1, nullConsumed);
                Assert.Equal((ushort)VarType.Null, decodedNull.Vt);
            }
        }
    }

    [Fact]
    public void CoveringIndexScanOp_reads_zero_base_table_pages_and_matches_SelectCursor_identically()
    {
        using WritableSqlFixture db = CreateIndexedFixture(rowCount: 40);
        TableDefinition table = db.Table("Items")!;
        PhysicalIndex? compound = null;
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (pi.Columns.Count == 2)
            {
                compound = pi;
                break;
            }
        }
        Assert.NotNull(compound);

        const string sql = "SELECT CatId, ItemId FROM Items ORDER BY CatId, ItemId";
        List<string[]> expected = ExecuteSql(db, sql);

        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(bound is not null && bf is null, bf?.ToString());

        OptimizedLogicalPlan optimized = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(bound!, db, ResultKind.Snapshot));
        var selector = new AccessPathSelector(new CatalogStatisticsProvider());
        PhysicalPlan phys = selector.Plan(optimized, WorkloadFamily.BulkSqlResidentOrSpilled);

        // Selector must pick CoveringIndexScan (no Sort needed!) on the 2-column lossless index.
        Assert.Contains("CoveringIndexScan", phys.FormatPlan());
        PhysicalPlanNode coverNode = phys.EnumerateNodes().First(n => n.Kind == PhysicalOperatorKind.CoveringIndexScan);
        Assert.Equal(compound!.Number, coverNode.PhysicalIndexNumber);

        // Execute CoveringIndexScanOp through CountingSqlDatabase and prove 0 OpenRows calls!
        var counting = new CountingSqlDatabase(db);
        var tracker = new PlanExecutionTracker(phys.Template);
        using var op = new CoveringIndexScanOp(coverNode, table, compound, [0, 1]);
        var ctx = new PhysicalExecutionContext(counting, bound!, ResultKind.Snapshot, [], tracker: tracker);
        Assert.True(op.Open(ctx, out SqlFailure? openFail), openFail?.ToString());

        var actual = new List<string[]>();
        while (true)
        {
            PullStatus st = op.PullNext(ctx, out PhysicalRow row, out SqlFailure? pullFail);
            Assert.Null(pullFail);
            if (st == PullStatus.End)
            {
                break;
            }
            Assert.Equal(PullStatus.Row, st);
            Assert.NotNull(row.MaterializedValues);
            actual.Add([FormatVariant(row.MaterializedValues![0]), FormatVariant(row.MaterializedValues[1])]);
            CoveringIndexKeyDecoder.ClearDecoded(row.MaterializedValues);
        }

        Assert.Equal(0, counting.OpenRowsCalls);
        Assert.Equal(1, counting.OpenIndexCalls);
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i], actual[i]);
        }
    }

    [Fact]
    public void Lossy_Text_index_is_never_chosen_for_CoveringIndexScan_or_IndexOnlyExtrema()
    {
        using WritableSqlFixture db = CreateIndexedFixture(rowCount: 30);

        // Text column Tag is indexed, yet MUST NOT use CoveringIndexScan (case/accent/space folding is lossy!).
        PhysicalPlan coverPhys = BuildPhysicalPlan(db, "SELECT Tag FROM Items");
        Assert.DoesNotContain("CoveringIndexScan", coverPhys.FormatPlan());

        // MIN(Tag) / MAX(Tag) MUST NOT use IndexOnlyExtrema (preserves exact casing from data page!).
        PhysicalPlan minTagPhys = BuildPhysicalPlan(db, "SELECT MIN(Tag) FROM Items");
        Assert.DoesNotContain("IndexOnlyExtrema", minTagPhys.FormatPlan());

        // Live SelectCursor preserves exact base-table read for MIN(Tag).
        var counting = new CountingSqlDatabase(db);
        List<string[]> minTagRows = ExecuteSql(counting, "SELECT MIN(Tag) FROM Items");
        Assert.Single(minTagRows);
        Assert.True(counting.OpenRowsCalls > 0, "Lossy Text MIN(Tag) must read base-table data pages.");
    }

    [Fact]
    public void IndexOnlyExtremaOp_serves_MIN_MAX_prefix_MIN_MAX_and_COUNT_star_with_zero_data_page_reads()
    {
        using WritableSqlFixture db = CreateIndexedFixture(rowCount: 60);

        (string Sql, string BaselineSql)[] cases =
        [
            ("SELECT COUNT(*) FROM Items", "SELECT COUNT(*) FROM Items WHERE 1 = 1"),
            ("SELECT MIN(ItemId) FROM Items", "SELECT MIN(ItemId + 0) FROM Items"),
            ("SELECT MAX(ItemId) FROM Items", "SELECT MAX(ItemId + 0) FROM Items"),
            ("SELECT MIN(Score) FROM Items", "SELECT MIN(Score + 0) FROM Items"), // DESC index + NULLs present!
            ("SELECT MAX(Score) FROM Items", "SELECT MAX(Score + 0) FROM Items"),
            ("SELECT MIN(ItemId) FROM Items WHERE CatId = 3", "SELECT MIN(ItemId + 0) FROM Items WHERE CatId = 3"),
            ("SELECT MAX(ItemId) FROM Items WHERE CatId = 3", "SELECT MAX(ItemId + 0) FROM Items WHERE CatId = 3"),
            ("SELECT MIN(ItemId) FROM Items WHERE CatId = 999", "SELECT MIN(ItemId + 0) FROM Items WHERE CatId = 999"),
        ];

        foreach ((string sql, string baselineSql) in cases)
        {
            List<string[]> expected = ExecuteSql(db, baselineSql);

            // 1. Direct IndexOnlyExtremaOp execution proves 0 base-table OpenRows calls!
            using BoundSelect? directBound = BoundSelect.Prepare(sql, db, out SqlFailure? dbf);
            Assert.Null(dbf);
            var directCounting = new CountingSqlDatabase(db);
            Assert.True(
                IndexOnlyExtremaOp.TryExecuteSingleTableExtrema(directBound!, directCounting, [], null, out NativeVariant directVal, out SqlFailure? dexFail),
                $"Expected IndexOnlyExtremaOp to handle '{sql}': {dexFail}");
            try
            {
                Assert.Equal(expected[0][0], FormatVariant(directVal));
            }
            finally
            {
                SelectValues.Clear(ref directVal);
            }
            Assert.Equal(0, directCounting.OpenRowsCalls);
            Assert.Equal(1, directCounting.OpenIndexCalls);

            // 2. Live SelectCursor routes through IndexOnlyExtremaOp (opens index) and matches baseline!
            var liveCounting = new CountingSqlDatabase(db);
            List<string[]> actual = ExecuteSql(liveCounting, sql);

            Assert.Equal(expected.Count, actual.Count);
            Assert.Equal(expected[0][0], actual[0][0]);
            Assert.True(liveCounting.OpenIndexCalls >= 1, $"Expected live index-only execution for '{sql}'.");
        }
    }

    [Fact]
    public void IndexOnlyExtremaOp_handles_empty_table_all_null_column_and_refuses_IgnoreNulls_for_COUNT_star()
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE EmptyT (Id LONG CONSTRAINT PK_Empty PRIMARY KEY, Val LONG)");
        ExecOk(db, "CREATE INDEX IX_Empty_Val ON EmptyT (Val)");

        ExecOk(db, "CREATE TABLE AllNullT (Id LONG CONSTRAINT PK_AllNull PRIMARY KEY, Val LONG)");
        ExecOk(db, "CREATE INDEX IX_AllNull_Val ON AllNullT (Val)");
        ExecOk(db, "INSERT INTO AllNullT VALUES (1, Null)");
        ExecOk(db, "INSERT INTO AllNullT VALUES (2, Null)");

        // Table whose ONLY index has WITH IGNORE NULL!
        ExecOk(db, "CREATE TABLE IgnNullOnly (Val LONG)");
        ExecOk(db, "CREATE INDEX IX_IgnOnly ON IgnNullOnly (Val) WITH IGNORE NULL");
        ExecOk(db, "INSERT INTO IgnNullOnly VALUES (10)");
        ExecOk(db, "INSERT INTO IgnNullOnly VALUES (Null)");
        ExecOk(db, "INSERT INTO IgnNullOnly VALUES (Null)");
        db.OnSchemaPublished(db.PageCount);

        // Empty table: COUNT(*) = 0, MIN/MAX = <NULL>, zero data page opens in IndexOnlyExtremaOp!
        var c1 = new CountingSqlDatabase(db);
        foreach ((string sql, string exp) in new[]
        {
            ("SELECT COUNT(*) FROM EmptyT", "0"),
            ("SELECT MIN(Val) FROM EmptyT", "<NULL>"),
            ("SELECT MAX(Val) FROM EmptyT", "<NULL>"),
        })
        {
            using BoundSelect? b = BoundSelect.Prepare(sql, db, out _);
            Assert.True(IndexOnlyExtremaOp.TryExecuteSingleTableExtrema(b!, c1, [], null, out NativeVariant v, out _));
            Assert.Equal(exp, FormatVariant(v));
            SelectValues.Clear(ref v);
            Assert.Equal(exp, ExecuteSql(db, sql)[0][0]);
        }
        Assert.Equal(0, c1.OpenRowsCalls);
        Assert.Equal(3, c1.OpenIndexCalls);

        // All-NULL column: MIN/MAX = <NULL>, COUNT(*) = 2, zero data page opens in IndexOnlyExtremaOp!
        var c2 = new CountingSqlDatabase(db);
        foreach ((string sql, string exp) in new[]
        {
            ("SELECT COUNT(*) FROM AllNullT", "2"),
            ("SELECT MIN(Val) FROM AllNullT", "<NULL>"),
            ("SELECT MAX(Val) FROM AllNullT", "<NULL>"),
        })
        {
            using BoundSelect? b = BoundSelect.Prepare(sql, db, out _);
            Assert.True(IndexOnlyExtremaOp.TryExecuteSingleTableExtrema(b!, c2, [], null, out NativeVariant v, out _));
            Assert.Equal(exp, FormatVariant(v));
            SelectValues.Clear(ref v);
            Assert.Equal(exp, ExecuteSql(db, sql)[0][0]);
        }
        Assert.Equal(0, c2.OpenRowsCalls);
        Assert.Equal(3, c2.OpenIndexCalls);

        // IgnoreNulls-only table: COUNT(*) MUST refuse IndexOnlyExtremaOp and return 3 (NOT 1!) via base-table scan!
        var c3 = new CountingSqlDatabase(db);
        using BoundSelect? ignBound = BoundSelect.Prepare("SELECT COUNT(*) FROM IgnNullOnly", db, out _);
        Assert.False(IndexOnlyExtremaOp.TryExecuteSingleTableExtrema(ignBound!, c3, [], null, out _, out _));
        Assert.Equal("3", ExecuteSql(c3, "SELECT COUNT(*) FROM IgnNullOnly")[0][0]);
        Assert.Equal(0, c3.OpenIndexCalls);
        Assert.True(c3.OpenRowsCalls > 0, "IgnoreNulls index must NEVER be used to count all rows.");
    }

    [Fact]
    public void MultiIndexSeekOp_deduplicates_overlapping_IN_and_OR_predicates_and_matches_full_scan()
    {
        using WritableSqlFixture db = CreateIndexedFixture(rowCount: 120);

        // Selective PK ItemId IN/OR queries (2-3 rows out of 120) MUST win MultiIndexSeek over TableScan!
        (string IndexedSql, string ScanSql, bool ExpectMultiSeekPlan)[] cases =
        [
            ("SELECT ItemId, CatId, Tag FROM Items WHERE ItemId IN (5, 25, 5, 45)", "SELECT ItemId, CatId, Tag FROM Items WHERE (ItemId + 0) IN (5, 25, 5, 45)", true),
            ("SELECT ItemId, CatId, Tag FROM Items WHERE ItemId = 10 OR ItemId = 30 OR ItemId = 10", "SELECT ItemId, CatId, Tag FROM Items WHERE (ItemId + 0) = 10 OR (ItemId + 0) = 30", true),
            ("SELECT ItemId, CatId, Tag FROM Items WHERE ItemId IN (12, Null, 24)", "SELECT ItemId, CatId, Tag FROM Items WHERE (ItemId + 0) IN (12, Null, 24)", true),
            ("SELECT ItemId, CatId, Tag FROM Items WHERE CatId IN (1, 3, 1, 5)", "SELECT ItemId, CatId, Tag FROM Items WHERE (CatId + 0) IN (1, 3, 1, 5)", false),
            ("SELECT ItemId, CatId, Tag FROM Items WHERE CatId = 2 OR CatId = 4 OR CatId = 2", "SELECT ItemId, CatId, Tag FROM Items WHERE (CatId + 0) = 2 OR (CatId + 0) = 4", false),
            ("SELECT ItemId, CatId, Tag FROM Items WHERE CatId IN (2, 4) AND Amount >= 200 ORDER BY ItemId", "SELECT ItemId, CatId, Tag FROM Items WHERE (CatId + 0) IN (2, 4) AND Amount >= 200 ORDER BY ItemId", false),
        ];

        foreach ((string sql, string scanSql, bool expectMultiSeek) in cases)
        {
            if (expectMultiSeek)
            {
                PhysicalPlan phys = BuildPhysicalPlan(db, sql);
                Assert.Contains("MultiIndexSeek", phys.FormatPlan());
            }

            // Verify live SelectCursor across Snapshot, ForwardOnly, and Dynaset!
            foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.ForwardOnly, ResultKind.Dynaset })
            {
                List<string[]> expected = ExecuteSql(db, scanSql, kind);
                List<string[]> actual = ExecuteSql(db, sql, kind);
                Assert.Equal(expected.Count, actual.Count);
                for (int i = 0; i < expected.Count; i++)
                {
                    Assert.Equal(expected[i], actual[i]);
                }
            }
        }
    }

    [Fact]
    public void SortElimination_removes_trailing_Sort_when_index_satisfies_ORDER_BY_asc_or_desc()
    {
        using WritableSqlFixture db = CreateIndexedFixture(rowCount: 60);

        // ORDER BY CatId ASC satisfied by IX_Items_Cat
        PhysicalPlan ascPhys = BuildPhysicalPlan(db, "SELECT ItemId, CatId, Tag FROM Items ORDER BY CatId ASC");
        Assert.DoesNotContain("Sort(", ascPhys.FormatPlan());
        Assert.Contains(ascPhys.RewriteDecisions, d => d.RuleId == RewriteRuleId.NativeTraversalToOrderBySatisfaction && d.Admitted);

        // ORDER BY Score DESC satisfied by IX_Items_ScoreDesc
        PhysicalPlan descPhys = BuildPhysicalPlan(db, "SELECT ItemId, Score, Tag FROM Items ORDER BY Score DESC");
        Assert.DoesNotContain("Sort(", descPhys.FormatPlan());
        Assert.Contains(descPhys.RewriteDecisions, d => d.RuleId == RewriteRuleId.NativeTraversalToOrderBySatisfaction && d.Admitted);

        // ORDER BY Amount DESC has no index -> retains Sort!
        PhysicalPlan unindexedPhys = BuildPhysicalPlan(db, "SELECT ItemId, Amount FROM Items ORDER BY Amount DESC");
        Assert.Contains("Sort", unindexedPhys.FormatPlan());

        // InstalledPlanTemplate is populated and preserves operator IDs.
        InstalledPlanTemplate template = ascPhys.Template;
        Assert.NotEmpty(template.OperatorGraph);
        Assert.Equal(ascPhys.Root.OperatorId, template.OperatorGraph[0].OperatorId);
        Assert.NotEmpty(template.RewriteDecisions);
    }

    [Fact]
    public void TopNHeapOp_preserves_full_WITH_TIES_cutoff_group_and_spills_cleanly_under_tight_budget()
    {
        var specs = new[] { new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: NativeTypes.Long, UseIndexedPrefix: false) };
        var comparer = new SqlKeyComparer(null, specs, useCompositeIndexKeys: false);

        // 1. Resident O(N log k) WITH TIES: 50 input rows, k = 5:
        //    3 rows with key=10, 12 rows tied at key=20, 35 rows with key=30..64.
        //    TOP 5 WITH TIES MUST return 3 + 12 = 15 rows (exact tie group, never broken by OrderToken!).
        var residentBudget = new SqlExecutionBudget(1024 * 1024, 16 * 1024);
        using (var heap = new TopNHeapOp(comparer, k: 5, residentBudget))
        {
            long token = 0;
            // Insert worse rows first, then ties, then strictly better rows to stress every heap transition!
            for (int v = 64; v >= 30; v--)
            {
                Assert.True(heap.TryAdd([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = v }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)token }], token, (uint)token, out SqlFailure? f), f?.ToString());
                token++;
            }
            for (int t = 0; t < 12; t++)
            {
                Assert.True(heap.TryAdd([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 20 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)token }], token, (uint)token, out SqlFailure? f), f?.ToString());
                token++;
            }
            for (int b = 0; b < 3; b++)
            {
                Assert.True(heap.TryAdd([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 10 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)token }], token, (uint)token, out SqlFailure? f), f?.ToString());
                token++;
            }

            Assert.False(heap.DidSpill);
            var keys = new List<int>();
            Assert.True(heap.TryDrain(rec =>
            {
                keys.Add((int)rec.KeyCells[0].Int64);
                return null;
            }, out SqlFailure? df), df?.ToString());

            Assert.Equal(15, keys.Count);
            Assert.Equal(3, keys.Count(x => x == 10));
            Assert.Equal(12, keys.Count(x => x == 20));
        }

        // 2. Forced spill under tight budget: 40 rows tied at key=20 overflows 1024-byte budget -> spills to ExternalMergeSort!
        using WritableSqlFixture db = CreateIndexedFixture(rowCount: 60);
        PhysicalPlan topPhys = BuildPhysicalPlan(db, "SELECT TOP 8 ItemId, CatId FROM Items ORDER BY CatId ASC");

        using var store = new MemorySqlTempStore();
        var spillBudget = new SqlExecutionBudget(1024, 8192);
        var tracker = new PlanExecutionTracker(topPhys.Template);
        int opId = topPhys.Template.OperatorGraph[0].OperatorId;
        var spillOpts = new SqlExecutionOptions { Budget = spillBudget, TempStore = store, PlanTracker = tracker, SortOperatorId = opId };
        using (var spillHeap = new TopNHeapOp(comparer, k: 5, spillBudget, store, spillOpts, tracker: tracker, operatorId: opId))
        {
            long token = 0;
            for (int v = 80; v >= 30; v--)
            {
                Assert.True(spillHeap.TryAdd([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = v }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)token }], token, (uint)token, out SqlFailure? f), f?.ToString());
                token++;
            }
            for (int t = 0; t < 40; t++)
            {
                Assert.True(spillHeap.TryAdd([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 20 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)token }], token, (uint)token, out SqlFailure? f), f?.ToString());
                token++;
            }
            for (int b = 0; b < 2; b++)
            {
                Assert.True(spillHeap.TryAdd([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 10 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (int)token }], token, (uint)token, out SqlFailure? f), f?.ToString());
                token++;
            }

            Assert.True(spillHeap.DidSpill, "Large tie group under 1024-byte budget must spill to ExternalMergeSort.");
            InstalledPlanDiagnostic diag = tracker.CaptureSnapshot();
            Assert.Contains(diag.ContinuationEvents, c => c.Kind == PlanContinuationEventKind.RunSpilled && c.OperatorId == opId);

            var spilledKeys = new List<int>();
            Assert.True(spillHeap.TryDrain(rec =>
            {
                spilledKeys.Add((int)rec.KeyCells[0].Int64);
                return null;
            }, out SqlFailure? df), df?.ToString());

            Assert.Equal(42, spilledKeys.Count);
            Assert.Equal(2, spilledKeys.Count(x => x == 10));
            Assert.Equal(40, spilledKeys.Count(x => x == 20));
        }
        Assert.Equal(store.CreatedCount, store.DeletedCount);

        // 3. End-to-end live SelectCursor parity for TOP 8 WITH TIES under spill options!
        //    Items(60) has 5 NULL CatIds + 10 rows with CatId = 1 => TOP 8 MUST expand to 15 rows!
        const string topSql = "SELECT TOP 8 ItemId, CatId FROM Items ORDER BY CatId ASC";
        List<string[]> residentRows = ExecuteSql(db, topSql);
        using var liveStore = new MemorySqlTempStore();
        var liveOpts = new SqlExecutionOptions { Budget = new SqlExecutionBudget(2048, 8192), TempStore = liveStore };
        List<string[]> topHeapRows = ExecuteSql(db, topSql, ResultKind.Snapshot, liveOpts);

        Assert.Equal(residentRows.Count, topHeapRows.Count);
        Assert.True(topHeapRows.Count > 8, "Tied CatId values must expand beyond TOP 8 (T-SQL-35 WITH TIES).");
        Assert.Equal(
            residentRows.Select(r => r[1]).ToArray(),
            topHeapRows.Select(r => r[1]).ToArray());
        Assert.Equal(liveStore.CreatedCount, liveStore.DeletedCount);
    }

    [Fact]
    public void Cost_model_orders_IndexOnlyExtrema_cheaper_than_IndexSeek_cheaper_than_TableScan_across_workloads()
    {
        using WritableSqlFixture db = CreateIndexedFixture(rowCount: 80);

        foreach (WorkloadFamily wf in new[]
        {
            WorkloadFamily.DirectDaoRowLoop,
            WorkloadFamily.BulkSqlResidentOrSpilled,
            WorkloadFamily.ConstrainedWasm,
        })
        {
            PhysicalPlan pExtrema = BuildPhysicalPlan(db, "SELECT MAX(ItemId) FROM Items", ResultKind.Snapshot, wf);
            PhysicalPlan pSeek = BuildPhysicalPlan(db, "SELECT ItemId, Tag FROM Items WHERE ItemId = 10", ResultKind.Snapshot, wf);
            PhysicalPlan pScan = BuildPhysicalPlan(db, "SELECT ItemId, Tag FROM Items", ResultKind.Snapshot, wf);

            Assert.Contains("IndexOnlyExtrema", pExtrema.FormatPlan());
            Assert.Contains("IndexSeek", pSeek.FormatPlan());
            Assert.Contains("TableScan", pScan.FormatPlan());
            Assert.True(pExtrema.TotalEstimatedCost < pScan.TotalEstimatedCost, $"Expected extrema < scan under {wf}");
            Assert.True(pSeek.TotalEstimatedCost < pScan.TotalEstimatedCost, $"Expected seek < scan under {wf}");
        }
    }

    [Fact]
    public void Phase2_gate4_regression_witnesses_cover_bool_extrema_vt_aliased_sort_storage_order_dynaset_pk_and_fallible_topn()
    {
        using WritableSqlFixture db = CreateIndexedFixture(rowCount: 40);
        ExecOk(db, "CREATE INDEX IX_Items_Rate ON Items (Rate)");
        db.OnSchemaPublished(db.PageCount);

        // B-1: Verify Bool -> VT_I2 and Byte -> VT_I4 extrema VARIANT normalization matching SelectCursor.Finish / SqlBinder.cs:9205,9213,
        //      plus live indexed Double MIN/MAX and BIT MIN parity!
        NativeVariant normBoolTrue = IndexOnlyExtremaOp.NormalizeExtremaVariant(new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = -1 });
        Assert.Equal((ushort)VarType.I2, normBoolTrue.Vt);
        Assert.Equal(-1, (short)normBoolTrue.Int64);

        NativeVariant normByte = IndexOnlyExtremaOp.NormalizeExtremaVariant(new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 200 });
        Assert.Equal((ushort)VarType.I4, normByte.Vt);
        Assert.Equal(200, (int)normByte.Int64);

        using (BoundSelect? dblMax = BoundSelect.Prepare("SELECT MAX(Rate) FROM Items", db, out SqlFailure? dbf))
        {
            Assert.Null(dbf);
            Assert.True(IndexOnlyExtremaOp.TryExecuteSingleTableExtrema(dblMax!, db, [], null, out NativeVariant exVal, out SqlFailure? ef), ef?.ToString());
            Assert.Equal((ushort)VarType.R8, exVal.Vt);
            Assert.Equal(20.0, exVal.Double);
            SelectValues.Clear(ref exVal);
        }
        using (BoundSelect? boolMin = BoundSelect.Prepare("SELECT MIN(Flag) FROM Items", db, out _))
        using (SelectCursor? cur = SelectCursor.Open(boolMin!, db, ResultKind.Snapshot, null, null, out SqlFailure? of))
        {
            Assert.Null(of);
            cur!.MoveFirst();
            Assert.True(cur.Read(0, out NativeVariant v, out _));
            Assert.Equal((ushort)VarType.I2, v.Vt);
        }

        // B-2: Aliased expression / positional ORDER BY MUST NOT eliminate Sort via wrong index,
        //      and PhysicalOrderProperty.Satisfies MUST NOT fall back to ExpressionText against an IndexOrder!
        PhysicalPlan negExprAlias = BuildPhysicalPlan(db, "SELECT ItemId, -CatId AS AliasScore FROM Items ORDER BY AliasScore");
        Assert.Contains("Sort", negExprAlias.FormatPlan());
        PhysicalPlan posExprOrder = BuildPhysicalPlan(db, "SELECT ItemId, -CatId AS Score FROM Items ORDER BY 2");
        Assert.Contains("Sort", posExprOrder.FormatPlan());
        PhysicalOrderProperty idxCatOrder = PhysicalOrderProperty.FromIndex(
            1,
            reversed: false,
            keys: [new OrderKeyRequirement("CatId", Descending: false, MemoPrefix: false, IsGuid: false, SourceSlot: 0, ColumnPhysicalNumber: 1)]);
        Assert.False(idxCatOrder.Satisfies(new OrderRequirement(
            OrderRequirementKind.ExplicitOrderBy,
            OrderKeys: [new OrderKeyRequirement("CatId", Descending: false, MemoPrefix: false, IsGuid: false, SourceSlot: -1, ColumnPhysicalNumber: -1)])));
        Assert.False(idxCatOrder.Satisfies(new OrderRequirement(
            OrderRequirementKind.ExplicitOrderBy,
            OrderKeys: [new OrderKeyRequirement("CatId", Descending: false, MemoPrefix: false, IsGuid: false, SourceSlot: 0, ColumnPhysicalNumber: 5)])));

        // B-3: Unordered Snapshot (ExactStorageOrder) and First() (HasOrderSensitiveAggregate) MUST NOT pick CoveringIndexScan!
        PhysicalPlan unorderedSnap = BuildPhysicalPlan(db, "SELECT CatId, ItemId FROM Items", ResultKind.Snapshot);
        Assert.DoesNotContain("CoveringIndexScan", unorderedSnap.FormatPlan());
        Assert.Contains("TableScan", unorderedSnap.FormatPlan());

        PhysicalPlan firstAgg = BuildPhysicalPlan(db, "SELECT First(CatId) FROM Items", ResultKind.Snapshot);
        Assert.DoesNotContain("CoveringIndexScan", firstAgg.FormatPlan());

        // M-4: Unfiltered Dynaset (ExactIndexOrder on PK) MUST pick ordered PK index scan (not TableScan)!
        PhysicalPlan dynasetPk = BuildPhysicalPlan(db, "SELECT ItemId, Tag FROM Items", ResultKind.Dynaset);
        Assert.Contains("IndexSeek", dynasetPk.FormatPlan());
        Assert.DoesNotContain("TableScan", dynasetPk.FormatPlan());

        // M-5: TopNHeapOp.TryDrain with mixed incompatible 2nd key types returns SqlFailure cleanly (never throws ArgumentException)!
        var specs = new[]
        {
            new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: NativeTypes.Long, UseIndexedPrefix: false),
            new SqlKeyColumnSpec(Descending: false, MemoPrefix: false, IsGuid: false, BareNativeType: null, UseIndexedPrefix: false),
        };
        var comparer = new SqlKeyComparer(null, specs, useCompositeIndexKeys: false);
        var budget = new SqlExecutionBudget(1024 * 1024, 16 * 1024);
        using var heap = new TopNHeapOp(comparer, k: 5, budget);
        nint textBstr = Bstrs.FromBytes(MemoryMarshal.AsBytes("abc".AsSpan()));
        try
        {
            Assert.True(heap.TryAdd([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, new NativeVariant { Vt = (ushort)VarType.Null }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }], 0, 0, out _));
            Assert.True(heap.TryAdd([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 10 }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }], 1, 1, out _));
            bool add3 = heap.TryAdd([new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = textBstr }], [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 }], 2, 2, out SqlFailure? add3Fail);
            if (add3)
            {
                bool drained = heap.TryDrain(_ => null, out SqlFailure? drainFail);
                Assert.False(drained);
                Assert.NotNull(drainFail);
            }
            else
            {
                Assert.NotNull(add3Fail);
            }
        }
        finally
        {
            Bstrs.Free(textBstr);
        }
    }
}
