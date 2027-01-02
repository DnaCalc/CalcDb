using System.IO.Compression;
using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 226 Phase L1A Track A (<c>M3-core</c> DAO; W-08 / W-09 / R-DAO-1 / R-CURSOR-1):
/// replays all 8 sealed DAO oracle records in <c>evidence/r-q127-dao-ado-cursor/</c> across ACCDB
/// (<c>4bcf1229bc5e2dc482b95b6e99cec7b8dfeed206de3c015a2495bd77361f6ee9</c>) and Jet 4 MDB
/// (<c>31fb0a2d6db484f421e256a135199a1239b72f263da10a3928e77aafca2735ca</c>):
/// <list type="bullet">
/// <item><c>evidence/r-q127-dao-ado-cursor/dao-collect-get-accdb</c> and <c>evidence/r-q127-dao-ado-cursor/dao-collect-get-mdb</c></item>
/// <item><c>evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb</c> and <c>evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-mdb</c></item>
/// <item><c>evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-accdb</c> and <c>evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-mdb</c></item>
/// <item><c>evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb</c> and <c>evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-mdb</c></item>
/// </list>
/// </summary>
public sealed unsafe class Wave226M3DaoTests : IDisposable
{
    private const string AccdbSha = "4bcf1229bc5e2dc482b95b6e99cec7b8dfeed206de3c015a2495bd77361f6ee9";
    private const string MdbSha = "31fb0a2d6db484f421e256a135199a1239b72f263da10a3928e77aafca2735ca";

    private const int DbOpenTable = 1;
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;
    private const int DbOpenForwardOnly = 8;
    private const int DbReadOnly = 4;
    private const int DbAppendOnly = 8;
    private const int DbFailOnError = 128;
    private const int DbForwardOnlyOpt = 256;

    private readonly EngineState _engine = new(new HostBinding(0xDA0_2260, Standalone: true, 0, 0, 0, 0, 0));
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<string> _files = [];

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].ReleaseUntaken();
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            else if (((VarType)v->Vt & VarType.Array) != 0 && v->Pointer != 0)
            {
                _ = SafeArrayDestroy(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { File.Delete(path); } catch { }
            string lockFile = Path.ChangeExtension(path, path.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase) ? ".laccdb" : ".ldb");
            try { File.Delete(lockFile); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // 1. dao-collect-get-accdb & dao-collect-get-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(AccdbSha, ".accdb")]
    [InlineData(MdbSha, ".mdb")]
    public void Dao_collect_get_error_source_and_index_matrix_matches_r_q127(string sha, string ext)
    {
        // Replays evidence/r-q127-dao-ado-cursor/dao-collect-get-accdb and
        // evidence/r-q127-dao-ado-cursor/dao-collect-get-mdb.
        DatabaseObject db = Open(sha, ext, readOnly: true);

        // Table-opened types 1, 2, 4, 8 and SELECT types 2, 4, 8: all field types + DDec38 3000 DAO.Recordset.
        foreach (int rsType in new[] { DbOpenTable, DbOpenDynaset, DbOpenSnapshot, DbOpenForwardOnly })
        {
            DispatchObject rs = OpenRs(db, "TMain", rsType);
            VerifyTMainCollectValues(rs);
            Ok(Method(rs, "Close"));
        }
        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot, DbOpenForwardOnly })
        {
            DispatchObject rs = OpenRs(db, "SELECT Id, Num, Txt, ValCol, CMemo, CBin, CGuid, DDec, DDec38 FROM TMain ORDER BY Id", rsType);
            VerifyTMainCollectValues(rs);
            Ok(Method(rs, "Close"));
        }

        // Index resolution & closed precedence on table (1) and SELECT (2).
        foreach ((string src, int rsType) in new[] { ("TMain", DbOpenTable), ("SELECT Id, Num, Txt FROM TMain ORDER BY Id", DbOpenDynaset) })
        {
            DispatchObject rs = OpenRs(db, src, rsType);
            Assert.Equal(1, Int32Value(Ok(Get(rs, "Collect", 0))));
            Assert.Equal(10, Int32Value(Ok(Get(rs, "Collect", "Num"))));
            Assert.Equal(10, Int32Value(Ok(Get(rs, "Collect", "NUM"))));
            Assert.Equal(10, Int32Value(Ok(Get(rs, "Collect", (short)1))));
            Assert.Equal(10, Int32Value(Ok(Get(rs, "Collect", (byte)1))));
            Assert.Equal(1, Int32Value(Ok(Get(rs, "Collect", false))));
            AssertDaoError(Get(rs, "Collect", true), 3265, "DAO.Fields", errorInfo: false);
            Assert.Equal(10, Int32Value(Ok(Get(rs, "Collect", 1.0))));
            Assert.Equal("a", TextValue(Ok(Get(rs, "Collect", 1.6))));
            Assert.Equal(10, Int32Value(Ok(Get(rs, "Collect", 1.0f))));
            AssertDaoError(Get(rs, "Collect", "0"), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", "1"), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", -1), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", 99), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", DBNull.Value), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", (object?)null), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", MissingSentinel.Value), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", rs), 3421, "DAO.Fields", errorInfo: false);

            // Closed check runs BEFORE index resolution (3420 DAO.Recordset, no IErrorInfo).
            Ok(Method(rs, "Close"));
            AssertDaoError(Get(rs, "Collect", 0), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", "NoSuch"), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Get(rs, "Collect", rs), 3420, "DAO.Recordset", errorInfo: false);
        }

        // Empty recordsets: valid index -> 3021 DAO.Recordset, missing -> 3265 DAO.Fields.
        foreach (int rsType in new[] { DbOpenTable, DbOpenDynaset, DbOpenSnapshot, DbOpenForwardOnly })
        {
            DispatchObject emp = OpenRs(db, "TEmpty", rsType);
            AssertDaoError(Get(emp, "Collect", 0), 3021, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Get(emp, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
            Ok(Method(emp, "Close"));
        }
        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot, DbOpenForwardOnly })
        {
            DispatchObject emp = OpenRs(db, "SELECT Id, Txt FROM TEmpty", rsType);
            AssertDaoError(Get(emp, "Collect", 0), 3021, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Get(emp, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
            Ok(Method(emp, "Close"));
        }

        // BOF and EOF: valid index -> 3021 DAO.Recordset, missing -> 3265 DAO.Fields.
        foreach ((string src, int rsType) in new[] { ("TMain", DbOpenTable), ("TMain", DbOpenDynaset), ("TMain", DbOpenSnapshot), ("SELECT Id, Num FROM TMain WHERE Id = 1", DbOpenDynaset) })
        {
            DispatchObject be = OpenRs(db, src, rsType);
            Ok(Method(be, "MovePrevious"));
            Assert.True(BoolValue(Ok(Get(be, "BOF"))));
            AssertDaoError(Get(be, "Collect", 0), 3021, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Get(be, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
            Ok(Method(be, "MoveLast"));
            Ok(Method(be, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(be, "EOF"))));
            AssertDaoError(Get(be, "Collect", 0), 3021, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Get(be, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
            Ok(Method(be, "Close"));
        }
        DispatchObject be8 = OpenRs(db, "TMain", DbOpenForwardOnly);
        while (!BoolValue(Ok(Get(be8, "EOF"))))
        {
            Ok(Method(be8, "MoveNext"));
        }
        AssertDaoError(Get(be8, "Collect", 0), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Get(be8, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
        Ok(Method(be8, "Close"));

        // SELECT expression errors: Collect -> DAO.Recordset no IErrorInfo; Field.Value -> DAO.Field with IErrorInfo.
        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            DispatchObject err = OpenRs(db, "SELECT Id, Num / Den AS Q, CLng(Txt) AS L FROM TErr ORDER BY Id", rsType);
            Ok(Method(err, "MoveNext"));
            Failure fq = AssertDaoError(Get(err, "Collect", "Q"), 11, "DAO.Recordset", errorInfo: false);
            Assert.Null(fq.HelpFile);
            Assert.Equal(-1, fq.HelpContext);
            AssertDaoError(Get(err, "Collect", "L"), 3464, "DAO.Recordset", errorInfo: false);
            AssertDaoError(FieldValue(err, "Q"), 11, "DAO.Field", errorInfo: true);
            AssertDaoError(FieldValue(err, "L"), 3464, "DAO.Field", errorInfo: true);
            Ok(Method(err, "Close"));
        }

        // Mid-scan WHERE 3071 -> Collect(0) fails 3021 DAO.Recordset, Collect("NoSuch") fails 3265 DAO.Fields.
        DispatchObject wf = OpenRs(db, "SELECT Id FROM TErr WHERE CLng(Txt) > 0", DbOpenSnapshot);
        Assert.Equal(1, Int32Value(Ok(Get(wf, "Collect", 0))));
        AssertDaoError(Method(wf, "MoveNext"), 3071, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Get(wf, "Collect", 0), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Get(wf, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
        Ok(Method(wf, "Close"));

        // Derived recordset after parent.Requery() -> 3021 DAO.Recordset / 3265 DAO.Fields.
        DispatchObject par = OpenRs(db, "TMain", DbOpenDynaset);
        DispatchObject der = Recover<DispatchObject>(Ok(Method(par, "OpenRecordset")));
        Assert.Equal(1, Int32Value(Ok(Get(der, "Collect", 0))));
        Ok(Method(par, "Requery"));
        AssertDaoError(Get(der, "Collect", 0), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Get(der, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
        Ok(Method(der, "Close"));
        Ok(Method(par, "Close"));

        // SELECT @@IDENTITY: valid index forms, bad index forms, EOF 3021 vs missing 3265.
        DispatchObject idr = OpenRs(db, "SELECT @@IDENTITY", DbOpenSnapshot);
        Assert.Equal(0, Int32Value(Ok(Get(idr, "Collect", 0))));
        Assert.Equal(0, Int32Value(Ok(Get(idr, "Collect", (short)0))));
        AssertDaoError(Get(idr, "Collect", 1), 3265, "DAO.Fields", errorInfo: false);
        AssertDaoError(Get(idr, "Collect", -1), 3265, "DAO.Fields", errorInfo: false);
        AssertDaoError(Get(idr, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
        AssertDaoError(Get(idr, "Collect", DBNull.Value), 3265, "DAO.Fields", errorInfo: false);
        AssertDaoError(Get(idr, "Collect", (object?)null), 3265, "DAO.Fields", errorInfo: false);
        AssertDaoError(Get(idr, "Collect", MissingSentinel.Value), 3265, "DAO.Fields", errorInfo: false);
        Ok(Method(idr, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(idr, "EOF"))));
        AssertDaoError(Get(idr, "Collect", 0), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Get(idr, "Collect", "NoSuch"), 3265, "DAO.Fields", errorInfo: false);
        Ok(Method(idr, "Close"));
    }

    private void VerifyTMainCollectValues(DispatchObject rs)
    {
        Assert.Equal(1, Int32Value(Ok(Get(rs, "Collect", "Id"))));
        Assert.Equal(10, Int32Value(Ok(Get(rs, "Collect", "Num"))));
        Assert.Equal("a", TextValue(Ok(Get(rs, "Collect", "Txt"))));
        Assert.Equal(10, Int32Value(Ok(Get(rs, "Collect", "ValCol"))));
        Assert.Equal("m1", TextValue(Ok(Get(rs, "Collect", "CMemo"))));
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, BytesValue(Ok(Get(rs, "Collect", "CBin"))));
        Assert.Equal("{guid {00000001-0000-0000-0000-000000000001}}", TextValue(Ok(Get(rs, "Collect", "CGuid"))));
        Assert.Equal(12.34m, DecimalValue(Ok(Get(rs, "Collect", "DDec"))));
        AssertDaoError(Get(rs, "Collect", "DDec38"), 3000, "DAO.Recordset", errorInfo: false);

        Ok(Method(rs, "MoveNext"));
        Ok(Method(rs, "MoveNext"));
        Assert.True(IsNull(Ok(Get(rs, "Collect", "DDec38"))));
        Assert.Equal(new byte[] { 0x09, 0x0A, 0x0B, 0x0C }, BytesValue(Ok(Get(rs, "Collect", "CBin"))));

        Ok(Method(rs, "MoveNext"));
        Assert.True(IsNull(Ok(Get(rs, "Collect", "CMemo"))));
        Assert.True(IsNull(Ok(Get(rs, "Collect", "CBin"))));
        Assert.True(IsNull(Ok(Get(rs, "Collect", "CGuid"))));
        Assert.True(IsNull(Ok(Get(rs, "Collect", "DDec"))));
    }

    // -------------------------------------------------------------------------
    // 2. dao-collect-put-edit-accdb & dao-collect-put-edit-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(AccdbSha, ".accdb", true)]
    [InlineData(MdbSha, ".mdb", false)]
    public void Dao_collect_put_edit_deleted_rollback_and_calc_matches_r_q127(string sha, string ext, bool isAccdb)
    {
        // Replays evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-accdb and
        // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-mdb.
        DatabaseObject db = Open(sha, ext, readOnly: false);

        // Read-only Collect put matrix: Table+dbReadOnly -> 3020; Dynaset+dbReadOnly, Snapshot, ForwardOnly, agg -> 3027.
        (string Source, int Type, int? Options, int ExpectedPutErr)[] roCases =
        [
            ("TMain", DbOpenTable, DbReadOnly, 3020),
            ("TMain", DbOpenDynaset, DbReadOnly, 3027),
            ("TMain", DbOpenSnapshot, null, 3027),
            ("TMain", DbOpenForwardOnly, null, 3027),
            ("SELECT Id, Num FROM TMain ORDER BY Id", DbOpenSnapshot, null, 3027),
            ("SELECT Id, Num FROM TMain ORDER BY Id", DbOpenForwardOnly, null, 3027),
            ("SELECT COUNT(*) AS C FROM TMain", DbOpenDynaset, null, 3027),
        ];
        foreach ((string src, int rsType, int? opts, int expectedErr) in roCases)
        {
            DispatchObject ro = opts is int o ? OpenRs(db, src, rsType, o) : OpenRs(db, src, rsType);
            AssertDaoError(Put(ro, "Collect", 0, 99), expectedErr, "DAO.Field", errorInfo: false);
            AssertDaoError(Put(ro, "Collect", "NoSuch", 99), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Put(ro, "Collect", ro, 99), 3421, "DAO.Fields", errorInfo: false);
            Ok(Method(ro, "Close"));
        }

        // Editable Collect put + Edit + AddNew + closed on Table (1), Table Dynaset (2), SELECT Dynaset (2).
        int expectedNewId = 6;
        foreach ((string src, int rsType, string tag) in new[]
        {
            ("TMain", DbOpenTable, "ed_t1"),
            ("TMain", DbOpenDynaset, "ed_t2"),
            ("SELECT Id, Num, Txt, ValCol, CMemo, CBin, CGuid, DDec, DDec38 FROM TMain ORDER BY Id", DbOpenDynaset, "ed_s2"),
        })
        {
            DispatchObject ed = OpenRs(db, src, rsType);
            // No Edit: 3421 coercion checked BEFORE 3020 no-Edit.
            AssertDaoError(Put(ed, "Collect", "Num", 99), 3020, "DAO.Field", errorInfo: false);
            AssertDaoError(Put(ed, "Collect", "NoSuch", 99), 3265, "DAO.Fields", errorInfo: false);
            AssertDaoError(Put(ed, "Collect", "Num", "notnum"), 3421, "DAO.Field", errorInfo: false);
            AssertDaoError(Put(ed, "Collect", ed, 99), 3421, "DAO.Fields", errorInfo: false);

            // During Edit:
            Ok(Method(ed, "Edit"));
            Assert.Equal(10, Int32Value(Ok(Get(ed, "Collect", "Num"))));
            AssertDaoError(Get(ed, "Collect", "DDec38"), 3000, "DAO.Recordset", errorInfo: false);
            Ok(Put(ed, "Collect", "Num", 111));
            Assert.Equal(111, Int32Value(Ok(Get(ed, "Collect", "Num"))));
            AssertDaoError(Put(ed, "Collect", "Txt", "0123456789X"), 3163, "DAO.Field", errorInfo: false);
            AssertDaoError(Put(ed, "Collect", "Num", "notnum"), 3421, "DAO.Field", errorInfo: false);
            Ok(Put(ed, "Collect", "ValCol", -5)); // ValidationRule 3316 deferred to Update()
            AssertDaoError(Put(ed, "Collect", "Id", 999), 3164, "DAO.Field", errorInfo: false);
            Failure missingPut = Fail(Put(ed, "Collect", "Num", MissingSentinel.Value));
            Assert.Equal(unchecked((int)0x80020004), missingPut.Scode);
            Assert.True(missingPut.NullExcepStrings);
            Assert.False(missingPut.PublishesErrorInfo);
            Ok(Put(ed, "Collect", "DDec38", 777));
            AssertDaoError(Get(ed, "Collect", "DDec38"), 3000, "DAO.Recordset", errorInfo: false);
            Ok(Put(ed, "Collect", "CMemo", "edited-m"));
            Ok(Put(ed, "Collect", "CBin", new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }));
            Ok(Put(ed, "Collect", "CGuid", "{11111111-1111-1111-1111-111111111111}"));
            Ok(Put(ed, "Collect", "DDec", "99.95"));
            Assert.Equal(99.95m, DecimalValue(Ok(Get(ed, "Collect", "DDec"))));
            AssertDaoError(Method(ed, "Update"), 3316, "DAO.Recordset", errorInfo: false);
            Ok(Method(ed, "CancelUpdate"));

            // During AddNew:
            Ok(Method(ed, "AddNew"));
            Assert.Equal(expectedNewId++, Int32Value(Ok(Get(ed, "Collect", "Id"))));
            Assert.True(IsNull(Ok(Get(ed, "Collect", "Num"))));
            Assert.True(IsNull(Ok(Get(ed, "Collect", "Txt"))));
            Assert.True(IsNull(Ok(Get(ed, "Collect", "DDec38"))));
            Ok(Put(ed, "Collect", "Num", 555));
            Ok(Put(ed, "Collect", "Txt", tag));
            Ok(Put(ed, "Collect", "ValCol", 5));
            Ok(Put(ed, "Collect", "DDec", "1.25"));
            Assert.Equal(555, Int32Value(Ok(Get(ed, "Collect", "Num"))));
            Ok(Method(ed, "Update"));

            // Closed Collect put fails 3420 DAO.Recordset BEFORE index lookup.
            Ok(Method(ed, "Close"));
            AssertDaoError(Put(ed, "Collect", "Num", 1), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Put(ed, "Collect", "NoSuch", 1), 3420, "DAO.Recordset", errorInfo: false);
        }

        // Expression column on SELECT dynaset: without Edit -> 3020, during Edit get -> 11, put -> 3164.
        DispatchObject exp = OpenRs(db, "SELECT Id, Num, Num + 1 AS Plus1 FROM TMain ORDER BY Id", DbOpenDynaset);
        AssertDaoError(Put(exp, "Collect", "Plus1", 5), 3020, "DAO.Field", errorInfo: false);
        Ok(Method(exp, "Edit"));
        Assert.Equal(11, Int32Value(Ok(Get(exp, "Collect", "Plus1"))));
        AssertDaoError(Put(exp, "Collect", "Plus1", 5), 3164, "DAO.Field", errorInfo: false);
        Ok(Method(exp, "CancelUpdate"));
        Ok(Method(exp, "Close"));

        // Joined SELECT dynaset: Collect get/put during Edit.
        DispatchObject jn = OpenRs(db, "SELECT TMain.Id, TMain.Num, TChild.Cid, TChild.Label FROM TMain INNER JOIN TChild ON TMain.Id = TChild.Pid ORDER BY TMain.Id", DbOpenDynaset);
        Ok(Method(jn, "Edit"));
        Assert.Equal("c1", TextValue(Ok(Get(jn, "Collect", "Label"))));
        Ok(Put(jn, "Collect", "Label", "c1x"));
        Assert.Equal("c1x", TextValue(Ok(Get(jn, "Collect", "Label"))));
        Ok(Method(jn, "CancelUpdate"));
        Ok(Method(jn, "Close"));

        // dbAppendOnly SELECT dynaset: AddNew + Collect put + Update + MoveLast + Collect get.
        DispatchObject ao = OpenRs(db, "SELECT Id, Num, Txt, ValCol FROM TMain", DbOpenDynaset, DbAppendOnly);
        Ok(Method(ao, "AddNew"));
        Ok(Put(ao, "Collect", "Num", 777));
        Ok(Put(ao, "Collect", "Txt", "append"));
        Ok(Put(ao, "Collect", "ValCol", 7));
        Ok(Method(ao, "Update"));
        Ok(Method(ao, "MoveLast"));
        Assert.Equal(777, Int32Value(Ok(Get(ao, "Collect", "Num"))));
        Assert.Equal("append", TextValue(Ok(Get(ao, "Collect", "Txt"))));
        Ok(Method(ao, "Close"));

        // Deleted rows: self-deleted Table (1) -> 3167, self-deleted SELECT (2) -> 3021, sibling-deleted SELECT & Table -> 3167.
        DispatchObject sd1 = OpenRs(db, "TMain", DbOpenTable);
        Ok(Method(sd1, "MoveLast"));
        Ok(Method(sd1, "Delete"));
        AssertDaoError(Get(sd1, "Collect", "Id"), 3167, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(sd1, "Collect", "Num", 1), 3020, "DAO.Field", errorInfo: false);
        Ok(Method(sd1, "Close"));

        DispatchObject sd2 = OpenRs(db, "SELECT Id, Num, Num + 1 AS Plus1 FROM TMain ORDER BY Id", DbOpenDynaset);
        Ok(Method(sd2, "MoveLast"));
        Ok(Method(sd2, "Delete"));
        AssertDaoError(Get(sd2, "Collect", "Id"), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Get(sd2, "Collect", "Plus1"), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(sd2, "Collect", "Num", 1), 3020, "DAO.Field", errorInfo: false);
        Ok(Method(sd2, "Close"));

        DispatchObject sib1 = OpenRs(db, "SELECT Id, Num, Num + 1 AS Plus1 FROM TMain ORDER BY Id", DbOpenDynaset);
        Ok(Method(sib1, "MoveLast"));
        DispatchObject sib2 = OpenRs(db, "SELECT Id, Num FROM TMain ORDER BY Id", DbOpenDynaset);
        Ok(Method(sib2, "MoveLast"));
        Ok(Method(sib2, "Delete"));
        Ok(Method(sib2, "Close"));
        AssertDaoError(Get(sib1, "Collect", "Id"), 3167, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Get(sib1, "Collect", "Plus1"), 3167, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(sib1, "Collect", "Num", 1), 3020, "DAO.Field", errorInfo: false);
        Ok(Method(sib1, "Close"));

        DispatchObject td1 = OpenRs(db, "TMain", DbOpenDynaset);
        Ok(Method(td1, "MoveLast"));
        DispatchObject td2 = OpenRs(db, "TMain", DbOpenDynaset);
        Ok(Method(td2, "MoveLast"));
        Ok(Method(td2, "Delete"));
        Ok(Method(td2, "Close"));
        AssertDaoError(Get(td1, "Collect", "Id"), 3167, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(td1, "Collect", "Num", 1), 3020, "DAO.Field", errorInfo: false);
        Ok(Method(td1, "Close"));

        // Post-Rollback AddNew -> EditMode = 0, Collect(...) = VT_NULL (both ACCDB and Jet 4 MDB).
        // On Jet 4 MDB, TMain has an AutoNumber PK so Rollback after AddNew without Update hits the
        // CalcDb.Isam TransactionCoordinator NotModelled.Edit.CounterWrite boundary (outside Track A
        // CalcDb.Com.Dao ownership); verify that boundary explicitly on TMain and also verify the DAO
        // SelectRecordset post-Rollback Collect VT_NULL path on non-AutoNumber TChild in Jet 4 MDB.
        WorkspaceObject ws = _engine.DefaultWorkspace;
        if (isAccdb)
        {
            DispatchObject rb = OpenRs(db, "SELECT Id, Num, Txt, ValCol FROM TMain ORDER BY Id", DbOpenDynaset);
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(rb, "AddNew"));
            Ok(Put(rb, "Collect", "Num", 888));
            Ok(Method(ws, "Rollback"));
            Assert.Equal((short)0, Int16Value(Ok(Get(rb, "EditMode"))));
            Assert.True(IsNull(Ok(Get(rb, "Collect", "Num"))));
            Ok(Method(rb, "Close"));
        }
        else
        {
            DispatchObject rbChild = OpenRs(db, "SELECT Cid, Pid, Label FROM TChild ORDER BY Cid", DbOpenDynaset);
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(rbChild, "AddNew"));
            Ok(Put(rbChild, "Collect", "Label", "rb"));
            Ok(Method(ws, "Rollback"));
            Assert.Equal((short)0, Int16Value(Ok(Get(rbChild, "EditMode"))));
            Assert.True(IsNull(Ok(Get(rbChild, "Collect", "Label"))));
            Ok(Method(rbChild, "Close"));

            DispatchObject rbAuto = OpenRs(db, "SELECT Id, Num, Txt, ValCol FROM TMain ORDER BY Id", DbOpenDynaset);
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(rbAuto, "AddNew"));
            Ok(Put(rbAuto, "Collect", "Num", 888));
            Failure counterWrite = Fail(Method(ws, "Rollback"));
            Assert.Equal(FailureKind.NotModelled, counterWrite.Kind);
            Assert.StartsWith("NotModelled.Edit.CounterWrite:", counterWrite.Description, StringComparison.Ordinal);
            Ok(Method(rbAuto, "CancelUpdate"));
            Ok(Method(ws, "CommitTrans"));
            Ok(Method(rbAuto, "Close"));
        }

        // ACCDB calculated field 10/0 -> 11 DAO.Recordset (no IErrorInfo), put during Edit -> 3164 DAO.Field.
        if (isAccdb)
        {
            Ok(Method(db, "Execute", "CREATE TABLE TCalc (Id LONG CONSTRAINT PK_TCalc PRIMARY KEY, A LONG, B LONG)", DbFailOnError));
            DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            Ok(Method(tdfs, "Refresh"));
            DispatchObject ctdf = Recover<DispatchObject>(Ok(Get(tdfs, "Item", "TCalc")));
            DispatchObject cfld = Recover<DispatchObject>(Ok(Method(ctdf, "CreateField", "CalcDiv", 4)));
            Ok(Put(cfld, "Expression", "[A] / [B]"));
            DispatchObject cflds = Recover<DispatchObject>(Ok(Get(ctdf, "Fields")));
            Ok(Method(cflds, "Append", cfld));
            Ok(Method(db, "Execute", "INSERT INTO TCalc (Id, A, B) VALUES (1, 10, 2)", DbFailOnError));
            Ok(Method(db, "Execute", "INSERT INTO TCalc (Id, A, B) VALUES (2, 10, 0)", DbFailOnError));

            DispatchObject calc = OpenRs(db, "SELECT Id, CalcDiv FROM TCalc ORDER BY Id", DbOpenDynaset);
            Assert.Equal(5, Int32Value(Ok(Get(calc, "Collect", "CalcDiv"))));
            Ok(Method(calc, "MoveNext"));
            Failure div0 = AssertDaoError(Get(calc, "Collect", "CalcDiv"), 11, "DAO.Recordset", errorInfo: false);
            Assert.Null(div0.HelpFile);
            Assert.Equal(-1, div0.HelpContext);
            Ok(Method(calc, "Edit"));
            AssertDaoError(Put(calc, "Collect", "CalcDiv", 5), 3164, "DAO.Field", errorInfo: false);
            Ok(Method(calc, "CancelUpdate"));
            Ok(Method(calc, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // 3. dao-position-table-fwd-accdb & dao-position-table-fwd-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(AccdbSha, ".accdb")]
    [InlineData(MdbSha, ".mdb")]
    public void Dao_position_table_empty_fwd_and_closed_matches_r_q127(string sha, string ext)
    {
        // Replays evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-accdb and
        // evidence/r-q127-dao-ado-cursor/dao-position-table-fwd-mdb.
        DatabaseObject db = Open(sha, ext, readOnly: false);

        // dbOpenTable on 60-row multi-page TMulti:
        DispatchObject tm = OpenRs(db, "TMulti", DbOpenTable);
        AssertDaoError(Get(tm, "AbsolutePosition"), 3251, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(tm, "AbsolutePosition", 0), 3251, "DAO.Recordset", errorInfo: false);
        // Bad-type AbsolutePosition put fails 3421 WITH IErrorInfo BEFORE 3251.
        AssertDaoError(Put(tm, "AbsolutePosition", "bad"), 3421, "DAO.Recordset", errorInfo: true);
        nint bstrBad = Marshal.StringToBSTR("bad");
        try
        {
            InvokeDaoError(tm, "AbsolutePosition", InvokeKind.PropertyPut, 3421, expectedErrorInfo: true, RawBstrPtr(bstrBad));
        }
        finally
        {
            Marshal.FreeBSTR(bstrBad);
        }

        Assert.Equal(1, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        Assert.Equal(0f, SingleValue(Ok(Get(tm, "PercentPosition"))), precision: 4);
        Ok(Method(tm, "Move", 14));
        Assert.Equal(15, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        Assert.Equal(23.333334f, SingleValue(Ok(Get(tm, "PercentPosition"))), precision: 4);
        Ok(Method(tm, "Move", 15));
        Assert.Equal(30, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        Assert.Equal(48.333332f, SingleValue(Ok(Get(tm, "PercentPosition"))), precision: 4);
        Ok(Method(tm, "Move", 15));
        Assert.Equal(45, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        Assert.Equal(73.333336f, SingleValue(Ok(Get(tm, "PercentPosition"))), precision: 4);
        Ok(Method(tm, "MoveLast"));
        Assert.Equal(60, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        Assert.Equal(98.333336f, SingleValue(Ok(Get(tm, "PercentPosition"))), precision: 4);
        Ok(Method(tm, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(tm, "EOF"))));
        Assert.Equal(100f, SingleValue(Ok(Get(tm, "PercentPosition"))), precision: 4);
        Ok(Method(tm, "MoveFirst"));
        Ok(Method(tm, "MovePrevious"));
        Assert.True(BoolValue(Ok(Get(tm, "BOF"))));
        Assert.Equal(0f, SingleValue(Ok(Get(tm, "PercentPosition"))), precision: 4);

        // Multi-page PercentPosition puts including clamping -1 and 100.1:
        foreach ((float pctIn, int expId, float expPct) in new (float, int, float)[]
        {
            (0f, 1, 0f),
            (25f, 6, 8.333333f),
            (50f, 21, 33.333332f),
            (75f, 38, 61.666668f),
            (100f, 60, 98.333336f),
            (-1f, 1, 0f),
            (100.1f, 60, 98.333336f),
        })
        {
            Ok(Put(tm, "PercentPosition", pctIn));
            Assert.False(BoolValue(Ok(Get(tm, "BOF"))));
            Assert.False(BoolValue(Ok(Get(tm, "EOF"))));
            Assert.Equal(expId, Int32Value(Ok(Get(tm, "Collect", "Id"))));
            Assert.Equal(expPct, SingleValue(Ok(Get(tm, "PercentPosition"))), precision: 4);
        }

        // Bad PercentPosition puts (Null, "abc" -> 3421 + IErrorInfo; Empty -> 0; 1e39 -> 3001 + IErrorInfo).
        AssertDaoError(Put(tm, "PercentPosition", DBNull.Value), 3421, "DAO.Recordset", errorInfo: true);
        AssertDaoError(Put(tm, "PercentPosition", "abc"), 3421, "DAO.Recordset", errorInfo: true);
        Assert.Equal(60, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        Ok(Put(tm, "PercentPosition", (object?)null));
        Assert.Equal(1, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        AssertDaoError(Put(tm, "PercentPosition", 1e39), 3001, "DAO.Recordset", errorInfo: true);
        Assert.Equal(1, Int32Value(Ok(Get(tm, "Collect", "Id"))));

        // Pending Edit / AddNew cancelled by PercentPosition put:
        Ok(Method(tm, "MoveFirst"));
        Ok(Method(tm, "Edit"));
        Assert.Equal((short)1, Int16Value(Ok(Get(tm, "EditMode"))));
        Ok(Put(tm, "PercentPosition", 50f));
        Assert.Equal((short)0, Int16Value(Ok(Get(tm, "EditMode"))));
        Assert.Equal(21, Int32Value(Ok(Get(tm, "Collect", "Id"))));

        Ok(Method(tm, "AddNew"));
        Assert.Equal((short)2, Int16Value(Ok(Get(tm, "EditMode"))));
        Ok(Put(tm, "PercentPosition", 25f));
        Assert.Equal((short)0, Int16Value(Ok(Get(tm, "EditMode"))));
        Assert.Equal(6, Int32Value(Ok(Get(tm, "Collect", "Id"))));

        // AddNew + MoveLast + Delete + PercentPosition -> 98.333336; Delete + Move(0) -> S_OK; BeforeAndAfter + MoveNext.
        Ok(Method(tm, "AddNew"));
        Ok(Put(tm, "Collect", "Id", 61));
        Ok(Put(tm, "Collect", "Pad", "row61"));
        Ok(Method(tm, "Update"));
        Assert.Equal(6, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        Ok(Method(tm, "MoveLast"));
        Ok(Method(tm, "Delete"));
        Assert.False(BoolValue(Ok(Get(tm, "BOF"))));
        Assert.False(BoolValue(Ok(Get(tm, "EOF"))));
        Assert.Equal(98.333336f, SingleValue(Ok(Get(tm, "PercentPosition"))), precision: 4);
        Ok(Put(tm, "PercentPosition", 50f));
        Assert.Equal(21, Int32Value(Ok(Get(tm, "Collect", "Id"))));

        Ok(Method(tm, "MoveFirst"));
        Ok(Method(tm, "MoveNext"));
        Ok(Method(tm, "Delete"));
        Ok(Method(tm, "Move", 0));
        Assert.False(BoolValue(Ok(Get(tm, "BOF"))));
        Assert.False(BoolValue(Ok(Get(tm, "EOF"))));
        Ok(Method(tm, "MoveNext"));
        Assert.Equal(3, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        Ok(Method(tm, "Delete"));
        Ok(Method(tm, "MovePrevious"));
        Assert.Equal(1, Int32Value(Ok(Get(tm, "Collect", "Id"))));

        Ok(Method(tm, "MoveLast"));
        Ok(Method(tm, "MoveNext"));
        Ok(Method(tm, "Move", -100));
        Assert.True(BoolValue(Ok(Get(tm, "BOF"))));
        Assert.True(BoolValue(Ok(Get(tm, "EOF"))));
        Ok(Method(tm, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(tm, "BOF"))));
        Assert.False(BoolValue(Ok(Get(tm, "EOF"))));
        Ok(Method(tm, "MoveFirst"));
        Assert.Equal(1, Int32Value(Ok(Get(tm, "Collect", "Id"))));
        Ok(Method(tm, "Close"));

        // Empty tables across types 1, 2, 4, 8:
        DispatchObject te1 = OpenRs(db, "TEmpty", DbOpenTable);
        Assert.Equal(100f, SingleValue(Ok(Get(te1, "PercentPosition"))), precision: 4);
        AssertDaoError(Put(te1, "PercentPosition", 0f), 3001, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(te1, "PercentPosition", 50f), 3001, "DAO.Recordset", errorInfo: false);
        AssertEmptyMoves3021(te1);
        Ok(Method(te1, "Close"));

        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            DispatchObject te = OpenRs(db, "TEmpty", rsType);
            AssertDaoError(Get(te, "PercentPosition"), 3021, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Put(te, "PercentPosition", 0f), 3021, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Put(te, "PercentPosition", 50f), 3021, "DAO.Recordset", errorInfo: false);
            AssertEmptyMoves3021(te);
            Ok(Method(te, "Close"));
        }

        DispatchObject te8 = OpenRs(db, "TEmpty", DbOpenForwardOnly);
        AssertDaoError(Get(te8, "PercentPosition"), 3219, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(te8, "PercentPosition", 0f), 3219, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(te8, "PercentPosition", 50f), 3219, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(te8, "Move", 0), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(te8, "Move", 1), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(te8, "MoveNext"), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(te8, "Move", -1), 3219, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(te8, "Move", int.MaxValue), 3219, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(te8, "Move", int.MinValue), 3219, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(te8, "MoveFirst"), 3219, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(te8, "MoveLast"), 3219, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(te8, "MovePrevious"), 3219, "DAO.Recordset", errorInfo: false);
        Ok(Method(te8, "Close"));

        // Non-empty ForwardOnly: Table (8), SELECT (8), and SELECT Snapshot + Options=256:
        foreach ((string src, int rsType, int? opts) in new (string, int, int?)[]
        {
            ("TMain", DbOpenForwardOnly, null),
            ("SELECT Id, Num FROM TMain ORDER BY Id", DbOpenForwardOnly, null),
            ("SELECT Id, Num FROM TMain ORDER BY Id", DbOpenSnapshot, DbForwardOnlyOpt),
        })
        {
            DispatchObject fw = opts is int o ? OpenRs(db, src, rsType, o) : OpenRs(db, src, rsType);
            AssertDaoError(Get(fw, "AbsolutePosition"), 3219, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Put(fw, "AbsolutePosition", 0), 3219, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Get(fw, "PercentPosition"), 3219, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Put(fw, "PercentPosition", 0f), 3219, "DAO.Recordset", errorInfo: false);
            Ok(Method(fw, "Move", 0));
            Assert.Equal(1, Int32Value(Ok(Get(fw, "Collect", "Id"))));
            Ok(Method(fw, "Move", 2));
            Assert.Equal(3, Int32Value(Ok(Get(fw, "Collect", "Id"))));
            AssertDaoError(Method(fw, "Move", -1), 3219, "DAO.Recordset", errorInfo: false);
            Assert.Equal(3, Int32Value(Ok(Get(fw, "Collect", "Id"))));
            AssertDaoError(Method(fw, "MovePrevious"), 3219, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(fw, "MoveFirst"), 3219, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(fw, "MoveLast"), 3219, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(fw, "Move", int.MaxValue), 3219, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(fw, "Move", int.MinValue), 3219, "DAO.Recordset", errorInfo: false);
            Assert.Equal(3, Int32Value(Ok(Get(fw, "Collect", "Id"))));
            Ok(Method(fw, "MoveNext"));
            Assert.False(BoolValue(Ok(Get(fw, "EOF"))));
            Ok(Method(fw, "Close"));
        }

        // Closed recordsets across types 1, 2, 4, 8: all 10 position/move ops fail 3420 DAO.Recordset.
        foreach (int rsType in new[] { DbOpenTable, DbOpenDynaset, DbOpenSnapshot, DbOpenForwardOnly })
        {
            DispatchObject cl = OpenRs(db, "TMain", rsType);
            Ok(Method(cl, "Close"));
            AssertDaoError(Get(cl, "AbsolutePosition"), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Put(cl, "AbsolutePosition", 0), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Get(cl, "PercentPosition"), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Put(cl, "PercentPosition", 0f), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(cl, "Move", 0), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(cl, "Move", 1), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(cl, "MoveFirst"), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(cl, "MoveLast"), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(cl, "MoveNext"), 3420, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(cl, "MovePrevious"), 3420, "DAO.Recordset", errorInfo: false);
        }
    }

    private void AssertEmptyMoves3021(DispatchObject rs)
    {
        AssertDaoError(Method(rs, "Move", 0), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(rs, "Move", 1), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(rs, "Move", -1), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(rs, "Move", int.MaxValue), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(rs, "Move", int.MinValue), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(rs, "MoveFirst"), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(rs, "MoveLast"), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(rs, "MoveNext"), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(rs, "MovePrevious"), 3021, "DAO.Recordset", errorInfo: false);
    }

    // -------------------------------------------------------------------------
    // 4. dao-position-dynaset-select-edges-accdb & dao-position-dynaset-select-edges-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(AccdbSha, ".accdb")]
    [InlineData(MdbSha, ".mdb")]
    public void Dao_position_dynaset_select_edges_and_coercions_matches_r_q127(string sha, string ext)
    {
        // Replays evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb and
        // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-mdb.
        DatabaseObject db = Open(sha, ext, readOnly: false);

        // Pending Edit / AddNew cancellation by AbsolutePosition / PercentPosition put on table & SELECT dynasets:
        foreach (string src in new[] { "TMain", "SELECT Id, Num, Txt, ValCol FROM TMain ORDER BY Id" })
        {
            DispatchObject pe = OpenRs(db, src, DbOpenDynaset);
            Ok(Method(pe, "MoveLast"));
            Ok(Method(pe, "MoveFirst"));
            Ok(Method(pe, "Edit"));
            Assert.Equal((short)1, Int16Value(Ok(Get(pe, "EditMode"))));
            Assert.Equal(0, Int32Value(Ok(Get(pe, "AbsolutePosition"))));
            Assert.Equal(0f, SingleValue(Ok(Get(pe, "PercentPosition"))), precision: 4);
            Ok(Put(pe, "AbsolutePosition", 2));
            Assert.Equal((short)0, Int16Value(Ok(Get(pe, "EditMode"))));
            Assert.Equal(2, Int32Value(Ok(Get(pe, "AbsolutePosition"))));
            Assert.Equal(3, Int32Value(Ok(Get(pe, "Collect", "Id"))));
            Ok(Method(pe, "Edit"));
            Ok(Put(pe, "PercentPosition", 60f));
            Assert.Equal((short)0, Int16Value(Ok(Get(pe, "EditMode"))));
            Assert.Equal(3, Int32Value(Ok(Get(pe, "AbsolutePosition"))));
            Assert.Equal(4, Int32Value(Ok(Get(pe, "Collect", "Id"))));
            Ok(Method(pe, "AddNew"));
            Assert.Equal((short)2, Int16Value(Ok(Get(pe, "EditMode"))));
            Assert.Equal(3, Int32Value(Ok(Get(pe, "AbsolutePosition"))));
            Assert.Equal(60f, SingleValue(Ok(Get(pe, "PercentPosition"))), precision: 4);
            Ok(Put(pe, "AbsolutePosition", 1));
            Assert.Equal((short)0, Int16Value(Ok(Get(pe, "EditMode"))));
            Assert.Equal(1, Int32Value(Ok(Get(pe, "AbsolutePosition"))));
            Assert.Equal(2, Int32Value(Ok(Get(pe, "Collect", "Id"))));
            Ok(Method(pe, "AddNew"));
            Ok(Put(pe, "PercentPosition", 40f));
            Assert.Equal((short)0, Int16Value(Ok(Get(pe, "EditMode"))));
            Assert.Equal(2, Int32Value(Ok(Get(pe, "AbsolutePosition"))));
            Assert.Equal(3, Int32Value(Ok(Get(pe, "Collect", "Id"))));
            Ok(Method(pe, "Close"));
        }

        // Single-table SELECT dynaset after AddNew + Delete:
        DispatchObject ms2 = OpenRs(db, "SELECT Id, Num, Txt, ValCol FROM TMain ORDER BY Id", DbOpenDynaset);
        Ok(Method(ms2, "MoveLast"));
        Ok(Method(ms2, "AddNew"));
        Ok(Put(ms2, "Collect", "Num", 60));
        Ok(Put(ms2, "Collect", "Txt", "f"));
        Ok(Put(ms2, "Collect", "ValCol", 60));
        Ok(Method(ms2, "Update"));
        Assert.Equal(6, Int32Value(Ok(Get(ms2, "RecordCount"))));
        Assert.Equal(4, Int32Value(Ok(Get(ms2, "AbsolutePosition"))));
        Assert.Equal(66.666664f, SingleValue(Ok(Get(ms2, "PercentPosition"))), precision: 4);
        Ok(Put(ms2, "PercentPosition", 50f));
        Assert.Equal(3, Int32Value(Ok(Get(ms2, "AbsolutePosition"))));
        Assert.Equal(50f, SingleValue(Ok(Get(ms2, "PercentPosition"))), precision: 4);
        Assert.Equal(4, Int32Value(Ok(Get(ms2, "Collect", "Id"))));
        Ok(Method(ms2, "MoveLast"));
        Ok(Method(ms2, "Delete"));
        Assert.Equal(5, Int32Value(Ok(Get(ms2, "RecordCount"))));
        Assert.Equal(-1, Int32Value(Ok(Get(ms2, "AbsolutePosition"))));
        AssertDaoError(Get(ms2, "PercentPosition"), 3021, "DAO.Recordset", errorInfo: false);
        Ok(Put(ms2, "AbsolutePosition", 1));
        Assert.Equal(1, Int32Value(Ok(Get(ms2, "AbsolutePosition"))));
        Assert.Equal(20f, SingleValue(Ok(Get(ms2, "PercentPosition"))), precision: 4);
        Assert.Equal(2, Int32Value(Ok(Get(ms2, "Collect", "Id"))));
        Ok(Put(ms2, "PercentPosition", 50f));
        Assert.Equal(2, Int32Value(Ok(Get(ms2, "AbsolutePosition"))));
        Assert.Equal(40f, SingleValue(Ok(Get(ms2, "PercentPosition"))), precision: 4);
        Ok(Method(ms2, "Move", 1));
        Assert.Equal(4, Int32Value(Ok(Get(ms2, "Collect", "Id"))));
        Ok(Method(ms2, "Close"));

        // Joined SELECT dynaset after Delete:
        DispatchObject js2 = OpenRs(db, "SELECT TMain.Id, TChild.Cid, TChild.Label FROM TMain INNER JOIN TChild ON TMain.Id = TChild.Pid ORDER BY TMain.Id", DbOpenDynaset);
        Ok(Method(js2, "MoveLast"));
        Ok(Method(js2, "Delete"));
        Assert.Equal(2, Int32Value(Ok(Get(js2, "RecordCount"))));
        Assert.Equal(-1, Int32Value(Ok(Get(js2, "AbsolutePosition"))));
        AssertDaoError(Get(js2, "PercentPosition"), 3021, "DAO.Recordset", errorInfo: false);
        Ok(Put(js2, "AbsolutePosition", 0));
        Assert.Equal(101, Int32Value(Ok(Get(js2, "Collect", "Cid"))));
        Ok(Put(js2, "PercentPosition", 50f));
        Assert.Equal(102, Int32Value(Ok(Get(js2, "Collect", "Cid"))));
        Ok(Method(js2, "Move", -1));
        Assert.Equal(101, Int32Value(Ok(Get(js2, "Collect", "Cid"))));
        Ok(Method(js2, "Close"));

        // dbAppendOnly SELECT dynaset empty & after AddNew + MoveLast:
        DispatchObject aos2 = OpenRs(db, "SELECT Id, Num, Txt, ValCol FROM TMain", DbOpenDynaset, DbAppendOnly);
        Assert.Equal(0, Int32Value(Ok(Get(aos2, "RecordCount"))));
        Assert.Equal(-1, Int32Value(Ok(Get(aos2, "AbsolutePosition"))));
        AssertDaoError(Get(aos2, "PercentPosition"), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(aos2, "AbsolutePosition", 0), 3021, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Put(aos2, "PercentPosition", 0f), 3021, "DAO.Recordset", errorInfo: false);
        Ok(Method(aos2, "AddNew"));
        Ok(Put(aos2, "Collect", "Num", 70));
        Ok(Put(aos2, "Collect", "Txt", "ao"));
        Ok(Put(aos2, "Collect", "ValCol", 70));
        Ok(Method(aos2, "Update"));
        Ok(Method(aos2, "MoveLast"));
        Assert.Equal(1, Int32Value(Ok(Get(aos2, "RecordCount"))));
        Assert.Equal(0, Int32Value(Ok(Get(aos2, "AbsolutePosition"))));
        Assert.Equal(0f, SingleValue(Ok(Get(aos2, "PercentPosition"))), precision: 4);
        Ok(Put(aos2, "AbsolutePosition", 0));
        Ok(Put(aos2, "PercentPosition", 50f));
        Ok(Method(aos2, "Close"));

        // BeforeAndAfter recovery on table (2, 4) and SELECT (2, 4):
        foreach ((string src, int rsType) in new[]
        {
            ("TMain", DbOpenDynaset),
            ("TMain", DbOpenSnapshot),
            ("SELECT Id, Num FROM TMain ORDER BY Id", DbOpenDynaset),
            ("SELECT Id, Num FROM TMain ORDER BY Id", DbOpenSnapshot),
        })
        {
            DispatchObject ba = OpenRs(db, src, rsType);
            Ok(Method(ba, "MoveLast"));
            Ok(Method(ba, "MoveNext"));
            Ok(Method(ba, "Move", -100));
            Assert.True(BoolValue(Ok(Get(ba, "BOF"))));
            Assert.True(BoolValue(Ok(Get(ba, "EOF"))));
            Assert.Equal(-1, Int32Value(Ok(Get(ba, "AbsolutePosition"))));
            AssertDaoError(Get(ba, "PercentPosition"), 3021, "DAO.Recordset", errorInfo: false);
            AssertDaoError(Method(ba, "Move", 0), 3021, "DAO.Recordset", errorInfo: false);
            Assert.True(BoolValue(Ok(Get(ba, "BOF"))));
            Assert.True(BoolValue(Ok(Get(ba, "EOF"))));
            Ok(Method(ba, "Move", 1));
            Assert.False(BoolValue(Ok(Get(ba, "BOF"))));
            Assert.False(BoolValue(Ok(Get(ba, "EOF"))));
            Ok(Method(ba, "Move", -1));
            Assert.True(BoolValue(Ok(Get(ba, "BOF"))));
            Assert.False(BoolValue(Ok(Get(ba, "EOF"))));
            Ok(Method(ba, "MoveNext"));
            Assert.False(BoolValue(Ok(Get(ba, "BOF"))));
            Assert.False(BoolValue(Ok(Get(ba, "EOF"))));
            Ok(Method(ba, "MovePrevious"));
            Assert.True(BoolValue(Ok(Get(ba, "BOF"))));
            Assert.False(BoolValue(Ok(Get(ba, "EOF"))));
            Ok(Method(ba, "MoveFirst"));
            Assert.Equal(1, Int32Value(Ok(Get(ba, "Collect", "Id"))));
            Ok(Method(ba, "Close"));
        }

        // Requery & Clone.Requery recovery:
        DispatchObject rq = OpenRs(db, "TMain", DbOpenDynaset);
        Ok(Method(rq, "MoveNext"));
        Ok(Method(rq, "Requery"));
        Ok(Method(rq, "MovePrevious"));
        Assert.True(BoolValue(Ok(Get(rq, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rq, "EOF"))));
        Ok(Method(rq, "Requery"));
        Ok(Method(rq, "Move", -1));
        Assert.True(BoolValue(Ok(Get(rq, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rq, "EOF"))));
        DispatchObject cl = Recover<DispatchObject>(Ok(Method(rq, "Clone")));
        Ok(Method(cl, "Requery"));
        Ok(Method(cl, "MoveNext"));
        Assert.Equal(1, Int32Value(Ok(Get(cl, "Collect", "Id"))));
        Ok(Put(cl, "AbsolutePosition", 0));
        Assert.Equal(1, Int32Value(Ok(Get(cl, "Collect", "Id"))));
        Ok(Method(cl, "FindFirst", "Id = 2"));
        Assert.False(BoolValue(Ok(Get(cl, "NoMatch"))));
        Assert.Equal(2, Int32Value(Ok(Get(cl, "Collect", "Id"))));
        Ok(Method(cl, "Close"));
        Ok(Method(rq, "Close"));

        // FROM-less scalar snapshot (3219):
        DispatchObject sc = OpenRs(db, "SELECT 1 AS X", DbOpenSnapshot);
        Ok(Method(sc, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(sc, "EOF"))));
        AssertDaoError(Put(sc, "AbsolutePosition", 0), 3219, "DAO.Recordset", errorInfo: false);
        Assert.True(BoolValue(Ok(Get(sc, "EOF"))));
        AssertDaoError(Get(sc, "Collect", 0), 3021, "DAO.Recordset", errorInfo: false);
        Ok(Method(sc, "MovePrevious"));
        Assert.False(BoolValue(Ok(Get(sc, "BOF"))));
        AssertDaoError(Put(sc, "PercentPosition", 0f), 3219, "DAO.Recordset", errorInfo: false);
        Assert.Equal(1, Int32Value(Ok(Get(sc, "Collect", 0))));
        Ok(Method(sc, "Close"));

        // Residual WHERE before first move:
        DispatchObject rw = OpenRs(db, "SELECT Id, Pad FROM TMulti WHERE Id Mod 2 = 0", DbOpenDynaset);
        Assert.Equal(1, Int32Value(Ok(Get(rw, "RecordCount"))));
        Ok(Put(rw, "AbsolutePosition", 0));
        Assert.Equal(0, Int32Value(Ok(Get(rw, "AbsolutePosition"))));
        Assert.Equal(2, Int32Value(Ok(Get(rw, "Collect", "Id"))));
        Ok(Put(rw, "PercentPosition", 50f));
        Assert.Equal(0, Int32Value(Ok(Get(rw, "AbsolutePosition"))));
        Assert.Equal(2, Int32Value(Ok(Get(rw, "Collect", "Id"))));
        Ok(Method(rw, "Close"));

        // VariantChangeType coercions & invalid StartBookmark on table dynaset and SELECT dynaset:
        foreach (string src in new[] { "TMain", "SELECT Id, Num FROM TMain ORDER BY Id" })
        {
            DispatchObject argRs = OpenRs(db, src, DbOpenDynaset);
            Ok(Method(argRs, "MoveLast"));
            Ok(Method(argRs, "MoveFirst"));
            int byRefOne = 1;
            short byRefZeroI2 = 0;
            nint bstrZero = Marshal.StringToBSTR("0");
            try
            {
                InvokeOk(argRs, "AbsolutePosition", InvokeKind.PropertyPut, RawInt16(1));
                Assert.Equal(1, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                InvokeOk(argRs, "AbsolutePosition", InvokeKind.PropertyPut, RawByte(1));
                InvokeOk(argRs, "AbsolutePosition", InvokeKind.PropertyPut, RawBool(false));
                Assert.Equal(0, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                InvokeOk(argRs, "AbsolutePosition", InvokeKind.PropertyPut, RawSingle(1f));
                Assert.Equal(1, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                InvokeOk(argRs, "AbsolutePosition", InvokeKind.PropertyPut, RawCurrency(10_000));
                Assert.Equal(1, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                InvokeOk(argRs, "AbsolutePosition", InvokeKind.PropertyPut, RawDate(1.0));
                Assert.Equal(1, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                InvokeDaoError(argRs, "AbsolutePosition", InvokeKind.PropertyPut, 3001, expectedErrorInfo: true, RawDouble(1e20));
                InvokeOk(argRs, "AbsolutePosition", InvokeKind.PropertyPut, RawByRef(VarType.I4, (nint)(&byRefOne)));
                Assert.Equal(1, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));

                InvokeOk(argRs, "PercentPosition", InvokeKind.PropertyPut, RawInt16(50));
                Assert.Equal(3, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                InvokeOk(argRs, "PercentPosition", InvokeKind.PropertyPut, RawByte(50));
                InvokeOk(argRs, "PercentPosition", InvokeKind.PropertyPut, RawBool(false));
                Assert.Equal(0, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                InvokeOk(argRs, "PercentPosition", InvokeKind.PropertyPut, RawCurrency(500_000));
                Assert.Equal(3, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                InvokeOk(argRs, "PercentPosition", InvokeKind.PropertyPut, RawDate(50.0));
                Assert.Equal(3, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));

                Ok(Method(argRs, "MoveFirst"));
                InvokeOk(argRs, "Move", InvokeKind.Method, RawSingle(1f));
                Assert.Equal(1, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                Ok(Method(argRs, "MoveFirst"));
                InvokeOk(argRs, "Move", InvokeKind.Method, RawCurrency(10_000));
                Assert.Equal(1, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));
                Ok(Method(argRs, "MoveFirst"));
                InvokeOk(argRs, "Move", InvokeKind.Method, RawDate(1.0));
                Assert.Equal(1, Int32Value(Ok(Get(argRs, "AbsolutePosition"))));

                InvokeOk(argRs, "MoveLast", InvokeKind.Method, RawInt32(0));
                InvokeOk(argRs, "MoveLast", InvokeKind.Method, RawByte(0));
                InvokeOk(argRs, "MoveLast", InvokeKind.Method, RawDouble(0.0));
                InvokeOk(argRs, "MoveLast", InvokeKind.Method, RawBool(false));
                InvokeDaoError(argRs, "MoveLast", InvokeKind.Method, 3421, expectedErrorInfo: true, RawNull());
                InvokeOk(argRs, "MoveLast", InvokeKind.Method, RawEmpty());
                InvokeOk(argRs, "MoveLast", InvokeKind.Method, RawBstrPtr(bstrZero));
                InvokeOk(argRs, "MoveLast", InvokeKind.Method, RawByRef(VarType.I2, (nint)(&byRefZeroI2)));

                Ok(Method(argRs, "MoveFirst"));
                AssertDaoError(Method(argRs, "Move", 1, "abc"), 3159, "DAO.Recordset", errorInfo: false);
                AssertDaoError(Method(argRs, "Move", 1, 0), 3159, "DAO.Recordset", errorInfo: false);
                AssertDaoError(Method(argRs, "Move", 1, true), 3159, "DAO.Recordset", errorInfo: false);
                AssertDaoError(Method(argRs, "Move", int.MaxValue, new byte[] { 1, 0, 0, 0 }), 3159, "DAO.Recordset", errorInfo: false);
            }
            finally
            {
                Marshal.FreeBSTR(bstrZero);
            }
            Ok(Method(argRs, "Close"));
        }

        // Invalid StartBookmark on dbOpenTable (1):
        DispatchObject sbt1 = OpenRs(db, "TMain", DbOpenTable);
        AssertDaoError(Method(sbt1, "Move", 1, 0), 3159, "DAO.Recordset", errorInfo: false);
        AssertDaoError(Method(sbt1, "Move", 1, new byte[] { 1, 0, 0, 0 }), 3159, "DAO.Recordset", errorInfo: false);
        Ok(Method(sbt1, "Close"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private sealed class MissingSentinel
    {
        public static readonly MissingSentinel Value = new();
    }

    private DatabaseObject Open(string sha, string ext, bool readOnly)
    {
        string gz = Path.Combine(RepoRoot(), "evidence", "artifacts", sha + ".gz");
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w226-dao-{Guid.NewGuid():N}{ext}");
        using (FileStream src = File.OpenRead(gz))
        using (var gzip = new GZipStream(src, CompressionMode.Decompress))
        using (FileStream dst = File.Create(path))
        {
            gzip.CopyTo(dst);
        }
        _files.Add(path);
        DatabaseObject db = Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.OpenDatabase([Arg(path), Arg(false), Arg(readOnly)])));
        db.Workspace.Transactions.Clock = static () => TimeSpan.Zero;
        _databases.Add(db);
        return db;
    }

    private DispatchObject OpenRs(DatabaseObject db, string source, int rsType) =>
        Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", source, rsType)));

    private DispatchObject OpenRs(DatabaseObject db, string source, int rsType, int options) =>
        Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", source, rsType, options)));

    private CallResult FieldValue(DispatchObject rs, string name)
    {
        CallResult fieldsRes = Ok(Get(rs, "Fields"));
        try
        {
            DispatchObject fields = Peek<DispatchObject>(fieldsRes);
            CallResult fieldRes = Ok(Get(fields, "Item", name));
            try
            {
                DispatchObject field = Peek<DispatchObject>(fieldRes);
                return Get(field, "Value");
            }
            finally
            {
                fieldRes.ReleaseUntaken();
            }
        }
        finally
        {
            fieldsRes.ReleaseUntaken();
        }
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "evidence")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }
        return dir ?? throw new DirectoryNotFoundException("Repository root with evidence/ not found.");
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Dispatch, (VarType)v.Vt);
        T? obj = ComObject.Recover<T>(v.Pointer);
        Assert.NotNull(obj);
        _owned.Add(result);
        return obj!;
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case null:
                v->Vt = (ushort)VarType.Empty;
                break;
            case DBNull:
                v->Vt = (ushort)VarType.Null;
                break;
            case MissingSentinel:
                v->Vt = (ushort)VarType.Error;
                v->Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND);
                break;
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case short s:
                v->Vt = (ushort)VarType.I2;
                v->Int64 = (ushort)s;
                break;
            case byte b:
                v->Vt = (ushort)VarType.UI1;
                v->Int64 = b;
                break;
            case bool bo:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = bo ? 0xFFFF : 0;
                break;
            case float f:
                v->Vt = (ushort)VarType.R4;
                v->Int64 = BitConverter.SingleToUInt32Bits(f);
                break;
            case double d:
                v->Vt = (ushort)VarType.R8;
                v->Int64 = BitConverter.DoubleToInt64Bits(d);
                break;
            case string str:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(str);
                break;
            case byte[] bytes:
                nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
                if (bytes.Length > 0)
                {
                    bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
                }
                v->Vt = (ushort)(VarType.Array | VarType.UI1);
                v->Pointer = psa;
                break;
            case ComObject obj:
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = obj.Head(0);
                break;
            default:
                throw new NotSupportedException(value.GetType().Name);
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        nint[] cells = [.. args.Select(Arg)];
        return target.Run(target.Declaration.Member(member, kind), cells);
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyGet, args);
    private CallResult Put(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.PropertyPut, args);
    private CallResult Method(DispatchObject target, string member, params object?[] args) => Call(target, member, InvokeKind.Method, args);

    private static CallResult Ok(CallResult result)
    {
        Assert.Null(result.Failure);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private static Failure AssertDaoError(CallResult result, int expectedNumber, string expectedSource, bool errorInfo)
    {
        Assert.NotNull(result.Failure);
        Failure f = result.Failure!;
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(errorInfo, f.PublishesErrorInfo);
        return f;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int value = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short value = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static float SingleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        float value = BitConverter.Int32BitsToSingle(unchecked((int)v.Int64));
        result.ReleaseUntaken();
        return value;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool value = unchecked((short)v.Int64) != 0;
        result.ReleaseUntaken();
        return value;
    }

    private static bool IsNull(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        bool isNull = (VarType)v.Vt == VarType.Null;
        result.ReleaseUntaken();
        return isNull;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = new(Bstrs.Chars(v.Pointer));
        result.ReleaseUntaken();
        return text;
    }

    private static byte[] BytesValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        byte[] copy = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), shape[0].Count).ToArray();
        result.ReleaseUntaken();
        return copy;
    }

    private static decimal DecimalValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Decimal, (VarType)v.Vt);
        Assert.True(OwnedVariant.TryReadDecimal(v, out DecimalValue dv, out _));
        result.ReleaseUntaken();
        return new decimal((int)(dv.Low64 & 0xFFFF_FFFF), (int)(dv.Low64 >> 32), (int)dv.High32, dv.Negative, dv.Scale);
    }

    private static void InvokeOk(DispatchObject target, string member, InvokeKind kind, params NativeVariant[] args)
    {
        int dispId = target.Declaration.Member(member, kind).MemberId;
        int n = args.Length;
        NativeVariant* rev = stackalloc NativeVariant[Math.Max(1, n)];
        for (int i = 0; i < n; i++)
        {
            rev[i] = args[n - 1 - i];
        }
        int namedPropPut = -3;
        var disp = new DispParams
        {
            Args = n > 0 ? (nint)rev : 0,
            NamedArgs = kind == InvokeKind.PropertyPut ? (nint)(&namedPropPut) : 0,
            ArgCount = (uint)n,
            NamedArgCount = kind == InvokeKind.PropertyPut ? 1u : 0u,
        };
        NativeVariant res = default;
        ExcepInfo excep = default;
        uint argErr = 0;
        _ = SetErrorInfo(0, 0);
        int hr = target.Invoke(dispId, (ushort)kind, &disp, &res, &excep, &argErr);
        try
        {
            Assert.Equal(HResults.S_OK, hr);
        }
        finally
        {
            _ = VariantClear(&res);
            FreeExcep(excep);
        }
    }

    private static void InvokeDaoError(DispatchObject target, string member, InvokeKind kind, int expectedNumber, bool expectedErrorInfo, params NativeVariant[] args)
    {
        int dispId = target.Declaration.Member(member, kind).MemberId;
        int n = args.Length;
        NativeVariant* rev = stackalloc NativeVariant[Math.Max(1, n)];
        for (int i = 0; i < n; i++)
        {
            rev[i] = args[n - 1 - i];
        }
        int namedPropPut = -3;
        var disp = new DispParams
        {
            Args = n > 0 ? (nint)rev : 0,
            NamedArgs = kind == InvokeKind.PropertyPut ? (nint)(&namedPropPut) : 0,
            ArgCount = (uint)n,
            NamedArgCount = kind == InvokeKind.PropertyPut ? 1u : 0u,
        };
        NativeVariant res = default;
        ExcepInfo excep = default;
        uint argErr = 0;
        _ = SetErrorInfo(0, 0);
        int hr = target.Invoke(dispId, (ushort)kind, &disp, &res, &excep, &argErr);
        int errHr = GetErrorInfo(0, out nint errInfo);
        try
        {
            Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
            Assert.Equal(unchecked((int)0x800A0000) | expectedNumber, excep.Scode);
            Assert.Equal(expectedErrorInfo, errHr == HResults.S_OK && errInfo != 0);
        }
        finally
        {
            if (errInfo != 0)
            {
                Marshal.Release(errInfo);
            }
            _ = VariantClear(&res);
            FreeExcep(excep);
        }
    }

    private static void FreeExcep(ExcepInfo excep)
    {
        if (excep.Source != 0)
        {
            Marshal.FreeBSTR(excep.Source);
        }
        if (excep.Description != 0)
        {
            Marshal.FreeBSTR(excep.Description);
        }
        if (excep.HelpFile != 0)
        {
            Marshal.FreeBSTR(excep.HelpFile);
        }
    }

    private static NativeVariant RawEmpty() => default;
    private static NativeVariant RawNull() => new() { Vt = (ushort)VarType.Null };
    private static NativeVariant RawInt32(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };
    private static NativeVariant RawInt16(short v) => new() { Vt = (ushort)VarType.I2, Int64 = (ushort)v };
    private static NativeVariant RawByte(byte v) => new() { Vt = (ushort)VarType.UI1, Int64 = v };
    private static NativeVariant RawSingle(float v) => new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToUInt32Bits(v) };
    private static NativeVariant RawDouble(double v) => new() { Vt = (ushort)VarType.R8, Int64 = BitConverter.DoubleToInt64Bits(v) };
    private static NativeVariant RawDate(double v) => new() { Vt = (ushort)VarType.Date, Int64 = BitConverter.DoubleToInt64Bits(v) };
    private static NativeVariant RawCurrency(long scaled) => new() { Vt = (ushort)VarType.Currency, Int64 = scaled };
    private static NativeVariant RawBool(bool v) => new() { Vt = (ushort)VarType.Bool, Int64 = v ? 0xFFFF : 0 };
    private static NativeVariant RawBstrPtr(nint bstr) => new() { Vt = (ushort)VarType.Bstr, Pointer = bstr };
    private static NativeVariant RawByRef(VarType inner, nint ptr) => new() { Vt = (ushort)(VarType.ByRef | inner), Pointer = ptr };

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayDestroy(nint psa);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(NativeVariant* pvarg);

    [DllImport("oleaut32.dll")]
    private static extern int SetErrorInfo(uint dwReserved, nint perrinfo);

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint dwReserved, out nint pperrinfo);

    private readonly List<CallResult> _owned = [];

    private static T Peek<T>(CallResult result) where T : ComObject
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Dispatch, (VarType)v.Vt);
        T? obj = ComObject.Recover<T>(v.Pointer);
        Assert.NotNull(obj);
        return obj!;
    }
}
