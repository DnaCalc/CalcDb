namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POS and CUR-POP. Separate IDispatch coercion
/// from positioning a partially populated DAO result. Observe row identity,
/// population and both positions before and after moving the cursor.</summary>
public sealed class RQ131DaoPositionSetters : ICard
{
    private const string Abs = "AbsolutePosition";
    private const string Pct = "PercentPosition";
    private const string Ordered = "SELECT ID, FText FROM T ORDER BY ID";
    private const string Distinct = "SELECT DISTINCT N FROM T ORDER BY N";
    private const string Group = "SELECT N, Count(*) AS C FROM T GROUP BY N";
    private const string Join = "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA LEFT JOIN CH ON PA.ID = CH.PID";
    private const string Arm = "SELECT ID, V FROM T";
    private const string Both = Arm + " UNION ALL " + Arm;
    private enum Form { Value, Typed, Variant }

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string direct = "r-q32-" + format;
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string matrix = "r-q118-r109-matrix-" + format;
            foreach (Form form in Enum.GetValues<Form>())
            {
                string label = form.ToString().ToLowerInvariant();
                yield return Read("arguments-" + label + "-" + format, direct,
                    $"Q32 named T and ordered SELECT. Compare {label} arguments after MoveLast. Read ID, ordinal and percent after each assignment.",
                    (p, type) => Arguments(p, type, form));
            }
            yield return Read("dispatch-" + format, direct,
                "DispatchScalarCoercionTests position puts on a named dynaset immediately after rejected Null and Missing moves.",
                Dispatch);
            yield return Read("plain-" + format, cursor,
                "Q123 plain projection. Read PercentPosition after one MoveNext, put zero in percent then absolute, and read back both.",
                Plain, readOnly: false);
            yield return Read("conversion-" + format, direct,
                "Q32 named T and ordered SELECT. Separate malformed arguments and overflow from out-of-range positions. Check DBEngine.Errors and current row.",
                Conversion);
            yield return Read("first-" + format, direct,
                "Compare Q32 PercentPosition assignment at open by typed reference with assignment after a MoveNext.", First);
            yield return Read("conversion-five-" + format, "r-q122-ado-fixtures-trc-" + format,
                "Wave 71 five-row control on TRc. Compare named and ordered puts before full population with a writable database open.",
                Five, readOnly: false);
            yield return Read("magnitude-" + format, direct,
                "On four fully populated rows compare large valid Single percentages with conversion overflow. Restart at ID 2 before each assignment.", Magnitude);
            yield return Read("direct-" + format, direct,
                "Compare named T and the same ordered projection at the second row and after MoveLast.", Direct);
            yield return Read("selection-" + format, cursor,
                "Compare ordinary, DISTINCT, TOP, grouped and HAVING shapes after one MoveNext.", Selection);
            yield return Read("joins-" + format, cursor,
                "Compare inner and outer joins after one MoveNext with and without explicit order. Capture both row IDs.", Joins);
            yield return Read("combined-" + format, matrix,
                "Compare UNION, UNION ALL, grouped TOP and crosstab positions after one MoveNext.", Combined);
            yield return Read("limits-" + format, cursor,
                "Set positions at and outside known limits. Compare DISTINCT and LEFT JOIN to the ordered base source.", Limits);
            yield return Read("edges-" + format, cursor,
                "Try setting percent or absolute position after moving past either end, or on an empty result.", Edges);
            yield return Read("recovery-" + format, cursor,
                "Set percent or absolute position independently after crossing either end. Read row identities and counts immediately after each assignment.", Recovery);
            yield return Read("windows-" + format, "r-q116-repeat-" + format,
                "Compare partially populated cursors beyond 500 rows. Set percent 50 and 100 and check positions around ordinal 500.", Windows);
            yield return Read("precision-" + format, "r-q116-repeat-" + format,
                "PercentPosition near whole-ordinal boundaries. Compare named, ordered and grouped routes over 10000 rows.", Precision);
            yield return Read("early-join-" + format, cursor,
                "Compare the single-column thirds join before MoveLast, on row two and after returning to the first row.", EarlyJoin);
            yield return Read("thirds-" + format, cursor,
                "Can the Single percentages for ordinal 1 and 2 of 3 be assigned back? Compare a named table, an ordered query and a join.", Thirds);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P, int> run, bool readOnly = true) =>
        new("r-q131-dao-position-setters", name, ["R-CURSOR-1", "CUR-POS", "CUR-POP", "R-DAO-1", "R-ERR-1", "ERR-BIND"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb(readOnly: readOnly);
            run(p, Dao.OpenDynaset);
            run(p, Dao.OpenSnapshot);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Arguments(P p, int type, Form form)
    {
        foreach (bool named in new[] { true, false })
        {
            string rs = (named ? "named" : "ordered") + type;
            p.OpenRs(rs, "db", named ? "T" : Ordered, type).Call(rs, "MoveLast");
            foreach (bool absolute in new[] { false, true })
            {
                int target = absolute ? 1 : 50;
                Arg[] values =
                [
                    A.I4(target), A.I2((short)target), A.UI1((byte)target), A.R4(target), A.R8(target),
                    A.Date(target), A.Cy(target), A.Str(absolute ? "1" : "50"), A.Bool(false), A.Bool(true),
                    A.R8(absolute ? 1.5 : 62.5), A.R4(absolute ? 2.5f : 99.5f),
                ];
                foreach (Arg value in values)
                    Test(value);
                if (form != Form.Typed)
                    Test(A.Empty);

                void Test(Arg value)
                {
                    Arg argument = form == Form.Value ? value : A.ByRef(value, typed: form == Form.Typed);
                    p.Call(rs, "MoveFirst").Put(rs, absolute ? Abs : Pct, argument)
                        .Get(rs, "Collect", A.I4(0)).Get(rs, Abs).Get(rs, Pct);
                }
            }
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Dispatch(P p, int type)
    {
        p.OpenRs("rs", "db", "T", type)
            .Call("rs", "Move", A.Null).Call("rs", "Move", A.Missing);
        foreach (Arg value in new[] { A.I2(50), A.Cy(50), A.Date(50), A.ByRef(A.I2(50), typed: true),
            A.ByRef(A.Date(1), typed: true), A.R8(1e39), A.Null })
            p.Put("rs", Pct, value);
        Position(p, "rs");
        p.Call("rs", "Close").Release("rs");
    }

    private static void Plain(P p, int type)
    {
        p.OpenRs("rs", "db", "SELECT ID, N FROM T", type).Call("rs", "MoveNext")
            .Get("rs", Pct).Put("rs", Pct, A.I4(0)).Put("rs", Abs, A.I4(0)).Get("rs", Abs);
        Position(p, "rs");
        p.Call("rs", "Close").Release("rs");
    }

    private static void Conversion(P p, int type)
    {
        foreach (bool named in new[] { true, false })
        {
            string rs = (named ? "named" : "ordered") + type;
            p.OpenRs(rs, "db", named ? "T" : Ordered, type).Call(rs, "MoveNext");
            Position(p, rs);
            foreach (string property in new[] { Abs, Pct })
            {
                Arg[] bad =
                [
                    A.Null, A.Str("abc"), A.R8(1e20), A.R8(1e39), A.R8(-1e39),
                    A.ByRef(A.R8(1e39), typed: true), A.ByRef(A.R8(1e39)), A.ByRef(A.Str("abc"), typed: true),
                ];
                foreach (Arg argument in bad)
                {
                    p.Put(rs, property, argument).Errors();
                    Position(p, rs);
                }
            }
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void First(P p, int type)
    {
        foreach (bool named in new[] { true, false })
        {
            string rs = (named ? "named" : "ordered") + type;
            p.OpenRs(rs, "db", named ? "T" : Ordered, type)
                .Put(rs, Pct, A.ByRef(A.I4(50), typed: true));
            Position(p, rs);
            p.Call(rs, "MoveNext").Put(rs, Pct, A.ByRef(A.I4(50), typed: true));
            Position(p, rs);
            p.Put(rs, Pct, A.ByRef(A.Date(1.0), typed: true));
            Position(p, rs);
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Magnitude(P p, int type)
    {
        foreach (bool named in new[] { true, false })
        {
            string rs = (named ? "named" : "ordered") + type;
            p.OpenRs(rs, "db", named ? "T" : Ordered, type).Call(rs, "MoveLast").Get(rs, "RecordCount");
            foreach (double percent in new[]
            {
                150.0, 1e6, 1e9, 1e10, 5e10, 25.0 * 2147483648, 6e10,
                25.0 * 4294967296, 1.1e11, 1e12, 1e15, 1e18, 1e19, 1e20, -1e20, 1e22, 1e38, 1e39,
            })
            {
                p.Put(rs, Abs, A.I4(1)).Put(rs, Pct, A.R8(percent))
                    .Get(rs, "Collect", A.I4(0)).Get(rs, Abs).Get(rs, Pct);
            }
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Five(P p, int type)
    {
        foreach (bool named in new[] { true, false })
        {
            string rs = (named ? "named" : "ordered") + type;
            p.OpenRs(rs, "db", named ? "TRc" : "SELECT ID, V FROM TRc ORDER BY ID", type);
            Position(p, rs);
            foreach (Arg bad in new[] { A.Null, A.Str("abc") })
                p.Put(rs, Abs, bad).Errors().Put(rs, Pct, bad).Errors();
            p.Put(rs, Abs, A.R8(1e20)).Errors();
            Position(p, rs);
            p.Put(rs, Pct, A.R8(1e39)).Errors();
            Position(p, rs);
            p.Call(rs, "MoveLast").Put(rs, Abs, A.Empty);
            Position(p, rs);
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Direct(P p, int type)
    {
        Walk(p, type, "named", "T");
        Walk(p, type, "ordered", Ordered);
    }

    private static void Selection(P p, int type)
    {
        Walk(p, type, "plain", "SELECT ID, N FROM T");
        Walk(p, type, "distinct", Distinct);
        Walk(p, type, "top", "SELECT TOP 3 ID, N FROM T ORDER BY N DESC, ID");
        Walk(p, type, "group", Group);
        Walk(p, type, "having", Group + " HAVING Count(*) > 0 ORDER BY N");
    }

    private static void Joins(P p, int type)
    {
        foreach (string kind in new[] { "INNER", "LEFT", "RIGHT" })
        {
            string sql = Join.Replace("LEFT", kind, StringComparison.Ordinal);
            Walk(p, type, kind, sql, pair: true);
            Walk(p, type, kind + "Order", sql + " ORDER BY PA.ID, CH.ID", pair: true);
        }
    }

    private static void Combined(P p, int type)
    {
        Walk(p, type, "union", Arm + " UNION " + Arm);
        Walk(p, type, "all", Both);
        Walk(p, type, "ordered", Both + " ORDER BY ID");
        Walk(p, type, "top", "SELECT TOP 3 Tag, Sum(V) AS Total FROM T GROUP BY Tag ORDER BY Tag");
        Walk(p, type, "pivot", "TRANSFORM Sum(V) SELECT K FROM TX GROUP BY K PIVOT P");
    }

    internal static void Walk(P p, int type, string name, string sql, bool pair = false, bool large = false)
    {
        string rs = name + type;
        void Check() => Position(p, rs, pair);
        void Put(string property, int target)
        {
            p.Put(rs, property, A.I4(target));
            Check();
        }

        p.OpenRs(rs, "db", sql, type);
        Check();
        p.Call(rs, "MoveNext");
        Check();
        Put(Abs, 0);
        Put(Pct, 50);
        Put(Pct, 100);
        Put(Abs, 1);
        if (large)
        {
            Put(Abs, 500);
            p.Call(rs, "MoveNext");
            Check();
            Put(Pct, 50);
        }
        p.Call(rs, "MoveLast");
        Check();
        Put(Pct, 25);
        Put(Abs, 0);
        p.Call(rs, "Close").Release(rs);
    }

    private static void Limits(P p, int type)
    {
        foreach ((string name, string sql, int rows) in new[]
        {
            ("base", "SELECT ID, N FROM T ORDER BY ID", 8),
            ("distinct", Distinct, 7),
            ("join", Join + " ORDER BY PA.ID, CH.ID", 4),
        })
        {
            string rs = name + type;
            p.OpenRs(rs, "db", sql, type).Call(rs, "MoveLast");
            Position(p, rs);
            foreach (int ordinal in new[] { -1, rows, rows + 1 })
            {
                p.Put(rs, Abs, A.I4(ordinal)).Errors();
                Position(p, rs);
            }
            foreach (int percent in new[] { -10, 99, 101, 150 })
            {
                p.Put(rs, Pct, A.I4(percent)).Errors();
                Position(p, rs);
            }
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Edges(P p, int type)
    {
        foreach ((string name, string sql) in new[]
        {
            ("plain", "SELECT ID, N FROM T ORDER BY ID"), ("distinct", Distinct),
            ("join", Join + " ORDER BY PA.ID, CH.ID"), ("empty", "SELECT ID, N FROM T WHERE ID < 0"),
        })
        {
            string rs = name + type;
            p.OpenRs(rs, "db", sql, type);
            if (name != "empty")
                p.Call(rs, "MoveFirst").Call(rs, "MovePrevious");
            Edge();
            if (name != "empty")
            {
                p.Call(rs, "MoveLast").Call(rs, "MoveNext");
                Edge();
            }
            p.Call(rs, "Close").Release(rs);

            void Edge()
            {
                p.Get(rs, "BOF").Get(rs, "EOF").Put(rs, Pct, A.I4(50)).Errors()
                    .Get(rs, "BOF").Get(rs, "EOF").Put(rs, Abs, A.I4(0)).Errors();
                Position(p, rs, empty: name == "empty");
            }
        }
    }

    private static void Recovery(P p, int type)
    {
        foreach ((string name, string sql) in new[]
        {
            ("named", "T"), ("plain", "SELECT ID, N FROM T ORDER BY ID"), ("distinct", Distinct),
            ("join", Join + " ORDER BY PA.ID, CH.ID"),
        })
        foreach (bool absolute in new[] { false, true })
        {
            string rs = name + (absolute ? "Abs" : "Pct") + type;
            p.OpenRs(rs, "db", sql, type);
            foreach (bool before in new[] { true, false })
            {
                p.Call(rs, before ? "MoveFirst" : "MoveLast").Call(rs, before ? "MovePrevious" : "MoveNext")
                    .Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF")
                    .Put(rs, absolute ? Abs : Pct, A.I4(absolute ? 0 : 50))
                    .Get(rs, "BOF").Get(rs, "EOF");
                Position(p, rs, pair: name == "join");
            }
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Windows(P p, int type)
    {
        const string arm = "SELECT X FROM Seq WHERE X < 750";
        Walk(p, type, "group", "SELECT X, Count(*) AS C FROM Seq GROUP BY X", large: true);
        Walk(p, type, "all", arm + " UNION ALL " + arm, large: true);
        Walk(p, type, "join", "SELECT Holdings.RandValue, Shareholders.Code FROM Holdings INNER JOIN Shareholders ON Holdings.ShareholderCode = Shareholders.Code",
            pair: true, large: true);
    }

    private static void Precision(P p, int type)
    {
        float[] values = [0.01f, 0.03f, 0.07f, 0.39f, 0.53f, 1.05f, 1.31f, 2.35f, 42949672f, 1e18f];
        RoundTrip(p, type, "named", "Seq", values);
        RoundTrip(p, type, "ordered", "SELECT X FROM Seq ORDER BY X", values);
        RoundTrip(p, type, "group", "SELECT X, Count(*) AS C FROM Seq GROUP BY X", values);
    }

    private static void EarlyJoin(P p, int type)
    {
        const string sql = "SELECT CH.ID FROM PA INNER JOIN CH ON PA.ID = CH.PID ORDER BY CH.ID";
        foreach (string rs in new[] { "opened", "second", "returned" })
        {
            p.OpenRs(rs, "db", sql, type);
            if (rs != "opened")
                p.Call(rs, "MoveNext");
            if (rs == "returned")
                p.Call(rs, "MovePrevious");
            Position(p, rs);
            p.Put(rs, Pct, A.R4(50));
            Position(p, rs);
            p.Put(rs, Abs, A.I4(0));
            Position(p, rs);
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Thirds(P p, int type)
    {
        float[] values = [100f / 3, 200f / 3, 33.334f, 66.667f];
        RoundTrip(p, type, "named", "PA", values);
        RoundTrip(p, type, "ordered", "SELECT ID FROM PA ORDER BY ID", values);
        RoundTrip(p, type, "join", "SELECT CH.ID FROM PA INNER JOIN CH ON PA.ID = CH.PID ORDER BY CH.ID", values);
    }

    private static void RoundTrip(P p, int type, string label, string sql, float[] values)
    {
        string rs = label + type;
        p.OpenRs(rs, "db", sql, type).Call(rs, "MoveLast").Get(rs, "RecordCount");
        foreach (float percent in values)
            p.Put(rs, Pct, A.R4(percent)).Get(rs, Abs).Get(rs, Pct).Get(rs, "Collect", A.I4(0));
        p.Call(rs, "Close").Release(rs);
    }

    private static void Position(P p, string rs, bool pair = false, bool empty = false)
    {
        p.Get(rs, "RecordCount").Get(rs, Abs).Get(rs, Pct).Get(rs, "RecordCount");
        if (!empty)
            p.Get(rs, "Collect", A.I4(0));
        if (pair)
            p.Get(rs, "Collect", A.I4(1));
    }
}
