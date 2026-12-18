using System.Buffers.Binary;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 132 ISAM &amp; Catalog parity and safety tests:
/// <list type="bullet">
/// <item><c>R-FMT-2</c>, <c>II-05</c>: <c>IgnoreNulls</c> <c>UPDATE Null -&gt; non-Null</c> leaves both <c>word0</c>
/// (<c>EntryCount</c>) and <c>word1</c> (<c>UniqueEntryCount</c>) unchanged on both empty-built and bulk-built indexes
/// (<c>evidence/r-q79-ready-gate/ignorenulls-update-null-to-nonnull-word1</c>, <c>ae1379f896.a1</c>).</item>
/// <item><c>R-REBUILD-1</c>, <c>R-COMPLEX-1</c>, <c>II-06</c>, <c>BUG-REV-021</c>:
/// <see cref="DatabaseCompactor"/> <c>ComplexAutoNumber</c> (<c>TDEF+28</c>) matching
/// <c>evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator</c> (<c>c152f0be3f.a1</c>) and
/// <c>evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb</c> (<c>d1d4396056.a1</c>),
/// MDB-&gt;ACCDB pre-existing <c>MSysCompactError</c> replacement matching
/// <c>evidence/r-q80-ready-gate/compact-mdb-existing-msyscompacterror-to-accdb</c> (<c>0d3919486e.a1</c>),
/// checked source system-table column lookup returning <see cref="CompactFailureKind.Malformed"/>, and
/// <see cref="CatalogBootstrap"/> reporting <see cref="CatalogFailureKind.Malformed"/> on truncated plaintext files.</item>
/// </list>
/// </summary>
public sealed class Wave132R79CompactorCatalogIgnoreNullsTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTimestamp = new(2026, 4, 1, 12, 0, 0, DateTimeKind.Utc);
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void IgnoreNulls_update_null_to_nonnull_leaves_both_word0_and_word1_unchanged_matching_ae1379f896()
    {
        // evidence/r-q79-ready-gate/ignorenulls-update-null-to-nonnull-word1 (ae1379f896.a1):
        // Replay both TEmpty (empty-built IgnoreNulls) and TBulk (bulk-built IgnoreNulls) transitions
        // directly from ACE 16's retained e0-initial and b0-initial snapshots.
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q79-ready-gate",
            "ignorenulls-update-null-to-nonnull-word1",
            "r-q79-ready-gate.ignorenulls-update-null-to-nonnull-word1.ae1379f896.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);

        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.True(reads.Length >= 9, $"Expected 9 kept snapshots (before-open, e0..e3, b0..b3), got {reads.Length}.");

        byte[] e0 = Convert.FromHexString(reads[1].Bytes!);
        byte[] b0 = Convert.FromHexString(reads[5].Bytes!);

        // 1. TEmpty (empty-built IgnoreNulls index IX_TEmpty): starts at (word0=0, word1=1).
        VerifyIgnoreNullsSequence(e0, "TEmpty", "IX_TEmpty",
            initial: (0u, 1u),
            afterNullToNew: (0u, 1u),
            afterNullToDup: (0u, 1u),
            afterNonNullToNull: (0u, 1u));

        // 2. TBulk (bulk-built IgnoreNulls index IX_TBulk): starts at (word0=2, word1=1);
        //    Null->20 and Null->10 leave (2, 1) untouched; 20->Null decrements word0 to (1, 1).
        VerifyIgnoreNullsSequence(b0, "TBulk", "IX_TBulk",
            initial: (2u, 1u),
            afterNullToNew: (2u, 1u),
            afterNullToDup: (2u, 1u),
            afterNonNullToNull: (1u, 1u));
    }

    [Fact]
    public void CompactDatabase_complex_autonumber_matches_c152f0be3f_across_all_six_tables()
    {
        // evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator (c152f0be3f.a1):
        // T0 (0->0), T1 (1->2), T2 (2->3), TGap (3->4), TTailDel (Auto 3->2, CplxAuto 3->4), TMulti (2->3).
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q79-ready-gate",
            "compact-complex-autonumber-discriminator",
            "r-q79-ready-gate.compact-complex-autonumber-discriminator.c152f0be3f.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);

        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.Equal(2, reads.Length);
        byte[] srcBytes = Convert.FromHexString(reads[0].Bytes!);
        byte[] aceDstBytes = Convert.FromHexString(reads[1].Bytes!);

        byte[] decodedDstPage0 = HeaderMask.Decode(aceDstBytes.AsSpan(0, D.PageSize), D);
        ulong dstDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedDstPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));

        CompactResult result = DatabaseCompactor.Compact(
            srcBytes,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(result.Succeeded, $"{result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        InspectionReport inspection = Inspector.Inspect(result.Image!, D);
        Assert.Equal(ProfileRefusal.None, inspection.Refusal);
        Assert.Empty(inspection.Problems);

        string[] tableNames = ["T0", "T1", "T2", "TGap", "TTailDel", "TMulti"];
        (uint ExpectedAuto, uint ExpectedComplex)[] expected =
        [
            (0u, 0u), // T0
            (1u, 2u), // T1
            (2u, 3u), // T2
            (3u, 4u), // TGap
            (2u, 4u), // TTailDel
            (2u, 3u), // TMulti
        ];

        for (int i = 0; i < tableNames.Length; i++)
        {
            TableDefinition aceTable = ReadTableDef(aceDstBytes, tableNames[i]);
            TableDefinition ourTable = ReadTableDef(result.Image!, tableNames[i]);
            Assert.Equal(expected[i].ExpectedAuto, aceTable.AutoNumber);
            Assert.Equal(expected[i].ExpectedComplex, aceTable.ComplexAutoNumber);
            Assert.Equal(aceTable.AutoNumber, ourTable.AutoNumber);
            Assert.Equal(aceTable.ComplexAutoNumber, ourTable.ComplexAutoNumber);
        }

        // Empty-used complex table (ComplexAutoNumber > 0 with 0 live rows) resets ComplexAutoNumber to 0 on
        // ACCDB -> ACCDB, matching evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb (d1d4396056.a1).
        byte[] emptyUsedComplex = (byte[])srcBytes.Clone();
        TableDefinition t0Def = ReadTableDef(emptyUsedComplex, "T0");
        D.TableDef.ComplexAutoNumber.Write(emptyUsedComplex.AsSpan((int)(t0Def.FirstPage * D.PageSize), D.PageSize), 5u);
        CompactResult emptyUsedRes = DatabaseCompactor.Compact(
            emptyUsedComplex,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits),
            D);
        Assert.True(emptyUsedRes.Succeeded, $"{emptyUsedRes.FailureKind} {emptyUsedRes.NotModelledTag} {emptyUsedRes.Detail}");
        Assert.Empty(Inspector.Inspect(emptyUsedRes.Image!, D).Problems);
        Assert.Equal(0u, ReadTableDef(emptyUsedRes.Image!, "T0").ComplexAutoNumber);

        // Unrecorded non-zero ComplexAutoNumber compacted to Jet 4 MDB stays refused cleanly (Gate 4 Finding #1).
        byte[] jet4WithComplexCounter = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, FixedDateBits),
            D);
        using (var j4Session = new MemorySession(jet4WithComplexCounter))
        {
            SchemaOutcome j4Created = j4Session.Writer().CreateTable(
                j4Session.Workspace,
                new CreateTableRequest("TJet4", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql),
                FixedDateBits,
                FixedDateBits);
            Assert.True(j4Created.Succeeded, $"{j4Created.Refused} {j4Created.Accepted}");
            j4Session.Close();
            jet4WithComplexCounter = j4Session.Snapshot();
        }
        TableDefinition j4Def = ReadTableDef(jet4WithComplexCounter, "TJet4");
        D.TableDef.ComplexAutoNumber.Write(jet4WithComplexCounter.AsSpan((int)(j4Def.FirstPage * D.PageSize), D.PageSize), 2u);
        CompactResult j4ComplexRes = DatabaseCompactor.Compact(
            jet4WithComplexCounter,
            new CompactRequest(FileFormat.Jet4, CreationDateBits: FixedDateBits),
            D);
        Assert.False(j4ComplexRes.Succeeded);
        Assert.Equal(CompactFailureKind.NotModelled, j4ComplexRes.FailureKind);
        Assert.Equal("NotModelled.CompactComplexAutoNumberToJet4", j4ComplexRes.NotModelledTag);
    }

    [Fact]
    public void CompactDatabase_empty_all_deleted_complex_tables_reset_ComplexAutoNumber_to_zero_matching_d1d4396056()
    {
        // evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb (d1d4396056.a1):
        // Source ACCDB has TAllDel (Auto=3, Cplx=3, Rows=0), TAllDelWhere (Auto=3, Cplx=3, Rows=0),
        // and TEmptyAfterEmptyInsert (Auto=2, Cplx=2, Rows=0). After ACCDB -> ACCDB compact, ACE 16 resets
        // both AutoNumber (TDEF+20) and ComplexAutoNumber (TDEF+28) to 0 on all three tables.
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q80-ready-gate",
            "compact-complex-all-deleted-rows-accdb",
            "r-q80-ready-gate.compact-complex-all-deleted-rows-accdb.d1d4396056.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);

        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.Equal(2, reads.Length);
        byte[] srcBytes = Convert.FromHexString(reads[0].Bytes!);
        byte[] aceDstBytes = Convert.FromHexString(reads[1].Bytes!);

        // Confirm source preconditions match the sealed record.
        Assert.Equal((0u, 3u, 3u), ReadCounts(srcBytes, "TAllDel"));
        Assert.Equal((0u, 3u, 3u), ReadCounts(srcBytes, "TAllDelWhere"));
        Assert.Equal((0u, 2u, 2u), ReadCounts(srcBytes, "TEmptyAfterEmptyInsert"));

        byte[] decodedDstPage0 = HeaderMask.Decode(aceDstBytes.AsSpan(0, D.PageSize), D);
        ulong dstDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedDstPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));

        CompactResult result = DatabaseCompactor.Compact(
            srcBytes,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(result.Succeeded, $"{result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        InspectionReport inspection = Inspector.Inspect(result.Image!, D);
        Assert.Equal(ProfileRefusal.None, inspection.Refusal);
        Assert.Empty(inspection.Problems);

        foreach (string tableName in new[] { "TAllDel", "TAllDelWhere", "TEmptyAfterEmptyInsert" })
        {
            Assert.Equal((0u, 0u, 0u), ReadCounts(aceDstBytes, tableName));
            Assert.Equal((0u, 0u, 0u), ReadCounts(result.Image!, tableName));
        }
    }

    [Fact]
    public void BUG_REV_021_Compact_replaces_existing_MSysCompactError_on_mdb_to_accdb_matching_0d3919486e()
    {
        // evidence/r-q80-ready-gate/compact-mdb-existing-msyscompacterror-to-accdb (0d3919486e.a1):
        // On MDB -> ACCDB when the source MDB already contains a user table named MSysCompactError (holding row
        // (-1001, 'existing-error', 'U')), ACE 16 discards the source MSysCompactError table and synthesizes a fresh
        // built-in MSysCompactError containing only the single (-3831, ..., 'MSysACEs') row.
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q80-ready-gate",
            "compact-mdb-existing-msyscompacterror-to-accdb",
            "r-q80-ready-gate.compact-mdb-existing-msyscompacterror-to-accdb.0d3919486e.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);

        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.Equal(2, reads.Length);
        byte[] srcMdb = Convert.FromHexString(reads[0].Bytes!);
        byte[] aceDstAccdb = Convert.FromHexString(reads[1].Bytes!);

        byte[] decodedDstPage0 = HeaderMask.Decode(aceDstAccdb.AsSpan(0, D.PageSize), D);
        ulong dstDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedDstPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));

        CompactResult res = DatabaseCompactor.Compact(
            srcMdb,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(res.Succeeded, $"{res.FailureKind} {res.NotModelledTag} {res.Detail}");
        Assert.NotNull(res.Image);

        InspectionReport inspection = Inspector.Inspect(res.Image!, D);
        Assert.Equal(ProfileRefusal.None, inspection.Refusal);
        Assert.Empty(inspection.Problems);

        using var file = new MemoryDatabaseFile(res.Image!, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);

        // Exactly one MSysCompactError entry under TablesContainer, alongside user table U.
        CatalogEntry errEntry = Assert.Single(cat.Entries, e => e.ParentId == cat.TablesContainer && e.Name.Equals("MSysCompactError", StringComparison.OrdinalIgnoreCase));
        Assert.Single(cat.Entries, e => e.ParentId == cat.TablesContainer && e.Name.Equals("U", StringComparison.OrdinalIgnoreCase));

        // MSysCompactError has exactly 1 row: (-3831, user-level security message, "MSysACEs"); old -1001 row is discarded.
        TableDefinition errDef = DecodeTableDef(res.Image!, (uint)errEntry.Id);
        Assert.Equal(1u, errDef.RowCount);
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, errDef, file.PageCount, 0, out _)!;
        Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
        Assert.Equal(-3831L, cur.Read(errDef.FindColumn("ErrorCode")!).Value.Integer);
        Assert.Equal("MSysACEs", cur.Read(errDef.FindColumn("ErrorTable")!).Value.Text);
        Assert.Contains("user-level security", cur.Read(errDef.FindColumn("ErrorDescription")!).Value.Text, StringComparison.Ordinal);
        Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());

        // User table U retains its row (ID = 1).
        TableDefinition uDef = ReadTableDef(res.Image!, "U");
        Assert.Equal(1u, uDef.RowCount);
        using TableCursor uCur = TableCursor.Open(new PageSource(cache), D, uDef, file.PageCount, 0, out _)!;
        Assert.Equal(MoveOutcome.Moved, uCur.MoveFirst());
        Assert.Equal(1L, uCur.Read(uDef.FindColumn("ID")!).Value.Integer);
        Assert.Equal(MoveOutcome.ReachedBoundary, uCur.MoveNext());
    }

    [Fact]
    public void BUG_REV_021_Compact_malformed_source_system_table_columns_return_Malformed_not_exception()
    {
        // Mutate the column name "ACM" -> "ACX" inside source MSysACEs TableDef (page 3) so TryReadSourceAces
        // encounters a missing required column and must return CompactFailureKind.Malformed instead of throwing.
        byte[] accdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        Span<byte> page3 = accdb.AsSpan(3 * D.PageSize, D.PageSize);
        byte[] acmUtf16 = Encoding.Unicode.GetBytes("ACM");
        int idx = page3.IndexOf(acmUtf16);
        Assert.True(idx >= 0, "Expected UTF-16LE 'ACM' column name in MSysACEs page 3.");
        page3[idx + 4] = (byte)'X'; // "ACM" -> "ACX"

        CompactResult res = DatabaseCompactor.Compact(
            accdb,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: FixedDateBits),
            D);
        Assert.False(res.Succeeded);
        Assert.Equal(CompactFailureKind.Malformed, res.FailureKind);
        Assert.Contains("ACM", res.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void BUG_REV_021_CatalogBootstrap_classifies_truncated_plaintext_file_as_Malformed_not_NotPlaintext()
    {
        // Truncate a valid ACCDB to 2 pages (pages 0..1 only; page 2 ObjectTableRoot is absent).
        byte[] full = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTimestamp), D);
        byte[] truncated = full[..(2 * D.PageSize)];

        using (var file = new MemoryDatabaseFile(truncated, D.PageSize))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 16);
            CatalogSnapshot? snap = CatalogBootstrap.Open(cache, D, pageCount: 2, out CatalogFailure? failure);
            Assert.Null(snap);
            Assert.NotNull(failure);
            Assert.Equal(CatalogFailureKind.Malformed, failure!.Kind);
        }

        // Readable page 2 whose kind byte != 0x02 still classifies as NotPlaintext.
        byte[] scrambled = (byte[])full.Clone();
        scrambled[2 * D.PageSize] = 0x99;
        using (var file = new MemoryDatabaseFile(scrambled, D.PageSize))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 16);
            CatalogSnapshot? snap = CatalogBootstrap.Open(cache, D, pageCount: file.PageCount, out CatalogFailure? failure);
            Assert.Null(snap);
            Assert.NotNull(failure);
            Assert.Equal(CatalogFailureKind.NotPlaintext, failure!.Kind);
        }
    }

    private static void VerifyIgnoreNullsSequence(
        byte[] startImage,
        string tableName,
        string indexName,
        (uint Word0, uint Word1) initial,
        (uint Word0, uint Word1) afterNullToNew,
        (uint Word0, uint Word1) afterNullToDup,
        (uint Word0, uint Word1) afterNonNullToNull)
    {
        using var session = new MemorySession(startImage);
        (TableDefinition table, TableEditContext editCtx, MutationSemantics sem) = session.OpenTable(tableName);
        using (sem)
        {
            PhysicalIndex ix0 = table.PhysicalOf(table.FindIndex(indexName)!)!;
            Assert.Equal(initial.Word0, ix0.EntryCount);
            Assert.Equal(initial.Word1, ix0.UniqueEntryCount);

            using TableCursor cur = TableCursor.Open(new PageSource(session.Cache, session.Workspace), D, table, session.Pages, 1, out _)!;
            Assert.Equal(IndexRefusal.None, cur.SetIndex(table.LogicalIndexes.Single(static l => l.Name.StartsWith("PK_", StringComparison.OrdinalIgnoreCase)).Name));
            using var frame = new EditFrame(editCtx, cur, session.Workspace);

            // Step 1: UPDATE SET K = 20 WHERE ID = 3 (Null -> new key 20).
            byte[] tdefBefore1 = session.Snapshot()[(int)(table.FirstPage * D.PageSize)..(int)((table.FirstPage + 1) * D.PageSize)];
            UpdateRowK(cur, frame, table, 3, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 20 });
            session.Close();
            byte[] snap1 = session.Snapshot();
            Assert.Equal(tdefBefore1, snap1[(int)(table.FirstPage * D.PageSize)..(int)((table.FirstPage + 1) * D.PageSize)]);
            PhysicalIndex ix1 = ReadTableDef(snap1, tableName).PhysicalOf(table.FindIndex(indexName)!)!;
            Assert.Equal(afterNullToNew, (ix1.EntryCount, ix1.UniqueEntryCount));

            // Step 2: UPDATE SET K = 10 WHERE ID = 4 (Null -> duplicate key 10).
            UpdateRowK(cur, frame, table, 4, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 10 });
            session.Close();
            byte[] snap2 = session.Snapshot();
            Assert.Equal(tdefBefore1, snap2[(int)(table.FirstPage * D.PageSize)..(int)((table.FirstPage + 1) * D.PageSize)]);
            PhysicalIndex ix2 = ReadTableDef(snap2, tableName).PhysicalOf(table.FindIndex(indexName)!)!;
            Assert.Equal(afterNullToDup, (ix2.EntryCount, ix2.UniqueEntryCount));

            // Step 3: UPDATE SET K = Null WHERE ID = 3 (non-Null 20 -> Null).
            UpdateRowK(cur, frame, table, 3, new NativeVariant { Vt = (ushort)VarType.Null });
            session.Close();
            byte[] snap3 = session.Snapshot();
            PhysicalIndex ix3 = ReadTableDef(snap3, tableName).PhysicalOf(table.FindIndex(indexName)!)!;
            Assert.Equal(afterNonNullToNull, (ix3.EntryCount, ix3.UniqueEntryCount));
            Assert.Empty(Inspector.Inspect(snap3, D).Problems);
        }
    }

    private static void UpdateRowK(TableCursor cur, EditFrame frame, TableDefinition table, int id, NativeVariant newK)
    {
        Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: id))], out bool found));
        Assert.True(found);
        Assert.True(frame.Edit().Succeeded);
        Assert.True(frame.Assign(table.FindColumn("K")!, newK).Succeeded);
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail ?? upd.Change?.NotWritten);
    }

    private static (uint RowCount, uint AutoNumber, uint ComplexAutoNumber) ReadCounts(byte[] image, string tableName)
    {
        TableDefinition td = ReadTableDef(image, tableName);
        return (td.RowCount, td.AutoNumber, td.ComplexAutoNumber);
    }

    private static TableDefinition ReadTableDef(byte[] image, string tableName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
        return DecodeTableDef(image, (uint)entry.Id);
    }

    private static TableDefinition DecodeTableDef(byte[] image, uint tdefPage)
    {
        TableDefSegmentView seg = TableDefSegmentView.Open(
            tdefPage,
            p => image.AsMemory((int)(p * D.PageSize), D.PageSize),
            D,
            16,
            out string? segFail)!;
        Assert.True(seg is not null, segFail);
        TableDefinition? def = TableDefDecoder.Decode(seg!, tdefPage, D, out string? defFail);
        Assert.True(def is not null, defFail);
        return def!;
    }

    private sealed class MemorySession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public MemorySession(byte[] startBytes)
        {
            File = new MemoryDatabaseFile([.. startBytes], D.PageSize);
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Pages = File.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = this,
                Clock = static () => TimeSpan.Zero,
            };
        }

        public void SyncPages() => Pages = Math.Max(Pages, Cache.KnownExtentPages);

        public byte[] Snapshot() => File.Snapshot();

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public SchemaWriter Writer()
        {
            SyncPages();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: false)!;
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralLegacySort);
        }

        public (TableDefinition Table, TableEditContext Context, MutationSemantics Semantics) OpenTable(string name)
        {
            SyncPages();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out _, readProperties: true)!;
            CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase) && e.ParentId == cat.TablesContainer);
            TableDefinition raw = DecodeTableDef(File.Snapshot(), (uint)entry.Id);
            PropertyBlob? props = entry.Properties is { Length: > 0 } rawProps ? PropertyBlob.Read(rawProps, out _) : null;
            var binder = new ExpressionRuleBinder(new ExpressionContext(
                7177, TextCompareMode.Database, DatabaseCollation.For(NewDatabaseRequest.GeneralLegacySort), ExpressionUse.Query));
            MutationSemantics sem = MutationSemantics.Compile(name, raw, props, binder, D.IndexDescriptor);
            var footprints = new TableFootprints(Cache, D, raw, Pages);
            var probe = new StoredUniqueProbe(Cache, D, raw, Pages);
            var ctx = new TableEditContext(sem, probe, 7177, hasRelationships: false, footprints: footprints);
            return (raw, ctx, sem);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(File.PageCount, Cache.KnownExtentPages);
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, "evidence")) && File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
