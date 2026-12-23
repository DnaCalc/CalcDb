using System.Buffers.Binary;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 139 Track 1 SQL DDL replay &amp; structural parity tests:
/// <list type="bullet">
/// <item><c>R-DDL-1</c>, <c>BUG-HRV-104</c>, <c>BUG-HRV-129</c>, <c>BUG-HRV-140</c>:
/// <c>evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb</c> (<c>1eef0c664e.a1</c>) —
/// <c>SHORT</c>/<c>SMALLINT</c> PK, 3-column composite <c>PRIMARY KEY (A, B, C)</c>, and <c>NOT NULL</c> across all 7
/// numeric/datetime types (<c>BYTE</c>, <c>SHORT</c>, <c>LONG</c>, <c>SINGLE</c>, <c>DOUBLE</c>, <c>CURRENCY</c>,
/// <c>DATETIME</c>) with exact <see cref="NativeImageComparison"/> parity and 3022/3058/3314 enforcement.</item>
/// <item><c>R-DDL-1</c>: <c>evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb</c> (<c>032a4b69bb.a1</c>) —
/// full replay including <c>ShortParent</c> (<c>SHORT</c> PK) and <c>GuidParent</c> (<c>GUID</c> PK) with exact
/// <see cref="NativeImageComparison"/> parity across all 4 kept snapshots.</item>
/// <item><c>R-DDL-1</c>, <c>BUG-HRV-127</c>:
/// <c>evidence/r-q83-ready-gate/alter-table-add-fk-with-secondary-index-accdb</c> (<c>e0bf968b4d.a1</c>) —
/// <c>ALTER TABLE Main ADD CONSTRAINT fk_main_ref FOREIGN KEY (RefId) REFERENCES Ref (Rid)</c> shares physical 2 with
/// <c>ix_main_refid</c>, while <c>Main2</c> allocates new physical 2 alongside <c>ix_m2_lbl</c>, with 3201 enforcement
/// and exact <see cref="NativeImageComparison"/> parity across all 4 kept snapshots.</item>
/// </list>
/// </summary>
public sealed class Wave139DdlPkFkCalcCompactTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void Replay_r82_short_pk_3col_pk_and_notnull_numeric_types_matches_1eef0c664e_structurally()
    {
        // evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb (1eef0c664e.a1):
        // 6 kept image reads: [0] before-ddl, [1] after-tshortpk, [2] after-tsmallintpk, [3] after-t3pk,
        // [4] after-tnotnullnums, [5] after-verify.
        byte[][] snapshots = LoadImageReads(
            @"evidence\r-q82-ready-gate\ddl-short-pk-3col-pk-and-notnull-double-accdb\r-q82-ready-gate.ddl-short-pk-3col-pk-and-notnull-double-accdb.1eef0c664e.a1.json");
        Assert.Equal(6, snapshots.Length);

        byte[] img = snapshots[0];

        // Step 1: CREATE TABLE TShortPk (Code SHORT PRIMARY KEY, Label TEXT(20))
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "CREATE TABLE TShortPk (Code SHORT PRIMARY KEY, Label TEXT(20))");
        });
        AssertStructuralMatch(snapshots[1], img, "1eef0c664e after-tshortpk");

        // Step 2: CREATE TABLE TSmallIntPk (Code SMALLINT PRIMARY KEY, Label TEXT(20))
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "CREATE TABLE TSmallIntPk (Code SMALLINT PRIMARY KEY, Label TEXT(20))");
        });
        AssertStructuralMatch(snapshots[2], img, "1eef0c664e after-tsmallintpk");

        // Step 3: CREATE TABLE T3Pk (A LONG, B SHORT, C TEXT(10), Val DOUBLE, CONSTRAINT PK_T3 PRIMARY KEY (A, B, C))
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "CREATE TABLE T3Pk (A LONG, B SHORT, C TEXT(10), Val DOUBLE, CONSTRAINT PK_T3 PRIMARY KEY (A, B, C))");
        });
        AssertStructuralMatch(snapshots[3], img, "1eef0c664e after-t3pk");

        // Step 4: CREATE TABLE TNotNullNums (ID COUNTER PRIMARY KEY, NByte BYTE NOT NULL, ...)
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "CREATE TABLE TNotNullNums (ID COUNTER PRIMARY KEY, NByte BYTE NOT NULL, NShort SHORT NOT NULL, NLong LONG NOT NULL, NSingle SINGLE NOT NULL, NDouble DOUBLE NOT NULL, NCur CURRENCY NOT NULL, NDt DATETIME NOT NULL)");
        });
        AssertStructuralMatch(snapshots[4], img, "1eef0c664e after-tnotnullnums");

        // Step 5: Inserts, duplicate 3022, PK Null 3058, and NOT NULL 3314 checks matching calls 43-81.
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "INSERT INTO TShortPk (Code, Label) VALUES (1, 'One')");
            ExecAceError(db, "INSERT INTO TShortPk (Code, Label) VALUES (1, 'Dup')", 3022);
            ExecOk(db, "INSERT INTO TSmallIntPk (Code, Label) VALUES (2, 'Two')");
            ExecOk(db, "INSERT INTO T3Pk (A, B, C, Val) VALUES (1, 10, 'x', 1.5)");
            ExecOk(db, "INSERT INTO T3Pk (A, B, C, Val) VALUES (1, 10, 'y', 2.5)");
            ExecAceError(db, "INSERT INTO T3Pk (A, B, C, Val) VALUES (1, 10, 'x', 9.9)", 3022);
            ExecAceError(db, "INSERT INTO T3Pk (A, B, C, Val) VALUES (Null, 10, 'z', 3.0)", 3058);
            ExecAceError(db, "INSERT INTO T3Pk (A, B, C, Val) VALUES (2, 20, Null, 4.0)", 3058);

            ExecOk(db, "INSERT INTO TNotNullNums (NByte, NShort, NLong, NSingle, NDouble, NCur, NDt) VALUES (1, 2, 3, 1.5, 2.5, 3.25, #2025-05-01#)");
            ExecAceError(db, "INSERT INTO TNotNullNums (NByte, NShort, NLong, NSingle, NDouble, NCur, NDt) VALUES (1, 2, 3, 1.5, Null, 3.25, #2025-05-01#)", 3314);
            ExecAceError(db, "INSERT INTO TNotNullNums (NByte, NShort, NLong, NSingle, NDouble, NCur, NDt) VALUES (1, 2, 3, 1.5, 2.5, Null, #2025-05-01#)", 3314);
        });
        AssertStructuralMatch(snapshots[5], img, "1eef0c664e after-verify");
    }

    [Fact]
    public void Replay_r81_alter_table_add_fk_including_short_and_guid_parents_matches_032a4b69bb_structurally()
    {
        // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1):
        // 4 kept image reads: [0] before-alter-1, [1] after-alter-fxrates, [2] after-alter-fxtrades, [3] after-all.
        byte[][] snapshots = LoadImageReads(
            @"evidence\r-q81-ready-gate\alter-table-add-fk-text-column-accdb\r-q81-ready-gate.alter-table-add-fk-text-column-accdb.032a4b69bb.a1.json");
        Assert.Equal(4, snapshots.Length);

        ulong created = ReadCreationDateBits(snapshots[0]);
        byte[] img = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, created), D);

        // Setup session: all 9 CREATE TABLEs (including ShortParent SHORT PK & GuidParent GUID PK) + initial INSERTs.
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "CREATE TABLE Currencies (CcyCode TEXT(3) CONSTRAINT PK_Ccy PRIMARY KEY, CcyName TEXT(30))");
            ExecOk(db, "CREATE TABLE FxRates (RateID COUNTER CONSTRAINT PK_FxR PRIMARY KEY, CcyCode TEXT(3), Rate DOUBLE)");
            ExecOk(db, "CREATE TABLE FxTrades (TradeID COUNTER CONSTRAINT PK_FxT PRIMARY KEY, CcyCode TEXT(3), Amount CURRENCY)");
            ExecOk(db, "CREATE TABLE FxAudit (AuditID COUNTER CONSTRAINT PK_FxA PRIMARY KEY, CcyCode TEXT(3), [Note] TEXT(20))");
            ExecOk(db, "CREATE TABLE FxWide (WideID COUNTER CONSTRAINT PK_FxW PRIMARY KEY, CcyCode TEXT(5))");
            ExecOk(db, "CREATE TABLE ShortParent (SID SHORT CONSTRAINT PK_SP PRIMARY KEY, Label TEXT(10))");
            ExecOk(db, "CREATE TABLE ShortChild (CID COUNTER CONSTRAINT PK_SC PRIMARY KEY, SID SHORT)");
            ExecOk(db, "CREATE TABLE GuidParent (GID GUID CONSTRAINT PK_GP PRIMARY KEY, Label TEXT(10))");
            ExecOk(db, "CREATE TABLE GuidChild (CID COUNTER CONSTRAINT PK_GC PRIMARY KEY, GID GUID)");

            ExecOk(db, "INSERT INTO Currencies (CcyCode, CcyName) VALUES ('USD', 'US Dollar')");
            ExecOk(db, "INSERT INTO Currencies (CcyCode, CcyName) VALUES ('EUR', 'Euro')");
            ExecOk(db, "INSERT INTO Currencies (CcyCode, CcyName) VALUES ('GBP', 'British Pound')");
            ExecOk(db, "INSERT INTO ShortParent (SID, Label) VALUES (1, 'one')");
            ExecOk(db, "INSERT INTO GuidParent (GID, Label) VALUES ({guid {11111111-2222-3333-4444-555555555555}}, 'g1')");
        });
        AssertStructuralMatch(snapshots[0], img, "032a4b69bb before-alter-1");

        // Call 25: SQL ALTER TABLE FxRates ADD CONSTRAINT FK_FxR_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode)
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "ALTER TABLE FxRates ADD CONSTRAINT FK_FxR_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode)");
        });
        AssertStructuralMatch(snapshots[1], img, "032a4b69bb after-alter-fxrates");

        // Call 33: DAO SQL rejects ON UPDATE/DELETE CASCADE with 3289; calls 44-45 ADO accepts them.
        img = RunSqlSession(img, db =>
        {
            ExecAceError(db, "ALTER TABLE FxTrades ADD CONSTRAINT FK_FxT_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode) ON UPDATE CASCADE ON DELETE CASCADE", 3289);
        });
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "ALTER TABLE FxTrades ADD CONSTRAINT FK_FxT_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode) ON UPDATE CASCADE ON DELETE CASCADE", SchemaRoute.Ado);
            ExecOk(db, "ALTER TABLE FxAudit ADD CONSTRAINT FK_FxA_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode) ON DELETE CASCADE", SchemaRoute.Ado);
        });
        AssertStructuralMatch(snapshots[2], img, "032a4b69bb after-alter-fxtrades");

        // Calls 53-70: RI enforcement, cascades, and remaining 3 FKs (FxWide, ShortChild, GuidChild).
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('USD', 1.0)");
            ExecOk(db, "INSERT INTO FxTrades (CcyCode, Amount) VALUES ('EUR', 250.00)");
            ExecAceError(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('JPY', 150.0)", 3201);
            ExecAceError(db, "UPDATE Currencies SET CcyCode = 'USX' WHERE CcyCode = 'USD'", 3200);
            ExecAceError(db, "DELETE FROM Currencies WHERE CcyCode = 'USD'", 3200);
            ExecOk(db, "UPDATE Currencies SET CcyCode = 'EUX' WHERE CcyCode = 'EUR'");
            var afterUpd = db.ReadSelect("SELECT TradeID, CcyCode, Amount FROM FxTrades ORDER BY TradeID");
            Assert.Single(afterUpd);
            Assert.Equal("EUX", afterUpd[0][1].Text);
            ExecOk(db, "DELETE FROM Currencies WHERE CcyCode = 'EUX'");
            Assert.Empty(db.ReadSelect("SELECT TradeID, CcyCode, Amount FROM FxTrades ORDER BY TradeID"));

            ExecOk(db, "ALTER TABLE FxWide ADD CONSTRAINT FK_FxW_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode)");
            ExecOk(db, "ALTER TABLE ShortChild ADD CONSTRAINT FK_SC_SP FOREIGN KEY (SID) REFERENCES ShortParent (SID)");
            ExecOk(db, "ALTER TABLE GuidChild ADD CONSTRAINT FK_GC_GP FOREIGN KEY (GID) REFERENCES GuidParent (GID)");
        });
        AssertStructuralMatch(snapshots[3], img, "032a4b69bb after-all");

        // Verify FxRates TDEF counts (RowCount, AutoNumber, PK_FxR UniqueEntryCount, FK_FxR_Ccy UniqueEntryCount)
        // match 032a4b69bb.a1 after-all page 45 verbatim after call 55's 3201 FK refusal.
        Assert.Equal(ReadTableTdefCounts(snapshots[3], "FxRates"), ReadTableTdefCounts(img, "FxRates"));
        Assert.Equal((1u, 2u, 2u, 1u), ReadTableTdefCounts(img, "FxRates"));
    }

    [Fact]
    public void Replay_r83_alter_table_add_fk_with_secondary_index_matches_e0bf968b4d_structurally()
    {
        // evidence/r-q83-ready-gate/alter-table-add-fk-with-secondary-index-accdb (e0bf968b4d.a1):
        // 4 kept image reads: [0] before-add-fk, [1] after-add-fk-main, [2] after-add-fk-main2, [3] after-verify.
        byte[][] snapshots = LoadImageReads(
            @"evidence\r-q83-ready-gate\alter-table-add-fk-with-secondary-index-accdb\r-q83-ready-gate.alter-table-add-fk-with-secondary-index-accdb.e0bf968b4d.a1.json");
        Assert.Equal(4, snapshots.Length);

        ulong created = ReadCreationDateBits(snapshots[0]);
        byte[] img = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, created), D);

        // Setup session: Ref, Main (with PK, altered Code, UNIQUE(Code), secondary ix_main_refid), Main2 (with PK, ix_m2_lbl).
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "CREATE TABLE Ref (Rid LONG CONSTRAINT pk_ref PRIMARY KEY, Name TEXT(20))");
            ExecOk(db, "INSERT INTO Ref (Rid, Name) VALUES (1, 'RefOne')");
            ExecOk(db, "INSERT INTO Ref (Rid, Name) VALUES (2, 'RefTwo')");

            ExecOk(db, "CREATE TABLE Main (Id LONG, Code TEXT(5))");
            ExecOk(db, "INSERT INTO Main (Id, Code) VALUES (1, 'AB')");
            ExecOk(db, "ALTER TABLE Main ADD CONSTRAINT pk_main PRIMARY KEY (Id)");
            ExecOk(db, "ALTER TABLE Main ADD COLUMN RefId LONG");
            ExecOk(db, "ALTER TABLE Main ALTER COLUMN Code TEXT(25)");
            ExecOk(db, "UPDATE Main SET Code = 'LongerCodeValue12345', RefId = 1 WHERE Id = 1");
            ExecOk(db, "ALTER TABLE Main ADD CONSTRAINT uq_code UNIQUE (Code)");
            ExecOk(db, "CREATE INDEX ix_main_refid ON Main (RefId)");

            ExecOk(db, "CREATE TABLE Main2 (Id LONG CONSTRAINT pk_main2 PRIMARY KEY, Label TEXT(20), RefId LONG)");
            ExecOk(db, "CREATE INDEX ix_m2_lbl ON Main2 (Label)");
            ExecOk(db, "INSERT INTO Main2 (Id, Label, RefId) VALUES (1, 'L1', 1)");
        });
        AssertStructuralMatch(snapshots[0], img, "e0bf968b4d before-add-fk");

        // Call 25: Main shares physical 2 between fk_main_ref (logical 3) and ix_main_refid (logical 2)!
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "ALTER TABLE Main ADD CONSTRAINT fk_main_ref FOREIGN KEY (RefId) REFERENCES Ref (Rid)");
            TableDefinition mainDef = db.Table("Main")!;
            Assert.Equal(4, mainDef.LogicalIndexes.Count);
            Assert.Equal(3, mainDef.PhysicalIndexes.Count);
            LogicalIndex fkMain = mainDef.LogicalIndexes.Single(static l => l.Name == "fk_main_ref");
            LogicalIndex ixRef = mainDef.LogicalIndexes.Single(static l => l.Name == "ix_main_refid");
            Assert.Equal(ixRef.PhysicalNumber, fkMain.PhysicalNumber);
            Assert.Equal(2, fkMain.PhysicalNumber);
            Assert.Equal(D.IndexDescriptor.ForeignKeyType, fkMain.IndexType);
        });
        AssertStructuralMatch(snapshots[1], img, "e0bf968b4d after-add-fk-main");

        // Call 33: Main2 allocates a NEW physical 2 for fk_main2_ref (logical 2) alongside ix_m2_lbl (physical 1)!
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "ALTER TABLE Main2 ADD CONSTRAINT fk_main2_ref FOREIGN KEY (RefId) REFERENCES Ref (Rid)");
            TableDefinition main2Def = db.Table("Main2")!;
            Assert.Equal(3, main2Def.LogicalIndexes.Count);
            Assert.Equal(3, main2Def.PhysicalIndexes.Count);
            LogicalIndex fkMain2 = main2Def.LogicalIndexes.Single(static l => l.Name == "fk_main2_ref");
            LogicalIndex ixLbl = main2Def.LogicalIndexes.Single(static l => l.Name == "ix_m2_lbl");
            Assert.NotEqual(ixLbl.PhysicalNumber, fkMain2.PhysicalNumber);
            Assert.Equal(2, fkMain2.PhysicalNumber);
            Assert.Equal(D.IndexDescriptor.ForeignKeyType, fkMain2.IndexType);
        });
        AssertStructuralMatch(snapshots[2], img, "e0bf968b4d after-add-fk-main2");

        // Calls 59-68: Valid inserts succeed, invalid child inserts fail 3201, SELECT returns exact rows.
        img = RunSqlSession(img, db =>
        {
            ExecOk(db, "INSERT INTO Main (Id, Code, RefId) VALUES (2, 'C2', 2)");
            ExecAceError(db, "INSERT INTO Main (Id, Code, RefId) VALUES (3, 'C3', 99)", 3201);
            ExecOk(db, "INSERT INTO Main2 (Id, Label, RefId) VALUES (2, 'L2', 2)");
            ExecAceError(db, "INSERT INTO Main2 (Id, Label, RefId) VALUES (3, 'L3', 99)", 3201);

            var m1Rows = db.ReadSelect("SELECT Id, Code, RefId FROM Main ORDER BY Id");
            Assert.Equal(2, m1Rows.Count);
            Assert.Equal("LongerCodeValue12345", m1Rows[0][1].Text);
            Assert.Equal("C2", m1Rows[1][1].Text);

            var m2Rows = db.ReadSelect("SELECT Id, Label, RefId FROM Main2 ORDER BY Id");
            Assert.Equal(2, m2Rows.Count);
            Assert.Equal("L1", m2Rows[0][1].Text);
            Assert.Equal("L2", m2Rows[1][1].Text);
        });
        AssertStructuralMatch(snapshots[3], img, "e0bf968b4d after-verify");
    }

    [Fact]
    public void Alter_table_add_fk_sharing_secondary_index_still_rejects_existing_orphan_child_rows()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);
        using var db = new WritableSqlFixture(empty);
        ExecOk(db, "CREATE TABLE Ref (Rid LONG CONSTRAINT pk_ref PRIMARY KEY)");
        ExecOk(db, "INSERT INTO Ref (Rid) VALUES (1)");
        ExecOk(db, "CREATE TABLE Main (Id LONG CONSTRAINT pk_main PRIMARY KEY, RefId LONG)");
        ExecOk(db, "CREATE INDEX ix_main_refid ON Main (RefId)");
        ExecOk(db, "INSERT INTO Main (Id, RefId) VALUES (1, 999)");

        // Even though fk_main_ref would share physical 1 with ix_main_refid, orphan row RefId=999 must refuse cleanly.
        ActionOutcome orphan = ActionExecutor.Execute("ALTER TABLE Main ADD CONSTRAINT fk_main_ref FOREIGN KEY (RefId) REFERENCES Ref (Rid)", db);
        Assert.False(orphan.Succeeded);
    }

    [Fact]
    public void Negative_boundaries_gate_unrecorded_mdb_ado_pk_notnull_and_fk_secondary_index_shapes()
    {
        byte[] mdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);
        using (var dbMdb = new WritableSqlFixture(mdb))
        {
            // Jet 4 MDB keeps unnamed Short/Guid PK (single-column named SQL Short/Guid PK is recorded in
            // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb e0c88af29b.a1 P_Int, P_Guid),
            // 3-col PK, numeric NOT NULL, and FK with secondary index gated.
            ExecNotModelled(dbMdb, "CREATE TABLE MShort (Code SHORT PRIMARY KEY, Label TEXT(10))");
            ExecNotModelled(dbMdb, "CREATE TABLE MGuid (GID GUID PRIMARY KEY, Label TEXT(10))");
            ExecNotModelled(dbMdb, "CREATE TABLE M3 (A LONG, B SHORT, C TEXT(10), CONSTRAINT PK_M3 PRIMARY KEY (A, B, C))");
            ExecNotModelled(dbMdb, "CREATE TABLE MDblNn (X DOUBLE NOT NULL)");
            ExecNotModelled(dbMdb, "CREATE TABLE MByteNn (X BYTE NOT NULL)");

            ExecOk(dbMdb, "CREATE TABLE MRef (Rid LONG CONSTRAINT pk_r PRIMARY KEY)");
            ExecOk(dbMdb, "CREATE TABLE MChild (Id LONG CONSTRAINT pk_c PRIMARY KEY, RefId LONG)");
            ExecOk(dbMdb, "CREATE INDEX ix_mc_r ON MChild (RefId)");
            ExecNotModelled(dbMdb, "ALTER TABLE MChild ADD CONSTRAINT fk_mc FOREIGN KEY (RefId) REFERENCES MRef (Rid)");
        }

        byte[] accdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);
        using (var db = new WritableSqlFixture(accdb))
        {
            // Unrecorded ACCDB PK shapes: unnamed GUID PK, unnamed 3-col PK, 3-col PK with DOUBLE, 3-col PK + NOT NULL,
            // 4-col PK, Short PK + UNIQUE, ADO Short PK, ADO DOUBLE NOT NULL.
            ExecNotModelled(db, "CREATE TABLE UGuid (GID GUID PRIMARY KEY)");
            ExecNotModelled(db, "CREATE TABLE U3 (A LONG, B SHORT, C TEXT(10), PRIMARY KEY (A, B, C))");
            ExecNotModelled(db, "CREATE TABLE D3 (A LONG, B DOUBLE, C TEXT(10), CONSTRAINT PK_D3 PRIMARY KEY (A, B, C))");
            ExecNotModelled(db, "CREATE TABLE N3 (A LONG NOT NULL, B SHORT, C TEXT(10), CONSTRAINT PK_N3 PRIMARY KEY (A, B, C))");
            ExecNotModelled(db, "CREATE TABLE P4 (A LONG, B SHORT, C TEXT(10), D LONG, CONSTRAINT PK_P4 PRIMARY KEY (A, B, C, D))");
            ExecNotModelled(db, "CREATE TABLE ShortUq (Code SHORT CONSTRAINT PK_SU PRIMARY KEY, V TEXT(10) CONSTRAINT UX_SU UNIQUE)");
            ExecNotModelled(db, "CREATE TABLE Ctr3 (A COUNTER, B LONG, C LONG, CONSTRAINT PK_C3 PRIMARY KEY (A, B, C))");
            Assert.Null(DdlBinder.Prepare("CREATE TABLE Ctr3 (A COUNTER, B LONG, C LONG, CONSTRAINT PK_C3 PRIMARY KEY (A, B, C))", db, out SqlFailure? ctr3Fail));
            Assert.Equal("NotModelled.DdlPrimaryKeyShape", ctr3Fail?.NotModelled);
            Assert.Null(DdlBinder.Prepare("CREATE TABLE ShortUq2 (Code SHORT CONSTRAINT PK_SU2 PRIMARY KEY, V TEXT(10) CONSTRAINT UX_SU2 UNIQUE)", db, out SqlFailure? shortUqFail));
            Assert.Equal("NotModelled.DdlPrimaryKeyShape", shortUqFail?.NotModelled);
            ExecNotModelled(db, "CREATE TABLE AdoShort (Code SHORT PRIMARY KEY)", SchemaRoute.Ado);
            ExecNotModelled(db, "CREATE TABLE AdoDbl (X DOUBLE NOT NULL)", SchemaRoute.Ado);

            // Unrecorded FK secondary-index sharing: UNIQUE (0x81) index on the exact FK column, or two distinct 0x80 indexes on the same FK column.
            ExecOk(db, "CREATE TABLE RefU (Rid LONG CONSTRAINT pk_ru PRIMARY KEY)");
            ExecOk(db, "CREATE TABLE ChildU (Id LONG CONSTRAINT pk_cu PRIMARY KEY, RefId LONG)");
            ExecOk(db, "CREATE UNIQUE INDEX ux_cu_r ON ChildU (RefId)");
            ExecNotModelled(db, "ALTER TABLE ChildU ADD CONSTRAINT fk_cu FOREIGN KEY (RefId) REFERENCES RefU (Rid)");

            ExecOk(db, "CREATE TABLE ChildDup (Id LONG CONSTRAINT pk_cd PRIMARY KEY, RefId LONG)");
            ExecOk(db, "CREATE INDEX ix_cd_1 ON ChildDup (RefId)");
            ExecOk(db, "CREATE INDEX ix_cd_2 ON ChildDup (RefId)");
            ExecNotModelled(db, "ALTER TABLE ChildDup ADD CONSTRAINT fk_cd FOREIGN KEY (RefId) REFERENCES RefU (Rid)");
        }
    }

    private static byte[] RunSqlSession(byte[] image, Action<WritableSqlFixture> action)
    {
        using var db = new WritableSqlFixture(image);
        action(db);
        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);
        return db.Image.Snapshot();
    }

    private static void ExecOk(WritableSqlFixture db, string sql, SchemaRoute route = SchemaRoute.Sql)
    {
        ActionErrorSource src = route == SchemaRoute.Ado ? ActionErrorSource.Ado : ActionErrorSource.Database;
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: route == SchemaRoute.Ado ? 0 : 128, source: src);
        Assert.True(outcome.Succeeded, $"{sql} failed: {outcome.Failure}");
    }

    private static void ExecAceError(WritableSqlFixture db, string sql, int expectedError, SchemaRoute route = SchemaRoute.Sql)
    {
        ActionErrorSource src = route == SchemaRoute.Ado ? ActionErrorSource.Ado : ActionErrorSource.Database;
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: route == SchemaRoute.Ado ? 0 : 128, source: src);
        Assert.False(outcome.Succeeded, $"{sql} unexpectedly succeeded (expected ACE {expectedError})");
        Assert.Equal(expectedError, outcome.Failure?.Number);
    }

    private static void ExecNotModelled(WritableSqlFixture db, string sql, SchemaRoute route = SchemaRoute.Sql)
    {
        ActionErrorSource src = route == SchemaRoute.Ado ? ActionErrorSource.Ado : ActionErrorSource.Database;
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: route == SchemaRoute.Ado ? 0 : 128, source: src);
        Assert.False(outcome.Succeeded, $"{sql} unexpectedly succeeded (expected NotModelled)");
        Assert.NotNull(outcome.Failure?.NotModelled);
    }

    private static void AssertStructuralMatch(byte[] aceImage, byte[] candidateImage, string label)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(aceImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched,
            $"Expected structural Match for {label}; got {verdict.Status} with {verdict.Findings.Count} finding(s): "
            + string.Join(" | ", verdict.Findings.Take(10).Select(static f => $"{f.Code}@{f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
        Assert.Empty(verdict.Findings);
    }

    private static byte[][] LoadImageReads(string relativePath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relativePath));
        Assert.NotNull(record.Capture);
        return
        [
            .. record.Capture.Events
                .OfType<HandleEvent>()
                .Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })
                .Select(static e => Convert.FromHexString(e.Bytes!)),
        ];
    }

    private static ulong ReadCreationDateBits(byte[] image)
    {
        byte[] decodedPage0 = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
        return BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
    }

    [Fact]
    public void SingleRow_3201_fk_violation_burns_autonumber_and_pk_unique_count_on_recorded_tuple_and_preserves_negative_boundaries()
    {
        // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1, call 55, FxRates TDEF p45):
        // Autocommit dbFailOnError DAO SQL INSERT ... VALUES into a populated ACCDB generated unit-increment
        // AutoNumber table (PK at physical 0, single child FK at physical 1, no CHECK) failing 3201 persists
        // AutoNumber (TDEF+20) +1 and PK UniqueEntryCount (TDEF+67) +1 while keeping RowCount and FK UniqueEntryCount.
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);

        byte[] emptyTableImg = RunSqlSession(emptyAccdb, db =>
        {
            ExecOk(db, "CREATE TABLE Currencies (CcyCode TEXT(3) CONSTRAINT PK_Ccy PRIMARY KEY, CcyName TEXT(30))");
            ExecOk(db, "CREATE TABLE FxRates (RateID COUNTER CONSTRAINT PK_FxR PRIMARY KEY, CcyCode TEXT(3), Rate DOUBLE)");
            ExecOk(db, "INSERT INTO Currencies (CcyCode, CcyName) VALUES ('USD', 'US Dollar')");
            ExecOk(db, "INSERT INTO Currencies (CcyCode, CcyName) VALUES ('EUR', 'Euro')");
            ExecOk(db, "ALTER TABLE FxRates ADD CONSTRAINT FK_FxR_Ccy FOREIGN KEY (CcyCode) REFERENCES Currencies (CcyCode)");
        });

        // Negative boundary 1: empty table (RowCount == 0) has no record for single-row 3201 burn -> disk counts stay (0, 0, 0, 0).
        byte[] afterEmptyFail = RunSqlSession([.. emptyTableImg], db =>
        {
            ExecAceError(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('JPY', 150.0)", 3201);
        });
        Assert.Equal((0u, 0u, 0u, 0u), ReadTableTdefCounts(afterEmptyFail, "FxRates"));

        // Populate row 1 ('USD', 1.0): RowCount=1, AutoNumber=1, PK.UniqueEntryCount=1, FK.UniqueEntryCount=1.
        byte[] populatedImg = RunSqlSession([.. emptyTableImg], db =>
        {
            ExecOk(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('USD', 1.0)");
        });
        Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(populatedImg, "FxRates"));

        // Positive recorded tuple: call 55 burns AutoNumber 1->2 and PK.UniqueEntryCount 1->2, keeping RowCount=1, FK.UEC=1.
        byte[] afterBurn = RunSqlSession([.. populatedImg], db =>
        {
            ExecAceError(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('JPY', 150.0)", 3201);
            Assert.Equal((1u, 2u, 2u, 1u), ReadTableTdefCounts(db.Image.Snapshot(), "FxRates"));

            // Subsequent valid insert in the same session receives RateID = 3 (distinct CcyCode 'EUR' bumps FK.UEC 1->2).
            ExecOk(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('EUR', 0.92)");
            var rows = db.ReadSelect("SELECT RateID, CcyCode FROM FxRates ORDER BY RateID");
            Assert.Equal<string>(["1|USD", "3|EUR"], [.. rows.Select(static r => $"{r[0].Integer}|{r[1].Text}")]);
        });
        Assert.Equal((2u, 3u, 3u, 2u), ReadTableTdefCounts(afterBurn, "FxRates"));

        // Reopen after burn only: next valid insert in a new session also receives RateID = 3 (duplicate CcyCode 'USD' keeps FK.UEC = 1).
        byte[] afterBurnOnly = RunSqlSession([.. populatedImg], db =>
        {
            ExecAceError(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('JPY', 150.0)", 3201);
        });
        Assert.Equal((1u, 2u, 2u, 1u), ReadTableTdefCounts(afterBurnOnly, "FxRates"));
        byte[] afterReopenInsert = RunSqlSession([.. afterBurnOnly], db =>
        {
            ExecOk(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('USD', 1.10)");
            var rows = db.ReadSelect("SELECT RateID, CcyCode FROM FxRates ORDER BY RateID");
            Assert.Equal<string>(["1|USD", "3|USD"], [.. rows.Select(static r => $"{r[0].Integer}|{r[1].Text}")]);
        });
        Assert.Equal((2u, 3u, 3u, 1u), ReadTableTdefCounts(afterReopenInsert, "FxRates"));

        // Negative boundary 2: explicit BeginTrans (Depth > 0) does not persist TDEF burn on disk (neither at failure nor on Rollback).
        using (var db = new WritableSqlFixture([.. populatedImg]))
        {
            Assert.Null(db.Workspace.BeginTrans());
            ExecAceError(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('JPY', 150.0)", 3201);
            Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(db.Image.Snapshot(), "FxRates"));
            ResolutionOutcome rb = db.Workspace.Rollback();
            Assert.True(rb.Succeeded, rb.Detail ?? rb.Open.ToString());
            Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(db.Image.Snapshot(), "FxRates"));
        }

        // Negative boundary 3: options: 0 (without dbFailOnError) does not burn on disk.
        byte[] afterNoFailOnError = RunSqlSession([.. populatedImg], db =>
        {
            ActionOutcome o = ActionExecutor.Execute("INSERT INTO FxRates (CcyCode, Rate) VALUES ('JPY', 150.0)", db, options: 0, source: ActionErrorSource.Database);
            Assert.True(o.Succeeded, o.Failure?.ToString());
            Assert.Equal(0, o.RecordsAffected);
        });
        Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(afterNoFailOnError, "FxRates"));

        // Negative boundary 4: ADO route (ActionErrorSource.Ado) does not widen into the DAO burn.
        byte[] afterAdoFail = RunSqlSession([.. populatedImg], db =>
        {
            ActionOutcome o = ActionExecutor.Execute("INSERT INTO FxRates (CcyCode, Rate) VALUES ('JPY', 150.0)", db, options: 128, source: ActionErrorSource.Ado);
            Assert.False(o.Succeeded);
            Assert.Equal(3201, o.Failure?.Number);
        });
        Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(afterAdoFail, "FxRates"));

        // Negative boundary 5: FROM-less INSERT ... SELECT (not INSERT ... VALUES) does not burn on disk.
        byte[] afterFromLessSelect = RunSqlSession([.. populatedImg], db =>
        {
            ExecAceError(db, "INSERT INTO FxRates (CcyCode, Rate) SELECT 'JPY', 150.0", 3201);
        });
        Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(afterFromLessSelect, "FxRates"));

        // Negative boundary 6: explicit AutoNumber assignment does not burn on disk.
        byte[] afterExplicitAuto = RunSqlSession([.. populatedImg], db =>
        {
            ExecAceError(db, "INSERT INTO FxRates (RateID, CcyCode, Rate) VALUES (10, 'JPY', 150.0)", 3201);
        });
        Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(afterExplicitAuto, "FxRates"));

        // Negative boundary 7: non-standard index layout (extra secondary index -> 3 physical indexes) does not burn on disk.
        byte[] threeIndexImg = RunSqlSession([.. populatedImg], db =>
        {
            ExecOk(db, "CREATE INDEX IX_FxR_Rate ON FxRates (Rate)");
        });
        Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(threeIndexImg, "FxRates"));
        byte[] afterThreeIndexFail = RunSqlSession([.. threeIndexImg], db =>
        {
            ExecAceError(db, "INSERT INTO FxRates (CcyCode, Rate) VALUES ('JPY', 150.0)", 3201);
        });
        Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(afterThreeIndexFail, "FxRates"));

        // Negative boundary 8: Jet 4 MDB format does not burn on disk.
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);
        byte[] populatedMdb = RunSqlSession([.. emptyMdb], db =>
        {
            ExecOk(db, "CREATE TABLE MdbParent (PID LONG CONSTRAINT PK_MP PRIMARY KEY)");
            ExecOk(db, "CREATE TABLE MdbChild (CID COUNTER CONSTRAINT PK_MC PRIMARY KEY, PID LONG, Rate DOUBLE)");
            ExecOk(db, "INSERT INTO MdbParent (PID) VALUES (1)");
            ExecOk(db, "ALTER TABLE MdbChild ADD CONSTRAINT FK_MC_MP FOREIGN KEY (PID) REFERENCES MdbParent (PID)");
            ExecOk(db, "INSERT INTO MdbChild (PID, Rate) VALUES (1, 1.0)");
        });
        Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(populatedMdb, "MdbChild"));
        byte[] afterMdbFail = RunSqlSession([.. populatedMdb], db =>
        {
            ExecAceError(db, "INSERT INTO MdbChild (PID, Rate) VALUES (999, 150.0)", 3201);
        });
        Assert.Equal((1u, 1u, 1u, 1u), ReadTableTdefCounts(afterMdbFail, "MdbChild"));
    }

    private static (uint RowCount, uint AutoNumber, uint Phys0UniqueEntries, uint Phys1UniqueEntries) ReadTableTdefCounts(byte[] image, string tableName)
    {
        using var db = new WritableSqlFixture(image);
        TableDefinition td = db.Table(tableName)!;
        uint p0 = td.PhysicalIndexes.Count > 0 ? td.PhysicalIndexes[0].UniqueEntryCount : 0u;
        uint p1 = td.PhysicalIndexes.Count > 1 ? td.PhysicalIndexes[1].UniqueEntryCount : 0u;
        return (td.RowCount, td.AutoNumber, p0, p1);
    }
}
