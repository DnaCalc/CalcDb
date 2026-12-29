namespace CalcDb.Probes.Cards;

/// <summary>
/// R-ADO-1 (ADO-CURSOR, ADO-CONN) / R-CURSOR-1 (CUR-POP) — Wave 215 Cluster 1 ready-gate probes.
/// Principled ACCDB and Jet 4 MDB twins covering ADODB RecordCount, negotiated CursorType/LockType,
/// Supports(adBookmark), BOF, and EOF across:
/// - Server ForwardOnly (2,0,1), Server Keyset (2,1,1)/(2,1,3), Server Static (2,3,1),
///   Client Static (3,3,1)/(3,3,3), Server Dynamic (2,2,3) negotiation;
/// - Mode=Read vs default connection mode;
/// - Connection.Execute (server &amp; client), Command.Execute, Recordset.Open(Command),
///   saved QueryDef (adCmdStoredProc=4), and table routes (adCmdTable=2, adCmdTableDirect=512);
/// - Full SQL shape matrix: plain, empty, computed, FROM-less scalar, GROUP BY (plain/ORDER BY/HAVING/TOP),
///   DISTINCT (plain/ORDER BY/TOP), DISTINCTROW, TOP / TOP PERCENT, ungrouped aggregates,
///   INNER/LEFT/RIGHT joins (ordered/unordered/empty), derived table, UNION / UNION ALL, and TRANSFORM.
/// </summary>
public sealed class RQ118AdoRecordCount : ICard
{
    private const string Card = "r-q118-ado-recordcount";
    private const string Ace = "Microsoft.ACE.OLEDB.12.0";

    private readonly record struct Cursor(string Name, int Location, int Type, int Lock = 1);

    private static readonly Cursor ServerForward = new("fwd", 2, 0, 1);
    private static readonly Cursor ServerKeyset = new("key", 2, 1, 1);
    private static readonly Cursor ServerKeysetOpt = new("keyOpt", 2, 1, 3);
    private static readonly Cursor ServerDynamicOpt = new("dynOpt", 2, 2, 3);
    private static readonly Cursor ServerStatic = new("stat", 2, 3, 1);
    private static readonly Cursor ClientStatic = new("cli", 3, 3, 1);
    private static readonly Cursor ClientStaticOpt = new("cliOpt", 3, 3, 3);

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string ado = format == "accdb" ? "r-ado-1b-main" : "r-ado-1b-mdb";

            yield return Read("server-forward-" + format, cursor, readOnly: false,
                "Server ForwardOnly (2,0,1) across all SQL shapes (plain, empty, computed, scalar, GROUP BY, DISTINCT, DISTINCTROW, TOP/PERCENT, aggregate, joins, derived, UNION/UNION ALL, TRANSFORM).",
                p => AllShapes(p, ServerForward, scroll: false));

            yield return Read("server-keyset-" + format, cursor, readOnly: false,
                "Server Keyset (2,1,1) across all SQL shapes plus Server Keyset optimistic (2,1,3) controls; checks negotiated CursorType, Supports(adBookmark), RecordCount, BOF, EOF at open, MoveNext, MoveLast, MoveFirst.",
                p =>
                {
                    AllShapes(p, ServerKeyset, scroll: true);
                    KeyControls(p, ServerKeysetOpt, scroll: true);
                });

            yield return Read("server-static-" + format, cursor, readOnly: false,
                "Server Static (2,3,1) across all SQL shapes (scrollable) plus Mode=Read connection comparison across ForwardOnly, Keyset, Static, and Client Static.",
                p =>
                {
                    AllShapes(p, ServerStatic, scroll: true);
                    // Also open a second read-only connection to check whether Mode=Read alters CursorType/RecordCount.
                    OpenConn(p, "cnRo", readOnly: true);
                    foreach (Cursor profile in new[] { ServerForward, ServerKeyset, ServerStatic, ClientStatic })
                        KeyControls(p, profile, scroll: profile.Type is 1 or 3, conn: "cnRo", prefix: "ro_");
                    p.Call("cnRo", "Close").Release("cnRo");
                });

            yield return Read("client-static-" + format, cursor, readOnly: false,
                "Client Static (3,3,1) across all SQL shapes plus Client Static optimistic (3,3,3) and Server Dynamic optimistic (2,2,3) negotiation controls.",
                p =>
                {
                    AllShapes(p, ClientStatic, scroll: true);
                    KeyControls(p, ClientStaticOpt, scroll: true);
                    KeyControls(p, ServerDynamicOpt, scroll: false);
                });

            yield return Read("execute-command-" + format, ado, readOnly: false,
                "Connection.Execute (server and client CursorLocation), Command.Execute, Recordset.Open(Command), saved QueryDef QAll (adCmdStoredProc=4), and adCmdTable(2)/adCmdTableDirect(512) routes.",
                ExecuteAndCommand);
        }
    }

    private static Probe Read(string name, string fixture, bool readOnly, string description, Action<P> run) =>
        new(Card, name, ["R-ADO-1", "ADO-CURSOR", "ADO-CONN", "R-CURSOR-1", "CUR-POP"], description, p =>
        {
            p.Files("before").Create("ADODB.Connection", "cn").Modules("after-create");
            ConfigureAndOpen(p, "cn", readOnly);
            run(p);
            p.Call("cn", "Close").Release("cn").Files("after").Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void OpenConn(P p, string bind, bool readOnly)
    {
        p.Create("ADODB.Connection", bind);
        ConfigureAndOpen(p, bind, readOnly);
    }

    private static void ConfigureAndOpen(P p, string bind, bool readOnly)
    {
        p.Put(bind, "Provider", A.Str(Ace))
            .GetBind("props", bind, "Properties").Item("ds", "props", A.Str("Data Source"))
            .Put("ds", "Value", A.In()).Release("ds").Release("props");
        if (readOnly)
            p.Put(bind, "Mode", A.I4(1));
        p.Call(bind, "Open").Get(bind, "State").Get(bind, "Mode");
    }

    private static void AllShapes(P p, Cursor profile, bool scroll, string conn = "cn", string prefix = "")
    {
        const string grp = "SELECT N, Count(*) AS C FROM T GROUP BY N";
        const string dist = "SELECT DISTINCT N FROM T";
        const string inner = "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA INNER JOIN CH ON PA.ID = CH.PID";
        const string left = "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA LEFT JOIN CH ON PA.ID = CH.PID";
        const string right = "SELECT PA.ID AS PAID, CH.ID AS CHID FROM CH RIGHT JOIN PA ON PA.ID = CH.PID";
        const string arm = "SELECT ID, N FROM T";

        Open(p, conn, profile, prefix + "Plain", "SELECT ID, N FROM T", scroll: scroll);
        Open(p, conn, profile, prefix + "PlainOrd", "SELECT ID, N FROM T ORDER BY ID", scroll: scroll);
        Open(p, conn, profile, prefix + "Empty", "SELECT ID FROM T WHERE ID < 0", empty: true, scroll: false);
        Open(p, conn, profile, prefix + "Computed", "SELECT ID + 1 AS X FROM T ORDER BY ID", scroll: scroll);
        Open(p, conn, profile, prefix + "Scalar", "SELECT 1 AS X", scroll: scroll);

        Open(p, conn, profile, prefix + "Grp", grp, scroll: scroll);
        Open(p, conn, profile, prefix + "GrpOrd", grp + " ORDER BY N", scroll: scroll);
        Open(p, conn, profile, prefix + "GrpHav", grp + " HAVING Count(*) > 0", scroll: scroll);
        Open(p, conn, profile, prefix + "GrpTop", "SELECT TOP 3 N, Count(*) AS C FROM T GROUP BY N ORDER BY N", scroll: scroll);

        Open(p, conn, profile, prefix + "Dist", dist, scroll: scroll);
        Open(p, conn, profile, prefix + "DistOrd", dist + " ORDER BY N DESC", scroll: scroll);
        Open(p, conn, profile, prefix + "DistTop", "SELECT DISTINCT TOP 3 N FROM T ORDER BY N", scroll: scroll);
        Open(p, conn, profile, prefix + "DistRow", "SELECT DISTINCTROW N FROM T ORDER BY N", scroll: scroll);

        Open(p, conn, profile, prefix + "Top", "SELECT TOP 3 ID, N FROM T", scroll: scroll);
        Open(p, conn, profile, prefix + "TopOrd", "SELECT TOP 3 ID, N FROM T ORDER BY ID DESC", scroll: scroll);
        Open(p, conn, profile, prefix + "TopPct", "SELECT TOP 50 PERCENT ID, N FROM T ORDER BY ID DESC", scroll: scroll);

        Open(p, conn, profile, prefix + "AggCnt", "SELECT Count(*) AS C FROM T", scroll: scroll);
        Open(p, conn, profile, prefix + "AggSumEmpty", "SELECT Sum(N) AS Total FROM T WHERE ID < 0", scroll: scroll);

        Open(p, conn, profile, prefix + "Inner", inner, scroll: scroll);
        Open(p, conn, profile, prefix + "InnerOrd", inner + " ORDER BY PA.ID, CH.ID", scroll: scroll);
        Open(p, conn, profile, prefix + "Left", left, scroll: scroll);
        Open(p, conn, profile, prefix + "LeftOrd", left + " ORDER BY PA.ID, CH.ID", scroll: scroll);
        Open(p, conn, profile, prefix + "Right", right, scroll: scroll);
        Open(p, conn, profile, prefix + "JoinEmpty", inner + " WHERE PA.ID < 0", empty: true, scroll: false);

        Open(p, conn, profile, prefix + "Derived", "SELECT d.ID FROM (SELECT ID, N FROM T WHERE ID <= 4) AS d ORDER BY d.ID", scroll: scroll);
        Open(p, conn, profile, prefix + "Union", arm + " UNION " + arm, scroll: scroll);
        Open(p, conn, profile, prefix + "UnionAll", arm + " UNION ALL " + arm, scroll: scroll);
        Open(p, conn, profile, prefix + "UnionAllOrd", arm + " UNION ALL " + arm + " ORDER BY ID", scroll: scroll);
        Open(p, conn, profile, prefix + "Pivot", "TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N PIVOT Fl", scroll: scroll);
    }

    private static void KeyControls(P p, Cursor profile, bool scroll, string conn = "cn", string prefix = "")
    {
        Open(p, conn, profile, prefix + "Plain", "SELECT ID, N FROM T ORDER BY ID", scroll: scroll);
        Open(p, conn, profile, prefix + "Computed", "SELECT ID + 1 AS X FROM T ORDER BY ID", scroll: scroll);
        Open(p, conn, profile, prefix + "Grp", "SELECT N, Count(*) AS C FROM T GROUP BY N", scroll: scroll);
        Open(p, conn, profile, prefix + "Dist", "SELECT DISTINCT N FROM T ORDER BY N", scroll: scroll);
        Open(p, conn, profile, prefix + "Top", "SELECT TOP 3 ID, N FROM T ORDER BY ID", scroll: scroll);
        Open(p, conn, profile, prefix + "Agg", "SELECT Count(*) AS C FROM T", scroll: scroll);
        Open(p, conn, profile, prefix + "Inner", "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA INNER JOIN CH ON PA.ID = CH.PID", scroll: scroll);
        Open(p, conn, profile, prefix + "Left", "SELECT PA.ID AS PAID, CH.ID AS CHID FROM PA LEFT JOIN CH ON PA.ID = CH.PID", scroll: scroll);
        Open(p, conn, profile, prefix + "Union", "SELECT ID FROM T UNION SELECT ID FROM T", scroll: scroll);
        Open(p, conn, profile, prefix + "UnionAll", "SELECT ID FROM T UNION ALL SELECT ID FROM T", scroll: scroll);
        Open(p, conn, profile, prefix + "Pivot", "TRANSFORM Sum(ID) SELECT N FROM T GROUP BY N PIVOT Fl", scroll: scroll);
    }

    private static void ExecuteAndCommand(P p)
    {
        const string plain = "SELECT ID, Code, L, S FROM T ORDER BY ID";
        const string grp = "SELECT L, Count(*) AS C FROM T GROUP BY L";
        const string dist = "SELECT DISTINCT L FROM T ORDER BY L";
        const string top = "SELECT TOP 3 ID, Code FROM T ORDER BY ID";
        const string agg = "SELECT Count(*) AS C FROM T";
        const string join = "SELECT P.ID AS PID, Ch.ID AS CID FROM P LEFT JOIN Ch ON P.ID = Ch.PID ORDER BY P.ID";
        const string union = "SELECT ID FROM P UNION SELECT ID FROM Ch";

        // 1. Connection.Execute (server CursorLocation=2, then client CursorLocation=3)
        foreach (string loc in new[] { "srv", "cli" })
        {
            if (loc == "cli")
                p.Put("cn", "CursorLocation", A.I4(3));
            Exec(p, loc + "ExecPlain", plain, 1, scroll: loc == "cli");
            Exec(p, loc + "ExecGrp", grp, 1, scroll: loc == "cli");
            Exec(p, loc + "ExecDist", dist, 1, scroll: loc == "cli");
            Exec(p, loc + "ExecTop", top, 1, scroll: loc == "cli");
            Exec(p, loc + "ExecAgg", agg, 1, scroll: loc == "cli");
            Exec(p, loc + "ExecJoin", join, 1, scroll: loc == "cli");
            Exec(p, loc + "ExecUnion", union, 1, scroll: loc == "cli");
            Exec(p, loc + "ExecSaved", "QAll", 4, scroll: loc == "cli");
            Exec(p, loc + "ExecTbl", "T", 2, scroll: loc == "cli");
        }

        // Reset connection CursorLocation to server (2) before Command & Recordset.Open routes
        p.Put("cn", "CursorLocation", A.I4(2));

        // 2. Command.Execute (server & client connection CursorLocation)
        foreach (string loc in new[] { "srv", "cli" })
        {
            p.Put("cn", "CursorLocation", A.I4(loc == "cli" ? 3 : 2));
            CmdExec(p, loc + "CmdExecPlain", plain, 1, scroll: loc == "cli");
            CmdExec(p, loc + "CmdExecGrp", grp, 1, scroll: loc == "cli");
            CmdExec(p, loc + "CmdExecSaved", "QAll", 4, scroll: loc == "cli");
        }
        p.Put("cn", "CursorLocation", A.I4(2));

        // 3. Recordset.Open(Command) across Forward/Keyset/Static/Client for text, grouped, and saved QAll
        foreach (Cursor profile in new[] { ServerForward, ServerKeyset, ServerStatic, ClientStatic })
        {
            bool scroll = profile.Type is 1 or 3;
            CmdOpen(p, profile.Name + "CmdOpenPlain", plain, 1, profile, scroll);
            CmdOpen(p, profile.Name + "CmdOpenGrp", grp, 1, profile, scroll);
            CmdOpen(p, profile.Name + "CmdOpenSaved", "QAll", 4, profile, scroll);
        }

        // 4. Direct table & saved query Recordset.Open routes
        foreach (Cursor profile in new[] { ServerForward, ServerKeyset, ServerStatic, ClientStatic })
        {
            bool scroll = profile.Type is 1 or 3;
            Open(p, "cn", profile, "Saved", "QAll", options: 4, scroll: scroll);
            Open(p, "cn", profile, "Table", "T", options: 2, scroll: scroll);
            if (profile.Location == 2)
                Open(p, "cn", profile, "TableDirect", "T", options: 512, scroll: scroll);
        }
    }

    private static void Open(P p, string conn, Cursor profile, string name, string source, int options = 1, bool empty = false, bool scroll = false)
    {
        string rs = profile.Name + name;
        p.Create("ADODB.Recordset", rs).Put(rs, "CursorLocation", A.I4(profile.Location))
            .Call(rs, "Open", A.Str(source), A.Obj(conn), A.I4(profile.Type), A.I4(profile.Lock), A.I4(options));
        Observe(p, rs, empty, scroll);
    }

    private static void Exec(P p, string rs, string source, int options, bool scroll)
    {
        p.CallBind(rs, "cn", "Execute", A.Str(source), A.Missing, A.I4(options));
        Observe(p, rs, empty: false, scroll: scroll);
    }

    private static void CmdExec(P p, string rs, string source, int commandType, bool scroll)
    {
        p.Create("ADODB.Command", "cmd").PutRef("cmd", "ActiveConnection", "cn")
            .Put("cmd", "CommandText", A.Str(source)).Put("cmd", "CommandType", A.I4(commandType))
            .CallBind(rs, "cmd", "Execute");
        Observe(p, rs, empty: false, scroll: scroll);
        p.Release("cmd");
    }

    private static void CmdOpen(P p, string rs, string source, int commandType, Cursor profile, bool scroll)
    {
        p.Create("ADODB.Command", "cmd").PutRef("cmd", "ActiveConnection", "cn")
            .Put("cmd", "CommandText", A.Str(source)).Put("cmd", "CommandType", A.I4(commandType))
            .Create("ADODB.Recordset", rs).Put(rs, "CursorLocation", A.I4(profile.Location))
            .Call(rs, "Open", A.Obj("cmd"), A.Missing, A.I4(profile.Type), A.I4(profile.Lock));
        Observe(p, rs, empty: false, scroll: scroll);
        p.Release("cmd");
    }

    private static void Observe(P p, string rs, bool empty, bool scroll)
    {
        p.Get(rs, "CursorLocation").Get(rs, "CursorType").Get(rs, "LockType")
            .Call(rs, "Supports", A.I4(0x2000))
            .Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
        if (!empty)
        {
            p.Call(rs, "MoveNext").Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
            if (scroll)
            {
                p.Call(rs, "MoveLast").Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF")
                    .Call(rs, "MoveFirst").Get(rs, "RecordCount").Get(rs, "BOF").Get(rs, "EOF");
            }
        }
        p.Call(rs, "Close").Release(rs);
    }
}
