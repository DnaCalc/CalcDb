namespace CalcDb.Probes.Cards;

/// <summary>R-PAR-1 and R-EXPR-1. Q135 width-binary and width-longbinary
/// used fresh QueryDefs. Reuse a declared parameter across a one-byte
/// assignment and a second, distinct eight-byte value with the tags in SQL.</summary>
public sealed class RQ149DeclaredReuse : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            foreach (string kind in new[] { "binary", "longbinary" })
            {
                yield return new Probe("r-q149-declared-reuse", kind + "-" + format,
                    ["R-PAR-1", "R-EXPR-1", "EXPR-EVAL", "R-DAO-1", "DAO-QUERY", "R-SQL-3", "SQL-META"],
                    $"Reuse a declared {kind} parameter across eight bytes, FF and the eight Q135 bytes. Compare Value before and after each snapshot with the projection, VarType and TypeName.",
                    p => Run(p, kind)) { Fixtures = [("main", "r-q54-src-" + format)] };
            }
        }
    }

    private static void Run(P p, string kind)
    {
        p.Files("before").Create().Modules("after-create").OpenDb();
        Pages("opened");
        string sql = $"PARAMETERS p {kind}; SELECT [p] AS X, VarType([p]) AS VT, TypeName([p]) AS TN FROM AllTypes WHERE ID = 1";
        p.CallBind("q", "db", "CreateQueryDef", A.Str(""), A.Str(sql))
            .GetBind("ps", "q", "Parameters").Get("ps", "Count")
            .Item("pm", "ps", A.Str("p")).Get("pm", "Type");
        // A different first projection distinguishes recovery from stale data.
        Snapshot("first", A.Bytes(0, 128, 1, 255, 127, 0, 170, 85));
        Snapshot("one", A.Bytes(255));
        Snapshot("reassigned", A.Bytes(97, 0, 98, 0, 99, 0, 100, 0));
        p.Release("pm").Release("ps").Call("q", "Close").Release("q")
            .Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");

        void Snapshot(string name, Arg bytes)
        {
            p.Put("pm", "Value", bytes).Get("pm", "Value")
                .CallBind("rs", "q", "OpenRecordset", A.I4(Dao.OpenSnapshot))
                .Call("rs", "GetRows", A.I4(1)).Call("rs", "Close").Release("rs")
                .Get("pm", "Value");
            Pages(name);
        }

        void Pages(string name) =>
            p.FilePages(name).NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
                .NativeRead("pages", 0, 524288, keep: true).NativeClose("pages");
    }
}
