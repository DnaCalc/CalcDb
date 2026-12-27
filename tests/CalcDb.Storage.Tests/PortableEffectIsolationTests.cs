using System.Text;
using System.Text.RegularExpressions;
using CalcDb.Storage;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Automated regression guard enforcing <c>RQ-PORT-01/effect-isolation</c> (<c>H-05</c>): the eight portable core
/// assemblies (<c>Foundation</c>, <c>Values</c>, <c>Format</c>, <c>Storage</c>, <c>Isam</c>, <c>Catalog</c>,
/// <c>Expressions</c>, <c>Sql</c>) must contain zero direct OS filesystem calls (<c>File.*</c>, <c>Directory.*</c>,
/// <c>FileStream</c>, <c>FileInfo</c>, <c>DirectoryInfo</c>, <c>DriveInfo</c>, <c>FileSystemWatcher</c>,
/// <c>RandomAccess</c>, <c>Path.GetTempFileName</c>) and zero ambient wall-clock reads (<c>DateTime.Now</c>,
/// <c>DateTime.Today</c>, <c>DateTime.UtcNow</c>, <c>DateTimeOffset.Now</c>, <c>DateTimeOffset.UtcNow</c>).
/// </summary>
public sealed partial class PortableEffectIsolationTests
{
    private static readonly string[] PortableCoreProjects =
    [
        "CalcDb.Foundation",
        "CalcDb.Values",
        "CalcDb.Format",
        "CalcDb.Storage",
        "CalcDb.Isam",
        "CalcDb.Catalog",
        "CalcDb.Expressions",
        "CalcDb.Sql",
    ];

    // Matches direct static OS filesystem APIs, OS filesystem types, using-static imports, and ambient wall-clock properties in stripped C# code.
    [GeneratedRegex(
        @"\busing\s+static\s+System\.IO\.(File|Directory)\b"
        + @"|\bSystem\.IO\.(File|Directory)\s*\."
        + @"|\bPath\s*\.\s*GetTempFileName\b"
        + @"|(?<![.\w])File\s*\.\s*(Open|OpenRead|OpenWrite|OpenText|OpenHandle|ReadAllBytes|ReadAllBytesAsync|ReadAllText|ReadAllTextAsync|ReadAllLines|ReadAllLinesAsync|ReadLines|ReadLinesAsync|WriteAllBytes|WriteAllBytesAsync|WriteAllText|WriteAllTextAsync|WriteAllLines|WriteAllLinesAsync|AppendAllText|AppendAllTextAsync|AppendAllLines|AppendAllLinesAsync|AppendText|Create|CreateText|CreateSymbolicLink|Delete|Exists|Copy|Move|Replace|GetAttributes|SetAttributes|GetCreationTime|GetCreationTimeUtc|GetLastAccessTime|GetLastAccessTimeUtc|GetLastWriteTime|GetLastWriteTimeUtc|SetCreationTime|SetCreationTimeUtc|SetLastAccessTime|SetLastAccessTimeUtc|SetLastWriteTime|SetLastWriteTimeUtc|GetUnixFileMode|SetUnixFileMode|ResolveLinkTarget|Encrypt|Decrypt)\b"
        + @"|(?<![.\w])Directory\s*\.\s*(CreateDirectory|CreateSymbolicLink|CreateTempSubdirectory|Delete|EnumerateDirectories|EnumerateFiles|EnumerateFileSystemEntries|Exists|GetCreationTime|GetCreationTimeUtc|GetCurrentDirectory|GetDirectories|GetDirectoryRoot|GetFiles|GetFileSystemEntries|GetLastAccessTime|GetLastAccessTimeUtc|GetLastWriteTime|GetLastWriteTimeUtc|GetLogicalDrives|GetParent|Move|ResolveLinkTarget|SetCreationTime|SetCreationTimeUtc|SetCurrentDirectory|SetLastAccessTime|SetLastAccessTimeUtc|SetLastWriteTime|SetLastWriteTimeUtc)\b"
        + @"|\b(FileStream|FileInfo|DirectoryInfo|DriveInfo|FileSystemWatcher|RandomAccess)\b"
        + @"|\bDateTime(Offset)?\s*\.\s*(Now|Today|UtcNow)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenEffectRegex();

    [Fact]
    public void Portable_core_assemblies_contain_zero_direct_os_filesystem_or_ambient_clock_calls()
    {
        string repoRoot = LocateRepoRoot();
        string srcRoot = Path.Combine(repoRoot, "src");
        Assert.True(Directory.Exists(srcRoot), $"Expected src directory at '{srcRoot}'.");

        var violations = new List<string>();
        int scannedFiles = 0;

        foreach (string project in PortableCoreProjects)
        {
            string projectDir = Path.Combine(srcRoot, project);
            Assert.True(Directory.Exists(projectDir), $"Expected portable project directory '{projectDir}'.");

            foreach (string filePath in Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(repoRoot, filePath);
                if (IsBuildOutputPath(relative))
                {
                    continue;
                }
                scannedFiles++;
                string source = File.ReadAllText(filePath);
                foreach ((int line, string match) in FindViolations(source))
                {
                    violations.Add($"{relative}:{line}: forbidden portable effect '{match}'");
                }
            }
        }

        Assert.True(scannedFiles >= 50, $"Expected to scan portable core C# files, found only {scannedFiles}.");
        Assert.True(
            violations.Count == 0,
            "Direct OS filesystem or ambient clock call(s) found in portable core assemblies (RQ-PORT-01, H-05):"
            + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void Effect_isolation_scanner_detects_real_violations_including_interpolations_and_ignores_comments_and_literals()
    {
        string sample = """"
            // File.ReadAllBytes("ignored.txt"); DateTime.Now;
            /* Directory.CreateDirectory("ignored"); DateTime.Today; new FileStream(); */
            using static System.IO.File;
            class Demo
            {
                public string S1 => "File.Delete(x) DateTime.Now FileStream";
                public string S2 => @"Directory.Exists(x) DateTimeOffset.Now";
                public string S3 => "escaped \" quote DateTime.Today";
                public string S4 => File.Session.Name;
                public string S5 => """
                    File.Delete("ignored-raw.txt")
                    DateTime.Now
                    """;
                public string S6 => $"literal {{DateTime.Now}} live={DateTime.Now:O}";
                public string S7 => $@"bytes={File.ReadAllBytes("a.txt").Length}";
                public string S8 => $"""
                    raw-interp={DateTimeOffset.UtcNow}
                    """;
                public string S9 => $$"""
                    raw-double={DateTime.Today} live={{DateTime.Today}}
                    """;
                public void Bad()
                {
                    var a = File.ReadAllBytes("x");
                    Directory.CreateDirectory("y");
                    using var fs = new FileStream("z", FileMode.Open);
                    var fi = new FileInfo("z");
                    var di = new DirectoryInfo("y");
                    var tmp = Path.GetTempFileName();
                    var ra = typeof(RandomAccess);
                    var t1 = DateTime.Now;
                    var t2 = DateTime.Today;
                    var t3 = DateTimeOffset.Now;
                }
            }
            """";

        List<(int Line, string Match)> hits = FindViolations(sample);
        Assert.Equal(15, hits.Count);
        Assert.Contains(hits, h => h.Match.Contains("using static System.IO.File"));
        Assert.Contains(hits, h => h.Match == "DateTime.Now");
        Assert.Contains(hits, h => h.Match == "DateTimeOffset.UtcNow");
        Assert.Contains(hits, h => h.Match == "DateTime.Today");
        Assert.Contains(hits, h => h.Match.Contains("File.ReadAllBytes"));
        Assert.Contains(hits, h => h.Match.Contains("Directory.CreateDirectory"));
        Assert.Contains(hits, h => h.Match == "FileStream");
        Assert.Contains(hits, h => h.Match == "FileInfo");
        Assert.Contains(hits, h => h.Match == "DirectoryInfo");
        Assert.Contains(hits, h => h.Match.Contains("Path.GetTempFileName"));
        Assert.Contains(hits, h => h.Match == "RandomAccess");
        Assert.Contains(hits, h => h.Match == "DateTimeOffset.Now");
        Assert.DoesNotContain(hits, h => h.Match.Contains("File.Delete"));
        Assert.DoesNotContain(hits, h => h.Match.Contains("Directory.Exists"));
    }

    [Fact]
    public void CrashCutExporter_BuildExportBundle_and_Export_callback_emit_manifest_and_images_without_filesystem_io()
    {
        byte[] baseImage = new byte[4096 * 4];
        byte[] page2 = new byte[4096];
        page2.AsSpan().Fill(0xAB);

        var file = new MemoryDatabaseFile(baseImage, 4096, incarnation: 1);
        var cache = new PageCache(file, 1, 4096, 16);
        cache.NoteExtent(4);
        PrivateOverlay overlay = cache.CreateOverlay(new LockerId(1));
        Assert.True(overlay.Edit(2, new WholePage(page2)).Succeeded);

        using PublicationAttempt attempt = cache.BeginPublication(overlay).Attempt!;
        Assert.True(attempt.Run(file).Succeeded);
        NativeProgram compiled = attempt.Program!;

        CrashCutEnumeration enumeration = CrashCutExporter.Enumerate(
            baseImage,
            compiled,
            new CrashCutModel { AllowWholePageReordering = false });

        CrashCutExportBundle bundle = CrashCutExporter.BuildExportBundle(enumeration, ".accdb");
        Assert.Equal("manifest.json", bundle.ManifestFileName);
        Assert.Equal(enumeration.DistinctArtifacts.Count, bundle.DistinctImageCount);
        Assert.Equal(enumeration.Cuts.Count, bundle.TotalStateCount);
        Assert.Equal(enumeration.DistinctArtifacts.Count, bundle.ImageFiles.Count);
        Assert.Contains("\"distinctImageCount\"", bundle.ManifestJson);

        var written = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        CrashCutExportBundle exported = CrashCutExporter.Export(
            enumeration,
            (fileName, content) => written[fileName] = content.ToArray(),
            ".accdb");

        Assert.Equal(bundle.DistinctImageCount, exported.DistinctImageCount);
        Assert.Equal(bundle.ImageFiles.Count + 1, written.Count);
        Assert.True(written.ContainsKey("manifest.json"));
        Assert.Equal(bundle.ManifestJson, Encoding.UTF8.GetString(written["manifest.json"]));
        foreach (CrashCutExportFile img in bundle.ImageFiles)
        {
            Assert.True(written.TryGetValue(img.FileName, out byte[]? actual));
            Assert.Equal(img.Image.ToArray(), actual);
        }

        attempt.Dispose();
        overlay.Dispose();
    }

    private static List<(int Line, string Match)> FindViolations(string source)
    {
        string stripped = StripCommentsAndLiterals(source);
        var results = new List<(int, string)>();
        string[] lines = stripped.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            foreach (Match m in ForbiddenEffectRegex().Matches(lines[i]))
            {
                results.Add((i + 1, m.Value));
            }
        }
        return results;
    }

    /// <summary>
    /// Strips C# comments and string/char literal text while preserving newlines (for accurate line numbers) and
    /// preserving live C# expressions inside interpolated string holes (<c>$"..."</c>, <c>$@"..."</c>, <c>@$"..."</c>,
    /// and multi-dollar raw interpolated strings <c>$"""..."""</c> / <c>$$"""..."""</c>).
    /// </summary>
    private static string StripCommentsAndLiterals(string source)
    {
        var sb = new StringBuilder(source.Length);
        int i = 0;
        LexCode(source, ref i, sb, stopAtCloseBraceCount: 0, stopAtColon: false);
        return sb.ToString();
    }

    private static void LexCode(string source, ref int i, StringBuilder sb, int stopAtCloseBraceCount, bool stopAtColon)
    {
        int n = source.Length;
        int parenDepth = 0;
        int bracketDepth = 0;
        int braceDepth = 0;

        while (i < n)
        {
            char c = source[i];
            char next = i + 1 < n ? source[i + 1] : '\0';

            if (stopAtCloseBraceCount > 0 && parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
            {
                if (stopAtColon && c == ':')
                {
                    return;
                }
                if (c == '}' && CountRun(source, i, '}') >= stopAtCloseBraceCount)
                {
                    return;
                }
            }

            // Single-line comment
            if (c == '/' && next == '/')
            {
                i += 2;
                while (i < n && source[i] != '\n')
                {
                    i++;
                }
                continue;
            }

            // Block comment (preserve newlines)
            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < n && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    if (source[i] == '\n') sb.Append('\n');
                    i++;
                }
                i = Math.Min(n, i + 2);
                sb.Append(' ');
                continue;
            }

            // Multi-dollar interpolated raw string ($"""...""", $$"""...""", etc.)
            if (c == '$')
            {
                int dollars = CountRun(source, i, '$');
                int afterDollars = i + dollars;
                if (afterDollars + 2 < n && source[afterDollars] == '"' && source[afterDollars + 1] == '"' && source[afterDollars + 2] == '"')
                {
                    int quotes = CountRun(source, afterDollars, '"');
                    i = afterDollars + quotes;
                    LexRawString(source, ref i, sb, quotes, dollars);
                    continue;
                }
                if (dollars == 1 && next == '@' && i + 2 < n && source[i + 2] == '"')
                {
                    i += 3;
                    LexRegularOrVerbatimString(source, ref i, sb, verbatim: true, interpolated: true);
                    continue;
                }
                if (dollars == 1 && next == '"')
                {
                    i += 2;
                    LexRegularOrVerbatimString(source, ref i, sb, verbatim: false, interpolated: true);
                    continue;
                }
            }

            // Verbatim / verbatim-interpolated string (@"..." or @$"...")
            if (c == '@' && next == '$' && i + 2 < n && source[i + 2] == '"')
            {
                i += 3;
                LexRegularOrVerbatimString(source, ref i, sb, verbatim: true, interpolated: true);
                continue;
            }
            if (c == '@' && next == '"')
            {
                i += 2;
                LexRegularOrVerbatimString(source, ref i, sb, verbatim: true, interpolated: false);
                continue;
            }

            // Non-interpolated raw string ("""...""")
            if (c == '"' && next == '"' && i + 2 < n && source[i + 2] == '"')
            {
                int quotes = CountRun(source, i, '"');
                i += quotes;
                LexRawString(source, ref i, sb, quotes, dollarCount: 0);
                continue;
            }

            // Regular string ("...")
            if (c == '"')
            {
                i++;
                LexRegularOrVerbatimString(source, ref i, sb, verbatim: false, interpolated: false);
                continue;
            }

            // Char literal ('...')
            if (c == '\'')
            {
                i++;
                sb.Append(' ');
                while (i < n)
                {
                    if (source[i] == '\\' && i + 1 < n)
                    {
                        i += 2;
                        continue;
                    }
                    if (source[i] == '\'')
                    {
                        i++;
                        break;
                    }
                    if (source[i] == '\n') sb.Append('\n');
                    i++;
                }
                continue;
            }

            if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (c == '[') bracketDepth++;
            else if (c == ']' && bracketDepth > 0) bracketDepth--;
            else if (c == '{') braceDepth++;
            else if (c == '}' && braceDepth > 0) braceDepth--;

            sb.Append(c);
            i++;
        }
    }

    private static void LexRegularOrVerbatimString(string source, ref int i, StringBuilder sb, bool verbatim, bool interpolated)
    {
        int n = source.Length;
        sb.Append(' ');
        while (i < n)
        {
            char c = source[i];
            if (!verbatim && c == '\\' && i + 1 < n)
            {
                i += 2;
                continue;
            }
            if (verbatim && c == '"' && i + 1 < n && source[i + 1] == '"')
            {
                i += 2;
                continue;
            }
            if (c == '"')
            {
                i++;
                sb.Append(' ');
                return;
            }
            if (interpolated && c == '{')
            {
                if (i + 1 < n && source[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }
                i++;
                sb.Append(' ');
                LexCode(source, ref i, sb, stopAtCloseBraceCount: 1, stopAtColon: true);
                sb.Append(' ');
                // Skip optional format specifier ":..." until closing '}'.
                if (i < n && source[i] == ':')
                {
                    i++;
                    while (i < n && source[i] != '}')
                    {
                        if (!verbatim && source[i] == '\\' && i + 1 < n)
                        {
                            i += 2;
                            continue;
                        }
                        if (source[i] == '\n') sb.Append('\n');
                        i++;
                    }
                }
                if (i < n && source[i] == '}')
                {
                    i++;
                }
                continue;
            }
            if (interpolated && c == '}' && i + 1 < n && source[i + 1] == '}')
            {
                i += 2;
                continue;
            }
            if (c == '\n') sb.Append('\n');
            i++;
        }
    }

    private static void LexRawString(string source, ref int i, StringBuilder sb, int quoteCount, int dollarCount)
    {
        int n = source.Length;
        sb.Append(' ');
        while (i < n)
        {
            char c = source[i];
            if (c == '\n')
            {
                sb.Append('\n');
                i++;
                continue;
            }
            if (c == '"')
            {
                int run = CountRun(source, i, '"');
                if (run >= quoteCount)
                {
                    i += run;
                    sb.Append(' ');
                    return;
                }
                i += run;
                continue;
            }
            if (dollarCount > 0 && c == '{')
            {
                int openRun = CountRun(source, i, '{');
                if (openRun == dollarCount)
                {
                    i += openRun;
                    sb.Append(' ');
                    LexCode(source, ref i, sb, stopAtCloseBraceCount: dollarCount, stopAtColon: true);
                    sb.Append(' ');
                    if (i < n && source[i] == ':')
                    {
                        i++;
                        while (i < n)
                        {
                            if (source[i] == '}' && CountRun(source, i, '}') >= dollarCount)
                            {
                                break;
                            }
                            if (source[i] == '\n') sb.Append('\n');
                            i++;
                        }
                    }
                    if (i < n && source[i] == '}' && CountRun(source, i, '}') >= dollarCount)
                    {
                        i += dollarCount;
                    }
                    continue;
                }
                // Extra braces (e.g. openRun > dollarCount): consume non-interpolation prefix or full run if < dollarCount.
                if (openRun < dollarCount)
                {
                    i += openRun;
                    continue;
                }
                // openRun > dollarCount: trailing dollarCount braces start an interpolation hole per C# raw string rules.
                i += openRun - dollarCount;
                continue;
            }
            i++;
        }
    }

    private static int CountRun(string source, int start, char ch)
    {
        int count = 0;
        while (start + count < source.Length && source[start + count] == ch)
        {
            count++;
        }
        return count;
    }

    private static bool IsBuildOutputPath(string relativePath)
    {
        string[] parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (string part in parts)
        {
            if (string.Equals(part, "obj", StringComparison.OrdinalIgnoreCase)
                || string.Equals(part, "bin", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string LocateRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")) && Directory.Exists(Path.Combine(dir, "src")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException($"Could not locate CalcDb repository root above '{AppContext.BaseDirectory}'.");
    }
}
