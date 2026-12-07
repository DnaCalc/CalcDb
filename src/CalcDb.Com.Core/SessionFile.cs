using CalcDb.Format;
using CalcDb.Isam;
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
public sealed class SessionFile : IPositionedFile
{
    /// <summary>
    /// Refcounted OS file handle shared across simultaneous in-process <see cref="ComDatabaseSession"/>s on the same
    /// canonical path (R-LOCK-3 / r-q50-jk44-ddl-vis): preserves external-process OS sharing exclusion
    /// (<see cref="Admission.ReaderOnly"/> promoted to <see cref="Admission.SingleWriterShareRead"/>) while allowing
    /// separate in-process DAO and ADO sessions (and multiple ADO Connections) to read and write the same file.
    /// </summary>
    private sealed class SharedBacking
    {
        private static readonly Lock RegistryGate = new();
        private static readonly Dictionary<string, SharedBacking> Active = new(StringComparer.OrdinalIgnoreCase);

        private readonly Lock _ioGate = new();
        private readonly string _fullPath;
        private readonly bool _registered;
        private WindowsFile _handle;
        private int _refs = 1;
        private DateTime _lastLocalWriteUtc;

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

        public bool Writable
        {
            get
            {
                lock (_ioGate)
                {
                    return _handle.Admission is Admission.Exclusive or Admission.SingleWriterShareRead;
                }
            }
        }

        public static SharedBacking? OpenOrJoinReader(string path, out OpenResult opened)
        {
            string full = Path.GetFullPath(path);
            lock (RegistryGate)
            {
                if (Active.TryGetValue(full, out SharedBacking? existing) && existing._refs > 0)
                {
                    existing._refs++;
                    opened = new OpenResult(existing._handle, 0, false);
                    return existing;
                }
            }
            opened = WindowsFile.Open(full, Admission.ReaderOnly);
            if (opened.File is not { } file)
            {
                return null;
            }
            lock (RegistryGate)
            {
                if (Active.TryGetValue(full, out SharedBacking? raced) && raced._refs > 0)
                {
                    file.Dispose();
                    raced._refs++;
                    return raced;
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

        private int _writerLeases;

        public string? TakeWriterLease(PageCache cache, IReadOnlyCollection<ulong> pages, ref bool holderHasLease, IFormatPageCipher? cipher = null)
        {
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
                if (_handle.Admission is Admission.Exclusive or Admission.SingleWriterShareRead)
                {
                    if (!holderHasLease)
                    {
                        holderHasLease = true;
                        _writerLeases++;
                    }
                    return null;
                }
                _handle.Dispose();
                OpenResult writer = WindowsFile.Open(_fullPath, Admission.SingleWriterShareRead);
                if (writer.File is not { } file)
                {
                    string why = writer.SharingViolation
                        ? "another open of the file excludes the writer lease (II-09 §3 Step 1: read/write access, FILE_SHARE_READ)"
                        : $"the file cannot be opened for writing (Win32 {writer.NativeError})";
                    return RestoreUnderLock(why);
                }
                if (file.Identity.VolumeSerial != Identity.VolumeSerial || file.Identity.FileId != Identity.FileId)
                {
                    file.Dispose();
                    return RestoreUnderLock("the path names another file object than the session's");
                }
                _handle = file;
                byte[] onDisk = new byte[cache.PageSize];
                byte[]? decodedScratch = cipher is not null ? new byte[cache.PageSize] : null;
                ulong extent = file.GetExtent();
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
                        return RestoreUnderLock($"page {page} changed in the file while the session held no lease");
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

        private string RestoreUnderLock(string why)
        {
            OpenResult reader = WindowsFile.Open(_fullPath, Admission.ReaderOnly);
            if (reader.File is { } file)
            {
                _handle = file;
                return why;
            }
            return why + $"; the reader handle could not be reopened (Win32 {reader.NativeError})";
        }

        public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation)
        {
            lock (_ioGate)
            {
                return _handle.ReadAt(offset, buffer, cancellation);
            }
        }

        public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation)
        {
            lock (_ioGate)
            {
                TransferReceipt receipt = _handle.WriteAt(offset, buffer, cancellation);
                if (receipt.Status == TransferStatus.Complete)
                {
                    DateTime utc = ReadLastWriteUtc(_fullPath);
                    if (utc > _lastLocalWriteUtc)
                    {
                        _lastLocalWriteUtc = utc;
                    }
                }
                return receipt;
            }
        }

        public FileOperationResult Flush()
        {
            lock (_ioGate)
            {
                FileOperationResult result = _handle.Flush();
                DateTime utc = ReadLastWriteUtc(_fullPath);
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
                return _handle.GetExtent();
            }
        }

        public FileOperationResult SetExtent(ulong extent)
        {
            lock (_ioGate)
            {
                return _handle.SetExtent(extent);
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
                    _handle.Dispose();
                }
            }
            else if (heldWriterLease)
            {
                // R-LOCK-2 RO-ACTUAL: when the last in-process writer closes while shared readers remain,
                // downgrade the shared OS handle back to Admission.ReaderOnly so external openers are not blocked.
                lock (_ioGate)
                {
                    if (_writerLeases > 0 && --_writerLeases == 0 && _handle.Admission == Admission.SingleWriterShareRead)
                    {
                        _handle.Dispose();
                        OpenResult reader = WindowsFile.Open(_fullPath, Admission.ReaderOnly);
                        if (reader.File is { } file)
                        {
                            _handle = file;
                        }
                    }
                }
            }
        }
    }

    private readonly SharedBacking _backing;
    private int _pageSize;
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

    /// <summary>Optional callback invoked whenever <see cref="WriteAt"/> writes complete page bytes to the OS file, with the written page numbers and current extent in pages.</summary>
    public Action<IReadOnlyCollection<ulong>, ulong>? OnPagesWritten { get; set; }

    /// <summary>
    /// The session's page cache (II-03 §4.1, §5.2): <paramref name="frames"/> frames over this file, with a spill store the
    /// session owns, so images that the cache retains (private overlays, the old images registered read views select)
    /// can leave their frames when a publication needs them (5tw7). The spill file is created at the first spill and
    /// deleted when the session is disposed. One cache per session.
    /// </summary>
    public PageCache CreateCache(int pageSize, int frames, LocalLockManager? locks = null)
    {
        if (_spill is not null)
        {
            throw new InvalidOperationException("The session already has its cache.");
        }
        TemporarySpillFile spill = TemporarySpillFile.Deferred(pageSize);
        try
        {
            var cache = new PageCache(new FilePageSource(this, (uint)pageSize, 0xFFFFFF, uint.MaxValue), Incarnation, pageSize, frames, spill: spill, locks: locks);
            _pageSize = pageSize;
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
        out EncryptedDatabaseFile encryptedFile)
    {
        if (_spill is not null)
        {
            throw new InvalidOperationException("The session already has its cache.");
        }
        TemporarySpillFile spill = TemporarySpillFile.Deferred(pageSize);
        EncryptedDatabaseFile? enc = null;
        try
        {
            enc = new EncryptedDatabaseFile(this, new FilePageSource(this, (uint)pageSize, 0xFFFFFF, uint.MaxValue), pageSize, initialCipher);
            var cache = new PageCache(enc, Incarnation, pageSize, frames, spill: spill, locks: locks);
            _pageSize = pageSize;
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

    /// <summary>
    /// Take the writer lease, if the session does not hold it yet: close the reader handle, open Step 1 (RW + FILE_SHARE_READ),
    /// and check that the file is the same object and that <paramref name="pages"/> still hold <paramref name="cache"/>'s
    /// committed images. On a refusal the reader handle is reopened; null on success, else the reason.
    /// </summary>
    public string? TakeWriterLease(PageCache cache, IReadOnlyCollection<ulong> pages, IFormatPageCipher? cipher = null) =>
        _backing.TakeWriterLease(cache, pages, ref _holdsWriterLease, cipher);

    public TransferReceipt ReadAt(ulong offset, Memory<byte> buffer, CancellationToken cancellation = default) =>
        Own(_backing.ReadAt(offset, buffer, cancellation));

    public TransferReceipt WriteAt(ulong offset, ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
    {
        TransferReceipt receipt = Own(_backing.WriteAt(offset, buffer, cancellation));
        if (receipt.Status == TransferStatus.Complete && OnPagesWritten is { } onWritten && _pageSize > 0 && buffer.Length > 0)
        {
            ulong firstPage = offset / (ulong)_pageSize;
            ulong lastPage = (offset + (ulong)buffer.Length - 1) / (ulong)_pageSize;
            ulong[] pages = new ulong[lastPage - firstPage + 1];
            for (ulong p = firstPage; p <= lastPage; p++)
            {
                pages[p - firstPage] = p;
            }
            ulong extentPages = _backing.GetExtent() / (ulong)_pageSize;
            onWritten(pages, extentPages);
        }
        return receipt;
    }

    public FileOperationResult Flush() => _backing.Flush();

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
    private TransferReceipt Own(TransferReceipt receipt) => receipt with { FileIncarnation = Incarnation };
}
