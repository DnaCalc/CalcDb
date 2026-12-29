namespace CalcDb.Probes.Cards;

/// <summary>R-ADO-1 ADO-CURSOR. Rebuild the test inputs for the two named
/// RecordCount boundaries, retaining catalog and data pages at each statement.</summary>
public sealed class RQ122AdoFixtures : ICard
{
    private const string Card = "r-q122-ado-fixtures";

    public IEnumerable<Probe> Probes()
    {
        yield return new Probe(Card, "create-decimal", ["R-ADO-1", "ADO-CURSOR", "R-SQL-1"],
            "Wave 157. Create D with a Long primary key and two Decimal columns of different scales. Insert the two test rows through ADO.",
            DecimalRows) { CreatesFixture = true };
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return new Probe(Card, "create-trc-" + format, ["R-ADO-1", "ADO-CURSOR", "R-DAO-1"],
                "Wave 201. Repeat the DAO setup of TRcEmpty and TRc with its five rows before any cursor edits.",
                p => LongRows(p, format)) { CreatesFixture = true };
        }
    }

    private static void DecimalRows(P p)
    {
        const string file = Card + "-decimal.accdb";
        Create(p, file, Dao.Version120);
        p.Create("ADODB.Connection", "cn").Put("cn", "Provider", A.Str("Microsoft.ACE.OLEDB.12.0"))
            .GetBind("props", "cn", "Properties").Item("ds", "props", A.Str("Data Source"))
            .Put("ds", "Value", A.Out(file)).Release("ds").Release("props")
            .Call("cn", "Open").Get("cn", "State");
        Pages(p, file, "beforeDdl");
        p.Call("cn", "Execute", A.Str("CREATE TABLE D (ID LONG CONSTRAINT PK_D PRIMARY KEY, N DECIMAL(18,4), N2 DECIMAL(10,2))"));
        Pages(p, file, "table");
        p.Call("cn", "Execute", A.Str("INSERT INTO D (ID, N, N2) VALUES (1, 12.3456, 3.25)"));
        Pages(p, file, "row1");
        p.Call("cn", "Execute", A.Str("INSERT INTO D (ID, N, N2) VALUES (2, -4.5000, 1.50)"));
        Pages(p, file, "row2");
        Finish(p, file, "cn");
    }

    private static void LongRows(P p, string format)
    {
        string file = $"{Card}-trc-{format}.{format}";
        Create(p, file, format == "accdb" ? Dao.Version120 : Dao.Version40);
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages(p, file, "beforeDdl");
        p.Call("db", "Execute", A.Str("CREATE TABLE TRcEmpty (ID LONG CONSTRAINT PK_TRcE PRIMARY KEY, V LONG)"), A.I4(Dao.FailOnError));
        Pages(p, file, "empty");
        p.Call("db", "Execute", A.Str("CREATE TABLE TRc (ID LONG CONSTRAINT PK_TRc PRIMARY KEY, V LONG)"), A.I4(Dao.FailOnError));
        Pages(p, file, "table");
        for (int i = 1; i <= 5; i++)
        {
            p.Call("db", "Execute", A.Str($"INSERT INTO TRc VALUES ({i}, {i * 10})"), A.I4(Dao.FailOnError));
            Pages(p, file, "row" + i);
        }
        Finish(p, file, "db");
    }

    private static void Create(P p, string file, int version)
    {
        // CreateDatabase holds an exclusive handle. Reopen shared before DDL
        // so native reads can observe the file while the connection is open.
        p.EngineLite().CallBind("newDb", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("newDb", "Close").Release("newDb");
        Pages(p, file, "created");
    }

    private static void Finish(P p, string file, string connection)
    {
        p.Call(connection, "Close").Release(connection).Release("eng");
        Pages(p, file, "closed");
        p.Files("after", true).Modules("end");
    }

    private static void Pages(P p, string file, string label) =>
        p.FilePages(label).NativeOpen("pages", "work:" + file, Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, 524288, keep: true).NativeClose("pages");
}
