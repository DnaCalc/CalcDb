namespace CalcDb.Probes.Cards;

/// <summary>R-CURSOR-1 CUR-POS, CUR-BULK and R-ERR-1 ERR-BIND.
/// Compare named tables and SQL recordsets over the same five keys.
/// Collect(0) distinguishes a rejected argument from a successful move.</summary>
public sealed class RQ124DaoMovement : ICard
{
    private const string Table = "TRc";
    private const string Sql = "SELECT ID FROM TRc ORDER BY ID";
    private static readonly int[] Cursors = [Dao.OpenTable, Dao.OpenDynaset, Dao.OpenSnapshot];
    private enum Form { Value, TypedReference, VariantReference }

    public IEnumerable<Probe> Probes()
    {
        foreach (bool readOnly in new[] { false, true })
        foreach (string format in new[] { "accdb", "mdb" })
        {
            Probe Read(string name, string extension, string description, Action<P> run) =>
                Question(readOnly ? "readonly-" + name : name, extension,
                    readOnly ? "OpenDatabase read-only. " + description : description, run, readOnly);

            yield return Read("bof-table", format,
                "GetRows from BOF and EOF on a named table. Vary requested count and cursor type, recover and read two rows.",
                p => Bulk(p, named: true));
            yield return Read("bof-query", format,
                "Repeat the named-table GetRows checks on an ordered SELECT over the same rows.",
                p => Bulk(p, named: false));
            yield return Read("last-value", format,
                "By-value MoveLast options on type 1 and on SELECTs of type 2 and 4. Compare omissions, zero, nonzero, fractions and conversion errors.",
                p => Last(p, Form.Value));
            yield return Read("last-typed", format,
                "Repeat the scalar MoveLast arguments as typed references, including Wave 165 I2 and R4.",
                p => Last(p, Form.TypedReference));
            yield return Read("last-variant", format,
                "Repeat the MoveLast arguments through ByRef Variant, including Wave 165 Null.",
                p => Last(p, Form.VariantReference));
            yield return Read("last-named", format,
                "Compare the Wave 165 arguments and invalid option controls on dynasets and snapshots opened by table name.", Named);
            yield return Read("move-text", format,
                "Compare Move on a typed BSTR, ByRef Variant BSTR and by-value BSTR. Check the current ID on success and failure.", p => MoveText(p));
            yield return Read("errors", format,
                "Inspect DBEngine.Errors immediately after a bad option, a conversion error and GetRows at BOF.", Errors);
            yield return Read("named-last-value", format,
                "Repeat last-value on the named table with cursor types 2 and 4.", p => Last(p, Form.Value, named: true));
            yield return Read("named-last-typed", format,
                "Repeat last-typed on the named table with cursor types 2 and 4.", p => Last(p, Form.TypedReference, named: true));
            yield return Read("named-last-variant", format,
                "Repeat last-variant on the named table with cursor types 2 and 4.", p => Last(p, Form.VariantReference, named: true));
            yield return Read("named-move-text", format,
                "Repeat move-text on the named table with cursor types 2 and 4.", p => MoveText(p, named: true));
        }
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string groups = format == "accdb" ? "r-q124-r92-groups-accdb" : "r-q118-r92-groups-mdb";
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            yield return Question("filtered", format,
                "Wave 162 SQL over the R92 Groups table. Check the projected Code after zero options, conversions and text moves.",
                Filtered, readOnly: false, fixture: groups);
            yield return Question("pa", format,
                "Repeat filtered's arguments on a three-row primary-key table. Read PA.V to distinguish the current row.",
                p => TextChecks(p, "PA", Dao.OpenTable, column: 1), readOnly: false, fixture: cursor);
            yield return Question("beyond", format,
                "DispatchScalarCoercionTests. Compare Move with typed BSTR, Variant BSTR and by-value BSTR 50 on the four-row Q32 T dynaset.",
                Beyond, readOnly: true, fixture: "r-q32-" + format);
        }
    }

    private static Probe Question(string name, string format, string description, Action<P> run, bool readOnly, string? fixture = null) =>
        new("r-q124-dao-movement", name + "-" + format, ["R-CURSOR-1", "CUR-POS", "CUR-BULK", "R-ERR-1", "ERR-BIND", "R-DAO-1"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb(readOnly: readOnly);
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture ?? "r-q122-ado-fixtures-trc-" + format)] };

    private static void Filtered(P p)
    {
        const string sql = "SELECT Code FROM Groups WHERE [Group]='Banks' ORDER BY Code ASC";
        TextChecks(p, sql, Dao.OpenDynaset, column: 0);
        TextChecks(p, sql, Dao.OpenSnapshot, column: 0);
    }

    private static void TextChecks(P p, string source, int type, int column)
    {
        string rs = "rs" + type;
        p.OpenRs(rs, "db", source, type);
        // Wave 162 starts the four by-value calls on the last row.
        p.Call(rs, "MoveLast", A.ByRef(A.I4(0), typed: true)).Get(rs, "Collect", A.I4(column));
        foreach (Arg option in new[] { A.Empty, A.Str("0"), A.R8(0), A.Bool(false) })
            p.Call(rs, "MoveLast", option).Get(rs, "Collect", A.I4(column));
        foreach (Form form in Enum.GetValues<Form>())
        {
            if (form != Form.TypedReference)
            {
                FromFirst("MoveLast", Wrap(A.Empty, form));
                FromFirst("MoveLast", Wrap(A.Null, form));
            }
            foreach (Arg option in new[] { A.Str("0"), A.R8(0), A.Bool(false), A.I2(0), A.R4(0), A.Bool(true), A.Str("bad") })
                FromFirst("MoveLast", Wrap(option, form));
            foreach (string count in new[] { "1", "0", "bad" })
                FromFirst("Move", Wrap(A.Str(count), form));
        }
        p.Call(rs, "Close").Release(rs);

        void FromFirst(string method, Arg arg) =>
            p.Call(rs, "MoveFirst").Get(rs, "Collect", A.I4(column))
                .Call(rs, method, arg).Get(rs, "Collect", A.I4(column));
    }

    private static void Beyond(P p)
    {
        const string rs = "rs2";
        p.OpenRs(rs, "db", "T", Dao.OpenDynaset);
        foreach (Form form in new[] { Form.TypedReference, Form.VariantReference, Form.Value })
        {
            p.Get(rs, "Collect", A.I4(0)).Call(rs, "Move", Wrap(A.Str("50"), form))
                .Get(rs, "BOF").Get(rs, "EOF").Call(rs, "MoveFirst");
        }
        p.Get(rs, "Collect", A.I4(0)).Call(rs, "Close").Release(rs);
    }

    private static void Bulk(P p, bool named)
    {
        foreach (int type in Cursors)
        {
            if (!named && type == Dao.OpenTable)
                continue;
            string rs = "rows" + type;
            p.OpenRs(rs, "db", named ? Table : "SELECT ID, V FROM TRc ORDER BY ID", type);
            State(p, rs);
            p.Call(rs, "MovePrevious");
            State(p, rs);
            p.Call(rs, "GetRows");
            State(p, rs);
            foreach (Arg count in new[] { A.I4(1), A.I4(2), A.I4(10), A.I4(0), A.Str("bad") })
            {
                p.Call(rs, "GetRows", count);
                State(p, rs);
            }
            p.Call(rs, "MoveNext").Get(rs, "Collect", A.I4(0)).Call(rs, "GetRows", A.I4(2));
            State(p, rs);
            p.Get(rs, "Collect", A.I4(0)).Call(rs, "MoveLast").Call(rs, "MoveNext");
            State(p, rs);
            p.Call(rs, "GetRows", A.I4(2));
            State(p, rs);
            p.Call(rs, "MovePrevious").Get(rs, "Collect", A.I4(0)).Call(rs, "Close").Release(rs);
        }
    }

    private static void State(P p, string rs) =>
        p.Get(rs, "BOF").Get(rs, "EOF").Get(rs, "RecordCount");

    private static void Last(P p, Form form, bool named = false)
    {
        Arg[] options =
        [
            A.I2(0), A.I2(1), A.I4(0), A.I4(-1), A.UI1(0), A.UI1(1), A.Bool(false), A.Bool(true),
            A.R4(0), A.R4(0.5f), A.R4(1), A.R8(0), A.R8(-0.5), A.R8(0.75),
            A.Str("0"), A.Str("1"), A.Str("bad"), A.Str(""), A.Str(" 0 "),
        ];
        foreach (int type in Cursors)
        {
            if (named && type == Dao.OpenTable)
                continue;
            string rs = Start(p, type, named);
            if (form == Form.Value)
            {
                Test(p, rs, "MoveLast");
                Test(p, rs, "MoveLast", A.Missing);
            }
            if (form != Form.TypedReference)
            {
                Test(p, rs, "MoveLast", Wrap(A.Empty, form));
                Test(p, rs, "MoveLast", Wrap(A.Null, form));
            }
            foreach (Arg option in options)
                Test(p, rs, "MoveLast", Wrap(option, form));
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Named(P p)
    {
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            string rs = "named" + type;
            p.OpenRs(rs, "db", Table, type);
            foreach (Arg option in new[]
            {
                A.I4(0), A.I4(1), A.Empty, A.Str("0"), A.Str("bad"), A.ByRef(A.I2(0), typed: true),
                A.ByRef(A.R4(0), typed: true), A.ByRef(A.Null), A.ByRef(A.Bool(true), typed: true),
            })
                Test(p, rs, "MoveLast", option);
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void MoveText(P p, bool named = false)
    {
        foreach (int type in Cursors)
        {
            if (named && type == Dao.OpenTable)
                continue;
            string rs = Start(p, type, named);
            foreach (Form form in Enum.GetValues<Form>())
                foreach (string count in new[] { "1", "0", "bad" })
                    Test(p, rs, "Move", Wrap(A.Str(count), form));
            p.Call(rs, "Close").Release(rs);
        }
    }

    private static void Errors(P p)
    {
        foreach (int type in Cursors)
        {
            string rs = Start(p, type);
            p.Call(rs, "MoveLast", A.Bool(true)).Errors()
                .Call(rs, "MoveLast", A.ByRef(A.Null)).Errors()
                .Call(rs, "MoveLast", A.Str("bad")).Errors()
                .Call(rs, "MovePrevious").Call(rs, "GetRows", A.I4(2)).Errors()
                .Get(rs, "BOF").Call(rs, "Close").Release(rs);
        }
    }

    private static string Start(P p, int type, bool named = false)
    {
        string rs = "rs" + type;
        p.OpenRs(rs, "db", named || type == Dao.OpenTable ? Table : Sql, type);
        return rs;
    }

    private static void Test(P p, string rs, string method, params Arg[] args) =>
        p.Call(rs, "MoveFirst").Get(rs, "Collect", A.I4(0))
            .Call(rs, method, args).Get(rs, "Collect", A.I4(0));

    private static Arg Wrap(Arg value, Form form) =>
        form == Form.Value ? value : A.ByRef(value, typed: form == Form.TypedReference);
}
