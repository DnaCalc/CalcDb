using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 104 Track 1 SQL binder regression tests (<c>W-07</c>, <c>I-06</c>, <c>II-11 §28</c>, <c>R-CAT-1</c>,
/// <c>BUG-CRB-037</c>, <c>BUG-CRB-033</c>):
/// <list type="bullet">
/// <item><see cref="DdlBinder"/> <c>CREATE TABLE</c> and <see cref="ActionBinder"/> <c>SELECT ... INTO</c> enforce
/// <c>TablesContainer</c> <c>3010</c> collisions against existing saved <c>QueryDef</c> names before column errors
/// (<c>3380</c>) or source table binding (<c>3078</c>).</item>
/// <item><see cref="WritableSqlFixture"/> refreshes <see cref="QueryCatalog.Read"/> with the active transaction
/// overlay.</item>
/// </list>
/// </summary>
public sealed class Wave104SqlTablesContainerCollisionTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static WritableSqlFixture CreateFixtureWithTableAndQuery()
    {
        ulong createdBits = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 0));
        byte[] image = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, createdBits),
            D);
        var db = new WritableSqlFixture(image);
        ulong ts = SchemaWriter.DateBits(new DateTime(2026, 12, 16, 12, 0, 1));
        db.DateBitsProvider = () => ts;

        ActionOutcome createT1 = ActionExecutor.Execute("CREATE TABLE T1 (ID LONG, V LONG)", db, options: 128);
        Assert.True(createT1.Succeeded, $"{createT1.Failure}");

        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile("SELECT ID, V FROM T1;");
        Assert.True(compiled.Succeeded, $"{compiled.Failure}");
        SchemaWriter writer = db.OpenSchemaWriter(out string? wFail)!;
        Assert.Null(wFail);
        SchemaOutcome qd = writer.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest("Q1", compiled.Family, compiled.Rows!),
            ts,
            ts,
            out _);
        Assert.True(qd.Succeeded, $"{qd.Refused} {qd.Accepted}");
        Assert.Equal(MutationOpen.None, db.Workspace.FlushDeferredCatalogCommit(db.Cache).Open);
        db.OnSchemaPublished(qd.ExtentPages);
        return db;
    }

    [Fact]
    public void CreateTable_against_existing_QueryDef_fails_3010_at_bind_before_3380_duplicate_column()
    {
        using WritableSqlFixture db = CreateFixtureWithTableAndQuery();

        // Exact-case QueryDef collision -> 3010 at bind time.
        BoundDdl? exact = DdlBinder.Prepare("CREATE TABLE Q1 (ID LONG)", db, out SqlFailure? exactFail);
        Assert.Null(exact);
        Assert.NotNull(exactFail);
        Assert.Equal(SqlPhase.Bind, exactFail!.Phase);
        Assert.False(exactFail.IsNotModelled);
        Assert.Equal(3010, exactFail.Number);
        Assert.Equal("Table 'Q1' already exists.", exactFail.Message);

        // Case-insensitive QueryDef collision with duplicate columns -> 3010 wins BEFORE 3380.
        BoundDdl? caseAndDupCol = DdlBinder.Prepare("CREATE TABLE q1 (A LONG, A LONG)", db, out SqlFailure? caseFail);
        Assert.Null(caseAndDupCol);
        Assert.NotNull(caseFail);
        Assert.Equal(SqlPhase.Bind, caseFail!.Phase);
        Assert.False(caseFail.IsNotModelled);
        Assert.Equal(3010, caseFail.Number);
        Assert.Equal("Table 'q1' already exists.", caseFail.Message);

        // End-to-end Execute also returns 3010 cleanly with 0 bytes modified.
        byte[] before = db.Image.Snapshot();
        ActionOutcome exec = ActionExecutor.Execute("CREATE TABLE q1 (A LONG, A LONG)", db, options: 128);
        Assert.False(exec.Succeeded);
        Assert.Equal(3010, exec.Failure?.Number);
        Assert.Equal("Table 'q1' already exists.", exec.Failure?.Message);
        Assert.Equal(before, db.Image.Snapshot());
    }

    [Fact]
    public void SelectInto_MakeTable_against_existing_QueryDef_fails_3010_at_bind_before_source_scan()
    {
        using WritableSqlFixture db = CreateFixtureWithTableAndQuery();

        // Exact-case QueryDef target -> 3010 at bind time (not NotModelled.MakeTableTargetIsQuery).
        using BoundAction? exact = BoundAction.Prepare("SELECT ID, V INTO Q1 FROM T1", db, out SqlFailure? exactFail);
        Assert.Null(exact);
        Assert.NotNull(exactFail);
        Assert.Equal(SqlPhase.Bind, exactFail!.Phase);
        Assert.False(exactFail.IsNotModelled);
        Assert.Equal(3010, exactFail.Number);
        Assert.Equal("Table 'Q1' already exists.", exactFail.Message);

        // Case-insensitive QueryDef target with missing source table -> 3010 wins BEFORE 3078 missing source.
        using BoundAction? missingSrc = BoundAction.Prepare("SELECT ID INTO q1 FROM NoSuchTable", db, out SqlFailure? missingSrcFail);
        Assert.Null(missingSrc);
        Assert.NotNull(missingSrcFail);
        Assert.Equal(SqlPhase.Bind, missingSrcFail!.Phase);
        Assert.False(missingSrcFail.IsNotModelled);
        Assert.Equal(3010, missingSrcFail.Number);
        Assert.Equal("Table 'q1' already exists.", missingSrcFail.Message);

        // End-to-end Execute returns 3010 cleanly with 0 bytes modified.
        byte[] before = db.Image.Snapshot();
        ActionOutcome exec = ActionExecutor.Execute("SELECT ID INTO Q1 FROM T1", db, options: 128);
        Assert.False(exec.Succeeded);
        Assert.Equal(3010, exec.Failure?.Number);
        Assert.Equal("Table 'Q1' already exists.", exec.Failure?.Message);
        Assert.Equal(before, db.Image.Snapshot());
    }

    [Fact]
    public void Overlay_QueryCatalog_refresh_hides_deleted_QueryDef_inside_BeginTrans_and_restores_on_Rollback()
    {
        using WritableSqlFixture db = CreateFixtureWithTableAndQuery();

        Assert.NotNull(db.SavedQuery("Q1"));
        Assert.Null(db.Workspace.BeginTrans(out MutationOpen open, out _));
        Assert.Equal(MutationOpen.None, open);

        SchemaOutcome del = db.OpenSchemaWriter(out _)!.DeleteQueryDef(db.Workspace, "Q1", out _);
        Assert.True(del.Succeeded, $"{del.Refused} {del.Accepted}");
        db.OnSchemaPublished(del.ExtentPages);

        Assert.Null(db.SavedQuery("Q1"));
        Assert.False(db.IsQuery("Q1"));

        Assert.True(db.Workspace.Rollback().Succeeded);
        db.OnSchemaPublished(db.PageCount);

        Assert.NotNull(db.SavedQuery("Q1"));
        Assert.True(db.IsQuery("Q1"));
    }

    private sealed class UnreadableQueryCatalogWrapper(ISqlDatabase inner) : ISqlDatabase
    {
        public ExpressionContext Context => inner.Context;
        public ExpressionHostContext? HostContext => inner.HostContext;
        public TableDefinition? Table(string name) => inner.Table(name);
        public bool IsQuery(string name) => true; // Simulates ComSqlDatabase.IsQuery when host.Queries is null.
        public CalcDb.Isam.RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public CalcDb.Isam.IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
        public bool IsSystemTable(string name, TableDefinition table) => inner.IsSystemTable(name, table);
        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);
    }

    [Fact]
    public void Unreadable_query_catalog_surfaces_NotModelled_instead_of_false_3010_and_lone_surrogate_does_not_throw()
    {
        using WritableSqlFixture db = CreateFixtureWithTableAndQuery();
        var brokenQueries = new UnreadableQueryCatalogWrapper(db);

        // B1: When IsQuery returns true for every name (host.Queries == null), CREATE TABLE / SELECT INTO MUST NOT emit false 3010.
        BoundDdl? ct = DdlBinder.Prepare("CREATE TABLE BrandNewTbl (ID LONG)", brokenQueries, out SqlFailure? ctFail);
        Assert.Null(ct);
        Assert.NotNull(ctFail);
        Assert.True(ctFail!.IsNotModelled);
        Assert.Equal("NotModelled.UnreadableQueryCatalog", ctFail.NotModelled);

        using BoundAction? mt = BoundAction.Prepare("SELECT ID INTO BrandNewTbl FROM T1", brokenQueries, out SqlFailure? mtFail);
        Assert.Null(mt);
        Assert.NotNull(mtFail);
        Assert.True(mtFail!.IsNotModelled);
        Assert.Equal("NotModelled.UnreadableQueryCatalog", mtFail.NotModelled);

        // M5: Trailing-space QueryDef collision ("Q1 ") fails 3010, and lone surrogate never throws ArgumentException.
        BoundDdl? trailingCt = DdlBinder.Prepare("CREATE TABLE [Q1 ] (ID LONG)", db, out SqlFailure? trailingFail);
        Assert.Null(trailingCt);
        Assert.Equal(3010, trailingFail?.Number);

        Assert.Equal("T\uD800X", DdlBinder.NameKey("T\uD800X"));
    }
}
