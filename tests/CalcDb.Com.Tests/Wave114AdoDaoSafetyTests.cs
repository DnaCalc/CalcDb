using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 114 Track 2 safety regressions for BUG-CRB-055 (ADO keyset rollback tombstones, per-column DATETIME2 guard,
/// TrySeek snapshot cleanup, Filter non-finite/Single overflow and doubled double-quote refusal, XML OADate and empty/unknown
/// insert/delete validation, Stream UTF-16LE lone-surrogate preservation and write overflow guard) and BUG-CRB-056
/// (DAO ComplexChildRecordset ByRef bookmarks, negative bounds, file I/O errors, draft Relation/Index/Field 3420 and
/// collection dispatch, and TableDef.Attach column ordinal).
/// Book IDs: I-02, II-02 §§3-4, I-12, II-12 §24, I-13, II-13 §9, W-07, W-08, W-09, R-ADO-1, R-DAO-1, R-COMPLEX-1,
/// R-CURSOR-1, T-INT-35, T-INT-37.
/// </summary>
public sealed unsafe class Wave114AdoDaoSafetyTests : ComManagedTestBase
{
    private const int AdUseServer = 2;
    private const int AdUseClient = 3;
    private const int AdOpenKeyset = 1;
    private const int AdOpenStatic = 3;
    private const int AdLockReadOnly = 1;
    private const int AdLockOptimistic = 3;
    private const int AdCmdText = 1;

    private AdoStreamObject CreateAdoStream()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        TrackHeld(ptr);
        return ComObject.Recover<AdoStreamObject>(ptr);
    }

    private readonly List<nint> _extraHeld = [];

    private void TrackHeld(nint ptr) => _extraHeld.Add(ptr);

    public override void Dispose()
    {
        for (int i = _extraHeld.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_extraHeld[i]);
        }
        base.Dispose();
    }

    private DispatchObject FieldObj(DispatchObject rs, object key) =>
        Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), key);

    private List<int> ReadAllIds(AdoRecordsetObject rs)
    {
        var ids = new List<int>();
        Ok(Method(rs, "MoveFirst"));
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            DispatchObject fId = FieldObj(rs, "ID");
            ids.Add(Int32Value(Ok(Get(fId, "Value"))));
            Ok(Method(rs, "MoveNext"));
        }
        return ids;
    }

    // -------------------------------------------------------------------------
    // BUG-CRB-055 #1: KeysetRowSource rollback tombstones, per-column DATETIME2,
    // and TrySeek snapshot cleanup (W-09, R-ADO-1 ADO-TXN / ADO-EDIT)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb055_Keyset_delete_and_navigate_in_transaction_restores_row_on_rollback_and_finalizes_on_commit()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, S TEXT(50))"));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, S) VALUES (1, 'one')"));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, S) VALUES (2, 'two')"));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, S) VALUES (3, 'three')"));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", AdUseServer));
        Ok(Method(rs, "Open", "SELECT ID, S FROM T ORDER BY ID", cn, AdOpenKeyset, AdLockOptimistic, AdCmdText));

        // 1. Delete row 2 inside transaction and move off (triggers ConsumeDeletedCurrent), then RollbackTrans.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "MoveNext")); // on ID=2
        Assert.Equal(2, Int32Value(Ok(Get(FieldObj(rs, "ID"), "Value"))));
        Ok(Method(rs, "Delete"));
        Ok(Method(rs, "MoveNext")); // consumes deleted current -> on ID=3, RecordCount == 2
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(3, Int32Value(Ok(Get(FieldObj(rs, "ID"), "Value"))));

        Ok(Method(cn, "RollbackTrans"));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal([1, 2, 3], ReadAllIds(rs));

        // 2. Nested transactions: delete ID=1 at depth 1 (consumed); at depth 2 insert ID=4 and delete ID=3 (consumed).
        // Rollback depth 2 restores ID=3 and drops ID=4 while keeping ID=1 deleted; rollback depth 1 restores ID=1.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(rs, "MoveFirst")); // on ID=1
        Ok(Method(rs, "Delete"));
        Ok(Method(rs, "MoveNext")); // consumes ID=1 -> on ID=2
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        Assert.Equal(2, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(rs, "AddNew"));
        Ok(Put(FieldObj(rs, "ID"), "Value", 4));
        Ok(Put(FieldObj(rs, "S"), "Value", "four"));
        Ok(Method(rs, "Update"));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));

        Ok(Method(rs, "MoveFirst")); // ID=2
        Ok(Method(rs, "MoveNext"));  // ID=3
        Assert.Equal(3, Int32Value(Ok(Get(FieldObj(rs, "ID"), "Value"))));
        Ok(Method(rs, "Delete"));
        Ok(Method(rs, "MoveNext"));  // consumes ID=3 -> on ID=4
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

        Ok(Method(cn, "RollbackTrans")); // back to depth 1: ID=3 restored, ID=4 dropped, ID=1 still deleted
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal([2, 3], ReadAllIds(rs));

        Ok(Method(cn, "RollbackTrans")); // back to depth 0: ID=1 restored
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal([1, 2, 3], ReadAllIds(rs));

        // 2b. Insert and delete the same row within a rolled-back scope leaves net keyset unchanged.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(rs, "AddNew"));
        Ok(Put(FieldObj(rs, "ID"), "Value", 99));
        Ok(Put(FieldObj(rs, "S"), "Value", "ephemeral"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "Delete"));
        Ok(Method(rs, "MoveFirst")); // consumes deleted row 99
        Assert.Equal([1, 2, 3], ReadAllIds(rs));
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(cn, "RollbackTrans"));
        Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal([1, 2, 3], ReadAllIds(rs));

        // 3. Outermost CommitTrans finalizes deletion tombstones so a later unrelated rollback cannot resurrect them.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(rs, "MoveFirst")); // ID=1
        Ok(Method(rs, "Delete"));
        Ok(Method(rs, "MoveNext")); // consumes ID=1
        Ok(Method(cn, "CommitTrans"));
        Assert.Equal([2, 3], ReadAllIds(rs));

        // Position on a live row (not EOF, which triggers Preserve-on-Abort truncation in r-ado-1b/txn-client-cache-rollback)
        // and verify a subsequent rollback does not resurrect the committed deletion.
        Ok(Method(rs, "MoveFirst"));
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "RollbackTrans"));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal([2, 3], ReadAllIds(rs));

        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void BugCrb055_Keyset_datetime2_bstr_guard_is_per_column_and_resets_on_rollback()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, Dt1 DATETIME2, Dt2 DATETIME2)"));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", AdUseServer));
        Ok(Method(rs, "Open", "SELECT ID, Dt1, Dt2 FROM T ORDER BY ID", cn, AdOpenKeyset, AdLockOptimistic, AdCmdText));

        // Setting Dt2 = Null must NOT clear Dt1's pending DATETIME2 BSTR guard.
        Ok(Method(rs, "AddNew"));
        Ok(Put(FieldObj(rs, "ID"), "Value", 1));
        Ok(Put(FieldObj(rs, "Dt1"), "Value", "2025-01-02 03:04:05"));
        Ok(Put(FieldObj(rs, "Dt2"), "Value", DbNull()));

        Failure commitFail = Fail(Method(rs, "Update"));
        Assert.Contains("NotModelled.AdoDateTime2Commit", commitFail.Description);

        // Clearing Dt1 itself to Null removes Dt1 from the guard set so Update now succeeds.
        Ok(Put(FieldObj(rs, "Dt1"), "Value", DbNull()));
        Ok(Method(rs, "Update"));

        // Outer RollbackTrans must clear pending DATETIME2 BSTR puts when EditFrame is dropped.
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(rs, "MoveFirst"));
        Ok(Put(FieldObj(rs, "Dt1"), "Value", "2025-01-02 03:04:05"));
        Ok(Method(cn, "RollbackTrans"));

        // After rollback, updating Dt2 = Null succeeds without any leftover DATETIME2 guard from the rolled-back edit.
        Ok(Method(rs, "MoveFirst"));
        Ok(Put(FieldObj(rs, "Dt2"), "Value", DbNull()));
        Ok(Method(rs, "Update"));

        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void BugCrb055_Keyset_tryseek_disposes_original_snapshot_on_row_move()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, S TEXT(50))"));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, S) VALUES (1, 'one')"));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, S) VALUES (2, 'two')"));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn1 = OpenAceConnection(path);
        AdoConnectionObject cn2 = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", AdUseServer));
        Ok(Method(rs, "Open", "SELECT ID, S FROM T ORDER BY ID", cn1, AdOpenKeyset, AdLockOptimistic, AdCmdText));

        // Trigger an optimistic write conflict on row 1 so _originalSnapshot is captured.
        Ok(Method(rs, "MoveFirst"));
        Ok(Put(FieldObj(rs, "S"), "Value", "mine"));
        Ok(Method(cn2, "Execute", "UPDATE T SET S = 'other' WHERE ID = 1"));
        Failure conflict = Fail(Method(rs, "Update"));
        Assert.Equal(unchecked((int)0x80040E21), conflict.Scode);
        Assert.Equal("other", TextValue(Ok(Get(FieldObj(rs, "S"), "OriginalValue"))));

        // Cancel edit and seek to row 2 -> OriginalValue must read row 2 ('two'), never stale row 1 snapshot.
        Ok(Method(rs, "CancelUpdate"));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal("two", TextValue(Ok(Get(FieldObj(rs, "S"), "OriginalValue"))));

        Ok(Method(rs, "Close"));
    }

    // -------------------------------------------------------------------------
    // BUG-CRB-055 #2: AdoFilterExpression non-finite Double / Single range and
    // doubled "" inside double-quoted literals refusal (W-09, R-ADO-1 ADO-VIEW)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb055_AdoFilter_rejects_nonfinite_and_single_overflow_and_refuses_doubled_double_quotes()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, F SINGLE, D DOUBLE, S TEXT(50))"));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, F, D, S) VALUES (1, 1.5, 2.5, 'alpha')"));
        Ok(Method(db, "Execute", "INSERT INTO T (ID, F, D, S) VALUES (2, 10.0, 20.0, '\"a\"b\"')"));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", AdUseClient));
        Ok(Method(rs, "Open", "SELECT ID, F, D, S FROM T ORDER BY ID", cn, AdOpenStatic, AdLockReadOnly, AdCmdText));

        // > 1e308 Double literal must be refused cleanly rather than parsed as +Infinity.
        Failure infDouble = Fail(Put(rs, "Filter", "D > 1e309"));
        Assert.Equal(FailureKind.NotImplemented, infDouble.Kind);

        // Out-of-Single-range literal (> float.MaxValue) and non-finite literal on R4 column must be refused.
        Failure overflowSingle = Fail(Put(rs, "Filter", "F > 1e40"));
        Assert.Equal(FailureKind.NotImplemented, overflowSingle.Kind);
        Failure infSingle = Fail(Put(rs, "Filter", "F > 1e309"));
        Assert.Equal(FailureKind.NotImplemented, infSingle.Kind);

        // Normal finite literals continue to work cleanly.
        Ok(Put(rs, "Filter", "D > 5.0"));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Put(rs, "Filter", "F < 5.0"));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));

        // evidence/r-ado-1b/view-filter-literals #155: S = "alpha" keeps outer quotes -> 0 rows against 'alpha'.
        Ok(Put(rs, "Filter", "S = \"alpha\""));
        Assert.Equal(0, Int32Value(Ok(Get(rs, "RecordCount"))));

        // Doubled "" inside a double-quoted literal has no retained ACE record -> refused honestly by name.
        Failure doubledQuote = Fail(Put(rs, "Filter", "S = \"a\"\"b\""));
        Assert.Equal(FailureKind.NotModelled, doubledQuote.Kind);
        Assert.Contains("NotModelled.AdoFilterDoubleQuotedEscape", doubledQuote.Description);

        Ok(Method(rs, "Close"));
    }

    // -------------------------------------------------------------------------
    // BUG-CRB-055 #3: AdoXmlPersistCodec OADate bounds and empty/unknown
    // <rs:insert>/<rs:delete> rejection (W-09, R-ADO-1 ADO-PERSIST)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb055_AdoXmlPersist_rejects_out_of_range_oadate_and_malformed_insert_delete_elements()
    {
        PersistedColumn[] dateCols = [new PersistedColumn("Dt", 7, 16, 0, 0, 0x10)];
        double[] outOfRangeDates = [double.NaN, double.PositiveInfinity, double.NegativeInfinity, -657435.0, 2958466.0, 2958465.9999999995];
        foreach (double badOa in outOfRangeDates)
        {
            using var row = new PersistedRow(
                ClientRowState.Clean,
                [OwnedVariant.FromDate(badOa)],
                [OwnedVariant.FromDate(badOa)],
                [false],
                0);
            using var data = new PersistedRecordsetData(dateCols, [row], null, false);
            _ = AdoXmlPersistCodec.Encode(data, out Failure? refusal);
            Assert.NotNull(refusal);
            Assert.StartsWith("NotModelled.AdoPersistXmlOutOfRangeDate", refusal!.Description, StringComparison.Ordinal);
        }

        // Valid OADate encodes and decodes cleanly.
        using (var okRow = new PersistedRow(
            ClientRowState.Clean,
            [OwnedVariant.FromDate(45292.0)],
            [OwnedVariant.FromDate(45292.0)],
            [false],
            0))
        using (var okData = new PersistedRecordsetData(dateCols, [okRow], null, false))
        {
            string xml = AdoXmlPersistCodec.Encode(okData, out Failure? okRefusal);
            Assert.Null(okRefusal);
            Assert.Contains("2024-01-01T00:00:00", xml, StringComparison.Ordinal);
        }

        // Empty or unknown-child <rs:insert> and <rs:delete> elements must fail cleanly with InvalidXmlMessage.
        const string header =
            "<xml xmlns:s='uuid:BDC6E3F0-6DA3-11d1-A2A3-00AA00C14882'\r\n" +
            "\txmlns:dt='uuid:C2F41010-65B3-11d1-A29F-00AA00C14882'\r\n" +
            "\txmlns:rs='urn:schemas-microsoft-com:rowset'\r\n" +
            "\txmlns:z='#RowsetSchema'>\r\n" +
            "<s:Schema id='RowsetSchema'>\r\n" +
            "\t<s:ElementType name='row' content='eltOnly' rs:updatable='true'>\r\n" +
            "\t\t<s:AttributeType name='ID' rs:number='1' rs:writeunknown='true'>\r\n" +
            "\t\t\t<s:datatype dt:type='int' dt:maxLength='4' rs:precision='10' rs:fixedlength='true'/>\r\n" +
            "\t\t</s:AttributeType>\r\n" +
            "\t\t<s:extends type='rs:rowbase'/>\r\n" +
            "\t</s:ElementType>\r\n" +
            "</s:Schema>\r\n<rs:data>\r\n";
        const string footer = "\r\n</rs:data>\r\n</xml>";

        string[] invalidBodies =
        [
            "<rs:insert/>",
            "<rs:delete/>",
            "<rs:insert><z:unexpected ID='1'/></rs:insert>",
            "<rs:delete><z:unexpected ID='1'/></rs:delete>",
            "<rs:insert><z:row ID='1'/><z:unexpected ID='2'/></rs:insert>",
        ];
        foreach (string body in invalidBodies)
        {
            byte[] payload = Encoding.UTF8.GetBytes(header + body + footer);
            bool ok = AdoXmlPersistCodec.TryDecode(payload, out PersistedRecordsetData? decoded, out Failure? err);
            Assert.False(ok);
            Assert.Null(decoded);
            Assert.NotNull(err);
            Assert.Equal(AdoPersistence.InvalidXmlMessage, err!.Description);
        }

        // Valid <rs:insert> and <rs:delete> with <z:row/> children still succeed.
        byte[] validPayload = Encoding.UTF8.GetBytes(
            header + "<rs:insert><z:row ID='10'/></rs:insert><rs:delete><z:row ID='20'/></rs:delete>" + footer);
        Assert.True(AdoXmlPersistCodec.TryDecode(validPayload, out PersistedRecordsetData? validDecoded, out Failure? validErr));
        Assert.Null(validErr);
        using (validDecoded!)
        {
            Assert.Equal(2, validDecoded!.Rows.Count);
            Assert.Equal(ClientRowState.New, validDecoded.Rows[0].State);
            Assert.Equal(ClientRowState.Deleted, validDecoded.Rows[1].State);
        }
    }

    // -------------------------------------------------------------------------
    // BUG-CRB-055 #4: StreamObject raw UTF-16LE lone-surrogate preservation and
    // WriteRawBytes signed-int overflow guard (I-02, II-02 §3, T-INT-35)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb055_AdoStream_preserves_lone_surrogates_and_guards_write_overflow()
    {
        const string loneSurrogates = "A\uD800B\uDC00C";
        byte[] expectedBytes =
        [
            0xFF, 0xFE,
            (byte)'A', 0x00,
            0x00, 0xD8,
            (byte)'B', 0x00,
            0x00, 0xDC,
            (byte)'C', 0x00,
        ];

        // 1. WriteText under Unicode preserves raw UTF-16LE code units without U+FFFD replacement.
        AdoStreamObject stream = CreateAdoStream();
        Ok(Put(stream, "Type", 2));
        Ok(Put(stream, "Charset", "Unicode"));
        Ok(Method(stream, "Open"));
        Ok(Method(stream, "WriteText", loneSurrogates, 0));

        Ok(Put(stream, "Position", 0));
        Assert.Equal(expectedBytes, stream.ReadRemainingRawBytes());
        Assert.Equal(loneSurrogates, TextValue(Ok(Method(stream, "ReadText"))));
        Ok(Method(stream, "Close"));

        // 2. WritePersistedUnicodeXml also preserves raw UTF-16LE code units.
        AdoStreamObject xmlStream = CreateAdoStream();
        xmlStream.WritePersistedUnicodeXml(loneSurrogates);
        Assert.Equal(expectedBytes, xmlStream.ReadRemainingRawBytes());
        Ok(Method(xmlStream, "Close"));

        // 3. TryWriteRawBytes guards _position + data.Length against signed int overflow without mutating state.
        AdoStreamObject overflowStream = CreateAdoStream();
        Ok(Put(overflowStream, "Type", 1));
        Ok(Method(overflowStream, "Open"));
        FieldInfo posField = typeof(AdoStreamObject).GetField("_position", BindingFlags.Instance | BindingFlags.NonPublic)!;
        posField.SetValue(overflowStream, int.MaxValue - 2);
        byte[] fourBytes = [1, 2, 3, 4];
        Assert.False(overflowStream.TryWriteRawBytes(fourBytes));
        Assert.Equal(int.MaxValue - 2, (int)posField.GetValue(overflowStream)!);
        Assert.Equal(0, Int32Value(Ok(Get(overflowStream, "Size"))));
        Ok(Method(overflowStream, "Close"));
    }

    // -------------------------------------------------------------------------
    // BUG-CRB-056 #1: ComplexChildRecordset ByRef bookmarks, negative/OOB
    // bounds, and SaveToFile/LoadFromFile error handling (W-08, R-COMPLEX-1)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb056_ComplexChild_supports_byref_bookmarks_and_handles_file_io_errors_cleanly()
    {
        string dbPath = TempPath(".accdb");
        string tempDir = CreateTempDir("calcdb-w114-att-");
        string srcA = Path.Combine(tempDir, "alpha.txt");
        string srcB = Path.Combine(tempDir, "beta.txt");
        File.WriteAllText(srcA, "payload-A");
        File.WriteAllText(srcB, "payload-B");

        DatabaseObject dbInit = CreateDaoDatabase(dbPath);
        Ok(Method(dbInit, "Execute", "CREATE TABLE Docs (ID LONG PRIMARY KEY)"));
        Ok(Method(dbInit, "Close"));

        DatabaseObject db = OpenDaoPath(dbPath);
        DispatchObject docsTdf = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "Docs");
        DispatchObject docsFields = Recover<DispatchObject>(Ok(Get(docsTdf, "Fields")));
        Ok(Method(docsFields, "Append", Recover<DispatchObject>(Ok(Method(docsTdf, "CreateField", "Files", 101)))));

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "Docs", DbOpenDynaset)));
        Ok(Method(rs, "AddNew"));
        Ok(Put(FieldObj(rs, "ID"), "Value", 1));
        DispatchObject child = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Files"), "Value")));
        Ok(Method(child, "AddNew"));
        Ok(Method(FieldObj(child, "FileData"), "LoadFromFile", srcA));
        Ok(Method(child, "Update"));
        Ok(Method(child, "AddNew"));
        Ok(Method(FieldObj(child, "FileData"), "LoadFromFile", srcB));
        Ok(Method(child, "Update"));
        Ok(Method(rs, "Update"));
        Ok(Method(rs, "MoveFirst"));

        DispatchObject child2 = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Files"), "Value")));
        Ok(Method(child2, "MoveFirst"));
        byte[] bm0 = ReadBookmarkBytes(Ok(Get(child2, "Bookmark")));
        Ok(Method(child2, "MoveNext"));
        byte[] bm1 = ReadBookmarkBytes(Ok(Get(child2, "Bookmark")));
        Assert.Equal("beta.txt", TextValue(Ok(Get(FieldObj(child2, "FileName"), "Value"))));

        // 1. VT_BYREF | VT_ARRAY | VT_UI1 (VBA Byte() ByRef) bookmark put navigates to row 0.
        nint psa0 = AllocSafeArrayFromBytes(bm0);
        try
        {
            NativeVariant byRefArr = new()
            {
                Vt = (ushort)(VarType.ByRef | VarType.Array | VarType.UI1),
                Pointer = (nint)(&psa0),
            };
            MemberDecl bmPut = child2.Declaration.Member("Bookmark", InvokeKind.PropertyPut);
            Ok(child2.Run(bmPut, [(nint)(&byRefArr)]));
            Assert.Equal("alpha.txt", TextValue(Ok(Get(FieldObj(child2, "FileName"), "Value"))));
        }
        finally
        {
            OwnedVariant.TakeArray(psa0, VarType.UI1).Dispose();
        }

        // 2. VT_BYREF | VT_VARIANT wrapping VT_ARRAY | VT_UI1 (VBA Variant ByRef) navigates to row 1.
        nint psa1 = AllocSafeArrayFromBytes(bm1);
        try
        {
            NativeVariant inner = new()
            {
                Vt = (ushort)(VarType.Array | VarType.UI1),
                Pointer = psa1,
            };
            NativeVariant byRefVar = new()
            {
                Vt = (ushort)(VarType.ByRef | VarType.Variant),
                Pointer = (nint)(&inner),
            };
            MemberDecl bmPut = child2.Declaration.Member("Bookmark", InvokeKind.PropertyPut);
            Ok(child2.Run(bmPut, [(nint)(&byRefVar)]));
            Assert.Equal("beta.txt", TextValue(Ok(Get(FieldObj(child2, "FileName"), "Value"))));
        }
        finally
        {
            OwnedVariant.TakeArray(psa1, VarType.UI1).Dispose();
        }

        // 3. Invalid bookmark bytes -> DAO 3159; out-of-range bookmark ordinal -> DAO 3001.
        Failure invalidBm = Fail(Put(child2, "Bookmark", new byte[] { 0, 0, 0, 0 }));
        Assert.Equal(3159, invalidBm.Number);

        uint bm0Num = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bm0);
        byte[] oobBm = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(oobBm, bm0Num + 10u);
        Failure oobFail = Fail(Put(child2, "Bookmark", oobBm));
        Assert.Equal(3001, oobFail.Number);

        // Restore position to row 0 before SaveToFile checks.
        Ok(Method(child2, "MoveFirst"));
        string existingFile = Path.Combine(tempDir, "already-exists.txt");
        File.WriteAllText(existingFile, "keep-me");
        Failure existsFail = Fail(Method(FieldObj(child2, "FileData"), "SaveToFile", existingFile));
        Assert.Equal(unchecked((int)0x800A0EFF), existsFail.Scode);
        Assert.Equal("keep-me", File.ReadAllText(existingFile));

        // SaveToFile into a missing parent directory fails cleanly as NotModelled.AttachmentFileIo (no unhandled exception).
        string missingDirTarget = Path.Combine(tempDir, "no-such-subdir", "out.txt");
        Failure ioFail = Fail(Method(FieldObj(child2, "FileData"), "SaveToFile", missingDirTarget));
        Assert.Equal(FailureKind.NotModelled, ioFail.Kind);
        Assert.Contains("NotModelled.AttachmentFileIo", ioFail.Description);

        // LoadFromFile with a missing file fails DAO 3024 cleanly.
        Ok(Method(rs, "Edit"));
        DispatchObject childEdit = Recover<DispatchObject>(Ok(Get(FieldObj(rs, "Files"), "Value")));
        Ok(Method(childEdit, "AddNew"));
        Failure missingSrc = Fail(Method(FieldObj(childEdit, "FileData"), "LoadFromFile", Path.Combine(tempDir, "does-not-exist.bin")));
        Assert.Equal(3024, missingSrc.Number);
        Ok(Method(childEdit, "CancelUpdate"));
        Ok(Method(rs, "CancelUpdate"));
    }

    // -------------------------------------------------------------------------
    // BUG-CRB-056 #2: Draft Relation/Index/Field collection dispatch, 3420
    // invalidation on Database.Close, and TableDef.Attach col.Ordinal (W-07/W-08)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb056_DaoDraft_relation_index_field_dispatch_3420_and_attach_ordinal()
    {
        // 1. Draft Relation: Fields("ID") / Fields(0) indexed get, _NewEnum, Delete refusal, and 3420 after db.Close.
        string path1 = TempPath(".accdb");
        DatabaseObject db1 = CreateDaoDatabase(path1);
        DispatchObject rel = Recover<DispatchObject>(Ok(Method(db1, "CreateRelation", "Rel1", "Parent", "Child")));
        DispatchObject rf = Recover<DispatchObject>(Ok(Method(rel, "CreateField", "ID")));
        Ok(Put(rf, "ForeignName", "ParentID"));
        DispatchObject relFields = Recover<DispatchObject>(Ok(Get(rel, "Fields")));
        Ok(Method(relFields, "Append", rf));

        // NewRelationObject.IsCollectionPropertyGet("Fields") enables indexed dispatch via Get(rel, "Fields", ...),
        // and NewRelationFieldsObject.Item supports lookup by name and ordinal.
        DispatchObject byName = Item(relFields, "ID");
        Assert.Equal("ParentID", TextValue(Ok(Get(byName, "ForeignName"))));
        DispatchObject byIdx = Item(relFields, 0);
        Assert.Equal("ID", TextValue(Ok(Get(byIdx, "Name"))));
        Assert.Equal(3265, Fail(Get(relFields, "Item", "Missing")).Number);

        // NewRelationObject indexed collection get through IDispatch (rel.Fields("ID")).
        DispatchObject viaIndexed = InvokeCollectionGet(rel, "Fields", "ID");
        Assert.Equal("ParentID", TextValue(Ok(Get(viaIndexed, "ForeignName"))));

        // _NewEnum enumerates the draft Relation's Fields.
        CallResult enumRes = Ok(Method(relFields, "_NewEnum"));
        Assert.NotNull(enumRes.Value);
        Assert.Equal(VarType.Unknown, enumRes.Value!.Type);
        Assert.NotEqual(0, enumRes.Value.Pointer->Pointer);
        enumRes.Value.Dispose();

        // Delete on draft Relation.Fields is honestly refused by name.
        Failure delRefusal = Fail(Method(relFields, "Delete", "ID"));
        Assert.Equal(FailureKind.NotModelled, delRefusal.Kind);
        Assert.Contains("NotModelled.DraftRelationFieldsDelete", delRefusal.Description);

        // Closing db1 invalidates draft Relation, Relation.Fields, AND NewRelationFieldObject with DAO 3420.
        Ok(Method(db1, "Close"));
        Assert.Equal(3420, Fail(Get(rel, "Name")).Number);
        Assert.Equal(3420, Fail(Get(relFields, "Count")).Number);
        Assert.Equal(3420, Fail(Get(rf, "Name")).Number);
        Assert.Equal(3420, Fail(Get(rf, "ForeignName")).Number);
        Assert.Equal(3420, Fail(Put(rf, "Name", "X")).Number);
        Assert.Equal(3420, Fail(Put(rf, "ForeignName", "Y")).Number);

        // 2. Draft TableDef with appended draft Field & draft Index: closing db BEFORE TableDefs.Append propagates 3420.
        string path2 = TempPath(".accdb");
        DatabaseObject db2 = CreateDaoDatabase(path2);
        DispatchObject td2 = Recover<DispatchObject>(Ok(Method(db2, "CreateTableDef", "DraftT")));
        DispatchObject df2 = Recover<DispatchObject>(Ok(Method(td2, "CreateField", "ID", 4)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td2, "Fields"))), "Append", df2));
        DispatchObject dx2 = Recover<DispatchObject>(Ok(Method(td2, "CreateIndex", "PK")));
        DispatchObject ixf2 = Recover<DispatchObject>(Ok(Method(dx2, "CreateField", "ID")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dx2, "Fields"))), "Append", ixf2));
        Ok(Method(Recover<DispatchObject>(Ok(Get(td2, "Indexes"))), "Append", dx2));

        Ok(Method(db2, "Close"));
        Assert.Equal(3420, Fail(Get(dx2, "Name")).Number);
        Assert.Equal(3420, Fail(Get(dx2, "Unique")).Number);
        Assert.Equal(3420, Fail(Put(dx2, "Unique", true)).Number);
        Assert.Equal(3420, Fail(Get(ixf2, "Name")).Number);
        Assert.Equal(3420, Fail(Get(df2, "Name")).Number);
        Assert.Equal(3420, Fail(Get(df2, "Type")).Number);
        Assert.Equal(3420, Fail(Get(df2, "Size")).Number);

        // 3. TableDefs.Append attaches draft fields using col.Ordinal.
        string path3 = TempPath(".accdb");
        DatabaseObject db3Init = CreateDaoDatabase(path3);
        Ok(Method(db3Init, "Close"));

        DatabaseObject db3 = OpenDaoPath(path3);
        NewTableDefObject td3 = Recover<NewTableDefObject>(Ok(Method(db3, "CreateTableDef", "AttachedT")));
        NewFieldObject fA = Recover<NewFieldObject>(Ok(Method(td3, "CreateField", "ID", 4)));
        NewFieldObject fB = Recover<NewFieldObject>(Ok(Method(td3, "CreateField", "Code", 10, 20)));
        NewFieldObject fC = Recover<NewFieldObject>(Ok(Method(td3, "CreateField", "Note", 10, 40)));
        DispatchObject td3Fields = Recover<DispatchObject>(Ok(Get(td3, "Fields")));
        Ok(Method(td3Fields, "Append", fA));
        Ok(Method(td3Fields, "Append", fB));
        Ok(Method(td3Fields, "Append", fC));
        Ok(Method(Recover<DispatchObject>(Ok(Get(db3, "TableDefs"))), "Append", td3));

        Assert.NotNull(fA.AttachedField);
        Assert.NotNull(fB.AttachedField);
        Assert.NotNull(fC.AttachedField);
        Assert.Equal(fA.AttachedField!.Column.Ordinal, fA.AttachedField.Ordinal);
        Assert.Equal(fB.AttachedField!.Column.Ordinal, fB.AttachedField.Ordinal);
        Assert.Equal(fC.AttachedField!.Column.Ordinal, fC.AttachedField.Ordinal);
    }

    private DispatchObject InvokeCollectionGet(DispatchObject target, string propertyName, object indexArg)
    {
        nint disp;
        Assert.Equal(HResults.S_OK, target.QueryInterface(ComIids.IDispatch, &disp));
        try
        {
            MemberDecl prop = target.Declaration.Member(propertyName, InvokeKind.PropertyGet);
            NativeVariant* argPtr = (NativeVariant*)AllocArg(indexArg);
            NativeVariant argVal = *argPtr;
            DispParams dp = new() { Rgvarg = &argVal, CArgs = 1 };
            NativeVariant result = default;
            ExcepInfo excep = default;
            uint argErr = 0;
            const ushort DispatchPropertyGet = 2;
            int hr = InvokeRawDispatch(disp, prop.MemberId, DispatchPropertyGet, &dp, &result, &excep, &argErr);
            Assert.Equal(HResults.S_OK, hr);
            Assert.Equal(VarType.Dispatch, (VarType)result.Vt);
            TrackHeld(result.Pointer);
            return ComObject.Recover<DispatchObject>(result.Pointer);
        }
        finally
        {
            Marshal.Release(disp);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispParams
    {
        public NativeVariant* Rgvarg;
        public int* RgdispidNamedArgs;
        public uint CArgs;
        public uint CNamedArgs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExcepInfo
    {
        public ushort WCode;
        public ushort WReserved;
        public nint BstrSource;
        public nint BstrDescription;
        public nint BstrHelpFile;
        public uint DwHelpContext;
        public nint PvReserved;
        public nint PfnDeferredFillIn;
        public int Scode;
    }

    private static int InvokeRawDispatch(nint disp, int dispId, ushort flags, DispParams* dp, NativeVariant* result, ExcepInfo* excep, uint* argErr)
    {
        nint* vtbl = *(nint**)disp;
        var invoke = (delegate* unmanaged[Stdcall]<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)vtbl[6];
        Guid iidNull = Guid.Empty;
        return invoke(disp, dispId, &iidNull, 1033u, flags, dp, result, excep, argErr);
    }

    private static byte[] ReadBookmarkBytes(CallResult result)
    {
        Assert.Null(result.Failure);
        Assert.NotNull(result.Value);
        NativeVariant* v = result.Value!.Pointer;
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), v->Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v->Pointer);
        byte[] bytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v->Pointer, shape[0].Lower), shape[0].Count).ToArray();
        result.Value.Dispose();
        return bytes;
    }

    private static nint AllocSafeArrayFromBytes(byte[] bytes)
    {
        nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
        return psa;
    }
}
