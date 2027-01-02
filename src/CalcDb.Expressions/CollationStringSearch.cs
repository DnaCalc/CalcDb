using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

using Instruction = CalcDb.Expressions.ExpressionProgram.Instruction;

namespace CalcDb.Expressions;

public sealed unsafe partial class ExpressionEvaluator
{
    /// <summary>
    /// InStr([start,] string1, string2[, compare]) (r-expr-1b/str-instr-compare-modes, r-expr-1/a-optional-arguments,
    /// r-expr-1b/null-propagation-functions, r-str-ado-act/str-projection,
    /// evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb}, qualified.md R-EXPR-1 EXPR-INVENTORY):
    /// 2 args use start=1 and database text compare; 3 args take (start, s1, s2); 4 args add compare (0 binary, 1/3/4+ text
    /// compare without sharp-s expansion, 2 or &lt;0 error 5, Null fails 3464 before Null start/s1/s2). Null start fails 94;
    /// start &lt;= 0 fails 5; empty s2 on non-empty s1 yields start (even when start &gt; 1073741824); otherwise start &gt; 1073741824
    /// fails 5; Null s1 or s2 yields Null; empty s1 yields 0.
    /// </summary>
    private bool InStr(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        ScalarOutcome conv1 = default, conv2 = default;
        try
        {
            int start = 1;
            int compare = 1;
            int s1Slot = first, s2Slot = first + 1;
            if (n == 4 && _stack[first + 3].Value.Vt == (ushort)VarType.Null)
            {
                // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 call 37),
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (is_cmpnull, is_n1_cmpn, is_n2_cmpn), &
                // InStrB parity (na_ib_n0n3): Null compare in InStr fails 3464 before Null start (94) or Null string1/string2.
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                return true;
            }
            if (n >= 3)
            {
                ScalarOutcome st = ScalarKernel.Apply(_descriptors[d], _stack[first].Value, _active);
                if (!st.Succeeded)
                {
                    result = st;
                    return true;
                }
                start = (int)st.Value.Int64;
                if (start <= 0)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
                s1Slot = first + 1;
                s2Slot = first + 2;
            }
            if (n == 4)
            {
                ScalarOutcome cm = ScalarKernel.Apply(_descriptors[d + 3], _stack[first + 3].Value, _active);
                if (!cm.Succeeded)
                {
                    result = cm;
                    return true;
                }
                compare = (int)cm.Value.Int64;
                // r-expr-1b/str-instr-compare-modes call 19 & evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb}
                // (is_cmp0..is_cmp4, is_cmpm1): compare < 0 or == 2 fails 5; 0 is binary; 1, 3, 4+ use text compare.
                if (compare < 0 || compare == 2)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
            }
            NativeVariant v1 = _stack[s1Slot].Value;
            NativeVariant v2 = _stack[s2Slot].Value;
            if (v1.Vt == (ushort)VarType.Null || v2.Vt == (ushort)VarType.Null)
            {
                result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                return true;
            }
            if (v1.Vt != (ushort)VarType.Bstr)
            {
                conv1 = ScalarKernel.Apply(_descriptors[d + 1], v1, _active);
                if (!conv1.Succeeded)
                {
                    result = conv1;
                    return true;
                }
                v1 = conv1.Value;
            }
            if (v2.Vt != (ushort)VarType.Bstr)
            {
                conv2 = ScalarKernel.Apply(_descriptors[d + 2], v2, _active);
                if (!conv2.Succeeded)
                {
                    result = conv2;
                    return true;
                }
                v2 = conv2.Value;
            }
            ReadOnlySpan<char> s1 = Bstrs.Chars(v1.Pointer);
            ReadOnlySpan<char> s2 = Bstrs.Chars(v2.Pointer);
            int pos;
            if (s1.Length > 0 && s2.Length == 0)
            {
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (is_st2p30p1_e):
                // empty string2 on non-empty string1 returns start even when start > 1073741824.
                pos = start;
            }
            else if (start > 1073741824)
            {
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (is_st2p30p1, is_stimaxm1, is_stimax):
                // start in 1073741825..int.MaxValue fails ACE 5 when string2 is non-empty.
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                return true;
            }
            else if (s1.Length == 0 || start > s1.Length)
            {
                pos = 0;
            }
            else if (compare == 0)
            {
                int idx = s1[(start - 1)..].IndexOf(s2, StringComparison.Ordinal);
                pos = idx < 0 ? 0 : start + idx;
            }
            else if (_active.TextOrder is { } textOrder)
            {
                // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 53-54 Row 3) &
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (is_sharp_c3: InStr(1, 'aß', 'ss', 3) = 0):
                // omitted compare (n < 4) uses database collation ('ß' matches 'ss'), whereas explicit compare >= 1 does not expand 'ß'.
                SharpSMode sharpS = n < 4 ? SharpSMode.Expand : SharpSMode.Skip;
                TextSearchStatus searchStatus = TrySearchText(s1[(start - 1)..], s2, textOrder, isInStr: true, sharpS, out int relPos, out _);
                if (searchStatus == TextSearchStatus.UnrecordedSortOrder)
                {
                    LastFailure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.SortOrder",
                        $"InStr text compare outside recorded non-General repertoire ({textOrder.Identity})");
                    return false;
                }
                if (searchStatus == TextSearchStatus.WidthFold)
                {
                    LastFailure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.InStrWidthFold",
                        "InStr text compare with unrecorded halfwidth/fullwidth fold");
                    return false;
                }
                if (searchStatus == TextSearchStatus.VariableLengthCollation)
                {
                    LastFailure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.InStrVariableLengthCollation",
                        "InStr text compare with variable-length collation equivalence is not recorded");
                    return false;
                }
                pos = searchStatus == TextSearchStatus.Found ? start + relPos : 0;
            }
            else
            {
                result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Mid));
                return true;
            }
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)pos });
            return true;
        }
        finally
        {
            conv1.Clear();
            conv2.Clear();
            for (int i = first; i < sp; i++)
            {
                Release(ref _stack[i]);
            }
            sp = first;
        }
    }

    /// <summary>
    /// InStrRev(stringcheck, stringmatch[, start[, compare]]) (r-expr-1/inv-string-functions call 65-66,
    /// r-expr-1b/null-propagation-functions calls 95, 99, r-expr-1b/info-result-vartype-numeric calls 179-180,
    /// r-expr-1b/str-instr-compare-modes calls 123-171,
    /// evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb fff30e6a54.a1 calls 71-84,
    /// evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} ir_*): 2..4 arguments;
    /// Null stringcheck, stringmatch, start, or compare fails 3464 ("Data type mismatch in criteria expression.");
    /// start = 0, start &lt; -1, or compare &lt; 0 fails 5 ("Invalid procedure call"); start = -1 (default) searches from the end;
    /// start up to int.MaxValue is accepted (start &gt; Len(stringcheck) or empty stringcheck returns 0); empty stringmatch returns
    /// effective start; compare defaults to 1 (text compare), 0 is binary, &gt;= 1 uses host TextOrder. Returns VT_I4 (Long).
    /// </summary>
    private bool InStrRev(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        ScalarOutcome conv1 = default, conv2 = default;
        try
        {
            NativeVariant v1 = _stack[first].Value;
            NativeVariant v2 = _stack[first + 1].Value;
            if (v1.Vt == (ushort)VarType.Null || v2.Vt == (ushort)VarType.Null)
            {
                result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.CStr));
                return true;
            }
            if (v1.Vt != (ushort)VarType.Bstr)
            {
                conv1 = ScalarKernel.Apply(_descriptors[d], v1, _active);
                if (!conv1.Succeeded)
                {
                    result = conv1;
                    return true;
                }
                v1 = conv1.Value;
            }
            if (v2.Vt != (ushort)VarType.Bstr)
            {
                conv2 = ScalarKernel.Apply(_descriptors[d + 1], v2, _active);
                if (!conv2.Succeeded)
                {
                    result = conv2;
                    return true;
                }
                v2 = conv2.Value;
            }
            int start = -1;
            if (n >= 3)
            {
                NativeVariant vStart = _stack[first + 2].Value;
                if (vStart.Vt == (ushort)VarType.Null)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.CLng));
                    return true;
                }
                ScalarOutcome st = ScalarKernel.Apply(_descriptors[d + 2], vStart, _active);
                if (!st.Succeeded)
                {
                    result = st;
                    return true;
                }
                start = (int)st.Value.Int64;
                if (start == 0 || start < -1)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (ir_st2p30..ir_stimax):
                // InStrRev accepts start up to int.MaxValue (returning 0 when start > s1.Length).
            }
            // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 71-83) &
            // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (ir_cmp0..ir_cmp4, ir_cmpm1, ir_cmpnull):
            // omitted compare defaults to 1 (text); 0 is binary; >= 1 uses text compare; < 0 fails 5; Null fails 3464.
            int compare = 1;
            if (n == 4)
            {
                NativeVariant vCompare = _stack[first + 3].Value;
                if (vCompare.Vt == (ushort)VarType.Null)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                    return true;
                }
                ScalarOutcome cm = ScalarKernel.Apply(_descriptors[d + 3], vCompare, _active);
                if (!cm.Succeeded)
                {
                    result = cm;
                    return true;
                }
                compare = (int)cm.Value.Int64;
                if (compare < 0)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
            }
            ReadOnlySpan<char> s1 = Bstrs.Chars(v1.Pointer);
            ReadOnlySpan<char> s2 = Bstrs.Chars(v2.Pointer);
            int pos = 0;
            if (s1.Length == 0 || start > s1.Length)
            {
                pos = 0;
            }
            else
            {
                int effStart = start == -1 ? s1.Length : start;
                if (s2.Length == 0)
                {
                    pos = effStart;
                }
                else
                {
                    ReadOnlySpan<char> slice = s1[..effStart];
                    if (compare == 0)
                    {
                        if (s2.Length <= effStart)
                        {
                            int idx = slice.LastIndexOf(s2, StringComparison.Ordinal);
                            pos = idx < 0 ? 0 : idx + 1;
                        }
                    }
                    else if (_active.TextOrder is { } textOrder)
                    {
                        bool allowWidthMismatch = n < 4 || compare is 1 or 2;
                        bool checkWidthFold = ContainsHalfwidthOrFullwidth(slice) || ContainsHalfwidthOrFullwidth(s2);
                        int sliceVarChars = CountVariableLengthCollationChars(slice);
                        bool needleHasVarChars = ContainsVariableLengthCollationChar(s2);
                        int maxWindow = Math.Max(s2.Length * 3, s2.Length + sliceVarChars);
                        bool isEnUs1033 = textOrder.UsesAsciiWordOrdinalIgnoreCaseEquality;
                        bool hasCompleteRepertoire = textOrder.HasCompleteRepertoire;
                        bool needleIsAsciiWord = isEnUs1033 && IsAsciiWord(s2);
                        bool needleStartsAsciiWord = isEnUs1033 && s2.Length > 0 && IsAsciiWordChar(s2[0]);
                        char needleFirstChar = needleStartsAsciiWord ? s2[0] : '\0';
                        int nearestVarAtOrAfterI = effStart;
                        for (int i = effStart - 1; i >= 0; i--)
                        {
                            char sliceCh = slice[i];
                            if (sliceVarChars > 0 && IsVariableLengthCollationChar(sliceCh))
                            {
                                nearestVarAtOrAfterI = i;
                            }
                            if (needleStartsAsciiWord && IsAsciiWordChar(sliceCh) && !AsciiCharEqualIgnoreCase(sliceCh, needleFirstChar))
                            {
                                continue;
                            }
                            bool hasFixedWindow = i + s2.Length <= effStart;
                            bool exactOrdinalMatch = hasFixedWindow && slice.Slice(i, s2.Length).Equals(s2, StringComparison.Ordinal);
                            // Check variable-length windows before accepting fixedWindow (mirrors TrySearchText)
                            // so trailing zero-weight format chars (e.g. U+00AD, U+FEFF) or s2.Length > effStart
                            // expansions (e.g. InStrRev("ß", "ss")) stay refused as NotModelled.InStrVariableLengthCollation.
                            if (sliceVarChars > 0 || needleHasVarChars)
                            {
                                int limit = ComputeWindowLimit(slice[..effStart], i, s2.Length, maxWindow, hasCompleteRepertoire);
                                if (needleHasVarChars || nearestVarAtOrAfterI < i + limit)
                                {
                                    int startW = exactOrdinalMatch ? s2.Length + 1 : 1;
                                    if (!needleHasVarChars)
                                    {
                                        int minVarW = nearestVarAtOrAfterI - i + 1;
                                        if (minVarW > startW)
                                        {
                                            startW = minVarW;
                                        }
                                    }
                                    for (int w = startW; w <= limit; w++)
                                    {
                                        if (w == s2.Length)
                                        {
                                            continue;
                                        }
                                        ReadOnlySpan<char> window = slice.Slice(i, w);
                                        if (!textOrder.TryCompare(window, s2, out int varCmp))
                                        {
                                            LastFailure = ExpressionFailure.Open(
                                                ExpressionPhase.Evaluate,
                                                "NotModelled.SortOrder",
                                                $"InStrRev text compare outside recorded non-General repertoire ({textOrder.Identity})");
                                            return false;
                                        }
                                        if (varCmp == 0)
                                        {
                                            LastFailure = ExpressionFailure.Open(
                                                ExpressionPhase.Evaluate,
                                                "NotModelled.InStrVariableLengthCollation",
                                                "InStrRev text compare with variable-length collation equivalence is not recorded");
                                            return false;
                                        }
                                    }
                                }
                            }
                            if (hasFixedWindow)
                            {
                                ReadOnlySpan<char> fixedWindow = slice.Slice(i, s2.Length);
                                int cmp;
                                if (exactOrdinalMatch)
                                {
                                    cmp = 0;
                                }
                                else if (!TryCompareEqualFast(textOrder, fixedWindow, s2, isEnUs1033, needleIsAsciiWord, out bool eq))
                                {
                                    LastFailure = ExpressionFailure.Open(
                                        ExpressionPhase.Evaluate,
                                        "NotModelled.SortOrder",
                                        $"InStrRev text compare outside recorded non-General repertoire ({textOrder.Identity})");
                                    return false;
                                }
                                else
                                {
                                    cmp = eq ? 0 : 1;
                                }
                                if (cmp == 0)
                                {
                                    if (checkWidthFold
                                        && (ContainsHalfwidthOrFullwidth(fixedWindow) || ContainsHalfwidthOrFullwidth(s2))
                                        && !exactOrdinalMatch)
                                    {
                                        // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 71-72 Rows 5-6):
                                        // fullwidth/ASCII width mismatch does not match in InStrRev omitted/1/2 text compare (returns 0);
                                        // compare == 3 with fullwidth stays refused as NotModelled.InStrWidthFold.
                                        if (allowWidthMismatch && HasWidthMismatch(fixedWindow, s2))
                                        {
                                            continue;
                                        }
                                        LastFailure = ExpressionFailure.Open(
                                            ExpressionPhase.Evaluate,
                                            "NotModelled.InStrWidthFold",
                                            "InStrRev text compare with halfwidth/fullwidth form is not recorded");
                                        return false;
                                    }
                                    if (i + s2.Length < slice.Length && IsCombiningMark(slice[i + s2.Length]))
                                    {
                                        LastFailure = ExpressionFailure.Open(
                                            ExpressionPhase.Evaluate,
                                            "NotModelled.InStrVariableLengthCollation",
                                            "InStrRev text compare with variable-length collation equivalence is not recorded");
                                        return false;
                                    }
                                    pos = i + 1;
                                    break;
                                }
                            }
                        }
                        if (pos == 0 && needleHasVarChars)
                        {
                            if (!textOrder.TryCompare(s2, ReadOnlySpan<char>.Empty, out int emptyCmp))
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.SortOrder",
                                    $"InStrRev text compare outside recorded non-General repertoire ({textOrder.Identity})");
                                return false;
                            }
                            if (emptyCmp == 0)
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.InStrVariableLengthCollation",
                                    "InStrRev text compare with variable-length collation equivalence is not recorded");
                                return false;
                            }
                        }
                    }
                    else
                    {
                        result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Mid));
                        return true;
                    }
                }
            }
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)pos });
            return true;
        }
        finally
        {
            conv1.Clear();
            conv2.Clear();
            for (int i = first; i < sp; i++)
            {
                Release(ref _stack[i]);
            }
            sp = first;
        }
    }

    /// <summary>
    /// StrComp(string1, string2[, compare]) (r-expr-1b/str-strcomp-and-text-operators, r-expr-1b/null-propagation-functions,
    /// r-expr-1/pat-15-strcomp-selector, r-sort-3b/lg-compare-ops, r-sort-3b/memo-compare-ops,
    /// r-def-expr-sql/str-stored-instr-strcomp): compare=0 is UTF-16 code-unit order (VT_I2 -1/0/1); compare=1 (or omitted)
    /// delegates to the host-supplied <see cref="ExpressionContext.TextOrder"/> (or names
    /// <see cref="NotModelledCase.TextCompareMode"/> when none is supplied); compare=2 or &lt;0 fails 5; Null string1 or
    /// string2 yields Null; compare&gt;2 is named <see cref="NotModelledCase.TextCompareMode"/>.
    /// </summary>
    private bool StrComp(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        ScalarOutcome conv1 = default, conv2 = default;
        try
        {
            int compare = 1;
            if (n == 3)
            {
                NativeVariant cmpArg = _stack[first + 2].Value;
                if (cmpArg.Vt == (ushort)VarType.Null)
                {
                    // r-expr-1/pat-15-strcomp-selector, r-expr-1b/str-strcomp-and-text-operators: Null compare fails 3464.
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Equal));
                    return true;
                }
                ScalarOutcome cm = ScalarKernel.Apply(_descriptors[d + 2], cmpArg, _active);
                if (!cm.Succeeded)
                {
                    result = cm;
                    return true;
                }
                compare = (int)cm.Value.Int64;
                if (compare < 0 || compare == 2)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Equal));
                    return true;
                }
                // r-expr-1b/str-strcomp-and-text-operators call 71 & r-expr-1/pat-15-strcomp-selector call 29: compare=3 uses text compare.
                if (compare > 3)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Equal));
                    return true;
                }
            }
            NativeVariant v1 = _stack[first].Value;
            NativeVariant v2 = _stack[first + 1].Value;
            if (v1.Vt == (ushort)VarType.Null || v2.Vt == (ushort)VarType.Null)
            {
                result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                return true;
            }
            if (v1.Vt != (ushort)VarType.Bstr)
            {
                conv1 = ScalarKernel.Apply(_descriptors[d], v1, _active);
                if (!conv1.Succeeded)
                {
                    result = conv1;
                    return true;
                }
                v1 = conv1.Value;
            }
            if (v2.Vt != (ushort)VarType.Bstr)
            {
                conv2 = ScalarKernel.Apply(_descriptors[d + 1], v2, _active);
                if (!conv2.Succeeded)
                {
                    result = conv2;
                    return true;
                }
                v2 = conv2.Value;
            }
            ReadOnlySpan<char> s1 = Bstrs.Chars(v1.Pointer);
            ReadOnlySpan<char> s2 = Bstrs.Chars(v2.Pointer);
            int cmp;
            if (compare == 0)
            {
                cmp = s1.SequenceCompareTo(s2);
            }
            else if (_active.TextOrder is { } textOrder)
            {
                // r-expr-1b/str-strcomp-and-text-operators (StrComp(Chr(0), '', 1) = 1),
                // r-def-expr-sql/str-self-join-equality-classes (#21: "" matches only "", never "\0"/"\uFFFE"/"\u00AD"/"\u200B"):
                // empty vs non-empty orders empty first before collation/NUL stripping.
                if (s1.IsEmpty && s2.IsEmpty)
                {
                    cmp = 0;
                }
                else if (s1.IsEmpty)
                {
                    cmp = -1;
                }
                else if (s2.IsEmpty)
                {
                    cmp = 1;
                }
                else if (s1.IndexOf('\0') >= 0 || s2.IndexOf('\0') >= 0)
                {
                    // r-def-expr-sql/str-stored-instr-strcomp (#5805, #5820, #7411, #7426) and
                    // r-def-expr-sql/str-self-join-equality-classes (#21): in non-empty StrComp text compare,
                    // U+0000 is ignored (zero collation weight), so "a\0" == "a", "\0a" == "a", "\0" == "\uFFFE".
                    ReadOnlySpan<char> c1 = StripNuls(s1, stackalloc char[256], out char[]? rented1);
                    ReadOnlySpan<char> c2 = StripNuls(s2, stackalloc char[256], out char[]? rented2);
                    _ = rented1;
                    _ = rented2;
                    if (!textOrder.TryCompare(c1, c2, out cmp))
                    {
                        LastFailure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.SortOrder",
                            $"StrComp database compare outside recorded non-General repertoire ({textOrder.Identity})");
                        return false;
                    }
                }
                else if (!textOrder.TryCompare(s1, s2, out cmp))
                {
                    LastFailure = ExpressionFailure.Open(
                        ExpressionPhase.Evaluate,
                        "NotModelled.SortOrder",
                        $"StrComp database compare outside recorded non-General repertoire ({textOrder.Identity})");
                    return false;
                }
            }
            else
            {
                result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Equal));
                return true;
            }
            short answer = cmp < 0 ? (short)-1 : cmp > 0 ? (short)1 : (short)0;
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)answer });
            return true;
        }
        finally
        {
            conv1.Clear();
            conv2.Clear();
            for (int i = first; i < sp; i++)
            {
                Release(ref _stack[i]);
            }
            sp = first;
        }
    }

    private static ReadOnlySpan<char> StripNuls(ReadOnlySpan<char> input, Span<char> scratch, out char[]? heap)
    {
        heap = null;
        if (input.IndexOf('\0') < 0)
        {
            return input;
        }
        Span<char> dest = input.Length <= scratch.Length
            ? scratch
            : (heap = new char[input.Length]);
        int written = 0;
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] != '\0')
            {
                dest[written++] = input[i];
            }
        }
        return dest[..written];
    }

    private static bool IsHalfwidthOrFullwidth(char c) => c is >= '\uFF00' and <= '\uFFEF';

    private static bool IsFullwidthAscii(char c) => c is >= '\uFF01' and <= '\uFF5E';

    private static bool IsPrintableAscii(char c) => c is >= '\x21' and <= '\x7E';

    private static bool HasWidthMismatch(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }
        for (int i = 0; i < a.Length; i++)
        {
            if ((IsFullwidthAscii(a[i]) && IsPrintableAscii(b[i]))
                || (IsPrintableAscii(a[i]) && IsFullwidthAscii(b[i])))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsHalfwidthOrFullwidth(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (IsHalfwidthOrFullwidth(c))
            {
                return true;
            }
        }
        return false;
    }

    private enum TextSearchStatus : byte
    {
        NotFound = 0,
        Found = 1,
        UnrecordedSortOrder = 2,
        VariableLengthCollation = 3,
        WidthFold = 4,
    }

    private enum SharpSMode : byte
    {
        Refuse = 0,
        Expand = 1,
        Skip = 2,
    }

    private static bool IsCombiningMark(char c) =>
        c >= '\u0300'
        && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) is
            System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.SpacingCombiningMark
            or System.Globalization.UnicodeCategory.EnclosingMark;

    private static bool IsExpandingLigatureChar(char c) =>
        c switch
        {
            '\u00DF' // ß (nonzero weight in General/GeneralLegacy; ẞ U+1E9E is Ignored and classified below)
                or '\u00E6' or '\u00C6' // æ / Æ
                or '\u0153' or '\u0152' // œ / Œ
                or '\u0133' or '\u0132' // ĳ / Ĳ
                or '\u00FE' or '\u00DE' // þ / Þ
                or '\u00E5' or '\u00C5' or '\u212B' // å / Å / Å (Danish/Norwegian aa contraction)
                or (>= '\uFB00' and <= '\uFB06') // Latin ligatures ﬀ..ﬆ
                or (>= '\u01C4' and <= '\u01CC') // Ǆ..ǌ
                or (>= '\u01F1' and <= '\u01F3') // Ǳ..ǳ
                => true,
            _ => false,
        };

    private static bool IsIgnorableOrCombiningCollationChar(char c) =>
        c switch
        {
            '\u1E9E' // ẞ (Ignored in General / General Legacy sort tables)
                or '\u00AD' // soft hyphen (ignorable)
                or (>= '\u200B' and <= '\u200F') // zero-width / directional format controls
                or '\u2060' or '\uFEFF' // word joiner / BOM (ignorable)
                or '\x7F' => true,
            > '\0' and < '\x20' when c is not ('\t' or '\n' or '\r') => true,
            _ => IsCombiningMark(c),
        };

    private static bool IsVariableLengthCollationChar(char c) =>
        IsExpandingLigatureChar(c) || IsIgnorableOrCombiningCollationChar(c);

    private static int CountVariableLengthCollationChars(ReadOnlySpan<char> s)
    {
        int count = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (IsVariableLengthCollationChar(s[i]))
            {
                count++;
            }
        }
        return count;
    }

    private static int NextVariableLengthCollationChar(ReadOnlySpan<char> s, int from)
    {
        for (int i = from; i < s.Length; i++)
        {
            if (IsVariableLengthCollationChar(s[i]))
            {
                return i;
            }
        }
        return s.Length;
    }

    /// <summary>
    /// Upper bound on candidate window length starting at <paramref name="start"/> in <paramref name="slice"/>.
    /// For non-en-US-1033 collations (which may refuse unrecorded characters during <c>TryCompare</c>), preserves the
    /// exact <paramref name="fallbackMaxWindow"/> horizon (B2). For verified en-US 1033 collations, counts up to
    /// <c>3 * needleLength</c> non-ignorable, non-combining units plus any interspersed/trailing ignorable/combining
    /// units (handling both expanding ligatures and zero-weight characters together without O(L^2) scans; B1).
    /// </summary>
    private static int ComputeWindowLimit(ReadOnlySpan<char> slice, int start, int needleLength, int fallbackMaxWindow, bool isEnUs1033)
    {
        int maxPossible = Math.Min(slice.Length - start, fallbackMaxWindow);
        if (!isEnUs1033)
        {
            return maxPossible;
        }
        int maxNonIgnorable = needleLength * 3;
        int nonIgnorable = 0;
        int w = 0;
        while (w < maxPossible)
        {
            char c = slice[start + w];
            if (!IsIgnorableOrCombiningCollationChar(c) && c != '\0')
            {
                if (nonIgnorable >= maxNonIgnorable)
                {
                    break;
                }
                nonIgnorable++;
            }
            w++;
        }
        return w;
    }

    private static bool IsAsciiWordChar(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';

    private static bool AsciiCharEqualIgnoreCase(char a, char b) =>
        a == b || ((a | 0x20) == (b | 0x20) && (uint)((a | 0x20) - 'a') <= ('z' - 'a'));

    private static bool IsAsciiWord(ReadOnlySpan<char> s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (!IsAsciiWordChar(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryCompareEqualFast(
        TextCollation textOrder,
        ReadOnlySpan<char> a,
        ReadOnlySpan<char> b,
        bool isEnUs1033,
        bool bIsAsciiWord,
        out bool equal)
    {
        if (isEnUs1033 && bIsAsciiWord && a.Length == b.Length && IsAsciiWord(a))
        {
            equal = a.Equals(b, StringComparison.OrdinalIgnoreCase);
            return true;
        }
        if (!textOrder.TryCompare(a, b, out int cmp))
        {
            equal = false;
            return false;
        }
        equal = cmp == 0;
        return true;
    }

    /// <summary>Pack a 1..4 UTF-16 character window into a single <see cref="ulong"/> key for zero-allocation miss memoization (Wave 22D).</summary>
    private static ulong PackShortWindow(ReadOnlySpan<char> window)
    {
        ulong packed = window[0];
        if (window.Length > 1) packed |= (ulong)window[1] << 16;
        if (window.Length > 2) packed |= (ulong)window[2] << 32;
        if (window.Length > 3) packed |= (ulong)window[3] << 48;
        return packed;
    }

    private static bool ContainsVariableLengthCollationChar(ReadOnlySpan<char> s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (IsVariableLengthCollationChar(s[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static TextSearchStatus TrySearchText(
        ReadOnlySpan<char> slice,
        ReadOnlySpan<char> needle,
        TextCollation textOrder,
        bool isInStr,
        SharpSMode sharpS,
        out int matchIndex,
        out int matchLength) =>
        TrySearchText(
            slice,
            needle,
            textOrder,
            isInStr,
            sharpS,
            CountVariableLengthCollationChars(slice),
            ContainsVariableLengthCollationChar(needle),
            ContainsHalfwidthOrFullwidth(slice) || ContainsHalfwidthOrFullwidth(needle),
            out matchIndex,
            out matchLength);

    private static TextSearchStatus TrySearchText(
        ReadOnlySpan<char> slice,
        ReadOnlySpan<char> needle,
        TextCollation textOrder,
        bool isInStr,
        SharpSMode sharpS,
        int sliceVarChars,
        bool needleHasVarChars,
        bool checkWidthFold,
        out int matchIndex,
        out int matchLength,
        int initialNextVarOffset = -1)
    {
        matchIndex = -1;
        matchLength = 0;
        bool isEnUs1033 = textOrder.UsesAsciiWordOrdinalIgnoreCaseEquality;
        bool hasCompleteRepertoire = textOrder.HasCompleteRepertoire;
        bool needleIsAsciiWord = isEnUs1033 && IsAsciiWord(needle);
        bool needleStartsAsciiWord = isEnUs1033 && needle.Length > 0 && IsAsciiWordChar(needle[0]);
        char needleFirstChar = needleStartsAsciiWord ? needle[0] : '\0';
        if (sliceVarChars == 0 && !needleHasVarChars)
        {
            for (int i = 0; i + needle.Length <= slice.Length; i++)
            {
                if (needleStartsAsciiWord && IsAsciiWordChar(slice[i]) && !AsciiCharEqualIgnoreCase(slice[i], needleFirstChar))
                {
                    continue;
                }
                ReadOnlySpan<char> fixedWindow = slice.Slice(i, needle.Length);
                if (!TryCompareEqualFast(textOrder, fixedWindow, needle, isEnUs1033, needleIsAsciiWord, out bool eq))
                {
                    return TextSearchStatus.UnrecordedSortOrder;
                }
                if (eq)
                {
                    if (checkWidthFold
                        && (ContainsHalfwidthOrFullwidth(fixedWindow) || ContainsHalfwidthOrFullwidth(needle))
                        && !fixedWindow.Equals(needle, StringComparison.Ordinal))
                    {
                        // r-def-expr-sql/str-stored-case-trim-reverse call 50[19] (line 3407):
                        // Replace('\uFF21', 'a', 'X') leaves '\uFF21' unchanged (width mismatch is not a match).
                        if (HasWidthMismatch(fixedWindow, needle))
                        {
                            continue;
                        }
                        return TextSearchStatus.WidthFold;
                    }
                    matchIndex = i;
                    matchLength = needle.Length;
                    return TextSearchStatus.Found;
                }
            }
            return TextSearchStatus.NotFound;
        }

        int maxWindow = Math.Max(needle.Length * 3, needle.Length + sliceVarChars);
        int nextVarIdx = sliceVarChars == 0
            ? slice.Length
            : initialNextVarOffset >= 0
                ? Math.Min(initialNextVarOffset, slice.Length)
                : NextVariableLengthCollationChar(slice, 0);

        // Wave 22D: pre-encode needle once per search and memoize up to 4 recently seen short (1..4 char)
        // non-matching windows so runs of expanding ligatures (e.g. repeated 'ß') skip redundant key encodings.
        DatabaseCollation? dbCollation = textOrder as DatabaseCollation;
        Span<byte> needleKeyBuf = stackalloc byte[2048];
        int needleKeyLen = 0;
        bool hasNeedleKey = dbCollation is { Sort: not null }
            && needle.Length > 0
            && needle.Length <= 256
            && dbCollation.TryEncodeWholeKey(needle, needleKeyBuf, out needleKeyLen);
        ReadOnlySpan<byte> needleKey = hasNeedleKey ? needleKeyBuf[..needleKeyLen] : default;
        Span<ulong> missKeys = stackalloc ulong[4];
        Span<byte> missLens = stackalloc byte[4];
        int missCount = 0;
        int missNext = 0;

        for (int i = 0; i < slice.Length; i++)
        {
            if (needleStartsAsciiWord && IsAsciiWordChar(slice[i]) && !AsciiCharEqualIgnoreCase(slice[i], needleFirstChar))
            {
                continue;
            }
            if (nextVarIdx < i)
            {
                nextVarIdx = NextVariableLengthCollationChar(slice, i);
            }
            int limit = ComputeWindowLimit(slice, i, needle.Length, maxWindow, hasCompleteRepertoire);
            bool hasFixedWindow = i + needle.Length <= slice.Length;
            bool exactOrdinalMatch = hasFixedWindow && slice.Slice(i, needle.Length).Equals(needle, StringComparison.Ordinal);

            // Check longer windows first (or all w != needle.Length when not an exact ordinal match at i)
            // so exact identity matches such as InStr("a\u00AD", "a\u00AD") are not spuriously rejected by a shorter prefix window.
            if (needleHasVarChars || nextVarIdx < i + limit)
            {
                int startW = exactOrdinalMatch ? needle.Length + 1 : 1;
                if (!needleHasVarChars)
                {
                    int minVarW = nextVarIdx - i + 1;
                    if (minVarW > startW)
                    {
                        startW = minVarW;
                    }
                }
                for (int w = startW; w <= limit; w++)
                {
                    if (w == needle.Length)
                    {
                        continue;
                    }
                    ReadOnlySpan<char> window = slice.Slice(i, w);
                    bool cacheable = w is >= 1 and <= 4;
                    ulong packed = 0;
                    if (cacheable)
                    {
                        packed = PackShortWindow(window);
                        bool cachedMiss = false;
                        for (int m = 0; m < missCount; m++)
                        {
                            if (missLens[m] == (byte)w && missKeys[m] == packed)
                            {
                                cachedMiss = true;
                                break;
                            }
                        }
                        if (cachedMiss)
                        {
                            continue;
                        }
                    }
                    int varCmp;
                    bool cmpOk = hasNeedleKey
                        ? dbCollation!.TryCompareWithEncodedRight(window, needleKey, out varCmp)
                        : textOrder.TryCompare(window, needle, out varCmp);
                    if (!cmpOk)
                    {
                        return TextSearchStatus.UnrecordedSortOrder;
                    }
                    if (varCmp != 0)
                    {
                        if (cacheable)
                        {
                            missKeys[missNext] = packed;
                            missLens[missNext] = (byte)w;
                            missNext = (missNext + 1) & 3;
                            if (missCount < 4)
                            {
                                missCount++;
                            }
                        }
                        continue;
                    }
                    // varCmp == 0:
                    // r-expr-1b/str-instr-compare-modes call 248: ACE returns 0 for InStr(1, 'aæb', 'ae', 1).
                    if (isInStr && w == 1 && (slice[i] is 'æ' or 'Æ') && needle.Equals("ae", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 53-54 Row 3,
                    // 107-108 Row 3): omitted compare on InStr/Replace matches 'ß' (1 char) against 'ss', explicit
                    // compare 1 (InStr) and 1/2 (Replace) skip 'ß' against 'ss', and unrecorded compare 3 refuses.
                    if (w == 1 && slice[i] == '\u00DF' && needle.Equals("ss", StringComparison.OrdinalIgnoreCase))
                    {
                        if (sharpS == SharpSMode.Expand)
                        {
                            matchIndex = i;
                            matchLength = 1;
                            return TextSearchStatus.Found;
                        }
                        if (sharpS == SharpSMode.Skip)
                        {
                            continue;
                        }
                    }
                    // r-def-expr-sql/str-stored-instr-strcomp (#15[6], ID 9: InStr("\uFEFFbom", "b") = 1):
                    // leading U+FEFF (BOM) at index 0 is zero-weight in InStr text compare and matches starting at 0.
                    if (isInStr && i == 0 && w == needle.Length + 1 && slice[0] == '\uFEFF'
                        && !(w < slice.Length && IsCombiningMark(slice[w]))
                        && !checkWidthFold
                        && (hasNeedleKey
                            ? dbCollation!.TryCompareWithEncodedRight(slice.Slice(1, needle.Length), needleKey, out int afterBomCmp)
                            : textOrder.TryCompare(slice.Slice(1, needle.Length), needle, out afterBomCmp))
                        && afterBomCmp == 0)
                    {
                        matchIndex = 0;
                        matchLength = needle.Length + 1;
                        return TextSearchStatus.Found;
                    }
                    return TextSearchStatus.VariableLengthCollation;
                }
            }

            if (hasFixedWindow)
            {
                ReadOnlySpan<char> fixedWindow = slice.Slice(i, needle.Length);
                int cmp;
                if (exactOrdinalMatch)
                {
                    cmp = 0;
                }
                else
                {
                    bool fixedCacheable = fixedWindow.Length is >= 1 and <= 4;
                    ulong fixedPacked = 0;
                    bool cachedMiss = false;
                    if (fixedCacheable)
                    {
                        fixedPacked = PackShortWindow(fixedWindow);
                        for (int m = 0; m < missCount; m++)
                        {
                            if (missLens[m] == (byte)fixedWindow.Length && missKeys[m] == fixedPacked)
                            {
                                cachedMiss = true;
                                break;
                            }
                        }
                    }
                    if (cachedMiss)
                    {
                        cmp = 1;
                    }
                    else if (isEnUs1033 && needleIsAsciiWord && IsAsciiWord(fixedWindow))
                    {
                        cmp = fixedWindow.Equals(needle, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                    }
                    else
                    {
                        bool ok = hasNeedleKey
                            ? dbCollation!.TryCompareWithEncodedRight(fixedWindow, needleKey, out cmp)
                            : textOrder.TryCompare(fixedWindow, needle, out cmp);
                        if (!ok)
                        {
                            return TextSearchStatus.UnrecordedSortOrder;
                        }
                        if (cmp != 0 && fixedCacheable)
                        {
                            missKeys[missNext] = fixedPacked;
                            missLens[missNext] = (byte)fixedWindow.Length;
                            missNext = (missNext + 1) & 3;
                            if (missCount < 4)
                            {
                                missCount++;
                            }
                        }
                    }
                }
                if (cmp == 0)
                {
                    if (checkWidthFold
                        && (ContainsHalfwidthOrFullwidth(fixedWindow) || ContainsHalfwidthOrFullwidth(needle))
                        && !exactOrdinalMatch)
                    {
                        if (HasWidthMismatch(fixedWindow, needle))
                        {
                            continue;
                        }
                        return TextSearchStatus.WidthFold;
                    }
                    if (i + needle.Length < slice.Length && IsCombiningMark(slice[i + needle.Length]))
                    {
                        return TextSearchStatus.VariableLengthCollation;
                    }
                    matchIndex = i;
                    matchLength = needle.Length;
                    return TextSearchStatus.Found;
                }
            }
        }
        if (needleHasVarChars)
        {
            if (!textOrder.TryCompare(needle, ReadOnlySpan<char>.Empty, out int emptyCmp))
            {
                return TextSearchStatus.UnrecordedSortOrder;
            }
            if (emptyCmp == 0)
            {
                // Purely ignorable needle (e.g. U+00AD, U+FEFF) has zero collation weight against non-matching haystack.
                return TextSearchStatus.VariableLengthCollation;
            }
        }
        return TextSearchStatus.NotFound;
    }

    /// <summary>
    /// Replace(expr, find, replace[, start[, count[, compare]]]) (r-expr-1b/str-replace-args,
    /// r-expr-1b/null-propagation-functions): Null in args 0..2 fails 3464 (args 3..5 named NullArgument);
    /// start &lt;= 0 fails 5; count &lt; -1 named ReplaceCount; compare 0 is binary, 1..2 text compare via TextOrder
    /// (other values named TextCompareMode); output starts at 1-based start and is capped at 65,535 units.
    /// </summary>
    private bool Replace(ref int sp, Instruction ins, out ScalarOutcome result)
    {
        int n = ins.Operand, first = sp - n;
        int d = ins.Descriptor;
        int site = _descriptors[d].Site;
        result = default;
        ScalarOutcome conv0 = default, conv1 = default, conv2 = default;
        try
        {
            for (int i = 0; i < 3; i++)
            {
                if (_stack[first + i].Value.Vt == (ushort)VarType.Null)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                    return true;
                }
            }
            // R-EXPR-1 (evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where c92cc58be8.a1 calls 40..67):
            // omitted compare defaults to 1 (vbTextCompare); explicit 0 (binary), 1 (text), and 2 (database) are all admitted.
            int start = 1, count = -1, compare = 1;
            if (n >= 4)
            {
                NativeVariant stVal = _stack[first + 3].Value;
                if (stVal.Vt == (ushort)VarType.Null)
                {
                    // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (rp_stnull, rp_st_cnt_n, rp_expr_n):
                    // Null start in Replace fails 3464.
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                    return true;
                }
                ScalarOutcome st = ScalarKernel.Apply(_descriptors[d + 3], stVal, _active);
                if (!st.Succeeded)
                {
                    result = st;
                    return true;
                }
                start = (int)st.Value.Int64;
                if (start <= 0)
                {
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
            }
            if (n >= 5)
            {
                NativeVariant cntVal = _stack[first + 4].Value;
                if (cntVal.Vt == (ushort)VarType.Null)
                {
                    // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (rp_cnull):
                    // Null count in Replace fails 3464.
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                    return true;
                }
                ScalarOutcome cnt = ScalarKernel.Apply(_descriptors[d + 4], cntVal, _active);
                if (!cnt.Succeeded)
                {
                    result = cnt;
                    return true;
                }
                count = (int)cnt.Value.Int64;
                if (count < -1)
                {
                    // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (rp_cm2, rp_cm100):
                    // Replace count < -1 fails ACE 5 (Invalid procedure call).
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
            }
            if (n == 6)
            {
                NativeVariant cmpVal = _stack[first + 5].Value;
                if (cmpVal.Vt == (ushort)VarType.Null)
                {
                    // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 call 128):
                    // Null compare mode in Replace fails 3464.
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, site, ScalarOperation.Mid));
                    return true;
                }
                ScalarOutcome cmp = ScalarKernel.Apply(_descriptors[d + 5], cmpVal, _active);
                if (!cmp.Succeeded)
                {
                    result = cmp;
                    return true;
                }
                compare = (int)cmp.Value.Int64;
                if (compare < 0)
                {
                    // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 call 111):
                    // negative compare mode (-1) in Replace fails 5 (Invalid procedure call).
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.InvalidProcedureCall, site, ScalarOperation.Mid));
                    return true;
                }
                // r-expr-1b/str-replace-args calls 31..43 & evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb}
                // (rp_cmp0..rp_cmp4): compare 0 is binary and compare >= 1 uses text compare.
            }
            NativeVariant v0 = _stack[first].Value;
            NativeVariant v1 = _stack[first + 1].Value;
            NativeVariant v2 = _stack[first + 2].Value;
            if (v0.Vt != (ushort)VarType.Bstr)
            {
                conv0 = ScalarKernel.Apply(_descriptors[d], v0, _active);
                if (!conv0.Succeeded)
                {
                    result = conv0;
                    return true;
                }
                v0 = conv0.Value;
            }
            if (v1.Vt != (ushort)VarType.Bstr)
            {
                conv1 = ScalarKernel.Apply(_descriptors[d + 1], v1, _active);
                if (!conv1.Succeeded)
                {
                    result = conv1;
                    return true;
                }
                v1 = conv1.Value;
            }
            if (v2.Vt != (ushort)VarType.Bstr)
            {
                conv2 = ScalarKernel.Apply(_descriptors[d + 2], v2, _active);
                if (!conv2.Succeeded)
                {
                    result = conv2;
                    return true;
                }
                v2 = conv2.Value;
            }
            ReadOnlySpan<char> source = Bstrs.Chars(v0.Pointer);
            ReadOnlySpan<char> find = Bstrs.Chars(v1.Pointer);
            ReadOnlySpan<char> repl = Bstrs.Chars(v2.Pointer);
            if (start > source.Length)
            {
                result = MakeBstr(ReadOnlySpan<char>.Empty);
                return true;
            }
            ReadOnlySpan<char> tail = source[(start - 1)..];
            if (find.IsEmpty || count == 0)
            {
                result = MakeBstr(tail);
                return true;
            }
            TextCollation? textOrder = compare == 0 ? null : _active.TextOrder;
            if (compare != 0 && textOrder is null)
            {
                result = ScalarOutcome.Fail(ScalarFailure.Open(NotModelledCase.TextCompareMode, site, ScalarOperation.Mid));
                return true;
            }
            // evidence/r-q103-ready-gate/expr-textcompare-boolcmp-and-functions-accdb (fff30e6a54.a1 calls 107-108 Row 3):
            // omitted compare (n < 6) uses database collation ('ß' matches 'ss' -> 'straSSe STRASSE'), explicit
            // compare 1/2 does not match 'ß' against 'ss', and unrecorded compare 3 with 'ß'/'ss' stays refused.
            SharpSMode sharpS = n < 6
                ? SharpSMode.Expand
                : compare is 1 or 2 ? SharpSMode.Skip : SharpSMode.Refuse;
            int tailVarChars = textOrder is null ? 0 : CountVariableLengthCollationChars(tail);
            bool findHasVarChars = textOrder is not null && ContainsVariableLengthCollationChar(find);
            bool checkWidthFold = textOrder is not null && (ContainsHalfwidthOrFullwidth(tail) || ContainsHalfwidthOrFullwidth(find));
            TextSearchStatus countStatus = TryCountReplaceMatches(tail, find, repl.Length, count, textOrder, sharpS, tailVarChars, findHasVarChars, checkWidthFold, out int matches, out long outputDelta);
            if (countStatus == TextSearchStatus.UnrecordedSortOrder)
            {
                LastFailure = ExpressionFailure.Open(
                    ExpressionPhase.Evaluate,
                    "NotModelled.SortOrder",
                    $"Replace text compare outside recorded non-General repertoire ({textOrder?.Identity})");
                return false;
            }
            if (countStatus == TextSearchStatus.WidthFold)
            {
                // r-def-expr-sql/str-stored-case-trim-reverse call 3407: ACE leaves '\uFF21' unchanged in Replace('\uFF21', 'a', 'X'),
                // whereas ExpressionContext.TextOrder folds width (NORM_IGNOREWIDTH).
                LastFailure = ExpressionFailure.Open(
                    ExpressionPhase.Evaluate,
                    "NotModelled.ReplaceWidthFold",
                    "Replace text compare with halfwidth/fullwidth form (r-def-expr-sql/str-stored-case-trim-reverse)");
                return false;
            }
            if (countStatus == TextSearchStatus.VariableLengthCollation)
            {
                LastFailure = ExpressionFailure.Open(
                    ExpressionPhase.Evaluate,
                    "NotModelled.ReplaceVariableLengthCollation",
                    "Replace text compare with variable-length collation equivalence is not recorded");
                return false;
            }
            if (matches == 0)
            {
                result = MakeBstr(tail);
                return true;
            }
            long outputLength = tail.Length + outputDelta;
            if (outputLength > 65535)
            {
                LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.StringLengthBound", $"Replace output length {outputLength} exceeds recorded bound");
                return false;
            }
            var state = new ReplaceFillState(tail, find, repl, count, textOrder, sharpS, tailVarChars, findHasVarChars, checkWidthFold);
            result = ScalarOutcome.Of(new NativeVariant
            {
                Vt = (ushort)VarType.Bstr,
                Pointer = Bstrs.FromUnits((int)outputLength, state, static (dst, st) => st.WriteTo(dst)),
            });
            return true;
        }
        finally
        {
            conv0.Clear();
            conv1.Clear();
            conv2.Clear();
            ReleaseArgs(ref sp, first);
        }
    }

    private static TextSearchStatus TryFindNextMatch(
        ReadOnlySpan<char> slice,
        ReadOnlySpan<char> find,
        TextCollation? textOrder,
        SharpSMode sharpS,
        int sliceVarChars,
        bool findHasVarChars,
        bool checkWidthFold,
        out int matchIndex,
        out int matchLength,
        int initialNextVarOffset = -1)
    {
        if (textOrder is null)
        {
            matchIndex = slice.IndexOf(find, StringComparison.Ordinal);
            matchLength = matchIndex >= 0 ? find.Length : 0;
            return matchIndex >= 0 ? TextSearchStatus.Found : TextSearchStatus.NotFound;
        }
        return TrySearchText(slice, find, textOrder, isInStr: false, sharpS, sliceVarChars, findHasVarChars, checkWidthFold, out matchIndex, out matchLength, initialNextVarOffset);
    }

    private static TextSearchStatus TryCountReplaceMatches(
        ReadOnlySpan<char> tail,
        ReadOnlySpan<char> find,
        int replLength,
        int maxCount,
        TextCollation? textOrder,
        SharpSMode sharpS,
        int remainingVarChars,
        bool findHasVarChars,
        bool checkWidthFold,
        out int matches,
        out long outputDelta)
    {
        matches = 0;
        outputDelta = 0;
        int pos = 0;
        int nextVarAbs = remainingVarChars > 0 ? NextVariableLengthCollationChar(tail, 0) : tail.Length;
        while ((maxCount < 0 || matches < maxCount) && pos < tail.Length)
        {
            if (textOrder is null && pos + find.Length > tail.Length)
            {
                break;
            }
            if (remainingVarChars > 0 && nextVarAbs < pos)
            {
                nextVarAbs = NextVariableLengthCollationChar(tail, pos);
            }
            int relNextVar = remainingVarChars > 0 ? Math.Max(0, nextVarAbs - pos) : -1;
            TextSearchStatus status = TryFindNextMatch(tail[pos..], find, textOrder, sharpS, remainingVarChars, findHasVarChars, checkWidthFold, out int rel, out int matchLen, relNextVar);
            if (status is TextSearchStatus.UnrecordedSortOrder or TextSearchStatus.VariableLengthCollation or TextSearchStatus.WidthFold)
            {
                return status;
            }
            if (status == TextSearchStatus.NotFound)
            {
                break;
            }
            matches++;
            outputDelta += (long)replLength - matchLen;
            int advance = rel + matchLen;
            if (remainingVarChars > 0)
            {
                remainingVarChars -= CountVariableLengthCollationChars(tail.Slice(pos, advance));
            }
            pos += advance;
            if (replLength > find.Length
                && remainingVarChars == 0
                && !findHasVarChars
                && !checkWidthFold
                && (textOrder is null
                    || textOrder is PortableTextCollation
                    || (textOrder is DatabaseCollation dbCol && dbCol.Sort is not null)
                    || textOrder.Identity.StartsWith("win-text/", StringComparison.Ordinal))
                && tail.Length + outputDelta > 65535)
            {
                break;
            }
        }
        return TextSearchStatus.Found;
    }

    private readonly ref struct ReplaceFillState
    {
        private readonly ReadOnlySpan<char> _tail;
        private readonly ReadOnlySpan<char> _find;
        private readonly ReadOnlySpan<char> _repl;
        private readonly int _maxCount;
        private readonly TextCollation? _textOrder;
        private readonly SharpSMode _sharpS;
        private readonly int _initialVarChars;
        private readonly bool _findHasVarChars;
        private readonly bool _checkWidthFold;

        public ReplaceFillState(
            ReadOnlySpan<char> tail,
            ReadOnlySpan<char> find,
            ReadOnlySpan<char> repl,
            int maxCount,
            TextCollation? textOrder,
            SharpSMode sharpS,
            int initialVarChars,
            bool findHasVarChars,
            bool checkWidthFold)
        {
            _tail = tail;
            _find = find;
            _repl = repl;
            _maxCount = maxCount;
            _textOrder = textOrder;
            _sharpS = sharpS;
            _initialVarChars = initialVarChars;
            _findHasVarChars = findHasVarChars;
            _checkWidthFold = checkWidthFold;
        }

        public void WriteTo(Span<char> dst)
        {
            int srcPos = 0, dstPos = 0, replaced = 0;
            int remainingVarChars = _initialVarChars;
            int nextVarAbs = remainingVarChars > 0 ? NextVariableLengthCollationChar(_tail, 0) : _tail.Length;
            while ((_maxCount < 0 || replaced < _maxCount) && srcPos < _tail.Length)
            {
                if (_textOrder is null && srcPos + _find.Length > _tail.Length)
                {
                    break;
                }
                if (remainingVarChars > 0 && nextVarAbs < srcPos)
                {
                    nextVarAbs = NextVariableLengthCollationChar(_tail, srcPos);
                }
                int relNextVar = remainingVarChars > 0 ? Math.Max(0, nextVarAbs - srcPos) : -1;
                if (TryFindNextMatch(_tail[srcPos..], _find, _textOrder, _sharpS, remainingVarChars, _findHasVarChars, _checkWidthFold, out int rel, out int matchLen, relNextVar) != TextSearchStatus.Found)
                {
                    break;
                }
                _tail.Slice(srcPos, rel).CopyTo(dst[dstPos..]);
                dstPos += rel;
                _repl.CopyTo(dst[dstPos..]);
                dstPos += _repl.Length;
                int advance = rel + matchLen;
                if (remainingVarChars > 0)
                {
                    remainingVarChars -= CountVariableLengthCollationChars(_tail.Slice(srcPos, advance));
                }
                srcPos += advance;
                replaced++;
            }
            _tail[srcPos..].CopyTo(dst[dstPos..]);
        }
    }
}
