using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 129 Track 2 ISAM/Catalog regression tests covering:
/// <list type="bullet">
///   <item><c>EditFrame</c> + <c>SameWidthWriter</c> advancing <c>TableDef.ComplexAutoNumber</c> (<c>TDEF+28</c>)
///     monotonically on insert, retaining it across delete, and never reusing deleted complex IDs
///     (<c>evidence/r-cplx-rebuild/create-cx-types</c>, <c>create-cx-attach</c>, <c>create-cx-mv-text</c>).</item>
///   <item><see cref="DatabasePasswordService.ChangePassword"/> re-masking <c>MSysObjects.Owner</c> and
///     <c>MSysACEs.SID</c> across ACCDB Agile set and clear round-trips
///     (<c>evidence/r-enc-link/create-enc-accdb-newpwd</c>,
///     <c>evidence/r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb</c>).</item>
/// </list>
/// </summary>
public sealed class Wave129ComplexAutoNumberAndAgilePasswordTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTs = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ulong FixedTsBits = BitConverter.DoubleToUInt64Bits(FixedTs.ToOADate());

    [Fact]
    public void EditFrame_advances_ComplexAutoNumber_on_insert_and_does_not_reuse_deleted_id()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using var s = new EncryptedMemorySession(empty);

        Assert.True(s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest(
                "MByte",
                [new NewField("ID", NewFieldType.Counter), new NewField("Name", NewFieldType.Text, Size: 20)],
                SchemaRoute.Sql,
                [new NewIndex("PK_MByte", ["ID"], PrimaryKey: true)]),
            FixedTsBits,
            FixedTsBits).Succeeded);
        s.Close();

        Assert.True(s.Writer().AddField(
            s.Workspace,
            new AddFieldRequest("MByte", new NewField("V", NewFieldType.ComplexByte), SchemaRoute.Dao),
            FixedTsBits).Succeeded);
        s.Close();

        // Insert row 1 and row 2 -> ComplexAutoNumber == 2, V values == [1, 2].
        RowId r1 = InsertRow(s, "p1");
        RowId r2 = InsertRow(s, "p2");
        s.Close();

        TableDefinition defAfter2 = DecodeTableDef(s, "MByte");
        Assert.Equal(2u, defAfter2.ComplexAutoNumber);

        // Simulate a table whose TDEF+28 ComplexAutoNumber is ahead of live max (e.g. after a deleted complex row
        // as in r-cplx-rebuild/create-cx-attach Att=[1,2,3,4,6] ComplexAutoNumber=6): next insert must allocate
        // ComplexAutoNumber + 1 (6) and advance TDEF+28 to 6 without reusing 3..5.
        byte[] bumped = s.Snapshot();
        int tdefOff = (int)(defAfter2.FirstPage * (ulong)D.PageSize);
        var bumpDelta = new TableDefCountsDelta(0, null, [], [], D, complexAutoNumberFloor: 5u);
        bumpDelta.Apply(bumped.AsSpan(tdefOff, D.PageSize));

        using var s2 = new EncryptedMemorySession(bumped);
        _ = InsertRow(s2, "p3");
        s2.Close();

        TableDefinition defAfter3 = DecodeTableDef(s2, "MByte");
        Assert.Equal(6u, defAfter3.ComplexAutoNumber);
        Assert.Equal(3u, defAfter3.RowCount);

        // Verify live V column values are [1, 2, 6] (never reused below stored TDEF+28).
        var liveComplexIds = new List<long>();
        using (TableCursor cur = TableCursor.Open(new PageSource(s2.Cache), D, defAfter3, s2.Pages, 0, out _)!)
        {
            ColumnDescriptor vCol = defAfter3.Columns.Single(c => c.Name == "V");
            while (!cur.Eof)
            {
                liveComplexIds.Add(cur.Read(vCol).Value.Integer);
                if (cur.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
        }
        Assert.Equal([1L, 2L, 6L], liveComplexIds);
        Assert.NotEqual(r1, r2);
    }

    [Fact]
    public void DatabasePasswordService_ChangePassword_on_Accdb_remasks_Owner_and_MSysACEs_SID_on_set_and_clear()
    {
        byte[] plain = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using var s = new EncryptedMemorySession(plain);

        // Set password "" -> "pw129".
        CatalogSnapshot cat1 = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        NewPasswordOutcome setRes = DatabasePasswordService.ChangePassword(
            s.Cache, s.Workspace, cat1, s.Pages, D, readOnly: false, exclusiveSession: true, "", "pw129", encryptedFile: s.EncryptedFile);
        Assert.True(setRes.Succeeded, setRes.NotModelledDetail ?? setRes.ErrorDescription ?? setRes.Accepted.Detail);
        s.Close();

        byte[] encSnap = s.Snapshot();
        byte[] encKs = DefaultAdminSecurity.Keystream(encSnap.AsSpan(0, D.PageSize), D);
        AssertOwnerAndAcesMatchKeystream(s.Cache, s.Pages, encKs);

        // Clear password "pw129" -> "".
        CatalogSnapshot cat2 = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        NewPasswordOutcome clearRes = DatabasePasswordService.ChangePassword(
            s.Cache, s.Workspace, cat2, s.Pages, D, readOnly: false, exclusiveSession: true, "pw129", "", encryptedFile: s.EncryptedFile);
        Assert.True(clearRes.Succeeded, clearRes.NotModelledDetail ?? clearRes.ErrorDescription ?? clearRes.Accepted.Detail);
        s.Close();

        byte[] clearSnap = s.Snapshot();
        byte[] clearKs = DefaultAdminSecurity.Keystream(clearSnap.AsSpan(0, D.PageSize), D);
        Assert.NotEqual(encKs, clearKs);
        AssertOwnerAndAcesMatchKeystream(s.Cache, s.Pages, clearKs);
    }

    private static void AssertOwnerAndAcesMatchKeystream(PageCache cache, ulong pageCount, byte[] keystream)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, pageCount, out _, readProperties: false)!;
        IReadOnlyList<SystemRow> objs = SystemTables.Read(cache, D, cat, pageCount, "MSysObjects", [("Name", NativeTypes.Text), ("Owner", NativeTypes.Binary)], out string? objFail)!;
        Assert.Null(objFail);
        SystemRow msysDb = objs.Single(r => r[0].Text == "MSysDb");
        SystemRow tables = objs.Single(r => r[0].Text == "Tables");
        Assert.Equal(DefaultAdminSecurity.Admin.ToArray(), DefaultAdminSecurity.Mask(msysDb[1].Bytes!, keystream));
        Assert.Equal(DefaultAdminSecurity.Engine.ToArray(), DefaultAdminSecurity.Mask(tables[1].Bytes!, keystream));

        IReadOnlyList<SystemRow> aces = SystemTables.Read(cache, D, cat, pageCount, "MSysACEs", [("SID", NativeTypes.Binary)], out string? aceFail)!;
        Assert.Null(aceFail);
        Assert.All(aces, r =>
        {
            byte[] unmasked = DefaultAdminSecurity.Mask(r[0].Bytes!, keystream);
            Assert.True(
                unmasked.SequenceEqual(DefaultAdminSecurity.Admin)
                || unmasked.SequenceEqual(DefaultAdminSecurity.Users)
                || unmasked.SequenceEqual(DefaultAdminSecurity.Admins)
                || unmasked.SequenceEqual(DefaultAdminSecurity.Engine),
                $"Unexpected unmasked SID {Convert.ToHexStringLower(unmasked)}");
        });
    }

    private static TableDefinition DecodeTableDef(EncryptedMemorySession s, string tableName)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, pg =>
        {
            using PagePin? p = s.Cache.Pin(pg).Pin;
            return p?.Bytes.ToArray();
        }, D, (int)s.Pages, out _)!;
        return TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
    }

    private static RowId InsertRow(EncryptedMemorySession s, string name)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, "MByte", StringComparison.OrdinalIgnoreCase));
        TableDefinition def = DecodeTableDef(s, "MByte");
        PropertyBlob? props = entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
        using MutationSemantics sem = MutationSemantics.Compile(entry.Name, def, props, NoRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 1033, hasRelationships: false, new TableFootprints(s.Cache, D, def, s.Pages));
        using TableCursor cursor = TableCursor.Open(new PageSource(s.Cache), D, def, s.Pages, 0, out _)!;
        using var frame = new EditFrame(ctx, cursor, s.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        ColumnDescriptor nameCol = def.Columns.Single(c => c.Name == "Name");
        Assert.True(frame.AssignNative(nameCol, new NativeValue(NativeKind.Text) { Text = name }).Succeeded);
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
        return upd.Change!.Inserted!.Value;
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }
    }

    private sealed class EncryptedMemorySession : IPublicationTarget, IDisposable
    {
        private readonly MemoryDatabaseFile _mem;
        public EncryptedDatabaseFile EncryptedFile { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public EncryptedMemorySession(byte[] image)
        {
            _mem = new MemoryDatabaseFile([.. image], D.PageSize);
            EncryptedFile = new EncryptedDatabaseFile(_mem, _mem, D.PageSize, IdentityFormatPageCipher.Instance);
            Cache = new PageCache(EncryptedFile, _mem.Incarnation, D.PageSize, 256);
            Pages = _mem.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return EncryptedFile;
        }

        public SchemaWriter Writer()
        {
            Pages = Math.Max(Pages, Math.Max(_mem.PageCount, Cache.KnownExtentPages));
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralSort);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(Pages, Math.Max(_mem.PageCount, Cache.KnownExtentPages));
        }

        public byte[] Snapshot() => _mem.Snapshot();

        public void Dispose() => _mem.Dispose();
    }
}
