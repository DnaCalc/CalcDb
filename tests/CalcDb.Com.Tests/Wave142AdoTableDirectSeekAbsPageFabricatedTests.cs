using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

using AdoFieldObject = CalcDb.Com.Ado.AdoFieldObject;
using AdoFieldsObject = CalcDb.Com.Ado.AdoFieldsObject;
using AdoPropertiesObject = CalcDb.Com.Ado.PropertiesObject;
using AdoPropertyObject = CalcDb.Com.Ado.PropertyObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoDatabaseObject = CalcDb.Com.Dao.DatabaseObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 142 Track 2 (<c>R-ADO-1</c>, <c>W-09/native-read-query</c>, <c>W-09/edit-client-batch</c>;
/// <c>BUG-SMP-053</c>, <c>BUG-SMP-057</c>, <c>BUG-HRV-078</c>):
/// replays every call of
/// <c>evidence/r-q85-ready-gate/ado-tabledirect-index-seek-and-absolutepage-accdb/r-q85-ready-gate.ado-tabledirect-index-seek-and-absolutepage-accdb.c092001e29.a1.json</c>
/// (ACCDB server-side <c>adCmdTableDirect</c> <c>Index</c>/<c>Seek</c> and client-side <c>AbsolutePage</c>) and
/// <c>evidence/r-q85-ready-gate/ado-fabricated-connectionless-recordset-accdb/r-q85-ready-gate.ado-fabricated-connectionless-recordset-accdb.bc82cbdce7.a1.json</c>
/// (connectionless fabricated Recordset <c>Fields.Append</c>, pre-open <c>Fields.Count</c>, 0-arg <c>Open()</c>,
/// field metadata, <c>AddNew</c>/<c>Update</c> with <c>Null</c> and <c>Currency</c>, <c>Filter</c>, and <c>Sort DESC</c>),
/// plus honest negative-boundary assertions for unrecorded neighbours.
/// </summary>
public sealed unsafe class Wave142AdoTableDirectSeekAbsPageFabricatedTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private const int AdUseServer = 2;
    private const int AdUseClient = 3;
    private const int AdOpenForwardOnly = 0;
    private const int AdOpenKeyset = 1;
    private const int AdOpenStatic = 3;
    private const int AdLockReadOnly = 1;
    private const int AdLockOptimistic = 3;
    private const int AdLockBatchOptimistic = 4;
    private const int AdCmdText = 1;
    private const int AdCmdTable = 2;
    private const int AdCmdTableDirect = 512;

    private const int AdBookmark = 8192;
    private const int AdSeek = 4194304;
    private const int AdSeekFirstEQ = 1;
    private const int AdSeekLastEQ = 2;
    private const int AdSeekAfterEQ = 4;
    private const int AdSeekAfter = 8;
    private const int AdSeekBeforeEQ = 16;
    private const int AdSeekBefore = 32;

    private const int AdInteger = 3;
    private const int AdDouble = 5;
    private const int AdCurrency = 6;
    private const int AdVarWChar = 202;
    private const int AdFldIsNullable = 32;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w142-ado-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_1420, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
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
            NativeMemory.Free((void*)cell);
        }
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Replay_c092001e29_tabledirect_index_seek_and_client_absolutepage_matches_ace16()
    {
        string dbPath = Path.Combine(_dir, "q85-ado-tabledirect-paging.accdb");

        // Setup (seq 4-11): CREATE TABLE Catalog, UNIQUE INDEX ix_code, 4 rows.
        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject db0 = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", dbPath, DbLangGeneral, DbVersion120));
        OkVoid(Method(db0, "Execute", "CREATE TABLE Catalog (Sku LONG CONSTRAINT pk_cat PRIMARY KEY, Code TEXT(10), Price CURRENCY)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "CREATE UNIQUE INDEX ix_code ON Catalog (Code)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO Catalog (Sku, Code, Price) VALUES (10, 'B', 1.50)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO Catalog (Sku, Code, Price) VALUES (20, 'A', 2.50)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO Catalog (Sku, Code, Price) VALUES (30, 'D', 3.50)", DbFailOnError));
        OkVoid(Method(db0, "Execute", "INSERT INTO Catalog (Sku, Code, Price) VALUES (40, 'C', 4.50)", DbFailOnError));
        OkVoid(Method(db0, "Close"));

        // Open ADO connection (seq 18-25).
        ConnectionObject cn = OpenAceConnection(dbPath);

        // (a) Server TableDirect Index & Seek (seq 26-126).
        AdoRecordsetObject rs1 = CreateRecordset();
        OkVoid(Put(rs1, "CursorLocation", AdUseServer));
        OkVoid(Method(rs1, "Open", "Catalog", cn, AdOpenKeyset, AdLockOptimistic, AdCmdTableDirect));
        Assert.Equal(AdUseServer, Int32Val(Get(rs1, "CursorLocation")));
        Assert.Equal(AdOpenKeyset, Int32Val(Get(rs1, "CursorType")));
        Assert.Equal(AdLockOptimistic, Int32Val(Get(rs1, "LockType")));
        Assert.True(BoolVal(Method(rs1, "Supports", AdBookmark)));
        Assert.True(BoolVal(Method(rs1, "Supports", AdSeek)));

        // Seq 34: unset Index returns a null BSTR pointer (vt=8, byteLength=0).
        CallResult unsetIndex = Get(rs1, "Index");
        Assert.Null(unsetIndex.Failure);
        Assert.Equal(0, unsetIndex.HasScalar ? unsetIndex.Scalar.Pointer : unsetIndex.Value!.Pointer->Pointer);
        unsetIndex.ReleaseUntaken();
        unsetIndex.Value?.Dispose();

        // Seq 35-36: Index = "ix_code" switches order and reads back "ix_code".
        OkVoid(Put(rs1, "Index", "ix_code"));
        Assert.Equal("ix_code", Str(Get(rs1, "Index")));

        // Seq 37-93: iterate in ix_code order (A..D).
        var walked = new List<(int Sku, string Code, decimal Price)>();
        while (!BoolVal(Get(rs1, "EOF")))
        {
            AdoFieldsObject fs = As<AdoFieldsObject>(Get(rs1, "Fields"));
            Assert.Equal(3, Int32Val(Get(fs, "Count")));
            AdoFieldObject f0 = As<AdoFieldObject>(Get(fs, "Item", 0));
            AdoFieldObject f1 = As<AdoFieldObject>(Get(fs, "Item", 1));
            AdoFieldObject f2 = As<AdoFieldObject>(Get(fs, "Item", 2));
            walked.Add((Int32Val(Get(f0, "Value")), Str(Get(f1, "Value")), CurrencyVal(Get(f2, "Value"))));
            OkVoid(Method(rs1, "MoveNext"));
        }
        Assert.Equal(
            [
                (20, "A", 2.50m),
                (10, "B", 1.50m),
                (40, "C", 4.50m),
                (30, "D", 3.50m),
            ],
            walked);

        AdoFieldsObject fs1 = As<AdoFieldsObject>(Get(rs1, "Fields"));
        AdoFieldObject fSku = As<AdoFieldObject>(Get(fs1, "Item", "Sku"));
        AdoFieldObject fCode = As<AdoFieldObject>(Get(fs1, "Item", "Code"));
        AdoFieldObject fPrice = As<AdoFieldObject>(Get(fs1, "Item", "Price"));

        // Seq 98-103: Seek("C", adSeekFirstEQ=1) -> hit (40, "C", 4.5).
        OkVoid(Method(rs1, "Seek", "C", AdSeekFirstEQ));
        Assert.False(BoolVal(Get(rs1, "BOF")));
        Assert.False(BoolVal(Get(rs1, "EOF")));
        Assert.Equal(40, Int32Val(Get(fSku, "Value")));
        Assert.Equal("C", Str(Get(fCode, "Value")));
        Assert.Equal(4.50m, CurrencyVal(Get(fPrice, "Value")));

        // Seq 104-106: Seek("Z", adSeekFirstEQ=1) -> miss, BOF=0, EOF=-1.
        OkVoid(Method(rs1, "Seek", "Z", AdSeekFirstEQ));
        Assert.False(BoolVal(Get(rs1, "BOF")));
        Assert.True(BoolVal(Get(rs1, "EOF")));

        // Seq 107-111: Seek("B", adSeekAfterEQ=4) -> (10, "B").
        OkVoid(Method(rs1, "Seek", "B", AdSeekAfterEQ));
        Assert.False(BoolVal(Get(rs1, "BOF")));
        Assert.False(BoolVal(Get(rs1, "EOF")));
        Assert.Equal(10, Int32Val(Get(fSku, "Value")));
        Assert.Equal("B", Str(Get(fCode, "Value")));

        // Seq 112-116: Seek("B", adSeekAfter=8) -> (40, "C").
        OkVoid(Method(rs1, "Seek", "B", AdSeekAfter));
        Assert.False(BoolVal(Get(rs1, "BOF")));
        Assert.False(BoolVal(Get(rs1, "EOF")));
        Assert.Equal(40, Int32Val(Get(fSku, "Value")));
        Assert.Equal("C", Str(Get(fCode, "Value")));

        // Seq 117-121: Seek("B", adSeekBeforeEQ=16) -> (10, "B").
        OkVoid(Method(rs1, "Seek", "B", AdSeekBeforeEQ));
        Assert.False(BoolVal(Get(rs1, "BOF")));
        Assert.False(BoolVal(Get(rs1, "EOF")));
        Assert.Equal(10, Int32Val(Get(fSku, "Value")));
        Assert.Equal("B", Str(Get(fCode, "Value")));

        OkVoid(Method(rs1, "Close"));

        // (b) Client Static AbsolutePage (seq 128-156).
        AdoRecordsetObject rs2 = CreateRecordset();
        OkVoid(Put(rs2, "CursorLocation", AdUseClient));
        OkVoid(Method(rs2, "Open", "SELECT Sku, Code, Price FROM [Catalog] ORDER BY Sku", cn, AdOpenStatic, AdLockOptimistic, AdCmdText));
        OkVoid(Put(rs2, "PageSize", 2));
        Assert.Equal(2, Int32Val(Get(rs2, "PageSize")));
        Assert.Equal(2, Int32Val(Get(rs2, "PageCount")));
        Assert.Equal(4, Int32Val(Get(rs2, "RecordCount")));

        AdoFieldsObject fs2 = As<AdoFieldsObject>(Get(rs2, "Fields"));
        AdoFieldObject pSku = As<AdoFieldObject>(Get(fs2, "Item", "Sku"));
        AdoFieldObject pCode = As<AdoFieldObject>(Get(fs2, "Item", "Code"));

        // Seq 138-142: AbsolutePage = 1 -> pos 1, (10, "B").
        OkVoid(Put(rs2, "AbsolutePage", 1));
        Assert.Equal(1, Int32Val(Get(rs2, "AbsolutePage")));
        Assert.Equal(1, Int32Val(Get(rs2, "AbsolutePosition")));
        Assert.Equal(10, Int32Val(Get(pSku, "Value")));
        Assert.Equal("B", Str(Get(pCode, "Value")));

        // Seq 143-147: AbsolutePage = 2 -> pos 3, (30, "D").
        OkVoid(Put(rs2, "AbsolutePage", 2));
        Assert.Equal(2, Int32Val(Get(rs2, "AbsolutePage")));
        Assert.Equal(3, Int32Val(Get(rs2, "AbsolutePosition")));
        Assert.Equal(30, Int32Val(Get(pSku, "Value")));
        Assert.Equal("D", Str(Get(pCode, "Value")));

        // Seq 148: AbsolutePage = 0 -> 0x800A0BB9 (ADODB.Recordset, 1240641).
        Failure fZero = Fail(Put(rs2, "AbsolutePage", 0));
        Assert.Equal(unchecked((int)0x800A0BB9), fZero.Scode);
        Assert.Equal("ADODB.Recordset", fZero.Source);
        Assert.Equal("Arguments are of the wrong type, are out of acceptable range, or are in conflict with one another.", fZero.Description);
        Assert.Equal(1240641, fZero.HelpContext);

        // Seq 149: AbsolutePage = 3 (> PageCount=2) -> S_OK, positions at EOF (-3).
        OkVoid(Put(rs2, "AbsolutePage", 3));

        // Seq 150: AbsolutePage = -5 -> 0x800A0BB9, leaves cursor at EOF (-3).
        Failure fNeg = Fail(Put(rs2, "AbsolutePage", -5));
        Assert.Equal(unchecked((int)0x800A0BB9), fNeg.Scode);
        Assert.Equal("ADODB.Recordset", fNeg.Source);
        Assert.Equal(1240641, fNeg.HelpContext);

        // Seq 151-152: AbsolutePage = -3 (adPosEOF), AbsolutePosition = -3 (adPosEOF), EOF = True.
        Assert.Equal(-3, Int32Val(Get(rs2, "AbsolutePage")));
        Assert.Equal(-3, Int32Val(Get(rs2, "AbsolutePosition")));
        Assert.True(BoolVal(Get(rs2, "EOF")));

        OkVoid(Method(rs2, "Close"));
        OkVoid(Method(cn, "Close"));
    }

    [Fact]
    public void Replay_bc82cbdce7_fabricated_connectionless_recordset_matches_ace16()
    {
        AdoRecordsetObject rs = CreateRecordset();
        AdoFieldsObject flds = As<AdoFieldsObject>(Get(rs, "Fields"));

        // Seq 6-9: Append ID(3), Name(202, 40, 32), Amt(6, 0, 32), read pre-open Count = 3.
        OkVoid(Method(flds, "Append", "ID", AdInteger));
        OkVoid(Method(flds, "Append", "Name", AdVarWChar, 40, AdFldIsNullable));
        OkVoid(Method(flds, "Append", "Amt", AdCurrency, 0, AdFldIsNullable));
        Assert.Equal(3, Int32Val(Get(flds, "Count")));

        // Seq 11-18: 0-arg Open() defaults to client Static BatchOptimistic, empty (BOF=True, EOF=True).
        OkVoid(Method(rs, "Open"));
        Assert.Equal(1, Int32Val(Get(rs, "State")));
        Assert.Equal(AdUseClient, Int32Val(Get(rs, "CursorLocation")));
        Assert.Equal(AdOpenStatic, Int32Val(Get(rs, "CursorType")));
        Assert.Equal(AdLockBatchOptimistic, Int32Val(Get(rs, "LockType")));
        Assert.Equal(0, Int32Val(Get(rs, "RecordCount")));
        Assert.True(BoolVal(Get(rs, "BOF")));
        Assert.True(BoolVal(Get(rs, "EOF")));

        // Seq 19-38: open field metadata matches ACE 16 exactly.
        AdoFieldsObject fldsOpen = As<AdoFieldsObject>(Get(rs, "Fields"));
        Assert.Equal(3, Int32Val(Get(fldsOpen, "Count")));

        AdoFieldObject f0 = As<AdoFieldObject>(Get(fldsOpen, "Item", 0));
        Assert.Equal("ID", Str(Get(f0, "Name")));
        Assert.Equal(AdInteger, Int32Val(Get(f0, "Type")));
        Assert.Equal(4, Int32Val(Get(f0, "DefinedSize")));
        Assert.Equal(20, Int32Val(Get(f0, "Attributes")));

        AdoFieldObject f1 = As<AdoFieldObject>(Get(fldsOpen, "Item", 1));
        Assert.Equal("Name", Str(Get(f1, "Name")));
        Assert.Equal(AdVarWChar, Int32Val(Get(f1, "Type")));
        Assert.Equal(40, Int32Val(Get(f1, "DefinedSize")));
        Assert.Equal(36, Int32Val(Get(f1, "Attributes")));

        AdoFieldObject f2 = As<AdoFieldObject>(Get(fldsOpen, "Item", 2));
        Assert.Equal("Amt", Str(Get(f2, "Name")));
        Assert.Equal(AdCurrency, Int32Val(Get(f2, "Type")));
        Assert.Equal(8, Int32Val(Get(f2, "DefinedSize")));
        Assert.Equal(52, Int32Val(Get(f2, "Attributes")));

        // Seq 39-56: AddNew + Value + Update for 3 rows including Null Name.
        AdoFieldObject fId = As<AdoFieldObject>(Get(fldsOpen, "Item", "ID"));
        AdoFieldObject fName = As<AdoFieldObject>(Get(fldsOpen, "Item", "Name"));
        AdoFieldObject fAmt = As<AdoFieldObject>(Get(fldsOpen, "Item", "Amt"));

        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fId, "Value", 1));
        OkVoid(Put(fName, "Value", "Alpha"));
        OkVoid(Put(fAmt, "Value", 10.50m));
        OkVoid(Method(rs, "Update"));

        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fId, "Value", 2));
        OkVoid(Put(fName, "Value", null));
        OkVoid(Put(fAmt, "Value", 20.25m));
        OkVoid(Method(rs, "Update"));

        OkVoid(Method(rs, "AddNew"));
        OkVoid(Put(fId, "Value", 3));
        OkVoid(Put(fName, "Value", "Beta"));
        OkVoid(Put(fAmt, "Value", 30.75m));
        OkVoid(Method(rs, "Update"));

        // Seq 61-105: RecordCount = 3, MoveFirst, read all 3 rows.
        Assert.Equal(3, Int32Val(Get(rs, "RecordCount")));
        OkVoid(Method(rs, "MoveFirst"));
        Assert.Equal(
            [
                (1, "Alpha", 10.50m),
                (2, null, 20.25m),
                (3, "Beta", 30.75m),
            ],
            ReadFabricatedRows(rs));

        // Seq 106-138: Filter = "ID >= 2" -> 2 rows: (2, Null, 20.25), (3, "Beta", 30.75).
        OkVoid(Put(rs, "Filter", "ID >= 2"));
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        Assert.False(BoolVal(Get(rs, "BOF")));
        Assert.False(BoolVal(Get(rs, "EOF")));
        Assert.Equal(
            [
                (2, null, 20.25m),
                (3, "Beta", 30.75m),
            ],
            ReadFabricatedRows(rs));

        // Seq 139-171: Sort = "Name DESC" -> 2 rows: (3, "Beta", 30.75), (2, Null, 20.25) (Null last under DESC).
        OkVoid(Put(rs, "Sort", "Name DESC"));
        Assert.Equal(2, Int32Val(Get(rs, "RecordCount")));
        Assert.False(BoolVal(Get(rs, "BOF")));
        Assert.False(BoolVal(Get(rs, "EOF")));
        Assert.Equal(
            [
                (3, "Beta", 30.75m),
                (2, null, 20.25m),
            ],
            ReadFabricatedRows(rs));

        OkVoid(Method(rs, "Close"));
    }

    [Fact]
    public void Negative_boundaries_tabledirect_index_seek_absolutepage_and_fabricated()
    {
        string accdbPath = Path.Combine(_dir, "neg-accdb.accdb");
        string mdbPath = Path.Combine(_dir, "neg-mdb.mdb");

        DBEngineObject eng = CreateEngine();
        DaoDatabaseObject dbAccdb = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", accdbPath, DbLangGeneral, DbVersion120));
        OkVoid(Method(dbAccdb, "Execute", "CREATE TABLE Items (Id LONG CONSTRAINT pk_items PRIMARY KEY, Code TEXT(10), Tag TEXT(10))", DbFailOnError));
        OkVoid(Method(dbAccdb, "Execute", "CREATE UNIQUE INDEX ix_code ON Items (Code)", DbFailOnError));
        OkVoid(Method(dbAccdb, "Execute", "CREATE UNIQUE INDEX ix_code_desc ON Items (Code DESC)", DbFailOnError));
        OkVoid(Method(dbAccdb, "Execute", "CREATE INDEX ix_tag ON Items (Tag)", DbFailOnError));
        OkVoid(Method(dbAccdb, "Execute", "CREATE INDEX ix_pair ON Items (Code, Tag)", DbFailOnError));
        OkVoid(Method(dbAccdb, "Execute", "INSERT INTO Items (Id, Code, Tag) VALUES (1, 'A', 'X')", DbFailOnError));
        OkVoid(Method(dbAccdb, "Execute", "INSERT INTO Items (Id, Code, Tag) VALUES (2, 'B', 'X')", DbFailOnError));
        OkVoid(Method(dbAccdb, "Close"));

        DaoDatabaseObject dbMdb = As<DaoDatabaseObject>(Method(eng, "CreateDatabase", mdbPath, DbLangGeneral, DbVersion40));
        OkVoid(Method(dbMdb, "Execute", "CREATE TABLE Items (Id LONG CONSTRAINT pk_items PRIMARY KEY, Code TEXT(10))", DbFailOnError));
        OkVoid(Method(dbMdb, "Execute", "CREATE UNIQUE INDEX ix_code ON Items (Code)", DbFailOnError));
        OkVoid(Method(dbMdb, "Execute", "INSERT INTO Items (Id, Code) VALUES (1, 'A')", DbFailOnError));
        OkVoid(Method(dbMdb, "Close"));

        // Closed Recordset Index/Seek -> 0x800A0E78 (ObjectClosed).
        AdoRecordsetObject rsClosed = CreateRecordset();
        Assert.Equal(unchecked((int)0x800A0E78), Fail(Get(rsClosed, "Index")).Scode);
        Assert.Equal(unchecked((int)0x800A0E78), Fail(Put(rsClosed, "Index", "ix_code")).Scode);
        Assert.Equal(unchecked((int)0x800A0E78), Fail(Method(rsClosed, "Seek", "A", AdSeekFirstEQ)).Scode);

        ConnectionObject cn = OpenAceConnection(accdbPath);

        // Non-TableDirect (adCmdTable=2) and client cursor refuse Index/Seek by name.
        AdoRecordsetObject rsTable = CreateRecordset();
        OkVoid(Method(rsTable, "Open", "Items", cn, AdOpenKeyset, AdLockOptimistic, AdCmdTable));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(rsTable, "Index")).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Put(rsTable, "Index", "ix_code")).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rsTable, "Seek", "A", AdSeekFirstEQ)).Scode);
        OkVoid(Method(rsTable, "Close"));

        AdoRecordsetObject rsClient = CreateRecordset();
        OkVoid(Put(rsClient, "CursorLocation", AdUseClient));
        OkVoid(Method(rsClient, "Open", "SELECT Id, Code FROM Items", cn, AdOpenStatic, AdLockOptimistic, AdCmdText));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(rsClient, "Index")).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Put(rsClient, "Index", "ix_code")).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rsClient, "Seek", "A", AdSeekFirstEQ)).Scode);
        OkVoid(Method(rsClient, "Close"));

        // ForwardOnly server cursor refuses AbsolutePage put with 0x800A0CB3 (BookmarksNotSupported).
        AdoRecordsetObject rsFwd = CreateRecordset();
        OkVoid(Method(rsFwd, "Open", "SELECT Id, Code FROM Items", cn, AdOpenForwardOnly, AdLockReadOnly, AdCmdText));
        Assert.Equal(unchecked((int)0x800A0CB3), Fail(Put(rsFwd, "AbsolutePage", 1)).Scode);
        OkVoid(Method(rsFwd, "Close"));

        // Server TableDirect read-only (2, 1, 1, 512): Index put and Seek are recorded in evidence/r-sort-3/ado-order-seek-accdb
        // (cc19e0a086.a1 seq 30-247); Index get on (2, 1, 1, 512) remains unrecorded (E_NOTIMPL).
        AdoRecordsetObject rsTdRo = CreateRecordset();
        OkVoid(Method(rsTdRo, "Open", "Items", cn, AdOpenKeyset, AdLockReadOnly, AdCmdTableDirect));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(rsTdRo, "Index")).Scode);
        OkVoid(Put(rsTdRo, "Index", "ix_code"));
        OkVoid(Method(rsTdRo, "Seek", "A", AdSeekFirstEQ));
        Assert.False(BoolVal(Get(rsTdRo, "EOF")));
        OkVoid(Method(rsTdRo, "Close"));

        // Server TableDirect pessimistic (2, 1, 2, 512) refuses at Open by name.
        AdoRecordsetObject rsTdPess = CreateRecordset();
        AssertNotModelled(Method(rsTdPess, "Open", "Items", cn, AdOpenKeyset, 2, AdCmdTableDirect), "NotModelled.AdoCursorLock");

        // Server TableDirect (2, 1, 3, 512) negative boundaries on ACCDB.
        AdoRecordsetObject rsTd = CreateRecordset();
        OkVoid(Put(rsTd, "CursorLocation", AdUseServer));
        OkVoid(Method(rsTd, "Open", "Items", cn, AdOpenKeyset, AdLockOptimistic, AdCmdTableDirect));

        // Seek before setting Index refuses by name.
        AssertNotModelled(Method(rsTd, "Seek", "A", AdSeekFirstEQ), "NotModelled.AdoTableDirectSeekNoIndex");
        // Unknown Index fails ACE 0x80040E35 (DB_E_NOINDEX, SQLState 3800; r-q93-ready-gate/ado-tabledirect-seek-conflict-and-persist-bytes-accdb, 0102a9877d.a1 calls 122-126);
        // case-variant Index, empty Index clear, and whitespace-padded Index remain refused by name.
        Failure unknownIx = Fail(Put(rsTd, "Index", "no_such_index"));
        Assert.Equal(unchecked((int)0x80040E35), unknownIx.Scode);
        Assert.Equal(5003015, unknownIx.HelpContext);
        Assert.Equal("'no_such_index' is not an index in this table.", unknownIx.Description);
        AssertNotModelled(Put(rsTd, "Index", "IX_CODE"), "NotModelled.AdoTableDirectIndexCase");
        AssertNotModelled(Put(rsTd, "Index", ""), "NotModelled.AdoTableDirectIndexClear");
        AssertNotModelled(Put(rsTd, "Index", "ix_code "), "NotModelled.AdoTableDirectIndexWhitespace");

        // Set valid unique Text index ix_code and verify unprobed Seek options/key forms refuse by name.
        OkVoid(Put(rsTd, "Index", "ix_code"));
        AssertNotModelled(Method(rsTd, "Seek", "A", 99), "NotModelled.AdoTableDirectSeekOption");
        AssertNotModelled(Method(rsTd, "Seek", "A", "1"), "NotModelled.AdoTableDirectSeekOption");
        AssertNotModelled(Method(rsTd, "Seek", "A"), "NotModelled.AdoTableDirectSeekOptionOmitted");
        AssertNotModelled(Method(rsTd, "Seek", 1, AdSeekFirstEQ), "NotModelled.AdoTableDirectSeekKeyType");
        AssertNotModelled(Method(rsTd, "Seek", new byte[] { 0x41 }, AdSeekFirstEQ), "NotModelled.AdoTableDirectSeekKeyArray");

        // Descending Text index refuses Seek by name (Gate 4 Finding 2).
        OkVoid(Put(rsTd, "Index", "ix_code_desc"));
        AssertNotModelled(Method(rsTd, "Seek", "A", AdSeekAfterEQ), "NotModelled.AdoTableDirectSeekDescending");

        // Multi-column index refuses Seek by name.
        OkVoid(Put(rsTd, "Index", "ix_pair"));
        AssertNotModelled(Method(rsTd, "Seek", "A", AdSeekFirstEQ), "NotModelled.AdoTableDirectSeekMultiColumn");

        // Long PK refuses mismatched VT_BSTR key by name (VT_I4 is admitted per 0102a9877d.a1 calls 38-72).
        OkVoid(Put(rsTd, "Index", "pk_items"));
        AssertNotModelled(Method(rsTd, "Seek", "1", AdSeekFirstEQ), "NotModelled.AdoTableDirectSeekKeyType");
        // Changing Index after a Seek fails 0x80040E25 (DB_E_ROWSNOTRELEASED; 0102a9877d.a1 call 73).
        OkVoid(Method(rsTd, "Seek", 1, AdSeekFirstEQ));
        Failure postSeekIx = Fail(Put(rsTd, "Index", "ix_code"));
        Assert.Equal(unchecked((int)0x80040E25), postSeekIx.Scode);
        Assert.Equal(5000000, postSeekIx.HelpContext);
        Assert.Equal("pk_items", NullableStr(Get(rsTd, "Index")));
        OkVoid(Method(rsTd, "Close"));

        // Gate 4 Finding 4: deleting row 0 of a 3-row keyset (PageSize=2) and navigating AbsolutePage=2
        // refreshes count after ConsumeDeletedCurrent() (2 rows -> 1 page) and positions cleanly at EOF (-3).
        OkVoid(Method(cn, "Execute", "INSERT INTO Items (Id, Code, Tag) VALUES (3, 'C', 'Y')"));
        AdoRecordsetObject rsDelPage = CreateRecordset();
        OkVoid(Put(rsDelPage, "CursorLocation", AdUseServer));
        OkVoid(Method(rsDelPage, "Open", "SELECT Id, Code FROM Items ORDER BY Id", cn, AdOpenKeyset, AdLockOptimistic, AdCmdText));
        OkVoid(Put(rsDelPage, "PageSize", 2));
        Assert.Equal(2, Int32Val(Get(rsDelPage, "PageCount")));
        OkVoid(Method(rsDelPage, "Delete", 1));
        OkVoid(Put(rsDelPage, "AbsolutePage", 2));
        Assert.Equal(-3, Int32Val(Get(rsDelPage, "AbsolutePage")));
        Assert.Equal(-3, Int32Val(Get(rsDelPage, "AbsolutePosition")));
        Assert.True(BoolVal(Get(rsDelPage, "EOF")));
        OkVoid(Method(rsDelPage, "Close"));

        OkVoid(Method(cn, "Close"));

        // Jet 4 MDB TableDirect Index/Seek refuses by name.
        ConnectionObject cnMdb = OpenAceConnection(mdbPath);
        AdoRecordsetObject rsMdb = CreateRecordset();
        OkVoid(Put(rsMdb, "CursorLocation", AdUseServer));
        OkVoid(Method(rsMdb, "Open", "Items", cnMdb, AdOpenKeyset, AdLockOptimistic, AdCmdTableDirect));
        AssertNotModelled(Get(rsMdb, "Index"), "NotModelled.AdoTableDirectIndexSeekMdb");
        AssertNotModelled(Put(rsMdb, "Index", "ix_code"), "NotModelled.AdoTableDirectIndexSeekMdb");
        AssertNotModelled(Method(rsMdb, "Seek", "A", AdSeekFirstEQ), "NotModelled.AdoTableDirectIndexSeekMdb");
        OkVoid(Method(rsMdb, "Close"));
        OkVoid(Method(cnMdb, "Close"));

        // Fabricated connectionless Recordset negative boundaries.
        AdoRecordsetObject rsFab = CreateRecordset();
        AdoFieldsObject fabFlds = As<AdoFieldsObject>(Get(rsFab, "Fields"));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(fabFlds, "Append", "BadType", AdDouble)).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(fabFlds, "Append", "BadAttr", AdVarWChar, 20, 64)).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(fabFlds, "Append", "BadCurSize", AdCurrency, 8, AdFldIsNullable)).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(fabFlds, "Append", "BadCurAttr", AdCurrency, 0)).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(fabFlds, "Append", "BadIntAttr", AdInteger, 0, AdFldIsNullable)).Scode);

        OkVoid(Method(fabFlds, "Append", "ID", AdInteger));
        OkVoid(Method(fabFlds, "Append", "Name", AdVarWChar, 20, AdFldIsNullable));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Get(fabFlds, "Item", 0)).Scode);

        OkVoid(Method(rsFab, "Open"));
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(fabFlds, "Append", "Late", AdInteger)).Scode);

        AdoFieldObject fId = As<AdoFieldObject>(Get(fabFlds, "Item", "ID"));
        AssertNotModelled(Get(fId, "Precision"), "NotModelled.AdoFabricatedFieldPrecisionScale");
        AssertNotModelled(Get(fId, "NumericScale"), "NotModelled.AdoFabricatedFieldPrecisionScale");

        OkVoid(Method(rsFab, "AddNew"));
        AssertNotModelled(Put(fId, "Value", null), "NotModelled.AdoFabricatedAssign");
        OkVoid(Put(fId, "Value", 1));
        OkVoid(Method(rsFab, "Update"));

        AssertNotModelled(Get(fId, "ActualSize"), "NotModelled.AdoFabricatedFieldActualSize");
        AssertNotModelled(Get(fId, "OriginalValue"), "NotModelled.AdoFabricatedOriginalValue");
        AssertNotModelled(Get(fId, "UnderlyingValue"), "NotModelled.AdoFabricatedUnderlyingValue");
        AssertNotModelled(Get(fId, "Status"), "NotModelled.AdoFabricatedFieldStatus");

        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rsFab, "UpdateBatch")).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rsFab, "CancelBatch")).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rsFab, "Resync")).Scode);
        Assert.Equal(HResults.E_NOTIMPL, Fail(Method(rsFab, "Clone")).Scode);
        AssertNotModelled(Method(rsFab, "Save", Path.Combine(_dir, "fab.adtg"), 0), "NotModelled.AdoFabricatedSave");
        Assert.Equal(HResults.E_NOTIMPL, Fail(Put(rsFab, "Filter", 1)).Scode);
        OkVoid(Method(rsFab, "Close"));
    }

    private List<(int Id, string? Name, decimal Amt)> ReadFabricatedRows(AdoRecordsetObject rs)
    {
        var rows = new List<(int, string?, decimal)>();
        while (!BoolVal(Get(rs, "EOF")))
        {
            AdoFieldsObject fs = As<AdoFieldsObject>(Get(rs, "Fields"));
            Assert.Equal(3, Int32Val(Get(fs, "Count")));
            AdoFieldObject f0 = As<AdoFieldObject>(Get(fs, "Item", 0));
            AdoFieldObject f1 = As<AdoFieldObject>(Get(fs, "Item", 1));
            AdoFieldObject f2 = As<AdoFieldObject>(Get(fs, "Item", 2));
            rows.Add((Int32Val(Get(f0, "Value")), NullableStr(Get(f1, "Value")), CurrencyVal(Get(f2, "Value"))));
            OkVoid(Method(rs, "MoveNext"));
        }
        return rows;
    }

    private DBEngineObject CreateEngine()
    {
        nint raw = 0;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        DBEngineObject obj = ComObject.Recover<DBEngineObject>(raw);
        _ptrs[obj] = raw;
        return obj;
    }

    private ConnectionObject OpenAceConnection(string dbPath)
    {
        nint raw = 0;
        Assert.Equal(0, ConnectionObject.Create(new HostBinding(0xAD0_1420, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        ConnectionObject cn = ComObject.Recover<ConnectionObject>(raw);
        _ptrs[cn] = raw;
        OkVoid(Put(cn, "Provider", "Microsoft.ACE.OLEDB.12.0"));
        AdoPropertiesObject props = As<AdoPropertiesObject>(Get(cn, "Properties"));
        AdoPropertyObject ds = As<AdoPropertyObject>(Get(props, "Item", "Data Source"));
        OkVoid(Put(ds, "Value", dbPath));
        OkVoid(Method(cn, "Open"));
        return cn;
    }

    private AdoRecordsetObject CreateRecordset()
    {
        nint raw = 0;
        Assert.Equal(0, AdoRecordsetObject.Create(new HostBinding(0xAD0_1421, Standalone: true, 0, 0, 0, 0, 0), 0, in ComIids.IDispatch, &raw));
        _held.Add(raw);
        AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(raw);
        _ptrs[rs] = raw;
        return rs;
    }

    private nint Arg(object? value)
    {
        if (value is byte[] bytes)
        {
            nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
            if (bytes.Length > 0)
            {
                bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
            }
            OwnedVariant ov = OwnedVariant.TakeArray(psa, VarType.UI1);
            _ownedVariants.Add(ov);
            return (nint)ov.Pointer;
        }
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
            case decimal cy:
                v->Vt = (ushort)VarType.Currency;
                v->Int64 = decimal.ToOACurrency(cy);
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

    private static void AssertNotModelled(CallResult r, string expectedPredicate)
    {
        Failure f = Fail(r);
        Assert.Equal(HResults.E_NOTIMPL, f.Scode);
        Assert.StartsWith(expectedPredicate, f.Description, StringComparison.Ordinal);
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

    private static string? NullableStr(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        string? result = v.Type == VarType.Null
            ? null
            : v.Pointer == 0 ? "" : new(Bstrs.Chars(v.Pointer));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return result;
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

    private static decimal CurrencyVal(CallResult r)
    {
        Assert.True(r.Failure is null, $"Expected S_OK, got {r.Failure?.Scode:X8} {r.Failure?.Source}: {r.Failure?.Description}");
        NativeVariant v = r.HasScalar ? r.Scalar : *r.Value!.Pointer;
        Assert.Equal(VarType.Currency, v.Type);
        decimal val = decimal.FromOACurrency(v.Int64);
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return val;
    }
}
