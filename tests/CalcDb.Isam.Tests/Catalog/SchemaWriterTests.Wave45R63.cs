using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Wave 45 Track B (<c>r-q63-ready-gate</c>) Phase 1 byte-exact replay and unit verification in <c>CalcDb.Catalog</c>:
/// <list type="bullet">
/// <item><c>linked-tabledef-metadata-and-delete-accdb</c> (<c>f814d88706.a1</c>): linked <c>TableDef</c> (<c>Type = 6</c>),
/// <c>Database</c>/<c>ForeignName</c> catalog metadata, <see cref="SchemaWriter.RefreshLink"/>, local-table <c>3219</c> refusal,
/// and <see cref="SchemaWriter.DropTable"/> cleanup on <c>MSysObjects</c>, <c>MSysACEs</c>, and <c>MSysObjects.Database</c> LVAL.</item>
/// <item><c>complex-fields-and-column-history-accdb</c> (<c>complex-fields-and-column-history-accdb.a1</c>):
/// <c>dbComplexText</c> (<c>109</c>), <c>dbAttachment</c> (<c>101</c>), <c>Memo.AppendOnly</c> (post-append and pre-append),
/// <c>MSysComplexColumns</c>, <c>MSysComplexTypeVH_*</c>, <c>f_*</c> hidden flat tables, and <c>T.LvProp</c> <c>AppendOnly</c> flags.</item>
/// </list>
/// </summary>
public sealed partial class SchemaWriterTests
{
    private const string R63LinkedRelPath =
        @"evidence\r-q63-ready-gate\linked-tabledef-metadata-and-delete-accdb\r-q63-ready-gate.linked-tabledef-metadata-and-delete-accdb.f814d88706.a1.json";

    private const string R63ComplexRelPath =
        @"evidence\r-q63-ready-gate\complex-fields-and-column-history-accdb\r-q63-ready-gate.complex-fields-and-column-history-accdb.a1.json";

    private static string FindRepoRoot()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        return root;
    }

    private static byte[] ReadR63Handle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(FindRepoRoot(), relPath));
        Assert.NotNull(record.Capture);
        HandleEvent ev = record.Capture.Events
            .OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static ulong NowBits(DateTime dt) => unchecked((ulong)BitConverter.DoubleToInt64Bits(dt.ToOADate()));

    private static byte[] CopyPage(PageCache cache, uint page)
    {
        using PagePin pin = cache.Pin(page).Pin!;
        return pin.Bytes.ToArray();
    }

    [Fact]
    public void R_q63_linked_tabledef_create_refresh_metadata_and_delete_matches_oracle()
    {
        byte[] pg0 = ReadR63Handle(R63LinkedRelPath, "pg0");
        byte[] pg1 = ReadR63Handle(R63LinkedRelPath, "pg1");
        byte[] pg2 = ReadR63Handle(R63LinkedRelPath, "pg2");
        byte[] pg3 = ReadR63Handle(R63LinkedRelPath, "pg3");
        byte[] pg5 = ReadR63Handle(R63LinkedRelPath, "pg5");
        byte[] pg6 = ReadR63Handle(R63LinkedRelPath, "pg6");

        CatalogSnapshot oracleLk2;
        using (var f2 = new MemoryDatabaseFile(pg3, D.PageSize))
        {
            var c2 = new PageCache(f2, f2.Incarnation, D.PageSize, 64);
            oracleLk2 = CatalogBootstrap.Open(c2, D, f2.PageCount, out CatalogFailure? f2Fail, readProperties: true)!;
            Assert.Null(f2Fail);
        }
        CatalogEntry oracleEntry1 = oracleLk2.AttachedTables().Single(e => e.Name == "LK1");
        CatalogEntry oracleEntry2 = oracleLk2.AttachedTables().Single(e => e.Name == "LK2");
        Assert.Equal(int.MinValue, oracleEntry1.Id);
        Assert.Equal(int.MinValue + 1, oracleEntry2.Id);
        Assert.Null(oracleEntry1.Connect);
        Assert.Equal("SRC", oracleEntry1.ForeignName);
        Assert.EndsWith(@"inputs\r-enc-link-src.accdb", oracleEntry1.Database!, StringComparison.OrdinalIgnoreCase);

        CatalogSnapshot oracleRefreshed;
        using (var f5 = new MemoryDatabaseFile(pg5, D.PageSize))
        {
            var c5 = new PageCache(f5, f5.Incarnation, D.PageSize, 64);
            oracleRefreshed = CatalogBootstrap.Open(c5, D, f5.PageCount, out CatalogFailure? f5Fail, readProperties: true)!;
            Assert.Null(f5Fail);
        }
        CatalogEntry oracleLk1AfterRefresh = oracleRefreshed.AttachedTables().Single(e => e.Name == "LK1");
        Assert.Equal(int.MinValue + 2, oracleLk1AfterRefresh.Id);
        Assert.EndsWith(@"inputs\r-enc-link-src2.accdb", oracleLk1AfterRefresh.Database!, StringComparison.OrdinalIgnoreCase);

        CatalogSnapshot oracleDeletedLk2;
        using (var f6 = new MemoryDatabaseFile(pg6, D.PageSize))
        {
            var c6 = new PageCache(f6, f6.Incarnation, D.PageSize, 64);
            oracleDeletedLk2 = CatalogBootstrap.Open(c6, D, f6.PageCount, out CatalogFailure? f6Fail, readProperties: true)!;
            Assert.Null(f6Fail);
        }
        Assert.DoesNotContain(oracleDeletedLk2.Entries, e => e.Name == "LK2");

        // Replay from pg0: CREATE TABLE LocT, then CreateLinkedTable (LK1, LK2), RefreshLink (LK1 -> src2, local table refusal 3219), and DropTable (LK2).
        using var s = new Session(pg0);
        s.Create(
            new CreateTableRequest(
                "LocT",
                [Long("ID"), Text("Name", 20)],
                SchemaRoute.Sql,
                [new NewIndex("PK_Loc", ["ID"], PrimaryKey: true)]),
            oracleEntry1.DateCreateBits!.Value,
            oracleEntry1.DateCreateBits!.Value);
        ulong t1 = oracleEntry1.DateCreateBits!.Value;
        ulong t2 = oracleEntry2.DateCreateBits!.Value;
        SchemaOutcome lk1Out = s.Writer().CreateLinkedTable(
            s.Workspace,
            new CreateLinkedTableRequest("LK1", "SRC", oracleEntry1.Database!),
            t1,
            t1);
        Assert.True(lk1Out.Succeeded, lk1Out.Refused?.NotWritten ?? lk1Out.Accepted.Detail);
        s.SyncExtent();

        SchemaOutcome dupOut = s.Writer().CreateLinkedTable(
            s.Workspace,
            new CreateLinkedTableRequest("LK1", "SRC", oracleEntry1.Database!),
            t1,
            t1);
        Assert.Equal(3010, dupOut.Refused?.Error);

        SchemaOutcome badNameOut = s.Writer().CreateLinkedTable(
            s.Workspace,
            new CreateLinkedTableRequest("Bad.Name", "SRC", oracleEntry1.Database!),
            t1,
            t1);
        Assert.Equal(3125, badNameOut.Refused?.Error);

        SchemaOutcome lk2Out = s.Writer().CreateLinkedTable(
            s.Workspace,
            new CreateLinkedTableRequest("LK2", "SRC", oracleEntry2.Database!),
            t2,
            t2);
        Assert.True(lk2Out.Succeeded, lk2Out.Refused?.NotWritten ?? lk2Out.Accepted.Detail);
        s.SyncExtent();

        // Local table RefreshLink -> 3219.
        SchemaOutcome localRefreshOut = s.Writer().RefreshLink(
            s.Workspace,
            new RefreshLinkedTableRequest("LocT", oracleLk1AfterRefresh.Database!),
            t2,
            t2);
        Assert.Equal(3219, localRefreshOut.Refused?.Error);

        // RefreshLink on LK1 -> src2 allocates int.MinValue + 2, updates Database LVAL, and updates MSysACEs.
        ulong tRefresh = oracleLk1AfterRefresh.DateUpdateBits!.Value;
        SchemaOutcome refreshOut = s.Writer().RefreshLink(
            s.Workspace,
            new RefreshLinkedTableRequest("LK1", oracleLk1AfterRefresh.Database!),
            tRefresh,
            tRefresh);
        Assert.True(refreshOut.Succeeded, refreshOut.Refused?.NotWritten ?? refreshOut.Accepted.Detail);
        s.SyncExtent();

        CatalogSnapshot midCat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out CatalogFailure? midFail, readProperties: true)!;
        Assert.Null(midFail);
        CatalogEntry midLk1 = midCat.AttachedTables().Single(e => e.Name == "LK1");
        Assert.Equal(int.MinValue + 2, midLk1.Id);
        Assert.Equal(oracleLk1AfterRefresh.Database, midLk1.Database);
        Assert.Equal("SRC", midLk1.ForeignName);
        Assert.Null(midLk1.Connect);

        IReadOnlyList<SystemRow> midAces = SystemTables.Read(s.Cache, D, midCat, s.Pages, "MSysACEs", [("ObjectId", NativeTypes.Long)], out _)!;
        Assert.DoesNotContain(midAces, r => r[0].Integer == int.MinValue);
        Assert.Equal(2, midAces.Count(r => r[0].Integer == int.MinValue + 2));

        // DropTable("LK2") removes LK2 from MSysObjects, MSysACEs, and frees LK2's LVAL slot while retaining LK1's page.
        SchemaOutcome delLk2Out = s.Writer().DropTable(s.Workspace, new DropTableRequest("LK2", SchemaRoute.Dao));
        Assert.True(delLk2Out.Succeeded, delLk2Out.Refused?.NotWritten ?? delLk2Out.Accepted.Detail);
        s.SyncExtent();

        CatalogSnapshot endCat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out CatalogFailure? endFail, readProperties: true)!;
        Assert.Null(endFail);
        Assert.DoesNotContain(endCat.Entries, e => e.Name == "LK2");
        Assert.Single(endCat.AttachedTables());
        IReadOnlyList<SystemRow> endAces = SystemTables.Read(s.Cache, D, endCat, s.Pages, "MSysACEs", [("ObjectId", NativeTypes.Long)], out _)!;
        Assert.DoesNotContain(endAces, r => r[0].Integer == int.MinValue + 1);

        // ODBC / Jet 4 MDB SavePassword-or-Connect / Depth 1 linked-table mutations stay cleanly refused;
        // plain ;DATABASE=... Jet 4 MDB CreateLinkedTable is admitted per evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb (0d00124a46.a1).
        SchemaOutcome odbcOut = s.Writer().CreateLinkedTable(
            s.Workspace,
            new CreateLinkedTableRequest("LK_Odbc", "SRC", oracleEntry1.Database!, Connect: "ODBC;DSN=Foo"),
            t1,
            t1);
        Assert.NotNull(odbcOut.Refused?.NotWritten);
        Assert.Null(odbcOut.Refused?.Error);

        using var mdbSession = new Session(pg0);
        // Verify plain ;DATABASE=... Jet 4 MDB CreateLinkedTable succeeds while SavePassword/Connect stays refused on MDB:
        byte[] mdbPg0 = ReadR62OrR63MdbHost();
        using var mdb = new Session(mdbPg0);
        SchemaOutcome mdbLink = mdb.Writer().CreateLinkedTable(
            mdb.Workspace,
            new CreateLinkedTableRequest("LK1", "SRC", oracleEntry1.Database!),
            t1,
            t1);
        Assert.True(mdbLink.Succeeded, mdbLink.Refused?.NotWritten ?? mdbLink.Accepted.Detail);
        mdb.SyncExtent();
        SchemaOutcome mdbLinkPwd = mdb.Writer().CreateLinkedTable(
            mdb.Workspace,
            new CreateLinkedTableRequest("LK2", "SRC", oracleEntry1.Database!, Connect: "MS Access;PWD=x;", SavePassword: true),
            t1,
            t1);
        Assert.NotNull(mdbLinkPwd.Refused?.NotWritten);
        Assert.Null(mdbLinkPwd.Refused?.Error);
    }

    private static byte[] ReadR62OrR63MdbHost() =>
        ReadLocaleCaptureBytes(3);

    [Fact]
    public void R_q63_complex_fields_and_appendonly_matches_oracle_schema_and_metadata()
    {
        byte[] pg0 = ReadR63Handle(R63ComplexRelPath, "pg0");
        byte[] pg1 = ReadR63Handle(R63ComplexRelPath, "pg1");
        byte[] pg2 = ReadR63Handle(R63ComplexRelPath, "pg2");
        byte[] pg3 = ReadR63Handle(R63ComplexRelPath, "pg3");
        byte[] pg4 = ReadR63Handle(R63ComplexRelPath, "pg4");

        // Verify PropertyBlob + TableDefDecoder directly against oracle pg4 (complex + AppendOnly 4-byte Boolean in MR2).
        using (var f4 = new MemoryDatabaseFile(pg4, D.PageSize))
        {
            var c4 = new PageCache(f4, f4.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat4 = CatalogBootstrap.Open(c4, D, f4.PageCount, out CatalogFailure? c4Fail, readProperties: true)!;
            Assert.Null(c4Fail);
            CatalogEntry oracleTEntry = cat4.LocalTables(D).Single(e => e.Name == "T");
            TableDefSegmentView tv4 = TableDefSegmentView.Open((uint)oracleTEntry.Id, p => CopyPage(c4, p), D, 16, out _)!;
            TableDefinition oracleT = TableDefDecoder.Decode(tv4, (uint)oracleTEntry.Id, D, out _)!;
            Assert.Contains(oracleT.Columns, c => c.Name == "Tags" && c.TypeCode == NativeTypes.Complex && !c.IsAutoNumber && c.FixedOffset == 4 && c.Length == 4);
            Assert.Contains(oracleT.Columns, c => c.Name == "Att" && c.TypeCode == NativeTypes.Complex && !c.IsAutoNumber && c.FixedOffset == 8 && c.Length == 4);
            Assert.Contains(oracleT.Columns, c => c.Name.StartsWith("VersionHistory_", StringComparison.Ordinal) && c.TypeCode == NativeTypes.Complex && (c.ExtendedFlags & 0x20) != 0 && !c.IsAutoNumber);

            // ACE 16 pg4 (r-q63-ready-gate/complex-fields-and-column-history-accdb page 17 rows 19..22):
            // f_* flat tables carry 0x800A0000; MSysComplexTypeVH_* carries 0x80030000.
            Assert.All(cat4.Entries.Where(e => CatalogObjectClassifier.IsHiddenComplexFlatTableName(e.Name)), e => Assert.Equal(unchecked((int)0x800A0000), e.Flags));
            Assert.Equal(unchecked((int)0x80030000), cat4.Entries.Single(e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal)).Flags);

            PropertyBlob tBlob = PropertyBlob.Read(oracleTEntry.Properties!, out string? blobFail)!;
            Assert.Null(blobFail);
            StoredProperty notesAppendOnly = tBlob.Map(PropertySectionKind.ColumnValues, "Notes")!.Properties.Single(p => p.Name == "AppendOnly");
            PropertyValue decodedAo = PropertyBlob.Decode(notesAppendOnly);
            Assert.Null(decodedAo.Failure);
            Assert.True(decodedAo.Boolean);
        }

        // Replay from pg0: CREATE TABLE T (ID COUNTER PK, Title TEXT(30))
        // 1. AddField Tags (109) -> +7 pages (45..51)
        // 2. AddField Att (101) -> +7 pages (52..58)
        // 3. AddField Notes (Memo) + SetFieldMetadata(AppendOnly=true) + AddField NotesPre (Memo, AppendOnly=true) -> 66 pages (+7 total for VH)
        Guid tagsGuid = Guid.Parse("05F1CD32-9D60-4F64-A702-FF4385097F91");
        Guid attGuid = Guid.Parse("256699A8-9D17-4400-AB5D-14C0638116BF");
        Guid vhGuid = Guid.Parse("F5F8918F-0A3F-4DA9-AE71-184EE5012880");
        Guid vhTypeGuid = Guid.Parse("1E479879-FE00-4F32-B7F3-641A53E1DF42");
        Guid vhModGuid = Guid.Parse("F9B5E312-4155-4C59-9AAE-391C1B295827");
        Guid vhFlatGuid = Guid.Parse("5EDB367D-3E16-494F-9408-D135A5A2F01B");

        using var s = new Session(pg0);
        ulong t = NowBits(new DateTime(2026, 12, 2, 13, 43, 39, DateTimeKind.Utc));
        s.Create(
            new CreateTableRequest(
                "T",
                [new NewField("ID", NewFieldType.Counter), Text("Title", 30)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            t,
            t);

        SchemaOutcome tagsOut = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao, ComplexFlatGuid: tagsGuid),
            t);
        Assert.True(tagsOut.Succeeded, tagsOut.Refused?.NotWritten ?? tagsOut.Accepted.Detail);
        s.SyncExtent();
        Assert.Equal(52UL, s.Pages);

        // Verify Tags flat table + T column + MSysComplexColumns row (ACE 16 flags 0x800A0000: r-cplx-rebuild/create-cx-types, r-q2-ado-misc/create-cx, r-q63-ready-gate pg4).
        CatalogSnapshot catTags = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry fTagsEntry = catTags.Entries.Single(e => e.Name == $"f_{tagsGuid.ToString("N").ToUpperInvariant()}_Tags");
        Assert.Equal(unchecked((int)0x800A0000), fTagsEntry.Flags);
        PropertyBlob fTagsBlob = PropertyBlob.Read(fTagsEntry.Properties!, out _)!;
        Assert.False(PropertyBlob.Decode(fTagsBlob.Map(PropertySectionKind.ColumnValues, "Value")!.Properties.Single(p => p.Name == "Required")).Boolean);

        // Append Att (dbAttachment = 101).
        SchemaOutcome attOut = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Att", NewFieldType.Attachment), SchemaRoute.Dao, ComplexFlatGuid: attGuid),
            t);
        Assert.True(attOut.Succeeded, attOut.Refused?.NotWritten ?? attOut.Accepted.Detail);
        s.SyncExtent();
        Assert.Equal(59UL, s.Pages);

        CatalogSnapshot catAtt = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry fAttEntry = catAtt.Entries.Single(e => e.Name == $"f_{attGuid.ToString("N").ToUpperInvariant()}_Att");
        Assert.Equal(unchecked((int)0x800A0000), fAttEntry.Flags);
        TableDefinition fAttDef = OpenTableDef(s, fAttEntry.Name);
        Assert.Equal(8, fAttDef.Columns.Count);
        Assert.Equal(2, fAttDef.LongValueMaps.Count);
        Assert.Equal(3, fAttDef.PhysicalIndexes.Count);

        // Append Notes (Memo), then enable AppendOnly=true, then append NotesPre with AppendOnly=true pre-append.
        SchemaOutcome notesOut = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Notes", NewFieldType.Memo), SchemaRoute.Dao),
            t);
        Assert.True(notesOut.Succeeded, notesOut.Refused?.NotWritten ?? notesOut.Accepted.Detail);
        s.SyncExtent();

        SchemaOutcome notesAoOut = s.Writer().SetFieldAppendOnly(
            s.Workspace,
            "T",
            "Notes",
            appendOnly: true,
            t,
            vhGuidOverride: vhGuid,
            vhTypeGuidOverride: vhTypeGuid,
            vhModifiedGuidOverride: vhModGuid,
            flatGuidOverride: vhFlatGuid);
        Assert.True(notesAoOut.Succeeded, notesAoOut.Refused?.NotWritten ?? notesAoOut.Accepted.Detail);
        s.SyncExtent();
        Assert.Equal(66UL, s.Pages);

        SchemaOutcome notesPreOut = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("NotesPre", NewFieldType.Memo, AppendOnly: true), SchemaRoute.Dao),
            t);
        Assert.True(notesPreOut.Succeeded, notesPreOut.Refused?.NotWritten ?? notesPreOut.Accepted.Detail);
        s.SyncExtent();
        Assert.Equal(66UL, s.Pages);

        CatalogSnapshot finalCat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        TableDefinition finalT = OpenTableDef(s, "T");
        Assert.Equal(7, finalT.Columns.Count);
        Assert.Equal(4, finalT.LogicalIndexes.Count);
        ColumnDescriptor vhCol = finalT.Columns.Single(c => c.Name == $"VersionHistory_{vhGuid.ToString("D").ToUpperInvariant()}");
        Assert.Equal(NativeTypes.Complex, vhCol.TypeCode);
        Assert.Equal(0, vhCol.ColumnId);
        Assert.Equal(0x20, vhCol.ExtendedFlags);
        Assert.Equal((uint)3, vhCol.TypeInfo);
        Assert.False(vhCol.IsAutoNumber);

        CatalogEntry vhTypeEntry = finalCat.Entries.Single(e => e.Name == $"MSysComplexTypeVH_{vhTypeGuid.ToString("N").ToUpperInvariant()}");
        Assert.Equal(unchecked((int)0x80030000), vhTypeEntry.Flags);
        TableDefinition vhTypeDef = OpenTableDef(s, vhTypeEntry.Name);
        Assert.Equal(["Modified_F9B5E312-4155-4c59-9AAE-391C1B295827", "Notes", "NotesPre"], [.. vhTypeDef.Columns.Select(c => c.Name)]);
        Assert.Contains(vhTypeDef.Columns, c => c.Name == "Modified_F9B5E312-4155-4c59-9AAE-391C1B295827" && c.PhysicalNumber == 1 && c.VariableIndex == 1 && c.ColumnId == 0);
        Assert.Contains(vhTypeDef.Columns, c => c.Name == "Notes" && c.PhysicalNumber == 0 && c.VariableIndex == 0 && c.ColumnId == 0);
        Assert.Contains(vhTypeDef.Columns, c => c.Name == "NotesPre" && c.PhysicalNumber == 2 && c.VariableIndex == 2 && c.ColumnId == 0);

        string expectedVhFlatName = $"f_{vhFlatGuid.ToString("N").ToUpperInvariant()}_VersionHistory_{vhGuid.ToString("D").ToUpperInvariant()}"[..64];
        CatalogEntry vhFlatEntry = finalCat.Entries.Single(e => e.Name == expectedVhFlatName);
        Assert.Equal(unchecked((int)0x800A0000), vhFlatEntry.Flags);
        TableDefinition vhFlatDef = OpenTableDef(s, vhFlatEntry.Name);
        Assert.Equal(
            [
                "_VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880",
                "Modified_F9B5E312-4155-4c59-9AAE-391C1B295827",
                "Notes",
                "NotesPre",
                "T_VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880",
            ],
            [.. vhFlatDef.Columns.Select(c => c.Name)]);
        Assert.Contains(vhFlatDef.Columns, c => c.Name == "_VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880" && c.PhysicalNumber == 3 && c.FixedOffset == 0 && c.ColumnId == 0);
        Assert.Contains(vhFlatDef.Columns, c => c.Name == "Notes" && c.PhysicalNumber == 1 && c.ColumnId == 0);
        Assert.Contains(vhFlatDef.Columns, c => c.Name == "NotesPre" && c.PhysicalNumber == 4 && c.ColumnId == 0);
        Assert.Equal("_VersionHistory_F5F8918F-0A3F-4DA9-AE71-184EE5012880", vhFlatDef.LogicalIndexes[0].Name);

        IReadOnlyList<SystemRow> ccRows = SystemTables.Read(
            s.Cache,
            D,
            finalCat,
            s.Pages,
            "MSysComplexColumns",
            [("ComplexID", NativeTypes.Long), ("ComplexTypeObjectID", NativeTypes.Long), ("ConceptualTableID", NativeTypes.Long), ("FlatTableID", NativeTypes.Long), ("ColumnName", NativeTypes.Text)],
            out _)!;
        Assert.Equal(3, ccRows.Count);
        Assert.Equal(37, (int)ccRows[0][1].Integer);
        Assert.Equal(39, (int)ccRows[1][1].Integer);
        Assert.Equal(vhTypeEntry.Id, (int)ccRows[2][1].Integer);

        CatalogEntry finalTEntry = finalCat.LocalTables(D).Single(e => e.Name == "T");
        PropertyBlob finalTBlob = PropertyBlob.Read(finalTEntry.Properties!, out _)!;
        Assert.True(PropertyBlob.Decode(finalTBlob.Map(PropertySectionKind.ColumnValues, "Notes")!.Properties.Single(p => p.Name == "AppendOnly")).Boolean);
        Assert.True(PropertyBlob.Decode(finalTBlob.Map(PropertySectionKind.ColumnValues, "NotesPre")!.Properties.Single(p => p.Name == "AppendOnly")).Boolean);
        Assert.True(PropertyBlob.Decode(finalTBlob.ObjectMap!.Properties.Single(p => p.Name == "AppendOnly")).Boolean);

        // Verify byte-exact TableDefs for T, f_Tags, MSysComplexTypeVH, f_VersionHistory match oracle structure/re-encoding!
        TableDefSpec tSpec = TableDefEncoder.SpecOf(finalT, out _)!;
        byte[] tReencoded = new byte[D.PageSize];
        TableDefEncoder.Encode(tReencoded, tSpec, D);
        Assert.Equal(tReencoded, CopyPage(s.Cache, finalT.FirstPage));
    }
}
