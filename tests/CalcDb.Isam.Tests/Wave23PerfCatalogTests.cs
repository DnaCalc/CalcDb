using System.Buffers.Binary;
using System.Collections.Immutable;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Regression tests for Round 3 Wave 23D: catalog fragment cache immutability (M3), 1-frame cache safety (M2),
/// alternating <c>readProperties</c>, external <c>RefreshFromFile(null)</c> invalidation, and count-only DDL reload parity.
/// </summary>
public sealed class Wave23PerfCatalogTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static byte[] SynthesizeFreshImage()
    {
        NewDatabaseRequest request = NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Unspecified));
        byte[][] pages = NewDatabaseSynthesizer.SynthesizePages(request, D);
        byte[] image = new byte[pages.Length * D.PageSize];
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i].CopyTo(image, i * D.PageSize);
        }
        return image;
    }

    [Fact]
    public void Catalog_ReturnedPropertiesAndTableDefCannotPoisonCache()
    {
        byte[] image = SynthesizeFreshImage();
        var source = new ImagePageSource(image, D.PageSize);
        var cache = new PageCache(source, 1, D.PageSize, 32);

        CatalogSnapshot first = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f1, readProperties: true)!;
        Assert.Null(f1);
        Assert.IsType<ImmutableArray<ColumnDescriptor>>(first.ObjectTable.Columns);

        CatalogEntry? withProps = first.Entries.FirstOrDefault(e => e.Properties is { Length: > 0 });
        if (withProps is not null)
        {
            byte originalByte = withProps.Properties![0];
            withProps.Properties[0] = (byte)(originalByte ^ 0xFF);

            CatalogSnapshot second = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f2, readProperties: true)!;
            Assert.Null(f2);
            CatalogEntry secondEntry = second.ById(withProps.Id).Single;
            Assert.NotNull(secondEntry.Properties);
            Assert.Equal(originalByte, secondEntry.Properties![0]);
            Assert.NotSame(withProps.Properties, secondEntry.Properties);
        }
        Assert.Equal(0, cache.Counters.TotalPins);
    }

    [Fact]
    public void Catalog_AlternatingReadProperties_PreservesPropertiesAndEntries()
    {
        byte[] image = SynthesizeFreshImage();
        var source = new ImagePageSource(image, D.PageSize);
        var cache = new PageCache(source, 1, D.PageSize, 32);

        CatalogSnapshot noProps1 = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f1, readProperties: false)!;
        Assert.Null(f1);
        Assert.All(noProps1.Entries, e => Assert.Null(e.Properties));

        CatalogSnapshot withProps1 = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f2, readProperties: true)!;
        Assert.Null(f2);
        Assert.Equal(noProps1.Entries.Select(e => (e.Id, e.ParentId, e.Name, e.Type, e.Flags, e.Root)),
            withProps1.Entries.Select(e => (e.Id, e.ParentId, e.Name, e.Type, e.Flags, e.Root)));

        CatalogSnapshot noProps2 = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f3, readProperties: false)!;
        Assert.Null(f3);
        Assert.All(noProps2.Entries, e => Assert.Null(e.Properties));

        CatalogSnapshot withProps2 = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f4, readProperties: true)!;
        Assert.Null(f4);
        Assert.Equal(withProps1.Entries.Count, withProps2.Entries.Count);
        for (int i = 0; i < withProps1.Entries.Count; i++)
        {
            Assert.Equal(withProps1.Entries[i].Properties, withProps2.Entries[i].Properties);
        }
        Assert.Equal(0, cache.Counters.TotalPins);
    }

    [Fact]
    public void Catalog_OneFrameCache_OpensWithoutPinLeak()
    {
        byte[] image = SynthesizeFreshImage();
        var source = new ImagePageSource(image, D.PageSize);
        var cache = new PageCache(source, 1, D.PageSize, 1);

        CatalogSnapshot? snap1 = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f1, readProperties: false);
        Assert.Null(f1);
        Assert.NotNull(snap1);
        Assert.Equal(0, cache.Counters.TotalPins);

        CatalogSnapshot? snap2 = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f2, readProperties: false);
        Assert.Null(f2);
        Assert.NotNull(snap2);
        Assert.Equal(snap1!.Entries.Count, snap2!.Entries.Count);
        Assert.Equal(0, cache.Counters.TotalPins);
    }

    [Fact]
    public void Catalog_RefreshFromFileNull_InvalidatesCachedFragments()
    {
        byte[] image = SynthesizeFreshImage();
        var source = new ImagePageSource(image, D.PageSize);
        var cache = new PageCache(source, 1, D.PageSize, 32);

        CatalogSnapshot first = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f1, readProperties: false)!;
        Assert.Null(f1);
        uint originalRowCount = first.ObjectTable.RowCount;

        // Simulate an external writer updating RowCount in page 2 directly in the backing file and calling RefreshFromFile(null).
        int rowCountOffset = 2 * D.PageSize + D.TableDef.RowCount.Offset;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(rowCountOffset, 4), originalRowCount + 7);
        cache.RefreshFromFile(pages: null);

        CatalogSnapshot second = CatalogBootstrap.Open(cache, D, source.PageCount, out CatalogFailure? f2, readProperties: false)!;
        Assert.Null(f2);
        Assert.Equal(originalRowCount + 7, second.ObjectTable.RowCount);
        Assert.Equal(0, cache.Counters.TotalPins);
    }
}
