using System.Buffers.Binary;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 182 Track 1 (<c>R-FMT-2</c>, <c>R-CRASH-1</c>, <c>R-CAT-1</c>, <c>R-SQL-2</c>):
/// byte-exact kept-snapshot and frozen-fixture replays plus negative-boundary proofs for:
/// <list type="number">
///   <item><c>evidence/r-q41-create-session-counter/rs-burst-500ms-accdb</c> (<c>92359029c4.a1</c>) and
///     <c>evidence/r-q41-create-session-counter/rs-burst-500ms-mdb</c> (<c>d352c71ee8.a1</c>): exclusive-session 500 ms
///     lazy burst coalesces at <c>0x0106</c> while non-deterministic 550 ms and 600 ms gaps remain refused with
///     <see cref="MutationOpen.CommitBurstGap"/>.</item>
///   <item><c>evidence/r-fmt-1/create-accdb-ordinal</c> (<c>5224777afe.a1</c>) and
///     <c>evidence/r-fmt-1/create-mdb-ordinal</c> (<c>f7f342061b.a1</c>): exclusive ACCDB and Jet 4 MDB
///     <see cref="SchemaWriter.SetFieldOrdinalPosition"/> followed by SQL <c>INSERT</c> (including stale cached
///     edit-context ordinal mapping and flushing the pending ordinal TableDef close-edit before <c>INSERT</c>).</item>
///   <item><c>evidence/r-fmt-1/create-accdb-renamed-dropped</c> (<c>707d415853.a1</c>) and
///     <c>evidence/r-fmt-1/create-mdb-renamed-dropped</c> (<c>bcb57ae4a6.a1</c>): exclusive ACCDB and Jet 4 MDB
///     DAO <see cref="SchemaWriter.RenameColumn"/>, <c>ALTER TABLE DROP COLUMN</c>, populated <c>ALTER TABLE ADD COLUMN DOUBLE</c>
///     at trailing dropped fixed-column offset, and subsequent <c>INSERT</c>.</item>
///   <item><c>evidence/r-cplx-rebuild/create-rb-rich2-accdb</c> (<c>348ec9331f.a1</c>) and
///     <c>evidence/r-cplx-rebuild/create-rb-rich2-mdb</c> (<c>1de2250d4c.a1</c>): exclusive empty-table SQL
///     <c>CREATE INDEX IX_Parent_Name_Born ON Parent (Name, Born DESC)</c> on a parent table carrying a <c>.r*</c>
///     FK relationship logical index plus full table DML.</item>
///   <item><c>evidence/r-q51-codecs-props-compact/create-compact-src-accdb</c> (<c>936a1e9989.a1</c>),
///     <c>evidence/r-q51-codecs-props-compact/create-compact-src-mdb</c> (<c>5705989a63.a1</c>), and
///     <c>evidence/r-cplx-rebuild/create-rb-bloat-mdb</c> (<c>26774ada63.a1</c>): SQL <c>DELETE</c> retiring emptied
///     Memo single-row LVAL pages (ACCDB and Jet 4 MDB) and emptied Jet 4 MDB data pages with a lower FreeMap page.</item>
/// </list>
/// </summary>
public sealed class Wave182WideLooseEndsIsamCatalogTests
{
    private const int DbFailOnError = 128;
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedUtc = new(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
    private static readonly ulong FixedDateBits = SchemaWriter.DateBits(FixedUtc);

    // Frozen artifact SHA-256s from probes/fixtures.json.
    private const string AccdbOrdinalSha = "6c41ac3def3ada126a63000980536aa67c586fdc55255a6b48c63db66de8a127";
    private const string MdbOrdinalSha = "3774a0992c7d48992b7b11c7b330da4c03705e0e9b77ec29ea6653de020c8954";
    private const string AccdbRenamedDroppedSha = "9eb0cca7fcb3a5d6269d2225d7168b541d526732579c6e4062579c9f90663be6";
    private const string MdbRenamedDroppedSha = "0c4f268093f09668001e40ec30232dff8030da9e5e2edfd8d956b8f64dbd1a91";
    private const string Rich2AccdbSha = "8130651568b6327971c34d1dfa19cced7db0327f04e7705777be1295f535798c";
    private const string Rich2MdbSha = "6d3b3e376679e9ccc7dda38b3ba75ffa32463d2f45a48ac5f43e9ff5139384fe";
    private const string CompactSrcAccdbSha = "9e6d7fef54d6266aa7de8cd28de98b108ae11210d457fa77a5cf0592330e19e2";
    private const string CompactSrcMdbSha = "4f376a15626af66b80cc2ee702eaf49ad0de1fe46b69bd38bd8825f696921f30";
    private const string BloatMdbSha = "a2a0e4a45275ec61bb66b147c54515867a546bbac9f4c4c4f1a1770091fc44e5";

    [Theory]
    [InlineData(true, "rs-burst-500ms-accdb")]
    [InlineData(false, "rs-burst-500ms-mdb")]
    public void R_q41_exclusive_burst_500ms_coalesces_at_0x0106_and_550ms_600ms_stay_CommitBurstGap(bool isAccdb, string question)
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q41-create-session-counter", question);
        byte[] oracleAfterClose = snaps["after-close"];
        Assert.Equal((ushort)0x0106, ReadU16(oracleAfterClose, 0xE00));
        Assert.Equal((ushort)0x0100, ReadU16(oracleAfterClose, 0xE02));

        TimeSpan now = TimeSpan.Zero;
        byte[] fresh = Synthesize(isAccdb);
        using (var db = new WritableSqlFixture(fresh, exclusive: true))
        {
            db.Workspace.Clock = () => now;
            db.DateBitsProvider = () => FixedDateBits;

            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T (ID LONG, V LONG)", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("INSERT INTO T VALUES (1, 10)", db, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("INSERT INTO T VALUES (2, 20)", db, DbFailOnError));
            now += TimeSpan.FromMilliseconds(1500);

            TableDefinition tDef = db.Table("T")!;
            TableEditContext ctx = db.EditContext("T", out _) ?? throw new InvalidOperationException("EditContext failed");
            using PopulationCursor cursor = PopulationCursor.Open(
                new PageSource(db.Cache, db.Workspace.OverlayOf(db.Cache)),
                D,
                tDef,
                db.PageCount,
                forwardOnly: false,
                out _)!;
            using var frame = new EditFrame(ctx, cursor, db.Workspace);

            Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.Assign(tDef.FindColumn("V")!, VariantI4(11)).Succeeded);
            UpdateOutcome u1 = frame.Update();
            Assert.True(u1.Succeeded, $"{u1.Error} {u1.Open} {u1.Detail}");

            // Pause 500 ms (within ObservedExclusiveSameBurstMax = 505 ms): joins same burst (+0 on 0xE00).
            now += TimeSpan.FromMilliseconds(500);
            Assert.Equal(MoveOutcome.Moved, cursor.MoveNext());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.Assign(tDef.FindColumn("V")!, VariantI4(22)).Succeeded);
            UpdateOutcome u2 = frame.Update();
            Assert.True(u2.Succeeded, $"{u2.Error} {u2.Open} {u2.Detail}");

            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            byte[] actual = db.Image.Snapshot();
            Assert.Equal((ushort)0x0106, ReadU16(actual, 0xE00));
            Assert.Equal((ushort)0x0100, ReadU16(actual, 0xE02));
            AssertStandaloneValid($"{question}-actual", actual);
            AssertNativeImageMatched(question, oracleAfterClose, actual);
        }

        // Negative boundaries: 550 ms and 600 ms in an exclusive session sit on ACE's non-deterministic write-behind
        // boundary (evidence/r-q41-create-session-counter/rs-burst-550ms-mdb, evidence/r-q41-create-session-counter/rs-burst-600ms-accdb)
        // and MUST stay refused with MutationOpen.CommitBurstGap.
        foreach (int gapMs in new[] { 550, 600 })
        {
            TimeSpan gapClock = TimeSpan.Zero;
            using var dbGap = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true);
            dbGap.Workspace.Clock = () => gapClock;
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T (ID LONG, V LONG)", dbGap, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("INSERT INTO T VALUES (1, 10)", dbGap, DbFailOnError));
            AssertDdlOk(ActionExecutor.Execute("INSERT INTO T VALUES (2, 20)", dbGap, DbFailOnError));
            gapClock += TimeSpan.FromMilliseconds(1500);

            TableDefinition tDef = dbGap.Table("T")!;
            TableEditContext ctx = dbGap.EditContext("T", out _) ?? throw new InvalidOperationException("EditContext failed");
            using PopulationCursor cursor = PopulationCursor.Open(new PageSource(dbGap.Cache), D, tDef, dbGap.PageCount, forwardOnly: false, out _)!;
            using var frame = new EditFrame(ctx, cursor, dbGap.Workspace);

            Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.Assign(tDef.FindColumn("V")!, VariantI4(11)).Succeeded);
            Assert.True(frame.Update().Succeeded);

            gapClock += TimeSpan.FromMilliseconds(gapMs);
            Assert.Equal(MoveOutcome.Moved, cursor.MoveNext());
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.Assign(tDef.FindColumn("V")!, VariantI4(22)).Succeeded);
            UpdateOutcome refused = frame.Update();
            Assert.False(refused.Succeeded);
            Assert.Equal(MutationOpen.CommitBurstGap, refused.Open);
        }
    }

    [Theory]
    [InlineData(true, AccdbOrdinalSha)]
    [InlineData(false, MdbOrdinalSha)]
    public void R_fmt_1_ordinal_accdb_and_mdb_replay_matches_frozen_fixtures(bool isAccdb, string frozenSha)
    {
        byte[] oracleImage = LoadFrozenArtifact(frozenSha);
        string tag = isAccdb ? "r-fmt-1/create-accdb-ordinal" : "r-fmt-1/create-mdb-ordinal";

        using var db = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true);
        db.DateBitsProvider = () => FixedDateBits;

        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(10), B TEXT(10))", db, options: 0));
        // Prime cached EditContext BEFORE OrdinalPosition reorder to replicate DAO's stale EditContext ordinal layout.
        TableDefinition tPre = db.Table("T")!;
        Assert.Equal(["ID", "A", "B"], tPre.Columns.Select(c => c.Name).ToArray());
        TableEditContext cachedCtx = db.EditContext("T", out _) ?? throw new InvalidOperationException("EditContext failed");

        SchemaWriter w = db.OpenSchemaWriter(out _)!;
        SchemaOutcome o1 = w.SetFieldOrdinalPosition(db.Workspace, "T", "B", 0, FixedDateBits);
        Assert.True(o1.Succeeded, $"{o1.Refused} {o1.Accepted}");
        SchemaOutcome o2 = db.OpenSchemaWriter(out _)!.SetFieldOrdinalPosition(db.Workspace, "T", "ID", 2, FixedDateBits);
        Assert.True(o2.Succeeded, $"{o2.Refused} {o2.Accepted}");
        Assert.True(db.Workspace.HasPendingDeferredWholePageEdit(db.Cache));

        // Verify EditFrame.Assign resolves columns by PhysicalNumber when passed ColumnDescriptors from the reordered TableDef.
        using (StatementScope stmt = db.Workspace.BeginStatement())
        {
            TableDefinition reorderedTdef = DecodeEffectiveTableDef(db, "T");
            Assert.Equal(["B", "A", "ID"], reorderedTdef.Columns.Select(c => c.Name).ToArray());

            using TableCursor cursor = TableCursor.Open(new PageSource(db.Cache), D, cachedCtx.Semantics.Table, db.PageCount, 0, out _)!;
            using var frame = new EditFrame(cachedCtx, cursor, db.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(reorderedTdef.FindColumn("ID")!, VariantI4(1), ExtendedDateTimeWriteMode.SqlInsert).Succeeded);
            nint bstrA = Bstrs.FromUnits(1, "a", static (span, src) => src.AsSpan().CopyTo(span));
            nint bstrB = Bstrs.FromUnits(1, "b", static (span, src) => src.AsSpan().CopyTo(span));
            try
            {
                Assert.True(frame.Assign(reorderedTdef.FindColumn("A")!, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstrA }, ExtendedDateTimeWriteMode.SqlInsert).Succeeded);
                Assert.True(frame.Assign(reorderedTdef.FindColumn("B")!, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstrB }, ExtendedDateTimeWriteMode.SqlInsert).Succeeded);
            }
            finally
            {
                Bstrs.Free(bstrA);
                Bstrs.Free(bstrB);
            }
            UpdateOutcome ins = frame.Update();
            Assert.True(ins.Succeeded, $"{ins.Error} {ins.Open} {ins.Detail}");
            Assert.True(stmt.Complete().Succeeded);
        }

        Assert.False(db.Workspace.HasPendingDeferredWholePageEdit(db.Cache));
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.OnSchemaPublished(db.PageCount);

        byte[] actual = db.Image.Snapshot();
        Assert.Equal((ushort)0x0105, ReadU16(actual, 0xE00));
        Assert.Equal((ushort)0x0100, ReadU16(actual, 0xE02));
        AssertStandaloneValid(tag, actual);
        AssertNativeImageMatched(tag, oracleImage, actual);

        TableDefinition tAfter = db.Table("T")!;
        Assert.Equal(1u, tAfter.RowCount);
        Assert.Equal(["B", "A", "ID"], tAfter.Columns.Select(c => c.Name).ToArray());
        Assert.Equal([2, 1, 0], tAfter.Columns.Select(c => c.PhysicalNumber).ToArray());
        Assert.Equal([0, 1, 2], tAfter.Columns.Select(c => c.ColumnId).ToArray());

        // Negative boundary: depth-1 Jet 4 MDB SetFieldOrdinalPosition remains refused.
        if (!isAccdb)
        {
            using var mdbTxn = new WritableSqlFixture(Synthesize(isAccdb: false), exclusive: false);
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T (ID LONG, A TEXT(10))", mdbTxn, DbFailOnError));
            Assert.Null(mdbTxn.Workspace.BeginTrans());
            SchemaOutcome depth1Refused = mdbTxn.OpenSchemaWriter(out _)!.SetFieldOrdinalPosition(mdbTxn.Workspace, "T", "A", 0, FixedDateBits);
            Assert.False(depth1Refused.Succeeded);
            Assert.True(mdbTxn.Workspace.Rollback().Succeeded);
        }

        // Negative boundary (Gate 4 Finding 1): cross-table INSERT and speculative abortOnSuccess INSERT
        // while SetFieldOrdinalPosition is pending MUST refuse cleanly with 0 bytes written.
        using (var dbNeg = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true))
        {
            dbNeg.DateBitsProvider = () => FixedDateBits;
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, A TEXT(10))", dbNeg, options: 0));
            AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, B TEXT(10))", dbNeg, options: 0));
            Assert.True(dbNeg.OpenSchemaWriter(out _)!.SetFieldOrdinalPosition(dbNeg.Workspace, "T1", "A", 0, FixedDateBits).Succeeded);
            byte[] snapBeforeNeg = dbNeg.Image.Snapshot();

            ActionOutcome crossTable = ActionExecutor.Execute("INSERT INTO T2 (ID, B) VALUES (1, 'x')", dbNeg, options: 0);
            Assert.False(crossTable.Succeeded);
            Assert.Contains("PendingDeferredTableDefCloseEdit", crossTable.Failure?.ToString());
            Assert.Equal(snapBeforeNeg, dbNeg.Image.Snapshot());
            Assert.True(dbNeg.Workspace.HasPendingDeferredWholePageEdit(dbNeg.Cache));

            ActionOutcome specInsert = ActionExecutor.Execute("INSERT INTO T1 (ID, A) VALUES (1, 'a')", dbNeg, options: 0, abortOnSuccess: true);
            Assert.False(specInsert.Succeeded);
            Assert.Equal(snapBeforeNeg, dbNeg.Image.Snapshot());
            Assert.True(dbNeg.Workspace.HasPendingDeferredWholePageEdit(dbNeg.Cache));

            // Gate 4 Finding 6: PooledCloseObligations preserves OrdinalPositionDeferredClose across Transfer/Adopt.
            var transferred = new PooledCloseObligations();
            dbNeg.Workspace.TransferCloseObligationsTo(dbNeg.Cache, transferred);
            Assert.True(transferred.OrdinalPositionDeferredClose);
            dbNeg.Workspace.AdoptCloseObligations(dbNeg.Cache, transferred);
            Assert.True(dbNeg.Workspace.IsOrdinalPositionDeferredClose(dbNeg.Cache));
        }
    }

    [Theory]
    [InlineData(true, AccdbRenamedDroppedSha)]
    [InlineData(false, MdbRenamedDroppedSha)]
    public void R_fmt_1_renamed_dropped_accdb_and_mdb_replay_matches_frozen_fixtures(bool isAccdb, string frozenSha)
    {
        byte[] oracleImage = LoadFrozenArtifact(frozenSha);
        string tag = isAccdb ? "r-fmt-1/create-accdb-renamed-dropped" : "r-fmt-1/create-mdb-renamed-dropped";

        using var db = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true);
        db.DateBitsProvider = () => FixedDateBits;

        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A TEXT(10), B LONG, C TEXT(10))", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO T VALUES (1, 'a1', 11, 'c1')", db, options: 0));

        SchemaOutcome rename = db.OpenSchemaWriter(out _)!.RenameColumn(db.Workspace, new RenameColumnRequest("T", "A", "A_renamed", SchemaRoute.Dao), FixedDateBits);
        Assert.True(rename.Succeeded, $"{rename.Refused} {rename.Accepted}");
        db.OnSchemaPublished(rename.ExtentPages);

        AssertDdlOk(ActionExecutor.Execute("ALTER TABLE T DROP COLUMN B", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("ALTER TABLE T ADD COLUMN D DOUBLE", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO T (ID, A_renamed, C, D) VALUES (2, 'a2', 'c2', 2.5)", db, options: 0));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.OnSchemaPublished(db.PageCount);

        byte[] actual = db.Image.Snapshot();
        Assert.Equal((ushort)0x0108, ReadU16(actual, 0xE00));
        Assert.Equal((ushort)0x0100, ReadU16(actual, 0xE02));
        AssertStandaloneValid(tag, actual);
        AssertNativeImageMatched(tag, oracleImage, actual);

        TableDefinition tAfter = db.Table("T")!;
        Assert.Equal(2u, tAfter.RowCount);
        Assert.Equal(5, tAfter.MaxColumns);
        Assert.Equal(["ID", "A_renamed", "C", "D"], tAfter.Columns.Select(c => c.Name).ToArray());
        ColumnDescriptor colD = tAfter.FindColumn("D")!;
        Assert.Equal(4, colD.PhysicalNumber);
        Assert.Equal(4, colD.FixedOffset);
        Assert.Equal(8, colD.Length);
        Assert.Equal(3, colD.ColumnId);

        // Verify data page row bytes match the frozen fixture verbatim (row 0 untouched, row 1 has D=2.5 at fixOff=4).
        int dataPage = isAccdb ? 45 : 22;
        Assert.Equal(
            oracleImage.AsSpan(dataPage * D.PageSize, D.PageSize).ToArray(),
            actual.AsSpan(dataPage * D.PageSize, D.PageSize).ToArray());

        // Negative boundary: interior fixed-offset gap (dropping middle fixed column B between A and C) refuses ADD COLUMN DOUBLE.
        using var dbGap = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE TG (A LONG, B LONG, C LONG)", dbGap, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO TG VALUES (1, 2, 3)", dbGap, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("ALTER TABLE TG DROP COLUMN B", dbGap, DbFailOnError));
        ActionOutcome gapRefused = ActionExecutor.Execute("ALTER TABLE TG ADD COLUMN D DOUBLE", dbGap, DbFailOnError);
        Assert.False(gapRefused.Succeeded);
        Assert.Equal("NotModelled.SchemaWriter", gapRefused.Failure?.NotModelled);

        // Negative boundary (Gate 4 Finding 4): dropping a variable column (not a fixed column) refuses ADD COLUMN DOUBLE,
        // and shared-session populated ACCDB ADD COLUMN DOUBLE stays refused.
        using var dbVarDrop = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE TV (ID LONG, A TEXT(10), B TEXT(10))", dbVarDrop, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO TV VALUES (1, 'a', 'b')", dbVarDrop, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("ALTER TABLE TV DROP COLUMN B", dbVarDrop, DbFailOnError));
        ActionOutcome varDropRefused = ActionExecutor.Execute("ALTER TABLE TV ADD COLUMN D DOUBLE", dbVarDrop, DbFailOnError);
        Assert.False(varDropRefused.Succeeded);
        Assert.Equal("NotModelled.SchemaWriter", varDropRefused.Failure?.NotModelled);

        using var dbSharedPop = new WritableSqlFixture(Synthesize(isAccdb), exclusive: false);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE TS (ID LONG)", dbSharedPop, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO TS VALUES (1)", dbSharedPop, DbFailOnError));
        ActionOutcome sharedPopRefused = ActionExecutor.Execute("ALTER TABLE TS ADD COLUMN D DOUBLE", dbSharedPop, DbFailOnError);
        Assert.False(sharedPopRefused.Succeeded);
        Assert.Equal("NotModelled.SchemaWriter", sharedPopRefused.Failure?.NotModelled);
    }

    [Theory]
    [InlineData(true, Rich2AccdbSha)]
    [InlineData(false, Rich2MdbSha)]
    public void R_cplx_rebuild_rich2_accdb_and_mdb_create_index_on_fk_parent_and_dml_succeed(bool isAccdb, string frozenSha)
    {
        byte[] oracleImage = LoadFrozenArtifact(frozenSha);
        string tag = isAccdb ? "r-cplx-rebuild/create-rb-rich2-accdb" : "r-cplx-rebuild/create-rb-rich2-mdb";

        using var db = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true);
        db.DateBitsProvider = () => FixedDateBits;

        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE Parent (ID COUNTER CONSTRAINT PK_Parent PRIMARY KEY, Code TEXT(20) CONSTRAINT UX_Parent_Code UNIQUE, Name TEXT(50), [Note] MEMO, Amount CURRENCY, Born DATETIME, Flag YESNO)", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE Child (ID COUNTER CONSTRAINT PK_Child PRIMARY KEY, ParentID LONG, Val TEXT(30), Blob LONGBINARY)", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE W (ID COUNTER CONSTRAINT PK_W PRIMARY KEY, A1 TEXT(255), A2 TEXT(255), A3 TEXT(255), A4 TEXT(255), A5 TEXT(255), A6 TEXT(255))", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("ALTER TABLE Child ADD CONSTRAINT FK_Child_Parent FOREIGN KEY (ParentID) REFERENCES Parent (ID)", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_Parent_Name_Born ON Parent (Name, Born DESC)", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_Child_Val ON Child (Val)", db, options: 0));

        // Verify Parent's logical & physical index layout matches the frozen fixture exactly.
        TableDefinition parent = db.Table("Parent")!;
        Assert.Equal(4, parent.LogicalIndexes.Count);
        Assert.Equal(3, parent.PhysicalIndexes.Count);
        Assert.Equal([".rC", "IX_Parent_Name_Born", "PK_Parent", "UX_Parent_Code"], parent.LogicalIndexes.Select(l => l.Name).ToArray());
        Assert.Equal([2, 3, 0, 1], parent.LogicalIndexes.Select(l => l.Number).ToArray());
        Assert.Equal([0, 2, 0, 1], parent.LogicalIndexes.Select(l => l.PhysicalNumber).ToArray());
        PhysicalIndex ixNameBorn = parent.PhysicalIndexes[2];
        Assert.Equal(2, ixNameBorn.Columns.Count);
        Assert.True(ixNameBorn.Columns[0].Ascending);
        Assert.False(ixNameBorn.Columns[1].Ascending);

        // Exercise representative Parent/Child/W DML from create-rb-rich2-*.
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO Parent (Code, Name, [Note], Amount, Born, Flag) VALUES ('c1', 'a', 'short 1', 1.25, #2024-01-01#, True)", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO Parent (Code, Name, [Note], Amount, Born, Flag) VALUES ('c2', 'same', 'short 2', 2.25, #2024-01-02#, False)", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO Parent (Code, Name, [Note], Amount, Born, Flag) VALUES ('c3', 'same', 'short 3', 3.25, #2024-01-03#, True)", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute($"UPDATE Parent SET [Note] = '{new string('m', 3000)}' WHERE Code = 'c1'", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("DELETE FROM Parent WHERE Code = 'c3'", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO Child (ParentID, Val) VALUES (1, 'v1')", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO W (A1) VALUES ('x')", db, options: 0));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] actual = db.Image.Snapshot();
        AssertStandaloneValid(tag, actual);

        // Verify oracle fixture Parent TDEF index definitions match our emitted index structure.
        using (var oracleFile = new MemoryDatabaseFile(oracleImage, D.PageSize))
        {
            var oracleCache = new PageCache(oracleFile, oracleFile.Incarnation, D.PageSize, 128);
            CatalogSnapshot oracleCat = CatalogBootstrap.Open(oracleCache, D, oracleFile.PageCount, out _)!;
            CatalogEntry oracleParentEntry = oracleCat.LocalTables(D).Single(e => e.Name == "Parent");
            TableDefinition oracleParent = TableDefDecoder.Decode(
                TableDefSegmentView.Open((uint)oracleParentEntry.Id, pg => oracleCache.Pin(pg).Pin!.Bytes.ToArray(), D, 16, out _)!,
                (uint)oracleParentEntry.Id,
                D,
                out _)!;
            Assert.Equal(oracleParent.LogicalIndexes.Select(l => (l.Name, l.Number, l.PhysicalNumber, l.IndexType)),
                parent.LogicalIndexes.Select(l => (l.Name, l.Number, l.PhysicalNumber, l.IndexType)));
            Assert.Equal(oracleParent.PhysicalIndexes.Count, parent.PhysicalIndexes.Count);
            for (int pi = 0; pi < oracleParent.PhysicalIndexes.Count; pi++)
            {
                Assert.Equal(oracleParent.PhysicalIndexes[pi].Flags, parent.PhysicalIndexes[pi].Flags);
                Assert.Equal(
                    oracleParent.PhysicalIndexes[pi].Columns.Select(c => (c.PhysicalNumber, c.Ascending, c.Flags)),
                    parent.PhysicalIndexes[pi].Columns.Select(c => (c.PhysicalNumber, c.Ascending, c.Flags)));
            }
        }

        // Negative boundaries: shared depth-0 SQL CREATE INDEX on a parent table with .r* FK logical index stays refused,
        // and UNIQUE CREATE INDEX on an empty exclusive FK-parent table stays refused (Gate 4 Finding 7).
        using var dbShared = new WritableSqlFixture(Synthesize(isAccdb), exclusive: false);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, Name TEXT(50), Born DATETIME)", dbShared, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE Child (ID LONG CONSTRAINT PK_Child PRIMARY KEY, ParentID LONG)", dbShared, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("ALTER TABLE Child ADD CONSTRAINT FK_Child_Parent FOREIGN KEY (ParentID) REFERENCES Parent (ID)", dbShared, DbFailOnError));
        ActionOutcome sharedRefused = ActionExecutor.Execute("CREATE INDEX IX_Parent_Name_Born ON Parent (Name, Born DESC)", dbShared, DbFailOnError);
        Assert.False(sharedRefused.Succeeded);
        Assert.Equal("NotModelled.SchemaWriter", sharedRefused.Failure?.NotModelled);

        using var dbExclUq = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, Name TEXT(50), Born DATETIME)", dbExclUq, options: 0));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE Child (ID LONG CONSTRAINT PK_Child PRIMARY KEY, ParentID LONG)", dbExclUq, options: 0));
        AssertDdlOk(ActionExecutor.Execute("ALTER TABLE Child ADD CONSTRAINT FK_Child_Parent FOREIGN KEY (ParentID) REFERENCES Parent (ID)", dbExclUq, options: 0));
        ActionOutcome exclUqRefused = ActionExecutor.Execute("CREATE UNIQUE INDEX UX_Parent_Name ON Parent (Name)", dbExclUq, options: 0);
        Assert.False(exclUqRefused.Succeeded);
        Assert.Equal("NotModelled.SchemaWriter", exclUqRefused.Failure?.NotModelled);
    }

    [Theory]
    [InlineData(true, CompactSrcAccdbSha, 52u, 50u)]
    [InlineData(false, CompactSrcMdbSha, 29u, 27u)]
    public void R_q51_compact_src_accdb_and_mdb_lval_memo_delete_retires_emptied_lval_page(bool isAccdb, string frozenSha, uint expectedRetiredPage, uint expectedRemainingLvalPage)
    {
        byte[] oracleImage = LoadFrozenArtifact(frozenSha);
        string tag = isAccdb ? "r-q51-codecs-props-compact/create-compact-src-accdb" : "r-q51-codecs-props-compact/create-compact-src-mdb";

        using var db = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true);
        db.DateBitsProvider = () => FixedDateBits;

        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, K TEXT(20), V LONG)", db, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("CREATE INDEX IX_K ON T (K)", db, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, M MEMO)", db, DbFailOnError));
        foreach ((string k, int v) in new[] { ("c", 10), ("ch", 20), ("cz", 30), ("d", 40), ("a", 50), ("x1", 60), ("x2", 70), ("x3", 80), ("x4", 90), ("x5", 100) })
        {
            AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T (K, V) VALUES ('{k}', {v})", db, DbFailOnError));
        }
        AssertDdlOk(ActionExecutor.Execute("DELETE FROM T WHERE ID > 5", db, DbFailOnError));

        // 900-char UTF-16LE Memo rows (1800 bytes each) -> 2 single-row LVAL slots per LVAL page (~478 B free -> stays in LV FreeMap).
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T2 (ID, M) VALUES (1, '{new string('A', 900)}')", db, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T2 (ID, M) VALUES (2, '{new string('B', 900)}')", db, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T2 (ID, M) VALUES (3, '{new string('C', 900)}')", db, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T2 (ID, M) VALUES (4, '{new string('D', 900)}')", db, DbFailOnError));

        // Deleting ID > 2 empties the second LVAL page (page 52 ACCDB / page 29 MDB) and retires it as kind 0x09.
        AssertDdlOk(ActionExecutor.Execute("DELETE FROM T2 WHERE ID > 2", db, DbFailOnError));
        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.OnSchemaPublished(db.PageCount);

        byte[] actual = db.Image.Snapshot();
        AssertStandaloneValid(tag, actual);

        // Verify the retired LVAL page matches the frozen fixture's 0x09 header bytes verbatim.
        byte[] expectedRetiredHeader = oracleImage.AsSpan((int)expectedRetiredPage * D.PageSize, 18).ToArray();
        byte[] actualRetiredHeader = actual.AsSpan((int)expectedRetiredPage * D.PageSize, 18).ToArray();
        Assert.Equal(expectedRetiredHeader, actualRetiredHeader);
        Assert.Equal((byte)0x09, actual[(int)expectedRetiredPage * D.PageSize]);

        // Verify T2's LVAL OwnedMap and FreeMap contain only the lower remaining LVAL page, and Page 1 freed the retired page.
        TableDefinition t2 = db.Table("T2")!;
        Assert.Equal(2u, t2.RowCount);
        LvalColumnMapSpec lvalMap = Assert.Single(t2.LongValueMaps);
        IReadOnlyList<uint> ownedLval = UsageMaps.Pages(new PageSource(db.Cache), D, lvalMap.OwnedMap, db.PageCount, out _)!;
        IReadOnlyList<uint> freeLval = UsageMaps.Pages(new PageSource(db.Cache), D, lvalMap.FreeMap, db.PageCount, out _)!;
        Assert.Equal([expectedRemainingLvalPage], ownedLval);
        Assert.Equal([expectedRemainingLvalPage], freeLval);
        IReadOnlyList<uint> globalFree = UsageMaps.Pages(new PageSource(db.Cache), D, new RowLocator(1, 0), db.PageCount, out _)!;
        Assert.Contains(expectedRetiredPage, globalFree);

        // Negative boundary: emptying the ONLY single-row Memo LVAL page (no lower page q < loc.Page in LV FreeMap) stays refused.
        using var dbSingle = new WritableSqlFixture(Synthesize(isAccdb), exclusive: true);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, M MEMO)", dbSingle, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T2 (ID, M) VALUES (1, '{new string('A', 900)}')", dbSingle, DbFailOnError));
        ActionOutcome singleRefused = ActionExecutor.Execute("DELETE FROM T2 WHERE ID = 1", dbSingle, DbFailOnError);
        Assert.False(singleRefused.Succeeded);
        Assert.Equal("NotModelled.Edit.Publication", singleRefused.Failure?.NotModelled);

        // Negative boundary (Gate 4 Finding 3): shared-session SQL DELETE emptying a second Memo single-row LVAL page stays refused.
        using var dbSharedLval = new WritableSqlFixture(Synthesize(isAccdb), exclusive: false);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, M MEMO)", dbSharedLval, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T2 (ID, M) VALUES (1, '{new string('A', 900)}')", dbSharedLval, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T2 (ID, M) VALUES (2, '{new string('B', 900)}')", dbSharedLval, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T2 (ID, M) VALUES (3, '{new string('C', 900)}')", dbSharedLval, DbFailOnError));
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO T2 (ID, M) VALUES (4, '{new string('D', 900)}')", dbSharedLval, DbFailOnError));
        ActionOutcome sharedLvalRefused = ActionExecutor.Execute("DELETE FROM T2 WHERE ID > 2", dbSharedLval, DbFailOnError);
        Assert.False(sharedLvalRefused.Succeeded);
        Assert.Equal("NotModelled.Edit.Publication", sharedLvalRefused.Failure?.NotModelled);
    }

    [Fact]
    public void R_cplx_rebuild_bloat_mdb_delete_retires_emptied_data_pages_and_frees_lval_chains()
    {
        byte[] oracleImage = LoadFrozenArtifact(BloatMdbSha);

        using var db = new WritableSqlFixture(Synthesize(isAccdb: false), exclusive: true, minCacheFrames: 2048);
        db.DateBitsProvider = () => FixedDateBits;

        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE B (ID COUNTER CONSTRAINT PK_B PRIMARY KEY, S TEXT(50), M MEMO)", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE Keep (ID COUNTER CONSTRAINT PK_Keep PRIMARY KEY, V TEXT(20))", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute($"INSERT INTO B (S, M) VALUES ('row', '{new string('m', 2000)}')", db, options: 0));
        for (int i = 0; i < 10; i++)
        {
            AssertDdlOk(ActionExecutor.Execute("INSERT INTO B (S, M) SELECT S, M FROM B", db, options: 0));
        }

        db.OnSchemaPublished(db.PageCount);
        Assert.Equal(1024u, db.Table("B")!.RowCount);
        AssertDdlOk(ActionExecutor.Execute("DELETE FROM B WHERE ID > 40", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO Keep (V) VALUES ('k1')", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO Keep (V) VALUES ('k2')", db, options: 0));
        AssertDdlOk(ActionExecutor.Execute("INSERT INTO Keep (V) VALUES ('k3')", db, options: 0));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        db.OnSchemaPublished(db.PageCount);

        byte[] actual = db.Image.Snapshot();
        AssertStandaloneValid("r-cplx-rebuild/create-rb-bloat-mdb", actual);
        Assert.Equal(40u, db.Table("B")!.RowCount);
        Assert.Equal(3u, db.Table("Keep")!.RowCount);

        int retiredDataPages = 0;
        uint bTdefPage = db.Table("B")!.FirstPage;
        for (int p = 2; p < actual.Length / D.PageSize; p++)
        {
            int off = p * D.PageSize;
            if (actual[off] == 0x09 && BinaryPrimitives.ReadUInt32LittleEndian(actual.AsSpan(off + 4, 4)) == bTdefPage)
            {
                retiredDataPages++;
            }
        }
        Assert.Equal(8, retiredDataPages);
        AssertNativeImageMatched("r-cplx-rebuild/create-rb-bloat-mdb", oracleImage, actual);

        // Negative boundary (Gate 4 Finding 2): shared-session Jet 4 MDB DELETE emptying a data page with a lower FreeMap page stays refused.
        using var dbSharedMdb = new WritableSqlFixture(Synthesize(isAccdb: false), exclusive: false);
        AssertDdlOk(ActionExecutor.Execute("CREATE TABLE BS (ID COUNTER CONSTRAINT PK_BS PRIMARY KEY, S TEXT(255))", dbSharedMdb, options: 0));
        string pad = new('s', 200);
        for (int i = 0; i < 15; i++)
        {
            AssertDdlOk(ActionExecutor.Execute($"INSERT INTO BS (S) VALUES ('{pad}')", dbSharedMdb, options: 0));
        }
        ActionOutcome sharedDelRefused = ActionExecutor.Execute("DELETE FROM BS WHERE ID > 2", dbSharedMdb, options: 0);
        Assert.False(sharedDelRefused.Succeeded);
        Assert.Equal("NotModelled.Edit.Publication", sharedDelRefused.Failure?.NotModelled);
    }

    private static byte[] Synthesize(bool isAccdb) =>
        NewDatabaseSynthesizer.SynthesizeImage(
            isAccdb
                ? NewDatabaseRequest.AccdbGeneral(FixedUtc)
                : NewDatabaseRequest.Jet4MdbGeneral(FixedUtc));

    private static byte[] LoadFrozenArtifact(string sha256) =>
        ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(sha256);

    private static ushort ReadU16(byte[] image, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(offset, 2));

    private static NativeVariant VariantI4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = value };

    private static void AssertDdlOk(ActionOutcome outcome) =>
        Assert.True(outcome.Succeeded, outcome.Failure?.ToString() ?? "ActionOutcome failed");

    private static TableDefinition DecodeEffectiveTableDef(WritableSqlFixture db, string tableName)
    {
        CatalogEntry entry = db.Catalog.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        uint firstPage = (uint)entry.Id;
        IReadOnlyList<PageEdit> closeEdits = db.Workspace.PeekDeferredCloseEdits(db.Cache);
        byte[] pageBytes = db.Cache.Pin(firstPage).Pin!.Bytes.ToArray();
        foreach (PageEdit edit in closeEdits)
        {
            if (edit.Page == firstPage)
            {
                edit.Delta.Apply(pageBytes);
            }
        }
        TableDefSegmentView stream = TableDefSegmentView.Open(firstPage, pg => pg == firstPage ? pageBytes : db.Cache.Pin(pg).Pin!.Bytes.ToArray(), D, 16, out _)!;
        return TableDefDecoder.Decode(stream, firstPage, D, out _)!;
    }

    private static void AssertStandaloneValid(string context, byte[] image)
    {
        NativeImageReport report = NativeImageInspector.VerifyStandalone(image, D);
        Assert.True(
            report.IsValid && report.Findings.Count == 0,
            $"{context}: VerifyStandalone valid={report.IsValid} ({report.Findings.Count} finding(s)): "
            + string.Join("; ", report.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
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
}
