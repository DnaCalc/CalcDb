using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Catalog;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 117 Track 1 regression tests for:
/// <list type="bullet">
///   <item>Bundle 1 (<c>BUG-CRB-065</c>, <c>W-05/growth-structural-closure</c>, <c>W-09</c>, <c>R-TXN-1</c>,
///     <c>R-ADO-1 ADO-TXN/ADO-BATCH/ADO-PERSIST/ADO-DISCONNECT</c>): overlay-aware <see cref="PageAllocator.ExtentOf"/>
///     across <see cref="ComSqlDatabase"/>, <see cref="AdoOpenSession"/>, <see cref="KeysetRowSource"/>, and
///     <see cref="ClientRowBuffer"/>; persisted client <c>Recordset</c> reconnect, connection switching, and honest
///     <c>NotModelled.AdoDisconnect</c>; and <see cref="AdoBulk"/> <c>GetRows</c>/<c>GetString</c>
///     <c>Connection.Errors</c> propagation on deferred post-row-0 <c>WHERE</c> provider errors.</item>
///   <item>Bundle 2 (<c>BUG-CRB-067</c>, <c>W-06/host-extension</c>, <c>II-02 §§3–4</c>, <c>II-10 §§24–26</c>,
///     <c>F-93</c>, <c>F-94</c>, <c>T-INT-35/36</c>, <c>T-EXPR-53..56</c>, <c>R-UDF-1</c>): live <c>CreateTypeLib2</c>
///     <c>ITypeInfo</c> import for exact <see cref="OptionalDefaultValue"/> COM <c>VarType</c> preservation and
///     <c>DeclaredType</c> coercion on <c>ByRef</c> optional defaults, <c>[lcid]</c>/<c>[retval]</c> parameter name
///     indexing, and <c>IDispatch**</c>/<c>IUnknown**</c> / dual-interface <c>ByRef</c> indirection depth.</item>
/// </list>
/// </summary>
public sealed unsafe partial class Wave117AdoExtentReconnectHostTests : ComManagedTestBase
{
    private static CallResult CallWithRawCell(DispatchObject target, string member, InvokeKind kind, params nint[] cells)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        var argPtrs = new nint[decl.Parameters.Count];
        for (int i = 0; i < cells.Length && i < argPtrs.Length; i++)
        {
            argPtrs[i] = cells[i];
        }
        return target.Run(decl, argPtrs);
    }

    private static uint ReleaseCom(nint ptr) => ptr == 0 ? 0 : ((delegate* unmanaged<nint, uint>)(*(nint**)ptr)[2])(ptr);

    private static uint AddRefCom(nint ptr) => ptr == 0 ? 0 : ((delegate* unmanaged<nint, uint>)(*(nint**)ptr)[1])(ptr);

    private string CreateWideTableDb(string prefix)
    {
        string path = TempPath($"{prefix}.accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE BigRows (ID LONG CONSTRAINT PK_BigRows PRIMARY KEY, Payload TEXT(250), Tag TEXT(40))", 128));
        Ok(Method(db, "Execute", "INSERT INTO BigRows VALUES (1, 'seed-1', 'init')", 128));
        Ok(Method(db, "Close"));
        return path;
    }

    // -------------------------------------------------------------------------
    // Bundle 1.1 (BUG-CRB-065): Overlay-aware PageAllocator.ExtentOf across local ADO paths
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb065_Ado_BeginTrans_grown_overlay_pages_are_visible_to_Sql_Keyset_and_ClientBatch_before_CommitTrans()
    {
        string path = CreateWideTableDb("w117_extent_ado");
        AdoConnectionObject cn = OpenAceConnection(path, mode: 3);
        bool inTxn = false;
        try
        {
            ulong committedExtent = cn.OpenSession!.PageCount;

            // Open a server Keyset cursor BEFORE BeginTrans to verify live reader reopens when overlay grows.
            AdoRecordsetObject rsKeyBefore = CreateAdoRecordset();
            Ok(Method(rsKeyBefore, "Open", "SELECT ID, Payload, Tag FROM BigRows ORDER BY ID", cn, 1, 3, 1));

            Ok(Method(cn, "BeginTrans"));
            inTxn = true;

            // Also open a server Keyset cursor INSIDE BeginTrans (same PrivateOverlay instance will grow!).
            AdoRecordsetObject rsKeyInside = CreateAdoRecordset();
            Ok(Method(rsKeyInside, "Open", "SELECT ID, Payload, Tag FROM BigRows ORDER BY ID", cn, 1, 3, 1));

            // Insert enough wide rows inside BeginTrans to force allocation of new data pages in PrivateOverlay.
            string wide = new('X', 240);
            for (int id = 2; id <= 40; id++)
            {
                Ok(Method(cn, "Execute", $"INSERT INTO BigRows VALUES ({id}, '{wide}', 'txn-{id}')"));
            }

            ulong grownExtent = cn.OpenSession!.PageCount;
            Assert.True(grownExtent > committedExtent, $"Expected PrivateOverlay to grow extent ({grownExtent} > {committedExtent}).");
            Assert.Equal(grownExtent, cn.OpenSession.Sql.PageCount);

            // 1. Local SQL SELECT via Recordset.Open sees all 40 rows including the tail on newly grown overlay pages.
            AdoRecordsetObject rsSql = CreateAdoRecordset();
            Ok(Method(rsSql, "Open", "SELECT COUNT(*) AS C FROM BigRows", cn, 0, 1, 1));
            DispatchObject fCount = Recover<DispatchObject>(Ok(Get(rsSql, "Fields")));
            Assert.Equal(40, Int32Value(Ok(Get(Item(fCount, "C"), "Value"))));
            Ok(Method(rsSql, "Close"));

            // 2. Local SQL UPDATE and DELETE target rows living on newly grown overlay pages before CommitTrans.
            Ok(Method(cn, "Execute", "UPDATE BigRows SET Tag = 'updated-tail' WHERE ID = 40"));
            Ok(Method(cn, "Execute", "DELETE FROM BigRows WHERE ID = 39"));

            AdoRecordsetObject rsTail = CreateAdoRecordset();
            Ok(Method(rsTail, "Open", "SELECT ID, Tag FROM BigRows WHERE ID >= 38 ORDER BY ID", cn, 0, 1, 1));
            DispatchObject fTail = Recover<DispatchObject>(Ok(Get(rsTail, "Fields")));
            Assert.Equal(38, Int32Value(Ok(Get(Item(fTail, "ID"), "Value"))));
            Assert.Equal("txn-38", TextValue(Ok(Get(Item(fTail, "Tag"), "Value"))));
            Ok(Method(rsTail, "MoveNext"));
            Assert.Equal(40, Int32Value(Ok(Get(Item(fTail, "ID"), "Value"))));
            Assert.Equal("updated-tail", TextValue(Ok(Get(Item(fTail, "Tag"), "Value"))));
            Ok(Method(rsTail, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(rsTail, "EOF"))));
            Ok(Method(rsTail, "Close"));

            // 3. KeysetRowSource AddNew+Update inside the SAME BeginTrans allocates onto grown overlay pages and reads back.
            DispatchObject fKeyInside = Recover<DispatchObject>(Ok(Get(rsKeyInside, "Fields")));
            for (int id = 41; id <= 55; id++)
            {
                Ok(Method(rsKeyInside, "AddNew"));
                Ok(Put(Item(fKeyInside, "ID"), "Value", id));
                Ok(Put(Item(fKeyInside, "Payload"), "Value", wide));
                Ok(Put(Item(fKeyInside, "Tag"), "Value", $"keyset-{id}"));
                Ok(Method(rsKeyInside, "Update"));
            }
            Assert.Equal(55, Int32Value(Ok(Get(Item(fKeyInside, "ID"), "Value"))));
            Assert.Equal("keyset-55", TextValue(Ok(Get(Item(fKeyInside, "Tag"), "Value"))));

            // Pre-transaction Keyset cursor can also insert onto the grown overlay and read back cleanly.
            DispatchObject fKeyBefore = Recover<DispatchObject>(Ok(Get(rsKeyBefore, "Fields")));
            Ok(Method(rsKeyBefore, "AddNew"));
            Ok(Put(Item(fKeyBefore, "ID"), "Value", 56));
            Ok(Put(Item(fKeyBefore, "Payload"), "Value", wide));
            Ok(Put(Item(fKeyBefore, "Tag"), "Value", "keyset-before-56"));
            Ok(Method(rsKeyBefore, "Update"));
            Assert.Equal("keyset-before-56", TextValue(Ok(Get(Item(fKeyBefore, "Tag"), "Value"))));

            // 4. ClientRowBuffer (3,3,4) open, Resync, and UpdateBatch over grown overlay pages before CommitTrans.
            AdoRecordsetObject rsClient = CreateAdoRecordset();
            Ok(Put(rsClient, "CursorLocation", 3));
            Ok(Method(rsClient, "Open", "SELECT ID, Payload, Tag FROM BigRows WHERE ID >= 54 ORDER BY ID", cn, 3, 4, 1));
            Assert.Equal(3, Int32Value(Ok(Get(rsClient, "RecordCount")))); // IDs 54, 55, 56
            DispatchObject fClient = Recover<DispatchObject>(Ok(Get(rsClient, "Fields")));
            Ok(Method(rsClient, "MoveLast"));
            Assert.Equal(56, Int32Value(Ok(Get(Item(fClient, "ID"), "Value"))));
            Ok(Put(Item(fClient, "Tag"), "Value", "client-updated-56"));
            Ok(Method(rsClient, "Update"));

            // External same-connection SQL UPDATE on row 56 inside the same txn, then Resync(1, 1) sees UnderlyingValue.
            Ok(Method(cn, "Execute", "UPDATE BigRows SET Tag = 'sql-concurrent-56' WHERE ID = 56"));
            Ok(Method(rsClient, "Resync", 1, 1));
            Assert.Equal("sql-concurrent-56", TextValue(Ok(Get(Item(fClient, "Tag"), "UnderlyingValue"))));
            Assert.Equal("client-updated-56", TextValue(Ok(Get(Item(fClient, "Tag"), "Value"))));

            // Resync(1, 2) refreshes row 56 to clean; then AddNew row 57 + UpdateBatch(3) inserts onto the grown overlay page.
            Ok(Method(rsClient, "Resync", 1, 2));
            Assert.Equal("sql-concurrent-56", TextValue(Ok(Get(Item(fClient, "Tag"), "Value"))));
            Ok(Method(rsClient, "AddNew"));
            Ok(Put(Item(fClient, "ID"), "Value", 57));
            Ok(Put(Item(fClient, "Payload"), "Value", wide));
            Ok(Put(Item(fClient, "Tag"), "Value", "batch-inserted-57"));
            Ok(Method(rsClient, "Update"));
            Ok(Method(rsClient, "UpdateBatch", 3));

            Ok(Method(rsClient, "Close"));
            Ok(Method(rsKeyInside, "Close"));
            Ok(Method(rsKeyBefore, "Close"));
            Ok(Method(cn, "CommitTrans"));
            inTxn = false;

            // Verify committed values persisted cleanly after CommitTrans (both row 56 and batch-inserted row 57).
            AdoRecordsetObject rsVerify = CreateAdoRecordset();
            Ok(Method(rsVerify, "Open", "SELECT ID, Tag FROM BigRows WHERE ID >= 56 ORDER BY ID", cn, 0, 1, 1));
            DispatchObject fVerify = Recover<DispatchObject>(Ok(Get(rsVerify, "Fields")));
            Assert.Equal(56, Int32Value(Ok(Get(Item(fVerify, "ID"), "Value"))));
            Assert.Equal("sql-concurrent-56", TextValue(Ok(Get(Item(fVerify, "Tag"), "Value"))));
            Ok(Method(rsVerify, "MoveNext"));
            Assert.Equal(57, Int32Value(Ok(Get(Item(fVerify, "ID"), "Value"))));
            Assert.Equal("batch-inserted-57", TextValue(Ok(Get(Item(fVerify, "Tag"), "Value"))));
            Ok(Method(rsVerify, "Close"));
        }
        finally
        {
            if (inTxn)
            {
                _ = Method(cn, "RollbackTrans");
            }
            Ok(Method(cn, "Close"));
        }
    }

    private sealed class BaseExtentOnlyHost(ISqlSessionHost inner, ulong fixedBaseExtent) : ISqlSessionHost
    {
        public CatalogSnapshot Catalog => inner.Catalog;
        public FormatDescriptor Format => inner.Format;
        public PageCache Cache => inner.Cache;
        public ulong PageCount => fixedBaseExtent;
        public bool ReadOnly => inner.ReadOnly;
        public TransactionCoordinator Transactions => inner.Transactions;
        public QueryCatalog? Queries => inner.Queries;
        public ExpressionContext CreateExpressionContext(ExpressionUse use) => inner.CreateExpressionContext(use);
        public TableDefinition? Definition(CatalogEntry entry, out string? failure) => inner.Definition(entry, out failure);
        public TableEditContext? EditContext(CatalogEntry entry, out string? failure) => inner.EditContext(entry, out failure);
        public SchemaWriter? OpenSchemaWriter(out string? failure) => inner.OpenSchemaWriter(out failure);
        public void SqlSchemaPublished(ulong extentPages) => inner.SqlSchemaPublished(extentPages);
        public IReadOnlyList<Relationship>? Relationships(out string? failure) => inner.Relationships(out failure);
        public bool IsTableInUse(string tableName) => inner.IsTableInUse(tableName);
    }

    [Fact]
    public void BugCrb065_ComSqlDatabase_computes_live_overlay_extent_even_when_host_PageCount_is_base_extent()
    {
        string path = CreateWideTableDb("w117_comsqldb_extent");
        AdoConnectionObject cn = OpenAceConnection(path, mode: 3);
        try
        {
            ulong baseExtent = cn.OpenSession!.PageCount;
            Ok(Method(cn, "BeginTrans"));

            string wide = new('Z', 240);
            for (int id = 2; id <= 35; id++)
            {
                Ok(Method(cn, "Execute", $"INSERT INTO BigRows VALUES ({id}, '{wide}', 'base-{id}')"));
            }

            ulong expectedGrown = cn.OpenSession.PageCount;
            Assert.True(expectedGrown > baseExtent);

            using var wrapped = new ComSqlDatabase(new BaseExtentOnlyHost(cn.OpenSession, baseExtent));
            Assert.Equal(expectedGrown, wrapped.PageCount);

            TableDefinition table = wrapped.Table("BigRows")!;
            using RowReader? reader = wrapped.OpenRows(table, out string? openFail);
            Assert.Null(openFail);
            Assert.NotNull(reader);

            int seen = 0;
            RowId? prev = null;
            while (reader!.Scan.Next(prev) is { } next)
            {
                seen++;
                prev = next;
            }
            Assert.Equal(35, seen);

            Ok(Method(cn, "RollbackTrans"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.2 (BUG-CRB-065): Persisted client Recordset reconnect, connection switching & disconnect refusal
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(0, ".adtg")]
    [InlineData(1, ".xml")]
    public void BugCrb065_Persisted_client_Recordset_reconnect_binds_for_edit_and_Resync_and_switching_connections_targets_new_session(
        int persistFormat,
        string ext)
    {
        string db1Path = TempPath($"w117_reconn1_{persistFormat}.accdb");
        string db2Path = TempPath($"w117_reconn2_{persistFormat}.accdb");
        string persistPath = TempPath($"w117_reconn_{persistFormat}{ext}");

        DatabaseObject initDb = CreateDaoDatabase(db1Path, DbVersion120);
        Ok(Method(initDb, "Execute", "CREATE TABLE Items (ID COUNTER CONSTRAINT PK_Items PRIMARY KEY, Label TEXT(40))", 128));
        Ok(Method(initDb, "Execute", "INSERT INTO Items (Label) VALUES ('one')", 128));
        Ok(Method(initDb, "Execute", "INSERT INTO Items (Label) VALUES ('two')", 128));
        Ok(Method(initDb, "Close"));

        // Create db2 independently with preceding Padding tables so Items has a distinct physical FirstPage/RowId layout
        // from db1 (verifying cached StoredRowId invalidation on connection switch), plus ItemsAlt for Unique Table roundtrip.
        DatabaseObject initDb2 = CreateDaoDatabase(db2Path, DbVersion120);
        Ok(Method(initDb2, "Execute", "CREATE TABLE Padding1 (P LONG, Body TEXT(250))", 128));
        Ok(Method(initDb2, "Execute", "CREATE TABLE Padding2 (P LONG, Body TEXT(250))", 128));
        Ok(Method(initDb2, "Execute", "CREATE TABLE Items (ID COUNTER CONSTRAINT PK_Items PRIMARY KEY, Label TEXT(40))", 128));
        Ok(Method(initDb2, "Execute", "INSERT INTO Items (Label) VALUES ('one-db2')", 128));
        Ok(Method(initDb2, "Execute", "INSERT INTO Items (Label) VALUES ('two-db2')", 128));
        Ok(Method(initDb2, "Execute", "CREATE TABLE ItemsAlt (ID COUNTER CONSTRAINT PK_ItemsAlt PRIMARY KEY, Label TEXT(40))", 128));
        Ok(Method(initDb2, "Execute", "INSERT INTO ItemsAlt (Label) VALUES ('one-alt')", 128));
        Ok(Method(initDb2, "Execute", "INSERT INTO ItemsAlt (Label) VALUES ('two-alt')", 128));
        Ok(Method(initDb2, "Close"));

        AdoConnectionObject cn1 = OpenAceConnection(db1Path, mode: 3);
        AdoConnectionObject cn2 = OpenAceConnection(db2Path, mode: 3);
        try
        {
            // Save a live client batch Recordset to ADTG/XML.
            AdoRecordsetObject rsSave = CreateAdoRecordset();
            Ok(Put(rsSave, "CursorLocation", 3));
            Ok(Method(rsSave, "Open", "SELECT ID, Label FROM Items ORDER BY ID", cn1, 3, 4, 1));
            Ok(Method(rsSave, "Save", persistPath, persistFormat));
            Ok(Method(rsSave, "Close"));

            // Reopen disconnected from ADTG/XML (r-ado-1b/persist-reconnect-adtg & persist-reconnect-xml #37).
            AdoRecordsetObject rs = CreateAdoRecordset();
            Ok(Method(rs, "Open", persistPath, Missing(), 3, 4, 256));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));

            // Reconnect to cn1 (r-ado-1b/persist-reconnect-adtg #41, persist-reconnect-xml #41).
            Ok(PutRef(rs, "ActiveConnection", cn1));

            // 1. Editing after reconnect uses live bound column metadata (AutoNumber put fails 0x80040E21 FieldCannotBeUpdated,
            //    not NotModelled.AdoDisconnectedPersistedEdit, and Label put stages cleanly).
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Failure autoFail = Fail(Put(Item(flds, "ID"), "Value", 99));
            Assert.Equal(unchecked((int)0x80040E21), autoFail.Scode);

            // 2. Resync BEFORE UpdateBatch targets cn1.OpenSession (not NotModelled.AdoDisconnectedResync!).
            Ok(Method(cn1, "Execute", "UPDATE Items SET Label = 'one-db1-external' WHERE ID = 1"));
            Ok(Method(rs, "Resync", 1, 2));
            Assert.Equal("one-db1-external", TextValue(Ok(Get(Item(flds, "Label"), "Value"))));

            // Edit + UpdateBatch(3) writes to cn1.
            Ok(Put(Item(flds, "Label"), "Value", "one-updated-on-cn1"));
            Ok(Method(rs, "Update"));
            Ok(Method(rs, "UpdateBatch", 3));

            // 3. Switch ActiveConnection to cn2, then close cn1 so stale cn1.OpenSession is dead!
            Ok(PutRef(rs, "ActiveConnection", cn2));
            Ok(Method(cn1, "Close"));
            Assert.Equal(1, Int32Value(Ok(Get(rs, "State")))); // Still open because unregistered from cn1.

            // Resync on cn2 sees db2's distinct physical Items row ('one-db2'), NOT stale db1 StoredRowId or 'one-updated-on-cn1'!
            Ok(Method(rs, "Resync", 1, 2));
            Assert.Equal("one-db2", TextValue(Ok(Get(Item(flds, "Label"), "Value"))));

            // Switching Unique Table to "ItemsAlt" rebinds & clears StoredRowId; clearing Unique Table back to ""
            // rebinds back to persisted table "Items" (Gate 4 Major #1 & #2).
            DispatchObject rsProps = Recover<DispatchObject>(Ok(Get(rs, "Properties")));
            DispatchObject utProp = Recover<DispatchObject>(Ok(Get(rsProps, "Item", "Unique Table")));
            Ok(Put(utProp, "Value", "ItemsAlt"));
            Ok(Method(rs, "Resync", 1, 2));
            Assert.Equal("one-alt", TextValue(Ok(Get(Item(flds, "Label"), "Value"))));
            Ok(Put(utProp, "Value", ""));
            Ok(Method(rs, "Resync", 1, 2));
            Assert.Equal("one-db2", TextValue(Ok(Get(Item(flds, "Label"), "Value"))));

            // Edit + UpdateBatch(3) writes to cn2 (not stale closed cn1!).
            Ok(Put(Item(flds, "Label"), "Value", "one-updated-on-cn2"));
            Ok(Method(rs, "Update"));
            Ok(Method(rs, "UpdateBatch", 3));
            Ok(Method(rs, "Close"));

            // Verify db2 received 'one-updated-on-cn2' while db1 retained 'one-updated-on-cn1'.
            AdoRecordsetObject rsCheck2 = CreateAdoRecordset();
            Ok(Method(rsCheck2, "Open", "SELECT Label FROM Items WHERE ID = 1", cn2, 0, 1, 1));
            DispatchObject fCheck2 = Recover<DispatchObject>(Ok(Get(rsCheck2, "Fields")));
            Assert.Equal("one-updated-on-cn2", TextValue(Ok(Get(Item(fCheck2, "Label"), "Value"))));
            Ok(Method(rsCheck2, "Close"));

            AdoConnectionObject cn1Check = OpenAceConnection(db1Path, mode: 1);
            try
            {
                AdoRecordsetObject rsCheck1 = CreateAdoRecordset();
                Ok(Method(rsCheck1, "Open", "SELECT Label FROM Items WHERE ID = 1", cn1Check, 0, 1, 1));
                DispatchObject fCheck1 = Recover<DispatchObject>(Ok(Get(rsCheck1, "Fields")));
                Assert.Equal("one-updated-on-cn1", TextValue(Ok(Get(Item(fCheck1, "Label"), "Value"))));
                Ok(Method(rsCheck1, "Close"));
            }
            finally
            {
                Ok(Method(cn1Check, "Close"));
            }
        }
        finally
        {
            if (Int32Value(Ok(Get(cn1, "State"))) != 0)
            {
                Ok(Method(cn1, "Close"));
            }
            if (Int32Value(Ok(Get(cn2, "State"))) != 0)
            {
                Ok(Method(cn2, "Close"));
            }
        }
    }

    [Fact]
    public void BugCrb065_Set_ActiveConnection_Nothing_on_open_client_Recordset_refuses_honestly_as_NotModelled_AdoDisconnect()
    {
        string path = CreateWideTableDb("w117_disconnect_refusal");
        AdoConnectionObject cn = OpenAceConnection(path, mode: 3);
        try
        {
            NativeVariant nullDisp = new() { Vt = (ushort)VarType.Dispatch, Pointer = 0 };

            // Client cursor: unrecorded disconnect refuses E_NOTIMPL (NotModelled.AdoDisconnect), NOT 0x800A0E79 ObjectOpen.
            AdoRecordsetObject rsClient = CreateAdoRecordset();
            Ok(Put(rsClient, "CursorLocation", 3));
            Ok(Method(rsClient, "Open", "SELECT ID, Tag FROM BigRows ORDER BY ID", cn, 3, 4, 1));
            Failure clientFail = Fail(CallWithRawCell(rsClient, "ActiveConnection", InvokeKind.PropertyPutRef, (nint)(&nullDisp)));
            Assert.Equal(HResults.E_NOTIMPL, clientFail.Scode);
            Assert.Contains("NotModelled.AdoDisconnect", clientFail.Description ?? "", StringComparison.Ordinal);
            Ok(Method(rsClient, "Close"));

            // Server cursor: still refuses 0x800A0E79 ObjectOpen.
            AdoRecordsetObject rsServer = CreateAdoRecordset();
            Ok(Method(rsServer, "Open", "SELECT ID, Tag FROM BigRows ORDER BY ID", cn, 0, 1, 1));
            Failure serverFail = Fail(CallWithRawCell(rsServer, "ActiveConnection", InvokeKind.PropertyPutRef, (nint)(&nullDisp)));
            Assert.Equal(unchecked((int)0x800A0E79), serverFail.Scode);
            Ok(Method(rsServer, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.3 (BUG-CRB-065): AdoBulk.GetRows / GetString Connection.Errors propagation
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb065_AdoBulk_GetRows_and_GetString_populate_Connection_Errors_on_deferred_post_row_0_WHERE_error()
    {
        string path = TempPath("w117_bulk_errors.accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE DivRows (ID LONG CONSTRAINT PK_DivRows PRIMARY KEY, D LONG)", 128));
        Ok(Method(db, "Execute", "INSERT INTO DivRows VALUES (1, 2)", 128));
        Ok(Method(db, "Execute", "INSERT INTO DivRows VALUES (2, 0)", 128));
        Ok(Method(db, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path, mode: 3);
        try
        {
            const string sql = "SELECT ID, D FROM DivRows WHERE (10 \\ D) > 0";

            // 1. Unknown-count ForwardOnly (2, 0, 1): GetRows(-1) hits div-by-zero on row 1 and populates Connection.Errors.
            AdoRecordsetObject rsFwd1 = CreateAdoRecordset();
            Ok(Method(rsFwd1, "Open", sql, cn, 0, 1, 1));
            Failure grFwdFail = Fail(Method(rsFwd1, "GetRows", -1));
            Assert.Equal(unchecked((int)0x80004005), grFwdFail.Scode);
            Assert.Equal(1, ConnectionErrorCount(cn));
            Ok(Method(rsFwd1, "Close"));

            // 2. Known-count Server Static (2, 3, 1): GetRows(-1) hits deferred seek error on row 1 and populates Connection.Errors.
            ClearConnectionErrors(cn);
            AdoRecordsetObject rsStatic = CreateAdoRecordset();
            Ok(Method(rsStatic, "Open", sql, cn, 3, 1, 1));
            Failure grStaticFail = Fail(Method(rsStatic, "GetRows", -1));
            Assert.Equal(unchecked((int)0x80004005), grStaticFail.Scode);
            Assert.Equal(1, ConnectionErrorCount(cn));
            Ok(Method(rsStatic, "Close"));

            // 3. GetString on ForwardOnly (2, 0, 1) hits div-by-zero on row 1 and populates Connection.Errors.
            ClearConnectionErrors(cn);
            AdoRecordsetObject rsFwd2 = CreateAdoRecordset();
            Ok(Method(rsFwd2, "Open", sql, cn, 0, 1, 1));
            Failure gsFail = Fail(Method(rsFwd2, "GetString", 2, -1));
            Assert.Equal(unchecked((int)0x80004005), gsFail.Scode);
            Assert.Equal(1, ConnectionErrorCount(cn));
            Ok(Method(rsFwd2, "Close"));
        }
        finally
        {
            Ok(Method(cn, "Close"));
        }
    }

    private int ConnectionErrorCount(AdoConnectionObject cn)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        return Int32Value(Ok(Get(errs, "Count")));
    }

    private void ClearConnectionErrors(AdoConnectionObject cn)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Ok(Method(errs, "Clear"));
    }

    // -------------------------------------------------------------------------
    // Bundle 2 (BUG-CRB-067): Live ITypeInfo import for [lcid] names, IDispatch**/IUnknown** depth,
    //                         and exact OptionalDefaultValue COM VarType + ByRef DeclaredType coercion
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb067_ComDispatchTypeInfoImporter_imports_lcid_names_object_pointer_depths_and_exact_optional_defaults_end_to_end()
    {
        using var tlb = Wave117TypeLib.Create();
        var hostCom = new Wave117DispatchHost(tlb.TypeInfo);
        nint dispatch = 0;
        Assert.Equal(HResults.S_OK, hostCom.Publish(ComIids.IDispatch, &dispatch));
        try
        {
            using var registry = new HostFunctionRegistry();
            IReadOnlyList<FunctionDescriptor> registered = ComDispatchTypeInfoImporter.ImportAndRegister(
                registry,
                dispatch,
                new ComDispatchImportOptions
                {
                    ProviderIdentity = "Wave117.ComHost",
                    SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
                });

            // 1. [lcid] preceding regular parameters does NOT shift parameter names (works whether GetNames retains or omits [lcid]).
            FunctionDescriptor lcidDesc = Assert.Single(registered, d => d.CanonicalName == "WithLcid");
            Assert.Equal(2, lcidDesc.ArgumentContracts.Count);
            Assert.Equal("firstArg", lcidDesc.ArgumentContracts[0].Name);
            Assert.Equal("secondArg", lcidDesc.ArgumentContracts[1].Name);
            var lcidMeta = Assert.IsType<ComDispatchMemberMetadata>(lcidDesc.RetainedTypeMetadata);
            Assert.Equal(["firstArg", "secondArg"], lcidMeta.ParameterNames);

            // 2. IDispatch* / IUnknown* / ICustom* stay ByVal while IDispatch** / IUnknown** / ICustom** import as ByRef.
            FunctionDescriptor objDesc = Assert.Single(registered, d => d.CanonicalName == "ObjectPointers");
            Assert.Equal(6, objDesc.ArgumentContracts.Count);
            Assert.Equal(VarType.Dispatch, objDesc.ArgumentContracts[0].DeclaredType);
            Assert.Equal(ArgumentDirection.ByVal, objDesc.ArgumentContracts[0].Direction); // [in] IDispatch*
            Assert.Equal(VarType.Dispatch, objDesc.ArgumentContracts[1].DeclaredType);
            Assert.Equal(ArgumentDirection.ByRef, objDesc.ArgumentContracts[1].Direction); // [in, out] IDispatch**
            Assert.Equal(VarType.Unknown, objDesc.ArgumentContracts[2].DeclaredType);
            Assert.Equal(ArgumentDirection.ByVal, objDesc.ArgumentContracts[2].Direction); // [in] IUnknown*
            Assert.Equal(VarType.Unknown, objDesc.ArgumentContracts[3].DeclaredType);
            Assert.Equal(ArgumentDirection.ByRef, objDesc.ArgumentContracts[3].Direction); // [in, out] IUnknown**
            Assert.Equal(VarType.Dispatch, objDesc.ArgumentContracts[4].DeclaredType);
            Assert.Equal(ArgumentDirection.ByVal, objDesc.ArgumentContracts[4].Direction); // [in] IWave117Sub*
            Assert.Equal(VarType.Dispatch, objDesc.ArgumentContracts[5].DeclaredType);
            Assert.Equal(ArgumentDirection.ByRef, objDesc.ArgumentContracts[5].Direction); // [in, out] IWave117Sub**

            // 3. Exact COM VarType preservation on PARAMDESCEX.varDefaultValue + DeclaredType coercion on ByRef optionals.
            FunctionDescriptor defDesc = Assert.Single(registered, d => d.CanonicalName == "ExactDefaults");
            Assert.Equal(5, defDesc.ArgumentContracts.Count);
            Assert.Equal(OptionalDefaultValue.FromCurrency(123_456L), defDesc.ArgumentContracts[0].DefaultValue);
            Assert.Equal(OptionalDefaultValue.FromDate(-0.5), defDesc.ArgumentContracts[1].DefaultValue);
            Assert.Equal(OptionalDefaultValue.FromBstrBytes(System.Text.Encoding.Unicode.GetBytes("hi")), defDesc.ArgumentContracts[2].DefaultValue);
            Assert.Equal(ArgumentDirection.ByRef, defDesc.ArgumentContracts[3].Direction);
            Assert.Equal(VarType.Currency, defDesc.ArgumentContracts[3].DeclaredType);
            Assert.Equal(ArgumentDirection.ByRef, defDesc.ArgumentContracts[4].Direction);
            Assert.Equal(VarType.R8, defDesc.ArgumentContracts[4].DeclaredType);

            // Invoke ExactDefaults() with ALL optional arguments omitted through real IDispatch::Invoke!
            var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(
                [.. registered.Select(d => d.PolicyCapabilityIdentity)]));
            using var scope = new HostOperationScope();
            using HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
                defDesc,
                registry,
                publisher,
                scope,
                [],
                HostExpressionRoute.OptInDnaHost,
                1033);

            Assert.True(outcome.Succeeded, outcome.Failure?.ToString());
            Assert.NotNull(outcome.Value);
            Assert.Equal(VarType.I4, outcome.Value!.Type);
            Assert.Equal(1, unchecked((int)outcome.Value.Pointer->Int64));

            // Verify every argument the COM IDispatch::Invoke callee received!
            Assert.Equal(5, hostCom.LastReceivedVts.Length);
            Assert.Equal(VarType.Currency, hostCom.LastReceivedVts[0]);
            Assert.Equal(123_456L, hostCom.LastReceivedCy0);
            Assert.Equal(VarType.Date, hostCom.LastReceivedVts[1]);
            Assert.Equal(BitConverter.DoubleToInt64Bits(-0.5), hostCom.LastReceivedDateBits1);
            Assert.Equal(VarType.Bstr, hostCom.LastReceivedVts[2]);
            Assert.Equal(System.Text.Encoding.Unicode.GetBytes("hi"), hostCom.LastReceivedBstrBytes2);
            Assert.Equal(VarType.Currency | VarType.ByRef, hostCom.LastReceivedVts[3]);
            Assert.Equal(100_000L, hostCom.LastReceivedByRefCy3); // I4 default 10 coerced to CURRENCY* 10.0000!
            Assert.Equal(VarType.R8 | VarType.ByRef, hostCom.LastReceivedVts[4]);
            Assert.Equal(BitConverter.DoubleToInt64Bits(5.0), hostCom.LastReceivedByRefDblBits4); // I4 default 5 coerced to double* 5.0!
        }
        finally
        {
            _ = Marshal.Release(dispatch);
        }
    }

    [Fact]
    public void BugCrb067_ComDispatchTypeInfoImporter_handles_GetNames_omitting_lcid_and_exotic_default_variants()
    {
        using var syntheticTi = new SyntheticTypeInfo();
        IReadOnlyList<ImportedComDispatchMember> members = ComDispatchTypeInfoImporter.ImportFromTypeInfo(
            syntheticTi.Pointer,
            new ComDispatchImportOptions
            {
                ProviderIdentity = "Wave117.SyntheticTi",
                SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            });

        // 1. GetNames omitting [lcid] and [retval] maps logicalIndex + 1 without shifting.
        ImportedComDispatchMember lcidMember = Assert.Single(members, m => m.CanonicalName == "WithLcidOmitted");
        Assert.Equal(2, lcidMember.ArgumentContracts.Length);
        Assert.Equal("firstArg", lcidMember.ArgumentContracts[0].Name);
        Assert.Equal("secondArg", lcidMember.ArgumentContracts[1].Name);
        Assert.Equal(VarType.I4, lcidMember.ResultContract.DeclaredType);

        // 2. Exotic PARAMDESCEX defaults (VT_EMPTY, VT_NULL, VT_DECIMAL -0.000, out-of-range VT_DATE 1e12,
        //    null VT_BSTR, odd-byte 3-byte VT_BSTR, VT_ERROR) all import losslessly into OptionalDefaultValue.
        ImportedComDispatchMember exotic = Assert.Single(members, m => m.CanonicalName == "ExoticDefaults");
        Assert.Equal(7, exotic.ArgumentContracts.Length);
        Assert.Equal(OptionalDefaultValue.Empty, exotic.ArgumentContracts[0].DefaultValue);
        Assert.Equal(OptionalDefaultValue.Null, exotic.ArgumentContracts[1].DefaultValue);
        Assert.Equal(OptionalDefaultValue.FromDecimal(new DecimalValue(3, true, 0, 0)), exotic.ArgumentContracts[2].DefaultValue);
        Assert.Equal(OptionalDefaultValue.FromDate(1e12), exotic.ArgumentContracts[3].DefaultValue);
        Assert.Equal(OptionalDefaultValue.NullBstr, exotic.ArgumentContracts[4].DefaultValue);
        Assert.Equal(OptionalDefaultValue.FromBstrBytes([0x41, 0x00, 0x42]), exotic.ArgumentContracts[5].DefaultValue);
        Assert.Equal(OptionalDefaultValue.FromError(unchecked((int)0x800A000B)), exotic.ArgumentContracts[6].DefaultValue);
    }

    private sealed class SyntheticTypeInfo : IDisposable
    {
        private static readonly nint VtablePtr = BuildVtable();
        private readonly GCHandle _selfHandle;
        private readonly nint _comInstance;
        private readonly nint _typeAttr;
        private readonly nint[] _funcDescs;
        private readonly List<nint> _arena = [];
        private nint _oddBstr;

        public SyntheticTypeInfo()
        {
            _selfHandle = GCHandle.Alloc(this);
            nint* obj = (nint*)Alloc(sizeof(nint) * 2);
            obj[0] = VtablePtr;
            obj[1] = GCHandle.ToIntPtr(_selfHandle);
            _comInstance = (nint)obj;

            // TYPEATTR (x64): Guid at 0, tkind at 44, cFuncs at 48 (size 96 bytes).
            _typeAttr = Alloc(96);
            *(Guid*)_typeAttr = new Guid("D31A2D74-82C1-4C48-B4A7-1F63940D2B17");
            *(int*)(_typeAttr + 44) = 3; // TKIND_INTERFACE
            *(ushort*)(_typeAttr + 48) = 2; // cFuncs = 2

            _funcDescs = [BuildLcidOmittedFunc(), BuildExoticDefaultsFunc()];
        }

        public nint Pointer => _comInstance;

        private nint Alloc(int bytes)
        {
            nint p = (nint)NativeMemory.AllocZeroed((nuint)bytes);
            _arena.Add(p);
            return p;
        }

        private nint BuildLcidOmittedFunc()
        {
            var fd = (SyntheticFuncDesc*)Alloc(sizeof(SyntheticFuncDesc));
            var elems = (SyntheticElemDesc*)Alloc(sizeof(SyntheticElemDesc) * 4);
            // p=0: [in, lcid] long lcid
            elems[0].Type = new SyntheticTypeDesc { Vt = (ushort)VarType.I4 };
            elems[0].ParamFlags = 0x05;
            // p=1: [in] long firstArg
            elems[1].Type = new SyntheticTypeDesc { Vt = (ushort)VarType.I4 };
            elems[1].ParamFlags = 0x01;
            // p=2: [in] BSTR secondArg
            elems[2].Type = new SyntheticTypeDesc { Vt = (ushort)VarType.Bstr };
            elems[2].ParamFlags = 0x01;
            // p=3: [out, retval] long* ret
            var innerRet = (SyntheticTypeDesc*)Alloc(sizeof(SyntheticTypeDesc));
            innerRet->Vt = (ushort)VarType.I4;
            elems[3].Type = new SyntheticTypeDesc { Inner = (nint)innerRet, Vt = 26 /* VT_PTR */ };
            elems[3].ParamFlags = 0x0A;

            fd->MemId = 101;
            fd->LprgelemdescParam = (nint)elems;
            fd->FuncKind = 1; // FUNC_PUREVIRTUAL
            fd->InvKind = 1;  // INVOKE_FUNC
            fd->CallConv = 4;
            fd->CParams = 4;
            fd->ElemDescFunc.Type.Vt = 25; // VT_HRESULT
            return (nint)fd;
        }

        private nint BuildExoticDefaultsFunc()
        {
            _oddBstr = Bstrs.FromBytes([0x41, 0x00, 0x42]);
            var fd = (SyntheticFuncDesc*)Alloc(sizeof(SyntheticFuncDesc));
            var elems = (SyntheticElemDesc*)Alloc(sizeof(SyntheticElemDesc) * 7);
            NativeVariant[] defaults =
            [
                new NativeVariant { Vt = (ushort)VarType.Empty },
                new NativeVariant { Vt = (ushort)VarType.Null },
                OwnedVariant.DecimalCell(new DecimalValue(3, true, 0, 0)),
                new NativeVariant { Vt = (ushort)VarType.Date, Int64 = BitConverter.DoubleToInt64Bits(1e12) },
                new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = 0 },
                new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = _oddBstr },
                new NativeVariant { Vt = (ushort)VarType.Error, Int64 = unchecked((int)0x800A000B) },
            ];
            for (int i = 0; i < defaults.Length; i++)
            {
                elems[i].Type = new SyntheticTypeDesc { Vt = (ushort)VarType.Variant };
                elems[i].ParamFlags = 0x31; // IN|OPT|HASDEFAULT
                var pdex = (SyntheticParamDescEx*)Alloc(sizeof(SyntheticParamDescEx));
                pdex->CBytes = (uint)sizeof(SyntheticParamDescEx);
                pdex->VarDefaultValue = defaults[i];
                elems[i].ParamDescEx = (nint)pdex;
            }
            fd->MemId = 102;
            fd->LprgelemdescParam = (nint)elems;
            fd->FuncKind = 4;
            fd->InvKind = 1;
            fd->CallConv = 4;
            fd->CParams = 7;
            fd->CParamsOpt = 7;
            fd->ElemDescFunc.Type.Vt = (ushort)VarType.I4;
            return (nint)fd;
        }

        private static nint BuildVtable()
        {
            nint* vtbl = (nint*)NativeMemory.AllocZeroed(22, (nuint)sizeof(nint));
            vtbl[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterface;
            vtbl[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRef;
            vtbl[2] = (nint)(delegate* unmanaged<nint, uint>)&Release;
            vtbl[3] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetTypeAttr;
            vtbl[5] = (nint)(delegate* unmanaged<nint, uint, nint*, int>)&GetFuncDesc;
            vtbl[7] = (nint)(delegate* unmanaged<nint, int, nint*, uint, uint*, int>)&GetNames;
            vtbl[19] = (nint)(delegate* unmanaged<nint, nint, void>)&ReleaseNoOp;
            vtbl[20] = (nint)(delegate* unmanaged<nint, nint, void>)&ReleaseNoOp;
            return (nint)vtbl;
        }

        private static SyntheticTypeInfo Self(nint p) => (SyntheticTypeInfo)GCHandle.FromIntPtr(((nint*)p)[1]).Target!;

        [UnmanagedCallersOnly]
        private static int QueryInterface(nint self, Guid* iid, nint* ppv) { *ppv = 0; return HResults.E_NOINTERFACE; }
        [UnmanagedCallersOnly]
        private static uint AddRef(nint self) => 1;
        [UnmanagedCallersOnly]
        private static uint Release(nint self) => 1;
        [UnmanagedCallersOnly]
        private static int GetTypeAttr(nint self, nint* ppAttr) { *ppAttr = Self(self)._typeAttr; return HResults.S_OK; }
        [UnmanagedCallersOnly]
        private static int GetFuncDesc(nint self, uint index, nint* ppFd) { *ppFd = Self(self)._funcDescs[index]; return HResults.S_OK; }
        [UnmanagedCallersOnly]
        private static void ReleaseNoOp(nint self, nint ptr) { }

        [UnmanagedCallersOnly]
        private static int GetNames(nint self, int memid, nint* rgBstrNames, uint cMaxNames, uint* pcNames)
        {
            string[] names = memid switch
            {
                // Intentionally omits [lcid] and [retval] to exercise namesOmitLcid alignment!
                101 => ["WithLcidOmitted", "firstArg", "secondArg"],
                102 => ["ExoticDefaults", "e", "n", "d", "dt", "nb", "ob", "err"],
                _ => [],
            };
            uint count = (uint)Math.Min(names.Length, (int)cMaxNames);
            for (int i = 0; i < (int)count; i++)
            {
                rgBstrNames[i] = Marshal.StringToBSTR(names[i]);
            }
            *pcNames = count;
            return HResults.S_OK;
        }

        public void Dispose()
        {
            if (_oddBstr != 0)
            {
                Bstrs.Free(_oddBstr);
                _oddBstr = 0;
            }
            if (_selfHandle.IsAllocated)
            {
                _selfHandle.Free();
            }
            for (int i = 0; i < _arena.Count; i++)
            {
                NativeMemory.Free((void*)_arena[i]);
            }
            _arena.Clear();
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct SyntheticTypeDesc { [FieldOffset(0)] public nint Inner; [FieldOffset(8)] public ushort Vt; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct SyntheticParamDescEx { [FieldOffset(0)] public uint CBytes; [FieldOffset(8)] public NativeVariant VarDefaultValue; }
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct SyntheticElemDesc { [FieldOffset(0)] public SyntheticTypeDesc Type; [FieldOffset(16)] public nint ParamDescEx; [FieldOffset(24)] public ushort ParamFlags; }
        [StructLayout(LayoutKind.Explicit, Size = 88)]
        private struct SyntheticFuncDesc
        {
            [FieldOffset(0)] public int MemId;
            [FieldOffset(16)] public nint LprgelemdescParam;
            [FieldOffset(24)] public int FuncKind;
            [FieldOffset(28)] public int InvKind;
            [FieldOffset(32)] public int CallConv;
            [FieldOffset(36)] public short CParams;
            [FieldOffset(38)] public short CParamsOpt;
            [FieldOffset(48)] public SyntheticElemDesc ElemDescFunc;
        }
    }

    private sealed class Wave117DispatchHost : ComObject
    {
        private static readonly nint DispatchVtable = BuildDispatchVtable();
        private readonly nint _typeInfo;

        public Wave117DispatchHost(nint typeInfo)
            : base(DispatchVtable)
        {
            _ = AddRefCom(typeInfo);
            _typeInfo = typeInfo;
        }

        public VarType[] LastReceivedVts { get; private set; } = [];
        public long LastReceivedCy0 { get; private set; }
        public long LastReceivedDateBits1 { get; private set; }
        public byte[] LastReceivedBstrBytes2 { get; private set; } = [];
        public long LastReceivedByRefCy3 { get; private set; }
        public long LastReceivedByRefDblBits4 { get; private set; }

        protected override int HeadFor(in Guid iid) => iid == ComIids.IDispatch ? 0 : -1;

        protected override void OnFinalRelease()
        {
            _ = ReleaseCom(_typeInfo);
            base.OnFinalRelease();
        }

        private static nint BuildDispatchVtable()
        {
            nint* table = (nint*)NativeMemory.AllocZeroed(7, (nuint)sizeof(nint));
            table[0] = DualEntries.QueryInterfaceEntry;
            table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
            table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
            table[3] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetTypeInfoCountEntry;
            table[4] = (nint)(delegate* unmanaged<nint, uint, uint, nint*, int>)&GetTypeInfoEntry;
            table[5] = (nint)(delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)&GetIDsOfNamesEntry;
            table[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)&InvokeEntry;
            return (nint)table;
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfoCountEntry(nint self, uint* count)
        {
            if (count is null) return HResults.E_POINTER;
            *count = 1;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int GetTypeInfoEntry(nint self, uint index, uint lcid, nint* typeInfo)
        {
            if (typeInfo is null) return HResults.E_POINTER;
            if (index != 0) return unchecked((int)0x8002000B);
            var host = Recover<Wave117DispatchHost>(self);
            _ = AddRefCom(host._typeInfo);
            *typeInfo = host._typeInfo;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int GetIDsOfNamesEntry(nint self, Guid* iid, char** names, uint count, uint lcid, int* ids)
        {
            if (count == 0) return HResults.S_OK;
            var host = Recover<Wave117DispatchHost>(self);
            return ((delegate* unmanaged<nint, char**, uint, int*, int>)(*(nint**)host._typeInfo)[10])(host._typeInfo, names, count, ids);
        }

        [UnmanagedCallersOnly]
        private static int InvokeEntry(
            nint self,
            int dispId,
            Guid* iid,
            uint lcid,
            ushort flags,
            DispParams* parameters,
            NativeVariant* result,
            ExcepInfo* excepInfo,
            uint* puArgErr)
        {
            var host = Recover<Wave117DispatchHost>(self);
            return host.InvokeImpl(dispId, parameters, result);
        }

        private int InvokeImpl(int dispId, DispParams* pDispParams, NativeVariant* pVarResult)
        {
            if (dispId == 3) // ExactDefaults(vCy, vDate, vBstr, pCy, pDbl)
            {
                int count = (int)pDispParams->ArgCount;
                NativeVariant* rgvarg = (NativeVariant*)pDispParams->Args;
                var vts = new VarType[count];
                for (int logical = 0; logical < count; logical++)
                {
                    NativeVariant v = rgvarg[count - 1 - logical];
                    vts[logical] = (VarType)v.Vt;
                    switch (logical)
                    {
                        case 0:
                            LastReceivedCy0 = v.Int64;
                            break;
                        case 1:
                            LastReceivedDateBits1 = v.Int64;
                            break;
                        case 2:
                            LastReceivedBstrBytes2 = v.Pointer == 0 ? [] : Bstrs.Bytes(v.Pointer).ToArray();
                            break;
                        case 3:
                            LastReceivedByRefCy3 = v.Vt == (ushort)(VarType.Currency | VarType.ByRef) ? *(long*)v.Pointer : 0;
                            break;
                        case 4:
                            LastReceivedByRefDblBits4 = v.Vt == (ushort)(VarType.R8 | VarType.ByRef) ? *(long*)v.Pointer : 0;
                            break;
                    }
                }
                LastReceivedVts = vts;
                if (pVarResult != null)
                {
                    pVarResult->Vt = (ushort)VarType.I4;
                    *(int*)&pVarResult->Int64 = 1;
                }
                return HResults.S_OK;
            }
            return HResults.DISP_E_MEMBERNOTFOUND;
        }
    }

    private sealed partial class Wave117TypeLib : IDisposable
    {
        private static readonly Guid LibGuid = new("D31A2D71-82C1-4C48-B4A7-1F63940D2B17");
        private static readonly Guid SubGuid = new("D31A2D72-82C1-4C48-B4A7-1F63940D2B17");
        private static readonly Guid MainGuid = new("D31A2D73-82C1-4C48-B4A7-1F63940D2B17");

        private readonly string _dir;
        private nint _typeLib;
        private nint _typeInfo;

        private Wave117TypeLib(string dir, nint typeLib, nint typeInfo)
        {
            _dir = dir;
            _typeLib = typeLib;
            _typeInfo = typeInfo;
        }

        public nint TypeInfo => _typeInfo;

        public static Wave117TypeLib Create()
        {
            string dir = Directory.CreateTempSubdirectory("calcdb-w117-tlb-").FullName;
            string tlbPath = Path.Combine(dir, "Wave117Host.tlb");
            nint createLib = 0;
            nint stdole = 0;
            nint dispatchTi = 0;
            nint ctiSub = 0;
            nint tiSub = 0;
            nint ctiMain = 0;
            nint oddBstr = 0;
            try
            {
                Assert.Equal(HResults.S_OK, CreateTypeLib2(3 /* SYS_WIN64 */, tlbPath, out createLib));
                Guid libId = LibGuid;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, int>)(*(nint**)createLib)[6])(createLib, &libId));
                fixed (char* libName = "CalcDbWave117Host")
                {
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, char*, int>)(*(nint**)createLib)[4])(createLib, libName));
                }
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, ushort, ushort, int>)(*(nint**)createLib)[5])(createLib, 1, 0));
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, int>)(*(nint**)createLib)[10])(createLib, 1033));

                Assert.Equal(HResults.S_OK, LoadTypeLibEx("stdole2.tlb", 2 /* REGKIND_NONE */, out stdole));
                Guid dispIid = ComIids.IDispatch;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)stdole)[6])(stdole, &dispIid, &dispatchTi));

                // Create secondary dispinterface IWave117Sub to test VT_USERDEFINED pointer depth (1 vs 2).
                fixed (char* subName = "IWave117Sub")
                {
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, char*, int, nint*, int>)(*(nint**)createLib)[3])(createLib, subName, 4 /* TKIND_DISPATCH */, &ctiSub));
                }
                Guid subId = SubGuid;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, int>)(*(nint**)ctiSub)[3])(ctiSub, &subId));
                uint hrefDispForSub = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, uint*, int>)(*(nint**)ctiSub)[8])(ctiSub, dispatchTi, &hrefDispForSub));
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, uint, int>)(*(nint**)ctiSub)[10])(ctiSub, 0, hrefDispForSub));
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int>)(*(nint**)ctiSub)[25])(ctiSub)); // LayOut
                Guid iidTypeInfo = new("00020401-0000-0000-C000-000000000046");
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)ctiSub)[0])(ctiSub, &iidTypeInfo, &tiSub));

                // Create main dispinterface IWave117Host.
                fixed (char* mainName = "IWave117Host")
                {
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, char*, int, nint*, int>)(*(nint**)createLib)[3])(createLib, mainName, 4 /* TKIND_DISPATCH */, &ctiMain));
                }
                Guid mainId = MainGuid;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, int>)(*(nint**)ctiMain)[3])(ctiMain, &mainId));
                uint hrefDisp = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, uint*, int>)(*(nint**)ctiMain)[8])(ctiMain, dispatchTi, &hrefDisp));
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, uint, int>)(*(nint**)ctiMain)[10])(ctiMain, 0, hrefDisp));
                uint hrefSub = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, uint*, int>)(*(nint**)ctiMain)[8])(ctiMain, tiSub, &hrefSub));

                // Method 1: WithLcid([in, lcid] long lcid, [in] long firstArg, [in] BSTR secondArg)
                // CreateTypeLib2/MSFT TKIND_DISPATCH retains the [lcid] slot in ITypeInfo::GetNames (while SyntheticTypeInfo
                // tests the complementary ITypeInfo convention where GetNames omits [lcid] and [retval]).
                AddFunc(ctiMain, 0, 1, "WithLcid", (ushort)VarType.I4,
                    [
                        new ParamSpec("lcid", (ushort)VarType.I4, PointerDepth: 0, Flags: 0x05 /* IN|LCID */),
                        new ParamSpec("firstArg", (ushort)VarType.I4, PointerDepth: 0, Flags: 0x01 /* IN */),
                        new ParamSpec("secondArg", (ushort)VarType.Bstr, PointerDepth: 0, Flags: 0x01 /* IN */),
                    ]);

                // Method 2: ObjectPointers(IDispatch*, IDispatch**, IUnknown*, IUnknown**, IWave117Sub*, IWave117Sub**)
                AddFunc(ctiMain, 1, 2, "ObjectPointers", (ushort)VarType.I4,
                    [
                        new ParamSpec("d1", (ushort)VarType.Dispatch, PointerDepth: 0, Flags: 0x01),
                        new ParamSpec("d2", (ushort)VarType.Dispatch, PointerDepth: 1, Flags: 0x03 /* IN|OUT */),
                        new ParamSpec("u1", (ushort)VarType.Unknown, PointerDepth: 0, Flags: 0x01),
                        new ParamSpec("u2", (ushort)VarType.Unknown, PointerDepth: 1, Flags: 0x03 /* IN|OUT */),
                        new ParamSpec("s1", 29 /* VT_USERDEFINED */, PointerDepth: 1, Flags: 0x01, UserDefinedHref: hrefSub),
                        new ParamSpec("s2", 29 /* VT_USERDEFINED */, PointerDepth: 2, Flags: 0x03 /* IN|OUT */, UserDefinedHref: hrefSub),
                    ]);

                // Method 3: ExactDefaults with VT_CY, negative-half VT_DATE, VT_BSTR,
                //           plus [in, out, optional, defaultvalue(10)] CURRENCY* and [in, out, optional, defaultvalue(5)] double*.
                oddBstr = Bstrs.FromBytes(System.Text.Encoding.Unicode.GetBytes("hi"));
                AddFunc(ctiMain, 2, 3, "ExactDefaults", (ushort)VarType.I4,
                    [
                        new ParamSpec("vCy", (ushort)VarType.Variant, 0, 0x31, HasDefault: true, Default: new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = 123_456L }),
                        new ParamSpec("vDate", (ushort)VarType.Variant, 0, 0x31, HasDefault: true, Default: new NativeVariant { Vt = (ushort)VarType.Date, Int64 = BitConverter.DoubleToInt64Bits(-0.5) }),
                        new ParamSpec("vBstr", (ushort)VarType.Variant, 0, 0x31, HasDefault: true, Default: new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = oddBstr }),
                        new ParamSpec("pCy", (ushort)VarType.Currency, 1, 0x33 /* IN|OUT|OPT|HASDEFAULT */, HasDefault: true, Default: new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 10 }),
                        new ParamSpec("pDbl", (ushort)VarType.R8, 1, 0x33 /* IN|OUT|OPT|HASDEFAULT */, HasDefault: true, Default: new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 5 }),
                    ],
                    optionalCount: 5);

                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int>)(*(nint**)ctiMain)[25])(ctiMain)); // LayOut
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int>)(*(nint**)createLib)[12])(createLib)); // SaveAllChanges

                Assert.Equal(HResults.S_OK, LoadTypeLibEx(tlbPath, 2 /* REGKIND_NONE */, out nint loadedLib));
                nint loadedTi = 0;
                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)loadedLib)[6])(loadedLib, &mainId, &loadedTi));
                return new Wave117TypeLib(dir, loadedLib, loadedTi);
            }
            finally
            {
                if (oddBstr != 0) Bstrs.Free(oddBstr);
                if (ctiMain != 0) _ = ReleaseCom(ctiMain);
                if (tiSub != 0) _ = ReleaseCom(tiSub);
                if (ctiSub != 0) _ = ReleaseCom(ctiSub);
                if (dispatchTi != 0) _ = ReleaseCom(dispatchTi);
                if (stdole != 0) _ = ReleaseCom(stdole);
                if (createLib != 0) _ = ReleaseCom(createLib);
            }
        }

        private readonly record struct ParamSpec(
            string Name,
            ushort Vt,
            int PointerDepth,
            ushort Flags,
            bool HasDefault = false,
            NativeVariant Default = default,
            uint UserDefinedHref = 0);

        private static void AddFunc(
            nint cti,
            int index,
            int memid,
            string name,
            ushort returnVt,
            ParamSpec[] parameters,
            short optionalCount = 0,
            string[]? explicitGetNames = null)
        {
            var arena = new List<nint>();
            nint Alloc(int bytes)
            {
                nint p = (nint)NativeMemory.AllocZeroed((nuint)bytes);
                arena.Add(p);
                return p;
            }

            try
            {
                var fd = (FuncDesc*)Alloc(sizeof(FuncDesc));
                var elems = parameters.Length == 0 ? null : (ElemDesc*)Alloc(sizeof(ElemDesc) * parameters.Length);
                for (int i = 0; i < parameters.Length; i++)
                {
                    ParamSpec p = parameters[i];
                    TypeDesc leaf = new() { Vt = p.Vt, Inner = p.Vt == 29 ? (nint)p.UserDefinedHref : 0 };
                    TypeDesc current = leaf;
                    for (int depth = 0; depth < p.PointerDepth; depth++)
                    {
                        var boxed = (TypeDesc*)Alloc(sizeof(TypeDesc));
                        *boxed = current;
                        current = new TypeDesc { Inner = (nint)boxed, Vt = 26 /* VT_PTR */ };
                    }
                    elems[i].Type = current;
                    elems[i].ParamFlags = p.Flags;
                    if (p.HasDefault)
                    {
                        var pdex = (ParamDescEx*)Alloc(sizeof(ParamDescEx));
                        pdex->CBytes = (uint)sizeof(ParamDescEx);
                        pdex->VarDefaultValue = p.Default;
                        elems[i].ParamDescEx = (nint)pdex;
                    }
                }

                fd->MemId = memid;
                fd->LprgelemdescParam = (nint)elems;
                fd->FuncKind = 4; // FUNC_DISPATCH
                fd->InvKind = 1;  // INVOKE_FUNC
                fd->CallConv = 4; // CC_STDCALL
                fd->CParams = (short)parameters.Length;
                fd->CParamsOpt = optionalCount;
                fd->ElemDescFunc.Type.Vt = returnVt;

                Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, FuncDesc*, int>)(*(nint**)cti)[9])(cti, (uint)index, fd));

                string[] namesToSet = explicitGetNames ?? [name, .. parameters.Select(p => p.Name)];
                nint* namePtrs = (nint*)Alloc(sizeof(nint) * namesToSet.Length);
                for (int i = 0; i < namesToSet.Length; i++)
                {
                    namePtrs[i] = Marshal.StringToHGlobalUni(namesToSet[i]);
                }
                try
                {
                    Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, nint*, uint, int>)(*(nint**)cti)[15])(cti, (uint)index, namePtrs, (uint)namesToSet.Length));
                }
                finally
                {
                    for (int i = 0; i < namesToSet.Length; i++)
                    {
                        Marshal.FreeHGlobal(namePtrs[i]);
                    }
                }
            }
            finally
            {
                for (int i = 0; i < arena.Count; i++)
                {
                    NativeMemory.Free((void*)arena[i]);
                }
            }
        }

        public void Dispose()
        {
            if (_typeInfo != 0)
            {
                _ = ReleaseCom(_typeInfo);
                _typeInfo = 0;
            }
            if (_typeLib != 0)
            {
                _ = ReleaseCom(_typeLib);
                _typeLib = 0;
            }
            try
            {
                if (Directory.Exists(_dir))
                {
                    Directory.Delete(_dir, recursive: true);
                }
            }
            catch
            {
            }
        }

        [StructLayout(LayoutKind.Explicit, Size = 16)]
        private struct TypeDesc
        {
            [FieldOffset(0)] public nint Inner;
            [FieldOffset(8)] public ushort Vt;
        }

        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct ParamDescEx
        {
            [FieldOffset(0)] public uint CBytes;
            [FieldOffset(8)] public NativeVariant VarDefaultValue;
        }

        [StructLayout(LayoutKind.Explicit, Size = 32)]
        private struct ElemDesc
        {
            [FieldOffset(0)] public TypeDesc Type;
            [FieldOffset(16)] public nint ParamDescEx;
            [FieldOffset(24)] public ushort ParamFlags;
        }

        [StructLayout(LayoutKind.Explicit, Size = 88)]
        private struct FuncDesc
        {
            [FieldOffset(0)] public int MemId;
            [FieldOffset(8)] public nint Lprgscode;
            [FieldOffset(16)] public nint LprgelemdescParam;
            [FieldOffset(24)] public int FuncKind;
            [FieldOffset(28)] public int InvKind;
            [FieldOffset(32)] public int CallConv;
            [FieldOffset(36)] public short CParams;
            [FieldOffset(38)] public short CParamsOpt;
            [FieldOffset(40)] public short OVft;
            [FieldOffset(42)] public short CScodes;
            [FieldOffset(48)] public ElemDesc ElemDescFunc;
            [FieldOffset(80)] public ushort WFuncFlags;
        }

        [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int CreateTypeLib2(int sysKind, string szFile, out nint ppctlib);

        [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int LoadTypeLibEx(string szFile, int regKind, out nint pptlib);
    }
}
