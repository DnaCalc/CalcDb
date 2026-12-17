using System.Globalization;
using System.Text;
using CalcDb.Corpus;
using CalcDb.Evidence;

namespace CalcDb.Oracle.Runner;

/// <summary>
/// <c>inspect-image (--attempt ID --file NAME | --path FILE) [--strict-row-count]</c>: runs II-15 §14 4-view standalone structural
/// verification (<see cref="NativeImageInspector.VerifyStandalone"/>) on an <c>.mdb</c> or <c>.accdb</c> file,
/// reporting catalog/schema, row counts, B-tree index integrity, page allocation ownership, and header invariants.
/// </summary>
internal static class InspectImageCommand
{
    private static readonly string[] AttemptFolders = ["inputs", "work", "artifacts"];

    public static int Run(JobStore store, Options options)
    {
        string? path = options.Get("path");
        string label;
        IReadOnlyList<string>? tracePasswords = null;
        if (path is not null)
        {
            label = path;
        }
        else
        {
            string attempt = options.Require("attempt");
            string name = options.Require("file");
            string dir = store.AttemptDirectory(attempt);
            string[] candidates = [.. AttemptFolders.Select(f => Path.Combine(dir, f)).Where(Directory.Exists)
                .SelectMany(f => Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories)).Order(StringComparer.Ordinal)];
            string[] matches = [.. candidates.Where(c => string.Equals(Path.GetFileName(c), name, StringComparison.OrdinalIgnoreCase))];
            if (matches.Length != 1)
            {
                Console.Error.WriteLine(matches.Length == 0 ? $"no file '{name}' in attempt {attempt}; candidates:" : $"'{name}' is ambiguous in attempt {attempt}:");
                foreach (string c in matches.Length == 0 ? candidates : matches)
                {
                    Console.Error.WriteLine($"  {Path.GetRelativePath(dir, c).Replace('\\', '/')} ({new FileInfo(c).Length} bytes)");
                }
                return 1;
            }
            path = matches[0];
            label = $"{attempt}/{Path.GetRelativePath(dir, path).Replace('\\', '/')}";
            tracePasswords = VerifyAceCommand.ReadAttemptTracePasswords(store, attempt);
        }

        byte[] bytes = File.ReadAllBytes(path);
        var inspectionOptions = new NativeImageInspectionOptions(
            RequireExactTableDefRowCount: options.Has("strict-row-count"),
            Passwords: tracePasswords is { Count: > 0 } ? tracePasswords : null);
        NativeImageReport report = NativeImageInspector.VerifyStandalone(bytes, options: inspectionOptions);
        Console.Write(Render(report, label));
        return report.IsValid ? 0 : 1;
    }

    public static string Render(NativeImageReport report, string label)
    {
        var sb = new StringBuilder();
        string profileName = report.Profile?.Format.ToString() ?? $"refused({report.ProfileRefusal})";
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{label}: {profileName} length={report.Length} pages={report.PageCount} tables={report.UserTables.Count} queries={report.Queries.Count} relations={report.Relationships.Count} findings={report.Findings.Count} valid={report.IsValid}"));

        foreach (InspectedTable table in report.UserTables)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  table {table.Entry.Name}: rows={table.Rows.Count} cols={table.Definition.Columns.Count} indexes={table.Definition.LogicalIndexes.Count}"));
        }
        foreach (string note in report.Notes)
        {
            sb.AppendLine($"  [Note] {note}");
        }
        foreach (StructuralFinding f in report.Findings)
        {
            string detail = f.Expected is not null || f.Actual is not null
                ? $" (expected={f.Expected ?? "-"}, actual={f.Actual ?? "-"})"
                : "";
            sb.AppendLine($"  [{f.Severity}] {f.View}/{f.Code} at {f.Path}: {f.Message}{detail}");
        }
        return sb.ToString();
    }
}
