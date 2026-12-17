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
/// Expression-level tests for <c>CStr(U)</c> over a <c>GUID</c> column, replaying ACE 16's retained image from
/// <c>evidence/r-q79-ready-gate/guid-wrapper-and-sql-literal</c> (<c>a17424bd21.a1</c> calls 11 and 65).
/// </summary>
public sealed class Wave132GuidCStrTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void CStr_of_guid_column_strips_wrapper_while_non_cstr_and_non_query_guid_uses_stay_refused()
    {
        // evidence/r-q79-ready-gate/guid-wrapper-and-sql-literal (a17424bd21.a1 calls 11[0].1[1..2], 65[0..4].1[1..2]).
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q79-ready-gate",
            "guid-wrapper-and-sql-literal",
            "r-q79-ready-gate.guid-wrapper-and-sql-literal.a17424bd21.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(record.Capture);
        HandleEvent[] reads = [.. record.Capture.Events.OfType<HandleEvent>().Where(static e => e.Op == "read" && e.Bytes is { Length: > 0 })];
        Assert.True(reads.Length >= 2);
        byte[] aceAfterClose = Convert.FromHexString(reads[1].Bytes!);

        var image = new ImagePageSource(aceAfterClose, D.PageSize);
        var cache = new PageCache(image, 1, D.PageSize, 128);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, D, image.PageCount, out CatalogFailure? catFail)!;
        Assert.Null(catFail);
        CatalogEntry entry = catalog.LocalTables(D).First(e => string.Equals(e.Name, "G", StringComparison.OrdinalIgnoreCase));
        TableDefinition table = TableDefDecoder.Decode(
            TableDefSegmentView.Open((uint)entry.Id, p =>
            {
                using PagePin pin = cache.Pin(p).Pin!;
                return pin.Bytes.ToArray();
            }, D, 8, out _)!,
            (uint)entry.Id,
            D,
            out _)!;

        DatabaseHeader header = DatabaseHeader.Decode(aceAfterClose.AsSpan(0, D.PageSize), D);
        var exprCtx = new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(header.SortOrder), ExpressionUse.Query);
        var schema = new ExpressionSchema(table);

        using ExpressionSyntax idSyntax = ExpressionSyntax.Parse("ID");
        using ExpressionSyntax cstrSyntax = ExpressionSyntax.Parse("CStr(U)");
        using BoundExpression? idExpr = BoundExpression.Bind(idSyntax.Root!, schema, exprCtx, out ExpressionFailure? idFail);
        using BoundExpression? cstrExpr = BoundExpression.Bind(cstrSyntax.Root!, schema, exprCtx, out ExpressionFailure? cstrFail);
        Assert.Null(idFail);
        Assert.Null(cstrFail);

        using RowReader reader = RowReader.Open(cache, D, table, image.PageCount, out _)!;
        var row = new SingleRow(reader);
        var byId = new Dictionary<int, string>();
        for (RowId? root = reader.Scan.Next(null); root is not null; root = reader.Scan.Next(root))
        {
            reader.Position(root);
            Assert.True(idExpr!.Evaluate(row), idExpr.LastFailure?.ToString());
            Assert.True(cstrExpr!.Evaluate(row), cstrExpr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.Bstr, cstrExpr.Value.Vt);
            Assert.False(cstrExpr.ValueIsGuid);
            byId[(int)idExpr.Value.Int64] = new string(Bstrs.Chars(cstrExpr.Value.Pointer));
        }

        // Exact bare braced GUID strings recorded in a17424bd21.a1 calls 65[0..4].1[2].
        Assert.Equal(5, byId.Count);
        Assert.Equal("{22222222-3333-4444-5555-666666666666}", byId[1]);
        Assert.Equal("{33333333-4444-5555-6666-777777777777}", byId[2]);
        Assert.Equal("{00000000-0000-0000-0000-000000000000}", byId[10]);
        Assert.Equal("{00000000-0000-0000-0000-000000000000}", byId[11]);
        Assert.Equal("{00000000-0000-0000-0000-000000000000}", byId[12]);

        // Null-extended row (Null GUID) -> standard CStr(Null) error 94 (Invalid use of Null).
        var nullRow = new SingleRow(null);
        Assert.False(cstrExpr!.Evaluate(nullRow));
        Assert.Equal(AceError.InvalidUseOfNull, cstrExpr.LastFailure?.Number);

        // Unrecorded neighbours stay refused as NotModelled.FieldType:
        // - non-CStr function over GUID in Query
        using ExpressionSyntax lenSyntax = ExpressionSyntax.Parse("Len(U)");
        using BoundExpression? lenExpr = BoundExpression.Bind(lenSyntax.Root!, schema, exprCtx, out ExpressionFailure? lenFail);
        Assert.Null(lenExpr);
        Assert.Equal("NotModelled.FieldType", lenFail?.NotModelled);

        // - CStr(U) outside Query (e.g., ValidationRule)
        var vrCtx = new ExpressionContext(7177, TextCompareMode.Database, DatabaseCollation.For(header.SortOrder), ExpressionUse.ValidationRule);
        using BoundExpression? vrExpr = BoundExpression.Bind(cstrSyntax.Root!, schema, vrCtx, out ExpressionFailure? vrFail);
        Assert.Null(vrExpr);
        Assert.Equal("NotModelled.FieldType", vrFail?.NotModelled);
    }

    private sealed class SingleRow(IRecordCursor? cursor) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? cursor : null;

        public NativeVariant Slot(int slot) => default;
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, "evidence")) && File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
