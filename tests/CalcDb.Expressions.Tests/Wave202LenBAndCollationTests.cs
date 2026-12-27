using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 202 Track 1 (R-EXPR-1 / R-SORT-3):
/// <list type="bullet">
/// <item><c>LenB</c> and <c>IsNull</c> on stored <c>LONGBINARY</c> (<c>NativeTypes.Ole</c>) columns in query
/// expressions, grounded in <c>evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb</c>
/// (<c>f242ae3412.a1</c> calls 11–13, 38–39, 66–67, 93–94, 122–123 ACCDB and 204–205 MDB), with strict refusals
/// for fixed <c>BINARY(n)</c> (<c>NativeTypes.Binary</c>), derived binary slots, byte literals (<c>0x...</c>),
/// <c>Len(LONGBINARY)</c>, and non-query contexts.</item>
/// <item><c>DatabaseCollation.For(new TextSortOrder(0x9999, 0, 0))</c> returning <c>null</c>,
/// <c>LocaleTextKeys.IsCatalogOnlyUnsupportedSentinel</c> / <c>IsCatalogSupported</c>, and
/// <c>FieldNameComparison</c> case-only ASCII <c>Undecided</c> boundary grounded in
/// <c>evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb</c> (<c>88d96758fb.a1</c>).</item>
/// </list>
/// </summary>
public sealed class Wave202LenBAndCollationTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const string WireDaoSha = "76ceb0c44e385678689da7e1bdb328c9c25230c28e1c18475ca13e7b01db85b7"; // r-wire-dao.accdb
    private static readonly TextCollation GeneralCollation = DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0))!;

    private sealed class SingleRow(IRecordCursor? cursor) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? cursor : null;

        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SlotBinarySchema : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && node.Text is { } name && name.Equals("SlotBin", StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, VarType.Array | VarType.UI1, StaticType.Value, AllowBareBinary: true)
                : null;
    }

    private static (TableDefinition Table, RowReader Reader, ExpressionContext Context) OpenWireTable()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        byte[] file = ArtifactStore.ForRepository(root).ReadAll(WireDaoSha);
        var image = new ImagePageSource(file, D.PageSize);
        var cache = new PageCache(image, 1, D.PageSize, 256);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, image.PageCount, out _)!;
        CatalogEntry entry = catalog.LocalTables(D).First(e => string.Equals(e.Name, "W", StringComparison.OrdinalIgnoreCase));
        TableDefinition table = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p =>
            {
                using PagePin pin = cache.Pin(p).Pin!;
                return pin.Bytes.ToArray();
            }, D, 8, out _)!,
            (uint)entry.Id,
            D,
            out _)!;
        RowReader reader = RowReader.Open(cache, D, table, image.PageCount, out _)!;
        DatabaseHeader header = DatabaseHeader.Decode(file.AsSpan(0, D.PageSize), D);
        var ctx = new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(header.SortOrder), ExpressionUse.Query);
        return (table, reader, ctx);
    }

    [Fact]
    public void LenB_and_IsNull_on_stored_longbinary_column_match_stored_byte_lengths_and_nulls()
    {
        (TableDefinition table, RowReader reader, ExpressionContext ctx) = OpenWireTable();
        using (reader)
        {
            var schema = new ExpressionSchema(table);
            using BoundExpression? lenB = BoundExpression.Compile("LenB(FOle)", schema, ctx, out ExpressionFailure? f1);
            using BoundExpression? isNull = BoundExpression.Compile("IsNull(FOle)", schema, ctx, out ExpressionFailure? f2);
            using ExpressionSyntax bareSyn = ExpressionSyntax.Parse("FOle");
            using BoundExpression? bare = BoundExpression.Bind(bareSyn.Root!, schema, ctx, allowBareBinary: true, out ExpressionFailure? f3);
            Assert.Null(f1);
            Assert.Null(f2);
            Assert.Null(f3);

            var row = new SingleRow(reader);
            int nullCount = 0;
            int nonNullCount = 0;
            for (RowId? root = reader.Scan.Next(null); root is not null; root = reader.Scan.Next(root))
            {
                reader.Position(root);
                Assert.True(bare!.Evaluate(row), bare.LastFailure?.ToString());
                Assert.True(lenB!.Evaluate(row), lenB.LastFailure?.ToString());
                Assert.True(isNull!.Evaluate(row), isNull.LastFailure?.ToString());
                Assert.Equal((ushort)VarType.I2, isNull.Value.Vt);

                if (bare.Value.Vt == (ushort)VarType.Null)
                {
                    nullCount++;
                    Assert.Equal((ushort)VarType.Null, lenB.Value.Vt);
                    Assert.Equal(-1, (short)isNull.Value.Int64);
                }
                else
                {
                    nonNullCount++;
                    int expectedBytes = SafeArrays.Shape(bare.Value.Pointer)[0].Count;
                    Assert.Equal((ushort)VarType.I4, lenB.Value.Vt);
                    Assert.Equal(expectedBytes, lenB.Value.Int64);
                    Assert.Equal(0, (short)isNull.Value.Int64);
                }
            }
            Assert.True(nullCount > 0, "Expected Null LONGBINARY rows in r-wire-dao.accdb");
            Assert.True(nonNullCount > 0, "Expected non-Null LONGBINARY rows in r-wire-dao.accdb");
        }
    }

    [Theory]
    [InlineData("Len(FOle)")]
    [InlineData("LenB(FBin)")]
    [InlineData("IsNull(FBin)")]
    public void Unrecorded_binary_types_and_functions_stay_refused_at_bind_time(string exprText)
    {
        (TableDefinition table, RowReader reader, ExpressionContext ctx) = OpenWireTable();
        using (reader)
        {
            var schema = new ExpressionSchema(table);
            using BoundExpression? expr = BoundExpression.Compile(exprText, schema, ctx, out ExpressionFailure? bindFail);
            Assert.Null(expr);
            Assert.Equal("NotModelled.FieldType", bindFail?.NotModelled);
        }
    }

    [Fact]
    public void LenB_refuses_derived_slot_binary_byte_literal_and_non_query_contexts()
    {
        // Derived/slot binary stays refused at bind time (NotModelled.FieldType).
        var queryCtx = new ExpressionContext(7177, TextCompareMode.Database, GeneralCollation, ExpressionUse.Query);
        using BoundExpression? slotLenB = BoundExpression.Compile("LenB(SlotBin)", new SlotBinarySchema(), queryCtx, out ExpressionFailure? slotFail1);
        Assert.Null(slotLenB);
        Assert.Equal("NotModelled.FieldType", slotFail1?.NotModelled);
        using BoundExpression? slotIsNull = BoundExpression.Compile("IsNull(SlotBin)", new SlotBinarySchema(), queryCtx, out ExpressionFailure? slotFail2);
        Assert.Null(slotIsNull);
        Assert.Equal("NotModelled.FieldType", slotFail2?.NotModelled);

        (TableDefinition table, RowReader reader, ExpressionContext ctx) = OpenWireTable();
        using (reader)
        {
            var schema = new ExpressionSchema(table);

            // Byte literal (0x0102) has ByteLiteralTag = true, StoredFieldTag = false -> refused.
            using BoundExpression? litExpr = BoundExpression.Compile("LenB(0x0102)", schema, ctx, out ExpressionFailure? litBindFail);
            if (litExpr is not null)
            {
                Assert.False(litExpr.Evaluate(new SingleRow(reader)));
                Assert.NotNull(litExpr.LastFailure?.NotModelled);
            }
            else
            {
                Assert.NotNull(litBindFail?.NotModelled);
            }

            // LenB(FOle) and IsNull(FOle) in non-Query expression contexts (e.g. ValidationRule) stay refused.
            var validationCtx = new ExpressionContext(7177, TextCompareMode.Database, GeneralCollation, ExpressionUse.ValidationRule);
            using BoundExpression? lenBVal = BoundExpression.Compile("LenB(FOle)", schema, validationCtx, out ExpressionFailure? valFail1);
            Assert.Null(lenBVal);
            Assert.Equal("NotModelled.FieldType", valFail1?.NotModelled);
            using BoundExpression? isNullVal = BoundExpression.Compile("IsNull(FOle)", schema, validationCtx, out ExpressionFailure? valFail2);
            Assert.Null(isNullVal);
            Assert.Equal("NotModelled.FieldType", valFail2?.NotModelled);
        }
    }

    [Fact]
    public void Lang9999_sentinel_is_catalog_only_and_case_only_ascii_clash_stays_undecided()
    {
        var lang9999 = new TextSortOrder(LocaleTextKeys.UnsupportedLang9999Id, 0, 0);
        Assert.True(LocaleTextKeys.IsCatalogOnlyUnsupportedSentinel(lang9999));
        Assert.False(LocaleTextKeys.IsSupported(lang9999));
        Assert.True(LocaleTextKeys.IsCatalogSupported(lang9999));
        Assert.Null(DatabaseCollation.For(lang9999));

        // Distinct ASCII names ("ID" vs "S") are None; exact duplicates ("ID" vs "ID") are Duplicate;
        // case-only ASCII clashes ("ID" vs "id") stay Undecided (unrecorded under LANGID=0x9999).
        Assert.Equal(FieldNameClash.None, FieldNameComparison.FieldNameClashOf(["ID"], "S", lang9999, out _));
        Assert.Equal(FieldNameClash.Duplicate, FieldNameComparison.FieldNameClashOf(["ID"], "ID", lang9999, out _));
        Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.FieldNameClashOf(["ID"], "id", lang9999, out _));

        // ASCII catalog key encodes identically to General Legacy / 0xFFFF sentinel.
        Span<byte> buf9999 = stackalloc byte[32];
        Span<byte> bufFfff = stackalloc byte[32];
        Assert.True(LocaleTextKeys.TryEncode(lang9999, "T9", ascending: true, buf9999, out int len9999, TextKeyExtent.IndexedPrefix));
        Assert.True(LocaleTextKeys.TryEncode(new TextSortOrder(LocaleTextKeys.InvalidId, 0, 0), "T9", ascending: true, bufFfff, out int lenFfff, TextKeyExtent.IndexedPrefix));
        Assert.Equal(lenFfff, len9999);
        Assert.Equal(bufFfff[..lenFfff].ToArray(), buf9999[..len9999].ToArray());

        // Non-ASCII stays refused under 0x9999.
        Assert.False(LocaleTextKeys.TryEncode(lang9999, "é", ascending: true, buf9999, out _, TextKeyExtent.IndexedPrefix));
        // Non-zero reserved/version stays refused.
        Assert.False(LocaleTextKeys.IsCatalogOnlyUnsupportedSentinel(new TextSortOrder(LocaleTextKeys.UnsupportedLang9999Id, 1, 0)));
        Assert.False(LocaleTextKeys.IsCatalogSupported(new TextSortOrder(LocaleTextKeys.UnsupportedLang9999Id, 0, 1)));
    }
}
