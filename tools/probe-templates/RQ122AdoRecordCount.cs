namespace CalcDb.Probes.Cards;

/// <summary>R-ADO-1 ADO-CURSOR. Keep requested and negotiated cursor profiles
/// separate. Read RecordCount before movement, on the next row or at EOF, and
/// on selected scrollable cursors after MoveLast and MoveFirst.</summary>
public sealed partial class RQ122AdoRecordCount : ICard
{
    private const string Nm = "r-q2-expr-sql-main";
    private const string Items = "r-oledb-odbc-v2-mdb";
    private const string SelfJoin = "SELECT a.n AS an, b.n AS bn FROM Nm AS a INNER JOIN Nm AS b ON a.n = b.n WHERE a.n < 3 ORDER BY a.n";
    private const string Pair = "SELECT n FROM Nm WHERE n = 1 UNION SELECT n FROM Nm WHERE n = 2";
    private const string Nested = "SELECT d.n FROM (SELECT n FROM Nm WHERE n < 3) AS d ORDER BY d.n";
    private const string Computed = "SELECT n + 1 AS p FROM Nm ORDER BY n";

    private readonly record struct Cursor(string Name, int Location, int Type, int Lock = 1);
    private static readonly Cursor Forward = new("forward", 2, 0);
    private static readonly Cursor Keyset = new("keyset", 2, 1);
    private static readonly Cursor Static = new("static", 2, 3);
    private static readonly Cursor Client = new("client", 3, 3);
    private static readonly Cursor ClientEdit = new("optimistic", 3, 3, 3);
    private static readonly Cursor DynamicEdit = new("dynamic", 2, 2, 3);
    private static readonly Cursor[] Profiles = [Forward, Keyset, Static, Client];

    public IEnumerable<Probe> Probes()
    {
        foreach (Probe extra in Discriminators())
            yield return extra;

        foreach (string format in new[] { "accdb", "mdb" })
        {
            string fixture = "r-q118-r109-matrix-" + format;
            foreach (Cursor profile in Profiles)
            {
                yield return Read(profile.Name + "-" + format, fixture, false,
                    "Default connection mode. Compare DISTINCT, TOP, grouping, joins, derived tables, UNION and TRANSFORM on the same small inputs.",
                    p => Shapes(p, profile));
            }
            yield return Read("readonly-" + format, fixture, true,
                "Repeat plain, grouped, DISTINCT, joined, TOP, aggregate and UNION controls with Mode=Read on four cursor requests.", ReadOnly);
            yield return Read("execute-" + format, fixture, true,
                "Compare Connection.Execute on server and client cursors. Change CursorLocation on the open connection.", Execute);
            string trc = "r-q122-ado-fixtures-trc-" + format;
            yield return Read("trc-" + format, trc, false,
                "Wave 201. Compare adCmdTable on client static with server static GROUP BY and server keyset on the same five rows.", Trc);
            yield return Read("trc-readonly-" + format, trc, true,
                "Wave 201. Repeat the server keyset request with Mode=Read.", p => Open(p, Keyset, "Plain", "SELECT ID, V FROM TRc ORDER BY ID"));
        }

        // AdoSelectRecordCountTests uses one read-only and one default-mode connection to Nm.
        yield return Read("nm-static-accdb", Nm, true,
            "Mode=Read, server static. Discriminate grouped modifiers, DISTINCTROW, TOP PERCENT and expressions over aggregates.", NmStatic);
        yield return Read("nm-cursors-accdb", Nm, false,
            "Compare server forward-only and keyset with client static on the same grouped, DISTINCT, TOP and aggregate SQL.", NmCursors);
        yield return Read("nm-routes-accdb", Nm, false,
            "Compare adCmdTable with text. Include optimistic keyset, dynamic and client requests, @@IDENTITY and a computed column.", NmRoutes);
        yield return Read("nm-execute-accdb", Nm, true,
            "Contrast Connection.Execute on the client with Recordset.Open for text and adCmdTable on the server.", NmExecute);
        yield return Read("implicit-accdb", "r-cursor-1-nav", false,
            "Wave 157 SQL and omitted Options on client static. Here D has six ID values and an unprojected K.", Implicit);
        yield return Read("decimal-accdb", "r-q122-ado-fixtures-decimal", false,
            "Wave 157. Repeat the implicit source requests over the two test rows in D with Decimal columns.", Implicit);
        yield return Read("saved-accdb", "r-ado-1b-main", false,
            "Vary Recordset.Open cursor over the same named query, then compare Execute and Recordset.Open(Command).", Saved);
        yield return Read("saved-command-accdb", "r-ado-1b-main", true,
            "Open a command for QAll on a read-only connection, using the server keyset request.", p => Command(p, "QAll", 4, Keyset));
        yield return Read("items-mdb", Items, true,
            "Mode=Read. Compare the same Items IDs on server and client cursors and on Execute. Include client Binary projection.", ItemsRead);
        yield return Read("items-default-mdb", Items, false,
            "Compare server keyset TableDirect on the binary and nonbinary tables and server static grouping.", ItemsDefault);
        yield return Read("ole-mdb", "r-ado-1b-mdb", true,
            "Project the OLE column on a server static cursor without retrieving its value.", p => Open(p, Static, "ole", "SELECT ID, B FROM T ORDER BY ID"));
        yield return Read("ole-execute-accdb", "r-oledb-odbc-v2-accdb", true,
            "Project the OLE column through client Connection.Execute without reading it.", p =>
            {
                p.Put("cn", "CursorLocation", A.I4(3));
                Run(p, "ole", "SELECT ID, B FROM Items ORDER BY ID");
            });
        yield return Read("ole-command-accdb", "r-str-ado-act-ado4-accdb", true,
            "Project the OLE column through client Recordset.Open(Command) without reading it.",
            p => Command(p, "SELECT ID, B FROM K ORDER BY ID", 1, Client));
    }

    private static Probe Read(string name, string fixture, bool readOnly, string description, Action<P> run) =>
        new("r-q122-ado-recordcount", name, ["R-ADO-1", "ADO-CURSOR", "ADO-CONN", "R-CURSOR-1", "CUR-POP"], description, p =>
        {
            p.Files("before").Create("ADODB.Connection", "cn").Modules("after-create")
                .Put("cn", "Provider", A.Str("Microsoft.ACE.OLEDB.12.0"))
                .GetBind("props", "cn", "Properties").Item("ds", "props", A.Str("Data Source"))
                .Put("ds", "Value", A.In()).Release("ds").Release("props");
            if (readOnly)
                p.Put("cn", "Mode", A.I4(1));
            p.Call("cn", "Open").Get("cn", "State").Get("cn", "Mode");
            run(p);
            p.Call("cn", "Close").Release("cn").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Shapes(P p, Cursor profile)
    {
        const string grouped = "SELECT Tag, Count(*) AS C FROM T GROUP BY Tag";
        const string distinct = "SELECT DISTINCT Tag FROM T";
        const string inner = "SELECT T.ID, T2.W FROM T INNER JOIN T2 ON T.ID = T2.FK";
        const string arm = "SELECT ID FROM T";
        bool scroll = profile.Type is 1 or 3;
        Open(p, profile, "Plain", "SELECT ID, V FROM T ORDER BY ID");
        Open(p, profile, "Empty", "SELECT ID FROM T WHERE ID < 0", empty: true);
        Open(p, profile, "Computed", "SELECT ID + 1 AS X FROM T ORDER BY ID");
        Open(p, profile, "Grouped", grouped, scroll: scroll);
        Open(p, profile, "GroupOrder", grouped + " ORDER BY Tag");
        Open(p, profile, "Having", grouped + " HAVING Count(*) > 1");
        Open(p, profile, "GroupTop", "SELECT TOP 2 Tag, Count(*) AS C FROM T GROUP BY Tag ORDER BY Tag");
        Open(p, profile, "Distinct", distinct);
        Open(p, profile, "DistinctOrder", distinct + " ORDER BY Tag DESC", scroll: scroll);
        Open(p, profile, "DistinctTop", "SELECT DISTINCT TOP 2 Tag FROM T ORDER BY Tag");
        Open(p, profile, "DistinctRow", "SELECT DISTINCTROW Tag FROM T ORDER BY Tag");
        Open(p, profile, "Top", "SELECT TOP 2 ID FROM T");
        Open(p, profile, "TopOrder", "SELECT TOP 2 ID FROM T ORDER BY ID DESC");
        Open(p, profile, "Percent", "SELECT TOP 50 PERCENT ID FROM T ORDER BY ID DESC");
        Open(p, profile, "Aggregate", "SELECT Count(*) AS C FROM T");
        Open(p, profile, "SumEmpty", "SELECT Sum(V) AS Total FROM T WHERE ID < 0");
        Open(p, profile, "Inner", inner);
        Open(p, profile, "Left", "SELECT T.ID, T2.W FROM T LEFT JOIN T2 ON T.ID = T2.FK ORDER BY T.ID");
        Open(p, profile, "NoMatch", inner + " WHERE T.ID < 0", empty: true);
        Open(p, profile, "Derived", "SELECT d.ID FROM (SELECT ID FROM T WHERE ID < 3) AS d ORDER BY d.ID");
        Open(p, profile, "Union", arm + " UNION " + arm, scroll: scroll);
        Open(p, profile, "UnionAll", arm + " UNION ALL " + arm + " ORDER BY ID");
        Open(p, profile, "Pivot", "TRANSFORM Sum(V) SELECT K FROM TX GROUP BY K PIVOT P");
    }

    private static void ReadOnly(P p)
    {
        foreach (Cursor profile in Profiles)
        {
            Open(p, profile, "Plain", "SELECT ID, V FROM T ORDER BY ID");
            Open(p, profile, "Group", "SELECT Tag, Count(*) AS C FROM T GROUP BY Tag");
            Open(p, profile, "Distinct", "SELECT DISTINCT Tag FROM T ORDER BY Tag DESC");
            Open(p, profile, "Top", "SELECT TOP 2 ID FROM T");
            Open(p, profile, "Aggregate", "SELECT Count(*) AS C FROM T");
            Open(p, profile, "Inner", "SELECT T.ID, T2.W FROM T INNER JOIN T2 ON T.ID = T2.FK");
            Open(p, profile, "Union", "SELECT ID FROM T UNION SELECT ID FROM T");
        }
    }

    private static void Execute(P p)
    {
        foreach (string prefix in new[] { "server", "client" })
        {
            if (prefix == "client")
                p.Put("cn", "CursorLocation", A.I4(3));
            Run(p, prefix + "Plain", "SELECT ID, V FROM T ORDER BY ID");
            Run(p, prefix + "Group", "SELECT Tag, Count(*) AS C FROM T GROUP BY Tag");
            Run(p, prefix + "Distinct", "SELECT DISTINCT Tag FROM T ORDER BY Tag DESC");
            Run(p, prefix + "Top", "SELECT TOP 2 ID FROM T");
            Run(p, prefix + "Count", "SELECT Count(*) AS C FROM T");
        }
    }

    private static void NmStatic(P p)
    {
        const string group = "SELECT n, Count(*) AS c FROM Nm GROUP BY n";
        Open(p, Static, "Join", SelfJoin);
        Open(p, Static, "Union", Pair);
        Open(p, Static, "Nested", Nested);
        Open(p, Static, "Aggregate", "SELECT Count(*) AS c FROM Nm");
        Open(p, Static, "Plus", "SELECT Count(*) + 1 AS c FROM Nm");
        Open(p, Static, "Having", group + " HAVING Count(*) > 0");
        Open(p, Static, "Order", group + " ORDER BY n");
        Open(p, Static, "GroupTop", "SELECT TOP 3 n, Count(*) AS c FROM Nm GROUP BY n");
        Open(p, Static, "Distinct", "SELECT DISTINCT n FROM Nm ORDER BY n");
        Open(p, Static, "DistinctTop", "SELECT DISTINCT TOP 3 n FROM Nm");
        Open(p, Static, "Row", "SELECT DISTINCTROW n FROM Nm WHERE n < 5 ORDER BY n");
        Open(p, Static, "Percent", "SELECT TOP 5 PERCENT n FROM Nm ORDER BY n DESC");
        Open(p, Static, "Top", "SELECT TOP 5 n FROM Nm");
    }

    private static void NmCursors(P p)
    {
        foreach (Cursor profile in new[] { Forward, Keyset, Client })
        {
            Open(p, profile, "Grouped", "SELECT n, Count(*) AS c FROM Nm GROUP BY n");
            Open(p, profile, "Distinct", "SELECT DISTINCT n Mod 7 AS k FROM Nm", scroll: profile.Type != 0);
            Open(p, profile, "Top", "SELECT TOP 10 n FROM Nm ORDER BY n DESC");
            Open(p, profile, "Aggregate", "SELECT Count(*) AS c FROM Nm");
        }
        Open(p, Keyset, "Computed", Computed);
        Open(p, Client, "Join", SelfJoin);
        Open(p, ClientEdit, "Join", SelfJoin);
        Open(p, Client, "Union", Pair);
        Open(p, Client, "Nested", Nested);
    }

    private static void NmRoutes(P p)
    {
        Open(p, Forward, "Identity", "SELECT @@IDENTITY");
        Open(p, Keyset, "Identity", "SELECT @@IDENTITY");
        Open(p, DynamicEdit, "Computed", Computed);
        foreach (Cursor profile in new[] { Forward, Keyset, new Cursor("keyEdit", 2, 1, 3), DynamicEdit, Client })
            Open(p, profile, "Table", "Nm", 2);
    }

    private static void NmExecute(P p)
    {
        Open(p, Static, "Identity", "SELECT @@IDENTITY");
        Open(p, Static, "Table", "Nm", 2);
        p.Put("cn", "CursorLocation", A.I4(3));
        Run(p, "client", "SELECT n FROM Nm ORDER BY n");
    }

    private static void Implicit(P p)
    {
        Open(p, Client, "Plain", "SELECT ID FROM D", null);
        Open(p, Client, "Constant", "SELECT 1 AS X", null);
        Open(p, Client, "Count", "SELECT COUNT(*) AS C FROM D", null);
        Open(p, Client, "Group", "SELECT ID FROM D GROUP BY ID", null);
        Open(p, Client, "Order", "SELECT ID FROM D GROUP BY ID ORDER BY ID", null);
        Open(p, Client, "Nested", "SELECT ID FROM (SELECT ID FROM D) AS Sub ORDER BY ID", null);
    }

    private static void Trc(P p)
    {
        Open(p, Client, "Table", "TRc", 2);
        Open(p, Static, "Group", "SELECT ID, Count(*) AS C FROM TRc GROUP BY ID");
        Open(p, Keyset, "Plain", "SELECT ID, V FROM TRc ORDER BY ID");
    }

    private static void Saved(P p)
    {
        foreach (Cursor profile in Profiles)
            Open(p, profile, "Query", "QAll", 4);
        Run(p, "executeQuery", "QAll", 4);
        Command(p, "SELECT ID FROM T ORDER BY ID", 1, Keyset);
    }

    private static void ItemsRead(P p)
    {
        const string ids = "SELECT ID FROM Items ORDER BY ID";
        foreach (Cursor profile in Profiles)
            Open(p, profile, "Ids", ids);
        Run(p, "server", ids);
        Open(p, Client, "Binary", "SELECT ID, Bin FROM Items ORDER BY ID");
    }

    private static void ItemsDefault(P p)
    {
        Open(p, Keyset, "Control", "Child", 512);
        Open(p, Keyset, "Binary", "Items", 512);
        Open(p, Static, "Group", "SELECT ID, Count(*) AS c FROM Items GROUP BY ID");
    }

    private static void Command(P p, string source, int commandType, Cursor profile, string rs = "cmdRs", bool binary = false)
    {
        StartCommand(p, source, commandType);
        p.Create("ADODB.Recordset", rs);
        if (profile.Location == 3)
            p.Put(rs, "CursorLocation", A.I4(profile.Location));
        p.Call(rs, "Open", A.Obj("cmd"), A.Missing, A.I4(profile.Type), A.I4(profile.Lock));
        Observe(p, rs, binary: binary);
        p.Release("cmd");
    }

    private static void StartCommand(P p, string source, int commandType) =>
        p.Create("ADODB.Command", "cmd").PutRef("cmd", "ActiveConnection", "cn")
            .Put("cmd", "CommandText", A.Str(source)).Put("cmd", "CommandType", A.I4(commandType));

    private static void Run(P p, string rs, string source, int options = 1, bool binary = false)
    {
        p.CallBind(rs, "cn", "Execute", A.Str(source), A.Missing, A.I4(options));
        Observe(p, rs, binary: binary);
    }

    private static void Open(P p, Cursor profile, string name, string source, int? options = 1, bool empty = false, bool scroll = false)
    {
        string rs = profile.Name + name;
        Start(p, profile, rs, source, options);
        Observe(p, rs, empty, scroll);
    }

    private static void Start(P p, Cursor profile, string rs, string source, int? options = 1)
    {
        p.Create("ADODB.Recordset", rs).Put(rs, "CursorLocation", A.I4(profile.Location));
        if (options is int value)
            p.Call(rs, "Open", A.Str(source), A.Obj("cn"), A.I4(profile.Type), A.I4(profile.Lock), A.I4(value));
        else
            p.Call(rs, "Open", A.Str(source), A.Obj("cn"), A.I4(profile.Type), A.I4(profile.Lock));
    }

    private static void Observe(P p, string rs, bool empty = false, bool scroll = false, bool binary = false)
    {
        p.Get(rs, "RecordCount").Get(rs, "CursorLocation").Get(rs, "CursorType").Get(rs, "LockType")
            .Call(rs, "Supports", A.I4(0x2000)).Get(rs, "EOF");
        if (binary)
            p.GetBind("fields", rs, "Fields").Item("blob", "fields", A.I4(1)).Get("blob", "Type").Release("blob").Release("fields");
        if (!empty)
            p.Call(rs, "MoveNext").Get(rs, "RecordCount").Get(rs, "EOF");
        if (scroll)
            p.Call(rs, "MoveLast").Get(rs, "RecordCount").Call(rs, "MoveFirst").Get(rs, "RecordCount");
        p.Call(rs, "Close").Release(rs);
    }
}
