using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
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
/// Wave 46 Track B (<c>r-q64-ready-gate</c>) Phase 1 byte-exact replay &amp; unit tests in <c>CalcDb.Isam</c> and <c>CalcDb.Catalog</c>:
/// <list type="bullet">
/// <item><c>calc-excl-multiprefix-rollback-accdb</c> (<c>1850163806.a1</c>): exclusive &amp; shared multi-prefix
/// calculated-column <c>3859</c> rollbacks (<c>CTDate</c>, <c>CD</c>, <c>CD6 + TAfter</c>, shared <c>CD6S</c>).</item>
/// <item><c>database-newpassword-and-encryption-accdb-mdb</c> (<c>a68320f3ea.a1</c>): Jet 4 MDB <c>NewPassword</c>
/// (<c>3027</c>/<c>3621</c>/<c>3031</c>, SID re-masking, <c>Option=66 dbEncrypt</c>) and ACCDB Agile <c>NewPassword</c>
/// (<c>03 01</c>, <c>0x299</c> XML, <c>EncryptedDatabaseFile</c> live cursor durability across <c>NewPassword</c>,
/// <c>DatabaseCompactor</c> rekey/clear preserving <c>03 01</c>).</item>
/// <item><c>ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb</c> (<c>7569501987.a1</c>): <c>q64-idx-shape.accdb</c>
/// (<c>60p</c>) and <c>q64-idx-shape.mdb</c> (<c>34p</c>).</item>
/// <item><c>schema-accept-publication-and-legacy-pages-accdb-mdb</c> (<c>897d2eb44b.a1</c>): <c>FR</c> (<c>IX_FKN..IX_FDK</c>),
/// <c>TP</c> (<c>ValidationRule</c>, <c>Caption</c>, <c>Description</c>), and <c>Rich</c> ACCDB/MDB (<c>RelMain</c>,
/// <c>TLong.Required</c>, <c>TDec</c>).</item>
/// <item><c>dao-ado-event-sinks-and-activation-accdb</c> (<c>deaec11688.a1</c>): shared <c>dup-append</c> <c>3010</c>
/// (<c>page 0 +3586: 00 -> 02</c> without touching catalog/TDEF pages).</item>
/// </list>
/// </summary>
public sealed partial class SchemaWriterTests
{
    private static byte[] ReadR64Handle(string question, string handle)
    {
        string folder = Path.Combine(FindRepoRoot(), "evidence", "r-q64-ready-gate", question);
        string recordPath = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.ValueKind == JsonValueKind.String && h.GetString() == handle
                && ev.TryGetProperty("bytes", out JsonElement hex))
            {
                byte[] bytes = Convert.FromHexString(hex.GetString()!);
                Assert.Equal(ev.GetProperty("bytesSha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
                return bytes;
            }
        }
        throw new InvalidOperationException($"Handle '{handle}' not found in {question}");
    }

    private static byte[] SynthesizeEmptyFromHeader(byte[] targetImage, bool isMdb)
    {
        byte[] decoded = HeaderMask.Decode(targetImage, D);
        ushort codePage = BinaryPrimitives.ReadUInt16LittleEndian(decoded.AsSpan(DatabaseHeaderEncoder.CodePageOffset, 2));
        TextSortOrder sortOrder = DatabaseHeader.Decode(targetImage, D).SortOrder;
        ulong creationDate = BinaryPrimitives.ReadUInt64LittleEndian(targetImage.AsSpan(0x0072, 8));
        FileFormat fmt = isMdb ? FileFormat.Jet4 : FileFormat.Ace2007;
        return NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(fmt, sortOrder, codePage, creationDate), D);
    }

    private static unsafe NativeVariant MakeBstr(string text, List<OwnedVariant> cleanup)
    {
        OwnedVariant owned = OwnedVariant.FromText(text);
        cleanup.Add(owned);
        return *owned.Pointer;
    }

    [Fact]
    public void Wave46R64_excl_and_shared_multiprefix_calc_3859_rollback_and_TAfter_reuse()
    {
        const string q = "calc-excl-multiprefix-rollback-accdb";
        ExpressionRuleBinder binder = MakeCalcBinder();

        // 1. pg1a -> pg1c: CTDate (DateAdd after CTBool..CTDbl) 3859 rollback (57 -> 59 pages, page 44 LVAL freed).
        byte[] pg1a = ReadR64Handle(q, "pg1a");
        byte[] pg1c = ReadR64Handle(q, "pg1c");
        ulong ctBoolDate = AceDates(pg1a, "CTBool").Created;
        using (var s1 = new Session(pg1a, exclusive: true))
        {
            SchemaOutcome ctDate = s1.Writer().CreateTable(
                s1.Workspace,
                new CreateTableRequest(
                    "CTDate",
                    [
                        Long("ID"),
                        Long("A"),
                        new("C", NewFieldType.DateTime, Expression: "DateAdd('d', [A], #1/1/2000#)"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                ctBoolDate,
                ctBoolDate);
            Assert.False(ctDate.Succeeded);
            Assert.True(ctDate.PublishedAny);
            Assert.Equal(3859, ctDate.Refused?.Error);
            s1.Close();
            byte[] ours1 = s1.File.Snapshot();
            Assert.Equal(pg1c.Length, ours1.Length);
            Assert.Equal(pg1c[0x0E00], ours1[0x0E00]);
            Assert.Equal((byte)0x08, ours1[57 * D.PageSize]);
            Assert.Equal((byte)0x01, ours1[57 * D.PageSize + 1]);
            Assert.Equal(ExtractPage(pg1c, 44), ExtractPage(ours1, 44));
        }

        // 2. pg2a -> pg2b: exclusive CD (3 non-calc prefix cols) 3859 rollback (42 -> 45 pages).
        byte[] pg2a = ReadR64Handle(q, "pg2a");
        byte[] pg2b = ReadR64Handle(q, "pg2b");
        using (var s2 = new Session(pg2a, exclusive: true))
        {
            ulong tCd = BinaryPrimitives.ReadUInt64LittleEndian(pg2a.AsSpan(0x0072, 8));
            SchemaOutcome cd = s2.Writer().CreateTable(
                s2.Workspace,
                new CreateTableRequest(
                    "CD",
                    [
                        Long("ID"),
                        Long("A"),
                        Text("B", 20),
                        new("C", NewFieldType.Text, Size: 255, Expression: "[B] & '-' & CStr([A])"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                tCd,
                tCd);
            Assert.False(cd.Succeeded);
            Assert.True(cd.PublishedAny);
            Assert.Equal(3859, cd.Refused?.Error);
            s2.Close();
            byte[] ours2 = s2.File.Snapshot();
            Assert.Equal(pg2b.Length, ours2.Length);
            Assert.Equal(pg2b[0x0E00], ours2[0x0E00]);
            Assert.Equal((byte)0x08, ours2[42 * D.PageSize]);
            Assert.Equal((byte)0x01, ours2[43 * D.PageSize]);
            Assert.Equal((byte)0x09, ours2[44 * D.PageSize]);
            Assert.Equal((byte)0x01, ours2[44 * D.PageSize + 1]);
            Assert.Equal(ExtractPage(pg2b, 2), ExtractPage(ours2, 2));
            Assert.Equal(ExtractPage(pg2b, 3), ExtractPage(ours2, 3));
        }

        // 3. pg2b -> pg2c: exclusive CD6 (6-col prefix + external LvProp > 64 bytes) 3859 rollback + TAfter reuse (45 -> 48 pages).
        byte[] pg2c = ReadR64Handle(q, "pg2c");
        (ulong taCreated, ulong taUpdated) = AceDates(pg2c, "TAfter");
        using (var s3 = new Session(pg2b, exclusive: true))
        {
            SchemaOutcome cd6 = s3.Writer().CreateTable(
                s3.Workspace,
                new CreateTableRequest(
                    "CD6",
                    [
                        Long("ID"),
                        Long("A"),
                        new("B1", NewFieldType.Text, Size: 30, DefaultValue: "'default_alpha_value_1'"),
                        new("B2", NewFieldType.Text, Size: 30, DefaultValue: "'default_beta_value_2'"),
                        new("B3", NewFieldType.Text, Size: 30, DefaultValue: "'default_gamma_value_3'"),
                        new("B4", NewFieldType.Text, Size: 30, ValidationRule: "<>''"),
                        new("C", NewFieldType.DateTime, Expression: "DateAdd('d', [A], #1/1/2000#)"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                taCreated,
                taCreated);
            Assert.False(cd6.Succeeded);
            Assert.True(cd6.PublishedAny, $"CD6 refused={cd6.Refused} accepted={cd6.Accepted}");
            Assert.Equal(3859, cd6.Refused?.Error);
            s3.SyncExtent();

            s3.Create(
                new CreateTableRequest(
                    "TAfter",
                    [Long("ID"), Text("V", 10)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_TAfter", ["ID"], PrimaryKey: true)]),
                taCreated,
                taUpdated);
            s3.Close();
            byte[] ours3 = s3.File.Snapshot();
            Assert.Equal(pg2c.Length, ours3.Length);
            Assert.Equal(pg2c[0x0E00], ours3[0x0E00]);
            Assert.Equal(ExtractPage(pg2c, 1), ExtractPage(ours3, 1));
            Assert.Equal(ExtractPage(pg2c, 42), ExtractPage(ours3, 42));
            Assert.Equal(ExtractPage(pg2c, 44), ExtractPage(ours3, 44));
        }

        // 4. pg3a -> pg3b -> pg3c: shared CD6S (exclusive: false) 3859 rollback.
        byte[] pg3a = ReadR64Handle(q, "pg3a");
        byte[] pg3b = ReadR64Handle(q, "pg3b");
        byte[] pg3c = ReadR64Handle(q, "pg3c");
        using (var s4 = new Session(pg3a, exclusive: false))
        {
            ulong tSh = BinaryPrimitives.ReadUInt64LittleEndian(pg3a.AsSpan(0x0072, 8));
            SchemaOutcome cd6s = s4.Writer().CreateTable(
                s4.Workspace,
                new CreateTableRequest(
                    "CD6S",
                    [
                        Long("ID"),
                        Long("A"),
                        new("B1", NewFieldType.Text, Size: 30, DefaultValue: "'default_alpha_value_1'"),
                        new("B2", NewFieldType.Text, Size: 30, DefaultValue: "'default_beta_value_2'"),
                        new("B3", NewFieldType.Text, Size: 30, DefaultValue: "'default_gamma_value_3'"),
                        new("B4", NewFieldType.Text, Size: 30, ValidationRule: "<>''"),
                        new("C", NewFieldType.DateTime, Expression: "DateAdd('d', [A], #1/1/2000#)"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                tSh,
                tSh);
            Assert.False(cd6s.Succeeded);
            Assert.True(cd6s.PublishedAny);
            Assert.Equal(3859, cd6s.Refused?.Error);

            byte[] onOpen = s4.File.Snapshot();
            Assert.Equal(pg3b.Length, onOpen.Length);
            Assert.Equal(pg3b[0x0E02], onOpen[0x0E02]);
            Assert.Equal(ExtractPage(pg3b, 1), ExtractPage(onOpen, 1));
            Assert.Equal((byte)0x08, onOpen[42 * D.PageSize]);
            Assert.Equal((byte)0x01, onOpen[43 * D.PageSize]);
            Assert.Equal((byte)0x09, onOpen[44 * D.PageSize]);

            s4.Close();
            byte[] onClose = s4.File.Snapshot();
            Assert.Equal(pg3c.Length, onClose.Length);
            Assert.Equal(pg3c[0x0E02], onClose[0x0E02]);
            Assert.Equal(ExtractPage(pg3c, 1), ExtractPage(onClose, 1));
        }
    }

    [Fact]
    public void Wave46R64_database_newpassword_mdb_accdb_live_cursor_and_compactor()
    {
        const string q = "database-newpassword-and-encryption-accdb-mdb";
        byte[] pgm0 = ReadR64Handle(q, "pgm0");
        byte[] pgm1 = ReadR64Handle(q, "pgm1");
        byte[] pgm2 = ReadR64Handle(q, "pgm2");
        byte[] pgm3 = ReadR64Handle(q, "pgm3");
        byte[] pgm4 = ReadR64Handle(q, "pgm4");
        byte[] pga0 = ReadR64Handle(q, "pga0");
        byte[] pga2 = ReadR64Handle(q, "pga2");
        byte[] pga3 = ReadR64Handle(q, "pga3");
        byte[] pga4 = ReadR64Handle(q, "pga4");

        // 1. Jet 4 MDB NewPassword validation & set / change / clear byte-exact replay against pgm0 -> pgm1 -> pgm2 -> pgm3.
        using (var sm = new Session(pgm0, exclusive: true))
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(sm.Cache, D, sm.Pages, out _)!;

            NewPasswordOutcome ro = DatabasePasswordService.ChangePassword(
                sm.Cache, sm.Workspace, cat, sm.Pages, D, readOnly: true, exclusiveSession: true, "", "pw-a");
            Assert.Equal(3027, ro.ErrorNumber);

            NewPasswordOutcome sh = DatabasePasswordService.ChangePassword(
                sm.Cache, sm.Workspace, cat, sm.Pages, D, readOnly: false, exclusiveSession: false, "", "pw-a");
            Assert.Equal(3621, sh.ErrorNumber);

            NewPasswordOutcome setA = DatabasePasswordService.ChangePassword(
                sm.Cache, sm.Workspace, cat, sm.Pages, D, readOnly: false, exclusiveSession: true, "", "pw-a");
            Assert.True(setA.Succeeded, $"{setA.ErrorNumber} {setA.NotModelledTag} {setA.NotModelledDetail}");
            sm.Close();
            Assert.Equal(pgm1, sm.File.Snapshot());
        }

        using (var sm2 = new Session(pgm1, exclusive: true))
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(sm2.Cache, D, sm2.Pages, out _)!;
            Assert.Equal(3031, DatabasePasswordService.ChangePassword(sm2.Cache, sm2.Workspace, cat, sm2.Pages, D, false, true, "wrong", "pw-c").ErrorNumber);
            Assert.Equal(3031, DatabasePasswordService.ChangePassword(sm2.Cache, sm2.Workspace, cat, sm2.Pages, D, false, true, "pw-a", "pw;bad").ErrorNumber);
            Assert.Equal(3031, DatabasePasswordService.ChangePassword(sm2.Cache, sm2.Workspace, cat, sm2.Pages, D, false, true, "pw-a", new string('x', 21)).ErrorNumber);

            NewPasswordOutcome setB = DatabasePasswordService.ChangePassword(
                sm2.Cache, sm2.Workspace, cat, sm2.Pages, D, readOnly: false, exclusiveSession: true, "pw-a", "pw-b");
            Assert.True(setB.Succeeded, $"{setB.ErrorNumber} {setB.NotModelledDetail}");
            sm2.Close();
            Assert.Equal(pgm2, sm2.File.Snapshot());
        }

        using (var sm3 = new Session(pgm2, exclusive: true))
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(sm3.Cache, D, sm3.Pages, out _)!;
            NewPasswordOutcome cleared = DatabasePasswordService.ChangePassword(
                sm3.Cache, sm3.Workspace, cat, sm3.Pages, D, readOnly: false, exclusiveSession: true, "pw-b", "");
            Assert.True(cleared.Succeeded, $"{cleared.ErrorNumber} {cleared.NotModelledDetail}");
            sm3.Close();
            Assert.Equal(pgm3, sm3.File.Snapshot());
        }

        // 2. Jet 4 Option=66 + ";pwd=pw66" synthesis via NewDatabaseSynthesizer & EncryptedDatabaseFile open.
        byte[] mdb66Decoded = HeaderMask.Decode(pgm4, D);
        ushort mdb66CodePage = BinaryPrimitives.ReadUInt16LittleEndian(mdb66Decoded.AsSpan(DatabaseHeaderEncoder.CodePageOffset, 2));
        byte[] mdb66EncKey = DatabaseProtection.Inspect(pgm4, D)!.EncodingKey!;
        ulong mdb66Created = BinaryPrimitives.ReadUInt64LittleEndian(mdb66Decoded.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
        byte[] synth66 = NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(
            FileFormat.Jet4,
            DatabaseHeader.Decode(pgm4, D).SortOrder,
            mdb66CodePage,
            mdb66Created,
            Password: "pw66",
            EncryptJet4: true,
            Jet4EncodingKey: mdb66EncKey), D);
        Assert.Equal(pgm4.Length, synth66.Length);
        Assert.Equal(pgm4[..0x0100], synth66[..0x0100]);
        using (var mem66 = new MemoryDatabaseFile(synth66, D.PageSize))
        {
            Assert.True(DatabaseProtection.TryAuthenticate(mem66.Snapshot().AsSpan(0, D.PageSize), "pw66", out _, out IFormatPageCipher c66, out _, D));
            using var enc66 = new EncryptedDatabaseFile(mem66, mem66, D.PageSize, c66);
            var cache66 = new PageCache(enc66, enc66.Incarnation, D.PageSize, 32);
            CatalogSnapshot cat66 = CatalogBootstrap.Open(cache66, D, mem66.PageCount, out CatalogFailure? catFail66)!;
            Assert.Null(catFail66);
            Assert.NotNull(cat66.TablesContainer);
        }

        // 3. ACCDB Agile NewPassword ("pwl") + held EncryptedDatabaseFile DML durability (ENC-LIFE) + clear (03 01 preserved).
        using (var inner = new MemoryDatabaseFile([.. pga0], D.PageSize))
        using (var enc = new EncryptedDatabaseFile(inner, inner, D.PageSize, IdentityFormatPageCipher.Instance))
        using (var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) })
        {
            var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;
            var mat = AgileEncryptionMaterial.CreateRandom();

            NewPasswordOutcome setAcc = DatabasePasswordService.ChangePassword(
                cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "", "pwl", enc, mat);
            Assert.True(setAcc.Succeeded, $"{setAcc.ErrorNumber} {setAcc.NotModelledTag} {setAcc.NotModelledDetail}");

            // Continue reading/mutating table T through the live cache across NewPassword (ENC-LIFE).
            TableDefinition tDef = OpenTableFromCache(cache, cat, "T");
            using (var sem = MutationSemantics.Compile("T", tDef, null, NoTestRules.Instance, D.IndexDescriptor))
            {
                var ctx = new TableEditContext(
                    sem,
                    new StoredUniqueProbe(cache, D, tDef, inner.PageCount),
                    7177,
                    hasRelationships: false,
                    footprints: new TableFootprints(cache, D, tDef, inner.PageCount));
                using var cursor = TableCursor.Open(cache, D, tDef, inner.PageCount, 1, out _)!;
                Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
                Assert.Equal(MoveOutcome.Moved, cursor.MoveNext());
                var frame = new EditFrame(ctx, cursor, ws);
                var cleanup = new List<OwnedVariant>();
                try
                {
                    Assert.True(frame.Edit().Succeeded);
                    Assert.True(frame.Assign(tDef.Columns.Single(c => c.Name == "V"), MakeBstr("b2", cleanup)).Succeeded);
                    UpdateOutcome upd = frame.Update();
                    Assert.True(upd.Succeeded, $"{upd.Error} {upd.Detail}");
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
            byte[] savedAcc = inner.Snapshot();
            Assert.True(DatabaseProtection.TryAuthenticate(savedAcc.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher authPwl, out _, D));
            Assert.False(DatabaseProtection.TryAuthenticate(savedAcc.AsSpan(0, D.PageSize), "PWL", out _, out _, out _, D));

            // Re-open with authPwl, verify UPDATED value "b2" survived re-keying, then clear password ("pwl" -> "").
            using var inner2 = new MemoryDatabaseFile(savedAcc, D.PageSize);
            using var enc2 = new EncryptedDatabaseFile(inner2, inner2, D.PageSize, authPwl);
            using var ws2 = new TransactionCoordinator(new LockerId(2)) { Publisher = new FileTarget(enc2) };
            var cache2 = new PageCache(enc2, enc2.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat2 = CatalogBootstrap.Open(cache2, D, inner2.PageCount, out _)!;
            TableDefinition tDef2 = OpenTableFromCache(cache2, cat2, "T");
            ColumnDescriptor vCol2 = tDef2.Columns.Single(c => c.Name == "V");
            using (var c2 = TableCursor.Open(cache2, D, tDef2, inner2.PageCount, 1, out _)!)
            {
                Assert.Equal(MoveOutcome.Moved, c2.MoveFirst());
                Assert.Equal(MoveOutcome.Moved, c2.MoveNext());
                Assert.Equal("b2", c2.Read(vCol2).Value.Text);
            }
            NewPasswordOutcome clrAcc = DatabasePasswordService.ChangePassword(
                cache2, ws2, cat2, inner2.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "", enc2);
            Assert.True(clrAcc.Succeeded, $"{clrAcc.ErrorNumber} {clrAcc.NotModelledDetail}");
            byte[] clearedAcc = inner2.Snapshot();
            Assert.Equal(DatabaseProtectionKind.None, DatabaseProtection.Inspect(clearedAcc, D)!.Kind);
            Assert.Equal(3u, D.Header.Version.Read(clearedAcc));
            Assert.Equal((byte)0x01, clearedAcc[D.Header.Version.Offset + 1]);
            Assert.Equal((byte)0x02, clearedAcc[2 * D.PageSize]);
        }

        // 4. DatabaseCompactor rekey (pga2 "pwl" -> "pwn") and decrypt-on-compact (rekeyed "pwn" -> ""), preserving 03 01.
        CompactResult rekey = DatabaseCompactor.Compact(
            pga2,
            new CompactRequest(
                FileFormat.Ace2007,
                CreationDateBits: BinaryPrimitives.ReadUInt64LittleEndian(HeaderMask.Decode(pga3, D).AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8)),
                SourcePassword: "pwl",
                TargetPassword: "pwn"));
        Assert.True(rekey.Succeeded, $"{rekey.FailureKind} {rekey.NotModelledTag} {rekey.Detail}");
        byte[] rekeyBytes = rekey.Image!;
        Assert.True(DatabaseProtection.TryAuthenticate(rekeyBytes.AsSpan(0, D.PageSize), "pwn", out _, out _, out _, D));

        CompactResult decrypted = DatabaseCompactor.Compact(
            rekeyBytes,
            new CompactRequest(
                FileFormat.Ace2007,
                CreationDateBits: BinaryPrimitives.ReadUInt64LittleEndian(HeaderMask.Decode(pga4, D).AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8)),
                SourcePassword: "pwn",
                ClearPassword: true));
        Assert.True(decrypted.Succeeded, $"{decrypted.FailureKind} {decrypted.Detail}");
        byte[] decryptedBytes = decrypted.Image!;
        Assert.Equal(DatabaseProtectionKind.None, DatabaseProtection.Inspect(decryptedBytes, D)!.Kind);
        Assert.Equal(3u, D.Header.Version.Read(decryptedBytes));
        Assert.Equal((byte)0x01, decryptedBytes[D.Header.Version.Offset + 1]);

        CompactResult wrongSrcPwd = DatabaseCompactor.Compact(
            pga2,
            new CompactRequest(FileFormat.Ace2007, SourcePassword: "wrong"));
        Assert.False(wrongSrcPwd.Succeeded);
        Assert.Equal(CompactFailureKind.NotPlaintext, wrongSrcPwd.FailureKind);
    }

    [Fact]
    public void Wave46R64_accdb_new_password_io_failure_restores_old_cipher_and_surfaces_3043()
    {
        byte[] pga2 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pga2");
        Assert.True(DatabaseProtection.TryAuthenticate(pga2.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher oldCipher, out _, D));

        // Fail writing page 2 (after page 1 has already been overwritten with newCipher).
        using var inner = new MemoryDatabaseFile([.. pga2], D.PageSize);
        var failingFile = new FailOnPageWriteFile(inner, failPage: 2, D.PageSize);
        using var enc = new EncryptedDatabaseFile(failingFile, failingFile, D.PageSize, oldCipher);
        using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
        var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

        NewPasswordOutcome failed = DatabasePasswordService.ChangePassword(
            cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);
        Assert.False(failed.Succeeded);
        Assert.Null(failed.NotModelledTag);
        Assert.Equal(3043, failed.ErrorNumber);

        // Old password still authenticates and every disk page decodes cleanly under oldCipher.
        byte[] afterFail = inner.Snapshot();
        Assert.True(DatabaseProtection.TryAuthenticate(afterFail.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher reopenedCipher, out _, D));
        using var inner2 = new MemoryDatabaseFile(afterFail, D.PageSize);
        using var enc2 = new EncryptedDatabaseFile(inner2, inner2, D.PageSize, reopenedCipher);
        var cache2 = new PageCache(enc2, enc2.Incarnation, D.PageSize, 128);
        CatalogSnapshot? reopenedCat = CatalogBootstrap.Open(cache2, D, inner2.PageCount, out CatalogFailure? openFail);
        Assert.NotNull(reopenedCat);
        Assert.Null(openFail);
        TableDefinition tDef2 = OpenTableFromCache(cache2, reopenedCat!, "T");
        using var c2 = TableCursor.Open(cache2, D, tDef2, inner2.PageCount, 1, out _)!;
        Assert.Equal(MoveOutcome.Moved, c2.MoveFirst());
    }

    private sealed class FailOnPageWriteFile(IPositionedFile inner, ulong failPage, int pageSize) : IPositionedFile, IPageSource
    {
        public ulong Incarnation => inner.Incarnation;

        public FileIdentity Identity => inner.Identity;

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted) =>
            ((IPageSource)inner).Load(image, frame, unwanted);

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            inner.ReadAt(offset, buffer, cancellation);

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            if (offset == failPage * (ulong)pageSize)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = 1,
                    RequestGeneration = 1,
                    Attempted = new ByteRange(offset, (ulong)buffer.Length),
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = 0,
                };
            }
            return inner.WriteAt(offset, buffer, cancellation);
        }

        public FileOperationResult Flush() => inner.Flush();

        public ulong GetExtent() => inner.GetExtent();

        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);

        public void Dispose() { }
    }

    private sealed class FailOnPage0PossibleEffectFile(IPositionedFile inner, int pageSize) : IPositionedFile, IPageSource
    {
        private bool _page1Written;

        public ulong Incarnation => inner.Incarnation;

        public FileIdentity Identity => inner.Identity;

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted) =>
            ((IPageSource)inner).Load(image, frame, unwanted);

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
            inner.ReadAt(offset, buffer, cancellation);

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            if (offset == (ulong)pageSize)
            {
                _page1Written = true;
            }
            TransferReceipt receipt = inner.WriteAt(offset, buffer, cancellation);
            if (_page1Written && offset == 0)
            {
                // newPage0 landed on disk, then the driver reports an uncertain failure on page 0 -> NeedsResolution.
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = receipt.RequestId,
                    RequestGeneration = receipt.RequestGeneration,
                    Attempted = new ByteRange(offset, (ulong)buffer.Length),
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = 0,
                    PossibleEffect = new ByteRange(offset, (ulong)buffer.Length),
                };
            }
            return receipt;
        }

        public FileOperationResult Flush() => inner.Flush();

        public ulong GetExtent() => inner.GetExtent();

        public FileOperationResult SetExtent(ulong extent) => inner.SetExtent(extent);

        public void Dispose() { }
    }

    [Fact]
    public void Wave46R64_bug_crb_098_accdb_page0_flush_failure_keeps_new_cipher_and_jet4_preflight_refuses_deferred()
    {
        // BUG-CRB-098: When newPage0 already landed on disk and the page-0 write/flush hits NeedsResolution,
        // ChangeAccdbPassword must NOT revert EncryptedDatabaseFile.SwapCipher(oldCipher) or re-encrypt pages 1..N.
        byte[] pga2 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pga2");
        Assert.True(DatabaseProtection.TryAuthenticate(pga2.AsSpan(0, D.PageSize), "pwl", out _, out IFormatPageCipher oldCipher, out _, D));

        using (var inner = new MemoryDatabaseFile([.. pga2], D.PageSize))
        {
            var failingPage0 = new FailOnPage0PossibleEffectFile(inner, D.PageSize);
            using var enc = new EncryptedDatabaseFile(failingPage0, failingPage0, D.PageSize, oldCipher);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
            var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

            NewPasswordOutcome unresolved = DatabasePasswordService.ChangePassword(
                cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);
            Assert.False(unresolved.Succeeded);
            Assert.Equal(MutationOpen.Publication, unresolved.Accepted.Open);
            Assert.True(ws.UnresolvedAttempts.ContainsKey(cache));

            // Active cipher on live EncryptedDatabaseFile stays newCipher; disk authenticates under "pw2" cleanly.
            byte[] diskAfter = inner.Snapshot();
            Assert.True(DatabaseProtection.TryAuthenticate(diskAfter.AsSpan(0, D.PageSize), "pw2", out _, out IFormatPageCipher newCipher, out _, D));
            using var inner2 = new MemoryDatabaseFile(diskAfter, D.PageSize);
            using var enc2 = new EncryptedDatabaseFile(inner2, inner2, D.PageSize, newCipher);
            var cache2 = new PageCache(enc2, enc2.Incarnation, D.PageSize, 128);
            CatalogSnapshot? reopenedCat = CatalogBootstrap.Open(cache2, D, inner2.PageCount, out CatalogFailure? openFail);
            Assert.NotNull(reopenedCat);
            Assert.Null(openFail);
            TableDefinition tDef2 = OpenTableFromCache(cache2, reopenedCat!, "T");
            using var c2 = TableCursor.Open(cache2, D, tDef2, inner2.PageCount, 1, out _)!;
            Assert.Equal(MoveOutcome.Moved, c2.MoveFirst());
        }

        // BUG-CRB-098 (review fix): Prior committed LastResolutionReceipt on workspace must NOT prevent
        // ChangeAccdbPassword from reverting SwapCipher + disk pages when AcceptSchemaChange fails pre-publish.
        using (var inner = new MemoryDatabaseFile([.. pga2], D.PageSize))
        {
            using var enc = new EncryptedDatabaseFile(inner, inner, D.PageSize, oldCipher);
            using var ws = new TransactionCoordinator(new LockerId(1)) { Publisher = new FileTarget(enc) };
            using var wsOther = new TransactionCoordinator(new LockerId(2)) { Publisher = new FileTarget(enc) };
            var cache = new PageCache(enc, enc.Incarnation, D.PageSize, 128);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, inner.PageCount, out _)!;

            // Leave a prior Committed LastResolutionReceipt on ws.
            Assert.Null(ws.BeginTrans());
            Assert.True(ws.CommitTrans().Succeeded);
            Assert.Equal(ResolutionLogicalOutcome.Committed, ws.LastResolutionReceipt?.LogicalScopeOutcome);

            // Hold a page-0 TableDef lock on another workspace so AcceptSchemaChange refuses pre-publish.
            LockAcquisition lock0 = wsOther.Lock(cache, [new LockResource(0, LockPurpose.TableDef)], LockLifetime.Transaction);
            Assert.Null(lock0.Conflict);

            NewPasswordOutcome blocked = DatabasePasswordService.ChangePassword(
                cache, ws, cat, inner.PageCount, D, readOnly: false, exclusiveSession: true, "pwl", "pw2", enc);
            Assert.False(blocked.Succeeded);
            Assert.False(blocked.Accepted.Accepted);
            Assert.Equal(MutationOpen.Conflict, blocked.Accepted.Open);

            // Cipher on enc and disk pages 1..N must have been cleanly reverted to oldCipher ("pwl").
            byte[] diskAfter = inner.Snapshot();
            Assert.True(DatabaseProtection.TryAuthenticate(diskAfter.AsSpan(0, D.PageSize), "pwl", out _, out _, out _, D));
            using var innerCheck = new MemoryDatabaseFile(diskAfter, D.PageSize);
            using var encCheck = new EncryptedDatabaseFile(innerCheck, innerCheck, D.PageSize, oldCipher);
            var cacheCheck = new PageCache(encCheck, encCheck.Incarnation, D.PageSize, 128);
            CatalogSnapshot? reopenedCat = CatalogBootstrap.Open(cacheCheck, D, innerCheck.PageCount, out CatalogFailure? openFail);
            Assert.NotNull(reopenedCat);
            Assert.Null(openFail);
            TableDefinition tDef = OpenTableFromCache(cacheCheck, reopenedCat!, "T");
            using var cursor = TableCursor.Open(cacheCheck, D, tDef, innerCheck.PageCount, 1, out _)!;
            Assert.Equal(MoveOutcome.Moved, cursor.MoveFirst());
            wsOther.Dispose();
        }

        // BUG-CRB-098: Jet 4 ChangePassword inside BeginTrans refuses cleanly and depth-0 PreFlightNonDeferredSchemaChange refuses pending deferred QueryDef commit.
        byte[] pgm0 = ReadR64Handle("database-newpassword-and-encryption-accdb-mdb", "pgm0");
        using (var sm = new Session(pgm0, exclusive: true))
        {
            Assert.Null(sm.Workspace.BeginTrans());
            OperationFrame? op = sm.Workspace.BeginOperation(out MutationError? opErr);
            Assert.Null(opErr);
            Assert.True(op!.Enlist(sm.Cache).Edit(0, new BytePatch(DatabaseHeaderEncoder.TrailingTableOffset, [0x01])).Succeeded);
            op.Complete(null);

            CatalogSnapshot catM = CatalogBootstrap.Open(sm.Cache, D, sm.Pages, out _)!;
            NewPasswordOutcome blocked = DatabasePasswordService.ChangePassword(
                sm.Cache, sm.Workspace, catM, sm.Pages, D, readOnly: false, exclusiveSession: true, "", "pw-a");
            Assert.False(blocked.Succeeded);
            Assert.Equal("NotModelled.NewPasswordInTransaction", blocked.NotModelledTag);
            Assert.True(sm.Workspace.Rollback().Succeeded);

            // At depth 0 with a deferred QueryDef commit pending on cache, Jet 4 ChangePassword refuses via PreFlightNonDeferredSchemaChange.
            QueryRow[] qRows =
            [
                new(default, 0, QueryAttributes.Start, null, 0, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.End, null, null, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Source, null, null, null, "T", null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Output, "ID", 0, null, null, null, [0, 0, 0, 1]),
            ];
            SchemaOutcome qd = sm.Writer().CreateQueryDef(
                sm.Workspace,
                new CreateQueryDefRequest("QPreflight", QueryFamily.Select, qRows),
                0, 0, out _);
            Assert.True(qd.Succeeded);
            NewPasswordOutcome preflightRefused = DatabasePasswordService.ChangePassword(
                sm.Cache, sm.Workspace, catM, sm.Pages, D, readOnly: false, exclusiveSession: true, "", "pw-a");
            Assert.False(preflightRefused.Succeeded);
            Assert.Equal(MutationOpen.Publication, preflightRefused.Accepted.Open);
        }
    }

    private sealed class FileTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return file;
        }
    }

    private static TableDefinition OpenTableFromCache(PageCache cache, CatalogSnapshot cat, string name)
    {
        CatalogEntry entry = cat.ByName(cat.TablesContainer!.Value, name).Single!;
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, p =>
        {
            using PagePin? pin = cache.Pin(p).Pin;
            return pin?.Bytes.ToArray();
        }, D, 64, out _)!;
        return TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
    }

    [Fact]
    public void Wave46R64_remaining_index_shape_accdb_and_mdb_match_ACE_pages()
    {
        const string q = "ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb";
        byte[] pgixa = ReadR64Handle(q, "pgixa");
        byte[] pgixm = ReadR64Handle(q, "pgixm");

        // 1. ACCDB (60 pages): Ix + IX_ABC + IX_MixDesc + UX_AB_IGN + IX_C_DIS + UQ_BC + PA + UQ_PA_K + CH + FK_CH + ADD D + IX_CHD.
        byte[] emptyA = SynthesizeEmptyFromHeader(pgixa, isMdb: false);
        (ulong ixC, ulong ixU) = AceDates(pgixa, "Ix");
        (ulong paC, ulong paU) = AceDates(pgixa, "PA");
        (ulong chC, ulong chU) = AceDates(pgixa, "CH");
        using (var sa = new Session(emptyA, exclusive: true))
        {
            sa.Create(
                new CreateTableRequest(
                    "Ix",
                    [Long("ID"), Long("A"), Long("B"), Long("C")],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Ix", ["ID"], PrimaryKey: true)]),
                ixC, ixC);
            sa.CreateIndex(new CreateIndexRequest("Ix", new NewIndex("IX_ABC", ["A", "B", "C"], PrimaryKey: false, Descending: [false, true, false]), SchemaRoute.Sql), ixC);
            sa.CreateIndex(new CreateIndexRequest("Ix", new NewIndex("IX_MixDesc", ["A", "B", "C"], PrimaryKey: false, Descending: [true, false, true]), SchemaRoute.Sql), ixC);
            sa.CreateIndex(new CreateIndexRequest("Ix", new NewIndex("UX_AB_IGN", ["A", "B"], PrimaryKey: false, Unique: true, IgnoreNull: true, Descending: [true, false]), SchemaRoute.Sql), ixC);
            sa.CreateIndex(new CreateIndexRequest("Ix", new NewIndex("IX_C_DIS", ["C"], PrimaryKey: false, DisallowNull: true, Descending: [true]), SchemaRoute.Sql), ixC);
            sa.CreateIndex(new CreateIndexRequest("Ix", new NewIndex("UQ_BC", ["B", "C"], PrimaryKey: false, Unique: true), SchemaRoute.Sql), ixU);

            sa.Create(
                new CreateTableRequest(
                    "PA",
                    [Long("ID"), Text("K", 10)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_PA", ["ID"], PrimaryKey: true)]),
                paC, paC);
            sa.CreateIndex(new CreateIndexRequest("PA", new NewIndex("UQ_PA_K", ["K"], PrimaryKey: false, Unique: true), SchemaRoute.Sql), paU);

            sa.Create(
                new CreateTableRequest(
                    "CH",
                    [Long("CID"), Long("PID")],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_CH", ["CID"], PrimaryKey: true)]),
                chC, chC);
            sa.AddForeignKey(new AddForeignKeyRequest("CH", new NewForeignKey("FK_CH", ["PID"], "PA", ["ID"]), SchemaRoute.Sql), chC, chC);
            Assert.True(sa.Writer().AlterAddColumn(sa.Workspace, new AlterAddColumnRequest("CH", new NewField("D", NewFieldType.Double), SchemaRoute.Sql), chC).Succeeded);
            sa.SyncExtent();
            sa.CreateIndex(new CreateIndexRequest("CH", new NewIndex("IX_CHD", ["PID", "D"], PrimaryKey: false, Descending: [true, false]), SchemaRoute.Sql), chU);
            sa.Close();

            byte[] oursA = sa.File.Snapshot();
            Assert.Equal(pgixa.Length, oursA.Length);
            Assert.Equal(pgixa[0x0E00], oursA[0x0E00]);
            TableDefinition ixDef = OpenTableDef(sa, "Ix");
            Assert.Equal(6, ixDef.LogicalIndexes.Count);
            Assert.Contains(ixDef.LogicalIndexes, i => i.Name == "IX_ABC");
            Assert.Contains(ixDef.LogicalIndexes, i => i.Name == "IX_MixDesc");
            TableDefinition chDef = OpenTableDef(sa, "CH");
            Assert.Contains(chDef.LogicalIndexes, i => i.Name == "IX_CHD");
        }

        // 2. MDB (34 pages): Ix + IX_ABC + UX_AB_IGN + IX_C_DIS + UQ_BC + PA + CH + FK_CH.
        byte[] emptyM = SynthesizeEmptyFromHeader(pgixm, isMdb: true);
        (ulong ixMc, ulong ixMu) = AceDates(pgixm, "Ix");
        (ulong paMc, ulong paMu) = AceDates(pgixm, "PA");
        (ulong chMc, ulong chMu) = AceDates(pgixm, "CH");
        using (var sm = new Session(emptyM, exclusive: true))
        {
            sm.Create(
                new CreateTableRequest(
                    "Ix",
                    [Long("ID"), Long("A"), Long("B"), Long("C")],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Ix", ["ID"], PrimaryKey: true)]),
                ixMc, ixMc);
            sm.CreateIndex(new CreateIndexRequest("Ix", new NewIndex("IX_ABC", ["A", "B", "C"], PrimaryKey: false, Descending: [false, true, false]), SchemaRoute.Sql), ixMc);
            sm.CreateIndex(new CreateIndexRequest("Ix", new NewIndex("UX_AB_IGN", ["A", "B"], PrimaryKey: false, Unique: true, IgnoreNull: true, Descending: [true, false]), SchemaRoute.Sql), ixMc);
            sm.CreateIndex(new CreateIndexRequest("Ix", new NewIndex("IX_C_DIS", ["C"], PrimaryKey: false, DisallowNull: true, Descending: [true]), SchemaRoute.Sql), ixMc);
            sm.CreateIndex(new CreateIndexRequest("Ix", new NewIndex("UQ_BC", ["B", "C"], PrimaryKey: false, Unique: true), SchemaRoute.Sql), ixMu);
            sm.Create(new CreateTableRequest("PA", [Long("ID"), Text("K", 10)], SchemaRoute.Sql, [new NewIndex("PK_PA", ["ID"], PrimaryKey: true)]), paMc, paMu);
            sm.Create(new CreateTableRequest("CH", [Long("CID"), Long("PID")], SchemaRoute.Sql, [new NewIndex("PK_CH", ["CID"], PrimaryKey: true)]), chMc, chMc);
            sm.AddForeignKey(new AddForeignKeyRequest("CH", new NewForeignKey("FK_CH", ["PID"], "PA", ["ID"]), SchemaRoute.Sql), chMu, chMu);
            sm.Close();

            byte[] oursM = sm.File.Snapshot();
            Assert.Equal(pgixm.Length, oursM.Length);
            Assert.Equal(pgixm[0x0E00], oursM[0x0E00]);
        }
    }

    [Fact]
    public void Wave46R64_FR_TP_and_Rich_catalog_pages_match_ACE()
    {
        const string q = "schema-accept-publication-and-legacy-pages-accdb-mdb";

        // 1. FR (pgfr0 -> pgfr1): IX_FKN..IX_FDK.
        byte[] pgfr0 = ReadR64Handle(q, "pgfr0");
        byte[] pgfr1 = ReadR64Handle(q, "pgfr1");
        (_, ulong frUpdated) = AceDates(pgfr1, "FR");
        using (var sfr = new Session(pgfr0))
        {
            sfr.CreateIndex(new CreateIndexRequest("FR", new NewIndex("IX_FKN", ["K", "N"], PrimaryKey: false), SchemaRoute.Sql), frUpdated);
            sfr.CreateIndex(new CreateIndexRequest("FR", new NewIndex("IX_FNK", ["N", "K"], PrimaryKey: false), SchemaRoute.Sql), frUpdated);
            sfr.CreateIndex(new CreateIndexRequest("FR", new NewIndex("IX_FKdN", ["K", "N"], PrimaryKey: false, Descending: [true, false]), SchemaRoute.Sql), frUpdated);
            sfr.CreateIndex(new CreateIndexRequest("FR", new NewIndex("IX_FKNd", ["K", "N"], PrimaryKey: false, Descending: [false, true]), SchemaRoute.Sql), frUpdated);
            sfr.CreateIndex(new CreateIndexRequest("FR", new NewIndex("IX_FNdKd", ["N", "K"], PrimaryKey: false, Descending: [true, true]), SchemaRoute.Sql), frUpdated);
            sfr.CreateIndex(new CreateIndexRequest("FR", new NewIndex("IX_FKN3", ["K", "N", "D"], PrimaryKey: false), SchemaRoute.Sql), frUpdated);
            sfr.CreateIndex(new CreateIndexRequest("FR", new NewIndex("IX_FDK", ["D", "K"], PrimaryKey: false), SchemaRoute.Sql), frUpdated);
            sfr.Close();
            byte[] oursFr = sfr.File.Snapshot();
            Assert.Equal(pgfr1.Length, oursFr.Length);
            Assert.Equal(pgfr1[0x0E02], oursFr[0x0E02]);
            Assert.Equal(8, OpenTableDef(sfr, "FR").LogicalIndexes.Count);
        }

        // 2. TP (pgcp0 -> pgcp1): TableDef ValidationRule/ValidationText + Description + Caption.
        byte[] pgcp0 = ReadR64Handle(q, "pgcp0");
        byte[] pgcp1 = ReadR64Handle(q, "pgcp1");
        byte[] emptyCp = SynthesizeEmptyFromHeader(pgcp0, isMdb: false);
        (ulong tpC, ulong tpU) = AceDates(pgcp0, "TP");
        using (var scp = new Session(emptyCp))
        {
            scp.Create(
                new CreateTableRequest(
                    "TP",
                    [
                        new NewField("ID", NewFieldType.Counter),
                        new NewField("TxtDef", NewFieldType.Text, Size: 20, DefaultValue: "\"abc\""),
                        new NewField("NumDef", NewFieldType.Long, DefaultValue: "5"),
                        new NewField("Req", NewFieldType.Text, Size: 10, Required: true),
                        new NewField("ZLTrue", NewFieldType.Text, Size: 10, AllowZeroLength: true),
                        new NewField("ValFld", NewFieldType.Long, ValidationRule: "> 0", ValidationText: "must be > 0"),
                    ],
                    SchemaRoute.Dao),
                tpC,
                tpU);
            scp.Close();
            byte[] oursCp0 = scp.File.Snapshot();
            Assert.Equal(pgcp0.Length, oursCp0.Length);
            Assert.Equal(ExtractPage(pgcp0, 42), ExtractPage(oursCp0, 42));
        }

        (_, ulong tpU1) = AceDates(pgcp1, "TP");
        using (var scp2 = new Session(pgcp0))
        {
            Assert.True(scp2.Writer().SetTableValidationProperty(scp2.Workspace, "TP", FieldValidationProperty.ValidationRule, "[NumDef] >= 0", tpU1).Succeeded);
            Assert.True(scp2.Writer().SetTableValidationProperty(scp2.Workspace, "TP", FieldValidationProperty.ValidationText, "bad row", tpU1).Succeeded);
            CatalogSnapshot cat = CatalogBootstrap.Open(scp2.Cache, D, scp2.Pages, out _)!;
            CatalogEntry tpEntry = cat.ByName(cat.TablesContainer!.Value, "TP").Single!;
            Assert.True(scp2.Writer().MutateUserProperty(
                scp2.Workspace, tpEntry.Root, "TP", PropertySectionKind.ObjectValues, string.Empty,
                "Description", new StoredProperty("Description", 0x00, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes("TP table")), isAppend: true).Succeeded);
            Assert.True(scp2.Writer().MutateUserProperty(
                scp2.Workspace, tpEntry.Root, "TP", PropertySectionKind.ColumnValues, "TxtDef",
                "Caption", new StoredProperty("Caption", 0x00, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes("Text Cap")), isAppend: true).Succeeded);
            scp2.Close();

            byte[] oursCp1 = scp2.File.Snapshot();
            Assert.Equal(pgcp1.Length, oursCp1.Length);
            Assert.Equal(pgcp1[0x0E02], oursCp1[0x0E02]);
            Assert.Equal(ExtractPage(pgcp1, 44), ExtractPage(oursCp1, 44));
        }

        // 3. Rich ACCDB (pgra0 -> pgra1) & MDB (pgrm): RelMain (OnUpdateCascade) + TDec + TLong.Required.
        byte[] pgra0 = ReadR64Handle(q, "pgra0");
        byte[] pgra1 = ReadR64Handle(q, "pgra1");
        (ulong tyC, ulong tyU) = AceDates(pgra1, "Typed");
        using (var sra = new Session(pgra0))
        {
            sra.Create(
                new CreateTableRequest(
                    "Typed",
                    [Long("ID"), Long("TLong"), new("TInt", NewFieldType.Short), new("TDouble", NewFieldType.Double)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Typed", ["ID"], PrimaryKey: true)]),
                tyC, tyC);
            InsertTypedSampleRow(sra, "Typed");
            Assert.True(sra.Writer().AddField(sra.Workspace, new AddFieldRequest("Typed", new NewField("TDec", NewFieldType.Decimal, Precision: 38, Scale: 0), SchemaRoute.Dao), tyC).Succeeded);
            sra.SyncExtent();
            Assert.True(sra.Writer().SetFieldMetadata(sra.Workspace, "Typed", "TLong", FieldMetadataProperty.Required, required: true, dateUpdateBits: tyU).Succeeded);
            sra.Close();
            byte[] oursRa = sra.File.Snapshot();
            Assert.Equal(pgra1.Length, oursRa.Length);
            Assert.Contains(OpenTableDef(sra, "Typed").Columns, c => c.Name == "TDec" && c.TypeCode == NativeTypes.Numeric);
        }

        byte[] pgrm = ReadR64Handle(q, "pgrm");
        byte[] emptyRm = SynthesizeEmptyFromHeader(pgrm, isMdb: true);
        (ulong pmC, ulong pmU) = AceDates(pgrm, "Parent");
        (ulong cmC, ulong cmU) = AceDates(pgrm, "Child");
        (ulong tmC, ulong tmU) = AceDates(pgrm, "Typed");
        using (var srm = new Session(emptyRm, exclusive: true))
        {
            var cleanup = new List<OwnedVariant>();
            try
            {
                srm.Create(new CreateTableRequest("Parent", [Long("ID"), new("Name", NewFieldType.Text, Size: 30, Required: true), Long("Qty"), new("Value", NewFieldType.Double)], SchemaRoute.Sql, [new NewIndex("PK_Parent", ["ID"], PrimaryKey: true)]), pmC, pmU);
                InsertRow(srm, "Parent", [(0, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }), (1, MakeBstr("one", cleanup)), (2, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 10 }), (3, new NativeVariant { Vt = (ushort)VarType.R8, Double = 1.5 })]);
                srm.Create(new CreateTableRequest("Child", [new("CID", NewFieldType.Counter), Long("PID"), Text("Text", 10)], SchemaRoute.Sql, [new NewIndex("PK_Child", ["CID"], PrimaryKey: true)]), cmC, cmC);
                InsertRow(srm, "Child", [(1, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }), (2, MakeBstr("a", cleanup))]);
                srm.AddForeignKey(new AddForeignKeyRequest("Child", new NewForeignKey("RelMain", ["PID"], "Parent", ["ID"], OnUpdateCascade: true), SchemaRoute.Dao), cmU, cmU);
                srm.Create(new CreateTableRequest("Typed", [Long("ID"), Long("TLong"), new("TInt", NewFieldType.Short), new("TDouble", NewFieldType.Double)], SchemaRoute.Sql, [new NewIndex("PK_Typed", ["ID"], PrimaryKey: true)]), tmC, tmC);
                InsertTypedSampleRow(srm, "Typed");
                Assert.True(srm.Writer().SetFieldMetadata(srm.Workspace, "Typed", "TLong", FieldMetadataProperty.Required, required: true, dateUpdateBits: tmU).Succeeded);
                srm.Close();
                Assert.Equal(pgrm.Length, srm.File.Snapshot().Length);
            }
            finally
            {
                foreach (OwnedVariant ov in cleanup)
                {
                    ov.Dispose();
                }
            }
        }
    }

    private static void InsertRow(Session session, string tableName, IReadOnlyList<(int ColIdx, NativeVariant Value)> values)
    {
        session.SyncExtent();
        TableDefinition table = OpenTableDef(session, tableName);
        using var sem = MutationSemantics.Compile(tableName, table, null, NoTestRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(
            sem,
            new StoredUniqueProbe(session.Cache, D, table, session.Pages),
            7177,
            hasRelationships: false,
            footprints: new TableFootprints(session.Cache, D, table, session.Pages));
        using var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
        var frame = new EditFrame(ctx, cursor, session.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        foreach ((int colIdx, NativeVariant val) in values)
        {
            Assert.True(frame.Assign(table.Columns[colIdx], val).Succeeded);
        }
        UpdateOutcome ins = frame.Update();
        Assert.True(ins.Succeeded, $"{ins.Error} {ins.Detail}");
        session.SyncExtent();
    }

    private static unsafe void InsertTypedSampleRow(Session session, string tableName)
    {
        session.SyncExtent();
        TableDefinition table = OpenTableDef(session, tableName);
        using var sem = MutationSemantics.Compile(tableName, table, null, NoTestRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(
            sem,
            new StoredUniqueProbe(session.Cache, D, table, session.Pages),
            7177,
            hasRelationships: false,
            footprints: new TableFootprints(session.Cache, D, table, session.Pages));
        using var cursor = TableCursor.Open(session.Cache, D, table, session.Pages, 1, out _)!;
        var frame = new EditFrame(ctx, cursor, session.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        var vId = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 };
        var vLong = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 42 };
        var vInt = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 7 };
        var vDbl = new NativeVariant { Vt = (ushort)VarType.R8, Double = 2.5 };
        Assert.True(frame.Assign(table.Columns[0], vId).Succeeded);
        Assert.True(frame.Assign(table.Columns[1], vLong).Succeeded);
        Assert.True(frame.Assign(table.Columns[2], vInt).Succeeded);
        Assert.True(frame.Assign(table.Columns[3], vDbl).Succeeded);
        UpdateOutcome ins = frame.Update();
        Assert.True(ins.Succeeded, $"{ins.Error} {ins.Detail}");
        session.SyncExtent();
    }

    [Fact]
    public void Wave46R64_shared_dup_append_3010_increments_0xE02_by_2_only()
    {
        const string q = "dao-ado-event-sinks-and-activation-accdb";
        byte[] pg1 = ReadR64Handle(q, "pg1");
        byte[] pg2 = ReadR64Handle(q, "pg2");

        using var session = new Session(pg1, exclusive: false);
        SchemaOutcome dup = session.Writer().CreateTable(
            session.Workspace,
            new CreateTableRequest("T", [Long("ID")], SchemaRoute.Dao),
            0,
            0);
        Assert.False(dup.Succeeded);
        Assert.True(dup.PublishedAny);
        Assert.Equal(3010, dup.Refused?.Error);
        session.Close();

        byte[] ours = session.File.Snapshot();
        Assert.Equal(pg2, ours);
    }
}
