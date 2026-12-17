using System.Text;

namespace CalcDb.Format.Tests;

/// <summary>
/// Regression tests for compact <see cref="SortDescriptor"/> directories (W-04/weight-tables-per-sort-order,
/// II-14, RQ-PERF-01/02, perf-sort-descriptor-compact): 65,536 <see cref="ushort"/> entries (128 KB instead of
/// 256 KB per descriptor) with bit-exact <see cref="SortDescriptor.ContentHash"/> and explicit bounds validation.
/// </summary>
public sealed class Wave111SortDescriptorCompactTests
{
    private const string PinnedGeneralHash = "ae42cb01460e33fb59fe0dfe623da0193422932ad5ac5f1932e57d901c48daa7";
    private const string PinnedGeneralLegacyHash = "e3012db19c13580f9eeb9d1d13ba838d80d34035d35575e96778062cc78756de";
    private const string PinnedGeneral97Hash = "16f0869a1d3c74154590bad871cad2212906276f76b91688096d5a27e6b1e4bf";

    [Fact]
    public void Compact_directory_halves_footprint_and_preserves_exact_ContentHash()
    {
        (SortDescriptor Sort, string ExpectedHash, int ExpectedRecords)[] cases =
        [
            (SortDescriptors.General, PinnedGeneralHash, 56_357),
            (SortDescriptors.GeneralLegacy, PinnedGeneralLegacyHash, 35_888),
            (SortDescriptors.General97, PinnedGeneral97Hash, 141),
        ];

        foreach ((SortDescriptor sort, string expectedHash, int expectedRecords) in cases)
        {
            Assert.Equal(expectedRecords, sort.RecordCount);
            Assert.True(sort.RecordCount <= ushort.MaxValue);
            Assert.Equal(65_536, sort.Directory.Length);
            Assert.Equal(131_072, sort.Directory.Length * sizeof(ushort));
            Assert.Equal(expectedHash, sort.ContentHash);

            for (int c = 0; c < 65_536; c++)
            {
                ushort idx = sort.Directory[c];
                Assert.True(idx < sort.RecordCount, $"U+{c:X4} mapped to out-of-range record {idx} >= {sort.RecordCount}");
            }
        }
    }

    [Fact]
    public void Constructor_validates_directory_length_and_record_count_bounds()
    {
        SortSourceIdentity[] inputs = [new("TEST", "test.txt", 0, "0")];
        var validDir = new ushort[0x10000];
        var tooManyRecords = new TextRecord[ushort.MaxValue + 1];

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SortDescriptor(TextSortFamily.General, inputs, validDir, tooManyRecords, []));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new SortDescriptor(TextSortFamily.General, inputs, new ushort[1024], new TextRecord[1], []));

        var maxAllowed = new SortDescriptor(TextSortFamily.General, inputs, validDir, new TextRecord[ushort.MaxValue], []);
        Assert.Equal(ushort.MaxValue, maxAllowed.RecordCount);
    }

    [Fact]
    public void CompileGeneralFamily_builds_ushort_directory_directly_without_int_scratch_overhead()
    {
        byte[] genBase = SortDescriptors.LoadResourceBytes(SortDescriptors.GenBase);
        byte[] genExt = SortDescriptors.LoadResourceBytes(SortDescriptors.GenExt);
        SortSourceIdentity[] genInputs = [SortDescriptors.GenBase, SortDescriptors.GenExt];

        byte[] legBase = SortDescriptors.LoadResourceBytes(SortDescriptors.LegBase);
        byte[] legExt = SortDescriptors.LoadResourceBytes(SortDescriptors.LegExt);
        SortSourceIdentity[] legInputs = [SortDescriptors.LegBase, SortDescriptors.LegExt];

        _ = SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, genBase, genExt, genInputs);
        _ = SortTableCompiler.CompileGeneralFamily(TextSortFamily.GeneralLegacy, legBase, legExt, legInputs);

        long genAllocated = long.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            SortDescriptor compiled = SortTableCompiler.CompileGeneralFamily(TextSortFamily.General, genBase, genExt, genInputs);
            genAllocated = Math.Min(genAllocated, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(56_357, compiled.RecordCount);
        }

        long legAllocated = long.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            SortDescriptor compiled = SortTableCompiler.CompileGeneralFamily(TextSortFamily.GeneralLegacy, legBase, legExt, legInputs);
            legAllocated = Math.Min(legAllocated, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(35_888, compiled.RecordCount);
        }

        // Compact ushort[65536] saves 131,072 B per descriptor (~1.41 MB General, ~0.92 MB GeneralLegacy vs 1.54 MB / 1.05 MB).
        Assert.InRange(genAllocated, 1_000_000, 1_550_000);
        Assert.InRange(legAllocated, 700_000, 1_050_000);
    }

    [Fact]
    public void CompileGeneralFamily_maximum_reachable_unique_records_fits_within_ushort_capacity()
    {
        const int baseCount = 256;
        const int extCount = 0x10000 - baseCount - 0x800;
        var baseSb = new StringBuilder(baseCount * 10);
        int id = 0;
        for (int i = 0; i < baseCount; i++)
        {
            baseSb.Append('S').Append(id.ToString("X6")).Append('\n');
            id++;
        }
        var extSb = new StringBuilder(extCount * 10);
        for (int i = 0; i < extCount; i++)
        {
            extSb.Append('S').Append(id.ToString("X6")).Append('\n');
            id++;
        }
        // Plus General adds 1,280 distinct computed surrogate records (U+D800..U+D87F, U+DB80..U+DFFF = 1,280),
        // wait: base (256) + ext (63,232) + surrogates (1,280 + 1 ignored = 1,281) = 64,769 <= 65,535.
        // Confirm 64,769 distinct records still compiles cleanly, proving General's maximum reachable distinct count
        // fits comfortably within ushort.MaxValue (65,535).
        SortSourceIdentity[] inputs =
        [
            new("TEST-BASE", "base.txt", baseSb.Length, "0"),
            new("TEST-EXT", "ext.txt", extSb.Length, "0"),
        ];
        SortDescriptor maxSynthetic = SortTableCompiler.CompileGeneralFamily(
            TextSortFamily.General,
            Encoding.ASCII.GetBytes(baseSb.ToString()),
            Encoding.ASCII.GetBytes(extSb.ToString()),
            inputs);
        Assert.True(maxSynthetic.RecordCount <= ushort.MaxValue);
        Assert.Equal(64_769, maxSynthetic.RecordCount);
    }
}
