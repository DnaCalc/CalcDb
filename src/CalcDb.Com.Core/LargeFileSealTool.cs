using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Storage.Windows;

namespace CalcDb.Com;

/// <summary>
/// Standalone engine entry point for explicit exclusive Large-File Mode sealing and status inspection
/// (engine backend for <c>calcdb-tool large-mode seal</c> and <c>calcdb-tool large-mode status</c>;
/// Book v1.2 Extension Addendum A-04 §§3.1, 4.3, <c>D-LARGE-3</c>, <c>RQ-LARGE-03</c>, <c>Astra C1</c>, <c>Astra C2</c>).
/// <para>
/// Supports explicit exclusive sealing (<c>FILE_SHARE_NONE</c> -> verify identity -> flush Page 0 bit <c>0x80</c>
/// alone) of BOTH <see cref="LargeFileState.LargeCapable"/> AND <see cref="LargeFileState.UnsealedOversizedRecovery"/>
/// ACCDB files, refusing <see cref="LargeFileState.Standard"/> and Jet 4 MDB files cleanly (<c>DAO 3001</c>) and
/// refusing peer-held files cleanly (<c>DAO 3704</c>) with zero bytes written.
/// </para>
/// </summary>
public static class LargeFileSealTool
{
    /// <summary>
    /// Explicitly seal <paramref name="path"/> to <see cref="LargeFileState.LargeActive"/> (Page 0 offset 20 bit
    /// <c>0x80</c>) under one-time exclusive OS file admission (<see cref="Admission.Exclusive"/> /
    /// <c>FILE_SHARE_NONE</c>), supporting both <see cref="LargeFileState.LargeCapable"/> and
    /// <see cref="LargeFileState.UnsealedOversizedRecovery"/> (<c>Astra C1</c>) ACCDBs.
    /// </summary>
    public static LargeFileSealOutcome SealExplicitly(string path, string? password = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);

        if (FileSessionPool.FindCoordinator(fullPath) is { IsEmpty: false })
        {
            return new LargeFileSealOutcome(
                LargeFileSealOutcomeKind.ExclusiveDenied,
                LargeFileSealState.AbortedBeforeSeal,
                Page0SealDurablyFlushed: false,
                RequiresQuarantine: false,
                new MutationError(MutationError.ExclusiveAccessRequired, MutationErrorSource.Database),
                $"Another in-process session holds '{fullPath}' open (DAO 3704).",
                [LargeFileSealState.Idle, LargeFileSealState.AcquiringExclusive, LargeFileSealState.AbortedBeforeSeal]);
        }

        var ops = new StandaloneExclusiveSealOperations(fullPath, password ?? string.Empty);
        var sm = new LargeFileSealStateMachine(FormatDescriptor.Jet4Family);
        LargeFileSealOutcome outcome = sm.Execute(ops, allowUnsealedOversizedRecoverySeal: true);
        // Gate 4 Finding #5: surface authentication failures distinctly as NotEligible (DAO 3031) rather than IdentityMismatch,
        // and pre-quiesce OS sharing denials as ExclusiveDenied (DAO 3704).
        if (ops.AuthenticationFailure is { } authFailure)
        {
            return outcome with
            {
                Kind = LargeFileSealOutcomeKind.NotEligible,
                Error = new MutationError(3031, MutationErrorSource.Database),
                Detail = authFailure,
            };
        }
        if (ops.QuiesceSharingDenied)
        {
            return outcome with
            {
                Kind = LargeFileSealOutcomeKind.ExclusiveDenied,
                Error = new MutationError(MutationError.ExclusiveAccessRequired, MutationErrorSource.Database),
                Detail = $"Another process holds '{fullPath}' open (FILE_SHARE_NONE denied; DAO 3704).",
            };
        }
        return outcome;
    }

    /// <summary>
    /// Inspect the current <see cref="LargeFileAdmissionDecision"/> of <paramref name="path"/> read-only without
    /// modifying any bytes on disk (supports plaintext and Agile-encrypted ACCDBs and Jet 4 MDBs).
    /// </summary>
    public static LargeFileAdmissionDecision InspectStatus(string path, string? password = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        OpenResult opened = WindowsFile.Open(fullPath, Admission.SharedReadOnly);
        if (opened.File is not { } file)
        {
            return new LargeFileAdmissionDecision(
                LargeFileState.Standard,
                null,
                ProfileRefusal.TooShort,
                AllowsSharedReadWrite: false,
                AllowsReadOnlyInspection: false,
                AllowsExclusiveRecoveryAndSeal: false,
                EffectiveMaxPages: 0,
                FailureDetail: $"Could not open '{fullPath}' for read-only inspection (Win32 {opened.NativeError}).");
        }

        using (file)
        {
            FormatDescriptor format = FormatDescriptor.Jet4Family;
            byte[] page0 = new byte[format.PageSize];
            ulong extentBytes = file.GetExtent();
            if (extentBytes < (ulong)page0.Length)
            {
                return LargeFileAdmissionPolicy.Evaluate(ReadOnlySpan<byte>.Empty, 0UL, hasLargeModeProperty: false, format);
            }
            TransferReceipt read0 = file.ReadAt(0, page0);
            if (read0.Status != TransferStatus.Complete || read0.ProvenPrefixBytes < (ulong)page0.Length)
            {
                return new LargeFileAdmissionDecision(
                    LargeFileState.Standard,
                    null,
                    ProfileRefusal.TooShort,
                    AllowsSharedReadWrite: false,
                    AllowsReadOnlyInspection: false,
                    AllowsExclusiveRecoveryAndSeal: false,
                    EffectiveMaxPages: 0,
                    FailureDetail: $"Failed to read Page 0 from '{fullPath}' (status={read0.Status}).");
            }
            ulong extentPages = extentBytes / (ulong)format.PageSize;
            bool hasLargeProp = false;
            if (ProfileSelector.Select(page0, out FileProfile? profile, format) == ProfileRefusal.None
                && profile is { IsAce: true }
                && extentPages <= LargeFileMode.LargeFileMaxPages)
            {
                if (!DatabaseProtection.TryAuthenticate(page0, password ?? string.Empty, out _, out IFormatPageCipher cipher, out string? authFailure, format))
                {
                    // Gate 4 Finding #5: never silently misclassify an unauthenticated encrypted ACCDB as Standard.
                    return new LargeFileAdmissionDecision(
                        profile.IsLargeFileSealed ? LargeFileState.LargeActive : LargeFileState.Standard,
                        profile,
                        ProfileRefusal.None,
                        AllowsSharedReadWrite: false,
                        AllowsReadOnlyInspection: false,
                        AllowsExclusiveRecoveryAndSeal: false,
                        EffectiveMaxPages: 0,
                        FailureDetail: authFailure ?? "Not a valid password.");
                }
                hasLargeProp = TryReadLargeModeProperty(file, format, extentPages, cipher);
            }
            return LargeFileAdmissionPolicy.Evaluate(page0, extentPages, hasLargeProp, format);
        }
    }

    private static bool TryReadLargeModeProperty(
        WindowsFile file,
        FormatDescriptor format,
        ulong extentPages,
        IFormatPageCipher cipher)
    {
        // Note: EncryptedDatabaseFile owns no native resources of its own (its Dispose forwards to the caller-owned
        // WindowsFile), so do not dispose the temporary wrapper here.
        var baseSource = new FilePageSource(file, (uint)format.PageSize, LargeFileMode.LargeFileMaxPageNumber, LargeFileMode.LargeFileMaxExtentBytes);
        IPageSource source = cipher.Transforms(1)
            ? new EncryptedDatabaseFile(file, baseSource, format.PageSize, cipher)
            : baseSource;
        var cache = new PageCache(source, file.Incarnation, format.PageSize, 64);
        cache.NoteExtent(extentPages);
        return LargeFileProperty.TryRead(cache, format, extentPages, out bool? enabled, out _) && enabled == true;
    }

    private sealed class StandaloneExclusiveSealOperations(string fullPath, string password) : ILargeFileSealOperations
    {
        private static readonly FileIdentity EmptyIdentity = new(string.Empty, string.Empty, "none");
        private WindowsFile? _exclusiveFile;
        private FileIdentity _baselineIdentity = EmptyIdentity;

        public string? AuthenticationFailure { get; private set; }

        public bool QuiesceSharingDenied { get; private set; }

        public bool TryQuiesce(out FileIdentity baselineIdentity, out string? failure)
        {
            if (!File.Exists(fullPath))
            {
                baselineIdentity = EmptyIdentity;
                failure = $"Database file '{fullPath}' does not exist.";
                return false;
            }
            OpenResult probe = WindowsFile.Open(fullPath, Admission.SharedReadOnly);
            if (probe.File is { } roFile)
            {
                using (roFile)
                {
                    _baselineIdentity = roFile.Identity;
                    baselineIdentity = _baselineIdentity;
                    failure = null;
                    return true;
                }
            }
            if (probe.SharingViolation)
            {
                // Gate 4 Finding #5: abort cleanly before sealing without passing EmptyIdentity into the state machine.
                QuiesceSharingDenied = true;
                baselineIdentity = EmptyIdentity;
                failure = $"Another process holds '{fullPath}' open (FILE_SHARE_NONE denied; DAO 3704).";
                return false;
            }
            baselineIdentity = EmptyIdentity;
            failure = $"Could not inspect '{fullPath}' before sealing (Win32 {probe.NativeError}).";
            return false;
        }

        public ExclusiveAcquireResult AcquireExclusive()
        {
            OpenResult opened = WindowsFile.Open(fullPath, Admission.Exclusive);
            if (opened.File is not { } excl)
            {
                return opened.SharingViolation
                    ? ExclusiveAcquireResult.PeerBusy($"Another process holds '{fullPath}' open (FILE_SHARE_NONE denied; DAO 3704).")
                    : ExclusiveAcquireResult.Error($"Could not open '{fullPath}' exclusively (Win32 {opened.NativeError}).");
            }
            _exclusiveFile = excl;
            return ExclusiveAcquireResult.Ok();
        }

        public bool TryVerifyExclusiveIdentityAndReadState(
            out FileIdentity exclusiveIdentity,
            out byte[] page0,
            out ulong extentPages,
            out bool hasLargeModeProperty,
            out string? failure)
        {
            FormatDescriptor format = FormatDescriptor.Jet4Family;
            page0 = new byte[format.PageSize];
            extentPages = 0;
            hasLargeModeProperty = false;
            if (_exclusiveFile is not { } file)
            {
                exclusiveIdentity = EmptyIdentity;
                failure = "Exclusive handle is not open.";
                return false;
            }
            exclusiveIdentity = file.Identity;
            if (exclusiveIdentity != _baselineIdentity)
            {
                failure = $"File identity changed between quiesce ({_baselineIdentity}) and exclusive admission ({exclusiveIdentity}).";
                return false;
            }
            ulong extentBytes = file.GetExtent();
            if (extentBytes < (ulong)page0.Length)
            {
                failure = $"Database file '{fullPath}' is shorter than one page ({extentBytes} bytes).";
                return false;
            }
            TransferReceipt read0 = file.ReadAt(0, page0);
            if (read0.Status != TransferStatus.Complete || read0.ProvenPrefixBytes < (ulong)page0.Length)
            {
                failure = $"Failed to read Page 0 under exclusive seal admission (status={read0.Status}).";
                return false;
            }
            extentPages = extentBytes / (ulong)format.PageSize;
            if (ProfileSelector.Select(page0, out FileProfile? profile, format) == ProfileRefusal.None
                && profile is { IsAce: true }
                && extentPages <= LargeFileMode.LargeFileMaxPages)
            {
                if (!DatabaseProtection.TryAuthenticate(page0, password, out _, out IFormatPageCipher cipher, out string? authFailure, format))
                {
                    AuthenticationFailure = authFailure ?? "Not a valid password.";
                    failure = AuthenticationFailure;
                    return false;
                }
                hasLargeModeProperty = TryReadLargeModeProperty(file, format, extentPages, cipher);
            }
            failure = null;
            return true;
        }

        public SealFlushResult WriteAndFlushSealedPage0(ReadOnlySpan<byte> sealedPage0)
        {
            if (_exclusiveFile is not { } file)
            {
                return SealFlushResult.WriteFailed("Exclusive handle is not open.");
            }
            byte[] copy = sealedPage0.ToArray();
            TransferReceipt written = file.WriteAt(0, copy);
            if (written.Status != TransferStatus.Complete || written.ProvenPrefixBytes < (ulong)copy.Length)
            {
                return written.ProvenPrefixBytes == 0
                    ? SealFlushResult.WriteFailed($"Page 0 seal write failed before bytes were submitted (status={written.Status}, Win32={written.NativeError}).")
                    : SealFlushResult.Uncertain($"Page 0 seal write partially completed ({written.ProvenPrefixBytes}/{copy.Length} bytes); on-disk state uncertain.");
            }
            FileOperationResult flushed = file.Flush();
            if (!flushed.Succeeded)
            {
                return SealFlushResult.Uncertain($"Page 0 seal FlushFileBuffers failed (Win32={flushed.NativeError}); on-disk durability uncertain.");
            }
            return SealFlushResult.Ok();
        }

        public bool TryReopenShared(out string? failure)
        {
            _exclusiveFile?.Dispose();
            _exclusiveFile = null;
            failure = null;
            return true;
        }

        public bool TryRebaseFreshBase(out string? failure)
        {
            failure = null;
            return true;
        }

        public void ReleaseExclusiveIfHeld()
        {
            _exclusiveFile?.Dispose();
            _exclusiveFile = null;
        }
    }
}
