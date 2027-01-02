using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.LinkedSource;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 75 regression tests for BUG-CRB-128 (joined UPDATE TwoTable, single-table system-table DML refusal,
/// SourceParameterBinding VarType/ExtendedDateTime guards, SpillableHashTable streaming HashDrainCursor &amp;
/// post-transfer lease release) and BUG-CRB-119 (single-table DML domain functions &amp; FROM-less INSERT scalar subqueries).
/// </summary>
public sealed unsafe class Wave75SqlCatalogFixesTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string RDefMainSha = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static DatabaseCollation GeneralCollation => DatabaseCollation.For(new TextSortOrder(1033, 0, 1))!;

    [Fact]
    public void JoinedUpdate_RunFromOnly_classifies_TwoTable_and_enforces_R_SORT_3_collision_refusal()
    {
        // BUG-CRB-128: BoundSelect.Binder.RunFromOnly must call ClassifyTwoTable() so joined UPDATE
        // gets TwoTable classification and R-SORT-3 shortened-key collision handling
        // (evidence/r-q55-cat-pct/ffi-join-collision-cutoff-accdb).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE A (ID LONG PRIMARY KEY, K TEXT(255), V LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE B (ID LONG PRIMARY KEY, K TEXT(255), W LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_A_K ON A (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_B_K ON B (K)", db).Succeeded);

        // 1. TwoTable is populated on BoundAction.UpdateSelect.
        using (BoundAction? bound = BoundAction.Prepare(
                   "UPDATE A INNER JOIN B ON A.K = B.K SET A.V = B.W",
                   db,
                   out SqlFailure? bindFail))
        {
            Assert.Null(bindFail);
            Assert.NotNull(bound?.UpdateSelect?.TwoTable);
            Assert.Equal(TwoTableJoinForm.InnerEquality, bound!.UpdateSelect!.TwoTable!.Form);
            Assert.NotNull(bound.UpdateSelect.TwoTable.LeftIndex);
            Assert.NotNull(bound.UpdateSelect.TwoTable.RightIndex);
        }

        // 2. 201 * U+FB03 + 'x'/'y' (607 B encoded key) triggers NotModelled.IndexedJoinCollisionUpperLength
        //    on joined UPDATE just like SELECT (qualified.md R-SORT-3).
        string prefix201 = new('\uFB03', 201);
        Assert.True(ActionExecutor.Execute($"INSERT INTO A (ID, K, V) VALUES (1, '{prefix201}x', 10)", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO B (ID, K, W) VALUES (1, '{prefix201}y', 99)", db).Succeeded);

        ActionOutcome collide = ActionExecutor.Execute(
            "UPDATE A INNER JOIN B ON A.K = B.K SET A.V = B.W",
            db,
            options: 128);
        Assert.False(collide.Succeeded);
        Assert.Equal("NotModelled.IndexedJoinCollisionUpperLength", collide.Failure?.NotModelled);
        Assert.Equal("10", db.ReadSelect("SELECT V FROM A WHERE ID = 1")[0][0].Integer);

        // 3. Declared PARAMETERS shadowing a column name in joined UPDATE uses SourceScope consistently
        //    with Wave 71 (evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where c92cc58be8.a1 calls 173-180).
        Assert.True(ActionExecutor.Execute("CREATE TABLE P (ID LONG PRIMARY KEY, R LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE C (ID LONG PRIMARY KEY, PID LONG, Tag LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO P (ID, R) VALUES (1, 10)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO C (ID, PID, Tag) VALUES (1, 1, 5)", db).Succeeded);

        using BoundAction? paramUpd = BoundAction.Prepare(
            "PARAMETERS R LONG; UPDATE P INNER JOIN C ON P.ID = C.PID SET P.R = R + C.Tag WHERE P.R = 10",
            db,
            out SqlFailure? pBindFail);
        Assert.Null(pBindFail);
        Assert.NotNull(paramUpd);
        using OwnedVariant pVal = OwnedVariant.FromInt32(100);
        ActionOutcome pRes = ActionExecutor.Execute(paramUpd!, db, options: 128, parameters: [*pVal.Pointer]);
        Assert.True(pRes.Succeeded, pRes.Failure?.ToString());
        Assert.Equal(1, pRes.RecordsAffected);
        Assert.Equal("105", db.ReadSelect("SELECT R FROM P WHERE ID = 1")[0][0].Integer);
    }

    [Fact]
    public void ActionBinder_refuses_single_table_DML_against_system_tables()
    {
        // BUG-CRB-128: Single-table INSERT, UPDATE, and DELETE targeting system tables must refuse at bind
        // with NotModelled.SystemTableAction so SQL DML cannot mutate or wipe MSysObjects/MSysRelationships.
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        string[] statements =
        [
            "DELETE FROM MSysObjects",
            "DELETE FROM MSysObjects WHERE Name = 'T'",
            "UPDATE MSysObjects SET Flags = 0",
            "INSERT INTO MSysObjects (Id, Name, Type, Flags) VALUES (9999, 'Fake', 1, 0)",
            "INSERT INTO MSysObjects (Id, Name, Type, Flags) SELECT 9999, 'Fake', 1, 0",
            "DELETE FROM MSysRelationships",
            "UPDATE MSysRelationships SET szRelationship = 'X'",
            "INSERT INTO MSysRelationships (szRelationship) VALUES ('X')",
            "DELETE FROM MSysACEs",
            "DELETE FROM MSysQueries",
            "DELETE FROM MSysComplexColumns",
        ];

        foreach (string sql in statements)
        {
            ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
            Assert.False(res.Succeeded, $"Expected refusal for: {sql}");
            Assert.Equal("NotModelled.SystemTableAction", res.Failure?.NotModelled);
        }

        // Verify catalog remains intact after refused DML attempts.
        Assert.NotNull(db.Table("MSysObjects"));
        Assert.NotNull(db.Table("MSysRelationships"));
    }

    [Fact]
    public void SourceParameterBinding_refuses_object_error_record_and_modifier_flags_and_guards_ExtendedDateTime_non_date()
    {
        // BUG-CRB-128: SourceParameterBinding.TryBindValue refuses unsupported object/error/record/modifier VarTypes
        // cleanly instead of storing raw interface pointers or stripping modifier bits via VarTypes.Base,
        // and does not read Double bits from non-Date values on ExtendedDateTime bindings.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        var variantBinding = new SourceParameterBinding(
            0,
            "@pAny",
            new SourceSqlTypeDescriptor("SQL_VARIANT", 0, MaxLength: 64, Nullable: true),
            VarType.Variant,
            LocalNativeType: null,
            TransferVarType: VarType.Variant);

        VarType[] unsupportedTypes =
        [
            VarType.Dispatch,
            VarType.Unknown,
            VarType.Error,
            VarType.Record,
            VarType.Variant,
            VarType.UI2,
            VarType.UI4,
            VarType.UI8,
            VarType.Int,
            VarType.UInt,
            (VarType)31,                              // VT_LPWSTR
            (VarType)(0x1000 | (ushort)VarType.Bstr), // VT_VECTOR | VT_BSTR
            (VarType)(0x1000 | (ushort)VarType.I4),   // VT_VECTOR | VT_I4
        ];

        foreach (VarType vt in unsupportedTypes)
        {
            var raw = new NativeVariant { Vt = (ushort)vt, Pointer = 0x12345678 };
            Assert.False(variantBinding.TryBindValue(raw, db.Context, out _, out SqlFailure? fail));
            Assert.Equal("NotModelled.LinkedSource.UnsupportedParameterVarType", fail?.NotModelled);
        }

        // Non-finite VT_DATE fails 3464 cleanly.
        var nanDate = new NativeVariant { Vt = (ushort)VarType.Date, Double = double.NaN };
        Assert.False(variantBinding.TryBindValue(nanDate, db.Context, out _, out SqlFailure? nanFail));
        Assert.Equal(3464, nanFail?.Number);

        // Non-Date BSTR value on ExtendedDateTime binding with TimePrecision = 0 must fail cleanly with 3464
        // (not misinterpret BSTR pointer bits as fractional Double -> SubDayTimePrecisionTruncation).
        var dt2ZeroPrec = new SourceParameterBinding(
            1,
            "@pDt2",
            new SourceSqlTypeDescriptor("DATETIME2", 93, TimePrecision: 0, Nullable: true),
            VarType.Date,
            LocalNativeType: NativeTypes.ExtendedDateTime,
            TransferVarType: VarType.Date,
            TimePrecision: 0);
        using OwnedVariant textVal = OwnedVariant.FromText("2026-06-01");
        Assert.False(dt2ZeroPrec.TryBindValue(*textVal.Pointer, db.Context, out _, out SqlFailure? dt2Fail));
        Assert.Equal(3464, dt2Fail?.Number);

        // Whole-second VT_DATE (#2026-06-01 12:00:00#) succeeds on DATETIME2(0) (TimePrecision = 0 means 0 fractional-second
        // digits, not day-only DATE truncation; BUG-CRB-084/093, r-q49-dt2-draftprops), while sub-second VT_DATE refuses cleanly.
        var noonDate = new NativeVariant { Vt = (ushort)VarType.Date, Double = 46174.5 };
        Assert.True(dt2ZeroPrec.TryBindValue(noonDate, db.Context, out BoundSourceParameter? boundNoon, out SqlFailure? noonFail), noonFail?.ToString());
        Assert.Equal(46174.5, boundNoon!.DoubleBits);

        var subSecDate = new NativeVariant { Vt = (ushort)VarType.Date, Double = 46174.5 + (0.5 / 86_400.0) };
        Assert.False(dt2ZeroPrec.TryBindValue(subSecDate, db.Context, out _, out SqlFailure? truncFail));
        Assert.Equal("NotModelled.LinkedSource.TimePrecisionTruncation", truncFail?.NotModelled);
    }

    [Fact]
    public void SpillableHashTable_streams_ascending_via_HashDrainCursor_with_budget_accounting_and_post_transfer_lease_release()
    {
        // BUG-CRB-128: SpillableHashTable.TryDrainAscending streams through HashDrainCursor with per-record
        // BudgetLease accounting (both resident and spilled, distinct and bag modes), cleans up on early Dispose,
        // and TransitionToSpillContinuation releases each resident entry's lease only after _spillSorter.TryAdd.
        using var store = new MemorySqlTempStore();
        var comparer = new SqlKeyComparer(GeneralCollation);

        // 1. Spilled distinct streaming drain with duplicateValidator and tight budget.
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 2400, cleanupReserveBytes: 4096, residentDirectoryLimitBytes: 1800);
        var opts = new SqlExecutionOptions { Budget = budget, TempStore = store, HashSeed = 4242UL };
        using (var distinct = new SpillableHashDistinct(comparer, keyCount: 1, payloadCount: 1, budget, store, opts))
        {
            for (int i = 0; i < 120; i++)
            {
                int key = 40 - (i % 40); // keys 1..40, 3 duplicates each
                using OwnedVariant kv = OwnedVariant.FromText($"K{key:D3}");
                using OwnedVariant pv = OwnedVariant.FromInt32(i);
                Assert.True(distinct.TryInsert([*kv.Pointer], [*pv.Pointer], orderToken: i, provenanceHandle: (uint)i, out _, out SqlFailure? insFail), insFail?.ToString());
            }
            Assert.True(distinct.SpilledToContinuation);
            Assert.True(budget.PeakOrdinaryUsedBytes <= budget.OrdinaryLimitBytes);

            Assert.True(distinct.TryDrainAscending(out HashDrainCursor? cursor, out SqlFailure? drainFail), drainFail?.ToString());
            var keys = new List<string>();
            using (cursor!)
            {
                while (cursor.TryNext(out SortSpillRecord rec, out SqlFailure? nextFail))
                {
                    Assert.Null(nextFail);
                    keys.Add(Bstrs.Chars(rec.KeyCells[0].Pointer).ToString());
                    Assert.True(budget.OrdinaryUsedBytes <= budget.OrdinaryLimitBytes);
                    rec.Dispose();
                }
            }
            Assert.Equal(40, keys.Count);
            Assert.Equal(Enumerable.Range(1, 40).Select(k => $"K{k:D3}").ToList(), keys);
        }
        Assert.Equal(0L, budget.OrdinaryUsedBytes);
        Assert.Equal(0L, budget.GetUsed(BudgetAccount.RowValueOwners));
        Assert.Equal(store.CreatedCount, store.DeletedCount);

        // 2. Early disposal mid-stream releases pending/resident leases and retires spilled runs.
        var earlyBudget = new SqlExecutionBudget(ordinaryLimitBytes: 2400, cleanupReserveBytes: 4096, residentDirectoryLimitBytes: 1800);
        using (var earlyTable = new SpillableHashTable(comparer, keyCount: 1, payloadCount: 1, earlyBudget, store, allowDuplicates: false))
        {
            for (int i = 0; i < 80; i++)
            {
                using OwnedVariant kv = OwnedVariant.FromText($"Row-{i % 25:D2}");
                using OwnedVariant pv = OwnedVariant.FromInt32(i);
                Assert.True(earlyTable.TryInsert([*kv.Pointer], [*pv.Pointer], i, (uint)i, out _, out SqlFailure? f), f?.ToString());
            }
            Assert.True(earlyTable.SpilledToContinuation);
            Assert.True(earlyTable.TryDrainAscending(out HashDrainCursor? cursor, out SqlFailure? df), df?.ToString());
            using (cursor!)
            {
                Assert.True(cursor.TryNext(out SortSpillRecord first, out SqlFailure? nf), nf?.ToString());
                first.Dispose();
                // Dispose early after reading only 1 of 25 distinct keys.
            }
        }
        Assert.Equal(0L, earlyBudget.OrdinaryUsedBytes);
        Assert.Equal(0L, earlyBudget.GetUsed(BudgetAccount.RowValueOwners));
        Assert.Equal(store.CreatedCount, store.DeletedCount);

        // 3. Resident early disposal releases unconsumed resident entry leases cleanly.
        var resBudget = new SqlExecutionBudget(ordinaryLimitBytes: 64 * 1024, cleanupReserveBytes: 4096);
        using (var resTable = new SpillableHashTable(comparer, keyCount: 1, payloadCount: 1, resBudget, store, allowDuplicates: false))
        {
            for (int i = 0; i < 5; i++)
            {
                using OwnedVariant kv = OwnedVariant.FromText($"Res-{5 - i}");
                using OwnedVariant pv = OwnedVariant.FromInt32(i);
                Assert.True(resTable.TryInsert([*kv.Pointer], [*pv.Pointer], i, (uint)i, out _, out SqlFailure? f), f?.ToString());
            }
            Assert.False(resTable.SpilledToContinuation);
            Assert.True(resTable.TryDrainAscending(out HashDrainCursor? cursor, out SqlFailure? df), df?.ToString());
            // Directory leases released; remaining resident payload leases stay active until consumed or disposed.
            Assert.Equal(0L, resBudget.GetUsed(BudgetAccount.ResidentDirectories));
            Assert.True(resBudget.GetUsed(BudgetAccount.RowValueOwners) > 0L);
            using (cursor!)
            {
                Assert.True(cursor.TryNext(out SortSpillRecord first, out SqlFailure? nf), nf?.ToString());
                Assert.Equal("Res-1", Bstrs.Chars(first.KeyCells[0].Pointer).ToString());
                first.Dispose();
            }
        }
        Assert.Equal(0L, resBudget.OrdinaryUsedBytes);
        Assert.Equal(0L, resBudget.GetUsed(BudgetAccount.RowValueOwners));

        // 4. Spilled bag mode (allowDuplicates: true) preserves all duplicates in (SQL key, OrderToken) order.
        var bagBudget = new SqlExecutionBudget(ordinaryLimitBytes: 1600, cleanupReserveBytes: 4096, residentDirectoryLimitBytes: 1200);
        using (var bagTable = new SpillableHashTable(comparer, keyCount: 1, payloadCount: 1, bagBudget, store, allowDuplicates: true))
        {
            for (int i = 0; i < 60; i++)
            {
                using OwnedVariant kv = OwnedVariant.FromInt32(i % 10);
                using OwnedVariant pv = OwnedVariant.FromInt32(i);
                Assert.True(bagTable.TryInsert([*kv.Pointer], [*pv.Pointer], i, (uint)i, out _, out SqlFailure? f), f?.ToString());
            }
            Assert.True(bagTable.SpilledToContinuation);
            Assert.True(bagTable.TryDrainAscending(out HashDrainCursor? cursor, out SqlFailure? df), df?.ToString());
            int count = 0;
            int prevKey = int.MinValue;
            long prevTok = long.MinValue;
            using (cursor!)
            {
                while (cursor.TryNext(out SortSpillRecord rec, out SqlFailure? nf))
                {
                    Assert.Null(nf);
                    int k = (int)rec.KeyCells[0].Int64;
                    Assert.True(k > prevKey || (k == prevKey && rec.OrderToken > prevTok));
                    prevKey = k;
                    prevTok = rec.OrderToken;
                    count++;
                    rec.Dispose();
                }
            }
            Assert.Equal(60, count);
        }
        Assert.Equal(0L, bagBudget.OrdinaryUsedBytes);
        Assert.Equal(store.CreatedCount, store.DeletedCount);
    }

    [Fact]
    public void SingleTable_DML_evaluates_domain_functions_matching_r_def_expr_sql()
    {
        // BUG-CRB-119: ActionRowContext implements EvaluateDomain via DomainEvaluator.Evaluate.
        // Matches evidence/r-def-expr-sql/sql-insert-values-forms (7ffaec6fa3.a1):
        // - call 143: INSERT INTO U (ID, K) VALUES (14, (SELECT Max(S) FROM Dm)) -> ACE 3067
        // - call 153: INSERT INTO U (ID, K) VALUES (15, DLookup('S', 'Dm', 'ID = 2')) -> succeeds (RecordsAffected = 1)
        using var db = new WritableSqlFixture(RDefMainSha);

        // Call 143: top-level subquery in INSERT VALUES stays ACE 3067.
        ActionOutcome subInValues = ActionExecutor.Execute(
            "INSERT INTO U (ID, K) VALUES (14, (SELECT Max(S) FROM Dm))",
            db,
            options: 128);
        Assert.False(subInValues.Succeeded);
        Assert.Equal(3067, subInValues.Failure?.Number);

        // Call 153: DLookup in INSERT VALUES succeeds and inserts Dm row 2's S value.
        string expectedS2 = db.ReadSelect("SELECT S FROM Dm WHERE ID = 2")[0][0].Text!;
        ActionOutcome insDom = ActionExecutor.Execute(
            "INSERT INTO U (ID, K) VALUES (15, DLookup('S', 'Dm', 'ID = 2'))",
            db,
            options: 128);
        Assert.True(insDom.Succeeded, insDom.Failure?.ToString());
        Assert.Equal(1, insDom.RecordsAffected);
        Assert.Equal(expectedS2, db.ReadSelect("SELECT K FROM U WHERE ID = 15")[0][0].Text);

        // Single-table UPDATE using DLookup in SET and DCount in WHERE.
        string expectedS1 = db.ReadSelect("SELECT S FROM Dm WHERE ID = 1")[0][0].Text!;
        Assert.NotNull(expectedS1);
        ActionOutcome updDom = ActionExecutor.Execute(
            "UPDATE U SET K = DLookup('S', 'Dm', 'ID = 1') WHERE ID = 15 AND DCount('*', 'Dm') > 0",
            db,
            options: 128);
        Assert.True(updDom.Succeeded, updDom.Failure?.ToString());
        Assert.Equal(1, updDom.RecordsAffected);
        Assert.Equal(expectedS1, db.ReadSelect("SELECT K FROM U WHERE ID = 15")[0][0].Text);

        // Single-table DELETE using DLookup in WHERE.
        ActionOutcome delDom = ActionExecutor.Execute(
            "DELETE FROM U WHERE K = DLookup('S', 'Dm', 'ID = 1')",
            db,
            options: 128);
        Assert.True(delDom.Succeeded, delDom.Failure?.ToString());
        Assert.Equal(1, delDom.RecordsAffected);
        Assert.Empty(db.ReadSelect("SELECT ID FROM U WHERE ID = 15"));

        // Domain error (missing table -> 3078, system table -> 3112) surfaces ACE error cleanly.
        ActionOutcome missingDom = ActionExecutor.Execute(
            "INSERT INTO U (ID, K) VALUES (16, DLookup('S', 'NoSuchDomTable'))",
            db,
            options: 128);
        Assert.False(missingDom.Succeeded);
        Assert.Equal(3078, missingDom.Failure?.Number);

        ActionOutcome sysDom = ActionExecutor.Execute(
            "INSERT INTO U (ID, K) VALUES (17, DLookup('Name', 'MSysObjects'))",
            db,
            options: 128);
        Assert.False(sysDom.Succeeded);
        Assert.Equal(3112, sysDom.Failure?.Number);

        // Matches evidence/r-fix-expr-sql/update-assignment-reseeded (92fbe9f025.a1 seqs 2692 & 2935):
        // UPDATE Dm SET N = DMax('N', 'Dm') WHERE ID = 8 -> RecordsAffected = 1;
        // UPDATE Dm SET N = DCount('*', 'Dm') -> RecordsAffected = 8, all N = 8.
        ActionOutcome updDMax = ActionExecutor.Execute(
            "UPDATE Dm SET N = DMax('N', 'Dm') WHERE ID = 8",
            db,
            options: 128);
        Assert.True(updDMax.Succeeded, updDMax.Failure?.ToString());
        Assert.Equal(1, updDMax.RecordsAffected);

        ActionOutcome updDCount = ActionExecutor.Execute(
            "UPDATE Dm SET N = DCount('*', 'Dm')",
            db,
            options: 128);
        Assert.True(updDCount.Succeeded, updDCount.Failure?.ToString());
        Assert.Equal(8, updDCount.RecordsAffected);
        Assert.All(db.ReadSelect("SELECT N FROM Dm"), row => Assert.Equal("8", row[0].Integer));
    }

    [Fact]
    public void InsertSelect_fromless_evaluates_domain_functions_and_refuses_unrecorded_subqueries()
    {
        // BUG-CRB-119: FROM-less INSERT INTO ... SELECT evaluates domain functions via ActionRowContext while keeping
        // unrecorded scalar subqueries in FROM-less INSERT ... SELECT honestly refused as NotModelled.Subquery
        // (r-def-expr-sql/sql-insert-values-forms records only literal FROM-less SELECT and VALUES scalar subquery -> 3067).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Ref (ID LONG PRIMARY KEY, V LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Dest (ID LONG PRIMARY KEY, V LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Ref (ID, V) VALUES (1, 40)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Ref (ID, V) VALUES (2, 75)", db).Succeeded);

        // 1. Domain function in FROM-less INSERT INTO ... SELECT works via ActionRowContext.
        ActionOutcome domFromless = ActionExecutor.Execute(
            "INSERT INTO Dest (ID, V) SELECT 1, DSum('V', 'Ref')",
            db,
            options: 128);
        Assert.True(domFromless.Succeeded, domFromless.Failure?.ToString());
        Assert.Equal(1, domFromless.RecordsAffected);
        Assert.Equal("115", db.ReadSelect("SELECT V FROM Dest WHERE ID = 1")[0][0].Integer);

        // 2. Scalar subquery in FROM-less INSERT INTO ... SELECT fails ACE 3067
        // (evidence/r-q125-sql-clauses/action-subqueries-{accdb,mdb} ins-const-sel).
        ActionOutcome unrecordedSub = ActionExecutor.Execute(
            "INSERT INTO Dest (ID, V) SELECT 2, (SELECT Max(V) FROM Ref)",
            db,
            options: 128);
        Assert.False(unrecordedSub.Succeeded);
        Assert.False(unrecordedSub.Failure!.IsNotModelled);
        Assert.Equal(3067, unrecordedSub.Failure.Number);
    }
}
