using System.Runtime.InteropServices;

using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

using Op = CalcDb.Expressions.ExpressionProgram.Op;
using Instruction = CalcDb.Expressions.ExpressionProgram.Instruction;

namespace CalcDb.Expressions;

[System.Runtime.CompilerServices.InlineArray(3)]
file struct DomainArgsBuffer
{
    private NativeVariant _element0;
}

public sealed unsafe partial class ExpressionEvaluator
{
    private RowTest Verdict(bool ran)
    {
        if (!ran)
        {
            return RowTest.Failed;
        }
        ref Slot top = ref _stack[0];
        RowTest verdict;
        if (top.ExtendedDateTimeTag)
        {
            verdict = NotTruth();
        }
        else if (TryEvalTruth(top.Value, ScalarDescriptor.Unary(ScalarOperation.CDbl, 0, OperandContract.Expression), "NotModelled.PredicateValue", "WHERE/predicate", predicateOnly: true, out bool truth))
        {
            verdict = truth ? RowTest.Match : RowTest.NoMatch;
        }
        else
        {
            verdict = RowTest.Failed;
        }
        Release(ref top);
        if (_temps.Length > 0)
        {
            ReleaseTemps();
        }
        return verdict;
    }

    private RowTest NotTruth()
    {
        LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.PredicateValue", "a Boolean expression gave a value that is neither -1, 0 nor Null");
        return RowTest.Failed;
    }

    /// <summary>
    /// Run the program over one cursor or a SQL row; the result is in stack slot 0. False with <see cref="LastFailure"/>
    /// and an empty stack. The result an earlier <see cref="Evaluate"/> left is released first.
    /// </summary>
    private bool Run(IRecordCursor? cursor, IExpressionRow? row, ExpressionContext context, long? explicitInputOccurrence = null)
    {
        _active = context;
        LastFailureWasStoredBooleanComparison = false;
        LastFailureWasStoredTypedComparison = false;
        LastFailureWasBetweenTypeMismatch = false;
        LastFailureWasExtendedDateTimeComparison = false;
        LastFailureWasSubqueryOrDomain = false;
        LastHostOutcome = null;
        LastAdmissionCause = SandboxAdmissionCause.None;
        if (_holdsResult)
        {
            Release(ref _stack[0]);
            _holdsResult = false;
        }
        if (_temps.Length > 0)
        {
            ReleaseTemps();
        }
        _borrowedBinaryPos = 0;
        bool enableReplayProtection = explicitInputOccurrence.HasValue;
        long inputOccurrence = explicitInputOccurrence ?? (_hostContext?.OperationScope ?? _defaultOperationScope)?.AllocateInputOccurrence() ?? ++_inputOccurrenceCounter;
        int nestedHostCallOrdinal = 0;
        int sp = 0;
        Slot[] stack = _stack;
        for (int pc = 0; pc < _program.Length; pc++)
        {
            Instruction ins = _program[pc];
            ScalarOutcome r;
            bool booleanTag = false;
            bool extendedDateTimeTag = false;
            bool guidTag = false;
            bool byteLiteralTag = false;
            switch (ins.Op)
            {
                case Op.LoadField:
                    if (!Load(row is null ? cursor : row.Source(_fields[ins.Operand].Source), ins.Operand, ref stack[sp]))
                    {
                        Unwind(sp);
                        return false;
                    }
                    sp++;
                    continue;
                case Op.LoadTupleColumn:
                case Op.LoadParam:
                case Op.LoadOuter:
                case Op.LoadComplex:
                case Op.LoadGroupSlot:
                    if (row is ITupleExpressionRow tupleRow)
                    {
                        EvalCell cell = ins.Op switch
                        {
                            Op.LoadTupleColumn => tupleRow.TupleColumn(ins.Descriptor),
                            Op.LoadParam => tupleRow.Param(ins.Descriptor),
                            Op.LoadOuter => tupleRow.Outer(ins.Descriptor),
                            Op.LoadComplex => tupleRow.Complex(ins.Descriptor),
                            _ => tupleRow.GroupSlot(ins.Descriptor),
                        };
                        stack[sp].Value = cell.Value;
                        stack[sp].Owned = false;
                        stack[sp].OwnedResource = null;
                        stack[sp].HasBorrowedBytes = false;
                        stack[sp].BorrowedBytesOffset = 0;
                        stack[sp].BorrowedBytesLength = 0;
                        ColumnSemanticFlags flags = cell.Flags;
                        // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (rs_p_bit):
                        // PARAMETERS p BIT (VT_BOOL) reports VarType = 2 and TypeName = "Integer", like stored YESNO.
                        if (cell.Value.Vt == (ushort)VarType.Bool && ins.Op != Op.LoadParam && (flags & ColumnSemanticFlags.StoredField) == 0)
                        {
                            flags |= ColumnSemanticFlags.Boolean;
                        }
                        if (ins.Flag)
                        {
                            flags |= ColumnSemanticFlags.ExtendedDateTime;
                        }
                        if (cell.Value.Vt is (ushort)VarType.Null or (ushort)VarType.Empty)
                        {
                            flags &= ~ColumnSemanticFlags.Guid;
                        }
                        else if (ins.GuidFlag)
                        {
                            flags |= ColumnSemanticFlags.Guid;
                        }
                        stack[sp].SetSemanticFlags(flags);
                    }
                    else
                    {
                        NativeVariant legacyVal = row!.Slot(ins.Operand);
                        stack[sp].Value = legacyVal;
                        stack[sp].Owned = false;
                        stack[sp].OwnedResource = null;
                        stack[sp].HasBorrowedBytes = false;
                        stack[sp].BorrowedBytesOffset = 0;
                        stack[sp].BorrowedBytesLength = 0;
                        stack[sp].BooleanTag = ins.Op != Op.LoadParam && legacyVal.Vt == (ushort)VarType.Bool;
                        stack[sp].ExtendedDateTimeTag = ins.Flag;
                        stack[sp].GuidTag = ins.GuidFlag && legacyVal.Vt is not ((ushort)VarType.Null or (ushort)VarType.Empty);
                        stack[sp].ByteLiteralTag = false;
                        stack[sp].StoredFieldTag = false;
                    }
                    sp++;
                    continue;
                case Op.LoadLegacySlot:
                    {
                        NativeVariant slotVal = row!.Slot(ins.Operand);
                        stack[sp].Value = slotVal;
                        stack[sp].Owned = false;
                        stack[sp].OwnedResource = null;
                        stack[sp].HasBorrowedBytes = false;
                        stack[sp].BorrowedBytesOffset = 0;
                        stack[sp].BorrowedBytesLength = 0;
                        stack[sp].BooleanTag = slotVal.Vt == (ushort)VarType.Bool;
                        stack[sp].ExtendedDateTimeTag = ins.Flag;
                        stack[sp].GuidTag = ins.GuidFlag && slotVal.Vt is not ((ushort)VarType.Null or (ushort)VarType.Empty);
                        stack[sp].ByteLiteralTag = false;
                        stack[sp].StoredFieldTag = false;
                        sp++;
                        continue;
                    }
                case Op.StoreTemp:
                    StoreTempSlot(ref stack[sp - 1], ref _temps[ins.Operand]);
                    continue;
                case Op.LoadTemp:
                    stack[sp] = _temps[ins.Operand];
                    stack[sp].Owned = false;
                    stack[sp].OwnedResource = null;
                    sp++;
                    continue;
                case Op.LoadConstant:
                    {
                        ref readonly ConstantEntry entry = ref _constants[ins.Operand];
                        stack[sp].Owned = false;
                        stack[sp].OwnedResource = null;
                        if (entry.VarType == VarType.Bstr)
                        {
                            nint bstr = entry.IsNullBstr ? 0 : GetOrMaterializeConstantBstr(ins.Operand, entry.Bytes);
                            stack[sp].Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr };
                            stack[sp].HasBorrowedBytes = false;
                            stack[sp].BorrowedBytesOffset = 0;
                            stack[sp].BorrowedBytesLength = 0;
                        }
                        else if (entry.VarType == (VarType.Array | VarType.UI1))
                        {
                            BorrowBytes(entry.Bytes.Span, out int offset, out int length);
                            stack[sp].Value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = 0 };
                            stack[sp].HasBorrowedBytes = true;
                            stack[sp].BorrowedBytesOffset = offset;
                            stack[sp].BorrowedBytesLength = length;
                        }
                        else
                        {
                            stack[sp].Value = entry.Scalar;
                            stack[sp].HasBorrowedBytes = false;
                            stack[sp].BorrowedBytesOffset = 0;
                            stack[sp].BorrowedBytesLength = 0;
                        }
                        stack[sp].BooleanTag = (entry.Flags & ColumnSemanticFlags.Boolean) != 0;
                        stack[sp].ExtendedDateTimeTag = (entry.Flags & ColumnSemanticFlags.ExtendedDateTime) != 0;
                        stack[sp].GuidTag = ins.Flag || (entry.Flags & ColumnSemanticFlags.Guid) != 0;
                        stack[sp].ByteLiteralTag = (entry.Flags & ColumnSemanticFlags.ByteLiteral) != 0;
                        stack[sp].StoredFieldTag = (entry.Flags & ColumnSemanticFlags.StoredField) != 0;
                        sp++;
                        continue;
                    }
                case Op.LoadBytes:
                    {
                        ReadOnlySpan<byte> raw = _byteConstants[ins.Operand].Span;
                        BorrowBytes(raw, out int offset, out int length);
                        stack[sp].Value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = 0 };
                        stack[sp].Owned = false;
                        stack[sp].OwnedResource = null;
                        stack[sp].HasBorrowedBytes = true;
                        stack[sp].BorrowedBytesOffset = offset;
                        stack[sp].BorrowedBytesLength = length;
                        stack[sp].BooleanTag = false;
                        stack[sp].ExtendedDateTimeTag = false;
                        stack[sp].GuidTag = false;
                        stack[sp].ByteLiteralTag = true;
                        stack[sp].StoredFieldTag = false;
                        sp++;
                        continue;
                    }
                case Op.Unary:
                    {
                        bool prevBool = stack[sp - 1].BooleanTag;
                        bool prevExtDt = stack[sp - 1].ExtendedDateTimeTag;
                        bool prevGuid = stack[sp - 1].GuidTag;
                        bool prevByteLit = stack[sp - 1].ByteLiteralTag;
                        ScalarDescriptor desc = _descriptors[ins.Descriptor];
                        NativeVariant input = stack[sp - 1].Value;
                        if (prevExtDt && input.Vt != (ushort)VarType.Null
                            && (desc.Operation is ScalarOperation.CStr or ScalarOperation.CDate or ScalarOperation.Val
                                || (desc.Operation == ScalarOperation.IsNull && ins.Flag)))
                        {
                            // evidence/r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb &
                            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 202-203):
                            // CStr(D), CDate(D), Val(D), and IsNull(D) fail 3071 on non-Null DATETIME2; Null keeps standard VBA behavior.
                            // SQL `D IS NULL` uses ins.Flag == false and continues to work on DATETIME2.
                            r = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.ExpressionTooComplex, desc.Site, desc.Operation));
                        }
                        else if (prevExtDt && input.Vt != (ushort)VarType.Null && desc.Operation == ScalarOperation.CVar)
                        {
                            LastFailure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.ExtendedDateTimeConversion",
                                "CVar of non-Null DATETIME2 is not recorded");
                            Unwind(sp);
                            return false;
                        }
                        else if (prevGuid && desc.Operation == ScalarOperation.Val && input.Vt != (ushort)VarType.Null)
                        {
                            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 198-199):
                            // Val(G) on a non-Null GUID column returns VT_R8 0.0.
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 });
                        }
                        else if (prevGuid && desc.Operation == ScalarOperation.CStr && input.Vt == (ushort)VarType.Bstr)
                        {
                            // evidence/r-q79-ready-gate/guid-wrapper-and-sql-literal (a17424bd21.a1 calls 11[0].1[2], 65[0..4].1[2]):
                            // CStr(U) on a non-Null GUID column strips the "{guid ...}" wrapper and returns bare braced "{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}".
                            ReadOnlySpan<char> chars = Bstrs.Chars(input.Pointer);
                            ReadOnlySpan<char> bare = chars.Length >= 8
                                && chars.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase)
                                && chars[^1] == '}'
                                ? chars[6..^1]
                                : chars;
                            nint bstr = Bstrs.FromUnits(bare.Length, bare, static (dest, src) => src.CopyTo(dest));
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstr });
                        }
                        else
                        {
                            r = ScalarKernel.Apply(desc, input, _active);
                        }
                        if (!r.Succeeded
                            && desc.Operation == ScalarOperation.Val
                            && r.Failure.Kind == ScalarFailureKind.NotModelled
                            && r.Failure.Case == NotModelledCase.ValForm)
                        {
                            r = EvaluateValExtended(desc, input, prevExtDt, prevGuid);
                        }
                        if (!r.Succeeded
                            && _active.FoldsAtOpen
                            && desc.Operation == ScalarOperation.Negate
                            && r.Failure.Kind == ScalarFailureKind.Failed
                            && r.Failure.Number == AceError.Overflow)
                        {
                            // r-expr-1b/arith-overflow-promotion (#187/#192, #211/#216): during open-time folding,
                            // VarType(-CInt(-32768)) is 3 ("Long") and VarType(-CLng(-2147483648)) is 5 ("Double");
                            // oleaut32 VarNeg widens Integer -32768 -> Long 32768 and Long -2147483648 -> Double 2147483648.
                            if (input.Vt == (ushort)VarType.I2 && unchecked((short)input.Int64) == short.MinValue)
                            {
                                r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 32768 });
                            }
                            else if (input.Vt == (ushort)VarType.I4 && unchecked((int)input.Int64) == int.MinValue)
                            {
                                r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.R8, Double = 2147483648.0 });
                            }
                        }
                        Release(ref stack[sp - 1]);
                        sp--;
                        booleanTag = desc.Operation == ScalarOperation.CVar ? prevBool : ins.Flag;
                        extendedDateTimeTag = desc.Operation == ScalarOperation.CVar && prevExtDt;
                        guidTag = desc.Operation == ScalarOperation.CVar && prevGuid;
                        byteLiteralTag = desc.Operation == ScalarOperation.CVar && prevByteLit;
                        break;
                    }
                case Op.Binary:
                    {
                        ScalarDescriptor desc = _descriptors[ins.Descriptor];
                        NativeVariant left = stack[sp - 2].Value;
                        NativeVariant right = stack[sp - 1].Value;
                        if (desc.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual
                            && (stack[sp - 2].ExtendedDateTimeTag || stack[sp - 1].ExtendedDateTimeTag))
                        {
                            r = CompareExtendedDateTime(desc, stack[sp - 2], stack[sp - 1], propagateNull: ins.Flag);
                        }
                        else
                        {
                            r = ScalarKernel.Apply(desc, left, right, _active);
                        }
                        if (r.Succeeded
                            && desc.Operation == ScalarOperation.Add
                            && left.Vt == (ushort)VarType.UI1
                            && right.Vt == (ushort)VarType.UI1
                            && r.Value.Vt == (ushort)VarType.I2)
                        {
                            // r-expr-1/b-mixed-precedence (#135/#136/#275): stored Byte + Byte overflowing 255 widens
                            // to VT_I4 (Long), not oleaut32 VarAdd's VT_I2 (CByte returns VT_I2 so it stays Integer).
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = unchecked((short)r.Value.Int64) });
                        }
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        break;
                    }
                case Op.Ternary:
                    {
                        ScalarDescriptor desc = _descriptors[ins.Descriptor];
                        NativeVariant a0 = stack[sp - 3].Value;
                        NativeVariant a1 = stack[sp - 2].Value;
                        NativeVariant a2 = stack[sp - 1].Value;
                        r = ScalarKernel.Apply(desc, a0, a1, a2, _active);
                        if (!r.Succeeded
                            && desc.Operation == ScalarOperation.DateSerial
                            && r.Failure.Kind == ScalarFailureKind.NotModelled
                            && r.Failure.Case is NotModelledCase.TwoDigitYear or NotModelledCase.DateOutOfRange)
                        {
                            r = EvaluateDateSerialExtended(desc, a0, a1, a2);
                        }
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        Release(ref stack[sp - 3]);
                        sp -= 3;
                        break;
                    }
                case Op.LikeConstant:
                    if (stack[sp - 1].ExtendedDateTimeTag)
                    {
                        LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ExtendedDateTimeLike", "DATETIME2 value as LIKE operand is not recorded");
                        Unwind(sp);
                        return false;
                    }
                    // evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb, find-indexed-text-mdb:
                    // In DAO Find, `S Not Like '*'` evaluates Null to Null (NoMatch), never matching NULL rows.
                    r = ins.Flag && (VarType)stack[sp - 1].Value.Vt == VarType.Null
                        ? ScalarOutcome.Of(ScalarLiterals.Null)
                        : ScalarKernel.Match(_descriptors[ins.Descriptor], stack[sp - 1].Value, _patterns[ins.Operand]!, _active);
                    Release(ref stack[sp - 1]);
                    sp--;
                    // r-def-expr-sql/expr-operator-spellings call 224: VarType('a' Like 'a' Like 'a') = 11, TypeName = "Boolean"
                    // (while 'a' Not Like 'b' and Not 'a' Like 'b' follow Op.Unary(Not) -> Integer/2).
                    booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                    break;
                case Op.LikeValue:
                    if (stack[sp - 2].ExtendedDateTimeTag || stack[sp - 1].ExtendedDateTimeTag)
                    {
                        LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ExtendedDateTimeLike", "DATETIME2 value as LIKE operand is not recorded");
                        Unwind(sp);
                        return false;
                    }
                    // r-expr-1/pat-06-null-and-operand-order call 70 ([ps]=Null LIKE [pp]='*' -> VT_NULL):
                    // runtime LIKE with a non-literal pattern propagates Null whenever either operand is Null.
                    ExpressionContext likeContext = ins.Operand != 0 && !_active.Ansi92Like
                        ? _active.WithAnsi92Like(true)
                        : _active;
                    if ((VarType)stack[sp - 2].Value.Vt == VarType.Null || (VarType)stack[sp - 1].Value.Vt == VarType.Null)
                    {
                        r = ScalarOutcome.Of(ScalarLiterals.Null);
                    }
                    else if (stack[sp - 1].Value.Vt == (ushort)VarType.Bstr)
                    {
                        LikePattern compiledLike = GetOrCompileDynamicLikePattern(Bstrs.Chars(stack[sp - 1].Value.Pointer), likeContext.Ansi92Like);
                        r = ScalarKernel.Match(_descriptors[ins.Descriptor], stack[sp - 2].Value, compiledLike, likeContext);
                    }
                    else
                    {
                        r = ScalarKernel.Match(_descriptors[ins.Descriptor], stack[sp - 2].Value, stack[sp - 1].Value, likeContext);
                    }
                    Release(ref stack[sp - 1]);
                    Release(ref stack[sp - 2]);
                    sp -= 2;
                    booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                    break;
                case Op.LikeCollationPrefix:
                    if (stack[sp - 1].ExtendedDateTimeTag)
                    {
                        LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ExtendedDateTimeLike", "DATETIME2 value as LIKE operand is not recorded");
                        Unwind(sp);
                        return false;
                    }
                    if (!EvalLikeCollationPrefix(stack[sp - 1].Value, ins.Operand, out r))
                    {
                        Unwind(sp);
                        return false;
                    }
                    Release(ref stack[sp - 1]);
                    sp--;
                    // EvalLikeCollationPrefix returns VT_BOOL directly, so VarType/TypeName already report 11/"Boolean".
                    break;
                case Op.LikeMemoPrefixChecked:
                    {
                        if (stack[sp - 1].ExtendedDateTimeTag)
                        {
                            LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.ExtendedDateTimeLike", "DATETIME2 value as LIKE operand is not recorded");
                            Unwind(sp);
                            return false;
                        }
                        NativeVariant subj = stack[sp - 1].Value;
                        if (subj.Vt == (ushort)VarType.Null)
                        {
                            r = ScalarOutcome.Of(ScalarLiterals.Null);
                            Release(ref stack[sp - 1]);
                            sp--;
                            break;
                        }
                        ScalarOutcome unitOutcome = ScalarKernel.Match(
                            ScalarDescriptor.Binary(ScalarOperation.Like, 0, OperandContract.Expression, OperandContract.Literal),
                            subj,
                            _patterns[ins.Operand]!,
                            _active);
                        if (!unitOutcome.Succeeded)
                        {
                            r = unitOutcome;
                            Release(ref stack[sp - 1]);
                            sp--;
                            break;
                        }
                        if (!EvalLikeCollationPrefix(subj, ins.Descriptor, out ScalarOutcome colOutcome))
                        {
                            Release(ref stack[sp - 1]);
                            Unwind(sp - 1);
                            return false;
                        }
                        Release(ref stack[sp - 1]);
                        sp--;
                        if (unitOutcome.Value.Vt == (ushort)VarType.I2 && colOutcome.Succeeded && colOutcome.Value.Vt == (ushort)VarType.Bool)
                        {
                            bool unitMatch = (short)unitOutcome.Value.Int64 != 0;
                            bool colMatch = (short)colOutcome.Value.Int64 != 0;
                            if (unitMatch != colMatch)
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.IndexedLike",
                                    "indexed Memo <=255-char LIKE prefix where collation-range and unit-by-unit match diverge is not recorded");
                                Unwind(sp);
                                return false;
                            }
                        }
                        r = unitOutcome;
                        booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                        break;
                    }
                case Op.In:
                    r = In(ref sp, ins);
                    break;
                case Op.JumpIfFalse:
                    if (!EvalIIfCondition(ref sp, ins.Descriptor, out bool truth))
                    {
                        Unwind(sp);
                        return false;
                    }
                    if (!truth)
                    {
                        pc = ins.Operand - 1;
                    }
                    continue;
                case Op.Jump:
                    pc = ins.Operand - 1;
                    continue;
                case Op.IIfMissingFalse:
                    LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.IIfMissingFalsePart", "IIf with 2 arguments and a false or Null condition is not recorded");
                    Unwind(sp);
                    return false;
                case Op.CallFunction:
                    if (!CallFunction(ref sp, ins, out r, out booleanTag, out bool pushed))
                    {
                        Unwind(sp);
                        return false;
                    }
                    if (pushed)
                    {
                        continue;
                    }
                    break;
                case Op.Subquery:
                    {
                        NativeVariant subVal = default;
                        ExpressionFailure? subFail = null;
                        if (row is null || !row.EvaluateSubquery(ins.Operand, default, out subVal, out subFail))
                        {
                            LastFailure = subFail ?? ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Subquery", "subquery evaluation requires a SQL row");
                            LastFailureWasSubqueryOrDomain = true;
                            Unwind(sp);
                            return false;
                        }
                        stack[sp].Value = subVal;
                        stack[sp].Owned = subVal.Vt is (ushort)VarType.Bstr or (ushort)(VarType.Array | VarType.UI1);
                        stack[sp].OwnedResource = null;
                        stack[sp].HasBorrowedBytes = false;
                        stack[sp].BorrowedBytesOffset = 0;
                        stack[sp].BorrowedBytesLength = 0;
                        stack[sp].BooleanTag = (ins.Flag && subVal.Vt == (ushort)VarType.I2) || subVal.Vt == (ushort)VarType.Bool;
                        stack[sp].ExtendedDateTimeTag = !ins.Flag && ins.ExtendedDateTimeFlag;
                        stack[sp].GuidTag = false;
                        stack[sp].ByteLiteralTag = false;
                        stack[sp].StoredFieldTag = false;
                        sp++;
                        continue;
                    }
                case Op.SubqueryWithLeft:
                    {
                        if (stack[sp - 1].HasBorrowedBytes)
                        {
                            EnsureMaterialized(ref stack[sp - 1]);
                        }
                        NativeVariant left = stack[sp - 1].Value;
                        NativeVariant subVal = default;
                        ExpressionFailure? subFail = null;
                        bool ok = row is not null && row.EvaluateSubquery(ins.Operand, left, out subVal, out subFail);
                        subFail ??= ok ? null : ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.Subquery", "subquery evaluation requires a SQL row");
                        Release(ref stack[sp - 1]);
                        sp--;
                        if (!ok)
                        {
                            LastFailure = subFail;
                            LastFailureWasSubqueryOrDomain = true;
                            Unwind(sp);
                            return false;
                        }
                        stack[sp].Value = subVal;
                        stack[sp].Owned = subVal.Vt is (ushort)VarType.Bstr or (ushort)(VarType.Array | VarType.UI1);
                        stack[sp].OwnedResource = null;
                        stack[sp].HasBorrowedBytes = false;
                        stack[sp].BorrowedBytesOffset = 0;
                        stack[sp].BorrowedBytesLength = 0;
                        stack[sp].BooleanTag = (ins.Flag && subVal.Vt == (ushort)VarType.I2) || subVal.Vt == (ushort)VarType.Bool;
                        stack[sp].ExtendedDateTimeTag = !ins.Flag && ins.ExtendedDateTimeFlag;
                        stack[sp].GuidTag = false;
                        stack[sp].ByteLiteralTag = false;
                        stack[sp].StoredFieldTag = false;
                        sp++;
                        continue;
                    }
                case Op.DomainCall:
                    {
                        int n = ins.Operand;
                        int first = sp - n;
                        DomainArgsBuffer argBuf = default;
                        Span<NativeVariant> args = argBuf[..n];
                        for (int i = 0; i < n; i++)
                        {
                            if (stack[first + i].ExtendedDateTimeTag)
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.ExtendedDateTimeDomainArg",
                                    $"{ins.Domain}: passing a DATETIME2 column or value as a domain-function argument is not recorded");
                                LastFailureWasSubqueryOrDomain = true;
                                Unwind(sp);
                                return false;
                            }
                            if (stack[first + i].HasBorrowedBytes)
                            {
                                EnsureMaterialized(ref stack[first + i]);
                            }
                            args[i] = stack[first + i].Value;
                        }
                        NativeVariant domVal = default;
                        bool domIsDt2 = false;
                        ExpressionFailure? domFail = null;
                        bool ok = row is not null && row.EvaluateDomain(ins.Domain, args, ins.Descriptor, out domVal, out domIsDt2, out domFail);
                        domFail ??= ok ? null : ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.DomainFunction", $"{ins.Domain}: domain function evaluation requires a SQL row");
                        for (int i = first; i < sp; i++)
                        {
                            Release(ref stack[i]);
                        }
                        sp = first;
                        if (!ok)
                        {
                            LastFailure = domFail;
                            LastFailureWasSubqueryOrDomain = true;
                            Unwind(sp);
                            return false;
                        }
                        stack[sp].Value = domVal;
                        stack[sp].Owned = domVal.Vt is (ushort)VarType.Bstr or (ushort)(VarType.Array | VarType.UI1);
                        stack[sp].OwnedResource = null;
                        stack[sp].HasBorrowedBytes = false;
                        stack[sp].BorrowedBytesOffset = 0;
                        stack[sp].BorrowedBytesLength = 0;
                        stack[sp].BooleanTag = domVal.Vt == (ushort)VarType.Bool;
                        stack[sp].ExtendedDateTimeTag = domIsDt2;
                        stack[sp].GuidTag = false;
                        stack[sp].ByteLiteralTag = false;
                        stack[sp].StoredFieldTag = false;
                        sp++;
                        continue;
                    }
                case Op.HostCall:
                    {
                        int n = ins.Operand;
                        int first = sp - n;
                        BoundFunction boundFn = _hostFunctions[ins.Descriptor];
                        if (_hostContext is null
                            || _hostContext.Registry is null
                            || !string.Equals(_hostContext.BindingScopeIdentity, boundFn.BindingScopeIdentity, StringComparison.Ordinal)
                            || _hostContext.BindingScopeGeneration != boundFn.BindingScopeGeneration)
                        {
                            for (int i = first; i < sp; i++)
                            {
                                Release(ref stack[i]);
                            }
                            sp = first;
                            LastAdmissionCause = SandboxAdmissionCause.EntryRevokedOrChanged;
                            LastFailure = HostInvocation.MapAdmissionDenial(
                                boundFn.Descriptor.CanonicalName,
                                SandboxAdmissionCause.EntryRevokedOrChanged,
                                _hostContext?.Route ?? HostExpressionRoute.StandaloneDao,
                                $"Bound host function '{boundFn.Descriptor.CanonicalName}' cannot execute across a missing registry or changed binding scope.",
                                _active.Use);
                            Unwind(sp);
                            return false;
                        }
                        HostCallInput[] callInputs = n == 0 ? [] : new HostCallInput[n];
                        for (int i = 0; i < n; i++)
                        {
                            if (stack[first + i].ExtendedDateTimeTag)
                            {
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.ExtendedDateTimeHostCall",
                                    $"{boundFn.Descriptor.CanonicalName}: passing a DATETIME2 column or value to a host function is not recorded");
                                Unwind(sp);
                                return false;
                            }
                            if (stack[first + i].HasBorrowedBytes)
                            {
                                EnsureMaterialized(ref stack[first + i]);
                            }
                            callInputs[i] = HostCallInput.Value(stack[first + i].Value, boundFn.ExpressionNodeId + 1 + i);
                        }
                        HostOperationScope scope = _hostContext.OperationScope ?? _defaultOperationScope!;
                        using HostInvokerLease callLease = boundFn.Lease.CloneLease();
                        HostInvocationOutcome hostOutcome = HostInvocation.PrepareAndExecute(
                            boundFn.Descriptor,
                            _hostContext.Registry,
                            _hostContext.PolicyPublisher,
                            scope,
                            callInputs,
                            _hostContext.Route,
                            _active.Lcid,
                            boundFn.ExpressionNodeId,
                            inputOccurrence,
                            nestedHostCallOrdinal++,
                            pinnedRegistryIncarnation: boundFn.RegistryIncarnation,
                            use: _active.Use,
                            enableOccurrenceReplayProtection: enableReplayProtection);

                        for (int i = first; i < sp; i++)
                        {
                            Release(ref stack[i]);
                        }
                        sp = first;

                        LastHostOutcome = hostOutcome;
                        LastAdmissionCause = hostOutcome.AdmissionCause;
                        if (!hostOutcome.Succeeded)
                        {
                            LastFailure = hostOutcome.Failure ?? ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.HostInvocation", $"{boundFn.Descriptor.CanonicalName}: host invocation failed");
                            hostOutcome.Dispose();
                            Unwind(sp);
                            return false;
                        }

                        OwnedVariant? val = hostOutcome.TakeValue();
                        stack[sp].HasBorrowedBytes = false;
                        stack[sp].BorrowedBytesOffset = 0;
                        stack[sp].BorrowedBytesLength = 0;
                        stack[sp].StoredFieldTag = false;
                        if (val is null)
                        {
                            stack[sp].Value = default;
                            stack[sp].Owned = false;
                            stack[sp].OwnedResource = null;
                            stack[sp].BooleanTag = false;
                            stack[sp].ExtendedDateTimeTag = false;
                            stack[sp].GuidTag = false;
                            stack[sp].ByteLiteralTag = false;
                        }
                        else
                        {
                            NativeVariant nv = *val.Pointer;
                            if (nv.Vt == (ushort)VarType.Bstr || VarTypes.IsArray((VarType)nv.Vt) || VarTypes.IsObject((VarType)nv.Vt))
                            {
                                stack[sp].Value = nv;
                                stack[sp].Owned = true;
                                stack[sp].OwnedResource = val;
                            }
                            else
                            {
                                stack[sp].Value = nv;
                                stack[sp].Owned = false;
                                stack[sp].OwnedResource = null;
                                val.Dispose();
                            }
                            stack[sp].BooleanTag = nv.Vt == (ushort)VarType.Bool;
                            stack[sp].ExtendedDateTimeTag = false;
                            stack[sp].GuidTag = false;
                            stack[sp].ByteLiteralTag = false;
                        }
                        hostOutcome.Dispose();
                        sp++;
                        continue;
                    }
                case Op.GuidTextParamEqual:
                    {
                        Slot guidSlot = ins.Flag ? stack[sp - 1] : stack[sp - 2];
                        Slot paramSlot = ins.Flag ? stack[sp - 2] : stack[sp - 1];
                        bool guidIsNull = guidSlot.Value.Vt == (ushort)VarType.Null;
                        bool paramIsBstr = paramSlot.Value.Vt == (ushort)VarType.Bstr;
                        bool recordedParamText = paramIsBstr && IsRecordedGuidTextParamEqualityInput(Bstrs.Chars(paramSlot.Value.Pointer));
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        if (!recordedParamText)
                        {
                            LastFailure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.FieldType",
                                "comparing a GUID column against an unrecorded parameter value form in WHERE");
                            Unwind(sp);
                            return false;
                        }
                        r = guidIsNull
                            ? ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null })
                            : ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 0 });
                        break;
                    }
                case Op.GuidScalarSubqueryEqual:
                    {
                        // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                        // calls 1406, 1410 ACCDB & 2495, 2499 MDB): WHERE G = (SELECT Min(G) ...) and
                        // WHERE G = (SELECT TOP 1 G ...) open cleanly and return 0 rows (both sides already evaluated,
                        // so >1-row 3354 fires during Op.Subquery before reaching here).
                        bool anyNull = stack[sp - 1].Value.Vt == (ushort)VarType.Null
                            || stack[sp - 2].Value.Vt == (ushort)VarType.Null;
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        r = anyNull
                            ? ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null })
                            : ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 0 });
                        break;
                    }
                case Op.LongUndeclaredParamEqual:
                    {
                        Slot fieldSlot = ins.Flag ? stack[sp - 1] : stack[sp - 2];
                        Slot paramSlot = ins.Flag ? stack[sp - 2] : stack[sp - 1];
                        bool fieldNull = fieldSlot.Value.Vt == (ushort)VarType.Null;
                        bool paramNull = paramSlot.Value.Vt == (ushort)VarType.Null;
                        bool fieldI4 = fieldSlot.Value.Vt == (ushort)VarType.I4;
                        int fieldVal = fieldI4 ? (int)fieldSlot.Value.Int64 : 0;
                        int paramVal = 0;
                        bool paramOk = paramSlot.Value.Vt == (ushort)VarType.I4
                            ? (paramVal = (int)paramSlot.Value.Int64) == paramVal
                            : paramSlot.Value.Vt == (ushort)VarType.Bstr
                                && TryParseStrictSignedInt(Bstrs.Chars(paramSlot.Value.Pointer), out paramVal);
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        if (!fieldNull && !paramNull && (!fieldI4 || !paramOk))
                        {
                            LastFailure = ExpressionFailure.Open(
                                ExpressionPhase.Evaluate,
                                "NotModelled.ParameterComparison",
                                "comparing a Long column against an unrecorded undeclared parameter value form in WHERE");
                            Unwind(sp);
                            return false;
                        }
                        if (fieldNull || paramNull)
                        {
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                        }
                        else
                        {
                            // evidence/r-sql-1/b-parameters (f46d9b1572.a1 calls 44, 47) &
                            // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 222, 246):
                            // ins.Operand encodes the effective ScalarOperation with fieldVal on the left.
                            ScalarOperation cmpOp = (ScalarOperation)ins.Operand;
                            bool matched = cmpOp switch
                            {
                                ScalarOperation.Equal => fieldVal == paramVal,
                                ScalarOperation.NotEqual => fieldVal != paramVal,
                                ScalarOperation.Less => fieldVal < paramVal,
                                ScalarOperation.LessOrEqual => fieldVal <= paramVal,
                                ScalarOperation.Greater => fieldVal > paramVal,
                                ScalarOperation.GreaterOrEqual => fieldVal >= paramVal,
                                _ => false,
                            };
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = matched ? -1 : 0 });
                            booleanTag = true;
                        }
                        break;
                    }
                case Op.NumericLiteralUndeclaredParamEqual:
                    {
                        // evidence/r-expr-1/b-floating-fidelity (b3769829ab.a1 #95..#155):
                        // SELECT [u] AS v, [u] = 0 AS z FROM One where [u] is an undeclared parameter
                        // ("-0" -> -1, "4.94065645841247E-324"/"1.401298E-45" -> 0, "nan"/"inf"/"-inf" -> 3464).
                        Slot literalSlot = ins.Flag ? stack[sp - 2] : stack[sp - 1];
                        Slot paramSlot = ins.Flag ? stack[sp - 1] : stack[sp - 2];
                        bool anyNull = literalSlot.Value.Vt == (ushort)VarType.Null || paramSlot.Value.Vt == (ushort)VarType.Null;
                        ScalarDescriptor eqDesc = _descriptors[ins.Descriptor];
                        if (anyNull)
                        {
                            Release(ref stack[sp - 1]);
                            Release(ref stack[sp - 2]);
                            sp -= 2;
                            r = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
                            break;
                        }
                        if (paramSlot.Value.Vt == (ushort)VarType.Bstr)
                        {
                            ScalarOutcome numConv = ScalarKernel.Apply(
                                ScalarDescriptor.Unary(ScalarOperation.CDbl, eqDesc.Site, OperandContract.Expression),
                                paramSlot.Value,
                                _active);
                            if (!numConv.Succeeded)
                            {
                                Release(ref stack[sp - 1]);
                                Release(ref stack[sp - 2]);
                                sp -= 2;
                                if (numConv.Failure.Kind == ScalarFailureKind.NotModelled)
                                {
                                    r = numConv;
                                    break;
                                }
                                if (numConv.Failure.Number == AceError.TypeMismatch)
                                {
                                    r = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, eqDesc.Site, ScalarOperation.Equal));
                                    break;
                                }
                                LastFailure = ExpressionFailure.Open(
                                    ExpressionPhase.Evaluate,
                                    "NotModelled.ParameterComparison",
                                    $"comparing an undeclared parameter whose CDbl conversion failed with ACE {numConv.Failure.Number} against a numeric literal");
                                Unwind(sp);
                                return false;
                            }
                            NativeVariant leftVal = ins.Flag ? literalSlot.Value : numConv.Value;
                            NativeVariant rightVal = ins.Flag ? numConv.Value : literalSlot.Value;
                            r = ScalarKernel.Apply(eqDesc, leftVal, rightVal, _active);
                            numConv.Clear();
                            Release(ref stack[sp - 1]);
                            Release(ref stack[sp - 2]);
                            sp -= 2;
                            booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                            break;
                        }
                        if (paramSlot.Value.Vt is (ushort)VarType.UI1 or (ushort)VarType.I2 or (ushort)VarType.I4
                            or (ushort)VarType.R4 or (ushort)VarType.R8 or (ushort)VarType.Currency or (ushort)VarType.Decimal)
                        {
                            NativeVariant leftVal = stack[sp - 2].Value;
                            NativeVariant rightVal = stack[sp - 1].Value;
                            r = ScalarKernel.Apply(eqDesc, leftVal, rightVal, _active);
                            Release(ref stack[sp - 1]);
                            Release(ref stack[sp - 2]);
                            sp -= 2;
                            booleanTag = r.Succeeded && r.Value.Vt == (ushort)VarType.I2;
                            break;
                        }
                        Release(ref stack[sp - 1]);
                        Release(ref stack[sp - 2]);
                        sp -= 2;
                        LastFailure = ExpressionFailure.Open(
                            ExpressionPhase.Evaluate,
                            "NotModelled.ParameterComparison",
                            "comparing an undeclared parameter with a non-text/non-numeric value against a numeric literal");
                        Unwind(sp);
                        return false;
                    }
                default:
                    r = Between(ref sp, ins);
                    break;
            }
            if (!r.Succeeded)
            {
                LastFailure = ExpressionFailure.Of(r.Failure);
                LastFailureWasStoredBooleanComparison = ins.Op == Op.Binary
                    && r.Failure.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual
                    && IsStoredBoolean(_descriptors[ins.Descriptor]);
                LastFailureWasStoredTypedComparison = ins.Op == Op.Binary
                    && r.Failure.Kind == ScalarFailureKind.Failed
                    && r.Failure.Number == AceError.TypeMismatch
                    && r.Failure.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual
                    && IsStoredTypedComparison(_descriptors[ins.Descriptor]);
                LastFailureWasBetweenTypeMismatch = ins.Op == Op.Between
                    && r.Failure.Kind == ScalarFailureKind.Failed
                    && r.Failure.Number == AceError.TypeMismatch;
                Unwind(sp);
                return false;
            }
            stack[sp].Value = r.Value;
            stack[sp].Owned = r.Type == VarType.Bstr;
            stack[sp].OwnedResource = null;
            stack[sp].HasBorrowedBytes = false;
            stack[sp].BorrowedBytesOffset = 0;
            stack[sp].BorrowedBytesLength = 0;
            stack[sp].BooleanTag = booleanTag;
            stack[sp].ExtendedDateTimeTag = extendedDateTimeTag;
            stack[sp].GuidTag = guidTag;
            stack[sp].ByteLiteralTag = byteLiteralTag;
            stack[sp].StoredFieldTag = false;
            sp++;
        }
        return true;
    }

    private static bool IsStoredBoolean(in ScalarDescriptor d) =>
        (d.First.Origin == OperandOrigin.Field && d.First.Declared == VarType.Bool)
        || (d.Second.Origin == OperandOrigin.Field && d.Second.Declared == VarType.Bool);

    private static bool IsStoredTypedComparison(in ScalarDescriptor d) =>
        (d.First.Origin == OperandOrigin.Field && d.First.Declared is VarType.Bool or VarType.I4 or VarType.R8 or VarType.I8 or VarType.Bstr)
        || (d.Second.Origin == OperandOrigin.Field && d.Second.Declared is VarType.Bool or VarType.I4 or VarType.R8 or VarType.I8 or VarType.Bstr);

    /// <summary>
    /// x In (v1 … vn) (qualified.md "R-EXPR-1 Branch D (In)", r-q3-sql/in-phase): Null when x is Null; otherwise the
    /// comparisons x = vi in order, the first True giving -1 without comparing the rest (1 In (1, 'x') is -1, 'x' In (1, 2)
    /// fails 3464), a failing comparison failing the In, and a Null comparison counting as False (1 In (Null, 2) is 0;
    /// r-sql-13b/sub-in-list-null-forms: NOT IN (1, Null) keeps the rows that are neither 1 nor Null). The operands are
    /// then released.
    /// </summary>
    private ScalarOutcome In(ref int sp, Instruction ins)
    {
        int n = ins.Operand, x = sp - n - 1;
        ScalarOutcome result;
        bool leftExt = _stack[x].ExtendedDateTimeTag;
        if (leftExt)
        {
            for (int i = 0; i < n; i++)
            {
                if (_stack[x + 1 + i].ExtendedDateTimeTag)
                {
                    LastFailureWasExtendedDateTimeComparison = true;
                    result = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, _descriptors[ins.Descriptor + i].Site, _descriptors[ins.Descriptor + i].Operation));
                    goto Release;
                }
            }
        }
        if ((VarType)_stack[x].Value.Vt == VarType.Null)
        {
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
        }
        else
        {
            result = ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 0 });
            for (int i = 0; i < n; i++)
            {
                bool ext = leftExt || _stack[x + 1 + i].ExtendedDateTimeTag;
                ScalarOutcome eq = ext
                    ? CompareExtendedDateTime(_descriptors[ins.Descriptor + i], _stack[x], _stack[x + 1 + i])
                    : ScalarKernel.Apply(_descriptors[ins.Descriptor + i], _stack[x].Value, _stack[x + 1 + i].Value, _active);
                if (!eq.Succeeded || (eq.Type != VarType.Null && eq.Value.Int64 != 0))
                {
                    result = eq;
                    break;
                }
            }
        }
    Release:
        for (int i = x; i < sp; i++)
        {
            Release(ref _stack[i]);
        }
        sp = x;
        return result;
    }

    /// <summary>
    /// x Between a And b, with the bounds in either order (qualified.md "R-EXPR-1 Branch D: Between"): ((x &gt;= a) And
    /// (x &lt;= b)) Or ((x &gt;= b) And (x &lt;= a)) through the kernel's Kleene operators; a failing comparison fails it.
    /// </summary>
    private ScalarOutcome Between(ref int sp, Instruction ins)
    {
        int x = sp - 3;
        ScalarOutcome result = Within(ins.Descriptor, x, x + 1, x + 2);
        if (result.Succeeded)
        {
            ScalarOutcome reversed = Within(ins.Descriptor + 3, x, x + 2, x + 1);
            result = reversed.Succeeded ? ScalarKernel.Apply(_descriptors[ins.Descriptor + 6], result.Value, reversed.Value, _active) : reversed;
        }
        for (int i = x; i < sp; i++)
        {
            Release(ref _stack[i]);
        }
        sp = x;
        return result;
    }

    /// <summary>(x &gt;= low) And (x &lt;= high), with the three descriptors from <paramref name="d"/>.</summary>
    private ScalarOutcome Within(int d, int x, int low, int high)
    {
        bool extGe = _stack[x].ExtendedDateTimeTag || _stack[low].ExtendedDateTimeTag;
        ScalarOutcome ge = extGe
            ? CompareExtendedDateTime(_descriptors[d], _stack[x], _stack[low])
            : ScalarKernel.Apply(_descriptors[d], _stack[x].Value, _stack[low].Value, _active);
        if (!ge.Succeeded)
        {
            return ge;
        }
        bool extLe = _stack[x].ExtendedDateTimeTag || _stack[high].ExtendedDateTimeTag;
        ScalarOutcome le = extLe
            ? CompareExtendedDateTime(_descriptors[d + 1], _stack[x], _stack[high])
            : ScalarKernel.Apply(_descriptors[d + 1], _stack[x].Value, _stack[high].Value, _active);
        return le.Succeeded ? ScalarKernel.Apply(_descriptors[d + 2], ge.Value, le.Value, _active) : le;
    }

    /// <summary>
    /// Chronological comparison involving at least one <c>DATETIME2</c> column or parameter
    /// (<c>evidence/r-q49-dt2-draftprops/dt2-select-compare-accdb</c>, <c>dt2-params-dao-querydef-accdb</c>):
    /// <list type="bullet">
    /// <item>Two <c>DATETIME2</c> operands (<c>D = D2</c>, <c>D &lt; D2</c>, <c>D &gt; D2</c>, or <c>D = p</c> with
    /// <c>PARAMETERS p DateTime2</c>): fail 3464 if either side is <c>Null</c>; otherwise compare chronologically.</item>
    /// <item>One <c>DATETIME2</c> operand against a literal or <c>DateTime</c> parameter: propagate <c>Null</c>; parse
    /// <c>BSTR</c> or <c>VT_DATE</c> chronologically; refuse unparseable values with 3464.</item>
    /// </list>
    /// </summary>
    private ScalarOutcome CompareExtendedDateTime(in ScalarDescriptor desc, in Slot left, in Slot right, bool propagateNull = false)
    {
        bool leftNull = left.Value.Vt == (ushort)VarType.Null;
        bool rightNull = right.Value.Vt == (ushort)VarType.Null;
        if (left.ExtendedDateTimeTag && right.ExtendedDateTimeTag && !propagateNull)
        {
            if (leftNull || rightNull)
            {
                LastFailureWasExtendedDateTimeComparison = true;
                return ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
            }
        }
        else if (leftNull || rightNull)
        {
            return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.Null });
        }
        if (!TryReadExtendedDateTimeArg(desc, left, out ExtendedDateTimeValue a, out ScalarOutcome fail)
            || !TryReadExtendedDateTimeArg(desc, right, out ExtendedDateTimeValue b, out fail))
        {
            LastFailureWasExtendedDateTimeComparison = true;
            return fail;
        }
        int cmp = a.CompareTo(b);
        bool truth = desc.Operation switch
        {
            ScalarOperation.Equal => cmp == 0,
            ScalarOperation.NotEqual => cmp != 0,
            ScalarOperation.Less => cmp < 0,
            ScalarOperation.LessOrEqual => cmp <= 0,
            ScalarOperation.Greater => cmp > 0,
            ScalarOperation.GreaterOrEqual => cmp >= 0,
            _ => false,
        };
        return ScalarOutcome.Of(new NativeVariant { Vt = (ushort)VarType.I2, Int64 = truth ? 0xFFFF : 0 });
    }

    private bool TryReadExtendedDateTimeBytes(in Slot slot, out ExtendedDateTimeValue dt2)
    {
        if (slot.HasBorrowedBytes)
        {
            ReadOnlySpan<byte> bytes = GetBorrowedBytes(slot);
            if (bytes.Length == ExtendedDateTimeCodec.PayloadBytes)
            {
                return ExtendedDateTimeCodec.TryDecode(bytes, out dt2);
            }
            dt2 = default;
            return false;
        }
        return TryReadExtendedDateTimeBytes(slot.Value, out dt2);
    }

    private static bool TryReadExtendedDateTimeBytes(in NativeVariant v, out ExtendedDateTimeValue dt2)
    {
        dt2 = default;
        if (v.Vt != (ushort)(VarType.Array | VarType.UI1) || v.Pointer == 0)
        {
            return false;
        }
        if (!SafeArrays.TryGetShape(v.Pointer, out (int Lower, int Count)[] shape, out _, out _)
            || shape.Length != 1
            || shape[0].Count != ExtendedDateTimeCodec.PayloadBytes)
        {
            return false;
        }
        ReadOnlySpan<byte> bytes = new(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), ExtendedDateTimeCodec.PayloadBytes);
        return ExtendedDateTimeCodec.TryDecode(bytes, out dt2);
    }

    private bool TryReadExtendedDateTimeArg(in ScalarDescriptor desc, in Slot slot, out ExtendedDateTimeValue dt2, out ScalarOutcome fail)
    {
        fail = default;
        if (slot.ExtendedDateTimeTag)
        {
            if (TryReadExtendedDateTimeBytes(slot, out dt2))
            {
                return true;
            }
            fail = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
            return false;
        }
        if (slot.Value.Vt == (ushort)VarType.Bstr)
        {
            if (ExtendedDateTimeCodec.TryParseText(Bstrs.Chars(slot.Value.Pointer), out dt2))
            {
                return true;
            }
            fail = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
            return false;
        }
        if (slot.Value.Vt == (ushort)VarType.Date)
        {
            if (ExtendedDateTimeCodec.TryFromOleDate(slot.Value.Double, out dt2))
            {
                return true;
            }
            fail = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
            return false;
        }
        dt2 = default;
        fail = ScalarOutcome.Fail(ScalarFailure.Ace(AceError.TypeMismatch, desc.Site, desc.Operation));
        return false;
    }

    private static bool TryParseStrictSignedInt(ReadOnlySpan<char> text, out int value)
    {
        value = 0;
        if (text.IsEmpty)
        {
            return false;
        }
        int start = text[0] == '-' ? 1 : 0;
        if (start >= text.Length)
        {
            return false;
        }
        for (int i = start; i < text.Length; i++)
        {
            if (!char.IsAsciiDigit(text[i]))
            {
                return false;
            }
        }
        return int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static readonly System.Buffers.SearchValues<char> UnprobedGuidDelimiters =
        System.Buffers.SearchValues.Create(['{', '}', '(', ')']);

    internal static bool IsRecordedNonMatchingGuidWhereText(ReadOnlySpan<char> text)
    {
        if (text.Length == 0 || Guid.TryParseExact(text, "D", out _))
        {
            return true;
        }
        if (text.Length >= 8
            && text.StartsWith("{guid ", StringComparison.OrdinalIgnoreCase)
            && text[^1] == '}'
            && Guid.TryParseExact(text.Slice(6, text.Length - 7).Trim(), "B", out _))
        {
            return true;
        }
        return !text.ContainsAny(UnprobedGuidDelimiters) && !Guid.TryParse(text, out _);
    }

    private static bool IsRecordedGuidTextParamEqualityInput(ReadOnlySpan<char> text) =>
        Guid.TryParseExact(text, "B", out _) || IsRecordedNonMatchingGuidWhereText(text);

    private static OleUDate ToExtendedUDate(ExtendedDateTimeValue dt2)
    {
        dt2.ToComponents(out int year, out int month, out int day, out int hour, out int minute, out int second, out _);
        DateTime d = new(year, month, day);
        return new OleUDate
        {
            St = new OleSystemTime
            {
                Year = (ushort)year,
                Month = (ushort)month,
                DayOfWeek = (ushort)d.DayOfWeek,
                Day = (ushort)day,
                Hour = (ushort)hour,
                Minute = (ushort)minute,
                Second = (ushort)second,
                Milliseconds = 0,
            },
            DayOfYear = (ushort)d.DayOfYear,
        };
    }

    /// <summary>
    /// The current row's value of field <paramref name="index"/>, as the DAO read path projects it (R-ORACLE-1
    /// FMT1-FAMILIES): Null, Yes/No as VT_BOOL, Byte UI1, Integer I2, Long I4, Currency CY, Single R4, Double R8, Date
    /// DATE, Decimal DECIMAL, Text and Memo as text, and bare-projected Binary and OLE as 0-based VT_ARRAY|VT_UI1
    /// (including 0-element arrays for non-Null 0-byte stored values, distinct from VT_NULL;
    /// evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb calls 125 &amp; 129, r-wire/read-dao,
    /// r-wire/ado-getrows-tags, r-def-cursor-dao/bulk-getrows-memo-binary).
    /// GUID fields and Binary/OLE inside expressions are refused when bound. A source with no cursor is a Null-extended
    /// row: every field reads Null.
    /// </summary>
    private bool Load(IRecordCursor? cursor, int index, ref Slot slot)
    {
        ColumnDescriptor column = _fields[index].Column;
        slot.Owned = false;
        slot.OwnedResource = null;
        slot.HasBorrowedBytes = false;
        slot.BorrowedBytesOffset = 0;
        slot.BorrowedBytesLength = 0;
        slot.BooleanTag = false;
        slot.ExtendedDateTimeTag = column.TypeCode == NativeTypes.ExtendedDateTime;
        slot.GuidTag = false;
        slot.ByteLiteralTag = false;
        slot.StoredFieldTag = true;
        if (cursor is null)
        {
            slot.Value = new NativeVariant { Vt = (ushort)VarType.Null };
            return true;
        }
        FieldResult read;
        if (column.TypeCode is NativeTypes.Text or NativeTypes.Memo)
        {
            TextFieldRead text = cursor.ReadText(column);
            if (text.HasText)
            {
                slot.Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Scratch(index, text.Shape.Units) };
                text.DecodeInto(new Span<char>((void*)slot.Value.Pointer, text.Shape.Units));
                return true;
            }
            read = text.Result;
        }
        else
        {
            read = cursor.Read(column);
        }
        if (!read.Succeeded)
        {
            // Reading a field of a deleted row fails 3167 ("Record is deleted."; r-txn-1b/rs-types-after-rollback calls
            // 41[0..2], r-def-cursor-dao/delete-by-other-cursor-current-row calls 56, 63). Other cursor failures stay named.
            LastFailure = read.Failure == CursorFailure.DeletedRecord
                ? ExpressionFailure.Ace(ExpressionPhase.Evaluate, 3167, ExpressionMessages.RecordDeleted)
                : ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldRead", $"field {column.Name} cannot be read: {read.Failure} {read.Detail}");
            return false;
        }
        NativeValue v = read.Value;
        if (v.Kind is NativeKind.Binary or NativeKind.LongBinary or NativeKind.ExtendedDateTime)
        {
            // evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb (39636e482a.a1 calls 125 & 129:
            // ADO reads 0-element VT_ARRAY|VT_UI1; call 221 DAO reads non-Null null-SAFEARRAY VT_ARRAY|VT_UI1):
            // Non-Null 0-byte Binary and LongBinary values materialize as 0-element VT_ARRAY|VT_UI1 (distinct from VT_NULL).
            // Perf-8: borrow bytes in evaluator's managed scratch arena during VM execution; materialize an unmanaged
            // SAFEARRAY only if the slot escapes Evaluate/EvaluateCell or crosses an external row/host boundary.
            if (v.Bytes is { Length: > 0 } || (v.Kind is NativeKind.Binary or NativeKind.LongBinary && v.Bytes is not null))
            {
                BorrowBytes(v.Bytes!, out int offset, out int length);
                slot.Value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = 0 };
                slot.Owned = false;
                slot.HasBorrowedBytes = true;
                slot.BorrowedBytesOffset = offset;
                slot.BorrowedBytesLength = length;
            }
            else
            {
                slot.Value = new NativeVariant { Vt = (ushort)VarType.Null };
            }
            return true;
        }
        if (v.Kind == NativeKind.Text)
        {
            string textValue = v.Text ?? "";
            nint ptr = Scratch(index, textValue.Length);
            textValue.AsSpan().CopyTo(new Span<char>((void*)ptr, textValue.Length));
            slot.Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = ptr };
            return true;
        }
        if (v.Kind == NativeKind.Guid && v.Bytes is { Length: 16 } guidBytes)
        {
            // evidence/r-q54-excl-ddl-ix-cmd/field-meta-and-lockwait-accdb, field-meta-and-lockwait-mdb calls 136, 144, 152:
            // GUID projects as VT_BSTR "{guid {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}}" (uppercase braced).
            string formatted = "{guid " + new Guid(guidBytes).ToString("B").ToUpperInvariant() + "}";
            nint ptr = Scratch(index, formatted.Length);
            formatted.AsSpan().CopyTo(new Span<char>((void*)ptr, formatted.Length));
            slot.Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = ptr };
            slot.GuidTag = true;
            return true;
        }
        if (v.Kind == NativeKind.CalculatedError)
        {
            LastFailure = v.Integer switch
            {
                AceError.Overflow => ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.Overflow, "Overflow"),
                AceError.DivisionByZero => ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.DivisionByZero, "Division by zero"),
                13 => ExpressionFailure.Ace(ExpressionPhase.Evaluate, 13, "Type mismatch"),
                _ => ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.CalculatedError", $"field {column.Name} stores unrecorded calculated error {v.Integer}"),
            };
            return false;
        }
        slot.Value = v.Kind switch
        {
            NativeKind.Null => new NativeVariant { Vt = (ushort)VarType.Null },
            NativeKind.Boolean => new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = v.Boolean ? 0xFFFF : 0 },
            NativeKind.Byte => new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = (byte)v.Integer },
            NativeKind.Integer => new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)(short)v.Integer },
            NativeKind.Long => new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)(int)v.Integer },
            NativeKind.BigInt => new NativeVariant { Vt = (ushort)VarType.I8, Int64 = v.Integer },
            NativeKind.Currency => new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = v.Integer },
            NativeKind.Single => new NativeVariant { Vt = (ushort)VarType.R4, Int64 = (uint)v.Bits },
            NativeKind.Double => new NativeVariant { Vt = (ushort)VarType.R8, Int64 = (long)v.Bits },
            NativeKind.DateTime => new NativeVariant { Vt = (ushort)VarType.Date, Int64 = (long)v.Bits },
            NativeKind.Decimal => Decimal(v.Decimal, column),
            _ => default,
        };
        if (slot.Value.Vt == (ushort)VarType.Empty)
        {
            LastFailure = ExpressionFailure.Open(ExpressionPhase.Evaluate, "NotModelled.FieldType", $"field {column.Name} gives a {v.Kind} value");
            return false;
        }
        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 418, 558):
        // VarType(stored YesNo) is 2 (Integer), unlike CBool/IsNull/slot VT_BOOL (BooleanTag=true -> 11).
        slot.BooleanTag = false;
        return true;
    }

    /// <summary>
    /// A Decimal field as VT_DECIMAL (r-ORACLE-1 OR-WIRE; W-04/private-codecs; r-ado-1b/param-decimal-scale #29/#70;
    /// r-dec-read/accdb-daofield-sql-literal #73/#74/#85/#116): precision-38 base columns (DAO CreateField Decimal,
    /// Precision=38, Scale=0) project their stored Lo32 word into Mid32 with Scale=0 in expressions whenever the
    /// stored value fits Automation DECIMAL's 96 bits and scale 28 (SelectCursor.Read keeps bare DAO reads at
    /// NotModelled.FieldType -> 3000; values outside 96-bit/scale-28 give Empty, which the load names).
    /// </summary>
    private static NativeVariant Decimal(NativeDecimal value, ColumnDescriptor column)
    {
        if (!value.FitsAutomation)
        {
            return default;
        }
        if (column is { CalculatedResultType: null, NumericPrecision: 38, NumericScale: 0 })
        {
            // r-dec-read/accdb-daofield-sql-literal #74/#77/#85/#116, r-ado-1b/param-decimal-scale #70:
            // DAO CreateField DECIMAL(38,0) stores 4x32-bit words where w1=High32 and w3=(uint)Low64;
            // ACE expressions evaluate Lo32=0, Mid32=(uint)Low64, High32=value.High32, Scale=0 (sign preserved).
            return OwnedVariant.DecimalCell(new DecimalValue(
                0,
                value.Negative,
                value.High32,
                (value.Low64 & 0xFFFF_FFFFUL) << 32));
        }
        return OwnedVariant.DecimalCell(new DecimalValue(value.Scale, value.Negative, value.High32, value.Low64));
    }

    /// <summary>
    /// The scratch of a field load, laid out as a BSTR (a 4-byte length prefix, the units, a NUL) and sized for
    /// <paramref name="units"/>: allocated once and grown only for a longer value. The program owns it; it never
    /// leaves the evaluation (a kernel result that keeps a text copies it into a BSTR of its own).
    /// </summary>
    private nint Scratch(int index, int units)
    {
        if (_scratchUnits[index] < units || _scratch[index] == 0)
        {
            if (_scratch[index] != 0)
            {
                NativeMemory.Free((void*)(_scratch[index] - 4));
            }
            int capacity = Math.Max(units, 64);
            byte* block = (byte*)NativeMemory.Alloc((nuint)(4 + (2 * capacity) + 2));
            _scratch[index] = (nint)(block + 4);
            _scratchUnits[index] = capacity;
        }
        byte* b = (byte*)_scratch[index];
        *(uint*)(b - 4) = (uint)(2 * units);
        *(char*)(b + (2 * units)) = '\0';
        return _scratch[index];
    }

    private nint GetOrMaterializeConstantBstr(int index, ReadOnlyMemory<byte> rawBytes)
    {
        nint[] bstrs = _constantBstrs!;
        nint ptr = bstrs[index];
        if (ptr == 0)
        {
            ptr = Bstrs.FromBytes(rawBytes.Span);
            bstrs[index] = ptr;
            ConstantBstrMaterializations++;
        }
        return ptr;
    }

    private void BorrowBytes(ReadOnlySpan<byte> source, out int offset, out int length)
    {
        length = source.Length;
        offset = _borrowedBinaryPos;
        if (length == 0)
        {
            return;
        }
        int needed = checked(_borrowedBinaryPos + length);
        if (_borrowedBinaryBuf is null)
        {
            _borrowedBinaryBuf = new byte[Math.Max(256, needed)];
        }
        else if (needed > _borrowedBinaryBuf.Length)
        {
            int nextSize = Math.Max(needed, _borrowedBinaryBuf.Length * 2);
            Array.Resize(ref _borrowedBinaryBuf, nextSize);
        }
        source.CopyTo(_borrowedBinaryBuf.AsSpan(offset, length));
        _borrowedBinaryPos = needed;
    }

    private ReadOnlySpan<byte> GetBorrowedBytes(in Slot slot) =>
        slot.BorrowedBytesLength == 0
            ? ReadOnlySpan<byte>.Empty
            : _borrowedBinaryBuf.AsSpan(slot.BorrowedBytesOffset, slot.BorrowedBytesLength);

    /// <summary>
    /// Materializes a borrowed <c>DATETIME2</c>/Binary scratch slot into an owned 0-based 1D <c>VT_ARRAY | VT_UI1</c>
    /// <c>SAFEARRAY</c> only when escaping <see cref="Evaluate(IExpressionRow)"/>/<see cref="EvaluateCell(IExpressionRow, out EvalCell, out ExpressionFailure?)"/>
    /// or crossing into an external subquery/domain/host boundary (Perf-8).
    /// </summary>
    private void EnsureMaterialized(ref Slot slot)
    {
        if (!slot.HasBorrowedBytes)
        {
            return;
        }
        ReadOnlySpan<byte> bytes = GetBorrowedBytes(slot);
        nint array = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        SafeArrayMaterializations++;
        if (bytes.Length > 0)
        {
            bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(array, 0), bytes.Length));
        }
        slot.Value = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = array };
        slot.Owned = true;
        slot.HasBorrowedBytes = false;
        slot.BorrowedBytesOffset = 0;
        slot.BorrowedBytesLength = 0;
    }

    private static void Release(ref Slot slot)
    {
        if (slot.OwnedResource is { } ownedResource)
        {
            ownedResource.Dispose();
            slot.OwnedResource = null;
            slot.Owned = false;
        }
        else if (slot.Owned)
        {
            if (slot.Value.Vt == (ushort)(VarType.Array | VarType.UI1) && slot.Value.Pointer != 0)
            {
                using OwnedVariant owned = OwnedVariant.TakeArray(slot.Value.Pointer, VarType.UI1);
            }
            else
            {
                ScalarOutcome.Of(slot.Value).Clear();
            }
            slot.Owned = false;
        }
        slot.Value = default;
        slot.BooleanTag = false;
        slot.ExtendedDateTimeTag = false;
        slot.GuidTag = false;
        slot.ByteLiteralTag = false;
        slot.StoredFieldTag = false;
        slot.HasBorrowedBytes = false;
        slot.BorrowedBytesOffset = 0;
        slot.BorrowedBytesLength = 0;
    }

    private LikePattern GetOrCompileDynamicLikePattern(ReadOnlySpan<char> pattern, bool ansi92)
    {
        ref Dictionary<string, LikePattern>? cache = ref ansi92 ? ref _dynamicLikeAnsi92Cache : ref _dynamicLikeCache;
        if (cache is not null && cache.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(pattern, out LikePattern? hit))
        {
            return hit;
        }
        LikePattern compiled = LikePattern.Compile(pattern, ansi92);
        cache ??= new Dictionary<string, LikePattern>(StringComparer.Ordinal);
        if (cache.Count < MaxDynamicLikeCacheEntries)
        {
            cache[pattern.ToString()] = compiled;
        }
        return compiled;
    }

    private void StoreTempSlot(ref Slot src, ref Slot dst)
    {
        Release(ref dst);
        dst = src;
        if (src.HasBorrowedBytes)
        {
            // Borrowed bytes live in _borrowedBinaryBuf for the entire Run() call: zero copy and zero SAFEARRAY alloc.
            return;
        }
        if (src.Owned || src.OwnedResource is not null)
        {
            src.Owned = false;
            src.OwnedResource = null;
        }
        else if (src.Value.Vt == (ushort)VarType.Bstr && src.Value.Pointer != 0)
        {
            ReadOnlySpan<byte> rawBytes = Bstrs.Bytes(src.Value.Pointer);
            nint copy = Bstrs.FromBytes(rawBytes);
            dst.Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = copy };
            dst.Owned = true;
        }
        else if (src.Value.Vt == (ushort)(VarType.Array | VarType.UI1) && src.Value.Pointer != 0)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(src.Value.Pointer);
            if (shape.Length == 1)
            {
                (int lower, int count) = shape[0];
                nint copy = SafeArrays.Create(VarType.UI1, (lower, count));
                SafeArrayMaterializations++;
                NativeVariant copyVar = new() { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = copy };
                try
                {
                    if (count > 0)
                    {
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(src.Value.Pointer, lower), count)
                            .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, lower), count));
                    }
                }
                catch
                {
                    ScalarOutcome.Of(copyVar).Clear();
                    throw;
                }
                dst.Value = copyVar;
                dst.Owned = true;
            }
        }
    }

    private void ReleaseTemps()
    {
        for (int i = 0; i < _temps.Length; i++)
        {
            Release(ref _temps[i]);
        }
    }

    private void Unwind(int sp)
    {
        for (int i = 0; i < sp; i++)
        {
            Release(ref _stack[i]);
        }
        if (_temps.Length > 0)
        {
            ReleaseTemps();
        }
    }
}
