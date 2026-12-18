using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;
using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 149 Track 2 (<c>R-ADO-1</c>, <c>ADO-PERSIST</c>, <c>EXT-READ</c>, <c>W-09</c>):
/// <list type="bullet">
/// <item>Exact <c>adPersistXML</c> file output byte-length and SHA-256 parity against retained ACE 16 records:
/// <c>r-q79-ready-gate/ado-open-persisted-no-adcmdfile</c> (<c>d6a0684fb6.a1</c> <c>out.xml</c> 2001 B),
/// <c>r-fix-wire-ado/persist-save-two-parameter</c> (<c>c7a3307497.a1</c> <c>new-xml.dat</c> 1430 B),
/// <c>r-q68-ready-gate/ado-events-async-and-persist-accdb</c> (<c>6b6ddc9645.a1</c> <c>q68-xml.xml</c> updatable wrap),
/// and <c>r-ado-1b/persist-stream-roundtrip</c> (<c>1b1422d4ce.a1</c> Stream 2922 B UTF-16LE).</item>
/// <item>ADO server-keyset <c>AddNew</c>/<c>Edit</c> <c>VT_DATE</c> puts on <c>DATETIME2</c> (<c>0x14</c>,
/// <c>adDBTimeStamp=135</c>), exact 42-byte raw <c>DBTIMESTAMP</c> row bytes, and ADO server readback
/// (<c>0x80040E21</c> on ASCII vs sticky <c>0x80040E39</c> / ACE 3049 on non-ASCII) matching
/// <c>evidence/r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb</c> (<c>312634245f.a2</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave149AdoDateTime2AndPersistXmlTests : IDisposable
{
    private const string Ado1bMainFixture = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7"; // r-ado-1b-main.accdb
    private const string AccdbEmptyFixture = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8"; // r-cat-1-accdb-empty.accdb

    private const string ExpectedR79OutXmlSha256 = "ed971d0dab57aa829d855c4dabe1a49aefc4956bcc2ea96554c4adf687bc3dd3";
    private const string ExpectedTwoParamXmlSha256 = "aaaab82b18dcd4e5009e741a15379e22728e51d6b1e2c9c95d08ef0377b975d4";

    private const int DbFailOnError = 128;
    private const int AdUseServer = 2;
    private const int AdUseClient = 3;
    private const int AdOpenKeyset = 1;
    private const int AdOpenStatic = 3;
    private const int AdLockReadOnly = 1;
    private const int AdLockOptimistic = 3;
    private const int AdLockBatchOptimistic = 4;
    private const int AdCmdText = 1;
    private const int AdPersistXml = 1;

    private readonly string _tempDir;
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = [];
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];

    public Wave149AdoDateTime2AndPersistXmlTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w149-t2-{Guid.NewGuid():N}");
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
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void PersistXml_FileAndStream_MatchExactAceByteLengthAndSha256()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dbPath = CopyFixture(store, Ado1bMainFixture, "r-ado-1b-main.accdb");

        ConnectionObject cn = OpenAdoConnection(dbPath, mode: 1);

        // 1. r-q79-ready-gate/ado-open-persisted-no-adcmdfile (d6a0684fb6.a1): out.xml = exact 2001 B & SHA-256.
        string outXmlPath = Path.Combine(_tempDir, "out.xml");
        AdoRecordsetObject rs = CreateRecordset();
        OkVoid(Put(rs, "CursorLocation", AdUseClient));
        OkVoid(Method(rs, "Open", "SELECT ID, L, S, C, Dt, Y FROM T ORDER BY ID", cn, AdOpenStatic, AdLockReadOnly, AdCmdText));
        OkVoid(Method(rs, "Save", outXmlPath, AdPersistXml));
        OkVoid(Method(rs, "Close"));

        byte[] outXmlBytes = File.ReadAllBytes(outXmlPath);
        Assert.Equal(2001, outXmlBytes.Length);
        Assert.Equal(ExpectedR79OutXmlSha256, Convert.ToHexStringLower(SHA256.HashData(outXmlBytes)));

        // Reopen with 1-arg rs.Open(path) without ActiveConnection or adCmdFile=256 and verify row count.
        AdoRecordsetObject rsReopen = CreateRecordset();
        OkVoid(Method(rsReopen, "Open", outXmlPath));
        Assert.Equal(1, Int32Val(Get(rsReopen, "State")));
        Assert.Equal(7, Int32Val(Get(rsReopen, "RecordCount")));
        OkVoid(Method(rsReopen, "Close"));

        // 2. r-fix-wire-ado/persist-save-two-parameter (c7a3307497.a1): new-xml.dat = exact 1430 B & SHA-256,
        // while r-ado-1b/persist-stream-roundtrip (1b1422d4ce.a1) Stream save remains exact 2922 B UTF-16LE (1460 chars).
        string newXmlPath = Path.Combine(_tempDir, "new-xml.dat");
        AdoRecordsetObject rs2 = CreateRecordset();
        OkVoid(Put(rs2, "CursorLocation", AdUseClient));
        OkVoid(Method(rs2, "Open", "SELECT ID, Code, L, S FROM T ORDER BY ID", cn, AdOpenStatic, AdLockReadOnly, AdCmdText));
        OkVoid(Method(rs2, "Save", newXmlPath, AdPersistXml));

        byte[] newXmlBytes = File.ReadAllBytes(newXmlPath);
        Assert.Equal(1430, newXmlBytes.Length);
        Assert.Equal(ExpectedTwoParamXmlSha256, Convert.ToHexStringLower(SHA256.HashData(newXmlBytes)));

        StreamObject sx = CreateStream();
        OkVoid(Method(rs2, "Save", sx, AdPersistXml));
        Assert.Equal(2922, Int32Val(Get(sx, "Size")));
        OkVoid(Put(sx, "Position", 0));
        string streamXml = Str(Method(sx, "ReadText", -1));
        Assert.Equal(1460, streamXml.Length);
        Assert.Contains("rs:maydefer='true'\r\n\t\t\t rs:writeunknown='true'", streamXml);
        OkVoid(Method(sx, "Close"));
        OkVoid(Method(rs2, "Close"));

        // 3. Updatable client batch cursor file XML wrapping (same > 128-byte rule recorded in
        // r-q68-ready-gate/ado-events-async-and-persist-accdb 6b6ddc9645.a1 q68-xml.xml):
        // <s:AttributeType> wraps once line length exceeds 128 bytes (for nullable T.Code right
        // before rs:basecolumn, and for non-nullable T.ID right before rs:keycolumn) while keeping <s:datatype> unwrapped.
        string updatableXmlPath = Path.Combine(_tempDir, "updatable.xml");
        AdoRecordsetObject rs3 = CreateRecordset();
        OkVoid(Put(rs3, "CursorLocation", AdUseClient));
        OkVoid(Method(rs3, "Open", "SELECT ID, Code, L, S FROM T ORDER BY ID", cn, AdOpenStatic, AdLockBatchOptimistic, AdCmdText));
        OkVoid(Method(rs3, "Save", updatableXmlPath, AdPersistXml));
        OkVoid(Method(rs3, "Close"));

        string updatableXml = Encoding.UTF8.GetString(File.ReadAllBytes(updatableXmlPath));
        Assert.Contains("rs:basetable='T' rs:basecolumn='ID'\r\n\t\t\t rs:keycolumn='true'>", updatableXml);
        Assert.Contains("rs:basetable='T'\r\n\t\t\t rs:basecolumn='Code'>", updatableXml);
        Assert.Contains("<s:datatype dt:type='int' dt:maxLength='4' rs:precision='10' rs:fixedlength='true'/>", updatableXml);

        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void AdoDateTime2_AddNewEditVtDate_StoresExactDbTimestampAndFails0x80040E39OnReadback()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dbPath = CopyFixture(store, AccdbEmptyFixture, "dt2-ado-addnew-edit.accdb");

        // Seed table via DAO SQL matching r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb (312634245f.a2 steps 7-11).
        DBEngineObject eng = CreateDbEngine();
        DaoDatabaseObject db0 = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, false));
        OkVoid(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, D DATETIME2)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO T VALUES (1, '1899-12-30 00:00:00.0000000')", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO T VALUES (2, '2026-03-05 13:45:01.1234567')", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO T VALUES (3, Null)", DbFailOnError));
        OkVoid(Method(db0, "Close"));

        // Edit & AddNew via ADO server keyset optimistic Recordset (2, 1, 3, 1).
        ConnectionObject cn = OpenAdoConnection(dbPath);
        AdoRecordsetObject rs = CreateRecordset();
        OkVoid(Put(rs, "CursorLocation", AdUseServer));
        OkVoid(Method(rs, "Open", "SELECT ID, D FROM T ORDER BY ID", cn, AdOpenKeyset, AdLockOptimistic, AdCmdText));
        AdoFieldsObject fl = As<AdoFieldsObject>(Get(rs, "Fields"));
        AdoFieldObject fid = As<AdoFieldObject>(Get(fl, "Item", "ID"));
        AdoFieldObject fd = As<AdoFieldObject>(Get(fl, "Item", "D"));

        Assert.Equal(135, Int32Val(Get(fd, "Type")));
        Assert.Equal(42, Int32Val(Get(fd, "DefinedSize")));

        // Row 1: fractional BSTR put fails Provider 0x80020005 "Type mismatch.", Update() succeeds leaving Row 1 intact.
        Failure fBad1 = Fail(Put(fd, "Value", "2026-03-05 13:45:01.7654321"));
        Assert.Equal(unchecked((int)0x80020005), fBad1.Scode);
        Assert.Equal("Provider", fBad1.Source);
        OkVoid(Method(rs, "Update"));
        Assert.Equal(1, ConnectionErrorCount(cn));
        ClearConnectionErrors(cn);

        // Row 2: Null put + Update() succeeds.
        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Put(fd, "Value", null));
        OkVoid(Method(rs, "Update"));
        Assert.Equal(0, ConnectionErrorCount(cn));

        // Row 3 (step 58): VT_DATE 46086.57292824074 (2026-03-05 13:45:01) + Update() succeeds with 0 Connection.Errors.
        OkVoid(Method(rs, "MoveNext"));
        OkVoid(Put(fd, "Value", new OleDateArg(BitConverter.Int64BitsToDouble(0x40e680d2556d9b1eL))));
        OkVoid(Method(rs, "Update"));
        Assert.Equal(0, ConnectionErrorCount(cn));

        // AddNew IDs 10..12 with fractional BSTRs -> 0x80020005, Update() succeeds storing D = Null.
        foreach ((int id, string text) in new[] { (10, "0001-01-01 00:00:00.0000000"), (11, "2026-03-05 13:45:01.1234567"), (12, "9999-12-31 23:59:59.9999999") })
        {
            OkVoid(Method(rs, "AddNew"));
            OkVoid(Put(fid, "Value", id));
            Assert.Equal(unchecked((int)0x80020005), Fail(Put(fd, "Value", text)).Scode);
            OkVoid(Method(rs, "Update"));
            Assert.Equal(1, ConnectionErrorCount(cn));
            ClearConnectionErrors(cn);
        }

        // AddNew ID=13 (step 98): VT_DATE 0.0 (1899-12-30 00:00:00) + Update() succeeds with 0 Connection.Errors.
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fid, "Value", 13));
        OkVoid(Put(fd, "Value", new OleDateArg(0.0)));
        OkVoid(Method(rs, "Update"));
        Assert.Equal(0, ConnectionErrorCount(cn));

        // AddNew ID=14: Null + Update() succeeds.
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fid, "Value", 14));
        OkVoid(Put(fd, "Value", null));
        OkVoid(Method(rs, "Update"));

        // AddNew ID=21: OLE-parseable BSTR "0000-01-01 00:00:00" accepted in-buffer and cancelled.
        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fid, "Value", 21));
        OkVoid(Put(fd, "Value", "0000-01-01 00:00:00"));
        OkVoid(Method(rs, "CancelUpdate"));

        OkVoid(Method(rs, "Close"));
        OkVoid(Method(cn, "Close"));

        // Inspect stored ISAM row bytes directly against 312634245f.a2 p46 (ID=3) and p47 (ID=13).
        using (SessionFile file = SessionFile.OpenReader(dbPath, out _)!)
        {
            byte[] header = new byte[4096];
            Assert.Equal(TransferStatus.Complete, file.ReadAt(0, header).Status);
            Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(header, out FileProfile? profile));
            FormatDescriptor format = profile!.Descriptor;
            ulong pageCount = file.GetExtent() / (ulong)format.PageSize;
            PageCache cache = file.CreateCache(format.PageSize, 256);
            CatalogSnapshot catalog = CatalogBootstrap.Open(cache, format, pageCount, out _, readProperties: true)!;
            CatalogEntry entry = catalog.LocalTables(format).First(e => string.Equals(e.Name, "T", StringComparison.OrdinalIgnoreCase));
            TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, p =>
            {
                using PagePin? pin = cache.Pin(p).Pin;
                return pin is null ? null : (ReadOnlyMemory<byte>?)pin.Bytes.ToArray();
            }, format, 64, out _)!;
            TableDefinition table = TableDefDecoder.Decode(view, (uint)entry.Id, format, out _)!;
            ColumnDescriptor colId = table.Columns.First(c => c.Name == "ID");
            ColumnDescriptor colD = table.Columns.First(c => c.Name == "D");

            using TableCursor cursor = TableCursor.Open(new PageSource(cache), format, table, pageCount, (ulong)entry.Id, out _)!;
            var stored = new Dictionary<int, NativeValue>();
            while (!cursor.Eof)
            {
                int idVal = (int)cursor.Read(colId).Value.Integer;
                stored[idVal] = cursor.Read(colD).Value;
                cursor.MoveNext();
            }

            Assert.Equal(8, stored.Count);
            Assert.Equal(NativeKind.ExtendedDateTime, stored[1].Kind);
            Assert.True(ExtendedDateTimeCodec.TryDecode(stored[1].Bytes!, out ExtendedDateTimeValue d1));
            Assert.Equal("12/30/1899 00:00:00.0000000", d1.FormatDao());

            Assert.Equal(NativeKind.Null, stored[2].Kind);

            byte[] expectedRow3 = new byte[42];
            new byte[] { 0xEA, 0x07, 0x03, 0x00, 0x05, 0x00, 0x0D, 0x00, 0x2D, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00 }.CopyTo(expectedRow3, 0);
            Assert.Equal(NativeKind.ExtendedDateTime, stored[3].Kind);
            Assert.Equal(expectedRow3, stored[3].Bytes);

            Assert.Equal(NativeKind.Null, stored[10].Kind);
            Assert.Equal(NativeKind.Null, stored[11].Kind);
            Assert.Equal(NativeKind.Null, stored[12].Kind);

            byte[] expectedRow13 = new byte[42];
            new byte[] { 0x6B, 0x07, 0x0C, 0x00, 0x1E, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }.CopyTo(expectedRow13, 0);
            Assert.Equal(NativeKind.ExtendedDateTime, stored[13].Kind);
            Assert.Equal(expectedRow13, stored[13].Bytes);

            Assert.Equal(NativeKind.Null, stored[14].Kind);
        }

        // Reopen via ADO cnr.Execute("SELECT ID, D FROM T ORDER BY ID") (steps 199-210):
        // Row 1 (ASCII) -> 0x80040E21, Row 2 (Null) -> VT_NULL, Row 3 (raw DBTIMESTAMP) -> 0x80040E39 (ACE 3049),
        // Rows 10..14 (even Null rows 10/11/12/14) -> sticky 0x80040E39.
        ConnectionObject cnr = OpenAdoConnection(dbPath, mode: 1);
        AdoRecordsetObject ars = As<AdoRecordsetObject>(Method(cnr, "Execute", "SELECT ID, D FROM T ORDER BY ID"));
        int[] expectedIds = [1, 2, 3, 10, 11, 12, 13, 14];
        for (int idx = 0; idx < expectedIds.Length; idx++)
        {
            Assert.False(BoolVal(Get(ars, "EOF")));
            AdoFieldsObject rfs = As<AdoFieldsObject>(Get(ars, "Fields"));
            AdoFieldObject fId = As<AdoFieldObject>(Get(rfs, "Item", 0));
            AdoFieldObject fD = As<AdoFieldObject>(Get(rfs, "Item", 1));
            Assert.Equal(expectedIds[idx], Int32Val(Get(fId, "Value")));

            if (idx == 0)
            {
                Assert.Equal(42, Int32Val(Get(fD, "ActualSize")));
                Failure f = Fail(Get(fD, "Value"));
                Assert.Equal(unchecked((int)0x80040E21), f.Scode);
                Assert.Equal(5000000, f.HelpContext);
                Assert.Equal(AdoObject.IidRowset, f.ErrorInfoIid);
            }
            else if (idx == 1)
            {
                Assert.Equal(0, Int32Val(Get(fD, "ActualSize")));
                CallResult dRead = Get(fD, "Value");
                Assert.Null(dRead.Failure);
                NativeVariant v = dRead.HasScalar ? dRead.Scalar : *dRead.Value!.Pointer;
                Assert.Equal(VarType.Null, v.Type);
                dRead.ReleaseUntaken();
                dRead.Value?.Dispose();
            }
            else
            {
                if (idx == 2)
                {
                    // evidence/r-q87-ready-gate/dao-readback-corrupt-dt2-and-indexed-ado-dt2-accdb (1f7121b281.a1 #103):
                    // Forward-only Field.ActualSize on an unpoisoned non-ASCII 42-byte DATETIME2 cell returns 42.
                    Assert.Equal(42, Int32Val(Get(fD, "ActualSize")));
                }
                else
                {
                    // Field.ActualSize on a poisoned DATETIME2 column after a prior 0x80040E39 stays refused honestly.
                    Failure fSize = Fail(Get(fD, "ActualSize"));
                    Assert.Equal(FailureKind.NotModelled, fSize.Kind);
                    Assert.StartsWith("NotModelled.AdoCorruptDateTime2ActualSize", fSize.Description, StringComparison.Ordinal);
                }

                Failure f = Fail(Get(fD, "Value"));
                Assert.Equal(unchecked((int)0x80040E39), f.Scode);
                Assert.Equal(5003049, f.HelpContext);
                Assert.Equal(AdoObject.IidRowset, f.ErrorInfoIid);
                Assert.Equal("Cannot open database ''. It may not be a database that your application recognizes, or the file may be corrupt.", f.Description);
            }
            OkVoid(Method(ars, "MoveNext"));
        }
        Assert.True(BoolVal(Get(ars, "EOF")));
        OkVoid(Method(ars, "Close"));

        // Unrecorded KeysetRowSource readback of a non-ASCII DATETIME2 row refuses by name (Gate 4 Major #1).
        AdoRecordsetObject krs = CreateRecordset();
        OkVoid(Put(krs, "CursorLocation", AdUseServer));
        OkVoid(Method(krs, "Open", "SELECT ID, D FROM T WHERE ID = 3", cnr, AdOpenKeyset, AdLockReadOnly, AdCmdText));
        AdoFieldsObject kfs = As<AdoFieldsObject>(Get(krs, "Fields"));
        AdoFieldObject kfD = As<AdoFieldObject>(Get(kfs, "Item", "D"));
        Failure fKeyset = Fail(Get(kfD, "Value"));
        Assert.Equal(FailureKind.NotModelled, fKeyset.Kind);
        Assert.StartsWith("NotModelled.AdoCorruptDateTime2Read", fKeyset.Description, StringComparison.Ordinal);
        OkVoid(Method(krs, "Close"));
        OkVoid(Method(cnr, "Close"));
    }

    [Fact]
    public void AdoDateTime2_IndexedColumnVtDatePut_RefusedByName()
    {
        ArtifactStore store = ArtifactStore.ForRepository(DeclarationGenerationTests.Root());
        string dbPath = CopyFixture(store, AccdbEmptyFixture, "dt2-indexed-refusal.accdb");

        DBEngineObject eng = CreateDbEngine();
        DaoDatabaseObject db0 = As<DaoDatabaseObject>(Method(eng, "OpenDatabase", dbPath, false, false));
        OkVoid(Method(db0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, D DATETIME2)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "CREATE INDEX IX_D ON T (D)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO T VALUES (1, Null)", DbFailOnError));
        OkVoid(Method(db0, "Close"));

        ConnectionObject cn = OpenAdoConnection(dbPath);
        AdoRecordsetObject rs = CreateRecordset();
        OkVoid(Put(rs, "CursorLocation", AdUseServer));
        OkVoid(Method(rs, "Open", "SELECT ID, D FROM T ORDER BY ID", cn, AdOpenKeyset, AdLockOptimistic, AdCmdText));
        AdoFieldsObject fl = As<AdoFieldsObject>(Get(rs, "Fields"));
        AdoFieldObject fd = As<AdoFieldObject>(Get(fl, "Item", "D"));

        Failure refused = Fail(Put(fd, "Value", new OleDateArg(0.0)));
        Assert.Equal(HResults.E_NOTIMPL, refused.Scode);
        Assert.StartsWith("NotModelled.AdoIndexedDateTime2Put", refused.Description, StringComparison.Ordinal);

        OkVoid(Method(rs, "Close"));
        OkVoid(Method(cn, "Close"));
    }

    private readonly record struct OleDateArg(double Value);

    private string CopyFixture(ArtifactStore store, string sha256, string name)
    {
        string dst = Path.Combine(_tempDir, name);
        File.WriteAllBytes(dst, store.ReadAll(sha256));
        return dst;
    }

    private DBEngineObject CreateDbEngine()
    {
        nint raw = 0;
        Assert.Equal(0, DBEngineObject.Create(new HostBinding(0xDA0_1490, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(raw);
        _ptrs[obj] = raw;
        return obj;
    }

    private ConnectionObject OpenAdoConnection(string dbPath, int? mode = null)
    {
        nint raw = 0;
        Assert.Equal(0, ConnectionObject.Create(new HostBinding(0xAD0_1490, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        ConnectionObject cn = ComObject.Recover<ConnectionObject>(raw);
        _ptrs[cn] = raw;
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", dbPath));
        if (mode is { } m)
        {
            OkVoid(Put(cn, "Mode", m));
        }
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoRecordsetObject CreateRecordset()
    {
        nint raw = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(new HostBinding(0xAD0_1491, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(raw);
        _ptrs[rs] = raw;
        return rs;
    }

    private StreamObject CreateStream()
    {
        nint raw = 0;
        Assert.Equal(0, StreamObject.Create(new HostBinding(0xAD0_1492, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        StreamObject s = ComObject.Recover<StreamObject>(raw);
        _ptrs[s] = raw;
        return s;
    }

    private int ConnectionErrorCount(ConnectionObject cn)
    {
        AdoErrorsObject errs = As<AdoErrorsObject>(Get(cn, "Errors"));
        return Int32Val(Get(errs, "Count"));
    }

    private void ClearConnectionErrors(ConnectionObject cn)
    {
        AdoErrorsObject errs = As<AdoErrorsObject>(Get(cn, "Errors"));
        OkVoid(Method(errs, "Clear"));
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Null;
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? unchecked((ushort)(-1)) : 0;
                break;
            case OleDateArg d:
                v->Vt = (ushort)VarType.Date;
                v->Double = d.Value;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = _ptrs[obj];
                break;
            default:
                throw new InvalidOperationException($"Unsupported test arg {value.GetType().Name}");
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Method(DispatchObject target, string name, params object?[] args)
    {
        MemberDecl member = target.Declaration.Member(name, InvokeKind.Method);
        nint[] padded = new nint[Math.Max(args.Length, member.Parameters.Count)];
        for (int i = 0; i < args.Length; i++)
        {
            padded[i] = Arg(args[i]);
        }
        return target.Run(member, padded);
    }

    private CallResult Get(DispatchObject target, string name, params object?[] args) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string name, object? value) =>
        target.Run(target.Declaration.Member(name, InvokeKind.PropertyPut), [Arg(value)]);

    private static void OkVoid(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        r.ReleaseUntaken();
        r.Value?.Dispose();
    }

    private static Failure Fail(CallResult r)
    {
        Assert.NotNull(r.Failure);
        return r.Failure!;
    }

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        Assert.NotEqual(0, ptr);
        if (!r.OwnsScalar)
        {
            Marshal.AddRef(ptr);
            r.Value!.Dispose();
        }
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static string Str(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        nint bstr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = bstr == 0 ? "" : new(Bstrs.Chars(bstr));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return s;
    }

    private static int Int32Val(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.I4, v.Type);
        int val = unchecked((int)v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }

    private static bool BoolVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Bool, v.Type);
        bool val = unchecked((short)v.Int64) != 0;
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }
}
