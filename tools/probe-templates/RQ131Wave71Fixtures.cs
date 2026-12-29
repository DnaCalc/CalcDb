namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POS. Wave71ComSeriousBugsTests creates a
/// five-row COUNTER table. Record each statement on the original ACCDB
/// version and on a Jet 4 twin.</summary>
public sealed class RQ131Wave71Fixtures : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
            yield return new Probe("r-q131-wave71-fixtures", "create-five-" + format,
                ["R-CURSOR-1", "CUR-POS", "R-DAO-1", "R-CAT-1"],
                "Reproduce CreateSampleFiveRowDb from Wave71ComSeriousBugsTests. Reopen shared before DDL to retain all pages around each statement.",
                p => Create(p, format)) { CreatesFixture = true };
    }

    private static void Create(P p, string format)
    {
        string file = $"r-q131-five-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;
        p.EngineLite().CallBind("created", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("created", "Close").Release("created");
        Pages("created");
        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        Pages("opened");
        Execute("table", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(40))");
        for (int i = 1; i <= 5; i++)
            Execute("row" + i, $"INSERT INTO T (Name) VALUES ('row{i}')");
        p.Call("db", "Close").Release("db").Release("eng");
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
