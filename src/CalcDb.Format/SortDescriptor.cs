using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

[assembly: InternalsVisibleTo("CalcDb.Format.Tests")]

namespace CalcDb.Format;

/// <summary>
/// A Text or Memo column's raw sort descriptor, as the column block stores it (II-05 §4: the two-byte identifier, the
/// uninterpreted byte at +2 and the signed version byte at +3). Preserved whole: the byte at +2 is kept, not read, and
/// identifier zero is not replaced by a file default (the pinned reference's fallback is not adopted).
/// </summary>
public readonly record struct TextSortOrder(ushort Identifier, byte Reserved, sbyte Version)
{
    /// <summary>The General-family identifier (1033, 0x0409); the version byte selects the family (II-05 §4 table).</summary>
    public const ushort GeneralIdentifier = 1033;

    public static TextSortOrder Read(ReadOnlySpan<byte> columnBlock, ColumnBlockRules c) =>
        Read(columnBlock, c.SortIdentifier, c.SortReserved, c.SortVersion);

    /// <summary>The database sort descriptor of a decoded page 0, the same shape (II-03 §1.2, R-FMT-1 FMT1-COLLATING).</summary>
    public static TextSortOrder Read(ReadOnlySpan<byte> decodedHeader, HeaderRules h) =>
        Read(decodedHeader, h.SortIdentifier, h.SortReserved, h.SortVersion);

    private static TextSortOrder Read(ReadOnlySpan<byte> bytes, FieldRule identifier, FieldRule reserved, FieldRule version) =>
        new((ushort)identifier.Read(bytes), (byte)reserved.Read(bytes), unchecked((sbyte)(byte)version.Read(bytes)));

    public override string ToString() => $"{Identifier}/{Version}";
}

/// <summary>The initial Text-key inventory (PRD-05, D-SORT-1): General, General – Legacy and General 97.</summary>
public enum TextSortFamily
{
    General,
    GeneralLegacy,
    General97,
}

/// <summary>One input file of a sort descriptor: its A-01 source ID, upstream path, exact size and SHA-256.</summary>
public sealed record SortSourceIdentity(string SourceId, string UpstreamPath, int Length, string Sha256);

/// <summary>
/// The record class of one code unit in a General-family table (II-05 §5 resource grammar): S primary, I primary plus
/// secondary, U positional unprintable, P secondary modifier, Z primary with optional secondary and a later flag, G a
/// General 97 significant character, X no weight. General's computed surrogate weights compile to I records.
/// </summary>
public enum TextRecordClass : byte
{
    Ignored,
    Simple,
    International,
    Unprintable,
    UnprintableModifier,
    InternationalFlagged,
    Significant,
}

/// <summary>One compiled code-unit record: its class and its slices of the descriptor's payload pool.</summary>
internal readonly record struct TextRecord
{
    public readonly int InlineStart;
    public readonly int ExtraStart;
    public readonly int UnprintableStart;
    public readonly TextRecordClass Class;
    public readonly byte InlineLength;
    public readonly byte ExtraLength;
    public readonly byte UnprintableLength;
    public readonly byte Modifier;
    public readonly byte Flag;

    public TextRecord(
        TextRecordClass recordClass,
        int inlineStart, byte inlineLength,
        int extraStart, byte extraLength,
        int unprintableStart, byte unprintableLength,
        byte modifier, byte flag)
    {
        InlineStart = inlineStart;
        ExtraStart = extraStart;
        UnprintableStart = unprintableStart;
        Class = recordClass;
        InlineLength = inlineLength;
        ExtraLength = extraLength;
        UnprintableLength = unprintableLength;
        Modifier = modifier;
        Flag = flag;
    }

    public bool Equals(TextRecord other) =>
        InlineStart == other.InlineStart
        && ExtraStart == other.ExtraStart
        && UnprintableStart == other.UnprintableStart
        && Class == other.Class
        && InlineLength == other.InlineLength
        && ExtraLength == other.ExtraLength
        && UnprintableLength == other.UnprintableLength
        && Modifier == other.Modifier
        && Flag == other.Flag;

    public override int GetHashCode() =>
        HashCode.Combine(Class, InlineStart, InlineLength, ExtraStart, ExtraLength, UnprintableStart, UnprintableLength, (Modifier << 8) | Flag);
}

/// <summary>
/// The immutable data of one Text sort order (II-05 §13.1, II-16 §16 W-04/weight-tables-per-sort-order): a direct
/// directory over all 65,536 UTF-16 code units into deduplicated records, a payload pool, the identities of the inputs
/// it was compiled from and the SHA-256 of the compiled form (its own identity, never passed off as an input's). Both
/// acquisition routes (the exact Jackcess resources, or a natively derived table) produce this one type; the key codec
/// (<see cref="IndexKeys"/>) consumes it and nothing else. This build has the exact-resource route (PRD-05).
/// </summary>
public sealed class SortDescriptor
{
    private readonly ushort[] _directory;
    private readonly TextRecord[] _records;
    private readonly byte[] _payload;
    private string? _contentHash;

    internal SortDescriptor(TextSortFamily family, IReadOnlyList<SortSourceIdentity> inputs, ushort[] directory, TextRecord[] records, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(payload);
        if (directory.Length != 0x10000)
        {
            throw new ArgumentOutOfRangeException(nameof(directory), directory.Length, "Sort descriptor directory must have 65,536 entries.");
        }
        ArgumentOutOfRangeException.ThrowIfGreaterThan(records.Length, ushort.MaxValue, nameof(records));
        Family = family;
        Inputs = inputs;
        _directory = directory;
        _records = records;
        _payload = payload;
        int maxInline = 0, maxExtra = 1, maxUnprintable = 0;
        foreach (TextRecord r in records)
        {
            maxInline = Math.Max(maxInline, r.InlineLength);
            maxExtra = Math.Max(maxExtra, r.ExtraLength);
            maxUnprintable = Math.Max(maxUnprintable, r.UnprintableLength);
        }
        MaxInlineBytes = maxInline;
        MaxExtraBytes = maxExtra;
        MaxUnprintableBytes = maxUnprintable;
    }

    public TextSortFamily Family { get; }

    /// <summary>The exact inputs, by A-01 source ID, length and SHA-256 (verified before compilation).</summary>
    public IReadOnlyList<SortSourceIdentity> Inputs { get; }

    /// <summary>SHA-256 of the compiled directory, records and payload: the generated representation's own identity (computed lazily on first access).</summary>
    public string ContentHash => Volatile.Read(ref _contentHash) ?? ComputeContentHash();

    /// <summary>Distinct compiled records (the directory shares them between code units).</summary>
    public int RecordCount => _records.Length;

    /// <summary>Compact 16-bit code-unit directory (65,536 entries = 128 KB; W-04/weight-tables-per-sort-order, RQ-PERF-01/02, perf-sort-descriptor-compact).</summary>
    internal ReadOnlySpan<ushort> Directory => _directory;

    internal int MaxInlineBytes { get; }

    internal int MaxExtraBytes { get; }

    internal int MaxUnprintableBytes { get; }

    internal ref readonly TextRecord RecordOf(char c) => ref _records[_directory[c]];

    internal ReadOnlySpan<byte> Payload(int start, int length) => _payload.AsSpan(start, length);

    /// <summary>The record class of a code unit (for coverage checks, T-IDX-25: every one of the 65,536 units has one).</summary>
    public TextRecordClass ClassOf(char c) => RecordOf(c).Class;

    /// <summary>
    /// Number of positional offsets and secondary placeholders emitted for a <see cref="TextRecordClass.Simple"/> unit:
    /// General – Legacy writes one per primary letter in a Latin expansion (0x4A..0x78), whereas 2-byte punctuation/symbol
    /// weights (e.g. '_') write 1; General (1033/1) writes one per 2-byte primary weight in a multi-weight expansion
    /// (e.g. Æ 0E 02 0E 21 and Œ 0E 7C 0E 21 write 2 placeholders before é's 0E:
    /// <c>evidence/r-q90-ready-gate/sort-kana-and-general97-write-keys-accdb-mdb</c> <c>72f3b3a08e.a1</c> <c>p1-256</c>).
    /// </summary>
    public int SimplePlaceholderCount(char c) => SimplePlaceholderCount(in RecordOf(c));

    internal int SimplePlaceholderCount(in TextRecord r)
    {
        if (Family == TextSortFamily.GeneralLegacy && r.InlineLength >= 2)
        {
            ReadOnlySpan<byte> inline = Payload(r.InlineStart, r.InlineLength);
            if (inline[0] is >= 0x4A and <= 0x78 && inline[1] is >= 0x4A and <= 0x78)
            {
                return r.InlineLength;
            }
        }
        else if (Family == TextSortFamily.General && r.InlineLength >= 4 && (r.InlineLength & 1) == 0)
        {
            return r.InlineLength / 2;
        }
        return 1;
    }

    /// <summary>The most bytes one Text field's payload can take (the marker excluded), from this table's widest records.</summary>
    public int MaxPayloadBytes => TextKeys.MaxPayloadBytes(this);

    private string ComputeContentHash()
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Serialize(), hash);
        string computed = Convert.ToHexStringLower(hash);
        return Interlocked.CompareExchange(ref _contentHash, computed, null) ?? computed;
    }

    private byte[] Serialize()
    {
        const int RecordSerializedBytes = 18;
        int totalBytes = checked(sizeof(int)
            + (_directory.Length * sizeof(int))
            + (_records.Length * RecordSerializedBytes)
            + _payload.Length);
        byte[] buffer = new byte[totalBytes];
        Span<byte> dst = buffer;
        int offset = 0;

        BinaryPrimitives.WriteInt32LittleEndian(dst[offset..], (int)Family);
        offset += sizeof(int);

        foreach (ushort d in _directory)
        {
            BinaryPrimitives.WriteInt32LittleEndian(dst[offset..], d);
            offset += sizeof(int);
        }

        foreach (TextRecord r in _records)
        {
            dst[offset++] = (byte)r.Class;
            BinaryPrimitives.WriteInt32LittleEndian(dst[offset..], r.InlineStart);
            offset += sizeof(int);
            dst[offset++] = r.InlineLength;
            BinaryPrimitives.WriteInt32LittleEndian(dst[offset..], r.ExtraStart);
            offset += sizeof(int);
            dst[offset++] = r.ExtraLength;
            BinaryPrimitives.WriteInt32LittleEndian(dst[offset..], r.UnprintableStart);
            offset += sizeof(int);
            dst[offset++] = r.UnprintableLength;
            dst[offset++] = r.Modifier;
            dst[offset++] = r.Flag;
        }

        _payload.CopyTo(dst[offset..]);
        return buffer;
    }
}

/// <summary>Why a Text column has no key codec (II-05 §4: NotModelled.SortOrder is the declared scope boundary).</summary>
public enum SortOrderRefusal
{
    None,

    /// <summary>A descriptor outside the initial General-family inventory: NotModelled.SortOrder (T-IDX-06, T-CAT-05).</summary>
    NotModelled,
}

/// <summary>
/// The sort descriptors of the initial inventory, compiled on first use from the exact pinned Jackcess resources
/// (PRD-05; A-01 S-JACK-RES-GEN, -GEN-EXT, -GENLEG, -GENLEG-EXT, -GEN97, -GEN97-MAP at commit
/// be0a2139b087a227d14cafd4ea231306a5a3a862, embedded from third_party/jackcess; docs/work/licence-ledger.md). Every
/// input's length and SHA-256 is checked against A-01 before it is parsed: a mismatch stops compilation.
/// </summary>
public static class SortDescriptors
{
    private const string Pin = "be0a2139b087a227d14cafd4ea231306a5a3a862";
    private const string ResourceDir = "src/main/resources/com/healthmarketscience/jackcess/";

    internal static readonly SortSourceIdentity GenBase = new("S-JACK-RES-GEN", ResourceDir + "index_codes_gen.txt", 1512, "a0554f81d328732d3d6fcac5d44476130efeaccb96bdc1eda30590dd71ecb8b5");
    internal static readonly SortSourceIdentity GenExt = new("S-JACK-RES-GEN-EXT", ResourceDir + "index_codes_ext_gen.txt", 495523, "0f54f68c0592ba5066d505cb3b6782e64edb344da6a0a24959277dea9a478c28");
    internal static readonly SortSourceIdentity LegBase = new("S-JACK-RES-GENLEG", ResourceDir + "index_codes_genleg.txt", 1241, "acc97846553560c0b2cdde822c990cea2a2bea733ca071e850e180b9ce3cd9ee");
    internal static readonly SortSourceIdentity LegExt = new("S-JACK-RES-GENLEG-EXT", ResourceDir + "index_codes_ext_genleg.txt", 305459, "d60378601aebc22f579b8c5dd35a4c0d3e77c371275372f25511d73fe3e92ae7");
    internal static readonly SortSourceIdentity G97Base = new("S-JACK-RES-GEN97", ResourceDir + "index_codes_gen_97.txt", 1200, "ad74d251bd8cf441976446e50d84bc7366c28e0ba2c970ada1b52904d816bad9");
    internal static readonly SortSourceIdentity G97Map = new("S-JACK-RES-GEN97-MAP", ResourceDir + "index_mappings_ext_gen_97.txt", 233, "60cb99d942c69c778bc4f2162af54168b6b3d631db502bce5d4b3a318883935c");

    private static readonly Lazy<SortDescriptor> GeneralTable = new(() => LoadGeneralFamily(TextSortFamily.General, GenBase, GenExt));
    private static readonly Lazy<SortDescriptor> LegacyTable = new(() => LoadGeneralFamily(TextSortFamily.GeneralLegacy, LegBase, LegExt));
    private static readonly Lazy<SortDescriptor> General97Table = new(() => LoadGeneral97(G97Base, G97Map));

    /// <summary>The commit every input is pinned to.</summary>
    public static string SourceCommit => Pin;

    public static SortDescriptor General => GeneralTable.Value;

    public static SortDescriptor GeneralLegacy => LegacyTable.Value;

    public static SortDescriptor General97 => General97Table.Value;

    public static SortDescriptor Of(TextSortFamily family) => family switch
    {
        TextSortFamily.General => General,
        TextSortFamily.GeneralLegacy => GeneralLegacy,
        _ => General97,
    };

    /// <summary>
    /// The family a raw descriptor selects (II-05 §4 table: 1033 with version 1 General, 0 General – Legacy, −1 General
    /// 97), or null with the refusal for every other descriptor, identifier zero and unexplained versions included: a
    /// further order is added when a real file needs it, never by a generic fallback (D-SORT-1).
    /// </summary>
    public static TextSortFamily? Family(TextSortOrder order, out SortOrderRefusal refusal)
    {
        refusal = SortOrderRefusal.None;
        if (order.Identifier == TextSortOrder.GeneralIdentifier)
        {
            switch (order.Version)
            {
                case 1:
                    return TextSortFamily.General;
                case 0:
                    return TextSortFamily.GeneralLegacy;
                case -1:
                    return TextSortFamily.General97;
            }
        }
        refusal = SortOrderRefusal.NotModelled;
        return null;
    }

    /// <summary>The compiled descriptor a raw descriptor selects, or null with the refusal.</summary>
    public static SortDescriptor? For(TextSortOrder order, out SortOrderRefusal refusal) =>
        Family(order, out refusal) is { } family ? Of(family) : null;

    internal static byte[] LoadResourceBytes(SortSourceIdentity identity)
    {
        byte[] rented = LoadRented(identity, out int length);
        try
        {
            return rented.AsSpan(0, length).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static SortDescriptor LoadGeneralFamily(TextSortFamily family, SortSourceIdentity baseId, SortSourceIdentity extId)
    {
        byte[] baseBuffer = LoadRented(baseId, out int baseLength);
        try
        {
            byte[] extBuffer = LoadRented(extId, out int extLength);
            try
            {
                return SortTableCompiler.CompileGeneralFamily(
                    family,
                    baseBuffer.AsSpan(0, baseLength),
                    extBuffer.AsSpan(0, extLength),
                    [baseId, extId]);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(extBuffer);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(baseBuffer);
        }
    }

    private static SortDescriptor LoadGeneral97(SortSourceIdentity baseId, SortSourceIdentity mapId)
    {
        byte[] baseBuffer = LoadRented(baseId, out int baseLength);
        try
        {
            byte[] mapBuffer = LoadRented(mapId, out int mapLength);
            try
            {
                return SortTableCompiler.CompileGeneral97(
                    baseBuffer.AsSpan(0, baseLength),
                    mapBuffer.AsSpan(0, mapLength),
                    [baseId, mapId]);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(mapBuffer);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(baseBuffer);
        }
    }

    private static byte[] LoadRented(SortSourceIdentity identity, out int length)
    {
        string name = "jackcess/" + Path.GetFileName(identity.UpstreamPath);
        using Stream stream = typeof(SortDescriptors).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"{identity.SourceId}: embedded resource {name} is missing");

        byte[] rented;
        if (stream.CanSeek)
        {
            length = checked((int)stream.Length);
            rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                stream.ReadExactly(rented.AsSpan(0, length));
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rented);
                throw;
            }
        }
        else
        {
            using var copy = new MemoryStream(identity.Length);
            stream.CopyTo(copy);
            length = checked((int)copy.Length);
            rented = ArrayPool<byte>.Shared.Rent(length);
            copy.GetBuffer().AsSpan(0, length).CopyTo(rented);
        }

        try
        {
            VerifyPinnedResource(identity, name, rented.AsSpan(0, length));
            return rented;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
            throw;
        }
    }

    private static void VerifyPinnedResource(SortSourceIdentity identity, string name, ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, hash);
        Span<char> hex = stackalloc char[SHA256.HashSizeInBytes * 2];
        Convert.TryToHexStringLower(hash, hex, out _);
        if (bytes.Length != identity.Length || !hex.SequenceEqual(identity.Sha256.AsSpan()))
        {
            throw new InvalidDataException(
                $"{identity.SourceId}: {name} is {bytes.Length} bytes with SHA-256 {new string(hex)}, not the pinned {identity.Length} bytes {identity.Sha256}");
        }
    }
}
