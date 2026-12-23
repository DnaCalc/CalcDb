using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;
using System.Text;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 166 Track 1 (<c>R-ADO-1</c>, <c>ADO-PERSIST</c>, II-12 §24):
/// <list type="bullet">
///   <item><c>evidence/r-q95-ready-gate/ado-persist-typed-and-stream-roundtrip-kept-bytes-accdb</c>
///     (<c>f28fc2820e.a1</c>): all 14 scalar types (<c>Id, B, I, L, S, D, C, Dec(10,4), Dt, Yn, Txt, Mem, Bin(8), G</c>)
///     across static read-only (<c>typed.xml</c> 3651B, <c>typed.adtg</c> 929B), client batch-optimistic clean
///     (<c>typed-batch.xml</c> 4257B, <c>typed-batch.adtg</c> 1088B), client batch-optimistic pending
///     (<c>typed-batch-pending.xml</c> 4358B, <c>typed-batch-pending.adtg</c> 1118B), plus <c>ADODB.Stream</c>
///     XML (7552B, Type=2) &amp; ADTG (929B, Type=1) roundtrip and <c>OriginalValue</c>.</item>
///   <item><c>evidence/r-ado-1b/persist-roundtrip-typed</c> (<c>90eac1fd94.a1</c>): <c>t.adtg</c> (1156B) exact
///     SHA-256, plus <c>t.xml</c> exact length (4117B) and 15-column reopen roundtrip (exact <c>t.xml</c> SHA-256
///     awaits kept-byte capture).</item>
///   <item><c>evidence/r-str-ado-act/ado-persist</c> (<c>4ad2e7d2b5.a1</c>): <c>k.adtg</c> (985B) and
///     <c>k-pending.adtg</c> (1005B) exact lengths plus pending ADTG/XML reopen roundtrip (COUNTER-column updatable
///     exact SHA-256s await kept-byte capture).</item>
///   <item><c>evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb</c> (<c>75e53236cb.a1</c> calls 30,
///     125): DAO <c>Indexes.Append</c> appends at end until <c>Refresh()</c> on both ACCDB and MDB.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave166Track1AdoPersistTests : IDisposable
{
    private const string Ado1bMainFixture = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7"; // r-ado-1b-main.accdb
    private const string Ado4Fixture = "98b792c86d8ea840c1028fd0a067ef6b9917e4dfbeb18ee78cb1acb4309cf310"; // r-str-ado-act-ado4-accdb.accdb

    private const string ExpectedTypedXmlSha256 = "bc9b9e78e8e72d9e82a56e2a6a374129a0b1be27fddef578d10b2471a013fb82";
    private const string ExpectedTypedAdtgSha256 = "5ca936177e4258680a74c5d675d024d0db1554c51a27f05a74cade64df7727df";
    private const string ExpectedTypedBatchXmlSha256 = "42a5c6534eff113fd6161f041d5c4e533588c328eef00d26f88ec52884ed4d32";
    private const string ExpectedTypedBatchAdtgSha256 = "8384de73821a41e2a6703b3cb11815e41bc512073bc1ff265f06dd8eeacd3d2a";
    private const string ExpectedTypedBatchPendingXmlSha256 = "ede7ebc0469f69655d584d85f0bfd4ce0cdf3fb83065c24a81389b75dbd61d53";
    private const string ExpectedTypedBatchPendingAdtgSha256 = "cbce3998a909408593dc84296cd63c754b5e8943607e78afb719e94857846315";

    private const string ExpectedRado1bTypedAdtgSha256 = "8f7d64581c2061b35aa008d69d70e520bdaa37f2edd62313d97f1d5689137494";

    private const int AdUseClient = 3;
    private const int AdOpenKeyset = 1;
    private const int AdOpenStatic = 3;
    private const int AdLockReadOnly = 1;
    private const int AdLockOptimistic = 3;
    private const int AdLockBatchOptimistic = 4;
    private const int AdCmdText = 1;
    private const int AdCmdFile = 256;
    private const int AdPersistAdtg = 0;
    private const int AdPersistXml = 1;

    private readonly string _tempDir;
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = [];
    private readonly List<nint> _cells = [];

    public Wave166Track1AdoPersistTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w166-t1-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            if (_held[i] != 0)
            {
                Marshal.Release(_held[i]);
            }
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt != VarType.Dispatch)
            {
                _ = VariantClear(v);
            }
            NativeMemory.Free(v);
        }
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void Persist_R_q95_all_14_types_files_and_streams_match_exact_kept_bytes_and_roundtrip()
    {
        string recordPath = Path.Combine(
            DeclarationGenerationTests.Root(),
            "evidence",
            "r-q95-ready-gate",
            "ado-persist-typed-and-stream-roundtrip-kept-bytes-accdb",
            "r-q95-ready-gate.ado-persist-typed-and-stream-roundtrip-kept-bytes-accdb.f28fc2820e.a1.json");

        byte[] expTypedXml = LoadKeptHandleBytes(recordPath, "h1");
        byte[] expTypedAdtg = LoadKeptHandleBytes(recordPath, "h2");
        byte[] expBatchXml = LoadKeptHandleBytes(recordPath, "h3");
        byte[] expBatchAdtg = LoadKeptHandleBytes(recordPath, "h4");
        byte[] expPendingXml = LoadKeptHandleBytes(recordPath, "h5");
        byte[] expPendingAdtg = LoadKeptHandleBytes(recordPath, "h6");

        Assert.Equal(ExpectedTypedXmlSha256, Convert.ToHexStringLower(SHA256.HashData(expTypedXml)));
        Assert.Equal(ExpectedTypedAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(expTypedAdtg)));
        Assert.Equal(ExpectedTypedBatchXmlSha256, Convert.ToHexStringLower(SHA256.HashData(expBatchXml)));
        Assert.Equal(ExpectedTypedBatchAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(expBatchAdtg)));
        Assert.Equal(ExpectedTypedBatchPendingXmlSha256, Convert.ToHexStringLower(SHA256.HashData(expPendingXml)));
        Assert.Equal(ExpectedTypedBatchPendingAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(expPendingAdtg)));

        string dbPath = Path.Combine(_tempDir, "q95-p3-persist.accdb");
        DBEngineObject eng = CreateDaoEngine();
        DaoDatabaseObject db0 = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", dbPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128));
        OkVoid(Method(db0, "Close"));

        ConnectionObject cn = OpenAdoConnection(dbPath);
        OkVoid(Method(cn, "Execute", "CREATE TABLE T (Id LONG PRIMARY KEY, B BYTE, I SHORT, L LONG, S SINGLE, D DOUBLE, C CURRENCY, [Dec] DECIMAL(10,4), Dt DATETIME, Yn YESNO, Txt TEXT(20), Mem LONGTEXT, Bin BINARY(8), G GUID)"));
        OkVoid(Method(cn, "Execute", "INSERT INTO T (Id, B, I, L, S, D, C, [Dec], Dt, Yn, Txt, Mem, G) VALUES (1, 255, -32768, -2147483648, -1.5, -123.456789, -98765.4321, -12345.6789, #2026-03-15 14:30:45#, True, 'hi & <x> \"q\"', 'memo line1', '{12345678-9ABC-DEF0-1234-56789ABCDEF0}')"));
        OkVoid(Method(cn, "Execute", "INSERT INTO T (Id, B, I, L, S, D, C, [Dec], Dt, Yn, Txt, Mem, Bin, G) VALUES (2, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, False, NULL, NULL, NULL, NULL)"));

        AdoRecordsetObject rset = CreateRecordset();
        OkVoid(Method(rset, "Open", "SELECT Id, Bin, Mem FROM T WHERE Id = 1", cn, AdOpenKeyset, AdLockOptimistic, AdCmdText));
        AdoFieldsObject rsetf = As<AdoFieldsObject>(Get(rset, "Fields"));
        AdoFieldObject fbin = As<AdoFieldObject>(Get(rsetf, "Item", "Bin"));
        OkVoid(Put(fbin, "Value", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
        AdoFieldObject fmem = As<AdoFieldObject>(Get(rsetf, "Item", "Mem"));
        OkVoid(Put(fmem, "Value", "memo line1\r\nline2"));
        OkVoid(Method(rset, "Update"));
        OkVoid(Method(rset, "Close"));

        string typedXmlPath = Path.Combine(_tempDir, "typed.xml");
        string typedAdtgPath = Path.Combine(_tempDir, "typed.adtg");
        string batchXmlPath = Path.Combine(_tempDir, "typed-batch.xml");
        string batchAdtgPath = Path.Combine(_tempDir, "typed-batch.adtg");
        string pendingXmlPath = Path.Combine(_tempDir, "typed-batch-pending.xml");
        string pendingAdtgPath = Path.Combine(_tempDir, "typed-batch-pending.adtg");

        AdoRecordsetObject rs1 = CreateRecordset();
        OkVoid(Put(rs1, "CursorLocation", AdUseClient));
        OkVoid(Method(rs1, "Open", "SELECT * FROM T ORDER BY Id", cn, AdOpenStatic, AdLockReadOnly, AdCmdText));
        OkVoid(Method(rs1, "Save", typedXmlPath, AdPersistXml));
        OkVoid(Method(rs1, "Save", typedAdtgPath, AdPersistAdtg));

        AdoStreamObject stmXml = CreateStream();
        OkVoid(Method(rs1, "Save", stmXml, AdPersistXml));
        int stmXmlSize = IntValue(Get(stmXml, "Size"));
        Assert.Equal(2, IntValue(Get(stmXml, "Type")));
        OkVoid(Put(stmXml, "Position", 0));
        AdoRecordsetObject rsSXml = CreateRecordset();
        OkVoid(Method(rsSXml, "Open", stmXml));
        Assert.Equal(2, IntValue(Get(rsSXml, "RecordCount")));
        OkVoid(Method(rsSXml, "Close"));
        OkVoid(Method(stmXml, "Close"));

        AdoStreamObject stmAdtg = CreateStream();
        OkVoid(Method(rs1, "Save", stmAdtg, AdPersistAdtg));
        int stmAdtgSize = IntValue(Get(stmAdtg, "Size"));
        Assert.Equal(1, IntValue(Get(stmAdtg, "Type")));
        OkVoid(Put(stmAdtg, "Position", 0));
        AdoRecordsetObject rsSAdtg = CreateRecordset();
        OkVoid(Method(rsSAdtg, "Open", stmAdtg));
        Assert.Equal(2, IntValue(Get(rsSAdtg, "RecordCount")));
        OkVoid(Method(rsSAdtg, "Close"));
        OkVoid(Method(stmAdtg, "Close"));
        OkVoid(Method(rs1, "Close"));

        AdoRecordsetObject rs2 = CreateRecordset();
        OkVoid(Put(rs2, "CursorLocation", AdUseClient));
        OkVoid(Method(rs2, "Open", "SELECT * FROM T ORDER BY Id", cn, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
        OkVoid(Method(rs2, "Save", batchXmlPath, AdPersistXml));
        OkVoid(Method(rs2, "Save", batchAdtgPath, AdPersistAdtg));
        AdoFieldsObject rs2f = As<AdoFieldsObject>(Get(rs2, "Fields"));
        AdoFieldObject rs2txt = As<AdoFieldObject>(Get(rs2f, "Item", "Txt"));
        OkVoid(Put(rs2txt, "Value", "pending-edit"));
        OkVoid(Method(rs2, "Update"));
        Assert.Equal(2, IntValue(Get(rs2, "Status")));
        OkVoid(Method(rs2, "Save", pendingXmlPath, AdPersistXml));
        OkVoid(Method(rs2, "Save", pendingAdtgPath, AdPersistAdtg));
        OkVoid(Method(rs2, "Close"));
        OkVoid(Method(cn, "Close"));

        Assert.Equal(expTypedAdtg, File.ReadAllBytes(typedAdtgPath));
        Assert.Equal(expBatchAdtg, File.ReadAllBytes(batchAdtgPath));
        Assert.Equal(expPendingAdtg, File.ReadAllBytes(pendingAdtgPath));
        Assert.Equal(929, stmAdtgSize);

        Assert.Equal(expTypedXml, File.ReadAllBytes(typedXmlPath));
        Assert.Equal(expBatchXml, File.ReadAllBytes(batchXmlPath));
        Assert.Equal(expPendingXml, File.ReadAllBytes(pendingXmlPath));
        Assert.Equal(7552, stmXmlSize);

        VerifyReopenTyped(typedXmlPath);
        VerifyReopenTyped(typedAdtgPath);

        VerifyReopenPending(pendingXmlPath);
        VerifyReopenPending(pendingAdtgPath);
    }

    [Fact]
    public void Persist_R_ado_1b_t_adtg_exact_sha256_and_t_xml_exact_length_and_roundtrip()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());

        // 1. evidence/r-ado-1b/persist-roundtrip-typed (90eac1fd94.a1): t.adtg (1156B) & t.xml (4117B)
        string db1 = CopyFixture(store, Ado1bMainFixture, "r-ado-1b-main.accdb");
        string tAdtgPath = Path.Combine(_tempDir, "t.adtg");
        string tXmlPath = Path.Combine(_tempDir, "t.xml");
        ConnectionObject cn1 = OpenAdoConnection(db1, mode: 1);
        AdoRecordsetObject rs1 = CreateRecordset();
        OkVoid(Put(rs1, "CursorLocation", AdUseClient));
        OkVoid(Method(rs1, "Open", "SELECT * FROM T ORDER BY ID", cn1, AdOpenStatic, AdLockReadOnly, AdCmdText));
        OkVoid(Method(rs1, "Save", tAdtgPath, AdPersistAdtg));
        OkVoid(Method(rs1, "Save", tXmlPath, AdPersistXml));
        OkVoid(Method(rs1, "Close"));
        OkVoid(Method(cn1, "Close"));

        byte[] tAdtg = File.ReadAllBytes(tAdtgPath);
        byte[] tXml = File.ReadAllBytes(tXmlPath);
        Assert.Equal(1156, tAdtg.Length);
        Assert.Equal(ExpectedRado1bTypedAdtgSha256, Convert.ToHexStringLower(SHA256.HashData(tAdtg)));
        // t.xml matches exact 4117B length and full 15-column reopen roundtrip (kept bytes were not retained in 90eac1fd94.a1).
        Assert.Equal(4117, tXml.Length);

        AdoRecordsetObject rx = CreateRecordset();
        OkVoid(Method(rx, "Open", tXmlPath, MissingArg(), AdOpenStatic, AdLockReadOnly, AdCmdFile));
        Assert.Equal(7, IntValue(Get(rx, "RecordCount")));
        AdoFieldsObject rxf = As<AdoFieldsObject>(Get(rx, "Fields"));
        Assert.Equal(15, IntValue(Get(rxf, "Count")));
        Assert.Equal(new byte[] { 0x00, 0x01, 0x02, 0xFF, 0x00 }, ByteArrayValue(Get(As<AdoFieldObject>(Get(rxf, "Item", "B")), "Value")));
        OkVoid(Method(rx, "Close"));
    }

    [Fact]
    public void Persist_R_str_ado_act_k_adtg_exact_lengths_and_pending_roundtrip()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());

        // 2. evidence/r-str-ado-act/ado-persist (4ad2e7d2b5.a1): k.adtg (985B), k-pending.adtg (1005B), k-pending.xml (3430B)
        string db2 = CopyFixture(store, Ado4Fixture, "r-str-ado-act-ado4-accdb.accdb");
        string kAdtgPath = Path.Combine(_tempDir, "k.adtg");
        string kPendAdtgPath = Path.Combine(_tempDir, "k-pending.adtg");
        string kPendXmlPath = Path.Combine(_tempDir, "k-pending.xml");
        ConnectionObject cn2 = OpenAdoConnection(db2, mode: 1);
        AdoRecordsetObject rs2 = CreateRecordset();
        OkVoid(Put(rs2, "CursorLocation", AdUseClient));
        OkVoid(Method(rs2, "Open", "SELECT * FROM K ORDER BY ID", cn2, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
        OkVoid(Method(rs2, "Save", kAdtgPath, AdPersistAdtg));
        AdoFieldsObject fl2 = As<AdoFieldsObject>(Get(rs2, "Fields"));
        AdoFieldObject ft2 = As<AdoFieldObject>(Get(fl2, "Item", "T"));
        OkVoid(Put(ft2, "Value", "pending"));
        OkVoid(Method(rs2, "Update"));
        OkVoid(Method(rs2, "Save", kPendAdtgPath, AdPersistAdtg));
        OkVoid(Method(rs2, "Save", kPendXmlPath, AdPersistXml));
        OkVoid(Method(rs2, "Close"));
        OkVoid(Method(cn2, "Close"));

        byte[] kAdtg = File.ReadAllBytes(kAdtgPath);
        byte[] kPendAdtg = File.ReadAllBytes(kPendAdtgPath);
        byte[] kPendXml = File.ReadAllBytes(kPendXmlPath);
        // k.adtg (985B) and k-pending.adtg (1005B) match exact lengths and roundtrip (COUNTER-column updatable kept bytes
        // were not retained in 4ad2e7d2b5.a1, so exact SHA-256 / COUNTER XML attributes await kept-byte capture).
        Assert.Equal(985, kAdtg.Length);
        Assert.Equal(1005, kPendAdtg.Length);
        Assert.True(kPendXml.Length > 0);

        AdoRecordsetObject ra = CreateRecordset();
        OkVoid(Method(ra, "Open", kPendAdtgPath, MissingArg(), AdOpenStatic, AdLockBatchOptimistic, AdCmdFile));
        Assert.Equal(4, IntValue(Get(ra, "RecordCount")));
        Assert.Equal(2, IntValue(Get(ra, "Status")));
        AdoFieldsObject raf = As<AdoFieldsObject>(Get(ra, "Fields"));
        Assert.Equal("pending", TextValue(Get(As<AdoFieldObject>(Get(raf, "Item", "T")), "Value")));
        Assert.Equal("alpha", TextValue(Get(As<AdoFieldObject>(Get(raf, "Item", "T")), "OriginalValue")));
        Assert.Equal(new byte[] { 0x00, 0x01, 0x02, 0xFF, 0x00 }, ByteArrayValue(Get(As<AdoFieldObject>(Get(raf, "Item", "B")), "Value")));
        OkVoid(Method(ra, "Close"));

        AdoRecordsetObject rx = CreateRecordset();
        OkVoid(Method(rx, "Open", kPendXmlPath, MissingArg(), AdOpenStatic, AdLockBatchOptimistic, AdCmdFile));
        Assert.Equal(4, IntValue(Get(rx, "RecordCount")));
        Assert.Equal(2, IntValue(Get(rx, "Status")));
        AdoFieldsObject rxf = As<AdoFieldsObject>(Get(rx, "Fields"));
        Assert.Equal("pending", TextValue(Get(As<AdoFieldObject>(Get(rxf, "Item", "T")), "Value")));
        Assert.Equal("alpha", TextValue(Get(As<AdoFieldObject>(Get(rxf, "Item", "T")), "OriginalValue")));
        Assert.Equal(new byte[] { 0x00, 0x01, 0x02, 0xFF, 0x00 }, ByteArrayValue(Get(As<AdoFieldObject>(Get(rxf, "Item", "B")), "Value")));
        OkVoid(Method(rx, "Close"));
    }

    private void VerifyReopenTyped(string path)
    {
        AdoRecordsetObject r = CreateRecordset();
        OkVoid(Method(r, "Open", path, MissingArg(), AdOpenStatic, AdLockReadOnly, AdCmdFile));
        Assert.Equal(1, IntValue(Get(r, "State")));
        Assert.Equal(2, IntValue(Get(r, "RecordCount")));
        AdoFieldsObject flds = As<AdoFieldsObject>(Get(r, "Fields"));
        Assert.Equal(14, IntValue(Get(flds, "Count")));
        Assert.Equal(1, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 0)), "Value")));
        Assert.Equal(255, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 1)), "Value")));
        Assert.Equal(-32768, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 2)), "Value")));
        Assert.Equal(-2147483648, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 3)), "Value")));
        Assert.Equal(-1.5f, SingleValue(Get(As<AdoFieldObject>(Get(flds, "Item", 4)), "Value")));
        Assert.Equal(-123.456789, DoubleValue(Get(As<AdoFieldObject>(Get(flds, "Item", 5)), "Value")));
        Assert.Equal(-987654321L, CurrencyRawValue(Get(As<AdoFieldObject>(Get(flds, "Item", 6)), "Value")));
        Assert.Equal(-12345.6789m, DecimalVal(Get(As<AdoFieldObject>(Get(flds, "Item", 7)), "Value")));
        Assert.Equal(new DateTime(2026, 3, 15, 14, 30, 45).ToOADate(), DoubleValue(Get(As<AdoFieldObject>(Get(flds, "Item", 8)), "Value")), 9);
        Assert.Equal(-1, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 9)), "Value")));
        Assert.Equal("hi & <x> \"q\"", TextValue(Get(As<AdoFieldObject>(Get(flds, "Item", 10)), "Value")));
        Assert.Equal(24, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 10)), "ActualSize")));
        Assert.Equal("memo line1\r\nline2", TextValue(Get(As<AdoFieldObject>(Get(flds, "Item", 11)), "Value")));
        Assert.Equal(34, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 11)), "ActualSize")));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, ByteArrayValue(Get(As<AdoFieldObject>(Get(flds, "Item", 12)), "Value")));
        Assert.Equal(8, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 12)), "ActualSize")));
        Assert.Equal("{12345678-9ABC-DEF0-1234-56789ABCDEF0}", TextValue(Get(As<AdoFieldObject>(Get(flds, "Item", 13)), "Value")));
        Assert.Equal(16, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 13)), "ActualSize")));

        OkVoid(Method(r, "MoveNext"));
        Assert.Equal(2, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 0)), "Value")));
        Assert.Equal(0, IntValue(Get(As<AdoFieldObject>(Get(flds, "Item", 9)), "Value")));
        for (int c = 1; c < 14; c++)
        {
            if (c == 9) continue;
            Assert.True(IsNullValue(Get(As<AdoFieldObject>(Get(flds, "Item", c)), "Value")), $"Expected row 2 col {c} to be Null");
        }
        OkVoid(Method(r, "Close"));
    }

    private void VerifyReopenPending(string path)
    {
        AdoRecordsetObject r = CreateRecordset();
        OkVoid(Method(r, "Open", path, MissingArg(), AdOpenStatic, AdLockBatchOptimistic, AdCmdFile));
        Assert.Equal(2, IntValue(Get(r, "RecordCount")));
        Assert.Equal(2, IntValue(Get(r, "Status")));
        AdoFieldsObject flds = As<AdoFieldsObject>(Get(r, "Fields"));
        AdoFieldObject txt = As<AdoFieldObject>(Get(flds, "Item", "Txt"));
        Assert.Equal("pending-edit", TextValue(Get(txt, "Value")));
        Assert.Equal("hi & <x> \"q\"", TextValue(Get(txt, "OriginalValue")));
        OkVoid(Method(r, "Close"));
    }

    private static byte[] LoadKeptHandleBytes(string recordPath, string handleName)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement ek) && ek.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept handle '{handleName}' not found in {recordPath}.");
    }

    private string CopyFixture(ArtifactStore store, string sha256, string fileName)
    {
        string dst = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(dst, store.ReadAll(sha256));
        return dst;
    }

    private ConnectionObject OpenAdoConnection(string dbPath, int mode = 0)
    {
        nint raw = 0;
        Assert.Equal(0, ConnectionObject.Create(new HostBinding(0xAD0_1661, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        ConnectionObject cn = ComObject.Recover<ConnectionObject>(raw);
        _ptrs[cn] = raw;
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        if (mode != 0)
        {
            OkVoid(Put(cn, "Mode", mode));
        }
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", dbPath));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoRecordsetObject CreateRecordset()
    {
        nint raw = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(new HostBinding(0xAD0_1662, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(raw);
        _ptrs[rs] = raw;
        return rs;
    }

    private AdoStreamObject CreateStream()
    {
        nint raw = 0;
        Assert.Equal(0, AdoStreamObject.Create(new HostBinding(0xAD0_1663, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        AdoStreamObject st = ComObject.Recover<AdoStreamObject>(raw);
        _ptrs[st] = raw;
        return st;
    }

    private DBEngineObject CreateDaoEngine()
    {
        nint raw = 0;
        Assert.Equal(0, DBEngineObject.Create(new HostBinding(0xDA0_1661, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(raw);
        _ptrs[obj] = raw;
        return obj;
    }

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = AllocVariant(args[i]);
        }
        return target.Run(member, padded);
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(AllocVariant)]);

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [AllocVariant(value)]);

    private static object MissingArg() => MissingSentinel.Instance;

    private sealed class MissingSentinel
    {
        public static readonly MissingSentinel Instance = new();
    }

    private nint AllocVariant(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)v);
        switch (value)
        {
            case null:
            case DBNull:
                v->Vt = (ushort)VarType.Null;
                break;
            case MissingSentinel:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((uint)0x80020004);
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case byte[] bytes:
                {
                    nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
                    if (bytes.Length > 0)
                    {
                        bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
                    }
                    v->Vt = (ushort)(VarType.Array | VarType.UI1);
                    v->Pointer = psa;
                    break;
                }
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new NotSupportedException($"Unsupported variant arg: {value.GetType().Name}");
        }
        return (nint)v;
    }

    private static void OkVoid(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        result.ReleaseUntaken();
        result.Value?.Dispose();
    }

    private T As<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        nint ptr = result.OwnsScalar ? result.Scalar.Pointer : result.Value!.Pointer->Pointer;
        Assert.NotEqual(0, ptr);
        if (!result.OwnsScalar)
        {
            Marshal.AddRef(ptr);
            result.Value!.Dispose();
        }
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static int IntValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        int val = (VarType)v.Vt switch
        {
            VarType.I2 or VarType.Bool => (short)v.Int64,
            VarType.UI1 => (byte)v.Int64,
            _ => unchecked((int)v.Int64),
        };
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return val;
    }

    private static string TextValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
        nint bstr = result.HasScalar ? result.Scalar.Pointer : result.Value!.Pointer->Pointer;
        string s = bstr == 0 ? "" : new(Bstrs.Chars(bstr));
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return s;
    }

    private static byte[] ByteArrayValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Source}: {result.Failure?.Description}");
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

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(NativeVariant* pvarg);

    [Theory]
    [InlineData(".accdb", 128)]
    [InlineData(".mdb", 64)]
    public void Dao_Indexes_Append_appends_at_end_until_Refresh_matching_r_q93_calls_30_125(string extension, int dbVersion)
    {
        // evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 calls 30, 125):
        // live DAO appends a newly created Index (IX_DAO_M) at the end of cached Indexes until Refresh() re-sorts alphabetically.
        string dbPath = Path.Combine(_tempDir, $"q93-idx-order{extension}");
        DBEngineObject eng = CreateDaoEngine();
        DaoDatabaseObject db = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", dbPath, ";LANGID=0x0409;CP=1252;COUNTRY=0", dbVersion));
        OkVoid(Method(db, "Execute", "CREATE TABLE TM (Id LONG CONSTRAINT PK_TM PRIMARY KEY, M TEXT(50))", 128));
        OkVoid(Method(db, "Execute", "CREATE INDEX IX_M ON TM (M)", 128));

        DefinitionCollection tdfs = As<DefinitionCollection>(Get(db, "TableDefs"));
        OkVoid(Method(tdfs, "Refresh"));
        TableDefObject tdf = As<TableDefObject>(Get(tdfs, "Item", "TM"));
        DefinitionCollection idxs = As<DefinitionCollection>(Get(tdf, "Indexes"));

        NewIndexObject ix = As<NewIndexObject>(Method(tdf, "CreateIndex", "IX_DAO_M"));
        NewIndexFieldsObject ixFlds = As<NewIndexFieldsObject>(Get(ix, "Fields"));
        NewIndexFieldObject f = As<NewIndexFieldObject>(Method(ix, "CreateField", "M"));
        OkVoid(Method(ixFlds, "Append", f));
        OkVoid(Method(idxs, "Append", ix));

        // Before Refresh(): newly appended index appears at the end (["IX_M", "PK_TM", "IX_DAO_M"]).
        Assert.Equal(["IX_M", "PK_TM", "IX_DAO_M"], IndexNames(idxs));

        // After Refresh(): sorted alphabetically (["IX_DAO_M", "IX_M", "PK_TM"]).
        OkVoid(Method(idxs, "Refresh"));
        Assert.Equal(["IX_DAO_M", "IX_M", "PK_TM"], IndexNames(idxs));

        OkVoid(Method(db, "Close"));
    }

    private string[] IndexNames(DefinitionCollection idxs)
    {
        int count = IntValue(Get(idxs, "Count"));
        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            DispatchObject idx = As<DispatchObject>(Get(idxs, "Item", i));
            names[i] = TextValue(Get(idx, "Name"));
        }
        return names;
    }

    private static float SingleValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Description}");
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal((ushort)VarType.R4, v.Vt);
        float val = BitConverter.Int32BitsToSingle(unchecked((int)v.Int64));
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return val;
    }

    private static double DoubleValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Description}");
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        double val = v.Double;
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return val;
    }

    private static long CurrencyRawValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Description}");
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal((ushort)VarType.Currency, v.Vt);
        long val = v.Int64;
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return val;
    }

    private static decimal DecimalVal(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Description}");
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.True(OwnedVariant.TryReadDecimal(v, out DecimalValue dec, out _));
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return dec.ToDecimal();
    }

    private static bool IsNullValue(CallResult result)
    {
        Assert.True(result.Failure is null, $"Expected S_OK, got {result.Failure?.Scode:X8} {result.Failure?.Description}");
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        bool isNull = (VarType)v.Vt == VarType.Null;
        result.ReleaseUntaken();
        result.Value?.Dispose();
        return isNull;
    }

    [Fact]
    public void PersistXml_decode_rejects_malformed_bin_hex_and_handles_malformed_quotes_and_comments()
    {
        string recordPath = Path.Combine(
            DeclarationGenerationTests.Root(),
            "evidence",
            "r-q95-ready-gate",
            "ado-persist-typed-and-stream-roundtrip-kept-bytes-accdb",
            "r-q95-ready-gate.ado-persist-typed-and-stream-roundtrip-kept-bytes-accdb.f28fc2820e.a1.json");
        string baseXml = Encoding.UTF8.GetString(LoadKeptHandleBytes(recordPath, "h1"));

        // 1. Odd-length bin.hex value fails cleanly with InvalidXmlMessage (E_FAIL).
        string oddHex = baseXml.Replace("0102030405060708", "010203040506070", StringComparison.Ordinal);
        Assert.NotEqual(baseXml, oddHex);
        Assert.False(AdoXmlPersistCodec.TryDecode(Encoding.UTF8.GetBytes(oddHex), out PersistedRecordsetData? d1, out Failure? err1));
        Assert.Null(d1);
        Assert.NotNull(err1);
        Assert.Equal(AdoObject.HResultFail, err1!.Scode);

        // 2. Non-hex characters inside bin.hex value fail cleanly with E_FAIL.
        string badHex = baseXml.Replace("0102030405060708", "01020304050607ZZ", StringComparison.Ordinal);
        Assert.False(AdoXmlPersistCodec.TryDecode(Encoding.UTF8.GetBytes(badHex), out PersistedRecordsetData? d2, out Failure? err2));
        Assert.Null(d2);
        Assert.NotNull(err2);
        Assert.Equal(AdoObject.HResultFail, err2!.Scode);

        // 3. Unterminated attribute quote fails cleanly with E_FAIL instead of throwing.
        string badQuote = baseXml.Replace("Mem='memo line1\r\nline2'", "Mem='memo line1\r\nline2", StringComparison.Ordinal);
        Assert.NotEqual(baseXml, badQuote);
        Assert.False(AdoXmlPersistCodec.TryDecode(Encoding.UTF8.GetBytes(badQuote), out PersistedRecordsetData? d3, out Failure? err3));
        Assert.Null(d3);
        Assert.NotNull(err3);
        Assert.Equal(AdoObject.HResultFail, err3!.Scode);

        // 4. XML comment containing quotes and newlines does not corrupt PreserveRawNewlinesInXmlAttributes scanning.
        string withComment = baseXml.Replace("<rs:data>", "<!-- comment 'quote' \r\n \"line2\" -->\r\n<rs:data>", StringComparison.Ordinal);
        Assert.True(AdoXmlPersistCodec.TryDecode(Encoding.UTF8.GetBytes(withComment), out PersistedRecordsetData? ok, out Failure? err4));
        Assert.Null(err4);
        Assert.NotNull(ok);
        using (ok!)
        {
            Assert.Equal(2, ok.Rows.Count);
            Assert.Equal("memo line1\r\nline2", new string(Bstrs.Chars(ok.Rows[0].Current[11].Pointer->Pointer)));
        }
    }
}
