using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

/// <summary>
/// Persisted <c>MSysDb.LvProp</c> <c>"CalcDbLargeFile"</c> (<c>dbBoolean = 1</c>, payload <c>0xFF</c> = <c>True</c>,
/// <c>0x00</c> = <c>False</c>) opt-in marker helpers (A-04 §2.2, <c>D-LARGE-2</c>, <c>RQ-LARGE-02</c>, Book v1.3 <c>RC-65</c>;
/// 15-char 63-byte inline MR2 layout verified by <c>evidence/r-large-1/lfm-prop-accdb</c> <c>b1675b0488.a1</c>).
/// </summary>
public static class LargeFileProperty
{
    /// <summary>Persisted DAO property name in <c>MSysDb.LvProp</c> (<c>"CalcDbLargeFile"</c>, 15 UTF-16 chars).</summary>
    public const string Name = LargeFileMode.LargeFilePropertyName;

    /// <summary>
    /// MR2 value-record flags byte for user-defined <c>MSysDb.LvProp</c> properties (<c>0x00</c>, observed on Page 17
    /// of <c>evidence/r-large-1/lfm-prop-accdb</c> <c>b1675b0488.a1</c>: <c>09 00 00 01 00 00 01 00 FF</c>).
    /// </summary>
    public const byte PropertyFlags = 0x00;

    /// <summary>Exact byte length of a standalone MR2 blob holding only <c>"CalcDbLargeFile"</c> (<c>63 &lt;= 64</c> inline limit).</summary>
    public const int StandaloneBlobBytes = 63;

    /// <summary>Create the <see cref="StoredProperty"/> record for <c>"CalcDbLargeFile"</c> (<c>0xFF</c> or <c>0x00</c>).</summary>
    public static StoredProperty CreateStoredProperty(bool enabled) =>
        new(Name, PropertyFlags, NativeTypes.Boolean, [enabled ? (byte)0xFF : (byte)0x00]);

    /// <summary>
    /// Encode the standalone 63-byte MR2 blob holding only <c>"CalcDbLargeFile"</c> (fits inline on Page 17 inside
    /// <see cref="LongValuePlan.InlinePayloadMax"/> = 64 bytes so an empty <see cref="LargeFileState.LargeCapable"/>
    /// ACCDB stays exactly 42 pages, 100% ACE-readable; 15-char 63-byte inline MR2 layout per <c>b1675b0488.a1</c>).
    /// </summary>
    public static byte[] EncodeStandaloneBlob(bool enabled = true)
    {
        byte[] blob = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ObjectValues, "", [CreateStoredProperty(enabled)])]);
        if (blob.Length != StandaloneBlobBytes)
        {
            throw new InvalidOperationException($"Expected {StandaloneBlobBytes}-byte standalone '{Name}' MR2 blob, got {blob.Length} bytes.");
        }
        return blob;
    }

    /// <summary>
    /// Decode <c>"CalcDbLargeFile"</c> from an already-materialized MR2 property blob.
    /// Sets <paramref name="enabled"/> to <see langword="null"/> when absent, <see langword="true"/> /
    /// <see langword="false"/> when present and valid, or returns <see langword="false"/> with <paramref name="failure"/>
    /// when the MR2 blob or property payload is malformed.
    /// </summary>
    public static bool TryReadFromBlob(ReadOnlySpan<byte> mr2Bytes, out bool? enabled, out string? failure)
    {
        enabled = null;
        failure = null;
        if (mr2Bytes.IsEmpty)
        {
            return true;
        }
        PropertyBlob? blob = PropertyBlob.Read(mr2Bytes, out failure);
        if (blob is null)
        {
            failure = $"MSysDb.LvProp MR2 blob: {failure}";
            return false;
        }
        PropertyMap? objectMap = blob.ObjectMap;
        if (objectMap is null)
        {
            return true;
        }
        StoredProperty? match = null;
        foreach (StoredProperty prop in objectMap.Properties)
        {
            if (string.Equals(prop.Name, Name, StringComparison.OrdinalIgnoreCase))
            {
                match = prop;
                break;
            }
        }
        if (match is null)
        {
            return true;
        }
        if (match.NativeType != NativeTypes.Boolean)
        {
            failure = $"MSysDb.LvProp '{Name}' has native type {match.NativeType}, expected Boolean ({NativeTypes.Boolean})";
            return false;
        }
        PropertyValue decoded = PropertyBlob.Decode(match);
        if (decoded.Failure is not null)
        {
            failure = $"MSysDb.LvProp '{Name}': {decoded.Failure}";
            return false;
        }
        enabled = decoded.Boolean;
        return true;
    }

    /// <summary>
    /// Find the <c>MSysDb</c> document row in <paramref name="snapshot"/> (<c>Databases</c> container, <c>Type = 2</c>,
    /// <c>Name = "MSysDb"</c>).
    /// </summary>
    public static CatalogEntry? FindMSysDbEntry(CatalogSnapshot snapshot, FormatDescriptor d)
    {
        CatalogEntry? databasesContainer = snapshot.Entries.FirstOrDefault(e =>
            e.ParentId == d.Catalog.TopLevelParent
            && string.Equals(e.Name, "Databases", StringComparison.Ordinal));
        if (databasesContainer is null)
        {
            return null;
        }
        return snapshot.Entries.FirstOrDefault(e =>
            e.ParentId == databasesContainer.Id
            && string.Equals(e.Name, "MSysDb", StringComparison.Ordinal));
    }

    /// <summary>
    /// Read <c>MSysDb.LvProp</c> <c>"CalcDbLargeFile"</c> from <paramref name="snapshot"/> (supporting inline Page 17,
    /// external <c>SingleRow</c>, and external <c>Chain</c> LVAL storage seamlessly).
    /// </summary>
    public static bool TryRead(
        CatalogSnapshot snapshot,
        PageSource source,
        FormatDescriptor d,
        out bool? enabled,
        out string? failure)
    {
        enabled = null;
        failure = null;
        CatalogEntry? msysDb = FindMSysDbEntry(snapshot, d);
        if (msysDb is null)
        {
            return true;
        }
        if (msysDb.Properties is { } preloaded)
        {
            return TryReadFromBlob(preloaded, out enabled, out failure);
        }

        ColumnDescriptor? lvPropCol = snapshot.ObjectTable.Columns.SingleOrDefault(c => c.Name == "LvProp");
        if (lvPropCol is null)
        {
            return true;
        }
        using RowView? row = RowResolver.Resolve(source, d, msysDb.Root, out TraversalFailure? resolveFailure);
        if (row is not { } resolvedRow)
        {
            failure = $"MSysDb row {msysDb.Root} could not be resolved: {resolveFailure?.Predicate ?? "deleted"}";
            return false;
        }
        NativeValue raw = FieldDecoder.Read(resolvedRow, snapshot.ObjectTable, lvPropCol, source, d);
        if (raw.Kind == NativeKind.Null)
        {
            return true;
        }
        if (raw.Kind == NativeKind.Failed || raw.Bytes is null)
        {
            failure = $"MSysDb.LvProp decode failed: {raw.Failure ?? raw.Kind.ToString()}";
            return false;
        }
        return TryReadFromBlob(raw.Bytes, out enabled, out failure);
    }

    /// <summary>
    /// Open the catalog snapshot and read <c>MSysDb.LvProp</c> <c>"CalcDbLargeFile"</c> from <paramref name="cache"/>
    /// (seeing unpublished edits in <paramref name="overlay"/> when supplied).
    /// </summary>
    public static bool TryRead(
        PageCache cache,
        FormatDescriptor d,
        ulong pageCount,
        out bool? enabled,
        out string? failure,
        PrivateOverlay? overlay = null)
    {
        enabled = null;
        failure = null;
        CatalogSnapshot? snapshot = CatalogBootstrap.Open(cache, d, pageCount, out CatalogFailure? catalogFailure, readProperties: true, overlay: overlay);
        if (snapshot is null)
        {
            failure = catalogFailure?.ToString() ?? "catalog could not be opened";
            return false;
        }
        return TryRead(snapshot, new PageSource(cache, overlay), d, out enabled, out failure);
    }

    /// <summary>
    /// Evaluate <see cref="LargeFileAdmissionPolicy"/> from Page 0, physical extent <paramref name="pageCount"/>, and
    /// <c>MSysDb.LvProp("CalcDbLargeFile")</c> in <paramref name="cache"/> (Astra C1: separates unsealed oversized
    /// detection from ordinary shared write admission).
    /// </summary>
    public static LargeFileAdmissionDecision EvaluateAdmission(
        PageCache cache,
        FormatDescriptor d,
        ulong pageCount,
        out string? failure,
        PrivateOverlay? overlay = null)
    {
        failure = null;
        var source = new PageSource(cache, overlay);
        using PinLeaseResult page0Pin = source.PinLease(0);
        if (!page0Pin.Succeeded)
        {
            failure = "page 0 could not be pinned";
            return new LargeFileAdmissionDecision(
                LargeFileState.Standard,
                null,
                ProfileRefusal.TooShort,
                AllowsSharedReadWrite: false,
                AllowsReadOnlyInspection: false,
                AllowsExclusiveRecoveryAndSeal: false,
                EffectiveMaxPages: 0,
                FailureDetail: failure);
        }
        ReadOnlySpan<byte> page0 = page0Pin.Bytes;
        ProfileRefusal refusal = ProfileSelector.Select(page0, out FileProfile? profile, d);
        if (refusal != ProfileRefusal.None || profile is null)
        {
            return LargeFileAdmissionPolicy.Evaluate(page0, pageCount, hasLargeFileProperty: false, d);
        }
        if (!profile.IsAce)
        {
            return LargeFileAdmissionPolicy.Evaluate(page0, pageCount, hasLargeFileProperty: false, d);
        }

        bool hasLargeProp = false;
        if (TryRead(cache, d, pageCount, out bool? enabled, out string? readFailure, overlay))
        {
            hasLargeProp = enabled == true;
        }
        else
        {
            failure = readFailure;
        }
        return LargeFileAdmissionPolicy.Evaluate(page0, pageCount, hasLargeProp, d);
    }

    /// <summary>
    /// Write, toggle, or remove <c>MSysDb.LvProp</c> <c>"CalcDbLargeFile"</c> on an existing ACCDB through
    /// <see cref="SchemaWriter.MutateUserProperty"/> (automatically promoting from inline Page 17 to external
    /// <c>SingleRow</c>/<c>Chain</c> when Page 17 lacks space, matching <c>b1675b0488.a1</c> Case B).
    /// Refuses Jet 4 MDB cleanly, refuses mutation inside <c>BeginTrans</c> (<c>DAO 3246</c>, A-04 §2.2), and refuses
    /// disabling or removing on a <see cref="LargeFileState.LargeActive"/> (sealed) file (<c>DAO 3219</c>, A-04 §3.1).
    /// </summary>
    public static SchemaOutcome TrySet(
        SchemaWriter writer,
        TransactionCoordinator workspace,
        PageCache cache,
        FormatDescriptor d,
        ulong pageCount,
        bool? enabled,
        uint? longValueTicks = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(d);

        using (PinLeaseResult page0Pin = new PageSource(cache).PinLease(0))
        {
            if (!page0Pin.Succeeded)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "page 0 could not be read"), default, pageCount);
            }
            ProfileRefusal refusal = ProfileSelector.Select(page0Pin.Bytes, out FileProfile? profile, d);
            if (refusal != ProfileRefusal.None || profile is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"unrecognized database header ({refusal})"), default, pageCount);
            }
            if (!profile.IsAce)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(3001, null, "Large-File Mode property 'CalcDbLargeFile' is supported only on ACE ACCDB databases, not Jet 4 MDB (A-04 D-LARGE-1)."),
                    default,
                    pageCount);
            }
            if (workspace.Depth > 0)
            {
                // A-04 §2.2: mutating CalcDbLargeFile inside BeginTrans is refused with DAO 3246.
                return new SchemaOutcome(
                    new SchemaRefusal(3246, null, "Operation not supported in transactions."),
                    default,
                    pageCount);
            }
            if (profile.IsLargeFileSealed && enabled != true)
            {
                // A-04 §3.1: disabling/removing CalcDbLargeFile on a LargeActive (0x80-sealed) file fails DAO 3219 until compacted <= 524,287 pages.
                return new SchemaOutcome(
                    new SchemaRefusal(3219, null, "Invalid operation."),
                    default,
                    pageCount);
            }
            if (!profile.IsLargeFileSealed && pageCount > LargeFileMode.StandardMaxPages)
            {
                // Astra C1 (LFM-OVER2G): unsealed oversized ACCDB (> 524,287 pages, bit 0x80 clear) must NEVER undergo
                // ordinary shared RW mutation before exclusive validation and sealing; disabling/removing fails DAO 3219.
                return new SchemaOutcome(
                    new SchemaRefusal(
                        enabled != true ? 3219 : 3001,
                        $"ACCDB extent of {pageCount} pages exceeds {LargeFileMode.StandardMaxPages} pages without Page 0 0x80 seal (Astra C1 UnsealedOversizedRecovery): exclusive validation and sealing is required before mutating CalcDbLargeFile.",
                        enabled != true ? "Invalid operation." : "Invalid argument."),
                    default,
                    pageCount);
            }
        }

        CatalogSnapshot? snapshot = CatalogBootstrap.Open(cache, d, pageCount, out CatalogFailure? catalogFailure, readProperties: true);
        if (snapshot is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"catalog could not be read: {catalogFailure}"), default, pageCount);
        }
        CatalogEntry? msysDb = FindMSysDbEntry(snapshot, d);
        if (msysDb is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysDb row is missing from MSysObjects"), default, pageCount);
        }
        if (!TryRead(snapshot, new PageSource(cache), d, out bool? current, out string? readFailure))
        {
            return new SchemaOutcome(new SchemaRefusal(null, readFailure), default, pageCount);
        }

        if (enabled is null)
        {
            if (current is null)
            {
                return new SchemaOutcome(null, new AcceptOutcome(true, null), pageCount);
            }
            return writer.MutateUserProperty(
                workspace,
                msysDb.Root,
                "Database (MSysDb)",
                PropertySectionKind.ObjectValues,
                "",
                Name,
                propertyValue: null,
                isAppend: false,
                longValueTicks: longValueTicks);
        }

        return writer.MutateUserProperty(
            workspace,
            msysDb.Root,
            "Database (MSysDb)",
            PropertySectionKind.ObjectValues,
            "",
            Name,
            CreateStoredProperty(enabled.Value),
            isAppend: current is null,
            longValueTicks: longValueTicks);
    }
}
