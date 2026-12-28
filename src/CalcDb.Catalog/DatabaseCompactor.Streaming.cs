using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;

namespace CalcDb.Catalog;

public static partial class DatabaseCompactor
{
    /// <summary>Source <see cref="PageCache"/> cap for streaming compaction: <c>16,384</c> frames = <c>64 MiB</c> (A-04 §6.4).</summary>
    public const int StreamingCompactSourceCacheFrames = 16_384;

    /// <summary>Dirty page buffer cap for <see cref="StreamingCompactSink"/>: <c>4,096</c> frames = <c>16 MiB</c> (A-04 §6.4).</summary>
    public const int StreamingCompactSinkBufferFrames = StreamingCompactSink.DefaultMaxBufferedPages;

    /// <summary>Default sort RAM budget for <see cref="ExternalIndexSorter"/>: <c>32 MiB</c> (A-04 §6.4).</summary>
    public const int StreamingCompactSortBudgetBytes = ExternalIndexSorter.DefaultMemoryBudgetBytes;

    /// <summary>
    /// Bounded-memory streaming database compactor over positioned 64-bit <see cref="IPositionedFile"/> I/O
    /// (Book v1.2 Extension Addendum A-04 §6.4, <c>RQ-LARGE-04</c>, <c>P1</c>, <c>P7</c>, <c>P14</c>, <c>O4</c>,
    /// <c>T-LARGE-09</c>, <c>T-LARGE-10</c>, <c>T-LARGE-17</c>).
    /// <para>
    /// Admits all four ACE formats (<see cref="FileFormat.Ace2007"/>, <see cref="FileFormat.Ace2010"/>,
    /// <see cref="FileFormat.Ace2016"/>, <see cref="FileFormat.Ace2019"/>) plus <see cref="FileFormat.Jet4"/>,
    /// arbitrary multi-page <c>TableDef</c>s (<c>&gt;= 2</c> pages), low-page system-catalog placement (<c>O4</c>),
    /// streaming chunk-by-chunk LVAL chains without the 64 MiB cap, inline index-key projection into ephemeral
    /// AES-256-GCM encrypted <see cref="ExternalIndexSorter"/> runs (<c>P14</c>), live-page disk-space preflight
    /// (<c>P7</c>), block-512 tail clamping, and explicit ACE down-conversion representability predicates for
    /// <see cref="TargetLargeFileMode.Preserve"/>, <see cref="TargetLargeFileMode.Enable"/>, and
    /// <see cref="TargetLargeFileMode.Disable"/>.
    /// </para>
    /// </summary>
    public static CompactFileResult CompactFile(
        IPositionedFile source,
        IPositionedFile destination,
        CompactRequest request,
        Func<IPositionedFile>? scratchFactory = null,
        FormatDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(request);

        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        ulong sourceLength = source.GetExtent();
        if (sourceLength < (ulong)d.PageSize || (sourceLength % (ulong)d.PageSize) != 0)
        {
            return CompactFileResult.Fail(
                CompactFailureKind.UnrecognizedFormat,
                "source file is shorter than one page or not page-aligned");
        }

        ulong srcPageCount = sourceLength / (ulong)d.PageSize;
        if (srcPageCount > LargeFileMode.LargeFileMaxPages)
        {
            return CompactFileResult.Fail(
                CompactFailureKind.SizeLimitExceeded,
                $"source file has {srcPageCount} pages exceeding the 64 GiB ({LargeFileMode.LargeFileMaxPages}-page) RowLocator ceiling");
        }

        // 1. Read and authenticate source Page 0.
        byte[] srcPage0 = new byte[d.PageSize];
        TransferReceipt r0 = source.ReadAt(0, srcPage0);
        if (r0.Status != TransferStatus.Complete || r0.ProvenPrefixBytes < (ulong)d.PageSize)
        {
            return CompactFileResult.Fail(
                CompactFailureKind.Malformed,
                $"failed to read source header page 0 (status={r0.Status}, err={r0.NativeError})");
        }

        if (ProfileSelector.Select(srcPage0, out FileProfile? srcProfile, d) != ProfileRefusal.None || srcProfile is null)
        {
            return CompactFileResult.Fail(CompactFailureKind.UnrecognizedFormat, "unrecognized database header");
        }

        if (!srcProfile.IsAce && srcProfile.Format != FileFormat.Jet4)
        {
            return CompactFileResult.Fail(
                CompactFailureKind.NotModelled,
                $"CompactFile source format {srcProfile.Format} is not supported",
                "NotModelled.CompactSourceFormat");
        }

        bool srcIsAccdb = srcProfile.IsAce;
        bool dstIsAccdb = request.TargetFormat is FileFormat.Ace2007 or FileFormat.Ace2010 or FileFormat.Ace2016 or FileFormat.Ace2019;
        if (!dstIsAccdb && request.TargetFormat != FileFormat.Jet4)
        {
            return CompactFileResult.Fail(
                CompactFailureKind.NotModelled,
                $"CompactFile target format {request.TargetFormat} is not supported",
                "NotModelled.CompactTargetFormat");
        }

        if (!dstIsAccdb && request.TargetLargeFileMode == TargetLargeFileMode.Enable)
        {
            return CompactFileResult.Fail(
                CompactFailureKind.InvalidArgument,
                "Large-File Mode opt-in (TargetLargeFileMode.Enable) is supported only on ACE ACCDB targets, not Jet 4 MDB (A-04 D-LARGE-1; DAO 3001)");
        }

        if (request.TargetPassword is not null && !DatabaseProtection.IsValidNewPassword(request.TargetPassword))
        {
            return CompactFileResult.Fail(CompactFailureKind.NotPlaintext, "Not a valid password.");
        }

        if (!DatabaseProtection.TryAuthenticate(srcPage0, request.SourcePassword, out DatabaseProtectionInfo? srcProtection, out IFormatPageCipher srcCipher, out string? authFail, d))
        {
            return CompactFileResult.Fail(CompactFailureKind.NotPlaintext, authFail ?? "source database has a database password");
        }

        byte[] decodedSrcHeader = HeaderMask.Decode(srcPage0, d);
        DatabaseHeader srcHeader = DatabaseHeader.Decode(srcPage0, d);
        ushort srcCodePage = BinaryPrimitives.ReadUInt16LittleEndian(decodedSrcHeader.AsSpan(DatabaseHeaderEncoder.CodePageOffset));
        byte[] srcSidKeystream = new byte[2];
        DatabaseHeaderEncoder.DeriveSidKeystream(decodedSrcHeader, srcSidKeystream);

        // Preserve modern ACE formats (Ace2007/Ace2010/Ace2016/Ace2019) on ACCDB->ACCDB when target is an ACE format.
        // Gate 4 Finding #6: also preserve plaintext Ace2010 (03 00) when its sort order is GeneralSort (1033/1).
        bool srcIsAgileFlagged = srcProfile.Format == FileFormat.Ace2010 && srcPage0[d.Header.Version.Offset + 1] == 0x01;
        TextSortOrder targetSort = request.TargetSortOrder ?? srcHeader.SortOrder;
        FileFormat effectiveTargetFormat = dstIsAccdb && srcIsAccdb
            ? (request.TargetFormat == FileFormat.Ace2007 && srcProfile.Format is FileFormat.Ace2016 or FileFormat.Ace2019
                ? srcProfile.Format
                : (request.TargetFormat == FileFormat.Ace2007
                    && srcProfile.Format == FileFormat.Ace2010
                    && (srcIsAgileFlagged || targetSort == NewDatabaseRequest.GeneralSort)
                    ? FileFormat.Ace2010
                    : request.TargetFormat))
            : request.TargetFormat;

        ushort requestedCodePage = request.TargetCodePage
            ?? (request.TargetSortOrder is not null && NewDatabaseRequest.TryGetNativeCodePage(targetSort, out ushort nativeCp)
                ? nativeCp
                : (srcCodePage == 0 ? NewDatabaseRequest.WesternCodePage : srcCodePage));
        if (!NewDatabaseRequest.TryResolveStreamingCompactTargetCodePage(effectiveTargetFormat, targetSort, requestedCodePage, out ushort targetCodePage))
        {
            return CompactFileResult.Fail(
                CompactFailureKind.SortOrderNotModelled,
                $"CompactFile target sort order {targetSort} CP {requestedCodePage} on {effectiveTargetFormat} is not recorded",
                "NotModelled.SortOrder");
        }

        // 2. Open bounded source PageCache (<= 64 MiB = 16,384 frames; A-04 §6.4).
        int cacheFrames = (int)Math.Min(Math.Max(64UL, srcPageCount + 8UL), (ulong)StreamingCompactSourceCacheFrames);
        var baseSource = new FilePageSource(source, (uint)d.PageSize, LargeFileMode.LargeFileMaxPageNumber, LargeFileMode.LargeFileMaxExtentBytes);
        IPageSource pageSource = srcCipher.Transforms(1)
            ? new EncryptedDatabaseFile(source, baseSource, d.PageSize, srcCipher)
            : baseSource;
        var cache = new PageCache(pageSource, source.Incarnation, d.PageSize, cacheFrames);
        cache.NoteExtent(srcPageCount);
        var srcPages = new PageSource(cache);

        // 3. Live-page disk-space preflight (A-04 §6.4, P7): estimate from (ExtentPages - GlobalFreeBitCount) * 4096,
        //    never from raw sparse logical extent.
        long freeBits = CountGlobalFreeBits(srcPages, d, srcPageCount);
        long estimatedLivePages = Math.Max(42L, checked((long)srcPageCount) - freeBits);
        long estimatedLiveBytes = checked(estimatedLivePages * d.PageSize);
        if (request.AvailableDestinationBytes is long availBytes && availBytes < estimatedLiveBytes)
        {
            return CompactFileResult.Fail(
                CompactFailureKind.InsufficientSpace,
                $"Destination free space ({availBytes} bytes) is below estimated live compacted size ({estimatedLiveBytes} bytes from {estimatedLivePages} live pages; P7).",
                estimatedLiveBytes: estimatedLiveBytes);
        }

        // 4. Open source catalog and read system tables (small metadata only; zero user row loading!).
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, d, srcPageCount, out CatalogFailure? catalogFail, readProperties: true);
        if (catalog is null)
        {
            return catalogFail?.Kind == CatalogFailureKind.NotPlaintext
                ? CompactFileResult.Fail(CompactFailureKind.NotPlaintext, catalogFail.Detail, estimatedLiveBytes: estimatedLiveBytes)
                : CompactFileResult.Fail(CompactFailureKind.Malformed, catalogFail?.Detail ?? "failed to open source catalog", estimatedLiveBytes: estimatedLiveBytes);
        }

        if (!TryReadSourceObjects(cache, d, catalog.ObjectTable, srcPageCount, srcSidKeystream, out List<SourceObjectRow>? srcObjects, out string? readFail))
        {
            return CompactFileResult.Fail(CompactFailureKind.Malformed, readFail!, estimatedLiveBytes: estimatedLiveBytes);
        }
        if (!TryReadTable(cache, d, 3, srcPageCount, out TableDefinition? srcAcesDef, out string? acesFail)
            || !TryReadSourceAces(cache, d, srcAcesDef!, srcPageCount, srcSidKeystream, out List<SourceAceRow>? srcAces, out acesFail))
        {
            return CompactFileResult.Fail(CompactFailureKind.Malformed, acesFail!, estimatedLiveBytes: estimatedLiveBytes);
        }
        if (!TryReadTable(cache, d, 4, srcPageCount, out TableDefinition? srcQueriesDef, out string? qFail)
            || !TryReadRawRows(cache, d, srcQueriesDef!, srcPageCount, out List<SourceRawRow>? srcQueries, out qFail))
        {
            return CompactFileResult.Fail(CompactFailureKind.Malformed, qFail!, estimatedLiveBytes: estimatedLiveBytes);
        }
        if (!TryReadTable(cache, d, 5, srcPageCount, out TableDefinition? srcRelsDef, out string? rFail)
            || !TryReadRawRows(cache, d, srcRelsDef!, srcPageCount, out List<SourceRawRow>? srcRels, out rFail))
        {
            return CompactFileResult.Fail(CompactFailureKind.Malformed, rFail!, estimatedLiveBytes: estimatedLiveBytes);
        }

        List<SourceRawRow> srcComplexCols = [];
        TableDefinition? srcComplexColsDef = null;
        if (srcIsAccdb && srcObjects!.Any(o => o.Id == 18 && o.Name == "MSysComplexColumns"))
        {
            if (!TryReadTable(cache, d, 18, srcPageCount, out srcComplexColsDef, out string? ccFail)
                || !TryReadRawRows(cache, d, srcComplexColsDef!, srcPageCount, out List<SourceRawRow>? ccRows, out ccFail))
            {
                return CompactFileResult.Fail(CompactFailureKind.Malformed, ccFail!, estimatedLiveBytes: estimatedLiveBytes);
            }
            srcComplexCols = ccRows!;
        }

        // 5. Determine target Large-File Mode intent (Preserve / Enable / Disable) & update MSysDb.LvProp accordingly.
        bool srcHasLargeProp = LargeFileProperty.TryRead(catalog, srcPages, d, out bool? largePropVal, out _) && largePropVal == true;
        bool dstWantsLargeMode = request.TargetLargeFileMode switch
        {
            TargetLargeFileMode.Enable => true,
            TargetLargeFileMode.Disable => false,
            _ => dstIsAccdb && (srcHasLargeProp || srcProfile.IsLargeFileSealed),
        };
        uint targetMaxPages = dstWantsLargeMode ? LargeFileMode.LargeFileMaxPages : LargeFileMode.StandardMaxPages;

        // 6. Read ONLY user table TableDefs (zero user rows materialized in RAM!).
        bool isMdbToAccdb = !srcIsAccdb && dstIsAccdb;
        bool isAccdbToMdb = srcIsAccdb && !dstIsAccdb;
        var userTableDefs = new List<(SourceObjectRow Object, TableDefinition Definition)>();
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
                return CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{obj.Name}' (page {obj.Id}): {tdFail}", estimatedLiveBytes: estimatedLiveBytes);
            }
            if (tdef!.Segments.Count != 1 && (!srcIsAccdb || !dstIsAccdb))
            {
                return CompactFileResult.Fail(
                    CompactFailureKind.NotModelled,
                    $"table '{obj.Name}' has a {tdef.Segments.Count}-page TableDef (multi-page TableDef streaming compact requires ACCDB->ACCDB)",
                    "NotModelled.CompactMultiPageTableDef",
                    estimatedLiveBytes: estimatedLiveBytes);
            }
            if (tdef.Columns.Any(c => ScalarCodecs.IsCalculated(c, d.Payload))
                && obj.LvPropPayload is { Length: > 0 } lvPropBytes
                && PropertyBlob.Read(lvPropBytes, out _) is { } propBlob)
            {
                tdef = ScalarCodecs.BindCalculatedResults(tdef, propBlob, d.Payload);
            }
            userTableDefs.Add((obj, tdef));
        }

        // ACCDB -> Jet 4 MDB guards (same exact rules as Compact).
        if (isAccdbToMdb)
        {
            if (srcComplexCols.Count > 0 || userTableDefs.Any(static ut => HasComplexOrCalculatedColumn(new SourceUserTable(ut.Object, ut.Definition, []))))
            {
                return CompactFileResult.Fail(
                    CompactFailureKind.ComplexToJet4,
                    "Operation cannot be completed on this database because it uses attachments or multi-valued lookup fields.",
                    estimatedLiveBytes: estimatedLiveBytes);
            }
            if (userTableDefs.Any(static ut => HasModernAceOnlyColumn(new SourceUserTable(ut.Object, ut.Definition, []))))
            {
                return CompactFileResult.Fail(
                    CompactFailureKind.NotModelled,
                    "CompactFile from ACCDB to Jet 4 MDB for tables with BigInt (0x13) or ExtendedDateTime (0x14) columns is not recorded",
                    "NotModelled.CompactModernTypesToJet4",
                    estimatedLiveBytes: estimatedLiveBytes);
            }
            if (userTableDefs.Any(static ut => CatalogObjectClassifier.IsComplexBackingTableName(ut.Object.Name)))
            {
                return CompactFileResult.Fail(
                    CompactFailureKind.NotModelled,
                    "CompactFile from ACCDB to Jet 4 MDB containing orphaned MSysComplexTypeVH_* or hidden complex backing tables is not recorded",
                    "NotModelled.CompactOrphanComplexBackingToJet4",
                    estimatedLiveBytes: estimatedLiveBytes);
            }
        }

        // Gate 4 Finding #6 (BUG-REV-021, evidence/r-q80-ready-gate/compact-mdb-existing-msyscompacterror-to-accdb
        // 0d3919486e.a1): on MDB -> ACCDB, discard a pre-existing local MSysCompactError user table before writing
        // the fresh built-in MSysCompactError table, and refuse non-local or FK/relationship-referenced ones.
        if (isMdbToAccdb && srcObjects!.Any(static o => o.ParentId == TablesContainerId && o.Name.Equals("MSysCompactError", StringComparison.OrdinalIgnoreCase)))
        {
            List<SourceObjectRow> matchingCompactErrors =
            [
                .. srcObjects!.Where(static o => o.ParentId == TablesContainerId && o.Name.Equals("MSysCompactError", StringComparison.OrdinalIgnoreCase)),
            ];
            if (matchingCompactErrors.Any(o => o.Type != d.Catalog.LocalTableType))
            {
                return CompactFileResult.Fail(
                    CompactFailureKind.NotModelled,
                    "CompactFile from Jet 4 MDB to ACCDB when a non-local object (query or linked table) named MSysCompactError exists under Tables is not recorded",
                    "NotModelled.CompactNonLocalMSysCompactError",
                    estimatedLiveBytes: estimatedLiveBytes);
            }
            HashSet<int> discardedCompactErrorIds = [.. matchingCompactErrors.Select(static o => o.Id)];
            bool referencedByFk = userTableDefs.Any(ut =>
                !discardedCompactErrorIds.Contains(ut.Object.Id)
                && ut.Definition.LogicalIndexes.Any(li => li.RelatedTable != 0 && discardedCompactErrorIds.Contains((int)li.RelatedTable)));
            bool referencedByRel = false;
            if (!referencedByFk && srcRels is { Count: > 0 } && srcRelsDef is not null)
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
                return CompactFileResult.Fail(
                    CompactFailureKind.NotModelled,
                    "CompactFile from Jet 4 MDB to ACCDB when a relationship or foreign key references MSysCompactError is not recorded",
                    "NotModelled.CompactReferencedMSysCompactError",
                    estimatedLiveBytes: estimatedLiveBytes);
            }
            srcObjects = [.. srcObjects!.Where(o => !discardedCompactErrorIds.Contains(o.Id))];
            userTableDefs = [.. userTableDefs.Where(ut => !discardedCompactErrorIds.Contains(ut.Object.Id))];
            srcAces = [.. srcAces!.Where(a => !discardedCompactErrorIds.Contains(a.ObjectId))];
        }

        // Apply MSysDb.LvProp CalcDbLargeMode mutation in srcObjects copy before building target objects.
        if (dstIsAccdb)
        {
            srcObjects = UpdateMSysDbLargeModeProperty(srcObjects, dstWantsLargeMode);
        }

        // Resolve target encryption & password.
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
        bool srcIsEncrypted = srcProtection!.Kind is DatabaseProtectionKind.AccdbAgileEncrypted or DatabaseProtectionKind.Jet4Encrypted;
        bool dstIsEncrypted = (dstIsAccdb && dstPassword is { Length: > 0 }) || dstJet4Encrypt;
        bool encryptSortSpills = srcIsEncrypted || dstIsEncrypted; // A-04 §6.4 P14

        ulong creationDateBits = request.CreationDateBits != 0
            ? request.CreationDateBits
            : unchecked((ulong)BitConverter.DoubleToInt64Bits(PortableClock.LocalNow.ToOADate()));
        byte[]? dstJet4EncKey = !dstIsAccdb && (dstPassword is { Length: > 0 } || dstJet4Encrypt)
            ? (dstJet4Encrypt ? (request.Jet4EncodingKey ?? DatabaseProtection.CreateRandomEncodingKey()) : [])
            : null;

        // 7. Phase A — Low-page system-catalog placement band (A-04 §6.4, O4, N5):
        //    Initialize pages 0..40 (ACCDB) / 0..17 (MDB), pre-allocate each user table's TableDef page(s) and primary
        //    UsageMap page so all idMap & logicalIndexMap entries are known upfront, then write ALL system tables
        //    (MSysQueries, MSysRelationships, MSysComplexColumns, MSysCompactError, MSysACEs, MSysObjects) into the
        //    low-page band BEFORE streaming any user table data/LVAL/index pages (preventing Page 6 overflow!).
        uint sortTypeInfo = NewDatabaseSynthesizer.PackSortOrder(targetSort);
        int basePageCount = dstIsAccdb ? 41 : 18;
        var lowBandPages = new List<byte[]>(Math.Max(64, basePageCount + (userTableDefs.Count * 3) + 32));
        for (int i = 0; i < basePageCount; i++)
        {
            lowBandPages.Add(new byte[d.PageSize]);
        }

        // Encode target Page 0 (unsealed initially; 0x80 seal applied at Phase C only if LargeActive).
        byte[] dstSidKeystream = new byte[2];
        bool dstAce2010AgileFlag = effectiveTargetFormat == FileFormat.Ace2010 && (srcIsAgileFlagged || dstPassword is { Length: > 0 });
        DatabaseHeaderEncoder.Encode(
            lowBandPages[0],
            effectiveTargetFormat,
            targetSort,
            targetCodePage,
            creationDateBits,
            d,
            dstSidKeystream,
            ace2010AgileFlag: dstAce2010AgileFlag);
        IFormatPageCipher? dstCipher = null;
        if (!dstIsAccdb && dstJet4EncKey is not null)
        {
            DatabaseProtection.ApplyJet4HeaderProtection(lowBandPages[0], dstPassword, dstJet4EncKey, d, dstSidKeystream);
            if (dstJet4EncKey.Length == 4)
            {
                dstCipher = new Jet4Rc4PageCipher(dstJet4EncKey);
            }
        }
        else if (dstIsAccdb && dstPassword is { Length: > 0 })
        {
            // A-04 §§2.3, 6.4 (N2, LFM-ENCRYPT-VER cdb10b69b3.a1): preserve Ace2016 (0x05) & Ace2019 (0x06) base version.
            dstCipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(
                lowBandPages[0], dstPassword, d, request.AccdbEncryptionMaterial, preserveModernVersion: true);
            DatabaseHeaderEncoder.DeriveSidKeystream(HeaderMask.Decode(lowBandPages[0], d), dstSidKeystream);
        }

        if (dstIsAccdb)
        {
            TableDefEncoder.Encode(lowBandPages[18], NewDatabaseSynthesizer.MSysComplexColumnsSpec(sortTypeInfo), d);
            NewDatabaseSynthesizer.WriteUsageMapPage(lowBandPages[19], d, [], [], [20], [21], [22]);

            NewDatabaseSynthesizer.WriteComplexScalarTable(lowBandPages, 23, 24, NativeTypes.Byte, sortTypeInfo, flags: 0x03, length: 1, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(lowBandPages, 25, 26, NativeTypes.Integer, sortTypeInfo, flags: 0x03, length: 2, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(lowBandPages, 27, 28, NativeTypes.Long, sortTypeInfo, flags: 0x03, length: 4, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(lowBandPages, 29, 30, NativeTypes.Single, sortTypeInfo, flags: 0x03, length: 4, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(lowBandPages, 31, 32, NativeTypes.Double, sortTypeInfo, flags: 0x03, length: 8, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(lowBandPages, 33, 34, NativeTypes.Guid, sortTypeInfo, flags: 0x03, length: 16, isVariable: false, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(lowBandPages, 35, 36, NativeTypes.Numeric, typeInfo: 0x00000012u, flags: 0x02, length: 9, isVariable: true, d);
            NewDatabaseSynthesizer.WriteComplexScalarTable(lowBandPages, 37, 38, NativeTypes.Text, sortTypeInfo, flags: 0x02, length: 510, isVariable: true, d);

            TableDefEncoder.Encode(lowBandPages[39], NewDatabaseSynthesizer.MSysComplexAttachmentSpec(sortTypeInfo), d);
            NewDatabaseSynthesizer.WriteUsageMapPage(lowBandPages[40], d, [], [], [], [], [], []);
        }

        uint? reservedAcesDataPage = isMdbToAccdb ? AllocatePage(lowBandPages, d) : null;

        // Pre-plan user table metadata and reserve ONLY their TableDef pages + primary UsageMap pages in the low band.
        var idMap = new Dictionary<int, int>(userTableDefs.Count);
        var logicalIndexMap = new Dictionary<(int OldTableId, uint OldLogical), uint>();
        var plannedTables = new List<PlannedStreamingUserTable>(userTableDefs.Count);
        foreach ((SourceObjectRow obj, TableDefinition srcDef) in userTableDefs)
        {
            if (!TryPlanStreamingUserTable(
                obj, srcDef, lowBandPages, sortTypeInfo, d, srcIsAccdb, dstIsAccdb,
                out PlannedStreamingUserTable? planned, out CompactFileResult? planFail))
            {
                return planFail! with { EstimatedLiveBytes = estimatedLiveBytes };
            }
            idMap[obj.Id] = (int)planned!.TdefPage;
            foreach ((uint oldLog, uint newLog) in planned.LogicalIndexOldToNew)
            {
                logicalIndexMap[(obj.Id, oldLog)] = newLog;
            }
            plannedTables.Add(planned);
        }

        // Write ALL system tables now in the low-page band (O4: guarantees Page 6 and system maps never overflow!).
        if (RebuildMSysQueries(srcQueriesDef!, srcQueries!, idMap, lowBandPages, targetSort, sortTypeInfo, d) is { } qFailRes)
        {
            return FromCompactResult(qFailRes, estimatedLiveBytes);
        }
        if (RebuildMSysRelationships(srcRelsDef!, srcRels!, lowBandPages, targetSort, sortTypeInfo, d) is { } rFailRes)
        {
            return FromCompactResult(rFailRes, estimatedLiveBytes);
        }
        if (dstIsAccdb)
        {
            if (srcComplexColsDef is not null && srcComplexCols.Count > 0)
            {
                if (RebuildMSysComplexColumns(srcComplexColsDef, srcComplexCols, idMap, lowBandPages, targetSort, sortTypeInfo, d) is { } ccFailRes)
                {
                    return FromCompactResult(ccFailRes, estimatedLiveBytes);
                }
            }
            else
            {
                IndexPages.InitializeLeaf(lowBandPages[20], owner: 18, d);
                IndexPages.InitializeLeaf(lowBandPages[21], owner: 18, d);
                IndexPages.InitializeLeaf(lowBandPages[22], owner: 18, d);
            }
        }

        uint? compactErrorTdefPage = null;
        if (isMdbToAccdb)
        {
            if (WriteMSysCompactErrorTable(lowBandPages, sortTypeInfo, d, out uint errTdefPage) is { } errFailRes)
            {
                return FromCompactResult(errFailRes, estimatedLiveBytes);
            }
            compactErrorTdefPage = errTdefPage;
        }

        if (!TryBuildTargetObjects(
            srcObjects, idMap, srcIsAccdb, dstIsAccdb, isMdbToAccdb, compactErrorTdefPage, creationDateBits,
            request.WorkingDirectory, request.ResolveRelativeLinks, out List<TargetObjectRow>? dstObjects, out string? targetObjFail))
        {
            return CompactFileResult.Fail(CompactFailureKind.Malformed, targetObjFail ?? "malformed MSysObjects payload", estimatedLiveBytes: estimatedLiveBytes);
        }

        List<TargetAceRow> dstAces = BuildTargetAces(
            srcAces!, dstObjects!, idMap, srcIsAccdb, dstIsAccdb, isMdbToAccdb, compactErrorTdefPage);

        if (WriteMSysAces(dstAces, reservedAcesDataPage, lowBandPages, sortTypeInfo, dstSidKeystream, d) is { } acesFailRes)
        {
            return FromCompactResult(acesFailRes, estimatedLiveBytes);
        }
        if (WriteMSysObjects(dstObjects!, lowBandPages, targetSort, sortTypeInfo, dstSidKeystream, d) is { } objFailRes)
        {
            return FromCompactResult(objFailRes, estimatedLiveBytes);
        }

        if ((uint)lowBandPages.Count > targetMaxPages)
        {
            return CompactFileResult.Fail(
                CompactFailureKind.SizeLimitExceeded,
                $"System catalog low-page band ({lowBandPages.Count} pages) exceeds target page limit {targetMaxPages}.",
                estimatedLiveBytes: estimatedLiveBytes);
        }

        // 8. Phase B — Transfer low-page system band into bounded StreamingCompactSink (<= 16 MiB) and stream every
        //    user table one-by-one (zero placedRows, zero 64 MiB LVAL cap, ephemeral AES-256-GCM ExternalIndexSorter).
        int totalSpillRuns = 0;
        bool anyMapExceedsStandardPointers = false;
        bool anyRelocatedMapPageAbove2GiB = false;

        using var sink = new StreamingCompactSink(
            destination,
            d.PageSize,
            (uint)lowBandPages.Count,
            targetMaxPages,
            dstCipher,
            StreamingCompactSinkBufferFrames);

        for (uint p = 0; p < (uint)lowBandPages.Count; p++)
        {
            if (!sink.TryWritePage(p, lowBandPages[(int)p], out string? sinkFail))
            {
                return CompactFileResult.Fail(CompactFailureKind.Malformed, sinkFail!, estimatedLiveBytes: estimatedLiveBytes);
            }
        }
        // Release low-band page list before streaming user tables so RAM stays strictly bounded.
        lowBandPages.Clear();
        lowBandPages.TrimExcess();

        int sortBudgetBytes = request.SortMemoryBudgetBytes is int customSort && customSort > 0
            ? customSort
            : StreamingCompactSortBudgetBytes;

        foreach (PlannedStreamingUserTable plan in plannedTables)
        {
            CompactFileResult? streamFail = StreamUserTableIntoSink(
                plan,
                srcPages,
                srcPageCount,
                sink,
                targetSort,
                idMap,
                logicalIndexMap,
                d,
                dstIsAccdb,
                encryptSortSpills,
                sortBudgetBytes,
                scratchFactory,
                ref totalSpillRuns,
                ref anyMapExceedsStandardPointers,
                ref anyRelocatedMapPageAbove2GiB,
                estimatedLiveBytes);
            if (streamFail is not null)
            {
                return streamFail;
            }
        }

        // 9. Phase C — Finalize Page 1 Global Usage Map (including bitmap pages in finalTotalPages check + block-512 tail clamp).
        if (!TryWriteGlobalUsageMapStreaming(sink, targetMaxPages, d, out CompactFailureKind gFailKind, out string? gFailDetail))
        {
            return CompactFileResult.Fail(gFailKind, gFailDetail!, estimatedLiveBytes: estimatedLiveBytes);
        }

        uint finalTotalPages = sink.PageCount;

        // 10. Explicit ACE down-conversion representability predicates (A-04 §6.4):
        //     Clearing Page 0 0x80 seal (LargeActive -> LargeCapable or -> Standard) is permitted ONLY when:
        //     (a) finalTotalPages <= 524,287,
        //     (b) all table/index/LVAL UsageMaps fit inline (<= 17 pointers) or on valid below-2 GiB owner=0 pages, AND
        //     (c) zero 0x4000 overflow-stub map rows exist (guaranteed by construction: D-LARGE-5 dedicated pages only).
        bool aceRepresentable = finalTotalPages <= LargeFileMode.StandardMaxPages
            && !anyMapExceedsStandardPointers
            && !anyRelocatedMapPageAbove2GiB;

        LargeFileState resultingState;
        if (request.TargetLargeFileMode == TargetLargeFileMode.Disable)
        {
            if (!aceRepresentable)
            {
                return CompactFileResult.Fail(
                    CompactFailureKind.SizeLimitExceeded,
                    $"Cannot compact with TargetLargeFileMode.Disable: compacted output ({finalTotalPages} pages, >17ptr={anyMapExceedsStandardPointers}, relocated>=2G={anyRelocatedMapPageAbove2GiB}) does not satisfy ACE representability predicates (<= {LargeFileMode.StandardMaxPages} pages).",
                    estimatedLiveBytes: estimatedLiveBytes);
            }
            resultingState = LargeFileState.Standard;
        }
        else if (dstWantsLargeMode)
        {
            if (aceRepresentable)
            {
                // Auto-downgrade LargeActive -> LargeCapable (seal cleared, CalcDbLargeMode = True preserved).
                resultingState = LargeFileState.LargeCapable;
            }
            else
            {
                // Output exceeds ACE's 2 GiB envelope -> unconditionally seal Page 0 bit 0x80 (D-LARGE-3).
                byte[] page0 = new byte[d.PageSize];
                if (!sink.TryReadPage(0, page0, out string? read0Fail))
                {
                    return CompactFileResult.Fail(CompactFailureKind.Malformed, read0Fail!, estimatedLiveBytes: estimatedLiveBytes);
                }
                if (!DatabaseHeader.TrySetLargeFileSeal(page0, d, out string? sealFail))
                {
                    return CompactFileResult.Fail(CompactFailureKind.Malformed, sealFail ?? "failed to set Page 0 0x80 LargeActive seal", estimatedLiveBytes: estimatedLiveBytes);
                }
                if (!sink.TryWritePage(0, page0, out string? write0Fail))
                {
                    return CompactFileResult.Fail(CompactFailureKind.Malformed, write0Fail!, estimatedLiveBytes: estimatedLiveBytes);
                }
                resultingState = LargeFileState.LargeActive;
            }
        }
        else
        {
            if (!aceRepresentable)
            {
                return CompactFileResult.Fail(
                    CompactFailureKind.SizeLimitExceeded,
                    $"Compacted Standard output ({finalTotalPages} pages) exceeds ACE ceiling ({LargeFileMode.StandardMaxPages} pages).",
                    estimatedLiveBytes: estimatedLiveBytes);
            }
            resultingState = LargeFileState.Standard;
        }

        if (!sink.TryFlushAll(out string? flushFail))
        {
            return CompactFileResult.Fail(CompactFailureKind.Malformed, flushFail!, estimatedLiveBytes: estimatedLiveBytes);
        }

        return CompactFileResult.Ok(finalTotalPages, resultingState, estimatedLiveBytes, totalSpillRuns);
    }

    private static CompactFileResult FromCompactResult(CompactResult r, long estimatedLiveBytes) =>
        CompactFileResult.Fail(r.FailureKind, r.Detail ?? "compaction failed", r.NotModelledTag, estimatedLiveBytes);

    // -------------------------------------------------------------------------
    // Zero-allocation streaming helpers for CompactFile
    // -------------------------------------------------------------------------

    private static long CountGlobalFreeBits(PageSource source, FormatDescriptor d, ulong pageCount)
    {
        using PinLeaseResult p1 = source.PinLease(d.Map.GlobalMapPage);
        if (!p1.Succeeded)
        {
            return 0;
        }
        SlotView? slot = DataPages.CheckedSlot(p1.Bytes, d.Map.GlobalFreeSlot, d, out _);
        if (slot is not { } s)
        {
            return 0;
        }
        MapDeclaration? decl = MapDeclaration.Decode(p1.Bytes.Slice(s.Start, s.Length), d, out _);
        if (decl is null)
        {
            return 0;
        }
        if (decl.IsInline)
        {
            return CountBitmapSetBits(decl.InlineBitmap, decl.InlineBase, pageCount);
        }
        long total = 0;
        long perBitmap = (long)(d.PageSize - d.Map.BitmapPageBodyOffset) * 8;
        for (int block = 0; block < decl.BitmapPages.Count; block++)
        {
            uint bmpPage = decl.BitmapPages[block];
            if (bmpPage == 0 || bmpPage >= pageCount)
            {
                continue;
            }
            long basePage = block * perBitmap;
            if ((ulong)basePage >= pageCount)
            {
                break;
            }
            using PinLeaseResult bmpPin = source.PinLease(bmpPage);
            if (!bmpPin.Succeeded || bmpPin.Bytes[0] != 0x05 || bmpPin.Bytes[1] != 0x01)
            {
                continue;
            }
            total += CountBitmapSetBits(bmpPin.Bytes[d.Map.BitmapPageBodyOffset..], basePage, pageCount);
        }
        return total;
    }

    private static long CountBitmapSetBits(ReadOnlySpan<byte> bitmap, long basePage, ulong pageCount)
    {
        if (basePage < 0 || (ulong)basePage >= pageCount)
        {
            return 0;
        }
        long maxBits = bitmap.Length * 8L;
        ulong available = pageCount - (ulong)basePage;
        long limitBits = available < (ulong)maxBits ? (long)available : maxBits;
        int fullBytes = (int)(limitBits / 8);
        int remBits = (int)(limitBits & 7);
        long count = 0;
        int idx = 0;
        while (idx + 8 <= fullBytes)
        {
            count += BitOperations.PopCount(BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(idx, 8)));
            idx += 8;
        }
        for (; idx < fullBytes; idx++)
        {
            count += BitOperations.PopCount(bitmap[idx]);
        }
        if (remBits > 0 && fullBytes < bitmap.Length)
        {
            byte tail = (byte)(bitmap[fullBytes] & ((1 << remBits) - 1));
            count += BitOperations.PopCount(tail);
        }
        return count;
    }

    private static IEnumerable<uint> StreamUsageMapPages(
        PageSource source,
        FormatDescriptor d,
        RowLocator map,
        ulong pageCount,
        List<string> failures)
    {
        MapDeclaration? decl;
        using (PinLeaseResult pin = source.PinLease(map.Page))
        {
            if (!pin.Succeeded)
            {
                failures.Add($"map page {map.Page} could not be pinned");
                yield break;
            }
            SlotView? slot = DataPages.CheckedSlot(pin.Bytes, map.Row, d, out string? slotFail);
            if (slot is not { } s)
            {
                failures.Add($"map slot ({map.Page},{map.Row}): {slotFail}");
                yield break;
            }
            decl = MapDeclaration.Decode(pin.Bytes.Slice(s.Start, s.Length), d, out string? declFail);
            if (decl is null)
            {
                failures.Add($"map declaration ({map.Page},{map.Row}): {declFail}");
                yield break;
            }
        }

        if (decl.IsInline)
        {
            foreach (uint pg in ExtractBitmapPages(decl.InlineBitmap, decl.InlineBase, pageCount))
            {
                yield return pg;
            }
            yield break;
        }

        long perBitmap = (long)(d.PageSize - d.Map.BitmapPageBodyOffset) * 8;
        HashSet<uint>? seen = decl.BitmapPages.Count > 1 ? [] : null;
        byte[] bmpCopy = ArrayPool<byte>.Shared.Rent(d.PageSize);
        try
        {
            for (int block = 0; block < decl.BitmapPages.Count; block++)
            {
                uint bmpPage = decl.BitmapPages[block];
                if (bmpPage == 0)
                {
                    continue;
                }
                if (bmpPage == map.Page || (seen is not null && !seen.Add(bmpPage)) || bmpPage >= pageCount)
                {
                    failures.Add($"invalid or duplicate bitmap page {bmpPage} in usage map ({map.Page},{map.Row})");
                    yield break;
                }
                using (PinLeaseResult pin = source.PinLease(bmpPage))
                {
                    if (!pin.Succeeded || pin.Bytes[0] != 0x05 || pin.Bytes[1] != 0x01)
                    {
                        failures.Add($"bitmap page {bmpPage} unreadable or invalid header");
                        yield break;
                    }
                    pin.Bytes[..d.PageSize].CopyTo(bmpCopy);
                }

                long basePage = block * perBitmap;
                if ((ulong)basePage >= pageCount)
                {
                    break;
                }
                int bodyLen = d.PageSize - d.Map.BitmapPageBodyOffset;
                long limitBits = Math.Min(bodyLen * 8L, (long)(pageCount - (ulong)basePage));
                int fullBytes = (int)((limitBits + 7) / 8);
                for (int byteIdx = 0; byteIdx < fullBytes; byteIdx++)
                {
                    byte v = bmpCopy[d.Map.BitmapPageBodyOffset + byteIdx];
                    if (v == 0)
                    {
                        continue;
                    }
                    long byteBase = basePage + (byteIdx * 8L);
                    uint bits = v;
                    while (bits != 0)
                    {
                        int tz = BitOperations.TrailingZeroCount(bits);
                        long pg = byteBase + tz;
                        if ((ulong)pg < pageCount)
                        {
                            yield return (uint)pg;
                        }
                        bits &= bits - 1;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bmpCopy, clearArray: true);
        }
    }

    private static List<uint> ExtractBitmapPages(ReadOnlySpan<byte> bitmap, long basePage, ulong pageCount)
    {
        var result = new List<uint>();
        if (basePage < 0 || (ulong)basePage >= pageCount)
        {
            return result;
        }
        long limitBits = Math.Min(bitmap.Length * 8L, (long)(pageCount - (ulong)basePage));
        int fullBytes = (int)((limitBits + 7) / 8);
        for (int byteIdx = 0; byteIdx < fullBytes; byteIdx++)
        {
            uint v = bitmap[byteIdx];
            if (v == 0)
            {
                continue;
            }
            long byteBase = basePage + (byteIdx * 8L);
            while (v != 0)
            {
                int tz = BitOperations.TrailingZeroCount(v);
                long pg = byteBase + tz;
                if ((ulong)pg < pageCount)
                {
                    result.Add((uint)pg);
                }
                v &= v - 1;
            }
        }
        return result;
    }

    private static List<SourceObjectRow> UpdateMSysDbLargeModeProperty(List<SourceObjectRow> srcObjects, bool enableLargeMode)
    {
        var updated = new List<SourceObjectRow>(srcObjects.Count);
        foreach (SourceObjectRow row in srcObjects)
        {
            if (row.Id != MSysDbId || !string.Equals(row.Name, "MSysDb", StringComparison.Ordinal))
            {
                updated.Add(row);
                continue;
            }

            byte[]? newLvProp = MutateLargeModePropertyBlob(row.LvPropPayload, enableLargeMode);
            updated.Add(row with { LvPropPayload = newLvProp });
        }
        return updated;
    }

    private static byte[]? MutateLargeModePropertyBlob(byte[]? currentBytes, bool enableLargeMode)
    {
        if (currentBytes is null || currentBytes.Length == 0)
        {
            return enableLargeMode ? LargeFileProperty.EncodeStandaloneBlob(enabled: true) : null;
        }

        PropertyBlob? parsed = PropertyBlob.Read(currentBytes, out _);
        if (parsed is null || parsed.OpaqueSections != 0)
        {
            return enableLargeMode ? currentBytes : null;
        }

        var nextMaps = new List<PropertyMap>(parsed.Maps.Count + 1);
        bool sawObjectMap = false;
        foreach (PropertyMap map in parsed.Maps)
        {
            if (map.Kind != PropertySectionKind.ObjectValues)
            {
                nextMaps.Add(map);
                continue;
            }

            sawObjectMap = true;
            var keptProps = new List<StoredProperty>(map.Properties.Count + 1);
            foreach (StoredProperty prop in map.Properties)
            {
                if (string.Equals(prop.Name, LargeFileProperty.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                keptProps.Add(prop);
            }
            if (enableLargeMode)
            {
                keptProps.Add(LargeFileProperty.CreateStoredProperty(true));
            }
            if (keptProps.Count > 0)
            {
                nextMaps.Add(new PropertyMap(PropertySectionKind.ObjectValues, map.MapName, keptProps));
            }
        }

        if (enableLargeMode && !sawObjectMap)
        {
            nextMaps.Insert(0, new PropertyMap(PropertySectionKind.ObjectValues, "", [LargeFileProperty.CreateStoredProperty(true)]));
        }

        if (nextMaps.Count == 0)
        {
            return null;
        }
        if (enableLargeMode && nextMaps.Count == 1
            && nextMaps[0].Kind == PropertySectionKind.ObjectValues
            && nextMaps[0].Properties.Count == 1
            && string.Equals(nextMaps[0].Properties[0].Name, LargeFileProperty.Name, StringComparison.OrdinalIgnoreCase))
        {
            return LargeFileProperty.EncodeStandaloneBlob(enabled: true);
        }
        return PropertyBlob.Encode(nextMaps);
    }

    // -------------------------------------------------------------------------
    // User table pre-planning and streaming builder
    // -------------------------------------------------------------------------

    private sealed record PlannedStreamingUserTable(
        SourceObjectRow Object,
        TableDefinition SourceDef,
        uint TdefPage,
        uint[] TdefPageNumbers,
        uint PrimaryMapPage,
        TableDefSpec ProvisionalSpec,
        TableDefinition TargetDef,
        bool RenumberColumns,
        Dictionary<int, ushort>? OldPhysToNewPhys,
        ushort[] LvalPhysCols,
        Dictionary<uint, uint> LogicalIndexOldToNew,
        bool HasForeignKeyToRemap);

    private static bool TryPlanStreamingUserTable(
        SourceObjectRow obj,
        TableDefinition srcDef,
        List<byte[]> lowBandPages,
        uint sortTypeInfo,
        FormatDescriptor d,
        bool srcIsAccdb,
        bool dstIsAccdb,
        out PlannedStreamingUserTable? planned,
        out CompactFileResult? failure)
    {
        planned = null;
        failure = null;

        bool hasDroppedColumns = srcDef.Columns.Count != srcDef.MaxColumns;
        if (hasDroppedColumns && (!srcIsAccdb || !dstIsAccdb))
        {
            failure = CompactFileResult.Fail(
                CompactFailureKind.NotModelled,
                $"table '{obj.Name}' has dropped/altered columns on Jet 4 MDB",
                "NotModelled.CompactDroppedColumns");
            return false;
        }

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

        var colSpecs = new ColumnSpec[srcDef.Columns.Count];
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
                    failure = CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{obj.Name}' has duplicate PhysicalNumber {c.PhysicalNumber}");
                    return false;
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
                    fixedOff = checked((ushort)(fixedOff + fixedWidth));
                }
                colSpecs[i] = new ColumnSpec(
                    c.Name,
                    c.TypeCode,
                    (ushort)i,
                    newVarIdx,
                    (ushort)c.ColumnId,
                    !ScalarCodecs.IsCalculated(c, d.Payload) && (c.TypeCode == NativeTypes.Text || (c.TypeCode == NativeTypes.Memo && c.TypeInfo != 0)) ? sortTypeInfo : c.TypeInfo,
                    c.Flags,
                    c.ExtendedFlags,
                    newFixedOff,
                    (ushort)c.Length);
            }
            targetVariableColumns = varCount;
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
                    !ScalarCodecs.IsCalculated(c, d.Payload) && (c.TypeCode == NativeTypes.Text || (c.TypeCode == NativeTypes.Memo && c.TypeInfo != 0)) ? sortTypeInfo : c.TypeInfo,
                    c.Flags,
                    c.ExtendedFlags,
                    (ushort)c.FixedOffset,
                    (ushort)c.Length);
            }
        }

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
                        failure = CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{obj.Name}' LVAL map references unknown PhysicalNumber {srcPhys}");
                        return false;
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
            var inferred = new List<ushort>();
            for (int i = 0; i < srcDef.Columns.Count; i++)
            {
                if (srcDef.Columns[i].UsesLongValueStorage || srcDef.Columns[i].CalculatedResultType == NativeTypes.Memo)
                {
                    inferred.Add(colSpecs[i].PhysicalNumber);
                }
            }
            lvalPhysCols = [.. inferred];
        }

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
                    failure = CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{obj.Name}' physical index {pIdx} references unknown PhysicalNumber {ic.PhysicalNumber}");
                    return false;
                }
                mappedCols[cIdx] = ic with { PhysicalNumber = mappedColPhys };
            }
            remappedPhysicalColumns[pIdx] = mappedCols;
        }

        uint tdefPage = AllocatePage(lowBandPages, d);
        uint mapPage = AllocatePage(lowBandPages, d);

        var lvalMapSpecs = new LvalColumnMapSpec[lvalPhysCols.Length];
        for (int i = 0; i < lvalPhysCols.Length; i++)
        {
            lvalMapSpecs[i] = new LvalColumnMapSpec(
                lvalPhysCols[i],
                new RowLocator(mapPage, (byte)(2 + (i * 2))),
                new RowLocator(mapPage, (byte)(3 + (i * 2))));
        }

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
            RowCount: 0,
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
        uint[] tdefPageNumbers = new uint[tdefPageCount];
        tdefPageNumbers[0] = tdefPage;
        for (int i = 1; i < tdefPageCount; i++)
        {
            tdefPageNumbers[i] = AllocatePage(lowBandPages, d);
        }
        byte[][] tdefPages = [.. tdefPageNumbers.Select(p => lowBandPages[(int)p])];
        TableDefEncoder.EncodePages(tdefPages, tdefPageNumbers, provisionalSpec, d);
        TableDefinition targetDef = DecodeTableDefPages(tdefPages, tdefPageNumbers, d);

        planned = new PlannedStreamingUserTable(
            obj,
            srcDef,
            tdefPage,
            tdefPageNumbers,
            mapPage,
            provisionalSpec,
            targetDef,
            renumberColumns,
            oldPhysToNewPhys,
            lvalPhysCols,
            logicalOldToNew,
            hasFkToRemap);
        return true;
    }

    private static CompactFileResult? StreamUserTableIntoSink(
        PlannedStreamingUserTable plan,
        PageSource srcPages,
        ulong srcPageCount,
        StreamingCompactSink sink,
        TextSortOrder targetSort,
        Dictionary<int, int> idMap,
        Dictionary<(int OldTableId, uint OldLogical), uint> logicalIndexMap,
        FormatDescriptor d,
        bool dstIsAccdb,
        bool encryptSortSpills,
        int sortBudgetBytes,
        Func<IPositionedFile>? scratchFactory,
        ref int totalSpillRuns,
        ref bool anyMapExceedsStandardPointers,
        ref bool anyRelocatedMapPageAbove2GiB,
        long estimatedLiveBytes)
    {
        TableDefinition srcDef = plan.SourceDef;
        TableDefinition targetDef = plan.TargetDef;
        int physIdxCount = targetDef.PhysicalIndexes.Count;
        long perIndexBudget = physIdxCount > 0 ? Math.Max(4096L, sortBudgetBytes / physIdxCount) : sortBudgetBytes;

        var sorters = new ExternalIndexSorter[physIdxCount];
        var indexColScratches = new byte[physIdxCount][];
        var targetColsByPhys = targetDef.Columns.ToDictionary(c => c.PhysicalNumber);
        var indexedPhysCols = new HashSet<int>();
        for (int pIdx = 0; pIdx < physIdxCount; pIdx++)
        {
            sorters[pIdx] = new ExternalIndexSorter(perIndexBudget, encryptSortSpills, scratchFactory);
            indexColScratches[pIdx] = AllocateSingleFieldKeyScratch(targetDef.PhysicalIndexes[pIdx].Columns, targetColsByPhys, targetSort);
            foreach (IndexColumn ic in targetDef.PhysicalIndexes[pIdx].Columns)
            {
                indexedPhysCols.Add(ic.PhysicalNumber);
            }
        }

        var lvalWriters = plan.LvalPhysCols.ToDictionary(phys => (int)phys, _ => new StreamingLvalColumnWriter(sink, d));
        var dataPages = new List<uint>();
        var dataFreePages = new List<uint>();

        ColumnDescriptor? autoCol = targetDef.Columns.FirstOrDefault(c => c.IsAutoNumber && c.TypeCode == NativeTypes.Long);
        if (autoCol is not null && srcDef.AutoNumberIncrement != 1)
        {
            return CompactFileResult.Fail(
                CompactFailureKind.NotModelled,
                $"table '{plan.Object.Name}' AutoNumber increment {srcDef.AutoNumberIncrement} != 1 is not recorded for CompactFile",
                "NotModelled.CompactAutoNumberIncrement",
                estimatedLiveBytes: estimatedLiveBytes);
        }
        bool hasAutoValue = false;
        int maxAuto = 0;
        long liveRowCount = 0;

        byte[] currentDataPageBuf = new byte[d.PageSize];
        uint currentDataPage = 0;
        Span<byte> finalKeyBuf = stackalloc byte[IndexKeys.MaxUnshortenedKey];

        try
        {
            var mapFailures = new List<string>();
            var lvalSet = new HashSet<int>(plan.LvalPhysCols.Select(static x => (int)x));

            foreach (uint srcDataPage in StreamUsageMapPages(srcPages, d, srcDef.OwnedMap, srcPageCount, mapFailures))
            {
                int slotCount;
                using (PinLeaseResult pin = srcPages.PinLease(srcDataPage))
                {
                    if (!pin.Succeeded)
                    {
                        return CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{plan.Object.Name}' data page {srcDataPage} unreadable", estimatedLiveBytes: estimatedLiveBytes);
                    }
                    if (pin.Bytes[d.DataPage.Kind.Offset] != 0x01 || DataPages.IsLvalPage(pin.Bytes, d))
                    {
                        continue;
                    }
                    slotCount = (int)d.DataPage.RowCount.Read(pin.Bytes);
                }

                for (int slotIdx = 0; slotIdx < slotCount; slotIdx++)
                {
                    var root = new RowId(srcDataPage, (byte)slotIdx);
                    using RowView? rowView = RowResolver.Resolve(srcPages, d, root, out TraversalFailure? resFail);
                    if (resFail is not null)
                    {
                        return CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{plan.Object.Name}' row {root}: {resFail.Predicate}", estimatedLiveBytes: estimatedLiveBytes);
                    }
                    if (rowView is null)
                    {
                        continue;
                    }

                    if (!RowEnvelope.TryOpen(rowView.Value.Body, d, out RowEnvelope envelope, out string? envFail))
                    {
                        return CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{plan.Object.Name}' row {root}: {envFail}", estimatedLiveBytes: estimatedLiveBytes);
                    }

                    int knownFixedEnd = RowEnvelope.KnownFixedEnd(srcDef.Columns, envelope.ColumnCount, d);
                    var encodedFields = new EncodedField[targetDef.Columns.Count];
                    Dictionary<int, SourceFieldData>? indexFields = physIdxCount > 0 ? new Dictionary<int, SourceFieldData>(indexedPhysCols.Count) : null;

                    for (int colIdx = 0; colIdx < srcDef.Columns.Count; colIdx++)
                    {
                        ColumnDescriptor srcCol = srcDef.Columns[colIdx];
                        ColumnDescriptor dstCol = targetDef.Columns[colIdx];
                        FieldRead read = envelope.ReadField(srcCol, knownFixedEnd);
                        switch (read.Outcome)
                        {
                            case FieldOutcome.Null:
                                encodedFields[colIdx] = EncodedField.Null;
                                if (indexFields is not null && indexedPhysCols.Contains(dstCol.PhysicalNumber))
                                {
                                    indexFields[dstCol.PhysicalNumber] = new SourceFieldData(true, false, null, false);
                                }
                                break;
                            case FieldOutcome.Boolean:
                                encodedFields[colIdx] = EncodedField.OfBoolean(read.Value);
                                if (indexFields is not null && indexedPhysCols.Contains(dstCol.PhysicalNumber))
                                {
                                    indexFields[dstCol.PhysicalNumber] = new SourceFieldData(false, read.Value, null, false);
                                }
                                break;
                            case FieldOutcome.Bytes:
                                {
                                    ReadOnlySpan<byte> slice = rowView.Value.Body.Slice(read.Start, read.End - read.Start);
                                    if (srcCol.UsesLongValueStorage || lvalSet.Contains(dstCol.PhysicalNumber))
                                    {
                                        // Stream LVAL directly chunk-by-chunk (removing 64 MiB MaxLvalBudgetBytes cap!).
                                        if (!lvalWriters.TryGetValue(dstCol.PhysicalNumber, out StreamingLvalColumnWriter? lvalWriter))
                                        {
                                            return CompactFileResult.Fail(
                                                CompactFailureKind.Malformed,
                                                $"table '{plan.Object.Name}' row {root} col '{srcCol.Name}': LVAL column missing UsageMap entry",
                                                estimatedLiveBytes: estimatedLiveBytes);
                                        }
                                        bool captureForIndex = indexFields is not null && indexedPhysCols.Contains(dstCol.PhysicalNumber);
                                        if (!lvalWriter.TryCopyStreamingFromSource(
                                            slice, srcPages, srcPageCount, captureForIndex,
                                            out byte[]? dstRefBytes, out byte[]? capturedIndexPrefix, out LongValueForm? lvalForm,
                                            out CompactFailureKind lvFailKind, out string? lvFail))
                                        {
                                            return CompactFileResult.Fail(lvFailKind, $"table '{plan.Object.Name}' row {root} col '{srcCol.Name}': {lvFail}", estimatedLiveBytes: estimatedLiveBytes);
                                        }
                                        encodedFields[colIdx] = EncodedField.OfBytes(dstRefBytes!);
                                        if (captureForIndex)
                                        {
                                            indexFields![dstCol.PhysicalNumber] = new SourceFieldData(false, false, capturedIndexPrefix ?? [], IsLvalPayload: true, LvalForm: lvalForm);
                                        }
                                    }
                                    else
                                    {
                                        byte[] raw = slice.ToArray();
                                        encodedFields[colIdx] = EncodedField.OfBytes(raw);
                                        if (indexFields is not null && indexedPhysCols.Contains(dstCol.PhysicalNumber))
                                        {
                                            indexFields[dstCol.PhysicalNumber] = new SourceFieldData(false, false, raw, IsLvalPayload: false);
                                        }
                                        if (autoCol is not null && dstCol.PhysicalNumber == autoCol.PhysicalNumber && raw.Length >= 4)
                                        {
                                            int val = BinaryPrimitives.ReadInt32LittleEndian(raw);
                                            if (!hasAutoValue || val > maxAuto)
                                            {
                                                maxAuto = val;
                                                hasAutoValue = true;
                                            }
                                        }
                                    }
                                    break;
                                }
                            default:
                                return CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{plan.Object.Name}' row {root} col '{srcCol.Name}': {read.Failure}", estimatedLiveBytes: estimatedLiveBytes);
                        }
                    }

                    if (!RowEncoder.TryEncode(targetDef, encodedFields, d, out byte[]? rowBytes, out string? rowFail))
                    {
                        return CompactFileResult.Fail(CompactFailureKind.NotModelled, $"table '{plan.Object.Name}' row {root}: {rowFail}", "NotModelled.CompactOverflowRow", estimatedLiveBytes: estimatedLiveBytes);
                    }

                    byte dstSlot;
                    if (currentDataPage == 0 || !DataPages.TryAppendRow(currentDataPageBuf, rowBytes!, d, out dstSlot, out _))
                    {
                        if (currentDataPage != 0)
                        {
                            if (DataPageHasFreeSpace(currentDataPageBuf, d))
                            {
                                dataFreePages.Add(currentDataPage);
                            }
                            if (!sink.TryWritePage(currentDataPage, currentDataPageBuf, out string? wFail))
                            {
                                return CompactFileResult.Fail(CompactFailureKind.Malformed, wFail!, estimatedLiveBytes: estimatedLiveBytes);
                            }
                        }
                        if (!sink.TryAllocatePage(out currentDataPage))
                        {
                            return CompactFileResult.Fail(CompactFailureKind.SizeLimitExceeded, $"Compacted output exceeded page limit {sink.MaxPages} while writing table '{plan.Object.Name}'.", estimatedLiveBytes: estimatedLiveBytes);
                        }
                        DataPages.Initialize(currentDataPageBuf, plan.TdefPage, d);
                        dataPages.Add(currentDataPage);
                        if (!DataPages.TryAppendRow(currentDataPageBuf, rowBytes!, d, out dstSlot, out string? appendFail))
                        {
                            return CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{plan.Object.Name}' row {root}: {appendFail}", estimatedLiveBytes: estimatedLiveBytes);
                        }
                    }

                    liveRowCount++;
                    if (liveRowCount > LargeFileMode.MaxRowsPerTable)
                    {
                        return CompactFileResult.Fail(CompactFailureKind.SizeLimitExceeded, $"table '{plan.Object.Name}' exceeds single-table row limit {LargeFileMode.MaxRowsPerTable} (D-LARGE-6).", estimatedLiveBytes: estimatedLiveBytes);
                    }

                    // Inline index-key projection directly into ExternalIndexSorter (placedRows completely eliminated!).
                    if (physIdxCount > 0)
                    {
                        var keyRow = new SourceRawRow(indexFields!);
                        for (int pIdx = 0; pIdx < physIdxCount; pIdx++)
                        {
                            PhysicalIndex phys = targetDef.PhysicalIndexes[pIdx];
                            bool ignoreNulls = (phys.Flags & 0x02) != 0;
                            if (ignoreNulls && AllIndexColumnsNull(phys.Columns, targetColsByPhys, keyRow))
                            {
                                continue;
                            }
                            if (!TryEncodeCompositeIndexKey(
                                phys.Columns, targetColsByPhys, keyRow, targetSort,
                                ref indexColScratches[pIdx], finalKeyBuf, out int keyLen, out CompactResult? keyFail))
                            {
                                return FromCompactResult(keyFail!, estimatedLiveBytes);
                            }
                            byte[] fullEntry = new byte[keyLen + 4];
                            finalKeyBuf[..keyLen].CopyTo(fullEntry);
                            NewDatabaseSynthesizer.WriteLeafTrailer(fullEntry.AsSpan(keyLen), currentDataPage, dstSlot);
                            sorters[pIdx].Add(fullEntry);
                        }
                    }
                }
            }

            if (mapFailures.Count > 0)
            {
                return CompactFileResult.Fail(CompactFailureKind.Malformed, $"table '{plan.Object.Name}': {string.Join("; ", mapFailures)}", estimatedLiveBytes: estimatedLiveBytes);
            }

            // Flush final data page and all open LVAL pages.
            if (currentDataPage != 0)
            {
                if (DataPageHasFreeSpace(currentDataPageBuf, d))
                {
                    dataFreePages.Add(currentDataPage);
                }
                if (!sink.TryWritePage(currentDataPage, currentDataPageBuf, out string? wFail))
                {
                    return CompactFileResult.Fail(CompactFailureKind.Malformed, wFail!, estimatedLiveBytes: estimatedLiveBytes);
                }
            }
            foreach (StreamingLvalColumnWriter lw in lvalWriters.Values)
            {
                if (!lw.TryFlushCurrent(out string? lwFail))
                {
                    return CompactFileResult.Fail(CompactFailureKind.Malformed, lwFail!, estimatedLiveBytes: estimatedLiveBytes);
                }
            }

            // Build every physical index bottom-up from its ExternalIndexSorter and immediately dispose the sorter!
            var finalPhys = new PhysicalIndexSpec[physIdxCount];
            var indexOwnedPages = new List<uint[]>(physIdxCount);
            for (int pIdx = 0; pIdx < physIdxCount; pIdx++)
            {
                totalSpillRuns += sorters[pIdx].SpillRunCount;
                if (!TryBuildIndexBTreeStreaming(
                    sorters[pIdx].ReadSorted(),
                    plan.TdefPage,
                    sink,
                    d,
                    out uint rootPage,
                    out uint[] owned,
                    out uint entryCount,
                    out uint uniqueCount,
                    out CompactFailureKind ixFailKind,
                    out string? ixFail))
                {
                    return CompactFileResult.Fail(ixFailKind, ixFail!, estimatedLiveBytes: estimatedLiveBytes);
                }
                sorters[pIdx].Dispose();
                indexOwnedPages.Add(owned);
                finalPhys[pIdx] = plan.ProvisionalSpec.PhysicalIndexes[pIdx] with
                {
                    RootPage = rootPage,
                    EntryCount = entryCount,
                    UniqueEntryCount = uniqueCount,
                };
            }

            // Write table UsageMaps (relocating overflowing Type 0x01 maps to dedicated owner=0 pages per D-LARGE-5).
            var mapSlotPages = new List<uint[]>(2 + (plan.LvalPhysCols.Length * 2) + physIdxCount)
            {
                dataPages.ToArray(),
                dataFreePages.ToArray(),
            };
            foreach (ushort physCol in plan.LvalPhysCols)
            {
                StreamingLvalColumnWriter lw = lvalWriters[physCol];
                mapSlotPages.Add([.. lw.OwnedPages]);
                mapSlotPages.Add([.. lw.FreePages]);
            }
            mapSlotPages.AddRange(indexOwnedPages);

            if (!TryWriteFlexibleUsageMapsStreaming(
                plan.PrimaryMapPage,
                mapSlotPages,
                sink,
                d,
                out RowLocator[] finalSlotLocators,
                ref anyMapExceedsStandardPointers,
                ref anyRelocatedMapPageAbove2GiB,
                out CompactFailureKind mapFailKind,
                out string? mapFail))
            {
                return CompactFileResult.Fail(mapFailKind, mapFail!, estimatedLiveBytes: estimatedLiveBytes);
            }

            // Patch relocated map locators and FK RelatedTable/RelatedIndex into final TableDefSpec.
            var finalLvalMaps = new LvalColumnMapSpec[plan.LvalPhysCols.Length];
            for (int i = 0; i < plan.LvalPhysCols.Length; i++)
            {
                finalLvalMaps[i] = new LvalColumnMapSpec(
                    plan.LvalPhysCols[i],
                    finalSlotLocators[2 + (i * 2)],
                    finalSlotLocators[3 + (i * 2)]);
            }
            for (int i = 0; i < physIdxCount; i++)
            {
                finalPhys[i] = finalPhys[i] with { OwnedMap = finalSlotLocators[2 + (plan.LvalPhysCols.Length * 2) + i] };
            }

            LogicalIndexSpec[] finalLog = plan.HasForeignKeyToRemap
                ? [.. plan.ProvisionalSpec.LogicalIndexes.Select(li =>
                    {
                        if (li.RelatedTable == 0 || !idMap.TryGetValue((int)li.RelatedTable, out int newRelId))
                        {
                            return li;
                        }
                        uint newRelIdx = li.RelatedIndex != 0xFFFFFFFFu && logicalIndexMap.TryGetValue(((int)li.RelatedTable, li.RelatedIndex), out uint mappedIdx)
                            ? mappedIdx
                            : li.RelatedIndex;
                        return li with { RelatedTable = (uint)newRelId, RelatedIndex = newRelIdx };
                    })]
                : [.. plan.ProvisionalSpec.LogicalIndexes];

            uint newAutoNumber = autoCol is not null ? (hasAutoValue ? unchecked((uint)maxAuto) : 0u) : 0u;
            uint newComplexAutoNumber = srcDef.ComplexAutoNumber == 0
                ? 0u
                : (!dstIsAccdb || liveRowCount == 0 || !srcDef.Columns.Any(c => c.TypeCode == ComplexColumnTypeCode))
                    ? 0u
                    : srcDef.ComplexAutoNumber + 1u;

            TableDefSpec finalSpec = plan.ProvisionalSpec with
            {
                RowCount = (uint)liveRowCount,
                AutoNumber = newAutoNumber,
                ComplexAutoNumber = newComplexAutoNumber,
                OwnedMap = finalSlotLocators[0],
                FreeMap = finalSlotLocators[1],
                PhysicalIndexes = finalPhys,
                LogicalIndexes = finalLog,
                LvalColumnMaps = finalLvalMaps,
            };

            byte[][] tdefPages = new byte[plan.TdefPageNumbers.Length][];
            for (int i = 0; i < tdefPages.Length; i++)
            {
                tdefPages[i] = new byte[d.PageSize];
            }
            TableDefEncoder.EncodePages(tdefPages, plan.TdefPageNumbers, finalSpec, d);
            for (int i = 0; i < tdefPages.Length; i++)
            {
                if (!sink.TryWritePage(plan.TdefPageNumbers[i], tdefPages[i], out string? tdWriteFail))
                {
                    return CompactFileResult.Fail(CompactFailureKind.Malformed, tdWriteFail!, estimatedLiveBytes: estimatedLiveBytes);
                }
            }
            return null;
        }
        catch (IOException ex)
        {
            CompactFailureKind kind = ex.Message.Contains("err=112", StringComparison.Ordinal)
                ? CompactFailureKind.InsufficientSpace
                : CompactFailureKind.Malformed;
            return CompactFileResult.Fail(kind, $"External index sort I/O failure on table '{plan.Object.Name}': {ex.Message}", estimatedLiveBytes: estimatedLiveBytes);
        }
        finally
        {
            for (int i = 0; i < sorters.Length; i++)
            {
                sorters[i]?.Dispose();
            }
        }
    }

    private sealed class StreamingLvalColumnWriter(StreamingCompactSink sink, FormatDescriptor d)
    {
        private readonly byte[] _currentPageBuf = new byte[d.PageSize];
        private uint _currentPage;
        private uint _chainTick = 1;
        public List<uint> OwnedPages { get; } = [];
        public List<uint> FreePages { get; } = [];

        public bool TryCopyStreamingFromSource(
            ReadOnlySpan<byte> sourceRefSlice,
            PageSource srcPages,
            ulong srcPageCount,
            bool captureIndexPrefix,
            out byte[]? dstRefBytes,
            out byte[]? capturedPrefix,
            out LongValueForm? form,
            out CompactFailureKind failureKind,
            out string? failure)
        {
            dstRefBytes = null;
            capturedPrefix = null;
            form = null;
            failureKind = CompactFailureKind.None;
            failure = null;

            LongValuePlan? plan = LongValuePlan.Inspect(sourceRefSlice, out string? planFail);
            if (plan is null)
            {
                failureKind = CompactFailureKind.Malformed;
                failure = planFail ?? "malformed LVAL header";
                return false;
            }
            form = plan.Form;

            if (plan.Form == LongValueForm.Inline)
            {
                ReadOnlySpan<byte> payload = sourceRefSlice.Slice(LongValuePlan.DefinitionBytes, (int)plan.Length);
                if (captureIndexPrefix)
                {
                    capturedPrefix = payload.ToArray();
                }
                dstRefBytes = LongValuePlan.EncodeInline(payload);
                return true;
            }

            if (plan.Form == LongValueForm.SingleRow)
            {
                if (plan.First.Page == 0 || plan.First.Page >= srcPageCount)
                {
                    failureKind = CompactFailureKind.Malformed;
                    failure = $"SingleRow LVAL page {plan.First.Page} out of bounds";
                    return false;
                }
                byte[] singlePayload;
                using (PinLeaseResult pin = srcPages.PinLease(plan.First.Page))
                {
                    if (!pin.Succeeded || !DataPages.IsLvalPage(pin.Bytes, d))
                    {
                        failureKind = CompactFailureKind.Malformed;
                        failure = $"SingleRow LVAL page {plan.First.Page} unreadable or not LVAL";
                        return false;
                    }
                    SlotView? sv = DataPages.CheckedSlot(pin.Bytes, plan.First.Row, d, out string? svFail);
                    if (sv is not { Deleted: false } s || s.Length < plan.Length)
                    {
                        failureKind = CompactFailureKind.Malformed;
                        failure = svFail ?? $"SingleRow LVAL slot ({plan.First.Page},{plan.First.Row}) invalid";
                        return false;
                    }
                    singlePayload = pin.Bytes.Slice(s.Start, (int)plan.Length).ToArray();
                }
                if (captureIndexPrefix)
                {
                    capturedPrefix = singlePayload;
                }
                return TryWriteSingleRowPayload(singlePayload, out dstRefBytes, out failureKind, out failure);
            }

            // Chained LVAL (> 3,816 bytes): stream chunk-by-chunk directly from source LVAL pages into target sink
            // without ever materializing the full LVAL payload in RAM (removing the 64 MiB cap; A-04 §6.4 P1).
            var visited = new HashSet<RowId>();
            RowLocator srcCur = plan.First;
            uint remaining = plan.Length;
            uint stamp = _chainTick++;
            uint firstDstPage = 0;
            uint prevDstPage = 0;
            byte[] prevChunkPageBuf = ArrayPool<byte>.Shared.Rent(d.PageSize);
            byte[] chunkWorkBuf = ArrayPool<byte>.Shared.Rent(d.PageSize);
            byte[]? prefixAcc = captureIndexPrefix ? new byte[Math.Min((int)Math.Min(plan.Length, 1024u), 1024)] : null;
            int prefixFilled = 0;

            try
            {
                while (remaining > 0)
                {
                    if (srcCur.Page == 0 || srcCur.Page >= srcPageCount || !visited.Add(RowId.From(srcCur)))
                    {
                        failureKind = CompactFailureKind.Malformed;
                        failure = $"Chained LVAL broken or cyclic link at ({srcCur.Page},{srcCur.Row})";
                        return false;
                    }

                    // Gate 4 Finding #2: a 4 KiB source LVAL slot can legally hold up to 4,076 payload bytes
                    // (4,080 max slot - 4-byte nextSrc). Re-chunk any 4,073..4,076-byte source slot across
                    // destination ChainChunkPayloadMax (4,072) pages without dropping bytes!
                    byte[]? oversizedSrcPayload = null;
                    int srcPayloadLen;
                    RowLocator nextSrc;
                    using (PinLeaseResult pin = srcPages.PinLease(srcCur.Page))
                    {
                        if (!pin.Succeeded || !DataPages.IsLvalPage(pin.Bytes, d))
                        {
                            failureKind = CompactFailureKind.Malformed;
                            failure = $"Chained LVAL page {srcCur.Page} unreadable or not LVAL";
                            return false;
                        }
                        SlotView? sv = DataPages.CheckedSlot(pin.Bytes, srcCur.Row, d, out string? svFail);
                        if (sv is not { Deleted: false } s || s.Length < 4)
                        {
                            failureKind = CompactFailureKind.Malformed;
                            failure = svFail ?? $"Chained LVAL slot ({srcCur.Page},{srcCur.Row}) invalid";
                            return false;
                        }
                        ReadOnlySpan<byte> rawSlot = pin.Bytes.Slice(s.Start, s.Length);
                        nextSrc = RowLocator.Decode(rawSlot[..4]);
                        int available = s.Length - 4;
                        srcPayloadLen = (int)Math.Min((uint)available, remaining);
                        if (srcPayloadLen <= LongValuePlan.ChainChunkPayloadMax)
                        {
                            rawSlot.Slice(4, srcPayloadLen).CopyTo(chunkWorkBuf.AsSpan(4));
                        }
                        else
                        {
                            oversizedSrcPayload = rawSlot.Slice(4, srcPayloadLen).ToArray();
                        }
                    }

                    int srcOffset = 0;
                    while (srcOffset < srcPayloadLen || (srcPayloadLen == 0 && srcOffset == 0))
                    {
                        int chunkDataLen = Math.Min(LongValuePlan.ChainChunkPayloadMax, srcPayloadLen - srcOffset);
                        if (oversizedSrcPayload is not null)
                        {
                            oversizedSrcPayload.AsSpan(srcOffset, chunkDataLen).CopyTo(chunkWorkBuf.AsSpan(4));
                        }

                        if (prefixAcc is not null && prefixFilled < prefixAcc.Length)
                        {
                            int take = Math.Min(chunkDataLen, prefixAcc.Length - prefixFilled);
                            chunkWorkBuf.AsSpan(4, take).CopyTo(prefixAcc.AsSpan(prefixFilled, take));
                            prefixFilled += take;
                        }

                        if (!sink.TryAllocatePage(out uint dstChunkPage))
                        {
                            failureKind = CompactFailureKind.SizeLimitExceeded;
                            failure = $"Compacted output exceeded page limit {sink.MaxPages} while streaming LVAL chain.";
                            return false;
                        }
                        OwnedPages.Add(dstChunkPage);
                        if (firstDstPage == 0)
                        {
                            firstDstPage = dstChunkPage;
                        }

                        if (prevDstPage != 0)
                        {
                            // Patch next-chunk RowLocator into the previous buffered LVAL chunk page and flush it.
                            SlotView prevSlot = DataPages.CheckedSlot(prevChunkPageBuf, 0, d, out _)!.Value;
                            new RowLocator(dstChunkPage, 0).Encode(prevChunkPageBuf.AsSpan(prevSlot.Start, 4));
                            if (!sink.TryWritePage(prevDstPage, prevChunkPageBuf, out failure))
                            {
                                failureKind = CompactFailureKind.Malformed;
                                return false;
                            }
                        }

                        InitializeLvalPage(prevChunkPageBuf, d);
                        if (dstChunkPage == firstDstPage)
                        {
                            BinaryPrimitives.WriteUInt32LittleEndian(prevChunkPageBuf.AsSpan(8), stamp);
                        }
                        chunkWorkBuf.AsSpan(0, 4).Clear(); // next-locator patched on next iteration (or stays 0 for final chunk)
                        if (!DataPages.TryAppendRow(prevChunkPageBuf, chunkWorkBuf.AsSpan(0, 4 + chunkDataLen), d, out _, out string? appFail, lval: true))
                        {
                            failureKind = CompactFailureKind.Malformed;
                            failure = $"Chained LVAL chunk append failed: {appFail}";
                            return false;
                        }

                        prevDstPage = dstChunkPage;
                        remaining -= (uint)chunkDataLen;
                        srcOffset += chunkDataLen;
                        if (srcPayloadLen == 0)
                        {
                            break;
                        }
                    }

                    srcCur = nextSrc;
                }

                if (prevDstPage != 0)
                {
                    if (!sink.TryWritePage(prevDstPage, prevChunkPageBuf, out failure))
                    {
                        failureKind = CompactFailureKind.Malformed;
                        return false;
                    }
                }

                if (prefixAcc is not null)
                {
                    capturedPrefix = prefixFilled == prefixAcc.Length ? prefixAcc : prefixAcc[..prefixFilled];
                }
                dstRefBytes = LongValuePlan.EncodeReference(LongValueForm.Chain, plan.Length, new RowLocator(firstDstPage, 0), stamp);
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(prevChunkPageBuf, clearArray: true);
                ArrayPool<byte>.Shared.Return(chunkWorkBuf, clearArray: true);
            }
        }

        private bool TryWriteSingleRowPayload(
            ReadOnlySpan<byte> payload,
            out byte[]? dstRefBytes,
            out CompactFailureKind failureKind,
            out string? failure)
        {
            dstRefBytes = null;
            failureKind = CompactFailureKind.None;
            failure = null;

            if (payload.Length <= LongValuePlan.InlinePayloadMax)
            {
                dstRefBytes = LongValuePlan.EncodeInline(payload);
                return true;
            }

            byte slot;
            if (_currentPage == 0 || !DataPages.TryAppendRow(_currentPageBuf, payload, d, out slot, out _, lval: true))
            {
                if (!TryFlushCurrent(out failure))
                {
                    failureKind = CompactFailureKind.Malformed;
                    return false;
                }
                if (!sink.TryAllocatePage(out _currentPage))
                {
                    failureKind = CompactFailureKind.SizeLimitExceeded;
                    failure = $"Compacted output exceeded page limit {sink.MaxPages} while allocating LVAL page.";
                    return false;
                }
                InitializeLvalPage(_currentPageBuf, d);
                OwnedPages.Add(_currentPage);
                if (!DataPages.TryAppendRow(_currentPageBuf, payload, d, out slot, out string? appFail, lval: true))
                {
                    failureKind = CompactFailureKind.Malformed;
                    failure = $"LVAL row of {payload.Length} bytes did not fit fresh LVAL page: {appFail}";
                    return false;
                }
            }
            dstRefBytes = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)payload.Length, new RowLocator(_currentPage, slot), stamp: 0);
            return true;
        }

        public bool TryFlushCurrent(out string? failure)
        {
            failure = null;
            if (_currentPage == 0)
            {
                return true;
            }
            if (LvalPageHasFreeSpace(_currentPageBuf, d))
            {
                FreePages.Add(_currentPage);
            }
            bool ok = sink.TryWritePage(_currentPage, _currentPageBuf, out failure);
            _currentPage = 0;
            return ok;
        }
    }

    // -------------------------------------------------------------------------
    // Streaming bottom-up B-tree index builder
    // -------------------------------------------------------------------------

    private static bool TryBuildIndexBTreeStreaming(
        IEnumerable<byte[]> sortedEntries,
        uint ownerTdefPage,
        StreamingCompactSink sink,
        FormatDescriptor d,
        out uint rootPage,
        out uint[] ownedPages,
        out uint entryCount,
        out uint uniqueEntryCount,
        out CompactFailureKind failureKind,
        out string? failure)
    {
        rootPage = 0;
        ownedPages = [];
        entryCount = 0;
        uniqueEntryCount = 0;
        failureKind = CompactFailureKind.None;
        failure = null;

        int maxArea = d.IndexPage.EntryAreaBytes;
        var owned = new List<uint>();
        var leafChildren = new List<(uint Page, byte[] MaxEntry)>();

        var current = new List<byte[]>();
        int rawSum = 0;
        int currentPrefix = 0;
        byte[]? prevKey = null;
        long totalEntries = 0;
        long distinctKeys = 0;

        byte[] pageBuf = ArrayPool<byte>.Shared.Rent(d.PageSize);
        byte[] prevLeafBuf = ArrayPool<byte>.Shared.Rent(d.PageSize);
        uint prevLeafPage = 0;
        bool hasPrevLeaf = false;

        try
        {
            bool FlushLeaf(List<byte[]> entries, int prefix, out CompactFailureKind fk, out string? f)
            {
                fk = CompactFailureKind.None;
                f = null;
                if (!sink.TryAllocatePage(out uint lp))
                {
                    fk = CompactFailureKind.SizeLimitExceeded;
                    f = $"Compacted output exceeded page limit {sink.MaxPages} while allocating index leaf page.";
                    return false;
                }
                IndexPages.InitializeLeaf(pageBuf, ownerTdefPage, d);
                if (!IndexPages.TryWriteEntries(pageBuf, entries, prefix, d, out string? wf))
                {
                    fk = CompactFailureKind.Malformed;
                    f = $"Streaming index leaf write failed: {wf}";
                    return false;
                }

                if (hasPrevLeaf)
                {
                    // Link prevLeaf -> lp and flush prevLeaf.
                    uint prevPrev = leafChildren.Count >= 2 ? leafChildren[^2].Page : 0;
                    IndexPages.SetPeers(prevLeafBuf, prevPrev, lp, d);
                    if (!sink.TryWritePage(prevLeafPage, prevLeafBuf, out f))
                    {
                        fk = CompactFailureKind.Malformed;
                        return false;
                    }
                    IndexPages.SetPeers(pageBuf, prevLeafPage, 0, d);
                }

                Buffer.BlockCopy(pageBuf, 0, prevLeafBuf, 0, d.PageSize);
                prevLeafPage = lp;
                hasPrevLeaf = true;

                owned.Add(lp);
                leafChildren.Add((lp, entries[^1]));
                return true;
            }

            foreach (byte[] entry in sortedEntries)
            {
                totalEntries++;
                int keyLen = Math.Max(0, entry.Length - 4);
                ReadOnlySpan<byte> keySpan = entry.AsSpan(0, keyLen);
                if (prevKey is null || !keySpan.SequenceEqual(prevKey))
                {
                    distinctKeys++;
                    prevKey = keySpan.ToArray();
                }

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

                if (!FlushLeaf(current, currentPrefix, out failureKind, out failure))
                {
                    return false;
                }
                current = [entry];
                rawSum = entry.Length;
                currentPrefix = 0;
            }

            if (current.Count > 0)
            {
                if (!FlushLeaf(current, currentPrefix, out failureKind, out failure))
                {
                    return false;
                }
            }

            if (!hasPrevLeaf)
            {
                // Empty index -> single empty leaf.
                if (!sink.TryAllocatePage(out uint emptyLeaf))
                {
                    failureKind = CompactFailureKind.SizeLimitExceeded;
                    failure = $"Compacted output exceeded page limit {sink.MaxPages} while allocating empty index leaf.";
                    return false;
                }
                IndexPages.InitializeLeaf(pageBuf, ownerTdefPage, d);
                if (!sink.TryWritePage(emptyLeaf, pageBuf, out failure))
                {
                    failureKind = CompactFailureKind.Malformed;
                    return false;
                }
                rootPage = emptyLeaf;
                ownedPages = [emptyLeaf];
                entryCount = 0;
                uniqueEntryCount = 0;
                return true;
            }

            // Flush the final buffered leaf page.
            if (!sink.TryWritePage(prevLeafPage, prevLeafBuf, out failure))
            {
                failureKind = CompactFailureKind.Malformed;
                return false;
            }

            // Build interior levels bottom-up.
            var levelChildren = leafChildren;
            int level = 1;
            while (levelChildren.Count > 1)
            {
                var nextLevel = new List<(uint Page, byte[] MaxEntry)>();
                int idx = 0;
                while (idx < levelChildren.Count)
                {
                    var interiorEntries = new List<byte[]>();
                    int intUsed = 0;
                    while (idx + 1 < levelChildren.Count)
                    {
                        byte[] ie = IndexPages.InteriorEntry(levelChildren[idx].MaxEntry, levelChildren[idx].Page);
                        if (interiorEntries.Count > 0 && intUsed + ie.Length > maxArea)
                        {
                            break;
                        }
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

                    if (!sink.TryAllocatePage(out uint intPage))
                    {
                        failureKind = CompactFailureKind.SizeLimitExceeded;
                        failure = $"Compacted output exceeded page limit {sink.MaxPages} while allocating interior index page.";
                        return false;
                    }
                    IndexPages.InitializeLeaf(pageBuf, ownerTdefPage, d);
                    if (!IndexPages.TryMakeInterior(pageBuf, interiorEntries, tailChild, level, d, out string? mf))
                    {
                        failureKind = CompactFailureKind.Malformed;
                        failure = $"Interior index page build failed: {mf}";
                        return false;
                    }
                    if (!sink.TryWritePage(intPage, pageBuf, out failure))
                    {
                        failureKind = CompactFailureKind.Malformed;
                        return false;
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
                        if (!sink.TryReadPage(nextLevel[i].Page, pageBuf, out failure))
                        {
                            failureKind = CompactFailureKind.Malformed;
                            return false;
                        }
                        IndexPages.SetPeers(pageBuf, prev, next, d);
                        if (!sink.TryWritePage(nextLevel[i].Page, pageBuf, out failure))
                        {
                            failureKind = CompactFailureKind.Malformed;
                            return false;
                        }
                    }
                }
                levelChildren = nextLevel;
                level++;
            }

            rootPage = levelChildren[0].Page;
            ownedPages = [.. owned];
            entryCount = (uint)Math.Min(totalEntries, uint.MaxValue);
            uniqueEntryCount = (uint)Math.Min(distinctKeys, LargeFileMode.MaxRowsPerTable);
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pageBuf, clearArray: true);
            ArrayPool<byte>.Shared.Return(prevLeafBuf, clearArray: true);
        }
    }

    // -------------------------------------------------------------------------
    // Streaming UsageMap writer (with D-LARGE-5 dedicated page relocation)
    // and Page 1 global UsageMap writer (with Block-512 tail clamp)
    // -------------------------------------------------------------------------

    private static bool TryWriteFlexibleUsageMapsStreaming(
        uint primaryMapPage,
        IReadOnlyList<uint[]> slotPages,
        StreamingCompactSink sink,
        FormatDescriptor d,
        out RowLocator[] finalLocators,
        ref bool anyMapExceedsStandardPointers,
        ref bool anyRelocatedMapPageAbove2GiB,
        out CompactFailureKind failureKind,
        out string? failure)
    {
        finalLocators = new RowLocator[slotPages.Count];
        failureKind = CompactFailureKind.None;
        failure = null;

        byte[] primaryBuf = new byte[d.PageSize];
        DataPages.Initialize(primaryBuf, owner: 0, d);

        for (int i = 0; i < slotPages.Count; i++)
        {
            uint[] set = slotPages[i];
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
                    if (!TryEncodeType1ReferenceMapStreaming(
                        set, sink, d, out decl, out int pointerCount, out failureKind, out failure))
                    {
                        return false;
                    }
                    if (pointerCount > LargeFileMode.StandardMaxReferenceMapPointers)
                    {
                        anyMapExceedsStandardPointers = true;
                    }
                }
            }

            if (DataPages.TryAppendRow(primaryBuf, decl, d, out byte slot, out _))
            {
                finalLocators[i] = new RowLocator(primaryMapPage, slot);
            }
            else
            {
                // D-LARGE-5 (A-04 §4.2, §6.4): relocate overflowing UsageMap to a dedicated owner=0 UsageMap page
                // (never emitting 0x4000 overflow stubs on UsageMap rows!).
                if (!sink.TryAllocatePage(out uint dedicatedMapPage))
                {
                    failureKind = CompactFailureKind.SizeLimitExceeded;
                    failure = $"Compacted output exceeded page limit {sink.MaxPages} while relocating UsageMap slot {i}.";
                    return false;
                }
                byte[] dedicatedBuf = new byte[d.PageSize];
                DataPages.Initialize(dedicatedBuf, owner: 0, d);
                if (!DataPages.TryAppendRow(dedicatedBuf, decl, d, out byte dedSlot, out string? dedFail))
                {
                    failureKind = CompactFailureKind.Malformed;
                    failure = $"Dedicated UsageMap page {dedicatedMapPage} append failed: {dedFail}";
                    return false;
                }
                if (!sink.TryWritePage(dedicatedMapPage, dedicatedBuf, out failure))
                {
                    failureKind = CompactFailureKind.Malformed;
                    return false;
                }
                if (dedicatedMapPage >= LargeFileMode.StandardMaxPages)
                {
                    anyRelocatedMapPageAbove2GiB = true;
                }
                finalLocators[i] = new RowLocator(dedicatedMapPage, dedSlot);
            }
        }

        if (!sink.TryWritePage(primaryMapPage, primaryBuf, out failure))
        {
            failureKind = CompactFailureKind.Malformed;
            return false;
        }
        return true;
    }

    private static bool TryEncodeType1ReferenceMapStreaming(
        uint[] setPages,
        StreamingCompactSink sink,
        FormatDescriptor d,
        out byte[] decl,
        out int pointerCount,
        out CompactFailureKind failureKind,
        out string? failure)
    {
        decl = [];
        pointerCount = 0;
        failureKind = CompactFailureKind.None;
        failure = null;

        MapRules m = d.Map;
        int bitsPerPage = (d.PageSize - m.BitmapPageBodyOffset) * 8;
        var byBlock = new SortedDictionary<int, byte[]>();
        int maxBlock = 0;
        foreach (uint p in setPages)
        {
            int bIdx = (int)(p / (uint)bitsPerPage);
            if (bIdx >= LargeFileMode.MaxReferenceMapPointers)
            {
                failureKind = CompactFailureKind.SizeLimitExceeded;
                failure = $"Page {p} exceeds 64 GiB reference UsageMap block limit ({LargeFileMode.MaxReferenceMapPointers}).";
                return false;
            }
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

        pointerCount = Math.Max(LargeFileMode.StandardMaxReferenceMapPointers, maxBlock + 1);
        decl = new byte[m.ReferencePointersOffset + (pointerCount * m.ReferencePointerBytes)];
        m.Type.Write(decl, 1);

        foreach ((int bIdx, byte[] bmp) in byBlock)
        {
            if (!sink.TryAllocatePage(out uint bp))
            {
                failureKind = CompactFailureKind.SizeLimitExceeded;
                failure = $"Compacted output exceeded page limit {sink.MaxPages} while allocating UsageMap bitmap page.";
                return false;
            }
            if (!sink.TryWritePage(bp, bmp, out failure))
            {
                failureKind = CompactFailureKind.Malformed;
                return false;
            }
            BinaryPrimitives.WriteUInt32LittleEndian(
                decl.AsSpan(m.ReferencePointersOffset + (bIdx * m.ReferencePointerBytes), 4),
                bp);
        }
        return true;
    }

    private static bool TryWriteGlobalUsageMapStreaming(
        StreamingCompactSink sink,
        uint targetMaxPages,
        FormatDescriptor d,
        out CompactFailureKind failureKind,
        out string? failure)
    {
        failureKind = CompactFailureKind.None;
        failure = null;

        byte[] page1 = new byte[d.PageSize];
        DataPages.Initialize(page1, owner: 1, d);
        MapRules m = d.Map;
        uint totalPages = sink.PageCount;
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
            while ((ulong)totalPages + (ulong)bitmapPageCount > (ulong)bitmapPageCount * (ulong)bitsPerPage)
            {
                bitmapPageCount++;
            }
            if (bitmapPageCount > LargeFileMode.MaxReferenceMapPointers)
            {
                failureKind = CompactFailureKind.SizeLimitExceeded;
                failure = $"Compacted database requires {bitmapPageCount} global bitmap blocks exceeding 64 GiB limit ({LargeFileMode.MaxReferenceMapPointers}).";
                return false;
            }

            // Enforce finalTotalPages <= targetMaxPages INCLUDING global bitmap pages (A-04 §6.4).
            if ((ulong)totalPages + (ulong)bitmapPageCount > targetMaxPages)
            {
                failureKind = CompactFailureKind.SizeLimitExceeded;
                failure = $"Compacted output ({(ulong)totalPages + (ulong)bitmapPageCount} pages including {bitmapPageCount} global bitmap pages) exceeds target page limit {targetMaxPages}.";
                return false;
            }

            uint[] bmpPages = new uint[bitmapPageCount];
            for (int b = 0; b < bitmapPageCount; b++)
            {
                if (!sink.TryAllocatePage(out bmpPages[b]))
                {
                    failureKind = CompactFailureKind.SizeLimitExceeded;
                    failure = $"Compacted output exceeded page limit {targetMaxPages} while allocating global bitmap page {b}.";
                    return false;
                }
            }

            uint finalTotalPages = sink.PageCount;
            byte[] bmpBuf = ArrayPool<byte>.Shared.Rent(d.PageSize);
            try
            {
                for (int b = 0; b < bitmapPageCount; b++)
                {
                    bmpBuf.AsSpan(0, d.PageSize).Clear();
                    bmpBuf[0] = 0x05;
                    bmpBuf[1] = 0x01;
                    Span<byte> body = bmpBuf.AsSpan(m.BitmapPageBodyOffset, d.PageSize - m.BitmapPageBodyOffset);
                    body.Fill(0xFF);

                    ulong blockStart = (ulong)b * (ulong)bitsPerPage;
                    ulong blockEnd = blockStart + (ulong)bitsPerPage;
                    if (blockStart < finalTotalPages)
                    {
                        ulong allocatedInBlock = Math.Min(finalTotalPages, blockEnd) - blockStart;
                        int fullZeroBytes = (int)(allocatedInBlock / 8);
                        if (fullZeroBytes > 0)
                        {
                            body[..fullZeroBytes].Clear();
                        }
                        int remBits = (int)(allocatedInBlock & 7);
                        if (remBits > 0 && fullZeroBytes < body.Length)
                        {
                            body[fullZeroBytes] &= (byte)(0xFF << remBits);
                        }
                    }

                    // A-04 §§4.1, 6.4 (T-LARGE-06): Block 512 covers pages 16,760,832..16,777,215 (16,384 valid bits).
                    // MUST clear bits 16,384..32,735 (bytes 2048..4091) to 0 so page 0x0100_0000 is never allocatable.
                    if (b == LargeFileMode.MaxReferenceMapPointers - 1)
                    {
                        int tailStartByte = LargeFileMode.LastBlockValidBits / 8;
                        body[tailStartByte..].Clear();
                    }

                    if (!sink.TryWritePage(bmpPages[b], bmpBuf.AsSpan(0, d.PageSize), out failure))
                    {
                        failureKind = CompactFailureKind.Malformed;
                        return false;
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bmpBuf, clearArray: true);
            }

            int pointerCount = Math.Max(LargeFileMode.StandardMaxReferenceMapPointers, bitmapPageCount);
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
        if (!DataPages.TryAppendRow(page1, slot0, d, out _, out string? fail)
            || !DataPages.TryAppendRow(page1, slot1, d, out _, out fail))
        {
            failureKind = CompactFailureKind.NotModelled;
            failure = $"Page 1 global usage map for {sink.PageCount} pages exceeds map page capacity: {fail}";
            return false;
        }
        if (!sink.TryWritePage(1, page1, out failure))
        {
            failureKind = CompactFailureKind.Malformed;
            return false;
        }
        return true;
    }
}
