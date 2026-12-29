using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;
using System.IO.Compression;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 217 Track 1 (<c>R-CURSOR-1 CUR-FIND</c>, <c>CUR-SEEK</c>, <c>R-DAO-1</c>, <c>W-08</c>):
/// replays all 10 query records (5 ACCDB + 5 Jet 4 MDB) in <c>evidence/r-q119-dao-find-seek-recovery/</c>:
/// <list type="bullet">
///   <item><c>evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb</c>, <c>evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-mdb</c></item>
///   <item><c>evidence/r-q119-dao-find-seek-recovery/find-error-state-accdb</c>, <c>evidence/r-q119-dao-find-seek-recovery/find-error-state-mdb</c></item>
///   <item><c>evidence/r-q119-dao-find-seek-recovery/find-empty-args-seek-accdb</c>, <c>evidence/r-q119-dao-find-seek-recovery/find-empty-args-seek-mdb</c></item>
///   <item><c>evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb</c>, <c>evidence/r-q119-dao-find-seek-recovery/find-indexed-text-mdb</c></item>
///   <item><c>evidence/r-q119-dao-find-seek-recovery/find-sql-and-deleted-accdb</c>, <c>evidence/r-q119-dao-find-seek-recovery/find-sql-and-deleted-mdb</c></item>
/// </list>
/// </summary>
public sealed unsafe class Wave217DaoFindSeekTests : IDisposable
{
    private const int DbOpenTable = 1;
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;
    private const int DbOpenForwardOnly = 8;

    private const string DefCursorAccdb = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";
    private const string DefCursorMdb = "af2f812ccca59485010332dfa1dea88a41aec02f070d61373c18905ec48d8c06";
    private const string FindTextAccdb = "7d02ed9dd7e8a22b95618d42cfe7ce7f4b46f8c513dfbd8836eeb7687b3cd95e";
    private const string FindTextMdb = "299b678efdbd42015dc70174568f815f34fe0eef71a02c5780c662d1a71f8302";

    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<nint> _cells = [];
    private readonly List<(ComObject Obj, nint Ptr)> _held = [];
    private readonly EngineState _engine = new(new HostBinding(0xDA0_7E73, Standalone: true, 0, 0, 0, 0, 0));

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
    // 1. find-miss-recovery-accdb & find-miss-recovery-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorAccdb, ".accdb", "T", DbOpenDynaset)]
    [InlineData(DefCursorMdb, ".mdb", "T", DbOpenDynaset)]
    [InlineData(DefCursorAccdb, ".accdb", "T", DbOpenSnapshot)]
    [InlineData(DefCursorMdb, ".mdb", "T", DbOpenSnapshot)]
    [InlineData(DefCursorAccdb, ".accdb", "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset)]
    [InlineData(DefCursorMdb, ".mdb", "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset)]
    [InlineData(DefCursorAccdb, ".accdb", "SELECT ID, N FROM T ORDER BY ID", DbOpenSnapshot)]
    [InlineData(DefCursorMdb, ".mdb", "SELECT ID, N FROM T ORDER BY ID", DbOpenSnapshot)]
    public void Find_miss_positions_and_bof_eof_inward_recovery_match_sealed_records(string sha, string ext, string source, int rsType)
    {
        DatabaseObject db = Open(sha, ext, readOnly: true);

        // From First (row 0), Middle (row 3), Last (row 7):
        // FindFirst miss -> AbsPos 0; FindLast miss -> AbsPos 7 (RC=8); FindNext/FindPrevious miss -> unchanged.
        using (RecordsetScope rs = OpenRs(db, source, rsType))
        {
            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "FindFirst", "ID = 99"));
            AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 0, id: 1);

            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "Move", 3));
            Ok(Method(rs.Obj, "FindFirst", "ID = 99"));
            AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 0, id: 1);

            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "Move", 3));
            Ok(Method(rs.Obj, "FindLast", "ID = 99"));
            AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 7, id: 8);
            Assert.Equal(8, Int32Value(Ok(Get(rs.Obj, "RecordCount"))));

            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "Move", 3));
            Ok(Method(rs.Obj, "FindNext", "ID = 99"));
            AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 3, id: 4);

            Ok(Method(rs.Obj, "FindPrevious", "ID = 99"));
            AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 3, id: 4);
        }

        // From BOF=True:
        // - FindFirst miss: BOF=True, EOF=False, AbsPos=0, Collect(0)=1; MoveNext -> AbsPos=1, Collect(0)=2, BOF=False, NoMatch=False
        // - FindLast miss:  BOF=True, EOF=False, AbsPos=7, Collect(0)=8; MoveNext -> BOF=True, EOF=True, NoMatch=True, AbsPos=-1, Collect(0)->3021
        // - FindNext/FindPrevious miss: BOF=True, EOF=False, AbsPos=-1, Collect(0)->3021
        using (RecordsetScope rs = OpenRs(db, source, rsType))
        {
            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "MovePrevious"));
            AssertStateNoCurrent(rs.Obj, noMatch: false, bof: true, eof: false);

            Ok(Method(rs.Obj, "FindFirst", "ID = 99"));
            AssertState(rs.Obj, noMatch: true, bof: true, eof: false, absPos: 0, id: 1);
            Ok(Method(rs.Obj, "MoveNext"));
            AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 1, id: 2);

            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "MovePrevious"));
            Ok(Method(rs.Obj, "FindLast", "ID = 99"));
            AssertState(rs.Obj, noMatch: true, bof: true, eof: false, absPos: 7, id: 8);
            Ok(Method(rs.Obj, "MoveNext"));
            AssertStateNoCurrent(rs.Obj, noMatch: true, bof: true, eof: true);

            // FindNext at BOF must short-circuit without scanning (preserving RecordCount=1 on fresh cursor,
            // returning NoMatch=True even on matching/div-by-zero criteria; find-miss-recovery / find-error-state).
            using (RecordsetScope freshBof = OpenRs(db, source, rsType))
            {
                Ok(Method(freshBof.Obj, "MoveFirst"));
                Ok(Method(freshBof.Obj, "MovePrevious"));
                Ok(Method(freshBof.Obj, "FindNext", "ID = 99"));
                AssertStateNoCurrent(freshBof.Obj, noMatch: true, bof: true, eof: false);
                if (rsType == DbOpenDynaset)
                {
                    Assert.Equal(1, Int32Value(Ok(Get(freshBof.Obj, "RecordCount"))));
                }
                Ok(Method(freshBof.Obj, "FindNext", "ID = 1"));
                AssertStateNoCurrent(freshBof.Obj, noMatch: true, bof: true, eof: false);
                Ok(Method(freshBof.Obj, "FindNext", "100 \\ (ID - 3) > 1000"));
                AssertStateNoCurrent(freshBof.Obj, noMatch: true, bof: true, eof: false);
            }

            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "MovePrevious"));
            Ok(Method(rs.Obj, "FindNext", "ID = 99"));
            AssertStateNoCurrent(rs.Obj, noMatch: true, bof: true, eof: false);

            Ok(Method(rs.Obj, "FindPrevious", "ID = 99"));
            AssertStateNoCurrent(rs.Obj, noMatch: true, bof: true, eof: false);
        }

        // From EOF=True: exact mirror
        // - FindLast miss:  BOF=False, EOF=True, AbsPos=7, Collect(0)=8; MovePrevious -> AbsPos=6, Collect(0)=7, EOF=False, NoMatch=False
        // - FindFirst miss: BOF=False, EOF=True, AbsPos=0, Collect(0)=1; MovePrevious -> BOF=True, EOF=True, NoMatch=True, AbsPos=-1, Collect(0)->3021
        // - FindNext/FindPrevious miss: BOF=False, EOF=True, AbsPos=-1, Collect(0)->3021
        using (RecordsetScope rs = OpenRs(db, source, rsType))
        {
            Ok(Method(rs.Obj, "MoveLast"));
            Ok(Method(rs.Obj, "MoveNext"));
            AssertStateNoCurrent(rs.Obj, noMatch: false, bof: false, eof: true);

            Ok(Method(rs.Obj, "FindLast", "ID = 99"));
            AssertState(rs.Obj, noMatch: true, bof: false, eof: true, absPos: 7, id: 8);
            Ok(Method(rs.Obj, "MovePrevious"));
            AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 6, id: 7);

            Ok(Method(rs.Obj, "MoveLast"));
            Ok(Method(rs.Obj, "MoveNext"));
            Ok(Method(rs.Obj, "FindFirst", "ID = 99"));
            AssertState(rs.Obj, noMatch: true, bof: false, eof: true, absPos: 0, id: 1);
            Ok(Method(rs.Obj, "MovePrevious"));
            AssertStateNoCurrent(rs.Obj, noMatch: true, bof: true, eof: true);

            Ok(Method(rs.Obj, "MoveLast"));
            Ok(Method(rs.Obj, "MoveNext"));
            Ok(Method(rs.Obj, "FindNext", "ID = 99"));
            AssertStateNoCurrent(rs.Obj, noMatch: true, bof: false, eof: true);

            Ok(Method(rs.Obj, "FindPrevious", "ID = 99"));
            AssertStateNoCurrent(rs.Obj, noMatch: true, bof: false, eof: true);
            Ok(Method(rs.Obj, "FindPrevious", "ID = 8"));
            AssertStateNoCurrent(rs.Obj, noMatch: true, bof: false, eof: true);
            Ok(Method(rs.Obj, "FindPrevious", "100 \\ (ID - 3) > 1000"));
            AssertStateNoCurrent(rs.Obj, noMatch: true, bof: false, eof: true);
        }
    }

    [Theory]
    [InlineData(DefCursorAccdb, ".accdb")]
    [InlineData(DefCursorMdb, ".mdb")]
    public void Find_refusal_order_on_Table_and_ForwardOnly_matches_sealed_records(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext, readOnly: true);

        // OpenTable (1): 3251 before criteria parse/bind on all 4 Find*
        using (RecordsetScope rs = OpenRs(db, "T", DbOpenTable))
        {
            foreach (string op in new[] { "FindFirst", "FindLast", "FindNext", "FindPrevious" })
            {
                AssertDaoError(Method(rs.Obj, op, "ID = 1"), 3251, publishesErrorInfo: false);
                AssertDaoError(Method(rs.Obj, op, "NoSuch = 1"), 3251, publishesErrorInfo: false);
                AssertDaoError(Method(rs.Obj, op, "ID ="), 3251, publishesErrorInfo: false);
            }
        }

        // OpenForwardOnly (8) on both named table and SQL:
        // FindFirst/FindLast raise 3219 before parse; FindNext/FindPrevious parse/bind first (3070/3077), then 3219.
        foreach (string src in new[] { "T", "SELECT ID, N FROM T ORDER BY ID" })
        {
            using RecordsetScope rs = OpenRs(db, src, DbOpenForwardOnly);
            foreach (string op in new[] { "FindFirst", "FindLast" })
            {
                AssertDaoError(Method(rs.Obj, op, "ID = 1"), 3219, publishesErrorInfo: false);
                AssertDaoError(Method(rs.Obj, op, "NoSuch = 1"), 3219, publishesErrorInfo: false);
                AssertDaoError(Method(rs.Obj, op, "ID ="), 3219, publishesErrorInfo: false);
            }
            foreach (string op in new[] { "FindNext", "FindPrevious" })
            {
                AssertDaoError(Method(rs.Obj, op, "ID = 1"), 3219, publishesErrorInfo: false);
                AssertDaoError(Method(rs.Obj, op, "NoSuch = 1"), 3070, publishesErrorInfo: false);
                AssertDaoError(Method(rs.Obj, op, "ID ="), 3077, publishesErrorInfo: false);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 2. find-error-state-accdb & find-error-state-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorAccdb, ".accdb", "T", DbOpenDynaset)]
    [InlineData(DefCursorMdb, ".mdb", "T", DbOpenDynaset)]
    [InlineData(DefCursorAccdb, ".accdb", "T", DbOpenSnapshot)]
    [InlineData(DefCursorMdb, ".mdb", "T", DbOpenSnapshot)]
    [InlineData(DefCursorAccdb, ".accdb", "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset)]
    [InlineData(DefCursorMdb, ".mdb", "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset)]
    [InlineData(DefCursorAccdb, ".accdb", "SELECT ID, N FROM T ORDER BY ID", DbOpenSnapshot)]
    [InlineData(DefCursorMdb, ".mdb", "SELECT ID, N FROM T ORDER BY ID", DbOpenSnapshot)]
    public void Find_error_recovery_preserves_NoMatch_and_applies_direction_positioning(string sha, string ext, string source, int rsType)
    {
        DatabaseObject db = Open(sha, ext, readOnly: true);

        using RecordsetScope rs = OpenRs(db, source, rsType);

        // From Middle (row 3) with NoMatch=False:
        // FindFirst error -> AbsPos 0; FindLast error -> AbsPos 7; FindNext/FindPrevious error -> AbsPos 3; NoMatch stays False.
        foreach ((string expr, int expectedErr) in new[] { ("NoSuch = 1", 3070), ("ID =", 3077), ("100 \\ (ID - 1) = 1", 11) })
        {
            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "Move", 3));
            AssertDaoError(Method(rs.Obj, "FindFirst", expr), expectedErr, publishesErrorInfo: false);
            AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 0, id: 1);
        }

        foreach ((string expr, int expectedErr) in new[] { ("NoSuch = 1", 3070), ("ID =", 3077), ("100 \\ (ID - 8) = 1", 11) })
        {
            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "Move", 3));
            AssertDaoError(Method(rs.Obj, "FindLast", expr), expectedErr, publishesErrorInfo: false);
            AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 7, id: 8);
        }

        Ok(Method(rs.Obj, "MoveFirst"));
        Ok(Method(rs.Obj, "Move", 3));
        AssertDaoError(Method(rs.Obj, "FindNext", "NoSuch = 1"), 3070, publishesErrorInfo: false);
        AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 4);
        AssertDaoError(Method(rs.Obj, "FindNext", "100 \\ (ID - 5) = 1"), 11, publishesErrorInfo: false);
        AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 4);
        AssertDaoError(Method(rs.Obj, "FindPrevious", "ID ="), 3077, publishesErrorInfo: false);
        AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 4);
        AssertDaoError(Method(rs.Obj, "FindPrevious", "100 \\ (ID - 3) = 1"), 11, publishesErrorInfo: false);
        AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 4);

        // From PriorMiss (NoMatch=True at AbsPos=3): error MUST preserve NoMatch=True!
        Ok(Method(rs.Obj, "MoveFirst"));
        Ok(Method(rs.Obj, "Move", 3));
        Ok(Method(rs.Obj, "FindNext", "ID = 99"));
        AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 3, id: 4);
        AssertDaoError(Method(rs.Obj, "FindFirst", "NoSuch = 1"), 3070, publishesErrorInfo: false);
        AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 0, id: 1);
        AssertDaoError(Method(rs.Obj, "FindLast", "ID ="), 3077, publishesErrorInfo: false);
        AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 7, id: 8);

        // From BOF=True: FindFirst error retains BOF=True at AbsPos=0; FindLast error retains BOF=True at AbsPos=7.
        Ok(Method(rs.Obj, "MoveFirst"));
        Ok(Method(rs.Obj, "MovePrevious"));
        AssertDaoError(Method(rs.Obj, "FindFirst", "NoSuch = 1"), 3070, publishesErrorInfo: false);
        AssertState(rs.Obj, noMatch: false, bof: true, eof: false, absPos: 0, id: 1);
        Ok(Method(rs.Obj, "MoveNext"));
        AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 1, id: 2);

        Ok(Method(rs.Obj, "MoveFirst"));
        Ok(Method(rs.Obj, "MovePrevious"));
        AssertDaoError(Method(rs.Obj, "FindLast", "ID ="), 3077, publishesErrorInfo: false);
        AssertState(rs.Obj, noMatch: false, bof: true, eof: false, absPos: 7, id: 8);
        Ok(Method(rs.Obj, "MoveNext"));
        AssertStateNoCurrent(rs.Obj, noMatch: false, bof: true, eof: true);
    }

    // -------------------------------------------------------------------------
    // 3. find-empty-args-seek-accdb & find-empty-args-seek-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FindTextAccdb, ".accdb", "TEmpty", DbOpenDynaset)]
    [InlineData(FindTextMdb, ".mdb", "TEmpty", DbOpenDynaset)]
    [InlineData(FindTextAccdb, ".accdb", "TEmpty", DbOpenSnapshot)]
    [InlineData(FindTextMdb, ".mdb", "TEmpty", DbOpenSnapshot)]
    [InlineData(FindTextAccdb, ".accdb", "SELECT ID, V FROM TEmpty ORDER BY ID", DbOpenDynaset)]
    [InlineData(FindTextMdb, ".mdb", "SELECT ID, V FROM TEmpty ORDER BY ID", DbOpenDynaset)]
    [InlineData(FindTextAccdb, ".accdb", "SELECT ID, V FROM TEmpty ORDER BY ID", DbOpenSnapshot)]
    [InlineData(FindTextMdb, ".mdb", "SELECT ID, V FROM TEmpty ORDER BY ID", DbOpenSnapshot)]
    public void Find_on_empty_table_and_sql_short_circuits_First_Last_and_parses_Next_Previous(string sha, string ext, string source, int rsType)
    {
        DatabaseObject db = Open(sha, ext, readOnly: true);
        using RecordsetScope rs = OpenRs(db, source, rsType);

        // FindFirst and FindLast short-circuit before criteria parse/bind on empty recordset
        foreach (string op in new[] { "FindFirst", "FindLast" })
        {
            foreach (string expr in new[] { "ID = 1", "NoSuch = 1", "ID =" })
            {
                Ok(Method(rs.Obj, op, expr));
                AssertStateNoCurrent(rs.Obj, noMatch: true, bof: true, eof: true);
            }
        }

        // FindNext and FindPrevious parse/bind on empty recordset (3070 / 3077), returning NoMatch=True on valid criteria
        foreach (string op in new[] { "FindNext", "FindPrevious" })
        {
            Ok(Method(rs.Obj, op, "ID = 1"));
            AssertStateNoCurrent(rs.Obj, noMatch: true, bof: true, eof: true);
            AssertDaoError(Method(rs.Obj, op, "NoSuch = 1"), 3070, publishesErrorInfo: false);
            AssertDaoError(Method(rs.Obj, op, "ID ="), 3077, publishesErrorInfo: false);
        }
    }

    [Theory]
    [InlineData(FindTextAccdb, ".accdb")]
    [InlineData(FindTextMdb, ".mdb")]
    public void Find_criteria_types_ByRef_and_zero_candidate_3001_deferral_match_sealed_records(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext, readOnly: true);

        foreach ((string src, int rsType) in new[]
        {
            ("TSeek", DbOpenDynaset),
            ("TSeek", DbOpenSnapshot),
            ("SELECT ID, N, F, A, B FROM TSeek ORDER BY ID", DbOpenDynaset),
            ("SELECT ID, N, F, A, B FROM TSeek ORDER BY ID", DbOpenSnapshot),
        })
        {
            using RecordsetScope rs = OpenRs(db, src, rsType);

            short i2 = 1;
            int i4 = 1;
            double r8 = 1.5;
            double dt1 = 1.0;
            short bTrue = -1;
            nint bstr = Marshal.StringToBSTR("ID = 2");
            NativeVariant varBstr = RawBstrPtr(bstr);
            NativeVariant varI4 = RawInt32(1);
            try
            {
                // Scalar non-boolean value criteria -> 3001 when candidates exist; VT_BOOL True -> matches!
                AssertInvokeDaoError(rs.Obj, "FindFirst", 3001, RawInt16(i2));
                AssertInvokeDaoError(rs.Obj, "FindFirst", 3001, RawInt32(i4));
                AssertInvokeDaoError(rs.Obj, "FindFirst", 3001, RawDouble(r8));
                AssertInvokeDaoError(rs.Obj, "FindFirst", 3001, RawDate(dt1));
                AssertInvokeDaoError(rs.Obj, "FindFirst", 3077, RawEmpty());
                AssertInvokeDaoError(rs.Obj, "FindFirst", 3421, RawNull());
                AssertInvokeOk(rs.Obj, "FindFirst", RawBool(true));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 0, id: 1);

                // Typed & Variant ByRef across both ACCDB and Jet 4 MDB
                AssertInvokeOk(rs.Obj, "FindFirst", RawByRef(VarType.Bstr, (nint)(&bstr)));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 1, id: 2);
                AssertInvokeOk(rs.Obj, "FindLast", RawByRef(VarType.Variant, (nint)(&varBstr)));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 1, id: 2);
                AssertInvokeOk(rs.Obj, "FindFirst", RawByRef(VarType.Bool, (nint)(&bTrue)));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 0, id: 1);
                AssertInvokeDaoError(rs.Obj, "FindLast", 3001, RawByRef(VarType.I4, (nint)(&i4)));
                AssertInvokeDaoError(rs.Obj, "FindLast", 3001, RawByRef(VarType.Variant, (nint)(&varI4)));
                AssertInvokeDaoError(rs.Obj, "FindLast", 3001, RawByRef(VarType.R8, (nint)(&r8)));
                AssertInvokeDaoError(rs.Obj, "FindLast", 3001, RawByRef(VarType.Date, (nint)(&dt1)));

                // Zero-candidate deferral of non-boolean 3001:
                // MoveFirst(); FindPrevious(1) -> NoMatch=True (no 3001); MoveLast(); FindNext(1) -> NoMatch=True (no 3001).
                Ok(Method(rs.Obj, "MoveFirst"));
                AssertInvokeOk(rs.Obj, "FindPrevious", RawInt32(1));
                Assert.True(BoolValue(Ok(Get(rs.Obj, "NoMatch"))));
                AssertInvokeOk(rs.Obj, "FindPrevious", RawDate(1.0));
                Assert.True(BoolValue(Ok(Get(rs.Obj, "NoMatch"))));
                AssertInvokeDaoError(rs.Obj, "FindPrevious", 3077, RawEmpty());

                Ok(Method(rs.Obj, "MoveLast"));
                AssertInvokeOk(rs.Obj, "FindNext", RawInt32(1));
                Assert.True(BoolValue(Ok(Get(rs.Obj, "NoMatch"))));
                AssertInvokeOk(rs.Obj, "FindNext", RawDate(1.0));
                Assert.True(BoolValue(Ok(Get(rs.Obj, "NoMatch"))));
                AssertInvokeDaoError(rs.Obj, "FindNext", 3077, RawEmpty());
            }
            finally
            {
                Marshal.FreeBSTR(bstr);
            }
        }
    }

    [Theory]
    [InlineData(FindTextAccdb, ".accdb")]
    [InlineData(FindTextMdb, ".mdb")]
    public void Seek_coercion_ByRef_keys_and_omitted_sole_key_match_sealed_records(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext, readOnly: true);

        using RecordsetScope rs = OpenRs(db, "TSeek", DbOpenTable);
        Ok(Put(rs.Obj, "Index", "PK_TSeek"));

        // Comparison scalar types & ByRef (R8, Date, Bool, Empty, Null, Missing)
        double r8 = 1.0;
        double dt = 1.0;
        AssertInvokeDaoError(rs.Obj, "Seek", 3001, RawDouble(r8), RawInt32(1));
        AssertInvokeDaoError(rs.Obj, "Seek", 3001, RawDate(dt), RawInt32(1));
        AssertInvokeDaoError(rs.Obj, "Seek", 3001, RawByRef(VarType.R8, (nint)(&r8)), RawInt32(1));
        AssertInvokeDaoError(rs.Obj, "Seek", 3001, RawByRef(VarType.Date, (nint)(&dt)), RawInt32(1));
        AssertInvokeDaoError(rs.Obj, "Seek", 3421, RawNull(), RawInt32(1));
        AssertInvokeDaoError(rs.Obj, "Seek", 3001, RawMissing(), RawInt32(1));

        // Key1 & Key2 typed and Variant ByRef across ACCDB & MDB on composite IX_TSeek_AB (A, B)
        Ok(Put(rs.Obj, "Index", "IX_TSeek_AB"));
        int kA = 2;
        int kB = 20;
        NativeVariant varA = RawInt32(2);
        NativeVariant varB = RawInt32(10);
        nint eqBstr = Marshal.StringToBSTR("=");
        try
        {
            AssertInvokeOk(rs.Obj, "Seek",
                RawByRef(VarType.Bstr, (nint)(&eqBstr)),
                RawByRef(VarType.I4, (nint)(&kA)),
                RawByRef(VarType.I4, (nint)(&kB)));
            Assert.False(BoolValue(Ok(Get(rs.Obj, "NoMatch"))));
            Assert.Equal(4, Int32Value(Ok(Get(rs.Obj, "Collect", 0))));

            AssertInvokeOk(rs.Obj, "Seek",
                RawBstrPtr(eqBstr),
                RawByRef(VarType.Variant, (nint)(&varA)),
                RawByRef(VarType.Variant, (nint)(&varB)));
            Assert.False(BoolValue(Ok(Get(rs.Obj, "NoMatch"))));
            Assert.Equal(3, Int32Value(Ok(Get(rs.Obj, "Collect", 0))));
        }
        finally
        {
            Marshal.FreeBSTR(eqBstr);
        }

        // Omitted sole Key1 (DISP_E_PARAMNOTFOUND) acts as empty 0-column prefix across required, nullable, Yes/No, composite indexes:
        // '=', '>', '>=' match first index entry; '<=' misses with NoMatch=True & 3021; '<' stays NotModelled.SeekMissingSoleKey.
        foreach ((string indexName, int firstEntryId) in new[]
        {
            ("PK_TSeek", 1),
            ("IX_TSeek_N", 2),
            ("IX_TSeek_F", 1),
            ("IX_TSeek_AB", 1),
        })
        {
            Ok(Put(rs.Obj, "Index", indexName));
            foreach (string op in new[] { "=", ">", ">=" })
            {
                Ok(Method(rs.Obj, "MoveFirst"));
                Ok(Method(rs.Obj, "MoveNext"));
                nint opBstr = Marshal.StringToBSTR(op);
                try
                {
                    AssertInvokeOk(rs.Obj, "Seek", RawBstrPtr(opBstr), RawMissing());
                }
                finally
                {
                    Marshal.FreeBSTR(opBstr);
                }
                Assert.False(BoolValue(Ok(Get(rs.Obj, "NoMatch"))));
                Assert.Equal(firstEntryId, Int32Value(Ok(Get(rs.Obj, "Collect", 0))));
            }

            Ok(Method(rs.Obj, "MoveFirst"));
            Ok(Method(rs.Obj, "MoveNext"));
            nint leBstr = Marshal.StringToBSTR("<=");
            nint ltBstr = Marshal.StringToBSTR("<");
            try
            {
                AssertInvokeOk(rs.Obj, "Seek", RawBstrPtr(leBstr), RawMissing());
                Assert.True(BoolValue(Ok(Get(rs.Obj, "NoMatch"))));
                AssertDaoError(Get(rs.Obj, "Collect", 0), 3021, publishesErrorInfo: false);

                Ok(Method(rs.Obj, "MoveFirst"));
                AssertInvokeNotModelled(rs.Obj, "Seek", "NotModelled.SeekMissingSoleKey", RawBstrPtr(ltBstr), RawMissing());
            }
            finally
            {
                Marshal.FreeBSTR(leBstr);
                Marshal.FreeBSTR(ltBstr);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 4. find-indexed-text-accdb & find-indexed-text-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(FindTextAccdb, ".accdb")]
    [InlineData(FindTextMdb, ".mdb")]
    public void Indexed_Text_Find_matches_sealed_dynaset_and_snapshot_rules(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext, readOnly: true);

        // Dynaset (2) on indexed TI and SELECT ID, S FROM TI ORDER BY ID vs unindexed TU:
        foreach (string indexedSrc in new[] { "TI", "SELECT ID, S FROM TI ORDER BY ID" })
        {
            using RecordsetScope rs = OpenRs(db, indexedSrc, DbOpenDynaset);

            // Empty string & doubled-quote '=' return [] on indexed Dynaset; '<>' and single-quote '=' match normally
            Assert.Empty(FindAllForward(rs.Obj, "S = ''"));
            Assert.Empty(FindAllForward(rs.Obj, "'' = S"));
            Assert.Equal([1, 2, 3, 4, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18], FindAllForward(rs.Obj, "S <> ''"));
            Assert.Empty(FindAllForward(rs.Obj, "S = 'O''Brien'"));
            Assert.Empty(FindAllForward(rs.Obj, "'O''Brien' = S"));
            Assert.Equal([7], FindAllForward(rs.Obj, "S = \"O'Brien\""));
            Assert.Equal([8], FindAllForward(rs.Obj, "S = 'a\"b'"));
            Assert.Empty(FindAllForward(rs.Obj, "S = \"a\"\"b\""));
            Assert.Equal([1, 2, 3, 4, 5, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18], FindAllForward(rs.Obj, "S <> 'O''Brien'"));

            // Indexed Dynaset LIKE: '*' and doubled-quote prefix ending with non-quote ('O''B*', 'O''Brien*') return [];
            // doubled-quote prefix ending with quote ('O''*', 'a''*', "a""*") and exact/leading-star/Not Like match normally!
            Assert.Empty(FindAllForward(rs.Obj, "S Like '*'"));
            Assert.Empty(FindAllBackward(rs.Obj, "S Like '*'"));
            Assert.Empty(FindAllForward(rs.Obj, "S Not Like '*'"));
            Assert.Equal([7, 10, 11], FindAllForward(rs.Obj, "S Like 'O''*'"));
            Assert.Equal([11, 10, 7], FindAllBackward(rs.Obj, "S Like 'O''*'"));
            Assert.Empty(FindAllForward(rs.Obj, "S Like 'O''B*'"));
            Assert.Empty(FindAllForward(rs.Obj, "S Like 'O''Brien*'"));
            Assert.Equal([7], FindAllForward(rs.Obj, "S Like 'O''Brien'"));
            Assert.Equal([7, 11], FindAllForward(rs.Obj, "S Like '*O''B*'"));
            Assert.Equal([9], FindAllForward(rs.Obj, "S Like 'a''*'"));
            Assert.Equal([8], FindAllForward(rs.Obj, "S Like \"a\"\"*\""));
            Assert.Equal([1, 2, 3, 4, 5, 8, 9, 10, 12, 13, 14, 15, 16, 17, 18], FindAllForward(rs.Obj, "S Not Like 'O''B*'"));

            // Trailing spaces ('=' ignores, 'Like' preserves), case folding, non-ASCII é/É/ä/ß=ss
            Assert.Equal([1, 4], FindAllForward(rs.Obj, "S = 'alpha'"));
            Assert.Equal([1, 4], FindAllForward(rs.Obj, "S = 'ALPHA '"));
            Assert.Equal([1], FindAllForward(rs.Obj, "S Like 'alpha'"));
            Assert.Equal([4], FindAllForward(rs.Obj, "S Like 'alpha '"));
            Assert.Equal([12, 13], FindAllForward(rs.Obj, "S = '\u00E9clair'"));
            Assert.Equal([12, 13], FindAllForward(rs.Obj, "S Like '\u00E9*'"));
            Assert.Equal([12, 13], FindAllForward(rs.Obj, "S Like '\u00C9*'"));
            Assert.Equal([15], FindAllForward(rs.Obj, "S Like '\u00E4*'"));
            Assert.Equal([16, 17], FindAllForward(rs.Obj, "S = 'stra\u00DFe'"));
            Assert.Equal([16, 17], FindAllForward(rs.Obj, "S = 'strasse'"));
            Assert.Equal([16, 17], FindAllForward(rs.Obj, "S Like 'Stra*'"));
            Assert.Equal([16], FindAllForward(rs.Obj, "S Like 'stra\u00DF*'"));
            Assert.Equal([17], FindAllForward(rs.Obj, "S Like 'strass*'"));
        }

        // Unindexed Dynaset (TU) matches empty string, doubled quotes, and Like '*' normally
        using (RecordsetScope tu = OpenRs(db, "TU", DbOpenDynaset))
        {
            Assert.Equal([5], FindAllForward(tu.Obj, "S = ''"));
            Assert.Equal([5], FindAllForward(tu.Obj, "'' = S"));
            Assert.Equal([7], FindAllForward(tu.Obj, "S = 'O''Brien'"));
            Assert.Equal([8], FindAllForward(tu.Obj, "S = \"a\"\"b\""));
            Assert.Equal([7, 11], FindAllForward(tu.Obj, "S Like 'O''B*'"));
            Assert.Equal([1, 2, 3, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18], FindAllForward(tu.Obj, "S Like '*'"));
        }

        // Snapshot (4) on BOTH TI and TU (named & SQL):
        // No Dynaset leading-index quirk (S = '', S = 'O''Brien', S Like '*', S Like 'O''B*' match!),
        // AND ACE 16 Snapshot positive wildcard-free LIKE drops final char as '<prefix>*' ('' -> []).
        foreach (string snapSrc in new[] { "TI", "TU", "SELECT ID, S FROM TI ORDER BY ID", "SELECT ID, S FROM TU ORDER BY ID" })
        {
            using RecordsetScope snap = OpenRs(db, snapSrc, DbOpenSnapshot);
            Assert.Equal([5], FindAllForward(snap.Obj, "S = ''"));
            Assert.Equal([7], FindAllForward(snap.Obj, "S = 'O''Brien'"));
            Assert.Equal([7, 11], FindAllForward(snap.Obj, "S Like 'O''B*'"));
            Assert.Equal([1, 2, 3, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18], FindAllForward(snap.Obj, "S Like '*'"));
            Assert.Empty(FindAllForward(snap.Obj, "S Like ''"));
            Assert.Equal([1, 2, 3, 4, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18], FindAllForward(snap.Obj, "S Not Like ''"));
            Assert.Equal([1, 4], FindAllForward(snap.Obj, "S Like 'alpha'"));
            Assert.Equal([1, 4], FindAllForward(snap.Obj, "S Like 'AlphX'"));
            Assert.Equal([7, 11], FindAllForward(snap.Obj, "S Like 'O''Brien'"));
            Assert.Equal([16, 17], FindAllForward(snap.Obj, "S Like 'Stra*'"));
            // Unrecorded 1-character wildcard-free Snapshot positive LIKE refuses cleanly by name
            CallResult singleChar = Method(snap.Obj, "FindFirst", "S Like 'a'");
            Assert.NotNull(singleChar.Failure);
            Assert.Equal(FailureKind.NotModelled, singleChar.Failure!.Kind);
            Assert.StartsWith("NotModelled.FindSnapshotSingleCharLike:", singleChar.Failure.Description, StringComparison.Ordinal);
        }
    }

    // -------------------------------------------------------------------------
    // 5. find-sql-and-deleted-accdb & find-sql-and-deleted-mdb
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(DefCursorAccdb, ".accdb")]
    [InlineData(DefCursorMdb, ".mdb")]
    public void Sql_Find_shapes_aliases_ambiguity_and_deleted_row_skipping_match_sealed_records(string sha, string ext)
    {
        DatabaseObject db = Open(sha, ext, readOnly: false);

        foreach (int rsType in new[] { DbOpenDynaset, DbOpenSnapshot })
        {
            // Unordered & ordered single-table
            foreach (string sql in new[] { "SELECT ID, N FROM T", "SELECT ID, N FROM T ORDER BY ID" })
            {
                using RecordsetScope rs = OpenRs(db, sql, rsType);
                Ok(Method(rs.Obj, "FindFirst", "ID = 4"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 4);
                Ok(Method(rs.Obj, "FindFirst", "N = 40"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 4);
                Ok(Method(rs.Obj, "FindFirst", "ID = 99"));
                AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 0, id: 1);
            }

            // DISTINCT
            using (RecordsetScope rs = OpenRs(db, "SELECT DISTINCT N FROM T", rsType))
            {
                Ok(Method(rs.Obj, "FindFirst", "N = 40"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 40);
                Ok(Method(rs.Obj, "FindFirst", "N = 999"));
                AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 0, id: 10);
            }

            // GROUP BY with aggregate alias C
            using (RecordsetScope rs = OpenRs(db, "SELECT N, Count(*) AS C FROM T GROUP BY N", rsType))
            {
                Ok(Method(rs.Obj, "FindFirst", "N = 40"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 40);
                Ok(Method(rs.Obj, "MoveFirst"));
                Ok(Method(rs.Obj, "FindFirst", "C = 2"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 40);
            }

            // UNION
            using (RecordsetScope rs = OpenRs(db, "SELECT ID FROM PA UNION SELECT ID FROM CH", rsType))
            {
                Ok(Method(rs.Obj, "FindFirst", "ID = 2"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 1, id: 2);
                Ok(Method(rs.Obj, "FindFirst", "ID = 99"));
                AssertState(rs.Obj, noMatch: true, bof: false, eof: false, absPos: 0, id: 1);
            }

            // LEFT JOIN
            using (RecordsetScope rs = OpenRs(db, "SELECT PA.ID AS PAID, CH.ID AS CHID, PA.V, CH.W FROM PA LEFT JOIN CH ON PA.ID = CH.PID", rsType))
            {
                Ok(Method(rs.Obj, "FindFirst", "PAID = 3"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 3);
                Ok(Method(rs.Obj, "MoveFirst"));
                Ok(Method(rs.Obj, "FindFirst", "CHID IS NULL"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 3);
                Ok(Method(rs.Obj, "MoveFirst"));
                Ok(Method(rs.Obj, "FindFirst", "W = 'c2'"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 1, id: 1);
            }

            // INNER JOIN ambiguity: bare ID -> 3079, PA.ID / CH.ID -> match, [PA.ID] -> 3345, V -> match
            using (RecordsetScope rs = OpenRs(db, "SELECT PA.ID, CH.ID, PA.V, CH.W FROM PA INNER JOIN CH ON PA.ID = CH.PID", rsType))
            {
                AssertDaoError(Method(rs.Obj, "FindFirst", "ID = 1"), 3079, publishesErrorInfo: false);
                Ok(Method(rs.Obj, "FindFirst", "PA.ID = 2"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 2, id: 2);
                Ok(Method(rs.Obj, "MoveFirst"));
                Ok(Method(rs.Obj, "FindFirst", "CH.ID = 2"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 1, id: 1);
                Ok(Method(rs.Obj, "MoveFirst"));
                AssertDaoError(Method(rs.Obj, "FindFirst", "[PA.ID] = 2"), 3345, publishesErrorInfo: false);
                Ok(Method(rs.Obj, "FindFirst", "V = 'p2'"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 2, id: 2);
            }

            // Projected expression aliases vs unprojected base column (3070)
            using (RecordsetScope rs = OpenRs(db, "SELECT ID, N + 1 AS NextN, S & 'x' AS Sx FROM T ORDER BY ID", rsType))
            {
                Ok(Method(rs.Obj, "FindFirst", "NextN = 21"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 1, id: 2);
                Ok(Method(rs.Obj, "MoveFirst"));
                Ok(Method(rs.Obj, "FindFirst", "Sx = 'betax'"));
                AssertState(rs.Obj, noMatch: false, bof: false, eof: false, absPos: 1, id: 2);
                Ok(Method(rs.Obj, "MoveFirst"));
                AssertDaoError(Method(rs.Obj, "FindFirst", "N + 1 = 21"), 3070, publishesErrorInfo: false);
                AssertDaoError(Method(rs.Obj, "FindFirst", "N = 20"), 3070, publishesErrorInfo: false);
            }
        }

        // External delete skipping + self-delete + AddNew/Update Find error recovery
        using RecordsetScope rsT = OpenRs(db, "T", DbOpenDynaset);
        using RecordsetScope rsSql = OpenRs(db, "SELECT ID, N FROM T ORDER BY ID", DbOpenDynaset);

        // Populate both cursors first AND verify external delete skipping without 3167 or division by zero
        Ok(Method(db, "Execute", "DELETE FROM T WHERE ID = 3", 128));

        foreach ((string label, DispatchObject rs) in new[] { ("rsT", rsT.Obj), ("rsSql", rsSql.Obj) })
        {
            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "FindFirst", "ID = 3"));
            AssertState(rs, noMatch: true, bof: false, eof: false, absPos: 0, id: 1);

            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "FindFirst", "N = 40"));
            Assert.Equal($"{label}:abs=2,rc=7,id=4", $"{label}:abs={Int32Value(Ok(Get(rs, "AbsolutePosition")))},rc={Int32Value(Ok(Get(rs, "RecordCount")))},id={Int32Value(Ok(Get(rs, "Collect", 0)))}");
            AssertState(rs, noMatch: false, bof: false, eof: false, absPos: 2, id: 4);

            Ok(Method(rs, "MoveFirst"));
            Ok(Method(rs, "FindFirst", "100 \\ (ID - 3) > 1000"));
            AssertState(rs, noMatch: true, bof: false, eof: false, absPos: 0, id: 1);

            Ok(Method(rs, "MoveFirst"));
            AssertDaoError(Method(rs, "FindFirst", "NoSuch = 1"), 3070, publishesErrorInfo: false);
            AssertState(rs, noMatch: false, bof: false, eof: false, absPos: 0, id: 1);
        }

        // Self-delete on rsT -> FindNext finds ID=5; invalid criteria raises 3070 at AbsPos=0
        Ok(Method(rsT.Obj, "FindFirst", "ID = 4"));
        Ok(Method(rsT.Obj, "Delete"));
        Assert.Equal(-1, Int32Value(Ok(Get(rsT.Obj, "AbsolutePosition"))));
        Ok(Method(rsT.Obj, "FindNext", "ID = 5"));
        AssertState(rsT.Obj, noMatch: false, bof: false, eof: false, absPos: 2, id: 5);
        AssertDaoError(Method(rsT.Obj, "FindFirst", "NoSuch = 1"), 3070, publishesErrorInfo: false);
        AssertState(rsT.Obj, noMatch: false, bof: false, eof: false, absPos: 0, id: 1);

        // Self-delete on rsSql -> invalid criteria raises 3070 at AbsPos=0; AddNew/Update -> invalid criteria 3070 -> FindFirst("ID = 9")
        Ok(Method(rsSql.Obj, "FindFirst", "ID = 5"));
        Ok(Method(rsSql.Obj, "Delete"));
        Assert.Equal(-1, Int32Value(Ok(Get(rsSql.Obj, "AbsolutePosition"))));
        AssertDaoError(Method(rsSql.Obj, "FindFirst", "NoSuch = 1"), 3070, publishesErrorInfo: false);
        Assert.Equal(0, Int32Value(Ok(Get(rsSql.Obj, "AbsolutePosition"))));

        Ok(Method(rsSql.Obj, "FindFirst", "ID = 6"));
        AssertState(rsSql.Obj, noMatch: false, bof: false, eof: false, absPos: 3, id: 6);

        Ok(Method(rsSql.Obj, "AddNew"));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rsSql.Obj, "Fields")));
        DispatchObject fId = Recover<DispatchObject>(Ok(Get(flds, "Item", "ID")));
        DispatchObject fN = Recover<DispatchObject>(Ok(Get(flds, "Item", "N")));
        Ok(Put(fId, "Value", 9));
        Ok(Put(fN, "Value", 90));
        Ok(Method(rsSql.Obj, "Update"));

        AssertDaoError(Method(rsSql.Obj, "FindFirst", "NoSuch = 1"), 3070, publishesErrorInfo: false);
        AssertState(rsSql.Obj, noMatch: false, bof: false, eof: false, absPos: 0, id: 1);
        Ok(Method(rsSql.Obj, "FindFirst", "ID = 9"));
        AssertState(rsSql.Obj, noMatch: false, bof: false, eof: false, absPos: 6, id: 9);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private List<int> FindAllForward(DispatchObject rs, string criteria)
    {
        var ids = new List<int>();
        Ok(Method(rs, "FindFirst", criteria));
        while (!BoolValue(Ok(Get(rs, "NoMatch"))))
        {
            ids.Add(Int32Value(Ok(Get(rs, "Collect", 0))));
            Ok(Method(rs, "FindNext", criteria));
        }
        return ids;
    }

    private List<int> FindAllBackward(DispatchObject rs, string criteria)
    {
        var ids = new List<int>();
        Ok(Method(rs, "FindLast", criteria));
        while (!BoolValue(Ok(Get(rs, "NoMatch"))))
        {
            ids.Add(Int32Value(Ok(Get(rs, "Collect", 0))));
            Ok(Method(rs, "FindPrevious", criteria));
        }
        return ids;
    }

    private void AssertState(DispatchObject rs, bool noMatch, bool bof, bool eof, int absPos, int id)
    {
        Assert.Equal(noMatch, BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(bof, BoolValue(Ok(Get(rs, "BOF"))));
        Assert.Equal(eof, BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(absPos, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        Assert.Equal(id, Int32Value(Ok(Get(rs, "Collect", 0))));
    }

    private void AssertStateNoCurrent(DispatchObject rs, bool noMatch, bool bof, bool eof)
    {
        Assert.Equal(noMatch, BoolValue(Ok(Get(rs, "NoMatch"))));
        Assert.Equal(bof, BoolValue(Ok(Get(rs, "BOF"))));
        Assert.Equal(eof, BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(-1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        AssertDaoError(Get(rs, "Collect", 0), 3021, publishesErrorInfo: false);
    }

    private DatabaseObject Open(string sha256, string extension, bool readOnly)
    {
        string path = CopyFixture(sha256, extension);
        DatabaseObject db = Recover<DatabaseObject>(Ok(_engine.DefaultWorkspace.OpenDatabase([Arg(path), Arg(false), Arg(readOnly)])));
        _databases.Add(db);
        return db;
    }

    private RecordsetScope OpenRs(DatabaseObject db, string source, int rsType)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", source, rsType)));
        return new RecordsetScope(this, rs);
    }

    private readonly struct RecordsetScope(Wave217DaoFindSeekTests owner, DispatchObject obj) : IDisposable
    {
        public DispatchObject Obj => obj;
        public void Dispose() => owner.Ok(owner.Method(obj, "Close"));
    }

    private string CopyFixture(string sha256, string extension)
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "CalcDb.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }
        string gz = Path.Combine(root, "evidence", "artifacts", sha256 + ".gz");
        string copy = Path.Combine(Path.GetTempPath(), $"calcdb-w217-{Guid.NewGuid():N}{extension}");
        using (FileStream src = File.OpenRead(gz))
        using (var gzip = new GZipStream(src, CompressionMode.Decompress))
        using (FileStream dst = File.Create(copy))
        {
            gzip.CopyTo(dst);
        }
        _files.Add(copy);
        return copy;
    }

    private void AssertInvokeOk(DispatchObject target, string member, params NativeVariant[] args)
    {
        int dispid = target.Declaration.Member(member, InvokeKind.Method).MemberId;
        var reversed = new NativeVariant[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            reversed[args.Length - 1 - i] = args[i];
        }
        NativeVariant result = default;
        ExcepInfo excep = default;
        uint argErr = 0;
        fixed (NativeVariant* pArgs = reversed)
        {
            var dp = new DispParams { Args = (nint)pArgs, ArgCount = (uint)args.Length };
            int hr = target.Invoke(dispid, (ushort)InvokeKind.Method, &dp, &result, &excep, &argErr);
            try
            {
                Assert.Equal(HResults.S_OK, hr);
            }
            finally
            {
                FreeExcep(excep);
                if ((VarType)result.Vt == VarType.Bstr && result.Pointer != 0)
                {
                    Marshal.FreeBSTR(result.Pointer);
                }
            }
        }
    }

    private void AssertInvokeDaoError(DispatchObject target, string member, int expectedNumber, params NativeVariant[] args)
    {
        int dispid = target.Declaration.Member(member, InvokeKind.Method).MemberId;
        var reversed = new NativeVariant[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            reversed[args.Length - 1 - i] = args[i];
        }
        NativeVariant result = default;
        ExcepInfo excep = default;
        uint argErr = 0;
        fixed (NativeVariant* pArgs = reversed)
        {
            var dp = new DispParams { Args = (nint)pArgs, ArgCount = (uint)args.Length };
            int hr = target.Invoke(dispid, (ushort)InvokeKind.Method, &dp, &result, &excep, &argErr);
            try
            {
                Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
                Assert.Equal(unchecked((int)(0x800A0000u | (uint)expectedNumber)), excep.Scode);
            }
            finally
            {
                FreeExcep(excep);
            }
        }
    }

    private void AssertInvokeNotModelled(DispatchObject target, string member, string expectedName, params NativeVariant[] args)
    {
        int dispid = target.Declaration.Member(member, InvokeKind.Method).MemberId;
        var reversed = new NativeVariant[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            reversed[args.Length - 1 - i] = args[i];
        }
        NativeVariant result = default;
        ExcepInfo excep = default;
        uint argErr = 0;
        fixed (NativeVariant* pArgs = reversed)
        {
            var dp = new DispParams { Args = (nint)pArgs, ArgCount = (uint)args.Length };
            int hr = target.Invoke(dispid, (ushort)InvokeKind.Method, &dp, &result, &excep, &argErr);
            try
            {
                Assert.Equal(HResults.DISP_E_EXCEPTION, hr);
                string desc = excep.Description != 0 ? Marshal.PtrToStringBSTR(excep.Description) : "";
                Assert.StartsWith(expectedName + ":", desc, StringComparison.Ordinal);
            }
            finally
            {
                FreeExcep(excep);
            }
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
    private static NativeVariant RawMissing() => new() { Vt = (ushort)VarType.Error, Int64 = unchecked((uint)HResults.DISP_E_PARAMNOTFOUND) };
    private static NativeVariant RawInt16(short v) => new() { Vt = (ushort)VarType.I2, Int64 = (ushort)v };
    private static NativeVariant RawInt32(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };
    private static NativeVariant RawDouble(double v) => new() { Vt = (ushort)VarType.R8, Int64 = BitConverter.DoubleToInt64Bits(v) };
    private static NativeVariant RawDate(double v) => new() { Vt = (ushort)VarType.Date, Int64 = BitConverter.DoubleToInt64Bits(v) };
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

    private CallResult Ok(CallResult result)
    {
        Assert.Null(result.Failure);
        return result;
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
