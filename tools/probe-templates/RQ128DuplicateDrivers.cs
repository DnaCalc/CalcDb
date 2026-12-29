namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 PAR-ORDER. Hold the output (x.id,y.id)
/// fixed and swap FROM order for equal and unequal duplicate-key inputs.</summary>
public sealed class RQ128DuplicateDrivers : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("self", format,
                "Self joins of one-page and three-page duplicate tables. Swap FROM but preserve projection and predicate order.",
                [("Nx", "Nx", 6), ("Wx", "Wx", 6)]);
            yield return Read("equal-rows", format,
                "Match equal row counts across different page counts. Contrast 30 rows ascending with 23 rows descending.",
                [("Wx", "Nx", 6), ("Wy", "Ny", 4)]);
            yield return Read("reversed-mixed", format,
                "Keep x at 30 rows and y at 23. Reverse FROM for both assignments of the wide row.",
                [("Wx", "Ny", 5), ("Nx", "Wy", 5)]);
        }
    }

    private static Probe Read(string name, string format, string description, (string A, string B, int Blocks)[] pairs) =>
        new("r-q128-dynaset-joins", name + "-" + format,
            ["R-CURSOR-1", "CUR-POP", "CUR-POS", "CUR-BULK", "R-PAR-1", "PAR-ORDER", "R-SORT-3", "SQL-J"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            foreach ((string a, string b, int blocks) in pairs)
            foreach (bool swap in new[] { false, true })
            {
                string x = a + " AS x", y = b + " AS y";
                string first = swap ? y : x, second = swap ? x : y;
                string label = a + b + (swap ? "Swap" : "Direct");
                Observe(p, label + "Comma" + type, type, $"{first}, {second} WHERE x.k = y.k", blocks);
                Observe(p, label + "Inner" + type, type, $"{first} INNER JOIN {second} ON x.k = y.k", blocks);
            }
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", "r-q128-joins-" + format)] };

    private static void Observe(P p, string rs, int type, string source, int blocks)
    {
        p.OpenRs(rs, "db", "SELECT x.id, y.id FROM " + source, type);
        Position();
        foreach (string move in new[] { "MoveNext", "MoveLast", "MovePrevious", "MoveFirst" })
        {
            p.Call(rs, move);
            Position();
        }
        for (int i = 0; i < blocks; i++)
            p.Call(rs, "GetRows", A.I4(12));
        p.Call(rs, "GetRows", A.I4(100)).Get(rs, "EOF").Call(rs, "Close").Release(rs);

        void Position() => p.Get(rs, "RecordCount").Get(rs, "AbsolutePosition").Get(rs, "PercentPosition");
    }
}
