namespace CalcDb.Probes.Cards;

/// <summary>R-CAT-1 CAT-IDX, SQL-DDL. Isolate Q142 LongKeys in an
/// empty file, then compare equivalent declarations and signed keys.</summary>
public sealed class RQ143LongUnique : ICard
{
    private const string Exact = "id LONG, k LONG CONSTRAINT UQ_Long UNIQUE";

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            yield return Read("inline", format, Exact);
            yield return Read("anonymous", format, "id LONG, k LONG UNIQUE");
            yield return Read("table", format, "id LONG, k LONG, CONSTRAINT UQ_Long UNIQUE (k)");
            yield return Read("single", format, "k LONG CONSTRAINT UQ_Long UNIQUE");
            yield return Read("insert", format, Exact, insert: true);
            yield return Read("anonymous-single", format, "k LONG UNIQUE");
            yield return Read("single-table", format, "k LONG, CONSTRAINT UQ_Long UNIQUE (k)");
            yield return Read("anonymous-table", format, "id LONG, k LONG, UNIQUE (k)");
            yield return Read("first", format, "k LONG CONSTRAINT UQ_Long UNIQUE, id LONG");
        }
    }

    private static Probe Read(string label, string format, string columns, bool insert = false) =>
        UniqueColumnProbe.Create("r-q143-long-unique", label, format, "LongKeys", columns, "UQ_Long",
            insert ? ["2", "-1", "2", "-1", "Null", "Null", "0", "0"] : null,
            insert ? "Inspect UQ_Long and attempt repeated positive, negative, Null and zero keys. Read back the stored rows."
                : "One CREATE TABLE with a nullable Long UNIQUE and no primary key. Retain all pages before and after the statement and after close.");
}
