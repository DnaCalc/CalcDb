namespace CalcDb.Format;

/// <summary>
/// On-disk constants and version-seal helpers for CalcDb Large-File Mode (Book v1.2 Extension Addendum A-04,
/// <c>W-13/large-file-core</c>, <c>RQ-LARGE-01</c>–<c>RQ-LARGE-06</c>, <c>D-LARGE-1</c>–<c>D-LARGE-6</c>,
/// <c>R-LARGE-1</c> sealed records in <c>evidence/r-large-1/</c> and <c>evidence/r-large-1-supplement/</c>).
/// </summary>
public static class LargeFileMode
{
    /// <summary>
    /// Exact Microsoft ACE 16 standard `.accdb` / `.mdb` page ceiling: <c>524,287</c> pages (<c>0x0007_FFFF</c>,
    /// <c>2,147,479,552</c> bytes = <c>2 GiB - 4 KiB</c>; max valid 0-based page <c>524,286</c>; Block 16 bit 511
    /// stays <c>1</c>/unallocatable in standard mode). Qualified by <c>evidence/r-large-1/lfm-limit-exact-wall-accdb</c>
    /// (<c>700870f244.a1</c>) and <c>evidence/r-large-1-supplement/lfm-limit-exact-wall-ado-accdb</c> (<c>44fe202108.a1</c>).
    /// </summary>
    public const uint StandardMaxPages = 524_287u;

    /// <summary>Highest valid 0-based page number in ACE standard mode (<c>524,286</c>, <c>0x0007_FFFE</c>).</summary>
    public const uint StandardMaxPageNumber = StandardMaxPages - 1u;

    /// <summary>Exact standard ACE maximum file extent in bytes (<c>524,287 * 4,096 = 2,147,479,552 = 0x7FFF_F000</c>).</summary>
    public const ulong StandardMaxExtentBytes = (ulong)StandardMaxPages * 4096UL;

    /// <summary>
    /// Hard structural 64 GiB ceiling of unmodified 4 KiB `.accdb` 24-bit <see cref="RowLocator"/> addressing:
    /// <c>16,777,216</c> pages (<c>2^24 = 0x0100_0000</c> pages = <c>68,719,476,736</c> bytes = <c>64 GiB</c>;
    /// max valid 0-based page <c>16,777,215 = 0x00FF_FFFF</c>; A-04 §§1.1, 1.2, 4.1, 6.1, <c>D-LARGE-1</c>).
    /// </summary>
    public const uint LargeFileMaxPages = 16_777_216u;

    /// <summary>Highest valid 0-based page number addressable by a 24-bit <see cref="RowLocator"/> (<c>16,777,215 = 0x00FF_FFFF</c>).</summary>
    public const uint LargeFileMaxPageNumber = LargeFileMaxPages - 1u;

    /// <summary>Exact Large-File Mode maximum file extent in bytes (<c>16,777,216 * 4,096 = 68,719,476,736</c> = 64 GiB).</summary>
    public const ulong LargeFileMaxExtentBytes = (ulong)LargeFileMaxPages * 4096UL;

    /// <summary>
    /// Standard ACE 69-byte <c>Type 0x01</c> reference usage-map pointer count (<c>17</c> pointers covering blocks
    /// <c>0..16</c>, i.e. <c>556,512</c> pages; qualified by <c>evidence/r-large-1/lfm-limit-exact-wall-accdb</c>
    /// <c>700870f244.a1</c> <c>LFM-PAGE1</c>).
    /// </summary>
    public const int StandardMaxReferenceMapPointers = 17;

    /// <summary>
    /// Maximum <c>Type 0x01</c> reference usage-map pointer count needed to span the full 64 GiB (<c>16,777,216</c>-page)
    /// address space (<c>513</c> pointers = <c>1 + 513 * 4 = 2,053</c> bytes, covering <c>513 * 32,736 = 16,793,568</c>
    /// pages; A-04 §§4.1, 6.1).
    /// </summary>
    public const int MaxReferenceMapPointers = 513;

    /// <summary>
    /// Number of valid page bits in the final global bitmap block (Block <c>512</c>, covering pages
    /// <c>16,760,832..16,777,215</c>). Tail bits <c>16,384..32,735</c> of Block <c>512</c> MUST be cleared (<c>0</c>,
    /// unallocatable) so page <c>16,777,216</c> (<c>0x0100_0000</c>) can never be handed out (A-04 §§4.1, 6.1, 6.3).
    /// </summary>
    public const int LastBlockValidBits = 16_384;

    /// <summary>
    /// Unconditional Page 0 offset 20 (<c>Version</c>) high-bit safety seal written on <see cref="LargeFileState.LargeActive"/>
    /// ACCDB files (<c>0x82</c>/<c>0x83</c>/<c>0x85</c>/<c>0x86</c>), causing live Microsoft ACE 16 to reject the file
    /// immediately with <c>0</c> bytes written (DAO <c>3956</c> plaintext / DAO <c>3343</c> Agile-encrypted;
    /// <c>D-LARGE-3</c>, <c>evidence/r-large-1/lfm-seal-accdb</c> <c>c7628215cf.a1</c>,
    /// <c>evidence/r-large-1/lfm-over2g-accdb</c> <c>518433409a.a1</c>,
    /// <c>evidence/r-large-1-supplement/lfm-seal-modes-and-agile-accdb</c> <c>ce2468be0e.a1</c>).
    /// </summary>
    public const byte LargeSealBit = 0x80;

    /// <summary>
    /// Persisted <c>MSysDb.LvProp</c> <c>dbBoolean</c> (<c>NativeTypes.Boolean = 1</c>) opt-in property name
    /// (15 UTF-16 chars, exact 63-byte inline MR2 blob on Page 17, keeping an empty <see cref="LargeFileState.LargeCapable"/>
    /// ACCDB at 42 pages; <c>D-LARGE-2</c>, Book v1.3 <c>RC-65</c>; 15-char 63-byte inline MR2 layout verified by
    /// <c>evidence/r-large-1/lfm-prop-accdb</c> <c>b1675b0488.a1</c>).
    /// </summary>
    public const string LargeFilePropertyName = "CalcDbLargeFile";

    /// <summary>
    /// Maximum live rows per individual table (<c>2,147,483,647 = int.MaxValue</c>) so signed 32-bit COM/DAO/ADO APIs
    /// (<c>RecordCount</c>, <c>AbsolutePosition</c>, <c>DistinctCount</c>, <c>AutoNumber</c>) stay consistent across 64 GiB
    /// (A-04 §1.2, <c>D-LARGE-6</c>).
    /// </summary>
    public const int MaxRowsPerTable = int.MaxValue;

    /// <summary>
    /// Upgrade a Page 0 offset 20 version byte to at least <paramref name="minBaseVersion"/> while unconditionally
    /// preserving bit <see cref="LargeSealBit"/> (<c>0x80</c>) and never downgrading a newer base format
    /// (<c>Ace2016 = 0x05</c>, <c>Ace2019 = 0x06</c>) to an older one (A-04 §§2.3, 6.1, <c>D-LARGE-3</c>,
    /// <c>evidence/r-large-1/lfm-encrypt-ver-accdb</c> <c>cdb10b69b3.a1</c>).
    /// </summary>
    public static byte UpgradePreservingSeal(byte currentRawVersion, byte minBaseVersion)
    {
        byte seal = (byte)(currentRawVersion & LargeSealBit);
        byte currentBase = (byte)(currentRawVersion & 0x7F);
        byte targetBase = (byte)(minBaseVersion & 0x7F);
        return (byte)(seal | Math.Max(currentBase, targetBase));
    }
}

/// <summary>
/// Large-File Mode lifecycle and admission state of a database file (A-04 §2.1, <c>D-LARGE-2</c>, <c>D-LARGE-3</c>,
/// plus <c>Astra C1</c> separation of unsealed oversized physical detection from ordinary shared admission).
/// </summary>
public enum LargeFileState : byte
{
    /// <summary>
    /// Standard ACE-compatible file without Large-File Mode opt-in and within ACE's <c>524,287</c>-page ceiling
    /// (<c>2,147,479,552</c> bytes).
    /// </summary>
    Standard = 0,

    /// <summary>
    /// Opted-in ACCDB (<c>MSysDb.LvProp("CalcDbLargeFile") = True</c>) currently within ACE's <c>524,287</c>-page
    /// ceiling with an unmodified Page 0 (<c>0x80</c> clear). Fully ACE-readable, ACE-writable, and ACE-compactable.
    /// </summary>
    LargeCapable = 1,

    /// <summary>
    /// ACCDB carrying the unconditional Page 0 <c>0x80</c> safety seal (<c>0x82</c>/<c>0x83</c>/<c>0x85</c>/<c>0x86</c>),
    /// admitted up to <c>16,777,216</c> pages (<c>64 GiB</c>). Rejected immediately by Microsoft ACE with 0 bytes written.
    /// </summary>
    LargeActive = 2,

    /// <summary>
    /// Hazard state (<c>Astra C1</c>, <c>evidence/r-large-1/lfm-over2g-accdb</c> <c>518433409a.a1</c>): physical file
    /// extent exceeds <c>524,287</c> pages (<c>2,147,479,552</c> bytes) while Page 0 bit <c>0x80</c> is clear.
    /// NEVER admitted as ordinary <see cref="LargeActive"/> for shared read-write mutation; permits only read-only
    /// inspection or (for ACCDB) explicit exclusive validation and sealing/salvage.
    /// </summary>
    UnsealedOversizedRecovery = 3,
}

/// <summary>
/// Admission policy evaluation result for a database header and physical extent (<c>D-LARGE-1</c>–<c>D-LARGE-3</c>,
/// <c>Astra C1</c>).
/// </summary>
public sealed record LargeFileAdmissionDecision(
    LargeFileState State,
    FileProfile? Profile,
    ProfileRefusal ProfileRefusal,
    bool AllowsSharedReadWrite,
    bool AllowsReadOnlyInspection,
    bool AllowsExclusiveRecoveryAndSeal,
    ulong EffectiveMaxPages,
    bool MissingLargeFileProperty = false,
    string? FailureDetail = null)
{
    public bool IsProfileAdmitted => ProfileRefusal == ProfileRefusal.None && Profile is not null;
}

/// <summary>
/// Pure admission classifier separating physical detection from write admission (<c>A-04</c> §§2.1–2.3, <c>Astra C1</c>):
/// an unsealed file physically exceeding <see cref="LargeFileMode.StandardMaxPages"/> (<c>524,287</c> pages) is always
/// classified as <see cref="LargeFileState.UnsealedOversizedRecovery"/> and refused ordinary shared read-write admission.
/// </summary>
public static class LargeFileAdmissionPolicy
{
    /// <summary>
    /// Classify a file from its stored Page 0 bytes, physical extent in pages, and persisted
    /// <c>MSysDb.LvProp("CalcDbLargeFile")</c> boolean flag.
    /// </summary>
    public static LargeFileAdmissionDecision Evaluate(
        ReadOnlySpan<byte> page0,
        ulong extentPages,
        bool hasLargeFileProperty,
        FormatDescriptor? descriptor = null)
    {
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        ProfileRefusal refusal = ProfileSelector.Select(page0, out FileProfile? profile, d);
        if (refusal != ProfileRefusal.None || profile is null)
        {
            return new LargeFileAdmissionDecision(
                LargeFileState.Standard,
                null,
                refusal,
                AllowsSharedReadWrite: false,
                AllowsReadOnlyInspection: false,
                AllowsExclusiveRecoveryAndSeal: false,
                EffectiveMaxPages: 0,
                FailureDetail: $"Database header refused by profile selector ({refusal}).");
        }

        if (!profile.IsAce)
        {
            if (extentPages > LargeFileMode.StandardMaxPages)
            {
                return new LargeFileAdmissionDecision(
                    LargeFileState.UnsealedOversizedRecovery,
                    profile,
                    ProfileRefusal.None,
                    AllowsSharedReadWrite: false,
                    AllowsReadOnlyInspection: true,
                    AllowsExclusiveRecoveryAndSeal: false,
                    EffectiveMaxPages: LargeFileMode.StandardMaxPages,
                    FailureDetail: $"Jet 4 MDB extent of {extentPages} pages exceeds ACE's {LargeFileMode.StandardMaxPages}-page (2 GiB - 4 KiB) ceiling; Large-File Mode is ACCDB-only.");
            }

            return new LargeFileAdmissionDecision(
                LargeFileState.Standard,
                profile,
                ProfileRefusal.None,
                AllowsSharedReadWrite: true,
                AllowsReadOnlyInspection: true,
                AllowsExclusiveRecoveryAndSeal: false,
                EffectiveMaxPages: LargeFileMode.StandardMaxPages,
                FailureDetail: hasLargeFileProperty ? "Jet 4 MDB ignores CalcDbLargeFile opt-in (Large-File Mode is ACCDB-only)." : null);
        }

        if (extentPages > LargeFileMode.LargeFileMaxPages)
        {
            return new LargeFileAdmissionDecision(
                profile.IsLargeFileSealed ? LargeFileState.LargeActive : LargeFileState.UnsealedOversizedRecovery,
                profile,
                ProfileRefusal.None,
                AllowsSharedReadWrite: false,
                AllowsReadOnlyInspection: false,
                AllowsExclusiveRecoveryAndSeal: false,
                EffectiveMaxPages: LargeFileMode.LargeFileMaxPages,
                MissingLargeFileProperty: profile.IsLargeFileSealed && !hasLargeFileProperty,
                FailureDetail: $"ACCDB extent of {extentPages} pages exceeds the 64 GiB ({LargeFileMode.LargeFileMaxPages}-page) RowLocator ceiling.");
        }

        if (profile.IsLargeFileSealed)
        {
            return new LargeFileAdmissionDecision(
                LargeFileState.LargeActive,
                profile,
                ProfileRefusal.None,
                AllowsSharedReadWrite: true,
                AllowsReadOnlyInspection: true,
                AllowsExclusiveRecoveryAndSeal: true,
                EffectiveMaxPages: LargeFileMode.LargeFileMaxPages,
                MissingLargeFileProperty: !hasLargeFileProperty);
        }

        if (extentPages > LargeFileMode.StandardMaxPages)
        {
            // Astra C1 + R-LARGE-1/LFM-OVER2G (518433409a.a1): real ACE 16 opens and modifies unsealed > 2 GiB ACCDBs!
            // Never admit an unsealed oversized file as ordinary LargeActive for shared mutation.
            return new LargeFileAdmissionDecision(
                LargeFileState.UnsealedOversizedRecovery,
                profile,
                ProfileRefusal.None,
                AllowsSharedReadWrite: false,
                AllowsReadOnlyInspection: true,
                AllowsExclusiveRecoveryAndSeal: true,
                EffectiveMaxPages: LargeFileMode.LargeFileMaxPages,
                MissingLargeFileProperty: !hasLargeFileProperty,
                FailureDetail: $"ACCDB extent of {extentPages} pages exceeds {LargeFileMode.StandardMaxPages} pages without Page 0 0x80 safety seal (LFM-OVER2G hazard); ordinary shared write is refused until exclusively validated and sealed.");
        }

        if (hasLargeFileProperty)
        {
            return new LargeFileAdmissionDecision(
                LargeFileState.LargeCapable,
                profile,
                ProfileRefusal.None,
                AllowsSharedReadWrite: true,
                AllowsReadOnlyInspection: true,
                AllowsExclusiveRecoveryAndSeal: true,
                EffectiveMaxPages: LargeFileMode.StandardMaxPages);
        }

        return new LargeFileAdmissionDecision(
            LargeFileState.Standard,
            profile,
            ProfileRefusal.None,
            AllowsSharedReadWrite: true,
            AllowsReadOnlyInspection: true,
            AllowsExclusiveRecoveryAndSeal: false,
            EffectiveMaxPages: LargeFileMode.StandardMaxPages);
    }
}
