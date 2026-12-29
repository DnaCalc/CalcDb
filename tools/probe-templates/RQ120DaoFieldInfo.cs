namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-PROV, R-DAO-1 DAO-PROP. Inspect SELECT fields before
/// reading any rows. Vary the database open mode on private copies without editing them.</summary>
public sealed class RQ120DaoFieldInfo : ICard
{
    private const string Card = "r-q120-dao-field-info";
    private const string TextUnion = "SELECT S FROM T UNION SELECT V FROM PA";
    private const string DerivedUnion = "SELECT ID FROM (SELECT ID FROM T UNION ALL SELECT ID FROM PA) AS U";
    private const string Auto = "SELECT K, TLong FROM Typed";
    private const string Currency = "SELECT Sum(TCur) AS Total, Avg(TCur) AS MeanCur, Min(TCur) AS LowCur, Max(TCur) AS HighCur FROM Typed";
    private const string Scalar = "SELECT ID, ID + N AS SumTwo, N + 1 AS NextN, S & 'x' AS JoinedText FROM T";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string source = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string typed = format == "accdb" ? "r-dao-1b-rich" : "r-dao-1b-rich-mdb";
            yield return Read("base-" + format, typed,
                "AutoNumber, DAO Required Long, SQL NOT NULL Text and nullable columns on different cursor and database open modes.", Base);
            yield return Read("derived-" + format, source,
                "Compare direct fields with derived pass-through, expression, grouped and union sources on writable and read-only opens.", Derived);
            yield return Read("union-" + format, typed,
                "Vary UNION and UNION ALL over identical projections of fixed-size, variable-size and AutoNumber fields.", Union);
            yield return Read("aggregate-" + format, typed,
                "Compare aggregate projections of Currency, Boolean, Byte and Single with conversion functions and expression group keys.", Aggregate);
            yield return Read("expression-" + format, source,
                "Compare one- and two-field expressions, all-Null IIf and literal Null with a binary literal.", Expression);
            yield return Read("querydef-" + format, source,
                "Inspect temporary QueryDef fields before opening a recordset. Compare expressions, DISTINCT, grouped and union sources.", QueryDefs);
            yield return Read("sources-" + format, source,
                "Vary repeated fields, two fields from one table, two sources, a table alias and a grouped expression.", Sources);
            yield return Read("conditional-" + format, typed,
                "Compare IIf over fixed, GUID and long binary columns with literal Null on the other arm.", Conditional);
            yield return Read("derived-keys-" + format, typed,
                "Trace AutoNumber and Required through a derived table, a derived DISTINCT and a derived aggregate.", DerivedKeys);
        }
        yield return Read("required-accdb", "r-def-cursor-dao-main",
            "Observe Required on R.Rq, a NOT NULL Text column, projected directly, with an alias, in a group and on the nullable side of an outer join.", Required);
    }

    private static Probe Read(string name, string fixture, string description, Action<P> read) =>
        new(Card, name, ["R-CURSOR-1", "CUR-PROV", "R-DAO-1", "DAO-PROP", "DAO-META"], description, p =>
        {
            p.Files("before").Create().Modules("after-create");
            read(p);
            p.Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Base(P p)
    {
        foreach (bool readOnly in new[] { false, true })
        {
            p.OpenDb(readOnly: readOnly);
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
            {
                Select(p, "auto", type, Auto, 2);
                Select(p, "required", type, "SELECT [Name], Qty FROM Parent", 2);
            }
            if (!readOnly)
            {
                Select(p, "alias", Dao.OpenDynaset, "SELECT K AS AutoK, TLong AS RequiredL FROM Typed", 2);
                Select(p, "distinct", Dao.OpenDynaset, "SELECT DISTINCT K, TLong FROM Typed", 2);
                Select(p, "grouped", Dao.OpenDynaset, "SELECT K, TLong FROM Typed GROUP BY K, TLong", 2);
                Select(p, "option", Dao.OpenDynaset, Auto, 2, A.I4(Dao.ReadOnly));
            }
            p.Call("db", "Close").Release("db");
        }
    }

    private static void Required(P p)
    {
        p.OpenDb(readOnly: false);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Select(p, "base", type, "SELECT Rq, Vv FROM R", 2);
            Select(p, "alias", type, "SELECT Rq AS AliasRq, Rq & 'x' AS Suffix FROM R", 2);
            Select(p, "grouped", type, "SELECT Rq, Count(*) AS C FROM R GROUP BY Rq", 2);
            Select(p, "nullable", type, "SELECT T.ID, R.Rq FROM T LEFT JOIN R ON T.ID = R.ID", 2);
        }
        p.Call("db", "Close").Release("db");
    }

    private static void Derived(P p)
    {
        foreach (bool readOnly in new[] { false, true })
        {
            p.OpenDb(readOnly: readOnly);
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            {
                Select(p, "union", type, TextUnion, 1);
                Select(p, "pass", type, "SELECT ID, S FROM (SELECT ID, S FROM T) AS Q", 2);
                Select(p, "nested", type, DerivedUnion, 1);
                if (!readOnly)
                {
                    Select(p, "text", type, "SELECT S FROM (SELECT S FROM T UNION SELECT V FROM PA) AS U", 1);
                    Select(p, "expr", type, "SELECT ID, X FROM (SELECT ID, N + 1 AS X FROM T) AS Q", 2);
                    Select(p, "grouped", type, "SELECT N, C FROM (SELECT N, Count(*) AS C FROM T GROUP BY N) AS Q", 2);
                    Select(p, "distinct", type, "SELECT N FROM (SELECT DISTINCT N FROM T) AS Q", 1);
                }
            }
            p.Call("db", "Close").Release("db");
        }
    }

    private static void Union(P p)
    {
        const string arm = "SELECT K, TBool, TByte, TInt, TLong, TCur, TSingle, TDouble, TDate, TText FROM Typed";
        p.OpenDb(readOnly: false);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Select(p, "all", type, arm + " UNION ALL " + arm, 10);
            Select(p, "distinct", type, arm + " UNION " + arm, 10);
        }
        p.Call("db", "Close").Release("db");
    }

    private static void Aggregate(P p)
    {
        p.OpenDb(readOnly: false);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Select(p, "currency", type, Currency, 4);
            Select(p, "minimum", type, "SELECT Min(TBool) AS B, Min(TByte) AS Y, Min(TSingle) AS X FROM Typed", 3);
            Select(p, "convert", type, "SELECT CBool(TLong) AS B, CByte(TByte) AS Y, CSng(TInt) AS X, CCur(TInt) AS M FROM Typed", 4);
            Select(p, "key", type, "SELECT TLong + 1 AS X, Sum(TCur) AS Total FROM Typed GROUP BY TLong + 1", 2);
        }
        p.Call("db", "Close").Release("db");
    }

    private static void Expression(P p)
    {
        p.OpenDb(readOnly: false);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Select(p, "scalar", type, Scalar, 4);
            Select(p, "empty", type, "SELECT Null AS A, IIf(True, Null, Null) AS B FROM T WHERE ID = 1", 2);
            Select(p, "bytes", type, "SELECT 0xFF AS B FROM T", 1);
        }
        p.Call("db", "Close").Release("db");
    }

    private static void QueryDefs(P p)
    {
        p.OpenDb(readOnly: false);
        foreach ((string name, string sql, int width) in new[]
        {
            ("scalar", Scalar, 4),
            ("distinct", "SELECT DISTINCT N, S FROM T", 2),
            ("grouped", "SELECT N, Count(*) AS C, Sum(ID) AS Total, Min(S) AS FirstText FROM T GROUP BY N", 4),
            ("union", TextUnion, 1),
            ("nested", DerivedUnion, 1),
        })
        {
            p.CallBind(name, "db", "CreateQueryDef", A.Str(""), A.Str(sql));
            Fields(p, name, width);
            p.Call(name, "Close").Release(name);
        }
        p.Call("db", "Close").Release("db");
    }

    private static void Sources(P p)
    {
        p.OpenDb(readOnly: false);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Select(p, "sum", type, "SELECT ID, ID + N AS SumTwo FROM T", 2);
            Select(p, "alias", type, "SELECT A.ID + A.ID AS Twice, A.ID + A.N AS BothCols, A.S & A.Cd AS BothText FROM T AS A", 3);
            Select(p, "join", type, "SELECT PA.ID + CH.ID AS BothIds, PA.V & CH.W AS BothText, CH.ID + CH.PID AS ChildCols FROM PA INNER JOIN CH ON PA.ID = CH.PID", 3);
            Select(p, "distinct", type, "SELECT DISTINCT ID + N AS SumTwo FROM T", 1);
            Select(p, "grouped", type, "SELECT N + 1 AS KeyX, Count(*) AS C FROM T GROUP BY N + 1", 2);
        }
        Select(p, "nullIif", Dao.OpenSnapshot, "SELECT ID, N + 1 AS A1, CInt(1) AS A5, IIf(True, Null, Null) AS Unrec FROM T WHERE ID = 1", 4);
        p.Call("db", "Close").Release("db");
    }

    private static void Conditional(P p)
    {
        p.OpenDb();
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Select(p, "conditional", type, "SELECT IIf(K = 1, TBool, Null) AS B, IIf(K = 1, TByte, Null) AS Y, " +
                "IIf(K = 1, TSingle, Null) AS X, IIf(K = 1, TCur, Null) AS C FROM Typed", 4);
            Select(p, "binary", type, "SELECT K, IIf(K = 1, TGuid, Null) AS G, IIf(K = 1, TOle, Null) AS Bin FROM Typed", 3);
        }
        p.Call("db", "Close").Release("db");
    }

    private static void DerivedKeys(P p)
    {
        p.OpenDb(readOnly: false);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            Select(p, "pass", type, "SELECT K, TLong FROM (SELECT K, TLong FROM Typed) AS Q", 2);
            Select(p, "distinct", type, "SELECT K, TLong FROM (SELECT DISTINCT K, TLong FROM Typed) AS Q", 2);
            Select(p, "grouped", type, "SELECT K, TLong, C FROM (SELECT K, TLong, Count(*) AS C FROM Typed GROUP BY K, TLong) AS Q", 3);
            Select(p, "passText", type, "SELECT AliasN FROM (SELECT [Name] AS AliasN FROM Parent) AS Q", 1);
        }
        p.Call("db", "Close").Release("db");
    }

    private static void Select(P p, string name, int type, string sql, int width, params Arg[] options)
    {
        string rs = name + type;
        p.OpenRs(rs, "db", sql, type, options);
        Fields(p, rs, width);
        p.Call(rs, "Close").Release(rs);
    }

    private static void Fields(P p, string owner, int width)
    {
        p.GetBind("fields", owner, "Fields").Get("fields", "Count");
        for (int i = 0; i < width; i++)
        {
            p.Item("field", "fields", A.I4(i)).Get("field", "Name").Get("field", "Type").Get("field", "Size")
                .Get("field", "Attributes").Get("field", "DataUpdatable").Get("field", "Required")
                .Get("field", "SourceTable").Get("field", "SourceField").Release("field");
        }
        p.Release("fields");
    }
}
