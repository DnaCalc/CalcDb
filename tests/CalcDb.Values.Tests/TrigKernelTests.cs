using System.Buffers.Binary;

using CalcDb.Evidence;

namespace CalcDb.Values.Tests;

/// <summary>
/// Bit-exact 64-bit IEEE-754 verification of <see cref="TrigKernel"/> (<c>W-02/685w</c>, <c>R-EXPR-1</c>,
/// <c>BUG-SMP-067</c>) against all 19 retained ACE 16 bit-vectors in
/// <c>evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb/r-q85-ready-gate.sin-cos-tan-bit-exact-and-range-accdb.3a5e4a1b37.a1.json</c>.
/// </summary>
public sealed class TrigKernelTests
{
    private const string R85RelPath =
        "evidence/r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb/" +
        "r-q85-ready-gate.sin-cos-tan-bit-exact-and-range-accdb.3a5e4a1b37.a1.json";

    [Theory]
    [InlineData(0x0000_0000_0000_0000UL, 0x0000_0000_0000_0000UL, 0x3FF0_0000_0000_0000UL, 0x0000_0000_0000_0000UL)] // 0
    [InlineData(0x8000_0000_0000_0000UL, 0x8000_0000_0000_0000UL, 0x3FF0_0000_0000_0000UL, 0x8000_0000_0000_0000UL)] // -0.0 (-X * 0)
    [InlineData(0x3FE0_0000_0000_0000UL, 0x3FDE_AEE8_744B_05F0UL, 0x3FEC_1528_065B_7D50UL, 0x3FE1_7B4F_5BF3_474AUL)] // 0.5
    [InlineData(0x3FE9_21FB_5444_2D18UL, 0x3FE6_A09E_667F_3BCCUL, 0x3FE6_A09E_667F_3BCDUL, 0x3FEF_FFFF_FFFF_FFFFUL)] // pi/4
    [InlineData(0x3FF0_0000_0000_0000UL, 0x3FEA_ED54_8F09_0CEEUL, 0x3FE1_4A28_0FB5_068BUL, 0x3FF8_EB24_5CBE_E3A7UL)] // 1
    [InlineData(0xBFF0_0000_0000_0000UL, 0xBFEA_ED54_8F09_0CEEUL, 0x3FE1_4A28_0FB5_068BUL, 0xBFF8_EB24_5CBE_E3A7UL)] // -1
    [InlineData(0x3FF9_21FB_5444_2D18UL, 0x3FF0_0000_0000_0000UL, 0x3C91_A626_3314_5C07UL, 0x434D_0296_7C31_CDB5UL)] // pi/2
    [InlineData(0x4009_21FB_5444_2D18UL, 0x3CA1_A626_3314_5C07UL, 0xBFF0_0000_0000_0000UL, 0xBCA1_A626_3314_5C07UL)] // pi
    [InlineData(0x4024_0000_0000_0000UL, 0xBFE1_689E_F5F3_4F52UL, 0xBFEA_D9AC_890C_6B1FUL, 0x3FE4_BF5F_34BE_3782UL)] // 10
    [InlineData(0x4059_0000_0000_0000UL, 0xBFE0_3425_B78C_4DB8UL, 0x3FEB_981D_BF66_5FDFUL, 0xBFE2_CA74_D62B_5D38UL)] // 100
    [InlineData(0x411E_847E_0000_0000UL, 0x3FE4_174F_8746_3A89UL, 0xBFE8_E825_0205_5670UL, 0xBFE9_D011_923B_3B94UL)] // 499999.5
    [InlineData(0x411E_8480_0000_0000UL, 0x3FC6_C32C_3D5D_59F3UL, 0xBFEF_7D6D_81D1_C85DUL, 0xBFC7_218E_7465_B38BUL)] // 500000
    [InlineData(0x412E_8480_0000_0000UL, 0xBFD6_664B_2568_D867UL, 0x3FED_F9DF_9906_D32CUL, 0xBFD7_E976_8AB7_34C0UL)] // 1000000
    [InlineData(0x41CD_CD65_0000_0000UL, 0x3FE1_778C_AE83_C69BUL, 0x3FEA_CFF8_C736_4234UL, 0x3FE4_D8B2_49E3_DBA6UL)] // 1E9
    [InlineData(0x430C_6BF5_2634_0000UL, 0x3FEB_76F8_8136_CEBAUL, 0xBFE0_6C15_4609_D33EUL, 0xBFFA_C236_00A9_5BE5UL)] // 1E15
    [InlineData(0x43DF_FFFF_C3A5_A8ECUL, 0xBFCB_2606_954F_EB6FUL, 0x3FEF_459E_761D_0B00UL, 0xBFCB_C7D4_C789_4520UL)] // 9.223371E18
    [InlineData(0x43DF_FFFF_F808_B476UL, 0xBFEC_3692_852C_06F4UL, 0xBFDE_3350_F590_7BA1UL, 0x3FFD_E4F1_1478_6B0DUL)] // 9.2233719E18
    [InlineData(0x43DF_FFFF_FDDA_D22FUL, 0xBFE4_E91C_5272_8338UL, 0x3FE8_390D_D218_7AA7UL, 0xBFEB_9FCF_A312_6521UL)] // +9.223371999999999E18 (last ok)
    [InlineData(0xC3DF_FFFF_FDDA_D22FUL, 0x3FE4_E91C_5272_8338UL, 0x3FE8_390D_D218_7AA7UL, 0x3FEB_9FCF_A312_6521UL)] // -9.223371999999999E18 (last ok)
    public void Sin_Cos_Tan_match_all_19_ACE16_bit_vectors_exactly(
        ulong inputBits,
        ulong expectedSinBits,
        ulong expectedCosBits,
        ulong expectedTanBits)
    {
        double x = BitConverter.UInt64BitsToDouble(inputBits);
        Assert.Equal(expectedSinBits, BitConverter.DoubleToUInt64Bits(TrigKernel.Sin(x)));
        Assert.Equal(expectedCosBits, BitConverter.DoubleToUInt64Bits(TrigKernel.Cos(x)));
        Assert.Equal(expectedTanBits, BitConverter.DoubleToUInt64Bits(TrigKernel.Tan(x)));
    }

    [Fact]
    public void TrigKernel_matches_every_recorded_field_value_from_r85_evidence_record_directly()
    {
        string path = Path.Combine(RepoRoot(), R85RelPath);
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(path);
        var values = new Dictionary<string, ulong>(StringComparer.Ordinal);
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        for (int i = 0; i + 1 < events.Count; i++)
        {
            if (events[i] is InvokeEvent nameEv
                && nameEv.Member == "Name"
                && nameEv.Result?.Text is { } fieldName
                && events[i + 1] is InvokeEvent valEv
                && valEv.Member == "Value"
                && valEv.Result is { Vt: 5, Bits: { } hex })
            {
                values[fieldName] = BinaryPrimitives.ReadUInt64LittleEndian(Convert.FromHexString(hex));
            }
        }

        Assert.Equal(0x43DF_FFFF_FDDA_D22FUL, values["DLastOk"]);
        Assert.Equal(0x43DF_FFFF_FDDA_D230UL, values["DFirstErr"]);
        Assert.Equal(values["DFirstErr"], BitConverter.DoubleToUInt64Bits(TrigKernel.RangeCutoff));
        Assert.Equal(0x8000_0000_0000_0000UL, values["ExprNZ"]);

        (string Prefix, double Input)[] vectors =
        [
            ("0", 0.0),
            ("ExprNZ", BitConverter.UInt64BitsToDouble(0x8000_0000_0000_0000UL)),
            ("05", 0.5),
            ("X", 0.5),
            ("Pi4", 0.7853981633974483),
            ("1", 1.0),
            ("M1", -1.0),
            ("Pi2", 1.5707963267948966),
            ("Pi", 3.141592653589793),
            ("10", 10.0),
            ("100", 100.0),
            ("499k", 499999.5),
            ("500k", 500000.0),
            ("1M", 1000000.0),
            ("1E9", 1E9),
            ("1E15", 1E15),
            ("9223371", 9.223371E18),
            ("92233719", 9.2233719E18),
            ("LastOk", 9.223371999999999E18),
            ("NegLastOk", -9.223371999999999E18),
        ];

        foreach ((string suffix, double input) in vectors)
        {
            Assert.Equal(values["S" + suffix], BitConverter.DoubleToUInt64Bits(TrigKernel.Sin(input)));
            Assert.Equal(values["C" + suffix], BitConverter.DoubleToUInt64Bits(TrigKernel.Cos(input)));
            Assert.Equal(values["T" + suffix], BitConverter.DoubleToUInt64Bits(TrigKernel.Tan(input)));
        }
    }

    [Fact]
    public void TrigKernel_handles_small_intervals_and_non_finite_guards_safely()
    {
        // Small-angle intervals (< 2^-27 and < 2^-13)
        double tiny = BitConverter.UInt64BitsToDouble(0x3E30_0000_0000_0000UL); // 2^-28 < 2^-27
        Assert.Equal(BitConverter.DoubleToUInt64Bits(1.0), BitConverter.DoubleToUInt64Bits(TrigKernel.Cos(tiny)));
        Assert.Equal(BitConverter.DoubleToUInt64Bits(tiny), BitConverter.DoubleToUInt64Bits(TrigKernel.Sin(tiny)));

        double small = BitConverter.UInt64BitsToDouble(0x3F10_0000_0000_0000UL); // 2^-14 < 2^-13
        Assert.Equal(
            BitConverter.DoubleToUInt64Bits(1.0 - 0.5 * (small * small)),
            BitConverter.DoubleToUInt64Bits(TrigKernel.Cos(small)));

        // Non-finite inputs quieten to NaN without throwing or looping.
        Assert.True(double.IsNaN(TrigKernel.Sin(double.NaN)));
        Assert.True(double.IsNaN(TrigKernel.Cos(double.NaN)));
        Assert.True(double.IsNaN(TrigKernel.Tan(double.NaN)));
        Assert.True(double.IsNaN(TrigKernel.Sin(double.PositiveInfinity)));
        Assert.True(double.IsNaN(TrigKernel.Cos(double.PositiveInfinity)));
        Assert.True(double.IsNaN(TrigKernel.Tan(double.PositiveInfinity)));
        Assert.True(double.IsNaN(TrigKernel.Sin(double.NegativeInfinity)));
        Assert.True(double.IsNaN(TrigKernel.Cos(double.NegativeInfinity)));
        Assert.True(double.IsNaN(TrigKernel.Tan(double.NegativeInfinity)));
        Assert.Equal(0x7FF8_0000_0000_0000UL, BitConverter.DoubleToUInt64Bits(TrigKernel.Sin(double.PositiveInfinity)));
        Assert.Equal(0xFFF8_0000_0000_0000UL, BitConverter.DoubleToUInt64Bits(TrigKernel.Cos(double.NegativeInfinity)));
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "evidence")))
            {
                return dir.FullName;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing evidence/.");
    }
}
