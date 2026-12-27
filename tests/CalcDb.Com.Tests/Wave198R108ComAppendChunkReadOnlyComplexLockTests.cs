using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Runtime.InteropServices;
using System.Text.Json;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 198 Track 2 COM regression tests replaying sealed ACE 16 records from <c>r-q108-ready-gate</c>:
/// <list type="number">
/// <item><c>evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb</c> (<c>1f936240d0.a1</c> Part A,
/// calls 28–169 ACCDB &amp; 302–443 Jet 4 MDB): ADO <c>Field.AppendChunk</c> argument matrix across server keyset
/// (<c>2, 1, 3</c>) and client batch (<c>3, 3, 4</c>) on <c>LongBinary</c> and <c>Memo</c>, plus named refusals on
/// unrecorded argument shapes.</item>
/// <item><c>evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb</c> (<c>1f936240d0.a1</c> Part B,
/// calls 176–273 ACCDB &amp; 450–547 Jet 4 MDB): DAO read-only alone (<c>Database.Execute</c> &amp; saved
/// <c>QueryDef.Execute</c>), DAO read-only beside writable (<c>InheritedWritable</c>), and ADO <c>Mode=adModeRead</c>
/// alone and beside a writable connection (<c>INSERT</c>/<c>UPDATE</c>/<c>Command</c> text &amp; stored proc <c>0x80004005</c>
/// / <c>5003073</c>; <c>CREATE TABLE</c> <c>0x80040E09</c> / <c>5003027</c>).</item>
/// <item><c>evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb</c> (<c>1e75b79cd3.a1</c>
/// Part B calls 573–689 &amp; Part C calls a:1003–1041, b:4–15): <c>ComplexChildRecordsetObject.GetRows</c> across
/// <c>Snapshot(4)</c>, <c>Dynaset(2)</c>, and <c>Table(1)</c> parents for <c>dbComplexLong(104)</c>,
/// <c>dbComplexText(109)</c>, and 6-column <c>Attachment(101)</c>, plus Wave 7 locking discriminators #1 (same-page
/// sibling <c>UPDATE</c> fails <c>3260</c> under pessimistic <c>Edit</c>) and #2 (already-open <c>Dynaset</c>
/// <c>AddNew()</c> refreshes AutoNumber counter to <c>ID=5</c> after peer insert without <c>Rollback</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave198R108ComAppendChunkReadOnlyComplexLockTests : ComManagedTestBase
{
    private const int HResultAdoWrongArg = unchecked((int)0x800A0BB9);
    private const int HResultFail = unchecked((int)0x80004005);
    private const int HResultPermissionDenied = unchecked((int)0x80040E09);
    private static readonly Guid AdoFieldIid = new("00001569-0000-0010-8000-00AA006D2EA4");
    private static readonly Guid IidCommand = new("0C733A63-2A1C-11CE-ADE5-00AA0044773D");

    // =========================================================================
    // 1. Cluster 1: ADO Field.AppendChunk matrix (1f936240d0.a1 Part A, ACCDB & MDB)
    // =========================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ado_Field_AppendChunk_matrix_matches_r_q108_server_keyset_and_client_batch(bool isMdb)
    {
        // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1):
        // Part A ACCDB calls 28-169, Jet 4 MDB calls 302-443.
        string path = TempPath(isMdb ? ".mdb" : ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject seedDb = CreateDaoPath(path, isMdb ? DbVersion40 : DbVersion120, eng);
        try
        {
            Ok(Method(seedDb, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B LONGBINARY, M MEMO)", 128));
        }
        finally
        {
            Ok(Method(seedDb, "Close"));
        }

        ConnectionObject cn = OpenAce(path);
        try
        {
            // ---- Server Keyset (2, 1, 3) ----
            AdoRecordsetObject rk = CreateAdoRecordset();
            Ok(Put(rk, "CursorLocation", 2));
            Ok(Method(rk, "Open", "SELECT ID, B, M FROM T ORDER BY ID", cn, 1, 3, 1));
            try
            {
                DispatchObject rkf = Recover<DispatchObject>(Ok(Get(rk, "Fields")));
                AdoFieldObject rkId = Recover<AdoFieldObject>(Ok(Get(rkf, "Item", "ID")));
                AdoFieldObject rkB = Recover<AdoFieldObject>(Ok(Get(rkf, "Item", "B")));
                AdoFieldObject rkM = Recover<AdoFieldObject>(Ok(Get(rkf, "Item", "M")));

                // Row 1: multi-chunk VT_UI1 & multi-chunk BSTR (calls 35-47 / 309-321).
                Ok(Method(rk, "AddNew"));
                Ok(Put(rkId, "Value", 1));
                Ok(Method(rkB, "AppendChunk", new byte[] { 0x01, 0x02, 0x03 }));
                Ok(Method(rkB, "AppendChunk", new byte[] { 0x04, 0x05, 0x06, 0x07 }));
                Ok(Method(rkM, "AppendChunk", "Hello "));
                Ok(Method(rkM, "AppendChunk", "World"));
                Ok(Method(rk, "Update"));
                Assert.Equal(7, Int32Value(Ok(Get(rkB, "ActualSize"))));
                Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, BytesValue(Ok(Method(rkB, "GetChunk", 4))));
                Assert.Equal(new byte[] { 0x05, 0x06, 0x07 }, BytesValue(Ok(Method(rkB, "GetChunk", 10))));
                Assert.Equal(22, Int32Value(Ok(Get(rkM, "ActualSize"))));
                Assert.Equal("Hello ", TextValue(Ok(Method(rkM, "GetChunk", 6))));
                Assert.Equal("World", TextValue(Ok(Method(rkM, "GetChunk", 10))));

                // Row 2: BSTR "ABCD" (8 B) on LongBinary & 1-char BSTR "X" (2 B) on Memo (calls 48-56 / 322-330).
                Ok(Method(rk, "AddNew"));
                Ok(Put(rkId, "Value", 2));
                Ok(Method(rkB, "AppendChunk", "ABCD"));
                Ok(Method(rkM, "AppendChunk", "X"));
                Ok(Method(rk, "Update"));
                Assert.Equal(8, Int32Value(Ok(Get(rkB, "ActualSize"))));
                Assert.Equal(new byte[] { 0x41, 0x00, 0x42, 0x00, 0x43, 0x00, 0x44, 0x00 }, BytesValue(Ok(Method(rkB, "GetChunk", 16))));
                Assert.Equal(2, Int32Value(Ok(Get(rkM, "ActualSize"))));
                Assert.Equal("X", TextValue(Ok(Method(rkM, "GetChunk", 16))));

                // Row 3: odd char-len BSTR "ABC" (6 B) on LongBinary & even VT_UI1 (41004200 -> "AB") on Memo (calls 57-65 / 331-339).
                Ok(Method(rk, "AddNew"));
                Ok(Put(rkId, "Value", 3));
                Ok(Method(rkB, "AppendChunk", "ABC"));
                Ok(Method(rkM, "AppendChunk", new byte[] { 0x41, 0x00, 0x42, 0x00 }));
                Ok(Method(rk, "Update"));
                Assert.Equal(6, Int32Value(Ok(Get(rkB, "ActualSize"))));
                Assert.Equal(new byte[] { 0x41, 0x00, 0x42, 0x00, 0x43, 0x00 }, BytesValue(Ok(Method(rkB, "GetChunk", 16))));
                Assert.Equal(4, Int32Value(Ok(Get(rkM, "ActualSize"))));
                Assert.Equal("AB", TextValue(Ok(Method(rkM, "GetChunk", 16))));

                // Row 4: odd 3-byte BSTR (414243 -> 4142) on LongBinary & odd 3-byte VT_UI1 on Memo -> 0x80004005 Provider (calls 66-74 / 340-348).
                Ok(Method(rk, "AddNew"));
                Ok(Put(rkId, "Value", 4));
                nint oddBstr = AllocRawByteBstr([0x41, 0x42, 0x43]);
                try
                {
                    NativeVariant oddVar = new() { Vt = (ushort)VarType.Bstr, Pointer = oddBstr };
                    Assert.Equal(HResults.S_OK, InvokeAppendChunkRaw(rkB, &oddVar, 1).Hr);
                }
                finally
                {
                    Marshal.FreeBSTR(oddBstr);
                }
                Failure oddMemo = Fail(Method(rkM, "AppendChunk", new byte[] { 0x41, 0x00, 0x42 }));
                Assert.Equal(HResultFail, oddMemo.Scode);
                Assert.Equal("Provider", oddMemo.Source);
                Assert.Equal("Unspecified error", oddMemo.Description);
                Assert.Equal(1240640, oddMemo.HelpContext);
                Assert.True(oddMemo.PublishesErrorInfo);
                Assert.Equal(AdoFieldIid, oddMemo.ErrorInfoIid);
                Ok(Method(rk, "Update"));
                Assert.Equal(2, Int32Value(Ok(Get(rkB, "ActualSize"))));
                Assert.Equal(new byte[] { 0x41, 0x42 }, BytesValue(Ok(Method(rkB, "GetChunk", 16))));
                Assert.Equal(0, Int32Value(Ok(Get(rkM, "ActualSize"))));
                AssertIsNull(Ok(Method(rkM, "GetChunk", 16)));

                // Row 5: VT_NULL -> LongBinary NULL, Memo "" (empty string, NOT NULL) (calls 75-83 / 349-357).
                Ok(Method(rk, "AddNew"));
                Ok(Put(rkId, "Value", 5));
                Ok(Method(rkB, "AppendChunk", DbNull()));
                Ok(Method(rkM, "AppendChunk", DbNull()));
                Ok(Method(rk, "Update"));
                Assert.Equal(0, Int32Value(Ok(Get(rkB, "ActualSize"))));
                AssertIsNull(Ok(Get(rkB, "Value")));
                Assert.Equal(0, Int32Value(Ok(Get(rkM, "ActualSize"))));
                Assert.Equal("", TextValue(Ok(Get(rkM, "Value"))));

                // Row 6: BSTR "" -> BOTH LongBinary and Memo store VT_NULL (calls 84-92 / 358-366).
                Ok(Method(rk, "AddNew"));
                Ok(Put(rkId, "Value", 6));
                Ok(Method(rkB, "AppendChunk", ""));
                Ok(Method(rkM, "AppendChunk", ""));
                Ok(Method(rk, "Update"));
                Assert.Equal(0, Int32Value(Ok(Get(rkB, "ActualSize"))));
                AssertIsNull(Ok(Get(rkB, "Value")));
                Assert.Equal(0, Int32Value(Ok(Get(rkM, "ActualSize"))));
                AssertIsNull(Ok(Get(rkM, "Value")));

                // Row 7: VT_EMPTY -> 0x800A0BB9 ADODB.Field without poisoning AddNew (calls 93-101 / 367-375).
                Ok(Method(rk, "AddNew"));
                Ok(Put(rkId, "Value", 7));
                NativeVariant emptyArg = default;
                AssertAdoWrongArgRaw(InvokeAppendChunkRaw(rkB, &emptyArg, 1));
                AssertAdoWrongArgRaw(InvokeAppendChunkRaw(rkM, &emptyArg, 1));
                Ok(Method(rk, "Update"));
                Assert.Equal(0, Int32Value(Ok(Get(rkB, "ActualSize"))));
                AssertIsNull(Ok(Get(rkB, "Value")));
                Assert.Equal(0, Int32Value(Ok(Get(rkM, "ActualSize"))));
                AssertIsNull(Ok(Get(rkM, "Value")));

                // Row 8: VT_I4 -> 0x800A0BB9 ADODB.Field without poisoning AddNew (calls 102-110 / 376-384).
                Ok(Method(rk, "AddNew"));
                Ok(Put(rkId, "Value", 8));
                AssertAdoWrongArg(Fail(Method(rkB, "AppendChunk", 12345)));
                AssertAdoWrongArg(Fail(Method(rkM, "AppendChunk", 42)));
                Ok(Method(rk, "Update"));
                Assert.Equal(0, Int32Value(Ok(Get(rkB, "ActualSize"))));
                AssertIsNull(Ok(Get(rkB, "Value")));
                Assert.Equal(0, Int32Value(Ok(Get(rkM, "ActualSize"))));
                AssertIsNull(Ok(Get(rkM, "Value")));

                // Row 9: 0-arg and VT_ERROR(DISP_E_PARAMNOTFOUND) -> raw 0x8002000E (calls 111-117 / 385-391).
                Ok(Method(rk, "AddNew"));
                Ok(Put(rkId, "Value", 9));
                NativeVariant missingArg = new() { Vt = (ushort)VarType.Error, Int64 = HResults.DISP_E_PARAMNOTFOUND };
                AssertRawBadParamCount(InvokeAppendChunkRaw(rkB, null, 0));
                AssertRawBadParamCount(InvokeAppendChunkRaw(rkB, &missingArg, 1));
                AssertRawBadParamCount(InvokeAppendChunkRaw(rkM, null, 0));
                AssertRawBadParamCount(InvokeAppendChunkRaw(rkM, &missingArg, 1));

                // Negative boundaries: unrecorded VarType, 1-byte BSTR, 2D array, non-zero lower bound -> NotModelled.AdoFieldAppendChunkArg.
                AssertNotModelled(Method(rkB, "AppendChunk", 3.14), "NotModelled.AdoFieldAppendChunkArg");
                AssertNotModelled(Method(rkM, "AppendChunk", Array.Empty<byte>()), "NotModelled.AdoFieldAppendChunkArg");
                nint oneByteBstr = AllocRawByteBstr([0x41]);
                try
                {
                    NativeVariant oneVar = new() { Vt = (ushort)VarType.Bstr, Pointer = oneByteBstr };
                    Assert.Contains("NotModelled.AdoFieldAppendChunkArg", InvokeAppendChunkRaw(rkB, &oneVar, 1).ExcepDescription);
                }
                finally
                {
                    Marshal.FreeBSTR(oneByteBstr);
                }
                using OwnedVariant twoDOwned = OwnedVariant.TakeArray(SafeArrays.Create(VarType.UI1, (0, 2), (0, 2)), VarType.UI1);
                Assert.Contains("NotModelled.AdoFieldAppendChunkArg", InvokeAppendChunkRaw(rkB, twoDOwned.Pointer, 1).ExcepDescription);

                using OwnedVariant nzOwned = OwnedVariant.TakeArray(SafeArrays.Create(VarType.UI1, (1, 2)), VarType.UI1);
                Assert.Contains("NotModelled.AdoFieldAppendChunkArg", InvokeAppendChunkRaw(rkB, nzOwned.Pointer, 1).ExcepDescription);
                Ok(Method(rk, "CancelUpdate"));
                Ok(Method(rk, "Close"));
            }
            finally
            {
                _ = Method(rk, "Close");
            }

            // ---- Client Batch (3, 3, 4) ----
            AdoRecordsetObject rc = CreateAdoRecordset();
            Ok(Put(rc, "CursorLocation", 3));
            Ok(Method(rc, "Open", "SELECT ID, B, M FROM T ORDER BY ID", cn, 3, 4, 1));
            try
            {
                DispatchObject rcf = Recover<DispatchObject>(Ok(Get(rc, "Fields")));
                AdoFieldObject rcId = Recover<AdoFieldObject>(Ok(Get(rcf, "Item", "ID")));
                AdoFieldObject rcB = Recover<AdoFieldObject>(Ok(Get(rcf, "Item", "B")));
                AdoFieldObject rcM = Recover<AdoFieldObject>(Ok(Get(rcf, "Item", "M")));

                // Row 20: multi-chunk VT_UI1 & multi-chunk BSTR -> Update -> UpdateBatch -> ActualSize & GetChunk (calls 131-142 / 405-416).
                Ok(Method(rc, "AddNew"));
                Ok(Put(rcId, "Value", 20));
                Ok(Method(rcB, "AppendChunk", new byte[] { 0xAA, 0x55 }));
                Ok(Method(rcB, "AppendChunk", new byte[] { 0xCC, 0xDD }));
                Ok(Method(rcM, "AppendChunk", "Cli "));
                Ok(Method(rcM, "AppendChunk", "Batch"));
                Ok(Method(rc, "Update"));
                Ok(Method(rc, "UpdateBatch"));
                Assert.Equal(4, Int32Value(Ok(Get(rcB, "ActualSize"))));
                Assert.Equal(new byte[] { 0xAA, 0x55, 0xCC, 0xDD }, BytesValue(Ok(Method(rcB, "GetChunk", 16))));
                Assert.Equal(18, Int32Value(Ok(Get(rcM, "ActualSize"))));
                Assert.Equal("Cli Batch", TextValue(Ok(Method(rcM, "GetChunk", 16))));

                // Row 21: BSTR "ABCD" on LongBinary & even VT_UI1 (41004200 -> "AB") on Memo -> Update -> UpdateBatch -> Value (calls 143-152 / 417-426).
                Ok(Method(rc, "AddNew"));
                Ok(Put(rcId, "Value", 21));
                Ok(Method(rcB, "AppendChunk", "ABCD"));
                Ok(Method(rcM, "AppendChunk", new byte[] { 0x41, 0x00, 0x42, 0x00 }));
                Ok(Method(rc, "Update"));
                Ok(Method(rc, "UpdateBatch"));
                Assert.Equal(8, Int32Value(Ok(Get(rcB, "ActualSize"))));
                Assert.Equal(new byte[] { 0x41, 0x00, 0x42, 0x00, 0x43, 0x00, 0x44, 0x00 }, BytesValue(Ok(Get(rcB, "Value"))));
                Assert.Equal(4, Int32Value(Ok(Get(rcM, "ActualSize"))));
                Assert.Equal("AB", TextValue(Ok(Get(rcM, "Value"))));

                // Row 22: BSTR "ABC" on LongBinary, odd 3-byte VT_UI1 on Memo -> hr=0 on Client Batch!,
                // VT_I4 -> 0x800A0BB9, VT_NULL -> hr=0, 0-arg & Missing -> 0x8002000E, CancelBatch (calls 153-163 / 427-437).
                Ok(Method(rc, "AddNew"));
                Ok(Put(rcId, "Value", 22));
                Ok(Method(rcB, "AppendChunk", "ABC"));
                Ok(Method(rcM, "AppendChunk", new byte[] { 0x41, 0x00, 0x42 }));
                AssertAdoWrongArg(Fail(Method(rcB, "AppendChunk", 12345)));
                AssertAdoWrongArg(Fail(Method(rcM, "AppendChunk", 42)));
                // Reading odd-byte UI1 Memo before reset/cancel stays refused by name.
                AssertNotModelled(Get(rcM, "Value"), "NotModelled.AdoFieldAppendChunkArg");
                Ok(Method(rcB, "AppendChunk", DbNull()));
                Ok(Method(rcM, "AppendChunk", DbNull()));
                // Post-VT_NULL readback and chaining on Client Batch stay refused by name (Gate 4 Major #2).
                AssertNotModelled(Get(rcB, "Value"), "NotModelled.AdoFieldAppendChunkArg");
                AssertNotModelled(Get(rcM, "Value"), "NotModelled.AdoFieldAppendChunkArg");
                AssertNotModelled(Method(rcB, "AppendChunk", new byte[] { 0x01 }), "NotModelled.AdoFieldAppendChunkAfterNull");
                AssertNotModelled(Method(rcM, "AppendChunk", "x"), "NotModelled.AdoFieldAppendChunkAfterNull");
                NativeVariant missingArg = new() { Vt = (ushort)VarType.Error, Int64 = HResults.DISP_E_PARAMNOTFOUND };
                AssertRawBadParamCount(InvokeAppendChunkRaw(rcB, null, 0));
                AssertRawBadParamCount(InvokeAppendChunkRaw(rcB, &missingArg, 1));
                Ok(Method(rc, "CancelBatch"));
                Ok(Method(rc, "Close"));
            }
            finally
            {
                _ = Method(rc, "Close");
            }
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }

        AssertTableTRowsMatchKeptSnapshot(path, isMdb ? "hm1" : "ha1");

        // Negative boundaries for server keyset Memo odd-byte UI1 failure and truly-NULL Memo GetChunk:
        ConnectionObject cnNeg = OpenAce(path);
        try
        {
            AdoRecordsetObject rkNeg = CreateAdoRecordset();
            Ok(Put(rkNeg, "CursorLocation", 2));
            Ok(Method(rkNeg, "Open", "SELECT ID, B, M FROM T ORDER BY ID", cnNeg, 1, 3, 1));
            try
            {
                DispatchObject flds = Recover<DispatchObject>(Ok(Get(rkNeg, "Fields")));
                AdoFieldObject fId = Recover<AdoFieldObject>(Ok(Get(flds, "Item", "ID")));
                AdoFieldObject fB = Recover<AdoFieldObject>(Ok(Get(flds, "Item", "B")));
                AdoFieldObject fM = Recover<AdoFieldObject>(Ok(Get(flds, "Item", "M")));

                // Move to row 4 (ID=4, M=""): GetChunk on empty Memo without prior OLE GetChunk refuses AdoGetChunkMemoFirstOnRow;
                // after OLE GetChunk, first Memo GetChunk returns VT_NULL, and a second GetChunk refuses AdoGetChunkMemoFullOrOverread.
                while (Int32Value(Ok(Get(fId, "Value"))) != 4)
                {
                    Ok(Method(rkNeg, "MoveNext"));
                }
                AssertNotModelled(Method(fM, "GetChunk", 16), "NotModelled.AdoGetChunkMemoFirstOnRow");
                Assert.Equal(new byte[] { 0x41, 0x42 }, BytesValue(Ok(Method(fB, "GetChunk", 16))));
                AssertIsNull(Ok(Method(fM, "GetChunk", 16)));
                AssertNotModelled(Method(fM, "GetChunk", 16), "NotModelled.AdoGetChunkMemoFullOrOverread");

                // Move to row 6 (ID=6, M=NULL): GetChunk on a truly NULL Memo stays refused by name.
                while (Int32Value(Ok(Get(fId, "Value"))) != 6)
                {
                    Ok(Method(rkNeg, "MoveNext"));
                }
                AssertNotModelled(Method(fM, "GetChunk", 16), "NotModelled.AdoGetChunkMemoNullOrEmpty");

                // Odd-byte UI1 Memo failure during AddNew refuses mid-edit Value/ActualSize read, Value put, and ANY subsequent AppendChunk (including VT_I4 / VT_EMPTY).
                Ok(Method(rkNeg, "AddNew"));
                Ok(Put(fId, "Value", 99));
                Failure oddErr = Fail(Method(fM, "AppendChunk", new byte[] { 0x41, 0x00, 0x42 }));
                Assert.Equal(HResultFail, oddErr.Scode);
                AssertNotModelled(Get(fM, "Value"), "NotModelled.AdoFieldAppendChunkArg");
                AssertNotModelled(Get(fM, "ActualSize"), "NotModelled.AdoFieldAppendChunkArg");
                AssertNotModelled(Put(fM, "Value", "x"), "NotModelled.AdoFieldPutAfterAppendChunk");
                AssertNotModelled(Method(fM, "AppendChunk", "x"), "NotModelled.AdoFieldAppendChunkArg");
                AssertNotModelled(Method(fM, "AppendChunk", 42), "NotModelled.AdoFieldAppendChunkArg");
                Ok(Method(rkNeg, "CancelUpdate"));

                // Odd-byte UI1 Memo after a prior valid chunk stays refused by name.
                Ok(Method(rkNeg, "AddNew"));
                Ok(Put(fId, "Value", 100));
                Ok(Method(fM, "AppendChunk", "Hi"));
                AssertNotModelled(Method(fM, "AppendChunk", new byte[] { 0x41, 0x00, 0x42 }), "NotModelled.AdoFieldAppendChunkArg");
                Ok(Method(rkNeg, "CancelUpdate"));
            }
            finally
            {
                _ = Method(rkNeg, "Close");
            }
        }
        finally
        {
            Ok(Method(cnNeg, "Close"));
        }
    }

    // =========================================================================
    // 2. Cluster 2: DAO & ADO Read-Only Handle Actions (1f936240d0.a1 Part B)
    // =========================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadOnly_handle_actions_match_r_q108_dao_alone_inherited_and_ado_mode_read(bool isMdb)
    {
        // evidence/r-q108-ready-gate/ado-appendchunk-and-readonly-actions-accdb-mdb (1f936240d0.a1):
        // Part B ACCDB calls 176-273, Jet 4 MDB calls 450-547.
        string path = TempPath(isMdb ? ".mdb" : ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject seedDb = CreateDaoPath(path, isMdb ? DbVersion40 : DbVersion120, eng);
        try
        {
            Ok(Method(seedDb, "Execute", "CREATE TABLE TAct (ID LONG CONSTRAINT PK_TAct PRIMARY KEY, V LONG)", 128));
            Ok(Method(seedDb, "Execute", "INSERT INTO TAct VALUES (1, 10)", 128));
            Ok(Method(seedDb, "CreateQueryDef", "QIns", "INSERT INTO TAct (ID, V) VALUES (100, 1000)"));
            Ok(Method(seedDb, "CreateQueryDef", "QUpd", "UPDATE TAct SET V = V + 1 WHERE ID = 1"));
            Ok(Method(seedDb, "CreateQueryDef", "QDel", "DELETE FROM TAct WHERE ID = 100"));
        }
        finally
        {
            Ok(Method(seedDb, "Close"));
        }

        // ---- 2A. DAO OpenDatabase(readOnly=true) ALONE (calls 176-195 / 450-469) ----
        DatabaseObject dro1 = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        try
        {
            AssertDaoErr(Fail(Method(dro1, "Execute", "INSERT INTO TAct VALUES (10, 100)", 128)), 3073, "DAO.Database", "Operation must use an updateable query.");
            AssertDaoErr(Fail(Method(dro1, "Execute", "UPDATE TAct SET V = 11 WHERE ID = 1", 128)), 3073, "DAO.Database", "Operation must use an updateable query.");
            AssertDaoErr(Fail(Method(dro1, "Execute", "DELETE FROM TAct WHERE ID = 1", 128)), 3086, "DAO.Database", "Could not delete from specified tables.");
            AssertDaoErr(Fail(Method(dro1, "Execute", "CREATE TABLE TRo1 (ID LONG)", 128)), 3370, "DAO.Database", "Cannot modify the design of table 'TRo1'. It is in a read-only database.");
            AssertDaoErr(Fail(Method(dro1, "Execute", "ALTER TABLE TAct ADD COLUMN Extra LONG", 128)), 3370, "DAO.Database", "Cannot modify the design of table 'TAct'. It is in a read-only database.");
            AssertDaoErr(Fail(Method(dro1, "Execute", "DROP TABLE TAct", 128)), 3370, "DAO.Database", "Cannot modify the design of table 'TAct'. It is in a read-only database.");

            DispatchObject qds1 = Recover<DispatchObject>(Ok(Get(dro1, "QueryDefs")));
            DispatchObject qi1 = Item(qds1, "QIns");
            DispatchObject qu1 = Item(qds1, "QUpd");
            DispatchObject qd1 = Item(qds1, "QDel");
            AssertDaoErr(Fail(Method(qi1, "Execute", 128)), 3073, "DAO.QueryDef", "Operation must use an updateable query.");
            AssertDaoErr(Fail(Method(qu1, "Execute", 128)), 3073, "DAO.QueryDef", "Operation must use an updateable query.");
            AssertDaoErr(Fail(Method(qd1, "Execute", 128)), 3086, "DAO.QueryDef", "Could not delete from specified tables.");

            // Negative boundary: QueryDef.Execute(0) on read-only alone stays refused by name.
            AssertNotModelled(Method(qi1, "Execute", 0), "NotModelled.ReadOnlyAction");
        }
        finally
        {
            Ok(Method(dro1, "Close"));
        }

        // ---- 2B. DAO OpenDatabase(readOnly=true) BESIDE writable handle (calls 196-220 / 470-494) ----
        DatabaseObject drw = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        DatabaseObject dro2 = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        try
        {
            Ok(Method(dro2, "Execute", "INSERT INTO TAct VALUES (20, 200)", 128));
            Ok(Method(dro2, "Execute", "UPDATE TAct SET V = 22 WHERE ID = 1", 128));
            Ok(Method(dro2, "Execute", "DELETE FROM TAct WHERE ID = 20", 128));
            Ok(Method(dro2, "Execute", "CREATE TABLE TRo2 (ID LONG)", 128));

            DispatchObject qds2 = Recover<DispatchObject>(Ok(Get(dro2, "QueryDefs")));
            Ok(Method(Item(qds2, "QIns"), "Execute", 128));
            Ok(Method(Item(qds2, "QUpd"), "Execute", 128));
            Ok(Method(Item(qds2, "QDel"), "Execute", 128));

            // Negative boundaries: QueryDef.Execute(0) and ALTER/DROP with 128 stay refused by name.
            AssertNotModelled(Method(Item(qds2, "QUpd"), "Execute", 0), "NotModelled.ReadOnlyAction");
            AssertNotModelled(Method(dro2, "Execute", "ALTER TABLE TAct ADD COLUMN Extra LONG", 128), "NotModelled.ReadOnlyAction");
            AssertNotModelled(Method(dro2, "Execute", "DROP TABLE TRo2", 128), "NotModelled.ReadOnlyAction");

            DispatchObject chk = Recover<DispatchObject>(Ok(Method(drw, "OpenRecordset", "SELECT ID, V FROM TAct ORDER BY ID", DbOpenSnapshot)));
            try
            {
                CallResult rows = Ok(Method(chk, "GetRows", 20));
                try
                {
                    nint psa = rows.Value!.Pointer->Pointer;
                    Assert.Equal(1, GetRowsCount(psa));
                    Assert.Equal(1, GetRowsInt32(psa, 0, 0));
                    Assert.Equal(23, GetRowsInt32(psa, 1, 0));
                }
                finally
                {
                    rows.Value?.Dispose();
                }
            }
            finally
            {
                Ok(Method(chk, "Close"));
            }
        }
        finally
        {
            Ok(Method(dro2, "Close"));
            Ok(Method(drw, "Close"));
        }

        // ---- 2C. ADO Connection(Mode=adModeRead=1) ALONE (calls 221-243 / 495-517) ----
        ConnectionObject cnRo1 = OpenAceReadOnly(path);
        try
        {
            AssertAdoReadOnlyDml(Fail(Method(cnRo1, "Execute", "INSERT INTO TAct VALUES (30, 300)")));
            AssertAdoReadOnlyDml(Fail(Method(cnRo1, "Execute", "UPDATE TAct SET V = 33 WHERE ID = 1")));
            AssertAdoReadOnlyCreateTable(Fail(Method(cnRo1, "Execute", "CREATE TABLE TAdoRo1 (ID LONG)")), "TAdoRo1");

            // Negative boundaries: unrecorded ADO Mode=1 DDL forms (ALTER/DROP) stay refused by name.
            AssertNotModelled(Method(cnRo1, "Execute", "ALTER TABLE TAct ADD COLUMN Extra LONG"), "NotModelled.ReadOnlyAction");
            AssertNotModelled(Method(cnRo1, "Execute", "DROP TABLE TAct"), "NotModelled.ReadOnlyAction");

            CommandObject cmd1 = CreateAdoCommand();
            Ok(PutRef(cmd1, "ActiveConnection", cnRo1));
            Ok(Put(cmd1, "CommandType", 1));
            Ok(Put(cmd1, "CommandText", "INSERT INTO TAct VALUES (31, 310)"));
            AssertAdoReadOnlyDml(Fail(Method(cmd1, "Execute")));

            Ok(Put(cmd1, "CommandType", 4));
            Ok(Put(cmd1, "CommandText", "QIns"));
            AssertAdoReadOnlyDml(Fail(Method(cmd1, "Execute")));
        }
        finally
        {
            Ok(Method(cnRo1, "Close"));
        }

        // ---- 2D. ADO Connection(Mode=adModeRead=1) BESIDE writable ADO Connection (calls 244-273 / 518-547) ----
        ConnectionObject cnRw = OpenAce(path);
        ConnectionObject cnRo2 = OpenAceReadOnly(path);
        try
        {
            AssertAdoReadOnlyDml(Fail(Method(cnRo2, "Execute", "INSERT INTO TAct VALUES (40, 400)")));
            AssertAdoReadOnlyDml(Fail(Method(cnRo2, "Execute", "UPDATE TAct SET V = 44 WHERE ID = 1")));
            AssertAdoReadOnlyCreateTable(Fail(Method(cnRo2, "Execute", "CREATE TABLE TAdoRo2 (ID LONG)")), "TAdoRo2");

            CommandObject cmd2 = CreateAdoCommand();
            Ok(PutRef(cmd2, "ActiveConnection", cnRo2));
            Ok(Put(cmd2, "CommandType", 1));
            Ok(Put(cmd2, "CommandText", "INSERT INTO TAct VALUES (41, 410)"));
            AssertAdoReadOnlyDml(Fail(Method(cmd2, "Execute")));
        }
        finally
        {
            Ok(Method(cnRo2, "Close"));
            Ok(Method(cnRw, "Close"));
        }
    }

    // =========================================================================
    // 3A. Cluster 3A: ComplexChildRecordsetObject.GetRows (1e75b79cd3.a1 Part B)
    // =========================================================================

    [Fact]
    public void ComplexChildRecordset_GetRows_replays_r_q108_part_b_across_snapshot_dynaset_table()
    {
        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1 calls 573-689).
        byte[] complexImage = ExtractEvidenceSnapshot(
            "r-q108-ready-gate",
            "expr-functions-contexts-and-complex-edges-accdb-mdb",
            "accdb-after-setup-complex");
        string path = TempPath(".accdb");
        File.WriteAllBytes(path, complexImage);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        try
        {
            // Snapshot (4): full exercise of MLong (104), MText (109), and 6-column Att (101) (calls 574-641).
            DispatchObject ps = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, MLong, MText, Att FROM TCx ORDER BY ID", DbOpenSnapshot)));
            try
            {
                DispatchObject psf = Recover<DispatchObject>(Ok(Get(ps, "Fields")));

                // MLong (104): 10, 20, 30
                DispatchObject chLong = Recover<DispatchObject>(Ok(Get(Item(psf, "MLong"), "Value")));
                try
                {
                    AssertLongRows(Ok(Method(chLong, "GetRows", 1)), 10);
                    Assert.False(BoolValue(Ok(Get(chLong, "EOF"))));
                    AssertLongRows(Ok(Method(chLong, "GetRows", 10)), 20, 30);
                    Assert.True(BoolValue(Ok(Get(chLong, "EOF"))));

                    Ok(Method(chLong, "MoveFirst"));
                    Ok(Method(chLong, "MoveNext"));
                    AssertLongRows(Ok(Method(chLong, "GetRows", 10)), 20, 30);
                    Assert.True(BoolValue(Ok(Get(chLong, "EOF"))));

                    Ok(Method(chLong, "MoveFirst"));
                    AssertDaoErr(Fail(Method(chLong, "GetRows", 0)), 3001, "DAO.Recordset", DaoErrors.InvalidArgument);
                    Ok(Method(chLong, "MoveFirst"));
                    AssertDaoErr(Fail(Method(chLong, "GetRows", -1)), 3001, "DAO.Recordset", DaoErrors.InvalidArgument);

                    Ok(Method(chLong, "MoveFirst"));
                    AssertLongRows(Ok(Method(chLong, "GetRows")), 10);
                    Ok(Method(chLong, "MoveFirst"));
                    NativeVariant missing = new() { Vt = (ushort)VarType.Error, Int64 = HResults.DISP_E_PARAMNOTFOUND };
                    AssertLongRows(Ok(chLong.Run(chLong.Declaration.Member("GetRows", InvokeKind.Method), [(nint)(&missing)])), 10);
                }
                finally
                {
                    Ok(Method(chLong, "Close"));
                }

                // MText (109): "alpha", "beta", "gamma"
                DispatchObject chText = Recover<DispatchObject>(Ok(Get(Item(psf, "MText"), "Value")));
                try
                {
                    AssertTextRows(Ok(Method(chText, "GetRows", 1)), "alpha");
                    Assert.False(BoolValue(Ok(Get(chText, "EOF"))));
                    AssertTextRows(Ok(Method(chText, "GetRows", 10)), "beta", "gamma");
                    Assert.True(BoolValue(Ok(Get(chText, "EOF"))));

                    Ok(Method(chText, "MoveFirst"));
                    Ok(Method(chText, "MoveNext"));
                    AssertTextRows(Ok(Method(chText, "GetRows", 10)), "beta", "gamma");
                    Assert.True(BoolValue(Ok(Get(chText, "EOF"))));

                    Ok(Method(chText, "MoveFirst"));
                    AssertDaoErr(Fail(Method(chText, "GetRows", 0)), 3001, "DAO.Recordset", DaoErrors.InvalidArgument);
                    Ok(Method(chText, "MoveFirst"));
                    AssertDaoErr(Fail(Method(chText, "GetRows", -1)), 3001, "DAO.Recordset", DaoErrors.InvalidArgument);

                    Ok(Method(chText, "MoveFirst"));
                    AssertTextRows(Ok(Method(chText, "GetRows")), "alpha");
                    Ok(Method(chText, "MoveFirst"));
                    NativeVariant missing = new() { Vt = (ushort)VarType.Error, Int64 = HResults.DISP_E_PARAMNOTFOUND };
                    AssertTextRows(Ok(chText.Run(chText.Declaration.Member("GetRows", InvokeKind.Method), [(nint)(&missing)])), "alpha");
                }
                finally
                {
                    Ok(Method(chText, "Close"));
                }

                // Att (101): 6-column [0+6, 0+N] array (FileData, NULL, FileName, NULL, FileType, NULL)
                DispatchObject chAtt = Recover<DispatchObject>(Ok(Get(Item(psf, "Att"), "Value")));
                try
                {
                    AssertAttachmentRows(Ok(Method(chAtt, "GetRows", 1)), ("q108-att1.txt", "txt", "14000000010000000400000074007800740000006131"));
                    Assert.False(BoolValue(Ok(Get(chAtt, "EOF"))));
                    AssertAttachmentRows(
                        Ok(Method(chAtt, "GetRows", 10)),
                        ("q108-att2.txt", "txt", "14000000010000000400000074007800740000006232"),
                        ("q108-att3.txt", "txt", "14000000010000000400000074007800740000006333"));
                    Assert.True(BoolValue(Ok(Get(chAtt, "EOF"))));

                    Ok(Method(chAtt, "MoveFirst"));
                    Ok(Method(chAtt, "MoveNext"));
                    AssertAttachmentRows(
                        Ok(Method(chAtt, "GetRows", 10)),
                        ("q108-att2.txt", "txt", "14000000010000000400000074007800740000006232"),
                        ("q108-att3.txt", "txt", "14000000010000000400000074007800740000006333"));
                    Assert.True(BoolValue(Ok(Get(chAtt, "EOF"))));

                    Ok(Method(chAtt, "MoveFirst"));
                    AssertDaoErr(Fail(Method(chAtt, "GetRows", 0)), 3001, "DAO.Recordset", DaoErrors.InvalidArgument);
                    Ok(Method(chAtt, "MoveFirst"));
                    AssertDaoErr(Fail(Method(chAtt, "GetRows", -1)), 3001, "DAO.Recordset", DaoErrors.InvalidArgument);

                    Ok(Method(chAtt, "MoveFirst"));
                    AssertAttachmentRows(Ok(Method(chAtt, "GetRows")), ("q108-att1.txt", "txt", "14000000010000000400000074007800740000006131"));
                    Ok(Method(chAtt, "MoveFirst"));
                    NativeVariant missing = new() { Vt = (ushort)VarType.Error, Int64 = HResults.DISP_E_PARAMNOTFOUND };
                    AssertAttachmentRows(
                        Ok(chAtt.Run(chAtt.Declaration.Member("GetRows", InvokeKind.Method), [(nint)(&missing)])),
                        ("q108-att1.txt", "txt", "14000000010000000400000074007800740000006131"));
                }
                finally
                {
                    Ok(Method(chAtt, "Close"));
                }
            }
            finally
            {
                Ok(Method(ps, "Close"));
            }

            // Dynaset (2) parent (calls 642-664).
            DispatchObject pd = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, MLong, MText, Att FROM TCx ORDER BY ID", DbOpenDynaset)));
            try
            {
                VerifyAllThreeComplexChildren(pd);
            }
            finally
            {
                Ok(Method(pd, "Close"));
            }

            // Table (1) parent (calls 665-687).
            DispatchObject pt = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "TCx", DbOpenTable)));
            try
            {
                VerifyAllThreeComplexChildren(pt);
            }
            finally
            {
                Ok(Method(pt, "Close"));
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
    }

    // =========================================================================
    // 3B. Cluster 3B: Wave 7 Locking Discriminators #1 and #2 (1e75b79cd3.a1 Part C)
    // =========================================================================

    [Fact]
    public void Wave7_locking_discriminators_same_page_pessimistic_3260_and_open_dynaset_autonumber_addnew()
    {
        // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1 Part C,
        // calls a:1003-1041, b:4-15).
        string path = TempPath(".accdb");
        DBEngineObject engSeed = CreateDaoEngine(fresh: true);
        DatabaseObject seedDb = CreateDaoPath(path, DbVersion120, engSeed);
        try
        {
            Ok(Method(seedDb, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, N LONG, V LONG)", 128));
            Ok(Method(seedDb, "Execute", "INSERT INTO T VALUES (1, 10, 100)", 128));
            Ok(Method(seedDb, "Execute", "INSERT INTO T VALUES (2, 20, 200)", 128));
            Ok(Method(seedDb, "Execute", "CREATE TABLE TAuto (ID COUNTER CONSTRAINT PK_TAuto PRIMARY KEY, V LONG)", 128));
            Ok(Method(seedDb, "Execute", "INSERT INTO TAuto (V) VALUES (10)", 128));
            Ok(Method(seedDb, "Execute", "INSERT INTO TAuto (V) VALUES (20)", 128));
            Ok(Method(seedDb, "Execute", "INSERT INTO TAuto (V) VALUES (30)", 128));
        }
        finally
        {
            Ok(Method(seedDb, "Close"));
        }

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        Ok(Method(engA, "SetOption", 59, "Yes"));
        DatabaseObject lda = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engA);

        DBEngineObject engB = CreateDaoEngine(fresh: true);
        Ok(Method(engB, "SetOption", 59, "Yes"));
        Ok(Method(engB, "SetOption", 57, 1));
        Ok(Method(engB, "SetOption", 63, 5));
        DatabaseObject ldb = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engB);

        try
        {
            // ---- Discriminator #1: same-page sibling UPDATE while peer holds pessimistic Edit -> 3260 ----
            DispatchObject rs1 = Recover<DispatchObject>(Ok(Method(lda, "OpenRecordset", "SELECT ID, N, V FROM T ORDER BY ID", DbOpenDynaset)));
            try
            {
                DispatchObject rs1v = Item(Recover<DispatchObject>(Ok(Get(rs1, "Fields"))), "V");
                Ok(Method(rs1, "Edit"));

                Failure locked = Fail(Method(ldb, "Execute", "UPDATE T SET N = 25, V = 78 WHERE ID = 2", 128));
                Assert.Equal(FailureKind.Dao, locked.Kind);
                Assert.Equal(3260, locked.Number);
                Assert.Equal(unchecked((int)0x800A0CBC), locked.Scode);
                Assert.Equal("DAO.Database", locked.Source);
                Assert.Equal(0, Int32Value(Ok(Get(ldb, "RecordsAffected"))));

                Ok(Put(rs1v, "Value", 99));
                Ok(Method(rs1, "Update"));
            }
            finally
            {
                Ok(Method(rs1, "Close"));
            }

            DispatchObject chk1 = Recover<DispatchObject>(Ok(Method(lda, "OpenRecordset", "SELECT ID, N, V FROM T ORDER BY ID", DbOpenSnapshot)));
            try
            {
                CallResult rows = Ok(Method(chk1, "GetRows", 10));
                try
                {
                    nint psa = rows.Value!.Pointer->Pointer;
                    Assert.Equal(2, GetRowsCount(psa));
                    Assert.Equal(1, GetRowsInt32(psa, 0, 0));
                    Assert.Equal(10, GetRowsInt32(psa, 1, 0));
                    Assert.Equal(99, GetRowsInt32(psa, 2, 0));
                    Assert.Equal(2, GetRowsInt32(psa, 0, 1));
                    Assert.Equal(20, GetRowsInt32(psa, 1, 1));
                    Assert.Equal(200, GetRowsInt32(psa, 2, 1));
                }
                finally
                {
                    rows.Value?.Dispose();
                }
            }
            finally
            {
                Ok(Method(chk1, "Close"));
            }

            // ---- Discriminator #2: already-open Dynaset rsA.AddNew() after peer AutoNumber insert without Rollback ----
            DispatchObject rsA = Recover<DispatchObject>(Ok(Method(lda, "OpenRecordset", "SELECT ID, V FROM TAuto ORDER BY ID", DbOpenDynaset)));
            try
            {
                DispatchObject rsAf = Recover<DispatchObject>(Ok(Get(rsA, "Fields")));
                DispatchObject rsAid = Item(rsAf, "ID");
                DispatchObject rsAv = Item(rsAf, "V");
                Assert.Equal(1, Int32Value(Ok(Get(rsAid, "Value"))));

                // Peer b inserts row 4 while rsA stays open (no Rollback).
                Ok(Method(ldb, "Execute", "INSERT INTO TAuto (V) VALUES (40)", 128));
                Assert.Equal(1, Int32Value(Ok(Get(ldb, "RecordsAffected"))));

                // rsA.AddNew() must allocate fresh ID=5 (not stale 4) and Update cleanly.
                Ok(Method(rsA, "AddNew"));
                Assert.Equal(5, Int32Value(Ok(Get(rsAid, "Value"))));
                Ok(Put(rsAv, "Value", 50));
                Ok(Method(rsA, "Update"));

                // Second cycle: rsA ALREADY has a cached EditFrame; peer b inserts row 6, then rsA.AddNew() must allocate ID=7!
                Ok(Method(ldb, "Execute", "INSERT INTO TAuto (V) VALUES (60)", 128));
                Ok(Method(rsA, "AddNew"));
                Assert.Equal(7, Int32Value(Ok(Get(rsAid, "Value"))));
                Ok(Put(rsAv, "Value", 70));
                Ok(Method(rsA, "Update"));
            }
            finally
            {
                Ok(Method(rsA, "Close"));
            }

            // Also verify already-open Table-type Recordset AddNew() after peer insert without Rollback (ID=8 by b -> ID=9 by a).
            DispatchObject rsTbl = Recover<DispatchObject>(Ok(Method(lda, "OpenRecordset", "TAuto", DbOpenTable)));
            try
            {
                DispatchObject tf = Recover<DispatchObject>(Ok(Get(rsTbl, "Fields")));
                DispatchObject tId = Item(tf, "ID");
                DispatchObject tV = Item(tf, "V");
                Ok(Method(ldb, "Execute", "INSERT INTO TAuto (V) VALUES (80)", 128));
                Ok(Method(rsTbl, "AddNew"));
                Assert.Equal(9, Int32Value(Ok(Get(tId, "Value"))));
                Ok(Put(tV, "Value", 90));
                Ok(Method(rsTbl, "Update"));
            }
            finally
            {
                Ok(Method(rsTbl, "Close"));
            }

            DispatchObject chk2 = Recover<DispatchObject>(Ok(Method(lda, "OpenRecordset", "SELECT ID, V FROM TAuto ORDER BY ID", DbOpenSnapshot)));
            try
            {
                CallResult rows = Ok(Method(chk2, "GetRows", 20));
                try
                {
                    nint psa = rows.Value!.Pointer->Pointer;
                    Assert.Equal(9, GetRowsCount(psa));
                    for (int i = 0; i < 9; i++)
                    {
                        Assert.Equal(i + 1, GetRowsInt32(psa, 0, i));
                        Assert.Equal((i + 1) * 10, GetRowsInt32(psa, 1, i));
                    }
                }
                finally
                {
                    rows.Value?.Dispose();
                }
            }
            finally
            {
                Ok(Method(chk2, "Close"));
            }
        }
        finally
        {
            Ok(Method(ldb, "Close"));
            Ok(Method(lda, "Close"));
        }

        // Cross-process OS-write variant of Discriminator #2 (bypasses InProcessFileCoordinator).
        DBEngineObject engX = CreateDaoEngine(fresh: true);
        DatabaseObject dbX = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engX);
        try
        {
            DispatchObject rsX = Recover<DispatchObject>(Ok(Method(dbX, "OpenRecordset", "SELECT ID, V FROM TAuto ORDER BY ID", DbOpenDynaset)));
            try
            {
                DispatchObject xf = Recover<DispatchObject>(Ok(Get(rsX, "Fields")));
                DispatchObject xId = Item(xf, "ID");
                DispatchObject xV = Item(xf, "V");
                Assert.Equal(1, Int32Value(Ok(Get(xId, "Value"))));

                CommitExternalOsSql(path, "INSERT INTO TAuto (V) VALUES (100)");

                Ok(Method(rsX, "AddNew"));
                Assert.Equal(11, Int32Value(Ok(Get(xId, "Value"))));
                Ok(Put(xV, "Value", 110));
                Ok(Method(rsX, "Update"));
            }
            finally
            {
                Ok(Method(rsX, "Close"));
            }
        }
        finally
        {
            Ok(Method(dbX, "Close"));
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private DatabaseObject CreateDaoPath(string path, int version, DBEngineObject eng) =>
        Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", version)));

    private ConnectionObject OpenAce(string path)
    {
        ConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Item(props, "Data Source");
        Ok(Put(ds, "Value", path));
        Ok(Method(cn, "Open"));
        return cn;
    }

    private ConnectionObject OpenAceReadOnly(string path)
    {
        ConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        Ok(Put(cn, "Mode", 1));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        DispatchObject ds = Item(props, "Data Source");
        Ok(Put(ds, "Value", path));
        Ok(Method(cn, "Open"));
        return cn;
    }

    private void VerifyAllThreeComplexChildren(DispatchObject parent)
    {
        DispatchObject pf = Recover<DispatchObject>(Ok(Get(parent, "Fields")));

        DispatchObject chLong = Recover<DispatchObject>(Ok(Get(Item(pf, "MLong"), "Value")));
        try
        {
            AssertLongRows(Ok(Method(chLong, "GetRows", 10)), 10, 20, 30);
        }
        finally
        {
            Ok(Method(chLong, "Close"));
        }

        DispatchObject chText = Recover<DispatchObject>(Ok(Get(Item(pf, "MText"), "Value")));
        try
        {
            AssertTextRows(Ok(Method(chText, "GetRows", 10)), "alpha", "beta", "gamma");
        }
        finally
        {
            Ok(Method(chText, "Close"));
        }

        DispatchObject chAtt = Recover<DispatchObject>(Ok(Get(Item(pf, "Att"), "Value")));
        try
        {
            AssertAttachmentRows(
                Ok(Method(chAtt, "GetRows", 10)),
                ("q108-att1.txt", "txt", "14000000010000000400000074007800740000006131"),
                ("q108-att2.txt", "txt", "14000000010000000400000074007800740000006232"),
                ("q108-att3.txt", "txt", "14000000010000000400000074007800740000006333"));
        }
        finally
        {
            Ok(Method(chAtt, "Close"));
        }
    }

    private static void AssertDaoErr(Failure f, int expectedNumber, string expectedSource, string expectedDescription)
    {
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal("jeterr40.chm", f.HelpFile);
        Assert.Equal(5000000 + expectedNumber, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);
    }

    private static void AssertAdoReadOnlyDml(Failure f)
    {
        Assert.Equal(HResultFail, f.Scode);
        Assert.Equal("Microsoft Access Database Engine", f.Source);
        Assert.Equal("Operation must use an updateable query.", f.Description);
        Assert.Equal(5003073, f.HelpContext);
        Assert.True(f.PublishesErrorInfo);
        Assert.Equal(IidCommand, f.ErrorInfoIid);
    }

    private static void AssertAdoReadOnlyCreateTable(Failure f, string tableName)
    {
        Assert.Equal(HResultPermissionDenied, f.Scode);
        Assert.Equal("Microsoft Access Database Engine", f.Source);
        Assert.Equal($"Cannot modify the design of table '{tableName}'. It is in a read-only database.", f.Description);
        Assert.Equal(5003027, f.HelpContext);
        Assert.True(f.PublishesErrorInfo);
        Assert.Equal(IidCommand, f.ErrorInfoIid);
    }

    private static void AssertAdoWrongArg(Failure f)
    {
        Assert.Equal(HResultAdoWrongArg, f.Scode);
        Assert.Equal("ADODB.Field", f.Source);
        Assert.Equal(1240641, f.HelpContext);
        Assert.True(f.PublishesErrorInfo);
        Assert.Equal(AdoFieldIid, f.ErrorInfoIid);
    }

    private static void AssertAdoWrongArgRaw((int Hr, bool HasErrorInfo, int ExcepScode, string ExcepSource, int ExcepHelpContext, string ExcepDescription) outcome)
    {
        Assert.Equal(HResults.DISP_E_EXCEPTION, outcome.Hr);
        Assert.Equal(HResultAdoWrongArg, outcome.ExcepScode);
        Assert.Equal("ADODB.Field", outcome.ExcepSource);
        Assert.Equal(1240641, outcome.ExcepHelpContext);
        Assert.True(outcome.HasErrorInfo);
    }

    private static void AssertRawBadParamCount((int Hr, bool HasErrorInfo, int ExcepScode, string ExcepSource, int ExcepHelpContext, string ExcepDescription) outcome)
    {
        Assert.Equal(HResults.DISP_E_BADPARAMCOUNT, outcome.Hr);
        Assert.False(outcome.HasErrorInfo);
    }

    private static void AssertLongRows(CallResult r, params int[] expected)
    {
        try
        {
            nint psa = r.Value!.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal(1, shape[0].Count);
            Assert.Equal(expected.Length, shape[1].Count);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i], GetRowsInt32(psa, 0, i));
            }
        }
        finally
        {
            r.Value?.Dispose();
        }
    }

    private static void AssertTextRows(CallResult r, params string[] expected)
    {
        try
        {
            nint psa = r.Value!.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal(1, shape[0].Count);
            Assert.Equal(expected.Length, shape[1].Count);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i], GetRowsText(psa, 0, i));
            }
        }
        finally
        {
            r.Value?.Dispose();
        }
    }

    private static void AssertAttachmentRows(CallResult r, params (string Name, string Type, string HexData)[] expected)
    {
        try
        {
            nint psa = r.Value!.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal(6, shape[0].Count);
            Assert.Equal(expected.Length, shape[1].Count);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(Convert.FromHexString(expected[i].HexData), GetRowsBytes(psa, 0, i));
                Assert.Equal(VarType.Null, GetRowsCell(psa, 1, i).Type);
                Assert.Equal(expected[i].Name, GetRowsText(psa, 2, i));
                Assert.Equal(VarType.Null, GetRowsCell(psa, 3, i).Type);
                Assert.Equal(expected[i].Type, GetRowsText(psa, 4, i));
                Assert.Equal(VarType.Null, GetRowsCell(psa, 5, i).Type);
            }
        }
        finally
        {
            r.Value?.Dispose();
        }
    }

    [DllImport("oleaut32.dll")]
    private static extern nint SysAllocStringByteLen(byte* psz, uint len);

    [DllImport("oleaut32.dll")]
    private static extern int SetErrorInfo(uint dwReserved, nint perrinfo);

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint dwReserved, nint* pperrinfo);

    private static nint AllocRawByteBstr(ReadOnlySpan<byte> bytes)
    {
        fixed (byte* p = bytes)
        {
            return SysAllocStringByteLen(p, (uint)bytes.Length);
        }
    }

    private static (int Hr, bool HasErrorInfo, int ExcepScode, string ExcepSource, int ExcepHelpContext, string ExcepDescription) InvokeAppendChunkRaw(AdoFieldObject field, NativeVariant* args, uint argCount)
    {
        _ = SetErrorInfo(0, 0);
        DispParams dp = new()
        {
            Args = (nint)args,
            NamedArgs = 0,
            ArgCount = argCount,
            NamedArgCount = 0,
        };
        ExcepInfo excep = default;
        NativeVariant res = default;
        uint argErr = 0;
        Guid iidNull = Guid.Empty;
        nint pField = field.Head(0);
        nint* vtbl = *(nint**)pField;
        var invoke = (delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)vtbl[6];
        int hr = invoke(pField, 1107, &iidNull, 1033, 1, &dp, &res, &excep, &argErr);
        nint errInfo = 0;
        bool hasErrorInfo = GetErrorInfo(0, &errInfo) == HResults.S_OK && errInfo != 0;
        if (errInfo != 0)
        {
            Marshal.Release(errInfo);
        }
        string src = excep.Source != 0 ? (Marshal.PtrToStringBSTR(excep.Source) ?? "") : "";
        string desc = excep.Description != 0 ? (Marshal.PtrToStringBSTR(excep.Description) ?? "") : "";
        int scode = excep.Scode;
        int helpContext = unchecked((int)excep.HelpContext);
        if (excep.Source != 0) { Marshal.FreeBSTR(excep.Source); }
        if (excep.Description != 0) { Marshal.FreeBSTR(excep.Description); }
        if (excep.HelpFile != 0) { Marshal.FreeBSTR(excep.HelpFile); }
        return (hr, hasErrorInfo, scode, src, helpContext, desc);
    }

    private void CommitExternalOsSql(string sharedPath, params string[] statements)
    {
        string stagingPath = TempPath(".accdb");
        using (var src = new FileStream(sharedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var dst = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            src.CopyTo(dst);
        }
        DBEngineObject engExternal = CreateDaoEngine(fresh: true);
        DatabaseObject dbStaging = OpenDaoPath(stagingPath, exclusive: false, readOnly: false, engine: engExternal);
        try
        {
            foreach (string sql in statements)
            {
                Ok(Method(dbStaging, "Execute", sql, 128));
            }
        }
        finally
        {
            Ok(Method(dbStaging, "Close"));
        }
        byte[] committedImage = File.ReadAllBytes(stagingPath);
        using var fs = new FileStream(sharedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.Position = 0;
        fs.Write(committedImage, 0, committedImage.Length);
        fs.SetLength(committedImage.Length);
        fs.Flush(flushToDisk: true);
    }

    private static byte[] ExtractEvidenceSnapshot(string folder, string question, string targetLabel)
    {
        string dir = Path.Combine(DeclarationGenerationTests.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(static f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && string.Equals(currentLabel, targetLabel, StringComparison.Ordinal)
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= 4096)
                {
                    return bytes;
                }
            }
        }
        throw new InvalidOperationException($"Snapshot '{targetLabel}' not found in {recordPath}");
    }

    private static int GetRowsCount(nint psa)
    {
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal(2, shape.Length);
        return shape[1].Count;
    }

    private static NativeVariant GetRowsCell(nint psa, int col, int row) =>
        *(NativeVariant*)SafeArrays.ElementPointer(psa, col, row);

    private static int GetRowsInt32(nint psa, int col, int row)
    {
        NativeVariant cell = GetRowsCell(psa, col, row);
        Assert.Equal(VarType.I4, cell.Type);
        return unchecked((int)cell.Int64);
    }

    private static string GetRowsText(nint psa, int col, int row)
    {
        NativeVariant cell = GetRowsCell(psa, col, row);
        Assert.Equal(VarType.Bstr, cell.Type);
        return new string(Bstrs.Chars(cell.Pointer));
    }

    private static byte[] GetRowsBytes(nint psa, int col, int row)
    {
        NativeVariant cell = GetRowsCell(psa, col, row);
        Assert.Equal(VarType.Array | VarType.UI1, cell.Type);
        Assert.NotEqual(0, cell.Pointer);
        (int lower, int count) = SafeArrays.Shape(cell.Pointer)[0];
        return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(cell.Pointer, lower), count).ToArray();
    }

    private static byte[] BytesValue(CallResult r)
    {
        try
        {
            Assert.NotNull(r.Value);
            NativeVariant* v = r.Value!.Pointer;
            Assert.Equal(VarType.Array | VarType.UI1, v->Type);
            Assert.NotEqual(0, v->Pointer);
            (int lower, int count) = SafeArrays.Shape(v->Pointer)[0];
            return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v->Pointer, lower), count).ToArray();
        }
        finally
        {
            r.Value?.Dispose();
        }
    }

    private static void AssertIsNull(CallResult r)
    {
        try
        {
            VarType vt = r.HasScalar ? (VarType)r.Scalar.Vt : r.Value!.Type;
            Assert.Equal(VarType.Null, vt);
        }
        finally
        {
            r.Value?.Dispose();
        }
    }

    private static void AssertNotModelled(CallResult res, string expectedName)
    {
        Failure f = Fail(res);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.Contains(expectedName, f.Description, StringComparison.Ordinal);
    }

    private void AssertTableTRowsMatchKeptSnapshot(string candidatePath, string handleName)
    {
        string recordPath = Path.Combine(
            FindRepoRoot(),
            "evidence",
            "r-q108-ready-gate",
            "ado-appendchunk-and-readonly-actions-accdb-mdb",
            "r-q108-ready-gate.ado-appendchunk-and-readonly-actions-accdb-mdb.1f936240d0.a1.json");
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        HandleEvent kept = record.Capture!.Events.OfType<HandleEvent>().Last(h =>
            h.Op == "read" && h.Handle == handleName && h.Success && h.Bytes is not null);
        string oraclePath = TempPath(Path.GetExtension(candidatePath));
        File.WriteAllBytes(oraclePath, Convert.FromHexString(kept.Bytes!));

        List<string> oracleRows = ReadTableTRows(oraclePath);
        List<string> candidateRows = ReadTableTRows(candidatePath);
        Assert.Equal(oracleRows, candidateRows);
    }

    private List<string> ReadTableTRows(string dbPath)
    {
        var rows = new List<string>();
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", dbPath, false, true)));
        try
        {
            DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, B, M FROM T ORDER BY ID", 4)));
            try
            {
                DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
                DispatchObject fId = Recover<DispatchObject>(Ok(Get(fields, "Item", "ID")));
                DispatchObject fB = Recover<DispatchObject>(Ok(Get(fields, "Item", "B")));
                DispatchObject fM = Recover<DispatchObject>(Ok(Get(fields, "Item", "M")));
                while (!BoolValue(Ok(Get(rs, "EOF"))))
                {
                    int id = Int32Value(Ok(Get(fId, "Value")));
                    CallResult bRes = Ok(Get(fB, "Value"));
                    VarType bVt = bRes.HasScalar ? (VarType)bRes.Scalar.Vt : bRes.Value!.Type;
                    string bDesc;
                    if (bVt == VarType.Null)
                    {
                        bRes.Value?.Dispose();
                        bDesc = "NULL";
                    }
                    else
                    {
                        bDesc = "0x" + Convert.ToHexStringLower(BytesValue(bRes));
                    }
                    CallResult mRes = Ok(Get(fM, "Value"));
                    VarType mVt = mRes.HasScalar ? (VarType)mRes.Scalar.Vt : mRes.Value!.Type;
                    string mDesc;
                    if (mVt == VarType.Null)
                    {
                        mRes.Value?.Dispose();
                        mDesc = "NULL";
                    }
                    else
                    {
                        mDesc = $"\"{TextValue(mRes)}\"";
                    }
                    rows.Add($"ID={id} B={bDesc} M={mDesc}");
                    Ok(Method(rs, "MoveNext"));
                }
            }
            finally
            {
                _ = Method(rs, "Close");
            }
        }
        finally
        {
            Ok(Method(db, "Close"));
        }
        return rows;
    }

    private static string FindRepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
