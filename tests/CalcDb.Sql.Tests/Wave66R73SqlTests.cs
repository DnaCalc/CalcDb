using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 66 / <c>r-q73-lab-ready-gate</c> parity tests across SQL DDL, Polish collation, <c>LvProp</c> LVAL spill/reuse,
/// <c>DROP INDEX -> DROP TABLE</c>, complex <c>DROP TABLE</c> cleanup, and dual cascading FKs:
/// <list type="bullet">
/// <item><c>r-q73-q2.a1</c> (<c>textkeys-general-modifier-prolonged-and-polish-accdb-mdb</c>): Polish (<c>0x0415</c>)
/// <c>CREATE TABLE TP</c>, <c>CREATE INDEX IX_Nazwa</c>, <c>ORDER BY Nazwa, ID</c>, and <c>Seek</c>.</item>
/// <item><c>r-q73-q1b.a1</c> (<c>create-table-notnull-pk-lvprop-spill-accdb-mdb</c>): SQL <c>Customers</c> (<c>LvProp</c> LVAL spill),
/// <c>Orders2</c> (<c>LONG NOT NULL PK</c>, <c>DATETIME NOT NULL</c>, <c>TEXT NOT NULL</c>, shared <c>LvProp</c> LVAL reuse),
/// <c>TTextPk</c> (<c>TEXT(20) PK</c>, <c>BIT NOT NULL</c>), and <c>TComp</c> across fresh ACCDB (<c>pa0</c>) and Jet 4 MDB (<c>pm0</c>).</item>
/// <item><c>r-q73-q4.a1</c> (<c>drop-table-after-drop-index-and-complex-drop-accdb</c>): <c>DROP INDEX</c> then <c>DROP TABLE</c> (<c>BUG-SMP-033</c>),
/// <c>DROP TABLE Tcx</c> complex cleanup (<c>BUG-CRB-061</c>), and dual cascading update/delete FKs (<c>BUG-REV-020</c>).</item>
/// </list>
/// </summary>
public sealed class Wave66R73SqlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R73Q2RelPath =
        @"evidence\r-q73-lab-ready-gate\textkeys-general-modifier-prolonged-and-polish-accdb-mdb\r-q73-q2.a1.json";

    private const string R73Q1bRelPath =
        @"evidence\r-q73-lab-ready-gate\create-table-notnull-pk-lvprop-spill-accdb-mdb\r-q73-q1b.a1.json";

    private const string R73Q4RelPath =
        @"evidence\r-q73-lab-ready-gate\drop-table-after-drop-index-and-complex-drop-accdb\r-q73-q4.a1.json";

    [Fact]
    public void R_q73_q2_polish_table_index_order_by_and_seek_match_ace16()
    {
        // 1. Re-verify ORDER BY Nazwa, ID and Seek directly against ACE 16's retained q73-polish.accdb (handle ppl).
        using (var aceDb = new WritableSqlFixture(ReadHandle(R73Q2RelPath, "ppl"), readOnly: true))
        {
            AssertPolishOrderAndSeek(aceDb);
        }

        // 2. Build the full Polish 0x0415 database from a synthesized empty Polish ACCDB using SQL DDL + INSERT.
        byte[] blankPolish = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Accdb(NewDatabaseRequest.PolishSort));
        using var db = new WritableSqlFixture(blankPolish);
        Assert.Equal(NewDatabaseRequest.PolishSort, db.SchemaSortOrder);

        ActionOutcome createTable = ActionExecutor.Execute(
            "CREATE TABLE TP (ID COUNTER CONSTRAINT PK_TP PRIMARY KEY, Kod TEXT(20), Nazwa TEXT(50), Łódź TEXT(30))",
            db);
        Assert.True(createTable.Succeeded, createTable.Failure?.ToString());

        ActionOutcome createIndex = ActionExecutor.Execute("CREATE INDEX IX_Nazwa ON TP (Nazwa)", db);
        Assert.True(createIndex.Succeeded, createIndex.Failure?.ToString());

        (string Kod, string Nazwa, string Lodz)[] rows =
        [
            ("k1", "a", "p1"),
            ("k2", "ą", "p2"),
            ("k3", "c", "p3"),
            ("k4", "ć", "p4"),
            ("k5", "ch", "p5"),
            ("k6", "cz", "p6"),
            ("k7", "l", "p7"),
            ("k8", "ł", "p8"),
            ("k9", "o", "p9"),
            ("k10", "ó", "p10"),
            ("k11", "s", "p11"),
            ("k12", "ś", "p12"),
            ("k13", "z", "p13"),
            ("k14", "ź", "p14"),
            ("k15", "ż", "p15"),
            ("k16", "Łódź", "Łódź"),
            ("k17", "Żółć", "Żółć"),
        ];
        foreach ((string kod, string nazwa, string lodz) in rows)
        {
            ActionOutcome ins = ActionExecutor.Execute(
                $"INSERT INTO TP (Kod, Nazwa, Łódź) VALUES ('{kod}', '{nazwa}', '{lodz}')",
                db);
            Assert.True(ins.Succeeded, ins.Failure?.ToString());
        }

        AssertPolishOrderAndSeek(db);
    }

    [Theory]
    [InlineData("pa0")]
    [InlineData("pm0")]
    public void R_q73_q1b_notnull_pk_lvprop_spill_and_reuse_match_ace16_on_accdb_and_mdb(string blankHandle)
    {
        // evidence/r-q73-lab-ready-gate/create-table-notnull-pk-lvprop-spill-accdb-mdb (r-q73-q1b.a1 pa0..pa5, pm0..pm5).
        using var db = new WritableSqlFixture(ReadHandle(R73Q1bRelPath, blankHandle));

        ActionOutcome customers = ActionExecutor.Execute(
            "CREATE TABLE Customers (CustomerID COUNTER CONSTRAINT PK_Customers PRIMARY KEY, CustName TEXT(50) NOT NULL, City TEXT(30), Notes MEMO, Credit CURRENCY, Active YESNO, Joined DATETIME, RowGuid GUID)",
            db);
        Assert.True(customers.Succeeded, customers.Failure?.ToString());

        CatalogSnapshot cat1 = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out CatalogFailure? cat1Fail, readProperties: true, overlay: db.Workspace.OverlayOf(db.Cache))!;
        Assert.Null(cat1Fail);
        CatalogEntry custEntry = Assert.Single(cat1.LocalTables(D), e => e.Name == "Customers");
        Assert.NotNull(custEntry.Properties);
        Assert.True(custEntry.Properties!.Length > LongValuePlan.InlinePayloadMax);

        List<ulong> lvalPages1 = FindLvalPages(db);
        ulong custLvalPage = Assert.Single(lvalPages1);
        Assert.Equal(1u, D.DataPage.RowCount.Read(ReadPage(db, custLvalPage)!.Value.Span));

        ActionOutcome orders2 = ActionExecutor.Execute(
            "CREATE TABLE Orders2 (OID LONG NOT NULL CONSTRAINT PK_O PRIMARY KEY, D DATETIME NOT NULL, [Note] TEXT(20) NOT NULL)",
            db);
        Assert.True(orders2.Succeeded, orders2.Failure?.ToString());

        // Orders2 reuses Customers' existing LvProp LVAL page (without allocating another LVAL page), matching r-q73-q1b.a1 pa2/pm2.
        List<ulong> lvalPages2 = FindLvalPages(db);
        Assert.Equal(lvalPages1, lvalPages2);
        ReadOnlySpan<byte> sharedLvalBytes = ReadPage(db, custLvalPage)!.Value.Span;
        Assert.True(D.DataPage.RowCount.Read(sharedLvalBytes) >= 2u);

        CatalogSnapshot cat2 = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _, readProperties: true, overlay: db.Workspace.OverlayOf(db.Cache))!;
        CatalogEntry ordEntry = Assert.Single(cat2.LocalTables(D), e => e.Name == "Orders2");
        PropertyBlob ordProps = PropertyBlob.Read(ordEntry.Properties!, out string? blobFail)!;
        Assert.Null(blobFail);
        foreach (string reqCol in new[] { "OID", "D", "Note" })
        {
            PropertyMap map = Assert.Single(ordProps.Maps, m => m.Kind == PropertySectionKind.ColumnValues && m.MapName == reqCol);
            StoredProperty req = Assert.Single(map.Properties, p => p.Name == "Required");
            Assert.Equal([1], req.Payload);
        }

        // Behavioral check: NOT NULL on DATETIME refuses NULL under dbFailOnError (ACE 3314).
        ActionOutcome nullDt = ActionExecutor.Execute("INSERT INTO Orders2 (OID, D, [Note]) VALUES (1, NULL, 'ok')", db, options: 128);
        Assert.False(nullDt.Succeeded);
        Assert.Equal(3314, nullDt.Failure?.Number);

        ActionOutcome textPk = ActionExecutor.Execute(
            "CREATE TABLE TTextPk (Code TEXT(20) CONSTRAINT PK_T PRIMARY KEY, Flag BIT NOT NULL)",
            db);
        Assert.True(textPk.Succeeded, textPk.Failure?.ToString());
        TableDefinition textPkDef = db.Table("TTextPk")!;
        Assert.Equal(D.IndexDescriptor.PrimaryKeyType, Assert.Single(textPkDef.LogicalIndexes).IndexType);

        ActionOutcome compPk = ActionExecutor.Execute(
            "CREATE TABLE TComp (A LONG, B LONG, CONSTRAINT PK_C PRIMARY KEY (A, B))",
            db);
        Assert.True(compPk.Succeeded, compPk.Failure?.ToString());
        Assert.Equal(2, db.Table("TComp")!.PhysicalIndexes.Single().Columns.Count);

        // Unprobed generalizations beyond r-q73-q1b.a1 remain honestly refused by name.
        if (blankHandle == "pa0")
        {
            ActionOutcome adoBit = ActionExecutor.Execute("CREATE TABLE TAdoBit (ID COUNTER CONSTRAINT PK_AB PRIMARY KEY, Flag BIT NOT NULL)", db, source: ActionErrorSource.Ado);
            Assert.False(adoBit.Succeeded);
            Assert.Equal("NotModelled.DdlColumnNotNull", adoBit.Failure?.NotModelled);

            ActionOutcome adoTextPk = ActionExecutor.Execute("CREATE TABLE TAdoTxt (Code TEXT(20) CONSTRAINT PK_AT PRIMARY KEY)", db, source: ActionErrorSource.Ado);
            Assert.False(adoTextPk.Succeeded);
            Assert.Equal("NotModelled.DdlPrimaryKeyShape", adoTextPk.Failure?.NotModelled);

            ActionOutcome uqSpill = ActionExecutor.Execute(
                "CREATE TABLE TUqSpill (ID LONG CONSTRAINT PK_US PRIMARY KEY, Code TEXT(20) CONSTRAINT UX_US UNIQUE, VeryLongRequiredName TEXT(50) NOT NULL)",
                db);
            Assert.False(uqSpill.Succeeded);
            Assert.Equal("NotModelled.SchemaWriter", uqSpill.Failure?.NotModelled);

            ActionOutcome compNn = ActionExecutor.Execute("CREATE TABLE TCompNn (A LONG NOT NULL, B LONG, CONSTRAINT PK_CN PRIMARY KEY (A, B))", db);
            Assert.False(compNn.Succeeded);
            Assert.Equal("NotModelled.DdlPrimaryKeyShape", compNn.Failure?.NotModelled);
        }
    }

    [Fact]
    public void R_q73_q4_drop_after_drop_index_complex_drop_and_dual_cascades_match_ace16()
    {
        // Part A (BUG-SMP-033, r-q73-q4.a1 pa0..pa3): DROP INDEX leaves a deleted slot in the table's usage-map page;
        // subsequent DROP TABLE T must succeed cleanly.
        using (var dbA = new WritableSqlFixture(ReadHandle(R73Q1bRelPath, "pa0")))
        {
            ActionOutcome crA = ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, C TEXT(20))", dbA);
            Assert.True(crA.Succeeded, crA.Failure?.ToString());
            ActionOutcome ins1A = ActionExecutor.Execute("INSERT INTO T VALUES (1, 'alpha')", dbA);
            Assert.True(ins1A.Succeeded, ins1A.Failure?.ToString());
            ActionOutcome ins2A = ActionExecutor.Execute("INSERT INTO T VALUES (2, 'beta')", dbA);
            Assert.True(ins2A.Succeeded, ins2A.Failure?.ToString());
            ActionOutcome crIxA = ActionExecutor.Execute("CREATE INDEX IX_C ON T (C)", dbA);
            Assert.True(crIxA.Succeeded, crIxA.Failure?.ToString());
            ActionOutcome dropIxA = ActionExecutor.Execute("DROP INDEX IX_C ON T", dbA);
            Assert.True(dropIxA.Succeeded, dropIxA.Failure?.ToString());

            ActionOutcome dropA = ActionExecutor.Execute("DROP TABLE T", dbA);
            Assert.True(dropA.Succeeded, dropA.Failure?.ToString());
            Assert.Null(dbA.Table("T"));
        }

        // Part B (BUG-CRB-061 Item 2, r-q73-q4.a1 pb0..pb2): DROP TABLE Tcx removes Tcx, deletes f_<guid>_* backing tables,
        // deletes Tcx's MSysComplexColumns rows, deletes Tcx's MSysACEs rows (leaving other ACEs intact), and frees Tcx's LVAL page.
        using (var dbB = new WritableSqlFixture(ReadHandle(R73Q4RelPath, "pb0")))
        {
            CatalogSnapshot beforeCat = CatalogBootstrap.Open(dbB.Cache, D, dbB.PageCount, out _, readProperties: false)!;
            int tcxId = Assert.Single(beforeCat.LocalTables(D), e => e.Name == "Tcx").Id;
            List<string> backingBefore = [.. beforeCat.Entries.Where(e => e.Name.StartsWith("f_", StringComparison.OrdinalIgnoreCase)).Select(e => e.Name)];
            Assert.Equal(2, backingBefore.Count);
            Assert.Contains(beforeCat.Entries, e => e.Name.StartsWith("MSysComplexType", StringComparison.OrdinalIgnoreCase));
            List<long> aceIdsBefore = ReadMSysAcesObjectIds(dbB);
            Assert.True(aceIdsBefore.Contains(tcxId), $"tcxId={tcxId}, aceIds=[{string.Join(",", aceIdsBefore)}]");
            Assert.Equal([tcxId, tcxId], ReadMSysComplexColumnTableIds(dbB));

            ActionOutcome dropB = ActionExecutor.Execute("DROP TABLE Tcx", dbB);
            Assert.True(dropB.Succeeded, dropB.Failure?.ToString());

            Assert.Null(dbB.Table("Tcx"));
            CatalogSnapshot afterCat = CatalogBootstrap.Open(dbB.Cache, D, dbB.PageCount, out _, readProperties: false, overlay: dbB.Workspace.OverlayOf(dbB.Cache))!;
            Assert.DoesNotContain(afterCat.Entries, e => e.Name == "Tcx");
            foreach (string backingName in backingBefore)
            {
                Assert.DoesNotContain(afterCat.Entries, e => e.Name == backingName);
            }
            Assert.Contains(afterCat.Entries, e => e.Name.StartsWith("MSysComplexType", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(ReadMSysComplexColumnTableIds(dbB));
            List<long> aceIdsAfter = ReadMSysAcesObjectIds(dbB);
            Assert.DoesNotContain(tcxId, aceIdsAfter);
            Assert.Equal(aceIdsBefore.Count(id => id != tcxId), aceIdsAfter.Count);
        }

        // Part C (BUG-REV-020, r-q73-q4.a1 pc0..pc1): dual enforced cascading FKs from Parent -> Child on two distinct FK columns (P1, P2).
        using (var dbC = new WritableSqlFixture(ReadHandle(R73Q4RelPath, "pc0")))
        {
            ActionOutcome upd = ActionExecutor.Execute("UPDATE P SET ID = 2 WHERE ID = 1", dbC);
            Assert.True(upd.Succeeded, upd.Failure?.ToString());

            ActionOutcome del = ActionExecutor.Execute("DELETE FROM P2 WHERE ID = 1", dbC);
            Assert.True(del.Succeeded, del.Failure?.ToString());

            List<CapturedValue[]> cRows = dbC.ReadSelect("SELECT ID, P1, P2 FROM C ORDER BY ID");
            CapturedValue[] cRow = Assert.Single(cRows);
            Assert.Equal<string>(["10", "2", "2"], [cRow[0].Integer!, cRow[1].Integer!, cRow[2].Integer!]);

            CapturedValue[] c2Count = Assert.Single(dbC.ReadSelect("SELECT Count(*) FROM C2"));
            Assert.Equal("0", c2Count[0].Integer);
        }
    }

    private static void AssertPolishOrderAndSeek(WritableSqlFixture db)
    {
        List<CapturedValue[]> actual = db.ReadSelect("SELECT ID, Nazwa FROM TP ORDER BY Nazwa, ID");
        (string Id, string Nazwa)[] expected =
        [
            ("1", "a"),
            ("2", "ą"),
            ("3", "c"),
            ("5", "ch"),
            ("6", "cz"),
            ("4", "ć"),
            ("7", "l"),
            ("8", "ł"),
            ("16", "Łódź"),
            ("9", "o"),
            ("10", "ó"),
            ("11", "s"),
            ("12", "ś"),
            ("13", "z"),
            ("14", "ź"),
            ("15", "ż"),
            ("17", "Żółć"),
        ];
        Assert.Equal<(string, string)>(expected, [.. actual.Select(r => (r[0].Integer!, r[1].Text!))]);

        TableDefinition tp = db.Table("TP")!;
        using TableCursor? cursor = db.OpenCursor(tp, out string? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        Assert.Equal(IndexRefusal.None, cursor!.SetIndex("IX_Nazwa"));

        AssertSeekMatch(cursor, SeekOperator.Equal, "ł", 8, "ł");
        AssertSeekMatch(cursor, SeekOperator.Equal, "Łódź", 16, "Łódź");
        AssertSeekMatch(cursor, SeekOperator.GreaterOrEqual, "ć", 4, "ć");
        AssertSeekMatch(cursor, SeekOperator.GreaterOrEqual, "ź", 14, "ź");
    }

    private static void AssertSeekMatch(TableCursor cursor, SeekOperator op, string arg, long expectedId, string expectedNazwa)
    {
        Assert.Equal(IndexRefusal.None, cursor.Seek(op, [new SeekKey(KeyValue.OfText(arg.AsMemory()))], out bool found));
        Assert.True(found);
        Assert.Equal(expectedId, cursor.Read("ID").Value!.Integer);
        Assert.Equal(expectedNazwa, cursor.Read("Nazwa").Value!.Text);
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static List<ulong> FindLvalPages(WritableSqlFixture db)
    {
        var pages = new List<ulong>();
        for (ulong p = 1; p < db.PageCount; p++)
        {
            if (ReadPage(db, p) is { } mem && DataPages.IsLvalPage(mem.Span, D))
            {
                pages.Add(p);
            }
        }
        return pages;
    }

    private static ReadOnlyMemory<byte>? ReadPage(WritableSqlFixture db, ulong page)
    {
        var source = new PageSource(db.Cache, db.Workspace.OverlayOf(db.Cache));
        return source.Pin(page).Pin is { } pin ? CopyAndDispose(pin) : null;

        static ReadOnlyMemory<byte> CopyAndDispose(PagePin pin)
        {
            using (pin)
            {
                return pin.Bytes.ToArray();
            }
        }
    }

    private static List<int> ReadMSysComplexColumnTableIds(WritableSqlFixture db)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _, readProperties: false, overlay: db.Workspace.OverlayOf(db.Cache))!;
        IReadOnlyList<SystemRow>? rows = SystemTables.Read(db.Cache, D, cat, db.PageCount, "MSysComplexColumns", [("ConceptualTableID", NativeTypes.Long)], out string? fail, db.Workspace.OverlayOf(db.Cache));
        Assert.Null(fail);
        return [.. rows!.Select(r => (int)r[0].Integer)];
    }

    private static List<long> ReadMSysAcesObjectIds(WritableSqlFixture db)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _, readProperties: false, overlay: db.Workspace.OverlayOf(db.Cache))!;
        IReadOnlyList<SystemRow>? rows = SystemTables.Read(db.Cache, D, cat, db.PageCount, "MSysACEs", [("ObjectId", NativeTypes.Long)], out string? fail, db.Workspace.OverlayOf(db.Cache));
        Assert.Null(fail);
        return [.. rows!.Select(r => r[0].Integer)];
    }
}
