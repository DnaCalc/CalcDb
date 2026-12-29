namespace CalcDb.Probes.Cards;

/// <summary>R-ADO-1 ADO-CURSOR. Read Field.Properties for every projected
/// field, recording negotiated cursor/lock type and all property slots.
/// Keep ordinal and name misses apart from successful enumeration.</summary>
public sealed class RQ129AdoFieldProperties : ICard
{
    private readonly record struct Profile(string Name, int Location, int Type, int Lock);
    private static readonly Profile Forward = new("forward", 2, 0, 1);
    private static readonly Profile Keyset = new("keyset", 2, 1, 1);
    private static readonly Profile Server = new("server", 2, 1, 3);
    private static readonly Profile Client = new("client", 3, 3, 1);
    private static readonly Profile Optimistic = new("optimistic", 3, 3, 3);
    private static readonly Profile Batch = new("batch", 3, 3, 4);
    private static readonly Profile[] Profiles = [Forward, Keyset, new("static", 2, 3, 1), Server, Client, Optimistic];
    private const string Items = "SELECT ID, Code FROM Items ORDER BY ID";
    private const string Increment = "SELECT ID + 1 AS NextId FROM Items";
    private const string Customer = "SELECT CustomerID FROM Customers";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            foreach (Profile profile in Profiles)
                yield return Read(profile.Name + "-" + format, format,
                    $"Wave 136. Request location {profile.Location}, cursor {profile.Type}, lock {profile.Lock}. Compare base fields, aliases, expression origins, DISTINCT, join and key shapes.",
                    p => Matrix(p, profile));
            yield return Read("execute-" + format, format,
                "Wave 86. Mode=Read. Compare Connection.Execute and Recordset.Open on Items, including an expression over the AutoNumber.",
                Execute, readOnly: true);
            yield return Read("batch-" + format, format,
                "Wave 86. Client batch optimistic cursor on Items. Compare a direct expression with the base fields.",
                p =>
                {
                    Open(p, Batch, "plain", Items);
                    Open(p, Batch, "expression", Increment);
                });
            yield return Read("miss-" + format, format,
                "Wave 136. Field.Properties Item before zero, at Count and by missing name. Contrast a server forward-only Recordset.Properties miss.",
                p => Miss(p, multiple: false));
            yield return Read("multi-" + format, format,
                "Wave 136. Compare missing property lookups on both fields of an ordered projection.",
                p => Miss(p, multiple: true));
            yield return Read("names-" + format, format,
                "Enumerate the forward-only Recordset.Properties names on the same AutoNumber query as the missing-name lookup.",
                p =>
                {
                    Start(p, Forward, "rs", Customer);
                    p.GetBind("rp", "rs", "Properties").Each("rp", "prop", 256, b => b.Get("prop", "Name"))
                        .Release("rp").Call("rs", "Close").Release("rs");
                });
            foreach (Profile profile in new[] { Server, Optimistic })
                yield return Read("origins-" + profile.Name + "-" + format, format,
                    "Repeat or omit a source column. Vary projection order on a primary key, a composite key and a competing unique index. Compare a join of different tables.",
                    p => Origins(p, profile));
        }
    }

    private static Probe Read(string name, string format, string description, Action<P> run, bool readOnly = false) =>
        new("r-q129-ado-field-properties", name, ["R-ADO-1", "ADO-CURSOR", "ADO-CONN", "R-ERR-1"], description, p =>
        {
            p.Files("before").Create("ADODB.Connection", "cn").Modules("after-create")
                .Put("cn", "Provider", A.Str("Microsoft.ACE.OLEDB.12.0"))
                .GetBind("props", "cn", "Properties").Item("ds", "props", A.Str("Data Source"))
                .Put("ds", "Value", A.In()).Release("ds").Release("props");
            if (readOnly)
                p.Put("cn", "Mode", A.I4(1));
            p.Call("cn", "Open").Get("cn", "Mode");
            run(p);
            p.Call("cn", "Close").Release("cn").Files("after", true).Modules("end");
        }) { Fixtures = [("main", "r-q129-fields-" + format)] };

    private static void Matrix(P p, Profile profile)
    {
        void Query(string label, string sql) => Open(p, profile, label, sql);
        Query("plain", "SELECT CustomerID, CustName, Balance FROM Customers ORDER BY CustomerID");
        Query("alias", "SELECT CustomerID AS CId, CustName AS FullName, Balance AS Amt FROM Customers");
        Query("literal", "SELECT 1 AS OneVal FROM Customers");
        Query("constant", "SELECT 1 + 1 AS ConstVal FROM Customers");
        Query("combined", "SELECT CustName & CStr(Balance) AS Combined FROM Customers");
        Query("nextId", "SELECT CustomerID + 1 AS NextId FROM Customers");
        Query("doubleBal", "SELECT CustomerID, CustName, Balance * 2 AS DoubleBal FROM Customers ORDER BY CustomerID");
        Query("distinct", "SELECT DISTINCT CustomerID FROM Customers");
        Query("distinctName", "SELECT DISTINCT CustName FROM Customers");
        Query("join", "SELECT a.CustomerID, b.CustName FROM Customers AS a INNER JOIN Customers AS b ON a.CustomerID = b.CustomerID");
        Query("composite", "SELECT A, B FROM CompPk");
        Query("partial", "SELECT A FROM CompPk");
        Query("unique", "SELECT ID, Code FROM UniqNonPk");
        Query("code", "SELECT Code FROM UniqNonPk");
        Query("manual", "SELECT ID, K FROM U");
        Query("heap", "SELECT X FROM One");
    }

    private static void Execute(P p)
    {
        const string query = "SELECT ID, Code, Txt FROM Items ORDER BY ID";
        p.CallBind("baseExec", "cn", "Execute", A.Str(query), A.Missing, A.I4(1));
        Observe(p, "baseExec");
        p.CallBind("exprExec", "cn", "Execute", A.Str(Increment), A.Missing, A.I4(1));
        Observe(p, "exprExec");
        foreach (Profile profile in new[] { Forward, Keyset, Client })
        {
            Open(p, profile, profile.Name + "Plain", Items);
            Open(p, profile, profile.Name + "Expr", Increment);
        }
    }

    private static void Origins(P p, Profile profile)
    {
        void Query(string label, string sql) => Open(p, profile, label, sql);
        Query("twice", "SELECT Balance + Balance AS Twice FROM Customers");
        Query("keyTwice", "SELECT CustomerID + CustomerID AS Twice FROM Customers");
        Query("keyFirst", "SELECT CustomerID, CustomerID + 1 AS NextId FROM Customers");
        Query("exprFirst", "SELECT CustomerID + 1 AS NextId, CustomerID FROM Customers");
        Query("twoKeys", "SELECT CustomerID AS K1, CustomerID AS K2 FROM Customers");
        Query("manual", "SELECT ID + 1 AS NextId FROM U");
        Query("joined", "SELECT a.CustomerID, b.ID, a.CustName FROM Customers AS a INNER JOIN Items AS b ON a.CustomerID = b.ID");
        Query("joinedExpr", "SELECT a.CustomerID + b.ID AS Total FROM Customers AS a INNER JOIN Items AS b ON a.CustomerID = b.ID");
        Query("partial", "SELECT B FROM CompPk");
        Query("composite", "SELECT B AS Y, A AS X FROM CompPk");
        Query("calculated", "SELECT A + 1 AS NextA, B FROM CompPk");
        Query("unique", "SELECT Code, ID FROM UniqNonPk");
        Query("code", "SELECT Code AS AliasCode FROM UniqNonPk");
    }

    private static void Miss(P p, bool multiple)
    {
        foreach (Profile profile in Profiles)
        {
            string rs = profile.Name;
            Start(p, profile, rs, multiple ? "SELECT CustomerID, CustName FROM Customers ORDER BY CustomerID" : Customer);
            p.GetBind("fields", rs, "Fields");
            for (int i = 0; i < (multiple ? 2 : 1); i++)
                p.Item("field", "fields", A.I4(i)).GetBind("fp", "field", "Properties")
                    .Get("fp", "Count").Get("fp", "Item", A.I4(profile.Location == 2 ? 5 : 9))
                    .Get("fp", "Item", A.I4(-1)).Get("fp", "Item", A.Str(multiple ? "NoSuchFieldProp" : "NoSuchProp"))
                    .Release("fp").Release("field");
            p.Release("fields");
            if (!multiple && profile == Forward)
                p.GetBind("rp", rs, "Properties").Get("rp", "Item", A.Str("NoSuchProp")).Release("rp");
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Start(P p, Profile profile, string rs, string sql) =>
        p.Create("ADODB.Recordset", rs).Put(rs, "CursorLocation", A.I4(profile.Location))
            .Call(rs, "Open", A.Str(sql), A.Obj("cn"), A.I4(profile.Type), A.I4(profile.Lock), A.I4(1));

    private static void Open(P p, Profile profile, string rs, string sql)
    {
        Start(p, profile, rs, sql);
        Observe(p, rs);
    }

    private static void Observe(P p, string rs) =>
        p.Get(rs, "CursorLocation").Get(rs, "CursorType").Get(rs, "LockType")
            .GetBind("fields", rs, "Fields")
            .Each("fields", "field", 8, b => b.Get("field", "Name").GetBind("fp", "field", "Properties")
                .Each("fp", "prop", 32, c => c.Get("prop", "Name").Get("prop", "Type")
                    .Get("prop", "Attributes").Get("prop", "Value"))
                .Release("fp"))
            .Release("fields").Call(rs, "Close").Release(rs);
}
