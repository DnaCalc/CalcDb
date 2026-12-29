namespace CalcDb.Probes.Cards;

/// <summary>R-ADO-1. Read Binary, VarBinary and OLE cells in GetRows arrays.
/// Use a new rowset per argument shape, except when testing continuation,
/// off-row calls or the side effects of a failed zero-row request.</summary>
public sealed class RQ130AdoBinaryRows : ICard
{
    private readonly record struct Profile(string Name, int Location, int Type, int Lock);
    private static readonly Profile Forward = new("forward", 2, 0, 1);
    private static readonly Profile Client = new("client", 3, 3, 1);
    private static readonly Profile[] Profiles = [Forward, new("keyset", 2, 1, 1), new("static", 2, 3, 1), Client, new("batch", 3, 3, 4)];
    private const string AllTypes = "SELECT ID, BN, VB, OL FROM AllTypes ORDER BY ID";
    private const string Ole = "SELECT ID, B FROM Items ORDER BY ID";
    private const string Binary = "SELECT ID, Bin FROM Items ORDER BY ID";

    public IEnumerable<Probe> Probes()
    {
        yield return Read("wire-accdb", "r-wire-dao",
            "Client static. Compare the Binary argument shapes on the eight W rows. Repeat a one-row read and continuation on OLE.",
            Wire);
        yield return Read("sized-wire-accdb", "r-wire-dao",
            "Read two of the eight Binary rows and then the remaining six.", p =>
            {
                Open(p, Client, "split", "SELECT ID, FBin FROM W WHERE ID BETWEEN 1000 AND 1099 ORDER BY ID");
                Fetch(p, "split", A.I4(2));
                Finish(p, "split", A.I4(6));
            });
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string source = "r-q54-src-" + format;
            yield return Read("sized-" + format, source,
                "Compare a partial binary read, the exact size, one beyond the end and larger positive Long counts on three rows.", Sized);
            yield return Read("sized-items-" + format, "r-oledb-odbc-v2-" + format,
                "Read two rows then a longer remainder through Execute and adCmdTable.", p => SizedItems(p, table: true));
            yield return Read("sized-client-" + format, "r-oledb-odbc-v2-" + format,
                "Repeat the two-part Execute read on a client connection.", p => SizedItems(p, table: false), client: true);
            yield return Read("single-items-" + format, "r-oledb-odbc-v2-" + format,
                "Read one row then the remainder through Execute and adCmdTable.", p => SizedItems(p, table: true, first: 1));
            yield return Read("single-client-" + format, "r-oledb-odbc-v2-" + format,
                "Repeat the one-row Execute read on a client connection.", p => SizedItems(p, table: false, first: 1), client: true);
            foreach (Profile profile in Profiles)
                yield return Read(profile.Name + "-" + format, source,
                    $"Mode=Read. Request location {profile.Location}, cursor {profile.Type}, lock {profile.Lock}. Compare GetRows(), -1, 1 and continuation, adBookmarkFirst and named fields including an ID control.",
                    p => Arguments(p, profile));
            yield return Read("zero-" + format, source,
                "GetRows(0) on the first row, then EOF, BOF and AbsolutePosition. Try fetching one row afterwards.",
                Zero);
            yield return Read("end-" + format, source,
                "Read to EOF, then compare GetRows(1), GetRows(0) and a request starting at adBookmarkFirst.",
                End);
            yield return Read("pending-" + format, source,
                "Server forward-only. Vary the first member read after GetRows(0), then check EOF, BOF and AbsolutePosition.",
                p => Pending(p, cache: false));
            yield return Read("cache-" + format, source,
                "Repeat the pending controls with CacheSize=-1. Include EOF as the first observation and compare forward navigation.",
                p => Pending(p, cache: true));
            yield return Read("lazy-" + format, "r-oledb-odbc-v2-" + format,
                "CacheSize=-1 on a fresh forward-only cursor. Vary the member read before setting the cache and the first member read after GetRows(0).",
                Lazy);
            yield return Read("wave86-" + format, "r-oledb-odbc-v2-" + format,
                "Wave 86. Pass explicit missing Start and Fields. Compare BOF first with EOF first after GetRows(0).",
                Wave86);
            yield return Read("bof-" + format, source,
                "Compare GetRows(0) on an empty result and after moving before the first row. Test a following read with default Start.",
                Bof);
            yield return Read("items-" + format, "r-oledb-odbc-v2-" + format,
                "Fresh Mode=Read rowsets on Items. Vary the route, cursor and lock. Include mixed OLE, Memo and Text and the adCmdTable projection.",
                Items);
            yield return Read("execute-" + format, "r-oledb-odbc-v2-" + format,
                "Connection.Execute on a client connection. Compare the Binary and OLE result columns.",
                Execute, client: true);
            yield return Read("table-" + format, format == "mdb" ? "r-ado-1b-mdb" : "r-ado-1b-main",
                "Client static. Compare ID and B by SQL with adCmdTable GetRows(-1, adBookmarkFirst, B).",
                Table);
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run, bool client = false) =>
        new("r-q130-ado-binary-rows", name, ["R-ADO-1", "ADO-CURSOR", "R-ERR-1"], description, p =>
        {
            p.Files("before").Create("ADODB.Connection", "cn").Modules("after-create")
                .Put("cn", "Provider", A.Str("Microsoft.ACE.OLEDB.12.0"))
                .GetBind("props", "cn", "Properties").Item("ds", "props", A.Str("Data Source"))
                .Put("ds", "Value", A.In()).Release("ds").Release("props")
                .Put("cn", "Mode", A.I4(1));
            if (client)
                p.Put("cn", "CursorLocation", A.I4(3));
            p.Call("cn", "Open").Get("cn", "Mode");
            run(p);
            p.Call("cn", "Close").Release("cn").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Open(P p, Profile profile, string rs, string source = AllTypes, bool table = false)
    {
        p.Create("ADODB.Recordset", rs).Put(rs, "CursorLocation", A.I4(profile.Location))
            .Call(rs, "Open", A.Str(source), A.Obj("cn"), A.I4(profile.Type), A.I4(profile.Lock), A.I4(table ? 2 : 1));
        Observe(p, rs);
    }

    private static void Observe(P p, string rs)
    {
        p.Get(rs, "CursorLocation").Get(rs, "CursorType").Get(rs, "LockType");
        Position(p, rs);
    }

    private static void Position(P p, string rs) =>
        p.Get(rs, "EOF").Get(rs, "BOF").Get(rs, "AbsolutePosition");

    private static void Fetch(P p, string rs, params Arg[] args)
    {
        p.Call(rs, "GetRows", args);
        Position(p, rs);
    }

    private static void Finish(P p, string rs, params Arg[] args)
    {
        Fetch(p, rs, args);
        p.Call(rs, "Close").Release(rs);
    }

    private static void Wire(P p)
    {
        const string bin = "SELECT ID, FBin FROM W WHERE ID BETWEEN 1000 AND 1099 ORDER BY ID";
        Open(p, Client, "omitted", bin);
        Finish(p, "omitted");
        Open(p, Client, "one", bin);
        Fetch(p, "one", A.I4(1));
        Finish(p, "one", A.I4(-1));
        Open(p, Client, "first", bin);
        Finish(p, "first", A.I4(-1), A.I4(1));
        Open(p, Client, "named", bin);
        Finish(p, "named", A.I4(-1), A.Missing, A.Str("FBin"));
        Open(p, Client, "ole", "SELECT ID, FOle FROM W WHERE ID BETWEEN 1100 AND 1199 ORDER BY ID");
        Fetch(p, "ole", A.I4(1));
        Finish(p, "ole", A.I4(-1));
    }

    private static void Arguments(P p, Profile profile)
    {
        Open(p, profile, "omitted");
        p.GetBind("fields", "omitted", "Fields")
            .Each("fields", "field", 8, b => b.Get("field", "Name").Get("field", "Type"))
            .Release("fields");
        Finish(p, "omitted");
        Open(p, profile, "all");
        Finish(p, "all", A.I4(-1));
        Open(p, profile, "one");
        Fetch(p, "one", A.I4(1));
        Finish(p, "one", A.I4(-1));
        Open(p, profile, "first");
        Finish(p, "first", A.I4(-1), A.I4(1));
        foreach (string name in new[] { "BN", "VB", "OL", "ID" })
        {
            Open(p, profile, name);
            Finish(p, name, A.I4(-1), A.Missing, A.Str(name));
        }
    }

    private static void Sized(P p)
    {
        foreach (Profile profile in Profiles)
        foreach (int n in new[] { 2, 3, 4, 65535, 65536, 65537 })
        {
            string rs = profile.Name + n;
            Open(p, profile, rs);
            if (n == 2)
                Fetch(p, rs, A.I4(n));
            Finish(p, rs, A.I4(n));
        }
    }

    private static void SizedItems(P p, bool table, int first = 2)
    {
        foreach (string sql in new[] { Binary, Ole })
        {
            p.CallBind("rs", "cn", "Execute", A.Str(sql), A.Missing, A.I4(1));
            Observe(p, "rs");
            Fetch(p, "rs", A.I4(first));
            Finish(p, "rs", A.I4(16));
        }
        if (table)
        {
            Open(p, Client, "tbl", "Items", table: true);
            Fetch(p, "tbl", A.I4(first));
            Finish(p, "tbl", A.I4(16));
        }
    }

    private static void Zero(P p)
    {
        foreach (Profile profile in Profiles)
        {
            Open(p, profile, profile.Name);
            Fetch(p, profile.Name, A.I4(0));
            Finish(p, profile.Name, A.I4(1));
        }
    }

    private static void End(P p)
    {
        foreach (Profile profile in Profiles)
        {
            Open(p, profile, profile.Name);
            Fetch(p, profile.Name, A.I4(-1));
            Fetch(p, profile.Name, A.I4(1));
            Fetch(p, profile.Name, A.I4(0));
            Finish(p, profile.Name, A.I4(-1), A.I4(1));
        }
    }

    private static void Bof(P p)
    {
        foreach (Profile profile in Profiles)
        {
            string empty = profile.Name + "Empty";
            Open(p, profile, empty, "SELECT ID, BN, VB, OL FROM AllTypes WHERE ID < 0 ORDER BY ID");
            Fetch(p, empty, A.I4(0));
            Finish(p, empty, A.I4(-1));
            if (profile == Forward)
                continue;
            Open(p, profile, profile.Name);
            p.Call(profile.Name, "MovePrevious");
            Position(p, profile.Name);
            Fetch(p, profile.Name, A.I4(0));
            Finish(p, profile.Name, A.I4(-1));
        }
    }

    private static void Pending(P p, bool cache)
    {
        foreach (string rs in new[] { "bof", "position", "fetch", "next", "value", "end" })
        {
            if (!cache && rs == "end")
                continue;
            Open(p, Forward, rs);
            if (cache)
                p.Put(rs, "CacheSize", A.I4(-1));
            if (rs == "value")
                p.GetBind("fields", rs, "Fields").Item("field", "fields", A.I4(0));
            p.Call(rs, "GetRows", A.I4(0));
            switch (rs)
            {
                case "bof": p.Get(rs, "BOF"); break;
                case "position": p.Get(rs, "AbsolutePosition"); break;
                case "fetch": p.Call(rs, "GetRows", A.I4(1)); break;
                case "next": p.Call(rs, "MoveNext"); break;
                case "value": p.Get("field", "Value").Release("field").Release("fields"); break;
            }
            Position(p, rs);
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Wave86(P p)
    {
        foreach (string rs in new[] { "bofFirst", "eofFirst" })
        {
            p.Create("ADODB.Recordset", rs).Put(rs, "CursorLocation", A.I4(2))
                .Call(rs, "Open", A.Str("SELECT ID FROM Items ORDER BY ID"), A.Obj("cn"), A.I4(0), A.I4(1), A.I4(1))
                .Put(rs, "CacheSize", A.I4(-1)).Call(rs, "GetRows", A.I4(0), A.Missing, A.Missing);
            if (rs == "bofFirst")
                p.Get(rs, "BOF");
            p.Get(rs, "EOF").Get(rs, "BOF").Get(rs, "AbsolutePosition")
                .Call(rs, "GetRows", A.I4(1), A.Missing, A.Missing).Get(rs, "EOF")
                .GetBind("errors", "cn", "Errors").Get("errors", "Count").Release("errors")
                .Call(rs, "Close").Release(rs);
        }
    }

    private static void Lazy(P p)
    {
        foreach (string rs in new[] { "fresh", "bof", "position", "fetch", "next", "value", "preEof", "preBof", "prePosition", "seq", "binary" })
        {
            string sql = rs switch
            {
                "seq" => "SELECT ID FROM Seq ORDER BY ID",
                "binary" => Ole,
                _ => "SELECT ID FROM Items ORDER BY ID"
            };
            p.Create("ADODB.Recordset", rs).Put(rs, "CursorLocation", A.I4(2))
                .Call(rs, "Open", A.Str(sql), A.Obj("cn"), A.I4(0), A.I4(1), A.I4(1));
            switch (rs)
            {
                case "preEof": p.Get(rs, "EOF"); break;
                case "preBof": p.Get(rs, "BOF"); break;
                case "prePosition": p.Get(rs, "AbsolutePosition"); break;
                case "value": p.GetBind("fields", rs, "Fields").Item("field", "fields", A.I4(0)); break;
            }
            p.Put(rs, "CacheSize", A.I4(-1)).Get(rs, "CacheSize").Call(rs, "GetRows", A.I4(0));
            switch (rs)
            {
                case "bof": p.Get(rs, "BOF"); break;
                case "position": p.Get(rs, "AbsolutePosition"); break;
                case "fetch": p.Call(rs, "GetRows", A.I4(1)); break;
                case "next": p.Call(rs, "MoveNext"); break;
                case "value": p.Get("field", "Value").Release("field").Release("fields"); break;
            }
            Position(p, rs);
            Finish(p, rs, A.I4(1));
        }
    }

    private static void Items(P p)
    {
        Execute(p);
        foreach (Profile profile in Profiles)
        {
            Open(p, profile, profile.Name + "Bin", Binary);
            Finish(p, profile.Name + "Bin", A.I4(-1));
            Open(p, profile, profile.Name + "Ole", Ole);
            Finish(p, profile.Name + "Ole", A.I4(-1));
        }
        Open(p, Forward, "mixed", "SELECT ID, B, M, Txt FROM Items ORDER BY ID");
        Finish(p, "mixed", A.I4(-1));
        Open(p, Client, "table", "Items", table: true);
        Finish(p, "table", A.I4(-1));
    }

    private static void Execute(P p)
    {
        p.CallBind("execOle", "cn", "Execute", A.Str(Ole), A.Missing, A.I4(1));
        Observe(p, "execOle");
        Finish(p, "execOle", A.I4(-1));
        p.CallBind("execBin", "cn", "Execute", A.Str(Binary), A.Missing, A.I4(1));
        Observe(p, "execBin");
        Finish(p, "execBin", A.I4(-1));
    }

    private static void Table(P p)
    {
        Open(p, Client, "sql", "SELECT ID, B FROM T ORDER BY ID");
        Finish(p, "sql", A.I4(-1));
        Open(p, Client, "named", "T", table: true);
        Finish(p, "named", A.I4(-1), A.I4(1), A.Str("B"));
    }
}
