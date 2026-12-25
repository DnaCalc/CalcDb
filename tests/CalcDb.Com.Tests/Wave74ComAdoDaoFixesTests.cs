using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 74 COM / ADO / ADOX / DAO regression tests (R-ADO-1, R-ADOX-1, R-DAO-1, R-LOCK-3, II-12, W-08, W-09):
/// <list type="bullet">
///   <item>BUG-CRB-131: async-connect readiness across Connection/Command/Recordset/ADOX, Stream line-read safety
///     (UTF-8 BOM deferral + line-prefix scan, Unicode O(L) line scan, ASCII refusal), ClientRowBuffer 1-based/2D
///     SAFEARRAY bounds + adVarBinary DefinedSize + adNumeric (Precision, NumericScale) rescaling/bounds,
///     fabricated Recordset.Open Missing trailing args, Command bool execution state reset/restore/async guard,
///     and ComplexChildRecordset closed Fields 3420 + Move validation.</item>
///   <item>BUG-CRB-122: Resync(adAffectAll) over full buffer (excluding Purged) + fabricated guard + CancelBatch
///     refusal text, multi-workspace LockerId attribution in InProcessFileCoordinator, linked-target overlay in
///     ResolveTableComplexColumnDaoType / ResolveComplexValueColumns, and ADOX unrecorded native type refusal
///     (NotModelled.AdoxColumnNativeType) + hidden system column filtering.</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave74ComAdoDaoFixesTests : ComManagedTestBase
{
    private const string MvTextFixture = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba"; // r-cplx-rebuild-cx-mv-text.accdb
    private const string BigIntFixture = "b3d92d52ac8e5ec84585b25d656969a06c0eda71bbdadfe9244a637a4f54c606"; // r-fmt-1-accdb-bigint.accdb

    private AdoStreamObject CreateAdoStream()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<AdoStreamObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<AdoxCatalogObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private static CallResult PutRawCell(DispatchObject target, string member, nint rawCell)
    {
        var decl = target.Declaration.Member(member, Declarations.InvokeKind.PropertyPut);
        return target.Run(decl, [rawCell]);
    }

    // -------------------------------------------------------------------------
    // 1. BUG-CRB-131: Async-connect readiness across Connection / Command / Recordset / ADOX
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb131_AsyncConnectReadiness_GuardsConnectionAccessorsCommandRecordsetAndAdox()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'alpha')", 128));
        Ok(Method(seed, "Close"));

        // Start async connect (adAsyncConnect = 16; r-q62-ready-gate/ado-async-and-open-schema-edges-accdb b4f49df021.a1 calls 55..59).
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        Ok(Put(Item(props, "Data Source"), "Value", path));
        // Pre-allocate sibling COM objects before starting the 25 ms async-connect window so
        // object construction / first-run JIT does not eat into the adStateConnecting window.
        AdoCommandObject cmd = CreateAdoCommand();
        AdoRecordsetObject rs = CreateAdoRecordset();
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(Method(cn, "Open", Missing(), Missing(), Missing(), 16));

        int connecting = unchecked((int)0x800A0E81);
        Assert.Equal(connecting, Fail(Get(cn, "Provider")).Scode);
        Assert.Equal(connecting, Fail(Get(cn, "Mode")).Scode);
        Assert.Equal(connecting, Fail(Get(cn, "CursorLocation")).Scode);
        Assert.Equal(connecting, Fail(Put(cn, "CursorLocation", 3)).Scode);
        Assert.Equal(connecting, Fail(Get(cn, "CommandTimeout")).Scode);
        Assert.Equal(connecting, Fail(Put(cn, "CommandTimeout", 45)).Scode);
        Assert.Equal(connecting, Fail(Get(cn, "ConnectionTimeout")).Scode);
        Assert.Equal(connecting, Fail(Get(cn, "IsolationLevel")).Scode);
        Assert.Equal(connecting, Fail(Put(cn, "IsolationLevel", 4096)).Scode);
        Assert.Equal(connecting, Fail(Get(cn, "Attributes")).Scode);
        Assert.Equal(connecting, Fail(Put(cn, "Attributes", 0)).Scode);

        Assert.Equal(connecting, Fail(PutRef(cmd, "ActiveConnection", cn)).Scode);
        Assert.Equal(connecting, Fail(Method(rs, "Open", "SELECT ID, V FROM T", cn, 3, 1, 1)).Scode);
        Assert.Equal(connecting, Fail(PutRef(cat, "ActiveConnection", cn)).Scode);

        // Helper that invokes an operation directly (WITHOUT calling cn.State) until the background async connect settles.
        CallResult WaitSettle(Func<CallResult> invoke)
        {
            long deadline = Environment.TickCount64 + 15_000;
            while (true)
            {
                CallResult res = invoke();
                if (res.Failure?.Scode != connecting || Environment.TickCount64 >= deadline)
                {
                    return res;
                }
                Thread.Sleep(15);
            }
        }

        // Settle via Recordset.Open directly (without touching cn.State beforehand).
        Ok(WaitSettle(() => Method(rs, "Open", "SELECT ID, V FROM T", cn, 3, 1, 1)));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
        Ok(Method(rs, "Close"));

        // Now verify a second async-opened connection settles directly via Command.ActiveConnection, ADOX, and GetProvider.
        AdoConnectionObject cn2 = CreateAdoConnection();
        Ok(Put(cn2, "Provider", AceProvider));
        DispatchObject props2 = Recover<DispatchObject>(Ok(Get(cn2, "Properties")));
        Ok(Put(Item(props2, "Data Source"), "Value", path));
        Ok(Method(cn2, "Open", Missing(), Missing(), Missing(), 16));
        Ok(WaitSettle(() => PutRef(cmd, "ActiveConnection", cn2)));
        Ok(Put(cmd, "CommandText", "SELECT ID FROM T"));
        Assert.Equal(88, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cmd, "Properties"))), "Count"))));
        DispatchObject cmdRs = Recover<DispatchObject>(Ok(Method(cmd, "Execute")));
        Ok(Method(cmdRs, "Close"));

        AdoConnectionObject cn3 = CreateAdoConnection();
        Ok(Put(cn3, "Provider", AceProvider));
        DispatchObject props3 = Recover<DispatchObject>(Ok(Get(cn3, "Properties")));
        Ok(Put(Item(props3, "Data Source"), "Value", path));
        Ok(Method(cn3, "Open", Missing(), Missing(), Missing(), 16));
        Ok(WaitSettle(() => PutRef(cat, "ActiveConnection", cn3)));
        Assert.True(Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cat, "Tables"))), "Count"))) >= 1);

        AdoConnectionObject cn4 = CreateAdoConnection();
        Ok(Put(cn4, "Provider", AceProvider));
        DispatchObject props4 = Recover<DispatchObject>(Ok(Get(cn4, "Properties")));
        Ok(Put(Item(props4, "Data Source"), "Value", path));
        Ok(Method(cn4, "Open", Missing(), Missing(), Missing(), 16));
        Assert.Equal(AceProvider, TextValue(Ok(WaitSettle(() => Get(cn4, "Provider")))));
        Assert.Equal(15, Int32Value(Ok(Get(cn4, "ConnectionTimeout"))));
        Assert.Equal(1, Int32Value(Ok(Get(cn4, "State"))));

        // Missing-file async connect settled via GetProvider surfaces 0x80004005 (b4f49df021.a1 call 171).
        AdoConnectionObject cnBad = CreateAdoConnection();
        Ok(Put(cnBad, "Provider", AceProvider));
        DispatchObject propsBad = Recover<DispatchObject>(Ok(Get(cnBad, "Properties")));
        Ok(Put(Item(propsBad, "Data Source"), "Value", Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.accdb")));
        Ok(Method(cnBad, "Open", Missing(), Missing(), Missing(), 16));
        Assert.Equal(unchecked((int)0x80004005), Fail(WaitSettle(() => Get(cnBad, "Provider"))).Scode);
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-131: Stream UTF-8 BOM safety, Unicode O(L) line scan, ASCII refusal
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb131_StreamLineReads_Utf8PrefixSafetyUnicodeScanAndAsciiRefusal()
    {
        // UTF-8 stream: BOM + "ok1\n" + invalid UTF-8 0xFF + "\nok3".
        // Line 1 ReadText(-2) must succeed without tripping over invalid UTF-8 on line 2.
        AdoStreamObject stUtf8 = CreateAdoStream();
        Ok(Put(stUtf8, "Type", 1));
        Ok(Method(stUtf8, "Open"));
        Ok(Method(stUtf8, "Write", new byte[] { 0xEF, 0xBB, 0xBF, (byte)'o', (byte)'k', (byte)'1', (byte)'\n', 0xFF, (byte)'\n', (byte)'o', (byte)'k', (byte)'3' }));
        Ok(Put(stUtf8, "Position", 0));
        Ok(Put(stUtf8, "Type", 2));
        Ok(Put(stUtf8, "Charset", "utf-8"));
        Ok(Put(stUtf8, "LineSeparator", 10)); // adLF

        Assert.Equal("ok1", TextValue(Ok(Method(stUtf8, "ReadText", -2))));
        int posAfterLine1 = Int32Value(Ok(Get(stUtf8, "Position")));
        Assert.Equal(7, posAfterLine1);

        // Line 2 has invalid UTF-8 -> 0x80070057 and Position stays at 7.
        Assert.Equal(unchecked((int)0x80070057), Fail(Method(stUtf8, "ReadText", -2)).Scode);
        Assert.Equal(7, Int32Value(Ok(Get(stUtf8, "Position"))));
        Assert.Equal(unchecked((int)0x80070057), Fail(Method(stUtf8, "SkipLine")).Scode);
        Assert.Equal(7, Int32Value(Ok(Get(stUtf8, "Position"))));
        Ok(Method(stUtf8, "Close"));

        // UTF-8 stream with invalid byte on line 1 right after BOM: ReadText(-2), ReadText(-1), SkipLine must leave Position=0.
        AdoStreamObject stBadLine1 = CreateAdoStream();
        Ok(Put(stBadLine1, "Type", 1));
        Ok(Method(stBadLine1, "Open"));
        Ok(Method(stBadLine1, "Write", new byte[] { 0xEF, 0xBB, 0xBF, 0xFF, (byte)'\n', (byte)'x' }));
        Ok(Put(stBadLine1, "Position", 0));
        Ok(Put(stBadLine1, "Type", 2));
        Ok(Put(stBadLine1, "Charset", "utf-8"));
        Ok(Put(stBadLine1, "LineSeparator", 10));

        Assert.Equal(unchecked((int)0x80070057), Fail(Method(stBadLine1, "ReadText", -2)).Scode);
        Assert.Equal(0, Int32Value(Ok(Get(stBadLine1, "Position"))));
        Assert.Equal(unchecked((int)0x80070057), Fail(Method(stBadLine1, "SkipLine")).Scode);
        Assert.Equal(0, Int32Value(Ok(Get(stBadLine1, "Position"))));
        Assert.Equal(unchecked((int)0x80070057), Fail(Method(stBadLine1, "ReadText", -1)).Scode);
        Assert.Equal(0, Int32Value(Ok(Get(stBadLine1, "Position"))));
        Ok(Method(stBadLine1, "Close"));

        // Unicode stream with CRLF, embedded NUL, and SkipLine (c6bc00e0c6.a1 calls 207..235; r-q-ado-misc/stream-text-ops #21).
        AdoStreamObject stUni = CreateAdoStream();
        Ok(Method(stUni, "Open"));
        Ok(Method(stUni, "WriteText", "line1", 1));
        Ok(Method(stUni, "WriteText", "line2", 1));
        Ok(Method(stUni, "WriteText", "A\0B\r\nC", 0));
        Ok(Put(stUni, "Position", 0));
        Assert.Equal("line1", TextValue(Ok(Method(stUni, "ReadText", -2))));
        Ok(Method(stUni, "SkipLine"));
        // Embedded NUL stops CRLF scan and consumes to EOS.
        Assert.Equal("A\0B\r\nC", TextValue(Ok(Method(stUni, "ReadText", -2))));
        Assert.True(BoolValue(Ok(Get(stUni, "EOS"))));
        Ok(Method(stUni, "Close"));

        // Unrecorded Charset="ascii" ReadText(adReadLine) and SkipLine stay honestly refused.
        AdoStreamObject stAscii = CreateAdoStream();
        Ok(Put(stAscii, "Charset", "ascii"));
        Ok(Method(stAscii, "Open"));
        Ok(Method(stAscii, "WriteText", "abc\r\ndef", 0));
        Ok(Put(stAscii, "Position", 0));
        Assert.StartsWith("NotModelled.AdoStreamReadTextAsciiCount", Fail(Method(stAscii, "ReadText", -2)).Description, StringComparison.Ordinal);
        Assert.StartsWith("NotModelled.AdoStreamSkipLineBeforeEos", Fail(Method(stAscii, "SkipLine")).Description, StringComparison.Ordinal);
        Ok(Method(stAscii, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. BUG-CRB-131: ClientRowBuffer SAFEARRAY bounds, adVarBinary DefinedSize, adNumeric rescale/bounds
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb131_ClientRowBuffer_SafeArrayBoundsVarBinarySizeAndNumericPrecisionScale()
    {
        string path = TempPath(".accdb");
        AdoConnectionObject cn = CreateAdoConnection();
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Close"));

        cn = OpenAceConnection(path);
        Ok(Method(cn, "Execute", "CREATE TABLE TNum (ID LONG CONSTRAINT PK_TNum PRIMARY KEY, Bin VARBINARY(4), Num DECIMAL(5, 2))", Missing(), 128));
        Ok(Method(cn, "Execute", "INSERT INTO TNum (ID, Num) VALUES (1, 10.50)", Missing(), 128));

        // 3a) Live client batch (3,3,4): test CoerceForClientColumn for adNumeric (131).
        // (Live client SELECT with Binary column guards puts via _liveBinaryGuard, so test Binary via disconnected ADTG below
        // and also verify Decimal precision/scale rescaling on BOTH live client and disconnected.)
        AdoRecordsetObject rsLive = CreateAdoRecordset();
        Ok(Put(rsLive, "CursorLocation", 3));
        Ok(Method(rsLive, "Open", "SELECT ID, Num FROM TNum ORDER BY ID", cn, 3, 4, 1));
        DispatchObject fNum = Item(Recover<DispatchObject>(Ok(Get(rsLive, "Fields"))), "Num");

        // Exact rescale: 12.3 -> 12.30 (scale 2); 12.300 -> 12.30 (scale 2).
        Ok(Put(fNum, "Value", "12.3"));
        CallResult v1 = Ok(Get(fNum, "Value"));
        DecimalValue d1 = v1.Value!.AsDecimal();
        Assert.Equal((byte)2, d1.Scale);
        Assert.Equal(12.30m, d1.ToDecimal());

        Ok(Put(fNum, "Value", "12.300"));
        CallResult v2 = Ok(Get(fNum, "Value"));
        DecimalValue d2 = v2.Value!.AsDecimal();
        Assert.Equal((byte)2, d2.Scale);
        Assert.Equal(12.30m, d2.ToDecimal());

        // Excess fractional digits (12.345 -> unrecorded rounding/truncation/error) refuse explicitly with NotModelled.AdoClientNumericScale;
        // over-precision (1000 -> 1000.00 needs 6 digits > 5) fails 0x80040E21.
        Failure liveOverScale = Fail(Put(fNum, "Value", "12.345"));
        Assert.Equal(HResults.E_NOTIMPL, liveOverScale.Scode);
        Assert.StartsWith("NotModelled.AdoClientNumericScale:", liveOverScale.Description, StringComparison.Ordinal);
        Assert.Equal(unchecked((int)0x80040E21), Fail(Put(fNum, "Value", "1000")).Scode);
        Ok(Method(rsLive, "Close"));

        // 3b) Disconnected ADTG persisted Recordset with both Bin VARBINARY(4) and Num DECIMAL(5, 2):
        // exercises CoerceForDisconnectedColumn + VariantEquals.
        AdoRecordsetObject rsSrc = CreateAdoRecordset();
        Ok(Put(rsSrc, "CursorLocation", 3));
        Ok(Method(rsSrc, "Open", "SELECT ID, Bin, Num FROM TNum ORDER BY ID", cn, 3, 4, 1));
        AdoStreamObject stm = CreateAdoStream();
        Ok(Method(rsSrc, "Save", stm, 0)); // adPersistADTG = 0
        Ok(Method(rsSrc, "Close"));

        Ok(Put(stm, "Position", 0));
        AdoRecordsetObject rsDisc = CreateAdoRecordset();
        Ok(Method(rsDisc, "Open", stm));
        DispatchObject discFields = Recover<DispatchObject>(Ok(Get(rsDisc, "Fields")));
        DispatchObject fDiscBin = Item(discFields, "Bin");
        DispatchObject fDiscNum = Item(discFields, "Num");

        // 1-based VB6/VBA SAFEARRAY (lBound = 1, count = 3) must succeed without crashing!
        nint psaOneBased = SafeArrays.Create(VarType.UI1, (1, 3));
        byte* ptr1 = (byte*)SafeArrays.ElementPointer(psaOneBased, 1);
        ptr1[0] = 0xAA;
        ptr1[1] = 0xBB;
        ptr1[2] = 0xCC;
        using (OwnedVariant oneBasedVar = OwnedVariant.TakeArray(psaOneBased, VarType.UI1))
        {
            Ok(PutRawCell(fDiscBin, "Value", (nint)oneBasedVar.Pointer));
        }
        CallResult readBin = Ok(Get(fDiscBin, "Value"));
        nint outPsa = readBin.Value!.Pointer->Pointer;
        (int Lower, int Count)[] outShape = SafeArrays.Shape(outPsa);
        Assert.Single(outShape);
        Assert.Equal(3, outShape[0].Count);
        byte[] outBytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(outPsa, outShape[0].Lower), 3).ToArray();
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC }, outBytes);

        // 2D SAFEARRAY fails 0x80040E21.
        nint psa2D = SafeArrays.Create(VarType.UI1, (0, 2), (0, 2));
        using (OwnedVariant var2D = OwnedVariant.TakeArray(psa2D, VarType.UI1))
        {
            Assert.Equal(unchecked((int)0x80040E21), Fail(PutRawCell(fDiscBin, "Value", (nint)var2D.Pointer)).Scode);
        }

        // adVarBinary(204) length > DefinedSize (5 > 4) fails 0x80040E21.
        Assert.Equal(unchecked((int)0x80040E21), Fail(Put(fDiscBin, "Value", new byte[] { 1, 2, 3, 4, 5 })).Scode);

        // Disconnected adNumeric(131): rescaling and precision/scale bounds match live client.
        Ok(Put(fDiscNum, "Value", "999.9"));
        DecimalValue discDec = Ok(Get(fDiscNum, "Value")).Value!.AsDecimal();
        Assert.Equal((byte)2, discDec.Scale);
        Assert.Equal(999.90m, discDec.ToDecimal());
        Failure discOverScale = Fail(Put(fDiscNum, "Value", "1.234"));
        Assert.Equal(HResults.E_NOTIMPL, discOverScale.Scode);
        Assert.StartsWith("NotModelled.AdoClientNumericScale:", discOverScale.Description, StringComparison.Ordinal);
        Assert.Equal(unchecked((int)0x80040E21), Fail(Put(fDiscNum, "Value", "1000")).Scode);

        Ok(Method(rsDisc, "Close"));
        Ok(Method(stm, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. BUG-CRB-131: Fabricated Recordset.Open Missing args + Command bool state
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb131_FabricatedRecordsetOpenMissingArgs_And_CommandBoolStateResetRestore()
    {
        // 4a) Fabricated connectionless Recordset.Open with explicit VT_ERROR/DISP_E_PARAMNOTFOUND Missing trailing args.
        AdoRecordsetObject fab = CreateAdoRecordset();
        DispatchObject fabFields = Recover<DispatchObject>(Ok(Get(fab, "Fields")));
        Ok(Method(fabFields, "Append", "Id", 3));
        Ok(Method(fabFields, "Append", "Label", 202, 20));
        Ok(Method(fab, "Open", Missing(), Missing(), Missing(), Missing(), Missing()));
        Assert.Equal(1, Int32Value(Ok(Get(fab, "State"))));
        Ok(Method(fab, "AddNew"));
        Ok(Put(Item(fabFields, "Id"), "Value", 7));
        Ok(Put(Item(fabFields, "Label"), "Value", "ok"));
        Ok(Method(fab, "Update"));
        Assert.Equal(1, Int32Value(Ok(Get(fab, "RecordCount"))));
        Ok(Method(fab, "Close"));

        // 4b) CommandObject adBoolean(11) parameter state (r-q76-lab-ready-gate c6bc00e0c6.a1 calls 46..59, 148..171):
        // - Refused adAsyncExecute (16) does not mark executed prematurely.
        // - Transiently setting False -> True -> False before Execute (or through VT_NULL) does not poison.
        // - Executing with the opposite bool fails 0x80040E07 and stays sticky on non-null restore (cmdL #55-#57).
        // - Rebinding ActiveConnection resets bool execution state so True now succeeds!
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE DBool (Id LONG PRIMARY KEY, V YESNO)", 128));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn1 = OpenAceConnection(path);
        AdoConnectionObject cn2 = OpenAceConnection(path);

        AdoCommandObject cmd = CreateAdoCommand();
        Ok(PutRef(cmd, "ActiveConnection", cn1));
        Ok(Put(cmd, "CommandText", "INSERT INTO DBool VALUES (?, ?)"));
        DispatchObject prms = Recover<DispatchObject>(Ok(Get(cmd, "Parameters")));
        DispatchObject p1 = Recover<DispatchObject>(Ok(Method(cmd, "CreateParameter", "p1", 3, 1, 4, 1)));
        DispatchObject p2 = Recover<DispatchObject>(Ok(Method(cmd, "CreateParameter", "p2", 11, 1, 2, true)));
        Ok(Method(prms, "Append", p1));
        Ok(Method(prms, "Append", p2));

        // Attempt with adAsyncExecute (16): refused and must NOT mark p2 executed!
        Failure asyncFail = Fail(Method(cmd, "Execute", Missing(), Missing(), 16 | 128));
        Assert.Equal(HResults.E_NOTIMPL, asyncFail.Scode);
        // Flip p2 to False before any synchronous execution succeeded -> first real execute with False succeeds!
        Ok(Put(p2, "Value", false));
        Ok(Method(cmd, "Execute", Missing(), Missing(), 128));

        // Setting VT_NULL then restoring initial executed value (False), or flipping True -> False before executing, does NOT poison!
        Ok(Put(p1, "Value", 2));
        Ok(Put(p2, "Value", DbNull()));
        Ok(Method(cmd, "Execute", Missing(), Missing(), 128));
        Ok(Put(p1, "Value", 3));
        Ok(Put(p2, "Value", true));
        Ok(Put(p2, "Value", false));
        Ok(Method(cmd, "Execute", Missing(), Missing(), 128));

        // Now executing with the opposite bool (False -> True) fails 0x80040E07 (c6bc00e0c6.a1 calls 167..171)
        // and stays sticky even if restored to False (c6bc00e0c6.a1 cmdL calls 51..57).
        Ok(Put(p1, "Value", 4));
        Ok(Put(p2, "Value", true));
        Assert.Equal(unchecked((int)0x80040E07), Fail(Method(cmd, "Execute", Missing(), Missing(), 128)).Scode);
        Ok(Put(p2, "Value", false));
        Assert.Equal(unchecked((int)0x80040E07), Fail(Method(cmd, "Execute", Missing(), Missing(), 128)).Scode);

        // Rebind ActiveConnection to cn2 -> resets bool execution state so True now succeeds!
        Ok(Put(p2, "Value", true));
        Ok(PutRef(cmd, "ActiveConnection", cn2));
        Ok(Method(cmd, "Execute", Missing(), Missing(), 128));
    }

    // -------------------------------------------------------------------------
    // 5. BUG-CRB-131: ComplexChildRecordset closed Fields 3420 + Move validation
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb131_ComplexChildRecordset_ClosedFields3420_And_MoveValidation()
    {
        string path = CopyFixture(MvTextFixture, ".accdb");
        DatabaseObject db = OpenDaoPath(path);
        DispatchObject parent = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenDynaset)));
        DispatchObject parentFields = Recover<DispatchObject>(Ok(Get(parent, "Fields")));

        // Locate a row with >= 2 complex values and an empty row (or create one).
        Ok(Method(parent, "MoveFirst"));
        DispatchObject child = Recover<DispatchObject>(Ok(Get(Item(parentFields, "Tags"), "Value")));
        int count = Int32Value(Ok(Get(child, "RecordCount")));
        Assert.True(count >= 1);

        // Required numeric Rows validation (missing/non-numeric -> DISP_E_TYPEMISMATCH, overflow -> DISP_E_OVERFLOW).
        Assert.Equal(HResults.DISP_E_TYPEMISMATCH, Fail(Method(child, "Move", Missing())).Scode);
        Assert.Equal(HResults.DISP_E_TYPEMISMATCH, Fail(Method(child, "Move", "abc")).Scode);
        Assert.Equal(HResults.DISP_E_OVERFLOW, Fail(Method(child, "Move", 3000000000.0)).Scode);

        // Move(0) on current row succeeds; moving past EOF then Move(0) or Move(1) fails DAO 3021.
        Ok(Method(child, "Move", 0));
        Ok(Method(child, "MoveLast"));
        Ok(Method(child, "MoveNext")); // at EOF
        Assert.True(BoolValue(Ok(Get(child, "EOF"))));
        Assert.Equal(3021, Fail(Method(child, "Move", 0)).Number);
        Assert.Equal(3021, Fail(Method(child, "Move", 1)).Number);
        // Move(-1) from EOF returns to last row.
        Ok(Method(child, "Move", -1));
        Assert.False(BoolValue(Ok(Get(child, "EOF"))));

        // Move before BOF -> Move(0) and Move(-1) fail DAO 3021; Move(1) returns to first row.
        Ok(Method(child, "MoveFirst"));
        Ok(Method(child, "MovePrevious")); // at BOF
        Assert.True(BoolValue(Ok(Get(child, "BOF"))));
        Assert.Equal(3021, Fail(Method(child, "Move", 0)).Number);
        Assert.Equal(3021, Fail(Method(child, "Move", -1)).Number);
        Ok(Method(child, "Move", 1));
        Assert.False(BoolValue(Ok(Get(child, "BOF"))));

        // After Close, child.Fields fails DAO 3420 (not returning a live Fields collection).
        Ok(Method(child, "Close"));
        Assert.Equal(3420, Fail(Get(child, "Fields")).Number);

        // Insert an empty-MV parent row and verify Move(0/1/-1) on empty child (BOF && EOF) all fail DAO 3021.
        Ok(Method(parent, "AddNew"));
        Ok(Put(Item(parentFields, "ID"), "Value", 999));
        Ok(Method(parent, "Update"));
        Ok(Method(parent, "MoveLast"));
        DispatchObject emptyChild = Recover<DispatchObject>(Ok(Get(Item(parentFields, "Tags"), "Value")));
        Assert.Equal(0, Int32Value(Ok(Get(emptyChild, "RecordCount"))));
        Assert.True(BoolValue(Ok(Get(emptyChild, "BOF"))));
        Assert.True(BoolValue(Ok(Get(emptyChild, "EOF"))));
        Assert.Equal(3021, Fail(Method(emptyChild, "Move", 0)).Number);
        Assert.Equal(3021, Fail(Method(emptyChild, "Move", 1)).Number);
        Assert.Equal(3021, Fail(Method(emptyChild, "Move", -1)).Number);
        Ok(Method(emptyChild, "Close"));
        Ok(Method(parent, "Close"));
    }

    // -------------------------------------------------------------------------
    // 6. BUG-CRB-122: Resync(adAffectAll) under Filter, fabricated guard, CancelBatch refusal text
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb122_ResyncAffectAllUnderFilter_FabricatedGuard_And_CancelBatchRefusalText()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE TR (ID LONG PRIMARY KEY, V LONG)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO TR VALUES (1, 10)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO TR VALUES (2, 20)", 128));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn1 = OpenAceConnection(path);
        AdoConnectionObject cn2 = OpenAceConnection(path);

        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT ID, V FROM TR ORDER BY ID", cn1, 3, 4, 1));

        // Filter on V = 10 so only row 1 is in cb.View; then mutate row 2 externally to V = 10
        // and verify Resync(adAffectAll=3, adResyncAllValues=2) refreshes row 2 AND bumps buffer version so cb.View updates!
        Ok(Put(rs, "Filter", "V = 10"));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));

        // Mutate BOTH rows through second connection (row 1 -> 100, row 2 -> 10).
        Ok(Method(cn2, "Execute", "UPDATE TR SET V = 100 WHERE ID = 1", Missing(), 128));
        Ok(Method(cn2, "Execute", "UPDATE TR SET V = 10 WHERE ID = 2", Missing(), 128));

        // Resync(adAffectAll = 3, adResyncAllValues = 2) must resync ALL non-purged rows in cb.Buffer.Rows
        // and re-evaluate the active Filter so row 2 enters cb.View while row 1 leaves!
        Ok(Method(rs, "Resync", 3, 2));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(2, Int32Value(Ok(Get(Item(flds, "ID"), "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(Item(flds, "V"), "Value"))));

        Ok(Put(rs, "Filter", 0)); // adFilterNone
        Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(100, Int32Value(Ok(Get(Item(flds, "V"), "Value"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(10, Int32Value(Ok(Get(Item(flds, "V"), "Value"))));

        // Pending batch Delete + Resync(adAffectAll, adResyncAllValues) refuses honestly instead of resurrecting.
        Ok(Method(rs, "Delete"));
        Failure resyncDel = Fail(Method(rs, "Resync", 3, 2));
        Assert.Equal(HResults.E_NOTIMPL, resyncDel.Scode);
        Assert.StartsWith("NotModelled.AdoResyncPendingDeletedRow:", resyncDel.Description, StringComparison.Ordinal);
        Ok(Method(rs, "Close"));

        // Fabricated connectionless Recordset: CancelBatch says "CancelBatch" (not "UpdateBatch"), Resync has explicit refusal.
        AdoRecordsetObject fab = CreateAdoRecordset();
        DispatchObject fabFields = Recover<DispatchObject>(Ok(Get(fab, "Fields")));
        Ok(Method(fabFields, "Append", "ID", 3));
        Ok(Method(fab, "Open"));
        Failure cancelFab = Fail(Method(fab, "CancelBatch"));
        Assert.Equal(HResults.E_NOTIMPL, cancelFab.Scode);
        Assert.Contains("Recordset.CancelBatch", cancelFab.Description, StringComparison.Ordinal);
        Failure resyncFab = Fail(Method(fab, "Resync"));
        Assert.Equal(HResults.E_NOTIMPL, resyncFab.Scode);
        Assert.Contains("Recordset.Resync", resyncFab.Description, StringComparison.Ordinal);
        Ok(Method(fab, "Close"));
    }

    // -------------------------------------------------------------------------
    // 7. BUG-CRB-122: Multi-workspace LockerId attribution & linked-target complex overlay
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb122_MultiWorkspaceLockerAttribution_DoesNotConflateSiblingWatchers()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE T1 (ID LONG PRIMARY KEY, V TEXT(40))", 128));
        Ok(Method(seed, "Execute", "CREATE TABLE T2 (ID LONG PRIMARY KEY, V TEXT(40))", 128));
        Ok(Method(seed, "Execute", "INSERT INTO T1 VALUES (1, 'orig1')", 128));
        Ok(Method(seed, "Execute", "INSERT INTO T2 VALUES (1, 'orig2')", 128));
        Ok(Method(seed, "Close"));

        // Two DAO workspaces sharing one pooled ComDatabaseSession + one independent ADO connection.
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        WorkspaceObject ws1 = Recover<WorkspaceObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), "Item", 0)));
        WorkspaceObject ws2 = Recover<WorkspaceObject>(Ok(Method(eng, "CreateWorkspace", "ws2", "Admin", "")));
        DatabaseObject db1 = Recover<DatabaseObject>(Ok(Method(ws1, "OpenDatabase", path, false, false)));
        DatabaseObject db2 = Recover<DatabaseObject>(Ok(Method(ws2, "OpenDatabase", path, false, false)));
        Assert.Same(db1.Session, db2.Session);

        AdoConnectionObject cn = OpenAceConnection(path);
        // Prime ADO page cache for both T1 and T2.
        DispatchObject prime1 = Recover<DispatchObject>(Ok(Method(cn, "Execute", "SELECT V FROM T1 WHERE ID = 1")));
        Assert.Equal("orig1", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(prime1, "Fields"))), "V"), "Value"))));
        Ok(Method(prime1, "Close"));
        DispatchObject prime2 = Recover<DispatchObject>(Ok(Method(cn, "Execute", "SELECT V FROM T2 WHERE ID = 1")));
        Assert.Equal("orig2", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(prime2, "Fields"))), "V"), "Value"))));
        Ok(Method(prime2, "Close"));

        // ws1 begins a transaction and locks T1's page.
        Ok(Method(ws1, "BeginTrans"));
        Ok(Method(db1, "Execute", "UPDATE T1 SET V = 'ws1_new' WHERE ID = 1", 128));

        // ADO collides with ws1's lock -> registers conflict watcher against ws1's LockerId only.
        Failure lockFail = Fail(Method(cn, "Execute", "UPDATE T1 SET V = 'ado_blocked' WHERE ID = 1", Missing(), 128));
        Assert.Equal(unchecked((int)0x80004005), lockFail.Scode);

        // ws2 runs an unrelated transaction on T2 and commits:
        // must NOT push T2 pages to ADO's conflict-invalidated set AND must NOT clear ws1's conflict watcher!
        Ok(Method(ws2, "BeginTrans"));
        Ok(Method(db2, "Execute", "UPDATE T2 SET V = 'ws2_new' WHERE ID = 1", 128));
        Ok(Method(ws2, "CommitTrans"));

        // ADO has NOT refreshed T2 via DBEngine.Idle(8) and never conflicted with ws2 -> T2 still reads cached 'orig2'!
        DispatchObject checkT2 = Recover<DispatchObject>(Ok(Method(cn, "Execute", "SELECT V FROM T2 WHERE ID = 1")));
        Assert.Equal("orig2", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(checkT2, "Fields"))), "V"), "Value"))));
        Ok(Method(checkT2, "Close"));

        // Now ws1 commits: because ws1's watcher survived ws2's settle, ADO sees ws1's committed T1 update immediately!
        Ok(Method(ws1, "CommitTrans"));
        DispatchObject checkT1 = Recover<DispatchObject>(Ok(Method(cn, "Execute", "SELECT V FROM T1 WHERE ID = 1")));
        Assert.Equal("ws1_new", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(checkT1, "Fields"))), "V"), "Value"))));
        Ok(Method(checkT1, "Close"));

        Ok(Method(db2, "Close"));
        Ok(Method(db1, "Close"));
        Ok(Method(ws2, "Close"));
    }

    [Fact]
    public void BugCrb122_LinkedComplexMetadata_ReadsInProcessPooledLinkedOverlay()
    {
        string backPath = CopyFixture(MvTextFixture, ".accdb");
        string frontPath = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), "Item", 0)));
        DatabaseObject front = Recover<DatabaseObject>(Ok(Method(ws, "CreateDatabase", frontPath, DbLangGeneral, DbVersion120)));

        // Link table T from backPath into front.
        DispatchObject td = Recover<DispatchObject>(Ok(Method(front, "CreateTableDef", "TLink", 0, "T", ";DATABASE=" + backPath)));
        Ok(Method(Recover<DispatchObject>(Ok(Get(front, "TableDefs"))), "Append", td));

        // Open backend in the same workspace and begin a transaction so pooled.Session.Cache has an active schema/page overlay.
        DatabaseObject back = Recover<DatabaseObject>(Ok(Method(ws, "OpenDatabase", backPath, false, false)));
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(back, "Execute", "CREATE TABLE AuxOverlay (X LONG)", 128));

        // Reading linked TableDef complex Field.Type (dbComplexText = 109) and ComplexType.Fields goes through
        // ResolveTableComplexColumnDaoType and ResolveComplexValueColumns with _workspace.Transactions.OverlayOf(pooled.Session.Cache).
        TableDefObject linkedTd = Recover<TableDefObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(front, "TableDefs"))), "Item", "TLink")));
        DispatchObject tagsField = Item(Recover<DispatchObject>(Ok(Get(linkedTd, "Fields"))), "Tags");
        Assert.Equal(109, Int16Value(Ok(Get(tagsField, "Type"))));
        DispatchObject complexType = Recover<DispatchObject>(Ok(Get(tagsField, "ComplexType")));
        DispatchObject valueFields = Recover<DispatchObject>(Ok(Get(complexType, "Fields")));
        Assert.Equal(1, Int16Value(Ok(Get(valueFields, "Count"))));
        Assert.Equal("Value", TextValue(Ok(Get(Item(valueFields, 0), "Name"))));

        Ok(Method(ws, "Rollback"));
        Ok(Method(back, "Close"));
        Ok(Method(front, "Close"));
    }

    // -------------------------------------------------------------------------
    // 8. BUG-CRB-122: ADOX unrecorded native type refusal + hidden system column filter
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb122_AdoxUnrecordedNativeTypesRefuseExplicitly_And_FilterHiddenComplexColumns()
    {
        // 8a) ACCDB with BigInt column (r-fmt-1-accdb-bigint): unrecorded in ADOX -> refuses NotModelled.AdoxColumnNativeType, never fabricates Type=0.
        string bigIntPath = CopyFixture(BigIntFixture, ".accdb");
        AdoConnectionObject cnBig = OpenAceConnection(bigIntPath);
        AdoxCatalogObject catBig = CreateAdoxCatalog();
        Ok(PutRef(catBig, "ActiveConnection", cnBig));
        DispatchObject bigTable = Item(Recover<DispatchObject>(Ok(Get(catBig, "Tables"))), "T");
        DispatchObject bigCols = Recover<DispatchObject>(Ok(Get(bigTable, "Columns")));
        int bigCount = Int32Value(Ok(Get(bigCols, "Count")));
        bool sawUnrecordedBigInt = false;
        for (int i = 0; i < bigCount; i++)
        {
            DispatchObject col = Item(bigCols, i);
            CallResult typeRes = Get(col, "Type");
            if (typeRes.Failure is { } f)
            {
                Assert.StartsWith("NotModelled.AdoxColumnNativeType", f.Description, StringComparison.Ordinal);
                Assert.StartsWith("NotModelled.AdoxColumnNativeType", Fail(Get(col, "DefinedSize")).Description, StringComparison.Ordinal);
                Assert.StartsWith("NotModelled.AdoxColumnNativeType", Fail(Get(col, "Properties")).Description, StringComparison.Ordinal);
                sawUnrecordedBigInt = true;
            }
            else
            {
                Assert.NotEqual(0, Int32Value(typeRes));
            }
        }
        Assert.True(sawUnrecordedBigInt);

        // 8b) ACCDB with visible Complex column (r-cplx-rebuild-cx-mv-text): refuses NotModelled.AdoxColumnNativeType (not adEmpty 0).
        string mvPath = CopyFixture(MvTextFixture, ".accdb");
        AdoConnectionObject cnMv = OpenAceConnection(mvPath);
        AdoxCatalogObject catMv = CreateAdoxCatalog();
        Ok(PutRef(catMv, "ActiveConnection", cnMv));
        DispatchObject mvTable = Item(Recover<DispatchObject>(Ok(Get(catMv, "Tables"))), "T");
        DispatchObject mvCols = Recover<DispatchObject>(Ok(Get(mvTable, "Columns")));
        DispatchObject tagsCol = Item(mvCols, "Tags");
        Assert.StartsWith("NotModelled.AdoxColumnNativeType", Fail(Get(tagsCol, "Type")).Description, StringComparison.Ordinal);
        Assert.Equal(3, Int32Value(Ok(Get(Item(mvCols, "ID"), "Type"))));

        // 8c) ACCDB with Append-Only Memo: hidden VersionHistory_<guid> Complex column (ExtendedFlags & 0x20 != 0)
        // must be filtered out consistently with TableDefObject.IsVisibleTableDefColumn!
        string histPath = TempPath(".accdb");
        DatabaseObject seedHist = CreateDaoDatabase(histPath);
        Ok(Method(seedHist, "Execute", "CREATE TABLE THist (ID LONG PRIMARY KEY)", 128));
        Ok(Method(seedHist, "Close"));

        DatabaseObject daoHist = OpenDaoPath(histPath);
        TableDefObject daoHistTd = Recover<TableDefObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(daoHist, "TableDefs"))), "Item", "THist")));
        DispatchObject fNotes = Recover<DispatchObject>(Ok(Method(daoHistTd, "CreateField", "Notes", 12)));
        Ok(Put(fNotes, "AppendOnly", true));
        Ok(Method(Recover<DispatchObject>(Ok(Get(daoHistTd, "Fields"))), "Append", fNotes));
        Ok(Method(Recover<DispatchObject>(Ok(Get(daoHistTd, "Fields"))), "Refresh"));
        int daoVisibleCount = Int16Value(Ok(Get(Recover<DispatchObject>(Ok(Get(daoHistTd, "Fields"))), "Count")));
        int rawDefCount = daoHistTd.Definition!.Columns.Count;
        Assert.Equal(2, daoVisibleCount);
        Assert.True(rawDefCount > daoVisibleCount, "AppendOnly Memo table should contain a hidden VersionHistory complex column.");
        Ok(Method(daoHist, "Close"));

        AdoConnectionObject cnHist = OpenAceConnection(histPath);
        AdoxCatalogObject catHist = CreateAdoxCatalog();
        Ok(PutRef(catHist, "ActiveConnection", cnHist));
        DispatchObject adoxHistTable = Item(Recover<DispatchObject>(Ok(Get(catHist, "Tables"))), "THist");
        DispatchObject adoxHistCols = Recover<DispatchObject>(Ok(Get(adoxHistTable, "Columns")));
        Assert.Equal(daoVisibleCount, Int32Value(Ok(Get(adoxHistCols, "Count"))));
        Assert.Equal("ID", TextValue(Ok(Get(Item(adoxHistCols, 0), "Name"))));
        Assert.Equal(3, Int32Value(Ok(Get(Item(adoxHistCols, 0), "Type"))));
        Assert.Equal("Notes", TextValue(Ok(Get(Item(adoxHistCols, 1), "Name"))));
        Assert.Equal(203, Int32Value(Ok(Get(Item(adoxHistCols, 1), "Type"))));
    }
}
