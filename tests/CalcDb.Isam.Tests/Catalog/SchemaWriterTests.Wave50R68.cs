using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Wave 50 Track B (<c>r-q68-ready-gate</c>) Phase 1 Catalog and persistence tests:
/// <list type="bullet">
/// <item><c>edit-pub-and-cx-history-persist-accdb</c> (<c>50cf0fcf65.a1</c>): <c>AppendOnly</c> toggle persistence,
/// <c>dbComplexLong</c> (<c>104</c>) + <c>109</c>/<c>101</c> flat-table creation and child row insert.</item>
/// <item><c>adox-autogenerate-and-ado-ddl-guid-accdb</c> (<c>4081d67d77.a1</c>): ACCDB ADOX <c>AX1..AX3</c>
/// byte-exact schema and shared LVAL <c>LvProp</c> (<c>Jet OLEDB:AutoGenerate</c>, <c>ColIsGuid</c>, <c>GenGUID()</c>).</item>
/// <item><c>cursor-percent-partial-and-requery-accdb</c> (<c>0e40d843b2.a1</c>): ACCDB <c>ENC-LIFE</c>
/// held <c>PopulationCursor</c> survival across <c>NewPassword("", "pwl")</c> and <c>3031</c> on post-Close reopen.</item>
/// </list>
/// </summary>
public sealed partial class SchemaWriterTests
{
    private const string R68EditRelPath =
        @"evidence\r-q68-ready-gate\edit-pub-and-cx-history-persist-accdb\r-q68-ready-gate.edit-pub-and-cx-history-persist-accdb.50cf0fcf65.a1.json";

    private const string R68AdoxRelPath =
        @"evidence\r-q68-ready-gate\adox-autogenerate-and-ado-ddl-guid-accdb\r-q68-ready-gate.adox-autogenerate-and-ado-ddl-guid-accdb.4081d67d77.a1.json";

    private const string R68PctRelPath =
        @"evidence\r-q68-ready-gate\cursor-percent-partial-and-requery-accdb\r-q68-ready-gate.cursor-percent-partial-and-requery-accdb.0e40d843b2.a1.json";

    private static (ulong CreateBits, ulong UpdateBits) ReadObjectDates(byte[] image, string tableName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail, readProperties: false)!;
        Assert.Null(fail);
        IReadOnlyList<SystemRow> rows = SystemTables.Read(
            cache,
            D,
            cat,
            file.PageCount,
            "MSysObjects",
            [("Name", NativeTypes.Text), ("DateCreate", NativeTypes.DateTime), ("DateUpdate", NativeTypes.DateTime)],
            out string? readFail)!;
        Assert.Null(readFail);
        SystemRow row = rows.Single(r => string.Equals(r[0].Text, tableName, StringComparison.Ordinal));
        return (row[1].Bits, row[2].Bits);
    }

    private static Guid ExtractFlatTableGuid(byte[] image, string columnSuffix)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out _, readProperties: false)!;
        const string prefix = "f_";
        string suffix = "_" + columnSuffix;
        CatalogEntry entry = cat.Entries.Single(e =>
            e.Name.StartsWith(prefix, StringComparison.Ordinal)
            && e.Name.EndsWith(suffix, StringComparison.Ordinal));
        string hex32 = entry.Name.Substring(prefix.Length, 32);
        return Guid.ParseExact(hex32, "N");
    }

    [Fact]
    public void R_q68_complex_long_104_schema_and_child_insert_match_oracle()
    {
        // evidence/r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb (50cf0fcf65.a1, pgcx0 -> pgcx1)
        byte[] pgcx0 = ReadR63Handle(R68EditRelPath, "pgcx0");
        byte[] pgcx1 = ReadR63Handle(R68EditRelPath, "pgcx1");

        Guid tagsGuid = ExtractFlatTableGuid(pgcx1, "Tags");
        Guid numsGuid = ExtractFlatTableGuid(pgcx1, "Nums");
        Guid attsGuid = ExtractFlatTableGuid(pgcx1, "Atts");

        using var s = new Session(pgcx0);
        ulong t = ReadObjectDates(pgcx1, "T").CreateBits;

        SchemaOutcome tagsOut = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao, ComplexFlatGuid: tagsGuid),
            t);
        Assert.True(tagsOut.Succeeded, tagsOut.Refused?.NotWritten ?? tagsOut.Accepted.Detail);
        s.SyncExtent();

        SchemaOutcome numsOut = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Nums", NewFieldType.ComplexLong), SchemaRoute.Dao, ComplexFlatGuid: numsGuid),
            t);
        Assert.True(numsOut.Succeeded, numsOut.Refused?.NotWritten ?? numsOut.Accepted.Detail);
        s.SyncExtent();

        SchemaOutcome attsOut = s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("T", new NewField("Atts", NewFieldType.Attachment), SchemaRoute.Dao, ComplexFlatGuid: attsGuid),
            t);
        Assert.True(attsOut.Succeeded, attsOut.Refused?.NotWritten ?? attsOut.Accepted.Detail);
        s.SyncExtent();

        Assert.Equal(MutationOpen.None, s.Workspace.PublishCloseCommit(s.Cache).Open);
        s.SyncExtent();
        Assert.Equal(65UL, s.Pages);

        // Compare Nums flat table layout & MSysComplexColumns against pgcx1.
        CatalogSnapshot actualCat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry tEntry = actualCat.LocalTables(D).Single(e => e.Name == "T");
        IReadOnlyList<ComplexColumnInfo> cxCols = ComplexColumnsCatalog.ReadForTable(s.Cache, D, actualCat, s.Pages, tEntry.Id, out string? cxFail)!;
        Assert.Null(cxFail);
        ComplexColumnInfo numsInfo = cxCols.Single(c => c.ColumnName == "Nums");
        Assert.Equal(ComplexColumnsCatalog.ComplexTypeLongObjectId, numsInfo.ComplexTypeObjectId);
        Assert.Equal(104, numsInfo.DaoComplexType);

        TableDefinition actualFlatNums = OpenTableDef(s, numsInfo.FlatTableName);
        using (var oracleFile = new MemoryDatabaseFile(pgcx1, D.PageSize))
        {
            var oracleCache = new PageCache(oracleFile, oracleFile.Incarnation, D.PageSize, 64);
            CatalogSnapshot oracleCat = CatalogBootstrap.Open(oracleCache, D, oracleFile.PageCount, out _, readProperties: true)!;
            CatalogEntry oracleNumsEntry = oracleCat.Entries.Single(e => e.Name == numsInfo.FlatTableName);
            TableDefSegmentView oracleSeg = TableDefSegmentView.Open((uint)oracleNumsEntry.Id, p => CopyPage(oracleCache, p), D, 16, out _)!;
            TableDefinition oracleFlatNums = TableDefDecoder.Decode(oracleSeg, (uint)oracleNumsEntry.Id, D, out _)!;

            Assert.Equal(oracleFlatNums.MaxColumns, actualFlatNums.MaxColumns);
            Assert.Equal(oracleFlatNums.VariableColumns, actualFlatNums.VariableColumns);
            Assert.Equal(oracleFlatNums.Columns.Count, actualFlatNums.Columns.Count);
            for (int i = 0; i < oracleFlatNums.Columns.Count; i++)
            {
                ColumnDescriptor oc = oracleFlatNums.Columns[i];
                ColumnDescriptor ac = actualFlatNums.Columns[i];
                Assert.Equal(oc.Name, ac.Name);
                Assert.Equal(oc.TypeCode, ac.TypeCode);
                Assert.Equal(oc.PhysicalNumber, ac.PhysicalNumber);
                Assert.Equal(oc.VariableIndex, ac.VariableIndex);
                Assert.Equal(oc.Flags, ac.Flags);
                Assert.Equal(oc.ExtendedFlags, ac.ExtendedFlags);
                Assert.Equal(oc.FixedOffset, ac.FixedOffset);
                Assert.Equal(oc.Length, ac.Length);
            }
            Assert.Equal(oracleFlatNums.LogicalIndexes.Count, actualFlatNums.LogicalIndexes.Count);
        }

        // Verify EditFrame can insert and read a child row on the 104 flat table (Value is fixed Long, FK/ID are variable Longs).
        using MutationSemantics sem = MutationSemantics.Compile(numsInfo.FlatTableName, actualFlatNums, null, NoTestRules.Instance, D.IndexDescriptor);
        var editCtx = new TableEditContext(
            sem,
            new StoredUniqueProbe(s.Cache, D, actualFlatNums, s.Pages),
            7177,
            hasRelationships: false,
            footprints: new TableFootprints(s.Cache, D, actualFlatNums, s.Pages));
        using var cur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, actualFlatNums, s.Pages, 1, out _)!;
        using var frame = new EditFrame(editCtx, cur, s.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        frame.AssignNative(actualFlatNums.Columns.Single(c => c.Name == "T_Nums"), new NativeValue(NativeKind.Long) { Integer = 1 });
        frame.AssignNative(actualFlatNums.Columns.Single(c => c.Name == "_Nums"), new NativeValue(NativeKind.Long) { Integer = 1 });
        ColumnDescriptor valCol = actualFlatNums.Columns.Single(c => c.Name == "Value");
        frame.AssignNative(valCol, new NativeValue(NativeKind.Long) { Integer = 42 });
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail);
        s.SyncExtent();

        using var verifyCur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, actualFlatNums, s.Pages, 1, out _)!;
        Assert.Equal(MoveOutcome.Moved, verifyCur.MoveFirst());
        Assert.Equal(42L, verifyCur.Read(valCol).Value.Integer);
    }

    [Fact]
    public void R_q68_appendonly_toggle_persistence_and_metadata_match_pgh1_and_pgh2()
    {
        // evidence/r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb (50cf0fcf65.a1, pgh0 -> pgh1 -> pgh2)
        byte[] pgh0 = ReadR63Handle(R68EditRelPath, "pgh0");
        byte[] pgh1 = ReadR63Handle(R68EditRelPath, "pgh1");
        byte[] pgh2 = ReadR63Handle(R68EditRelPath, "pgh2");

        // Verify pgh1 (AppendOnly=True after 3 UPDATEs) and pgh2 (AppendOnly=False) metadata.
        foreach ((byte[] snap, bool expectedAppendOnly) in new[] { (pgh1, true), (pgh2, false) })
        {
            using var f = new MemoryDatabaseFile(snap, D.PageSize);
            var c = new PageCache(f, f.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat = CatalogBootstrap.Open(c, D, f.PageCount, out _, readProperties: true)!;
            CatalogEntry hEntry = cat.LocalTables(D).Single(e => e.Name == "H");
            PropertyBlob blob = PropertyBlob.Read(hEntry.Properties!, out _)!;
            StoredProperty ao = blob.Map(PropertySectionKind.ColumnValues, "M")!.Properties.Single(p => p.Name == "AppendOnly");
            Assert.Equal(expectedAppendOnly, PropertyBlob.Decode(ao).Boolean);
            Assert.Null(blob.Map(PropertySectionKind.ColumnValues, "S")?.Properties.FirstOrDefault(p => p.Name == "AppendOnly"));
        }

        // Toggle True on pgh0 -> write 3 versioned updates -> toggle False.
        using var s = new Session(pgh0);
        SchemaOutcome aoTrue = s.Writer().SetFieldAppendOnly(s.Workspace, "H", "M", appendOnly: true, 0x40E6A0E0F2520000UL);
        Assert.True(aoTrue.Succeeded, aoTrue.Refused?.NotWritten ?? aoTrue.Accepted.Detail);
        s.SyncExtent();

        CatalogSnapshot catAfterTrue = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry hAfterTrue = catAfterTrue.LocalTables(D).Single(e => e.Name == "H");
        PropertyBlob blobAfterTrue = PropertyBlob.Read(hAfterTrue.Properties!, out _)!;
        Assert.True(PropertyBlob.Decode(blobAfterTrue.Map(PropertySectionKind.ColumnValues, "M")!.Properties.Single(p => p.Name == "AppendOnly")).Boolean);

        TableDefinition hDef = OpenTableDef(s, "H");
        ColumnDescriptor mCol = hDef.Columns.Single(c => c.Name == "M");
        foreach (string val in new[] { "v2", "v3", "v4" })
        {
            using var ws = new TransactionCoordinator(new LockerId(2)) { Publisher = new FileTarget(s.File), Clock = static () => TimeSpan.Zero };
            var src = new PageSource(s.Cache, ws);
            using var cur = PopulationCursor.Open(src, D, hDef, s.Pages, forwardOnly: false, out _)!;
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            using MutationSemantics sem = MutationSemantics.Compile("H", hDef, blobAfterTrue, NoTestRules.Instance, D.IndexDescriptor);
            var ctx = new TableEditContext(
                sem,
                new StoredUniqueProbe(s.Cache, D, hDef, s.Pages),
                7177,
                hasRelationships: false,
                footprints: new TableFootprints(s.Cache, D, hDef, s.Pages));
            using var frame = new EditFrame(ctx, cur, ws);
            Assert.True(frame.Edit().Succeeded);
            frame.AssignNative(mCol, new NativeValue(NativeKind.Text) { Text = val });
            Assert.True(frame.Update().Succeeded);
            s.Cache.NoteExtent(s.File.PageCount);
            s.SyncExtent();
        }

        // Verify AppendOnly -> False persists cleanly.
        SchemaOutcome aoFalse = s.Writer().SetFieldAppendOnly(s.Workspace, "H", "M", appendOnly: false, 0x40E6A0E0F2520000UL);
        Assert.True(aoFalse.Succeeded, aoFalse.Refused?.NotWritten ?? aoFalse.Accepted.Detail);
        s.SyncExtent();
        Assert.Equal(MutationOpen.None, s.Workspace.PublishCloseCommit(s.Cache).Open);
        s.SyncExtent();

        CatalogSnapshot catAfterFalse = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry hAfterFalse = catAfterFalse.LocalTables(D).Single(e => e.Name == "H");
        PropertyBlob blobAfterFalse = PropertyBlob.Read(hAfterFalse.Properties!, out _)!;
        Assert.False(PropertyBlob.Decode(blobAfterFalse.Map(PropertySectionKind.ColumnValues, "M")!.Properties.Single(p => p.Name == "AppendOnly")).Boolean);
    }

    [Fact]
    public void R_q68_adox_autogenerate_and_required_columns_match_pga1_byte_exact()
    {
        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (4081d67d77.a1, pga0 -> pga1)
        byte[] pga0 = ReadR63Handle(R68AdoxRelPath, "pga0");
        byte[] pga1 = ReadR63Handle(R68AdoxRelPath, "pga1");

        (ulong ax1Create, ulong ax1Update) = ReadObjectDates(pga1, "AX1");
        (ulong ax2Create, ulong ax2Update) = ReadObjectDates(pga1, "AX2");
        (ulong ax3Create, ulong ax3Update) = ReadObjectDates(pga1, "AX3");

        using var s = new Session(pga0);
        s.Create(
            new CreateTableRequest(
                "AX1",
                [
                    new NewField("ID", NewFieldType.Counter),
                    new NewField("S", NewFieldType.Text, Size: 10, Required: true, UnicodeCompression: true),
                ],
                SchemaRoute.Ado,
                IsAdox: true),
            ax1Create,
            ax1Update);

        s.Create(
            new CreateTableRequest(
                "AX2",
                [
                    new NewField("ID", NewFieldType.Long, Required: true),
                    new NewField("G", NewFieldType.Guid, AutoGenerateGuid: true),
                ],
                SchemaRoute.Ado,
                IsAdox: true),
            ax2Create,
            ax2Update);

        s.Create(
            new CreateTableRequest(
                "AX3",
                [
                    new NewField("ID", NewFieldType.Long, Required: true),
                    new NewField("H", NewFieldType.Guid, Required: true),
                ],
                SchemaRoute.Ado,
                IsAdox: true),
            ax3Create,
            ax3Update);

        Assert.Equal(MutationOpen.None, s.Workspace.PublishCloseCommit(s.Cache).Open);
        s.SyncExtent();
        Assert.Equal((ulong)(pga1.Length / D.PageSize), s.Pages);

        // Page-by-page byte comparison against pga1: verify pages 42..48 (AX1..AX3 TDEFs + shared page 44 LvProp), page 0 counters, page 1, and page 6.
        byte[] actual = s.File.Snapshot();
        for (int pg = 42; pg < 49; pg++)
        {
            ReadOnlySpan<byte> expPage = pga1.AsSpan(pg * D.PageSize, D.PageSize);
            ReadOnlySpan<byte> actPage = actual.AsSpan(pg * D.PageSize, D.PageSize);
            Assert.True(expPage.SequenceEqual(actPage), $"pga1 page {pg} byte mismatch");
        }
        Assert.Equal(pga1[3584..3588], actual[3584..3588]);
        Assert.True(pga1.AsSpan(1 * D.PageSize, D.PageSize).SequenceEqual(actual.AsSpan(1 * D.PageSize, D.PageSize)), "pga1 page 1 mismatch");
        Assert.True(pga1.AsSpan(6 * D.PageSize, D.PageSize).SequenceEqual(actual.AsSpan(6 * D.PageSize, D.PageSize)), "pga1 page 6 mismatch");

        // Verify EditFrame insert on AX1 (AutoNumber), AX2 (AutoGenerate GenGUID()), and AX3 (3314 FieldRequired).
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        TextSortOrder sortOrder = DatabaseHeader.Decode(actual.AsSpan(0, D.PageSize), D).SortOrder;
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(sortOrder), ExpressionUse.Query));

        void CheckInsert(string tableName, Action<EditFrame, TableDefinition> assign, bool expectSuccess, int? expectError)
        {
            CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == tableName);
            TableDefinition td = OpenTableDef(s, tableName);
            PropertyBlob? blob = entry.Properties is { Length: > 0 } ? PropertyBlob.Read(entry.Properties, out _) : null;
            using MutationSemantics sem = MutationSemantics.Compile(tableName, td, blob, binder, D.IndexDescriptor);
            var ctx = new TableEditContext(
                sem,
                new StoredUniqueProbe(s.Cache, D, td, s.Pages),
                7177,
                hasRelationships: false,
                footprints: new TableFootprints(s.Cache, D, td, s.Pages));
            using var ws = new TransactionCoordinator(new LockerId(2)) { Publisher = new FileTarget(s.File), Clock = static () => TimeSpan.Zero };
            using var cur = TableCursor.Open(new PageSource(s.Cache, ws), D, td, s.Pages, 1, out _)!;
            using var fr = new EditFrame(ctx, cur, ws);
            Assert.True(fr.AddNew().Succeeded);
            assign(fr, td);
            UpdateOutcome o = fr.Update();
            Assert.Equal(expectSuccess, o.Succeeded);
            if (expectError is { } err)
            {
                Assert.Equal(err, o.Error?.Number);
            }
            s.Cache.NoteExtent(s.File.PageCount);
            s.SyncExtent();
        }

        CheckInsert("AX1", (fr, td) => fr.AssignNative(td.Columns.Single(c => c.Name == "S"), new NativeValue(NativeKind.Text) { Text = "a" }), true, null);
        CheckInsert("AX2", (fr, td) => fr.AssignNative(td.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = 1 }), true, null);
        CheckInsert("AX3", (fr, td) => fr.AssignNative(td.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = 1 }), false, 3314);

        TableDefinition ax2 = OpenTableDef(s, "AX2");
        using var ax2Cur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, ax2, s.Pages, 1, out _)!;
        Assert.Equal(MoveOutcome.Moved, ax2Cur.MoveFirst());
        NativeValue generatedGuid = ax2Cur.Read(ax2.Columns.Single(c => c.Name == "G")).Value;
        Assert.Equal(NativeKind.Guid, generatedGuid.Kind);
        Assert.NotEqual(Guid.Empty, new Guid(generatedGuid.Bytes!));
    }

    [Fact]
    public void R_q68_accdb_new_password_lifecycle_preserves_open_cursors()
    {
        // evidence/r-q68-ready-gate/cursor-percent-partial-and-requery-accdb (0e40d843b2.a1, pge0)
        byte[] pgel0 = ReadR63Handle(R68PctRelPath, "pge0");
        using var inner = new MemoryDatabaseFile([.. pgel0], D.PageSize);
        using var enc = new EncryptedDatabaseFile(inner, inner, D.PageSize, IdentityFormatPageCipher.Instance);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
        var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _, readProperties: true)!;
        TableDefinition td = OpenTableFromCache(cache, cat, "T");
        ColumnDescriptor idCol = td.Columns.Single(c => c.Name == "ID");
        ColumnDescriptor vCol = td.Columns.Single(c => c.Name == "V");

        // Hold an open PopulationCursor across NewPassword("", "pwl").
        using PopulationCursor held = PopulationCursor.Open(new PageSource(cache, ws), D, td, inner.PageCount, forwardOnly: false, out _)!;
        Assert.Equal(MoveOutcome.Moved, held.MoveFirst());
        Assert.Equal(1L, held.Read(idCol).Value.Integer);

        var mat = AgileEncryptionMaterial.CreateRandom();
        NewPasswordOutcome pwdOut = DatabasePasswordService.ChangePassword(
            cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "", "pwl", enc, mat);
        Assert.True(pwdOut.Succeeded, $"{pwdOut.ErrorNumber} {pwdOut.NotModelledTag} {pwdOut.NotModelledDetail}");

        // Held PopulationCursor survives: MoveNext reads row 2, EditFrame updates V='new'.
        Assert.Equal(MoveOutcome.Moved, held.MoveNext());
        Assert.Equal(2L, held.Read(idCol).Value.Integer);

        using (MutationSemantics sem = MutationSemantics.Compile("T", td, null, NoTestRules.Instance, D.IndexDescriptor))
        {
            var ctx = new TableEditContext(
                sem,
                new StoredUniqueProbe(cache, D, td, inner.PageCount),
                7177,
                hasRelationships: false,
                footprints: new TableFootprints(cache, D, td, inner.PageCount));
            using var frame = new EditFrame(ctx, held, ws);
            var cleanup = new List<OwnedVariant>();
            try
            {
                Assert.True(frame.Edit().Succeeded);
                Assert.True(frame.Assign(vCol, MakeBstr("new", cleanup)).Succeeded);
                UpdateOutcome upd = frame.Update();
                Assert.True(upd.Succeeded, upd.Detail);
            }
            finally
            {
                foreach (OwnedVariant ov in cleanup)
                {
                    ov.Dispose();
                }
            }
        }
        if (ws.NeedsCloseCommit(cache))
        {
            Assert.Equal(MutationOpen.None, ws.PublishCloseCommit(cache).Open);
        }

        // Post-Close reopen without password fails auth; with "pwl" succeeds and reads 'new'.
        byte[] closedBytes = inner.Snapshot();
        Assert.False(DatabaseProtection.TryAuthenticate(closedBytes.AsSpan(0, D.PageSize), "", out _, out _, out string? emptyAuthFail, D));
        Assert.NotNull(emptyAuthFail);
        Assert.True(DatabaseProtection.TryAuthenticate(closedBytes.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher authPwl, out _, D));

        using var closedFile = new MemoryDatabaseFile(closedBytes, D.PageSize);
        using var reopened = new EncryptedDatabaseFile(closedFile, closedFile, D.PageSize, authPwl);
        var reopenCache = new PageCache(reopened, reopened.Incarnation, D.PageSize, 128);
        using PopulationCursor postCur = PopulationCursor.Open(new PageSource(reopenCache), D, td, closedFile.PageCount, forwardOnly: false, out _)!;
        Assert.Equal(MoveOutcome.Moved, postCur.MoveFirst());
        Assert.Equal(MoveOutcome.Moved, postCur.MoveNext());
        Assert.Equal("new", postCur.Read(vCol).Value.Text);
    }
}
