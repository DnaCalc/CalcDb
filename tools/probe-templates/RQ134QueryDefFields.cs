namespace CalcDb.Probes.Cards;

/// <summary>R-DAO-1 SQL-META. Compare QueryDef.Fields first materialized
/// before OpenRecordset, while open and after Close. Reuse Q120 projection
/// shapes without inheriting its pre-open access.</summary>
public sealed class RQ134QueryDefFields : ICard
{
    private enum Timing { Before, During, After }

    public IEnumerable<Probe> Probes()
    {
        yield return Read("wiring-accdb", "r-dao-1-err-1-accdb-base", true,
            "DaoWiringTests. Observe held QParam.Fields before and during a snapshot after a failed open, a conversion failure and a numeric string assignment.",
            Wiring);
        foreach (string format in new[] { "accdb", "mdb" })
        foreach (bool readOnly in new[] { true, false })
        {
            string suffix = (readOnly ? "-read-" : "-write-") + format;
            string fixture = $"r-fmt-1-{format}-querydef";
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            foreach (bool saved in new[] { false, true })
            {
                string route = saved ? "saved" : "temp";
                yield return Read(route + suffix, fixture, readOnly,
                    $"Compare first access to Fields on a {route} select. Hold Fields and Item across Close, a second open and Refresh.",
                    p => Lifetime(p, saved, parameter: false));
                yield return Read(route + "-param" + suffix, fixture, readOnly,
                    $"Repeat the {route} Fields lifetime with a declared Long parameter and SELECT *.",
                    p => Lifetime(p, saved, parameter: true));
            }
            yield return Read("projection" + suffix, cursor, readOnly,
                "First access during a snapshot. Compare aliased base, expression, DISTINCT, grouped, join, UNION and nested QueryDef fields.",
                Projection);
            yield return Read("pivot" + suffix, "r-q118-r109-matrix-" + format, readOnly,
                "Compare inferred and fixed crosstab headings while open and after Close, with and without a parameter.", Pivot);
            yield return Read("early" + suffix, "r-q118-r109-matrix-" + format, readOnly,
                "Compare fixed and inferred QueryDef columns before setting a parameter, after setting it, during a snapshot and after Refresh.", Early);
            yield return Read("lookup" + suffix, fixture, readOnly,
                "Access by case-insensitive name before Count, enumerate, check an absent name and the first out-of-range ordinal.", Lookup);
        }
    }

    private static Probe Read(string name, string fixture, bool readOnly, string description, Action<P> run) =>
        new("r-q134-querydef-fields", name, ["R-DAO-1", "DAO-QUERY", "DAO-META", "R-SQL-3", "SQL-META", "R-CURSOR-1", "CUR-PROV"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb(readOnly: readOnly);
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Wiring(P p)
    {
        p.GetBind("defs", "db", "QueryDefs").Item("q", "defs", A.Str("QParam"))
            .GetBind("ps", "q", "Parameters").Get("ps", "Count").Item("pm", "ps", A.I4(0))
            .Get("pm", "Name").Get("pm", "Type").Get("pm", "Direction").Get("pm", "Value")
            .Call("q", "OpenRecordset", A.I4(4))
            .Put("pm", "Value", A.Empty).Get("pm", "Value")
            .Put("pm", "Value", A.Null).Get("pm", "Value")
            .Put("pm", "Value", A.Str("abc")).Get("pm", "Value")
            .Put("pm", "Value", A.Str("2")).Get("pm", "Value")
            .Item("same", "ps", A.Str("pId"))
            .GetBind("fs", "q", "Fields").Get("fs", "Count")
            .CallBind("rs", "q", "OpenRecordset", A.I4(4))
            .GetBind("rfs", "rs", "Fields").Item("id", "rfs", A.I4(0)).Get("id", "Value")
            .Item("v", "rfs", A.I4(1)).Get("v", "Value").Get("fs", "Count")
            .Release("id").Release("v").Release("rfs").Call("rs", "Close").Release("rs")
            .Release("fs").Release("same").Release("pm").Release("ps").Call("q", "Close")
            .Release("q").Release("defs");
    }

    private static void Lifetime(P p, bool saved, bool parameter)
    {
        const string plain = "SELECT ID, V FROM T ORDER BY ID;";
        const string param = "PARAMETERS pId Long; SELECT * FROM T WHERE ID = pId;";
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        foreach (Timing when in Enum.GetValues<Timing>())
        {
            if (saved)
                p.GetBind("defs", "db", "QueryDefs").Item("q", "defs", A.Str(parameter ? "QParam" : "QSelect")).Release("defs");
            else
                p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(parameter ? param : plain));

            if (when == Timing.Before)
                Hold();
            if (parameter)
                Bind(p);
            p.CallBind("rs", "q", "OpenRecordset", A.I4(type));
            if (when == Timing.During)
                Hold();
            if (when == Timing.Before)
                Held();
            p.Call("rs", "Close").Release("rs");
            if (when == Timing.After)
                Hold();
            else
                Held();
            p.CallBind("rs", "q", "OpenRecordset", A.I4(type));
            Held();
            p.Call("rs", "Close").Release("rs")
                .Call("fs", "Refresh");
            Held();
            p.GetBind("again", "q", "Fields").Get("again", "Count")
                .Item("fresh", "again", A.Str("v")).Get("fresh", "Name").Get("fresh", "Type").Release("fresh")
                .Release("again").Release("held").Release("fs").Call("q", "Close").Release("q");
        }

        void Hold()
        {
            p.GetBind("fs", "q", "Fields").Get("fs", "Count")
                .Item("id", "fs", A.I4(0)).Get("id", "Name").Get("id", "Type").Release("id")
                .Item("held", "fs", A.I4(1));
            Metadata(p, "held");
        }

        void Held() => p.Get("fs", "Count").Get("held", "Name").Get("held", "Type").Get("held", "DataUpdatable");
    }

    private static void Metadata(P p, string f) =>
        p.Get(f, "Name").Get(f, "Type").Get(f, "Size").Get(f, "Attributes").Get(f, "DataUpdatable")
            .Get(f, "Required").Get(f, "SourceTable").Get(f, "SourceField");

    private static void Bind(P p) =>
        p.GetBind("params", "q", "Parameters").Item("pm", "params", A.Str("pId")).Put("pm", "Value", A.I4(1))
            .Release("pm").Release("params");

    private static void Projection(P p)
    {
        foreach (string sql in new[]
        {
            "SELECT ID FROM T;",
            "SELECT ID AS Key1, ID + N AS SumTwo, N + 1 AS NextN, S & 'x' AS JoinedText FROM T",
            "SELECT DISTINCT N, S FROM T",
            "SELECT N, Count(*) AS C, Sum(ID) AS Total, Min(S) AS FirstText FROM T GROUP BY N",
            "SELECT PA.ID, CH.W FROM PA LEFT JOIN CH ON PA.ID = CH.PID",
            "SELECT S FROM T UNION SELECT V FROM PA",
            "SELECT ID FROM (SELECT ID FROM T UNION ALL SELECT ID FROM PA) AS U",
        })
        {
            p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(sql))
                .CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
                .GetBind("fs", "q", "Fields").Each("fs", "f", 10, b => Metadata(b, "f"))
                .Call("rs", "Close").Release("rs").Call("fs", "Refresh")
                .Each("fs", "f", 10, b => b.Get("f", "Name").Get("f", "Type"))
                .Release("fs").Call("q", "Close").Release("q");
        }
    }

    private static void Early(P p)
    {
        foreach (bool headings in new[] { false, true })
        {
            string sql = "PARAMETERS pId Long; TRANSFORM Sum(V) SELECT K FROM TX WHERE ID >= pId GROUP BY K PIVOT P"
                + (headings ? " IN ('p1','p2')" : "");
            p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(sql))
                .GetBind("fs", "q", "Fields").Get("fs", "Count");
            Bind(p);
            p.Get("fs", "Count").CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
                .Get("fs", "Count").GetBind("again", "q", "Fields").Get("again", "Count")
                .Call("rs", "Close").Release("rs").Call("fs", "Refresh").Errors()
                .Get("again", "Count").Release("again").Release("fs").Call("q", "Close").Release("q");
        }
    }

    private static void Pivot(P p)
    {
        foreach (bool parameter in new[] { false, true })
        foreach (bool headings in new[] { false, true })
        {
            string sql = (parameter ? "PARAMETERS pId Long; " : "") + "TRANSFORM Sum(V) SELECT K FROM TX "
                + (parameter ? "WHERE ID >= pId " : "") + "GROUP BY K PIVOT P" + (headings ? " IN ('p1','p2')" : "");
            p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(sql));
            if (parameter)
                Bind(p);
            p.CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
                .GetBind("rfs", "rs", "Fields").Each("rfs", "f", 10, Names).Release("rfs")
                .GetBind("fs", "q", "Fields").Each("fs", "f", 10, Names)
                .Call("rs", "Close").Release("rs").Get("fs", "Count")
                .Call("fs", "Refresh").Each("fs", "f", 10, Names)
                .Release("fs").Call("q", "Close").Release("q");
        }

        static void Names(P b) => b.Get("f", "Name").Get("f", "Type");
    }

    private static void Lookup(P p)
    {
        p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str("SELECT ID, V AS Title FROM T"))
            .CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
            .Call("rs", "Close").Release("rs").GetBind("fs", "q", "Fields")
            .Item("alias", "fs", A.Str("title")).Get("alias", "Name").Get("alias", "Type").Release("alias")
            .Enumerate("fs", "f", 5, b => b.Get("f", "Name").Get("f", "Type"))
            .Get("fs", "Item", A.Str("absent")).Errors().Get("fs", "Item", A.I4(2)).Errors()
            .Get("fs", "Count").Release("fs").Call("q", "Close").Release("q");
    }
}
