using System.Buffers.Binary;
using System.Text;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Runtime.InteropServices;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 123 Track 1 regression tests for:
/// <list type="bullet">
///   <item>Bundle 1 (<c>BUG-CRB-091</c>, <c>W-09/events-persistence-inventory</c>, <c>W-09/edit-client-batch</c>,
///     <c>R-ADO-1 ADO-PERSIST/ADO-BATCH</c>, <c>R-COMPLEX-1</c>): persisted ADTG/XML <c>New</c> rows preserving
///     explicit <c>Null</c> over table <c>DefaultValue</c>s while retaining AutoNumber generation; honest
///     <c>NotModelled.AdoPersistAdtgType</c> / <c>NotModelled.AdoPersistXmlType</c> refusals for unrecorded
///     <c>adBigInt (20)</c>; ADTG odd UTF-16 byte-length validation in value and column-descriptor payloads;
///     O(1) <see cref="ClientRowBuffer"/> purge teardown with immediate native variant disposal; and
///     <see cref="ComSqlDatabase.IsSystemTable"/> uniformity for <c>MSysComplexTypeVH_*</c>.</item>
///   <item>Bundle 2 (<c>BUG-CRB-095</c>, <c>W-09</c>, <c>R-ADO-1</c>, <c>R-ERR-1 ERR-BIND</c>):
///     <see cref="MemoryRowSource"/> <c>adAsyncFetchNonBlocking (64)</c> full-row completion on seek/count-bounded
///     operations while preserving initial <c>State=9</c> and partial <c>RecordCount</c>; 64-bit arithmetic in
///     <c>Recordset.Move</c> and <c>Recordset.Find</c>; <c>ParametersObject</c> async concurrency guard
///     (<c>0x800A0E7F</c> / <c>0x800A0E81</c>); and <see cref="AdoBulk"/> 1-level <c>VT_BYREF</c> dereferencing
///     on <c>GetString</c> and <c>GetRows</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave123AdoPersistAsyncOverflowByRefTests : ComManagedTestBase
{
    private static CallResult CallWithRawCell(DispatchObject target, string member, InvokeKind kind, params nint[] cells)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        var argPtrs = new nint[decl.Parameters.Count];
        for (int i = 0; i < cells.Length && i < argPtrs.Length; i++)
        {
            argPtrs[i] = cells[i];
        }
        return target.Run(decl, argPtrs);
    }

    private string CreateDefaultValueTableDb(string fileName)
    {
        string dbPath = TempPath(fileName);
        DatabaseObject db = CreateDaoDatabase(dbPath, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE TDef (ID COUNTER CONSTRAINT PK_TDef PRIMARY KEY, Tag TEXT(40), Score LONG, Status TEXT(20) NOT NULL, Flag YESNO, Remarks TEXT(40))", 128));
            DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            DispatchObject td = Item(tds, "TDef");
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));
            Ok(Put(Item(flds, "Tag"), "DefaultValue", "'def-tag'"));
            Ok(Put(Item(flds, "Score"), "DefaultValue", "99"));
            Ok(Put(Item(flds, "Status"), "DefaultValue", "'open'"));
            Ok(Put(Item(flds, "Flag"), "DefaultValue", "True"));
            Ok(Method(db, "Execute", "INSERT INTO TDef (Tag, Score, Status, Flag, Remarks) VALUES ('seed', 10, 'seed-st', False, 'initial')", 128));
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
        return dbPath;
    }

    private string CreateNumberedRowsDb(string fileName, int rowCount)
    {
        string dbPath = TempPath(fileName);
        DatabaseObject db = CreateDaoDatabase(dbPath, DbVersion120);
        try
        {
            Ok(Method(db, "Execute", "CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY, Label TEXT(40))", 128));
            for (int i = 1; i <= rowCount; i++)
            {
                string labelSql = i == 2 ? "NULL" : $"'row-{i}'";
                Ok(Method(db, "Execute", $"INSERT INTO Items (ID, Label) VALUES ({i}, {labelSql})", 128));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
        return dbPath;
    }

    // -------------------------------------------------------------------------
    // Bundle 1.1 (BUG-CRB-091): Persisted ADTG & XML New rows preserve explicit Null over nullable DefaultValues
    // (interim policy pending an ACE/MSPersist DefaultValue discriminator probe; preserves AutoNumber, Required+DefaultValue, and YesNo DefaultValue).
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0)] // adPersistADTG
    [InlineData(1)] // adPersistXML
    public void BugCrb091_Persisted_New_rows_preserve_Null_over_table_DefaultValues_while_generating_AutoNumber(int persistFormat)
    {
        string ext = persistFormat == 0 ? "adtg" : "xml";
        string dbPath = CreateDefaultValueTableDb($"w123_persist_null_{ext}.accdb");
        string savePath = TempPath($"w123_persist_null.{ext}");
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            // Stage two pending New rows: one with Null Tag (nullable DefaultValue='def-tag'), one with Null Score (nullable DefaultValue=99),
            // leaving AutoNumber ID, Required+DefaultValue Status ('open'), and non-nullable YesNo Flag (True) untouched.
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "SELECT ID, Tag, Score, Status, Flag, Remarks FROM TDef ORDER BY ID", cn, 3, 4, 1));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject fTag = Item(flds, "Tag");
            DispatchObject fScore = Item(flds, "Score");
            DispatchObject fNote = Item(flds, "Remarks");

            Ok(Method(rs, "AddNew"));
            Ok(Put(fTag, "Value", DbNull()));
            Ok(Put(fScore, "Value", 7));
            Ok(Put(fNote, "Value", "null-tag"));
            Ok(Method(rs, "Update"));

            Ok(Method(rs, "AddNew"));
            Ok(Put(fTag, "Value", "kept-tag"));
            Ok(Put(fScore, "Value", DbNull()));
            Ok(Put(fNote, "Value", "null-score"));
            Ok(Method(rs, "Update"));

            Ok(Method(rs, "Save", savePath, persistFormat));
            Ok(Method(rs, "Close"));

            // Reload disconnected, verify pending New rows, reconnect ActiveConnection, and UpdateBatch(3).
            AdoRecordsetObject r2 = CreateAdoRecordset();
            Ok(Method(r2, "Open", savePath, Missing(), 3, 4, 256));
            Assert.Equal(3, Int32Value(Ok(Get(r2, "RecordCount"))));

            Ok(PutRef(r2, "ActiveConnection", cn));
            Ok(Method(r2, "UpdateBatch", 3));
            Ok(Method(r2, "Close"));

            // Verify persisted Null values beat nullable DefaultValues while AutoNumber, Required+DefaultValue, and YesNo DefaultValue stay intact.
            AdoRecordsetObject chk = CreateAdoRecordset();
            Ok(Put(chk, "CursorLocation", 3));
            Ok(Method(chk, "Open", "SELECT ID, Tag, Score, Status, Flag, Remarks FROM TDef ORDER BY ID", cn, 3, 1, 1));
            Assert.Equal(3, Int32Value(Ok(Get(chk, "RecordCount"))));

            DispatchObject cf = Recover<DispatchObject>(Ok(Get(chk, "Fields")));
            DispatchObject cId = Item(cf, "ID");
            DispatchObject cTag = Item(cf, "Tag");
            DispatchObject cScore = Item(cf, "Score");
            DispatchObject cStatus = Item(cf, "Status");
            DispatchObject cFlag = Item(cf, "Flag");
            DispatchObject cNote = Item(cf, "Remarks");

            // Row 1: seed
            int id1 = Int32Value(Ok(Get(cId, "Value")));
            Assert.Equal("seed", TextValue(Ok(Get(cTag, "Value"))));
            Assert.Equal(10, Int32Value(Ok(Get(cScore, "Value"))));

            // Row 2: AutoNumber generated, Tag stayed NULL (not 'def-tag'), Score = 7, Required Status = 'open', YesNo Flag = True
            Ok(Method(chk, "MoveNext"));
            int id2 = Int32Value(Ok(Get(cId, "Value")));
            Assert.True(id2 > id1);
            Assert.True(IsNullValue(Ok(Get(cTag, "Value"))), "Persisted Null on nullable Tag must not be overwritten by DefaultValue 'def-tag'.");
            Assert.Equal(7, Int32Value(Ok(Get(cScore, "Value"))));
            Assert.Equal("open", TextValue(Ok(Get(cStatus, "Value"))));
            Assert.True(BoolValue(Ok(Get(cFlag, "Value"))));
            Assert.Equal("null-tag", TextValue(Ok(Get(cNote, "Value"))));

            // Row 3: AutoNumber generated, Tag = 'kept-tag', Score stayed NULL (not 99), Required Status = 'open', YesNo Flag = True
            Ok(Method(chk, "MoveNext"));
            int id3 = Int32Value(Ok(Get(cId, "Value")));
            Assert.True(id3 > id2);
            Assert.Equal("kept-tag", TextValue(Ok(Get(cTag, "Value"))));
            Assert.True(IsNullValue(Ok(Get(cScore, "Value"))), "Persisted Null on nullable Score must not be overwritten by DefaultValue 99.");
            Assert.Equal("open", TextValue(Ok(Get(cStatus, "Value"))));
            Assert.True(BoolValue(Ok(Get(cFlag, "Value"))));
            Assert.Equal("null-score", TextValue(Ok(Get(cNote, "Value"))));

            Ok(Method(chk, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.2 (BUG-CRB-091): adBigInt (20) honest NotModelled refusal & ADTG odd UTF-16 length guard
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb091_Adtg_and_Xml_persist_refuse_unrecorded_adBigInt_and_reject_odd_Utf16_byte_lengths()
    {
        // (a) adBigInt (20) encode refusal on both ADTG and XML (no retained ACE/MSPersist record for adBigInt).
        PersistedColumn[] bigCols = [new("BigId", 20, 8, 255, 255, 106, "BigT", "BigId", true)];
        var bigRows = new List<PersistedRow>
        {
            new(ClientRowState.Clean, [OwnedVariant.FromInt64(9_000_000_000L)], [OwnedVariant.FromInt64(9_000_000_000L)], [false], 0),
        };
        using var bigData = new PersistedRecordsetData(bigCols, bigRows, "BigT", isUpdatable: false);

        _ = AdoAdtgCodec.Encode(bigData, out Failure? adtgBigRefusal);
        Assert.NotNull(adtgBigRefusal);
        Assert.Equal(FailureKind.NotModelled, adtgBigRefusal!.Kind);
        Assert.StartsWith("NotModelled.AdoPersistAdtgType:", adtgBigRefusal.Description);

        _ = AdoXmlPersistCodec.Encode(bigData, out Failure? xmlBigRefusal);
        Assert.NotNull(xmlBigRefusal);
        Assert.Equal(FailureKind.NotModelled, xmlBigRefusal!.Kind);
        Assert.StartsWith("NotModelled.AdoPersistXmlType:", xmlBigRefusal.Description);

        // (b) adBigInt (20) decode refusal: XML dt:type='i8' refuses by NotModelled.AdoPersistXmlType.
        string xmlI8 =
            "<xml xmlns:s='uuid:BDC6E3F0-6DA3-11d1-A2A3-00AA00C14882'\r\n" +
            "\txmlns:dt='uuid:C2F41010-65B3-11d1-A29F-00AA00C14882'\r\n" +
            "\txmlns:rs='urn:schemas-microsoft-com:rowset'\r\n" +
            "\txmlns:z='#RowsetSchema'>\r\n" +
            "<s:Schema id='RowsetSchema'>\r\n" +
            "\t<s:ElementType name='row' content='eltOnly'>\r\n" +
            "\t\t<s:AttributeType name='BigId' rs:number='1' rs:maydefer='true' rs:writeunknown='true'>\r\n" +
            "\t\t\t<s:datatype dt:type='i8' dt:maxLength='8'/>\r\n" +
            "\t\t</s:AttributeType>\r\n" +
            "\t\t<s:extends type='rs:rowbase'/>\r\n" +
            "\t</s:ElementType>\r\n" +
            "</s:Schema>\r\n" +
            "<rs:data>\r\n\t<z:row BigId='42'/>\r\n</rs:data>\r\n</xml>";
        Assert.False(AdoXmlPersistCodec.TryDecode(Encoding.UTF8.GetBytes(xmlI8), out _, out Failure? xmlI8DecErr));
        Assert.NotNull(xmlI8DecErr);
        Assert.Equal(FailureKind.NotModelled, xmlI8DecErr!.Kind);
        Assert.StartsWith("NotModelled.AdoPersistXmlType:", xmlI8DecErr.Description);

        // (c) ADTG DBTYPE_I8 (0x0014) decode refusal: patch an encoded DBTYPE_I4 column descriptor to 0x0014.
        PersistedColumn[] i4Cols = [new("Id", 3, 4, 10, 255, 16, "T", "Id", true)];
        var i4Rows = new List<PersistedRow>
        {
            new(ClientRowState.Clean, [OwnedVariant.FromInt32(1)], [OwnedVariant.FromInt32(1)], [false], 0),
        };
        using var i4Data = new PersistedRecordsetData(i4Cols, i4Rows, "T", isUpdatable: false);
        byte[] adtgI8 = AdoAdtgCodec.Encode(i4Data, out Failure? encI4Err);
        Assert.Null(encI4Err);
        int colDescPos = FindAdtgColumnDescriptorOffset(adtgI8);
        // Body starts at colDescPos + 3: skip 5B header + 2B nameChars + 4B ("Id" UTF-16LE) -> dbType at +11.
        int dbTypeOffset = colDescPos + 3 + 5 + 2 + ("Id".Length * 2);
        Assert.Equal((ushort)0x0003, BinaryPrimitives.ReadUInt16LittleEndian(adtgI8.AsSpan(dbTypeOffset, 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(adtgI8.AsSpan(dbTypeOffset, 2), 0x0014);
        Assert.False(AdoAdtgCodec.TryDecode(adtgI8, out _, out Failure? adtgI8DecErr));
        Assert.NotNull(adtgI8DecErr);
        Assert.Equal(FailureKind.NotModelled, adtgI8DecErr!.Kind);
        Assert.StartsWith("NotModelled.AdoPersistAdtgType:", adtgI8DecErr.Description);

        // (d) ADTG odd UTF-16 byte length in adVarWChar (DefinedSize <= 127, 1-byte length prefix) & adLongVarWChar (4-byte length prefix).
        AssertAdtgOddValueByteLengthRejected(adoType: 202, definedSize: 20, attributes: 96, oneBytePrefix: true);
        AssertAdtgOddValueByteLengthRejected(adoType: 202, definedSize: 255, attributes: 96, oneBytePrefix: false);
        AssertAdtgOddValueByteLengthRejected(adoType: 203, definedSize: 536870910, attributes: 224, oneBytePrefix: false);

        // (e) ADTG odd UTF-16 byte length in column descriptor ColPropBaseTable (0x0001) & ColPropBaseColumn (0x0002).
        PersistedColumn[] baseMetaCols = [new("S", 202, 20, 255, 255, 96, "Tab", "Col", false)];
        using var baseMetaData = new PersistedRecordsetData(
            baseMetaCols,
            [new(ClientRowState.Clean, [OwnedVariant.FromText("ok")], [OwnedVariant.FromText("ok")], [false], 0)],
            "Tab",
            isUpdatable: true);
        byte[] validBaseAdtg = AdoAdtgCodec.Encode(baseMetaData, out Failure? encBaseErr);
        Assert.Null(encBaseErr);

        int baseColDescPos = FindAdtgColumnDescriptorOffset(validBaseAdtg);
        ushort bodyLen = BinaryPrimitives.ReadUInt16LittleEndian(validBaseAdtg.AsSpan(baseColDescPos + 1, 2));
        // Locate propId = 0x0001 ("Tab", 6 bytes) and mutate propLen to 5 (odd) with body shrunk by 1 byte.
        byte[] oddBaseTable = SpliceOddColumnProp(validBaseAdtg, baseColDescPos, bodyLen, propId: 0x0001);
        Assert.False(AdoAdtgCodec.TryDecode(oddBaseTable, out _, out Failure? oddTblErr));
        Assert.NotNull(oddTblErr);
        Assert.Equal(AdoPersistence.InvalidSourceFormatMessage, oddTblErr!.Description);

        byte[] oddBaseCol = SpliceOddColumnProp(validBaseAdtg, baseColDescPos, bodyLen, propId: 0x0002);
        Assert.False(AdoAdtgCodec.TryDecode(oddBaseCol, out _, out Failure? oddColErr));
        Assert.NotNull(oddColErr);
        Assert.Equal(AdoPersistence.InvalidSourceFormatMessage, oddColErr!.Description);
    }

    private static int FindAdtgColumnDescriptorOffset(byte[] adtg)
    {
        int pos = 9; // header
        while (pos < adtg.Length)
        {
            byte tok = adtg[pos];
            if (tok == 0x06)
            {
                return pos;
            }
            ushort len = BinaryPrimitives.ReadUInt16LittleEndian(adtg.AsSpan(pos + 1, 2));
            pos += 3 + len;
        }
        throw new InvalidOperationException("Column descriptor token (0x06) not found.");
    }

    private static void AssertAdtgOddValueByteLengthRejected(int adoType, int definedSize, int attributes, bool oneBytePrefix)
    {
        PersistedColumn[] cols = [new("S", adoType, definedSize, 255, 255, attributes)];
        using var data = new PersistedRecordsetData(
            cols,
            [new(ClientRowState.Clean, [OwnedVariant.FromText("AB")], [OwnedVariant.FromText("AB")], [false], 0)],
            baseTableName: null,
            isUpdatable: false);
        byte[] encoded = AdoAdtgCodec.Encode(data, out Failure? encErr);
        Assert.Null(encErr);

        // Walk past header + tokens to TokenUnchangedRow (0x07).
        int pos = 9;
        while (adtgTokenHasLen(encoded[pos]))
        {
            ushort len = BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(pos + 1, 2));
            pos += 3 + len;
        }
        Assert.Equal(0x07, encoded[pos]);
        int valLenPos = pos + 2; // skip 0x07 token + 1-byte presence mask (0xFF)

        // Replace 4-byte UTF-16 payload ("AB") with 3-byte odd payload + TokenDone (0x0F).
        using var ms = new MemoryStream();
        ms.Write(encoded, 0, valLenPos);
        if (oneBytePrefix)
        {
            ms.WriteByte(3);
        }
        else
        {
            Span<byte> lenBuf = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, 3);
            ms.Write(lenBuf);
        }
        ms.Write([0x41, 0x00, 0x42]); // odd 3 bytes
        ms.WriteByte(0x0F); // TokenDone

        Assert.False(AdoAdtgCodec.TryDecode(ms.ToArray(), out _, out Failure? decErr));
        Assert.NotNull(decErr);
        Assert.Equal(AdoPersistence.InvalidSourceFormatMessage, decErr!.Description);

        static bool adtgTokenHasLen(byte tok) => tok is 0x02 or 0x03 or 0x06 or 0x10;
    }

    private static byte[] SpliceOddColumnProp(byte[] encoded, int colDescPos, ushort bodyLen, ushort propId)
    {
        int bodyStart = colDescPos + 3;
        int bodyEnd = bodyStart + bodyLen;
        // Skip 5B header + 2B nameChars + 2B ("S") + 2B dbType + 16B size/prec/scale/attr + 2B propCount.
        int p = bodyStart + 5 + 2 + 2 + 2 + 16 + 2;
        while (p + 4 <= bodyEnd)
        {
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(p, 2));
            ushort len = BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(p + 2, 2));
            if (id == propId)
            {
                Assert.True(len >= 2 && (len & 1) == 0);
                // Shrink property payload by 1 byte so propLen is odd, and adjust column descriptor bodyLen by -1.
                using var ms = new MemoryStream(encoded.Length - 1);
                ms.Write(encoded, 0, colDescPos + 1);
                Span<byte> u16 = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)(bodyLen - 1));
                ms.Write(u16);
                ms.Write(encoded, bodyStart, p + 2 - bodyStart);
                BinaryPrimitives.WriteUInt16LittleEndian(u16, (ushort)(len - 1));
                ms.Write(u16);
                ms.Write(encoded, p + 4, len - 1);
                ms.Write(encoded, p + 4 + len, encoded.Length - (p + 4 + len));
                return ms.ToArray();
            }
            p += 4 + len;
        }
        throw new InvalidOperationException($"Column property 0x{propId:X4} not found.");
    }

    // -------------------------------------------------------------------------
    // Bundle 1.3 (BUG-CRB-091): ClientRowBuffer.PurgeRow O(1) teardown & immediate variant disposal
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb091_ClientRowBuffer_PurgeRow_disposes_variants_immediately_and_preserves_adRecDBDeleted_semantics()
    {
        // (a) Direct ClientRow / ClientRowBuffer purge check: Current/Original/Underlying arrays are immediately emptied.
        PersistedColumn[] cols = [new("ID", 3, 4, 10, 255, 16), new("S", 202, 50, 255, 255, 96)];
        using var persisted = new PersistedRecordsetData(
            cols,
            [new(ClientRowState.Clean, [OwnedVariant.FromInt32(1), OwnedVariant.FromText("live")], [OwnedVariant.FromInt32(1), OwnedVariant.FromText("live")], [false, false], 0)],
            null,
            isUpdatable: true);
        ClientRowBuffer buf = ClientRowBuffer.FromPersisted(persisted);
        try
        {
            ClientRow added = buf.AddNewRow();
            Assert.Equal(2, added.Current.Length);
            Assert.Equal(2, added.Original.Length);
            Assert.Equal(2, added.Underlying.Length);

            // StageDelete on New row purges immediately.
            buf.StageDelete(added);
            Assert.Equal(ClientRowState.Purged, added.State);
            Assert.Equal(262144, added.StatusValue); // adRecDBDeleted
            Assert.Equal(0, added.EditModeValue);
            Assert.Empty(added.Current);
            Assert.Empty(added.Original);
            Assert.Empty(added.Underlying);
            Assert.Null(added.StoredRowId);
            Assert.Single(buf.Rows);

            // Duplicate Purge / Dispose is an idempotent O(1) no-op.
            added.Purge();
            added.Dispose();
            Assert.Equal(ClientRowState.Purged, added.State);
            Assert.Equal(262144, added.StatusValue);

            // Stress 200 add+cancel cycles to verify zero retained purged rows in _rows.
            for (int i = 0; i < 200; i++)
            {
                ClientRow temp = buf.AddNewRow();
                temp.SetCurrent(1, OwnedVariant.FromText($"payload-{i}"));
                buf.CancelRow(temp);
                Assert.Equal(ClientRowState.Purged, temp.State);
                Assert.Empty(temp.Current);
            }
            Assert.Single(buf.Rows);
        }
        finally
        {
            buf.Release();
        }

        // (b) Live COM client batch & immediate delete: Status = 262144 and Field reads/writes fail 0x80040E23 (DB_E_DELETEDROW).
        string dbPath = CreateNumberedRowsDb("w123_purge_com.accdb", 3);
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "SELECT ID, Label FROM Items ORDER BY ID", cn, 3, 3, 1)); // (3,3,3) immediate optimistic
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject fLabel = Item(flds, "Label");

            Ok(Method(rs, "Delete"));
            Assert.Equal(262144, Int32Value(Ok(Get(rs, "Status"))));
            Assert.Equal(0, Int32Value(Ok(Get(rs, "EditMode"))));
            Assert.Equal(unchecked((int)0x80040E23), Fail(Get(fLabel, "Value")).Scode);
            Assert.Equal(unchecked((int)0x80040E23), Fail(Get(fLabel, "OriginalValue")).Scode);
            Assert.Equal(unchecked((int)0x80040E23), Fail(Get(fLabel, "UnderlyingValue")).Scode);
            Assert.Equal(unchecked((int)0x80040E23), Fail(Put(fLabel, "Value", "nope")).Scode);
            Ok(Method(rs, "Close"));

            // (3,3,4) batch Delete + Clone sitting on the deleted row across UpdateBatch(3).
            AdoRecordsetObject rb = CreateAdoRecordset();
            Ok(Put(rb, "CursorLocation", 3));
            Ok(Method(rb, "Open", "SELECT ID, Label FROM Items ORDER BY ID", cn, 3, 4, 1));
            AdoRecordsetObject clone = Recover<AdoRecordsetObject>(Ok(Method(rb, "Clone")));
            Ok(Method(rb, "Delete"));
            Ok(Method(rb, "UpdateBatch", 3));

            // Clone was still positioned on row 0 (now purged): Status=262144 and Field.Value -> 0x80040E23.
            Assert.Equal(262144, Int32Value(Ok(Get(clone, "Status"))));
            DispatchObject cf = Recover<DispatchObject>(Ok(Get(clone, "Fields")));
            Assert.Equal(unchecked((int)0x80040E23), Fail(Get(Item(cf, "Label"), "Value")).Scode);

            Ok(Method(clone, "Close"));
            Ok(Method(rb, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.4: ComSqlDatabase.IsSystemTable classifies MSysComplexTypeVH_* uniformly
    // -------------------------------------------------------------------------

    [Fact]
    public void ComSqlDatabase_IsSystemTable_classifies_MSysComplexTypeVH_uniformly()
    {
        string dbPath = CreateNumberedRowsDb("w123_sys_vh.accdb", 1);
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 1);
        try
        {
            ComSqlDatabase sqlDb = cn.OpenSession!.Sql;
            TableDefinition? itemsDef = sqlDb.Table("Items");
            Assert.NotNull(itemsDef);
            Assert.NotEqual((byte)0x53, itemsDef!.TableType);

            Assert.True(sqlDb.IsSystemTable("MSysComplexColumns", itemsDef));
            Assert.True(sqlDb.IsSystemTable("MSysComplexType_Attachment", itemsDef));
            Assert.True(sqlDb.IsSystemTable("MSysComplexTypeVH_1234", itemsDef));
            Assert.True(sqlDb.IsSystemTable("msyscomplextypevh_mixed", itemsDef));
            Assert.False(sqlDb.IsSystemTable("Items", itemsDef));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2.1 (BUG-CRB-095): MemoryRowSource adAsyncFetchNonBlocking (64) truncation fix
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb095_AsyncFetchNonBlocking_preserves_initial_fetching_state_and_does_not_truncate_navigation_or_bulk()
    {
        const int totalRows = 20;
        string dbPath = CreateNumberedRowsDb("w123_async_nb.accdb", totalRows);
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 1);
        try
        {
            // (a) Immediate State=9 & partial RecordCount still preserved (r-q68-ready-gate/ado-events-async-and-persist-accdb);
            // allow up to 5 retries in case parallel test CPU contention stalls past the 35ms async fetch window before State is read.
            {
                bool observedFetching = false;
                for (int attempt = 0; attempt < 5 && !observedFetching; attempt++)
                {
                    AdoRecordsetObject rs = OpenAsyncNonBlocking(cn);
                    int state = Int32Value(Ok(Get(rs, "State")));
                    int count = Int32Value(Ok(Get(rs, "RecordCount")));
                    Ok(Method(rs, "Close"));
                    if (state == 9)
                    {
                        Assert.InRange(count, 1, totalRows - 1);
                        observedFetching = true;
                    }
                }
                Assert.True(observedFetching, "Expected at least one immediate Open(adAsyncFetchNonBlocking) read to observe State=9 and partial RecordCount.");
            }

            // (b) MoveNext loop immediately after Open traverses all 20 rows (never truncates at 1/4 = 5).
            {
                AdoRecordsetObject rs = OpenAsyncNonBlocking(cn);
                DispatchObject fId = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID");
                int seen = 0;
                while (!BoolValue(Ok(Get(rs, "EOF"))))
                {
                    seen++;
                    Assert.Equal(seen, Int32Value(Ok(Get(fId, "Value"))));
                    Ok(Method(rs, "MoveNext"));
                }
                Assert.Equal(totalRows, seen);
                Ok(Method(rs, "Close"));
            }

            // (c) Move past initial chunk lands on target row (ID=16), not EOF.
            {
                AdoRecordsetObject rs = OpenAsyncNonBlocking(cn);
                Ok(Method(rs, "Move", 15));
                Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
                DispatchObject fId = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID");
                Assert.Equal(16, Int32Value(Ok(Get(fId, "Value"))));
                Ok(Method(rs, "Close"));
            }

            // (d) Find target in later chunk (ID=19) succeeds immediately.
            {
                AdoRecordsetObject rs = OpenAsyncNonBlocking(cn);
                Ok(Method(rs, "Find", "ID = 19"));
                Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
                DispatchObject fId = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID");
                Assert.Equal(19, Int32Value(Ok(Get(fId, "Value"))));
                Ok(Method(rs, "Close"));
            }

            // (e) AbsolutePosition put into later chunk (18) succeeds immediately.
            {
                AdoRecordsetObject rs = OpenAsyncNonBlocking(cn);
                Ok(Put(rs, "AbsolutePosition", 18));
                Assert.Equal(18, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                DispatchObject fId = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID");
                Assert.Equal(18, Int32Value(Ok(Get(fId, "Value"))));
                Ok(Method(rs, "Close"));
            }

            // (f) AbsolutePage put into later page (PageSize=5, Page=4 -> ID=16) succeeds immediately.
            {
                AdoRecordsetObject rs = OpenAsyncNonBlocking(cn);
                Ok(Put(rs, "PageSize", 5));
                Ok(Put(rs, "AbsolutePage", 4));
                Assert.Equal(4, Int32Value(Ok(Get(rs, "PageCount"))));
                Assert.Equal(4, Int32Value(Ok(Get(rs, "AbsolutePage"))));
                DispatchObject fId = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID");
                Assert.Equal(16, Int32Value(Ok(Get(fId, "Value"))));
                Ok(Method(rs, "Close"));
            }

            // (g) Bookmark put to later chunk (17.0 -> ID=17) succeeds immediately.
            {
                AdoRecordsetObject rs = OpenAsyncNonBlocking(cn);
                Ok(Put(rs, "Bookmark", 17.0));
                DispatchObject fId = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID");
                Assert.Equal(17, Int32Value(Ok(Get(fId, "Value"))));
                Ok(Method(rs, "Close"));
            }

            // (h) GetRows(-1) immediately after Open returns all 20 rows (never truncated to 5).
            {
                AdoRecordsetObject rs = OpenAsyncNonBlocking(cn);
                CallResult arrRes = Ok(Method(rs, "GetRows", -1));
                using OwnedVariant arr = arrRes.Value!;
                Assert.Equal(VarType.Array | VarType.Variant, arr.Type);
                (int Lower, int Count)[] shape = SafeArrays.Shape(arr.Pointer->Pointer);
                Assert.Equal(2, shape.Length);
                Assert.Equal(2, shape[0].Count);
                Assert.Equal(totalRows, shape[1].Count);
                Ok(Method(rs, "Close"));
            }

            // (i) GetString immediately after Open returns all 20 lines (never truncated to 5).
            {
                AdoRecordsetObject rs = OpenAsyncNonBlocking(cn);
                string text = TextValue(Ok(Method(rs, "GetString", 2, -1, ",", "\n", "<null>")));
                string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(totalRows, lines.Length);
                Assert.Equal("1,row-1", lines[0]);
                Assert.Equal("20,row-20", lines[totalRows - 1]);
                Ok(Method(rs, "Close"));
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }

        AdoRecordsetObject OpenAsyncNonBlocking(AdoConnectionObject conn)
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            // 65 = adCmdText (1) | adAsyncFetchNonBlocking (64)
            Ok(Method(rs, "Open", "SELECT ID, Label FROM Items ORDER BY ID", conn, 3, 1, 65));
            return rs;
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2.2 (BUG-CRB-095): 64-bit arithmetic in Recordset.Move and Recordset.Find
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(3, 3, 1)] // Client Static ReadOnly (MemoryRowSource)
    [InlineData(3, 3, 4)] // Client Static BatchOptimistic (ClientBatchRowSource)
    [InlineData(2, 1, 1)] // Server Keyset ReadOnly (KeysetRowSource)
    public void BugCrb095_Recordset_Move_and_Find_use_64bit_arithmetic_without_int32_wrap(int cursorLoc, int cursorType, int lockType)
    {
        string dbPath = CreateNumberedRowsDb($"w123_overflow_{cursorLoc}_{cursorType}_{lockType}.accdb", 5);
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 1);
        try
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", cursorLoc));
            Ok(Method(rs, "Open", "SELECT ID, Label FROM Items ORDER BY ID", cn, cursorType, lockType, 1));

            // 1. Move(int.MaxValue) from current >= 1 must land at EOF (never wrap to negative / BOF).
            Ok(Method(rs, "MoveNext")); // current = 1 (ID = 2)
            Ok(Method(rs, "Move", int.MaxValue));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))), "Move(int.MaxValue) from current=1 must land at EOF.");
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))), "Move(int.MaxValue) from current=1 must not wrap to BOF.");

            // 2. Move(int.MinValue) from EOF must land at BOF.
            Ok(Method(rs, "Move", int.MinValue));
            Assert.True(BoolValue(Ok(Get(rs, "BOF"))), "Move(int.MinValue) from EOF must land at BOF.");
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))), "Move(int.MinValue) from EOF must not wrap to EOF.");

            // 3. Move(int.MinValue) from BOF (current = -1) must stay at BOF (never wrap to positive / EOF).
            Ok(Method(rs, "Move", int.MinValue));
            Assert.True(BoolValue(Ok(Get(rs, "BOF"))), "Move(int.MinValue) from BOF must stay at BOF.");
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))), "Move(int.MinValue) from BOF must not wrap to EOF.");

            // 4. Find forward with skipRecords = int.MaxValue from current = 1 -> no match, lands at EOF.
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MoveNext"));
            Ok(Method(rs, "Find", "ID = 1", int.MaxValue, 1));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))));

            // 5. Find backward with skipRecords = int.MinValue from current = 1 -> int.MinValue * -1 must not wrap to negative; lands at BOF.
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MoveNext"));
            Ok(Method(rs, "Find", "ID = 1", int.MinValue, -1));
            Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));

            // 6. Find backward with skipRecords = int.MinValue from BOF (baseIdx = -1):
            // 32-bit (-1 + int.MinValue * -1) would wrap to +int.MaxValue; 64-bit lands cleanly at BOF.
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "MovePrevious")); // BOF
            Ok(Method(rs, "Find", "ID = 1", int.MinValue, -1));
            Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));

            // 7. Find forward with skipRecords = int.MinValue from BOF (baseIdx = 0) -> no match, lands at EOF.
            Ok(Method(rs, "Find", "ID = 1", int.MinValue, 1));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))));

            Ok(Method(rs, "Close"));

            // 8. Server ForwardOnly (2, 0, 1, unknown ViewKnownCount < 0): Move(int.MaxValue) from current >= 1 lands past end (BOF=True, EOF=True).
            if (cursorLoc == 2 && cursorType == 1 && lockType == 1)
            {
                AdoRecordsetObject rsFwd = CreateAdoRecordset();
                Ok(Put(rsFwd, "CursorLocation", 2));
                Ok(Method(rsFwd, "Open", "SELECT ID, Label FROM Items ORDER BY ID", cn, 0, 1, 1));
                Ok(Method(rsFwd, "MoveNext")); // current = 1
                Ok(Method(rsFwd, "Move", int.MaxValue));
                Assert.True(BoolValue(Ok(Get(rsFwd, "EOF"))));
                Assert.True(BoolValue(Ok(Get(rsFwd, "BOF"))));
                Ok(Method(rsFwd, "Close"));
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2.3 (BUG-CRB-095): ParametersObject async concurrency guard
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb095_ParametersObject_guards_against_concurrent_adAsyncExecute_and_adAsyncConnect()
    {
        string dbPath = CreateNumberedRowsDb("w123_param_async.accdb", 5);

        // (a) Guard during active adAsyncExecute (16): Count, Item, Delete, Refresh all fail 0x800A0E7F (CannotPerformWhileExecuting).
        // Retry up to 5 attempts if transient CPU contention stalls past the 80ms hold window before the first guard call.
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        try
        {
            AdoCommandObject cmd = CreateAdoCommand();
            Ok(PutRef(cmd, "ActiveConnection", cn));
            Ok(Put(cmd, "CommandText", "SELECT ID FROM Items WHERE ID = ?"));
            DispatchObject prms = Recover<DispatchObject>(Ok(Get(cmd, "Parameters")));

            bool guardedAction = false;
            for (int attempt = 0; attempt < 5 && !guardedAction; attempt++)
            {
                // Start an async action execute (adCmdText | adAsyncExecute | adExecuteNoRecords = 1 | 16 | 128 = 145).
                Ok(Method(cn, "Execute", "UPDATE Items SET Label = Label WHERE ID = -1", Missing(), 145));
                if (Int32Value(Ok(Get(cn, "State"))) != 5)
                {
                    WaitForState(cn, expectedState: 1);
                    continue;
                }

                CallResult countRes = Get(prms, "Count");
                CallResult itemRes = Get(prms, "Item", 0);
                CallResult deleteRes = Method(prms, "Delete", 0);
                CallResult refreshRes = Method(prms, "Refresh");
                if (countRes.Failure is not null
                    && itemRes.Failure is not null
                    && deleteRes.Failure is not null
                    && refreshRes.Failure is not null)
                {
                    Assert.Equal(unchecked((int)0x800A0E7F), countRes.Failure.Scode);
                    Assert.Equal(unchecked((int)0x800A0E7F), itemRes.Failure.Scode);
                    Assert.Equal(unchecked((int)0x800A0E7F), deleteRes.Failure.Scode);
                    Assert.Equal(unchecked((int)0x800A0E7F), refreshRes.Failure.Scode);
                    guardedAction = true;
                }
                WaitForState(cn, expectedState: 1);
            }
            Assert.True(guardedAction, "Expected Parameters.Count/Item/Delete/Refresh to fail 0x800A0E7F while Connection.Execute(adAsyncExecute) is in progress.");

            Ok(Put(cmd, "CommandText", "SELECT ID FROM Items WHERE ID = ? "));
            Assert.Equal(1, Int32Value(Ok(Get(prms, "Count"))));
            Ok(Method(prms, "Refresh"));
            Ok(Method(cn, "Close"));
        }
        finally
        {
            _ = Method(cn, "Close");
        }

        // (b) Guard during active Recordset.Open adAsyncExecute (16) on same Connection: Count, Item, Refresh fail 0x800A0E7F.
        AdoConnectionObject cnRs = OpenAceConnection(dbPath, mode: 1);
        try
        {
            AdoCommandObject cmdRs = CreateAdoCommand();
            Ok(PutRef(cmdRs, "ActiveConnection", cnRs));
            Ok(Put(cmdRs, "CommandText", "SELECT ID FROM Items WHERE ID = ?"));
            DispatchObject prmsRs = Recover<DispatchObject>(Ok(Get(cmdRs, "Parameters")));

            bool guardedRs = false;
            for (int attempt = 0; attempt < 5 && !guardedRs; attempt++)
            {
                AdoRecordsetObject rsAsync = CreateAdoRecordset();
                Ok(Put(rsAsync, "CursorLocation", 3));
                // 18 = adCmdTable (2) | adAsyncExecute (16) (r-q67-ready-gate/ado-provider-async-and-errors-accdb)
                Ok(Method(rsAsync, "Open", "Items", cnRs, 3, 1, 18));
                if (Int32Value(Ok(Get(rsAsync, "State"))) != 4)
                {
                    WaitForState(rsAsync, expectedState: 1);
                    Ok(Method(rsAsync, "Close"));
                    continue;
                }

                CallResult countRes = Get(prmsRs, "Count");
                CallResult itemRes = Get(prmsRs, "Item", 0);
                CallResult refreshRes = Method(prmsRs, "Refresh");
                if (countRes.Failure is not null
                    && itemRes.Failure is not null
                    && refreshRes.Failure is not null)
                {
                    Assert.Equal(unchecked((int)0x800A0E7F), countRes.Failure.Scode);
                    Assert.Equal(unchecked((int)0x800A0E7F), itemRes.Failure.Scode);
                    Assert.Equal(unchecked((int)0x800A0E7F), refreshRes.Failure.Scode);
                    guardedRs = true;
                }
                WaitForState(rsAsync, expectedState: 1);
                Ok(Method(rsAsync, "Close"));
            }
            Assert.True(guardedRs, "Expected Parameters.Count/Item/Refresh to fail 0x800A0E7F while Recordset.Open(adAsyncExecute) is in progress.");

            Ok(Put(cmdRs, "CommandText", "SELECT ID FROM Items WHERE ID = ? "));
            Assert.Equal(1, Int32Value(Ok(Get(prmsRs, "Count"))));
            Ok(Method(prmsRs, "Refresh"));
            Ok(Method(cnRs, "Close"));
        }
        finally
        {
            _ = Method(cnRs, "Close");
        }

        // (c) Guard during active adAsyncConnect (16): Command.ActiveConnection fails 0x800A0E81 (CannotPerformWhileConnecting).
        bool guardedConnect = false;
        for (int attempt = 0; attempt < 5 && !guardedConnect; attempt++)
        {
            AdoConnectionObject cnAsync = CreateAdoConnection();
            try
            {
                Ok(Put(cnAsync, "Provider", "Microsoft.ACE.OLEDB.12.0"));
                Ok(Method(cnAsync, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={dbPath}", Missing(), Missing(), 16));
                if (Int32Value(Ok(Get(cnAsync, "State"))) != 2)
                {
                    WaitForState(cnAsync, expectedState: 1);
                    Ok(Method(cnAsync, "Close"));
                    continue;
                }

                AdoCommandObject cmdConnect = CreateAdoCommand();
                CallResult bindRes = PutRef(cmdConnect, "ActiveConnection", cnAsync);
                if (bindRes.Failure is not null)
                {
                    Assert.Equal(unchecked((int)0x800A0E81), bindRes.Failure.Scode);
                    guardedConnect = true;
                }

                WaitForState(cnAsync, expectedState: 1);
                Ok(PutRef(cmdConnect, "ActiveConnection", cnAsync));
                Ok(Put(cmdConnect, "CommandText", "SELECT ID FROM Items WHERE ID = ?"));
                DispatchObject prmsConnect = Recover<DispatchObject>(Ok(Get(cmdConnect, "Parameters")));
                Assert.Equal(1, Int32Value(Ok(Get(prmsConnect, "Count"))));
                Ok(Method(cnAsync, "Close"));
            }
            finally
            {
                _ = Method(cnAsync, "Close");
            }
        }
        Assert.True(guardedConnect, "Expected Command.ActiveConnection to fail 0x800A0E81 while Connection.Open(adAsyncConnect) is in progress.");

        void WaitForState(DispatchObject target, int expectedState, int timeoutMs = 2000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Int32Value(Ok(Get(target, "State"))) != expectedState && sw.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(25);
            }
            Assert.Equal(expectedState, Int32Value(Ok(Get(target, "State"))));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2.4 (BUG-CRB-095): AdoBulk 1-level VT_BYREF dereferencing
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb095_AdoBulk_GetString_and_GetRows_dereference_1level_VT_BYREF_arguments()
    {
        string dbPath = CreateNumberedRowsDb("w123_bulk_byref.accdb", 3);
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 1);
        try
        {
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Put(rs, "CursorLocation", 3));
            Ok(Method(rs, "Open", "SELECT ID, Label FROM Items ORDER BY ID", cn, 3, 1, 1));

            // 1. GetString with VT_BYREF | VT_BSTR delimiters & NullExpr.
            nint colBstr = Marshal.StringToBSTR("|");
            nint rowBstr = Marshal.StringToBSTR(";");
            nint nullBstr = Marshal.StringToBSTR("<NIL>");
            try
            {
                int fmt = 2;
                int numRows = -1;
                NativeVariant fmtCell = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&fmt) };
                NativeVariant rowsCell = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&numRows) };
                NativeVariant colCell = new() { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = (nint)(&colBstr) };
                NativeVariant rowCell = new() { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = (nint)(&rowBstr) };
                NativeVariant nullCell = new() { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = (nint)(&nullBstr) };

                CallResult strOut = Ok(CallWithRawCell(
                    rs,
                    "GetString",
                    InvokeKind.Method,
                    (nint)(&fmtCell),
                    (nint)(&rowsCell),
                    (nint)(&colCell),
                    (nint)(&rowCell),
                    (nint)(&nullCell)));
                Assert.Equal("1|row-1;2|<NIL>;3|row-3;", TextValue(strOut));

                // 2. GetString with VT_BYREF | VT_VARIANT -> VT_BSTR delimiters & NullExpr.
                Ok(Method(rs, "MoveFirst"));
                NativeVariant innerCol = new() { Vt = (ushort)VarType.Bstr, Pointer = colBstr };
                NativeVariant innerRow = new() { Vt = (ushort)VarType.Bstr, Pointer = rowBstr };
                NativeVariant innerNull = new() { Vt = (ushort)VarType.Bstr, Pointer = nullBstr };
                NativeVariant varCol = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&innerCol) };
                NativeVariant varRow = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&innerRow) };
                NativeVariant varNull = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&innerNull) };

                CallResult strOutVar = Ok(CallWithRawCell(
                    rs,
                    "GetString",
                    InvokeKind.Method,
                    (nint)(&fmtCell),
                    (nint)(&rowsCell),
                    (nint)(&varCol),
                    (nint)(&varRow),
                    (nint)(&varNull)));
                Assert.Equal("1|row-1;2|<NIL>;3|row-3;", TextValue(strOutVar));
            }
            finally
            {
                Marshal.FreeBSTR(colBstr);
                Marshal.FreeBSTR(rowBstr);
                Marshal.FreeBSTR(nullBstr);
            }

            // 3. GetRows with VT_BYREF | VT_BSTR and VT_BYREF | VT_VARIANT -> VT_BSTR Fields argument.
            nint fieldBstr = Marshal.StringToBSTR("Label");
            try
            {
                int rowsArg = 2;
                int startBm = 1; // adBookmarkFirst
                NativeVariant rowsCell = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&rowsArg) };
                NativeVariant startCell = new() { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&startBm) };
                NativeVariant fieldByRefBstr = new() { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = (nint)(&fieldBstr) };

                CallResult gr1Res = Ok(CallWithRawCell(
                    rs,
                    "GetRows",
                    InvokeKind.Method,
                    (nint)(&rowsCell),
                    (nint)(&startCell),
                    (nint)(&fieldByRefBstr)));
                using OwnedVariant gr1 = gr1Res.Value!;
                Assert.Equal(VarType.Array | VarType.Variant, gr1.Type);
                (int Lower, int Count)[] shape1 = SafeArrays.Shape(gr1.Pointer->Pointer);
                Assert.Equal(1, shape1[0].Count);
                Assert.Equal(2, shape1[1].Count);
                NativeVariant* cell0 = (NativeVariant*)SafeArrays.ElementPointer(gr1.Pointer->Pointer, 0, 0);
                NativeVariant* cell1 = (NativeVariant*)SafeArrays.ElementPointer(gr1.Pointer->Pointer, 0, 1);
                Assert.Equal("row-1", Bstrs.Chars(cell0->Pointer).ToString());
                Assert.Equal(VarType.Null, (VarType)cell1->Vt);

                NativeVariant innerField = new() { Vt = (ushort)VarType.Bstr, Pointer = fieldBstr };
                NativeVariant fieldByRefVar = new() { Vt = (ushort)(VarType.ByRef | VarType.Variant), Pointer = (nint)(&innerField) };
                CallResult gr2Res = Ok(CallWithRawCell(
                    rs,
                    "GetRows",
                    InvokeKind.Method,
                    (nint)(&rowsCell),
                    (nint)(&startCell),
                    (nint)(&fieldByRefVar)));
                using OwnedVariant gr2 = gr2Res.Value!;
                (int Lower, int Count)[] shape2 = SafeArrays.Shape(gr2.Pointer->Pointer);
                Assert.Equal(1, shape2[0].Count);
                Assert.Equal(2, shape2[1].Count);
            }
            finally
            {
                Marshal.FreeBSTR(fieldBstr);
            }

            Ok(Method(rs, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }
}
