using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 178 Track 1 (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>W-07</c>):
/// <list type="bullet">
/// <item>Shared ADO <c>ALTER TABLE ... ADD CONSTRAINT ... CHECK (...)</c> appending <c>CheckConstraints</c> onto an
/// existing single shared <c>MSysObjects.LvProp</c> free-map LVAL page (ACCDB and Jet 4 MDB) plus same-session
/// <c>CREATE TABLE ... WITH COMPRESSION</c> + <c>INSERT</c> verified against all four frozen artifacts from
/// <c>evidence/r-oledb-odbc/create-accdb</c> (<c>da5b2f3076.a1</c>), <c>evidence/r-oledb-odbc/create-mdb</c>
/// (<c>9313b42430.a1</c>), <c>evidence/r-oledb-odbc/create-v2-accdb</c> (<c>551b9eab3f.a1</c>), and
/// <c>evidence/r-oledb-odbc/create-v2-mdb</c> (<c>9cf03f6cfa.a1</c>).</item>
/// <item>Exclusive Jet 4 MDB <see cref="SchemaWriter.SetTableAttributes"/> with <c>dbHiddenObject = 1</c> verified
/// against frozen <c>r-fix-cat-txn-catalog-mdb.mdb</c> from <c>evidence/r-fix-cat-txn/create-catalog-mdb</c>
/// (<c>9f4fcccda2.a1</c> call 19).</item>
/// <item>Negative-boundary tests confirming unrecorded neighbours (including Targets 2 and 4 unrecorded rollback
/// bytes) stay refused by name.</item>
/// </list>
/// </summary>
public sealed class Wave178CatalogOledbCheckAndTxnDdlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const ulong FixedDateBits = 0x40E6A1AC0ADD4C9Ful;
    private const string ROledbOdbcAccdbSha = "db670a316a8bb69b6827d8670b76c3881f47a3b61d8399c2a320fddcf3301e40";
    private const string ROledbOdbcMdbSha = "d6fc05027381d1ce754b7bf67f444a3cd19712b62354cbbe8587924f6835c77f";
    private const string ROledbOdbcV2AccdbSha = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";
    private const string ROledbOdbcV2MdbSha = "7bd7ceb48b5ea4897446fa758617b0f44b31a4aa4fe744c07dcb05ddbc8a523c";
    private const string RFixCatTxnCatalogAccdbSha = "8b9d747784bb0ba8aa6f6b9774732b20fdcab1b6ae1dfad475c6a051bb572aa8";
    private const string RFixCatTxnCatalogMdbSha = "0ef9e9311c0dedb4b95fecb9f134e898a78a9157f3f84590661923a2fd3b7cfb";
    private const string RTxn1bMainAccdbSha = "cde7b712cc54e824851b29bf6e711b875a9018edb83b623b81a13a3798799ddb";

    // =========================================================================
    // 1. Target 1: r-oledb-odbc/create-accdb / create-mdb / create-v2-accdb / create-v2-mdb
    // =========================================================================

    [Theory]
    [InlineData(false, ROledbOdbcAccdbSha)]
    [InlineData(true, ROledbOdbcMdbSha)]
    [InlineData(false, ROledbOdbcV2AccdbSha)]
    [InlineData(true, ROledbOdbcV2MdbSha)]
    public void Shared_ado_add_check_constraint_reuses_single_msysobjects_lvprop_lval_page_and_matches_oledb_artifacts(
        bool isJet4Mdb,
        string referenceArtifactSha)
    {
        // Reference Req LvProp bytes and 0xE02 counter from all four frozen r-oledb-odbc artifacts
        // (evidence/r-oledb-odbc/create-accdb da5b2f3076.a1, evidence/r-oledb-odbc/create-mdb 9313b42430.a1,
        // evidence/r-oledb-odbc/create-v2-accdb 551b9eab3f.a1, evidence/r-oledb-odbc/create-v2-mdb 9cf03f6cfa.a1).
        byte[] referenceReqLvProp;
        ushort referenceCounter;
        using (var refDb = new WritableSqlFixture(referenceArtifactSha, readOnly: true))
        {
            referenceReqLvProp = ReadObjectLvPropBytes(refDb, "Req");
            Assert.Equal(139, referenceReqLvProp.Length);
            referenceCounter = BitConverter.ToUInt16(refDb.Image.Snapshot(), 0xE02);
        }

        // Phase 1 (exclusive DAO CreateDatabase setup, matching calls 4..134):
        // create Items with 3 NOT NULL columns (populates MSysObjects.LvProp FreeMap with 1 shared LVAL page),
        // create Req (ID PK, R TEXT(5) NOT NULL -> Inline LvProp, V LONG), and insert (1, 'r1', 5).
        byte[] afterDaoClose;
        byte[] freshDb = SynthesizeEmptyDb(isJet4Mdb);
        using (var daoDb = new WritableSqlFixture(freshDb, exclusive: true) { DateBitsProvider = () => FixedDateBits })
        {
            ExecOk(daoDb, "CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY, ColOne TEXT(50) NOT NULL, ColTwo TEXT(50) NOT NULL, ColThree TEXT(50) NOT NULL)", ActionErrorSource.Database);
            ExecOk(daoDb, "CREATE TABLE Req (ID LONG CONSTRAINT PK_Req PRIMARY KEY, R TEXT(5) NOT NULL, V LONG)", ActionErrorSource.Database);
            ExecOk(daoDb, "INSERT INTO Req VALUES (1, 'r1', 5)", ActionErrorSource.Database);

            if (daoDb.Workspace.NeedsCloseCommit(daoDb.Cache))
            {
                Assert.Equal(MutationOpen.None, daoDb.Workspace.PublishCloseCommit(daoDb.Cache).Open);
            }
            afterDaoClose = daoDb.Image.Snapshot();
            Assert.Equal((ushort)0x0100, BitConverter.ToUInt16(afterDaoClose, 0xE02));
        }

        // Phase 2 (fresh shared ADO session, matching calls 144..152):
        byte[] afterAdoClose;
        using (var adoDb = new WritableSqlFixture((byte[])afterDaoClose.Clone(), exclusive: false) { DateBitsProvider = () => FixedDateBits })
        {
            IReadOnlyList<uint> freeBefore = ReadLvPropFreePages(adoDb);
            uint sharedLvalPage = Assert.Single(freeBefore);
            ulong pagesBeforeCheck = adoDb.PageCount;

            // Call 146: ALTER TABLE Req ADD CONSTRAINT CK_Req_V CHECK (V >= 0)
            ExecOk(adoDb, "ALTER TABLE Req ADD CONSTRAINT CK_Req_V CHECK (V >= 0)", ActionErrorSource.Ado);

            // Reused the existing shared MSysObjects.LvProp LVAL page with 0 pages allocated.
            Assert.Equal(pagesBeforeCheck, adoDb.PageCount);
            Assert.Equal([sharedLvalPage], ReadLvPropFreePages(adoDb));
            LongValuePlan reqPlan = ReadObjectLvPropPlan(adoDb, "Req");
            Assert.Equal(LongValueForm.SingleRow, reqPlan.Form);
            Assert.Equal(sharedLvalPage, reqPlan.First.Page);
            Assert.Equal(referenceReqLvProp, ReadObjectLvPropBytes(adoDb, "Req"));

            // CK_Req_V catalog entry exists with recorded Type=9, ParentId=0x0F000003, Flags=0x10000000.
            CatalogEntry ckEntry = Assert.Single(adoDb.Catalog.Entries, e => e.Name == "CK_Req_V");
            Assert.Equal(CheckConstraintCatalog.ObjectType, ckEntry.Type);
            Assert.Equal(CheckConstraintCatalog.RecordedParentId, ckEntry.ParentId);
            Assert.Equal(CheckConstraintCatalog.RecordedFlags, ckEntry.Flags);

            if (!isJet4Mdb)
            {
                // Calls 147..148 on ACCDB (create-accdb & create-v2-accdb):
                // CREATE TABLE Cmp ... WITH COMPRESSION + INSERT INTO Cmp.
                ExecOk(
                    adoDb,
                    "CREATE TABLE Cmp (ID LONG CONSTRAINT PK_Cmp PRIMARY KEY, Txt TEXT(100) WITH COMPRESSION, M MEMO WITH COMPRESSION)",
                    ActionErrorSource.Ado);
                TableDefinition cmp = adoDb.Table("Cmp")!;
                Assert.Equal((byte)0x01, cmp.Columns.First(c => c.Name == "Txt").ExtendedFlags);
                Assert.Equal((byte)0x01, cmp.Columns.First(c => c.Name == "M").ExtendedFlags);

                ActionOutcome insCmp = ActionExecutor.Execute(
                    "INSERT INTO Cmp VALUES (1, 'compressed text', 'compressed memo')",
                    adoDb,
                    DbFailOnError,
                    source: ActionErrorSource.Ado);
                Assert.True(insCmp.Succeeded, $"INSERT INTO Cmp failed: {insCmp.Failure}");
                Assert.Equal(1, insCmp.RecordsAffected);

                List<CapturedValue[]> cmpRows = adoDb.ReadSelect("SELECT ID, Txt, M FROM Cmp");
                CapturedValue[] row = Assert.Single(cmpRows);
                Assert.Equal("1", row[0].Integer);
                Assert.Equal("compressed text", row[1].Text);
                Assert.Equal("compressed memo", row[2].Text);
            }

            Assert.True(adoDb.Workspace.NeedsCloseCommit(adoDb.Cache));
            Assert.Equal(MutationOpen.None, adoDb.Workspace.PublishCloseCommit(adoDb.Cache).Open);
            afterAdoClose = adoDb.Image.Snapshot();

            // Exact page-0 0xE02 match against frozen artifacts: 0x0102 on MDB, 0x0104 on ACCDB.
            Assert.Equal(referenceCounter, BitConverter.ToUInt16(afterAdoClose, 0xE02));
        }

        // Structural inspection: 0 findings on both ACCDB and Jet 4 MDB.
        AssertInspectClean(afterAdoClose);

        // Reopen and verify CK_Req_V enforces V >= 0 on later INSERTs (3317).
        using (var verifyDb = new WritableSqlFixture((byte[])afterAdoClose.Clone(), exclusive: false))
        {
            ActionOutcome badIns = ActionExecutor.Execute("INSERT INTO Req VALUES (2, 'r2', -1)", verifyDb, DbFailOnError, source: ActionErrorSource.Ado);
            Assert.False(badIns.Succeeded);
            Assert.Equal(3317, badIns.Failure?.Number);
        }
    }

    [Fact]
    public void Add_check_constraint_shared_lvprop_negative_boundaries_stay_refused_by_name()
    {
        byte[] freshDb = SynthesizeEmptyDb(isJet4Mdb: false);
        byte[] withSharedLval;
        using (var setupDb = new WritableSqlFixture(freshDb, exclusive: true) { DateBitsProvider = () => FixedDateBits })
        {
            ExecOk(setupDb, "CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY, ColOne TEXT(50) NOT NULL, ColTwo TEXT(50) NOT NULL, ColThree TEXT(50) NOT NULL)", ActionErrorSource.Database);
            ExecOk(setupDb, "CREATE TABLE Req (ID LONG CONSTRAINT PK_Req PRIMARY KEY, R TEXT(5) NOT NULL, V LONG)", ActionErrorSource.Database);
            ExecOk(setupDb, "CREATE TABLE Plain (ID LONG CONSTRAINT PK_Plain PRIMARY KEY, V LONG)", ActionErrorSource.Database);
            if (setupDb.Workspace.NeedsCloseCommit(setupDb.Cache))
            {
                Assert.Equal(MutationOpen.None, setupDb.Workspace.PublishCloseCommit(setupDb.Cache).Open);
            }
            withSharedLval = setupDb.Image.Snapshot();
        }

        // 1. Exclusive session sharing MSysObjects.LvProp LVAL page -> refused by name, 0 bytes written.
        using (var exclDb = new WritableSqlFixture((byte[])withSharedLval.Clone(), exclusive: true))
        {
            ActionOutcome res = ActionExecutor.Execute(
                "ALTER TABLE Req ADD CONSTRAINT CK_Req_V CHECK (V >= 0)",
                exclDb,
                DbFailOnError,
                source: ActionErrorSource.Ado);
            Assert.False(res.Succeeded);
            Assert.Contains("exclusive session", res.Failure?.Message ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(withSharedLval, exclDb.Image.Snapshot());
        }

        // 2. Null MSysObjects.LvProp (Plain has no NOT NULL column) sharing FreeMap page -> refused by name, 0 bytes written (M2).
        using (var nullLvDb = new WritableSqlFixture((byte[])withSharedLval.Clone(), exclusive: false))
        {
            ActionOutcome res = ActionExecutor.Execute(
                "ALTER TABLE Plain ADD CONSTRAINT CK_Plain_V CHECK (V >= 0)",
                nullLvDb,
                DbFailOnError,
                source: ActionErrorSource.Ado);
            Assert.False(res.Succeeded);
            Assert.Contains("null MSysObjects.LvProp", res.Failure?.Message ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(withSharedLval, nullLvDb.Image.Snapshot());
        }

        // 3. Prior non-allocating publication in the session -> refused by name, 0 bytes written.
        using (var priorPubDb = new WritableSqlFixture((byte[])withSharedLval.Clone(), exclusive: false))
        {
            Assert.Equal(MutationOpen.None, priorPubDb.Workspace.PublishCounterCommit(priorPubDb.Cache).Open);
            byte[] afterCounter = priorPubDb.Image.Snapshot();
            ActionOutcome res = ActionExecutor.Execute(
                "ALTER TABLE Req ADD CONSTRAINT CK_Req_V CHECK (V >= 0)",
                priorPubDb,
                DbFailOnError,
                source: ActionErrorSource.Ado);
            Assert.False(res.Succeeded);
            Assert.Contains("non-fresh session", res.Failure?.Message ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(afterCounter, priorPubDb.Image.Snapshot());
        }

        // 4. Pending Close commit (NeedsCloseCommit == true from prior CREATE TABLE) -> refused by name, 0 bytes written (M1).
        using (var priorCloseDb = new WritableSqlFixture((byte[])withSharedLval.Clone(), exclusive: false) { DateBitsProvider = () => FixedDateBits })
        {
            ExecOk(priorCloseDb, "CREATE TABLE Extra (ID LONG)", ActionErrorSource.Ado);
            Assert.True(priorCloseDb.Workspace.NeedsCloseCommit(priorCloseDb.Cache));
            byte[] afterCreate = priorCloseDb.Image.Snapshot();
            ActionOutcome res = ActionExecutor.Execute(
                "ALTER TABLE Req ADD CONSTRAINT CK_Req_V CHECK (V >= 0)",
                priorCloseDb,
                DbFailOnError,
                source: ActionErrorSource.Ado);
            Assert.False(res.Succeeded);
            Assert.Contains("non-fresh session", res.Failure?.Message ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(afterCreate, priorCloseDb.Image.Snapshot());
        }

        // 5. DAO route ALTER TABLE ADD CONSTRAINT CHECK -> still fails 3289 without writing.
        using (var daoDb = new WritableSqlFixture((byte[])withSharedLval.Clone(), exclusive: false))
        {
            ActionOutcome res = ActionExecutor.Execute(
                "ALTER TABLE Req ADD CONSTRAINT CK_Req_V CHECK (V >= 0)",
                daoDb,
                DbFailOnError,
                source: ActionErrorSource.Database);
            Assert.False(res.Succeeded);
            Assert.Equal(3289, res.Failure?.Number);
            Assert.Equal(withSharedLval, daoDb.Image.Snapshot());
        }

        // 6. H1 verification: shared-LVAL CHECK followed by an extent-reserving CREATE TABLE folds into ONE Close commit (+3 total, not +4).
        using (var foldedCloseDb = new WritableSqlFixture((byte[])withSharedLval.Clone(), exclusive: false) { DateBitsProvider = () => FixedDateBits })
        {
            ushort startE02 = BitConverter.ToUInt16(foldedCloseDb.Image.Snapshot(), 0xE02);
            ExecOk(foldedCloseDb, "ALTER TABLE Req ADD CONSTRAINT CK_Req_V CHECK (V >= 0)", ActionErrorSource.Ado);
            ExecOk(foldedCloseDb, "CREATE TABLE ExtentTbl (ID LONG)", ActionErrorSource.Ado);
            Assert.True(foldedCloseDb.Workspace.NeedsCloseCommit(foldedCloseDb.Cache));
            Assert.Equal(MutationOpen.None, foldedCloseDb.Workspace.PublishCloseCommit(foldedCloseDb.Cache).Open);
            // +1 CHECK, +1 CREATE TABLE (reserves 32-page extent -> frees.Count > 0 at Close), +1 single folded Close commit.
            Assert.Equal((ushort)(startE02 + 3), BitConverter.ToUInt16(foldedCloseDb.Image.Snapshot(), 0xE02));
            AssertInspectClean(foldedCloseDb.Image.Snapshot());
        }
    }

    // =========================================================================
    // 2. Target 3: r-fix-cat-txn/create-catalog-mdb call 19 (Jet 4 MDB SetTableAttributes = 1)
    // =========================================================================

    [Theory]
    [InlineData(false, RFixCatTxnCatalogAccdbSha)]
    [InlineData(true, RFixCatTxnCatalogMdbSha)]
    public void Exclusive_set_table_attributes_hidden_matches_create_catalog_artifacts_and_inspects_clean(
        bool isJet4Mdb,
        string referenceArtifactSha)
    {
        // evidence/r-fix-cat-txn/create-catalog-accdb (f64d431c1e.a1) and
        // evidence/r-fix-cat-txn/create-catalog-mdb (9f4fcccda2.a1 calls 3..19, frozen output r-fix-cat-txn-catalog-mdb.mdb):
        // CreateDatabase (exclusive) -> T, P2, U, FK_U_P2, H -> INSERT rows -> CreateQueryDef QSel -> H.Attributes = 1 -> Close.
        int oracleHFlags;
        ushort oracleExclusiveCounter;
        ushort oracleSharedCounter;
        using (var refDb = new WritableSqlFixture(referenceArtifactSha, readOnly: true))
        {
            CatalogEntry refH = Assert.Single(refDb.Catalog.Entries, e => e.Name == "H");
            oracleHFlags = refH.Flags;
            byte[] refBytes = refDb.Image.Snapshot();
            oracleExclusiveCounter = BitConverter.ToUInt16(refBytes, 0xE00);
            oracleSharedCounter = BitConverter.ToUInt16(refBytes, 0xE02);
        }
        Assert.Equal(1, oracleHFlags);
        Assert.Equal((ushort)0x010F, oracleExclusiveCounter);
        Assert.Equal((ushort)0x0100, oracleSharedCounter);

        byte[] actualDb;
        using (var db = new WritableSqlFixture(SynthesizeEmptyDb(isJet4Mdb), exclusive: true) { DateBitsProvider = () => FixedDateBits })
        {
            ExecOk(db, "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(20), B LONG)", ActionErrorSource.Database);
            ExecOk(db, "CREATE TABLE P2 (K1 LONG, K2 LONG, CONSTRAINT PK_P2 PRIMARY KEY (K1, K2))", ActionErrorSource.Database);
            ExecOk(db, "CREATE TABLE U (ID LONG CONSTRAINT PK_U PRIMARY KEY, K1 LONG, K2 LONG)", ActionErrorSource.Database);
            ExecOk(db, "ALTER TABLE U ADD CONSTRAINT FK_U_P2 FOREIGN KEY (K1, K2) REFERENCES P2 (K1, K2)", ActionErrorSource.Database);
            ExecOk(db, "CREATE TABLE H (ID LONG)", ActionErrorSource.Database);
            ExecOk(db, "INSERT INTO T VALUES (1, 'a', 10)", ActionErrorSource.Database);
            ExecOk(db, "INSERT INTO T VALUES (2, 'b', NULL)", ActionErrorSource.Database);
            ExecOk(db, "INSERT INTO P2 VALUES (1, 1)", ActionErrorSource.Database);
            ExecOk(db, "INSERT INTO U VALUES (1, 1, 1)", ActionErrorSource.Database);

            // Call 13: CreateQueryDef("QSel", "SELECT ID, A FROM T;")
            QueryDefinitionCompilation qCompiled = QueryDefinitionCompiler.Compile("SELECT ID, A FROM T;", isAdoDdl: false, allowOwnerAccess: true);
            Assert.True(qCompiled.Succeeded, qCompiled.Failure?.Message);
            SchemaWriter qWriter = db.OpenSchemaWriter(out _)!;
            SchemaOutcome qOut = qWriter.CreateQueryDef(
                db.Workspace,
                new CreateQueryDefRequest("QSel", qCompiled.Family, qCompiled.Rows!),
                FixedDateBits,
                FixedDateBits,
                out _);
            Assert.True(qOut.Succeeded, $"{qOut.Refused?.NotWritten} {qOut.Accepted.Detail}");
            db.OnSchemaPublished(qOut.ExtentPages);

            // Call 19: th.Attributes = 1 on table H (while QueryDef deferred commit is pending, matching 9f4fcccda2.a1 & f64d431c1e.a1!)
            SchemaWriter attrWriter = db.OpenSchemaWriter(out _)!;
            SchemaOutcome attrOut = attrWriter.SetTableAttributes(
                db.Workspace,
                new SetTableAttributesRequest("H", 1, SchemaRoute.Dao),
                FixedDateBits);
            Assert.True(attrOut.Succeeded, $"{attrOut.Refused?.NotWritten} {attrOut.Accepted.Detail}");
            db.OnSchemaPublished(attrOut.ExtentPages);

            // Close combines DeferredCatalogCommitKind.QueryDef and disjoint deferred Close edits into ONE commit (0x010E -> 0x010F).
            Assert.True(db.Workspace.NeedsCloseCommit(db.Cache));
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            actualDb = db.Image.Snapshot();
        }

        Assert.Equal(oracleExclusiveCounter, BitConverter.ToUInt16(actualDb, 0xE00));
        Assert.Equal(oracleSharedCounter, BitConverter.ToUInt16(actualDb, 0xE02));
        using (var reopened = new WritableSqlFixture(actualDb, readOnly: true))
        {
            CatalogEntry actualH = Assert.Single(reopened.Catalog.Entries, e => e.Name == "H");
            Assert.Equal(oracleHFlags, actualH.Flags);
        }
        AssertInspectClean(actualDb);
    }

    [Fact]
    public void Jet4_mdb_set_table_attributes_negative_boundaries_stay_refused_by_name()
    {
        byte[] mdbWithH;
        using (var setup = new WritableSqlFixture(SynthesizeEmptyDb(isJet4Mdb: true), exclusive: true) { DateBitsProvider = () => FixedDateBits })
        {
            ExecOk(setup, "CREATE TABLE H (ID LONG)", ActionErrorSource.Database);
            if (setup.Workspace.NeedsCloseCommit(setup.Cache))
            {
                Assert.Equal(MutationOpen.None, setup.Workspace.PublishCloseCommit(setup.Cache).Open);
            }
            mdbWithH = setup.Image.Snapshot();
        }

        // 1. Shared Jet 4 MDB SetTableAttributes(1) -> refused by name, 0 bytes written.
        using (var sharedDb = new WritableSqlFixture((byte[])mdbWithH.Clone(), exclusive: false))
        {
            SchemaOutcome res = sharedDb.OpenSchemaWriter(out _)!
                .SetTableAttributes(sharedDb.Workspace, new SetTableAttributesRequest("H", 1, SchemaRoute.Dao), FixedDateBits);
            Assert.False(res.Succeeded);
            Assert.Contains("shared Jet 4 MDB", res.Refused?.NotWritten ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(mdbWithH, sharedDb.Image.Snapshot());
        }

        // 2. Exclusive Jet 4 MDB SetTableAttributes(dbSystemObject = 0x80000000) -> refused by name, 0 bytes written.
        using (var exclDb = new WritableSqlFixture((byte[])mdbWithH.Clone(), exclusive: true))
        {
            SchemaOutcome res = exclDb.OpenSchemaWriter(out _)!
                .SetTableAttributes(exclDb.Workspace, new SetTableAttributesRequest("H", unchecked((int)0x80000000), SchemaRoute.Dao), FixedDateBits);
            Assert.False(res.Succeeded);
            Assert.Contains("exclusive Jet 4 MDB", res.Refused?.NotWritten ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(mdbWithH, exclDb.Image.Snapshot());
        }

        // 3. Exclusive Jet 4 MDB SetTableAttributes(0) -> refused by name, 0 bytes written.
        using (var exclZeroDb = new WritableSqlFixture((byte[])mdbWithH.Clone(), exclusive: true))
        {
            SchemaOutcome res = exclZeroDb.OpenSchemaWriter(out _)!
                .SetTableAttributes(exclZeroDb.Workspace, new SetTableAttributesRequest("H", 0, SchemaRoute.Dao), FixedDateBits);
            Assert.False(res.Succeeded);
            Assert.Contains("exclusive Jet 4 MDB", res.Refused?.NotWritten ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(mdbWithH, exclZeroDb.Image.Snapshot());
        }

        // 4. Exclusive Jet 4 MDB SetTableAttributes(1) inside BeginTrans, non-DAO route, and system table -> refused by name, 0 bytes written.
        using (var edgeDb = new WritableSqlFixture((byte[])mdbWithH.Clone(), exclusive: true))
        {
            SchemaOutcome nonDao = edgeDb.OpenSchemaWriter(out _)!
                .SetTableAttributes(edgeDb.Workspace, new SetTableAttributesRequest("H", 1, SchemaRoute.Sql), FixedDateBits);
            Assert.False(nonDao.Succeeded);
            Assert.Contains("route is not recorded", nonDao.Refused?.NotWritten ?? "", StringComparison.OrdinalIgnoreCase);

            SchemaOutcome sysTbl = edgeDb.OpenSchemaWriter(out _)!
                .SetTableAttributes(edgeDb.Workspace, new SetTableAttributesRequest("MSysObjects", 1, SchemaRoute.Dao), FixedDateBits);
            Assert.False(sysTbl.Succeeded);
            Assert.Contains("missing, system, or linked table", sysTbl.Refused?.NotWritten ?? "", StringComparison.OrdinalIgnoreCase);

            Assert.Null(edgeDb.Workspace.BeginTrans());
            SchemaOutcome inTxn = edgeDb.OpenSchemaWriter(out _)!
                .SetTableAttributes(edgeDb.Workspace, new SetTableAttributesRequest("H", 1, SchemaRoute.Dao), FixedDateBits);
            Assert.False(inTxn.Succeeded);
            Assert.Contains("inside BeginTrans", inTxn.Refused?.NotWritten ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.True(edgeDb.Workspace.Rollback().Succeeded);
            Assert.Equal(mdbWithH, edgeDb.Image.Snapshot());
        }
    }

    // =========================================================================
    // 3. Targets 2 & 4 r-q98 admissions and remaining boundary refusals
    // =========================================================================

    [Fact]
    public void Depth1_sql_create_index_on_parent_table_with_parent_rel_index_succeeds_while_depth0_stays_refused()
    {
        // Wave 180 (evidence/r-q98-ready-gate/ddl-txn-addcol-createindex-parent-table-rollback-commit-accdb-mdb b5b92e02aa.a1):
        // depth-1 shared SQL ADD COLUMN Z LONG + CREATE INDEX IX_V ON T (V) + Rollback on parent table T carrying .r*
        // is now admitted; depth-0 SQL CREATE INDEX on parent .r* stays refused by name.
        using var db = new WritableSqlFixture(RTxn1bMainAccdbSha, exclusive: false);
        ActionOutcome depth0 = ActionExecutor.Execute("CREATE INDEX IX_V ON T (V)", db, DbFailOnError, source: ActionErrorSource.Database);
        Assert.False(depth0.Succeeded);
        Assert.Contains("DDL-SWEEP-2", depth0.Failure?.Message ?? "", StringComparison.Ordinal);

        Assert.Null(db.Workspace.BeginTrans());
        ExecOk(db, "ALTER TABLE T ADD COLUMN Z LONG", ActionErrorSource.Database);
        ExecOk(db, "CREATE INDEX IX_V ON T (V)", ActionErrorSource.Database);
        Assert.True(db.Workspace.Rollback().Succeeded);
        db.OnSchemaPublished(db.PageCount);
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        Assert.Empty(Inspector.Inspect(db.Image.Snapshot(), D).Problems);
        Assert.DoesNotContain(db.Table("T")!.Columns, c => c.Name == "Z");
        Assert.DoesNotContain(db.Table("T")!.LogicalIndexes, ix => ix.Name == "IX_V");
    }

    [Fact]
    public void Exclusive_dao_relations_append_3368_succeeds_while_depth1_3368_stays_refused()
    {
        // Wave 180 (evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb 73424e6a1c.a1):
        // exclusive-session DAO Relations.Append 3368 rollback is now admitted; depth-1 BeginTrans 3368 stays refused by name.
        using var db = new WritableSqlFixture(SynthesizeEmptyDb(isJet4Mdb: false), exclusive: true) { DateBitsProvider = () => FixedDateBits };
        ExecOk(db, "CREATE TABLE P_Long (ID LONG CONSTRAINT PK_PL PRIMARY KEY)", ActionErrorSource.Database);
        ExecOk(db, "CREATE TABLE F (L LONG, I SMALLINT)", ActionErrorSource.Database);

        SchemaOutcome res = db.OpenSchemaWriter(out _)!.AddForeignKey(
            db.Workspace,
            new AddForeignKeyRequest(
                "F",
                new NewForeignKey("R_2", ["I"], "P_Long", ["ID"]),
                SchemaRoute.Dao),
            FixedDateBits,
            FixedDateBits,
            out _);
        Assert.False(res.Succeeded);
        Assert.Equal(3368, res.Refused?.Error);
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        Assert.Empty(Inspector.Inspect(db.Image.Snapshot(), D).Problems);

        using var sharedDb = new WritableSqlFixture((byte[])db.Image.Snapshot().Clone(), exclusive: false);
        Assert.Null(sharedDb.Workspace.BeginTrans());
        SchemaOutcome inTxn = sharedDb.OpenSchemaWriter(out _)!.AddForeignKey(
            sharedDb.Workspace,
            new AddForeignKeyRequest(
                "F",
                new NewForeignKey("R_InTxn", ["I"], "P_Long", ["ID"]),
                SchemaRoute.Dao),
            FixedDateBits,
            FixedDateBits,
            out _);
        Assert.False(inTxn.Succeeded);
        Assert.Contains("3368 rollback inside BeginTrans is not recorded", inTxn.Refused?.NotWritten ?? "", StringComparison.Ordinal);
        Assert.True(sharedDb.Workspace.Rollback().Succeeded);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static byte[] SynthesizeEmptyDb(bool isJet4Mdb) =>
        NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(
                isJet4Mdb ? FileFormat.Jet4 : FileFormat.Ace2007,
                NewDatabaseRequest.GeneralLegacySort,
                CodePage: 1252,
                CreationDateBits: FixedDateBits),
            D);

    private static void ExecOk(WritableSqlFixture db, string sql, ActionErrorSource source)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError, source: source);
        Assert.True(res.Succeeded, $"{sql} failed: {res.Failure}");
    }

    private static IReadOnlyList<uint> ReadLvPropFreePages(WritableSqlFixture db)
    {
        var source = new PageSource(db.Cache, (PrivateOverlay?)null);
        TableDefinition objs = db.Catalog.ObjectTable;
        ColumnDescriptor lvPropCol = objs.Columns.First(c => c.Name == "LvProp");
        LvalColumnMapSpec lvMaps = objs.LongValueMaps.First(m => m.PhysicalNumber == lvPropCol.PhysicalNumber);
        return UsageMaps.Pages(source, D, lvMaps.FreeMap, db.PageCount, out _)!;
    }

    private static LongValuePlan ReadObjectLvPropPlan(WritableSqlFixture db, string name)
    {
        var source = new PageSource(db.Cache, (PrivateOverlay?)null);
        TableDefinition objs = db.Catalog.ObjectTable;
        ColumnDescriptor lvPropCol = objs.Columns.First(c => c.Name == "LvProp");
        CatalogEntry entry = Assert.Single(db.Catalog.Entries, e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        using RowView? rowOpt = RowResolver.Resolve(source, D, entry.Root, out _);
        RowView row = rowOpt!.Value;
        Assert.True(RowEnvelope.TryOpen(row.Body, D, out RowEnvelope env, out _));
        FieldRead lvRead = env.ReadField(lvPropCol, objs.KnownFixedEnd(env.ColumnCount, D));
        Assert.Equal(FieldOutcome.Bytes, lvRead.Outcome);
        return LongValuePlan.Inspect(row.Body[lvRead.Start..lvRead.End], out _)!;
    }

    private static byte[] ReadObjectLvPropBytes(WritableSqlFixture db, string name)
    {
        var source = new PageSource(db.Cache, (PrivateOverlay?)null);
        TableDefinition objs = db.Catalog.ObjectTable;
        ColumnDescriptor lvPropCol = objs.Columns.First(c => c.Name == "LvProp");
        CatalogEntry entry = Assert.Single(db.Catalog.Entries, e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        using RowView? rowOpt = RowResolver.Resolve(source, D, entry.Root, out _);
        NativeValue val = FieldDecoder.Read(rowOpt!.Value, objs, lvPropCol, source, D);
        Assert.Equal(NativeKind.LongBinary, val.Kind);
        return val.Bytes!;
    }

    private static void AssertInspectClean(byte[] image)
    {
        NativeImageReport report = NativeImageInspector.VerifyStandalone(image, D, NativeImageInspectionOptions.Strict);
        Assert.True(report.Findings.Count == 0, $"NativeImageInspector findings:\n{string.Join("\n", report.Findings)}");
    }
}
