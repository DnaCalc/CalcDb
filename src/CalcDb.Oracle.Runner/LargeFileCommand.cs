using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using Microsoft.Win32.SafeHandles;

namespace CalcDb.Oracle.Runner;

/// <summary>
/// Operator CLI for Large-File Mode administration (<c>calcdb-oracle large-file status|seal|enable|disable &lt;file.accdb&gt; [--password &lt;pwd&gt;]</c>;
/// Book v1.3 Extension Addendum A-04 §§3.1, 4.3, <c>RQ-LARGE-02</c>, <c>RQ-LARGE-03</c>, <c>D-LARGE-2</c>, <c>D-LARGE-3</c>, <c>RC-65</c>, <c>Astra C1</c>).
/// Uses exclusive OS file admission (<see cref="FileShare.None"/>) for <c>seal</c>, <c>enable</c>, and <c>disable</c>
/// and strictly read-only shared access for <c>status</c>.
/// </summary>
internal static class LargeFileCommand
{
    public static int Run(string[] args)
    {
        if (args.Length < 2)
        {
            PrintUsage();
            return 2;
        }

        string action = args[1].ToLowerInvariant();
        string? filePath = null;
        string? password = null;

        for (int i = 2; i < args.Length; i++)
        {
            string token = args[i];
            if (token is "--password" or "-p")
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("error: --password requires a value");
                    return 2;
                }
                password = args[++i];
            }
            else if (token == "--path")
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("error: --path requires a value");
                    return 2;
                }
                filePath = args[++i];
            }
            else if (!token.StartsWith("--", StringComparison.Ordinal) && filePath is null)
            {
                filePath = token;
            }
            else
            {
                Console.Error.WriteLine($"error: unexpected argument '{token}'");
                PrintUsage();
                return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            PrintUsage();
            return 2;
        }

        string fullPath = Path.GetFullPath(filePath);
        return action switch
        {
            "status" => RunStatus(fullPath, password ?? string.Empty),
            "seal" => RunSeal(fullPath, password ?? string.Empty),
            "enable" => RunToggle(fullPath, password ?? string.Empty, enabled: true),
            "disable" => RunToggle(fullPath, password ?? string.Empty, enabled: null),
            _ => InvalidAction(action),
        };
    }

    private static int InvalidAction(string action)
    {
        Console.Error.WriteLine($"error: unknown large-file subcommand '{action}'");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("usage: calcdb-oracle large-file status|seal|enable|disable <file.accdb> [--password <pwd>]");
    }

    private static int RunStatus(string fullPath, string password)
    {
        if (!File.Exists(fullPath))
        {
            Console.Error.WriteLine($"error: file not found: {fullPath}");
            return 1;
        }

        try
        {
            using var file = StreamPositionedFile.OpenReadOnly(fullPath);
            FormatDescriptor format = FormatDescriptor.Jet4Family;
            ulong extentBytes = file.GetExtent();
            ulong extentPages = extentBytes / (ulong)format.PageSize;
            byte[] page0 = new byte[format.PageSize];
            if (extentBytes < (ulong)page0.Length)
            {
                Console.Error.WriteLine($"error: file is shorter than one {format.PageSize}-byte page ({extentBytes} bytes)");
                return 1;
            }
            TransferReceipt read0 = file.ReadAt(0, page0);
            if (read0.Status != TransferStatus.Complete || read0.ProvenPrefixBytes < (ulong)page0.Length)
            {
                Console.Error.WriteLine($"error: failed to read Page 0 (status={read0.Status})");
                return 1;
            }

            bool hasLargeProp = false;
            if (ProfileSelector.Select(page0, out FileProfile? profile, format) == ProfileRefusal.None
                && profile is { IsAce: true }
                && extentPages <= LargeFileMode.LargeFileMaxPages)
            {
                if (!DatabaseProtection.TryAuthenticate(page0, password, out _, out IFormatPageCipher cipher, out string? authFailure, format))
                {
                    Console.Error.WriteLine($"error: {authFailure ?? "Not a valid password."}");
                    return 1;
                }
                hasLargeProp = TryReadLargeFileProperty(file, format, extentPages, cipher);
            }

            LargeFileAdmissionDecision decision = LargeFileAdmissionPolicy.Evaluate(page0, extentPages, hasLargeProp, format);
            Console.WriteLine($"file: {fullPath}");
            Console.WriteLine($"state: {decision.State}");
            Console.WriteLine($"format: {decision.Profile?.Format.ToString() ?? "Unknown"}");
            Console.WriteLine($"sealed: {(decision.Profile?.IsLargeFileSealed == true ? "true" : "false")}");
            Console.WriteLine($"property: {(hasLargeProp ? "true" : "false")}");
            Console.WriteLine($"pages: {extentPages}");
            Console.WriteLine($"bytes: {extentBytes}");
            Console.WriteLine($"maxPages: {decision.EffectiveMaxPages}");
            Console.WriteLine($"sharedReadWrite: {(decision.AllowsSharedReadWrite ? "true" : "false")}");
            Console.WriteLine($"exclusiveSealAllowed: {(decision.AllowsExclusiveRecoveryAndSeal ? "true" : "false")}");
            if (decision.FailureDetail is not null)
            {
                Console.WriteLine($"detail: {decision.FailureDetail}");
            }
            return decision.IsProfileAdmitted ? 0 : 1;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static int RunSeal(string fullPath, string password)
    {
        var ops = new CliExclusiveSealOperations(fullPath, password);
        try
        {
            var sm = new LargeFileSealStateMachine(FormatDescriptor.Jet4Family);
            LargeFileSealOutcome outcome = sm.Execute(ops, allowUnsealedOversizedRecoverySeal: true);
            if (ops.AuthenticationFailure is { } authFailure)
            {
                Console.Error.WriteLine($"error: {authFailure}");
                return 1;
            }
            if (ops.SharingDenied || outcome.Kind == LargeFileSealOutcomeKind.ExclusiveDenied)
            {
                Console.Error.WriteLine($"error: {outcome.Detail ?? $"Another process holds '{fullPath}' open (exclusive access required; DAO 3704)."}");
                return 1;
            }
            if (outcome.Kind is LargeFileSealOutcomeKind.Sealed or LargeFileSealOutcomeKind.AlreadySealed)
            {
                Console.WriteLine($"state: LargeActive ({outcome.Kind})");
                return 0;
            }
            Console.Error.WriteLine($"error: {outcome.Detail ?? outcome.Kind.ToString()}");
            return 1;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"error: seal I/O failure ({ex.Message})");
            return 1;
        }
        finally
        {
            ops.ReleaseExclusiveIfHeld();
        }
    }

    private static int RunToggle(string fullPath, string password, bool? enabled)
    {
        if (!File.Exists(fullPath))
        {
            Console.Error.WriteLine($"error: file not found: {fullPath}");
            return 1;
        }

        try
        {
            using var file = StreamPositionedFile.OpenExclusive(fullPath);
            FormatDescriptor format = FormatDescriptor.Jet4Family;
            ulong extentBytes = file.GetExtent();
            if (extentBytes < (ulong)format.PageSize)
            {
                Console.Error.WriteLine($"error: file is shorter than one {format.PageSize}-byte page");
                return 1;
            }
            byte[] page0 = new byte[format.PageSize];
            TransferReceipt read0 = file.ReadAt(0, page0);
            if (read0.Status != TransferStatus.Complete || read0.ProvenPrefixBytes < (ulong)page0.Length)
            {
                Console.Error.WriteLine($"error: failed to read Page 0 (status={read0.Status})");
                return 1;
            }
            if (ProfileSelector.Select(page0, out FileProfile? profile, format) != ProfileRefusal.None || profile is null)
            {
                Console.Error.WriteLine("error: unrecognized database format");
                return 1;
            }
            if (!profile.IsAce)
            {
                Console.Error.WriteLine("error: Large-File Mode is supported only on ACE ACCDB databases, not Jet 4 MDB (DAO 3001)");
                return 1;
            }
            if (!DatabaseProtection.TryAuthenticate(page0, password, out _, out IFormatPageCipher cipher, out string? authFailure, format))
            {
                Console.Error.WriteLine($"error: {authFailure ?? "Not a valid password."}");
                return 1;
            }

            ulong extentPages = extentBytes / (ulong)format.PageSize;
            // Gate 4 Finding #5: allow reading catalogs on UnsealedOversizedRecovery (> 524,287 pages, unsealed)
            // so LargeFileProperty.TrySet returns explicit refusal instead of a premature extent error.
            var extentPolicy = new FileExtentPolicy(
                profile.IsLargeFileSealed || extentPages > LargeFileMode.StandardMaxPages
                    ? LargeFileMode.LargeFileMaxExtentBytes
                    : LargeFileMode.StandardMaxExtentBytes);
            var baseSource = new FilePageSource(file, (uint)format.PageSize, LargeFileMode.LargeFileMaxPageNumber, extentPolicy);
            EncryptedDatabaseFile? encrypted = cipher.Transforms(1)
                ? new EncryptedDatabaseFile(file, baseSource, format.PageSize, cipher)
                : null;
            IPageSource source = encrypted is not null ? encrypted : baseSource;
            IPositionedFile writeTarget = encrypted is not null ? encrypted : file;
            var cache = new PageCache(source, file.Incarnation, format.PageSize, 256);
            cache.NoteExtent(extentPages);

            CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, extentPages, out CatalogFailure? catFail, readProperties: true);
            if (catalog is null)
            {
                Console.Error.WriteLine($"error: catalog could not be opened: {catFail}");
                return 1;
            }

            DatabaseHeader header = DatabaseHeader.Decode(page0, format);
            using var workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = new DirectExclusivePublisher(writeTarget),
                Clock = static () => TimeSpan.Zero,
            };
            var writer = new SchemaWriter(cache, format, catalog, extentPages, header.SortOrder);
            SchemaOutcome outcome = LargeFileProperty.TrySet(writer, workspace, cache, format, extentPages, enabled);
            if (!outcome.Succeeded)
            {
                string detail = outcome.Refused?.Message ?? outcome.Refused?.NotWritten ?? outcome.Accepted.Detail ?? "operation refused";
                Console.Error.WriteLine($"error: {detail}");
                return 1;
            }

            file.Flush();
            ulong finalPages = file.GetExtent() / (ulong)format.PageSize;
            LargeFileAdmissionDecision after = LargeFileProperty.EvaluateAdmission(cache, format, finalPages, out _);
            Console.WriteLine($"state: {after.State}");
            return 0;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private sealed class DirectExclusivePublisher(IPositionedFile target) : IPublicationTarget
    {
        public bool IsExclusiveSession(PageCache cache) => true;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return target;
        }
    }

    private static bool TryReadLargeFileProperty(
        IPositionedFile file,
        FormatDescriptor format,
        ulong extentPages,
        IFormatPageCipher cipher)
    {
        var baseSource = new FilePageSource(file, (uint)format.PageSize, LargeFileMode.LargeFileMaxPageNumber, LargeFileMode.LargeFileMaxExtentBytes);
        IPageSource source = cipher.Transforms(1)
            ? new EncryptedDatabaseFile(file, baseSource, format.PageSize, cipher)
            : baseSource;
        var cache = new PageCache(source, file.Incarnation, format.PageSize, 64);
        cache.NoteExtent(extentPages);
        return LargeFileProperty.TryRead(cache, format, extentPages, out bool? enabled, out _) && enabled == true;
    }

    private sealed class CliExclusiveSealOperations(string fullPath, string password) : ILargeFileSealOperations
    {
        private static readonly FileIdentity EmptyIdentity = new(string.Empty, string.Empty, "none");
        private StreamPositionedFile? _exclusiveFile;
        private FileIdentity _baselineIdentity = EmptyIdentity;

        public string? AuthenticationFailure { get; private set; }
        public bool SharingDenied { get; private set; }

        public bool TryQuiesce(out FileIdentity baselineIdentity, out string? failure)
        {
            if (!File.Exists(fullPath))
            {
                baselineIdentity = EmptyIdentity;
                failure = $"Database file '{fullPath}' does not exist.";
                return false;
            }
            try
            {
                using var ro = StreamPositionedFile.OpenReadOnly(fullPath);
                _baselineIdentity = ro.Identity;
                baselineIdentity = _baselineIdentity;
                failure = null;
                return true;
            }
            catch (IOException ex)
            {
                SharingDenied = true;
                baselineIdentity = EmptyIdentity;
                failure = ex.Message;
                return false;
            }
        }

        public ExclusiveAcquireResult AcquireExclusive()
        {
            try
            {
                _exclusiveFile = StreamPositionedFile.OpenExclusive(fullPath);
                return ExclusiveAcquireResult.Ok();
            }
            catch (IOException ex)
            {
                SharingDenied = true;
                return ExclusiveAcquireResult.PeerBusy($"Another process holds '{fullPath}' open ({ex.Message}).");
            }
        }

        public bool TryVerifyExclusiveIdentityAndReadState(
            out FileIdentity exclusiveIdentity,
            out byte[] page0,
            out ulong extentPages,
            out bool hasLargeFileProperty,
            out string? failure)
        {
            FormatDescriptor format = FormatDescriptor.Jet4Family;
            page0 = new byte[format.PageSize];
            extentPages = 0;
            hasLargeFileProperty = false;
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
                failure = $"Database file '{fullPath}' is shorter than one page.";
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
                hasLargeFileProperty = TryReadLargeFileProperty(file, format, extentPages, cipher);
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
                    ? SealFlushResult.WriteFailed($"Page 0 seal write failed (status={written.Status}).")
                    : SealFlushResult.Uncertain($"Page 0 seal write partially completed ({written.ProvenPrefixBytes}/{copy.Length} bytes).");
            }
            FileOperationResult flushed = file.Flush();
            if (!flushed.Succeeded)
            {
                return SealFlushResult.Uncertain($"Page 0 seal flush failed ({flushed.Operation}).");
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

    private sealed class StreamPositionedFile : IPositionedFile
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public ulong CreationTime;
            public ulong LastAccessTime;
            public ulong LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

        private readonly FileStream _stream;
        private ulong _requestSeq;

        private StreamPositionedFile(FileStream stream, string fullPath)
        {
            _stream = stream;
            Identity = QueryHandleIdentity(stream.SafeFileHandle, fullPath);
        }

        // Gate 4 Finding #5: derive handle-backed FileIdentity via GetFileInformationByHandle on Windows
        // so A-04 §4.3 IdentityReverify is immune to pathname swaps (no second pathname lookup).
        private static FileIdentity QueryHandleIdentity(SafeFileHandle handle, string fullPath)
        {
            if (OperatingSystem.IsWindows() && GetFileInformationByHandle(handle, out ByHandleFileInformation info))
            {
                ulong fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                return new FileIdentity($"0x{info.VolumeSerialNumber:X8}", $"0x{fileIndex:X16}", "WindowsHandle");
            }
            var fi = new FileInfo(fullPath);
            return new FileIdentity("cli", fullPath, $"{fi.CreationTimeUtc.Ticks}:{fi.Length}");
        }

        public static StreamPositionedFile OpenReadOnly(string fullPath) =>
            new(new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess), fullPath);

        public static StreamPositionedFile OpenExclusive(string fullPath) =>
            new(new FileStream(fullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.RandomAccess), fullPath);

        public ulong Incarnation => 1UL;
        public FileIdentity Identity { get; }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong reqId = ++_requestSeq;
            ByteRange attempted = new(offset, offset + (ulong)buffer.Length);
            if (cancellation.IsCancellationRequested)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = TransferStatus.Cancelled,
                    ProvenPrefixBytes = 0,
                };
            }
            try
            {
                int read = RandomAccess.Read(_stream.SafeFileHandle, buffer.Span, checked((long)offset));
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = read == buffer.Length ? TransferStatus.Complete : TransferStatus.EndOfFile,
                    BackendReportedCount = (ulong)read,
                    ProvenPrefixBytes = (ulong)read,
                };
            }
            catch (IOException ex)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = 0,
                    NativeError = ex.HResult & 0xFFFF,
                };
            }
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            ulong reqId = ++_requestSeq;
            ByteRange attempted = new(offset, offset + (ulong)buffer.Length);
            if (cancellation.IsCancellationRequested)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = TransferStatus.Cancelled,
                    ProvenPrefixBytes = 0,
                };
            }
            try
            {
                RandomAccess.Write(_stream.SafeFileHandle, buffer.Span, checked((long)offset));
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = TransferStatus.Complete,
                    BackendReportedCount = (ulong)buffer.Length,
                    ProvenPrefixBytes = (ulong)buffer.Length,
                };
            }
            catch (IOException ex)
            {
                return new TransferReceipt
                {
                    FileIncarnation = Incarnation,
                    RequestId = reqId,
                    RequestGeneration = 1,
                    Attempted = attempted,
                    Status = TransferStatus.Failed,
                    ProvenPrefixBytes = 0,
                    PossibleEffect = attempted,
                    NativeError = ex.HResult & 0xFFFF,
                };
            }
        }

        public FileOperationResult Flush()
        {
            try
            {
                _stream.Flush(flushToDisk: true);
                return FileOperationResult.Ok("Flush");
            }
            catch (IOException ex)
            {
                return new FileOperationResult(false, ex.HResult & 0xFFFF, "Flush");
            }
        }

        public ulong GetExtent() => checked((ulong)RandomAccess.GetLength(_stream.SafeFileHandle));

        public FileOperationResult SetExtent(ulong extent)
        {
            try
            {
                RandomAccess.SetLength(_stream.SafeFileHandle, checked((long)extent));
                return FileOperationResult.Ok("SetExtent");
            }
            catch (IOException ex)
            {
                return new FileOperationResult(false, ex.HResult & 0xFFFF, "SetExtent");
            }
        }

        public void Dispose() => _stream.Dispose();
    }
}
