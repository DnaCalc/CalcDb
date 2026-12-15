namespace CalcDb.Storage.Browser;

/// <summary>Result of checked 64-bit file range / JS safe-integer / format-limit validation before narrowing (II-14 §§7, 10; T-PLAT-07).</summary>
public sealed record BrowserRangeValidation(bool IsValid, ByteRange Range, string? RefusalReason, string Detail);

/// <summary>
/// Rich browser non-transfer operation receipt (truncate/extent/flush) preserving operation, observed extent,
/// native cause, exception name, and possible-effect range (II-14 §7, T-PLAT-11).
/// </summary>
public sealed record BrowserOperationReceipt
{
    public required string Operation { get; init; }

    public required bool Succeeded { get; init; }

    public ulong? ExtentBefore { get; init; }

    public ulong? RequestedExtent { get; init; }

    public ulong? ObservedExtentAfter { get; init; }

    public ByteRange? PossibleEffect { get; init; }

    public int? NativeError { get; init; }

    public string? ExceptionName { get; init; }

    public string? Detail { get; init; }

    public FileOperationResult ToFileOperationResult() => new(Succeeded, NativeError, Operation);
}

/// <summary>
/// Conservative receipt translator between raw browser storage primitives and CalcDb's <see cref="TransferReceipt"/> /
/// <see cref="BrowserOperationReceipt"/> contracts (II-14 §7, Figure F-162, T-PLAT-10, T-PLAT-11).
/// </summary>
public static class BrowserReceiptTranslator
{
    /// <summary>Maximum exact integer representable in a JavaScript IEEE-754 Number (<c>2^53 - 1</c>; II-14 §10).</summary>
    public const ulong MaxSafeJsInteger = (1UL << 53) - 1;

    /// <summary>Standard Jet 4 / ACE 2 GiB database format limit (also overridable for high-word 0x1_0000_0000 fixtures).</summary>
    public const ulong DefaultFormatExtentLimit = 2UL * 1024UL * 1024UL * 1024UL;

    /// <summary>Well-known synthetic cause codes for browser pre-submission / DOMException classification (retained distinct from ACE numbers; II-14 §7).</summary>
    public const int CauseQuotaExceeded = -2001;
    public const int CauseNotReadable = -2002;
    public const int CausePermissionDenied = -2003;
    public const int CauseRangeOverflow = -2004;
    public const int CauseShortWriteUnqualified = -2005;
    public const int CauseAdapterViolation = -2006;
    public const int CauseSessionRevoked = -2007;
    public const int CauseBackendException = -2008;
    public const int CauseNotFound = -2009;
    public const int CauseReadWriteUnsafeProhibited = -2010;
    public const int CauseAlreadyExists = -2011;

    /// <summary>
    /// Validate a 64-bit positioned range before narrowing into any browser primitive call (II-14 §§7, 10; T-PLAT-07).
    /// Rejects arithmetic overflow, offsets/ends exceeding <see cref="MaxSafeJsInteger"/>, and format-extent violations.
    /// </summary>
    public static BrowserRangeValidation ValidateRange(ulong offset, ulong count, ulong maxFormatExtent = ulong.MaxValue)
    {
        ulong end;
        try
        {
            end = checked(offset + count);
        }
        catch (OverflowException)
        {
            return new BrowserRangeValidation(
                false,
                default,
                "BrowserRange.OffsetCountOverflow",
                $"Checked arithmetic overflow for offset 0x{offset:X} + count 0x{count:X} (II-14 §§7, 10).");
        }

        if (offset > MaxSafeJsInteger || end > MaxSafeJsInteger)
        {
            return new BrowserRangeValidation(
                false,
                default,
                "BrowserRange.ExceedsSafeJsInteger",
                $"Range [0x{offset:X}, 0x{end:X}) exceeds JavaScript Number.MAX_SAFE_INTEGER (0x{MaxSafeJsInteger:X}) (II-14 §10).");
        }

        if (end > maxFormatExtent)
        {
            return new BrowserRangeValidation(
                false,
                default,
                "BrowserRange.ExceedsFormatExtentLimit",
                $"Range [0x{offset:X}, 0x{end:X}) exceeds configured format extent limit 0x{maxFormatExtent:X}.");
        }

        return new BrowserRangeValidation(true, new ByteRange(offset, end), null, "Range valid.");
    }

    /// <summary>
    /// Translate one browser read primitive result into <see cref="TransferReceipt"/> (II-14 §7, F-162).
    /// A short read never zero-fills missing bytes; an over-reported byte count is rejected as an adapter violation.
    /// </summary>
    public static TransferReceipt TranslateRead(
        ulong fileIncarnation,
        ulong requestId,
        ulong requestGeneration,
        ByteRange attempted,
        BrowserPrimitiveResult raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ulong requested = attempted.Length;

        if (!raw.Succeeded || raw.ThrewException)
        {
            return new TransferReceipt
            {
                FileIncarnation = fileIncarnation,
                RequestId = requestId,
                RequestGeneration = requestGeneration,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                BackendReportedCount = raw.RawByteCount,
                ProvenPrefixBytes = 0,
                PossibleEffect = null,
                NativeError = raw.NativeCauseCode ?? MapExceptionCause(raw.ExceptionName),
            };
        }

        ulong reported = raw.RawByteCount ?? 0;
        if (reported > requested)
        {
            return new TransferReceipt
            {
                FileIncarnation = fileIncarnation,
                RequestId = requestId,
                RequestGeneration = requestGeneration,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                BackendReportedCount = reported,
                ProvenPrefixBytes = 0,
                PossibleEffect = null,
                NativeError = CauseAdapterViolation,
            };
        }

        TransferStatus status = reported == requested ? TransferStatus.Complete : TransferStatus.EndOfFile;
        return new TransferReceipt
        {
            FileIncarnation = fileIncarnation,
            RequestId = requestId,
            RequestGeneration = requestGeneration,
            Attempted = attempted,
            Status = status,
            BackendReportedCount = reported,
            ProvenPrefixBytes = reported,
            PossibleEffect = null,
            NativeError = null,
        };
    }

    /// <summary>
    /// Translate one browser write primitive result into <see cref="TransferReceipt"/> (II-14 §7, F-162, T-PLAT-10, T-PLAT-11).
    /// <list type="bullet">
    /// <item>Complete write: <c>Status=Complete</c>, <c>ProvenPrefixBytes=requested</c>, <c>PossibleEffect=null</c> (durability stays separate).</item>
    /// <item>Short write without <see cref="BrowserFaultProfile.QualifiedExactWritePrefix"/>: raw count preserved in <c>BackendReportedCount</c>,
    /// <c>ProvenPrefixBytes=0</c>, <c>Status=Failed</c>, <c>PossibleEffect=attempted</c> (stops; no suffix loop).</item>
    /// <item>Short write WITH qualified exact-prefix profile: <c>ProvenPrefixBytes=reported</c>, <c>Status=Complete</c>, <c>PossibleEffect=null</c>
    /// (permits exact-suffix continuation at <c>offset + reported</c>).</item>
    /// <item>Exception (including <c>QuotaExceededError</c>): retains operation, raw count if any, <c>PossibleEffect=attempted</c>, and native cause.</item>
    /// </list>
    /// </summary>
    public static TransferReceipt TranslateWrite(
        ulong fileIncarnation,
        ulong requestId,
        ulong requestGeneration,
        ByteRange attempted,
        BrowserPrimitiveResult raw,
        BrowserFaultProfile profile)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(profile);
        ulong requested = attempted.Length;

        if (!raw.Succeeded || raw.ThrewException)
        {
            return new TransferReceipt
            {
                FileIncarnation = fileIncarnation,
                RequestId = requestId,
                RequestGeneration = requestGeneration,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                BackendReportedCount = raw.RawByteCount,
                ProvenPrefixBytes = 0,
                PossibleEffect = requested > 0 ? attempted : null,
                NativeError = raw.NativeCauseCode ?? MapExceptionCause(raw.ExceptionName),
            };
        }

        ulong reported = raw.RawByteCount ?? 0;
        if (reported > requested)
        {
            return new TransferReceipt
            {
                FileIncarnation = fileIncarnation,
                RequestId = requestId,
                RequestGeneration = requestGeneration,
                Attempted = attempted,
                Status = TransferStatus.Failed,
                BackendReportedCount = reported,
                ProvenPrefixBytes = 0,
                PossibleEffect = requested > 0 ? attempted : null,
                NativeError = CauseAdapterViolation,
            };
        }

        if (reported == requested)
        {
            return new TransferReceipt
            {
                FileIncarnation = fileIncarnation,
                RequestId = requestId,
                RequestGeneration = requestGeneration,
                Attempted = attempted,
                Status = TransferStatus.Complete,
                BackendReportedCount = reported,
                ProvenPrefixBytes = reported,
                PossibleEffect = null,
                NativeError = null,
            };
        }

        // Short write (reported < requested): apply Figure F-162 conservative vs qualified exact-prefix rule.
        if (profile.QualifiedExactWritePrefix && reported > 0)
        {
            return new TransferReceipt
            {
                FileIncarnation = fileIncarnation,
                RequestId = requestId,
                RequestGeneration = requestGeneration,
                Attempted = attempted,
                Status = TransferStatus.Complete,
                BackendReportedCount = reported,
                ProvenPrefixBytes = reported,
                PossibleEffect = null,
                NativeError = null,
            };
        }

        // Conservative initial profile (or zero-progress short write): raw count stays distinct from proved prefix (0),
        // whole attempted range stays in PossibleEffect, and normal advancement stops without a suffix loop.
        return new TransferReceipt
        {
            FileIncarnation = fileIncarnation,
            RequestId = requestId,
            RequestGeneration = requestGeneration,
            Attempted = attempted,
            Status = TransferStatus.Failed,
            BackendReportedCount = reported,
            ProvenPrefixBytes = 0,
            PossibleEffect = requested > 0 ? attempted : null,
            NativeError = CauseShortWriteUnqualified,
        };
    }

    /// <summary>
    /// Translate a truncate / extent-change result (II-14 §7, T-PLAT-11).
    /// On failure or exception (including quota exhaustion), retains extent-before (when known), requested extent,
    /// observed extent, and the possible-effect byte range between old and target extents.
    /// </summary>
    public static BrowserOperationReceipt TranslateTruncate(
        ulong? extentBefore,
        ulong requestedExtent,
        BrowserPrimitiveResult raw,
        ulong? observedExtentAfter = null)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Succeeded && !raw.ThrewException)
        {
            return new BrowserOperationReceipt
            {
                Operation = "BrowserTruncate",
                Succeeded = true,
                ExtentBefore = extentBefore,
                RequestedExtent = requestedExtent,
                ObservedExtentAfter = observedExtentAfter ?? raw.ObservedExtent ?? requestedExtent,
                PossibleEffect = null,
                NativeError = null,
            };
        }

        ulong? resolvedAfter = observedExtentAfter ?? raw.ObservedExtent;
        ByteRange? possible;
        if (extentBefore.HasValue)
        {
            ulong lo = Math.Min(extentBefore.Value, requestedExtent);
            ulong hi = Math.Max(extentBefore.Value, requestedExtent);
            possible = hi > lo ? new ByteRange(lo, hi) : null;
        }
        else
        {
            ulong upper = Math.Max(requestedExtent, resolvedAfter ?? requestedExtent);
            possible = upper > 0 ? new ByteRange(0, upper) : null;
        }

        return new BrowserOperationReceipt
        {
            Operation = "BrowserTruncate",
            Succeeded = false,
            ExtentBefore = extentBefore,
            RequestedExtent = requestedExtent,
            ObservedExtentAfter = resolvedAfter,
            PossibleEffect = possible,
            NativeError = raw.NativeCauseCode ?? MapExceptionCause(raw.ExceptionName),
            ExceptionName = raw.ExceptionName,
            Detail = raw.Detail ?? (extentBefore.HasValue
                ? $"Truncate from 0x{extentBefore.Value:X} to 0x{requestedExtent:X} failed."
                : $"Truncate to 0x{requestedExtent:X} failed (pre-truncate extent unobserved)."),
        };
    }

    /// <summary>
    /// Translate an explicit flush result (II-14 §§4, 7, T-PLAT-11).
    /// Flush failure never invents durability or erases previously completed write receipts.
    /// </summary>
    public static BrowserOperationReceipt TranslateFlush(BrowserPrimitiveResult raw, ulong? observedExtent = null)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Succeeded && !raw.ThrewException)
        {
            return new BrowserOperationReceipt
            {
                Operation = "BrowserFlush",
                Succeeded = true,
                ObservedExtentAfter = observedExtent ?? raw.ObservedExtent,
            };
        }

        return new BrowserOperationReceipt
        {
            Operation = "BrowserFlush",
            Succeeded = false,
            ObservedExtentAfter = observedExtent ?? raw.ObservedExtent,
            PossibleEffect = null,
            NativeError = raw.NativeCauseCode ?? MapExceptionCause(raw.ExceptionName),
            ExceptionName = raw.ExceptionName,
            Detail = raw.Detail ?? "Browser flush failed; preceding transfer durability is not established.",
        };
    }

    public static int MapExceptionCause(string? exceptionName) => exceptionName switch
    {
        "QuotaExceededError" => CauseQuotaExceeded,
        "NotReadableError" => CauseNotReadable,
        "NoModificationAllowedError" or "NotAllowedError" or "SecurityError" => CausePermissionDenied,
        "RangeError" => CauseRangeOverflow,
        "NotFoundError" => CauseNotFound,
        "InvalidModificationError" => CauseAlreadyExists,
        _ => CauseBackendException,
    };

    public static string? MapCauseToExceptionName(int? nativeCauseCode) => nativeCauseCode switch
    {
        CauseQuotaExceeded => "QuotaExceededError",
        CauseNotReadable => "NotReadableError",
        CausePermissionDenied => "NoModificationAllowedError",
        CauseRangeOverflow => "RangeError",
        CauseSessionRevoked => "InvalidStateError",
        CauseBackendException => "UnknownError",
        CauseNotFound => "NotFoundError",
        CauseReadWriteUnsafeProhibited => "ReadWriteUnsafeProhibited",
        CauseAlreadyExists => "InvalidModificationError",
        _ => null,
    };
}
