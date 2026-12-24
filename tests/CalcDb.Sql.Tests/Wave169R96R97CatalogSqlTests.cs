using System.Buffers.Binary;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Values;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Storage;
using CalcDb.Values.Scalar;
using CalcDb.Foundation;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 169: <c>r-q97</c> catalog relation type-pair matrix (ACCDB &amp; Jet 4 MDB), plaintext <c>Ace2010</c> -&gt;
/// <c>Ace2007</c> compact after dropping calculated/complex columns, Jet 4 MDB linked-table
/// <c>CreateLinkedTable</c> / <c>DROP TABLE</c> / <c>RefreshLink</c>, and <c>r-q96</c> SQL action queries
/// (<c>UPDATE ... INNER/LEFT JOIN</c>, permuted <c>INSERT ... SELECT</c>, and <c>SELECT ... INTO</c>).
/// </summary>
public sealed class Wave169R96R97CatalogSqlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Theory]
    [InlineData("accdb", "accdb-rel-before", "accdb-rel-after", 77)]
    [InlineData("mdb", "mdb-rel-before", "mdb-rel-after", 54)]
    public void R_q97_relation_type_pair_matrix_matches_ace_kept_pages(
        string formatTag,
        string beforeLabel,
        string afterLabel,
        int expectedPages)
    {
        // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1 Part B)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q97-ready-gate",
            "xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb");
        byte[] beforeImage = snaps[beforeLabel];
        byte[] oracleAfter = snaps[afterLabel];

        var relDates = ReadObjectDates(oracleAfter, ["R_Long_Long", "R_Int_Int", "R_Text10_Text20", "R_Guid_Guid", "R_Counter_Long"]);

        using var db = new WritableSqlFixture(beforeImage);

        // 1. R_Long_Long: P_Long(ID LONG PK) -> Child(FL LONG) => succeeds
        AddRelationOk(db, new NewForeignKey("R_Long_Long", ["FL"], "P_Long", ["ID"]), relDates["R_Long_Long"]);

        // 2. R_Long_Int: P_Long(ID LONG PK) -> Child(FI SMALLINT) => 3368
        AddRelationError(db, new NewForeignKey("R_Long_Int", ["FI"], "P_Long", ["ID"]), 3368);

        // 3. R_Long_Text: P_Long(ID LONG PK) -> Child(FT10 TEXT(10)) => 3368
        AddRelationError(db, new NewForeignKey("R_Long_Text", ["FT10"], "P_Long", ["ID"]), 3368);

        // 4. R_Int_Int: P_Int(ID SMALLINT PK) -> Child(FI SMALLINT) => succeeds
        AddRelationOk(db, new NewForeignKey("R_Int_Int", ["FI"], "P_Int", ["ID"]), relDates["R_Int_Int"]);

        // 5. R_Text10_Text20: P_Text10(ID TEXT(10) PK) -> Child(FT20 TEXT(20)) => succeeds
        AddRelationOk(db, new NewForeignKey("R_Text10_Text20", ["FT20"], "P_Text10", ["ID"]), relDates["R_Text10_Text20"]);

        // 6. R_Guid_Guid: P_Guid(ID GUID PK) -> Child(FG GUID) => succeeds
        AddRelationOk(db, new NewForeignKey("R_Guid_Guid", ["FG"], "P_Guid", ["ID"]), relDates["R_Guid_Guid"]);

        // 7. R_Counter_Long: P_Counter(ID COUNTER PK) -> Child(FL LONG) => succeeds (shares Child.FL physical index 0)
        AddRelationOk(db, new NewForeignKey("R_Counter_Long", ["FL"], "P_Counter", ["ID"]), relDates["R_Counter_Long"]);

        // 8. R_MismatchCnt: P_Comp(A, B PK) referenced by 1 field A -> Child(FL LONG) => 3609
        AddRelationError(db, new NewForeignKey("R_MismatchCnt", ["FL"], "P_Comp", ["A"]), 3609);

        // 9. R_Long_Long duplicate => 3012
        AddRelationError(db, new NewForeignKey("R_Long_Long", ["FL"], "P_Long", ["ID"]), 3012);

        // 10. R_ZeroFields empty fields => 3366
        AddRelationError(db, new NewForeignKey("R_ZeroFields", [], "P_Long", []), 3366);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] candidateAfter = db.Image.Snapshot();

        Assert.Equal(expectedPages * D.PageSize, candidateAfter.Length);
        Assert.Equal(6u, ReadCommitCounter(candidateAfter) - ReadCommitCounter(beforeImage));
        Assert.Equal(ReadCommitCounter(oracleAfter), ReadCommitCounter(candidateAfter));

        TableDefinition childDef = db.Table("Child")!;
        Assert.Equal(5, childDef.LogicalIndexes.Count);
        Assert.Equal(4, childDef.PhysicalIndexes.Count);

        AssertNativeImageMatched($"r-q97 {formatTag} relation type pairs", oracleAfter, candidateAfter);
    }

    [Fact]
    public void R_q97_shared_and_exclusive_accdb_type_pair_matrix_admits_matching_pairs_and_3368()
    {
        // Shared session with an active page-1 reservation (e0c88af29b.a1) admits the full type-pair matrix;
        // Wave 180 (evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb 73424e6a1c.a1)
        // also admits exclusive ACCDB/MDB 3368 rollback.
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        byte[] seeded;
        using (var setup = new WritableSqlFixture(fresh))
        {
            ExecSqlOk(setup, "CREATE TABLE P_Long (ID LONG CONSTRAINT PK_PL PRIMARY KEY)");
            ExecSqlOk(setup, "CREATE TABLE P_Text (ID TEXT(10) CONSTRAINT PK_PT PRIMARY KEY)");
            ExecSqlOk(setup, "CREATE TABLE P_Counter (ID COUNTER CONSTRAINT PK_PC2 PRIMARY KEY)");
            ExecSqlOk(setup, "CREATE TABLE P_Int (ID SMALLINT CONSTRAINT PK_PI PRIMARY KEY)");
            ExecSqlOk(setup, "CREATE TABLE F (L LONG, I SMALLINT, D DOUBLE, T10 TEXT(10), T20 TEXT(20), B BYTE)");
            Assert.Equal(MutationOpen.None, setup.Workspace.PublishCloseCommit(setup.Cache).Open);
            seeded = setup.Image.Snapshot();
        }

        ulong ts = 0x40E6A56395C70000UL;
        using (var db = new WritableSqlFixture((byte[])seeded.Clone()))
        {
            AddRelationOk(db, new NewForeignKey("R_1", ["L"], "P_Long", ["ID"]), ts);
            AddRelationError(db, new NewForeignKey("R_2", ["I"], "P_Long", ["ID"]), 3368);
            AddRelationError(db, new NewForeignKey("R_3", ["D"], "P_Long", ["ID"]), 3368);
            AddRelationError(db, new NewForeignKey("R_4", ["T10"], "P_Long", ["ID"]), 3368);
            AddRelationError(db, new NewForeignKey("R_5", ["B"], "P_Long", ["ID"]), 3368);
            AddRelationOk(db, new NewForeignKey("R_6", ["T10"], "P_Text", ["ID"]), ts);
            AddRelationOk(db, new NewForeignKey("R_7", ["T20"], "P_Text", ["ID"]), ts);
            AddRelationOk(db, new NewForeignKey("R_8", ["L"], "P_Counter", ["ID"]), ts);
            AddRelationError(db, new NewForeignKey("R_9", ["I"], "P_Counter", ["ID"]), 3368);
            AddRelationError(db, new NewForeignKey("R_10", ["L"], "P_Int", ["ID"]), 3368);
            AddRelationOk(db, new NewForeignKey("R_11", ["I"], "P_Int", ["ID"]), ts);
            AddRelationError(db, new NewForeignKey("R_12", ["B"], "P_Int", ["ID"]), 3368);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            byte[] snap = db.Image.Snapshot();
            Assert.Empty(Inspector.Inspect(snap, D).Problems);

            IReadOnlyList<Relationship> rels = RelationshipCatalog.Read(db.Cache, D, db.Catalog, db.PageCount, out string? readFail)!;
            Assert.Null(readFail);
            Assert.Equal(["R_1", "R_11", "R_6", "R_7", "R_8"], rels.Select(r => r.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        }

        // Wave 180 (evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb 73424e6a1c.a1):
        // exclusive ACCDB 3368 rollback is now admitted; depth-1 BeginTrans 3368 stays refused by name.
        using (var excl = new WritableSqlFixture((byte[])seeded.Clone(), exclusive: true))
        {
            SchemaOutcome excl3368 = excl.OpenSchemaWriter(out _)!.AddForeignKey(
                excl.Workspace,
                new AddForeignKeyRequest("F", new NewForeignKey("R_Excl_Mis", ["I"], "P_Long", ["ID"]), SchemaRoute.Dao),
                ts,
                ts);
            Assert.False(excl3368.Succeeded);
            Assert.Equal(3368, excl3368.Refused?.Error);
            Assert.Equal(MutationOpen.None, excl.Workspace.PublishCloseCommit(excl.Cache).Open);
            Assert.Empty(Inspector.Inspect(excl.Image.Snapshot(), D).Problems);
        }
    }

    [Fact]
    public void R_q97_plaintext_ace2010_after_drop_calc_compacts_to_ace2007_and_keeps_active_calc_refused()
    {
        // evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb (b99afe390d.a1 call 59)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q97-ready-gate",
            "compact-repair-and-encrypted-compact-kept-pages-accdb-mdb");
        byte[] beforeCompact = snaps["accdb-before-compact"];
        byte[] oraclePlain = snaps["accdb-after-plain-compact"];

        // Verify source is plaintext Ace2010 (03 00) and oracle destination is Ace2007 (02 00).
        Assert.Equal((byte)0x03, beforeCompact[D.Header.Version.Offset]);
        Assert.Equal((byte)0x00, beforeCompact[D.Header.Version.Offset + 1]);
        Assert.Equal((byte)0x02, oraclePlain[D.Header.Version.Offset]);
        Assert.Equal((byte)0x00, oraclePlain[D.Header.Version.Offset + 1]);

        ulong oracleCreateBits = ReadObjectDates(oraclePlain, ["Tables"])["Tables"];
        CompactResult compact = DatabaseCompactor.Compact(
            beforeCompact,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: oracleCreateBits));
        Assert.True(compact.Succeeded, $"{compact.FailureKind}: {compact.NotModelledTag} {compact.Detail}");
        byte[] compacted = compact.Image!;

        Assert.Equal((byte)0x02, compacted[D.Header.Version.Offset]);
        Assert.Equal((byte)0x00, compacted[D.Header.Version.Offset + 1]);
        Assert.Empty(Inspector.Inspect(compacted, D).Problems);
        AssertNativeImageMatched("r-q97 Ace2010 -> Ace2007 plain compact", oraclePlain, compacted);

        using var db = new WritableSqlFixture(compacted);
        TableDefinition t = db.Table("T")!;
        Assert.Equal(["ID", "K", "V", "M"], t.Columns.Select(c => c.Name).ToArray());
        Assert.Equal(4u, t.RowCount);
        Assert.Equal(2, t.LogicalIndexes.Count);

        // Negative boundary: plaintext Ace2010 that STILL has a calculated column stays refused with NotModelled.CompactSourceFormat.
        byte[] withCalc = BuildPlaintextAce2010WithActiveCalculatedColumn();
        CompactResult refused = DatabaseCompactor.Compact(
            withCalc,
            new CompactRequest(FileFormat.Ace2007));
        Assert.False(refused.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, refused.FailureKind);
        Assert.Equal("NotModelled.CompactSourceFormat", refused.NotModelledTag);
    }

    [Fact]
    public void R_q97_jet4_mdb_linked_table_drop_append_and_refreshlink_matches_kept_pages()
    {
        // evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb (0d00124a46.a1 calls 134..232)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q97-ready-gate",
            "linked-tables-in-clause-and-ddl-refreshed-accdb-mdb");
        byte[] hostAfterLink = snaps["mdb-host-after-link"];
        byte[] oracleAfterDrop = snaps["mdb-host-after-drop"];
        byte[] oracleAfterRelink = snaps["mdb-host-after-relink"];

        string src1Path;
        string src2Path;
        ulong relinkDateBits;
        using (var linkDb = new WritableSqlFixture(hostAfterLink))
        {
            CatalogEntry lnk = linkDb.Catalog.AttachedTables().Single(e => e.Name == "LnkT");
            src1Path = lnk.Database!;
        }
        using (var relinkDb = new WritableSqlFixture(oracleAfterRelink))
        {
            CatalogEntry lnk = relinkDb.Catalog.AttachedTables().Single(e => e.Name == "LnkT");
            src2Path = lnk.Database!;
            relinkDateBits = lnk.DateCreateBits!.Value;
            Assert.Equal(unchecked((int)0x80000002), lnk.Id);
        }

        // Phase 1: DROP TABLE LnkT (SQL route) on Jet 4 MDB -> exact parity with mdb-host-after-drop
        uint hostCommitBeforeDrop = ReadCommitCounter(hostAfterLink);
        byte[] afterDropImage;
        using (var db1 = new WritableSqlFixture((byte[])hostAfterLink.Clone()))
        {
            SchemaOutcome dropOut = db1.OpenSchemaWriter(out _)!.DropTable(
                db1.Workspace,
                new DropTableRequest("LnkT", SchemaRoute.Sql));
            Assert.True(dropOut.Succeeded, dropOut.Refused?.NotWritten ?? dropOut.Accepted.Detail);
            db1.OnSchemaPublished(dropOut.ExtentPages);
            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            afterDropImage = db1.Image.Snapshot();
        }
        Assert.Equal(2u, ReadCommitCounter(afterDropImage) - hostCommitBeforeDrop);
        Assert.Equal(ReadCommitCounter(oracleAfterDrop), ReadCommitCounter(afterDropImage));
        AssertNativeImageMatched("r-q97 Jet 4 MDB DROP TABLE LnkT", oracleAfterDrop, afterDropImage);

        // Phase 2: Re-append LnkT -> src1, RefreshLink(src1), RefreshLink(src2) + Close
        uint dropCommitBeforeRelink = ReadCommitCounter(afterDropImage);
        using (var db2 = new WritableSqlFixture((byte[])afterDropImage.Clone()))
        {
            SchemaOutcome appendOut = db2.OpenSchemaWriter(out _)!.CreateLinkedTable(
                db2.Workspace,
                new CreateLinkedTableRequest("LnkT", "SrcT", src1Path, Connect: null, Route: SchemaRoute.Dao, SavePassword: false),
                relinkDateBits,
                relinkDateBits);
            Assert.True(appendOut.Succeeded, appendOut.Refused?.NotWritten ?? appendOut.Accepted.Detail);
            db2.OnSchemaPublished(appendOut.ExtentPages);

            SchemaOutcome refresh1 = db2.OpenSchemaWriter(out _)!.RefreshLink(
                db2.Workspace,
                new RefreshLinkedTableRequest("LnkT", src1Path, Connect: null, Route: SchemaRoute.Dao, SavePassword: false),
                relinkDateBits,
                relinkDateBits);
            Assert.True(refresh1.Succeeded, refresh1.Refused?.NotWritten ?? refresh1.Accepted.Detail);
            db2.OnSchemaPublished(refresh1.ExtentPages);

            SchemaOutcome refresh2 = db2.OpenSchemaWriter(out _)!.RefreshLink(
                db2.Workspace,
                new RefreshLinkedTableRequest("LnkT", src2Path, Connect: null, Route: SchemaRoute.Dao, SavePassword: false),
                relinkDateBits,
                relinkDateBits);
            Assert.True(refresh2.Succeeded, refresh2.Refused?.NotWritten ?? refresh2.Accepted.Detail);
            db2.OnSchemaPublished(refresh2.ExtentPages);

            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);

            CatalogEntry finalLnk = db2.Catalog.AttachedTables().Single(e => e.Name == "LnkT");
            Assert.Equal(unchecked((int)0x80000002), finalLnk.Id);
            Assert.Equal("SrcT", finalLnk.ForeignName);
            Assert.Equal(src2Path, finalLnk.Database);
            Assert.Equal(0x00200000, finalLnk.Flags);

            byte[] afterRelinkImage = db2.Image.Snapshot();
            Assert.Equal(4u, ReadCommitCounter(afterRelinkImage) - dropCommitBeforeRelink);
            Assert.Equal(6u, ReadCommitCounter(afterRelinkImage) - hostCommitBeforeDrop);
            Assert.Equal(ReadCommitCounter(oracleAfterRelink), ReadCommitCounter(afterRelinkImage));
            Assert.Empty(Inspector.Inspect(afterRelinkImage, D).Problems);
            AssertNativeImageMatched("r-q97 Jet 4 MDB relink LnkT", oracleAfterRelink, afterRelinkImage);
        }

        // Negative boundaries: Jet 4 MDB SavePassword/Connect and DAO Delete of linked table stay refused.
        using (var dbNeg = new WritableSqlFixture(hostAfterLink))
        {
            SchemaOutcome badCreate = dbNeg.OpenSchemaWriter(out _)!.CreateLinkedTable(
                dbNeg.Workspace,
                new CreateLinkedTableRequest("LnkPwd", "SrcT", src1Path, Connect: "MS Access;PWD=x;", Route: SchemaRoute.Dao, SavePassword: true),
                relinkDateBits,
                relinkDateBits);
            Assert.False(badCreate.Succeeded);
            Assert.Null(badCreate.Refused?.Error);

            SchemaOutcome badRefresh = dbNeg.OpenSchemaWriter(out _)!.RefreshLink(
                dbNeg.Workspace,
                new RefreshLinkedTableRequest("LnkT", src2Path, Connect: "MS Access;PWD=x;", Route: SchemaRoute.Dao, SavePassword: true),
                relinkDateBits,
                relinkDateBits);
            Assert.False(badRefresh.Succeeded);
            Assert.Null(badRefresh.Refused?.Error);

            SchemaOutcome badDaoDrop = dbNeg.OpenSchemaWriter(out _)!.DropTable(
                dbNeg.Workspace,
                new DropTableRequest("LnkT", SchemaRoute.Dao));
            Assert.False(badDaoDrop.Succeeded);
            Assert.Null(badDaoDrop.Refused?.Error);
        }
    }

    [Theory]
    [InlineData("accdb")]
    [InlineData("mdb")]
    public void R_q96_action_queries_upd_join_ins_mapping_make_matches_ace(string prefix)
    {
        // evidence/r-q96-ready-gate/action-queries-upd-join-ins-mapping-make-kept-pages-accdb-mdb (9e2586f551.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            "r-q96-ready-gate",
            "action-queries-upd-join-ins-mapping-make-kept-pages-accdb-mdb");

        byte[] currentImage = snaps[$"{prefix}-before"];

        // Stage U1: multi-target UPDATE P INNER JOIN C with duplicate P row (last match wins)
        using (var db = new WritableSqlFixture(currentImage))
        {
            ActionOutcome u1 = ExecAction(db, "UPDATE P INNER JOIN C ON P.Pid = C.Pid SET P.PName = 'U1_' & C.CTag, C.CTag = C.CTag & '_u'");
            Assert.True(u1.Succeeded, u1.Failure?.ToString());
            Assert.Equal(3, u1.RecordsAffected);

            var pRows = ReadRows(db, "SELECT Pid, PName, PVal FROM P ORDER BY Pid");
            Assert.Equal(3, pRows.Count);
            Assert.Equal("U1_C1b", pRows[0][1]);
            Assert.Equal("P2", pRows[1][1]);
            Assert.Equal("U1_C3a", pRows[2][1]);

            var cRows = ReadRows(db, "SELECT Cid, Pid, CTag FROM C ORDER BY Cid");
            Assert.Equal(["C1a_u", "C1b_u", "C3a_u"], cRows.Select(r => (string)r[2]!).ToArray());

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            currentImage = db.Image.Snapshot();
            AssertNativeImageMatched($"r-q96 {prefix} after-u1", snaps[$"{prefix}-after-u1"], currentImage);
        }

        // Stage U2: U2a fails 3058 with 0 bytes written; U2b LEFT JOIN increments P.PVal twice on P.Pid=1 (10 -> 20)
        using (var db = new WritableSqlFixture(currentImage))
        {
            ActionOutcome u2a = ExecAction(db, "UPDATE P LEFT JOIN C ON P.Pid = C.Pid SET P.PVal = P.PVal + 5, C.CTag = 'L_' & P.Pid");
            Assert.False(u2a.Succeeded);
            Assert.Equal(3058, u2a.Failure!.Number);

            ActionOutcome u2b = ExecAction(db, "UPDATE P LEFT JOIN C ON P.Pid = C.Pid SET P.PVal = P.PVal + 5");
            Assert.True(u2b.Succeeded, u2b.Failure?.ToString());
            Assert.Equal(4, u2b.RecordsAffected);

            var pRows = ReadRows(db, "SELECT Pid, PName, PVal FROM P ORDER BY Pid");
            Assert.Equal([20, 25, 35], pRows.Select(r => (int)r[2]!).ToArray());

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            currentImage = db.Image.Snapshot();
            AssertNativeImageMatched($"r-q96 {prefix} after-u2", snaps[$"{prefix}-after-u2"], currentImage);
        }

        // Stage U3: U3a & U3b fail 3073; U3c & U3d FK-enforced join updates succeed
        using (var db = new WritableSqlFixture(currentImage))
        {
            ActionOutcome u3a = ExecAction(db, "UPDATE P INNER JOIN QAgg ON P.Pid = QAgg.Pid SET P.PVal = QAgg.Tot");
            Assert.False(u3a.Succeeded);
            Assert.Equal(3073, u3a.Failure!.Number);

            ActionOutcome u3b = ExecAction(db, "UPDATE P INNER JOIN (SELECT Pid, Sum(CAmt) AS Tot FROM C GROUP BY Pid) AS S ON P.Pid = S.Pid SET P.PVal = S.Tot");
            Assert.False(u3b.Succeeded);
            Assert.Equal(3073, u3b.Failure!.Number);

            ActionOutcome u3c = ActionExecutor.Execute("UPDATE P2 INNER JOIN C2 ON P2.Pid = C2.Pid SET C2.Pid = 2 WHERE C2.Cid = 10", db, options: 160, source: ActionErrorSource.Database);
            Assert.True(u3c.Succeeded, u3c.Failure?.ToString());
            Assert.Equal(1, u3c.RecordsAffected);

            ActionOutcome u3d = ActionExecutor.Execute("UPDATE P2 INNER JOIN C2 ON P2.Pid = C2.Pid SET C2.Pid = 2, P2.PName = 'X2_inc' WHERE C2.Cid = 10", db, options: 144, source: ActionErrorSource.Database);
            Assert.True(u3d.Succeeded, u3d.Failure?.ToString());
            Assert.Equal(1, u3d.RecordsAffected);

            var p2Rows = ReadRows(db, "SELECT Pid, PName FROM P2 ORDER BY Pid");
            Assert.Equal(["X1", "X2_inc"], p2Rows.Select(r => (string)r[1]!).ToArray());
            var c2Rows = ReadRows(db, "SELECT Cid, Pid, CTag FROM C2 ORDER BY Cid");
            Assert.Equal(2, (int)c2Rows[0][1]!);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            currentImage = db.Image.Snapshot();
            AssertNativeImageMatched($"r-q96 {prefix} after-u3", snaps[$"{prefix}-after-u3"], currentImage);
        }

        // Stage I1: permuted INSERT INTO Dst (ColB, ColA) SELECT ... + duplicate target column 3063
        using (var db = new WritableSqlFixture(currentImage))
        {
            ActionOutcome i1a = ExecAction(db, "INSERT INTO Dst (ColB, ColA) SELECT CStr(B + 100), CInt(Id) & '_' & A FROM Src ORDER BY Id");
            Assert.True(i1a.Succeeded, i1a.Failure?.ToString());
            Assert.Equal(2, i1a.RecordsAffected);

            ActionOutcome i1b = ExecAction(db, "INSERT INTO Dst (ColB, ColB) SELECT B, B FROM Src");
            Assert.False(i1b.Succeeded);
            Assert.Equal(3063, i1b.Failure!.Number);

            var dstRows = ReadRows(db, "SELECT AutoId, ColA, ColB, ColDef, ColNull FROM Dst ORDER BY AutoId");
            Assert.Equal(2, dstRows.Count);
            Assert.Equal([1, "1_alpha", 110, 77, null], dstRows[0]);
            Assert.Equal([2, "2_beta", 120, 77, null], dstRows[1]);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            currentImage = db.Image.Snapshot();
            AssertNativeImageMatched($"r-q96 {prefix} after-i1", snaps[$"{prefix}-after-i1"], currentImage);
        }

        // Stage M1: SELECT ... INTO MakeDst with all 9 scalar types + (B * 1.5) Decimal(28,1) + (A & '_x') Text(255) + Null Binary(510)
        using (var db = new WritableSqlFixture(currentImage))
        {
            ActionOutcome m1a = ExecAction(db, "SELECT Id, A, G, F, C, D, E, H, (B * 1.5) AS ExprDbl, (A & '_x') AS ExprTxt, Null AS NullOnly INTO MakeDst FROM Src ORDER BY Id");
            Assert.True(m1a.Succeeded, m1a.Failure?.ToString());
            Assert.Equal(2, m1a.RecordsAffected);

            ActionOutcome m1b = ExecAction(db, "SELECT Id INTO MakeDst FROM Src");
            Assert.False(m1b.Succeeded);
            Assert.Equal(3010, m1b.Failure!.Number);

            TableDefinition makeDst = db.Table("MakeDst")!;
            Assert.Equal(11, makeDst.Columns.Count);
            Assert.Equal(NativeTypes.Numeric, makeDst.Columns[7].TypeCode);
            Assert.Equal((byte)10, makeDst.Columns[7].NumericPrecision);
            Assert.Equal((byte)2, makeDst.Columns[7].NumericScale);
            Assert.True(makeDst.Columns[7].IsFixed);

            Assert.Equal(NativeTypes.Numeric, makeDst.Columns[8].TypeCode);
            Assert.Equal((byte)28, makeDst.Columns[8].NumericPrecision);
            Assert.Equal((byte)1, makeDst.Columns[8].NumericScale);
            Assert.False(makeDst.Columns[8].IsFixed);

            Assert.Equal(NativeTypes.Text, makeDst.Columns[9].TypeCode);
            Assert.Equal((ushort)510, makeDst.Columns[9].Length);

            Assert.Equal(NativeTypes.Binary, makeDst.Columns[10].TypeCode);
            Assert.Equal((ushort)510, makeDst.Columns[10].Length);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            currentImage = db.Image.Snapshot();
            Assert.Empty(Inspector.Inspect(currentImage, D).Problems);
            AssertNativeImageMatched($"r-q96 {prefix} after-m1", snaps[$"{prefix}-after-m1"], currentImage);
        }

        // Stage M2: empty SELECT ... INTO MakeEmpty WHERE 1=0
        using (var db = new WritableSqlFixture(currentImage))
        {
            ActionOutcome m2 = ExecAction(db, "SELECT Id, A, G, F, C, D, E, H, Null AS NullOnly INTO MakeEmpty FROM Src WHERE 1=0");
            Assert.True(m2.Succeeded, m2.Failure?.ToString());
            Assert.Equal(0, m2.RecordsAffected);

            TableDefinition makeEmpty = db.Table("MakeEmpty")!;
            Assert.Equal(9, makeEmpty.Columns.Count);
            Assert.Equal(0u, makeEmpty.RowCount);
            Assert.Equal(NativeTypes.Numeric, makeEmpty.Columns[7].TypeCode);
            Assert.Equal(NativeTypes.Binary, makeEmpty.Columns[8].TypeCode);
            Assert.Equal((ushort)510, makeEmpty.Columns[8].Length);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            byte[] afterM2 = db.Image.Snapshot();
            Assert.Empty(Inspector.Inspect(afterM2, D).Problems);
            AssertNativeImageMatched($"r-q96 {prefix} after-m2", snaps[$"{prefix}-after-m2"], afterM2);
        }
    }

    [Fact]
    public void Wave169_negative_boundaries_refuse_unrecorded_neighbours_cleanly()
    {
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using var db = new WritableSqlFixture(fresh);

        ExecSqlOk(db, "CREATE TABLE PInt (ID SMALLINT CONSTRAINT PK_PI PRIMARY KEY)");
        ExecSqlOk(db, "CREATE TABLE CInt (ID LONG CONSTRAINT PK_CI PRIMARY KEY, FI SMALLINT)");
        ExecSqlOk(db, "CREATE TABLE PNoPk (Pid LONG, PVal LONG)");
        ExecSqlOk(db, "CREATE TABLE CNoPk (Pid LONG, CTag TEXT(20))");
        ExecSqlOk(db, "INSERT INTO PNoPk VALUES (1, 10)");

        ulong ts = 0x40E6A56395C70000UL;
        // 1. DAO Integer relation with OnDeleteCascade stays refused (only plain 1-col empty is recorded)
        SchemaOutcome cascadeInt = db.OpenSchemaWriter(out _)!.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest("CInt", new NewForeignKey("R_Int_Casc", ["FI"], "PInt", ["ID"], OnDeleteCascade: true), SchemaRoute.Dao),
            ts,
            ts);
        Assert.False(cascadeInt.Succeeded);
        Assert.Null(cascadeInt.Refused?.Error);

        // 2. DAO 3609 inside BeginTrans stays refused
        Assert.Null(db.Workspace.BeginTrans());
        SchemaOutcome tx3609 = db.OpenSchemaWriter(out _)!.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest("CInt", new NewForeignKey("R_NoPk", ["FI"], "PNoPk", ["Pid"]), SchemaRoute.Dao),
            ts,
            ts);
        Assert.False(tx3609.Succeeded);
        Assert.Null(tx3609.Refused?.Error);
        Assert.True(db.Workspace.Rollback().Succeeded);

        // 3. LEFT JOIN assigning to a NULL-extended table without any PK/DisallowNull index stays NotModelled.NullExtendedUpdateTarget
        ActionOutcome nullExtNoPk = ExecAction(db, "UPDATE PNoPk LEFT JOIN CNoPk ON PNoPk.Pid = CNoPk.Pid SET CNoPk.CTag = 'x'");
        Assert.False(nullExtNoPk.Succeeded);
        Assert.Equal("NotModelled.NullExtendedUpdateTarget", nullExtNoPk.Failure!.NotModelled);

        // 4. LEFT JOIN where right-side join key IS the PK stays NotModelled.NullExtendedUpdateTarget (not false 3058)
        ExecSqlOk(db, "CREATE TABLE CJoinPk (Pid LONG CONSTRAINT PK_CJP PRIMARY KEY, CTag TEXT(20))");
        ActionOutcome nullExtJoinPk = ExecAction(db, "UPDATE PNoPk LEFT JOIN CJoinPk ON PNoPk.Pid = CJoinPk.Pid SET CJoinPk.CTag = 'x'");
        Assert.False(nullExtJoinPk.Succeeded);
        Assert.Equal("NotModelled.NullExtendedUpdateTarget", nullExtJoinPk.Failure!.NotModelled);

        // 5. Cross-reading 2-target INNER JOIN duplicate target stays NotModelled.DuplicateJoinedUpdateTarget (no stale read)
        ExecSqlOk(db, "CREATE TABLE P2T (Pid LONG CONSTRAINT PK_P2T PRIMARY KEY, PName TEXT(30))");
        ExecSqlOk(db, "CREATE TABLE C2T (Cid LONG CONSTRAINT PK_C2T PRIMARY KEY, Pid LONG, CTag TEXT(30))");
        ExecSqlOk(db, "INSERT INTO P2T VALUES (1, 'P1')");
        ExecSqlOk(db, "INSERT INTO C2T VALUES (10, 1, 'a')");
        ExecSqlOk(db, "INSERT INTO C2T VALUES (11, 1, 'b')");
        ActionOutcome crossReadDup = ExecAction(db, "UPDATE P2T INNER JOIN C2T ON P2T.Pid = C2T.Pid SET P2T.PName = 'U_' & C2T.CTag, C2T.CTag = P2T.PName & '_c'");
        Assert.False(crossReadDup.Succeeded);
        Assert.Equal("NotModelled.DuplicateJoinedUpdateTarget", crossReadDup.Failure!.NotModelled);

        // 6. DAO relation referencing a DESC parent unique index stays NotModelled (not false 3609)
        ExecSqlOk(db, "CREATE TABLE PDesc (ID LONG)");
        ExecSqlOk(db, "CREATE UNIQUE INDEX UX_PDesc ON PDesc (ID DESC)");
        SchemaOutcome descParent = db.OpenSchemaWriter(out _)!.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest("CInt", new NewForeignKey("R_Desc", ["ID"], "PDesc", ["ID"]), SchemaRoute.Dao),
            ts,
            ts);
        Assert.False(descParent.Succeeded);
        Assert.Null(descParent.Refused?.Error);

        // 7. DAO 3609 when MSysRelationships is empty stays NotModelled (unrecorded session state)
        SchemaOutcome empty3609 = db.OpenSchemaWriter(out _)!.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest("CInt", new NewForeignKey("R_Empty3609", ["ID"], "PNoPk", ["Pid"]), SchemaRoute.Dao),
            ts,
            ts);
        Assert.False(empty3609.Succeeded);
        Assert.Null(empty3609.Refused?.Error);
    }

    private static byte[] BuildPlaintextAce2010WithActiveCalculatedColumn()
    {
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using var db = new WritableSqlFixture(fresh);
        ulong ts = 0x40E6A56395C70000UL;
        SchemaOutcome create = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "TCalc",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("CalcV", NewFieldType.Long, Expression: "[ID] * 2"),
                ],
                SchemaRoute.Dao,
                RuleBinder: new ExpressionRuleBinder(db.Context)),
            ts,
            ts);
        Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
        db.OnSchemaPublished(create.ExtentPages);
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        return db.Image.Snapshot();
    }

    private static void AddRelationOk(WritableSqlFixture db, NewForeignKey fk, ulong ts)
    {
        SchemaOutcome outcome = db.OpenSchemaWriter(out _)!.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest(fk.ReferencedTable == "Child" ? "Child" : (db.Table("Child") is not null ? "Child" : "F"), fk, SchemaRoute.Dao),
            ts,
            ts);
        Assert.True(outcome.Succeeded, $"Expected relation '{fk.Name}' to succeed, got: {outcome.Refused?.Error} {outcome.Refused?.NotWritten} {outcome.Accepted.Detail}");
        db.OnSchemaPublished(outcome.ExtentPages);
    }

    private static void AddRelationError(WritableSqlFixture db, NewForeignKey fk, int expectedError)
    {
        string childTable = db.Table("Child") is not null ? "Child" : "F";
        SchemaOutcome outcome = db.OpenSchemaWriter(out _)!.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest(childTable, fk, SchemaRoute.Dao),
            0,
            0);
        Assert.False(outcome.Succeeded, $"Expected relation '{fk.Name}' to fail {expectedError}");
        Assert.Equal(expectedError, outcome.Refused?.Error);
        if (outcome.PublishedAny)
        {
            db.OnSchemaPublished(outcome.ExtentPages);
        }
    }

    private static void ExecSqlOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome outcome = ExecAction(db, sql);
        Assert.True(outcome.Succeeded, $"SQL '{sql}' failed: {outcome.Failure}");
    }

    private static ActionOutcome ExecAction(WritableSqlFixture db, string sql) =>
        ActionExecutor.Execute(sql, db, options: 128, source: ActionErrorSource.Database);

    private static List<object?[]> ReadRows(WritableSqlFixture db, string sql)
    {
        BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(bound);
        using (bound)
        using (SelectCursor? cursor = SelectCursor.Open(bound, db, ResultKind.Snapshot, null, out SqlFailure? openFail))
        {
            Assert.Null(openFail);
            var result = new List<object?[]>();
            for (MoveOutcome m = cursor!.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
            {
                var row = new object?[bound.Columns.Count];
                for (int c = 0; c < row.Length; c++)
                {
                    Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                    row[c] = (VarType)v.Vt switch
                    {
                        VarType.Null or VarType.Empty => null,
                        VarType.I4 => (int)v.Int64,
                        VarType.I2 => (short)v.Int64,
                        VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
                        VarType.Bool => (short)v.Int64 != 0,
                        VarType.R8 => v.Double,
                        _ => v.Vt,
                    };
                }
                result.Add(row);
            }
            return result;
        }
    }

    private static Dictionary<string, ulong> ReadObjectDates(byte[] image, string[] names)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail, readProperties: true)!;
        Assert.Null(fail);
        var dict = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
            dict[name] = entry.DateCreateBits!.Value;
        }
        return dict;
    }

    private static uint ReadCommitCounter(byte[] image) =>
        BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(D.Header.CommitCounter.Offset, 2));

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
}
