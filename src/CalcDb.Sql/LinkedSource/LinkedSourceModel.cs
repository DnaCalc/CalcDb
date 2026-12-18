using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.LinkedSource;

/// <summary>Adapter family selected for a linked table binding (II-14 §16, F-169).</summary>
public enum SourceAdapterFamily : byte
{
    NativeAccess = 0,
    Odbc = 1,
    InstallableIsam = 2,
    HostBroker = 3,
    Unsupported = 4,
}

/// <summary>Host availability status of a linked-source adapter route (II-14 §§16, 18, T-PLAT-35).</summary>
public enum SourceAdapterAvailability : byte
{
    Available = 0,
    BrowserHostBrokerRequired = 1,
    MissingDriver = 2,
    UnsupportedRoute = 3,
}

/// <summary>How a <see cref="SourceRowToken"/> identifies a foreign source row (II-14 §16, T-PLAT-33).</summary>
public enum SourceRowTokenKind : byte
{
    None = 0,
    StableKey = 1,
    ProviderBookmark = 2,
    PhysicalNativeRowId = 3,
    OriginalValueWitness = 4,
}

/// <summary>Validity lifetime domain for provider bookmarks (II-14 §16).</summary>
public enum BookmarkValidityDomain : byte
{
    None = 0,
    RowsetOnly = 1,
    Session = 2,
    CrossSession = 3,
}

/// <summary>Internal lifecycle state of a registered <see cref="SourceOperation"/> (II-14 §16, F-169).</summary>
public enum SourceOperationState : byte
{
    Reserved = 0,
    Prepared = 1,
    Admitted = 2,
    Submitted = 3,
    InProgress = 4,
    Succeeded = 5,
    FailedBeforeEffects = 6,
    FailedAfterEffects = 7,
    Canceled = 8,
    Unresolved = 9,
}

/// <summary>Connection-sharing constraint exposed by a source adapter (II-14 §18, LINK-SESSION).</summary>
public enum ConnectionSharingPolicy : byte
{
    NativeWorkspaceIsolated = 0,
    OdbcSharedByDefault = 1,
    IsolatePerWorkspace = 2,
    Unsupported = 3,
}

/// <summary>How a source orders Null values in ascending ORDER BY (II-14 §17, F-170).</summary>
public enum SourceNullSortOrder : byte
{
    Unknown = 0,
    NullsFirst = 1,
    NullsLast = 2,
}

/// <summary>Wildcard dialect qualified for LIKE predicates on a source (II-14 §17, F-170).</summary>
public enum SourceLikeDialect : byte
{
    Unknown = 0,
    AccessAnsi89 = 1,
    AccessAnsi92 = 2,
    SqlStandardPercentUnderscore = 3,
}

/// <summary>
/// One token from a lossless <c>TableDef.Connect</c> parse (II-14 §16): preserves exact counted source offsets,
/// original key/value casing, delimiters, and unknown options without reordering or normalizing away metadata.
/// </summary>
public readonly record struct ConnectStringToken(
    string RawSegment,
    string? Key,
    string? Value,
    int StartOffset,
    int Length,
    bool HasEquals,
    bool HasLeadingDelimiter,
    bool IsSecretBearing,
    bool IsCredentialIdentity);

/// <summary>
/// Lossless parse of <c>TableDef.Connect</c> (II-14 §16, R-LINK-1 LINK-META / LINK-OPEN):
/// retains the original counted text and token boundaries, keeps unknown options such as
/// <c>;FOO=bar;DATABASE=...</c> (<c>r-enc-link/relink-bad-targets</c>), never reorders keys,
/// and never case-folds credentials (<c>r-enc-link/link-credentials</c>).
/// </summary>
public sealed class ParsedConnectString
{
    internal ParsedConnectString(
        string rawText,
        string? databaseTypePrefix,
        bool hasLeadingSemicolon,
        IReadOnlyList<ConnectStringToken> tokens)
    {
        RawText = rawText;
        DatabaseTypePrefix = databaseTypePrefix;
        HasLeadingSemicolon = hasLeadingSemicolon;
        Tokens = tokens;
    }

    public string RawText { get; }

    public string? DatabaseTypePrefix { get; }

    public bool HasLeadingSemicolon { get; }

    public IReadOnlyList<ConnectStringToken> Tokens { get; }

    public bool HasCredentials => Tokens.Any(static t => t.IsSecretBearing || t.IsCredentialIdentity);

    public bool HasSecret => Tokens.Any(static t => t.IsSecretBearing);

    public bool HasDatabaseOption => TryGetOption("DATABASE", out _);

    public string? DatabasePath => TryGetOption("DATABASE", out ConnectStringToken token) ? token.Value : null;

    /// <summary>
    /// Unknown options (parameters other than standard Access/ODBC connection keys) preserved verbatim
    /// in original order (<c>r-enc-link/relink-bad-targets</c>: <c>;FOO=bar;DATABASE=...</c>).
    /// </summary>
    public IEnumerable<ConnectStringToken> UnknownOptions => Tokens.Where(static t =>
        t.HasEquals
        && t.Key is not null
        && !ConnectStringParser.IsKnownOptionKey(t.Key));

    /// <summary>Look up the last occurrence of <paramref name="key"/> (case-insensitive key match; exact value preserved).</summary>
    public bool TryGetOption(string key, out ConnectStringToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        for (int i = Tokens.Count - 1; i >= 0; i--)
        {
            ConnectStringToken candidate = Tokens[i];
            if (candidate.Key is not null && string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                token = candidate;
                return true;
            }
        }
        token = default;
        return false;
    }

    /// <summary>
    /// Render a diagnostic view preserving key order and unknown options while redacting secret-bearing values
    /// (<c>PWD</c>, <c>Password</c>, etc.) (II-14 §18, T-PLAT-30, T-PLAT-35).
    /// </summary>
    public string ToRedactedDiagnostic()
    {
        if (Tokens.Count == 0)
        {
            return RawText;
        }

        var sb = new StringBuilder(RawText.Length);
        foreach (ConnectStringToken t in Tokens)
        {
            if (t.HasLeadingDelimiter)
            {
                sb.Append(';');
            }
            if (t.IsSecretBearing && t.HasEquals && t.Key is not null)
            {
                sb.Append(t.Key).Append("=[REDACTED]");
            }
            else
            {
                sb.Append(t.RawSegment);
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// Lossless parser for DAO <c>TableDef.Connect</c> strings (II-14 §16, R-LINK-1 LINK-META / LINK-OPEN).
/// </summary>
public static class ConnectStringParser
{
    private static readonly HashSet<string> KnownOptionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATABASE",
        "PWD",
        "PASSWORD",
        "UID",
        "USER ID",
        "USER",
        "DSN",
        "DRIVER",
        "SERVER",
        "PORT",
        "TRUSTED_CONNECTION",
        "APP",
        "WSID",
        "LANGID",
        "CP",
        "COUNTRY",
        "HDR",
        "IMEX",
        "FMT",
        "DATABASE PASSWORD",
        "JET OLEDB:DATABASE PASSWORD",
    };

    private static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "PWD",
        "PASSWORD",
        "DATABASE PASSWORD",
        "JET OLEDB:DATABASE PASSWORD",
        "SECRET",
        "TOKEN",
    };

    private static readonly HashSet<string> CredentialIdentityKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "UID",
        "USER ID",
        "USER",
    };

    public static bool IsKnownOptionKey(string key) => KnownOptionKeys.Contains(key);

    public static ParsedConnectString Parse(string? rawConnect)
    {
        string text = rawConnect ?? string.Empty;
        if (text.Length == 0)
        {
            return new ParsedConnectString(text, null, hasLeadingSemicolon: false, Array.Empty<ConnectStringToken>());
        }

        var tokens = new List<ConnectStringToken>();
        bool hasLeadingSemicolon = text[0] == ';';
        string? dbPrefix = null;
        int pos = 0;

        while (pos < text.Length)
        {
            bool hasLeadingDelimiter = text[pos] == ';';
            if (hasLeadingDelimiter)
            {
                pos++;
                if (pos >= text.Length)
                {
                    tokens.Add(new ConnectStringToken(
                        RawSegment: string.Empty,
                        Key: null,
                        Value: null,
                        StartOffset: pos,
                        Length: 0,
                        HasEquals: false,
                        HasLeadingDelimiter: true,
                        IsSecretBearing: false,
                        IsCredentialIdentity: false));
                    break;
                }
            }

            // II-14 §16 / §18 (T-PLAT-30, T-PLAT-35): respect ODBC braced values (with doubled closing braces)
            // before splitting on ';' so braced secrets containing ';' or '=' stay intact and redact completely.
            int end = FindSegmentEnd(text, pos, out int eqOffset);
            int len = end - pos;
            string segment = text.Substring(pos, len);

            if (eqOffset >= 0)
            {
                int eq = eqOffset - pos;
                string key = segment.Substring(0, eq).Trim();
                string val = segment.Substring(eq + 1);
                bool isSecret = SecretKeys.Contains(key);
                bool isIdent = CredentialIdentityKeys.Contains(key);
                tokens.Add(new ConnectStringToken(
                    RawSegment: segment,
                    Key: key,
                    Value: val,
                    StartOffset: pos,
                    Length: len,
                    HasEquals: true,
                    HasLeadingDelimiter: hasLeadingDelimiter,
                    IsSecretBearing: isSecret,
                    IsCredentialIdentity: isIdent));
            }
            else
            {
                if (tokens.Count == 0 && !hasLeadingDelimiter && segment.Length > 0)
                {
                    dbPrefix = segment;
                }
                tokens.Add(new ConnectStringToken(
                    RawSegment: segment,
                    Key: null,
                    Value: segment,
                    StartOffset: pos,
                    Length: len,
                    HasEquals: false,
                    HasLeadingDelimiter: hasLeadingDelimiter,
                    IsSecretBearing: false,
                    IsCredentialIdentity: false));
            }

            pos = end;
        }

        return new ParsedConnectString(text, dbPrefix, hasLeadingSemicolon, new ReadOnlyCollection<ConnectStringToken>(tokens));

        static int FindSegmentEnd(string text, int start, out int equalsOffset)
        {
            equalsOffset = -1;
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
                return text.Length;
            }

            int nextSemi = text.IndexOf(';', i);
            return nextSemi < 0 ? text.Length : nextSemi;
        }
    }
}

/// <summary>
/// In-memory catalog descriptor for a linked table (<c>F-169</c>, II-14 §16, <c>R-LINK-1 LINK-META</c>).
/// Never a private on-disk catalog: retains native object identity, raw <c>Connect</c> text,
/// separately mutable <c>SourceTableName</c>, DAO attributes/flags, and raw properties/unmodelled bytes.
/// </summary>
public sealed record LinkDefinition
{
    /// <summary>DAO <c>TableDefAttributeEnum.dbAttachedTable</c> (<c>0x40000000</c> = 1073741824, <c>r-enc-link/create-linked</c>).</summary>
    public const int DbAttachedTable = 0x40000000;

    /// <summary>DAO <c>TableDefAttributeEnum.dbAttachSavePWD</c> (<c>0x00020000</c> = 131072, <c>r-enc-link/link-credentials</c>).</summary>
    public const int DbAttachSavePwd = 0x00020000;

    public LinkDefinition(
        string nativeDatabaseIdentity,
        int nativeObjectId,
        string localTableName,
        string rawConnect,
        string sourceTableName,
        int linkAttributes = DbAttachedTable,
        int flags = 0,
        IReadOnlyList<StoredProperty>? properties = null,
        ReadOnlyMemory<byte> unmodelledMetadata = default,
        long definitionGeneration = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeDatabaseIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(localTableName);
        ArgumentNullException.ThrowIfNull(rawConnect);
        ArgumentNullException.ThrowIfNull(sourceTableName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(definitionGeneration);

        NativeDatabaseIdentity = nativeDatabaseIdentity;
        NativeObjectId = nativeObjectId;
        LocalTableName = localTableName;
        RawConnect = rawConnect;
        ParsedConnect = ConnectStringParser.Parse(rawConnect);
        SourceTableName = sourceTableName;
        LinkAttributes = linkAttributes;
        Flags = flags;
        Properties = properties ?? Array.Empty<StoredProperty>();
        UnmodelledMetadata = unmodelledMetadata;
        DefinitionGeneration = definitionGeneration;
    }

    public string NativeDatabaseIdentity { get; }

    public int NativeObjectId { get; }

    public string LocalTableName { get; }

    public string RawConnect { get; }

    public ParsedConnectString ParsedConnect { get; }

    public string SourceTableName { get; }

    public int LinkAttributes { get; }

    public int Flags { get; }

    public IReadOnlyList<StoredProperty> Properties { get; }

    public ReadOnlyMemory<byte> UnmodelledMetadata { get; }

    public long DefinitionGeneration { get; }

    public bool HasAttachedTableAttribute => (LinkAttributes & DbAttachedTable) != 0;

    public bool HasSavePwdAttribute => (LinkAttributes & DbAttachSavePwd) != 0;

    public LinkDefinition WithConnect(string rawConnect)
    {
        ArgumentNullException.ThrowIfNull(rawConnect);
        return new LinkDefinition(
            NativeDatabaseIdentity,
            NativeObjectId,
            LocalTableName,
            rawConnect,
            SourceTableName,
            LinkAttributes,
            Flags,
            Properties,
            UnmodelledMetadata,
            DefinitionGeneration + 1);
    }

    public LinkDefinition WithSourceTableName(string sourceTableName)
    {
        ArgumentNullException.ThrowIfNull(sourceTableName);
        return new LinkDefinition(
            NativeDatabaseIdentity,
            NativeObjectId,
            LocalTableName,
            RawConnect,
            sourceTableName,
            LinkAttributes,
            Flags,
            Properties,
            UnmodelledMetadata,
            DefinitionGeneration + 1);
    }

    /// <summary>
    /// Produce the post-<c>RefreshLink</c> or post-<c>Attributes</c> link definition
    /// (<c>r-enc-link/link-credentials</c>: <c>RefreshLink</c> with explicit <c>PWD</c> preserves
    /// <c>dbAttachSavePWD</c> (<c>1073872896</c>); setting <c>Attributes = 0</c> clears
    /// <c>dbAttachSavePWD</c> while retaining <see cref="DbAttachedTable"/> (<c>1073741824</c>)).
    /// </summary>
    public LinkDefinition WithRelinkApplied(string rawConnect, string? newSourceTableName = null, bool clearSavePwdBit = false)
    {
        ArgumentNullException.ThrowIfNull(rawConnect);
        int nextAttrs = clearSavePwdBit ? (LinkAttributes & ~DbAttachSavePwd) : LinkAttributes;
        return new LinkDefinition(
            NativeDatabaseIdentity,
            NativeObjectId,
            LocalTableName,
            rawConnect,
            newSourceTableName ?? SourceTableName,
            nextAttrs,
            Flags,
            Properties,
            UnmodelledMetadata,
            DefinitionGeneration + 1);
    }

    /// <summary>Render diagnostic summary with secret Connect values redacted (<c>T-PLAT-30</c>, <c>T-PLAT-35</c>).</summary>
    public override string ToString() =>
        $"LinkDefinition {{ LocalTableName = {LocalTableName}, SourceTableName = {SourceTableName}, " +
        $"DefinitionGeneration = {DefinitionGeneration}, LinkAttributes = {LinkAttributes}, Connect = {ParsedConnect.ToRedactedDiagnostic()} }}";
}

/// <summary>Scan and ordering capability descriptor for a linked source (II-14 §§16–17).</summary>
public sealed record SourceScanCapability(
    bool SupportsUnorderedScan,
    bool SupportsOrderedScan,
    IReadOnlyList<string> SupportedSortCollations,
    SourceNullSortOrder NullSortOrder,
    bool DistinguishesEmptyTextFromNull);

/// <summary>Key lookup capability descriptor for a linked source (II-14 §16).</summary>
public sealed record KeyLookupCapability(
    bool SupportsKeyLookup,
    bool SupportsCompositeKeys,
    bool SupportsNullBearingKeys,
    bool CaseInsensitiveKeyCollation);

/// <summary>
/// Semantic filter-delegation capability descriptor (II-14 §§16–17, F-170):
/// <c>supports_filter = true</c> alone is insufficient; the equivalence checker needs exact comparison,
/// collation, Null, error-order, and LIKE semantics.
/// </summary>
public sealed record CandidateFilterCapability(
    bool SupportsCandidateFilter,
    IReadOnlySet<ScalarOperation> SupportedComparisons,
    IReadOnlySet<byte> SupportedNativeTypes,
    string? ComparisonCollationIdentity,
    bool? CaseSensitiveTextComparison,
    bool SupportsNullPredicates,
    bool NullPropagationMatchesThreeValuedLogic,
    bool PreservesShortCircuitAndErrorOrder,
    SourceLikeDialect LikeDialect,
    IReadOnlySet<string> QualifiedScalarFunctions);

/// <summary>Projection, conversion, and long-value streaming capability descriptor (II-14 §§16–17).</summary>
public sealed record ProjectionCapability(
    bool SupportsColumnProjection,
    bool SupportsExpressionProjection,
    bool SupportsLongValueStreaming,
    int MaxInlineBytes,
    IReadOnlySet<uint> QualifiedConversionLcids,
    bool PreservesConversionPrecision);

/// <summary>Mutation, identity, conflict, cancellation, and schema refresh capability descriptor (II-14 §16).</summary>
public sealed record MutationCapability(
    bool CanInsert,
    bool CanUpdate,
    bool CanDelete,
    bool SupportsStableRowIdentity,
    bool SupportsOriginalValueConflictCheck,
    bool OriginalValueUsesTypedNullAwareEquality,
    bool SupportsGeneratedValues,
    bool SupportsStatementCancel,
    bool SupportsSchemaRefresh);

/// <summary>Transaction participation capability descriptor (II-14 §18, T-PLAT-34).</summary>
public sealed record TransactionCapability(
    bool SupportsTransactions,
    bool SupportsNesting,
    bool SupportsStatementRollback,
    bool ReliableCommitOutcome,
    ConnectionSharingPolicy SharingPolicy);

/// <summary>
/// Granular per-operation semantic capabilities of a bound linked source (II-14 §§16–18, F-169).
/// </summary>
public sealed record SourceCapabilities(
    long CapabilityGeneration,
    SourceAdapterFamily AdapterFamily,
    SourceAdapterAvailability Availability,
    string? AvailabilityDetail,
    SourceScanCapability Scan,
    KeyLookupCapability KeyLookup,
    CandidateFilterCapability Filter,
    ProjectionCapability Projection,
    MutationCapability Mutation,
    TransactionCapability Transaction)
{
    private static readonly IReadOnlySet<ScalarOperation> StandardComparisons = new HashSet<ScalarOperation>
    {
        ScalarOperation.Equal,
        ScalarOperation.NotEqual,
        ScalarOperation.Less,
        ScalarOperation.LessOrEqual,
        ScalarOperation.Greater,
        ScalarOperation.GreaterOrEqual,
    };

    private static readonly IReadOnlySet<byte> StandardNativeTypes = new HashSet<byte>
    {
        NativeTypes.Boolean,
        NativeTypes.Byte,
        NativeTypes.Integer,
        NativeTypes.Long,
        NativeTypes.Currency,
        NativeTypes.Single,
        NativeTypes.Double,
        NativeTypes.DateTime,
        NativeTypes.Binary,
        NativeTypes.Text,
        NativeTypes.Ole,
        NativeTypes.Memo,
        NativeTypes.Guid,
        NativeTypes.Numeric,
        NativeTypes.BigInt,
        NativeTypes.ExtendedDateTime,
    };

    /// <summary>
    /// Capabilities matching a native Access (.accdb/.mdb) linked table source
    /// (<c>r-enc-link/pushdown-link-vs-local</c>, <c>r-q2-ado-misc/link-txn-xproc</c>).
    /// </summary>
    public static SourceCapabilities NativeAccess(
        long capabilityGeneration = 1,
        string collationIdentity = "1033/1",
        bool ansi92Like = false,
        uint conversionLcid = 1033)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collationIdentity);
        return new SourceCapabilities(
            capabilityGeneration,
            SourceAdapterFamily.NativeAccess,
            SourceAdapterAvailability.Available,
            null,
            new SourceScanCapability(
                SupportsUnorderedScan: true,
                SupportsOrderedScan: true,
                SupportedSortCollations: [collationIdentity],
                NullSortOrder: SourceNullSortOrder.NullsFirst,
                DistinguishesEmptyTextFromNull: true),
            new KeyLookupCapability(
                SupportsKeyLookup: true,
                SupportsCompositeKeys: true,
                SupportsNullBearingKeys: true,
                CaseInsensitiveKeyCollation: true),
            new CandidateFilterCapability(
                SupportsCandidateFilter: true,
                SupportedComparisons: StandardComparisons,
                SupportedNativeTypes: StandardNativeTypes,
                ComparisonCollationIdentity: collationIdentity,
                CaseSensitiveTextComparison: false,
                SupportsNullPredicates: true,
                NullPropagationMatchesThreeValuedLogic: true,
                PreservesShortCircuitAndErrorOrder: true,
                LikeDialect: ansi92Like ? SourceLikeDialect.AccessAnsi92 : SourceLikeDialect.AccessAnsi89,
                QualifiedScalarFunctions: new HashSet<string>(StringComparer.OrdinalIgnoreCase)),
            new ProjectionCapability(
                SupportsColumnProjection: true,
                SupportsExpressionProjection: true,
                SupportsLongValueStreaming: true,
                MaxInlineBytes: 4096,
                QualifiedConversionLcids: new HashSet<uint> { conversionLcid },
                PreservesConversionPrecision: true),
            new MutationCapability(
                CanInsert: true,
                CanUpdate: true,
                CanDelete: true,
                SupportsStableRowIdentity: true,
                SupportsOriginalValueConflictCheck: true,
                OriginalValueUsesTypedNullAwareEquality: true,
                SupportsGeneratedValues: true,
                SupportsStatementCancel: true,
                SupportsSchemaRefresh: true),
            new TransactionCapability(
                SupportsTransactions: true,
                SupportsNesting: true,
                SupportsStatementRollback: true,
                ReliableCommitOutcome: true,
                SharingPolicy: ConnectionSharingPolicy.NativeWorkspaceIsolated));
    }

    /// <summary>
    /// Conservative capabilities for an external ODBC source whose exact collation, error order,
    /// nesting, and conversion semantics differ from Access unless separately qualified (II-14 §§17–18, F-170).
    /// </summary>
    public static SourceCapabilities ConservativeOdbc(
        long capabilityGeneration = 1,
        string? remoteCollationIdentity = "Latin1_General_CS_AS",
        bool caseSensitiveTextComparison = true,
        bool supportsTransactions = true,
        bool supportsNesting = false,
        bool preservesShortCircuitAndErrorOrder = false,
        SourceNullSortOrder nullSortOrder = SourceNullSortOrder.Unknown,
        SourceLikeDialect likeDialect = SourceLikeDialect.SqlStandardPercentUnderscore,
        ConnectionSharingPolicy sharingPolicy = ConnectionSharingPolicy.OdbcSharedByDefault)
    {
        return new SourceCapabilities(
            capabilityGeneration,
            SourceAdapterFamily.Odbc,
            SourceAdapterAvailability.Available,
            null,
            new SourceScanCapability(
                SupportsUnorderedScan: true,
                SupportsOrderedScan: true,
                SupportedSortCollations: remoteCollationIdentity is null ? Array.Empty<string>() : [remoteCollationIdentity],
                NullSortOrder: nullSortOrder,
                DistinguishesEmptyTextFromNull: true),
            new KeyLookupCapability(
                SupportsKeyLookup: true,
                SupportsCompositeKeys: true,
                SupportsNullBearingKeys: false,
                CaseInsensitiveKeyCollation: !caseSensitiveTextComparison),
            new CandidateFilterCapability(
                SupportsCandidateFilter: true,
                SupportedComparisons: StandardComparisons,
                SupportedNativeTypes: StandardNativeTypes,
                ComparisonCollationIdentity: remoteCollationIdentity,
                CaseSensitiveTextComparison: caseSensitiveTextComparison,
                SupportsNullPredicates: true,
                NullPropagationMatchesThreeValuedLogic: true,
                PreservesShortCircuitAndErrorOrder: preservesShortCircuitAndErrorOrder,
                LikeDialect: likeDialect,
                QualifiedScalarFunctions: new HashSet<string>(StringComparer.OrdinalIgnoreCase)),
            new ProjectionCapability(
                SupportsColumnProjection: true,
                SupportsExpressionProjection: false,
                SupportsLongValueStreaming: true,
                MaxInlineBytes: 4096,
                QualifiedConversionLcids: new HashSet<uint>(),
                PreservesConversionPrecision: false),
            new MutationCapability(
                CanInsert: true,
                CanUpdate: true,
                CanDelete: true,
                SupportsStableRowIdentity: true,
                SupportsOriginalValueConflictCheck: true,
                OriginalValueUsesTypedNullAwareEquality: true,
                SupportsGeneratedValues: false,
                SupportsStatementCancel: true,
                SupportsSchemaRefresh: true),
            new TransactionCapability(
                SupportsTransactions: supportsTransactions,
                SupportsNesting: supportsNesting,
                SupportsStatementRollback: false,
                ReliableCommitOutcome: supportsTransactions,
                SharingPolicy: sharingPolicy));
    }

    public static SourceCapabilities Unavailable(
        SourceAdapterFamily family,
        SourceAdapterAvailability availability,
        string detail,
        long capabilityGeneration = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        var emptyOps = new HashSet<ScalarOperation>();
        var emptyTypes = new HashSet<byte>();
        var emptyFuncs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emptyLcids = new HashSet<uint>();
        return new SourceCapabilities(
            capabilityGeneration,
            family,
            availability,
            detail,
            new SourceScanCapability(false, false, Array.Empty<string>(), SourceNullSortOrder.Unknown, false),
            new KeyLookupCapability(false, false, false, false),
            new CandidateFilterCapability(false, emptyOps, emptyTypes, null, null, false, false, false, SourceLikeDialect.Unknown, emptyFuncs),
            new ProjectionCapability(false, false, false, 0, emptyLcids, false),
            new MutationCapability(false, false, false, false, false, false, false, false, false),
            new TransactionCapability(false, false, false, false, ConnectionSharingPolicy.Unsupported));
    }
}

/// <summary>Source-declared SQL type metadata kept distinct from local expression and transfer types (II-14 §17).</summary>
public sealed record SourceSqlTypeDescriptor(
    string SourceTypeName,
    int SourceSqlTypeCode,
    int? Precision = null,
    int? Scale = null,
    int? TimePrecision = null,
    int? MaxLength = null,
    bool Nullable = true);

/// <summary>One column in an immutable <see cref="SourceSchema"/> snapshot (F-169, II-14 §16).</summary>
public sealed record SourceColumnSchema(
    int ColumnId,
    string ExternalName,
    SourceSqlTypeDescriptor SqlType,
    byte LocalNativeType,
    VarType VarType,
    string? CollationIdentity = null,
    bool IsAutoNumber = false,
    bool IsLongValue = false,
    bool IsUpdatable = true);

/// <summary>
/// A key declaration in <see cref="SourceSchema"/> (II-14 §16): a key claimed unique by metadata requires
/// <see cref="SourceVerifiedUnique"/> evidence, and Null/collated keys carry explicit semantics.
/// </summary>
public sealed record SourceKeyDeclaration(
    string KeyName,
    bool IsPrimary,
    bool DeclaredUnique,
    bool SourceVerifiedUnique,
    bool AllowsNulls,
    IReadOnlyList<string> ColumnNames,
    string? CollationIdentity = null);

/// <summary>
/// Immutable schema snapshot of a bound external source (<c>F-169</c>, II-14 §16).
/// </summary>
public sealed record SourceSchema
{
    private readonly Dictionary<string, SourceColumnSchema> _byName;

    public SourceSchema(
        long schemaGeneration,
        string sourceTableName,
        IReadOnlyList<SourceColumnSchema> columns,
        IReadOnlyList<SourceKeyDeclaration>? keys = null,
        string? comparisonEvidence = null,
        string? typeMapEvidence = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaGeneration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceTableName);
        ArgumentNullException.ThrowIfNull(columns);

        SchemaGeneration = schemaGeneration;
        SourceTableName = sourceTableName;
        Columns = columns;
        Keys = keys ?? Array.Empty<SourceKeyDeclaration>();
        ComparisonEvidence = comparisonEvidence;
        TypeMapEvidence = typeMapEvidence;

        _byName = new Dictionary<string, SourceColumnSchema>(columns.Count, StringComparer.OrdinalIgnoreCase);
        foreach (SourceColumnSchema col in columns)
        {
            _byName.TryAdd(col.ExternalName, col);
        }
    }

    public long SchemaGeneration { get; }

    public string SourceTableName { get; }

    public IReadOnlyList<SourceColumnSchema> Columns { get; }

    public IReadOnlyList<SourceKeyDeclaration> Keys { get; }

    public string? ComparisonEvidence { get; }

    public string? TypeMapEvidence { get; }

    public IEnumerable<SourceKeyDeclaration> VerifiedUniqueKeys => Keys.Where(static k => k.SourceVerifiedUnique);

    public bool TryGetColumn(string externalName, out SourceColumnSchema? column) =>
        _byName.TryGetValue(externalName, out column);
}

/// <summary>
/// Typed original-value evidence retained for conflict detection and original-value target matching
/// (II-14 §16: never regenerated from formatted display text; preserves Null and exact scalar values).
/// </summary>
public sealed record SourceOriginalValue(
    string ColumnName,
    VarType VarType,
    byte LocalNativeType,
    bool IsNull,
    long Int64Bits = 0,
    double DoubleBits = 0,
    string? TextValue = null,
    ReadOnlyMemory<byte> BinaryBytes = default)
{
    public static SourceOriginalValue Null(string columnName, VarType declaredType, byte localNativeType) =>
        new(columnName, declaredType, localNativeType, IsNull: true);

    public static SourceOriginalValue Int32(string columnName, int value, byte localNativeType = NativeTypes.Long) =>
        new(columnName, VarType.I4, localNativeType, IsNull: false, Int64Bits: value);

    public static SourceOriginalValue Text(string columnName, string value, byte localNativeType = NativeTypes.Text) =>
        new(columnName, VarType.Bstr, localNativeType, IsNull: false, TextValue: value);

    public bool MatchesTyped(SourceOriginalValue current, bool caseInsensitiveText)
    {
        if (!string.Equals(ColumnName, current.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (IsNull || current.IsNull)
        {
            return IsNull && current.IsNull;
        }
        VarType shapeType = VarType & (VarType.TypeMask | VarType.Array);
        VarType currentShapeType = current.VarType & (VarType.TypeMask | VarType.Array);
        if (shapeType != currentShapeType)
        {
            return false;
        }
        return shapeType switch
        {
            VarType.Array | VarType.UI1 => BinaryBytes.Span.SequenceEqual(current.BinaryBytes.Span),
            VarType.Bstr => string.Equals(
                TextValue,
                current.TextValue,
                caseInsensitiveText ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            VarType.R4 or VarType.R8 or VarType.Date =>
                DoubleBits == current.DoubleBits || (double.IsNaN(DoubleBits) && double.IsNaN(current.DoubleBits)),
            _ => Int64Bits == current.Int64Bits && BinaryBytes.Span.SequenceEqual(current.BinaryBytes.Span),
        };
    }
}

/// <summary>
/// Source-row identity token (<c>F-169</c>, II-14 §16, <c>T-PLAT-33</c>, <c>r-q-ado-misc/link-identity-duplicates</c>,
/// <c>r-fix-cat-txn/link-keyless-duplicate-rows</c>).
/// Never interpreted as a local Access page/slot locator; a displayed row number is never valid update identity.
/// </summary>
public sealed record SourceRowToken
{
    private SourceRowToken(
        long sourceIncarnation,
        long sessionIncarnation,
        SourceRowTokenKind kind,
        BookmarkValidityDomain bookmarkValidity,
        ReadOnlyMemory<byte> ownedIdentityBytes,
        IReadOnlyList<SourceOriginalValue>? originalValues,
        bool isDisplayRowNumber)
    {
        SourceIncarnation = sourceIncarnation;
        SessionIncarnation = sessionIncarnation;
        Kind = kind;
        BookmarkValidity = bookmarkValidity;
        OwnedIdentityBytes = ownedIdentityBytes;
        OriginalValues = originalValues;
        IsDisplayRowNumber = isDisplayRowNumber;
    }

    public long SourceIncarnation { get; }

    public long SessionIncarnation { get; }

    public SourceRowTokenKind Kind { get; }

    public BookmarkValidityDomain BookmarkValidity { get; }

    public ReadOnlyMemory<byte> OwnedIdentityBytes { get; }

    public IReadOnlyList<SourceOriginalValue>? OriginalValues { get; }

    public bool IsDisplayRowNumber { get; }

    public static SourceRowToken FromStableKey(
        long sourceIncarnation,
        long sessionIncarnation,
        byte[] ownedKeyBytes,
        IReadOnlyList<SourceOriginalValue>? originalValues = null)
    {
        ArgumentNullException.ThrowIfNull(ownedKeyBytes);
        if (ownedKeyBytes.Length == 0)
        {
            throw new ArgumentException("Stable key identity bytes cannot be empty.", nameof(ownedKeyBytes));
        }
        return new SourceRowToken(
            sourceIncarnation,
            sessionIncarnation,
            SourceRowTokenKind.StableKey,
            BookmarkValidityDomain.CrossSession,
            ownedKeyBytes.ToArray(),
            originalValues,
            isDisplayRowNumber: false);
    }

    public static SourceRowToken FromProviderBookmark(
        long sourceIncarnation,
        long sessionIncarnation,
        BookmarkValidityDomain validity,
        byte[] ownedBookmarkBytes,
        IReadOnlyList<SourceOriginalValue>? originalValues = null)
    {
        ArgumentNullException.ThrowIfNull(ownedBookmarkBytes);
        if (ownedBookmarkBytes.Length == 0)
        {
            throw new ArgumentException("Provider bookmark identity bytes cannot be empty.", nameof(ownedBookmarkBytes));
        }
        return new SourceRowToken(
            sourceIncarnation,
            sessionIncarnation,
            SourceRowTokenKind.ProviderBookmark,
            validity,
            ownedBookmarkBytes.ToArray(),
            originalValues,
            isDisplayRowNumber: false);
    }

    /// <summary>
    /// Native Access source row identity (e.g., for keyless duplicate rows in
    /// <c>r-q-ado-misc/link-identity-duplicates</c>), distinct from local host page/slot locators.
    /// </summary>
    public static SourceRowToken FromPhysicalNativeRowId(
        long sourceIncarnation,
        long sessionIncarnation,
        byte[] ownedSourceRowIdBytes,
        IReadOnlyList<SourceOriginalValue>? originalValues = null)
    {
        ArgumentNullException.ThrowIfNull(ownedSourceRowIdBytes);
        if (ownedSourceRowIdBytes.Length == 0)
        {
            throw new ArgumentException("Native physical row identity bytes cannot be empty.", nameof(ownedSourceRowIdBytes));
        }
        return new SourceRowToken(
            sourceIncarnation,
            sessionIncarnation,
            SourceRowTokenKind.PhysicalNativeRowId,
            BookmarkValidityDomain.Session,
            ownedSourceRowIdBytes.ToArray(),
            originalValues,
            isDisplayRowNumber: false);
    }

    public static SourceRowToken FromOriginalValues(
        long sourceIncarnation,
        long sessionIncarnation,
        IReadOnlyList<SourceOriginalValue> originalValues)
    {
        ArgumentNullException.ThrowIfNull(originalValues);
        if (originalValues.Count == 0)
        {
            throw new ArgumentException("Original-value witness token requires at least one column value.", nameof(originalValues));
        }
        return new SourceRowToken(
            sourceIncarnation,
            sessionIncarnation,
            SourceRowTokenKind.OriginalValueWitness,
            BookmarkValidityDomain.None,
            ReadOnlyMemory<byte>.Empty,
            originalValues,
            isDisplayRowNumber: false);
    }

    public static SourceRowToken Empty(long sourceIncarnation, long sessionIncarnation) =>
        new(sourceIncarnation, sessionIncarnation, SourceRowTokenKind.None, BookmarkValidityDomain.None, ReadOnlyMemory<byte>.Empty, null, false);

    /// <summary>
    /// Explicitly rejects a displayed row number as update identity (II-14 §16, T-PLAT-33).
    /// </summary>
    public static bool TryCreateFromDisplayRowNumber(int displayRowNumber, out SourceRowToken? token, out string refusalReason)
    {
        token = null;
        refusalReason = $"NotModelled.LinkedSource.DisplayRowNumberNotIdentity: display row number {displayRowNumber} is not a valid update identity (II-14 §16, T-PLAT-33)";
        return false;
    }

    public bool IsUsableForUpdate(
        long currentSourceIncarnation,
        long currentSessionIncarnation,
        bool sameRowset,
        out string? refusalReason)
    {
        if (IsDisplayRowNumber || Kind == SourceRowTokenKind.None)
        {
            refusalReason = "NotModelled.LinkedSource.MissingRowIdentity: source row lacks a stable key, valid bookmark, or physical source identity";
            return false;
        }
        if (SourceIncarnation != currentSourceIncarnation)
        {
            refusalReason = $"Source incarnation changed ({SourceIncarnation} != {currentSourceIncarnation}); row token invalidated";
            return false;
        }
        if (Kind == SourceRowTokenKind.ProviderBookmark)
        {
            if (BookmarkValidity == BookmarkValidityDomain.RowsetOnly && (!sameRowset || SessionIncarnation != currentSessionIncarnation))
            {
                refusalReason = "NotModelled.LinkedSource.RowsetBookmarkExpired: rowset-scoped bookmark cannot be used outside its rowset/session";
                return false;
            }
            if (BookmarkValidity == BookmarkValidityDomain.Session && SessionIncarnation != currentSessionIncarnation)
            {
                refusalReason = "NotModelled.LinkedSource.SessionBookmarkExpired: session-scoped bookmark cannot cross sessions";
                return false;
            }
            if (BookmarkValidity == BookmarkValidityDomain.None)
            {
                refusalReason = "NotModelled.LinkedSource.UnqualifiedBookmark: bookmark lacks an explicit validity domain";
                return false;
            }
        }
        if (Kind == SourceRowTokenKind.PhysicalNativeRowId && SessionIncarnation != currentSessionIncarnation)
        {
            refusalReason = "NotModelled.LinkedSource.SessionIdentityExpired: physical native source token is scoped to its session incarnation";
            return false;
        }
        if (Kind == SourceRowTokenKind.OriginalValueWitness && (OriginalValues is null || OriginalValues.Count == 0))
        {
            refusalReason = "NotModelled.LinkedSource.EmptyOriginalValueWitness: original-value conflict check has no typed column values";
            return false;
        }
        refusalReason = null;
        return true;
    }
}

/// <summary>
/// Retained authority enabling an already-accepted <see cref="SourceOperation"/> to settle or drain
/// even after the host revokes the parent <see cref="SourceCredentialLease"/> (II-14 §18, T-PLAT-35).
/// </summary>
public sealed class SourceSettlementGrant
{
    private volatile bool _settled;

    internal SourceSettlementGrant(long leaseId, string authorityIdentity, string credentialIdentity, long issuedGeneration)
    {
        LeaseId = leaseId;
        AuthorityIdentity = authorityIdentity;
        CredentialIdentity = credentialIdentity;
        IssuedGeneration = issuedGeneration;
    }

    public long LeaseId { get; }

    public string AuthorityIdentity { get; }

    public string CredentialIdentity { get; }

    public long IssuedGeneration { get; }

    public bool Settled => _settled;

    internal void MarkSettled() => _settled = true;

    public string ToDiagnosticString() =>
        $"LeaseId={LeaseId};Authority={AuthorityIdentity};CredentialId={CredentialIdentity};Gen={IssuedGeneration};Settled={Settled}";
}

/// <summary>
/// Host-owned credential lease (<c>F-169</c>, II-14 §§16, 18, T-PLAT-30, T-PLAT-35).
/// Diagnostic rendering always redacts secret material; revocation blocks new admission while
/// already-accepted operations holding a <see cref="SourceSettlementGrant"/> retain settlement authority.
/// </summary>
public sealed class SourceCredentialLease : IDisposable
{
    private readonly Lock _sync = new();
    private string? _secretMaterial;
    private bool _revoked;
    private bool _disposed;

    public SourceCredentialLease(
        long leaseId,
        string authorityIdentity,
        string credentialIdentity,
        string? secretMaterial = null,
        long issuedGeneration = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseId);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorityIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(credentialIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(issuedGeneration);

        LeaseId = leaseId;
        AuthorityIdentity = authorityIdentity;
        CredentialIdentity = credentialIdentity;
        _secretMaterial = secretMaterial;
        IssuedGeneration = issuedGeneration;
    }

    public long LeaseId { get; }

    public string AuthorityIdentity { get; }

    public string CredentialIdentity { get; }

    public long IssuedGeneration { get; }

    public bool IsRevoked
    {
        get
        {
            lock (_sync)
            {
                return _revoked;
            }
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_sync)
            {
                return _disposed;
            }
        }
    }

    public void Revoke()
    {
        lock (_sync)
        {
            _revoked = true;
            _secretMaterial = null;
        }
    }

    /// <summary>
    /// Admit a new operation under this lease. Refuses if revoked or disposed; otherwise issues an owned
    /// <see cref="SourceSettlementGrant"/> that survives subsequent revocation until the accepted operation settles.
    /// </summary>
    public bool TryAdmitNewOperation(out SourceSettlementGrant? grant, out string? refusalReason)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                grant = null;
                refusalReason = "CredentialLeaseDisposed";
                return false;
            }
            if (_revoked)
            {
                grant = null;
                refusalReason = "CredentialRevoked";
                return false;
            }
            grant = new SourceSettlementGrant(LeaseId, AuthorityIdentity, CredentialIdentity, IssuedGeneration);
            refusalReason = null;
            return true;
        }
    }

    /// <summary>
    /// Controlled secret access for an active adapter open only; returns false if revoked or disposed.
    /// </summary>
    internal bool TryUseSecretForBind(out string? secret)
    {
        lock (_sync)
        {
            if (_disposed || _revoked)
            {
                secret = null;
                return false;
            }
            secret = _secretMaterial;
            return true;
        }
    }

    public string ToDiagnosticString()
    {
        lock (_sync)
        {
            string secretMarker = _secretMaterial is null ? "<none>" : "[REDACTED]";
            return $"LeaseId={LeaseId};Authority={AuthorityIdentity};CredentialId={CredentialIdentity};Gen={IssuedGeneration};Revoked={_revoked};Secret={secretMarker}";
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _secretMaterial = null;
        }
    }
}

/// <summary>
/// Registered external source operation (<c>F-169</c>, II-14 §§16–18): created before an adapter call
/// and survives lost replies, cancellation, or failed cleanup.
/// </summary>
public sealed class SourceOperation
{
    public SourceOperation(long operationId, string operationKind, string redactedInputs, SourceSettlementGrant? settlementGrant = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKind);
        ArgumentNullException.ThrowIfNull(redactedInputs);

        OperationId = operationId;
        OperationKind = operationKind;
        RedactedInputs = redactedInputs;
        SettlementGrant = settlementGrant;
        State = SourceOperationState.Reserved;
    }

    public long OperationId { get; }

    public string OperationKind { get; }

    public string RedactedInputs { get; }

    public SourceSettlementGrant? SettlementGrant { get; private set; }

    public SourceOperationState State { get; private set; }

    public bool AcceptedExternalEffect { get; private set; }

    public long RowsObserved { get; private set; }

    public long RowsAffected { get; private set; }

    public long BytesTransferred { get; private set; }

    public string DiagnosticSnapshot { get; private set; } = string.Empty;

    public SqlFailure? TerminalFailure { get; private set; }

    public bool HasExplicitNoEffectRejection { get; private set; }

    public bool CanFallbackToLocal =>
        !AcceptedExternalEffect
        && (State is SourceOperationState.Reserved or SourceOperationState.Prepared
            || (State == SourceOperationState.FailedBeforeEffects && HasExplicitNoEffectRejection));

    public void MarkPrepared(string diagnosticSnapshot)
    {
        if (State is not (SourceOperationState.Reserved or SourceOperationState.Prepared))
        {
            throw new InvalidOperationException($"Cannot transition SourceOperation {OperationId} from {State} to Prepared.");
        }
        State = SourceOperationState.Prepared;
        DiagnosticSnapshot = diagnosticSnapshot;
    }

    public void MarkAdmitted(SourceSettlementGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (State is not (SourceOperationState.Reserved or SourceOperationState.Prepared or SourceOperationState.Admitted))
        {
            throw new InvalidOperationException($"Cannot transition SourceOperation {OperationId} from {State} to Admitted.");
        }
        SettlementGrant = grant;
        State = SourceOperationState.Admitted;
    }

    public void MarkSubmitted()
    {
        if (State is not (SourceOperationState.Reserved or SourceOperationState.Prepared or SourceOperationState.Admitted))
        {
            throw new InvalidOperationException($"Cannot transition SourceOperation {OperationId} from {State} to Submitted.");
        }
        State = SourceOperationState.Submitted;
    }

    public void RecordProgress(long rowsObservedDelta, long bytesTransferredDelta, bool externalEffectAccepted = false)
    {
        if (State is SourceOperationState.Succeeded
            or SourceOperationState.FailedBeforeEffects
            or SourceOperationState.FailedAfterEffects
            or SourceOperationState.Unresolved)
        {
            throw new InvalidOperationException($"Cannot record progress on terminal SourceOperation {OperationId} in state {State}.");
        }
        if (rowsObservedDelta > 0)
        {
            RowsObserved += rowsObservedDelta;
        }
        if (bytesTransferredDelta > 0)
        {
            BytesTransferred += bytesTransferredDelta;
        }
        if (externalEffectAccepted)
        {
            AcceptedExternalEffect = true;
        }
        if (State != SourceOperationState.Canceled)
        {
            State = SourceOperationState.InProgress;
        }
    }

    public void MarkSucceeded(long rowsAffected = 0, string? snapshot = null)
    {
        if (State is SourceOperationState.FailedBeforeEffects
            or SourceOperationState.FailedAfterEffects
            or SourceOperationState.Unresolved)
        {
            throw new InvalidOperationException($"Cannot mark SourceOperation {OperationId} Succeeded from {State}.");
        }
        RowsAffected = rowsAffected;
        State = SourceOperationState.Succeeded;
        if (snapshot is not null)
        {
            DiagnosticSnapshot = snapshot;
        }
        SettlementGrant?.MarkSettled();
    }

    public void MarkFailedBeforeEffects(SqlFailure failure, bool explicitNoEffectRejection, string? snapshot = null)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (AcceptedExternalEffect
            || State is SourceOperationState.Succeeded or SourceOperationState.FailedAfterEffects or SourceOperationState.Unresolved)
        {
            throw new InvalidOperationException($"Cannot mark SourceOperation {OperationId} FailedBeforeEffects from {State} (acceptedEffect={AcceptedExternalEffect}).");
        }
        HasExplicitNoEffectRejection = explicitNoEffectRejection;
        TerminalFailure = failure;
        State = SourceOperationState.FailedBeforeEffects;
        if (snapshot is not null)
        {
            DiagnosticSnapshot = snapshot;
        }
        SettlementGrant?.MarkSettled();
    }

    public void MarkFailedAfterEffects(SqlFailure failure, string? snapshot = null)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (State is SourceOperationState.Succeeded or SourceOperationState.FailedBeforeEffects or SourceOperationState.Unresolved)
        {
            throw new InvalidOperationException($"Cannot mark SourceOperation {OperationId} FailedAfterEffects from {State}.");
        }
        AcceptedExternalEffect = true;
        TerminalFailure = failure;
        State = SourceOperationState.FailedAfterEffects;
        if (snapshot is not null)
        {
            DiagnosticSnapshot = snapshot;
        }
        SettlementGrant?.MarkSettled();
    }

    public void MarkCanceled(string? snapshot = null)
    {
        if (State is SourceOperationState.Succeeded
            or SourceOperationState.FailedBeforeEffects
            or SourceOperationState.FailedAfterEffects
            or SourceOperationState.Unresolved)
        {
            return;
        }
        State = SourceOperationState.Canceled;
        if (snapshot is not null)
        {
            DiagnosticSnapshot = snapshot;
        }
    }

    public void MarkUnresolved(string snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot);
        if (State == SourceOperationState.FailedBeforeEffects && !AcceptedExternalEffect)
        {
            throw new InvalidOperationException($"Cannot mark SourceOperation {OperationId} Unresolved after FailedBeforeEffects.");
        }
        AcceptedExternalEffect = true;
        State = SourceOperationState.Unresolved;
        DiagnosticSnapshot = snapshot;
    }
}

/// <summary>
/// Accepted in-memory source binding (<c>F-169</c>, II-14 §16): retains executable adapter identity,
/// source/session incarnation, schema generation, capabilities, and host credential lease.
/// </summary>
public sealed class SourceBinding : IDisposable
{
    private int _disposed;

    public SourceBinding(
        long bindingGeneration,
        SourceAdapterFamily adapterFamily,
        string adapterIdentity,
        string resolvedSourceIdentity,
        long sourceIncarnation,
        long sessionIncarnation,
        long definitionGeneration,
        SourceCapabilities capabilities,
        SourceSchema schema,
        SourceCredentialLease? credentialLease = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bindingGeneration);
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedSourceIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceIncarnation);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionIncarnation);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(definitionGeneration);
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(schema);

        BindingGeneration = bindingGeneration;
        AdapterFamily = adapterFamily;
        AdapterIdentity = adapterIdentity;
        ResolvedSourceIdentity = resolvedSourceIdentity;
        SourceIncarnation = sourceIncarnation;
        SessionIncarnation = sessionIncarnation;
        DefinitionGeneration = definitionGeneration;
        Capabilities = capabilities;
        Schema = schema;
        CredentialLease = credentialLease;
    }

    public long BindingGeneration { get; }

    public SourceAdapterFamily AdapterFamily { get; }

    public string AdapterIdentity { get; }

    public string ResolvedSourceIdentity { get; }

    public long SourceIncarnation { get; }

    public long SessionIncarnation { get; }

    public long DefinitionGeneration { get; }

    public long SchemaGeneration => Schema.SchemaGeneration;

    public long CapabilityGeneration => Capabilities.CapabilityGeneration;

    public SourceCapabilities Capabilities { get; }

    public SourceSchema Schema { get; }

    public SourceCredentialLease? CredentialLease { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        CredentialLease?.Dispose();
    }
}

/// <summary>Required minimum capabilities requested by a <c>BindLinkedSource</c> attempt.</summary>
public readonly record struct RequiredSourceCapabilities(
    bool RequireReadScan = true,
    bool RequireUpdate = false,
    bool RequireInsert = false,
    bool RequireDelete = false,
    bool RequireTransactions = false);

/// <summary>Host authority supplied to <see cref="LinkedSourceBinder.BindLinkedSource"/> outside latches.</summary>
public interface ILinkedSourceHostAuthority
{
    string AuthorityIdentity { get; }

    bool IsEngineLatchHeld { get; }

    SourceCredentialLease? AcquireCredentialLease(LinkDefinition link, out SqlFailure? failure);
}

/// <summary>Adapter provider invoked outside engine latches during <see cref="LinkedSourceBinder.BindLinkedSource"/>.</summary>
public interface ILinkedSourceAdapterProvider
{
    SourceAdapterFamily Family { get; }

    string AdapterIdentity { get; }

    bool TryResolveAndInspectSchema(
        LinkDefinition link,
        SourceCredentialLease? credentialLease,
        out string? resolvedSourceIdentity,
        out long sourceIncarnation,
        out long sessionIncarnation,
        out SourceCapabilities? capabilities,
        out SourceSchema? schema,
        out SqlFailure? failure);
}

public sealed record BindLinkedSourceRequest(
    long OperationId,
    LinkDefinition Definition,
    ILinkedSourceHostAuthority HostAuthority,
    ILinkedSourceAdapterProvider AdapterProvider,
    Func<long> ReadCurrentDefinitionGeneration,
    RequiredSourceCapabilities RequiredCapabilities = default,
    SourceBinding? ExistingBinding = null,
    long NextBindingGeneration = 1);

public sealed record BindLinkedSourceOutcome(
    bool Succeeded,
    SourceOperation Attempt,
    SourceBinding? InstalledBinding,
    SourceBinding? RetainedPriorBinding,
    SqlFailure? Failure);

/// <summary>
/// Implements the <c>BindLinkedSource</c> attempt lifecycle (II-14 §16, F-169, T-PLAT-31, T-PLAT-35):
/// reserves result/error ownership, captures link definition &amp; host authority, acquires credential lease,
/// resolves source identity &amp; schema outside engine latches, checks capabilities, and revalidates
/// dependencies before installing the binding. Any failure before install releases candidate state cleanly
/// and keeps any existing binding intact (<c>r-enc-link/link-credentials</c>, <c>r-enc-link/relink-bad-targets</c>).
/// </summary>
public static class LinkedSourceBinder
{
    public static BindLinkedSourceOutcome BindLinkedSource(BindLinkedSourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Definition);
        ArgumentNullException.ThrowIfNull(request.HostAuthority);
        ArgumentNullException.ThrowIfNull(request.AdapterProvider);
        ArgumentNullException.ThrowIfNull(request.ReadCurrentDefinitionGeneration);

        string redactedConnect = request.Definition.ParsedConnect.ToRedactedDiagnostic();
        var attempt = new SourceOperation(
            request.OperationId,
            "BindLinkedSource",
            $"Table={request.Definition.LocalTableName};Source={request.Definition.SourceTableName};Connect={redactedConnect}");
        attempt.MarkPrepared($"DefGen={request.Definition.DefinitionGeneration};Authority={request.HostAuthority.AuthorityIdentity}");

        // II-14 §16 / §18: never execute external driver/provider calls or credential prompts under an engine latch.
        if (request.HostAuthority.IsEngineLatchHeld)
        {
            var latchFailure = SqlFailure.Open(
                SqlPhase.Open,
                "NotModelled.LinkedSource.LatchHeldAcrossExternalBind",
                "BindLinkedSource cannot invoke adapter or credential acquisition while an engine latch is held.");
            attempt.MarkFailedBeforeEffects(latchFailure, explicitNoEffectRejection: true);
            return new BindLinkedSourceOutcome(false, attempt, null, request.ExistingBinding, latchFailure);
        }

        // Validate basic Connect syntax before calling provider (r-enc-link/relink-bad-targets: 'garbage',
        // unknown ISAM prefix even with ';DATABASE=...', or empty -> 3170).
        ParsedConnectString parsed = request.Definition.ParsedConnect;
        bool hasKnownPrefix = string.Equals(parsed.DatabaseTypePrefix, "ODBC", StringComparison.OrdinalIgnoreCase)
            || string.Equals(parsed.DatabaseTypePrefix, "MS Access", StringComparison.OrdinalIgnoreCase);
        bool hasUnknownPrefix = parsed.DatabaseTypePrefix is not null && !hasKnownPrefix;
        bool hasKnownTargetOption = parsed.HasDatabaseOption
            || parsed.TryGetOption("DSN", out _)
            || parsed.TryGetOption("DRIVER", out _);
        if (string.IsNullOrWhiteSpace(request.Definition.RawConnect)
            || hasUnknownPrefix
            || (!hasKnownTargetOption && !hasKnownPrefix))
        {
            var isamFailure = SqlFailure.Ace(SqlPhase.Open, 3170, "Could not find installable ISAM.");
            attempt.MarkFailedBeforeEffects(isamFailure, explicitNoEffectRejection: true);
            return new BindLinkedSourceOutcome(false, attempt, null, request.ExistingBinding, isamFailure);
        }

        SourceCredentialLease? lease = null;
        SourceBinding? candidate = null;
        try
        {
            lease = request.HostAuthority.AcquireCredentialLease(request.Definition, out SqlFailure? leaseFail);
            if (leaseFail is not null)
            {
                attempt.MarkFailedBeforeEffects(leaseFail, explicitNoEffectRejection: true);
                lease?.Dispose();
                return new BindLinkedSourceOutcome(false, attempt, null, request.ExistingBinding, leaseFail);
            }

            if (lease is not null)
            {
                if (!lease.TryAdmitNewOperation(out SourceSettlementGrant? grant, out string? grantFail))
                {
                    var revokedFail = SqlFailure.Open(
                        SqlPhase.Open,
                        "NotModelled.LinkedSource.CredentialRevoked",
                        $"Credential lease '{lease.CredentialIdentity}' rejected admission: {grantFail}.");
                    attempt.MarkFailedBeforeEffects(revokedFail, explicitNoEffectRejection: true);
                    lease.Dispose();
                    return new BindLinkedSourceOutcome(false, attempt, null, request.ExistingBinding, revokedFail);
                }
                attempt.MarkAdmitted(grant!);
            }

            attempt.MarkSubmitted();
            if (!request.AdapterProvider.TryResolveAndInspectSchema(
                    request.Definition,
                    lease,
                    out string? resolvedIdentity,
                    out long sourceIncarnation,
                    out long sessionIncarnation,
                    out SourceCapabilities? capabilities,
                    out SourceSchema? schema,
                    out SqlFailure? openFail)
                || openFail is not null
                || capabilities is null
                || schema is null
                || string.IsNullOrWhiteSpace(resolvedIdentity))
            {
                SqlFailure effectiveFail = openFail ?? SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.LinkedSource.BindFailed",
                    "Linked source adapter failed to resolve source identity or schema.");
                attempt.MarkFailedBeforeEffects(effectiveFail, explicitNoEffectRejection: true);
                lease?.Dispose();
                return new BindLinkedSourceOutcome(false, attempt, null, request.ExistingBinding, effectiveFail);
            }

            if (capabilities.Availability != SourceAdapterAvailability.Available)
            {
                string code = capabilities.Availability switch
                {
                    SourceAdapterAvailability.BrowserHostBrokerRequired => "NotModelled.LinkedSource.BrowserBrokerRequired",
                    SourceAdapterAvailability.MissingDriver => "NotModelled.LinkedSource.MissingDriver",
                    _ => "NotModelled.LinkedSource.UnsupportedRoute",
                };
                var availFail = SqlFailure.Open(SqlPhase.Open, code, capabilities.AvailabilityDetail ?? code);
                attempt.MarkFailedBeforeEffects(availFail, explicitNoEffectRejection: true);
                lease?.Dispose();
                return new BindLinkedSourceOutcome(false, attempt, null, request.ExistingBinding, availFail);
            }

            if (!CheckRequiredCapabilities(capabilities, request.RequiredCapabilities, out string? capDetail))
            {
                var capFail = SqlFailure.Open(SqlPhase.Open, "NotModelled.LinkedSource.MissingCapability", capDetail!);
                attempt.MarkFailedBeforeEffects(capFail, explicitNoEffectRejection: true);
                lease?.Dispose();
                return new BindLinkedSourceOutcome(false, attempt, null, request.ExistingBinding, capFail);
            }

            // Revalidate local definition generation & credential non-revocation before installing binding.
            long currentDefGen = request.ReadCurrentDefinitionGeneration();
            if (currentDefGen != request.Definition.DefinitionGeneration)
            {
                var staleDefFail = SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.LinkedSource.StaleDefinitionBeforeInstall",
                    $"Link definition changed concurrently ({request.Definition.DefinitionGeneration} -> {currentDefGen}) before candidate binding install.");
                attempt.MarkFailedBeforeEffects(staleDefFail, explicitNoEffectRejection: true);
                lease?.Dispose();
                return new BindLinkedSourceOutcome(false, attempt, null, request.ExistingBinding, staleDefFail);
            }

            if (lease is not null && lease.IsRevoked)
            {
                var revokedLate = SqlFailure.Open(
                    SqlPhase.Open,
                    "NotModelled.LinkedSource.CredentialRevoked",
                    $"Credential lease '{lease.CredentialIdentity}' was revoked before binding installation.");
                attempt.MarkFailedBeforeEffects(revokedLate, explicitNoEffectRejection: true);
                lease.Dispose();
                return new BindLinkedSourceOutcome(false, attempt, null, request.ExistingBinding, revokedLate);
            }

            candidate = new SourceBinding(
                request.NextBindingGeneration,
                capabilities.AdapterFamily,
                request.AdapterProvider.AdapterIdentity,
                resolvedIdentity,
                sourceIncarnation,
                sessionIncarnation,
                currentDefGen,
                capabilities,
                schema,
                lease);

            attempt.MarkSucceeded(snapshot: $"InstalledBindingGen={candidate.BindingGeneration};SchemaGen={schema.SchemaGeneration}");
            return new BindLinkedSourceOutcome(true, attempt, candidate, request.ExistingBinding, null);
        }
        catch
        {
            candidate?.Dispose();
            lease?.Dispose();
            throw;
        }
    }

    private static bool CheckRequiredCapabilities(
        SourceCapabilities capabilities,
        RequiredSourceCapabilities required,
        out string? detail)
    {
        if (required.RequireReadScan && !capabilities.Scan.SupportsUnorderedScan)
        {
            detail = "Source does not support unordered scan.";
            return false;
        }
        if (required.RequireUpdate && !capabilities.Mutation.CanUpdate)
        {
            detail = "Source does not support UPDATE.";
            return false;
        }
        if (required.RequireInsert && !capabilities.Mutation.CanInsert)
        {
            detail = "Source does not support INSERT.";
            return false;
        }
        if (required.RequireDelete && !capabilities.Mutation.CanDelete)
        {
            detail = "Source does not support DELETE.";
            return false;
        }
        if (required.RequireTransactions && !capabilities.Transaction.SupportsTransactions)
        {
            detail = "Source does not support transactions.";
            return false;
        }
        detail = null;
        return true;
    }
}
