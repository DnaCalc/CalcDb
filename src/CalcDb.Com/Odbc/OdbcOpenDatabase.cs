using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;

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
        _encryptedFile.Dispose();
        _file.Dispose();
    }
}
