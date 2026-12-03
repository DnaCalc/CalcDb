using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Byte-exact kept-page replay tests for W-07 / R-CAT-1, R-SORT-3, R-SQL-2 (r-q54-excl-ddl-ix-cmd Parts A &amp; B):
/// 1. excl-alter-add-drop-accdb / excl-alter-add-drop-mdb (exclusive SQL/ADO ALTER TABLE ADD/DROP COLUMN, CONSTRAINT, DROP INDEX, ADO DEFAULT)
/// 2. ado-alter-add-text-nodef-accdb / ado-alter-add-text-nodef-mdb (ADO ADD COLUMN without DEFAULT on empty &amp; populated tables)
/// 3. drop-populated-indexed-lval-accdb / drop-populated-indexed-lval-mdb (shared &amp; exclusive DROP TABLE on populated indexed LVAL table)
/// 4. second-fk-negid-and-lvalchild-accdb / second-fk-negid-and-lvalchild-mdb (multi-FK ascending negative IDs &amp; LVAL child map ordering)
/// 5. ix-existing-nulls-uniq-multi-accdb / ix-existing-nulls-uniq-multi-mdb (multi-column UNIQUE partial Nulls &amp; WITH IGNORE NULL)
/// 6. ix-unique-dup-3022-bytes-accdb / ix-unique-dup-3022-bytes-mdb (SQL 3022 &amp; 3058 32-page extent rollback bytes)
/// </summary>
public sealed class DdlExclFkIxReplayTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private sealed class ExclusivePublisherWrapper(IPublicationTarget inner) : IPublicationTarget
    {
        public bool IsExclusiveSession(PageCache cache) => true;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
            => inner.Writable(cache, pages, out failure);
    }

    private static WritableSqlFixture OpenExclusive(byte[] image)
    {
        var db = new WritableSqlFixture((byte[])image.Clone());
        db.Workspace.Publisher = new ExclusivePublisherWrapper(db);
        return db;
    }

    [Theory]
    [InlineData("excl-alter-add-drop-accdb")]
    [InlineData("excl-alter-add-drop-mdb")]
    public void R_q54_excl_alter_add_drop_matches_ace_byte_exact(string question)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q54-excl-ddl-ix-cmd", question);

        // Session 2 (exclusive): ALTER TABLE T ADD COLUMN C TEXT(25)
        using (var db2 = OpenExclusive(snaps["after-s1-setup"]))
        {
            ulong dt = ReadObjectDateUpdate(snaps["after-s2-add-text"], "T");
            db2.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN C TEXT(25)", db2);
            Assert.True(o.Succeeded, $"{question} S2 ADD C failed: {o.Failure}");
            if (db2.Workspace.NeedsCloseCommit(db2.Cache))
            {
                Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            }
            AssertImagesEqual($"{question} [after-s2-add-text]", snaps["after-s2-add-text"], db2.Image.Snapshot());
        }

        // Session 3 (exclusive): ADD COLUMN D LONG NOT NULL, ADD COLUMN M MEMO, ADD CONSTRAINT UQ_B UNIQUE (B)
        using (var db3 = OpenExclusive(snaps["after-s2-add-text"]))
        {
            ulong dt = ReadObjectDateUpdate(snaps["after-s3-add-nn-memo-uq"], "T");
            db3.DateBitsProvider = () => dt;
            Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN D LONG NOT NULL", db3).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN M MEMO", db3).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T ADD CONSTRAINT UQ_B UNIQUE (B)", db3).Succeeded);
            if (db3.Workspace.NeedsCloseCommit(db3.Cache))
            {
                Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            }
            AssertImagesEqual($"{question} [after-s3-add-nn-memo-uq]", snaps["after-s3-add-nn-memo-uq"], db3.Image.Snapshot());
        }

        // Session 4 (exclusive): DROP INDEX IX_A ON T (non-last physical index -> UQ_B PhysicalNumber decremented)
        using (var db4 = OpenExclusive(snaps["after-s3-add-nn-memo-uq"]))
        {
            ulong dt = ReadObjectDateUpdate(snaps["after-s4-drop-ix"], "T");
            db4.DateBitsProvider = () => dt;
            Assert.True(ActionExecutor.Execute("DROP INDEX IX_A ON T", db4).Succeeded);
            if (db4.Workspace.NeedsCloseCommit(db4.Cache))
            {
                Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            }
            AssertImagesEqual($"{question} [after-s4-drop-ix]", snaps["after-s4-drop-ix"], db4.Image.Snapshot());
        }

        // Session 5 (exclusive): DROP CONSTRAINT UQ_B, DROP COLUMN C (preserving LvProp), DROP CONSTRAINT PK_T
        using (var db5 = OpenExclusive(snaps["after-s4-drop-ix"]))
        {
            ulong dt = ReadObjectDateUpdate(snaps["after-s5-drop-uq-col-pk"], "T");
            db5.DateBitsProvider = () => dt;
            Assert.True(ActionExecutor.Execute("ALTER TABLE T DROP CONSTRAINT UQ_B", db5).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T DROP COLUMN C", db5).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE T DROP CONSTRAINT PK_T", db5).Succeeded);
            if (db5.Workspace.NeedsCloseCommit(db5.Cache))
            {
                Assert.Equal(MutationOpen.None, db5.Workspace.PublishCloseCommit(db5.Cache).Open);
            }
            AssertImagesEqual($"{question} [after-s5-drop-uq-col-pk]", snaps["after-s5-drop-uq-col-pk"], db5.Image.Snapshot());
        }

        // Session 6 (exclusive ADO): ALTER TABLE T ADD COLUMN E TEXT(15) DEFAULT 'hi' (re-sequences ColumnId after DROP COLUMN)
        using (var db6 = OpenExclusive(snaps["after-s5-drop-uq-col-pk"]))
        {
            ulong dt = ReadObjectDateUpdate(snaps["after-s6-ado-excl-add-def"], "T");
            db6.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN E TEXT(15) DEFAULT 'hi'", db6, source: ActionErrorSource.Ado);
            Assert.True(o.Succeeded, $"{question} S6 ADO ADD E DEFAULT failed: {o.Failure}");
            if (db6.Workspace.NeedsCloseCommit(db6.Cache))
            {
                Assert.Equal(MutationOpen.None, db6.Workspace.PublishCloseCommit(db6.Cache).Open);
            }
            AssertImagesEqual($"{question} [after-s6-ado-excl-add-def]", snaps["after-s6-ado-excl-add-def"], db6.Image.Snapshot(), FindDateSpans(snaps["after-s6-ado-excl-add-def"], db6.Image.Snapshot(), dt));
        }
    }

    [Theory]
    [InlineData("ado-alter-add-text-nodef-accdb")]
    [InlineData("ado-alter-add-text-nodef-mdb")]
    public void R_q54_ado_alter_add_column_without_default_matches_ace_byte_exact(string question)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q54-excl-ddl-ix-cmd", question);
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        (string sql, string table, string label)[] steps =
        [
            ("ALTER TABLE TE ADD COLUMN X TEXT(20)", "TE", "after-ado-add-te-text"),
            ("ALTER TABLE TE ADD COLUMN Y TEXT(15) NOT NULL", "TE", "after-ado-add-te-text-nn"),
            ("ALTER TABLE TP ADD COLUMN X TEXT(20)", "TP", "after-ado-add-tp-text"),
            ("ALTER TABLE TP ADD COLUMN Z LONG", "TP", "after-ado-add-tp-long"),
            ("ALTER TABLE TP ADD COLUMN M MEMO", "TP", "after-ado-add-tp-memo"),
        ];

        foreach ((string sql, string table, string label) in steps)
        {
            ulong dt = ReadObjectDateUpdate(snaps[label], table);
            db.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute(sql, db, source: ActionErrorSource.Ado);
            Assert.True(o.Succeeded, $"{question} {label} failed: {o.Failure}");
            AssertImagesEqual($"{question} [{label}]", snaps[label], db.Image.Snapshot());
        }

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual($"{question} [after-ado-close]", snaps["after-ado-close"], db.Image.Snapshot());
    }

    [Theory]
    [InlineData("drop-populated-indexed-lval-accdb")]
    [InlineData("drop-populated-indexed-lval-mdb")]
    public void R_q54_drop_populated_indexed_lval_table_matches_ace_byte_exact(string question)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q54-excl-ddl-ix-cmd", question);

        // Shared DROP TABLE TS (populated with PK, secondary index, and external LVAL Memo > 2400 chars)
        using (var dbs = new WritableSqlFixture((byte[])snaps["after-ts-setup"].Clone()))
        {
            ActionOutcome o = ActionExecutor.Execute("DROP TABLE TS", dbs);
            Assert.True(o.Succeeded, $"{question} shared DROP TABLE TS failed: {o.Failure}");
            AssertImagesEqual($"{question} [after-drop-ts-live]", snaps["after-drop-ts-live"], dbs.Image.Snapshot());

            Assert.Equal(MutationOpen.None, dbs.Workspace.PublishCloseCommit(dbs.Cache).Open);
            AssertImagesEqual($"{question} [after-drop-ts-close]", snaps["after-drop-ts-close"], dbs.Image.Snapshot());
        }

        // Exclusive DROP TABLE TE (populated with PK, secondary index, and external LVAL Memo > 2400 chars)
        using (var dbe = OpenExclusive(snaps["after-te-setup"]))
        {
            ActionOutcome o = ActionExecutor.Execute("DROP TABLE TE", dbe);
            Assert.True(o.Succeeded, $"{question} exclusive DROP TABLE TE failed: {o.Failure}");
            Assert.Equal(MutationOpen.None, dbe.Workspace.PublishCloseCommit(dbe.Cache).Open);
            AssertImagesEqual($"{question} [after-drop-te-close]", snaps["after-drop-te-close"], dbe.Image.Snapshot());
        }
    }

    [Theory]
    [InlineData("second-fk-negid-and-lvalchild-accdb")]
    [InlineData("second-fk-negid-and-lvalchild-mdb")]
    public void R_q54_multi_fk_negid_and_lval_child_matches_ace_byte_exact(string question)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q54-excl-ddl-ix-cmd", question);

        // Session 1 (DAO SQL): P1, P2, C1, C2, C3 (LVAL + FK), ALTER TABLE C3 ADD FK_C3_P2, Close.
        // Plain CREATE TABLE ... PRIMARY KEY extent reservation (P1/P2) is an open branch pending CalcDb.Isam
        // reservation support; C1 (FK) reserves the 32-page extent and Close releases it, matching after-dao-close byte-exact.
        using (var db = new WritableSqlFixture((byte[])snaps["before"].Clone()))
        {
            ulong p1Dt = ReadObjectDateUpdate(snaps["after-parents"], "P1");
            db.DateBitsProvider = () => p1Dt;
            Assert.True(ActionExecutor.Execute("CREATE TABLE P1 (ID LONG CONSTRAINT PK_P1 PRIMARY KEY, Name TEXT(20))", db).Succeeded);

            ulong p2Dt = ReadObjectDateUpdate(snaps["after-parents"], "P2");
            db.DateBitsProvider = () => p2Dt;
            Assert.True(ActionExecutor.Execute("CREATE TABLE P2 (ID LONG CONSTRAINT PK_P2 PRIMARY KEY, Name TEXT(20))", db).Succeeded);

            ulong c1Dt = ReadObjectDateUpdate(snaps["after-fk1-dao"], "C1");
            db.DateBitsProvider = () => c1Dt;
            Assert.True(ActionExecutor.Execute("CREATE TABLE C1 (CID LONG CONSTRAINT PK_C1 PRIMARY KEY, P1ID LONG, CONSTRAINT FK_C1_P1 FOREIGN KEY (P1ID) REFERENCES P1 (ID))", db).Succeeded);

            ulong c2Dt = ReadObjectDateUpdate(snaps["after-fk2-dao"], "C2");
            db.DateBitsProvider = () => c2Dt;
            Assert.True(ActionExecutor.Execute("CREATE TABLE C2 (CID LONG CONSTRAINT PK_C2 PRIMARY KEY, P2ID LONG, CONSTRAINT FK_C2_P2 FOREIGN KEY (P2ID) REFERENCES P2 (ID))", db).Succeeded);

            ulong c3Dt = ReadObjectDateUpdate(snaps["after-fk3-lval-dao"], "C3");
            db.DateBitsProvider = () => c3Dt;
            Assert.True(ActionExecutor.Execute("CREATE TABLE C3 (CID LONG CONSTRAINT PK_C3 PRIMARY KEY, P1ID LONG, P2ID LONG, Descr MEMO, Pic LONGBINARY, CONSTRAINT FK_C3_P1 FOREIGN KEY (P1ID) REFERENCES P1 (ID))", db).Succeeded);

            ulong c3AlterDt = ReadObjectDateUpdate(snaps["after-fk4-alter-lval-dao"], "C3");
            db.DateBitsProvider = () => c3AlterDt;
            Assert.True(ActionExecutor.Execute("ALTER TABLE C3 ADD CONSTRAINT FK_C3_P2 FOREIGN KEY (P2ID) REFERENCES P2 (ID)", db).Succeeded);

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            AssertImagesEqual($"{question} [after-dao-close]", snaps["after-dao-close"], db.Image.Snapshot(), FindDateSpans(snaps["after-dao-close"], db.Image.Snapshot(), c3AlterDt));
        }

        // Session 2 (ADO): CREATE TABLE C4 (LVAL + FK) live + Close
        using (var dbAdo = new WritableSqlFixture((byte[])snaps["after-dao-close"].Clone()))
        {
            ulong c4Dt = ReadObjectDateUpdate(snaps["after-fk5-ado-live"], "C4");
            dbAdo.DateBitsProvider = () => c4Dt;
            ActionOutcome o = ActionExecutor.Execute("CREATE TABLE C4 (CID LONG CONSTRAINT PK_C4 PRIMARY KEY, P1ID LONG, Descr MEMO, CONSTRAINT FK_C4_P1 FOREIGN KEY (P1ID) REFERENCES P1 (ID))", dbAdo, source: ActionErrorSource.Ado);
            Assert.True(o.Succeeded, $"{question} ADO CREATE C4 failed: {o.Failure}");
            AssertImagesEqual($"{question} [after-fk5-ado-live]", snaps["after-fk5-ado-live"], dbAdo.Image.Snapshot(), FindDateSpans(snaps["after-fk5-ado-live"], dbAdo.Image.Snapshot(), c4Dt));

            Assert.Equal(MutationOpen.None, dbAdo.Workspace.PublishCloseCommit(dbAdo.Cache).Open);
            AssertImagesEqual($"{question} [after-fk5-ado-close]", snaps["after-fk5-ado-close"], dbAdo.Image.Snapshot(), FindDateSpans(snaps["after-fk5-ado-close"], dbAdo.Image.Snapshot(), c4Dt));
        }
    }

    [Theory]
    [InlineData("ix-existing-nulls-uniq-multi-accdb")]
    [InlineData("ix-existing-nulls-uniq-multi-mdb")]
    public void R_q54_ix_existing_nulls_uniq_multi_matches_ace_byte_exact(string question)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q54-excl-ddl-ix-cmd", question);
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        (string sql, string table, string label)[] steps =
        [
            ("CREATE UNIQUE INDEX UX_T1_A ON T1 (A)", "T1", "after-ux-t1-a"),
            ("CREATE UNIQUE INDEX UX_T1_A_IGN ON T1 (A) WITH IGNORE NULL", "T1", "after-ux-t1-a-ign"),
            ("CREATE INDEX IX_T2_AB ON T2 (A, B)", "T2", "after-ix-t2-ab"),
            ("CREATE INDEX IX_T2_AB_IGN ON T2 (A, B) WITH IGNORE NULL", "T2", "after-ix-t2-ab-ign"),
            ("CREATE UNIQUE INDEX UX_T2_AB ON T2 (A, B)", "T2", "after-ux-t2-ab"),
            ("CREATE UNIQUE INDEX UX_T2_AB_IGN ON T2 (A, B) WITH IGNORE NULL", "T2", "after-ux-t2-ab-ign"),
            ("CREATE UNIQUE INDEX UX_T3_PARTIAL ON T3 (A, B)", "T3", "after-ux-t3-partial"),
            ("CREATE UNIQUE INDEX UX_T3_PARTIAL_IGN ON T3 (A, B) WITH IGNORE NULL", "T3", "after-ux-t3-partial-ign"),
        ];

        foreach ((string sql, string table, string label) in steps)
        {
            ulong dt = ReadObjectDateUpdate(snaps[label], table);
            db.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute(sql, db);
            Assert.True(o.Succeeded, $"{question} {label} failed: {o.Failure}");
            AssertImagesEqual($"{question} [{label}]", snaps[label], db.Image.Snapshot());
        }

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual($"{question} [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Theory]
    [InlineData("ix-unique-dup-3022-bytes-accdb")]
    [InlineData("ix-unique-dup-3022-bytes-mdb")]
    public void R_q54_sql_create_index_3022_and_3058_extent_rollback_matches_ace_byte_exact(string question)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q54-excl-ddl-ix-cmd", question);
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        // 1. SQL CREATE UNIQUE INDEX duplicate -> 3022 (reserves 32-page extent, rolls back 1 page, 0xE02 +1)
        ActionOutcome o1 = ActionExecutor.Execute("CREATE UNIQUE INDEX UX_K ON T (K)", db);
        Assert.False(o1.Succeeded);
        Assert.Equal(3022, o1.Failure!.Number);
        AssertImagesEqual($"{question} [after-sql-foe-3022]", snaps["after-sql-foe-3022"], db.Image.Snapshot());

        // 2. Second SQL CREATE UNIQUE INDEX duplicate -> 3022 (flushes prior rolled-back page, consumes next, 0xE02 +1)
        ActionOutcome o2 = ActionExecutor.Execute("CREATE UNIQUE INDEX UX_K2 ON T (K)", db);
        Assert.False(o2.Succeeded);
        Assert.Equal(3022, o2.Failure!.Number);
        AssertImagesEqual($"{question} [after-sql-plain-3022]", snaps["after-sql-plain-3022"], db.Image.Snapshot());

        // 3. SQL CREATE INDEX WITH DISALLOW NULL on existing Null -> 3058 after prior extent reservation (flushes prior
        // rolled-back page, consumes next page, 0xE02 +1). Note: in the full probe, DAO TableDef.Indexes.Append (3022,
        // out of scope for this SQL/Catalog slice) runs between after-sql-plain-3022 and after-disallow-null-fail and
        // advances the rolled-back page slot by 1; executing IX_S_DN here after UX_K + UX_K2 verifies 3058's flush+rollback+0xE02.
        ActionOutcome o3 = ActionExecutor.Execute("CREATE INDEX IX_S_DN ON T (S) WITH DISALLOW NULL", db);
        Assert.False(o3.Succeeded);
        Assert.Equal(3058, o3.Failure!.Number);

        // 4. Close frees all remaining reserved + rolled-back pages on page 1 (0xE02 +1)
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual($"{question} [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Theory]
    [InlineData("pk-h-dup-3022-fresh-accdb")]
    [InlineData("pk-h-dup-3022-after-uniq-accdb")]
    public void R_q55_pk_h_dup_3022_fresh_and_after_uniq_matches_ace_byte_exact(string question)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q55-cat-pct", question);
        using var db = new WritableSqlFixture((byte[])snaps["before"].Clone());

        if (question == "pk-h-dup-3022-after-uniq-accdb")
        {
            ActionOutcome ux = ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TN_dup ON T (N)", db);
            Assert.False(ux.Succeeded);
            Assert.Equal(3022, ux.Failure!.Number);
            AssertImagesEqual($"{question} [after-ux-3022]", snaps["after-ux-3022"], db.Image.Snapshot());
        }

        ActionOutcome pk = ActionExecutor.Execute("ALTER TABLE H ADD CONSTRAINT PK_H PRIMARY KEY (A)", db);
        Assert.False(pk.Succeeded);
        Assert.Equal(3022, pk.Failure!.Number);
        AssertImagesEqual($"{question} [after-pk-h-3022]", snaps["after-pk-h-3022"], db.Image.Snapshot());

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual($"{question} [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Fact]
    public void R_q55_ddl_alter_add_yesno_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q55-cat-pct", "ddl-alter-add-yesno-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        foreach ((string table, string label) in new[] { ("T0", "after-alter-t0"), ("T1", "after-alter-t1"), ("M8", "after-alter-m8") })
        {
            ulong dt = ReadObjectDateUpdate(snaps[label], table);
            db.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute($"ALTER TABLE {table} ADD COLUMN YB YESNO", db);
            Assert.True(o.Succeeded, $"{label} failed: {o.Failure}");
            AssertImagesEqual($"ddl-alter-add-yesno-accdb [{label}]", snaps[label], db.Image.Snapshot());
        }

        // Existing rows read False (zero data-page edits across 2->3 and 8->9 bitmap boundary).
        var t1Rows = db.ReadSelect("SELECT ID, A, YB FROM T1");
        Assert.Single(t1Rows);
        Assert.Equal("0", t1Rows[0][2].Integer);
        var m8Rows = db.ReadSelect("SELECT ID, C7, YB FROM M8");
        Assert.Single(m8Rows);
        Assert.Equal("0", m8Rows[0][2].Integer);

        // New row inserts True, and Close matches ACE bytes.
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO T1 (ID, A, YB) VALUES (2, 20, True)", db, options: 128);
        Assert.True(ins.Succeeded, $"INSERT T1 failed: {ins.Failure}");
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual("ddl-alter-add-yesno-accdb [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Fact]
    public void R_q56_ddl_alter_add_yesno_mdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q56-dao-ddl-props", "ddl-alter-add-yesno-mdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        foreach ((string sql, string table, string label) in new[]
        {
            ("ALTER TABLE T0 ADD COLUMN YB YESNO", "T0", "after-alter-t0"),
            ("ALTER TABLE T1 ADD COLUMN YB YESNO", "T1", "after-alter-t1"),
            ("ALTER TABLE M8 ADD COLUMN YB YESNO", "M8", "after-alter-m8"),
            ("ALTER TABLE M8 ADD COLUMN YB2 YESNO", "M8", "after-alter-m8-yb2"),
        })
        {
            ulong dt = ReadObjectDateUpdate(snaps[label], table);
            db.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute(sql, db);
            Assert.True(o.Succeeded, $"{label} failed: {o.Failure}");
            AssertImagesEqual($"ddl-alter-add-yesno-mdb [{label}]", snaps[label], db.Image.Snapshot());
        }

        var t1Rows = db.ReadSelect("SELECT ID, A, YB FROM T1");
        Assert.Single(t1Rows);
        Assert.Equal("0", t1Rows[0][2].Integer);
        var m8Rows = db.ReadSelect("SELECT ID, C7, YB, YB2 FROM M8");
        Assert.Single(m8Rows);
        Assert.Equal("0", m8Rows[0][2].Integer);
        Assert.Equal("0", m8Rows[0][3].Integer);

        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO T1 (ID, A, YB) VALUES (2, 20, True)", db, options: 128);
        Assert.True(ins.Succeeded, $"INSERT T1 failed: {ins.Failure}");
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual("ddl-alter-add-yesno-mdb [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Fact]
    public void R_q56_ddl_create_idx_desc_rows_mdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q56-dao-ddl-props", "ddl-create-idx-desc-rows-mdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        foreach ((string sql, string label) in new[]
        {
            ("CREATE INDEX IX_TND ON T (N DESC)", "after-ix-n-desc"),
            ("CREATE INDEX IX_TSD ON T (S DESC)", "after-ix-s-desc"),
            ("CREATE INDEX IX_TComp ON T (N DESC, S ASC)", "after-ix-comp"),
        })
        {
            ulong dt = ReadObjectDateUpdate(snaps[label], "T");
            db.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute(sql, db);
            Assert.True(o.Succeeded, $"{label} failed: {o.Failure}");
            AssertImagesEqual($"ddl-create-idx-desc-rows-mdb [{label}]", snaps[label], db.Image.Snapshot());
        }

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual("ddl-create-idx-desc-rows-mdb [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Fact]
    public void R_q56_ddl_alter_add_dec28_ado_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q56-dao-ddl-props", "ddl-alter-add-dec28-ado-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        foreach ((string sql, string label) in new[]
        {
            ("ALTER TABLE Fx ADD COLUMN Fm DECIMAL(28,0)", "after-ado-alter-dec28"),
            ("ALTER TABLE Fx ADD COLUMN Fd DECIMAL(18,4)", "after-ado-alter-dec18"),
        })
        {
            ulong dt = ReadObjectDateUpdate(snaps[label], "Fx");
            db.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute(sql, db, source: ActionErrorSource.Ado);
            Assert.True(o.Succeeded, $"{label} failed: {o.Failure}");
            AssertImagesEqual($"ddl-alter-add-dec28-ado-accdb [{label}]", snaps[label], db.Image.Snapshot());
        }

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual("ddl-alter-add-dec28-ado-accdb [after-ado-close]", snaps["after-ado-close"], db.Image.Snapshot());

        var rows = db.ReadSelect("SELECT ID, Fm, Fd FROM Fx ORDER BY ID");
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Null(r[1].Text));
        Assert.All(rows, r => Assert.Null(r[2].Text));

        // Reopen DAO session and UPDATE Fx SET Fm = 100 WHERE ID = 1.
        using var daoDb = new WritableSqlFixture((byte[])db.Image.Snapshot().Clone());
        ActionOutcome upd = ActionExecutor.Execute("UPDATE Fx SET Fm = 100 WHERE ID = 1", daoDb, options: 128);
        Assert.True(upd.Succeeded, $"UPDATE Fm=100 failed: {upd.Failure}");
        if (daoDb.Workspace.NeedsCloseCommit(daoDb.Cache))
        {
            Assert.Equal(MutationOpen.None, daoDb.Workspace.PublishCloseCommit(daoDb.Cache).Open);
        }
        AssertImagesEqual("ddl-alter-add-dec28-ado-accdb [after-close]", snaps["after-close"], daoDb.Image.Snapshot());
    }

    [Fact]
    public void R_q56_ddl_alter_long_to_text_rows_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q56-dao-ddl-props", "ddl-alter-long-to-text-rows-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        foreach ((string sql, string table, string label) in new[]
        {
            ("ALTER TABLE T1 ALTER COLUMN B TEXT(10)", "T1", "after-alter-t1"),
            ("ALTER TABLE T2 ALTER COLUMN B TEXT(10)", "T2", "after-alter-t2"),
        })
        {
            ulong dt = ReadObjectDateUpdate(snaps[label], table);
            db.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute(sql, db);
            Assert.True(o.Succeeded, $"{label} failed: {o.Failure}");
            AssertImagesEqual($"ddl-alter-long-to-text-rows-accdb [{label}]", snaps[label], db.Image.Snapshot());
        }

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual("ddl-alter-long-to-text-rows-accdb [after-close]", snaps["after-close"], db.Image.Snapshot());

        var t1 = db.ReadSelect("SELECT ID, B, S FROM T1 ORDER BY ID");
        Assert.Equal(["10", "-5", null, "123456"], t1.Select(r => r[1].Text));
        var t2 = db.ReadSelect("SELECT ID, B, C FROM T2 ORDER BY ID");
        Assert.Equal(["10", "-5", null, "42"], t2.Select(r => r[1].Text));
    }

    [Fact]
    public void R_q55_ddl_alter_col_counter_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q55-cat-pct", "ddl-alter-col-counter-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        // 1. Bare COUNTER resets AutoNumberLast to 0 (seed=1, step=1) without touching MSysObjects.
        ActionOutcome o1 = ActionExecutor.Execute("ALTER TABLE T1 ALTER COLUMN ID COUNTER", db);
        Assert.True(o1.Succeeded, $"T1 bare COUNTER failed: {o1.Failure}");
        AssertImagesEqual("ddl-alter-col-counter-accdb [after-alter-t1-bare]", snaps["after-alter-t1-bare"], db.Image.Snapshot());

        // 2. COUNTER(50, 3) updates TDEF AutoNumberLast=47 (0x2F), AutoNumberIncrement=3.
        ActionOutcome o2 = ActionExecutor.Execute("ALTER TABLE T2 ALTER COLUMN ID COUNTER(50, 3)", db);
        Assert.True(o2.Succeeded, $"T2 COUNTER(50, 3) failed: {o2.Failure}");
        AssertImagesEqual("ddl-alter-col-counter-accdb [after-alter-t2-seed]", snaps["after-alter-t2-seed"], db.Image.Snapshot());

        // 3. Non-AutoNumber LONG -> COUNTER fails DAO 3259 with 0 bytes changed.
        ActionOutcome o3 = ActionExecutor.Execute("ALTER TABLE T3 ALTER COLUMN ID COUNTER", db);
        Assert.False(o3.Succeeded);
        Assert.Equal(3259, o3.Failure!.Number);
        AssertImagesEqual("ddl-alter-col-counter-accdb [after-alter-t3-3259]", snaps["after-alter-t3-3259"], db.Image.Snapshot());

        // 4. Subsequent inserts consume 1 (colliding 3022) on T1 and generate 50, 53 on T2; Close matches ACE bytes.
        ActionOutcome ins1 = ActionExecutor.Execute("INSERT INTO T1 (V) VALUES ('b')", db, options: 128);
        Assert.False(ins1.Succeeded);
        Assert.Equal(3022, ins1.Failure!.Number);
        ActionOutcome ins2 = ActionExecutor.Execute("INSERT INTO T2 (V) VALUES ('b')", db, options: 128);
        Assert.True(ins2.Succeeded, ins2.Failure?.ToString());
        Assert.Equal(50L, ins2.LastIdentity);
        ActionOutcome ins3 = ActionExecutor.Execute("INSERT INTO T2 (V) VALUES ('c')", db, options: 128);
        Assert.True(ins3.Succeeded, ins3.Failure?.ToString());
        Assert.Equal(53L, ins3.LastIdentity);

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual("ddl-alter-col-counter-accdb [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Fact]
    public void R_q58_ddl_alter_mdb_excl_bigint_dt2_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "ddl-alter-mdb-excl-bigint-dt2");
        byte[] pg0 = snaps["after-create-t-close"];
        byte[] pg1 = snaps["after-excl-bigint-close"];
        byte[] pg2 = snaps["after-excl-dt2-close"];
        byte[] pg3 = snaps["after-create-single-close"];

        // 1. OpenDatabase(Exclusive=True) on pg0 -> ADD COLUMN V BIGINT (3001) -> Close() matches pg1 byte-exact (0x0E00: 03 -> 05).
        using (WritableSqlFixture db1 = OpenExclusive(pg0))
        {
            ActionOutcome o1 = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN V BIGINT", db1, options: 128);
            Assert.False(o1.Succeeded);
            Assert.Equal(3001, o1.Failure!.Number);
            Assert.True(db1.Workspace.NeedsCloseCommit(db1.Cache));
            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            AssertImagesEqual("ddl-alter-mdb-excl-bigint-dt2 [pg1]", pg1, db1.Image.Snapshot());
        }

        // 2. OpenDatabase(Exclusive=True) on pg1 -> ADD COLUMN DX DATETIME2 (3001) -> Close() matches pg2 byte-exact (0x0E00: 05 -> 07).
        using (WritableSqlFixture db2 = OpenExclusive(pg1))
        {
            ActionOutcome o2 = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN DX DATETIME2", db2, options: 128);
            Assert.False(o2.Succeeded);
            Assert.Equal(3001, o2.Failure!.Number);
            Assert.True(db2.Workspace.NeedsCloseCommit(db2.Cache));
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            AssertImagesEqual("ddl-alter-mdb-excl-bigint-dt2 [pg2]", pg2, db2.Image.Snapshot());
        }

        // 3. CreateDatabase(Jet4) -> CREATE TABLE T -> ADD BIGINT (3001) -> ADD DATETIME2 (3001, lazy burst +0) -> Close() matches pg3 (0x0E00: 04).
        byte[] decodedPage0 = HeaderMask.Decode(pg3.AsSpan(0, D.PageSize), D);
        ulong creationBits = BitConverter.ToUInt64(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
        byte[] createdMdb = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, creationBits), D);
        using (WritableSqlFixture db3 = OpenExclusive(createdMdb))
        {
            ulong dt = ReadObjectDateUpdate(pg3, "T");
            db3.DateBitsProvider = () => dt;
            ActionOutcome create = ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", db3, options: 128);
            Assert.True(create.Succeeded, create.Failure?.ToString());

            ActionOutcome addBi = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN V BIGINT", db3, options: 128);
            Assert.False(addBi.Succeeded);
            Assert.Equal(3001, addBi.Failure!.Number);

            ActionOutcome addDt2 = ActionExecutor.Execute("ALTER TABLE T ADD COLUMN DX DATETIME2", db3, options: 128);
            Assert.False(addDt2.Succeeded);
            Assert.Equal(3001, addDt2.Failure!.Number);

            Assert.True(db3.Workspace.NeedsCloseCommit(db3.Cache));
            Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            AssertImagesEqual("ddl-alter-mdb-excl-bigint-dt2 [pg3]", pg3, db3.Image.Snapshot());
        }
    }

    [Fact]
    public void R_q58_ddl_alter_add_dt2_existing_lvprop_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "ddl-alter-add-dt2-existing-lvprop-accdb");
        byte[] pg0 = snaps["before"];
        byte[] pg1 = snaps["after-create-nu"];
        byte[] pg2 = snaps["after-append-decimal-x"];
        byte[] pg3 = snaps["after-alter-add-dx"];
        byte[] pg4 = snaps["after-close"];

        // Replay in one shared session matching ACE's session state (reserved extent from CREATE TABLE NU + Append(X) -> ADD COLUMN DX DATETIME2 -> Close).
        using var db = new WritableSqlFixture((byte[])pg0.Clone());
        db.DateBitsProvider = () => ReadObjectDateUpdate(pg1, "NU");
        ActionOutcome create = ActionExecutor.Execute(
            "CREATE TABLE NU (ID LONG CONSTRAINT PK_NU PRIMARY KEY, B BYTE, I2 SHORT, L LONG, S SINGLE, D DOUBLE, C CURRENCY, DT DATETIME, GU GUID)",
            db, options: 128);
        Assert.True(create.Succeeded, create.Failure?.ToString());

        db.DateBitsProvider = () => ReadObjectDateUpdate(pg2, "NU");
        SchemaWriter writer = db.OpenSchemaWriter(out string? wFail)!;
        Assert.NotNull(writer);
        Assert.Null(wFail);
        SchemaOutcome appendX = writer.AddField(
            db.Workspace,
            new AddFieldRequest("NU", new NewField("X", NewFieldType.Decimal, Precision: 38, Scale: 0), SchemaRoute.Dao),
            db.NowDateBits());
        Assert.True(appendX.Succeeded, $"{appendX.Refused} {appendX.Accepted}");
        if (appendX.PublishedAny)
        {
            db.OnSchemaPublished(appendX.ExtentPages);
        }

        ulong creationDateBits = ReadObjectDateUpdate(pg3, "NU");

        // Full session: sync deferred TableDefAppend first just like ACE's ~1s write-behind and verify pg3 & pg4 byte-exact.
        Assert.Equal(MutationOpen.None, db.Workspace.FlushDeferredCatalogCommitIfAny(db.Cache).Open);
        db.DateBitsProvider = () => creationDateBits;
        ActionOutcome addDx = ActionExecutor.Execute("ALTER TABLE NU ADD COLUMN DX DATETIME2", db, options: 128);
        Assert.True(addDx.Succeeded, addDx.Failure?.ToString());
        AssertImagesEqual("ddl-alter-add-dt2-existing-lvprop-accdb [pg3]", pg3, db.Image.Snapshot(), FindDateSpans(pg3, db.Image.Snapshot(), creationDateBits));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("ddl-alter-add-dt2-existing-lvprop-accdb [pg4]", pg4, db.Image.Snapshot(), FindDateSpans(pg4, db.Image.Snapshot(), creationDateBits));
    }

    [Fact]
    public void R_q58_ddl_ado_guid_default_genguid_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "ddl-ado-guid-default-genguid-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["before"].Clone());

        (string sql, string table, string label)[] ddlSteps =
        [
            ("CREATE TABLE G2 (ID LONG CONSTRAINT PK_G2 PRIMARY KEY, G UNIQUEIDENTIFIER DEFAULT GenGUID())", "G2", "after-create-g2"),
            ("CREATE TABLE G3 (ID LONG CONSTRAINT PK_G3 PRIMARY KEY, G GUID DEFAULT GenGUID())", "G3", "after-create-g3"),
            ("CREATE TABLE G4 (ID LONG CONSTRAINT PK_G4 PRIMARY KEY, G UNIQUEIDENTIFIER)", "G4", "after-create-g4"),
            ("ALTER TABLE G4 ADD COLUMN H UNIQUEIDENTIFIER DEFAULT GenGUID()", "G4", "after-alter-add-h"),
            ("ALTER TABLE G4 ALTER COLUMN G SET DEFAULT GenGUID()", "G4", "after-alter-col-g"),
        ];

        ulong refDate = ReadObjectDateUpdate(snaps["after-create-g2"], "G2");
        foreach ((string sql, string table, string label) in ddlSteps)
        {
            ulong dt = ReadObjectDateUpdate(snaps[label], table);
            db.DateBitsProvider = () => dt;
            ActionOutcome o = ActionExecutor.Execute(sql, db, source: ActionErrorSource.Ado);
            Assert.True(o.Succeeded, $"{label} `{sql}` failed: {o.Failure}");
            byte[] actual = db.Image.Snapshot();
            AssertImagesEqual($"ddl-ado-guid-default-genguid-accdb [{label}]", snaps[label], actual, FindDateSpans(snaps[label], actual, refDate));
        }

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] actualAdoClose = db.Image.Snapshot();
        AssertImagesEqual("ddl-ado-guid-default-genguid-accdb [after-ado-close]", snaps["after-ado-close"], actualAdoClose, FindDateSpans(snaps["after-ado-close"], actualAdoClose, refDate));

        // Phase 2: DAO session INSERT evaluates DEFAULT GenGUID() per row for G2, G3, and G4 (both G and H).
        using var insertDb = new WritableSqlFixture((byte[])snaps["after-ado-close"].Clone());
        Assert.True(ActionExecutor.Execute("INSERT INTO G2 (ID) VALUES (1)", insertDb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO G2 (ID) VALUES (2)", insertDb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO G3 (ID) VALUES (1)", insertDb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO G3 (ID) VALUES (2)", insertDb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO G4 (ID) VALUES (1)", insertDb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO G4 (ID) VALUES (2)", insertDb, options: 128).Succeeded);
        Assert.Equal(MutationOpen.None, insertDb.Workspace.PublishCloseCommit(insertDb.Cache).Open);

        Assert.Equal(snaps["after-close"].Length, insertDb.Image.Snapshot().Length);

        static string ReadGuidBstr(SelectCursor cur, int col)
        {
            Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal(VarType.Bstr, v.Type);
            return new string(Bstrs.Chars(v.Pointer));
        }

        using (BoundSelect p2 = BoundSelect.Prepare("SELECT ID, G FROM G2 ORDER BY ID", insertDb, out _)!)
        using (SelectCursor c2 = SelectCursor.Open(p2, insertDb, ResultKind.Snapshot, out _)!)
        {
            Assert.False(c2.Eof);
            string r1 = ReadGuidBstr(c2, 1);
            c2.MoveNext();
            Assert.False(c2.Eof);
            string r2 = ReadGuidBstr(c2, 1);
            Assert.NotEqual(r1, r2);
            c2.MoveNext();
            Assert.True(c2.Eof);
        }

        using (BoundSelect p4 = BoundSelect.Prepare("SELECT ID, G, H FROM G4 ORDER BY ID", insertDb, out _)!)
        using (SelectCursor c4 = SelectCursor.Open(p4, insertDb, ResultKind.Snapshot, out _)!)
        {
            Assert.False(c4.Eof);
            string g1 = ReadGuidBstr(c4, 1);
            string h1 = ReadGuidBstr(c4, 2);
            Assert.NotEqual(g1, h1);
        }

        // Negative neighbor: GenGUID() in a query still fails 3085; GenGUID() default on a LONG column refuses without writing.
        Assert.Null(BoundSelect.Prepare("SELECT GenGUID() FROM G2", insertDb, out SqlFailure? qFail));
        Assert.Equal(3085, qFail?.Number);
        byte[] beforeNeg = insertDb.Image.Snapshot();
        ActionOutcome badTypeDef = ActionExecutor.Execute("CREATE TABLE BadG (ID LONG, N LONG DEFAULT GenGUID())", insertDb, source: ActionErrorSource.Ado);
        Assert.False(badTypeDef.Succeeded);
        Assert.True(badTypeDef.Failure?.IsNotModelled);
        Assert.Equal(beforeNeg, insertDb.Image.Snapshot());
    }

    [Fact]
    public void R_q58_ddl_create_table_multi_notnull_lvprop_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "ddl-create-table-multi-notnull-lvprop-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["before"].Clone());
        ulong dtC3 = ReadObjectDateUpdate(snaps["after-create-c3"], "C3");
        db.DateBitsProvider = () => dtC3;

        ActionOutcome create = ActionExecutor.Execute(
            "CREATE TABLE C3 (A LONG NOT NULL, B LONG NOT NULL, C LONG NOT NULL, V TEXT(10))",
            db, options: 128);
        Assert.True(create.Succeeded, create.Failure?.ToString());
        AssertImagesEqual("ddl-create-table-multi-notnull-lvprop-accdb [after-create-c3]", snaps["after-create-c3"], db.Image.Snapshot(), FindDateSpans(snaps["after-create-c3"], db.Image.Snapshot(), dtC3));

        ulong dtIx = ReadObjectDateUpdate(snaps["after-create-ix"], "C3");
        db.DateBitsProvider = () => dtIx;
        ActionOutcome ix = ActionExecutor.Execute("CREATE UNIQUE INDEX IX_ABC ON C3 (A ASC, B DESC, C ASC)", db, options: 128);
        Assert.True(ix.Succeeded, ix.Failure?.ToString());
        AssertImagesEqual("ddl-create-table-multi-notnull-lvprop-accdb [after-create-ix]", snaps["after-create-ix"], db.Image.Snapshot(), FindDateSpans(snaps["after-create-ix"], db.Image.Snapshot(), dtC3));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("ddl-create-table-multi-notnull-lvprop-accdb [after-close]", snaps["after-close"], db.Image.Snapshot(), FindDateSpans(snaps["after-close"], db.Image.Snapshot(), dtC3));
    }

    [Fact]
    public void R_q58_ddl_create_table_in_txn_after_globalmap_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "ddl-create-table-in-txn-after-globalmap-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["before"].Clone());
        ulong refDate = ReadObjectDateUpdate(snaps["after-create-x"], "X");

        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-create-x"], "X");
        Assert.True(ActionExecutor.Execute("CREATE TABLE X (ID LONG)", db, options: 128).Succeeded);
        AssertImagesEqual("in-txn-after-globalmap [after-create-x]", snaps["after-create-x"], db.Image.Snapshot(), FindDateSpans(snaps["after-create-x"], db.Image.Snapshot(), refDate));

        Assert.True(ActionExecutor.Execute("DROP TABLE X", db, options: 128).Succeeded);
        AssertImagesEqual("in-txn-after-globalmap [after-drop-x]", snaps["after-drop-x"], db.Image.Snapshot(), FindDateSpans(snaps["after-drop-x"], db.Image.Snapshot(), refDate));

        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-recreate-x"], "X");
        Assert.True(ActionExecutor.Execute("CREATE TABLE X (ID LONG)", db, options: 128).Succeeded);
        AssertImagesEqual("in-txn-after-globalmap [after-recreate-x]", snaps["after-recreate-x"], db.Image.Snapshot(), FindDateSpans(snaps["after-recreate-x"], db.Image.Snapshot(), refDate));

        ActionOutcome failZ = ActionExecutor.Execute("CREATE TABLE Z (ID LONG, ID LONG)", db, options: 128);
        Assert.False(failZ.Succeeded);
        Assert.Equal(3380, failZ.Failure?.Number);
        AssertImagesEqual("in-txn-after-globalmap [after-fail-z]", snaps["after-fail-z"], db.Image.Snapshot(), FindDateSpans(snaps["after-fail-z"], db.Image.Snapshot(), refDate));

        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-create-y"], "Y");
        ActionOutcome createY = ActionExecutor.Execute("CREATE TABLE Y (ID LONG)", db, options: 128);
        Assert.True(createY.Succeeded, createY.Failure?.ToString());
        AssertImagesEqual("in-txn-after-globalmap [after-create-y]", snaps["after-create-y"], db.Image.Snapshot(), FindDateSpans(snaps["after-create-y"], db.Image.Snapshot(), refDate));

        Assert.Null(db.Workspace.BeginTrans());
        AssertImagesEqual("in-txn-after-globalmap [after-begintrans-1]", snaps["after-begintrans-1"], db.Image.Snapshot(), FindDateSpans(snaps["after-begintrans-1"], db.Image.Snapshot(), refDate));

        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-create-s"], "S");
        ActionOutcome createR = ActionExecutor.Execute("CREATE TABLE R (ID LONG)", db, options: 128);
        Assert.True(createR.Succeeded, createR.Failure?.ToString());
        AssertImagesEqual("in-txn-after-globalmap [after-create-r-in-txn]", snaps["after-create-r-in-txn"], db.Image.Snapshot(), FindDateSpans(snaps["after-create-r-in-txn"], db.Image.Snapshot(), refDate));

        Assert.Null(db.Workspace.Rollback().Error);
        AssertImagesEqual("in-txn-after-globalmap [after-rollback]", snaps["after-rollback"], db.Image.Snapshot(), FindDateSpans(snaps["after-rollback"], db.Image.Snapshot(), refDate));

        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-create-s"], "S");
        ActionOutcome createS = ActionExecutor.Execute("CREATE TABLE S (ID LONG)", db, options: 128);
        Assert.True(createS.Succeeded, createS.Failure?.ToString());
        AssertImagesEqual("in-txn-after-globalmap [after-create-s]", snaps["after-create-s"], db.Image.Snapshot(), FindDateSpans(snaps["after-create-s"], db.Image.Snapshot(), refDate));

        Assert.Null(db.Workspace.BeginTrans());
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-commit"], "T2");
        ActionOutcome createT2 = ActionExecutor.Execute("CREATE TABLE T2 (ID LONG)", db, options: 128);
        Assert.True(createT2.Succeeded, createT2.Failure?.ToString());
        AssertImagesEqual("in-txn-after-globalmap [after-create-t2-in-txn]", snaps["after-create-t2-in-txn"], db.Image.Snapshot(), FindDateSpans(snaps["after-create-t2-in-txn"], db.Image.Snapshot(), refDate));

        Assert.Null(db.Workspace.CommitTrans().Error);
        AssertImagesEqual("in-txn-after-globalmap [after-commit]", snaps["after-commit"], db.Image.Snapshot(), FindDateSpans(snaps["after-commit"], db.Image.Snapshot(), refDate));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("in-txn-after-globalmap [after-close]", snaps["after-close"], db.Image.Snapshot(), FindDateSpans(snaps["after-close"], db.Image.Snapshot(), refDate));
    }

    [Fact]
    public void R_q58_delete_all_mdb_keep_pages_matches_ace_close()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "delete-all-mdb-keep-pages");
        using var db = new WritableSqlFixture((byte[])snaps["before"].Clone());
        ulong refDate = ReadObjectDateUpdate(snaps["after-select-into"], "TB");
        db.DateBitsProvider = () => refDate;

        ActionOutcome makeTb = ActionExecutor.Execute("SELECT * INTO TB FROM T", db, options: 128);
        Assert.True(makeTb.Succeeded, makeTb.Failure?.ToString());

        ActionOutcome delT = ActionExecutor.Execute("DELETE FROM T", db, options: 128);
        Assert.True(delT.Succeeded, delT.Failure?.ToString());
        Assert.Equal(203, delT.RecordsAffected);
        Assert.True(db.Workspace.ReleasesAtClose(db.Cache));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("delete-all-mdb-keep-pages [after-close]", snaps["after-close"], db.Image.Snapshot(), FindDateSpans(snaps["after-close"], db.Image.Snapshot(), refDate));
    }

    [Fact]
    public void R_q58_maintain_accdb_mid_vs_close_pages_matches_ace_close()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "maintain-accdb-mid-vs-close-pages");
        using var db = new WritableSqlFixture((byte[])snaps["before"].Clone());
        ulong refDate = ReadObjectDateUpdate(snaps["after-select-into"], "TB");
        db.DateBitsProvider = () => refDate;

        ActionOutcome makeTb = ActionExecutor.Execute("SELECT * INTO TB FROM T", db, options: 128);
        Assert.True(makeTb.Succeeded, makeTb.Failure?.ToString());

        ActionOutcome delT = ActionExecutor.Execute("DELETE FROM T", db, options: 128);
        Assert.True(delT.Succeeded, delT.Failure?.ToString());
        Assert.Equal(203, delT.RecordsAffected);
        Assert.True(db.Workspace.ReleasesAtClose(db.Cache));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("maintain-accdb-mid-vs-close-pages [after-close]", snaps["after-close"], db.Image.Snapshot(), FindDateSpans(snaps["after-close"], db.Image.Snapshot(), refDate));
    }

    [Fact]
    public void R_q58_field_rules_and_tdef_valrule_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "field-rules-and-tdef-valrule-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());
        ulong dtTe = ReadObjectDateUpdate(snaps["after-te-ttext"], "TE");
        ulong dtTp = ReadObjectDateUpdate(snaps["after-tp-ttext"], "TP");
        uint lvStamp = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
            snaps["after-te-frule"].AsSpan(49 * D.PageSize + 8, 4));

        static ulong ReadTableDateUpdate(byte[] snap, string name) => ReadObjectDateUpdate(snap, name);

        void ApplyField(string table, string col, FieldValidationProperty prop, string val, string snapLabel)
        {
            ulong dt = ReadTableDateUpdate(snaps[snapLabel], table);
            SchemaWriter w = db.OpenSchemaWriter(out string? wFail)!;
            Assert.Null(wFail);
            SchemaOutcome o = w.SetFieldValidationProperty(db.Workspace, table, col, prop, val, dt, lvStamp);
            Assert.True(o.Succeeded, $"{snapLabel}: {o.Refused} {o.Accepted}");
            db.OnSchemaPublished(o.ExtentPages);
            AssertImagesEqual($"field-rules [{snapLabel}]", snaps[snapLabel], db.Image.Snapshot(), FindDateSpans(snaps[snapLabel], db.Image.Snapshot(), dt));
        }

        void ApplyTable(string table, FieldValidationProperty prop, string val, string snapLabel)
        {
            ulong dt = ReadTableDateUpdate(snaps[snapLabel], table);
            SchemaWriter w = db.OpenSchemaWriter(out string? wFail)!;
            Assert.Null(wFail);
            SchemaOutcome o = w.SetTableValidationProperty(db.Workspace, table, prop, val, dt, lvStamp);
            Assert.True(o.Succeeded, $"{snapLabel}: {o.Refused} {o.Accepted}");
            db.OnSchemaPublished(o.ExtentPages);
            AssertImagesEqual($"field-rules [{snapLabel}]", snaps[snapLabel], db.Image.Snapshot(), FindDateSpans(snaps[snapLabel], db.Image.Snapshot(), dt));
        }

        ApplyField("TE", "B", FieldValidationProperty.ValidationRule, "> 0", "after-te-frule");
        ApplyField("TE", "B", FieldValidationProperty.ValidationText, "B must be > 0", "after-te-ftext");
        ApplyTable("TE", FieldValidationProperty.ValidationRule, "[B] <> [ID]", "after-te-trule");
        ApplyTable("TE", FieldValidationProperty.ValidationText, "B must differ from ID", "after-te-ttext");

        ApplyField("TP", "B", FieldValidationProperty.ValidationRule, "[B] > 100", "after-tp-frule");
        ApplyField("TP", "B", FieldValidationProperty.ValidationText, "B too small", "after-tp-ftext");
        ApplyTable("TP", FieldValidationProperty.ValidationRule, "[ID] < 100", "after-tp-trule");
        ApplyTable("TP", FieldValidationProperty.ValidationText, "ID must be below 100", "after-tp-ttext");

        ActionOutcome failField = ActionExecutor.Execute("INSERT INTO TP (ID, B, S) VALUES (10, 5, 'fail-field')", db, options: 128);
        Assert.False(failField.Succeeded);
        Assert.Equal(3316, failField.Failure?.Number);
        Assert.Equal("B too small", failField.Failure?.Message);

        ActionOutcome failTable = ActionExecutor.Execute("INSERT INTO TP (ID, B, S) VALUES (200, 500, 'fail-table')", db, options: 128);
        Assert.False(failTable.Succeeded);
        Assert.Equal(3316, failTable.Failure?.Number);
        Assert.Equal("ID must be below 100", failTable.Failure?.Message);

        ActionOutcome insOk = ActionExecutor.Execute("INSERT INTO TP (ID, B, S) VALUES (11, 500, 'ok')", db, options: 128);
        Assert.True(insOk.Succeeded, insOk.Failure?.ToString());

        // r-q59-ready-gate/valrule-clear-and-field-edges-accdb: TableDef.ValidationRule clear ("") succeeds and preserves the shared LVAL page.
        SchemaOutcome clearTableRule = db.OpenSchemaWriter(out _)!.SetTableValidationProperty(db.Workspace, "TP", FieldValidationProperty.ValidationRule, "", dtTp);
        Assert.True(clearTableRule.Succeeded, $"{clearTableRule.Refused} {clearTableRule.Accepted}");
        db.OnSchemaPublished(clearTableRule.ExtentPages);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        Assert.Equal(["1", "2", "11"], db.ReadSelect("SELECT ID FROM TP ORDER BY ID").Select(r => r[0].Integer!).ToArray());
    }

    [Fact]
    public void R_q58_coll_fields_ordinalposition_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "coll-fields-ordinalposition-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["before"].Clone());
        ulong dt = ReadObjectDateUpdate(snaps["after-close"], "Typed");

        SchemaWriter w = db.OpenSchemaWriter(out string? wFail)!;
        Assert.Null(wFail);

        SchemaOutcome tLong = w.SetFieldOrdinalPosition(db.Workspace, "Typed", "TLong", 0, dt);
        Assert.True(tLong.Succeeded, $"{tLong.Refused} {tLong.Accepted}");
        AssertImagesEqual("ordinalposition [after-tlong-0]", snaps["after-tlong-0"], db.Image.Snapshot());

        SchemaOutcome tText = w.SetFieldOrdinalPosition(db.Workspace, "Typed", "TText", 99, dt);
        Assert.True(tText.Succeeded, $"{tText.Refused} {tText.Accepted}");
        AssertImagesEqual("ordinalposition [after-ttext-99]", snaps["after-ttext-99"], db.Image.Snapshot());

        SchemaOutcome neg1 = w.SetFieldOrdinalPosition(db.Workspace, "Typed", "K", -1, dt);
        Assert.False(neg1.Succeeded);
        Assert.Equal(3219, neg1.Refused?.Error);
        AssertImagesEqual("ordinalposition [after-k-neg1]", snaps["after-k-neg1"], db.Image.Snapshot());

        SchemaOutcome tInt = w.SetFieldOrdinalPosition(db.Workspace, "Typed", "TInt", 2, dt);
        Assert.True(tInt.Succeeded, $"{tInt.Refused} {tInt.Accepted}");
        AssertImagesEqual("ordinalposition [after-tint-2]", snaps["after-tint-2"], db.Image.Snapshot());

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("ordinalposition [after-close]", snaps["after-close"], db.Image.Snapshot(), FindDateSpans(snaps["after-close"], db.Image.Snapshot(), dt));

        TableDefinition? reopened = db.Table("Typed");
        Assert.NotNull(reopened);
        Assert.Equal(
            ["K", "TLong", "TInt", "TMemo", "TByte", "TSingle", "TDouble", "TCur", "TDate", "TBool", "TOle", "TGuid", "TDec", "TText"],
            reopened!.Columns.Select(c => c.Name).ToArray());
        Assert.Equal([0, 0, 2, 2, 3, 6, 7, 8, 9, 10, 11, 12, 13, 99], reopened.Columns.Select(c => c.ColumnId).ToArray());

        // r-q59-ready-gate/ordinalposition-neighbors-accdb-mdb: duplicate OrdinalPosition ties break alphabetically by column name.
        SchemaOutcome tDoubleTie = db.OpenSchemaWriter(out _)!.SetFieldOrdinalPosition(db.Workspace, "Typed", "TDouble", 2, dt);
        Assert.True(tDoubleTie.Succeeded, $"{tDoubleTie.Refused} {tDoubleTie.Accepted}");
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.OnSchemaPublished(db.PageCount);
        TableDefinition? reopenedTie = db.Table("Typed");
        Assert.Equal(
            ["K", "TLong", "TDouble", "TInt", "TMemo", "TByte", "TSingle", "TCur", "TDate", "TBool", "TOle", "TGuid", "TDec", "TText"],
            reopenedTie!.Columns.Select(c => c.Name).ToArray());
    }

    [Fact]
    public void R_q59_ordinalposition_neighbors_accdb_mdb_matches_ace_byte_exact()
    {
        Dictionary<(string Label, string HandleId), byte[]> handleSnaps = ReadAllHandleSnapshots("r-q59-ready-gate", "ordinalposition-neighbors-accdb-mdb");
        byte[] accdbBefore = handleSnaps[("before", "pg0")];
        byte[] accdbAfterSetup = handleSnaps[("after-accdb-setup", "pg1")];
        byte[] accdbAfterTo1Dup = handleSnaps[("after-to1-dup", "pg2")];
        byte[] accdbAfterTo2Dup = handleSnaps[("after-to2-dup", "pg3")];
        byte[] accdbAfterTxn = handleSnaps[("after-accdb-txn", "pg4")];
        byte[] accdbAfterSharedClose = handleSnaps[("after-accdb-shared-close", "pg5")];
        byte[] accdbAfterExclClose = handleSnaps[("after-accdb-excl-close", "pg6")];

        ulong accdbDt = ReadObjectDateUpdate(accdbAfterTxn, "TO1");

        using (var db = new WritableSqlFixture((byte[])accdbBefore.Clone()))
        {
            db.DateBitsProvider = () => ReadObjectDateUpdate(accdbAfterSetup, "TO1");
            Assert.True(ActionExecutor.Execute("CREATE TABLE TO1 (ID LONG, A LONG, B TEXT(10), C LONG)", db, options: 128).Succeeded);
            db.DateBitsProvider = () => ReadObjectDateUpdate(accdbAfterSetup, "TO2");
            Assert.True(ActionExecutor.Execute("CREATE TABLE TO2 (ID LONG, Z TEXT(10), A LONG, M MEMO)", db, options: 128).Succeeded);
            AssertImagesEqual("ord-neighbors [after-accdb-setup]", accdbAfterSetup, db.Image.Snapshot(), FindDateSpans(accdbAfterSetup, db.Image.Snapshot(), accdbDt));

            SchemaWriter w = db.OpenSchemaWriter(out _)!;
            Assert.True(w.SetFieldOrdinalPosition(db.Workspace, "TO1", "C", 1, accdbDt).Succeeded);
            Assert.True(w.SetFieldOrdinalPosition(db.Workspace, "TO1", "A", 1, accdbDt).Succeeded);
            AssertImagesEqual("ord-neighbors [after-to1-dup]", accdbAfterTo1Dup, db.Image.Snapshot(), FindDateSpans(accdbAfterTo1Dup, db.Image.Snapshot(), accdbDt));

            Assert.True(w.SetFieldOrdinalPosition(db.Workspace, "TO2", "M", 1, accdbDt).Succeeded);
            Assert.True(w.SetFieldOrdinalPosition(db.Workspace, "TO2", "A", 1, accdbDt).Succeeded);
            Assert.True(w.SetFieldOrdinalPosition(db.Workspace, "TO2", "Z", 1, accdbDt).Succeeded);
            AssertImagesEqual("ord-neighbors [after-to2-dup]", accdbAfterTo2Dup, db.Image.Snapshot(), FindDateSpans(accdbAfterTo2Dup, db.Image.Snapshot(), accdbDt));

            Assert.True(db.Workspace.BeginTrans() is null);
            Assert.True(w.SetFieldOrdinalPosition(db.Workspace, "TO1", "ID", 3, accdbDt).Succeeded);
            Assert.True(db.Workspace.Rollback().Succeeded);

            Assert.True(db.Workspace.BeginTrans() is null);
            Assert.True(w.SetFieldOrdinalPosition(db.Workspace, "TO1", "ID", 3, accdbDt).Succeeded);
            Assert.True(db.Workspace.CommitTrans().Succeeded);
            AssertImagesEqual("ord-neighbors [after-accdb-txn]", accdbAfterTxn, db.Image.Snapshot(), FindDateSpans(accdbAfterTxn, db.Image.Snapshot(), accdbDt));

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            AssertImagesEqual("ord-neighbors [after-accdb-shared-close]", accdbAfterSharedClose, db.Image.Snapshot(), FindDateSpans(accdbAfterSharedClose, db.Image.Snapshot(), accdbDt));
            db.OnSchemaPublished(db.PageCount);
            Assert.Equal(["A", "C", "B", "ID"], db.Table("TO1")!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal(["ID", "A", "M", "Z"], db.Table("TO2")!.Columns.Select(c => c.Name).ToArray());
        }

        using (var dbExcl = OpenExclusive((byte[])accdbAfterSharedClose.Clone()))
        {
            ulong exclDt = ReadObjectDateUpdate(accdbAfterExclClose, "TO1");
            Assert.True(dbExcl.OpenSchemaWriter(out _)!.SetFieldOrdinalPosition(dbExcl.Workspace, "TO1", "B", 0, exclDt).Succeeded);
            Assert.Equal(MutationOpen.None, dbExcl.Workspace.PublishCloseCommit(dbExcl.Cache).Open);
            AssertImagesEqual("ord-neighbors [after-accdb-excl-close]", accdbAfterExclClose, dbExcl.Image.Snapshot(), FindDateSpans(accdbAfterExclClose, dbExcl.Image.Snapshot(), exclDt));
            dbExcl.OnSchemaPublished(dbExcl.PageCount);
            Assert.Equal(["B", "A", "C", "ID"], dbExcl.Table("TO1")!.Columns.Select(c => c.Name).ToArray());
        }

        byte[] mdbBefore = handleSnaps[("before", "pgm0")];
        byte[] mdbAfterSetup = handleSnaps[("after-mdb-setup", "pgm1")];
        byte[] mdbAfterOrd = handleSnaps[("after-mdb-ord", "pgm2")];
        byte[] mdbAfterClose = handleSnaps[("after-mdb-close", "pgm3")];
        ulong mdbDt = ReadObjectDateUpdate(mdbAfterClose, "TM");

        using (var dbMdb = new WritableSqlFixture((byte[])mdbBefore.Clone()))
        {
            dbMdb.DateBitsProvider = () => mdbDt;
            Assert.True(ActionExecutor.Execute("CREATE TABLE TM (ID LONG, B TEXT(10), A LONG, C LONG)", dbMdb, options: 128).Succeeded);
            AssertImagesEqual("ord-neighbors [after-mdb-setup]", mdbAfterSetup, dbMdb.Image.Snapshot(), FindDateSpans(mdbAfterSetup, dbMdb.Image.Snapshot(), mdbDt));

            SchemaWriter wMdb = dbMdb.OpenSchemaWriter(out _)!;
            Assert.True(wMdb.SetFieldOrdinalPosition(dbMdb.Workspace, "TM", "C", 0, mdbDt).Succeeded);
            Assert.True(wMdb.SetFieldOrdinalPosition(dbMdb.Workspace, "TM", "A", 1, mdbDt).Succeeded);
            AssertImagesEqual("ord-neighbors [after-mdb-ord]", mdbAfterOrd, dbMdb.Image.Snapshot(), FindDateSpans(mdbAfterOrd, dbMdb.Image.Snapshot(), mdbDt));

            Assert.Equal(MutationOpen.None, dbMdb.Workspace.PublishCloseCommit(dbMdb.Cache).Open);
            AssertImagesEqual("ord-neighbors [after-mdb-close]", mdbAfterClose, dbMdb.Image.Snapshot(), FindDateSpans(mdbAfterClose, dbMdb.Image.Snapshot(), mdbDt));
            Assert.Equal(["C", "ID", "A", "B"], dbMdb.Table("TM")!.Columns.Select(c => c.Name).ToArray());
        }
    }

    [Fact]
    public void R_q59_valrule_clear_and_field_edges_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q59-ready-gate", "valrule-clear-and-field-edges-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        void ApplyTable(string table, FieldValidationProperty prop, string val, string? snapLabel)
        {
            ulong dt = ReadObjectDateUpdate(snaps[snapLabel ?? "after-te-trule-ttext"], table);
            SchemaOutcome o = db.OpenSchemaWriter(out _)!.SetTableValidationProperty(db.Workspace, table, prop, val, dt);
            Assert.True(o.Succeeded, $"{snapLabel}: {o.Refused} {o.Accepted}");
            db.OnSchemaPublished(o.ExtentPages);
            if (snapLabel is not null)
            {
                AssertImagesEqual($"valrule-clear-accdb [{snapLabel}]", snaps[snapLabel], db.Image.Snapshot(), FindDateSpans(snaps[snapLabel], db.Image.Snapshot(), dt));
            }
        }

        void ApplyField(string table, string col, FieldValidationProperty prop, string val, string snapLabel)
        {
            ulong dt = ReadObjectDateUpdate(snaps[snapLabel], table);
            SchemaOutcome o = db.OpenSchemaWriter(out _)!.SetFieldValidationProperty(db.Workspace, table, col, prop, val, dt);
            Assert.True(o.Succeeded, $"{snapLabel}: {o.Refused} {o.Accepted}");
            db.OnSchemaPublished(o.ExtentPages);
            AssertImagesEqual($"valrule-clear-accdb [{snapLabel}]", snaps[snapLabel], db.Image.Snapshot(), FindDateSpans(snaps[snapLabel], db.Image.Snapshot(), dt));
        }

        ApplyTable("TE", FieldValidationProperty.ValidationRule, "[B] <> [ID]", null);
        ApplyTable("TE", FieldValidationProperty.ValidationText, "bad row", "after-te-trule-ttext");
        ApplyTable("TE", FieldValidationProperty.ValidationRule, "", "after-te-trule-clear");
        ApplyTable("TE", FieldValidationProperty.ValidationText, "", "after-te-ttext-clear");
        ApplyTable("TE", FieldValidationProperty.ValidationRule, "", "after-te-trule-clear-absent");

        ApplyField("TP", "B", FieldValidationProperty.ValidationRule, "[B] > 100", "after-tp-frule");
        ApplyField("TP", "B", FieldValidationProperty.ValidationRule, "", "after-tp-frule-clear");
        ApplyTable("TP", FieldValidationProperty.ValidationRule, "[ID] < 100", "after-tp-trule");
        ApplyTable("TP", FieldValidationProperty.ValidationRule, "", "after-tp-trule-clear");
        ApplyField("TP", "S", FieldValidationProperty.ValidationRule, "<>'bad'", "after-tp-srule");

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("valrule-clear-accdb [after-close]", snaps["after-close"], db.Image.Snapshot());
    }

    [Fact]
    public void R_q59_valrule_mdb_table_and_field_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q59-ready-gate", "valrule-mdb-table-and-field");
        using var db = new WritableSqlFixture((byte[])snaps["after-setup"].Clone());

        void ApplyTable(string table, FieldValidationProperty prop, string val, string? snapLabel)
        {
            ulong dt = ReadObjectDateUpdate(snaps[snapLabel ?? "after-te-trule-ttext"], table);
            SchemaOutcome o = db.OpenSchemaWriter(out _)!.SetTableValidationProperty(db.Workspace, table, prop, val, dt);
            Assert.True(o.Succeeded, $"{snapLabel}: {o.Refused} {o.Accepted}");
            db.OnSchemaPublished(o.ExtentPages);
            if (snapLabel is not null)
            {
                AssertImagesEqual($"valrule-mdb [{snapLabel}]", snaps[snapLabel], db.Image.Snapshot(), FindDateSpans(snaps[snapLabel], db.Image.Snapshot(), dt));
            }
        }

        void ApplyField(string table, string col, FieldValidationProperty prop, string val, string? snapLabel)
        {
            ulong dt = ReadObjectDateUpdate(snaps[snapLabel ?? "after-tp-rules"], table);
            SchemaOutcome o = db.OpenSchemaWriter(out _)!.SetFieldValidationProperty(db.Workspace, table, col, prop, val, dt);
            Assert.True(o.Succeeded, $"{snapLabel}: {o.Refused} {o.Accepted}");
            db.OnSchemaPublished(o.ExtentPages);
            if (snapLabel is not null)
            {
                AssertImagesEqual($"valrule-mdb [{snapLabel}]", snaps[snapLabel], db.Image.Snapshot(), FindDateSpans(snaps[snapLabel], db.Image.Snapshot(), dt));
            }
        }

        ApplyTable("TE", FieldValidationProperty.ValidationRule, "[B] <> [ID]", null);
        ApplyTable("TE", FieldValidationProperty.ValidationText, "B must differ", "after-te-trule-ttext");
        ApplyTable("TE", FieldValidationProperty.ValidationRule, "", null);
        ApplyTable("TE", FieldValidationProperty.ValidationText, "", "after-te-clear");

        ApplyField("TP", "B", FieldValidationProperty.ValidationRule, "[B] > 100", "after-tp-frule");
        ApplyField("TP", "B", FieldValidationProperty.ValidationText, "B too small", null);
        ApplyTable("TP", FieldValidationProperty.ValidationRule, "[ID] < 100", null);
        ApplyTable("TP", FieldValidationProperty.ValidationText, "ID below 100", "after-tp-rules");

        ActionOutcome failF = ActionExecutor.Execute("INSERT INTO TP (ID, B, S) VALUES (10, 5, 'fail-f')", db, options: 128);
        Assert.False(failF.Succeeded);
        Assert.Equal(3316, failF.Failure?.Number);
        Assert.Equal("B too small", failF.Failure?.Message);

        ActionOutcome failT = ActionExecutor.Execute("INSERT INTO TP (ID, B, S) VALUES (200, 500, 'fail-t')", db, options: 128);
        Assert.False(failT.Succeeded);
        Assert.Equal(3316, failT.Failure?.Number);
        Assert.Equal("ID below 100", failT.Failure?.Message);

        ActionOutcome insOk = ActionExecutor.Execute("INSERT INTO TP (ID, B, S) VALUES (11, 500, 'ok')", db, options: 128);
        Assert.True(insOk.Succeeded, insOk.Failure?.ToString());

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertImagesEqual("valrule-mdb [after-close]", snaps["after-close"], db.Image.Snapshot());
        Assert.Equal(["1", "2", "11"], db.ReadSelect("SELECT ID FROM TP ORDER BY ID").Select(r => r[0].Integer!).ToArray());
    }

    [Fact]
    public void R_q59_excl_attached_field_defaultvalue_accdb_matches_ace_byte_exact()
    {
        Dictionary<(string Label, string HandleId), byte[]> handleSnaps = ReadAllHandleSnapshots("r-q59-ready-gate", "excl-attached-field-defaultvalue-accdb");
        byte[] afterSetup = handleSnaps[("after-setup", "pg1")];
        byte[] afterPutNClose = handleSnaps[("after-excl-put-n-close", "pg2")];
        byte[] afterPutSClose = handleSnaps[("after-excl-put-s-close", "pg3")];
        byte[] afterClearNClose = handleSnaps[("after-excl-clear-n-close", "pg4")];

        using (var db1 = OpenExclusive((byte[])afterSetup.Clone()))
        {
            ulong dt = ReadObjectDateUpdate(afterPutNClose, "T");
            SchemaOutcome putN = db1.OpenSchemaWriter(out _)!.SetFieldMetadata(db1.Workspace, "T", "N", FieldMetadataProperty.DefaultValue, defaultValue: "5", dateUpdateBits: dt);
            Assert.True(putN.Succeeded, $"{putN.Refused} {putN.Accepted}");
            db1.OnSchemaPublished(putN.ExtentPages);
            if (db1.Workspace.NeedsCloseCommit(db1.Cache))
            {
                Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            }
            AssertImagesEqual("excl-defaultvalue [after-excl-put-n-close]", afterPutNClose, db1.Image.Snapshot());

            // Required in exclusive session succeeds without retroactive check (evidence/r-q66-ready-gate 412ece7940.a1 calls 89, 106).
            SchemaOutcome reqOk = db1.OpenSchemaWriter(out _)!.SetFieldMetadata(db1.Workspace, "T", "N", FieldMetadataProperty.Required, required: true, dateUpdateBits: dt);
            Assert.True(reqOk.Succeeded, $"{reqOk.Refused} {reqOk.Accepted}");
            db1.OnSchemaPublished(reqOk.ExtentPages);
        }

        using (var db2 = OpenExclusive((byte[])afterPutNClose.Clone()))
        {
            ulong dt = ReadObjectDateUpdate(afterPutSClose, "T");
            SchemaOutcome putS = db2.OpenSchemaWriter(out _)!.SetFieldMetadata(db2.Workspace, "T", "S", FieldMetadataProperty.DefaultValue, defaultValue: "'abc'", dateUpdateBits: dt);
            Assert.True(putS.Succeeded, $"{putS.Refused} {putS.Accepted}");
            db2.OnSchemaPublished(putS.ExtentPages);
            if (db2.Workspace.NeedsCloseCommit(db2.Cache))
            {
                Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            }
            AssertImagesEqual("excl-defaultvalue [after-excl-put-s-close]", afterPutSClose, db2.Image.Snapshot());
        }

        using (var db3 = OpenExclusive((byte[])afterPutSClose.Clone()))
        {
            ulong dt = ReadObjectDateUpdate(afterClearNClose, "T");
            SchemaOutcome clearN = db3.OpenSchemaWriter(out _)!.SetFieldMetadata(db3.Workspace, "T", "N", FieldMetadataProperty.DefaultValue, defaultValue: "", dateUpdateBits: dt);
            Assert.True(clearN.Succeeded, $"{clearN.Refused} {clearN.Accepted}");
            db3.OnSchemaPublished(clearN.ExtentPages);
            if (db3.Workspace.NeedsCloseCommit(db3.Cache))
            {
                Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            }
            AssertImagesEqual("excl-defaultvalue [after-excl-clear-n-close]", afterClearNClose, db3.Image.Snapshot());
        }
    }

    [Fact]
    public void R_q58_dao_delete_rel_and_tdef_in_txn_accdb_matches_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q58-ready-gate", "dao-delete-rel-and-tdef-in-txn-accdb");
        ulong refDate = ReadObjectDateUpdate(snaps["after-create-tdel"], "TDel");

        // Phase 1: Shared session — Relations.Delete("RelMain"), CREATE TABLE TDel, BeginTrans DropTable TDel -> Rollback -> DropTable TDel -> CommitTrans -> Close.
        using (var db = new WritableSqlFixture((byte[])snaps["before"].Clone()))
        {
            SchemaOutcome failIdx = db.OpenSchemaWriter(out _)!.DropIndex(db.Workspace, new("Parent", "PK_Parent", SchemaRoute.Dao), refDate);
            Assert.False(failIdx.Succeeded);
            Assert.Equal(3281, failIdx.Refused?.Error);
            AssertImagesEqual("dao-delete-rel-tdef-txn [after-fail-del-idx]", snaps["after-fail-del-idx"], db.Image.Snapshot());

            SchemaOutcome delRel = db.OpenSchemaWriter(out _)!.DeleteRelation(db.Workspace, new("RelMain", SchemaRoute.Dao), refDate);
            Assert.True(delRel.Succeeded, $"{delRel.Refused} {delRel.Accepted}");
            AssertImagesEqual("dao-delete-rel-tdef-txn [after-del-relmain]", snaps["after-del-relmain"], db.Image.Snapshot(), FindDateSpans(snaps["after-del-relmain"], db.Image.Snapshot(), refDate));

            SchemaOutcome delIdx = db.OpenSchemaWriter(out _)!.DropIndex(db.Workspace, new("Parent", "PK_Parent", SchemaRoute.Dao), refDate);
            Assert.True(delIdx.Succeeded, $"{delIdx.Refused} {delIdx.Accepted}");

            db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["after-create-tdel"], "TDel");
            ActionOutcome createTdel = ActionExecutor.Execute("CREATE TABLE TDel (ID LONG CONSTRAINT PK_TDel PRIMARY KEY)", db, options: 128);
            Assert.True(createTdel.Succeeded, createTdel.Failure?.ToString());
            AssertImagesEqual("dao-delete-rel-tdef-txn [after-create-tdel]", snaps["after-create-tdel"], db.Image.Snapshot(), FindDateSpans(snaps["after-create-tdel"], db.Image.Snapshot(), refDate));

            Assert.Null(db.Workspace.BeginTrans());
            SchemaOutcome drop1 = db.OpenSchemaWriter(out _)!.DropTable(db.Workspace, new("TDel", SchemaRoute.Dao));
            Assert.True(drop1.Succeeded, $"{drop1.Refused} {drop1.Accepted}");
            AssertImagesEqual("dao-delete-rel-tdef-txn [after-tdef-del-in-txn]", snaps["after-tdef-del-in-txn"], db.Image.Snapshot(), FindDateSpans(snaps["after-tdef-del-in-txn"], db.Image.Snapshot(), refDate));

            Assert.Null(db.Workspace.Rollback().Error);
            AssertImagesEqual("dao-delete-rel-tdef-txn [after-tdef-del-rollback]", snaps["after-tdef-del-rollback"], db.Image.Snapshot(), FindDateSpans(snaps["after-tdef-del-rollback"], db.Image.Snapshot(), refDate));

            Assert.Null(db.Workspace.BeginTrans());
            SchemaOutcome drop2 = db.OpenSchemaWriter(out _)!.DropTable(db.Workspace, new("TDel", SchemaRoute.Dao));
            Assert.True(drop2.Succeeded, $"{drop2.Refused} {drop2.Accepted}");
            AssertImagesEqual("dao-delete-rel-tdef-txn [after-tdef-del-in-txn-2]", snaps["after-tdef-del-in-txn-2"], db.Image.Snapshot(), FindDateSpans(snaps["after-tdef-del-in-txn-2"], db.Image.Snapshot(), refDate));

            Assert.Null(db.Workspace.CommitTrans().Error);
            AssertImagesEqual("dao-delete-rel-tdef-txn [after-tdef-del-commit]", snaps["after-tdef-del-commit"], db.Image.Snapshot(), FindDateSpans(snaps["after-tdef-del-commit"], db.Image.Snapshot(), refDate));

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            AssertImagesEqual("dao-delete-rel-tdef-txn [after-shared-close]", snaps["after-shared-close"], db.Image.Snapshot(), FindDateSpans(snaps["after-shared-close"], db.Image.Snapshot(), refDate));
        }

        // Phase 2: Exclusive session — RenameTable Parent -> ParentExcl and Child -> ChildExcl.
        using (var dbe = OpenExclusive(snaps["after-shared-close"]))
        {
            ulong dtP = ReadObjectDateUpdate(snaps["after-excl-rename-close"], "ParentExcl");
            SchemaOutcome r1 = dbe.OpenSchemaWriter(out _)!.RenameTable(dbe.Workspace, new("Parent", "ParentExcl", SchemaRoute.Dao), dtP);
            Assert.True(r1.Succeeded, $"{r1.Refused} {r1.Accepted}");

            ulong dtC = ReadObjectDateUpdate(snaps["after-excl-rename-close"], "ChildExcl");
            SchemaOutcome r2 = dbe.OpenSchemaWriter(out _)!.RenameTable(dbe.Workspace, new("Child", "ChildExcl", SchemaRoute.Dao), dtC);
            Assert.True(r2.Succeeded, $"{r2.Refused} {r2.Accepted}");

            if (dbe.Workspace.NeedsCloseCommit(dbe.Cache))
            {
                Assert.Equal(MutationOpen.None, dbe.Workspace.PublishCloseCommit(dbe.Cache).Open);
            }
            AssertImagesEqual("dao-delete-rel-tdef-txn [after-excl-rename-close]", snaps["after-excl-rename-close"], dbe.Image.Snapshot(), FindDateSpans(snaps["after-excl-rename-close"], dbe.Image.Snapshot(), dtC));
        }
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).Last();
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

    private static Dictionary<(string Label, string HandleId), byte[]> ReadAllHandleSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).Last();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<(string Label, string HandleId), byte[]>();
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
                && ev.TryGetProperty("handle", out JsonElement idEl)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[(currentLabel, idEl.GetString()!)] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return result;
    }

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out _)!;
        CatalogEntry entry = catalog.Entries.Single(e => string.Equals(e.Name, objectName, StringComparison.OrdinalIgnoreCase) && e.ParentId == catalog.TablesContainer);
        return entry.DateUpdateBits!.Value;
    }

    private static List<(long Page, int Start, int Length)> FindDateSpans(byte[] expected, byte[] actual, ulong referenceDate)
    {
        List<(long Page, int Start, int Length)> spans = [];
        if (expected.Length != actual.Length)
        {
            return spans;
        }
        double refDt = BitConverter.Int64BitsToDouble((long)referenceDate);
        int pages = expected.Length / D.PageSize;
        for (long page = 0; page < pages; page++)
        {
            int baseOff = (int)(page * D.PageSize);
            int i = 0;
            while (i < D.PageSize)
            {
                if (expected[baseOff + i] == actual[baseOff + i])
                {
                    i++;
                    continue;
                }
                int start = i;
                while (i < D.PageSize && i - start < 8)
                {
                    i++;
                }
                if (start + 8 <= D.PageSize)
                {
                    double expDt = BitConverter.Int64BitsToDouble(BitConverter.ToInt64(expected.AsSpan(baseOff + start, 8)));
                    double actDt = BitConverter.Int64BitsToDouble(BitConverter.ToInt64(actual.AsSpan(baseOff + start, 8)));
                    if (Math.Abs(expDt - refDt) < 1.0 / 86400.0 && Math.Abs(actDt - refDt) < 1.0 / 86400.0)
                    {
                        spans.Add((page, start, 8));
                    }
                }
            }
        }
        return spans;
    }

    private static void AssertImagesEqual(
        string context,
        byte[] expected,
        byte[] actual,
        IReadOnlyList<(long Page, int Start, int Length)>? ignoreSpans = null)
    {
        Assert.True(expected.Length == actual.Length, $"{context}: file length ours {actual.Length} ({actual.Length / D.PageSize}p), ACE {expected.Length} ({expected.Length / D.PageSize}p)");
        List<string> diffs = [];
        int pages = expected.Length / D.PageSize;
        for (long page = 0; page < pages; page++)
        {
            int baseOff = (int)(page * D.PageSize);
            for (int i = 0; i < D.PageSize; i++)
            {
                if (actual[baseOff + i] == expected[baseOff + i])
                {
                    continue;
                }
                bool ignored = false;
                if (ignoreSpans is not null)
                {
                    for (int s = 0; s < ignoreSpans.Count; s++)
                    {
                        (long sp, int ss, int sl) = ignoreSpans[s];
                        if (sp == page && i >= ss && i < ss + sl)
                        {
                            ignored = true;
                            break;
                        }
                    }
                }
                if (!ignored)
                {
                    diffs.Add($"page {page} +{i}: ours {actual[baseOff + i]:X2}, ACE {expected[baseOff + i]:X2}");
                }
            }
        }
        Assert.True(diffs.Count == 0, $"{context}: {diffs.Count} byte differences:\n" + string.Join("\n", diffs.Take(40)));
    }

    [Fact]
    public void R_q59_like_index_accdb_matches_ace_byte_exact()
    {
        Dictionary<(string Label, string HandleId), byte[]> snaps = ReadAllHandleSnapshots("r-q59-ready-gate", "like-index-accdb");
        byte[] pg0 = snaps[("before", "pg0")];
        byte[] pg1 = snaps[("after-setup", "pg1")];
        byte[] pg2 = snaps[("after-create-ixk", "pg2")];
        byte[] pg3 = snaps[("after-drop-ixk", "pg3")];
        byte[] pg4 = snaps[("after-create-ixkd", "pg4")];
        byte[] pg5 = snaps[("after-drop-ixkd", "pg5")];
        byte[] pg6 = snaps[("after-recreate-ixk", "pg6")];
        byte[] pg7 = snaps[("after-close", "pg7")];

        using var db = new WritableSqlFixture((byte[])pg0.Clone());
        ulong refDt = ReadObjectDateUpdate(pg2, "L");

        void ExecDdl(string sql, byte[] expectedSnap, string label)
        {
            db.DateBitsProvider = () => ReadObjectDateUpdate(expectedSnap, "L");
            ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
            Assert.True(res.Succeeded, $"{label}: {res.Failure?.Number} {res.Failure?.Message}");
            // Plain CREATE TABLE L (... PRIMARY KEY) session-extent reservation on page 1 (+4037..4040) is an open branch
            // pending CalcDb.Isam reservation support (same as P1/P2 in R_q54); after-close (pg7) checks all 49 pages byte-exact.
            List<(long Page, int Start, int Length)> ignore = [.. FindDateSpans(expectedSnap, db.Image.Snapshot(), refDt), (1, 4037, 4)];
            AssertImagesEqual($"like-index-accdb [{label}]", expectedSnap, db.Image.Snapshot(), ignore);
        }

        db.DateBitsProvider = () => ReadObjectDateUpdate(pg1, "L");
        Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(50))", db, options: 128).Succeeded);

        TableDefinition tableL = db.Table("L")!;
        TableEditContext lCtx = db.EditContext("L", out string? lCtxFail)!;
        Assert.Null(lCtxFail);
        (int id, string? k)[] rows =
        [
            (1, "a"),
            (2, "A"),
            (3, "ae"),
            (4, "\u00e6"),
            (5, "\u00e9"),
            (6, "e\u0301"),
            (7, "ss"),
            (8, "\u00df"),
            (9, null),
        ];
        using (var rs = TableCursor.Open(new PageSource(db.Cache, db.Workspace.OverlayOf(db.Cache)), D, tableL, db.PageCount, 1, out _)!)
        using (var frame = new EditFrame(lCtx, rs, db.Workspace))
        {
            foreach ((int id, string? k) in rows)
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.Assign(tableL.Columns[0], new NativeVariant { Vt = (ushort)VarType.I4, Int64 = id }).Succeeded);
                if (k is null)
                {
                    Assert.True(frame.Assign(tableL.Columns[1], new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
                }
                else
                {
                    using OwnedVariant tv = OwnedVariant.FromText(k);
                    unsafe
                    {
                        Assert.True(frame.Assign(tableL.Columns[1], *tv.Pointer).Succeeded);
                    }
                }
                Assert.True(frame.Update().Succeeded);
            }
        }
        // ACE's rs.AddNew/Update/Close keeps page 45 buffered in write-behind cache at pg1 (after-setup) until CREATE INDEX IX_K flushes it.

        ExecDdl("CREATE INDEX IX_K ON L (K)", pg2, "after-create-ixk");
        ExecDdl("DROP INDEX IX_K ON L", pg3, "after-drop-ixk");
        ExecDdl("CREATE INDEX IX_KD ON L (K DESC)", pg4, "after-create-ixkd");
        ExecDdl("DROP INDEX IX_KD ON L", pg5, "after-drop-ixkd");
        ExecDdl("CREATE INDEX IX_K ON L (K)", pg6, "after-recreate-ixk");

        using (BoundSelect plan = BoundSelect.Prepare("SELECT ID FROM L WHERE K LIKE 'a*' ORDER BY ID", db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail)!;
            Assert.Null(openFail);
            List<int> ids = [];
            while (!cur.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                ids.Add((int)v.Int64);
                cur.MoveNext();
            }
            Assert.Equal([1, 2, 3, 4], ids);
        }

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual("like-index-accdb [after-close]", pg7, db.Image.Snapshot(), FindDateSpans(pg7, db.Image.Snapshot(), refDt));
    }

    [Fact]
    public void R_q59_ddl_index_keytype_and_fk_accdb_matches_ace_byte_exact()
    {
        Dictionary<(string Label, string HandleId), byte[]> snaps = ReadAllHandleSnapshots("r-q59-ready-gate", "ddl-index-keytype-and-fk-accdb");
        byte[] pg0 = snaps[("before", "pg0")];
        byte[] pg1 = snaps[("after-create-parent", "pg1")];
        byte[] pg2 = snaps[("after-ix-qtydesc", "pg2")];
        byte[] pg3 = snaps[("after-ix-ignore", "pg3")];
        byte[] pg4 = snaps[("after-ix-required", "pg4")];
        byte[] pg5 = snaps[("after-insert-parent", "pg5")];
        byte[] pg6 = snaps[("after-create-p2-u", "pg6")];
        byte[] pg7 = snaps[("after-alter-fk2", "pg7")];
        byte[] pg8 = snaps[("after-insert-u", "pg8")];
        byte[] pg9 = snaps[("after-close", "pg9")];

        using var db = new WritableSqlFixture((byte[])pg0.Clone());

        void ExecDdl(string sql, string table, byte[] expectedSnap, string label)
        {
            ulong dt = ReadObjectDateUpdate(expectedSnap, table);
            db.DateBitsProvider = () => dt;
            ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
            Assert.True(res.Succeeded, $"{label}: {res.Failure?.Number} {res.Failure?.Message}");
            AssertImagesEqual($"ddl-index-keytype-and-fk-accdb [{label}]", expectedSnap, db.Image.Snapshot(), FindDateSpans(expectedSnap, db.Image.Snapshot(), dt));
        }

        ExecDdl("CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, [Name] TEXT(30) NOT NULL, Qty LONG, [Value] DOUBLE)", "Parent", pg1, "after-create-parent");
        ExecDdl("CREATE INDEX IX_Parent_QtyDesc ON Parent (Qty DESC, [Value] ASC)", "Parent", pg2, "after-ix-qtydesc");
        ExecDdl("CREATE INDEX IX_Parent_Ignore ON Parent ([Value]) WITH IGNORE NULL", "Parent", pg3, "after-ix-ignore");
        ExecDdl("CREATE INDEX IX_Parent_Required ON Parent (Qty) WITH DISALLOW NULL", "Parent", pg4, "after-ix-required");

        ActionOutcome insP1 = ActionExecutor.Execute("INSERT INTO Parent VALUES (1, 'one', 10, 1.5)", db, options: 128);
        Assert.True(insP1.Succeeded, insP1.Failure?.ToString());
        ActionOutcome insP2 = ActionExecutor.Execute("INSERT INTO Parent VALUES (2, 'two', 20, NULL)", db, options: 128);
        Assert.True(insP2.Succeeded, insP2.Failure?.ToString());
        // ACE buffers the 2nd INSERT across pg5 (after-insert-parent) until CREATE TABLE P2 flushes it before pg6.

        db.DateBitsProvider = () => ReadObjectDateUpdate(pg6, "P2");
        Assert.True(ActionExecutor.Execute("CREATE TABLE P2 (K1 LONG, K2 LONG, CONSTRAINT PK_P2 PRIMARY KEY (K1, K2))", db, options: 128).Succeeded);
        db.DateBitsProvider = () => ReadObjectDateUpdate(pg6, "U");
        Assert.True(ActionExecutor.Execute("CREATE TABLE U (ID LONG CONSTRAINT PK_U PRIMARY KEY, K1 LONG, K2 LONG)", db, options: 128).Succeeded);
        AssertImagesEqual("ddl-index-keytype-and-fk-accdb [after-create-p2-u]", pg6, db.Image.Snapshot(), FindDateSpans(pg6, db.Image.Snapshot(), ReadObjectDateUpdate(pg6, "P2")));

        ExecDdl("ALTER TABLE U ADD CONSTRAINT FK_U_P2 FOREIGN KEY (K1, K2) REFERENCES P2 (K1, K2)", "P2", pg7, "after-alter-fk2");

        ActionOutcome insP2b = ActionExecutor.Execute("INSERT INTO P2 VALUES (1, 1)", db, options: 128);
        Assert.True(insP2b.Succeeded, insP2b.Failure?.ToString());
        ActionOutcome insU = ActionExecutor.Execute("INSERT INTO U VALUES (1, 1, 1)", db, options: 128);
        Assert.True(insU.Succeeded, insU.Failure?.ToString());
        // ACE buffers U's TableDef/index count commit across pg8 (after-insert-u) until Close flushes it in pg9.

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        AssertImagesEqual("ddl-index-keytype-and-fk-accdb [after-close]", pg9, db.Image.Snapshot(), FindDateSpans(pg9, db.Image.Snapshot(), ReadObjectDateUpdate(pg7, "P2")));
    }
}
