namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Within each repeated secondary
/// key, ID distinguishes the order of rows tied on both columns.</summary>
public sealed class RQ127RepeatedPairs : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("repeated-" + format, format,
                "Duplicate secondary keys. Compare a sole (A,B) index with a competing A index in both creation orders.",
                "Repeats", "PairDup", "SingleDup");
            yield return Read("equal-" + format, format,
                "A descending A index distinguishes a tie in distinct key counts from a more selective (A,B) index.",
                "ReverseDup", "EqualPair", "EqualSingle", "EqualAsc");
        }
    }

    private static Probe Read(string name, string format, string description, params string[] tables) =>
        new("r-q127-dynaset-compound", name, ["R-CURSOR-1", "CUR-POP", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-DAO-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            foreach (string table in tables)
                Scan(p, table);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", "r-q127-repeated-" + format)] };

    internal static void Scan(P p, string table)
    {
        string all = $"SELECT ID FROM {table}";
        string where = all + " WHERE ";
        Rows("Storage", all, Dao.OpenSnapshot);
        Rows("Plain", all);
        Rows("Lower", where + "A >= 1");
        Rows("Upper", where + "A < 3");
        Rows("Prefix", where + "A = 1");
        Rows("Tail", where + "A = 1 AND B >= 10");
        Rows("TailUpper", where + "B < 25 AND A = 1");
        Rows("Equal", where + "A = 1 AND B = 10");
        Rows("Suffix", where + "B >= 10");
        Rows("Residual", where + "A < 3 AND B >= 10");

        void Rows(string label, string sql, int type = Dao.OpenDynaset)
        {
            string rs = table + label;
            p.OpenRs(rs, "db", sql, type).Call(rs, "GetRows", A.I4(300))
                .Get(rs, "EOF").Call(rs, "Close").Release(rs);
        }
    }
}
