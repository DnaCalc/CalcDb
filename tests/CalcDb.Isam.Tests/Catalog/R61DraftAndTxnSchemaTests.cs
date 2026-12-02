using System.Buffers.Binary;
using System.Text;

using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Phase 1 Catalog/ISAM replay tests for <c>evidence/r-q61-ready-gate/</c> Deliverable 4:
/// <list type="bullet">
/// <item><c>dao-draft-setters-after-attach-txn-accdb</c> (<c>0ce50534c5.a1</c>): pre-Close <c>Sa -&gt; Sa2</c> rename
/// absorbing deferred <c>MSysObjects</c> counts while preserving <c>MSysACEs</c> close edit, <c>Required=-1</c> and
/// <c>Field.Name="B2"</c>, depth-1 <c>BeginTrans</c> <c>Sb</c> rollback (<c>+1</c> page-0 counter only, freeing
/// <c>[54, 55]</c> at <c>Sc</c> <c>CommitTrans</c> alongside <c>+2/+6</c> carried counts), <c>Cx</c> rollback (<c>0</c>
/// bytes), and linked table <c>Lnk1 -&gt; Lnk2</c> rename.</item>
/// <item><c>edit-publication-and-ado-txn-edges-accdb</c> (<c>478e34a475.a1</c> Part A): <c>Database.Properties.Append</c>
/// and <c>TableDef.Properties.Append</c> (<c>q61-prop-create.accdb</c> and <c>r-cat-1-accdb-empty.accdb</c>).</item>
/// </list>
/// </summary>
public sealed class R61DraftAndTxnSchemaTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string DraftSettersRecordPath = @"evidence\r-q61-ready-gate\dao-draft-setters-after-attach-txn-accdb\r-q61-ready-gate.dao-draft-setters-after-attach-txn-accdb.0ce50534c5.a1.json";
    private const string EditPubRecordPath = @"evidence\r-q61-ready-gate\edit-publication-and-ado-txn-edges-accdb\r-q61-ready-gate.edit-publication-and-ado-txn-edges-accdb.478e34a475.a1.json";

    private const string DraftBeforeSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string DraftAfterSetupSha = "4b49735dc0cbc65fbfaae3ce5944ca67ed64e99f03df4e935c9b9f004eed2ece";
    private const string DraftAfterSaAppendSha = "0bb52af758912c49776a7fc4083ef4b8e6009c5b2e617d3b14215e1ac89c0155";
    private const string DraftAfterSaRenameSha = "d02a38bf8d9f7380ea647d082d63e71313b8e0ca03228f503ac3effe0bb5cfe4";
    private const string DraftAfterFbSettersSha = "dd5b71ff36861e17a0060f96dbf42bbf1cb34a8b26e33b34a4e5a5ecc0799dd5";
    private const string DraftAfterSbRollbackSha = "6820e774f3cbfed4f43fe2b41d507b4b7905c522e6f8b68cbb3daef097a3e19a";
    private const string DraftAfterScCommitSha = "cacaa09fe7733d5e42b0a9a634529e0cfb2225012755039ac2a780ed29320300";
    private const string DraftAfterLinkAppendSha = "d3bbee76cbc68b7a2799cb6e7b7af606df3d28c67be8b8918c43d22d7c745000";
    private const string DraftAfterLinkRenameSha = "c9d2179d9045d591ea6eb5c8947650c8125cae20f528467fc7cee188f7d45556";

    private const string PartAAfterCreateTSha = "72451407e2d2367661385655bcb87f1f7085046784d8df1d9e4741ab020c2a81";
    private const string PartAAfterDbPropSha = "08a4964fbc4c0072f2df011acce1d1e509d1f5ea9c1a6b8c5465aa951ca1f166";
    private const string PartAAfterTdfPropSha = "07a184e712bce41408463ef48365b9ca6007e5a8748e340976c59ebe7abc9640";
    private const string PartAAfterSharedCloseSha = "e0c7aad4660976da5ee7f82f4176ba4c3436c24565d20d816baef83051100920";

    private sealed class SharedSession : IPublicationTarget, IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public SharedSession(byte[] startBytes)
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

        public bool IsExclusiveSession(PageCache cache) => false;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return File;
        }

        public SchemaWriter Writer()
        {
            SyncExtent();
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: false)!;
            Assert.Null(fail);
            using PagePin p0 = Cache.Pin(0).Pin!;
            return new SchemaWriter(Cache, D, cat, Pages, DatabaseHeader.Decode(p0.Bytes, D).SortOrder);
        }

        public void SyncExtent() => Pages = Math.Max(Pages, Cache.KnownExtentPages);

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            SyncExtent();
        }

        public void Dispose()
        {
            Workspace.Dispose();
            File.Dispose();
        }
    }

    private static Dictionary<string, byte[]> LoadReadsBySha(string relativeRecordPath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(ReplayFixture.Root(), relativeRecordPath));
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (HandleEvent e in record.Capture!.Events.OfType<HandleEvent>())
        {
            if (e.Op == "read" && e.Bytes is { Length: > 0 } && e.BytesSha256 is { Length: > 0 })
            {
                map.TryAdd(e.BytesSha256, Convert.FromHexString(e.Bytes));
            }
        }
        return map;
    }

    private static (ulong SharedCounter, ushort ObjRows, ushort AceRows) ReadHeaderAndCatalogCounts(byte[] image)
    {
        ushort shared = (ushort)D.Header.CommitCounter.Read(image.AsSpan(0, D.PageSize));
        ushort objRows = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan((2 * D.PageSize) + 16, 2));
        ushort aceRows = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan((3 * D.PageSize) + 16, 2));
        return (shared, objRows, aceRows);
    }

    private static HashSet<int> ChangedPages(byte[] before, byte[] after)
    {
        var changed = new HashSet<int>();
        int maxPages = Math.Max(before.Length, after.Length) / D.PageSize;
        for (int p = 0; p < maxPages; p++)
        {
            int off = p * D.PageSize;
            ReadOnlySpan<byte> a = off + D.PageSize <= before.Length ? before.AsSpan(off, D.PageSize) : [];
            ReadOnlySpan<byte> b = off + D.PageSize <= after.Length ? after.AsSpan(off, D.PageSize) : [];
            if (!a.SequenceEqual(b))
            {
                changed.Add(p);
            }
        }
        return changed;
    }

    private static (RowId Root, ulong DateCreate, ulong DateUpdate) ReadObjectRowInfo(byte[] image, string name, short type)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: false)!;
        CatalogEntry entry = cat.Entries.Single(e => e.Name == name && e.Type == type);
        TableDefinition objs = cat.ObjectTable;
        using RowView? rv = RowResolver.Resolve(cache, D, entry.Root, out _);
        Assert.NotNull(rv);
        int dcOrd = Enumerable.Range(0, objs.Columns.Count).Single(i => objs.Columns[i].Name == "DateCreate");
        int duOrd = Enumerable.Range(0, objs.Columns.Count).Single(i => objs.Columns[i].Name == "DateUpdate");
        ulong dc = FieldDecoder.Read(rv!.Value, objs, objs.Columns[dcOrd], cache, D).Bits;
        ulong du = FieldDecoder.Read(rv.Value, objs, objs.Columns[duOrd], cache, D).Bits;
        return (entry.Root, dc, du);
    }

    [Fact]
    public void Draft_rename_field_setters_and_depth1_rollback_commit_match_0ce50534c5()
    {
        Dictionary<string, byte[]> reads = LoadReadsBySha(DraftSettersRecordPath);
        byte[] before = reads[DraftBeforeSha];
        byte[] aceAfterSetup = reads[DraftAfterSetupSha];
        byte[] aceSaAppend = reads[DraftAfterSaAppendSha];
        byte[] aceSaRename = reads[DraftAfterSaRenameSha];
        byte[] aceFbSetters = reads[DraftAfterFbSettersSha];
        byte[] aceSbRollback = reads[DraftAfterSbRollbackSha];
        byte[] aceScCommit = reads[DraftAfterScCommitSha];

        (_, ulong tDc, ulong tDu) = ReadObjectRowInfo(aceAfterSetup, "T", 1);
        (_, ulong paDc, ulong paDu) = ReadObjectRowInfo(aceAfterSetup, "PA", 1);
        (_, ulong chDc, ulong chDu) = ReadObjectRowInfo(aceAfterSetup, "CH", 1);
        (_, ulong saDc, ulong saDu) = ReadObjectRowInfo(aceSaAppend, "Sa", 1);
        (_, _, ulong sa2Du) = ReadObjectRowInfo(aceSaRename, "Sa2", 1);
        (_, _, ulong fbDu) = ReadObjectRowInfo(aceFbSetters, "Sa2", 1);
        (_, ulong scDc, ulong scDu) = ReadObjectRowInfo(aceScCommit, "Sc", 1);

        using var session = new SharedSession(before);
        // Setup 3 SQL tables (T, PA, CH) so the 32-page session extent reservation matches ACE after-setup.
        Assert.True(session.Writer().CreateTable(session.Workspace, new("T", [new("ID", NewFieldType.Long), new("N", NewFieldType.Long)], SchemaRoute.Sql, Indexes: [new("PK_T", ["ID"], PrimaryKey: true)]), tDc, tDu).Succeeded);
        Assert.True(session.Writer().CreateTable(session.Workspace, new("PA", [new("ID", NewFieldType.Long)], SchemaRoute.Sql, Indexes: [new("PK_PA", ["ID"], PrimaryKey: true)]), paDc, paDu).Succeeded);
        Assert.True(session.Writer().CreateTable(session.Workspace, new("CH", [new("CID", NewFieldType.Long), new("PID", NewFieldType.Long)], SchemaRoute.Sql, Indexes: [new("PK_CH", ["CID"], PrimaryKey: true)]), chDc, chDu).Succeeded);

        byte[] sAfterSetup = session.File.Snapshot();
        Assert.Equal(aceAfterSetup.Length, sAfterSetup.Length);
        Assert.Equal(ReadHeaderAndCatalogCounts(aceAfterSetup), ReadHeaderAndCatalogCounts(sAfterSetup));

        // 1. DAO TableDefs.Append("Sa") after active session reservation (+3 commits, MSysObjects/MSysACEs counts stay deferred).
        SchemaOutcome saOut = session.Writer().CreateTable(
            session.Workspace,
            new("Sa", [new("A", NewFieldType.Long), new("B", NewFieldType.Text, Size: 10)], SchemaRoute.Dao),
            saDc,
            saDu);
        Assert.True(saOut.Succeeded, saOut.Refused?.NotWritten ?? saOut.Accepted.Detail);
        byte[] sSaAppend = session.File.Snapshot();
        Assert.Equal(aceSaAppend.Length, sSaAppend.Length);
        Assert.Equal(ReadHeaderAndCatalogCounts(aceSaAppend), ReadHeaderAndCatalogCounts(sSaAppend));
        Assert.Equal(ChangedPages(sAfterSetup, sSaAppend), ChangedPages(aceAfterSetup, aceSaAppend));

        // 2. Pre-Close Sa.Name = "Sa2" absorbs deferred MSysObjects count edit (+1 -> 0x16) while leaving page 51 and MSysACEs untouched.
        SchemaOutcome saRename = session.Writer().RenameTable(session.Workspace, new("Sa", "Sa2", SchemaRoute.Dao), sa2Du);
        Assert.True(saRename.Succeeded, saRename.Refused?.NotWritten ?? saRename.Accepted.Detail);
        byte[] sSaRename = session.File.Snapshot();
        Assert.Equal(ReadHeaderAndCatalogCounts(aceSaRename), ReadHeaderAndCatalogCounts(sSaRename));
        Assert.Equal(ChangedPages(sSaAppend, sSaRename), ChangedPages(aceSaAppend, aceSaRename));

        // 3. fb.Required = -1; fb.Name = "B2": changed [0, 17, 51, 53], +2 commits (07 -> 09).
        SchemaOutcome reqOut = session.Writer().SetFieldMetadata(session.Workspace, "Sa2", "B", FieldMetadataProperty.Required, required: true, dateUpdateBits: fbDu);
        Assert.True(reqOut.Succeeded, reqOut.Refused?.NotWritten ?? reqOut.Accepted.Detail);
        SchemaOutcome colRename = session.Writer().RenameColumn(session.Workspace, new("Sa2", "B", "B2", SchemaRoute.Dao), fbDu);
        Assert.True(colRename.Succeeded, colRename.Refused?.NotWritten ?? colRename.Accepted.Detail);
        byte[] sFbSetters = session.File.Snapshot();
        Assert.Equal(ReadHeaderAndCatalogCounts(aceFbSetters), ReadHeaderAndCatalogCounts(sFbSetters));
        Assert.Equal(ChangedPages(sSaRename, sFbSetters), ChangedPages(aceSaRename, aceFbSetters));

        // 4. BeginTrans -> TableDefs.Append("Sb") -> 0 bytes before Rollback -> Rollback (+1 on Page 0 ONLY, changed: [0]).
        Assert.Null(session.Workspace.BeginTrans());
        SchemaOutcome sbOut = session.Writer().CreateTable(session.Workspace, new("Sb", [new("F1", NewFieldType.Long)], SchemaRoute.Dao), scDc, scDu);
        Assert.True(sbOut.Succeeded, sbOut.Refused?.NotWritten ?? sbOut.Accepted.Detail);
        Assert.Equal(sFbSetters, session.File.Snapshot());
        Assert.Null(session.Workspace.Rollback().Error);
        byte[] sSbRollback = session.File.Snapshot();
        Assert.Equal(ReadHeaderAndCatalogCounts(aceSbRollback), ReadHeaderAndCatalogCounts(sSbRollback));
        Assert.Equal(ChangedPages(sFbSetters, sSbRollback), ChangedPages(aceFbSetters, aceSbRollback));

        // 5. BeginTrans -> Sa2.Fields.Append(Cx) -> Rollback: 0 bytes written.
        Assert.Null(session.Workspace.BeginTrans());
        SchemaOutcome cxOut = session.Writer().AddField(session.Workspace, new("Sa2", new NewField("Cx", NewFieldType.Long), SchemaRoute.Dao), scDu);
        Assert.True(cxOut.Succeeded, cxOut.Refused?.NotWritten ?? cxOut.Accepted.Detail);
        Assert.Equal(sSbRollback, session.File.Snapshot());
        Assert.Null(session.Workspace.Rollback().Error);
        Assert.Equal(sSbRollback, session.File.Snapshot());

        // 6. BeginTrans -> TableDefs.Append("Sc") -> CommitTrans: frees Sb [54, 55] on page 1 (0x4038 == 0xC0) & carries +1/+3 counts.
        Assert.Null(session.Workspace.BeginTrans());
        SchemaOutcome scOut = session.Writer().CreateTable(session.Workspace, new("Sc", [new("F1", NewFieldType.Long)], SchemaRoute.Dao), scDc, scDu);
        Assert.True(scOut.Succeeded, scOut.Refused?.NotWritten ?? scOut.Accepted.Detail);
        Assert.Equal(sSbRollback, session.File.Snapshot());
        Assert.Null(session.Workspace.CommitTrans().Error);
        byte[] sScCommit = session.File.Snapshot();
        Assert.Equal(aceScCommit.Length, sScCommit.Length);
        Assert.Equal(ReadHeaderAndCatalogCounts(aceScCommit), ReadHeaderAndCatalogCounts(sScCommit));
        Assert.Equal(aceScCommit[D.PageSize + 4038], sScCommit[D.PageSize + 4038]);
        Assert.Equal(ChangedPages(sSbRollback, sScCommit), ChangedPages(aceSbRollback, aceScCommit));
    }

    [Fact]
    public void Linked_table_rename_matches_0ce50534c5_Lnk1_to_Lnk2()
    {
        Dictionary<string, byte[]> reads = LoadReadsBySha(DraftSettersRecordPath);
        byte[] afterLinkAppend = reads[DraftAfterLinkAppendSha];
        byte[] aceAfterLinkRename = reads[DraftAfterLinkRenameSha];
        (_, _, ulong lnk2Du) = ReadObjectRowInfo(aceAfterLinkRename, "Lnk2", 6);

        using var session = new SharedSession(afterLinkAppend);
        SchemaOutcome renamed = session.Writer().RenameTable(session.Workspace, new("Lnk1", "Lnk2", SchemaRoute.Dao), lnk2Du);
        Assert.True(renamed.Succeeded, renamed.Refused?.NotWritten ?? renamed.Accepted.Detail);

        byte[] actual = session.File.Snapshot();
        Assert.Equal(ChangedPages(afterLinkAppend, aceAfterLinkRename), ChangedPages(afterLinkAppend, actual));
        Assert.Equal(ReadHeaderAndCatalogCounts(aceAfterLinkRename), ReadHeaderAndCatalogCounts(actual));
    }

    [Fact]
    public void Database_and_TableDef_user_properties_match_478e34a475_part_a_byte_for_byte()
    {
        Dictionary<string, byte[]> reads = LoadReadsBySha(EditPubRecordPath);
        byte[] before = reads[DraftBeforeSha];
        byte[] aceAfterCreateT = reads[PartAAfterCreateTSha];
        byte[] aceAfterDbProp = reads[PartAAfterDbPropSha];
        byte[] aceAfterTdfProp = reads[PartAAfterTdfPropSha];
        byte[] aceAfterSharedClose = reads[PartAAfterSharedCloseSha];

        (_, ulong tDc, ulong tDu) = ReadObjectRowInfo(aceAfterCreateT, "T", 1);

        using var session = new SharedSession(before);
        SchemaOutcome createT = session.Writer().CreateTable(
            session.Workspace,
            new("T", [new("ID", NewFieldType.Long)], SchemaRoute.Sql, Indexes: [new("PK_T", ["ID"], PrimaryKey: true)]),
            tDc,
            tDu);
        Assert.True(createT.Succeeded, createT.Refused?.NotWritten ?? createT.Accepted.Detail);
        byte[] sAfterCreateT = session.File.Snapshot();
        Assert.Equal(aceAfterCreateT.Length, sAfterCreateT.Length);
        Assert.Equal(ReadHeaderAndCatalogCounts(aceAfterCreateT), ReadHeaderAndCatalogCounts(sAfterCreateT));

        (RowId dbRow, _, _) = ReadObjectRowInfo(sAfterCreateT, "MSysDb", 2);
        (RowId tRow, _, _) = ReadObjectRowInfo(sAfterCreateT, "T", 1);

        var dbProp = new StoredProperty("CalcDbProbe", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("value of a user property"));
        SchemaOutcome dbOut = session.Writer().MutateUserProperty(session.Workspace, dbRow, "Database", PropertySectionKind.ObjectValues, "", "CalcDbProbe", dbProp, isAppend: true);
        Assert.True(dbOut.Succeeded, dbOut.Refused?.NotWritten ?? dbOut.Accepted.Detail);
        byte[] sAfterDbProp = session.File.Snapshot();
        Assert.Equal(aceAfterDbProp.Length, sAfterDbProp.Length);
        Assert.Equal(ReadHeaderAndCatalogCounts(aceAfterDbProp), ReadHeaderAndCatalogCounts(sAfterDbProp));
        Assert.Equal(ChangedPages(sAfterCreateT, sAfterDbProp), ChangedPages(aceAfterCreateT, aceAfterDbProp));

        var tdfProp = new StoredProperty("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("table description"));
        SchemaOutcome tdfOut = session.Writer().MutateUserProperty(session.Workspace, tRow, "TableDef 'T'", PropertySectionKind.ObjectValues, "", "Description", tdfProp, isAppend: true);
        Assert.True(tdfOut.Succeeded, tdfOut.Refused?.NotWritten ?? tdfOut.Accepted.Detail);
        byte[] sAfterTdfProp = session.File.Snapshot();
        Assert.Equal(ReadHeaderAndCatalogCounts(aceAfterTdfProp), ReadHeaderAndCatalogCounts(sAfterTdfProp));
        Assert.Equal(ChangedPages(sAfterDbProp, sAfterTdfProp), ChangedPages(aceAfterDbProp, aceAfterTdfProp));

        session.Close();
        byte[] sAfterClose = session.File.Snapshot();
        Assert.Equal(ReadHeaderAndCatalogCounts(aceAfterSharedClose), ReadHeaderAndCatalogCounts(sAfterClose));
        Assert.Equal(ChangedPages(sAfterTdfProp, sAfterClose), ChangedPages(aceAfterTdfProp, aceAfterSharedClose));
    }
}
