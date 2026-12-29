using System.Reflection;
using System.Text.RegularExpressions;

namespace CalcDb.Sql.Tests;

internal sealed record AcceptedDifferenceEntry(
    string Id,
    string TestTypeName,
    string TestMethodName,
    string OwnerApprovedOn,
    string BookRef,
    string ProposalAnchor,
    string SealedOracleRecord,
    string[] RelievedNotModelledNames,
    string Justification);

internal static class AcceptedDifferenceRegistry
{
    private const string DriftClass = "CalcDb.Sql.Tests.Wave220Rc66AcceptedDriftTests";
    private const string AccdbRecord =
        "evidence/r-q123-rc66-accepted-drift/rc66-accepted-drift-accdb/r-q123-rc66-accepted-drift.rc66-accepted-drift-accdb.f3c9872cd8.a1.json";
    private const string MdbRecord =
        "evidence/r-q123-rc66-accepted-drift/rc66-accepted-drift-mdb/r-q123-rc66-accepted-drift.rc66-accepted-drift-mdb.f0ff317e1e.a1.json";

    public static IReadOnlyList<AcceptedDifferenceEntry> Entries { get; } =
    [
        new(
            Id: "RC66-AD-05",
            TestTypeName: DriftClass,
            TestMethodName: nameof(Wave220Rc66AcceptedDriftTests.RC66_AD_05_Derived_order_by_float_cancellation_differs_from_ACE_elision),
            OwnerApprovedOn: "2026-12-29",
            BookRef: "Book v1.3 RC-66 / II-11 & A-03",
            ProposalAnchor: "**`RC66-AD-05`**",
            SealedOracleRecord: AccdbRecord,
            RelievedNotModelledNames: ["NotModelled.FeedOrderDerived"],
            Justification:
                "ACE 16 elides ORDER BY Seq ASC/DESC on a filtered derived subquery (Q3a/Q3b -> Grp 1=1.0, Grp 2=0.0 in both ACCDB and MDB), " +
                "whereas CalcDb honors derived ORDER BY when WHERE is present (Q3a -> Grp 1=0.0, Grp 2=1.0). Exact group keys and dyadic control Grp 3=5111111110.0 match bit-for-bit."),
        new(
            Id: "RC66-AD-01",
            TestTypeName: DriftClass,
            TestMethodName: nameof(Wave220Rc66AcceptedDriftTests.RC66_AD_01_Joined_order_by_ties_differs_from_ACE_unstable_quicksort),
            OwnerApprovedOn: "2026-12-29",
            BookRef: "Book v1.3 RC-66 / II-11 & A-03",
            ProposalAnchor: "**`RC66-AD-01`**",
            SealedOracleRecord: AccdbRecord,
            RelievedNotModelledNames: ["NotModelled.RowOrder"],
            Justification:
                "On Q4 Snapshot CalcDb preserves the recorded r-par-1 ApplyAceQuicksort sequence; on Q4 Dynaset ACE 16's unstable quicksort scrambles tied rows within ORDER BY D.Bucket ASC across GId/FId, whereas CalcDb emits a deterministic order preserving exact 60-row multiset equality and monotonic Bucket ASC (18 zeros, 21 ones, 21 twos)."),
        new(
            Id: "RC66-AD-07",
            TestTypeName: DriftClass,
            TestMethodName: nameof(Wave220Rc66AcceptedDriftTests.RC66_AD_07_Joined_representative_spelling_invariants_against_ACE),
            OwnerApprovedOn: "2026-12-29",
            BookRef: "Book v1.3 RC-66 / II-11 & A-03",
            ProposalAnchor: "**`RC66-AD-07`**",
            SealedOracleRecord: MdbRecord,
            RelievedNotModelledNames: ["NotModelled.RepresentativeSpelling"],
            Justification:
                "Joined GROUP BY (Q6a) and SELECT DISTINCT (Q6b) representative spelling over collation-equal ASCII/umlaut case variants; even ACE 16 itself differs " +
                "between Q6a ('Äpfel', 'beta') and Q6b ('äpfel', 'BETA'), while CalcDb preserves exact 3-group count, integer sums (360, 320, 400), OrdinalIgnoreCase equality, and real SpellA.Code values."),
        new(
            Id: "RC66-AD-03/04/06",
            TestTypeName: DriftClass,
            TestMethodName: nameof(Wave220Rc66AcceptedDriftTests.RC66_AD_03_04_06_Indexed_and_joined_float_sum_and_top_invariants),
            OwnerApprovedOn: "2026-12-29",
            BookRef: "Book v1.3 RC-66 / II-11 & A-03",
            ProposalAnchor: "**`RC66-AD-03`**",
            SealedOracleRecord: MdbRecord,
            RelievedNotModelledNames: ["NotModelled.FeedOrderIndex", "NotModelled.FeedOrderJoin", "NotModelled.JoinTop"],
            Justification:
                "Covers RC66-AD-03 (Q1 FeedOrderIndex), RC66-AD-04 (Q2a/Q2b/Q2c/Q2d FeedOrderJoin including ACE Q2b (0,0,0) cancellation vs mathematical (6,7,7)), " +
                "and RC66-AD-06 (Q5 unordered JoinTop TOP 5 subset membership); verified against both ACCDB (f3c9872cd8.a1) and MDB (f0ff317e1e.a1) sealed records."),
    ];
}

public sealed partial class AcceptedDifferenceGovernanceTests
{
    [GeneratedRegex(@"\[(?:assembly:\s*)?Trait\s*\(\s*""Category""\s*,\s*""AcceptedDifference""\s*\)\]", RegexOptions.CultureInvariant)]
    private static partial Regex AcceptedDifferenceTraitRegex();

    [Fact]
    public void AcceptedDifference_registry_enforces_strict_owner_approved_inventory()
    {
        string repoRoot = SqlFixture.Root();
        IReadOnlyList<AcceptedDifferenceEntry> entries = AcceptedDifferenceRegistry.Entries;

        Assert.NotEmpty(entries);
        Assert.Equal(
            entries.Count,
            entries.Select(static e => e.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            entries.Count,
            entries.Select(static e => (e.TestTypeName, e.TestMethodName)).Distinct().Count());

        // Gate 1: Reflection scan of CalcDb.Sql.Tests assembly -> exact 1-to-1 bijection with AcceptedDifferenceRegistry.Entries.
        Assembly assembly = typeof(AcceptedDifferenceGovernanceTests).Assembly;
        var discoveredMethods = new HashSet<(string TypeName, string MethodName)>();
        foreach (Type type in assembly.GetTypes())
        {
            string typeName = type.FullName ?? type.Name;
            bool classHasTrait = HasAcceptedDifferenceTrait(type);
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                bool isTestMethod = method.IsDefined(typeof(FactAttribute), inherit: true);
                bool methodHasTrait = HasAcceptedDifferenceTrait(method);
                if (methodHasTrait || (classHasTrait && isTestMethod))
                {
                    discoveredMethods.Add((typeName, method.Name));
                }
            }
        }

        var registeredMethods = entries
            .Select(static e => (e.TestTypeName, e.TestMethodName))
            .ToHashSet();

        var unregistered = discoveredMethods.Except(registeredMethods).OrderBy(static m => m.Item1).ThenBy(static m => m.Item2).ToArray();
        Assert.True(
            unregistered.Length == 0,
            $"Unregistered [Trait(\"Category\", \"AcceptedDifference\")] test methods found: {string.Join(", ", unregistered.Select(static m => $"{m.Item1}.{m.Item2}"))}");

        var stale = registeredMethods.Except(discoveredMethods).OrderBy(static m => m.Item1).ThenBy(static m => m.Item2).ToArray();
        Assert.True(
            stale.Length == 0,
            $"Stale AcceptedDifferenceRegistry entries with no matching [Trait(\"Category\", \"AcceptedDifference\")] method: {string.Join(", ", stale.Select(static m => $"{m.Item1}.{m.Item2}"))}");

        // Gate 2: Source-tree scan across ALL tests/**/*.cs files under repo root (excluding AcceptedDifferenceGovernance.cs).
        string testsRoot = Path.Combine(repoRoot, "tests");
        string[] registeredShortTypeNames = entries
            .Select(static e =>
            {
                int dot = e.TestTypeName.LastIndexOf('.');
                return dot >= 0 ? e.TestTypeName[(dot + 1)..] : e.TestTypeName;
            })
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        foreach (string csFile in Directory.EnumerateFiles(testsRoot, "*.cs", SearchOption.AllDirectories))
        {
            string relativePath = Path.GetRelativePath(repoRoot, csFile).Replace('\\', '/');
            if (relativePath.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                || relativePath.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(relativePath, "tests/CalcDb.Sql.Tests/AcceptedDifferenceGovernance.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string content = File.ReadAllText(csFile);
            if (!AcceptedDifferenceTraitRegex().IsMatch(content))
            {
                continue;
            }

            Assert.True(
                relativePath.StartsWith("tests/CalcDb.Sql.Tests/", StringComparison.OrdinalIgnoreCase),
                $"Disallowed [Trait(\"Category\", \"AcceptedDifference\")] outside CalcDb.Sql.Tests in '{relativePath}'. Only owner-approved entries in AcceptedDifferenceRegistry are permitted.");

            bool declaresRegisteredType = registeredShortTypeNames.Any(shortName =>
                Regex.IsMatch(content, $@"\bclass\s+{Regex.Escape(shortName)}\b", RegexOptions.CultureInvariant));
            Assert.True(
                declaresRegisteredType,
                $"File '{relativePath}' uses [Trait(\"Category\", \"AcceptedDifference\")] without declaring a registered type in AcceptedDifferenceRegistry.");
        }

        // Gate 3: Live documentation check against docs/work/book-proposals.md.
        string proposalsPath = Path.Combine(repoRoot, "docs", "work", "book-proposals.md");
        Assert.True(File.Exists(proposalsPath), $"Missing book-proposals.md at '{proposalsPath}'.");
        string proposalsText = File.ReadAllText(proposalsPath);
        foreach (AcceptedDifferenceEntry entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.ProposalAnchor), $"Entry {entry.Id} has blank ProposalAnchor.");
            Assert.Contains(entry.ProposalAnchor, proposalsText, StringComparison.Ordinal);
        }

        // Gate 4: Live sealed-evidence check and mandatory metadata non-blank check.
        foreach (AcceptedDifferenceEntry entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.OwnerApprovedOn), $"Entry {entry.Id} has blank OwnerApprovedOn.");
            Assert.False(string.IsNullOrWhiteSpace(entry.BookRef), $"Entry {entry.Id} has blank BookRef.");
            Assert.NotNull(entry.RelievedNotModelledNames);
            Assert.NotEmpty(entry.RelievedNotModelledNames);
            Assert.All(entry.RelievedNotModelledNames, name => Assert.False(string.IsNullOrWhiteSpace(name), $"Entry {entry.Id} has blank RelievedNotModelledNames item."));
            Assert.False(string.IsNullOrWhiteSpace(entry.Justification), $"Entry {entry.Id} has blank Justification.");
            Assert.False(string.IsNullOrWhiteSpace(entry.SealedOracleRecord), $"Entry {entry.Id} has blank SealedOracleRecord.");

            string recordPath = Path.Combine(repoRoot, entry.SealedOracleRecord.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(recordPath), $"Entry {entry.Id} SealedOracleRecord missing: '{entry.SealedOracleRecord}'.");
            Assert.True(new FileInfo(recordPath).Length > 0, $"Entry {entry.Id} SealedOracleRecord is empty: '{entry.SealedOracleRecord}'.");
        }
    }

    private static bool HasAcceptedDifferenceTrait(MemberInfo member)
    {
        foreach (CustomAttributeData attr in member.GetCustomAttributesData())
        {
            if (attr.AttributeType != typeof(TraitAttribute) || attr.ConstructorArguments.Count != 2)
            {
                continue;
            }
            if (attr.ConstructorArguments[0].Value is string name
                && attr.ConstructorArguments[1].Value is string value
                && string.Equals(name, "Category", StringComparison.Ordinal)
                && string.Equals(value, "AcceptedDifference", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
