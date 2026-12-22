// The exponential, logarithm and arctangent kernels are adapted from AMD win-libm,
// commit 6121d02aef0c775947d5dc655d7fc4ccfe2144ab.
// https://github.com/amd/win-libm/tree/6121d02aef0c775947d5dc655d7fc4ccfe2144ab
//
// MIT License
//
// Copyright (c) 2002-2019 Advanced Micro Devices, Inc.
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this Software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

namespace CalcDb.Values;

/// <summary>
/// Bit-exact SSE2 unfused IEEE-754 exponential, natural logarithm, and arctangent kernels
/// (<c>Exp</c>, <c>Log</c>, <c>Atn</c>) matching ACE 16 / VBA x64 (<c>R-EXPR-1</c>, <c>EXPR-MATH</c>;
/// <c>evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb</c>,
/// <c>evidence/r-expr-1b/num-sqr-exp-log-trig</c>).
/// </summary>
/// <remarks>
/// ACE/VBA follows the exact unfused evaluation order in these kernels. Regrouping the polynomials or
/// combining multiply and add with <see cref="Math.FusedMultiplyAdd"/> changes rounding bits.
/// </remarks>
public static class MathKernel
{
    private const ulong QuietNaNBit = 0x0008_0000_0000_0000UL;
    private const ulong MantissaMask = (1UL << 52) - 1UL;
    private const ulong HalfBits = 0x3FE0_0000_0000_0000UL;

    private static readonly double FracPi2 = BitConverter.UInt64BitsToDouble(0x3FF9_21FB_5444_2D18UL);
    private static readonly double FracPi4 = BitConverter.UInt64BitsToDouble(0x3FE9_21FB_5444_2D18UL);

    private static readonly double AtanTailPi2 = BitConverter.UInt64BitsToDouble(0x3C91_A626_3314_5C06UL);
    private static readonly double AtanHead15 = BitConverter.UInt64BitsToDouble(0x3FEF_730B_D281_F69BUL);
    private static readonly double AtanTail15 = BitConverter.UInt64BitsToDouble(0x3C70_0788_7AF0_CBBCUL);
    private static readonly double AtanTailPi4 = BitConverter.UInt64BitsToDouble(0x3C81_A626_3314_5C06UL);
    private static readonly double AtanHead05 = BitConverter.UInt64BitsToDouble(0x3FDD_AC67_0561_BB4FUL);
    private static readonly double AtanTail05 = BitConverter.UInt64BitsToDouble(0x3C7A_2B7F_222F_65E0UL);

    private static readonly double ExpMaxArg = BitConverter.UInt64BitsToDouble(0x4086_2E42_FEFA_39EFUL);
    private static readonly double ExpZeroLimit = BitConverter.UInt64BitsToDouble(0xC087_4910_D52D_3051UL);
    private static readonly double ExpOneSubnormalLimit = BitConverter.UInt64BitsToDouble(0xC087_4046_DFEF_D9D0UL);
    private static readonly double ExpTinyArg = BitConverter.UInt64BitsToDouble(0x3E50_0000_0000_0000UL);
    private static readonly double InvLn2Times64 = BitConverter.UInt64BitsToDouble(0x4057_1547_652B_82FEUL);
    private static readonly double Ln2Over64Head = BitConverter.UInt64BitsToDouble(0x3F86_2E42_FEFA_0000UL);
    // The 27-bit low part reproduces VBA/ACE rounding at large arguments.
    private static readonly double Ln2Over64Tail = BitConverter.UInt64BitsToDouble(0x3D1C_F79A_BC00_0000UL);

    private static readonly double MinPositiveNormal = BitConverter.UInt64BitsToDouble(0x0010_0000_0000_0000UL);
    private static readonly double Ln2Lead = BitConverter.UInt64BitsToDouble(0x3FE6_2E42_E000_0000UL);
    private static readonly double Ln2Tail = BitConverter.UInt64BitsToDouble(0x3E6E_FA39_EF35_793CUL);

    private static readonly double LogCa1 = BitConverter.UInt64BitsToDouble(0x3FB5_5555_5555_54E6UL);
    private static readonly double LogCa2 = BitConverter.UInt64BitsToDouble(0x3F89_9999_99BA_C6D4UL);
    private static readonly double LogCa3 = BitConverter.UInt64BitsToDouble(0x3F62_4923_07F1_519FUL);
    private static readonly double LogCa4 = BitConverter.UInt64BitsToDouble(0x3F3C_8034_C85D_FFF0UL);

    // Rounded 2^(index/64) and the low part after clearing 28 bits from its head.
    private static readonly (ulong Rounded, ulong Tail)[] Exp2Split =
    [
        (0x3FF0_0000_0000_0000UL, 0x0000_0000_0000_0000UL),
        (0x3FF0_2C9A_3E77_8061UL, 0x3E6C_EF00_C1DC_DEF9UL),
        (0x3FF0_59B0_D315_8574UL, 0x3E48_AC2B_A1D7_3E2AUL),
        (0x3FF0_8745_1875_9BC8UL, 0x3E60_EB37_9011_86BEUL),
        (0x3FF0_B558_6CF9_890FUL, 0x3E69_F312_1EC5_3172UL),
        (0x3FF0_E3EC_32D3_D1A2UL, 0x3E46_9E8D_1010_3A17UL),
        (0x3FF1_1301_D012_5B51UL, 0x3DF2_5B50_A4EB_BF1AUL),
        (0x3FF1_429A_AEA9_2DE0UL, 0x3E6D_525B_BF66_8203UL),
        (0x3FF1_72B8_3C7D_517BUL, 0x3E68_FAA2_F5B9_BEF9UL),
        (0x3FF1_A35B_EB6F_CB75UL, 0x3E66_DF96_EA79_6D31UL),
        (0x3FF1_D487_3168_B9AAUL, 0x3E36_8B9A_A780_5B80UL),
        (0x3FF2_063B_8862_8CD6UL, 0x3E60_C519_AC77_1DD6UL),
        (0x3FF2_387A_6E75_6238UL, 0x3E6C_EAC4_70CD_83F5UL),
        (0x3FF2_6B45_65E2_7CDDUL, 0x3E57_89F3_7495_E99CUL),
        (0x3FF2_9E9D_F51F_DEE1UL, 0x3E54_7F7B_84B0_9745UL),
        (0x3FF2_D285_A6E4_030BUL, 0x3E5B_900C_2D00_2475UL),
        (0x3FF3_06FE_0A31_B715UL, 0x3E64_636E_2A5B_D1ABUL),
        (0x3FF3_3C08_B264_16FFUL, 0x3E43_20B7_FA64_E430UL),
        (0x3FF3_71A7_373A_A9CBUL, 0x3E5C_EAA7_2A9C_5154UL),
        (0x3FF3_A7DB_34E5_9FF7UL, 0x3E53_967F_DBA8_6F24UL),
        (0x3FF3_DEA6_4C12_3422UL, 0x3E68_2468_446B_6824UL),
        (0x3FF4_160A_21F7_2E2AUL, 0x3E3F_72E2_9F84_325BUL),
        (0x3FF4_4E08_6061_892DUL, 0x3E18_624B_40C4_DBD0UL),
        (0x3FF4_86A2_B5C1_3CD0UL, 0x3E57_04F3_404F_068EUL),
        (0x3FF4_BFDA_D536_2A27UL, 0x3E54_D8A8_9C75_0E5EUL),
        (0x3FF4_F9B2_769D_2CA7UL, 0x3E5A_74B2_9AB4_CF62UL),
        (0x3FF5_342B_569D_4F82UL, 0x3E5A_753E_077C_2A0FUL),
        (0x3FF5_6F47_36B5_27DAUL, 0x3E5A_D49F_699B_B2C0UL),
        (0x3FF5_AB07_DD48_5429UL, 0x3E6A_90A8_52B1_9260UL),
        (0x3FF5_E76F_15AD_2148UL, 0x3E56_B485_21BA_6F93UL),
        (0x3FF6_247E_B03A_5585UL, 0x3E0D_2AC2_58F8_7D03UL),
        (0x3FF6_6238_8255_2225UL, 0x3E42_A911_2489_3ECFUL),
        (0x3FF6_A09E_667F_3BCDUL, 0x3E59_FCEF_3242_2CBEUL),
        (0x3FF6_DFB2_3C65_1A2FUL, 0x3E68_CA34_5DE4_41C5UL),
        (0x3FF7_1F75_E8EC_5F74UL, 0x3E61_D8BE_E7BA_46E1UL),
        (0x3FF7_5FEB_5642_67C9UL, 0x3E59_099F_22FD_BA6AUL),
        (0x3FF7_A114_73EB_0187UL, 0x3E4F_580C_36BE_A881UL),
        (0x3FF7_E2F3_36CF_4E62UL, 0x3E5B_3D39_8841_740AUL),
        (0x3FF8_2589_994C_CE13UL, 0x3E62_999C_2515_9F11UL),
        (0x3FF8_68D9_9B44_92EDUL, 0x3E66_8925_D901_C83BUL),
        (0x3FF8_ACE5_422A_A0DBUL, 0x3E41_5506_DADD_3E2AUL),
        (0x3FF8_F1AE_9915_7736UL, 0x3E62_2AEE_6C57_304EUL),
        (0x3FF9_3737_B0CD_C5E5UL, 0x3E29_B8BC_9E8A_0387UL),
        (0x3FF9_7D82_9FDE_4E50UL, 0x3E6F_BC9C_9F17_3D24UL),
        (0x3FF9_C491_82A3_F090UL, 0x3E45_1F84_80E3_E235UL),
        (0x3FFA_0C66_7B5D_E565UL, 0x3E66_BBCA_C965_35B5UL),
        (0x3FFA_5503_B23E_255DUL, 0x3E41_F12A_E45A_1224UL),
        (0x3FFA_9E6B_5579_FDBFUL, 0x3E55_E7F6_FD0F_AC90UL),
        (0x3FFA_E89F_995A_D3ADUL, 0x3E62_B5A7_5ABD_0E69UL),
        (0x3FFB_33A2_B84F_15FBUL, 0x3E60_9E2B_F5ED_7FA1UL),
        (0x3FFB_7F76_F2FB_5E47UL, 0x3E47_DAF2_3755_3D84UL),
        (0x3FFB_CC1E_904B_C1D2UL, 0x3E12_F074_891E_E83DUL),
        (0x3FFC_199B_DD85_529CUL, 0x3E6B_0AA5_3844_4196UL),
        (0x3FFC_67F1_2E57_D14BUL, 0x3E6C_AFA2_9694_426FUL),
        (0x3FFC_B720_DCEF_9069UL, 0x3E69_DF20_D22A_0797UL),
        (0x3FFD_072D_4A07_897CUL, 0x3E64_0F12_F71A_1E45UL),
        (0x3FFD_5818_DCFB_A487UL, 0x3E69_F749_0E4B_B40BUL),
        (0x3FFD_A9E6_03DB_3285UL, 0x3E4E_D994_2B84_600DUL),
        (0x3FFD_FC97_337B_9B5FUL, 0x3E4B_DCDA_F5CB_4656UL),
        (0x3FFE_502E_E78B_3FF6UL, 0x3E5E_2CFF_D89C_F44CUL),
        (0x3FFE_A4AF_A2A4_90DAUL, 0x3E45_2486_CC2C_7B9DUL),
        (0x3FFE_FA1B_EE61_5A27UL, 0x3E6C_C2B4_4EEE_3FA4UL),
        (0x3FFF_5076_5B6E_4540UL, 0x3E66_DC8A_80CE_9F09UL),
        (0x3FFF_A7C1_819E_90D8UL, 0x3E39_E90D_82E9_0A7EUL),
    ];

    private static readonly double[] Reciprocal = BuildReciprocalTable();

    private static double[] BuildReciprocalTable()
    {
        var table = new double[257];
        for (int index = 0; index < table.Length; index++)
        {
            table[index] = 512.0 / (256 + index);
        }
        return table;
    }

    // Head and tail bits for log(1 + index / 256), from amd/win-libm/log_256_lead_tail_table.asm.
    private static readonly (ulong Lead, ulong Tail)[] LogSplit =
    [
        (0x0000_0000_0000_0000UL, 0x0000_0000_0000_0000UL),
        (0x3F6F_F00A_A000_0000UL, 0x3DB5_885E_0250_435AUL),
        (0x3F7F_E02A_6000_0000UL, 0x3DE6_20CF_11F8_6ED2UL),
        (0x3F87_DC47_5000_0000UL, 0x3DFF_0214_EDBA_4A25UL),
        (0x3F8F_C0A8_B000_0000UL, 0x3DBF_807C_79F3_DB4EUL),
        (0x3F93_CEA4_4000_0000UL, 0x3DEA_352B_A779_A52BUL),
        (0x3F97_B91B_0000_0000UL, 0x3DFF_56C4_6AA4_9FD5UL),
        (0x3F9B_9FC0_2000_0000UL, 0x3DFE_BE46_5FEF_5196UL),
        (0x3F9F_829B_0000_0000UL, 0x3E0C_F066_0099_F1F8UL),
        (0x3FA1_B0D9_8000_0000UL, 0x3E12_47B2_FF85_945DUL),
        (0x3FA3_9E87_B000_0000UL, 0x3E13_FD7A_BF52_02B6UL),
        (0x3FA5_8A5B_A000_0000UL, 0x3E1F_91C9_A918_D51EUL),
        (0x3FA7_7458_F000_0000UL, 0x3E08_CB73_F118_D3CAUL),
        (0x3FA9_5C83_0000_0000UL, 0x3E1D_91C7_D6FA_D074UL),
        (0x3FAB_42DD_7000_0000UL, 0x3DE1_971B_EC28_D14CUL),
        (0x3FAD_276B_8000_0000UL, 0x3E15_B616_A423_C78AUL),
        (0x3FAF_0A30_C000_0000UL, 0x3DA1_62A6_617C_C971UL),
        (0x3FB0_7598_3000_0000UL, 0x3E16_6391_C4C0_6D29UL),
        (0x3FB1_6536_E000_0000UL, 0x3E2D_46F5_C1D0_C4B8UL),
        (0x3FB2_53F6_2000_0000UL, 0x3E2E_1428_2DF1_F6D3UL),
        (0x3FB3_41D7_9000_0000UL, 0x3E18_6F47_424A_660DUL),
        (0x3FB4_2EDC_B000_0000UL, 0x3E2D_4C8D_E077_753EUL),
        (0x3FB5_1B07_3000_0000UL, 0x3E2E_0C30_7ED2_4F1CUL),
        (0x3FB6_0658_A000_0000UL, 0x3E22_6EA1_8763_BDD3UL),
        (0x3FB6_F0D2_8000_0000UL, 0x3E25_CAD6_9737_C933UL),
        (0x3FB7_DA76_6000_0000UL, 0x3E2A_F625_9908_8901UL),
        (0x3FB8_C345_D000_0000UL, 0x3E18_C66C_83D6_B2D0UL),
        (0x3FB9_AB42_4000_0000UL, 0x3E18_80CE_B36F_B30FUL),
        (0x3FBA_926D_3000_0000UL, 0x3E24_95AA_C6CA_17A4UL),
        (0x3FBB_78C8_2000_0000UL, 0x3E27_61DB_4210_878CUL),
        (0x3FBC_5E54_8000_0000UL, 0x3E2E_B78E_862B_AC2FUL),
        (0x3FBD_4313_D000_0000UL, 0x3E19_B2CD_7579_0DD9UL),
        (0x3FBE_2707_6000_0000UL, 0x3E2C_55E5_CBD3_D50FUL),
        (0x3FBF_0A30_C000_0000UL, 0x3DB1_62A6_617C_C971UL),
        (0x3FBF_EC91_3000_0000UL, 0x3DFD_BEAB_AAA2_E519UL),
        (0x3FC0_6715_1000_0000UL, 0x3E16_52CB_7150_C647UL),
        (0x3FC0_D77E_7000_0000UL, 0x3E39_A11C_B2CD_2EE2UL),
        (0x3FC1_4785_8000_0000UL, 0x3E21_9D0A_B1A2_8813UL),
        (0x3FC1_B72A_D000_0000UL, 0x3E24_BD9E_80A4_1811UL),
        (0x3FC2_266F_1000_0000UL, 0x3E32_14B5_96FA_A3DFUL),
        (0x3FC2_9552_F000_0000UL, 0x3E30_3FEA_4698_0BB8UL),
        (0x3FC3_03D7_1000_0000UL, 0x3E31_C8FF_A5FD_28C7UL),
        (0x3FC3_71FC_2000_0000UL, 0x3DCE_8F74_3BCD_96C5UL),
        (0x3FC3_DFC2_B000_0000UL, 0x3DFD_98C5_3953_15C6UL),
        (0x3FC4_4D2B_6000_0000UL, 0x3E39_96FA_3CCF_A7B2UL),
        (0x3FC4_BA36_F000_0000UL, 0x3E1C_D2AF_2AD1_3037UL),
        (0x3FC5_26E5_E000_0000UL, 0x3E1D_0DA1_BD17_200EUL),
        (0x3FC5_9338_D000_0000UL, 0x3E33_3041_0BA6_8B75UL),
        (0x3FC5_FF30_7000_0000UL, 0x3DF4_F27A_790E_7C41UL),
        (0x3FC6_6ACD_4000_0000UL, 0x3E13_956A_86F6_FF1BUL),
        (0x3FC6_D60F_E000_0000UL, 0x3E2C_6748_7235_51D9UL),
        (0x3FC7_40F8_F000_0000UL, 0x3E25_00DE_9326_CDFCUL),
        (0x3FC7_AB89_0000_0000UL, 0x3E10_86C8_48DF_1B59UL),
        (0x3FC8_15C0_A000_0000UL, 0x3E04_357E_AD68_36FFUL),
        (0x3FC8_7FA0_6000_0000UL, 0x3E24_8324_4240_8024UL),
        (0x3FC8_E928_D000_0000UL, 0x3E3D_10DA_8154_B13DUL),
        (0x3FC9_525A_9000_0000UL, 0x3E39_E8AD_68EC_8260UL),
        (0x3FC9_BB36_2000_0000UL, 0x3E3C_FBF7_06AB_AF18UL),
        (0x3FCA_23BC_1000_0000UL, 0x3E3F_C56A_C632_6E23UL),
        (0x3FCA_8BEC_F000_0000UL, 0x3E39_105E_3185_CF21UL),
        (0x3FCA_F3C9_4000_0000UL, 0x3E3D_017F_E5B1_9CC0UL),
        (0x3FCB_5B51_9000_0000UL, 0x3E3D_1F6B_48DD_13FEUL),
        (0x3FCB_C286_7000_0000UL, 0x3E20_B633_58A7_E73AUL),
        (0x3FCC_2968_5000_0000UL, 0x3E26_3063_028C_211CUL),
        (0x3FCC_8FF7_C000_0000UL, 0x3E2E_6A68_86B0_9760UL),
        (0x3FCC_F635_4000_0000UL, 0x3E3C_138B_B891_CD03UL),
        (0x3FCD_5C21_6000_0000UL, 0x3E36_9F77_22B7_221AUL),
        (0x3FCD_C1BC_A000_0000UL, 0x3DF5_7D8F_AC1A_628CUL),
        (0x3FCE_2707_6000_0000UL, 0x3E3C_55E5_CBD3_D50FUL),
        (0x3FCE_8C02_5000_0000UL, 0x3E15_52D2_FF48_FE2EUL),
        (0x3FCE_F0AD_C000_0000UL, 0x3E37_B8B2_6CA4_31BCUL),
        (0x3FCF_550A_5000_0000UL, 0x3E29_2DEC_DC1C_5F6DUL),
        (0x3FCF_B918_6000_0000UL, 0x3E3A_BC7C_551A_AA8CUL),
        (0x3FD0_0E6C_4000_0000UL, 0x3E36_B540_731A_354BUL),
        (0x3FD0_4025_9000_0000UL, 0x3E32_D341_036B_89EFUL),
        (0x3FD0_71B8_5000_0000UL, 0x3E4F_9AB2_1A3A_2E0FUL),
        (0x3FD0_A324_E000_0000UL, 0x3E23_9C87_1AFB_9FBDUL),
        (0x3FD0_D46B_5000_0000UL, 0x3E3E_6ADD_2C81_F640UL),
        (0x3FD1_058B_F000_0000UL, 0x3E43_5C95_AA31_3F41UL),
        (0x3FD1_3687_0000_0000UL, 0x3E24_9D45_82F6_CC53UL),
        (0x3FD1_675C_A000_0000UL, 0x3E47_574C_1C07_398FUL),
        (0x3FD1_980D_2000_0000UL, 0x3E4B_A846_DECE_9E8DUL),
        (0x3FD1_C898_C000_0000UL, 0x3E16_999F_AFBC_68E7UL),
        (0x3FD1_F8FF_9000_0000UL, 0x3E4C_9145_E51B_0103UL),
        (0x3FD2_2941_F000_0000UL, 0x3E47_9EF2_CB44_850AUL),
        (0x3FD2_5960_1000_0000UL, 0x3E0B_EEC7_3DE1_1275UL),
        (0x3FD2_895A_1000_0000UL, 0x3E2E_F435_1AF5_A498UL),
        (0x3FD2_B930_3000_0000UL, 0x3E45_713A_493B_4A50UL),
        (0x3FD2_E8E2_B000_0000UL, 0x3E45_C23A_6138_5992UL),
        (0x3FD3_1871_C000_0000UL, 0x3E42_A883_09F5_7299UL),
        (0x3FD3_47DD_9000_0000UL, 0x3E45_30FA_A9AC_8ACEUL),
        (0x3FD3_7726_6000_0000UL, 0x3E25_FEC2_D792_A758UL),
        (0x3FD3_A64C_5000_0000UL, 0x3E35_A517_A71C_BCD7UL),
        (0x3FD3_D54F_A000_0000UL, 0x3E37_07DC_3E1C_D9A3UL),
        (0x3FD4_0430_8000_0000UL, 0x3E3A_1A9F_8EF4_3049UL),
        (0x3FD4_32EF_2000_0000UL, 0x3E44_09D0_276B_3674UL),
        (0x3FD4_618B_C000_0000UL, 0x3E20_E2F6_13E8_5BD9UL),
        (0x3FD4_9006_8000_0000UL, 0x3DF0_0274_3300_1E5FUL),
        (0x3FD4_BE5F_9000_0000UL, 0x3E35_DDE2_836D_3265UL),
        (0x3FD4_EC97_3000_0000UL, 0x3E23_0013_4D7A_AF04UL),
        (0x3FD5_1AAD_8000_0000UL, 0x3E3C_B7E0_B427_24F5UL),
        (0x3FD5_48A2_C000_0000UL, 0x3E2D_6E93_167E_6308UL),
        (0x3FD5_7677_1000_0000UL, 0x3E3D_1569_B152_6ADBUL),
        (0x3FD5_A42A_B000_0000UL, 0x3E0E_99FC_338A_1A41UL),
        (0x3FD5_D1BD_B000_0000UL, 0x3E4E_B013_94A1_1B1CUL),
        (0x3FD5_FF30_7000_0000UL, 0x3E04_F27A_790E_7C41UL),
        (0x3FD6_2C82_F000_0000UL, 0x3E25_CE3C_A97B_7AF9UL),
        (0x3FD6_59B5_7000_0000UL, 0x3E28_1F0F_940E_D857UL),
        (0x3FD6_86C8_1000_0000UL, 0x3E4D_3629_5D88_857CUL),
        (0x3FD6_B3BB_2000_0000UL, 0x3E21_ACA1_EC4A_F526UL),
        (0x3FD6_E08E_A000_0000UL, 0x3E44_5743_C718_2726UL),
        (0x3FD7_0D42_E000_0000UL, 0x3E23_C491_AEAD_337EUL),
        (0x3FD7_39D7_F000_0000UL, 0x3E3A_EF40_1A73_8931UL),
        (0x3FD7_664E_1000_0000UL, 0x3E21_CEDE_7609_2A29UL),
        (0x3FD7_92A5_5000_0000UL, 0x3E4F_BA8F_44F8_2BB4UL),
        (0x3FD7_BEDE_0000_0000UL, 0x3E44_6F5F_7F3C_3E1AUL),
        (0x3FD7_EAF8_3000_0000UL, 0x3E47_055F_86C9_674BUL),
        (0x3FD8_16F4_1000_0000UL, 0x3E4B_41A9_2B6B_6E1AUL),
        (0x3FD8_42D1_D000_0000UL, 0x3E44_3D16_2E92_7628UL),
        (0x3FD8_6E91_9000_0000UL, 0x3E44_6617_4013_F9B1UL),
        (0x3FD8_9A33_8000_0000UL, 0x3E3B_0509_6AD6_9C62UL),
        (0x3FD8_C5B7_C000_0000UL, 0x3E40_B169_150F_AA58UL),
        (0x3FD8_F11E_8000_0000UL, 0x3E3C_D98B_1DF8_5DA7UL),
        (0x3FD9_1C67_E000_0000UL, 0x3E46_8B50_7B0F_8FA8UL),
        (0x3FD9_4794_1000_0000UL, 0x3E48_422D_F574_99BAUL),
        (0x3FD9_72A3_4000_0000UL, 0x3E11_3515_8697_0274UL),
        (0x3FD9_9D95_8000_0000UL, 0x3E11_7E08_ACBA_92EEUL),
        (0x3FD9_C86B_0000_0000UL, 0x3E26_E043_14DD_0229UL),
        (0x3FD9_F323_E000_0000UL, 0x3E49_7F30_97E5_6D1AUL),
        (0x3FDA_1DC0_6000_0000UL, 0x3E33_56E6_5590_1286UL),
        (0x3FDA_4840_9000_0000UL, 0x3E0C_B761_457F_94D6UL),
        (0x3FDA_72A4_9000_0000UL, 0x3E39_AF67_A85A_9DACUL),
        (0x3FDA_9CEC_9000_0000UL, 0x3E45_3410_931A_909FUL),
        (0x3FDA_C718_C000_0000UL, 0x3E22_C587_2060_58F5UL),
        (0x3FDA_F129_3000_0000UL, 0x3E22_3BC3_5889_9C22UL),
        (0x3FDB_1B1E_0000_0000UL, 0x3E4D_7BF8_B6D2_23CBUL),
        (0x3FDB_44F7_7000_0000UL, 0x3E47_991E_C519_7DDBUL),
        (0x3FDB_6EB5_9000_0000UL, 0x3E4A_79E6_BB3A_9219UL),
        (0x3FDB_9858_9000_0000UL, 0x3E3A_4C43_ED66_3EC5UL),
        (0x3FDB_C1E0_8000_0000UL, 0x3E46_1B5A_1484_F438UL),
        (0x3FDB_EB4D_9000_0000UL, 0x3E4B_4E36_F7EF_0C3AUL),
        (0x3FDC_149F_F000_0000UL, 0x3E11_5F02_6ACD_0D1BUL),
        (0x3FDC_3DD7_A000_0000UL, 0x3E3F_36B5_35CE_CF05UL),
        (0x3FDC_66F4_E000_0000UL, 0x3E2F_FB7F_BF3E_B5C6UL),
        (0x3FDC_8FF7_C000_0000UL, 0x3E3E_6A68_86B0_9760UL),
        (0x3FDC_B8E0_7000_0000UL, 0x3E31_35EB_27F5_BBC3UL),
        (0x3FDC_E1AF_0000_0000UL, 0x3E47_0BE7_D6F6_FA57UL),
        (0x3FDD_0A63_A000_0000UL, 0x3E4C_E43C_C84A_B338UL),
        (0x3FDD_32FE_7000_0000UL, 0x3E4C_01D7_AAC3_BD91UL),
        (0x3FDD_5B7F_9000_0000UL, 0x3E45_C58D_0796_1060UL),
        (0x3FDD_83E7_2000_0000UL, 0x3E36_28BC_F941_456EUL),
        (0x3FDD_AC35_3000_0000UL, 0x3E4C_58B2_A846_1CD2UL),
        (0x3FDD_D46A_0000_0000UL, 0x3E33_0712_82FB_989AUL),
        (0x3FDD_FC85_9000_0000UL, 0x3E42_0DAB_6A80_F09CUL),
        (0x3FDE_2488_1000_0000UL, 0x3E44_F8D8_4C39_7B1EUL),
        (0x3FDE_4C71_A000_0000UL, 0x3E40_D0EE_0859_9E48UL),
        (0x3FDE_7442_6000_0000UL, 0x3E1D_6878_7E37_DA36UL),
        (0x3FDE_9BFA_6000_0000UL, 0x3E36_6187_D591_BAFCUL),
        (0x3FDE_C399_D000_0000UL, 0x3E22_3466_00BA_E772UL),
        (0x3FDE_EB20_C000_0000UL, 0x3E39_0377_D0D6_1B8EUL),
        (0x3FDF_128F_5000_0000UL, 0x3E4F_5E0D_D966_B907UL),
        (0x3FDF_39E5_B000_0000UL, 0x3E49_023C_B79A_00E2UL),
        (0x3FDF_6123_F000_0000UL, 0x3E44_E051_58C2_8AD8UL),
        (0x3FDF_884A_3000_0000UL, 0x3E3B_FA7B_08B1_8AE4UL),
        (0x3FDF_AF58_8000_0000UL, 0x3E4E_F1E6_3DB3_5F67UL),
        (0x3FDF_D64F_2000_0000UL, 0x3E0E_C2AE_3949_3D4FUL),
        (0x3FDF_FD2E_0000_0000UL, 0x3E40_AFE9_30AB_2FA0UL),
        (0x3FE0_11FA_B000_0000UL, 0x3E22_5FF8_A181_0DD4UL),
        (0x3FE0_2552_A000_0000UL, 0x3E46_9743_FB1A_71A5UL),
        (0x3FE0_389E_E000_0000UL, 0x3E5F_9CC6_7678_5571UL),
        (0x3FE0_4BDF_9000_0000UL, 0x3E5B_524D_A4CB_F982UL),
        (0x3FE0_5F14_B000_0000UL, 0x3E5A_4C8B_3815_35B8UL),
        (0x3FE0_723E_5000_0000UL, 0x3E58_39BE_809C_AF2CUL),
        (0x3FE0_855C_8000_0000UL, 0x3E50_968A_1CB8_2C13UL),
        (0x3FE0_986F_4000_0000UL, 0x3E5E_AE6A_4172_3FB5UL),
        (0x3FE0_AB76_B000_0000UL, 0x3E5D_9C29_A380_A4DBUL),
        (0x3FE0_BE72_E000_0000UL, 0x3E40_94AA_0ADA_625EUL),
        (0x3FE0_D163_C000_0000UL, 0x3E59_73AD_6FC1_08CAUL),
        (0x3FE0_E449_8000_0000UL, 0x3E47_4732_2FDB_AB97UL),
        (0x3FE0_F724_1000_0000UL, 0x3E59_3692_FA9D_4221UL),
        (0x3FE1_09F3_9000_0000UL, 0x3E5C_5A99_2DFB_C7D9UL),
        (0x3FE1_1CB8_1000_0000UL, 0x3E4E_1F33_E102_387AUL),
        (0x3FE1_2F71_9000_0000UL, 0x3E46_4FBE_F14C_048CUL),
        (0x3FE1_4220_2000_0000UL, 0x3E44_90F5_13CA_5E3BUL),
        (0x3FE1_54C3_D000_0000UL, 0x3E37_A6AF_4D4C_799DUL),
        (0x3FE1_675C_A000_0000UL, 0x3E57_574C_1C07_398FUL),
        (0x3FE1_79EA_B000_0000UL, 0x3E57_B133_417F_8C1CUL),
        (0x3FE1_8C6E_0000_0000UL, 0x3E5F_EB9E_0C17_6514UL),
        (0x3FE1_9EE6_B000_0000UL, 0x3E41_9F25_BB31_72F7UL),
        (0x3FE1_B154_B000_0000UL, 0x3E45_F68A_7BBF_B852UL),
        (0x3FE1_C3B8_1000_0000UL, 0x3E5E_E278_4979_29F1UL),
        (0x3FE1_D610_F000_0000UL, 0x3E5C_CEE0_0610_9D58UL),
        (0x3FE1_E85F_5000_0000UL, 0x3E5C_E081_A07B_D8B3UL),
        (0x3FE1_FAA3_4000_0000UL, 0x3E57_0E12_9818_17B8UL),
        (0x3FE2_0CDC_D000_0000UL, 0x3E29_2AB6_D935_03D0UL),
        (0x3FE2_1F0B_F000_0000UL, 0x3E58_CB7D_D7C3_B61EUL),
        (0x3FE2_3130_D000_0000UL, 0x3E4E_FAFD_0A0B_78DAUL),
        (0x3FE2_434B_6000_0000UL, 0x3E5E_9072_67C4_288EUL),
        (0x3FE2_555B_C000_0000UL, 0x3E5D_31EF_9678_0875UL),
        (0x3FE2_6762_0000_0000UL, 0x3E23_430D_FCD2_AD50UL),
        (0x3FE2_795E_1000_0000UL, 0x3E34_4D88_D75B_C1F9UL),
        (0x3FE2_8B50_0000_0000UL, 0x3E5B_EC0F_055E_04FCUL),
        (0x3FE2_9D37_F000_0000UL, 0x3E5D_8561_1590_B9ADUL),
        (0x3FE2_AF15_F000_0000UL, 0x3DF3_2056_8E58_3229UL),
        (0x3FE2_C0E9_E000_0000UL, 0x3E5A_891D_1772_F538UL),
        (0x3FE2_D2B4_0000_0000UL, 0x3E22_EDC9_DABB_A74DUL),
        (0x3FE2_E474_3000_0000UL, 0x3E4B_9009_A101_5086UL),
        (0x3FE2_F62A_9000_0000UL, 0x3E52_A12A_8C5B_1A19UL),
        (0x3FE3_07D7_3000_0000UL, 0x3E3A_7885_F0FD_AC85UL),
        (0x3FE3_197A_0000_0000UL, 0x3E5F_4FFC_D43A_C691UL),
        (0x3FE3_2B13_3000_0000UL, 0x3E52_243A_E264_0AADUL),
        (0x3FE3_3CA2_B000_0000UL, 0x3E54_6513_2990_35D3UL),
        (0x3FE3_4E28_9000_0000UL, 0x3E5B_39C3_A62D_D725UL),
        (0x3FE3_5FA4_E000_0000UL, 0x3E5B_A6DD_4004_9F51UL),
        (0x3FE3_7117_B000_0000UL, 0x3E45_1D1E_D717_7409UL),
        (0x3FE3_8280_F000_0000UL, 0x3E5C_B0F2_FD7F_5216UL),
        (0x3FE3_93E0_D000_0000UL, 0x3E3A_B150_CD4E_2213UL),
        (0x3FE3_A537_3000_0000UL, 0x3E5C_FD7B_F319_3844UL),
        (0x3FE3_B684_4000_0000UL, 0x3E53_FFF8_455F_1DBDUL),
        (0x3FE3_C7C7_F000_0000UL, 0x3E5F_EE64_0B90_5FC9UL),
        (0x3FE3_D902_6000_0000UL, 0x3E54_E2AD_F548_084CUL),
        (0x3FE3_EA33_9000_0000UL, 0x3E3B_597A_DC1E_CDD2UL),
        (0x3FE3_FB5B_8000_0000UL, 0x3E43_45BD_096D_3A75UL),
        (0x3FE4_0C7A_4000_0000UL, 0x3E51_01B9_D245_3C8BUL),
        (0x3FE4_1D8F_E000_0000UL, 0x3E50_8CE5_5CC8_C979UL),
        (0x3FE4_2E9C_6000_0000UL, 0x3E5B_BF01_7E59_5F71UL),
        (0x3FE4_3F9F_E000_0000UL, 0x3E37_CE73_3BD3_93DCUL),
        (0x3FE4_509A_5000_0000UL, 0x3E23_3BB0_A503_F8A1UL),
        (0x3FE4_618B_C000_0000UL, 0x3E30_E2F6_13E8_5BD9UL),
        (0x3FE4_7274_3000_0000UL, 0x3E5E_6755_5A63_5B3CUL),
        (0x3FE4_8353_D000_0000UL, 0x3E2E_A88D_F73D_5E8BUL),
        (0x3FE4_942A_8000_0000UL, 0x3E3D_17E0_3BDA_18A8UL),
        (0x3FE4_A4F8_5000_0000UL, 0x3E5B_607D_7604_4F7EUL),
        (0x3FE4_B5BD_6000_0000UL, 0x3E52_ADC4_E71B_C2FCUL),
        (0x3FE4_C679_A000_0000UL, 0x3E5F_99DC_7362_D1D9UL),
        (0x3FE4_D72D_3000_0000UL, 0x3E54_73FA_008E_6A6AUL),
        (0x3FE4_E7D8_1000_0000UL, 0x3E2B_75BB_09CB_0985UL),
        (0x3FE4_F87A_3000_0000UL, 0x3E5E_A04D_D10B_9ABAUL),
        (0x3FE5_0913_C000_0000UL, 0x3E58_02D0_D697_9674UL),
        (0x3FE5_19A4_C000_0000UL, 0x3E17_4688_CCD9_9094UL),
        (0x3FE5_2A2D_2000_0000UL, 0x3E49_6F16_ABB9_DF22UL),
        (0x3FE5_3AAD_0000_0000UL, 0x3E46_E66D_F2AA_374FUL),
        (0x3FE5_4B24_6000_0000UL, 0x3E4E_6652_5EA4_550AUL),
        (0x3FE5_5B93_5000_0000UL, 0x3E42_D02F_34F2_0CBDUL),
        (0x3FE5_6BF9_D000_0000UL, 0x3E46_CFCE_6504_7188UL),
        (0x3FE5_7C57_F000_0000UL, 0x3E39_B78C_842D_58B8UL),
        (0x3FE5_8CAD_B000_0000UL, 0x3E47_35E6_24C2_4BC9UL),
        (0x3FE5_9CFB_2000_0000UL, 0x3E47_EBA1_F7DD_1ADFUL),
        (0x3FE5_AD40_4000_0000UL, 0x3E58_6B3E_59F6_5355UL),
        (0x3FE5_BD7D_3000_0000UL, 0x3E1C_E38E_637F_1B4DUL),
        (0x3FE5_CDB1_D000_0000UL, 0x3E58_D82E_C919_EDC7UL),
        (0x3FE5_DDDE_5000_0000UL, 0x3E4C_5264_8DDC_FA37UL),
        (0x3FE5_EE02_A000_0000UL, 0x3E52_482C_EAE1_AC12UL),
        (0x3FE5_FE1E_D000_0000UL, 0x3E55_A312_311A_BA4FUL),
        (0x3FE6_0E32_F000_0000UL, 0x3E41_1E23_6329_F225UL),
        (0x3FE6_1E3E_F000_0000UL, 0x3E5B_48C8_CD2F_246CUL),
        (0x3FE6_2E42_E000_0000UL, 0x3E6E_FA39_EF35_793CUL),
    ];

    /// <summary>Compute bit-exact ACE/VBA <c>Atn(x)</c> with unfused evaluation order.</summary>
    public static double Atn(double x)
    {
        if (double.IsNaN(x))
        {
            return BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(x) | QuietNaNBit);
        }
        double magnitude = Math.Abs(x);
        if (magnitude > 72_057_594_037_927_936.0)
        {
            return Math.CopySign(FracPi2, x);
        }

        // Reduce to [-7/16, 7/16] and keep the offset split into head and tail.
        double reduced;
        double head;
        double tail;
        if (magnitude > 2.4375)
        {
            reduced = -1.0 / magnitude;
            head = FracPi2;
            tail = AtanTailPi2;
        }
        else if (magnitude > 1.1875)
        {
            reduced = (magnitude - 1.5) / (1.0 + 1.5 * magnitude);
            head = AtanHead15;
            tail = AtanTail15;
        }
        else if (magnitude > 0.6875)
        {
            reduced = (magnitude - 1.0) / (1.0 + magnitude);
            head = FracPi4;
            tail = AtanTailPi4;
        }
        else if (magnitude > 0.4375)
        {
            reduced = (2.0 * magnitude - 1.0) / (2.0 + magnitude);
            head = AtanHead05;
            tail = AtanTail05;
        }
        else
        {
            reduced = magnitude;
            head = 0.0;
            tail = 0.0;
        }

        // Remez rational approximation of the correction to the reduced argument.
        double s = reduced * reduced;
        double numerator = 0.268_297_920_532_545_9
            + s * (0.447_677_206_805_497_5
                + s * (0.220_638_780_716_667_43
                    + s * (0.030_445_591_950_485_303 + s * 0.000_142_316_903_342_317_78)));
        double denominator = 0.804_893_761_597_637_7
            + s * (1.825_967_877_375_070_7
                + s * (1.412_542_599_319_589_3
                    + s * (0.424_602_594_203_847_1 + s * 0.038_952_587_394_474_22)));
        double correction = reduced * s * numerator / denominator;
        double value = head - ((correction - tail) - reduced);
        return double.IsNegative(x) ? -value : value;
    }

    /// <summary>Compute bit-exact ACE/VBA <c>Exp(x)</c> with split range reduction and unfused evaluation.</summary>
    public static double Exp(double x)
    {
        if (double.IsNaN(x))
        {
            return x;
        }
        if (x > ExpMaxArg)
        {
            return double.PositiveInfinity;
        }
        if (x <= ExpZeroLimit)
        {
            return 0.0;
        }
        if (x < ExpOneSubnormalLimit)
        {
            return BitConverter.UInt64BitsToDouble(1UL);
        }
        if (Math.Abs(x) <= ExpTinyArg)
        {
            return 1.0 + x;
        }

        // Write x = (64 * exponent + index) * ln(2)/64 + r.
        int n = (int)Math.Round(x * InvLn2Times64, MidpointRounding.ToEven);
        int exponent = n >> 6;
        int index = n & 63;
        double nd = n;
        double r = (x - nd * Ln2Over64Head) - nd * Ln2Over64Tail;

        double r2 = r * r;
        double low = r + r2 * (0.5 + r * (1.0 / 6.0));
        double high = (r2 * r2) * (1.0 / 24.0 + r * (1.0 / 120.0 + r * (1.0 / 720.0)));
        (ulong rounded, ulong tail) = Exp2Split[index];
        double head = BitConverter.UInt64BitsToDouble(rounded & ~0x0FFF_FFFFUL);
        double scaled = (BitConverter.UInt64BitsToDouble(rounded) * (low + high) + BitConverter.UInt64BitsToDouble(tail)) + head;

        // Scale subnormals through multiplication so the hardware rounds once.
        if (exponent < -1022 || (exponent == -1022 && scaled < 1.0))
        {
            return scaled * BitConverter.UInt64BitsToDouble(1UL << (exponent + 1074));
        }

        // Adjust the exponent directly, including 2^1024 times a value below 1.
        ulong adjustment = unchecked((ulong)((long)exponent << 52));
        return BitConverter.UInt64BitsToDouble(unchecked(BitConverter.DoubleToUInt64Bits(scaled) + adjustment));
    }

    /// <summary>Compute bit-exact ACE/VBA <c>Log(x)</c> (natural logarithm) with unfused evaluation order.</summary>
    public static double Log(double x)
    {
        if (double.IsNaN(x))
        {
            return BitConverter.UInt64BitsToDouble(BitConverter.DoubleToUInt64Bits(x) | QuietNaNBit);
        }
        if (x == 0.0)
        {
            return double.NegativeInfinity;
        }
        if (x < 0.0)
        {
            return BitConverter.UInt64BitsToDouble(0xFFF8_0000_0000_0000UL);
        }
        if (double.IsInfinity(x))
        {
            return x;
        }

        double delta = x - 1.0;
        if (Math.Abs(delta) < 0.0625)
        {
            return NearOne(delta);
        }

        // Write x as 2^(exponent+1) * y, with 0.5 <= y < 1.0.
        double normalized;
        int bias;
        if (x < MinPositiveNormal)
        {
            normalized = x * 4_503_599_627_370_496.0;
            bias = 1075;
        }
        else
        {
            normalized = x;
            bias = 1023;
        }
        ulong bits = BitConverter.DoubleToUInt64Bits(normalized);
        double exponent = (int)(bits >> 52) - bias;
        ulong mantissa = bits & MantissaMask;
        double y = BitConverter.UInt64BitsToDouble(HalfBits | mantissa);

        // Round y to the nearest 1/512, using the ninth fractional bit to break
        // ties upward. The corresponding value of log(2 * f) has a split table.
        int index = (int)((mantissa >> 44) + ((mantissa >> 43) & 1UL));
        double f = BitConverter.UInt64BitsToDouble(HalfBits | ((ulong)index << 44));
        double r = (f - y) * Reciprocal[index];
        double r2 = r * r;
        double r4 = r2 * r2;
        double low = ((1.0 / 3.0) * r + 0.5) * r2 + r;
        double high = (((1.0 / 6.0) * r + 0.2) * r + 0.25) * r4;
        double poly = low + high;

        (ulong leadBits, ulong tailBits) = LogSplit[index];
        double lead = BitConverter.UInt64BitsToDouble(leadBits) + exponent * Ln2Lead;
        double tail = BitConverter.UInt64BitsToDouble(tailBits) + (exponent * Ln2Tail - poly);
        return lead + tail;
    }

    private static double NearOne(double delta)
    {
        double half = delta / (2.0 + delta);
        double correction = delta * half;
        double u = half + half;
        double u2 = u * u;
        double u3 = u2 * u;
        double u7 = (u3 * u3) * u;
        double low = (LogCa1 + LogCa2 * u2) * u3;
        double high = (LogCa3 + LogCa4 * u2) * u7;
        return delta + ((low + high) - correction);
    }
}
