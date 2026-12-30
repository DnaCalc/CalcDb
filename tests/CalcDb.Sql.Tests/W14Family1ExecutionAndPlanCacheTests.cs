using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Execution;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave R5 Track A verification suite (Master Plan §§5.3–5.4, Book v1.3 <c>RC-66</c>, II-11 §§3–4, 32–33,
/// <c>C-8</c>, <c>H-4</c>, <c>Perf-7</c>, <c>Perf-9</c>, <c>T-SQL-19</c>): verifies Family 1 live
/// <see cref="IPhysicalOperator"/> execution (<see cref="TableScanOp"/>, <see cref="IndexSeekOp"/>,
/// <see cref="MultiIndexSeekOp"/>, <see cref="CoveringIndexScanOp"/>, <see cref="IndexOnlyExtremaOp"/>,
/// <see cref="FilterOp"/>, <see cref="ProjectOp"/>, <see cref="ComplexUnnestOp"/>), pooled <see cref="RowBatch"/>
/// <see cref="IPhysicalOperator.PullBatch"/>, <see cref="PreparedPlanCache"/> <see cref="CompiledQueryTemplate"/>
/// reuse + <c>H-4</c> cardinality-bucket invalidation, and <see cref="DomainEvaluator"/> compiled
/// <see cref="ExpressionProgram"/> caching.
/// </summary>
public sealed unsafe class W14Family1ExecutionAndPlanCacheTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private const string R81MvfRelPath =
        "evidence/r-q81-ready-gate/mvf-join-on-value-and-helper-query-flags-accdb/r-q81-ready-gate.mvf-join-on-value-and-helper-query-flags-accdb.be9be34e8c.a1.json";

    private sealed class CountingSqlDatabase(ISqlDatabase inner) : ISqlDatabase
    {
        public int OpenRowsCalls { get; private set; }
        public int OpenIndexCalls { get; private set; }

        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => inner.IsQuery(name);
        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);
        public ExpressionContext Context => inner.Context;
        public bool IsSystemTable(string name, TableDefinition table) => inner.IsSystemTable(name, table);
        public long SchemaGeneration => inner.SchemaGeneration;
        public PreparedPlanCache? PlanCache => inner.PlanCache;
        public IReadOnlyList<ComplexColumnInfo>? ComplexColumns(string tableName, TableDefinition table, out string? failure) =>
            inner.ComplexColumns(tableName, table, out failure);
        public TableDefinition? OpenComplexFlatTable(int flatTableId, out string? failure) =>
            inner.OpenComplexFlatTable(flatTableId, out failure);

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

    private static WritableSqlFixture CreateFixture(int orderCount = 60)
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        ExecOk(db, "CREATE TABLE Orders (OrderId LONG CONSTRAINT PK_Orders PRIMARY KEY, CustId LONG, Amount LONG, Tag TEXT(20), Active BIT)");
        ExecOk(db, "CREATE INDEX IX_Orders_CustId ON Orders (CustId)");
        ExecOk(db, "CREATE INDEX IX_Orders_Tag ON Orders (Tag)");
        ExecOk(db, "CREATE INDEX IX_Orders_Cust_Order ON Orders (CustId, OrderId)");

        for (int i = 1; i <= orderCount; i++)
        {
            int cust = ((i - 1) % 10) + 1;
            string tag = i % 2 == 0 ? $"'Tag{i % 7}'" : $"'TAG{i % 7}'";
            string active = i % 2 == 0 ? "True" : "False";
            ExecOk(db, $"INSERT INTO Orders VALUES ({i}, {cust}, {i * 10}, {tag}, {active})");
        }
        db.OnSchemaPublished(db.PageCount);
        return db;
    }

    private static List<string[]> ReadAllRows(SelectCursor cursor)
    {
        var rows = new List<string[]>();
        cursor.MoveFirst();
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
        VarType.UI1 => ((byte)v.Int64).ToString(CultureInfo.InvariantCulture),
        VarType.I2 => ((short)v.Int64).ToString(CultureInfo.InvariantCulture),
        VarType.I4 => ((int)v.Int64).ToString(CultureInfo.InvariantCulture),
        VarType.I8 => v.Int64.ToString(CultureInfo.InvariantCulture),
        VarType.Bool => v.Int64 != 0 ? "True" : "False",
        VarType.Currency => (v.Int64 / 10000m).ToString("0.####", CultureInfo.InvariantCulture),
        VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64).ToString("G9", CultureInfo.InvariantCulture),
        VarType.R8 => v.Double.ToString("G15", CultureInfo.InvariantCulture),
        VarType.Date => v.Double.ToString("G15", CultureInfo.InvariantCulture),
        VarType.Bstr => v.Pointer == 0 ? "" : MemoryMarshal.Cast<byte, char>(Bstrs.Bytes(v.Pointer)).ToString(),
        VarType.Array | VarType.UI1 when v.Pointer != 0 => FormatBinary(v.Pointer),
        _ => $"{(VarType)v.Vt}:{v.Int64}",
    };

    private static string FormatBinary(nint sa)
    {
        (int lower, int count) = SafeArrays.Shape(sa)[0];
        if (count == 0)
        {
            return "0x";
        }
        var span = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(sa, lower), count);
        return "0x" + Convert.ToHexStringLower(span);
    }

    private static NativeVariant IntParam(int value) =>
        new() { Vt = (ushort)VarType.I4, Int64 = value };

    private static NativeVariant ShortParam(short value) =>
        new() { Vt = (ushort)VarType.I2, Int64 = value };

    private static NativeVariant NullParam() =>
        new() { Vt = (ushort)VarType.Null };

    // =========================================================================
    // 1. TableScanOp + FilterOp + ProjectOp (bare-column fast path, 5 flags, coercer, T-SQL-19)
    // =========================================================================

    [Fact]
    public void TableScan_Filter_Project_live_pipeline_preserves_bare_fast_path_flags_coercion_and_TSQL19_error_timing()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 12);

        // 1a. Live Family 1 TableScan + Filter + Project through PhysicalPlanBuilder
        const string sql = "SELECT OrderId, Active, Amount * 2 AS Doubled, MidB('abcd', 2) AS OddTrunc, Switch(OrderId = 1, Null, OrderId = 2, 7, True, False) AS BinSw FROM Orders WHERE Amount >= 30";
        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);

        OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(bound!, db, ResultKind.Snapshot));
        PhysicalPlan phys = new AccessPathSelector().Plan(opt);
        Assert.True(PhysicalPlanBuilder.TryBuildFamily1(phys.Root, bound!, db, out IPhysicalOperator? op, out Family1PipelineInfo info, includeProjectOp: true));
        Assert.NotNull(op);
        ProjectOp projOp = Assert.IsType<ProjectOp>(op);
        // OrderId and Active both use the zero-VM bare-column fast path (Perf-9)!
        Assert.True(projOp.DirectFastPathColumnCount >= 2, $"Expected >= 2 direct fast-path columns, got {projOp.DirectFastPathColumnCount}");

        using (op)
        {
            var ctx = new PhysicalExecutionContext(db, bound!, ResultKind.Snapshot);
            Assert.True(op.Open(ctx, out SqlFailure? openFail), openFail?.ToString());
            int count = 0;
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
                Assert.NotNull(row.MaterializedFlags);
                // Verify C-8 ColumnSemanticFlags propagated: OrderId has StoredField, Active has StoredField | Boolean!
                Assert.True((row.MaterializedFlags![0] & ColumnSemanticFlags.StoredField) != 0);
                Assert.True((row.MaterializedFlags[1] & (ColumnSemanticFlags.StoredField | ColumnSemanticFlags.Boolean)) == (ColumnSemanticFlags.StoredField | ColumnSemanticFlags.Boolean));
                // Odd-byte BSTR MidB('abcd', 2) truncated to 6 bytes (3 chars) by SelectProjectionCoercer!
                Assert.Equal((ushort)VarType.Bstr, row.MaterializedValues![3].Vt);
                Assert.Equal(6, Bstrs.Bytes(row.MaterializedValues[3].Pointer).Length);
                // Switch with Null arm coerced to dbBinary (VT_ARRAY|VT_UI1) by SelectProjectionCoercer!
                Assert.Equal((ushort)(VarType.Array | VarType.UI1), row.MaterializedValues[4].Vt);

                CoveringIndexKeyDecoder.ClearDecoded(row.MaterializedValues);
                count++;
            }
            Assert.Equal(10, count); // Orders 3..12 (Amount 30..120)
        }

        // 1b. Bit parameter projection coercion (VT_I2 -> VT_BOOL) via SelectCursor.Open
        using BoundSelect? bitParamBound = BoundSelect.Prepare("PARAMETERS [pb] Bit; SELECT OrderId, [pb] AS P FROM Orders WHERE OrderId = 1", db, out SqlFailure? bfBit);
        Assert.Null(bfBit);
        using (SelectCursor? bitCursor = SelectCursor.Open(bitParamBound!, db, ResultKind.Snapshot, [ShortParam(-1)], out SqlFailure? ofBit))
        {
            Assert.Null(ofBit);
            bitCursor!.MoveFirst();
            Assert.True(bitCursor.Read(1, out NativeVariant pv, out SqlFailure? rf));
            Assert.Null(rf);
            Assert.Equal((ushort)VarType.Bool, pv.Vt);
            Assert.Equal(-1, (short)pv.Int64);
        }

        // 1c. T-SQL-19 incremental lazy error timing: row-2 WHERE divide-by-zero MUST NOT fail at Open!
        using BoundSelect? errBound = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE 1 / (OrderId - 2) <> 0", db, out SqlFailure? bfErr);
        Assert.Null(bfErr);
        using (SelectCursor? errCursor = SelectCursor.Open(errBound!, db, ResultKind.Snapshot, null, out SqlFailure? openErr))
        {
            // Row 1 (OrderId = 1): 1 / -1 = -1 <> 0 matches at Open! Row 2 error MUST NOT fire yet!
            Assert.Null(openErr);
            Assert.NotNull(errCursor);
            Assert.True(errCursor!.ExecutedFamily1Pipeline);
            errCursor.MoveFirst();
            Assert.False(errCursor.Eof);
            Assert.True(errCursor.Read(0, out NativeVariant r0, out SqlFailure? r0Fail));
            Assert.Null(r0Fail);
            Assert.Equal(1, (int)r0.Int64);

            // Advancing past row 1 hits row 2 (OrderId = 2 -> 1/0) and surfaces ACE 11 (Division by zero) on Fetch!
            errCursor.MoveNext();
            Assert.NotNull(errCursor.FetchFailure);
            Assert.Equal(11, errCursor.FetchFailure!.Number);
        }
    }

    // =========================================================================
    // 2. Live Parameterized IndexSeekOp (equality, range, pure expression, NULL)
    // =========================================================================

    [Fact]
    public void Parameterized_IndexSeekOp_executes_live_via_SelectCursor_for_equality_range_pure_expr_and_null()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 60);

        // 2a. Equality seek: WHERE CustId = [p]
        using BoundSelect? eqBound = BoundSelect.Prepare("PARAMETERS [p] Long; SELECT OrderId, Tag FROM Orders WHERE CustId = [p]", db, out SqlFailure? bfEq);
        Assert.Null(bfEq);

        for (int cust = 1; cust <= 5; cust++)
        {
            using SelectCursor? cur = SelectCursor.Open(eqBound!, db, ResultKind.Snapshot, [IntParam(cust)], out SqlFailure? ofEq);
            Assert.Null(ofEq);
            Assert.True(cur!.ExecutedFamily1Pipeline);
            InstalledPlanDiagnostic diag = cur.CaptureInstalledPlanDiagnostic();
            InstalledOperatorNode seekNode = Assert.Single(diag.OperatorGraph, static n => n.Kind == PlanOperatorKind.IndexSeek);
            Assert.True(diag.ExecutedIndexSeek(seekNode.OperatorId));

            List<string[]> rows = ReadAllRows(cur);
            Assert.Equal(6, rows.Count); // 60 orders / 10 customers = 6 each
            Assert.All(rows, r => Assert.Equal(cust, ((int.Parse(r[0], CultureInfo.InvariantCulture) - 1) % 10) + 1));
        }

        // 2b. Parameterized range seek: WHERE OrderId >= [lo] AND OrderId <= [hi]
        using BoundSelect? rngBound = BoundSelect.Prepare("PARAMETERS [lo] Long, [hi] Long; SELECT OrderId, Tag FROM Orders WHERE OrderId >= [lo] AND OrderId <= [hi]", db, out SqlFailure? bfRng);
        Assert.Null(bfRng);
        using (SelectCursor? rngCur = SelectCursor.Open(rngBound!, db, ResultKind.Snapshot, [IntParam(15), IntParam(22)], out SqlFailure? ofRng))
        {
            Assert.Null(ofRng);
            Assert.True(rngCur!.ExecutedFamily1Pipeline);
            InstalledPlanDiagnostic diag = rngCur.CaptureInstalledPlanDiagnostic();
            InstalledOperatorNode seekNode = Assert.Single(diag.OperatorGraph, static n => n.Kind == PlanOperatorKind.IndexSeek);
            Assert.True(diag.ExecutedIndexSeek(seekNode.OperatorId));

            List<string[]> rows = ReadAllRows(rngCur);
            Assert.Equal(8, rows.Count);
            Assert.Equal("15", rows[0][0]);
            Assert.Equal("22", rows[^1][0]);
        }

        // 2c. Pure expression bound: WHERE OrderId = [p] + 10
        using BoundSelect? exprBound = BoundSelect.Prepare("PARAMETERS [p] Long; SELECT OrderId, Tag FROM Orders WHERE OrderId = [p] + 10", db, out SqlFailure? bfExpr);
        Assert.Null(bfExpr);
        using (SelectCursor? exprCur = SelectCursor.Open(exprBound!, db, ResultKind.Snapshot, [IntParam(7)], out SqlFailure? ofExpr))
        {
            Assert.Null(ofExpr);
            List<string[]> rows = ReadAllRows(exprCur!);
            string[] only = Assert.Single(rows);
            Assert.Equal("17", only[0]);
        }

        // 2d. NULL parameter bound: WHERE CustId = [p] with Null returns 0 rows cleanly!
        using (SelectCursor? nullCur = SelectCursor.Open(eqBound!, db, ResultKind.Snapshot, [NullParam()], out SqlFailure? ofNull))
        {
            Assert.Null(ofNull);
            Assert.Empty(ReadAllRows(nullCur!));
        }
    }

    // =========================================================================
    // 3. Live Parameterized MultiIndexSeekOp (IN / OR with deduplication)
    // =========================================================================

    [Fact]
    public void Parameterized_MultiIndexSeekOp_deduplicates_overlapping_keys_and_preserves_storage_order()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 60);

        // Overlapping parameters: IN (3, 7, 3) -> must NOT duplicate CustId=3 rows!
        using BoundSelect? inBound = BoundSelect.Prepare(
            "PARAMETERS [p1] Long, [p2] Long, [p3] Long; SELECT OrderId, CustId, Tag FROM Orders WHERE CustId IN ([p1], [p2], [p3])",
            db,
            out SqlFailure? bfIn);
        Assert.Null(bfIn);

        using (SelectCursor? cur = SelectCursor.Open(inBound!, db, ResultKind.Snapshot, [IntParam(3), IntParam(7), IntParam(3)], out SqlFailure? ofIn))
        {
            Assert.Null(ofIn);
            Assert.True(cur!.ExecutedFamily1Pipeline);
            List<string[]> rows = ReadAllRows(cur);
            Assert.Equal(12, rows.Count); // 6 rows for CustId=3 + 6 rows for CustId=7, zero duplicates!
            int[] ids = rows.Select(r => int.Parse(r[0], CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal(ids.Distinct().Count(), ids.Length);
            Assert.Equal(ids.Order().ToArray(), ids); // Storage order!
        }

        // OR form with NULL parameter: CustId = 2 OR CustId = Null -> only CustId=2 rows!
        using BoundSelect? orBound = BoundSelect.Prepare(
            "PARAMETERS [p1] Long, [p2] Long; SELECT OrderId, CustId, Tag FROM Orders WHERE CustId = [p1] OR CustId = [p2]",
            db,
            out SqlFailure? bfOr);
        Assert.Null(bfOr);
        using (SelectCursor? orCur = SelectCursor.Open(orBound!, db, ResultKind.Snapshot, [IntParam(2), NullParam()], out SqlFailure? ofOr))
        {
            Assert.Null(ofOr);
            List<string[]> rows = ReadAllRows(orCur!);
            Assert.Equal(6, rows.Count);
            Assert.All(rows, r => Assert.Equal("2", r[1]));
        }
    }

    // =========================================================================
    // 4. Live CoveringIndexScanOp (0 OpenRows vs non-covering Text query) & IndexOnlyExtremaOp
    // =========================================================================

    [Fact]
    public void Live_CoveringIndexScanOp_and_IndexOnlyExtremaOp_touch_zero_base_data_pages_while_lossy_Text_reads_base_rows()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 60);

        // 4a. Covering PK ordered query: 0 OpenRows calls, 1 OpenIndex call!
        var countingCov = new CountingSqlDatabase(db);
        using (BoundSelect? covBound = BoundSelect.Prepare("SELECT OrderId FROM Orders ORDER BY OrderId", countingCov, out SqlFailure? bfCov))
        {
            Assert.Null(bfCov);
            using SelectCursor? cur = SelectCursor.Open(covBound!, countingCov, ResultKind.Snapshot, null, out SqlFailure? ofCov);
            Assert.Null(ofCov);
            Assert.True(cur!.ExecutedCoveringIndexScan);
            List<string[]> rows = ReadAllRows(cur);
            Assert.Equal(60, rows.Count);
            Assert.Equal("1", rows[0][0]);
            Assert.Equal("60", rows[^1][0]);
            Assert.Equal(0, countingCov.OpenRowsCalls);
            Assert.Equal(1, countingCov.OpenIndexCalls);
        }

        // 4b. Parameterized covering point lookup: SELECT OrderId FROM Orders WHERE OrderId = [p] -> 0 OpenRows calls!
        var countingCovParam = new CountingSqlDatabase(db);
        using (BoundSelect? covParamBound = BoundSelect.Prepare("PARAMETERS [p] Long; SELECT OrderId FROM Orders WHERE OrderId = [p]", countingCovParam, out SqlFailure? bfCp))
        {
            Assert.Null(bfCp);
            using SelectCursor? cur = SelectCursor.Open(covParamBound!, countingCovParam, ResultKind.Snapshot, [IntParam(42)], out SqlFailure? ofCp);
            Assert.Null(ofCp);
            Assert.True(cur!.ExecutedCoveringIndexScan);
            List<string[]> rows = ReadAllRows(cur);
            string[] only = Assert.Single(rows);
            Assert.Equal("42", only[0]);
            Assert.Equal(0, countingCovParam.OpenRowsCalls);
            Assert.Equal(1, countingCovParam.OpenIndexCalls);
        }

        // 4c. Non-covering lossy Text index query: SELECT Tag FROM Orders ORDER BY Tag MUST read base rows (OpenRowsCalls == 1)!
        var countingText = new CountingSqlDatabase(db);
        using (BoundSelect? textBound = BoundSelect.Prepare("SELECT Tag FROM Orders ORDER BY Tag", countingText, out SqlFailure? bfTxt))
        {
            Assert.Null(bfTxt);
            using SelectCursor? cur = SelectCursor.Open(textBound!, countingText, ResultKind.Snapshot, null, out SqlFailure? ofTxt);
            Assert.Null(ofTxt);
            Assert.False(cur!.ExecutedCoveringIndexScan);
            List<string[]> rows = ReadAllRows(cur);
            Assert.Equal(60, rows.Count);
            Assert.Equal(1, countingText.OpenRowsCalls);
            // Exact mixed-case spelling preserved from base data pages (not folded by lossy index keys)!
            Assert.Contains(rows, static r => r[0] == "Tag0");
            Assert.Contains(rows, static r => r[0] == "TAG0");
        }

        // 4d. Live IndexOnlyExtremaOp (MIN, MAX, COUNT(*)): 0 OpenRows calls!
        foreach ((string sql, string expected) in new[]
        {
            ("SELECT MIN(OrderId) FROM Orders", "1"),
            ("SELECT MAX(OrderId) FROM Orders", "60"),
            ("SELECT COUNT(*) FROM Orders", "60"),
        })
        {
            var countingExt = new CountingSqlDatabase(db);
            using BoundSelect? extBound = BoundSelect.Prepare(sql, countingExt, out SqlFailure? bfExt);
            Assert.Null(bfExt);
            using SelectCursor? cur = SelectCursor.Open(extBound!, countingExt, ResultKind.Snapshot, null, out SqlFailure? ofExt);
            Assert.Null(ofExt);
            List<string[]> rows = ReadAllRows(cur!);
            string[] only = Assert.Single(rows);
            Assert.Equal(expected, only[0]);
            Assert.Equal(0, countingExt.OpenRowsCalls);
            Assert.Equal(1, countingExt.OpenIndexCalls);
        }
    }

    // =========================================================================
    // 5. Live ComplexUnnestOp over real ACE 16 MVF database with parent RowId provenance
    // =========================================================================

    [Fact]
    public void ComplexUnnestOp_expands_MVF_columns_with_parent_RowId_provenance_matching_live_SelectCursor()
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), R81MvfRelPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == "p1" && e.Bytes is { Length: > 0 });
        byte[] dbBytes = Convert.FromHexString(ev.Bytes!);

        using var db = new WritableSqlFixture(dbBytes);
        const string sql = "SELECT BRW_ID, Books.Value AS BVal FROM Borrow";
        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        Assert.Single(bound!.ComplexExpansionList);

        // Live SelectCursor executes Route 1D ComplexUnnestOp!
        List<string[]> liveRows;
        using (SelectCursor? cur = SelectCursor.Open(bound, db, ResultKind.Snapshot, null, out SqlFailure? of))
        {
            Assert.Null(of);
            Assert.True(cur!.ExecutedFamily1Pipeline);
            liveRows = ReadAllRows(cur);
            Assert.NotEmpty(liveRows);
        }

        // Direct ComplexUnnestOp verification: parent RowId provenance is populated and matches exact row count.
        TableDefinition borrowTable = db.Table("Borrow")!;
        SemanticContract contract = SemanticContractClassifier.ClassifySelect(bound, ResultKind.Dynaset);
        var zeroCounts = new EstimatedOperationCounts(0, 0, 0, 0, 0, 0, 0, 0);
        SqlCostBreakdown zeroCost = new SqlCostModel().Estimate(zeroCounts, WorkloadFamily.BulkSqlResidentOrSpilled);
        var scanMeta = new PhysicalPlanNode(1, PhysicalOperatorKind.TableScan, "scan:Borrow", "Borrow", "scan", contract, PhysicalOrderProperty.Storage, borrowTable.RowCount, zeroCounts, zeroCost, []);
        var unnestMeta = scanMeta with { OperatorId = 2, Kind = PhysicalOperatorKind.ComplexUnnest, SegmentId = "unnest:Borrow" };

        using var op = new ComplexUnnestOp(unnestMeta, new TableScanOp(scanMeta, borrowTable), borrowTable, bound.ComplexExpansionList);
        var ctx = new PhysicalExecutionContext(db, bound, ResultKind.Dynaset);
        Assert.True(op.Open(ctx, out SqlFailure? opOpenFail), opOpenFail?.ToString());

        int unnestedCount = 0;
        while (true)
        {
            PullStatus st = op.PullNext(ctx, out PhysicalRow row, out SqlFailure? pullFail);
            Assert.Null(pullFail);
            if (st == PullStatus.End)
            {
                break;
            }
            Assert.Equal(PullStatus.Row, st);
            Assert.NotEqual(default, row.PrimaryRowId);
            Assert.NotNull(row.TupleRowIds);
            Assert.Equal(row.PrimaryRowId, row.TupleRowIds![0]);
            Assert.NotNull(row.MaterializedValues);
            CoveringIndexKeyDecoder.ClearDecoded(row.MaterializedValues!);
            unnestedCount++;
        }
        Assert.Equal(liveRows.Count, unnestedCount);
    }

    // =========================================================================
    // 6. RowBatch PullBatch pooled reuse & deterministic BSTR/SAFEARRAY cleanup
    // =========================================================================

    [Fact]
    public void RowBatch_PullBatch_reuses_pooled_arrays_and_frees_owned_variants_across_batches()
    {
        // Validate capacity guard [64..256]
        Assert.Throws<ArgumentOutOfRangeException>(() => new RowBatch(columnWidth: 2, capacity: 32));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RowBatch(columnWidth: 2, capacity: 512));

        // Direct RowBatch Clear/Dispose with owned BSTR + SAFEARRAY payloads
        var manualBatch = new RowBatch(columnWidth: 2, capacity: 64, includeFlags: true, includeRowIds: true);
        try
        {
            for (int iter = 0; iter < 3; iter++)
            {
                for (int r = 0; r < 64; r++)
                {
                    nint bstr = Bstrs.FromUnits(5, "hello", static (dst, s) => s.AsSpan().CopyTo(dst));
                    nint sa = SafeArrays.Create(VarType.UI1, (0, 4));
                    var phys = PhysicalRow.FromValues(
                        [
                            new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr },
                            new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = sa },
                        ],
                        orderToken: r,
                        primaryRowId: new RowId(1, (byte)r),
                        flags: [ColumnSemanticFlags.StoredField, ColumnSemanticFlags.ByteLiteral]);
                    manualBatch.AppendRow(ref phys);
                    // Ownership transferred cleanly (source array zeroed).
                    Assert.Equal((ushort)VarType.Empty, phys.MaterializedValues![0].Vt);
                    Assert.Equal((ushort)VarType.Empty, phys.MaterializedValues[1].Vt);
                }
                Assert.Equal(64, manualBatch.Count);
                Assert.True(manualBatch.IsFull);
                Assert.Equal("hello", FormatVariant(manualBatch.RowValues(0)[0]));
                Assert.Equal(ColumnSemanticFlags.ByteLiteral, manualBatch.RowFlags(0)[1]);
                manualBatch.Clear();
                Assert.Equal(0, manualBatch.Count);
            }
        }
        finally
        {
            manualBatch.Dispose();
        }
        Assert.True(manualBatch.IsDisposed);
        manualBatch.Dispose(); // Idempotent!

        // Vectorized PullBatch over 160 rows with batchCapacity = 64 -> 3 batches (64, 64, 32)
        using WritableSqlFixture db = CreateFixture(orderCount: 160);
        using BoundSelect? bound = BoundSelect.Prepare("SELECT OrderId, Tag, Active FROM Orders", db, out SqlFailure? bf);
        Assert.Null(bf);

        OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(bound!, db, ResultKind.Snapshot));
        PhysicalPlan physPlan = new AccessPathSelector().Plan(opt);
        Assert.True(PhysicalPlanBuilder.TryBuildFamily1(physPlan.Root, bound!, db, out IPhysicalOperator? op, out _, includeProjectOp: true));
        Assert.NotNull(op);

        var batchSizes = new List<int>();
        var collectedIds = new List<int>();
        using (op!)
        {
            var ctx = new PhysicalExecutionContext(db, bound!, ResultKind.Snapshot);
            bool ok = PhysicalPlanExecutor.TryDrainBatched(
                op,
                ctx,
                columnWidth: 3,
                batch =>
                {
                    batchSizes.Add(batch.Count);
                    for (int r = 0; r < batch.Count; r++)
                    {
                        collectedIds.Add((int)batch.RowValues(r)[0].Int64);
                    }
                },
                out SqlFailure? drainFail,
                batchCapacity: 64,
                includeFlags: true,
                includeRowIds: true);
            Assert.True(ok, drainFail?.ToString());
        }
        Assert.Equal([64, 64, 32], batchSizes);
        Assert.Equal(160, collectedIds.Count);
        Assert.Equal(1, collectedIds[0]);
        Assert.Equal(160, collectedIds[^1]);
    }

    // =========================================================================
    // 7. PreparedPlanCache CompiledQueryTemplate reuse (100x) + H-4 cardinality bucket invalidation
    // =========================================================================

    [Fact]
    public void PreparedPlanCache_reuses_CompiledQueryTemplate_across_100_executions_and_invalidates_on_H4_cardinality_growth()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 60);
        var cache = new PreparedPlanCache(capacity: 32);
        var opts = new SqlExecutionOptions { PlanCache = cache };

        using BoundSelect? bound = BoundSelect.Prepare("PARAMETERS [p] Long; SELECT OrderId, Tag FROM Orders WHERE CustId = [p]", db, out SqlFailure? bf);
        Assert.Null(bf);

        // Execute 100 parameterized SelectCursor.Open calls sharing the same PreparedPlanCache!
        for (int i = 0; i < 100; i++)
        {
            int cust = (i % 10) + 1;
            using SelectCursor? cur = SelectCursor.Open(bound!, db, ResultKind.Snapshot, [IntParam(cust)], opts, out SqlFailure? of);
            Assert.Null(of);
            List<string[]> rows = ReadAllRows(cur!);
            Assert.Equal(6, rows.Count);
        }

        Assert.Equal(1, cache.Misses);
        Assert.Equal(99, cache.Hits);

        // Verify SelectCursor.Open(CompiledQueryTemplate, ...) overload executes identically!
        CompiledQueryTemplate template = cache.GetOrCompileTemplate(bound!, db, ResultKind.Snapshot);
        Assert.Equal(100, cache.Hits);
        using (SelectCursor? tplCur = SelectCursor.Open(template, db, [IntParam(4)], out SqlFailure? ofTpl, opts))
        {
            Assert.Null(ofTpl);
            List<string[]> rows = ReadAllRows(tplCur!);
            Assert.Equal(6, rows.Count);
        }

        // H-4 cardinality bucket invalidation: staging table growing from 0 rows -> > 1,000 rows!
        ExecOk(db, "CREATE TABLE Staging (Id LONG CONSTRAINT PK_Staging PRIMARY KEY, Val LONG)");
        db.OnSchemaPublished(db.PageCount);

        using BoundSelect? stageBound = BoundSelect.Prepare("SELECT Id, Val FROM Staging WHERE Id = 500", db, out SqlFailure? bfStage);
        Assert.Null(bfStage);

        int bucket0 = PreparedPlanCache.ComputeCardinalityBucket(db, ["Staging"]);
        Assert.Equal(0, bucket0);
        Assert.Equal(BitOperations.Log2(1UL) >> 1, bucket0);

        CompiledQueryTemplate tEmpty = cache.GetOrCompileTemplate(stageBound!, db, ResultKind.Snapshot);
        Assert.Equal(0, tEmpty.CardinalityBucket);
        long missesAtEmpty = cache.Misses;

        long genBeforeGrow = db.SchemaGeneration;
        // Grow Staging from 0 rows to 1,024 rows via 10 doubling INSERT-SELECT statements without DDL!
        ExecOk(db, "INSERT INTO Staging VALUES (1, 3)");
        for (int step = 1; step < 1024; step <<= 1)
        {
            ExecOk(db, $"INSERT INTO Staging (Id, Val) SELECT Id + {step}, (Id + {step}) * 3 FROM Staging");
        }
        db.RefreshTableMetadata("Staging");
        Assert.Equal(genBeforeGrow, db.SchemaGeneration);

        int bucket1024 = PreparedPlanCache.ComputeCardinalityBucket(db, ["Staging"]);
        int expectedBucket1024 = BitOperations.Log2(1025UL) >> 1;
        Assert.Equal(expectedBucket1024, bucket1024);
        Assert.True(bucket1024 >= 4, $"Expected H-4 cardinality bucket >= 4 for 1,024 rows, got {bucket1024}");

        // Next lookup automatically misses due to distinct CardinalityBucket (same SchemaGeneration!) and re-optimizes with fresh row counts!
        CompiledQueryTemplate tGrown = cache.GetOrCompileTemplate(stageBound!, db, ResultKind.Snapshot);
        Assert.NotSame(tEmpty, tGrown);
        Assert.Equal(tEmpty.SchemaGeneration, tGrown.SchemaGeneration);
        Assert.Equal(bucket1024, tGrown.CardinalityBucket);
        Assert.Equal(missesAtEmpty + 1, cache.Misses);
    }

    // =========================================================================
    // 8. DomainEvaluator cached ExpressionProgram reuse (Perf-7)
    // =========================================================================

    [Fact]
    public void DomainEvaluator_caches_and_reuses_compiled_ExpressionPrograms_across_repeated_calls()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 20);
        DomainEvaluator.ClearProgramCache(db);

        using BoundSelect? bound = BoundSelect.Prepare(
            "SELECT OrderId, DSum('Amount', 'Orders', 'CustId = 3') AS Cust3Sum, DCount('*', 'Orders', 'CustId = 3') AS Cust3Cnt FROM Orders WHERE OrderId <= 5",
            db,
            out SqlFailure? bf);
        Assert.Null(bf);

        // Execute the query multiple times: repeated domain evaluations hit the per-database compiled ExpressionProgram cache!
        for (int run = 0; run < 4; run++)
        {
            using SelectCursor? cur = SelectCursor.Open(bound!, db, ResultKind.Snapshot, null, out SqlFailure? of);
            Assert.Null(of);
            List<string[]> rows = ReadAllRows(cur!);
            Assert.Equal(5, rows.Count);
            // Orders with CustId = 3 in 1..20 are OrderId 3 (Amount=30) and OrderId 13 (Amount=130) -> Sum = 160, Count = 2.
            Assert.All(rows, static r =>
            {
                Assert.Equal("160", r[1]);
                Assert.Equal("2", r[2]);
            });
        }

        Assert.True(DomainEvaluator.GetProgramCacheHits(db) >= 6, $"Expected >= 6 DomainEvaluator program cache hits, got {DomainEvaluator.GetProgramCacheHits(db)}");
        Assert.Equal(2, DomainEvaluator.GetProgramCacheMisses(db)); // Exactly 1 miss for DSum + 1 miss for DCount!
    }

    // =========================================================================
    // Gate 4 Soundness Regression Tests (B-1..B-4, M-1, M-2, M-4)
    // =========================================================================

    [Fact]
    public void Gate4_B1_CoveringIndexScan_with_unenforceable_bound_falls_back_cleanly_never_returning_unfiltered_rows()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 20);

        // OrderId is LONG (Int32). Supplying a declared Double parameter (10.5) on a range bound
        // `OrderId >= [p]` cannot be encoded into a 32-bit Long index key.
        // CoveringIndexScanOp MUST refuse Open (AllBoundsEnforced == false) and SelectCursor MUST fall back to
        // base scan + FilterOp, returning ONLY orders 11..20 (10 rows — NEVER all 20 unfiltered rows!).
        using BoundSelect? bound = BoundSelect.Prepare(
            "PARAMETERS [p] Double; SELECT OrderId FROM Orders WHERE OrderId >= [p] ORDER BY OrderId",
            db,
            out SqlFailure? bf);
        Assert.Null(bf);

        NativeVariant doubleBound = new() { Vt = (ushort)VarType.R8, Double = 10.5 };
        using (SelectCursor? cur = SelectCursor.Open(bound!, db, ResultKind.Snapshot, [doubleBound], out SqlFailure? of))
        {
            Assert.Null(of);
            Assert.False(cur!.ExecutedCoveringIndexScan);
            List<string[]> rows = ReadAllRows(cur);
            Assert.Equal(10, rows.Count);
            Assert.Equal("11", rows[0][0]);
            Assert.Equal("20", rows[^1][0]);
        }

        // Direct CoveringIndexScanOp.Open MUST return false (NotModelled.CoveringIndexIneligible) when SeekBounds cannot be enforced!
        NativeVariant hugeInt64 = new() { Vt = (ushort)VarType.I8, Int64 = 5_000_000_000L };
        TableDefinition table = db.Table("Orders")!;
        PhysicalIndex pk = table.PhysicalIndexes.First(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == table.Columns[0].PhysicalNumber);
        var spec = SargableBoundSpec.ParameterSlot(SargableBoundOperator.GreaterThanOrEqual, table.Columns[0].PhysicalNumber, 0, "p", 0);
        SemanticContract contract = SemanticContractClassifier.ClassifySelect(bound!, ResultKind.Snapshot);
        var zeroCounts = new EstimatedOperationCounts(0, 0, 0, 0, 0, 0, 0, 0);
        SqlCostBreakdown zeroCost = new SqlCostModel().Estimate(zeroCounts, WorkloadFamily.BulkSqlResidentOrSpilled);
        var meta = new PhysicalPlanNode(
            1,
            PhysicalOperatorKind.CoveringIndexScan,
            "cov:Orders#0",
            "Orders",
            "covering",
            contract,
            PhysicalOrderProperty.Storage,
            20,
            zeroCounts,
            zeroCost,
            [],
            PhysicalIndexNumber: pk.Number,
            SeekBounds: [spec]);

        using var covOp = new CoveringIndexScanOp(meta, table, pk, [0]);
        var ctx = new PhysicalExecutionContext(db, bound!, ResultKind.Snapshot, [hugeInt64]);
        Assert.False(covOp.Open(ctx, out SqlFailure? covFail));
        Assert.NotNull(covFail);
    }

    [Fact]
    public void Gate4_B2_HostBound_plans_are_never_admitted_to_PreparedPlanCache_and_DetachForCache_strips_host_programs()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 10);
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost([], SandboxMode.Mode2, allowAccessHostFunctions: true));
        var registry = new HostFunctionRegistry();
        var scope = new HostOperationScope();
        ExpressionHostContext hostCtx = ExpressionHostContext.OptInDnaHost(registry, publisher, operationScope: scope);

        using BoundSelect? hostBound = BoundSelect.Prepare(
            "SELECT OrderId, Amount FROM Orders WHERE OrderId <= 5",
            db,
            out SqlFailure? bf,
            hostContext: hostCtx);
        Assert.Null(bf);

        // Build raw PhysicalPlan and verify HasHostBoundPrograms() detects HostContext on programs.
        OptimizedLogicalPlan opt = LogicalOptimizer.Optimize(LogicalPlanBuilder.Build(hostBound!, db, ResultKind.Snapshot));
        PhysicalPlan rawPlan = new AccessPathSelector().Plan(opt);
        Assert.True(rawPlan.HasHostBoundPrograms());

        // DetachForCache() strips host-bound ExpressionPrograms so detached copies hold zero host leases.
        PhysicalPlan detached = rawPlan.DetachForCache();
        Assert.False(detached.HasHostBoundPrograms());

        // PreparedPlanCache MUST NOT admit host-bound plans via GetOrCompileTemplate or GetOrPlan!
        var cache = new PreparedPlanCache(capacity: 16);
        _ = cache.GetOrCompileTemplate(hostBound!, db, ResultKind.Snapshot);
        Assert.Equal(0, cache.Count);

        _ = cache.GetOrPlan(hostBound!, db, ResultKind.Snapshot);
        Assert.Equal(0, cache.Count);

        // Live SelectCursor.Open with hostContext must also keep cache empty!
        using SelectCursor? cur = SelectCursor.Open(hostBound!, db, ResultKind.Snapshot, null, new SqlExecutionOptions { PlanCache = cache }, out SqlFailure? of);
        Assert.Null(of);
        Assert.Equal(5, ReadAllRows(cur!).Count);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Gate4_B3_DomainEvaluator_preserves_trailing_semicolon_ACE3075_and_isolates_cache_per_database()
    {
        using WritableSqlFixture dbA = CreateFixture(orderCount: 10);
        using WritableSqlFixture dbB = CreateFixture(orderCount: 10);
        DomainEvaluator.ClearProgramCache(dbA);
        DomainEvaluator.ClearProgramCache(dbB);

        // Warm dbA with valid criteria "CustId = 3"
        using (BoundSelect? validBound = BoundSelect.Prepare("SELECT DCount('*', 'Orders', 'CustId = 3') AS C FROM Orders WHERE OrderId = 1", dbA, out SqlFailure? bf1))
        {
            Assert.Null(bf1);
            using SelectCursor? cur = SelectCursor.Open(validBound!, dbA, ResultKind.Snapshot, null, out SqlFailure? of1);
            Assert.Null(of1);
            string[] row = Assert.Single(ReadAllRows(cur!));
            Assert.Equal("1", row[0]);
        }
        Assert.Equal(1, DomainEvaluator.GetProgramCacheMisses(dbA));
        Assert.Equal(0, DomainEvaluator.GetProgramCacheMisses(dbB)); // Per-database isolation!

        // Invalid trailing semicolon criteria "CustId = 3;" MUST NOT hit cached "CustId = 3" and MUST fail ACE 3075!
        using (BoundSelect? badBound = BoundSelect.Prepare("SELECT DCount('*', 'Orders', 'CustId = 3;') AS C FROM Orders WHERE OrderId = 1", dbA, out SqlFailure? bf2))
        {
            Assert.Null(bf2);
            using SelectCursor? cur = SelectCursor.Open(badBound!, dbA, ResultKind.Snapshot, null, out SqlFailure? of2);
            if (of2 is not null)
            {
                Assert.Equal(3075, of2.Number);
            }
            else
            {
                cur!.MoveFirst();
                Assert.False(cur.Read(0, out _, out SqlFailure? readFail));
                Assert.NotNull(readFail);
                Assert.Equal(3075, readFail!.Number);
            }
        }

        // Running the same valid query on dbB MUST miss on dbB (zero cross-database cache leakage)!
        using (BoundSelect? validB = BoundSelect.Prepare("SELECT DCount('*', 'Orders', 'CustId = 3') AS C FROM Orders WHERE OrderId = 1", dbB, out SqlFailure? bfB))
        {
            Assert.Null(bfB);
            using SelectCursor? cur = SelectCursor.Open(validB!, dbB, ResultKind.Snapshot, null, out SqlFailure? ofB);
            Assert.Null(ofB);
            Assert.Single(ReadAllRows(cur!));
        }
        Assert.Equal(1, DomainEvaluator.GetProgramCacheMisses(dbB));
        Assert.Equal(0, DomainEvaluator.GetProgramCacheHits(dbB));
    }

    [Fact]
    public void Gate4_B4_Boolean_range_keeps_False_rows_for_Active_le_5_and_inexact_Single_bound_is_never_narrowed()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 10);
        ExecOk(db, "CREATE TABLE Floats (Id LONG CONSTRAINT PK_Floats PRIMARY KEY, S SINGLE, D DOUBLE)");
        ExecOk(db, "CREATE INDEX IX_Floats_D ON Floats (D)");
        ExecOk(db, "INSERT INTO Floats VALUES (1, 0.1, 1.5)");
        ExecOk(db, "INSERT INTO Floats VALUES (2, 0.5, 2.5)");
        db.OnSchemaPublished(db.PageCount);

        // Boolean range: in Access, True = -1 and False = 0, so Active <= 5 MUST return ALL 10 rows (both True and False)!
        using (BoundSelect? boolBound = BoundSelect.Prepare("SELECT OrderId, Active FROM Orders WHERE Active <= [p]", db, out SqlFailure? bfBool))
        {
            Assert.Null(bfBool);
            using SelectCursor? cur = SelectCursor.Open(boolBound!, db, ResultKind.Snapshot, [IntParam(5)], out SqlFailure? ofBool);
            Assert.Null(ofBool);
            List<string[]> rows = ReadAllRows(cur!);
            Assert.Equal(10, rows.Count);
            Assert.Contains(rows, static r => r[1] == "False");
            Assert.Contains(rows, static r => r[1] == "True");

            // Direct SargableBoundResolver verification against a Boolean index:
            // Active <= 5 MUST refuse seek narrowing (Resolved == false) rather than coercing 5 -> True (-1)!
            TableDefinition ordersTable = db.Table("Orders")!;
            ColumnDescriptor activeCol = ordersTable.Columns.Single(c => c.Name == "Active");
            PhysicalIndex boolIdx = ordersTable.PhysicalIndexes[0] with
            {
                Columns = [new IndexColumn(activeCol.PhysicalNumber, Ascending: true, Flags: 0)],
            };
            var leSpec = SargableBoundSpec.ParameterSlot(SargableBoundOperator.LessThanOrEqual, activeCol.PhysicalNumber, 0, "p", 0);
            var eqSpec = SargableBoundSpec.ParameterSlot(SargableBoundOperator.Equal, activeCol.PhysicalNumber, 0, "p", 0);
            var ctx5 = new PhysicalExecutionContext(db, boolBound!, ResultKind.Snapshot, [IntParam(5)]);
            Assert.False(SargableBoundResolver.TryResolveRange(ordersTable, boolIdx, [leSpec], ctx5).Resolved);
            SargableBoundResolver.ResolvedSeekRange eq5 = SargableBoundResolver.TryResolveRange(ordersTable, boolIdx, [eqSpec], ctx5);
            Assert.True(eq5.Resolved);
            Assert.True(eq5.AlwaysEmpty);
            var ctxNeg1 = new PhysicalExecutionContext(db, boolBound!, ResultKind.Snapshot, [IntParam(-1)]);
            Assert.True(SargableBoundResolver.TryResolveRange(ordersTable, boolIdx, [eqSpec], ctxNeg1).Resolved);
        }

        // Boolean equality: Active = 5 matches 0 rows!
        using (BoundSelect? boolEq = BoundSelect.Prepare("SELECT OrderId FROM Orders WHERE Active = [p]", db, out SqlFailure? bfEq))
        {
            Assert.Null(bfEq);
            using SelectCursor? cur = SelectCursor.Open(boolEq!, db, ResultKind.Snapshot, [IntParam(5)], out SqlFailure? ofEq);
            Assert.Null(ofEq);
            Assert.Empty(ReadAllRows(cur!));
        }

        // Inexact Single bound: Double 0.1 does not round-trip exactly through float ((double)0.1f != 0.1d),
        // and inexact Double+Int64 bound ((1L << 53) + 1) does not round-trip through double!
        TableDefinition floatsTable = db.Table("Floats")!;
        PhysicalIndex sIdx = floatsTable.PhysicalIndexes[0] with
        {
            Columns = [new IndexColumn(floatsTable.Columns[1].PhysicalNumber, Ascending: true, Flags: 0)],
        };
        PhysicalIndex dIdx = floatsTable.PhysicalIndexes.Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == floatsTable.Columns[2].PhysicalNumber);
        var inexactSingleSpec = SargableBoundSpec.ParameterSlot(SargableBoundOperator.Equal, floatsTable.Columns[1].PhysicalNumber, 0, "p", 0);
        var inexactDoubleSpec = SargableBoundSpec.ParameterSlot(SargableBoundOperator.Equal, floatsTable.Columns[2].PhysicalNumber, 0, "p", 0);
        using BoundSelect? fltBound = BoundSelect.Prepare("SELECT Id FROM Floats WHERE S = [p]", db, out SqlFailure? bfFlt);
        Assert.Null(bfFlt);
        var fltCtx = new PhysicalExecutionContext(db, fltBound!, ResultKind.Snapshot, [new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.1 }]);
        Assert.False(SargableBoundResolver.TryResolveRange(floatsTable, sIdx, [inexactSingleSpec], fltCtx).Resolved);
        var exactSingleCtx = new PhysicalExecutionContext(db, fltBound!, ResultKind.Snapshot, [new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.5 }]);
        Assert.True(SargableBoundResolver.TryResolveRange(floatsTable, sIdx, [inexactSingleSpec], exactSingleCtx).Resolved);
        var inexactI8Ctx = new PhysicalExecutionContext(db, fltBound!, ResultKind.Snapshot, [new NativeVariant { Vt = (ushort)VarType.I8, Int64 = (1L << 53) + 1 }]);
        Assert.False(SargableBoundResolver.TryResolveRange(floatsTable, dIdx, [inexactDoubleSpec], inexactI8Ctx).Resolved);
    }

    [Fact]
    public void Gate4_M1_Covering_scan_preserves_EXPR_STAGE_for_fallible_constant_1_div_0()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 10);

        // SELECT OrderId, 1 / 0 FROM Orders ORDER BY OrderId MUST open cleanly (not fail at Open!),
        // read column 0 (OrderId) cleanly, and raise ACE 11 ONLY when reading column 1!
        using BoundSelect? bound = BoundSelect.Prepare("SELECT OrderId, 1 / 0 AS Bad FROM Orders ORDER BY OrderId", db, out SqlFailure? bf);
        Assert.Null(bf);

        using SelectCursor? cur = SelectCursor.Open(bound!, db, ResultKind.Snapshot, null, out SqlFailure? of);
        Assert.Null(of);
        Assert.False(cur!.ExecutedCoveringIndexScan);
        cur.MoveFirst();
        Assert.False(cur.Eof);

        Assert.True(cur.Read(0, out NativeVariant idVal, out SqlFailure? idFail));
        Assert.Null(idFail);
        Assert.Equal(1, (int)idVal.Int64);

        Assert.False(cur.Read(1, out _, out SqlFailure? divFail));
        Assert.NotNull(divFail);
        Assert.Equal(11, divFail!.Number);
    }

    [Fact]
    public void Gate4_M2_Stale_CompiledQueryTemplate_after_DDL_is_rejected_and_replanned()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 10);
        ExecOk(db, "CREATE TABLE T_Stale (Id LONG, Label TEXT(30))");
        ExecOk(db, "INSERT INTO T_Stale VALUES (1, 'L1')");
        for (int step = 1; step < 256; step <<= 1)
        {
            ExecOk(db, $"INSERT INTO T_Stale (Id, Label) SELECT Id + {step}, 'L' & CStr(Id + {step}) FROM T_Stale");
        }
        db.OnSchemaPublished(db.PageCount);

        // Compile template BEFORE creating index on T_Stale(Id) -> plans TableScan.
        CompiledQueryTemplate preDdlTemplate;
        using (BoundSelect? preBound = BoundSelect.Prepare("SELECT Id, Label FROM T_Stale WHERE Id = 5", db, out SqlFailure? bfPre))
        {
            Assert.Null(bfPre);
            preDdlTemplate = db.PlanCache.GetOrCompileTemplate(preBound!, db, ResultKind.Snapshot);
            Assert.DoesNotContain(preDdlTemplate.PhysicalPlan.EnumerateNodes(), static n => n.Kind == PhysicalOperatorKind.IndexSeek);
        }

        // DDL adds index and bumps SchemaGeneration!
        ExecOk(db, "CREATE INDEX IX_TStale_Id ON T_Stale (Id)");
        Assert.True(db.SchemaGeneration > preDdlTemplate.SchemaGeneration);

        // Passing stale preDdlTemplate to SelectCursor.Open MUST ignore the stale plan and re-plan IndexSeek!
        using SelectCursor? cur = SelectCursor.Open(preDdlTemplate, db, null, out SqlFailure? of);
        Assert.Null(of);
        List<string[]> rows = ReadAllRows(cur!);
        string[] row = Assert.Single(rows);
        Assert.Equal("5", row[0]);
        Assert.Equal("L5", row[1]);

        InstalledPlanDiagnostic diag = cur!.CaptureInstalledPlanDiagnostic();
        InstalledOperatorNode seekNode = Assert.Single(diag.OperatorGraph, static n => n.Kind == PlanOperatorKind.IndexSeek);
        Assert.True(diag.ExecutedIndexSeek(seekNode.OperatorId));
    }

    [Fact]
    public void Gate4_M4_Extreme_Decimal_against_indexed_Currency_column_does_not_throw_OverflowException()
    {
        using WritableSqlFixture db = CreateFixture(orderCount: 5);
        ExecOk(db, "CREATE TABLE Prices (Id LONG CONSTRAINT PK_Prices PRIMARY KEY, Amt CURRENCY)");
        ExecOk(db, "CREATE INDEX IX_Prices_Amt ON Prices (Amt)");
        ExecOk(db, "INSERT INTO Prices VALUES (1, 10.50)");
        ExecOk(db, "INSERT INTO Prices VALUES (2, 25.00)");
        db.OnSchemaPublished(db.PageCount);

        TableDefinition pricesTable = db.Table("Prices")!;
        PhysicalIndex amtIdx = pricesTable.PhysicalIndexes.Single(pi => pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == pricesTable.Columns[1].PhysicalNumber);

        using BoundSelect? curBound = BoundSelect.Prepare("SELECT Id FROM Prices WHERE Amt <= [p]", db, out SqlFailure? bf);
        Assert.Null(bf);

        // Build a VT_DECIMAL NativeVariant holding decimal.MaxValue (7.92e28) — multiplying by 10000m would overflow!
        NativeVariant maxDec = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(decimal.MaxValue));
        var rangeSpec = SargableBoundSpec.ParameterSlot(SargableBoundOperator.LessThanOrEqual, pricesTable.Columns[1].PhysicalNumber, 0, "p", 0);
        var eqSpec = SargableBoundSpec.ParameterSlot(SargableBoundOperator.Equal, pricesTable.Columns[1].PhysicalNumber, 0, "p", 0);
        var ctx = new PhysicalExecutionContext(db, curBound!, ResultKind.Snapshot, [maxDec]);

        // Range bound must safely return Resolved == false without throwing OverflowException.
        SargableBoundResolver.ResolvedSeekRange rangeResolved = SargableBoundResolver.TryResolveRange(pricesTable, amtIdx, [rangeSpec], ctx);
        Assert.False(rangeResolved.Resolved);

        // Equality bound must safely return AlwaysEmpty == true without throwing OverflowException.
        SargableBoundResolver.ResolvedSeekRange eqResolved = SargableBoundResolver.TryResolveRange(pricesTable, amtIdx, [eqSpec], ctx);
        Assert.True(eqResolved.Resolved);
        Assert.True(eqResolved.AlwaysEmpty);
    }
}
