using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Evidence;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 158 Track 1 (<c>R-FMT-2</c>, <c>R-ENC-1</c>, <c>R-CAT-1</c>, <c>R-CRASH-1</c>, <c>W-04</c>, <c>W-05</c>, <c>W-07</c>):
/// <list type="bullet">
/// <item>End-to-end encrypted kept-page replay of
/// <c>evidence/r-q89-ready-gate/update-pwd-lval-chain-freeing-accdb-mdb</c> (<c>73f45197a5.a1</c>) on both Ace2010 AES
/// ACCDB (<c>accdb-p0</c> -&gt; <c>accdb-p1</c>) and Jet 4 RC4 MDB (<c>mdb-p0</c> -&gt; <c>mdb-p1</c>) with
/// <c>0</c>-finding <see cref="NativeImageComparison"/>.</item>
/// <item>End-to-end encrypted workload replay of <c>evidence/r-enc-link/update-pwd-accdb</c> (<c>a5b498d7f4.a1</c>) and
/// <c>evidence/r-enc-link/update-pwd-mdb</c> (<c>7675cf8363.a1</c>) covering cross-byte 32-page chain-freeing
/// reservations, subsequent chain-to-chain <c>UPDATE</c>s reusing the session extent, <c>DELETE</c>, and bulk
/// <c>INSERT ... SELECT</c> reclaiming freed interior LVAL pages to exact ACE byte lengths (<c>1,118,208 B</c> ACCDB,
/// <c>1,024,000 B</c> MDB) with <c>0</c>-finding standalone verification.</item>
/// <item>End-to-end kept-page replay of
/// <c>evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union</c> (<c>589e0df79e.a1</c>):
/// Jet 4 MDB <c>Fields.Delete</c>, <c>TableDef.Name</c> rename, <c>Relations.Append</c>, <c>Relations.Delete</c>,
/// saved <c>UNION</c>/<c>UNION ALL</c> <c>CreateQueryDef</c> reusing interior free page 33, plus <c>Ace2016</c>
/// (<c>BigInt</c>) and <c>Ace2019</c> (<c>DateTime2</c>) <c>NewPassword</c> set/clear (<c>05 00</c>/<c>06 00</c> -&gt;
/// <c>03 01</c>) with <c>0</c>-finding <see cref="NativeImageComparison"/> on every kept close snapshot.</item>
/// <item>Review #12 negative-boundary assertions keeping unrecorded neighbouring tuples refused by name.</item>
/// </list>
/// </summary>
public sealed class Wave158R89PwdLvalAndR76MdbCatalogTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string EncAccdbPwdSha = "a600315c68381483bc92930fd03bec53617bea16c059f904e3132f298815b610";
    private const string EncMdbPwdSha = "c396c631ea52e500d8de33bb4281f463f89886571eb084ff1510bca217174908";

    [Theory]
    [InlineData(".accdb", "accdb-p0", "accdb-p1", 52, 54, new[] { 45, 46, 48, 49 })]
    [InlineData(".mdb", "mdb-p0", "mdb-p1", 29, 31, new[] { 22, 23, 25, 26 })]
    public void R_q89_encrypted_accdb_and_mdb_lval_chain_freeing_matches_kept_pages_with_zero_findings(
        string suffix,
        string beforeLabel,
        string afterLabel,
        int expectedPagesBefore,
        int expectedPagesAfter,
        int[] freedLvalPages)
    {
        // evidence/r-q89-ready-gate/update-pwd-lval-chain-freeing-accdb-mdb (73f45197a5.a1)
        Dictionary<string, byte[]> snaps = ReadSnapshots(
            Path.Combine(
                "evidence",
                "r-q89-ready-gate",
                "update-pwd-lval-chain-freeing-accdb-mdb",
                "r-q89-ready-gate.update-pwd-lval-chain-freeing-accdb-mdb.73f45197a5.a1.json"),
            suffix);

        byte[] p0 = snaps[beforeLabel];
        byte[] p1 = snaps[afterLabel];
        Assert.Equal(expectedPagesBefore * D.PageSize, p0.Length);
        Assert.Equal(expectedPagesAfter * D.PageSize, p1.Length);

        string d3000 = new('d', 3000);
        using var db = new WritableSqlFixture((byte[])p0.Clone(), password: "pw");

        ActionOutcome upd = ActionExecutor.Execute($"UPDATE T SET M = '{d3000}' WHERE ID = 1", db, DbFailOnError);
        Assert.True(upd.Succeeded, upd.Failure?.ToString());
        Assert.Equal(1, upd.RecordsAffected);

        ActionOutcome del = ActionExecutor.Execute("DELETE FROM T WHERE ID = 2", db, DbFailOnError);
        Assert.True(del.Succeeded, del.Failure?.ToString());
        Assert.Equal(1, del.RecordsAffected);

        List<CapturedValue[]> rows = db.ReadSelect("SELECT ID, LEN(M) AS L, LEFT(M, 4) AS P FROM T ORDER BY ID");
        Assert.Equal(2, rows.Count);
        Assert.Equal("1", rows[0][0].Integer);
        Assert.Equal("3000", rows[0][1].Integer);
        Assert.Equal("dddd", rows[0][2].Text);
        Assert.Equal("3", rows[1][0].Integer);
        Assert.Equal("3000", rows[1][1].Integer);
        Assert.Equal("cccc", rows[1][2].Text);

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        byte[] candidate = db.Image.Snapshot();
        Assert.Equal(p1.Length, candidate.Length);

        // Freed LVAL chain pages are NOT rewritten on disk (only cleared in global map page 1 + table LV owned map).
        foreach (int freedPage in freedLvalPages)
        {
            Assert.True(
                p0.AsSpan(freedPage * D.PageSize, D.PageSize).SequenceEqual(candidate.AsSpan(freedPage * D.PageSize, D.PageSize)),
                $"Freed LVAL page {freedPage} should retain its exact original encrypted bytes on disk.");
        }

        AssertNativeImageMatched(
            $"r-q89 {afterLabel}",
            p1,
            candidate,
            new NativeImageInspectionOptions(Passwords: ["pw"]));
    }

    [Theory]
    [InlineData("ACCDB", EncAccdbPwdSha, 183, 273)]
    [InlineData("MDB", EncMdbPwdSha, 160, 250)]
    public void R_enc_link_update_pwd_accdb_and_mdb_workloads_match_ace_lengths_readbacks_and_verify_clean(
        string label,
        string sha256,
        int expectedPagesBefore,
        int expectedPagesAfter)
    {
        // evidence/r-enc-link/update-pwd-accdb (a5b498d7f4.a1) & evidence/r-enc-link/update-pwd-mdb (7675cf8363.a1)
        byte[] finalSnap;
        using (var db = new WritableSqlFixture(sha256, password: "secret1"))
        {
            Assert.Equal((ulong)expectedPagesBefore, db.PageCount);

            List<CapturedValue[]> pre = db.ReadSelect("SELECT COUNT(*) AS N, SUM(LEN(M)) AS LM, MAX(ID) AS MX FROM T");
            Assert.Single(pre);
            Assert.Equal("64", pre[0][0].Integer);
            Assert.Equal("192000", pre[0][1].Display);
            Assert.Equal("64", pre[0][2].Integer);

            string[] stmts =
            [
                $"UPDATE T SET S = 'edited-first', M = '{new string('a', 3000)}' WHERE ID = 1",
                $"UPDATE T SET S = 'edited-middle', M = '{new string('b', 3000)}' WHERE ID = 32",
                $"UPDATE T SET S = 'edited-last', M = '{new string('c', 3000)}' WHERE ID = 64",
                $"INSERT INTO T (ID, S, M) VALUES (100, 'inserted', '{new string('d', 6000)}')",
                "DELETE FROM T WHERE ID BETWEEN 10 AND 20",
                "INSERT INTO T (ID, S, M) SELECT ID + 1000, 'z' & ID, M FROM T",
            ];
            int[] expectedAffected = [1, 1, 1, 1, 11, 54];
            for (int i = 0; i < stmts.Length; i++)
            {
                ActionOutcome res = ActionExecutor.Execute(stmts[i], db, DbFailOnError);
                Assert.True(res.Succeeded, $"{label} stmt[{i}] failed: {res.Failure}");
                Assert.Equal(expectedAffected[i], res.RecordsAffected);
            }

            AssertPostEditReadbacks(db);

            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            finalSnap = db.Image.Snapshot();
        }

        Assert.Equal(expectedPagesAfter * D.PageSize, finalSnap.Length);

        // Reopen with password to verify encrypted persistence and readback parity.
        using (var reopened = new WritableSqlFixture((byte[])finalSnap.Clone(), readOnly: true, password: "secret1"))
        {
            AssertPostEditReadbacks(reopened);
        }

        NativeImageReport standalone = NativeImageInspector.VerifyStandalone(
            finalSnap,
            D,
            new NativeImageInspectionOptions(Passwords: ["secret1"]));
        Assert.True(
            standalone.IsValid && standalone.Findings.Count == 0,
            $"{label} standalone findings: " + string.Join("; ", standalone.Findings.Take(10).Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
    }

    [Fact]
    public void R_q76_jet4_mdb_ddl_fields_delete_rename_relations_and_union_matches_all_kept_snapshots_with_zero_findings()
    {
        // evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union (589e0df79e.a1 calls 22-123)
        string recPath = Path.Combine(
            "evidence",
            "r-q76-lab-ready-gate",
            "jet4-mdb-ddl-fields-delete-rename-relations-and-union",
            "r-q76-lab-ready-gate.jet4-mdb-ddl-fields-delete-rename-relations-and-union.589e0df79e.a1.json");
        Dictionary<string, byte[]> snaps = ReadSnapshots(recPath, "q76-jet4.mdb");

        byte[] current = (byte[])snaps["after-mdb-setup-close"].Clone();

        // Step 1 (calls 26-40): Fields.Delete("Tag") on MdbScratch -> after-mdb-fields-delete-close
        using (var db = new WritableSqlFixture((byte[])current.Clone()))
        {
            ulong dt = ReadObjectDateUpdate(snaps["after-mdb-fields-delete-close"], "MdbScratch");
            SchemaOutcome delCol = db.OpenSchemaWriter(out _)!.AlterDropColumn(
                db.Workspace,
                new AlterDropColumnRequest("MdbScratch", "Tag", SchemaRoute.Dao),
                dt);
            Assert.True(delCol.Succeeded, delCol.Refused?.NotWritten ?? delCol.Accepted.Detail);
            db.OnSchemaPublished(delCol.ExtentPages);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            current = db.Image.Snapshot();
            AssertNativeImageMatched("r-q76 after-mdb-fields-delete-close", snaps["after-mdb-fields-delete-close"], current);
        }

        // Step 2 (calls 44-56): TableDef.Name = "MdbScratchRenamed" -> after-mdb-rename-close
        using (var db = new WritableSqlFixture((byte[])current.Clone()))
        {
            ulong dt = ReadObjectDateUpdate(snaps["after-mdb-rename-close"], "MdbScratchRenamed");
            SchemaOutcome ren = db.OpenSchemaWriter(out _)!.RenameTable(
                db.Workspace,
                new RenameTableRequest("MdbScratch", "MdbScratchRenamed", SchemaRoute.Dao),
                dt);
            Assert.True(ren.Succeeded, ren.Refused?.NotWritten ?? ren.Accepted.Detail);
            db.OnSchemaPublished(ren.ExtentPages);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            current = db.Image.Snapshot();
            AssertNativeImageMatched("r-q76 after-mdb-rename-close", snaps["after-mdb-rename-close"], current);
        }

        // Step 3 (calls 60-82): CREATE TABLE MdbP, MdbC + INSERT + CreateRelation("FK_MC_MP", ..., dbRelationDeleteCascade) -> after-mdb-rel-create-close
        using (var db = new WritableSqlFixture((byte[])current.Clone()))
        {
            db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-mdb-rel-create-close"], "MdbP");
            Assert.True(ActionExecutor.Execute("CREATE TABLE MdbP (PId LONG CONSTRAINT PK_MP PRIMARY KEY, PName TEXT(20))", db, DbFailOnError).Succeeded);

            db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-mdb-rel-create-close"], "MdbC");
            Assert.True(ActionExecutor.Execute("CREATE TABLE MdbC (CId LONG CONSTRAINT PK_MC PRIMARY KEY, PId LONG, CNote TEXT(20))", db, DbFailOnError).Succeeded);

            Assert.True(ActionExecutor.Execute("INSERT INTO MdbP VALUES (1, 'Parent1')", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO MdbC VALUES (10, 1, 'Child1')", db, DbFailOnError).Succeeded);

            ulong dtRel = ReadObjectDateUpdate(snaps["after-mdb-rel-create-close"], "MdbC");
            SchemaOutcome addRel = db.OpenSchemaWriter(out _)!.AddForeignKey(
                db.Workspace,
                new AddForeignKeyRequest("MdbC", new NewForeignKey("FK_MC_MP", ["PId"], "MdbP", ["PId"], OnDeleteCascade: true), SchemaRoute.Dao),
                dtRel,
                dtRel);
            Assert.True(addRel.Succeeded, addRel.Refused?.NotWritten ?? addRel.Accepted.Detail);
            db.OnSchemaPublished(addRel.ExtentPages);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            current = db.Image.Snapshot();
            AssertNativeImageMatched("r-q76 after-mdb-rel-create-close", snaps["after-mdb-rel-create-close"], current);
        }

        // Step 4 (calls 86-96): Relations.Delete("FK_MC_MP") -> after-mdb-rel-delete-close (leaves page 33 free inside 34-page file)
        using (var db = new WritableSqlFixture((byte[])current.Clone()))
        {
            ulong dt = ReadObjectDateUpdate(snaps["after-mdb-rel-delete-close"], "MdbC");
            SchemaOutcome delRel = db.OpenSchemaWriter(out _)!.DeleteRelation(
                db.Workspace,
                new DeleteRelationRequest("FK_MC_MP", SchemaRoute.Dao),
                dt);
            Assert.True(delRel.Succeeded, delRel.Refused?.NotWritten ?? delRel.Accepted.Detail);
            db.OnSchemaPublished(delRel.ExtentPages);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            current = db.Image.Snapshot();
            AssertNativeImageMatched("r-q76 after-mdb-rel-delete-close", snaps["after-mdb-rel-delete-close"], current);
        }

        // Step 5 (calls 100-122): INSERT orphan into MdbC + CreateQueryDef(QUnion, QUnionAll) reusing interior free page 33 -> after-mdb-union-qdef-close
        using (var db = new WritableSqlFixture((byte[])current.Clone()))
        {
            ActionOutcome insOrphan = ActionExecutor.Execute("INSERT INTO MdbC VALUES (11, 999, 'orphan')", db, DbFailOnError);
            Assert.True(insOrphan.Succeeded, insOrphan.Failure?.ToString());

            foreach ((string qName, string qSql) in new[]
            {
                ("QUnion", "SELECT PId AS Id, PName AS Label FROM MdbP UNION SELECT CId, CNote FROM MdbC ORDER BY 1"),
                ("QUnionAll", "SELECT PId AS Id, PName AS Label FROM MdbP UNION ALL SELECT CId, CNote FROM MdbC ORDER BY 1"),
            })
            {
                QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(qSql, connect: null);
                Assert.True(compiled.Succeeded, compiled.Failure?.ToString());
                Assert.Equal(QueryFamily.Union, compiled.Family);

                ulong dt = ReadObjectDateUpdate(snaps["after-mdb-union-qdef-close"], qName);
                SchemaOutcome created = db.OpenSchemaWriter(out _)!.CreateQueryDef(
                    db.Workspace,
                    new CreateQueryDefRequest(qName, compiled.Family, compiled.Rows!),
                    dt,
                    dt,
                    out _);
                Assert.True(created.Succeeded, $"{qName}: {created.Refused?.NotWritten ?? created.Accepted.Detail}");
                db.OnSchemaPublished(created.ExtentPages);
            }

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            current = db.Image.Snapshot();
            Assert.Equal(snaps["after-mdb-union-qdef-close"].Length, current.Length);
            AssertNativeImageMatched("r-q76 after-mdb-union-qdef-close", snaps["after-mdb-union-qdef-close"], current);
        }

        // Step 6 (calls 112-122): Reopen read-only and verify QUnion & QUnionAll readback rows.
        using (var reopened = new WritableSqlFixture((byte[])current.Clone(), readOnly: true))
        {
            foreach (string qName in new[] { "QUnion", "QUnionAll" })
            {
                SavedQuery saved = Assert.Single(
                    QueryCatalog.Read(reopened.Cache, D, reopened.Catalog, reopened.PageCount, out _)!.Queries,
                    q => string.Equals(q.Name, qName, StringComparison.OrdinalIgnoreCase));
                RenderedSql rendered = QuerySql.Render(saved);
                Assert.Null(rendered.NotModelled);
                List<CapturedValue[]> rows = reopened.ReadSelect(rendered.Text!);
                Assert.Equal(3, rows.Count);
                Assert.Equal("1", rows[0][0].Integer);
                Assert.Equal("Parent1", rows[0][1].Text);
                Assert.Equal("10", rows[1][0].Integer);
                Assert.Equal("Child1", rows[1][1].Text);
                Assert.Equal("11", rows[2][0].Integer);
                Assert.Equal("orphan", rows[2][1].Text);
            }
        }
    }

    [Theory]
    [InlineData("q76-ace2016-pwd.accdb", "after-ace16-before-pwd-close", "after-ace16-set-pwd-close", "after-ace16-clear-pwd-close", FileFormat.Ace2016, "SELECT Id, B FROM T16")]
    [InlineData("q76-ace2019-pwd.accdb", "after-ace19-before-pwd-close", "after-ace19-set-pwd-close", "after-ace19-clear-pwd-close", FileFormat.Ace2019, "SELECT Id, D FROM T19")]
    public void R_q76_ace2016_and_ace2019_newpassword_set_and_clear_match_kept_snapshots_with_zero_findings(
        string fileSuffix,
        string beforeLabel,
        string setLabel,
        string clearLabel,
        FileFormat initialFormat,
        string verifySql)
    {
        // evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union (589e0df79e.a1 calls 129-186)
        string recPath = Path.Combine(
            "evidence",
            "r-q76-lab-ready-gate",
            "jet4-mdb-ddl-fields-delete-rename-relations-and-union",
            "r-q76-lab-ready-gate.jet4-mdb-ddl-fields-delete-rename-relations-and-union.589e0df79e.a1.json");
        Dictionary<string, byte[]> snaps = ReadSnapshots(recPath, fileSuffix);

        byte[] before = snaps[beforeLabel];
        Assert.Equal(initialFormat, DatabaseProtection.Inspect(before.AsSpan(0, D.PageSize), D)!.Profile.Format);

        byte[] afterSet;
        using (var dbSet = new WritableSqlFixture((byte[])before.Clone(), exclusive: true))
        {
            NewPasswordOutcome setOut = DatabasePasswordService.ChangePassword(
                dbSet.Cache,
                dbSet.Workspace,
                dbSet.Catalog,
                dbSet.PageCount,
                D,
                readOnly: false,
                exclusiveSession: true,
                oldPassword: "",
                newPassword: "pw",
                encryptedFile: dbSet.EncryptedFile);
            Assert.True(setOut.Succeeded, setOut.NotModelledDetail ?? setOut.ErrorDescription ?? setOut.Accepted.Detail);
            Assert.Equal(MutationOpen.None, dbSet.Workspace.PublishCloseCommit(dbSet.Cache).Open);
            afterSet = dbSet.Image.Snapshot();
        }

        Assert.Equal((byte)0x03, afterSet[0x14]);
        Assert.Equal((byte)0x01, afterSet[0x15]);
        AssertNativeImageMatched(
            $"r-q76 {setLabel}",
            snaps[setLabel],
            afterSet,
            new NativeImageInspectionOptions(Passwords: ["pw"]));

        byte[] afterClear;
        using (var dbClear = new WritableSqlFixture((byte[])afterSet.Clone(), exclusive: true, password: "pw"))
        {
            NewPasswordOutcome clearOut = DatabasePasswordService.ChangePassword(
                dbClear.Cache,
                dbClear.Workspace,
                dbClear.Catalog,
                dbClear.PageCount,
                D,
                readOnly: false,
                exclusiveSession: true,
                oldPassword: "pw",
                newPassword: "",
                encryptedFile: dbClear.EncryptedFile);
            Assert.True(clearOut.Succeeded, clearOut.NotModelledDetail ?? clearOut.ErrorDescription ?? clearOut.Accepted.Detail);
            Assert.Equal(MutationOpen.None, dbClear.Workspace.PublishCloseCommit(dbClear.Cache).Open);
            afterClear = dbClear.Image.Snapshot();
        }

        Assert.Equal((byte)0x03, afterClear[0x14]);
        Assert.Equal((byte)0x01, afterClear[0x15]);
        AssertNativeImageMatched($"r-q76 {clearLabel}", snaps[clearLabel], afterClear);

        // Verify post-clear readback of BigInt (T16) / DateTime2 (T19) under the 03 01 header.
        using var verifyDb = new WritableSqlFixture((byte[])afterClear.Clone(), readOnly: true);
        if (initialFormat == FileFormat.Ace2016)
        {
            List<CapturedValue[]> rows = verifyDb.ReadSelect(verifySql);
            Assert.Single(rows);
            Assert.Equal("1", rows[0][0].Integer);
            Assert.Equal("9000000000", rows[0][1].Integer);
        }
        else
        {
            TableDefinition t19 = verifyDb.Table("T19")!;
            using TableCursor cur = TableCursor.Open(new PageSource(verifyDb.Cache), D, t19, verifyDb.PageCount, 0, out _)!;
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            FieldResult id = cur.Read(t19.FindColumn("Id")!);
            Assert.True(id.Succeeded);
            Assert.Equal(1L, id.Value.Integer);
            FieldResult dt2 = cur.Read(t19.FindColumn("D")!);
            Assert.True(dt2.Succeeded);
            Assert.Equal(NativeKind.ExtendedDateTime, dt2.Value.Kind);
            Assert.Equal("0000000000000739679:0000000495011234567:7\0", System.Text.Encoding.ASCII.GetString(dt2.Value.Bytes!));
        }
    }

    [Fact]
    public void Negative_boundaries_refuse_unrecorded_mdb_querydef_and_lval_chain_neighbours_by_name()
    {
        string q76Path = Path.Combine(
            "evidence",
            "r-q76-lab-ready-gate",
            "jet4-mdb-ddl-fields-delete-rename-relations-and-union",
            "r-q76-lab-ready-gate.jet4-mdb-ddl-fields-delete-rename-relations-and-union.589e0df79e.a1.json");
        byte[] mdbWithInteriorFree = ReadSnapshots(q76Path, "q76-jet4.mdb")["after-mdb-rel-delete-close"];

        // 1. Non-UNION Jet 4 MDB CreateQueryDef when a free page lies inside the file extent stays refused by name.
        using (var db = new WritableSqlFixture((byte[])mdbWithInteriorFree.Clone()))
        {
            QueryDefinitionCompilation sel = QueryDefinitionCompiler.Compile("SELECT PId FROM MdbP", connect: null);
            Assert.True(sel.Succeeded);
            SchemaOutcome res = db.OpenSchemaWriter(out _)!.CreateQueryDef(
                db.Workspace,
                new CreateQueryDefRequest("QSelInterior", sel.Family, sel.Rows!),
                0,
                0,
                out _);
            Assert.False(res.Succeeded);
            Assert.Equal(MutationOpen.Publication, res.Accepted.Open);
            Assert.Contains("lies inside the file extent", res.Accepted.Detail);
        }

        // 2. Exclusive Jet 4 MDB UNION CreateQueryDef when a free page lies inside the file extent stays refused by name.
        using (var dbExcl = new WritableSqlFixture((byte[])mdbWithInteriorFree.Clone(), exclusive: true))
        {
            QueryDefinitionCompilation un = QueryDefinitionCompiler.Compile("SELECT PId FROM MdbP UNION SELECT CId FROM MdbC", connect: null);
            Assert.True(un.Succeeded);
            SchemaOutcome res = dbExcl.OpenSchemaWriter(out _)!.CreateQueryDef(
                dbExcl.Workspace,
                new CreateQueryDefRequest("QUnionExcl", un.Family, un.Rows!),
                0,
                0,
                out _);
            Assert.False(res.Succeeded);
            Assert.Equal(MutationOpen.Publication, res.Accepted.Open);
            Assert.Contains("lies inside the file extent", res.Accepted.Detail);
        }

        // 3. Chain-to-Null SQL UPDATE in a session that already holds an allocating chain-freeing extent stays refused by name.
        using (var dbPwd = new WritableSqlFixture(EncMdbPwdSha, password: "secret1"))
        {
            ActionOutcome first = ActionExecutor.Execute($"UPDATE T SET M = '{new string('a', 3000)}' WHERE ID = 1", dbPwd, DbFailOnError);
            Assert.True(first.Succeeded, first.Failure?.ToString());

            ActionOutcome secondNull = ActionExecutor.Execute("UPDATE T SET M = NULL WHERE ID = 32", dbPwd, DbFailOnError);
            Assert.False(secondNull.Succeeded);
            Assert.Contains("earlier allocation, free, or page-1 reservation", secondNull.Failure?.Message ?? "");
        }

        // 4. Single multi-row chain-freeing SQL UPDATE (WHERE ID IN (1, 2)) stays refused by name on row 2
        // (Gate 4 Finding 3a: records only show separate single-row chain-freeing UPDATEs).
        using (var dbMulti = new WritableSqlFixture(EncMdbPwdSha, password: "secret1"))
        {
            ActionOutcome multi = ActionExecutor.Execute($"UPDATE T SET M = '{new string('x', 3000)}' WHERE ID IN (1, 2)", dbMulti, DbFailOnError);
            Assert.False(multi.Succeeded);
            Assert.Contains("earlier allocation, free, or page-1 reservation", multi.Failure?.Message ?? "");
        }

        // 5. Multi-row INSERT ... SELECT starting after the first reusable 32-page extent is completely exhausted
        // (_sessionReservedExtent empty, HasReusableExtentSession == true) publishes cleanly without false
        // SharedRollbackExtent conflict (Gate 4 Finding 1).
        using (var dbExhausted = new WritableSqlFixture(EncMdbPwdSha, password: "secret1"))
        {
            // EncMdbPwdSha starts at 160 pages (byte 20 bit 0 -> 32-page block [160..191]).
            // First UPDATE allocates 160,161 and reserves 162..191 (30 pages).
            // Insert 10 rows × 3-page 6,000-char memos = 30 pages -> exhausts 162..191 completely!
            Assert.True(ActionExecutor.Execute($"UPDATE T SET M = '{new string('a', 3000)}' WHERE ID = 1", dbExhausted, DbFailOnError).Succeeded);
            string m6000 = new('e', 6000);
            for (int k = 0; k < 10; k++)
            {
                ActionOutcome fill = ActionExecutor.Execute($"INSERT INTO T (ID, S, M) VALUES ({200 + k}, 'fill{k}', '{m6000}')", dbExhausted, DbFailOnError);
                Assert.True(fill.Succeeded, $"fill[{k}]: {fill.Failure}");
            }
            Assert.Empty(dbExhausted.Workspace.SessionReservedPages(dbExhausted.Cache));
            Assert.True(dbExhausted.Workspace.HasReusableExtentSession(dbExhausted.Cache));

            ActionOutcome bulk = ActionExecutor.Execute("INSERT INTO T (ID, S, M) SELECT ID + 2000, 'b' & ID, M FROM T WHERE ID <= 10", dbExhausted, DbFailOnError);
            Assert.True(bulk.Succeeded, $"bulk after exhausted extent failed: {bulk.Failure}");
            Assert.Equal(10, bulk.RecordsAffected);

            Assert.Equal(MutationOpen.None, dbExhausted.Workspace.PublishCloseCommit(dbExhausted.Cache).Open);
            NativeImageReport rep = NativeImageInspector.VerifyStandalone(
                dbExhausted.Image.Snapshot(),
                D,
                new NativeImageInspectionOptions(Passwords: ["secret1"]));
            Assert.True(rep.IsValid && rep.Findings.Count == 0, string.Join("; ", rep.Findings.Take(10).Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        }
    }

    private static void AssertPostEditReadbacks(WritableSqlFixture db)
    {
        List<CapturedValue[]> agg = db.ReadSelect("SELECT COUNT(*) AS N, SUM(LEN(M)) AS LM, MAX(ID) AS MX FROM T");
        Assert.Single(agg);
        Assert.Equal("108", agg[0][0].Integer);
        Assert.Equal("330000", agg[0][1].Display);
        Assert.Equal("1100", agg[0][2].Integer);

        List<CapturedValue[]> uRows = db.ReadSelect("SELECT K, TID FROM U ORDER BY K");
        Assert.Equal(2, uRows.Count);
        Assert.Equal("Bä€", uRows[0][0].Text);
        Assert.Equal("2", uRows[0][1].Integer);
        Assert.Equal("k1", uRows[1][0].Text);
        Assert.Equal("1", uRows[1][1].Integer);
    }

    private static void AssertNativeImageMatched(
        string label,
        byte[] oracleBytes,
        byte[] candidateBytes,
        NativeImageInspectionOptions? options = null)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D, options: options);
        if (verdict.Status != ComparisonStatus.Matched || verdict.Findings.Count > 0)
        {
            string details = string.Join(
                Environment.NewLine,
                verdict.Findings.Take(20).Select(f => $"  [{f.View}/{f.Severity}] {f.Code} @ {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})"));
            Assert.Fail($"{label}: NativeImageComparison returned {verdict.Status} with {verdict.Findings.Count} finding(s):{Environment.NewLine}{details}");
        }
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
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.OrdinalIgnoreCase))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }

    private static Dictionary<string, byte[]> ReadSnapshots(string relRecordPath, string pathSuffix)
    {
        string recordPath = Path.Combine(RepoRoot(), relRecordPath);
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? lastLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files" && ev.TryGetProperty("label", out JsonElement labelEl))
            {
                lastLabel = labelEl.GetString();
            }
            else if (kind == "handle"
                && lastLabel is not null
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(pathSuffix, StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && !snapshots.ContainsKey(lastLabel))
            {
                snapshots[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return snapshots;
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
