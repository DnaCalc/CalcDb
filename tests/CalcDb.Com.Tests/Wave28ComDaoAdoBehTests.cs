using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 28 COM DAO/ADO behavioral parity tests covering:
/// <list type="bullet">
/// <item><c>r-fix-wire-ado/create-param</c> (#1219-#1279) &amp; <c>r-fix-cursor-dao/updatable-members-rw</c>: snapshot/forward-only base-column <c>Field.DataUpdatable</c> and <c>Field.Attributes</c>.</item>
/// <item><c>r-cat-1/property-inputs</c> (#25, #77, #85, #90, #95) &amp; <c>r-dao-1b/property-append-all-types</c> (#93-#103, #115-#125): <c>CreateProperty</c> / <c>Properties.Append</c> validation, 64/65-char names, Binary/Ole values.</item>
/// <item><c>r-str-ado-act/ado-schema</c>, <c>r-oledb-odbc/schema-procedures-views</c>, &amp; <c>r-oledb-odbc/schema-others</c>: <c>OpenSchema</c>(22, 23, 30, 31).</item>
/// <item><c>r-q-ado-misc/async-flag-matrix</c> (#51): <c>Recordset.Open</c> with <c>adCmdTableDirect | adAsyncExecute</c> (528) synchronous <c>0x800A0BB9</c>.</item>
/// </list>
/// </summary>
[Collection(AdoAsyncHooksSuite.Name)]
public sealed unsafe class Wave28ComDaoAdoBehTests : IDisposable
{
    private const string FixWireAdoParamAccdb = "c11cacfe79c0a2f5c41128817ce06536dc31a145ef9dd7a1233d2cdbed5f652a";
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Dao1bRichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95";
    private const string StrAdoActAdo3Accdb = "64cd6881b60bf53773e28a4af30ef2063023c078713261ff8a23fc15bf50487a";
    private const string OledbOdbcAccdb = "db670a316a8bb69b6827d8670b76c3881f47a3b61d8399c2a320fddcf3301e40";
    private const string AdoMiscMainAccdb = "8ce44b486c3496e0903cdeae890bbe83fc1709ca82f353ca7c0175c34a91fbea";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA02_8000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD02_8000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _adoConnections = [];
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _adoConnections.Count - 1; i >= 0; i--)
        {
            _ = Method(_adoConnections[i], "Close");
        }
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        foreach (nint ptr in _held)
        {
            Marshal.Release(ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
        }
    }

    [Fact]
    public void Dao_snapshot_and_forwardonly_base_column_metadata_match_create_param()
    {
        // Replays r-fix-wire-ado/create-param #1214-#1281 (and r-fix-cursor-dao/updatable-members-rw #28-#41):
        // snapshot (4) and forward-only (8) cursors on a writable DB report DataUpdatable=False and exact fixed(1)/variable(2) Attributes.
        DatabaseObject db = OpenDao(FixWireAdoParamAccdb, readOnly: false);

        (string Column, int ExpectedAttributes)[] checks =
        [
            ("FByte", 1),
            ("FInt", 1),
            ("FLong", 1),
            ("FSingle", 1),
            ("FCurr", 1),
            ("FText", 2),
            ("FMemo", 2),
        ];

        foreach ((string col, int expectedAttrs) in checks)
        {
            SelectRecordsetObject snap = Recover<SelectRecordsetObject>(Ok(Method(
                db, "OpenRecordset", $"SELECT ID, {col} FROM W WHERE ID BETWEEN 100 AND 999 ORDER BY ID", 4)));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(snap, "Fields")));
            Assert.Equal((short)2, Int16Value(Ok(Get(flds, "Count"))));
            DispatchObject idFld = Item(flds, 0);
            DispatchObject valFld = Item(flds, 1);
            Assert.False(BoolValue(Ok(Get(idFld, "DataUpdatable"))));
            Assert.Equal(1, Int32Value(Ok(Get(idFld, "Attributes"))));
            Assert.False(BoolValue(Ok(Get(valFld, "DataUpdatable"))));
            Assert.Equal(expectedAttrs, Int32Value(Ok(Get(valFld, "Attributes"))));
            Ok(Method(snap, "Close"));
        }

        SelectRecordsetObject fwd = Recover<SelectRecordsetObject>(Ok(Method(
            db, "OpenRecordset", "SELECT ID, FText FROM W WHERE ID = 800", 8)));
        DispatchObject fwdFlds = Recover<DispatchObject>(Ok(Get(fwd, "Fields")));
        Assert.False(BoolValue(Ok(Get(Item(fwdFlds, 1), "DataUpdatable"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(fwdFlds, 1), "Attributes"))));
        Ok(Method(fwd, "Close"));
    }

    [Fact]
    public void Dao_create_property_inputs_and_binary_ole_values_match_oracle()
    {
        // Replays r-cat-1/property-inputs (#25, #77, #85, #90, #95) & r-dao-1b/property-append-all-types (#93-#103, #115-#125).
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject db = OpenDaoPath(path, readOnly: false);
        DispatchObject props = Recover<DispatchObject>(Ok(Get(db, "Properties")));

        // #25: 0-byte SafeArray for Binary/LongBinary fails 3385 from DAO.Property.
        AssertDaoError(
            Method(db, "CreateProperty", "VEmptyBinary", 11, Array.Empty<byte>()),
            3385,
            "DAO.Property",
            errorInfo: false,
            "User-defined properties do not support a Null value.");
        AssertDaoError(
            Method(db, "CreateProperty", "VEmptyBinary9", 9, Array.Empty<byte>()),
            3385,
            "DAO.Property",
            errorInfo: false,
            "User-defined properties do not support a Null value.");

        // #77: CreateProperty("", 10, "empty name") succeeds; Append fails 3386 with "Property 'Name' must be set before using this method."
        PropertyObject emptyNameProp = Recover<PropertyObject>(Ok(Method(db, "CreateProperty", "", 10, "empty name")));
        AssertDaoError(
            Method(props, "Append", emptyNameProp),
            3386,
            "DAO.Property",
            errorInfo: false,
            "Property 'Name' must be set before using this method.");

        // #85: CreateProperty("VBadType", 99, "x") fails 3259 from owner source (DAO.Database).
        AssertDaoError(
            Method(db, "CreateProperty", "VBadType", 99, "x"),
            3259,
            "DAO.Database",
            errorInfo: false,
            "Invalid field data type.");

        // #95: 65-character Name fails 3001 from owner source (DAO.Database).
        string name65 = new('m', 65);
        AssertDaoError(
            Method(db, "CreateProperty", name65, 10, "65"),
            3001,
            "DAO.Database",
            errorInfo: false,
            "Invalid argument.");

        // #90: 64-character Name succeeds and persists.
        string name64 = new('n', 64);
        PropertyObject prop64 = Recover<PropertyObject>(Ok(Method(db, "CreateProperty", name64, 10, "64")));
        Ok(Method(props, "Append", prop64));

        // r-dao-1b/property-append-all-types #93-#103 (dbBinary = 9) & #115-#125 (dbLongBinary = 11).
        PropertyObject apBin = Recover<PropertyObject>(Ok(Method(db, "CreateProperty", "AP_binary", 9, new byte[] { 1, 2, 3 })));
        AssertDaoError(Get(apBin, "Inherited"), 3219, "DAO.Property", errorInfo: false);
        Assert.Equal((short)9, Int16Value(Ok(Get(apBin, "Type"))));
        Assert.Equal([1, 2, 3], ByteArrayValue(Ok(Get(apBin, "Value"))));
        Ok(Method(props, "Append", apBin));
        Assert.False(BoolValue(Ok(Get(apBin, "Inherited"))));

        PropertyObject apLongBin = Recover<PropertyObject>(Ok(Method(db, "CreateProperty", "AP_longbinary", 11, new byte[] { 4, 5 })));
        AssertDaoError(Get(apLongBin, "Inherited"), 3219, "DAO.Property", errorInfo: false);
        Assert.Equal((short)11, Int16Value(Ok(Get(apLongBin, "Type"))));
        Assert.Equal([4, 5], ByteArrayValue(Ok(Get(apLongBin, "Value"))));
        Ok(Method(props, "Append", apLongBin));
        Assert.False(BoolValue(Ok(Get(apLongBin, "Inherited"))));

        Ok(Method(db, "Close"));

        // Reopen and verify all three persisted properties read back identically.
        DatabaseObject db2 = OpenDaoPath(path, readOnly: true);
        DispatchObject props2 = Recover<DispatchObject>(Ok(Get(db2, "Properties")));
        DispatchObject read64 = Item(props2, name64);
        Assert.Equal("64", TextValue(Ok(Get(read64, "Value"))));
        DispatchObject readBin = Item(props2, "AP_binary");
        Assert.Equal((short)9, Int16Value(Ok(Get(readBin, "Type"))));
        Assert.Equal([1, 2, 3], ByteArrayValue(Ok(Get(readBin, "Value"))));
        DispatchObject readLongBin = Item(props2, "AP_longbinary");
        Assert.Equal((short)11, Int16Value(Ok(Get(readLongBin, "Type"))));
        Assert.Equal([4, 5], ByteArrayValue(Ok(Get(readLongBin, "Value"))));
    }

    [Fact]
    public void Ado_open_schema_views_provider_types_keywords_and_literals_match_oracle()
    {
        // 1. r-str-ado-act/ado-schema (c90aa435f7.a1, ado3 #45-#57): OpenSchema(23) returns QEmpty + OpenSchema(22) 21-col/15-row provider types.
        AdoConnectionObject cnAdo3 = OpenAdo(StrAdoActAdo3Accdb);
        AdoRecordsetObject rsViewsAdo3 = Recover<AdoRecordsetObject>(Ok(Method(cnAdo3, "OpenSchema", 23)));
        Assert.Equal(1, Int32Value(Ok(Get(rsViewsAdo3, "State"))));
        DispatchObject vfAdo3 = Recover<DispatchObject>(Ok(Get(rsViewsAdo3, "Fields")));
        Assert.Equal(9, Int32Value(Ok(Get(vfAdo3, "Count"))));
        string[] expectedViewCols =
        [
            "TABLE_CATALOG", "TABLE_SCHEMA", "TABLE_NAME", "VIEW_DEFINITION",
            "CHECK_OPTION", "IS_UPDATABLE", "DESCRIPTION", "DATE_CREATED", "DATE_MODIFIED",
        ];
        int[] expectedViewTypes = [202, 202, 202, 203, 11, 11, 203, 7, 7];
        for (int i = 0; i < expectedViewCols.Length; i++)
        {
            DispatchObject col = Item(vfAdo3, i);
            Assert.Equal(expectedViewCols[i], TextValue(Ok(Get(col, "Name"))));
            Assert.Equal(expectedViewTypes[i], Int32Value(Ok(Get(col, "Type"))));
        }
        Assert.False(BoolValue(Ok(Get(rsViewsAdo3, "EOF"))));
        Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(rsViewsAdo3, "TABLE_CATALOG"))));
        Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(rsViewsAdo3, "TABLE_SCHEMA"))));
        Assert.Equal("QEmpty", TextValue(Ok(FieldValue(rsViewsAdo3, "TABLE_NAME"))));
        Assert.Contains("FROM K", TextValue(Ok(FieldValue(rsViewsAdo3, "VIEW_DEFINITION"))), StringComparison.Ordinal);
        Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(rsViewsAdo3, "CHECK_OPTION"))));
        Assert.True(BoolValue(Ok(FieldValue(rsViewsAdo3, "IS_UPDATABLE"))));
        Ok(Method(rsViewsAdo3, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rsViewsAdo3, "EOF"))));
        Ok(Method(rsViewsAdo3, "Close"));

        // Empty-view database returns 0 rows cleanly on OpenSchema(23).
        AdoConnectionObject cnEmpty = OpenAdo(Cat1EmptyAccdb);
        AdoRecordsetObject rsViewsEmpty = Recover<AdoRecordsetObject>(Ok(Method(cnEmpty, "OpenSchema", 23)));
        Assert.True(BoolValue(Ok(Get(rsViewsEmpty, "EOF"))));
        Ok(Method(rsViewsEmpty, "Close"));

        // Replays r-oledb-odbc/schema-procedures-views (#18-#24) on the actual OledbOdbcAccdb fixture:
        // parameterized queries (QMulti with Currency param, QParam) and QAction are skipped without rendering QMulti.
        AdoConnectionObject cnOledb = OpenAdo(OledbOdbcAccdb);
        AdoRecordsetObject rsViews = Recover<AdoRecordsetObject>(Ok(Method(cnOledb, "OpenSchema", 23)));
        List<(string Name, string Def, bool Updatable)> viewRows = [];
        while (!BoolValue(Ok(Get(rsViews, "EOF"))))
        {
            Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(rsViews, "TABLE_CATALOG"))));
            Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(rsViews, "TABLE_SCHEMA"))));
            Assert.Equal(VarType.Null, ResultVarType(Ok(FieldValue(rsViews, "CHECK_OPTION"))));
            viewRows.Add((
                TextValue(Ok(FieldValue(rsViews, "TABLE_NAME"))),
                TextValue(Ok(FieldValue(rsViews, "VIEW_DEFINITION"))),
                BoolValue(Ok(FieldValue(rsViews, "IS_UPDATABLE")))));
            Ok(Method(rsViews, "MoveNext"));
        }
        Ok(Method(rsViews, "Close"));
        Assert.Equal(2, viewRows.Count);
        Assert.Equal("QEmpty", viewRows[0].Name);
        Assert.Contains("FROM Items", viewRows[0].Def, StringComparison.Ordinal);
        Assert.True(viewRows[0].Updatable);
        Assert.Equal("QSel", viewRows[1].Name);
        Assert.Contains("ORDER BY ID", viewRows[1].Def, StringComparison.Ordinal);
        Assert.True(viewRows[1].Updatable);

        // OpenSchema(22) ProviderTypes: 21 columns including IS_FIXEDLENGTH, 15 rows.
        AdoRecordsetObject rsProv = Recover<AdoRecordsetObject>(Ok(Method(cnAdo3, "OpenSchema", 22)));
        DispatchObject pf = Recover<DispatchObject>(Ok(Get(rsProv, "Fields")));
        Assert.Equal(21, Int32Value(Ok(Get(pf, "Count"))));
        Assert.Equal("TYPE_NAME", TextValue(Ok(Get(Item(pf, 0), "Name"))));
        Assert.Equal(202, Int32Value(Ok(Get(Item(pf, 0), "Type"))));
        Assert.Equal("IS_FIXEDLENGTH", TextValue(Ok(Get(Item(pf, 20), "Name"))));
        Assert.Equal(11, Int32Value(Ok(Get(Item(pf, 20), "Type"))));

        List<(string Name, int DataType, double Size, bool IsLong, bool BestMatch, bool IsFixed)> provRows = [];
        while (!BoolValue(Ok(Get(rsProv, "EOF"))))
        {
            string typeName = TextValue(Ok(FieldValue(rsProv, "TYPE_NAME")));
            int dataType = Int32Value(Ok(FieldValue(rsProv, "DATA_TYPE")));
            double colSize = DoubleValue(Ok(FieldValue(rsProv, "COLUMN_SIZE")));
            bool isLong = BoolValue(Ok(FieldValue(rsProv, "IS_LONG")));
            bool bestMatch = BoolValue(Ok(FieldValue(rsProv, "BEST_MATCH")));
            bool isFixed = BoolValue(Ok(FieldValue(rsProv, "IS_FIXEDLENGTH")));
            if (typeName == "Decimal")
            {
                Assert.Equal((short)0, Int16Value(Ok(FieldValue(rsProv, "MINIMUM_SCALE"))));
                Assert.Equal((short)28, Int16Value(Ok(FieldValue(rsProv, "MAXIMUM_SCALE"))));
                Assert.Equal("precision,scale", TextValue(Ok(FieldValue(rsProv, "CREATE_PARAMS"))));
            }
            provRows.Add((typeName, dataType, colSize, isLong, bestMatch, isFixed));
            Ok(Method(rsProv, "MoveNext"));
        }
        Ok(Method(rsProv, "Close"));
        Assert.Equal(15, provRows.Count);
        Assert.Equal(("Short", 2, 5.0, false, true, true), provRows[0]);
        Assert.Equal(("LongText", 130, 536870910.0, true, false, false), provRows[12]);
        Assert.Equal(("Decimal", 131, 28.0, false, true, true), provRows[14]);

        // 2. r-oledb-odbc/schema-others (#18-#32): OpenSchema(30) DBInfoKeywords & OpenSchema(31) DBInfoLiterals.
        AdoRecordsetObject rsKw = Recover<AdoRecordsetObject>(Ok(Method(cnAdo3, "OpenSchema", 30)));
        DispatchObject kwf = Recover<DispatchObject>(Ok(Get(rsKw, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(kwf, "Count"))));
        Assert.Equal("Keyword", TextValue(Ok(Get(Item(kwf, 0), "Name"))));
        Assert.Equal(200, Int32Value(Ok(Get(Item(kwf, 0), "Type"))));
        List<string> keywords = [];
        while (!BoolValue(Ok(Get(rsKw, "EOF"))))
        {
            keywords.Add(TextValue(Ok(FieldValue(rsKw, "Keyword"))));
            Ok(Method(rsKw, "MoveNext"));
        }
        Ok(Method(rsKw, "Close"));
        Assert.Equal(67, keywords.Count);
        Assert.Equal("AdminDB", keywords[0]);
        Assert.Equal("YesNo", keywords[^1]);

        AdoRecordsetObject rsLit = Recover<AdoRecordsetObject>(Ok(Method(cnAdo3, "OpenSchema", 31)));
        DispatchObject lf = Recover<DispatchObject>(Ok(Get(rsLit, "Fields")));
        Assert.Equal(7, Int32Value(Ok(Get(lf, "Count"))));
        Assert.Equal("LiteralName", TextValue(Ok(Get(Item(lf, 0), "Name"))));
        Assert.Equal("Literal", TextValue(Ok(Get(Item(lf, 4), "Name"))));
        Assert.Equal(19, Int32Value(Ok(Get(Item(lf, 4), "Type"))));
        Assert.Equal("Maxlen", TextValue(Ok(Get(Item(lf, 6), "Name"))));
        Assert.Equal(19, Int32Value(Ok(Get(Item(lf, 6), "Type"))));

        List<(string Name, uint Literal, bool Supported, uint Maxlen)> literals = [];
        while (!BoolValue(Ok(Get(rsLit, "EOF"))))
        {
            literals.Add((
                TextValue(Ok(FieldValue(rsLit, "LiteralName"))),
                UInt32Value(Ok(FieldValue(rsLit, "Literal"))),
                BoolValue(Ok(FieldValue(rsLit, "Supported"))),
                UInt32Value(Ok(FieldValue(rsLit, "Maxlen")))));
            Ok(Method(rsLit, "MoveNext"));
        }
        Ok(Method(rsLit, "Close"));
        Assert.Equal(16, literals.Count);
        Assert.Equal(("BINARY_LITERAL", 1u, true, 255u), literals[0]);
        Assert.Equal(("TEXT_COMMAND", 18u, true, uint.MaxValue), literals[13]);
        Assert.Equal(("QUOTE_SUFFIX", 28u, true, 3u), literals[15]);
    }

    [Fact]
    public void Ado_cmdtabledirect_async_conflict_and_wave28_open_guards()
    {
        // Replays r-q-ado-misc/async-flag-matrix #51-#57: adCmdTableDirect | adAsyncExecute (528) fails 0x800A0BB9 synchronously.
        AdoConnectionObject cn = OpenAdo(AdoMiscMainAccdb);
        AdoRecordsetObject rtd = CreateAdoRecordset();
        CallResult openRes = Method(rtd, "Open", "K", cn, 1, 1, 528);
        Failure fail = Fail(openRes);
        Assert.Equal(FailureKind.Ado, fail.Kind);
        Assert.Equal(unchecked((int)0x800A0BB9), fail.Scode);
        Assert.Equal("ADODB.Recordset", fail.Source);
        Assert.Equal(0, Int32Value(Ok(Get(rtd, "State"))));
        Assert.Equal(0, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(cn, "Errors"))), "Count"))));

        // r-q62-ready-gate/ado-async-and-open-schema-edges-accdb: OpenSchema(6) and OpenSchema(19) are now built.
        AdoRecordsetObject rsSchema6 = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 6)));
        Assert.Equal(1, Int32Value(Ok(Get(rsSchema6, "State"))));
        Ok(Method(rsSchema6, "Close"));
        AdoRecordsetObject rsSchema19 = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 19)));
        Assert.Equal(1, Int32Value(Ok(Get(rsSchema19, "State"))));
        Ok(Method(rsSchema19, "Close"));

        AdoRecordsetObject rsKwGuard = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 30)));
        AssertNotModelled(Get(Item(Recover<DispatchObject>(Ok(Get(rsKwGuard, "Fields"))), 0), "ActualSize"), "NotModelled.AdoFieldActualSizeExtendedType");
        Ok(Method(rsKwGuard, "Close"));

        // r-q67-ready-gate/ado-provider-async-and-errors-accdb (de045d3da9.a1 calls 200-203):
        // adCmdText | adAsyncExecute | adExecuteNoRecords (145) runs asynchronously: returns null Recordset and State 5 -> 1.
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope asyncGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            CallResult asyncExec = Method(cn, "Execute", "UPDATE K SET L = L WHERE ID <= 2", null, 145);
            Assert.Null(asyncExec.Failure);
            Assert.True(asyncExec.HasScalar && (VarType)asyncExec.Scalar.Vt == VarType.Dispatch && asyncExec.Scalar.Pointer == 0);
            Assert.Equal(5, Int32Value(Ok(Get(cn, "State"))));
            asyncGate.Release();
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Int32Value(Ok(Get(cn, "State"))) == 5 && sw.ElapsedMilliseconds < 5_000)
        {
            Thread.Sleep(15);
        }
        Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));

        // Parameterless Crosstab QueryDef.Parameters.Count == 0 (r-cat-1/querydefs 7[3].7.count,
        // r-cat-1b/qd-sql-change-type-tracking #45) and Crosstab QueryDef.Fields.Count == 6 (r-dao-1b/querydef-fields-members).
        DatabaseObject daoRich = OpenDao(Dao1bRichAccdb, readOnly: true);
        DispatchObject qdefs = Recover<DispatchObject>(Ok(Get(daoRich, "QueryDefs")));
        QueryDefObject qCross = Recover<QueryDefObject>(Ok(Get(qdefs, "Item", "QCross")));
        DispatchObject qCrossParams = Recover<DispatchObject>(Ok(Get(qCross, "Parameters")));
        Assert.Equal((short)0, Int16Value(Ok(Get(qCrossParams, "Count"))));
        DispatchObject qCrossFields = Recover<DispatchObject>(Ok(Get(qCross, "Fields")));
        Assert.Equal((short)6, Int16Value(Ok(Get(qCrossFields, "Count"))));
    }

    private DBEngineObject OpenEngine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private DatabaseObject OpenDao(string sha256, bool readOnly) =>
        OpenDaoPath(CopyFixture(sha256, ".accdb"), readOnly);

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        Ok(DatabaseObject.Open(OpenEngine().Engine.DefaultWorkspace, path, exclusive: false, readOnly: readOnly, out DatabaseObject? db));
        Assert.NotNull(db);
        _databases.Add(db!);
        return db!;
    }

    private AdoConnectionObject OpenAdo(string sha256) => OpenAdoPath(CopyFixture(sha256, ".accdb"));

    private AdoConnectionObject OpenAdoPath(string path)
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};"));
        _adoConnections.Add(cn);
        return cn;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoRecordsetObject>(ptr);
    }

    private string CopyFixture(string sha256, string extension)
    {
        string path = TempPath(extension);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return path;
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w28-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
        return path;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("CalcDb.slnx not found");
    }

    private DispatchObject Item(DispatchObject coll, object key) =>
        Recover<DispatchObject>(Ok(Get(coll, "Item", key)));

    private CallResult FieldValue(DispatchObject owner, string name) =>
        Get(Item(Recover<DispatchObject>(Ok(Get(owner, "Fields"))), name), "Value");

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case byte[] bytes:
                nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
                if (bytes.Length > 0)
                {
                    bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
                }
                OwnedVariant ov = OwnedVariant.TakeArray(psa, VarType.UI1);
                _ownedVariants.Add(ov);
                *cell = *ov.Pointer;
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static uint UInt32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.UI4, (VarType)v.Vt);
        uint val = unchecked((uint)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static double DoubleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R8, (VarType)v.Vt);
        double val = v.Double;
        result.ReleaseUntaken();
        return val;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return val;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }

    private static byte[] ByteArrayValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
        (int lower, int count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        byte[] copy = countSpan(v.Pointer, shape[0].lower, shape[0].count);
        result.ReleaseUntaken();
        return copy;

        static byte[] countSpan(nint psa, int lower, int count) =>
            count == 0 ? [] : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(psa, lower), count).ToArray();
    }

    private static VarType ResultVarType(CallResult result) =>
        (VarType)(result.HasScalar ? result.Scalar.Vt : result.Value!.Pointer->Vt);

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description);
    }

    private static void AssertDaoError(CallResult result, int number, string expectedSource, bool errorInfo, string? expectedDescription = null)
    {
        Assert.NotNull(result.Failure);
        Assert.True(result.Failure!.Kind == FailureKind.Dao, $"Expected Dao {number}, got {result.Failure.Kind}: {result.Failure.Description}");
        Assert.Equal(number, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        Assert.Equal(errorInfo, result.Failure.PublishesErrorInfo);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, result.Failure.Description);
        }
    }
}
