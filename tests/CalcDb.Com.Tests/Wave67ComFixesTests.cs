using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoStreamObject = CalcDb.Com.Ado.StreamObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 67 managed COM parity tests (r-q74-lab-ready-gate 8cfe58fbd6.a1 &amp; 09ce34c140.a1) inheriting <see cref="ComManagedTestBase"/>.
/// </summary>
public sealed unsafe class Wave67ComFixesTests : ComManagedTestBase
{
    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return (AdoxCatalogObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private AdoStreamObject CreateAdoStream()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoStreamObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return (AdoStreamObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private DispatchObject CreateAdoxTable()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, CalcDb.Com.Ado.AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private static byte[]? BytesOrNullArray(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
        if (v.Pointer == 0)
        {
            result.ReleaseUntaken();
            return null;
        }
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        byte[] bytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), shape[0].Count).ToArray();
        result.ReleaseUntaken();
        return bytes;
    }

    private static byte[] BytesValueOf(CallResult result) => BytesOrNullArray(result) ?? [];

    // -------------------------------------------------------------------------
    // 1. ADOX (BUG-HRV-055, BUG-HRV-058): Catalog.Create, Tables/MSys/Views, ParentCatalog/Properties, 14 DataTypeEnums, Tables.Delete
    // -------------------------------------------------------------------------

    [Fact]
    public void BugHrv055_BugHrv058_AdoxCreateTablesViewsDeleteParentCatalogAndTypes_MatchAce16()
    {
        string badPath = TempPath("w67_adox_bad.accdb");
        AdoxCatalogObject cat0 = CreateAdoxCatalog();
        Failure badCreate = Fail(Method(cat0, "Create", badPath));
        Assert.Equal(unchecked((int)0x80040E73), badCreate.Scode);
        Assert.True(badCreate.NullExcepSource);
        Assert.False(badCreate.PublishesErrorInfo);
        Assert.Equal("Format of the initialization string does not conform to the OLE DB specification.", badCreate.Description);

        Failure extraCreate = Fail(Method(cat0, "Create", $"Provider=Microsoft.ACE.OLEDB.16.0;Data Source={TempPath("w67_adox_opt.accdb")};Locale Identifier=1033"));
        Assert.StartsWith("NotModelled.AdoxCatalogCreateOptions", extraCreate.Description, StringComparison.Ordinal);

        string path = TempPath("w67_adox_main.accdb");
        AdoxCatalogObject catCreate = CreateAdoxCatalog();
        AdoConnectionObject cn0 = Recover<AdoConnectionObject>(Ok(Method(catCreate, "Create", $"Provider=Microsoft.ACE.OLEDB.16.0;Data Source={path}")));
        Assert.Equal(1, Int32Value(Ok(Get(cn0, "State"))));
        Ok(Method(cn0, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "Execute", "CREATE TABLE TBase (ID COUNTER CONSTRAINT PK_TBase PRIMARY KEY, N LONG)"));
        Ok(Method(cn, "Execute", "CREATE VIEW V1 AS SELECT ID, N FROM TBase"));
        Ok(Method(cn, "Close"));

        DatabaseObject d0 = OpenDaoPath(path, readOnly: false);
        _ = Ok(Method(d0, "CreateQueryDef", "Q2", "SELECT ID FROM TBase WHERE N > 0"));
        Ok(Method(d0, "Close"));

        cn = OpenAceConnection(path);
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));

        DispatchObject tbs = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        Assert.Equal(8, Int32Value(Ok(Get(tbs, "Count"))));
        (string Name, string Type)[] expectedInitialTables =
        [
            ("MSysACEs", "SYSTEM TABLE"),
            ("MSysComplexColumns", "SYSTEM TABLE"),
            ("MSysObjects", "SYSTEM TABLE"),
            ("MSysQueries", "SYSTEM TABLE"),
            ("MSysRelationships", "SYSTEM TABLE"),
            ("Q2", "VIEW"),
            ("TBase", "TABLE"),
            ("V1", "VIEW"),
        ];
        for (int i = 0; i < expectedInitialTables.Length; i++)
        {
            DispatchObject tb = Item(tbs, i);
            Assert.Equal(expectedInitialTables[i].Name, TextValue(Ok(Get(tb, "Name"))));
            Assert.Equal(expectedInitialTables[i].Type, TextValue(Ok(Get(tb, "Type"))));
        }

        DispatchObject vws = Recover<DispatchObject>(Ok(Get(cat, "Views")));
        Assert.Equal(2, Int32Value(Ok(Get(vws, "Count"))));
        Assert.Equal("Q2", TextValue(Ok(Get(Item(vws, 0), "Name"))));
        Assert.Equal("V1", TextValue(Ok(Get(Item(vws, 1), "Name"))));

        // Column.Properties + ParentCatalog lifecycle (8cfe58fbd6.a1 calls 39-71).
        DispatchObject tdet = CreateAdoxTable();
        Ok(Put(tdet, "Name", "AXDet"));
        DispatchObject cdets = Recover<DispatchObject>(Ok(Get(tdet, "Columns")));
        Ok(Method(cdets, "Append", "ID", 3));
        Ok(Method(cdets, "Append", "G", 72));
        Ok(Method(cdets, "Append", "S", 202, 50));

        DispatchObject detId = Item(cdets, "ID");
        DispatchObject detG = Item(cdets, "G");
        DispatchObject detS = Item(cdets, "S");

        DispatchObject detIdProps = Recover<DispatchObject>(Ok(Get(detId, "Properties")));
        Assert.Equal(0, Int32Value(Ok(Get(detIdProps, "Count"))));
        Failure missProp = Fail(Get(detIdProps, "Item", "Autoincrement"));
        Assert.Equal(unchecked((int)0x800A0CC1), missProp.Scode);
        Assert.Equal("ADODB.Properties", missProp.Source);
        Assert.False(missProp.PublishesErrorInfo);

        DispatchObject detGProps = Recover<DispatchObject>(Ok(Get(detG, "Properties")));
        Assert.Equal(0, Int32Value(Ok(Get(detGProps, "Count"))));

        // Setting ParentCatalog keeps previously fetched .Properties handles empty even on re-fetch,
        // while unaccessed Column "S" gets the 15-slot property collection.
        Ok(PutRef(tdet, "ParentCatalog", cat));
        Assert.Equal(0, Int32Value(Ok(Get(detIdProps, "Count"))));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(detId, "Properties"))), "Count"))));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(detG, "Properties"))), "Count"))));

        DispatchObject detSProps = Recover<DispatchObject>(Ok(Get(detS, "Properties")));
        DispatchObject detSNu = Recover<DispatchObject>(Ok(Get(detSProps, "Item", "Nullable")));
        Assert.Null(VariantScalar(Ok(Get(detSNu, "Value"))));
        Ok(Put(detSNu, "Value", false));
        Ok(Method(tbs, "Append", tdet));

        // AXTypes with all recorded DataTypeEnums + Type "" before Refresh -> "TABLE" after Refresh.
        DispatchObject tt = CreateAdoxTable();
        Ok(Put(tt, "Name", "AXTypes"));
        Ok(PutRef(tt, "ParentCatalog", cat));
        DispatchObject ttc = Recover<DispatchObject>(Ok(Get(tt, "Columns")));
        Ok(Method(ttc, "Append", "ID", 3));
        DispatchObject ttId = Item(ttc, "ID");
        DispatchObject ttIdProps = Recover<DispatchObject>(Ok(Get(ttId, "Properties")));
        Ok(Put(Recover<DispatchObject>(Ok(Get(ttIdProps, "Item", "Autoincrement"))), "Value", true));

        Ok(Method(ttc, "Append", "C_Cur", 6));
        Ok(Method(ttc, "Append", "C_Date", 7));
        Ok(Method(ttc, "Append", "C_Bool", 11));
        Ok(Method(ttc, "Append", "C_Dbl", 5));
        Ok(Method(ttc, "Append", "C_Sng", 4));
        Ok(Method(ttc, "Append", "C_I2", 2));
        Ok(Method(ttc, "Append", "C_UI1", 17));
        Ok(Method(ttc, "Append", "C_Memo", 203));
        Ok(Method(ttc, "Append", "C_Ole", 205));
        Ok(Method(ttc, "Append", "C_Num", 131));
        DispatchObject ttNum = Item(ttc, "C_Num");
        Ok(Put(ttNum, "Precision", 18));
        Ok(Put(ttNum, "NumericScale", 4));
        Ok(Method(ttc, "Append", "C_VarBin", 204, 20));

        Assert.Equal("", TextValue(Ok(Get(tt, "Type"))));
        Ok(Method(tbs, "Append", tt));
        Assert.Equal("", TextValue(Ok(Get(tt, "Type"))));
        Ok(Method(tbs, "Refresh"));
        DispatchObject tt2 = Item(tbs, "AXTypes");
        Assert.Same(tt, tt2);
        Assert.Equal("TABLE", TextValue(Ok(Get(tt2, "Type"))));

        // Tables.Delete drops user table and view; missing name fails 0x800A0CC1 "ADOX.Tables".
        Ok(Method(tbs, "Delete", "AXDet"));
        Ok(Method(tbs, "Delete", "V1"));
        Failure missingDel = Fail(Method(tbs, "Delete", "NoSuchTable"));
        Assert.Equal(unchecked((int)0x800A0CC1), missingDel.Scode);
        Assert.Equal("ADOX.Tables", missingDel.Source);
        Assert.False(missingDel.PublishesErrorInfo);

        Ok(Method(tbs, "Refresh"));
        Assert.Equal(8, Int32Value(Ok(Get(tbs, "Count"))));
        Assert.Equal("AXTypes", TextValue(Ok(Get(Item(tbs, 0), "Name"))));

        Ok(Method(vws, "Refresh"));
        Assert.Equal(1, Int32Value(Ok(Get(vws, "Count"))));
        Assert.Equal("Q2", TextValue(Ok(Get(Item(vws, 0), "Name"))));
        Ok(Method(cn, "Close"));

        // Verify persisted DAO column Types/Sizes/Attributes (8cfe58fbd6.a1 call 147).
        DatabaseObject d1 = OpenDaoPath(path, readOnly: true);
        DispatchObject d1Fields = Recover<DispatchObject>(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(d1, "TableDefs"))), "AXTypes"), "Fields")));
        Assert.Equal(12, Int16Value(Ok(Get(d1Fields, "Count"))));
        (string Name, short Type, int Size, int Attributes)[] expectedFields =
        [
            ("ID", 4, 4, 17),
            ("C_Cur", 5, 8, 1),
            ("C_Date", 8, 8, 1),
            ("C_Bool", 1, 1, 1),
            ("C_Dbl", 7, 8, 1),
            ("C_Sng", 6, 4, 1),
            ("C_I2", 3, 2, 1),
            ("C_UI1", 2, 1, 1),
            ("C_Memo", 12, 0, 2),
            ("C_Ole", 11, 0, 2),
            ("C_Num", 20, 16, 1),
            ("C_VarBin", 9, 20, 2),
        ];
        for (int i = 0; i < expectedFields.Length; i++)
        {
            DispatchObject f = Item(d1Fields, i);
            Assert.Equal(expectedFields[i].Name, TextValue(Ok(Get(f, "Name"))));
            Assert.Equal(expectedFields[i].Type, Int16Value(Ok(Get(f, "Type"))));
            Assert.Equal(expectedFields[i].Size, Int32Value(Ok(Get(f, "Size"))));
            Assert.Equal(expectedFields[i].Attributes, Int32Value(Ok(Get(f, "Attributes"))));
        }
        Ok(Method(d1, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. ADODB.Stream (BUG-SMP-031, BUG-HRV-039): utf-8 WriteText/ReadText, bounded CopyTo, text LoadFromFile
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp031_BugHrv039_AdoStreamUtf8WriteCopyAndTextLoadFromFile_MatchAce16()
    {
        string bomFile = TempPath("w67_utf8_bom.txt");
        string noBomFile = TempPath("w67_utf8_nobom.txt");

        AdoStreamObject st1 = CreateAdoStream();
        Ok(Put(st1, "Type", 2));
        Ok(Put(st1, "Charset", "utf-8"));
        Ok(Method(st1, "Open"));
        Ok(Method(st1, "WriteText", "héllo\uD834\uDD1Eworld", 0));
        Assert.Equal(18, Int32Value(Ok(Get(st1, "Size"))));
        Assert.Equal(18, Int32Value(Ok(Get(st1, "Position"))));

        Ok(Put(st1, "Position", 0));
        AdoStreamObject st2 = CreateAdoStream();
        Ok(Put(st2, "Type", 2));
        Ok(Put(st2, "Charset", "utf-8"));
        Ok(Method(st2, "Open"));
        Ok(Method(st1, "CopyTo", st2, 1));
        Assert.Equal(4, Int32Value(Ok(Get(st1, "Position"))));
        Assert.Equal(4, Int32Value(Ok(Get(st2, "Position"))));
        Assert.Equal(4, Int32Value(Ok(Get(st2, "Size"))));
        Ok(Put(st2, "Position", 0));
        Assert.Equal("h", TextValue(Ok(Method(st2, "ReadText", -1))));
        Ok(Method(st2, "Close"));

        Ok(Put(st1, "Position", 0));
        Ok(Put(st1, "Type", 1));
        Assert.Equal([0xEF, 0xBB, 0xBF], BytesValueOf(Ok(Method(st1, "Read", 3))));
        Assert.Equal([0x68, 0xC3, 0xA9, 0x6C], BytesValueOf(Ok(Method(st1, "Read", 4))));
        Ok(Method(st1, "SaveToFile", bomFile, 2));
        Ok(Method(st1, "Close"));

        AdoStreamObject st3 = CreateAdoStream();
        Ok(Put(st3, "Type", 1));
        Ok(Method(st3, "Open"));
        Ok(Method(st3, "Write", new byte[] { 0x68, 0xC3, 0xA9, 0x6C, 0x6C, 0x6F }));
        Ok(Method(st3, "SaveToFile", noBomFile, 2));
        Ok(Method(st3, "Close"));

        AdoStreamObject st4 = CreateAdoStream();
        Ok(Put(st4, "Type", 2));
        Ok(Put(st4, "Charset", "utf-8"));
        Ok(Method(st4, "Open"));
        Ok(Method(st4, "LoadFromFile", bomFile));
        Assert.Equal(18, Int32Value(Ok(Get(st4, "Size"))));
        Assert.Equal(0, Int32Value(Ok(Get(st4, "Position"))));
        Assert.Equal("héllo\uD834\uDD1Eworld", TextValue(Ok(Method(st4, "ReadText", -1))));
        Ok(Method(st4, "Close"));

        AdoStreamObject st5 = CreateAdoStream();
        Ok(Put(st5, "Type", 2));
        Ok(Put(st5, "Charset", "utf-8"));
        Ok(Method(st5, "Open"));
        Ok(Method(st5, "LoadFromFile", noBomFile));
        Assert.Equal(9, Int32Value(Ok(Get(st5, "Size"))));
        Assert.Equal(0, Int32Value(Ok(Get(st5, "Position"))));
        Assert.Equal("héllo", TextValue(Ok(Method(st5, "ReadText", -1))));
        Ok(Method(st5, "Close"));

        // Binary CopyTo: bounded positive Count and unbounded AdReadAll (-1) succeed (r-q76 BUG-SMP-083 c6bc00e0c6.a1 call 248); negative count < -1 stays refused.
        AdoStreamObject bSrc = CreateAdoStream();
        AdoStreamObject bDst = CreateAdoStream();
        Ok(Put(bSrc, "Type", 1));
        Ok(Put(bDst, "Type", 1));
        Ok(Method(bSrc, "Open"));
        Ok(Method(bDst, "Open"));
        Ok(Method(bSrc, "Write", new byte[] { 10, 20, 30, 40, 50 }));
        Ok(Put(bSrc, "Position", 1));
        Failure invalidCountBin = Fail(Method(bSrc, "CopyTo", bDst, -2));
        Assert.StartsWith("NotModelled.AdoStreamCopyToCount", invalidCountBin.Description, StringComparison.Ordinal);
        Ok(Method(bSrc, "CopyTo", bDst, 3));
        Assert.Equal(3, Int32Value(Ok(Get(bDst, "Size"))));
        Ok(Method(bSrc, "CopyTo", bDst, -1));
        Assert.Equal(4, Int32Value(Ok(Get(bDst, "Size"))));
        Ok(Put(bDst, "Position", 0));
        Assert.Equal([20, 30, 40, 50], BytesValueOf(Ok(Method(bDst, "Read", -1))));
        Ok(Method(bSrc, "Close"));
        Ok(Method(bDst, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. ADO CommandTimeout & Client Filter/Sort/Find & Server Filter/Find (BUG-SMP-061, BUG-HRV-021)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp061_BugHrv021_CommandTimeoutNegative_And_ClientAndServerFilterSortFind()
    {
        string path = TempPath("w67_ado_filter_sort_find.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE TS (ID LONG CONSTRAINT PK_TS PRIMARY KEY, K TEXT(20), V LONG)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (1, 'b', 20)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (2, 'a', 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (3, 'b', 5)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (4, 'c', 30)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (5, 'a', 40)", DbVersion120));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", "Microsoft.ACE.OLEDB.16.0"));
        Failure cnNeg = Fail(Put(cn, "CommandTimeout", -1));
        Assert.Equal(unchecked((int)0x800A0BB9), cnNeg.Scode);
        Assert.Equal("ADODB.Connection", cnNeg.Source);
        Assert.Equal(30, Int32Value(Ok(Get(cn, "CommandTimeout"))));
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.16.0;Data Source={path}"));

        AdoCommandObject cmd = CreateAdoCommand();
        Assert.Equal(30, Int32Value(Ok(Get(cmd, "CommandTimeout"))));
        Failure cmdNeg = Fail(Put(cmd, "CommandTimeout", -1));
        Assert.Equal(unchecked((int)0x800A0BB9), cmdNeg.Scode);
        Assert.Equal("ADODB.Command", cmdNeg.Source);
        Assert.Equal(30, Int32Value(Ok(Get(cmd, "CommandTimeout"))));

        // Non-batch client cursor (3, 3, 1 = adLockReadOnly): Filter + Sort + Find.
        AdoRecordsetObject arc = CreateAdoRecordset();
        Ok(Put(arc, "CursorLocation", 3));
        Ok(Method(arc, "Open", "SELECT ID, K, V FROM TS ORDER BY ID", cn, 3, 1, 1));
        Ok(Put(arc, "Filter", "K = 'a' OR K = 'b'"));
        Assert.Equal(4, Int32Value(Ok(Get(arc, "RecordCount"))));
        Ok(Put(arc, "Sort", "V DESC"));
        Assert.Equal("K = 'a' OR K = 'b'", TextValue(Ok(Get(arc, "Filter"))));
        Assert.Equal("V DESC", TextValue(Ok(Get(arc, "Sort"))));
        Assert.Equal(4, Int32Value(Ok(Get(arc, "RecordCount"))));

        DispatchObject arcFields = Recover<DispatchObject>(Ok(Get(arc, "Fields")));
        DispatchObject arcId = Item(arcFields, "ID");
        DispatchObject arcV = Item(arcFields, "V");
        var seen = new List<(int Id, int V)>();
        while (!BoolValue(Ok(Get(arc, "EOF"))))
        {
            seen.Add((Int32Value(Ok(Get(arcId, "Value"))), Int32Value(Ok(Get(arcV, "Value")))));
            Ok(Method(arc, "MoveNext"));
        }
        Assert.Equal([(5, 40), (1, 20), (2, 10), (3, 5)], seen);

        Ok(Method(arc, "MoveFirst"));
        Ok(Method(arc, "Find", "V = 20"));
        Assert.False(BoolValue(Ok(Get(arc, "EOF"))));
        Assert.Equal(1, Int32Value(Ok(Get(arcId, "Value"))));
        Ok(Method(arc, "Find", "V = 10", 0, 1));
        Assert.False(BoolValue(Ok(Get(arc, "EOF"))));
        Assert.Equal(2, Int32Value(Ok(Get(arcId, "Value"))));
        Ok(Method(arc, "Find", "V = 999"));
        Assert.True(BoolValue(Ok(Get(arc, "EOF"))));
        Assert.False(BoolValue(Ok(Get(arc, "BOF"))));
        Ok(Method(arc, "Close"));

        // Server cursor (2, 1, 3): Filter + Find work; Sort refuses 0x800A0CB3.
        AdoRecordsetObject ars = CreateAdoRecordset();
        Ok(Put(ars, "CursorLocation", 2));
        Ok(Method(ars, "Open", "SELECT ID, K, V FROM TS ORDER BY ID", cn, 1, 3, 1));
        Ok(Put(ars, "Filter", "K = 'a' OR K = 'b'"));
        Assert.Equal(4, Int32Value(Ok(Get(ars, "RecordCount"))));
        Failure srvSort = Fail(Put(ars, "Sort", "V DESC"));
        Assert.Equal(unchecked((int)0x800A0CB3), srvSort.Scode);
        DispatchObject arsId = Item(Recover<DispatchObject>(Ok(Get(ars, "Fields"))), "ID");
        Ok(Method(ars, "MoveFirst"));
        Ok(Method(ars, "Find", "V = 20"));
        Assert.False(BoolValue(Ok(Get(ars, "EOF"))));
        Assert.Equal(1, Int32Value(Ok(Get(arsId, "Value"))));
        Ok(Method(ars, "Find", "V = 999"));
        Assert.True(BoolValue(Ok(Get(ars, "EOF"))));
        Ok(Method(ars, "Close"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. DAO (BUG-SMP-030, BUG-SMP-037, BUG-SMP-058, BUG-HRV-022, BUG-HRV-031, BUG-HRV-017)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugDaoFixes_ReadOnly3027_DeletedBookmark3167_TableDefOpen_FindAll4_OleGetChunk_UnionSize()
    {
        string path = TempPath("w67_dao_fixes.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE TS (ID LONG CONSTRAINT PK_TS PRIMARY KEY, K TEXT(20), V LONG)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (1, 'b', 20)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (2, 'a', 10)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (3, 'b', 5)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (4, 'c', 30)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO TS VALUES (5, 'a', 40)", DbVersion120));
        Ok(Method(db, "Execute", "CREATE TABLE TOle (ID LONG CONSTRAINT PK_TOle PRIMARY KEY, O LONGBINARY, S TEXT(20))", DbVersion120));

        RecordsetObject rwo = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "TOle", 1)));
        DispatchObject rwoFields = Recover<DispatchObject>(Ok(Get(rwo, "Fields")));
        DispatchObject rwoId = Item(rwoFields, "ID");
        DispatchObject rwoO = Item(rwoFields, "O");
        DispatchObject rwoS = Item(rwoFields, "S");

        Ok(Method(rwo, "AddNew"));
        Ok(Put(rwoId, "Value", 1));
        Ok(Put(rwoO, "Value", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
        Ok(Put(rwoS, "Value", "a"));
        Ok(Method(rwo, "Update"));

        Ok(Method(rwo, "AddNew"));
        Ok(Put(rwoId, "Value", 2));
        Ok(Put(rwoO, "Value", new byte[] { 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18 }));
        Ok(Put(rwoS, "Value", "b"));
        Ok(Method(rwo, "Update"));

        Ok(Method(rwo, "AddNew"));
        Ok(Put(rwoId, "Value", 3));
        Ok(Put(rwoO, "Value", DbNull()));
        Ok(Put(rwoS, "Value", "c"));
        Ok(Method(rwo, "Update"));
        Ok(Method(rwo, "Close"));
        Ok(Method(db, "Close"));

        // BUG-SMP-030: ReadOnly Database Table(1) / Dynaset(2) -> 3027 on AddNew/Edit/Delete.
        DatabaseObject dro = OpenDaoPath(path, readOnly: true);
        foreach (int rsType in new[] { 1, 2 })
        {
            RecordsetObject rro = Recover<RecordsetObject>(Ok(Method(dro, "OpenRecordset", "TOle", rsType)));
            Assert.False(BoolValue(Ok(Get(rro, "Updatable"))));
            foreach (string op in new[] { "AddNew", "Edit", "Delete" })
            {
                Failure f = Fail(Method(rro, op));
                Assert.Equal(3027, f.Number);
                Assert.Equal("DAO.Recordset", f.Source);
                Assert.Equal("Cannot update. Database or object is read-only.", f.Description);
            }
            Ok(Method(rro, "Close"));
        }
        Ok(Method(dro, "Close"));

        // BUG-HRV-031 & BUG-SMP-058: TableDef.OpenRecordset(omitted/1/2) + OLE GetChunk.
        DatabaseObject rw = OpenDaoPath(path, readOnly: false);
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(rw, "TableDefs")));
        TableDefObject tdo = Recover<TableDefObject>(Ok(Get(tds, "Item", "TOle")));

        RecordsetObject tdrDefault = Recover<RecordsetObject>(Ok(Method(tdo, "OpenRecordset")));
        Assert.Equal(1, Int16Value(Ok(Get(tdrDefault, "Type"))));
        Ok(Method(tdrDefault, "Close"));

        RecordsetObject tdrt = Recover<RecordsetObject>(Ok(Method(tdo, "OpenRecordset", 1)));
        Assert.Equal(1, Int16Value(Ok(Get(tdrt, "Type"))));
        Ok(Method(tdrt, "MoveFirst"));
        DispatchObject tdrtO = Item(Recover<DispatchObject>(Ok(Get(tdrt, "Fields"))), "O");
        Assert.Equal(8, Int32Value(Ok(Get(tdrtO, "FieldSize"))));
        Assert.Equal([1, 2, 3, 4], BytesOrNullArray(Ok(Method(tdrtO, "GetChunk", 0, 4))));
        Assert.Equal([5, 6, 7, 8], BytesOrNullArray(Ok(Method(tdrtO, "GetChunk", 4, 10))));
        Assert.Null(BytesOrNullArray(Ok(Method(tdrtO, "GetChunk", 20, 4))));
        Ok(Method(tdrt, "MoveNext"));
        Ok(Method(tdrt, "MoveNext"));
        Assert.Equal(0, Int32Value(Ok(Get(tdrtO, "FieldSize"))));
        Assert.True(IsNullValue(Ok(Method(tdrtO, "GetChunk", 0, 4))));
        Ok(Method(tdrt, "Close"));

        RecordsetObject tdrd = Recover<RecordsetObject>(Ok(Method(tdo, "OpenRecordset", 2)));
        Assert.Equal(2, Int16Value(Ok(Get(tdrd, "Type"))));
        Ok(Method(tdrd, "MoveFirst"));
        DispatchObject tdrdO = Item(Recover<DispatchObject>(Ok(Get(tdrd, "Fields"))), "O");
        Assert.Equal([1, 2, 3, 4], BytesOrNullArray(Ok(Method(tdrdO, "GetChunk", 0, 4))));

        // BUG-SMP-037 on table-backed dynaset: Clone + Delete -> Bookmark fails 3167 and leaves 3021.
        byte[] tblBm = BytesValueOf(Ok(Get(tdrd, "Bookmark")));
        RecordsetObject tdrdClone = Recover<RecordsetObject>(Ok(Method(tdrd, "Clone")));
        Ok(Method(tdrd, "Delete"));
        Failure tblDelBm = Fail(Put(tdrdClone, "Bookmark", tblBm));
        Assert.Equal(3167, tblDelBm.Number);
        Assert.Equal("Record is deleted.", tblDelBm.Description);
        Failure tblNoCur = Fail(Get(Item(Recover<DispatchObject>(Ok(Get(tdrdClone, "Fields"))), "ID"), "Value"));
        Assert.Equal(3021, tblNoCur.Number);
        Assert.False(BoolValue(Ok(Get(tdrdClone, "BOF"))));
        Assert.False(BoolValue(Ok(Get(tdrdClone, "EOF"))));
        Assert.Equal(3021, Fail(Method(tdrdClone, "Edit")).Number);
        Ok(Method(tdrdClone, "Close"));
        Ok(Method(tdrd, "Close"));

        // BUG-SMP-037 on SELECT dynaset: Bookmark after sibling Clone delete -> 3167 + 3021, and FindPrevious repositions cleanly.
        SelectRecordsetObject rsd = Recover<SelectRecordsetObject>(Ok(Method(rw, "OpenRecordset", "SELECT ID, S FROM TOle ORDER BY ID", 2)));
        Ok(Method(rsd, "MoveFirst"));
        Ok(Method(rsd, "MoveNext"));
        byte[] selBm = BytesValueOf(Ok(Get(rsd, "Bookmark")));
        SelectRecordsetObject rsdClone = Recover<SelectRecordsetObject>(Ok(Method(rsd, "Clone")));
        Ok(Method(rsd, "Delete"));
        Failure selDelBm = Fail(Put(rsdClone, "Bookmark", selBm));
        Assert.Equal(3167, selDelBm.Number);
        Assert.Equal("Record is deleted.", selDelBm.Description);
        Failure selNoCur = Fail(Get(Item(Recover<DispatchObject>(Ok(Get(rsdClone, "Fields"))), "ID"), "Value"));
        Assert.Equal(3021, selNoCur.Number);
        Ok(Method(rsdClone, "FindPrevious", "ID > 0"));
        Assert.False(BoolValue(Ok(Get(rsdClone, "NoMatch"))));
        // ID = 1 was deleted earlier via tdrd.Delete(), so ordinal 0 is ID = 2.
        Assert.Equal(2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsdClone, "Fields"))), "ID"), "Value"))));
        Ok(Method(rsdClone, "Close"));
        Ok(Method(rsd, "Close"));

        // BUG-HRV-022: FindFirst/FindNext/FindPrevious/FindLast on SELECT dynaset (2) & snapshot (4).
        foreach (int rsType in new[] { 2, 4 })
        {
            SelectRecordsetObject rsf = Recover<SelectRecordsetObject>(Ok(Method(rw, "OpenRecordset", "SELECT ID, K, V FROM TS ORDER BY ID", rsType)));
            DispatchObject rsfId = Item(Recover<DispatchObject>(Ok(Get(rsf, "Fields"))), "ID");

            Ok(Method(rsf, "FindFirst", "K = 'a'"));
            Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
            Assert.Equal(2, Int32Value(Ok(Get(rsfId, "Value"))));

            Ok(Method(rsf, "FindNext", "K = 'a'"));
            Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
            Assert.Equal(5, Int32Value(Ok(Get(rsfId, "Value"))));

            Ok(Method(rsf, "FindNext", "K = 'a'"));
            Assert.True(BoolValue(Ok(Get(rsf, "NoMatch"))));
            Assert.False(BoolValue(Ok(Get(rsf, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rsf, "EOF"))));
            Assert.Equal(5, Int32Value(Ok(Get(rsfId, "Value"))));

            Ok(Method(rsf, "FindPrevious", "K = 'a'"));
            Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
            Assert.Equal(2, Int32Value(Ok(Get(rsfId, "Value"))));

            Ok(Method(rsf, "FindLast", "K = 'b'"));
            Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
            Assert.Equal(3, Int32Value(Ok(Get(rsfId, "Value"))));

            Ok(Method(rsf, "FindPrevious", "K = 'b'"));
            Assert.False(BoolValue(Ok(Get(rsf, "NoMatch"))));
            Assert.Equal(1, Int32Value(Ok(Get(rsfId, "Value"))));

            Ok(Method(rsf, "FindPrevious", "K = 'b'"));
            Assert.True(BoolValue(Ok(Get(rsf, "NoMatch"))));
            Assert.False(BoolValue(Ok(Get(rsf, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rsf, "EOF"))));
            Assert.Equal(1, Int32Value(Ok(Get(rsfId, "Value"))));

            Ok(Method(rsf, "FindLast", "K = 'zzz'"));
            Assert.True(BoolValue(Ok(Get(rsf, "NoMatch"))));
            Assert.False(BoolValue(Ok(Get(rsf, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rsf, "EOF"))));
            Assert.Equal(5, Int32Value(Ok(Get(rsfId, "Value"))));

            Ok(Method(rsf, "Close"));
        }

        // BUG-HRV-017: UNION dbText column Size returns 255.
        SelectRecordsetObject rsUnion = Recover<SelectRecordsetObject>(Ok(Method(rw, "OpenRecordset", "SELECT K FROM TS UNION ALL SELECT S AS K FROM TOle", 4)));
        DispatchObject unionK = Item(Recover<DispatchObject>(Ok(Get(rsUnion, "Fields"))), "K");
        Assert.Equal(10, Int16Value(Ok(Get(unionK, "Type"))));
        Assert.Equal(255, Int32Value(Ok(Get(unionK, "Size"))));
        Ok(Method(rsUnion, "Close"));

        Ok(Method(rw, "Close"));
    }
}
