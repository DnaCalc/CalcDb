using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

using Instruction = CalcDb.Expressions.ExpressionProgram.Instruction;

namespace CalcDb.Expressions;

public sealed unsafe partial class ExpressionEvaluator
{
    /// <summary>
    /// Evaluate an expression-layer function call (<see cref="Op.CallFunction"/>). Returns false when it sets
    /// <see cref="LastFailure"/> directly (for named expression-layer refusals); otherwise <paramref name="result"/>
    /// carries the value or kernel failure and <paramref name="booleanTag"/> marks inner VT_BOOL results.
    /// </summary>
    private bool CallFunction(ref int sp, Instruction ins, out ScalarOutcome result, out bool booleanTag, out bool pushed)
    {
        result = default;
        booleanTag = false;
        pushed = false;
        switch (ins.Function)
        {
            case ExprFunction.InStr:
                return InStr(ref sp, ins, out result);
            case ExprFunction.StrComp:
                return StrComp(ref sp, ins, out result);
            case ExprFunction.Switch:
                pushed = true;
                return Switch(ref sp, ins);
            case ExprFunction.Choose:
                pushed = true;
                return Choose(ref sp, ins);
            case ExprFunction.String:
                return StringRepeat(ref sp, ins, dollar: false, out result);
            case ExprFunction.StringDollar:
                return StringRepeat(ref sp, ins, dollar: true, out result);
            case ExprFunction.VarType:
                return EvalVarType(ref sp, out result);
            case ExprFunction.TypeName:
                return EvalTypeName(ref sp, out result);
            case ExprFunction.Space:
                return Space(ref sp, ins, dollar: false, out result);
            case ExprFunction.SpaceDollar:
                return Space(ref sp, ins, dollar: true, out result);
            case ExprFunction.Trim:
                result = Trim(ref sp, ins, left: true, right: true, dollar: false);
                return true;
            case ExprFunction.TrimDollar:
                result = Trim(ref sp, ins, left: true, right: true, dollar: true);
                return true;
            case ExprFunction.LTrim:
                result = Trim(ref sp, ins, left: true, right: false, dollar: false);
                return true;
            case ExprFunction.LTrimDollar:
                result = Trim(ref sp, ins, left: true, right: false, dollar: true);
                return true;
            case ExprFunction.RTrim:
                result = Trim(ref sp, ins, left: false, right: true, dollar: false);
                return true;
            case ExprFunction.RTrimDollar:
                result = Trim(ref sp, ins, left: false, right: true, dollar: true);
                return true;
            case ExprFunction.ChrW:
                result = ChrW(ref sp, ins, dollar: false);
                return true;
            case ExprFunction.ChrWDollar:
                result = ChrW(ref sp, ins, dollar: true);
                return true;
            case ExprFunction.ChrDollar:
                result = ChrDollar(ref sp, ins);
                return true;
            case ExprFunction.Asc:
                return Asc(ref sp, ins, wide: false, out result);
            case ExprFunction.AscW:
                return Asc(ref sp, ins, wide: true, out result);
            case ExprFunction.Sqr:
            case ExprFunction.Exp:
            case ExprFunction.Log:
            case ExprFunction.Sin:
            case ExprFunction.Cos:
            case ExprFunction.Tan:
            case ExprFunction.Atn:
                return MathFunction(ref sp, ins, out result);
            case ExprFunction.CVDate:
                return CVDate(ref sp, ins, out result);
            case ExprFunction.LeftDollar:
            case ExprFunction.RightDollar:
            case ExprFunction.MidDollar:
            case ExprFunction.UCaseDollar:
                result = DollarWrapper(ref sp, ins);
                return true;
            case ExprFunction.LCase:
                result = LowerCase(ref sp, ins, dollar: false);
                return true;
            case ExprFunction.LCaseDollar:
                result = LowerCase(ref sp, ins, dollar: true);
                return true;
            case ExprFunction.LenB:
                result = LenB(ref sp, ins);
                return true;
            case ExprFunction.LeftB:
                result = EdgeBytes(ref sp, ins, fromRight: false);
                return true;
            case ExprFunction.RightB:
                result = EdgeBytes(ref sp, ins, fromRight: true);
                return true;
            case ExprFunction.MidB:
                result = MidBytes(ref sp, ins);
                return true;
            case ExprFunction.InStrB:
                result = InStrB(ref sp, ins);
                return true;
            case ExprFunction.InStrRev:
                return InStrRev(ref sp, ins, out result);
            case ExprFunction.Hex:
                return HexOrOct(ref sp, ins, hex: true, dollar: false, out result);
            case ExprFunction.HexDollar:
                return HexOrOct(ref sp, ins, hex: true, dollar: true, out result);
            case ExprFunction.Oct:
                return HexOrOct(ref sp, ins, hex: false, dollar: false, out result);
            case ExprFunction.OctDollar:
                return HexOrOct(ref sp, ins, hex: false, dollar: true, out result);
            case ExprFunction.IsNumeric:
                booleanTag = true;
                return IsNumeric(ref sp, ins, out result);
            case ExprFunction.IsDate:
                booleanTag = true;
                return IsDate(ref sp, ins, out result);
            case ExprFunction.Replace:
                return Replace(ref sp, ins, out result);
            case ExprFunction.StrReverse:
                result = StrReverse(ref sp, ins);
                return true;
            case ExprFunction.Format:
                return EvalFormat(ref sp, ins, dollar: false, out result);
            case ExprFunction.FormatDollar:
                return EvalFormat(ref sp, ins, dollar: true, out result);
            case ExprFunction.FormatNumber:
            case ExprFunction.FormatCurrency:
            case ExprFunction.FormatPercent:
                return EvalFormatNumeric(ref sp, ins, out result);
            case ExprFunction.FormatDateTime:
                return EvalFormatDateTime(ref sp, ins, out result);
            case ExprFunction.DateAdd:
                result = EvalDateAdd(ref sp, ins);
                return true;
            case ExprFunction.DateDiff:
                result = EvalDateDiff(ref sp, ins);
                return true;
            case ExprFunction.DatePart:
                result = EvalDatePart(ref sp, ins);
                return true;
            case ExprFunction.Weekday:
                result = EvalWeekday(ref sp, ins);
                return true;
            case ExprFunction.WeekdayName:
                result = EvalWeekdayName(ref sp, ins);
                return true;
            case ExprFunction.MonthName:
                result = EvalMonthName(ref sp, ins);
                return true;
            case ExprFunction.Year:
            case ExprFunction.Month:
            case ExprFunction.Day:
            case ExprFunction.Hour:
            case ExprFunction.Minute:
            case ExprFunction.Second:
                result = EvalDateComponent(ref sp, ins);
                return true;
            case ExprFunction.DateValue:
                return EvalDateOrTimeValue(ref sp, ins, timeOnly: false, out result);
            case ExprFunction.TimeValue:
                return EvalDateOrTimeValue(ref sp, ins, timeOnly: true, out result);
            case ExprFunction.TimeSerial:
                result = EvalTimeSerial(ref sp, ins);
                return true;
            case ExprFunction.Date:
                {
                    DateTime now = ExpressionProgram.LocalClock.Value?.Invoke() ?? PortableClock.LocalNow;
                    result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Date, Double = now.Date.ToOADate() });
                    return true;
                }
            case ExprFunction.Now:
                {
                    // evidence/r-wire/expr-clock-random calls 5/10: ACE Now() drops sub-second ticks (whole-second VT_DATE).
                    DateTime now = ExpressionProgram.LocalClock.Value?.Invoke() ?? PortableClock.LocalNow;
                    var wholeSecond = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second);
                    result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Date, Double = wholeSecond.ToOADate() });
                    return true;
                }
            case ExprFunction.Time:
                {
                    // evidence/r-wire/expr-clock-random calls 5/10: ACE Time() drops sub-second ticks (whole-second VT_DATE).
                    DateTime now = ExpressionProgram.LocalClock.Value?.Invoke() ?? PortableClock.LocalNow;
                    var wholeTime = new TimeSpan(now.Hour, now.Minute, now.Second);
                    result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Date, Double = wholeTime.TotalDays });
                    return true;
                }
            case ExprFunction.Timer:
                {
                    // r-expr-1b/info-result-vartype-text-date #184 (VarType=4, TypeName="Single"), r-wire/expr-clock-random
                    // #5/#10 (Single-quantized VT_R8 in SELECT), r-q72-q4 #87/#92 (VT_R4 DefaultValue on Single):
                    // seconds since local midnight as Single (VT_R4).
                    DateTime now = ExpressionProgram.LocalClock.Value?.Invoke() ?? PortableClock.LocalNow;
                    float seconds = (float)now.TimeOfDay.TotalSeconds;
                    result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToUInt32Bits(seconds) });
                    return true;
                }
            case ExprFunction.Rnd:
                result = EvalRnd(ref sp, ins);
                return true;
            case ExprFunction.StrConv:
                result = EvalStrConv(ref sp, ins);
                return true;
            case ExprFunction.AscB:
                result = EvalAscB(ref sp, ins);
                return true;
            case ExprFunction.Str:
                result = EvalStr(ref sp, ins, dollar: false);
                return true;
            case ExprFunction.StrDollar:
                result = EvalStr(ref sp, ins, dollar: true);
                return true;
            case ExprFunction.PPmt:
            case ExprFunction.IPmt:
            case ExprFunction.Pmt:
            case ExprFunction.FV:
            case ExprFunction.PV:
            case ExprFunction.NPer:
            case ExprFunction.Rate:
            case ExprFunction.DDB:
            case ExprFunction.SLN:
            case ExprFunction.SYD:
                result = EvalFinancial(ref sp, ins);
                return true;
            case ExprFunction.Partition:
                result = EvalPartition(ref sp, ins);
                return true;
            case ExprFunction.RGB:
                result = EvalRgb(ref sp, ins);
                return true;
            case ExprFunction.QBColor:
                result = EvalQBColor(ref sp, ins);
                return true;
            case ExprFunction.IMEStatus:
                result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 0 });
                return true;
            case ExprFunction.IsMissing:
                {
                    booleanTag = true;
                    NativeVariant v = _stack[sp - 1].Value;
                    bool isMissing = v.Vt == (ushort)VarType.Error
                        && unchecked((int)v.Int64) == AutomationErrorProjection.MissingSCode;
                    ReleaseArgs(ref sp, sp - 1);
                    result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = isMissing ? 0xFFFF : 0 });
                    return true;
                }
            case ExprFunction.IsObject:
                {
                    booleanTag = true;
                    NativeVariant v = _stack[sp - 1].Value;
                    bool isObject = VarTypes.IsObject((VarType)v.Vt) && !VarTypes.IsArray((VarType)v.Vt);
                    ReleaseArgs(ref sp, sp - 1);
                    result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = isObject ? 0xFFFF : 0 });
                    return true;
                }
            case ExprFunction.GenGUID:
                result = MakeBstr(Guid.NewGuid().ToString("B").ToUpperInvariant());
                return true;
            default:
                LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Function", $"unhandled expression function {ins.Function}");
                return false;
        }
    }

    private static ScalarOutcome MakeBstr(ReadOnlySpan<char> text) =>
        ScalarOutcome.Of(new NativeVariant
        {
            Vt = (ushort)VarType.Bstr,
            Pointer = Bstrs.FromUnits(text.Length, text, static (dst, src) => src.CopyTo(dst)),
        });

    private void ReleaseArgs(ref int sp, int first)
    {
        for (int i = first; i < sp; i++)
        {
            Release(ref _stack[i]);
        }
        sp = first;
    }

    /// <summary>
    /// Evaluate IIf's condition (r-expr-1/d-predicate-consumers, r-expr-1/e-conditional-selection, r-expr-1b/cond-iif-forms):
    /// shares <see cref="TryEvalTruth"/> with WHERE/predicate evaluation.
    /// </summary>
    private bool EvalIIfCondition(ref int sp, int cdblDescriptor, out bool truth)
    {
        truth = false;
        int slotIndex = sp - 1;
        if (_stack[slotIndex].ExtendedDateTimeTag)
        {
            LastFailure = ExpressionFailure.Open(
                ExpressionPhase.Evaluate,
                "NotModelled.ExtendedDateTimeCondition",
                "DATETIME2 value as IIf condition is not recorded");
            Release(ref _stack[slotIndex]);
            sp = slotIndex;
            return false;
        }
        NativeVariant v = _stack[slotIndex].Value;
        try
        {
            return TryEvalTruth(v, _descriptors[cdblDescriptor], "NotModelled.ConditionValue", "IIf condition", predicateOnly: false, out truth);
        }
        finally
        {
            Release(ref _stack[slotIndex]);
            sp = slotIndex;
        }
    }

    /// <summary>
    /// Shared truthiness evaluation for WHERE predicates and IIf conditions (r-expr-1/d-predicate-consumers cac6cb9e52.a1
    /// calls #9..#93, r-expr-1/e-conditional-selection, r-expr-1b/cond-iif-forms): Null and numeric zero are false;
    /// non-zero numbers (including Decimal 2.5) are true; text converts as Double when possible ('0' false, '1' true),
    /// while non-numeric text ('', 'q', 'True') is true (unrecorded 'False' stays refused by name).
    /// </summary>
    private bool TryEvalTruth(in NativeVariant v, in ScalarDescriptor cdblDescriptor, string openName, string openContext, bool predicateOnly, out bool truth)
    {
        truth = false;
        switch ((VarType)v.Vt)
        {
            case VarType.Null:
                truth = false;
                return true;
            case VarType.UI1:
                truth = (byte)v.Int64 != 0;
                return true;
            case VarType.I2 or VarType.Bool:
                truth = (short)v.Int64 != 0;
                return true;
            case VarType.I4:
                truth = (int)v.Int64 != 0;
                return true;
            case VarType.I8 or VarType.Currency:
                if (predicateOnly)
                {
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, openName, $"{openContext} of type {(VarType)v.Vt} is not recorded");
                    return false;
                }
                truth = v.Int64 != 0;
                return true;
            case VarType.R4:
                if (predicateOnly)
                {
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, openName, $"{openContext} of type {(VarType)v.Vt} is not recorded");
                    return false;
                }
                {
                    long bits = v.Int64;
                    truth = *(float*)&bits != 0f;
                    return true;
                }
            case VarType.Date:
                // evidence/r-q129-expr-funcs/scalar-bool-date-coercions-{accdb,mdb} (dv_w_col, dv_w_lit0, dv_w_lit1, dv_iif_col, dv_iif_lit):
                // Date in WHERE / IIf / Switch treats #1899-12-30# (0.0) as False and all other dates as True.
                truth = v.Double != 0.0;
                return true;
            case VarType.R8:
                if (predicateOnly)
                {
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, openName, $"{openContext} of type {(VarType)v.Vt} is not recorded");
                    return false;
                }
                truth = v.Double != 0.0;
                return true;
            case VarType.Decimal:
                {
                    DecimalLayout dl = TargetDeclarations.WindowsX64.Decimal;
                    fixed (NativeVariant* pv = &v)
                    {
                        byte* p = (byte*)pv;
                        truth = *(uint*)(p + dl.High32Offset) != 0 || *(ulong*)(p + dl.Low64Offset) != 0;
                    }
                    return true;
                }
            case VarType.Bstr:
                {
                    ReadOnlySpan<char> s = Bstrs.Chars(v.Pointer);
                    if (predicateOnly)
                    {
                        // evidence/r-q129-expr-funcs/scalar-bool-date-coercions-{accdb,mdb} (bl_eq_0str, bl_eq_00, bl_eq_0d0,
                        // bl_eq_sp0, bl_eq_m0, bl_eq_emp, bl_w_eq_0d0, tv_ops): exact "0" is False; other strings are True.
                        if (s.Trim().Equals("false", StringComparison.OrdinalIgnoreCase))
                        {
                            LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, openName, $"{openContext} string 'False' is not recorded");
                            return false;
                        }
                        truth = !s.SequenceEqual("0");
                        return true;
                    }
                    ScalarOutcome num = ScalarKernel.Apply(cdblDescriptor, v, _active);
                    if (num.Succeeded)
                    {
                        truth = num.Value.Double != 0.0;
                        return true;
                    }
                    if (num.Failure.Kind != ScalarFailureKind.NotModelled && num.Failure.Number == AceError.TypeMismatch)
                    {
                        if (s.Trim().Equals("false", StringComparison.OrdinalIgnoreCase))
                        {
                            LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, openName, $"{openContext} string 'False' is not recorded");
                            return false;
                        }
                        truth = true;
                        return true;
                    }
                    LastFailure = ExpressionFailure.Of(num.Failure);
                    return false;
                }
            default:
                LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, openName, $"{openContext} of type {(VarType)v.Vt} is not recorded");
                return false;
        }
    }

    /// <summary>
    /// Switch(c1, v1, …) (r-expr-1/e-conditional-selection, r-expr-1/e-eager-failures, r-expr-1b/cond-switch-choose-forms):
    /// all arguments are already evaluated eagerly; 0 arguments fails 5 (Invalid procedure call); pairs are tested left-to-right
    /// with Null as false and non-Null converted via CBool (failing 3464 on 'x'), returning the first matching value unconverted
    /// (preserving ownership and BooleanTag), or Null when none match.
    /// </summary>
    private bool Switch(ref int sp, Instruction ins)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        if (n == 0)
        {
            LastFailure = ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.InvalidProcedureCall, ExpressionMessages.Kernel(AceError.InvalidProcedureCall));
            return false;
        }
        try
        {
            int pairs = n / 2;
            for (int i = 0; i < pairs; i++)
            {
                int condIndex = first + (i * 2);
                if (_stack[condIndex].ExtendedDateTimeTag)
                {
                    LastFailure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.ExtendedDateTimeCondition",
                        "DATETIME2 value as Switch condition is not recorded");
                    ReleaseArgs(ref sp, first);
                    return false;
                }
                NativeVariant cond = _stack[condIndex].Value;
                if (cond.Vt == (ushort)VarType.Null)
                {
                    continue;
                }
                ScalarOutcome b = ScalarKernel.Apply(_descriptors[d + i], cond, _active);
                if (!b.Succeeded)
                {
                    LastFailure = ExpressionFailure.Of(b.Failure);
                    ReleaseArgs(ref sp, first);
                    return false;
                }
                if ((short)b.Value.Int64 != 0)
                {
                    int valIndex = first + (i * 2) + 1;
                    Slot chosen = _stack[valIndex].Detach();
                    ReleaseArgs(ref sp, first);
                    _stack[sp] = chosen;
                    sp++;
                    return true;
                }
            }
            ReleaseArgs(ref sp, first);
            _stack[sp] = new Slot { Value = new NativeVariant { Vt = (ushort)VarType.Null } };
            sp++;
            return true;
        }
        catch
        {
            ReleaseArgs(ref sp, first);
            throw;
        }
    }

    /// <summary>
    /// Choose(index, c1, …) (r-expr-1/e-conditional-selection, r-expr-1/e-eager-failures, r-expr-1b/cond-switch-choose-forms):
    /// all arguments are already evaluated eagerly; Null index fails 3464; index converts via CDbl and truncates toward zero
    /// (1.4 -&gt; 1, 1.5 -&gt; 1, 2.5 -&gt; 2); out-of-range (&lt; 1 or &gt; count, including True=-1 and 2147483648) gives Null;
    /// otherwise returns the selected choice unconverted (preserving ownership and BooleanTag).
    /// </summary>
    private bool Choose(ref int sp, Instruction ins)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        try
        {
            if (_stack[first].ExtendedDateTimeTag)
            {
                LastFailure = ExpressionFailure.Open(
                    ExpressionPhase.Evaluate,
                    "NotModelled.ExtendedDateTimeCondition",
                    "DATETIME2 value as Choose index is not recorded");
                ReleaseArgs(ref sp, first);
                return false;
            }
            NativeVariant idx = _stack[first].Value;
            if (idx.Vt == (ushort)VarType.Null)
            {
                LastFailure = ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.TypeMismatch, ExpressionMessages.Kernel(AceError.TypeMismatch));
                ReleaseArgs(ref sp, first);
                return false;
            }
            ScalarOutcome num = ScalarKernel.Apply(_descriptors[d], idx, _active);
            if (!num.Succeeded)
            {
                LastFailure = ExpressionFailure.Of(num.Failure);
                ReleaseArgs(ref sp, first);
                return false;
            }
            double trunc = Math.Truncate(num.Value.Double);
            int choices = n - 1;
            if (double.IsNaN(trunc) || trunc < 1.0 || trunc > choices)
            {
                ReleaseArgs(ref sp, first);
                _stack[sp] = new Slot { Value = new NativeVariant { Vt = (ushort)VarType.Null } };
                sp++;
                return true;
            }
            int pick = first + (int)trunc;
            Slot chosen = _stack[pick].Detach();
            ReleaseArgs(ref sp, first);
            _stack[sp] = chosen;
            sp++;
            return true;
        }
        catch
        {
            ReleaseArgs(ref sp, first);
            throw;
        }
    }

    /// <summary>
    /// String(number, character) and String$(number, character) (r-expr-1b/str-trim-space-string, r-expr-1b/null-propagation-functions,
    /// r-expr-1b/str-len-lenb-forms, r-def-expr-sql/str-stored-case-trim-reverse): Null count fails 3464; negative count fails 5;
    /// Null character gives Null for String (named for String$); empty text character fails 5; text repeats its first UTF-16 unit;
    /// numeric character converts as Long (half-to-even), &gt; 65535 fails 6, takes low byte (mod 256; &gt;= 128 named for code page).
    /// </summary>
    private bool StringRepeat(ref int sp, Instruction ins, bool dollar, out ScalarOutcome result)
    {
        int first = sp - 2;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        try
        {
            NativeVariant countVal = _stack[first].Value;
            if (countVal.Vt == (ushort)VarType.Null)
            {
                // r-expr-1b/null-propagation-functions (String), r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb (String$):
                // Null count fails 3464 for both String and String$.
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                return true;
            }
            ScalarOutcome countConv = ScalarKernel.Apply(_descriptors[d], countVal, _active);
            if (!countConv.Succeeded)
            {
                result = countConv;
                return true;
            }
            int count = (int)countConv.Value.Int64;
            if (count < 0)
            {
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                return true;
            }
            if (count > 65535)
            {
                LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.StringLengthBound", $"String count {count} exceeds recorded bound");
                return false;
            }
            NativeVariant chVal = _stack[first + 1].Value;
            if (chVal.Vt == (ushort)VarType.Null)
            {
                if (dollar)
                {
                    // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 28):
                    // String$(2, Null) fails 94 (Invalid use of Null).
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidUseOfNull, site, ScalarOperation.Mid));
                    return true;
                }
                result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                return true;
            }
            char unit;
            if (chVal.Vt == (ushort)VarType.Bstr)
            {
                ReadOnlySpan<char> s = Bstrs.Chars(chVal.Pointer);
                if (s.IsEmpty)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
                unit = s[0];
            }
            else
            {
                ScalarOutcome codeConv = ScalarKernel.Apply(_descriptors[d + 1], chVal, _active);
                if (!codeConv.Succeeded)
                {
                    result = codeConv;
                    return true;
                }
                int code = (int)codeConv.Value.Int64;
                if (code > 65535)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.Overflow, site, ScalarOperation.Mid));
                    return true;
                }
                if (code < -32768)
                {
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.StringCharCode", $"String character code {code} below -32768 is not recorded");
                    return false;
                }
                int lowByte = code & 0xFF;
                if (lowByte >= 160)
                {
                    // r-expr-1b/str-trim-space-string calls 135, 147 (String(3, -1) = "ÿÿÿ", String(3, True) = "ÿÿÿ"):
                    // bytes 160..255 match CP-1252 / Latin-1 when the locale's ANSI code page is 1252;
                    // bytes 128..159 (where CP-1252 diverges from Latin-1) remain unprobed and refused.
                    if (!ScalarFormat.TryChrCp1252(lowByte, _active.Lcid, out unit))
                    {
                        LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.StringCharCode", $"String character code byte {lowByte} >= 160 depends on code page");
                        return false;
                    }
                }
                else if (lowByte >= 128)
                {
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.StringCharCode", $"String character code byte {lowByte} in 128..159 is not recorded");
                    return false;
                }
                else
                {
                    unit = (char)lowByte;
                }
            }
            result = ScalarOutcome.Of(new NativeVariant
            {
                Vt = (ushort)VarType.Bstr,
                Pointer = Bstrs.FromUnits(count, unit, static (dst, ch) => dst.Fill(ch)),
            });
            return true;
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// Unified ACE inner VARIANT tag classification shared by <see cref="EvalVarType"/> and <see cref="EvalTypeName"/>
    /// (r-wire/expr-literal-tags, r-expr-1b/info-result-vartype-*, r-fix-expr-sql/bigint-stored-arith,
    /// evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb}):
    /// Null=1/"Null", Byte(UI1)=3/"Long", YesNo/BIT(Bool, !BooleanTag)=2/"Integer", CBool/host Bool(BooleanTag)=11/"Boolean",
    /// Integer=2/"Integer", Long=3/"Long", Single=4/"Single", Double=5/"Double", Currency=6/"Currency", Date=7/"Date",
    /// String/GUID/Binary/LongBinary/0x...=8/"String", Decimal=14/"Decimal", BigInt=20/"LongLong".
    /// </summary>
    private static bool TryClassifyVariantTag(in Slot slot, out int varTypeTag, out string? typeName)
    {
        switch ((VarType)slot.Value.Vt)
        {
            case VarType.Null:
                varTypeTag = 1;
                typeName = "Null";
                return true;
            case VarType.UI1:
                // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb &
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (vt_CByte, rs_p_byte):
                // both stored Byte fields and BYTE parameters (VT_UI1) report VarType = 3 and TypeName = "Long".
                varTypeTag = 3;
                typeName = "Long";
                return true;
            case VarType.Bool:
            case VarType.I2:
                if (slot.BooleanTag)
                {
                    varTypeTag = 11;
                    typeName = "Boolean";
                }
                else
                {
                    varTypeTag = 2;
                    typeName = "Integer";
                }
                return true;
            case VarType.I4:
                varTypeTag = 3;
                typeName = "Long";
                return true;
            case VarType.I8:
                varTypeTag = 20;
                typeName = "LongLong";
                return true;
            case VarType.R4:
                varTypeTag = 4;
                typeName = "Single";
                return true;
            case VarType.R8:
                varTypeTag = 5;
                typeName = "Double";
                return true;
            case VarType.Currency:
                varTypeTag = 6;
                typeName = "Currency";
                return true;
            case VarType.Date:
                varTypeTag = 7;
                typeName = "Date";
                return true;
            case VarType.Bstr:
            case VarType.Array | VarType.UI1:
                // r-def-expr-sql/expr-literals-numeric-suffix-radix calls 287, 294 &
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (vt_CBin, vt_CLongBin, vt_CGuid, ex_lit_hex,
                // rs_p_bin_*, rs_p_lbin_*): stored Binary, LongBinary, GUID, 0x... literals, and BINARY/LONGBINARY parameters
                // all report VarType = 8 and TypeName = "String". (Non-Null DATETIME2 is already failed 3071 before this call.)
                varTypeTag = 8;
                typeName = "String";
                return true;
            case VarType.Decimal:
                varTypeTag = 14;
                typeName = "Decimal";
                return true;
            default:
                varTypeTag = -1;
                typeName = null;
                return false;
        }
    }

    /// <summary>
    /// VarType(x) (r-wire/expr-literal-tags, r-wire/expr-conversion-tags, r-wire/expr-error-null-values,
    /// r-expr-1b/info-result-vartype-*, r-q3-sql/iserror-forms, r-fix-expr-sql/bigint-stored-arith,
    /// evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb}): returns VT_I4 with the inner VARIANT tag.
    /// </summary>
    private bool EvalVarType(ref int sp, out ScalarOutcome result)
    {
        int slotIndex = sp - 1;
        Slot slot = _stack[slotIndex];
        result = default;
        try
        {
            if (slot.ExtendedDateTimeTag && slot.Value.Vt != (ushort)VarType.Null)
            {
                // evidence/r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb & r-q129 ac_VarType_CDt2_nn:
                // VarType(D) fails 3071 on non-Null DATETIME2.
                LastFailure = ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.ExpressionTooComplex, AceError.Describe(AceError.ExpressionTooComplex));
                return false;
            }
            if (!TryClassifyVariantTag(in slot, out int tag, out _))
            {
                LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.VarTypeTag", $"VarType of {(VarType)slot.Value.Vt} is not recorded");
                return false;
            }
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)tag });
            return true;
        }
        finally
        {
            Release(ref _stack[slotIndex]);
            sp = slotIndex;
        }
    }

    /// <summary>
    /// TypeName(x) (r-wire/expr-literal-tags, r-wire/expr-conversion-tags, r-wire/expr-error-null-values,
    /// r-expr-1b/info-result-vartype-*, r-q3-sql/iserror-forms, r-fix-expr-sql/bigint-stored-arith,
    /// evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb}): returns VT_BSTR with the inner VARIANT type name.
    /// </summary>
    private bool EvalTypeName(ref int sp, out ScalarOutcome result)
    {
        int slotIndex = sp - 1;
        Slot slot = _stack[slotIndex];
        result = default;
        try
        {
            if (slot.ExtendedDateTimeTag && slot.Value.Vt != (ushort)VarType.Null)
            {
                // evidence/r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb & r-q129 ac_TypeName_CDt2_nn:
                // TypeName(D) fails 3071 on non-Null DATETIME2.
                LastFailure = ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.ExpressionTooComplex, AceError.Describe(AceError.ExpressionTooComplex));
                return false;
            }
            string? name;
            if ((VarType)slot.Value.Vt == VarType.Empty)
            {
                // evidence/r-access-host/generated-module (access-smoke-generated-module.a1.json call 24): TypeName(VT_EMPTY) = "Empty".
                name = "Empty";
            }
            else if (!TryClassifyVariantTag(in slot, out _, out name) || name is null)
            {
                LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.TypeNameTag", $"TypeName of {(VarType)slot.Value.Vt} is not recorded");
                return false;
            }
            result = MakeBstr(name);
            return true;
        }
        finally
        {
            Release(ref _stack[slotIndex]);
            sp = slotIndex;
        }
    }

    /// <summary>
    /// Space(n) and Space$(n) (r-expr-1b/str-trim-space-string, r-expr-1b/null-propagation-functions): Null fails 3464;
    /// count converts as Long (half-to-even; overflow fails 6; non-numeric fails 3464); &lt; 0 fails 5; produces n U+0020 units.
    /// </summary>
    private bool Space(ref int sp, Instruction ins, bool dollar, out ScalarOutcome result)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                // r-expr-1b/null-propagation-functions (Space), r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb (Space$):
                // Null fails 3464 for both Space and Space$.
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                return true;
            }
            ScalarOutcome conv = ScalarKernel.Apply(_descriptors[d], v, _active);
            if (!conv.Succeeded)
            {
                result = conv;
                return true;
            }
            int count = (int)conv.Value.Int64;
            if (count < 0)
            {
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                return true;
            }
            if (count > 65535)
            {
                LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.StringLengthBound", $"Space count {count} exceeds recorded bound");
                return false;
            }
            result = ScalarOutcome.Of(new NativeVariant
            {
                Vt = (ushort)VarType.Bstr,
                Pointer = Bstrs.FromUnits(count, ' ', static (dst, ch) => dst.Fill(ch)),
            });
            return true;
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// Trim/LTrim/RTrim and their $ forms (r-expr-1b/str-trim-space-string, r-expr-1b/null-propagation-functions,
    /// r-def-expr-sql/str-stored-case-trim-reverse, evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb):
    /// strips ONLY U+0020 and U+3000 (not tab, CR, LF, NBSP, or NUL); Null yields Null for non-$ forms and 3464 for $ forms.
    /// </summary>
    private ScalarOutcome Trim(ref int sp, Instruction ins, bool left, bool right, bool dollar)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        ScalarOutcome conv = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                if (!dollar)
                {
                    return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                }
                // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb &
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 9..11, 101-102):
                // Trim$(Null), LTrim$(Null), and RTrim$(Null) all fail 3464.
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
            }
            if (v.Vt != (ushort)VarType.Bstr)
            {
                conv = ScalarKernel.Apply(_descriptors[d], v, _active);
                if (!conv.Succeeded)
                {
                    return conv;
                }
                v = conv.Value;
            }
            ReadOnlySpan<char> s = Bstrs.Chars(v.Pointer);
            int start = 0, end = s.Length;
            if (left)
            {
                while (start < end && s[start] is ' ' or '\u3000')
                {
                    start++;
                }
            }
            if (right)
            {
                while (end > start && s[end - 1] is ' ' or '\u3000')
                {
                    end--;
                }
            }
            return MakeBstr(s[start..end]);
        }
        finally
        {
            conv.Clear();
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// ChrW(n) and ChrW$(n) (r-expr-1b/str-chr-asc-range, r-expr-1b/null-propagation-functions, r-q-wire/feff-accdb-chrw-expr,
    /// evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb):
    /// Null fails 3464 for both ChrW and ChrW$; converts via CLng; -32768..65535 emits one UTF-16 code unit (char)(ushort)n; outside fails 5.
    /// </summary>
    private ScalarOutcome ChrW(ref int sp, Instruction ins, bool dollar)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                // r-expr-1b/null-propagation-functions &
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 25):
                // both ChrW(Null) and ChrW$(Null) fail 3464.
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Chr));
            }
            ScalarOutcome conv = ScalarKernel.Apply(_descriptors[d], v, _active);
            if (!conv.Succeeded)
            {
                return conv;
            }
            int code = (int)conv.Value.Int64;
            if (code is < -32768 or > 65535)
            {
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Chr));
            }
            return ScalarOutcome.Of(new NativeVariant
            {
                Vt = (ushort)VarType.Bstr,
                Pointer = Bstrs.FromUnits(1, (char)(ushort)code, static (dst, ch) => dst[0] = ch),
            });
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// Chr$(n) (r-expr-1b/str-chr-asc-range, r-expr-1b/null-propagation-functions, r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb):
    /// Null fails 3464; converts via CLng; &lt; 0 or &gt; 255 fails 5; 0..127 emits one ASCII unit;
    /// 128..255 maps via Windows-1252 when ACP is 1252 (other code pages name NotModelledCase.ChrCodePage).
    /// </summary>
    private ScalarOutcome ChrDollar(ref int sp, Instruction ins)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                // r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb: Chr$(Null) fails 3464.
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Chr));
            }
            ScalarOutcome conv = ScalarKernel.Apply(_descriptors[d], v, _active);
            if (!conv.Succeeded)
            {
                return conv;
            }
            int code = (int)conv.Value.Int64;
            if (code is < 0 or > 255)
            {
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Chr));
            }
            if (code > 127)
            {
                if (!ScalarFormat.TryChrCp1252(code, _active.Lcid, out char mapped))
                {
                    return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ChrCodePage, site, ScalarOperation.Chr));
                }
                return ScalarOutcome.Of(new NativeVariant
                {
                    Vt = (ushort)VarType.Bstr,
                    Pointer = Bstrs.FromUnits(1, mapped, static (dst, ch) => dst[0] = ch),
                });
            }
            return ScalarOutcome.Of(new NativeVariant
            {
                Vt = (ushort)VarType.Bstr,
                Pointer = Bstrs.FromUnits(1, (char)code, static (dst, ch) => dst[0] = ch),
            });
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// Asc(s) and AscW(s) (r-expr-1b/str-chr-asc-range, r-expr-1b/null-propagation-functions, r-expr-1/inv-string-functions,
    /// r-def-expr-sql/str-stored-length-and-codes): Null fails 3464; non-text converts via CStr; empty string fails 5;
    /// AscW returns signed VT_I2 (short)s[0]; Asc returns VT_I2 for ASCII (0..127) and CP-1252 characters when ACP is 1252,
    /// and names NotModelled.AscCodePage otherwise.
    /// </summary>
    private bool Asc(ref int sp, Instruction ins, bool wide, out ScalarOutcome result)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        ScalarOutcome conv = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Chr));
                return true;
            }
            if (v.Vt != (ushort)VarType.Bstr)
            {
                conv = ScalarKernel.Apply(_descriptors[d], v, _active);
                if (!conv.Succeeded)
                {
                    result = conv;
                    return true;
                }
                v = conv.Value;
            }
            ReadOnlySpan<char> s = Bstrs.Chars(v.Pointer);
            if (s.IsEmpty)
            {
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Chr));
                return true;
            }
            char c = s[0];
            if (!wide && c > 0x7F)
            {
                if (ScalarFormat.TryAscCp1252(c, _active.Lcid, out byte cpCode))
                {
                    result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = cpCode });
                    return true;
                }
                // r-def-expr-sql/str-stored-length-and-codes call 14 (15[0..33].1[1].2):
                // under ACP=1252, non-CP1252 characters map via Windows WideCharToMultiByte(1252, 0, ...) best-fit/default ('?' = 63):
                // lone surrogates/pairs/U+FFFE/U+200B/Kana -> 63, 'Ａ' -> 65, 'Å' -> 197, 'İ' -> 73, 'ı' -> 105.
                if (ScalarFormat.TryChrCp1252(128, _active.Lcid, out _) && TryAscCp1252BestFit(_descriptors[d], c, _active.Lcid, out byte bestFitCode))
                {
                    result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = bestFitCode });
                    return true;
                }
                LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.AscCodePage", $"Asc of non-ASCII U+{(int)c:X4} depends on code page");
                return false;
            }
            short code = (short)c;
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)code });
            return true;
        }
        finally
        {
            conv.Clear();
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// Sqr, Exp, Log, Sin, Cos, Tan, Atn (r-expr-1b/num-sqr-exp-log-trig, r-expr-1b/null-propagation-functions,
    /// r-err-1b/fn-sqr-negative, r-q3-sql/constant-phase, r-q84-ready-gate/switch-arity-and-tan-fv-pv-sln-accdb,
    /// r-q85-ready-gate/sin-cos-tan-bit-exact-and-range-accdb,
    /// r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb,
    /// r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb): returns VT_R8. Null fails 3464 for
    /// Sqr/Exp/Log/Sin/Cos/Tan/Atn. Sqr(&lt; 0) fails 5; Exp overflow fails 6; Log(&lt;= 0) fails 5.
    /// Exp, Log, and Atn use the bit-exact <see cref="MathKernel"/> and Sin, Cos, and Tan use <see cref="TrigKernel"/>
    /// (MIT AMD win-libm SSE2 unfused kernels), with Sin/Cos/Tan refusing non-finite inputs by name and failing 5
    /// (<c>Invalid procedure call</c>) for <c>|x| &gt;= 9.223372E18</c> (<c>0x43DFFFFFFDDAD230</c>).
    /// </summary>
    private bool MathFunction(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 call 115) &
                // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_sqr, na_log, na_exp):
                // Sqr/Exp/Log/Sin/Cos/Tan/Atn on Null all fail ACE 3464 (0x800A0D88).
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.CDbl));
                return true;
            }
            ScalarOutcome conv = ScalarKernel.Apply(_descriptors[d], v, _active);
            if (!conv.Succeeded)
            {
                result = conv;
                return true;
            }
            double x = conv.Value.Double;
            double y;
            switch (ins.Function)
            {
                case ExprFunction.Sqr:
                    if (x < 0.0)
                    {
                        result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.CDbl));
                        return true;
                    }
                    y = x == 0.0 ? 0.0 : Math.Sqrt(x);
                    break;
                case ExprFunction.Exp:
                    y = MathKernel.Exp(x);
                    if (double.IsInfinity(y))
                    {
                        result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.Overflow, site, ScalarOperation.CDbl));
                        return true;
                    }
                    break;
                case ExprFunction.Log:
                    if (x <= 0.0)
                    {
                        result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.CDbl));
                        return true;
                    }
                    y = MathKernel.Log(x);
                    break;
                case ExprFunction.Sin:
                case ExprFunction.Cos:
                case ExprFunction.Tan:
                    if (!double.IsFinite(x))
                    {
                        LastFailure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.TrigNonFiniteInput",
                            $"{ins.Function} of non-finite Double is not recorded");
                        return false;
                    }
                    if (Math.Abs(x) >= TrigKernel.RangeCutoff)
                    {
                        result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.CDbl));
                        return true;
                    }
                    y = ins.Function switch
                    {
                        ExprFunction.Sin => TrigKernel.Sin(x),
                        ExprFunction.Cos => TrigKernel.Cos(x),
                        _ => TrigKernel.Tan(x),
                    };
                    break;
                case ExprFunction.Atn:
                    y = MathKernel.Atn(x);
                    break;
                default:
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Function", $"unhandled math function {ins.Function}");
                    return false;
            }
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = y });
            return true;
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// CVDate(x) (r-expr-1b/sandbox-vba-library #335/#342, r-q3-sql/cdate-bounds, r-expr-1b/info-result-vartype-text-date,
    /// r-expr-1b/meta-conversion-field-types): Null returns VT_NULL (unlike CDate(Null) which fails 3464); non-Null
    /// DATETIME2 has no retained record and refuses explicitly; other non-Null values convert identically to CDate.
    /// </summary>
    private bool CVDate(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        result = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                return true;
            }
            if (_stack[first].ExtendedDateTimeTag)
            {
                LastFailure = ExpressionFailure.Open(
                    ExpressionPhase.Evaluate,
                    "NotModelled.ExtendedDateTimeConversion",
                    "CVDate of non-Null DATETIME2 is not recorded");
                return false;
            }
            result = ScalarKernel.Apply(_descriptors[d], v, _active);
            return true;
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// Left$, Right$, Mid$, UCase$ (r-expr-1/inv-string-functions, r-expr-1b/info-result-vartype-text-date,
    /// evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb,
    /// evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb}):
    /// Null first argument fails 3464 for all four; non-Null delegates to ScalarKernel (<c>Mid$('abc', Null[, 1])</c>
    /// fails 3464 and <c>Mid$('abc', 1, Null)</c> fails 94).
    /// </summary>
    private ScalarOutcome DollarWrapper(ref int sp, Instruction ins)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        try
        {
            NativeVariant a = _stack[first].Value;
            if (a.Vt == (ushort)VarType.Null)
            {
                // r-expr-1/inv-string-functions, r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb, &
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 12..15, 105-106):
                // Left$, Right$, Mid$, and UCase$ on Null first argument all fail 3464.
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, _descriptors[d].Site, _descriptors[d].Operation));
            }
            // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_midd_sn, na_midd_sn1, na_midd_s1n):
            // Mid$('abc', Null[, 1]) fails 3464 and Mid$('abc', 1, Null) fails 94 via ScalarKernel.MidPart.
            return n switch
            {
                1 => ScalarKernel.Apply(_descriptors[d], a, _active),
                2 => ScalarKernel.Apply(_descriptors[d], a, _stack[first + 1].Value, _active),
                _ => ScalarKernel.Apply(_descriptors[d], a, _stack[first + 1].Value, _stack[first + 2].Value, _active),
            };
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// LCase(s) and LCase$(s) (r-expr-1b/null-propagation-functions, r-expr-1b/str-case-folding,
    /// evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb):
    /// ASCII lowers A..Z; non-ASCII uses Windows LCMapStringW (matching ScalarKernel.UpperCase, refusing as
    /// NotModelledCase.NonAsciiCase when the platform library is absent); Null yields Null for LCase and fails 3464 for LCase$.
    /// </summary>
    private ScalarOutcome LowerCase(ref int sp, Instruction ins, bool dollar)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        ScalarOutcome conv = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 16):
                // LCase$(Null) fails 3464.
                return dollar
                    ? ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.UCase))
                    : ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
            }
            if (v.Vt != (ushort)VarType.Bstr)
            {
                conv = ScalarKernel.Apply(_descriptors[d], v, _active);
                if (!conv.Succeeded)
                {
                    return conv;
                }
                v = conv.Value;
            }
            ReadOnlySpan<char> units = Bstrs.Chars(v.Pointer);
            if (!System.Text.Ascii.IsValid(units))
            {
                return ScalarFormat.TryMapCase(units, upper: false, _active.Lcid, out nint mapped)
                    ? ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = mapped })
                    : ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.NonAsciiCase, site, ScalarOperation.UCase));
            }
            return ScalarOutcome.Of(new NativeVariant
            {
                Vt = (ushort)VarType.Bstr,
                Pointer = Bstrs.FromUnits(units.Length, units, static (dst, src) =>
                {
                    for (int i = 0; i < src.Length; i++)
                    {
                        dst[i] = char.ToLowerInvariant(src[i]);
                    }
                }),
            });
        }
        finally
        {
            conv.Clear();
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>LenB(x) (r-expr-1b/str-len-lenb-forms, r-expr-1b/null-propagation-functions): Null -&gt; Null; else UTF-16 byte count (VT_I4).</summary>
    private ScalarOutcome LenB(ref int sp, Instruction ins)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        ScalarOutcome conv = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
            }
            if (v.Vt == (ushort)(VarType.Array | VarType.UI1)
                && _stack[first].StoredFieldTag
                && !_stack[first].ExtendedDateTimeTag
                && !_stack[first].ByteLiteralTag)
            {
                // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1 calls 11-12, 38-39, 66-67, 122-123 ACCDB & 204-205 MDB):
                // LenB(B) on a stored LONGBINARY 0-based 1D VT_ARRAY|VT_UI1 returns its byte count as VT_I4;
                // byte literals (0x...), parameters, DATETIME2 (ExtendedDateTimeTag), and non-zero lower bounds stay refused.
                if (_stack[first].HasBorrowedBytes)
                {
                    return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)_stack[first].BorrowedBytesLength });
                }
                if (v.Pointer == 0
                    || !SafeArrays.TryGetShape(v.Pointer, out (int Lower, int Count)[] shape, out _, out _)
                    || shape.Length != 1
                    || shape[0].Lower != 0)
                {
                    return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.UnsupportedOperandType, _descriptors[d].Site, ScalarOperation.CStr));
                }
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)shape[0].Count });
            }
            if (v.Vt != (ushort)VarType.Bstr)
            {
                conv = ScalarKernel.Apply(_descriptors[d], v, _active);
                if (!conv.Succeeded)
                {
                    return conv;
                }
                v = conv.Value;
            }
            int byteLength = Bstrs.Bytes(v.Pointer).Length;
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)byteLength });
        }
        finally
        {
            conv.Clear();
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// LeftB(s, n) and RightB(s, n) (r-def-expr-sql/expr-bytes-instrb-rightb, r-q4-values/left-bounds, r-q4-values/bounds-2,
    /// evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb,
    /// evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb}):
    /// Null count always fails 3464 (whether first arg is text or Null); else Null text gives Null;
    /// count converts as Long (accepting up to int.MaxValue; &lt; 0 fails 5); slices raw BSTR bytes.
    /// </summary>
    private ScalarOutcome EdgeBytes(ref int sp, Instruction ins, bool fromRight)
    {
        int first = sp - 2;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        ScalarOutcome conv = default;
        try
        {
            NativeVariant sVal = _stack[first].Value;
            NativeVariant nVal = _stack[first + 1].Value;
            if (nVal.Vt == (ushort)VarType.Null)
            {
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 32-33) &
                // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_lb_nn, na_rb_nn):
                // LeftB/RightB with Null count always fail 3464, whether first arg is text or Null.
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Left));
            }
            if (sVal.Vt == (ushort)VarType.Null)
            {
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
            }
            ScalarOutcome nConv = ScalarKernel.Apply(_descriptors[d + 1], nVal, _active);
            if (!nConv.Succeeded)
            {
                return nConv;
            }
            int count = (int)nConv.Value.Int64;
            if (count < 0)
            {
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Left));
            }
            if (sVal.Vt != (ushort)VarType.Bstr)
            {
                conv = ScalarKernel.Apply(_descriptors[d], sVal, _active);
                if (!conv.Succeeded)
                {
                    return conv;
                }
                sVal = conv.Value;
            }
            ReadOnlySpan<byte> bytes = Bstrs.Bytes(sVal.Pointer);
            int take = Math.Min(count, bytes.Length);
            int offset = fromRight ? bytes.Length - take : 0;
            return SliceBytesToBstr(bytes.Slice(offset, take));
        }
        finally
        {
            conv.Clear();
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// MidB(s, start[, length]) (r-def-expr-sql/expr-bytes-instrb-rightb, r-q4-values/bounds-2,
    /// evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb,
    /// evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb}):
    /// Null start always fails 3464 regardless of first/third arg Nullness or arity; else Null text (including
    /// <c>MidB(Null, 1, Null)</c>) gives Null; else Null length fails 94; start &lt; 1 or length &lt; 0 fails 5.
    /// </summary>
    private ScalarOutcome MidBytes(ref int sp, Instruction ins)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        ScalarOutcome conv = default;
        try
        {
            NativeVariant sVal = _stack[first].Value;
            NativeVariant startVal = _stack[first + 1].Value;
            if (startVal.Vt == (ushort)VarType.Null)
            {
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 35) &
                // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_mb_nn, na_mb_nn1, na_mb_ann, na_mb_an):
                // MidB with Null start always fails 3464 regardless of first/third arg Nullness or arity.
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
            }
            if (sVal.Vt == (ushort)VarType.Null)
            {
                // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_mb_n1n):
                // MidB(Null, 1, Null) short-circuits on Null first argument to VT_NULL (matching Mid).
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
            }
            if (n == 3 && _stack[first + 2].Value.Vt == (ushort)VarType.Null)
            {
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 34):
                // MidB('abc', 1, Null) fails 94 (Invalid use of Null).
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidUseOfNull, site, ScalarOperation.Mid));
            }
            ScalarOutcome stConv = ScalarKernel.Apply(_descriptors[d + 1], startVal, _active);
            if (!stConv.Succeeded)
            {
                return stConv;
            }
            int start = (int)stConv.Value.Int64;
            int length = int.MaxValue;
            if (n == 3)
            {
                ScalarOutcome lenConv = ScalarKernel.Apply(_descriptors[d + 2], _stack[first + 2].Value, _active);
                if (!lenConv.Succeeded)
                {
                    return lenConv;
                }
                length = (int)lenConv.Value.Int64;
            }
            if (start < 1 || length < 0)
            {
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
            }
            if (sVal.Vt != (ushort)VarType.Bstr)
            {
                conv = ScalarKernel.Apply(_descriptors[d], sVal, _active);
                if (!conv.Succeeded)
                {
                    return conv;
                }
                sVal = conv.Value;
            }
            ReadOnlySpan<byte> bytes = Bstrs.Bytes(sVal.Pointer);
            int offset = Math.Min(start - 1, bytes.Length);
            int take = Math.Min(length, bytes.Length - offset);
            return SliceBytesToBstr(bytes.Slice(offset, take));
        }
        finally
        {
            conv.Clear();
            ReleaseArgs(ref sp, first);
        }
    }

    private static ScalarOutcome SliceBytesToBstr(ReadOnlySpan<byte> slice)
    {
        if ((slice.Length & 1) == 0)
        {
            return ScalarOutcome.Of(new NativeVariant
            {
                Vt = (ushort)VarType.Bstr,
                Pointer = Bstrs.FromUnits(slice.Length / 2, slice, static (dst, src) => src.CopyTo(MemoryMarshal.AsBytes(dst))),
            });
        }
        using OwnedVariant owned = OwnedVariant.FromBstrBytes(slice);
        return ScalarOutcome.Of(new NativeVariant
        {
            Vt = (ushort)VarType.Bstr,
            Pointer = owned.TransferBstr(),
        });
    }

    /// <summary>
    /// InStrB([start,] string1, string2[, compare]) (r-def-expr-sql/expr-bytes-instrb-rightb,
    /// evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb},
    /// evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb}):
    /// Null compare fails 3464 (before start/string Null checks); Null start fails 94 (even when string1/string2 is Null);
    /// start &lt;= 0 fails 5; validates compare as Long and performs raw UTF-16LE byte search regardless of compare value;
    /// Null string1/string2 yields Null; returns 1-based byte offset as VT_I4 (0 when absent).
    /// </summary>
    private ScalarOutcome InStrB(ref int sp, Instruction ins)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        ScalarOutcome conv1 = default, conv2 = default;
        try
        {
            int start = 1;
            int s1Slot = first, s2Slot = first + 1;
            if (n == 4 && _stack[first + 3].Value.Vt == (ushort)VarType.Null)
            {
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 39) &
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (ib_n1_cmpn) &
                // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_ib_n0n3):
                // Null compare in InStrB always fails 3464 (even when start or string1/string2 is also Null).
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
            }
            if (n >= 3)
            {
                NativeVariant stVal = _stack[first].Value;
                if (stVal.Vt == (ushort)VarType.Null)
                {
                    // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 38),
                    // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (ib_n0_n1), &
                    // evidence/r-q129-expr-funcs/scalar-decimal-and-null-args-{accdb,mdb} (na_ib_n0n2):
                    // Null start in InStrB fails 94 (Invalid use of Null) even when string1 or string2 is Null.
                    return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidUseOfNull, site, ScalarOperation.Mid));
                }
                ScalarOutcome st = ScalarKernel.Apply(_descriptors[d], stVal, _active);
                if (!st.Succeeded)
                {
                    return st;
                }
                start = (int)st.Value.Int64;
                if (start <= 0)
                {
                    return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                }
                s1Slot = first + 1;
                s2Slot = first + 2;
            }
            if (n == 4)
            {
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (ib_cmp2, ib_cmp3, ib_cmpm1):
                // InStrB validates compare as Long and performs raw binary byte search regardless of compare value (-1, 0, 1, 2, 3...).
                ScalarOutcome cm = ScalarKernel.Apply(_descriptors[d + 3], _stack[first + 3].Value, _active);
                if (!cm.Succeeded)
                {
                    return cm;
                }
            }
            NativeVariant v1 = _stack[s1Slot].Value;
            NativeVariant v2 = _stack[s2Slot].Value;
            if (v1.Vt == (ushort)VarType.Null || v2.Vt == (ushort)VarType.Null)
            {
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
            }
            if (v1.Vt != (ushort)VarType.Bstr)
            {
                conv1 = ScalarKernel.Apply(_descriptors[d + 1], v1, _active);
                if (!conv1.Succeeded)
                {
                    return conv1;
                }
                v1 = conv1.Value;
            }
            if (v2.Vt != (ushort)VarType.Bstr)
            {
                conv2 = ScalarKernel.Apply(_descriptors[d + 2], v2, _active);
                if (!conv2.Succeeded)
                {
                    return conv2;
                }
                v2 = conv2.Value;
            }
            ReadOnlySpan<byte> b1 = Bstrs.Bytes(v1.Pointer);
            ReadOnlySpan<byte> b2 = Bstrs.Bytes(v2.Pointer);
            int pos;
            if (b1.Length == 0 || start > b1.Length)
            {
                pos = 0;
            }
            else if (b2.Length == 0)
            {
                pos = start;
            }
            else
            {
                int idx = b1[(start - 1)..].IndexOf(b2);
                pos = idx < 0 ? 0 : start + idx;
            }
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)pos });
        }
        finally
        {
            conv1.Clear();
            conv2.Clear();
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// Hex/Hex$/Oct/Oct$ (r-expr-1b/str-hex-oct-forms, r-expr-1b/null-propagation-functions,
    /// evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb):
    /// Null yields Null for non-$ and fails 94 for $; VT_UI1 formats as 8-bit, VT_I2/VT_BOOL as 16-bit unsigned,
    /// VT_I4 as 32-bit unsigned; other non-BigInt types convert via CDbl, round half-to-even, and format as
    /// unsigned 64-bit strictly below 2^53; Hex (non-$) &gt;= 2^64 fails ACE 6 (Overflow, r-q96 71c347521d.a1 call 131),
    /// while negative non-integer values, negative VT_I8, Hex$/Oct overflow, and [2^53, 2^64) stay NotModelled.HexOctRange.
    /// </summary>
    private bool HexOrOct(ref int sp, Instruction ins, bool hex, bool dollar, out ScalarOutcome result)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 30-31):
                // Hex$(Null) and Oct$(Null) fail 94 (Invalid use of Null).
                result = dollar
                    ? ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidUseOfNull, site, ScalarOperation.CStr))
                    : ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                return true;
            }
            ulong value;
            switch ((VarType)v.Vt)
            {
                case VarType.UI1:
                    value = (byte)v.Int64;
                    break;
                case VarType.I2 or VarType.Bool:
                    value = (ushort)(short)v.Int64;
                    break;
                case VarType.I4:
                    value = (uint)(int)v.Int64;
                    break;
                case VarType.I8:
                    if (hex && !dollar && v.Int64 >= 0)
                    {
                        // evidence/r-def-expr-sql/expr-bigint-stored-compare-convert (call 186[0].1[1].2: Hex(9223372036854775807) -> "7FFFFFFFFFFFFFFF"),
                        // evidence/r-fix-expr-sql/bigint-stored-compare-convert (calls 320[0].1[1].2, 320[1].1[1].2: Hex(9223372036854775807) -> "7FFFFFFFFFFFFFFF", Hex(5) -> "5"):
                        value = (ulong)v.Int64;
                        break;
                    }
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.HexOctRange", "Hex/Oct of BigInt (VT_I8) is not modelled (negative VT_I8, Hex$, and Oct are unrecorded)");
                    return false;
                default:
                    {
                        ScalarOutcome conv = ScalarKernel.Apply(_descriptors[d], v, _active);
                        if (!conv.Succeeded)
                        {
                            result = conv;
                            return true;
                        }
                        double rounded = Math.Round(conv.Value.Double, MidpointRounding.ToEven);
                        if (conv.Value.Double >= 0.0 && rounded < 9007199254740992.0)
                        {
                            value = (ulong)rounded;
                        }
                        else if (hex && !dollar && rounded >= 18446744073709551616.0)
                        {
                            // evidence/r-q96-ready-gate/calcvba-vba-string-date-array-and-error-edges-accdb (71c347521d.a1 call 131):
                            // Hex(1e20) fails ACE 6 (0x800A0006, Overflow).
                            result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.Overflow, _descriptors[d].Site, ScalarOperation.CStr));
                            return true;
                        }
                        else
                        {
                            LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.HexOctRange", $"Hex/Oct operand {rounded} outside recorded range");
                            return false;
                        }
                        break;
                    }
            }
            Span<char> buffer = stackalloc char[24];
            int pos = buffer.Length;
            if (value == 0)
            {
                buffer[--pos] = '0';
            }
            else if (hex)
            {
                const string Digits = "0123456789ABCDEF";
                while (value != 0)
                {
                    buffer[--pos] = Digits[(int)(value & 0xF)];
                    value >>= 4;
                }
            }
            else
            {
                while (value != 0)
                {
                    buffer[--pos] = (char)('0' + (int)(value & 0x7));
                    value >>= 3;
                }
            }
            result = MakeBstr(buffer[pos..]);
            return true;
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// IsNumeric(x) (r-expr-1b/info-isnumeric-isdate-forms, r-expr-1/inv-date-and-info, r-expr-1b/null-propagation-functions):
    /// returns VT_I2 -1/0 with inner BooleanTag=true; Null and Date are 0; numeric and Bool types are -1;
    /// text is -1 when CDbl succeeds under the active locale, 0 when CDbl fails as ACE (NotModelled is propagated);
    /// unrecorded operand tags are refused by name.
    /// </summary>
    private bool IsNumeric(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        result = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (_stack[first].ExtendedDateTimeTag && v.Vt != (ushort)VarType.Null)
            {
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-accdb (ac_IsNumeric_CDt2_nn, ac_IsNumeric_CDt2_n):
                // IsNumeric(CDt2) fails 3071 on non-Null DATETIME2 and returns 0 on Null DATETIME2.
                LastFailure = ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.ExpressionTooComplex, AceError.Describe(AceError.ExpressionTooComplex));
                return false;
            }
            bool ok;
            switch ((VarType)v.Vt)
            {
                case VarType.Null or VarType.Date or (VarType.Array | VarType.UI1):
                    // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (vt_CBin, vt_CLongBin, ex_lit_hex, rs_p_bin_in, rs_p_lbin_in):
                    // Binary, LongBinary, 0x... literals, and BINARY/LONGBINARY parameters return 0.
                    ok = false;
                    break;
                case VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8 or VarType.R4 or VarType.R8 or VarType.Currency or VarType.Decimal or VarType.Bool:
                    ok = true;
                    break;
                case VarType.Bstr:
                    {
                        if (_stack[first].GuidTag)
                        {
                            ok = false;
                            break;
                        }
                        ScalarOutcome conv = ScalarKernel.Apply(_descriptors[d], v, _active);
                        if (!conv.Succeeded && conv.Failure.Kind == ScalarFailureKind.NotModelled)
                        {
                            result = conv;
                            return true;
                        }
                        ok = conv.Succeeded;
                        break;
                    }
                default:
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.IsNumericType", $"IsNumeric of {(VarType)v.Vt} is not recorded");
                    return false;
            }
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = ok ? 0xFFFF : 0 });
            return true;
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// IsDate(x) (r-expr-1b/info-isnumeric-isdate-forms, r-expr-1/inv-date-and-info, r-expr-1b/null-propagation-functions,
    /// evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb}):
    /// returns VT_I2 -1/0 with inner BooleanTag=true; Date is -1; Null, numeric, Bool, Binary, and GUID types are 0;
    /// text is 0 if it parses as a plain number (CDbl succeeds: '45000', '2000' are not dates), else -1 iff CDate succeeds
    /// (NotModelled from CDbl/CDate is propagated); unrecorded operand tags are refused by name.
    /// </summary>
    private bool IsDate(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        result = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (_stack[first].ExtendedDateTimeTag && v.Vt != (ushort)VarType.Null)
            {
                // evidence/r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb & r-q129 ac_IsDate_CDt2_nn:
                // IsDate(D) fails 3071 on non-Null DATETIME2.
                LastFailure = ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.ExpressionTooComplex, AceError.Describe(AceError.ExpressionTooComplex));
                return false;
            }
            bool ok;
            switch ((VarType)v.Vt)
            {
                case VarType.Date:
                    ok = true;
                    break;
                case VarType.Null or VarType.UI1 or VarType.I2 or VarType.I4 or VarType.I8 or VarType.R4 or VarType.R8
                    or VarType.Currency or VarType.Decimal or VarType.Bool or (VarType.Array | VarType.UI1):
                    // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (vt_CBin, vt_CLongBin, ex_lit_hex, rs_p_bin_id, rs_p_lbin_id):
                    // Binary, LongBinary, 0x... literals, and BINARY/LONGBINARY parameters return 0.
                    ok = false;
                    break;
                case VarType.Bstr:
                    {
                        if (_stack[first].GuidTag)
                        {
                            ok = false;
                            break;
                        }
                        ScalarOutcome num = ScalarKernel.Apply(_descriptors[d], v, _active);
                        if (!num.Succeeded && num.Failure.Kind == ScalarFailureKind.NotModelled)
                        {
                            result = num;
                            return true;
                        }
                        if (num.Succeeded)
                        {
                            ok = false;
                            break;
                        }
                        ScalarOutcome dt = ScalarKernel.Apply(_descriptors[d + 1], v, _active);
                        if (!dt.Succeeded && dt.Failure.Kind == ScalarFailureKind.NotModelled)
                        {
                            result = dt;
                            return true;
                        }
                        ok = dt.Succeeded;
                        break;
                    }
                default:
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.IsDateType", $"IsDate of {(VarType)v.Vt} is not recorded");
                    return false;
            }
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = ok ? 0xFFFF : 0 });
            return true;
        }
        finally
        {
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// StrReverse(x) (r-expr-1b/null-propagation-functions, r-def-expr-sql/str-stored-case-trim-reverse):
    /// Null fails 3464; non-text converts via CStr; reverses UTF-16 code units.
    /// </summary>
    private ScalarOutcome StrReverse(ref int sp, Instruction ins)
    {
        int first = sp - 1;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        ScalarOutcome conv = default;
        try
        {
            NativeVariant v = _stack[first].Value;
            if (v.Vt == (ushort)VarType.Null)
            {
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
            }
            if (v.Vt != (ushort)VarType.Bstr)
            {
                conv = ScalarKernel.Apply(_descriptors[d], v, _active);
                if (!conv.Succeeded)
                {
                    return conv;
                }
                v = conv.Value;
            }
            ReadOnlySpan<char> units = Bstrs.Chars(v.Pointer);
            return ScalarOutcome.Of(new NativeVariant
            {
                Vt = (ushort)VarType.Bstr,
                Pointer = Bstrs.FromUnits(units.Length, units, static (dst, src) =>
                {
                    for (int i = 0; i < src.Length; i++)
                    {
                        dst[i] = src[src.Length - 1 - i];
                    }
                }),
            });
        }
        finally
        {
            conv.Clear();
            ReleaseArgs(ref sp, first);
        }
    }

    /// <summary>
    /// Maps a non-ASCII UTF-16 code unit under Windows CP-1252 via <see cref="ScalarFormat.StrConv"/>
    /// (<c>vbFromUnicode = 128</c> / <c>WideCharToMultiByte(1252, 0, ...)</c>, best-fit and <c>'?'</c> = 63 fallback;
    /// <c>r-def-expr-sql/str-stored-length-and-codes</c> call 14).
    /// </summary>
    private static bool TryAscCp1252BestFit(in ScalarDescriptor desc, char c, uint lcid, out byte code)
    {
        code = 0;
        nint singleChar = Bstrs.FromUnits(1, c, static (dst, ch) => dst[0] = ch);
        ScalarOutcome ansi = default;
        try
        {
            ansi = ScalarFormat.StrConv(desc, singleChar, conversion: 128, requestedLcid: 0, defaultLcid: lcid);
            if (!ansi.Succeeded || ansi.Value.Vt != (ushort)VarType.Bstr)
            {
                return false;
            }
            ReadOnlySpan<byte> bytes = Bstrs.Bytes(ansi.Value.Pointer);
            if (bytes.Length != 1)
            {
                return false;
            }
            code = bytes[0];
            return true;
        }
        finally
        {
            ansi.Clear();
            Bstrs.Free(singleChar);
        }
    }

    /// <summary>
    /// Extended <c>Val(x)</c> forms beyond <see cref="ScalarKernel"/>'s base decimal parser
    /// (<c>r-expr-1b/conv-val-forms</c>, <c>evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb</c>):
    /// leading <c>'+'</c>, unsigned <c>&amp;H</c>/<c>&amp;O</c> radix forms with 16-bit/32-bit signed narrowing (and 0.0
    /// on &gt;32-bit radix, non-H/O <c>&amp;</c>, or <c>-&amp;</c>), non-text numeric, Date, VT_BOOL, and VT_I8 arguments,
    /// and Double overflow failing 6. Unrecorded shapes (<c>+&amp;</c>, trailing <c>&amp;</c> suffix, over-long leading-zero
    /// radix, 32-bit octal, VT_UI1/R4/R8/Currency) stay <see cref="NotModelledCase.ValForm"/>.
    /// </summary>
    private ScalarOutcome EvaluateValExtended(in ScalarDescriptor desc, NativeVariant input, bool isExtDt, bool isGuid)
    {
        if (isExtDt || isGuid)
        {
            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
        }
        VarType vt = (VarType)input.Vt;
        if (vt != VarType.Bstr)
        {
            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 191):
            // stored YesNo (VT_BOOL) maps True -> -1.0, False -> 0.0; stored BigInt (VT_I8) maps (double)Int64.
            if (vt == VarType.Bool)
            {
                double bv = unchecked((short)input.Int64) != 0 ? -1.0 : 0.0;
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = bv });
            }
            if (vt == VarType.I8)
            {
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = input.Int64 });
            }
            // r-expr-1b/conv-val-forms calls 87 (Val(12) VT_I4), 91 (Val(1.5) VT_DECIMAL under en-ZA lcid 7177 -> 1.5),
            // 123 (Val(True) VT_I2 -> -1). Unprobed numeric VTs (UI1, R4, R8, Currency) stay NotModelledCase.ValForm.
            if (vt is VarType.I2 or VarType.I4 or VarType.Decimal)
            {
                if (!ScalarDescriptor.TryBind(ScalarOperation.CDbl, desc.Site, 1, OperandContract.Expression, OperandContract.Expression, out ScalarDescriptor cdblDesc, out _))
                {
                    return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                }
                return ScalarKernel.Apply(cdblDesc, input, _active);
            }
            if (vt == VarType.Date)
            {
                if (!ScalarDescriptor.TryBind(ScalarOperation.CStr, desc.Site, 1, OperandContract.Expression, OperandContract.Expression, out ScalarDescriptor cstrDesc, out _))
                {
                    return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                }
                ScalarOutcome asText = ScalarKernel.Apply(cstrDesc, input, _active);
                if (!asText.Succeeded)
                {
                    return asText;
                }
                try
                {
                    return ParseValExtendedText(desc, Bstrs.Chars(asText.Value.Pointer));
                }
                finally
                {
                    asText.Clear();
                }
            }
            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
        }
        return ParseValExtendedText(desc, Bstrs.Chars(input.Pointer));
    }

    private static ScalarOutcome ParseValExtendedText(in ScalarDescriptor desc, ReadOnlySpan<char> source)
    {
        const int MaxUnits = 256;
        Span<char> kept = stackalloc char[MaxUnits];
        int n = 0;
        int digits = 0;
        int mantissaEnd = 0;
        int expDigits = 0;
        // States: 0 = Start, 1 = MantissaInt, 2 = MantissaFrac, 3 = ExpSignOrDigit, 4 = ExpDigits,
        //         5 = RadixPrefix (after '&'), 6 = RadixDigits.
        int state = 0;
        bool hex = false;
        bool radixOverflow = false;
        ulong radixAcc = 0;
        int radixDigits = 0;
        foreach (char ch in source)
        {
            if (ch is ' ' or '\t' or '\n' or '\r')
            {
                continue;
            }
            switch (state)
            {
                case 0:
                    if (ch == '&')
                    {
                        state = 5;
                    }
                    else if (ch is '+' or '-')
                    {
                        kept[n++] = ch;
                        state = 1;
                    }
                    else if (ch == '.')
                    {
                        kept[n++] = '.';
                        state = 2;
                    }
                    else if (char.IsAsciiDigit(ch))
                    {
                        kept[n++] = ch;
                        digits++;
                        state = 1;
                    }
                    else
                    {
                        return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 });
                    }
                    break;
                case 5:
                    if (ch is not ('H' or 'h' or 'O' or 'o'))
                    {
                        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 164):
                        // Val('&X10') = 0.0 (non-H/O character after '&' stops with 0.0).
                        return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 });
                    }
                    hex = ch is 'H' or 'h';
                    state = 6;
                    break;
                case 6:
                    {
                        int digit = hex ? HexDigitValue(ch) : OctalDigitValue(ch);
                        if (digit < 0)
                        {
                            if (ch == '&')
                            {
                                return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                            }
                            goto DoneRadix;
                        }
                        if (!radixOverflow)
                        {
                            radixAcc = (radixAcc * (ulong)(hex ? 16 : 8)) + (ulong)digit;
                            if (radixAcc > 0xFFFFFFFFUL)
                            {
                                radixOverflow = true;
                            }
                        }
                        radixDigits++;
                        break;
                    }
                case 1:
                    if (char.IsAsciiDigit(ch))
                    {
                        if (n == MaxUnits)
                        {
                            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                        }
                        kept[n++] = ch;
                        digits++;
                    }
                    else if (ch == '.')
                    {
                        if (n == MaxUnits)
                        {
                            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                        }
                        kept[n++] = '.';
                        state = 2;
                    }
                    else if (digits > 0 && ch is 'e' or 'E' or 'd' or 'D')
                    {
                        if (n == MaxUnits)
                        {
                            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                        }
                        mantissaEnd = n;
                        kept[n++] = 'E';
                        state = 3;
                    }
                    else if (digits == 0 && ch == '&')
                    {
                        // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 149):
                        // Val('-&HFF') = 0.0; unprobed '+&...' stays NotModelledCase.ValForm.
                        if (kept[0] == '-')
                        {
                            goto DoneScan;
                        }
                        return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                    }
                    else
                    {
                        goto DoneScan;
                    }
                    break;
                case 2:
                    if (char.IsAsciiDigit(ch))
                    {
                        if (n == MaxUnits)
                        {
                            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                        }
                        kept[n++] = ch;
                        digits++;
                    }
                    else if (digits > 0 && ch is 'e' or 'E' or 'd' or 'D')
                    {
                        if (n == MaxUnits)
                        {
                            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                        }
                        mantissaEnd = n;
                        kept[n++] = 'E';
                        state = 3;
                    }
                    else
                    {
                        goto DoneScan;
                    }
                    break;
                case 3:
                    if (ch is '+' or '-')
                    {
                        if (n == MaxUnits)
                        {
                            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                        }
                        kept[n++] = ch;
                        state = 4;
                    }
                    else if (char.IsAsciiDigit(ch))
                    {
                        if (n == MaxUnits)
                        {
                            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                        }
                        kept[n++] = ch;
                        expDigits++;
                        state = 4;
                    }
                    else
                    {
                        goto DoneScan;
                    }
                    break;
                default:
                    if (char.IsAsciiDigit(ch))
                    {
                        if (n == MaxUnits)
                        {
                            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                        }
                        kept[n++] = ch;
                        expDigits++;
                    }
                    else
                    {
                        goto DoneScan;
                    }
                    break;
            }
        }
    DoneRadix:
        if (state == 5)
        {
            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
        }
        if (state == 6)
        {
            if (radixDigits == 0 || radixOverflow)
            {
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 139, 154):
                // Val('&H100000000') = 0.0 and Val('&O40000000000') = 0.0 (>32-bit radix without trailing '&' returns 0.0).
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 });
            }
            if (radixAcc <= 0xFFFFUL)
            {
                int maxShortDigits = hex ? 4 : 6;
                if (radixDigits > maxShortDigits)
                {
                    return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
                }
                double signedShort = unchecked((short)(ushort)radixAcc);
                return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = signedShort });
            }
            // r-expr-1b/conv-val-forms probes 32-bit hex (&H10000..&HFFFFFFFF), not 32-bit octal or >8 leading-zero digits.
            if (!hex || radixDigits > 8)
            {
                return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.ValForm, desc.Site, ScalarOperation.Val));
            }
            double signedInt = unchecked((int)(uint)radixAcc);
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = signedInt });
        }
    DoneScan:
        if (digits == 0)
        {
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 });
        }
        int parseEnd = state >= 3 && expDigits == 0 ? mantissaEnd : n;
        if (!double.TryParse(kept[..parseEnd], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || double.IsInfinity(value))
        {
            // r-expr-1b/conv-val-forms call 119: Val('1E400') fails 6 (Overflow).
            return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.Overflow, desc.Site, ScalarOperation.Val));
        }
        return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = value });
    }

    private static int HexDigitValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'F' => c - 'A' + 10,
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => -1,
    };

    private static int OctalDigitValue(char c) => c is >= '0' and <= '7' ? c - '0' : -1;

    /// <summary>
    /// Extended <c>DateSerial(year, month, day)</c> rules (<c>r-expr-1b/date-serial-edges</c>):
    /// probed two-digit years 0..30 and 99 resolve through the host Gregorian calendar's
    /// <see cref="Calendar.ToFourDigitYear"/> (calls 31, 35, 39, 43, 75, 103, 187), <c>year = -1</c> maps to 1999
    /// (call 87), and dates outside 0100-01-01..9999-12-31 fail 5 (<c>Invalid procedure call</c>; calls 71, 111).
    /// Unbisected 31..98, non-Gregorian calendars, and years &lt; -1 stay refused.
    /// </summary>
    private ScalarOutcome EvaluateDateSerialExtended(in ScalarDescriptor desc, NativeVariant y, NativeVariant m, NativeVariant day)
    {
        if (!ScalarDescriptor.TryBind(ScalarOperation.CInt, desc.Site, 1, OperandContract.Expression, OperandContract.Expression, out ScalarDescriptor cintDesc, out _))
        {
            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.DateOutOfRange, desc.Site, ScalarOperation.DateSerial));
        }
        ScalarOutcome yConv = ScalarKernel.Apply(cintDesc, y, _active);
        if (!yConv.Succeeded)
        {
            return yConv;
        }
        ScalarOutcome mConv = ScalarKernel.Apply(cintDesc, m, _active);
        if (!mConv.Succeeded)
        {
            return mConv;
        }
        ScalarOutcome dConv = ScalarKernel.Apply(cintDesc, day, _active);
        if (!dConv.Succeeded)
        {
            return dConv;
        }
        int year = unchecked((short)yConv.Value.Int64);
        int month = unchecked((short)mConv.Value.Int64);
        int days = unchecked((short)dConv.Value.Int64);
        if (year is >= 0 and <= 99)
        {
            // r-expr-1b/date-serial-edges (calls 31, 35, 39, 43, 75, 103, 187) & r-expr-1/inv-date-and-info:
            // two-digit years 0..30 and 99 are probed under a Gregorian calendar with TwoDigitYearMax in [2030, 2098];
            // unbisected 31..98, non-Gregorian calendars, and unrecognized LCIDs stay NotModelledCase.TwoDigitYear.
            if (year is not ((>= 0 and <= 30) or 99)
                || TryGetGregorianCalendar(_active.Lcid) is not { TwoDigitYearMax: >= 2030 and < 2099 } gregorian)
            {
                return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TwoDigitYear, desc.Site, ScalarOperation.DateSerial));
            }
            year = gregorian.ToFourDigitYear(year);
        }
        else if (year == -1)
        {
            // r-expr-1b/date-serial-edges call 87: DateSerial(-1, 1, 1) -> VT_DATE 36161 (1999-01-01).
            year = 1999;
        }
        else if (year < -1)
        {
            return ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.DateOutOfRange, desc.Site, ScalarOperation.DateSerial));
        }
        long months = ((long)year * 12L) + (month - 1);
        long y0 = months >= 0 ? months / 12L : ((months - 11L) / 12L);
        int m0 = (int)(months - (y0 * 12L)) + 1;
        // OLE Automation date 0 is 1899-12-30; bounds are 0100-01-01 (-657434) and 9999-12-31 (2958465).
        const long OaEpochDays = -25569L;
        const long MinOaDateDays = -657434L;
        const long MaxOaDateDays = 2958465L;
        long serialDays = DaysFromCivil(y0, m0, 1) - OaEpochDays + (days - 1);
        if (serialDays is < MinOaDateDays or > MaxOaDateDays)
        {
            // r-expr-1b/date-serial-edges calls 71 (9999,12,32) and 111 (100,1,-1): fail 5 (Invalid procedure call).
            return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, desc.Site, ScalarOperation.DateSerial));
        }
        return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Date, Double = serialDays });
    }

    private static long DaysFromCivil(long y, int m, int d)
    {
        y -= m <= 2 ? 1 : 0;
        long era = (y >= 0 ? y : y - 399) / 400;
        long yoe = y - (era * 400);
        long doy = ((153 * (m + (m > 2 ? -3 : 9))) + 2) / 5 + d - 1;
        long doe = (yoe * 365) + (yoe / 4) - (yoe / 100) + doy;
        return (era * 146097) + doe - 719468;
    }

    private static GregorianCalendar? TryGetGregorianCalendar(uint lcid)
    {
        int effectiveLcid = lcid == 0 ? 1033 : unchecked((int)lcid);
        try
        {
            return CultureInfo.GetCultureInfo(effectiveLcid).Calendar as GregorianCalendar;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }
}
