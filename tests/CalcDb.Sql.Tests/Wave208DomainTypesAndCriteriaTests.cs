using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 208 Track 1 <c>P1.2 EXPR-DOMAIN</c> matrix tests strictly matching the sealed ACE 16 record
/// <c>evidence/r-access-udf-context/domain-functions-complex-and-types-accdb/b2-domain-complex-types.a1.json</c>
/// against frozen fixture <c>r-access-udf-domain-types.accdb</c> (<c>b999a08a...</c>) across both standalone
/// DAO (<c>ansi92Like: false</c>) and standalone ADO (<c>ansi92Like: true</c>) lanes:
/// <list type="bullet">
/// <item>Complex criteria: embedded apostrophe (<c>O''Brien</c>), <c>LIKE</c> (<c>*</c> in DAO vs <c>%</c> in ADO),
/// <c>#date#</c> range, <c>OR</c> + nested parentheses, <c>DCount('*')</c> vs <c>DCount(col)</c>, all-Null group,
/// unmatched criteria, empty table <c>TEmpty</c>.</item>
/// <item><c>DomainMinAllEmptyString</c>: <c>DMin</c>/<c>DMax</c> over all-<c>""</c> rows return <c>VT_NULL</c>;
/// <c>DLookup</c> returns <c>VT_BSTR ""</c>.</item>
/// <item><c>DomainStatCurrencyDecimal</c>: <c>Currency</c> and <c>Decimal</c> across <c>DSum</c>/<c>DAvg</c>/
/// <c>DMin</c>/<c>DMax</c>/<c>DStDev</c>/<c>DVar</c> (<c>VT_R8</c> for Sum/Avg/StDev/Var, <c>VT_BSTR</c> for
/// Min/Max); unprobed <c>DStDevP</c>/<c>DVarP</c> stay honestly refused.</item>
/// <item><c>DomainMemoAggregate</c>: <c>DLookup</c>/<c>DCount</c> succeed; <c>DMin</c>/<c>DMax</c> fail ACE
/// <c>3115</c> (<c>"Cannot have Memo, OLE, or Hyperlink Object fields in aggregate argument (M)."</c>).</item>
/// <item><c>DomainGuidAggregate</c>: <c>DLookup</c>/<c>DMin</c>/<c>DMax</c>/<c>DCount</c>/<c>DFirst</c>/<c>DLast</c>
/// on <c>GUID</c> returning bare braced <c>"{...}"</c> BSTR in standalone DAO/ADO.</item>
/// <item><c>DomainExtendedDateTimeAggregate</c>: <c>DLookup</c>/<c>DMin</c>/<c>DMax</c>/<c>DCount</c>/<c>DFirst</c>/
/// <c>DLast</c> on <c>DATETIME2</c> ranked chronologically and projected as US <c>"MM/dd/yyyy HH:mm:ss.fffffff"</c> BSTR.</item>
/// <item>Saved-query domain source <c>QDomainSrc</c> across <c>DCount</c>, <c>DSum</c>, <c>DLookup</c>, <c>DMin</c>,
/// <c>DMax</c> (including <c>Cur</c>, <c>Dt2</c>, <c>Gid</c>, and Memo <c>3115</c>).</item>
/// </list>
/// </summary>
public sealed class Wave208DomainTypesAndCriteriaTests
{
    private const string DomainTypesFixtureSha = "b999a08a5bcbc40cb9800730df0b3f72d6135ce908c4db9dc8c2d203d3ddcab4";

    [Theory]
    [InlineData(false)] // Standalone DAO (LIKE '*' matches 2, '%' matches 0)
    [InlineData(true)]  // Standalone ADO (LIKE '*' matches 0, '%' matches 2)
    public void Complex_criteria_null_empty_and_all_empty_string_match_b2_domain_complex_types(bool ansi92Like)
    {
        var db = new DomainTypesFixture(DomainTypesFixtureSha);
        const string sql =
            "SELECT " +
            "DLookup('ID','TDom','Name=''O''''Brien''') AS C1, " +
            "DCount('*','TDom','Name LIKE ''O*''') AS C2, " +
            "DCount('*','TDom','Name LIKE ''O%''') AS C3, " +
            "DCount('*','TDom','Dt>=#2025-06-01# AND Dt<=#2025-12-31#') AS C4, " +
            "DCount('*','TDom','(G=''grp1'' AND N>15) OR (G=''grp3'' AND (N=40 OR N IS NULL))') AS C5, " +
            "DCount('*','TDom','G=''grp1''') AS C6, " +
            "DCount('N','TDom','G=''grp1''') AS C7, " +
            "DCount('*','TDom','G=''grp2''') AS C8, " +
            "DCount('N','TDom','G=''grp2''') AS C9, " +
            "DSum('N','TDom','G=''grp2''') AS C10, " +
            "DAvg('N','TDom','G=''grp2''') AS C11, " +
            "DMin('N','TDom','G=''grp2''') AS C12, " +
            "DStDev('N','TDom','G=''grp2''') AS C13, " +
            "DVar('N','TDom','G=''grp2''') AS C14, " +
            "DCount('*','TDom','G=''grp_none''') AS C15, " +
            "DSum('N','TDom','G=''grp_none''') AS C16, " +
            "DLookup('N','TDom','G=''grp_none''') AS C17, " +
            "DCount('*','TEmpty') AS C18, " +
            "DMin('EmptyStr','TDom') AS C19, " +
            "DMax('EmptyStr','TDom') AS C20, " +
            "DLookup('EmptyStr','TDom','ID=1') AS C21 " +
            "FROM TDom WHERE ID = 1";

        using BoundSelect plan = Prepare(db, sql, ansi92Like);
        using SelectCursor cur = OpenSnapshot(db, plan);
        Assert.False(cur.Eof);

        AssertText(cur, 0, "1");
        AssertInt32(cur, 1, ansi92Like ? 0 : 2);
        AssertInt32(cur, 2, ansi92Like ? 2 : 0);
        AssertInt32(cur, 3, 2);
        AssertInt32(cur, 4, 2);
        AssertInt32(cur, 5, 3);
        AssertInt32(cur, 6, 2);
        AssertInt32(cur, 7, 1);
        AssertInt32(cur, 8, 0);
        AssertNull(cur, 9);
        AssertNull(cur, 10);
        AssertNull(cur, 11);
        AssertNull(cur, 12);
        AssertNull(cur, 13);
        AssertInt32(cur, 14, 0);
        AssertNull(cur, 15);
        AssertNull(cur, 16);
        AssertInt32(cur, 17, 0);
        // DomainMinAllEmptyString + DMax all-empty-string: VT_NULL; DLookup returns VT_BSTR "".
        AssertNull(cur, 18);
        AssertNull(cur, 19);
        AssertText(cur, 20, "");
    }

    [Theory]
    [InlineData("Cur", false)]
    [InlineData("Cur", true)]
    [InlineData("DecV", false)]
    [InlineData("DecV", true)]
    public void Currency_and_Decimal_domain_stats_match_b2_domain_complex_types(string col, bool ansi92Like)
    {
        var db = new DomainTypesFixture(DomainTypesFixtureSha);
        string sql =
            $"SELECT DSum('{col}','TDom') AS S, DAvg('{col}','TDom') AS A, DMin('{col}','TDom') AS Mi, " +
            $"DMax('{col}','TDom') AS Ma, DStDev('{col}','TDom') AS Sd, DVar('{col}','TDom') AS Va FROM TDom WHERE ID = 1";

        using BoundSelect plan = Prepare(db, sql, ansi92Like);
        using SelectCursor cur = OpenSnapshot(db, plan);
        Assert.False(cur.Eof);

        AssertDouble(cur, 0, 101.5);
        AssertDouble(cur, 1, 25.375);
        AssertText(cur, 2, "10.25");
        AssertText(cur, 3, "40");
        AssertDouble(cur, 4, 12.784267675545596);
        AssertDouble(cur, 5, 163.4375);

        // Sealed in r-q129-expr-funcs/domain-functions-core-{accdb,mdb} (ty_DStDevP_CCur, ty_DVarP_CCur, dec_DStDevP_*, dec_DVarP_*):
        // DStDevP / DVarP over Currency and Decimal return population Double statistics.
        using (BoundSelect pPop = Prepare(db, $"SELECT DStDevP('{col}','TDom') AS Sdp, DVarP('{col}','TDom') AS Vp FROM TDom WHERE ID = 1", ansi92Like))
        using (SelectCursor cPop = OpenSnapshot(db, pPop))
        {
            AssertDouble(cPop, 0, Math.Sqrt(163.4375 * 3.0 / 4.0));
            AssertDouble(cPop, 1, 163.4375 * 3.0 / 4.0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Memo_domain_functions_admit_DLookup_DCount_and_fail_3115_on_DMin_DMax(bool ansi92Like)
    {
        var db = new DomainTypesFixture(DomainTypesFixtureSha);

        using (BoundSelect p1 = Prepare(db, "SELECT DLookup('M','TDom','ID=1') AS R FROM TDom WHERE ID = 1", ansi92Like))
        using (SelectCursor c1 = OpenSnapshot(db, p1))
        {
            AssertText(c1, 0, "zeta memo");
        }

        using (BoundSelect p4 = Prepare(db, "SELECT DCount('M','TDom') AS R FROM TDom WHERE ID = 1", ansi92Like))
        using (SelectCursor c4 = OpenSnapshot(db, p4))
        {
            AssertInt32(c4, 0, 4);
        }

        AssertOpenAce(
            db,
            "SELECT DMin('M','TDom') AS R FROM TDom WHERE ID = 1",
            3115,
            "Cannot have Memo, OLE, or Hyperlink Object fields in aggregate argument (M).",
            ansi92Like);

        AssertOpenAce(
            db,
            "SELECT DMax('M','TDom') AS R FROM TDom WHERE ID = 1",
            3115,
            "Cannot have Memo, OLE, or Hyperlink Object fields in aggregate argument (M).",
            ansi92Like);

        // Unprobed DSum over Memo stays honestly refused.
        AssertOpenNotModelled(db, "SELECT DSum('M','TDom') AS R FROM TDom WHERE ID = 1", "NotModelled.DomainMemoAggregate", ansi92Like);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Guid_domain_functions_return_bare_braced_BSTR_matching_b2_domain_complex_types(bool ansi92Like)
    {
        var db = new DomainTypesFixture(DomainTypesFixtureSha);

        AssertSingleText(db, "SELECT DLookup('Gid','TDom','ID=1') AS R FROM TDom WHERE ID = 1", "{11111111-1111-1111-1111-111111111111}", ansi92Like);
        AssertSingleText(db, "SELECT DMin('Gid','TDom') AS R FROM TDom WHERE ID = 1", "{00000001-0000-0000-0000-000000000001}", ansi92Like);
        AssertSingleText(db, "SELECT DMax('Gid','TDom') AS R FROM TDom WHERE ID = 1", "{33333333-3333-3333-3333-333333333333}", ansi92Like);
        AssertSingleInt32(db, "SELECT DCount('Gid','TDom') AS R FROM TDom WHERE ID = 1", 4, ansi92Like);
        AssertSingleText(db, "SELECT DFirst('Gid','TDom') AS R FROM TDom WHERE ID = 1", "{11111111-1111-1111-1111-111111111111}", ansi92Like);
        AssertSingleText(db, "SELECT DLast('Gid','TDom') AS R FROM TDom WHERE ID = 1", "{33333333-3333-3333-3333-333333333333}", ansi92Like);

        // Null GUID row returns VT_NULL.
        using (BoundSelect pNull = Prepare(db, "SELECT DLookup('Gid','TDom','ID=4') AS R FROM TDom WHERE ID = 1", ansi92Like))
        using (SelectCursor cNull = OpenSnapshot(db, pNull))
        {
            AssertNull(cNull, 0);
        }

        // Arithmetic/stat aggregates over GUID stay honestly refused.
        AssertOpenNotModelled(db, "SELECT DSum('Gid','TDom') AS R FROM TDom WHERE ID = 1", "NotModelled.DomainGuidAggregate", ansi92Like);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DateTime2_domain_functions_rank_chronologically_and_format_US_BSTR_matching_b2_domain_complex_types(bool ansi92Like)
    {
        var db = new DomainTypesFixture(DomainTypesFixtureSha);

        AssertSingleText(db, "SELECT DLookup('Dt2','TDom','ID=1') AS R FROM TDom WHERE ID = 1", "01/15/2025 10:20:30.1234567", ansi92Like);
        AssertSingleText(db, "SELECT DMin('Dt2','TDom') AS R FROM TDom WHERE ID = 1", "01/15/2025 10:20:30.1234567", ansi92Like);
        // Chronological max is 2026-03-01 (even though US string "12/31/2025" > "03/01/2026" lexicographically!).
        AssertSingleText(db, "SELECT DMax('Dt2','TDom') AS R FROM TDom WHERE ID = 1", "03/01/2026 08:15:00.5000000", ansi92Like);
        AssertSingleInt32(db, "SELECT DCount('Dt2','TDom') AS R FROM TDom WHERE ID = 1", 4, ansi92Like);
        AssertSingleText(db, "SELECT DFirst('Dt2','TDom') AS R FROM TDom WHERE ID = 1", "01/15/2025 10:20:30.1234567", ansi92Like);
        AssertSingleText(db, "SELECT DLast('Dt2','TDom') AS R FROM TDom WHERE ID = 1", "03/01/2026 08:15:00.5000000", ansi92Like);

        // ExtendedDateTimeTag continues to propagate through DMin/DMax for Year(...).
        using (BoundSelect pYr = Prepare(db, "SELECT Year(DMin('Dt2','TDom')) AS YMin, Year(DMax('Dt2','TDom')) AS YMax FROM TDom WHERE ID = 1", ansi92Like))
        using (SelectCursor cYr = OpenSnapshot(db, pYr))
        {
            AssertInt16(cYr, 0, 2025);
            AssertInt16(cYr, 1, 2026);
        }

        // Unprobed arithmetic/stat aggregates on DATETIME2 stay honestly refused.
        AssertOpenNotModelled(db, "SELECT DSum('Dt2','TDom') AS R FROM TDom WHERE ID = 1", "NotModelled.DomainExtendedDateTimeAggregate", ansi92Like);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Saved_query_domain_source_QDomainSrc_matches_b2_domain_complex_types(bool ansi92Like)
    {
        var db = new DomainTypesFixture(DomainTypesFixtureSha);
        const string sql1 =
            "SELECT DCount('*','QDomainSrc') AS Q1, DSum('N','QDomainSrc') AS Q2, " +
            "DLookup('Name','QDomainSrc','ID=1') AS Q3, DMin('Cur','QDomainSrc') AS Q4 FROM TDom WHERE ID = 1";

        using (BoundSelect p1 = Prepare(db, sql1, ansi92Like))
        using (SelectCursor c1 = OpenSnapshot(db, p1))
        {
            AssertInt32(c1, 0, 3);
            AssertDouble(c1, 1, 30.0);
            AssertText(c1, 2, "O'Brien");
            AssertText(c1, 3, "10.25");
        }

        AssertSingleText(db, "SELECT DMax('Dt2','QDomainSrc') AS Q5 FROM TDom WHERE ID = 1", "12/31/2025 23:59:59.9999999", ansi92Like);
        AssertOpenAce(
            db,
            "SELECT DMin('M','QDomainSrc') AS QM FROM TDom WHERE ID = 1",
            3115,
            "Cannot have Memo, OLE, or Hyperlink Object fields in aggregate argument (M).",
            ansi92Like);

        // Gate 4 regression (F4): saved-query domain sources match table-backed domain truthiness (criteria 'True')
        // and unbound mixed-type expressions (IIf(N > 0, N, 'x')) without premature DAO Field.Type projection.
        AssertSingleInt32(db, "SELECT DCount('*','QDomainSrc','True') AS QT FROM TDom WHERE ID = 1", 3, ansi92Like);
        using (BoundSelect p = Prepare(db, "SELECT DSum(\"IIf(N > 0, N, 'x')\",'QDomainSrc','N > 0') AS QM2 FROM TDom WHERE ID = 1", ansi92Like))
        using (SelectCursor c = OpenSnapshot(db, p))
        {
            Assert.Equal(MoveOutcome.Moved, c.MoveFirst());
            AssertDouble(c, 0, 30.0);
        }
    }

    // -------------------------------------------------------------------------
    // Fixture & helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Wraps <see cref="SqlFixture"/> with real <see cref="QueryCatalog"/> saved-query SQL resolution so
    /// saved-query domain sources (<c>QDomainSrc</c>) decode straight from the frozen ACE 16 <c>MSysQueries</c> rows.
    /// </summary>
    private sealed class DomainTypesFixture : ISqlDatabase
    {
        private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
        private readonly SqlFixture _inner;
        private readonly Dictionary<string, string> _savedQueries = new(StringComparer.OrdinalIgnoreCase);

        public DomainTypesFixture(string sha256)
        {
            _inner = new SqlFixture(sha256);
            byte[] file = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(sha256);
            var image = new ImagePageSource(file, D.PageSize);
            var cache = new PageCache(image, 1, D.PageSize, 256);
            CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, image.PageCount, out CatalogFailure? bootErr)!;
            Assert.Null(bootErr);
            QueryCatalog? qcat = QueryCatalog.Read(cache, D, catalog, image.PageCount, out string? qErr);
            Assert.Null(qErr);
            Assert.NotNull(qcat);
            foreach (SavedQuery q in qcat!.Queries)
            {
                if (q.Family == QueryFamily.Select && QuerySql.Render(q).Text is { } sql)
                {
                    _savedQueries[q.Name] = sql;
                }
            }
        }

        public ExpressionContext Context => _inner.Context;
        public TableDefinition? Table(string name) => _inner.Table(name);
        public bool IsQuery(string name) => _inner.IsQuery(name);
        public string? SavedSelectSql(string name) => _savedQueries.TryGetValue(name, out string? sql) ? sql : null;
        public bool IsSystemTable(string name, TableDefinition table) => _inner.IsSystemTable(name, table);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => _inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => _inner.OpenIndex(table, index, out failure);
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql, bool ansi92Like)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure, ansi92Like: ansi92Like);
        Assert.Null(failure);
        return plan!;
    }

    private static SelectCursor OpenSnapshot(ISqlDatabase db, BoundSelect plan)
    {
        SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? failure);
        Assert.Null(failure);
        return cursor!;
    }

    private static NativeVariant ReadVariant(SelectCursor cur, int ordinal)
    {
        Assert.True(cur.Read(ordinal, out NativeVariant v, out SqlFailure? f), f?.ToString());
        return v;
    }

    private static void AssertNull(SelectCursor cur, int ordinal) =>
        Assert.Equal((ushort)VarType.Null, ReadVariant(cur, ordinal).Vt);

    private static void AssertInt16(SelectCursor cur, int ordinal, short expected)
    {
        NativeVariant v = ReadVariant(cur, ordinal);
        Assert.Equal((ushort)VarType.I2, v.Vt);
        Assert.Equal(expected, (short)v.Int64);
    }

    private static void AssertInt32(SelectCursor cur, int ordinal, int expected)
    {
        NativeVariant v = ReadVariant(cur, ordinal);
        Assert.Equal((ushort)VarType.I4, v.Vt);
        Assert.Equal(expected, (int)v.Int64);
    }

    private static void AssertDouble(SelectCursor cur, int ordinal, double expected)
    {
        NativeVariant v = ReadVariant(cur, ordinal);
        Assert.Equal((ushort)VarType.R8, v.Vt);
        Assert.Equal(expected, v.Double, 12);
    }

    private static unsafe void AssertText(SelectCursor cur, int ordinal, string expected)
    {
        NativeVariant v = ReadVariant(cur, ordinal);
        Assert.Equal((ushort)VarType.Bstr, v.Vt);
        Assert.Equal(expected, new string(Bstrs.Chars(v.Pointer)));
    }

    private static void AssertSingleInt32(ISqlDatabase db, string sql, int expected, bool ansi92Like)
    {
        using BoundSelect p = Prepare(db, sql, ansi92Like);
        using SelectCursor c = OpenSnapshot(db, p);
        AssertInt32(c, 0, expected);
    }

    private static void AssertSingleText(ISqlDatabase db, string sql, string expected, bool ansi92Like)
    {
        using BoundSelect p = Prepare(db, sql, ansi92Like);
        using SelectCursor c = OpenSnapshot(db, p);
        AssertText(c, 0, expected);
    }

    private static void AssertOpenAce(ISqlDatabase db, string sql, int expectedNumber, string expectedMessage, bool ansi92Like)
    {
        using BoundSelect plan = Prepare(db, sql, ansi92Like);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? failure);
        Assert.Null(cur);
        Assert.NotNull(failure);
        Assert.Equal(expectedNumber, failure!.Number);
        Assert.Equal(expectedMessage, failure.Message);
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expectedNotModelled, bool ansi92Like)
    {
        using BoundSelect plan = Prepare(db, sql, ansi92Like);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? failure);
        Assert.Null(cur);
        Assert.NotNull(failure);
        Assert.Equal(expectedNotModelled, failure!.NotModelled);
    }
}
