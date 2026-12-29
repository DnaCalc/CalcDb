namespace CalcDb.Probes.Cards;

/// <summary>R-DAO-1 SQL-META, R-CAT-1 CAT-Q. Wave35's QAfterOnly,
/// plus a SELECT * whose first Fields access follows column changes.</summary>
public sealed class RQ134QueryDefSchema : ICard
{
    public IEnumerable<Probe> Probes()
    {
        yield return new Probe("r-q134-querydef-schema", "wave35-accdb",
            ["R-DAO-1", "DAO-QUERY", "R-SQL-3", "SQL-META", "R-CAT-1", "CAT-Q"],
            "Wave35ComDaoAdoParityTests. Compare QStar initialized before the first snapshot with QAfterOnly read after closing its first snapshot.",
            Wave35) { Fixtures = [("main", "r-cat-1-accdb-queries")] };
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return new Probe("r-q134-querydef-schema", "delayed-" + format,
                ["R-DAO-1", "DAO-QUERY", "R-SQL-3", "SQL-META", "R-CAT-1", "CAT-Q"],
                "Does OpenRecordset snapshot unobserved QueryDef.Fields? Add a column before and after first access, reopen, then Refresh.",
                p => Delayed(p, held: false, parameter: false)) { Fixtures = [("main", $"r-fmt-1-{format}-querydef")] };
            yield return new Probe("r-q134-querydef-schema", "before-" + format,
                ["R-DAO-1", "DAO-QUERY", "R-SQL-3", "SQL-META", "R-CAT-1", "CAT-Q"],
                "Acquire Fields before opening. Delay the first Count until a column has been added.",
                p => Delayed(p, held: false, parameter: false, before: true)) { Fixtures = [("main", $"r-fmt-1-{format}-querydef")] };
            yield return new Probe("r-q134-querydef-schema", "identity-" + format,
                ["R-DAO-1", "DAO-QUERY", "R-SQL-3", "SQL-META", "R-CAT-1", "CAT-Q"],
                "Keep a field across a metadata refresh, append a column and refresh again. Compare live Field and Fields identities.",
                p => Identity(p, drop: false)) { Fixtures = [("main", $"r-fmt-1-{format}-querydef")] };
            yield return new Probe("r-q134-querydef-schema", "drop-" + format,
                ["R-DAO-1", "DAO-QUERY", "R-SQL-3", "SQL-META", "R-CAT-1", "CAT-Q"],
                "Compare held fields after dropping the middle column. Which identity follows the name and which follows the ordinal?",
                p => Identity(p, drop: true)) { Fixtures = [("main", $"r-fmt-1-{format}-querydef")] };
            foreach (bool parameter in new[] { false, true })
                yield return new Probe("r-q134-querydef-schema", (parameter ? "held-param-" : "held-") + format,
                    ["R-DAO-1", "DAO-QUERY", "R-SQL-3", "SQL-META", "R-CAT-1", "CAT-Q"],
                    $"Acquire Fields after closing a snapshot but defer Count until after ALTER. Does the property itself fix the schema? Declared Long parameter: {parameter}.",
                    p => Delayed(p, held: true, parameter)) { Fixtures = [("main", $"r-fmt-1-{format}-querydef")] };
            foreach (string query in new[] { "QSelect", "QParam" })
                yield return new Probe("r-q134-querydef-schema", $"pages-{query.ToLowerInvariant()}-{format}",
                    ["R-DAO-1", "DAO-QUERY", "R-SQL-3", "SQL-META", "R-CAT-1", "CAT-Q"],
                    $"Separate the file effects of binding {query}, opening a dynaset, reading Fields, refreshing and closing a writable database.",
                    p => SavedPages(p, query)) { Fixtures = [("main", $"r-fmt-1-{format}-querydef")] };
        }
    }

    private static void Identity(P p, bool drop)
    {
        Begin(p);
        p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str("SELECT * FROM T;"));
        Snapshot(p, "q", readFields: false);
        p.GetBind("fs", "q", "Fields").Item("held", "fs", A.I4(1)).Get("held", "Name").Get("held", "Type")
            .Call("fs", "Refresh").Item("same", "fs", A.Str("v")).Get("same", "Name").Get("same", "Type");
        Pages(p, "held");
        p.Call("db", "Execute", A.Str("ALTER TABLE T ADD COLUMN X LONG"));
        Pages(p, "added");
        p.GetBind("again", "q", "Fields").Get("again", "Count").Item("prior", "again", A.Str("V"))
            .Call("fs", "Refresh").Get("again", "Count").Item("after", "again", A.I4(1))
            .Get("after", "Name").Get("after", "Type").Get("held", "Name").Get("held", "Type")
            .Item("extra", "fs", A.I4(2)).Get("extra", "Name").Get("extra", "Type");
        if (drop)
        {
            Pages(p, "beforeDrop");
            p.Call("db", "Execute", A.Str("ALTER TABLE T DROP COLUMN V"));
            Pages(p, "dropped");
            p.Call("fs", "Refresh").Get("fs", "Count").Item("last", "fs", A.I4(1))
                .Get("last", "Name").Get("last", "Type")
                .Get("held", "Name").Get("held", "Type").Get("extra", "Name").Get("extra", "Type")
                .Release("last");
        }
        p.Release("extra").Release("after").Release("prior").Release("again").Release("same")
            .Release("held").Release("fs").Call("q", "Close").Release("q");
        End(p);
    }

    private static void SavedPages(P p, string query)
    {
        Begin(p);
        p.GetBind("defs", "db", "QueryDefs").Item("q", "defs", A.Str(query)).Release("defs");
        Pages(p, "bound");
        if (query == "QParam")
        {
            p.GetBind("params", "q", "Parameters").Item("pm", "params", A.Str("pId")).Put("pm", "Value", A.I4(1))
                .Release("pm").Release("params");
            Pages(p, "assigned");
        }
        p.CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenDynaset));
        Pages(p, "dynaset");
        p.Call("rs", "Close").Release("rs");
        Pages(p, "afterClose");
        p.GetBind("fs", "q", "Fields").Get("fs", "Count");
        Pages(p, "fields");
        p.Call("fs", "Refresh").Get("fs", "Count").Release("fs");
        Pages(p, "refreshed");
        p.Call("q", "Close").Release("q");
        Pages(p, "afterQuery");
        End(p);
    }

    private static void Wave35(P p)
    {
        Begin(p);
        p.CallBind("q", "db", "CreateQueryDef", A.Str("QStar"), A.Str("SELECT * FROM T;"));
        Pages(p, "star");
        p.GetBind("before", "q", "Fields").Get("before", "Count");
        Snapshot(p, "q", readFields: false);
        Pages(p, "initial");
        p.Call("db", "Execute", A.Str("ALTER TABLE T ADD COLUMN E TEXT(5)"));
        Pages(p, "added");
        p.GetBind("added", "q", "Fields").Get("added", "Count");
        Snapshot(p, "q");
        Pages(p, "addedOpen");
        p.GetBind("defs", "db", "QueryDefs").Item("rebound", "defs", A.Str("QStar"))
            .GetBind("rebuilt", "rebound", "Fields").Get("rebuilt", "Count");
        p.Call("db", "Execute", A.Str("ALTER TABLE T DROP COLUMN C"));
        Pages(p, "dropped");
        p.GetBind("dropped", "q", "Fields").Get("dropped", "Count").Item("c", "dropped", A.I4(3))
            .Get("c", "Name").Get("c", "Type").Get("c", "DataUpdatable");
        Snapshot(p, "q");
        Pages(p, "droppedOpen");
        p.CallBind("afterOnly", "db", "CreateQueryDef", A.Str("QAfterOnly"), A.Str("SELECT ID FROM T;"));
        Pages(p, "createdAfterOnly");
        Snapshot(p, "afterOnly", readFields: false);
        Pages(p, "closedAfterOnly");
        p.GetBind("after", "afterOnly", "Fields").Get("after", "Count").Item("id", "after", A.I4(0))
            .Get("id", "Name").Get("id", "Type").Get("id", "Size").Get("id", "DataUpdatable")
            .Call("after", "Refresh").Get("after", "Count").Release("id").Release("after")
            .Call("afterOnly", "Close").Release("afterOnly")
            .Release("c").Release("dropped").Release("rebuilt").Release("rebound").Release("defs")
            .Release("added").Release("before").Call("q", "Close").Release("q");
        End(p);
    }

    private static void Delayed(P p, bool held, bool parameter, bool before = false)
    {
        Begin(p);
        string sql = parameter ? "PARAMETERS pId Long; SELECT * FROM T WHERE ID = pId;" : "SELECT * FROM T;";
        p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(sql));
        if (parameter)
            p.GetBind("params", "q", "Parameters").Item("pm", "params", A.Str("pId")).Put("pm", "Value", A.I4(1))
                .Release("pm").Release("params");
        if (before)
            p.GetBind("fs", "q", "Fields");
        Snapshot(p, "q");
        if (held)
            p.GetBind("fs", "q", "Fields");
        Pages(p, "initial");
        p.Call("db", "Execute", A.Str("ALTER TABLE T ADD COLUMN X LONG"));
        Pages(p, "firstAdd");
        if (!held && !before)
            p.GetBind("fs", "q", "Fields");
        Names(p, "fs");
        p.Call("db", "Execute", A.Str("ALTER TABLE T ADD COLUMN Y TEXT(5)"));
        Pages(p, "secondAdd");
        Names(p, "fs");
        Snapshot(p, "q");
        Pages(p, "reopened");
        p.GetBind("again", "q", "Fields");
        Names(p, "again");
        p.Call("fs", "Refresh");
        Names(p, "fs");
        Names(p, "again");
        p.Release("again").Release("fs").Call("q", "Close").Release("q");
        End(p);
    }

    private static void Snapshot(P p, string q, bool readFields = true)
    {
        p.CallBind("rs", q, "OpenRecordset", A.I4(Dao.OpenSnapshot));
        if (readFields)
        {
            p.GetBind("rfs", "rs", "Fields");
            Names(p, "rfs");
            p.Release("rfs");
        }
        p.Call("rs", "Close").Release("rs");
    }

    private static void Names(P p, string fields) =>
        p.Each(fields, "f", 10, b => b.Get("f", "Name").Get("f", "Type"));

    private static void Begin(P p)
    {
        p.Files("before").Create().Modules("after-create");
        Pages(p, "input");
        p.OpenDb(readOnly: false);
        Pages(p, "opened");
    }

    private static void End(P p)
    {
        p.Call("db", "Close").Release("db").Release("eng");
        Pages(p, "closed");
        p.Files("after", true).Modules("end");
    }

    private static void Pages(P p, string label) =>
        p.FilePages(label).NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, 1048576, keep: true).NativeClose("pages");
}
