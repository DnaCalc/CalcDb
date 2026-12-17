using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using CalcDb.Evidence;
using System.Runtime.InteropServices;

namespace CalcDb.Corpus;

/// <summary>
/// Options controlling memory bounds and temporary spill storage for <see cref="RowComparer.CompareMultiset"/>.
/// </summary>
/// <param name="MaxInMemoryBytes">Approximate per-chunk byte budget before spilling sorted row runs to temporary files.</param>
/// <param name="TempDirectory">Optional parent directory for spill runs; defaults to <see cref="Path.GetTempPath"/>.</param>
public sealed record RowComparisonOptions(long MaxInMemoryBytes = RowComparisonOptions.DefaultMaxInMemoryBytes, string? TempDirectory = null)
{
    public const long DefaultMaxInMemoryBytes = 16L * 1024 * 1024;
    public static RowComparisonOptions Default { get; } = new();
}

/// <summary>
/// Rowset comparison under an explicit rule (II-15 §13, T-EVID-18). Ordered comparison streams the typed rows.
/// Multiset comparison encodes each pure-value row as one self-delimiting canonical byte sequence (tag, lengths and
/// exact payloads; never printed text) and merges groups by the key (digest, full bytes), so a digest collision is
/// resolved by the bytes and digest order never mispairs groups. When encoded keys exceed <see cref="RowComparisonOptions.MaxInMemoryBytes"/>,
/// sorted chunks spill to bounded temporary files cleaned up deterministically on completion or error.
/// The end of a side is a sentinel, never a row.
/// </summary>
public static class RowComparer
{
    /// <summary>The digest of an encoded row under the rule; replaceable only so tests can force collisions.</summary>
    public delegate ulong RowDigest(ReadOnlySpan<byte> encodedRow);

    public static ulong Sha256Digest(ReadOnlySpan<byte> encoded) => BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(encoded));

    public static ComparisonRecord CompareOrdered(string caseId, string oracle, string candidate, IReadOnlyList<IReadOnlyList<CapturedValue>> expected, IReadOnlyList<IReadOnlyList<CapturedValue>> actual, int maxDifferences = 16)
    {
        var comparer = new ValueComparer();
        var differences = new List<Difference>();
        bool truncated = false;
        void Add(Difference d)
        {
            if (differences.Count < maxDifferences)
            {
                differences.Add(d);
            }
            else
            {
                truncated = true;
            }
        }
        int rows = Math.Max(expected.Count, actual.Count);
        for (int r = 0; r < rows; r++)
        {
            if (r >= expected.Count || r >= actual.Count)
            {
                Add(new Difference($"row[{r}]", r < expected.Count ? "row" : "(end)", r < actual.Count ? "row" : "(end)", "row-count"));
                continue;
            }
            if (expected[r].Count != actual[r].Count)
            {
                Add(new Difference($"row[{r}]", $"{expected[r].Count} fields", $"{actual[r].Count} fields", "field-count"));
                continue;
            }
            for (int f = 0; f < expected[r].Count; f++)
            {
                if (comparer.Compare(expected[r][f], actual[r][f], $"row[{r}].field[{f}]") is { } d)
                {
                    Add(d);
                }
            }
        }
        return Record(caseId, oracle, candidate, Rules.OrderedRows, differences, truncated, []);
    }

    public static ComparisonRecord CompareMultiset(string caseId, string oracle, string candidate, IReadOnlyList<IReadOnlyList<CapturedValue>> expected, IReadOnlyList<IReadOnlyList<CapturedValue>> actual, RowDigest? digest = null, int maxDifferences = 16) =>
        CompareMultiset(caseId, oracle, candidate, expected, actual, digest, maxDifferences, options: null);

    public static ComparisonRecord CompareMultiset(string caseId, string oracle, string candidate, IReadOnlyList<IReadOnlyList<CapturedValue>> expected, IReadOnlyList<IReadOnlyList<CapturedValue>> actual, RowDigest? digest, int maxDifferences, RowComparisonOptions? options)
    {
        digest ??= Sha256Digest;
        RowComparisonOptions opts = options ?? RowComparisonOptions.Default;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(opts.MaxInMemoryBytes);

        if (expected.Concat(actual).SelectMany(r => r).Any(NotPureValue))
        {
            return new ComparisonRecord
            {
                CaseId = caseId,
                OracleCapture = oracle,
                CandidateCapture = candidate,
                Rule = Rules.MultisetRows.Key,
                Status = ComparisonStatus.Unresolved,
                Notes = ["Rows contain object references or unsupported captures: the multiset relation needs a qualified identity graph."],
            };
        }

        using var spill = new SpillWorkspace(opts.TempDirectory);
        using SortedRowStream left = BuildSortedSide("oracle", expected, digest, opts.MaxInMemoryBytes, spill);
        using SortedRowStream right = BuildSortedSide("candidate", actual, digest, opts.MaxInMemoryBytes, spill);

        var differences = new List<Difference>();
        bool truncated = false;
        bool hasLeft = left.TryMoveNext(out RowKey leftCurrent);
        bool hasRight = right.TryMoveNext(out RowKey rightCurrent);
        while (hasLeft || hasRight)
        {
            int order = !hasLeft ? 1 : !hasRight ? -1 : CompareKeys(leftCurrent, rightCurrent);
            RowKey groupHead = order <= 0 ? leftCurrent : rightCurrent;
            int rightFirstRow = order >= 0 ? rightCurrent.Row : 0;
            int countLeft = 0;
            if (order <= 0)
            {
                countLeft = 1;
                while ((hasLeft = left.TryMoveNext(out leftCurrent)) && CompareKeys(leftCurrent, groupHead) == 0)
                {
                    countLeft++;
                }
            }
            int countRight = 0;
            if (order >= 0)
            {
                countRight = 1;
                while ((hasRight = right.TryMoveNext(out rightCurrent)) && CompareKeys(rightCurrent, groupHead) == 0)
                {
                    countRight++;
                }
            }
            if (countLeft != countRight)
            {
                byte[] bytes = groupHead.Bytes;
                var d = new Difference(
                    $"rows{{key {Convert.ToHexStringLower(bytes.AsSpan(0, Math.Min(bytes.Length, 24)))}…}}",
                    $"{countLeft} occurrence(s){(order <= 0 ? $" first at oracle row {groupHead.Row}" : "")}",
                    $"{countRight} occurrence(s){(order >= 0 ? $" first at candidate row {rightFirstRow}" : "")}",
                    order == 0 ? "multiplicity" : order < 0 ? "missing-in-candidate" : "excess-in-candidate");
                if (differences.Count < maxDifferences)
                {
                    differences.Add(d);
                }
                else
                {
                    truncated = true;
                }
            }
        }
        return Record(caseId, oracle, candidate, Rules.MultisetRows, differences, truncated, [$"{expected.Count} oracle rows, {actual.Count} candidate rows"]);
    }

    private readonly record struct RowKey(ulong Digest, byte[] Bytes, int Row);

    private static bool NotPureValue(CapturedValue v) => v.Identity is not null || v.Unsupported is not null || (v.Array?.Elements?.Any(NotPureValue) ?? false);

    private static SortedRowStream BuildSortedSide(
        string side,
        IReadOnlyList<IReadOnlyList<CapturedValue>> rows,
        RowDigest digest,
        long maxChunkBytes,
        SpillWorkspace spill)
    {
        var chunk = new List<RowKey>();
        var spilledFiles = new List<string>();
        long chunkBytes = 0;
        const long EntryOverheadBytes = 40;

        for (int r = 0; r < rows.Count; r++)
        {
            byte[] encoded = EncodeExactRow(rows[r]);
            ulong rowDigest = digest(encoded);
            long itemBytes = EntryOverheadBytes + encoded.Length;
            if (chunk.Count > 0 && chunkBytes + itemBytes > maxChunkBytes)
            {
                spilledFiles.Add(spill.WriteSortedRun(side, spilledFiles.Count, chunk));
                chunk.Clear();
                chunkBytes = 0;
            }
            chunk.Add(new RowKey(rowDigest, encoded, r));
            chunkBytes += itemBytes;
        }

        if (spilledFiles.Count == 0)
        {
            chunk.Sort(CompareKeysWithRow);
            return new SortedRowStream(chunk);
        }

        if (chunk.Count > 0)
        {
            spilledFiles.Add(spill.WriteSortedRun(side, spilledFiles.Count, chunk));
            chunk.Clear();
        }
        spilledFiles = CompactSpillRuns(side, spilledFiles, spill);
        return new SortedRowStream(spilledFiles, spill);
    }

    private const int MaxSpillMergeFanIn = 64;

    private static List<string> CompactSpillRuns(string side, List<string> runs, SpillWorkspace spill)
    {
        int pass = 0;
        while (runs.Count > MaxSpillMergeFanIn)
        {
            var nextLevel = new List<string>((runs.Count + MaxSpillMergeFanIn - 1) / MaxSpillMergeFanIn);
            for (int offset = 0; offset < runs.Count; offset += MaxSpillMergeFanIn)
            {
                int batchCount = Math.Min(MaxSpillMergeFanIn, runs.Count - offset);
                List<string> batch = runs.GetRange(offset, batchCount);
                if (batchCount == 1)
                {
                    nextLevel.Add(batch[0]);
                    continue;
                }
                string mergedPath = spill.MergeRunBatch($"{side}-m{pass}-{nextLevel.Count}", batch);
                nextLevel.Add(mergedPath);
                foreach (string consumed in batch)
                {
                    spill.DeleteRun(consumed);
                }
            }
            runs = nextLevel;
            pass++;
        }
        return runs;
    }

    private sealed class SpillWorkspace(string? parentDirectory) : IDisposable
    {
        private string? _directory;

        public string WriteSortedRun(string side, int runIndex, List<RowKey> entries)
        {
            entries.Sort(CompareKeysWithRow);
            _directory ??= CreateUniqueDirectory(parentDirectory);
            string path = Path.Combine(_directory, $"{side}-run-{runIndex}.bin");
            using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 16384);
            using var writer = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true);
            foreach (RowKey k in entries)
            {
                WriteKey(writer, k);
            }
            return path;
        }

        public string MergeRunBatch(string tag, IReadOnlyList<string> inputPaths)
        {
            _directory ??= CreateUniqueDirectory(parentDirectory);
            string outputPath = Path.Combine(_directory, $"{tag}.bin");
            using var merged = new SortedRowStream(inputPaths);
            using var fs = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 16384);
            using var writer = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true);
            while (merged.TryMoveNext(out RowKey key))
            {
                WriteKey(writer, key);
            }
            return outputPath;
        }

        public void DeleteRun(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private static void WriteKey(BinaryWriter writer, RowKey k)
        {
            writer.Write(k.Digest);
            writer.Write(k.Row);
            writer.Write(k.Bytes.Length);
            writer.Write(k.Bytes);
        }

        private static string CreateUniqueDirectory(string? parentDirectory)
        {
            string root = string.IsNullOrWhiteSpace(parentDirectory) ? Path.GetTempPath() : parentDirectory;
            string dir = Path.Combine(root, $"calcdb-rowspill-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }

        public void Dispose()
        {
            if (_directory is { } dir && Directory.Exists(dir))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch
                {
                }
            }
        }
    }

    private sealed class SortedRowStream : IDisposable
    {
        private readonly List<RowKey>? _inMemory;
        private readonly BinaryReader[]? _readers;
        private readonly PriorityQueue<(RowKey Key, int ReaderIndex), RowKey>? _heap;
        private int _index;

        public SortedRowStream(List<RowKey> inMemory)
        {
            _inMemory = inMemory;
        }

        public SortedRowStream(IReadOnlyList<string> runFiles, SpillWorkspace? _ = null)
        {
            _readers = new BinaryReader[runFiles.Count];
            _heap = new PriorityQueue<(RowKey Key, int ReaderIndex), RowKey>(runFiles.Count, KeyWithRowComparer.Instance);
            try
            {
                for (int i = 0; i < runFiles.Count; i++)
                {
                    var fs = new FileStream(runFiles[i], FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 16384);
                    var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
                    _readers[i] = reader;
                    if (TryReadKey(reader, out RowKey first))
                    {
                        _heap.Enqueue((first, i), first);
                    }
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public bool TryMoveNext(out RowKey key)
        {
            if (_inMemory is not null)
            {
                if (_index < _inMemory.Count)
                {
                    key = _inMemory[_index++];
                    return true;
                }
                key = default;
                return false;
            }
            if (_heap!.TryDequeue(out (RowKey Key, int ReaderIndex) top, out _))
            {
                if (TryReadKey(_readers![top.ReaderIndex], out RowKey next))
                {
                    _heap.Enqueue((next, top.ReaderIndex), next);
                }
                key = top.Key;
                return true;
            }
            key = default;
            return false;
        }

        private static bool TryReadKey(BinaryReader reader, out RowKey key)
        {
            Stream s = reader.BaseStream;
            if (s.Position >= s.Length)
            {
                key = default;
                return false;
            }
            ulong digest = reader.ReadUInt64();
            int row = reader.ReadInt32();
            int byteLen = reader.ReadInt32();
            byte[] bytes = reader.ReadBytes(byteLen);
            if (bytes.Length != byteLen)
            {
                throw new EndOfStreamException("Unexpected end of row spill run.");
            }
            key = new RowKey(digest, bytes, row);
            return true;
        }

        public void Dispose()
        {
            if (_readers is null)
            {
                return;
            }
            foreach (BinaryReader? reader in _readers)
            {
                try
                {
                    reader?.Dispose();
                }
                catch
                {
                }
            }
        }
    }

    private sealed class KeyWithRowComparer : IComparer<RowKey>
    {
        public static KeyWithRowComparer Instance { get; } = new();

        public int Compare(RowKey x, RowKey y) => CompareKeysWithRow(x, y);
    }

    /// <summary>The one tuple comparator used for sorting, grouping and merging: digest first, then the complete bytes.</summary>
    private static int CompareKeys(RowKey x, RowKey y)
    {
        int c = x.Digest.CompareTo(y.Digest);
        return c != 0 ? c : x.Bytes.AsSpan().SequenceCompareTo(y.Bytes);
    }

    private static int CompareKeysWithRow(RowKey x, RowKey y)
    {
        int c = CompareKeys(x, y);
        return c != 0 ? c : x.Row.CompareTo(y.Row);
    }

    /// <summary>One self-delimiting canonical encoding of a pure-value row: field count, then each value's tag and length-prefixed fields.</summary>
    public static byte[] EncodeExactRow(IReadOnlyList<CapturedValue> row)
    {
        using var stream = new MemoryStream();
        Int(stream, row.Count);
        foreach (CapturedValue v in row)
        {
            Value(stream, v);
        }
        return stream.ToArray();
    }

    private static void Value(MemoryStream s, CapturedValue v)
    {
        Int(s, v.Vt);
        Text(s, v.Integer);
        Text(s, v.Bits);
        Text(s, v.Bytes);
        Int(s, v.ByteLength ?? -1);
        if (v.Decimal is { } d)
        {
            Text(s, $"{d.Scale}/{d.Sign}/{d.Hi32}/{d.Lo64}");
        }
        else
        {
            Text(s, null);
        }
        if (v.Array is { } a)
        {
            Int(s, a.ElementVt);
            Int(s, a.Bounds.Count);
            foreach (ArrayBound b in a.Bounds)
            {
                Int(s, b.LowerBound);
                Int(s, b.Count);
            }
            Text(s, a.Bytes);
            Int(s, a.Elements?.Count ?? -1);
            foreach (CapturedValue e in a.Elements ?? [])
            {
                Value(s, e);
            }
        }
        else
        {
            Int(s, -1);
        }
    }

    private static void Int(MemoryStream s, long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, value);
        s.Write(b);
    }

    private static void Text(MemoryStream s, string? text)
    {
        if (text is null)
        {
            Int(s, -1);
            return;
        }
        // UTF-16LE code units exactly without surrogate replacement, matching NativeImageComparison.EncodeCanonicalRow (II-15 §§5, 13).
        int byteLength = checked(text.Length * 2);
        Int(s, byteLength);
        if (text.Length == 0)
        {
            return;
        }
        if (BitConverter.IsLittleEndian)
        {
            s.Write(MemoryMarshal.AsBytes(text.AsSpan()));
            return;
        }
        Span<byte> unit = stackalloc byte[2];
        foreach (char ch in text)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(unit, ch);
            s.Write(unit);
        }
    }

    private static ComparisonRecord Record(string caseId, string oracle, string candidate, ComparisonRule rule, List<Difference> differences, bool truncated, IReadOnlyList<string> notes) => new()
    {
        CaseId = caseId,
        OracleCapture = oracle,
        CandidateCapture = candidate,
        Rule = rule.Key,
        Status = differences.Count == 0 ? ComparisonStatus.Matched : ComparisonStatus.Mismatched,
        FirstDifference = differences.Count > 0 ? differences[0] : null,
        Differences = differences,
        DifferencesTruncated = truncated,
        Notes = notes,
    };
}