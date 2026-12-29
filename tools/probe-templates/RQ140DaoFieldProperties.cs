namespace CalcDb.Probes.Cards;

/// <summary>R-DAO-1 DAO-PROP, R-CURSOR-1 CUR-PROV. Compare the same
/// Field.Properties inventory on the Q120 projections, including the
/// default writable Jet 4 snapshot and the forward-only cursor.</summary>
public sealed class RQ140DaoFieldProperties : ICard
{
    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        foreach (bool readOnly in new[] { true, false })
        {
            string fixture = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string suffix = (readOnly ? "read-" : "write-") + format;
            yield return new Probe("r-q140-dao-field-properties", "precision-" + suffix,
                ["R-DAO-1", "DAO-PROP", "R-CURSOR-1", "CUR-PROV"],
                "Read Precision and Scale by name before and after Field.Value, then compare direct members. Vary only the aggregate.",
                p => Precision(p, readOnly)) { Fixtures = [("main", fixture)] };
            (string Sql, int Width)[] longs =
            [
                ("SELECT Count(N) AS X FROM T", 1), ("SELECT Sum(N) AS X FROM T", 1),
                ("SELECT ID FROM T WHERE ID = 1", 1),
            ];
            (string Sql, int Width)[] fields = [("SELECT ID, S AS Title, N FROM T", 3)];
            (string Sql, int Width)[] computed = [("SELECT N + 1 AS NextN, ID + N AS SumTwo, S & 'x' AS JoinedText FROM T", 3)];
            (string Sql, int Width)[] summary = [("SELECT N, Count(*) AS C FROM T GROUP BY N", 2), ("SELECT Count(*) AS C FROM T", 1)];
            (string Sql, int Width)[] union =
            [
                ("SELECT S FROM T UNION SELECT V FROM PA", 1),
                ("SELECT ID FROM (SELECT ID FROM T UNION ALL SELECT ID FROM PA) AS U", 1),
                ("SELECT S FROM (SELECT ID, S FROM T) AS Q", 1),
            ];
            yield return Read("long-" + suffix, fixture, readOnly,
                "Compare complete inventories for Count and Sum over Long with a filtered Long field.",
                longs);
            yield return Read("base-" + suffix, fixture, readOnly,
                "Compare Long, aliased Text and nullable numeric fields in each cursor type.",
                fields);
            yield return Read("computed-" + suffix, fixture, readOnly,
                "Vary one and two source columns in computed fields from the same table.",
                computed);
            yield return Read("summary-" + suffix, fixture, readOnly,
                "Compare a grouping key and count with a count over the whole table.",
                summary);
            yield return Read("union-" + suffix, fixture, readOnly,
                "Compare a Text union and a derived Long union with a pass-through column.",
                union);
            yield return Read("direct-" + suffix, fixture, readOnly,
                "Compare direct Field getters with the five inventories on the same projections, before reading Value.",
                [.. longs, .. fields, .. computed, .. summary, .. union], direct: true);
        }
    }

    private static void Precision(P p, bool readOnly)
    {
        p.Files("before").Create().Modules("after-create").OpenDb(readOnly: readOnly);
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
        foreach (string aggregate in new[] { "Count(*)", "Count(N)", "Sum(N)" })
        {
            p.OpenRs("rs", "db", $"SELECT {aggregate} AS X FROM T", type)
                .GetBind("fs", "rs", "Fields").Item("f", "fs", A.I4(0)).GetBind("ps", "f", "Properties");
            ReadPair();
            p.Get("f", "Value");
            ReadPair();
            p.Get("f", "Precision").Get("f", "Scale").Release("ps").Release("f").Release("fs")
                .Call("rs", "Close").Release("rs");
        }
        p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");

        void ReadPair()
        {
            foreach (string name in new[] { "Precision", "Scale" })
                p.Item("pr", "ps", A.Str(name)).Get("pr", "Value").Release("pr");
        }
    }

    private static Probe Read(string name, string fixture, bool readOnly, string description,
        (string Sql, int Width)[] queries, bool direct = false) =>
        new("r-q140-dao-field-properties", name, ["R-DAO-1", "DAO-PROP", "R-CURSOR-1", "CUR-PROV"], description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb(readOnly: readOnly);
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot, Dao.OpenForwardOnly })
            foreach (var (sql, width) in queries)
            {
                p.OpenRs("rs", "db", sql, type).Get("rs", "Type").GetBind("fs", "rs", "Fields").Get("fs", "Count");
                for (int i = 0; i < width; i++)
                {
                    p.Item("f", "fs", A.I4(i)).Get("f", "Name");
                    if (direct)
                    {
                        p.Get("f", "Attributes").Get("f", "CollatingOrder").Get("f", "Type").Get("f", "Size")
                            .Get("f", "SourceField").Get("f", "SourceTable").Get("f", "DataUpdatable")
                            .Get("f", "Required").Get("f", "FieldSize").Release("f");
                        continue;
                    }
                    p.GetBind("ps", "f", "Properties").Get("ps", "Count")
                        .Each("ps", "pr", 40, b => b.Get("pr", "Name").Get("pr", "Type").Get("pr", "Value"))
                        .Item("byName", "ps", A.Str("precision")).Get("byName", "Value").Release("byName")
                        .Item("absent", "ps", A.Str("DecimalPlaces")).Release("ps").Release("f");
                }
                p.Release("fs").Call("rs", "Close").Release("rs");
            }
            p.Call("db", "Close").Release("db").Release("eng").Files("after", true).Modules("end");
        }) { Fixtures = [("main", fixture)] };
}
