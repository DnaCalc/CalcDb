using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Worker;

/// <summary>
/// Live Windows 11 x64 <c>oleaut32.dll</c> + <c>kernel32.dll</c> + paired ACE 16 multi-locale Automation ground-truth
/// probes (<c>P1.1</c>, <c>probes/r-oleaut-locale-corpus/</c>, <c>M-07</c>). Preserves exact raw VARIANT tags,
/// raw 64-bit IEEE/CY/I8 bits, 96-bit DECIMAL <c>(sign, scale, hi, mid, lo)</c>, UTF-16 BSTR byte lengths &amp; hex,
/// HRESULTs, and the active Windows user locale profile across all 7 target LCIDs
/// (<c>en-ZA</c>, <c>en-US</c>, <c>en-GB</c>, <c>de-DE</c>, <c>fr-FR</c>, <c>tr-TR</c>, <c>ja-JP</c>).
/// </summary>
internal static unsafe class OleAutLocaleProbes
{
    private readonly record struct TargetLocale(string Name, uint Lcid);

    private static readonly TargetLocale[] TargetLocales =
    [
        new("en-ZA", 0x1C09),
        new("en-US", 0x0409),
        new("en-GB", 0x0809),
        new("de-DE", 0x0407),
        new("fr-FR", 0x040C),
        new("tr-TR", 0x041F),
        new("ja-JP", 0x0411),
    ];

    // VariantChangeTypeEx flags
    private const ushort VariantNoValueProp = 0x0001;
    private const ushort VariantAlphaBool = 0x0002;
    private const ushort VariantNoUserOverride = 0x0004;
    private const ushort VariantLocalBool = 0x0010;

    // VarDateFromStr / VarDecFromStr flags
    private const uint VarCalendarGregorian = 0x00000100;
    private const uint LocaleNoUserOverride = 0x80000000;

    // LCMapStringEx flags
    private const uint LcMapLowercase = 0x00000100;
    private const uint LcMapUppercase = 0x00000200;
    private const uint LcMapTitlecase = 0x00000300;
    private const uint LcMapSortKey = 0x00000400;
    private const uint LcMapLinguisticCasing = 0x01000000;
    private const uint LcMapHiragana = 0x00100000;
    private const uint LcMapKatakana = 0x00200000;
    private const uint LcMapHalfwidth = 0x00400000;
    private const uint LcMapFullwidth = 0x00800000;

    public static NativeProbeEvent Run(int seq, string programPath, NativeApiProbe probe, string attemptDir, Question question)
    {
        var steps = new List<NativeProbeStep>();
        var notes = new List<string>();
        int savedThreadLcid = Native.GetThreadLocale();
        try
        {
            steps.Add(new NativeProbeStep
            {
                Name = "HostAndTargetLocaleProfiles",
                Status = "OK",
                Detail = $"userDefault={GetUserDefaultLocaleNameStr()} (0x{Native.GetUserDefaultLCID():X4}), systemDefault={GetSystemDefaultLocaleNameStr()} (0x{GetSystemDefaultLCID():X4})",
                Data = JsonObj(CaptureHostAndTargetProfiles()),
            });

            switch (probe.Scenario)
            {
                case "conversions-and-operators-7lcids":
                    RunConversionsAndOperators(attemptDir, steps, notes);
                    break;
                case "dates-and-formatting-7lcids":
                    RunDatesAndFormatting(attemptDir, steps, notes);
                    break;
                case "strings-strconv-and-record-byref":
                    RunStringsStrConvAndByRef(attemptDir, steps, notes);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported oleaut-locale scenario '{probe.Scenario}'.");
            }
        }
        finally
        {
            _ = Native.SetThreadLocale(savedThreadLcid);
        }

        return new NativeProbeEvent
        {
            Seq = seq,
            ProgramPath = programPath,
            Surface = probe.Surface,
            Scenario = probe.Scenario,
            Steps = steps,
            Notes = notes.Count > 0 ? notes : null,
        };
    }

    // =========================================================================
    // Scenario 1: conversions-and-operators-7lcids
    // =========================================================================

    private static void RunConversionsAndOperators(string attemptDir, List<NativeProbeStep> steps, List<string> notes)
    {
        // 1A. VariantChangeTypeEx BSTR -> target types across all 7 LCIDs
        string[] parseInputs =
        [
            "1,5", "1.5", "1.234,5", "1,234.5", "1 234,5", "1\u00A0234,5",
            "-0", "-0.0", "-0,0", "(123.45)", "(123,45)",
            "$1,234.50", "R1 234,50", "R 1,234.50", "£1,234.50", "1.234,50 €", "1 234,50 €", "1.234,50 ₺", "¥1,234",
            "True", "False", "Wahr", "Falsch", "Vrai", "Faux", "Doğru", "Yanlış",
            "&H10", "&O10", "1e309", "9223372036854775807", "9223372036854775808",
            "79228162514264337593543950335", "", "   ",
        ];
        ushort[] targetVts = [5 /*R8*/, 6 /*CY*/, 14 /*DECIMAL*/, 3 /*I4*/, 20 /*I8*/, 11 /*BOOL*/];

        foreach (TargetLocale loc in TargetLocales)
        {
            var rows = new List<object>();
            foreach (string input in parseInputs)
            {
                var perTarget = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (ushort tvt in targetVts)
                {
                    ushort flags = tvt == 11 ? VariantLocalBool : (ushort)0;
                    perTarget[VtTag(tvt)] = CallVariantChangeTypeFromBstr(input, loc.Lcid, flags, tvt);
                }
                rows.Add(new { input, hex = ToUtf16Hex(input), results = perTarget });
            }
            steps.Add(new NativeProbeStep
            {
                Name = $"VariantChangeTypeEx.Parse.{loc.Name}",
                Status = "OK",
                Detail = $"{parseInputs.Length} inputs x {targetVts.Length} targets at LCID 0x{loc.Lcid:X4}",
                Data = JsonObj(new { locale = loc.Name, lcid = $"0x{loc.Lcid:X4}", rows }),
            });
        }

        // 1B. VariantChangeTypeEx flag matrix (0, NOVALUEPROP, ALPHABOOL, LOCALBOOL, NOUSEROVERRIDE) for Bool/Num/Date -> BSTR & BSTR -> Bool
        {
            ushort[] flagCombos = [0, VariantNoValueProp, VariantAlphaBool, VariantLocalBool, VariantNoUserOverride, (ushort)(VariantAlphaBool | VariantLocalBool)];
            var flagRows = new List<object>();
            foreach (TargetLocale loc in TargetLocales)
            {
                var perFlag = new List<object>();
                foreach (ushort fl in flagCombos)
                {
                    Variant vTrue = new() { Vt = 11, I2 = -1 };
                    Variant vFalse = new() { Vt = 11, I2 = 0 };
                    Variant vNum = new() { Vt = 5, R8 = 1234.5 };
                    Variant vNegZero = new() { Vt = 5, R8 = -0.0 };
                    Variant vCy = new() { Vt = 6, I8 = 12345000 };
                    Variant vDate = new() { Vt = 7, R8 = new DateTime(2025, 3, 4, 13, 30, 45).ToOADate() };
                    Variant vI8 = new() { Vt = 20, I8 = 9007199254740993L };
                    Variant vDec = MakeDecVariant(1234.5000m);

                    perFlag.Add(new
                    {
                        flags = $"0x{fl:X4}",
                        boolTrueToBstr = CallVariantChangeType(&vTrue, loc.Lcid, fl, 8),
                        boolFalseToBstr = CallVariantChangeType(&vFalse, loc.Lcid, fl, 8),
                        r8ToBstr = CallVariantChangeType(&vNum, loc.Lcid, fl, 8),
                        negZeroToBstr = CallVariantChangeType(&vNegZero, loc.Lcid, fl, 8),
                        cyToBstr = CallVariantChangeType(&vCy, loc.Lcid, fl, 8),
                        decToBstr = CallVariantChangeType(&vDec, loc.Lcid, fl, 8),
                        dateToBstr = CallVariantChangeType(&vDate, loc.Lcid, fl, 8),
                        i8ToBstr = CallVariantChangeType(&vI8, loc.Lcid, fl, 8),
                        wahrToBool = CallVariantChangeTypeFromBstr("Wahr", loc.Lcid, fl, 11),
                        vraiToBool = CallVariantChangeTypeFromBstr("Vrai", loc.Lcid, fl, 11),
                        trueToBool = CallVariantChangeTypeFromBstr("True", loc.Lcid, fl, 11),
                        numOneFiveToR8 = CallVariantChangeTypeFromBstr("1,5", loc.Lcid, fl, 5),
                    });
                }
                flagRows.Add(new { locale = loc.Name, lcid = $"0x{loc.Lcid:X4}", perFlag });
            }
            steps.Add(new NativeProbeStep
            {
                Name = "VariantChangeTypeEx.FlagsAndFormatToBstr.7Lcids",
                Status = "OK",
                Detail = "Flag matrix across 7 LCIDs for Bool/R8/-0.0/CY/DEC/DATE/I8 -> BSTR and localized BSTR -> Bool/R8",
                Data = JsonObj(flagRows),
            });
        }

        // 1C. Rounding ties & overflow (R8 & DECIMAL -> I4, I2, CY, I8)
        {
            double[] tieDoubles = [0.5, 1.5, 2.5, -0.5, -1.5, -2.5, -0.0, 2147483647.5, -2147483648.5, 32767.5, 0.00005, 0.00015];
            var rows = new List<object>();
            foreach (double d in tieDoubles)
            {
                Variant v = new() { Vt = 5, R8 = d };
                rows.Add(new
                {
                    inputR8 = d,
                    inputBits = $"0x{BitConverter.DoubleToUInt64Bits(d):X16}",
                    toI4 = CallVariantChangeType(&v, 0x0409, 0, 3),
                    toI2 = CallVariantChangeType(&v, 0x0409, 0, 2),
                    toI8 = CallVariantChangeType(&v, 0x0409, 0, 20),
                    toCy = CallVariantChangeType(&v, 0x0409, 0, 6),
                    toDec = CallVariantChangeType(&v, 0x0409, 0, 14),
                });
            }
            decimal[] tieDecimals = [0.5m, 1.5m, 2.5m, -0.5m, -1.5m, -2.5m, 0.00005m, 0.00015m];
            var decRows = new List<object>();
            foreach (decimal dm in tieDecimals)
            {
                Variant v = MakeDecVariant(dm);
                decRows.Add(new
                {
                    inputDec = dm.ToString(CultureInfo.InvariantCulture),
                    toI4 = CallVariantChangeType(&v, 0x0409, 0, 3),
                    toCy = CallVariantChangeType(&v, 0x0409, 0, 6),
                    toR8 = CallVariantChangeType(&v, 0x0409, 0, 5),
                });
            }
            steps.Add(new NativeProbeStep
            {
                Name = "VariantChangeTypeEx.RoundingTiesAndOverflow",
                Status = "OK",
                Detail = $"{tieDoubles.Length} R8 ties + {tieDecimals.Length} DECIMAL ties",
                Data = JsonObj(new { r8Ties = rows, decTies = decRows }),
            });
        }

        // 1D. Direct VarDecFromStr & VarBstrFromDec across all 7 LCIDs
        {
            string[] decStrs = ["1,5", "1.5", "1.234,50", "1,234.50", "(12.34)", "-0.000", "79228162514264337593543950335", "0.0000000000000000000000000001"];
            var locResults = new List<object>();
            foreach (TargetLocale loc in TargetLocales)
            {
                var items = new List<object>();
                foreach (string s in decStrs)
                {
                    OleDecimal d0 = default;
                    int hr0;
                    fixed (char* p = s)
                    {
                        hr0 = VarDecFromStr(p, loc.Lcid, 0, &d0);
                    }
                    object? roundTrip = null;
                    if (hr0 >= 0)
                    {
                        nint bstr = 0;
                        int hrB = VarBstrFromDec(&d0, loc.Lcid, 0, &bstr);
                        roundTrip = new { hr = Native.Hr(hrB), bstr = hrB >= 0 ? CaptureBstrObj(bstr) : null };
                        if (bstr != 0) Native.SysFreeString(bstr);
                    }
                    items.Add(new
                    {
                        input = s,
                        hr = Native.Hr(hr0),
                        dec = hr0 >= 0 ? CaptureDecObj(d0) : null,
                        varBstrFromDec = roundTrip,
                    });
                }
                locResults.Add(new { locale = loc.Name, lcid = $"0x{loc.Lcid:X4}", items });
            }
            steps.Add(new NativeProbeStep
            {
                Name = "VarDecFromStr.And.VarBstrFromDec.7Lcids",
                Status = "OK",
                Detail = $"{decStrs.Length} decimal strings x 7 LCIDs",
                Data = JsonObj(locResults),
            });
        }

        // 1E. Direct VarCmp across all 7 LCIDs
        {
            var cmpResults = new List<object>();
            foreach (TargetLocale loc in TargetLocales)
            {
                var cases = new List<object>
                {
                    RunVarCmp("Empty_vs_0", new Variant { Vt = 0 }, new Variant { Vt = 3, I4 = 0 }, loc.Lcid, 0),
                    RunVarCmp("Empty_vs_EmptyStr", new Variant { Vt = 0 }, MakeBstrVar(""), loc.Lcid, 0, freeRight: true),
                    RunVarCmp("Empty_vs_False", new Variant { Vt = 0 }, new Variant { Vt = 11, I2 = 0 }, loc.Lcid, 0),
                    RunVarCmp("Empty_vs_Null", new Variant { Vt = 0 }, new Variant { Vt = 1 }, loc.Lcid, 0),
                    RunVarCmp("Null_vs_0", new Variant { Vt = 1 }, new Variant { Vt = 3, I4 = 0 }, loc.Lcid, 0),
                    RunVarCmp("Null_vs_Null", new Variant { Vt = 1 }, new Variant { Vt = 1 }, loc.Lcid, 0),
                    RunVarCmp("I4_5_vs_R8_5", new Variant { Vt = 3, I4 = 5 }, new Variant { Vt = 5, R8 = 5.0 }, loc.Lcid, 0),
                    RunVarCmp("I4_5_vs_Dec_5_00", new Variant { Vt = 3, I4 = 5 }, MakeDecVariant(5.00m), loc.Lcid, 0),
                    RunVarCmp("I4_5_vs_I8_5", new Variant { Vt = 3, I4 = 5 }, new Variant { Vt = 20, I8 = 5 }, loc.Lcid, 0),
                    RunVarCmp("I4_5_vs_Bstr_5", new Variant { Vt = 3, I4 = 5 }, MakeBstrVar("5"), loc.Lcid, 0, freeRight: true),
                    RunVarCmp("Bool_True_vs_I4_neg1", new Variant { Vt = 11, I2 = -1 }, new Variant { Vt = 3, I4 = -1 }, loc.Lcid, 0),
                    RunVarCmp("Bool_True_vs_Date_neg1", new Variant { Vt = 11, I2 = -1 }, new Variant { Vt = 7, R8 = -1.0 }, loc.Lcid, 0),
                    RunVarCmp("Bstr_1comma5_vs_R8_1p5", MakeBstrVar("1,5"), new Variant { Vt = 5, R8 = 1.5 }, loc.Lcid, 0, freeLeft: true),
                    RunVarCmp("Bstr_1dot5_vs_R8_1p5", MakeBstrVar("1.5"), new Variant { Vt = 5, R8 = 1.5 }, loc.Lcid, 0, freeLeft: true),
                    RunVarCmp("R8_neg0_vs_R8_pos0", new Variant { Vt = 5, R8 = -0.0 }, new Variant { Vt = 5, R8 = 0.0 }, loc.Lcid, 0),
                    RunVarCmp("Str_i_vs_I_caseSens", MakeBstrVar("i"), MakeBstrVar("I"), loc.Lcid, 0, freeLeft: true, freeRight: true),
                    RunVarCmp("Str_i_vs_I_ignoreCase", MakeBstrVar("i"), MakeBstrVar("I"), loc.Lcid, 1 /*NORM_IGNORECASE*/, freeLeft: true, freeRight: true),
                    RunVarCmp("Str_i_vs_dottedI_ignoreCase", MakeBstrVar("i"), MakeBstrVar("\u0130"), loc.Lcid, 1, freeLeft: true, freeRight: true),
                    RunVarCmp("Str_dotlessI_vs_I_ignoreCase", MakeBstrVar("\u0131"), MakeBstrVar("I"), loc.Lcid, 1, freeLeft: true, freeRight: true),
                };
                cmpResults.Add(new { locale = loc.Name, lcid = $"0x{loc.Lcid:X4}", cases });
            }
            steps.Add(new NativeProbeStep
            {
                Name = "VarCmp.7Lcids",
                Status = "OK",
                Detail = "19 VarCmp pairs across 7 LCIDs",
                Data = JsonObj(cmpResults),
            });
        }

        // 1F. Direct Arithmetic (VarAdd, VarSub, VarMul, VarDiv, VarIdiv, VarMod)
        {
            var arith = new List<object>
            {
                RunBinOp("Add_I4Max_1", "add", new Variant { Vt = 3, I4 = int.MaxValue }, new Variant { Vt = 3, I4 = 1 }),
                RunBinOp("Add_I2Max_1", "add", new Variant { Vt = 2, I2 = short.MaxValue }, new Variant { Vt = 2, I2 = 1 }),
                RunBinOp("Add_I8Max_1", "add", new Variant { Vt = 20, I8 = long.MaxValue }, new Variant { Vt = 20, I8 = 1 }),
                RunBinOp("Add_I8_Dec", "add", new Variant { Vt = 20, I8 = 100 }, MakeDecVariant(0.25m)),
                RunBinOp("Add_I8_R8", "add", new Variant { Vt = 20, I8 = 9007199254740993L }, new Variant { Vt = 5, R8 = 0.5 }),
                RunBinOp("Add_I8_Cy", "add", new Variant { Vt = 20, I8 = 100 }, new Variant { Vt = 6, I8 = 2500 }),
                RunBinOp("Add_Dec_R8", "add", MakeDecVariant(1.25m), new Variant { Vt = 5, R8 = 0.5 }),
                RunBinOp("Mul_Dec1_20_Dec2_00", "mul", MakeDecVariant(1.20m), MakeDecVariant(2.00m)),
                RunBinOp("Div_Dec1_Dec4", "div", MakeDecVariant(1m), MakeDecVariant(4m)),
                RunBinOp("Div_I4_5_I4_2", "div", new Variant { Vt = 3, I4 = 5 }, new Variant { Vt = 3, I4 = 2 }),
                RunBinOp("Div_I4_1_0", "div", new Variant { Vt = 3, I4 = 1 }, new Variant { Vt = 3, I4 = 0 }),
                RunBinOp("Div_R8_0_0", "div", new Variant { Vt = 5, R8 = 0.0 }, new Variant { Vt = 5, R8 = 0.0 }),
                RunBinOp("Idiv_5_2", "idiv", new Variant { Vt = 3, I4 = 5 }, new Variant { Vt = 3, I4 = 2 }),
                RunBinOp("Idiv_R8_3p5_1", "idiv", new Variant { Vt = 5, R8 = 3.5 }, new Variant { Vt = 3, I4 = 1 }),
                RunBinOp("Idiv_R8_2p5_1", "idiv", new Variant { Vt = 5, R8 = 2.5 }, new Variant { Vt = 3, I4 = 1 }),
                RunBinOp("Idiv_neg5_2", "idiv", new Variant { Vt = 3, I4 = -5 }, new Variant { Vt = 3, I4 = 2 }),
                RunBinOp("Mod_neg5_2", "mod", new Variant { Vt = 3, I4 = -5 }, new Variant { Vt = 3, I4 = 2 }),
                RunBinOp("Mod_5_neg2", "mod", new Variant { Vt = 3, I4 = 5 }, new Variant { Vt = 3, I4 = -2 }),
                RunBinOp("Mod_R8_5p5_2", "mod", new Variant { Vt = 5, R8 = 5.5 }, new Variant { Vt = 3, I4 = 2 }),
                RunBinOp("Mod_I8_I4", "mod", new Variant { Vt = 20, I8 = 1000000000003L }, new Variant { Vt = 3, I4 = 10 }),
                RunBinOp("Add_Bstr1comma5_I4_1", "add", MakeBstrVar("1,5"), new Variant { Vt = 3, I4 = 1 }, freeLeft: true),
                RunBinOp("Add_Bstr1dot5_I4_1", "add", MakeBstrVar("1.5"), new Variant { Vt = 3, I4 = 1 }, freeLeft: true),
                RunBinOp("Add_BstrA_BstrB", "add", MakeBstrVar("A"), MakeBstrVar("B"), freeLeft: true, freeRight: true),
                RunBinOp("Add_Date_I4_1", "add", new Variant { Vt = 7, R8 = 45658.0 }, new Variant { Vt = 3, I4 = 1 }),
                RunBinOp("Add_BoolTrue_BoolTrue", "add", new Variant { Vt = 11, I2 = -1 }, new Variant { Vt = 11, I2 = -1 }),
                RunBinOp("Add_Null_I4_1", "add", new Variant { Vt = 1 }, new Variant { Vt = 3, I4 = 1 }),
                RunBinOp("Add_Empty_I4_1", "add", new Variant { Vt = 0 }, new Variant { Vt = 3, I4 = 1 }),
                RunBinOp("Sub_Empty_I4_5", "sub", new Variant { Vt = 0 }, new Variant { Vt = 3, I4 = 5 }),
            };
            steps.Add(new NativeProbeStep
            {
                Name = "OleAutArithmetic.VarAddSubMulDivIdivMod",
                Status = "OK",
                Detail = $"{arith.Count} arithmetic edge cases",
                Data = JsonObj(arith),
            });
        }

        // 1G. Paired ACE 16 SQL evaluation (CCur, CDbl, CDec, CStr, Val) across thread/invoke LCIDs
        {
            string[] sqlExprs =
            [
                "CCur('1,5')", "CCur('1.5')", "CCur('(123.45)')", "CCur('(123,45)')",
                "CDbl('1,5')", "CDbl('1.5')", "CDbl('1.234,5')", "CDbl('1,234.5')", "CDbl('-0')",
                "CDec('1,5')", "CDec('1.5')", "CDec('1234.5000')",
                "CStr(1.5)", "CStr(-0.0)", "CStr(True)", "CStr(#2025-03-04 13:30:45#)",
                "Val('1,5')", "Val('1.5')", "Val(' 1 2 3.4 ')", "Val('&H1F')", "Val('&O17')", "Val('1.5e2')", "Val('123abc')", "Val('')", "Val(Null)",
                "CInt(0.5)", "CInt(1.5)", "CInt(2.5)", "CInt(-0.5)", "CInt(-1.5)", "CLng(2.5)",
            ];
            var acePaired = EvaluateAceExpressionsAcrossLocales(attemptDir, "oleaut-conv-paired.accdb", sqlExprs, [TargetLocales[0], TargetLocales[1], TargetLocales[3], TargetLocales[4], TargetLocales[5], TargetLocales[6]]);
            steps.Add(new NativeProbeStep
            {
                Name = "Ace16Paired.ConversionsAndVal",
                Status = "OK",
                Detail = $"{sqlExprs.Length} ACE 16 SQL expressions across 6 thread/invoke LCIDs",
                Data = JsonObj(acePaired),
            });
        }

        notes.Add("Direct oleaut32.dll VariantChangeTypeEx/VarDecFromStr/VarBstrFromDec/VarCmp/VarAdd..VarMod paired with ACE 16 SQL CCur/CDbl/CDec/CStr/Val/CInt/CLng.");
    }

    // =========================================================================
    // Scenario 2: dates-and-formatting-7lcids
    // =========================================================================

    private static void RunDatesAndFormatting(string attemptDir, List<NativeProbeStep> steps, List<string> notes)
    {
        // 2A. Direct VarDateFromStr across all 7 LCIDs (flags = 0 and VAR_CALENDAR_GREGORIAN)
        string[] dateStrs =
        [
            "01/02/2025", "13/02/2025", "2025-02-01", "2025/02/01", "01.02.2025",
            "01/02/29", "01/02/30", "01/02/99", "01/02/00",
            "Mar 5", "5 Mar", "5/3",
            "1899-12-30", "1899-12-29 06:00:00", "1899-12-29 18:00:00",
            "0100-01-01", "9999-12-31 23:59:59", "0099-12-31", "10000-01-01",
            "12:34:56.789", "24:00:00", "2024-02-29", "2025-02-29", "1900-02-29",
            "2025年2月1日", "01 février 2025", "01. März 2025", "01 Şubat 2025",
        ];

        foreach (TargetLocale loc in TargetLocales)
        {
            var rows = new List<object>();
            foreach (string s in dateStrs)
            {
                double d0 = 0, dGreg = 0;
                int hr0, hrGreg;
                fixed (char* p = s)
                {
                    hr0 = VarDateFromStr(p, loc.Lcid, 0, &d0);
                    hrGreg = VarDateFromStr(p, loc.Lcid, VarCalendarGregorian, &dGreg);
                }
                rows.Add(new
                {
                    input = s,
                    f0 = FormatDateResult(hr0, d0),
                    fGreg = FormatDateResult(hrGreg, dGreg),
                });
            }
            steps.Add(new NativeProbeStep
            {
                Name = $"VarDateFromStr.{loc.Name}",
                Status = "OK",
                Detail = $"{dateStrs.Length} date strings at LCID 0x{loc.Lcid:X4}",
                Data = JsonObj(new { locale = loc.Name, lcid = $"0x{loc.Lcid:X4}", rows }),
            });
        }

        // 2B. Direct VarUdateFromDate & VarDateFromUdate (negative dates, fractional seconds, boundary dates)
        {
            double[] oaDates =
            [
                0.0, 0.5, -0.25, -0.75, -1.0, -1.25, -1.75, -2.5,
                -657434.0, -657434.5, -657435.0,
                2958465.0, 2958465.999988426, 2958466.0,
                45658.500005787037, // 2025-01-01 12:00:00.500
            ];
            var fromDateRows = new List<object>();
            foreach (double oa in oaDates)
            {
                Udate ud = default;
                int hrU = VarUdateFromDate(oa, 0, &ud);
                double rt = 0;
                int hrRt = hrU >= 0 ? VarDateFromUdate(&ud, 0, &rt) : -1;
                fromDateRows.Add(new
                {
                    oaDate = oa,
                    bits = $"0x{BitConverter.DoubleToUInt64Bits(oa):X16}",
                    hrUdate = Native.Hr(hrU),
                    udate = hrU >= 0 ? UdateObj(ud) : null,
                    hrRoundTrip = hrU >= 0 ? Native.Hr(hrRt) : null,
                    roundTripOa = hrU >= 0 && hrRt >= 0 ? rt : (double?)null,
                    roundTripBits = hrU >= 0 && hrRt >= 0 ? $"0x{BitConverter.DoubleToUInt64Bits(rt):X16}" : null,
                });
            }

            (ushort Y, ushort M, ushort D, ushort H, ushort Mi, ushort S)[] udateInputs =
            [
                (1900, 2, 29, 0, 0, 0),
                (2025, 2, 29, 0, 0, 0),
                (2024, 2, 29, 12, 30, 0),
                (100, 1, 1, 0, 0, 0),
                (99, 12, 31, 0, 0, 0),
                (9999, 12, 31, 23, 59, 59),
                (1899, 12, 29, 6, 0, 0),
                (1899, 12, 29, 18, 0, 0),
            ];
            var toDateRows = new List<object>();
            foreach (var u in udateInputs)
            {
                Udate ud = new() { St = new SystemTime { Year = u.Y, Month = u.M, Day = u.D, Hour = u.H, Minute = u.Mi, Second = u.S } };
                double outD = 0;
                int hrD = VarDateFromUdate(&ud, 0, &outD);
                toDateRows.Add(new
                {
                    input = $"{u.Y:D4}-{u.M:D2}-{u.D:D2} {u.H:D2}:{u.Mi:D2}:{u.S:D2}",
                    result = FormatDateResult(hrD, outD),
                });
            }

            steps.Add(new NativeProbeStep
            {
                Name = "VarUdateFromDate.And.VarDateFromUdate",
                Status = "OK",
                Detail = $"{oaDates.Length} VarUdateFromDate + {udateInputs.Length} VarDateFromUdate cases",
                Data = JsonObj(new { varUdateFromDate = fromDateRows, varDateFromUdate = toDateRows }),
            });
        }

        // 2C. Direct VarFormat, VarFormatNumber/Currency/Percent/DateTime, VarWeekdayName, VarMonthName across 7 LCIDs
        {
            var fmtPerLocale = new List<object>();
            Variant vPos = new() { Vt = 5, R8 = 1234.567 };
            Variant vNeg = new() { Vt = 5, R8 = -1234.567 };
            Variant vZero = new() { Vt = 5, R8 = 0.0 };
            Variant vNegZero = new() { Vt = 5, R8 = -0.0 };
            Variant vHalf = new() { Vt = 5, R8 = 0.5 };
            Variant vEmpty = new() { Vt = 0 };
            Variant vNull = new() { Vt = 1 };
            Variant vDt = new() { Vt = 7, R8 = new DateTime(2025, 1, 5, 14, 5, 9).ToOADate() };
            Variant vNegDt = new() { Vt = 7, R8 = -1.25 };

            string[] namedAndCustom =
            [
                "General Number", "Currency", "Fixed", "Standard", "Percent", "Scientific",
                "Yes/No", "True/False", "On/Off",
                "#,##0.00;(#,##0.00);\"zero\";\"null\"", "00000",
            ];
            string[] dateFormats =
            [
                "General Date", "Long Date", "Medium Date", "Short Date",
                "Long Time", "Medium Time", "Short Time",
                "yyyy-mm-dd hh:nn:ss", "dddd, mmmm d, yyyy", "ww", "q", "y",
            ];

            foreach (TargetLocale loc in TargetLocales)
            {
                int setRes = Native.SetThreadLocale((int)loc.Lcid);
                int nowLcid = Native.GetThreadLocale();

                var numFmt = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (string fmt in namedAndCustom)
                {
                    numFmt[fmt] = new
                    {
                        pos = CallVarFormat(&vPos, fmt),
                        neg = CallVarFormat(&vNeg, fmt),
                        zero = CallVarFormat(&vZero, fmt),
                        negZero = CallVarFormat(&vNegZero, fmt),
                        empty = CallVarFormat(&vEmpty, fmt),
                        @null = CallVarFormat(&vNull, fmt),
                    };
                }

                var dtFmt = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (string fmt in dateFormats)
                {
                    dtFmt[fmt] = new
                    {
                        dt2025 = CallVarFormat(&vDt, fmt),
                        negDt = CallVarFormat(&vNegDt, fmt),
                    };
                }

                var specialized = new
                {
                    formatNumberDefault = CallVarFormatNum(&vNeg, -1, -2, -2, -2),
                    formatNumberParens = CallVarFormatNum(&vNeg, 2, -1, -1, -1),
                    formatNumberHalf = CallVarFormatNum(&vHalf, 2, 0, 0, 0),
                    formatCurrencyDefault = CallVarFormatCurr(&vNeg, -1, -2, -2, -2),
                    formatCurrencyParens = CallVarFormatCurr(&vNeg, 2, -1, -1, -1),
                    formatPercentDefault = CallVarFormatPct(&vHalf, -1, -2, -2, -2),
                    formatDateTime0 = CallVarFormatDt(&vDt, 0),
                    formatDateTime1 = CallVarFormatDt(&vDt, 1),
                    formatDateTime2 = CallVarFormatDt(&vDt, 2),
                    formatDateTime3 = CallVarFormatDt(&vDt, 3),
                    formatDateTime4 = CallVarFormatDt(&vDt, 4),
                    weekdaysFull = Enumerable.Range(1, 7).Select(d => CallVarWeekdayName(d, 0, 1)).ToList(),
                    weekdaysAbbr = Enumerable.Range(1, 7).Select(d => CallVarWeekdayName(d, -1, 1)).ToList(),
                    monthsFull = Enumerable.Range(1, 12).Select(m => CallVarMonthName(m, 0)).ToList(),
                    monthsAbbr = Enumerable.Range(1, 12).Select(m => CallVarMonthName(m, -1)).ToList(),
                };

                fmtPerLocale.Add(new
                {
                    locale = loc.Name,
                    requestedLcid = $"0x{loc.Lcid:X4}",
                    setThreadLocaleRes = setRes,
                    observedThreadLcid = $"0x{nowLcid:X4}",
                    varFormatNumbers = numFmt,
                    varFormatDates = dtFmt,
                    specialized,
                });
            }
            steps.Add(new NativeProbeStep
            {
                Name = "VarFormat.And.SpecializedFormatters.7Lcids",
                Status = "OK",
                Detail = "VarFormat/VarFormatNumber/Currency/Percent/DateTime/WeekdayName/MonthName across 7 SetThreadLocale values",
                Data = JsonObj(fmtPerLocale),
            });
        }

        // 2D. Paired ACE 16 SQL Date/Format functions (including all firstdayofweek 0..7 x firstweekofyear 0..3!)
        {
            var sqlExprs = new List<string>
            {
                "CDate('01/02/2025')", "CDate('13/02/2025')", "CDate('2025-02-01')", "CDate(-1.25)",
                "DateValue('2025-02-01 14:30:00')", "TimeValue('2025-02-01 14:30:00')",
                "DateAdd('m', 1, #2024-01-31#)", "DateAdd('m', 1, #2025-01-31#)", "DateAdd('yyyy', 1, #2024-02-29#)",
                "DateAdd('d', -2, #1899-12-30#)", "DateAdd('q', 1, #2024-01-31#)", "DateAdd('w', 3, #2025-01-01#)",
                "DateAdd('ww', -2, #2025-01-05#)", "DateAdd('h', -6, #1899-12-30#)", "DateAdd('n', 90, #2025-01-01 23:00:00#)",
                "DateAdd('s', -1, #2025-01-01 00:00:00#)",
                "Format(1234.567, '#,##0.00;(#,##0.00);\"zero\";\"null\"')",
                "Format(-1234.567, '#,##0.00;(#,##0.00);\"zero\";\"null\"')",
                "Format(0, '#,##0.00;(#,##0.00);\"zero\";\"null\"')",
                "Format(Null, '#,##0.00;(#,##0.00);\"zero\";\"null\"')",
                "Format(Null, 'Short Date')",
                "Format(#2025-01-05 14:05:09#, 'yyyy-mm-dd hh:nn:ss')",
                "FormatCurrency(-1234.565, 2, -1, -1, -1)",
                "FormatPercent(0.1234, 2)",
                "FormatNumber(-1234.565, 2, -1, -1, -1)",
            };
            // All firstdayofweek (0..7) x firstweekofyear (0..3) selectors on year boundary dates
            for (int fdw = 0; fdw <= 7; fdw++)
            {
                for (int fwy = 0; fwy <= 3; fwy++)
                {
                    sqlExprs.Add($"DatePart('ww', #2025-01-01#, {fdw}, {fwy})");
                    sqlExprs.Add($"DatePart('ww', #2023-12-31#, {fdw}, {fwy})");
                }
                sqlExprs.Add($"DatePart('w', #2025-01-01#, {fdw})");
                sqlExprs.Add($"DateDiff('ww', #2024-12-28#, #2025-01-05#, {fdw})");
            }
            var acePaired = EvaluateAceExpressionsAcrossLocales(attemptDir, "oleaut-date-paired.accdb", sqlExprs.ToArray(), [TargetLocales[0], TargetLocales[1], TargetLocales[3]]);
            steps.Add(new NativeProbeStep
            {
                Name = "Ace16Paired.DatesAndFormatting",
                Status = "OK",
                Detail = $"{sqlExprs.Count} ACE 16 SQL date/format/DatePart/DateDiff expressions across 3 locales",
                Data = JsonObj(acePaired),
            });
        }

        notes.Add("VarDateFromStr, VarUdateFromDate, VarDateFromUdate, VarFormat*, VarWeekdayName, VarMonthName across 7 LCIDs paired with ACE 16 SQL date/format functions.");
    }

    // =========================================================================
    // Scenario 3: strings-strconv-and-record-byref (Turkish/Japanese/combining/NUL + VT_BYREF + SafeArray + VariantClear)
    // =========================================================================

    private static void RunStringsStrConvAndByRef(string attemptDir, List<NativeProbeStep> steps, List<string> notes)
    {
        // 3A. LCMapStringEx across en-US, tr-TR, de-DE, ja-JP
        {
            string[] locales = ["en-US", "tr-TR", "de-DE", "ja-JP"];
            string[] samples =
            [
                "I\u0130\u0131i",                // I, İ, ı, i (Turkish)
                "stra\u00DFe",                   // straße (German)
                "ABC123 \uFF71\uFF72\uFF73\uFF74\uFF75 \u30A2\u30A4\u30A6\u30A8\u30AA \u3042\u3044\u3046\u3048\u304A \uFF76\uFF9E", // half/full kata/hira + voiced
                "\uFF21\uFF22\uFF23\uFF11\uFF12\uFF13\u3000\u30A2\u30A4", // fullwidth ASCII + ideographic space + kata
                "e\u0301 \u00E9",                // combining acute vs precomposed
                "A\0B",                          // embedded NUL
                "A\U0001F600B",                  // surrogate pair
            ];
            (string Name, uint Flags)[] maps =
            [
                ("UPPER", LcMapUppercase),
                ("LOWER", LcMapLowercase),
                ("UPPER_LING", LcMapUppercase | LcMapLinguisticCasing),
                ("LOWER_LING", LcMapLowercase | LcMapLinguisticCasing),
                ("TITLE", LcMapTitlecase),
                ("FULLWIDTH", LcMapFullwidth),
                ("HALFWIDTH", LcMapHalfwidth),
                ("KATAKANA", LcMapKatakana),
                ("HIRAGANA", LcMapHiragana),
            ];

            var lcmapRows = new List<object>();
            foreach (string loc in locales)
            {
                var sampleOut = new List<object>();
                foreach (string s in samples)
                {
                    var mapped = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach ((string mName, uint mFlags) in maps)
                    {
                        mapped[mName] = CallLcMapStringEx(loc, mFlags, s);
                    }
                    sampleOut.Add(new { inputHex = ToUtf16Hex(s), inputLen = s.Length, mapped });
                }
                lcmapRows.Add(new { locale = loc, samples = sampleOut });
            }
            steps.Add(new NativeProbeStep
            {
                Name = "Kernel32.LCMapStringEx.TrDeJaEn",
                Status = "OK",
                Detail = $"{locales.Length} locales x {samples.Length} strings x {maps.Length} LCMap flags",
                Data = JsonObj(lcmapRows),
            });
        }

        // 3B. WideCharToMultiByte & MultiByteToWideChar across code pages 1252, 1254, 932, 65001
        {
            uint[] codePages = [1252, 1254, 932, 65001];
            string[] cpSamples =
            [
                "I\u0130\u0131i\u011F\u015F",   // Turkish I İ ı i ğ ş
                "\u20AC\u00E9\u00DF",            // € é ß
                "\uFF71\u30A2\u3042\u6F22",      // ｱ ア あ 漢
                "e\u0301",                       // combining mark
                "A\0B",                          // embedded NUL
                "A\uD800B",                      // lone surrogate
                "A\U0001F600B",                  // surrogate pair
            ];
            var cpRows = new List<object>();
            foreach (uint cp in codePages)
            {
                var items = new List<object>();
                foreach (string s in cpSamples)
                {
                    items.Add(RoundTripCodePage(cp, s));
                }
                cpRows.Add(new { codePage = cp, items });
            }
            steps.Add(new NativeProbeStep
            {
                Name = "Kernel32.CodePageConversions.1252_1254_932_65001",
                Status = "OK",
                Detail = $"{codePages.Length} code pages x {cpSamples.Length} strings",
                Data = JsonObj(cpRows),
            });
        }

        // 3C. Paired ACE 16 SQL string functions (UCase, LCase, StrConv, Asc, AscW, Chr, ChrW, Len, InStr, StrComp)
        {
            string[] sqlExprs =
            [
                "UCase('i')", "LCase('I')", "UCase(ChrW(305))", "LCase(ChrW(304))",
                "StrConv('abc 123', 1)", "StrConv('ABC 123', 2)", "StrConv('hello world', 3)",
                "StrConv('ABC123', 4)", "StrConv(ChrW(65313) & ChrW(65314), 8)",
                "StrConv(ChrW(12354) & ChrW(12356), 16)", "StrConv(ChrW(12450) & ChrW(12452), 32)",
                "Len('A' & Chr(0) & 'B')", "InStr('A' & Chr(0) & 'B', Chr(0))",
                "Asc('A')", "Asc(ChrW(8364))", "AscW(ChrW(304))", "AscW(ChrW(12354))",
                "Chr(65)", "Chr(128)", "ChrW(304)", "ChrW(305)",
                "StrComp('i', 'I', 0)", "StrComp('i', 'I', 1)",
                "StrComp('e' & ChrW(769), ChrW(233), 0)", "StrComp('e' & ChrW(769), ChrW(233), 1)",
            ];
            var acePaired = EvaluateAceExpressionsAcrossLocales(attemptDir, "oleaut-str-paired.accdb", sqlExprs, [TargetLocales[1], TargetLocales[5], TargetLocales[6]]);
            steps.Add(new NativeProbeStep
            {
                Name = "Ace16Paired.StringsAndStrConv",
                Status = "OK",
                Detail = $"{sqlExprs.Length} ACE 16 SQL string/StrConv expressions across en-US, tr-TR, ja-JP",
                Data = JsonObj(acePaired),
            });
        }

        // 3D. Direct oleaut32.dll VT_BYREF arithmetic & comparison
        {
            int i4a = 10, i4b = 25;
            double r8a = 1.5;
            nint bstrA = AllocBstr("12");
            nint bstrB = AllocBstr("34");
            OleDecimal decA = MakeOleDecimal(2.50m);
            Variant innerI4 = new() { Vt = 3, I4 = 7 };
            Variant innerNull = new() { Vt = 1 };
            Variant innerEmpty = new() { Vt = 0 };
            Variant innerBstr = new() { Vt = 8, Ptr = AllocBstr("hello") };
            Variant innerByRefI4 = new() { Vt = 0x4000 | 3, Ptr = (nint)(&i4a) };

            try
            {
                Variant byRefI4a = new() { Vt = 0x4000 | 3, Ptr = (nint)(&i4a) };
                Variant byRefI4b = new() { Vt = 0x4000 | 3, Ptr = (nint)(&i4b) };
                Variant byRefR8 = new() { Vt = 0x4000 | 5, Ptr = (nint)(&r8a) };
                Variant byRefBstrA = new() { Vt = 0x4000 | 8, Ptr = (nint)(&bstrA) };
                Variant byRefBstrB = new() { Vt = 0x4000 | 8, Ptr = (nint)(&bstrB) };
                Variant byRefDec = new() { Vt = 0x4000 | 14, Ptr = (nint)(&decA) };
                Variant byRefVarI4 = new() { Vt = 0x4000 | 12, Ptr = (nint)(&innerI4) };
                Variant byRefVarNull = new() { Vt = 0x4000 | 12, Ptr = (nint)(&innerNull) };
                Variant byRefVarEmpty = new() { Vt = 0x4000 | 12, Ptr = (nint)(&innerEmpty) };
                Variant byRefVarBstr = new() { Vt = 0x4000 | 12, Ptr = (nint)(&innerBstr) };
                Variant doubleByRef = new() { Vt = 0x4000 | 12, Ptr = (nint)(&innerByRefI4) };

                var byRefResults = new List<object>
                {
                    RunBinOp("Add_ByRefI4_ByRefI4", "add", byRefI4a, byRefI4b),
                    RunBinOp("Add_ByRefI4_ByRefR8", "add", byRefI4a, byRefR8),
                    RunBinOp("Add_ByRefI4_ByRefDec", "add", byRefI4a, byRefDec),
                    RunBinOp("Add_ByRefBstr_ByRefBstr", "add", byRefBstrA, byRefBstrB),
                    RunBinOp("Add_ByRefBstr_I4", "add", byRefBstrA, new Variant { Vt = 3, I4 = 5 }),
                    RunBinOp("Add_ByRefVarI4_I4", "add", byRefVarI4, new Variant { Vt = 3, I4 = 3 }),
                    RunBinOp("Add_ByRefVarNull_I4", "add", byRefVarNull, new Variant { Vt = 3, I4 = 3 }),
                    RunBinOp("Add_ByRefVarEmpty_I4", "add", byRefVarEmpty, new Variant { Vt = 3, I4 = 3 }),
                    RunBinOp("Add_DoubleByRef_I4", "add", doubleByRef, new Variant { Vt = 3, I4 = 1 }),
                    RunVarCmp("Cmp_ByRefI4_ByRefI4", byRefI4a, byRefI4b, 0x0409, 0),
                    RunVarCmp("Cmp_ByRefVarBstr_Bstr", byRefVarBstr, MakeBstrVar("HELLO"), 0x0409, 1, freeRight: true),
                    RunVarCmp("Cmp_DoubleByRef_I4", doubleByRef, new Variant { Vt = 3, I4 = 10 }, 0x0409, 0),
                    new { name = "ChangeType_ByRefI4_To_Bstr", result = CallVariantChangeType(&byRefI4a, 0x0409, 0, 8) },
                    new { name = "ChangeType_DoubleByRef_To_I4", result = CallVariantChangeType(&doubleByRef, 0x0409, 0, 3) },
                };

                steps.Add(new NativeProbeStep
                {
                    Name = "OleAut.ByRefArithmeticAndComparison",
                    Status = "OK",
                    Detail = $"{byRefResults.Count} VT_BYREF cases including VT_BYREF|VT_VARIANT and double-indirection",
                    Data = JsonObj(byRefResults),
                });
            }
            finally
            {
                if (bstrA != 0) Native.SysFreeString(bstrA);
                if (bstrB != 0) Native.SysFreeString(bstrB);
                if (innerBstr.Ptr != 0) Native.SysFreeString(innerBstr.Ptr);
            }
        }

        // 3E. SafeArrayCopy / SafeArrayRedim / SafeArrayDestroy & VariantClear edge cases (M-07)
        {
            var saCases = new List<object>();

            // 0-length VT_UI1 vector
            nint saEmpty = Native.SafeArrayCreateVector(17, 0, 0);
            nint saEmptyCopy = 0;
            int hrCopyEmpty = SafeArrayCopy(saEmpty, out saEmptyCopy);
            saCases.Add(new
            {
                name = "ZeroLen_UI1_Copy",
                created = saEmpty != 0,
                orig = DescribeSafeArray(saEmpty),
                copyHr = Native.Hr(hrCopyEmpty),
                copy = DescribeSafeArray(saEmptyCopy),
            });
            if (saEmptyCopy != 0) _ = Native.SafeArrayDestroy(saEmptyCopy);
            if (saEmpty != 0) _ = Native.SafeArrayDestroy(saEmpty);

            // Non-zero lower bound (-3), grow, shrink, shrink-to-0, redim while locked
            nint saLbound = Native.SafeArrayCreateVector(3 /*VT_I4*/, -3, 4);
            var origDesc = DescribeSafeArray(saLbound);
            var growBound = new SafeArrayBound { Elements = 6, LBound = -3 };
            int hrGrow = SafeArrayRedim(saLbound, in growBound);
            var afterGrow = DescribeSafeArray(saLbound);
            var shrinkBound = new SafeArrayBound { Elements = 2, LBound = -3 };
            int hrShrink = SafeArrayRedim(saLbound, in shrinkBound);
            var afterShrink = DescribeSafeArray(saLbound);
            var changeLbBound = new SafeArrayBound { Elements = 2, LBound = 0 };
            int hrChangeLb = SafeArrayRedim(saLbound, in changeLbBound);
            var afterChangeLb = DescribeSafeArray(saLbound);
            int hrLock = SafeArrayLock(saLbound);
            var lockedRedimBound = new SafeArrayBound { Elements = 5, LBound = 0 };
            int hrRedimLocked = SafeArrayRedim(saLbound, in lockedRedimBound);
            int hrDestroyLocked = Native.SafeArrayDestroy(saLbound);
            int hrUnlock = SafeArrayUnlock(saLbound);
            int hrDestroyUnlocked = Native.SafeArrayDestroy(saLbound);
            int hrDestroyNull = Native.SafeArrayDestroy(0);

            saCases.Add(new
            {
                name = "Redim_And_Locked_Lifecycle",
                orig = origDesc,
                hrGrow = Native.Hr(hrGrow),
                afterGrow,
                hrShrink = Native.Hr(hrShrink),
                afterShrink,
                hrChangeLBound = Native.Hr(hrChangeLb),
                afterChangeLBound = afterChangeLb,
                hrLock = Native.Hr(hrLock),
                hrRedimWhileLocked = Native.Hr(hrRedimLocked),
                hrDestroyWhileLocked = Native.Hr(hrDestroyLocked),
                hrUnlock = Native.Hr(hrUnlock),
                hrDestroyAfterUnlock = Native.Hr(hrDestroyUnlocked),
                hrDestroyNull = Native.Hr(hrDestroyNull),
            });

            // Multi-dim SafeArray (2x3) last-dim redim & copy
            SafeArrayBound* bounds2d = stackalloc SafeArrayBound[2];
            bounds2d[0] = new SafeArrayBound { Elements = 2, LBound = 0 };
            bounds2d[1] = new SafeArrayBound { Elements = 3, LBound = 1 };
            nint sa2d = SafeArrayCreate(12 /*VT_VARIANT*/, 2, bounds2d);
            var sa2dOrig = DescribeSafeArray(sa2d);
            var redimLast = new SafeArrayBound { Elements = 5, LBound = 1 };
            int hr2dRedim = SafeArrayRedim(sa2d, in redimLast);
            var sa2dAfter = DescribeSafeArray(sa2d);
            nint sa2dCopy = 0;
            int hr2dCopy = SafeArrayCopy(sa2d, out sa2dCopy);
            saCases.Add(new
            {
                name = "MultiDim_Variant_RedimAndCopy",
                orig = sa2dOrig,
                hrRedim = Native.Hr(hr2dRedim),
                afterRedim = sa2dAfter,
                hrCopy = Native.Hr(hr2dCopy),
                copy = DescribeSafeArray(sa2dCopy),
            });
            if (sa2dCopy != 0) _ = Native.SafeArrayDestroy(sa2dCopy);
            if (sa2d != 0) _ = Native.SafeArrayDestroy(sa2d);

            // VariantClear edge cases
            var vcCases = new List<object>();

            Variant vEmpty = new() { Vt = 0 };
            vcCases.Add(TestVariantClear("VT_EMPTY", &vEmpty));

            Variant vNull = new() { Vt = 1 };
            vcCases.Add(TestVariantClear("VT_NULL", &vNull));

            Variant vErr = new() { Vt = 10, I4 = Native.DispEParamNotFound };
            vcCases.Add(TestVariantClear("VT_ERROR_PARAMNOTFOUND", &vErr));

            Variant vBstrNull = new() { Vt = 8, Ptr = 0 };
            vcCases.Add(TestVariantClear("VT_BSTR_null", &vBstrNull));

            Variant vBstrNonNull = MakeBstrVar("clear-me");
            vcCases.Add(TestVariantClear("VT_BSTR_nonnull", &vBstrNonNull));

            int stackI4 = 99;
            Variant vByRefI4 = new() { Vt = 0x4000 | 3, Ptr = (nint)(&stackI4) };
            vcCases.Add(TestVariantClear("VT_BYREF_I4", &vByRefI4));

            nint bstrHeld = AllocBstr("stay-alive");
            Variant vByRefBstr = new() { Vt = 0x4000 | 8, Ptr = (nint)(&bstrHeld) };
            object byRefBstrClear = TestVariantClear("VT_BYREF_BSTR", &vByRefBstr);
            bool heldStillValid = bstrHeld != 0 && Native.SysStringByteLen(bstrHeld) == 20;
            if (bstrHeld != 0) Native.SysFreeString(bstrHeld);
            vcCases.Add(new { clear = byRefBstrClear, pointedBstrUnfreed = heldStillValid });

            nint saForVc = Native.SafeArrayCreateVector(3, 0, 2);
            _ = SafeArrayLock(saForVc);
            Variant vLockedArr = new() { Vt = 0x2000 | 3, Ptr = saForVc };
            object vcLocked = TestVariantClear("VT_ARRAY_I4_locked", &vLockedArr);
            _ = SafeArrayUnlock(saForVc);
            object vcUnlocked = TestVariantClear("VT_ARRAY_I4_unlocked", &vLockedArr);
            vcCases.Add(new { locked = vcLocked, unlocked = vcUnlocked });

            Variant vBadVt = new() { Vt = 0x7FFF };
            vcCases.Add(TestVariantClear("Invalid_VT_0x7FFF", &vBadVt));

            steps.Add(new NativeProbeStep
            {
                Name = "OleAut.SafeArrayAndVariantClearEdges",
                Status = "OK",
                Detail = $"{saCases.Count} SafeArray edge lifecycles + {vcCases.Count} VariantClear cases",
                Data = JsonObj(new { safeArrays = saCases, variantClear = vcCases }),
            });
        }
    }

    // =========================================================================
    // Paired ACE 16 Raw IDispatch SQL Evaluator
    // =========================================================================

    private static object EvaluateAceExpressionsAcrossLocales(string attemptDir, string dbFileName, string[] exprs, TargetLocale[] locales)
    {
        string workDir = Path.Combine(attemptDir, "work");
        Directory.CreateDirectory(workDir);
        string dbPath = Path.Combine(workDir, dbFileName);
        if (File.Exists(dbPath)) File.Delete(dbPath);

        // Seed 1-row table using standard DAO.DBEngine.120
        Type daoType = Type.GetTypeFromProgID("DAO.DBEngine.120", throwOnError: true)!;
        dynamic engDyn = Activator.CreateInstance(daoType)!;
        try
        {
            dynamic db = engDyn.CreateDatabase(dbPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128);
            try
            {
                db.Execute("CREATE TABLE OneRow (ID LONG CONSTRAINT PK_OneRow PRIMARY KEY)", 128);
                db.Execute("INSERT INTO OneRow VALUES (1)", 128);
                db.Close();
            }
            finally
            {
                Marshal.FinalReleaseComObject((object)db);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject((object)engDyn);
        }

        var perLocale = new List<object>();
        string[] recipe = ["clearErrorInfoBefore", "excepinfo", "deferredFill", "errorInfo"];

        foreach (TargetLocale loc in locales)
        {
            int setRes = Native.SetThreadLocale((int)loc.Lcid);
            int curThread = Native.GetThreadLocale();
            var dispatch = new Dispatch((int)loc.Lcid);

            int clsidHr = Native.CLSIDFromProgID("DAO.DBEngine.120", out Guid clsid);
            if (clsidHr < 0) throw new InvalidOperationException($"CLSIDFromProgID failed: {Native.Hr(clsidHr)}");
            int coHr = Native.CoCreateInstance(clsid, 0, Native.ClsCtxInprocServer, Native.IidIDispatch, out nint engPtr);
            if (coHr < 0) throw new InvalidOperationException($"CoCreateInstance failed: {Native.Hr(coHr)}");

            try
            {
                // OpenDatabase(dbPath, false, true)
                _ = dispatch.GetIdsOfNames(engPtr, "OpenDatabase", out int openDisp);
                Variant[] openArgs = [MakeBstrVar(dbPath), new Variant { Vt = 11, I2 = 0 }, new Variant { Vt = 11, I2 = -1 }];
                Dispatch.Outcome openOut;
                try { openOut = dispatch.Invoke(engPtr, openDisp, 1, openArgs, recipe); }
                finally { Native.SysFreeString(openArgs[0].Ptr); }

                if (openOut.Hr < 0 || openOut.ResultObject == 0)
                {
                    perLocale.Add(new { locale = loc.Name, lcid = $"0x{loc.Lcid:X4}", openHr = Native.Hr(openOut.Hr) });
                    continue;
                }

                nint dbPtr = openOut.ResultObject;
                try
                {
                    _ = dispatch.GetIdsOfNames(dbPtr, "OpenRecordset", out int openRsDisp);
                    var evalRows = new List<object>();
                    foreach (string expr in exprs)
                    {
                        string sql = $"SELECT ({expr}) AS R FROM OneRow";
                        Variant[] rsArgs = [MakeBstrVar(sql), new Variant { Vt = 3, I4 = 4 /*dbOpenSnapshot*/ }];
                        Dispatch.Outcome rsOut;
                        try { rsOut = dispatch.Invoke(dbPtr, openRsDisp, 1, rsArgs, recipe); }
                        finally { Native.SysFreeString(rsArgs[0].Ptr); }

                        if (rsOut.Hr < 0 || rsOut.ResultObject == 0)
                        {
                            evalRows.Add(new
                            {
                                expr,
                                openRsHr = Native.Hr(rsOut.Hr),
                                excep = rsOut.ExcepInfo?.Description,
                                scode = rsOut.ExcepInfo?.Scode,
                            });
                            continue;
                        }
                        nint rsPtr = rsOut.ResultObject;
                        try
                        {
                            // rs.Fields(0).Value
                            _ = dispatch.GetIdsOfNames(rsPtr, "Fields", out int fldsDisp);
                            Dispatch.Outcome fldsOut = dispatch.Invoke(rsPtr, fldsDisp, 2, [], recipe);
                            nint fldsPtr = fldsOut.ResultObject;
                            try
                            {
                                _ = dispatch.GetIdsOfNames(fldsPtr, "Item", out int itemDisp);
                                Dispatch.Outcome itemOut = dispatch.Invoke(fldsPtr, itemDisp, 3, [new Variant { Vt = 3, I4 = 0 }], recipe);
                                nint fldPtr = itemOut.ResultObject;
                                try
                                {
                                    _ = dispatch.GetIdsOfNames(fldPtr, "Value", out int valDisp);
                                    Dispatch.Outcome valOut = dispatch.Invoke(fldPtr, valDisp, 2, [], recipe);
                                    evalRows.Add(new
                                    {
                                        expr,
                                        hr = Native.Hr(valOut.Hr),
                                        value = valOut.Result,
                                        excep = valOut.ExcepInfo?.Description,
                                    });
                                }
                                finally
                                {
                                    if (fldPtr != 0) _ = dispatch.ReleaseOwned(fldPtr);
                                }
                            }
                            finally
                            {
                                if (fldsPtr != 0) _ = dispatch.ReleaseOwned(fldsPtr);
                            }
                            _ = dispatch.GetIdsOfNames(rsPtr, "Close", out int closeRsDisp);
                            _ = dispatch.Invoke(rsPtr, closeRsDisp, 1, [], recipe);
                        }
                        finally
                        {
                            _ = dispatch.ReleaseOwned(rsPtr);
                        }
                    }
                    perLocale.Add(new
                    {
                        locale = loc.Name,
                        lcid = $"0x{loc.Lcid:X4}",
                        setThreadLocaleRes = setRes,
                        observedThreadLcid = $"0x{curThread:X4}",
                        results = evalRows,
                    });
                }
                finally
                {
                    _ = dispatch.GetIdsOfNames(dbPtr, "Close", out int closeDbDisp);
                    _ = dispatch.Invoke(dbPtr, closeDbDisp, 1, [], recipe);
                    _ = dispatch.ReleaseOwned(dbPtr);
                }
            }
            finally
            {
                _ = dispatch.ReleaseOwned(engPtr);
            }
        }
        return perLocale;
    }

    // =========================================================================
    // Low-Level Raw VARIANT / Locale Helpers
    // =========================================================================

    private static object CaptureHostAndTargetProfiles()
    {
        var userProfile = new
        {
            userDefaultLocaleName = GetUserDefaultLocaleNameStr(),
            systemDefaultLocaleName = GetSystemDefaultLocaleNameStr(),
            userDefaultLcid = $"0x{Native.GetUserDefaultLCID():X4}",
            systemDefaultLcid = $"0x{GetSystemDefaultLCID():X4}",
            threadLocale = $"0x{Native.GetThreadLocale():X4}",
            ansiCodePage = Native.GetACP(),
            oemCodePage = Native.GetOEMCP(),
            sDecimal = GetLocaleInfoExStr(null, 0x0000000E),
            sThousand = GetLocaleInfoExStr(null, 0x0000000F),
            sShortDate = GetLocaleInfoExStr(null, 0x0000001F),
            sLongDate = GetLocaleInfoExStr(null, 0x00000020),
            sTimeFormat = GetLocaleInfoExStr(null, 0x00001003),
            sCurrency = GetLocaleInfoExStr(null, 0x00000014),
            sMonDecimalSep = GetLocaleInfoExStr(null, 0x00000016),
            sMonThousandSep = GetLocaleInfoExStr(null, 0x00000017),
            iLZero = GetLocaleInfoExStr(null, 0x00000012),
            iNegNumber = GetLocaleInfoExStr(null, 0x00001010),
            iNegCurr = GetLocaleInfoExStr(null, 0x0000001B),
        };

        var targetProfiles = TargetLocales.Select(loc => new
        {
            name = loc.Name,
            lcid = $"0x{loc.Lcid:X4}",
            sDecimal = GetLocaleInfoWStr(loc.Lcid, 0x0000000E),
            sThousand = GetLocaleInfoWStr(loc.Lcid, 0x0000000F),
            sThousandHex = ToUtf16Hex(GetLocaleInfoWStr(loc.Lcid, 0x0000000F)),
            sShortDate = GetLocaleInfoWStr(loc.Lcid, 0x0000001F),
            sCurrency = GetLocaleInfoWStr(loc.Lcid, 0x00000014),
            sMonDecimalSep = GetLocaleInfoWStr(loc.Lcid, 0x00000016),
            sMonThousandSep = GetLocaleInfoWStr(loc.Lcid, 0x00000017),
            sMonThousandSepHex = ToUtf16Hex(GetLocaleInfoWStr(loc.Lcid, 0x00000017)),
            iDate = GetLocaleInfoWStr(loc.Lcid, 0x00000021),
            sList = GetLocaleInfoWStr(loc.Lcid, 0x0000000C),
        }).ToList();

        return new { hostProfile = userProfile, targetLocales = targetProfiles };
    }

    private static object CallVariantChangeTypeFromBstr(string input, uint lcid, ushort flags, ushort targetVt)
    {
        Variant src = MakeBstrVar(input);
        try
        {
            return CallVariantChangeType(&src, lcid, flags, targetVt);
        }
        finally
        {
            if (src.Ptr != 0) Native.SysFreeString(src.Ptr);
        }
    }

    private static object CallVariantChangeType(Variant* src, uint lcid, ushort flags, ushort targetVt)
    {
        Variant dst = default;
        int hr = VariantChangeTypeEx(&dst, src, lcid, flags, targetVt);
        try
        {
            return new { hr = Native.Hr(hr), value = hr >= 0 ? CaptureRawVariant(&dst) : null };
        }
        finally
        {
            _ = Native.VariantClear(&dst);
        }
    }

    private static object RunVarCmp(string name, Variant left, Variant right, uint lcid, uint flags, bool freeLeft = false, bool freeRight = false)
    {
        try
        {
            int hr = VarCmp(&left, &right, lcid, flags);
            string cmpLabel = hr switch
            {
                0 => "VARCMP_LT",
                1 => "VARCMP_EQ",
                2 => "VARCMP_GT",
                3 => "VARCMP_NULL",
                _ => Native.Hr(hr),
            };
            return new { name, hr = Native.Hr(hr), cmp = cmpLabel };
        }
        finally
        {
            if (freeLeft) _ = Native.VariantClear(&left);
            if (freeRight) _ = Native.VariantClear(&right);
        }
    }

    private static object RunBinOp(string name, string op, Variant left, Variant right, bool freeLeft = false, bool freeRight = false)
    {
        Variant res = default;
        try
        {
            int hr = op switch
            {
                "add" => VarAdd(&left, &right, &res),
                "sub" => VarSub(&left, &right, &res),
                "mul" => VarMul(&left, &right, &res),
                "div" => VarDiv(&left, &right, &res),
                "idiv" => VarIdiv(&left, &right, &res),
                "mod" => VarMod(&left, &right, &res),
                _ => throw new ArgumentOutOfRangeException(nameof(op)),
            };
            return new { name, op, hr = Native.Hr(hr), result = hr >= 0 ? CaptureRawVariant(&res) : null };
        }
        finally
        {
            _ = Native.VariantClear(&res);
            if (freeLeft) _ = Native.VariantClear(&left);
            if (freeRight) _ = Native.VariantClear(&right);
        }
    }

    private static object CallVarFormat(Variant* v, string fmt)
    {
        nint bstr = 0;
        int hr;
        fixed (char* pf = fmt)
        {
            hr = VarFormat(v, pf, 0, 0, 0, &bstr);
        }
        try
        {
            return new { hr = Native.Hr(hr), bstr = hr >= 0 ? CaptureBstrObj(bstr) : null };
        }
        finally
        {
            if (bstr != 0) Native.SysFreeString(bstr);
        }
    }

    private static object CallVarFormatNum(Variant* v, int numDig, int incLead, int useParens, int group)
    {
        nint bstr = 0;
        int hr = VarFormatNumber(v, numDig, incLead, useParens, group, 0, &bstr);
        try { return new { hr = Native.Hr(hr), bstr = hr >= 0 ? CaptureBstrObj(bstr) : null }; }
        finally { if (bstr != 0) Native.SysFreeString(bstr); }
    }

    private static object CallVarFormatCurr(Variant* v, int numDig, int incLead, int useParens, int group)
    {
        nint bstr = 0;
        int hr = VarFormatCurrency(v, numDig, incLead, useParens, group, 0, &bstr);
        try { return new { hr = Native.Hr(hr), bstr = hr >= 0 ? CaptureBstrObj(bstr) : null }; }
        finally { if (bstr != 0) Native.SysFreeString(bstr); }
    }

    private static object CallVarFormatPct(Variant* v, int numDig, int incLead, int useParens, int group)
    {
        nint bstr = 0;
        int hr = VarFormatPercent(v, numDig, incLead, useParens, group, 0, &bstr);
        try { return new { hr = Native.Hr(hr), bstr = hr >= 0 ? CaptureBstrObj(bstr) : null }; }
        finally { if (bstr != 0) Native.SysFreeString(bstr); }
    }

    private static object CallVarFormatDt(Variant* v, int namedFmt)
    {
        nint bstr = 0;
        int hr = VarFormatDateTime(v, namedFmt, 0, &bstr);
        try { return new { hr = Native.Hr(hr), bstr = hr >= 0 ? CaptureBstrObj(bstr) : null }; }
        finally { if (bstr != 0) Native.SysFreeString(bstr); }
    }

    private static object CallVarWeekdayName(int day, int abbrev, int firstDay)
    {
        nint bstr = 0;
        int hr = VarWeekdayName(day, abbrev, firstDay, 0, &bstr);
        try { return new { hr = Native.Hr(hr), bstr = hr >= 0 ? CaptureBstrObj(bstr) : null }; }
        finally { if (bstr != 0) Native.SysFreeString(bstr); }
    }

    private static object CallVarMonthName(int month, int abbrev)
    {
        nint bstr = 0;
        int hr = VarMonthName(month, abbrev, 0, &bstr);
        try { return new { hr = Native.Hr(hr), bstr = hr >= 0 ? CaptureBstrObj(bstr) : null }; }
        finally { if (bstr != 0) Native.SysFreeString(bstr); }
    }

    private static object FormatDateResult(int hr, double oa)
    {
        if (hr < 0) return new { hr = Native.Hr(hr) };
        Udate ud = default;
        int hrU = VarUdateFromDate(oa, 0, &ud);
        return new
        {
            hr = Native.Hr(hr),
            oaDate = oa,
            bits = $"0x{BitConverter.DoubleToUInt64Bits(oa):X16}",
            udate = hrU >= 0 ? UdateObj(ud) : null,
        };
    }

    private static object UdateObj(Udate ud) => new
    {
        y = ud.St.Year,
        m = ud.St.Month,
        d = ud.St.Day,
        dow = ud.St.DayOfWeek,
        doy = ud.DayOfYear,
        h = ud.St.Hour,
        min = ud.St.Minute,
        s = ud.St.Second,
        ms = ud.St.Milliseconds,
    };

    private static object CallLcMapStringEx(string localeName, uint flags, string input)
    {
        fixed (char* pLoc = localeName)
        fixed (char* pIn = input)
        {
            int needed = LCMapStringEx(pLoc, flags, pIn, input.Length, null, 0, 0, 0, 0);
            if (needed <= 0)
            {
                return new { ok = false, win32Error = Marshal.GetLastWin32Error() };
            }
            char[] buf = new char[needed];
            fixed (char* pOut = buf)
            {
                int written = LCMapStringEx(pLoc, flags, pIn, input.Length, pOut, buf.Length, 0, 0, 0);
                if (written <= 0)
                {
                    return new { ok = false, win32Error = Marshal.GetLastWin32Error() };
                }
                string res = new(buf, 0, written);
                return new
                {
                    ok = true,
                    len = written,
                    utf16Hex = ToUtf16Hex(res),
                    text = Hashing.IsWellFormedUtf16(res) && !res.Contains('\0') ? res : null,
                };
            }
        }
    }

    private static object RoundTripCodePage(uint codePage, string input)
    {
        fixed (char* pIn = input)
        {
            int usedDef = 0;
            bool allowDefFlag = codePage != 65001;
            int mbLen = WideCharToMultiByte(codePage, 0, pIn, input.Length, null, 0, null, allowDefFlag ? &usedDef : null);
            int mbErr = mbLen == 0 && input.Length > 0 ? Marshal.GetLastWin32Error() : 0;
            byte[] mb = mbLen > 0 ? new byte[mbLen] : [];
            if (mbLen > 0)
            {
                fixed (byte* pMb = mb)
                {
                    usedDef = 0;
                    _ = WideCharToMultiByte(codePage, 0, pIn, input.Length, pMb, mb.Length, null, allowDefFlag ? &usedDef : null);
                }
            }
            string? rtHex = null;
            int wcErr = 0;
            if (mb.Length > 0)
            {
                fixed (byte* pMb = mb)
                {
                    int wcLen = MultiByteToWideChar(codePage, 0, pMb, mb.Length, null, 0);
                    if (wcLen > 0)
                    {
                        char[] wc = new char[wcLen];
                        fixed (char* pWc = wc)
                        {
                            _ = MultiByteToWideChar(codePage, 0, pMb, mb.Length, pWc, wc.Length);
                        }
                        rtHex = ToUtf16Hex(new string(wc));
                    }
                    else
                    {
                        wcErr = Marshal.GetLastWin32Error();
                    }
                }
            }
            return new
            {
                inputHex = ToUtf16Hex(input),
                mbLen = mb.Length,
                mbHex = Convert.ToHexStringLower(mb),
                usedDefaultChar = allowDefFlag ? (bool?)(usedDef != 0) : null,
                wctombErr = mbErr,
                rtUtf16Hex = rtHex,
                mbtowcErr = wcErr,
            };
        }
    }

    private static object DescribeSafeArray(nint psa)
    {
        if (psa == 0) return new { nullPtr = true };
        uint dims = Native.SafeArrayGetDim(psa);
        int vtHr = Native.SafeArrayGetVartype(psa, out ushort vt);
        var bounds = new List<object>();
        for (uint d = 1; d <= dims; d++)
        {
            _ = Native.SafeArrayGetLBound(psa, d, out int lb);
            _ = Native.SafeArrayGetUBound(psa, d, out int ub);
            bounds.Add(new { dim = d, lbound = lb, ubound = ub, count = (long)ub - lb + 1 });
        }
        return new { dims, vt = vtHr >= 0 ? vt : (int?)null, vtName = vtHr >= 0 ? VtTag(vt) : Native.Hr(vtHr), bounds };
    }

    private static object TestVariantClear(string name, Variant* v)
    {
        ushort beforeVt = v->Vt;
        int hr = Native.VariantClear(v);
        return new { name, beforeVt = $"0x{beforeVt:X4}", hr = Native.Hr(hr), afterVt = $"0x{v->Vt:X4}" };
    }

    private static object CaptureRawVariant(Variant* v)
    {
        ushort vt = v->Vt;
        return vt switch
        {
            0 or 1 => new { vt, vtName = VtTag(vt) },
            2 => new { vt, vtName = VtTag(vt), i2 = v->I2 },
            3 => new { vt, vtName = VtTag(vt), i4 = v->I4 },
            4 => new { vt, vtName = VtTag(vt), r4 = v->R4, rawU32 = $"0x{unchecked((uint)v->I4):X8}" },
            5 => new { vt, vtName = VtTag(vt), r8 = double.IsFinite(v->R8) ? (double?)v->R8 : null, rawU64 = $"0x{unchecked((ulong)v->I8):X16}" },
            6 => new { vt, vtName = VtTag(vt), cyScaled = v->I8, rawU64 = $"0x{unchecked((ulong)v->I8):X16}" },
            7 => new { vt, vtName = VtTag(vt), oaDate = double.IsFinite(v->R8) ? (double?)v->R8 : null, rawU64 = $"0x{unchecked((ulong)v->I8):X16}" },
            8 => new { vt, vtName = VtTag(vt), bstr = CaptureBstrObj(v->Ptr) },
            10 => new { vt, vtName = VtTag(vt), scode = Native.Hr(v->I4) },
            11 => new { vt, vtName = VtTag(vt), boolVal = v->I2 },
            14 => new { vt, vtName = VtTag(vt), dec = CaptureDecObj(*(OleDecimal*)v) },
            20 => new { vt, vtName = VtTag(vt), i8 = v->I8.ToString(CultureInfo.InvariantCulture), rawU64 = $"0x{unchecked((ulong)v->I8):X16}" },
            _ => new { vt, vtName = VtTag(vt), rawU64 = $"0x{unchecked((ulong)v->I8):X16}" },
        };
    }

    private static object CaptureBstrObj(nint bstr)
    {
        if (bstr == 0) return new { nullPtr = true, byteLen = 0 };
        uint byteLen = Native.SysStringByteLen(bstr);
        byte[] raw = new byte[byteLen];
        if (byteLen > 0) Marshal.Copy(bstr, raw, 0, (int)byteLen);
        string? text = null;
        if (byteLen % 2 == 0)
        {
            string s = Encoding.Unicode.GetString(raw);
            if (Hashing.IsWellFormedUtf16(s) && !s.Contains('\0')) text = s;
        }
        return new
        {
            byteLen,
            codeUnitLen = byteLen / 2,
            utf16Hex = Convert.ToHexStringLower(raw),
            text,
        };
    }

    private static object CaptureDecObj(OleDecimal d) => new
    {
        sign = d.Sign,
        scale = d.Scale,
        hi = d.Hi32,
        mid = d.Mid32,
        lo = d.Lo32,
        hiHex = $"0x{d.Hi32:X8}",
        midHex = $"0x{d.Mid32:X8}",
        loHex = $"0x{d.Lo32:X8}",
    };

    private static Variant MakeBstrVar(string text) => new() { Vt = 8, Ptr = AllocBstr(text) };

    private static nint AllocBstr(string text)
    {
        fixed (char* p = text)
        {
            return Native.SysAllocStringLen(p, (uint)text.Length);
        }
    }

    private static Variant MakeDecVariant(decimal value)
    {
        OleDecimal od = MakeOleDecimal(value);
        Variant v = default;
        Buffer.MemoryCopy(&od, &v, 16, 16);
        v.Vt = 14;
        return v;
    }

    private static OleDecimal MakeOleDecimal(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        return new OleDecimal
        {
            Reserved = 14,
            Lo32 = unchecked((uint)bits[0]),
            Mid32 = unchecked((uint)bits[1]),
            Hi32 = unchecked((uint)bits[2]),
            Scale = (byte)((bits[3] >> 16) & 0x7F),
            Sign = (bits[3] & unchecked((int)0x80000000)) != 0 ? (byte)0x80 : (byte)0,
        };
    }

    private static string ToUtf16Hex(string s)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(s);
        return Convert.ToHexStringLower(bytes);
    }

    private static string VtTag(ushort vt) => vt switch
    {
        0 => "VT_EMPTY",
        1 => "VT_NULL",
        2 => "VT_I2",
        3 => "VT_I4",
        4 => "VT_R4",
        5 => "VT_R8",
        6 => "VT_CY",
        7 => "VT_DATE",
        8 => "VT_BSTR",
        10 => "VT_ERROR",
        11 => "VT_BOOL",
        12 => "VT_VARIANT",
        14 => "VT_DECIMAL",
        17 => "VT_UI1",
        20 => "VT_I8",
        _ => $"VT_{vt}",
    };

    private static string GetUserDefaultLocaleNameStr()
    {
        char* buf = stackalloc char[128];
        int len = GetUserDefaultLocaleName(buf, 128);
        return len > 1 ? new string(buf, 0, len - 1) : "";
    }

    private static string GetSystemDefaultLocaleNameStr()
    {
        char* buf = stackalloc char[128];
        int len = GetSystemDefaultLocaleName(buf, 128);
        return len > 1 ? new string(buf, 0, len - 1) : "";
    }

    private static string GetLocaleInfoExStr(string? localeName, uint lcType)
    {
        char* buf = stackalloc char[128];
        fixed (char* pLoc = localeName)
        {
            int len = GetLocaleInfoEx(pLoc, lcType, buf, 128);
            return len > 1 ? new string(buf, 0, len - 1) : "";
        }
    }

    private static string GetLocaleInfoWStr(uint lcid, uint lcType)
    {
        char* buf = stackalloc char[128];
        int len = GetLocaleInfoW(lcid, lcType, buf, 128);
        return len > 1 ? new string(buf, 0, len - 1) : "";
    }

    private static JsonElement JsonObj(object value)
    {
        string json = JsonSerializer.Serialize(value);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // =========================================================================
    // Native Structs & P/Invoke Declarations (oleaut32.dll & kernel32.dll)
    // =========================================================================

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct OleDecimal
    {
        [FieldOffset(0)] public ushort Reserved;
        [FieldOffset(2)] public byte Scale;
        [FieldOffset(3)] public byte Sign;
        [FieldOffset(4)] public uint Hi32;
        [FieldOffset(8)] public uint Lo32;
        [FieldOffset(12)] public uint Mid32;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Udate
    {
        public SystemTime St;
        public ushort DayOfYear;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SafeArrayBound
    {
        public uint Elements;
        public int LBound;
    }

    [DllImport("oleaut32.dll")]
    private static extern int VariantChangeTypeEx(Variant* pvargDest, Variant* pvarSrc, uint lcid, ushort wFlags, ushort vt);

    [DllImport("oleaut32.dll")]
    private static extern int VarDecFromStr(char* strIn, uint lcid, uint dwFlags, OleDecimal* pdecOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarBstrFromDec(OleDecimal* pdecIn, uint lcid, uint dwFlags, nint* pbstrOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarCmp(Variant* pvarLeft, Variant* pvarRight, uint lcid, uint dwFlags);

    [DllImport("oleaut32.dll")]
    private static extern int VarAdd(Variant* pvarLeft, Variant* pvarRight, Variant* pvarResult);

    [DllImport("oleaut32.dll")]
    private static extern int VarSub(Variant* pvarLeft, Variant* pvarRight, Variant* pvarResult);

    [DllImport("oleaut32.dll")]
    private static extern int VarMul(Variant* pvarLeft, Variant* pvarRight, Variant* pvarResult);

    [DllImport("oleaut32.dll")]
    private static extern int VarDiv(Variant* pvarLeft, Variant* pvarRight, Variant* pvarResult);

    [DllImport("oleaut32.dll")]
    private static extern int VarIdiv(Variant* pvarLeft, Variant* pvarRight, Variant* pvarResult);

    [DllImport("oleaut32.dll")]
    private static extern int VarMod(Variant* pvarLeft, Variant* pvarRight, Variant* pvarResult);

    [DllImport("oleaut32.dll")]
    private static extern int VarDateFromStr(char* strIn, uint lcid, uint dwFlags, double* pdateOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarUdateFromDate(double dateIn, uint dwFlags, Udate* pudateOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarDateFromUdate(Udate* pudateIn, uint dwFlags, double* pdateOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarFormat(Variant* pvarIn, char* pstrFormat, int iFirstDay, int iFirstWeek, uint dwFlags, nint* pbstrOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarFormatNumber(Variant* pvarIn, int iNumDig, int iIncLead, int iUseParens, int iGroup, uint dwFlags, nint* pbstrOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarFormatCurrency(Variant* pvarIn, int iNumDig, int iIncLead, int iUseParens, int iGroup, uint dwFlags, nint* pbstrOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarFormatPercent(Variant* pvarIn, int iNumDig, int iIncLead, int iUseParens, int iGroup, uint dwFlags, nint* pbstrOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarFormatDateTime(Variant* pvarIn, int iNamedFormat, uint dwFlags, nint* pbstrOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarWeekdayName(int iWeekday, int fAbbrev, int iFirstDay, uint dwFlags, nint* pbstrOut);

    [DllImport("oleaut32.dll")]
    private static extern int VarMonthName(int iMonth, int fAbbrev, uint dwFlags, nint* pbstrOut);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayCopy(nint psa, out nint ppsaOut);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayRedim(nint psa, in SafeArrayBound psaboundNew);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayLock(nint psa);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayUnlock(nint psa);

    [DllImport("oleaut32.dll")]
    private static extern nint SafeArrayCreate(ushort vt, uint cDims, SafeArrayBound* rgsabound);

    [DllImport("kernel32.dll")]
    private static extern int GetUserDefaultLocaleName(char* lpLocaleName, int cchLocaleName);

    [DllImport("kernel32.dll")]
    private static extern int GetSystemDefaultLocaleName(char* lpLocaleName, int cchLocaleName);

    [DllImport("kernel32.dll")]
    private static extern int GetSystemDefaultLCID();

    [DllImport("kernel32.dll")]
    private static extern int GetLocaleInfoEx(char* lpLocaleName, uint lcType, char* lpLCData, int cchData);

    [DllImport("kernel32.dll")]
    private static extern int GetLocaleInfoW(uint locale, uint lcType, char* lpLCData, int cchData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int LCMapStringEx(char* lpLocaleName, uint dwMapFlags, char* lpSrcStr, int cchSrc, char* lpDestStr, int cchDest, nint lpVersionInfo, nint lpReserved, nint sortHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int WideCharToMultiByte(uint codePage, uint dwFlags, char* lpWideCharStr, int cchWideChar, byte* lpMultiByteStr, int cbMultiByte, byte* lpDefaultChar, int* lpUsedDefaultChar);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int MultiByteToWideChar(uint codePage, uint dwFlags, byte* lpMultiByteStr, int cbMultiByte, char* lpWideCharStr, int cchWideChar);
}
