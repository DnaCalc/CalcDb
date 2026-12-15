using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Owned open database handle held by a connected <see cref="OdbcConnectionHandle"/> directly over shared
/// <c>CalcDb.Storage</c> / <c>CalcDb.Format</c> / <c>CalcDb.Catalog</c> / <c>CalcDb.Isam</c>
/// (II-14 §31; II-16 §23: never forwarding through DAO, ADO, or OLE DB).
/// </summary>
internal sealed class OdbcOpenDatabase : IDisposable
{
    private const int DefaultCachePages = 256;

    private readonly SessionFile _file;
    private readonly EncryptedDatabaseFile _encryptedFile;
    private readonly OdbcSqlDatabase _sqlDatabase;
    private bool _disposed;

    private OdbcOpenDatabase(
        string fullPath,
        bool isReadOnly,
        SessionFile file,
        EncryptedDatabaseFile encryptedFile,
        PageCache cache,
        FileProfile profile,
        DatabaseHeader header,
        ulong pageCount,
        CatalogSnapshot catalog)
    {
        FullPath = fullPath;
        IsReadOnly = isReadOnly;
        _file = file;
        _encryptedFile = encryptedFile;
        Cache = cache;
        Profile = profile;
        Header = header;
        PageCount = pageCount;
        Catalog = catalog;
        Source = new PageSource(cache);
        _sqlDatabase = new OdbcSqlDatabase(this);
    }

    public string FullPath { get; }
    public bool IsReadOnly { get; }
    public PageCache Cache { get; }
    public FileProfile Profile { get; }
    public FormatDescriptor Format => Profile.Descriptor;
    public DatabaseHeader Header { get; }
    public ulong PageCount { get; }
    public CatalogSnapshot Catalog { get; }
    public PageSource Source { get; }
    public ISqlDatabase SqlDatabase => _sqlDatabase;

    public static bool TryOpen(
        string dbqPath,
        string databasePassword,
        bool isReadOnly,
        out OdbcOpenDatabase? database,
        out string sqlState,
        out int nativeError,
        out string message,
        out string? refusalReason)
    {
        database = null;
        refusalReason = null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(dbqPath);
        }
        catch (Exception ex)
        {
            sqlState = "HY000";
            nativeError = -1811;
            message = $"Invalid database path '{dbqPath}': {ex.Message}";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            // r-oledb-odbc/odbc-path-free-connections: nonexistent Dbq fails with invalid path diagnostic.
            sqlState = "HY000";
            nativeError = -1811;
            message = $"Could not find file '{fullPath}'.";
            return false;
        }

        if (SessionFile.OpenReader(fullPath, out var openResult) is not { } file)
        {
            sqlState = "HY000";
            nativeError = -1032;
            message = $"Could not open file '{fullPath}' ({openResult}).";
            return false;
        }

        bool kept = false;
        EncryptedDatabaseFile? encryptedFile = null;
        try
        {
            byte[] headerBytes = new byte[4096];
            if (file.GetExtent() < (ulong)headerBytes.Length ||
                file.ReadAt(0, headerBytes).Status != TransferStatus.Complete)
            {
                sqlState = "HY000";
                nativeError = -1028;
                message = $"Unrecognized database format '{fullPath}'.";
                return false;
            }

            ProfileRefusal refusal = ProfileSelector.Select(headerBytes, out FileProfile? profile);
            if (profile is null)
            {
                refusalReason = $"NotModelled.OdbcFileProfile({refusal})";
                sqlState = "HY000";
                nativeError = -1028;
                message = $"Unrecognized or unsupported database format ({refusal}) for '{fullPath}'.";
                return false;
            }

            FormatDescriptor format = profile.Descriptor;
            if (!DatabaseProtection.TryAuthenticate(
                    headerBytes,
                    databasePassword,
                    out DatabaseProtectionInfo? protInfo,
                    out IFormatPageCipher cipher,
                    out string? authFailure,
                    format))
            {
                if (protInfo?.Kind == DatabaseProtectionKind.UnsupportedProvider)
                {
                    refusalReason = "NotModelled.UnsupportedCryptoProvider";
                    sqlState = "HY000";
                    nativeError = -1905;
                    message = authFailure ?? "Unsupported database encryption provider.";
                    return false;
                }
                sqlState = "28000";
                nativeError = -1905;
                message = authFailure ?? "Not a valid password.";
                return false;
            }

            DatabaseHeader header = DatabaseHeader.Decode(headerBytes, format);
            ulong pageCount = file.GetExtent() / (ulong)format.PageSize;
            PageCache cache = file.CreateCache(format.PageSize, DefaultCachePages, locks: null, cipher, out encryptedFile);
            CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, format, pageCount, out CatalogFailure? catFail, readProperties: true);
            if (catalog is null)
            {
                sqlState = "HY000";
                nativeError = -1028;
                message = catFail?.Detail ?? $"Failed to read system catalog from '{fullPath}'.";
                return false;
            }

            database = new OdbcOpenDatabase(fullPath, isReadOnly, file, encryptedFile, cache, profile, header, pageCount, catalog);
            kept = true;
            sqlState = "00000";
            nativeError = 0;
            message = string.Empty;
            return true;
        }
        finally
        {
            if (!kept)
            {
                encryptedFile?.Dispose();
                file.Dispose();
            }
        }
    }

    /// <summary>
    /// Resolves a local user table definition directly over shared <c>CalcDb.Catalog</c>/<c>CalcDb.Format</c>
    /// (extension seam for <c>W-L6/bound-query-streams</c> <c>nn75</c>).
    /// </summary>
    public bool TryResolveTable(string tableName, out CatalogEntry? entry, out TableDefinition? definition, out string? failure)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        entry = Catalog.LocalTables(Format).FirstOrDefault(e =>
            string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            definition = null;
            failure = $"Table '{tableName}' not found.";
            return false;
        }

        TableDefSegmentView? view = TableDefSegmentView.Open((uint)entry.Id, PinCopy, Format, 64, out failure);
        TableDefinition? raw = view is null ? null : TableDefDecoder.Decode(view, (uint)entry.Id, Format, out failure);
        if (raw is null)
        {
            definition = null;
            return false;
        }

        if (raw.Columns.Any(c => ScalarCodecs.IsCalculated(c, Format.Payload)))
        {
            PropertyBlob? blob = entry.Properties is { Length: > 0 } cached ? PropertyBlob.Read(cached, out _) : null;
            definition = blob is null ? raw : ScalarCodecs.BindCalculatedResults(raw, blob, Format.Payload);
        }
        else
        {
            definition = raw;
        }

        failure = null;
        return true;
    }

    private ReadOnlyMemory<byte>? PinCopy(uint page)
    {
        using PagePin? pin = Cache.Pin(page).Pin;
        return pin is null ? null : pin.Bytes.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _sqlDatabase.ClearCache();
        _encryptedFile.Dispose();
        _file.Dispose();
    }

    /// <summary>
    /// Direct <see cref="ISqlDatabase"/> adapter over <see cref="OdbcOpenDatabase"/> so ODBC read queries execute
    /// strictly through the shared <c>CalcDb.Sql</c> + <c>CalcDb.Isam</c> + <c>CalcDb.Catalog</c> + <c>CalcDb.Values</c>
    /// engine without touching DAO, ADO, or OLE DB (II-14 §§31, 36; II-16 §23; <c>W-L6/bound-query-streams</c> <c>nn75</c>).
    /// </summary>
    private sealed class OdbcSqlDatabase : ISqlDatabase
    {
        private readonly OdbcOpenDatabase _db;
        private readonly Dictionary<string, TableDefinition?> _tables = new(StringComparer.OrdinalIgnoreCase);
        private QueryCatalog? _queries;
        private bool _queriesLoaded;

        public OdbcSqlDatabase(OdbcOpenDatabase db)
        {
            _db = db;
            TextCollation? collation = DatabaseCollation.For(db.Header.SortOrder);
            Context = new ExpressionContext(
                SessionLocale.Lcid,
                TextCompareMode.Database,
                collation,
                ExpressionUse.Query,
                WindowsTextCollation.For(SessionLocale.Lcid));
        }

        public ExpressionContext Context { get; }

        public void ClearCache() => _tables.Clear();

        public TableDefinition? Table(string name)
        {
            if (_tables.TryGetValue(name, out TableDefinition? cached))
            {
                return cached;
            }
            TableDefinition? resolved = _db.TryResolveTable(name, out _, out TableDefinition? def, out _) ? def : null;
            _tables[name] = resolved;
            return resolved;
        }

        public bool IsQuery(string name)
        {
            QueryCatalog? catalog = GetQueries();
            return catalog is not null &&
                   catalog.Queries.Any(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        public string? SavedSelectSql(string name)
        {
            QueryCatalog? catalog = GetQueries();
            if (catalog?.Queries.FirstOrDefault(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase)) is { Family: QueryFamily.Select } q &&
                !q.Role(QueryAttributes.Parameter).Any() &&
                !q.Role(QueryAttributes.Options).Any(r => (r.Flag & 0x0004) != 0))
            {
                return QuerySql.Render(q).Text;
            }
            return null;
        }

        public RowReader? OpenRows(TableDefinition table, out string? failure)
        {
            RowReader? reader = RowReader.Open(_db.Source, _db.Format, table, _db.PageCount, out TraversalFailure? f);
            failure = f?.Predicate;
            return reader;
        }

        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure)
        {
            failure = null;
            return new IndexNavigator(_db.Source, _db.Format, index, table.FirstPage);
        }

        public bool IsSystemTable(string name, TableDefinition table) =>
            table.TableType == 0x53
            || string.Equals(name, "MSysComplexColumns", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("MSysComplexType_", StringComparison.OrdinalIgnoreCase)
            || (_db.Catalog.LocalTables(_db.Format).FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)) is { } entry
                && (entry.Flags & unchecked((int)0x80000002)) != 0);

        public IReadOnlyList<ComplexColumnInfo>? ComplexColumns(string tableName, TableDefinition table, out string? failure) =>
            ComplexColumnsCatalog.ReadForTable(_db.Cache, _db.Format, _db.Catalog, _db.PageCount, (int)table.FirstPage, out failure);

        public TableDefinition? OpenComplexFlatTable(int flatTableId, out string? failure) =>
            ComplexColumnsCatalog.OpenFlatTable(_db.Cache, _db.Format, flatTableId, out failure);

        private QueryCatalog? GetQueries()
        {
            if (!_queriesLoaded)
            {
                _queriesLoaded = true;
                _queries = QueryCatalog.Read(_db.Cache, _db.Format, _db.Catalog, _db.PageCount, out _);
            }
            return _queries;
        }
    }
}
