using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CalcDb.Evidence;
using Microsoft.Office.Interop.Access.Dao;
using System.Runtime.InteropServices;

namespace CalcDb.Evidence.Index;

/// <summary>
/// <c>calcdb-evidence-index</c>: builds the derived Access evidence index from the retained JSON records
/// (The Plan §2.5). The index is an analysis view, not a source of truth, and is never committed.
/// <list type="bullet">
/// <item><c>build [--out FILE]</c>: create a fresh .accdb and load every retained record.</item>
/// <item><c>verify [--db FILE]</c>: read the index back and compare every row with a fresh derivation
/// from the JSON; equality shows the index can be regenerated without losing those observations.</item>
/// <item><c>query --sql TEXT [--db FILE]</c>: run a query against the index and print the rows.</item>
/// </list>
/// The index holds what is queried across records: records, error channels, modules and artifacts. The individual
/// calls of a capture are read from its record (calcdb-oracle show): indexing every call (1.25 million rows) made the
/// build and verify take most of an hour. Each table loads in one transaction with its Field objects fetched once, and
/// verify reads it back in GetRows chunks. DAO is used through the primary interop assembly (package
/// ExcelDna.Interop.Dao, types embedded): this tool is a consumer of ACE, not an oracle capture. (The Text ISAM bulk
/// import is refused in this process with 3251, so ACE's text import is not used.)
/// </summary>
internal static class Program
{
    private const string LangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";

    // DAO is apartment-threaded: on an MTA thread every call is marshalled to a host STA (about 0.5 ms a row here).
    [STAThread]
    private static int Main(string[] args)
    {
        string repo = RepositoryRoot();
        string evidence = Path.Combine(repo, "evidence");
        string defaultDb = Path.Combine(repo, ".oracle-runs", "index", "evidence-index.accdb");
        string command = args.Length > 0 ? args[0] : "build";
        string? Option(string name)
        {
            int i = Array.IndexOf(args, "--" + name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        // --evidence DIR indexes one part of the evidence (for a quick check); the default is all of evidence/.
        IReadOnlyList<Table> Tables() => Derive(Option("evidence") is { } part ? Path.GetFullPath(part) : evidence, repo);
        switch (command)
        {
            case "build":
                Build(Option("out") ?? defaultDb, Tables());
                return 0;
            case "verify":
                return Verify(Option("db") ?? defaultDb, Option("table") is { } only ? [.. Tables().Where(t => t.Name == only)] : Tables());
            case "query":
                // query reads the built index only; it never derives from the JSON.
                try
                {
                    Query(Option("db") ?? defaultDb, Option("sql") ?? throw new ArgumentException("--sql is required."));
                    return 0;
                }
                catch (System.Runtime.InteropServices.COMException ex)
                {
                    Console.Error.WriteLine($"query refused: 0x{ex.HResult:X8} {ex.Message}");
                    return 1;
                }
            default:
                Console.Error.WriteLine("usage: calcdb-evidence-index build|verify|query [--out|--db FILE] [--sql TEXT]");
                return 2;
        }
    }

    internal sealed record Column(string Name, string Ddl);

    internal sealed record Table(string Name, IReadOnlyList<Column> Columns, IReadOnlyList<string> Key, List<object?[]> Rows);

    /// <summary>
    /// The index reads only what it stores. These types project the evidence schema (EvidenceRecord, Capture and its
    /// events, as written by EvidenceJson) onto those fields; the parser skips the rest of each record, which is most of
    /// its 1.1 GB. Names follow the schema's camel-case JSON names; anything absent stays null.
    /// </summary>
    private static readonly JsonSerializerOptions Projection = new(EvidenceJson.Options) { RespectRequiredConstructorParameters = false, RespectNullableAnnotations = false };

    private sealed class IndexedRecord
    {
        public string RecordId { get; set; } = "";
        public string Probe { get; set; } = "";
        public List<string> BookRefs { get; set; } = [];
        public string Description { get; set; } = "";
        public string QuestionKey { get; set; } = "";
        public string Token { get; set; } = "";
        public IndexedManifest Manifest { get; set; } = new();
        public IndexedQuestion Question { get; set; } = new();
        public IndexedCapture? Capture { get; set; }
        public Dictionary<string, IndexedCapture>? ParticipantCaptures { get; set; }
        public List<IndexedArtifact> Artifacts { get; set; } = [];
    }

    private sealed class IndexedManifest
    {
        public string Execution { get; set; } = "";
        public string Capture { get; set; } = "";
        public List<string> Problems { get; set; } = [];
    }

    private sealed class IndexedQuestion
    {
        public string CallerSurface { get; set; } = "";
    }

    private sealed class IndexedCapture
    {
        public string? Participant { get; set; }
        public IndexedEnvironment Environment { get; set; } = new();
        public List<IndexedEvent> Events { get; set; } = [];
    }

    private sealed class IndexedEnvironment
    {
        public string? ToolingRevision { get; set; }
        public string? BookRevision { get; set; }
    }

    private sealed class IndexedEvent
    {
        public string Event { get; set; } = "";
        public int Seq { get; set; }
        public IndexedChannel? ExcepInfo { get; set; }
        public IndexedChannel? ErrorInfo { get; set; }
        public string? Label { get; set; }
        public bool Complete { get; set; }
        public bool Deliberate { get; set; }
        public List<IndexedModule>? Identities { get; set; }
    }

    private sealed class IndexedChannel
    {
        public string? Scode { get; set; }
        public string? GetErrorInfoHresult { get; set; }
        public bool Present { get; set; }
        public IndexedText? Source { get; set; }
        public IndexedText? Description { get; set; }
        public uint? HelpContext { get; set; }
    }

    private sealed class IndexedText
    {
        public string? Text { get; set; }
    }

    private sealed class IndexedModule
    {
        public string Path { get; set; } = "";
        public string? FileVersionNumber { get; set; }
        public string? Sha256 { get; set; }
    }

    private sealed class IndexedArtifact
    {
        public string Role { get; set; } = "";
        public string Kind { get; set; } = "";
        public long Length { get; set; }
        public string Sha256 { get; set; } = "";
    }

    /// <summary>The whole transformation from retained JSON to index rows, in one place.</summary>
    internal static IReadOnlyList<Table> Derive(string evidenceDir, string repo)
    {
        // Unbounded text columns (ids, paths, sources, tokens, roles, labels, versions) use LONGTEXT so long
        // retained values never fail DAO error 3163 ("The field is too small to accept the amount of data").
        var records = new Table("Records",
            [new("RecordId", "LONGTEXT"), new("Probe", "LONGTEXT"), new("BookRefs", "LONGTEXT"), new("Description", "LONGTEXT"),
             new("QuestionKey", "TEXT(80)"), new("Token", "LONGTEXT"), new("Execution", "TEXT(40)"), new("CaptureState", "TEXT(40)"),
             new("Problems", "LONGTEXT"), new("CallerSurface", "LONGTEXT"), new("ToolingRevision", "LONGTEXT"), new("BookRevision", "LONGTEXT"),
             new("RecordPath", "LONGTEXT"), new("RecordSha256", "TEXT(64)")],
            ["RecordId"], []);
        var errors = new Table("ErrorChannels",
            [new("RecordId", "LONGTEXT"), new("Seq", "LONG"), new("Channel", "TEXT(40)"), new("Code", "TEXT(16)"),
             new("Source", "LONGTEXT"), new("Description", "LONGTEXT"), new("HelpContext", "DOUBLE"), new("Participant", "TEXT(40)")],
            ["RecordId", "Participant", "Seq", "Channel"], []);
        // A module observation names its module set; each distinct set is stored once (most records load the same set).
        var observations = new Table("ModuleObservations",
            [new("RecordId", "LONGTEXT"), new("Seq", "LONG"), new("Label", "LONGTEXT"), new("ObservationComplete", "YESNO"), new("ModuleSet", "TEXT(32)"), new("Participant", "TEXT(40)")],
            ["RecordId", "Participant", "Seq"], []);
        var moduleSets = new Table("ModuleSets",
            [new("ModuleSet", "TEXT(32)"), new("Path", "LONGTEXT"), new("FileVersion", "LONGTEXT"), new("Sha256", "TEXT(64)")],
            ["ModuleSet", "Path"], []);
        var knownSets = new HashSet<string>(StringComparer.Ordinal);
        var artifacts = new Table("Artifacts",
            [new("RecordId", "LONGTEXT"), new("Role", "LONGTEXT"), new("Kind", "LONGTEXT"), new("Sha256", "TEXT(64)"), new("ByteLength", "DOUBLE")],
            ["RecordId", "Role"], []);

        string[] files = Directory.Exists(evidenceDir)
            ? [.. Directory.EnumerateFiles(evidenceDir, "*.json", SearchOption.AllDirectories).Where(f => !f.Contains(Path.DirectorySeparatorChar + "artifacts" + Path.DirectorySeparatorChar, StringComparison.Ordinal)).Order(StringComparer.Ordinal)]
            : [];
        // Reading and hashing the records is most of the derivation: it runs in parallel, the rows are then made in file order.
        var parsed = new (IndexedRecord Record, string Sha256)[files.Length];
        Parallel.For(0, files.Length, i =>
        {
            byte[] bytes = File.ReadAllBytes(files[i]);
            IndexedRecord? record = JsonSerializer.Deserialize<IndexedRecord>(bytes, Projection);
            if (record is null)
            {
                throw new EvidenceFormatException($"Evidence record '{files[i]}' deserialized to null.");
            }
            parsed[i] = (record, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        });
        for (int f = 0; f < files.Length; f++)
        {
            string file = files[f];
            IndexedRecord record = parsed[f].Record;
            string id = record.RecordId ?? "";
            records.Rows.Add([id, record.Probe ?? "", string.Join(" ", record.BookRefs ?? []), record.Description ?? "", record.QuestionKey ?? "", record.Token ?? "",
                record.Manifest?.Execution ?? "", record.Manifest?.Capture ?? "", string.Join("\n", record.Manifest?.Problems ?? []), record.Question?.CallerSurface ?? "",
                record.Capture?.Environment?.ToolingRevision, record.Capture?.Environment?.BookRevision,
                Path.GetRelativePath(repo, file).Replace('\\', '/'), parsed[f].Sha256]);
            foreach (IndexedArtifact a in record.Artifacts ?? [])
            {
                artifacts.Rows.Add([id, a.Role ?? "", a.Kind ?? "", a.Sha256 ?? "", (double)a.Length]);
            }
            var seenParticipants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (record.Capture is { } primary)
            {
                string primaryParticipant = string.IsNullOrEmpty(primary.Participant) ? "a" : primary.Participant;
                seenParticipants.Add(primaryParticipant);
                IndexCaptureEvents(id, primaryParticipant, primary, errors, observations, moduleSets, knownSets);
            }
            if (record.ParticipantCaptures is { Count: > 0 } peers)
            {
                foreach ((string peerName, IndexedCapture? peerCapture) in peers.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (peerCapture is null)
                    {
                        continue;
                    }
                    string participant = string.IsNullOrEmpty(peerName)
                        ? (string.IsNullOrEmpty(peerCapture.Participant) ? "peer" : peerCapture.Participant)
                        : peerName;
                    if (!seenParticipants.Add(participant))
                    {
                        continue;
                    }
                    IndexCaptureEvents(id, participant, peerCapture, errors, observations, moduleSets, knownSets);
                }
            }
        }
        Table[] tables = [records, errors, observations, moduleSets, artifacts];
        foreach (Table t in tables)
        {
            ValidateKeys(t);
        }
        return tables;
    }

    private static void IndexCaptureEvents(
        string recordId,
        string participant,
        IndexedCapture capture,
        Table errors,
        Table observations,
        Table moduleSets,
        HashSet<string> knownSets)
    {
        foreach (IndexedEvent e in capture.Events ?? [])
        {
            switch (e.Event)
            {
                case "invoke":
                    if (e.ExcepInfo is { } x)
                    {
                        errors.Rows.Add([recordId, e.Seq, "excepinfo", x.Scode, x.Source?.Text, x.Description?.Text, x.HelpContext is { } xhc ? (double)xhc : null, participant]);
                    }
                    if (e.ErrorInfo is { Present: true } ei)
                    {
                        errors.Rows.Add([recordId, e.Seq, "errorInfo", ei.GetErrorInfoHresult, ei.Source?.Text, ei.Description?.Text, ei.HelpContext is { } hc ? (double)hc : null, participant]);
                    }
                    break;
                case "modules" when !e.Deliberate:
                    {
                        IndexedEvent m = e;
                        IReadOnlyList<IndexedModule> identities = m.Identities ?? [];
                        string set = Hashing.Sha256Hex(Encoding.UTF8.GetBytes(string.Join("\n", identities.Select(mi => $"{mi.Path}|{mi.FileVersionNumber}|{mi.Sha256}"))))[..32];
                        observations.Rows.Add([recordId, e.Seq, m.Label, m.Complete, set, participant]);
                        if (knownSets.Add(set))
                        {
                            foreach (IndexedModule mi in identities)
                            {
                                moduleSets.Rows.Add([set, mi.Path, mi.FileVersionNumber, mi.Sha256]);
                            }
                        }
                        break;
                    }
            }
        }
    }

    private static void ReleaseCom(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
        {
            _ = Marshal.FinalReleaseComObject(com);
        }
    }

    internal static void Build(string path, IReadOnlyList<Table> tables)
    {
        foreach (Table t in tables)
        {
            ValidateKeys(t);
        }

        path = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext))
        {
            ext = ".accdb";
        }
        string tempPath = Path.Combine(dir, $"{stem}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}{ext}");

        try
        {
            var engine = new DBEngine();
            Workspace? ws = null;
            Database? db = null;
            try
            {
                // One transaction per table instead of an implicit one per Update; the lock limit must admit a whole table.
                engine.SetOption((int)SetOptionEnum.dbMaxLocksPerFile, 2_000_000_000);
                ws = engine.Workspaces[0];
                db = engine.CreateDatabase(tempPath, LangGeneral, DatabaseTypeEnum.dbVersion120);
                foreach (Table t in tables)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    db.Execute(BuildCreateTableDdl(t));
                    bool inTrans = false;
                    Recordset? rs = null;
                    Field[]? fields = null;
                    try
                    {
                        ws.BeginTrans();
                        inTrans = true;
                        rs = db.OpenRecordset(t.Name, RecordsetTypeEnum.dbOpenTable, RecordsetOptionEnum.dbAppendOnly);
                        // Field objects are fetched once; each row is then AddNew, one Value put per column, Update.
                        fields = [.. t.Columns.Select(c => rs.Fields[c.Name])];
                        foreach (object?[] row in t.Rows)
                        {
                            rs.AddNew();
                            for (int i = 0; i < fields.Length; i++)
                            {
                                fields[i].Value = row[i] ?? DBNull.Value;
                            }
                            rs.Update();
                        }
                        foreach (Field field in fields)
                        {
                            ReleaseCom(field);
                        }
                        fields = null;
                        rs.Close();
                        ReleaseCom(rs);
                        rs = null;
                        ws.CommitTrans();
                        inTrans = false;
                    }
                    finally
                    {
                        if (fields is not null)
                        {
                            foreach (Field field in fields)
                            {
                                ReleaseCom(field);
                            }
                        }
                        if (rs is not null)
                        {
                            try
                            {
                                rs.Close();
                            }
                            catch (COMException)
                            {
                            }
                            ReleaseCom(rs);
                        }
                        if (inTrans)
                        {
                            try
                            {
                                ws.Rollback();
                            }
                            catch (COMException)
                            {
                            }
                        }
                    }
                    Console.WriteLine($"{t.Name}: {t.Rows.Count} rows ({clock.Elapsed.TotalSeconds:F1} s)");
                }
            }
            finally
            {
                if (db is not null)
                {
                    try
                    {
                        db.Close();
                    }
                    catch (COMException)
                    {
                    }
                    ReleaseCom(db);
                }
                if (ws is not null)
                {
                    try
                    {
                        ws.Close();
                    }
                    catch (COMException)
                    {
                    }
                    ReleaseCom(ws);
                }
                ReleaseCom(engine);
            }

            MoveFileWithRetry(tempPath, path);
        }
        catch
        {
            CleanupTempDatabase(tempPath);
            throw;
        }
        Console.WriteLine(path);
    }

    private static int Verify(string path, IReadOnlyList<Table> tables)
    {
        var engine = new DBEngine();
        Database? db = null;
        int mismatches = 0;
        try
        {
            db = engine.OpenDatabase(path, false, true);
            foreach (Table t in tables)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                List<string> expected = t.Rows.Select(r => Canonical(r)).Order(StringComparer.Ordinal).ToList();
                var actual = new List<string>(t.Rows.Count);
                string list = string.Join(", ", t.Columns.Select(c => $"[{c.Name}]"));
                Recordset? rs = null;
                try
                {
                    rs = db.OpenRecordset($"SELECT {list} FROM [{t.Name}]", RecordsetTypeEnum.dbOpenForwardOnly);
                    // GetRows returns a chunk as one SAFEARRAY [column, row]: one call per chunk instead of three per cell.
                    while (!rs.EOF)
                    {
                        var chunk = (object[,])rs.GetRows(50_000);
                        for (int r = 0; r < chunk.GetLength(1); r++)
                        {
                            var row = new object?[t.Columns.Count];
                            for (int i = 0; i < t.Columns.Count; i++)
                            {
                                object value = chunk[i, r];
                                row[i] = value is DBNull ? null : value;
                            }
                            actual.Add(Canonical(row));
                        }
                    }
                }
                finally
                {
                    if (rs is not null)
                    {
                        try
                        {
                            rs.Close();
                        }
                        catch (COMException)
                        {
                        }
                        ReleaseCom(rs);
                    }
                }
                actual.Sort(StringComparer.Ordinal);
                bool same = expected.SequenceEqual(actual, StringComparer.Ordinal);
                Console.WriteLine($"{t.Name}: {actual.Count} rows in index, {expected.Count} derived from JSON: {(same ? "identical" : "DIFFERENT")} ({clock.Elapsed.TotalSeconds:F1} s)");
                if (!same)
                {
                    mismatches++;
                    // Show where they differ: the first rows present on one side only.
                    var inIndex = new HashSet<string>(actual, StringComparer.Ordinal);
                    var inJson = new HashSet<string>(expected, StringComparer.Ordinal);
                    foreach (string row in expected.Where(x => !inIndex.Contains(x)).Take(5))
                    {
                        Console.WriteLine("  only derived: " + Shorten(row));
                    }
                    foreach (string row in actual.Where(x => !inJson.Contains(x)).Take(5))
                    {
                        Console.WriteLine("  only in index: " + Shorten(row));
                    }
                    Console.WriteLine($"  rows differing: {expected.Count(x => !inIndex.Contains(x))} derived, {actual.Count(x => !inJson.Contains(x))} in index");
                }
            }
        }
        finally
        {
            if (db is not null)
            {
                try
                {
                    db.Close();
                }
                catch (COMException)
                {
                }
                ReleaseCom(db);
            }
            ReleaseCom(engine);
        }
        return mismatches == 0 ? 0 : 1;
    }

    private static void Query(string path, string sql)
    {
        var engine = new DBEngine();
        Database? db = null;
        try
        {
            db = engine.OpenDatabase(path, false, true);
            Recordset? rs = null;
            try
            {
                rs = db.OpenRecordset(sql, RecordsetTypeEnum.dbOpenSnapshot);
                int count = rs.Fields.Count;
                var header = new List<string>();
                for (int i = 0; i < count; i++)
                {
                    header.Add(rs.Fields[i].Name);
                }
                Console.WriteLine(string.Join(" | ", header));
                while (!rs.EOF)
                {
                    var cells = new List<string>();
                    for (int i = 0; i < count; i++)
                    {
                        object v = rs.Fields[i].Value;
                        cells.Add(v is DBNull ? "Null" : Convert.ToString(v, CultureInfo.InvariantCulture) ?? "");
                    }
                    Console.WriteLine(string.Join(" | ", cells));
                    rs.MoveNext();
                }
            }
            finally
            {
                if (rs is not null)
                {
                    try
                    {
                        rs.Close();
                    }
                    catch (COMException)
                    {
                    }
                    ReleaseCom(rs);
                }
            }
        }
        finally
        {
            if (db is not null)
            {
                try
                {
                    db.Close();
                }
                catch (COMException)
                {
                }
                ReleaseCom(db);
            }
            ReleaseCom(engine);
        }
    }

    private static string Shorten(string row)
    {
        string escaped = string.Concat(row.Select(c => c < ' ' || char.IsSurrogate(c) ? $"\\u{(int)c:X4}" : c.ToString()));
        return escaped.Length > 400 ? escaped[..400] + "…" : escaped;
    }

    /// <summary>Type-tagged canonical row text; the index's typed values must equal the derivation.</summary>
    private static string Canonical(object?[] row)
    {
        var sb = new StringBuilder();
        foreach (object? v in row)
        {
            sb.Append(v switch
            {
                null => "N;",
                string s => "S" + s.Length.ToString(CultureInfo.InvariantCulture) + ":" + s + ";",
                bool b => b ? "B1;" : "B0;",
                int i => "I" + i.ToString(CultureInfo.InvariantCulture) + ";",
                double d => "D" + BitConverter.DoubleToInt64Bits(d).ToString("X16", CultureInfo.InvariantCulture) + ";",
                _ => "?" + v.GetType().Name + ":" + Convert.ToString(v, CultureInfo.InvariantCulture) + ";",
            });
        }
        return sb.ToString();
    }

    private static string RepositoryRoot()
    {
        for (string? dir = Directory.GetCurrentDirectory(); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Run calcdb-evidence-index inside the CalcDb repository.");
    }

    /// <summary>
    /// Validate every table's declared <see cref="Table.Key"/> in memory: every key column must exist,
    /// carry no null values, and be unique across all rows.
    /// </summary>
    internal static void ValidateKeys(Table table)
    {
        if (table.Key.Count == 0)
        {
            return;
        }
        var colIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < table.Columns.Count; i++)
        {
            colIndex[table.Columns[i].Name] = i;
        }
        int[] keyIndices = new int[table.Key.Count];
        for (int k = 0; k < table.Key.Count; k++)
        {
            if (!colIndex.TryGetValue(table.Key[k], out int idx))
            {
                throw new InvalidOperationException($"Table '{table.Name}' declares unknown key column '{table.Key[k]}'.");
            }
            keyIndices[k] = idx;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keyRow = new object?[keyIndices.Length];
        for (int r = 0; r < table.Rows.Count; r++)
        {
            object?[] row = table.Rows[r];
            for (int k = 0; k < keyIndices.Length; k++)
            {
                object? val = row[keyIndices[k]];
                if (val is null)
                {
                    throw new InvalidOperationException($"Table '{table.Name}' row {r} has null value for primary key column '{table.Key[k]}'.");
                }
                keyRow[k] = val;
            }
            string canonicalKey = Canonical(keyRow);
            if (!seen.Add(canonicalKey))
            {
                string display = string.Join(", ", table.Key.Select((name, k) => $"{name}={keyRow[k]}"));
                throw new InvalidOperationException($"Duplicate primary key in table '{table.Name}' ({display}).");
            }
        }
    }

    /// <summary>
    /// Build the ACE <c>CREATE TABLE</c> statement, emitting a native <c>PRIMARY KEY</c> constraint when every
    /// declared key column is ACE-indexable (ACE forbids <c>LONGTEXT</c>/<c>MEMO</c>/<c>LONGBINARY</c> in indexes;
    /// uniqueness for all tables is always enforced in memory by <see cref="ValidateKeys"/>).
    /// </summary>
    internal static string BuildCreateTableDdl(Table table)
    {
        var colByName = table.Columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>(table.Columns.Count + 1);
        foreach (Column c in table.Columns)
        {
            parts.Add($"[{c.Name}] {c.Ddl}");
        }
        if (table.Key.Count > 0 && table.Key.All(k => colByName.TryGetValue(k, out Column? col) && IsAceIndexable(col.Ddl)))
        {
            parts.Add($"PRIMARY KEY ({string.Join(", ", table.Key.Select(k => $"[{k}]"))})");
        }
        return $"CREATE TABLE [{table.Name}] ({string.Join(", ", parts)})";
    }

    private static bool IsAceIndexable(string ddl) =>
        !ddl.Equals("LONGTEXT", StringComparison.OrdinalIgnoreCase)
        && !ddl.Equals("MEMO", StringComparison.OrdinalIgnoreCase)
        && !ddl.Equals("LONGBINARY", StringComparison.OrdinalIgnoreCase)
        && !ddl.Equals("OLEOBJECT", StringComparison.OrdinalIgnoreCase);

    private static void CleanupTempDatabase(string tempPath)
    {
        foreach (string candidate in (string[])[tempPath, Path.ChangeExtension(tempPath, ".laccdb")])
        {
            try
            {
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void MoveFileWithRetry(string sourcePath, string destPath)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }
}