using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 160 Track 1 (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>R-SORT-3</c>, <c>b999</c>, <c>W-04</c>, <c>W-07</c>):
/// <list type="bullet">
/// <item>End-to-end kept-page replay of <c>evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb</c>
/// (<c>f9cdda17fc.a1</c> <c>p0..p8</c> &amp; <c>n0..n3</c>) with <c>0</c>-finding <see cref="NativeImageComparison"/>
/// parity across every checkpoint.</item>
/// <item>End-to-end kept-page replay of <c>evidence/r-q90-ready-gate/sort-kana-and-general97-write-keys-accdb-mdb</c>
/// (<c>72f3b3a08e.a1</c> <c>p0-128..p1-128</c>, <c>p0-256..p1-256</c>, and <c>p0-64..p1-64</c>) with <c>0</c>-finding
/// <see cref="NativeImageComparison"/>, non-ASCII logical index order (<c>IX_ä</c>, <c>IX_é</c>, <c>PK_T</c>),
/// 52-row <c>ORDER BY K, ID</c>, and indexed <c>Seek("=")</c> parity.</item>
/// <item>Negative-boundary guards verifying unrecorded neighbours stay refused by name.</item>
/// </list>
/// </summary>
public sealed class Wave160R90DdlAndB999Tests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;

    [Fact]
    public void R_q90_alter_long_null_chained_types_drop_uq_fk_matches_p0_through_p8_with_zero_findings()
    {
        // evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 p0..p8)
        Dictionary<string, byte[]> snaps = ReadRecordSnapshots(
            Path.Combine(RepoRoot(), "evidence", "r-q90-ready-gate", "ddl-alter-long-null-and-surrogate-tilde-accdb", "r-q90-ready-gate.ddl-alter-long-null-and-surrogate-tilde-accdb.f9cdda17fc.a1.json"),
            "q90-p1-alter.accdb");

        byte[] p0 = snaps["p0-alter-base"];

        // p0 -> p1: ALTER TABLE At ALTER COLUMN B LONG NULL (0-byte no-op; Required stays True!)
        byte[] afterP1;
        using (var db1 = new WritableSqlFixture(p0))
        {
            ActionOutcome r1 = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B LONG NULL", db1, DbFailOnError);
            Assert.True(r1.Succeeded, r1.Failure?.ToString());
            Assert.True(r1.PreservesRecordsAffected);
            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            afterP1 = db1.Image.Snapshot();
            Assert.Equal(p0, afterP1);
            AssertNativeImageMatched("p1-b-long-null", snaps["p1-b-long-null"], afterP1);
        }

        // p1 -> p2: ALTER TABLE At ALTER COLUMN B TEXT(10) (3 rows rewritten -> "1", "2", "3")
        byte[] afterP2;
        using (var db2 = new WritableSqlFixture(afterP1))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2-b-text10"], "At");
            ActionOutcome r2 = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B TEXT(10)", db2, DbFailOnError);
            Assert.True(r2.Succeeded, r2.Failure?.ToString());
            Assert.Equal(3, r2.RecordsAffected);
            IReadOnlyList<object?[]> rows2 = QueryAll(db2, "SELECT ID, B FROM At ORDER BY ID", 2);
            Assert.Equal(["1", "2", "3"], [.. rows2.Select(r => (string)r[1]!)]);
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            afterP2 = db2.Image.Snapshot();
            AssertNativeImageMatched("p2-b-text10", snaps["p2-b-text10"], afterP2);
        }

        // p2 -> p3: ALTER TABLE At ALTER COLUMN B MEMO (3 rows -> inline Memo, 2 empty LVAL maps allocated)
        byte[] afterP3;
        using (var db3 = new WritableSqlFixture(afterP2))
        {
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p3-b-memo"], "At");
            ActionOutcome r3 = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B MEMO", db3, DbFailOnError);
            Assert.True(r3.Succeeded, r3.Failure?.ToString());
            Assert.Equal(3, r3.RecordsAffected);
            IReadOnlyList<object?[]> rows3 = QueryAll(db3, "SELECT ID, B FROM At ORDER BY ID", 2);
            Assert.Equal(["1", "2", "3"], [.. rows3.Select(r => (string)r[1]!)]);
            Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            afterP3 = db3.Image.Snapshot();
            AssertNativeImageMatched("p3-b-memo", snaps["p3-b-memo"], afterP3);
        }

        // p3 -> p4: ALTER TABLE At ALTER COLUMN B DOUBLE (3 rows -> 1.0, 2.0, 3.0; 2 empty LVAL map slots deleted)
        byte[] afterP4;
        using (var db4 = new WritableSqlFixture(afterP3))
        {
            db4.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p4-b-double"], "At");
            ActionOutcome r4 = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B DOUBLE", db4, DbFailOnError);
            Assert.True(r4.Succeeded, r4.Failure?.ToString());
            Assert.Equal(3, r4.RecordsAffected);
            IReadOnlyList<object?[]> rows4 = QueryAll(db4, "SELECT ID, B FROM At ORDER BY ID", 2);
            Assert.Equal([1.0, 2.0, 3.0], [.. rows4.Select(r => (double)r[1]!)]);
            Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            afterP4 = db4.Image.Snapshot();
            AssertNativeImageMatched("p4-b-double", snaps["p4-b-double"], afterP4);
        }

        // p4 -> p5: ALTER TABLE At ALTER COLUMN B YESNO (3 rows -> -1, -1, -1 via null bitmap bit)
        byte[] afterP5;
        using (var db5 = new WritableSqlFixture(afterP4))
        {
            db5.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p5-b-yesno"], "At");
            ActionOutcome r5 = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B YESNO", db5, DbFailOnError);
            Assert.True(r5.Succeeded, r5.Failure?.ToString());
            Assert.Equal(3, r5.RecordsAffected);
            IReadOnlyList<object?[]> rows5 = QueryAll(db5, "SELECT ID, B FROM At ORDER BY ID", 2);
            Assert.Equal([true, true, true], [.. rows5.Select(r => (bool)r[1]!)]);
            Assert.Equal(MutationOpen.None, db5.Workspace.PublishCloseCommit(db5.Cache).Open);
            afterP5 = db5.Image.Snapshot();
            AssertNativeImageMatched("p5-b-yesno", snaps["p5-b-yesno"], afterP5);
        }

        // p5 -> p6: ALTER TABLE At ALTER COLUMN B DATETIME (3 rows -> VT_DATE -1.0 at FixedOffset 16)
        byte[] afterP6;
        using (var db6 = new WritableSqlFixture(afterP5))
        {
            db6.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p6-b-datetime"], "At");
            ActionOutcome r6 = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B DATETIME", db6, DbFailOnError);
            Assert.True(r6.Succeeded, r6.Failure?.ToString());
            Assert.Equal(3, r6.RecordsAffected);
            IReadOnlyList<object?[]> rows6 = QueryAll(db6, "SELECT ID, B FROM At ORDER BY ID", 2);
            Assert.Equal([-1.0, -1.0, -1.0], [.. rows6.Select(r => (double)r[1]!)]);
            Assert.Equal(MutationOpen.None, db6.Workspace.PublishCloseCommit(db6.Cache).Open);
            afterP6 = db6.Image.Snapshot();
            AssertNativeImageMatched("p6-b-datetime", snaps["p6-b-datetime"], afterP6);
        }

        // p6 -> p7: DROP X1, DROP COLUMN X2, DROP CONSTRAINT PK_At
        byte[] afterP7;
        using (var db7 = new WritableSqlFixture(afterP6))
        {
            db7.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p7-drop-cols-pk"], "At");
            ActionOutcome r7a = ActionExecutor.Execute("ALTER TABLE At DROP X1", db7, DbFailOnError);
            Assert.True(r7a.Succeeded, r7a.Failure?.ToString());
            ActionOutcome r7b = ActionExecutor.Execute("ALTER TABLE At DROP COLUMN X2", db7, DbFailOnError);
            Assert.True(r7b.Succeeded, r7b.Failure?.ToString());
            ActionOutcome r7c = ActionExecutor.Execute("ALTER TABLE At DROP CONSTRAINT PK_At", db7, DbFailOnError);
            Assert.True(r7c.Succeeded, r7c.Failure?.ToString());
            Assert.Equal(MutationOpen.None, db7.Workspace.PublishCloseCommit(db7.Cache).Open);
            afterP7 = db7.Image.Snapshot();
            AssertNativeImageMatched("p7-drop-cols-pk", snaps["p7-drop-cols-pk"], afterP7);
        }

        // p7 -> p8: ADD CONSTRAINT UQ_A UNIQUE (A) + ADD COLUMN XB LONG REFERENCES One (ID)
        using (var db8 = new WritableSqlFixture(afterP7))
        {
            db8.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p8-uq-fk"], "At");
            ActionOutcome r8a = ActionExecutor.Execute("ALTER TABLE At ADD CONSTRAINT UQ_A UNIQUE (A)", db8, DbFailOnError);
            Assert.True(r8a.Succeeded, r8a.Failure?.ToString());
            ActionOutcome r8b = ActionExecutor.Execute("ALTER TABLE At ADD COLUMN XB LONG REFERENCES One (ID)", db8, DbFailOnError);
            Assert.True(r8b.Succeeded, r8b.Failure?.ToString());
            Assert.Equal(MutationOpen.None, db8.Workspace.PublishCloseCommit(db8.Cache).Open);
            byte[] afterP8 = db8.Image.Snapshot();
            AssertNativeImageMatched("p8-uq-fk", snaps["p8-uq-fk"], afterP8);
        }
    }

    [Fact]
    public void R_q90_surrogate_tilde_sys_and_punctuation_table_names_match_n0_through_n3_with_zero_findings()
    {
        // evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 n0..n3)
        // & evidence/r-def-expr-sql/ddl-name-and-size-limits (24eb350589.a1 calls 342..437)
        Dictionary<string, byte[]> snaps = ReadRecordSnapshots(
            Path.Combine(RepoRoot(), "evidence", "r-q90-ready-gate", "ddl-alter-long-null-and-surrogate-tilde-accdb", "r-q90-ready-gate.ddl-alter-long-null-and-surrogate-tilde-accdb.f9cdda17fc.a1.json"),
            "q90-p1-names.accdb");

        byte[] n0 = snaps["n0-empty"];

        // n0 -> n1: [T\uD834\uDD1E] succeeds, [T\uD800] fails 3010 (surrogate stripped -> "T" collision).
        byte[] afterN1;
        using (var db1 = new WritableSqlFixture(n0))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps["n1-surrogate"], "T\uD834\uDD1E");
            ActionOutcome okSur = ActionExecutor.Execute("CREATE TABLE [T\uD834\uDD1E] (A LONG)", db1, DbFailOnError);
            Assert.True(okSur.Succeeded, okSur.Failure?.ToString());

            ActionOutcome dupLone = ActionExecutor.Execute("CREATE TABLE [T\uD800] (A LONG)", db1, DbFailOnError);
            Assert.False(dupLone.Succeeded);
            Assert.Equal(3010, dupLone.Failure?.Number);

            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            afterN1 = db1.Image.Snapshot();
            AssertNativeImageMatched("n1-surrogate", snaps["n1-surrogate"], afterN1);
        }

        // n1 -> n2: [~T], [MSysT], [USysT] all succeed with Flags = 0.
        byte[] afterN2;
        using (var db2 = new WritableSqlFixture(afterN1))
        {
            string[] n2Tables = ["~T", "MSysT", "USysT"];
            foreach (string tName in n2Tables)
            {
                db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps["n2-tilde-sys"], tName);
                ActionOutcome res = ActionExecutor.Execute($"CREATE TABLE [{tName}] (A LONG)", db2, DbFailOnError);
                Assert.True(res.Succeeded, $"{tName}: {res.Failure}");
            }
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            afterN2 = db2.Image.Snapshot();
            AssertNativeImageMatched("n2-tilde-sys", snaps["n2-tilde-sys"], afterN2);
        }

        // n2 -> n3: punctuation names, [T`T] 3290, Dup1 + duplicate Dup1/DUP1 3010.
        using (var db3 = new WritableSqlFixture(afterN2))
        {
            string[] punctTables1 = ["T;", "T,", "T*", "T?", "T#", "T%", "T'T", "T\"T"];
            foreach (string tName in punctTables1)
            {
                db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps["n3-punct-dup"], tName);
                ActionOutcome res = ActionExecutor.Execute($"CREATE TABLE [{tName}] (A LONG)", db3, DbFailOnError);
                Assert.True(res.Succeeded, $"{tName}: {res.Failure}");
            }

            ActionOutcome badTick = ActionExecutor.Execute("CREATE TABLE [T`T] (A LONG)", db3, DbFailOnError);
            Assert.False(badTick.Succeeded);
            Assert.Equal(3290, badTick.Failure?.Number);

            string[] punctTables2 = ["T\\T", "T/T", "Dup1"];
            foreach (string tName in punctTables2)
            {
                db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps["n3-punct-dup"], tName);
                ActionOutcome res = ActionExecutor.Execute($"CREATE TABLE [{tName}] (A LONG)", db3, DbFailOnError);
                Assert.True(res.Succeeded, $"{tName}: {res.Failure}");
            }

            ActionOutcome dupExact = ActionExecutor.Execute("CREATE TABLE Dup1 (A LONG)", db3, DbFailOnError);
            Assert.False(dupExact.Succeeded);
            Assert.Equal(3010, dupExact.Failure?.Number);

            ActionOutcome dupCase = ActionExecutor.Execute("CREATE TABLE DUP1 (A LONG)", db3, DbFailOnError);
            Assert.False(dupCase.Succeeded);
            Assert.Equal(3010, dupCase.Failure?.Number);

            Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            byte[] afterN3 = db3.Image.Snapshot();
            AssertNativeImageMatched("n3-punct-dup", snaps["n3-punct-dup"], afterN3);
        }
    }

    [Theory]
    [InlineData("p0-128", "p1-128", "q90-p4-128.accdb")]
    [InlineData("p0-256", "p1-256", "q90-p4-256.accdb")]
    [InlineData("p0-64", "p1-64", "q90-p4-64.mdb")]
    public void R_q90_b999_kana_general1033_1_and_non_ascii_indexes_match_zero_findings_order_by_and_seek(
        string p0Label,
        string p1Label,
        string fileName)
    {
        // evidence/r-q90-ready-gate/sort-kana-and-general97-write-keys-accdb-mdb (72f3b3a08e.a1 p0/p1 across 128, 256, 64)
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q90-ready-gate",
            "sort-kana-and-general97-write-keys-accdb-mdb",
            "r-q90-ready-gate.sort-kana-and-general97-write-keys-accdb-mdb.72f3b3a08e.a1.json");
        Dictionary<string, byte[]> snaps = ReadRecordSnapshots(recordPath, fileName);
        byte[] p0 = snaps[p0Label];
        byte[] p1 = snaps[p1Label];

        (int Id, string K)[] rows =
        [
            (1, "あー"), (2, "いー"), (3, "うー"), (4, "えー"), (5, "おー"),
            (6, "かー"), (7, "きー"), (8, "くー"), (9, "けー"), (10, "こー"),
            (11, "さー"), (12, "しー"), (13, "すー"), (14, "せー"), (15, "そー"),
            (16, "たー"), (17, "なー"), (18, "にー"), (19, "ぬー"), (20, "ねー"),
            (21, "のー"), (22, "はー"), (23, "まー"), (24, "みー"), (25, "むー"),
            (26, "めー"), (27, "もー"), (28, "やー"), (29, "らー"), (30, "りー"),
            (31, "るー"), (32, "れー"), (33, "ろー"), (34, "わー"), (35, "をー"),
            (36, "んー"), (37, "ヴー"), (38, "ｱｰ"), (39, "ｶｰ"), (40, "ｻｰ"),
            (41, "ー"), (42, "ｰ"), (43, "aéー"), (44, "ーa"), (45, "カéー"),
            (46, "éー"), (47, "Áー"), (48, "Æé"), (49, "Œé"), (50, "ße"),
            (51, "カAー"), (52, "Aカー"),
        ];

        int[] expectedOrderByIds =
        [
            47, 48, 43, 52, 46, 49, 50,
            1, 38, 2, 3, 37, 4, 5, 51, 45, 6, 39, 7, 8, 9, 10,
            11, 40, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22,
            23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36,
            41, 42, 44,
        ];

        using var db = new WritableSqlFixture(p0);
        db.DateBitsProvider = () => ReadObjectDateUpdate(p1, "T");

        // Insert all 52 rows via ISAM EditFrame (matching rs.AddNew/Update in 72f3b3a08e.a1).
        TableDefinition tDef = db.Table("T")!;
        ColumnDescriptor idCol = tDef.FindColumn("ID")!;
        ColumnDescriptor kCol = tDef.FindColumn("K")!;
        var source = new PageSource(db.Cache, db.Workspace);
        using (TableCursor cur = TableCursor.Open(source, D, tDef, db.PageCount, 1, out _)!)
        {
            TableEditContext ctx = db.EditContext("T", out string? ctxFail)!;
            Assert.Null(ctxFail);
            using var frame = new EditFrame(ctx, cur, db.Workspace);
            foreach ((int id, string k) in rows)
            {
                Assert.True(frame.AddNew().Succeeded);
                Assert.True(frame.AssignNative(idCol, new NativeValue(NativeKind.Long) { Integer = id, Bits = unchecked((uint)id) }).Succeeded);
                Assert.True(frame.AssignNative(kCol, new NativeValue(NativeKind.Text) { Text = k }).Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, $"Insert ID={id}: {upd.Detail ?? upd.Error?.ToString()}");
            }
        }

        // CREATE INDEX [IX_é] ON T (K) & CREATE INDEX [IX_ä] ON T (ID)
        ActionOutcome ixE = ActionExecutor.Execute("CREATE INDEX [IX_é] ON T (K)", db, DbFailOnError);
        Assert.True(ixE.Succeeded, ixE.Failure?.ToString());
        ActionOutcome ixA = ActionExecutor.Execute("CREATE INDEX [IX_ä] ON T (ID)", db, DbFailOnError);
        Assert.True(ixA.Succeeded, ixA.Failure?.ToString());

        // Logical index enumeration order matches ACE 16: IX_ä, IX_é, PK_T.
        TableDefinition updatedT = db.Table("T")!;
        Assert.Equal(["IX_ä", "IX_é", "PK_T"], [.. updatedT.LogicalIndexes.Select(li => li.Name)]);

        // ORDER BY K, ID matches ACE 16's exact 52-row sequence.
        IReadOnlyList<object?[]> ordered = QueryAll(db, "SELECT ID, K FROM T ORDER BY K, ID", 2);
        int[] actualOrderByIds = [.. ordered.Select(r => (int)r[0]!)];
        Assert.Equal(expectedOrderByIds, actualOrderByIds);

        // Indexed Seek("=") on IX_é matches all 8 ACE Seek probes (note ｱｰ seeks ID=1 あー!).
        using (TableCursor seekCur = TableCursor.Open(new PageSource(db.Cache, db.Workspace), D, updatedT, db.PageCount, 1, out _)!)
        {
            Assert.Equal(IndexRefusal.None, seekCur.SetIndex("IX_é"));
            ColumnDescriptor seekIdCol = updatedT.FindColumn("ID")!;
            foreach ((string target, int expectedId) in new (string, int)[]
            {
                ("あー", 1),
                ("さー", 11),
                ("ヴー", 37),
                ("ｱｰ", 1),
                ("aéー", 43),
                ("ーa", 44),
                ("カéー", 45),
                ("Æé", 48),
            })
            {
                IndexRefusal refusal = seekCur.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(target.AsMemory()))], out bool found);
                Assert.Equal(IndexRefusal.None, refusal);
                Assert.True(found, $"Seek failed for '{target}'");
                Assert.Equal(expectedId, (int)seekCur.Read(seekIdCol).Value.Integer);
            }
        }

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] candidate = db.Image.Snapshot();
        AssertNativeImageMatched($"{p1Label} ({fileName})", p1, candidate);
    }

    [Fact]
    public void Negative_boundaries_unrecorded_alter_yesno_null_and_expansion_index_names_stay_refused()
    {
        // Unrecorded neighbour 1: ALTER TABLE ALTER COLUMN Double->YesNo with Null row stays refused by name.
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)), D);
        using (var db = new WritableSqlFixture(emptyAccdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B DOUBLE)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, B) VALUES (1, Null)", db, DbFailOnError).Succeeded);
            ActionOutcome nullYesNo = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN B YESNO", db, DbFailOnError);
            Assert.False(nullYesNo.Succeeded);
            Assert.True(nullYesNo.Failure?.IsNotModelled);
            Assert.Contains("Null to YesNo", nullYesNo.Failure?.Message ?? "", StringComparison.Ordinal);
        }

        // Unrecorded neighbour 2: non-ASCII multi-weight expansion in logical index name (IX_Æ vs IX_AE) stays refused by name.
        using (var db = new WritableSqlFixture(emptyAccdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, K TEXT(20))", db, DbFailOnError).Succeeded);
            ActionOutcome expIdx = ActionExecutor.Execute("CREATE INDEX [IX_Æ] ON T (K)", db, DbFailOnError);
            Assert.False(expIdx.Succeeded);
            Assert.True(expIdx.Failure?.IsNotModelled);
        }

        // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 call 285):
        // populated ALTER COLUMN LONG NULL on shared Jet 4 MDB is now admitted as a 0-byte no-op; exclusive Jet 4 MDB stays refused by name.
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)), D);
        using (var db = new WritableSqlFixture(emptyMdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B LONG NOT NULL)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, B) VALUES (1, 10)", db, DbFailOnError).Succeeded);
            byte[] beforeMdbClear = db.Image.Snapshot();
            ActionOutcome mdbClearReq = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN B LONG NULL", db, DbFailOnError);
            Assert.True(mdbClearReq.Succeeded, mdbClearReq.Failure?.ToString());
            Assert.Equal(beforeMdbClear, db.Image.Snapshot());
        }

        // Unrecorded neighbour 4: populated ALTER COLUMN LONG NULL on exclusive ACCDB stays refused by name.
        using (var db = new WritableSqlFixture(emptyAccdb, exclusive: true))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B LONG NOT NULL)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, B) VALUES (1, 10)", db, DbFailOnError).Succeeded);
            ActionOutcome exclClearReq = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN B LONG NULL", db, DbFailOnError);
            Assert.False(exclClearReq.Succeeded);
            Assert.True(exclClearReq.Failure?.IsNotModelled);
        }

        // Unrecorded neighbour 5: ALTER COLUMN Memo -> Double with non-numeric, whitespace-padded, or "-0.0" text stays refused by name.
        foreach (string badMemoValue in new[] { "not-a-number", " 1.5 ", "-0.0" })
        {
            using var db = new WritableSqlFixture(emptyAccdb);
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, M MEMO)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO T (ID, M) VALUES (1, '{badMemoValue}')", db, DbFailOnError).Succeeded);
            ActionOutcome badMemoDbl = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN M DOUBLE", db, DbFailOnError);
            Assert.False(badMemoDbl.Succeeded, $"expected refusal for Memo '{badMemoValue}' -> Double");
            Assert.True(badMemoDbl.Failure?.IsNotModelled);
        }
    }

    private static object? DecodeVariant(in NativeVariant v) => v.Vt switch
    {
        0 or 1 => null,
        3 => (int)v.Int64,
        5 or 7 => v.Double,
        8 => v.Pointer == 0 ? "" : System.Runtime.InteropServices.Marshal.PtrToStringBSTR(v.Pointer),
        11 => (short)v.Int64 != 0,
        _ => throw new InvalidOperationException($"Unexpected variant type {v.Vt}"),
    };

    private static IReadOnlyList<object?[]> QueryAll(WritableSqlFixture db, string sql, int colCount)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [], out SqlFailure? openFail);
        Assert.Null(openFail);
        List<object?[]> rows = [];
        while (!cur!.Eof)
        {
            var vals = new object?[colCount];
            for (int i = 0; i < colCount; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                vals[i] = DecodeVariant(v);
            }
            rows.Add(vals);
            if (cur.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
        }
        return rows;
    }

    private static void AssertNativeImageMatched(string label, byte[] oracleBytes, byte[] candidateBytes)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D);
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

    private static Dictionary<string, byte[]> ReadRecordSnapshots(string recordPath, string fileName)
    {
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
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)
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

    [Fact]
    public void R_def_expr_sql_ddl_alter_column_forms_steps_114_to_366_from_p0_match_ace()
    {
        // evidence/r-def-expr-sql/ddl-alter-column-forms (35853bfb43.a1 calls 114..366) replayed from
        // evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 p0-alter-base).
        Dictionary<string, byte[]> snaps = ReadRecordSnapshots(
            Path.Combine(RepoRoot(), "evidence", "r-q90-ready-gate", "ddl-alter-long-null-and-surrogate-tilde-accdb", "r-q90-ready-gate.ddl-alter-long-null-and-surrogate-tilde-accdb.f9cdda17fc.a1.json"),
            "q90-p1-alter.accdb");
        using var db = new WritableSqlFixture(snaps["p0-alter-base"]);

        (string Sql, int? ExpectedError)[] steps =
        [
            ("ALTER TABLE At ALTER COLUMN B LONG NULL", null),
            ("ALTER TABLE At ALTER COLUMN B DEFAULT 5", 3293),
            ("ALTER TABLE At ALTER COLUMN B SET DEFAULT 5", 3293),
            ("ALTER TABLE At ALTER COLUMN B DROP DEFAULT", 3293),
            // Step 150 ("ALTER TABLE At ALTER COLUMN A LONG" -> 3464) is now recorded in
            // evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb (d9d4fff664.a1 p0->p1).
            ("ALTER TABLE At ALTER COLUMN A LONG", 3464),
            ("ALTER TABLE At ALTER COLUMN B TEXT(10)", null),
            ("ALTER TABLE At ALTER COLUMN B MEMO", null),
            ("ALTER TABLE At ALTER COLUMN B DOUBLE", null),
            ("ALTER TABLE At ALTER COLUMN B YESNO", null),
            ("ALTER TABLE At ALTER COLUMN B DATETIME", null),
            ("ALTER TABLE At ALTER COLUMN ID COUNTER", 3259),
            ("ALTER TABLE At ALTER COLUMN Nope LONG", 3018),
            ("ALTER TABLE At DROP X1", null),
            ("ALTER TABLE At DROP COLUMN X2", null),
            ("ALTER TABLE At DROP COLUMN X2", 3381),
            ("ALTER TABLE At DROP COLUMN ID", 3280),
            ("ALTER TABLE At DROP COLUMN X3, X4", 3381),
            ("ALTER TABLE At ADD PRIMARY KEY (A)", 3283),
            ("ALTER TABLE At ADD CONSTRAINT PK_At2 PRIMARY KEY (A)", 3283),
            ("ALTER TABLE At DROP PRIMARY KEY", 3293),
            ("ALTER TABLE At DROP CONSTRAINT PK_At", null),
            ("ALTER TABLE At ADD CONSTRAINT UQ_A UNIQUE (A)", null),
            // Step 312 ("ALTER TABLE At ADD UNIQUE (B)" -> 3022) is now recorded in
            // evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb (d9d4fff664.a1 p3->p4).
            ("ALTER TABLE At ADD UNIQUE (B)", 3022),
            ("ALTER TABLE At ADD INDEX IXB (B)", 3292),
            ("ALTER TABLE At ADD COLUMN XB LONG REFERENCES One (ID)", null),
            ("ALTER TABLE Nope ADD COLUMN Z LONG", 3371),
            ("ALTER TABLE At", 3293),
            ("ALTER TABLE At ADD", 3292),
            ("ALTER TABLE At ADD COLUMN Q LONG,", 3292),
        ];

        for (int i = 0; i < steps.Length; i++)
        {
            (string sql, int? expectedErr) = steps[i];
            ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError);
            if (expectedErr is null)
            {
                Assert.True(res.Succeeded, $"Step {i} ({sql}) failed: {res.Failure}");
            }
            else
            {
                Assert.False(res.Succeeded, $"Step {i} ({sql}) unexpectedly succeeded");
                Assert.Equal(expectedErr, res.Failure?.Number);
            }
        }
    }

    [Fact]
    public void R_def_expr_sql_ddl_name_and_size_limits_steps_332_to_437_match_ace()
    {
        // evidence/r-def-expr-sql/ddl-name-and-size-limits (24eb350589.a1 calls 332..437)
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)), D);
        using var db = new WritableSqlFixture(emptyAccdb);
        Assert.True(ActionExecutor.Execute("CREATE TABLE One (ID LONG)", db, DbFailOnError).Succeeded);

        // Split across the same session boundary as f9cdda17fc.a1 (n1 closes after [T\uD800] 3010; n2 opens for [~T]..).
        // Same-session CREATE TABLE after SQL 3010 is separately covered by Wave161R91FinalRdefDdlTests
        // (evidence/r-q91-ready-gate/ddl-same-session-surrogate-3010-then-tilde-accdb).
        (string Sql, int? ExpectedError)[] session1 =
        [
            ("CREATE TABLE [a\r\nb] (A LONG)", 3125),
            ("CREATE TABLE [Tä€] (A LONG)", null),
            ("CREATE TABLE [T\uD834\uDD1E] (A LONG)", null),
            ("CREATE TABLE [T\uD800] (A LONG)", 3010),
        ];
        for (int i = 0; i < session1.Length; i++)
        {
            (string sql, int? expectedErr) = session1[i];
            ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError);
            if (expectedErr is null)
            {
                Assert.True(res.Succeeded, $"Session 1 step {i} ({sql}) failed: {res.Failure}");
            }
            else
            {
                Assert.False(res.Succeeded, $"Session 1 step {i} ({sql}) unexpectedly succeeded");
                Assert.Equal(expectedErr, res.Failure?.Number);
            }
        }
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] afterSession1 = db.Image.Snapshot();

        using var db2 = new WritableSqlFixture(afterSession1);
        (string Sql, int? ExpectedError)[] steps =
        [
            ("CREATE TABLE [~T] (A LONG)", null),
            ("CREATE TABLE [MSysT] (A LONG)", null),
            ("CREATE TABLE [USysT] (A LONG)", null),
            ("CREATE TABLE [T;] (A LONG)", null),
            ("CREATE TABLE [T,] (A LONG)", null),
            ("CREATE TABLE [T*] (A LONG)", null),
            ("CREATE TABLE [T?] (A LONG)", null),
            ("CREATE TABLE [T#] (A LONG)", null),
            ("CREATE TABLE [T%] (A LONG)", null),
            ("CREATE TABLE [T'T] (A LONG)", null),
            ("CREATE TABLE [T\"T] (A LONG)", null),
            ("CREATE TABLE [T`T] (A LONG)", 3290),
            ("CREATE TABLE [T\\T] (A LONG)", null),
            ("CREATE TABLE [T/T] (A LONG)", null),
            ("CREATE TABLE Dup1 (A LONG)", null),
            ("CREATE TABLE Dup1 (A LONG)", 3010),
            ("CREATE TABLE DUP1 (A LONG)", 3010),
            ("CREATE TABLE One (A LONG)", 3010),
        ];

        for (int i = 0; i < steps.Length; i++)
        {
            (string sql, int? expectedErr) = steps[i];
            ActionOutcome res = ActionExecutor.Execute(sql, db2, DbFailOnError);
            if (expectedErr is null)
            {
                Assert.True(res.Succeeded, $"Step {i} ({sql}) failed: {res.Failure}");
            }
            else
            {
                Assert.False(res.Succeeded, $"Step {i} ({sql}) unexpectedly succeeded");
                Assert.Equal(expectedErr, res.Failure?.Number);
            }
        }
    }
}
