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
/// Wave 216 Track 1 (<c>R-CURSOR-1 CUR-POP</c>, <c>CUR-POS</c>, <c>R-DAO-1</c>, <c>W-08</c>):
/// replays all 16 sealed ACCDB and Jet 4 MDB records in <c>evidence/r-q117-dao-count-and-positions/</c>:
/// <list type="bullet">
///   <item><c>evidence/r-q117-dao-count-and-positions/plain-accdb</c>, <c>evidence/r-q117-dao-count-and-positions/plain-mdb</c></item>
///   <item><c>evidence/r-q117-dao-count-and-positions/summary-accdb</c>, <c>evidence/r-q117-dao-count-and-positions/summary-mdb</c></item>
///   <item><c>evidence/r-q117-dao-count-and-positions/join-union-pivot-accdb</c>, <c>evidence/r-q117-dao-count-and-positions/join-union-pivot-mdb</c></item>
///   <item><c>evidence/r-q117-dao-count-and-positions/large-window-accdb</c>, <c>evidence/r-q117-dao-count-and-positions/large-window-mdb</c></item>
///   <item><c>evidence/r-q117-dao-count-and-positions/empty-table-accdb</c>, <c>evidence/r-q117-dao-count-and-positions/empty-table-mdb</c></item>
///   <item><c>evidence/r-q117-dao-count-and-positions/positions-get-accdb</c>, <c>evidence/r-q117-dao-count-and-positions/positions-get-mdb</c></item>
///   <item><c>evidence/r-q117-dao-count-and-positions/positions-put-shapes-accdb</c>, <c>evidence/r-q117-dao-count-and-positions/positions-put-shapes-mdb</c></item>
///   <item><c>evidence/r-q117-dao-count-and-positions/positions-put-args-edges-accdb</c>, <c>evidence/r-q117-dao-count-and-positions/positions-put-args-edges-mdb</c></item>
/// </list>
/// </summary>
public sealed unsafe class Wave216DaoCountAndPositionsTests : IDisposable
{
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;
    private const int DbOpenForwardOnly = 8;

    private const string DefCursorAccdb = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";
    private const string DefCursorMdb = "af2f812ccca59485010332dfa1dea88a41aec02f070d61373c18905ec48d8c06";
    private const string LargeWindowAccdb = "cde7b712cc54e824851b29bf6e711b875a9018edb83b623b81a13a3798799ddb";
    private const string LargeWindowMdb = "eee913ea990a36212602b75bdfa22b91ca84ed57104f48ca748c310ad79f1e75";
    private const string EmptyTableAccdb = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65";
    private const string EmptyTableMdb = "64d22d8d6148f353a24a7bb060e7e9f632ea9b902a9512284656fc76e144a20b";

    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];
    private readonly EngineState _engine = new(new HostBinding(0xDA0_7E72, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i].Ptr);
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
        foreach (string file in _files)
        {
            try
            {
                File.Delete(file);
            }
            catch
            {
            }
        }
    }

    // -------------------------------------------------------------------------
    // 1. plain-accdb & plain-mdb (Dynaset 2, Snapshot 4, ForwardOnly 8)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorAccdb, ".accdb")]
    [InlineData(DefCursorMdb, ".mdb")]
    public void Plain_RecordCount_modes_match_sealed_records_on_accdb_and_mdb(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext);

        // Dynaset (2)
        AssertCountLadder(db, "SELECT ID, N FROM T", DbOpenDynaset, open: 1, bof: 1, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT A, B FROM H", DbOpenDynaset, open: 1, bof: 1, next1: 4, next2: 4, last: 4);
        AssertCountLadder(db, "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset, open: 1, bof: 1, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, N FROM T ORDER BY N", DbOpenDynaset, open: 1, bof: 1, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, N FROM T ORDER BY N DESC", DbOpenDynaset, open: 1, bof: 1, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, D FROM T ORDER BY D", DbOpenDynaset, open: 8, bof: 8, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, N FROM T ORDER BY ID + 0", DbOpenDynaset, open: 8, bof: 8, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, N FROM T WHERE ID >= 3", DbOpenDynaset, open: 1, bof: 1, next1: 6, next2: 6, last: 6);
        AssertCountLadder(db, "SELECT ID, N FROM T WHERE Fl = True", DbOpenDynaset, open: 1, bof: 1, next1: 2, next2: 3, last: 4);
        // Dynaset indexed range + unindexed residual: candidate count 6 at open/BOF/MoveFirst, drops to 3 on MoveNext.
        AssertCountLadder(db, "SELECT ID, N FROM T WHERE ID >= 3 AND Fl = True", DbOpenDynaset, open: 6, bof: 6, next1: 3, next2: 3, last: 3);
        AssertCountLadder(db, "SELECT d.ID FROM (SELECT ID, N FROM T WHERE ID <= 4) AS d", DbOpenDynaset, open: 1, bof: 1, next1: 4, next2: 4, last: 4);
        AssertCountLadder(db, "SELECT d.ID FROM (SELECT ID, N FROM T WHERE ID <= 4) AS d ORDER BY d.ID", DbOpenDynaset, open: 1, bof: 1, next1: 4, next2: 4, last: 4);

        // Snapshot (4)
        AssertCountLadder(db, "SELECT ID, N FROM T", DbOpenSnapshot, open: 1, bof: 1, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT A, B FROM H", DbOpenSnapshot, open: 1, bof: 1, next1: 4, next2: 4, last: 4);
        AssertCountLadder(db, "SELECT ID, N FROM T ORDER BY ID", DbOpenSnapshot, open: 8, bof: 8, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, N FROM T ORDER BY N", DbOpenSnapshot, open: 8, bof: 8, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, N FROM T ORDER BY N DESC", DbOpenSnapshot, open: 8, bof: 8, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, D FROM T ORDER BY D", DbOpenSnapshot, open: 8, bof: 8, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, N FROM T ORDER BY ID + 0", DbOpenSnapshot, open: 8, bof: 8, next1: 8, next2: 8, last: 8);
        AssertCountLadder(db, "SELECT ID, N FROM T WHERE ID >= 3", DbOpenSnapshot, open: 1, bof: 1, next1: 2, next2: 3, last: 6);
        AssertCountLadder(db, "SELECT ID, N FROM T WHERE Fl = True", DbOpenSnapshot, open: 1, bof: 1, next1: 2, next2: 3, last: 4);
        AssertCountLadder(db, "SELECT ID, N FROM T WHERE ID >= 3 AND Fl = True", DbOpenSnapshot, open: 1, bof: 1, next1: 2, next2: 3, last: 3);
        AssertCountLadder(db, "SELECT d.ID FROM (SELECT ID, N FROM T WHERE ID <= 4) AS d", DbOpenSnapshot, open: 1, bof: 1, next1: 2, next2: 3, last: 4);
        AssertCountLadder(db, "SELECT d.ID FROM (SELECT ID, N FROM T WHERE ID <= 4) AS d ORDER BY d.ID", DbOpenSnapshot, open: 4, bof: 4, next1: 4, next2: 4, last: 4);

        // FROM-less scalar (Dynaset & Snapshot): 1 on row 0, -1 at BOF and EOF.
        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            SelectRecordsetObject noFrom = OpenSelect(db, "SELECT 1 AS X", rsType);
            Assert.Equal(1, Int32Value(Ok(Get(noFrom, "RecordCount"))));
            Ok(Method(noFrom, "MovePrevious"));
            Assert.True(BoolValue(Ok(Get(noFrom, "BOF"))));
            Assert.Equal(-1, Int32Value(Ok(Get(noFrom, "RecordCount"))));
            Ok(Method(noFrom, "MoveFirst"));
            Assert.Equal(1, Int32Value(Ok(Get(noFrom, "RecordCount"))));
            Ok(Method(noFrom, "MoveLast"));
            Assert.Equal(1, Int32Value(Ok(Get(noFrom, "RecordCount"))));
            Ok(Method(noFrom, "MoveNext"));
            Assert.True(BoolValue(Ok(Get(noFrom, "EOF"))));
            Assert.Equal(-1, Int32Value(Ok(Get(noFrom, "RecordCount"))));
            Ok(Method(noFrom, "MoveFirst"));
            Assert.Equal(1, Int32Value(Ok(Get(noFrom, "RecordCount"))));
            Ok(Method(noFrom, "Close"));

            // Empty query: RC=0, BOF=True, EOF=True, MoveFirst -> 3021.
            SelectRecordsetObject empty = OpenSelect(db, "SELECT ID, N FROM T WHERE ID < 0", rsType);
            Assert.Equal(0, Int32Value(Ok(Get(empty, "RecordCount"))));
            Assert.True(BoolValue(Ok(Get(empty, "BOF"))));
            Assert.True(BoolValue(Ok(Get(empty, "EOF"))));
            AssertDaoError(Method(empty, "MoveFirst"), 3021, publishesErrorInfo: false);
            Assert.Equal(0, Int32Value(Ok(Get(empty, "RecordCount"))));
            Ok(Method(empty, "Close"));
        }

        // ForwardOnly (8): streams 1..N and returns -1 at EOF (0 when empty) across all shapes.
        foreach ((string sql, int expectedRows) in new (string, int)[]
        {
            ("SELECT ID, N FROM T", 8),
            ("SELECT A, B FROM H", 4),
            ("SELECT ID, N FROM T ORDER BY ID", 8),
            ("SELECT ID, D FROM T ORDER BY D", 8),
            ("SELECT ID, N FROM T ORDER BY ID + 0", 8),
            ("SELECT ID, N FROM T WHERE ID >= 3", 6),
            ("SELECT ID, N FROM T WHERE Fl = True", 4),
            ("SELECT ID, N FROM T WHERE ID >= 3 AND Fl = True", 3),
            ("SELECT ID, N FROM T WHERE ID = 2", 1),
            ("SELECT 1 AS X", 1),
            ("SELECT d.ID FROM (SELECT ID, N FROM T WHERE ID <= 4) AS d", 4),
            ("SELECT d.ID FROM (SELECT ID, N FROM T WHERE ID <= 4) AS d ORDER BY d.ID", 4),
        })
        {
            SelectRecordsetObject fwd = OpenSelect(db, sql, DbOpenForwardOnly);
            for (int expected = 1; expected <= expectedRows; expected++)
            {
                Assert.Equal(expected, Int32Value(Ok(Get(fwd, "RecordCount"))));
                Ok(Method(fwd, "MoveNext"));
            }
            Assert.True(BoolValue(Ok(Get(fwd, "EOF"))));
            Assert.Equal(-1, Int32Value(Ok(Get(fwd, "RecordCount"))));
            Ok(Method(fwd, "Close"));
        }

        SelectRecordsetObject emptyFwd = OpenSelect(db, "SELECT ID, N FROM T WHERE ID < 0", DbOpenForwardOnly);
        Assert.Equal(0, Int32Value(Ok(Get(emptyFwd, "RecordCount"))));
        Assert.True(BoolValue(Ok(Get(emptyFwd, "BOF"))));
        Assert.True(BoolValue(Ok(Get(emptyFwd, "EOF"))));
        Ok(Method(emptyFwd, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. summary-accdb & summary-mdb (GROUP BY, HAVING, Aggregates, DISTINCT, DISTINCTROW, TOP)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorAccdb, ".accdb")]
    [InlineData(DefCursorMdb, ".mdb")]
    public void Summary_RecordCount_modes_match_sealed_records_on_accdb_and_mdb(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext);

        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            // Ungrouped aggregates: 1 even on empty input unless HAVING fails -> 0.
            foreach (string aggSql in new[]
            {
                "SELECT Count(*) AS C FROM T",
                "SELECT Count(*) AS C FROM T WHERE ID < 0",
                "SELECT Sum(N) AS Total FROM T",
                "SELECT Sum(N) AS Total FROM T WHERE ID < 0",
                "SELECT Count(*) AS C FROM T HAVING Count(*) > 0",
            })
            {
                SelectRecordsetObject rs = OpenSelect(db, aggSql, rsType);
                Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));
                Ok(Method(rs, "MoveLast"));
                Assert.Equal(1, Int32Value(Ok(Get(rs, "RecordCount"))));
                Ok(Method(rs, "Close"));
            }

            SelectRecordsetObject aggEmpty = OpenSelect(db, "SELECT Count(*) AS C FROM T HAVING Count(*) > 8", rsType);
            Assert.Equal(0, Int32Value(Ok(Get(aggEmpty, "RecordCount"))));
            Ok(Method(aggEmpty, "Close"));

            // GROUP BY without HAVING/TOP: Eager Full (Mode 1).
            AssertCountLadder(db, "SELECT N, Count(*) AS C FROM T GROUP BY N", rsType, 7, 7, 7, 7, 7);
            AssertCountLadder(db, "SELECT N, Count(*) AS C FROM T GROUP BY N ORDER BY N", rsType, 7, 7, 7, 7, 7);
            AssertCountLadder(db, "SELECT N, Count(*) AS C FROM T WHERE ID >= 3 GROUP BY N", rsType, 5, 5, 5, 5, 5);
            AssertCountLadder(db, "SELECT DISTINCT N, Count(*) AS C FROM T GROUP BY N", rsType, 7, 7, 7, 7, 7);
            AssertCountLadder(db, "SELECT A, Count(*) AS C FROM H GROUP BY A", rsType, 3, 3, 3, 3, 3);

            // GROUP BY with HAVING or TOP / TOP PERCENT: Row-by-Row (Mode 3).
            AssertCountLadder(db, "SELECT N, Count(*) AS C FROM T GROUP BY N HAVING Count(*) > 0", rsType, 1, 1, 2, 3, 7);
            AssertCountLadder(db, "SELECT N, Count(*) AS C FROM T GROUP BY N HAVING Count(*) > 0 ORDER BY N", rsType, 1, 1, 2, 3, 7);
            AssertCountLadder(db, "SELECT TOP 4 N, Count(*) AS C FROM T GROUP BY N", rsType, 1, 1, 2, 3, 4);
            AssertCountLadder(db, "SELECT TOP 50 PERCENT N, Count(*) AS C FROM T GROUP BY N ORDER BY N", rsType, 1, 1, 2, 3, 4);

            // DISTINCT: non-unique index -> Mode 3; unique/PK index -> Mode 2 (both Dynaset & Snapshot); unindexed/heap -> Mode 1.
            AssertCountLadder(db, "SELECT DISTINCT N FROM T", rsType, 1, 1, 2, 3, 7);
            AssertCountLadder(db, "SELECT DISTINCT N FROM T ORDER BY N", rsType, 1, 1, 2, 3, 7);
            AssertCountLadder(db, "SELECT DISTINCT ID FROM T ORDER BY ID", rsType, 1, 1, 8, 8, 8);
            AssertCountLadder(db, "SELECT DISTINCT D FROM T ORDER BY D", rsType, 5, 5, 5, 5, 5);
            AssertCountLadder(db, "SELECT DISTINCT A FROM H ORDER BY A", rsType, 3, 3, 3, 3, 3);

            // DISTINCTROW: matches plain SELECT (unordered -> Mode 2; Dynaset indexed ORDER BY -> Mode 2; Snapshot ORDER BY or unindexed -> Mode 1).
            AssertCountLadder(db, "SELECT DISTINCTROW N FROM T", rsType, 1, 1, 8, 8, 8);
            int distRowOrdOpen = rsType == DbOpenDynaset ? 1 : 8;
            AssertCountLadder(db, "SELECT DISTINCTROW N FROM T ORDER BY N", rsType, distRowOrdOpen, distRowOrdOpen, 8, 8, 8);
            AssertCountLadder(db, "SELECT DISTINCTROW ID FROM T ORDER BY ID", rsType, distRowOrdOpen, distRowOrdOpen, 8, 8, 8);
            AssertCountLadder(db, "SELECT DISTINCTROW D FROM T ORDER BY D", rsType, 8, 8, 8, 8, 8);
            AssertCountLadder(db, "SELECT DISTINCTROW A FROM H ORDER BY A", rsType, 4, 4, 4, 4, 4);

            // TOP / TOP PERCENT / DISTINCT TOP: Row-by-Row (Mode 3).
            AssertCountLadder(db, "SELECT DISTINCT TOP 3 N FROM T", rsType, 1, 1, 2, 3, 3);
            AssertCountLadder(db, "SELECT DISTINCT TOP 3 ID FROM T ORDER BY ID", rsType, 1, 1, 2, 3, 3);
            AssertCountLadder(db, "SELECT DISTINCT TOP 3 D FROM T ORDER BY D", rsType, 1, 1, 2, 3, 3);
            AssertCountLadder(db, "SELECT TOP 3 ID, N FROM T", rsType, 1, 1, 2, 3, 3);
            AssertCountLadder(db, "SELECT TOP 3 ID, N FROM T ORDER BY ID", rsType, 1, 1, 2, 3, 3);
            AssertCountLadder(db, "SELECT TOP 50 PERCENT ID, N FROM T ORDER BY ID", rsType, 1, 1, 2, 3, 4);
            AssertCountLadder(db, "SELECT TOP 50 PERCENT ID, N FROM T ORDER BY N", rsType, 1, 1, 2, 3, 5);
            AssertCountLadder(db, "SELECT TOP 100 PERCENT ID, N FROM T ORDER BY ID", rsType, 1, 1, 2, 3, 8);
        }
    }

    // -------------------------------------------------------------------------
    // 3. join-union-pivot-accdb & join-union-pivot-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorAccdb, ".accdb")]
    [InlineData(DefCursorMdb, ".mdb")]
    public void Join_Union_And_Pivot_RecordCount_modes_match_sealed_records_on_accdb_and_mdb(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext);

        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            // Joins without ORDER BY -> Mode 3; with ORDER BY -> Mode 1.
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA INNER JOIN CH ON PA.ID = CH.PID", rsType, 1, 1, 2, 3, 3);
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA INNER JOIN CH ON PA.ID = CH.PID ORDER BY PA.ID, CH.ID", rsType, 3, 3, 3, 3, 3);
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA LEFT JOIN CH ON PA.ID = CH.PID", rsType, 1, 1, 2, 3, 4);
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA LEFT JOIN CH ON PA.ID = CH.PID ORDER BY PA.ID, CH.ID", rsType, 4, 4, 4, 4, 4);
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA RIGHT JOIN CH ON PA.ID = CH.PID", rsType, 1, 1, 2, 3, 3);
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA RIGHT JOIN CH ON PA.ID = CH.PID ORDER BY PA.ID, CH.ID", rsType, 3, 3, 3, 3, 3);
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM CH RIGHT JOIN PA ON PA.ID = CH.PID", rsType, 1, 1, 2, 3, 4);
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM CH RIGHT JOIN PA ON PA.ID = CH.PID ORDER BY PA.ID, CH.ID", rsType, 4, 4, 4, 4, 4);
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA, CH WHERE PA.ID = CH.PID", rsType, 1, 1, 2, 3, 3);
            AssertCountLadder(db, "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA, CH WHERE PA.ID = CH.PID ORDER BY PA.ID, CH.ID", rsType, 3, 3, 3, 3, 3);

            // Joined GROUP BY / HAVING / DISTINCT / TOP:
            AssertCountLadder(db, "SELECT PA.ID, Count(CH.ID) AS C FROM PA LEFT JOIN CH ON PA.ID = CH.PID GROUP BY PA.ID", rsType, 3, 3, 3, 3, 3);
            AssertCountLadder(db, "SELECT PA.ID, Count(CH.ID) AS C FROM PA LEFT JOIN CH ON PA.ID = CH.PID GROUP BY PA.ID HAVING Count(*) > 0 ORDER BY PA.ID", rsType, 1, 1, 2, 3, 3);
            AssertCountLadder(db, "SELECT DISTINCT PA.ID FROM PA LEFT JOIN CH ON PA.ID = CH.PID ORDER BY PA.ID", rsType, 3, 3, 3, 3, 3);
            AssertCountLadder(db, "SELECT DISTINCT PA.ID FROM CH RIGHT JOIN PA ON PA.ID = CH.PID ORDER BY PA.ID", rsType, 3, 3, 3, 3, 3);

            // UNION / UNION ALL (incl. 3-arm and mixed UNION / UNION ALL):
            AssertCountLadder(db, "SELECT ID, N FROM T UNION SELECT ID, N FROM T", rsType, 8, 8, 8, 8, 8);
            AssertCountLadder(db, "SELECT ID FROM T WHERE ID <= 2 UNION SELECT ID + 10 FROM T WHERE ID = 3 UNION SELECT ID + 20 FROM T WHERE ID > 6 ORDER BY ID", rsType, 5, 5, 5, 5, 5);
            AssertCountLadder(db, "SELECT ID, N FROM T UNION ALL SELECT ID, N FROM T", rsType, 1, 1, 2, 3, 16);
            AssertCountLadder(db, "SELECT ID, N FROM T UNION ALL SELECT ID, N FROM T ORDER BY ID", rsType, 16, 16, 16, 16, 16);
            AssertCountLadder(db, "SELECT ID FROM T WHERE ID <= 2 UNION ALL SELECT ID + 10 FROM T WHERE ID = 3 UNION ALL SELECT ID + 20 FROM T WHERE ID > 6", rsType, 1, 1, 2, 3, 5);
            AssertCountLadder(db, "SELECT ID FROM T WHERE ID <= 2 UNION ALL SELECT ID + 10 FROM T WHERE ID = 3 UNION ALL SELECT ID + 20 FROM T WHERE ID > 6 ORDER BY ID", rsType, 5, 5, 5, 5, 5);
            AssertCountLadder(db, "SELECT ID FROM T UNION SELECT ID FROM T UNION ALL SELECT ID FROM T", rsType, 1, 1, 2, 3, 16);
            AssertCountLadder(db, "SELECT ID FROM T UNION ALL SELECT ID FROM T UNION SELECT ID FROM T", rsType, 8, 8, 8, 8, 8);

            // TRANSFORM ... PIVOT (all variants stream row-by-row Mode 3):
            AssertCountLadder(db, "TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N PIVOT Fl", rsType, 1, 1, 2, 3, 7);
            AssertCountLadder(db, "TRANSFORM Sum(ID) SELECT DISTINCT N FROM T GROUP BY N PIVOT Fl", rsType, 1, 1, 2, 3, 7);
            AssertCountLadder(db, "TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N ORDER BY N DESC PIVOT Fl", rsType, 1, 1, 2, 3, 7);
            SelectRecordsetObject pivotFixed = OpenSelect(db, "TRANSFORM Sum(ID) SELECT Fl FROM T GROUP BY Fl PIVOT Cd IN ('c1','c2')", rsType);
            Assert.Equal(1, Int32Value(Ok(Get(pivotFixed, "RecordCount"))));
            Ok(Method(pivotFixed, "MoveNext"));
            Assert.Equal(2, Int32Value(Ok(Get(pivotFixed, "RecordCount"))));
            Ok(Method(pivotFixed, "MoveLast"));
            Assert.Equal(2, Int32Value(Ok(Get(pivotFixed, "RecordCount"))));
            Ok(Method(pivotFixed, "Close"));
            SelectRecordsetObject pivotEmpty = OpenSelect(db, "TRANSFORM Sum(ID) SELECT N FROM T WHERE ID < 0 GROUP BY N PIVOT Cd IN ('c1','c2')", rsType);
            Assert.Equal(0, Int32Value(Ok(Get(pivotEmpty, "RecordCount"))));
            Ok(Method(pivotEmpty, "Close"));
        }
    }

    // -------------------------------------------------------------------------
    // 4. large-window-accdb & large-window-mdb (512-row table Big)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(LargeWindowAccdb, ".accdb")]
    [InlineData(LargeWindowMdb, ".mdb")]
    public void Large_window_500_row_chunk_and_streaming_frontiers_match_sealed_records(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext);

        // Mode 2 (Chunked 500): 1 -> 501 (row 1) -> 501 (row 500) -> 512 (row 501, second 500-row chunk!) -> 512.
        foreach ((string sql, int rsType, int total) in new (string, int, int)[]
        {
            ("SELECT ID FROM Big", DbOpenDynaset, 512),
            ("SELECT ID FROM Big", DbOpenSnapshot, 512),
            ("SELECT ID FROM Big ORDER BY ID", DbOpenDynaset, 512),
            ("SELECT ID FROM Big ORDER BY ID DESC", DbOpenDynaset, 512),
            ("SELECT ID FROM Big WHERE ID > 5", DbOpenDynaset, 507),
            ("SELECT DISTINCT ID FROM Big ORDER BY ID", DbOpenDynaset, 512),
            ("SELECT DISTINCT ID FROM Big ORDER BY ID", DbOpenSnapshot, 512),
        })
        {
            SelectRecordsetObject rs = OpenSelect(db, sql, rsType);
            AssertPos(rs, rc: 1, abs: 0, pct: 0f);
            Ok(Method(rs, "MoveNext"));
            AssertPos(rs, rc: 501, abs: 1, pct: (float)(100.0 / 501));
            Ok(Method(rs, "Move", 499));
            AssertPos(rs, rc: 501, abs: 500, pct: (float)(50000.0 / 501));
            Ok(Method(rs, "MoveNext"));
            AssertPos(rs, rc: total, abs: 501, pct: (float)(50100.0 / total));
            Ok(Method(rs, "MoveLast"));
            AssertPos(rs, rc: total, abs: total - 1, pct: (float)((total - 1) * 100.0 / total));
            Ok(Method(rs, "MoveFirst"));
            AssertPos(rs, rc: total, abs: 0, pct: 0f);
            Ok(Method(rs, "Close"));
        }

        // Mode 3 (Row-by-Row) on Big: TOP 505 & UNION ALL: 1 -> 2 -> 501 -> 502 -> N.
        foreach ((string sql, int total) in new (string, int)[]
        {
            ("SELECT TOP 505 ID FROM Big ORDER BY ID", 505),
            ("SELECT ID FROM Big UNION ALL SELECT ID FROM Big", 1024),
        })
        {
            foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
            {
                SelectRecordsetObject rs = OpenSelect(db, sql, rsType);
                AssertPos(rs, rc: 1, abs: 0, pct: 0f);
                Ok(Method(rs, "MoveNext"));
                AssertPos(rs, rc: 2, abs: 1, pct: 50f);
                Ok(Method(rs, "Move", 499));
                AssertPos(rs, rc: 501, abs: 500, pct: (float)(50000.0 / 501));
                Ok(Method(rs, "MoveNext"));
                AssertPos(rs, rc: 502, abs: 501, pct: (float)(50100.0 / 502));
                Ok(Method(rs, "MoveLast"));
                AssertPos(rs, rc: total, abs: total - 1, pct: (float)((total - 1) * 100.0 / total));
                Ok(Method(rs, "Close"));
            }
        }

        // Mode 1 (Eager Full) on Big: GROUP BY ID -> 512 at open.
        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            SelectRecordsetObject rs = OpenSelect(db, "SELECT ID, Count(*) AS C FROM Big GROUP BY ID", rsType);
            AssertPos(rs, rc: 512, abs: 0, pct: 0f);
            Ok(Method(rs, "MoveNext"));
            AssertPos(rs, rc: 512, abs: 1, pct: (float)(100.0 / 512));
            Ok(Method(rs, "Close"));
        }

        // Mode 4 (ForwardOnly) on Big: 1 -> 2 -> 501 -> 502.
        SelectRecordsetObject fwd = OpenSelect(db, "SELECT ID FROM Big", DbOpenForwardOnly);
        Assert.Equal(1, Int32Value(Ok(Get(fwd, "RecordCount"))));
        Ok(Method(fwd, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(fwd, "RecordCount"))));
        Ok(Method(fwd, "Move", 499));
        Assert.Equal(501, Int32Value(Ok(Get(fwd, "RecordCount"))));
        Ok(Method(fwd, "MoveNext"));
        Assert.Equal(502, Int32Value(Ok(Get(fwd, "RecordCount"))));
        Ok(Method(fwd, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. empty-table-accdb & empty-table-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(EmptyTableAccdb, ".accdb")]
    [InlineData(EmptyTableMdb, ".mdb")]
    public void Empty_table_and_empty_query_shapes_report_zero_and_fail_3021_on_positions(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext);

        string[] sources =
        [
            "E",
            "SELECT id, g FROM E",
            "SELECT DISTINCT g FROM E ORDER BY g",
            "SELECT TOP 3 id, g FROM E ORDER BY g DESC, id",
            "SELECT g, Count(*) AS C FROM E GROUP BY g",
            "SELECT E.id, L.name FROM E INNER JOIN L ON E.g = L.id",
            "SELECT L.id AS LID, E.id AS EID FROM L RIGHT JOIN E ON L.id = E.g ORDER BY E.id",
            "SELECT id, g FROM E UNION ALL SELECT id, g FROM E",
            "TRANSFORM Sum(id) SELECT g FROM E GROUP BY g PIVOT id IN (1,2)",
        ];

        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            foreach (string src in sources)
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", src, rsType)));
                Assert.Equal(0, Int32Value(Ok(Get(rs, "RecordCount"))));
                Assert.Equal(-1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                AssertDaoError(Get(rs, "PercentPosition"), 3021, publishesErrorInfo: false);
                Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
                Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
                AssertDaoError(Put(rs, "PercentPosition", 50), 3021, publishesErrorInfo: false);
                AssertDaoError(Put(rs, "AbsolutePosition", 0), 3021, publishesErrorInfo: false);
                Assert.Equal(0, Int32Value(Ok(Get(rs, "RecordCount"))));
                Assert.Equal(-1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                Ok(Method(rs, "Close"));
            }
        }
    }

    // -------------------------------------------------------------------------
    // 6. positions-get & positions-put-shapes (ACCDB & MDB)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorAccdb, ".accdb")]
    [InlineData(DefCursorMdb, ".mdb")]
    public void Shape_independent_AbsolutePosition_and_PercentPosition_get_and_put_match_sealed_records(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext);

        (string Source, int DynOpen, int DynNext, int SnapOpen, int SnapNext, int Total)[] shapes =
        [
            ("SELECT ID, N FROM T", 1, 8, 1, 8, 8),
            ("SELECT ID, N FROM T ORDER BY ID", 1, 8, 8, 8, 8),
            ("SELECT DISTINCT N FROM T ORDER BY N", 1, 2, 1, 2, 7),
            ("SELECT TOP 3 ID, N FROM T ORDER BY N DESC, ID", 1, 2, 1, 2, 3),
            ("SELECT N, Count(*) AS C FROM T GROUP BY N", 7, 7, 7, 7, 7),
            ("SELECT N, Count(*) AS C FROM T GROUP BY N HAVING Count(*) > 0 ORDER BY N", 1, 2, 1, 2, 7),
            ("SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA INNER JOIN CH ON PA.ID = CH.PID", 1, 2, 1, 2, 3),
            ("SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA LEFT JOIN CH ON PA.ID = CH.PID ORDER BY PA.ID, CH.ID", 4, 4, 4, 4, 4),
            ("SELECT PA.ID AS PAID, CH.ID AS CHID FROM CH RIGHT JOIN PA ON PA.ID = CH.PID ORDER BY PA.ID, CH.ID", 4, 4, 4, 4, 4),
            ("SELECT ID, N FROM T UNION SELECT ID, N FROM T", 8, 8, 8, 8, 8),
            ("SELECT ID, N FROM T UNION ALL SELECT ID, N FROM T", 1, 2, 1, 2, 16),
            ("SELECT ID, N FROM T UNION ALL SELECT ID, N FROM T ORDER BY ID", 16, 16, 16, 16, 16),
            ("TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N PIVOT Fl", 1, 2, 1, 2, 7),
        ];

        foreach ((string sql, int dynOpen, int dynNext, int snapOpen, int snapNext, int total) in shapes)
        {
            foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
            {
                int expOpen = rsType == DbOpenDynaset ? dynOpen : snapOpen;
                int expNext = rsType == DbOpenDynaset ? dynNext : snapNext;

                SelectRecordsetObject rs = OpenSelect(db, sql, rsType);
                AssertPos(rs, rc: expOpen, abs: 0, pct: 0f);
                // Put never populates beyond current RecordCount:
                Ok(Method(rs, "MoveNext"));
                AssertPos(rs, rc: expNext, abs: 1, pct: (float)(100.0 / expNext));

                Ok(Put(rs, "AbsolutePosition", 0));
                AssertPos(rs, rc: expNext, abs: 0, pct: 0f);

                int halfOrd = Math.Min((int)(50f * expNext / 100f), expNext - 1);
                Ok(Put(rs, "PercentPosition", 50));
                AssertPos(rs, rc: expNext, abs: halfOrd, pct: (float)(halfOrd * 100.0 / expNext));

                Ok(Put(rs, "PercentPosition", 100));
                AssertPos(rs, rc: expNext, abs: expNext - 1, pct: (float)((expNext - 1) * 100.0 / expNext));

                Ok(Method(rs, "MoveLast"));
                AssertPos(rs, rc: total, abs: total - 1, pct: (float)((total - 1) * 100.0 / total));

                int qOrd = (int)(25f * total / 100f);
                Ok(Put(rs, "PercentPosition", 25));
                AssertPos(rs, rc: total, abs: qOrd, pct: (float)(qOrd * 100.0 / total));

                // EOF & BOF getters:
                Ok(Method(rs, "MoveLast"));
                Ok(Method(rs, "MoveNext"));
                Assert.Equal(-1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                AssertDaoError(Get(rs, "PercentPosition"), 3021, publishesErrorInfo: false);
                Ok(Method(rs, "MoveFirst"));
                Ok(Method(rs, "MovePrevious"));
                Assert.Equal(-1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                AssertDaoError(Get(rs, "PercentPosition"), 3021, publishesErrorInfo: false);

                Ok(Method(rs, "Close"));
            }
        }
    }

    // -------------------------------------------------------------------------
    // 7. positions-put-args-edges (limits, thirds, BOF/EOF recovery, IDispatch scalar/ByRef coercion & errors)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorAccdb, ".accdb")]
    [InlineData(DefCursorMdb, ".mdb")]
    public void Position_put_limits_thirds_bof_eof_recovery_and_dispatch_coercion_match_sealed_records(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext);

        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            // A. Out-of-range limits and clamping across plain, DISTINCT, and LEFT JOIN shapes.
            foreach ((string sql, int count) in new (string, int)[]
            {
                ("SELECT ID, N FROM T ORDER BY ID", 8),
                ("SELECT DISTINCT N FROM T ORDER BY N", 7),
                ("SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA LEFT JOIN CH ON PA.ID = CH.PID ORDER BY PA.ID, CH.ID", 4),
            })
            {
                SelectRecordsetObject rs = OpenSelect(db, sql, rsType);
                Ok(Method(rs, "MoveLast"));
                int last = count - 1;
                AssertDaoError(Put(rs, "AbsolutePosition", -1), 3001, publishesErrorInfo: false);
                Assert.Equal(last, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                Ok(Put(rs, "AbsolutePosition", count)); // == popCount clamps to last
                Assert.Equal(last, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                AssertDaoError(Put(rs, "AbsolutePosition", count + 1), 3001, publishesErrorInfo: false);
                Assert.Equal(last, Int32Value(Ok(Get(rs, "AbsolutePosition"))));

                Ok(Put(rs, "PercentPosition", -10)); // trunc(-10 * count / 100) == 0 -> row 0
                Assert.Equal(0, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                Ok(Put(rs, "PercentPosition", 101)); // trunc(101 * count / 100) == count -> clamps to last
                Assert.Equal(last, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                AssertDaoError(Put(rs, "PercentPosition", 150), 3001, publishesErrorInfo: false);
                Assert.Equal(last, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                Ok(Method(rs, "Close"));
            }

            // B. Thirds IEEE-754 Single precision round-trip across table-backed PA, single-table SELECT, and INNER JOIN.
            foreach (string src in new[]
            {
                "PA",
                "SELECT ID FROM PA ORDER BY ID",
                "SELECT CH.ID FROM PA INNER JOIN CH ON PA.ID = CH.PID ORDER BY CH.ID",
            })
            {
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", src, rsType)));
                Ok(Method(rs, "MoveLast"));
                Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));

                InvokePutOk(rs, "PercentPosition", RawSingle(33.333332f));
                Assert.Equal(1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                Assert.Equal(33.333332f, SingleValue(Ok(Get(rs, "PercentPosition"))));

                InvokePutOk(rs, "PercentPosition", RawSingle(66.666664f));
                Assert.Equal(2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                Assert.Equal(66.666664f, SingleValue(Ok(Get(rs, "PercentPosition"))));

                InvokePutOk(rs, "PercentPosition", RawSingle(33.334f));
                Assert.Equal(1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                InvokePutOk(rs, "PercentPosition", RawSingle(66.667f));
                Assert.Equal(2, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
                Ok(Method(rs, "Close"));
            }

            // C. BOF and EOF recovery on table-backed T, SELECT ORDER BY, DISTINCT, and LEFT JOIN without extra population.
            foreach ((string src, int openCount, int fullCount) in new (string, int, int)[]
            {
                ("T", 1, 8),
                ("SELECT ID, N FROM T ORDER BY ID", rsType == DbOpenDynaset ? 1 : 8, 8),
                ("SELECT DISTINCT N FROM T ORDER BY N", 1, 7),
                ("SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA LEFT JOIN CH ON PA.ID = CH.PID ORDER BY PA.ID, CH.ID", 4, 4),
            })
            {
                // PercentPosition recovery from BOF and EOF:
                DispatchObject rsPct = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", src, rsType)));
                Ok(Method(rsPct, "MoveFirst"));
                Ok(Method(rsPct, "MovePrevious"));
                Assert.True(BoolValue(Ok(Get(rsPct, "BOF"))));
                Assert.Equal(openCount, Int32Value(Ok(Get(rsPct, "RecordCount"))));
                Ok(Put(rsPct, "PercentPosition", 50));
                Assert.False(BoolValue(Ok(Get(rsPct, "BOF"))));
                Assert.Equal(openCount, Int32Value(Ok(Get(rsPct, "RecordCount"))));
                Assert.Equal((int)(50f * openCount / 100f), Int32Value(Ok(Get(rsPct, "AbsolutePosition"))));

                Ok(Method(rsPct, "MoveLast"));
                Ok(Method(rsPct, "MoveNext"));
                Assert.True(BoolValue(Ok(Get(rsPct, "EOF"))));
                Ok(Put(rsPct, "PercentPosition", 50));
                Assert.False(BoolValue(Ok(Get(rsPct, "EOF"))));
                Assert.Equal(fullCount, Int32Value(Ok(Get(rsPct, "RecordCount"))));
                Assert.Equal((int)(50f * fullCount / 100f), Int32Value(Ok(Get(rsPct, "AbsolutePosition"))));
                Ok(Method(rsPct, "Close"));

                // AbsolutePosition recovery from BOF and EOF:
                DispatchObject rsAbs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", src, rsType)));
                Ok(Method(rsAbs, "MoveFirst"));
                Ok(Method(rsAbs, "MovePrevious"));
                Assert.True(BoolValue(Ok(Get(rsAbs, "BOF"))));
                Ok(Put(rsAbs, "AbsolutePosition", 0));
                Assert.False(BoolValue(Ok(Get(rsAbs, "BOF"))));
                Assert.Equal(openCount, Int32Value(Ok(Get(rsAbs, "RecordCount"))));
                Assert.Equal(0, Int32Value(Ok(Get(rsAbs, "AbsolutePosition"))));

                Ok(Method(rsAbs, "MoveLast"));
                Ok(Method(rsAbs, "MoveNext"));
                Assert.True(BoolValue(Ok(Get(rsAbs, "EOF"))));
                Ok(Put(rsAbs, "AbsolutePosition", 0));
                Assert.False(BoolValue(Ok(Get(rsAbs, "EOF"))));
                Assert.Equal(fullCount, Int32Value(Ok(Get(rsAbs, "RecordCount"))));
                Assert.Equal(0, Int32Value(Ok(Get(rsAbs, "AbsolutePosition"))));
                Ok(Method(rsAbs, "Close"));
            }

            // D. Full IDispatch scalar & ByRef coercion matrix on SELECT (positions-put-args-edges calls 833..1176 & 2005..2348).
            SelectRecordsetObject argsRs = OpenSelect(db, "SELECT ID, N FROM T ORDER BY ID", rsType);
            Ok(Method(argsRs, "MoveLast"));

            int byRefOne = 1;
            int byRefFifty = 50;
            double byRefOverflow = 1e39;
            nint bstrOne = Marshal.StringToBSTR("1");
            nint bstrFifty = Marshal.StringToBSTR("50");
            nint bstrAbc = Marshal.StringToBSTR("abc");
            try
            {
                NativeVariant varOne = RawInt32(1);
                NativeVariant varFifty = RawInt32(50);

                // AbsolutePosition puts:
                foreach ((NativeVariant arg, int expectedAbs) in new (NativeVariant, int)[]
                {
                    (RawInt32(1), 1),
                    (RawInt16(1), 1),
                    (RawByte(1), 1),
                    (RawSingle(1f), 1),
                    (RawDouble(1.0), 1),
                    (RawDate(1.0), 1),
                    (RawCurrency(10_000), 1),
                    (RawBstrPtr(bstrOne), 1),
                    (RawBool(false), 0),
                    (RawDouble(1.5), 2), // banker's rounding
                    (RawEmpty(), 0),
                    (RawByRef(VarType.I4, (nint)(&byRefOne)), 1),
                    (RawByRef(VarType.Variant, (nint)(&varOne)), 1),
                })
                {
                    Ok(Method(argsRs, "MoveFirst"));
                    InvokePutOk(argsRs, "AbsolutePosition", arg);
                    Assert.Equal(expectedAbs, Int32Value(Ok(Get(argsRs, "AbsolutePosition"))));
                }

                // Bool(True) -> -1 -> 3001 without IErrorInfo; Null/"abc"/ByRef "abc" -> 3421 with IErrorInfo;
                // 1e20, 1e39, -1e39, ByRef 1e39 -> 3001 with IErrorInfo.
                Ok(Method(argsRs, "MoveFirst"));
                InvokePutDaoError(argsRs, "AbsolutePosition", RawBool(true), 3001, expectedErrorInfo: false);
                Ok(Method(argsRs, "MoveNext")); // Abs = 1
                InvokePutDaoError(argsRs, "AbsolutePosition", RawNull(), 3421, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "AbsolutePosition", RawBstrPtr(bstrAbc), 3421, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "AbsolutePosition", RawDouble(1e20), 3001, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "AbsolutePosition", RawDouble(1e39), 3001, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "AbsolutePosition", RawDouble(-1e39), 3001, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "AbsolutePosition", RawByRef(VarType.R8, (nint)(&byRefOverflow)), 3001, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "AbsolutePosition", RawByRef(VarType.Bstr, (nint)(&bstrAbc)), 3421, expectedErrorInfo: true);
                Assert.Equal(1, Int32Value(Ok(Get(argsRs, "AbsolutePosition"))));

                // PercentPosition puts:
                foreach ((NativeVariant arg, int expectedAbs) in new (NativeVariant, int)[]
                {
                    (RawInt32(50), 4),
                    (RawInt16(50), 4),
                    (RawByte(50), 4),
                    (RawSingle(50f), 4),
                    (RawDouble(50.0), 4),
                    (RawDate(50.0), 4),
                    (RawCurrency(500_000), 4),
                    (RawBstrPtr(bstrFifty), 4),
                    (RawBool(false), 0),
                    (RawBool(true), 0),
                    (RawDouble(62.5), 5),
                    (RawEmpty(), 0),
                    (RawByRef(VarType.I4, (nint)(&byRefFifty)), 4),
                    (RawByRef(VarType.Variant, (nint)(&varFifty)), 4),
                })
                {
                    Ok(Method(argsRs, "MoveFirst"));
                    InvokePutOk(argsRs, "PercentPosition", arg);
                    Assert.Equal(expectedAbs, Int32Value(Ok(Get(argsRs, "AbsolutePosition"))));
                }

                Ok(Method(argsRs, "MoveFirst"));
                Ok(Method(argsRs, "MoveNext")); // Abs = 1
                InvokePutDaoError(argsRs, "PercentPosition", RawNull(), 3421, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "PercentPosition", RawBstrPtr(bstrAbc), 3421, expectedErrorInfo: true);
                // 1e20 fits VT_R4 -> 8e18f -> int64 -> low32 = 0 -> lands at Abs = 0:
                InvokePutOk(argsRs, "PercentPosition", RawDouble(1e20));
                Assert.Equal(0, Int32Value(Ok(Get(argsRs, "AbsolutePosition"))));
                // ±1e39 & ByRef 1e39 overflow VT_R4 -> 3001 with IErrorInfo; ByRef "abc" -> 3421 with IErrorInfo:
                InvokePutDaoError(argsRs, "PercentPosition", RawDouble(1e39), 3001, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "PercentPosition", RawDouble(-1e39), 3001, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "PercentPosition", RawByRef(VarType.R8, (nint)(&byRefOverflow)), 3001, expectedErrorInfo: true);
                InvokePutDaoError(argsRs, "PercentPosition", RawByRef(VarType.Bstr, (nint)(&bstrAbc)), 3421, expectedErrorInfo: true);

                // Negative boundary: unrecorded VT_I8 argument type stays refused by name on SELECT Recordset.
                InvokePutNotModelled(argsRs, "AbsolutePosition", RawInt64(1L), "NotModelled.AbsolutePositionArgumentType");
                InvokePutNotModelled(argsRs, "PercentPosition", RawInt64(50L), "NotModelled.PercentPositionArgumentType");
            }
            finally
            {
                Marshal.FreeBSTR(bstrOne);
                Marshal.FreeBSTR(bstrFifty);
                Marshal.FreeBSTR(bstrAbc);
            }
            Ok(Method(argsRs, "Close"));
        }

        // ForwardOnly (8) keeps 3219 on AbsolutePosition and PercentPosition get/put.
        SelectRecordsetObject fwd = OpenSelect(db, "SELECT ID, N FROM T", DbOpenForwardOnly);
        AssertDaoError(Get(fwd, "AbsolutePosition"), 3219, publishesErrorInfo: false);
        AssertDaoError(Put(fwd, "AbsolutePosition", 0), 3219, publishesErrorInfo: false);
        AssertDaoError(Get(fwd, "PercentPosition"), 3219, publishesErrorInfo: false);
        AssertDaoError(Put(fwd, "PercentPosition", 0), 3219, publishesErrorInfo: false);
        Ok(Method(fwd, "Close"));

        // Gate 4 negative boundaries:
        // 1. Unmoved residual2 dynaset (candidate window 6 > observed 1) refuses position puts cleanly without
        //    populating forward; once MoveNext resolves the residual window (RecordCount = 3), puts succeed.
        SelectRecordsetObject res2 = OpenSelect(db, "SELECT ID, N FROM T WHERE ID >= 3 AND Fl = True", DbOpenDynaset);
        Assert.Equal(6, Int32Value(Ok(Get(res2, "RecordCount"))));
        AssertNotModelled(Put(res2, "AbsolutePosition", 4), "NotModelled.QueryRecordsetAbsolutePosition");
        AssertNotModelled(Put(res2, "PercentPosition", 75), "NotModelled.QueryRecordsetPercentPosition");
        Assert.Equal(6, Int32Value(Ok(Get(res2, "RecordCount"))));
        Assert.Equal(0, Int32Value(Ok(Get(res2, "AbsolutePosition"))));
        Ok(Method(res2, "MoveNext"));
        Assert.Equal(3, Int32Value(Ok(Get(res2, "RecordCount"))));
        Ok(Put(res2, "AbsolutePosition", 2));
        Assert.Equal(2, Int32Value(Ok(Get(res2, "AbsolutePosition"))));
        Ok(Put(res2, "PercentPosition", 33.333332f));
        Assert.Equal(1, Int32Value(Ok(Get(res2, "AbsolutePosition"))));
        Ok(Method(res2, "Close"));

        // 2. FROM-less scalar snapshot at EOF reports RecordCount = -1 and fails 3219 on position puts
        //    (evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb calls 296, 301).
        SelectRecordsetObject noFrom = OpenSelect(db, "SELECT 1 AS X", DbOpenSnapshot);
        Ok(Method(noFrom, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(noFrom, "EOF"))));
        Assert.Equal(-1, Int32Value(Ok(Get(noFrom, "RecordCount"))));
        AssertDaoError(Put(noFrom, "AbsolutePosition", 0), 3219, publishesErrorInfo: false);
        AssertDaoError(Put(noFrom, "PercentPosition", 50), 3219, publishesErrorInfo: false);
        Ok(Method(noFrom, "Close"));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void AssertCountLadder(DatabaseObject db, string sql, int rsType, int open, int bof, int next1, int next2, int last)
    {
        SelectRecordsetObject rs = OpenSelect(db, sql, rsType);
        Assert.Equal(open, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MovePrevious"));
        Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
        Assert.Equal(bof, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MoveFirst"));
        Assert.Equal(open, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(next1, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(next2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MovePrevious"));
        Assert.Equal(next2, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MoveLast"));
        Assert.Equal(last, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(last, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "MoveFirst"));
        Assert.Equal(last, Int32Value(Ok(Get(rs, "RecordCount"))));
        Ok(Method(rs, "Close"));
    }

    private void AssertPos(DispatchObject rs, int rc, int abs, float pct)
    {
        Assert.Equal(rc, Int32Value(Ok(Get(rs, "RecordCount"))));
        Assert.Equal(abs, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        Assert.Equal(pct, SingleValue(Ok(Get(rs, "PercentPosition"))), precision: 4);
        Assert.Equal(rc, Int32Value(Ok(Get(rs, "RecordCount"))));
    }

    private DatabaseObject Open(string sha, string ext)
    {
        string gz = Path.Combine(RepoRoot(), "evidence", "artifacts", sha + ".gz");
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w216-{Guid.NewGuid():N}{ext}");
        using (FileStream src = File.OpenRead(gz))
        using (var gzip = new GZipStream(src, CompressionMode.Decompress))
        using (FileStream dst = File.Create(path))
        {
            gzip.CopyTo(dst);
        }
        _files.Add(path);
        DatabaseObject db = Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.OpenDatabase([Arg(path), Arg(false), Arg(true)])));
        _databases.Add(db);
        return db;
    }

    private SelectRecordsetObject OpenSelect(DatabaseObject db, string sql, int type) =>
        Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, type)));

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Repository root CalcDb.slnx not found.");
    }

    private static (int Hr, ExcepInfo Excep, bool HasErrorInfo) InvokePutRaw(DispatchObject target, string member, NativeVariant arg)
    {
        if (NativeRoute.GetErrorInfo(0, out nint stale) == 0 && stale != 0)
        {
            Marshal.Release(stale);
        }
        NativeVariant local = arg;
        int propPutId = -3;
        DispParams dp = new()
        {
            Args = (nint)(&local),
            ArgCount = 1u,
            NamedArgs = (nint)(&propPutId),
            NamedArgCount = 1u,
        };
        NativeVariant result = default;
        ExcepInfo excep = default;
        uint argError = 0;
        int hr = target.Invoke(target.Declaration.Member(member, InvokeKind.PropertyPut).MemberId, (ushort)InvokeKind.PropertyPut, &dp, &result, &excep, &argError);
        bool hasErrorInfo = NativeRoute.GetErrorInfo(0, out nint errorInfo) == 0 && errorInfo != 0;
        if (hasErrorInfo)
        {
            Marshal.Release(errorInfo);
        }
        return (hr, excep, hasErrorInfo);
    }

    private static void InvokePutOk(DispatchObject target, string member, NativeVariant arg)
    {
        (int hr, ExcepInfo excep, _) = InvokePutRaw(target, member, arg);
        try
        {
            Assert.Equal(0, hr);
        }
        finally
        {
            FreeExcep(excep);
        }
    }

    private static void InvokePutDaoError(DispatchObject target, string member, NativeVariant arg, int expectedDaoNumber, bool expectedErrorInfo)
    {
        (int hr, ExcepInfo excep, bool hasErrorInfo) = InvokePutRaw(target, member, arg);
        try
        {
            Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
            Assert.Equal(unchecked((int)(0x800A0000u | (uint)expectedDaoNumber)), excep.Scode);
            Assert.Equal(expectedErrorInfo, hasErrorInfo);
        }
        finally
        {
            FreeExcep(excep);
        }
    }

    private static void InvokePutNotModelled(DispatchObject target, string member, NativeVariant arg, string expectedCode)
    {
        (int hr, ExcepInfo excep, _) = InvokePutRaw(target, member, arg);
        try
        {
            Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
            Assert.Equal(HResults.E_NOTIMPL, excep.Scode);
            string desc = excep.Description != 0 ? Marshal.PtrToStringBSTR(excep.Description) : "";
            Assert.StartsWith(expectedCode + ":", desc, StringComparison.Ordinal);
        }
        finally
        {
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
    private static NativeVariant RawInt64(long v) => new() { Vt = (ushort)VarType.I8, Int64 = v };
    private static NativeVariant RawSingle(float v) => new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToUInt32Bits(v) };
    private static NativeVariant RawDouble(double v) => new() { Vt = (ushort)VarType.R8, Int64 = BitConverter.DoubleToInt64Bits(v) };
    private static NativeVariant RawDate(double v) => new() { Vt = (ushort)VarType.Date, Int64 = BitConverter.DoubleToInt64Bits(v) };
    private static NativeVariant RawCurrency(long scaled) => new() { Vt = (ushort)VarType.Currency, Int64 = scaled };
    private static NativeVariant RawBool(bool v) => new() { Vt = (ushort)VarType.Bool, Int64 = v ? 0xFFFF : 0 };
    private static NativeVariant RawBstrPtr(nint bstr) => new() { Vt = (ushort)VarType.Bstr, Pointer = bstr };
    private static NativeVariant RawByRef(VarType inner, nint ptr) => new() { Vt = (ushort)(VarType.ByRef | inner), Pointer = ptr };

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? 0xFFFF : 0;
                break;
            case string s:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(s);
                break;
            case float f:
                v->Vt = (ushort)VarType.R4;
                v->Int64 = BitConverter.SingleToUInt32Bits(f);
                break;
            case double d:
                v->Vt = (ushort)VarType.R8;
                v->Int64 = BitConverter.DoubleToInt64Bits(d);
                break;
            default:
                throw new NotSupportedException(value?.GetType().Name ?? "null");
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

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description, StringComparison.Ordinal);
    }

    private static void AssertDaoError(CallResult result, int expectedNumber, bool publishesErrorInfo)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(expectedNumber, result.Failure.Number);
        Assert.Equal(publishesErrorInfo, result.Failure.PublishesErrorInfo);
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int value = unchecked((int)v.Int64);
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
        bool value = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add((obj, result.Scalar.Pointer));
        return obj;
    }
}
