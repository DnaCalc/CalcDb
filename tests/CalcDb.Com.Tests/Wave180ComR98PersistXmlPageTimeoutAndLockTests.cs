using System.Security.Cryptography;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 180 Track 2 managed COM tests covering:
/// <list type="bullet">
/// <item><c>evidence/r-q98-ready-gate/ado-persist-xml-longvarbinary-and-numeric-kept-bytes-accdb</c>
/// (<c>8738dd3642.a1</c>, kept <c>q98-t.xml</c> 4117B SHA-256 <c>5e44fe03bd737ca2e8da913716dd0d102f455f78ce68722a75f5d156ffac53db</c>,
/// <c>q98-t.adtg</c> 1156B SHA-256 <c>8f7d64581c2061b35aa008d69d70e520bdaa37f2edd62313d97f1d5689137494</c>) and
/// <c>evidence/r-ado-1b/persist-roundtrip-typed</c> (<c>90eac1fd94.a1</c>): bit-for-bit MS-Persist XML
/// <c>bin.hex</c> line-wrapping parity (<c>B='000102ff\r\n\t\t00'</c>) and 15-column reopen roundtrip.</item>
/// <item><c>TableDef.OpenRecordset</c> and <c>QueryDef.OpenRecordset</c> (saved and temporary) depth-0
/// <c>dbPageTimeout</c> (5000 ms) staleness and refresh parity matching <c>Database.OpenRecordset</c>
/// (Wave 179 Finding 5.2).</item>
/// <item><c>evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb</c>
/// (<c>316ee3e8e7.a1</c> Part A calls 18-31, 41-48, <c>after-link-excl</c>, <c>after-link-excl-createdb</c>):
/// <c>MSysObjects.Flags = 0x40200000</c> (<c>Type == 6</c>) maps to DAO <c>TableDef.Attributes = 0x40010000</c>
/// (<c>1073807360 = dbAttachedTable | dbAttachExclusive</c>), <c>Updatable = False</c>, <c>Connect</c>, and
/// <c>SourceTableName</c>, while refusing unrecorded <c>Attributes</c> mutation on <c>dbAttachExclusive</c> links.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave180ComR98PersistXmlPageTimeoutAndLockTests : ComManagedTestBase
{
    private const string Ado1bMainFixtureSha = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7";
    private const string RLock34TxnMainAccdbSha = "d13aa3a9aa41e0498f91377b1d936ddef59367392f9827944b37c17c0a7a6a44";

    private const string ExpectedQ98TypedXmlSha256 = "5e44fe03bd737ca2e8da913716dd0d102f455f78ce68722a75f5d156ffac53db";
    private const string ExpectedQ98TypedAdtgSha256 = "8f7d64581c2061b35aa008d69d70e520bdaa37f2edd62313d97f1d5689137494";
    private const string ExpectedQ98LinkHostSha256 = "abce9998bcb887e4233b779f6e906cc703742f5301f9866b6f43cbf87c992334";
    private const string ExpectedQ98LinkHostCreateDbSha256 = "8c4f74f2e81dc8cb2ed46c88b6d0bcdc2948585ab3348b2ab0cfe8c6e313ae10";

    private const int AdUseClient = 3;
    private const int AdOpenStatic = 3;
    private const int AdLockReadOnly = 1;
    private const int AdCmdText = 1;
    private const int AdCmdFile = 256;
    private const int AdPersistAdtg = 0;
    private const int AdPersistXml = 1;

    [Fact]
    public void Persist_R_q98_ado_1b_t_xml_and_t_adtg_match_exact_kept_bytes_and_sha256()
    {
        // evidence/r-q98-ready-gate/ado-persist-xml-longvarbinary-and-numeric-kept-bytes-accdb (8738dd3642.a1):
        // work/q98-t.xml (4117B, sha256 5e44fe03...) is bit-for-bit identical to r-ado-1b/persist-roundtrip-typed t.xml.
        string recordPath = Path.Combine(
            DeclarationGenerationTests.Root(),
            "evidence",
            "r-q98-ready-gate",
            "ado-persist-xml-longvarbinary-and-numeric-kept-bytes-accdb",
            "r-q98-ready-gate.ado-persist-xml-longvarbinary-and-numeric-kept-bytes-accdb.8738dd3642.a1.json");

        byte[] expectedXml = LoadKeptHandleBytes(recordPath, "hxml");
        byte[] expectedAdtg = LoadKeptHandleBytes(recordPath, "hadtg");
        Assert.Equal(4117, expectedXml.Length);
        Assert.Equal(ExpectedQ98TypedXmlSha256, Convert.ToHexStringLower(SHA256.HashData(expectedXml)));
        Assert.Equal(1156, expectedAdtg.Length);
        Assert.Equal(ExpectedQ98TypedAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(expectedAdtg)));

        string dbPath = CopyFixture(Ado1bMainFixtureSha, "w180-r-ado-1b-main.accdb");
        string xmlPath = TempPath(".xml");
        string adtgPath = TempPath(".adtg");

        ConnectionObject cn = OpenAceConnection(dbPath, mode: 1);
        CalcDb.Com.Ado.RecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", AdUseClient));
        Ok(Method(rs, "Open", "SELECT * FROM T ORDER BY ID", cn, AdOpenStatic, AdLockReadOnly, AdCmdText));
        Assert.Equal(7, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "Save", xmlPath, AdPersistXml));
        Ok(Method(rs, "Save", adtgPath, AdPersistAdtg));
        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));

        byte[] actualXml = File.ReadAllBytes(xmlPath);
        byte[] actualAdtg = File.ReadAllBytes(adtgPath);

        Assert.Equal(expectedXml.Length, actualXml.Length);
        Assert.Equal(ExpectedQ98TypedXmlSha256, Convert.ToHexStringLower(SHA256.HashData(actualXml)));
        Assert.Equal(expectedXml, actualXml);

        Assert.Equal(expectedAdtg.Length, actualAdtg.Length);
        Assert.Equal(ExpectedQ98TypedAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(actualAdtg)));
        Assert.Equal(expectedAdtg, actualAdtg);

        // Reopen persisted XML and verify wrapped LongVarBinary (B) and Numeric (N) values roundtrip faithfully.
        CalcDb.Com.Ado.RecordsetObject rx = CreateAdoRecordset();
        Ok(Method(rx, "Open", xmlPath, Missing(), AdOpenStatic, AdLockReadOnly, AdCmdFile));
        Assert.Equal(7, Int32Value(Ok(Get(rx, "RecordCount"))));
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rx, "Fields")));
        Assert.Equal(15, Int32Value(Ok(Get(fields, "Count"))));
        DispatchObject bField = Item(fields, "B");
        Assert.Equal(new byte[] { 0x00, 0x01, 0x02, 0xFF, 0x00 }, ByteArrayValue(Ok(Get(bField, "Value"))));
        DispatchObject nField = Item(fields, "N");
        Assert.Equal(12884901888m, DecimalValueOf(Ok(Get(nField, "Value"))));
        Ok(Method(rx, "Close"));
    }

    [Fact]
    public void TableDef_OpenRecordset_respects_depth0_dbPageTimeout_staleness_and_refresh()
    {
        // Wave 179 Finding 5.2: TableDef.OpenRecordset mirrors Database.OpenRecordset depth-0 dbPageTimeout (5000 ms).
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w180-tdf-pagetimeout.accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject tdT = Item(tdfs, "T");

        // Prime T's pages in reader cache via TableDef.OpenRecordset(dbOpenSnapshot).
        Assert.Equal(10, ReadFirstRowN(tdT, DbOpenSnapshot));

        // External OS process commits T.N = 1010 for ID = 1.
        CommitExternalOsSql(path, "UPDATE T SET N = N + 1000 WHERE ID = 1");

        // < 5000 ms (4000 ms): TableDef.OpenRecordset stays cached stale (10) across Snapshot, Dynaset, and Table types.
        db.Session.AdvanceDiskRefreshClockForTest(4000);
        Assert.Equal(10, ReadFirstRowN(tdT, DbOpenSnapshot));
        Assert.Equal(10, ReadFirstRowN(tdT, DbOpenDynaset));
        Assert.Equal(10, ReadFirstRowN(tdT, DbOpenTable));

        // At Depth > 0 even when >= 5000 ms elapsed (7000 ms): skips depth-0 PageTimeout refresh and stays stale (10).
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);
        Ok(Method(ws, "BeginTrans"));
        db.Session.AdvanceDiskRefreshClockForTest(3000);
        Assert.Equal(10, ReadFirstRowN(tdT, DbOpenSnapshot));
        Assert.Equal(10, ReadFirstRowN(tdT, DbOpenDynaset));
        Ok(Method(ws, "Rollback"));

        // Back at Depth == 0 with >= 5000 ms elapsed: TableDef.OpenRecordset refreshes and reads 1010!
        Assert.Equal(1010, ReadFirstRowN(tdT, DbOpenSnapshot));
        Assert.Equal(1010, ReadFirstRowN(tdT, DbOpenDynaset));
        Assert.Equal(1010, ReadFirstRowN(tdT, DbOpenTable));

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void QueryDef_OpenRecordset_saved_and_temporary_respects_depth0_dbPageTimeout_staleness_and_refresh()
    {
        // Wave 179 Finding 5.2: saved and temporary QueryDef.OpenRecordset mirror Database.OpenRecordset depth-0 dbPageTimeout (5000 ms).
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w180-qdf-pagetimeout.accdb");

        // Create and commit saved QueryDef QRead before opening the shared reader handle so BeginTrans has no pending deferred CreateQueryDef commit.
        DBEngineObject engSetup = CreateDaoEngine(fresh: true);
        DatabaseObject dbSetup = OpenDaoPath(path, exclusive: false, readOnly: false, engine: engSetup);
        Ok(Method(dbSetup, "CreateQueryDef", "QRead", "SELECT N FROM T WHERE ID = 1"));
        Ok(Method(dbSetup, "Close"));

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        // Open saved QueryDef QRead and create a temporary QueryDef (empty name).
        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        DispatchObject qSaved = Item(qdfs, "QRead");
        DispatchObject qTemp = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT N FROM T WHERE ID = 1")));

        // Prime T's pages in reader cache.
        Assert.Equal(10, ReadSingleInt32FromQueryDef(qSaved, DbOpenSnapshot));
        Assert.Equal(10, ReadSingleInt32FromQueryDef(qTemp, DbOpenSnapshot));

        // External OS process commits T.N = 1010 for ID = 1.
        CommitExternalOsSql(path, "UPDATE T SET N = N + 1000 WHERE ID = 1");

        // < 5000 ms (4000 ms): both saved and temporary QueryDef.OpenRecordset stay cached stale (10).
        db.Session.AdvanceDiskRefreshClockForTest(4000);
        Assert.Equal(10, ReadSingleInt32FromQueryDef(qSaved, DbOpenSnapshot));
        Assert.Equal(10, ReadSingleInt32FromQueryDef(qTemp, DbOpenSnapshot));

        // At Depth > 0 even when >= 5000 ms elapsed (7000 ms): skips depth-0 PageTimeout refresh and stays stale (10).
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);
        Ok(Method(ws, "BeginTrans"));
        db.Session.AdvanceDiskRefreshClockForTest(3000);
        Assert.Equal(10, ReadSingleInt32FromQueryDef(qSaved, DbOpenSnapshot));
        Assert.Equal(10, ReadSingleInt32FromQueryDef(qTemp, DbOpenSnapshot));
        Ok(Method(ws, "Rollback"));

        // Back at Depth == 0 with >= 5000 ms elapsed: saved QueryDef.OpenRecordset refreshes and reads 1010!
        Assert.Equal(1010, ReadSingleInt32FromQueryDef(qSaved, DbOpenSnapshot));

        // Commit a second external OS update (1010 -> 2010) and verify temporary QueryDef.OpenRecordset refreshes independently too!
        CommitExternalOsSql(path, "UPDATE T SET N = N + 1000 WHERE ID = 1");
        db.Session.AdvanceDiskRefreshClockForTest(4000);
        Assert.Equal(1010, ReadSingleInt32FromQueryDef(qTemp, DbOpenSnapshot));
        db.Session.AdvanceDiskRefreshClockForTest(1500);
        Assert.Equal(2010, ReadSingleInt32FromQueryDef(qTemp, DbOpenSnapshot));

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Link_attach_exclusive_kept_accdb_reads_attributes_updatable_connect_and_sourcetablename()
    {
        // evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb (316ee3e8e7.a1
        // Part A calls 18-31, 41-48, after-link-excl, after-link-excl-createdb):
        // MSysObjects.Flags = 0x40200000 (Type == 6) -> DAO TableDef.Attributes = 0x40010000 (1073807360),
        // Updatable = False, Connect = ";DATABASE=work\q98-link-src.accdb", SourceTableName = "T".
        string recordPath = Path.Combine(
            DeclarationGenerationTests.Root(),
            "evidence",
            "r-q98-ready-gate",
            "link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb",
            "r-q98-ready-gate.link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb.316ee3e8e7.a1.json");

        byte[] hostBytes = LoadKeptHandleBytes(recordPath, "hl1");
        byte[] hostCreateDbBytes = LoadKeptHandleBytes(recordPath, "hl2");
        Assert.Equal(ExpectedQ98LinkHostSha256, Convert.ToHexStringLower(SHA256.HashData(hostBytes)));
        Assert.Equal(ExpectedQ98LinkHostCreateDbSha256, Convert.ToHexStringLower(SHA256.HashData(hostCreateDbBytes)));

        VerifyAttachExclusiveSnapshot(hostBytes, "w180-q98-link-host.accdb");
        VerifyAttachExclusiveSnapshot(hostCreateDbBytes, "w180-q98-link-host-createdb.accdb");
    }

    private void VerifyAttachExclusiveSnapshot(byte[] accdbBytes, string fileName)
    {
        string path = TempPath("-" + fileName);
        File.WriteAllBytes(path, accdbBytes);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        // Verify the exact on-disk catalog row values from ACE's kept snapshot.
        CatalogEntry lkEntry = Assert.Single(db.Catalog.AttachedTables(), e => string.Equals(e.Name, "LK", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(6, lkEntry.Type);
        Assert.Equal(0x40200000, lkEntry.Flags);
        Assert.Equal("T", lkEntry.ForeignName);
        Assert.True(string.IsNullOrEmpty(lkEntry.Connect));
        Assert.NotNull(lkEntry.Database);
        Assert.EndsWith(@"\work\q98-link-src.accdb", lkEntry.Database!, StringComparison.OrdinalIgnoreCase);

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject lk = Item(tdfs, "LK");
        Assert.Equal("LK", TextValue(Ok(Get(lk, "Name"))));
        Assert.Equal(0x40010000, Int32Value(Ok(Get(lk, "Attributes")))); // 1073807360 = dbAttachedTable | dbAttachExclusive
        Assert.Equal($";DATABASE={lkEntry.Database}", TextValue(Ok(Get(lk, "Connect"))));
        Assert.Equal("T", TextValue(Ok(Get(lk, "SourceTableName"))));
        Assert.False(BoolValue(Ok(Get(lk, "Updatable"))));

        // Unrecorded Attributes mutation and RefreshLink on a dbAttachExclusive linked table stay refused cleanly.
        Failure putFail = Fail(Put(lk, "Attributes", 0));
        Assert.Equal(FailureKind.NotImplemented, putFail.Kind);
        Failure refreshFail = Fail(Method(lk, "RefreshLink"));
        Assert.Equal(FailureKind.NotModelled, refreshFail.Kind);
        Assert.StartsWith("NotModelled.LinkedTableDefRefreshAttachExclusive:", refreshFail.Description, StringComparison.Ordinal);

        Ok(Method(db, "Close"));
    }

    private int ReadFirstRowN(DispatchObject tableDef, int recordsetType)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(tableDef, "OpenRecordset", recordsetType)));
        try
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject field = Item(fields, "N");
            return Int32Value(Ok(Get(field, "Value")));
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
    }

    private int ReadSingleInt32FromQueryDef(DispatchObject queryDef, int recordsetType)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(queryDef, "OpenRecordset", recordsetType)));
        try
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            DispatchObject field = Item(fields, 0);
            return Int32Value(Ok(Get(field, "Value")));
        }
        finally
        {
            Ok(Method(rs, "Close"));
        }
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
        DispatchObject wsExternal = Item(Recover<DispatchObject>(Ok(Get(engExternal, "Workspaces"))), 0);
        Ok(Method(wsExternal, "BeginTrans"));
        foreach (string sql in statements)
        {
            Ok(Method(dbStaging, "Execute", sql, 128));
        }
        Ok(Method(wsExternal, "CommitTrans"));
        Ok(Method(dbStaging, "Close"));

        byte[] committedImage = File.ReadAllBytes(stagingPath);
        using (var fs = new FileStream(sharedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            fs.Position = 0;
            fs.Write(committedImage, 0, committedImage.Length);
            fs.SetLength(committedImage.Length);
            fs.Flush(flushToDisk: true);
        }
    }

    private static byte[] LoadKeptHandleBytes(string recordPath, string handleName)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("handle", out JsonElement h)
                && string.Equals(h.GetString(), handleName, StringComparison.Ordinal)
                && ev.TryGetProperty("bytes", out JsonElement b))
            {
                return Convert.FromHexString(b.GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept bytes for handle '{handleName}' not found in '{recordPath}'.");
    }

    private static byte[] ByteArrayValue(CallResult result)
    {
        using OwnedVariant v = result.Value!;
        Assert.Equal(VarType.Array | VarType.UI1, v.Type);
        nint psa = v.Pointer->Pointer;
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Single(shape);
        byte[] bytes = new byte[shape[0].Count];
        if (bytes.Length > 0)
        {
            new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, shape[0].Lower), bytes.Length).CopyTo(bytes);
        }
        return bytes;
    }

    private static decimal DecimalValueOf(CallResult result)
    {
        using OwnedVariant v = result.Value!;
        Assert.Equal(VarType.Decimal, v.Type);
        return AdoAdtgCodec.ReadDecimalValue(v).ToDecimal();
    }

    [Fact]
    public void TableDef_OpenRecordset_after_external_peer_drop_and_page_timeout_fails_3078_instead_of_resurrecting_stale_entry()
    {
        // Gate 4 Finding 1: when an external peer drops T and dbPageTimeout (>= 5000 ms) expires,
        // TableDef.OpenRecordset(dbOpenSnapshot) must not resurrect the pre-refresh CatalogEntry;
        // it must observe DroppedByPeer and fail DAO 3078 (evidence/r-q47-bigint-expr-edges/mh-held-tdf-after-drop-accdb).
        string path = CopyFixture(RLock34TxnMainAccdbSha, "w180-tdf-drop-pagetimeout.accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        DispatchObject tdT = Item(tdfs, "T");

        Assert.Equal(10, ReadFirstRowN(tdT, DbOpenSnapshot));

        // External OS peer drops T cleanly after reader closed its snapshot.
        CommitExternalOsSql(path, "DROP TABLE T");

        // Within dbPageTimeout (< 5000 ms): cached T still reads 10 (use 1500 ms so up to 3.4 s real setup wall time under load stays < 5000 ms).
        db.Session.AdvanceDiskRefreshClockForTest(1500);
        Assert.Equal(10, ReadFirstRowN(tdT, DbOpenSnapshot));

        // Once dbPageTimeout (>= 5000 ms) expires: RefreshIfPageTimeoutExpired reloads Catalog, marks T DroppedByPeer,
        // and TableDef.OpenRecordset(dbOpenSnapshot) fails DAO 3078 instead of reading freed pages.
        db.Session.AdvanceDiskRefreshClockForTest(4000);
        Failure dropFail = Fail(Method(tdT, "OpenRecordset", DbOpenSnapshot));
        Assert.Equal(FailureKind.Dao, dropFail.Kind);
        Assert.Equal(3078, dropFail.Number);

        Ok(Method(db, "Close"));
    }
}
