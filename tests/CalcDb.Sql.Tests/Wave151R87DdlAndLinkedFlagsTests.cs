using System.Buffers.Binary;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 151 Track 2 (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>R-LINK-1</c>, <c>W-07/ddl-full-coverage</c>):
/// <list type="bullet">
/// <item>Kept-page replay of <c>evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb</c>
/// (<c>ce8b1c4425.a1</c>, <c>p0..p3</c>): multi-column <c>ALTER TABLE At ADD COLUMN X4 LONG, X5 LONG</c> (+1 on 0xE02),
/// <c>CREATE TABLE Cc9 (A LONG, B LONG, UNIQUE (A, B))</c> (<c>flags=0x81</c>, duplicate <c>(1, 1)</c> -&gt; 3022,
/// duplicate <c>(1, NULL)</c> &amp; <c>(NULL, NULL)</c> admitted with all 5 leaf entries &amp; <c>UniqueEntryCount=3</c>),
/// and multi-column <c>ALTER TABLE At DROP COLUMN X4, X5</c> (+1 on 0xE02) with <c>0</c>-finding
/// <see cref="NativeImageComparison"/>.</item>
/// <item>Kept-page replay of <c>evidence/r-q87-ready-gate/ddl-drop-index-populated-surrogate-and-text0-accdb</c>
/// (<c>9d43a9f66d.a1</c>, <c>p0..p3</c>): <c>DROP INDEX ix1 ON Dm</c> on a populated table,
/// <c>CREATE TABLE [T\uD800] (A LONG)</c> preserving raw UTF-16LE <c>540000d8</c> while colliding with
/// <c>[T\uD834\uDD1E]</c> under General Legacy zero-weight surrogates (<c>3010</c>, <c>ddl-name-and-size-limits</c> call 347),
/// and <c>CREATE TABLE Dt31 (K LONG, C TEXT(0))</c> (<c>Size=255</c>, <c>Text(510)</c>) with <c>0</c>-finding
/// <see cref="NativeImageComparison"/>.</item>
/// <item>Kept-page replay of <c>evidence/r-q87-ready-gate/ddl-text0-and-2col-desc-index-accdb-mdb</c>
/// (<c>087e46efe3.a1</c>, <c>mdb-p0..mdb-p4</c> &amp; <c>accdb-p0..accdb-p4</c>): <c>TEXT(0)</c> and 2-column mixed
/// <c>CREATE INDEX IX_Parent_Name_Born ON Parent (Name, Born DESC)</c> (+2 on 0xE02 across CreateIndex+Close,
/// byte-identical leaf keys) with <c>0</c>-finding <see cref="NativeImageComparison"/> on both Jet 4 MDB and ACCDB.</item>
/// <item><c>evidence/r-enc-link/create-linked</c> (<c>92c44b92f7.a1</c>), <c>evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb</c>,
/// and <c>evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages</c>: <c>SchemaWriter.CreateLinkedTable</c> writes
/// <c>0x00200000</c> without <c>dbAttachSavePWD</c> and <c>0x20200000</c> with <c>dbAttachSavePWD</c>; <c>RefreshLink</c>
/// writes <c>0x00200000</c>; <c>SetTableAttributes(0)</c> clears <c>0x00200000 -&gt; 0x00000000</c>.</item>
/// </list>
/// </summary>
public sealed class Wave151R87DdlAndLinkedFlagsTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";
    private const string REncLinkOutputSha = "71871f1208eafe91bc87a34e249585fe670567ff3718d44f829471df00e2e70e";

    [Fact]
    public void R_q87_ddl_multi_add_drop_col_and_2col_unique_accdb_matches_ace_p0_to_p3_with_zero_findings()
    {
        // evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb (ce8b1c4425.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q87-ready-gate", "ddl-multi-add-col-and-2col-unique-accdb");
        byte[] current = (byte[])snaps["p0"].Clone();

        // p0 -> p1: ALTER TABLE At ADD COLUMN X4 LONG, X5 LONG (+1 on page-0 0xE02 commit counter)
        using (var db1 = new WritableSqlFixture((byte[])current.Clone()))
        {
            uint commitBefore = ReadCommitCounter(current);
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p1"], "At");
            ActionOutcome r1 = ActionExecutor.Execute("ALTER TABLE At ADD COLUMN X4 LONG, X5 LONG", db1, DbFailOnError);
            Assert.True(r1.Succeeded, r1.Failure?.ToString());
            if (db1.Workspace.NeedsCloseCommit(db1.Cache))
            {
                Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            }
            current = db1.Image.Snapshot();

            Assert.Equal(commitBefore + 1, ReadCommitCounter(current));
            TableDefinition at1 = db1.Table("At")!;
            Assert.Equal(["ID", "X1", "X4", "X5"], at1.Columns.Select(c => c.Name).ToArray());
            AssertNativeImageMatched("r-q87 multi-add p1 (ADD COLUMN X4, X5)", snaps["p1"], current);
        }

        // p1 -> p1b: INSERT INTO At (ID, X1, X4, X5) VALUES (1, 10, 40, 50)
        using (var db1b = new WritableSqlFixture((byte[])current.Clone()))
        {
            ActionOutcome ins = ActionExecutor.Execute("INSERT INTO At (ID, X1, X4, X5) VALUES (1, 10, 40, 50)", db1b, DbFailOnError);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
            if (db1b.Workspace.NeedsCloseCommit(db1b.Cache))
            {
                Assert.Equal(MutationOpen.None, db1b.Workspace.PublishCloseCommit(db1b.Cache).Open);
            }
            current = db1b.Image.Snapshot();
            AssertNativeImageMatched("r-q87 multi-add p1b (INSERT At)", snaps["p1b"], current);
        }

        // p1b -> p2: CREATE TABLE Cc9 (A LONG, B LONG, UNIQUE (A, B))
        using (var db2 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2"], "Cc9");
            ActionOutcome r2 = ActionExecutor.Execute("CREATE TABLE Cc9 (A LONG, B LONG, UNIQUE (A, B))", db2, DbFailOnError);
            Assert.True(r2.Succeeded, r2.Failure?.ToString());
            if (db2.Workspace.NeedsCloseCommit(db2.Cache))
            {
                Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            }
            current = db2.Image.Snapshot();

            TableDefinition cc9 = db2.Table("Cc9")!;
            LogicalIndex uq = Assert.Single(cc9.LogicalIndexes);
            Assert.Matches("^Index_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", uq.Name);
            Assert.Equal((byte)0, uq.IndexType);
            PhysicalIndex phys = cc9.PhysicalOf(uq)!;
            Assert.Equal((byte)0x81, phys.Flags);
            Assert.Equal(2, phys.Columns.Count);
            AssertNativeImageMatched("r-q87 multi-add p2 (CREATE TABLE Cc9)", snaps["p2"], current);
        }

        // p2 -> p2b: duplicate (1, 1) -> 3022; duplicate (1, NULL) & (NULL, NULL) admitted; 5 entries, UniqueEntryCount=3
        using (var db2b = new WritableSqlFixture((byte[])current.Clone()))
        {
            Assert.True(ActionExecutor.Execute("INSERT INTO Cc9 (A, B) VALUES (1, 1)", db2b, DbFailOnError).Succeeded);
            ActionOutcome dup = ActionExecutor.Execute("INSERT INTO Cc9 (A, B) VALUES (1, 1)", db2b, DbFailOnError);
            Assert.False(dup.Succeeded);
            Assert.Equal(3022, dup.Failure?.Number);
            Assert.True(ActionExecutor.Execute("INSERT INTO Cc9 (A, B) VALUES (1, NULL)", db2b, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Cc9 (A, B) VALUES (1, NULL)", db2b, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Cc9 (A, B) VALUES (NULL, NULL)", db2b, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Cc9 (A, B) VALUES (NULL, NULL)", db2b, DbFailOnError).Succeeded);
            if (db2b.Workspace.NeedsCloseCommit(db2b.Cache))
            {
                Assert.Equal(MutationOpen.None, db2b.Workspace.PublishCloseCommit(db2b.Cache).Open);
            }
            current = db2b.Image.Snapshot();

            using (var reopened = new WritableSqlFixture((byte[])current.Clone()))
            {
                TableDefinition cc9After = reopened.Table("Cc9")!;
                Assert.Equal(5u, cc9After.RowCount);
                Assert.Equal(3u, cc9After.PhysicalIndexes[0].UniqueEntryCount);
            }
            AssertNativeImageMatched("r-q87 multi-add p2b (Cc9 rows + leaf + UniqueEntryCount=3)", snaps["p2b"], current);
        }

        // p2b -> p3: ALTER TABLE At DROP COLUMN X4, X5 (+1 on page-0 0xE02 commit counter)
        using (var db3 = new WritableSqlFixture((byte[])current.Clone()))
        {
            uint commitBefore = ReadCommitCounter(current);
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p3"], "At");
            ActionOutcome r3 = ActionExecutor.Execute("ALTER TABLE At DROP COLUMN X4, X5", db3, DbFailOnError);
            Assert.True(r3.Succeeded, r3.Failure?.ToString());
            if (db3.Workspace.NeedsCloseCommit(db3.Cache))
            {
                Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            }
            current = db3.Image.Snapshot();

            Assert.Equal(commitBefore + 1, ReadCommitCounter(current));
            TableDefinition at3 = db3.Table("At")!;
            Assert.Equal(["ID", "X1"], at3.Columns.Select(c => c.Name).ToArray());
            AssertNativeImageMatched("r-q87 multi-add p3 (DROP COLUMN X4, X5)", snaps["p3"], current);
        }
    }

    [Fact]
    public void R_q87_ddl_drop_index_populated_surrogate_and_text0_accdb_matches_ace_p0_to_p3_with_zero_findings()
    {
        // evidence/r-q87-ready-gate/ddl-drop-index-populated-surrogate-and-text0-accdb (9d43a9f66d.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q87-ready-gate", "ddl-drop-index-populated-surrogate-and-text0-accdb");
        byte[] current = (byte[])snaps["p0"].Clone();

        // p0 -> p1: DROP INDEX ix1 ON Dm (populated table with 3 rows; PK & rows intact; index page freed at Close)
        using (var db1 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p1"], "Dm");
            ActionOutcome r1 = ActionExecutor.Execute("DROP INDEX ix1 ON Dm", db1, DbFailOnError);
            Assert.True(r1.Succeeded, r1.Failure?.ToString());
            if (db1.Workspace.NeedsCloseCommit(db1.Cache))
            {
                Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            }
            current = db1.Image.Snapshot();

            TableDefinition dm = db1.Table("Dm")!;
            Assert.Single(dm.LogicalIndexes);
            Assert.Equal(3u, dm.RowCount);
            AssertNativeImageMatched("r-q87 drop-ix-surr-text0 p1 (DROP INDEX ix1 ON Dm)", snaps["p1"], current);
        }

        // p1 -> p2: CREATE TABLE [T\uD800] (A LONG) (raw UTF-16LE 540000d8 preserved in MSysObjects.Name)
        string surrogateTableName = "T\uD800";
        using (var db2 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2"], surrogateTableName);
            ActionOutcome r2 = ActionExecutor.Execute($"CREATE TABLE [{surrogateTableName}] (A LONG)", db2, DbFailOnError);
            Assert.True(r2.Succeeded, r2.Failure?.ToString());
            if (db2.Workspace.NeedsCloseCommit(db2.Cache))
            {
                Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            }
            current = db2.Image.Snapshot();

            Assert.NotNull(db2.Table(surrogateTableName));
            AssertNativeImageMatched("r-q87 drop-ix-surr-text0 p2 (CREATE TABLE [T\\uD800])", snaps["p2"], current);
        }

        // p2 -> p3: CREATE TABLE Dt31 (K LONG, C TEXT(0)) + 3 inserts (hello, "", 255 chars)
        using (var db3 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p3"], "Dt31");
            ActionOutcome r3 = ActionExecutor.Execute("CREATE TABLE Dt31 (K LONG, C TEXT(0))", db3, DbFailOnError);
            Assert.True(r3.Succeeded, r3.Failure?.ToString());
            string len255 = new string(Enumerable.Range(0, 255).Select(i => (char)('0' + (i % 10))).ToArray());
            Assert.True(ActionExecutor.Execute("INSERT INTO Dt31 (K, C) VALUES (1, 'hello')", db3, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Dt31 (K, C) VALUES (2, '')", db3, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO Dt31 (K, C) VALUES (3, '{len255}')", db3, DbFailOnError).Succeeded);
            if (db3.Workspace.NeedsCloseCommit(db3.Cache))
            {
                Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            }
            current = db3.Image.Snapshot();

            TableDefinition dt31 = db3.Table("Dt31")!;
            ColumnDescriptor colC = dt31.FindColumn("C")!;
            Assert.Equal(NativeTypes.Text, colC.TypeCode);
            Assert.Equal(510, colC.Length);
            AssertNativeImageMatched("r-q87 drop-ix-surr-text0 p3 (Dt31 TEXT(0) + rows)", snaps["p3"], current);
        }
    }

    [Fact]
    public void Ddl_surrogate_table_name_collision_matches_ddl_name_and_size_limits_call_347_and_nonlast_drop_index_matches_call_117()
    {
        // evidence/r-def-expr-sql/ddl-name-and-size-limits (24eb350589.a1 calls 342 & 347):
        // CREATE TABLE [T\uD834\uDD1E] (A LONG) succeeds; CREATE TABLE [T\uD800] (A LONG) fails 3010 because
        // MSysObjects.ParentIdName (General Legacy) ignores UTF-16 surrogates, so both produce identical key "T".
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE [T\uD834\uDD1E] (A LONG)", db, DbFailOnError).Succeeded);
            ActionOutcome dupSurrogate = ActionExecutor.Execute("CREATE TABLE [T\uD800] (A LONG)", db, DbFailOnError);
            Assert.False(dupSurrogate.Succeeded);
            Assert.Equal(3010, dupSurrogate.Failure?.Number);
            Assert.Equal("Table 'T\uD800' already exists.", dupSurrogate.Failure?.Message);
        }

        // evidence/r-def-expr-sql/ddl-index-forms (calls 7, 12, 17, 72, 117, 122, 142):
        // shared ACCDB SQL DROP INDEX of non-last physical index ix1 (and PK_Dm) on a populated table succeeds,
        // and repeating DROP INDEX ix1 ON Dm fails 3372.
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE Dm (ID LONG CONSTRAINT PK_Dm PRIMARY KEY, G LONG, N LONG, S TEXT(20))", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Dm VALUES (1, 10, 100, 'a')", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Dm VALUES (2, 20, 200, 'b')", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX ix1 ON Dm (N)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX ix2 ON Dm (G ASC, N DESC)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX ix3 ON Dm (ID, S)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX Tx ON Dm (G)", db, DbFailOnError).Succeeded);

            ActionOutcome dropIx1 = ActionExecutor.Execute("DROP INDEX ix1 ON Dm", db, DbFailOnError);
            Assert.True(dropIx1.Succeeded, dropIx1.Failure?.ToString());
            ActionOutcome dropIx1Again = ActionExecutor.Execute("DROP INDEX ix1 ON Dm", db, DbFailOnError);
            Assert.False(dropIx1Again.Succeeded);
            Assert.Equal(3372, dropIx1Again.Failure?.Number);
            ActionOutcome dropPk = ActionExecutor.Execute("DROP INDEX PK_Dm ON Dm", db, DbFailOnError);
            Assert.True(dropPk.Succeeded, dropPk.Failure?.ToString());
            if (db.Workspace.NeedsCloseCommit(db.Cache))
            {
                Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            }
            Assert.Empty(Inspector.Inspect(db.Image.Snapshot(), D).Problems);
        }
    }

    [Fact]
    public void R_q87_ddl_text0_and_2col_desc_index_matches_ace_mdb_and_accdb_with_zero_findings()
    {
        // evidence/r-q87-ready-gate/ddl-text0-and-2col-desc-index-accdb-mdb (087e46efe3.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q87-ready-gate", "ddl-text0-and-2col-desc-index-accdb-mdb");

        ReplayText0And2ColDesc(snaps, "mdb");
        ReplayText0And2ColDesc(snaps, "accdb");
    }

    private static void ReplayText0And2ColDesc(Dictionary<string, byte[]> snaps, string prefix)
    {
        byte[] current = (byte[])snaps[$"{prefix}-p0"].Clone();

        // p0 -> p1: CREATE TABLE Dt31 (K LONG, C TEXT(0)) + INSERT
        using (var db1 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p1"], "Dt31");
            ActionOutcome r1 = ActionExecutor.Execute("CREATE TABLE Dt31 (K LONG, C TEXT(0))", db1, DbFailOnError);
            Assert.True(r1.Succeeded, r1.Failure?.ToString());
            Assert.True(ActionExecutor.Execute("INSERT INTO Dt31 (K, C) VALUES (1, 'hello')", db1, DbFailOnError).Succeeded);
            if (db1.Workspace.NeedsCloseCommit(db1.Cache))
            {
                Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            }
            current = db1.Image.Snapshot();

            Assert.Equal(510, db1.Table("Dt31")!.FindColumn("C")!.Length);
            AssertNativeImageMatched($"r-q87 {prefix}-p1 (Dt31 TEXT(0))", snaps[$"{prefix}-p1"], current);
        }

        // p1 -> p2: CREATE TABLE Parent (ID COUNTER CONSTRAINT PK_Parent PRIMARY KEY, Name TEXT(50), Born DATETIME)
        using (var db2 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p2"], "Parent");
            ActionOutcome r2 = ActionExecutor.Execute(
                "CREATE TABLE Parent (ID COUNTER CONSTRAINT PK_Parent PRIMARY KEY, Name TEXT(50), Born DATETIME)",
                db2,
                DbFailOnError);
            Assert.True(r2.Succeeded, r2.Failure?.ToString());
            if (db2.Workspace.NeedsCloseCommit(db2.Cache))
            {
                Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            }
            current = db2.Image.Snapshot();
            AssertNativeImageMatched($"r-q87 {prefix}-p2 (CREATE TABLE Parent)", snaps[$"{prefix}-p2"], current);
        }

        // p2 -> p3: CREATE INDEX IX_Parent_Name_Born ON Parent (Name, Born DESC) (+2 on 0xE02 across CreateIndex+Close)
        using (var db3 = new WritableSqlFixture((byte[])current.Clone()))
        {
            uint commitBefore = ReadCommitCounter(current);
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p3"], "Parent");
            ActionOutcome r3 = ActionExecutor.Execute(
                "CREATE INDEX IX_Parent_Name_Born ON Parent (Name, Born DESC)",
                db3,
                DbFailOnError);
            Assert.True(r3.Succeeded, r3.Failure?.ToString());
            if (db3.Workspace.NeedsCloseCommit(db3.Cache))
            {
                Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            }
            current = db3.Image.Snapshot();

            Assert.Equal(commitBefore + 2, ReadCommitCounter(current));
            TableDefinition parent = db3.Table("Parent")!;
            LogicalIndex ix = parent.LogicalIndexes.Single(l => l.Name == "IX_Parent_Name_Born");
            PhysicalIndex pix = parent.PhysicalOf(ix)!;
            Assert.Equal(2, pix.Columns.Count);
            Assert.Equal((byte)0x01, pix.Columns[0].Flags); // Name ASC (bit 0 = 1)
            Assert.Equal((byte)0x00, pix.Columns[1].Flags); // Born DESC (bit 0 = 0)
            AssertNativeImageMatched($"r-q87 {prefix}-p3 (CREATE INDEX IX_Parent_Name_Born)", snaps[$"{prefix}-p3"], current);
        }

        // p3 -> p4: 3 inserts + ORDER BY Name, Born DESC + index leaf parity
        using (var db4 = new WritableSqlFixture((byte[])current.Clone()))
        {
            Assert.True(ActionExecutor.Execute("INSERT INTO Parent (Name, Born) VALUES ('Alpha', #2020-01-01#)", db4, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Parent (Name, Born) VALUES ('Alpha', #2024-06-15#)", db4, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Parent (Name, Born) VALUES ('Beta', #2021-03-10#)", db4, DbFailOnError).Succeeded);
            if (db4.Workspace.NeedsCloseCommit(db4.Cache))
            {
                Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            }
            current = db4.Image.Snapshot();

            AssertNativeImageMatched($"r-q87 {prefix}-p4 (Parent rows + 2-col DESC leaf)", snaps[$"{prefix}-p4"], current);
        }
    }

    [Fact]
    public void Linked_table_flags_match_r_enc_link_r_q63_and_r_q78_across_create_refresh_and_clear_savepwd()
    {
        // evidence/r-enc-link/create-linked (92c44b92f7.a1 output 71871f1208ea):
        // LK (SavePassword=false, Connect=null) -> MSysObjects.Flags == 0x00200000;
        // LKP (SavePassword=true, Connect="MS Access;PWD=secret1;") -> MSysObjects.Flags == 0x20200000.
        byte[] oracleLinked = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(REncLinkOutputSha);
        CatalogEntry oracleLk;
        CatalogEntry oracleLkp;
        using (var oracleFile = new MemoryDatabaseFile(oracleLinked, D.PageSize))
        {
            var oracleCache = new PageCache(oracleFile, oracleFile.Incarnation, D.PageSize, 64);
            CatalogSnapshot oracleCat = CatalogBootstrap.Open(oracleCache, D, oracleFile.PageCount, out CatalogFailure? fail, readProperties: true)!;
            Assert.Null(fail);
            oracleLk = oracleCat.AttachedTables().Single(e => e.Name == "LK");
            oracleLkp = oracleCat.AttachedTables().Single(e => e.Name == "LKP");
            Assert.Equal(0x00200000, oracleLk.Flags);
            Assert.Equal(0x20200000, oracleLkp.Flags);
        }

        using var db = new WritableSqlFixture(EmptyAccdbSha);
        ulong tLk = oracleLk.DateCreateBits!.Value;
        ulong tLkp = oracleLkp.DateCreateBits!.Value;

        // 1. CreateLinkedTable(LK, SavePassword=false) -> Flags = 0x00200000
        SchemaOutcome lkOut = db.OpenSchemaWriter(out _)!.CreateLinkedTable(
            db.Workspace,
            new CreateLinkedTableRequest("LK", oracleLk.ForeignName!, oracleLk.Database!, Connect: null, Route: SchemaRoute.Dao, SavePassword: false),
            tLk,
            tLk);
        Assert.True(lkOut.Succeeded, lkOut.Refused?.NotWritten ?? lkOut.Accepted.Detail);
        db.OnSchemaPublished(lkOut.ExtentPages);

        // 2. CreateLinkedTable(LKP, SavePassword=true) -> Flags = 0x20200000
        SchemaOutcome lkpOut = db.OpenSchemaWriter(out _)!.CreateLinkedTable(
            db.Workspace,
            new CreateLinkedTableRequest("LKP", oracleLkp.ForeignName!, oracleLkp.Database!, Connect: oracleLkp.Connect, Route: SchemaRoute.Dao, SavePassword: true),
            tLkp,
            tLkp);
        Assert.True(lkpOut.Succeeded, lkpOut.Refused?.NotWritten ?? lkpOut.Accepted.Detail);
        db.OnSchemaPublished(lkpOut.ExtentPages);

        CatalogSnapshot afterCreate = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out CatalogFailure? catFail, readProperties: true)!;
        Assert.Null(catFail);
        CatalogEntry candLk = afterCreate.AttachedTables().Single(e => e.Name == "LK");
        CatalogEntry candLkp = afterCreate.AttachedTables().Single(e => e.Name == "LKP");
        Assert.Equal(0x00200000, candLk.Flags);
        Assert.Equal(0x20200000, candLkp.Flags);
        Assert.Null(candLk.Connect);
        Assert.Equal(oracleLkp.Connect, candLkp.Connect);

        // 3. RefreshLink without SavePassword (r-q63 after-refresh-lk1) -> Flags stays 0x00200000
        SchemaOutcome refreshLk = db.OpenSchemaWriter(out _)!.RefreshLink(
            db.Workspace,
            new RefreshLinkedTableRequest("LK", oracleLk.Database!, Connect: null, Route: SchemaRoute.Dao, SavePassword: false),
            tLk,
            tLk);
        Assert.True(refreshLk.Succeeded, refreshLk.Refused?.NotWritten ?? refreshLk.Accepted.Detail);
        db.OnSchemaPublished(refreshLk.ExtentPages);

        // 4. RefreshLink with SavePassword (r-q78 after-refresh-open) -> Flags becomes 0x00200000;
        //    then SetTableAttributes(0) + Close (r-q78 after-attr0-close) -> Flags becomes 0x00000000.
        SchemaOutcome refreshLkp = db.OpenSchemaWriter(out _)!.RefreshLink(
            db.Workspace,
            new RefreshLinkedTableRequest("LKP", oracleLkp.Database!, Connect: oracleLkp.Connect, Route: SchemaRoute.Dao, SavePassword: true),
            tLkp,
            tLkp);
        Assert.True(refreshLkp.Succeeded, refreshLkp.Refused?.NotWritten ?? refreshLkp.Accepted.Detail);
        db.OnSchemaPublished(refreshLkp.ExtentPages);

        CatalogSnapshot afterRefresh = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out CatalogFailure? refFail, readProperties: true)!;
        Assert.Null(refFail);
        Assert.Equal(0x00200000, afterRefresh.AttachedTables().Single(e => e.Name == "LK").Flags);
        Assert.Equal(0x00200000, afterRefresh.AttachedTables().Single(e => e.Name == "LKP").Flags);

        SchemaOutcome clearAttr = db.OpenSchemaWriter(out _)!.SetTableAttributes(
            db.Workspace,
            new SetTableAttributesRequest("LKP", 0, SchemaRoute.Dao),
            tLkp);
        Assert.True(clearAttr.Succeeded, clearAttr.Refused?.NotWritten ?? clearAttr.Accepted.Detail);
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);

        CatalogSnapshot afterClear = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out CatalogFailure? clearFail, readProperties: true)!;
        Assert.Null(clearFail);
        Assert.Equal(0x00200000, afterClear.AttachedTables().Single(e => e.Name == "LK").Flags);
        Assert.Equal(0x00000000, afterClear.AttachedTables().Single(e => e.Name == "LKP").Flags);
        Assert.Empty(Inspector.Inspect(db.Image.Snapshot(), D).Problems);
    }

    [Fact]
    public void Wave151_negative_boundaries_refuse_unrecorded_neighbours_cleanly()
    {
        // Shared ACCDB negative boundaries
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A LONG, B LONG, S TEXT(10))", db, DbFailOnError).Succeeded);

            // Multi-col ADD COLUMN: ADO, NOT NULL, non-Long, inline constraint, explicit NULL -> refused
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE T ADD COLUMN M1 LONG, M2 LONG", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE T ADD COLUMN M1 LONG NOT NULL, M2 LONG", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE T ADD COLUMN M1 LONG, M2 TEXT(10)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE T ADD COLUMN M1 LONG NULL, M2 LONG", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE T ADD COLUMN M1 LONG UNIQUE, M2 LONG", db, DbFailOnError).Failure?.NotModelled);

            // Multi-col DROP COLUMN: ADO, non-Long, duplicate column in same statement -> refused
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE T DROP COLUMN A, B", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE T DROP COLUMN A, S", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE T DROP COLUMN A, A", db, DbFailOnError).Failure?.NotModelled);

            // Multi-col ADD COLUMN after DROP COLUMN gap (MaxColumns > Columns.Count) -> refused in SchemaWriter
            Assert.True(ActionExecutor.Execute("ALTER TABLE T DROP COLUMN A", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE T ADD COLUMN G1 LONG, G2 LONG", db, DbFailOnError).Failure?.NotModelled);

            // 2-col standalone Long UNIQUE without PK (named/unnamed, SQL/ADO) is now admitted
            // (evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-accdb L5/L6, long-unique-ddl-ado-accdb L5/L6);
            // non-Long 2-col UNIQUE and 2-col UNIQUE with NOT NULL stay refused.
            Assert.True(ActionExecutor.Execute("CREATE TABLE Uq2Named (A LONG, B LONG, CONSTRAINT UQ_AB UNIQUE (A, B))", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE Uq2Ado (A LONG, B LONG, UNIQUE (A, B))", db, DbFailOnError, source: ActionErrorSource.Ado).Succeeded);
            Assert.Equal("NotModelled.DdlUniqueConstraint",
                ActionExecutor.Execute("CREATE TABLE Uq2Txt (A LONG, B TEXT(10), UNIQUE (A, B))", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlColumnNotNull",
                ActionExecutor.Execute("CREATE TABLE Uq2Nn (A LONG NOT NULL, B LONG, UNIQUE (A, B))", db, DbFailOnError).Failure?.NotModelled);

            // Populated 2-column ADD COLUMN succeeds (evidence/r-def-expr-sql/ddl-alter-column-forms calls 42 & 51).
            Assert.True(ActionExecutor.Execute("CREATE TABLE TPop (ID LONG CONSTRAINT PK_TPop PRIMARY KEY, A TEXT(10), B LONG)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO TPop (ID, A, B) VALUES (1, 'abc', 10)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE TPop ADD COLUMN X4 LONG, X5 LONG", db, DbFailOnError).Succeeded);
            Assert.Equal(5, db.Table("TPop")!.Columns.Count);

            // 3-column ADD COLUMN and 3-column DROP COLUMN stay refused by name (only 2-column tuple recorded).
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE T ADD COLUMN Z1 LONG, Z2 LONG, Z3 LONG", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE TPop DROP COLUMN B, X4, X5", db, DbFailOnError).Failure?.NotModelled);

            // Surrogate + trailing space collision & bind-time 3010 precedence over unmodelled column type (Gate 4 Finding 2).
            Assert.True(SchemaWriter.TablesContainerNamesEqual("T \uD800", "T"));
            Assert.True(ActionExecutor.Execute("CREATE TABLE [Sur\uD834\uDD1E] (A LONG)", db, DbFailOnError).Succeeded);
            DdlBinder.Prepare("CREATE TABLE [Sur\uD800] (A NUMERIC)", db, out SqlFailure? bindDup);
            Assert.NotNull(bindDup);
            Assert.Equal(3010, bindDup!.Number);

            // TEXT(0): ADO, NOT NULL, WITH COMPRESSION, ALTER TABLE ADD COLUMN -> refused
            Assert.Equal("NotModelled.DdlTextZeroSize",
                ActionExecutor.Execute("CREATE TABLE TzAdo (C TEXT(0))", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlTextZeroSize",
                ActionExecutor.Execute("CREATE TABLE TzNn (C TEXT(0) NOT NULL)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlTextZeroSize",
                ActionExecutor.Execute("ALTER TABLE T ADD COLUMN Z0 TEXT(0)", db, DbFailOnError).Failure?.NotModelled);
        }

        // Jet 4 MDB negative boundaries: multi-col ADD/DROP, 2-col standalone UNIQUE, shared non-last DROP INDEX -> refused
        byte[] emptyMdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha);
        using (var mdb = new WritableSqlFixture(emptyMdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE Tm (ID LONG CONSTRAINT PK_Tm PRIMARY KEY, A LONG, B LONG, C LONG, E LONG)", mdb, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_A ON Tm (A)", mdb, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_B ON Tm (B)", mdb, DbFailOnError).Succeeded);

            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE Tm ADD COLUMN X1 LONG, X2 LONG", mdb, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE Tm DROP COLUMN C, E", mdb, DbFailOnError).Failure?.NotModelled);
            // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-mdb (8a343b0d0d.a1 L6):
            // shared Jet 4 MDB 2-col standalone Long UNIQUE without PK is now admitted.
            Assert.True(ActionExecutor.Execute("CREATE TABLE Uq2Mdb (A LONG, B LONG, UNIQUE (A, B))", mdb, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("DROP INDEX IX_A ON Tm", mdb, DbFailOnError).Failure?.NotModelled);
        }

        // Exclusive ACCDB session negative boundaries: multi-col ADD/DROP, 2-col standalone UNIQUE -> refused
        byte[] exclSeed;
        using (var setup = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE Te (ID LONG, A LONG, B LONG)", setup, DbFailOnError).Succeeded);
            if (setup.Workspace.NeedsCloseCommit(setup.Cache))
            {
                Assert.Equal(MutationOpen.None, setup.Workspace.PublishCloseCommit(setup.Cache).Open);
            }
            exclSeed = setup.Image.Snapshot();
        }
        using (var excl = new WritableSqlFixture(exclSeed, exclusive: true))
        {
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE Te ADD COLUMN X1 LONG, X2 LONG", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE Te DROP COLUMN A, B", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE Uq2Excl (A LONG, B LONG, UNIQUE (A, B))", excl, DbFailOnError).Failure?.NotModelled);
        }
    }

    private static uint ReadCommitCounter(byte[] image) =>
        BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(0xE02, 4));

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        TableDefinition objs = cat.ObjectTable;
        ColumnDescriptor nameCol = objs.FindColumn("Name")!;
        ColumnDescriptor dateCol = objs.FindColumn("DateUpdate")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, objs, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult name = cur.Read(nameCol);
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.Ordinal))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }
}
