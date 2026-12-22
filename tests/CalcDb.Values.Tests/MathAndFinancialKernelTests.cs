using System.Buffers.Binary;

using CalcDb.Evidence;

namespace CalcDb.Values.Tests;

/// <summary>
/// Bit-exact 64-bit IEEE-754 verification of <see cref="MathKernel"/> and <see cref="FinancialKernel"/>
/// (<c>R-EXPR-1</c>, <c>EXPR-FN</c>, <c>EXPR-MATH</c>) directly against sealed ACE 16 evidence records:
/// <c>evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb</c> (<c>b4ce3ced09.a1</c>),
/// <c>evidence/r-expr-1b/num-sqr-exp-log-trig</c> (<c>d02a976b9a.a1</c>),
/// <c>evidence/r-def-expr-sql/expr-financial-ppmt-ipmt-pmt</c> (<c>155b199865.a1</c>), and
/// <c>evidence/r-expr-1/inv-number-conversion-financial</c> (<c>5c99e33f81.a1</c>).
/// </summary>
public sealed class MathAndFinancialKernelTests
{
    private const string R93RelPath =
        "evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb/" +
        "r-q93-ready-gate.expr-financial-math-bitexact-and-notmodelled-accdb.b4ce3ced09.a1.json";

    private const string NumMathRelPath =
        "evidence/r-expr-1b/num-sqr-exp-log-trig/" +
        "r-expr-1b.num-sqr-exp-log-trig.d02a976b9a.a1.json";

    private const string PpmtRelPath =
        "evidence/r-def-expr-sql/expr-financial-ppmt-ipmt-pmt/" +
        "r-def-expr-sql.expr-financial-ppmt-ipmt-pmt.155b199865.a1.json";

    private const string InvFinRelPath =
        "evidence/r-expr-1/inv-number-conversion-financial/" +
        "r-expr-1.inv-number-conversion-financial.5c99e33f81.a1.json";

    [Fact]
    public void MathKernel_and_FinancialKernel_match_every_r93_named_vector_bit_for_bit()
    {
        Dictionary<string, ulong> r93 = ReadNamedDoubles(R93RelPath);

        // FV (r-q93 calls 30[0..5].2)
        AssertOkBits(r93["fv1"], FinancialKernel.TryFv(0.05, 10, -100, 0, 0, out double v), v);
        AssertOkBits(r93["fv2"], FinancialKernel.TryFv(0.05, 10, -100, -1000, 0, out v), v);
        AssertOkBits(r93["fv3"], FinancialKernel.TryFv(0.05, 10, -100, -1000, 1, out v), v);
        AssertOkBits(r93["fv4"], FinancialKernel.TryFv(0.05, 10, 100, 1000, 0, out v), v);
        AssertOkBits(r93["fv5"], FinancialKernel.TryFv(0, 10, -100, -1000, 0, out v), v);
        AssertOkBits(r93["fv6"], FinancialKernel.TryFv(0, 10, -100, -1000, 1, out v), v);
        // FV(..., type = 2) treats nonzero type as 1 (r-q93 call 91)
        AssertOkBits(0x4094_A2B7_0163_599CUL, FinancialKernel.TryFv(0.05, 10, -100, 0, 2, out v), v);

        // PV (r-q93 calls 36[0..5].2)
        AssertOkBits(r93["pv1"], FinancialKernel.TryPv(0.05, 10, -100, 0, 0, out v), v);
        AssertOkBits(r93["pv2"], FinancialKernel.TryPv(0.05, 10, -100, -1000, 0, out v), v);
        AssertOkBits(r93["pv3"], FinancialKernel.TryPv(0.05, 10, -100, -1000, 1, out v), v);
        AssertOkBits(r93["pv4"], FinancialKernel.TryPv(0.05, 10, 100, 1000, 0, out v), v);
        AssertOkBits(r93["pv5"], FinancialKernel.TryPv(0, 10, -100, -1000, 0, out v), v);
        AssertOkBits(r93["pv6"], FinancialKernel.TryPv(0, 10, -100, -1000, 1, out v), v);

        // Pmt (r-q93 calls 42[0..4].2)
        AssertOkBits(r93["p1"], FinancialKernel.TryPmt(0.05, 10, 1000, 0, 0, out v), v);
        AssertOkBits(r93["p2"], FinancialKernel.TryPmt(0.05, 10, 1000, -500, 0, out v), v);
        AssertOkBits(r93["p3"], FinancialKernel.TryPmt(0.05, 10, 1000, -500, 1, out v), v);
        AssertOkBits(r93["p4"], FinancialKernel.TryPmt(0.05, 10, -1000, 0, 0, out v), v);
        AssertOkBits(r93["p5"], FinancialKernel.TryPmt(0, 10, 1000, 0, 0, out v), v);

        // IPmt (r-q93 calls 48[0..4].2), including i5 = -0.0 (0x8000000000000000)
        AssertOkBits(r93["i1"], FinancialKernel.TryIPmt(0.05, 1, 10, 1000, 0, 0, out v), v);
        AssertOkBits(r93["i2"], FinancialKernel.TryIPmt(0.05, 5, 10, 1000, -200, 0, out v), v);
        AssertOkBits(r93["i3"], FinancialKernel.TryIPmt(0.05, 1, 10, 1000, 0, 1, out v), v);
        AssertOkBits(r93["i4"], FinancialKernel.TryIPmt(0.05, 5, 10, 1000, -200, 1, out v), v);
        Assert.Equal(0x8000_0000_0000_0000UL, r93["i5"]);
        AssertOkBits(r93["i5"], FinancialKernel.TryIPmt(0, 3, 10, 1000, 0, 0, out v), v);

        // PPmt (r-q93 calls 54[0..4].2)
        AssertOkBits(r93["pp1"], FinancialKernel.TryPPmt(0.05, 1, 10, 1000, 0, 0, out v), v);
        AssertOkBits(r93["pp2"], FinancialKernel.TryPPmt(0.05, 5, 10, 1000, -200, 0, out v), v);
        AssertOkBits(r93["pp3"], FinancialKernel.TryPPmt(0.05, 1, 10, 1000, 0, 1, out v), v);
        AssertOkBits(r93["pp4"], FinancialKernel.TryPPmt(0.05, 5, 10, 1000, -200, 1, out v), v);
        AssertOkBits(r93["pp5"], FinancialKernel.TryPPmt(0, 3, 10, 1000, 0, 0, out v), v);

        // NPer (r-q93 calls 60[0..3].2)
        AssertOkBits(r93["n1"], FinancialKernel.TryNPer(0.05, -100, 1000, 0, 0, out v), v);
        AssertOkBits(r93["n2"], FinancialKernel.TryNPer(0.05, -100, 1000, 200, 0, out v), v);
        AssertOkBits(r93["n3"], FinancialKernel.TryNPer(0.05, -100, 1000, 200, 1, out v), v);
        AssertOkBits(r93["n4"], FinancialKernel.TryNPer(0, -100, 1000, 0, 0, out v), v);

        // Rate (r-q93 calls 66[0..3].2, call 70 error 5)
        AssertOkBits(r93["r1"], FinancialKernel.TryRate(10, -150, 1000, 0, 0, 0.1, out v), v);
        AssertOkBits(r93["r2"], FinancialKernel.TryRate(10, -150, 1000, 0, 0, 0.1, out v), v);
        AssertOkBits(r93["r3"], FinancialKernel.TryRate(10, -150, 1000, 0, 1, 0.1, out v), v);
        AssertOkBits(r93["r5"], FinancialKernel.TryRate(10, -150, 1000, -200, 0, 0.1, out v), v);
        Assert.Equal(FinancialStatus.InvalidProcedureCall, FinancialKernel.TryRate(10, -100, 1000, 0, 0, 0.05, out _));

        // DDB, SLN, SYD (r-q93 calls 76[0..7].2, call 102 DDB(-1000, ...) -> 0.0)
        AssertOkBits(r93["d1"], FinancialKernel.TryDdb(1000, 100, 5, 1, 2.0, out v), v);
        AssertOkBits(r93["d2"], FinancialKernel.TryDdb(1000, 100, 5, 5, 2.0, out v), v);
        AssertOkBits(r93["d3"], FinancialKernel.TryDdb(1000, 100, 5, 2, 1.5, out v), v);
        AssertOkBits(0x0000_0000_0000_0000UL, FinancialKernel.TryDdb(-1000, 100, 5, 1, 2.0, out v), v);
        AssertOkBits(r93["s1"], FinancialKernel.TrySln(1000, 100, 5, out v), v);
        AssertOkBits(r93["s2"], FinancialKernel.TrySln(1000, 1000, 5, out v), v);
        AssertOkBits(r93["y1"], FinancialKernel.TrySyd(1000, 100, 5, 1, out v), v);
        AssertOkBits(r93["y2"], FinancialKernel.TrySyd(1000, 100, 5, 3, out v), v);
        AssertOkBits(r93["y3"], FinancialKernel.TrySyd(1000, 100, 5, 5, out v), v);

        // Math & Trig (r-q93 calls 114[0..12].2)
        Assert.Equal(r93["m_sqr2"], BitConverter.DoubleToUInt64Bits(Math.Sqrt(2.0)));
        Assert.Equal(r93["m_exp1"], BitConverter.DoubleToUInt64Bits(MathKernel.Exp(1.0)));
        Assert.Equal(r93["m_expm05"], BitConverter.DoubleToUInt64Bits(MathKernel.Exp(-0.5)));
        Assert.Equal(r93["m_log2"], BitConverter.DoubleToUInt64Bits(MathKernel.Log(2.0)));
        Assert.Equal(r93["m_log10"], BitConverter.DoubleToUInt64Bits(MathKernel.Log(10.0)));
        Assert.Equal(r93["m_sin1"], BitConverter.DoubleToUInt64Bits(TrigKernel.Sin(1.0)));
        Assert.Equal(r93["m_sinpi2"], BitConverter.DoubleToUInt64Bits(TrigKernel.Sin(1.5707963267948966)));
        Assert.Equal(r93["m_sin100"], BitConverter.DoubleToUInt64Bits(TrigKernel.Sin(100.0)));
        Assert.Equal(r93["m_cos1"], BitConverter.DoubleToUInt64Bits(TrigKernel.Cos(1.0)));
        Assert.Equal(r93["m_cospi2"], BitConverter.DoubleToUInt64Bits(TrigKernel.Cos(1.5707963267948966)));
        Assert.Equal(r93["m_tanpi4"], BitConverter.DoubleToUInt64Bits(TrigKernel.Tan(0.7853981633974483)));
        Assert.Equal(r93["m_atn1"], BitConverter.DoubleToUInt64Bits(MathKernel.Atn(1.0)));
        Assert.Equal(r93["m_atn2"], BitConverter.DoubleToUInt64Bits(MathKernel.Atn(2.0)));
    }

    [Fact]
    public void MathKernel_matches_r_expr_1b_num_sqr_exp_log_trig_and_special_edges()
    {
        Dictionary<int, ulong> bySeq = ReadDoublesBySeq(NumMathRelPath);

        Assert.Equal(bySeq[99], BitConverter.DoubleToUInt64Bits(MathKernel.Exp(0.0)));
        Assert.Equal(bySeq[113], BitConverter.DoubleToUInt64Bits(MathKernel.Exp(1.0)));
        Assert.Equal(bySeq[127], BitConverter.DoubleToUInt64Bits(MathKernel.Exp(-745.0)));
        Assert.Equal(bySeq[141], BitConverter.DoubleToUInt64Bits(MathKernel.Exp(-746.0)));
        Assert.Equal(bySeq[155], BitConverter.DoubleToUInt64Bits(MathKernel.Exp(709.0)));
        Assert.Equal(bySeq[169], BitConverter.DoubleToUInt64Bits(MathKernel.Exp(709.78)));
        Assert.True(double.IsPositiveInfinity(MathKernel.Exp(709.79)));

        Assert.Equal(bySeq[193], BitConverter.DoubleToUInt64Bits(MathKernel.Log(2.718281828459045)));
        Assert.Equal(bySeq[207], BitConverter.DoubleToUInt64Bits(MathKernel.Log(1E-308)));
        Assert.Equal(bySeq[240], BitConverter.DoubleToUInt64Bits(MathKernel.Log(10.0)));
        Assert.Equal(bySeq[376], BitConverter.DoubleToUInt64Bits(MathKernel.Exp(MathKernel.Log(10.0))));

        Assert.Equal(bySeq[315], BitConverter.DoubleToUInt64Bits(MathKernel.Atn(0.0)));
        Assert.Equal(bySeq[329], BitConverter.DoubleToUInt64Bits(MathKernel.Atn(1E308)));

        // Near-one Log branch, subnormal Log, and Atn reduction intervals
        Assert.Equal(0x0000_0000_0000_0000UL, BitConverter.DoubleToUInt64Bits(MathKernel.Log(1.0)));
        Assert.True(double.IsFinite(MathKernel.Log(1.02)));
        Assert.True(double.IsFinite(MathKernel.Log(0.98)));
        Assert.True(double.IsFinite(MathKernel.Log(BitConverter.UInt64BitsToDouble(1UL))));
        Assert.Equal(BitConverter.DoubleToUInt64Bits(-MathKernel.Atn(0.5)), BitConverter.DoubleToUInt64Bits(MathKernel.Atn(-0.5)));
        Assert.Equal(BitConverter.DoubleToUInt64Bits(-MathKernel.Atn(3.0)), BitConverter.DoubleToUInt64Bits(MathKernel.Atn(-3.0)));
    }

    [Fact]
    public void FinancialKernel_preserves_prior_sealed_ACE16_records_bit_for_bit()
    {
        Dictionary<int, ulong> ppmt = ReadDoublesBySeq(PpmtRelPath);
        AssertOkBits(ppmt[15], FinancialKernel.TryPPmt(0.05 / 12.0, 1, 12, 10000, 0, 0, out double v), v);
        AssertOkBits(ppmt[42], FinancialKernel.TryPPmt(0.05 / 12.0, 12, 12, 10000, 0, 0, out v), v);
        AssertOkBits(ppmt[108], FinancialKernel.TryPPmt(0, 1, 12, 10000, 0, 0, out v), v);
        AssertOkBits(ppmt[140], FinancialKernel.TryPPmt(-0.01, 1, 12, 10000, 0, 0, out v), v);
        AssertOkBits(ppmt[172], FinancialKernel.TryPPmt(-1, 1, 12, 10000, 0, 0, out v), v);
        AssertOkBits(ppmt[204], FinancialKernel.TryPPmt(0.05 / 12.0, 1, 12, 10000, 500, 0, out v), v);
        AssertOkBits(ppmt[268], FinancialKernel.TryPPmt(0.05 / 12.0, 1, 12, 10000, 0, 1, out v), v);
        AssertOkBits(ppmt[300], FinancialKernel.TryPPmt(0.05 / 12.0, 1, 12, 10000, 0, 2, out v), v);
        AssertOkBits(ppmt[364], FinancialKernel.TryPPmt(0.05 / 12.0, 1, 12, 0, 0, 0, out v), v); // -0.0
        AssertOkBits(ppmt[467], FinancialKernel.TryPPmt(0.05 / 12.0, 1.5, 12, 10000, 0, 0, out v), v);
        AssertOkBits(ppmt[499], FinancialKernel.TryPPmt(0.05 / 12.0, 1, 12.5, 10000, 0, 0, out v), v);
        AssertOkBits(ppmt[615], FinancialKernel.TryPPmt(1E-300, 1, 12, 10000, 0, 0, out v), v); // -NaN
        AssertOkBits(ppmt[647], FinancialKernel.TryPPmt(0.05 / 12.0, 1, 1, 10000, 0, 0, out v), v);
        AssertOkBits(ppmt[679], FinancialKernel.TryIPmt(0.05 / 12.0, 1, 12, 10000, 0, 0, out v), v);
        AssertOkBits(ppmt[724], FinancialKernel.TryPmt(0.05 / 12.0, 12, 10000, 0, 0, out v), v);

        Dictionary<int, ulong> inv = ReadDoublesBySeq(InvFinRelPath);
        AssertOkBits(inv[454], FinancialKernel.TryPmt(0, 12, 1000, 0, 0, out v), v);
        AssertOkBits(inv[468], FinancialKernel.TryPmt(0.01, 12, 1000, 0, 0, out v), v);
        AssertOkBits(inv[482], FinancialKernel.TryFv(0.01, 12, -100, 0, 0, out v), v);
        AssertOkBits(inv[496], FinancialKernel.TryPv(0.01, 12, -100, 0, 0, out v), v);
        AssertOkBits(inv[510], FinancialKernel.TryNPer(0.01, -100, 1000, 0, 0, out v), v);
        AssertOkBits(inv[529], FinancialKernel.TryRate(12, -100, 1000, 0, 0, 0.1, out v), v);
        AssertOkBits(inv[548], FinancialKernel.TryIPmt(0.01, 1, 12, 1000, 0, 0, out v), v);
        AssertOkBits(inv[562], FinancialKernel.TryDdb(1000, 100, 5, 1, 2.0, out v), v);
        AssertOkBits(inv[576], FinancialKernel.TrySln(1000, 100, 5, out v), v);
        AssertOkBits(inv[590], FinancialKernel.TrySyd(1000, 100, 5, 1, out v), v);
    }

    private static void AssertOkBits(ulong expectedBits, FinancialStatus status, double actual)
    {
        Assert.Equal(FinancialStatus.Ok, status);
        Assert.Equal(expectedBits, BitConverter.DoubleToUInt64Bits(actual));
    }

    private static Dictionary<string, ulong> ReadNamedDoubles(string relPath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relPath));
        var values = new Dictionary<string, ulong>(StringComparer.Ordinal);
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string? currentName = null;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent ev)
            {
                continue;
            }
            if (ev.Member == "Name" && ev.Result?.Text is { } fieldName)
            {
                currentName = fieldName;
            }
            else if (ev.Member == "Value" && currentName is not null && ev.Result is { Vt: 5, Bits: { } hex })
            {
                values[currentName] = BinaryPrimitives.ReadUInt64LittleEndian(Convert.FromHexString(hex));
            }
        }
        return values;
    }

    private static Dictionary<int, ulong> ReadDoublesBySeq(string relPath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relPath));
        var values = new Dictionary<int, ulong>();
        foreach (CaptureEvent ev in record.Capture!.Events)
        {
            if (ev is InvokeEvent inv && inv.Result is { Vt: 5, Bits: { } hex })
            {
                values[inv.Seq] = BinaryPrimitives.ReadUInt64LittleEndian(Convert.FromHexString(hex));
            }
        }
        return values;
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
