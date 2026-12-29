namespace CalcDb.Probes.Cards;

/// <summary>
/// R-CURSOR-1 (CUR-POP, CUR-POS) / R-DAO-1 / R-SQL-1 — Wave 215 Cluster 1 ready-gate probes.
/// Principled ACCDB and Jet 4 MDB twins covering:
/// (1) DAO RecordCount population across plain, ordered, filtered, empty, singleton, scalar, derived,
///     ungrouped aggregate, GROUP BY, HAVING, DISTINCT, DISTINCTROW, TOP / TOP PERCENT, INNER/LEFT/RIGHT/comma joins,
///     2-arm/3-arm/mixed UNION &amp; UNION ALL, TRANSFORM ... PIVOT, and >500-row chunked windows;
/// (2) DAO AbsolutePosition and PercentPosition getters and setters (partial vs full population, query shapes,
///     BOF/EOF recovery, empty tables, out-of-range limits, IDispatch coercion, ByRef, Null/malformed/overflow errors).
/// </summary>
public sealed class RQ117DaoCountAndPositions : ICard
{
    private const string Card = "r-q117-dao-count-and-positions";
    private const string Abs = "AbsolutePosition";
    private const string Pct = "PercentPosition";

    private const string Pair = " PA.ID AS PAID, CH.ID AS CHID";
    private const string InnerJoin = " FROM PA INNER JOIN CH ON PA.ID = CH.PID";
    private const string LeftJoin = " FROM PA LEFT JOIN CH ON PA.ID = CH.PID";
    private const string RightJoin = " FROM PA RIGHT JOIN CH ON PA.ID = CH.PID";
    private const string RevRightJoin = " FROM CH RIGHT JOIN PA ON PA.ID = CH.PID";
    private const string ByPair = " ORDER BY PA.ID, CH.ID";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string txn = "r-txn-1b-main-" + format;
            string sql1 = $"r-sql-1-{format}-main";

            yield return Read("plain-" + format, cursor,
                "Plain SELECT RecordCount across Dynaset, Snapshot, and ForwardOnly: unordered table/heap, indexed and unindexed ORDER BY, filtered, residual predicate, singleton, empty, FROM-less scalar, and derived table.",
                Plain);

            yield return Read("summary-" + format, cursor,
                "Summary and modifier RecordCount across Dynaset and Snapshot: ungrouped aggregates (nonempty/empty/HAVING), GROUP BY (plain/ordered/WHERE/HAVING/TOP/TOP PERCENT/DISTINCT/unique/heap/empty), DISTINCT, DISTINCTROW, TOP, TOP PERCENT, and DISTINCT TOP.",
                p => { Summary(p, Dao.OpenDynaset); Summary(p, Dao.OpenSnapshot); });

            yield return Read("join-union-pivot-" + format, cursor,
                "Join, UNION/UNION ALL, and TRANSFORM ... PIVOT RecordCount across Dynaset and Snapshot: INNER/LEFT/RIGHT/comma joins (plain/ordered/filtered/no-match/grouped/modifiers), 2-arm/3-arm/mixed/arm-modifier UNION & UNION ALL, and inferred/fixed/filtered/empty crosstabs.",
                p => { JoinUnionPivot(p, Dao.OpenDynaset); JoinUnionPivot(p, Dao.OpenSnapshot); });

            yield return Read("large-window-" + format, txn,
                "512-row Big table (>500-row boundary) across Dynaset, Snapshot, and ForwardOnly: plain, ordered ASC/DESC, filtered, DISTINCT, TOP, GROUP BY, and 1024-row UNION ALL at open, MoveNext, Move(499), MoveNext, MoveLast, MoveFirst.",
                LargeWindow);

            yield return Read("empty-table-" + format, sql1,
                "Truly empty table E across Dynaset and Snapshot: RecordCount, BOF, EOF, AbsolutePosition, and PercentPosition (get and put) on plain, DISTINCT, TOP, GROUP BY, INNER/RIGHT joins, UNION ALL, and fixed-heading TRANSFORM.",
                p => { EmptyTable(p, Dao.OpenDynaset); EmptyTable(p, Dao.OpenSnapshot); });

            yield return Read("positions-get-" + format, cursor,
                "DAO AbsolutePosition and PercentPosition get (flanked by RecordCount, BOF, EOF) across named table, plain, ordered, residual, DISTINCT, DISTINCTROW, TOP, GROUP BY, HAVING, aggregate, INNER/LEFT/RIGHT joins, UNION, UNION ALL, TRANSFORM, BOF/EOF boundary walks, and empty results.",
                p => { PositionsGet(p, Dao.OpenDynaset); PositionsGet(p, Dao.OpenSnapshot); });

            yield return Read("positions-put-shapes-" + format, cursor,
                "DAO AbsolutePosition and PercentPosition put before and after MoveLast across named table, unordered/ordered SELECT, DISTINCT, TOP, GROUP BY, HAVING, INNER/LEFT/RIGHT joins, UNION, UNION ALL, and TRANSFORM.",
                p => { PositionsPutShapes(p, Dao.OpenDynaset); PositionsPutShapes(p, Dao.OpenSnapshot); });

            yield return Read("positions-put-args-edges-" + format, cursor,
                "DAO AbsolutePosition and PercentPosition put edge cases: out-of-range ordinals/percents, thirds precision round-trip, BOF/EOF recovery, empty resultset puts, IDispatch scalar/ByRef coercion, and Null/malformed/overflow errors.",
                p => { PositionsPutArgsEdges(p, Dao.OpenDynaset); PositionsPutArgsEdges(p, Dao.OpenSnapshot); });
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> query) =>
        new(Card, name, ["R-CURSOR-1", "CUR-POP", "CUR-POS", "R-DAO-1", "R-SQL-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            query(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after").Modules("end");
        }) { Fixtures = [("main", fixture)] };

    // -----------------------------------------------------------------------------------------------
    // 1. Plain SELECT RecordCount

    private static void Plain(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
        {
            WalkPlain(p, "all", "SELECT ID, N FROM T", type, 8);
            WalkPlain(p, "heap", "SELECT A, B FROM H", type, 4);
            WalkPlain(p, "ordPk", "SELECT ID, N FROM T ORDER BY ID", type, 8);
            WalkPlain(p, "ordIdx", "SELECT ID, N FROM T ORDER BY N", type, 8);
            WalkPlain(p, "ordDesc", "SELECT ID, N FROM T ORDER BY N DESC", type, 8);
            WalkPlain(p, "ordUnidx", "SELECT ID, D FROM T ORDER BY D", type, 8);
            WalkPlain(p, "ordExpr", "SELECT ID, N FROM T ORDER BY ID + 0", type, 8);
            WalkPlain(p, "whereIdx", "SELECT ID, N FROM T WHERE ID >= 3", type, 6);
            WalkPlain(p, "whereScan", "SELECT ID, N FROM T WHERE Fl = True", type, 4);
            WalkPlain(p, "residual", "SELECT ID, N FROM T WHERE ID >= 3 AND Fl = True", type, 3);
            WalkPlain(p, "single", "SELECT ID, N FROM T WHERE ID = 2", type, 1);
            WalkPlain(p, "empty", "SELECT ID, N FROM T WHERE ID < 0", type, 0);
            WalkPlain(p, "scalar", "SELECT 1 AS X", type, 1);
            WalkPlain(p, "derived", "SELECT d.ID FROM (SELECT ID, N FROM T WHERE ID <= 4) AS d", type, 4);
            WalkPlain(p, "derivedOrd", "SELECT d.ID FROM (SELECT ID, N FROM T WHERE ID <= 4) AS d ORDER BY d.ID", type, 4);
        }
    }

    private static void WalkPlain(P p, string name, string sql, int type, int rows)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
        if (rows == 0)
        {
            if (type != Dao.OpenForwardOnly)
            {
                MoveCount(p, rs, "MoveFirst");
                p.Get(rs, "BOF").Get(rs, "EOF");
            }
        }
        else if (type == Dao.OpenForwardOnly)
        {
            for (int i = 0; i < rows; i++)
                MoveCount(p, rs, "MoveNext");
            p.Get(rs, "EOF");
        }
        else
        {
            MoveCount(p, rs, "MovePrevious");
            p.Get(rs, "BOF");
            MoveCount(p, rs, "MoveFirst");
            int steps = Math.Min(rows - 1, 2);
            for (int i = 0; i < steps; i++)
                MoveCount(p, rs, "MoveNext");
            if (steps > 0)
                MoveCount(p, rs, "MovePrevious");
            MoveCount(p, rs, "MoveLast");
            MoveCount(p, rs, "MoveNext");
            p.Get(rs, "EOF");
            MoveCount(p, rs, "MoveFirst");
        }
        p.Call(rs, "Close").Release(rs);
    }

    // -----------------------------------------------------------------------------------------------
    // 2. Summary / Modifier RecordCount

    private static void Summary(P p, int type)
    {
        // Ungrouped aggregates
        ObserveSummary(p, type, "aggCnt", "SELECT Count(*) AS C FROM T", rows: 1);
        ObserveSummary(p, type, "aggCntEmpty", "SELECT Count(*) AS C FROM T WHERE ID < 0", rows: 1);
        ObserveSummary(p, type, "aggSum", "SELECT Sum(N) AS Total FROM T", rows: 1);
        ObserveSummary(p, type, "aggSumEmpty", "SELECT Sum(N) AS Total FROM T WHERE ID < 0", rows: 1);
        ObserveSummary(p, type, "aggMulti", "SELECT Count(*) AS C, Count(S) AS Cs, Sum(N) AS Total FROM T", rows: 1);
        ObserveSummary(p, type, "aggHavPass", "SELECT Count(*) AS C FROM T HAVING Count(*) > 0", rows: 1);
        ObserveSummary(p, type, "aggHavFail", "SELECT Count(*) AS C FROM T HAVING Count(*) > 8", rows: 0);

        // GROUP BY
        const string grp = "SELECT N, Count(*) AS C FROM T GROUP BY N";
        ObserveSummary(p, type, "grpPlain", grp);
        ObserveSummary(p, type, "grpOrd", grp + " ORDER BY N");
        ObserveSummary(p, type, "grpDesc", grp + " ORDER BY N DESC");
        ObserveSummary(p, type, "grpWhere", "SELECT N, Count(*) AS C FROM T WHERE ID >= 3 GROUP BY N");
        ObserveSummary(p, type, "grpWhereOrd", "SELECT N, Count(*) AS C FROM T WHERE ID >= 3 GROUP BY N ORDER BY N");
        ObserveSummary(p, type, "grpHav", grp + " HAVING Count(*) > 0");
        ObserveSummary(p, type, "grpHavOrd", grp + " HAVING Count(*) > 0 ORDER BY N");
        ObserveSummary(p, type, "grpHavOne", grp + " HAVING Count(*) > 1 ORDER BY N", rows: 1);
        ObserveSummary(p, type, "grpHavNone", grp + " HAVING Count(*) > 2 ORDER BY N", rows: 0);
        ObserveSummary(p, type, "grpEmpty", "SELECT N, Count(*) AS C FROM T WHERE ID < 0 GROUP BY N", rows: 0);
        ObserveSummary(p, type, "grpTop", "SELECT TOP 4 N, Count(*) AS C FROM T GROUP BY N");
        ObserveSummary(p, type, "grpTopOrd", "SELECT TOP 4 N, Count(*) AS C FROM T GROUP BY N ORDER BY N");
        ObserveSummary(p, type, "grpPct", "SELECT TOP 50 PERCENT N, Count(*) AS C FROM T GROUP BY N");
        ObserveSummary(p, type, "grpPctOrd", "SELECT TOP 50 PERCENT N, Count(*) AS C FROM T GROUP BY N ORDER BY N");
        ObserveSummary(p, type, "grpDist", "SELECT DISTINCT N, Count(*) AS C FROM T GROUP BY N");
        ObserveSummary(p, type, "grpDistOrd", "SELECT DISTINCT N, Count(*) AS C FROM T GROUP BY N ORDER BY N");
        ObserveSummary(p, type, "grpPk", "SELECT ID, Count(*) AS C FROM T GROUP BY ID");
        ObserveSummary(p, type, "grpHeap", "SELECT A, Count(*) AS C FROM H GROUP BY A");

        // DISTINCT, DISTINCTROW, TOP, TOP PERCENT, DISTINCT TOP
        foreach ((string name, string mod) in new[]
        {
            ("dist", "DISTINCT"),
            ("distRow", "DISTINCTROW"),
            ("distTop", "DISTINCT TOP 3"),
        })
        {
            ObserveSummary(p, type, name, $"SELECT {mod} N FROM T");
            ObserveSummary(p, type, name + "Ord", $"SELECT {mod} N FROM T ORDER BY N");
            ObserveSummary(p, type, name + "Pk", $"SELECT {mod} ID FROM T ORDER BY ID");
            ObserveSummary(p, type, name + "Unidx", $"SELECT {mod} D FROM T ORDER BY D");
            ObserveSummary(p, type, name + "Heap", $"SELECT {mod} A FROM H ORDER BY A");
            ObserveSummary(p, type, name + "Empty", $"SELECT {mod} N FROM T WHERE ID < 0 ORDER BY N", rows: 0);
        }

        foreach ((string name, string mod) in new[]
        {
            ("top", "TOP 3"),
            ("topPct", "TOP 50 PERCENT"),
            ("topAllPct", "TOP 100 PERCENT"),
        })
        {
            ObserveSummary(p, type, name, $"SELECT {mod} ID, N FROM T");
            ObserveSummary(p, type, name + "Pk", $"SELECT {mod} ID, N FROM T ORDER BY ID");
            ObserveSummary(p, type, name + "Ties", $"SELECT {mod} ID, N FROM T ORDER BY N");
            ObserveSummary(p, type, name + "Heap", $"SELECT {mod} A FROM H ORDER BY A");
            ObserveSummary(p, type, name + "Empty", $"SELECT {mod} ID, N FROM T WHERE ID < 0 ORDER BY ID", rows: 0);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 3. Join / Union / Crosstab RecordCount

    private static void JoinUnionPivot(P p, int type)
    {
        // Joins
        foreach ((string name, string join) in new[]
        {
            ("inner", InnerJoin),
            ("left", LeftJoin),
            ("right", RightJoin),
            ("revRight", RevRightJoin),
            ("comma", " FROM PA, CH WHERE PA.ID = CH.PID"),
        })
        {
            ObserveSummary(p, type, "j_" + name, "SELECT" + Pair + join);
            ObserveSummary(p, type, "j_" + name + "Ord", "SELECT" + Pair + join + ByPair);
        }
        ObserveSummary(p, type, "j_innerChild", "SELECT" + Pair + InnerJoin + " ORDER BY CH.ID");
        ObserveSummary(p, type, "j_leftNull", "SELECT" + Pair + LeftJoin + " WHERE CH.ID IS NULL", rows: 1);
        ObserveSummary(p, type, "j_noMatchIn", "SELECT T.ID, H.A FROM T INNER JOIN H ON T.N = H.A", rows: 0);
        ObserveSummary(p, type, "j_noMatchL", "SELECT T.ID, H.A FROM T LEFT JOIN H ON T.N = H.A");
        ObserveSummary(p, type, "j_noMatchR", "SELECT T.ID, H.A FROM T RIGHT JOIN H ON T.N = H.A");

        // Grouped / modified joins
        foreach ((string name, string join, int rows) in new[]
        {
            ("in", InnerJoin, 2), ("l", LeftJoin, 3), ("r", RevRightJoin, 3),
        })
        {
            string g = "SELECT PA.ID, Count(CH.ID) AS C" + join + " GROUP BY PA.ID";
            ObserveSummary(p, type, "jg_" + name, g, rows);
            ObserveSummary(p, type, "jg_" + name + "Ord", g + " ORDER BY PA.ID", rows);
            ObserveSummary(p, type, "jg_" + name + "Hav", g + " HAVING Count(*) > 0 ORDER BY PA.ID", rows);
            ObserveSummary(p, type, "jg_" + name + "Cnt", "SELECT Count(*) AS C" + join, rows: 1);
            ObserveSummary(p, type, "jd_" + name, "SELECT DISTINCT PA.ID" + join + " ORDER BY PA.ID", rows);
            ObserveSummary(p, type, "jt_" + name, "SELECT TOP 2" + Pair + join + ByPair, rows: 2);
        }
        ObserveSummary(p, type, "jdr_in", "SELECT DISTINCTROW PA.ID" + InnerJoin + " ORDER BY PA.ID", rows: 2);

        // UNION and UNION ALL (2-arm, 3-arm, mixed, arm modifiers, empty)
        const string arm = "SELECT ID, N FROM T";
        foreach ((string label, string op) in new[] { ("uDist", " UNION "), ("uAll", " UNION ALL ") })
        {
            string dup = arm + op + arm;
            ObserveSummary(p, type, label, dup);
            ObserveSummary(p, type, label + "Ord", dup + " ORDER BY ID");
            ObserveSummary(p, type, label + "Disjoint", arm + " WHERE ID = 1" + op + arm + " WHERE ID = 2", rows: 2);
            ObserveSummary(p, type, label + "FirstEmpty", arm + " WHERE ID < 0" + op + arm);
            ObserveSummary(p, type, label + "Empty", arm + " WHERE ID < 0" + op + arm + " WHERE ID < 0", rows: 0);
            string three = "SELECT ID FROM T WHERE ID <= 2" + op + "SELECT ID + 10 FROM T WHERE ID = 3" + op + "SELECT ID + 20 FROM T WHERE ID > 6";
            ObserveSummary(p, type, label + "Three", three);
            ObserveSummary(p, type, label + "ThreeOrd", three + " ORDER BY ID");
            ObserveSummary(p, type, label + "ArmDist", "SELECT DISTINCT ID FROM T" + op + "SELECT ID FROM T");
            ObserveSummary(p, type, label + "ArmGrp", "SELECT ID FROM T GROUP BY ID" + op + "SELECT ID FROM T");
            ObserveSummary(p, type, label + "ArmTop", "SELECT TOP 3 ID FROM T" + op + "SELECT ID FROM T");
            ObserveSummary(p, type, label + "ArmJoin", "SELECT CH.ID" + InnerJoin + op + "SELECT ID FROM T");
        }
        ObserveSummary(p, type, "uMixAllLast", "SELECT ID FROM T UNION SELECT ID FROM T UNION ALL SELECT ID FROM T");
        ObserveSummary(p, type, "uMixDistLast", "SELECT ID FROM T UNION ALL SELECT ID FROM T UNION SELECT ID FROM T");

        // TRANSFORM ... PIVOT
        ObserveSummary(p, type, "pivT", "TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N PIVOT Fl");
        ObserveSummary(p, type, "pivTDist", "TRANSFORM Sum(ID) SELECT DISTINCT N FROM T GROUP BY N PIVOT Fl");
        ObserveSummary(p, type, "pivTRow", "TRANSFORM Sum(ID) SELECT DISTINCTROW N FROM T GROUP BY N PIVOT Fl");
        ObserveSummary(p, type, "pivTOrd", "TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N ORDER BY N DESC PIVOT Fl");
        ObserveSummary(p, type, "pivTFixed", "TRANSFORM Sum(ID) SELECT Fl FROM T GROUP BY Fl PIVOT Cd IN ('c1','c2')", rows: 2);
        ObserveSummary(p, type, "pivCh", "TRANSFORM Sum(ID) SELECT PID FROM CH GROUP BY PID PIVOT W", rows: 2);
        ObserveSummary(p, type, "pivChFixed", "TRANSFORM Sum(ID) SELECT PID FROM CH GROUP BY PID PIVOT W IN ('c1','c2')", rows: 2);
        ObserveSummary(p, type, "pivEmpty", "TRANSFORM Sum(ID) SELECT N FROM T WHERE ID < 0 GROUP BY N PIVOT Cd IN ('c1','c2')", rows: 0);
    }

    private static void ObserveSummary(P p, int type, string name, string sql, int rows = 3)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type).Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
        if (rows > 0)
        {
            MoveCount(p, rs, "MovePrevious");
            p.Get(rs, "BOF");
            MoveCount(p, rs, "MoveFirst");
            int steps = Math.Min(rows - 1, 2);
            for (int i = 0; i < steps; i++)
                MoveCount(p, rs, "MoveNext");
            if (steps > 0)
                MoveCount(p, rs, "MovePrevious");
            MoveCount(p, rs, "MoveLast");
            MoveCount(p, rs, "MoveNext");
            p.Get(rs, "EOF");
            MoveCount(p, rs, "MoveFirst");
        }
        p.Call(rs, "Close").Release(rs);
    }

    // -----------------------------------------------------------------------------------------------
    // 4. >500-row chunked population window (r-txn-1b-main Big: 512 rows)

    private static void LargeWindow(P p)
    {
        foreach ((string name, string sql, int type) in new[]
        {
            ("plainD", "SELECT ID FROM Big", Dao.OpenDynaset),
            ("plainS", "SELECT ID FROM Big", Dao.OpenSnapshot),
            ("plainF", "SELECT ID FROM Big", Dao.OpenForwardOnly),
            ("ordD", "SELECT ID FROM Big ORDER BY ID", Dao.OpenDynaset),
            ("ordDescD", "SELECT ID FROM Big ORDER BY ID DESC", Dao.OpenDynaset),
            ("whereD", "SELECT ID FROM Big WHERE ID > 5", Dao.OpenDynaset),
            ("distD", "SELECT DISTINCT ID FROM Big ORDER BY ID", Dao.OpenDynaset),
            ("distS", "SELECT DISTINCT ID FROM Big ORDER BY ID", Dao.OpenSnapshot),
            ("topD", "SELECT TOP 505 ID FROM Big ORDER BY ID", Dao.OpenDynaset),
            ("topS", "SELECT TOP 505 ID FROM Big ORDER BY ID", Dao.OpenSnapshot),
            ("grpD", "SELECT ID, Count(*) AS C FROM Big GROUP BY ID", Dao.OpenDynaset),
            ("grpS", "SELECT ID, Count(*) AS C FROM Big GROUP BY ID", Dao.OpenSnapshot),
            ("uAllD", "SELECT ID FROM Big UNION ALL SELECT ID FROM Big", Dao.OpenDynaset),
            ("uAllS", "SELECT ID FROM Big UNION ALL SELECT ID FROM Big", Dao.OpenSnapshot),
        })
        {
            bool pos = type != Dao.OpenForwardOnly;
            p.OpenRs(name, "db", sql, type).Get(name, "RecordCount");
            if (pos) p.Get(name, Abs).Get(name, Pct);

            p.Call(name, "MoveNext").Get(name, "RecordCount");
            if (pos) p.Get(name, Abs).Get(name, Pct);

            p.Call(name, "Move", A.I4(499)).Get(name, "RecordCount");
            if (pos) p.Get(name, Abs).Get(name, Pct);

            p.Call(name, "MoveNext").Get(name, "RecordCount");
            if (pos) p.Get(name, Abs).Get(name, Pct);

            if (pos)
            {
                p.Call(name, "MoveLast").Get(name, "RecordCount").Get(name, Abs).Get(name, Pct);
                p.Call(name, "MoveFirst").Get(name, "RecordCount").Get(name, Abs).Get(name, Pct);
            }
            p.Call(name, "Close").Release(name);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 5. Truly empty table E (r-sql-1)

    private static void EmptyTable(P p, int type)
    {
        foreach ((string name, string sql) in new[]
        {
            ("named", "E"),
            ("plain", "SELECT id, g FROM E"),
            ("dist", "SELECT DISTINCT g FROM E ORDER BY g"),
            ("top", "SELECT TOP 3 id, g FROM E ORDER BY g DESC, id"),
            ("grp", "SELECT g, Count(*) AS C FROM E GROUP BY g"),
            ("inner", "SELECT E.id, L.name FROM E INNER JOIN L ON E.g = L.id"),
            ("right", "SELECT L.id AS LID, E.id AS EID FROM L RIGHT JOIN E ON L.id = E.g ORDER BY E.id"),
            ("uAll", "SELECT id, g FROM E UNION ALL SELECT id, g FROM E"),
            ("pivot", "TRANSFORM Sum(id) SELECT g FROM E GROUP BY g PIVOT id IN (1,2)"),
        })
        {
            string rs = name + type;
            p.OpenRs(rs, "db", sql, type);
            ReadPos(p, rs);
            p.Put(rs, Pct, A.I4(50)).Errors();
            p.Put(rs, Abs, A.I4(0)).Errors();
            ReadPos(p, rs);
            p.Call(rs, "Close").Release(rs);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 6. DAO AbsolutePosition & PercentPosition GET across query shapes

    private static void PositionsGet(P p, int type)
    {
        foreach ((string name, string sql, int steps, bool empty) in new[]
        {
            ("named", "T", 2, false),
            ("plain", "SELECT ID, N FROM T", 2, false),
            ("ordered", "SELECT ID, N FROM T ORDER BY ID", 2, false),
            ("residual", "SELECT ID, N FROM T WHERE ID >= 3 AND Fl = True", 2, false),
            ("distOrd", "SELECT DISTINCT N FROM T ORDER BY N", 2, false),
            ("distPlain", "SELECT DISTINCT N FROM T", 2, false),
            ("distRow", "SELECT DISTINCTROW N FROM T", 2, false),
            ("top", "SELECT TOP 3 ID, N FROM T ORDER BY N DESC, ID", 2, false),
            ("topPct", "SELECT TOP 50 PERCENT ID, N FROM T ORDER BY ID", 2, false),
            ("grp", "SELECT N, Count(*) AS C FROM T GROUP BY N", 2, false),
            ("grpOrd", "SELECT N, Count(*) AS C FROM T GROUP BY N ORDER BY N", 2, false),
            ("grpHav", "SELECT N, Count(*) AS C FROM T GROUP BY N HAVING Count(*) > 0 ORDER BY N", 2, false),
            ("grpHavEmpty", "SELECT N, Count(*) AS C FROM T GROUP BY N HAVING Count(*) > 2 ORDER BY N", 0, true),
            ("agg", "SELECT Count(*) AS C FROM T", 0, false),
            ("inner", "SELECT" + Pair + InnerJoin, 2, false),
            ("left", "SELECT" + Pair + LeftJoin, 2, false),
            ("right", "SELECT" + Pair + RevRightJoin + ByPair, 2, false),
            ("union", "SELECT ID, N FROM T UNION SELECT ID, N FROM T", 2, false),
            ("unionAll", "SELECT ID, N FROM T UNION ALL SELECT ID, N FROM T", 2, false),
            ("unionAllOrd", "SELECT ID, N FROM T UNION ALL SELECT ID, N FROM T ORDER BY ID", 2, false),
            ("pivot", "TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N PIVOT Fl", 2, false),
            ("empty", "SELECT ID, N FROM T WHERE ID < 0", 0, true),
        })
        {
            string rs = name + type;
            p.OpenRs(rs, "db", sql, type);
            ReadPos(p, rs);
            if (!empty)
            {
                for (int i = 0; i < steps; i++)
                    StepPos(p, rs, "MoveNext");
                if (steps > 0)
                    StepPos(p, rs, "MovePrevious");
                StepPos(p, rs, "MoveLast");
                StepPos(p, rs, "MoveNext");      // EOF
                StepPos(p, rs, "MovePrevious");  // recover from EOF
                StepPos(p, rs, "MoveFirst");
                StepPos(p, rs, "MovePrevious");  // BOF
                StepPos(p, rs, "MoveNext");      // recover from BOF
            }
            p.Call(rs, "Close").Release(rs);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 7. DAO AbsolutePosition & PercentPosition PUT across query shapes

    private static void PositionsPutShapes(P p, int type)
    {
        foreach ((string name, string sql, bool pair) in new[]
        {
            ("named", "T", false),
            ("plain", "SELECT ID, N FROM T", false),
            ("ordered", "SELECT ID, N FROM T ORDER BY ID", false),
            ("distinct", "SELECT DISTINCT N FROM T ORDER BY N", false),
            ("top", "SELECT TOP 3 ID, N FROM T ORDER BY N DESC, ID", false),
            ("group", "SELECT N, Count(*) AS C FROM T GROUP BY N", false),
            ("having", "SELECT N, Count(*) AS C FROM T GROUP BY N HAVING Count(*) > 0 ORDER BY N", false),
            ("inner", "SELECT" + Pair + InnerJoin, true),
            ("left", "SELECT" + Pair + LeftJoin + ByPair, true),
            ("right", "SELECT" + Pair + RevRightJoin + ByPair, true),
            ("union", "SELECT ID, N FROM T UNION SELECT ID, N FROM T", false),
            ("unionAll", "SELECT ID, N FROM T UNION ALL SELECT ID, N FROM T", false),
            ("unionAllOrd", "SELECT ID, N FROM T UNION ALL SELECT ID, N FROM T ORDER BY ID", false),
            ("pivot", "TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N PIVOT Fl", false),
        })
        {
            string rs = name + type;
            p.OpenRs(rs, "db", sql, type);
            ReadPosVal(p, rs, pair);
            p.Call(rs, "MoveNext");
            ReadPosVal(p, rs, pair);

            // Before MoveLast (potentially partially populated)
            PutAndRead(p, rs, Abs, A.I4(0), pair);
            PutAndRead(p, rs, Pct, A.I4(50), pair);
            PutAndRead(p, rs, Pct, A.I4(100), pair);
            PutAndRead(p, rs, Abs, A.I4(1), pair);

            // After MoveLast (fully populated)
            p.Call(rs, "MoveLast");
            ReadPosVal(p, rs, pair);
            PutAndRead(p, rs, Pct, A.I4(25), pair);
            PutAndRead(p, rs, Abs, A.I4(0), pair);
            p.Call(rs, "Close").Release(rs);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 8. DAO AbsolutePosition & PercentPosition PUT arguments, limits, BOF/EOF recovery, errors

    private static void PositionsPutArgsEdges(P p, int type)
    {
        // A. Out-of-range limits after MoveLast on base (8), distinct (7), left join (4)
        foreach ((string name, string sql, int rows) in new[]
        {
            ("limBase", "SELECT ID, N FROM T ORDER BY ID", 8),
            ("limDist", "SELECT DISTINCT N FROM T ORDER BY N", 7),
            ("limJoin", "SELECT" + Pair + LeftJoin + ByPair, 4),
        })
        {
            string rs = name + type;
            p.OpenRs(rs, "db", sql, type).Call(rs, "MoveLast");
            ReadPosVal(p, rs);
            foreach (int ord in new[] { -1, rows, rows + 1 })
            {
                p.Put(rs, Abs, A.I4(ord)).Errors();
                ReadPosVal(p, rs);
            }
            foreach (int pct in new[] { -10, 0, 99, 100, 101, 150 })
            {
                p.Put(rs, Pct, A.I4(pct)).Errors();
                ReadPosVal(p, rs);
            }
            p.Call(rs, "Close").Release(rs);
        }

        // B. Thirds Single precision round-trip on 3-row PA and 3-row inner join
        foreach ((string name, string sql) in new[]
        {
            ("thirdsNamed", "PA"),
            ("thirdsOrd", "SELECT ID FROM PA ORDER BY ID"),
            ("thirdsJoin", "SELECT CH.ID" + InnerJoin + " ORDER BY CH.ID"),
        })
        {
            string rs = name + type;
            p.OpenRs(rs, "db", sql, type).Call(rs, "MoveLast").Get(rs, "RecordCount");
            foreach (float pct in new[] { 100f / 3f, 200f / 3f, 33.334f, 66.667f })
                p.Put(rs, Pct, A.R4(pct)).Get(rs, Abs).Get(rs, Pct).Get(rs, "Collect", A.I4(0));
            p.Call(rs, "Close").Release(rs);
        }

        // C. Independent BOF and EOF recovery via put AbsolutePosition / put PercentPosition
        foreach ((string name, string sql) in new[]
        {
            ("recNamed", "T"),
            ("recOrd", "SELECT ID, N FROM T ORDER BY ID"),
            ("recDist", "SELECT DISTINCT N FROM T ORDER BY N"),
            ("recJoin", "SELECT" + Pair + LeftJoin + ByPair),
        })
        foreach (bool useAbs in new[] { false, true })
        {
            string rs = name + (useAbs ? "Abs" : "Pct") + type;
            p.OpenRs(rs, "db", sql, type);
            foreach (bool atBof in new[] { true, false })
            {
                p.Call(rs, atBof ? "MoveFirst" : "MoveLast")
                    .Call(rs, atBof ? "MovePrevious" : "MoveNext")
                    .Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF")
                    .Put(rs, useAbs ? Abs : Pct, A.I4(useAbs ? 0 : 50)).Errors()
                    .Get(rs, "BOF").Get(rs, "EOF");
                ReadPosVal(p, rs);
            }
            p.Call(rs, "Close").Release(rs);
        }

        // D. IDispatch scalar & ByRef coercion and invalid/overflow error handling
        string argRs = "args" + type;
        p.OpenRs(argRs, "db", "SELECT ID, N FROM T ORDER BY ID", type).Call(argRs, "MoveLast");
        foreach (bool useAbs in new[] { true, false })
        {
            int target = useAbs ? 1 : 50;
            Arg[] valid =
            [
                A.I4(target), A.I2((short)target), A.UI1((byte)target), A.R4(target), A.R8(target),
                A.Date(target), A.Cy(target), A.Str(useAbs ? "1" : "50"), A.Bool(false), A.Bool(true),
                A.R8(useAbs ? 1.5 : 62.5), A.Empty,
                A.ByRef(A.I4(target), typed: true), A.ByRef(A.I4(target), typed: false),
            ];
            foreach (Arg value in valid)
            {
                p.Call(argRs, "MoveFirst").Put(argRs, useAbs ? Abs : Pct, value)
                    .Get(argRs, "Collect", A.I4(0)).Get(argRs, Abs).Get(argRs, Pct);
            }

            p.Call(argRs, "MoveFirst").Call(argRs, "MoveNext");
            Arg[] bad =
            [
                A.Null, A.Str("abc"), A.R8(1e20), A.R8(1e39), A.R8(-1e39),
                A.ByRef(A.R8(1e39), typed: true), A.ByRef(A.Str("abc"), typed: true),
            ];
            foreach (Arg value in bad)
            {
                p.Put(argRs, useAbs ? Abs : Pct, value).Errors();
                ReadPosVal(p, argRs);
            }
        }
        p.Call(argRs, "Close").Release(argRs);
    }

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static void MoveCount(P p, string rs, string move) =>
        p.Call(rs, move).Get(rs, "RecordCount");

    private static void StepPos(P p, string rs, string move)
    {
        p.Call(rs, move);
        ReadPos(p, rs);
    }

    private static void ReadPos(P p, string rs) =>
        p.Get(rs, "RecordCount").Get(rs, Abs).Get(rs, Pct)
            .Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");

    private static void PutAndRead(P p, string rs, string prop, Arg value, bool pair)
    {
        p.Put(rs, prop, value).Errors();
        ReadPosVal(p, rs, pair);
    }

    private static void ReadPosVal(P p, string rs, bool pair = false)
    {
        p.Get(rs, "RecordCount").Get(rs, Abs).Get(rs, Pct).Get(rs, "RecordCount")
            .Get(rs, "Collect", A.I4(0));
        if (pair)
            p.Get(rs, "Collect", A.I4(1));
    }
}
