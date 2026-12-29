using System.Buffers.Binary;
using System.Text;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Foundation;

namespace CalcDb.Catalog;

/// <summary>Target Large-File Mode transition requested for <see cref="DatabaseCompactor.CompactFile"/> (A-04 §3.1, §6.4, <c>RQ-LARGE-04</c>).</summary>
public enum TargetLargeFileMode : byte
{
    /// <summary>Preserve source mode: Standard stays Standard; LargeCapable/LargeActive auto-downgrades to LargeCapable (seal cleared) when representable &lt;= 524,287 pages, else LargeActive.</summary>
    Preserve = 0,

    /// <summary>Opt in to Large-File Mode (writes 63-byte inline <c>CalcDbLargeFile = True</c>; LargeCapable if representable &lt;= 524,287 pages, else LargeActive).</summary>
    Enable = 1,

    /// <summary>Opt out to Standard non-large ACCDB (strips <c>CalcDbLargeFile</c> and clears Page 0 <c>0x80</c> seal; refuses cleanly if compacted output fails ACE representability predicates or exceeds 524,287 pages).</summary>
    Disable = 2,
}

/// <summary>
/// Parameters for <see cref="DatabaseCompactor.Compact"/> and <see cref="DatabaseCompactor.CompactFile"/>
/// (RB-CLEAN, RB-OPTIONS, RB-PUBLISH; A-04 §6.4 <c>RQ-LARGE-04</c>;
/// <c>evidence/r-q51-codecs-props-compact/compact-*</c>, <c>evidence/r-cplx-rebuild/compact-*</c>).
/// </summary>
public sealed record CompactRequest(
    FileFormat TargetFormat,
    TextSortOrder? TargetSortOrder = null,
    ushort? TargetCodePage = null,
    ulong CreationDateBits = 0,
    string? WorkingDirectory = null,
    string? SourcePassword = null,
    string? TargetPassword = null,
    bool ClearPassword = false,
    bool EncryptJet4 = false,
    bool DecryptJet4 = false,
    byte[]? Jet4EncodingKey = null,
    AgileEncryptionMaterial? AccdbEncryptionMaterial = null,
    bool ResolveRelativeLinks = true,
    TargetLargeFileMode TargetLargeFileMode = TargetLargeFileMode.Preserve,
    long? AvailableDestinationBytes = null,
    int? SortMemoryBudgetBytes = null);

/// <summary>Typed failure reason from <see cref="DatabaseCompactor.Compact"/> and <see cref="DatabaseCompactor.CompactFile"/>.</summary>
public enum CompactFailureKind
{
    None = 0,

    /// <summary>Input is shorter than a page, not a page multiple, or has an unrecognized file signature -> DAO 3343.</summary>
    UnrecognizedFormat,

    /// <summary>Input is encrypted or carries a non-empty database password -> DAO 3031.</summary>
    NotPlaintext,

    /// <summary>ACCDB uses attachments, multi-valued fields, or calculated fields and target is Jet 4 MDB -> DAO 3818.</summary>
    ComplexToJet4,

    /// <summary>Input catalog or table structure is malformed -> DAO 3343.</summary>
    Malformed,

    /// <summary>Target sort order or text content is outside the recorded locale set -> NotModelled.SortOrder.</summary>
    SortOrderNotModelled,

    /// <summary>Feature outside the recorded compact set -> NotModelled.</summary>
    NotModelled,

    /// <summary>Compacted live output exceeds target page ceiling (524,287 Standard or 16,777,216 LargeActive) or fails ACE down-conversion representability predicates -> DAO 3049.</summary>
    SizeLimitExceeded,

    /// <summary>Live-page disk-space preflight detected insufficient free space on the destination volume (A-04 §6.4, P7).</summary>
    InsufficientSpace,

    /// <summary>Conflicting or unsupported Large-File Mode option (e.g. Enable on Jet 4 MDB) -> DAO 3001.</summary>
    InvalidArgument,
}

/// <summary>Result of streaming <see cref="DatabaseCompactor.CompactFile"/> (A-04 §6.4, <c>RQ-LARGE-04</c>).</summary>
public sealed record CompactFileResult(
    bool Succeeded,
    ulong FinalPageCount = 0,
    LargeFileState ResultingState = LargeFileState.Standard,
    CompactFailureKind FailureKind = CompactFailureKind.None,
    string? NotModelledTag = null,
    string? Detail = null,
    long EstimatedLiveBytes = 0,
    int ExternalSortSpillRuns = 0)
{
    public static CompactFileResult Ok(
        ulong finalPageCount,
        LargeFileState resultingState,
        long estimatedLiveBytes,
        int externalSortSpillRuns) =>
        new(true, finalPageCount, resultingState, CompactFailureKind.None, null, null, estimatedLiveBytes, externalSortSpillRuns);

    public static CompactFileResult Fail(
        CompactFailureKind kind,
        string detail,
        string? notModelledTag = null,
        long estimatedLiveBytes = 0) =>
        new(false, 0, LargeFileState.Standard, kind, notModelledTag, detail, estimatedLiveBytes, 0);
}

/// <summary>Result of <see cref="DatabaseCompactor.Compact"/>.</summary>
public sealed record CompactResult(
    byte[]? Image,
    CompactFailureKind FailureKind = CompactFailureKind.None,
    string? NotModelledTag = null,
    string? Detail = null)
{
    public bool Succeeded => Image is not null && FailureKind == CompactFailureKind.None;

    public static CompactResult Ok(byte[] image) => new(image);

    public static CompactResult Fail(CompactFailureKind kind, string detail, string? notModelledTag = null) =>
        new(null, kind, notModelledTag, detail);
}

/// <summary>
/// Clean, byte-exact offline database compactor for ACCDB (ACE 2007, <see cref="FileFormat.Ace2007"/>) and
/// Jet 4 MDB (<see cref="FileFormat.Jet4"/>), covering same-format, cross-format (ACCDB&lt;-&gt;MDB), and
/// recorded <c>DstLocale</c> changes (<c>0x0409</c>, <c>0x040A</c>, <c>0x041D</c>, <c>0x0407</c>)
/// (RB-CLEAN, RB-OPTIONS, RB-PUBLISH; <c>evidence/r-q51-codecs-props-compact/compact-*</c>,
/// <c>evidence/r-cplx-rebuild/compact-*</c>, <c>evidence/r-def-cat-txn/rb-compact-*</c>,
/// <c>evidence/r-fix-cat-txn/compact-errors-table-singular</c>).
/// </summary>
public static partial class DatabaseCompactor
{
    private const long MaxLvalBudgetBytes = 64L * 1024 * 1024;

    private const int TablesContainerId = 0x0F000001;
    private const int DatabasesContainerId = 0x0F000002;
    private const int RelationshipsContainerId = 0x0F000003;
    private const int ContainersParentId = 0x0F000000;
    private const int MSysDbId = 0x10000000;

    private const short LinkedAccessTableType = 6;
    private const int ComplexColumnTypeCode = 0x12;

    // Exact 50-byte MR2 LvProp payload observed on MSysCompactError in MSysObjects page 17
    // (evidence/r-q51-codecs-props-compact/compact-mdb-to-accdb after-dst page 17 [0x082e..0x0860)):
    // defines boolean table property LogTable = True.
    private static readonly byte[] MSysCompactErrorLvProp =
    [
        0x4D, 0x52, 0x32, 0x00, 0x18, 0x00, 0x00, 0x00, 0x80, 0x00, 0x10, 0x00,
        0x4C, 0x00, 0x6F, 0x00, 0x67, 0x00, 0x54, 0x00, 0x61, 0x00, 0x62, 0x00, 0x6C, 0x00, 0x65, 0x00,
        0x16, 0x00, 0x00, 0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0A, 0x00, 0x00, 0x03,
        0x00, 0x00, 0x02, 0x00, 0x01, 0x00,
    ];

    private const int MdbToAccdbSecurityErrorCode = -3831;
    private const string MdbToAccdbSecurityErrorDescription =
        "The current file format no longer supports user-level security. The conversion or compaction process has removed any user-level permissions.";
    private const string MdbToAccdbSecurityErrorTable = "MSysACEs";

    // Fixed system table IDs (equal to their TableDef page numbers).
    internal static readonly HashSet<int> CoreSystemTableIds = [2, 3, 4, 5];
    internal static readonly HashSet<int> AccdbComplexSystemTableIds = [18, 23, 25, 27, 29, 31, 33, 35, 37, 39];

    private static readonly int[] AccdbComplexSystemTableIdOrder = [18, 23, 25, 27, 29, 31, 33, 35, 37, 39];

    /// <summary>Compact a database image in memory and return the compacted image bytes.</summary>
    public static CompactResult Compact(byte[] sourceBytes, CompactRequest request, FormatDescriptor? descriptor = null)
    {
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        if (sourceBytes.Length < d.PageSize || (sourceBytes.Length % d.PageSize) != 0)
        {
            return CompactResult.Fail(CompactFailureKind.UnrecognizedFormat, "source file is shorter than one page or not page-aligned");
        }
        using var memFile = new MemoryDatabaseFile(sourceBytes, d.PageSize);
        return CompactFromSource(memFile, memFile, (ulong)sourceBytes.Length, request, d);
    }

    /// <summary>
    /// Compact a database through a page-oriented <see cref="IPositionedFile"/> + <see cref="IPageSource"/> without
    /// requiring a whole-file contiguous <c>byte[]</c> allocation (W-L4/bounded-repair, M-03).
    /// </summary>
    internal static CompactResult CompactFromSource(
        IPositionedFile sourceFile,
        IPageSource pageSource,
        ulong sourceLength,
        CompactRequest request,
        FormatDescriptor? descriptor = null,
        int? maxCachePages = null)
    {
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        if (request.TargetFormat is not (FileFormat.Ace2007 or FileFormat.Jet4 or FileFormat.Ace2010))
        {
            return CompactResult.Fail(
                CompactFailureKind.NotModelled,
                $"CompactDatabase target format {request.TargetFormat} is not recorded",
                "NotModelled.CompactTargetFormat");
        }

        // 1. Validate source page 0 and detect unrecognized vs encrypted/password-protected files.
        if (sourceLength < (ulong)d.PageSize || (sourceLength % (ulong)d.PageSize) != 0)
        {
            return CompactResult.Fail(CompactFailureKind.UnrecognizedFormat, "source file is shorter than one page or not page-aligned");
        }
        byte[] srcPage0Buf = new byte[d.PageSize];
        PageLoad page0Load = pageSource.Load(new ImageId(new PageObject(sourceFile.Incarnation, 0, 0), 0), srcPage0Buf, CancellationToken.None);
        if (!page0Load.Succeeded)
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, page0Load.Failure ?? "failed to read source header page 0");
        }
        ReadOnlySpan<byte> srcPage0 = srcPage0Buf;
        if (ProfileSelector.Select(srcPage0, out FileProfile? srcProfile, d) != ProfileRefusal.None || srcProfile is null)
        {
            return CompactResult.Fail(CompactFailureKind.UnrecognizedFormat, "unrecognized database header");
        }
        bool srcIsAgileFlagged = srcProfile.Format == FileFormat.Ace2010 && srcPage0[d.Header.Version.Offset + 1] == 0x01;
        bool srcIsPlaintextAce2010 = srcProfile.Format == FileFormat.Ace2010 && !srcIsAgileFlagged;
        if (request.TargetFormat == FileFormat.Ace2010 && !srcIsAgileFlagged && !srcIsPlaintextAce2010)
        {
            return CompactResult.Fail(
                CompactFailureKind.NotModelled,
                $"CompactDatabase target format {request.TargetFormat} is not recorded",
                "NotModelled.CompactTargetFormat");
        }
        // evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb (b99afe390d.a1 call 59):
        // plaintext Ace2010 (03 00) with all calculated/complex columns dropped compacts cleanly to Ace2007 (128, 02 00);
        // evidence/r-q114-engine-edges/compact-multipage-tdef-and-calcmemo-accdb (3786ef449a.a1 call 50):
        // plaintext Ace2010 (03 00) with Calculated Memo column(s) compacts cleanly to plaintext Ace2010 (Options=0, 03 00).
        bool srcIsAce2010Allowed = srcProfile.Format == FileFormat.Ace2010
            && (request.TargetFormat is FileFormat.Jet4 or FileFormat.Ace2007 or FileFormat.Ace2010);
        if (srcProfile.Format is not (FileFormat.Ace2007 or FileFormat.Jet4) && !srcIsAce2010Allowed)
        {
            return CompactResult.Fail(
                CompactFailureKind.NotModelled,
                $"CompactDatabase source format {srcProfile.Format} is not recorded",
                "NotModelled.CompactSourceFormat");
        }

        if (request.TargetPassword is not null && !DatabaseProtection.IsValidNewPassword(request.TargetPassword))
        {
            return CompactResult.Fail(CompactFailureKind.NotPlaintext, "Not a valid password.");
        }

        if (!DatabaseProtection.TryAuthenticate(srcPage0, request.SourcePassword, out DatabaseProtectionInfo? srcProtection, out IFormatPageCipher srcCipher, out string? authFail, d))
        {
            return CompactResult.Fail(CompactFailureKind.NotPlaintext, authFail ?? "source database has a database password");
        }
        byte[] decodedSrcHeader = HeaderMask.Decode(srcPage0, d);

        DatabaseHeader srcHeader = DatabaseHeader.Decode(srcPage0, d);
        ushort srcCodePage = BinaryPrimitives.ReadUInt16LittleEndian(decodedSrcHeader.AsSpan(DatabaseHeaderEncoder.CodePageOffset));
        byte[] srcSidKeystream = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(decodedSrcHeader, srcSidKeystream);

        TextSortOrder targetSort = request.TargetSortOrder ?? srcHeader.SortOrder;
        ushort requestedCodePage = request.TargetCodePage
            ?? (request.TargetSortOrder is not null && NewDatabaseRequest.TryGetNativeCodePage(targetSort, out ushort nativeCp)
                ? nativeCp
                : (srcCodePage == 0 ? NewDatabaseRequest.WesternCodePage : srcCodePage));
        if (!NewDatabaseRequest.TryResolveCompactTargetCodePage(request.TargetFormat, targetSort, requestedCodePage, out ushort targetCodePage))
        {
            return CompactResult.Fail(
                CompactFailureKind.SortOrderNotModelled,
                $"CompactDatabase target sort order {targetSort} CP {requestedCodePage} on {request.TargetFormat} is not recorded",
                "NotModelled.SortOrder");
        }

        // 2. Open source page cache over the caller-supplied page source and read catalog.
        ulong srcPageCount = sourceLength / (ulong)d.PageSize;
        int defaultCap = Math.Max(64, (int)Math.Min(srcPageCount + 8, 4096UL));
        int cacheCapacity = maxCachePages is int cap && cap > 0
            ? Math.Max(16, Math.Min(cap, defaultCap))
            : defaultCap;
        var encryptedSrcFile = new EncryptedDatabaseFile(sourceFile, pageSource, d.PageSize, srcCipher);
        var cache = new PageCache(encryptedSrcFile, sourceFile.Incarnation, d.PageSize, cacheCapacity);

        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, d, srcPageCount, out CatalogFailure? catalogFail, readProperties: true);
        if (catalog is null)
        {
            return catalogFail?.Kind == CatalogFailureKind.NotPlaintext
                ? CompactResult.Fail(CompactFailureKind.NotPlaintext, catalogFail.Detail)
                : CompactResult.Fail(CompactFailureKind.Malformed, catalogFail?.Detail ?? "failed to open source catalog");
        }

        // 3. Read all source system tables (MSysObjects full rows, MSysACEs, MSysQueries, MSysRelationships, MSysComplexColumns).
        if (!TryReadSourceObjects(cache, d, catalog.ObjectTable, srcPageCount, srcSidKeystream, out List<SourceObjectRow>? srcObjects, out string? readFail))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, readFail!);
        }
        if (!TryReadTable(cache, d, 3, srcPageCount, out TableDefinition? srcAcesDef, out string? acesFail)
            || !TryReadSourceAces(cache, d, srcAcesDef!, srcPageCount, srcSidKeystream, out List<SourceAceRow>? srcAces, out acesFail))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, acesFail!);
        }
        if (!TryReadTable(cache, d, 4, srcPageCount, out TableDefinition? srcQueriesDef, out string? qFail)
            || !TryReadRawRows(cache, d, srcQueriesDef!, srcPageCount, out List<SourceRawRow>? srcQueries, out qFail))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, qFail!);
        }
        if (!TryReadTable(cache, d, 5, srcPageCount, out TableDefinition? srcRelsDef, out string? rFail)
            || !TryReadRawRows(cache, d, srcRelsDef!, srcPageCount, out List<SourceRawRow>? srcRels, out rFail))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, rFail!);
        }

        List<SourceRawRow> srcComplexCols = [];
        TableDefinition? srcComplexColsDef = null;
        bool srcIsAccdb = srcProfile.Format is FileFormat.Ace2007 or FileFormat.Ace2010;
        bool dstIsAccdb = request.TargetFormat == FileFormat.Ace2007 || (request.TargetFormat == FileFormat.Ace2010 && srcProfile.Format == FileFormat.Ace2010);
        bool isMdbToAccdb = !srcIsAccdb && dstIsAccdb;
        bool isAccdbToMdb = srcIsAccdb && !dstIsAccdb;

        if (srcIsAccdb && srcObjects!.Any(o => o.Id == 18 && o.Name == "MSysComplexColumns"))
        {
            if (!TryReadTable(cache, d, 18, srcPageCount, out srcComplexColsDef, out string? ccFail)
                || !TryReadRawRows(cache, d, srcComplexColsDef!, srcPageCount, out List<SourceRawRow>? ccRows, out ccFail))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, ccFail!);
            }
            srcComplexCols = ccRows!;
        }

        // 4. Identify user local tables (preserving source MSysObjects slot order) and read their TableDefs + live rows.
        var userTables = new List<SourceUserTable>();
        foreach (SourceObjectRow obj in srcObjects!)
        {
            if (obj.Type != d.Catalog.LocalTableType)
            {
                continue;
            }
            if (CoreSystemTableIds.Contains(obj.Id))
            {
                continue;
            }
            if (srcIsAccdb && AccdbComplexSystemTableIds.Contains(obj.Id) && obj.Name.StartsWith("MSysComplex", StringComparison.Ordinal))
            {
                continue;
            }
            if (!TryReadTable(cache, d, (uint)obj.Id, srcPageCount, out TableDefinition? tdef, out string? tdFail))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, $"table '{obj.Name}' (page {obj.Id}): {tdFail}");
            }
            if (tdef!.Segments.Count != 1)
            {
                // BUG-HRV-144; evidence/r-q84-ready-gate/compact-and-alter-multipage-tabledef-accdb (8615c973d3.a1),
                // evidence/r-q114-engine-edges/compact-multipage-tdef-and-calcmemo-accdb (3786ef449a.a1 WideT: 2 pages),
                // and evidence/r-ado-stream-record-adox/compact-3page-250col-tabledef-accdb (ca6689ca40.a1 Wide250:
                // 250 cols -> 248 live cols after 2 drops = 8,855 bytes = 3 pages, 42->51->50 -> 41->53->52):
                // >=2-page ACCDB ordinary user TableDefs (with or without dropped columns) compact into a chained
                // multi-page TableDef on ACCDB -> ACCDB. Jet 4 MDB, cross-format, and non-ordinary/backing tables
                // stay gated.
                bool admittedMultiPageAccdb = srcIsAccdb
                    && dstIsAccdb
                    && tdef.Segments.Count >= 2
                    && tdef.TableType == 0x4E
                    && !CatalogObjectClassifier.IsComplexBackingTableName(obj.Name);
                if (!admittedMultiPageAccdb)
                {
                    return CompactResult.Fail(
                        CompactFailureKind.NotModelled,
                        $"table '{obj.Name}' has a {tdef.Segments.Count}-page TableDef (only ACCDB->ACCDB ordinary multi-page TableDef compact is recorded)",
                        "NotModelled.CompactMultiPageTableDef");
                }
            }
            if (tdef.Columns.Any(c => ScalarCodecs.IsCalculated(c, d.Payload))
                && obj.LvPropPayload is { Length: > 0 } lvPropBytes
                && PropertyBlob.Read(lvPropBytes, out _) is { } propBlob)
            {
                tdef = ScalarCodecs.BindCalculatedResults(tdef, propBlob, d.Payload);
            }
            if (!TryReadRawRows(cache, d, tdef, srcPageCount, out List<SourceRawRow>? rows, out string? rowsFail))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, $"table '{obj.Name}' rows: {rowsFail}");
            }
            userTables.Add(new SourceUserTable(obj, tdef, rows!));
        }

        // 5. ACCDB -> Jet 4 MDB guard: refuse databases using attachments, multi-valued lookup fields, or calculated fields -> 3818
        // (evidence/r-cplx-rebuild/compact-complex-fixtures: mv-text, types, attach, calc -> 3818; history -> succeeds),
        // and refuse ACCDB-only modern scalar types (BigInt 0x13, ExtendedDateTime 0x14) rather than emitting a corrupt Jet 4 MDB.
        if (isAccdbToMdb)
        {
            if (srcComplexCols.Count > 0 || userTables.Any(HasComplexOrCalculatedColumn))
            {
                return CompactResult.Fail(
                    CompactFailureKind.ComplexToJet4,
                    "Operation cannot be completed on this database because it uses attachments or multi-valued lookup fields.");
            }
            if (userTables.Any(HasModernAceOnlyColumn))
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    "CompactDatabase from ACCDB to Jet 4 MDB for tables with BigInt (0x13) or ExtendedDateTime (0x14) columns is not recorded",
                    "NotModelled.CompactModernTypesToJet4");
            }
            // BUG-CRB-107: after DROP TABLE on an AppendOnly table, ACE retains MSysComplexTypeVH_<guid>
            // (Flags = 0x80030000, TableType = 0x4E; evidence/r-q73-lab-ready-gate/drop-table-after-drop-index-and-complex-drop-accdb).
            // Compacting an ACCDB with an orphaned MSysComplexTypeVH_* or hidden complex backing table to Jet 4 MDB
            // is not recorded (evidence/r-cplx-rebuild/compact-complex-fixtures does not cover it): refuse explicitly
            // rather than copying it verbatim into a Jet 4 .mdb as a user table.
            if (userTables.Any(static ut => CatalogObjectClassifier.IsComplexBackingTableName(ut.Object.Name)))
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    "CompactDatabase from ACCDB to Jet 4 MDB containing orphaned MSysComplexTypeVH_* or hidden complex backing tables is not recorded",
                    "NotModelled.CompactOrphanComplexBackingToJet4");
            }
        }
        if (srcIsPlaintextAce2010 && request.TargetFormat == FileFormat.Ace2007)
        {
            // evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb (b99afe390d.a1 call 59):
            // plaintext Ace2010 (03 00) -> Ace2007 (128, 02 00) is recorded only after calculated/complex columns have been dropped.
            if (srcComplexCols.Count > 0
                || userTables.Any(HasComplexOrCalculatedColumn)
                || userTables.Any(HasModernAceOnlyColumn)
                || userTables.Any(static ut => CatalogObjectClassifier.IsComplexBackingTableName(ut.Object.Name)))
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    $"CompactDatabase source format {srcProfile.Format} with remaining calculated, complex, modern, or backing columns is not recorded",
                    "NotModelled.CompactSourceFormat");
            }
        }
        if (srcIsPlaintextAce2010 && request.TargetFormat == FileFormat.Ace2010)
        {
            // evidence/r-q114-engine-edges/compact-multipage-tdef-and-calcmemo-accdb (3786ef449a.a1 call 50):
            // plaintext Ace2010 (03 00) -> plaintext Ace2010 (Options=0, 03 00, no password/encryption) is recorded
            // for databases containing Calculated Memo column(s) (ResultType=12) without complex, modern, backing,
            // or other calculated types.
            bool hasCalcMemo = userTables.Any(ut => ut.Definition.Columns.Any(c =>
                c.CalculatedResultType == NativeTypes.Memo
                || (ScalarCodecs.IsCalculated(c, d.Payload) && (c.TypeCode == NativeTypes.Memo || ut.Definition.LongValueMaps.Any(m => m.PhysicalNumber == c.PhysicalNumber)))));
            bool hasOtherCalcOrComplex = srcComplexCols.Count > 0
                || userTables.Any(HasModernAceOnlyColumn)
                || userTables.Any(static ut => CatalogObjectClassifier.IsComplexBackingTableName(ut.Object.Name))
                || userTables.Any(ut => ut.Definition.Columns.Any(c =>
                    c.TypeCode == ComplexColumnTypeCode
                    || ((c.CalculatedResultType is not null || ScalarCodecs.IsCalculated(c, d.Payload))
                        && c.CalculatedResultType != NativeTypes.Memo
                        && c.TypeCode != NativeTypes.Memo
                        && !ut.Definition.LongValueMaps.Any(m => m.PhysicalNumber == c.PhysicalNumber))));
            if (!hasCalcMemo
                || hasOtherCalcOrComplex
                || srcProtection!.Kind != DatabaseProtectionKind.None
                || request.TargetPassword is { Length: > 0 })
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    $"CompactDatabase source format {srcProfile.Format} -> {request.TargetFormat} without recorded plaintext Calculated Memo schema is not recorded",
                    "NotModelled.CompactSourceFormat");
            }
        }
        FileFormat effectiveTargetFormat = dstIsAccdb && srcIsAgileFlagged ? FileFormat.Ace2010 : request.TargetFormat;
        bool dstAce2010AgileFlag = srcIsAgileFlagged;

        string? dstPassword = request.TargetPassword is { Length: > 0 }
            ? request.TargetPassword
            : (request.ClearPassword || (!dstIsAccdb && request.DecryptJet4))
                ? null
                : srcProtection!.Kind switch
                {
                    DatabaseProtectionKind.Jet4PasswordOnly or DatabaseProtectionKind.Jet4Encrypted => srcProtection.Jet4Password,
                    DatabaseProtectionKind.AccdbAgileEncrypted => request.SourcePassword,
                    _ => null,
                };
        bool dstJet4Encrypt = !dstIsAccdb && !request.DecryptJet4
            && (request.EncryptJet4 || (!srcIsAccdb && srcProtection!.Kind == DatabaseProtectionKind.Jet4Encrypted));

        // 6. Initialize target page list and build destination image.
        ulong creationDateBits = request.CreationDateBits != 0
            ? request.CreationDateBits
            : unchecked((ulong)BitConverter.DoubleToInt64Bits(PortableClock.LocalNow.ToOADate()));

        byte[]? dstJet4EncKey = !dstIsAccdb && (dstPassword is { Length: > 0 } || dstJet4Encrypt)
            ? (dstJet4Encrypt ? (request.Jet4EncodingKey ?? DatabaseProtection.CreateRandomEncodingKey()) : [])
            : null;

        return BuildImageFromModel(
            d,
            effectiveTargetFormat,
            targetSort,
            targetCodePage,
            creationDateBits,
            request.WorkingDirectory,
            srcIsAccdb,
            dstIsAccdb,
            isMdbToAccdb,
            dstPassword,
            dstJet4Encrypt,
            dstJet4EncKey,
            request.AccdbEncryptionMaterial,
            srcObjects!,
            srcAces!,
            srcQueriesDef!,
            srcQueries!,
            srcRelsDef!,
            srcRels!,
            srcComplexColsDef,
            srcComplexCols,
            userTables,
            request.ResolveRelativeLinks,
            dstAce2010AgileFlag);
    }

    internal static CompactResult BuildImageFromModel(
        FormatDescriptor d,
        FileFormat effectiveTargetFormat,
        TextSortOrder targetSort,
        ushort targetCodePage,
        ulong creationDateBits,
        string? workingDirectory,
        bool srcIsAccdb,
        bool dstIsAccdb,
        bool isMdbToAccdb,
        string? dstPassword,
        bool dstJet4Encrypt,
        byte[]? dstJet4EncKey,
        AgileEncryptionMaterial? accdbEncryptionMaterial,
        List<SourceObjectRow> srcObjects,
        List<SourceAceRow> srcAces,
        TableDefinition srcQueriesDef,
        List<SourceRawRow> srcQueries,
        TableDefinition srcRelsDef,
        List<SourceRawRow> srcRels,
        TableDefinition? srcComplexColsDef,
        List<SourceRawRow> srcComplexCols,
        List<SourceUserTable> userTables,
        bool resolveRelativeLinks = true,
        bool dstAce2010AgileFlag = true)
    {
        if (isMdbToAccdb && srcObjects.Any(static o => o.ParentId == TablesContainerId && o.Name.Equals("MSysCompactError", StringComparison.OrdinalIgnoreCase)))
        {
            // R-REBUILD-1, II-06, BUG-REV-021 (evidence/r-q80-ready-gate/compact-mdb-existing-msyscompacterror-to-accdb
            // 0d3919486e.a1): on MDB -> ACCDB, discard a pre-existing local MSysCompactError user table (Type == 1,
            // plus its rows/ACEs) before step 11 synthesizes the fresh built-in MSysCompactError (-3831 / MSysACEs).
            // Non-local objects (saved queries or linked tables) named MSysCompactError or relationships/FKs
            // referencing MSysCompactError are unrecorded and stay refused cleanly.
            List<SourceObjectRow> matchingCompactErrors =
            [
                .. srcObjects.Where(static o => o.ParentId == TablesContainerId && o.Name.Equals("MSysCompactError", StringComparison.OrdinalIgnoreCase)),
            ];
            if (matchingCompactErrors.Any(o => o.Type != d.Catalog.LocalTableType))
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    "CompactDatabase from Jet 4 MDB to ACCDB when a non-local object (query or linked table) named MSysCompactError exists under Tables is not recorded",
                    "NotModelled.CompactNonLocalMSysCompactError");
            }
            HashSet<int> discardedCompactErrorIds = [.. matchingCompactErrors.Select(static o => o.Id)];
            bool referencedByFk = userTables.Any(ut =>
                !discardedCompactErrorIds.Contains(ut.Object.Id)
                && ut.Definition.LogicalIndexes.Any(li => li.RelatedTable != 0 && discardedCompactErrorIds.Contains((int)li.RelatedTable)));
            bool referencedByRel = false;
            if (!referencedByFk && srcRels.Count > 0)
            {
                ColumnDescriptor? szObjCol = srcRelsDef.Columns.FirstOrDefault(static c => c.Name.Equals("szObject", StringComparison.OrdinalIgnoreCase));
                ColumnDescriptor? szRefCol = srcRelsDef.Columns.FirstOrDefault(static c => c.Name.Equals("szReferencedObject", StringComparison.OrdinalIgnoreCase));
                foreach (SourceRawRow relRow in srcRels)
                {
                    if ((szObjCol is not null && TryReadText(relRow, szObjCol, out string? objName, out _) && string.Equals(objName, "MSysCompactError", StringComparison.OrdinalIgnoreCase))
                        || (szRefCol is not null && TryReadText(relRow, szRefCol, out string? refName, out _) && string.Equals(refName, "MSysCompactError", StringComparison.OrdinalIgnoreCase)))
                    {
                        referencedByRel = true;
                        break;
                    }
                }
            }
            if (referencedByFk || referencedByRel)
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    "CompactDatabase from Jet 4 MDB to ACCDB when a pre-existing MSysCompactError table participates in a relationship or foreign key is not recorded",
                    "NotModelled.CompactRelatedMSysCompactError");
            }
            srcObjects = [.. srcObjects.Where(o => !discardedCompactErrorIds.Contains(o.Id))];
            userTables = [.. userTables.Where(ut => !discardedCompactErrorIds.Contains(ut.Object.Id))];
            srcAces = [.. srcAces.Where(a => !discardedCompactErrorIds.Contains(a.ObjectId))];
        }

        uint sortTypeInfo = NewDatabaseSynthesizer.PackSortOrder(targetSort);

        int basePageCount = dstIsAccdb ? 41 : 18;
        var pages = new List<byte[]>(Math.Max(64, basePageCount + 32));
        for (int i = 0; i < basePageCount; i++)
        {
            pages.Add(new byte[d.PageSize]);
        }

        // Page 0: Target header + target SID keystream.
        byte[] dstSidKeystream = new byte[2];
        DatabaseHeaderEncoder.Encode(pages[0], effectiveTargetFormat, targetSort, targetCodePage, creationDateBits, d, dstSidKeystream, ace2010AgileFlag: dstAce2010AgileFlag);
        IFormatPageCipher? dstCipher = null;
        if (!dstIsAccdb && dstJet4EncKey is not null)
        {
            DatabaseProtection.ApplyJet4HeaderProtection(pages[0], dstPassword, dstJet4EncKey, d, dstSidKeystream);
            if (dstJet4EncKey.Length == 4)
            {
                dstCipher = new Jet4Rc4PageCipher(dstJet4EncKey);
            }
        }
        else if (dstIsAccdb && dstPassword is { Length: > 0 })
        {
            // Apply Agile header protection before writing MSysACEs/MSysObjects so target SIDs use the Agile header's
            // keystream, matching ACE 16 (evidence/r-enc-link/rekey-pwd-accdb 2587772546.a1;
            // evidence/r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb a68320f3ea.a1 pga3).
            dstCipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(pages[0], dstPassword, d, accdbEncryptionMaterial);
            DatabaseHeaderEncoder.DeriveSidKeystream(HeaderMask.Decode(pages[0], d), dstSidKeystream);
        }

        // Fixed ACCDB complex system tables (18..40) when target is ACCDB.
        if (dstIsAccdb)
        {
            TableDefEncoder.Encode(pages[18], NewDatabaseSynthesizer.MSysComplexColumnsSpec(sortTypeInfo), d);
            NewDatabaseSynthesizer.WriteUsageMapPage(pages[19], d, [], [], [20], [21], [22]);

            NewDatabaseSynthesizer.WriteComplexScalarTable(pages, 23, 24, NativeTypes.Byte, sortTypeInfo, flags: 0x03, length: 1, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(pages, 25, 26, NativeTypes.Integer, sortTypeInfo, flags: 0x03, length: 2, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(pages, 27, 28, NativeTypes.Long, sortTypeInfo, flags: 0x03, length: 4, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(pages, 29, 30, NativeTypes.Single, sortTypeInfo, flags: 0x03, length: 4, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(pages, 31, 32, NativeTypes.Double, sortTypeInfo, flags: 0x03, length: 8, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(pages, 33, 34, NativeTypes.Guid, sortTypeInfo, flags: 0x03, length: 16, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(pages, 35, 36, NativeTypes.Numeric, typeInfo: 0x00000012u, flags: 0x02, length: 9, isVariable: true, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(pages, 37, 38, NativeTypes.Text, sortTypeInfo, flags: 0x02, length: 510, isVariable: true, d);

            TableDefEncoder.Encode(pages[39], NewDatabaseSynthesizer.MSysComplexAttachmentSpec(sortTypeInfo), d);
            NewDatabaseSynthesizer.WriteUsageMapPage(pages[40], d, [], [], [], [], [], []);
        }

        // MDB -> ACCDB reserves page 41 for MSysACEs data page right before user tables
        // (evidence/r-q51-codecs-props-compact/compact-mdb-to-accdb: page 41 = MSysACEs, page 42 = T).
        uint? reservedAcesDataPage = null;
        if (isMdbToAccdb)
        {
            reservedAcesDataPage = AllocatePage(pages, d); // page 41
        }

        // 7. Write each user table (TableDef, UsageMap, LVALs, Data, Indexes) and record OldId -> NewTdefPage
        //    and (OldTableId, OldLogicalIndex) -> NewLogicalIndex for FK remapping.
        var idMap = new Dictionary<int, int>();
        var logicalIndexMap = new Dictionary<(int OldTableId, uint OldLogical), uint>();
        var builtUserTables = new List<BuiltUserTable>(userTables.Count);
        bool allowCalculatedMemo = srcIsAccdb
            && dstIsAccdb
            && effectiveTargetFormat == FileFormat.Ace2010
            && !dstAce2010AgileFlag
            && dstPassword is not { Length: > 0 };
        foreach (SourceUserTable ut in userTables)
        {
            CompactResult? tableFail = BuildUserTable(
                ut, pages, targetSort, sortTypeInfo, d, srcIsAccdb, dstIsAccdb, allowCalculatedMemo,
                out BuiltUserTable? built);
            if (tableFail is not null)
            {
                return tableFail;
            }
            idMap[ut.Object.Id] = (int)built!.TdefPage;
            foreach ((uint oldLog, uint newLog) in built.LogicalIndexOldToNew)
            {
                logicalIndexMap[(ut.Object.Id, oldLog)] = newLog;
            }
            builtUserTables.Add(built);
        }

        // Finalize FK RelatedTable and RelatedIndex remapping across user TableDefs once every table has its new page ID.
        foreach (BuiltUserTable built in builtUserTables)
        {
            if (built.HasForeignKeyToRemap)
            {
                TableDefSpec remapped = built.Spec with
                {
                    LogicalIndexes =
                    [
                        .. built.Spec.LogicalIndexes.Select(li =>
                        {
                            if (li.RelatedTable == 0 || !idMap.TryGetValue((int)li.RelatedTable, out int newRelId))
                            {
                                return li;
                            }
                            uint newRelIdx = li.RelatedIndex != 0xFFFFFFFFu && logicalIndexMap.TryGetValue(((int)li.RelatedTable, li.RelatedIndex), out uint mappedIdx)
                                ? mappedIdx
                                : li.RelatedIndex;
                            return li with { RelatedTable = (uint)newRelId, RelatedIndex = newRelIdx };
                        }),
                    ],
                };
                byte[][] builtTdefPages = [.. built.TdefPages.Select(p => pages[(int)p])];
                TableDefEncoder.EncodePages(builtTdefPages, built.TdefPages, remapped, d);
            }
        }

        // 8. Rebuild MSysQueries (pages 4, 11, 12 + data/LVAL pages if non-empty).
        CompactResult? qBuildFail = RebuildMSysQueries(srcQueriesDef!, srcQueries!, idMap, pages, targetSort, sortTypeInfo, d);
        if (qBuildFail is not null)
        {
            return qBuildFail;
        }

        // 9. Rebuild MSysRelationships (pages 5, 13, 14, 15, 16 + data pages if non-empty).
        CompactResult? rBuildFail = RebuildMSysRelationships(srcRelsDef!, srcRels!, pages, targetSort, sortTypeInfo, d);
        if (rBuildFail is not null)
        {
            return rBuildFail;
        }

        // 10. Rebuild MSysComplexColumns (pages 18..22 + data pages if non-empty on ACCDB -> ACCDB).
        if (dstIsAccdb)
        {
            if (srcComplexColsDef is not null && srcComplexCols.Count > 0)
            {
                CompactResult? ccBuildFail = RebuildMSysComplexColumns(srcComplexColsDef, srcComplexCols, idMap, pages, targetSort, sortTypeInfo, d);
                if (ccBuildFail is not null)
                {
                    return ccBuildFail;
                }
            }
            else
            {
                IndexPages.InitializeLeaf(pages[20], owner: 18, d);
                IndexPages.InitializeLeaf(pages[21], owner: 18, d);
                IndexPages.InitializeLeaf(pages[22], owner: 18, d);
            }
        }

        // 11. On MDB -> ACCDB, synthesize MSysCompactError table (4 pages at the end: TDef, UsageMap, LVAL, Data)
        //     recording the user-level security removal notice (-3831, MSysACEs)
        //     (evidence/r-q51-codecs-props-compact/compact-mdb-to-accdb pages 52..55;
        //      evidence/r-fix-cat-txn/compact-errors-table-singular).
        uint? compactErrorTdefPage = null;
        if (isMdbToAccdb)
        {
            CompactResult? errTableFail = WriteMSysCompactErrorTable(pages, sortTypeInfo, d, out uint errTdefPage);
            if (errTableFail is not null)
            {
                return errTableFail;
            }
            compactErrorTdefPage = errTdefPage;
        }

        // 12. Build target MSysObjects rows and MSysACEs rows.
        if (!TryBuildTargetObjects(
            srcObjects, idMap, srcIsAccdb, dstIsAccdb, isMdbToAccdb, compactErrorTdefPage, creationDateBits, workingDirectory, resolveRelativeLinks,
            out List<TargetObjectRow>? dstObjects, out string? targetObjFail))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, targetObjFail ?? "malformed MSysObjects linked-table payload");
        }

        List<TargetAceRow> dstAces = BuildTargetAces(
            srcAces!, dstObjects!, idMap, srcIsAccdb, dstIsAccdb, isMdbToAccdb, compactErrorTdefPage);

        // 13. Write MSysACEs (page 3, map 9, index 10, data page at reserved page 41 for MDB->ACCDB or at end otherwise).
        CompactResult? acesBuildFail = WriteMSysAces(dstAces, reservedAcesDataPage, pages, sortTypeInfo, dstSidKeystream, d);
        if (acesBuildFail is not null)
        {
            return acesBuildFail;
        }

        // 14. Write MSysObjects (page 2, map 6, indexes 7 & 8, data page 17 + overflow data/LVAL pages if needed).
        CompactResult? objectsBuildFail = WriteMSysObjects(dstObjects!, pages, targetSort, sortTypeInfo, dstSidKeystream, d);
        if (objectsBuildFail is not null)
        {
            return objectsBuildFail;
        }

        // 15. Finalize Page 1 global usage map.
        CompactResult? globalMapFail = WriteGlobalUsageMapPage(pages, d);
        if (globalMapFail is not null)
        {
            return globalMapFail;
        }

        // 16. Encrypt pages 1..N under target cipher if requested and flatten pages into contiguous byte array.
        byte[] image = new byte[pages.Count * d.PageSize];
        pages[0].CopyTo(image, 0);
        if (dstCipher is not null)
        {
            for (int i = 1; i < pages.Count; i++)
            {
                if (dstCipher.Transforms((ulong)i))
                {
                    dstCipher.Encode((ulong)i, pages[i], image.AsSpan(i * d.PageSize, d.PageSize));
                }
                else
                {
                    pages[i].CopyTo(image, i * d.PageSize);
                }
            }
        }
        else
        {
            for (int i = 1; i < pages.Count; i++)
            {
                pages[i].CopyTo(image, i * d.PageSize);
            }
        }
        return CompactResult.Ok(image);
    }

    internal static bool HasComplexOrCalculatedColumn(SourceUserTable table)
    {
        foreach (ColumnDescriptor col in table.Definition.Columns)
        {
            if (col.TypeCode == ComplexColumnTypeCode || col.CalculatedResultType is not null || (col.ExtendedFlags & 0xC0) != 0)
            {
                return true;
            }
        }
        return false;
    }

    internal static bool HasModernAceOnlyColumn(SourceUserTable table)
    {
        foreach (ColumnDescriptor col in table.Definition.Columns)
        {
            if (col.TypeCode is NativeTypes.BigInt or NativeTypes.ExtendedDateTime)
            {
                return true;
            }
        }
        return false;
    }

    private static uint AllocatePage(List<byte[]> pages, FormatDescriptor d)
    {
        uint pageNumber = (uint)pages.Count;
        pages.Add(new byte[d.PageSize]);
        return pageNumber;
    }

    // -------------------------------------------------------------------------
    // Source reading helpers
    // -------------------------------------------------------------------------

    internal static bool TryReadTable(PageCache cache, FormatDescriptor d, uint tdefPage, ulong pageCount, out TableDefinition? table, out string? failure)
    {
        table = null;
        TableDefSegmentView? view = TableDefSegmentView.Open(tdefPage, p => CatalogBootstrap.Page(cache, p), d, 64, out failure);
        if (view is null)
        {
            return false;
        }
        table = TableDefDecoder.Decode(view, tdefPage, d, out failure);
        return table is not null;
    }

    internal sealed record SourceObjectRow(
        int Id,
        int ParentId,
        string Name,
        short Type,
        ulong DateCreateBits,
        ulong DateUpdateBits,
        int Flags,
        byte[]? OwnerUnmasked,
        byte[]? ConnectPayload,
        byte[]? DatabasePayload,
        byte[]? ForeignNameBytes,
        byte[]? LvPayload,
        byte[]? LvExtraPayload,
        byte[]? LvModulePayload,
        byte[]? LvPropPayload,
        byte[]? RmtInfoLongPayload,
        byte[]? RmtInfoShortBytes,
        LongValueForm? ConnectLvalForm = null,
        LongValueForm? DatabaseLvalForm = null,
        bool ForeignNameAllowCompressed = false);

    internal sealed record SourceAceRow(int ObjectId, int Acm, bool Inheritable, byte[] SidUnmasked);

    internal sealed record SourceRawRow(Dictionary<int, SourceFieldData> FieldsByPhysicalNumber);

    internal readonly record struct SourceFieldData(
        bool IsNull,
        bool Boolean,
        byte[]? RawBytes,
        bool IsLvalPayload,
        LongValueForm? LvalForm = null);

    internal sealed record SourceUserTable(SourceObjectRow Object, TableDefinition Definition, List<SourceRawRow> Rows);

    private sealed record BuiltUserTable(
        uint TdefPage,
        uint[] TdefPages,
        TableDefSpec Spec,
        bool HasForeignKeyToRemap,
        Dictionary<uint, uint> LogicalIndexOldToNew);

    private static bool TryReadSourceObjects(
        PageCache cache,
        FormatDescriptor d,
        TableDefinition table,
        ulong pageCount,
        ReadOnlySpan<byte> srcSidKeystream,
        out List<SourceObjectRow>? rows,
        out string? failure)
    {
        rows = null;
        failure = null;
        if (!TryReadRawRows(cache, d, table, pageCount, out List<SourceRawRow>? rawRows, out failure))
        {
            return false;
        }

        if (!TryBuildSourceColumnNameMap(table, "MSysObjects", out Dictionary<string, ColumnDescriptor> cols, out failure))
        {
            return false;
        }
        if (!TryGetRequiredColumn(cols, "MSysObjects", "Id", out ColumnDescriptor colId, out failure)
            || !TryGetRequiredColumn(cols, "MSysObjects", "ParentId", out ColumnDescriptor colParent, out failure)
            || !TryGetRequiredColumn(cols, "MSysObjects", "Name", out ColumnDescriptor colName, out failure)
            || !TryGetRequiredColumn(cols, "MSysObjects", "Type", out ColumnDescriptor colType, out failure)
            || !TryGetRequiredColumn(cols, "MSysObjects", "Flags", out ColumnDescriptor colFlags, out failure))
        {
            return false;
        }
        ColumnDescriptor? FindCol(string name) => cols.GetValueOrDefault(name);
        ColumnDescriptor? colDateCreate = FindCol("DateCreate");
        ColumnDescriptor? colDateUpdate = FindCol("DateUpdate");
        ColumnDescriptor? colOwner = FindCol("Owner");
        ColumnDescriptor? colConnect = FindCol("Connect");
        ColumnDescriptor? colDatabase = FindCol("Database");
        ColumnDescriptor? colForeignName = FindCol("ForeignName");
        ColumnDescriptor? colLv = FindCol("Lv");
        ColumnDescriptor? colLvExtra = FindCol("LvExtra");
        ColumnDescriptor? colLvModule = FindCol("LvModule");
        ColumnDescriptor? colLvProp = FindCol("LvProp");
        ColumnDescriptor? colRmtLong = FindCol("RmtInfoLong");
        ColumnDescriptor? colRmtShort = FindCol("RmtInfoShort");

        bool foreignNameAllowCompressed = colForeignName is not null && (colForeignName.ExtendedFlags & 0x01) != 0;
        rows = new List<SourceObjectRow>(rawRows!.Count);
        foreach (SourceRawRow r in rawRows)
        {
            int id = ReadInt32(r, colId);
            int parentId = ReadInt32(r, colParent);
            if (!TryReadText(r, colName, out string? decodedName, out string? nameFail))
            {
                failure = $"MSysObjects row Id={id} Name: {nameFail}";
                return false;
            }
            string name = decodedName ?? "";
            short type = ReadInt16(r, colType);
            ulong dateCreate = colDateCreate is not null ? ReadUInt64(r, colDateCreate) : 0;
            ulong dateUpdate = colDateUpdate is not null ? ReadUInt64(r, colDateUpdate) : 0;
            int flags = ReadInt32(r, colFlags);
            byte[]? ownerMasked = colOwner is not null ? ReadBytes(r, colOwner) : null;
            byte[]? ownerUnmasked = ownerMasked is null ? null : XorSid(ownerMasked, srcSidKeystream);

            rows.Add(new SourceObjectRow(
                Id: id,
                ParentId: parentId,
                Name: name,
                Type: type,
                DateCreateBits: dateCreate,
                DateUpdateBits: dateUpdate,
                Flags: flags,
                OwnerUnmasked: ownerUnmasked,
                ConnectPayload: colConnect is not null ? ReadBytes(r, colConnect) : null,
                DatabasePayload: colDatabase is not null ? ReadBytes(r, colDatabase) : null,
                ForeignNameBytes: colForeignName is not null ? ReadBytes(r, colForeignName) : null,
                LvPayload: colLv is not null ? ReadBytes(r, colLv) : null,
                LvExtraPayload: colLvExtra is not null ? ReadBytes(r, colLvExtra) : null,
                LvModulePayload: colLvModule is not null ? ReadBytes(r, colLvModule) : null,
                LvPropPayload: colLvProp is not null ? ReadBytes(r, colLvProp) : null,
                RmtInfoLongPayload: colRmtLong is not null ? ReadBytes(r, colRmtLong) : null,
                RmtInfoShortBytes: colRmtShort is not null ? ReadBytes(r, colRmtShort) : null,
                ConnectLvalForm: colConnect is not null ? ReadLvalForm(r, colConnect) : null,
                DatabaseLvalForm: colDatabase is not null ? ReadLvalForm(r, colDatabase) : null,
                ForeignNameAllowCompressed: foreignNameAllowCompressed));
        }
        return true;
    }

    private static bool TryReadSourceAces(
        PageCache cache,
        FormatDescriptor d,
        TableDefinition table,
        ulong pageCount,
        ReadOnlySpan<byte> srcSidKeystream,
        out List<SourceAceRow>? rows,
        out string? failure)
    {
        rows = null;
        failure = null;
        if (!TryReadRawRows(cache, d, table, pageCount, out List<SourceRawRow>? rawRows, out failure))
        {
            return false;
        }
        if (!TryBuildSourceColumnNameMap(table, "MSysACEs", out Dictionary<string, ColumnDescriptor> cols, out failure)
            || !TryGetRequiredColumn(cols, "MSysACEs", "ObjectId", out ColumnDescriptor colObj, out failure)
            || !TryGetRequiredColumn(cols, "MSysACEs", "ACM", out ColumnDescriptor colAcm, out failure)
            || !TryGetRequiredColumn(cols, "MSysACEs", "FInheritable", out ColumnDescriptor colInh, out failure)
            || !TryGetRequiredColumn(cols, "MSysACEs", "SID", out ColumnDescriptor colSid, out failure))
        {
            return false;
        }

        rows = new List<SourceAceRow>(rawRows!.Count);
        foreach (SourceRawRow r in rawRows)
        {
            int objId = ReadInt32(r, colObj);
            int acm = ReadInt32(r, colAcm);
            bool inh = r.FieldsByPhysicalNumber.TryGetValue(colInh.PhysicalNumber, out SourceFieldData inhField) && inhField.Boolean;
            byte[] sidMasked = ReadBytes(r, colSid) ?? [];
            rows.Add(new SourceAceRow(objId, acm, inh, XorSid(sidMasked, srcSidKeystream)));
        }
        return true;
    }

    private static bool TryReadRawRows(
        PageCache cache,
        FormatDescriptor d,
        TableDefinition table,
        ulong pageCount,
        out List<SourceRawRow>? rows,
        out string? failure)
    {
        rows = [];
        failure = null;
        var scanFailures = new List<TraversalFailure>();
        foreach (RowView rowView in RowResolver.Scan(cache, d, table, pageCount, scanFailures))
        {
            using (rowView)
            {
                if (!RowEnvelope.TryOpen(rowView.Body, d, out RowEnvelope envelope, out string? layoutFail))
                {
                    failure = $"row {rowView.Root}: {layoutFail}";
                    return false;
                }
                int knownFixedEnd = RowEnvelope.KnownFixedEnd(table.Columns, envelope.ColumnCount, d);
                var fields = new Dictionary<int, SourceFieldData>(table.Columns.Count);
                foreach (ColumnDescriptor col in table.Columns)
                {
                    FieldRead read = envelope.ReadField(col, knownFixedEnd);
                    switch (read.Outcome)
                    {
                        case FieldOutcome.Null:
                            fields[col.PhysicalNumber] = new SourceFieldData(true, false, null, false);
                            break;
                        case FieldOutcome.Boolean:
                            fields[col.PhysicalNumber] = new SourceFieldData(false, read.Value, null, false);
                            break;
                        case FieldOutcome.Bytes:
                            {
                                ReadOnlySpan<byte> slice = rowView.Body.Slice(read.Start, read.End - read.Start);
                                if (col.UsesLongValueStorage || table.LongValueMaps.Any(m => m.PhysicalNumber == col.PhysicalNumber))
                                {
                                    LongValuePlan? plan = LongValuePlan.Inspect(slice, out string? planFail);
                                    if (plan is null)
                                    {
                                        failure = $"row {rowView.Root} col '{col.Name}': {planFail}";
                                        return false;
                                    }
                                    byte[]? payload = LongValueReader.Read(plan, slice, cache, d, MaxLvalBudgetBytes, out TraversalFailure? lvalFail);
                                    if (payload is null)
                                    {
                                        failure = $"row {rowView.Root} col '{col.Name}': {lvalFail}";
                                        return false;
                                    }
                                    fields[col.PhysicalNumber] = new SourceFieldData(false, false, payload, IsLvalPayload: true, LvalForm: plan.Form);
                                }
                                else
                                {
                                    fields[col.PhysicalNumber] = new SourceFieldData(false, false, slice.ToArray(), IsLvalPayload: false);
                                }
                                break;
                            }
                        default:
                            failure = $"row {rowView.Root} col '{col.Name}': {read.Failure}";
                            return false;
                    }
                }
                rows.Add(new SourceRawRow(fields));
            }
        }
        if (scanFailures.Count > 0)
        {
            failure = string.Join("; ", scanFailures.Select(f => $"{f.At}: {f.Predicate}"));
            return false;
        }
        return true;
    }

    internal static int ReadInt32(SourceRawRow row, ColumnDescriptor col) =>
        row.FieldsByPhysicalNumber.TryGetValue(col.PhysicalNumber, out SourceFieldData f) && !f.IsNull && f.RawBytes is { Length: >= 4 }
            ? BinaryPrimitives.ReadInt32LittleEndian(f.RawBytes)
            : 0;

    internal static short ReadInt16(SourceRawRow row, ColumnDescriptor col) =>
        row.FieldsByPhysicalNumber.TryGetValue(col.PhysicalNumber, out SourceFieldData f) && !f.IsNull && f.RawBytes is { Length: >= 2 }
            ? BinaryPrimitives.ReadInt16LittleEndian(f.RawBytes)
            : (short)0;

    internal static ulong ReadUInt64(SourceRawRow row, ColumnDescriptor col) =>
        row.FieldsByPhysicalNumber.TryGetValue(col.PhysicalNumber, out SourceFieldData f) && !f.IsNull && f.RawBytes is { Length: >= 8 }
            ? BinaryPrimitives.ReadUInt64LittleEndian(f.RawBytes)
            : 0;

    internal static byte[]? ReadBytes(SourceRawRow row, ColumnDescriptor col) =>
        row.FieldsByPhysicalNumber.TryGetValue(col.PhysicalNumber, out SourceFieldData f) && !f.IsNull ? f.RawBytes : null;

    internal static LongValueForm? ReadLvalForm(SourceRawRow row, ColumnDescriptor col) =>
        row.FieldsByPhysicalNumber.TryGetValue(col.PhysicalNumber, out SourceFieldData f) && !f.IsNull ? f.LvalForm : null;

    internal static bool TryReadText(SourceRawRow row, ColumnDescriptor col, out string? text, out string? failure)
    {
        text = null;
        failure = null;
        if (!row.FieldsByPhysicalNumber.TryGetValue(col.PhysicalNumber, out SourceFieldData f) || f.IsNull)
        {
            return true;
        }
        ReadOnlySpan<byte> raw = f.RawBytes ?? [];
        bool allowCompressed = FieldDecoder.AllowCompressedText(col, raw, f.LvalForm);
        TextDecode decoded = TextCodec.Decode(raw, allowCompressed: allowCompressed);
        if (!decoded.Succeeded)
        {
            failure = decoded.Failure;
            return false;
        }
        text = decoded.Text;
        return true;
    }

    internal static string? ReadText(SourceRawRow row, ColumnDescriptor col) =>
        TryReadText(row, col, out string? text, out _) ? text : null;

    internal static byte[] XorSid(ReadOnlySpan<byte> sid, ReadOnlySpan<byte> keystream)
    {
        byte[] output = sid.ToArray();
        for (int i = 0; i < output.Length && i < keystream.Length; i++)
        {
            output[i] ^= keystream[i];
        }
        return output;
    }

    // -------------------------------------------------------------------------
    // User table builder (exact ACE layout: TDef, UsageMap, LVALs, Data, Indexes)
    // -------------------------------------------------------------------------

    private static CompactResult? BuildUserTable(
        SourceUserTable source,
        List<byte[]> pages,
        TextSortOrder targetSort,
        uint sortTypeInfo,
        FormatDescriptor d,
        bool srcIsAccdb,
        bool dstIsAccdb,
        bool allowCalculatedMemo,
        out BuiltUserTable? built)
    {
        built = null;
        TableDefinition srcDef = source.Definition;
        bool hasDroppedColumns = srcDef.Columns.Count != srcDef.MaxColumns;
        if (hasDroppedColumns)
        {
            // evidence/r-q83-ready-gate/compact-dropped-and-altered-columns-accdb (2c3936be79.a1 before-compact & after-compact):
            // ACCDB -> ACCDB compaction of ordinary tables with dropped/altered columns (including Memo LVALs and
            // secondary indexes) renumbers live columns to PhysicalNumber=0..N-1, compacts VariableIndex and FixedOffset,
            // sets MaxColumns=N and VariableColumns=liveVarCount, and remaps PhysicalIndex and LongValueMaps.
            if (!srcIsAccdb || !dstIsAccdb)
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    $"table '{source.Object.Name}' has dropped/altered columns (Columns={srcDef.Columns.Count}, MaxColumns={srcDef.MaxColumns}) on Jet 4 MDB (only ACCDB -> ACCDB is recorded in evidence/r-q83-ready-gate/compact-dropped-and-altered-columns-accdb)",
                    "NotModelled.CompactDroppedColumns");
            }
            // evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb (b99afe390d.a1 call 59)
            // and evidence/r-q114-engine-edges/compact-multipage-tdef-and-calcmemo-accdb (3786ef449a.a1 DropPropT):
            // ACCDB -> ACCDB compaction of dropped-column tables preserves MR2 LvProp blobs containing table-level
            // ObjectValues and/or live-column ColumnValues (e.g. Description/Required on kept columns) as well as FK
            // relationships (remapped via PhysicalNumber + idMap/logicalIndexMap). Opaque/index/stale-dropped-column
            // MR2 LvProp sections, empty column lists, and complex/calculated columns stay refused as unrecorded.
            bool hasUnrecordedLvProps = source.Object.LvPropPayload is { Length: > 0 } lvPropBytes
                && (PropertyBlob.Read(lvPropBytes, out _) is not { } propBlob
                    || propBlob.OpaqueSections != 0
                    || propBlob.Maps.Any(m =>
                        m.Kind != PropertySectionKind.ObjectValues
                        && !(m.Kind == PropertySectionKind.ColumnValues
                             && srcDef.Columns.Any(c => string.Equals(c.Name, m.MapName, StringComparison.OrdinalIgnoreCase)))));
            if (srcDef.Columns.Count == 0
                || HasComplexOrCalculatedColumn(source)
                || hasUnrecordedLvProps)
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    $"table '{source.Object.Name}' has dropped/altered columns (Columns={srcDef.Columns.Count}, MaxColumns={srcDef.MaxColumns}) combined with complex/calculated columns or unrecorded MR2 LvProp sections (not recorded)",
                    "NotModelled.CompactDroppedColumns");
            }
            int prevColId = -1;
            for (int i = 0; i < srcDef.Columns.Count; i++)
            {
                if (srcDef.Columns[i].ColumnId <= prevColId)
                {
                    return CompactResult.Fail(
                        CompactFailureKind.NotModelled,
                        $"table '{source.Object.Name}' has dropped/altered columns with non-monotonic ColumnId {srcDef.Columns[i].ColumnId} at ordinal {i} (not recorded)",
                        "NotModelled.CompactDroppedColumns");
                }
                prevColId = srcDef.Columns[i].ColumnId;
            }
        }
        ColumnDescriptor? srcAutoCol = srcDef.Columns.FirstOrDefault(c => c.IsAutoNumber && c.TypeCode == NativeTypes.Long);
        if (srcAutoCol is not null && srcDef.AutoNumberIncrement != 1)
        {
            return CompactResult.Fail(
                CompactFailureKind.NotModelled,
                $"table '{source.Object.Name}' has AutoNumberIncrement={srcDef.AutoNumberIncrement} (only increment 1 is recorded for CompactDatabase)",
                "NotModelled.CompactAutoNumberIncrement");
        }
        if (!allowCalculatedMemo
            && srcDef.Columns.Any(c => c.CalculatedResultType == NativeTypes.Memo
                || (ScalarCodecs.IsCalculated(c, d.Payload) && (c.TypeCode == NativeTypes.Memo || srcDef.LongValueMaps.Any(m => m.PhysicalNumber == c.PhysicalNumber)))))
        {
            return CompactResult.Fail(
                CompactFailureKind.NotModelled,
                $"table '{source.Object.Name}' has a Calculated Memo column (CompactDatabase of Calculated Memo is recorded only for plaintext Ace2010 -> Ace2010)",
                "NotModelled.CompactCalculatedMemo");
        }

        // Update TypeInfo ONLY on Text and Memo columns; non-Text/Memo columns keep their original source TypeInfo
        // (verified on evidence/r-q51-codecs-props-compact/compact-dstlocale-spanish-accdb page 41:
        //  ID and V keep 0x0409, K becomes 0x040A).
        // When a table's columns are not in 0..N-1 PhysicalNumber order (for example ACCDB hidden complex flat tables
        // f_*_Tags, f_*_Att, f_*_VersionHistory_* and VersionHistory host tables), ACE 16 renumbers PhysicalNumber to
        // match column ordinal order 0..N-1, recomputes VariableIndex (count of preceding variable columns) and
        // FixedOffset (cumulative bytes of preceding non-Boolean fixed columns) in ordinal order, preserves ColumnId,
        // and remaps PhysicalIndex column references and LvalColumnMaps accordingly (R-REBUILD-1, R-COMPLEX-1, II-06;
        // evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator c152f0be3f.a1,
        // evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb d1d4396056.a1,
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr 354891b4ce.a1).
        bool renumberColumns = hasDroppedColumns;
        if (!renumberColumns)
        {
            for (int i = 0; i < srcDef.Columns.Count; i++)
            {
                if (srcDef.Columns[i].PhysicalNumber != i)
                {
                    renumberColumns = true;
                    break;
                }
            }
        }

        ColumnSpec[] colSpecs = new ColumnSpec[srcDef.Columns.Count];
        Dictionary<int, ushort>? oldPhysToNewPhys = renumberColumns ? new Dictionary<int, ushort>(srcDef.Columns.Count) : null;
        ushort targetVariableColumns = (ushort)srcDef.VariableColumns;
        if (renumberColumns)
        {
            ushort varCount = 0;
            ushort fixedOff = 0;
            for (int i = 0; i < srcDef.Columns.Count; i++)
            {
                ColumnDescriptor c = srcDef.Columns[i];
                if (!oldPhysToNewPhys!.TryAdd(c.PhysicalNumber, (ushort)i))
                {
                    return CompactResult.Fail(
                        CompactFailureKind.Malformed,
                        $"table '{source.Object.Name}' has duplicate PhysicalNumber {c.PhysicalNumber}");
                }
                ushort newVarIdx = varCount;
                if (!c.IsFixed)
                {
                    varCount++;
                }
                ushort newFixedOff = 0;
                if (c.IsFixed && !c.IsMaskBoolean)
                {
                    int fixedWidth = NativeTypes.FixedWidth(c.TypeCode) ?? c.Length;
                    newFixedOff = fixedOff;
                    if (fixedWidth < 0 || (uint)fixedOff + (uint)fixedWidth > ushort.MaxValue)
                    {
                        return CompactResult.Fail(
                            CompactFailureKind.Malformed,
                            $"table '{source.Object.Name}' fixed column offset overflows UInt16 at column '{c.Name}'");
                    }
                    fixedOff = (ushort)(fixedOff + fixedWidth);
                }
                // Preserve source ColumnId on compact (evidence/r-q83-ready-gate/compact-dropped-and-altered-columns-accdb
                // 2c3936be79.a1 Slots already has 0..4; evidence/r-ado-stream-record-adox/compact-3page-250col-tabledef-accdb
                // ca6689ca40.a1 Wide250 preserves 0..49, 51..149, 151..249 across 3-page compact with dropped C050/C150).
                colSpecs[i] = new ColumnSpec(
                    c.Name,
                    c.TypeCode,
                    (ushort)i,
                    newVarIdx,
                    (ushort)c.ColumnId,
                    // Update TypeInfo on ordinary Text columns and non-zero Memo columns; preserve TypeInfo=0 on
                    // Calculated columns (SchemaWriter: TypeInfo=0) and DAO/VersionHistory Memo columns.
                    !ScalarCodecs.IsCalculated(c, d.Payload) && (c.TypeCode == NativeTypes.Text || (c.TypeCode == NativeTypes.Memo && c.TypeInfo != 0)) ? sortTypeInfo : c.TypeInfo,
                    c.Flags,
                    c.ExtendedFlags,
                    newFixedOff,
                    (ushort)c.Length);
            }
            if (hasDroppedColumns)
            {
                if (varCount > srcDef.VariableColumns)
                {
                    return CompactResult.Fail(
                        CompactFailureKind.Malformed,
                        $"table '{source.Object.Name}' live variable column count {varCount} exceeds TableDef VariableColumns={srcDef.VariableColumns}");
                }
                targetVariableColumns = varCount;
            }
            else if (varCount != srcDef.VariableColumns)
            {
                return CompactResult.Fail(
                    CompactFailureKind.Malformed,
                    $"table '{source.Object.Name}' variable column count {varCount} does not match TableDef VariableColumns={srcDef.VariableColumns}");
            }
        }
        else
        {
            for (int i = 0; i < srcDef.Columns.Count; i++)
            {
                ColumnDescriptor c = srcDef.Columns[i];
                colSpecs[i] = new ColumnSpec(
                    c.Name,
                    c.TypeCode,
                    (ushort)c.PhysicalNumber,
                    (ushort)c.VariableIndex,
                    (ushort)c.ColumnId,
                    // Update TypeInfo on ordinary Text columns and non-zero Memo columns; preserve TypeInfo=0 on
                    // Calculated columns (SchemaWriter: TypeInfo=0) and DAO/VersionHistory Memo columns.
                    !ScalarCodecs.IsCalculated(c, d.Payload) && (c.TypeCode == NativeTypes.Text || (c.TypeCode == NativeTypes.Memo && c.TypeInfo != 0)) ? sortTypeInfo : c.TypeInfo,
                    c.Flags,
                    c.ExtendedFlags,
                    (ushort)c.FixedOffset,
                    (ushort)c.Length);
            }
        }

        // Identify LVAL columns in the same order as source LongValueMaps (or LVAL-backed columns), remapping
        // PhysicalNumber when columns were renumbered to ordinal order.
        ushort[] lvalPhysCols;
        if (srcDef.LongValueMaps.Count > 0)
        {
            lvalPhysCols = new ushort[srcDef.LongValueMaps.Count];
            for (int i = 0; i < srcDef.LongValueMaps.Count; i++)
            {
                ushort srcPhys = srcDef.LongValueMaps[i].PhysicalNumber;
                if (renumberColumns)
                {
                    if (!oldPhysToNewPhys!.TryGetValue(srcPhys, out ushort mappedPhys))
                    {
                        return hasDroppedColumns
                            ? CompactResult.Fail(
                                CompactFailureKind.NotModelled,
                                $"table '{source.Object.Name}' LVAL map references dropped PhysicalNumber {srcPhys} (not recorded)",
                                "NotModelled.CompactDroppedColumns")
                            : CompactResult.Fail(
                                CompactFailureKind.Malformed,
                                $"table '{source.Object.Name}' LVAL map references unknown PhysicalNumber {srcPhys}");
                    }
                    lvalPhysCols[i] = mappedPhys;
                }
                else
                {
                    lvalPhysCols[i] = srcPhys;
                }
            }
        }
        else
        {
            var inferredLval = new List<ushort>();
            for (int i = 0; i < srcDef.Columns.Count; i++)
            {
                if (srcDef.Columns[i].UsesLongValueStorage
                    || srcDef.Columns[i].CalculatedResultType == NativeTypes.Memo)
                {
                    inferredLval.Add(colSpecs[i].PhysicalNumber);
                }
            }
            lvalPhysCols = [.. inferredLval];
        }

        // Reorder logical & physical indexes alphabetically by name (LogicalNumber 0..N-1, PhysicalNumber 0..M-1)
        // matching ACE compact output (r-q51-codecs-props-compact/compact-accdb-to-accdb page 41: IX_K = 0, PK_T = 1).
        LogicalIndex[] orderedLogical = [.. srcDef.LogicalIndexes.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase)];
        var physOldToNew = new Dictionary<int, int>();
        var orderedPhysical = new List<PhysicalIndex>(srcDef.PhysicalIndexes.Count);
        foreach (LogicalIndex li in orderedLogical)
        {
            if (!physOldToNew.ContainsKey(li.PhysicalNumber))
            {
                physOldToNew[li.PhysicalNumber] = orderedPhysical.Count;
                orderedPhysical.Add(srcDef.PhysicalIndexes[li.PhysicalNumber]);
            }
        }
        for (int p = 0; p < srcDef.PhysicalIndexes.Count; p++)
        {
            if (!physOldToNew.ContainsKey(p))
            {
                physOldToNew[p] = orderedPhysical.Count;
                orderedPhysical.Add(srcDef.PhysicalIndexes[p]);
            }
        }

        var remappedPhysicalColumns = new IReadOnlyList<IndexColumn>[orderedPhysical.Count];
        for (int pIdx = 0; pIdx < orderedPhysical.Count; pIdx++)
        {
            IReadOnlyList<IndexColumn> srcCols = orderedPhysical[pIdx].Columns;
            if (!renumberColumns)
            {
                remappedPhysicalColumns[pIdx] = srcCols;
                continue;
            }
            var mappedCols = new IndexColumn[srcCols.Count];
            for (int cIdx = 0; cIdx < srcCols.Count; cIdx++)
            {
                IndexColumn ic = srcCols[cIdx];
                if (!oldPhysToNewPhys!.TryGetValue(ic.PhysicalNumber, out ushort mappedColPhys))
                {
                    return CompactResult.Fail(
                        CompactFailureKind.Malformed,
                        $"table '{source.Object.Name}' physical index {pIdx} references unknown PhysicalNumber {ic.PhysicalNumber}");
                }
                mappedCols[cIdx] = ic with { PhysicalNumber = mappedColPhys };
            }
            remappedPhysicalColumns[pIdx] = mappedCols;
        }

        // Allocate TableDef page and UsageMap page first (exact ACE allocation order).
        uint tdefPage = AllocatePage(pages, d);
        uint mapPage = AllocatePage(pages, d);

        // Compute usage map slot layout:
        //   Slot 0: data owned
        //   Slot 1: data free
        //   Slots 2 .. 2+2*L-1: LVAL (owned, free) per LVAL column
        //   Slots 2+2*L .. 2+2*L+P-1: physical index owned maps
        var lvalMapSpecs = new LvalColumnMapSpec[lvalPhysCols.Length];
        for (int i = 0; i < lvalPhysCols.Length; i++)
        {
            lvalMapSpecs[i] = new LvalColumnMapSpec(
                lvalPhysCols[i],
                new RowLocator(mapPage, (byte)(2 + (i * 2))),
                new RowLocator(mapPage, (byte)(3 + (i * 2))));
        }

        // Build provisional TableDefinition so RowEncoder uses the exact target column metadata.
        var provisionalPhys = orderedPhysical.Select((p, idx) => new PhysicalIndexSpec(
            remappedPhysicalColumns[idx],
            new RowLocator(mapPage, (byte)(2 + (lvalPhysCols.Length * 2) + idx)),
            RootPage: 0,
            p.Flags,
            EntryCount: 0,
            UniqueEntryCount: 0,
            ExtendedFlags: dstIsAccdb ? p.ExtendedFlags : (byte)0)).ToArray();

        bool hasFkToRemap = false;
        var logicalOldToNew = new Dictionary<uint, uint>(orderedLogical.Length);
        var provisionalLog = new LogicalIndexSpec[orderedLogical.Length];
        for (int i = 0; i < orderedLogical.Length; i++)
        {
            LogicalIndex li = orderedLogical[i];
            logicalOldToNew[(uint)li.Number] = (uint)i;
            if (li.RelatedTable != 0)
            {
                hasFkToRemap = true;
            }
            provisionalLog[i] = new LogicalIndexSpec(
                li.Name,
                LogicalNumber: (uint)i,
                PhysicalNumber: (uint)physOldToNew[li.PhysicalNumber],
                li.IndexType,
                li.RelatedTableType,
                li.RelatedIndex,
                li.RelatedTable,
                li.UpdateAction,
                li.DeleteAction);
        }

        var provisionalSpec = new TableDefSpec(
            TableType: srcDef.TableType,
            RowCount: (uint)source.Rows.Count,
            AutoNumber: 0,
            MaxColumns: hasDroppedColumns ? (ushort)colSpecs.Length : (ushort)srcDef.MaxColumns,
            VariableColumns: targetVariableColumns,
            OwnedMap: new RowLocator(mapPage, 0),
            FreeMap: new RowLocator(mapPage, 1),
            Columns: colSpecs,
            PhysicalIndexes: provisionalPhys,
            LogicalIndexes: provisionalLog,
            LvalColumnMaps: lvalMapSpecs,
            AutoNumberIncrement: srcDef.AutoNumberIncrement);

        int provisionalLen = TableDefEncoder.EncodedLength(provisionalSpec, d);
        int tdefPageCount = TableDefEncoder.RequiredPageCount(provisionalLen, d);
        if (tdefPageCount > 1)
        {
            // BUG-HRV-144; evidence/r-q84-ready-gate/compact-and-alter-multipage-tabledef-accdb (8615c973d3.a1),
            // evidence/r-q114-engine-edges/compact-multipage-tdef-and-calcmemo-accdb (3786ef449a.a1 WideT: 2 pages),
            // and evidence/r-ado-stream-record-adox/compact-3page-250col-tabledef-accdb (ca6689ca40.a1 Wide250: 3 pages,
            // 8,855 bytes = 4096 + 4088 + 671, final continuation free = 3409):
            // >=2-page ACCDB -> ACCDB ordinary TableDefs compact across RequiredPageCount continuation pages.
            bool admittedMultiPage = srcIsAccdb
                && dstIsAccdb
                && srcDef.Segments.Count >= 2
                && tdefPageCount >= 2
                && srcDef.TableType == 0x4E
                && !CatalogObjectClassifier.IsComplexBackingTableName(source.Object.Name)
                && provisionalLen > d.PageSize;
            if (!admittedMultiPage)
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    $"table '{source.Object.Name}' TableDef ({provisionalLen} bytes, {tdefPageCount} pages) exceeds single-page limit (only ACCDB->ACCDB ordinary multi-page TableDefs are recorded)",
                    "NotModelled.CompactMultiPageTableDef");
            }
        }
        uint[] tdefPageNumbers = new uint[tdefPageCount];
        tdefPageNumbers[0] = tdefPage;
        for (int i = 1; i < tdefPageCount; i++)
        {
            tdefPageNumbers[i] = AllocatePage(pages, d);
        }
        byte[][] tdefPages = [.. tdefPageNumbers.Select(p => pages[(int)p])];
        TableDefEncoder.EncodePages(tdefPages, tdefPageNumbers, provisionalSpec, d);
        TableDefinition targetDef = DecodeTableDefPages(tdefPages, tdefPageNumbers, d);

        // Write live rows (allocating LVAL pages on demand before data pages, matching ACE page order)
        // and track AutoNumber max + row locators for index building.
        var lvalWriters = lvalPhysCols.ToDictionary(phys => (int)phys, _ => new LvalColumnWriter());
        var dataPages = new List<uint>();
        var dataFreePages = new List<uint>();
        var placedRows = new List<(SourceRawRow Row, RowId Id)>(source.Rows.Count);

        ColumnDescriptor? autoCol = targetDef.Columns.FirstOrDefault(c => c.IsAutoNumber && c.TypeCode == NativeTypes.Long);
        bool hasAutoValue = false;
        int maxAuto = 0;

        IReadOnlyList<SourceRawRow> rowsToWrite;
        if (renumberColumns)
        {
            var remappedRows = new List<SourceRawRow>(source.Rows.Count);
            foreach (SourceRawRow srcRow in source.Rows)
            {
                var remappedFields = new Dictionary<int, SourceFieldData>(srcRow.FieldsByPhysicalNumber.Count);
                foreach (KeyValuePair<int, SourceFieldData> kv in srcRow.FieldsByPhysicalNumber)
                {
                    if (oldPhysToNewPhys!.TryGetValue(kv.Key, out ushort mappedPhys))
                    {
                        remappedFields[mappedPhys] = kv.Value;
                    }
                }
                remappedRows.Add(new SourceRawRow(remappedFields));
            }
            rowsToWrite = remappedRows;
        }
        else
        {
            rowsToWrite = source.Rows;
        }

        uint currentDataPage = 0;
        for (int rIdx = 0; rIdx < rowsToWrite.Count; rIdx++)
        {
            SourceRawRow srcRow = rowsToWrite[rIdx];
            EncodedField[] encoded = EncodeRowFields(targetDef, srcRow, lvalWriters, pages, d);
            if (!RowEncoder.TryEncode(targetDef, encoded, d, out byte[]? rowBytes, out string? rowFail))
            {
                return CompactResult.Fail(
                    CompactFailureKind.NotModelled,
                    $"table '{source.Object.Name}' row {rIdx}: {rowFail}",
                    "NotModelled.CompactOverflowRow");
            }

            if (autoCol is not null && srcRow.FieldsByPhysicalNumber.TryGetValue(autoCol.PhysicalNumber, out SourceFieldData af) && !af.IsNull && af.RawBytes is { Length: >= 4 })
            {
                int val = BinaryPrimitives.ReadInt32LittleEndian(af.RawBytes);
                if (!hasAutoValue || val > maxAuto)
                {
                    maxAuto = val;
                    hasAutoValue = true;
                }
            }

            byte slot;
            if (currentDataPage == 0 || !DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out _))
            {
                currentDataPage = AllocatePage(pages, d);
                DataPages.Initialize(pages[(int)currentDataPage], tdefPage, d);
                dataPages.Add(currentDataPage);
                if (!DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out string? appendFail))
                {
                    return CompactResult.Fail(CompactFailureKind.Malformed, $"table '{source.Object.Name}' row {rIdx}: {appendFail}");
                }
            }
            placedRows.Add((srcRow, new RowId(currentDataPage, slot)));
        }

        // Data pages that still have free space go into FreeMap (matches ACE compact-accdb-to-accdb pages 42 & 47).
        foreach (uint dp in dataPages)
        {
            if (DataPageHasFreeSpace(pages[(int)dp], d))
            {
                dataFreePages.Add(dp);
            }
        }

        // Compute AutoNumber header value:
        // If table has an AutoNumber column: max live value when live rows > 0, else 0 (so next insert gets max+1 or 1)
        // (RB-CLEAN; evidence/r-q51-codecs-props-compact/compact-accdb-to-accdb page 41: rows 1..5 -> AutoNumber=5;
        //  evidence/r-cplx-rebuild/compact-counters: empty table resets AutoNumber to 0).
        // If table has NO AutoNumber column: preserve 0 (or source AutoNumber if none).
        uint newAutoNumber = autoCol is not null
            ? (hasAutoValue ? unchecked((uint)maxAuto) : 0u)
            : 0u;

        // Compute ComplexAutoNumber header value (TDEF+28):
        // evidence/r-q79-ready-gate/compact-complex-autonumber-discriminator (c152f0be3f.a1):
        // ACCDB -> ACCDB: T0 (empty, src=0) -> 0; populated complex tables (T1 1->2, T2 2->3, TGap 3->4, TTailDel 3->4,
        // TMulti 2->3) advance to src_ComplexAutoNumber + 1 even when the highest row was deleted.
        uint newComplexAutoNumber;
        if (srcDef.ComplexAutoNumber == 0)
        {
            newComplexAutoNumber = 0u;
        }
        else if (!dstIsAccdb)
        {
            return CompactResult.Fail(
                CompactFailureKind.NotModelled,
                $"table '{source.Object.Name}' has ComplexAutoNumber={srcDef.ComplexAutoNumber} when compacting to Jet 4 MDB (not recorded)",
                "NotModelled.CompactComplexAutoNumberToJet4");
        }
        else if (source.Rows.Count == 0 || !srcDef.Columns.Any(c => c.TypeCode == ComplexColumnTypeCode))
        {
            // R-REBUILD-1, R-COMPLEX-1, II-06 (evidence/r-q80-ready-gate/compact-complex-all-deleted-rows-accdb
            // d1d4396056.a1; evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb a2871bf4f5.a1
            // p4-compact page 41): ACCDB -> ACCDB resets ComplexAutoNumber (TDEF+28) to 0 whenever the table has
            // 0 live rows (TAllDel 3->0, TAllDelWhere 3->0, TEmptyAfterEmptyInsert 2->0) or 0 remaining complex
            // (0x12) columns (T2 2->0 after dropping Extra and Tags2).
            newComplexAutoNumber = 0u;
        }
        else if (srcDef.ComplexAutoNumber == uint.MaxValue)
        {
            return CompactResult.Fail(
                CompactFailureKind.Malformed,
                $"table '{source.Object.Name}' ComplexAutoNumber overflows UInt32");
        }
        else
        {
            newComplexAutoNumber = srcDef.ComplexAutoNumber + 1u;
        }

        // Build each physical index in order and collect its owned pages + (EntryCount, UniqueEntryCount).
        var finalPhys = new PhysicalIndexSpec[orderedPhysical.Count];
        var indexOwnedPages = new List<uint[]>(orderedPhysical.Count);
        for (int pIdx = 0; pIdx < orderedPhysical.Count; pIdx++)
        {
            PhysicalIndex phys = targetDef.PhysicalIndexes[pIdx];
            CompactResult? ixFail = BuildPhysicalIndex(
                targetDef, phys, placedRows, targetSort, pages, tdefPage, d,
                out uint rootPage, out uint[] owned, out uint entryCount, out uint uniqueCount);
            if (ixFail is not null)
            {
                return ixFail;
            }
            indexOwnedPages.Add(owned);
            finalPhys[pIdx] = provisionalPhys[pIdx] with
            {
                RootPage = rootPage,
                EntryCount = entryCount,
                UniqueEntryCount = uniqueCount,
            };
        }

        // Write UsageMap page slots: [dataOwned, dataFree, lval0Owned, lval0Free, ..., ix0Owned, ...].
        var mapSlots = new List<uint[]>(2 + (lvalPhysCols.Length * 2) + indexOwnedPages.Count)
        {
            dataPages.ToArray(),
            dataFreePages.ToArray(),
        };
        foreach (ushort physCol in lvalPhysCols)
        {
            LvalColumnWriter lw = lvalWriters[physCol];
            mapSlots.Add([.. lw.OwnedPages]);
            mapSlots.Add([.. lw.FreePages(pages, d)]);
        }
        mapSlots.AddRange(indexOwnedPages);

        if (!TryWriteFlexibleUsageMapPage(pages[(int)mapPage], mapSlots, pages, d, out string? mapFail))
        {
            return CompactResult.Fail(CompactFailureKind.NotModelled, mapFail!, "NotModelled.CompactUsageMap");
        }

        // Finalize TableDef page with final RowCount, AutoNumber, ComplexAutoNumber, and index roots/counts.
        TableDefSpec finalSpec = provisionalSpec with
        {
            RowCount = (uint)source.Rows.Count,
            AutoNumber = newAutoNumber,
            ComplexAutoNumber = newComplexAutoNumber,
            PhysicalIndexes = finalPhys,
        };
        TableDefEncoder.EncodePages(tdefPages, tdefPageNumbers, finalSpec, d);

        built = new BuiltUserTable(tdefPage, tdefPageNumbers, finalSpec, hasFkToRemap, logicalOldToNew);
        return null;
    }

    private static TableDefinition DecodeTableDefPages(byte[][] tdefPages, uint[] tdefPageNumbers, FormatDescriptor d)
    {
        if (tdefPages.Length == 1)
        {
            return NewDatabaseSynthesizer.DecodeSinglePageTableDef(tdefPages[0], tdefPageNumbers[0], d);
        }
        TableDefSegmentView? stream = TableDefSegmentView.Open(
            tdefPageNumbers[0],
            p =>
            {
                for (int i = 0; i < tdefPageNumbers.Length; i++)
                {
                    if (tdefPageNumbers[i] == p)
                    {
                        return (ReadOnlyMemory<byte>)tdefPages[i];
                    }
                }
                return null;
            },
            d,
            tdefPageNumbers.Length,
            out string? streamFailure);
        if (stream is null)
        {
            throw new InvalidOperationException($"Synthesized multi-page TableDef at page {tdefPageNumbers[0]} failed segment open: {streamFailure}");
        }
        TableDefinition? def = TableDefDecoder.Decode(stream, tdefPageNumbers[0], d, out string? decodeFailure);
        return def ?? throw new InvalidOperationException($"Synthesized multi-page TableDef at page {tdefPageNumbers[0]} failed decode: {decodeFailure}");
    }

    private static EncodedField[] EncodeRowFields(
        TableDefinition targetDef,
        SourceRawRow srcRow,
        Dictionary<int, LvalColumnWriter> lvalWriters,
        List<byte[]> pages,
        FormatDescriptor d)
    {
        var encoded = new EncodedField[targetDef.Columns.Count];
        for (int i = 0; i < targetDef.Columns.Count; i++)
        {
            ColumnDescriptor col = targetDef.Columns[i];
            if (!srcRow.FieldsByPhysicalNumber.TryGetValue(col.PhysicalNumber, out SourceFieldData f) || f.IsNull)
            {
                encoded[i] = EncodedField.Null;
            }
            else if (col.IsMaskBoolean)
            {
                encoded[i] = EncodedField.OfBoolean(f.Boolean);
            }
            else if (col.UsesLongValueStorage || f.IsLvalPayload)
            {
                byte[] payload = f.RawBytes ?? [];
                encoded[i] = EncodedField.OfBytes(lvalWriters[col.PhysicalNumber].Write(payload, pages, d));
            }
            else
            {
                encoded[i] = EncodedField.OfBytes(f.RawBytes ?? []);
            }
        }
        return encoded;
    }

    private sealed class LvalColumnWriter
    {
        private uint _currentPage;
        private uint _chainTick = 1;
        public List<uint> OwnedPages { get; } = [];
        private readonly HashSet<uint> _chainedPages = [];

        public byte[] Write(ReadOnlySpan<byte> payload, List<byte[]> pages, FormatDescriptor d)
        {
            if (payload.Length <= LongValuePlan.InlinePayloadMax)
            {
                return LongValuePlan.EncodeInline(payload);
            }
            if (payload.Length <= LongValuePlan.SingleRowPayloadMax)
            {
                byte slot;
                if (_currentPage == 0 || !DataPages.TryAppendRow(pages[(int)_currentPage], payload, d, out slot, out _, lval: true))
                {
                    _currentPage = AllocatePage(pages, d);
                    InitializeLvalPage(pages[(int)_currentPage], d);
                    OwnedPages.Add(_currentPage);
                    if (!DataPages.TryAppendRow(pages[(int)_currentPage], payload, d, out slot, out string? fail, lval: true))
                    {
                        throw new InvalidOperationException($"LVAL row of {payload.Length} bytes did not fit a fresh LVAL page: {fail}");
                    }
                }
                return LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)payload.Length, new RowLocator(_currentPage, slot), stamp: 0);
            }

            // Chained LVAL (> 3816 bytes): allocate one LVAL page per chunk of up to 4072 bytes.
            int chunkCount = (payload.Length + LongValuePlan.ChainChunkPayloadMax - 1) / LongValuePlan.ChainChunkPayloadMax;
            uint[] chunkPages = new uint[chunkCount];
            for (int c = 0; c < chunkCount; c++)
            {
                uint p = AllocatePage(pages, d);
                InitializeLvalPage(pages[(int)p], d);
                OwnedPages.Add(p);
                _chainedPages.Add(p);
                chunkPages[c] = p;
            }
            uint stamp = _chainTick++;
            BinaryPrimitives.WriteUInt32LittleEndian(pages[(int)chunkPages[0]].AsSpan(8), stamp);

            for (int c = 0; c < chunkCount; c++)
            {
                int offset = c * LongValuePlan.ChainChunkPayloadMax;
                int len = Math.Min(LongValuePlan.ChainChunkPayloadMax, payload.Length - offset);
                byte[] chunkRow = new byte[4 + len];
                if (c + 1 < chunkCount)
                {
                    new RowLocator(chunkPages[c + 1], 0).Encode(chunkRow.AsSpan(0, 4));
                }
                payload.Slice(offset, len).CopyTo(chunkRow.AsSpan(4));
                if (!DataPages.TryAppendRow(pages[(int)chunkPages[c]], chunkRow, d, out _, out string? fail, lval: true))
                {
                    throw new InvalidOperationException($"Chained LVAL chunk did not fit fresh LVAL page: {fail}");
                }
            }
            return LongValuePlan.EncodeReference(LongValueForm.Chain, (uint)payload.Length, new RowLocator(chunkPages[0], 0), stamp);
        }

        public List<uint> FreePages(List<byte[]> pages, FormatDescriptor d)
        {
            var free = new List<uint>();
            foreach (uint p in OwnedPages)
            {
                if (!_chainedPages.Contains(p) && LvalPageHasFreeSpace(pages[(int)p], d))
                {
                    free.Add(p);
                }
            }
            return free;
        }
    }

    private static void InitializeLvalPage(Span<byte> page, FormatDescriptor d) =>
        DataPages.InitializeLval(page, stamp: 0, d);

    private static bool LvalPageHasFreeSpace(ReadOnlySpan<byte> page, FormatDescriptor d)
    {
        int free = (int)d.DataPage.FreeCount.Read(page);
        int count = (int)d.DataPage.RowCount.Read(page);
        return free >= 32 && count < 255;
    }

    private static bool SystemDataPageHasFreeSpace(ReadOnlySpan<byte> page, FormatDescriptor d)
    {
        int free = (int)d.DataPage.FreeCount.Read(page);
        int count = (int)d.DataPage.RowCount.Read(page);
        return free >= 32 && count < 255;
    }

    // R-FMT-2 / RowWriter.FreeMapJoinsAbove (2040 B) & r-q63-ready-gate 0185fad55b.a1 TBig P48 (p50=80 out, p51=2432 in):
    // user-table data pages built during compaction join FreeMap only when free space exceeds 2,040 bytes.
    private static bool DataPageHasFreeSpace(ReadOnlySpan<byte> page, FormatDescriptor d)
    {
        int free = (int)d.DataPage.FreeCount.Read(page);
        int count = (int)d.DataPage.RowCount.Read(page);
        return free > 2040 && count < 255;
    }

    // -------------------------------------------------------------------------
    // Physical index B-tree builder (single-leaf and multi-level interior)
    // -------------------------------------------------------------------------

    private static CompactResult? BuildPhysicalIndex(
        TableDefinition table,
        PhysicalIndex phys,
        IReadOnlyList<(SourceRawRow Row, RowId Id)> placedRows,
        TextSortOrder targetSort,
        List<byte[]> pages,
        uint ownerTdefPage,
        FormatDescriptor d,
        out uint rootPage,
        out uint[] ownedPages,
        out uint entryCount,
        out uint uniqueEntryCount)
    {
        rootPage = 0;
        ownedPages = [];
        entryCount = 0;
        uniqueEntryCount = 0;

        bool ignoreNulls = (phys.Flags & 0x02) != 0;
        var colByPhys = table.Columns.ToDictionary(c => c.PhysicalNumber);

        var rawEntries = new List<(byte[] Key, byte[] FullEntry)>(placedRows.Count);
        byte[] colScratch = AllocateSingleFieldKeyScratch(phys.Columns, colByPhys, targetSort);
        Span<byte> finalKeyBuf = stackalloc byte[IndexKeys.MaxUnshortenedKey];

        foreach ((SourceRawRow row, RowId rowId) in placedRows)
        {
            if (ignoreNulls && AllIndexColumnsNull(phys.Columns, colByPhys, row))
            {
                continue;
            }
            if (!TryEncodeCompositeIndexKey(
                phys.Columns,
                colByPhys,
                row,
                targetSort,
                ref colScratch,
                finalKeyBuf,
                out int finalKeyLen,
                out CompactResult? encFail))
            {
                return encFail;
            }
            byte[] keyBytes = finalKeyBuf[..finalKeyLen].ToArray();
            byte[] fullEntry = new byte[finalKeyLen + 4];
            keyBytes.CopyTo(fullEntry, 0);
            NewDatabaseSynthesizer.WriteLeafTrailer(fullEntry.AsSpan(finalKeyLen), rowId.Page, rowId.Row);
            rawEntries.Add((keyBytes, fullEntry));
        }

        // Sort entries by full stored bytes (key + big-endian RowId trailer).
        rawEntries.Sort(static (a, b) => IndexKeys.Compare(a.FullEntry, b.FullEntry));

        entryCount = (uint)rawEntries.Count;
        uint distinct = 0;
        for (int i = 0; i < rawEntries.Count; i++)
        {
            if (i == 0 || !rawEntries[i].Key.AsSpan().SequenceEqual(rawEntries[i - 1].Key))
            {
                distinct++;
            }
        }
        uniqueEntryCount = distinct;

        BuildIndexBTreeFromEntries(
            [.. rawEntries.Select(e => e.FullEntry)],
            ownerTdefPage,
            pages,
            d,
            out rootPage,
            out ownedPages);
        return null;
    }

    private static bool AllIndexColumnsNull(
        IReadOnlyList<IndexColumn> ixCols,
        Dictionary<int, ColumnDescriptor> colByPhys,
        SourceRawRow row)
    {
        foreach (IndexColumn ic in ixCols)
        {
            if (row.FieldsByPhysicalNumber.TryGetValue(ic.PhysicalNumber, out SourceFieldData f) && !f.IsNull)
            {
                return false;
            }
        }
        return true;
    }

    internal static SourceFieldData GetFieldOrNull(SourceRawRow row, int physicalNumber) =>
        row.FieldsByPhysicalNumber.TryGetValue(physicalNumber, out SourceFieldData f)
            ? f
            : new SourceFieldData(IsNull: true, false, null, false);

    internal static byte[] AllocateSingleFieldKeyScratch(
        IReadOnlyList<IndexColumn> ixCols,
        Dictionary<int, ColumnDescriptor> colByPhys,
        TextSortOrder targetSort)
    {
        int maxField = 4096;
        int maxTextPayload = Math.Max(
            Math.Max(SortDescriptors.GeneralLegacy.MaxPayloadBytes, SortDescriptors.General.MaxPayloadBytes),
            LocaleTextKeys.MaxPayloadBytes());
        if (SortDescriptors.For(targetSort, out _) is { } sortDesc)
        {
            maxTextPayload = Math.Max(maxTextPayload, sortDesc.MaxPayloadBytes);
        }

        foreach (IndexColumn ic in ixCols)
        {
            if (!colByPhys.TryGetValue(ic.PhysicalNumber, out ColumnDescriptor? col))
            {
                continue;
            }
            if (IndexKeys.IsText(col.TypeCode))
            {
                maxField = Math.Max(maxField, 1 + maxTextPayload);
            }
            else if (col.TypeCode == NativeTypes.Binary)
            {
                maxField = Math.Max(maxField, IndexKeys.ChunkedFieldBytes(Math.Max(col.Length, 1)));
            }
            else if (IndexKeys.CodecFor(col, out _, ic.Ascending) is { } scalarCodec)
            {
                maxField = Math.Max(maxField, scalarCodec.MaxFieldBytes);
            }
        }
        return new byte[maxField];
    }

    /// <summary>
    /// Encode a single-column or composite index key incrementally using a reusable single-column scratch buffer
    /// and streaming CRC digest matching <see cref="IndexKeys.FinishComposite"/> bit-for-bit (II-05 §6),
    /// preventing buffer overflow on multi-column <c>Text(255)</c> keys.
    /// </summary>
    internal static bool TryEncodeCompositeIndexKey(
        IReadOnlyList<IndexColumn> ixCols,
        Dictionary<int, ColumnDescriptor> colByPhys,
        SourceRawRow row,
        TextSortOrder targetSort,
        ref byte[] colScratch,
        Span<byte> dest510,
        out int finalLength,
        out CompactResult? failure)
    {
        finalLength = 0;
        failure = null;
        if (dest510.Length < IndexKeys.MaxUnshortenedKey)
        {
            failure = CompactResult.Fail(CompactFailureKind.Malformed, "composite key destination buffer shorter than 510 bytes");
            return false;
        }

        bool isComposite = ixCols.Count > 1;
        var acc = new CompositeKeyAccumulator();
        foreach (IndexColumn ic in ixCols)
        {
            if (!colByPhys.TryGetValue(ic.PhysicalNumber, out ColumnDescriptor? col))
            {
                failure = CompactResult.Fail(CompactFailureKind.Malformed, $"index column physical#{ic.PhysicalNumber} missing from TableDef");
                return false;
            }
            SourceFieldData f = GetFieldOrNull(row, col.PhysicalNumber);
            if (!f.IsNull && col.TypeCode == NativeTypes.Binary && f.RawBytes is { Length: > 0 } binBytes)
            {
                int needed = IndexKeys.ChunkedFieldBytes(binBytes.Length);
                if (colScratch.Length < needed)
                {
                    colScratch = new byte[needed];
                }
            }
            if (!TryEncodeIndexField(col, f, ic.Ascending, targetSort, colScratch, out int written, out failure, isCompositeIndex: isComposite))
            {
                return false;
            }
            acc.Append(dest510, colScratch.AsSpan(0, written));
        }

        finalLength = acc.Finish(dest510);
        return true;
    }

    private struct CompositeKeyAccumulator
    {
        private ushort _crc;
        private int _totalLength;

        public void Append(Span<byte> outPrefix510, ReadOnlySpan<byte> chunk)
        {
            for (int i = 0; i < chunk.Length; i++)
            {
                byte b = chunk[i];
                if (_totalLength < IndexKeys.MaxUnshortenedKey)
                {
                    outPrefix510[_totalLength] = b;
                }
                else
                {
                    if (_totalLength == IndexKeys.MaxUnshortenedKey)
                    {
                        FeedCrc(outPrefix510[IndexKeys.RetainedPrefix]);
                        FeedCrc(outPrefix510[IndexKeys.RetainedPrefix + 1]);
                    }
                    FeedCrc(b);
                }
                _totalLength++;
            }
        }

        public int Finish(Span<byte> outPrefix510)
        {
            if (_totalLength <= IndexKeys.MaxUnshortenedKey)
            {
                return _totalLength;
            }
            outPrefix510[IndexKeys.RetainedPrefix] = (byte)(_crc & 0xFF);
            outPrefix510[IndexKeys.RetainedPrefix + 1] = (byte)(_crc >> 8);
            return IndexKeys.MaxUnshortenedKey;
        }

        private void FeedCrc(byte b)
        {
            ushort r = _crc;
            for (int bit = 7; bit >= 0; bit--)
            {
                bool high = (r & 0x8000) != 0;
                r = (ushort)((r << 1) | ((b >> bit) & 1));
                if (high)
                {
                    r ^= 0x8005;
                }
            }
            _crc = r;
        }
    }

    internal static bool TryEncodeIndexField(
        ColumnDescriptor col,
        SourceFieldData field,
        bool ascending,
        TextSortOrder targetSort,
        Span<byte> dest,
        out int written,
        out CompactResult? failure,
        bool isCompositeIndex = false)
    {
        written = 0;
        failure = null;

        if (field.IsNull)
        {
            if (dest.IsEmpty)
            {
                failure = CompactResult.Fail(CompactFailureKind.Malformed, $"insufficient key buffer for NULL field '{col.Name}'");
                return false;
            }
            dest[0] = ascending ? (byte)0x00 : (byte)0xFF;
            written = 1;
            return true;
        }

        if (IndexKeys.IsText(col.TypeCode))
        {
            ReadOnlySpan<byte> raw = field.RawBytes ?? [];
            bool allowCompressed = FieldDecoder.AllowCompressedText(col, raw, field.LvalForm);
            TextDecode decoded = TextCodec.Decode(raw, allowCompressed: allowCompressed);
            if (!decoded.Succeeded)
            {
                failure = CompactResult.Fail(CompactFailureKind.Malformed, $"corrupt or truncated text value in column '{col.Name}': {decoded.Failure}");
                return false;
            }
            string text = decoded.Text!;
            if (SortDescriptors.For(targetSort, out _) is { } generalSort)
            {
                var codec = new FieldKeyCodec(col.TypeCode, generalSort);
                if (!IndexKeys.TryWriteField(dest, codec, ascending, KeyValue.OfText(text.AsMemory()), out written))
                {
                    failure = CompactResult.Fail(CompactFailureKind.Malformed, $"failed to encode index text key for '{col.Name}'");
                    return false;
                }
                return true;
            }
            if (!NewDatabaseSynthesizer.TryEncodeLocaleTextKey(targetSort, text, ascending, dest, out written))
            {
                failure = CompactResult.Fail(
                    CompactFailureKind.SortOrderNotModelled,
                    $"text key encoding in sort order {targetSort} for value in column '{col.Name}' is not recorded",
                    "NotModelled.SortOrder");
                return false;
            }
            return true;
        }

        if (IndexKeys.CodecFor(col, out KeyCodecRefusal refusal, ascending) is not { } scalarCodec)
        {
            failure = CompactResult.Fail(
                CompactFailureKind.NotModelled,
                $"index key codec for column '{col.Name}' (type 0x{col.TypeCode:X2}, {(ascending ? "ASC" : "DESC")}): {refusal}",
                "NotModelled.CompactIndexCodec");
            return false;
        }

        if (!TryMakeKeyValue(col, field, out KeyValue kv))
        {
            failure = CompactResult.Fail(
                CompactFailureKind.Malformed,
                $"corrupt or truncated fixed-width index value for column '{col.Name}' (type 0x{col.TypeCode:X2}, length {field.RawBytes?.Length ?? 0})");
            return false;
        }
        if (col.TypeCode == NativeTypes.Binary && kv.Kind == KeyValueKind.Bytes && kv.Bytes.Length == 0 && (!ascending || isCompositeIndex))
        {
            // evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb (39636e482a.a1, after-emptybin-dml-close,
            // page 45 IX_B) records [0x7F] for ascending single-column 0-byte VARBINARY; descending and composite 0-byte
            // Binary index keys have no retained record and stay refused as NotModelled matching IndexKeys/RowWriter.
            failure = CompactResult.Fail(
                CompactFailureKind.NotModelled,
                $"0-byte Binary index key for column '{col.Name}' ({(ascending ? "ASC" : "DESC")}{(isCompositeIndex ? ", composite" : "")}) is not recorded",
                "NotModelled.CompactEmptyBinaryIndexKey");
            return false;
        }
        if (!IndexKeys.TryWriteField(dest, scalarCodec, ascending, kv, out written))
        {
            failure = CompactResult.Fail(CompactFailureKind.Malformed, $"failed to encode index key for column '{col.Name}'");
            return false;
        }
        return true;
    }

    private static bool TryMakeKeyValue(ColumnDescriptor col, SourceFieldData field, out KeyValue value)
    {
        if (field.IsNull)
        {
            value = KeyValue.Null;
            return true;
        }
        if (col.IsMaskBoolean)
        {
            value = new KeyValue(KeyValueKind.Boolean, Boolean: field.Boolean);
            return true;
        }
        byte[] b = field.RawBytes ?? [];
        switch (col.TypeCode)
        {
            case NativeTypes.Boolean:
                if (b.Length < 1) { value = default; return false; }
                value = new KeyValue(KeyValueKind.Boolean, Boolean: b[0] != 0);
                return true;
            case NativeTypes.Byte:
                if (b.Length < 1) { value = default; return false; }
                value = new KeyValue(KeyValueKind.Integer, Integer: b[0]);
                return true;
            case NativeTypes.Integer:
                if (b.Length < 2) { value = default; return false; }
                value = new KeyValue(KeyValueKind.Integer, Integer: BinaryPrimitives.ReadInt16LittleEndian(b));
                return true;
            case NativeTypes.Long or NativeTypes.Complex:
                if (b.Length < 4) { value = default; return false; }
                value = new KeyValue(KeyValueKind.Integer, Integer: BinaryPrimitives.ReadInt32LittleEndian(b));
                return true;
            case NativeTypes.BigInt:
                if (b.Length < 8) { value = default; return false; }
                value = new KeyValue(KeyValueKind.Integer, Integer: BinaryPrimitives.ReadInt64LittleEndian(b));
                return true;
            case NativeTypes.Currency:
                if (b.Length < 8) { value = default; return false; }
                value = new KeyValue(KeyValueKind.ScaledCurrency, Integer: BinaryPrimitives.ReadInt64LittleEndian(b));
                return true;
            case NativeTypes.Single:
                if (b.Length < 4) { value = default; return false; }
                value = new KeyValue(KeyValueKind.FloatBits, Bits: BinaryPrimitives.ReadUInt32LittleEndian(b));
                return true;
            case NativeTypes.Double or NativeTypes.DateTime:
                if (b.Length < 8) { value = default; return false; }
                value = new KeyValue(KeyValueKind.FloatBits, Bits: BinaryPrimitives.ReadUInt64LittleEndian(b));
                return true;
            case NativeTypes.Numeric:
                if (!TryDecodeStoredNumeric(b, col.NumericScale, out NativeDecimal dec)) { value = default; return false; }
                value = KeyValue.OfNumeric(dec);
                return true;
            case NativeTypes.Guid:
                if (b.Length != 16) { value = default; return false; }
                value = KeyValue.OfBytes(b);
                return true;
            case NativeTypes.ExtendedDateTime:
                if (b.Length != 42) { value = default; return false; }
                value = KeyValue.OfBytes(b);
                return true;
            case NativeTypes.Binary:
                value = KeyValue.OfBytes(b);
                return true;
            default:
                value = default;
                return false;
        }
    }

    private static bool TryDecodeStoredNumeric(ReadOnlySpan<byte> raw, byte scale, out NativeDecimal value)
    {
        // Jet/ACE 17-byte stored NUMERIC: byte 0 sign (0x80 negative, 0x00 positive),
        // followed by four u32LE words ordered high-to-low (hi, midHi, midLo, lo) (II-04 §3.5).
        if (raw.Length < 17)
        {
            value = default;
            return false;
        }
        bool negative = (raw[0] & 0x80) != 0;
        uint w3 = BinaryPrimitives.ReadUInt32LittleEndian(raw[1..]);
        uint w2 = BinaryPrimitives.ReadUInt32LittleEndian(raw[5..]);
        uint w1 = BinaryPrimitives.ReadUInt32LittleEndian(raw[9..]);
        uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(raw[13..]);
        ulong upper = ((ulong)w3 << 32) | w2;
        ulong lower = ((ulong)w1 << 32) | w0;
        value = new NativeDecimal(negative, new UInt128(upper, lower), scale);
        return true;
    }

    private static void BuildIndexBTreeFromEntries(
        IReadOnlyList<byte[]> sortedEntries,
        uint ownerTdefPage,
        List<byte[]> pages,
        FormatDescriptor d,
        out uint rootPage,
        out uint[] ownedPages,
        uint? fixedSingleRootPage = null)
    {
        var owned = new List<uint>();

        // Empty index -> single empty leaf.
        if (sortedEntries.Count == 0)
        {
            uint leaf = fixedSingleRootPage ?? AllocatePage(pages, d);
            IndexPages.InitializeLeaf(pages[(int)leaf], ownerTdefPage, d);
            owned.Add(leaf);
            rootPage = leaf;
            ownedPages = [.. owned];
            return;
        }

        // Pack entries across one or more leaf pages (leaf fits up to EntryAreaBytes = 3616 B).
        // When an insertion overflows with prefix=0, ACE compresses with CommonPrefix: if it then fits,
        // packing continues under that prefix; otherwise the full leaf is finalized with CommonPrefix(current)
        // and a new leaf starts at prefix=0 (non-overflowing final leaf stays prefix=0; 0185fad55b fr-040C P53/P54/P55).
        int maxArea = d.IndexPage.EntryAreaBytes;
        var leafGroups = new List<(List<byte[]> Entries, int Prefix)>();
        var current = new List<byte[]>();
        int rawSum = 0;
        int currentPrefix = 0;
        foreach (byte[] entry in sortedEntries)
        {
            if (current.Count == 0)
            {
                current.Add(entry);
                rawSum = entry.Length;
                currentPrefix = 0;
                continue;
            }

            int nextPrefix = currentPrefix > 0
                ? Math.Min(currentPrefix, current[0].AsSpan(0, currentPrefix).CommonPrefixLength(entry))
                : 0;
            int usedWithEntry = rawSum + entry.Length - nextPrefix * current.Count;
            if (usedWithEntry <= maxArea)
            {
                current.Add(entry);
                rawSum += entry.Length;
                currentPrefix = nextPrefix;
                continue;
            }

            if (currentPrefix == 0)
            {
                int commonAll = Math.Min(IndexPages.CommonPrefix(current), current[0].AsSpan().CommonPrefixLength(entry));
                if (commonAll > 0 && rawSum + entry.Length - commonAll * current.Count <= maxArea)
                {
                    current.Add(entry);
                    rawSum += entry.Length;
                    currentPrefix = commonAll;
                    continue;
                }
                currentPrefix = IndexPages.CommonPrefix(current);
            }

            leafGroups.Add((current, currentPrefix));
            current = [entry];
            rawSum = entry.Length;
            currentPrefix = 0;
        }
        if (current.Count > 0)
        {
            leafGroups.Add((current, currentPrefix));
        }

        if (leafGroups.Count == 1)
        {
            uint leaf = fixedSingleRootPage ?? AllocatePage(pages, d);
            IndexPages.InitializeLeaf(pages[(int)leaf], ownerTdefPage, d);
            if (!IndexPages.TryWriteEntries(pages[(int)leaf], leafGroups[0].Entries, leafGroups[0].Prefix, d, out string? fail))
            {
                throw new InvalidOperationException($"Single-leaf index write failed: {fail}");
            }
            owned.Add(leaf);
            rootPage = leaf;
            ownedPages = [.. owned];
            return;
        }

        // Multi-leaf index: allocate root before leaves when dynamic (0185fad55b P52 root, P53.. leaves),
        // then allocate/write leaves, link peers, and build interior levels up to the root.
        uint? rootSlot = fixedSingleRootPage ?? AllocatePage(pages, d);
        var levelChildren = new List<(uint Page, byte[] MaxEntry)>(leafGroups.Count);
        for (int i = 0; i < leafGroups.Count; i++)
        {
            uint lp = AllocatePage(pages, d);
            IndexPages.InitializeLeaf(pages[(int)lp], ownerTdefPage, d);
            if (!IndexPages.TryWriteEntries(pages[(int)lp], leafGroups[i].Entries, leafGroups[i].Prefix, d, out string? fail))
            {
                throw new InvalidOperationException($"Multi-leaf index write failed: {fail}");
            }
            owned.Add(lp);
            levelChildren.Add((lp, leafGroups[i].Entries[^1]));
        }
        for (int i = 0; i < levelChildren.Count; i++)
        {
            uint prev = i > 0 ? levelChildren[i - 1].Page : 0;
            uint next = i + 1 < levelChildren.Count ? levelChildren[i + 1].Page : 0;
            IndexPages.SetPeers(pages[(int)levelChildren[i].Page], prev, next, d);
        }

        int level = 1;
        while (levelChildren.Count > 1)
        {
            var nextLevel = new List<(uint Page, byte[] MaxEntry)>();
            int idx = 0;
            while (idx < levelChildren.Count)
            {
                var interiorEntries = new List<byte[]>();
                int intUsed = 0;
                int start = idx;
                // Each child except the tail child contributes an interior entry (MaxEntry + 4-byte child page).
                // Avoid leaving a single orphan child for the next interior page (an interior page must have >= 1 entry).
                while (idx + 1 < levelChildren.Count)
                {
                    byte[] ie = IndexPages.InteriorEntry(levelChildren[idx].MaxEntry, levelChildren[idx].Page);
                    if (interiorEntries.Count > 0 && intUsed + ie.Length > maxArea)
                    {
                        break;
                    }
                    // If taking this child would leave exactly 1 child for the next interior page and we already have >= 1 entry,
                    // peek whether the next child's entry would also fit; if not, stop one earlier so the final page gets 2 children.
                    if (interiorEntries.Count > 0 && idx + 2 < levelChildren.Count)
                    {
                        int nextLen = levelChildren[idx + 1].MaxEntry.Length + 4;
                        if (idx + 3 == levelChildren.Count && intUsed + ie.Length + nextLen > maxArea)
                        {
                            break;
                        }
                    }
                    interiorEntries.Add(ie);
                    intUsed += ie.Length;
                    idx++;
                }
                uint tailChild = levelChildren[idx].Page;
                byte[] groupMax = levelChildren[idx].MaxEntry;
                idx++;

                bool isFinalRoot = start == 0 && idx == levelChildren.Count;
                uint intPage = isFinalRoot && rootSlot is { } fixedRoot
                    ? fixedRoot
                    : AllocatePage(pages, d);
                IndexPages.InitializeLeaf(pages[(int)intPage], ownerTdefPage, d);
                if (!IndexPages.TryMakeInterior(pages[(int)intPage], interiorEntries, tailChild, level, d, out string? fail))
                {
                    throw new InvalidOperationException($"Interior index page build failed: {fail}");
                }
                owned.Add(intPage);
                nextLevel.Add((intPage, groupMax));
            }
            if (nextLevel.Count > 1)
            {
                for (int i = 0; i < nextLevel.Count; i++)
                {
                    uint prev = i > 0 ? nextLevel[i - 1].Page : 0;
                    uint next = i + 1 < nextLevel.Count ? nextLevel[i + 1].Page : 0;
                    IndexPages.SetPeers(pages[(int)nextLevel[i].Page], prev, next, d);
                }
            }
            levelChildren = nextLevel;
            level++;
        }

        rootPage = levelChildren[0].Page;
        ownedPages = [.. owned];
    }

    // -------------------------------------------------------------------------
    // System tables rebuild: MSysQueries, MSysRelationships, MSysComplexColumns,
    // MSysCompactError, MSysACEs, MSysObjects
    // -------------------------------------------------------------------------

    private static CompactResult? RebuildMSysQueries(
        TableDefinition srcDef,
        List<SourceRawRow> srcRows,
        Dictionary<int, int> idMap,
        List<byte[]> pages,
        TextSortOrder targetSort,
        uint sortTypeInfo,
        FormatDescriptor d)
    {
        TableDefSpec baseSpec = NewDatabaseSynthesizer.MSysQueriesSpec(sortTypeInfo);
        TableDefEncoder.Encode(pages[4], baseSpec, d);
        if (srcRows.Count == 0)
        {
            NewDatabaseSynthesizer.WriteUsageMapPage(pages[11], d, [], [], [], [], [12]);
            IndexPages.InitializeLeaf(pages[12], owner: 4, d);
            return null;
        }

        TableDefinition dstDef = NewDatabaseSynthesizer.DecodeSinglePageTableDef(pages[4], 4, d);
        if (!TryBuildSourceColumnNameMap(srcDef, "MSysQueries", out Dictionary<string, ColumnDescriptor> srcColByName, out string? colFail)
            || !TryGetRequiredColumn(srcColByName, "MSysQueries", "ObjectId", out ColumnDescriptor srcObjCol, out colFail)
            || !TryGetRequiredColumn(srcColByName, "MSysQueries", "Attribute", out ColumnDescriptor srcAttrCol, out colFail))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, colFail!);
        }

        int RemappedObjectId(SourceRawRow r)
        {
            if (r.FieldsByPhysicalNumber.TryGetValue(srcObjCol.PhysicalNumber, out SourceFieldData f)
                && !f.IsNull && f.RawBytes is { Length: >= 4 })
            {
                int oldId = BinaryPrimitives.ReadInt32LittleEndian(f.RawBytes);
                return idMap.TryGetValue(oldId, out int remapped) ? remapped : oldId;
            }
            return int.MaxValue;
        }

        int CompactAttributeRank(SourceRawRow r)
        {
            if (r.FieldsByPhysicalNumber.TryGetValue(srcAttrCol.PhysicalNumber, out SourceFieldData f)
                && !f.IsNull && f.RawBytes is { Length: >= 1 })
            {
                return f.RawBytes[0] switch
                {
                    0x00 => 0,
                    0xFF => 1,
                    var b => 2 + b,
                };
            }
            return int.MaxValue;
        }

        // ACE CompactDatabase writes MSysQueries rows grouped by ObjectId in [0x00, 0xFF, ascending Attribute] order
        // (evidence/r-cat-1/create-accdb-queries-compacted 07064241ab31).
        List<SourceRawRow> orderedRows = [.. srcRows.OrderBy(RemappedObjectId).ThenBy(CompactAttributeRank)];

        var lvalWriters = new Dictionary<int, LvalColumnWriter>
        {
            [dstDef.Columns.Single(c => c.Name == "Expression").PhysicalNumber] = new(),
        };
        var dataPages = new List<uint>();
        var placed = new List<(SourceRawRow Row, RowId Id)>(orderedRows.Count);
        uint currentDataPage = 0;

        foreach (SourceRawRow srcRow in orderedRows)
        {
            // Remap columns by name from source MSysQueries into target MSysQueries physical numbers, remapping ObjectId.
            var mappedFields = new Dictionary<int, SourceFieldData>(dstDef.Columns.Count);
            foreach (ColumnDescriptor dstCol in dstDef.Columns)
            {
                if (srcColByName.TryGetValue(dstCol.Name, out ColumnDescriptor? srcCol)
                    && srcRow.FieldsByPhysicalNumber.TryGetValue(srcCol.PhysicalNumber, out SourceFieldData f))
                {
                    if (dstCol.Name == "ObjectId" && !f.IsNull && f.RawBytes is { Length: >= 4 })
                    {
                        int oldId = BinaryPrimitives.ReadInt32LittleEndian(f.RawBytes);
                        int newId = idMap.TryGetValue(oldId, out int remapped) ? remapped : oldId;
                        byte[] idBytes = new byte[4];
                        BinaryPrimitives.WriteInt32LittleEndian(idBytes, newId);
                        mappedFields[dstCol.PhysicalNumber] = f with { RawBytes = idBytes };
                    }
                    else
                    {
                        mappedFields[dstCol.PhysicalNumber] = f;
                    }
                }
            }
            var remappedRow = new SourceRawRow(mappedFields);
            EncodedField[] encoded = EncodeRowFields(dstDef, remappedRow, lvalWriters, pages, d);
            if (!RowEncoder.TryEncode(dstDef, encoded, d, out byte[]? rowBytes, out string? fail))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysQueries row encode failed: {fail}");
            }
            byte slot;
            if (currentDataPage == 0 || !DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out _))
            {
                currentDataPage = AllocatePage(pages, d);
                DataPages.Initialize(pages[(int)currentDataPage], owner: 4, d);
                dataPages.Add(currentDataPage);
                if (!DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out string? appendFail))
                {
                    return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysQueries append failed: {appendFail}");
                }
            }
            placed.Add((remappedRow, new RowId(currentDataPage, slot)));
        }

        // Rebuild index 0 (ObjectIdAttribute) rooted at page 12.
        PhysicalIndex phys0 = dstDef.PhysicalIndexes[0];
        var dstColsByPhys = dstDef.Columns.ToDictionary(c => c.PhysicalNumber);
        var entries = new List<(byte[] Key, byte[] Full)>(placed.Count);
        byte[] colScratch = AllocateSingleFieldKeyScratch(phys0.Columns, dstColsByPhys, targetSort);
        Span<byte> finalKeyBuf = stackalloc byte[IndexKeys.MaxUnshortenedKey];
        foreach ((SourceRawRow r, RowId rid) in placed)
        {
            if (!TryEncodeCompositeIndexKey(phys0.Columns, dstColsByPhys, r, targetSort, ref colScratch, finalKeyBuf, out int finalKeyLen, out CompactResult? fail))
            {
                return fail;
            }
            byte[] keyBytes = finalKeyBuf[..finalKeyLen].ToArray();
            byte[] full = new byte[finalKeyLen + 4];
            keyBytes.CopyTo(full, 0);
            NewDatabaseSynthesizer.WriteLeafTrailer(full.AsSpan(finalKeyLen), rid.Page, rid.Row);
            entries.Add((keyBytes, full));
        }
        entries.Sort(static (a, b) => IndexKeys.Compare(a.Full, b.Full));
        uint uniqueCount = CountDistinctKeys(entries);
        BuildIndexBTreeFromEntries([.. entries.Select(e => e.Full)], ownerTdefPage: 4, pages, d, out _, out uint[] ixOwned, fixedSingleRootPage: 12);

        LvalColumnWriter exprLval = lvalWriters.Values.Single();
        List<uint> dataFree = [.. dataPages.Where(p => SystemDataPageHasFreeSpace(pages[(int)p], d))];
        if (!TryWriteFlexibleUsageMapPage(pages[11], [dataPages.ToArray(), dataFree.ToArray(), exprLval.OwnedPages.ToArray(), exprLval.FreePages(pages, d).ToArray(), ixOwned], pages, d, out string? mapFail))
        {
            return CompactResult.Fail(CompactFailureKind.NotModelled, mapFail!, "NotModelled.CompactUsageMap");
        }
        TableDefEncoder.Encode(pages[4], NewDatabaseSynthesizer.MSysQueriesSpec(sortTypeInfo, (uint)srcRows.Count, uniqueCount), d);
        return null;
    }

    private static CompactResult? RebuildMSysRelationships(
        TableDefinition srcDef,
        List<SourceRawRow> srcRows,
        List<byte[]> pages,
        TextSortOrder targetSort,
        uint sortTypeInfo,
        FormatDescriptor d)
    {
        TableDefSpec baseSpec = NewDatabaseSynthesizer.MSysRelationshipsSpec(sortTypeInfo);
        TableDefEncoder.Encode(pages[5], baseSpec, d);
        if (srcRows.Count == 0)
        {
            NewDatabaseSynthesizer.WriteUsageMapPage(pages[13], d, [], [], [14], [15], [16]);
            IndexPages.InitializeLeaf(pages[14], owner: 5, d);
            IndexPages.InitializeLeaf(pages[15], owner: 5, d);
            IndexPages.InitializeLeaf(pages[16], owner: 5, d);
            return null;
        }

        TableDefinition dstDef = NewDatabaseSynthesizer.DecodeSinglePageTableDef(pages[5], 5, d);
        if (!TryBuildSourceColumnNameMap(srcDef, "MSysRelationships", out Dictionary<string, ColumnDescriptor> srcColByName, out string? relColFail))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, relColFail!);
        }
        var noLvals = new Dictionary<int, LvalColumnWriter>();
        var dataPages = new List<uint>();
        var placed = new List<(SourceRawRow Row, RowId Id)>(srcRows.Count);
        uint currentDataPage = 0;

        foreach (SourceRawRow srcRow in srcRows)
        {
            var mappedFields = new Dictionary<int, SourceFieldData>(dstDef.Columns.Count);
            foreach (ColumnDescriptor dstCol in dstDef.Columns)
            {
                if (srcColByName.TryGetValue(dstCol.Name, out ColumnDescriptor? srcCol)
                    && srcRow.FieldsByPhysicalNumber.TryGetValue(srcCol.PhysicalNumber, out SourceFieldData f))
                {
                    mappedFields[dstCol.PhysicalNumber] = f;
                }
            }
            var remappedRow = new SourceRawRow(mappedFields);
            EncodedField[] encoded = EncodeRowFields(dstDef, remappedRow, noLvals, pages, d);
            if (!RowEncoder.TryEncode(dstDef, encoded, d, out byte[]? rowBytes, out string? fail))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysRelationships row encode failed: {fail}");
            }
            byte slot;
            if (currentDataPage == 0 || !DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out _))
            {
                currentDataPage = AllocatePage(pages, d);
                DataPages.Initialize(pages[(int)currentDataPage], owner: 5, d);
                dataPages.Add(currentDataPage);
                if (!DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out string? appendFail))
                {
                    return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysRelationships append failed: {appendFail}");
                }
            }
            placed.Add((remappedRow, new RowId(currentDataPage, slot)));
        }

        uint[] rootPages = [14, 15, 16];
        var ixOwnedAll = new uint[3][];
        var ixUniqueAll = new uint[3];
        var relColsByPhys = dstDef.Columns.ToDictionary(c => c.PhysicalNumber);
        Span<byte> relFinalKeyBuf = stackalloc byte[IndexKeys.MaxUnshortenedKey];
        for (int ixIdx = 0; ixIdx < 3; ixIdx++)
        {
            PhysicalIndex phys = dstDef.PhysicalIndexes[ixIdx];
            var entries = new List<(byte[] Key, byte[] Full)>(placed.Count);
            byte[] colScratch = AllocateSingleFieldKeyScratch(phys.Columns, relColsByPhys, targetSort);
            foreach ((SourceRawRow r, RowId rid) in placed)
            {
                if (!TryEncodeCompositeIndexKey(phys.Columns, relColsByPhys, r, targetSort, ref colScratch, relFinalKeyBuf, out int finalKeyLen, out CompactResult? fail))
                {
                    return fail;
                }
                byte[] keyBytes = relFinalKeyBuf[..finalKeyLen].ToArray();
                byte[] full = new byte[finalKeyLen + 4];
                keyBytes.CopyTo(full, 0);
                NewDatabaseSynthesizer.WriteLeafTrailer(full.AsSpan(finalKeyLen), rid.Page, rid.Row);
                entries.Add((keyBytes, full));
            }
            entries.Sort(static (a, b) => IndexKeys.Compare(a.Full, b.Full));
            ixUniqueAll[ixIdx] = CountDistinctKeys(entries);
            BuildIndexBTreeFromEntries([.. entries.Select(e => e.Full)], ownerTdefPage: 5, pages, d, out _, out ixOwnedAll[ixIdx], fixedSingleRootPage: rootPages[ixIdx]);
        }

        List<uint> dataFree = [.. dataPages.Where(p => SystemDataPageHasFreeSpace(pages[(int)p], d))];
        if (!TryWriteFlexibleUsageMapPage(pages[13], [dataPages.ToArray(), dataFree.ToArray(), ixOwnedAll[0], ixOwnedAll[1], ixOwnedAll[2]], pages, d, out string? mapFail))
        {
            return CompactResult.Fail(CompactFailureKind.NotModelled, mapFail!, "NotModelled.CompactUsageMap");
        }
        TableDefEncoder.Encode(pages[5], NewDatabaseSynthesizer.MSysRelationshipsSpec(sortTypeInfo, (uint)srcRows.Count, ixUniqueAll[0], ixUniqueAll[1], ixUniqueAll[2]), d);
        return null;
    }

    private static CompactResult? RebuildMSysComplexColumns(
        TableDefinition srcDef,
        List<SourceRawRow> srcRows,
        Dictionary<int, int> idMap,
        List<byte[]> pages,
        TextSortOrder targetSort,
        uint sortTypeInfo,
        FormatDescriptor d)
    {
        TableDefSpec baseSpec = NewDatabaseSynthesizer.MSysComplexColumnsSpec(sortTypeInfo);
        TableDefEncoder.Encode(pages[18], baseSpec, d);
        TableDefinition dstDef = NewDatabaseSynthesizer.DecodeSinglePageTableDef(pages[18], 18, d);
        if (!TryBuildSourceColumnNameMap(srcDef, "MSysComplexColumns", out Dictionary<string, ColumnDescriptor> srcColByName, out string? ccColFail))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, ccColFail!);
        }
        var noLvals = new Dictionary<int, LvalColumnWriter>();
        var dataPages = new List<uint>();
        var placed = new List<(SourceRawRow Row, RowId Id)>(srcRows.Count);
        uint currentDataPage = 0;

        foreach (SourceRawRow srcRow in srcRows)
        {
            var mappedFields = new Dictionary<int, SourceFieldData>(dstDef.Columns.Count);
            foreach (ColumnDescriptor dstCol in dstDef.Columns)
            {
                if (srcColByName.TryGetValue(dstCol.Name, out ColumnDescriptor? srcCol)
                    && srcRow.FieldsByPhysicalNumber.TryGetValue(srcCol.PhysicalNumber, out SourceFieldData f))
                {
                    if (dstCol.Name is "ConceptualTableID" or "FlatTableID" or "ComplexTypeObjectID"
                        && !f.IsNull && f.RawBytes is { Length: >= 4 })
                    {
                        int oldId = BinaryPrimitives.ReadInt32LittleEndian(f.RawBytes);
                        int newId = idMap.TryGetValue(oldId, out int remapped) ? remapped : oldId;
                        byte[] idBytes = new byte[4];
                        BinaryPrimitives.WriteInt32LittleEndian(idBytes, newId);
                        mappedFields[dstCol.PhysicalNumber] = f with { RawBytes = idBytes };
                    }
                    else
                    {
                        mappedFields[dstCol.PhysicalNumber] = f;
                    }
                }
            }
            var remappedRow = new SourceRawRow(mappedFields);
            EncodedField[] encoded = EncodeRowFields(dstDef, remappedRow, noLvals, pages, d);
            if (!RowEncoder.TryEncode(dstDef, encoded, d, out byte[]? rowBytes, out string? fail))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysComplexColumns row encode failed: {fail}");
            }
            byte slot;
            if (currentDataPage == 0 || !DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out _))
            {
                currentDataPage = AllocatePage(pages, d);
                DataPages.Initialize(pages[(int)currentDataPage], owner: 18, d);
                dataPages.Add(currentDataPage);
                if (!DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out string? appendFail))
                {
                    return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysComplexColumns append failed: {appendFail}");
                }
            }
            placed.Add((remappedRow, new RowId(currentDataPage, slot)));
        }

        uint[] rootPages = [20, 21, 22];
        var ixOwnedAll = new uint[3][];
        var ixUniqueAll = new uint[3];
        var ccColsByPhys = dstDef.Columns.ToDictionary(c => c.PhysicalNumber);
        Span<byte> ccFinalKeyBuf = stackalloc byte[IndexKeys.MaxUnshortenedKey];
        for (int ixIdx = 0; ixIdx < 3; ixIdx++)
        {
            PhysicalIndex phys = dstDef.PhysicalIndexes[ixIdx];
            var entries = new List<(byte[] Key, byte[] Full)>(placed.Count);
            byte[] colScratch = AllocateSingleFieldKeyScratch(phys.Columns, ccColsByPhys, targetSort);
            foreach ((SourceRawRow r, RowId rid) in placed)
            {
                if (!TryEncodeCompositeIndexKey(phys.Columns, ccColsByPhys, r, targetSort, ref colScratch, ccFinalKeyBuf, out int finalKeyLen, out CompactResult? fail))
                {
                    return fail;
                }
                byte[] keyBytes = ccFinalKeyBuf[..finalKeyLen].ToArray();
                byte[] full = new byte[finalKeyLen + 4];
                keyBytes.CopyTo(full, 0);
                NewDatabaseSynthesizer.WriteLeafTrailer(full.AsSpan(finalKeyLen), rid.Page, rid.Row);
                entries.Add((keyBytes, full));
            }
            entries.Sort(static (a, b) => IndexKeys.Compare(a.Full, b.Full));
            ixUniqueAll[ixIdx] = CountDistinctKeys(entries);
            BuildIndexBTreeFromEntries([.. entries.Select(e => e.Full)], ownerTdefPage: 18, pages, d, out _, out ixOwnedAll[ixIdx], fixedSingleRootPage: rootPages[ixIdx]);
        }

        ColumnDescriptor? complexIdCol = dstDef.Columns.SingleOrDefault(c => c.Name == "ComplexID");
        int maxComplexId = 0;
        if (complexIdCol is not null)
        {
            foreach ((SourceRawRow r, _) in placed)
            {
                int val = ReadInt32(r, complexIdCol);
                if (val > maxComplexId)
                {
                    maxComplexId = val;
                }
            }
        }

        List<uint> dataFree = [.. dataPages.Where(p => SystemDataPageHasFreeSpace(pages[(int)p], d))];
        if (!TryWriteFlexibleUsageMapPage(pages[19], [dataPages.ToArray(), dataFree.ToArray(), ixOwnedAll[0], ixOwnedAll[1], ixOwnedAll[2]], pages, d, out string? mapFail))
        {
            return CompactResult.Fail(CompactFailureKind.NotModelled, mapFail!, "NotModelled.CompactUsageMap");
        }
        TableDefSpec updatedComplexSpec = baseSpec with
        {
            RowCount = (uint)srcRows.Count,
            AutoNumber = unchecked((uint)maxComplexId),
            PhysicalIndexes =
            [
                baseSpec.PhysicalIndexes[0] with { UniqueEntryCount = ixUniqueAll[0] },
                baseSpec.PhysicalIndexes[1] with { UniqueEntryCount = ixUniqueAll[1] },
                baseSpec.PhysicalIndexes[2] with { UniqueEntryCount = ixUniqueAll[2] },
            ],
        };
        TableDefEncoder.Encode(pages[18], updatedComplexSpec, d);
        return null;
    }

    private static uint CountDistinctKeys(IReadOnlyList<(byte[] Key, byte[] Full)> sortedEntries)
    {
        uint distinct = 0;
        for (int i = 0; i < sortedEntries.Count; i++)
        {
            if (i == 0 || !sortedEntries[i].Key.AsSpan().SequenceEqual(sortedEntries[i - 1].Key))
            {
                distinct++;
            }
        }
        return distinct;
    }

    private static CompactResult? WriteMSysCompactErrorTable(List<byte[]> pages, uint sortTypeInfo, FormatDescriptor d, out uint tdefPage)
    {
        // Exact 4-page layout observed on evidence/r-q51-codecs-props-compact/compact-mdb-to-accdb pages 52..55:
        //   tdefPage (52), mapPage (53), lvalPage (54), dataPage (55).
        tdefPage = AllocatePage(pages, d);
        uint mapPage = AllocatePage(pages, d);
        uint lvalPage = AllocatePage(pages, d);
        uint dataPage = AllocatePage(pages, d);

        // Columns: ErrorCode (Long, id=0, var=0), ErrorDescription (Memo, id=1, var=1),
        //          ErrorRecid (Binary 510, id=3, var=3), ErrorTable (Text 510, id=2, var=2).
        var spec = new TableDefSpec(
            TableType: 0x4E,
            RowCount: 1,
            AutoNumber: 0,
            MaxColumns: 4,
            VariableColumns: 4,
            OwnedMap: new RowLocator(mapPage, 0),
            FreeMap: new RowLocator(mapPage, 1),
            Columns:
            [
                new("ErrorCode", NativeTypes.Long, 0, 0, 0, sortTypeInfo, 0x02, 0x00, 0, 4),
                new("ErrorDescription", NativeTypes.Memo, 1, 1, 0, sortTypeInfo, 0x02, 0x00, 0, 0),
                new("ErrorRecid", NativeTypes.Binary, 3, 3, 0, sortTypeInfo, 0x02, 0x00, 0, 510),
                new("ErrorTable", NativeTypes.Text, 2, 2, 0, sortTypeInfo, 0x02, 0x00, 0, 510),
            ],
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: [new LvalColumnMapSpec(1, new RowLocator(mapPage, 2), new RowLocator(mapPage, 3))]);

        TableDefEncoder.Encode(pages[(int)tdefPage], spec, d);
        TableDefinition errDef = NewDatabaseSynthesizer.DecodeSinglePageTableDef(pages[(int)tdefPage], tdefPage, d);

        // LVAL page: UTF-16LE description text (280 bytes = 0x0118).
        InitializeLvalPage(pages[(int)lvalPage], d);
        byte[] descBytes = Encoding.Unicode.GetBytes(MdbToAccdbSecurityErrorDescription);
        if (!DataPages.TryAppendRow(pages[(int)lvalPage], descBytes, d, out byte lvalSlot, out string? lvalFail, lval: true))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysCompactError LVAL write failed: {lvalFail}");
        }

        // Data page: 1 row (-3831, LVAL ref, Null, "MSysACEs").
        DataPages.Initialize(pages[(int)dataPage], tdefPage, d);
        byte[] lvalRef = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)descBytes.Length, new RowLocator(lvalPage, lvalSlot), stamp: 0);
        EncodedField[] rowFields =
        [
            EncodedField.OfBytes(NewDatabaseSynthesizer.EncodeInt32LE(MdbToAccdbSecurityErrorCode)),
            EncodedField.OfBytes(lvalRef),
            EncodedField.Null,
            EncodedField.OfBytes(Encoding.Unicode.GetBytes(MdbToAccdbSecurityErrorTable)),
        ];
        if (!RowEncoder.TryEncode(errDef, rowFields, d, out byte[]? rowBytes, out string? rowFail)
            || !DataPages.TryAppendRow(pages[(int)dataPage], rowBytes!, d, out _, out rowFail))
        {
            return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysCompactError data row write failed: {rowFail}");
        }

        // UsageMap page: slot 0 dataOwned, slot 1 dataFree, slot 2 lvalOwned, slot 3 lvalFree.
        if (!TryWriteFlexibleUsageMapPage(pages[(int)mapPage], [[dataPage], [dataPage], [lvalPage], [lvalPage]], pages, d, out string? mapFail))
        {
            return CompactResult.Fail(CompactFailureKind.NotModelled, mapFail!, "NotModelled.CompactUsageMap");
        }
        return null;
    }

    private static bool TryBuildSourceColumnNameMap(
        TableDefinition table,
        string tableName,
        out Dictionary<string, ColumnDescriptor> columns,
        out string? failure)
    {
        columns = new Dictionary<string, ColumnDescriptor>(table.Columns.Count, StringComparer.Ordinal);
        foreach (ColumnDescriptor col in table.Columns)
        {
            if (!columns.TryAdd(col.Name, col))
            {
                failure = $"{tableName} has duplicate column '{col.Name}'";
                return false;
            }
        }
        failure = null;
        return true;
    }

    private static bool TryGetRequiredColumn(
        Dictionary<string, ColumnDescriptor> columns,
        string tableName,
        string columnName,
        out ColumnDescriptor column,
        out string? failure)
    {
        if (columns.TryGetValue(columnName, out ColumnDescriptor? found))
        {
            column = found;
            failure = null;
            return true;
        }
        column = null!;
        failure = $"{tableName} is missing required column '{columnName}'";
        return false;
    }

    // -------------------------------------------------------------------------
    // Target MSysObjects & MSysACEs assembly
    // -------------------------------------------------------------------------

    private sealed record TargetObjectRow(
        int Id,
        int ParentId,
        string Name,
        short Type,
        ulong DateCreateBits,
        ulong DateUpdateBits,
        int Flags,
        byte[]? OwnerUnmasked,
        byte[]? ConnectPayload,
        byte[]? DatabasePayload,
        byte[]? ForeignNameBytes,
        byte[]? LvPayload,
        byte[]? LvExtraPayload,
        byte[]? LvModulePayload,
        byte[]? LvPropPayload,
        byte[]? RmtInfoLongPayload,
        byte[]? RmtInfoShortBytes);

    private sealed record TargetAceRow(int ObjectId, int Acm, bool Inheritable, byte[] SidUnmasked);

    private static bool TryBuildTargetObjects(
        List<SourceObjectRow> srcObjects,
        Dictionary<int, int> idMap,
        bool srcIsAccdb,
        bool dstIsAccdb,
        bool isMdbToAccdb,
        uint? compactErrorTdefPage,
        ulong creationDateBits,
        string? workingDirectory,
        bool resolveRelativeLinks,
        out List<TargetObjectRow>? dstObjects,
        out string? failure)
    {
        dstObjects = null;
        failure = null;
        var result = new List<TargetObjectRow>(srcObjects.Count + 12);
        var insertedComplex = false;

        foreach (SourceObjectRow src in srcObjects)
        {
            // Drop ACCDB MSysComplex* tables when compacting ACCDB -> Jet 4 MDB.
            if (srcIsAccdb && !dstIsAccdb && AccdbComplexSystemTableIds.Contains(src.Id) && src.Name.StartsWith("MSysComplex", StringComparison.Ordinal))
            {
                continue;
            }

            int newId = idMap.TryGetValue(src.Id, out int mappedId) ? mappedId : src.Id;
            int newParent = idMap.TryGetValue(src.ParentId, out int mappedParent) ? mappedParent : src.ParentId;

            // Resolve relative linked-table Database / Connect paths to full paths during CompactDatabase
            // (evidence/r-def-cat-txn/rb-compact-linked-database), while preserving raw bytes hermetically when
            // resolveRelativeLinks is false (ConservativeRepairer.Salvage, T-PLAT-49).
            byte[]? dbPayload = src.DatabasePayload;
            byte[]? connectPayload = src.ConnectPayload;
            if (resolveRelativeLinks && src.Type == LinkedAccessTableType)
            {
                if (!TryNormalizeLinkedDatabasePayload(dbPayload, workingDirectory, src.DatabaseLvalForm, out dbPayload, out string? dbFail))
                {
                    failure = $"linked table '{src.Name}' Database payload: {dbFail}";
                    return false;
                }
                if (!TryNormalizeLinkedConnectPayload(connectPayload, workingDirectory, src.ConnectLvalForm, out connectPayload, out string? connFail))
                {
                    failure = $"linked table '{src.Name}' Connect payload: {connFail}";
                    return false;
                }
            }

            result.Add(new TargetObjectRow(
                Id: newId,
                ParentId: newParent,
                Name: src.Name,
                Type: src.Type,
                DateCreateBits: src.DateCreateBits,
                DateUpdateBits: src.DateUpdateBits,
                Flags: src.Flags,
                OwnerUnmasked: src.OwnerUnmasked,
                ConnectPayload: connectPayload,
                DatabasePayload: dbPayload,
                ForeignNameBytes: src.ForeignNameBytes,
                LvPayload: src.LvPayload,
                LvExtraPayload: src.LvExtraPayload,
                LvModulePayload: src.LvModulePayload,
                LvPropPayload: src.LvPropPayload,
                RmtInfoLongPayload: src.RmtInfoLongPayload,
                RmtInfoShortBytes: src.RmtInfoShortBytes));

            // On MDB -> ACCDB, insert the 10 ACCDB MSysComplex* system rows immediately after MSysRelationships (Id=5)
            // matching ACE's MSysObjects slot order in compact-mdb-to-accdb page 17.
            if (isMdbToAccdb && !insertedComplex && src.Id == 5)
            {
                AppendAccdbComplexObjectRows(result, creationDateBits);
                insertedComplex = true;
            }
        }

        if (isMdbToAccdb && !insertedComplex)
        {
            AppendAccdbComplexObjectRows(result, creationDateBits);
        }

        if (compactErrorTdefPage is { } errId)
        {
            result.Add(new TargetObjectRow(
                Id: (int)errId,
                ParentId: TablesContainerId,
                Name: "MSysCompactError",
                Type: 1,
                DateCreateBits: creationDateBits,
                DateUpdateBits: creationDateBits,
                Flags: 0,
                OwnerUnmasked: DefaultAdminSecurity.Admin.ToArray(),
                ConnectPayload: null,
                DatabasePayload: null,
                ForeignNameBytes: null,
                LvPayload: null,
                LvExtraPayload: null,
                LvModulePayload: null,
                LvPropPayload: MSysCompactErrorLvProp,
                RmtInfoLongPayload: null,
                RmtInfoShortBytes: null));
        }

        dstObjects = result;
        return true;
    }

    private static void AppendAccdbComplexObjectRows(List<TargetObjectRow> dst, ulong creationDateBits)
    {
        foreach (NewDatabaseSynthesizer.ObjectSeed seed in NewDatabaseSynthesizer.InitialObjects)
        {
            if (!AccdbComplexSystemTableIds.Contains(seed.Id))
            {
                continue;
            }
            dst.Add(new TargetObjectRow(
                Id: seed.Id,
                ParentId: seed.ParentId,
                Name: seed.Name,
                Type: seed.Type,
                DateCreateBits: creationDateBits,
                DateUpdateBits: seed.UpdatePlusOneUlp ? creationDateBits + 1UL : creationDateBits,
                Flags: seed.Flags,
                OwnerUnmasked: seed.PlaintextOwnerSid,
                ConnectPayload: null,
                DatabasePayload: null,
                ForeignNameBytes: null,
                LvPayload: null,
                LvExtraPayload: null,
                LvModulePayload: null,
                LvPropPayload: null,
                RmtInfoLongPayload: null,
                RmtInfoShortBytes: null));
        }
    }

    internal static bool TryNormalizeLinkedDatabasePayload(
        byte[]? payload,
        string? workingDirectory,
        LongValueForm? lvalForm,
        out byte[]? normalized,
        out string? failure)
    {
        normalized = payload;
        failure = null;
        if (payload is null || payload.Length == 0)
        {
            return true;
        }
        // MSysObjects.Database is an uncompressed Memo (ExtendedFlags=0x00): Inline allows compressed FF FE; SingleRow/Chain decode verbatim UTF-16LE (R-FMT-2 feff-*).
        bool allowCompressed = lvalForm is null or LongValueForm.Inline;
        bool wasCompressed = allowCompressed && payload.Length >= 2 && payload[0] == 0xFF && payload[1] == 0xFE;
        TextDecode decoded = TextCodec.Decode(payload, allowCompressed: allowCompressed);
        if (!decoded.Succeeded || decoded.Text is not { } path)
        {
            return true;
        }
        int trimmedEnd = path.Length;
        while (trimmedEnd > 0 && path[trimmedEnd - 1] == '\0')
        {
            trimmedEnd--;
        }
        string cleanPath = path[..trimmedEnd];
        if (!TryResolveLinkedPath(cleanPath, workingDirectory, out string? resolvedPath, out failure))
        {
            return false;
        }
        if (resolvedPath is null)
        {
            return true;
        }
        string full = resolvedPath + path[trimmedEnd..];
        normalized = EncodeNormalizedLinkedPayload(full, wasCompressed);
        return true;
    }

    internal static bool TryNormalizeLinkedConnectPayload(
        byte[]? payload,
        string? workingDirectory,
        LongValueForm? lvalForm,
        out byte[]? normalized,
        out string? failure)
    {
        normalized = payload;
        failure = null;
        if (payload is null || payload.Length == 0)
        {
            return true;
        }
        // MSysObjects.Connect is an uncompressed Memo (ExtendedFlags=0x00): Inline allows compressed FF FE; SingleRow/Chain decode verbatim UTF-16LE (R-FMT-2 feff-*).
        bool allowCompressed = lvalForm is null or LongValueForm.Inline;
        bool wasCompressed = allowCompressed && payload.Length >= 2 && payload[0] == 0xFF && payload[1] == 0xFE;
        TextDecode decoded = TextCodec.Decode(payload, allowCompressed: allowCompressed);
        if (!decoded.Succeeded || decoded.Text is not { } connect)
        {
            return true;
        }

        // Brace-aware scan of ';' parameters (matching ODBC/DAO '{...}' with '}}' escape rules in ConnectStringParser)
        // so ';DATABASE=' inside a braced value like 'PWD={a;DATABASE=rel}' is never matched and braced paths like
        // ';DATABASE={dir;sub\db.accdb}' are not truncated at the inner ';'.
        int pos = 0;
        while (pos < connect.Length)
        {
            if (connect[pos] == ';')
            {
                pos++;
                continue;
            }
            int end = FindConnectSegmentEnd(connect, pos, out int eqOffset, out bool unterminatedBrace);
            if (unterminatedBrace)
            {
                failure = "unterminated braced value in connect string";
                return false;
            }
            if (eqOffset >= 0)
            {
                ReadOnlySpan<char> key = connect.AsSpan(pos, eqOffset - pos).Trim();
                if (key.Equals("DATABASE", StringComparison.OrdinalIgnoreCase))
                {
                    int valStart = eqOffset + 1;
                    int valEnd = end;
                    int pathEnd = valEnd;
                    // Only strip trailing Memo NUL-padding when DATABASE= is the final segment; any '\0' before ';'
                    // is an embedded NUL inside the connect string and must fail Malformed.
                    if (valEnd == connect.Length)
                    {
                        while (pathEnd > valStart && connect[pathEnd - 1] == '\0')
                        {
                            pathEnd--;
                        }
                    }
                    int wsStart = valStart;
                    while (wsStart < pathEnd && connect[wsStart] is ' ' or '\t')
                    {
                        wsStart++;
                    }
                    if (wsStart < pathEnd && connect[wsStart] == '{')
                    {
                        int closeBrace = FindClosingBrace(connect, wsStart, pathEnd);
                        if (closeBrace < 0)
                        {
                            failure = "unterminated braced DATABASE value in connect string";
                            return false;
                        }
                        for (int k = closeBrace + 1; k < pathEnd; k++)
                        {
                            if (connect[k] is not (' ' or '\t'))
                            {
                                failure = $"unexpected character '{connect[k]}' after braced DATABASE value in connect string";
                                return false;
                            }
                        }
                        string unescaped = connect.Substring(wsStart + 1, closeBrace - wsStart - 1).Replace("}}", "}", StringComparison.Ordinal);
                        if (!TryResolveLinkedPath(unescaped, workingDirectory, out string? resolvedBraced, out failure))
                        {
                            return false;
                        }
                        if (resolvedBraced is null)
                        {
                            return true;
                        }
                        string rebraced = "{" + resolvedBraced.Replace("}", "}}", StringComparison.Ordinal) + "}";
                        string updatedBraced = connect[..wsStart] + rebraced + connect[(closeBrace + 1)..];
                        normalized = EncodeNormalizedLinkedPayload(updatedBraced, wasCompressed);
                        return true;
                    }

                    string path = connect[wsStart..pathEnd];
                    if (!TryResolveLinkedPath(path, workingDirectory, out string? resolved, out failure))
                    {
                        return false;
                    }
                    if (resolved is null)
                    {
                        return true;
                    }
                    string formatted = resolved.Contains(';') || resolved.StartsWith('{')
                        ? "{" + resolved.Replace("}", "}}", StringComparison.Ordinal) + "}"
                        : resolved;
                    string updated = connect[..wsStart] + formatted + connect[pathEnd..];
                    normalized = EncodeNormalizedLinkedPayload(updated, wasCompressed);
                    return true;
                }
            }
            pos = end;
        }
        return true;
    }

    private static bool TryResolveLinkedPath(string cleanPath, string? workingDirectory, out string? resolvedPath, out string? failure)
    {
        resolvedPath = null;
        failure = null;
        if (cleanPath.Contains('\0'))
        {
            failure = "linked table path contains an embedded NUL character";
            return false;
        }
        if (string.IsNullOrWhiteSpace(cleanPath))
        {
            return true;
        }
        try
        {
            // Preserve Windows drive-rooted ("C:\...", "C:/...") and UNC ("\\...") Access catalog links
            // even when compacting on POSIX where Path.IsPathRooted does not recognize them.
            if (Path.IsPathRooted(cleanPath) || IsWindowsRootedPath(cleanPath))
            {
                return true;
            }
            string baseDir = string.IsNullOrEmpty(workingDirectory) ? Environment.CurrentDirectory : workingDirectory;
            if (baseDir.Contains('\0'))
            {
                failure = "working directory contains an embedded NUL character";
                return false;
            }
            resolvedPath = Path.GetFullPath(Path.Combine(baseDir, cleanPath));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            failure = $"invalid linked table path: {ex.Message}";
            return false;
        }
    }

    private static bool IsWindowsRootedPath(string path) =>
        (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
        || path.StartsWith(@"\\", StringComparison.Ordinal);

    private static int FindConnectSegmentEnd(string text, int start, out int equalsOffset, out bool unterminatedBrace)
    {
        equalsOffset = -1;
        unterminatedBrace = false;
        int i = start;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == ';')
            {
                return i;
            }
            if (c == '=')
            {
                equalsOffset = i;
                i++;
                break;
            }
            i++;
        }
        if (equalsOffset < 0)
        {
            return text.Length;
        }

        int valueStart = i;
        while (valueStart < text.Length && text[valueStart] is ' ' or '\t')
        {
            valueStart++;
        }
        if (valueStart < text.Length && text[valueStart] == '{')
        {
            int j = valueStart + 1;
            bool inBraces = true;
            while (j < text.Length)
            {
                if (inBraces)
                {
                    if (text[j] == '}')
                    {
                        if (j + 1 < text.Length && text[j + 1] == '}')
                        {
                            j += 2;
                            continue;
                        }
                        inBraces = false;
                    }
                    j++;
                    continue;
                }
                if (text[j] == ';')
                {
                    return j;
                }
                j++;
            }
            unterminatedBrace = inBraces;
            return text.Length;
        }

        int nextSemi = text.IndexOf(';', i);
        return nextSemi < 0 ? text.Length : nextSemi;
    }

    private static int FindClosingBrace(string text, int openBraceIndex, int endExclusive)
    {
        int j = openBraceIndex + 1;
        while (j < endExclusive)
        {
            if (text[j] == '}')
            {
                if (j + 1 < endExclusive && text[j + 1] == '}')
                {
                    j += 2;
                    continue;
                }
                return j;
            }
            j++;
        }
        return -1;
    }

    private static byte[] EncodeNormalizedLinkedPayload(string text, bool wasCompressed)
    {
        // MSysObjects.Database and Connect are uncompressed Memos (ExtendedFlags=0x00): compressed FF FE is only valid
        // for Inline LVALs (<= 64 bytes); SingleRow/Chain LVALs must store verbatim UTF-16LE (R-FMT-2 feff-*).
        if (wasCompressed
            && TextCodec.TryEncode(text, TextCompressionPolicy.CompressIfShorter, out byte[]? encoded, out _)
            && encoded is not null
            && encoded.Length <= LongValuePlan.InlinePayloadMax)
        {
            return encoded;
        }
        return Encoding.Unicode.GetBytes(text);
    }

    private static List<TargetAceRow> BuildTargetAces(
        List<SourceAceRow> srcAces,
        List<TargetObjectRow> dstObjects,
        Dictionary<int, int> idMap,
        bool srcIsAccdb,
        bool dstIsAccdb,
        bool isMdbToAccdb,
        uint? compactErrorTdefPage)
    {
        var result = new List<TargetAceRow>(srcAces.Count + 24);

        // On MDB -> ACCDB, ACE writes the 20 new ACCDB complex-table ACEs FIRST
        // (10 Admin 0x00060000 for [18,23,25,27,29,31,33,35,37,39], then 10 Users 0x00000014)
        // (evidence/r-q51-codecs-props-compact/compact-mdb-to-accdb page 41 slots 0..19).
        if (isMdbToAccdb)
        {
            byte[] sidAdmin = DefaultAdminSecurity.Admin.ToArray();
            byte[] sidUsers = DefaultAdminSecurity.Users.ToArray();
            foreach (int cid in AccdbComplexSystemTableIdOrder)
            {
                result.Add(new TargetAceRow(cid, 0x00060000, false, sidAdmin));
            }
            foreach (int cid in AccdbComplexSystemTableIdOrder)
            {
                result.Add(new TargetAceRow(cid, 0x00000014, false, sidUsers));
            }
        }

        // Group source ACEs by remapped ObjectId (preserving ACE order per object, dropping ACCDB complex ACEs on ACCDB->MDB).
        var byObjectId = new Dictionary<int, List<SourceAceRow>>();
        foreach (SourceAceRow ace in srcAces)
        {
            if (srcIsAccdb && !dstIsAccdb && AccdbComplexSystemTableIds.Contains(ace.ObjectId))
            {
                continue;
            }
            int newObjId = idMap.TryGetValue(ace.ObjectId, out int mapped) ? mapped : ace.ObjectId;
            if (!byObjectId.TryGetValue(newObjId, out List<SourceAceRow>? list))
            {
                list = [];
                byObjectId[newObjId] = list;
            }
            list.Add(ace);
        }

        // Order objects in container-walk order matching ACE's MSysACEs compact layout:
        //   1. Containers (ParentId == 0x0F000000): alphabetical by Name (Databases, Relationships, Tables)
        //   2. For each container in that order, its children sorted alphabetically by Name (OrdinalIgnoreCase)
        //   3. Any remaining objects with ACEs
        // (verified against compact-accdb-to-accdb p51, compact-mdb-to-mdb p28, compact-accdb-to-mdb p28, compact-mdb-to-accdb p41).
        var emitted = new HashSet<int>();
        List<TargetObjectRow> containers = [.. dstObjects
            .Where(o => o.ParentId == ContainersParentId)
            .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)];

        foreach (TargetObjectRow c in containers)
        {
            EmitAcesForObject(c.Id, byObjectId, emitted, result);
        }
        foreach (TargetObjectRow c in containers)
        {
            foreach (TargetObjectRow child in dstObjects
                .Where(o => o.ParentId == c.Id && o.Id != (int)(compactErrorTdefPage ?? uint.MaxValue))
                .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase))
            {
                EmitAcesForObject(child.Id, byObjectId, emitted, result);
            }
        }
        foreach (TargetObjectRow o in dstObjects)
        {
            if (o.Id != (int)(compactErrorTdefPage ?? uint.MaxValue))
            {
                EmitAcesForObject(o.Id, byObjectId, emitted, result);
            }
        }

        // On MDB -> ACCDB, append the 1 Admin ACE for MSysCompactError at the end (ACM 0x000FFFFF, FInheritable = True).
        if (compactErrorTdefPage is { } errId)
        {
            result.Add(new TargetAceRow((int)errId, 0x000FFFFF, true, DefaultAdminSecurity.Admin.ToArray()));
        }

        return result;
    }

    private static void EmitAcesForObject(
        int objectId,
        Dictionary<int, List<SourceAceRow>> byObjectId,
        HashSet<int> emitted,
        List<TargetAceRow> result)
    {
        if (!emitted.Add(objectId) || !byObjectId.TryGetValue(objectId, out List<SourceAceRow>? aces))
        {
            return;
        }
        foreach (SourceAceRow a in aces)
        {
            result.Add(new TargetAceRow(objectId, a.Acm, a.Inheritable, a.SidUnmasked));
        }
    }

    private static CompactResult? WriteMSysAces(
        List<TargetAceRow> aces,
        uint? reservedDataPage,
        List<byte[]> pages,
        uint sortTypeInfo,
        ReadOnlySpan<byte> dstSidKeystream,
        FormatDescriptor d)
    {
        uint distinctObjects = (uint)aces.Select(a => a.ObjectId).Distinct().Count();
        TableDefSpec spec = NewDatabaseSynthesizer.MSysAcesSpec(sortTypeInfo, (uint)aces.Count, distinctObjects);
        TableDefEncoder.Encode(pages[3], spec, d);
        TableDefinition acesDef = NewDatabaseSynthesizer.DecodeSinglePageTableDef(pages[3], 3, d);

        var dataPages = new List<uint>();
        var placed = new List<(int ObjectId, RowId Id)>(aces.Count);
        uint currentDataPage = reservedDataPage ?? AllocatePage(pages, d);
        DataPages.Initialize(pages[(int)currentDataPage], owner: 3, d);
        dataPages.Add(currentDataPage);

        foreach (TargetAceRow ace in aces)
        {
            byte[] maskedSid = XorSid(ace.SidUnmasked, dstSidKeystream);
            EncodedField[] fields =
            [
                EncodedField.OfBytes(NewDatabaseSynthesizer.EncodeInt32LE(ace.Acm)),
                EncodedField.OfBoolean(ace.Inheritable),
                EncodedField.OfBytes(NewDatabaseSynthesizer.EncodeInt32LE(ace.ObjectId)),
                EncodedField.OfBytes(maskedSid),
            ];
            if (!RowEncoder.TryEncode(acesDef, fields, d, out byte[]? rowBytes, out string? fail))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysACEs row encode failed: {fail}");
            }
            byte slot;
            if (!DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out _))
            {
                currentDataPage = AllocatePage(pages, d);
                DataPages.Initialize(pages[(int)currentDataPage], owner: 3, d);
                dataPages.Add(currentDataPage);
                if (!DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out string? appendFail))
                {
                    return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysACEs append failed: {appendFail}");
                }
            }
            placed.Add((ace.ObjectId, new RowId(currentDataPage, slot)));
        }

        // Build MSysACEs ObjectId index rooted at page 10.
        var entries = new List<byte[]>(placed.Count);
        Span<byte> keyBuf = stackalloc byte[IndexKeys.MaxFieldBytes];
        foreach ((int objId, RowId rid) in placed)
        {
            if (!IndexKeys.TryWriteField(keyBuf, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: objId), out int keyLen))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, "MSysACEs ObjectId index key encode failed");
            }
            byte[] full = new byte[keyLen + 4];
            keyBuf[..keyLen].CopyTo(full);
            NewDatabaseSynthesizer.WriteLeafTrailer(full.AsSpan(keyLen), rid.Page, rid.Row);
            entries.Add(full);
        }
        entries.Sort(static (a, b) => IndexKeys.Compare(a, b));
        BuildIndexBTreeFromEntries(entries, ownerTdefPage: 3, pages, d, out _, out uint[] ixOwned, fixedSingleRootPage: 10);

        List<uint> dataFree = [.. dataPages.Where(p => SystemDataPageHasFreeSpace(pages[(int)p], d))];
        if (!TryWriteFlexibleUsageMapPage(pages[9], [dataPages.ToArray(), dataFree.ToArray(), ixOwned], pages, d, out string? mapFail))
        {
            return CompactResult.Fail(CompactFailureKind.NotModelled, mapFail!, "NotModelled.CompactUsageMap");
        }
        return null;
    }

    private static CompactResult? WriteMSysObjects(
        List<TargetObjectRow> objects,
        List<byte[]> pages,
        TextSortOrder targetSort,
        uint sortTypeInfo,
        ReadOnlySpan<byte> dstSidKeystream,
        FormatDescriptor d)
    {
        TableDefSpec spec = NewDatabaseSynthesizer.MSysObjectsSpec(sortTypeInfo, (uint)objects.Count);
        TableDefEncoder.Encode(pages[2], spec, d);
        TableDefinition objectsDef = NewDatabaseSynthesizer.DecodeSinglePageTableDef(pages[2], 2, d);

        // 7 LVAL columns on MSysObjects (from MSysObjectsSpec):
        //   Database=8 (slots 2,3), Connect=9 (slots 4,5), RmtInfoLong=12 (slots 6,7),
        //   Lv=13 (slots 8,9), LvProp=14 (slots 10,11), LvModule=15 (slots 12,13), LvExtra=16 (slots 14,15).
        // Look up by column name from objectsDef and order page-6 slots strictly by OwnedMap.Row (2,4,6,8,10,12,14).
        LvalColumnMapSpec[] lvalMapsBySlot = [.. objectsDef.LongValueMaps.OrderBy(m => m.OwnedMap.Row)];
        var lvalWriters = lvalMapsBySlot.ToDictionary(m => (int)m.PhysicalNumber, _ => new LvalColumnWriter());
        int physConnect = objectsDef.Columns.Single(c => c.Name == "Connect").PhysicalNumber;
        int physDatabase = objectsDef.Columns.Single(c => c.Name == "Database").PhysicalNumber;
        int physLv = objectsDef.Columns.Single(c => c.Name == "Lv").PhysicalNumber;
        int physLvExtra = objectsDef.Columns.Single(c => c.Name == "LvExtra").PhysicalNumber;
        int physLvModule = objectsDef.Columns.Single(c => c.Name == "LvModule").PhysicalNumber;
        int physLvProp = objectsDef.Columns.Single(c => c.Name == "LvProp").PhysicalNumber;
        int physRmtInfoLong = objectsDef.Columns.Single(c => c.Name == "RmtInfoLong").PhysicalNumber;

        var dataPages = new List<uint> { 17u };
        DataPages.Initialize(pages[17], owner: 2, d);
        uint currentDataPage = 17u;
        var placed = new List<(TargetObjectRow Obj, RowId Id)>(objects.Count);

        foreach (TargetObjectRow obj in objects)
        {
            // Column order in MSysObjectsSpec:
            // 0:Connect, 1:Database, 2:DateCreate, 3:DateUpdate, 4:Flags, 5:ForeignName, 6:Id,
            // 7:Lv, 8:LvExtra, 9:LvModule, 10:LvProp, 11:Name, 12:Owner, 13:ParentId,
            // 14:RmtInfoLong, 15:RmtInfoShort, 16:Type.
            EncodedField LvalOrNull(int physCol, byte[]? payload) =>
                payload is null ? EncodedField.Null : EncodedField.OfBytes(lvalWriters[physCol].Write(payload, pages, d));

            EncodedField[] fields =
            [
                LvalOrNull(physConnect, obj.ConnectPayload),
                LvalOrNull(physDatabase, obj.DatabasePayload),
                EncodedField.OfBytes(NewDatabaseSynthesizer.EncodeUInt64LE(obj.DateCreateBits)),
                EncodedField.OfBytes(NewDatabaseSynthesizer.EncodeUInt64LE(obj.DateUpdateBits)),
                EncodedField.OfBytes(NewDatabaseSynthesizer.EncodeInt32LE(obj.Flags)),
                obj.ForeignNameBytes is null ? EncodedField.Null : EncodedField.OfBytes(obj.ForeignNameBytes),
                EncodedField.OfBytes(NewDatabaseSynthesizer.EncodeInt32LE(obj.Id)),
                LvalOrNull(physLv, obj.LvPayload),
                LvalOrNull(physLvExtra, obj.LvExtraPayload),
                LvalOrNull(physLvModule, obj.LvModulePayload),
                LvalOrNull(physLvProp, obj.LvPropPayload),
                EncodedField.OfBytes(Encoding.Unicode.GetBytes(obj.Name)),
                obj.OwnerUnmasked is null ? EncodedField.Null : EncodedField.OfBytes(XorSid(obj.OwnerUnmasked, dstSidKeystream)),
                EncodedField.OfBytes(NewDatabaseSynthesizer.EncodeInt32LE(obj.ParentId)),
                LvalOrNull(physRmtInfoLong, obj.RmtInfoLongPayload),
                obj.RmtInfoShortBytes is null ? EncodedField.Null : EncodedField.OfBytes(obj.RmtInfoShortBytes),
                EncodedField.OfBytes(NewDatabaseSynthesizer.EncodeInt16LE(obj.Type)),
            ];

            if (!RowEncoder.TryEncode(objectsDef, fields, d, out byte[]? rowBytes, out string? fail))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysObjects row '{obj.Name}' encode failed: {fail}");
            }
            byte slot;
            if (!DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out _))
            {
                currentDataPage = AllocatePage(pages, d);
                DataPages.Initialize(pages[(int)currentDataPage], owner: 2, d);
                dataPages.Add(currentDataPage);
                if (!DataPages.TryAppendRow(pages[(int)currentDataPage], rowBytes!, d, out slot, out string? appendFail))
                {
                    return CompactResult.Fail(CompactFailureKind.Malformed, $"MSysObjects append failed: {appendFail}");
                }
            }
            placed.Add((obj, new RowId(currentDataPage, slot)));
        }

        // Index 0 (ParentIdName) rooted at page 7.
        var parentNameEntries = new List<byte[]>(placed.Count);
        int maxNameKeyBytes = 1 + Math.Max(
            Math.Max(SortDescriptors.GeneralLegacy.MaxPayloadBytes, SortDescriptors.General.MaxPayloadBytes),
            LocaleTextKeys.MaxPayloadBytes());
        if (SortDescriptors.For(targetSort, out _) is { } targetSortDesc)
        {
            maxNameKeyBytes = Math.Max(maxNameKeyBytes, 1 + targetSortDesc.MaxPayloadBytes);
        }
        byte[] nameKeyScratch = new byte[Math.Max(4096, maxNameKeyBytes)];
        Span<byte> scalarKeyBuf = stackalloc byte[IndexKeys.MaxFieldBytes];
        Span<byte> finalParentNameBuf = stackalloc byte[IndexKeys.MaxUnshortenedKey];
        foreach ((TargetObjectRow obj, RowId rid) in placed)
        {
            if (!IndexKeys.TryWriteField(scalarKeyBuf, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: obj.ParentId), out int pLen))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, "MSysObjects ParentId key encode failed");
            }
            if (!NewDatabaseSynthesizer.TryEncodeLocaleTextKey(targetSort, obj.Name, ascending: true, nameKeyScratch, out int nLen))
            {
                return CompactResult.Fail(
                    CompactFailureKind.SortOrderNotModelled,
                    $"MSysObjects.Name '{obj.Name}' text key in sort order {targetSort} is not recorded",
                    "NotModelled.SortOrder");
            }
            var acc = new CompositeKeyAccumulator();
            acc.Append(finalParentNameBuf, scalarKeyBuf[..pLen]);
            acc.Append(finalParentNameBuf, nameKeyScratch.AsSpan(0, nLen));
            int keyLen = acc.Finish(finalParentNameBuf);
            byte[] full = new byte[keyLen + 4];
            finalParentNameBuf[..keyLen].CopyTo(full);
            NewDatabaseSynthesizer.WriteLeafTrailer(full.AsSpan(keyLen), rid.Page, rid.Row);
            parentNameEntries.Add(full);
        }
        parentNameEntries.Sort(static (a, b) => IndexKeys.Compare(a, b));
        BuildIndexBTreeFromEntries(parentNameEntries, ownerTdefPage: 2, pages, d, out _, out uint[] ix0Owned, fixedSingleRootPage: 7);

        // Index 1 (Id) rooted at page 8.
        var idEntries = new List<byte[]>(placed.Count);
        foreach ((TargetObjectRow obj, RowId rid) in placed)
        {
            if (!IndexKeys.TryWriteField(scalarKeyBuf, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: obj.Id), out int idLen))
            {
                return CompactResult.Fail(CompactFailureKind.Malformed, "MSysObjects Id key encode failed");
            }
            byte[] full = new byte[idLen + 4];
            scalarKeyBuf[..idLen].CopyTo(full);
            NewDatabaseSynthesizer.WriteLeafTrailer(full.AsSpan(idLen), rid.Page, rid.Row);
            idEntries.Add(full);
        }
        idEntries.Sort(static (a, b) => IndexKeys.Compare(a, b));
        BuildIndexBTreeFromEntries(idEntries, ownerTdefPage: 2, pages, d, out _, out uint[] ix1Owned, fixedSingleRootPage: 8);

        // UsageMap page 6: [dataOwned, dataFree, 7 x (lvalOwned, lvalFree) in OwnedMap.Row order, ix0Owned, ix1Owned].
        List<uint> dataFree = [.. dataPages.Where(p => SystemDataPageHasFreeSpace(pages[(int)p], d))];
        var slots = new List<uint[]>(18) { dataPages.ToArray(), dataFree.ToArray() };
        foreach (LvalColumnMapSpec lvalMap in lvalMapsBySlot)
        {
            LvalColumnWriter lw = lvalWriters[lvalMap.PhysicalNumber];
            slots.Add([.. lw.OwnedPages]);
            slots.Add([.. lw.FreePages(pages, d)]);
        }
        slots.Add(ix0Owned);
        slots.Add(ix1Owned);

        if (!TryWriteFlexibleUsageMapPage(pages[6], slots, pages, d, out string? mapFail))
        {
            return CompactResult.Fail(CompactFailureKind.NotModelled, mapFail!, "NotModelled.CompactUsageMap");
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // Usage-map helpers (inline up to 512 pages, dynamic inline base / type-1 bitmap beyond)
    // -------------------------------------------------------------------------

    private static bool TryWriteFlexibleUsageMapPage(
        Span<byte> mapPage,
        IReadOnlyList<uint[]> slotPages,
        List<byte[]> allPages,
        FormatDescriptor d,
        out string? failure)
    {
        failure = null;
        DataPages.Initialize(mapPage, owner: 0, d);
        foreach (uint[] set in slotPages)
        {
            byte[] decl;
            if (set.Length == 0 || set.Max() < 512)
            {
                decl = MapDeclaration.EncodeInline(0, set, d);
            }
            else
            {
                uint minP = set.Min();
                uint maxP = set.Max();
                uint baseP = minP & ~7u;
                int spanBytes = (int)((maxP - baseP) / 8) + 1;
                if (spanBytes <= MapDeclaration.DefaultInlineBitmapBytes)
                {
                    decl = MapDeclaration.EncodeInline(baseP, set, d, bitmapBytes: MapDeclaration.DefaultInlineBitmapBytes);
                }
                else
                {
                    decl = EncodeType1ReferenceMap(set, allPages, d);
                }
            }
            if (!DataPages.TryAppendRow(mapPage, decl, d, out _, out failure))
            {
                return false;
            }
        }
        return true;
    }

    private static byte[] EncodeType1ReferenceMap(uint[] setPages, List<byte[]> allPages, FormatDescriptor d)
    {
        // Type-1 bitmap pages (BUG-CRB-085): each page (kind 0x05, subtype 0x01) holds 4092 bitmap bytes = 32,736
        // page bits (1 = owned). Declaration is 1 + Math.Max(17, maxBlock + 1) * 4 bytes (minimum 69 bytes matching
        // ACE's 69-byte inline slot width; see PageAllocator.TryPromoteInlineToReference and RowWriter).
        MapRules m = d.Map;
        int bitsPerPage = (d.PageSize - m.BitmapPageBodyOffset) * 8;
        var byBlock = new SortedDictionary<int, byte[]>();
        int maxBlock = 0;
        foreach (uint p in setPages)
        {
            int bIdx = (int)(p / (uint)bitsPerPage);
            if (bIdx > maxBlock)
            {
                maxBlock = bIdx;
            }
            if (!byBlock.TryGetValue(bIdx, out byte[]? bmp))
            {
                bmp = new byte[d.PageSize];
                bmp[0] = 0x05;
                bmp[1] = 0x01;
                byBlock[bIdx] = bmp;
            }
            int bit = (int)(p % (uint)bitsPerPage);
            bmp[m.BitmapPageBodyOffset + (bit / 8)] |= (byte)(1 << (bit % 8));
        }
        int pointerCount = Math.Max(17, maxBlock + 1);
        byte[] decl = new byte[m.ReferencePointersOffset + (pointerCount * m.ReferencePointerBytes)];
        m.Type.Write(decl, 1);
        foreach ((int bIdx, byte[] bmp) in byBlock)
        {
            uint bp = AllocatePage(allPages, d);
            bmp.CopyTo(allPages[(int)bp], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(
                decl.AsSpan(m.ReferencePointersOffset + (bIdx * m.ReferencePointerBytes), 4),
                bp);
        }
        return decl;
    }

    private static CompactResult? WriteGlobalUsageMapPage(List<byte[]> pages, FormatDescriptor d)
    {
        // Page 1: owner 1, slot 0 = global free map (1 = free, 0 = allocated; base 0 so low freed pages remain
        // addressable via MapPages.TryInlineBit, matching ACE r-par-1-fold & r-q2-cat-txn-lock-idx-accdb), slot 1 = empty.
        // BUG-CRB-085: keep inline 0x00 fixed at 64 bitmap bytes (512 bits) only when totalPages < 512 so slot 0
        // always retains >= 1 trailing free bit; promote totalPages >= 512 to ACE's 69-byte (1 + Math.Max(17, n) * 4)
        // Type-1 (0x01) reference declaration backed by 0x05 0x01 bitmap pages.
        DataPages.Initialize(pages[1], owner: 1, d);
        MapRules m = d.Map;
        uint totalPages = (uint)pages.Count;
        byte[] slot0;
        if (totalPages < (uint)(MapDeclaration.DefaultInlineBitmapBytes * 8))
        {
            uint bitLimit = (uint)(MapDeclaration.DefaultInlineBitmapBytes * 8);
            slot0 = MapDeclaration.EncodeInlineRange(0, totalPages, bitLimit, d, MapDeclaration.DefaultInlineBitmapBytes);
        }
        else
        {
            int bitsPerPage = (d.PageSize - m.BitmapPageBodyOffset) * 8;
            int bitmapPageCount = (int)(totalPages / (uint)bitsPerPage) + 1;
            while ((ulong)(totalPages + (uint)bitmapPageCount) >= (ulong)bitmapPageCount * (ulong)bitsPerPage)
            {
                bitmapPageCount++;
            }
            uint[] bmpPages = new uint[bitmapPageCount];
            for (int b = 0; b < bitmapPageCount; b++)
            {
                uint bp = AllocatePage(pages, d);
                byte[] bmp = pages[(int)bp];
                bmp[0] = 0x05;
                bmp[1] = 0x01;
                bmp.AsSpan(m.BitmapPageBodyOffset).Fill(0xFF);
                bmpPages[b] = bp;
            }
            uint finalTotalPages = (uint)pages.Count;
            for (uint p = 0; p < finalTotalPages; p++)
            {
                int bIdx = (int)(p / (uint)bitsPerPage);
                int bit = (int)(p % (uint)bitsPerPage);
                pages[(int)bmpPages[bIdx]][m.BitmapPageBodyOffset + (bit / 8)] &= (byte)~(1 << (bit % 8));
            }
            int pointerCount = Math.Max(17, bitmapPageCount);
            slot0 = new byte[m.ReferencePointersOffset + (pointerCount * m.ReferencePointerBytes)];
            m.Type.Write(slot0, 1);
            for (int b = 0; b < bitmapPageCount; b++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(
                    slot0.AsSpan(m.ReferencePointersOffset + (b * m.ReferencePointerBytes), 4),
                    bmpPages[b]);
            }
        }
        byte[] slot1 = MapDeclaration.EncodeInline(0, [], d);
        if (!DataPages.TryAppendRow(pages[1], slot0, d, out _, out string? fail)
            || !DataPages.TryAppendRow(pages[1], slot1, d, out _, out fail))
        {
            return CompactResult.Fail(
                CompactFailureKind.NotModelled,
                $"Page 1 global usage map for {pages.Count} pages exceeds map page capacity: {fail}",
                "NotModelled.CompactUsageMap");
        }
        return null;
    }
}
