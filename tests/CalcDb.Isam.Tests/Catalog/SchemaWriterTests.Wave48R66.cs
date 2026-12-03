using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam.Tests.Catalog;

public sealed partial class SchemaWriterTests
{
    private const string R66Card = "r-q66-ready-gate";
    private const string R66FrLuQuestion = "schema-accept-fr-and-lu-unique-accdb";
    private const string R66DupDefQuestion = "value-diff-defaults-and-dup-create-sql-accdb";
    private const string R66PropsRichQuestion = "create-props-rich-and-parameter-values-accdb";

    [Fact]
    public void R_q66_fr_040c_ix_accept_and_multi_null_leaves_match_oracle()
    {
        // evidence/r-q66-ready-gate/schema-accept-fr-and-lu-unique-accdb (216d483f43.a1 pgfr0 -> pgfr1 -> pgfr2):
        // French (0x040C) accepts 'à' and 'œ' in Text keys, builds IX_FKN3, IX_FKdN, IX_FDK byte-for-byte with ACE,
        // and builds non-unique ASC (Double, Text) and (Text, Long, Double) indexes with multiple Null rows (sort3-fr-accdb).
        Span<byte> buf = stackalloc byte[256];
        Assert.True(LocaleTextKeys.TryEncode(NewDatabaseRequest.FrenchSort, "à", ascending: true, buf, out int frALen));
        Assert.Equal([0x7F, 0x4A, 0x01, 0x0F, 0x00], buf[..frALen].ToArray());
        Assert.True(LocaleTextKeys.TryEncode(NewDatabaseRequest.FrenchSort, "œ", ascending: true, buf, out int frOeLen));
        Assert.True(LocaleTextKeys.TryEncode(NewDatabaseRequest.FrenchSort, "oe", ascending: true, buf[frOeLen..], out int oeLen));
        Assert.Equal(buf[..frOeLen].ToArray(), buf.Slice(frOeLen, oeLen).ToArray());

        byte[] pgfr0 = Kept.ReadHandle(R66FrLuQuestion, "pgfr0", R66Card);
        byte[] pgfr1 = Kept.ReadHandle(R66FrLuQuestion, "pgfr1", R66Card);
        byte[] pgfr2 = Kept.ReadHandle(R66FrLuQuestion, "pgfr2", R66Card);

        static ulong CatalogDateUpdate(byte[] image, string name)
        {
            using var f = new MemoryDatabaseFile(image, D.PageSize);
            var c = new PageCache(f, f.Incarnation, D.PageSize, 256);
            CatalogSnapshot cat = CatalogBootstrap.Open(c, D, f.PageCount, out _)!;
            return cat.Entries.Single(e => e.Name == name).DateUpdateBits!.Value;
        }

        using (var s1 = new Session(pgfr0))
        {
            ulong t1 = CatalogDateUpdate(pgfr1, "FR_T");
            s1.CreateIndex(new CreateIndexRequest("FR_T", new NewIndex("IX_FKN3", ["K", "N", "D"], PrimaryKey: false), SchemaRoute.Sql), t1);
            s1.SyncExtent();
            Assert.Equal(pgfr1, s1.File.Snapshot());

            ulong t2 = CatalogDateUpdate(pgfr2, "FR_T");
            s1.CreateIndex(new CreateIndexRequest("FR_T", new NewIndex("IX_FKdN", ["K", "N"], PrimaryKey: false, Descending: [true, false]), SchemaRoute.Sql), t2);
            s1.SyncExtent();
            s1.CreateIndex(new CreateIndexRequest("FR_T", new NewIndex("IX_FDK", ["D", "K"], PrimaryKey: false), SchemaRoute.Sql), t2);
            s1.SyncExtent();
            s1.Close();
            Assert.Equal(pgfr2, s1.File.Snapshot());
        }

        // r-fix-fmt-sort/sort3-fr-accdb (a5dcd83a65.a1): multi-Null rows in non-unique ASC (Double, Text) and (Text, Long, Double) on table FR.
        byte[] frSort3Seed = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll("a0b127e6b0b5b0ef62fbcf796ac075407b4ed28029294b10de50c0c7412210d2");
        using var sMulti = new Session(frSort3Seed, exclusive: true);
        sMulti.CreateIndex(new CreateIndexRequest("FR", new NewIndex("IX_FDK_M", ["D", "K"], PrimaryKey: false), SchemaRoute.Sql), 0);
        sMulti.SyncExtent();
        sMulti.CreateIndex(new CreateIndexRequest("FR", new NewIndex("IX_FKN3_M", ["K", "N", "D"], PrimaryKey: false), SchemaRoute.Sql), 0);
        sMulti.SyncExtent();
        sMulti.Close();

        CatalogSnapshot frMultiCat = CatalogBootstrap.Open(sMulti.Cache, D, sMulti.Pages, out _)!;
        uint frMultiPg = (uint)frMultiCat.LocalTables(D).Single(e => e.Name == "FR").Id;
        TableDefinition frMultiTbl = TableDefDecoder.Decode(TableDefSegmentView.Open(frMultiPg, p => CopyPage(sMulti.Cache, p), D, 8, out _)!, frMultiPg, D, out _)!;
        static List<(RowId Row, string HexKey)> ReadAllIndexEntries(PageCache cache, TableDefinition tbl, string idxName)
        {
            LogicalIndex li = tbl.LogicalIndexes.Single(l => l.Name == idxName);
            PhysicalIndex pi = tbl.PhysicalOf(li)!;
            var nav = new IndexNavigator(cache, D, pi, tbl.FirstPage);
            var list = new List<(RowId, string)>();
            for (IndexPosition? at = nav.First(); at is { } p; at = nav.Next(p))
            {
                list.Add((p.Row, Convert.ToHexString(nav.KeyBytes(p)!)));
            }
            Assert.Null(nav.LastFailure);
            return list;
        }
        Assert.Equal(ReadAllIndexEntries(sMulti.Cache, frMultiTbl, "IX_FDK"), ReadAllIndexEntries(sMulti.Cache, frMultiTbl, "IX_FDK_M"));
        Assert.Equal(ReadAllIndexEntries(sMulti.Cache, frMultiTbl, "IX_FKN3"), ReadAllIndexEntries(sMulti.Cache, frMultiTbl, "IX_FKN3_M"));
        Assert.Equal(
            frMultiTbl.PhysicalOf(frMultiTbl.LogicalIndexes.Single(l => l.Name == "IX_FDK"))!.UniqueEntryCount,
            frMultiTbl.PhysicalOf(frMultiTbl.LogicalIndexes.Single(l => l.Name == "IX_FDK_M"))!.UniqueEntryCount);
        Assert.Equal(
            frMultiTbl.PhysicalOf(frMultiTbl.LogicalIndexes.Single(l => l.Name == "IX_FKN3"))!.UniqueEntryCount,
            frMultiTbl.PhysicalOf(frMultiTbl.LogicalIndexes.Single(l => l.Name == "IX_FKN3_M"))!.UniqueEntryCount);
    }

    [Fact]
    public void R_q66_lu_lt_ru_el_collation_keys_and_unique_3022_match_oracle()
    {
        // evidence/r-q66-ready-gate/schema-accept-fr-and-lu-unique-accdb (216d483f43.a1):
        // 0x0427 UQLT ('y' == 'Y' 3022, '' == ' ' 3022), 0x0809 (GeneralLegacy full repertoire + U+6F22/U+2603 Seek per d2d78e1dbe.a1),
        // 0x0419 (Cyrillic 'а' == 'А' 3022), 0x0408 (Greek 'α' == 'ά', 'σ' == 'ς', 'Ω').
        byte[] pglt = Kept.ReadHandle(R66FrLuQuestion, "pglt", R66Card);
        byte[] pgru = Kept.ReadHandle(R66FrLuQuestion, "pgru", R66Card);
        byte[] pgel = Kept.ReadHandle(R66FrLuQuestion, "pgel", R66Card);
        byte[] pglu0 = Kept.ReadHandle(R66FrLuQuestion, "pglu0", R66Card);

        static void AssertUnique3022(byte[] image, string tableName, string keyVal, int nextId)
        {
            using var s = new Session(image);
            CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _)!;
            uint tblPage = (uint)cat.LocalTables(D).Single(e => e.Name == tableName).Id;
            TableDefinition tbl = TableDefDecoder.Decode(TableDefSegmentView.Open(tblPage, p => CopyPage(s.Cache, p), D, 8, out _)!, tblPage, D, out _)!;
            var edit = CreateEditContext(s, tbl);
            using TableCursor cur = TableCursor.Open(s.Cache, D, tbl, s.Pages, 1, out _)!;
            using var frame = new EditFrame(edit, cur, s.Workspace);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.AssignNative(tbl.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = nextId }).Succeeded);
            Assert.True(frame.AssignNative(tbl.Columns.Single(c => c.Name == "K"), new NativeValue(NativeKind.Text) { Text = keyVal }).Succeeded);
            UpdateOutcome ins = frame.Update();
            Assert.False(ins.Succeeded);
            Assert.Equal(3022, ins.Error?.Number);
        }

        AssertUnique3022(pglt, "UQLT", "Y", 9);
        AssertUnique3022(pglt, "UQLT", " ", 10);

        // Russian (0x0419) & Greek (0x0408): verify ACE's IX_K leaf entry bytes & GROUP BY equivalence classes
        // strictly per 216d483f43.a1 (calls 90-104 dru, 110-123 del), plus CREATE UNIQUE INDEX 3022 on colliding keys.
        static void AssertLocaleIxKMatchesAce(byte[] image, long[] expectedIdOrder, int expectedDistinctGroups, TextSortOrder expectedSort)
        {
            using var f = new MemoryDatabaseFile(image, D.PageSize);
            var c = new PageCache(f, f.Incarnation, D.PageSize, 256);
            CatalogSnapshot cat = CatalogBootstrap.Open(c, D, f.PageCount, out _)!;
            uint tblPg = (uint)cat.LocalTables(D).Single(e => e.Name == "T").Id;
            TableDefinition tbl = TableDefDecoder.Decode(TableDefSegmentView.Open(tblPg, p => CopyPage(c, p), D, 8, out _)!, tblPg, D, out _)!;
            LogicalIndex li = tbl.LogicalIndexes.Single(l => l.Name == "IX_K");
            PhysicalIndex pi = tbl.PhysicalOf(li)!;
            ColumnDescriptor kCol = tbl.Columns.Single(col => col.Name == "K");
            Assert.Equal(expectedSort, kCol.TextSort);
            using TableCursor cur = TableCursor.Open(c, D, tbl, f.PageCount, 1, out _)!;
            Assert.Equal(IndexRefusal.None, cur.SetIndex("IX_K"));
            var nav = new IndexNavigator(c, D, pi, tbl.FirstPage);
            var ids = new List<long>();
            var distinctKeys = new HashSet<string>(StringComparer.Ordinal);
            byte[] encodedBuf = new byte[256];
            for (IndexPosition? at = nav.First(); at is { } pos; at = nav.Next(pos), cur.MoveNext())
            {
                Assert.Equal(cur.Current?.Root, pos.Row);
                ids.Add(cur.Read("ID").Value.Integer);
                string text = cur.Read("K").Value.Text!;
                Assert.True(LocaleTextKeys.TryEncode(expectedSort, text, ascending: true, encodedBuf, out int len));
                byte[] aceBytes = nav.KeyBytes(pos)!;
                Assert.Equal(aceBytes, encodedBuf[..len]);
                distinctKeys.Add(Convert.ToHexString(aceBytes));
            }
            Assert.Null(nav.LastFailure);
            Assert.Equal(expectedIdOrder, ids.ToArray());
            Assert.Equal(expectedDistinctGroups, distinctKeys.Count);
        }

        AssertLocaleIxKMatchesAce(pgru, [1, 6, 2, 3, 4, 5, 7], 5, new TextSortOrder(LocaleTextKeys.RussianId, 0, 0));
        AssertLocaleIxKMatchesAce(pgel, [1, 2, 3, 4, 5], 4, new TextSortOrder(LocaleTextKeys.GreekId, 0, 0));

        using (var sRu = new Session(pgru))
        {
            SchemaOutcome uqRu = sRu.Writer().CreateIndex(sRu.Workspace, new CreateIndexRequest("T", new NewIndex("UX_K", ["K"], PrimaryKey: false, Unique: true), SchemaRoute.Sql), 0);
            Assert.False(uqRu.Succeeded);
            Assert.Equal(3022, uqRu.Refused?.Error);
        }
        using (var sEl = new Session(pgel))
        {
            SchemaOutcome uqEl = sEl.Writer().CreateIndex(sEl.Workspace, new CreateIndexRequest("T", new NewIndex("UX_K", ["K"], PrimaryKey: false, Unique: true), SchemaRoute.Sql), 0);
            Assert.False(uqEl.Succeeded);
            Assert.Equal(3022, uqEl.Refused?.Error);
        }

        Span<byte> elBuf = stackalloc byte[64];
        Assert.True(LocaleTextKeys.TryEncode(new TextSortOrder(LocaleTextKeys.GreekId, 0, 0), "\u03C3", ascending: true, elBuf, out int elLen1));
        Assert.True(LocaleTextKeys.TryEncode(new TextSortOrder(LocaleTextKeys.GreekId, 0, 0), "\u03C2", ascending: true, elBuf[elLen1..], out int elLen2));
        Assert.Equal(elBuf[..elLen1].ToArray(), elBuf.Slice(elLen1, elLen2).ToArray());

        // r-sort-3b/lu-seek-ops (d2d78e1dbe.a1) on 0x0809 (pglu0): Seek U+6F22 ('漢'), U+2603 ('☃'), 'ı', 'İ' succeed.
        using var fLu = new MemoryDatabaseFile(pglu0, D.PageSize);
        var cLu = new PageCache(fLu, fLu.Incarnation, D.PageSize, 256);
        CatalogSnapshot luCat = CatalogBootstrap.Open(cLu, D, fLu.PageCount, out _)!;
        uint luTblPage = (uint)luCat.LocalTables(D).Single(e => e.Name == "T").Id;
        TableDefinition luTbl = TableDefDecoder.Decode(TableDefSegmentView.Open(luTblPage, p => CopyPage(cLu, p), D, 8, out _)!, luTblPage, D, out _)!;
        using TableCursor luCur = TableCursor.Open(cLu, D, luTbl, fLu.PageCount, 1, out _)!;
        Assert.Equal(IndexRefusal.None, luCur.SetIndex("IX_K"));
        foreach (string token in new[] { "\u6F22", "ı", "İ" })
        {
            Assert.Equal(IndexRefusal.None, luCur.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(token.AsMemory()))], out bool found));
            Assert.True(found, $"Expected Seek hit for token U+{(int)token[0]:X4} in r-sort-3b-lu.accdb");
        }
        // d2d78e1dbe.a1 calls 1203-1217: U+2603 Seek "=" -> NoMatch (-1), Seek ">=" -> match ID 37.
        Assert.Equal(IndexRefusal.None, luCur.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText("\u2603".AsMemory()))], out bool snowmanEq));
        Assert.False(snowmanEq);
        Assert.Equal(IndexRefusal.None, luCur.Seek(SeekOperator.GreaterOrEqual, [new SeekKey(KeyValue.OfText("\u2603".AsMemory()))], out bool snowmanGe));
        Assert.True(snowmanGe);
    }

    [Fact]
    public void R_q66_mdb_unnamed_pk_and_0301_accdb_compact_match_oracle()
    {
        // evidence/r-q-ado-misc/enc-password-protected-first-mdb (161c1bec14.a1 call 5) & 93a1983f9e.a1 pgm0:
        // Jet 4 MDB CREATE TABLE T (ID LONG PRIMARY KEY, V TEXT(20)) with IsGeneratedName = true succeeds and creates
        // the generated Index_<8HEX>_<4HEX>_<4HEX> PrimaryKey index matching ACE's encrypted Jet 4 MDB PrimaryKey layout.
        byte[] aceMdbEnc = Kept.ReadHandle("enc-mdb-password-and-accdb-compact-options", "pgm0", R66Card);
        TableDefinition aceMdbT;
        using (var memAceMdb = new MemoryDatabaseFile(aceMdbEnc, D.PageSize))
        {
            Assert.True(DatabaseProtection.TryAuthenticate(memAceMdb.Snapshot().AsSpan(0, D.PageSize), "pw-a", out _, out IFormatPageCipher mdbCipher, out _, D));
            using var encAceMdb = new EncryptedDatabaseFile(memAceMdb, memAceMdb, D.PageSize, mdbCipher);
            var cAceMdb = new PageCache(encAceMdb, encAceMdb.Incarnation, D.PageSize, 64);
            CatalogSnapshot aceMdbCat = CatalogBootstrap.Open(cAceMdb, D, memAceMdb.PageCount, out CatalogFailure? aceMdbFail)!;
            Assert.Null(aceMdbFail);
            uint aceMdbTPg = (uint)aceMdbCat.LocalTables(D).Single(e => e.Name == "T").Id;
            aceMdbT = TableDefDecoder.Decode(TableDefSegmentView.Open(aceMdbTPg, p => CopyPage(cAceMdb, p), D, 8, out _)!, aceMdbTPg, D, out _)!;
        }
        LogicalIndex aceMdbPkLi = Assert.Single(aceMdbT.LogicalIndexes);
        PhysicalIndex aceMdbPkPi = aceMdbT.PhysicalOf(aceMdbPkLi)!;
        Assert.Equal(D.IndexDescriptor.PrimaryKeyType, aceMdbPkLi.IndexType);

        using (var mdb = new Session(FixtureMdb()))
        {
            string genPkName = SchemaWriter.GenerateUnnamedPrimaryKeyIndexName();
            mdb.Create(
                new CreateTableRequest(
                    "T",
                    [Long("ID"), Text("V", 20)],
                    SchemaRoute.Sql,
                    [new NewIndex(genPkName, ["ID"], PrimaryKey: true, IsGeneratedName: true)]),
                1,
                1);
            CatalogSnapshot cat = CatalogBootstrap.Open(mdb.Cache, D, mdb.Pages, out CatalogFailure? fail)!;
            Assert.Null(fail);
            uint tPg = (uint)cat.LocalTables(D).Single(e => e.Name == "T").Id;
            TableDefinition ourMdbT = TableDefDecoder.Decode(TableDefSegmentView.Open(tPg, p => CopyPage(mdb.Cache, p), D, 8, out _)!, tPg, D, out _)!;
            LogicalIndex ourPkLi = Assert.Single(ourMdbT.LogicalIndexes);
            PhysicalIndex ourPkPi = ourMdbT.PhysicalOf(ourPkLi)!;
            Assert.Equal(genPkName, ourPkLi.Name);
            Assert.Equal(aceMdbPkLi.IndexType, ourPkLi.IndexType);
            Assert.Equal(aceMdbPkPi.Flags, ourPkPi.Flags);
            Assert.Equal(aceMdbPkPi.Columns.Count, ourPkPi.Columns.Count);
            Assert.Equal(aceMdbPkPi.Columns[0].PhysicalNumber, ourPkPi.Columns[0].PhysicalNumber);
            Assert.Equal(aceMdbPkPi.Columns[0].Ascending, ourPkPi.Columns[0].Ascending);
        }

        // evidence/r-q66-ready-gate/enc-mdb-password-and-accdb-compact-options (93a1983f9e.a1):
        // CompactDatabase with TargetFormat: Ace2007 preserves 03 01 Agile ACE 2010 header when encrypted, while TargetFormat: Jet4 strips to Jet 4.
        byte[] src0301 = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2010, NewDatabaseRequest.GeneralSort, 1252, 0x40E6A2E7EF000000UL, Password: "pw1"),
            D);
        CompactResult stay0301 = DatabaseCompactor.Compact(
            src0301,
            new CompactRequest(FileFormat.Ace2007, TargetSortOrder: NewDatabaseRequest.GeneralLegacySort, TargetCodePage: 1252, CreationDateBits: 0x40E6A2E7EF000000UL, SourcePassword: "pw1", TargetPassword: "pw2"),
            D);
        Assert.True(stay0301.Succeeded, stay0301.NotModelledTag ?? stay0301.Detail);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(stay0301.Image!.AsSpan(0, D.PageSize), out FileProfile? p0301, D));
        Assert.Equal(FileFormat.Ace2010, p0301!.Format);

        CompactResult toJet4 = DatabaseCompactor.Compact(
            src0301,
            new CompactRequest(FileFormat.Jet4, TargetSortOrder: NewDatabaseRequest.GeneralLegacySort, TargetCodePage: 1252, CreationDateBits: 0x40E6A2E7EF000000UL, SourcePassword: "pw1", TargetPassword: "pw2", ClearPassword: true),
            D);
        Assert.True(toJet4.Succeeded, toJet4.NotModelledTag ?? toJet4.Detail);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(toJet4.Image!.AsSpan(0, D.PageSize), out FileProfile? pJet4, D));
        Assert.Equal(FileFormat.Jet4, pJet4!.Format);
    }

    [Fact]
    public void R_q66_dup_create_sql_3010_shared_and_exclusive_accdb_mdb_match_oracle()
    {
        // evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1 calls 125-144, 159-179):
        // Shared SQL CREATE TABLE 3010 reserves the 32-page GlobalMap extent (+1 0xE02) and frees at Close (+1 0xE02).
        // Exclusive SQL CREATE TABLE 3010 leaves page 1 untouched and steps 0xE00 by +2 by Close.
        foreach (string prefix in new[] { "pga", "pgm" })
        {
            byte[] s1Close = Kept.ReadHandle(R66DupDefQuestion, prefix + "1", R66Card);
            byte[] shOpen = Kept.ReadHandle(R66DupDefQuestion, prefix + "2", R66Card);
            byte[] shClose = Kept.ReadHandle(R66DupDefQuestion, prefix + "3", R66Card);
            byte[] exClose = Kept.ReadHandle(R66DupDefQuestion, prefix + "5", R66Card);

            using (var sShared = new Session(s1Close, exclusive: false))
            {
                SchemaOutcome dup = sShared.Writer().CreateTable(sShared.Workspace, new CreateTableRequest("T", [Long("n")], SchemaRoute.Sql), 0, 0);
                Assert.False(dup.Succeeded);
                Assert.Equal(3010, dup.Refused?.Error);
                Assert.True(dup.PublishedAny);
                Assert.Equal(shOpen, sShared.File.Snapshot());
                sShared.Close();
                Assert.Equal(shClose, sShared.File.Snapshot());
            }

            using (var sExcl = new Session(shClose, exclusive: true))
            {
                SchemaOutcome dup = sExcl.Writer().CreateTable(sExcl.Workspace, new CreateTableRequest("T", [Long("n")], SchemaRoute.Sql), 0, 0);
                Assert.False(dup.Succeeded);
                Assert.Equal(3010, dup.Refused?.Error);
                Assert.True(dup.PublishedAny);
                sExcl.Close();
                Assert.Equal(exClose, sExcl.File.Snapshot());
            }
        }
    }

    [Fact]
    public void R_q66_tdef_creation_yesno_null_to_false_and_fdec38_zero_default_match_oracle()
    {
        // evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1 pgd0 -> pgd1):
        // 1. Exclusive TableDefs.Append TDef (Counter + Req + FByte..FDec scalar defaults) succeeds.
        // 2. EditFrame.AddNew evaluates FDec Decimal(38,0) "12.34" default to 17 zero bytes (non-null) and
        //    AssignmentConversion converts explicit SQL/DAO Null -> Boolean false on FBool.
        byte[] pgd0 = Kept.ReadHandle(R66DupDefQuestion, "pgd0", R66Card);
        byte[] pgd1 = Kept.ReadHandle(R66DupDefQuestion, "pgd1", R66Card);

        DatabaseHeader hdr = DatabaseHeader.Decode(pgd0.AsSpan(0, D.PageSize), D);
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(hdr.SortOrder), ExpressionUse.Query));

        using (var sCreate = new Session(Fixture(), exclusive: true))
        {
            var req = new CreateTableRequest(
                "TDef",
                [
                    new NewField("ID", NewFieldType.Counter),
                    new NewField("Req", NewFieldType.Text, Size: 20, Required: true),
                    new NewField("FByte", NewFieldType.Byte, DefaultValue: "7"),
                    new NewField("FInt", NewFieldType.Short, DefaultValue: "-3"),
                    new NewField("FLng", NewFieldType.Long, DefaultValue: "=100+200"),
                    new NewField("FSng", NewFieldType.Single, DefaultValue: "1.5"),
                    new NewField("FDbl", NewFieldType.Double, DefaultValue: "2.25"),
                    new NewField("FCur", NewFieldType.Currency, DefaultValue: "3.75"),
                    new NewField("FDateConst", NewFieldType.DateTime, DefaultValue: "#2026-01-02#"),
                    new NewField("FDateFn", NewFieldType.DateTime, DefaultValue: "Date()"),
                    new NewField("FBool", NewFieldType.YesNo, DefaultValue: "True"),
                    new NewField("FTxt", NewFieldType.Text, Size: 20, DefaultValue: "\"abc\""),
                    new NewField("FMem", NewFieldType.Memo, DefaultValue: "\"memo-dflt\""),
                    new NewField("FDec", NewFieldType.Decimal, Precision: 38, Scale: 0, DefaultValue: "12.34"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder);
            sCreate.Create(req, 1, 1);
            sCreate.Close();

            CatalogSnapshot ourTdefCat = CatalogBootstrap.Open(sCreate.Cache, D, sCreate.Pages, out _, readProperties: true)!;
            CatalogEntry ourTdefEntry = ourTdefCat.LocalTables(D).Single(e => e.Name == "TDef");
            TableDefinition ourTdef = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)ourTdefEntry.Id, p => CopyPage(sCreate.Cache, p), D, 8, out _)!, (uint)ourTdefEntry.Id, D, out _)!;
            PropertyBlob ourTdefBlob = PropertyBlob.Read(ourTdefEntry.Properties!, out _)!;

            using var fAce0 = new MemoryDatabaseFile(pgd0, D.PageSize);
            var cAce0 = new PageCache(fAce0, fAce0.Incarnation, D.PageSize, 256);
            CatalogSnapshot ace0Cat = CatalogBootstrap.Open(cAce0, D, fAce0.PageCount, out _, readProperties: true)!;
            CatalogEntry ace0Entry = ace0Cat.LocalTables(D).Single(e => e.Name == "TDef");
            TableDefinition ace0Tdef = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)ace0Entry.Id, p => CopyPage(cAce0, p), D, 8, out _)!, (uint)ace0Entry.Id, D, out _)!;
            PropertyBlob ace0Blob = PropertyBlob.Read(ace0Entry.Properties!, out _)!;

            Assert.Equal(ace0Tdef.Columns.Select(c => (c.Name, c.TypeCode, c.NumericPrecision, c.NumericScale)), ourTdef.Columns.Select(c => (c.Name, c.TypeCode, c.NumericPrecision, c.NumericScale)));
            foreach (string defaultCol in new[] { "FByte", "FInt", "FLng", "FSng", "FDbl", "FCur", "FDateConst", "FDateFn", "FBool", "FTxt", "FMem", "FDec" })
            {
                byte[] aceDefVal = ace0Blob.Map(PropertySectionKind.ColumnValues, defaultCol)!.Properties.Single(p => p.Name == "DefaultValue").Payload;
                byte[] ourDefVal = ourTdefBlob.Map(PropertySectionKind.ColumnValues, defaultCol)!.Properties.Single(p => p.Name == "DefaultValue").Payload;
                Assert.Equal(aceDefVal, ourDefVal);
            }
            Assert.Equal([0xFF], ourTdefBlob.Map(PropertySectionKind.ColumnValues, "Req")!.Properties.Single(p => p.Name == "Required").Payload);
        }

        // Open ACE's seeded TDef (pgd0) and verify AddNew/Update stores 17 zero bytes for FDec and False for SQL Null on FBool.
        using var sRun = new Session(pgd0);
        CatalogSnapshot cat = CatalogBootstrap.Open(sRun.Cache, D, sRun.Pages, out _, readProperties: true)!;
        CatalogEntry tdefEntry = cat.LocalTables(D).Single(e => e.Name == "TDef");
        TableDefinition tdef = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)tdefEntry.Id, p => CopyPage(sRun.Cache, p), D, 8, out _)!, (uint)tdefEntry.Id, D, out _)!;
        PropertyBlob blob = PropertyBlob.Read(tdefEntry.Properties!, out _)!;
        using MutationSemantics sem = MutationSemantics.Compile("TDef", tdef, blob, binder, D.IndexDescriptor);
        var editCtx = new TableEditContext(sem, new StoredUniqueProbe(sRun.Cache, D, tdef, sRun.Pages), 7177, false, new TableFootprints(sRun.Cache, D, tdef, sRun.Pages));

        using TableCursor cur = TableCursor.Open(sRun.Cache, D, tdef, sRun.Pages, 1, out _)!;
        using var frame = new EditFrame(editCtx, cur, sRun.Workspace);
        EditOutcome add = frame.AddNew();
        Assert.True(add.Succeeded, add.Detail);
        Assert.True(frame.AssignNative(tdef.Columns.Single(c => c.Name == "Req"), new NativeValue(NativeKind.Text) { Text = "sql-omit" }).Succeeded);
        UpdateOutcome upd1 = frame.Update();
        Assert.True(upd1.Succeeded, upd1.Detail ?? upd1.Error?.Describe());
        sRun.SyncExtent();

        // SQL Null on FBool stores False (not ConversionNotRecorded), matching page 45 row 1 ('sql-null') in pgd1.
        ConversionResult nullToBool = AssignmentConversion.Convert(new NativeVariant { Vt = (ushort)VarType.Null }, tdef.Columns.Single(c => c.Name == "FBool"), 7177, allowDaoConversions: false);
        Assert.True(nullToBool.Succeeded);
        Assert.False(nullToBool.Value.Boolean);

        // Verify FDec on inserted row is non-null 17 zero bytes (0m at scale 0).
        using TableCursor readCur = TableCursor.Open(sRun.Cache, D, tdef, sRun.Pages, 1, out _)!;
        Assert.Equal(MoveOutcome.Moved, readCur.MoveFirst());
        FieldResult decVal = readCur.Read("FDec");
        Assert.Equal(NativeKind.Decimal, decVal.Value.Kind);
        Assert.Equal(new NativeDecimal(false, 0, 0), decVal.Value.Decimal);

        // Verify ACE's kept page 45 in pgd1 also has row 0 with FBool=True, FDec=non-null 0.
        using var fAce = new MemoryDatabaseFile(pgd1, D.PageSize);
        var cAce = new PageCache(fAce, fAce.Incarnation, D.PageSize, 256);
        CatalogSnapshot aceCat = CatalogBootstrap.Open(cAce, D, fAce.PageCount, out _, readProperties: true)!;
        uint aceTdefPg = (uint)aceCat.LocalTables(D).Single(e => e.Name == "TDef").Id;
        TableDefinition aceTdef = TableDefDecoder.Decode(TableDefSegmentView.Open(aceTdefPg, p => CopyPage(cAce, p), D, 8, out _)!, aceTdefPg, D, out _)!;
        using TableCursor aceCur = TableCursor.Open(cAce, D, aceTdef, fAce.PageCount, 1, out _)!;
        Assert.Equal(MoveOutcome.Moved, aceCur.MoveFirst());
        Assert.Equal("sql-omit", aceCur.Read("Req").Value.Text);
        Assert.True(aceCur.Read("FBool").Value.Boolean);
        Assert.Equal(MoveOutcome.Moved, aceCur.MoveNext());
        Assert.Equal("sql-null", aceCur.Read("Req").Value.Text);
        Assert.False(aceCur.Read("FBool").Value.Boolean);
    }

    [Fact]
    public void R_q66_create_props_tp_yesno_and_rich_tnullreq_nonretroactive_required()
    {
        // evidence/r-q66-ready-gate/create-props-rich-and-parameter-values-accdb (412ece7940.a1 pgcp TP & pgr2 TNullReq)
        // plus r-cat-1b/create-props (7bebee222a.a1) & r-dao-1b/create-rich-accdb (0ec864275e.a1 call 53):
        // 1. Exclusive TableDefs.Append TP including YesNo BoolF + Table ValidationRule/Text + Description LvProp succeeds.
        // 2. Exclusive ACCDB Field.Required = true on populated TNullReq succeeds without retroactive NULL check.
        byte[] pgcp = Kept.ReadHandle(R66PropsRichQuestion, "pgcp", R66Card);
        byte[] pgr2 = Kept.ReadHandle(R66PropsRichQuestion, "pgr2", R66Card);
        DatabaseHeader hdr = DatabaseHeader.Decode(pgcp.AsSpan(0, D.PageSize), D);
        var binder = new ExpressionRuleBinder(new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(hdr.SortOrder), ExpressionUse.Query));

        using (var sTp = new Session(Fixture(), exclusive: true))
        {
            sTp.Create(
                new CreateTableRequest(
                    "TP",
                    [
                        new NewField("ID", NewFieldType.Counter),
                        new NewField("TxtDef", NewFieldType.Text, Size: 20, DefaultValue: "\"abc\""),
                        new NewField("NumDef", NewFieldType.Long, DefaultValue: "5"),
                        new NewField("Req", NewFieldType.Text, Size: 10, Required: true),
                        new NewField("ZlOn", NewFieldType.Text, Size: 10, AllowZeroLength: true),
                        new NewField("ZlOff", NewFieldType.Text, Size: 10, AllowZeroLength: false),
                        new NewField("Qty", NewFieldType.Long, ValidationRule: "> 0", ValidationText: "Qty must be positive"),
                        new NewField("Fmt", NewFieldType.Text, Size: 10),
                        new NewField("Memo1", NewFieldType.Memo, AllowZeroLength: true),
                        new NewField("DateF", NewFieldType.DateTime, DefaultValue: "Date()"),
                        new NewField("BoolF", NewFieldType.YesNo),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                1,
                1);
            RowId tpRow = ReadCatalogObjectRow(sTp.File.Snapshot(), "TP", 1).Root;
            SchemaOutcome tvRule = sTp.Writer().SetTableValidationProperty(sTp.Workspace, "TP", FieldValidationProperty.ValidationRule, "[Qty] < 1000", 1);
            Assert.True(tvRule.Succeeded, tvRule.Refused?.NotWritten ?? tvRule.Accepted.Detail);
            sTp.SyncExtent();
            SchemaOutcome tvText = sTp.Writer().SetTableValidationProperty(sTp.Workspace, "TP", FieldValidationProperty.ValidationText, "Qty too large", 1);
            Assert.True(tvText.Succeeded, tvText.Refused?.NotWritten ?? tvText.Accepted.Detail);
            sTp.SyncExtent();
            SchemaOutcome desc = sTp.Writer().MutateUserProperty(sTp.Workspace, tpRow, "TableDef 'TP'", PropertySectionKind.ObjectValues, "", "Description", new StoredProperty("Description", 0x00, NativeTypes.Text, System.Text.Encoding.Unicode.GetBytes("TP table description")), isAppend: true);
            Assert.True(desc.Succeeded, desc.Refused?.NotWritten ?? desc.Accepted.Detail);
            sTp.Close();

            CatalogSnapshot outCat = CatalogBootstrap.Open(sTp.Cache, D, sTp.Pages, out _, readProperties: true)!;
            CatalogEntry ourTpEntry = outCat.LocalTables(D).Single(e => e.Name == "TP");
            TableDefinition ourTpTbl = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)ourTpEntry.Id, p => CopyPage(sTp.Cache, p), D, 8, out _)!, (uint)ourTpEntry.Id, D, out _)!;
            PropertyBlob blob = PropertyBlob.Read(ourTpEntry.Properties!, out _)!;

            using var fCp = new MemoryDatabaseFile(pgcp, D.PageSize);
            var cCp = new PageCache(fCp, fCp.Incarnation, D.PageSize, 256);
            CatalogSnapshot aceCpCat = CatalogBootstrap.Open(cCp, D, fCp.PageCount, out _, readProperties: true)!;
            CatalogEntry aceTpEntry = aceCpCat.LocalTables(D).Single(e => e.Name == "TP");
            TableDefinition aceTpTbl = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)aceTpEntry.Id, p => CopyPage(cCp, p), D, 8, out _)!, (uint)aceTpEntry.Id, D, out _)!;
            PropertyBlob aceTpBlob = PropertyBlob.Read(aceTpEntry.Properties!, out _)!;

            Assert.Equal(aceTpTbl.Columns.Select(c => (c.Name, c.TypeCode)), ourTpTbl.Columns.Select(c => (c.Name, c.TypeCode)));
            Assert.Equal(
                aceTpBlob.ObjectMap!.Properties.Single(p => p.Name == "Description").Payload,
                blob.ObjectMap!.Properties.Single(p => p.Name == "Description").Payload);
            Assert.Equal(
                aceTpBlob.ObjectMap.Properties.Single(p => p.Name == "ValidationRule").Payload,
                blob.ObjectMap.Properties.Single(p => p.Name == "ValidationRule").Payload);
            Assert.Equal(
                aceTpBlob.ObjectMap.Properties.Single(p => p.Name == "ValidationText").Payload,
                blob.ObjectMap.Properties.Single(p => p.Name == "ValidationText").Payload);
            Assert.Equal(
                aceTpBlob.Map(PropertySectionKind.ColumnValues, "TxtDef")!.Properties.Single(p => p.Name == "DefaultValue").Payload,
                blob.Map(PropertySectionKind.ColumnValues, "TxtDef")!.Properties.Single(p => p.Name == "DefaultValue").Payload);
            Assert.Equal(
                aceTpBlob.Map(PropertySectionKind.ColumnValues, "NumDef")!.Properties.Single(p => p.Name == "DefaultValue").Payload,
                blob.Map(PropertySectionKind.ColumnValues, "NumDef")!.Properties.Single(p => p.Name == "DefaultValue").Payload);
            Assert.Equal(
                aceTpBlob.Map(PropertySectionKind.ColumnValues, "DateF")!.Properties.Single(p => p.Name == "DefaultValue").Payload,
                blob.Map(PropertySectionKind.ColumnValues, "DateF")!.Properties.Single(p => p.Name == "DefaultValue").Payload);
        }

        // Exclusive ACCDB SetFieldMetadata(Required = true) on populated table (TNullReq with row (1, Null)) succeeds (pgr2).
        using var sNr = new Session(Fixture(), exclusive: true);
        sNr.Create(new CreateTableRequest("TNullReq", [Long("ID"), Long("V")], SchemaRoute.Sql, [new NewIndex("PK_NR", ["ID"], PrimaryKey: true)]), 1, 1);
        sNr.SyncExtent();
        CatalogSnapshot nrCat = CatalogBootstrap.Open(sNr.Cache, D, sNr.Pages, out _, readProperties: true)!;
        uint nrPg = (uint)nrCat.LocalTables(D).Single(e => e.Name == "TNullReq").Id;
        TableDefinition nrTbl = TableDefDecoder.Decode(TableDefSegmentView.Open(nrPg, p => CopyPage(sNr.Cache, p), D, 8, out _)!, nrPg, D, out _)!;
        using MutationSemantics nrSem = MutationSemantics.Compile("TNullReq", nrTbl, PropertyBlob.Read(nrCat.LocalTables(D).Single(e => e.Name == "TNullReq").Properties!, out _), binder, D.IndexDescriptor);
        var nrCtx = new TableEditContext(nrSem, new StoredUniqueProbe(sNr.Cache, D, nrTbl, sNr.Pages), 7177, false, new TableFootprints(sNr.Cache, D, nrTbl, sNr.Pages));
        using (TableCursor nrCur = TableCursor.Open(sNr.Cache, D, nrTbl, sNr.Pages, 1, out _)!)
        {
            using var nrFrame = new EditFrame(nrCtx, nrCur, sNr.Workspace);
            Assert.True(nrFrame.AddNew().Succeeded);
            Assert.True(nrFrame.AssignNative(nrTbl.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = 1 }).Succeeded);
            Assert.True(nrFrame.AssignNative(nrTbl.Columns.Single(c => c.Name == "V"), NativeValue.Null).Succeeded);
            Assert.True(nrFrame.Update().Succeeded);
        }
        sNr.SyncExtent();
        SchemaOutcome reqOut = sNr.Writer().SetFieldMetadata(sNr.Workspace, "TNullReq", "V", FieldMetadataProperty.Required, required: true, dateUpdateBits: 1);
        Assert.True(reqOut.Succeeded, reqOut.Refused?.NotWritten ?? reqOut.Accepted.Detail);
        sNr.Close();
        CatalogSnapshot nrAfter = CatalogBootstrap.Open(sNr.Cache, D, sNr.Pages, out _, readProperties: true)!;
        CatalogEntry nrAfterEntry = nrAfter.LocalTables(D).Single(e => e.Name == "TNullReq");
        PropertyBlob nrBlob = PropertyBlob.Read(nrAfterEntry.Properties!, out _)!;
        Assert.Equal([0xFF], nrBlob.Map(PropertySectionKind.ColumnValues, "V")!.Properties.Single(p => p.Name == "Required").Payload);
        TableDefinition nrAfterTbl = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)nrAfterEntry.Id, p => CopyPage(sNr.Cache, p), D, 8, out _)!, (uint)nrAfterEntry.Id, D, out _)!;
        using (TableCursor verifyCur = TableCursor.Open(sNr.Cache, D, nrAfterTbl, sNr.Pages, 1, out _)!)
        {
            Assert.Equal(MoveOutcome.Moved, verifyCur.MoveFirst());
            Assert.Equal(1, verifyCur.Read("ID").Value.Integer);
            Assert.Equal(NativeKind.Null, verifyCur.Read("V").Value.Kind);
            Assert.Equal(MoveOutcome.ReachedBoundary, verifyCur.MoveNext());
        }

        using var fPgr2 = new MemoryDatabaseFile(pgr2, D.PageSize);
        var cPgr2 = new PageCache(fPgr2, fPgr2.Incarnation, D.PageSize, 256);
        CatalogSnapshot pgr2Cat = CatalogBootstrap.Open(cPgr2, D, fPgr2.PageCount, out _, readProperties: true)!;
        PropertyBlob pgr2NrBlob = PropertyBlob.Read(pgr2Cat.LocalTables(D).Single(e => e.Name == "TNullReq").Properties!, out _)!;
        Assert.Equal(
            pgr2NrBlob.Map(PropertySectionKind.ColumnValues, "V")!.Properties.Single(p => p.Name == "Required").Payload,
            nrBlob.Map(PropertySectionKind.ColumnValues, "V")!.Properties.Single(p => p.Name == "Required").Payload);
    }

    [Fact]
    public void SetFieldColumnPropertyCore_refuses_autonumber_and_unrecorded_column_types_for_metadata_and_validation()
    {
        using var s = new Session(Fixture(), exclusive: false);
        s.Create(new CreateTableRequest(
            "TGuard",
            [new NewField("ID", NewFieldType.Counter), new NewField("B", NewFieldType.YesNo)],
            SchemaRoute.Dao), 1, 1);
        s.SyncExtent();

        SchemaOutcome autoDefault = s.Writer().SetFieldMetadata(s.Workspace, "TGuard", "ID", FieldMetadataProperty.DefaultValue, defaultValue: "1", dateUpdateBits: 2);
        Assert.False(autoDefault.Succeeded);
        Assert.Contains("AutoNumber", autoDefault.Refused!.Value.NotWritten, StringComparison.Ordinal);

        SchemaOutcome autoReq = s.Writer().SetFieldMetadata(s.Workspace, "TGuard", "ID", FieldMetadataProperty.Required, required: true, dateUpdateBits: 2);
        Assert.False(autoReq.Succeeded);
        Assert.Contains("AutoNumber", autoReq.Refused!.Value.NotWritten, StringComparison.Ordinal);

        SchemaOutcome autoRule = s.Writer().SetFieldValidationProperty(s.Workspace, "TGuard", "ID", FieldValidationProperty.ValidationRule, "> 0", dateUpdateBits: 2);
        Assert.False(autoRule.Succeeded);
        Assert.Contains("AutoNumber", autoRule.Refused!.Value.NotWritten, StringComparison.Ordinal);

        SchemaOutcome boolReq = s.Writer().SetFieldMetadata(s.Workspace, "TGuard", "B", FieldMetadataProperty.Required, required: true, dateUpdateBits: 2);
        Assert.False(boolReq.Succeeded);
        Assert.Contains("is not recorded", boolReq.Refused!.Value.NotWritten, StringComparison.Ordinal);
    }
}
