using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Worker;

/// <summary>Observes the attempt's input and work files, keeping lock-file bytes as artifacts.</summary>
internal sealed class FileObserver(string attemptDir, ArtifactWriter artifacts, Action<string>? onBeforeOpen = null, bool keepObservedDbFiles = false)
{
    public FilesEvent Observe(int seq, string path, string label, bool keep = false, int pageSize = 0)
    {
        var files = new List<FileObservation>();
        var seenObservedNames = keepObservedDbFiles && !keep ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        foreach (string sub in (string[])["inputs", "work"])
        {
            string dir = Path.Combine(attemptDir, sub);
            foreach (string file in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal))
            {
                if (ObserveFile(file, seq, sub, label, keep, pageSize, seenObservedNames) is { } observation)
                {
                    files.Add(observation);
                }
            }
        }
        return new FilesEvent { Seq = seq, ProgramPath = path, Label = label, Files = files };
    }

    /// <summary>
    /// Opens <paramref name="file"/> for shared reading (allowing concurrent delete). Returns <c>null</c> when the file
    /// disappeared between directory enumeration and open — already unlinked (<see cref="FileNotFoundException"/>,
    /// r-q-cat-txn-lock/ex-default-omitted-arguments) or marked delete-pending on Windows
    /// (<see cref="UnauthorizedAccessException"/> with <c>STATUS_DELETE_PENDING</c> or <c>!File.Exists</c>,
    /// r-q-cat-txn-lock/read-refresh-grid). Any other <see cref="IOException"/> (such as a sharing violation,
    /// r-lock-perm/accdb-readonly-lockfile-all-modes) or access denial on an existing file propagates.
    /// </summary>
    internal static FileStream? TryOpenSharedRead(string file)
    {
        try
        {
            return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (UnauthorizedAccessException) when (IsDeletePendingOrMissing(file))
        {
            return null;
        }
    }

    /// <summary>
    /// Distinguishes a Windows <c>STATUS_DELETE_PENDING</c> (<c>0xC0000056</c>) or already-unlinked file from a real
    /// access denial when opening a file throws <see cref="UnauthorizedAccessException"/>. While a deleting handle is
    /// still open, <see cref="File.Exists"/> still returns <c>true</c>, whereas <c>NtOpenFile</c> directly returns
    /// <c>STATUS_DELETE_PENDING</c> (<c>0xC0000056</c>).
    /// </summary>
    private static bool IsDeletePendingOrMissing(string file)
    {
        if (!File.Exists(file))
        {
            return true;
        }
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }
        const uint FileReadAttributes = 0x80;
        const uint ShareAll = 0x7;
        const uint ObjCaseInsensitive = 0x40;
        const uint StatusDeletePending = 0xC0000056;
        const uint StatusObjectNameNotFound = 0xC0000034;
        const uint StatusObjectPathNotFound = 0xC000003A;

        string fullPath = Path.GetFullPath(file);
        string ntPath = fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? @"\??\" + fullPath[4..]
            : fullPath.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\??\UNC\" + fullPath[2..]
                : @"\??\" + fullPath;
        if (ntPath.Length > (ushort.MaxValue - 2) / 2)
        {
            return false;
        }
        int byteLen = ntPath.Length * 2;
        nint pathBuf = 0;
        nint usBuf = 0;
        try
        {
            pathBuf = Marshal.StringToHGlobalUni(ntPath);
            usBuf = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            var us = new UnicodeString
            {
                Length = (ushort)byteLen,
                MaximumLength = (ushort)(byteLen + 2),
                Buffer = pathBuf,
            };
            Marshal.StructureToPtr(us, usBuf, fDeleteOld: false);
            var oa = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                ObjectName = usBuf,
                Attributes = ObjCaseInsensitive,
            };
            uint status = NtOpenFile(out nint handle, FileReadAttributes, ref oa, out _, ShareAll, 0);
            if ((int)status >= 0 && handle != 0 && handle != -1)
            {
                _ = CloseHandle(handle);
                return false;
            }
            return status is StatusDeletePending or StatusObjectNameNotFound or StatusObjectPathNotFound;
        }
        finally
        {
            if (usBuf != 0)
            {
                Marshal.FreeHGlobal(usBuf);
            }
            if (pathBuf != 0)
            {
                Marshal.FreeHGlobal(pathBuf);
            }
        }
    }

    /// <summary>The first 8 hex digits of the SHA-256 of each page, read through the already-open stream.</summary>
    private static List<string> PageHashes(Stream stream, int pageSize)
    {
        var hashes = new List<string>();
        var buffer = new byte[pageSize];
        int read;
        while ((read = stream.ReadAtLeast(buffer, pageSize, throwOnEndOfStream: false)) > 0)
        {
            hashes.Add(Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, read)))[..8]);
        }
        return hashes;
    }

    private FileObservation? ObserveFile(string file, int seq, string sub, string label, bool keep, int pageSize, HashSet<string>? seenObservedNames)
    {
        string relative = Path.GetRelativePath(attemptDir, file).Replace('\\', '/');
        string fileName = Path.GetFileName(file);
        bool isLock = file.EndsWith(".laccdb", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".ldb", StringComparison.OrdinalIgnoreCase);
        try
        {
            onBeforeOpen?.Invoke(file);
            using FileStream? stream = TryOpenSharedRead(file);
            if (stream is null)
            {
                return null;
            }
            long length = stream.Length;
            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            FileAttributes attributes = File.GetAttributes(stream.SafeFileHandle);
            string sha = Convert.ToHexStringLower(SHA256.HashData(stream));
            string? role = null;
            if (isLock)
            {
                role = $"lockfile:{label}:{fileName}";
                stream.Position = 0;
                ArtifactRef added = artifacts.Add(stream, role, "lock-file");
                role = added.Role[artifacts.Prefix.Length..];
            }
            else if (keep)
            {
                role = $"snapshot:{label}:{fileName}";
                stream.Position = 0;
                ArtifactRef added = artifacts.Add(stream, role, "file-snapshot");
                role = added.Role[artifacts.Prefix.Length..];
            }
            else if (keepObservedDbFiles
                && (fileName.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".mdb", StringComparison.OrdinalIgnoreCase)))
            {
                // Keep FileObservation.ArtifactRole null so capture.json stays byte-identical to oracle captures
                // for calls.trace@14, while calls.structural@1 can resolve mid-session snapshots from artifacts.
                string observedRole = seenObservedNames is null || seenObservedNames.Add(fileName)
                    ? $"observed:{seq}:{label}:{fileName}"
                    : $"observed:{seq}:{sub}:{label}:{fileName}";
                stream.Position = 0;
                artifacts.Add(stream, observedRole, "observed-db-snapshot");
            }
            List<string>? pageHashes = null;
            if (pageSize > 0 && !isLock)
            {
                stream.Position = 0;
                pageHashes = PageHashes(stream, pageSize);
            }
            return new FileObservation
            {
                RelativePath = relative,
                Length = length,
                Sha256 = sha,
                LastWriteUtc = lastWriteUtc.ToString("O", CultureInfo.InvariantCulture),
                Attributes = attributes.ToString(),
                ArtifactRole = role,
                PageSize = pageSize > 0 && !isLock ? pageSize : null,
                PageHashes = pageHashes,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var info = new FileInfo(file);
            return new FileObservation
            {
                RelativePath = relative,
                Length = info.Exists ? info.Length : null,
                Attributes = info.Exists ? info.Attributes.ToString() : null,
                Error = ex.GetType().Name + " (HRESULT " + Hr(ex.HResult) + "): " + ex.Message,
            };
        }
    }

    private static string Hr(int hr) => "0x" + ((uint)hr).ToString("X8", CultureInfo.InvariantCulture);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nint Information;
    }

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint NtOpenFile(out nint fileHandle, uint desiredAccess, ref ObjectAttributes objectAttributes, out IoStatusBlock ioStatusBlock, uint shareAccess, uint openOptions);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}

/// <summary>Copies bytes into the attempt's artifact directory and records their references.</summary>
internal sealed class ArtifactWriter(string attemptDir, string prefix = "")
{
    private readonly List<ArtifactRef> _artifacts = [];
    private readonly HashSet<string> _usedRoles = new(StringComparer.Ordinal);

    public string Prefix => prefix;

    public IReadOnlyList<ArtifactRef> Artifacts => _artifacts;

    public ArtifactRef Add(Stream source, string role, string kind)
    {
        string baseRole = prefix + role;
        bool roleAlreadySeen = _usedRoles.Contains(baseRole);
        Stream readStream = source;
        MemoryStream? buffered = null;
        string? precomputedSha = null;
        long precomputedLength = 0;
        try
        {
            if (roleAlreadySeen)
            {
                if (source.CanSeek)
                {
                    long startPos = source.Position;
                    precomputedLength = source.Length - startPos;
                    precomputedSha = Convert.ToHexStringLower(SHA256.HashData(source));
                    source.Position = startPos;
                }
                else
                {
                    buffered = new MemoryStream();
                    source.CopyTo(buffered);
                    buffered.Position = 0;
                    precomputedLength = buffered.Length;
                    precomputedSha = Convert.ToHexStringLower(SHA256.HashData(buffered));
                    buffered.Position = 0;
                    readStream = buffered;
                }

                // Deduplicate cleanly when the same (baseRole, kind, length, sha256) is observed repeatedly
                // (for example ObserveFiles inside LoopUntil or ForEachItem without file mutation).
                for (int i = 0; i < _artifacts.Count; i++)
                {
                    ArtifactRef existing = _artifacts[i];
                    if (existing.Kind == kind
                        && existing.Length == precomputedLength
                        && existing.Sha256 == precomputedSha
                        && IsSameOrDisambiguatedRole(existing.Role, baseRole))
                    {
                        return existing;
                    }
                }
            }

            string effectiveRole = baseRole;
            if (roleAlreadySeen)
            {
                int suffix = 2;
                while (_usedRoles.Contains($"{baseRole}#{suffix.ToString(CultureInfo.InvariantCulture)}"))
                {
                    suffix++;
                }
                effectiveRole = $"{baseRole}#{suffix.ToString(CultureInfo.InvariantCulture)}";
            }

            string sanitized = string.Concat(role.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));
            string baseName = prefix + (sanitized.Length == 0 ? "artifact" : sanitized);
            string ext = Path.GetExtension(baseName);
            string stem = ext.Length > 0 ? baseName[..^ext.Length] : baseName;
            string artifactsDir = Path.Combine(attemptDir, "artifacts");

            string name = baseName;
            string target = Path.Combine(artifactsDir, name);
            FileStream destination;
            for (int attempt = 2; ; attempt++)
            {
                try
                {
                    destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                    break;
                }
                catch (IOException) when (File.Exists(target))
                {
                    name = $"{stem}__{attempt.ToString(CultureInfo.InvariantCulture)}{ext}";
                    target = Path.Combine(artifactsDir, name);
                }
            }
            using (destination)
            {
                readStream.CopyTo(destination);
            }

            string relative = "artifacts/" + name;
            // Hash the written target unless bytes came from our immutable memory buffer, so a concurrent peer
            // mutation on a shared FileStream can never cause ArtifactRef to disagree with the stored file.
            long length = buffered is not null ? precomputedLength : new FileInfo(target).Length;
            string sha = buffered is not null ? precomputedSha! : Hashing.Sha256File(target);
            var artifact = new ArtifactRef(effectiveRole, kind, relative, length, sha);
            _usedRoles.Add(effectiveRole);
            _artifacts.Add(artifact);
            return artifact;
        }
        finally
        {
            buffered?.Dispose();
        }
    }

    private static bool IsSameOrDisambiguatedRole(string existingRole, string baseRole) =>
        existingRole == baseRole
        || (existingRole.Length > baseRole.Length + 1
            && existingRole.StartsWith(baseRole, StringComparison.Ordinal)
            && existingRole[baseRole.Length] == '#'
            && int.TryParse(existingRole.AsSpan(baseRole.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _));
}