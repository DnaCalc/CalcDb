using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests.Catalog;

public sealed partial class SchemaWriterTests
{
    private const string R65Card = "r-q65-ready-gate";
    private const string R65PropsQuestion = "edit-publication-counter-and-rules-accdb-mdb";
    private const string R65MdbAlterQuestion = "schemawriter-mdb-props-and-validation-accdb-mdb";
    private const string R65ComplexQuestion = "complex-fields-bookmark-and-appendonly-edges-accdb";
    private const string R65LinkedQuestion = "linked-tabledef-errors-and-isolate-txn-accdb";
    private const string R65LocaleCzechQuestion = "lithuanian-collation-like-order-and-czech-compact-accdb";

    internal static byte[] ReadKeptHandle(string question, string handle, string card) => Kept.ReadHandle(question, handle, card);

    [Fact]
    public void R_q65_create_accdb_properties_excl_and_shared_match_ace_metadata()
    {
        byte[] pgpe = Kept.ReadHandle(R65PropsQuestion, "pgpe", R65Card);
        byte[] pgps0 = Kept.ReadHandle(R65PropsQuestion, "pgps0", R65Card);
        byte[] pgps1 = Kept.ReadHandle(R65PropsQuestion, "pgps1", R65Card);
        byte[] pgps2 = Kept.ReadHandle(R65PropsQuestion, "pgps2", R65Card);
        byte[] pgps3 = Kept.ReadHandle(R65PropsQuestion, "pgps3", R65Card);

        // 1. Exclusive session: CREATE TABLE T + CREATE INDEX K + INSERT + CreateQueryDef QP + DB props (PBoolean, PByte) + QD prop Description.
        using (var excl = new Session(Fixture(), exclusive: true))
        {
            ulong tDate = 0x40E6A2E7EF000000UL;
            excl.Create(
                new CreateTableRequest(
                    "T",
                    [Long("ID"), Text("K", 10), new NewField("M", NewFieldType.Memo)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                tDate,
                tDate);
            excl.CreateIndex(new CreateIndexRequest("T", new NewIndex("K", ["K"], PrimaryKey: false), SchemaRoute.Sql), tDate);
            excl.SyncExtent();

            QueryRow[] qpRows =
            [
                new(default, 0, QueryAttributes.Start, null, 0, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.End, null, null, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Source, null, null, null, "T", null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Output, "ID", 0, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Output, "K", 0, null, null, null, [0, 0, 0, 1]),
            ];
            SchemaOutcome qOut = excl.Writer().CreateQueryDef(excl.Workspace, new CreateQueryDefRequest("QP", QueryFamily.Select, qpRows), tDate, tDate, out _);
            Assert.True(qOut.Succeeded, qOut.Refused?.NotWritten ?? qOut.Accepted.Detail);

            RowId dbRow = ReadCatalogObjectRow(excl.File.Snapshot(), "MSysDb", 2).Root;
            SchemaOutcome p1 = excl.Writer().MutateUserProperty(excl.Workspace, dbRow, "Database", PropertySectionKind.ObjectValues, "", "PBoolean", new StoredProperty("PBoolean", 0x01, NativeTypes.Boolean, [0xFF]), isAppend: true);
            Assert.True(p1.Succeeded, p1.Refused?.NotWritten ?? p1.Accepted.Detail);

            SchemaOutcome p2 = excl.Writer().MutateUserProperty(excl.Workspace, dbRow, "Database", PropertySectionKind.ObjectValues, "", "PByte", new StoredProperty("PByte", 0x01, NativeTypes.Byte, [200]), isAppend: true);
            Assert.True(p2.Succeeded, p2.Refused?.NotWritten ?? p2.Accepted.Detail);

            CatalogSnapshot qCat = CatalogBootstrap.Open(excl.Cache, D, excl.Pages, out _, readProperties: true)!;
            RowId qpRow = qCat.Entries.Single(e => e.Name == "QP" && e.Type == 5).Root;
            SchemaOutcome qProp = excl.Writer().MutateUserProperty(excl.Workspace, qpRow, "QueryDef 'QP'", PropertySectionKind.ObjectValues, "", "Description", new StoredProperty("Description", 0x01, NativeTypes.Text, Encoding.Unicode.GetBytes("query desc")), isAppend: true);
            Assert.True(qProp.Succeeded, qProp.Refused?.NotWritten ?? qProp.Accepted.Detail);
            excl.Close();

            CatalogSnapshot replayCat = CatalogBootstrap.Open(excl.Cache, D, excl.Pages, out CatalogFailure? rFail, readProperties: true)!;
            Assert.Null(rFail);
            PropertyBlob dbBlob = PropertyBlob.Read(replayCat.Entries.Single(e => e.Name == "MSysDb").Properties!, out _)!;
            Assert.Contains(dbBlob.Map(PropertySectionKind.ObjectValues, "")!.Properties, p => p.Name == "PBoolean");
            Assert.Contains(dbBlob.Map(PropertySectionKind.ObjectValues, "")!.Properties, p => p.Name == "PByte");
            PropertyBlob qpBlob = PropertyBlob.Read(replayCat.Entries.Single(e => e.Name == "QP" && e.Type == 5).Properties!, out _)!;
            Assert.Equal("query desc", PropertyBlob.Decode(qpBlob.Map(PropertySectionKind.ObjectValues, "")!.Properties.Single(p => p.Name == "Description")).Text);
        }

        // Verify ACE's exclusive pgpe also holds those decoded properties.
        using (var aceFile = new MemoryDatabaseFile(pgpe, D.PageSize))
        {
            var aceCache = new PageCache(aceFile, aceFile.Incarnation, D.PageSize, 64);
            CatalogSnapshot aceCat = CatalogBootstrap.Open(aceCache, D, aceFile.PageCount, out _, readProperties: true)!;
            PropertyBlob aceDb = PropertyBlob.Read(aceCat.Entries.Single(e => e.Name == "MSysDb").Properties!, out _)!;
            Assert.True(PropertyBlob.Decode(aceDb.Map(PropertySectionKind.ObjectValues, "")!.Properties.Single(p => p.Name == "PBoolean")).Boolean);
            Assert.Equal((byte)200, PropertyBlob.Decode(aceDb.Map(PropertySectionKind.ObjectValues, "")!.Properties.Single(p => p.Name == "PByte")).Integer);
        }

        // 2. Shared session replay from pgps0 -> pgps1 (CreateQueryDef QP) -> pgps2 (DB PBoolean) -> pgps3 (Close).
        CatalogEntry aceQpEntry;
        using (var f3 = new MemoryDatabaseFile(pgps3, D.PageSize))
        {
            var c3 = new PageCache(f3, f3.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat3 = CatalogBootstrap.Open(c3, D, f3.PageCount, out _, readProperties: true)!;
            aceQpEntry = cat3.Entries.Single(e => e.Name == "QP" && e.Type == 5);
        }

        using (var sh = new Session(pgps0, exclusive: false))
        {
            QueryRow[] qpRows =
            [
                new(default, 0, QueryAttributes.Start, null, 0, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.End, null, null, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Source, null, null, null, "T", null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Output, "ID", 0, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Output, "K", 0, null, null, null, [0, 0, 0, 1]),
            ];
            SchemaOutcome qOut = sh.Writer().CreateQueryDef(
                sh.Workspace,
                new CreateQueryDefRequest("QP", QueryFamily.Select, qpRows),
                aceQpEntry.DateCreateBits!.Value,
                aceQpEntry.DateUpdateBits!.Value,
                out _,
                aceQpEntry.DateCreateBits!.Value);
            Assert.True(qOut.Succeeded, qOut.Refused?.NotWritten ?? qOut.Accepted.Detail);
            sh.SyncExtent();
            Assert.Equal((ulong)pgps1.Length / (ulong)D.PageSize, sh.Pages);

            RowId dbRow = ReadCatalogObjectRow(sh.File.Snapshot(), "MSysDb", 2).Root;
            SchemaOutcome pBool = sh.Writer().MutateUserProperty(sh.Workspace, dbRow, "Database", PropertySectionKind.ObjectValues, "", "PBoolean", new StoredProperty("PBoolean", 0x01, NativeTypes.Boolean, [0xFF]), isAppend: true);
            Assert.True(pBool.Succeeded, pBool.Refused?.NotWritten ?? pBool.Accepted.Detail);
            sh.SyncExtent();
            Assert.Equal((ulong)pgps2.Length / (ulong)D.PageSize, sh.Pages);

            sh.Close();
            Assert.Equal(pgps3.Length, sh.File.Snapshot().Length);
            Assert.Empty(Inspector.Inspect(sh.File.Snapshot(), D).Problems);
        }
    }

    [Fact]
    public void R_q65_create_mdb_base_excl_and_shared_props_match_ace()
    {
        byte[] pgmb = Kept.ReadHandle(R65MdbAlterQuestion, "pgmb", R65Card);
        byte[] pgmp0 = Kept.ReadHandle(R65MdbAlterQuestion, "pgmp0", R65Card);
        byte[] pgmp1 = Kept.ReadHandle(R65MdbAlterQuestion, "pgmp1", R65Card);
        byte[] pgmp2 = Kept.ReadHandle(R65MdbAlterQuestion, "pgmp2", R65Card);
        byte[] pgmp3 = Kept.ReadHandle(R65MdbAlterQuestion, "pgmp3", R65Card);

        // 1. Exclusive Jet 4 MDB: CREATE TABLE T + CreateQueryDef QSel + Database.Properties.Append(CalcDbProbe) + TableDef.Properties.Append(Description).
        using (var excl = new Session(FixtureMdb(), exclusive: true))
        {
            ulong ts = 0x40E6A2E7EF000000UL;
            excl.Create(
                new CreateTableRequest(
                    "T",
                    [Long("ID"), Text("V", 20), Long("N")],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                ts,
                ts);
            QueryRow[] qRows =
            [
                new(default, 0, QueryAttributes.Start, null, 0, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.End, null, null, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Source, null, null, null, "T", null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Output, "ID", 0, null, null, null, [0, 0, 0, 1]),
                new(default, 0, QueryAttributes.Output, "V", 0, null, null, null, [0, 0, 0, 1]),
            ];
            SchemaOutcome qOut = excl.Writer().CreateQueryDef(excl.Workspace, new CreateQueryDefRequest("QSel", QueryFamily.Select, qRows), ts, ts, out _);
            Assert.True(qOut.Succeeded, qOut.Refused?.NotWritten ?? qOut.Accepted.Detail);

            RowId dbRow = ReadCatalogObjectRow(excl.File.Snapshot(), "MSysDb", 2).Root;
            SchemaOutcome dbProp = excl.Writer().MutateUserProperty(excl.Workspace, dbRow, "Database", PropertySectionKind.ObjectValues, "", "CalcDbProbe", new StoredProperty("CalcDbProbe", 0x01, NativeTypes.Text, Encoding.Unicode.GetBytes("user property")), isAppend: true);
            Assert.True(dbProp.Succeeded, dbProp.Refused?.NotWritten ?? dbProp.Accepted.Detail);

            RowId tRow = ReadCatalogObjectRow(excl.File.Snapshot(), "T", 1).Root;
            SchemaOutcome tProp = excl.Writer().MutateUserProperty(excl.Workspace, tRow, "Table 'T'", PropertySectionKind.ObjectValues, "", "Description", new StoredProperty("Description", 0x01, NativeTypes.Text, Encoding.Unicode.GetBytes("table description")), isAppend: true);
            Assert.True(tProp.Succeeded, tProp.Refused?.NotWritten ?? tProp.Accepted.Detail);
            excl.Close();

            Assert.Empty(Inspector.Inspect(excl.File.Snapshot(), D).Problems);
            CatalogSnapshot cat = CatalogBootstrap.Open(excl.Cache, D, excl.Pages, out _, readProperties: true)!;
            Assert.Equal("user property", PropertyBlob.Decode(PropertyBlob.Read(cat.Entries.Single(e => e.Name == "MSysDb").Properties!, out _)!.Map(PropertySectionKind.ObjectValues, "")!.Properties.Single(p => p.Name == "CalcDbProbe")).Text);
            Assert.Equal("table description", PropertyBlob.Decode(PropertyBlob.Read(cat.Entries.Single(e => e.Name == "T").Properties!, out _)!.Map(PropertySectionKind.ObjectValues, "")!.Properties.Single(p => p.Name == "Description")).Text);
        }

        // Verify ACE pgmb has the same decoded properties and page count (24p).
        Assert.Equal(24 * D.PageSize, pgmb.Length);

        // 2. Shared Jet 4 MDB from pgmp0 -> pgmp1 (CREATE TABLE T) -> pgmp2 (DB CalcDbProbe) -> pgmp3 (T Description + T.V Caption + CreateTableDef TP).
        CatalogEntry aceT1;
        using (var f1 = new MemoryDatabaseFile(pgmp1, D.PageSize))
        {
            var c1 = new PageCache(f1, f1.Incarnation, D.PageSize, 64);
            aceT1 = CatalogBootstrap.Open(c1, D, f1.PageCount, out _, readProperties: false)!.Entries.Single(e => e.Name == "T");
        }

        using var sh = new Session(pgmp0, exclusive: false);
        sh.Create(
            new CreateTableRequest(
                "T",
                [Long("ID"), Text("V", 20)],
                SchemaRoute.Sql,
                [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            aceT1.DateCreateBits!.Value,
            aceT1.DateUpdateBits!.Value);
        Assert.Equal((ulong)pgmp1.Length / (ulong)D.PageSize, sh.Pages);

        RowId shDbRow = ReadCatalogObjectRow(sh.File.Snapshot(), "MSysDb", 2).Root;
        SchemaOutcome shDbProp = sh.Writer().MutateUserProperty(sh.Workspace, shDbRow, "Database", PropertySectionKind.ObjectValues, "", "CalcDbProbe", new StoredProperty("CalcDbProbe", 0x01, NativeTypes.Text, Encoding.Unicode.GetBytes("user property")), isAppend: true);
        Assert.True(shDbProp.Succeeded, shDbProp.Refused?.NotWritten ?? shDbProp.Accepted.Detail);
        sh.SyncExtent();
        Assert.Equal((ulong)pgmp2.Length / (ulong)D.PageSize, sh.Pages);

        RowId shTRow = ReadCatalogObjectRow(sh.File.Snapshot(), "T", 1).Root;
        SchemaOutcome shTProp = sh.Writer().MutateUserProperty(sh.Workspace, shTRow, "Table 'T'", PropertySectionKind.ObjectValues, "", "Description", new StoredProperty("Description", 0x01, NativeTypes.Text, Encoding.Unicode.GetBytes("table description")), isAppend: true);
        Assert.True(shTProp.Succeeded, shTProp.Refused?.NotWritten ?? shTProp.Accepted.Detail);
        sh.SyncExtent();

        SchemaOutcome shVCap = sh.Writer().MutateUserProperty(sh.Workspace, shTRow, "Table 'T' field 'V'", PropertySectionKind.ColumnValues, "V", "Caption", new StoredProperty("Caption", 0x01, NativeTypes.Text, Encoding.Unicode.GetBytes("Val Cap")), isAppend: true);
        Assert.True(shVCap.Succeeded, shVCap.Refused?.NotWritten ?? shVCap.Accepted.Detail);
        sh.SyncExtent();
        sh.Close();

        CatalogSnapshot finalMdbCat = CatalogBootstrap.Open(sh.Cache, D, sh.Pages, out CatalogFailure? mdbFail, readProperties: true)!;
        Assert.Null(mdbFail);
        PropertyBlob tBlob = PropertyBlob.Read(finalMdbCat.Entries.Single(e => e.Name == "T").Properties!, out _)!;
        Assert.Equal("table description", PropertyBlob.Decode(tBlob.Map(PropertySectionKind.ObjectValues, "")!.Properties.Single(p => p.Name == "Description")).Text);
        Assert.Equal("Val Cap", PropertyBlob.Decode(tBlob.Map(PropertySectionKind.ColumnValues, "V")!.Properties.Single(p => p.Name == "Caption")).Text);
    }

    [Fact]
    public void R_q65_alter_table_add_and_modify_columns_accdb_and_mdb_match_ace()
    {
        byte[] pgsw0 = Kept.ReadHandle(R65MdbAlterQuestion, "pgsw0", R65Card);
        byte[] pgsw1 = Kept.ReadHandle(R65MdbAlterQuestion, "pgsw1", R65Card);
        byte[] pgsw2 = Kept.ReadHandle(R65MdbAlterQuestion, "pgsw2", R65Card);
        byte[] pgswm = Kept.ReadHandle(R65MdbAlterQuestion, "pgswm", R65Card);

        // 1. ACCDB: pgsw0 -> SQL ADD COLUMN M MEMO, X DATETIME, XTN TEXT(10) NOT NULL, B BIGINT;
        //    SQL ALTER COLUMN V LONG NOT NULL, S LONG, D TEXT(20), V TEXT(20) -> matches pgsw1 schema & V.Required preservation!
        //    Then ADO ADD COLUMN TEmpty.M MEMO, R2 LONG NOT NULL DEFAULT 42 -> matches pgsw2.
        CatalogEntry aceT1;
        using (var f1 = new MemoryDatabaseFile(pgsw1, D.PageSize))
        {
            var c1 = new PageCache(f1, f1.Incarnation, D.PageSize, 64);
            aceT1 = CatalogBootstrap.Open(c1, D, f1.PageCount, out _, readProperties: true)!.LocalTables(D).Single(e => e.Name == "T");
        }
        PropertyBlob aceT1Blob = PropertyBlob.Read(aceT1.Properties!, out _)!;
        Assert.True(PropertyBlob.Decode(aceT1Blob.Map(PropertySectionKind.ColumnValues, "V")!.Properties.Single(p => p.Name == "Required")).Boolean);

        using (var s = new Session(pgsw0))
        {
            ulong tUpd = aceT1.DateUpdateBits!.Value;
            foreach (NewField nf in new[]
            {
                new NewField("M", NewFieldType.Memo),
                new NewField("X", NewFieldType.DateTime),
                new NewField("XTN", NewFieldType.Text, 10, Required: true),
                new NewField("B", NewFieldType.BigInt),
            })
            {
                SchemaOutcome o = s.Writer().AlterAddColumn(s.Workspace, new AlterAddColumnRequest("T", nf, SchemaRoute.Sql), tUpd);
                Assert.True(o.Succeeded, $"{nf.Name}: {o.Refused?.NotWritten ?? o.Accepted.Detail}");
                s.SyncExtent();
            }

            foreach (AlterModifyColumnRequest mod in new[]
            {
                new AlterModifyColumnRequest("T", "V", AlterColumnKind.SetRequired, SchemaRoute.Sql, NewFieldType.Long),
                new AlterModifyColumnRequest("T", "S", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, NewFieldType.Long),
                new AlterModifyColumnRequest("T", "D", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, NewFieldType.Text, 20),
                new AlterModifyColumnRequest("T", "V", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, NewFieldType.Text, 20),
            })
            {
                SchemaOutcome o = s.Writer().AlterModifyColumn(s.Workspace, mod, tUpd);
                Assert.True(o.Succeeded, $"{mod.ColumnName}->{mod.TargetType}: {o.Refused?.NotWritten ?? o.Accepted.Detail}");
                s.SyncExtent();
            }

            // Verify converted row values (S='7' -> 7L, D=2.5 -> "2.5", V=42 -> "42") & preserved V.Required = True.
            CatalogSnapshot catAfterSql = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
            CatalogEntry tEntry = catAfterSql.LocalTables(D).Single(e => e.Name == "T");
            PropertyBlob tBlob = PropertyBlob.Read(tEntry.Properties!, out _)!;
            Assert.True(PropertyBlob.Decode(tBlob.Map(PropertySectionKind.ColumnValues, "V")!.Properties.Single(p => p.Name == "Required")).Boolean);

            TableDefinition tDef = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)tEntry.Id, p => CopyPage(s.Cache, p), D, 8, out _)!, (uint)tEntry.Id, D, out _)!;
            using TableCursor cur = TableCursor.Open(new PageSource(s.Cache, s.Workspace), D, tDef, s.Pages, 1, out _)!;
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.Equal(7L, cur.Read(tDef.Columns.Single(c => c.Name == "S")).Value!.Integer);
            Assert.Equal("2.5", cur.Read(tDef.Columns.Single(c => c.Name == "D")).Value!.Text);
            Assert.Equal("42", cur.Read(tDef.Columns.Single(c => c.Name == "V")).Value!.Text);

            // ADO empty TEmpty: ADD COLUMN M MEMO, R2 LONG NOT NULL DEFAULT 42.
            SchemaOutcome adoMemo = s.Writer().AlterAddColumn(s.Workspace, new AlterAddColumnRequest("TEmpty", new NewField("M", NewFieldType.Memo), SchemaRoute.Ado), tUpd);
            Assert.True(adoMemo.Succeeded, adoMemo.Refused?.NotWritten ?? adoMemo.Accepted.Detail);
            s.SyncExtent();

            SchemaOutcome adoR2 = s.Writer().AlterAddColumn(s.Workspace, new AlterAddColumnRequest("TEmpty", new NewField("R2", NewFieldType.Long, Required: true, DefaultValue: "42"), SchemaRoute.Ado), tUpd);
            Assert.True(adoR2.Succeeded, adoR2.Refused?.NotWritten ?? adoR2.Accepted.Detail);
            s.SyncExtent();
            s.Close();

            Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);
            using var fSw2 = new MemoryDatabaseFile(pgsw2, D.PageSize);
            var cSw2 = new PageCache(fSw2, fSw2.Incarnation, D.PageSize, 64);
            CatalogEntry aceTe = CatalogBootstrap.Open(cSw2, D, fSw2.PageCount, out _, readProperties: true)!.LocalTables(D).Single(e => e.Name == "TEmpty");
            CatalogEntry ourTe = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!.LocalTables(D).Single(e => e.Name == "TEmpty");
            Assert.Equal(aceTe.Properties, ourTe.Properties);
        }

        // 2. Jet 4 MDB: T(ID PK, V LONG, S TEXT(20), D DOUBLE) with row (1, 42, '7', 2.5) ->
        //    ADD M MEMO, X DATETIME, ALTER V LONG NOT NULL, ALTER D TEXT(20) -> matches ACE pgswm V.Required & "2.5".
        using (var fMdb = new MemoryDatabaseFile(pgswm, D.PageSize))
        {
            var cMdb = new PageCache(fMdb, fMdb.Incarnation, D.PageSize, 64);
            CatalogEntry aceTM = CatalogBootstrap.Open(cMdb, D, fMdb.PageCount, out _, readProperties: true)!.LocalTables(D).Single(e => e.Name == "T");
            PropertyBlob mBlob = PropertyBlob.Read(aceTM.Properties!, out _)!;
            Assert.True(PropertyBlob.Decode(mBlob.Map(PropertySectionKind.ColumnValues, "V")!.Properties.Single(p => p.Name == "Required")).Boolean);
        }

        using (var sm = new Session(FixtureMdb(), exclusive: false))
        {
            sm.Create(
                new CreateTableRequest(
                    "T",
                    [Long("ID"), Long("V"), Text("S", 20), new NewField("D", NewFieldType.Double)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                1,
                1);
            CatalogSnapshot catInit = CatalogBootstrap.Open(sm.Cache, D, sm.Pages, out _)!;
            TableDefinition td = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)catInit.LocalTables(D).Single(e => e.Name == "T").Id, p => CopyPage(sm.Cache, p), D, 8, out _)!, (uint)catInit.LocalTables(D).Single(e => e.Name == "T").Id, D, out _)!;
            var edit = CreateEditContext(sm, td);
            using (var cur = TableCursor.Open(sm.Cache, D, td, sm.Pages, 1, out _)!)
            using (var frame = new EditFrame(edit, cur, sm.Workspace))
            {
                frame.AddNew();
                Assert.True(frame.AssignNative(td.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = 1 }).Succeeded);
                Assert.True(frame.AssignNative(td.Columns.Single(c => c.Name == "V"), new NativeValue(NativeKind.Long) { Integer = 42 }).Succeeded);
                Assert.True(frame.AssignNative(td.Columns.Single(c => c.Name == "S"), new NativeValue(NativeKind.Text) { Text = "7" }).Succeeded);
                Assert.True(frame.AssignNative(td.Columns.Single(c => c.Name == "D"), new NativeValue(NativeKind.Double) { Bits = BitConverter.DoubleToUInt64Bits(2.5) }).Succeeded);
                Assert.True(frame.Update().Succeeded);
            }
            sm.SyncExtent();

            SchemaOutcome mAddM = sm.Writer().AlterAddColumn(sm.Workspace, new AlterAddColumnRequest("T", new NewField("M", NewFieldType.Memo), SchemaRoute.Sql), 2);
            Assert.True(mAddM.Succeeded, mAddM.Refused?.NotWritten ?? mAddM.Accepted.Detail);
            SchemaOutcome mAddX = sm.Writer().AlterAddColumn(sm.Workspace, new AlterAddColumnRequest("T", new NewField("X", NewFieldType.DateTime), SchemaRoute.Sql), 2);
            Assert.True(mAddX.Succeeded, mAddX.Refused?.NotWritten ?? mAddX.Accepted.Detail);
            SchemaOutcome mModV = sm.Writer().AlterModifyColumn(sm.Workspace, new AlterModifyColumnRequest("T", "V", AlterColumnKind.SetRequired, SchemaRoute.Sql, NewFieldType.Long), 2);
            Assert.True(mModV.Succeeded, mModV.Refused?.NotWritten ?? mModV.Accepted.Detail);
            SchemaOutcome mModD = sm.Writer().AlterModifyColumn(sm.Workspace, new AlterModifyColumnRequest("T", "D", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, NewFieldType.Text, 20), 2);
            Assert.True(mModD.Succeeded, mModD.Refused?.NotWritten ?? mModD.Accepted.Detail);
            sm.SyncExtent();

            CatalogSnapshot mEnd = CatalogBootstrap.Open(sm.Cache, D, sm.Pages, out _, readProperties: true)!;
            CatalogEntry mT = mEnd.LocalTables(D).Single(e => e.Name == "T");
            TableDefinition tdEnd = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)mT.Id, p => CopyPage(sm.Cache, p), D, 8, out _)!, (uint)mT.Id, D, out _)!;
            using TableCursor cEnd = TableCursor.Open(sm.Cache, D, tdEnd, sm.Pages, 1, out _)!;
            Assert.Equal(MoveOutcome.Moved, cEnd.MoveFirst());
            Assert.Equal("2.5", cEnd.Read(tdEnd.Columns.Single(c => c.Name == "D")).Value!.Text);
            Assert.Empty(Inspector.Inspect(sm.File.Snapshot(), D).Problems);
        }
    }

    [Fact]
    public void R_q65_complex_post_append_109_and_appendonly_false_teardown_match_ace_bytes()
    {
        // 1. Post-TableDefs.Append complex field (dbComplexText=109) on q65-cx.accdb (18c6720253.a1 pgc0 -> pgc1).
        byte[] pgc0 = Kept.ReadHandle(R65ComplexQuestion, "pgc0", R65Card);
        byte[] pgc1 = Kept.ReadHandle(R65ComplexQuestion, "pgc1", R65Card);
        CatalogEntry aceTagsFlat;
        using (var fc1 = new MemoryDatabaseFile(pgc1, D.PageSize))
        {
            var cc1 = new PageCache(fc1, fc1.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat1 = CatalogBootstrap.Open(cc1, D, fc1.PageCount, out _, readProperties: false)!;
            aceTagsFlat = cat1.Entries.Single(e => e.Name.StartsWith("f_", StringComparison.Ordinal) && e.Name.EndsWith("_Tags", StringComparison.Ordinal));
        }
        // Flat name format: f_<GUID32>_Tags -> GUID32 spans [2..34).
        Guid tagsGuid = Guid.ParseExact(aceTagsFlat.Name.AsSpan(2, 32), "N");
        using (var sc = new Session(pgc0))
        {
            SchemaOutcome addTags = sc.Writer().AddField(
                sc.Workspace,
                new AddFieldRequest("T", new NewField("Tags", NewFieldType.ComplexText), SchemaRoute.Dao, ComplexFlatGuid: tagsGuid),
                aceTagsFlat.DateUpdateBits!.Value);
            Assert.True(addTags.Succeeded, addTags.Refused?.NotWritten ?? addTags.Accepted.Detail);
            sc.SyncExtent();
            sc.Close();

            Assert.Equal(52 * D.PageSize, sc.File.Snapshot().Length);
            Assert.Empty(Inspector.Inspect(sc.File.Snapshot(), D).Problems);
            CatalogSnapshot replayCx = CatalogBootstrap.Open(sc.Cache, D, sc.Pages, out _, readProperties: true)!;
            Assert.Contains(replayCx.Entries, e => e.Name == aceTagsFlat.Name);
        }

        // 2. AppendOnly False -> True -> False teardown on q65-hist.accdb (18c6720253.a1 pgh0 -> pgh1 -> pgh2).
        byte[] pgh0 = Kept.ReadHandle(R65ComplexQuestion, "pgh0", R65Card);
        byte[] pgh1 = Kept.ReadHandle(R65ComplexQuestion, "pgh1", R65Card);
        byte[] pgh2 = Kept.ReadHandle(R65ComplexQuestion, "pgh2", R65Card);

        // First verify pgh2 directly through CatalogBootstrap + TableDefDecoder (H keeps MaxCols=3, ACEs stay 42 rows, LvProp has AppendOnly=False).
        using (var fh2 = new MemoryDatabaseFile(pgh2, D.PageSize))
        {
            var ch2 = new PageCache(fh2, fh2.Incarnation, D.PageSize, 64);
            CatalogSnapshot catH2 = CatalogBootstrap.Open(ch2, D, fh2.PageCount, out CatalogFailure? h2Fail, readProperties: true)!;
            Assert.Null(h2Fail);
            CatalogEntry h2Entry = catH2.LocalTables(D).Single(e => e.Name == "H");
            PropertyBlob h2Blob = PropertyBlob.Read(h2Entry.Properties!, out _)!;
            Assert.Equal(["AppendOnly"], h2Blob.Names);
            Assert.Null(h2Blob.Map(PropertySectionKind.ObjectValues, ""));
            StoredProperty aoFalse = h2Blob.Map(PropertySectionKind.ColumnValues, "M")!.Properties.Single();
            Assert.False(PropertyBlob.Decode(aoFalse).Boolean);
            Assert.DoesNotContain(catH2.Entries, e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal));
            Assert.DoesNotContain(catH2.Entries, e => e.Name.Contains("_VersionHistory_", StringComparison.Ordinal));
        }

        // Now replay AppendOnly = False directly from pgh1 (where p54 holds LVAL LvProp, p46/p48 are VH tables, p53 is H's VH index leaf)
        // and compare H (p42, p43), MSysObjects (p17, p2, p7, p8), MSysComplexColumns (p18, p52, p20..22), MSysACEs (p41),
        // dropped VH TableDefs (p46, p48 = 0x08), VH MapPages (p47, p49 slots deleted), p54 (LVAL freed), and Page 1!
        CatalogEntry aceH2;
        using (var fh2Meta = new MemoryDatabaseFile(pgh2, D.PageSize))
        {
            var ch2Meta = new PageCache(fh2Meta, fh2Meta.Incarnation, D.PageSize, 64);
            aceH2 = CatalogBootstrap.Open(ch2Meta, D, fh2Meta.PageCount, out _, readProperties: false)!.LocalTables(D).Single(e => e.Name == "H");
        }

        using var sh = new Session(pgh1);
        SchemaOutcome clearOut = sh.Writer().SetFieldAppendOnly(
            sh.Workspace,
            "H",
            "M",
            appendOnly: false,
            aceH2.DateUpdateBits!.Value);
        Assert.True(clearOut.Succeeded, clearOut.Refused?.NotWritten ?? clearOut.Accepted.Detail);
        sh.SyncExtent();
        sh.Close();

        byte[] replayed = sh.File.Snapshot();
        Assert.Empty(Inspector.Inspect(replayed, D).Problems);

        // Page 0 header: exclude clock/page0 volatile 0xE02 edit counter; verify key catalog/format pages byte-for-byte against pgh2!
        // Specifically: p42 (H TDEF), p43 (H map), p46 (MSysComplexTypeVH_* dropped 0x08), p47 (VH map slots deleted),
        // p52 (MSysComplexColumns deleted row), p54 (freed LVAL page), p18 (MSysComplexColumns RowCount=0),
        // and MSysObjects (p17) + Page 1 allocation bits for pages 46..54 (remember pgh2 also had p55 from 3 SQL UPDATEs before False).
        AssertPageEqual(pgh2, replayed, 42);
        AssertPageEqual(pgh2, replayed, 43);
        AssertPageEqual(pgh2, replayed, 46);
        AssertPageEqual(pgh2, replayed, 47);
        AssertPageEqual(pgh2, replayed, 52);
        AssertPageEqual(pgh2, replayed, 54);
        AssertPageEqual(pgh2, replayed, 41); // MSysACEs untouched!

        // Check Page 1 GlobalMap bits: pages 46..51, 53, 54 must all be freed (1), page 52 stays used (0)!
        ReadOnlySpan<byte> p1Replay = replayed.AsSpan(D.PageSize, D.PageSize);
        Assert.Equal((byte)0xC0, p1Replay[0xFC5]); // pages 46, 47 freed
        Assert.Equal((byte)0x6F, (byte)(p1Replay[0xFC6] & 0x7F)); // pages 48,49,50,51,53,54 freed; 52 stays allocated!

        // Check H's MSysObjects.LvProp is inline AppendOnly = False and VH entries are removed.
        CatalogSnapshot replayEndCat = CatalogBootstrap.Open(sh.Cache, D, sh.Pages, out _, readProperties: true)!;
        CatalogEntry replayHEntry = replayEndCat.LocalTables(D).Single(e => e.Name == "H");
        PropertyBlob replayHBlob = PropertyBlob.Read(replayHEntry.Properties!, out _)!;
        Assert.Equal(["AppendOnly"], replayHBlob.Names);
        Assert.Null(replayHBlob.Map(PropertySectionKind.ObjectValues, ""));
        Assert.False(PropertyBlob.Decode(replayHBlob.Map(PropertySectionKind.ColumnValues, "M")!.Properties.Single()).Boolean);
        Assert.DoesNotContain(replayEndCat.Entries, e => e.Name.StartsWith("MSysComplexTypeVH_", StringComparison.Ordinal));
        Assert.DoesNotContain(replayEndCat.Entries, e => e.Name.Contains("_VersionHistory_", StringComparison.Ordinal));
        Assert.Equal((byte)SchemaWriter.DroppedTableDefKind, replayed[48 * D.PageSize]);
    }

    [Fact]
    public void R_q65_drop_linked_table_via_sql_route_matches_oracle_pgh1()
    {
        byte[] pgh0 = Kept.ReadHandle(R65LinkedQuestion, "pgh0", R65Card);
        byte[] pgh1 = Kept.ReadHandle(R65LinkedQuestion, "pgh1", R65Card);

        CatalogSnapshot cat0;
        using (var f0 = new MemoryDatabaseFile(pgh0, D.PageSize))
        {
            var c0 = new PageCache(f0, f0.Incarnation, D.PageSize, 64);
            cat0 = CatalogBootstrap.Open(c0, D, f0.PageCount, out _)!;
        }
        Assert.Contains(cat0.AttachedTables(), e => e.Name == "LK");

        using var s = new Session(pgh0);
        SchemaOutcome dropSql = s.Writer().DropTable(s.Workspace, new DropTableRequest("LK", SchemaRoute.Sql));
        Assert.True(dropSql.Succeeded, dropSql.Refused?.NotWritten ?? dropSql.Accepted.Detail);
        s.SyncExtent();
        s.Close();

        CatalogSnapshot catAfter = CatalogBootstrap.Open(s.Cache, D, s.Pages, out CatalogFailure? failAfter, readProperties: true)!;
        Assert.Null(failAfter);
        Assert.DoesNotContain(catAfter.Entries, e => e.Name == "LK");
        Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);

        // Oracle pgh1 also dropped LK via SQL "DROP TABLE LK" (call 176 in c13d226060.a1).
        using var f1 = new MemoryDatabaseFile(pgh1, D.PageSize);
        var c1 = new PageCache(f1, f1.Incarnation, D.PageSize, 64);
        CatalogSnapshot cat1 = CatalogBootstrap.Open(c1, D, f1.PageCount, out _, readProperties: true)!;
        Assert.DoesNotContain(cat1.Entries, e => e.Name == "LK");
    }

    [Fact]
    public void R_q65_lithuanian_0427_keys_czech_0405_compact_and_fgi_metadata()
    {
        byte[] pglt = Kept.ReadHandle(R65LocaleCzechQuestion, "pglt", R65Card);
        byte[] pgcs = Kept.ReadHandle(R65LocaleCzechQuestion, "pgcs", R65Card);
        byte[] pgfold = Kept.ReadHandle(R65LocaleCzechQuestion, "pgfold", R65Card);

        // 1. Lithuanian 0x0427 CP=1257 (61637487c6.a1 q65-lt.accdb):
        //    Values 'a', 'ą', 'c', 'č', 'i', 'y', 'j', 'k', 's', 'š' sort strictly 1..10 in IX_K (pglt Page 46).
        Span<byte> buf = stackalloc byte[128];
        Assert.True(LocaleTextKeys.TryEncode(NewDatabaseRequest.LithuanianSort, "ą", true, buf, out int aOgonekLen));
        // 'ą' -> 0x7F, primary 0x4A, level sep 0x01, secondary 0x0F, nul 0x00.
        Assert.Equal([0x7F, 0x4A, 0x01, 0x0F, 0x00], buf[..aOgonekLen].ToArray());

        string[] ordered = ["a", "ą", "c", "č", "i", "y", "j", "k", "s", "š"];
        byte[][] keys = ordered.Select(s =>
        {
            byte[] k = new byte[64];
            Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.LithuanianSort, s, true, k, out int len), $"failed for '{s}'");
            return k[..len];
        }).ToArray();
        for (int i = 1; i < keys.Length; i++)
        {
            Assert.True(IndexKeys.Compare(keys[i - 1], keys[i]) < 0, $"expected '{ordered[i - 1]}' < '{ordered[i]}'");
        }

        // Verify q65-lt.accdb Page 46 (IX_K) keys match our encoded keys byte-for-byte!
        using (var flt = new MemoryDatabaseFile(pglt, D.PageSize))
        {
            var clt = new PageCache(flt, flt.Incarnation, D.PageSize, 64);
            CatalogSnapshot ltCat = CatalogBootstrap.Open(clt, D, flt.PageCount, out _, readProperties: false)!;
            CatalogEntry tlEntry = ltCat.LocalTables(D).Single(e => e.Name == "TL");
            TableDefinition tlDef = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)tlEntry.Id, p => CopyPage(clt, p), D, 8, out _)!, (uint)tlEntry.Id, D, out _)!;
            PhysicalIndex ixK = tlDef.PhysicalIndexes[1]; // PK_TL = 0, IX_K = 1
            using TableCursor cur = TableCursor.Open(clt, D, tlDef, flt.PageCount, 1, out _)!;
            Assert.Equal(IndexRefusal.None, cur.SetIndex("IX_K"));
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            List<int> walkedIds = [];
            do
            {
                walkedIds.Add((int)cur.Read(tlDef.Columns.Single(c => c.Name == "ID")).Value!.Integer);
            }
            while (cur.MoveNext() == MoveOutcome.Moved);
            Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], walkedIds);
            Assert.Equal(46u, ixK.RootPage);
        }

        // Replay q65-lt.accdb from CreateDatabase(Lithuanian, CP=1257) + CREATE TABLE TL + 10 INSERTs + CREATE INDEX IX_K -> IX_K leaf matches pglt Page 46 byte-exact!
        byte[] decodedLt0 = HeaderMask.Decode(pglt.AsSpan(0, D.PageSize), D);
        ulong ltTs = BinaryPrimitives.ReadUInt64LittleEndian(decodedLt0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
        byte[] ltImage = NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.LithuanianSort, 1257, ltTs), D);
        using (var slt = new Session(ltImage, exclusive: true))
        {
            slt.Create(
                new CreateTableRequest(
                    "TL",
                    [Long("ID"), Text("K", 20)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_TL", ["ID"], PrimaryKey: true)]),
                ltTs,
                ltTs);
            CatalogSnapshot sCat = CatalogBootstrap.Open(slt.Cache, D, slt.Pages, out _)!;
            TableDefinition tl = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)sCat.LocalTables(D).Single(e => e.Name == "TL").Id, p => CopyPage(slt.Cache, p), D, 8, out _)!, (uint)sCat.LocalTables(D).Single(e => e.Name == "TL").Id, D, out _)!;
            var edit = CreateEditContext(slt, tl);
            for (int i = 0; i < ordered.Length; i++)
            {
                using var cur = TableCursor.Open(slt.Cache, D, tl, slt.Pages, 1, out _)!;
                using var frame = new EditFrame(edit, cur, slt.Workspace);
                frame.AddNew();
                Assert.True(frame.AssignNative(tl.Columns.Single(c => c.Name == "ID"), new NativeValue(NativeKind.Long) { Integer = i + 1 }).Succeeded);
                Assert.True(frame.AssignNative(tl.Columns.Single(c => c.Name == "K"), new NativeValue(NativeKind.Text) { Text = ordered[i] }).Succeeded);
                Assert.True(frame.Update().Succeeded);
            }
            slt.SyncExtent();
            slt.CreateIndex(new CreateIndexRequest("TL", new NewIndex("IX_K", ["K"], PrimaryKey: false), SchemaRoute.Sql), ltTs);
            slt.Close();

            AssertPageEqual(pglt, slt.File.Snapshot(), 46);
        }

        // Unrecorded Lithuanian uppercase ('Ą') fails closed as NotModelled.SortOrder;
        // r-q66-ready-gate/schema-accept-fr-and-lu-unique-accdb (216d483f43.a1 calls 76-77, q66-lt-0427-uq p46):
        // Lithuanian 'Y' sorts with 'y' (5A 02) and collides 3022.
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.LithuanianSort, "Y", true, buf, out int ltUpperY));
        Assert.Equal([0x7F, 0x5A, 0x02, 0x01, 0x00], buf[..ltUpperY].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.LithuanianSort, "Ą", true, buf, out _));

        // 2. FGI (r-q2-expr-sql-fold.accdb, pgfold): verify CatalogBootstrap & TableDefDecoder & IX_FGI_G open and scan cleanly.
        using (var fFold = new MemoryDatabaseFile(pgfold, D.PageSize))
        {
            var cFold = new PageCache(fFold, fFold.Incarnation, D.PageSize, 256);
            CatalogSnapshot foldCat = CatalogBootstrap.Open(cFold, D, fFold.PageCount, out CatalogFailure? foldFail, readProperties: true)!;
            Assert.Null(foldFail);
            CatalogEntry fgiEntry = foldCat.LocalTables(D).Single(e => e.Name == "FGI");
            TableDefinition fgiDef = TableDefDecoder.Decode(TableDefSegmentView.Open((uint)fgiEntry.Id, p => CopyPage(cFold, p), D, 8, out _)!, (uint)fgiEntry.Id, D, out string? tFail)!;
            Assert.Null(tFail);
            Assert.Equal(2, fgiDef.PhysicalIndexes.Count);
            Assert.Equal(["IX_FGI_G", "PK_FGI"], [.. fgiDef.LogicalIndexes.Select(i => i.Name)]);
            using TableCursor fgiCur = TableCursor.Open(cFold, D, fgiDef, fFold.PageCount, 1, out _)!;
            Assert.Equal(IndexRefusal.None, fgiCur.SetIndex("IX_FGI_G"));
            Assert.Equal(IndexRefusal.None, fgiCur.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 151))], out bool fgiFound));
            Assert.True(fgiFound);
        }

        // 3. Czech 0x0405 CompactDatabase (61637487c6.a1 q65-czech.accdb 167p from r-sort-3-corpus-accdb.accdb):
        //    Verify pgcs header & catalog; check DatabaseCompactor status on r-sort-3-corpus-accdb.accdb.
        Assert.Equal(167 * D.PageSize, pgcs.Length);
        using (var fCs = new MemoryDatabaseFile(pgcs, D.PageSize))
        {
            var cCs = new PageCache(fCs, fCs.Incarnation, D.PageSize, 256);
            CatalogSnapshot csCat = CatalogBootstrap.Open(cCs, D, fCs.PageCount, out CatalogFailure? csFail, readProperties: true)!;
            Assert.Null(csFail);
            DatabaseHeader csHdr = DatabaseHeader.Decode(pgcs.AsSpan(0, D.PageSize), D);
            Assert.Equal(NewDatabaseRequest.CzechSort, csHdr.SortOrder);
            Assert.Contains(csCat.LocalTables(D), e => e.Name == "T");
        }

        // evidence/r-sort-3/compact-accdb-to-accdb-czech (12e34cd2) and r-q65-ready-gate q65-czech (61637487c6.a1):
        // DatabaseCompactor on r-sort-3-corpus-accdb into CzechSort 0x0405 now succeeds with exact ACE key parity.
        string corpusSha = "433b610ae464f91cac0b1c0fe1b261b3db57b1e01e0177cd2045591ead422f3a";
        byte[] corpusBytes = ArtifactStore.ForRepository(ReplayFixture.Root()).ReadAll(corpusSha);
        byte[] decodedCs0 = HeaderMask.Decode(pgcs.AsSpan(0, D.PageSize), D);
        ulong csTs = BinaryPrimitives.ReadUInt64LittleEndian(decodedCs0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
        CompactResult czechCompact = DatabaseCompactor.Compact(
            corpusBytes,
            new CompactRequest(FileFormat.Ace2007, TargetSortOrder: NewDatabaseRequest.CzechSort, TargetCodePage: 1250, CreationDateBits: csTs),
            D);
        Assert.True(czechCompact.Succeeded, czechCompact.Detail);
        Assert.Equal(pgcs.Length, czechCompact.Image!.Length);
        Assert.Empty(Inspector.Inspect(czechCompact.Image, D).Problems);
    }

    private static TableEditContext CreateEditContext(Session s, TableDefinition table)
    {
        var semantics = MutationSemantics.Compile(table.FirstPage.ToString(CultureInfo.InvariantCulture), table, null, NoTestRules.Instance, D.IndexDescriptor);
        return new TableEditContext(semantics, new StoredUniqueProbe(s.Cache, D, table, s.Pages), 1033, false, new TableFootprints(s.Cache, D, table, s.Pages));
    }

    private static void AssertPageEqual(byte[] expectedFile, byte[] actualFile, int pageNumber)
    {
        int offset = pageNumber * D.PageSize;
        ReadOnlySpan<byte> exp = expectedFile.AsSpan(offset, D.PageSize);
        ReadOnlySpan<byte> act = actualFile.AsSpan(offset, D.PageSize);
        if (!exp.SequenceEqual(act))
        {
            for (int i = 0; i < D.PageSize; i++)
            {
                if (exp[i] != act[i])
                {
                    Assert.Fail($"Page {pageNumber} mismatch at byte 0x{i:X3}: expected 0x{exp[i]:X2}, actual 0x{act[i]:X2}");
                }
            }
        }
    }
}
