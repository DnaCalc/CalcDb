using System.Text.Json;
using CalcDb.Format;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 172 Track 1 (<c>R-SORT-3</c>, <c>W-01</c>): verifies <see cref="NativeImageInspector.VerifyStandalone"/>
/// recognizes ACCDB <c>GermanPhonebook</c> (<c>TextSortOrder(1031, 1, 0)</c>, <c>LocaleTextKeys.GermanPhonebookReserved == 1</c>)
/// as well as all 16 kept European locale databases and all 6 bulk-insert kept snapshots in
/// <c>evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages</c>
/// (<c>c313cd5030.a1</c>) with zero structural findings.
/// </summary>
public sealed class Wave172GermanPhonebookAndBulkInspectorTests
{
    private const string Q96RecordRelativePath =
        "evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages/r-q96-ready-gate.r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages.c313cd5030.a1.json";

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static Dictionary<string, (string Path, byte[] Bytes)> LoadKeptSnapshots(string recordRelativePath)
    {
        string fullPath = Path.Combine(RepoRoot(), recordRelativePath.Replace('/', Path.DirectorySeparatorChar));
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(fullPath));
        var snapshots = new Dictionary<string, (string Path, byte[] Bytes)>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString();
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op)
                && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                string filePath = ev.TryGetProperty("relativePath", out JsonElement pathEl) ? pathEl.GetString() ?? "" : "";
                byte[] image = Convert.FromHexString(bytesEl.GetString()!);
                snapshots[currentLabel] = (filePath, image);
                currentLabel = null;
            }
        }
        return snapshots;
    }

    [Fact]
    public void VerifyStandalone_accepts_GermanPhonebook_accdb_and_all_16_kept_locale_databases_with_zero_findings()
    {
        Dictionary<string, (string Path, byte[] Bytes)> snapshots = LoadKeptSnapshots(Q96RecordRelativePath);

        // Verify GermanPhonebook (1031/1/0) snapshot explicitly first.
        Assert.True(snapshots.TryGetValue("after-de-phone-accdb", out (string Path, byte[] Bytes) dePhone));
        Assert.EndsWith("q96-p3-de-phone-accdb.accdb", dePhone.Path, StringComparison.OrdinalIgnoreCase);

        NativeImageReport dePhoneReport = NativeImageInspector.VerifyStandalone(dePhone.Bytes, FormatDescriptor.Jet4Family, NativeImageInspectionOptions.Strict);
        Assert.Equal(new TextSortOrder(LocaleTextKeys.GermanId, LocaleTextKeys.GermanPhonebookReserved, 0), dePhoneReport.SortOrder);
        Assert.True(dePhoneReport.IsValid, string.Join("; ", dePhoneReport.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}")));
        Assert.Empty(dePhoneReport.Findings);

        // All 16 kept European locale databases in c313cd5030.a1 (after-* labels) must verify cleanly with 0 findings.
        List<KeyValuePair<string, (string Path, byte[] Bytes)>> localeSnapshots =
            [.. snapshots.Where(kv => kv.Key.StartsWith("after-", StringComparison.Ordinal))];
        Assert.Equal(16, localeSnapshots.Count);

        foreach ((string label, (string path, byte[] bytes)) in localeSnapshots)
        {
            NativeImageReport report = NativeImageInspector.VerifyStandalone(bytes, FormatDescriptor.Jet4Family, NativeImageInspectionOptions.Strict);
            Assert.True(
                report.IsValid,
                $"{label} ({path}) had {report.Findings.Count} finding(s): " +
                string.Join("; ", report.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}")));
            Assert.Empty(report.Findings);
        }
    }

    [Fact]
    public void VerifyStandalone_accepts_all_6_r_q96_bulk_insert_kept_snapshots_with_zero_findings()
    {
        Dictionary<string, (string Path, byte[] Bytes)> snapshots = LoadKeptSnapshots(Q96RecordRelativePath);
        string[] bulkLabels =
        [
            "bulk-accdb-before-fresh-ix",
            "bulk-accdb-after-fresh-ix",
            "bulk-accdb-after-incr-ix",
            "bulk-mdb-before-fresh-ix",
            "bulk-mdb-after-fresh-ix",
            "bulk-mdb-after-incr-ix",
        ];

        foreach (string label in bulkLabels)
        {
            Assert.True(snapshots.TryGetValue(label, out (string Path, byte[] Bytes) snap), $"Missing snapshot '{label}'");
            NativeImageReport report = NativeImageInspector.VerifyStandalone(snap.Bytes, FormatDescriptor.Jet4Family, NativeImageInspectionOptions.Strict);
            Assert.True(
                report.IsValid,
                $"{label} ({snap.Path}) had {report.Findings.Count} finding(s): " +
                string.Join("; ", report.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}")));
            Assert.Empty(report.Findings);
        }
    }
}
