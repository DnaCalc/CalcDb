using System.Buffers.Binary;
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

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 145 Track 2 (<c>R-CAT-1</c>, <c>R-REBUILD-1</c>, <c>R-SQL-2</c>, <c>W-07/ddl-full-coverage</c>):
/// <list type="bullet">
/// <item>End-to-end replay of <c>evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb</c> and
/// <c>evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-mdb</c> from <c>before</c> through
/// <c>CREATE TABLE P (... NOT NULL PRIMARY KEY, ... NOT NULL UNIQUE)</c> (<c>after-parent</c>),
/// <c>CREATE TABLE Child (...)</c> (<c>after-ddl-live</c>/<c>after-ddl-close</c>), enforcement errors
/// (<c>3317</c>/<c>3022</c>/<c>3201</c>), cascade <c>UPDATE</c>/<c>DELETE</c>, and <c>after-enforce-close</c>
/// with byte-exact assertions and <c>0</c>-finding <see cref="NativeImageComparison"/>.</item>
/// <item>SQL unfiltered <c>DELETE FROM T</c> (<see cref="EditFrame.DeleteEveryRow"/>) and multi-row filtered
/// <c>DELETE FROM T WHERE ...</c> with <c>dbFailOnError</c> (<c>options = 128</c>) on ACCDB ShortText MVF
/// complex tables (<c>evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb</c>,
/// <c>d1d4396056.a1</c>) followed by <see cref="DatabaseCompactor.Compact"/>, plus negative-boundary guards.</item>
/// </list>
/// </summary>
public sealed class Wave145ComplexDelAndMultiConstraintDdlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Theory]
    [InlineData("ddl-multi-constraint-table-accdb")]
    [InlineData("ddl-multi-constraint-table-mdb")]
    public void R_q50_multi_constraint_table_full_sequence_from_before_matches_ace_byte_exact_and_structurally(string question)
    {
        // evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb (43e345d671.a1)
        // evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-mdb (9aca92bcb7.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q50-jk44-ddl-vis", question);

        // Session 1: CREATE TABLE P (PK + UNIQUE + NOT NULL spilling LvProp) + 2 INSERTs -> after-parent.
        byte[] expAfterParent = snaps["after-parent"];
        ulong pDate = ReadObjectDateUpdate(expAfterParent, "P");
        byte[] afterParentImage;
        using (var db0 = new WritableSqlFixture((byte[])snaps["before"].Clone()))
        {
            db0.DateBitsProvider = () => pDate;

            ActionOutcome createP = ActionExecutor.Execute(
                "CREATE TABLE P (ID LONG NOT NULL CONSTRAINT PK_P PRIMARY KEY, Code TEXT(10) NOT NULL CONSTRAINT UQ_P UNIQUE)",
                db0,
                options: 128,
                source: ActionErrorSource.Ado);
            Assert.True(createP.Succeeded, $"{question} CREATE TABLE P failed: {createP.Failure}");

            ActionOutcome insP1 = ActionExecutor.Execute("INSERT INTO P (ID, Code) VALUES (1, 'p1')", db0, options: 128, source: ActionErrorSource.Ado);
            Assert.True(insP1.Succeeded, $"{question} INSERT P(1) failed: {insP1.Failure}");
            ActionOutcome insP2 = ActionExecutor.Execute("INSERT INTO P (ID, Code) VALUES (2, 'p2')", db0, options: 128, source: ActionErrorSource.Ado);
            Assert.True(insP2.Succeeded, $"{question} INSERT P(2) failed: {insP2.Failure}");

            Assert.Equal(MutationOpen.None, db0.Workspace.PublishCloseCommit(db0.Cache).Open);
            afterParentImage = db0.Image.Snapshot();

            AssertImagesEqual($"{question} [after-parent]", expAfterParent, afterParentImage, FindDateSpans(expAfterParent, afterParentImage, pDate));
            AssertNativeImageMatched($"{question} [after-parent]", expAfterParent, afterParentImage);
        }

        // Session 2: CREATE TABLE Child (PK + FK CASCADE + UNIQUE + DEFAULT + CHECK) -> after-ddl-live / after-ddl-close.
        byte[] expLive = snaps["after-ddl-live"];
        byte[] expClose = snaps["after-ddl-close"];
        ulong childDate = ReadObjectDateUpdate(expLive, "Child");
        byte[] afterDdlCloseImage;
        using (var db1 = new WritableSqlFixture((byte[])afterParentImage.Clone()))
        {
            db1.DateBitsProvider = () => childDate;
            const string childSql =
                "CREATE TABLE Child (ID LONG NOT NULL CONSTRAINT PK_Child PRIMARY KEY, "
                + "PID LONG NOT NULL CONSTRAINT FK_Child_P REFERENCES P(ID) ON DELETE CASCADE ON UPDATE CASCADE, "
                + "Code TEXT(20) NOT NULL DEFAULT 'def' CONSTRAINT UQ_Child_Code UNIQUE, "
                + "Score LONG NOT NULL DEFAULT 10, "
                + "CONSTRAINT CK_Child_Score CHECK (Score >= 0 AND Score <= 100))";

            ActionOutcome createChild = ActionExecutor.Execute(childSql, db1, options: 128, source: ActionErrorSource.Ado);
            Assert.True(createChild.Succeeded, $"{question} CREATE TABLE Child failed: {createChild.Failure}");

            byte[] liveImage = db1.Image.Snapshot();
            AssertImagesEqual($"{question} [after-ddl-live]", expLive, liveImage, FindDateSpans(expLive, liveImage, childDate));
            AssertNativeImageMatched($"{question} [after-ddl-live]", expLive, liveImage);

            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            afterDdlCloseImage = db1.Image.Snapshot();
            AssertImagesEqual($"{question} [after-ddl-close]", expClose, afterDdlCloseImage, FindDateSpans(expClose, afterDdlCloseImage, childDate));
            AssertNativeImageMatched($"{question} [after-ddl-close]", expClose, afterDdlCloseImage);
        }

        // Session 3: Enforcement DML (defaults, 3317 CHECK, 3022 UNIQUE, 3201 FK, cascade UPDATE/DELETE, SELECT) -> after-enforce-close.
        using (var db2 = new WritableSqlFixture((byte[])afterDdlCloseImage.Clone()))
        {
            Assert.True(ActionExecutor.Execute("INSERT INTO Child (ID, PID) VALUES (1, 1)", db2, options: 128, source: ActionErrorSource.Ado).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Child (ID, PID, Code, Score) VALUES (2, 2, 'c2', 50)", db2, options: 128, source: ActionErrorSource.Ado).Succeeded);

            ActionOutcome badChk = ActionExecutor.Execute("INSERT INTO Child (ID, PID, Code, Score) VALUES (3, 1, 'badchk', -1)", db2, options: 128, source: ActionErrorSource.Ado);
            Assert.False(badChk.Succeeded);
            Assert.False(badChk.Failure!.IsNotModelled);
            Assert.Equal(3317, badChk.Failure.Number);

            ActionOutcome badUq = ActionExecutor.Execute("INSERT INTO Child (ID, PID, Code, Score) VALUES (4, 1, 'def', 20)", db2, options: 128, source: ActionErrorSource.Ado);
            Assert.False(badUq.Succeeded);
            Assert.False(badUq.Failure!.IsNotModelled);
            Assert.Equal(3022, badUq.Failure.Number);

            ActionOutcome badFk = ActionExecutor.Execute("INSERT INTO Child (ID, PID, Code, Score) VALUES (5, 99, 'badfk', 20)", db2, options: 128, source: ActionErrorSource.Ado);
            Assert.False(badFk.Succeeded);
            Assert.False(badFk.Failure!.IsNotModelled);
            Assert.Equal(3201, badFk.Failure.Number);

            ActionOutcome updCascade = ActionExecutor.Execute("UPDATE P SET ID = 10 WHERE ID = 1", db2, options: 128, source: ActionErrorSource.Ado);
            Assert.True(updCascade.Succeeded, $"{question} UPDATE P cascade failed: {updCascade.Failure}");

            ActionOutcome delCascade = ActionExecutor.Execute("DELETE FROM P WHERE ID = 2", db2, options: 128, source: ActionErrorSource.Ado);
            Assert.True(delCascade.Succeeded, $"{question} DELETE P cascade failed: {delCascade.Failure}");

            using BoundSelect? sel = BoundSelect.Prepare("SELECT ID, PID, Code, Score FROM Child ORDER BY ID", db2, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            using SelectCursor? cur = SelectCursor.Open(sel!, db2, ResultKind.Snapshot, [], out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.False(cur!.Eof);
            Assert.True(cur.Read(0, out NativeVariant vId, out _));
            Assert.True(cur.Read(1, out NativeVariant vPid, out _));
            Assert.True(cur.Read(2, out NativeVariant vCode, out _));
            Assert.True(cur.Read(3, out NativeVariant vScore, out _));
            Assert.Equal(1, (int)vId.Int64);
            Assert.Equal(10, (int)vPid.Int64);
            Assert.Equal("def", new string(Bstrs.Chars(vCode.Pointer)));
            Assert.Equal(10, (int)vScore.Int64);
            cur.MoveNext();
            Assert.True(cur.Eof);

            if (db2.Workspace.NeedsCloseCommit(db2.Cache))
            {
                Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            }
            AssertNativeImageMatched($"{question} [after-enforce-close]", snaps["after-enforce-close"], db2.Image.Snapshot());
        }
    }

    [Fact]
    public void R_q50_multi_constraint_create_table_negative_boundaries_stay_refused_by_name()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q50-jk44-ddl-vis", "ddl-multi-constraint-table-accdb");
        using var db = new WritableSqlFixture((byte[])snaps["before"].Clone());
        byte[] start = db.Image.Snapshot();

        // 1. Non-ADO (DAO SQL) route with NOT NULL on PK + UNIQUE stays refused.
        ActionOutcome nonAdo = ActionExecutor.Execute(
            "CREATE TABLE P (ID LONG NOT NULL CONSTRAINT PK_P PRIMARY KEY, Code TEXT(10) NOT NULL CONSTRAINT UQ_P UNIQUE)",
            db,
            options: 128,
            source: ActionErrorSource.Database);
        Assert.False(nonAdo.Succeeded);
        Assert.True(nonAdo.Failure!.IsNotModelled);
        Assert.Equal("NotModelled.DdlColumnNotNull", nonAdo.Failure.NotModelled);

        // 2. ADO PK + UNIQUE + NOT NULL + Memo (LVAL) stays refused (unprobed LvProp spill alongside LVAL + 2 indexes).
        ActionOutcome withMemo = ActionExecutor.Execute(
            "CREATE TABLE PM (ID LONG NOT NULL CONSTRAINT PK_PM PRIMARY KEY, Code TEXT(10) NOT NULL CONSTRAINT UQ_PM UNIQUE, Notes MEMO)",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.False(withMemo.Succeeded);
        Assert.True(withMemo.Failure!.IsNotModelled);

        // 3. ADO PK + 2-column UNIQUE + NOT NULL spilling LvProp stays refused.
        ActionOutcome twoColUq = ActionExecutor.Execute(
            "CREATE TABLE P2 (ID LONG NOT NULL CONSTRAINT PK_P2 PRIMARY KEY, A TEXT(10) NOT NULL, B TEXT(10) NOT NULL, CONSTRAINT UQ_P2 UNIQUE (A, B))",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.False(twoColUq.Succeeded);
        Assert.True(twoColUq.Failure!.IsNotModelled);

        // 3b. Inline LvProp (1 NOT NULL column) + PK + UNIQUE + Memo (LVAL) stays refused (Gate 4 Finding #2).
        ActionOutcome inlineWithMemo = ActionExecutor.Execute(
            "CREATE TABLE PM1 (ID LONG NOT NULL CONSTRAINT PK_PM1 PRIMARY KEY, Code TEXT(10) CONSTRAINT UQ_PM1 UNIQUE, Notes MEMO)",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.False(inlineWithMemo.Succeeded);
        Assert.True(inlineWithMemo.Failure!.IsNotModelled);

        // 3c. ADO PK + UNIQUE + NOT NULL inside BeginTrans (Depth > 0) stays refused (Gate 4 Finding #2).
        Assert.Null(db.Workspace.BeginTrans());
        try
        {
            ActionOutcome pInTxn = ActionExecutor.Execute(
                "CREATE TABLE PTxn (ID LONG NOT NULL CONSTRAINT PK_PTxn PRIMARY KEY, Code TEXT(10) NOT NULL CONSTRAINT UQ_PTxn UNIQUE)",
                db,
                options: 128,
                source: ActionErrorSource.Ado);
            Assert.False(pInTxn.Succeeded);
            Assert.True(pInTxn.Failure!.IsNotModelled);
        }
        finally
        {
            db.Workspace.Rollback();
        }

        AssertImagesEqual("negative-boundaries-unchanged", start, db.Image.Snapshot());

        // 4. Cascading UPDATE/DELETE onto a CHECK table inside explicit BeginTrans (Depth > 0) stays refused by name!
        using var dbTxn = new WritableSqlFixture((byte[])snaps["after-ddl-close"].Clone());
        Assert.True(ActionExecutor.Execute("INSERT INTO Child (ID, PID) VALUES (1, 1)", dbTxn, options: 128, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Child (ID, PID, Code, Score) VALUES (2, 2, 'c2', 50)", dbTxn, options: 128, source: ActionErrorSource.Ado).Succeeded);
        Assert.Null(dbTxn.Workspace.BeginTrans());
        try
        {
            ActionOutcome updInTxn = ActionExecutor.Execute("UPDATE P SET ID = 10 WHERE ID = 1", dbTxn, options: 128, source: ActionErrorSource.Ado);
            Assert.False(updInTxn.Succeeded);
            Assert.True(updInTxn.Failure!.IsNotModelled);
            Assert.Equal("NotModelled.Edit.Relationship", updInTxn.Failure.NotModelled);

            ActionOutcome delInTxn = ActionExecutor.Execute("DELETE FROM P WHERE ID = 2", dbTxn, options: 128, source: ActionErrorSource.Ado);
            Assert.False(delInTxn.Succeeded);
            Assert.True(delInTxn.Failure!.IsNotModelled);
            Assert.Equal("NotModelled.Edit.Rule", delInTxn.Failure.NotModelled);
        }
        finally
        {
            dbTxn.Workspace.Rollback();
        }
    }

    [Fact]
    public void R_q80_complex_sql_delete_unfiltered_fastpath_and_filtered_failOnError_cascade_match_ace_and_compact()
    {
        // Start from evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator (c152f0be3f.a1 source snapshot),
        // which holds ACCDB ShortText MVF tables T2 (2 rows, Tags) and TGap (2 live rows, Tags).
        // Verify:
        //   1. Unfiltered DELETE FROM T2 (options=128) executes ACE's page-release fast-path (CompileRelease), leaving
        //      T2 at (RowCount=0, AutoNumber=2, ComplexAutoNumber=2) and f_*_T2_Tags rows untouched (matching d1d4396056.a1).
        //   2. Multi-row filtered DELETE FROM TGap WHERE ID > 0 (options=128) executes inside
        //      InAutocommitFailOnErrorStatementLevel (Depth=1) and cascades cleanly to f_*_TGap_Tags (RowCount=0).
        //   3. CompactDatabase resets both T2 and TGap to (0, 0, 0) while keeping f_*_T2_Tags rows and 0 Inspector problems.
        string recordPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-q79-ready-gate",
            "compact-complex-autonumber-discriminator",
            "r-q79-ready-gate.compact-complex-autonumber-discriminator.c152f0be3f.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        byte[] srcBytes = Convert.FromHexString(record.Capture!.Events.OfType<HandleEvent>().First(static e => e.Op == "read" && e.Bytes is { Length: > 0 }).Bytes!);

        uint t2FlatBefore = ReadComplexFlatRowCount(srcBytes, "T2", "Tags");
        uint tGapFlatBefore = ReadComplexFlatRowCount(srcBytes, "TGap", "Tags");
        Assert.True(t2FlatBefore > 0);
        Assert.True(tGapFlatBefore > 0);

        byte[] afterDeletes;
        using (var db = new WritableSqlFixture((byte[])srcBytes.Clone()))
        {
            ActionOutcome delAll = ActionExecutor.Execute("DELETE FROM T2", db, options: 128);
            Assert.True(delAll.Succeeded, $"DELETE FROM T2 failed: {delAll.Failure}");
            Assert.Equal(2, delAll.RecordsAffected);

            ActionOutcome delWhere = ActionExecutor.Execute("DELETE FROM TGap WHERE ID > 0", db, options: 128);
            Assert.True(delWhere.Succeeded, $"DELETE FROM TGap WHERE ID > 0 failed: {delWhere.Failure}");
            Assert.Equal(2, delWhere.RecordsAffected);

            if (db.Workspace.NeedsCloseCommit(db.Cache))
            {
                Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            }
            afterDeletes = db.Image.Snapshot();
        }

        Assert.Empty(Inspector.Inspect(afterDeletes, D).Problems);
        Assert.Equal((0u, 2u, 2u), ReadCounts(afterDeletes, "T2"));
        Assert.Equal(t2FlatBefore, ReadComplexFlatRowCount(afterDeletes, "T2", "Tags")); // Unfiltered fast-path leaves f_*_T2_Tags rows intact!
        Assert.Equal((0u, 3u, 3u), ReadCounts(afterDeletes, "TGap"));
        Assert.Equal(0u, ReadComplexFlatRowCount(afterDeletes, "TGap", "Tags")); // Filtered WHERE cascaded f_*_TGap_Tags cleanly!

        CompactResult compacted = DatabaseCompactor.Compact(
            afterDeletes,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits),
            D);
        Assert.True(compacted.Succeeded, $"{compacted.FailureKind} {compacted.NotModelledTag} {compacted.Detail}");
        Assert.Empty(Inspector.Inspect(compacted.Image!, D).Problems);
        Assert.Equal((0u, 0u, 0u), ReadCounts(compacted.Image!, "T2"));
        Assert.Equal(t2FlatBefore, ReadComplexFlatRowCount(compacted.Image!, "T2", "Tags"));
        Assert.Equal((0u, 0u, 0u), ReadCounts(compacted.Image!, "TGap"));
        Assert.Equal(0u, ReadComplexFlatRowCount(compacted.Image!, "TGap", "Tags"));
    }

    [Fact]
    public void R_q80_complex_sql_delete_negative_boundaries_stay_refused_by_name()
    {
        // 1. Unfiltered DELETE FROM T on a table with an Attachment column inside BeginTrans stays refused
        //    (autocommit unfiltered DELETE FROM T on Attachment + MVF + AppendOnly is now admitted per
        //    evidence/r-q101-ready-gate/edit-complex-row-delete-accdb c0d0f99ec8.a1 call 391).
        //    Fixture: evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb (c83dc94e25.a1 before-delete).
        string attachPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-q80-ready-gate",
            "complex-row-sql-delete-pages-accdb",
            "r-q80-ready-gate.complex-row-sql-delete-pages-accdb.c83dc94e25.a1.json");
        EvidenceRecord attachRec = EvidenceJson.Read<EvidenceRecord>(attachPath);
        byte[] attachBytes = Convert.FromHexString(attachRec.Capture!.Events.OfType<HandleEvent>().First(static e => e.Op == "read" && e.Bytes is { Length: > 0 }).Bytes!);

        using (var dbAttach = new WritableSqlFixture((byte[])attachBytes.Clone()))
        {
            Assert.Null(dbAttach.Workspace.BeginTrans());
            try
            {
                ActionOutcome delAllAttach = ActionExecutor.Execute("DELETE FROM T", dbAttach, options: 128);
                Assert.False(delAllAttach.Succeeded);
                Assert.True(delAllAttach.Failure!.IsNotModelled);
            }
            finally
            {
                dbAttach.Workspace.Rollback();
            }
            AssertImagesEqual("attachment-unfiltered-delete-unchanged", attachBytes, dbAttach.Image.Snapshot());
        }

        // 2. Joined DELETE on complex table and explicit BeginTrans filtered DELETE on complex table stay refused!
        string mvPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-q79-ready-gate",
            "compact-complex-autonumber-discriminator",
            "r-q79-ready-gate.compact-complex-autonumber-discriminator.c152f0be3f.a1.json");
        EvidenceRecord mvRec = EvidenceJson.Read<EvidenceRecord>(mvPath);
        byte[] mvBytes = Convert.FromHexString(mvRec.Capture!.Events.OfType<HandleEvent>().First(static e => e.Op == "read" && e.Bytes is { Length: > 0 }).Bytes!);

        using (var dbMv = new WritableSqlFixture((byte[])mvBytes.Clone()))
        {
            ActionOutcome joinedDel = ActionExecutor.Execute("DELETE T2.* FROM T2 INNER JOIN T1 ON T2.ID = T1.ID", dbMv, options: 128);
            Assert.False(joinedDel.Succeeded);
            Assert.True(joinedDel.Failure!.IsNotModelled);
            Assert.Equal("NotModelled.ComplexJoinedDelete", joinedDel.Failure.NotModelled);

            Assert.Null(dbMv.Workspace.BeginTrans());
            try
            {
                ActionOutcome txnDel = ActionExecutor.Execute("DELETE FROM T2 WHERE ID > 0", dbMv, options: 128);
                Assert.False(txnDel.Succeeded);
                Assert.True(txnDel.Failure!.IsNotModelled);
                Assert.Contains("ComplexRowDelete", txnDel.Failure.Message, StringComparison.Ordinal);
            }
            finally
            {
                dbMv.Workspace.Rollback();
            }

            AssertImagesEqual("mvf-negative-boundaries-unchanged", mvBytes, dbMv.Image.Snapshot());
        }
    }

    private static (uint RowCount, uint AutoNumber, uint ComplexAutoNumber) ReadCounts(byte[] image, string tableName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        CatalogEntry entry = cat.Entries.Single(e => e.ParentId == cat.TablesContainer && string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition td = DecodeTableDef(image, (uint)entry.Id);
        return (td.RowCount, td.AutoNumber, td.ComplexAutoNumber);
    }

    private static uint ReadComplexFlatRowCount(byte[] image, string tableName, string columnName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        CatalogEntry parentEntry = cat.Entries.Single(e => e.ParentId == cat.TablesContainer && string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefinition ccDef = DecodeTableDef(image, 18u);
        ColumnDescriptor concCol = ccDef.FindColumn("ConceptualTableID")!;
        ColumnDescriptor nameCol = ccDef.FindColumn("ColumnName")!;
        ColumnDescriptor flatCol = ccDef.FindColumn("FlatTableID")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, ccDef, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            if (cur.Read(concCol).Value.Integer == parentEntry.Id
                && string.Equals(cur.Read(nameCol).Value.Text, columnName, StringComparison.OrdinalIgnoreCase))
            {
                uint flatPage = (uint)cur.Read(flatCol).Value.Integer;
                return DecodeTableDef(image, flatPage).RowCount;
            }
        }
        throw new InvalidOperationException($"MSysComplexColumns entry not found for {tableName}.{columnName}.");
    }

    private static TableDefinition DecodeTableDef(byte[] image, uint tdefPage)
    {
        TableDefSegmentView seg = TableDefSegmentView.Open(tdefPage, p => image.AsMemory((int)(p * D.PageSize), D.PageSize), D, 64, out string? segFail)!;
        Assert.True(seg is not null, segFail);
        TableDefinition def = TableDefDecoder.Decode(seg!, tdefPage, D, out string? defFail)!;
        Assert.True(def is not null, defFail);
        return def;
    }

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
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.OrdinalIgnoreCase))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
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
                    double expDt = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(expected.AsSpan(baseOff + start, 8)));
                    double actDt = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(actual.AsSpan(baseOff + start, 8)));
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
}
