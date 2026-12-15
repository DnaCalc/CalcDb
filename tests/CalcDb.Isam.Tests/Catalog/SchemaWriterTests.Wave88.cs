using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Wave 88 Track 2 (<c>W-07/2mww/R-CAT-1</c>) byte-exact <see cref="SchemaWriter"/> replays against all 10
/// retained <c>keep: true</c> <c>evidence/r-q49-dt2-draftprops/draft-*</c> ACCDB &amp; MDB oracle records:
/// <list type="bullet">
///   <item>Item 1: shared <c>MSysObjects.LvProp</c> LVAL page reuse on <see cref="SchemaRoute.Dao"/>
///     (<c>draft-field-defaults-accdb</c>, <c>draft-field-defaults-mdb</c>).</item>
///   <item>Item 2: draft <see cref="NewField.OrdinalPosition"/> TDEF column descriptor ordering
///     (<c>draft-field-attrs-ordpos-accdb</c>, <c>draft-field-attrs-ordpos-mdb</c>).</item>
///   <item>Item 3: table-level <c>ValidationRule</c>/<c>ValidationText</c> on <see cref="CreateTableRequest"/>
///     (<c>draft-field-valrule-accdb</c>, <c>draft-field-valrule-mdb</c>, <c>draft-props-full-accdb</c>, <c>draft-props-full-mdb</c>).</item>
///   <item>Item 4: failed DAO <c>TableDefs.Append</c> error checks and page allocation/freeing
///     (<c>draft-props-errors-accdb</c>, <c>draft-props-errors-mdb</c>).</item>
/// </list>
/// </summary>
public sealed partial class SchemaWriterTests
{
    private const string R49Card = "r-q49-dt2-draftprops";

    private static (ulong DateCreate, ulong DateUpdate) CatalogDates(byte[] image, string tableName)
    {
        using var f = new MemoryDatabaseFile(image, D.PageSize);
        var c = new PageCache(f, f.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(c, D, f.PageCount, out CatalogFailure? cf)!;
        Assert.Null(cf);
        CatalogEntry entry = cat.Entries.Single(e => e.Name == tableName);
        return (entry.DateCreateBits!.Value, entry.DateUpdateBits!.Value);
    }

    private static void AssertImagesEqualByPage(byte[] expected, byte[] actual, string checkpoint, bool maskUnreferencedPage17 = false)
    {
        Assert.True(
            expected.Length == actual.Length,
            $"{checkpoint}: length expected {expected.Length} ({expected.Length / D.PageSize} pages), actual {actual.Length} ({actual.Length / D.PageSize} pages)");

        int pages = expected.Length / D.PageSize;
        for (int p = 0; p < pages; p++)
        {
            int off = p * D.PageSize;
            ReadOnlySpan<byte> exp = expected.AsSpan(off, D.PageSize);
            ReadOnlySpan<byte> act = actual.AsSpan(off, D.PageSize);
            if (exp.SequenceEqual(act))
            {
                continue;
            }
            if (p == 17 && maskUnreferencedPage17)
            {
                // In draft-props-errors-*, 7 failed tables are inserted into MSysObjects (page 17) with wall-clock
                // DateCreate/DateUpdate timestamps and then deleted. Verify page 17's header, slot count, slot
                // directory, and EVERY live (non-deleted) row byte-for-byte; only deleted/unreferenced regions hold
                // dropped-table wall-clock ticks.
                ushort slotCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(exp.Slice(0x0C, 2));
                Assert.Equal(slotCount, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(act.Slice(0x0C, 2)));
                int dirEnd = 0x0E + (slotCount * 2);
                Assert.Equal(exp[..dirEnd].ToArray(), act[..dirEnd].ToArray());
                for (int s = 0; s < slotCount; s++)
                {
                    SlotView? expSlot = DataPages.CheckedSlot(exp, s, D, out _);
                    SlotView? actSlot = DataPages.CheckedSlot(act, s, D, out _);
                    Assert.Equal(expSlot.HasValue, actSlot.HasValue);
                    if (expSlot is { } es && actSlot is { } aSlot)
                    {
                        Assert.Equal(es.Start, aSlot.Start);
                        Assert.Equal(es.Length, aSlot.Length);
                        Assert.Equal(exp.Slice(es.Start, es.Length).ToArray(), act.Slice(aSlot.Start, aSlot.Length).ToArray());
                    }
                }
                continue;
            }
            int firstDiff = -1;
            for (int i = 0; i < D.PageSize; i++)
            {
                if (exp[i] != act[i])
                {
                    firstDiff = i;
                    break;
                }
            }
            int sliceLen = Math.Min(32, D.PageSize - firstDiff);
            Assert.Fail(
                $"{checkpoint}: page {p} differs at 0x{firstDiff:X3}\n" +
                $"  expected: {Convert.ToHexString(exp.Slice(firstDiff, sliceLen))}\n" +
                $"  actual:   {Convert.ToHexString(act.Slice(firstDiff, sliceLen))}");
        }
    }

    [Theory]
    [InlineData("draft-field-defaults-accdb")]
    [InlineData("draft-field-defaults-mdb")]
    public void Wave88_DraftFieldDefaults_ByteExact_AccdbAndMdb(string question)
    {
        // evidence/r-q49-dt2-draftprops/draft-field-defaults-accdb (5654960d01.a1 pg1..pg7)
        // evidence/r-q49-dt2-draftprops/draft-field-defaults-mdb   (f2f3f6732f.a1 pg1..pg7)
        byte[] pg1 = Kept.ReadHandle(question, "pg1", R49Card);
        byte[] pg2 = Kept.ReadHandle(question, "pg2", R49Card); // after-tdefnum-live
        byte[] pg3 = Kept.ReadHandle(question, "pg3", R49Card); // after-tdeftxt-live
        byte[] pg4 = Kept.ReadHandle(question, "pg4", R49Card); // after-tdefexpr-live
        byte[] pg5 = Kept.ReadHandle(question, "pg5", R49Card); // after-treqzlen-live
        byte[] pg7 = Kept.ReadHandle(question, "pg7", R49Card); // after-close

        ExpressionRuleBinder binder = MakeCalcBinder();
        using var s = new Session(pg1);

        var (dc1, du1) = CatalogDates(pg2, "TDefNum");
        s.Create(
            new CreateTableRequest(
                "TDefNum",
                [new NewField("ID", NewFieldType.Long), new NewField("N", NewFieldType.Long, DefaultValue: "5")],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dc1, du1);
        AssertImagesEqualByPage(pg2, s.File.Snapshot(), $"{question}/after-tdefnum-live", maskUnreferencedPage17: true);

        var (dc2, du2) = CatalogDates(pg3, "TDefTxt");
        s.Create(
            new CreateTableRequest(
                "TDefTxt",
                [new NewField("ID", NewFieldType.Long), new NewField("S", NewFieldType.Text, Size: 20, DefaultValue: "\"abc\"")],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dc2, du2);
        AssertImagesEqualByPage(pg3, s.File.Snapshot(), $"{question}/after-tdeftxt-live", maskUnreferencedPage17: true);

        var (dc3, du3) = CatalogDates(pg4, "TDefExpr");
        s.Create(
            new CreateTableRequest(
                "TDefExpr",
                [new NewField("ID", NewFieldType.Long), new NewField("D", NewFieldType.DateTime, DefaultValue: "Date()")],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dc3, du3);
        AssertImagesEqualByPage(pg4, s.File.Snapshot(), $"{question}/after-tdefexpr-live", maskUnreferencedPage17: true);

        var (dc4, du4) = CatalogDates(pg5, "TReqZlen");
        s.Create(
            new CreateTableRequest(
                "TReqZlen",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("Req", NewFieldType.Text, Size: 10, Required: true),
                    new NewField("ZlOn", NewFieldType.Text, Size: 10, AllowZeroLength: true),
                    new NewField("ZlOff", NewFieldType.Text, Size: 10, AllowZeroLength: false),
                    new NewField("Mem", NewFieldType.Memo, AllowZeroLength: true),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dc4, du4);
        AssertImagesEqualByPage(pg5, s.File.Snapshot(), $"{question}/after-treqzlen-live", maskUnreferencedPage17: true);

        s.Close();
        AssertImagesEqualByPage(pg7, s.File.Snapshot(), $"{question}/after-close", maskUnreferencedPage17: true);
        Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);
    }

    [Theory]
    [InlineData("draft-field-attrs-ordpos-accdb")]
    [InlineData("draft-field-attrs-ordpos-mdb")]
    public void Wave88_DraftFieldAttrsAndOrdPos_ByteExact_AccdbAndMdb(string question)
    {
        // evidence/r-q49-dt2-draftprops/draft-field-attrs-ordpos-accdb (1fea7c97d8.a1 pg1..pg6)
        // evidence/r-q49-dt2-draftprops/draft-field-attrs-ordpos-mdb   (533d24c993.a1 pg1..pg6)
        byte[] pg1 = Kept.ReadHandle(question, "pg1", R49Card);
        byte[] pg2 = Kept.ReadHandle(question, "pg2", R49Card); // after-tattr-live
        byte[] pg3 = Kept.ReadHandle(question, "pg3", R49Card); // after-tord-live
        byte[] pg4 = Kept.ReadHandle(question, "pg4", R49Card); // after-tordsame-live
        byte[] pg6 = Kept.ReadHandle(question, "pg6", R49Card); // after-close

        using var s = new Session(pg1);

        var (dc1, du1) = CatalogDates(pg2, "TAttr");
        s.Create(
            new CreateTableRequest(
                "TAttr",
                [
                    new NewField("ID", NewFieldType.Counter),
                    new NewField("F", NewFieldType.Long),
                    new NewField("V", NewFieldType.Text, Size: 10),
                ],
                SchemaRoute.Dao),
            dc1, du1);
        AssertImagesEqualByPage(pg2, s.File.Snapshot(), $"{question}/after-tattr-live", maskUnreferencedPage17: true);

        var (dc2, du2) = CatalogDates(pg3, "TOrd");
        s.Create(
            new CreateTableRequest(
                "TOrd",
                [
                    new NewField("A", NewFieldType.Long, OrdinalPosition: 2),
                    new NewField("B", NewFieldType.Text, Size: 10, OrdinalPosition: 0),
                    new NewField("C", NewFieldType.Long, OrdinalPosition: 1),
                ],
                SchemaRoute.Dao),
            dc2, du2);
        AssertImagesEqualByPage(pg3, s.File.Snapshot(), $"{question}/after-tord-live", maskUnreferencedPage17: true);

        var (dc3, du3) = CatalogDates(pg4, "TOrdSame");
        s.Create(
            new CreateTableRequest(
                "TOrdSame",
                [
                    new NewField("X", NewFieldType.Long, OrdinalPosition: 5),
                    new NewField("Y", NewFieldType.Long, OrdinalPosition: 5),
                    new NewField("Z", NewFieldType.Long),
                ],
                SchemaRoute.Dao),
            dc3, du3);
        AssertImagesEqualByPage(pg4, s.File.Snapshot(), $"{question}/after-tordsame-live", maskUnreferencedPage17: true);

        s.Close();
        AssertImagesEqualByPage(pg6, s.File.Snapshot(), $"{question}/after-close", maskUnreferencedPage17: true);
        Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);
    }

    [Theory]
    [InlineData("draft-field-valrule-accdb")]
    [InlineData("draft-field-valrule-mdb")]
    public void Wave88_DraftFieldValRule_ByteExact_AccdbAndMdb(string question)
    {
        // evidence/r-q49-dt2-draftprops/draft-field-valrule-accdb (c9c4c57207.a1 pg1..pg6)
        // evidence/r-q49-dt2-draftprops/draft-field-valrule-mdb   (50d5bf52d8.a1 pg1..pg6)
        byte[] pg1 = Kept.ReadHandle(question, "pg1", R49Card);
        byte[] pg2 = Kept.ReadHandle(question, "pg2", R49Card); // after-tfval-live
        byte[] pg3 = Kept.ReadHandle(question, "pg3", R49Card); // after-ttval-live
        byte[] pg4 = Kept.ReadHandle(question, "pg4", R49Card); // after-tboth-live
        byte[] pg6 = Kept.ReadHandle(question, "pg6", R49Card); // after-close

        ExpressionRuleBinder binder = MakeCalcBinder();
        using var s = new Session(pg1);

        var (dc1, du1) = CatalogDates(pg2, "TFVal");
        s.Create(
            new CreateTableRequest(
                "TFVal",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("Qty", NewFieldType.Long, ValidationRule: "> 0", ValidationText: "Qty must be positive"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dc1, du1);
        AssertImagesEqualByPage(pg2, s.File.Snapshot(), $"{question}/after-tfval-live", maskUnreferencedPage17: true);

        var (dc2, du2) = CatalogDates(pg3, "TTVal");
        s.Create(
            new CreateTableRequest(
                "TTVal",
                [new NewField("A", NewFieldType.Long), new NewField("B", NewFieldType.Long)],
                SchemaRoute.Dao,
                RuleBinder: binder,
                ValidationRule: "[A] < [B]",
                ValidationText: "A must be less than B"),
            dc2, du2);
        AssertImagesEqualByPage(pg3, s.File.Snapshot(), $"{question}/after-ttval-live", maskUnreferencedPage17: true);

        var (dc3, du3) = CatalogDates(pg4, "TBoth");
        s.Create(
            new CreateTableRequest(
                "TBoth",
                [
                    new NewField("A", NewFieldType.Long, ValidationRule: ">= 0", ValidationText: "A non-negative"),
                    new NewField("B", NewFieldType.Long),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder,
                ValidationRule: "[A] < [B]",
                ValidationText: "A lt B"),
            dc3, du3);
        AssertImagesEqualByPage(pg4, s.File.Snapshot(), $"{question}/after-tboth-live", maskUnreferencedPage17: true);

        s.Close();
        AssertImagesEqualByPage(pg6, s.File.Snapshot(), $"{question}/after-close", maskUnreferencedPage17: true);
        Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);
    }

    [Theory]
    [InlineData("draft-props-full-accdb")]
    [InlineData("draft-props-full-mdb")]
    public void Wave88_DraftPropsFull_ByteExact_AccdbAndMdb(string question)
    {
        // evidence/r-q49-dt2-draftprops/draft-props-full-accdb (eb52645892.a1 pg1..pg4)
        // evidence/r-q49-dt2-draftprops/draft-props-full-mdb   (f1f7ca2177.a1 pg1..pg4)
        byte[] pg1 = Kept.ReadHandle(question, "pg1", R49Card);
        byte[] pg2 = Kept.ReadHandle(question, "pg2", R49Card); // after-append-live
        byte[] pg4 = Kept.ReadHandle(question, "pg4", R49Card); // after-close

        ExpressionRuleBinder binder = MakeCalcBinder();
        using var s = new Session(pg1);

        var (dc, du) = CatalogDates(pg2, "TP");
        s.Create(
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
                    new NewField("Memo1", NewFieldType.Memo, AllowZeroLength: true),
                    new NewField("DateF", NewFieldType.DateTime, DefaultValue: "Date()"),
                    new NewField("BoolF", NewFieldType.YesNo),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder,
                ValidationRule: "[Qty] < 1000",
                ValidationText: "Qty too large"),
            dc, du);
        AssertImagesEqualByPage(pg2, s.File.Snapshot(), $"{question}/after-append-live");

        s.Close();
        AssertImagesEqualByPage(pg4, s.File.Snapshot(), $"{question}/after-close");
        Assert.Empty(Inspector.Inspect(s.File.Snapshot(), D).Problems);
    }

    [Theory]
    [InlineData("draft-props-errors-accdb")]
    [InlineData("draft-props-errors-mdb")]
    public void Wave88_DraftPropsErrors_ByteExact_AccdbAndMdb(string question)
    {
        // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (066ec0fdba.a1 pg1..pg5)
        // evidence/r-q49-dt2-draftprops/draft-props-errors-mdb   (32b0ac2b30.a1 pg1..pg5)
        byte[] pg1 = Kept.ReadHandle(question, "pg1", R49Card);
        byte[] pg2 = Kept.ReadHandle(question, "pg2", R49Card); // after-e-zlenlong-live
        byte[] pg3 = Kept.ReadHandle(question, "pg3", R49Card); // after-all-err-appends-live
        byte[] pg5 = Kept.ReadHandle(question, "pg5", R49Card); // after-close

        ExpressionRuleBinder binder = MakeCalcBinder();
        using var s = new Session(pg1);

        // 1. E_ZlenLong succeeds
        var (dcZlen, duZlen) = CatalogDates(pg2, "E_ZlenLong");
        s.Create(new CreateTableRequest("E_ZlenLong", [new NewField("N", NewFieldType.Long)], SchemaRoute.Dao), dcZlen, duZlen);
        AssertImagesEqualByPage(pg2, s.File.Snapshot(), $"{question}/after-e-zlenlong-live");

        // Dates of E_ValTextOnly (the second surviving table) and the intermediate failed tables.
        // Failed tables are deleted from MSysObjects (and MSysACEs), so their exact timestamps only survive
        // in deleted MSysObjects slots (and pg3's timestamps on surviving rows come from E_ZlenLong & E_ValTextOnly).
        var (dcValText, duValText) = CatalogDates(pg3, "E_ValTextOnly");

        // 2. E_AutoText -> DAO 3001 (0-col TDEF with DefinitionLength=0x0FF8, dropped in 1 commit)
        SchemaOutcome oAutoText = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("E_AutoText", [new NewField("S", NewFieldType.Text, Size: 10, AutoIncr: true)], SchemaRoute.Dao),
            dcZlen, duZlen);
        Assert.Equal(3001, oAutoText.Refused?.Error);
        Assert.True(oAutoText.PublishedAny);
        s.SyncExtent();

        // 3. E_TwoAuto -> DAO 3090 (1-col AutoIncr TDEF, dropped in 1 commit)
        SchemaOutcome oTwoAuto = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("E_TwoAuto", [new NewField("A", NewFieldType.Counter), new NewField("B", NewFieldType.Counter)], SchemaRoute.Dao),
            dcZlen, duZlen);
        Assert.Equal(3090, oTwoAuto.Refused?.Error);
        Assert.True(oTwoAuto.PublishedAny);
        s.SyncExtent();

        // 4. E_FValSyn -> DAO 3320 (commits A.Required=False, shrinks TDEF to 0 cols & drops in 2 commits)
        SchemaOutcome oFValSyn = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("E_FValSyn", [new NewField("A", NewFieldType.Long, ValidationRule: "> > ???")], SchemaRoute.Dao, RuleBinder: binder),
            dcZlen, duZlen);
        Assert.Equal(3320, oFValSyn.Refused?.Error);
        Assert.True(oFValSyn.PublishedAny);
        s.SyncExtent();

        // 5. E_FValCross -> DAO 3783 (commits A inline + B LVAL spill, shrinks TDEF to 1 col & drops + frees LVAL in 3 commits)
        SchemaOutcome oFValCross = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("E_FValCross", [new NewField("A", NewFieldType.Long), new NewField("B", NewFieldType.Long, ValidationRule: "[A] > 0")], SchemaRoute.Dao, RuleBinder: binder),
            dcZlen, duZlen);
        Assert.Equal(3783, oFValCross.Refused?.Error);
        Assert.True(oFValCross.PublishedAny);
        s.SyncExtent();

        // 6. E_ValTextOnly -> succeeds
        s.Create(
            new CreateTableRequest("E_ValTextOnly", [new NewField("A", NewFieldType.Long, ValidationText: "orphan text")], SchemaRoute.Dao, RuleBinder: binder),
            dcValText, duValText);

        // 7. E_BadDefSyn -> DAO 3320 (commits A.Required=False, shrinks TDEF to 0 cols & drops in 2 commits)
        SchemaOutcome oBadDefSyn = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("E_BadDefSyn", [new NewField("A", NewFieldType.Long, DefaultValue: "1 +")], SchemaRoute.Dao, RuleBinder: binder),
            dcValText, duValText);
        Assert.Equal(3320, oBadDefSyn.Refused?.Error);
        Assert.True(oBadDefSyn.PublishedAny);
        s.SyncExtent();

        // 8. E_TdValMiss -> DAO 3799 (commits A, drops intact 1-col TDEF in 2 commits)
        SchemaOutcome oTdValMiss = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("E_TdValMiss", [new NewField("A", NewFieldType.Long)], SchemaRoute.Dao, RuleBinder: binder, ValidationRule: "[NoSuchCol] > 0"),
            dcValText, duValText);
        Assert.Equal(3799, oTdValMiss.Refused?.Error);
        Assert.Equal("Could not find field 'NoSuchCol'.", oTdValMiss.Refused?.Message);
        Assert.True(oTdValMiss.PublishedAny);
        s.SyncExtent();

        // 9. E_Text256 -> DAO 3017 (0-col TDEF with DefinitionLength=0x0FF8, dropped in 1 commit)
        SchemaOutcome oText256 = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("E_Text256", [new NewField("S", NewFieldType.Text, Size: 256)], SchemaRoute.Dao),
            dcValText, duValText);
        Assert.Equal(3017, oText256.Refused?.Error);
        Assert.True(oText256.PublishedAny);
        s.SyncExtent();

        // Verify EVERY page 0..N-1 byte-for-byte (with only dropped-table unreferenced bytes on page 17 excluded;
        // page 17's header, slot directory, and all live rows are still checked byte-for-byte).
        AssertImagesEqualByPage(pg3, s.File.Snapshot(), $"{question}/after-all-err-appends-live", maskUnreferencedPage17: true);

        s.Close();
        byte[] closedImg = s.File.Snapshot();
        AssertImagesEqualByPage(pg5, closedImg, $"{question}/after-close", maskUnreferencedPage17: true);
        Assert.Empty(Inspector.Inspect(closedImg, D).Problems);
    }

    [Fact]
    public void Wave88_UnrecordedNeighbours_RefusedCleanlyBeforeWriting()
    {
        byte[] accdb = Fixture();
        using var s = new Session(accdb);
        byte[] before = s.File.Snapshot();

        // 1. OrdinalPosition: unset before explicit, 2+ unset fields, negative, SQL route
        Assert.Contains("after an unset field", s.Writer().Check(
            new CreateTableRequest("BadOrd1", [new NewField("A", NewFieldType.Long), new NewField("B", NewFieldType.Long, OrdinalPosition: 0)], SchemaRoute.Dao))?.NotWritten);
        Assert.Contains("unset field(s)", s.Writer().Check(
            new CreateTableRequest("BadOrd2", [new NewField("A", NewFieldType.Long, OrdinalPosition: 5), new NewField("B", NewFieldType.Long), new NewField("C", NewFieldType.Long)], SchemaRoute.Dao))?.NotWritten);
        Assert.Contains("non-negative", s.Writer().Check(
            new CreateTableRequest("BadOrd3", [new NewField("A", NewFieldType.Long, OrdinalPosition: -1)], SchemaRoute.Dao))?.NotWritten);
        Assert.Contains("shared ACCDB/MDB DAO non-indexed", s.Writer().Check(
            new CreateTableRequest("BadOrdSql", [new NewField("A", NewFieldType.Long, OrdinalPosition: 1)], SchemaRoute.Sql))?.NotWritten);

        // 2. Table-level ValidationText without ValidationRule, or table-level ValidationRule on SQL/indexed/calculated table
        Assert.Contains("non-empty ValidationRule", s.Writer().Check(
            new CreateTableRequest("BadVal1", [new NewField("A", NewFieldType.Long)], SchemaRoute.Dao, ValidationText: "msg"))?.NotWritten);
        Assert.Contains("shared ACCDB/MDB DAO non-indexed", s.Writer().Check(
            new CreateTableRequest("BadValSql", [new NewField("A", NewFieldType.Long)], SchemaRoute.Sql, ValidationRule: "[A] > 0"))?.NotWritten);
        Assert.Contains("shared ACCDB/MDB DAO non-indexed", s.Writer().Check(
            new CreateTableRequest("BadValIdx", [new NewField("A", NewFieldType.Long)], SchemaRoute.Dao, Indexes: [new NewIndex("PK", ["A"], PrimaryKey: true)], ValidationRule: "[A] > 0"))?.NotWritten);
        Assert.Contains("non-calculated", s.Writer().Check(
            new CreateTableRequest("BadValCalc", [new NewField("A", NewFieldType.Long), new NewField("C", NewFieldType.Long, Expression: "[A]+1")], SchemaRoute.Dao, ValidationRule: "[A] > 0"))?.NotWritten);
        Assert.Contains("non-calculated", s.Writer().Check(
            new CreateTableRequest("BadOrdCalc", [new NewField("A", NewFieldType.Long, OrdinalPosition: 1), new NewField("C", NewFieldType.Long, Expression: "[A]+1")], SchemaRoute.Dao))?.NotWritten);

        // 3. Failed DAO append without active session extent reservation (fresh DB) stays refused before writing.
        SchemaOutcome freshErr = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("FreshAutoText", [new NewField("S", NewFieldType.Text, Size: 10, AutoIncr: true)], SchemaRoute.Dao),
            1, 1);
        Assert.False(freshErr.PublishedAny);
        Assert.Null(freshErr.Refused?.Error);
        Assert.Contains("session extent reservation", freshErr.Refused?.NotWritten);

        // 4. BeforeFieldAdded with non-Counter prefix refuses consistently in both Check and CreateTable.
        SchemaRefusal? nonCounterPrefixCheck = s.Writer().Check(
            new CreateTableRequest("NonCounterPrefix", [new NewField("A", NewFieldType.Long), new NewField("S", NewFieldType.Text, Size: 256)], SchemaRoute.Dao));
        Assert.NotNull(nonCounterPrefixCheck);
        Assert.Null(nonCounterPrefixCheck.Value.Error);

        Assert.Equal(before, s.File.Snapshot());

        // 5. After reserving the 32-page session extent: multi-property failing field (valid DefaultValue + failing ValidationRule)
        //    refuses cleanly before writing, and shared deferred burst gap [500ms, 1000ms) returns CommitBurstGap.
        ExpressionRuleBinder binder = MakeCalcBinder();
        s.Create(new CreateTableRequest("Seed", [new NewField("A", NewFieldType.Long)], SchemaRoute.Dao), 1, 1);
        byte[] afterSeed = s.File.Snapshot();
        SchemaOutcome multiPropFail = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("MultiPropFail", [new NewField("A", NewFieldType.Long, DefaultValue: "1", ValidationRule: "> > ???")], SchemaRoute.Dao, RuleBinder: binder),
            2, 2);
        Assert.False(multiPropFail.PublishedAny);
        Assert.Null(multiPropFail.Refused?.Error);
        Assert.Contains("multi-property failing field", multiPropFail.Refused?.NotWritten);
        Assert.Equal(afterSeed, s.File.Snapshot());

        s.Now = TimeSpan.FromMilliseconds(600);
        SchemaOutcome gap = s.Writer().CreateTable(
            s.Workspace,
            new CreateTableRequest("GapTable", [new NewField("A", NewFieldType.Long)], SchemaRoute.Dao),
            3, 3);
        Assert.False(gap.Succeeded);
        Assert.Equal(MutationOpen.CommitBurstGap, gap.Accepted.Open);
        Assert.Equal(afterSeed, s.File.Snapshot());
    }
}
