using CalcDb.Evidence;

namespace CalcDb.Probes;

/// <summary>A book card's probes. Each card lives in its own file under Cards/.</summary>
public interface ICard
{
    IEnumerable<Probe> Probes();
}

/// <summary>
/// <c>calcdb-probes generate [--card ID]</c>: writes every defined probe as
/// <c>probes/&lt;card&gt;/&lt;name&gt;.question.json</c>, resolving named fixtures from <c>probes/fixtures.json</c>.
/// A probe whose fixture is not frozen yet is reported and skipped. Files are rewritten only when their
/// content changes; a changed question has a new key, so it becomes a new job, never a rerun of an old one.
/// <c>calcdb-probes list [--card ID]</c> prints the probes.
/// </summary>
internal static class Program
{
    public static readonly string[] Recipe = ["clearErrorInfoBefore", "excepinfo", "deferredFill", "errorInfo"];

    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (!ProbeGenerator.TryParseArgs(args, out string command, out _, out string? error))
        {
            Console.Error.WriteLine(error);
            Console.Error.WriteLine(ProbeGenerator.Usage);
            return 2;
        }
        if (command == "help")
        {
            Console.Out.WriteLine(ProbeGenerator.Usage);
            return 0;
        }
        string repo = RepositoryRoot();
        return ProbeGenerator.Run(
            args,
            Path.Combine(repo, "probes"),
            Path.Combine(repo, "evidence"),
            AllProbes(),
            Console.Out,
            Console.Error);
    }

    internal static IEnumerable<Probe> AllProbes() =>
        typeof(Program).Assembly.GetTypes()
            .Where(t => typeof(ICard).IsAssignableFrom(t) && t is { IsInterface: false, IsAbstract: false })
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .SelectMany(t => ((ICard)Activator.CreateInstance(t)!).Probes());

    private static string RepositoryRoot()
    {
        for (string? dir = Directory.GetCurrentDirectory(); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Run calcdb-probes inside the CalcDb repository.");
    }
}

/// <summary>
/// CLI runner for <c>calcdb-probes</c> (W-01, R-ORACLE-1): validates verbs and flags, writes validated
/// question files, withdraws stale question files when fixtures are missing or validation fails, and
/// removes unretained orphaned question files within generated cards.
/// </summary>
public static class ProbeGenerator
{
    public const string Usage = "usage: calcdb-probes [generate [--card ID] | list [--card ID] | --help]";
    private const string QuestionSuffix = ".question.json";

    public static bool TryParseArgs(string[] args, out string command, out string? onlyCard, out string? error)
    {
        onlyCard = null;
        error = null;
        if (args.Length == 0)
        {
            command = "generate";
            return true;
        }
        string first = args[0];
        if (first is "--help" or "-h")
        {
            if (args.Length > 1)
            {
                command = "";
                error = $"unexpected argument '{args[1]}' after '{first}'";
                return false;
            }
            command = "help";
            return true;
        }
        if (first is not ("generate" or "list"))
        {
            command = "";
            error = $"unknown command '{first}'";
            return false;
        }
        command = first;
        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--card")
            {
                if (onlyCard is not null)
                {
                    error = "duplicate --card option";
                    return false;
                }
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-'))
                {
                    error = "--card requires a card ID";
                    return false;
                }
                onlyCard = args[++i];
            }
            else if (arg is "--help" or "-h")
            {
                if (onlyCard is not null)
                {
                    error = $"cannot combine --card with '{arg}'";
                    return false;
                }
                if (i + 1 < args.Length)
                {
                    error = $"unexpected argument '{args[i + 1]}' after '{arg}'";
                    return false;
                }
                command = "help";
                return true;
            }
            else
            {
                error = $"unknown option '{arg}'";
                return false;
            }
        }
        return true;
    }

    public static int Run(
        string[] args,
        string probesDir,
        string? evidenceDir,
        IEnumerable<Probe> allProbes,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (!TryParseArgs(args, out string command, out string? onlyCard, out string? error))
        {
            stderr.WriteLine(error);
            stderr.WriteLine(Usage);
            return 2;
        }
        if (command == "help")
        {
            stdout.WriteLine(Usage);
            return 0;
        }

        List<Probe> probes = allProbes.Where(p => onlyCard is null || p.Card == onlyCard).ToList();
        if (onlyCard is not null && probes.Count == 0)
        {
            stderr.WriteLine($"unknown card '{onlyCard}': matched 0 probes");
            return 2;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Probe p in probes)
        {
            if (!names.Add(p.Card + "/" + p.Name))
            {
                stderr.WriteLine($"duplicate probe {p.Card}/{p.Name}");
                return 2;
            }
        }

        if (command == "list")
        {
            foreach (Probe p in probes)
            {
                stdout.WriteLine($"{p.Card}/{p.Name}  [{string.Join(" ", p.Refs)}]");
            }
            return 0;
        }

        IReadOnlyDictionary<string, FixtureInput> fixtures = LoadFixtures(probesDir);
        int written = 0, unchanged = 0, waiting = 0, refused = 0, removed = 0;
        StringComparer probeNameComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var emittedByCard = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (Probe p in probes)
        {
            if (!emittedByCard.TryGetValue(p.Card, out HashSet<string>? cardProbes))
            {
                cardProbes = new HashSet<string>(probeNameComparer);
                emittedByCard[p.Card] = cardProbes;
            }
            cardProbes.Add(p.Name);

            var missing = p.Fixtures.Where(f => !fixtures.ContainsKey(f.Fixture)).Select(f => f.Fixture).ToList();
            if (missing.Count > 0)
            {
                stdout.WriteLine($"waiting {p.Card}/{p.Name}: fixture {string.Join(", ", missing)} not frozen yet");
                waiting++;
                // A file written from an earlier definition no longer matches this probe; retained records keep
                // their own copy of every question, so withdrawing the file loses nothing.
                WithdrawStale(probesDir, p.Card, p.Name, "its fixture changed", stdout);
                continue;
            }

            var builder = new P();
            p.Program(builder);
            var question = new Question
            {
                Probe = p.Card + "/" + p.Name,
                BookRefs = p.Refs,
                Description = p.Description,
                CreatesFixture = p.CreatesFixture ? true : null,
                CallerSurface = "native-idispatch/x64",
                InvokeLcid = p.InvokeLcid,
                ObservationRecipe = p.RecordFileIo ? [.. Program.Recipe, "etwFileIo"] : Program.Recipe,
                Inputs = p.Fixtures.Select(f => fixtures[f.Fixture] with { Role = f.Role }).ToList(),
                Program = builder.Ops,
                DialogPolicy = p.Dialogs.Length == 0 ? null : p.Dialogs,
                Participants = p.Participants.Length == 0 ? null : p.Participants.Select(pt =>
                {
                    var b = new P();
                    pt.Program(b);
                    return new Participant(pt.Name, b.Ops);
                }).ToList(),
            };
            try
            {
                question.Validate();
            }
            catch (EvidenceFormatException ex)
            {
                stderr.WriteLine($"refused {p.Card}/{p.Name}: {ex.Message}");
                refused++;
                WithdrawStale(probesDir, p.Card, p.Name, "validation failed", stdout);
                continue;
            }
            string dir = Path.Combine(probesDir, p.Card);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, p.Name + QuestionSuffix);
            string json = EvidenceJson.Serialize(question);
            if (File.Exists(path) && File.ReadAllText(path) == json)
            {
                unchanged++;
                continue;
            }
            File.WriteAllText(path, json);
            written++;
        }

        foreach ((string card, HashSet<string> emittedNames) in emittedByCard)
        {
            string cardDir = Path.Combine(probesDir, card);
            if (!Directory.Exists(cardDir))
            {
                continue;
            }
            foreach (string file in Directory.EnumerateFiles(cardDir, "*" + QuestionSuffix, SearchOption.TopDirectoryOnly))
            {
                string fileName = Path.GetFileName(file);
                if (fileName.Length <= QuestionSuffix.Length)
                {
                    continue;
                }
                string probeName = fileName[..^QuestionSuffix.Length];
                if (emittedNames.Contains(probeName))
                {
                    continue;
                }
                if (HasRetainedEvidence(evidenceDir, card, probeName))
                {
                    continue;
                }
                File.Delete(file);
                removed++;
                stdout.WriteLine($"removed orphan {card}/{probeName}");
            }
        }

        string removedSuffix = removed > 0 ? $", {removed} orphaned removed" : "";
        stdout.WriteLine($"{written} written, {unchanged} unchanged, {refused} refused, {waiting} waiting for fixtures{removedSuffix}");
        return refused > 0 ? 1 : 0;
    }

    private static void WithdrawStale(string probesDir, string card, string name, string reason, TextWriter stdout)
    {
        string stale = Path.Combine(probesDir, card, name + QuestionSuffix);
        if (File.Exists(stale))
        {
            File.Delete(stale);
            stdout.WriteLine($"withdrew {card}/{name} ({reason})");
        }
    }

    private static bool HasRetainedEvidence(string? evidenceDir, string card, string probeName)
    {
        if (string.IsNullOrEmpty(evidenceDir))
        {
            return false;
        }
        string probeEvidenceDir = Path.Combine(evidenceDir, card, probeName);
        return Directory.Exists(probeEvidenceDir)
            && Directory.EnumerateFiles(probeEvidenceDir, "*.json", SearchOption.TopDirectoryOnly).Any();
    }

    private static IReadOnlyDictionary<string, FixtureInput> LoadFixtures(string probesDir)
    {
        string path = Path.Combine(probesDir, "fixtures.json");
        return File.Exists(path)
            ? EvidenceJson.Read<Dictionary<string, FixtureInput>>(path)
            : new Dictionary<string, FixtureInput>();
    }
}
