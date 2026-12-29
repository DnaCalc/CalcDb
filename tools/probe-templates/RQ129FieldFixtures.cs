namespace CalcDb.Probes.Cards;

/// <summary>R-ADO-1. Reproduce the Wave 136 and Wave 86 tables on each
/// format. Keep both the DAO-created and ADO-created index definitions.</summary>
public sealed class RQ129FieldFixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q129-field-fixtures", "create-fields-" + format,
                ["R-ADO-1", "ADO-CURSOR", "R-DAO-1", "R-CAT-1"],
                "Customers, Items, One and U via DAO. CompPk and UniqNonPk via ADO. Capture catalog and data pages around every statement.",
                p => Create(p, format)) { CreatesFixture = true };
    }

    private static void Create(P p, string format)
    {
        string file = $"r-q129-fields-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("newDb", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("newDb", "Close").Release("newDb");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("beforeDdl");
        Execute("customers", "CREATE TABLE Customers (CustomerID COUNTER CONSTRAINT PK_Cust PRIMARY KEY, CustName TEXT(40), Balance CURRENCY)");
        Execute("alice", "INSERT INTO Customers (CustName, Balance) VALUES ('Alice', 100.50)");
        Execute("bob", "INSERT INTO Customers (CustName, Balance) VALUES ('Bob', 250.75)");
        Execute("items", "CREATE TABLE Items (ID COUNTER PRIMARY KEY, Code TEXT(10), Txt TEXT(50))");
        Execute("a1", "INSERT INTO Items (Code, Txt) VALUES ('a1', 'alpha')");
        Execute("a2", "INSERT INTO Items (Code, Txt) VALUES ('a2', NULL)");
        Execute("b3", "INSERT INTO Items (Code, Txt) VALUES ('b3', '')");
        Execute("b4", "INSERT INTO Items (Code, Txt) VALUES ('b4', 'beta')");
        Execute("c5", "INSERT INTO Items (Code, Txt) VALUES ('c5', 'gamma')");
        Execute("one", "CREATE TABLE One (X LONG)");
        Execute("oneRow", "INSERT INTO One (X) VALUES (1)");
        Execute("u", "CREATE TABLE U (ID LONG PRIMARY KEY, K TEXT(50))");
        p.Call("db", "Close").Release("db").Release("eng");
        Pages("daoClosed");
        p.Create("ADODB.Connection", "cn").Put("cn", "Provider", A.Str("Microsoft.ACE.OLEDB.12.0"))
            .GetBind("props", "cn", "Properties").Item("ds", "props", A.Str("Data Source"))
            .Put("ds", "Value", A.Out(file)).Release("ds").Release("props").Call("cn", "Open");
        Pages("adoOpen");
        p.Call("cn", "Execute", A.Str("CREATE TABLE CompPk (A LONG, B LONG, CONSTRAINT PK_Comp PRIMARY KEY (A, B))"), A.Missing, A.I4(129));
        Pages("composite");
        p.Call("cn", "Execute", A.Str("CREATE TABLE UniqNonPk (ID COUNTER PRIMARY KEY, Code TEXT(20) CONSTRAINT UQ_Code UNIQUE)"), A.Missing, A.I4(129));
        Pages("unique");
        p.Call("cn", "Close").Release("cn");
        Pages("closed");
        p.Files("after", true).Modules("end");

        void Execute(string label, string sql)
        {
            p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));
            Pages(label);
        }

        void Pages(string label) =>
            p.FilePages(label).NativeOpen("pages", "work:" + file, Win.GenericRead, Win.ShareAll)
                .NativeRead("pages", 0, 524288, keep: true).NativeClose("pages");
    }
}
