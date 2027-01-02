using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 175 Track 2 end-to-end COM replay and negative-boundary tests:
/// <list type="bullet">
/// <item><c>evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb</c> (<c>e0c88af29b.a1</c> calls 211-253 ACCDB &amp; 373-415 Jet 4 MDB): <c>IdentityRecordsetObject.Collect(VT_I4 0)</c> and full rolled-back counter sequence.</item>
/// <item><c>evidence/r-sort-3b/dao-index-flags</c> (<c>2189da1c72.a1</c>), <c>evidence/r-fix-fmt-sort/sort3b-dao-index-flags</c> (<c>db95f1620a.a1</c>), and <c>evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb</c> (<c>ecddf08599.a1</c>): coupled draft <c>NewIndexObject</c> setters.</item>
/// <item><c>evidence/r-oledb-odbc/prop-command-set-execute</c> (<c>bb46830709.a1</c>): full 88-item <c>ADODB.Command.Properties</c> inventory, read-only/writable puts, and cursor-promotion <c>Execute()</c> behavior.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave175ComIdentityDaoIndexCmdPropsTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;
    private const int AdBookmark = 8192;
    private const string OledbV2AccdbFixture = "3616122cce29bd4b057713e17102cbcde53bad9f8f4f28fb479849313e87615e";

    [Fact]
    public void Deliverable1_R_q97_IdentityCollect_And_CounterRollback_Accdb()
    {
        // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb
        // (e0c88af29b.a1: ACCDB calls 211-253).
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);

        DatabaseObject setup = CreateDaoDatabase(path, DbVersion120, DbLangGeneral, eng);
        Ok(Method(setup, "Execute", "CREATE TABLE CntT (ID COUNTER CONSTRAINT PK_CntT PRIMARY KEY, Tag TEXT(20))", DbFailOnError));
        Ok(Method(setup, "Execute", "CREATE TABLE CntT2 (ID COUNTER CONSTRAINT PK_CntT2 PRIMARY KEY, Tag TEXT(20))", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO CntT (Tag) VALUES ('r1')", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO CntT (Tag) VALUES ('r2')", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO CntT2 (Tag) VALUES ('r1')", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO CntT2 (Tag) VALUES ('r2')", DbFailOnError));
        Ok(Method(setup, "Close"));

        DatabaseObject cnt = OpenDaoPath(path, exclusive: false, readOnly: false, eng);
        Ok(Method(ws, "BeginTrans"));

        DispatchObject crs = Recover<DispatchObject>(Ok(Method(cnt, "OpenRecordset", "SELECT * FROM CntT", DbOpenDynaset)));
        DispatchObject crsf = Recover<DispatchObject>(Ok(Get(crs, "Fields")));
        DispatchObject crsid = Item(crsf, "ID");
        DispatchObject crstag = Item(crsf, "Tag");
        Ok(Method(crs, "AddNew"));
        Assert.Equal(3, Int32Value(Ok(Get(crsid, "Value"))));
        Ok(Put(crstag, "Value", "rb-dyn"));
        Ok(Method(crs, "Update"));
        Ok(Method(crs, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(crsid, "Value"))));

        Ok(Method(cnt, "Execute", "INSERT INTO CntT (Tag) VALUES ('rb-sql')", DbFailOnError));
        Ok(Method(cnt, "Execute", "INSERT INTO CntT2 (Tag) VALUES ('rb-sql2')", DbFailOnError));

        // Calls 225-227: SELECT @@IDENTITY + Collect(VT_I4 0) -> 3.
        IdentityRecordsetObject id1 = Recover<IdentityRecordsetObject>(Ok(Method(cnt, "OpenRecordset", "SELECT @@IDENTITY", DbOpenSnapshot)));
        Assert.Equal(3, Int32Value(Ok(Get(id1, "Collect", 0))));
        Ok(Method(id1, "Close"));

        Ok(Method(crs, "Close"));
        Ok(Method(ws, "Rollback"));

        // Calls 235-238: post-rollback insert advances to 5, Collect(0) -> 5.
        Ok(Method(cnt, "Execute", "INSERT INTO CntT (Tag) VALUES ('after-rb-same')", DbFailOnError));
        IdentityRecordsetObject id2 = Recover<IdentityRecordsetObject>(Ok(Method(cnt, "OpenRecordset", "SELECT @@IDENTITY", DbOpenSnapshot)));
        Assert.Equal(5, Int32Value(Ok(Get(id2, "Collect", 0))));
        Ok(Method(id2, "Close"));

        // Calls 240-242: CntT contains (1,r1), (2,r2), (5,after-rb-same).
        DispatchObject callRs = Recover<DispatchObject>(Ok(Method(cnt, "OpenRecordset", "SELECT ID, Tag FROM CntT ORDER BY ID", DbOpenSnapshot)));
        object?[,] rows1 = ReadGetRows2D(Ok(Method(callRs, "GetRows", 10)));
        Assert.Equal(2, rows1.GetLength(0));
        Assert.Equal(3, rows1.GetLength(1));
        Assert.Equal(1, rows1[0, 0]);
        Assert.Equal("r1", rows1[1, 0]);
        Assert.Equal(2, rows1[0, 1]);
        Assert.Equal("r2", rows1[1, 1]);
        Assert.Equal(5, rows1[0, 2]);
        Assert.Equal("after-rb-same", rows1[1, 2]);
        Ok(Method(callRs, "Close"));
        Ok(Method(cnt, "Close"));

        // Calls 246-252: reopen and insert into CntT2 -> ID = 4.
        DatabaseObject cnt2 = OpenDaoPath(path, exclusive: false, readOnly: false, eng);
        Ok(Method(cnt2, "Execute", "INSERT INTO CntT2 (Tag) VALUES ('after-rb-reopen')", DbFailOnError));
        DispatchObject callRs2 = Recover<DispatchObject>(Ok(Method(cnt2, "OpenRecordset", "SELECT ID, Tag FROM CntT2 ORDER BY ID", DbOpenSnapshot)));
        object?[,] rows2 = ReadGetRows2D(Ok(Method(callRs2, "GetRows", 10)));
        Assert.Equal(2, rows2.GetLength(0));
        Assert.Equal(3, rows2.GetLength(1));
        Assert.Equal(1, rows2[0, 0]);
        Assert.Equal("r1", rows2[1, 0]);
        Assert.Equal(2, rows2[0, 1]);
        Assert.Equal("r2", rows2[1, 1]);
        Assert.Equal(4, rows2[0, 2]);
        Assert.Equal("after-rb-reopen", rows2[1, 2]);
        Ok(Method(callRs2, "Close"));
        Ok(Method(cnt2, "Close"));
    }

    [Fact]
    public void Deliverable1_IdentityRecordset_Collect_RefusesUnrecordedBoundaries()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, V LONG)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO T (V) VALUES (10)", DbFailOnError));

        IdentityRecordsetObject rs = Recover<IdentityRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS LastId", DbOpenSnapshot)));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "Collect", 0))));

        // evidence/r-q127-dao-ado-cursor/dao-collect-get-accdb, dao-collect-get-mdb (calls 347..359):
        // out-of-range/omitted -> 3265 DAO.Fields (no IErrorInfo); VT_I2 0 & aliased name -> 1; Collect put stays NotModelled.
        Failure f1 = Fail(Get(rs, "Collect", 1));
        Assert.Equal(3265, f1.Number);
        Assert.Equal("DAO.Fields", f1.Source);
        Assert.False(f1.PublishesErrorInfo);
        Failure fNeg = Fail(Get(rs, "Collect", -1));
        Assert.Equal(3265, fNeg.Number);
        Assert.Equal("DAO.Fields", fNeg.Source);
        Assert.False(fNeg.PublishesErrorInfo);
        Assert.Equal(1, Int32Value(Ok(Get(rs, "Collect", "LastId"))));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "Collect", (short)0))));
        Failure fOmitted = Fail(Get(rs, "Collect"));
        Assert.Equal(3265, fOmitted.Number);
        Assert.Equal("DAO.Fields", fOmitted.Source);
        Assert.False(fOmitted.PublishesErrorInfo);
        Assert.Contains("NotModelled.IdentityRecordsetMember", Fail(Put(rs, "Collect", 0, 99)).Description);

        // At EOF ordinal 0 fails 3021 DAO.Recordset without IErrorInfo; missing name fails 3265 DAO.Fields.
        Ok(Method(rs, "MoveNext"));
        Failure fEof = Fail(Get(rs, "Collect", 0));
        Assert.Equal(3021, fEof.Number);
        Assert.Equal("DAO.Recordset", fEof.Source);
        Assert.False(fEof.PublishesErrorInfo);
        Failure fEofMiss = Fail(Get(rs, "Collect", "NoSuch"));
        Assert.Equal(3265, fEofMiss.Number);
        Assert.Equal("DAO.Fields", fEofMiss.Source);
        Assert.False(fEofMiss.PublishesErrorInfo);

        // Closed recordset fails DAO 3420.
        Ok(Method(rs, "Close"));
        AssertDaoError(Get(rs, "Collect", 0), 3420);
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Deliverable2_Replay_Sort3b_DaoIndexFlags_2189da1c72_And_FixFmtSort_db95f1620a()
    {
        // 1. evidence/r-sort-3b/dao-index-flags (2189da1c72.a1 calls 7-26, 201-211):
        //    DX1 sets Primary(-1), Unique(0), Required(0), IgnoreNulls(-1) -> persists as Primary=0, Unique=0, Required=0, IgnoreNulls=-1,
        //    so all 6 INSERTs succeed (S=1..6); DX2 without TableDefs.Refresh() fails 3265 on Item("DX2").
        string sort3bPath = TempPath(".accdb");
        DatabaseObject db1 = CreateDaoDatabase(sort3bPath, DbVersion120);
        Ok(Method(db1, "Execute", "CREATE TABLE DX1 (S COUNTER, K TEXT(20), N LONG)"));
        DispatchObject tds1 = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
        DispatchObject dt1 = Item(tds1, "DX1");
        DispatchObject dix1 = Recover<DispatchObject>(Ok(Method(dt1, "CreateIndex", "IX")));
        DispatchObject difl1 = Recover<DispatchObject>(Ok(Get(dix1, "Fields")));
        Ok(Method(difl1, "Append", Recover<DispatchObject>(Ok(Method(dix1, "CreateField", "K")))));
        Ok(Put(dix1, "Primary", true));
        Ok(Put(dix1, "Unique", false));
        Ok(Put(dix1, "Required", false));
        Ok(Put(dix1, "IgnoreNulls", true));
        Ok(Method(Recover<DispatchObject>(Ok(Get(dt1, "Indexes"))), "Append", dix1));

        foreach (string ins in new[]
        {
            "INSERT INTO DX1 (K, N) VALUES (NULL, NULL)",
            "INSERT INTO DX1 (K, N) VALUES ('a', NULL)",
            "INSERT INTO DX1 (K, N) VALUES ('a', 1)",
            "INSERT INTO DX1 (K, N) VALUES (NULL, 1)",
            "INSERT INTO DX1 (K, N) VALUES ('a', 1)",
            "INSERT INTO DX1 (K, N) VALUES (NULL, NULL)",
        })
        {
            Ok(Method(db1, "Execute", ins));
        }

        // Unrefreshed TableDefs does not see subsequently SQL-created DX2 (call 35 -> 3265).
        Ok(Method(db1, "Execute", "CREATE TABLE DX2 (S COUNTER, K TEXT(20), N LONG)"));
        AssertDaoError(Get(tds1, "Item", "DX2"), 3265);

        Assert.Equal([1, 2, 3, 4, 5, 6], ReadIntColumn(db1, "SELECT S FROM DX1 ORDER BY S"));
        DispatchObject dx1Meta = Item(Recover<DispatchObject>(Ok(Get(Item(tds1, "DX1"), "Indexes"))), 0);
        Assert.Equal("IX", TextValue(Ok(Get(dx1Meta, "Name"))));
        Assert.False(BoolValue(Ok(Get(dx1Meta, "Primary"))));
        Assert.False(BoolValue(Ok(Get(dx1Meta, "Unique"))));
        Assert.False(BoolValue(Ok(Get(dx1Meta, "Foreign"))));
        Assert.False(BoolValue(Ok(Get(dx1Meta, "Required"))));
        Assert.True(BoolValue(Ok(Get(dx1Meta, "IgnoreNulls"))));
        Ok(Method(db1, "Close"));

        // 2. evidence/r-fix-fmt-sort/sort3b-dao-index-flags (db95f1620a.a1 DX1..DX7):
        string fixPath = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject created = CreateDaoDatabase(fixPath, DbVersion120, DbLangGeneral, eng);
        Ok(Method(created, "Close"));

        (string Table, string[] Cols, bool PutPrimary, bool PutUnique, bool PutRequired, bool PutIgnoreNulls,
            bool UseAutoNumber, int?[] InsertErrors, int[] ExpectedS,
            bool ReadPrimary, bool ReadUnique, bool ReadRequired, bool ReadIgnoreNulls, int ExpectedDistinct)[] cases =
        [
            ("DX1", ["K"], true, false, false, true, true, [null, null, null, null, null, null], [1, 2, 3, 4, 5, 6], false, false, false, true, 1),
            ("DX2", ["K", "N"], true, false, false, false, true, [null, null, null, null, null, null], [1, 2, 3, 4, 5, 6], false, false, false, false, 4),
            ("DX3", ["K", "N"], false, true, false, true, true, [null, null, null, null, 3022, null], [1, 2, 3, 4, 6], false, true, false, true, 3),
            // DX4, DX6, DX7 use S LONG here to verify persisted index flag enforcement across all 6 rows;
            // non-empty AutoNumber 3058 rollback bytes are governed by CalcDb.Isam EditFrame.
            ("DX4", ["K", "N"], false, true, true, false, false, [3058, 3058, null, 3058, 3022, 3058], [3], false, true, true, false, 1),
            ("DX5", ["K"], false, false, false, true, true, [null, null, null, null, null, null], [1, 2, 3, 4, 5, 6], false, false, false, true, 1),
            ("DX6", ["K"], false, false, true, false, false, [3058, null, null, 3058, null, 3058], [2, 3, 5], false, false, true, false, 1),
            ("DX7", ["K", "N"], false, false, true, true, false, [3058, 3058, null, 3058, null, 3058], [3, 5], false, false, true, true, 1),
        ];

        string[] insertTuples =
        [
            "(NULL, NULL)",
            "('a', NULL)",
            "('a', 1)",
            "(NULL, 1)",
            "('a', 1)",
            "(NULL, NULL)",
        ];

        foreach (var tc in cases)
        {
            DatabaseObject db = OpenDaoPath(fixPath, exclusive: false, readOnly: false, eng);
            string sCol = tc.UseAutoNumber ? "S COUNTER" : "S LONG";
            Ok(Method(db, "Execute", $"CREATE TABLE {tc.Table} ({sCol}, K TEXT(20), N LONG)", DbFailOnError));
            DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            Ok(Method(tds, "Refresh"));
            DispatchObject td = Item(tds, tc.Table);
            DispatchObject ix = Recover<DispatchObject>(Ok(Method(td, "CreateIndex", "IX")));
            DispatchObject ixf = Recover<DispatchObject>(Ok(Get(ix, "Fields")));
            foreach (string col in tc.Cols)
            {
                Ok(Method(ixf, "Append", Recover<DispatchObject>(Ok(Method(ix, "CreateField", col)))));
            }
            Ok(Put(ix, "Primary", tc.PutPrimary));
            Ok(Put(ix, "Unique", tc.PutUnique));
            Ok(Put(ix, "Required", tc.PutRequired));
            Ok(Put(ix, "IgnoreNulls", tc.PutIgnoreNulls));
            DispatchObject ixs = Recover<DispatchObject>(Ok(Get(td, "Indexes")));
            Ok(Method(ixs, "Append", ix));
            Ok(Method(ixs, "Refresh"));
            Assert.Equal((short)1, Int16Value(Ok(Get(ixs, "Count"))));

            for (int i = 0; i < insertTuples.Length; i++)
            {
                string sql = tc.UseAutoNumber
                    ? $"INSERT INTO {tc.Table} (K, N) VALUES {insertTuples[i]}"
                    : $"INSERT INTO {tc.Table} (S, K, N) VALUES ({i + 1}, {insertTuples[i][1..]}";
                CallResult insRes = Method(db, "Execute", sql, DbFailOnError);
                if (tc.InsertErrors[i] is int expectedErr)
                {
                    AssertDaoError(insRes, expectedErr);
                }
                else
                {
                    Ok(insRes);
                }
            }

            Assert.Equal(tc.ExpectedS, ReadIntColumn(db, $"SELECT S FROM {tc.Table} ORDER BY S"));

            Ok(Method(tds, "Refresh"));
            DispatchObject tdRead = Item(tds, tc.Table);
            DispatchObject ixsRead = Recover<DispatchObject>(Ok(Get(tdRead, "Indexes")));
            Ok(Method(ixsRead, "Refresh"));
            Assert.Equal((short)1, Int16Value(Ok(Get(ixsRead, "Count"))));
            DispatchObject ixRead = Item(ixsRead, 0);
            Assert.Equal("IX", TextValue(Ok(Get(ixRead, "Name"))));
            Assert.Equal(tc.ReadPrimary, BoolValue(Ok(Get(ixRead, "Primary"))));
            Assert.Equal(tc.ReadUnique, BoolValue(Ok(Get(ixRead, "Unique"))));
            Assert.False(BoolValue(Ok(Get(ixRead, "Foreign"))));
            Assert.Equal(tc.ReadRequired, BoolValue(Ok(Get(ixRead, "Required"))));
            Assert.Equal(tc.ReadIgnoreNulls, BoolValue(Ok(Get(ixRead, "IgnoreNulls"))));
            Assert.Equal(tc.ExpectedDistinct, Int32Value(Ok(Get(ixRead, "DistinctCount"))));
            Ok(Method(db, "Close"));
        }
    }

    [Fact]
    public void Deliverable2_DraftIndex_CoupledSetters_PreserveR60_And_RefuseUnrecordedTransitions()
    {
        // evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb (ecddf08599.a1 TE3 IX_PrimIgn calls 168-169, 303[7].2[0]):
        // Primary(-1) sets Primary=Unique=Required=True; subsequent IgnoreNulls(-1) clears Primary while keeping Unique=Required=True.
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(db, "Execute", "CREATE TABLE TE3 (ID LONG, K TEXT(20), N LONG)", DbFailOnError));
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        DispatchObject te3 = Item(tds, "TE3");

        NewIndexObject primIgn = Recover<NewIndexObject>(Ok(Method(te3, "CreateIndex", "IX_PrimIgn")));
        Ok(Put(primIgn, "Primary", true));
        Assert.True(BoolValue(Ok(Get(primIgn, "Primary"))));
        Assert.True(BoolValue(Ok(Get(primIgn, "Unique"))));
        Assert.True(BoolValue(Ok(Get(primIgn, "Required"))));
        Assert.False(BoolValue(Ok(Get(primIgn, "IgnoreNulls"))));

        Ok(Put(primIgn, "IgnoreNulls", true));
        Assert.False(BoolValue(Ok(Get(primIgn, "Primary"))));
        Assert.True(BoolValue(Ok(Get(primIgn, "Unique"))));
        Assert.True(BoolValue(Ok(Get(primIgn, "Required"))));
        Assert.True(BoolValue(Ok(Get(primIgn, "IgnoreNulls"))));

        Ok(Method(Recover<DispatchObject>(Ok(Get(primIgn, "Fields"))), "Append", Recover<DispatchObject>(Ok(Method(primIgn, "CreateField", "K")))));
        Ok(Method(Recover<DispatchObject>(Ok(Get(te3, "Indexes"))), "Append", primIgn));
        Assert.False(BoolValue(Ok(Get(primIgn, "Primary"))));
        Assert.True(BoolValue(Ok(Get(primIgn, "Unique"))));
        Assert.True(BoolValue(Ok(Get(primIgn, "Required"))));
        Assert.True(BoolValue(Ok(Get(primIgn, "IgnoreNulls"))));

        // Unrecorded transitions refuse cleanly by name:
        // 1. Primary = True after IgnoreNulls = True
        NewIndexObject bad1 = Recover<NewIndexObject>(Ok(Method(te3, "CreateIndex", "IX_Bad1")));
        Ok(Put(bad1, "IgnoreNulls", true));
        Assert.Contains("NotModelled.DraftIndexPrimaryAfterIgnoreNulls", Fail(Put(bad1, "Primary", true)).Description);

        // 2. Primary = False directly after Primary = True
        NewIndexObject bad2 = Recover<NewIndexObject>(Ok(Method(te3, "CreateIndex", "IX_Bad2")));
        Ok(Put(bad2, "Primary", true));
        Assert.Contains("NotModelled.DraftIndexClearPrimary", Fail(Put(bad2, "Primary", false)).Description);

        // 3. Required = False directly while Primary = True (without clearing Unique first)
        NewIndexObject bad3 = Recover<NewIndexObject>(Ok(Method(te3, "CreateIndex", "IX_Bad3")));
        Ok(Put(bad3, "Primary", true));
        Assert.Contains("NotModelled.DraftIndexClearRequiredWhilePrimary", Fail(Put(bad3, "Required", false)).Description);

        // 4. Reading Required or appending after Primary = True; Unique = False without setting Required
        NewIndexObject bad4 = Recover<NewIndexObject>(Ok(Method(te3, "CreateIndex", "IX_Bad4")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(bad4, "Fields"))), "Append", Recover<DispatchObject>(Ok(Method(bad4, "CreateField", "N")))));
        Ok(Put(bad4, "Primary", true));
        Ok(Put(bad4, "Unique", false));
        Assert.Contains("NotModelled.DraftIndexClearUniqueWithoutRequired", Fail(Get(bad4, "Required")).Description);
        Assert.Contains("NotModelled.DraftIndexClearUniqueWithoutRequired", Fail(Method(Recover<DispatchObject>(Ok(Get(te3, "Indexes"))), "Append", bad4)).Description);

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Deliverable3_Replay_PropCommandSetExecute_bb46830709()
    {
        // evidence/r-oledb-odbc/prop-command-set-execute (bb46830709.a1 calls 0-210):
        string path = CopyFixture(OledbV2AccdbFixture, ".accdb");
        AdoConnectionObject cn = OpenAceConnection(path, mode: 1);
        Assert.Equal(1, Int32Value(Ok(Get(cn, "State"))));

        AdoCommandObject cmd = CreateAdoCommand();
        Ok(PutRef(cmd, "ActiveConnection", cn));
        Ok(Put(cmd, "CommandText", "SELECT ID, V FROM Seq ORDER BY ID"));
        Ok(Put(cmd, "CommandType", 1));

        // Calls 14-15: verify all 88 initial Command.Properties (Name, Type, Value, Attributes).
        DispatchObject props = Recover<DispatchObject>(Ok(Get(cmd, "Properties")));
        Assert.Equal(88, Int32Value(Ok(Get(props, "Count"))));

        (string Name, int Type, int Attributes, object Value)[] expected88 =
        [
            ("Preserve on Abort", 11, 513, false),
            ("Blocking Storage Objects", 11, 513, true),
            ("Use Bookmarks", 11, 1537, false),
            ("Skip Deleted Bookmarks", 11, 513, false),
            ("Bookmark Type", 3, 513, 1),
            ("Cache Deferred Columns", 11, 513, false),
            ("Fetch Backwards", 11, 1537, false),
            ("Hold Rows", 11, 1537, false),
            ("Scroll Backwards", 11, 1537, false),
            ("Column Privileges", 11, 513, true),
            ("Preserve on Commit", 11, 513, true),
            ("Defer Column", 11, 513, true),
            ("Delay Storage Object Updates", 11, 513, true),
            ("Immobile Rows", 11, 513, false),
            ("Literal Bookmarks", 11, 513, false),
            ("Literal Row Identity", 11, 513, false),
            ("Maximum Open Rows", 3, 513, 1),
            ("Maximum Pending Rows", 3, 513, 1),
            ("Maximum Rows", 3, 513, 0),
            ("Column Writable", 11, 513, true),
            ("Memory Usage", 3, 513, 0),
            ("Notification Phases", 3, 513, 27),
            ("Bookmarks Ordered", 11, 513, false),
            ("Others' Inserts Visible", 11, 513, false),
            ("Others' Changes Visible", 11, 1537, false),
            ("Own Inserts Visible", 11, 1537, false),
            ("Own Changes Visible", 11, 1537, false),
            ("Quick Restart", 11, 1537, true),
            ("Reentrant Events", 11, 513, false),
            ("Remove Deleted Rows", 11, 513, true),
            ("Report Multiple Changes", 11, 513, true),
            ("Row Privileges", 11, 513, false),
            ("Row Threading Model", 3, 513, 1),
            ("Objects Transacted", 11, 513, true),
            ("Updatability", 3, 1537, 0),
            ("Strong Row Identity", 11, 513, false),
            ("IAccessor", 11, 513, true),
            ("IColumnsInfo", 11, 513, true),
            ("IColumnsRowset", 11, 1537, false),
            ("IConnectionPointContainer", 11, 1537, false),
            ("IRowset", 11, 513, true),
            ("IRowsetChange", 11, 1537, false),
            ("IRowsetIdentity", 11, 1537, false),
            ("IRowsetInfo", 11, 513, true),
            ("IRowsetLocate", 11, 1537, false),
            ("IRowsetResynch", 11, 513, false),
            ("IRowsetScroll", 11, 1537, false),
            ("IRowsetUpdate", 11, 1537, false),
            ("ISupportErrorInfo", 11, 1537, false),
            ("ILockBytes", 11, 1537, false),
            ("ISequentialStream", 11, 1537, true),
            ("IStorage", 11, 513, false),
            ("IStream", 11, 513, false),
            ("IRowsetIndex", 11, 1537, false),
            ("Column Set Notification", 3, 513, 3),
            ("Row Delete Notification", 3, 513, 3),
            ("Row First Change Notification", 3, 513, 3),
            ("Row Insert Notification", 3, 513, 3),
            ("Row Resynchronization Notification", 3, 513, 3),
            ("Rowset Release Notification", 3, 513, 3),
            ("Rowset Fetch Position Change Notification", 3, 513, 3),
            ("Row Undo Change Notification", 3, 513, 3),
            ("Row Undo Delete Notification", 3, 513, 3),
            ("Row Undo Insert Notification", 3, 513, 3),
            ("Row Update Notification", 3, 513, 3),
            ("Append-Only Rowset", 11, 1537, false),
            ("Change Inserted Rows", 11, 513, true),
            ("Return Pending Inserts", 11, 513, false),
            ("IConvertType", 11, 513, true),
            ("Notification Granularity", 3, 513, 2),
            ("Access Order", 3, 513, 2),
            ("Lock Mode", 3, 1537, 1),
            ("Server Data on Insert", 11, 1537, true),
            ("IRowsetCurrentIndex", 11, 1537, false),
            ("Jet OLEDB:Validate Rules On Set", 11, 1537, false),
            ("Jet OLEDB:Fat Cursor Cache Size", 3, 1537, 0),
            ("Jet OLEDB:Enable Fat Cursors", 11, 1537, false),
            ("Jet OLEDB:Partial Bulk Ops", 3, 1537, 0),
            ("Jet OLEDB:Pass Through Query Connect String", 8, 1537, ""),
            ("Jet OLEDB:ODBC Pass-Through Statement", 11, 1537, false),
            ("Jet OLEDB:Grbit Value", 3, 1537, 0),
            ("Jet OLEDB:Use Grbit", 3, 1537, 0),
            ("Jet OLEDB:Stored Query", 11, 1537, false),
            ("Jet OLEDB:Locking Granularity", 3, 1537, 2),
            ("Jet OLEDB:Bulk Transactions", 3, 1537, 0),
            ("Jet OLEDB:Inconsistent", 11, 1537, true),
            ("Jet OLEDB:Pass Through Query Bulk-Op", 11, 1537, false),
            ("Bookmarkable", 11, 1537, false),
        ];

        for (int i = 0; i < expected88.Length; i++)
        {
            DispatchObject p = Item(props, i);
            Assert.Equal(expected88[i].Name, TextValue(Ok(Get(p, "Name"))));
            Assert.Equal(expected88[i].Type, Int32Value(Ok(Get(p, "Type"))));
            Assert.Equal(expected88[i].Attributes, Int32Value(Ok(Get(p, "Attributes"))));
            Assert.Equal(expected88[i].Value, VariantScalar(Ok(Get(p, "Value"))));
        }

        // Steps 0-2 (calls 18-74): Maximum Rows = 5 (0x80040E21), 0 (S_OK), 100 (0x80040E21) -> ForwardOnly (0, 1, 2, -1, Supports(8192)=False).
        DispatchObject pMax = Item(props, "Maximum Rows");
        Assert.Equal(513, Int32Value(Ok(Get(pMax, "Attributes"))));
        AssertReadOnlyPropertyPutFail(Put(pMax, "Value", 5));
        Assert.Equal(0, Int32Value(Ok(Get(pMax, "Value"))));
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 0, expectedLockType: 1, expectedRecordCount: -1, expectedBookmark: false);

        Ok(Put(pMax, "Value", 0));
        Assert.Equal(0, Int32Value(Ok(Get(pMax, "Value"))));
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 0, expectedLockType: 1, expectedRecordCount: -1, expectedBookmark: false);

        AssertReadOnlyPropertyPutFail(Put(pMax, "Value", 100));
        Assert.Equal(0, Int32Value(Ok(Get(pMax, "Value"))));
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 0, expectedLockType: 1, expectedRecordCount: -1, expectedBookmark: false);

        // Step 3 (calls 75-93): Bookmarkable = True -> Static (3, 1, 2, 32, Supports(8192)=True).
        DispatchObject pBm = Item(props, "Bookmarkable");
        Assert.Equal(1537, Int32Value(Ok(Get(pBm, "Attributes"))));
        Ok(Put(pBm, "Value", true));
        Assert.True(BoolValue(Ok(Get(pBm, "Value"))));
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 3, expectedLockType: 1, expectedRecordCount: 32, expectedBookmark: true);

        // Step 4 (calls 94-112): Hold Rows = True -> Static (3, 1, 2, 32, Supports(8192)=True).
        DispatchObject pHold = Item(props, "Hold Rows");
        Assert.Equal(1537, Int32Value(Ok(Get(pHold, "Attributes"))));
        Ok(Put(pHold, "Value", true));
        Assert.True(BoolValue(Ok(Get(pHold, "Value"))));
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 3, expectedLockType: 1, expectedRecordCount: 32, expectedBookmark: true);

        // Step 5 (calls 113-131): Others' Changes Visible = True -> Keyset (1, 1, 2, 32, Supports(8192)=True).
        DispatchObject pOthers = Item(props, "Others' Changes Visible");
        Assert.Equal(1537, Int32Value(Ok(Get(pOthers, "Attributes"))));
        Ok(Put(pOthers, "Value", true));
        Assert.True(BoolValue(Ok(Get(pOthers, "Value"))));
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 1, expectedLockType: 1, expectedRecordCount: 32, expectedBookmark: true);

        // Step 6 (calls 132-150): Updatability = 7 on adModeRead (1) -> Keyset ReadOnly (1, 1, 2, 32, Supports(8192)=True).
        DispatchObject pUpd = Item(props, "Updatability");
        Assert.Equal(1537, Int32Value(Ok(Get(pUpd, "Attributes"))));
        Ok(Put(pUpd, "Value", 7));
        Assert.Equal(7, Int32Value(Ok(Get(pUpd, "Value"))));
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 1, expectedLockType: 1, expectedRecordCount: 32, expectedBookmark: true);

        // Step 7 (calls 151-169): Immobile Rows = True -> 0x80040E21, stays False, Execute stays Keyset ReadOnly.
        DispatchObject pImm = Item(props, "Immobile Rows");
        Assert.Equal(513, Int32Value(Ok(Get(pImm, "Attributes"))));
        AssertReadOnlyPropertyPutFail(Put(pImm, "Value", true));
        Assert.False(BoolValue(Ok(Get(pImm, "Value"))));
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 1, expectedLockType: 1, expectedRecordCount: 32, expectedBookmark: true);

        // Step 8 (calls 170-188): Literal Bookmarks = True -> 0x80040E21, stays False, Execute stays Keyset ReadOnly.
        DispatchObject pLit = Item(props, "Literal Bookmarks");
        Assert.Equal(513, Int32Value(Ok(Get(pLit, "Attributes"))));
        AssertReadOnlyPropertyPutFail(Put(pLit, "Value", true));
        Assert.False(BoolValue(Ok(Get(pLit, "Value"))));
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 1, expectedLockType: 1, expectedRecordCount: 32, expectedBookmark: true);

        // Step 9 (calls 189-207): Jet OLEDB:Nonexistent -> 0x800A0CC1 (ADODB.Properties, IErrorInfo absent), Execute stays Keyset ReadOnly.
        Failure miss = Fail(Get(props, "Item", "Jet OLEDB:Nonexistent"));
        Assert.Equal(unchecked((int)0x800A0CC1), miss.Scode);
        Assert.Equal("ADODB.Properties", miss.Source);
        Assert.False(miss.PublishesErrorInfo);
        AssertCommandExecuteState(cmd, cn, expectedCursorType: 1, expectedLockType: 1, expectedRecordCount: 32, expectedBookmark: true);

        Ok(Method(cn, "Close"));
    }

    [Fact]
    public void Deliverable3_CommandProperties_RefusesUnrecordedBoundaries()
    {
        // 1. Jet 4 MDB Command.Properties refuses by name.
        string mdbPath = TempPath(".mdb");
        DatabaseObject mdbSetup = CreateDaoDatabase(mdbPath, DbVersion40);
        Ok(Method(mdbSetup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", DbFailOnError));
        Ok(Method(mdbSetup, "Close"));

        AdoConnectionObject mdbCn = OpenAceConnection(mdbPath, mode: 1);
        AdoCommandObject mdbCmd = CreateAdoCommand();
        Ok(PutRef(mdbCmd, "ActiveConnection", mdbCn));
        Ok(Put(mdbCmd, "CommandText", "SELECT ID FROM T"));
        Assert.Contains("NotModelled.AdoCommandPropertiesMdb", Fail(Get(mdbCmd, "Properties")).Description);
        Ok(Method(mdbCn, "Close"));

        // 2. Client cursor (CursorLocation = 3) Command.Properties refuses by name.
        string accdbPath = CopyFixture(OledbV2AccdbFixture, ".accdb");
        AdoConnectionObject cliCn = CreateAdoConnection();
        Ok(Put(cliCn, "Provider", AceProvider));
        Ok(Put(cliCn, "CursorLocation", 3));
        Ok(Put(cliCn, "Mode", 1));
        DispatchObject cliProps = Recover<DispatchObject>(Ok(Get(cliCn, "Properties")));
        Ok(Put(Item(cliProps, "Data Source"), "Value", accdbPath));
        Ok(Method(cliCn, "Open"));
        AdoCommandObject cliCmd = CreateAdoCommand();
        Ok(PutRef(cliCmd, "ActiveConnection", cliCn));
        Ok(Put(cliCmd, "CommandText", "SELECT ID, V FROM Seq ORDER BY ID"));
        Assert.Contains("NotModelled.AdoCommandPropertiesClientCursor", Fail(Get(cliCmd, "Properties")).Description);
        Ok(Method(cliCn, "Close"));

        // 3. Unrecorded writable property, value, type, combination, writable mode, and action route refuse by name.
        AdoConnectionObject roCn = OpenAceConnection(accdbPath, mode: 1);
        AdoCommandObject roCmd = CreateAdoCommand();
        Ok(PutRef(roCmd, "ActiveConnection", roCn));
        Ok(Put(roCmd, "CommandText", "SELECT ID, V FROM Seq ORDER BY ID"));
        Ok(Put(roCmd, "CommandType", 1));
        DispatchObject roProps = Recover<DispatchObject>(Ok(Get(roCmd, "Properties")));

        // Unrecorded Attributes=1537 property refuses put.
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(Item(roProps, "Use Bookmarks"), "Value", true)).Kind);
        // Unrecorded value / type on recorded writable and read-only properties refuse by name.
        Assert.Contains("NotModelled.AdoCommandPropertyPutValue", Fail(Put(Item(roProps, "Bookmarkable"), "Value", false)).Description);
        Assert.Contains("NotModelled.AdoCommandPropertyPutValue", Fail(Put(Item(roProps, "Updatability"), "Value", 1)).Description);
        Assert.Contains("NotModelled.AdoCommandPropertyPutType", Fail(Put(Item(roProps, "Maximum Rows"), "Value", "5")).Description);
        Assert.Contains("NotModelled.AdoCommandPropertyPutType", Fail(Put(Item(roProps, "Bookmarkable"), "Value", 1)).Description);

        // Unrecorded combination: Hold Rows = True without Bookmarkable = True refuses on Execute.
        Ok(Put(Item(roProps, "Hold Rows"), "Value", true));
        Assert.Contains("NotModelled.AdoCommandPropertyExecuteCombination", Fail(Method(roCmd, "Execute")).Description);

        // Unrecorded SQL shapes / routes with modified Command.Properties refuse cleanly:
        // 1. Bookmarkable = True + Recordset.Open(cmd)
        AdoCommandObject roCmd2 = CreateAdoCommand();
        Ok(PutRef(roCmd2, "ActiveConnection", roCn));
        Ok(Put(roCmd2, "CommandText", "SELECT ID, V FROM Seq ORDER BY ID"));
        Ok(Put(roCmd2, "CommandType", 1));
        DispatchObject roProps2 = Recover<DispatchObject>(Ok(Get(roCmd2, "Properties")));
        Ok(Put(Item(roProps2, "Bookmarkable"), "Value", true));
        AdoRecordsetObject openViaCmdRs = CreateAdoRecordset();
        Assert.Contains("NotModelled.AdoCommandPropertyOpenRoute", Fail(Method(openViaCmdRs, "Open", roCmd2)).Description);

        // 2. SELECT @@IDENTITY, action query, adExecuteNoRecords, and non-plain-single-table GROUP BY refuse by name.
        Ok(Put(roCmd2, "CommandText", "SELECT @@IDENTITY"));
        Assert.Contains("NotModelled.AdoCommandPropertyExecuteRoute", Fail(Method(roCmd2, "Execute")).Description);
        Ok(Put(roCmd2, "CommandText", "UPDATE Seq SET V = V WHERE ID = -1"));
        Assert.Contains("NotModelled.AdoCommandPropertyExecuteRoute", Fail(Method(roCmd2, "Execute")).Description);
        Ok(Put(roCmd2, "CommandText", "SELECT ID, V FROM Seq ORDER BY ID"));
        Assert.Contains("NotModelled.AdoCommandPropertyExecuteRoute", Fail(Method(roCmd2, "Execute", Missing(), Missing(), 129)).Description);
        Ok(Put(roCmd2, "CommandText", "SELECT COUNT(*) AS C FROM Seq"));
        Assert.Contains("NotModelled.AdoCommandPropertyExecuteCursor", Fail(Method(roCmd2, "Execute")).Description);
        Ok(Method(roCn, "Close"));

        // 4. Writable Connection (Mode = 16) and non-adCmdText / Prepared Commands stay name-only
        //    (evidence/r-q-ado-misc/props-lookup-refresh 0b8d3b783c.a1 calls 38-43).
        AdoConnectionObject rwCn = OpenAceConnection(accdbPath);
        AdoCommandObject rwCmd = CreateAdoCommand();
        Ok(PutRef(rwCmd, "ActiveConnection", rwCn));
        Ok(Put(rwCmd, "CommandText", "SELECT ID, V FROM Seq ORDER BY ID"));
        Ok(Put(rwCmd, "CommandType", 1));
        DispatchObject rwProps = Recover<DispatchObject>(Ok(Get(rwCmd, "Properties")));
        Assert.Equal(88, Int32Value(Ok(Get(rwProps, "Count"))));
        Assert.Equal("Preserve on Abort", TextValue(Ok(Get(Item(rwProps, 0), "Name"))));
        Assert.Equal(FailureKind.NotImplemented, Fail(Get(Item(rwProps, 0), "Value")).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Get(rwProps, "Item", "Jet OLEDB:Nonexistent")).Kind);
        Assert.Equal(FailureKind.NotImplemented, Fail(Put(Item(rwProps, "Bookmarkable"), "Value", true)).Kind);
        Ok(Method(rwCn, "Close"));
    }

    private void AssertCommandExecuteState(
        AdoCommandObject cmd,
        AdoConnectionObject cn,
        int expectedCursorType,
        int expectedLockType,
        int expectedRecordCount,
        bool expectedBookmark)
    {
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cmd, "Execute")));
        Assert.Equal(1, Int32Value(Ok(Get(rs, "State"))));
        Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(expectedCursorType, Int32Value(Ok(Get(rs, "CursorType"))));
        Assert.Equal(expectedLockType, Int32Value(Ok(Get(rs, "LockType"))));
        Assert.Equal(2, Int32Value(Ok(Get(rs, "CursorLocation"))));
        Assert.Equal(expectedRecordCount, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(expectedBookmark, BoolValue(Ok(Method(rs, "Supports", AdBookmark))));
        List<Dictionary<string, object?>> rows = ReadAdoRows(rs);
        Assert.Equal(32, rows.Count);
        Assert.Equal(1, rows[0]["ID"]);
        Assert.Equal(32, rows[^1]["ID"]);
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(0, Int32Value(Ok(Get(errs, "Count"))));
    }

    private static void AssertReadOnlyPropertyPutFail(CallResult result)
    {
        Failure f = Fail(result);
        Assert.Equal(unchecked((int)0x80040E21), f.Scode);
        Assert.Equal("ADODB.Property", f.Source);
        Assert.Equal("Read-only property value was not set.", f.Description);
        Assert.Null(f.HelpFile);
        Assert.Equal(1240640, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);
    }

    private List<int> ReadIntColumn(DatabaseObject db, string sql)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
        List<int> values = [];
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            values.Add(Int32Value(Ok(Get(Item(flds, 0), "Value"))));
            Ok(Method(rs, "MoveNext"));
        }
        Ok(Method(rs, "Close"));
        return values;
    }

    private static object?[,] ReadGetRows2D(CallResult result)
    {
        try
        {
            NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
            Assert.Equal((ushort)(VarType.Array | VarType.Variant), v.Vt);
            nint psa = v.Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            int cols = shape[0].Count;
            int rows = shape[1].Count;
            var grid = new object?[cols, rows];
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    NativeVariant* cell = (NativeVariant*)SafeArrays.ElementPointer(psa, shape[0].Lower + c, shape[1].Lower + r);
                    grid[c, r] = (VarType)cell->Vt switch
                    {
                        VarType.I4 => unchecked((int)cell->Int64),
                        VarType.Bstr => cell->Pointer == 0 ? "" : Marshal.PtrToStringBSTR(cell->Pointer),
                        VarType.Null => DBNull.Value,
                        _ => throw new NotSupportedException($"Unexpected GetRows Vt={cell->Vt}"),
                    };
                }
            }
            return grid;
        }
        finally
        {
            result.ReleaseUntaken();
        }
    }

    [Fact]
    public void Deliverable1_R_q97_IdentityCollect_Jet4Mdb()
    {
        // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb
        // (e0c88af29b.a1: Jet 4 MDB calls 373-390, 398-400).
        // Note: MDB multi-table rollback at call 396 is governed by CalcDb.Isam TransactionCoordinator.
        string path = TempPath(".mdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DispatchObject ws = Item(Recover<DispatchObject>(Ok(Get(eng, "Workspaces"))), 0);

        DatabaseObject setup = CreateDaoDatabase(path, DbVersion40, DbLangGeneral, eng);
        Ok(Method(setup, "Execute", "CREATE TABLE CntT (ID COUNTER CONSTRAINT PK_CntT PRIMARY KEY, Tag TEXT(20))", DbFailOnError));
        Ok(Method(setup, "Execute", "CREATE TABLE CntT2 (ID COUNTER CONSTRAINT PK_CntT2 PRIMARY KEY, Tag TEXT(20))", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO CntT (Tag) VALUES ('r1')", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO CntT (Tag) VALUES ('r2')", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO CntT2 (Tag) VALUES ('r1')", DbFailOnError));
        Ok(Method(setup, "Execute", "INSERT INTO CntT2 (Tag) VALUES ('r2')", DbFailOnError));
        Ok(Method(setup, "Close"));

        DatabaseObject cnt = OpenDaoPath(path, exclusive: false, readOnly: false, eng);
        Ok(Method(ws, "BeginTrans"));

        DispatchObject crs = Recover<DispatchObject>(Ok(Method(cnt, "OpenRecordset", "SELECT * FROM CntT", DbOpenDynaset)));
        DispatchObject crsf = Recover<DispatchObject>(Ok(Get(crs, "Fields")));
        DispatchObject crsid = Item(crsf, "ID");
        DispatchObject crstag = Item(crsf, "Tag");
        Ok(Method(crs, "AddNew"));
        Assert.Equal(3, Int32Value(Ok(Get(crsid, "Value"))));
        Ok(Put(crstag, "Value", "rb-dyn"));
        Ok(Method(crs, "Update"));
        Ok(Method(crs, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(crsid, "Value"))));

        Ok(Method(cnt, "Execute", "INSERT INTO CntT (Tag) VALUES ('rb-sql')", DbFailOnError));
        Ok(Method(cnt, "Execute", "INSERT INTO CntT2 (Tag) VALUES ('rb-sql2')", DbFailOnError));

        // Calls 387-389: SELECT @@IDENTITY + Collect(VT_I4 0) -> 3 on Jet 4 MDB.
        IdentityRecordsetObject id1 = Recover<IdentityRecordsetObject>(Ok(Method(cnt, "OpenRecordset", "SELECT @@IDENTITY", DbOpenSnapshot)));
        Assert.Equal(3, Int32Value(Ok(Get(id1, "Collect", 0))));
        Ok(Method(id1, "Close"));

        Ok(Method(crs, "Close"));
        Ok(Method(ws, "CommitTrans"));

        // Follow-up insert + Collect(0) -> 5 on Jet 4 MDB.
        Ok(Method(cnt, "Execute", "INSERT INTO CntT (Tag) VALUES ('after-commit')", DbFailOnError));
        IdentityRecordsetObject id2 = Recover<IdentityRecordsetObject>(Ok(Method(cnt, "OpenRecordset", "SELECT @@IDENTITY", DbOpenSnapshot)));
        Assert.Equal(5, Int32Value(Ok(Get(id2, "Collect", 0))));
        Ok(Method(id2, "Close"));
        Ok(Method(cnt, "Close"));
    }
}
