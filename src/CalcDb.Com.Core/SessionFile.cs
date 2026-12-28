using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Storage.Windows;

namespace CalcDb.Com;

/// <summary>
/// The database file of one Database session (II-09 §§2–3; W-05/same-width-mutation): one positioned file for the
/// session's cache, whose native handle can be replaced on the explicit reopen path while the session, its incarnation
/// and its cached images continue. The session opens under reader-only admission (II-09 §3 Step 2, W-10/native-readers-only)
/// and takes the writer lease, Step 1 (read/write access, FILE_SHARE_READ per II-09 §3 / gp86), at its first publication:
/// there is no in-place promotion of a reader handle (II-09 §3, "There is no in-place promotion from a Step 2 lease to a writable
/// lease"), so the reader handle closes and the writer handle opens. Between the two another process can open the file;
/// <see cref="TakeWriterLease"/> therefore checks the file's identity and the bytes of the pages the publication will
/// overwrite before it admits the write. The writer lease is held until the session closes.
/// </summary>
public sealed class SessionFile : IPositionedFile, IWriteBatchPositionedFile
{
    /// <summary>
    /// Refcounted OS file handle shared across simultaneous in-process <see cref="ComDatabaseSession"/>s on the same
    /// canonical path (R-LOCK-3 / r-q50-jk44-ddl-vis): preserves external-process OS sharing exclusion
    /// (<see cref="Admission.ReaderOnly"/> promoted to <see cref="Admission.SingleWriterShareRead"/>) while allowing
    /// separate in-process DAO and ADO sessions (and multiple ADO Connections) to read and write the same file.
    /// </summary>
    private sealed class SharedBacking
    {
        private const int ErrorInvalidHandle = 6;
        private static readonly Lock RegistryGate = new();
        private static readonly Dictionary<string, SharedBacking> Active = new(StringComparer.OrdinalIgnoreCase);

        private readonly Lock _ioGate = new();
        private readonly string _fullPath;
        private readonly bool _registered;
        private WindowsFile? _handle;
        private volatile bool _poisoned;
        private int? _poisonNativeError;
        private int _refs = 1;
        private DateTime _lastLocalWriteUtc;
        internal Func<string, Admission, OpenResult>? ReopenOverride;

        private SharedBacking(string fullPath, WindowsFile handle, bool registered)
        {
            _fullPath = fullPath;
            _handle = handle;
            _registered = registered;
            Incarnation = handle.Incarnation;
            Identity = handle.Identity;
            _lastLocalWriteUtc = ReadLastWriteUtc(fullPath);
        }

        public string FullPath => _fullPath;

        public ulong Incarnation { get; }

        public FileIdentity Identity { get; }

        public DateTime LastLocalWriteUtc
        {
            get
            {
                lock (_ioGate)
                {
                    return _lastLocalWriteUtc;
                }
            }
        }

        private static DateTime ReadLastWriteUtc(string path)
        {
            try
            {
                return path.Length > 0 ? File.GetLastWriteTimeUtc(path) : default;
            }
            catch (IOException)
            {
                return default;
            }
        }

        public bool IsPoisoned => _poisoned;

        public bool Writable
        {
            get
            {
                lock (_ioGate)
                {
                    return _handle is { Admission: Admission.Exclusive or Admission.SingleWriterShareRead or Admission.SharedReadWrite };
                }
            }
        }

        private bool MatchesIdentity(FileIdentity candidate) =>
            candidate.VolumeSerial == Identity.VolumeSerial && candidate.FileId == Identity.FileId;

        private OpenResult OpenHandle(string path, Admission admission) =>
            ReopenOverride is { } custom ? custom(path, admission) : WindowsFile.Open(path, admission);

        private void PoisonUnderLock(int? nativeError)
        {
            _handle = null;
            _poisoned = true;
            _poisonNativeError = nativeError is > 0 ? nativeError : ErrorInvalidHandle;
        }

        private TransferReceipt PoisonedTransfer(ulong offset, int length) => new()
        {
            FileIncarnation = Incarnation,
            RequestId = 0,
            RequestGeneration = 0,
            Attempted = new ByteRange(offset, checked(offset + (ulong)length)),
            Status = TransferStatus.Failed,
            BackendReportedCount = null,
            ProvenPrefixBytes = 0,
            PossibleEffect = null,
            NativeError = _poisonNativeError ?? ErrorInvalidHandle,
        };

        public static SharedBacking? OpenOrJoinReader(string path, out OpenResult opened)
        {
            string full = Path.GetFullPath(path);
            lock (RegistryGate)
            {
                if (Active.TryGetValue(full, out SharedBacking? existing) && existing._refs > 0 && !existing._poisoned)
                {
                    lock (existing._ioGate)
                    {
                        if (!existing._poisoned && existing._handle is { } currentHandle)
                        {
                            existing._refs++;
                            opened = new OpenResult(currentHandle, 0, false);
                            return existing;
                        }
                    }
                    Active.Remove(full);
                }
            }
            opened = WindowsFile.Open(full, Admission.ReaderOnly);
            if (opened.File is not { } file)
            {
                return null;
            }
            lock (RegistryGate)
            {
                if (Active.TryGetValue(full, out SharedBacking? raced) && raced._refs > 0 && !raced._poisoned)
                {
                    lock (raced._ioGate)
                    {
                        if (!raced._poisoned && raced._handle is not null)
                        {
                            file.Dispose();
                            raced._refs++;
                            return raced;
                        }
                    }
                    Active.Remove(full);
                }
                var created = new SharedBacking(full, file, registered: true);
                Active[full] = created;
                return created;
            }
        }

        public static SharedBacking? CreateExclusive(string path, out OpenResult opened)
        {
            string full = Path.GetFullPath(path);
            opened = WindowsFile.CreateFresh(full, Admission.Exclusive);
            return opened.File is { } file ? new SharedBacking(full, file, registered: false) : null;
        }

        public static SharedBacking? OpenDedicated(string path, Admission admission, out OpenResult opened)
        {
            string full = Path.GetFullPath(path);
            opened = WindowsFile.Open(full, admission);
            return opened.File is { } file ? new SharedBacking(full, file, registered: false) : null;
        }

        public OpenResult TryOpenSharedReadWriteCandidate(out WindowsFile? candidate)
        {
            candidate = null;
            lock (_ioGate)
            {
                if (_poisoned || _handle is null)
                {
                    return new OpenResult(null, _poisonNativeError ?? ErrorInvalidHandle, false);
                }
                if (_handle.Admission is Admission.Exclusive or Admission.SharedReadWrite)
                {
                    return new OpenResult(_handle, null, false);
                }
            }
            // Open outside _ioGate while the current SharedReadOnly handle stays alive (zero gap and zero lock-order
            // coupling with LockFile.Join); caller commits the swap via CommitSharedReadWriteUpgrade only after
            // LockFile.Join succeeds, or disposes candidate on failure.
            OpenResult opened = OpenHandle(_fullPath, Admission.SharedReadWrite);
            if (opened.File is not { } file)
            {
                return opened;
            }
            if (!MatchesIdentity(file.Identity))
            {
                file.Dispose();
                return new OpenResult(null, ErrorInvalidHandle, false);
            }
            candidate = file;
            return opened;
        }

        public bool CommitSharedReadWriteUpgrade(WindowsFile? candidate)
        {
            if (candidate is null)
            {
                lock (_ioGate)
                {
                    return !_poisoned && _handle is { Admission: Admission.Exclusive or Admission.SharedReadWrite };
                }
            }
            lock (_ioGate)
            {
                if (_poisoned || _handle is null)
                {
                    candidate.Dispose();
                    return false;
                }
                if (_handle.Admission is Admission.Exclusive or Admission.SharedReadWrite)
                {
                    candidate.Dispose();
                    return true;
                }
                _handle.Dispose();
                _handle = candidate;
                return true;
            }
        }

        public OpenResult UpgradeToSharedReadWrite()
        {
            OpenResult opened = TryOpenSharedReadWriteCandidate(out WindowsFile? candidate);
            if (!opened.Succeeded)
            {
                return opened;
            }
            return CommitSharedReadWriteUpgrade(candidate)
                ? opened
                : new OpenResult(null, _poisonNativeError ?? ErrorInvalidHandle, false);
        }

        private int _writerLeases;
        private bool _inExclusiveSealTransition;
        private Admission _preSealAdmission;

        public FileIdentity ActiveHandleIdentity
        {
            get
            {
                lock (_ioGate)
                {
                    return _handle?.Identity ?? Identity;
                }
            }
        }

        public ExclusiveAcquireResult TryAcquireExclusiveForSeal(out bool swappedFromShared)
        {
            swappedFromShared = false;
            lock (_ioGate)
            {
                if (_poisoned || _handle is null)
                {
                    return ExclusiveAcquireResult.Error("The session's file handle is closed or poisoned.");
                }
                if (_handle.Admission == Admission.Exclusive)
                {
                    return ExclusiveAcquireResult.Ok();
                }
                if (_refs > 1)
                {
                    return ExclusiveAcquireResult.PeerBusy("Another in-process session holds the database open.");
                }
                Admission previous = _handle.Admission;
                _handle.Dispose();
                _handle = null;
                OpenResult opened = OpenHandle(_fullPath, Admission.Exclusive);
                if (opened.File is not { } exclusiveFile)
                {
                    string reason = opened.SharingViolation
                        ? "Another process holds the database open (FILE_SHARE_NONE denied; DAO 3704)."
                        : $"Exclusive OS admission for Page 0 seal failed (Win32 {opened.NativeError}).";
                    _ = RestoreUnderLock(reason, previous);
                    return opened.SharingViolation
                        ? ExclusiveAcquireResult.PeerBusy(reason)
                        : ExclusiveAcquireResult.Error(reason);
                }
                _handle = exclusiveFile;
                _preSealAdmission = previous;
                _inExclusiveSealTransition = true;
                swappedFromShared = true;
                return ExclusiveAcquireResult.Ok();
            }
        }

        public bool TryFinishExclusiveSealAndReopenShared(out string? failure)
        {
            failure = null;
            lock (_ioGate)
            {
                if (!_inExclusiveSealTransition)
                {
                    return !_poisoned && _handle is not null;
                }
                _inExclusiveSealTransition = false;
                Admission restore = _preSealAdmission;
                _handle?.Dispose();
                _handle = null;
                OpenResult reopened = OpenHandle(_fullPath, restore);
                if (reopened.File is not { } file)
                {
                    PoisonUnderLock(reopened.NativeError);
                    failure = $"Failed to reopen shared handle after Page 0 seal (Win32 {reopened.NativeError}).";
                    return false;
                }
                if (!MatchesIdentity(file.Identity))
                {
                    file.Dispose();
                    PoisonUnderLock(nativeError: null);
                    failure = "File identity changed while reopening shared handle after Page 0 seal.";
                    return false;
                }
                _handle = file;
                return true;
            }
        }

        public void ReleaseExclusiveSealIfHeld()
        {
            lock (_ioGate)
            {
                if (!_inExclusiveSealTransition)
                {
                    return;
                }
                _inExclusiveSealTransition = false;
                Admission restore = _preSealAdmission;
                _handle?.Dispose();
                _handle = null;
                _ = RestoreUnderLock("Exclusive Page 0 seal aborted before completion", restore);
            }
        }

        public string? TakeWriterLease(PageCache cache, IReadOnlyCollection<ulong> pages, ref bool holderHasLease, IFormatPageCipher? cipher = null)
        {
            if (_poisoned)
            {
                return "the session's file handle is no longer valid after a previous reopen failure";
            }
            // Pin cached pages before taking _ioGate so an in-flight native load waiting on _ioGate in ReadAt cannot deadlock.
            ulong initialExtent = GetExtent();
            Dictionary<ulong, byte[]>? expectedPages = null;
            if (!Writable && pages.Count > 0)
            {
                expectedPages = new Dictionary<ulong, byte[]>(pages.Count);
                foreach (ulong page in pages)
                {
                    if ((page + 1) * (ulong)cache.PageSize > initialExtent)
                    {
                        continue; // appended page: nothing on disk to compare
                    }
                    using PagePin? pin = cache.Pin(page).Pin;
                    if (pin is not null)
                    {
                        expectedPages[page] = pin.Bytes.ToArray();
                    }
                }
            }
            lock (_ioGate)
            {
                if (_handle is null)
                {
                    return "the session's file handle is no longer valid after a previous reopen failure";
                }
                if (_handle.Admission is Admission.Exclusive or Admission.SingleWriterShareRead or Admission.SharedReadWrite)
                {
                    if (!holderHasLease)
                    {
                        holderHasLease = true;
                        _writerLeases++;
                    }
                    return null;
                }
                Admission previousAdmission = _handle.Admission;
                if (previousAdmission == Admission.SharedReadOnly)
                {
                    // BUG-PEER-LOCK-ADMISSION (W-11/W-12/W-L5/W-L6): never silently self-upgrade a SharedReadOnly
                    // handle to SharedReadWrite without explicit companion lock-file admission
                    // (TryOpenSharedReadWriteCandidate + LockFile.Join + CommitSharedReadWriteUpgrade).
                    return "a SharedReadOnly handle cannot upgrade to SharedReadWrite without companion lock admission";
                }
                Admission targetAdmission = Admission.SingleWriterShareRead;
                {
                    _handle.Dispose();
                    _handle = null;
                    OpenResult writer = OpenHandle(_fullPath, targetAdmission);
                    if (writer.File is not { } file)
                    {
                        string why = writer.SharingViolation
                            ? "another open of the file excludes the writer lease (II-09 §3 Step 1: read/write access, FILE_SHARE_READ)"
                            : $"the file cannot be opened for writing (Win32 {writer.NativeError})";
                        return RestoreUnderLock(why, previousAdmission);
                    }
                    if (!MatchesIdentity(file.Identity))
                    {
                        file.Dispose();
                        return RestoreUnderLock("the path names another file object than the session's", previousAdmission);
                    }
                    _handle = file;
                }
                byte[] onDisk = new byte[cache.PageSize];
                byte[]? decodedScratch = cipher is not null ? new byte[cache.PageSize] : null;
                ulong extent = _handle.GetExtent();
                foreach (ulong page in pages)
                {
                    if ((page + 1) * (ulong)cache.PageSize > extent)
                    {
                        continue; // a page the publication appends (W-07/native-metadata-write): nothing on disk to compare, its program grows the file
                    }
                    TransferReceipt read = _handle.ReadAt(page * (ulong)cache.PageSize, onDisk);
                    ReadOnlySpan<byte> plainOnDisk = onDisk;
                    if (read.Status == TransferStatus.Complete && cipher is not null && cipher.Transforms(page))
                    {
                        cipher.Decode(page, onDisk, decodedScratch!);
                        plainOnDisk = decodedScratch!;
                    }
                    if (expectedPages is null
                        || !expectedPages.TryGetValue(page, out byte[]? expected)
                        || read.Status != TransferStatus.Complete
                        || !expected.AsSpan().SequenceEqual(plainOnDisk))
                    {
                        _handle.Dispose();
                        _handle = null;
                        return RestoreUnderLock($"page {page} changed in the file while the session held no lease", previousAdmission);
                    }
                }
                if (!holderHasLease)
                {
                    holderHasLease = true;
                    _writerLeases++;
                }
                return null;
            }
        }

        private string RestoreUnderLock(string why, Admission restoreAdmission)
        {
            OpenResult reader = OpenHandle(_fullPath, restoreAdmission);
            if (reader.File is { } file)
            {
                if (MatchesIdentity(file.Identity))
                {
                    _handle = file;
                    return why;
                }
                file.Dispose();
                PoisonUnderLock(nativeError: null);
                return why + "; the path names another file object than the session's";
            }
            PoisonUnderLock(reader.NativeError);
            return why + $"; the reader handle could not be reopened (Win32 {reader.NativeError})";
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation)
        {
            lock (_ioGate)
            {
                return _handle is { } handle ? handle.ReadAt(offset, buffer, cancellation) : PoisonedTransfer(offset, buffer.Length);
            }
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, bool captureMetadata, out ulong observedExtentBytes, CancellationToken cancellation)
        {
            observedExtentBytes = 0;
            lock (_ioGate)
            {
                if (_handle is not { } handle)
                {
                    return PoisonedTransfer(offset, buffer.Length);
                }
                TransferReceipt receipt = handle.WriteAt(offset, buffer, cancellation);
                if (receipt.Status == TransferStatus.Complete && captureMetadata)
                {
                    if (handle.TryGetExtentAndLastWriteUtc(out observedExtentBytes, out DateTime utc))
                    {
                        if (utc == default)
                        {
                            utc = ReadLastWriteUtc(_fullPath);
                        }
                        if (utc > _lastLocalWriteUtc)
                        {
                            _lastLocalWriteUtc = utc;
                        }
                    }
                    else
                    {
                        try
                        {
                            observedExtentBytes = handle.GetExtent();
                        }
                        catch (IOException)
                        {
                            observedExtentBytes = offset + (ulong)buffer.Length;
                        }
                        utc = ReadLastWriteUtc(_fullPath);
                        if (utc > _lastLocalWriteUtc)
                        {
                            _lastLocalWriteUtc = utc;
                        }
                    }
                }
                return receipt;
            }
        }

        public bool TryGetExtentAndLastWriteUtc(out ulong extentBytes, out DateTime lastWriteUtc)
        {
            lock (_ioGate)
            {
                if (_handle is { } handle && handle.TryGetExtentAndLastWriteUtc(out extentBytes, out lastWriteUtc))
                {
                    if (lastWriteUtc == default)
                    {
                        lastWriteUtc = ReadLastWriteUtc(_fullPath);
                    }
                    return true;
                }
                extentBytes = _handle is { } fallback ? fallback.GetExtent() : 0UL;
                lastWriteUtc = ReadLastWriteUtc(_fullPath);
                return _handle is not null;
            }
        }

        public ulong RefreshLastLocalWriteAndExtent(ulong minimumExtentBytes)
        {
            lock (_ioGate)
            {
                if (_handle is not { } handle)
                {
                    return minimumExtentBytes;
                }
                if (handle.TryGetExtentAndLastWriteUtc(out ulong extentBytes, out DateTime utc))
                {
                    if (utc == default)
                    {
                        utc = ReadLastWriteUtc(_fullPath);
                    }
                    if (utc > _lastLocalWriteUtc)
                    {
                        _lastLocalWriteUtc = utc;
                    }
                    return extentBytes >= minimumExtentBytes ? extentBytes : minimumExtentBytes;
                }
                DateTime fallbackUtc = ReadLastWriteUtc(_fullPath);
                if (fallbackUtc > _lastLocalWriteUtc)
                {
                    _lastLocalWriteUtc = fallbackUtc;
                }
                try
                {
                    ulong fallbackExtent = handle.GetExtent();
                    return fallbackExtent >= minimumExtentBytes ? fallbackExtent : minimumExtentBytes;
                }
                catch (IOException)
                {
                    return minimumExtentBytes;
                }
            }
        }

        public FileOperationResult Flush()
        {
            lock (_ioGate)
            {
                if (_handle is not { } handle)
                {
                    return new FileOperationResult(false, _poisonNativeError ?? ErrorInvalidHandle, "FlushFileBuffers");
                }
                FileOperationResult result = handle.Flush();
                DateTime utc = handle.TryGetExtentAndLastWriteUtc(out _, out DateTime handleUtc) && handleUtc != default
                    ? handleUtc
                    : ReadLastWriteUtc(_fullPath);
                if (utc > _lastLocalWriteUtc)
                {
                    _lastLocalWriteUtc = utc;
                }
                return result;
            }
        }

        public ulong GetExtent()
        {
            lock (_ioGate)
            {
                return _handle is { } handle ? handle.GetExtent() : 0UL;
            }
        }

        public FileOperationResult SetExtent(ulong extent)
        {
            lock (_ioGate)
            {
                return _handle is { } handle
                    ? handle.SetExtent(extent)
                    : new FileOperationResult(false, _poisonNativeError ?? ErrorInvalidHandle, "SetFileInformationByHandle(FileEndOfFileInfo)");
            }
        }

        public void Release(bool heldWriterLease)
        {
            bool disposeHandle = false;
            lock (RegistryGate)
            {
                if (--_refs <= 0)
                {
                    if (_registered && Active.TryGetValue(_fullPath, out SharedBacking? current) && ReferenceEquals(current, this))
                    {
                        Active.Remove(_fullPath);
                    }
                    disposeHandle = true;
                }
            }
            if (disposeHandle)
            {
                lock (_ioGate)
                {
                    _writerLeases = 0;
                    _handle?.Dispose();
                    _handle = null;
                }
            }
            else if (heldWriterLease)
            {
                // R-LOCK-2 RO-ACTUAL: when the last in-process writer closes while shared readers remain,
                // downgrade the shared OS handle back to Admission.ReaderOnly so external openers are not blocked.
                lock (_ioGate)
                {
                    if (_writerLeases > 0 && --_writerLeases == 0 && _handle is { Admission: Admission.SingleWriterShareRead } current)
                    {
                        current.Dispose();
                        _handle = null;
                        OpenResult reader = OpenHandle(_fullPath, Admission.ReaderOnly);
                        if (reader.File is { } file)
                        {
                            if (MatchesIdentity(file.Identity))
                            {
                                _handle = file;
                            }
                            else
                            {
                                file.Dispose();
                                PoisonUnderLock(nativeError: null);
                            }
                        }
                        else
                        {
                            PoisonUnderLock(reader.NativeError);
                        }
                    }
                }
            }
        }
    }

    private readonly SharedBacking _backing;
    private readonly Lock _batchGate = new();
    private List<ulong>? _batchedPages;
    private List<ulong>? _dispatchPages;
    private ulong _batchedMaxEndOffset;
    private int _writeBatchDepth;
    private bool _dispatchingBatch;
    private int _pageSize;
    private FileExtentPolicy? _extentPolicy;
    private TemporarySpillFile? _spill;
    private bool _holdsWriterLease;
    private bool _disposed;

    private SessionFile(SharedBacking backing)
    {
        _backing = backing;
        Incarnation = backing.Incarnation;
        Identity = backing.Identity;
    }

    /// <summary>Open or join the session's reader handle, or the Win32 failure.</summary>
    public static SessionFile? OpenReader(string path, out OpenResult opened) =>
        SharedBacking.OpenOrJoinReader(path, out opened) is { } backing ? new SessionFile(backing) : null;

    /// <summary>
    /// Open a dedicated OS handle under exact ACE <paramref name="admission"/> flags (R-LOCK-1 EX-OPEN, R-LOCK-2
    /// RO-PAIR/RO-PERM/RO-ACTUAL): Exclusive RW (<see cref="Admission.Exclusive"/>), Exclusive RO
    /// (<see cref="Admission.ReaderOnly"/>), Shared RW (<see cref="Admission.SharedReadWrite"/>), or Shared RO
    /// (<see cref="Admission.SharedReadOnly"/>).
    /// </summary>
    public static SessionFile? Open(string path, Admission admission, out OpenResult opened) =>
        SharedBacking.OpenDedicated(path, admission, out opened) is { } backing ? new SessionFile(backing) : null;

    /// <summary>
    /// Open a candidate <see cref="Admission.SharedReadWrite"/> handle alongside a <see cref="Admission.SharedReadOnly"/>
    /// handle without modifying this session's active handle yet; pair with <see cref="CommitSharedReadWriteUpgrade"/>
    /// once companion <see cref="LockFile.Join"/> succeeds (or dispose <paramref name="candidate"/> on failure).
    /// </summary>
    public OpenResult TryOpenSharedReadWriteCandidate(out WindowsFile? candidate) =>
        _backing.TryOpenSharedReadWriteCandidate(out candidate);

    /// <summary>Atomically swap a validated <paramref name="candidate"/> handle into this session, closing the prior read-only handle.</summary>
    public bool CommitSharedReadWriteUpgrade(WindowsFile? candidate) =>
        _backing.CommitSharedReadWriteUpgrade(candidate);

    /// <summary>
    /// Upgrade a <see cref="Admission.SharedReadOnly"/> session handle to <see cref="Admission.SharedReadWrite"/>
    /// when a writable in-process DAO binding joins a read-only pooled session (R-LOCK-2 RO-INPROC).
    /// </summary>
    public OpenResult UpgradeToSharedReadWrite() => _backing.UpgradeToSharedReadWrite();

    /// <summary>Atomically create a new database file under exclusive admission (R-LOCK-1 EX-CREATE, II-09 §3, W-07/new-database-image, r-oracle-1/create-fixture-t1).</summary>
    public static SessionFile? CreateNewExclusive(string path, out OpenResult opened) =>
        SharedBacking.CreateExclusive(path, out opened) is { } backing ? new SessionFile(backing) : null;

    /// <summary>Write synthesized initial database pages to a newly created exclusive <see cref="SessionFile"/>.</summary>
    public static bool WriteNewDatabasePages(SessionFile file, FormatDescriptor format, byte[][] synthesizedPages, out string? error)
    {
        var revisions = new PreparedRevision[synthesizedPages.Length];
        for (int i = 0; i < synthesizedPages.Length; i++)
        {
            revisions[i] = new PreparedRevision(i + 1, (ulong)i, synthesizedPages[i])
            {
                Initialize = true,
                Purpose = WritePurpose.Initialize,
            };
        }
        var unit = new PreparedUnit(format.PageSize, revisions);
        ProgramCompilation compiled = NativeProgram.Compile(unit, ProgramPolicy.CrashOrderData, file.Incarnation, extent: 0);
        if (!compiled.Succeeded)
        {
            error = "native program compilation failed: " + compiled.Failure;
            return false;
        }
        NativeOutcome outcome = NativeProgramExecutor.Run(compiled.Program!, file);
        if (!outcome.Completed)
        {
            error = $"write failed ({outcome.Kind}): {outcome.Cause}";
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>
    /// Optional callback invoked whenever <see cref="WriteAt"/> writes complete page bytes to the OS file, with the
    /// written page numbers and current extent in pages. Callbacks must not retain the passed collection reference
    /// beyond the call (it may be reused across batched publications).
    /// </summary>
    public Action<IReadOnlyCollection<ulong>, ulong>? OnPagesWritten { get; set; }

    /// <summary>
    /// Optional callback invoked immediately when a full page-0 write completes, supplying the exact locally written
    /// page-0 bytes so in-process peers never misclassify opening/closing commit-counter brackets as external OS writes
    /// during a batched publication (Astra Wave 15 Major 2/3).
    /// </summary>
    internal Action<byte[]>? OnLocalPage0Written { get; set; }

    /// <summary>Optional callback invoked after <see cref="Flush"/> succeeds, reporting the updated local write UTC timestamp.</summary>
    public Action<DateTime>? OnFlushed { get; set; }

    /// <summary>
    /// The session's page cache (II-03 §4.1, §5.2): <paramref name="frames"/> frames over this file, with a spill store the
    /// session owns, so images that the cache retains (private overlays, the old images registered read views select)
    /// can leave their frames when a publication needs them (5tw7). The spill file is created at the first spill and
    /// deleted when the session is disposed. One cache per session.
    /// </summary>
    public PageCache CreateCache(int pageSize, int frames, LocalLockManager? locks = null, FileExtentPolicy? extentPolicy = null)
    {
        if (_spill is not null)
        {
            throw new InvalidOperationException("The session already has its cache.");
        }
        FileExtentPolicy policy = extentPolicy ?? new FileExtentPolicy(LargeFileMode.LargeFileMaxExtentBytes);
        TemporarySpillFile spill = TemporarySpillFile.Deferred(pageSize);
        try
        {
            var cache = new PageCache(new FilePageSource(this, (uint)pageSize, LargeFileMode.LargeFileMaxPageNumber, policy), Incarnation, pageSize, frames, spill: spill, locks: locks);
            _pageSize = pageSize;
            _extentPolicy = policy;
            _spill = spill;
            return cache;
        }
        catch
        {
            spill.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates the session's page cache wrapped in an <see cref="EncryptedDatabaseFile"/> so encrypted pages
    /// 1..N decode/encode transparently on disk while <see cref="PageCache"/> frames hold plaintext and
    /// in-place cipher swaps (<c>Database.NewPassword</c>) preserve held cursors.
    /// </summary>
    public PageCache CreateCache(
        int pageSize,
        int frames,
        LocalLockManager? locks,
        IFormatPageCipher? initialCipher,
        out EncryptedDatabaseFile encryptedFile,
        FileExtentPolicy? extentPolicy = null)
    {
        if (_spill is not null)
        {
            throw new InvalidOperationException("The session already has its cache.");
        }
        FileExtentPolicy policy = extentPolicy ?? new FileExtentPolicy(LargeFileMode.LargeFileMaxExtentBytes);
        bool encryptSpill = initialCipher is not null && initialCipher.Transforms(1);
        TemporarySpillFile spill = TemporarySpillFile.Deferred(pageSize, encrypt: encryptSpill);
        EncryptedDatabaseFile? enc = null;
        try
        {
            enc = new EncryptedDatabaseFile(this, new FilePageSource(this, (uint)pageSize, LargeFileMode.LargeFileMaxPageNumber, policy), pageSize, initialCipher)
            {
                OnCipherSwapped = newCipher =>
                {
                    if (newCipher.Transforms(1))
                    {
                        spill.EnableEncryptionIfUnopened();
                    }
                },
            };
            var cache = new PageCache(enc, Incarnation, pageSize, frames, spill: spill, locks: locks);
            _pageSize = pageSize;
            _extentPolicy = policy;
            _spill = spill;
            encryptedFile = enc;
            return cache;
        }
        catch
        {
            enc?.Dispose();
            spill.Dispose();
            throw;
        }
    }

    /// <summary>The live <see cref="FileExtentPolicy"/> attached to this session's <see cref="PageCache"/>, if created.</summary>
    public FileExtentPolicy? ExtentPolicy => _extentPolicy;

    /// <summary>Live <see cref="FileIdentity"/> of the currently active underlying OS handle (re-checked after exclusive seal reopen).</summary>
    internal FileIdentity ActiveHandleIdentity => _backing.ActiveHandleIdentity;

    /// <summary>
    /// Acquire exclusive OS file admission (<c>FILE_SHARE_NONE</c>) on the backing database file for Phase 1
    /// <c>LargeCapable -&gt; LargeActive</c> Page 0 sealing (<c>A-04 §4.3</c>, <c>Astra C2</c>).
    /// </summary>
    internal ExclusiveAcquireResult TryAcquireExclusiveForSeal(out bool swappedFromShared) =>
        _backing.TryAcquireExclusiveForSeal(out swappedFromShared);

    /// <summary>Reopen the prior shared handle after Phase 1 Page 0 sealing completes.</summary>
    internal bool TryFinishExclusiveSealAndReopenShared(out string? failure) =>
        _backing.TryFinishExclusiveSealAndReopenShared(out failure);

    /// <summary>Restore the prior shared handle if Phase 1 Page 0 sealing aborts before completion.</summary>
    internal void ReleaseExclusiveSealIfHeld() =>
        _backing.ReleaseExclusiveSealIfHeld();

    /// <summary>The path of the session's spill file, once <see cref="CreateCache"/> chose it (the file exists from the first spill).</summary>
    public string? SpillPath => _spill?.Path;

    /// <summary>The canonical OS path of the backing database file.</summary>
    public string FullPath => _backing.FullPath;

    /// <summary>The last UTC timestamp observed immediately after a local write or flush through this backing.</summary>
    public DateTime LastLocalWriteUtc => _backing.LastLocalWriteUtc;

    /// <summary>The session's own incarnation: the first handle's, kept across the reopen (the cache's images stay valid).</summary>
    public ulong Incarnation { get; }

    public FileIdentity Identity { get; }

    /// <summary>Whether the session holds the writer lease (Step 1).</summary>
    public bool Writable => _backing.Writable;

    /// <summary>Whether the backing OS handle was poisoned after a failed or mismatched reopen (BUG-CRB-031).</summary>
    internal bool IsPoisoned => _backing.IsPoisoned;

    /// <summary>Test-only override for reopen handles on this backing instance.</summary>
    internal Func<string, Admission, OpenResult>? ReopenForTest
    {
        get => _backing.ReopenOverride;
        set => _backing.ReopenOverride = value;
    }

    /// <summary>
    /// Take the writer lease, if the session does not hold it yet: close the reader handle, open Step 1 (RW + FILE_SHARE_READ),
    /// and check that the file is the same object and that <paramref name="pages"/> still hold <paramref name="cache"/>'s
    /// committed images. On a refusal the reader handle is reopened; null on success, else the reason.
    /// </summary>
    public string? TakeWriterLease(PageCache cache, IReadOnlyCollection<ulong> pages, IFormatPageCipher? cipher = null) =>
        _backing.TakeWriterLease(cache, pages, ref _holdsWriterLease, cipher);

    public bool TryGetExtentAndLastWriteUtc(out ulong extentBytes, out DateTime lastWriteUtc) =>
        _backing.TryGetExtentAndLastWriteUtc(out extentBytes, out lastWriteUtc);

    public void BeginWriteBatch()
    {
        lock (_batchGate)
        {
            _writeBatchDepth++;
        }
    }

    public void EndWriteBatch()
    {
        bool flushNow;
        lock (_batchGate)
        {
            if (_writeBatchDepth > 0)
            {
                _writeBatchDepth--;
            }
            flushNow = _writeBatchDepth == 0;
        }
        if (flushNow)
        {
            FlushBatchedWriteNotifications();
        }
    }

    private bool FlushBatchedWriteNotifications()
    {
        List<ulong>? pagesToNotify;
        ulong minimumExtentBytes;
        bool usingReusableDispatch = false;
        lock (_batchGate)
        {
            if (_batchedPages is null || _batchedPages.Count == 0)
            {
                return false;
            }
            minimumExtentBytes = _batchedMaxEndOffset;
            _batchedMaxEndOffset = 0;
            if (!_dispatchingBatch)
            {
                _dispatchingBatch = true;
                usingReusableDispatch = true;
                pagesToNotify = _batchedPages;
                _batchedPages = _dispatchPages ?? [];
                _batchedPages.Clear();
                _dispatchPages = null;
            }
            else
            {
                pagesToNotify = [.. _batchedPages];
                _batchedPages.Clear();
            }
        }
        try
        {
            // Never allow a metadata lookup failure to drop completed page notifications or mask a write failure (Astra Major 1).
            ulong extentBytes = _backing.RefreshLastLocalWriteAndExtent(minimumExtentBytes);
            if (OnPagesWritten is { } onWritten && _pageSize > 0)
            {
                onWritten(pagesToNotify, extentBytes / (ulong)_pageSize);
            }
        }
        finally
        {
            if (usingReusableDispatch)
            {
                pagesToNotify.Clear();
                lock (_batchGate)
                {
                    _dispatchPages = pagesToNotify;
                    _dispatchingBatch = false;
                }
            }
        }
        return true;
    }

    public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
        Own(_backing.ReadAt(offset, buffer, cancellation));

    public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
    {
        bool touchesPage0 = _pageSize > 0 && buffer.Length > 0 && offset < (ulong)_pageSize;
        bool batched;
        lock (_batchGate)
        {
            batched = _writeBatchDepth > 0;
        }
        // Page-0 writes (commit-counter brackets) are rare (at most 2 per publication) and update external-write
        // detection immediately so peers never misclassify in-flight local brackets as external OS writes (Astra Major 2/3).
        bool deferNotification = batched && !touchesPage0;
        TransferReceipt receipt = Own(_backing.WriteAt(offset, buffer, captureMetadata: !deferNotification, out ulong observedExtentBytes, cancellation));
        if (receipt.Status == TransferStatus.Complete && _pageSize > 0 && buffer.Length > 0)
        {
            if (touchesPage0 && offset == 0 && buffer.Length >= _pageSize)
            {
                OnLocalPage0Written?.Invoke(buffer.Span[.._pageSize].ToArray());
            }
            ulong firstPage = offset / (ulong)_pageSize;
            ulong endOffset = offset + (ulong)buffer.Length;
            ulong lastPage = (endOffset - 1) / (ulong)_pageSize;
            if (deferNotification)
            {
                bool appended = false;
                lock (_batchGate)
                {
                    if (_writeBatchDepth > 0)
                    {
                        List<ulong> list = _batchedPages ??= new List<ulong>(16);
                        for (ulong p = firstPage; p <= lastPage; p++)
                        {
                            if (list.Count == 0 || list[^1] != p)
                            {
                                list.Add(p);
                            }
                        }
                        if (endOffset > _batchedMaxEndOffset)
                        {
                            _batchedMaxEndOffset = endOffset;
                        }
                        appended = true;
                    }
                }
                if (appended)
                {
                    return receipt;
                }
                observedExtentBytes = _backing.RefreshLastLocalWriteAndExtent(endOffset);
            }
            if (OnPagesWritten is { } onWritten)
            {
                ulong[] pages = new ulong[lastPage - firstPage + 1];
                for (ulong p = firstPage; p <= lastPage; p++)
                {
                    pages[p - firstPage] = p;
                }
                ulong extentPages = Math.Max(observedExtentBytes, endOffset) / (ulong)_pageSize;
                onWritten(pages, extentPages);
            }
        }
        return receipt;
    }

    public FileOperationResult Flush()
    {
        // Drain any pending (including callback-reentrant) write notifications before FlushFileBuffers (Astra Minor 5).
        while (FlushBatchedWriteNotifications())
        {
        }
        FileOperationResult result = _backing.Flush();
        if (result.Succeeded)
        {
            OnFlushed?.Invoke(_backing.LastLocalWriteUtc);
        }
        return result;
    }

    public ulong GetExtent() => _backing.GetExtent();

    public FileOperationResult SetExtent(ulong extent) => _backing.SetExtent(extent);

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            bool heldLease = _holdsWriterLease;
            _holdsWriterLease = false;
            try
            {
                _backing.Release(heldLease);
            }
            finally
            {
                _spill?.Dispose();
                _spill = null;
            }
        }
    }

    /// <summary>A receipt of the current handle, named by the session's incarnation (the program and cache check it).</summary>
    private TransferReceipt Own(TransferReceipt receipt) =>
        receipt.FileIncarnation == Incarnation ? receipt : receipt with { FileIncarnation = Incarnation };
}
