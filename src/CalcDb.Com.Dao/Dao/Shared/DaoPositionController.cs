using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com.Dao;

/// <summary>
/// Classification of the optional <c>StartBookmark</c> argument to <c>Recordset.Move(Rows, [StartBookmark])</c>.
/// </summary>
internal enum DaoStartBookmarkKind : byte
{
    Omitted,
    InvalidBookmark3159,
    ByteArray,
    Refused,
}

/// <summary>
/// Shared DAO non-bookmark positioning, movement, forward-only guard, argument coercion, and <c>StartBookmark</c>
/// controller unifying <see cref="RecordsetObject"/> and <see cref="SelectRecordsetObject"/>
/// (W-08 / W-09 / R-DAO-1 / R-CURSOR-1; sealed in
/// <c>evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-accdb</c>,
/// <c>evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-mdb</c>,
/// <c>evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb</c>, and
/// <c>evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-mdb</c>).
/// </summary>
internal static unsafe class DaoPositionController
{
    /// <summary>True when a recordset is forward-only by cursor type (<c>dbOpenForwardOnly = 8</c>) or option bit (<c>dbForwardOnly = 256</c>).</summary>
    public static bool IsForwardOnly(int recordsetType, int options) =>
        recordsetType == 8 || (options & 256) != 0;

    /// <summary>
    /// True when <c>MoveLast([Options])</c> received a non-zero <c>Options</c> argument (omitted, <c>Missing</c>,
    /// and coerced <c>0</c> all run plain <c>MoveLast</c>).
    /// </summary>
    public static bool HasNonZeroMoveLastOptions(ReadOnlySpan<nint> args)
    {
        if (args.Length == 0 || args[0] == 0)
        {
            return false;
        }
        NativeVariant* cell = Args.Cell(args[0]);
        if (TypedCall.IsMissing(cell))
        {
            return false;
        }
        return Args.Int32(args[0], omitted: 0) is not 0;
    }

    /// <summary>
    /// Maps a coerced DAO <c>PercentPosition</c> Single value over <paramref name="count"/> populated rows to its
    /// 0-based target ordinal using ACE 16's x64 IEEE-754 Single multiplication and truncation semantics
    /// (<c>evidence/r-q117-dao-count-and-positions/positions-put-args-edges-accdb</c> calls 413..467, 1105;
    /// <c>evidence/r-q117-dao-count-and-positions/positions-put-args-edges-mdb</c>;
    /// <c>evidence/r-cursor-1b/percent-assign-bounds</c>):
    /// <c>scaled = (percent * (float)count) / 100.0f</c>, truncated via signed 64-bit integer conversion and narrowed
    /// to 32-bit <c>LONG</c>; returns <see langword="true"/> when the resulting ordinal lies in <c>[0, count]</c>
    /// (with <c>target == count</c> clamping to <c>count - 1</c> at the caller), or <see langword="false"/> for 3001.
    /// </summary>
    public static bool TryComputePercentPositionTarget(float percent, long count, out int target)
    {
        target = 0;
        if (!float.IsFinite(percent))
        {
            return false;
        }
        float scaled = (percent * (float)count) / 100.0f;
        if (!float.IsFinite(scaled))
        {
            return false;
        }
        long asInt64 = scaled >= -9223372036854775808.0f && scaled < 9223372036854775808.0f
            ? (long)scaled
            : long.MinValue;
        int ordinal = unchecked((int)asInt64);
        if (ordinal < 0 || ordinal > count)
        {
            return false;
        }
        target = ordinal;
        return true;
    }

    /// <summary>
    /// Shared <c>AdmitsByRefScalarArgument</c> policy for DAO recordset positioning, movement, and find/seek members
    /// across <see cref="RecordsetObject"/> and <see cref="SelectRecordsetObject"/>.
    /// </summary>
    public static bool AdmitsByRefScalarArgument(
        MemberDecl member,
        int parameter,
        ReadOnlySpan<nint> args,
        bool isMdb,
        bool isSelectRecordset)
    {
        if (parameter != 0)
        {
            return false;
        }
        if (member.Kind == InvokeKind.PropertyPut && member.Name == "AbsolutePosition")
        {
            if (isSelectRecordset)
            {
                return true;
            }
            // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb (call 333),
            // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-mdb (call 333):
            // table-opened dynaset AbsolutePosition put admits ByRef VT_I4 on both ACCDB and Jet 4 MDB.
            return (VarType)ByRefValues.Dereference(Args.Cell(args[0])).Vt == VarType.I4;
        }
        if (member.Kind == InvokeKind.PropertyPut && member.Name == "PercentPosition")
        {
            return isSelectRecordset || !isMdb;
        }
        if (member.Name == "MoveLast")
        {
            // evidence/r-q94-ready-gate/distinct-memo-and-w163-com-edges-accdb-mdb (calls 42-63, 131-166) and
            // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (calls 361, 414):
            // MoveLast(Options) admits ByRef VT_I4, VT_I2, Empty, and BSTR on both ACCDB and Jet 4 MDB.
            return (VarType)ByRefValues.Dereference(Args.Cell(args[0])).Vt
                is VarType.I4 or VarType.I2 or VarType.Empty or VarType.Bstr;
        }
        if (member.Name == "Move")
        {
            return !isMdb || (VarType)ByRefValues.Dereference(Args.Cell(args[0])).Vt == VarType.I4;
        }
        if (member.Name is "FindFirst" or "FindLast" or "FindNext" or "FindPrevious")
        {
            return true;
        }
        return !isSelectRecordset && member.Name == "Seek";
    }

    /// <summary>
    /// Shared <c>ScalarArgumentRefusal</c> policy refusing unrecorded source VarTypes before <c>IDispatch</c> coercion
    /// across <see cref="RecordsetObject"/> and <see cref="SelectRecordsetObject"/>
    /// (<c>evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb</c>,
    /// <c>evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-mdb</c> calls 319..361, 372..414).
    /// </summary>
    public static Failure? ScalarArgumentRefusal(
        MemberDecl member,
        int parameter,
        VarType sourceType,
        bool fromByRef,
        bool isSelectRecordset)
    {
        if (parameter != 0)
        {
            return null;
        }
        switch (member.Name)
        {
            case "MoveLast":
                if (fromByRef)
                {
                    return sourceType is VarType.I4 or VarType.I2 or VarType.Empty or VarType.Bstr
                        ? null
                        : Failure.NotModelled(
                            "NotModelled.MoveLastOptionsType",
                            $"Recordset.MoveLast with ByRef {sourceType} Options argument (only ByRef VT_I4, VT_I2, Empty, and BSTR are recorded)");
                }
                return sourceType is VarType.I4 or VarType.I2 or VarType.UI1 or VarType.R8 or VarType.Bool or VarType.Null or VarType.Empty or VarType.Bstr
                    ? null
                    : Failure.NotModelled(
                        "NotModelled.MoveLastOptionsType",
                        $"Recordset.MoveLast with {sourceType} Options argument (only omitted, Missing, VT_I4, VT_I2, VT_UI1, VT_R8, VT_BOOL, VT_NULL, VT_EMPTY, and VT_BSTR are recorded)");

            case "Move":
                if (fromByRef)
                {
                    return sourceType is VarType.I4 or VarType.I2 or VarType.UI1 or VarType.Bool or VarType.Empty or VarType.Null or VarType.R8 or VarType.Bstr
                        ? null
                        : Failure.NotModelled(
                            "NotModelled.MoveArgumentType",
                            $"Recordset.Move with ByRef {sourceType} argument (only I4, I2, UI1, Bool, Empty, Null, R8 and BSTR are recorded)");
                }
                return sourceType is VarType.I4 or VarType.I2 or VarType.UI1 or VarType.Bool or VarType.Empty or VarType.Null or VarType.R4 or VarType.R8 or VarType.Currency or VarType.Date or VarType.Bstr
                    ? null
                    : Failure.NotModelled(
                        "NotModelled.MoveArgumentType",
                        $"Recordset.Move with {sourceType} argument (only I4, I2, UI1, Bool, Empty, Null, R4, R8, Currency, Date and BSTR are recorded)");

            case "AbsolutePosition" when member.Kind == InvokeKind.PropertyPut:
                return sourceType is VarType.I4 or VarType.I2 or VarType.UI1 or VarType.R4 or VarType.R8
                    or VarType.Date or VarType.Currency or VarType.Bstr or VarType.Bool or VarType.Empty or VarType.Null
                    ? null
                    : Failure.NotModelled(
                        "NotModelled.AbsolutePositionArgumentType",
                        $"Recordset.AbsolutePosition put with {sourceType} argument (only I4, I2, UI1, R4, R8, Date, Currency, BSTR, Bool, Empty and Null are recorded)");

            case "PercentPosition" when member.Kind == InvokeKind.PropertyPut:
                if (!isSelectRecordset && fromByRef)
                {
                    // Preserve unrecorded ByRef PercentPosition VarType gates on table-opened Recordsets (r-q35-byref-args).
                    return sourceType is VarType.I4 or VarType.R4 or VarType.R8 or VarType.Bstr or VarType.Empty or VarType.Null
                        ? null
                        : Failure.NotModelled(
                            "NotModelled.PercentPositionArgumentType",
                            $"Recordset.PercentPosition put with ByRef {sourceType} argument (only ByRef I4, R4, R8, BSTR, Empty and Null are recorded)");
                }
                return sourceType is VarType.I4 or VarType.I2 or VarType.UI1 or VarType.R4 or VarType.R8
                    or VarType.Date or VarType.Currency or VarType.Bstr or VarType.Bool or VarType.Empty or VarType.Null
                    ? null
                    : Failure.NotModelled(
                        "NotModelled.PercentPositionArgumentType",
                        $"Recordset.PercentPosition put with {sourceType} argument (only I4, I2, UI1, R4, R8, Date, Currency, BSTR, Bool, Empty and Null are recorded)");

            case "Seek" when !isSelectRecordset:
                return sourceType is VarType.Bstr or VarType.Empty or VarType.Null or VarType.I2 or VarType.I4 or VarType.R8 or VarType.Date or VarType.Bool
                    ? null
                    : Failure.NotModelled(
                        "NotModelled.SeekComparisonType",
                        $"Recordset.Seek comparison with {sourceType} argument (only BSTR, Empty, Null, I2, I4, R8, Date and Bool are recorded)");

            case "FindFirst" or "FindLast" or "FindNext" or "FindPrevious":
                return sourceType is VarType.Bstr or VarType.Empty or VarType.Null or VarType.I2 or VarType.I4 or VarType.R8 or VarType.Date or VarType.Bool
                    ? null
                    : Failure.NotModelled(
                        "NotModelled.FindCriteriaType",
                        $"Recordset.{member.Name} criteria with {sourceType} argument (only BSTR, Empty, Null, I2, I4, R8, Date and Bool are recorded)");

            default:
                return null;
        }
    }

    /// <summary>
    /// Shared <c>ArgumentConversionFailure</c> mapping for DAO recordset scalar parameters:
    /// <c>Missing</c> fails <c>3001</c> with <c>IErrorInfo</c>, <c>TypeMismatch</c> fails <c>3421</c> with
    /// <c>IErrorInfo</c>, and <c>Overflow</c> on <c>AbsolutePosition</c>/<c>PercentPosition</c> put fails <c>3001</c>
    /// with <c>IErrorInfo</c>
    /// (<c>evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-accdb</c> call 84,
    /// <c>evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb</c> calls 331, 384).
    /// </summary>
    public static Failure ArgumentConversionFailure(DaoObject caller, MemberDecl member, ArgumentConversion conversion) =>
        conversion.Reason switch
        {
            ArgumentConversionReason.Missing => Failure.Dao(3001, caller.Source, DaoErrors.InvalidArgument) with { PublishesErrorInfo = true },
            ArgumentConversionReason.TypeMismatch => Failure.Dao(3421, caller.Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true },
            ArgumentConversionReason.Overflow when member.Kind == InvokeKind.PropertyPut && member.Name is "AbsolutePosition" or "PercentPosition" =>
                Failure.Dao(3001, caller.Source, DaoErrors.InvalidArgument) with { PublishesErrorInfo = true },
            _ => Failure.NotModelled(
                "NotModelled.RecordsetArgumentConversion",
                $"Recordset.{member.Name} parameter {conversion.Parameter} ({conversion.SourceType}) failed coercion with 0x{conversion.HResult:X8} (not recorded)"),
        };

    /// <summary>
    /// Parse a direct <c>AbsolutePosition</c> put argument into <c>VT_I4</c> (for direct vtable or unit calls where
    /// <c>IDispatch</c> did not pre-coerce): <c>DISP_E_TYPEMISMATCH</c> fails <c>3421</c> with <c>IErrorInfo</c>;
    /// <c>DISP_E_OVERFLOW</c> fails <c>3001</c> with <c>IErrorInfo</c>.
    /// </summary>
    public static bool TryParseAbsolutePositionArg(
        DaoObject caller,
        nint value,
        uint lcid,
        out int target,
        out CallResult error)
    {
        target = 0;
        error = default;
        if (value == 0)
        {
            return true;
        }
        if (!OwnedVariant.TryChangeScalar(Args.Cell(value), VarType.I4, lcid, out NativeVariant converted, out int hr))
        {
            error = hr switch
            {
                HResults.DISP_E_TYPEMISMATCH => caller.Fail(3421, DaoErrors.ConversionError, publishesErrorInfo: true),
                HResults.DISP_E_OVERFLOW => caller.Fail(3001, DaoErrors.InvalidArgument, publishesErrorInfo: true),
                _ => CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AbsolutePositionArgumentConversion",
                    $"Recordset.AbsolutePosition put failed coercion with 0x{hr:X8} (not recorded)")),
            };
            return false;
        }
        target = (int)converted.Int64;
        return true;
    }

    /// <summary>
    /// Parse a direct <c>PercentPosition</c> put argument into <c>VT_R4</c>: <c>DISP_E_TYPEMISMATCH</c> fails
    /// <c>3421</c> with <c>IErrorInfo</c>; <c>DISP_E_OVERFLOW</c> fails <c>3001</c> with <c>IErrorInfo</c>.
    /// </summary>
    public static bool TryParsePercentPositionArg(
        DaoObject caller,
        nint value,
        uint lcid,
        out float percent,
        out CallResult error)
    {
        percent = 0f;
        error = default;
        if (value == 0)
        {
            return true;
        }
        if (!OwnedVariant.TryChangeScalar(Args.Cell(value), VarType.R4, lcid, out NativeVariant changed, out int hr))
        {
            error = hr switch
            {
                HResults.DISP_E_TYPEMISMATCH => caller.Fail(3421, DaoErrors.ConversionError, publishesErrorInfo: true),
                HResults.DISP_E_OVERFLOW => caller.Fail(3001, DaoErrors.InvalidArgument, publishesErrorInfo: true),
                _ => CallResult.Fail(Failure.NotModelled(
                    "NotModelled.PercentPositionArgumentConversion",
                    $"Recordset.PercentPosition put failed coercion with 0x{hr:X8} (not recorded)")),
            };
            return false;
        }
        percent = BitConverter.Int32BitsToSingle((int)changed.Int64);
        return true;
    }

    /// <summary>
    /// Compute storage-order <c>PercentPosition</c> on a <see cref="TableCursor"/> after deleting its current row
    /// (<c>evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-accdb</c> calls 110..114,
    /// <c>evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-mdb</c> calls 110..114:
    /// <c>MoveLast(); Delete(); PercentPosition() -&gt; 98.333336</c>).
    /// </summary>
    public static bool TryComputeDeletedTableStoragePercent(
        PageSource source,
        FormatDescriptor format,
        TableDefinition table,
        ulong extent,
        RowId deletedRow,
        out float percent)
    {
        percent = 0f;
        using ScanNavigator? scan = ScanNavigator.Open(source, format, table, extent, out _);
        if (scan is null)
        {
            return false;
        }
        if (scan.PagePosition(deletedRow, out _) is not (int page, int rank, int live) || live <= 0 || scan.PageCount <= 0)
        {
            return false;
        }
        int clampedRank = Math.Min(rank, live - 1);
        percent = (float)(100.0 * ((double)page * live + clampedRank) / ((double)scan.PageCount * live));
        return true;
    }

    /// <summary>
    /// Classify the <c>StartBookmark</c> argument of <c>Recordset.Move(Rows, [StartBookmark])</c> for table-opened
    /// (<see cref="RecordsetObject"/>) and SELECT (<see cref="SelectRecordsetObject"/>) recordsets
    /// (<c>evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb</c> calls 363..366, 416..419, 423..424;
    /// <c>evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-mdb</c> calls 363..366, 416..419, 423..424).
    /// </summary>
    public static DaoStartBookmarkKind ClassifyStartBookmark(
        nint startBookmark,
        int recordsetType,
        int options,
        bool isSelectRecordset,
        out CallResult refusal)
    {
        refusal = default;
        if (startBookmark == 0)
        {
            return DaoStartBookmarkKind.Omitted;
        }
        NativeVariant sbDeref = ByRefValues.Dereference(Args.Cell(startBookmark));
        NativeVariant* sb = &sbDeref;
        VarType sbVt = (VarType)sb->Vt;
        if (TypedCall.IsMissing(sb))
        {
            return DaoStartBookmarkKind.Omitted;
        }
        if (isSelectRecordset)
        {
            if (IsForwardOnly(recordsetType, options))
            {
                refusal = CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetMoveStartBookmark",
                    $"Move with {sbVt} StartBookmark on type {recordsetType} (options 0x{options:X}) SELECT recordset (not recorded)"));
                return DaoStartBookmarkKind.Refused;
            }
            if (recordsetType == 4)
            {
                if (sbVt is VarType.Empty or VarType.Null)
                {
                    return DaoStartBookmarkKind.Omitted;
                }
                if (sbVt == VarType.I4)
                {
                    return DaoStartBookmarkKind.InvalidBookmark3159;
                }
                if (sbVt == (VarType.Array | VarType.UI1) && sb->Pointer != 0 && SafeArrays.ElementType(sb->Pointer) == VarType.UI1)
                {
                    (int Lower, int Count)[] shape = SafeArrays.Shape(sb->Pointer);
                    if (shape.Length == 1 && shape[0].Count == 0)
                    {
                        return DaoStartBookmarkKind.Omitted;
                    }
                    refusal = CallResult.Fail(Failure.NotModelled(
                        "NotModelled.QueryRecordsetMoveStartBookmark",
                        "Move with a non-empty or multi-dimensional Byte array StartBookmark on a SELECT snapshot recordset (not recorded)"));
                    return DaoStartBookmarkKind.Refused;
                }
                refusal = CallResult.Fail(Failure.NotModelled(
                    "NotModelled.QueryRecordsetMoveStartBookmark",
                    $"Move with StartBookmark of type {sbVt} on a SELECT snapshot recordset (not recorded)"));
                return DaoStartBookmarkKind.Refused;
            }
            if (recordsetType == 2)
            {
                if (sbVt is VarType.I4 or VarType.Bool)
                {
                    return DaoStartBookmarkKind.InvalidBookmark3159;
                }
                if (sbVt == VarType.Bstr && sb->Pointer != 0 && !Bstrs.Chars(sb->Pointer).IsEmpty)
                {
                    return DaoStartBookmarkKind.InvalidBookmark3159;
                }
                if (sbVt == (VarType.Array | VarType.UI1) && sb->Pointer != 0 && SafeArrays.ElementType(sb->Pointer) == VarType.UI1)
                {
                    (int Lower, int Count)[] shape = SafeArrays.Shape(sb->Pointer);
                    if (shape.Length == 1 && shape[0].Count > 0)
                    {
                        return DaoStartBookmarkKind.ByteArray;
                    }
                }
            }
            refusal = CallResult.Fail(Failure.NotModelled(
                "NotModelled.QueryRecordsetMoveStartBookmark",
                $"Move with {sbVt} StartBookmark on type {recordsetType} (options 0x{options:X}) SELECT recordset (not recorded)"));
            return DaoStartBookmarkKind.Refused;
        }

        // Table-opened RecordsetObject:
        if (sbVt is VarType.Empty or VarType.Null)
        {
            return DaoStartBookmarkKind.Omitted;
        }
        if (sbVt == VarType.Bstr)
        {
            if (sb->Pointer == 0 || Bstrs.Chars(sb->Pointer).IsEmpty)
            {
                return DaoStartBookmarkKind.Omitted;
            }
            if (recordsetType == 2 && !IsForwardOnly(recordsetType, options))
            {
                return DaoStartBookmarkKind.InvalidBookmark3159;
            }
            refusal = CallResult.Fail(Failure.NotModelled(
                "NotModelled.MoveStartBookmarkNonEmptyBstr",
                "Move with a non-empty BSTR StartBookmark (not recorded on this cursor type)"));
            return DaoStartBookmarkKind.Refused;
        }
        if (sbVt == VarType.I4)
        {
            if (recordsetType is 1 or 2 or 4 && !IsForwardOnly(recordsetType, options))
            {
                return DaoStartBookmarkKind.InvalidBookmark3159;
            }
            refusal = CallResult.Fail(Failure.NotModelled(
                "NotModelled.MoveStartBookmarkCursorType",
                $"Move with VT_I4 StartBookmark on type {recordsetType} recordset (not recorded)"));
            return DaoStartBookmarkKind.Refused;
        }
        if (sbVt == VarType.Bool)
        {
            if (recordsetType == 2 && !IsForwardOnly(recordsetType, options))
            {
                return DaoStartBookmarkKind.InvalidBookmark3159;
            }
            refusal = CallResult.Fail(Failure.NotModelled(
                "NotModelled.MoveStartBookmarkType",
                $"Move with StartBookmark of type {sbVt} on type {recordsetType} recordset (not recorded)"));
            return DaoStartBookmarkKind.Refused;
        }
        if (sbVt == (VarType.Array | VarType.UI1) && sb->Pointer != 0 && SafeArrays.ElementType(sb->Pointer) == VarType.UI1)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(sb->Pointer);
            if (shape.Length != 1)
            {
                refusal = CallResult.Fail(Failure.NotModelled(
                    "NotModelled.MoveStartBookmarkShape",
                    $"Move with a {shape.Length}D Byte array StartBookmark (not recorded)"));
                return DaoStartBookmarkKind.Refused;
            }
            if (shape[0].Count == 0)
            {
                return DaoStartBookmarkKind.Omitted;
            }
            if (recordsetType is 1 or 2 or 4 && !IsForwardOnly(recordsetType, options))
            {
                return DaoStartBookmarkKind.ByteArray;
            }
            refusal = CallResult.Fail(Failure.NotModelled(
                "NotModelled.MoveStartBookmarkCursorType",
                $"Move with Byte array StartBookmark on type {recordsetType} recordset (not recorded)"));
            return DaoStartBookmarkKind.Refused;
        }
        refusal = CallResult.Fail(Failure.NotModelled(
            "NotModelled.MoveStartBookmarkType",
            $"Move with StartBookmark of type {sbVt} (not recorded)"));
        return DaoStartBookmarkKind.Refused;
    }
}
