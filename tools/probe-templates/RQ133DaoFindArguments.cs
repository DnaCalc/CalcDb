namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-FIND / CUR-SEEK. Exercise the IDispatch
/// criteria and comparison arguments on the two Q32 files.</summary>
public sealed class RQ133DaoFindArguments : ICard
{
    internal const string Card = "r-q133-dao-find-arguments";
    private enum Form { Value, Typed, Variant }

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string fixture = "r-q32-" + format;
            foreach (Form form in Enum.GetValues<Form>())
            {
                string label = form.ToString().ToLowerInvariant();
                foreach (bool named in new[] { true, false })
                {
                    string route = named ? "named" : "sql";
                    yield return Read($"{label}-{route}-{format}", fixture,
                        $"Q32 {route} dynaset and snapshot. Vary {label} Find criteria in each direction starting on ID 2. Compare NoMatch and current row.",
                        p => Find(p, named, form));
                }
            }
            yield return Read("dispatch-" + format, fixture,
                "DispatchScalarCoercionTests. Compare typed and Variant ByRef BSTR criteria from open. Check Errors for Null, omitted and Date criteria.",
                Dispatch);
            yield return Read("edges-" + format, fixture,
                "Compare argument coercion, binding and evaluation at the first and last row when there is no next candidate.",
                Edges);
            yield return Read("admission-" + format, fixture,
                "Compare scalar criteria when a row can be tested and when there is no earlier row. Reuse the same criterion after an error.",
                Admission);
            yield return Read("seek-" + format, fixture,
                "Compare Seek on PK_T with a dynaset. Change only the comparison argument's type and ByRef form. Confirm a valid key and operator.",
                Seek);
        }
    }

    internal static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new(Card, name, ["R-CURSOR-1", "CUR-FIND", "CUR-SEEK", "R-DAO-1", "R-ERR-1", "R-EXPR-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };

    private static IEnumerable<Arg> Arguments(Form form, string text)
    {
        Arg[] args =
        [
            A.Str(text), A.I2(1), A.I4(1), A.UI1(1), A.R4(1), A.R8(1), A.Cy(1), A.Date(1),
            A.Bool(true), A.Bool(false), A.I4(0), A.Date(0), A.R8(1.5),
        ];
        foreach (Arg arg in args)
            yield return form == Form.Value ? arg : A.ByRef(arg, typed: form == Form.Typed);
        if (form == Form.Value)
        {
            yield return A.Empty;
            yield return A.Null;
            yield return A.Missing;
        }
        else if (form == Form.Variant)
        {
            yield return A.ByRef(A.Empty);
            yield return A.ByRef(A.Null);
        }
    }

    private static void Find(P p, bool named, Form form)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            string rs = "rs" + type;
            p.OpenRs(rs, "db", named ? "T" : "SELECT ID, FText FROM T ORDER BY ID", type);
            foreach (string method in new[] { "FindFirst", "FindLast", "FindNext", "FindPrevious" })
                foreach (Arg arg in Arguments(form, "ID = 1"))
                    p.Call(rs, "MoveFirst").Call(rs, "MoveNext").Call(rs, method, arg)
                        .Get(rs, "NoMatch").Get(rs, "Collect", A.I4(0)).Get(rs, "AbsolutePosition");
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Dispatch(P p)
    {
        foreach ((string method, string criteria) in new[]
        {
            ("FindFirst", "ID >= 2"), ("FindLast", "ID >= 2"), ("FindNext", "ID >= 4"), ("FindPrevious", "ID <= 3"),
        })
        {
            foreach (Arg argument in new[]
            {
                A.ByRef(A.Str(criteria), typed: true), A.ByRef(A.Str(criteria)), A.Null, A.Missing, A.Date(1),
            })
            {
                p.OpenRs("rs", "db", "T", Dao.OpenDynaset).Call("rs", method, argument).Errors()
                    .Get("rs", "NoMatch").Get("rs", "Collect", A.I4(0)).Get("rs", "AbsolutePosition")
                    .Call("rs", "Close").Release("rs");
            }
        }
    }

    private static void Edges(P p)
    {
        foreach (string source in new[] { "T", "SELECT ID, FText FROM T ORDER BY ID" })
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            p.OpenRs("rs", "db", source, type);
            foreach ((string move, string find) in new[] { ("MoveFirst", "FindPrevious"), ("MoveLast", "FindNext") })
                foreach (Arg arg in new[] { A.I4(1), A.Str("1"), A.Date(1), A.Date(0), A.Empty, A.Str("Bogus = 1"),
                    A.Str("ID ="), A.Str("ID >= 1"), A.Null, A.Missing })
                    p.Call("rs", move).Call("rs", find, arg).Get("rs", "NoMatch").Get("rs", "Collect", A.I4(0))
                        .Get("rs", "AbsolutePosition");
            p.Call("rs", "Close").Release("rs");
        }
    }

    private static void Admission(P p)
    {
        foreach (string source in new[] { "T", "SELECT ID, FText FROM T ORDER BY ID" })
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            p.OpenRs("rs", "db", source, type);
            foreach (Arg arg in new[] { A.Str("1-2"), A.Str("1/2"), A.Str("ID"), A.Str("FText"), A.Str("'x'"),
                A.Str("12:00:00 AM"), A.Str("12/31/1899"), A.Str("1"), A.Date(1), A.Date(0) })
                p.Call("rs", "MoveLast").Call("rs", "FindPrevious", arg).Get("rs", "NoMatch").Get("rs", "AbsolutePosition")
                    .Call("rs", "MoveFirst").Call("rs", "FindPrevious", arg).Get("rs", "NoMatch").Get("rs", "AbsolutePosition");
            p.Call("rs", "Close").Release("rs");
        }
    }

    private static void Seek(P p)
    {
        foreach (int type in new[] { Dao.OpenTable, Dao.OpenDynaset })
        {
            string rs = "rs" + type;
            p.OpenRs(rs, "db", "T", type);
            if (type == Dao.OpenTable)
                p.Put(rs, "Index", A.Str("PK_T"));
            foreach (Form form in Enum.GetValues<Form>())
                foreach (Arg arg in Arguments(form, "="))
                    p.Call(rs, "MoveFirst").Call(rs, "MoveNext").Call(rs, "Seek", arg, A.I4(1))
                        .Get(rs, "NoMatch").Get(rs, "Collect", A.I4(0));
            foreach (Arg key in new[] { A.ByRef(A.I4(3), typed: true), A.ByRef(A.I4(3)) })
                p.Call(rs, "Seek", A.Str("="), key).Get(rs, "NoMatch").Get(rs, "Collect", A.I4(0));
            p.Call(rs, "Close").Release(rs);
        }
    }
}
