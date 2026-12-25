using System.Globalization;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 117 Track 2 SQL spill, crosstab, GUID ordering, and DISTINCT safety regression tests
/// (<c>II-05 §§4.4, 6</c>, <c>II-11 §§10–21</c>, <c>R-SORT-3 Length510</c>, <c>R-SQL-1</c>, <c>R-SQL-3 SQL-TOP</c>,
/// <c>T-SQL-35</c>, <c>T-SQL-56</c>, <c>T-SQL-59</c>, <c>BUG-CRB-071</c>, <c>BUG-CRB-110</c>):
/// <list type="bullet">
///   <item><c>SpilledSorted</c> and <c>SpilledGroups</c> preserve resident-vs-spill equivalence on 510-byte
///     <see cref="IndexKeys.FinishComposite"/> digest keys, bare <c>Text</c>/<c>Memo</c> <c>IndexedPrefix</c> keys,
///     and runtime fallback to relational comparison on mixed-type keys.</item>
///   <item>Resident <c>SelectCursor.Cut</c> handles <c>0 &lt; TOP &lt; 1</c> (e.g. <c>TOP 0.5 ... ORDER BY</c>)
///     cleanly as 0 rows instead of throwing <see cref="IndexOutOfRangeException"/>.</item>
///   <item><c>SqlBinder.BindCrosstab</c> enforces recorded ACE <c>3318</c> (<c>TOP</c>) and <c>3143</c> (<c>HAVING</c>)
///     even on direct AST binding.</item>
///   <item>GUID ordering uses <see cref="ScalarCodecs.GuidTextOrder"/> (<see cref="RelationalOrder.TryCompareGuid"/>)
///     instead of locale text collation across <c>Min</c>/<c>Max</c>, resident/spilled <c>ORDER BY</c>, and
///     <see cref="SqlKeyComparer"/>/<see cref="RelationalHash"/> under Danish (<c>1030</c>), Norwegian (<c>1044</c>),
///     and Hungarian (<c>1038</c>) collations.</item>
///   <item><c>SqlBinder.Distinct()</c> checks <c>FieldType</c>/<c>SourceColumn</c> unconditionally for non-grouped
///     derived tables, views, and scalar subqueries projecting <c>Memo</c>, <c>Binary</c>/<c>OLE</c>, or <c>GUID</c>
///     while keeping recorded base-table <c>Memo</c> and <c>Null</c> cases intact.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave117SqlSpillCrosstabGuidSafetyTests
{
    private const int DbFailOnError = 128;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static string ReadText(SelectCursor cur, int col)
    {
        Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? f), f?.ToString());
        Assert.Equal(VarType.Bstr, v.Type);
        return new string(Bstrs.Chars(v.Pointer));
    }

    private static long ReadInt(SelectCursor cur, int col)
    {
        Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? f), f?.ToString());
        return v.Type switch
        {
            VarType.I4 => (int)v.Int64,
            VarType.I2 => (short)v.Int64,
            VarType.I8 => v.Int64,
            _ => throw new InvalidOperationException($"Expected integer, got {v.Type}"),
        };
    }

    private static List<long> ReadAllFirstColumnInts(BoundSelect plan, ISqlDatabase db, SqlExecutionOptions? options = null)
    {
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, parameters: null, executionOptions: options, out SqlFailure? openFail);
        Assert.Null(openFail);
        var ids = new List<long>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            ids.Add(ReadInt(cur, 0));
        }
        return ids;
    }

    private static List<(string Key, long Count)> ReadAllTextCountPairs(BoundSelect plan, ISqlDatabase db, SqlExecutionOptions? options = null)
    {
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, parameters: null, executionOptions: options, out SqlFailure? openFail);
        Assert.Null(openFail);
        var result = new List<(string, long)>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            result.Add((ReadText(cur, 0), ReadInt(cur, 1)));
        }
        return result;
    }

    private static SqlExecutionOptions TightSpillOptions(MemorySqlTempStore store, long budgetBytes = 4096) =>
        new()
        {
            Budget = new SqlExecutionBudget(budgetBytes, cleanupReserveBytes: 4096),
            TempStore = store,
            MaxRunBufferBytes = 1024,
            MaxDirectoryEntries = 8,
            MaxMergeFanIn = 4,
        };

    [Fact]
    public void SpilledSorted_matches_resident_Sorted_on_510_byte_composite_digest_and_mixed_type_fallback()
    {
        // R-SORT-3 Length510 (evidence/r-sort-3/keys-order-sql-accdb, evidence/r-q2-fmt-sort/collide-bracket-sharp-s-accdb):
        // 254 * 'ß' + 'x' vs 254 * 'ß' + 'y' exceed 510 unshortened key bytes; IndexKeys.FinishComposite writes a 2-byte
        // CRC16 digest (31FA for 'y' < 3BFA for 'x'), ordering 'y' ahead of 'x'. SpilledSorted must match resident Sorted
        // identically on single-column >510B keys, multi-column >510B keys, and runtime mixed-type fallback.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE LongKeys (ID LONG CONSTRAINT PK_LK PRIMARY KEY, K TEXT(255), K2 TEXT(255))", db, options: DbFailOnError).Succeeded);

        string sharpPrefix = new('ß', 254);
        string keyX = sharpPrefix + "x";
        string keyY = sharpPrefix + "y";
        string halfA = new('a', 200);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongKeys VALUES (1, '{keyX}', '{halfA}')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongKeys VALUES (2, '{keyY}', '{halfA}')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongKeys VALUES (3, '{sharpPrefix}a', '{halfA}')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongKeys VALUES (4, '{sharpPrefix}b', '{halfA}')", db, options: DbFailOnError).Succeeded);

        // 1. Single-column >510B key (FinishComposite digest inverts ID 2 ('y') ahead of ID 1 ('x')).
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT ID FROM LongKeys WHERE ID IN (1, 2) ORDER BY K", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            List<long> resident = ReadAllFirstColumnInts(plan!, db);
            Assert.Equal([2L, 1L], resident);

            using var store = new MemorySqlTempStore();
            List<long> spilled = ReadAllFirstColumnInts(plan!, db, TightSpillOptions(store, budgetBytes: 2048));
            Assert.Equal(resident, spilled);
        }

        // 2. Multi-column >510B composite key (K, K2) across spilled runs.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT ID FROM LongKeys ORDER BY K, K2", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            List<long> resident = ReadAllFirstColumnInts(plan!, db);

            using var store = new MemorySqlTempStore();
            List<long> spilled = ReadAllFirstColumnInts(plan!, db, TightSpillOptions(store, budgetBytes: 2048));
            Assert.Equal(resident, spilled);
            Assert.True(store.CreatedCount > 0, "Expected tight budget to spill at least one run.");
        }

        // 3. Mixed-type secondary key (VT_I4 vs VT_R8) forces composite -> relational fallback after earlier rows may have spilled.
        using (BoundSelect? mixedPlan = BoundSelect.Prepare(
            "SELECT ID FROM LongKeys ORDER BY K, IIf(ID = 4, CDbl(1.5), 1)",
            db,
            out SqlFailure? mbf))
        {
            Assert.Null(mbf);
            List<long> resident = ReadAllFirstColumnInts(mixedPlan!, db);
            // Under relational fallback (mixed VT_I4 / VT_R8 on key 2), 'a' < 'b' < 'x' < 'y' -> [3, 4, 1, 2].
            Assert.Equal([3L, 4L, 1L, 2L], resident);

            using var store = new MemorySqlTempStore();
            List<long> spilled = ReadAllFirstColumnInts(mixedPlan!, db, TightSpillOptions(store, budgetBytes: 1536));
            Assert.Equal(resident, spilled);
        }
    }

    [Fact]
    public void SpilledGroups_matches_resident_Groups_on_510_byte_composite_keys_and_mixed_type_fallback()
    {
        // II-11 §19 / T-SQL-59 / R-SORT-3 Length510: SpilledGroups must preserve exact group ordering and equivalence
        // with resident Groups on >510-byte FinishComposite keys and on runtime composite -> relational fallback.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE LongGrp (ID LONG CONSTRAINT PK_LG PRIMARY KEY, K TEXT(255), V LONG)", db, options: DbFailOnError).Succeeded);

        string sharpPrefix = new('ß', 254);
        string keyX = sharpPrefix + "x";
        string keyY = sharpPrefix + "y";
        string keyA = sharpPrefix + "a";
        string keyB = sharpPrefix + "b";
        string keyC = sharpPrefix + "c";
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongGrp VALUES (1, '{keyX}', 10)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongGrp VALUES (2, '{keyY}', 20)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongGrp VALUES (3, '{keyA}', 30)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongGrp VALUES (4, '{keyB}', 40)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongGrp VALUES (5, '{keyC}', 50)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongGrp VALUES (6, '{keyX}', 60)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO LongGrp VALUES (7, '{keyY}', 70)", db, options: DbFailOnError).Succeeded);

        using (BoundSelect? plan = BoundSelect.Prepare("SELECT K, Count(*) AS C FROM LongGrp GROUP BY K", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            List<(string Key, long Count)> resident = ReadAllTextCountPairs(plan!, db);
            Assert.Equal(5, resident.Count);
            // FinishComposite CRC16 orders 'y' (31FA) ahead of 'x' (3BFA).
            int idxY = resident.FindIndex(r => r.Key == keyY);
            int idxX = resident.FindIndex(r => r.Key == keyX);
            Assert.True(idxY >= 0 && idxX >= 0 && idxY < idxX, $"Expected CRC16 order y < x, got idxY={idxY}, idxX={idxX}");
            Assert.Equal(2L, resident[idxY].Count);
            Assert.Equal(2L, resident[idxX].Count);

            using var store = new MemorySqlTempStore();
            List<(string Key, long Count)> spilled = ReadAllTextCountPairs(plan!, db, TightSpillOptions(store, budgetBytes: 1536));
            Assert.Equal(resident, spilled);
            Assert.True(store.CreatedCount > 0, "Expected tight budget to evict aggregate state to temp runs.");
        }

        // Mixed-type second group key (VT_I4 on rows 1..6, VT_R8 on row 7) forces composite -> relational fallback after spilling earlier runs.
        using (BoundSelect? mixedPlan = BoundSelect.Prepare(
            "SELECT K, Count(*) AS C FROM LongGrp GROUP BY K, IIf(ID = 7, CDbl(1.5), 1)",
            db,
            out SqlFailure? mbf))
        {
            Assert.Null(mbf);
            List<(string Key, long Count)> resident = ReadAllTextCountPairs(mixedPlan!, db);
            Assert.Equal([(keyA, 1L), (keyB, 1L), (keyC, 1L), (keyX, 2L), (keyY, 1L), (keyY, 1L)], resident);

            using var store = new MemorySqlTempStore();
            List<(string Key, long Count)> spilled = ReadAllTextCountPairs(mixedPlan!, db, TightSpillOptions(store, budgetBytes: 1536));
            Assert.Equal(resident, spilled);
            Assert.True(store.CreatedCount > 0, "Expected tight budget to evict runs before mixed-type fallback.");

            // Also verify SpilledRunCount == 0 resident fallback path (TryResortResidentAfterComparerFallback) under larger budget.
            using var resStore = new MemorySqlTempStore();
            List<(string Key, long Count)> spilledResidentFallback = ReadAllTextCountPairs(mixedPlan!, db, TightSpillOptions(resStore, budgetBytes: 1024 * 1024));
            Assert.Equal(resident, spilledResidentFallback);
            Assert.Equal(0, resStore.CreatedCount);
        }

        // Gate 4 B-1 regression: TryResortResidentAfterComparerFallback preserves ResidentEntry ownership and budget leases cleanly.
        var general = DatabaseCollation.For(new TextSortOrder(1033, 0, 1))!;
        var cmp = new SqlKeyComparer(general, [new SqlKeyColumnSpec()], useCompositeIndexKeys: true);
        var errBudget = new SqlExecutionBudget(64 * 1024, cleanupReserveBytes: 4096);
        using (var aggStore = new SpillableAggregateStore(cmp, keyCount: 1, aggregateCount: 0, errBudget, tempStore: null))
        {
            using OwnedVariant vX = OwnedVariant.FromText(keyX);
            using OwnedVariant vY = OwnedVariant.FromText(keyY);
            NativeVariant[] kX = [*vX.Pointer];
            NativeVariant[] kY = [*vY.Pointer];
            Assert.True(aggStore.TryGetOrCreateGroup(kX, out _, out _, out SqlFailure? f1), f1?.ToString());
            Assert.True(aggStore.TryGetOrCreateGroup(kY, out _, out _, out SqlFailure? f2), f2?.ToString());
            // Composite order placed keyY before keyX; switching to relational and resorting must flip order cleanly.
            cmp.UseCompositeIndexKeys = false;
            Assert.True(aggStore.TryResortResidentAfterComparerFallback(out SqlFailure? okResort), okResort?.ToString());
            var drainedKeys = new List<string>();
            Assert.True(aggStore.TryDrainInKeyOrder(g =>
            {
                drainedKeys.Add(new string(Bstrs.Chars(g.Keys[0].Pointer)));
                return null;
            }, out SqlFailure? drainFail), drainFail?.ToString());
            Assert.Equal([keyX, keyY], drainedKeys);
        }
        Assert.Equal(0L, errBudget.OrdinaryUsedBytes);

        // Gate 4 M-1 regression: TryCheckUniformRowCompatibility checks actual LocaleTextKeys encodability (not just codec resolution).
        DatabaseCollation danish = DatabaseCollation.For(new TextSortOrder(1030, 0, 0))!;
        using OwnedVariant han = OwnedVariant.FromText("漢");
        NativeVariant[] hanRow = [*han.Pointer];
        var seen = new VarType[1];
        Assert.False(CompositeSqlKeys.TryCheckUniformRowCompatibility(hanRow, [new SqlKeyColumnSpec()], danish, seen));
    }

    [Fact]
    public void Resident_Cut_handles_fractional_TOP_less_than_one_without_IndexOutOfRangeException()
    {
        // II-11 §14 / R-SQL-3 SQL-TOP (evidence/r-sql-2-3/top-arguments call 89: TOP 2.5 -> Floor(2.5) = 2):
        // Resident SelectCursor.Cut must return 0 rows cleanly when Floor(top.Count) == 0 (e.g. TOP 0.5 ... ORDER BY),
        // matching SortMergeCursor.TryDrainTopWithTies(0) without throwing IndexOutOfRangeException on _ordered[-1].
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TopT (ID LONG CONSTRAINT PK_TT PRIMARY KEY, V LONG)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TopT VALUES (1, 10)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TopT VALUES (2, 20)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TopT VALUES (3, 30)", db, options: DbFailOnError).Succeeded);

        using (BoundSelect? plan = BoundSelect.Prepare("SELECT TOP 0.5 ID FROM TopT ORDER BY ID", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            List<long> resident = ReadAllFirstColumnInts(plan!, db);
            Assert.Empty(resident);

            using var store = new MemorySqlTempStore();
            List<long> spilled = ReadAllFirstColumnInts(plan!, db, TightSpillOptions(store, budgetBytes: 4096));
            Assert.Empty(spilled);
        }

        // Control: TOP 2.5 returns 2 rows (r-sql-2-3/top-arguments call 89).
        using (BoundSelect? plan25 = BoundSelect.Prepare("SELECT TOP 2.5 ID FROM TopT ORDER BY ID", db, out SqlFailure? bf25))
        {
            Assert.Null(bf25);
            Assert.Equal([1L, 2L], ReadAllFirstColumnInts(plan25!, db));
        }
    }

    [Fact]
    public void BindCrosstab_guards_TOP_3318_and_HAVING_3143_even_on_direct_AST_binding()
    {
        // evidence/r-def-expr-sql/crosstab-syntax-errors (d13571b02d.a1 calls 126, 138: TOP -> 3318; call 140: HAVING -> 3143)
        // and evidence/r-sql-13b/pivot-clause-forms (2c2071ebfb.a1 call 105: HAVING -> 3143).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE PV (g TEXT(10), p TEXT(10), amt LONG)", db, options: DbFailOnError).Succeeded);

        // 1. Standard SQL parse + bind rejects TOP (3318) and HAVING (3143).
        Assert.Null(BoundSelect.Prepare("TRANSFORM Sum(amt) SELECT TOP 2 g FROM PV GROUP BY g PIVOT p", db, out SqlFailure? parseTop));
        Assert.Equal(3318, parseTop!.Number);

        Assert.Null(BoundSelect.Prepare("TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g HAVING Count(*) > 1 PIVOT p", db, out SqlFailure? parseHaving));
        Assert.Equal(3143, parseHaving!.Number);

        // 2. Direct AST binding (bypassing SqlParser's TRANSFORM checks) must still refuse TOP (3318) and HAVING (3143) in BindCrosstab.
        SelectSyntax? xtabTopAst = SqlParser.Parse("TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p", out SqlFailure? p1);
        Assert.Null(p1);
        xtabTopAst!.Top = new TopClause(2, false, "2");
        Assert.Null(BoundSelect.Bind(xtabTopAst, db, out SqlFailure? bindTopFail));
        Assert.Equal(3318, bindTopFail!.Number);
        Assert.Equal(SqlPhase.Bind, bindTopFail.Phase);

        SelectSyntax? havingSourceAst = SqlParser.Parse("SELECT g FROM PV GROUP BY g HAVING Count(*) > 1", out SqlFailure? p2);
        Assert.Null(p2);
        SelectSyntax? xtabHavingAst = SqlParser.Parse("TRANSFORM Sum(amt) SELECT g FROM PV GROUP BY g PIVOT p", out SqlFailure? p3);
        Assert.Null(p3);
        xtabHavingAst!.Having = havingSourceAst!.Having;
        Assert.Null(BoundSelect.Bind(xtabHavingAst, db, out SqlFailure? bindHavingFail));
        Assert.Equal(3143, bindHavingFail!.Number);
        Assert.Equal(SqlPhase.Bind, bindHavingFail.Phase);
    }

    [Theory]
    [InlineData((ushort)1033)] // General
    [InlineData((ushort)1030)] // Danish ("AA" sorts after "FF" in text collation, but 0xAA < 0xFF in GuidTextOrder)
    [InlineData((ushort)1044)] // Norwegian ("AA" sorts after "FF" in text collation, but 0xAA < 0xFF in GuidTextOrder)
    [InlineData((ushort)1038)] // Hungarian ("DD" vs "DF" / digraph text collation vs GuidTextOrder)
    public void Guid_ordering_uses_GuidTextOrder_across_Min_Max_OrderBy_SpilledSorted_and_locale_collations(ushort lcid)
    {
        // II-05 §4.4 / R-SORT-3 (evidence/r-q-fmt-sort/guid-order-accdb call 128, evidence/r-sort-3/keys-order-sql-accdb call 43,
        // evidence/r-sql-13b/agg-yesno-memo-guid calls 75..79): GUID ordering compares ScalarCodecs.GuidTextOrder bytes,
        // never locale text collation.
        DatabaseCollation collation = DatabaseCollation.For(new TextSortOrder(lcid, 0, 0))!;

        // Expected GuidTextOrder (ScalarCodecs.GuidTextOrder: big-endian Data1, Data2, Data3, Data4):
        //   gMin = {00000000-0000-0000-0000-000000000001}
        //   g2   = {00000000-0000-0000-0000-000000000002}
        //   gAA  = {AA000000-0000-0000-0000-000000000001} — in Danish (1030)/Norwegian (1044), "AA" sorts AFTER "FF" as Å,
        //                                                   but GuidTextOrder orders 0xAA < 0xFF!
        //   gDD  = {DD000000-0000-0000-0000-000000000001} — in Hungarian (1038) text collation vs GuidTextOrder 0xDD < 0xDF
        //   gDF  = {DF000000-0000-0000-0000-000000000001}
        //   gFF  = {FF000000-0000-0000-0000-000000000001}
        string gMin = "{00000000-0000-0000-0000-000000000001}";
        string g2 = "{00000000-0000-0000-0000-000000000002}";
        string gAA = "{AA000000-0000-0000-0000-000000000001}";
        string gDD = "{DD000000-0000-0000-0000-000000000001}";
        string gDF = "{DF000000-0000-0000-0000-000000000001}";
        string gFF = "{FF000000-0000-0000-0000-000000000001}";

        // 1. Direct SqlKeyComparer + RelationalHash verification under target locale collation.
        var guidComparer = new SqlKeyComparer(collation, [new SqlKeyColumnSpec(IsGuid: true)]);
        using OwnedVariant vAA = OwnedVariant.FromText($"{{guid {gAA}}}");
        using OwnedVariant vFF = OwnedVariant.FromText($"{{guid {gFF}}}");
        using OwnedVariant vDD = OwnedVariant.FromText($"{{guid {gDD}}}");
        using OwnedVariant vDF = OwnedVariant.FromText($"{{guid {gDF}}}");
        NativeVariant[] rowAA = [*vAA.Pointer];
        NativeVariant[] rowFF = [*vFF.Pointer];
        NativeVariant[] rowDD = [*vDD.Pointer];
        NativeVariant[] rowDF = [*vDF.Pointer];

        Assert.True(guidComparer.TryCompare(rowAA, rowFF, out int cmpAaFf, out SqlFailure? cf1), cf1?.ToString());
        Assert.True(cmpAaFf < 0, $"Expected GuidTextOrder AA < FF under LCID {lcid}, got {cmpAaFf}");
        Assert.True(guidComparer.TryCompare(rowDD, rowDF, out int cmpDdDf, out SqlFailure? cf2), cf2?.ToString());
        Assert.True(cmpDdDf < 0, $"Expected GuidTextOrder DD < DF under LCID {lcid}, got {cmpDdDf}");
        Assert.True(RelationalHash.TryHashTuple(rowAA, collation, seed: 42, out ulong h1, [new SqlKeyColumnSpec(IsGuid: true)]));
        Assert.True(RelationalHash.TryHashTuple(rowAA, collation, seed: 42, out ulong h2, [new SqlKeyColumnSpec(IsGuid: true)]));
        Assert.Equal(h1, h2);

        // 2. End-to-end SQL execution over a database wrapped with the target locale collation.
        using var rawDb = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE GT (ID LONG CONSTRAINT PK_GT PRIMARY KEY, G GUID)", rawDb, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO GT VALUES (1, '{gFF}')", rawDb, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO GT VALUES (2, '{gAA}')", rawDb, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO GT VALUES (3, '{gDF}')", rawDb, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO GT VALUES (4, '{gDD}')", rawDb, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO GT VALUES (5, '{g2}')", rawDb, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO GT VALUES (6, '{gMin}')", rawDb, options: DbFailOnError).Succeeded);

        var localeDb = new CollationOverrideSqlDatabase(rawDb, collation);

        // Min(G) and Max(G) use TryCompareGuid (never locale collation).
        using (BoundSelect? aggPlan = BoundSelect.Prepare("SELECT Min(G) AS Mn, Max(G) AS Mx FROM GT", localeDb, out SqlFailure? abf))
        {
            Assert.Null(abf);
            using SelectCursor? cur = SelectCursor.Open(aggPlan!, localeDb, ResultKind.Snapshot, out SqlFailure? aof);
            Assert.Null(aof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal($"{{guid {gMin}}}", ReadText(cur, 0));
            Assert.Equal($"{{guid {gFF}}}", ReadText(cur, 1));
        }

        // Resident and spilled ORDER BY G both produce exact GuidTextOrder [6, 5, 2, 4, 3, 1].
        using (BoundSelect? orderPlan = BoundSelect.Prepare("SELECT ID FROM GT ORDER BY G", localeDb, out SqlFailure? obf))
        {
            Assert.Null(obf);
            List<long> resident = ReadAllFirstColumnInts(orderPlan!, localeDb);
            Assert.Equal([6L, 5L, 2L, 4L, 3L, 1L], resident);

            using var store = new MemorySqlTempStore();
            List<long> spilled = ReadAllFirstColumnInts(orderPlan!, localeDb, TightSpillOptions(store, budgetBytes: 1536));
            Assert.Equal(resident, spilled);
        }
    }

    [Fact]
    public void Distinct_refuses_non_grouped_Memo_Binary_OLE_and_GUID_across_derived_views_and_subqueries()
    {
        // II-11 §10 / R-SQL-1 (evidence/r-sql-2-3/dr-long-values calls 13 & 17):
        // Non-grouped SELECT DISTINCT over derived tables, saved views, or scalar subqueries projecting Memo,
        // Binary/OLE, or GUID must not bypass Distinct()'s guards, while base-table Memo (<=255 ok, >255 -> 3163),
        // base-table OLE (3114), and SELECT DISTINCT Null keep their recorded rules.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE DTest (ID LONG CONSTRAINT PK_DT PRIMARY KEY, M MEMO, B BINARY(8), O LONGBINARY, G GUID)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO DTest (ID, M) VALUES (1, 'short-memo')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO DTest (ID, M) VALUES (2, 'short-memo')", db, options: DbFailOnError).Succeeded);

        // 1. Base-table Memo <= 255 succeeds (resident and spilled), > 255 fails ACE 3163 (resident and spilled).
        using (BoundSelect? shortMemoPlan = BoundSelect.Prepare("SELECT DISTINCT M FROM DTest", db, out SqlFailure? smf))
        {
            Assert.Null(smf);
            using SelectCursor? resCur = SelectCursor.Open(shortMemoPlan!, db, ResultKind.Snapshot, out SqlFailure? rof);
            Assert.Null(rof);
            Assert.Equal(MoveOutcome.Moved, resCur!.MoveFirst());
            Assert.Equal("short-memo", ReadText(resCur, 0));
            Assert.Equal(MoveOutcome.ReachedBoundary, resCur.MoveNext());

            using var store = new MemorySqlTempStore();
            using SelectCursor? spCur = SelectCursor.Open(shortMemoPlan!, db, ResultKind.Snapshot, null, TightSpillOptions(store), out SqlFailure? sof);
            Assert.Null(sof);
            Assert.Equal(MoveOutcome.Moved, spCur!.MoveFirst());
            Assert.Equal("short-memo", ReadText(spCur, 0));
            Assert.Equal(MoveOutcome.ReachedBoundary, spCur.MoveNext());
        }

        // 1b. Recorded unfiltered derived-table SELECT DISTINCT Memo (r-q76 #172, r-q94 #20/#109) collapses to first row.
        using (BoundSelect? derivedMemoPlan = BoundSelect.Prepare("SELECT DISTINCT M FROM (SELECT M FROM DTest) AS S", db, out SqlFailure? dmf))
        {
            Assert.Null(dmf);
            using SelectCursor? dCur = SelectCursor.Open(derivedMemoPlan!, db, ResultKind.Snapshot, out SqlFailure? dof);
            Assert.Null(dof);
            Assert.Equal(MoveOutcome.Moved, dCur!.MoveFirst());
            Assert.Equal("short-memo", ReadText(dCur, 0));
            Assert.Equal(MoveOutcome.ReachedBoundary, dCur.MoveNext());
        }

        // 1c. Base-table SELECT DISTINCT Binary and GUID are recorded in
        // evidence/r-q100-ready-gate/sql-mixed-order-subquery-and-distinct-memo-accdb (d1cd977115.a1 calls 145, 154).
        using (BoundSelect? distinctBinPlan = BoundSelect.Prepare("SELECT DISTINCT B FROM DTest", db, out SqlFailure? dbf))
        {
            Assert.Null(dbf);
            Assert.NotNull(distinctBinPlan);
            Assert.Equal(9, distinctBinPlan!.Columns[0].FieldType);
        }
        using (BoundSelect? distinctGuidPlan = BoundSelect.Prepare("SELECT DISTINCT G FROM DTest", db, out SqlFailure? dgf))
        {
            Assert.Null(dgf);
            Assert.NotNull(distinctGuidPlan);
            Assert.Equal(15, distinctGuidPlan!.Columns[0].FieldType);
        }

        // 2. Unrecorded non-grouped derived-table (*), saved-view, and scalar-subquery Memo/Binary/OLE/GUID stay refused (never silently admitted).
        var viewDb = new SavedViewSqlDatabase(db, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["VMemo"] = "SELECT M FROM DTest",
            ["VBin"] = "SELECT B FROM DTest",
            ["VOle"] = "SELECT O FROM DTest",
            ["VGuid"] = "SELECT G FROM DTest",
        });

        (string Sql, string ExpectedRefusal)[] refused =
        [
            ("SELECT DISTINCT * FROM (SELECT M FROM DTest) AS S", "NotModelled.DistinctMemo"),
            ("SELECT DISTINCT * FROM (SELECT B FROM DTest) AS S", "NotModelled.DistinctLongBinary"),
            ("SELECT DISTINCT * FROM (SELECT O FROM DTest) AS S", "NotModelled.DistinctLongBinary"),
            ("SELECT DISTINCT M FROM VMemo", "NotModelled.DistinctMemo"),
            ("SELECT DISTINCT * FROM VBin", "NotModelled.DistinctLongBinary"),
            ("SELECT DISTINCT * FROM VOle", "NotModelled.DistinctLongBinary"),
            ("SELECT DISTINCT (SELECT B FROM DTest WHERE ID = 1) FROM DTest", "NotModelled.DistinctLongBinary"),
        ];
        foreach ((string sql, string expected) in refused)
        {
            using BoundSelect? bad = BoundSelect.Prepare(sql, viewDb, out SqlFailure? fail);
            Assert.Null(bad);
            Assert.NotNull(fail);
            Assert.Equal(expected, fail!.NotModelled);
        }

        // Saved view projecting GUID via SELECT DISTINCT * must also fail closed (never silently admitted).
        Assert.Null(BoundSelect.Prepare("SELECT DISTINCT * FROM VGuid", viewDb, out SqlFailure? vGuidFail));
        Assert.NotNull(vGuidFail);
        Assert.True(vGuidFail!.IsNotModelled && vGuidFail.NotModelled is "NotModelled.DistinctGuid" or "NotModelled.FieldType", vGuidFail.ToString());

        // Base-table OLE still fails ACE 3114 (evidence/r-sql-2-3/dr-long-values call 17).
        Assert.Null(BoundSelect.Prepare("SELECT DISTINCT O FROM DTest", db, out SqlFailure? oleFail));
        Assert.Equal(3114, oleFail!.Number);

        // Positive non-regression guard: bounded text expression over Memo (FieldType=10) still succeeds under DISTINCT.
        using (BoundSelect? leftMemoPlan = BoundSelect.Prepare("SELECT DISTINCT Left(M, 10) AS Lm FROM DTest", db, out SqlFailure? lbf))
        {
            Assert.Null(lbf);
            using SelectCursor? cur = SelectCursor.Open(leftMemoPlan!, db, ResultKind.Snapshot, out SqlFailure? lof);
            Assert.Null(lof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal("short-memo", ReadText(cur, 0));
            Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());
        }

        // Regression guard: SELECT DISTINCT Null still binds and returns one Null row (FieldType is null at bind, not 9).
        using (BoundSelect? nullPlan = BoundSelect.Prepare("SELECT DISTINCT Null AS N FROM DTest", db, out SqlFailure? nbf))
        {
            Assert.Null(nbf);
            using SelectCursor? cur = SelectCursor.Open(nullPlan!, db, ResultKind.Snapshot, out SqlFailure? nof);
            Assert.Null(nof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant nv, out _));
            Assert.Equal(VarType.Null, nv.Type);
            Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());
        }

        // 3. Base-table Memo > 255 fails ACE 3163 on both resident and spilled DISTINCT.
        string longMemo = new('m', 260);
        Assert.True(ActionExecutor.Execute($"INSERT INTO DTest (ID, M) VALUES (3, '{longMemo}')", db, options: DbFailOnError).Succeeded);
        using (BoundSelect? longMemoPlan = BoundSelect.Prepare("SELECT DISTINCT M FROM DTest", db, out SqlFailure? lmf))
        {
            Assert.Null(lmf);
            Assert.Null(SelectCursor.Open(longMemoPlan!, db, ResultKind.Snapshot, out SqlFailure? res3163));
            Assert.Equal(3163, res3163!.Number);

            using var store = new MemorySqlTempStore();
            Assert.Null(SelectCursor.Open(longMemoPlan!, db, ResultKind.Snapshot, null, TightSpillOptions(store), out SqlFailure? sp3163));
            Assert.Equal(3163, sp3163!.Number);
        }
    }

    /// <summary>Thin <see cref="ISqlDatabase"/> delegator that overrides <see cref="ExpressionContext.Collation"/> for locale-ordering tests.</summary>
    private sealed class CollationOverrideSqlDatabase(ISqlDatabase inner, TextCollation collation) : ISqlDatabase
    {
        public ExpressionContext Context { get; } = new(
            inner.Context.Lcid,
            inner.Context.Compare,
            databaseOrder: collation,
            use: inner.Context.Use,
            textOrder: inner.Context.TextOrder,
            ansi92Like: inner.Context.Ansi92Like);

        public TableDefinition? Table(string name) => inner.Table(name);

        public bool IsQuery(string name) => inner.IsQuery(name);

        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);

        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);

        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) =>
            inner.OpenIndex(table, index, out failure);
    }

    /// <summary>Thin <see cref="ISqlDatabase"/> delegator that exposes saved SELECT views for bind/DISTINCT tests.</summary>
    private sealed class SavedViewSqlDatabase(ISqlDatabase inner, IReadOnlyDictionary<string, string> views) : ISqlDatabase
    {
        public ExpressionContext Context => inner.Context;

        public TableDefinition? Table(string name) => inner.Table(name);

        public bool IsQuery(string name) => views.ContainsKey(name) || inner.IsQuery(name);

        public string? SavedSelectSql(string name) => views.TryGetValue(name, out string? sql) ? sql : inner.SavedSelectSql(name);

        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);

        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) =>
            inner.OpenIndex(table, index, out failure);
    }
}
