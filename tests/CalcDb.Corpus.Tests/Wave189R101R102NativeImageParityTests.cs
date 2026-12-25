using System.Text.Json;
using CalcDb.Format;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 189 Track 1 (<c>R-SORT-3</c>, <c>R-FMT-2</c>, <c>R-ENC-1</c>, <c>R-REBUILD-1</c>):
/// verifies <see cref="NativeImageInspector.VerifyStandalone"/> across all 39 kept ACE 16 snapshots in:
/// <list type="bullet">
/// <item><c>evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb</c> (<c>6c8cade405.a1</c>, 22 snapshots: 20 valid-locale DBs with 0 findings + 2 <c>0xFFFF</c> sentinel DBs cleanly Unresolved)</item>
/// <item><c>evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb</c> (<c>ac0e9be10d.a1</c>, 3 snapshots with 0 findings)</item>
/// <item><c>evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb</c> (<c>7874121c9e.a1</c>, 14 snapshots with 0 findings)</item>
/// </list>
/// </summary>
public sealed class Wave189R101R102NativeImageParityTests
{
    private const string R101LocalesRelPath =
        "evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb/r-q101-ready-gate.sort-remaining-locales-and-collations-accdb-mdb.6c8cade405.a1.json";

    private const string R101OleRelPath =
        "evidence/r-q101-ready-gate/ado-appendchunk-and-binary-cursor-accdb/r-q101-ready-gate.ado-appendchunk-and-binary-cursor-accdb.ac0e9be10d.a1.json";

    private const string R102PwdFragRelPath =
        "evidence/r-q102-ready-gate/pwd-newpassword-and-compact-fragmented-accdb-mdb/r-q102-ready-gate.pwd-newpassword-and-compact-fragmented-accdb-mdb.7874121c9e.a1.json";

    [Fact]
    public void VerifyStandalone_accepts_all_20_valid_r_q101_remaining_locale_snapshots_with_zero_findings_and_keeps_ffff_unresolved()
    {
        Dictionary<string, (string Path, byte[] Bytes)> snapshots = LoadKeptSnapshots(R101LocalesRelPath);
        Assert.Equal(22, snapshots.Count);

        foreach ((string label, (string path, byte[] bytes)) in snapshots)
        {
            NativeImageReport report = NativeImageInspector.VerifyStandalone(bytes, FormatDescriptor.Jet4Family, NativeImageInspectionOptions.Strict);
            if (label is "after-bad-ffff-accdb" or "after-bad-ffff-mdb")
            {
                Assert.DoesNotContain(report.Findings, f => f.Severity == StructuralSeverity.Fault);
                Assert.Contains(report.Findings, f => f.Severity == StructuralSeverity.Unresolved && f.Code == "NotModelled.SortOrder");
                continue;
            }
            Assert.True(
                report.IsValid && report.Findings.Count == 0,
                $"{label} ({path}) had {report.Findings.Count} finding(s): " +
                string.Join("; ", report.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}")));
        }
    }

    [Fact]
    public void VerifyStandalone_accepts_all_3_r_q101_ado_binary_and_0byte_ole_snapshots_with_zero_findings()
    {
        Dictionary<string, (string Path, byte[] Bytes)> snapshots = LoadKeptSnapshots(R101OleRelPath);
        Assert.Equal(3, snapshots.Count);

        foreach ((string label, (string path, byte[] bytes)) in snapshots)
        {
            NativeImageReport report = NativeImageInspector.VerifyStandalone(bytes, FormatDescriptor.Jet4Family, NativeImageInspectionOptions.Strict);
            Assert.True(
                report.IsValid && report.Findings.Count == 0,
                $"{label} ({path}) had {report.Findings.Count} finding(s): " +
                string.Join("; ", report.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}")));
        }
    }

    [Fact]
    public void VerifyStandalone_accepts_all_14_r_q102_password_and_fragmented_compact_snapshots_with_zero_findings()
    {
        Dictionary<string, (string Path, byte[] Bytes)> snapshots = LoadKeptSnapshots(R102PwdFragRelPath);
        Assert.Equal(14, snapshots.Count);

        NativeImageInspectionOptions opts = NativeImageInspectionOptions.Strict with
        {
            Passwords = ["12345678901234567890", "pw1", "pw2"],
        };

        foreach ((string label, (string path, byte[] bytes)) in snapshots)
        {
            NativeImageReport report = NativeImageInspector.VerifyStandalone(bytes, FormatDescriptor.Jet4Family, opts);
            Assert.True(
                report.IsValid && report.Findings.Count == 0,
                $"{label} ({path}) had {report.Findings.Count} finding(s): " +
                string.Join("; ", report.Findings.Select(f => $"{f.Severity}:{f.Code}@{f.Path}: {f.Message}")));
        }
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
}
