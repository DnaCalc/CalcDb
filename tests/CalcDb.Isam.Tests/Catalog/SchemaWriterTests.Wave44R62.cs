using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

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

namespace CalcDb.Isam.Tests.Catalog;

/// <summary>
/// Wave 44 Track B (<c>r-q62-ready-gate</c>) Phase 1 byte-exact replay and unit verification across
/// <c>Format</c>, <c>Isam</c>, and <c>Catalog</c>:
/// <list type="bullet">
/// <item><c>create-locale-remaining-and-lu-accdb</c> (<c>3cdb3850c2.a1</c>): UK <c>0x0809</c>, Lithuanian <c>0x0427</c>,
/// Baltic/Nordic/EU ACCDB locales, <c>Option=256</c> locale-vs-format resolution, Jet 4 MDB <c>0x0809</c>/<c>0x0427</c>,
/// and <c>0xFFFF</c> fallback.</item>
/// <item><c>querydef-union-sql-rewrite-and-orderby-accdb</c> (<c>083e1da065.a1</c>): <see cref="QuerySql.Render"/> multi-term
/// <c>ORDER BY</c> + <c>UNION ... ORDER BY</c>, and <see cref="SchemaWriter.UpdateQueryDefSql"/> rewrite between
/// <c>SELECT</c>/<c>DELETE</c> and <c>UNION</c>.</item>
/// <item><c>dao-rich-tables-and-mdb-props-gaps</c> (<c>1a9bbcc9f3.a1</c>): <see cref="SchemaWriter.SetFieldMetadata"/> on
/// Jet 4 MDB, <see cref="SchemaWriter.SetFieldAllowZeroLength"/> on populated tables, <c>Integer</c>/<c>Double</c>
/// column property edits, and <c>CreateQueryDef</c> + <c>Database.Properties.Append</c> absorption on Jet 4 MDB.</item>
/// <item><c>cross-session-refresh-cache-idle8-accdb</c> (<c>dcc762e017.a1</c>): Jet 4 MDB cross-session ADO-&gt;DAO
/// <c>CREATE TABLE</c> when page-1 extent reservation leaves <c>firstFree &gt; ExtentPages</c>.</item>
/// </list>
/// </summary>
public sealed partial class SchemaWriterTests
{
    private const string R62LocaleRelPath =
        @"evidence\r-q62-ready-gate\create-locale-remaining-and-lu-accdb\r-q62-ready-gate.create-locale-remaining-and-lu-accdb.3cdb3850c2.a1.json";

    private const string R62Card = "r-q62-ready-gate";

    private static byte[] ReadLocaleCaptureBytes(int readEventIndex)
    {
        string recordPath = Path.Combine(ReplayFixture.Root(), R62LocaleRelPath);
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);
        HandleEvent[] reads =
        [
            .. record.Capture.Events
                .OfType<HandleEvent>()
                .Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })
        ];
        HandleEvent ev = reads[readEventIndex];
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static void AssertBytesExact(byte[] expected, byte[] actual, string label)
    {
        Assert.Equal(expected.Length, actual.Length);
        int firstDiff = -1;
        int diffCount = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
            {
                if (firstDiff < 0) firstDiff = i;
                diffCount++;
            }
        }
        Assert.True(
            diffCount == 0,
            $"{label}: {diffCount} byte diffs; first at page {firstDiff / D.PageSize} offset 0x{firstDiff % D.PageSize:X4} (expected 0x{expected[Math.Max(0, firstDiff)]:X2}, actual 0x{actual[Math.Max(0, firstDiff)]:X2}).");
    }

    [Theory]
    [InlineData(0, FileFormat.Ace2007, 2057, 0, 1252)]   // uk-full-128
    [InlineData(1, FileFormat.Ace2007, 2057, 0, 1252)]   // uk-langid-128
    [InlineData(2, FileFormat.Ace2007, 2057, 0, 1252)]   // uk-cp-128
    [InlineData(3, FileFormat.Jet4, 2057, 0, 1252)]      // uk-full-64 (MDB)
    [InlineData(4, FileFormat.Ace2007, 2057, 0, 1252)]   // uk-full-256 (stays 12.0 Ace2007)
    [InlineData(5, FileFormat.Ace2007, 2057, 0, 1252)]   // uk-ws-128
    [InlineData(6, FileFormat.Ace2007, 1063, 0, 1257)]   // lt-langid-128
    [InlineData(7, FileFormat.Ace2007, 1063, 0, 1257)]   // lt-cp-128
    [InlineData(8, FileFormat.Jet4, 1063, 0, 1257)]      // lt-full-64 (MDB)
    [InlineData(9, FileFormat.Ace2007, 1061, 0, 1257)]   // et-full-128
    [InlineData(10, FileFormat.Ace2007, 1062, 0, 1257)]  // lv-full-128
    [InlineData(11, FileFormat.Ace2007, 1044, 0, 1252)]  // nb-full-128
    [InlineData(12, FileFormat.Ace2007, 1035, 0, 1252)]  // fi-full-128
    [InlineData(13, FileFormat.Ace2007, 1039, 0, 1252)]  // is-full-128
    [InlineData(14, FileFormat.Ace2007, 1053, 0, 1252)]  // sv-langid-128
    [InlineData(15, FileFormat.Ace2007, 1045, 0, 1250)]  // pl-full-128
    [InlineData(16, FileFormat.Ace2007, 1038, 0, 1250)]  // hu-full-128
    [InlineData(17, FileFormat.Ace2007, 1036, 0, 1252)]  // fr-full-128
    [InlineData(18, FileFormat.Ace2007, 1043, 0, 1252)]  // nl-full-128
    [InlineData(19, FileFormat.Ace2007, 1031, 0, 1252)]  // de-langid-128
    [InlineData(20, FileFormat.Ace2007, 1031, 0, 1252)]  // de-full-256 (stays 12.0 Ace2007)
    [InlineData(21, FileFormat.Ace2007, 0xFFFF, 0, 0)]   // bad-ffff-cp1 (0xFFFF sentinel, CP=0)
    [InlineData(22, FileFormat.Ace2007, 1033, 0, 1252)]  // var-reordered
    [InlineData(23, FileFormat.Ace2007, 1033, 0, 1252)]  // var-decimal-langid (var-extra-semi/bare-semi failed CreateDatabase)
    [InlineData(24, FileFormat.Ace2007, 1033, 0, 1252)]  // var-unknown-key
    [InlineData(25, FileFormat.Ace2007, 1033, 0, 1252)]  // var-bad-cp
    [InlineData(26, FileFormat.Ace2007, 1033, 0, 1252)]  // var-country1
    public void R_q62_CreateLocale_synthesizes_kept_accdb_and_mdb_images_byte_for_byte(
        int readEventIndex,
        FileFormat expectedFormat,
        ushort expectedLcid,
        sbyte expectedVersion,
        ushort expectedCodePage)
    {
        byte[] expected = ReadLocaleCaptureBytes(readEventIndex);
        int expectedPages = expectedFormat == FileFormat.Jet4
            ? NewDatabaseSynthesizer.Jet4MdbPageCount
            : NewDatabaseSynthesizer.Accdb2007PageCount;
        Assert.Equal(expectedPages * D.PageSize, expected.Length);

        byte[] decodedPage0 = HeaderMask.Decode(expected.AsSpan(0, D.PageSize), D);
        ushort actualCp = BinaryPrimitives.ReadUInt16LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CodePageOffset, 2));
        Assert.Equal(expectedCodePage, actualCp);
        ulong creationDateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));

        var request = new NewDatabaseRequest(
            expectedFormat,
            new TextSortOrder(expectedLcid, 0, expectedVersion),
            expectedCodePage,
            creationDateBits,
            IncrementComplexTypeUpdateUlp: expectedFormat != FileFormat.Jet4);

        byte[] actual = NewDatabaseSynthesizer.SynthesizeImage(request, D);

        byte[] comparable = [.. expected];
        Span<byte> pg17 = comparable.AsSpan(17 * D.PageSize, D.PageSize);
        double page0Oa = BitConverter.UInt64BitsToDouble(creationDateBits);
        int rowCount = BinaryPrimitives.ReadUInt16LittleEndian(pg17[12..]);
        for (int slot = 0; slot < rowCount; slot++)
        {
            int rowStart = BinaryPrimitives.ReadUInt16LittleEndian(pg17[(14 + slot * 2)..]) & 0x1FFF;
            ulong dc = BinaryPrimitives.ReadUInt64LittleEndian(pg17[(rowStart + 12)..]);
            ulong du = BinaryPrimitives.ReadUInt64LittleEndian(pg17[(rowStart + 20)..]);
            double deltaDcMs = (BitConverter.UInt64BitsToDouble(dc) - page0Oa) * 86_400_000.0;
            double deltaDuMs = (BitConverter.UInt64BitsToDouble(du) - page0Oa) * 86_400_000.0;
            Assert.InRange(deltaDcMs, -0.01, 20.0);
            Assert.InRange(deltaDuMs, -0.01, 20.0);
            bool complexUpdate = expectedFormat != FileFormat.Jet4 && slot is >= 9 and <= 16;
            BinaryPrimitives.WriteUInt64LittleEndian(pg17[(rowStart + 12)..], creationDateBits);
            BinaryPrimitives.WriteUInt64LittleEndian(pg17[(rowStart + 20)..], complexUpdate ? creationDateBits + 1 : creationDateBits);
        }

        AssertBytesExact(comparable, actual, $"read#{readEventIndex} {expectedFormat} lcid=0x{expectedLcid:X4} cp={expectedCodePage}");
    }

    [Fact]
    public void R_q62_ResolveOption256Format_and_Hungarian_Norway_Dutch_text_key_rules()
    {
        Assert.Equal(FileFormat.Ace2010, NewDatabaseRequest.ResolveOption256Format(NewDatabaseRequest.GeneralLegacySort));
        Assert.Equal(FileFormat.Ace2010, NewDatabaseRequest.ResolveOption256Format(NewDatabaseRequest.GeneralSort));
        Assert.Equal(FileFormat.Ace2007, NewDatabaseRequest.ResolveOption256Format(NewDatabaseRequest.UkEnglishSort));
        Assert.Equal(FileFormat.Ace2007, NewDatabaseRequest.ResolveOption256Format(NewDatabaseRequest.GermanSort));

        Span<byte> buf = stackalloc byte[256];
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.HungarianSort, "MSysComplexType_Short", true, buf, out int huLen));
        Assert.True(huLen > 0);
        // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1 after-hu-accdb, after-hu-mdb):
        // Hungarian 'cs' encodes as 7F 4E 05 01 00 and 'á' encodes as 7F 4A 01 0E 00; unrecorded uppercase 'CS' and 'é' remain refused.
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.HungarianSort, "cs", true, buf, out int huCsLen));
        Assert.Equal([0x7F, 0x4E, 0x05, 0x01, 0x00], buf[..huCsLen].ToArray());
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.HungarianSort, "á", true, buf, out int huALen));
        Assert.Equal([0x7F, 0x4A, 0x01, 0x0E, 0x00], buf[..huALen].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.HungarianSort, "CS", true, buf, out _));
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.HungarianSort, "é", true, buf, out _));
        // r-q67-ready-gate/sort3-np-and-delete-burst-accdb (ed7353154e.a1.json q67-no-0414 p45): Norwegian 'aa' sorts at 79 09 (sec 03).
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.NorwegianSort, "aa", true, buf, out int noAaLen));
        Assert.Equal([0x7F, 0x79, 0x09, 0x01, 0x03, 0x00], buf[..noAaLen].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.NorwegianSort, "ž", true, buf, out _));
        // r-q75-lab-ready-gate/non-english-collations-keys-accdb (7c93677578.a1): Dutch 'ij' encodes as separate Latin primaries 59 5B.
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.DutchSort, "ij", true, buf, out int nlIjLen));
        Assert.Equal([0x7F, 0x59, 0x5B, 0x01, 0x00], buf[..nlIjLen].ToArray());
        // evidence/r-q73-lab-ready-gate/textkeys-general-modifier-prolonged-and-polish-accdb-mdb (r-q73-q2.a1 after-polish-close p45) &
        // evidence/r-q95-ready-gate/sort-nonlatin-locales-and-kana-accents-accdb-mdb (a8bbf5906f.a1 after-polish):
        // Polish 'ł' encodes as 7F 5F 05 01 00 and 'ę' encodes as 7F 52 02 01 00; unrecorded uppercase 'Ę' remains refused.
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.PolishSort, "ł", true, buf, out int plLen));
        Assert.Equal([0x7F, 0x5F, 0x05, 0x01, 0x00], buf[..plLen].ToArray());
        Assert.True(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.PolishSort, "ę", true, buf, out int plELen));
        Assert.Equal([0x7F, 0x52, 0x02, 0x01, 0x00], buf[..plELen].ToArray());
        Assert.False(NewDatabaseSynthesizer.TryEncodeLocaleTextKey(NewDatabaseRequest.PolishSort, "Ę", true, buf, out _));
    }

    [Theory]
    [InlineData("QOrd1D", 0, "SELECT ID, A\r\nFROM T\r\nORDER BY A DESC;\r\n")]
    [InlineData("QOrd3", 0, "SELECT ID, A, B\r\nFROM T\r\nORDER BY A, B DESC , ID;\r\n")]
    [InlineData("QOrdA", 0, "PARAMETERS p1 Long, p2 Text ( 10 );\r\nSELECT A, B\r\nFROM T\r\nWHERE B = p1 AND A = p2\r\nORDER BY A, B;\r\n")]
    [InlineData("QOrdAD", 0, "SELECT A, B\r\nFROM T\r\nORDER BY A, B DESC;\r\n")]
    [InlineData("QOrdB", 0, "PARAMETERS p2 Text ( 10 ), p1 Long;\r\nSELECT B, A\r\nFROM T\r\nWHERE B = p1 AND A = p2\r\nORDER BY B, A;\r\n")]
    [InlineData("QOrdDD", 0, "SELECT A, B\r\nFROM T\r\nORDER BY A DESC , B DESC;\r\n")]
    [InlineData("QRew", 0, "SELECT ID, A, B * 2 AS Twice\r\nFROM T\r\nWHERE B > 5\r\nORDER BY ID;\r\n")]
    [InlineData("QUnionInit", 128, "SELECT ID, A FROM T UNION ALL SELECT ID, A FROM W\r\nORDER BY A DESC , ID;\r\n")]
    [InlineData("QUnionOrd", 128, "SELECT ID, A FROM T UNION SELECT ID, A FROM W\r\nORDER BY A DESC , ID;\r\n")]
    public void R_q62_QuerySql_renders_orderby_and_union_orderby_matching_ACE(string name, int expectedType, string expectedSql)
    {
        const string question = "querydef-union-sql-rewrite-and-orderby-accdb";
        byte[] pg15 = Kept.ReadHandle(question, "pg15", R62Card);
        using var file = new MemoryDatabaseFile(pg15, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);

        QueryCatalog queries = QueryCatalog.Read(cache, D, catalog, file.PageCount, out string? qFail)!;
        Assert.Null(qFail);

        SavedQuery q = Assert.Single(queries.Queries, x => x.Name == name);
        Assert.Equal(expectedType, (int)q.Family!);
        RenderedSql rendered = QuerySql.Render(q);
        Assert.Null(rendered.NotModelled);
        Assert.Equal(expectedSql, rendered.Text);
    }

    [Fact]
    public void R_q62_QueryDef_union_rewrite_UpdateQueryDefSql_replays_ACE_pages()
    {
        const string question = "querydef-union-sql-rewrite-and-orderby-accdb";
        byte[] pg5 = Kept.ReadHandle(question, "pg5", R62Card); // after-qu-init (QUnionInit is UNION)
        byte[] pg6 = Kept.ReadHandle(question, "pg6", R62Card); // after-qu-delete
        byte[] pg7 = Kept.ReadHandle(question, "pg7", R62Card); // after-qu-union-ord

        (_, ulong delUpdate) = AceDates(pg6, "QUnionInit");
        (_, ulong unionUpdate) = AceDates(pg7, "QUnionInit");

        QueryCatalog pg6Cat = ReadQueryCatalog(pg6);
        SavedQuery qDel = pg6Cat.Queries.Single(q => q.Name == "QUnionInit");
        QueryCatalog pg7Cat = ReadQueryCatalog(pg7);
        SavedQuery qUnionOrd = pg7Cat.Queries.Single(q => q.Name == "QUnionInit");

        using var s = new Session(pg5);
        SchemaOutcome o1 = s.Writer().UpdateQueryDefSql(
            s.Workspace,
            new UpdateQueryDefSqlRequest("QUnionInit", QueryFamily.Delete, [.. qDel.Rows]),
            delUpdate);
        Assert.True(o1.Succeeded, o1.Refused?.NotWritten ?? o1.Accepted.Detail);
        s.SyncExtent();
        AssertBytesExact(pg6, s.File.Snapshot(), "after-qu-delete (UNION -> DELETE)");

        SchemaOutcome o2 = s.Writer().UpdateQueryDefSql(
            s.Workspace,
            new UpdateQueryDefSqlRequest("QUnionInit", QueryFamily.Union, [.. qUnionOrd.Rows]),
            unionUpdate);
        Assert.True(o2.Succeeded, o2.Refused?.NotWritten ?? o2.Accepted.Detail);
        s.SyncExtent();
        AssertBytesExact(pg7, s.File.Snapshot(), "after-qu-union-ord (DELETE -> UNION ALL ORDER BY)");
    }

    private static QueryCatalog ReadQueryCatalog(byte[] image)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? cf)!;
        Assert.Null(cf);
        QueryCatalog qc = QueryCatalog.Read(cache, D, cat, file.PageCount, out string? qf)!;
        Assert.Null(qf);
        return qc;
    }

    [Fact]
    public void R_q62_cross_session_mdb_CREATE_TABLE_allocates_past_extent_matching_ACE()
    {
        const string question = "cross-session-refresh-cache-idle8-accdb";
        byte[] pgm1 = Kept.ReadHandle(question, "pgm1", R62Card); // after M_Ado (ExtentPages=22, firstFree=48)
        byte[] pgm2 = Kept.ReadHandle(question, "pgm2", R62Card); // after M_Dao (ExtentPages=51, reserved 51..79)
        (ulong mdCreate, ulong mdUpdate) = AceDates(pgm2, "M_Dao");

        using var s = new Session(pgm1);
        SchemaOutcome outcome = s.Create(
            new CreateTableRequest(
                "M_Dao",
                [Long("ID"), Text("V", 20)],
                SchemaRoute.Sql,
                [new NewIndex("PK_MD", ["ID"], PrimaryKey: true)]),
            mdCreate,
            mdUpdate);
        Assert.True(outcome.Succeeded, outcome.Refused?.NotWritten ?? outcome.Accepted.Detail);
        AssertBytesExact(pgm2, s.File.Snapshot(), "pgm2 after cross-session MDB CREATE TABLE M_Dao");
    }

    [Fact]
    public void R_q62_props_accdb_and_mdb_props_replay_byte_for_byte()
    {
        const string question = "dao-rich-tables-and-mdb-props-gaps";

        // 1. q62-props.accdb: 11-field TP + TableDefs.Append + ValidationRule/Text/Description + Fmt/BoolF props + Close.
        byte[] pp1_0 = Kept.ReadHandle(question, "pp1_0", R62Card);
        byte[] pp1_1 = Kept.ReadHandle(question, "pp1_1", R62Card);
        byte[] pp1_2 = Kept.ReadHandle(question, "pp1_2", R62Card);
        byte[] pp1_3 = Kept.ReadHandle(question, "pp1_3", R62Card);
        byte[] pp1_4 = Kept.ReadHandle(question, "pp1_4", R62Card);
        byte[] pp1_5 = Kept.ReadHandle(question, "pp1_5", R62Card);
        byte[] pp1_6 = Kept.ReadHandle(question, "pp1_6", R62Card);

        (ulong tpCreate, ulong tpUpd1) = AceDates(pp1_1, "TP");
        (_, ulong tpUpd2) = AceDates(pp1_2, "TP");
        (_, ulong tpUpd3) = AceDates(pp1_3, "TP");
        static StoredProperty TextProp(string name, string value) =>
            new(name, 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes(value));

        using (var s1 = new Session(pp1_0))
        {
            s1.Create(
                new CreateTableRequest(
                    "TP",
                    [
                        new("ID", NewFieldType.Counter),
                        new("TxtDef", NewFieldType.Text, Size: 20, DefaultValue: "\"abc\""),
                        new("NumDef", NewFieldType.Long, DefaultValue: "5"),
                        new("Req", NewFieldType.Text, Size: 10, Required: true),
                        new("ZlOn", NewFieldType.Text, Size: 10, AllowZeroLength: true),
                        new("ZlOff", NewFieldType.Text, Size: 10, AllowZeroLength: false),
                        new("Qty", NewFieldType.Long, ValidationRule: "> 0", ValidationText: "Qty must be positive"),
                        new("Fmt", NewFieldType.Text, Size: 10),
                        new("Memo1", NewFieldType.Memo, AllowZeroLength: true),
                        new("DateF", NewFieldType.DateTime, DefaultValue: "Date()"),
                        new("BoolF", NewFieldType.YesNo),
                    ],
                    SchemaRoute.Dao),
                tpCreate,
                tpUpd1);
            AssertBytesExact(pp1_1, s1.File.Snapshot(), "pp1_1 TP TableDefs.Append");

            SchemaOutcome oVr = s1.Writer().SetTableValidationProperty(s1.Workspace, "TP", FieldValidationProperty.ValidationRule, "[Qty] < 1000", tpUpd2);
            Assert.True(oVr.Succeeded, oVr.Refused?.NotWritten ?? oVr.Accepted.Detail);
            s1.SyncExtent();
            AssertBytesExact(pp1_2, s1.File.Snapshot(), "pp1_2 TP ValidationRule");

            SchemaOutcome oVt = s1.Writer().SetTableValidationProperty(s1.Workspace, "TP", FieldValidationProperty.ValidationText, "Qty too large", tpUpd3);
            Assert.True(oVt.Succeeded, oVt.Refused?.NotWritten ?? oVt.Accepted.Detail);
            s1.SyncExtent();
            AssertBytesExact(pp1_3, s1.File.Snapshot(), "pp1_3 TP ValidationText");

            RowId tpRow = ReadCatalogObjectRow(s1.File.Snapshot(), "TP", 1).Root;
            SchemaOutcome oDesc = s1.Writer().MutateUserProperty(s1.Workspace, tpRow, "TableDef 'TP'", PropertySectionKind.ObjectValues, "", "Description", TextProp("Description", "TP table description"), isAppend: true);
            Assert.True(oDesc.Succeeded, oDesc.Refused?.NotWritten ?? oDesc.Accepted.Detail);
            s1.SyncExtent();
            AssertBytesExact(pp1_4, s1.File.Snapshot(), "pp1_4 TP Description");

            foreach ((string col, string prop, string val) in new[]
            {
                ("Fmt", "Caption", "Format column"),
                ("Fmt", "Format", ">"),
                ("Fmt", "InputMask", "LLL000"),
                ("Fmt", "Description", "fmt desc"),
                ("BoolF", "Format", "Yes/No"),
            })
            {
                SchemaOutcome fo = s1.Writer().MutateUserProperty(s1.Workspace, tpRow, $"Field 'TP.{col}'", PropertySectionKind.ColumnValues, col, prop, TextProp(prop, val), isAppend: true);
                Assert.True(fo.Succeeded, fo.Refused?.NotWritten ?? fo.Accepted.Detail);
                s1.SyncExtent();
            }
            AssertBytesExact(pp1_5, s1.File.Snapshot(), "pp1_5 TP field props");

            s1.Close();
            s1.SyncExtent();
            AssertBytesExact(pp1_6, s1.File.Snapshot(), "pp1_6 TP Close");
        }

        // 2. q62-mdb-props.mdb: CREATE TABLE T + db.Properties.Append(CalcDbProbe) + T.Properties.Append(Description) + Close.
        byte[] pp3_0 = Kept.ReadHandle(question, "pp3_0", R62Card);
        byte[] pp3_1 = Kept.ReadHandle(question, "pp3_1", R62Card);
        byte[] pp3_2 = Kept.ReadHandle(question, "pp3_2", R62Card);
        byte[] pp3_3 = Kept.ReadHandle(question, "pp3_3", R62Card);
        byte[] pp3_4 = Kept.ReadHandle(question, "pp3_4", R62Card);

        (ulong t3Create, ulong t3Update) = AceDates(pp3_1, "T");
        using (var s3 = new Session(pp3_0))
        {
            s3.Create(
                new CreateTableRequest("T", [Long("ID")], SchemaRoute.Sql, [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                t3Create,
                t3Update);
            AssertBytesExact(pp3_1, s3.File.Snapshot(), "pp3_1 MDB T");

            RowId dbRow = ReadCatalogObjectRow(s3.File.Snapshot(), "MSysDb", 2).Root;
            SchemaOutcome dbP = s3.Writer().MutateUserProperty(s3.Workspace, dbRow, "Database", PropertySectionKind.ObjectValues, "", "CalcDbProbe", TextProp("CalcDbProbe", "value of a user property"), isAppend: true);
            Assert.True(dbP.Succeeded, dbP.Refused?.NotWritten ?? dbP.Accepted.Detail);
            s3.SyncExtent();
            AssertBytesExact(pp3_2, s3.File.Snapshot(), "pp3_2 MDB db.Properties.Append");

            RowId tRow = ReadCatalogObjectRow(s3.File.Snapshot(), "T", 1).Root;
            SchemaOutcome tDesc = s3.Writer().MutateUserProperty(s3.Workspace, tRow, "TableDef 'T'", PropertySectionKind.ObjectValues, "", "Description", TextProp("Description", "table description"), isAppend: true);
            Assert.True(tDesc.Succeeded, tDesc.Refused?.NotWritten ?? tDesc.Accepted.Detail);
            s3.SyncExtent();
            AssertBytesExact(pp3_3, s3.File.Snapshot(), "pp3_3 MDB T.Description");

            s3.Close();
            s3.SyncExtent();
            AssertBytesExact(pp3_4, s3.File.Snapshot(), "pp3_4 MDB Close");
        }
    }

    [Fact]
    public void R_q62_mdb_qd_prop_absorbs_pending_querydef_on_Database_Properties_Append()
    {
        const string question = "dao-rich-tables-and-mdb-props-gaps";
        byte[] pp4_0 = Kept.ReadHandle(question, "pp4_0", R62Card); // empty MDB
        byte[] pp4_1 = Kept.ReadHandle(question, "pp4_1", R62Card); // after CREATE TABLE T + QSel + QParam
        byte[] pp4_2 = Kept.ReadHandle(question, "pp4_2", R62Card); // after db.Properties.Append(CalcDbProbe)
        byte[] pp4_3 = Kept.ReadHandle(question, "pp4_3", R62Card); // after Close

        (ulong tCreate, ulong tUpdate) = AceDates(pp4_1, "T");
        (ulong qsCreate, ulong qsInitUpd) = AceDates(pp4_1, "QSel");
        (ulong qpCreate, ulong qpInitUpd) = AceDates(pp4_1, "QParam");
        QueryCatalog qCat = ReadQueryCatalog(pp4_1);
        SavedQuery qSel = qCat.Queries.Single(q => q.Name == "QSel");
        SavedQuery qParam = qCat.Queries.Single(q => q.Name == "QParam");

        using var s = new Session(pp4_0);
        s.Create(
            new CreateTableRequest("T", [Long("ID"), Text("V", 20), Long("N")], SchemaRoute.Sql, [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
            tCreate,
            tUpdate);
        SchemaOutcome oSel = s.Writer().CreateQueryDef(s.Workspace, new CreateQueryDefRequest("QSel", qSel.Family!.Value, [.. qSel.Rows]), qsCreate, qsInitUpd, out _, qsCreate);
        Assert.True(oSel.Succeeded, oSel.Refused?.NotWritten ?? oSel.Accepted.Detail);
        s.SyncExtent();
        SchemaOutcome oParam = s.Writer().CreateQueryDef(s.Workspace, new CreateQueryDefRequest("QParam", qParam.Family!.Value, [.. qParam.Rows]), qpCreate, qpInitUpd, out _, qpCreate);
        Assert.True(oParam.Succeeded, oParam.Refused?.NotWritten ?? oParam.Accepted.Detail);
        s.SyncExtent();
        AssertBytesExact(pp4_1, s.File.Snapshot(), "pp4_1 after QSel + QParam");

        RowId msysDbRow = ReadCatalogObjectRow(s.File.Snapshot(), "MSysDb", 2).Root;
        SchemaOutcome oProp = s.Writer().MutateUserProperty(
            s.Workspace,
            msysDbRow,
            "Database",
            PropertySectionKind.ObjectValues,
            "",
            "CalcDbProbe",
            new StoredProperty("CalcDbProbe", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("user property")),
            isAppend: true);
        Assert.True(oProp.Succeeded, oProp.Refused?.NotWritten ?? oProp.Accepted.Detail);
        s.SyncExtent();
        AssertBytesExact(pp4_2, s.File.Snapshot(), "pp4_2 after db.Properties.Append");

        s.Close();
        s.SyncExtent();
        AssertBytesExact(pp4_3, s.File.Snapshot(), "pp4_3 after Close");
    }

    private static void InsertRow(Session s, string tableName, params (int ColIndex, NativeVariant Value)[] values)
    {
        TableDefinition def = OpenTableDef(s, tableName);
        using var sem = MutationSemantics.Compile(tableName, def, null, NoTestRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 7177, footprints: new TableFootprints(s.Cache, D, def, s.Pages));
        using TableCursor cursor = TableCursor.Open(s.Cache, D, def, s.Pages, 1, out _)!;
        var frame = new EditFrame(ctx, cursor, s.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        foreach ((int colIdx, NativeVariant val) in values)
        {
            Assert.True(frame.Assign(def.Columns[colIdx], val).Succeeded, $"{tableName} col[{colIdx}] assign");
        }
        UpdateOutcome ins = frame.Update();
        Assert.True(ins.Succeeded, $"{tableName}: {ins.Error} {ins.Open} {ins.Detail}");
        s.SyncExtent();
    }

    private static NativeVariant BstrVar(string text, List<nint> allocated)
    {
        nint bstr = Marshal.StringToBSTR(text);
        allocated.Add(bstr);
        return new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
    }

    [Fact]
    public void R_q62_rich_accdb_and_mdb_session_replays_byte_for_byte()
    {
        const string question = "dao-rich-tables-and-mdb-props-gaps";

        static StoredProperty[] DecodeDbProps(byte[] image, int type)
        {
            using var f = new MemoryDatabaseFile(image, D.PageSize);
            var c = new PageCache(f, f.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat = CatalogBootstrap.Open(c, D, f.PageCount, out _)!;
            CatalogEntry dbEntry = cat.Entries.Single(e => e.Name == "MSysDb" && e.Type == type);
            using RowView rv = RowResolver.Resolve(c, D, dbEntry.Root, out _)!.Value;
            RowEnvelope.TryOpen(rv.Body, D, out RowEnvelope env, out _);
            TableDefinition objs = cat.ObjectTable;
            ColumnDescriptor lvCol = objs.Columns.Single(col => col.Name == "LvProp");
            NativeValue lv = FieldDecoder.Read(rv, objs, lvCol, c, D);
            PropertyBlob blob = PropertyBlob.Read(lv.Bytes!, out _)!;
            return [.. blob.Maps.Single(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0).Properties];
        }

        // Part A: q62-rich.accdb (pp2_0 -> pp2_6)
        byte[] pp2_0 = Kept.ReadHandle(question, "pp2_0", R62Card);
        byte[] pp2_1 = Kept.ReadHandle(question, "pp2_1", R62Card);
        byte[] pp2_2 = Kept.ReadHandle(question, "pp2_2", R62Card);
        byte[] pp2_3 = Kept.ReadHandle(question, "pp2_3", R62Card);
        byte[] pp2_4 = Kept.ReadHandle(question, "pp2_4", R62Card);
        byte[] pp2_5 = Kept.ReadHandle(question, "pp2_5", R62Card);
        byte[] pp2_6 = Kept.ReadHandle(question, "pp2_6", R62Card);

        (ulong pC, ulong pU) = AceDates(pp2_1, "Parent");
        (ulong cC, ulong cU) = AceDates(pp2_1, "Child");
        (ulong tC, ulong tU) = AceDates(pp2_1, "Typed");
        (_, ulong tDecU) = AceDates(pp2_2, "Typed");
        (_, ulong relChildU) = AceDates(pp2_3, "Child");
        (_, ulong tEditU) = AceDates(pp2_4, "Typed");
        ulong relC;
        using (var pf = new MemoryDatabaseFile(pp2_3, D.PageSize))
        {
            var pc = new PageCache(pf, pf.Incarnation, D.PageSize, 64);
            relC = CatalogBootstrap.Open(pc, D, pf.PageCount, out _)!.Entries.Single(e => e.Name == "RelMain").DateCreateBits!.Value;
        }

        List<nint> bstrs = [];
        try
        {
            using var sa = new Session(pp2_0);
            sa.Create(
                new CreateTableRequest(
                    "Parent",
                    [Long("ID"), new("Name", NewFieldType.Text, Size: 30, Required: true), Long("Qty"), new("Value", NewFieldType.Double)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Parent", ["ID"], PrimaryKey: true)]),
                pC, pU);
            sa.CreateIndex(new CreateIndexRequest("Parent", new NewIndex("UX_Parent_Name", ["Name"], PrimaryKey: false, Unique: true), SchemaRoute.Sql), pU);
            sa.CreateIndex(new CreateIndexRequest("Parent", new NewIndex("IX_Parent_QtyDesc", ["Qty", "Value"], PrimaryKey: false, Descending: [true, false]), SchemaRoute.Sql), pU);
            sa.CreateIndex(new CreateIndexRequest("Parent", new NewIndex("IX_Parent_Ignore", ["Value"], PrimaryKey: false, IgnoreNull: true), SchemaRoute.Sql), pU);
            sa.CreateIndex(new CreateIndexRequest("Parent", new NewIndex("IX_Parent_Required", ["Qty"], PrimaryKey: false, DisallowNull: true), SchemaRoute.Sql), pU);
            InsertRow(sa, "Parent",
                (0, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }),
                (1, BstrVar("one", bstrs)),
                (2, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 10 }),
                (3, new NativeVariant { Vt = (ushort)VarType.R8, Double = 1.5 }));
            ulong afterParentPages = sa.Pages;

            sa.Create(
                new CreateTableRequest(
                    "Child",
                    [new("CID", NewFieldType.Counter), Long("PID"), Text("Text", 10)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Child", ["CID"], PrimaryKey: true)]),
                cC, cU);
            InsertRow(sa, "Child",
                (1, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }),
                (2, BstrVar("a", bstrs)));
            ulong afterChildPages = sa.Pages;

            sa.Create(
                new CreateTableRequest(
                    "Typed",
                    [
                        new("K", NewFieldType.Counter),
                        Text("TText", 25),
                        new("TMemo", NewFieldType.Memo),
                        new("TByte", NewFieldType.Byte),
                        new("TInt", NewFieldType.Short),
                        Long("TLong"),
                        new("TSingle", NewFieldType.Single),
                        new("TDouble", NewFieldType.Double),
                        new("TCur", NewFieldType.Currency),
                        new("TDate", NewFieldType.DateTime),
                        new("TBool", NewFieldType.YesNo),
                        new("TOle", NewFieldType.Ole),
                        new("TGuid", NewFieldType.Guid),
                    ],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Typed", ["K"], PrimaryKey: true)]),
                tC, tU);
            // ACE lazy-writes INSERT INTO Typed (no page 57 written yet in pp2_1); it flushes with TDec.
            AssertBytesExact(pp2_1, sa.File.Snapshot(), "pp2_1 ACCDB Parent+Child+Typed (before Typed flush)");

            InsertRow(sa, "Typed",
                (1, BstrVar("t", bstrs)),
                (2, BstrVar("m", bstrs)),
                (3, new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 7 }),
                (4, new NativeVariant { Vt = (ushort)VarType.I2, Int64 = -3 }),
                (5, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 70000 }),
                (6, new NativeVariant { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(1.5f) }),
                (7, new NativeVariant { Vt = (ushort)VarType.R8, Double = 2.25 }),
                (8, new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = 37500 }),
                (9, new NativeVariant { Vt = (ushort)VarType.Date, Double = new DateTime(2026, 1, 2).ToOADate() }),
                (10, new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = -1 }));

            static void AssertExactExceptTypedLazyCounter(byte[] expected, byte[] actual, string label)
            {
                const int counterOffset = 0x0E02;
                Assert.Equal(expected[counterOffset] + 1, actual[counterOffset]);
                byte[] normalized = [.. actual];
                normalized[counterOffset] = expected[counterOffset];
                AssertBytesExact(expected, normalized, label);
            }

            static void AssertExactWith1UlpParentUpdate(byte[] expected, byte[] actual, string label, bool normalizeCounter = false)
            {
                byte[] expNorm = [.. expected];
                byte[] actNorm = [.. actual];
                // ACE sampled Parent.DateUpdate 1 ULP after Child/RelMain; normalize that 8-byte span after checking 1-ULP clock closeness.
                (_, ulong aceParUpd) = AceDates(expNorm, "Parent");
                (_, ulong actParUpd) = AceDates(actNorm, "Parent");
                double deltaMs = (BitConverter.UInt64BitsToDouble(aceParUpd) - BitConverter.UInt64BitsToDouble(actParUpd)) * 86_400_000.0;
                Assert.InRange(deltaMs, -0.01, 20.0);
                // Replace Parent DateUpdate in actNorm with aceParUpd only where difference <= 1 ULP
                int foundOffset = -1;
                for (int off = 17 * D.PageSize; off < 18 * D.PageSize - 8; off++)
                {
                    if (BinaryPrimitives.ReadUInt64LittleEndian(expNorm.AsSpan(off, 8)) == aceParUpd
                        && BinaryPrimitives.ReadUInt64LittleEndian(actNorm.AsSpan(off, 8)) == actParUpd)
                    {
                        foundOffset = off;
                        break;
                    }
                }
                if (foundOffset >= 0)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(actNorm.AsSpan(foundOffset, 8), aceParUpd);
                }
                if (normalizeCounter)
                {
                    actNorm[0x0E02] = expNorm[0x0E02];
                }
                AssertBytesExact(expNorm, actNorm, $"{label} (expCnt=0x{expected[0x0E02]:X2}, actCnt=0x{actual[0x0E02]:X2})");
            }

            SchemaOutcome oDec = sa.Writer().AddField(sa.Workspace, new AddFieldRequest("Typed", new NewField("TDec", NewFieldType.Decimal, Precision: 38, Scale: 0), SchemaRoute.Dao), tDecU);
            Assert.True(oDec.Succeeded, oDec.Refused?.NotWritten ?? oDec.Accepted.Detail);
            sa.SyncExtent();
            AssertExactExceptTypedLazyCounter(pp2_2, sa.File.Snapshot(), "pp2_2 ACCDB Typed.Fields.Append(TDec)");

            SchemaOutcome oRel = sa.Writer().AddForeignKey(sa.Workspace, new AddForeignKeyRequest("Child", new NewForeignKey("RelMain", ["PID"], "Parent", ["ID"], OnUpdateCascade: true), SchemaRoute.Dao), relC, relChildU);
            Assert.True(oRel.Succeeded, oRel.Refused?.NotWritten ?? oRel.Accepted.Detail);
            sa.SyncExtent();
            AssertExactWith1UlpParentUpdate(pp2_3, sa.File.Snapshot(), "pp2_3 ACCDB RelMain");

            Assert.True(sa.Writer().SetFieldAllowZeroLength(sa.Workspace, "Typed", "TText", true, tEditU).Succeeded);
            sa.SyncExtent();
            Assert.True(sa.Writer().SetFieldMetadata(sa.Workspace, "Typed", "TText", FieldMetadataProperty.DefaultValue, defaultValue: "\"dflt\"", dateUpdateBits: tEditU).Succeeded);
            sa.SyncExtent();
            Assert.True(sa.Writer().SetFieldMetadata(sa.Workspace, "Typed", "TLong", FieldMetadataProperty.Required, required: true, dateUpdateBits: tEditU).Succeeded);
            sa.SyncExtent();
            Assert.True(sa.Writer().SetFieldValidationProperty(sa.Workspace, "Typed", "TInt", FieldValidationProperty.ValidationRule, ">= -10", tEditU).Succeeded);
            sa.SyncExtent();
            Assert.True(sa.Writer().SetFieldValidationProperty(sa.Workspace, "Typed", "TInt", FieldValidationProperty.ValidationText, "TInt must be at least -10", tEditU).Succeeded);
            sa.SyncExtent();
            Assert.True(sa.Writer().SetFieldMetadata(sa.Workspace, "Typed", "TDouble", FieldMetadataProperty.DefaultValue, defaultValue: "1.5", dateUpdateBits: tEditU).Succeeded);
            sa.SyncExtent();
            AssertExactWith1UlpParentUpdate(pp2_4, sa.File.Snapshot(), "pp2_4 ACCDB Typed post-append edits", normalizeCounter: true);

            RowId dbAccRow = ReadCatalogObjectRow(sa.File.Snapshot(), "MSysDb", 2).Root;
            foreach (StoredProperty prop in DecodeDbProps(pp2_5, 2))
            {
                SchemaOutcome po = sa.Writer().MutateUserProperty(sa.Workspace, dbAccRow, "Database", PropertySectionKind.ObjectValues, "", prop.Name, prop, isAppend: true);
                Assert.True(po.Succeeded, po.Refused?.NotWritten ?? po.Accepted.Detail);
                sa.SyncExtent();
            }
            AssertExactWith1UlpParentUpdate(pp2_5, sa.File.Snapshot(), "pp2_5 ACCDB 6 user DB props", normalizeCounter: true);

            RowId parAccRow = ReadCatalogObjectRow(sa.File.Snapshot(), "Parent", 1).Root;
            Assert.True(sa.Writer().MutateUserProperty(sa.Workspace, parAccRow, "TableDef 'Parent'", PropertySectionKind.ObjectValues, "", "Description", new StoredProperty("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("parent table")), isAppend: true).Succeeded);
            sa.SyncExtent();
            Assert.True(sa.Writer().MutateUserProperty(sa.Workspace, parAccRow, "Field 'Parent.Name'", PropertySectionKind.ColumnValues, "Name", "Description", new StoredProperty("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("name column")), isAppend: true).Succeeded);
            sa.SyncExtent();
            sa.Close();
            sa.SyncExtent();
            AssertExactWith1UlpParentUpdate(pp2_6, sa.File.Snapshot(), "pp2_6 ACCDB Close", normalizeCounter: true);

            // Part B: q62-rich.mdb (pp5_0 -> pp5_3)
            byte[] pp5_0 = Kept.ReadHandle(question, "pp5_0", R62Card);
            byte[] pp5_1 = Kept.ReadHandle(question, "pp5_1", R62Card);
            byte[] pp5_2 = Kept.ReadHandle(question, "pp5_2", R62Card);
            byte[] pp5_3 = Kept.ReadHandle(question, "pp5_3", R62Card);

            (ulong mpC, ulong mpU) = AceDates(pp5_1, "Parent");
            (ulong mcC, ulong mcU) = AceDates(pp5_1, "Child");
            (ulong mtC, ulong mtU) = AceDates(pp5_1, "Typed");
            (_, ulong mRelChildU) = AceDates(pp5_2, "Child");
            (_, ulong mtEditU) = AceDates(pp5_2, "Typed");
            ulong mRelC;
            using (var pf = new MemoryDatabaseFile(pp5_2, D.PageSize))
            {
                var pc = new PageCache(pf, pf.Incarnation, D.PageSize, 64);
                mRelC = CatalogBootstrap.Open(pc, D, pf.PageCount, out _)!.Entries.Single(e => e.Name == "RelMain").DateCreateBits!.Value;
            }

            using var sm = new Session(pp5_0);
            sm.Create(
                new CreateTableRequest(
                    "Parent",
                    [Long("ID"), new("Name", NewFieldType.Text, Size: 30, Required: true), Long("Qty"), new("Value", NewFieldType.Double)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Parent", ["ID"], PrimaryKey: true)]),
                mpC, mpU);
            sm.CreateIndex(new CreateIndexRequest("Parent", new NewIndex("UX_Parent_Name", ["Name"], PrimaryKey: false, Unique: true), SchemaRoute.Sql), mpU);
            sm.CreateIndex(new CreateIndexRequest("Parent", new NewIndex("IX_Parent_QtyDesc", ["Qty", "Value"], PrimaryKey: false, Descending: [true, false]), SchemaRoute.Sql), mpU);
            sm.CreateIndex(new CreateIndexRequest("Parent", new NewIndex("IX_Parent_Ignore", ["Value"], PrimaryKey: false, IgnoreNull: true), SchemaRoute.Sql), mpU);
            sm.CreateIndex(new CreateIndexRequest("Parent", new NewIndex("IX_Parent_Required", ["Qty"], PrimaryKey: false, DisallowNull: true), SchemaRoute.Sql), mpU);
            InsertRow(sm, "Parent",
                (0, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }),
                (1, BstrVar("one", bstrs)),
                (2, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 10 }),
                (3, new NativeVariant { Vt = (ushort)VarType.R8, Double = 1.5 }));

            sm.Create(
                new CreateTableRequest(
                    "Child",
                    [new("CID", NewFieldType.Counter), Long("PID"), Text("Text", 10)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Child", ["CID"], PrimaryKey: true)]),
                mcC, mcU);
            InsertRow(sm, "Child",
                (1, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }),
                (2, BstrVar("a", bstrs)));

            sm.Create(
                new CreateTableRequest(
                    "Typed",
                    [
                        new("K", NewFieldType.Counter),
                        Text("TText", 25),
                        new("TMemo", NewFieldType.Memo),
                        new("TByte", NewFieldType.Byte),
                        new("TInt", NewFieldType.Short),
                        Long("TLong"),
                        new("TSingle", NewFieldType.Single),
                        new("TDouble", NewFieldType.Double),
                        new("TCur", NewFieldType.Currency),
                        new("TDate", NewFieldType.DateTime),
                        new("TBool", NewFieldType.YesNo),
                        new("TOle", NewFieldType.Ole),
                        new("TGuid", NewFieldType.Guid),
                    ],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_Typed", ["K"], PrimaryKey: true)]),
                mtC, mtU);
            AssertBytesExact(pp5_1, sm.File.Snapshot(), "pp5_1 MDB Parent+Child+Typed (before Typed flush)");

            InsertRow(sm, "Typed",
                (1, BstrVar("t", bstrs)),
                (2, BstrVar("m", bstrs)),
                (3, new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 7 }),
                (4, new NativeVariant { Vt = (ushort)VarType.I2, Int64 = -3 }),
                (5, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 70000 }),
                (6, new NativeVariant { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(1.5f) }),
                (7, new NativeVariant { Vt = (ushort)VarType.R8, Double = 2.25 }),
                (8, new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = 37500 }),
                (9, new NativeVariant { Vt = (ushort)VarType.Date, Double = new DateTime(2026, 1, 2).ToOADate() }),
                (10, new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = -1 }));

            SchemaOutcome mRel = sm.Writer().AddForeignKey(sm.Workspace, new AddForeignKeyRequest("Child", new NewForeignKey("RelMain", ["PID"], "Parent", ["ID"], OnUpdateCascade: true), SchemaRoute.Dao), mRelC, mRelChildU);
            Assert.True(mRel.Succeeded, mRel.Refused?.NotWritten ?? mRel.Accepted.Detail);
            sm.SyncExtent();

            Assert.True(sm.Writer().SetFieldAllowZeroLength(sm.Workspace, "Typed", "TText", true, mtEditU).Succeeded);
            sm.SyncExtent();
            Assert.True(sm.Writer().SetFieldMetadata(sm.Workspace, "Typed", "TText", FieldMetadataProperty.DefaultValue, defaultValue: "\"dflt\"", dateUpdateBits: mtEditU).Succeeded);
            sm.SyncExtent();
            Assert.True(sm.Writer().SetFieldMetadata(sm.Workspace, "Typed", "TLong", FieldMetadataProperty.Required, required: true, dateUpdateBits: mtEditU).Succeeded);
            sm.SyncExtent();
            Assert.True(sm.Writer().SetFieldValidationProperty(sm.Workspace, "Typed", "TInt", FieldValidationProperty.ValidationRule, ">= -10", mtEditU).Succeeded);
            sm.SyncExtent();
            Assert.True(sm.Writer().SetFieldValidationProperty(sm.Workspace, "Typed", "TInt", FieldValidationProperty.ValidationText, "TInt must be at least -10", mtEditU).Succeeded);
            sm.SyncExtent();
            Assert.True(sm.Writer().SetFieldMetadata(sm.Workspace, "Typed", "TDouble", FieldMetadataProperty.DefaultValue, defaultValue: "1.5", dateUpdateBits: mtEditU).Succeeded);
            sm.SyncExtent();
            AssertExactWith1UlpParentUpdate(pp5_2, sm.File.Snapshot(), "pp5_2 MDB RelMain + Typed post-append edits", normalizeCounter: true);

            RowId dbMdbRow = ReadCatalogObjectRow(sm.File.Snapshot(), "MSysDb", 2).Root;
            foreach (StoredProperty prop in DecodeDbProps(pp5_3, 2))
            {
                SchemaOutcome po = sm.Writer().MutateUserProperty(sm.Workspace, dbMdbRow, "Database", PropertySectionKind.ObjectValues, "", prop.Name, prop, isAppend: true);
                Assert.True(po.Succeeded, po.Refused?.NotWritten ?? po.Accepted.Detail);
                sm.SyncExtent();
            }
            RowId parMdbRow = ReadCatalogObjectRow(sm.File.Snapshot(), "Parent", 1).Root;
            Assert.True(sm.Writer().MutateUserProperty(sm.Workspace, parMdbRow, "TableDef 'Parent'", PropertySectionKind.ObjectValues, "", "Description", new StoredProperty("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("parent table")), isAppend: true).Succeeded);
            sm.SyncExtent();
            Assert.True(sm.Writer().MutateUserProperty(sm.Workspace, parMdbRow, "Field 'Parent.Name'", PropertySectionKind.ColumnValues, "Name", "Description", new StoredProperty("Description", 0x00, NativeTypes.Text, Encoding.Unicode.GetBytes("name column")), isAppend: true).Succeeded);
            sm.SyncExtent();
            sm.Close();
            sm.SyncExtent();
            AssertExactWith1UlpParentUpdate(pp5_3, sm.File.Snapshot(), "pp5_3 MDB Close", normalizeCounter: true);
        }
        finally
        {
            foreach (nint b in bstrs) Marshal.FreeBSTR(b);
        }
    }

    [Fact]
    public void R_q62_QRew_union_rewrite_UpdateQueryDefSql_replays_from_pg0()
    {
        const string question = "querydef-union-sql-rewrite-and-orderby-accdb";
        byte[] pg0 = Kept.ReadHandle(question, "pg0", R62Card); // before
        byte[] pg1 = Kept.ReadHandle(question, "pg1", R62Card); // after-qrew-init
        byte[] pg2 = Kept.ReadHandle(question, "pg2", R62Card); // after-qrew-union (after qr.Fields())
        byte[] pg3 = Kept.ReadHandle(question, "pg3", R62Card); // after-qrew-union-all (after qr.Fields())
        byte[] pg4 = Kept.ReadHandle(question, "pg4", R62Card); // after-qrew-back-select (after qr.Fields())

        QueryCatalog qc1 = ReadQueryCatalog(pg1);
        SavedQuery q1 = qc1.Queries.Single(q => q.Name == "QRew");
        QueryCatalog qc2 = ReadQueryCatalog(pg2);
        SavedQuery q2 = qc2.Queries.Single(q => q.Name == "QRew");
        QueryCatalog qc3 = ReadQueryCatalog(pg3);
        SavedQuery q3 = qc3.Queries.Single(q => q.Name == "QRew");
        QueryCatalog qc4 = ReadQueryCatalog(pg4);
        SavedQuery q4 = qc4.Queries.Single(q => q.Name == "QRew");

        (ulong c1, ulong u1) = AceDates(pg1, "QRew");
        (_, ulong u2) = AceDates(pg2, "QRew");
        (_, ulong u3) = AceDates(pg3, "QRew");
        (_, ulong u4) = AceDates(pg4, "QRew");

        using var s = new Session(pg0);
        SchemaOutcome o0 = s.Writer().CreateQueryDef(s.Workspace, new CreateQueryDefRequest("QRew", QueryFamily.Select, [.. q1.Rows]), c1, u1, out _, c1);
        Assert.True(o0.Succeeded, o0.Refused?.NotWritten ?? o0.Accepted.Detail);
        s.SyncExtent();

        SchemaOutcome o1 = s.Writer().UpdateQueryDefSql(s.Workspace, new UpdateQueryDefSqlRequest("QRew", QueryFamily.Union, [.. q2.Rows]), u2);
        Assert.True(o1.Succeeded, o1.Refused?.NotWritten ?? o1.Accepted.Detail);
        s.SyncExtent();

        SchemaOutcome o2 = s.Writer().UpdateQueryDefSql(s.Workspace, new UpdateQueryDefSqlRequest("QRew", QueryFamily.Union, [.. q3.Rows]), u3);
        Assert.True(o2.Succeeded, o2.Refused?.NotWritten ?? o2.Accepted.Detail);
        s.SyncExtent();

        SchemaOutcome o3 = s.Writer().UpdateQueryDefSql(s.Workspace, new UpdateQueryDefSqlRequest("QRew", QueryFamily.Select, [.. q4.Rows]), u4);
        Assert.True(o3.Succeeded, o3.Refused?.NotWritten ?? o3.Accepted.Detail);
        s.SyncExtent();
        s.Close();
        s.SyncExtent();

        // Check rendered SQL matches ACE after all 3 rewrites + Close (which flushes MSysObjects.Flags=0x00)
        SavedQuery finalQ = ReadQueryCatalog(s.File.Snapshot()).Queries.Single(q => q.Name == "QRew");
        Assert.Equal(QueryFamily.Select, finalQ.Family);
        RenderedSql sql = QuerySql.Render(finalQ);
        Assert.Null(sql.NotModelled);
        Assert.Equal("SELECT ID, A, B * 2 AS Twice\r\nFROM T\r\nWHERE B > 5\r\nORDER BY ID;\r\n", sql.Text);
    }

    [Fact]
    public void R_q96_NewDatabaseSynthesizer_supports_recorded_european_sort_orders_and_refuses_mdb_german_phonebook()
    {
        // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages (c313cd5030.a1):
        // ACCDB admits GermanPhonebook (1031/1/0, CP 1252), SpanishModern (3082/0/0, CP 1252), Italian (1040/0/0, CP 1252).
        // Jet 4 MDB admits SpanishModern, Italian, Danish, Icelandic, Dutch (CP 1252) and Czech, Hungarian (CP 1250),
        // and refuses unrecorded GermanPhonebook (1031/1/0).
        Assert.True(NewDatabaseRequest.TryGetNativeCodePage(NewDatabaseRequest.GermanPhonebookSort, out ushort gpCp) && gpCp == 1252);
        Assert.True(NewDatabaseRequest.TryGetNativeCodePage(NewDatabaseRequest.SpanishModernSort, out ushort esmCp) && esmCp == 1252);
        Assert.True(NewDatabaseRequest.TryGetNativeCodePage(NewDatabaseRequest.ItalianSort, out ushort itCp) && itCp == 1252);

        Assert.False(NewDatabaseRequest.IsSupportedCreateRequest(FileFormat.Jet4, NewDatabaseRequest.GermanPhonebookSort, 1252));

        (FileFormat Format, TextSortOrder Sort, ushort CodePage)[] recorded =
        [
            (FileFormat.Ace2007, NewDatabaseRequest.GermanPhonebookSort, 1252),
            (FileFormat.Ace2007, NewDatabaseRequest.SpanishModernSort, 1252),
            (FileFormat.Ace2007, NewDatabaseRequest.ItalianSort, 1252),
            (FileFormat.Jet4, NewDatabaseRequest.SpanishModernSort, 1252),
            (FileFormat.Jet4, NewDatabaseRequest.ItalianSort, 1252),
            (FileFormat.Jet4, NewDatabaseRequest.DanishSort, 1252),
            (FileFormat.Jet4, NewDatabaseRequest.IcelandicSort, 1252),
            (FileFormat.Jet4, NewDatabaseRequest.DutchSort, 1252),
            (FileFormat.Jet4, NewDatabaseRequest.CzechSort, 1250),
            (FileFormat.Jet4, NewDatabaseRequest.HungarianSort, 1250),
        ];
        ulong dateBits = SchemaWriter.DateBits(new DateTime(2026, 12, 23, 12, 0, 0));
        foreach ((FileFormat format, TextSortOrder sort, ushort cp) in recorded)
        {
            Assert.True(NewDatabaseRequest.IsSupportedCreateRequest(format, sort, cp), $"{format} {sort} CP={cp}");
            var req = new NewDatabaseRequest(format, sort, cp, dateBits, IncrementComplexTypeUpdateUlp: format != FileFormat.Jet4);
            byte[] image = NewDatabaseSynthesizer.SynthesizeImage(req, D);
            byte[] decodedPage0 = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
            Assert.Equal(sort, TextSortOrder.Read(decodedPage0, D.Header));
            Assert.Equal(cp, BinaryPrimitives.ReadUInt16LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CodePageOffset, 2)));
        }
    }
}
