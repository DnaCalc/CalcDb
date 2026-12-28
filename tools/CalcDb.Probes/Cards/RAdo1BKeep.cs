using CalcDb.Evidence;

namespace CalcDb.Probes.Cards;

/// <summary>
/// Phase B Batch 5A (<c>R-ADO-1</c>, <c>R-ORACLE-1</c>, <c>W-09</c>): keep-pages recapture of the 22 mutating
/// <c>r-ado-1b</c> probes whose original <c>after-close</c> <c>observeFiles</c> did not keep the post-close
/// database image bytes (so <c>calls.structural@2</c> previously classified them as <c>valid-standalone</c> /
/// <c>oracle bytes not retained</c>). Historical <c>probes/r-ado-1b/</c> and <c>evidence/r-ado-1b/</c> records
/// stay untouched to preserve question-key and baseline provenance; this companion card runs the exact same
/// operation programs with <c>observeFiles("after-close") { Keep = true, PageSize = 4096 }</c> followed
/// immediately by a full-file <c>nativeRead(0, 524288, keep: true)</c> so <c>calls.structural@2</c> compares
/// full byte-verified pre/post database images (pre-image from frozen fixture <c>r-ado-1b-main.accdb</c> in
/// <c>evidence/artifacts/</c>, post-image reconstructed from the paired kept <c>nativeRead</c>).
/// </summary>
public sealed class RAdo1BKeep : ICard
{
    private const string Card = "r-ado-1b-keep";
    private const int FullReadBytes = 524288;

    /// <summary>
    /// Every mutating <c>r-ado-1b</c> probe whose original <c>after-close</c> <c>inputs/r-ado-1b-main.accdb</c>
    /// SHA-256 differs from the frozen input fixture and was not retained in <c>evidence/artifacts/</c>
    /// (the 17 <c>valid-standalone</c> probes in <c>compare-baseline-structural.tsv</c>, the 2 mutating
    /// <c>persist-reconnect-*</c> probes, plus the 3 other mutating probes <c>batch-scope-group</c>,
    /// <c>errors-lock-timeout</c>, and <c>values-client-batch</c>).
    /// </summary>
    private static readonly HashSet<string> MutatingProbeNames = new(StringComparer.Ordinal)
    {
        "batch-conflict-delete",
        "batch-conflict-first",
        "batch-conflict-middle",
        "batch-fk-failure",
        "batch-mixed-generated",
        "batch-resubmit",
        "batch-scope-group",
        "batch-update-criteria",
        "batch-update-resync",
        "cmd-execute-args",
        "edit-pending-ops",
        "edit-update-args",
        "errors-by-route",
        "errors-lock-timeout",
        "persist-reconnect-adtg",
        "persist-reconnect-xml",
        "rs-cache-same-connection",
        "txn-client-cache-rollback",
        "txn-nesting-three",
        "values-client-batch",
        "values-keyset-conflict",
        "view-filter-constants",
    };

    public IEnumerable<Probe> Probes()
    {
        foreach (Probe source in new RAdo1B().Probes())
        {
            if (!MutatingProbeNames.Contains(source.Name))
            {
                continue;
            }
            yield return source with
            {
                Card = Card,
                Refs = [.. source.Refs.Concat(["R-ORACLE-1"]).Distinct(StringComparer.Ordinal)],
                Description = $"Keep-pages recapture of r-ado-1b/{source.Name} (observeFiles after-close keep:true + full nativeRead keep:true for calls.structural@2). {source.Description}",
                Program = p =>
                {
                    source.Program(p);
                    if (p.Ops.Count == 0 || p.Ops[^1] is not ObserveFiles { Label: "after-close" } last)
                    {
                        throw new InvalidOperationException($"Expected r-ado-1b/{source.Name} to end with observeFiles('after-close').");
                    }
                    p.Ops[^1] = last with { Keep = true, PageSize = 4096 };
                    p.NativeOpen("hPost", "input:main", Win.GenericRead, Win.ShareAll, Win.OpenExisting)
                        .NativeRead("hPost", 0, FullReadBytes, keep: true)
                        .NativeClose("hPost");
                },
            };
        }
    }
}
