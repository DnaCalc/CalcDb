using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Foundation;

namespace CalcDb.Catalog;

/// <summary>
/// Shared catalog/schema object classifiers for complex backing tables (<c>f_&lt;guid&gt;_*</c>, flags <c>0x800A0000</c>;
/// <c>MSysComplexType*</c> / <c>MSysComplexTypeVH_*</c>, flags <c>0x80030000</c>; verified on ACE 16 sealed records
/// <c>r-cplx-rebuild/create-cx-types</c>, <c>r-q2-ado-misc/create-cx</c>,
/// <c>r-q63-ready-gate/complex-fields-and-column-history-accdb</c>, and
/// <c>r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb</c>) and internal complex (<c>0x12</c>) indexes (BUG-CRB-061).
/// </summary>
public static class CatalogObjectClassifier
{
    public const int HiddenComplexTableFlags = unchecked((int)0x800A0000);
    public const int VersionHistoryComplexTypeFlags = unchecked((int)0x80030000);

    public static bool IsHiddenComplexFlatTableName(string name)
    {
        // Complex / VersionHistory flat backing tables: f_<32-hex-chars>_<col>
        if (string.IsNullOrEmpty(name) || name.Length <= 35 || (name[0] != 'f' && name[0] != 'F') || name[1] != '_' || name[34] != '_')
        {
            return false;
        }
        for (int i = 2; i < 34; i++)
        {
            if (!Uri.IsHexDigit(name[i]))
            {
                return false;
            }
        }
        return true;
    }

    public static bool IsComplexBackingTableName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }
        if (name.StartsWith("MSysComplexType", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return IsHiddenComplexFlatTableName(name);
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a restricted ACCDB complex system table (<c>MSysComplexColumns</c>,
    /// <c>MSysComplexType_*</c>, or <c>MSysComplexTypeVH_*</c>) whose <c>TableType</c> is <c>0x4E</c> rather than
    /// <c>0x53</c> but which carries system flags (<c>0x80000000</c>) and refuses default-Admin SQL reads with 3112
    /// (<c>evidence/r-cat-1/catalog-accdb</c>,
    /// <c>evidence/r-q73-lab-ready-gate/drop-table-after-drop-index-and-complex-drop-accdb</c>).
    /// </summary>
    public static bool IsRestrictedComplexSystemTableName(string name) =>
        !string.IsNullOrEmpty(name)
        && (string.Equals(name, "MSysComplexColumns", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("MSysComplexType_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("MSysComplexTypeVH_", StringComparison.OrdinalIgnoreCase));

    public static bool IsHiddenComplexTableEntry(CatalogEntry entry) =>
        entry.Flags is HiddenComplexTableFlags or VersionHistoryComplexTypeFlags
        || (((entry.Flags & unchecked((int)0x80000000)) != 0 || (entry.Flags & 0x00000008) != 0)
            && IsComplexBackingTableName(entry.Name));

    public static bool IsInternalComplexIndex(TableDefinition table, PhysicalIndexSpec phys)
    {
        if (phys.ExtendedFlags == 0x02)
        {
            return true;
        }
        foreach (IndexColumn ic in phys.Columns)
        {
            foreach (ColumnDescriptor col in table.Columns)
            {
                if (col.PhysicalNumber == ic.PhysicalNumber && col.TypeCode == NativeTypes.Complex)
                {
                    return true;
                }
            }
        }
        return false;
    }
}

/// <summary>
/// One row of a system table, projected onto the fields the profile binds by name and native type (II-06 §1.1): the
/// values in projection order, with the row root kept for preservation.
/// </summary>
public sealed record SystemRow(RowId Root, IReadOnlyList<NativeValue> Values)
{
    public NativeValue this[int field] => Values[field];
}

/// <summary>
/// Reads a catalog system table (MSysQueries, MSysRelationships) through the ordinary ISAM scan, with the projection
/// bound once from the table's own descriptor (II-06 §1: no second parser; the shared format description and row reader).
/// A projection field the table lacks, or has with another native type, is a failure naming it, never a guess.
/// </summary>
public static class SystemTables
{
    /// <summary>The rows of the local table <paramref name="name"/>, or null with the reason; an absent table is an empty list.</summary>
    public static IReadOnlyList<SystemRow>? Read(PageCache cache, FormatDescriptor d, CatalogSnapshot catalog, ulong pageCount, string name, IReadOnlyList<(string Name, byte Type)> projection, out string? failure, PrivateOverlay? overlay = null)
    {
        failure = null;
        var source = new PageSource(cache, overlay);
        CatalogEntry? entry = catalog.LocalTables(d).FirstOrDefault(e => e.Name == name);
        if (entry is null)
        {
            return [];
        }
        TableDefSegmentView? view = TableDefSegmentView.Open((uint)entry.Id, p => Page(source, p), d, 64, out string? viewFailure);
        TableDefinition? table = view is null ? null : TableDefDecoder.Decode(view, (uint)entry.Id, d, out viewFailure);
        if (table is null)
        {
            failure = $"{name}: {viewFailure}";
            return null;
        }
        var columns = new ColumnDescriptor[projection.Count];
        for (int i = 0; i < projection.Count; i++)
        {
            (string field, byte type) = projection[i];
            ColumnDescriptor[] matches = [.. table.Columns.Where(c => c.Name == field)];
            if (matches.Length != 1 || matches[0].TypeCode != type)
            {
                failure = $"{name}: field {field} (type {type}) is {(matches.Length == 0 ? "missing" : matches.Length > 1 ? "ambiguous" : $"of type {matches[0].TypeCode}")}";
                return null;
            }
            columns[i] = matches[0];
        }
        var rows = new List<SystemRow>();
        var failures = new List<TraversalFailure>();
        foreach (RowView row in RowResolver.Scan(source, d, table, pageCount, failures))
        {
            using (row)
            {
                var values = new NativeValue[columns.Length];
                for (int i = 0; i < columns.Length; i++)
                {
                    values[i] = FieldDecoder.Read(row, table, columns[i], source, d);
                    if (values[i].Kind == NativeKind.Failed)
                    {
                        failure = $"{name} row {row.Root} {columns[i].Name}: {values[i].Failure}";
                        return null;
                    }
                }
                rows.Add(new SystemRow(row.Root, values));
            }
        }
        if (failures.Count > 0)
        {
            failure = $"{name} scan: " + string.Join("; ", failures.Select(f => $"{f.At}: {f.Predicate}"));
            return null;
        }
        return rows;
    }

    private static ReadOnlyMemory<byte>? Page(PageSource source, uint page) => CatalogBootstrap.Page(source, page);
}

/// <summary>Resolved metadata for a complex or VersionHistory column from <c>MSysComplexColumns</c>.</summary>
public sealed record ComplexColumnInfo(
    int ComplexId,
    int ComplexTypeObjectId,
    int FlatTableId,
    int ConceptualTableId,
    string ColumnName,
    string FlatTableName,
    int? DaoComplexType);

/// <summary>Shared reader for <c>MSysComplexColumns</c> across Catalog, ISAM, SQL, and DAO.</summary>
public static class ComplexColumnsCatalog
{
    public const int ComplexTypeByteObjectId = 23;
    public const int ComplexTypeShortObjectId = 25;
    public const int ComplexTypeLongObjectId = 27;
    public const int ComplexTypeSingleObjectId = 29;
    public const int ComplexTypeDoubleObjectId = 31;
    public const int ComplexTypeGuidObjectId = 33;
    public const int ComplexTypeDecimalObjectId = 35;
    public const int ComplexTypeTextObjectId = 37;
    public const int ComplexTypeAttachmentObjectId = 39;

    public static IReadOnlyList<ComplexColumnInfo>? ReadForTable(
        PageCache cache,
        FormatDescriptor d,
        CatalogSnapshot catalog,
        ulong pageCount,
        int tableId,
        out string? failure,
        PrivateOverlay? overlay = null)
    {
        failure = null;
        if (catalog.LocalTables(d).All(e => !string.Equals(e.Name, "MSysComplexColumns", StringComparison.OrdinalIgnoreCase)))
        {
            return [];
        }
        IReadOnlyList<SystemRow>? rows = SystemTables.Read(
            cache,
            d,
            catalog,
            pageCount,
            "MSysComplexColumns",
            [
                ("ComplexID", NativeTypes.Long),
                ("ComplexTypeObjectID", NativeTypes.Long),
                ("ConceptualTableID", NativeTypes.Long),
                ("FlatTableID", NativeTypes.Long),
                ("ColumnName", NativeTypes.Text),
            ],
            out failure,
            overlay);
        if (rows is null)
        {
            return null;
        }
        List<ComplexColumnInfo> result = [];
        foreach (SystemRow row in rows)
        {
            if (row[2].Kind != NativeKind.Long || (int)row[2].Integer != tableId)
            {
                continue;
            }
            int complexId = row[0].Kind == NativeKind.Long ? (int)row[0].Integer : 0;
            int typeObjId = row[1].Kind == NativeKind.Long ? (int)row[1].Integer : 0;
            int flatId = row[3].Kind == NativeKind.Long ? (int)row[3].Integer : 0;
            string colName = row[4].Kind == NativeKind.Text ? row[4].Text ?? "" : "";
            CatalogEntry? flatEntry = catalog.Entries.FirstOrDefault(e => e.Id == flatId);
            string flatName = flatEntry?.Name ?? "";
            int? daoType = typeObjId switch
            {
                ComplexTypeAttachmentObjectId => 101,
                ComplexTypeByteObjectId => 102,
                ComplexTypeShortObjectId => 103,
                ComplexTypeLongObjectId => 104,
                ComplexTypeSingleObjectId => 105,
                ComplexTypeDoubleObjectId => 106,
                ComplexTypeGuidObjectId => 107,
                ComplexTypeDecimalObjectId => 108,
                ComplexTypeTextObjectId => 109,
                _ => null,
            };
            result.Add(new ComplexColumnInfo(complexId, typeObjId, flatId, tableId, colName, flatName, daoType));
        }
        return result;
    }

    public static TableDefinition? OpenFlatTable(
        PageCache cache,
        FormatDescriptor d,
        int flatTableId,
        out string? failure,
        PrivateOverlay? overlay = null)
    {
        var source = new PageSource(cache, overlay);
        TableDefSegmentView? view = TableDefSegmentView.Open((uint)flatTableId, p => CatalogBootstrap.Page(source, p), d, 64, out failure);
        return view is null ? null : TableDefDecoder.Decode(view, (uint)flatTableId, d, out failure);
    }

    public static bool IsValueColumn(ColumnDescriptor column) => (column.ExtendedFlags & 0x0C) == 0;
}

/// <summary>
/// Thrown by <see cref="AttachmentBlobCodec.DecodeForDaoValue"/> or <see cref="AttachmentBlobCodec.ExtractRawPayload"/>
/// when a stored attachment ZLib payload is corrupt, truncated, overlong, or exceeds
/// <see cref="AttachmentBlobCodec.MaxDecompressedBytes"/> (R-COMPLEX-1, R-MALFORMED-1, BUG-CRB-033).
/// </summary>
public sealed class AttachmentBlobCorruptionException(string message, Exception? innerException = null)
    : IOException(message, innerException);

/// <summary>
/// ACCDB attachment FileData payload encoder and decoder (r-q63-ready-gate/complex-fields-and-column-history-accdb pg6
/// and call 117[0].2; R-COMPLEX-1 CX-ATT):
/// Uncompressed Field.Value bytes: [u32 headerLen][u32 flags=1][u32 extCharsWithNul][UTF-16LE ext\0][rawFileBytes].
/// Stored OLE column bytes: [u32 compressedFlag=1][u32 uncompressedLen][zlib deflate stream of uncompressed bytes].
/// </summary>
public static class AttachmentBlobCodec
{
    /// <summary>Strict upper bound (64 MiB) on decompressed attachment payloads (R-COMPLEX-1, R-MALFORMED-1, BUG-CRB-033).</summary>
    public const int MaxDecompressedBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Encodes raw file bytes into an ACCDB attachment <c>FileData</c> blob, enforcing the same
    /// <see cref="MaxDecompressedBytes"/> (64 MiB) decoded-payload ceiling as <see cref="TryDecodeForDaoValue"/>
    /// (R-COMPLEX-1, RQ-PORT-01, BUG-ATTACHMENT-ROUNDTRIP).
    /// </summary>
    public static byte[] EncodeBytes(ReadOnlySpan<byte> rawFile, string fileName, string fileType)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(fileType);

        int headerLen = ValidateHeaderLength(fileName, fileType, out long headerLenLong);
        int maxRawBytes = MaxDecompressedBytes - headerLen;
        if (rawFile.Length > maxRawBytes)
        {
            ulong declaredUncompressed = (ulong)headerLenLong + (ulong)rawFile.Length;
            throw new AttachmentBlobCorruptionException(
                $"NotModelled.AttachmentBlobTooLarge: attachment '{fileName}' uncompressed length ({declaredUncompressed} bytes) exceeds maximum {MaxDecompressedBytes} bytes");
        }

        byte[] uncompressed = new byte[headerLen + rawFile.Length];
        rawFile.CopyTo(uncompressed.AsSpan(headerLen));
        return FinalizeEncodedBlob(uncompressed, headerLen, fileType);
    }

    /// <summary>
    /// Encodes a readable <see cref="Stream"/> into an ACCDB attachment <c>FileData</c> blob, enforcing the same
    /// <see cref="MaxDecompressedBytes"/> (64 MiB) decoded-payload ceiling as <see cref="TryDecodeForDaoValue"/>
    /// before allocating payload memory on seekable streams and guarding against concurrent growth
    /// (R-COMPLEX-1, RQ-PORT-01, BUG-ATTACHMENT-ROUNDTRIP).
    /// </summary>
    public static byte[] EncodeFromStream(Stream stream, string fileName, string fileType)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(fileType);

        int headerLen = ValidateHeaderLength(fileName, fileType, out long headerLenLong);
        int maxRawBytes = MaxDecompressedBytes - headerLen;

        byte[] uncompressed;
        if (stream.CanSeek)
        {
            long remainingLength = Math.Max(0L, stream.Length - stream.Position);
            if (remainingLength > maxRawBytes)
            {
                ulong declaredUncompressed = (ulong)headerLenLong + (ulong)remainingLength;
                throw new AttachmentBlobCorruptionException(
                    $"NotModelled.AttachmentBlobTooLarge: attachment '{fileName}' uncompressed length ({declaredUncompressed} bytes) exceeds maximum {MaxDecompressedBytes} bytes");
            }

            int expectedRaw = (int)remainingLength;
            uncompressed = new byte[headerLen + expectedRaw];
            int totalRead = 0;
            while (totalRead < expectedRaw)
            {
                int read = stream.Read(uncompressed, headerLen + totalRead, expectedRaw - totalRead);
                if (read == 0)
                {
                    break;
                }
                totalRead += read;
            }

            // Guard against concurrent stream/file growth past initialLength (strictly bounded at maxRawBytes).
            int extraByte = stream.ReadByte();
            if (extraByte != -1)
            {
                if (totalRead >= maxRawBytes)
                {
                    throw new AttachmentBlobCorruptionException(
                        $"NotModelled.AttachmentBlobTooLarge: attachment '{fileName}' uncompressed length exceeds maximum {MaxDecompressedBytes} bytes");
                }
                using var grown = new MemoryStream(Math.Min(headerLen + totalRead + 4096, MaxDecompressedBytes));
                grown.Write(uncompressed, 0, headerLen + totalRead);
                grown.WriteByte((byte)extraByte);
                totalRead++;
                ReadBoundedInto(stream, grown, fileName, maxRawBytes, ref totalRead);
                uncompressed = grown.ToArray();
            }
            else if (totalRead < expectedRaw)
            {
                Array.Resize(ref uncompressed, headerLen + totalRead);
            }
        }
        else
        {
            using var msRead = new MemoryStream(Math.Min(headerLen + 4096, MaxDecompressedBytes));
            msRead.SetLength(headerLen);
            msRead.Position = headerLen;
            int totalRead = 0;
            ReadBoundedInto(stream, msRead, fileName, maxRawBytes, ref totalRead);
            uncompressed = msRead.ToArray();
        }

        return FinalizeEncodedBlob(uncompressed, headerLen, fileType);
    }

    private static int ValidateHeaderLength(string fileName, string fileType, out long headerLenLong)
    {
        long extCharsWithNul = (long)fileType.Length + 1L;
        headerLenLong = 12L + (extCharsWithNul * 2L);
        if (headerLenLong > MaxDecompressedBytes)
        {
            throw new AttachmentBlobCorruptionException(
                $"NotModelled.AttachmentBlobTooLarge: attachment '{fileName}' header length ({headerLenLong} bytes) exceeds maximum {MaxDecompressedBytes} bytes");
        }
        return (int)headerLenLong;
    }

    private static void ReadBoundedInto(Stream stream, MemoryStream destination, string fileName, int maxRawBytes, ref int totalRead)
    {
        byte[] chunk = new byte[8192];
        while (true)
        {
            int remaining = maxRawBytes - totalRead;
            int toRead = Math.Min(chunk.Length, remaining + 1);
            int read = stream.Read(chunk, 0, toRead);
            if (read == 0)
            {
                break;
            }
            if (read > remaining)
            {
                throw new AttachmentBlobCorruptionException(
                    $"NotModelled.AttachmentBlobTooLarge: attachment '{fileName}' uncompressed length exceeds maximum {MaxDecompressedBytes} bytes");
            }
            destination.Write(chunk, 0, read);
            totalRead += read;
        }
    }

    private static byte[] FinalizeEncodedBlob(byte[] uncompressed, int headerLen, string fileType)
    {
        uint extCharsWithNul = (uint)(fileType.Length + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(uncompressed.AsSpan(0, 4), (uint)headerLen);
        BinaryPrimitives.WriteUInt32LittleEndian(uncompressed.AsSpan(4, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(uncompressed.AsSpan(8, 4), extCharsWithNul);
        if (fileType.Length > 0)
        {
            Encoding.Unicode.GetBytes(fileType, uncompressed.AsSpan(12, fileType.Length * 2));
        }
        // Final 2 bytes of header are already 0 (UTF-16LE NUL).

        if (fileType.Equals("zip", StringComparison.OrdinalIgnoreCase))
        {
            // evidence/r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb (e8f4a78f50.a1
            // after-att-add page 60 0e6b..0ea9, raw.zip): ACE 16 stores .zip attachments uncompressed
            // with [u32 compressedFlag=0][u32 uncompressedLen][wrapper + rawFileBytes].
            byte[] stored = new byte[8 + uncompressed.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(stored.AsSpan(0, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(stored.AsSpan(4, 4), (uint)uncompressed.Length);
            uncompressed.CopyTo(stored.AsSpan(8));
            return stored;
        }

        using var ms = new MemoryStream();
        Span<byte> prefix = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix[..4], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(prefix[4..8], (uint)uncompressed.Length);
        ms.Write(prefix);
        // ACE 16 emits ZLib header 0x78 0x5E (FLEVEL=1; evidence/r-q79-ready-gate/complex-child-delete-and-attachment-put
        // f910b433a2.a1, evidence/r-q80-ready-gate/complex-row-sql-delete-pages-accdb c83dc94e25.a1,
        // evidence/r-cplx-rebuild/create-cx-attach 43d2bea5ba.a1). ZLibCompressionOptions CompressionLevel 5 emits 0x78 0x5E.
        using (var zlib = new ZLibStream(ms, new ZLibCompressionOptions { CompressionLevel = 5 }, leaveOpen: true))
        {
            zlib.Write(uncompressed);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Decodes a stored attachment <c>FileData</c> blob for DAO <c>Field.Value</c> with strict bounded ZLib
    /// decompression (<c>&lt;= MaxDecompressedBytes</c> and <c>&lt;= expectedLength</c>) and corruption checks
    /// (R-COMPLEX-1, R-MALFORMED-1, BUG-CRB-033).
    /// </summary>
    public static bool TryDecodeForDaoValue(ReadOnlySpan<byte> stored, out byte[]? data, out string? failure)
    {
        data = null;
        failure = null;
        if (stored.Length < 4)
        {
            data = stored.ToArray();
            return true;
        }
        uint compressedFlag = BinaryPrimitives.ReadUInt32LittleEndian(stored[..4]);
        if (compressedFlag == 0)
        {
            // evidence/r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb (e8f4a78f50.a1
            // after-att-add page 60 0e6b..0ea9, calls 236-237 & 466 raw.zip): uncompressed attachment
            // FileData carries the same 8-byte [u32 compressedFlag=0][u32 uncompressedLen] prefix.
            if (stored.Length < 8)
            {
                failure = $"NotModelled.AttachmentBlobCorrupt: uncompressed attachment header truncated ({stored.Length} byte(s))";
                return false;
            }
            uint rawExpectedLength = BinaryPrimitives.ReadUInt32LittleEndian(stored[4..8]);
            if (rawExpectedLength > MaxDecompressedBytes)
            {
                failure = $"NotModelled.AttachmentBlobTooLarge: declared uncompressed attachment length {rawExpectedLength} exceeds maximum {MaxDecompressedBytes} bytes";
                return false;
            }
            if (rawExpectedLength != (uint)(stored.Length - 8))
            {
                failure = $"NotModelled.AttachmentBlobCorrupt: uncompressed attachment payload length {stored.Length - 8} does not match declared length {rawExpectedLength}";
                return false;
            }
            data = stored[8..].ToArray();
            return true;
        }
        if (stored.Length < 8 || compressedFlag != 1)
        {
            data = stored.ToArray();
            return true;
        }
        uint expectedLength = BinaryPrimitives.ReadUInt32LittleEndian(stored[4..8]);
        if (expectedLength > MaxDecompressedBytes)
        {
            failure = $"NotModelled.AttachmentBlobTooLarge: declared uncompressed attachment length {expectedLength} exceeds maximum {MaxDecompressedBytes} bytes";
            return false;
        }
        // A valid ZLib stream requires at least a 2-byte header and 4-byte Adler-32 trailer (6 bytes after the 8-byte prefix).
        if (stored.Length < 8 + 6)
        {
            failure = $"NotModelled.AttachmentBlobCorrupt: compressed attachment ZLib payload truncated ({stored.Length - 8} byte(s) after header)";
            return false;
        }

        int maxLen = (int)expectedLength;
        int initialCapacity = Math.Min(maxLen, 64 * 1024);
        try
        {
            using var input = new MemoryStream(stored[8..].ToArray(), writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream(initialCapacity);
            byte[] buffer = new byte[Math.Clamp(initialCapacity, 1, 8192)];
            int totalRead = 0;
            while (true)
            {
                int remaining = maxLen - totalRead;
                int toRead = Math.Min(buffer.Length, remaining + 1);
                int read = zlib.Read(buffer, 0, toRead);
                if (read == 0)
                {
                    break;
                }
                if (read > remaining)
                {
                    failure = $"NotModelled.AttachmentBlobCorrupt: decompressed attachment payload exceeds declared uncompressed length {expectedLength}";
                    return false;
                }
                output.Write(buffer, 0, read);
                totalRead += read;
            }
            if (totalRead != maxLen)
            {
                failure = $"NotModelled.AttachmentBlobCorrupt: decompressed attachment payload truncated ({totalRead} bytes, expected {expectedLength})";
                return false;
            }
            data = output.ToArray();
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            failure = $"NotModelled.AttachmentBlobCorrupt: invalid ZLib attachment stream ({ex.Message})";
            return false;
        }
    }

    /// <summary>
    /// Strictly decodes a <c>compressedFlag == 1</c> attachment <c>FileData</c> blob, requiring valid bounded ZLib
    /// decompression, exact match with the 4-byte <c>uncompressedLength</c> header, and exact consumption of every
    /// byte in the ZLib payload with zero trailing bytes (Gate 4 Finding #1; R-COMPLEX-1, II-15 §14).
    /// </summary>
    public static bool TryDecodeCompressedExact(ReadOnlySpan<byte> stored, out uint uncompressedLength, out byte[]? data)
    {
        uncompressedLength = 0;
        data = null;
        if (stored.Length < 8 + 6)
        {
            return false;
        }
        uint compressedFlag = BinaryPrimitives.ReadUInt32LittleEndian(stored[..4]);
        if (compressedFlag != 1u)
        {
            return false;
        }
        uint expectedLength = BinaryPrimitives.ReadUInt32LittleEndian(stored[4..8]);
        if (expectedLength > MaxDecompressedBytes)
        {
            return false;
        }
        int maxLen = (int)expectedLength;
        int initialCapacity = Math.Min(maxLen, 64 * 1024);
        try
        {
            // Feed ZLibStream 1 byte per Read so DeflateStream cannot pre-buffer trailing bytes past the 4-byte
            // Adler-32 trailer; after Z_STREAM_END, every byte of stored[8..] must have been consumed.
            using var input = new SingleByteReadStream(stored[8..].ToArray());
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream(initialCapacity);
            byte[] buffer = new byte[Math.Clamp(initialCapacity, 1, 8192)];
            int totalRead = 0;
            while (true)
            {
                int remaining = maxLen - totalRead;
                int toRead = Math.Min(buffer.Length, remaining + 1);
                int read = zlib.Read(buffer, 0, toRead);
                if (read == 0)
                {
                    break;
                }
                if (read > remaining)
                {
                    return false;
                }
                output.Write(buffer, 0, read);
                totalRead += read;
            }
            if (totalRead != maxLen || input.Position != input.Length)
            {
                return false;
            }
            uncompressedLength = expectedLength;
            data = output.ToArray();
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return false;
        }
    }

    private sealed class SingleByteReadStream(byte[] bytes) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count <= 0 || _pos >= bytes.Length)
            {
                return 0;
            }
            buffer[offset] = bytes[_pos++];
            return 1;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static byte[] DecodeForDaoValue(ReadOnlySpan<byte> stored)
    {
        if (!TryDecodeForDaoValue(stored, out byte[]? data, out string? failure))
        {
            throw new AttachmentBlobCorruptionException(failure ?? "NotModelled.AttachmentBlobCorrupt: attachment payload could not be decoded");
        }
        return data!;
    }

    /// <summary>
    /// Decodes a stored attachment <c>FileData</c> blob and strips the leading Access attachment wrapper header,
    /// returning <c>false</c> with a typed failure string on corrupt or oversized ZLib streams (R-COMPLEX-1, R-MALFORMED-1, BUG-CRB-033).
    /// </summary>
    public static bool TryExtractRawPayload(ReadOnlySpan<byte> stored, out byte[]? data, out string? failure)
    {
        data = null;
        if (!TryDecodeForDaoValue(stored, out byte[]? uncompressed, out failure))
        {
            return false;
        }
        if (uncompressed!.Length < 4)
        {
            data = uncompressed;
            return true;
        }
        uint headerLen = BinaryPrimitives.ReadUInt32LittleEndian(uncompressed.AsSpan(0, 4));
        if (headerLen < 12 || headerLen > (uint)uncompressed.Length)
        {
            data = uncompressed;
            return true;
        }
        data = uncompressed.AsSpan((int)headerLen).ToArray();
        return true;
    }

    public static byte[] ExtractRawPayload(ReadOnlySpan<byte> stored)
    {
        if (!TryExtractRawPayload(stored, out byte[]? data, out string? failure))
        {
            throw new AttachmentBlobCorruptionException(failure ?? "NotModelled.AttachmentBlobCorrupt: attachment payload could not be extracted");
        }
        return data!;
    }
}

/// <summary>
/// Records AppendOnly Memo column history rows into the parent table's hidden <c>f_*_VersionHistory_*</c> flat table
/// whenever a row is inserted with a non-null AppendOnly Memo or modified with a changed AppendOnly Memo value
/// (r-q63-ready-gate/complex-fields-and-column-history-accdb pg6; R-COMPLEX-1 CX-HISTORY).
/// </summary>
public static class ComplexVersionHistory
{
    public static UpdateOutcome? RecordIfNeeded(
        PageCache cache,
        FormatDescriptor d,
        CatalogSnapshot catalog,
        ulong pageCount,
        uint lcid,
        MutationSemantics parentSemantics,
        int tableId,
        IMutationRuleBinder ruleBinder,
        TransactionCoordinator workspace,
        RowChangeKind kind,
        IReadOnlyList<NativeValue> newValues,
        IReadOnlyList<NativeValue>? oldValues,
        Func<ulong>? nowDateBits = null)
    {
        if (!parentSemantics.HasAppendOnlyColumns)
        {
            return null;
        }

        bool anyChanged = false;
        for (int i = 0; i < parentSemantics.Columns.Count; i++)
        {
            if (!parentSemantics.Columns[i].AppendOnly)
            {
                continue;
            }
            if (kind == RowChangeKind.Insert)
            {
                if (newValues[i].Kind != NativeKind.Null)
                {
                    anyChanged = true;
                    break;
                }
            }
            else if (oldValues is null || !NativeValue.SameStored(oldValues[i], newValues[i]))
            {
                anyChanged = true;
                break;
            }
        }
        if (!anyChanged)
        {
            return null;
        }

        ColumnDescriptor? vhCol = parentSemantics.Table.Columns.FirstOrDefault(
            c => c.TypeCode == NativeTypes.Complex && (c.ExtendedFlags & 0x20) != 0);
        if (vhCol is null)
        {
            return new UpdateOutcome(null, MutationOpen.ColumnType, $"NotModelled.AppendOnlyHistoryColumn: hidden VersionHistory column missing on '{parentSemantics.TableName}'");
        }
        if (newValues[vhCol.Ordinal].Kind != NativeKind.Long)
        {
            return new UpdateOutcome(null, MutationOpen.ColumnType, $"NotModelled.AppendOnlyHistoryFk: VersionHistory FK missing on '{parentSemantics.TableName}'");
        }
        int fkId = (int)newValues[vhCol.Ordinal].Integer;

        PrivateOverlay? overlay = workspace.OverlayOf(cache);
        ulong extent = PageAllocator.ExtentOf(cache, pageCount, overlay);
        IReadOnlyList<ComplexColumnInfo>? complexCols = ComplexColumnsCatalog.ReadForTable(cache, d, catalog, extent, tableId, out string? readFailure, overlay);
        if (complexCols is null)
        {
            return new UpdateOutcome(null, MutationOpen.Publication, $"AppendOnly MSysComplexColumns read failed: {readFailure}");
        }
        ComplexColumnInfo? vhInfo = complexCols.FirstOrDefault(c => string.Equals(c.ColumnName, vhCol.Name, StringComparison.OrdinalIgnoreCase));
        if (vhInfo is null)
        {
            return new UpdateOutcome(null, MutationOpen.ColumnType, $"NotModelled.AppendOnlyHistoryEntry: MSysComplexColumns row missing for '{vhCol.Name}'");
        }

        TableDefinition? flatTable = ComplexColumnsCatalog.OpenFlatTable(cache, d, vhInfo.FlatTableId, out string? flatFailure, overlay);
        if (flatTable is null)
        {
            return new UpdateOutcome(null, MutationOpen.Publication, $"AppendOnly flat table open failed: {flatFailure}");
        }

        var blobSource = new PageSource(cache, overlay);
        CatalogEntry? flatEntry = catalog.Entries.FirstOrDefault(e => e.Id == vhInfo.FlatTableId);
        PropertyBlob? flatBlob = flatEntry?.Properties is { Length: > 0 } rawFlatProps ? PropertyBlob.Read(rawFlatProps, out _) : null;
        using MutationSemantics flatSemantics = MutationSemantics.Compile(vhInfo.FlatTableName, flatTable, flatBlob, ruleBinder, d.IndexDescriptor);
        var flatContext = new TableEditContext(flatSemantics, new StoredUniqueProbe(cache, d, flatTable, extent), lcid, hasRelationships: false, new TableFootprints(cache, d, flatTable, extent));
        using TableCursor? flatCursor = TableCursor.Open(blobSource, d, flatTable, extent, 0, out TraversalFailure? cursorFail);
        if (flatCursor is null)
        {
            return new UpdateOutcome(null, MutationOpen.Publication, $"AppendOnly flat cursor open failed: {cursorFail?.Predicate}");
        }
        using var vhFrame = new EditFrame(flatContext, flatCursor, workspace);
        EditOutcome add = vhFrame.AddNew();
        if (!add.Succeeded)
        {
            return new UpdateOutcome(add.Error, add.Open, add.Detail);
        }

        ColumnDescriptor? fkCol = flatTable.Columns.FirstOrDefault(c => (c.ExtendedFlags & 0x08) != 0);
        if (fkCol is null)
        {
            return new UpdateOutcome(null, MutationOpen.ColumnType, $"NotModelled.AppendOnlyHistoryFkColumn: FK column missing on '{vhInfo.FlatTableName}'");
        }
        EditOutcome fkAssign = vhFrame.AssignNative(fkCol, new NativeValue(NativeKind.Long) { Integer = fkId, Bits = unchecked((uint)fkId) });
        if (!fkAssign.Succeeded)
        {
            return new UpdateOutcome(fkAssign.Error, fkAssign.Open, fkAssign.Detail);
        }

        ColumnDescriptor? modCol = flatTable.Columns.FirstOrDefault(c => c.Name.StartsWith("Modified_", StringComparison.OrdinalIgnoreCase) && c.TypeCode == NativeTypes.DateTime);
        if (modCol is not null)
        {
            ulong dateBits = nowDateBits is not null
                ? nowDateBits()
                : BitConverter.DoubleToUInt64Bits(PortableClock.LocalNow.ToOADate());
            EditOutcome modAssign = vhFrame.AssignNative(modCol, new NativeValue(NativeKind.DateTime) { Bits = dateBits });
            if (!modAssign.Succeeded)
            {
                return new UpdateOutcome(modAssign.Error, modAssign.Open, modAssign.Detail);
            }
        }

        foreach (ColumnSemantics colSem in parentSemantics.Columns)
        {
            if (!colSem.AppendOnly)
            {
                continue;
            }
            ColumnDescriptor? targetCol = flatTable.Columns.FirstOrDefault(c => string.Equals(c.Name, colSem.Column.Name, StringComparison.OrdinalIgnoreCase));
            if (targetCol is not null)
            {
                NativeValue historyVal = newValues[colSem.Column.Ordinal];
                // evidence/r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb (e8f4a78f50.a1 call 368,
                // after-att-edit-and-vh page 63 slot 7 0ec1..0eed & after-compact page 50 slot 5 0ec1..0eed):
                // updating an AppendOnly Memo column to Null records a 2-byte inline UTF-16LE NUL "\0"
                // (02 00 00 80 00 00 00 00 00 00 00 00 00 00) in the VersionHistory flat table, not SQL NULL.
                if (kind == RowChangeKind.Modify && historyVal.Kind == NativeKind.Null)
                {
                    historyVal = new NativeValue(NativeKind.Text) { Text = "\0" };
                }
                EditOutcome memoAssign = vhFrame.AssignNative(targetCol, historyVal);
                if (!memoAssign.Succeeded)
                {
                    return new UpdateOutcome(memoAssign.Error, memoAssign.Open, memoAssign.Detail);
                }
            }
        }

        return vhFrame.Update();
    }
}
