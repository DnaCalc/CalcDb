namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-BULK, EXPR-STAGE. ER has zero divisors
/// at id 3 (zf), 100 (zm), 240 (zl), 50 and 150 (zp) and invalid tx
/// at 60. Separate GetRows retries from other position reads.</summary>
public sealed class RQ136DaoFetchErrors : ICard
{
    private const string Early = "SELECT id FROM ER WHERE 1 / zf > 0";
    private const string Middle = "SELECT id FROM ER WHERE 1 / zm > 0";
    private const string Convert = "SELECT id FROM ER WHERE CLng(tx) > 0";

    public IEnumerable<Probe> Probes()
    {
        yield return Read("wave94-accdb", "r-fix-expr-sql-par",
            "Wave94DaoInProcParityTests. Seed Errors with 3376 before the read. Retry GetRows after 99 rows and DAO 3071.", Wave94);
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string fixture = format == "accdb" ? "r-par-1-error" : "r-par-1-error-mdb";
            yield return Read("wave87-" + format, "r-sql-1-" + format + "-main",
                "Wave87 dm5. Inspect the held field before and after trying MoveFirst after a conversion error. Compare continuing without MoveFirst.",
                Wave87);
            yield return Read("wave102-" + format, fixture,
                "Wave102ComFastParityTests. Three successive 30-row snapshot requests around the invalid tx at 60.", Wave102);
            foreach ((string label, int type) in new[] { ("dynaset", Dao.OpenDynaset), ("snapshot", Dao.OpenSnapshot), ("forward", Dao.OpenForwardOnly) })
            {
                string suffix = "-" + label + "-" + format;
                yield return Read("conversion" + suffix, fixture,
                    "Compare the conversion error at row 60 during a MoveNext with the same error during GetRows.",
                    p => State(p, type, conversion: true));
                yield return Read("retry" + suffix, fixture,
                    "Vary requested size before, at and beyond id 3. Retry twice with no intervening row or position reads. Compare a successful continuation.",
                    p => Retry(p, type));
                yield return Read("state" + suffix, fixture,
                    "Inspect Errors, flags, positions, Collect and held Field.Value after the same failure on MoveNext or GetRows. Compare direct retry with recovery by MoveNext.",
                    p => State(p, type));
                yield return Read("late" + suffix, fixture,
                    "Read through late conversion, division, last-row and repeated errors, then retry twice. Compare a filtered control excluding the failure.",
                    p => Late(p, type));
                yield return Read("projection" + suffix, fixture,
                    "Compare a failure in a projected cell with a WHERE failure at the same ordinal. Vary column order and count.",
                    p => Projection(p, type));
            }
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new("r-q136-dao-fetch-errors", name, ["R-CURSOR-1", "CUR-BULK", "CUR-POS", "R-DAO-1", "R-ERR-1", "R-EXPR-1", "EXPR-STAGE", "R-PAR-1", "PAR-ERROR"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static void Wave94(P p)
    {
        // As in r-fix-expr-sql/err-where-order-attributed, this name is absent in the frozen read-only input.
        p.Call("db", "Execute", A.Str("DROP TABLE RfixNoSuchMarker"))
            .OpenRs("rs", "db", Middle, Dao.OpenSnapshot).Errors()
            .Call("rs", "GetRows", A.I4(300)).Errors().Get("rs", "EOF")
            .Call("rs", "GetRows", A.I4(10)).Get("rs", "BOF").Errors();
        Inspect(p, "rs");
        p.Call("rs", "MoveNext").Errors();
        Inspect(p, "rs");
        p.Call("rs", "GetRows", A.I4(3)).Call("rs", "Close").Release("rs");
    }

    private static void Wave102(P p)
    {
        p.OpenRs("rs", "db", Convert, Dao.OpenSnapshot)
            .Call("rs", "GetRows", A.I4(30)).Call("rs", "GetRows", A.I4(30)).Errors()
            .Call("rs", "GetRows", A.I4(30)).Errors();
        Inspect(p, "rs");
        p.Call("rs", "Close").Release("rs");
    }

    private static void Retry(P p, int type)
    {
        foreach ((string label, string sql, int count) in new[]
        {
            ("short", Early, 1), ("exact", Early, 2), ("over", Early, 3), ("longer", Early, 8),
            ("control", "SELECT id FROM ER WHERE id > 0", 2),
        })
        {
            p.OpenRs(label, "db", sql, type)
                .Call(label, "GetRows", A.I4(count)).Errors()
                .Call(label, "GetRows", A.I4(3)).Errors()
                .Call(label, "GetRows", A.I4(2)).Errors();
            Inspect(p, label);
            p.Call(label, "Close").Release(label);
        }
    }

    private static void Wave87(P p)
    {
        foreach (bool rewind in new[] { false, true })
        {
            string rs = rewind ? "rewind" : "continue";
            p.OpenRs(rs, "db", "SELECT id FROM TX WHERE CLng(t) > 0", Dao.OpenSnapshot)
                .Get(rs, "EOF").GetBind("fs", rs, "Fields").Item("id", "fs", A.Str("id")).Get("id", "Value")
                .Call(rs, "MoveNext").Get(rs, "EOF").Get("id", "Value")
                .Call(rs, "MoveNext").Get(rs, "EOF").Get(rs, "BOF").Get(rs, "AbsolutePosition");
            if (rewind)
                p.Call(rs, "MoveFirst");
            p.Get("id", "Value").Errors();
            for (int i = 0; i < 2; i++)
                p.Call(rs, "MoveNext").Get(rs, "EOF").Get("id", "Value");
            p.Call(rs, "MoveNext").Get(rs, "EOF").Errors().Release("id").Release("fs")
                .Call(rs, "Close").Release(rs);
        }
    }

    private static void State(P p, int type, bool conversion = false)
    {
        foreach (bool bulk in new[] { false, true })
        foreach (bool resume in new[] { false, true })
        {
            string rs = (bulk ? "bulk" : "step") + (resume ? "Move" : "Retry");
            p.OpenRs(rs, "db", conversion ? Convert : Early, type).GetBind("fs", rs, "Fields")
                .Item("id", "fs", A.I4(0)).Get("id", "Value");
            if (bulk)
                p.Call(rs, "GetRows", A.I4(conversion ? 64 : 8));
            else if (conversion)
            {
                for (int i = 0; i < 59; i++)
                    p.Call(rs, "MoveNext");
            }
            else
                p.Call(rs, "MoveNext").Call(rs, "MoveNext");
            p.Errors();
            Inspect(p, rs);
            p.Get("id", "Value").Errors();
            if (resume)
                p.Call(rs, "MoveNext").Errors();
            p.Call(rs, "GetRows", A.I4(3)).Errors();
            Inspect(p, rs);
            p.Get("id", "Value").Release("id").Release("fs").Call(rs, "Close").Release(rs);
        }
    }

    private static void Late(P p, int type)
    {
        foreach ((string rs, string sql, int count) in new[]
        {
            ("conversion", Convert, 100), ("middle", Middle, 300),
            ("last", "SELECT id FROM ER WHERE 1 / zl > 0", 300),
            ("twice", "SELECT id FROM ER WHERE 1 / zp > 0", 300),
            ("safe", "SELECT id FROM ER WHERE id < 50 AND 1 / zm > 0", 300),
        })
        {
            p.OpenRs(rs, "db", sql, type);
            foreach (int n in new[] { count, rs == "twice" ? 300 : 3, 2 })
                p.Call(rs, "GetRows", A.I4(n)).Errors().Get(rs, "BOF").Get(rs, "EOF");
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Projection(P p, int type)
    {
        foreach ((string rs, string sql) in new[]
        {
            ("where", "SELECT id, zf FROM ER WHERE 1 / zf > 0"),
            ("second", "SELECT id, 1 / zf AS x FROM ER"),
            ("first", "SELECT 1 / zf AS x, id FROM ER"),
            ("control", "SELECT id, 1 / zm AS x FROM ER"),
        })
        {
            p.OpenRs(rs, "db", sql, type).Call(rs, "GetRows", A.I4(6)).Errors()
                .Call(rs, "GetRows", A.I4(2)).Errors();
            Inspect(p, rs);
            p.Call(rs, "MoveNext").Call(rs, "GetRows", A.I4(2)).Errors().Call(rs, "Close").Release(rs);
        }
    }

    private static void Inspect(P p, string rs) =>
        p.Get(rs, "BOF").Get(rs, "EOF").Get(rs, "RecordCount").Get(rs, "AbsolutePosition")
            .Get(rs, "PercentPosition").Get(rs, "Collect", A.I4(0));
}
