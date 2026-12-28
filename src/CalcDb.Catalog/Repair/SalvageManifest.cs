using System.Text.Json;
using System.Text.Json.Serialization;
using CalcDb.Format;

namespace CalcDb.Catalog.Repair;

/// <summary>
/// Terminal outcome of a conservative repair/salvage operation (II-14 §25, T-PLAT-49, T-PLAT-50).
/// </summary>
public enum RepairStatus
{
    CleanNoRepairNeeded,
    SalvagedWithManifest,
    AccessOrTransportFailure,
    UnrecoverableFormat,
    UnsupportedCapability,
}

/// <summary>
/// Salvage disposition for an individual audited object, page, or fragment (II-14 §25).
/// </summary>
public enum SalvageOutcomeKind
{
    VerifiedRetained,
    EvidencedLoss,
    Uncertain,
}

/// <summary>
/// Structural defect class from Figure F-175 (II-14 §25, T-PLAT-49).
/// </summary>
public enum DamageClass
{
    DamagedIndexWithVerifiedRows,
    TruncatedLongValueChain,
    DuplicatePageOwnership,
    BrokenCatalogLink,
    AllocationMismatch,
    OpaqueFrontEndDamage,
    CorruptHeaderOrPageBounds,
}

/// <summary>
/// Non-corruption transport, file-access, or capacity-limit failure kind (T-PLAT-50, W-L4/bounded-repair, M-03).
/// </summary>
public enum AccessFailureKind
{
    None = 0,
    BusyOrLocked,
    AccessDenied,
    ExternalReplacement,
    InterruptedRead,
    IoFailure,
    CapacityExceeded,
}

/// <summary>
/// Bounded policy parameters controlling deterministic conservative salvage (II-14 §25, W-L4/bounded-repair, M-03).
/// </summary>
public sealed record RepairPolicy
{
    /// <summary>Default maximum addressable standard Jet 4 / ACCDB source file extent (2 GiB).</summary>
    public const long DefaultMaxSourceBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Maximum addressable Large-File Mode ACCDB source file extent (64 GiB; A-04 §6.4).</summary>
    public const long LargeFileMaxSourceBytes = (long)LargeFileMode.LargeFileMaxExtentBytes;

    /// <summary>Default maximum pages held in the bounded streaming salvage page cache (256 pages = 1 MiB).</summary>
    public const int DefaultMaxCachedPages = 256;

    public static RepairPolicy Default { get; } = new();

    /// <summary>
    /// Policy preset for streaming inspection/repair of <see cref="LargeFileState.LargeActive"/> ACCDB files up to
    /// 64 GiB (<c>16,777,216</c> pages; A-04 §6.4, <c>P6</c>, <c>T-LARGE-12</c>), skipping whole-file SHA-256 hashing
    /// so sparse multi-GB files audit in milliseconds without reading gigabytes of zero holes.
    /// </summary>
    public static RepairPolicy LargeFileDefault { get; } = new()
    {
        MaxSourceBytes = LargeFileMaxSourceBytes,
        ComputeSourceSha256 = false,
        MaxCachedPages = 1024,
    };

    public int MaxLvalChainPages { get; init; } = 4096;
    public int MaxBTreeDepth { get; init; } = 64;
    public long MaxTotalSalvageBytes { get; init; } = 64L * 1024 * 1024;
    public long MaxSourceBytes { get; init; } = DefaultMaxSourceBytes;
    public int MaxCachedPages { get; init; } = DefaultMaxCachedPages;
    public bool AllowIndexRebuildOnVerifiedRows { get; init; } = true;
    public bool PreserveOpaqueFrontEndBytes { get; init; } = true;
    public bool ComputeSourceSha256 { get; init; } = true;

    internal void Validate()
    {
        if (MaxLvalChainPages <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxLvalChainPages), "MaxLvalChainPages must be positive.");
        }
        if (MaxBTreeDepth <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxBTreeDepth), "MaxBTreeDepth must be positive.");
        }
        if (MaxTotalSalvageBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTotalSalvageBytes), "MaxTotalSalvageBytes must be positive.");
        }
        if (MaxSourceBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSourceBytes), "MaxSourceBytes must be positive.");
        }
        if (MaxCachedPages <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxCachedPages), "MaxCachedPages must be positive.");
        }
    }
}

/// <summary>
/// One machine-readable entry in a <see cref="SalvageManifest"/> describing source range, native identity,
/// defect evidence, recovery action, destination association, and any retained verified fragments (II-14 §25).
/// </summary>
public sealed record SalvageEntry(
    long StartOffset,
    long Length,
    IReadOnlyList<uint> PageNumbers,
    int? NativeObjectId,
    string? ObjectName,
    DamageClass DamageClass,
    SalvageOutcomeKind OutcomeKind,
    string RecoveryAction,
    string? DestinationAssociation,
    string DefectEvidence,
    byte[]? RetainedFragmentBytes = null)
{
    public static readonly IComparer<SalvageEntry> DeterministicComparer = new EntryComparer();

    private sealed class EntryComparer : IComparer<SalvageEntry>
    {
        public int Compare(SalvageEntry? x, SalvageEntry? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;

            int cmp = x.StartOffset.CompareTo(y.StartOffset);
            if (cmp != 0) return cmp;
            cmp = x.Length.CompareTo(y.Length);
            if (cmp != 0) return cmp;
            cmp = x.DamageClass.CompareTo(y.DamageClass);
            if (cmp != 0) return cmp;
            cmp = x.OutcomeKind.CompareTo(y.OutcomeKind);
            if (cmp != 0) return cmp;
            cmp = (x.NativeObjectId ?? int.MinValue).CompareTo(y.NativeObjectId ?? int.MinValue);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(x.ObjectName, y.ObjectName);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(x.RecoveryAction, y.RecoveryAction);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(x.DestinationAssociation, y.DestinationAssociation);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(x.DefectEvidence, y.DefectEvidence);
            if (cmp != 0) return cmp;
            cmp = ComparePages(x.PageNumbers, y.PageNumbers);
            if (cmp != 0) return cmp;
            return CompareBytes(x.RetainedFragmentBytes, y.RetainedFragmentBytes);
        }

        private static int ComparePages(IReadOnlyList<uint> a, IReadOnlyList<uint> b)
        {
            int min = Math.Min(a.Count, b.Count);
            for (int i = 0; i < min; i++)
            {
                int c = a[i].CompareTo(b[i]);
                if (c != 0) return c;
            }
            return a.Count.CompareTo(b.Count);
        }

        private static int CompareBytes(byte[]? a, byte[]? b)
        {
            if (a is null && b is null) return 0;
            if (a is null) return -1;
            if (b is null) return 1;
            return a.AsSpan().SequenceCompareTo(b);
        }
    }
}

/// <summary>
/// External machine-readable salvage manifest emitted alongside a separate-destination repair (II-14 §25).
/// Never serves as a replacement database catalog and never labels a damaged/suppressed salvage as lossless.
/// </summary>
public sealed record SalvageManifest
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() },
    };

    public required FileFormat? Format { get; init; }
    public required long SourceLength { get; init; }
    public required string SourceSha256 { get; init; }
    public required RepairStatus Status { get; init; }
    public required bool IsLossless { get; init; }
    public required AccessFailureKind AccessFailureKind { get; init; }
    public string? AccessFailureDetail { get; init; }
    public required IReadOnlyList<SalvageEntry> Entries { get; init; }
    public required int VerifiedRetainedCount { get; init; }
    public required int EvidencedLossCount { get; init; }
    public required int UncertainCount { get; init; }
    public required int RebuiltIndexCount { get; init; }
    public required int SuppressedObjectCount { get; init; }
    public string? NotModelledTag { get; init; }
    public string? CapabilityRefusalDetail { get; init; }

    /// <summary>Serialize this manifest deterministically to JSON.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    internal static SalvageManifest Create(
        FileFormat? format,
        long sourceLength,
        string sourceSha256,
        RepairStatus status,
        bool isLossless,
        AccessFailureKind accessFailureKind,
        string? accessFailureDetail,
        IEnumerable<SalvageEntry> entries,
        int rebuiltIndexCount,
        int suppressedObjectCount,
        string? notModelledTag = null,
        string? capabilityRefusalDetail = null)
    {
        SalvageEntry[] sorted =
        [
            .. entries
                .Select(static e => e with
                {
                    PageNumbers = [.. e.PageNumbers.Distinct().Order()],
                    RetainedFragmentBytes = e.RetainedFragmentBytes?.ToArray(),
                })
                .Order(SalvageEntry.DeterministicComparer),
        ];

        int verified = 0;
        int loss = 0;
        int uncertain = 0;
        foreach (SalvageEntry entry in sorted)
        {
            switch (entry.OutcomeKind)
            {
                case SalvageOutcomeKind.VerifiedRetained:
                    verified++;
                    break;
                case SalvageOutcomeKind.EvidencedLoss:
                    loss++;
                    break;
                case SalvageOutcomeKind.Uncertain:
                    uncertain++;
                    break;
            }
        }

        return new SalvageManifest
        {
            Format = format,
            SourceLength = sourceLength,
            SourceSha256 = sourceSha256,
            Status = status,
            IsLossless = isLossless,
            AccessFailureKind = accessFailureKind,
            AccessFailureDetail = accessFailureDetail,
            Entries = sorted,
            VerifiedRetainedCount = verified,
            EvidencedLossCount = loss,
            UncertainCount = uncertain,
            RebuiltIndexCount = rebuiltIndexCount,
            SuppressedObjectCount = suppressedObjectCount,
            NotModelledTag = notModelledTag,
            CapabilityRefusalDetail = capabilityRefusalDetail,
        };
    }
}
