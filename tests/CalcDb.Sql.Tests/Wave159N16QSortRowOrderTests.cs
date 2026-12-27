using System.Text.Json;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.Spill;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 159 Track 2 (R-SORT-3 / R-SQL-1 / PAR-ORDER / SQL-EQ):
/// Verifies ACE 16's exact N &gt;= 16 in-memory Hoare quicksort + final insertion-sort tie permutation
/// (<c>SelectCursor.ApplyAceQuicksort</c>) across sealed distinct-key <c>ORDER BY</c>, <c>TOP</c>, <c>SELECT DISTINCT</c>,
/// and distinct <c>UNION</c> records, together with all honest negative boundaries.
/// </summary>
public sealed class Wave159N16QSortRowOrderTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Sort3bMemoSha = "75c5396af6bc118572f97337ae8f3033df537b73c2da936c866ecb52164afd6c";
    private const string Sort3bLocaleGermanSha = "6724a04ce9fdd8012863119d239a22aeca39032908d1091dc7811d27cfb07296";

    public static TheoryData<string, bool, bool> SealedReplayRecords() => new()
    {
        // (recordPath, expectZeroRowOrderOpen, expectZeroRepSpellingOpen)
        { "r-sort-3/order-sql-accdb/r-sort-3.order-sql-accdb.9493656957.a1.json", true, true },
        { "r-sort-3/order-sql-mdb/r-sort-3.order-sql-mdb.2b9bebb59a.a1.json", true, true },
        { "r-sort-3/keys-order-sql-accdb/r-sort-3.keys-order-sql-accdb.17cc8c6be3.a1.json", true, true },
        { "r-sort-3/keys-order-sql-mdb/r-sort-3.keys-order-sql-mdb.6eeeebf669.a1.json", true, true },
        // lg-sql-order / lu-sql-order: all ORDER BY ties, GROUP BY K, and SELECT DISTINCT K match (0 RowOrder open, 0 RepresentativeSpelling open).
        { "r-sort-3b/lg-sql-order/r-sort-3b.lg-sql-order.4a905bc2c8.a1.json", true, true },
        { "r-sort-3b/lu-sql-order/r-sort-3b.lu-sql-order.2d90b2b7cb.a1.json", true, true },
        // memo-order-sql: single-key Memo ORDER BY (MK / MK DESC) preserves storage order (+1) for ties (r-sort-3b/memo-order-sql, r-q93).
        { "r-sort-3b/memo-order-sql/r-sort-3b.memo-order-sql.b21d54e6b3.a1.json", true, true },
        { "r-sort-3b/mix-order-c/r-sort-3b.mix-order-c.4f01f1e3a2.a1.json", true, true },
        { "r-sort-3b/mix-order-d/r-sort-3b.mix-order-d.17cd9422c2.a1.json", true, true },
        { "r-sort-3b/mix-order-n/r-sort-3b.mix-order-n.4210196bc3.a1.json", true, true },
        { "r-sort-3b/mix-order-r/r-sort-3b.mix-order-r.56830aaf5d.a1.json", true, true },
        { "r-sort-3b/mix-order-y/r-sort-3b.mix-order-y.6c7b3454bf.a1.json", true, true },
        { "r-par-1/order-ties-order-by-k/r-par-1.order-ties-order-by-k.29d06704d8.a1.json", true, true },
        { "r-par-1/order-ties-partial-keys/r-par-1.order-ties-partial-keys.255d256b13.a1.json", true, true },
        { "r-par-1/order-top-n-ties-asc/r-par-1.order-top-n-ties-asc.f00129dc89.a1.json", true, true },
        { "r-par-1/order-top-n-ties-asc-mdb/r-par-1.order-top-n-ties-asc-mdb.890f172449.a1.json", true, true },
        { "r-par-1/order-top-n-ties-desc/r-par-1.order-top-n-ties-desc.8116a2142c.a1.json", true, true },
        { "r-par-1/order-top-percent-ties/r-par-1.order-top-percent-ties.2c388425b2.a1.json", true, true },
        { "r-par-1/order-recordset-types/r-par-1.order-recordset-types.e232632274.a1.json", true, true },
        // order-union-ties-and-top: derived UNION ALL ORDER BY matches; direct UNION ORDER BY stays refused.
        { "r-par-1/order-union-ties-and-top/r-par-1.order-union-ties-and-top.7a4bd1a0cc.a1.json", false, true },
        { "r-q3-sql/ties-t50/r-q3-sql.ties-t50.df319fc299.a1.json", true, true },
        { "r-q3-sql/ties-t200/r-q3-sql.ties-t200.fe45b608ef.a1.json", true, true },
        { "r-q3-sql/ties-t1000/r-q3-sql.ties-t1000.8a70ef2b64.a1.json", true, true },
        // eq-distinct-text / eq-distinct-text-mdb: SELECT DISTINCT t FROM S now matches (0 RepresentativeSpelling open); joined et6 stays RowOrder open.
        { "r-sql-1/eq-distinct-text/r-sql-1.eq-distinct-text.63e61077f3.a1.json", false, true },
        { "r-sql-1/eq-distinct-text-mdb/r-sql-1.eq-distinct-text-mdb.4c4c8a3008.a1.json", false, true },
        { "r-sql-1/union-types/r-sql-1.union-types.319d8d2279.a1.json", true, true },
        { "r-sql-1/union-types-mdb/r-sql-1.union-types-mdb.63df53cfcd.a1.json", true, true },
        { "r-def-expr-sql/str-group-distinct-order-union/r-def-expr-sql.str-group-distinct-order-union.1b97fd21ef.a1.json", true, true },
    };

    [Theory]
    [MemberData(nameof(SealedReplayRecords))]
    public void Sealed_n16_order_by_and_distinct_records_replay_with_zero_mismatches(
        string record,
        bool expectZeroRowOrderOpen,
        bool expectZeroRepSpellingOpen)
    {
        var replay = new SelectReplayTests.Replay(record);
        replay.Run();
        Assert.Empty(replay.Mismatches);
        Assert.True(replay.Matched > 0, $"{record}: expected matched observations");
        if (expectZeroRowOrderOpen)
        {
            Assert.DoesNotContain(replay.Open, o => o.Contains("NotModelled.RowOrder", StringComparison.Ordinal));
        }
        if (expectZeroRepSpellingOpen)
        {
            Assert.DoesNotContain(replay.Open, o => o.Contains("NotModelled.RepresentativeSpelling", StringComparison.Ordinal));
        }
    }

    public static TheoryData<string, string> CompactLocaleOrderRecords() => new()
    {
        // All 7 r-sort-3/compact-* records (General, German, Czech, Japanese, Swedish, ACCDB<->MDB):
        // verify SELECT ID FROM T ORDER BY K against each frozen compacted output fixture.
        { "r-sort-3/compact-accdb-to-accdb-general/r-sort-3.compact-accdb-to-accdb-general.90782adec3.a1.json", "b91e314fb2039716af964ee74b760f181ab9bf9628a82fc676fcd688efbda84f" },
        { "r-sort-3/compact-accdb-to-accdb-german/r-sort-3.compact-accdb-to-accdb-german.514b13a439.a1.json", "067c40ba1c54687d42d202f5b3da231cd8d704f8878d79acee92e58b0e47766d" },
        { "r-sort-3/compact-accdb-to-accdb-czech/r-sort-3.compact-accdb-to-accdb-czech.4e366101af.a1.json", "12e34cd24301812f8078ad3e9cc8383d8cfd604ddbe7f204d292d09d1134a214" },
        { "r-sort-3/compact-accdb-to-accdb-japanese/r-sort-3.compact-accdb-to-accdb-japanese.2ca7a60eb5.a1.json", "dabd64cc71c83c015fd66e9fb7085a8bb3115ae25e300837850a74791523543b" },
        { "r-sort-3/compact-accdb-to-accdb-swedish/r-sort-3.compact-accdb-to-accdb-swedish.e5e4d22f53.a1.json", "27de8234e14d56eef2259febed0715b01fa647f36e9e25f0bd20471f55dde1f4" },
        { "r-sort-3/compact-accdb-to-mdb-general/r-sort-3.compact-accdb-to-mdb-general.883967b012.a1.json", "27cbf6fe272d4dc5e44c2645edefec2b66207e6e9d6f3a77ec6402561e378e66" },
        { "r-sort-3/compact-mdb-to-accdb-general/r-sort-3.compact-mdb-to-accdb-general.a4a31eef99.a1.json", "1b2b8adc2592944b416ae5246cd706952778118b5d8a8fcb9696da740484a29a" },
    };

    [Theory]
    [MemberData(nameof(CompactLocaleOrderRecords))]
    public void Compact_locale_select_order_by_k_matches_sealed_record_verbatim(string record, string outputFixtureSha)
    {
        string recordPath = Path.Combine(SqlFixture.Root(), "evidence", record);
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);
        IReadOnlyList<InvokeEvent> invokes = [.. rec.Capture!.Events.OfType<InvokeEvent>()];
        int openIdx = -1;
        for (int i = 0; i < invokes.Count; i++)
        {
            if (invokes[i].Member == "OpenRecordset" && invokes[i].Args.Count > 0 && invokes[i].Args[0].Text == "SELECT ID FROM T ORDER BY K")
            {
                openIdx = i;
                break;
            }
        }
        Assert.True(openIdx >= 0, $"{record}: SELECT ID FROM T ORDER BY K not found");
        List<int> expected = ExtractFirstColumnInts(invokes, openIdx + 1, invokes[openIdx].Bind!);
        Assert.NotEmpty(expected);

        var db = new SqlFixture(outputFixtureSha);
        List<int> actual = ReadInts(db, "SELECT ID FROM T ORDER BY K", ResultKind.Snapshot);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void R_q78_distinct_and_union_16_row_representative_spellings_match_sealed_record_verbatim()
    {
        // evidence/r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold (b4887e5bdd.a1):
        // Replay every <= 15 and = 16 SELECT DISTINCT and UNION query against the kept p1 image and compare
        // row-for-row against the sealed ACE 16 GetRows output in the record.
        string relativePath = Path.Combine(
            "evidence",
            "r-q78-dao-inproc-ready-gate",
            "distinct-ae-spelling-threshold",
            "r-q78-dao-inproc-ready-gate.distinct-ae-spelling-threshold.b4887e5bdd.a1.json");
        string recordPath = Path.Combine(SqlFixture.Root(), relativePath);
        byte[] dmlBytes = LoadKeptHandleBytes(recordPath, "p1");
        using var db = new WritableSqlFixture(dmlBytes, readOnly: true);

        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);
        IReadOnlyList<InvokeEvent> invokes = [.. rec.Capture!.Events.OfType<InvokeEvent>()];
        int verifiedQueries = 0;
        for (int i = 0; i < invokes.Count; i++)
        {
            InvokeEvent call = invokes[i];
            if (call.Member != "OpenRecordset" || call.ExcepInfo is not null || call.Args.Count == 0 || call.Args[0].Text is not { } sql)
            {
                continue;
            }
            if (!sql.Contains("DISTINCT", StringComparison.OrdinalIgnoreCase) && !sql.Contains("UNION", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string rsHandle = call.Bind!;
            List<string?> expected = ExtractGetRowsFirstColumnStrings(invokes, i + 1, rsHandle);
            Assert.NotEmpty(expected);

            List<string?> actual = ReadSingleStringColumn(db, sql);
            Assert.Equal(expected, actual);
            verifiedQueries++;
        }
        Assert.Equal(25, verifiedQueries);
    }

    [Fact]
    public void R_q68_all_39_pivot_discriminator_queries_match_sealed_record_verbatim()
    {
        // evidence/r-q68-ready-gate/roworder-n16-qsort-pivot-discriminator-accdb (d120e1943d.a1):
        // Open the sealed ACE-created output:q68-qsort.accdb directly and verify all 39 SELECT ORDER BY queries match ACE 16 row-for-row.
        string recordPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-q68-ready-gate",
            "roworder-n16-qsort-pivot-discriminator-accdb",
            "r-q68-ready-gate.roworder-n16-qsort-pivot-discriminator-accdb.d120e1943d.a1.json");
        VerifyRecordSelectsAgainstKeptHandle(recordPath, handleName: "pg0", dbTarget: "db", expectedSelectCount: 39);
    }

    [Fact]
    public void R_q66_distinct_key_qsort_discriminator_queries_match_sealed_record_verbatim()
    {
        // evidence/r-q66-ready-gate/roworder-distinct-qsort-discriminator-accdb (14192f9d6a.a1):
        // Open the sealed ACE-created output:q66-roworder.accdb directly and verify all distinct-key SELECT ORDER BY queries
        // (TBucket15/16/16Skew1/16Skew2/20/36, T50Dist, T50Two, LA255, TDist16, Snapshot + ForwardOnly) match ACE 16 row-for-row.
        string recordPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-q66-ready-gate",
            "roworder-distinct-qsort-discriminator-accdb",
            "r-q66-ready-gate.roworder-distinct-qsort-discriminator-accdb.14192f9d6a.a1.json");
        VerifyRecordSelectsAgainstKeptHandle(recordPath, handleName: "pg0", dbTarget: "db", expectedSelectCount: 28);
    }

    [Fact]
    public void Unrecorded_roworder_and_representative_spelling_negative_boundaries_stay_honestly_refused()
    {
        // 1. Single-key Memo ORDER BY (MK / MK DESC) matches ACE 16 storage-order ties (r-sort-3b/memo-order-sql b21d54e6b3.a1);
        //    multi-key Memo ORDER BY with remaining distinct-key ties stays refused as NotModelled.RowOrder.
        var memoDb = new SqlFixture(Sort3bMemoSha);
        Assert.Equal([1, 2, 3, 4, 6, 7, 8, 9, 13, 14, 15, 10, 11, 12, 5, 17, 16], ReadInts(memoDb, "SELECT ID FROM MM ORDER BY MK", ResultKind.Snapshot));
        Assert.Equal([16, 17, 5, 12, 10, 11, 6, 7, 8, 9, 13, 14, 15, 3, 4, 2, 1], ReadInts(memoDb, "SELECT ID FROM MM ORDER BY MK DESC", ResultKind.Snapshot));
        AssertRowOrderRefused(memoDb, "SELECT ID FROM MM ORDER BY MK, TK", ResultKind.Snapshot);
        Assert.Equal(17, ReadInts(memoDb, "SELECT ID FROM MM ORDER BY TK", ResultKind.Snapshot).Count);
        Assert.Equal(17, ReadInts(memoDb, "SELECT ID FROM MM ORDER BY TK DESC", ResultKind.Snapshot).Count);

        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TGrp (ID LONG CONSTRAINT PK_TG PRIMARY KEY, G LONG)", db).Succeeded);
        for (int g = 1; g <= 18; g++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TGrp VALUES ({g}, {g})", db).Succeeded);
        }
        Assert.True(ActionExecutor.Execute("INSERT INTO TGrp VALUES (100, 1)", db).Succeeded);

        // 2. Grouped >= 16 distinct-key ties stay refused as NotModelled.RowOrder.
        AssertRowOrderRefused(db, "SELECT G, Count(*) AS C FROM TGrp GROUP BY G ORDER BY Count(*)", ResultKind.Snapshot);

        // 3. Joined ORDER BY ties and direct UNION ORDER BY ties stay refused as NotModelled.RowOrder.
        Assert.True(ActionExecutor.Execute("CREATE TABLE J1 (ID LONG CONSTRAINT PK_J1 PRIMARY KEY, K LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE J2 (ID LONG CONSTRAINT PK_J2 PRIMARY KEY, K LONG)", db).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO J1 VALUES ({i}, {i % 2})", db).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO J2 VALUES ({i}, {i % 2})", db).Succeeded);
        }
        AssertRowOrderRefused(db, "SELECT J1.ID, J2.ID FROM J1 INNER JOIN J2 ON J1.K = J2.K ORDER BY J1.K", ResultKind.Snapshot);
        AssertRowOrderRefused(db, "SELECT ID, K FROM J1 UNION ALL SELECT ID, K FROM J2 ORDER BY K", ResultKind.Snapshot);

        // 4. Spilled external merge sort with >= 16 distinct-key ties stays refused as NotModelled.RowOrder.
        using (BoundSelect plan = Prepare(db, "SELECT ID FROM J1 ORDER BY K"))
        {
            using var tempStore = new MemorySqlTempStore();
            var budget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 2048);
            var options = new SqlExecutionOptions
            {
                Budget = budget,
                TempStore = tempStore,
                MaxDirectoryEntries = 4,
                MaxMergeFanIn = 2,
            };
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, options, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.NotNull(cur);
            bool sawRowOrder = false;
            while (!cur!.Eof)
            {
                if (!cur.Read(0, out _, out SqlFailure? readFail))
                {
                    Assert.Equal("NotModelled.RowOrder", readFail?.NotModelled);
                    sawRowOrder = true;
                    break;
                }
                cur.MoveNext();
            }
            Assert.True(sawRowOrder, "Expected NotModelled.RowOrder on spilled external merge sort with distinct-key ties");
        }

        // 5. Joined >= 16-row SELECT DISTINCT differing spelling stays refused as NotModelled.RepresentativeSpelling.
        Assert.True(ActionExecutor.Execute("CREATE TABLE D1 (ID LONG CONSTRAINT PK_D1 PRIMARY KEY, K LONG, S TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE D2 (ID LONG CONSTRAINT PK_D2 PRIMARY KEY, K LONG)", db).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            string s = i == 1 ? "abc" : i == 2 ? "ABC" : $"v{i:00}";
            Assert.True(ActionExecutor.Execute($"INSERT INTO D1 VALUES ({i}, {i}, '{s}')", db).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO D2 VALUES ({i}, {i})", db).Succeeded);
        }
        AssertOpenNotModelled(db, "SELECT DISTINCT D1.S FROM D1 INNER JOIN D2 ON D1.K = D2.K", "NotModelled.RepresentativeSpelling");

        // 6. Unrecorded non-ASCII casing ('ä'/'Ä' and direct 'é'/'E\u0301') stays refused as NotModelled.RepresentativeSpelling even at >= 16 rows;
        // 'é'/'É' is recorded by evidence/r-sort-3b/lg-sql-order and evidence/r-sort-3b/lu-sql-order (calls 26, 30, 62, 66).
        Assert.True(ActionExecutor.Execute("CREATE TABLE Uml (ID LONG CONSTRAINT PK_Uml PRIMARY KEY, S TEXT(10))", db).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            string s = i == 1 ? "\u00E4" : i == 2 ? "\u00C4" : $"u{i:00}";
            Assert.True(ActionExecutor.Execute($"INSERT INTO Uml VALUES ({i}, '{s}')", db).Succeeded);
        }
        AssertOpenNotModelled(db, "SELECT DISTINCT S FROM Uml", "NotModelled.RepresentativeSpelling");

        Assert.True(ActionExecutor.Execute("CREATE TABLE ECase (ID LONG CONSTRAINT PK_ECase PRIMARY KEY, S TEXT(10))", db).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            string s = i == 1 ? "\u00E9" : i == 2 ? "\u00C9" : $"e{i:00}";
            Assert.True(ActionExecutor.Execute($"INSERT INTO ECase VALUES ({i}, '{s}')", db).Succeeded);
        }
        using (BoundSelect eCasePlan = Prepare(db, "SELECT DISTINCT S FROM ECase"))
        {
            using SelectCursor? eCaseCur = SelectCursor.Open(eCasePlan, db, ResultKind.Snapshot, parameters: null, out SqlFailure? eCaseFail);
            Assert.Null(eCaseFail);
            Assert.NotNull(eCaseCur);
        }

        Assert.True(ActionExecutor.Execute("CREATE TABLE ECombCase (ID LONG CONSTRAINT PK_ECC PRIMARY KEY, S TEXT(10))", db).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            string s = i == 1 ? "\u00E9" : i == 2 ? "E\u0301" : $"c{i:00}";
            Assert.True(ActionExecutor.Execute($"INSERT INTO ECombCase VALUES ({i}, '{s}')", db).Succeeded);
        }
        AssertOpenNotModelled(db, "SELECT DISTINCT S FROM ECombCase", "NotModelled.RepresentativeSpelling");

        // 7. Unordered derived table ORDER BY and derived rs.Sort >= 16 Snapshot stay refused as NotModelled.RowOrder (Gate 4 Findings 1 & 2);
        //    non-TOP unindexed >= 16 distinct-key Dynaset is now admitted by evidence/r-q115-tbo-recordcount-roworder and matches Snapshot verbatim.
        AssertRowOrderRefused(db, "SELECT ID FROM (SELECT J1.ID, J1.K FROM J1 INNER JOIN J2 ON J1.K = J2.K) AS sub ORDER BY K", ResultKind.Snapshot);
        Assert.Equal(ReadInts(db, "SELECT ID FROM J1 ORDER BY K", ResultKind.Snapshot), ReadInts(db, "SELECT ID FROM J1 ORDER BY K", ResultKind.Dynaset));
        using (BoundSelect derivedPlan = Prepare(db, "SELECT ID FROM J1 ORDER BY K"))
        {
            using SelectCursor? derivedCur = SelectCursor.Open(derivedPlan, db, ResultKind.Snapshot, parameters: null, out SqlFailure? derivedOpenFail, derived: true);
            Assert.Null(derivedOpenFail);
            Assert.NotNull(derivedCur);
            bool sawDerivedRowOrder = false;
            while (!derivedCur!.Eof)
            {
                if (!derivedCur.Read(0, out _, out SqlFailure? readFail))
                {
                    Assert.Equal("NotModelled.RowOrder", readFail?.NotModelled);
                    sawDerivedRowOrder = true;
                    break;
                }
                derivedCur.MoveNext();
            }
            Assert.True(sawDerivedRowOrder, "Expected NotModelled.RowOrder on derived Snapshot >= 16 distinct-key sort");
        }

        // 8. Non-General collation (German 1031/0 from r-sort-3b/locale-german) >= 16-row SELECT DISTINCT differing spelling stays refused.
        using var germanDb = new WritableSqlFixture(Sort3bLocaleGermanSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE G16 (ID LONG CONSTRAINT PK_G16 PRIMARY KEY, S TEXT(10))", germanDb).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            string s = i == 1 ? "abc" : i == 2 ? "ABC" : $"g{i:00}";
            Assert.True(ActionExecutor.Execute($"INSERT INTO G16 VALUES ({i}, '{s}')", germanDb).Succeeded);
        }
        AssertOpenNotModelled(germanDb, "SELECT DISTINCT S FROM G16", "NotModelled.RepresentativeSpelling");
    }

    private static void VerifyRecordSelectsAgainstKeptHandle(string recordPath, string handleName, string dbTarget, int expectedSelectCount)
    {
        byte[] dbBytes = LoadKeptHandleBytes(recordPath, handleName);
        using var db = new WritableSqlFixture(dbBytes, readOnly: true);
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);
        IReadOnlyList<InvokeEvent> invokes = [.. rec.Capture!.Events.OfType<InvokeEvent>()];
        int verifiedSelects = 0;

        for (int i = 0; i < invokes.Count; i++)
        {
            InvokeEvent call = invokes[i];
            if (call.ExcepInfo is not null || call.Target != dbTarget || call.Member != "OpenRecordset" || call.Args.Count == 0 || call.Args[0].Text is not { } sql)
            {
                continue;
            }
            int rsType = call.Args.Count > 1 && call.Args[1].Integer is { } typeStr ? int.Parse(typeStr) : 4;
            ResultKind kind = rsType switch
            {
                2 => ResultKind.Dynaset,
                4 => ResultKind.Snapshot,
                8 => ResultKind.ForwardOnly,
                _ => throw new InvalidOperationException($"Unexpected recordset type {rsType}"),
            };
            string rsHandle = call.Bind!;
            List<int> expected = ExtractFirstColumnInts(invokes, i + 1, rsHandle);
            Assert.NotEmpty(expected);

            List<int> actual = ReadInts(db, sql, kind);
            Assert.Equal(expected, actual);
            verifiedSelects++;
        }
        Assert.Equal(expectedSelectCount, verifiedSelects);
    }

    private static List<int> ExtractFirstColumnInts(IReadOnlyList<InvokeEvent> invokes, int startIndex, string rsHandle)
    {
        var list = new List<int>();
        string? fieldsHandle = null;
        string? field0Handle = null;
        for (int j = startIndex; j < invokes.Count; j++)
        {
            InvokeEvent c = invokes[j];
            if (c.Target == rsHandle && c.Member == "Close")
            {
                break;
            }
            if (c.Target == rsHandle && c.Member == "GetRows" && c.Result?.Array is { Elements: { } elems, Bounds.Count: 2 } arr)
            {
                int cols = (int)arr.Bounds[0].Count;
                int rows = (int)arr.Bounds[1].Count;
                for (int r = 0; r < rows; r++)
                {
                    list.Add(int.Parse(elems[r * cols].Integer!));
                }
                return list;
            }
            if (c.Target == rsHandle && c.Member == "Fields" && c.Bind is { } fh)
            {
                fieldsHandle = fh;
            }
            else if (fieldsHandle is not null && c.Target == fieldsHandle && c.Member == "Item" && c.Args.Count > 0 && c.Args[0].Integer == "0" && c.Bind is { } f0h)
            {
                field0Handle = f0h;
            }
            else if (field0Handle is not null && c.Target == field0Handle && c.Member == "Value" && c.Result?.Integer is { } iv)
            {
                list.Add(int.Parse(iv));
            }
        }
        return list;
    }

    private static List<string?> ExtractGetRowsFirstColumnStrings(IReadOnlyList<InvokeEvent> invokes, int startIndex, string rsHandle)
    {
        for (int j = startIndex; j < invokes.Count; j++)
        {
            InvokeEvent c = invokes[j];
            if (c.Target == rsHandle && c.Member == "GetRows" && c.Result?.Array is { Elements: { } elems, Bounds.Count: 2 } arr)
            {
                int cols = (int)arr.Bounds[0].Count;
                int rows = (int)arr.Bounds[1].Count;
                var list = new List<string?>(rows);
                for (int r = 0; r < rows; r++)
                {
                    CapturedValue cell = elems[r * cols];
                    list.Add(cell.Vt == 1 ? null : cell.Text);
                }
                return list;
            }
        }
        return [];
    }

    private static byte[] LoadKeptHandleBytes(string recordPath, string handleName)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement ek) && ek.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept handle '{handleName}' not found in {recordPath}.");
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.True(fail is null, $"{sql}: {fail}");
        Assert.NotNull(plan);
        return plan!;
    }

    private static List<int> ReadInts(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, kind, null, out SqlFailure? openFail);
        Assert.True(openFail is null, $"{sql}: {openFail}");
        Assert.NotNull(cur);
        var list = new List<int>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), $"{sql}: {readFail}");
            list.Add((int)v.Int64);
            cur.MoveNext();
        }
        return list;
    }

    private static List<string?> ReadSingleStringColumn(ISqlDatabase db, string sql)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.True(openFail is null, $"{sql}: {openFail}");
        Assert.NotNull(cur);
        var list = new List<string?>();
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), $"{sql}: {readFail}");
            list.Add(v.Type == VarType.Null ? null : Bstrs.Chars(v.Pointer).ToString());
        }
        return list;
    }

    private static void AssertRowOrderRefused(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, kind, null, out SqlFailure? openFail);
        if (openFail is not null)
        {
            Assert.Equal("NotModelled.RowOrder", openFail.NotModelled);
            return;
        }
        Assert.NotNull(cur);
        bool sawRowOrder = false;
        while (!cur!.Eof)
        {
            if (!cur.Read(0, out _, out SqlFailure? readFail))
            {
                Assert.Equal("NotModelled.RowOrder", readFail?.NotModelled);
                sawRowOrder = true;
                break;
            }
            cur.MoveNext();
        }
        Assert.True(sawRowOrder, $"{sql}: expected NotModelled.RowOrder");
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expected)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(cur);
        Assert.NotNull(openFail);
        Assert.Equal(expected, openFail!.NotModelled);
    }
}
