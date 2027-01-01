using System.Diagnostics;
using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Sql;
using CalcDb.Sql.Planning;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using Xunit.Abstractions;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave W225 Track B tests (<c>v1.4.1</c> DAO/Core Perf Polish; <c>W-08</c>, <c>W-14</c>, <c>II-12</c>, <c>II-15</c>;
/// <c>docs/work/perf-v1.3.1-baseline.md</c> §6; <c>evidence/r-q2-cursor-dao/pop-snapshot-select-noorder-big</c>,
/// <c>evidence/r-q124-getrows-ceiling/</c>, <c>evidence/r-def-cursor-dao/delete-by-other-cursor-current-row</c>,
/// <c>evidence/r-dec-read/</c>):
/// <list type="bullet">
/// <item><b>Deliverable 1 (<c>sql-snapshot-movenext-loop-100k</c>):</b> Uncontested single-epoch lazy snapshot fast path,
/// direct <c>RowReader</c> base-column <c>Field.Value</c> decoding (zero managed <c>string</c> allocations &amp;
/// single-copy BSTRs), fast <c>TransactionRefusal</c> (<c>HasAnyPotentialUnpublished</c>), and exact <c>CUR-POP</c>
/// snapshot isolation fallback when a concurrent writer commits mid-scan (preserving pre-commit values, <c>Decimal(38)</c>
/// 3000, <c>3167</c>, <c>Complex</c>, and <c>ExtendedDateTime</c>).</item>
/// <item><b>Deliverable 2 (<c>qdf-param-loop-1000</c>):</b> 1,000-iteration parameterized
/// <c>QueryDef.OpenRecordset(dbOpenSnapshot)</c> + <c>GetRows(100)</c> loop verifying exact results, low DAO+SQL
/// managed allocation budget, <c>PreparedPlanCache</c> hits, <c>ReadBatch</c> path, compact pooled
/// <c>DaoGetRowsBuffer</c> chunks, and zero-file <c>LazySqlTempStore</c> cleanup.</item>
/// <item><b>Deliverable 3 (<c>sql-dynaset-getrows-uptime-100k</c>):</b> Exact <c>10</c> <c>isam.field.decodes</c>/row
/// (eliminating the redundant 11th decode from <c>Cursor.Read(standIndex)</c>) across 10-column Dynaset and Snapshot
/// <c>MoveLast -&gt; MoveFirst -&gt; GetRows(N)</c>, with exact value parity and <c>r-q124</c> / <c>3167</c> /
/// <c>Decimal(38)</c> edge preservation.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave225DaoPerfPolishTests(ITestOutputHelper output) : ComManagedTestBase
{
    private const int DbFailOnError = 128;

    // =========================================================================
    // 1. Lazy unordered Snapshot MoveNext + 10-col Field.Value parity & CUR-POP
    // =========================================================================

    [Fact]
    public void Snapshot_MoveNext_10col_FieldValue_direct_read_matches_Dynaset_and_preserves_CUR_POP_isolation()
    {
        string dbPath = CreateFreshDatabase("w225-snap-10col-curpop.accdb", DbVersion120);
        ExecuteAdoDdl(
            dbPath,
            "CREATE TABLE Wide10 (" +
            "Id LONG CONSTRAINT PK_Wide10 PRIMARY KEY, " +
            "I4 LONG, " +
            "Dbl DOUBLE, " +
            "Cur CURRENCY, " +
            "Dt DATETIME, " +
            "Txt1 TEXT(40), " +
            "Txt2 TEXT(40), " +
            "OptLong LONG, " +
            "OptTxt TEXT(40), " +
            "Flag BIT)");

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            // Seed 700 rows (> 501 LazyChunk500 frontier) with mixed types + NULLs in OptLong/OptTxt.
            RecordsetObject tbl = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "Wide10", DbOpenTable)));
            DispatchObject tblFlds = Recover<DispatchObject>(Ok(Get(tbl, "Fields")));
            DispatchObject[] tf = new DispatchObject[10];
            for (int c = 0; c < 10; c++)
            {
                tf[c] = Item(tblFlds, c);
            }
            for (int i = 1; i <= 700; i++)
            {
                Ok(Method(tbl, "AddNew"));
                Ok(Put(tf[0], "Value", i));
                Ok(Put(tf[1], "Value", i * 7));
                Ok(Put(tf[2], "Value", i * 1.25d));
                Ok(Put(tf[3], "Value", i * 2.50d));
                Ok(Put(tf[4], "Value", $"2026-01-{(i % 28) + 1:00}"));
                Ok(Put(tf[5], "Value", $"Alpha-{i}"));
                Ok(Put(tf[6], "Value", $"Beta-{i}"));
                if (i % 3 != 0)
                {
                    Ok(Put(tf[7], "Value", i * 11));
                }
                if (i % 5 != 0)
                {
                    Ok(Put(tf[8], "Value", $"Opt-{i}"));
                }
                Ok(Put(tf[9], "Value", (i & 1) == 0));
                Ok(Method(tbl, "Update"));
            }
            Ok(Method(tbl, "Close"));
            // Close & reopen after Table-type seeding so SQL UPDATE runs on a fresh session without a prior lazy burst.
            Ok(Method(db, "Close"));
            db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);

            const string sql = "SELECT Id, I4, Dbl, Cur, Dt, Txt1, Txt2, OptLong, OptTxt, Flag FROM Wide10";

            // Part A: Uncontested Snapshot vs Dynaset MoveNext + cached Field.Value parity + exact 10 field decodes/row.
            SelectRecordsetObject dyn = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenDynaset)));
            SelectRecordsetObject snap = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
            try
            {
                DispatchObject dynFlds = Recover<DispatchObject>(Ok(Get(dyn, "Fields")));
                DispatchObject snapFlds = Recover<DispatchObject>(Ok(Get(snap, "Fields")));
                DispatchObject[] df = new DispatchObject[10];
                DispatchObject[] sf = new DispatchObject[10];
                for (int c = 0; c < 10; c++)
                {
                    df[c] = Item(dynFlds, c);
                    sf[c] = Item(snapFlds, c);
                }

                // Warm 1 row first so one-time caches/evaluators are initialized.
                long decodesBefore = CostCounters.Current.FieldDecodes;
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                int snapRows = 0;
                Dictionary<int, (int I4, double Dbl, long Cur, double Dt, string Txt1, string Txt2, int? OptLong, string? OptTxt, bool Flag)> snapMap = new(700);
                while (!BoolValue(Ok(Get(snap, "EOF"))))
                {
                    int id = Int32Value(Ok(Get(sf[0], "Value")));
                    int i4 = Int32Value(Ok(Get(sf[1], "Value")));
                    CallResult dblRes = Ok(Get(sf[2], "Value"));
                    double dbl = dblRes.Scalar.Double;
                    CallResult curRes = Ok(Get(sf[3], "Value"));
                    long cur = curRes.Scalar.Int64;
                    CallResult dtRes = Ok(Get(sf[4], "Value"));
                    double dt = dtRes.Scalar.Double;
                    string txt1 = TextValue(Ok(Get(sf[5], "Value")));
                    string txt2 = TextValue(Ok(Get(sf[6], "Value")));
                    CallResult optLRes = Ok(Get(sf[7], "Value"));
                    int? optLong = optLRes.Scalar.Vt == (ushort)VarType.Null ? null : (int)optLRes.Scalar.Int64;
                    CallResult optTRes = Ok(Get(sf[8], "Value"));
                    string? optTxt = optTRes.Value is null && optTRes.Scalar.Vt == (ushort)VarType.Null
                        ? null
                        : TextValue(optTRes);
                    bool flag = BoolValue(Ok(Get(sf[9], "Value")));

                    snapMap[id] = (i4, dbl, cur, dt, txt1, txt2, optLong, optTxt, flag);
                    snapRows++;
                    Ok(Method(snap, "MoveNext"));
                }
                long decodesDelta = CostCounters.Current.FieldDecodes - decodesBefore;
                long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
                output.WriteLine($"Snapshot 700x10 MoveNext loop: fieldDecodes={decodesDelta} ({decodesDelta / (double)snapRows:F2}/row), alloc={allocDelta:N0} B");

                Assert.Equal(700, snapRows);
                Assert.Equal(700 * 10, decodesDelta);

                // Verify every single row & column matches Dynaset bit-for-bit.
                int dynRows = 0;
                while (!BoolValue(Ok(Get(dyn, "EOF"))))
                {
                    int id = Int32Value(Ok(Get(df[0], "Value")));
                    Assert.True(snapMap.TryGetValue(id, out var expected), $"Missing Id={id} in Snapshot");
                    Assert.Equal(expected.I4, Int32Value(Ok(Get(df[1], "Value"))));
                    Assert.Equal(expected.Dbl, Ok(Get(df[2], "Value")).Scalar.Double);
                    Assert.Equal(expected.Cur, Ok(Get(df[3], "Value")).Scalar.Int64);
                    Assert.Equal(expected.Dt, Ok(Get(df[4], "Value")).Scalar.Double);
                    Assert.Equal(expected.Txt1, TextValue(Ok(Get(df[5], "Value"))));
                    Assert.Equal(expected.Txt2, TextValue(Ok(Get(df[6], "Value"))));
                    CallResult dOptL = Ok(Get(df[7], "Value"));
                    int? actualOptL = dOptL.Scalar.Vt == (ushort)VarType.Null ? null : (int)dOptL.Scalar.Int64;
                    Assert.Equal(expected.OptLong, actualOptL);
                    CallResult dOptT = Ok(Get(df[8], "Value"));
                    string? actualOptT = dOptT.Value is null && dOptT.Scalar.Vt == (ushort)VarType.Null
                        ? null
                        : TextValue(dOptT);
                    Assert.Equal(expected.OptTxt, actualOptT);
                    Assert.Equal(expected.Flag, BoolValue(Ok(Get(df[9], "Value"))));
                    dynRows++;
                    Ok(Method(dyn, "MoveNext"));
                }
                Assert.Equal(700, dynRows);
            }
            finally
            {
                Ok(Method(dyn, "Close"));
                Ok(Method(snap, "Close"));
            }

            // Part B: CUR-POP snapshot isolation mid-scan — fast path MUST fall back to isolated ReadView once PublishedSerial advances!
            int baselineViews = db.Session.Cache.CaptureRetentionAccounting().RegisteredViews;
            SelectRecordsetObject isoSnap = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
            try
            {
                DispatchObject isoFlds = Recover<DispatchObject>(Ok(Get(isoSnap, "Fields")));
                DispatchObject fId = Item(isoFlds, 0);
                DispatchObject fI4 = Item(isoFlds, 1);
                DispatchObject fTxt1 = Item(isoFlds, 5);
                DispatchObject fOptTxt = Item(isoFlds, 8);

                // Read row 0 on uncontested fast path (positions _directBaseReader on row 0).
                int row0Id = Int32Value(Ok(Get(fId, "Value")));
                Assert.Equal(row0Id * 7, Int32Value(Ok(Get(fI4, "Value"))));
                Assert.Equal($"Alpha-{row0Id}", TextValue(Ok(Get(fTxt1, "Value"))));

                // First MoveNext populates chunk 1 [0..501) at serial S0.
                Ok(Method(isoSnap, "MoveNext"));
                int row1Id = Int32Value(Ok(Get(fId, "Value")));
                Assert.Equal(row1Id * 7, Int32Value(Ok(Get(fI4, "Value"))));
                ulong serialBeforeWrite = db.Session.Cache.PublishedSerial;

                // Concurrent writer commits mid-scan (advances PublishedSerial -> invalidates uncontested fast path!).
                // Keep replacement text same/shorter length so in-place update does not extend file beyond ReadView extent.
                Ok(Method(db, "Execute", "UPDATE Wide10 SET I4 = I4 + 90000, Txt1 = 'MUT1', OptTxt = 'MUT2' WHERE Id <= 650", DbFailOnError));
                Assert.True(db.Session.Cache.PublishedSerial > serialBeforeWrite);

                // Reading remaining columns on ALREADY-POSITIONED row 1 (same ordinal!) MUST STILL see pre-commit values!
                Assert.Equal(row1Id * 7, Int32Value(Ok(Get(fI4, "Value"))));
                Assert.Equal($"Alpha-{row1Id}", TextValue(Ok(Get(fTxt1, "Value"))));
                if (row1Id % 5 != 0)
                {
                    Assert.Equal($"Opt-{row1Id}", TextValue(Ok(Get(fOptTxt, "Value"))));
                }

                // MoveFirst back to chunk 1 row 0 MUST STILL see pre-commit values across all 10 columns!
                Ok(Method(isoSnap, "MoveFirst"));
                Assert.Equal(row0Id, Int32Value(Ok(Get(fId, "Value"))));
                Assert.Equal(row0Id * 7, Int32Value(Ok(Get(fI4, "Value"))));
                Assert.Equal($"Alpha-{row0Id}", TextValue(Ok(Get(fTxt1, "Value"))));

                // Advancing into unpopulated chunk 2 (row 550) populates at S1 -> sees post-commit values!
                Ok(Method(isoSnap, "Move", 550));
                int row550Id = Int32Value(Ok(Get(fId, "Value")));
                Assert.Equal(row550Id * 7 + 90000, Int32Value(Ok(Get(fI4, "Value"))));
                Assert.Equal("MUT1", TextValue(Ok(Get(fTxt1, "Value"))));
                Assert.Equal("MUT2", TextValue(Ok(Get(fOptTxt, "Value"))));
            }
            finally
            {
                Ok(Method(isoSnap, "Close"));
            }
            Assert.Equal(baselineViews, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Direct_base_FieldValue_preserves_Decimal38_3000_Dynaset_deleted_3167_and_ExtendedDateTime()
    {
        string dbPath = CreateFreshDatabase("w225-direct-edges.accdb", DbVersion120);
        ExecuteAdoDdl(dbPath, "CREATE TABLE EdgeT (Id LONG CONSTRAINT PK_EdgeT PRIMARY KEY, Dt2 DATETIME2, Txt TEXT(20))");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            // Add a precision-38 Decimal column via DAO TableDef.CreateField(name, dbDecimal=20) — matches r-wire/read-dao.
            DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            DispatchObject td = Item(tdefs, "EdgeT");
            DispatchObject tdFields = Recover<DispatchObject>(Ok(Get(td, "Fields")));
            DispatchObject decField = Recover<DispatchObject>(Ok(Method(td, "CreateField", "Dec38", 20)));
            Ok(Method(tdFields, "Append", decField));
            Ok(Method(db, "Close"));
            db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);

            Ok(Method(db, "Execute", "INSERT INTO EdgeT (Id, Dec38, Dt2, Txt) VALUES (1, 12345, '2026-05-06 07:08:09.1234567', 'One')", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO EdgeT (Id, Dec38, Dt2, Txt) VALUES (2, NULL, '2026-05-07 01:02:03.0000000', 'Two')", DbFailOnError));

            // 1. Read col 0 (Id) first so _directBaseReader is positioned, then read col 1 (Dec38 -> 3000) & col 2 (Dt2).
            SelectRecordsetObject snap = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Id, Dec38, Dt2, Txt FROM EdgeT", DbOpenSnapshot)));
            try
            {
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(snap, "Fields")));
                Assert.Equal(1, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
                AssertDaoFailure(Get(Item(flds, 1), "Value"), 3000, "DAO.Field", DaoErrors.DecimalPrecision38, publishesErrorInfo: true);
                Assert.Contains("2026", TextValue(Ok(Get(Item(flds, 2), "Value"))), StringComparison.Ordinal);
                Assert.Equal("One", TextValue(Ok(Get(Item(flds, 3), "Value"))));

                Ok(Method(snap, "MoveNext"));
                Assert.Equal(2, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
                Assert.Equal((ushort)VarType.Null, Ok(Get(Item(flds, 1), "Value")).Scalar.Vt);
                Assert.Equal("Two", TextValue(Ok(Get(Item(flds, 3), "Value"))));
            }
            finally
            {
                Ok(Method(snap, "Close"));
            }

            // 2. Externally deleted Dynaset row AFTER reading col 0 -> col 3 MUST still fail DAO 3167!
            SelectRecordsetObject dyn = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Id, Txt FROM EdgeT ORDER BY Id", DbOpenDynaset)));
            try
            {
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(dyn, "Fields")));
                Assert.Equal(1, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
                // Delete row 1 through another statement while dyn stays on ordinal 0!
                Ok(Method(db, "Execute", "DELETE FROM EdgeT WHERE Id = 1", DbFailOnError));
                AssertDaoFailure(Get(Item(flds, 1), "Value"), 3167, "DAO.Field", DaoErrors.RecordDeleted, publishesErrorInfo: true);
            }
            finally
            {
                Ok(Method(dyn, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // 2. qdf-param-loop-1000: 1,000-iteration parameterized QueryDef + GetRows(100)
    // =========================================================================

    [Fact]
    public void QdfParamLoop_1000_iters_exact_results_low_alloc_PlanCache_ReadBatch_and_zero_temp_files()
    {
        string dbPath = CreateFreshDatabase("w225-qdf-param-1000.accdb", DbVersion120);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            // Schema matching perf/cases/qdf-param-loop-1000.case.json:
            // Items(ItemId PK, CategoryId indexed, Amount, Code) with 20 rows per category across 1,000 categories (20,000 rows).
            Ok(Method(db, "Execute", "CREATE TABLE H100 (N LONG CONSTRAINT PK_H100 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 100; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H100 VALUES ({n})", DbFailOnError));
            }
            Ok(Method(db, "Execute", "CREATE TABLE H20 (N LONG CONSTRAINT PK_H20 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 20; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H20 VALUES ({n})", DbFailOnError));
            }
            Ok(Method(db, "Execute", "CREATE TABLE H10 (N LONG CONSTRAINT PK_H10 PRIMARY KEY)", DbFailOnError));
            for (int n = 0; n < 10; n++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO H10 VALUES ({n})", DbFailOnError));
            }

            Ok(Method(db, "Execute",
                "CREATE TABLE Items (" +
                "ItemId LONG CONSTRAINT PK_Items PRIMARY KEY, " +
                "CategoryId LONG, " +
                "Amount CURRENCY, " +
                "Code TEXT(16))",
                DbFailOnError));
            Ok(Method(db, "Execute", "CREATE INDEX IX_Items_Cat ON Items (CategoryId)", DbFailOnError));

            // Populate 1,000 categories * 20 items = 20,000 rows.
            Ok(Method(db, "Execute",
                "INSERT INTO Items (ItemId, CategoryId, Amount, Code) " +
                "SELECT (a.N * 10 + b.N) * 20 + c.N + 1, a.N * 10 + b.N + 1, (c.N + 1) * 1.5, 'C' & CStr(c.N + 1) " +
                "FROM H100 AS a, H10 AS b, H20 AS c",
                DbFailOnError));

            const string qSql = "PARAMETERS pCat Long; SELECT ItemId, Amount, Code FROM Items WHERE CategoryId = [pCat] ORDER BY ItemId;";
            QueryDefObject qdf = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "Q_ByCategory", qSql)));

            DispatchObject paramsCol = Recover<DispatchObject>(Ok(Get(qdf, "Parameters")));
            DispatchObject pCat = Item(paramsCol, 0);

            int materializedSpillStores = 0;
            db.Session.OnExecutionOptionsCreatedForTest = opts =>
            {
                if (opts.TempStore is LazySqlTempStore lazy && lazy.IsMaterialized)
                {
                    materializedSpillStores++;
                }
            };

            PreparedPlanCache cache = db.Session.PlanCache;
            long hitsBefore = cache.Hits;
            long missesBefore = cache.Misses;

            // Warm 1 iteration before measuring steady-state 1,000 iterations.
            Ok(Put(pCat, "Value", 1));
            SelectRecordsetObject warmRs = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
            using (OwnedVariant warmGrid = TakeArray(Ok(Method(warmRs, "GetRows", 100))))
            {
                Assert.Equal([(0, 3), (0, 20)], SafeArrays.Shape(warmGrid.Pointer->Pointer));
            }
            Ok(Method(warmRs, "Close"));

            long totalRows = 0;
            long rowBindsBefore = CostCounters.Current.RowBinds;
            long decodesBefore = CostCounters.Current.FieldDecodes;
            long allocPut = 0, allocOpen = 0, allocGetRows = 0, allocClose = 0;
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();

            for (int cat = 1; cat <= 1000; cat++)
            {
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                Ok(Put(pCat, "Value", cat));
                long a1 = GC.GetAllocatedBytesForCurrentThread();
                SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(qdf, "OpenRecordset", DbOpenSnapshot)));
                long a2 = GC.GetAllocatedBytesForCurrentThread();
                using (OwnedVariant grid = TakeArray(Ok(Method(rs, "GetRows", 100))))
                {
                    long a3 = GC.GetAllocatedBytesForCurrentThread();
                    allocGetRows += a3 - a2;
                    nint psa = grid.Pointer->Pointer;
                    Assert.Equal([(0, 3), (0, 20)], SafeArrays.Shape(psa));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                    int expectedFirstId = ((cat - 1) * 20) + 1;
                    Assert.Equal(expectedFirstId, (int)basePtr[0].Int64);
                    Assert.Equal(expectedFirstId + 19, (int)basePtr[(19 * 3) + 0].Int64);
                    Assert.Equal("C1", Marshal.PtrToStringBSTR(basePtr[2].Pointer));
                    totalRows += 20;
                }
                long a4 = GC.GetAllocatedBytesForCurrentThread();
                Ok(Method(rs, "Close"));
                long a5 = GC.GetAllocatedBytesForCurrentThread();
                allocPut += a1 - a0;
                allocOpen += a2 - a1;
                allocClose += a5 - a4;
            }

            sw.Stop();
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            long rowBindsDelta = CostCounters.Current.RowBinds - rowBindsBefore;
            long decodesDelta = CostCounters.Current.FieldDecodes - decodesBefore;
            output.WriteLine(
                $"qdf-param-loop-1000: elapsed={sw.ElapsedMilliseconds} ms, totalAlloc={allocBytes / (1024.0 * 1024.0):F2} MB ({allocBytes / 1000.0 / 1024.0:F2} KB/iter), " +
                $"put={allocPut / 1000.0:F0} B, open={allocOpen / 1000.0 / 1024.0:F2} KB, getRows={allocGetRows / 1000.0:F0} B, close={allocClose / 1000.0:F0} B, " +
                $"rowBinds={rowBindsDelta / 1000.0:F1}/iter, fieldDecodes={decodesDelta / 1000.0:F1}/iter");

            Assert.Equal(20_000, totalRows);
            Assert.Equal(0, materializedSpillStores);
            Assert.Equal(missesBefore + 1, cache.Misses);
            Assert.Equal(hitsBefore + 1000, cache.Hits);
            // Deferred ORDER BY snapshot overlay + compact pooled DaoGetRowsBuffer + zero-closure ceiling check
            // keep GetRows/Put/Close allocations tiny (regression guard against 522 KB/iter per-field TableDef re-decode).
            Assert.True(allocGetRows < 16_384L * 1000L, $"Expected GetRows alloc < 16 KB/iter, got {allocGetRows / 1000.0:F0} B/iter");
            Assert.True(allocPut < 4_096L * 1000L, $"Expected Put alloc < 4 KB/iter, got {allocPut / 1000.0:F0} B/iter");
            Assert.True(allocClose < 2_048L * 1000L, $"Expected Close alloc < 2 KB/iter, got {allocClose / 1000.0:F0} B/iter");

            // Also verify ReadBatch path on a parameterized QueryDef with an expression column (canUseCursorBulkPath = true).
            QueryDefObject exprQdf = Recover<QueryDefObject>(Ok(Method(
                db,
                "CreateQueryDef",
                "Q_ByCategoryExpr",
                "PARAMETERS pCat Long; SELECT ItemId, ItemId + 100 AS Shifted, Code FROM Items WHERE CategoryId = [pCat] ORDER BY ItemId;")));
            DispatchObject exprP0 = Item(Recover<DispatchObject>(Ok(Get(exprQdf, "Parameters"))), 0);
            for (int cat = 1; cat <= 10; cat++)
            {
                Ok(Put(exprP0, "Value", cat));
                SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(exprQdf, "OpenRecordset", DbOpenSnapshot)));
                using (OwnedVariant grid = TakeArray(Ok(Method(rs, "GetRows", 100))))
                {
                    nint psa = grid.Pointer->Pointer;
                    Assert.Equal([(0, 3), (0, 20)], SafeArrays.Shape(psa));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                    int expectedFirstId = ((cat - 1) * 20) + 1;
                    Assert.Equal(expectedFirstId, (int)basePtr[0].Int64);
                    Assert.Equal(expectedFirstId + 100, (int)basePtr[1].Int64);
                    Assert.Equal("C1", Marshal.PtrToStringBSTR(basePtr[2].Pointer));
                }
                Ok(Method(rs, "Close"));
            }
        }
        finally
        {
            db.Session.OnExecutionOptionsCreatedForTest = null;
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // 3. 10-col Dynaset & Snapshot MoveLast -> MoveFirst -> GetRows(N):
    //    exact 10.0 isam.field.decodes/row (not 11!) & r-q124 edge preservation
    // =========================================================================

    [Fact]
    public void TenColumn_Dynaset_and_Snapshot_GetRows_decodes_exactly_10_fields_per_row_and_preserves_rq124_and_3167()
    {
        string dbPath = CreateFreshDatabase("w225-getrows-10col.accdb", DbVersion120);
        ExecuteAdoDdl(
            dbPath,
            "CREATE TABLE Wide10G (" +
            "Id LONG CONSTRAINT PK_Wide10G PRIMARY KEY, " +
            "I4 LONG, " +
            "Dbl DOUBLE, " +
            "Cur CURRENCY, " +
            "Dt DATETIME, " +
            "Txt1 TEXT(30), " +
            "Txt2 TEXT(30), " +
            "OptLong LONG, " +
            "OptTxt TEXT(30), " +
            "Flag BIT)");

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            const int rowCount = 400;
            RecordsetObject tbl = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "Wide10G", DbOpenTable)));
            DispatchObject tblFlds = Recover<DispatchObject>(Ok(Get(tbl, "Fields")));
            for (int i = 1; i <= rowCount; i++)
            {
                Ok(Method(tbl, "AddNew"));
                Ok(Put(Item(tblFlds, 0), "Value", i));
                Ok(Put(Item(tblFlds, 1), "Value", i * 3));
                Ok(Put(Item(tblFlds, 2), "Value", i * 0.5d));
                Ok(Put(Item(tblFlds, 3), "Value", i * 1.25d));
                Ok(Put(Item(tblFlds, 4), "Value", $"2026-02-{(i % 28) + 1:00}"));
                Ok(Put(Item(tblFlds, 5), "Value", $"A{i}"));
                Ok(Put(Item(tblFlds, 6), "Value", $"B{i}"));
                if (i % 2 == 0)
                {
                    Ok(Put(Item(tblFlds, 7), "Value", i * 9));
                    Ok(Put(Item(tblFlds, 8), "Value", $"O{i}"));
                }
                Ok(Put(Item(tblFlds, 9), "Value", (i & 1) != 0));
                Ok(Method(tbl, "Update"));
            }
            Ok(Method(tbl, "Close"));
            Ok(Method(db, "Close"));
            db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);

            const string sql = "SELECT Id, I4, Dbl, Cur, Dt, Txt1, Txt2, OptLong, OptTxt, Flag FROM Wide10G";

            // Test BOTH Dynaset (2) and Snapshot (4) MoveLast -> RecordCount -> MoveFirst -> GetRows(N).
            foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
            {
                SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, rsType)));
                try
                {
                    Ok(Method(rs, "MoveLast"));
                    Assert.Equal(rowCount, Int32Value(Ok(Get(rs, "RecordCount"))));
                    Ok(Method(rs, "MoveFirst"));

                    long decodesBefore = CostCounters.Current.FieldDecodes;
                    using (OwnedVariant grid = TakeArray(Ok(Method(rs, "GetRows", rowCount))))
                    {
                        long decodesDelta = CostCounters.Current.FieldDecodes - decodesBefore;
                        output.WriteLine($"GetRows(type={rsType}, {rowCount}x10): fieldDecodes={decodesDelta} ({decodesDelta / (double)rowCount:F2}/row)");
                        // MUST be exactly 10.0 decodes per row (eliminates the redundant 11th decode from standIndex)!
                        Assert.Equal(rowCount * 10L, decodesDelta);

                        nint psa = grid.Pointer->Pointer;
                        Assert.Equal([(0, 10), (0, rowCount)], SafeArrays.Shape(psa));
                        NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                        for (int r = 0; r < rowCount; r++)
                        {
                            NativeVariant* row = basePtr + (r * 10);
                            int id = (int)row[0].Int64;
                            Assert.Equal(id * 3, (int)row[1].Int64);
                            Assert.Equal(id * 0.5d, row[2].Double);
                            Assert.Equal($"A{id}", Marshal.PtrToStringBSTR(row[5].Pointer));
                            Assert.Equal($"B{id}", Marshal.PtrToStringBSTR(row[6].Pointer));
                            if (id % 2 == 0)
                            {
                                Assert.Equal(id * 9, (int)row[7].Int64);
                                Assert.Equal($"O{id}", Marshal.PtrToStringBSTR(row[8].Pointer));
                            }
                            else
                            {
                                Assert.Equal((ushort)VarType.Null, row[7].Vt);
                                Assert.Equal((ushort)VarType.Null, row[8].Vt);
                            }
                            Assert.Equal((id & 1) != 0 ? -1 : 0, (short)row[9].Int64);
                        }
                    }
                    Assert.True(BoolValue(Ok(Get(rs, "EOF"))));

                    // r-q124: 3035 ceiling still precedes EOF 3021!
                    int nMax10 = (int)(uint.MaxValue / (10L * 24L));
                    AssertDaoFailure(Method(rs, "GetRows", nMax10 + 1), 3035, "DAO.Recordset", DaoErrors.SystemResourceExceeded, publishesErrorInfo: false);
                    AssertDaoFailure(Method(rs, "GetRows", 1), 3021, "DAO.Recordset", DaoErrors.NoCurrentRecord, publishesErrorInfo: false);
                }
                finally
                {
                    Ok(Method(rs, "Close"));
                }
            }

            // Verify externally deleted later row is skipped cleanly on Dynaset GetRows (3167 fallback from standOk=false).
            SelectRecordsetObject dynDel = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Id, I4, Txt1 FROM Wide10G ORDER BY Id", DbOpenDynaset)));
            try
            {
                Ok(Method(dynDel, "MoveLast"));
                Ok(Method(dynDel, "MoveFirst"));
                Ok(Method(db, "Execute", "DELETE FROM Wide10G WHERE Id = 2", DbFailOnError));
                using (OwnedVariant grid = TakeArray(Ok(Method(dynDel, "GetRows", 5))))
                {
                    nint psa = grid.Pointer->Pointer;
                    Assert.Equal([(0, 3), (0, 5)], SafeArrays.Shape(psa));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                    Assert.Equal(1, (int)basePtr[(0 * 3) + 0].Int64);
                    Assert.Equal(3, (int)basePtr[(1 * 3) + 0].Int64);
                    Assert.Equal(4, (int)basePtr[(2 * 3) + 0].Int64);
                    Assert.Equal(5, (int)basePtr[(3 * 3) + 0].Int64);
                    Assert.Equal(6, (int)basePtr[(4 * 3) + 0].Int64);
                }
            }
            finally
            {
                Ok(Method(dynDel, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Deferred_OrderBy_Snapshot_preserves_isolation_across_Update_Delete_UncommittedTxn_FindFirst_GetRows_and_Requery()
    {
        string dbPath = CreateFreshDatabase("w225-deferred-orderby-snap.accdb", DbVersion120);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(dbPath, exclusive: false, readOnly: false, engine: eng);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE OrdT (Id LONG CONSTRAINT PK_OrdT PRIMARY KEY, V LONG, Tag TEXT(16))", DbFailOnError));
            for (int i = 1; i <= 10; i++)
            {
                Ok(Method(db, "Execute", $"INSERT INTO OrdT VALUES ({i}, {i * 10}, 'Init-{i}')", DbFailOnError));
            }

            int baselineViews = db.Session.Cache.CaptureRetentionAccounting().RegisteredViews;
            SelectRecordsetObject snap = Recover<SelectRecordsetObject>(
                Ok(Method(db, "OpenRecordset", "SELECT Id, V, Tag FROM OrdT ORDER BY Id", DbOpenSnapshot)));
            try
            {
                Assert.Equal(baselineViews + 1, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(snap, "Fields")));
                DispatchObject fId = Item(flds, 0);
                DispatchObject fV = Item(flds, 1);
                DispatchObject fTag = Item(flds, 2);

                // Uncontested direct read on row 0.
                Assert.Equal(1, Int32Value(Ok(Get(fId, "Value"))));
                Assert.Equal(10, Int32Value(Ok(Get(fV, "Value"))));
                Assert.Equal("Init-1", TextValue(Ok(Get(fTag, "Value"))));

                // 1. Uncommitted same-workspace BeginTrans UPDATE MUST NOT leak into the open snapshot!
                Ok(Method(db.Workspace, "BeginTrans"));
                Ok(Method(db, "Execute", "UPDATE OrdT SET V = 999, Tag = 'TXN1' WHERE Id = 1", DbFailOnError));
                Assert.Equal(10, Int32Value(Ok(Get(fV, "Value"))));
                Assert.Equal("Init-1", TextValue(Ok(Get(fTag, "Value"))));
                Ok(Method(db.Workspace, "Rollback"));

                // 2. Committed UPDATE and committed DELETE advance PublishedSerial -> deferred overlay activates lazily!
                Ok(Method(db, "Execute", "UPDATE OrdT SET V = 888, Tag = 'POST' WHERE Id = 1", DbFailOnError));
                Ok(Method(db, "Execute", "DELETE FROM OrdT WHERE Id = 2", DbFailOnError));

                // Row 0 Field.Value & Collect still see pre-commit 10 / "Init-1".
                Assert.Equal(10, Int32Value(Ok(Get(fV, "Value"))));
                Assert.Equal("Init-1", TextValue(Ok(Get(fTag, "Value"))));
                Assert.Equal(10, Int32Value(Ok(Get(snap, "Collect", "V"))));

                // FindFirst finds BOTH updated row 1 by pre-commit value AND deleted row 2!
                Ok(Method(snap, "FindFirst", "V = 20"));
                Assert.False(BoolValue(Ok(Get(snap, "NoMatch"))));
                Assert.Equal(2, Int32Value(Ok(Get(fId, "Value"))));
                Assert.Equal(20, Int32Value(Ok(Get(fV, "Value"))));
                Assert.Equal("Init-2", TextValue(Ok(Get(fTag, "Value"))));

                Ok(Method(snap, "FindFirst", "V = 888"));
                Assert.True(BoolValue(Ok(Get(snap, "NoMatch"))));

                // GetRows from MoveFirst still returns all 10 pre-commit rows including Id=1 (V=10) and Id=2 (V=20)!
                Ok(Method(snap, "MoveFirst"));
                using (OwnedVariant grid = TakeArray(Ok(Method(snap, "GetRows", 10))))
                {
                    nint psa = grid.Pointer->Pointer;
                    Assert.Equal([(0, 3), (0, 10)], SafeArrays.Shape(psa));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                    Assert.Equal(1, (int)basePtr[(0 * 3) + 0].Int64);
                    Assert.Equal(10, (int)basePtr[(0 * 3) + 1].Int64);
                    Assert.Equal("Init-1", Marshal.PtrToStringBSTR(basePtr[(0 * 3) + 2].Pointer));
                    Assert.Equal(2, (int)basePtr[(1 * 3) + 0].Int64);
                    Assert.Equal(20, (int)basePtr[(1 * 3) + 1].Int64);
                    Assert.Equal("Init-2", Marshal.PtrToStringBSTR(basePtr[(1 * 3) + 2].Pointer));
                }

                // 3. Requery disposes old isolated reader/overlay/view and sees post-commit state (9 rows, Id=1 has V=888)!
                Ok(Method(snap, "Requery"));
                Assert.Equal(baselineViews + 1, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
                Assert.Equal(1, Int32Value(Ok(Get(fId, "Value"))));
                Assert.Equal(888, Int32Value(Ok(Get(fV, "Value"))));
                Assert.Equal("POST", TextValue(Ok(Get(fTag, "Value"))));
                Ok(Method(snap, "MoveLast"));
                Assert.Equal(9, Int32Value(Ok(Get(snap, "RecordCount"))));
            }
            finally
            {
                Ok(Method(snap, "Close"));
            }
            Assert.Equal(baselineViews, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);

            // Gate 4 Blocker #1 regression: 1-column non-scalar (TEXT, fastStandCol == -1) deferred ORDER BY snapshot
            // MUST NOT bypass _deferredSnapshotReader via Cursor.ReadBatch after concurrent UPDATE/DELETE!
            SelectRecordsetObject singleTextSnap = Recover<SelectRecordsetObject>(
                Ok(Method(db, "OpenRecordset", "SELECT Tag FROM OrdT ORDER BY Tag", DbOpenSnapshot)));
            try
            {
                Assert.Equal(baselineViews + 1, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
                Ok(Method(db, "Execute", "UPDATE OrdT SET Tag = 'MOD' WHERE Id = 3", DbFailOnError));
                Ok(Method(db, "Execute", "DELETE FROM OrdT WHERE Id = 4", DbFailOnError));

                using (OwnedVariant grid = TakeArray(Ok(Method(singleTextSnap, "GetRows", 20))))
                {
                    nint psa = grid.Pointer->Pointer;
                    // Pre-commit snapshot had 9 surviving rows (Id 1, 3..10): Tag values must include Init-3 and Init-4, NEVER 'MOD'!
                    Assert.Equal([(0, 1), (0, 9)], SafeArrays.Shape(psa));
                    NativeVariant* basePtr = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, 0);
                    List<string> tags = [];
                    for (int r = 0; r < 9; r++)
                    {
                        tags.Add(Marshal.PtrToStringBSTR(basePtr[r].Pointer));
                    }
                    Assert.Contains("Init-3", tags);
                    Assert.Contains("Init-4", tags);
                    Assert.DoesNotContain("MOD", tags);
                }
            }
            finally
            {
                Ok(Method(singleTextSnap, "Close"));
            }
            Assert.Equal(baselineViews, db.Session.Cache.CaptureRetentionAccounting().RegisteredViews);
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    private void ExecuteAdoDdl(string dbPath, string ddl)
    {
        var cn = OpenAceConnection(dbPath);
        try
        {
            Ok(Method(cn, "Execute", ddl));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    private string CreateFreshDatabase(string fileName, int dbVersion)
    {
        string dir = CreateTempDir("w225-dao-");
        string path = Path.Combine(dir, fileName);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject created = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, DbLangGeneral, dbVersion)));
        Ok(Method(created, "Close"));
        return path;
    }

    private static void AssertDaoFailure(CallResult result, int expectedNumber, string expectedSource, string expectedDescription, bool publishesErrorInfo)
    {
        Assert.NotNull(result.Failure);
        Failure f = result.Failure!;
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(publishesErrorInfo, f.PublishesErrorInfo);
    }

    private static OwnedVariant TakeArray(CallResult result)
    {
        Assert.Null(result.Failure);
        Assert.NotNull(result.Value);
        return result.Value!;
    }
}
