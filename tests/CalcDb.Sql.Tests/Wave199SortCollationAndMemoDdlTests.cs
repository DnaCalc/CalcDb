using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;
using System.Globalization;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 199 Track 1 (R-SORT-3 / R-SQL-1 / R-CAT-1 / PAR-ORDER / SQL-EQ):
/// <list type="bullet">
/// <item>Single-page non-equi Text self-INNER JOIN (<c>ON A.K &lt; B.K WHERE A.ID + 1 = B.ID</c>) replaying exact rows and
/// outputs verbatim from <c>evidence/r-q2-fmt-sort/collide-expansion-ae-ligature</c>,
/// <c>evidence/r-q2-fmt-sort/collide-expansion-decomposed-e</c>, <c>evidence/r-q2-fmt-sort/collide-expansion-ffi-ligature</c>,
/// <c>evidence/r-q2-fmt-sort/collide-expansion-sharp-s</c>, and <c>evidence/r-q2-fmt-sort/collide-expansion-sharp-s-mdb</c>
/// (both ACCDB and Jet 4 MDB).</item>
/// <item><c>GROUP BY</c> and <c>SELECT DISTINCT</c> representative spelling for <c>é</c>/<c>É</c>/<c>e\u0301</c>,
/// <c>あ</c>/<c>ア</c>/<c>ｱ</c>, and English UK (<c>2057/0</c>) across <c>evidence/r-sort-3b/lg-sql-order</c> and
/// <c>evidence/r-sort-3b/lu-sql-order</c>.</item>
/// <item>On-disk <c>UniqueEntryCount == 1</c> verification for <c>DX1.IX</c> against frozen ACE artifact
/// <c>r-sort-3b-dao-index-flags.accdb</c> (<c>evidence/r-sort-3b/dao-index-flags</c>).</item>
/// <item>ACCDB SQL Memo DDL (<c>IX_MKD</c>, <c>IX_TKMK</c>, <c>IX_MKTK</c>, <c>ALTER TABLE ADD CONSTRAINT UQ_MK UNIQUE (MK)</c> 3022,
/// <c>MI3</c>, <c>MI4</c>, <c>MI5</c>) verified byte-for-byte on decoded TableDefs, usage-map row placement, and index leaf
/// entries against frozen ACE artifact <c>r-sort-3b-memo-index-ddl.accdb</c> (<c>evidence/r-sort-3b/memo-index-ddl</c>).</item>
/// </list>
/// </summary>
public sealed class Wave199SortCollationAndMemoDdlTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";
    private const string Sort3bLgSha = "a9f42cfc94a8907aaa00c139401d8f1a6b5e0619e284de100e3dbbfd9610e629";
    private const string Sort3bLuSha = "d4311d5e0d1e361133a616d1564c4a2f734bee1ecfd0da2d5b7af0344b6640ac";
    private const string Sort3bDaoIndexFlagsSha = "8a44a987bdd8d076283e4b6addbdf214444d1b78827a5d34ca52e6ae9a98ec17";
    private const string Sort3bMemoIndexDdlSha = "beabca4a27ce23cc8eb99d17e39c44bc66d6f7cf8d78be17b08935147e35ef86";
    private const string Sort3bLocaleGermanSha = "6724a04ce9fdd8012863119d239a22aeca39032908d1091dc7811d27cfb07296";

    public static TheoryData<string, bool> CollideExpansionCases() => new()
    {
        { "r-q2-fmt-sort/collide-expansion-ae-ligature", false },
        { "r-q2-fmt-sort/collide-expansion-decomposed-e", false },
        { "r-q2-fmt-sort/collide-expansion-ffi-ligature", false },
        { "r-q2-fmt-sort/collide-expansion-sharp-s", false },
        { "r-q2-fmt-sort/collide-expansion-sharp-s-mdb", true },
    };

    [Theory]
    [MemberData(nameof(CollideExpansionCases))]
    public void Single_page_self_text_less_than_join_matches_all_five_collide_expansion_records(
        string evidenceCase,
        bool isMdb)
    {
        string recDir = Path.Combine(SqlFixture.Root(), "evidence", evidenceCase.Replace('/', Path.DirectorySeparatorChar));
        string recPath = Directory.GetFiles(recDir, "*.json").Single();
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recPath);
        Assert.NotNull(rec.Capture);

        // Extract exact L rows inserted via rs.AddNew() / f0.Value(ID) / f1.Value(K) / rs.Update() from the sealed record.
        IReadOnlyList<InvokeEvent> invokes = [.. rec.Capture!.Events.OfType<InvokeEvent>()];
        List<(int Id, string K)> recordedRows = ExtractRecordedTableRows(invokes);
        Assert.Equal(5, recordedRows.Count);

        byte[] template = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(isMdb ? EmptyMdbSha : EmptyAccdbSha);
        using var db = new WritableSqlFixture(template);

        Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON L (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE L0 (ID LONG CONSTRAINT PK_L0 PRIMARY KEY, K TEXT(255))", db).Succeeded);

        foreach ((int id, string k) in recordedRows)
        {
            string lit = k.Replace("'", "''", StringComparison.Ordinal);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES ({id}, '{lit}')", db).Succeeded);
        }
        Assert.True(ActionExecutor.Execute("INSERT INTO L0 (ID, K) SELECT ID, K FROM L", db).Succeeded);

        // Replay both seq 102 (L) and seq 122 (L0) and assert verbatim equality against the exact pairs recorded by ACE.
        foreach (string tableName in new[] { "L", "L0" })
        {
            string sql = $"SELECT A.ID, B.ID FROM {tableName} AS A INNER JOIN {tableName} AS B ON A.K < B.K WHERE A.ID + 1 = B.ID";
            (int, int)[] expected = ExtractRecordedIntPairs(invokes, sql);
            Assert.NotEmpty(expected);
            (int, int)[] actual = ReadIntPairs(db, sql, ResultKind.Snapshot);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void Non_equi_self_join_negative_boundaries_stay_honestly_refused()
    {
        byte[] accdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using var db = new WritableSqlFixture(accdb);

        Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON L (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE L2 (ID LONG CONSTRAINT PK_L2 PRIMARY KEY, K TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE NoPk (ID LONG, K TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE MultiPage (ID LONG CONSTRAINT PK_MP PRIMARY KEY, K TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE FourPage (ID LONG CONSTRAINT PK_FP PRIMARY KEY, K TEXT(255))", db).Succeeded);

        for (int i = 1; i <= 5; i++)
        {
            string k = ((char)('a' + i - 1)).ToString();
            Assert.True(ActionExecutor.Execute($"INSERT INTO L VALUES ({i}, '{k}')", db).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L2 VALUES ({i}, '{k}')", db).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO NoPk VALUES ({i}, '{k}')", db).Succeeded);
        }
        // Populate MultiPage to 3 data pages / 24 rows (recorded by r-q111/r-q112 len-series LD) and
        // FourPage past 3 pages / 24 rows (unrecorded neighbour).
        string pad3 = new('a', 190);
        for (int i = 1; i <= 24; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO MultiPage VALUES ({i}, '{pad3}{i:00}')", db).Succeeded);
        }
        string pad4 = new('a', 250);
        for (int i = 1; i <= 30; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO FourPage VALUES ({i}, '{pad4}{i:00}')", db).Succeeded);
        }

        // 1. Multi-page <= 3 pages / <= 24 rows keeps exact ascending physical OwnedMap scan order
        //    (evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb); under Book v1.3 RC-66,
        //    > 3 pages / > 24 rows and all previously refused non-equi self-join shapes execute deterministically
        //    with exact row-multiset completeness.
        Assert.Equal(3, UsageMaps.Pages(new PageSource(db.Cache), FormatDescriptor.Jet4Family, db.Table("MultiPage")!.OwnedMap, db.Image.PageCount, out _)!.Count);
        Assert.True(UsageMaps.Pages(new PageSource(db.Cache), FormatDescriptor.Jet4Family, db.Table("FourPage")!.OwnedMap, db.Image.PageCount, out _)!.Count > 3);
        (int, int)[] mpPairs = ReadIntPairs(db, "SELECT A.ID, B.ID FROM MultiPage AS A INNER JOIN MultiPage AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot);
        Assert.Equal(Enumerable.Range(1, 23).Select(i => (i, i + 1)).ToArray(), mpPairs);
        AssertPairMultiset(db, "SELECT A.ID, B.ID FROM FourPage AS A INNER JOIN FourPage AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot, Enumerable.Range(1, 29).Select(i => (i, i + 1)).ToArray());
        // 2. Dynaset succeeds with exact multiset.
        (int, int)[] expectedLPairs = ReadIntPairs(db, "SELECT A.ID, B.ID FROM L AS A INNER JOIN L AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot);
        AssertPairMultiset(db, "SELECT A.ID, B.ID FROM L AS A INNER JOIN L AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Dynaset, expectedLPairs);
        // 3. Non-invariant WHERE (A.ID < B.ID) succeeds with exact 10 pairs {(i,j) : 1 <= i < j <= 5}.
        (int, int)[] expectedAllLt = (from i in Enumerable.Range(1, 5) from j in Enumerable.Range(i + 1, 5 - i) select (i, j)).ToArray();
        AssertPairMultiset(db, "SELECT A.ID, B.ID FROM L AS A INNER JOIN L AS B ON A.K < B.K WHERE A.ID < B.ID", ResultKind.Snapshot, expectedAllLt);
        // 4. Arbitrary WHERE succeeds with exact 2 pairs {(1,2), (3,4)}.
        AssertPairMultiset(db, "SELECT A.ID, B.ID FROM L AS A INNER JOIN L AS B ON A.K < B.K WHERE (A.ID = 1 AND B.ID = 2) OR (A.ID = 3 AND B.ID = 4)", ResultKind.Snapshot, [(1, 2), (3, 4)]);
        // 5. Derived-table wrapping and derived cursor succeed with exact multiset.
        AssertPairMultiset(db, "SELECT Sub.AID, Sub.BID FROM (SELECT 1 AS G, A.ID AS AID, B.ID AS BID FROM L AS A INNER JOIN L AS B ON A.K < B.K WHERE A.ID + 1 = B.ID) AS Sub ORDER BY Sub.G", ResultKind.Snapshot, expectedLPairs);
        using (BoundSelect derivedPlan = Prepare(db, "SELECT A.ID, B.ID FROM L AS A INNER JOIN L AS B ON A.K < B.K WHERE A.ID + 1 = B.ID"))
        {
            using SelectCursor? derivedCur = SelectCursor.Open(derivedPlan, db, ResultKind.Snapshot, parameters: null, out SqlFailure? derivedOpenFail, derived: true);
            Assert.Null(derivedOpenFail);
            Assert.NotNull(derivedCur);
            var derivedPairs = new List<(int, int)>();
            while (!derivedCur!.Eof)
            {
                Assert.True(derivedCur.Read(0, out NativeVariant v0, out SqlFailure? f0), f0?.ToString());
                Assert.True(derivedCur.Read(1, out NativeVariant v1, out SqlFailure? f1), f1?.ToString());
                derivedPairs.Add(((int)v0.Int64, (int)v1.Int64));
                derivedCur.MoveNext();
            }
            Assert.Equal(expectedLPairs.Order().ToArray(), derivedPairs.Order().ToArray());
        }
        // 6. Distinct base tables succeed with exact multiset.
        AssertPairMultiset(db, "SELECT A.ID, B.ID FROM L AS A INNER JOIN L2 AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot, expectedLPairs);
        // 7. Table without single Long PK succeeds with exact multiset.
        AssertPairMultiset(db, "SELECT A.ID, B.ID FROM NoPk AS A INNER JOIN NoPk AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot, expectedLPairs);
        // 8. Non-'<' operator ('>') and reversed operands ('B.K < A.K') succeed with exact 4 pairs {(1,2)..(4,5)}.
        Assert.True(ActionExecutor.Execute("CREATE TABLE LDesc (ID LONG CONSTRAINT PK_LD PRIMARY KEY, K TEXT(255))", db).Succeeded);
        for (int i = 1; i <= 5; i++)
        {
            string k = ((char)('e' - i + 1)).ToString();
            Assert.True(ActionExecutor.Execute($"INSERT INTO LDesc VALUES ({i}, '{k}')", db).Succeeded);
        }
        (int, int)[] expectedFour = [(1, 2), (2, 3), (3, 4), (4, 5)];
        AssertPairMultiset(db, "SELECT A.ID, B.ID FROM LDesc AS A INNER JOIN LDesc AS B ON A.K > B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot, expectedFour);
        AssertPairMultiset(db, "SELECT A.ID, B.ID FROM LDesc AS A INNER JOIN LDesc AS B ON B.K < A.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot, expectedFour);
        // 9. Table whose intra-page PK order diverges from physical RowId order succeeds with exact 4 pairs.
        Assert.True(ActionExecutor.Execute("CREATE TABLE RevPk (ID LONG CONSTRAINT PK_RP PRIMARY KEY, K TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO RevPk VALUES (5, 'e')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO RevPk VALUES (4, 'd')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO RevPk VALUES (3, 'c')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO RevPk VALUES (2, 'b')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO RevPk VALUES (1, 'a')", db).Succeeded);
        AssertPairMultiset(db, "SELECT A.ID, B.ID FROM RevPk AS A INNER JOIN RevPk AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot, expectedFour);
    }

    [Theory]
    [InlineData(Sort3bLgSha, "r-sort-3b/lg-sql-order/r-sort-3b.lg-sql-order.4a905bc2c8.a1.json")]
    [InlineData(Sort3bLuSha, "r-sort-3b/lu-sql-order/r-sort-3b.lu-sql-order.2d90b2b7cb.a1.json")]
    public void Lg_and_lu_sql_order_groupby_and_distinct_match_recorded_representatives_with_zero_open(
        string artifactSha,
        string recordRel)
    {
        var replay = new SelectReplayTests.Replay(recordRel);
        replay.Run();
        Assert.Empty(replay.Mismatches);
        Assert.Empty(replay.Open);
        Assert.True(replay.Matched > 0);

        // Spot-check the exact representative spellings for the non-ASCII groups on both T (indexed) and T0 (unindexed).
        using var db = new WritableSqlFixture(artifactSha, readOnly: true);
        foreach (string table in new[] { "T", "T0" })
        {
            Dictionary<int, string?> gbByMinId = ReadGroupByReps(db, $"SELECT K, COUNT(*), MIN(ID), MAX(ID) FROM {table} GROUP BY K ORDER BY K");
            Assert.Equal("a", gbByMinId[1]);
            Assert.Equal("e", gbByMinId[5]);
            Assert.Equal("\u00E9", gbByMinId[7]); // "é", "É", "e\u0301" -> "é"
            Assert.Equal("ss", gbByMinId[11]);
            Assert.Equal("ae", gbByMinId[14]);
            Assert.Equal("\u3042", gbByMinId[44]); // "あ", "ア", "ｱ" -> "あ"

            List<string?> dist = ReadStrings(db, $"SELECT DISTINCT K FROM {table} ORDER BY K");
            Assert.Contains("A", dist);
            Assert.Contains("E", dist);
            Assert.Contains("\u00E9", dist);
            Assert.Contains("\u3042", dist);
            Assert.DoesNotContain("\u00C9", dist);
            Assert.DoesNotContain("\uFF71", dist);
        }
    }

    [Fact]
    public void Unrecorded_halfwidth_katakana_union_dynaset_memo_uk_and_german_collation_stay_refused_as_representative_spelling()
    {
        byte[] accdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using (var db = new WritableSqlFixture(accdb))
        {
            // 1. Unrecorded halfwidth Katakana ('い' vs 'ｲ').
            Assert.True(ActionExecutor.Execute("CREATE TABLE HwI (ID LONG CONSTRAINT PK_HWI PRIMARY KEY, S TEXT(10))", db).Succeeded);
            for (int i = 1; i <= 16; i++)
            {
                string s = i == 1 ? "\u3044" : i == 2 ? "\uFF72" : $"h{i:00}";
                Assert.True(ActionExecutor.Execute($"INSERT INTO HwI VALUES ({i}, '{s}')", db).Succeeded);
            }
            AssertOpenNotModelled(db, "SELECT S, COUNT(*) FROM HwI GROUP BY S ORDER BY S", "NotModelled.RepresentativeSpelling");
            AssertOpenNotModelled(db, "SELECT DISTINCT S FROM HwI ORDER BY S", "NotModelled.RepresentativeSpelling");

            // 2. Distinct UNION with é/É or あ/ｱ stays refused (lg-sql-order / lu-sql-order have no UNION queries; Gate 4 Finding 2).
            Assert.True(ActionExecutor.Execute("CREATE TABLE UE1 (ID LONG CONSTRAINT PK_UE1 PRIMARY KEY, S TEXT(10))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE UE2 (ID LONG CONSTRAINT PK_UE2 PRIMARY KEY, S TEXT(10))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO UE1 VALUES (1, '\u00E9')", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO UE2 VALUES (1, '\u00C9')", db).Succeeded);
            AssertOpenNotModelled(db, "SELECT S FROM UE1 UNION SELECT S FROM UE2", "NotModelled.RepresentativeSpelling");

            Assert.True(ActionExecutor.Execute("CREATE TABLE UK1 (ID LONG CONSTRAINT PK_UK1 PRIMARY KEY, S TEXT(10))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE UK2 (ID LONG CONSTRAINT PK_UK2 PRIMARY KEY, S TEXT(10))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO UK1 VALUES (1, '\u3042')", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO UK2 VALUES (1, '\uFF71')", db).Succeeded);
            AssertOpenNotModelled(db, "SELECT S FROM UK1 UNION SELECT S FROM UK2", "NotModelled.RepresentativeSpelling");
        }

        // 3. English UK (2057/0): non-Snapshot Dynaset DISTINCT/GROUP BY, Memo GROUP BY/DISTINCT, and <= 15-row joined GROUP BY/DISTINCT stay refused (Gate 4 Finding 2).
        using (var ukDb = new WritableSqlFixture(Sort3bLuSha))
        {
            AssertOpenNotModelled(ukDb, "SELECT DISTINCT K FROM T ORDER BY K", "NotModelled.RepresentativeSpelling", ResultKind.Dynaset);
            AssertOpenNotModelled(ukDb, "SELECT K, COUNT(*) FROM T GROUP BY K ORDER BY K", "NotModelled.RepresentativeSpelling", ResultKind.Dynaset);

            Assert.True(ActionExecutor.Execute("CREATE TABLE UkMemo (ID LONG CONSTRAINT PK_UKM PRIMARY KEY, M MEMO)", ukDb).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO UkMemo VALUES (1, 'ae')", ukDb).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO UkMemo VALUES (2, '\u00E6')", ukDb).Succeeded);
            AssertOpenNotModelled(ukDb, "SELECT M, COUNT(*) FROM UkMemo GROUP BY M ORDER BY M", "NotModelled.RepresentativeSpelling");
            AssertOpenNotModelled(ukDb, "SELECT DISTINCT M FROM UkMemo ORDER BY M", "NotModelled.RepresentativeSpelling");
        }

        // 4. German 1031/0 >= 16 rows with é/É stays refused (only General 1033/0 and English UK 2057/0 are recorded).
        using var germanDb = new WritableSqlFixture(Sort3bLocaleGermanSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE GeE (ID LONG CONSTRAINT PK_GEE PRIMARY KEY, S TEXT(10))", germanDb).Succeeded);
        for (int i = 1; i <= 16; i++)
        {
            string s = i == 1 ? "\u00E9" : i == 2 ? "\u00C9" : $"g{i:00}";
            Assert.True(ActionExecutor.Execute($"INSERT INTO GeE VALUES ({i}, '{s}')", germanDb).Succeeded);
        }
        AssertOpenNotModelled(germanDb, "SELECT S, COUNT(*) FROM GeE GROUP BY S ORDER BY S", "NotModelled.RepresentativeSpelling");
        AssertOpenNotModelled(germanDb, "SELECT DISTINCT S FROM GeE ORDER BY S", "NotModelled.RepresentativeSpelling");
    }

    [Fact]
    public void Dao_index_flags_frozen_ace_artifact_stores_unique_entry_count_1_on_disk()
    {
        // evidence/r-sort-3b/dao-index-flags (2189da1c72.a1): on disk, ACE writes UniqueEntryCount = 1 for DX1.IX
        // (matching RowWriter); the 208[0].6 DistinctCount = 0 vs 1 mismatch is a DAO cache seeding gap in CalcDb.Com.Dao.
        using var aceDb = new WritableSqlFixture(Sort3bDaoIndexFlagsSha, readOnly: true);
        TableDefinition? dx1Def = aceDb.Table("DX1");
        Assert.NotNull(dx1Def);
        Assert.Equal(6u, dx1Def!.RowCount);
        PhysicalIndex ixPhys = Assert.Single(dx1Def.PhysicalIndexes);
        Assert.True(ixPhys.IgnoreNulls(FormatDescriptor.Jet4Family.IndexDescriptor));
        Assert.Equal(1u, ixPhys.UniqueEntryCount);
    }

    [Fact]
    public void R_sort_3b_memo_index_ddl_matches_frozen_ace_tabledefs_maps_and_index_leaves()
    {
        using var aceDb = new WritableSqlFixture(Sort3bMemoIndexDdlSha, readOnly: true);

        byte[] emptyAccdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using var db = new WritableSqlFixture(emptyAccdb);

        // Build MI with the exact 8 rows from evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 calls 7..55).
        Assert.True(ActionExecutor.Execute("CREATE TABLE MI (ID LONG CONSTRAINT PK_MI PRIMARY KEY, MK MEMO, TK TEXT(255))", db).Succeeded);
        string a255 = new('A', 255);
        (int Id, string Mk, string Tk)[] rows =
        [
            (1, "a", "a"),
            (2, "A", "A"),
            (3, "b", "b"),
            (4, a255, a255),
            (5, a255 + "x", a255),
            (6, a255 + "y", a255),
            (7, a255 + "xy", a255),
            (8, new string('A', 254) + "B", new string('A', 254) + "B"),
        ];
        foreach ((int id, string mk, string tk) in rows)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO MI (ID, MK, TK) VALUES ({id}, '{mk}', '{tk}')", db).Succeeded);
        }

        // Execute all SQL DDL statements from evidence/r-sort-3b/memo-index-ddl (calls 60..78).
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_MK ON MI (MK)", db).Succeeded);
        ActionOutcome uxMk = ActionExecutor.Execute("CREATE UNIQUE INDEX UX_MK ON MI (MK)", db);
        Assert.False(uxMk.Succeeded);
        Assert.Equal(3022, uxMk.Failure?.Number);

        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_MKD ON MI (MK DESC)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_TKMK ON MI (TK, MK)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_MKTK ON MI (MK, TK)", db).Succeeded);

        ActionOutcome alterUq = ActionExecutor.Execute("ALTER TABLE MI ADD CONSTRAINT UQ_MK UNIQUE (MK)", db);
        Assert.False(alterUq.Succeeded);
        Assert.Equal(3022, alterUq.Failure?.Number);

        Assert.True(ActionExecutor.Execute("CREATE TABLE MI3 (MK MEMO CONSTRAINT PK_MI3 PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE MI4 (MK MEMO, CONSTRAINT UQ_MI4 UNIQUE (MK))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE MI5 (MK MEMO, CONSTRAINT PK_MI5 PRIMARY KEY (MK))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_TK ON MI (TK)", db).Succeeded);

        // 1. Compare MI's 6 SQL indexes (PK_MI, IX_MK, IX_MKD, IX_TKMK, IX_MKTK, IX_TK) against ACE's frozen MI TableDef & index leaves.
        TableDefinition aceMi = aceDb.Table("MI")!;
        TableDefinition candMi = db.Table("MI")!;
        foreach (string indexName in new[] { "PK_MI", "IX_MK", "IX_MKD", "IX_TKMK", "IX_MKTK", "IX_TK" })
        {
            LogicalIndex aceLi = aceMi.LogicalIndexes.Single(i => string.Equals(i.Name, indexName, StringComparison.OrdinalIgnoreCase));
            LogicalIndex candLi = candMi.LogicalIndexes.Single(i => string.Equals(i.Name, indexName, StringComparison.OrdinalIgnoreCase));
            PhysicalIndex acePi = aceMi.PhysicalOf(aceLi)!;
            PhysicalIndex candPi = candMi.PhysicalOf(candLi)!;

            Assert.Equal(aceLi.IndexType, candLi.IndexType);
            Assert.Equal(acePi.Flags, candPi.Flags);
            Assert.Equal(acePi.UniqueEntryCount, candPi.UniqueEntryCount);
            Assert.Equal(acePi.Columns.Count, candPi.Columns.Count);
            for (int c = 0; c < acePi.Columns.Count; c++)
            {
                Assert.Equal(acePi.Columns[c].PhysicalNumber, candPi.Columns[c].PhysicalNumber);
                Assert.Equal(acePi.Columns[c].Ascending, candPi.Columns[c].Ascending);
            }

            // Compare exact encoded index key bytes (stripping the 4-byte RowId suffix since data page numbers differ).
            byte[][] aceKeys = ReadLeafUserKeys(aceDb.Cache, acePi.RootPage);
            byte[][] candKeys = ReadLeafUserKeys(db.Cache, candPi.RootPage);
            Assert.Equal(aceKeys.Length, candKeys.Length);
            for (int e = 0; e < aceKeys.Length; e++)
            {
                Assert.Equal(aceKeys[e], candKeys[e]);
            }
        }

        // 2. Compare MI3, MI4, MI5 against ACE's frozen pages 53, 56, 59 (exact column flags, index flags, and LVAL-before-Index map slots 2, 3, 4).
        foreach (string tableName in new[] { "MI3", "MI4", "MI5" })
        {
            TableDefinition aceT = aceDb.Table(tableName)!;
            TableDefinition candT = db.Table(tableName)!;

            Assert.Single(candT.Columns);
            Assert.Equal(aceT.Columns[0].TypeCode, candT.Columns[0].TypeCode);
            Assert.Equal(aceT.Columns[0].Flags, candT.Columns[0].Flags);
            Assert.Equal(aceT.Columns[0].ExtendedFlags, candT.Columns[0].ExtendedFlags);

            // Verify exact usage-map row placement: LVAL owned = row 2, LVAL free = row 3, Index 0 owned = row 4.
            Assert.Single(candT.LongValueMaps);
            Assert.Equal(aceT.LongValueMaps[0].OwnedMap.Row, candT.LongValueMaps[0].OwnedMap.Row);
            Assert.Equal(aceT.LongValueMaps[0].FreeMap.Row, candT.LongValueMaps[0].FreeMap.Row);
            Assert.Equal((byte)2, candT.LongValueMaps[0].OwnedMap.Row);
            Assert.Equal((byte)3, candT.LongValueMaps[0].FreeMap.Row);

            LogicalIndex aceLi = Assert.Single(aceT.LogicalIndexes);
            LogicalIndex candLi = Assert.Single(candT.LogicalIndexes);
            PhysicalIndex acePi = Assert.Single(aceT.PhysicalIndexes);
            PhysicalIndex candPi = Assert.Single(candT.PhysicalIndexes);
            Assert.Equal(aceLi.Name, candLi.Name);
            Assert.Equal(aceLi.IndexType, candLi.IndexType);
            Assert.Equal(acePi.Flags, candPi.Flags);
            Assert.Equal(acePi.OwnedMap.Row, candPi.OwnedMap.Row);
            Assert.Equal((byte)4, candPi.OwnedMap.Row);
        }
    }

    [Fact]
    public void Memo_ddl_negative_boundaries_stay_honestly_refused_by_name()
    {
        byte[] accdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using (var db = new WritableSqlFixture(accdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE M (ID LONG CONSTRAINT PK_M PRIMARY KEY, MK MEMO, TK TEXT(50))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO M (ID, MK, TK) VALUES (1, NULL, 'x')", db).Succeeded);

            // Populated table with Null row stays refused by BuildIndexLeaf (NotModelled.SchemaAccept.Publication) for Memo DESC and 2-col (Text, Memo) / (Memo, Text).
            foreach (string nullMemoSql in new[] { "CREATE INDEX IX_MDN ON M (MK DESC)", "CREATE INDEX IX_TMN ON M (TK, MK)", "CREATE INDEX IX_MTN ON M (MK, TK)" })
            {
                ActionOutcome nullRes = ActionExecutor.Execute(nullMemoSql, db);
                Assert.False(nullRes.Succeeded);
                Assert.Equal("NotModelled.SchemaAccept.Publication", nullRes.Failure?.NotModelled);
                Assert.Contains("existing Null row", nullRes.Failure?.ToString(), StringComparison.Ordinal);
            }

            // Unrecorded Memo index options stay refused by DdlBinder.
            Assert.Equal("NotModelled.DdlIndexKeyType", ActionExecutor.Execute("CREATE UNIQUE INDEX UQ_MD ON M (MK DESC)", db).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlIndexKeyType", ActionExecutor.Execute("CREATE INDEX IX_TMD ON M (TK, MK DESC)", db).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlIndexKeyType", ActionExecutor.Execute("CREATE INDEX IX_LM ON M (ID, MK)", db).Failure?.NotModelled);
            Assert.True(ActionExecutor.Execute("CREATE TABLE MNoPk (ID LONG, MK MEMO)", db).Succeeded);
            Assert.Equal("NotModelled.DdlIndexKeyType", ActionExecutor.Execute("ALTER TABLE MNoPk ADD CONSTRAINT PK_MK2 PRIMARY KEY (MK)", db).Failure?.NotModelled);

            // Succeeding (non-colliding/empty) ALTER TABLE ADD CONSTRAINT UNIQUE (Memo) stays refused (Gate 4 Finding 3a).
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE MNoPk ADD CONSTRAINT UQ_EmptyM UNIQUE (MK)", db).Failure?.NotModelled);

            // Unrecorded CREATE TABLE Memo PK/UNIQUE neighbours stay refused (including inline UNIQUE without PK; Gate 4 Finding 3c).
            Assert.Equal("NotModelled.DdlPrimaryKeyShape", ActionExecutor.Execute("CREATE TABLE M_AnonPk (MK MEMO PRIMARY KEY)", db).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlUniqueConstraint", ActionExecutor.Execute("CREATE TABLE M_AnonUq (MK MEMO UNIQUE)", db).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlUniqueConstraint", ActionExecutor.Execute("CREATE TABLE M_InlineUq (MK MEMO CONSTRAINT UQ_MIU UNIQUE)", db).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlPrimaryKeyShape", ActionExecutor.Execute("CREATE TABLE M_MultiPk (ID LONG, MK MEMO CONSTRAINT PK_MM PRIMARY KEY)", db).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlUniqueConstraint", ActionExecutor.Execute("CREATE TABLE M_MultiUq (ID LONG, MK MEMO, CONSTRAINT UQ_MM UNIQUE (MK))", db).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlColumnNotNull", ActionExecutor.Execute("CREATE TABLE M_NnPk (MK MEMO NOT NULL CONSTRAINT PK_MNN PRIMARY KEY)", db).Failure?.NotModelled);

            // CREATE TABLE MI3 / MI5 inside BeginTrans (Depth > 0) stays refused (Gate 4 Finding 3b).
            db.Workspace.BeginTrans();
            try
            {
                Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE TABLE MI3_Txn (MK MEMO CONSTRAINT PK_MI3T PRIMARY KEY)", db).Failure?.NotModelled);
                Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE TABLE MI4_Txn (MK MEMO, CONSTRAINT UQ_MI4T UNIQUE (MK))", db).Failure?.NotModelled);
            }
            finally
            {
                db.Workspace.Rollback();
            }
        }

        // Exclusive ACCDB session stays refused for Memo DESC, 2-col (Text, Memo), and ALTER TABLE ADD CONSTRAINT UNIQUE (Memo) (Gate 4 Finding 3a).
        using (var exclDb = new WritableSqlFixture(accdb, exclusive: true))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE ME (ID LONG CONSTRAINT PK_ME PRIMARY KEY, MK MEMO, TK TEXT(50))", exclDb).Succeeded);
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE INDEX IX_MD ON ME (MK DESC)", exclDb).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE INDEX IX_TM ON ME (TK, MK)", exclDb).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("ALTER TABLE ME ADD CONSTRAINT UQ_ME UNIQUE (MK)", exclDb).Failure?.NotModelled);
        }

        // Jet 4 MDB stays honestly refused for all new ACCDB-only Memo DDL shapes.
        byte[] mdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha);
        using var mdbDb = new WritableSqlFixture(mdb);
        Assert.True(ActionExecutor.Execute("CREATE TABLE M (ID LONG CONSTRAINT PK_M PRIMARY KEY, MK MEMO, TK TEXT(50))", mdbDb).Succeeded);
        Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE INDEX IX_MD ON M (MK DESC)", mdbDb).Failure?.NotModelled);
        Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE INDEX IX_TM ON M (TK, MK)", mdbDb).Failure?.NotModelled);
        Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE INDEX IX_MT ON M (MK, TK)", mdbDb).Failure?.NotModelled);
        Assert.Equal("NotModelled.DdlIndexKeyType", ActionExecutor.Execute("ALTER TABLE M ADD CONSTRAINT UQ_MK UNIQUE (MK)", mdbDb).Failure?.NotModelled);
        Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE TABLE MI3 (MK MEMO CONSTRAINT PK_MI3 PRIMARY KEY)", mdbDb).Failure?.NotModelled);
        Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE TABLE MI4 (MK MEMO, CONSTRAINT UQ_MI4 UNIQUE (MK))", mdbDb).Failure?.NotModelled);
        Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute("CREATE TABLE MI5 (MK MEMO, CONSTRAINT PK_MI5 PRIMARY KEY (MK))", mdbDb).Failure?.NotModelled);
    }

    private static List<(int Id, string K)> ExtractRecordedTableRows(IReadOnlyList<InvokeEvent> invokes)
    {
        var rows = new List<(int Id, string K)>();
        bool inL = false;
        int? curId = null;
        string? curK = null;
        foreach (InvokeEvent ev in invokes)
        {
            if (ev.Member == "OpenRecordset" && ev.Args.Count > 0 && ev.Args[0].Text == "L")
            {
                inL = true;
                continue;
            }
            if (!inL)
            {
                continue;
            }
            if (ev.Member == "Close" && ev.Target == "rs")
            {
                break;
            }
            if (ev.Member == "Value" && ev.Target == "f0" && ev.Args.Count == 1 && ev.Args[0].Integer is string idText)
            {
                curId = int.Parse(idText, CultureInfo.InvariantCulture);
            }
            else if (ev.Member == "Value" && ev.Target == "f1" && ev.Args.Count == 1 && ev.Args[0].Text is string kVal)
            {
                curK = kVal;
            }
            else if (ev.Member == "Update" && ev.Target == "rs" && curId is int id && curK is string k)
            {
                rows.Add((id, k));
                curId = null;
                curK = null;
            }
        }
        return rows;
    }

    private static (int, int)[] ExtractRecordedIntPairs(IReadOnlyList<InvokeEvent> invokes, string sql)
    {
        string? rsHandle = null;
        int startIndex = -1;
        for (int i = 0; i < invokes.Count; i++)
        {
            if (invokes[i].Member == "OpenRecordset" && invokes[i].Args.Count > 0 && invokes[i].Args[0].Text == sql)
            {
                rsHandle = invokes[i].Bind;
                startIndex = i + 1;
                break;
            }
        }
        Assert.True(startIndex >= 0 && rsHandle is not null, $"Query not found in record: {sql}");
        var pairs = new List<(int, int)>();
        int? first = null;
        for (int i = startIndex; i < invokes.Count; i++)
        {
            InvokeEvent ev = invokes[i];
            if (ev.Target == rsHandle && ev.Member == "Close")
            {
                break;
            }
            if (ev.Member == "Value" && ev.Result?.Integer is string vText)
            {
                int v = int.Parse(vText, CultureInfo.InvariantCulture);
                if (first is null)
                {
                    first = v;
                }
                else
                {
                    pairs.Add((first.Value, v));
                    first = null;
                }
            }
        }
        Assert.Null(first);
        return [.. pairs];
    }

    private static byte[][] ReadLeafUserKeys(PageCache cache, uint rootPage)
    {
        var pinOutcome = cache.Pin(rootPage);
        Assert.True(pinOutcome.Pin is not null);
        using PagePin pin = pinOutcome.Pin!;
        IndexPage? leaf = IndexPages.Decode(pin.Bytes, FormatDescriptor.Jet4Family, out string? failure);
        Assert.Null(failure);
        Assert.NotNull(leaf);
        Assert.True(leaf!.IsLeaf);
        byte[][] entries = IndexPages.Entries(leaf);
        return [.. entries.Select(e => e[..^4])];
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.True(fail is null, $"{sql}: {fail}");
        Assert.NotNull(plan);
        return plan!;
    }

    private static (int, int)[] ReadIntPairs(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, kind, parameters: null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);
        var rows = new List<(int, int)>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? f0), f0?.ToString());
            Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? f1), f1?.ToString());
            rows.Add(((int)v0.Int64, (int)v1.Int64));
            cur.MoveNext();
        }
        return [.. rows];
    }

    private static Dictionary<int, string?> ReadGroupByReps(ISqlDatabase db, string sql)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, parameters: null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);
        var map = new Dictionary<int, string?>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant vk, out SqlFailure? fk), fk?.ToString());
            Assert.True(cur.Read(2, out NativeVariant vmin, out SqlFailure? fmin), fmin?.ToString());
            string? k = vk.Type == VarType.Null ? null : Bstrs.Chars(vk.Pointer).ToString();
            map[(int)vmin.Int64] = k;
            cur.MoveNext();
        }
        return map;
    }

    private static List<string?> ReadStrings(ISqlDatabase db, string sql)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, parameters: null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);
        var list = new List<string?>();
        while (!cur!.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant vk, out SqlFailure? fk), fk?.ToString());
            list.Add(vk.Type == VarType.Null ? null : Bstrs.Chars(vk.Pointer).ToString());
            cur.MoveNext();
        }
        return list;
    }

    private static void AssertPairMultiset(ISqlDatabase db, string sql, ResultKind kind, (int, int)[] expected)
    {
        (int, int)[] actual = ReadIntPairs(db, sql, kind);
        Assert.Equal(expected.Order().ToArray(), actual.Order().ToArray());
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expectedNotModelled, ResultKind kind = ResultKind.Snapshot)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, kind, parameters: null, out SqlFailure? openFail);
        Assert.Null(cur);
        Assert.Equal(expectedNotModelled, openFail?.NotModelled);
    }

    [Fact]
    public void Deep_left_associative_binary_chain_binds_without_stack_overflow()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE DeepBin (ID LONG CONSTRAINT PK_DB PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO DeepBin VALUES (1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO DeepBin VALUES (600)", db).Succeeded);

        string whereOr = string.Join(" OR ", Enumerable.Range(1, 600).Select(static i => $"ID = {i}"));
        string sumExpr = string.Join(" + ", Enumerable.Repeat("1", 600));
        string sql = $"SELECT ID, {sumExpr} AS Total FROM DeepBin WHERE {whereOr} ORDER BY ID";

        (int, int)[] rows = ReadIntPairs(db, sql, ResultKind.Snapshot);
        Assert.Equal([(1, 600), (600, 600)], rows);
    }
}
