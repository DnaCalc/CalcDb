using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 162 Track 2 (Defect 4 / W-06 / R-EXPR-1 / EXPR-LIKE / R-SQL-1 / R-SQL-2 / R-CURSOR-1):
/// replays all queries of <c>evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb</c>
/// (<c>38d083008c.a1</c>) across Jet 4 MDB (64) and ACCDB (128), across all three unique ascending Text index shapes
/// (<c>Master</c> non-PK <c>IgnoreNulls=False</c>, <c>MasterPk</c> PK <c>IgnoreNulls=False</c>, and
/// <c>MasterIgn</c> unique <c>IgnoreNulls=True</c>), and across both Dynaset (2) and Snapshot (4) cursors,
/// plus the YahooFinance <c>Master</c> queries and negative-boundary refusals (<c>NotModelled.IndexedLike</c>).
/// </summary>
public sealed class Wave162Defect4UniqueIndexedLikeSqlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTs = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
    private const int DbFailOnError = 128;

    private static WritableSqlFixture CreateDatabase(bool jet4Mdb)
    {
        NewDatabaseRequest request = jet4Mdb
            ? NewDatabaseRequest.Jet4MdbGeneral(FixedTs)
            : NewDatabaseRequest.AccdbGeneral(FixedTs);
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(request, D);
        return new WritableSqlFixture(image);
    }

    private static void SeedR92Tables(WritableSqlFixture db)
    {
        // Exact DDL and row data of evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb (38d083008c.a1 calls 4..32 / 173..201).
        string[] statements =
        [
            "CREATE TABLE Master (Code TEXT(20), Include TEXT(1), Type TEXT(10), Name TEXT(50))",
            "CREATE UNIQUE INDEX Code ON Master (Code)",
            "INSERT INTO Master VALUES ('4SI.JO', 'Y', 'Share', '4Sight')",
            "INSERT INTO Master VALUES ('NED.JO', 'Y', 'Share', 'Nedbank')",
            "INSERT INTO Master VALUES ('ZZD.JO', 'Y', 'Share', 'Zeder')",
            "INSERT INTO Master VALUES ('ABG.JO', 'N', 'Share', 'Absa')",
            "INSERT INTO Master VALUES ('SBK.JO', 'Y', 'Index', 'Standard')",
            "INSERT INTO Master VALUES ('ned.us', 'Y', 'Share', 'Ned US')",
            "INSERT INTO Master VALUES ('Bank1', 'Y', 'Share', 'First Bank')",
            "INSERT INTO Master VALUES (NULL, 'Y', 'Share', 'NullCode')",

            "CREATE TABLE MasterPk (Code TEXT(20) CONSTRAINT PK_MasterPk PRIMARY KEY, Include TEXT(1), Type TEXT(10), Name TEXT(50))",
            "INSERT INTO MasterPk VALUES ('4SI.JO', 'Y', 'Share', '4Sight')",
            "INSERT INTO MasterPk VALUES ('NED.JO', 'Y', 'Share', 'Nedbank')",
            "INSERT INTO MasterPk VALUES ('ZZD.JO', 'Y', 'Share', 'Zeder')",
            "INSERT INTO MasterPk VALUES ('ABG.JO', 'N', 'Share', 'Absa')",
            "INSERT INTO MasterPk VALUES ('SBK.JO', 'Y', 'Index', 'Standard')",
            "INSERT INTO MasterPk VALUES ('ned.us', 'Y', 'Share', 'Ned US')",
            "INSERT INTO MasterPk VALUES ('Bank1', 'Y', 'Share', 'First Bank')",

            "CREATE TABLE MasterIgn (Code TEXT(20), Include TEXT(1), Type TEXT(10), Name TEXT(50))",
            "CREATE UNIQUE INDEX Code ON MasterIgn (Code) WITH IGNORE NULL",
            "INSERT INTO MasterIgn VALUES ('4SI.JO', 'Y', 'Share', '4Sight')",
            "INSERT INTO MasterIgn VALUES ('NED.JO', 'Y', 'Share', 'Nedbank')",
            "INSERT INTO MasterIgn VALUES ('ZZD.JO', 'Y', 'Share', 'Zeder')",
            "INSERT INTO MasterIgn VALUES ('ABG.JO', 'N', 'Share', 'Absa')",
            "INSERT INTO MasterIgn VALUES ('SBK.JO', 'Y', 'Index', 'Standard')",
            "INSERT INTO MasterIgn VALUES ('ned.us', 'Y', 'Share', 'Ned US')",
            "INSERT INTO MasterIgn VALUES ('Bank1', 'Y', 'Share', 'First Bank')",
            "INSERT INTO MasterIgn VALUES (NULL, 'Y', 'Share', 'NullCode1')",
            "INSERT INTO MasterIgn VALUES (NULL, 'Y', 'Share', 'NullCode2')",
        ];

        foreach (string sql in statements)
        {
            ActionOutcome outcome = ActionExecutor.Execute(sql, db, DbFailOnError);
            Assert.True(outcome.Succeeded, $"{sql} failed: {outcome.Failure}");
        }
    }

    private static string[] ReadStrings(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);

        var values = new List<string>();
        while (!cursor!.Eof)
        {
            Assert.True(cursor.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            Assert.Equal((ushort)VarType.Bstr, v.Vt);
            values.Add(new string(Bstrs.Chars(v.Pointer)));
            cursor.MoveNext();
        }
        return [.. values];
    }

    private static void AssertBindNotModelled(ISqlDatabase db, string sql, string expectedNotModelled)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(plan);
        Assert.NotNull(bindFail);
        Assert.True(bindFail!.IsNotModelled, bindFail.ToString());
        Assert.Equal(expectedNotModelled, bindFail.NotModelled);
    }

    [Theory]
    [InlineData(true)]  // Jet 4 MDB (64)
    [InlineData(false)] // ACCDB (128)
    public void Replay_r_q92_sql_like_on_unique_text_index_matches_sealed_record(bool jet4Mdb)
    {
        // Replays every query of evidence/r-q92-ready-gate/sql-like-on-unique-text-index-accdb-mdb (38d083008c.a1)
        // across MDB (calls 36..169) and ACCDB (calls 205..314), all 3 tables, and both Dynaset (2) and Snapshot (4).
        using WritableSqlFixture db = CreateDatabase(jet4Mdb);
        SeedR92Tables(db);

        // Verify the 3 table index shapes match calls 38..57 of 38d083008c.a1.
        IndexDescriptorRules idxRules = D.IndexDescriptor;
        TableDefinition master = db.Table("Master")!;
        Assert.Single(master.LogicalIndexes);
        Assert.Equal("Code", master.LogicalIndexes[0].Name);
        Assert.NotEqual(idxRules.PrimaryKeyType, master.LogicalIndexes[0].IndexType);
        PhysicalIndex masterPi = master.PhysicalOf(master.LogicalIndexes[0])!;
        Assert.True(masterPi.Unique(idxRules));
        Assert.False(masterPi.IgnoreNulls(idxRules));
        Assert.False(masterPi.Required(idxRules));
        Assert.Single(masterPi.Columns);
        Assert.True(masterPi.Columns[0].Ascending);

        TableDefinition masterPk = db.Table("MasterPk")!;
        Assert.Single(masterPk.LogicalIndexes);
        Assert.Equal("PK_MasterPk", masterPk.LogicalIndexes[0].Name);
        Assert.Equal(idxRules.PrimaryKeyType, masterPk.LogicalIndexes[0].IndexType);
        PhysicalIndex masterPkPi = masterPk.PhysicalOf(masterPk.LogicalIndexes[0])!;
        Assert.True(masterPkPi.Unique(idxRules));
        Assert.False(masterPkPi.IgnoreNulls(idxRules));
        Assert.True(masterPkPi.Required(idxRules));
        Assert.Single(masterPkPi.Columns);
        Assert.True(masterPkPi.Columns[0].Ascending);

        TableDefinition masterIgn = db.Table("MasterIgn")!;
        Assert.Single(masterIgn.LogicalIndexes);
        Assert.Equal("Code", masterIgn.LogicalIndexes[0].Name);
        Assert.NotEqual(idxRules.PrimaryKeyType, masterIgn.LogicalIndexes[0].IndexType);
        PhysicalIndex masterIgnPi = masterIgn.PhysicalOf(masterIgn.LogicalIndexes[0])!;
        Assert.True(masterIgnPi.Unique(idxRules));
        Assert.True(masterIgnPi.IgnoreNulls(idxRules));
        Assert.False(masterIgnPi.Required(idxRules));
        Assert.Single(masterIgnPi.Columns);
        Assert.True(masterIgnPi.Columns[0].Ascending);

        string[] expectedJoShares = ["4SI.JO", "NED.JO", "ZZD.JO"];
        string[] expectedBank = ["Bank1"];
        string[] expectedNed = ["NED.JO", "ned.us"];
        string[] expectedNotJo = ["Bank1", "ned.us"];
        string[] expectedEmpty = [];

        foreach (string table in new[] { "Master", "MasterPk", "MasterIgn" })
        {
            foreach (ResultKind kind in new[] { ResultKind.Dynaset, ResultKind.Snapshot })
            {
                // Calls 60/65, 110/115, 140/145 (MDB) and 205/210, 255/260, 285/290 (ACCDB):
                Assert.Equal(
                    expectedJoShares,
                    ReadStrings(db, $"SELECT Code FROM {table} WHERE Code LIKE '*.JO' AND Include='Y' AND Type='Share' ORDER BY Code ASC", kind));

                // Calls 70/75, 120, 150 (MDB) and 215/220, 265, 295 (ACCDB):
                Assert.Equal(
                    expectedBank,
                    ReadStrings(db, $"SELECT Code FROM {table} WHERE Code LIKE '*bank*' ORDER BY Code ASC", kind));

                // Calls 80/85, 125, 155 (MDB) and 225/230, 270, 300 (ACCDB):
                Assert.Equal(
                    expectedNed,
                    ReadStrings(db, $"SELECT Code FROM {table} WHERE Code LIKE 'NED*' ORDER BY Code ASC", kind));

                // Calls 90/95, 130, 160 (MDB) and 235/240, 275, 305 (ACCDB): NULL rows excluded on Master and MasterIgn.
                Assert.Equal(
                    expectedNotJo,
                    ReadStrings(db, $"SELECT Code FROM {table} WHERE Code NOT LIKE '*.JO' ORDER BY Code ASC", kind));

                // Calls 100/105, 135, 165 (MDB) and 245/250, 280, 310 (ACCDB): 0 rows, no ORDER BY.
                Assert.Equal(
                    expectedEmpty,
                    ReadStrings(db, $"SELECT Code FROM {table} WHERE Code LIKE 'NOPE*'", kind));
            }
        }
    }

    [Fact]
    public void YahooFinance_master_like_queries_succeed_on_jet4_mdb()
    {
        // Defect 4 exact queries on Jet 4 MDB schema matching Master (ascending unique non-PK IgnoreNulls=False Code index).
        using WritableSqlFixture db = CreateDatabase(jet4Mdb: true);
        SeedR92Tables(db);
        Assert.True(ActionExecutor.Execute("INSERT INTO Master VALUES ('TEXT.US', 'Y', 'Share', 'Text Corp')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Master VALUES ('MYtext1', 'Y', 'Share', 'My Text')", db, DbFailOnError).Succeeded);

        string jseSharesSql = "Select Code From Master Where Code Like '*.JO' AND Include='Y' AND Type='Share' Order By Code Asc";
        Assert.Equal(["4SI.JO", "NED.JO", "ZZD.JO"], ReadStrings(db, jseSharesSql, ResultKind.Dynaset));
        Assert.Equal(["4SI.JO", "NED.JO", "ZZD.JO"], ReadStrings(db, jseSharesSql, ResultKind.Snapshot));

        string searchSql = "Select Code From Master Where Code Like '*text*' Order By Code Asc";
        Assert.Equal(["MYtext1", "TEXT.US"], ReadStrings(db, searchSql, ResultKind.Dynaset));
        Assert.Equal(["MYtext1", "TEXT.US"], ReadStrings(db, searchSql, ResultKind.Snapshot));
    }

    [Theory]
    [InlineData(true)]  // Jet 4 MDB (64)
    [InlineData(false)] // ACCDB (128)
    public void Unrecorded_unique_indexed_like_neighbours_refuse_at_sql_bind_time(bool jet4Mdb)
    {
        using WritableSqlFixture db = CreateDatabase(jet4Mdb);
        SeedR92Tables(db);

        // Create unrecorded neighbour tables: compound unique, indexed Memo, descending unique, non-unique IgnoreNulls.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TCmp (Code TEXT(20), Sub TEXT(10))", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TCmp ON TCmp (Code, Sub)", db, DbFailOnError).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TMemo (ID LONG CONSTRAINT PK_TMemo PRIMARY KEY, Code MEMO)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TMemo ON TMemo (Code)", db, DbFailOnError).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TDescU (Code TEXT(20))", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TDescU ON TDescU (Code DESC)", db, DbFailOnError).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TNonUniqIgn (Code TEXT(20))", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_TNonUniqIgn ON TNonUniqIgn (Code) WITH IGNORE NULL", db, DbFailOnError).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TDisallow (Code TEXT(20))", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TDisallow ON TDisallow (Code) WITH DISALLOW NULL", db, DbFailOnError).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TMultiU (Code TEXT(20))", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TMultiU1 ON TMultiU (Code)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TMultiU2 ON TMultiU (Code) WITH IGNORE NULL", db, DbFailOnError).Succeeded);

        // Unrecorded index shapes refuse with NotModelled.IndexedLike; single-column ascending non-unique IgnoreNulls (TNonUniqIgn)
        // is now admitted (r-q107 4d1cb69a5a.a1 calls 134..174, 385..389, 540..552).
        AssertBindNotModelled(db, "SELECT Code FROM TCmp WHERE Code LIKE '*.JO'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM TMemo WHERE Code LIKE '*.JO'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM TDescU WHERE Code LIKE '*.JO'", "NotModelled.IndexedLike");
        Assert.Equal([], ReadStrings(db, "SELECT Code FROM TNonUniqIgn WHERE Code LIKE '*.JO'", ResultKind.Snapshot));
        AssertBindNotModelled(db, "SELECT Code FROM TDisallow WHERE Code LIKE '*.JO'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM TMultiU WHERE Code LIKE '*.JO'", "NotModelled.IndexedLike");

        // Unrecorded pattern/operator forms on Master (ascending unique Text index) refuse with NotModelled.IndexedLike.
        // Non-ASCII prefix ('é*'), NOT (Code LIKE 'NED*'), column pattern (Code LIKE Name), and prefix ALIKE ('NED%')
        // are now admitted (r-q107 4d1cb69a5a.a1 calls 58, 74, 78, 86).
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE '*'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE ''", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE 'NED.JO'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE 'a?'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE 'a*b'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE '[a-c]*'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE '*a?b*'", "NotModelled.IndexedLike");
        Assert.Equal([], ReadStrings(db, "SELECT Code FROM Master WHERE Code LIKE '\u00E9*'", ResultKind.Snapshot));
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE '*\u00E9*'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code NOT LIKE 'NED*'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code NOT LIKE '*bank*'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code NOT LIKE '*'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code NOT LIKE 'NED.JO'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code NOT LIKE 'a?'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code NOT LIKE '*?'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code NOT LIKE '*[a-z]'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code NOT LIKE '*\u00E9'", "NotModelled.IndexedLike");
        using (BoundSelect? notPrefixPlan = BoundSelect.Prepare("SELECT Code FROM Master WHERE NOT (Code LIKE 'NED*')", db, out SqlFailure? notPrefixFail))
        {
            Assert.Null(notPrefixFail);
            Assert.NotNull(notPrefixPlan);
        }
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE NOT (Code LIKE '*.JO')", "NotModelled.IndexedLike");
        using (BoundSelect? colPatPlan = BoundSelect.Prepare("SELECT Code FROM Master WHERE Code LIKE Name", db, out SqlFailure? colPatFail))
        {
            Assert.Null(colPatFail);
            Assert.NotNull(colPatPlan);
        }
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE '*' & '.JO'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE '**.JO'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code NOT LIKE '**.JO'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code ALIKE '%.JO'", "NotModelled.IndexedLike");
        using (BoundSelect? alikePrefixPlan = BoundSelect.Prepare("SELECT Code FROM Master WHERE Code ALIKE 'NED%'", db, out SqlFailure? alikePrefixFail))
        {
            Assert.Null(alikePrefixFail);
            Assert.NotNull(alikePrefixPlan);
        }
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE 'a *'", "NotModelled.IndexedLike");
        AssertBindNotModelled(db, "SELECT Code FROM Master WHERE Code LIKE 'a-b*'", "NotModelled.IndexedLike");
    }
}
