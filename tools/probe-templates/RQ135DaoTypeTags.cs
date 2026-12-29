namespace CalcDb.Probes.Cards;

/// <summary>R-EXPR-1. Distinguish parameter assignment, readback,
/// projection and inner expression tags. Keep literal bytes separate
/// from array parameters and physical Binary, VarBinary or OLE values.</summary>
public sealed class RQ135DaoTypeTags : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("declared-empty", format,
                "Compare a declared zero-length Binary and LongBinary with Null, and an untouched parameter.", p =>
                {
                    foreach (string kind in new[] { "binary", "longbinary" })
                        foreach (Arg? value in new Arg?[] { A.Bytes(), A.Null, null })
                            Parameter(p, kind, value);
                });
            yield return Read("declared-reuse", format,
                "Project a declared parameter alone. Reassign it after a one-byte value and compare both cursor kinds.", Reuse);
            yield return Read("stored", format,
                "Read stored Byte and YesNo beside the projected type codes and names. Compare Byte conversion with a Byte field and a Null.", Stored);
            yield return Read("binary", format,
                "Compare ID and bytes of Binary, VarBinary and OLE fields with VarType and TypeName of the same expression.",
                p =>
                {
                    foreach (string field in new[] { "BN", "VB", "OL" })
                        Rows(p, $"SELECT ID, [{field}], VarType([{field}]) AS VT, TypeName([{field}]) AS TN FROM AllTypes ORDER BY ID");
                });
            yield return Read("converted", format,
                "Compare a one-byte hex literal, StrConv in each Unicode direction and a conversion in an IIf arm.",
                p =>
                {
                    foreach (string expression in new[] { "0xFF", "StrConv('A', 128)", "StrConv('A', 64)", "IIf(True, 0xFF, Null)" })
                        Rows(p, $"SELECT {expression} AS X, VarType({expression}) AS VT, TypeName({expression}) AS TN FROM AllTypes WHERE ID = 1");
                });
            yield return Read("logical", format,
                "Compare declared Bit assignments with the stored YesNo result. Include Null, Empty and an untouched parameter.",
                p =>
                {
                    foreach (Arg? value in new Arg?[] { A.Bool(true), A.Bool(false), A.I4(1), A.Null, A.Empty, null })
                        Parameter(p, "bit", value);
                });
            yield return Read("dates", format,
                "Compare declared DateTime assignments before, on and after serial zero with and without a time part.",
                p =>
                {
                    foreach (Arg? value in new Arg?[] { A.Date(-1.25), A.Date(0), A.Date(1), A.Date(45678.5), A.Null, A.Empty, null })
                        Parameter(p, "datetime", value);
                });
            foreach (string kind in new[] { "implicit", "byte", "long" })
            {
                yield return Read(kind, format,
                    $"Compare {kind} parameter assignment, DAO Value and projected tags for Byte, Integer and Null. Vary Empty and untouched separately.", p =>
                    {
                        foreach (Arg? value in new Arg?[] { A.UI1(7), A.UI1(0), A.UI1(255), A.I2(7), A.I4(7), A.Null, A.Empty, null })
                            Parameter(p, kind, value);
                    });
            }
            foreach (string kind in new[] { "implicit", "binary", "longbinary" })
            {
                yield return Read("width-" + kind, format,
                    $"Compare {kind} array inputs of one to eight bytes. Vary odd lengths, case, embedded zeros and UTF-16 content.",
                    p =>
                    {
                        foreach (Arg bytes in new[]
                        {
                            A.Bytes(0), A.Bytes(65), A.Bytes(128), A.Bytes(65, 0), A.Bytes(65, 66), A.Bytes(65, 66, 67),
                            A.Bytes(65, 0, 66, 0), A.Bytes(65, 66, 67, 68, 69), A.Bytes(97, 0, 98, 0, 99, 0, 100, 0),
                        })
                            Parameter(p, kind, bytes);
                    });
                yield return Read("array-" + kind, format,
                    $"Assign one byte (FF) and several bytes to a {kind} parameter. Compare DAO Value with its projection and type tags.", p =>
                    {
                        Parameter(p, kind, A.Bytes(255));
                        Parameter(p, kind, A.Bytes(0, 1, 2, 255));
                    });
            }
        }
    }

    private static Probe Read(string name, string format, string description, Action<P> run) =>
        new("r-q135-dao-type-tags", name + "-" + format,
            ["R-EXPR-1", "EXPR-EVAL", "R-DAO-1", "DAO-QUERY", "R-PAR-1", "R-SQL-3", "SQL-META"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", "r-q54-src-" + format)] };

    private static void Stored(P p)
    {
        Rows(p, "SELECT ID, B, VarType(B) AS VT, TypeName(B) AS TN, Y, VarType(Y) AS YT, TypeName(Y) AS YN FROM AllTypes ORDER BY ID");
        Rows(p, "SELECT CByte(7) AS X, VarType(CByte(7)) AS VT, TypeName(CByte(7)) AS TN, VarType(Null) AS NT, TypeName(Null) AS NN FROM AllTypes WHERE ID = 1");
        Rows(p, "SELECT ID, B, VarType(IIf(True,B,Null)) AS VT, TypeName(IIf(True,B,Null)) AS TN FROM AllTypes ORDER BY ID");
    }

    private static void Rows(P p, string sql) =>
        p.OpenRs("rs", "db", sql, Dao.OpenSnapshot).Call("rs", "GetRows", A.I4(10))
            .Get("rs", "EOF").Call("rs", "Close").Release("rs");

    private static void Reuse(P p)
    {
        foreach (string kind in new[] { "binary", "longbinary" })
        {
            string sql = $"PARAMETERS p {kind}; SELECT [p] AS X FROM AllTypes WHERE ID = 1";
            p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(sql))
                .GetBind("ps", "q", "Parameters").Item("pm", "ps", A.Str("p")).Get("pm", "Type");
            foreach (Arg bytes in new[] { A.Bytes(97, 98), A.Bytes(255), A.Bytes(1, 2, 3), A.Bytes(), A.Bytes(0), A.Null })
            {
                p.Put("pm", "Value", bytes).Get("pm", "Value");
                foreach (int type in new[] { Dao.OpenSnapshot, Dao.OpenDynaset })
                    p.CallBind("rs", "q", "OpenRecordset", A.I4(type)).Call("rs", "GetRows", A.I4(1))
                        .Call("rs", "Close").Release("rs");
            }
            p.Release("pm").Release("ps").Call("q", "Close").Release("q");
        }
    }

    private static void Parameter(P p, string kind, Arg? value)
    {
        string declaration = kind == "implicit" ? "" : $"PARAMETERS p {kind}; ";
        const string statement = "SELECT [p] AS X, VarType([p]) AS VT, TypeName([p]) AS TN FROM AllTypes WHERE ID = 1";
        p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(declaration + statement))
            .GetBind("ps", "q", "Parameters").Get("ps", "Count")
            .Item("pm", "ps", A.Str("p")).Get("pm", "Type");
        if (value is not null)
            p.Put("pm", "Value", value);
        p.Get("pm", "Value").CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
            .Call("rs", "GetRows", A.I4(1)).Call("rs", "Close").Release("rs")
            .Release("pm").Release("ps").Call("q", "Close").Release("q");
    }
}
