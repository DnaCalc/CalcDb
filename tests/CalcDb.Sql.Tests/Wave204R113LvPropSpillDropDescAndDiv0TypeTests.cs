using System.Text;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Isam.Edit;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 204 Track 1 (R-CAT-1 / R-FMT-1 / R-FMT-2 / R-LOCK-3 / R-EXPR-1 / R-SQL-1):
/// <list type="bullet">
/// <item><b>Deliverable 1</b> (<c>evidence/r-q113-ready-gate/msys-objects-lvprop-shared-spill-accdb</c>,
/// <c>r-q113-msys-objects-lvprop-spill-v2.a1.json</c>; <c>evidence/r-q67-ready-gate/calc-recompute-and-text-date-accdb</c>,
/// <c>69ae3fe147.a1.json</c>; <c>evidence/r-q2-fmt-sort/calc-text-date-accdb</c>):
/// ACCDB DAO <c>TableDefs.Append</c> <c>MSysObjects.LvProp</c> shared LVAL page spill, FreeMap leave (&lt;= 235 B) /
/// rejoin (&gt;= 264 B), multi-FreeMap-page placement (&lt;= 252 B lowest, &gt;= 261 B highest), and emptied single-slot
/// LVAL page retirement (<c>0x09 0x01</c>, freed on Page 1 at Close), matching ACE 16 with 0 structural findings across
/// both Part A (<c>CTD1..CTD6</c>) and Part B (<c>PT01..PT20</c>), while keeping unrecorded neighbours refused by name.</item>
/// <item><b>Deliverable 2</b> (<c>evidence/r-lock-3-4-txn/read-schema-held-descriptors</c>, <c>f506c177f9.a1.json</c>
/// participant <c>b</c> calls 35–37, 44):
/// SQL <c>DROP TABLE</c> on ACCDB (depth 0) when <c>MSysObjects.LvProp</c> carries <c>ObjectValues[""].Description</c>
/// (inline or <c>SingleRow</c> LVAL), while keeping unrecorded <c>ObjectValues</c> property names, <c>CheckConstraints</c>,
/// Jet 4 MDB, depth &gt; 0, and non-SQL routes refused by name.</item>
/// <item><b>Deliverable 3</b> (<c>evidence/r-cplx-rebuild/calc-admission</c>, <c>5dd6393f7b.a1.json</c> calls 375–376):
/// <c>SELECT [A]/0 AS X FROM T WHERE ID = 1</c> resolves static <c>Field.Type = 7</c> (<c>dbDouble</c>) via
/// <c>(OperandKind.Long, OperandKind.LongLiteral)</c> in <c>StaticDivide</c> while deferring error 11
/// (<c>Division by zero</c>) to <c>Field.Value</c> read, keeping unrecorded division pairs refused as
/// <c>NotModelled.ExpressionFieldType</c>.</item>
/// </list>
/// </summary>
public sealed class Wave204R113LvPropSpillDropDescAndDiv0TypeTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static Dictionary<string, byte[]> ReadLabelledNativeReads(string card, string question)
    {
        string folder = Path.Combine(SqlFixture.Root(), "evidence", card, question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? lastLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind == JsonValueKind.String)
            {
                lastLabel = labelEl.GetString();
            }
            if (ev.TryGetProperty("op", out JsonElement opEl) && opEl.ValueKind == JsonValueKind.String && opEl.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl) && bytesEl.ValueKind == JsonValueKind.String
                && lastLabel is not null)
            {
                result[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return result;
    }

    private static CreateTableRequest CalcLadderRequest(string name, NewFieldType calcType, int calcSize, string expression, ExpressionContext context) =>
        new(
            name,
            [
                new NewField("ID", NewFieldType.Long, Size: 4, Required: false),
                new NewField("A", NewFieldType.Long, Size: 4, Required: false),
                new NewField("B", NewFieldType.Text, Size: 20, Required: false),
                new NewField("D", NewFieldType.DateTime, Size: 8, Required: false),
                new NewField("C", calcType, Size: calcSize, Required: false, Expression: expression),
            ],
            Route: SchemaRoute.Dao,
            RuleBinder: new ExpressionRuleBinder(context));

    private static CreateTableRequest PlainSixFieldRequest(string name) =>
        new(
            name,
            [
                new NewField("ID", NewFieldType.Long, Size: 4, Required: false),
                new NewField("A", NewFieldType.Long, Size: 4, Required: false),
                new NewField("B", NewFieldType.Text, Size: 20, Required: false),
                new NewField("C", NewFieldType.Text, Size: 40, Required: false),
                new NewField("D", NewFieldType.DateTime, Size: 8, Required: false),
                new NewField("E", NewFieldType.Double, Size: 8, Required: false),
            ],
            Route: SchemaRoute.Dao);

    private static void AppendTable(WritableSqlFixture db, CreateTableRequest req, ulong oaBits)
    {
        SchemaOutcome outcome = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, req, oaBits, oaBits);
        Assert.True(outcome.Succeeded, $"{req.Name}: {outcome.Refused?.NotWritten ?? outcome.Accepted.Detail ?? outcome.Refused?.Error?.ToString()}");
        db.OnSchemaPublished(outcome.ExtentPages);
    }

    private static (IReadOnlyList<uint> Owned, IReadOnlyList<uint> Free) ReadLvPropMaps(byte[] image)
    {
        var source = new ImagePageSource(image, D.PageSize);
        var cache = new PageCache(source, 1, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, source.PageCount, out _) ?? throw new InvalidOperationException("Catalog open failed");
        TableDefinition objects = cat.ObjectTable;
        ColumnDescriptor lvPropCol = objects.Columns.Single(c => c.Name == "LvProp");
        LvalColumnMapSpec lvMaps = objects.LongValueMaps.Single(m => m.PhysicalNumber == lvPropCol.PhysicalNumber);
        var ps = new PageSource(cache);
        IReadOnlyList<uint> owned = UsageMaps.Pages(ps, D, lvMaps.OwnedMap, source.PageCount, out _) ?? [];
        IReadOnlyList<uint> free = UsageMaps.Pages(ps, D, lvMaps.FreeMap, source.PageCount, out _) ?? [];
        return (owned, free);
    }

    private static (byte Kind, ushort FreeCount, ushort RowCount) ReadLvalHeader(byte[] image, uint page)
    {
        ReadOnlySpan<byte> p = image.AsSpan((int)(page * D.PageSize), D.PageSize);
        return (p[0], (ushort)D.DataPage.FreeCount.Read(p), (ushort)D.DataPage.RowCount.Read(p));
    }

    // -------------------------------------------------------------------------
    // Deliverable 1: MSysObjects.LvProp shared LVAL page spill & multi-FreeMap
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q113_part_a_calc_ladder_spills_shared_lvprop_lval_and_matches_ace_with_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadLabelledNativeReads("r-q113-ready-gate", "msys-objects-lvprop-shared-spill-accdb");
        DateTime ts = new(2026, 12, 27, 1, 47, 0, DateTimeKind.Utc);
        ulong oaBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));

        using var db = new WritableSqlFixture(fresh, exclusive: false);

        AppendTable(db, CalcLadderRequest("CTT1", NewFieldType.Text, 255, "[B] & \"-calc\"", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTT2", NewFieldType.Text, 255, "[B] & \"-\" & [A]", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTT3", NewFieldType.Text, 255, "UCase([B])", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTT4", NewFieldType.Text, 255, "Left([B], 1)", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTM1", NewFieldType.Memo, 0, "[B] & \"x\"", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTD1", NewFieldType.DateTime, 8, "[D] + 1", db.Context), oaBits);

        Assert.Empty(NativeImageComparison.Compare(snaps["calc-after-ctd1-open"], db.Image.Snapshot(), D).Findings);

        AppendTable(db, CalcLadderRequest("CTD2", NewFieldType.DateTime, 8, "#1/1/2000# + [A]", db.Context), oaBits);
        Assert.Empty(NativeImageComparison.Compare(snaps["calc-after-ctd2-open"], db.Image.Snapshot(), D).Findings);

        // CTD4 spills page 44 -> allocates page 59 while keeping page 44 in OwnedMap & FreeMap.
        AppendTable(db, CalcLadderRequest("CTD4", NewFieldType.DateTime, 8, "DateSerial(2000, 1, [A])", db.Context), oaBits);
        byte[] afterCtd4 = db.Image.Snapshot();
        NativeImageVerdict ctd4Verdict = NativeImageComparison.Compare(snaps["calc-after-ctd4-open"], afterCtd4, D);
        Assert.True(ctd4Verdict.Findings.Count == 0, $"calc-after-ctd4-open findings: {string.Join("; ", ctd4Verdict.Findings)}");
        (IReadOnlyList<uint> owned4, IReadOnlyList<uint> free4) = ReadLvPropMaps(afterCtd4);
        Assert.Equal([44u, 59u], owned4);
        Assert.Equal([44u, 59u], free4);
        Assert.Equal((0x01, 0x022A, 81), ReadLvalHeader(afterCtd4, 44));
        Assert.Equal((0x01, 0x0DF7, 4), ReadLvalHeader(afterCtd4, 59));

        // CTD6 puts steps 2..7 (<= 252 B) on page 44, then steps 8..11 (>= 261 B) on existing FreeMap page 59.
        AppendTable(db, CalcLadderRequest("CTD6", NewFieldType.DateTime, 8, "[D] + 2", db.Context), oaBits);
        byte[] afterCtd6 = db.Image.Snapshot();
        NativeImageVerdict ctd6Verdict = NativeImageComparison.Compare(snaps["calc-after-ctd6-open"], afterCtd6, D);
        Assert.True(ctd6Verdict.Findings.Count == 0, $"calc-after-ctd6-open findings: {string.Join("; ", ctd6Verdict.Findings)}");
        Assert.Equal((0x01, 0x021E, 87), ReadLvalHeader(afterCtd6, 44));
        Assert.Equal((0x01, 0x0C1E, 8), ReadLvalHeader(afterCtd6, 59));

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        NativeImageVerdict closeVerdict = NativeImageComparison.Compare(snaps["calc-after-close"], db.Image.Snapshot(), D);
        Assert.True(closeVerdict.Findings.Count == 0, $"calc-after-close findings: {string.Join("; ", closeVerdict.Findings)}");
    }

    [Fact]
    public void R_q113_part_b_plain_tables_spill_retire_pages_77_78_and_match_ace_with_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadLabelledNativeReads("r-q113-ready-gate", "msys-objects-lvprop-shared-spill-accdb");
        DateTime ts = new(2026, 12, 27, 1, 47, 0, DateTimeKind.Utc);
        ulong oaBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));

        using var db = new WritableSqlFixture(fresh, exclusive: false);

        for (int i = 1; i <= 16; i++)
        {
            AppendTable(db, PlainSixFieldRequest($"PT{i:00}"), oaBits);
        }
        Assert.Empty(NativeImageComparison.Compare(snaps["plain-after-pt16-open"], db.Image.Snapshot(), D).Findings);

        // PT17 leaves FreeMap on page 44 (free 235 B), spills to 77, bounces to 44 (retiring 77), spills to 78,
        // bounces to 44 (retiring 78), and lands live slot 0 on page 79.
        // While open, retired pages 77 and 78 stay allocated in Page 1 on BOTH oracle and candidate until Close.
        static void AssertOnlyRetiredOpenPageFindings(NativeImageVerdict v, string label)
        {
            StructuralFinding[] unexpected = [.. v.Findings.Where(f =>
                !(f.Code == "AllocationUnreachableAllocatedPage"
                  && f.Path is "oracle.page[77]" or "oracle.page[78]" or "candidate.page[77]" or "candidate.page[78]"))];
            Assert.True(unexpected.Length == 0, $"{label} unexpected findings: {string.Join("; ", unexpected)}");
        }

        AppendTable(db, PlainSixFieldRequest("PT17"), oaBits);
        byte[] afterPt17 = db.Image.Snapshot();
        AssertOnlyRetiredOpenPageFindings(NativeImageComparison.Compare(snaps["plain-after-pt17-open"], afterPt17, D), "plain-after-pt17-open");
        (IReadOnlyList<uint> owned17, IReadOnlyList<uint> free17) = ReadLvPropMaps(afterPt17);
        Assert.Equal([44u, 79u], owned17);
        Assert.Equal([44u, 79u], free17);
        Assert.Equal((0x01, 0x016A, 116), ReadLvalHeader(afterPt17, 44));
        Assert.Equal((0x09, 0x0FF0, 1), ReadLvalHeader(afterPt17, 77));
        Assert.Equal((0x09, 0x0FF0, 1), ReadLvalHeader(afterPt17, 78));
        Assert.Equal((0x01, 0x0F16, 1), ReadLvalHeader(afterPt17, 79));

        // PT18 puts 4 small steps on page 44 and 3 slots (2 deleted + 1 live) on existing FreeMap page 79.
        AppendTable(db, PlainSixFieldRequest("PT18"), oaBits);
        byte[] afterPt18 = db.Image.Snapshot();
        AssertOnlyRetiredOpenPageFindings(NativeImageComparison.Compare(snaps["plain-after-pt18-open"], afterPt18, D), "plain-after-pt18-open");
        Assert.Equal((0x01, 0x0162, 120), ReadLvalHeader(afterPt18, 44));
        Assert.Equal((0x01, 0x0E36, 4), ReadLvalHeader(afterPt18, 79));

        AppendTable(db, PlainSixFieldRequest("PT19"), oaBits);
        AppendTable(db, PlainSixFieldRequest("PT20"), oaBits);
        byte[] afterPt20 = db.Image.Snapshot();
        AssertOnlyRetiredOpenPageFindings(NativeImageComparison.Compare(snaps["plain-after-pt20-open"], afterPt20, D), "plain-after-pt20-open");
        Assert.Equal((0x01, 0x0152, 128), ReadLvalHeader(afterPt20, 44));
        Assert.Equal((0x01, 0x0C76, 10), ReadLvalHeader(afterPt20, 79));

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        byte[] afterClose = db.Image.Snapshot();
        NativeImageVerdict closeVerdict = NativeImageComparison.Compare(snaps["plain-after-close"], afterClose, D);
        Assert.True(closeVerdict.Findings.Count == 0, $"plain-after-close findings: {string.Join("; ", closeVerdict.Findings)}");
        // Verify retired pages 77 and 78 are released on Page 1 at Close (0x0FC9 = 0x60: bits 5 and 6 set).
        Assert.Equal(0x60, afterClose[(1 * D.PageSize) + 0x0FC9]);
    }

    [Fact]
    public void Calc_text_date_accdb_exclusive_ladder_admits_ctd4_spill_and_refuses_3859_controls()
    {
        DateTime ts = new(2026, 12, 27, 1, 47, 0, DateTimeKind.Utc);
        ulong oaBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));

        // Exclusive session matches CreateDatabase in evidence/r-q2-fmt-sort/calc-text-date-accdb
        // and evidence/r-q67-ready-gate/calc-recompute-and-text-date-accdb (69ae3fe147.a1.json).
        using var db = new WritableSqlFixture(fresh, exclusive: true);

        AppendTable(db, CalcLadderRequest("CTT1", NewFieldType.Text, 255, "[B] & \"-calc\"", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTT2", NewFieldType.Text, 255, "[B] & \"-\" & [A]", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTT3", NewFieldType.Text, 255, "UCase([B])", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTT4", NewFieldType.Text, 255, "Left([B], 1)", db.Context), oaBits);

        SchemaOutcome ctt5 = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, CalcLadderRequest("CTT5", NewFieldType.Text, 255, "Format([A], \"000\")", db.Context), oaBits, oaBits);
        Assert.Equal(3859, ctt5.Refused?.Error);
        db.OnSchemaPublished(ctt5.ExtentPages);

        SchemaOutcome ctt6 = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, CalcLadderRequest("CTT6", NewFieldType.Text, 255, "CStr([A])", db.Context), oaBits, oaBits);
        Assert.Equal(3859, ctt6.Refused?.Error);
        db.OnSchemaPublished(ctt6.ExtentPages);

        AppendTable(db, CalcLadderRequest("CTM1", NewFieldType.Memo, 0, "[B] & \"x\"", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTD1", NewFieldType.DateTime, 8, "[D] + 1", db.Context), oaBits);
        AppendTable(db, CalcLadderRequest("CTD2", NewFieldType.DateTime, 8, "#1/1/2000# + [A]", db.Context), oaBits);

        SchemaOutcome ctd3 = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, CalcLadderRequest("CTD3", NewFieldType.DateTime, 8, "DateAdd(\"d\", [A], [D])", db.Context), oaBits, oaBits);
        Assert.Equal(3859, ctd3.Refused?.Error);
        db.OnSchemaPublished(ctd3.ExtentPages);

        // seq 819 in r-q2-fmt-sort/calc-text-date-accdb: CTD4 now spills cleanly from page 44 to a second LVAL page.
        AppendTable(db, CalcLadderRequest("CTD4", NewFieldType.DateTime, 8, "DateSerial(2000, 1, [A])", db.Context), oaBits);

        SchemaOutcome ctd5 = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, CalcLadderRequest("CTD5", NewFieldType.DateTime, 8, "Date()", db.Context), oaBits, oaBits);
        Assert.Equal(3859, ctd5.Refused?.Error);
        db.OnSchemaPublished(ctd5.ExtentPages);

        (IReadOnlyList<uint> owned, IReadOnlyList<uint> free) = ReadLvPropMaps(db.Image.Snapshot());
        Assert.Equal(2, owned.Count);
        Assert.Equal(2, free.Count);
        Assert.Equal(44u, owned[0]);
        Assert.Equal(65u, owned[1]);
    }

    [Fact]
    public void Shared_lvprop_spill_refuses_unrecorded_mdb_sql_indexed_and_undecided_band_neighbours()
    {
        DateTime ts = new(2026, 12, 27, 1, 47, 0, DateTimeKind.Utc);
        ulong oaBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());

        // 1. Seed ACCDB with 2 FreeMap LVAL pages {44, 59} via Part A ladder.
        byte[] freshAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        using (var db = new WritableSqlFixture(freshAccdb, exclusive: false))
        {
            AppendTable(db, CalcLadderRequest("CTT1", NewFieldType.Text, 255, "[B] & \"-calc\"", db.Context), oaBits);
            AppendTable(db, CalcLadderRequest("CTT2", NewFieldType.Text, 255, "[B] & \"-\" & [A]", db.Context), oaBits);
            AppendTable(db, CalcLadderRequest("CTT3", NewFieldType.Text, 255, "UCase([B])", db.Context), oaBits);
            AppendTable(db, CalcLadderRequest("CTT4", NewFieldType.Text, 255, "Left([B], 1)", db.Context), oaBits);
            AppendTable(db, CalcLadderRequest("CTM1", NewFieldType.Memo, 0, "[B] & \"x\"", db.Context), oaBits);
            AppendTable(db, CalcLadderRequest("CTD1", NewFieldType.DateTime, 8, "[D] + 1", db.Context), oaBits);
            AppendTable(db, CalcLadderRequest("CTD2", NewFieldType.DateTime, 8, "#1/1/2000# + [A]", db.Context), oaBits);
            AppendTable(db, CalcLadderRequest("CTD4", NewFieldType.DateTime, 8, "DateSerial(2000, 1, [A])", db.Context), oaBits);

            // 1a. SQL CREATE TABLE with 2 FreeMap LVAL pages stays refused by name.
            ActionOutcome sqlRef = ActionExecutor.Execute("CREATE TABLE SqlNotNull (A LONG NOT NULL, B LONG NOT NULL, C LONG NOT NULL)", db);
            Assert.False(sqlRef.Succeeded);
            Assert.Contains("choosing among multiple free MSysObjects.LvProp LVAL pages", sqlRef.Failure!.Message);

            // 1b. DAO TableDefs.Append with draft index when 2 FreeMap LVAL pages exist stays refused by name.
            var indexedDao = new CreateTableRequest(
                "DaoIndexed",
                [
                    new NewField("ID", NewFieldType.Long, Size: 4, Required: false),
                    new NewField("A", NewFieldType.Long, Size: 4, Required: false),
                    new NewField("B", NewFieldType.Long, Size: 4, Required: false),
                ],
                Route: SchemaRoute.Dao,
                Indexes: [new NewIndex("PK_DaoIdx", ["ID"], PrimaryKey: true, Unique: true)]);
            SchemaOutcome idxRef = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, indexedDao, oaBits, oaBits);
            Assert.False(idxRef.Succeeded);
            Assert.NotNull(idxRef.Refused?.NotWritten);
            Assert.Contains("choosing among multiple free MSysObjects.LvProp LVAL pages", idxRef.Refused.Value.NotWritten);

            // 1c. Undecided 253..260 B blob band on 2 fitting FreeMap LVAL pages stays refused by name.
            // Step 7 of CalcLadderRequest with 9-char expression "[D] + 100" has blob size 256 B (252 + 4).
            SchemaOutcome bandRef = db.OpenSchemaWriter(out _)!.CreateTable(
                db.Workspace,
                CalcLadderRequest("CTBand", NewFieldType.DateTime, 8, "[D] + 100", db.Context),
                oaBits,
                oaBits);
            Assert.False(bandRef.Succeeded);
            Assert.NotNull(bandRef.Refused?.NotWritten);
            Assert.Contains("undecided 253..260-byte band", bandRef.Refused.Value.NotWritten);

            // 1d. Blob exceeding SingleRowPayloadMax (chained LvProp) stays refused by name.
            var manyFields = Enumerable.Range(1, 140)
                .Select(n => new NewField($"ColNameLongPrefix_{n:000}", NewFieldType.Long, Size: 4, Required: false))
                .ToArray();
            SchemaOutcome chainRef = db.OpenSchemaWriter(out _)!.CreateTable(
                db.Workspace,
                new CreateTableRequest("TooWide", manyFields, Route: SchemaRoute.Dao),
                oaBits,
                oaBits);
            Assert.False(chainRef.Succeeded);
            Assert.NotNull(chainRef.Refused?.NotWritten);
            Assert.Contains("chained MSysObjects.LvProp is not recorded", chainRef.Refused.Value.NotWritten);
            // 1e. DAO TableDefs.Append inside BeginTrans when 2 FreeMap LVAL pages exist stays refused by name.
            db.Workspace.BeginTrans();
            SchemaOutcome txnSpillRef = db.OpenSchemaWriter(out _)!.CreateTable(
                db.Workspace,
                CalcLadderRequest("CTInTxn", NewFieldType.DateTime, 8, "[D] + 2", db.Context),
                oaBits,
                oaBits);
            Assert.False(txnSpillRef.Succeeded);
            Assert.NotNull(txnSpillRef.Refused?.NotWritten);
            Assert.Contains("choosing among multiple free MSysObjects.LvProp LVAL pages", txnSpillRef.Refused.Value.NotWritten);
            db.Workspace.Rollback();
            // 1f. Spilling past 2 concurrent non-fitting FreeMap pages (allocating a 3rd FreeMap LVAL page) stays refused by name.
            // Page 44 has 554 B free and page 59 has 3575 B free; around field 36 the live prior step (~1850 B) leaves ~1723 B free on page 59
            // (both pages stay in FreeMap) while the next step (~1900 B <= 3816 B) fits neither page.
            var thirdPageFields = Enumerable.Range(1, 40)
                .Select(n => new NewField($"ColThirdPage_{n:000}", NewFieldType.Long, Size: 4, Required: false))
                .ToArray();
            SchemaOutcome thirdPageRef = db.OpenSchemaWriter(out _)!.CreateTable(
                db.Workspace,
                new CreateTableRequest("ThirdFreeMap", thirdPageFields, Route: SchemaRoute.Dao),
                oaBits,
                oaBits);
            Assert.False(thirdPageRef.Succeeded);
            Assert.NotNull(thirdPageRef.Refused?.NotWritten);
            Assert.Contains("3rd concurrent MSysObjects.LvProp LVAL page is not recorded", thirdPageRef.Refused.Value.NotWritten);
        }

        // 2. Jet 4 MDB shared MSysObjects.LvProp LVAL page spill stays refused by name.
        byte[] freshMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(ts));
        using (var mdb = new WritableSqlFixture(freshMdb, exclusive: false))
        {
            for (int i = 1; i <= 16; i++)
            {
                AppendTable(mdb, PlainSixFieldRequest($"MP{i:00}"), oaBits);
            }
            SchemaOutcome mdbSpill = mdb.OpenSchemaWriter(out _)!.CreateTable(mdb.Workspace, PlainSixFieldRequest("MP17"), oaBits, oaBits);
            Assert.False(mdbSpill.Succeeded);
            Assert.NotNull(mdbSpill.Refused?.NotWritten);
            Assert.Contains("MSysObjects.LvProp", mdbSpill.Refused.Value.NotWritten);
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 2: DROP TABLE with user ObjectValues.Description in LvProp
    // -------------------------------------------------------------------------

    [Fact]
    public void Drop_table_admits_accdb_depth0_sql_drop_with_user_description_inline_and_singlerow()
    {
        DateTime ts = new(2026, 12, 27, 2, 0, 0, DateTimeKind.Utc);
        ulong oaBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));

        using var db = new WritableSqlFixture(fresh, exclusive: false);

        // Case 1: Inline LvProp (short Description "hi" -> <= 64 B) on SQL-created table U1.
        Assert.True(ActionExecutor.Execute("CREATE TABLE U1 (ID COUNTER CONSTRAINT PK_U1 PRIMARY KEY, N LONG)", db).Succeeded);
        CatalogEntry u1Entry = db.Catalog.LocalTables(D).Single(t => t.Name == "U1");
        StoredProperty shortDesc = new("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("hi"));
        SchemaOutcome addShort = db.OpenSchemaWriter(out _)!.MutateUserProperty(
            db.Workspace, u1Entry.Root, "TableDef 'U1'", PropertySectionKind.ObjectValues, "", "Description", shortDesc, isAppend: true);
        Assert.True(addShort.Succeeded, addShort.Refused?.NotWritten ?? addShort.Accepted.Detail);
        db.OnSchemaPublished(addShort.ExtentPages);

        // Case 2: SingleRow LVAL LvProp (matching evidence/r-lock-3-4-txn/read-schema-held-descriptors f506c177f9.a1
        // participant b calls 35-37, 44: Description = "changed by b" on table U -> > 64 B external LVAL).
        Assert.True(ActionExecutor.Execute("CREATE TABLE U2 (ID COUNTER CONSTRAINT PK_U2 PRIMARY KEY, N LONG, W TEXT(20))", db).Succeeded);
        CatalogEntry u2Entry = db.Catalog.LocalTables(D).Single(t => t.Name == "U2");
        StoredProperty longDesc = new("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("changed by b"));
        SchemaOutcome addLong = db.OpenSchemaWriter(out _)!.MutateUserProperty(
            db.Workspace, u2Entry.Root, "TableDef 'U2'", PropertySectionKind.ObjectValues, "", "Description", longDesc, isAppend: true);
        Assert.True(addLong.Succeeded, addLong.Refused?.NotWritten ?? addLong.Accepted.Detail);
        db.OnSchemaPublished(addLong.ExtentPages);

        // Verify U2 actually spilled LvProp to a SingleRow LVAL page before dropping.
        (IReadOnlyList<uint> ownedBefore, _) = ReadLvPropMaps(db.Image.Snapshot());
        Assert.NotEmpty(ownedBefore);

        // SQL DROP TABLE succeeds for both U1 (inline) and U2 (SingleRow LVAL) and removes both from MSysObjects.
        ActionOutcome drop1 = ActionExecutor.Execute("DROP TABLE U1", db);
        Assert.True(drop1.Succeeded, drop1.Failure?.Message);
        ActionOutcome drop2 = ActionExecutor.Execute("DROP TABLE U2", db);
        Assert.True(drop2.Succeeded, drop2.Failure?.Message);

        Assert.DoesNotContain(db.Catalog.LocalTables(D), t => t.Name is "U1" or "U2");
        (IReadOnlyList<uint> ownedAfter, IReadOnlyList<uint> freeAfter) = ReadLvPropMaps(db.Image.Snapshot());
        Assert.Empty(ownedAfter);
        Assert.Empty(freeAfter);
    }

    [Fact]
    public void Drop_table_refuses_unrecorded_objectvalues_properties_mdb_txn_and_dao_route_by_name()
    {
        DateTime ts = new(2026, 12, 27, 2, 0, 0, DateTimeKind.Utc);
        byte[] freshAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));

        using (var db = new WritableSqlFixture(freshAccdb, exclusive: false))
        {
            // 1. Unrecorded ObjectValues property name ("CustomProp") stays refused by name.
            Assert.True(ActionExecutor.Execute("CREATE TABLE TCust (ID LONG)", db).Succeeded);
            CatalogEntry custEntry = db.Catalog.LocalTables(D).Single(t => t.Name == "TCust");
            StoredProperty customProp = new("CustomProp", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("val"));
            SchemaOutcome addCust = db.OpenSchemaWriter(out _)!.MutateUserProperty(
                db.Workspace, custEntry.Root, "TableDef 'TCust'", PropertySectionKind.ObjectValues, "", "CustomProp", customProp, isAppend: true);
            Assert.True(addCust.Succeeded, addCust.Refused?.NotWritten ?? addCust.Accepted.Detail);
            db.OnSchemaPublished(addCust.ExtentPages);

            ActionOutcome dropCust = ActionExecutor.Execute("DROP TABLE TCust", db);
            Assert.False(dropCust.Succeeded);
            Assert.Contains("non-ColumnValues LvProp sections", dropCust.Failure!.Message);

            // 2. Table with Description stays refused on DAO TableDefs.Delete route and inside BeginTrans.
            Assert.True(ActionExecutor.Execute("CREATE TABLE TDesc (ID LONG)", db).Succeeded);
            CatalogEntry descEntry = db.Catalog.LocalTables(D).Single(t => t.Name == "TDesc");
            StoredProperty descProp = new("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("hi"));
            SchemaOutcome addDesc = db.OpenSchemaWriter(out _)!.MutateUserProperty(
                db.Workspace, descEntry.Root, "TableDef 'TDesc'", PropertySectionKind.ObjectValues, "", "Description", descProp, isAppend: true);
            Assert.True(addDesc.Succeeded, addDesc.Refused?.NotWritten ?? addDesc.Accepted.Detail);
            db.OnSchemaPublished(addDesc.ExtentPages);

            SchemaOutcome daoDrop = db.OpenSchemaWriter(out _)!.DropTable(db.Workspace, new DropTableRequest("TDesc", SchemaRoute.Dao));
            Assert.False(daoDrop.Succeeded);
            Assert.Contains("non-ColumnValues LvProp sections", daoDrop.Refused!.Value.NotWritten);

            db.Workspace.BeginTrans();
            ActionOutcome txnDrop = ActionExecutor.Execute("DROP TABLE TDesc", db);
            Assert.False(txnDrop.Succeeded);
            Assert.Contains("non-ColumnValues LvProp sections", txnDrop.Failure!.Message);
            db.Workspace.Rollback();
        }

        // 3. Jet 4 MDB DROP TABLE with ObjectValues.Description stays refused by name.
        byte[] freshMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(ts));
        using (var mdb = new WritableSqlFixture(freshMdb, exclusive: false))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE UMdb (ID LONG)", mdb).Succeeded);
            CatalogEntry mdbEntry = mdb.Catalog.LocalTables(D).Single(t => t.Name == "UMdb");
            StoredProperty descProp = new("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("hi"));
            SchemaOutcome addDesc = mdb.OpenSchemaWriter(out _)!.MutateUserProperty(
                mdb.Workspace, mdbEntry.Root, "TableDef 'UMdb'", PropertySectionKind.ObjectValues, "", "Description", descProp, isAppend: true);
            Assert.True(addDesc.Succeeded, addDesc.Refused?.NotWritten ?? addDesc.Accepted.Detail);
            mdb.OnSchemaPublished(addDesc.ExtentPages);

            ActionOutcome mdbDrop = ActionExecutor.Execute("DROP TABLE UMdb", mdb);
            Assert.False(mdbDrop.Succeeded);
            Assert.Contains("non-ColumnValues LvProp sections", mdbDrop.Failure!.Message);
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 3: SELECT [A]/0 AS X static Field.Type = 7 (dbDouble)
    // -------------------------------------------------------------------------

    [Fact]
    public void Select_long_column_divided_by_zero_literal_reports_field_type_double_and_defers_div0_to_read()
    {
        // evidence/r-cplx-rebuild/calc-admission (5dd6393f7b.a1.json calls 375-376):
        // T(ID COUNTER PK, A LONG, S TEXT(30)) with (A=10, S='abc');
        // SELECT [A]/0 AS X FROM T WHERE ID = 1 -> Field.Type = 7 (dbDouble), Field.Value fails 11 (Division by zero).
        DateTime ts = new(2026, 12, 27, 2, 0, 0, DateTimeKind.Utc);
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        using var db = new WritableSqlFixture(fresh, exclusive: true);

        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, A LONG, S TEXT(30), B BYTE)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (A, S, B) VALUES (10, 'abc', 4)", db).Succeeded);

        // Positive: [A]/0 -> FieldType 7, Read fails error 11 (Division by zero).
        using (BoundSelect plan = BoundSelect.Prepare("SELECT [A]/0 AS X FROM T WHERE ID = 1", db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            Assert.Equal(7, plan.Columns[0].FieldType);
            Assert.Equal(ColumnTypeRule.Bound, plan.Columns[0].TypeRule);
            Assert.Null(plan.Columns[0].TypeOpen);

            using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail)!;
            Assert.Null(openFail);
            Assert.False(cur.Eof);
            Assert.Equal("X", cur.Columns[0].Name);
            Assert.Equal(7, cur.FieldType(0, out string? typeOpen));
            Assert.Null(typeOpen);

            Assert.False(cur.Read(0, out _, out SqlFailure? readFail));
            Assert.NotNull(readFail);
            Assert.Equal(SqlPhase.Read, readFail!.Phase);
            Assert.Equal(AceError.DivisionByZero, readFail.Number);
        }

        // Positive: non-zero [A]/2 -> FieldType 7, Value VT_R8 5.0.
        using (BoundSelect plan = BoundSelect.Prepare("SELECT [A]/2 AS X FROM T WHERE ID = 1", db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail)!;
            Assert.Null(openFail);
            Assert.Equal(7, cur.FieldType(0, out string? typeOpen));
            Assert.Null(typeOpen);
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail));
            Assert.Null(readFail);
            Assert.Equal((ushort)VarType.R8, v.Vt);
            Assert.Equal(5.0, BitConverter.Int64BitsToDouble(v.Int64));
        }

        // Negative: unrecorded division operand combinations stay NotModelled.ExpressionFieldType.
        foreach (string unrecordedSql in new[]
        {
            "SELECT [A]/1.5 AS X FROM T WHERE ID = 1",
            "SELECT [A]/[S] AS X FROM T WHERE ID = 1",
            "SELECT [B]/0 AS X FROM T WHERE ID = 1",
        })
        {
            using BoundSelect plan = BoundSelect.Prepare(unrecordedSql, db, out SqlFailure? bindFail)!;
            Assert.Null(bindFail);
            Assert.Null(plan.Columns[0].FieldType);
            Assert.Equal(ColumnTypeRule.NotModelled, plan.Columns[0].TypeRule);
            Assert.Equal("NotModelled.ExpressionFieldType", plan.Columns[0].TypeOpen);
        }
    }
}
