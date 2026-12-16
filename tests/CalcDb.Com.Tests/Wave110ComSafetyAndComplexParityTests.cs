using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoFieldValues = CalcDb.Com.Ado.AdoFieldValues;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.OleDb;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 110 Track 2 — Phase 1 Final COM Safety &amp; Complex Parity Closers
/// (II-08, II-11, II-12, W-08, W-09, R-ADO-1, R-DAO-1, R-LINK-1, R-COMPLEX-1):
/// <list type="bullet">
///   <item>Bundle 1 (<c>BUG-CRB-035</c>): preserve 0-byte <c>VT_ARRAY|VT_UI1</c> (and lower bound) in
///   <c>AdoFieldValues.TryClone</c> / <c>Clone</c> and verify XML persisted empty binary rows read back non-Null.</item>
///   <item>Bundle 2 (<c>BUG-CRB-042</c>): linked-table error surfacing (<c>3024</c>/<c>3343</c>/<c>3045</c>/<c>3031</c>) across
///   DAO bind, open-time <c>DLookup</c>, row-fetch <c>DLookup</c>, and action queries; honest refusal for unrecorded ADO
///   linked-target errors and ODBC linked tables (<c>Type = 4</c>); stale error clearing across queries.</item>
///   <item>Bundle 3: <c>OleDbCommandObject.RewriteQuestionMarkParameters</c> backtick-quoted identifier parity.</item>
///   <item>Bundle 4: <c>ComplexChildRecordsetObject</c> <c>AbsolutePosition</c>, <c>PercentPosition</c>,
///   <c>ParentRecordset</c>, and <c>ComplexChildFieldObject.GetChunk</c> closing
///   <c>evidence/r-cplx-rebuild/read-cx-mv-text</c> and <c>evidence/r-cplx-rebuild/read-cx-attach</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave110ComSafetyAndComplexParityTests : ComManagedTestBase
{
    private const string CxMvTextFixtureSha = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba";
    private const string CxAttachFixtureSha = "971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485";

    private static byte[] BytesValue(CallResult result)
    {
        Ok(result);
        using OwnedVariant val = result.Value!;
        Assert.Equal(VarType.Array | VarType.UI1, val.Type);
        nint psa = val.Pointer->Pointer;
        Assert.NotEqual(0, psa);
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Single(shape);
        int count = shape[0].Count;
        if (count == 0)
        {
            return [];
        }
        return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, shape[0].Lower), count).ToArray();
    }

    private static float SingleValue(CallResult result)
    {
        Ok(result);
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        float f = BitConverter.Int32BitsToSingle(unchecked((int)v.Int64));
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return f;
    }

    private static void AssertDaoError(CallResult result, int expectedNumber, string? expectedDescriptionContains = null)
    {
        Failure fail = Fail(result);
        Assert.Equal(FailureKind.Dao, fail.Kind);
        Assert.Equal(expectedNumber, fail.Number);
        if (expectedDescriptionContains is not null)
        {
            Assert.Contains(expectedDescriptionContains, fail.Description, StringComparison.OrdinalIgnoreCase);
        }
    }

    // =========================================================================
    // Bundle 1 (BUG-CRB-035 item 4): 0-byte VT_ARRAY|VT_UI1 in AdoFieldValues.TryClone
    // =========================================================================

    [Fact]
    public void Bundle1_AdoFieldValues_TryClone_PreservesZeroByteArrayAndLowerBoundAndGuardsRank()
    {
        // II-12 / W-09 / R-ADO-1: 0-element (0, 0) byte array clones to a non-Null 0-element array.
        nint emptyZero = SafeArrays.Create(VarType.UI1, (0, 0));
        using OwnedVariant srcZero = OwnedVariant.TakeArray(emptyZero, VarType.UI1);
        Assert.True(AdoFieldValues.TryClone(srcZero, out OwnedVariant? clonedZero, out Failure? zeroRefusal));
        Assert.Null(zeroRefusal);
        using (OwnedVariant z = clonedZero!)
        {
            Assert.Equal(VarType.Array | VarType.UI1, z.Type);
            nint psa = z.Pointer->Pointer;
            Assert.NotEqual(0, psa);
            Assert.NotEqual(emptyZero, psa);
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Single(shape);
            Assert.Equal(0, shape[0].Lower);
            Assert.Equal(0, shape[0].Count);
        }

        // Non-zero lower bound 0-element array preserves its lower bound (matching SelectValues.Copy).
        nint emptyShifted = SafeArrays.Create(VarType.UI1, (5, 0));
        using OwnedVariant srcShifted = OwnedVariant.TakeArray(emptyShifted, VarType.UI1);
        Assert.True(AdoFieldValues.TryClone(srcShifted, out OwnedVariant? clonedShifted, out Failure? shiftedRefusal));
        Assert.Null(shiftedRefusal);
        using (OwnedVariant s = clonedShifted!)
        {
            Assert.Equal(VarType.Array | VarType.UI1, s.Type);
            (int Lower, int Count)[] shape = SafeArrays.Shape(s.Pointer->Pointer);
            Assert.Single(shape);
            Assert.Equal(5, shape[0].Lower);
            Assert.Equal(0, shape[0].Count);
        }

        // Non-empty non-zero lower bound array copies exact bytes and lower bound.
        nint nonEmpty = SafeArrays.Create(VarType.UI1, (3, 2));
        Span<byte> dest = new(SafeArrays.ElementPointer(nonEmpty, 3), 2);
        dest[0] = 0xAB;
        dest[1] = 0xCD;
        using OwnedVariant srcNonEmpty = OwnedVariant.TakeArray(nonEmpty, VarType.UI1);
        Assert.True(AdoFieldValues.TryClone(srcNonEmpty, out OwnedVariant? clonedNonEmpty, out Failure? nonEmptyRefusal));
        Assert.Null(nonEmptyRefusal);
        using (OwnedVariant ne = clonedNonEmpty!)
        {
            Assert.Equal(VarType.Array | VarType.UI1, ne.Type);
            nint psa = ne.Pointer->Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Single(shape);
            Assert.Equal(3, shape[0].Lower);
            Assert.Equal(2, shape[0].Count);
            byte[] readBack = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, 3), 2).ToArray();
            Assert.Equal([0xAB, 0xCD], readBack);
        }

        // 2-D byte SAFEARRAY still refuses cleanly with NotModelled.AdoFieldBinaryRank.
        nint arr2d = SafeArrays.Create(VarType.UI1, (0, 1), (0, 1));
        using OwnedVariant src2d = OwnedVariant.TakeArray(arr2d, VarType.UI1);
        Assert.False(AdoFieldValues.TryClone(src2d, out OwnedVariant? cloned2d, out Failure? rankRefusal));
        Assert.Null(cloned2d);
        Assert.NotNull(rankRefusal);
        Assert.Equal(FailureKind.NotModelled, rankRefusal!.Kind);
        Assert.StartsWith("NotModelled.AdoFieldBinaryRank:", rankRefusal.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Bundle1_AdoXmlPersist_EmptyBinaryRowReadsBackAsZeroByteArrayNotNull()
    {
        // II-12 / W-09 / R-ADO-1 (BUG-CRB-035): XML persisted adVarBinary with Bin='' must read back as
        // a 0-element VT_ARRAY|VT_UI1 (ActualSize=0), distinct from omitted Bin (VT_NULL).
        string xmlPath = TempPath(".xml");
        const string xml =
            """
            <xml xmlns:s='uuid:BDC6E3F0-6DA3-11d1-A2A3-00AA00C14882'
                 xmlns:dt='uuid:C2F41010-65B3-11d1-A29F-00AA00C14882'
                 xmlns:rs='urn:schemas-microsoft-com:rowset'
                 xmlns:z='#RowsetSchema'>
            <s:Schema id='RowsetSchema'>
              <s:ElementType name='row' content='eltOnly'>
                <s:AttributeType name='ID' rs:number='1' rs:nullable='true'>
                  <s:datatype dt:type='int' dt:maxLength='4' rs:precision='10' rs:fixedlength='true'/>
                </s:AttributeType>
                <s:AttributeType name='Bin' rs:number='2' rs:nullable='true'>
                  <s:datatype dt:type='bin.hex' dt:maxLength='16'/>
                </s:AttributeType>
                <s:extends type='rs:rowbase'/>
              </s:ElementType>
            </s:Schema>
            <rs:data>
              <z:row ID='1' Bin=''/>
              <z:row ID='2' Bin='CAFE'/>
              <z:row ID='3'/>
            </rs:data>
            </xml>
            """;
        File.WriteAllText(xmlPath, xml, Encoding.UTF8);

        AdoConnectionObject msPersist = CreateAdoConnection();
        Ok(Put(msPersist, "Provider", "MSPersist"));
        Ok(Method(msPersist, "Open"));

        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3)); // adUseClient
        Ok(Method(rs, "Open", xmlPath, msPersist, 3, 4, 256)); // adCmdFile

        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject binField = Recover<DispatchObject>(Ok(Get(fields, "Item", "Bin")));

        // Row 1: Bin='' -> non-Null 0-element VT_ARRAY|VT_UI1.
        byte[] row1 = BytesValue(Get(binField, "Value"));
        Assert.Empty(row1);
        Assert.Equal(0, Int32Value(Ok(Get(binField, "ActualSize"))));

        // Row 2: Bin='CAFE' -> [0xCA, 0xFE].
        Ok(Method(rs, "MoveNext"));
        byte[] row2 = BytesValue(Get(binField, "Value"));
        Assert.Equal([0xCA, 0xFE], row2);
        Assert.Equal(2, Int32Value(Ok(Get(binField, "ActualSize"))));

        // Row 3: omitted Bin -> VT_NULL.
        Ok(Method(rs, "MoveNext"));
        CallResult row3 = Ok(Get(binField, "Value"));
        Assert.Equal(VarType.Null, row3.HasScalar ? (VarType)row3.Scalar.Vt : row3.Value!.Type);
        row3.ReleaseUntaken();
        row3.Value?.Dispose();

        Ok(Method(rs, "Close"));
    }

    // =========================================================================
    // Bundle 2 (BUG-CRB-042 item 3 COM side): Linked-table errors across DAO & ADO
    // =========================================================================

    [Fact]
    public void Bundle2_DaoAndAdo_LinkedTableTargetErrors_SurfaceCorrectlyAndClearStaleErrors()
    {
        // W-08 / R-LINK-1 (BUG-CRB-042):
        // Verify FileNotFound (3024), UnrecognizedFormat (3343), LockedExclusively (3045),
        // and InvalidPassword (3031) across DAO bind, open-time DLookup, row-fetch DLookup, and action queries,
        // plus honest NotModelled.AdoLinkedTargetError refusals (never 3078) in ADO Connection/Command/Recordset.
        string dir = CreateTempDir("calcdb-w110-link-");
        string hostPath = Path.Combine(dir, "host.accdb");
        string targetPath = Path.Combine(dir, "target.accdb");
        string pwdTargetPath = Path.Combine(dir, "pwdtarget.accdb");

        DBEngineObject setupEng = CreateDaoEngine(fresh: true);

        // Create target DB with Src(ID, V).
        DatabaseObject targetDb = Recover<DatabaseObject>(Ok(Method(setupEng, "CreateDatabase", targetPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        Ok(Method(targetDb, "Execute", "CREATE TABLE Src (ID LONG, V TEXT(50))", 128));
        Ok(Method(targetDb, "Execute", "INSERT INTO Src (ID, V) VALUES (1, 'hello')", 128));
        Ok(Method(targetDb, "Close"));
        byte[] validTargetBytes = File.ReadAllBytes(targetPath);

        // Create password-protected target DB with PwdSrc(ID, V).
        DatabaseObject pwdDb = Recover<DatabaseObject>(Ok(Method(setupEng, "CreateDatabase", pwdTargetPath, ";LANGID=0x0409;CP=1252;COUNTRY=0;PWD=secret", 128)));
        Ok(Method(pwdDb, "Execute", "CREATE TABLE PwdSrc (ID LONG, V TEXT(50))", 128));
        Ok(Method(pwdDb, "Execute", "INSERT INTO PwdSrc (ID, V) VALUES (1, 'classified')", 128));
        Ok(Method(pwdDb, "Close"));

        // Create host DB with local HostT and linked tables LK (unencrypted target) and LKP (encrypted target without saved PWD).
        DatabaseObject hostSetup = Recover<DatabaseObject>(Ok(Method(setupEng, "CreateDatabase", hostPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        Ok(Method(hostSetup, "Execute", "CREATE TABLE HostT (ID LONG)", 128));
        Ok(Method(hostSetup, "Execute", "INSERT INTO HostT (ID) VALUES (1)", 128));
        Ok(Method(hostSetup, "Execute", "INSERT INTO HostT (ID) VALUES (2)", 128));

        DispatchObject setupTdfs = Recover<DispatchObject>(Ok(Get(hostSetup, "TableDefs")));
        NewTableDefObject lkDraft = Recover<NewTableDefObject>(Ok(Method(hostSetup, "CreateTableDef", "LK")));
        Ok(Put(lkDraft, "Connect", $";DATABASE={targetPath}"));
        Ok(Put(lkDraft, "SourceTableName", "Src"));
        Ok(Method(setupTdfs, "Append", lkDraft));

        // Link to pwdTargetPath with password during Append, then clear dbAttachSavePWD so persisted Connect has no PWD.
        NewTableDefObject lkpDraft = Recover<NewTableDefObject>(Ok(Method(hostSetup, "CreateTableDef", "LKP")));
        Ok(Put(lkpDraft, "Connect", $";DATABASE={pwdTargetPath};PWD=secret"));
        Ok(Put(lkpDraft, "SourceTableName", "PwdSrc"));
        Ok(Method(setupTdfs, "Append", lkpDraft));
        Ok(Method(hostSetup, "Close"));

        // Reopen host and clear saved PWD by copying pwdTargetPath with a different password (wrong stored PWD -> 3031).
        string wrongPwdDbPath = Path.Combine(dir, "pwdtarget_rekeyed.accdb");
        DatabaseObject wrongPwdDb = Recover<DatabaseObject>(Ok(Method(setupEng, "CreateDatabase", wrongPwdDbPath, ";LANGID=0x0409;CP=1252;COUNTRY=0;PWD=otherpwd", 128)));
        Ok(Method(wrongPwdDb, "Execute", "CREATE TABLE PwdSrc (ID LONG, V TEXT(50))", 128));
        Ok(Method(wrongPwdDb, "Close"));
        File.Copy(wrongPwdDbPath, pwdTargetPath, overwrite: true);

        // --- Test DAO linked-table error surfacing ---
        DBEngineObject daoEng = CreateDaoEngine(fresh: true);
        DatabaseObject hostDao = OpenDaoPath(hostPath, exclusive: false, readOnly: false, engine: daoEng);

        // State A: Missing target file -> DAO 3024 (r-enc-link/relink-bad-targets).
        File.Delete(targetPath);
        AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT * FROM LK", DbOpenSnapshot), 3024, "Could not find file");
        AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT DLookup('V', 'LK') AS X", DbOpenSnapshot), 3024, "Could not find file");
        AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT ID, DLookup('V', 'LK') AS X FROM HostT", DbOpenSnapshot), 3024, "Could not find file");
        AssertDaoError(Method(hostDao, "Execute", "DELETE FROM LK", 128), 3024, "Could not find file");
        // Row-fetch DLookup over local table (succeeds on row 1, fails 3024 from DAO.Field with IErrorInfo on row 2 instead of 3078).
        DispatchObject rowFetchRs = Recover<DispatchObject>(Ok(Method(hostDao, "OpenRecordset", "SELECT ID, IIf(ID = 2, DLookup('V', 'LK'), 'ok') AS X FROM HostT ORDER BY ID", DbOpenSnapshot)));
        DispatchObject rfFields = Recover<DispatchObject>(Ok(Get(rowFetchRs, "Fields")));
        DispatchObject rfX = Recover<DispatchObject>(Ok(Get(rfFields, "Item", "X")));
        Assert.Equal("ok", TextValue(Ok(Get(rfX, "Value"))));
        Ok(Method(rowFetchRs, "MoveNext"));
        Failure rfFail = Fail(Get(rfX, "Value"));
        Assert.Equal(FailureKind.Dao, rfFail.Kind);
        Assert.Equal(3024, rfFail.Number);
        Assert.Equal("DAO.Field", rfFail.Source);
        Assert.True(rfFail.PublishesErrorInfo);
        Assert.Contains("Could not find file", rfFail.Description, StringComparison.OrdinalIgnoreCase);
        Ok(Method(rowFetchRs, "Close"));

        // Stale error clearing: truly missing table still reports 3078!
        AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT * FROM TrulyMissingTable", DbOpenSnapshot), 3078);

        // State B: Corrupt / non-database file -> DAO 3343 (r-q65-ready-gate/linked-tabledef-errors-and-isolate-txn-accdb).
        File.WriteAllText(targetPath, "not a valid access database");
        AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT * FROM LK", DbOpenSnapshot), 3343, "Unrecognized database format");
        AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT DLookup('V', 'LK') AS X", DbOpenSnapshot), 3343, "Unrecognized database format");
        AssertDaoError(Method(hostDao, "Execute", "DELETE FROM LK", 128), 3343, "Unrecognized database format");

        // State C: OS-level exclusive lock (FileShare.None) -> DAO 3045 (r-def-cat-txn/link-xproc-attach-exclusive-source).
        File.WriteAllBytes(targetPath, validTargetBytes);
        using (var exclLock = new FileStream(targetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT * FROM LK", DbOpenSnapshot), 3045, "already in use");
            AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT DLookup('V', 'LK') AS X", DbOpenSnapshot), 3045, "already in use");
            AssertDaoError(Method(hostDao, "Execute", "DELETE FROM LK", 128), 3045, "already in use");
        }

        // Once unlocked and valid, LK opens cleanly without reopening hostDao!
        DispatchObject okDaoRs = Recover<DispatchObject>(Ok(Method(hostDao, "OpenRecordset", "SELECT V FROM LK", DbOpenSnapshot)));
        DispatchObject okDaoFields = Recover<DispatchObject>(Ok(Get(okDaoRs, "Fields")));
        Assert.Equal("hello", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(okDaoFields, "Item", "V"))), "Value"))));
        Ok(Method(okDaoRs, "Close"));

        // State D: Wrong password on encrypted linked target -> DAO 3031 (r-enc-link/link-credentials).
        AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT * FROM LKP", DbOpenSnapshot), 3031, "Not a valid password.");
        AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT DLookup('V', 'LKP') AS X", DbOpenSnapshot), 3031, "Not a valid password.");
        AssertDaoError(Method(hostDao, "Execute", "DELETE FROM LKP", 128), 3031, "Not a valid password.");
        Ok(Method(hostDao, "Close"));

        // --- Test ADO linked-table error surfacing (never falsely 3078) ---
        AdoConnectionObject adoCn = OpenAceConnection(hostPath, mode: 3);

        // State A: Missing target -> NotModelled.AdoLinkedTargetError naming 3024 across every ADO route (never 3078 or 3129).
        File.Delete(targetPath);
        AssertAdoLinkedRefusal(Method(adoCn, "Execute", "SELECT * FROM LK"), "3024");
        AssertAdoLinkedRefusal(Method(adoCn, "Execute", "DELETE FROM LK"), "3024");
        AssertAdoLinkedRefusal(Method(adoCn, "Execute", "LK"), "3024");
        AdoRecordsetObject adoRsMissing = CreateAdoRecordset();
        AssertAdoLinkedRefusal(Method(adoRsMissing, "Open", "SELECT * FROM LK", adoCn, 0, 1, 1), "3024");
        AdoRecordsetObject adoRsActionMissing = CreateAdoRecordset();
        AssertAdoLinkedRefusal(Method(adoRsActionMissing, "Open", "DELETE FROM LK", adoCn, 0, 1, 1), "3024");
        AdoRecordsetObject adoRsTableMissing = CreateAdoRecordset();
        AssertAdoLinkedRefusal(Method(adoRsTableMissing, "Open", "LK", adoCn, 0, 1, 2), "3024"); // adCmdTable
        AdoRecordsetObject adoRsBareMissing = CreateAdoRecordset();
        AssertAdoLinkedRefusal(Method(adoRsBareMissing, "Open", "LK", adoCn, 0, 1, 8), "3024");
        AdoRecordsetObject adoRsDomainMissing = CreateAdoRecordset();
        AssertAdoLinkedRefusal(Method(adoRsDomainMissing, "Open", "SELECT DLookup('V', 'LK') AS X", adoCn, 0, 1, 1), "3024");
        AdoCommandObject adoCmdMissing = CreateAdoCommand();
        Ok(PutRef(adoCmdMissing, "ActiveConnection", adoCn));
        Ok(Put(adoCmdMissing, "CommandText", "SELECT * FROM LK"));
        AssertAdoLinkedRefusal(Method(adoCmdMissing, "Execute"), "3024");

        // Stale error clearing in ADO: truly missing table still reports 3078 (0x80040E37).
        Failure adoMissingReal = Fail(Method(adoCn, "Execute", "SELECT * FROM TrulyMissingTable"));
        Assert.Equal(FailureKind.Ado, adoMissingReal.Kind);
        Assert.Equal(unchecked((int)0x80040E37), adoMissingReal.Scode);

        // State B: Corrupt file -> NotModelled.AdoLinkedTargetError naming 3343.
        File.WriteAllText(targetPath, "corrupt header");
        AssertAdoLinkedRefusal(Method(adoCn, "Execute", "SELECT * FROM LK"), "3343");
        AdoRecordsetObject adoRsCorrupt = CreateAdoRecordset();
        AssertAdoLinkedRefusal(Method(adoRsCorrupt, "Open", "SELECT * FROM LK", adoCn, 0, 1, 1), "3343");

        // State C: OS-level exclusive lock -> NotModelled.AdoLinkedTargetError naming 3045.
        File.WriteAllBytes(targetPath, validTargetBytes);
        using (var exclLockAdo = new FileStream(targetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AssertAdoLinkedRefusal(Method(adoCn, "Execute", "SELECT * FROM LK"), "3045");
            AdoRecordsetObject adoRsLocked = CreateAdoRecordset();
            AssertAdoLinkedRefusal(Method(adoRsLocked, "Open", "SELECT * FROM LK", adoCn, 0, 1, 1), "3045");
        }

        // State D: Wrong password on encrypted linked target -> NotModelled.AdoLinkedTargetError naming 3031.
        AssertAdoLinkedRefusal(Method(adoCn, "Execute", "SELECT * FROM LKP"), "3031");
        AdoRecordsetObject adoRsPwd = CreateAdoRecordset();
        AssertAdoLinkedRefusal(Method(adoRsPwd, "Open", "SELECT * FROM LKP", adoCn, 0, 1, 1), "3031");

        // Recovery after target restored & unlocked: ADO SELECT over LK succeeds!
        AdoRecordsetObject adoRsOk = CreateAdoRecordset();
        Ok(Method(adoRsOk, "Open", "SELECT V FROM LK", adoCn, 0, 1, 1));
        DispatchObject adoFields = Recover<DispatchObject>(Ok(Get(adoRsOk, "Fields")));
        Assert.Equal("hello", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(adoFields, "Item", "V"))), "Value"))));
        Ok(Method(adoRsOk, "Close"));
        Ok(Method(adoCn, "Close"));
    }

    private static void AssertAdoLinkedRefusal(CallResult result, string expectedAceNumber)
    {
        Failure fail = Fail(result);
        Assert.Equal(FailureKind.NotModelled, fail.Kind);
        Assert.StartsWith("NotModelled.AdoLinkedTargetError:", fail.Description, StringComparison.Ordinal);
        Assert.Contains(expectedAceNumber, fail.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Bundle2_DaoAndAdo_OdbcLinkedTableType4_RefusesNotModelledLinkedTableInsteadOf3078()
    {
        // W-08 / R-LINK-1 (BUG-CRB-042): an MSysObjects Type = 4 (ODBC linked table) entry must never
        // be misreported as missing-table 3078 in DAO or ADO SQL/domain queries; it refuses honestly as NotModelled.LinkedTable.
        string dir = CreateTempDir("calcdb-w110-odbc-");
        string hostPath = Path.Combine(dir, "host.accdb");
        string targetPath = Path.Combine(dir, "target.accdb");

        DBEngineObject setupEng = CreateDaoEngine(fresh: true);
        DatabaseObject targetDb = Recover<DatabaseObject>(Ok(Method(setupEng, "CreateDatabase", targetPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        Ok(Method(targetDb, "Execute", "CREATE TABLE Src (ID LONG)", 128));
        Ok(Method(targetDb, "Close"));

        DatabaseObject hostSetup = Recover<DatabaseObject>(Ok(Method(setupEng, "CreateDatabase", hostPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        DispatchObject setupTdfs = Recover<DispatchObject>(Ok(Get(hostSetup, "TableDefs")));
        NewTableDefObject lkDraft = Recover<NewTableDefObject>(Ok(Method(hostSetup, "CreateTableDef", "OdbcOrders")));
        Ok(Put(lkDraft, "Connect", $";DATABASE={targetPath}"));
        Ok(Put(lkDraft, "SourceTableName", "Src"));
        Ok(Method(setupTdfs, "Append", lkDraft));

        // Convert OdbcOrders MSysObjects row from Type = 6 (Access linked) to Type = 4 (ODBC linked)
        // by patching the fixed Int16 Type column directly on disk.
        CatalogEntry entry = hostSetup.Catalog.Entries.First(e => string.Equals(e.Name, "OdbcOrders", StringComparison.OrdinalIgnoreCase));
        ColumnDescriptor typeCol = hostSetup.Catalog.ObjectTable.Columns.First(c => string.Equals(c.Name, "Type", StringComparison.OrdinalIgnoreCase));
        RowId entryRoot = entry.Root;
        int typeFixedOffset = typeCol.FixedOffset;
        int pageSize = hostSetup.Format.PageSize;
        Ok(Method(hostSetup, "Close"));

        byte[] fileBytes = File.ReadAllBytes(hostPath);
        int pageStart = checked((int)entryRoot.Page) * pageSize;
        ushort rawSlotPtr = BinaryPrimitives.ReadUInt16LittleEndian(fileBytes.AsSpan(pageStart + 14 + entryRoot.Row * 2, 2));
        int typeOffset = pageStart + (rawSlotPtr & 0x0FFF) + 2 + typeFixedOffset;
        Assert.Equal((short)6, BinaryPrimitives.ReadInt16LittleEndian(fileBytes.AsSpan(typeOffset, 2)));
        BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(typeOffset, 2), 4);
        File.WriteAllBytes(hostPath, fileBytes);

        // DAO: SELECT, DLookup, and DELETE against Type = 4 ODBC link refuse NotModelled.LinkedTable (never 3078).
        DBEngineObject daoEng = CreateDaoEngine(fresh: true);
        DatabaseObject hostDao = OpenDaoPath(hostPath, exclusive: false, readOnly: false, engine: daoEng);
        AssertOdbcLinkedRefusal(Method(hostDao, "OpenRecordset", "SELECT * FROM OdbcOrders", DbOpenSnapshot));
        AssertOdbcLinkedRefusal(Method(hostDao, "OpenRecordset", "SELECT DLookup('ID', 'OdbcOrders') AS X", DbOpenSnapshot));
        AssertOdbcLinkedRefusal(Method(hostDao, "Execute", "DELETE FROM OdbcOrders", 128));
        // Truly missing table still fails DAO 3078 (no stale linked error bleed).
        AssertDaoError(Method(hostDao, "OpenRecordset", "SELECT * FROM TrulyMissingTable", DbOpenSnapshot), 3078);
        Ok(Method(hostDao, "Close"));

        // ADO: Connection.Execute and Recordset.Open against Type = 4 ODBC link refuse NotModelled.LinkedTable (never 3078).
        AdoConnectionObject adoCn = OpenAceConnection(hostPath, mode: 3);
        AssertOdbcLinkedRefusal(Method(adoCn, "Execute", "SELECT * FROM OdbcOrders"));
        AssertOdbcLinkedRefusal(Method(adoCn, "Execute", "DELETE FROM OdbcOrders"));
        AdoRecordsetObject adoRs = CreateAdoRecordset();
        AssertOdbcLinkedRefusal(Method(adoRs, "Open", "SELECT * FROM OdbcOrders", adoCn, 0, 1, 1));
        Failure adoMissing = Fail(Method(adoCn, "Execute", "SELECT * FROM TrulyMissingTable"));
        Assert.Equal(FailureKind.Ado, adoMissing.Kind);
        Assert.Equal(unchecked((int)0x80040E37), adoMissing.Scode);
        Ok(Method(adoCn, "Close"));
    }

    private static void AssertOdbcLinkedRefusal(CallResult result)
    {
        Failure fail = Fail(result);
        Assert.Equal(FailureKind.NotModelled, fail.Kind);
        Assert.StartsWith("NotModelled.LinkedTable:", fail.Description, StringComparison.Ordinal);
        Assert.Contains("OdbcOrders", fail.Description, StringComparison.Ordinal);
    }

    // =========================================================================
    // Bundle 3: OleDbCommand.RewriteQuestionMarkParameters backtick '?' parity
    // =========================================================================

    [Fact]
    public void Bundle3_OleDbCommand_RewriteQuestionMarkParameters_PreservesBacktickQuotedIdentifiers()
    {
        // II-11 / W-09 / R-ADO-1: align OleDbCommandObject.RewriteQuestionMarkParameters with
        // AdoSqlText.RewriteQuestionMarkParameters so '?' inside backtick-quoted identifiers is literal.
        string r1 = OleDbCommandObject.RewriteQuestionMarkParameters("SELECT `A?B` FROM T WHERE X = ?", out int c1);
        Assert.Equal("SELECT `A?B` FROM T WHERE X = [__oledb_p1]", r1);
        Assert.Equal(1, c1);

        string r2 = OleDbCommandObject.RewriteQuestionMarkParameters(
            "SELECT `Q?1`, [Q?2], 'Q?3', \"Q?4\", #1/1/2020# FROM `T?Tbl` WHERE C = ? AND D = ? -- comment ?\n/* block ? */",
            out int c2);
        Assert.Equal(
            "SELECT `Q?1`, [Q?2], 'Q?3', \"Q?4\", #1/1/2020# FROM `T?Tbl` WHERE C = [__oledb_p1] AND D = [__oledb_p2] -- comment ?\n/* block ? */",
            r2);
        Assert.Equal(2, c2);

        string r3 = OleDbCommandObject.RewriteQuestionMarkParameters("SELECT `Only?Backtick` FROM T", out int c3);
        Assert.Equal("SELECT `Only?Backtick` FROM T", r3);
        Assert.Equal(0, c3);
    }

    // =========================================================================
    // Bundle 4: Complex parity closers (read-cx-mv-text & read-cx-attach)
    // =========================================================================

    [Fact]
    public void Bundle4_ComplexChildMvText_ReplaysReadCxMvTextCalls53ToEnd()
    {
        // II-12 / W-08 / R-COMPLEX-1: direct replay of evidence/r-cplx-rebuild/read-cx-mv-text (833023e918.a1 calls 53-73).
        string path = CopyFixture(CxMvTextFixtureSha, ".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", DbOpenDynaset)));
        DispatchObject fl = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject ft = Recover<DispatchObject>(Ok(Get(fl, "Item", "Tags")));
        DispatchObject ch = Recover<DispatchObject>(Ok(Get(ft, "Value")));

        // Call 53-55: MoveLast -> RecordCount 2, AbsolutePosition 1 (0-based).
        Ok(Method(ch, "MoveLast"));
        Assert.Equal(2, Int32Value(Ok(Get(ch, "RecordCount"))));
        Assert.Equal(1, Int32Value(Ok(Get(ch, "AbsolutePosition"))));

        // Call 56-57: MoveFirst -> PercentPosition 0.0f (VT_R4).
        Ok(Method(ch, "MoveFirst"));
        Assert.Equal(0.0f, SingleValue(Get(ch, "PercentPosition")));

        // Call 58-63: ParentRecordset returns owning Recordset2 with Name, RecordCount, and Fields("Name") == "p1".
        DispatchObject par = Recover<DispatchObject>(Ok(Get(ch, "ParentRecordset")));
        Assert.Equal("SELECT * FROM T WHERE Name = 'p1'", TextValue(Ok(Get(par, "Name"))));
        Assert.Equal(1, Int32Value(Ok(Get(par, "RecordCount"))));
        DispatchObject parFields = Recover<DispatchObject>(Ok(Get(par, "Fields")));
        DispatchObject parNameField = Recover<DispatchObject>(Ok(Get(parFields, "Item", "Name")));
        Assert.Equal("p1", TextValue(Ok(Get(parNameField, "Value"))));

        // Call 67: iterate child rows ("alpha", "beta") to EOF.
        var values = new List<string>();
        while (!BoolValue(Ok(Get(ch, "EOF"))))
        {
            DispatchObject chFields = Recover<DispatchObject>(Ok(Get(ch, "Fields")));
            DispatchObject valField = Recover<DispatchObject>(Ok(Get(chFields, "Item", 0)));
            values.Add(TextValue(Ok(Get(valField, "Value"))));
            Ok(Method(ch, "MoveNext"));
        }
        Assert.Equal(["alpha", "beta"], values);

        // At EOF (unrecorded on complex child): refuse honestly by name instead of guessing.
        Failure eofAbs = Fail(Get(ch, "AbsolutePosition"));
        Assert.Equal(FailureKind.NotModelled, eofAbs.Kind);
        Assert.StartsWith("NotModelled.ComplexChildAbsolutePositionNoCurrent:", eofAbs.Description, StringComparison.Ordinal);
        Failure eofPct = Fail(Get(ch, "PercentPosition"));
        Assert.Equal(FailureKind.NotModelled, eofPct.Kind);
        Assert.StartsWith("NotModelled.ComplexChildPercentPositionNoCurrent:", eofPct.Description, StringComparison.Ordinal);

        // After Close: AbsolutePosition / PercentPosition fail 3420 via Live(), ParentRecordset fails 3219.
        Ok(Method(ch, "Close"));
        AssertDaoError(Get(ch, "AbsolutePosition"), 3420);
        AssertDaoError(Get(ch, "PercentPosition"), 3420);
        AssertDaoError(Get(ch, "ParentRecordset"), 3219);

        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Bundle4_ComplexChildAttach_ReplaysReadCxAttachCalls126To207()
    {
        // II-12 / W-08 / R-COMPLEX-1: direct replay of evidence/r-cplx-rebuild/read-cx-attach (5350cdaed9.a1 calls 126-207).
        string path = CopyFixture(CxAttachFixtureSha, ".accdb");
        string workDir = CreateTempDir("calcdb-w110-att-");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);

        // Seed DBEngine.Errors with call 43[5].15[23].2 (Scale -> 3078 on 'Att') so we verify GetChunk & SaveToFile preserve Errors.
        DispatchObject rsInit = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", DbOpenDynaset)));
        DispatchObject chInit = Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rsInit, "Fields"))), "Item", "Att"))), "Value")));
        DispatchObject fUrl = Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(chInit, "Fields"))), "Item", "FileURL")));
        AssertDaoError(Get(fUrl, "Scale"), 3078, "Att");
        Ok(Method(chInit, "Close"));
        Ok(Method(rsInit, "Close"));

        byte[] expectedTxtPrefix = Convert.FromHexString("14000000010000000400000074007800");
        byte[] expectedBinPrefix = Convert.FromHexString("14000000010000000400000062006900");

        // Calls 126-145: p1 (att-small.txt, FieldSize 25, GetChunk(0, 16), SaveToFile 5B sha256 2cf24dba5fb0...).
        string exportP1 = Path.Combine(workDir, "export-p1.bin");
        AssertAttachChunkAndExport(eng, db, "p1", moveNextCount: 0, expectedFieldSize: 25, expectedTxtPrefix, exportP1, 5, "2cf24dba5fb0");

        // Calls 146-165: p2 row 0 (att-page.txt, FieldSize 20020, GetChunk(0, 16), SaveToFile 20000B sha256 93a6015a3874...).
        string exportP2First = Path.Combine(workDir, "export-p2-first.bin");
        AssertAttachChunkAndExport(eng, db, "p2", moveNextCount: 0, expectedFieldSize: 20020, expectedTxtPrefix, exportP2First, 20000, "93a6015a3874");

        // Calls 166-186: p2 row 1 (att-small.txt, FieldSize 25, GetChunk(0, 16), SaveToFile 5B sha256 2cf24dba5fb0...).
        string exportP2Second = Path.Combine(workDir, "export-p2-second.bin");
        AssertAttachChunkAndExport(eng, db, "p2", moveNextCount: 1, expectedFieldSize: 25, expectedTxtPrefix, exportP2Second, 5, "2cf24dba5fb0");

        // Calls 187-206: p4 (att-noise.bin, FieldSize 20020, GetChunk(0, 16), SaveToFile 20000B sha256 979f9d1a5af2...).
        string exportP4 = Path.Combine(workDir, "export-p4.bin");
        AssertAttachChunkAndExport(eng, db, "p4", moveNextCount: 0, expectedFieldSize: 20020, expectedBinPrefix, exportP4, 20000, "979f9d1a5af2");

        // GetChunk unrecorded edge guards on ComplexChildFieldObject refuse honestly by name:
        // (1) Non-FileData field -> NotModelled.ComplexChildGetChunkType;
        // (2) negative offset -> NotModelled.ComplexChildGetChunkNegativeArg;
        // (3) closed child -> NotModelled.ComplexChildGetChunkClosed;
        // (4) empty attachment child (p3) -> NotModelled.ComplexChildGetChunkNoCurrent.
        DispatchObject rsEdge = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p1'", DbOpenDynaset)));
        DispatchObject chEdge = Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rsEdge, "Fields"))), "Item", "Att"))), "Value")));
        DispatchObject edgeFields = Recover<DispatchObject>(Ok(Get(chEdge, "Fields")));
        DispatchObject fileNameField = Recover<DispatchObject>(Ok(Get(edgeFields, "Item", "FileName")));
        DispatchObject fileDataField = Recover<DispatchObject>(Ok(Get(edgeFields, "Item", "FileData")));
        Failure nonFileData = Fail(Method(fileNameField, "GetChunk", 0, 4));
        Assert.Equal(FailureKind.NotModelled, nonFileData.Kind);
        Assert.StartsWith("NotModelled.ComplexChildGetChunkType:", nonFileData.Description, StringComparison.Ordinal);
        Failure negArg = Fail(Method(fileDataField, "GetChunk", -1, 4));
        Assert.Equal(FailureKind.NotModelled, negArg.Kind);
        Assert.StartsWith("NotModelled.ComplexChildGetChunkNegativeArg:", negArg.Description, StringComparison.Ordinal);
        Ok(Method(chEdge, "Close"));
        Failure closedChunk = Fail(Method(fileDataField, "GetChunk", 0, 4));
        Assert.Equal(FailureKind.NotModelled, closedChunk.Kind);
        Assert.StartsWith("NotModelled.ComplexChildGetChunkClosed:", closedChunk.Description, StringComparison.Ordinal);
        Ok(Method(rsEdge, "Close"));

        DispatchObject rsEmpty = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM T WHERE Name = 'p3'", DbOpenDynaset)));
        DispatchObject chEmpty = Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rsEmpty, "Fields"))), "Item", "Att"))), "Value")));
        DispatchObject emptyData = Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(chEmpty, "Fields"))), "Item", "FileData")));
        Failure emptyChunk = Fail(Method(emptyData, "GetChunk", 0, 16));
        Assert.Equal(FailureKind.NotModelled, emptyChunk.Kind);
        Assert.StartsWith("NotModelled.ComplexChildGetChunkNoCurrent:", emptyChunk.Description, StringComparison.Ordinal);
        Ok(Method(chEmpty, "Close"));
        Ok(Method(rsEmpty, "Close"));

        Ok(Method(db, "Close"));
    }

    private void AssertAttachChunkAndExport(
        DBEngineObject eng,
        DatabaseObject db,
        string rowName,
        int moveNextCount,
        int expectedFieldSize,
        byte[] expectedChunk16,
        string exportPath,
        int expectedExportBytes,
        string expectedSha256Prefix)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", $"SELECT * FROM T WHERE Name = '{rowName}'", DbOpenDynaset)));
        DispatchObject fl = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject att = Recover<DispatchObject>(Ok(Get(fl, "Item", "Att")));
        DispatchObject ch = Recover<DispatchObject>(Ok(Get(att, "Value")));
        for (int i = 0; i < moveNextCount; i++)
        {
            Ok(Method(ch, "MoveNext"));
        }
        DispatchObject cfl = Recover<DispatchObject>(Ok(Get(ch, "Fields")));
        DispatchObject fd = Recover<DispatchObject>(Ok(Get(cfl, "Item", "FileData")));

        Assert.Equal(expectedFieldSize, Int32Value(Ok(Get(fd, "FieldSize"))));
        byte[] chunk = BytesValue(Method(fd, "GetChunk", 0, 16));
        Assert.Equal(expectedChunk16, chunk);
        Ok(Method(fd, "SaveToFile", exportPath));

        byte[] exported = File.ReadAllBytes(exportPath);
        Assert.Equal(expectedExportBytes, exported.Length);
        string actualSha = Convert.ToHexStringLower(SHA256.HashData(exported));
        Assert.StartsWith(expectedSha256Prefix, actualSha, StringComparison.Ordinal);

        // Verify DBEngine.Errors retains the earlier 3078 entry without being overwritten by GetChunk/SaveToFile.
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal(1, Int16Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Recover<DispatchObject>(Ok(Get(errs, "Item", 0)));
        Assert.Equal(3078, Int32Value(Ok(Get(err0, "Number"))));

        Ok(Method(ch, "Close"));
        Ok(Method(rs, "Close"));
    }
}
