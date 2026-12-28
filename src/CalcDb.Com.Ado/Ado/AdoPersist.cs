using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CalcDb.Com.Com;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Runtime.InteropServices;

namespace CalcDb.Com.Ado;

/// <summary>Schema metadata for one persisted ADO Recordset column (W-09/events-persistence-inventory, II-12 §24).</summary>
internal sealed record PersistedColumn(
    string Name,
    int AdoType,
    int DefinedSize,
    byte Precision,
    byte NumericScale,
    int Attributes,
    string? BaseTableName = null,
    string? BaseColumnName = null,
    bool IsKeyColumn = false)
{
    public AdoFieldDescriptor ToFieldDescriptor() =>
        new(
            Name,
            AdoType,
            DefinedSize,
            Precision,
            NumericScale,
            Attributes,
            IsBaseTableColumn: !string.IsNullOrEmpty(BaseTableName),
            BaseColumn: null,
            BaseSourceIndex: -1,
            DecimalActualSize19OnServer: AdoType == 131);
}

/// <summary>One persisted row with its lifecycle state and Current/Original value channels.</summary>
internal sealed class PersistedRow : IDisposable
{
    public PersistedRow(
        ClientRowState state,
        OwnedVariant[] current,
        OwnedVariant[] original,
        bool[] modifiedColumns,
        long stagingOrder)
    {
        State = state;
        Current = current;
        Original = original;
        ModifiedColumns = modifiedColumns;
        StagingOrder = stagingOrder;
    }

    public ClientRowState State { get; }

    public OwnedVariant[] Current { get; }

    public OwnedVariant[] Original { get; }

    public bool[] ModifiedColumns { get; }

    public long StagingOrder { get; }

    public void Dispose()
    {
        for (int i = 0; i < Current.Length; i++)
        {
            Current[i]?.Dispose();
            Original[i]?.Dispose();
        }
    }
}

/// <summary>Complete persisted Recordset snapshot (schema, base-table provenance, and rows with pending changes).</summary>
internal sealed class PersistedRecordsetData : IDisposable
{
    public PersistedRecordsetData(
        PersistedColumn[] columns,
        List<PersistedRow> rows,
        string? baseTableName,
        bool isUpdatable)
    {
        Columns = columns;
        Rows = rows;
        BaseTableName = baseTableName;
        IsUpdatable = isUpdatable;
    }

    public PersistedColumn[] Columns { get; }

    public List<PersistedRow> Rows { get; }

    public string? BaseTableName { get; }

    public bool IsUpdatable { get; }

    public void Dispose()
    {
        foreach (PersistedRow row in Rows)
        {
            row.Dispose();
        }
        Rows.Clear();
    }
}

/// <summary>
/// Shared entry point for ADO Recordset persistence (<c>adPersistADTG = 0</c>, <c>adPersistXML = 1</c>,
/// <c>adCmdFile = 256</c>, <c>Provider=MSPersist</c>; R-ADO-1 ADO-PERSIST, II-12 §24).
/// Dispatches the recorded malformed-source errors from <c>evidence/r-ado-1b/persist-malformed-files</c>.
/// </summary>
internal static class AdoPersistence
{
    public const int AdPersistAdtg = 0;
    public const int AdPersistXml = 1;

    internal const string EmptyOrEosMessage =
        "Stream object cannot be read because it is empty, or the current position is at the end of the stream. For non-empty streams, set the current position with the Position property. To determine if a stream is empty, check the Size property.";

    internal const string InvalidSourceFormatMessage =
        "Recordset cannot be created from the specified source. The source file or stream must contain Recordset data in XML or ADTG format.";

    internal const string InvalidAdtgStreamMessage =
        "Rowset cannot be loaded because the stream is invalid.";

    internal const string InvalidXmlMessage =
        "Recordset cannot be created. Source XML is incomplete or invalid.";

    public static bool TryLoadFile(string path, out PersistedRecordsetData? data, out Failure? error)
    {
        data = null;
        error = null;
        if (!File.Exists(path))
        {
            // r-ado-1b/persist-malformed-files #86: 0x80030002 "File <path> cannot be found."
            error = AdoObject.PersistenceFailure(AdoObject.HResultFileNotFound, $"File {path} cannot be found.");
            return false;
        }

        byte[] raw;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > int.MaxValue)
            {
                error = Failure.NotModelled("NotModelled.AdoPersistLargeFile", "Persisted Recordset file above 2 GB is not recorded");
                return false;
            }
            raw = new byte[(int)fs.Length];
            fs.ReadExactly(raw);
        }
        catch (FileNotFoundException)
        {
            error = AdoObject.PersistenceFailure(AdoObject.HResultFileNotFound, $"File {path} cannot be found.");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = AdoObject.PersistenceFailure(AdoObject.HResultFail, InvalidSourceFormatMessage);
            return false;
        }

        return TryDecodeBytes(raw, out data, out error);
    }

    public static bool TryDecodeBytes(ReadOnlySpan<byte> raw, out PersistedRecordsetData? data, out Failure? error)
    {
        data = null;
        error = null;

        // r-ado-1b/persist-malformed-files #6 (0B), #15 (1B), #24 (3B), #42 (4B "<xml"), #51 (3B UTF-8 BOM):
        // inputs of <= 4 bytes fail with the empty/EOS persistence error.
        if (raw.Length <= 4)
        {
            error = AdoObject.PersistenceFailure(AdoObject.HResultFail, EmptyOrEosMessage);
            return false;
        }

        if (raw[0] == 0x01 && raw[1] == 0x07 && raw[2] == (byte)'T' && raw[3] == (byte)'G')
        {
            return AdoAdtgCodec.TryDecode(raw, out data, out error);
        }

        if (LooksLikeAdoXmlRoot(raw))
        {
            return AdoXmlPersistCodec.TryDecode(raw, out data, out error);
        }

        // r-ado-1b/persist-malformed-files #33 (512 zero bytes), #69 ("<?xml version=\"1.0\"?>"):
        // non-ADTG, non-"<xml" inputs fail with the source-format error.
        error = AdoObject.PersistenceFailure(AdoObject.HResultFail, InvalidSourceFormatMessage);
        return false;
    }

    private static bool LooksLikeAdoXmlRoot(ReadOnlySpan<byte> raw)
    {
        // UTF-16LE BOM + "<xml"
        if (raw.Length >= 10 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            int pos = 2;
            while (pos + 1 < raw.Length && IsAsciiWhitespace((byte)raw[pos]) && raw[pos + 1] == 0)
            {
                pos += 2;
            }
            if (pos + 8 <= raw.Length)
            {
                return raw[pos] == (byte)'<' && raw[pos + 1] == 0
                    && (raw[pos + 2] | 0x20) == (byte)'x' && raw[pos + 3] == 0
                    && (raw[pos + 4] | 0x20) == (byte)'m' && raw[pos + 5] == 0
                    && (raw[pos + 6] | 0x20) == (byte)'l' && raw[pos + 7] == 0;
            }
            return false;
        }

        int offset = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
        while (offset < raw.Length && IsAsciiWhitespace(raw[offset]))
        {
            offset++;
        }
        return offset + 4 <= raw.Length
            && raw[offset] == (byte)'<'
            && (raw[offset + 1] | 0x20) == (byte)'x'
            && (raw[offset + 2] | 0x20) == (byte)'m'
            && (raw[offset + 3] | 0x20) == (byte)'l';
    }

    private static bool IsAsciiWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';
}

/// <summary>
/// Independent MS-ADTG TableGram codec ([MS-ADTG] §2.2.3.14; II-12 §24; W-09/events-persistence-inventory).
/// Verified byte-for-byte against:
/// <list type="bullet">
///   <item>the 568-byte read-only <c>T</c> TableGram in <c>evidence/r-ado-1b/persist-stream-roundtrip</c>,
///     <c>evidence/r-ado-1b/persist-overwrite-flags</c>, <c>evidence/r-fix-wire-ado/persist-save-two-parameter</c>,
///     and <c>evidence/r-q45-querydef-stream-rollback/stream-save-into-open</c> (<c>sha256 03cdca6d816d...</c>);</item>
///   <item>the 861-byte updatable/pending-change <c>W</c> TableGram retained via <c>nativeRead keep: true</c> in
///     <c>evidence/r-q68-ready-gate/ado-events-async-and-persist-accdb</c> (<c>q68-adtg.dat</c>, <c>sha256 c6d383d7188f...</c>)
///     and the 851-byte <c>pending.adtg</c> in <c>evidence/r-ado-1b/persist-reconnect-adtg</c> (<c>sha256 7f3a6ac0434f...</c>);</item>
///   <item>the 1156-byte 15-type read-only <c>T</c> TableGram (<c>t.adtg</c>) in <c>evidence/r-ado-1b/persist-roundtrip-typed</c>
///     (<c>sha256 8f7d64581c20...</c>, 19-byte OLE DB <c>DB_NUMERIC</c> payload for <c>adNumeric</c>).</item>
/// </list>
/// </summary>
internal static unsafe class AdoAdtgCodec
{
    private const byte TokenHeader = 0x01;
    private const byte TokenTableDescriptor = 0x05;
    private const byte TokenColumnDescriptor = 0x06;
    private const byte TokenUnchangedRow = 0x07;
    private const byte TokenChangeRow = 0x0A;
    private const byte TokenDeleteRow = 0x0C;
    private const byte TokenInsertRow = 0x0D;
    private const byte TokenDone = 0x0F;
    private const byte TokenRowsetProperties = 0x10;

    private const ushort ColPropBaseTable = 0x0001;
    private const ushort ColPropBaseColumn = 0x0002;
    private const ushort ColPropIsKeyColumn = 0x0003;

    // Published MS-ADTG / OLE DB GUIDs confirmed in r-ado-1b/persist-stream-roundtrip #25:
    private static readonly byte[] HandlerGuid = new Guid("3FF292B6-B204-11CF-8D23-00AA005FFE58").ToByteArray();
    private static readonly byte[] ResultDescriptorGuid = new Guid("F663ADD2-EB02-11CF-B0E3-00AA003F000F").ToByteArray();
    private static readonly byte[] PropSetAdcGuid = new Guid("B68E3CC1-6DEB-11D0-8DF6-00AA005FFE58").ToByteArray();
    private static readonly byte[] PropSetRowsetGuid = new Guid("C8B522BE-5CF3-11CE-ADE5-00AA0044773D").ToByteArray();

    public static byte[] Encode(PersistedRecordsetData data, out Failure? refusal)
    {
        refusal = null;
        // evidence/r-ado-stream-record-adox/ado-record-and-mspersist-edges-accdb (0aa3112f59.a1 output_join.adtg 715B):
        // updatable Recordsets (including multi-table INNER JOIN) collect distinct non-empty BaseTableName values in
        // first-appearance order (1-based), emit cTables = baseTables.Count, emit one TokenTableDescriptor per table
        // (in reverse ordinal order matching MSPersist), and tag each column with its (baseTableOrd, baseColOrd).
        var baseTables = new List<string>();
        var baseTableOrdinals = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        var colBaseTableOrd = new ushort[data.Columns.Length];
        var colBaseColOrd = new ushort[data.Columns.Length];
        if (data.IsUpdatable)
        {
            var perTableColCount = new Dictionary<ushort, ushort>();
            for (int i = 0; i < data.Columns.Length; i++)
            {
                string? bt = data.Columns[i].BaseTableName;
                if (string.IsNullOrEmpty(bt))
                {
                    continue;
                }
                if (!baseTableOrdinals.TryGetValue(bt, out ushort tOrd))
                {
                    tOrd = (ushort)(baseTables.Count + 1);
                    baseTables.Add(bt);
                    baseTableOrdinals[bt] = tOrd;
                }
                ushort cOrd = (ushort)(perTableColCount.GetValueOrDefault(tOrd) + 1);
                perTableColCount[tOrd] = cOrd;
                colBaseTableOrd[i] = tOrd;
                colBaseColOrd[i] = cOrd;
            }
        }

        uint originalRowCount = 0;
        foreach (PersistedRow row in data.Rows)
        {
            if (row.State != ClientRowState.New)
            {
                originalRowCount++;
            }
        }

        using var ms = new MemoryStream(512);
        using var w = new BinaryWriter(ms, Encoding.Unicode, leaveOpen: true);

        // 1. adtgTokenHeader: 01 07 "TG" 21 00 00 00 00 (9 bytes)
        w.Write(TokenHeader);
        w.Write((byte)0x07);
        w.Write((byte)'T');
        w.Write((byte)'G');
        w.Write(0x00000021u);
        w.Write((byte)0x00);

        // 2. adtgTokenHandlerOptions (02, len 25)
        w.Write((byte)0x02);
        w.Write((ushort)25);
        w.Write(HandlerGuid);
        w.Write(1u); // version
        w.Write(0u); // options
        w.Write((byte)0); // cHandlerOptions

        // 3. adtgTokenResultDescriptor (03, len 103)
        // evidence/r-q68-ready-gate/ado-events-async-and-persist-accdb (q68-adtg.dat 861B) & 0aa3112f59.a1 (output_join.adtg 715B):
        // cTables = count of distinct base tables (0, 1, or N), cRows = count of original rows (excluding New).
        w.Write((byte)0x03);
        w.Write((ushort)103);
        w.Write(ResultDescriptorGuid);
        w.Write((byte)0);
        w.Write((byte)0);
        w.Write((byte)0);
        w.Write((ushort)data.Columns.Length);
        w.Write((ushort)data.Columns.Length);
        w.Write((ushort)0);
        w.Write((uint)baseTables.Count);
        w.Write(originalRowCount);
        w.Write((ushort)1); // 1 property set (DBPROPSET_ADC)
        w.Write(PropSetAdcGuid);
        w.Write((ushort)7);
        WritePropI4(w, 0x0B, 1);
        WritePropI4(w, 0x13, 1);
        WritePropEmpty(w, 0x0D);
        WritePropEmpty(w, 0x0E);
        WritePropEmpty(w, 0x0F);
        WritePropEmpty(w, 0x10);
        WritePropEmpty(w, 0x12);

        // 4. adtgTokenRowsetProperties (10, len 124)
        // q68-adtg.dat offsets 0x00A6/0x00AE: props 0x7F and 0x86 are -1 (0xFFFF) for updatable, 0 for read-only.
        short updatableFlag = data.IsUpdatable ? (short)-1 : (short)0;
        w.Write(TokenRowsetProperties);
        w.Write((ushort)124);
        w.Write((ushort)2); // 2 property sets: DBPROPSET_ROWSET + DBPROPSET_ADC
        w.Write(PropSetRowsetGuid);
        w.Write((ushort)4);
        WritePropI2(w, 0x7F, updatableFlag);
        WritePropI2(w, 0x86, updatableFlag);
        WritePropI4(w, 0x22, 0);
        WritePropI4(w, 0x49, 0);
        w.Write(PropSetAdcGuid);
        w.Write((ushort)5);
        WritePropI4(w, 4, 15);
        WritePropI4(w, 5, 2);
        WritePropI4(w, 3, 15);
        WritePropI4(w, 7, 50);
        WritePropI4(w, 8, 3);

        // 4b. adtgTokenTableDescriptor (05) for each base table (reverse ordinal order matches output_join.adtg 0x010E..0x013F).
        for (int t = baseTables.Count; t >= 1; t--)
        {
            byte[] tableBody = BuildTableDescriptorBody((ushort)t, baseTables[t - 1], data.Columns);
            w.Write(TokenTableDescriptor);
            w.Write((ushort)tableBody.Length);
            w.Write(tableBody);
        }

        // 5. adtgTokenColumnDescriptor (06) for each column
        for (int i = 0; i < data.Columns.Length; i++)
        {
            PersistedColumn col = data.Columns[i];
            if (!TryMapAdoTypeToDbType(col.AdoType, out ushort dbType))
            {
                refusal = Failure.NotModelled("NotModelled.AdoPersistAdtgType", $"ADTG persistence for ADO field type {col.AdoType} ('{col.Name}') is not recorded");
                return [];
            }

            byte[] colBody = BuildColumnDescriptorBody(col, (ushort)(i + 1), dbType, colBaseTableOrd[i], colBaseColOrd[i]);
            w.Write(TokenColumnDescriptor);
            w.Write((ushort)colBody.Length);
            w.Write(colBody);
        }

        // 6. Row operations (q68-adtg.dat offsets 0x020B..0x035B):
        // Pass 1: Deleted rows first (0x07 original + 0x0C delete marker).
        // Pass 2: Clean (0x07) and Modified (0x07 original + 0x0A change delta) rows in order.
        // Pass 3: New rows last (0x0D insert + presence mask + null mask + non-null values).
        foreach (PersistedRow row in data.Rows)
        {
            if (row.State != ClientRowState.Deleted)
            {
                continue;
            }
            w.Write(TokenUnchangedRow);
            if (!TryWriteRowValues(w, data.Columns, row.Original, out refusal))
            {
                return [];
            }
            w.Write(TokenDeleteRow);
        }

        foreach (PersistedRow row in data.Rows)
        {
            switch (row.State)
            {
                case ClientRowState.Clean:
                    w.Write(TokenUnchangedRow);
                    if (!TryWriteRowValues(w, data.Columns, row.Current, out refusal))
                    {
                        return [];
                    }
                    break;
                case ClientRowState.Modified:
                    w.Write(TokenUnchangedRow);
                    if (!TryWriteRowValues(w, data.Columns, row.Original, out refusal))
                    {
                        return [];
                    }
                    w.Write(TokenChangeRow);
                    bool[] changedNonNull = new bool[data.Columns.Length];
                    bool[] changedNull = new bool[data.Columns.Length];
                    for (int c = 0; c < data.Columns.Length; c++)
                    {
                        if (!row.ModifiedColumns[c])
                        {
                            continue;
                        }
                        if (row.Current[c].Type is VarType.Null or VarType.Empty)
                        {
                            // evidence/r-ado-stream-record-adox/ado-record-and-mspersist-edges-accdb (0aa3112f59.a1 output_upd-null.adtg 0x0224: 0a 00 30):
                            // columns modified to Null set their bit in the second (null) presence mask with no value payload.
                            changedNull[c] = true;
                        }
                        else
                        {
                            changedNonNull[c] = true;
                        }
                    }
                    WriteBitMask(w, changedNonNull, trailingUnusedOnes: false);
                    WriteBitMask(w, changedNull, trailingUnusedOnes: false);
                    for (int c = 0; c < data.Columns.Length; c++)
                    {
                        if (!changedNonNull[c])
                        {
                            continue;
                        }
                        if (!TryWriteValue(w, data.Columns[c], row.Current[c], out refusal))
                        {
                            return [];
                        }
                    }
                    break;
            }
        }

        foreach (PersistedRow row in data.Rows)
        {
            if (row.State != ClientRowState.New)
            {
                continue;
            }
            w.Write(TokenInsertRow);
            bool[] insertedNonNull = new bool[data.Columns.Length];
            bool[] insertedNull = new bool[data.Columns.Length];
            for (int c = 0; c < data.Columns.Length; c++)
            {
                insertedNonNull[c] = row.Current[c].Type is not (VarType.Null or VarType.Empty);
            }
            WriteBitMask(w, insertedNonNull, trailingUnusedOnes: false);
            WriteBitMask(w, insertedNull, trailingUnusedOnes: false);
            for (int c = 0; c < data.Columns.Length; c++)
            {
                if (!insertedNonNull[c])
                {
                    continue;
                }
                if (!TryWriteValue(w, data.Columns[c], row.Current[c], out refusal))
                {
                    return [];
                }
            }
        }

        // 7. adtgTokenDone
        w.Write(TokenDone);
        w.Flush();
        return ms.ToArray();
    }

    public static bool TryDecode(ReadOnlySpan<byte> bytes, out PersistedRecordsetData? data, out Failure? error)
    {
        data = null;
        error = null;
        int pos = 0;

        // Header: 01 07 'T' 'G' <u32 version> 00
        if (bytes.Length < 10 || bytes[0] != TokenHeader || bytes[1] != 0x07 || bytes[2] != (byte)'T' || bytes[3] != (byte)'G')
        {
            error = AdoObject.PersistenceFailure(
                AdoObject.HResultFail,
                bytes.Length >= 4 && bytes[0] == TokenHeader && bytes[1] == 0x07 && bytes[2] == (byte)'T' && bytes[3] == (byte)'G'
                    ? AdoPersistence.InvalidAdtgStreamMessage
                    : AdoPersistence.InvalidSourceFormatMessage);
            return false;
        }
        pos = 9;

        var columns = new List<PersistedColumn>();
        var rows = new List<PersistedRow>();
        var tableNames = new Dictionary<ushort, string>();
        var tableKeyOrdinals = new Dictionary<ushort, HashSet<ushort>>();
        bool sawResultDescriptor = false;
        bool isUpdatable = false;
        string? baseTableName = null;
        long stagingOrder = 0;

        try
        {
            while (pos < bytes.Length)
            {
                byte token = bytes[pos++];
                if (token == TokenDone)
                {
                    if (!sawResultDescriptor || columns.Count == 0)
                    {
                        DisposeRows(rows);
                        error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidAdtgStreamMessage);
                        return false;
                    }
                    data = new PersistedRecordsetData([.. columns], rows, baseTableName, isUpdatable);
                    return true;
                }

                if (token is 0x02 or 0x03 or TokenRowsetProperties)
                {
                    if (pos + 2 > bytes.Length)
                    {
                        goto Invalid;
                    }
                    ushort len = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(pos, 2));
                    pos += 2;
                    if (pos + len > bytes.Length)
                    {
                        goto Invalid;
                    }
                    if (token == 0x03)
                    {
                        sawResultDescriptor = true;
                    }
                    else if (token == TokenRowsetProperties && TryParseRowsetPropertiesUpdatable(bytes.Slice(pos, len)))
                    {
                        isUpdatable = true;
                    }
                    pos += len;
                    continue;
                }

                if (token == TokenTableDescriptor)
                {
                    if (!sawResultDescriptor || columns.Count > 0 || rows.Count > 0 || pos + 2 > bytes.Length)
                    {
                        goto Invalid;
                    }
                    ushort len = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(pos, 2));
                    pos += 2;
                    if (pos + len > bytes.Length)
                    {
                        goto Invalid;
                    }
                    if (!TryParseTableDescriptor(bytes.Slice(pos, len), out ushort tableOrd, out string? rawTableName, out HashSet<ushort>? keyOrds))
                    {
                        goto Invalid;
                    }
                    tableNames[tableOrd] = rawTableName!;
                    tableKeyOrdinals[tableOrd] = keyOrds!;
                    baseTableName ??= rawTableName;
                    isUpdatable = true;
                    pos += len;
                    continue;
                }

                if (token == TokenColumnDescriptor)
                {
                    if (rows.Count > 0 || pos + 2 > bytes.Length)
                    {
                        goto Invalid;
                    }
                    ushort len = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(pos, 2));
                    pos += 2;
                    if (pos + len > bytes.Length)
                    {
                        goto Invalid;
                    }
                    if (!TryParseColumnDescriptor(bytes.Slice(pos, len), tableNames, tableKeyOrdinals, out PersistedColumn? col, out Failure? colRefusal))
                    {
                        if (colRefusal is not null)
                        {
                            DisposeRows(rows);
                            error = colRefusal;
                            return false;
                        }
                        goto Invalid;
                    }
                    columns.Add(col!);
                    if (!string.IsNullOrEmpty(col!.BaseTableName))
                    {
                        baseTableName ??= col.BaseTableName;
                        isUpdatable = true;
                    }
                    pos += len;
                    continue;
                }

                if (token == TokenUnchangedRow)
                {
                    if (!sawResultDescriptor || columns.Count == 0)
                    {
                        goto Invalid;
                    }
                    if (!TryReadRowValues(bytes, ref pos, columns, out OwnedVariant[]? vals))
                    {
                        goto Invalid;
                    }
                    OwnedVariant[] orig;
                    try
                    {
                        orig = CloneVariants(vals!);
                    }
                    catch
                    {
                        DisposeVariants(vals!);
                        throw;
                    }
                    rows.Add(new PersistedRow(
                        ClientRowState.Clean,
                        vals!,
                        orig,
                        new bool[columns.Count],
                        stagingOrder: 0));
                    continue;
                }

                if (token == TokenDeleteRow)
                {
                    if (!sawResultDescriptor || columns.Count == 0 || rows.Count == 0 || rows[^1].State != ClientRowState.Clean)
                    {
                        goto Invalid;
                    }
                    // Transfer Clean row's Current/Original ownership directly into Deleted (zero re-clone, zero leak).
                    PersistedRow prev = rows[^1];
                    rows[^1] = new PersistedRow(ClientRowState.Deleted, prev.Current, prev.Original, new bool[columns.Count], ++stagingOrder);
                    isUpdatable = true;
                    continue;
                }

                if (token == TokenChangeRow)
                {
                    if (!sawResultDescriptor || columns.Count == 0 || rows.Count == 0 || rows[^1].State != ClientRowState.Clean)
                    {
                        goto Invalid;
                    }
                    if (!TryReadPresenceMask(bytes, ref pos, columns.Count, out bool[]? nonNullMask)
                        || !TryReadPresenceMask(bytes, ref pos, columns.Count, out bool[]? nullMask))
                    {
                        goto Invalid;
                    }
                    for (int i = 0; i < columns.Count; i++)
                    {
                        if (nonNullMask![i] && nullMask![i])
                        {
                            goto Invalid;
                        }
                    }
                    PersistedRow prev = rows[^1];
                    OwnedVariant[]? current = null;
                    try
                    {
                        current = CloneVariants(prev.Original);
                        bool[] modified = new bool[columns.Count];
                        for (int i = 0; i < columns.Count; i++)
                        {
                            if (nullMask![i])
                            {
                                current[i].Dispose();
                                current[i] = OwnedVariant.Null();
                                modified[i] = true;
                                continue;
                            }
                            if (!nonNullMask![i])
                            {
                                continue;
                            }
                            if (!TryReadValue(bytes, ref pos, columns[i], out OwnedVariant? v))
                            {
                                DisposeVariants(current);
                                current = null;
                                goto Invalid;
                            }
                            current[i].Dispose();
                            current[i] = v!;
                            modified[i] = true;
                        }
                        // Transfer prev.Original ownership; dispose only superseded prev.Current.
                        DisposeVariants(prev.Current);
                        rows[^1] = new PersistedRow(ClientRowState.Modified, current, prev.Original, modified, ++stagingOrder);
                        current = null;
                    }
                    catch
                    {
                        if (current is not null)
                        {
                            DisposeVariants(current);
                        }
                        throw;
                    }
                    isUpdatable = true;
                    continue;
                }

                if (token == TokenInsertRow)
                {
                    if (!sawResultDescriptor || columns.Count == 0)
                    {
                        goto Invalid;
                    }
                    if (!TryReadPresenceMask(bytes, ref pos, columns.Count, out bool[]? nonNullMask)
                        || !TryReadPresenceMask(bytes, ref pos, columns.Count, out bool[]? _))
                    {
                        goto Invalid;
                    }
                    var vals = new OwnedVariant[columns.Count];
                    int populated = 0;
                    OwnedVariant[]? orig = null;
                    try
                    {
                        for (int i = 0; i < columns.Count; i++)
                        {
                            if (!nonNullMask![i])
                            {
                                vals[i] = OwnedVariant.Null();
                                populated = i + 1;
                                continue;
                            }
                            if (!TryReadValue(bytes, ref pos, columns[i], out OwnedVariant? v))
                            {
                                DisposeVariants(vals, populated);
                                goto Invalid;
                            }
                            vals[i] = v!;
                            populated = i + 1;
                        }
                        orig = CreateNullVariants(columns.Count);
                    }
                    catch
                    {
                        DisposeVariants(vals, populated);
                        if (orig is not null)
                        {
                            DisposeVariants(orig);
                        }
                        throw;
                    }
                    isUpdatable = true;
                    rows.Add(new PersistedRow(ClientRowState.New, vals, orig, new bool[columns.Count], ++stagingOrder));
                    continue;
                }

                goto Invalid;
            }
        }
        catch
        {
            DisposeRows(rows);
            error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidAdtgStreamMessage);
            return false;
        }

    Invalid:
        DisposeRows(rows);
        error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidAdtgStreamMessage);
        return false;
    }

    private static byte[] BuildColumnDescriptorBody(PersistedColumn col, ushort ordinal, ushort dbType, ushort baseTableOrdinal, ushort baseColOrdinal)
    {
        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.Unicode, leaveOpen: true);

        if (baseTableOrdinal > 0 && !string.IsNullOrEmpty(col.BaseTableName))
        {
            // q68-adtg.dat offsets 0x0127..0x020A & 0aa3112f59.a1 output_join.adtg 0x0140..0x0259:
            // presence 0xF0 emits inline base table ordinal (1-based), base column ordinal within that table (1-based), and base column name.
            string baseColName = !string.IsNullOrEmpty(col.BaseColumnName) ? col.BaseColumnName : col.Name;
            w.Write((byte)0xF0);
            w.Write((ushort)1);
            w.Write(ordinal);
            w.Write((ushort)col.Name.Length);
            w.Write(Encoding.Unicode.GetBytes(col.Name));
            w.Write(baseTableOrdinal);
            w.Write(baseColOrdinal);
            w.Write((ushort)baseColName.Length);
            w.Write(Encoding.Unicode.GetBytes(baseColName));
        }
        else
        {
            w.Write((byte)0x80);
            w.Write((ushort)1);
            w.Write(ordinal);
            w.Write((ushort)col.Name.Length);
            w.Write(Encoding.Unicode.GetBytes(col.Name));
        }

        w.Write(dbType);
        w.Write((uint)col.DefinedSize);
        w.Write((uint)col.Precision);
        w.Write((uint)col.NumericScale);
        w.Write((uint)col.Attributes);
        w.Write((ushort)0); // propCount
        w.Write((ushort)0xFFFF);
        w.Flush();
        return ms.ToArray();
    }

    private static bool TryParseColumnDescriptor(
        ReadOnlySpan<byte> body,
        Dictionary<ushort, string> tableNames,
        Dictionary<ushort, HashSet<ushort>> tableKeyOrdinals,
        out PersistedColumn? column,
        out Failure? refusal)
    {
        column = null;
        refusal = null;
        if (body.Length < 29)
        {
            return false;
        }
        byte presence = body[0];
        ushort ordinal = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(3, 2));
        int pos = 5;
        string name = "";
        if ((presence & 0x80) != 0)
        {
            if (!TryReadLengthPrefixedUtf16(body, ref pos, out string? friendly))
            {
                return false;
            }
            name = friendly!;
        }
        ushort baseTableOrdinal = 0;
        if ((presence & 0x40) != 0)
        {
            if (pos + 2 > body.Length) return false;
            baseTableOrdinal = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2));
            pos += 2;
        }
        if ((presence & 0x20) != 0)
        {
            if (pos + 2 > body.Length) return false;
            pos += 2; // base column ordinal
        }
        string? baseColumn = null;
        if ((presence & 0x10) != 0)
        {
            if (!TryReadLengthPrefixedUtf16(body, ref pos, out baseColumn))
            {
                return false;
            }
        }
        if (pos + 22 > body.Length)
        {
            return false;
        }
        ushort dbType = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2));
        pos += 2;
        int definedSize = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        byte precision = (byte)BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        byte scale = (byte)BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        int attributes = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
        pos += 4;
        ushort propCount = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2));
        pos += 2;

        string? baseTable = baseTableOrdinal > 0 && tableNames.TryGetValue(baseTableOrdinal, out string? tn) ? tn : null;
        bool isKey = baseTableOrdinal > 0
            && tableKeyOrdinals.TryGetValue(baseTableOrdinal, out HashSet<ushort>? keys)
            && keys.Contains(ordinal);
        for (int p = 0; p < propCount; p++)
        {
            if (pos + 4 > body.Length)
            {
                return false;
            }
            ushort propId = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2));
            ushort propLen = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos + 2, 2));
            pos += 4;
            if (pos + propLen > body.Length)
            {
                return false;
            }
            ReadOnlySpan<byte> propBytes = body.Slice(pos, propLen);
            pos += propLen;
            if (propId == ColPropBaseTable)
            {
                if ((propLen & 1) != 0)
                {
                    return false;
                }
                baseTable = Encoding.Unicode.GetString(propBytes);
            }
            else if (propId == ColPropBaseColumn)
            {
                if ((propLen & 1) != 0)
                {
                    return false;
                }
                baseColumn = Encoding.Unicode.GetString(propBytes);
            }
            else if (propId == ColPropIsKeyColumn && propLen >= 1)
            {
                isKey = propBytes[0] != 0;
            }
        }

        if (dbType == 0x0014) // DBTYPE_I8 (adBigInt = 20): no retained ACE/MSPersist ADTG record
        {
            refusal = Failure.NotModelled("NotModelled.AdoPersistAdtgType", $"ADTG persistence for ADO field type 20 ('{name}') is not recorded");
            return false;
        }
        if (!TryMapDbTypeToAdoType(dbType, attributes, out int adoType))
        {
            return false;
        }

        column = new PersistedColumn(name, adoType, definedSize, precision, scale, attributes, baseTable, baseColumn, isKey);
        return true;
    }

    private static bool TryWriteRowValues(BinaryWriter w, PersistedColumn[] columns, OwnedVariant[] values, out Failure? refusal)
    {
        refusal = null;
        bool[] present = new bool[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            present[i] = values[i].Type is not (VarType.Null or VarType.Empty);
        }
        WritePresenceMask(w, present);
        for (int i = 0; i < columns.Length; i++)
        {
            if (!present[i])
            {
                continue;
            }
            if (!TryWriteValue(w, columns[i], values[i], out refusal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryWriteValue(BinaryWriter w, PersistedColumn col, OwnedVariant val, out Failure? refusal)
    {
        refusal = null;
        switch (col.AdoType)
        {
            case 3: // adInteger
                w.Write((int)val.Pointer->Int64);
                return true;
            case 2: // adSmallInt
                w.Write((short)val.Pointer->Int64);
                return true;
            case 17: // adUnsignedTinyInt
                w.Write((byte)val.Pointer->Int64);
                return true;
            case 11: // adBoolean
                w.Write((short)val.Pointer->Int64);
                return true;
            case 4: // adSingle
                w.Write((int)val.Pointer->Int64);
                return true;
            case 5: // adDouble
                w.Write(BitConverter.DoubleToInt64Bits(val.Pointer->Double));
                return true;
            case 6: // adCurrency
                w.Write(val.Pointer->Int64);
                return true;
            case 7: // adDate
                w.Write(BitConverter.DoubleToInt64Bits(val.Pointer->Double));
                return true;
            case 72: // adGUID
                {
                    string s = val.Pointer->Pointer != 0 ? Bstrs.Chars(val.Pointer->Pointer).ToString() : "";
                    w.Write(Guid.Parse(s).ToByteArray());
                    return true;
                }
            case 131: // adNumeric (OLE DB DB_NUMERIC: 19 bytes — precision, scale, sign [1=non-negative, 0=negative], 16-byte LE val)
                {
                    DecimalValue d = ReadDecimalValue(val);
                    // r-str-ado-act/ado-persist #41[3].1[9].0: ADTG normalizes zero Decimal sign to positive (1).
                    bool neg = d.Negative && (d.High32 != 0 || d.Low64 != 0);
                    w.Write(col.Precision);
                    w.Write(d.Scale);
                    w.Write(neg ? (byte)0x00 : (byte)0x01);
                    w.Write(d.Low64);
                    w.Write(d.High32);
                    w.Write(0u);
                    return true;
                }
            case 202: // adVarWChar
            case 203: // adLongVarWChar
                {
                    // BUG-CRB-020: copy raw UTF-16LE code units directly from BSTR so lone surrogates
                    // survive ADTG persistence without Encoding.Unicode U+FFFD replacement, and guard
                    // the 1-byte length prefix against modulo-256 wrap.
                    ReadOnlySpan<char> chars = val.Pointer->Pointer != 0 ? Bstrs.Chars(val.Pointer->Pointer) : ReadOnlySpan<char>.Empty;
                    int byteLen = checked(chars.Length * 2);
                    if (col.AdoType == 202 && col.DefinedSize <= 127)
                    {
                        if (byteLen > byte.MaxValue)
                        {
                            refusal = Failure.NotModelled(
                                "NotModelled.AdoPersistAdtgVarWCharLength",
                                $"ADTG persistence for adVarWChar column '{col.Name}' with DefinedSize={col.DefinedSize} and UTF-16 byte length {byteLen} > 255 is not recorded");
                            return false;
                        }
                        w.Write((byte)byteLen);
                    }
                    else
                    {
                        w.Write(byteLen);
                    }
                    if (byteLen > 0)
                    {
                        if (BitConverter.IsLittleEndian)
                        {
                            w.Write(MemoryMarshal.AsBytes(chars));
                        }
                        else
                        {
                            Span<byte> buf = byteLen <= 512 ? stackalloc byte[byteLen] : new byte[byteLen];
                            for (int i = 0; i < chars.Length; i++)
                            {
                                BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice(i * 2, 2), chars[i]);
                            }
                            w.Write(buf);
                        }
                    }
                    return true;
                }
            case 204: // adVarBinary
            case 205: // adLongVarBinary
                {
                    nint psa = val.Pointer->Pointer;
                    int len = 0;
                    int lower = 0;
                    if (psa != 0)
                    {
                        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
                        if (shape.Length != 1)
                        {
                            refusal = Failure.NotModelled(
                                "NotModelled.AdoPersistAdtgBinaryRank",
                                $"ADTG persistence for multi-dimensional binary array on column '{col.Name}' is not recorded");
                            return false;
                        }
                        lower = shape[0].Lower;
                        len = shape[0].Count;
                    }
                    if (col.AdoType == 204 && col.DefinedSize <= 255)
                    {
                        if (len > byte.MaxValue)
                        {
                            refusal = Failure.NotModelled(
                                "NotModelled.AdoPersistAdtgVarBinaryLength",
                                $"ADTG persistence for adVarBinary column '{col.Name}' with DefinedSize={col.DefinedSize} and length {len} > 255 is not recorded");
                            return false;
                        }
                        w.Write((byte)len);
                    }
                    else
                    {
                        w.Write(len);
                    }
                    if (len > 0)
                    {
                        byte[] raw = new byte[len];
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, lower), len).CopyTo(raw);
                        w.Write(raw);
                    }
                    return true;
                }
            default:
                refusal = Failure.NotModelled("NotModelled.AdoPersistAdtgValue", $"ADTG value encoding for ADO type {col.AdoType} ('{col.Name}') is not recorded");
                return false;
        }
    }

    private static bool TryReadRowValues(ReadOnlySpan<byte> bytes, ref int pos, List<PersistedColumn> columns, out OwnedVariant[]? values)
    {
        values = null;
        if (!TryReadPresenceMask(bytes, ref pos, columns.Count, out bool[]? present))
        {
            return false;
        }
        var result = new OwnedVariant[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            if (!present![i])
            {
                result[i] = OwnedVariant.Null();
                continue;
            }
            if (!TryReadValue(bytes, ref pos, columns[i], out OwnedVariant? v))
            {
                DisposeVariants(result, i);
                return false;
            }
            result[i] = v!;
        }
        values = result;
        return true;
    }

    private static bool TryReadValue(ReadOnlySpan<byte> bytes, ref int pos, PersistedColumn col, out OwnedVariant? value)
    {
        value = null;
        switch (col.AdoType)
        {
            case 3:
                if (pos + 4 > bytes.Length) return false;
                value = OwnedVariant.FromInt32(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4)));
                pos += 4;
                return true;
            case 2:
                if (pos + 2 > bytes.Length) return false;
                value = OwnedVariant.FromInt16(BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(pos, 2)));
                pos += 2;
                return true;
            case 17:
                if (pos + 1 > bytes.Length) return false;
                value = OwnedVariant.FromByte(bytes[pos++]);
                return true;
            case 11:
                if (pos + 2 > bytes.Length) return false;
                value = OwnedVariant.FromBoolean(BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(pos, 2)) != 0);
                pos += 2;
                return true;
            case 4:
                if (pos + 4 > bytes.Length) return false;
                value = OwnedVariant.FromSingle(BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4))));
                pos += 4;
                return true;
            case 5:
                if (pos + 8 > bytes.Length) return false;
                value = OwnedVariant.FromDouble(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(pos, 8))));
                pos += 8;
                return true;
            case 6:
                if (pos + 8 > bytes.Length) return false;
                value = OwnedVariant.FromCurrency(BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(pos, 8)));
                pos += 8;
                return true;
            case 7:
                if (pos + 8 > bytes.Length) return false;
                value = OwnedVariant.FromDate(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(pos, 8))));
                pos += 8;
                return true;
            case 72:
                if (pos + 16 > bytes.Length) return false;
                value = OwnedVariant.FromText(new Guid(bytes.Slice(pos, 16)).ToString("B").ToUpperInvariant());
                pos += 16;
                return true;
            case 131:
                if (pos + 19 > bytes.Length) return false;
                _ = bytes[pos++]; // precision
                byte scale = bytes[pos++];
                if (scale > 28) return false;
                byte sign = bytes[pos++];
                if (sign > 1) return false;
                ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos, 8));
                pos += 8;
                uint hi = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos, 4));
                pos += 4;
                uint hi2 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos, 4));
                pos += 4;
                if (hi2 != 0) return false;
                bool neg = sign == 0 && (hi != 0 || lo != 0);
                value = OwnedVariant.FromDecimal(new DecimalValue(scale, neg, hi, lo));
                return true;
            case 202:
            case 203:
                {
                    int byteLen;
                    if (col.AdoType == 202 && col.DefinedSize <= 127)
                    {
                        if (pos + 1 > bytes.Length) return false;
                        byteLen = bytes[pos++];
                    }
                    else
                    {
                        if (pos + 4 > bytes.Length) return false;
                        byteLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4));
                        pos += 4;
                    }
                    if (byteLen < 0 || (byteLen & 1) != 0 || byteLen > bytes.Length - pos) return false;
                    ReadOnlySpan<byte> raw = bytes.Slice(pos, byteLen);
                    pos += byteLen;
                    // BUG-CRB-020: reconstruct BSTR from raw UTF-16LE code units so lone surrogates round-trip without U+FFFD replacement.
                    if (byteLen == 0)
                    {
                        value = OwnedVariant.FromText(ReadOnlySpan<char>.Empty);
                    }
                    else if (BitConverter.IsLittleEndian)
                    {
                        value = OwnedVariant.FromText(MemoryMarshal.Cast<byte, char>(raw));
                    }
                    else
                    {
                        int charCount = byteLen / 2;
                        char[] chars = new char[charCount];
                        for (int i = 0; i < charCount; i++)
                        {
                            chars[i] = (char)BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(i * 2, 2));
                        }
                        value = OwnedVariant.FromText(chars);
                    }
                    return true;
                }
            case 204:
            case 205:
                {
                    int byteLen;
                    if (col.AdoType == 204 && col.DefinedSize <= 255)
                    {
                        if (pos + 1 > bytes.Length) return false;
                        byteLen = bytes[pos++];
                    }
                    else
                    {
                        if (pos + 4 > bytes.Length) return false;
                        byteLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4));
                        pos += 4;
                    }
                    if (byteLen < 0 || byteLen > bytes.Length - pos) return false;
                    nint psa = SafeArrays.Create(VarType.UI1, (0, byteLen));
                    if (byteLen > 0)
                    {
                        bytes.Slice(pos, byteLen).CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), byteLen));
                    }
                    pos += byteLen;
                    value = OwnedVariant.TakeArray(psa, VarType.UI1);
                    return true;
                }
            default:
                return false;
        }
    }

    private static void WritePresenceMask(BinaryWriter w, bool[] bits) =>
        WriteBitMask(w, bits, trailingUnusedOnes: true);

    private static bool TryReadPresenceMask(ReadOnlySpan<byte> bytes, ref int pos, int count, out bool[]? bits)
    {
        bits = null;
        int byteCount = (count + 7) / 8;
        if (pos + byteCount > bytes.Length)
        {
            return false;
        }
        bool[] result = new bool[count];
        for (int i = 0; i < count; i++)
        {
            byte b = bytes[pos + (i / 8)];
            result[i] = (b & (1 << (7 - (i % 8)))) != 0;
        }
        pos += byteCount;
        bits = result;
        return true;
    }

    private static void WritePropI2(BinaryWriter w, uint propId, short value)
    {
        w.Write(propId);
        w.Write((ushort)2);
        w.Write(value);
    }

    private static void WritePropI4(BinaryWriter w, uint propId, int value)
    {
        w.Write(propId);
        w.Write((ushort)4);
        w.Write(value);
    }

    private static void WritePropEmpty(BinaryWriter w, uint propId)
    {
        w.Write(propId);
        w.Write((ushort)0);
    }

    private static bool TryMapAdoTypeToDbType(int adoType, out ushort dbType)
    {
        dbType = adoType switch
        {
            2 => 0x0002,   // DBTYPE_I2
            3 => 0x0003,   // DBTYPE_I4
            4 => 0x0004,   // DBTYPE_R4
            5 => 0x0005,   // DBTYPE_R8
            6 => 0x0006,   // DBTYPE_CY
            7 => 0x0007,   // DBTYPE_DATE
            11 => 0x000B,  // DBTYPE_BOOL
            17 => 0x0011,  // DBTYPE_UI1
            72 => 0x0048,  // DBTYPE_GUID
            131 => 0x0083, // DBTYPE_NUMERIC
            202 or 203 => 0x0082, // DBTYPE_WSTR
            204 or 205 => 0x0080, // DBTYPE_BYTES
            _ => 0,
        };
        return dbType != 0;
    }

    private static bool TryMapDbTypeToAdoType(ushort dbType, int attributes, out int adoType)
    {
        bool isLong = (attributes & 128) != 0;
        adoType = dbType switch
        {
            0x0002 => 2,
            0x0003 => 3,
            0x0004 => 4,
            0x0005 => 5,
            0x0006 => 6,
            0x0007 => 7,
            0x000B => 11,
            0x0011 => 17,
            0x0048 => 72,
            0x0083 => 131,
            0x0082 => isLong ? 203 : 202,
            0x0080 => isLong ? 205 : 204,
            _ => 0,
        };
        return adoType != 0;
    }

    internal static DecimalValue ReadDecimalValue(OwnedVariant v)
    {
        byte* b = (byte*)v.Pointer;
        DecimalLayout d = TargetDeclarations.WindowsX64.Decimal;
        byte scale = b[d.ScaleOffset];
        bool neg = (b[d.SignOffset] & d.NegativeSign) != 0;
        uint hi = *(uint*)(b + d.High32Offset);
        ulong lo = *(ulong*)(b + d.Low64Offset);
        return new DecimalValue(scale, neg, hi, lo);
    }

    internal static OwnedVariant[] CreateNullVariants(int count)
    {
        var arr = new OwnedVariant[count];
        for (int i = 0; i < count; i++)
        {
            arr[i] = OwnedVariant.Null();
        }
        return arr;
    }

    internal static OwnedVariant[] CloneVariants(OwnedVariant[] src)
    {
        var copy = new OwnedVariant[src.Length];
        int copied = 0;
        try
        {
            for (int i = 0; i < src.Length; i++)
            {
                copy[i] = CloneVariant(src[i]);
                copied = i + 1;
            }
            return copy;
        }
        catch
        {
            for (int i = 0; i < copied; i++)
            {
                copy[i].Dispose();
            }
            throw;
        }
    }

    internal static OwnedVariant CloneVariant(OwnedVariant v)
    {
        if (v.Type == (VarType.Array | VarType.UI1) && v.Pointer->Pointer != 0)
        {
            nint psa = v.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            if (shape.Length != 1)
            {
                return v.CopyPreservingReference();
            }
            int len = shape[0].Count;
            nint copy = SafeArrays.Create(VarType.UI1, (0, len));
            if (len > 0)
            {
                new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, shape[0].Lower), len)
                    .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, 0), len));
            }
            return OwnedVariant.TakeArray(copy, VarType.UI1);
        }
        return v.CopyPreservingReference();
    }

    private static void DisposeRows(List<PersistedRow> rows)
    {
        foreach (PersistedRow row in rows)
        {
            row.Dispose();
        }
        rows.Clear();
    }

    internal static void DisposeVariants(OwnedVariant[] arr, int? count = null)
    {
        int n = count ?? arr.Length;
        for (int i = 0; i < n; i++)
        {
            arr[i]?.Dispose();
        }
    }

    private static byte[] BuildTableDescriptorBody(ushort tableOrdinal, string baseTableName, PersistedColumn[] columns)
    {
        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.Unicode, leaveOpen: true);

        string quoted = $"\"{baseTableName}\"";
        w.Write(tableOrdinal); // table ordinal (1-based)
        w.Write((ushort)quoted.Length);
        w.Write(Encoding.Unicode.GetBytes(quoted));
        w.Write((ushort)baseTableName.Length);
        w.Write(Encoding.Unicode.GetBytes(baseTableName));
        w.Write((ushort)0); // catalog name (empty)

        ushort tableColCount = 0;
        var keyOrdinals = new List<ushort>();
        for (int i = 0; i < columns.Length; i++)
        {
            if (string.Equals(columns[i].BaseTableName, baseTableName, StringComparison.OrdinalIgnoreCase))
            {
                tableColCount++;
                if (columns[i].IsKeyColumn)
                {
                    keyOrdinals.Add((ushort)(i + 1));
                }
            }
        }
        w.Write(tableColCount);
        w.Write((ushort)keyOrdinals.Count);
        foreach (ushort k in keyOrdinals)
        {
            w.Write(k);
        }

        w.Flush();
        return ms.ToArray();
    }

    private static bool TryParseTableDescriptor(
        ReadOnlySpan<byte> body,
        out ushort tableOrdinal,
        out string? rawTableName,
        out HashSet<ushort>? keyOrdinals)
    {
        tableOrdinal = 0;
        rawTableName = null;
        keyOrdinals = null;
        int pos = 0;
        if (pos + 2 > body.Length) return false;
        tableOrdinal = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2));
        pos += 2;

        if (!TryReadLengthPrefixedUtf16(body, ref pos, out _)) return false; // quoted table name
        if (!TryReadLengthPrefixedUtf16(body, ref pos, out string? rawName)) return false;
        if (!TryReadLengthPrefixedUtf16(body, ref pos, out _)) return false; // catalog name

        if (pos + 4 > body.Length) return false;
        _ = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2)); // cCols
        ushort keyCount = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos + 2, 2));
        pos += 4;
        if (pos + (keyCount * 2) > body.Length) return false;

        var keys = new HashSet<ushort>();
        for (int i = 0; i < keyCount; i++)
        {
            keys.Add(BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2)));
            pos += 2;
        }
        rawTableName = rawName;
        keyOrdinals = keys;
        return true;
    }

    private static bool TryReadLengthPrefixedUtf16(ReadOnlySpan<byte> body, ref int pos, out string? text)
    {
        text = null;
        if (pos + 2 > body.Length) return false;
        ushort chars = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2));
        pos += 2;
        int byteLen = chars * 2;
        if (pos + byteLen > body.Length) return false;
        text = chars == 0 ? "" : Encoding.Unicode.GetString(body.Slice(pos, byteLen));
        pos += byteLen;
        return true;
    }

    private static void WriteBitMask(BinaryWriter w, bool[] bits, bool trailingUnusedOnes)
    {
        int byteCount = (bits.Length + 7) / 8;
        for (int b = 0; b < byteCount; b++)
        {
            byte mask = 0;
            for (int bit = 0; bit < 8; bit++)
            {
                int colIdx = (b * 8) + bit;
                // Token 0x07 pads trailing unused bits with 1 (0xFF/0xCF in r-ado-1b/persist-stream-roundtrip);
                // tokens 0x0A/0x0D pad trailing unused bits with 0 (0x08/0xC0 in q68-adtg.dat).
                bool isSet = colIdx >= bits.Length ? trailingUnusedOnes : bits[colIdx];
                if (isSet)
                {
                    mask |= (byte)(1 << (7 - bit));
                }
            }
            w.Write(mask);
        }
    }

    private static bool TryParseRowsetPropertiesUpdatable(ReadOnlySpan<byte> body)
    {
        if (body.Length < 2)
        {
            return false;
        }
        ushort propSetCount = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(0, 2));
        int pos = 2;
        for (int s = 0; s < propSetCount; s++)
        {
            if (pos + 18 > body.Length)
            {
                return false;
            }
            bool isRowsetPropSet = body.Slice(pos, 16).SequenceEqual(PropSetRowsetGuid);
            pos += 16;
            ushort propCount = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos, 2));
            pos += 2;
            for (int p = 0; p < propCount; p++)
            {
                if (pos + 6 > body.Length)
                {
                    return false;
                }
                uint propId = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pos, 4));
                ushort propLen = BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(pos + 4, 2));
                pos += 6;
                if (pos + propLen > body.Length)
                {
                    return false;
                }
                if (isRowsetPropSet && propId is 0x7F or 0x86 && propLen == 2 && BinaryPrimitives.ReadInt16LittleEndian(body.Slice(pos, 2)) != 0)
                {
                    return true;
                }
                pos += propLen;
            }
        }
        return false;
    }
}

/// <summary>
/// Independent MS-Persist XML RowsetSchema codec (II-12 §24; W-09/events-persistence-inventory).
/// Verified character-for-character against <c>sx.ReadText(-1)</c> (1,460 chars / 2,922 bytes UTF-16LE with BOM)
/// in <c>evidence/r-ado-1b/persist-stream-roundtrip</c> and <c>evidence/r-q45-querydef-stream-rollback/stream-save-into-open</c>.
/// </summary>
internal static unsafe class AdoXmlPersistCodec
{
    private const string NsSchema = "uuid:BDC6E3F0-6DA3-11d1-A2A3-00AA00C14882";
    private const string NsDataType = "uuid:C2F41010-65B3-11d1-A29F-00AA00C14882";
    private const string NsRowset = "urn:schemas-microsoft-com:rowset";
    private const string NsRow = "#RowsetSchema";

    private const int XmlAttributeWrapBytes = 107;

    /// <summary>
    /// Encode a persisted Recordset as MS-Persist XML. MS-Persist wraps <c>&lt;s:AttributeType&gt;</c>,
    /// <c>&lt;s:datatype&gt;</c>, and <c>&lt;z:row&gt;</c> attributes with <c>\r\n&lt;indent&gt; </c> when the current
    /// line's encoded byte width exceeds 107 bytes (2 bytes/char for UTF-16LE <c>ADODB.Stream</c> output:
    /// <c>evidence/r-ado-1b/persist-stream-roundtrip</c> 2922B and
    /// <c>evidence/r-q95-ready-gate/ado-persist-typed-and-stream-roundtrip-kept-bytes-accdb</c> 7552B;
    /// 1 byte/char for single-byte file output: <c>evidence/r-fix-wire-ado/persist-save-two-parameter</c> 1430B,
    /// <c>evidence/r-q68-ready-gate/ado-events-async-and-persist-accdb</c> 2400B <c>q68-xml.xml</c>,
    /// <c>evidence/r-q79-ready-gate/ado-open-persisted-no-adcmdfile</c> 2001B <c>out.xml</c>, and
    /// <c>evidence/r-q95-ready-gate/ado-persist-typed-and-stream-roundtrip-kept-bytes-accdb</c> <c>typed.xml</c> 3651B,
    /// <c>typed-batch.xml</c> 4257B, <c>typed-batch-pending.xml</c> 4358B).
    /// </summary>
    public static string Encode(PersistedRecordsetData data, out Failure? refusal, bool isUnicodeStream = true)
    {
        refusal = null;
        int bytesPerChar = isUnicodeStream ? 2 : 1;
        var sb = new StringBuilder(1536);
        sb.Append("<xml xmlns:s='").Append(NsSchema).Append("'\r\n");
        sb.Append("\txmlns:dt='").Append(NsDataType).Append("'\r\n");
        sb.Append("\txmlns:rs='").Append(NsRowset).Append("'\r\n");
        sb.Append("\txmlns:z='").Append(NsRow).Append("'>\r\n");
        sb.Append("<s:Schema id='RowsetSchema'>\r\n");
        sb.Append("\t<s:ElementType name='row' content='eltOnly'");
        if (data.IsUpdatable)
        {
            sb.Append(" rs:updatable='true'");
        }
        sb.Append(">\r\n");

        for (int i = 0; i < data.Columns.Length; i++)
        {
            PersistedColumn col = data.Columns[i];
            try
            {
                XmlConvert.VerifyNCName(col.Name);
            }
            catch (XmlException)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoPersistXmlColumnName",
                    $"XML persistence for non-NCName column '{col.Name}' is not recorded");
                return "";
            }
            bool nullable = (col.Attributes & 32) != 0;
            if (!TryEscapeAttr(col.Name, $"column name '{col.Name}'", out string escapedColName, out refusal))
            {
                return "";
            }
            int lineStart = sb.Length;
            sb.Append("\t\t<s:AttributeType name='").Append(escapedColName)
              .Append("' rs:number='").Append(i + 1).Append('\'');
            int lineBytes = (sb.Length - lineStart) * bytesPerChar;
            if (nullable)
            {
                AppendWrappedAttribute(sb, ref lineBytes, "rs:nullable='true'", "\t\t\t", bytesPerChar);
            }
            AppendWrappedAttribute(sb, ref lineBytes, "rs:maydefer='true'", "\t\t\t", bytesPerChar);
            AppendWrappedAttribute(sb, ref lineBytes, "rs:writeunknown='true'", "\t\t\t", bytesPerChar);
            if (data.IsUpdatable)
            {
                if (!string.IsNullOrEmpty(col.BaseTableName))
                {
                    if (!TryEscapeAttr(col.BaseTableName, $"base table name '{col.BaseTableName}'", out string escapedBaseTable, out refusal))
                    {
                        return "";
                    }
                    AppendWrappedAttribute(sb, ref lineBytes, $"rs:basetable='{escapedBaseTable}'", "\t\t\t", bytesPerChar);
                }
                if (!string.IsNullOrEmpty(col.BaseColumnName))
                {
                    if (!TryEscapeAttr(col.BaseColumnName, $"base column name '{col.BaseColumnName}'", out string escapedBaseCol, out refusal))
                    {
                        return "";
                    }
                    AppendWrappedAttribute(sb, ref lineBytes, $"rs:basecolumn='{escapedBaseCol}'", "\t\t\t", bytesPerChar);
                }
                if (col.IsKeyColumn)
                {
                    AppendWrappedAttribute(sb, ref lineBytes, "rs:keycolumn='true'", "\t\t\t", bytesPerChar);
                }
            }
            sb.Append(">\r\n");

            if (!TryAppendDataTypeElement(sb, col, bytesPerChar, out refusal))
            {
                return "";
            }
            sb.Append("\t\t</s:AttributeType>\r\n");
        }

        sb.Append("\t\t<s:extends type='rs:rowbase'/>\r\n");
        sb.Append("\t</s:ElementType>\r\n");
        sb.Append("</s:Schema>\r\n");
        sb.Append("<rs:data>\r\n");

        // evidence/r-q68-ready-gate/ado-events-async-and-persist-accdb (6b6ddc9645.a1 q68-xml.xml 2400B) and
        // evidence/r-ado-1b/persist-reconnect-xml (9a8c688f98.a1 pending.xml 2395B):
        // MS-Persist XML emits Clean, Modified (<rs:update> with delta-only current <z:row>), and New (<rs:insert>)
        // rows first, followed by Deleted (<rs:delete>) rows at the end of <rs:data>.
        bool hasDeleted = false;
        foreach (PersistedRow row in data.Rows)
        {
            switch (row.State)
            {
                case ClientRowState.Clean:
                    if (!TryAppendRowElement(sb, "\t", data.Columns, row.Current, bytesPerChar, out refusal)) return "";
                    sb.Append("\r\n");
                    break;
                case ClientRowState.Modified:
                    sb.Append("\t<rs:update>\r\n\t\t<rs:original>\r\n");
                    if (!TryAppendRowElement(sb, "\t\t\t", data.Columns, row.Original, bytesPerChar, out refusal)) return "";
                    sb.Append("\r\n\t\t</rs:original>\r\n");
                    if (!TryAppendUpdatedRowElement(sb, "\t\t", data.Columns, row, bytesPerChar, out refusal)) return "";
                    sb.Append("\r\n\t</rs:update>\r\n");
                    break;
                case ClientRowState.New:
                    sb.Append("\t<rs:insert>\r\n");
                    if (!TryAppendRowElement(sb, "\t\t", data.Columns, row.Current, bytesPerChar, out refusal)) return "";
                    sb.Append("\r\n\t</rs:insert>\r\n");
                    break;
                case ClientRowState.Deleted:
                    hasDeleted = true;
                    break;
            }
        }
        if (hasDeleted)
        {
            foreach (PersistedRow row in data.Rows)
            {
                if (row.State != ClientRowState.Deleted)
                {
                    continue;
                }
                sb.Append("\t<rs:delete>\r\n");
                if (!TryAppendRowElement(sb, "\t\t", data.Columns, row.Original, bytesPerChar, out refusal)) return "";
                sb.Append("\r\n\t</rs:delete>\r\n");
            }
        }

        sb.Append("</rs:data>\r\n</xml>");
        return sb.ToString();
    }

    public static bool TryDecode(ReadOnlySpan<byte> rawBytes, out PersistedRecordsetData? data, out Failure? error)
    {
        data = null;
        error = null;
        string xmlText;
        try
        {
            if (rawBytes.Length >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE)
            {
                xmlText = Encoding.Unicode.GetString(rawBytes[2..]);
            }
            else if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            {
                xmlText = Encoding.UTF8.GetString(rawBytes[3..]);
            }
            else
            {
                xmlText = Encoding.UTF8.GetString(rawBytes);
            }
        }
        catch
        {
            error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidXmlMessage);
            return false;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(PreserveRawNewlinesInXmlAttributes(xmlText), LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidXmlMessage);
            return false;
        }

        XElement? root = doc.Root;
        if (root is null || !string.Equals(root.Name.LocalName, "xml", StringComparison.Ordinal))
        {
            error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidXmlMessage);
            return false;
        }

        XNamespace sNs = NsSchema;
        XNamespace dtNs = NsDataType;
        XNamespace rsNs = NsRowset;
        XNamespace zNs = NsRow;

        XElement? schemaEl = root.Element(sNs + "Schema");
        XElement? elemTypeEl = schemaEl?.Element(sNs + "ElementType");
        XElement? dataEl = root.Element(rsNs + "data");
        if (schemaEl is null || elemTypeEl is null || dataEl is null)
        {
            // r-ado-1b/persist-malformed-files #60 ("<xml/>"), #78 ("<xml xmlns:s=... xmlns:z=...></xml>"):
            // missing Schema/ElementType/rs:data fails with InvalidXmlMessage.
            error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidXmlMessage);
            return false;
        }

        bool isUpdatable = string.Equals((string?)elemTypeEl.Attribute(rsNs + "updatable"), "true", StringComparison.OrdinalIgnoreCase);
        string? baseTableName = null;
        var columns = new List<PersistedColumn>();
        foreach (XElement attrEl in elemTypeEl.Elements(sNs + "AttributeType"))
        {
            string? colName = (string?)attrEl.Attribute("name");
            XElement? dtEl = attrEl.Element(sNs + "datatype");
            if (string.IsNullOrEmpty(colName) || dtEl is null)
            {
                error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidXmlMessage);
                return false;
            }
            if (!TryParseXmlColumn(attrEl, dtEl, colName, dtNs, rsNs, out PersistedColumn? col, out Failure? colRefusal))
            {
                error = colRefusal ?? AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidXmlMessage);
                return false;
            }
            columns.Add(col!);
            if (!string.IsNullOrEmpty(col!.BaseTableName))
            {
                baseTableName ??= col.BaseTableName;
                isUpdatable = true;
            }
        }

        if (columns.Count == 0)
        {
            error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidXmlMessage);
            return false;
        }

        var rows = new List<PersistedRow>();
        long stagingOrder = 0;
        try
        {
            foreach (XElement child in dataEl.Elements())
            {
                if (child.Name == zNs + "row")
                {
                    OwnedVariant[] vals = ParseXmlRowElement(child, columns);
                    rows.Add(new PersistedRow(ClientRowState.Clean, vals, AdoAdtgCodec.CloneVariants(vals), new bool[columns.Count], 0));
                }
                else if (child.Name == rsNs + "update")
                {
                    XElement? origEl = child.Element(rsNs + "original")?.Element(zNs + "row");
                    XElement? curEl = child.Element(zNs + "row");
                    if (origEl is null || curEl is null)
                    {
                        goto InvalidXml;
                    }
                    OwnedVariant[] origVals = ParseXmlRowElement(origEl, columns);
                    OwnedVariant[] curVals;
                    try
                    {
                        curVals = ParseXmlUpdatedRowElement(curEl, origVals, columns, rsNs);
                    }
                    catch
                    {
                        AdoAdtgCodec.DisposeVariants(origVals);
                        throw;
                    }
                    bool[] modified = new bool[columns.Count];
                    for (int i = 0; i < columns.Count; i++)
                    {
                        modified[i] = !ArePersistedValuesEqual(origVals[i], curVals[i]);
                    }
                    isUpdatable = true;
                    rows.Add(new PersistedRow(ClientRowState.Modified, curVals, origVals, modified, ++stagingOrder));
                }
                else if (child.Name == rsNs + "insert")
                {
                    int insertCount = 0;
                    foreach (XElement insChild in child.Elements())
                    {
                        if (insChild.Name != zNs + "row")
                        {
                            goto InvalidXml;
                        }
                        OwnedVariant[] vals = ParseXmlRowElement(insChild, columns);
                        isUpdatable = true;
                        rows.Add(new PersistedRow(ClientRowState.New, vals, AdoAdtgCodec.CreateNullVariants(columns.Count), new bool[columns.Count], ++stagingOrder));
                        insertCount++;
                    }
                    if (insertCount == 0)
                    {
                        goto InvalidXml;
                    }
                }
                else if (child.Name == rsNs + "delete")
                {
                    int deleteCount = 0;
                    foreach (XElement delChild in child.Elements())
                    {
                        if (delChild.Name != zNs + "row")
                        {
                            goto InvalidXml;
                        }
                        OwnedVariant[] origVals = ParseXmlRowElement(delChild, columns);
                        isUpdatable = true;
                        rows.Add(new PersistedRow(ClientRowState.Deleted, AdoAdtgCodec.CloneVariants(origVals), origVals, new bool[columns.Count], ++stagingOrder));
                        deleteCount++;
                    }
                    if (deleteCount == 0)
                    {
                        goto InvalidXml;
                    }
                }
                else
                {
                    goto InvalidXml;
                }
            }

            data = new PersistedRecordsetData([.. columns], rows, baseTableName, isUpdatable);
            return true;
        }
        catch
        {
            goto InvalidXml;
        }

    InvalidXml:
        foreach (PersistedRow r in rows)
        {
            r.Dispose();
        }
        error = AdoObject.PersistenceFailure(AdoObject.HResultFail, AdoPersistence.InvalidXmlMessage);
        return false;
    }

    private static void AppendWrappedAttribute(StringBuilder sb, ref int lineBytes, string attribute, string wrapIndent, int bytesPerChar)
    {
        if (lineBytes > XmlAttributeWrapBytes)
        {
            sb.Append("\r\n").Append(wrapIndent).Append(' ').Append(attribute);
            lineBytes = (wrapIndent.Length + 1 + attribute.Length) * bytesPerChar;
        }
        else
        {
            sb.Append(' ').Append(attribute);
            lineBytes += (1 + attribute.Length) * bytesPerChar;
        }
    }

    private static bool TryAppendDataTypeElement(StringBuilder sb, PersistedColumn col, int bytesPerChar, out Failure? refusal)
    {
        refusal = null;
        string prefix;
        string? attr1 = null;
        string? attr2 = null;
        string? attr3 = null;
        string? attr4 = null;
        bool fixedLength = true;
        switch (col.AdoType)
        {
            case 3: // adInteger
                prefix = "\t\t\t<s:datatype dt:type='int'";
                attr1 = "dt:maxLength='4'";
                attr2 = "rs:precision='10'";
                break;
            case 2: // adSmallInt
                prefix = "\t\t\t<s:datatype dt:type='i2'";
                attr1 = "dt:maxLength='2'";
                attr2 = "rs:precision='5'";
                break;
            case 17: // adUnsignedTinyInt
                prefix = "\t\t\t<s:datatype dt:type='ui1'";
                attr1 = "dt:maxLength='1'";
                attr2 = "rs:precision='3'";
                break;
            case 4: // adSingle
                prefix = "\t\t\t<s:datatype dt:type='r4'";
                attr1 = "dt:maxLength='4'";
                attr2 = "rs:precision='7'";
                break;
            case 5: // adDouble
                prefix = "\t\t\t<s:datatype dt:type='float'";
                attr1 = "dt:maxLength='8'";
                attr2 = "rs:precision='15'";
                break;
            case 6: // adCurrency
                prefix = "\t\t\t<s:datatype dt:type='number'";
                attr1 = "rs:dbtype='currency'";
                attr2 = "dt:maxLength='8'";
                attr3 = "rs:precision='19'";
                break;
            case 7: // adDate
                prefix = "\t\t\t<s:datatype dt:type='dateTime'";
                attr1 = "rs:dbtype='variantdate'";
                attr2 = "dt:maxLength='16'";
                break;
            case 11: // adBoolean
                prefix = "\t\t\t<s:datatype dt:type='boolean'";
                attr1 = "dt:maxLength='2'";
                break;
            case 72: // adGUID
                prefix = "\t\t\t<s:datatype dt:type='uuid'";
                attr1 = "dt:maxLength='16'";
                break;
            case 131: // adNumeric
                prefix = "\t\t\t<s:datatype dt:type='number'";
                attr1 = "rs:dbtype='numeric'";
                attr2 = "dt:maxLength='19'";
                attr3 = $"rs:scale='{col.NumericScale}'";
                attr4 = $"rs:precision='{col.Precision}'";
                break;
            case 202: // adVarWChar
                sb.Append("\t\t\t<s:datatype dt:type='string' dt:maxLength='").Append(col.DefinedSize).Append("'/>\r\n");
                return true;
            case 203: // adLongVarWChar
                prefix = "\t\t\t<s:datatype dt:type='string'";
                attr1 = $"dt:maxLength='{col.DefinedSize}'";
                attr2 = "rs:long='true'";
                fixedLength = false;
                break;
            case 204: // adVarBinary
                sb.Append("\t\t\t<s:datatype dt:type='bin.hex' dt:maxLength='").Append(col.DefinedSize).Append("'/>\r\n");
                return true;
            case 205: // adLongVarBinary
                prefix = "\t\t\t<s:datatype dt:type='bin.hex'";
                attr1 = $"dt:maxLength='{col.DefinedSize}'";
                attr2 = "rs:long='true'";
                fixedLength = false;
                break;
            default:
                refusal = Failure.NotModelled("NotModelled.AdoPersistXmlType", $"XML persistence for ADO field type {col.AdoType} ('{col.Name}') is not recorded");
                return false;
        }

        int lineBytes = prefix.Length * bytesPerChar;
        sb.Append(prefix);
        if (attr1 is not null)
        {
            AppendWrappedAttribute(sb, ref lineBytes, attr1, "\t\t\t", bytesPerChar);
        }
        if (attr2 is not null)
        {
            AppendWrappedAttribute(sb, ref lineBytes, attr2, "\t\t\t", bytesPerChar);
        }
        if (attr3 is not null)
        {
            AppendWrappedAttribute(sb, ref lineBytes, attr3, "\t\t\t", bytesPerChar);
        }
        if (attr4 is not null)
        {
            AppendWrappedAttribute(sb, ref lineBytes, attr4, "\t\t\t", bytesPerChar);
        }
        if (fixedLength)
        {
            AppendWrappedAttribute(sb, ref lineBytes, "rs:fixedlength='true'", "\t\t\t", bytesPerChar);
        }
        sb.Append("/>\r\n");
        return true;
    }

    private static bool TryAppendRowElement(StringBuilder sb, string rowIndent, PersistedColumn[] columns, OwnedVariant[] values, int bytesPerChar, out Failure? refusal)
    {
        refusal = null;
        string wrapIndent = rowIndent + "\t";
        sb.Append(rowIndent).Append("<z:row");
        int lineBytes = (rowIndent.Length + 6) * bytesPerChar;
        for (int i = 0; i < columns.Length; i++)
        {
            OwnedVariant val = values[i];
            if (val.Type is VarType.Null or VarType.Empty)
            {
                continue;
            }
            if (columns[i].AdoType is 204 or 205)
            {
                if (!TryAppendWrappedBinaryAttribute(sb, ref lineBytes, columns[i], val, wrapIndent, bytesPerChar, out refusal))
                {
                    return false;
                }
                continue;
            }
            if (!TryFormatXmlValue(columns[i], val, out string? formatted, out refusal))
            {
                return false;
            }
            if (!TryEscapeAttr(formatted!, $"column '{columns[i].Name}'", out string attrVal, out refusal))
            {
                return false;
            }
            AppendWrappedAttribute(sb, ref lineBytes, $"{columns[i].Name}='{attrVal}'", wrapIndent, bytesPerChar);
        }
        sb.Append("/>");
        return true;
    }

    private static bool TryAppendUpdatedRowElement(StringBuilder sb, string rowIndent, PersistedColumn[] columns, PersistedRow row, int bytesPerChar, out Failure? refusal)
    {
        refusal = null;
        string wrapIndent = rowIndent + "\t";
        sb.Append(rowIndent).Append("<z:row");
        int lineBytes = (rowIndent.Length + 6) * bytesPerChar;
        List<string>? forceNullCols = null;
        for (int i = 0; i < columns.Length; i++)
        {
            bool changed = (i < row.ModifiedColumns.Length && row.ModifiedColumns[i])
                || !ArePersistedValuesEqual(row.Original[i], row.Current[i]);
            if (!changed)
            {
                continue;
            }
            OwnedVariant val = row.Current[i];
            if (val.Type is VarType.Null or VarType.Empty)
            {
                if (row.Original[i].Type is not (VarType.Null or VarType.Empty))
                {
                    // evidence/r-ado-stream-record-adox/ado-record-and-mspersist-edges-accdb (0aa3112f59.a1 output_upd-null.xml):
                    // updating non-null column(s) to Null emits rs:forcenull='ColA ColB'.
                    forceNullCols ??= [];
                    forceNullCols.Add(columns[i].Name);
                }
                continue;
            }
            if (columns[i].AdoType is 204 or 205)
            {
                if (!TryAppendWrappedBinaryAttribute(sb, ref lineBytes, columns[i], val, wrapIndent, bytesPerChar, out refusal))
                {
                    return false;
                }
                continue;
            }
            if (!TryFormatXmlValue(columns[i], val, out string? formatted, out refusal))
            {
                return false;
            }
            if (!TryEscapeAttr(formatted!, $"column '{columns[i].Name}'", out string attrVal, out refusal))
            {
                return false;
            }
            AppendWrappedAttribute(sb, ref lineBytes, $"{columns[i].Name}='{attrVal}'", wrapIndent, bytesPerChar);
        }
        if (forceNullCols is { Count: > 0 })
        {
            string joined = string.Join(' ', forceNullCols);
            if (!TryEscapeAttr(joined, "rs:forcenull", out string escapedNulls, out refusal))
            {
                return false;
            }
            AppendWrappedAttribute(sb, ref lineBytes, $"rs:forcenull='{escapedNulls}'", wrapIndent, bytesPerChar);
        }
        sb.Append("/>");
        return true;
    }

    private static bool TryFormatXmlValue(PersistedColumn col, OwnedVariant val, out string? formatted, out Failure? refusal)
    {
        refusal = null;
        formatted = null;
        switch (col.AdoType)
        {
            case 3:
                formatted = ((int)val.Pointer->Int64).ToString(CultureInfo.InvariantCulture);
                return true;
            case 2:
                formatted = ((short)val.Pointer->Int64).ToString(CultureInfo.InvariantCulture);
                return true;
            case 17:
                formatted = ((byte)val.Pointer->Int64).ToString(CultureInfo.InvariantCulture);
                return true;
            case 11:
                formatted = (short)val.Pointer->Int64 != 0 ? "True" : "False";
                return true;
            case 4:
                formatted = BitConverter.Int32BitsToSingle((int)val.Pointer->Int64).ToString("R", CultureInfo.InvariantCulture);
                return true;
            case 5:
                formatted = val.Pointer->Double.ToString("R", CultureInfo.InvariantCulture);
                return true;
            case 6:
                formatted = (val.Pointer->Int64 / 10000m).ToString(CultureInfo.InvariantCulture);
                return true;
            case 7:
                {
                    double oa = val.Pointer->Double;
                    if (!double.IsFinite(oa) || oa <= -657435.0 || oa >= 2958466.0)
                    {
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoPersistXmlOutOfRangeDate",
                            $"XML persistence for out-of-range OLE Automation Date {oa} on column '{col.Name}' is not recorded");
                        return false;
                    }
                    DateTime dt;
                    try
                    {
                        dt = DateTime.FromOADate(oa);
                    }
                    catch (ArgumentException)
                    {
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoPersistXmlOutOfRangeDate",
                            $"XML persistence for out-of-range OLE Automation Date {oa} on column '{col.Name}' is not recorded");
                        return false;
                    }
                    formatted = dt.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
                    return true;
                }
            case 72:
                formatted = val.Pointer->Pointer != 0 ? Bstrs.Chars(val.Pointer->Pointer).ToString() : "";
                return true;
            case 131:
                formatted = AdoAdtgCodec.ReadDecimalValue(val).ToDecimal().ToString(CultureInfo.InvariantCulture);
                return true;
            case 202:
            case 203:
                formatted = val.Pointer->Pointer != 0 ? Bstrs.Chars(val.Pointer->Pointer).ToString() : "";
                return true;
            default:
                refusal = Failure.NotModelled("NotModelled.AdoPersistXmlValue", $"XML value encoding for ADO type {col.AdoType} ('{col.Name}') is not recorded");
                return false;
        }
    }

    private static bool TryParseXmlColumn(
        XElement attrEl,
        XElement dtEl,
        string name,
        XNamespace dtNs,
        XNamespace rsNs,
        out PersistedColumn? col,
        out Failure? refusal)
    {
        col = null;
        refusal = null;
        string? dtType = (string?)dtEl.Attribute(dtNs + "type");
        string? dbType = (string?)dtEl.Attribute(rsNs + "dbtype");
        bool isLong = string.Equals((string?)dtEl.Attribute(rsNs + "long"), "true", StringComparison.OrdinalIgnoreCase);
        bool fixedLen = string.Equals((string?)dtEl.Attribute(rsNs + "fixedlength"), "true", StringComparison.OrdinalIgnoreCase);
        bool nullable = string.Equals((string?)attrEl.Attribute(rsNs + "nullable"), "true", StringComparison.OrdinalIgnoreCase);
        bool mayDefer = string.Equals((string?)attrEl.Attribute(rsNs + "maydefer"), "true", StringComparison.OrdinalIgnoreCase);
        bool writeUnknown = string.Equals((string?)attrEl.Attribute(rsNs + "writeunknown"), "true", StringComparison.OrdinalIgnoreCase);

        int maxLength = int.TryParse((string?)dtEl.Attribute(dtNs + "maxLength"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ml) ? ml : 0;
        byte precision = byte.TryParse((string?)dtEl.Attribute(rsNs + "precision"), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte pr) ? pr : (byte)255;
        byte scale = byte.TryParse((string?)dtEl.Attribute(rsNs + "scale"), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte sc) ? sc : (byte)255;

        int adoType;
        int definedSize;
        switch (dtType)
        {
            case "int":
                adoType = 3; definedSize = 4; break;
            case "i2":
                adoType = 2; definedSize = 2; break;
            case "i8":
                refusal = Failure.NotModelled("NotModelled.AdoPersistXmlType", $"XML persistence for ADO field type 20 ('{name}') is not recorded");
                return false;
            case "ui1":
                adoType = 17; definedSize = 1; break;
            case "r4":
                adoType = 4; definedSize = 4; break;
            case "float":
                adoType = 5; definedSize = 8; break;
            case "boolean":
                adoType = 11; definedSize = 2; break;
            case "uuid":
                adoType = 72; definedSize = 16; break;
            case "dateTime":
                adoType = 7; definedSize = 8; break;
            case "number":
                if (string.Equals(dbType, "currency", StringComparison.OrdinalIgnoreCase))
                {
                    adoType = 6; definedSize = 8;
                }
                else
                {
                    adoType = 131; definedSize = 19;
                }
                break;
            case "string":
                adoType = isLong ? 203 : 202; definedSize = maxLength; break;
            case "bin.hex":
                adoType = isLong ? 205 : 204; definedSize = maxLength; break;
            default:
                return false;
        }

        int attrs = 64; // adFldMayBeNull
        if (mayDefer) attrs |= 2;
        if (writeUnknown) attrs |= 8;
        if (fixedLen) attrs |= 16;
        if (nullable) attrs |= 32;
        if (isLong) attrs |= 128;

        string? baseTable = (string?)attrEl.Attribute(rsNs + "basetable");
        string? baseColumn = (string?)attrEl.Attribute(rsNs + "basecolumn");
        bool isKey = string.Equals((string?)attrEl.Attribute(rsNs + "keycolumn"), "true", StringComparison.OrdinalIgnoreCase);

        col = new PersistedColumn(name, adoType, definedSize, precision, scale, attrs, baseTable, baseColumn, isKey);
        return true;
    }

    private static OwnedVariant[] ParseXmlRowElement(XElement rowEl, List<PersistedColumn> columns)
    {
        var vals = new OwnedVariant[columns.Count];
        int filled = 0;
        try
        {
            for (int i = 0; i < columns.Count; i++)
            {
                PersistedColumn col = columns[i];
                XAttribute? attr = rowEl.Attribute(col.Name);
                if (attr is null)
                {
                    vals[i] = OwnedVariant.Null();
                    filled = i + 1;
                    continue;
                }
                vals[i] = ParseXmlValue(col, attr.Value);
                filled = i + 1;
            }
            return vals;
        }
        catch
        {
            for (int i = 0; i < filled; i++)
            {
                vals[i].Dispose();
            }
            throw;
        }
    }

    private static OwnedVariant[] ParseXmlUpdatedRowElement(XElement curEl, OwnedVariant[] origVals, List<PersistedColumn> columns, XNamespace rsNs)
    {
        OwnedVariant[] curVals = AdoAdtgCodec.CloneVariants(origVals);
        try
        {
            HashSet<string>? forceNullSet = null;
            if ((string?)curEl.Attribute(rsNs + "forcenull") is { Length: > 0 } forceNullText)
            {
                forceNullSet = new HashSet<string>(
                    forceNullText.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                    StringComparer.OrdinalIgnoreCase);
            }
            for (int i = 0; i < columns.Count; i++)
            {
                PersistedColumn col = columns[i];
                if (forceNullSet is not null && forceNullSet.Contains(col.Name))
                {
                    curVals[i].Dispose();
                    curVals[i] = OwnedVariant.Null();
                    continue;
                }
                XAttribute? attr = curEl.Attribute(col.Name);
                if (attr is null)
                {
                    continue;
                }
                OwnedVariant parsed = ParseXmlValue(col, attr.Value);
                curVals[i].Dispose();
                curVals[i] = parsed;
            }
            return curVals;
        }
        catch
        {
            AdoAdtgCodec.DisposeVariants(curVals);
            throw;
        }
    }

    private static OwnedVariant ParseXmlValue(PersistedColumn col, string text) => col.AdoType switch
    {
        3 => OwnedVariant.FromInt32(int.Parse(text, CultureInfo.InvariantCulture)),
        2 => OwnedVariant.FromInt16(short.Parse(text, CultureInfo.InvariantCulture)),
        17 => OwnedVariant.FromByte(byte.Parse(text, CultureInfo.InvariantCulture)),
        11 => ParseXmlBoolean(text),
        4 => OwnedVariant.FromSingle(float.Parse(text, CultureInfo.InvariantCulture)),
        5 => OwnedVariant.FromDouble(double.Parse(text, CultureInfo.InvariantCulture)),
        6 => OwnedVariant.FromCurrency(checked((long)(decimal.Parse(text, CultureInfo.InvariantCulture) * 10000m))),
        7 => OwnedVariant.FromDate(DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToOADate()),
        72 => OwnedVariant.FromText(Guid.Parse(text).ToString("B").ToUpperInvariant()),
        131 => OwnedVariant.FromDecimal(DecimalValue.FromDecimal(decimal.Parse(text, CultureInfo.InvariantCulture))),
        202 or 203 => OwnedVariant.FromText(text),
        204 or 205 => ParseHexBytes(text),
        _ => throw new FormatException($"Unsupported XML ADO type {col.AdoType}"),
    };

    private static OwnedVariant ParseXmlBoolean(string text)
    {
        if (string.Equals(text, "True", StringComparison.OrdinalIgnoreCase) || text == "1")
        {
            return OwnedVariant.FromBoolean(true);
        }
        if (string.Equals(text, "False", StringComparison.OrdinalIgnoreCase) || text == "0")
        {
            return OwnedVariant.FromBoolean(false);
        }
        throw new FormatException($"Invalid XML boolean value '{text}'");
    }

    private static OwnedVariant ParseHexBytes(string hex)
    {
        if (hex.IndexOfAny([' ', '\t', '\r', '\n']) >= 0)
        {
            var sb = new StringBuilder(hex.Length);
            foreach (char c in hex)
            {
                if (c is not (' ' or '\t' or '\r' or '\n'))
                {
                    sb.Append(c);
                }
            }
            hex = sb.ToString();
        }
        byte[] bytes = hex.Length == 0 ? [] : Convert.FromHexString(hex);
        nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        if (bytes.Length > 0)
        {
            bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
        }
        return OwnedVariant.TakeArray(psa, VarType.UI1);
    }

    private static bool ArePersistedValuesEqual(OwnedVariant a, OwnedVariant b)
    {
        if (a.Type != b.Type)
        {
            return false;
        }
        return a.Type switch
        {
            VarType.Null or VarType.Empty => true,
            VarType.Bool or VarType.I2 or VarType.UI2 => (short)a.Pointer->Int64 == (short)b.Pointer->Int64,
            VarType.I1 or VarType.UI1 => (byte)a.Pointer->Int64 == (byte)b.Pointer->Int64,
            VarType.I4 or VarType.UI4 or VarType.Error or VarType.R4 => (int)a.Pointer->Int64 == (int)b.Pointer->Int64,
            VarType.I8 or VarType.UI8 or VarType.Currency => a.Pointer->Int64 == b.Pointer->Int64,
            VarType.Bstr => (a.Pointer->Pointer != 0 ? Bstrs.Chars(a.Pointer->Pointer) : ReadOnlySpan<char>.Empty)
                .SequenceEqual(b.Pointer->Pointer != 0 ? Bstrs.Chars(b.Pointer->Pointer) : ReadOnlySpan<char>.Empty),
            VarType.Decimal => AdoAdtgCodec.ReadDecimalValue(a) == AdoAdtgCodec.ReadDecimalValue(b),
            VarType.R8 or VarType.Date => BitConverter.DoubleToInt64Bits(a.Pointer->Double) == BitConverter.DoubleToInt64Bits(b.Pointer->Double),
            VarType.Array | VarType.UI1 => BytesEqual(a.Pointer->Pointer, b.Pointer->Pointer),
            _ => a.Pointer->Int64 == b.Pointer->Int64,
        };
    }

    private static bool BytesEqual(nint pa, nint pb)
    {
        if (pa == 0 || pb == 0)
        {
            nint nonNull = pa != 0 ? pa : pb;
            if (nonNull == 0)
            {
                return true;
            }
            (int Lower, int Count)[] singleShape = SafeArrays.Shape(nonNull);
            return singleShape.Length == 1 && singleShape[0].Count == 0;
        }
        (int Lower, int Count)[] shapeA = SafeArrays.Shape(pa);
        (int Lower, int Count)[] shapeB = SafeArrays.Shape(pb);
        if (shapeA.Length != 1 || shapeB.Length != 1 || shapeA[0].Count != shapeB[0].Count)
        {
            return false;
        }
        int len = shapeA[0].Count;
        if (len == 0)
        {
            return true;
        }
        return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(pa, shapeA[0].Lower), len)
            .SequenceEqual(new ReadOnlySpan<byte>(SafeArrays.ElementPointer(pb, shapeB[0].Lower), len));
    }

    /// <summary>
    /// Escape single-quoted XML attribute values matching MS-Persist lowercase hex character references
    /// (<c>&amp;#x26;</c>, <c>&amp;#x3c;</c>, <c>&amp;#x3e;</c>, <c>&amp;#x27;</c>, <c>&amp;#x22;</c>) and literal
    /// <c>\r\n</c> newlines (<c>evidence/r-ado-1b/persist-stream-roundtrip</c> row 6 <c>it&amp;#x27;s</c>;
    /// <c>evidence/r-q95-ready-gate/ado-persist-typed-and-stream-roundtrip-kept-bytes-accdb</c> <c>typed.xml</c> row 1
    /// <c>Txt='hi &amp;#x26; &amp;#x3c;x&amp;#x3e; &amp;#x22;q&amp;#x22;'</c> and <c>Mem='memo line1\r\nline2'</c>),
    /// refusing XML 1.0 illegal control characters and unpaired surrogates so <c>Save</c> never emits XML that fails
    /// <c>XDocument.Parse</c> on reload (BUG-CRB-020).
    /// </summary>
    private static bool TryEscapeAttr(string value, string contextLabel, out string escaped, out Failure? refusal)
    {
        refusal = null;
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '&': sb.Append("&#x26;"); break;
                case '<': sb.Append("&#x3c;"); break;
                case '>': sb.Append("&#x3e;"); break;
                case '\'': sb.Append("&#x27;"); break;
                case '"': sb.Append("&#x22;"); break;
                case '\r': sb.Append('\r'); break;
                case '\n': sb.Append('\n'); break;
                case '\t': sb.Append("&#x9;"); break;
                default:
                    if (char.IsHighSurrogate(c))
                    {
                        if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                        {
                            sb.Append(c);
                            sb.Append(value[++i]);
                            break;
                        }
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoPersistXmlControlChar",
                            $"XML persistence for unpaired UTF-16 high surrogate U+{(int)c:X4} in {contextLabel} is not recorded");
                        escaped = "";
                        return false;
                    }
                    if (!XmlConvert.IsXmlChar(c))
                    {
                        refusal = Failure.NotModelled(
                            "NotModelled.AdoPersistXmlControlChar",
                            $"XML persistence for XML 1.0 illegal character U+{(int)c:X4} in {contextLabel} is not recorded");
                        escaped = "";
                        return false;
                    }
                    sb.Append(c);
                    break;
            }
        }
        escaped = sb.ToString();
        return true;
    }

    private static string PreserveRawNewlinesInXmlAttributes(string xml)
    {
        if (xml.IndexOfAny(['\r', '\n']) < 0)
        {
            return xml;
        }
        StringBuilder? sb = null;
        int copyStart = 0;
        bool inTag = false;
        char quote = '\0';
        for (int i = 0; i < xml.Length; i++)
        {
            char c = xml[i];
            if (!inTag)
            {
                if (c == '<')
                {
                    if (i + 3 < xml.Length && xml[i + 1] == '!' && xml[i + 2] == '-' && xml[i + 3] == '-')
                    {
                        int end = xml.IndexOf("-->", i + 4, StringComparison.Ordinal);
                        i = end >= 0 ? end + 2 : xml.Length - 1;
                    }
                    else if (i + 8 < xml.Length && xml.AsSpan(i, 9).SequenceEqual("<![CDATA["))
                    {
                        int end = xml.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                        i = end >= 0 ? end + 2 : xml.Length - 1;
                    }
                    else
                    {
                        inTag = true;
                    }
                }
            }
            else if (quote == '\0')
            {
                if (c is '\'' or '"')
                {
                    quote = c;
                }
                else if (c == '>')
                {
                    inTag = false;
                }
            }
            else if (c == quote)
            {
                quote = '\0';
            }
            else if (c is '\r' or '\n')
            {
                sb ??= new StringBuilder(xml.Length + 32);
                sb.Append(xml, copyStart, i - copyStart);
                sb.Append(c == '\r' ? "&#xD;" : "&#xA;");
                copyStart = i + 1;
            }
        }
        if (sb is null)
        {
            return xml;
        }
        sb.Append(xml, copyStart, xml.Length - copyStart);
        return sb.ToString();
    }

    // evidence/r-q95-ready-gate/ado-persist-typed-and-stream-roundtrip-kept-bytes-accdb (f28fc2820e.a1 typed.xml,
    // typed-batch.xml, typed-batch-pending.xml: Bin='\r\n\t\t0102030405060708') and
    // evidence/r-q98-ready-gate/ado-persist-xml-longvarbinary-and-numeric-kept-bytes-accdb (8738dd3642.a1 q98-t.xml
    // 4117B sha256 5e44fe03bd737ca2e8da913716dd0d102f455f78ce68722a75f5d156ffac53db: B='000102ff\r\n\t\t00'):
    // MS-Persist wraps bin.hex attributes in 1-byte (2-hex-char) increments against the same 107-byte line limit,
    // emitting \r\n + wrapIndent before the next byte whenever lineBytes > 107.
    private static bool TryAppendWrappedBinaryAttribute(
        StringBuilder sb,
        ref int lineBytes,
        PersistedColumn col,
        OwnedVariant val,
        string wrapIndent,
        int bytesPerChar,
        out Failure? refusal)
    {
        refusal = null;
        nint psa = val.Pointer->Pointer;
        ReadOnlySpan<byte> raw = ReadOnlySpan<byte>.Empty;
        if (psa != 0)
        {
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            if (shape.Length != 1)
            {
                refusal = Failure.NotModelled(
                    "NotModelled.AdoPersistXmlBinaryRank",
                    $"XML persistence for multi-dimensional binary array on column '{col.Name}' is not recorded");
                return false;
            }
            int len = shape[0].Count;
            if (len > 0)
            {
                raw = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, shape[0].Lower), len);
            }
        }
        if (lineBytes > XmlAttributeWrapBytes)
        {
            sb.Append("\r\n").Append(wrapIndent);
            lineBytes = wrapIndent.Length * bytesPerChar;
        }
        sb.Append(' ').Append(col.Name).Append("='");
        lineBytes += (1 + col.Name.Length + 2) * bytesPerChar;
        const string Hex = "0123456789abcdef";
        for (int bi = 0; bi < raw.Length; bi++)
        {
            if (lineBytes > XmlAttributeWrapBytes)
            {
                sb.Append("\r\n").Append(wrapIndent);
                lineBytes = wrapIndent.Length * bytesPerChar;
            }
            byte b = raw[bi];
            sb.Append(Hex[b >> 4]).Append(Hex[b & 0xF]);
            lineBytes += 2 * bytesPerChar;
        }
        sb.Append('\'');
        lineBytes += bytesPerChar;
        return true;
    }
}
