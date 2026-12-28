using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordObject = CalcDb.Com.Ado.RecordObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using AdoxColumnObject = CalcDb.Com.Ado.AdoxColumnObject;
using CalcDb.Catalog;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 214 Track 1 (CP67 Phase B closures &amp; <see cref="QuerySql"/> saved-query migration):
/// <list type="bullet">
///   <item><c>evidence/r-q114-engine-edges/querydef-complex-shapes-accdb</c> (<c>e2b8846bfb.a1</c>):
///     <see cref="QuerySql.Render"/>, <see cref="SchemaCatalogMetadata"/>, and ADO <c>OpenSchema(adSchemaViews)</c>
///     render all <c>r-q114</c> saved-query shapes identically to ACE 16.</item>
///   <item><c>evidence/r-ado-1b-keep/errors-by-route</c> (<c>f116125f64.a1</c> calls 15..118) &amp;
///     <c>evidence/r-q67-ready-gate/ado-provider-async-and-errors-accdb</c> (<c>de045d3da9.a1</c> call 117):
///     all 5 failed duplicate-key (3022) insert routes (<c>Connection.Execute</c>, <c>Command.Execute</c>,
///     <c>Recordset.Open</c>, keyset <c>AddNew/Update</c>, client batch <c>AddNew/UpdateBatch</c>) advance
///     <c>table[T].AutoNumber</c> from 7 to 12 (<c>0x0C</c>) and PK <c>UniqueEntryCount</c> from 7 to 12,
///     while succeeding <c>Recordset.Open</c> action SQL remains refused without mutating data or AutoNumber.</item>
///   <item><c>evidence/r-ado-stream-record-adox/ado-record-and-mspersist-edges-accdb</c> (<c>0aa3112f59.a1</c> seq 20):
///     <c>ADODB.Record.Open(missingPath)</c> <c>0x80040E19</c> publishes <c>IErrorInfo</c> with
///     <c>GetGUID = S_OK (IID_IRow)</c>, <c>GetDescription = S_OK</c>, and
///     <c>GetSource / GetHelpFile / GetHelpContext = 0x80040E41 (DB_E_NOLOCALE)</c>.</item>
///   <item><c>evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb</c>
///     (<c>86a16034a8.a1</c> seq 58 &amp; seq 226): live <c>Columns.Append</c> with pre-append <c>Default</c>
///     (<c>0x80040E21</c>) and in-use <c>Tables.Delete</c> (<c>0x80040E40</c>, ACE 3211) emit absent
///     <c>EXCEPINFO.HelpFile</c> (<c>null</c>, not empty <c>""</c>) and absent <c>IErrorInfo</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave214Cp67ClosuresTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;
    private const string Ado1bMainFixture = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7"; // inputs/r-ado-1b-main.accdb
    private static readonly Guid IidRow = new("0C733AB1-2A1C-11CE-ADE5-00AA0044773D");

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint dwReserved, out nint pperrinfo);

    [Fact]
    public void ErrorsByRoute_all_5_failed_insert_routes_advance_TableT_AutoNumber_from_7_to_12()
    {
        string dbPath = CopyFixture(Ado1bMainFixture, ".accdb");

        // Verify initial TableDef state on r-ado-1b-main.accdb: AutoNumber == 7, PK UniqueEntryCount == 7.
        (uint initAuto, uint initPkCount) = ReadTableTCounts(dbPath);
        Assert.Equal(7u, initAuto);
        Assert.Equal(7u, initPkCount);

        AdoConnectionObject cn = OpenAceConnection(dbPath);

        // Route 1 (call 15): Connection.Execute("INSERT INTO T (Code) VALUES ('a1')", Missing, 129) -> 3022 (AutoNumber 7 -> 8).
        Assert.Equal(unchecked((int)0x80004005), Fail(Method(cn, "Execute", "INSERT INTO T (Code) VALUES ('a1')", Missing(), 129)).Scode);

        // Route 2 (call 26): Command.Execute(..., 129) -> 3022 (AutoNumber 8 -> 9).
        AdoCommandObject cmd = CreateAdoCommand();
        Ok(Put(cmd, "ActiveConnection", cn));
        Ok(Put(cmd, "CommandText", "INSERT INTO T (Code) VALUES ('a1')"));
        Ok(Put(cmd, "CommandType", 1));
        Assert.Equal(unchecked((int)0x80004005), Fail(Method(cmd, "Execute", Missing(), Missing(), 129)).Scode);

        // Route 3 (call 34): Recordset.Open("INSERT INTO T (Code) VALUES ('a1')", cn, 0, 1, 1) -> 3022 (AutoNumber 9 -> 10).
        AdoRecordsetObject ro = CreateAdoRecordset();
        Assert.Equal(unchecked((int)0x80004005), Fail(Method(ro, "Open", "INSERT INTO T (Code) VALUES ('a1')", cn, 0, 1, 1)).Scode);
        Assert.Equal(0, Int32Value(Ok(Get(ro, "State"))));

        // Succeeding action SQL in Recordset.Open MUST remain refused with zero AutoNumber / row mutation.
        AdoRecordsetObject roOk = CreateAdoRecordset();
        Failure notModelled = Fail(Method(roOk, "Open", "INSERT INTO T (Code) VALUES ('w214_unrecorded_ok')", cn, 0, 1, 1));
        Assert.Equal(FailureKind.NotModelled, notModelled.Kind);
        Assert.Contains("NotModelled.AdoRecordsetOpenAction", notModelled.Description, StringComparison.Ordinal);

        // Explicit AutoNumber assignment in Recordset.Open MUST remain refused with zero AutoNumber / page-0 mutation.
        AdoRecordsetObject roExp = CreateAdoRecordset();
        Failure expAutoRefusal = Fail(Method(roExp, "Open", "INSERT INTO T (ID, Code) VALUES (99, 'a1')", cn, 0, 1, 1));
        Assert.Equal(FailureKind.NotModelled, expAutoRefusal.Kind);
        Assert.Contains("NotModelled.AdoRecordsetOpenAction", expAutoRefusal.Description, StringComparison.Ordinal);

        // Route 4 (calls 48-57): Server Keyset AddNew + Value("a1") + Update -> 3022 (AutoNumber 10 -> 11), CancelUpdate.
        AdoRecordsetObject rk = CreateAdoRecordset();
        Ok(Put(rk, "CursorLocation", 2));
        Ok(Method(rk, "Open", "SELECT ID, Code, L, S FROM T ORDER BY ID", cn, 1, 3, 1));
        DispatchObject kf = Recover<DispatchObject>(Ok(Get(rk, "Fields")));
        DispatchObject kc = Recover<DispatchObject>(Ok(Get(kf, "Item", "Code")));
        Ok(Method(rk, "AddNew"));
        Ok(Put(kc, "Value", "a1"));
        Assert.Equal(unchecked((int)0x80040E21), Fail(Method(rk, "Update")).Scode);
        Ok(Method(rk, "CancelUpdate"));
        Ok(Method(rk, "Close"));

        // Route 5 (calls 74-77): Client Batch AddNew + Value("a1") + Update + UpdateBatch(3) -> 3022 (AutoNumber 11 -> 12).
        AdoRecordsetObject rb = CreateAdoRecordset();
        Ok(Put(rb, "CursorLocation", 3));
        Ok(Method(rb, "Open", "SELECT ID, Code, L, S FROM T ORDER BY ID", cn, 3, 4, 1));
        DispatchObject bf = Recover<DispatchObject>(Ok(Get(rb, "Fields")));
        DispatchObject bc = Recover<DispatchObject>(Ok(Get(bf, "Item", "Code")));
        Ok(Method(rb, "AddNew"));
        Ok(Put(bc, "Value", "a1"));
        Ok(Method(rb, "Update"));
        Assert.Equal(unchecked((int)0x80004005), Fail(Method(rb, "UpdateBatch", 3)).Scode);
        Ok(Method(rb, "Close"));

        Ok(Method(cn, "Close"));

        // Sealed ACE 16 evidence (f116125f64.a1 & de045d3da9.a1 --diff): page 42 offset 20 (AutoNumber) 07 -> 0c (12),
        // offset 67 (PK UniqueEntryCount) 07 -> 0c (12).
        (uint finalAuto, uint finalPkCount) = ReadTableTCounts(dbPath);
        Assert.Equal(12u, finalAuto);
        Assert.Equal(12u, finalPkCount);
    }

    [Fact]
    public void AdoRecord_Open_missing_file_publishes_IErrorInfo_with_DB_E_NOLOCALE_getters()
    {
        nint recPtr;
        Assert.Equal(HResults.S_OK, AdoRecordObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &recPtr));
        try
        {
            AdoRecordObject rec = ComObject.Recover<AdoRecordObject>(recPtr);
            string missingUrl = TempPath(".nonexistent");

            Failure failure = Fail(Method(rec, "Open", missingUrl));
            Assert.Equal(unchecked((int)0x80040E19), failure.Scode);
            Assert.True(failure.NullExcepSource);
            Assert.True(failure.PublishesErrorInfo);
            Assert.Equal(IidRow, failure.ErrorInfoIid);
            Assert.Equal(unchecked((int)0x80040E41), failure.ErrorInfoMissingGetterHResult);

            // Publish through ErrorPublication.ToExcepInfo (same path as IDispatch::Invoke) and verify both
            // EXCEPINFO and the raw COM IErrorInfo getter HRESULTs match 0aa3112f59.a1 seq 20.
            _ = ErrorPublication.SetRawErrorInfo(0);
            ExcepInfo excep = default;
            int invokeHr = ErrorPublication.ToExcepInfo(failure, &excep);
            try
            {
                Assert.Equal(HResults.DISP_E_EXCEPTION, invokeHr);
                Assert.Equal(unchecked((int)0x80040E19), excep.Scode);
                Assert.Equal(0, excep.Source);
                Assert.Equal(0, excep.HelpFile);
                Assert.Equal(0u, excep.HelpContext);
                Assert.Equal(
                    "Object or data matching the name, range, or selection criteria was not found within the scope of this operation.",
                    Bstrs.Chars(excep.Description).ToString());

                Assert.Equal(HResults.S_OK, GetErrorInfo(0, out nint errInfo));
                Assert.NotEqual(0, errInfo);
                try
                {
                    nint** vt = (nint**)errInfo;
                    Guid guid = default;
                    int hrGuid = ((delegate* unmanaged<nint, Guid*, int>)(*vt)[3])(errInfo, &guid);
                    Assert.Equal(HResults.S_OK, hrGuid);
                    Assert.Equal(IidRow, guid);

                    nint src = 1;
                    int hrSrc = ((delegate* unmanaged<nint, nint*, int>)(*vt)[4])(errInfo, &src);
                    Assert.Equal(unchecked((int)0x80040E41), hrSrc);
                    Assert.Equal(0, src);

                    nint desc = 0;
                    int hrDesc = ((delegate* unmanaged<nint, nint*, int>)(*vt)[5])(errInfo, &desc);
                    Assert.Equal(HResults.S_OK, hrDesc);
                    Assert.NotEqual(0, desc);
                    try
                    {
                        Assert.Equal(
                            "Object or data matching the name, range, or selection criteria was not found within the scope of this operation.",
                            Bstrs.Chars(desc).ToString());
                    }
                    finally
                    {
                        Bstrs.Free(desc);
                    }

                    nint helpFile = 1;
                    int hrHelpFile = ((delegate* unmanaged<nint, nint*, int>)(*vt)[6])(errInfo, &helpFile);
                    Assert.Equal(unchecked((int)0x80040E41), hrHelpFile);
                    Assert.Equal(0, helpFile);

                    uint helpCtx = 1;
                    int hrHelpCtx = ((delegate* unmanaged<nint, uint*, int>)(*vt)[7])(errInfo, &helpCtx);
                    Assert.Equal(unchecked((int)0x80040E41), hrHelpCtx);
                    Assert.Equal(0u, helpCtx);
                }
                finally
                {
                    _ = ((delegate* unmanaged<nint, uint>)(*(nint**)errInfo)[2])(errInfo);
                }
            }
            finally
            {
                Bstrs.Free(excep.Source);
                Bstrs.Free(excep.Description);
                Bstrs.Free(excep.HelpFile);
            }
        }
        finally
        {
            _ = ((delegate* unmanaged<nint, uint>)(*(nint**)recPtr)[2])(recPtr);
        }
    }

    [Fact]
    public void Adox_live_append_default_and_inuse_delete_emit_absent_helpFile_and_no_IErrorInfo()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE ChildT (CID LONG CONSTRAINT PK_ChildT PRIMARY KEY, Label TEXT(20))", DbFailOnError));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        nint catPtr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &catPtr));
        nint colPtr;
        Assert.Equal(HResults.S_OK, AdoxColumnObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &colPtr));
        try
        {
            AdoxCatalogObject cat = ComObject.Recover<AdoxCatalogObject>(catPtr);
            AdoxColumnObject colDef = ComObject.Recover<AdoxColumnObject>(colPtr);

            Ok(Put(cat, "ActiveConnection", cn));
            DispatchObject tbls = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
            DispatchObject tChild = Recover<DispatchObject>(Ok(Get(tbls, "Item", "ChildT")));
            DispatchObject cCols = Recover<DispatchObject>(Ok(Get(tChild, "Columns")));

            // 86a16034a8.a1 seq 58: live Columns.Append with pre-append Default -> 0x80040E21, HelpFile null, IErrorInfo absent.
            Ok(Put(colDef, "Name", "ColDef"));
            Ok(Put(colDef, "Type", 3));
            Ok(Put(colDef, "Attributes", 2));
            Ok(Put(colDef, "ParentCatalog", cat));
            DispatchObject cdProps = Recover<DispatchObject>(Ok(Get(colDef, "Properties")));
            DispatchObject cdDef = Recover<DispatchObject>(Ok(Get(cdProps, "Item", "Default")));
            Ok(Put(cdDef, "Value", "42"));

            Failure appendFail = Fail(Method(cCols, "Append", colDef));
            Assert.Equal(unchecked((int)0x80040E21), appendFail.Scode);
            Assert.Null(appendFail.HelpFile);
            Assert.Equal(5000000, appendFail.HelpContext);
            Assert.False(appendFail.PublishesErrorInfo);
            VerifyAbsentHelpFileAndErrorInfo(appendFail, unchecked((int)0x80040E21), 5000000u);

            // 86a16034a8.a1 seq 226: Tables.Delete on table held open by a Recordset -> 0x80040E40 (ACE 3211), HelpFile null, IErrorInfo absent.
            AdoRecordsetObject rsHold = CreateAdoRecordset();
            Ok(Method(rsHold, "Open", "ChildT", cn, 1, 3, 2));
            Failure delFail = Fail(Method(tbls, "Delete", "ChildT"));
            Assert.Equal(unchecked((int)0x80040E40), delFail.Scode);
            Assert.Null(delFail.HelpFile);
            Assert.Equal(5003009, delFail.HelpContext);
            Assert.False(delFail.PublishesErrorInfo);
            VerifyAbsentHelpFileAndErrorInfo(delFail, unchecked((int)0x80040E40), 5003009u);

            Ok(Method(rsHold, "Close"));
            Ok(Method(cn, "Close"));
        }
        finally
        {
            _ = ((delegate* unmanaged<nint, uint>)(*(nint**)colPtr)[2])(colPtr);
            _ = ((delegate* unmanaged<nint, uint>)(*(nint**)catPtr)[2])(catPtr);
        }
    }

    [Fact]
    public void Rq114_saved_queries_expose_through_SchemaCatalogMetadata_and_ADO_OpenSchema_Views()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(dbPath);
        Ok(Method(db, "Execute", "CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, G LONG, V LONG)", DbFailOnError));
        Ok(Method(db, "Execute", "CREATE TABLE T2 (ID LONG CONSTRAINT PK_T2 PRIMARY KEY, B LONG)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO T1 VALUES (1, 10, 5)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO T2 VALUES (1, 99)", DbFailOnError));
        Ok(Method(db, "CreateQueryDef", "QMixedStarExpr", "SELECT *, ID + 1 AS X FROM T1"));
        Ok(Method(db, "CreateQueryDef", "QJoinedUpd", "UPDATE T1 INNER JOIN T2 ON T1.ID = T2.ID SET T1.V = T2.B WHERE T2.B > 10"));
        Ok(Method(db, "CreateQueryDef", "QUnionParams", "PARAMETERS [p1] LONG; SELECT ID, V FROM T1 WHERE V > [p1] UNION SELECT ID, B FROM T2 WHERE B > [p1]"));
        Ok(Method(db, "Close"));

        // Verify ADO OpenSchema(adSchemaViews = 23) exposes updatable r-q114 SELECT view QMixedStarExpr with exact QuerySql.Render text.
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 1);
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 23)));
        var views = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fName = Recover<DispatchObject>(Ok(Get(flds, "Item", "TABLE_NAME")));
        DispatchObject fDef = Recover<DispatchObject>(Ok(Get(flds, "Item", "VIEW_DEFINITION")));
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            views[TextValue(Ok(Get(fName, "Value")))] = TextValue(Ok(Get(fDef, "Value")));
            Ok(Method(rs, "MoveNext"));
        }
        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));

        Assert.Equal("SELECT ID + 1 AS X, *\r\nFROM T1;\r\n", views["QMixedStarExpr"]);
        Assert.DoesNotContain("QJoinedUpd", views.Keys);
        Assert.DoesNotContain("QUnionParams", views.Keys);

        // Add non-updatable r-q114 SELECT queries and verify ComSqlDatabase.SavedSelectSql view expansion + QuerySql.Render.
        DatabaseObject db2 = OpenDaoPath(dbPath);
        Ok(Method(db2, "CreateQueryDef", "QMixedStarWhere", "SELECT T1.*, * FROM T1 WHERE ID > 0"));
        Ok(Method(db2, "CreateQueryDef", "QSubqJoined", "SELECT s.ID, T2.B FROM (SELECT ID FROM T1 WHERE V > 0) AS s INNER JOIN T2 ON s.ID = T2.ID"));
        Ok(Method(db2, "CreateQueryDef", "QJoinedUpdLeft", "UPDATE T1 LEFT JOIN T2 ON T1.ID = T2.ID SET T1.V = 99 WHERE T2.B IS NULL"));
        Ok(Method(db2, "Close"));

        AdoConnectionObject cn2 = OpenAceConnection(dbPath, mode: 1);
        AdoRecordsetObject rsSubq = Recover<AdoRecordsetObject>(Ok(Method(cn2, "Execute", "SELECT ID, B FROM QSubqJoined", Missing(), 1)));
        DispatchObject sf = Recover<DispatchObject>(Ok(Get(rsSubq, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(sf, "Item", 0))), "Value"))));
        Assert.Equal(99, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(sf, "Item", 1))), "Value"))));
        Ok(Method(rsSubq, "Close"));
        Ok(Method(cn2, "Close"));

        // Verify QuerySql.Render directly renders all 6 persisted r-q114 shapes from disk identically to ACE 16.
        byte[] bytes = File.ReadAllBytes(dbPath);
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        var source = new ImagePageSource(bytes, d.PageSize);
        var cache = new PageCache(source, 1, d.PageSize, 64);
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, d, source.PageCount, out CatalogFailure? catFail);
        Assert.True(catalog is not null, catFail?.ToString());
        QueryCatalog? queries = QueryCatalog.Read(cache, d, catalog!, source.PageCount, out string? qFail);
        Assert.True(queries is not null, qFail);
        Assert.Equal(
            "SELECT ID + 1 AS X, *\r\nFROM T1;\r\n",
            QuerySql.Render(Assert.Single(queries!.Queries, q => q.Name == "QMixedStarExpr")).Text);
        Assert.Equal(
            "SELECT T1.*, *\r\nFROM T1\r\nWHERE ID > 0;\r\n",
            QuerySql.Render(Assert.Single(queries.Queries, q => q.Name == "QMixedStarWhere")).Text);
        Assert.Equal(
            "SELECT s.ID, T2.B\r\nFROM (SELECT ID FROM T1 WHERE V > 0)  AS s INNER JOIN T2 ON s.ID = T2.ID;\r\n",
            QuerySql.Render(Assert.Single(queries.Queries, q => q.Name == "QSubqJoined")).Text);
        Assert.Equal(
            "UPDATE T1 INNER JOIN T2 ON T1.ID = T2.ID SET T1.V = T2.B\r\nWHERE T2.B > 10;\r\n",
            QuerySql.Render(Assert.Single(queries.Queries, q => q.Name == "QJoinedUpd")).Text);
        Assert.Equal(
            "UPDATE T1 LEFT JOIN T2 ON T1.ID = T2.ID SET T1.V = 99\r\nWHERE T2.B IS NULL;\r\n",
            QuerySql.Render(Assert.Single(queries.Queries, q => q.Name == "QJoinedUpdLeft")).Text);
        Assert.Equal(
            "PARAMETERS [p1] Long;\r\nSELECT ID, V FROM T1 WHERE V > [p1] UNION SELECT ID, B FROM T2 WHERE B > [p1];\r\n",
            QuerySql.Render(Assert.Single(queries.Queries, q => q.Name == "QUnionParams")).Text);
    }

    private static void VerifyAbsentHelpFileAndErrorInfo(Failure failure, int expectedScode, uint expectedHelpContext)
    {
        _ = ErrorPublication.SetRawErrorInfo(0);
        ExcepInfo excep = default;
        int hr = ErrorPublication.ToExcepInfo(failure, &excep);
        try
        {
            Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
            Assert.Equal(expectedScode, excep.Scode);
            Assert.Equal(0, excep.HelpFile);
            Assert.Equal(expectedHelpContext, excep.HelpContext);
            Assert.Equal(HResults.S_FALSE, GetErrorInfo(0, out nint errInfo));
            Assert.Equal(0, errInfo);
        }
        finally
        {
            Bstrs.Free(excep.Source);
            Bstrs.Free(excep.Description);
            Bstrs.Free(excep.HelpFile);
        }
    }

    private static (uint AutoNumber, uint PkUniqueEntryCount) ReadTableTCounts(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        var source = new ImagePageSource(bytes, d.PageSize);
        var cache = new PageCache(source, 1, d.PageSize, 64);
        CatalogSnapshot? catalog = CatalogBootstrap.Open(cache, d, source.PageCount, out CatalogFailure? catFail);
        Assert.True(catalog is not null, catFail?.ToString());
        CatalogEntry entry = Assert.Single(catalog!.Entries, e => e.Type == 1 && string.Equals(e.Name, "T", StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView? view = TableDefSegmentView.Open(
            (uint)entry.Id,
            p =>
            {
                using PagePin? pin = cache.Pin(p).Pin;
                return pin?.Bytes.ToArray();
            },
            d,
            (int)source.PageCount,
            out string? segFail);
        Assert.True(view is not null, segFail);
        TableDefinition? table = TableDefDecoder.Decode(view!, (uint)entry.Id, d, out string? tFail);
        Assert.True(table is not null, tFail);
        return (table!.AutoNumber, table.PhysicalIndexes[0].UniqueEntryCount);
    }
}
