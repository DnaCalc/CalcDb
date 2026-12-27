using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CalcDb.Evidence;

namespace CalcDb.Corpus;

public static partial class CallTraceComparison
{
    private const string AdoxTableIid = "{00000610-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxColumnsIid = "{0000061D-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxColumnIid = "{0000061C-0000-0010-8000-00AA006D2EA4}";

    private enum AutoGuidReadKind
    {
        None = 0,
        FieldValue = 1,
        GetRows = 2,
    }

    private enum GuidWireFormat
    {
        None = 0,
        DaoBraceBstr = 1, // "{guid {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}}"
        AdoBraceBstr = 2, // "{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}"
        Ui1Array16 = 3,   // VT_ARRAY | VT_UI1, 1D 0-based length 16
    }

    private sealed record AutoGuidSelectColumns(
        HashSet<int> Ordinals,
        HashSet<string> Names,
        string TableName,
        string DbPath);

    /// <summary>
    /// Canonicalize random freshly generated AutoNumber GUID values (<see cref="GeneratedAutonumberGuidsNormalization"/>)
    /// when both captures independently create/alter a table with an auto-generated GUID column (SQL DDL
    /// <c>UNIQUEIDENTIFIER</c>/<c>GUID</c> <c>DEFAULT GenGUID()</c> or <c>AUTOINCREMENT</c>, ADOX <c>adGUID (72)</c>
    /// with <c>Jet OLEDB:AutoGenerate</c>/<c>Autoincrement</c>, or DAO <c>dbGUID (15)</c> with
    /// <c>DefaultValue="GenGUID()"</c>; note ACE refuses <c>dbGUID + dbAutoIncrField (16)</c> on
    /// <c>TableDefs.Append</c> with DAO <c>3001</c> in <c>evidence/r-q-fmt-sort/auto-guid-random-accdb</c>),
    /// auto-populate rows via <c>INSERT</c> or <c>AddNew</c> without supplying an explicit GUID literal, and read valid
    /// non-empty GUIDs in matching wire format (<c>{guid {HEX...}}</c> BSTR, <c>{HEX...}</c> BSTR, or 16-byte
    /// <c>VT_ARRAY|VT_UI1</c>).
    /// Preserves within-capture GUID identity via capture-local 1-based ordinals (same GUID read twice maps to the same
    /// ordinal; distinct rows map to distinct ordinals), while keeping literal/explicitly inserted GUIDs, empty GUIDs,
    /// failed DDL, and non-GUID columns strictly compared.
    /// Evidence: <c>evidence/r-q2-fmt-sort/ado-ddl-guid-accdb</c> (<c>064df3018d.a1</c> calls 17-21, 75-76, 107-108,
    /// 139-140), <c>evidence/r-q2-fmt-sort/adox-autogenerate-accdb</c> (<c>683bf498b2.a1</c> calls 36-52, 109-110),
    /// and negative control <c>evidence/r-q-fmt-sort/auto-guid-random-accdb</c> (<c>00f1388de4.a1</c>).
    /// </summary>
    private static void CanonicalizeGeneratedAutonumberGuids(
        CaptureEvent[] expectedEvents,
        CaptureEvent[] actualEvents,
        JsonNode[] expectedNodes,
        JsonNode[] actualNodes,
        string oracleAttemptDirectory,
        string candidateAttemptDirectory,
        List<string> notes)
    {
        var expTracker = new AutoGuidCaptureTracker(oracleAttemptDirectory);
        var actTracker = new AutoGuidCaptureTracker(candidateAttemptDirectory);
        var expOrdinals = new Dictionary<Guid, int>();
        var actOrdinals = new Dictionary<Guid, int>();
        int canonicalizedSlots = 0;
        int differingSlots = 0;

        int minLen = Math.Min(expectedEvents.Length, actualEvents.Length);
        for (int i = 0; i < minLen; i++)
        {
            AutoGuidReadKind expKind = expTracker.Observe(expectedEvents, i, out HashSet<int>? expGetRowsCols);
            AutoGuidReadKind actKind = actTracker.Observe(actualEvents, i, out HashSet<int>? actGetRowsCols);

            if (expKind == AutoGuidReadKind.None || expKind != actKind)
            {
                continue;
            }
            if (expectedEvents[i] is not InvokeEvent expInv || actualEvents[i] is not InvokeEvent actInv)
            {
                continue;
            }
            if (!string.Equals(expInv.InvokeHresult, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(actInv.InvokeHresult, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(expInv.Member, actInv.Member, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(expInv.ProgramPath, actInv.ProgramPath, StringComparison.Ordinal))
            {
                continue;
            }

            if (expKind == AutoGuidReadKind.GetRows)
            {
                if (expGetRowsCols is not null
                    && actGetRowsCols is not null
                    && expGetRowsCols.SetEquals(actGetRowsCols)
                    && TryCanonicalizeAutoGuidGetRows(
                        expInv,
                        actInv,
                        expectedNodes[i],
                        actualNodes[i],
                        expGetRowsCols,
                        expTracker,
                        actTracker,
                        expOrdinals,
                        actOrdinals,
                        out int cellsCanonicalized,
                        out int cellsDiffering))
                {
                    canonicalizedSlots += cellsCanonicalized;
                    differingSlots += cellsDiffering;
                }
                continue;
            }

            if (expInv.Result is not { } expRes || actInv.Result is not { } actRes)
            {
                continue;
            }
            if (!TryReadGeneratedGuidValue(expRes, out Guid expGuid, out GuidWireFormat expFmt)
                || !TryReadGeneratedGuidValue(actRes, out Guid actGuid, out GuidWireFormat actFmt)
                || expFmt != actFmt
                || expTracker.IsExplicitLiteralGuid(expGuid)
                || actTracker.IsExplicitLiteralGuid(actGuid))
            {
                continue;
            }
            if (expectedNodes[i] is not JsonObject expObj || actualNodes[i] is not JsonObject actObj
                || expObj["result"] is not JsonObject expResNode || actObj["result"] is not JsonObject actResNode)
            {
                continue;
            }

            int expOrd = AssignGuidOrdinal(expOrdinals, expGuid);
            int actOrd = AssignGuidOrdinal(actOrdinals, actGuid);
            RewriteGuidJsonNode(expResNode, expFmt, expOrd);
            RewriteGuidJsonNode(actResNode, actFmt, actOrd);
            canonicalizedSlots++;
            if (expGuid != actGuid)
            {
                differingSlots++;
            }
        }

        if (differingSlots > 0)
        {
            notes.Add(
                $"{GeneratedAutonumberGuidsNormalization}: canonicalized {canonicalizedSlots} generated AutoNumber GUID value(s) ({expOrdinals.Count}/{actOrdinals.Count} distinct) by capture-local ordinal");
        }
    }

    private static bool TryCanonicalizeAutoGuidGetRows(
        InvokeEvent expInv,
        InvokeEvent actInv,
        JsonNode expNode,
        JsonNode actNode,
        HashSet<int> guidOrdinals,
        AutoGuidCaptureTracker expTracker,
        AutoGuidCaptureTracker actTracker,
        Dictionary<Guid, int> expOrdinals,
        Dictionary<Guid, int> actOrdinals,
        out int canonicalizedCount,
        out int differingCount)
    {
        canonicalizedCount = 0;
        differingCount = 0;
        if (expInv.Result is not { Vt: 8204, Unsupported: null, Array: { } expArr }
            || actInv.Result is not { Vt: 8204, Unsupported: null, Array: { } actArr }
            || expArr.ElementVt != 12
            || actArr.ElementVt != 12
            || expArr.ElementOrder is not (null or "dim1-fastest")
            || actArr.ElementOrder is not (null or "dim1-fastest")
            || expArr.Bounds.Count != 2
            || actArr.Bounds.Count != 2
            || expArr.Bounds[0].LowerBound != 0
            || actArr.Bounds[0].LowerBound != 0
            || expArr.Bounds[0].Count != actArr.Bounds[0].Count
            || expArr.Bounds[1].LowerBound != 0
            || actArr.Bounds[1].LowerBound != 0
            || expArr.Bounds[1].Count != actArr.Bounds[1].Count
            || expArr.Elements is null
            || actArr.Elements is null)
        {
            return false;
        }

        int colCount = checked((int)expArr.Bounds[0].Count);
        int rowCount = checked((int)expArr.Bounds[1].Count);
        int total = checked(colCount * rowCount);
        if (expArr.Elements.Count != total || actArr.Elements.Count != total)
        {
            return false;
        }
        if (expNode is not JsonObject expObj || actNode is not JsonObject actObj
            || expObj["result"] is not JsonObject expResObj || actObj["result"] is not JsonObject actResObj
            || expResObj["array"] is not JsonObject expArrObj || actResObj["array"] is not JsonObject actArrObj
            || expArrObj["elements"] is not JsonArray expElems || actArrObj["elements"] is not JsonArray actElems
            || expElems.Count != total || actElems.Count != total)
        {
            return false;
        }

        int[] sortedCols = [.. guidOrdinals.Where(c => c >= 0 && c < colCount).Order()];
        for (int r = 0; r < rowCount; r++)
        {
            int rowBase = r * colCount;
            foreach (int col in sortedCols)
            {
                int idx = rowBase + col;
                if (TryReadGeneratedGuidValue(expArr.Elements[idx], out Guid eg, out GuidWireFormat ef)
                    && TryReadGeneratedGuidValue(actArr.Elements[idx], out Guid ag, out GuidWireFormat af)
                    && ef == af
                    && !expTracker.IsExplicitLiteralGuid(eg)
                    && !actTracker.IsExplicitLiteralGuid(ag)
                    && expElems[idx] is JsonObject en
                    && actElems[idx] is JsonObject an)
                {
                    int eo = AssignGuidOrdinal(expOrdinals, eg);
                    int ao = AssignGuidOrdinal(actOrdinals, ag);
                    RewriteGuidJsonNode(en, ef, eo);
                    RewriteGuidJsonNode(an, af, ao);
                    canonicalizedCount++;
                    if (eg != ag)
                    {
                        differingCount++;
                    }
                }
            }
        }

        return canonicalizedCount > 0;
    }

    private static int AssignGuidOrdinal(Dictionary<Guid, int> map, Guid value)
    {
        if (!map.TryGetValue(value, out int ord))
        {
            ord = map.Count + 1;
            map[value] = ord;
        }
        return ord;
    }

    private static bool TryReadGeneratedGuidValue(CapturedValue val, out Guid guid, out GuidWireFormat format)
    {
        guid = Guid.Empty;
        format = GuidWireFormat.None;
        if (val.Unsupported is not null)
        {
            return false;
        }
        if (val.Vt == 8 && TryReadCapturedBstr(val, out string text))
        {
            // Strict DAO/ACE format: "{guid {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}}" (45 chars, uppercase hex).
            if (text.Length == 45
                && text.StartsWith("{guid {", StringComparison.Ordinal)
                && text.EndsWith("}}", StringComparison.Ordinal)
                && TryParseStrictUppercaseHyphenGuid(text.AsSpan(7, 36), out Guid daoGuid)
                && daoGuid != Guid.Empty)
            {
                guid = daoGuid;
                format = GuidWireFormat.DaoBraceBstr;
                return true;
            }
            // Strict ADO adGUID format: "{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}" (38 chars, uppercase hex).
            if (text.Length == 38
                && text[0] == '{'
                && text[^1] == '}'
                && TryParseStrictUppercaseHyphenGuid(text.AsSpan(1, 36), out Guid adoGuid)
                && adoGuid != Guid.Empty)
            {
                guid = adoGuid;
                format = GuidWireFormat.AdoBraceBstr;
                return true;
            }
            return false;
        }
        if (val.Vt == 8209
            && val.Array is { ElementVt: 17, Bounds.Count: 1, Bytes: { Length: 32 } hex } arr
            && arr.Bounds[0].LowerBound == 0
            && arr.Bounds[0].Count == 16)
        {
            try
            {
                byte[] bytes = Convert.FromHexString(hex);
                if (bytes.Length == 16)
                {
                    Guid g = new(bytes);
                    if (g != Guid.Empty)
                    {
                        guid = g;
                        format = GuidWireFormat.Ui1Array16;
                        return true;
                    }
                }
            }
            catch (FormatException)
            {
            }
        }
        return false;
    }

    private static bool TryParseStrictUppercaseHyphenGuid(ReadOnlySpan<char> span, out Guid guid)
    {
        guid = Guid.Empty;
        if (span.Length != 36
            || span[8] != '-'
            || span[13] != '-'
            || span[18] != '-'
            || span[23] != '-')
        {
            return false;
        }
        for (int i = 0; i < 36; i++)
        {
            if (i is 8 or 13 or 18 or 23)
            {
                continue;
            }
            char c = span[i];
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
            {
                return false;
            }
        }
        return Guid.TryParseExact(span, "D", out guid);
    }

    private static void RewriteGuidJsonNode(JsonObject resultNode, GuidWireFormat format, int ordinal)
    {
        if (format is GuidWireFormat.DaoBraceBstr or GuidWireFormat.AdoBraceBstr)
        {
            string canonical = format == GuidWireFormat.DaoBraceBstr
                ? $"{{guid {{<generated-guid#{ordinal}>}}}}"
                : $"{{<generated-guid#{ordinal}>}}";
            byte[] utf16 = Encoding.Unicode.GetBytes(canonical);
            if (resultNode.ContainsKey("text"))
            {
                resultNode["text"] = canonical;
            }
            if (resultNode.ContainsKey("byteLength"))
            {
                resultNode["byteLength"] = utf16.Length;
            }
            if (resultNode.ContainsKey("bytes"))
            {
                resultNode["bytes"] = Convert.ToHexStringLower(utf16);
            }
        }
        else if (format == GuidWireFormat.Ui1Array16 && resultNode["array"] is JsonObject arrObj)
        {
            arrObj["bytes"] = $"<generated-guid-bytes#{ordinal}>";
        }
    }

    private static bool IsBareGenGuidCall(ReadOnlySpan<char> expr)
    {
        expr = expr.Trim();
        while (expr.Length >= 2 && expr[0] == '(' && expr[^1] == ')' && HasBalancedOuterParens(expr))
        {
            expr = expr[1..^1].Trim();
        }
        if (!expr.StartsWith("GenGUID", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        ReadOnlySpan<char> tail = expr[7..].Trim();
        return tail.Length >= 2 && tail[0] == '(' && tail[^1] == ')' && tail[1..^1].Trim().IsEmpty;
    }

    private static bool HasBalancedOuterParens(ReadOnlySpan<char> span)
    {
        int depth = 0;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] == '(')
            {
                depth++;
            }
            else if (span[i] == ')')
            {
                depth--;
                if (depth == 0 && i < span.Length - 1)
                {
                    return false;
                }
            }
        }
        return depth == 0;
    }

    private static bool TryReadSqlIdentifier(ReadOnlySpan<char> span, ref int pos, out string ident)
    {
        SkipWhitespace(span, ref pos);
        if (pos >= span.Length)
        {
            ident = "";
            return false;
        }
        char ch = span[pos];
        if (ch == '[')
        {
            int end = span[(pos + 1)..].IndexOf(']');
            if (end < 0)
            {
                ident = "";
                return false;
            }
            ident = span.Slice(pos + 1, end).ToString();
            pos += end + 2;
            SkipWhitespace(span, ref pos);
            return ident.Length > 0;
        }
        if (ch is '`' or '"')
        {
            int end = span[(pos + 1)..].IndexOf(ch);
            if (end < 0)
            {
                ident = "";
                return false;
            }
            ident = span.Slice(pos + 1, end).ToString();
            pos += end + 2;
            SkipWhitespace(span, ref pos);
            return ident.Length > 0;
        }
        int start = pos;
        while (pos < span.Length && IsIdentChar(span[pos]))
        {
            pos++;
        }
        if (pos == start)
        {
            ident = "";
            return false;
        }
        ident = span[start..pos].ToString();
        SkipWhitespace(span, ref pos);
        return true;
    }

    private static List<string>? SplitTopLevelCommaItems(ReadOnlySpan<char> span)
    {
        var items = new List<string>();
        int start = 0;
        int depth = 0;
        char quote = '\0';
        bool inBracket = false;
        for (int i = 0; i < span.Length; i++)
        {
            char ch = span[i];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    if (i + 1 < span.Length && span[i + 1] == quote)
                    {
                        i++;
                        continue;
                    }
                    quote = '\0';
                }
                continue;
            }
            if (inBracket)
            {
                if (ch == ']')
                {
                    inBracket = false;
                }
                continue;
            }
            if (ch is '\'' or '"' or '#')
            {
                quote = ch;
                continue;
            }
            if (ch == '[')
            {
                inBracket = true;
                continue;
            }
            if (ch == '(')
            {
                depth++;
                continue;
            }
            if (ch == ')')
            {
                if (depth == 0)
                {
                    return null;
                }
                depth--;
                continue;
            }
            if (ch == ',' && depth == 0)
            {
                items.Add(span[start..i].ToString());
                start = i + 1;
            }
        }
        if (quote != '\0' || inBracket || depth != 0)
        {
            return null;
        }
        items.Add(span[start..].ToString());
        return items;
    }

    private static bool TryExtractParenthesizedGroup(ReadOnlySpan<char> span, ref int pos, out ReadOnlySpan<char> inner)
    {
        SkipWhitespace(span, ref pos);
        if (pos >= span.Length || span[pos] != '(')
        {
            inner = default;
            return false;
        }
        int start = pos + 1;
        int depth = 1;
        char quote = '\0';
        bool inBracket = false;
        pos++;
        while (pos < span.Length && depth > 0)
        {
            char ch = span[pos];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    if (pos + 1 < span.Length && span[pos + 1] == quote)
                    {
                        pos += 2;
                        continue;
                    }
                    quote = '\0';
                }
                pos++;
                continue;
            }
            if (inBracket)
            {
                if (ch == ']')
                {
                    inBracket = false;
                }
                pos++;
                continue;
            }
            if (ch is '\'' or '"' or '#')
            {
                quote = ch;
                pos++;
                continue;
            }
            if (ch == '[')
            {
                inBracket = true;
                pos++;
                continue;
            }
            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                depth--;
                if (depth == 0)
                {
                    inner = span[start..pos];
                    pos++;
                    return true;
                }
            }
            pos++;
        }
        inner = default;
        return false;
    }

    private static bool ColumnDefHasDefaultGenGuidOrAutoIncrement(ReadOnlySpan<char> rest)
    {
        int pos = 0;
        int depth = 0;
        char quote = '\0';
        bool inBracket = false;
        while (pos < rest.Length)
        {
            char ch = rest[pos];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    if (pos + 1 < rest.Length && rest[pos + 1] == quote)
                    {
                        pos += 2;
                        continue;
                    }
                    quote = '\0';
                }
                pos++;
                continue;
            }
            if (inBracket)
            {
                if (ch == ']')
                {
                    inBracket = false;
                }
                pos++;
                continue;
            }
            if (ch is '\'' or '"' or '#')
            {
                quote = ch;
                pos++;
                continue;
            }
            if (ch == '[')
            {
                inBracket = true;
                pos++;
                continue;
            }
            if (ch == '(')
            {
                depth++;
                pos++;
                continue;
            }
            if (ch == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }
                pos++;
                continue;
            }
            if (depth == 0 && (pos == 0 || !IsIdentChar(rest[pos - 1])))
            {
                if (StartsWithKeyword(rest[pos..], "AUTOINCREMENT"))
                {
                    return true;
                }
                if (StartsWithKeyword(rest[pos..], "DEFAULT"))
                {
                    int afterDefault = pos + 7;
                    SkipWhitespace(rest, ref afterDefault);
                    if (afterDefault < rest.Length)
                    {
                        ReadOnlySpan<char> defaultSlice = rest[afterDefault..].TrimStart();
                        if (StartsWithGenGuidExpression(defaultSlice))
                        {
                            return true;
                        }
                    }
                }
            }
            pos++;
        }
        return false;
    }

    private static bool StartsWithGenGuidExpression(ReadOnlySpan<char> slice)
    {
        int parenDepth = 0;
        while (slice.Length > 0 && slice[0] == '(')
        {
            parenDepth++;
            slice = slice[1..].TrimStart();
        }
        if (!slice.StartsWith("GenGUID", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        slice = slice[7..].TrimStart();
        if (slice.Length < 2 || slice[0] != '(')
        {
            return false;
        }
        slice = slice[1..].TrimStart();
        if (slice.Length == 0 || slice[0] != ')')
        {
            return false;
        }
        slice = slice[1..].TrimStart();
        while (parenDepth > 0)
        {
            if (slice.Length == 0 || slice[0] != ')')
            {
                return false;
            }
            parenDepth--;
            slice = slice[1..].TrimStart();
        }
        return slice.IsEmpty
            || StartsWithKeyword(slice, "NOT")
            || StartsWithKeyword(slice, "NULL")
            || StartsWithKeyword(slice, "CONSTRAINT")
            || StartsWithKeyword(slice, "PRIMARY")
            || StartsWithKeyword(slice, "UNIQUE")
            || StartsWithKeyword(slice, "CHECK")
            || StartsWithKeyword(slice, "REFERENCES");
    }

    private static bool IsTruthyComBoolOrInt(CapturedValue val)
    {
        if (val.Vt == 11 && val.Integer is { } boolRaw)
        {
            return int.TryParse(boolRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int b) && b != 0;
        }
        return TryReadCapturedInt32(val, out int n) && n != 0;
    }

    private static bool IsAutoGenerateAdoxPropertyName(string name) =>
        string.Equals(name, "Jet OLEDB:AutoGenerate", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Autoincrement", StringComparison.OrdinalIgnoreCase);

    private sealed class AutoGuidTableSchema
    {
        public List<string> Columns { get; } = [];
        public HashSet<string> GuidColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> AutoGuidColumns { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> AutoPopulatedColumns { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void AddColumn(string name, bool isGuid, bool isAutoGuid)
        {
            if (!Columns.Any(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase)))
            {
                Columns.Add(name);
            }
            if (isGuid)
            {
                GuidColumns.Add(name);
                if (isAutoGuid)
                {
                    AutoGuidColumns.Add(name);
                }
            }
        }

        public void DropColumn(string name)
        {
            Columns.RemoveAll(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
            GuidColumns.Remove(name);
            AutoGuidColumns.Remove(name);
            AutoPopulatedColumns.Remove(name);
        }

        public AutoGuidTableSchema Clone()
        {
            var copy = new AutoGuidTableSchema();
            copy.Columns.AddRange(Columns);
            copy.GuidColumns.UnionWith(GuidColumns);
            copy.AutoGuidColumns.UnionWith(AutoGuidColumns);
            copy.AutoPopulatedColumns.UnionWith(AutoPopulatedColumns);
            return copy;
        }
    }

    private sealed class DraftTableState
    {
        public string Name { get; set; } = "";
        public AutoGuidTableSchema Schema { get; } = new();
    }

    private sealed class DraftDaoFieldState(string name, bool isGuid)
    {
        public string Name { get; set; } = name;
        public bool IsGuid { get; set; } = isGuid;
        public bool IsAutoGuid { get; set; }
    }

    private sealed record RecordsetTargetTableInfo(
        string DbPath,
        string TableName,
        IReadOnlyList<string?> ProjectedCols,
        Dictionary<string, string?> AliasToBaseCol);

    private sealed class AutoGuidCaptureTracker(string attemptDirectory)
    {
        private readonly string _attemptBackslash = attemptDirectory.TrimEnd('\\', '/').Replace('/', '\\');
        private readonly string _attemptForward = attemptDirectory.TrimEnd('\\', '/').Replace('\\', '/');

        private readonly Dictionary<string, string> _bindTypeIid = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _bindIdentity = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _dbPathByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _dbPathByIdentity = new(StringComparer.Ordinal);

        // Per-DB tracked schemas: dbPath -> (tableName -> schema)
        private readonly Dictionary<string, Dictionary<string, AutoGuidTableSchema>> _tablesByDb = new(StringComparer.OrdinalIgnoreCase);

        // Any literal GUID explicitly written via INSERT / UPDATE / Field.Value put is never normalized.
        private readonly HashSet<Guid> _explicitLiteralGuids = [];

        // ADO Connection -> Properties -> Property("Data Source") parent chain.
        private readonly Dictionary<string, string> _adoPropsOwnerConn = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _adoDataSourcePropOwnerConn = new(StringComparer.Ordinal);

        // ADOX / DAO draft table & column/field tracking.
        private readonly Dictionary<string, DraftTableState> _draftTableByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DraftTableState> _draftTableByIdentity = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DraftTableState> _draftColsOwnerByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (DraftTableState Table, string ColumnName)> _adoxColRefByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (DraftTableState Table, string ColumnName)> _adoxColPropsByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (DraftTableState Table, string ColumnName)> _adoxAutoGenPropByBind = new(StringComparer.Ordinal);

        // Standalone ADOX.Column (CreateEvent ADOX.Column -> Append(colObj)) support.
        private readonly Dictionary<string, DraftDaoFieldState> _standaloneAdoxColByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DraftDaoFieldState> _standaloneAdoxColByIdentity = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DraftDaoFieldState> _standaloneAdoxColPropsByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DraftDaoFieldState> _standaloneAdoxAutoGenPropByBind = new(StringComparer.Ordinal);

        // DAO CreateTableDef / CreateField tracking.
        private readonly Dictionary<string, DraftDaoFieldState> _draftDaoFieldByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DraftDaoFieldState> _draftDaoFieldByIdentity = new(StringComparer.Ordinal);

        // Committed TableDef / ADOX.Table schema-mutation invalidation tracking (Gate 4 Major 2).
        private readonly Dictionary<string, (string DbPath, string TableName)> _committedTableByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string DbPath, string TableName)> _committedColsOwnerByBind = new(StringComparer.Ordinal);

        // Recordset -> Fields -> Field tracking + AddNew tracking.
        private readonly Dictionary<string, AutoGuidSelectColumns> _autoColsByRsBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AutoGuidSelectColumns> _autoColsByFieldsBind = new(StringComparer.Ordinal);
        private readonly HashSet<string> _autoGuidFieldBinds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, RecordsetTargetTableInfo> _rsTargetTableByBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _rsAddNewAssignedCols = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _fieldsOwnerRs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string FieldsBind, string? ColName, int? ColOrdinal)> _fieldMetaByBind = new(StringComparer.Ordinal);

        public bool IsExplicitLiteralGuid(Guid guid) => _explicitLiteralGuids.Contains(guid);

        public AutoGuidReadKind Observe(CaptureEvent[] events, int index, out HashSet<int>? getRowsCols)
        {
            getRowsCols = null;
            CaptureEvent e = events[index];
            switch (e)
            {
                case CreateEvent create when !string.IsNullOrEmpty(create.Bind):
                    ClearBind(create.Bind);
                    if (create.Object?.TypeIid is { Length: > 0 } createIid)
                    {
                        _bindTypeIid[create.Bind] = createIid;
                        if (create.Object.Identity is { Length: > 0 } id)
                        {
                            ClearStaleIdentity(id);
                            _bindIdentity[create.Bind] = id;
                            if (string.Equals(createIid, AdoxTableIid, StringComparison.OrdinalIgnoreCase))
                            {
                                var draft = new DraftTableState();
                                _draftTableByBind[create.Bind] = draft;
                                _draftTableByIdentity[id] = draft;
                            }
                            else if (string.Equals(createIid, AdoxColumnIid, StringComparison.OrdinalIgnoreCase))
                            {
                                var col = new DraftDaoFieldState("", isGuid: false);
                                _standaloneAdoxColByBind[create.Bind] = col;
                                _standaloneAdoxColByIdentity[id] = col;
                            }
                        }
                    }
                    return AutoGuidReadKind.None;

                case ReleaseEvent release when !string.IsNullOrEmpty(release.Target):
                    ClearBind(release.Target);
                    return AutoGuidReadKind.None;

                case InvokeEvent inv:
                    return ObserveInvoke(inv, out getRowsCols);

                default:
                    return AutoGuidReadKind.None;
            }
        }

        private AutoGuidReadKind ObserveInvoke(InvokeEvent inv, out HashSet<int>? getRowsCols)
        {
            getRowsCols = null;
            bool ok = string.Equals(inv.InvokeHresult, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase);
            string target = inv.Target ?? "";
            _bindTypeIid.TryGetValue(target, out string? targetIid);
            _dbPathByBind.TryGetValue(target, out string? targetDbPath);

            AutoGuidReadKind resultKind = AutoGuidReadKind.None;

            // 1. Classify reads against bindings established by prior events.
            if (ok)
            {
                if (string.Equals(inv.Member, "Value", StringComparison.OrdinalIgnoreCase) && inv.Args.Count == 0)
                {
                    if (_autoGuidFieldBinds.Contains(target))
                    {
                        resultKind = AutoGuidReadKind.FieldValue;
                    }
                }
                else if (string.Equals(inv.Member, "GetRows", StringComparison.OrdinalIgnoreCase)
                    && _autoColsByRsBind.TryGetValue(target, out AutoGuidSelectColumns? rsCols)
                    && rsCols.Ordinals.Count > 0
                    && (inv.Args.Count < 3 || inv.Args[2].Vt is 0 or 10))
                {
                    getRowsCols = rsCols.Ordinals;
                    resultKind = AutoGuidReadKind.GetRows;
                }
            }

            // 2. Track DB paths, draft schema mutations, DDL/DML, and AddNew/Update writes.
            string? createdOrOpenedDbPath = null;
            if (ok)
            {
                if (string.Equals(inv.Member, "CreateDatabase", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string rawCreatePath))
                {
                    createdOrOpenedDbPath = NormalizeDbPath(rawCreatePath);
                    _tablesByDb.Remove(createdOrOpenedDbPath);
                }
                else if (string.Equals(inv.Member, "OpenDatabase", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string rawOpenPath))
                {
                    createdOrOpenedDbPath = NormalizeDbPath(rawOpenPath);
                }
                else if (string.Equals(inv.Member, "Create", StringComparison.OrdinalIgnoreCase)
                    && targetIid is not null
                    && string.Equals(targetIid, AdoxCatalogIid, StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string catConn))
                {
                    string rawPath = TryExtractDataSourceFromConnectionString(catConn) ?? catConn;
                    if (!string.IsNullOrWhiteSpace(rawPath))
                    {
                        createdOrOpenedDbPath = NormalizeDbPath(rawPath);
                        _tablesByDb.Remove(createdOrOpenedDbPath);
                        SetBindDbPath(target, createdOrOpenedDbPath);
                    }
                }
                else if (string.Equals(inv.Member, "ActiveConnection", StringComparison.OrdinalIgnoreCase)
                    && targetIid is not null
                    && string.Equals(targetIid, AdoxCatalogIid, StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1)
                {
                    if (inv.Args[0].Identity is { Length: > 0 } connId
                        && _dbPathByIdentity.TryGetValue(connId, out string? connDbPath))
                    {
                        SetBindDbPath(target, connDbPath);
                    }
                    else if (TryReadCapturedBstr(inv.Args[0], out string activeConnStr)
                        && TryExtractDataSourceFromConnectionString(activeConnStr) is { } activeDs)
                    {
                        SetBindDbPath(target, NormalizeDbPath(activeDs));
                    }
                }
                else if (string.Equals(inv.Member, "ConnectionString", StringComparison.OrdinalIgnoreCase)
                    && targetIid is not null
                    && string.Equals(targetIid, AdoConnectionIid, StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string cnStr)
                    && TryExtractDataSourceFromConnectionString(cnStr) is { } cnDs)
                {
                    SetBindDbPath(target, NormalizeDbPath(cnDs));
                }
                else if (string.Equals(inv.Member, "Value", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && _adoDataSourcePropOwnerConn.TryGetValue(target, out string? ownerConn)
                    && TryReadCapturedBstr(inv.Args[0], out string propDs)
                    && !string.IsNullOrWhiteSpace(propDs))
                {
                    SetBindDbPath(ownerConn, NormalizeDbPath(propDs));
                }
                else if (string.Equals(inv.Member, "Open", StringComparison.OrdinalIgnoreCase)
                    && targetIid is not null
                    && string.Equals(targetIid, AdoConnectionIid, StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string openConnStr)
                    && TryExtractDataSourceFromConnectionString(openConnStr) is { } openDs)
                {
                    SetBindDbPath(target, NormalizeDbPath(openDs));
                }
                else if (string.Equals(inv.Member, "Name", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string objName))
                {
                    if (_draftTableByBind.TryGetValue(target, out DraftTableState? draftTbl))
                    {
                        draftTbl.Name = objName;
                    }
                    else if (_standaloneAdoxColByBind.TryGetValue(target, out DraftDaoFieldState? saCol))
                    {
                        saCol.Name = objName;
                    }
                }
                else if (string.Equals(inv.Member, "Type", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedInt32(inv.Args[0], out int colType)
                    && _standaloneAdoxColByBind.TryGetValue(target, out DraftDaoFieldState? typedSaCol))
                {
                    typedSaCol.IsGuid = colType == 72;
                    if (!typedSaCol.IsGuid)
                    {
                        typedSaCol.IsAutoGuid = false;
                    }
                }
                else if (string.Equals(inv.Member, "Attributes", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedInt32(inv.Args[0], out int attrVal)
                    && _draftDaoFieldByBind.TryGetValue(target, out DraftDaoFieldState? daoFld)
                    && daoFld.IsGuid)
                {
                    daoFld.IsAutoGuid = (attrVal & 16) != 0;
                }
                else if (string.Equals(inv.Member, "DefaultValue", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string defVal)
                    && _draftDaoFieldByBind.TryGetValue(target, out DraftDaoFieldState? daoDefFld)
                    && daoDefFld.IsGuid)
                {
                    if (IsBareGenGuidCall(defVal.AsSpan()))
                    {
                        daoDefFld.IsAutoGuid = true;
                    }
                }
                else if (string.Equals(inv.Member, "Value", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1)
                {
                    if (_adoxAutoGenPropByBind.TryGetValue(target, out (DraftTableState Table, string ColumnName) propTarget))
                    {
                        if (propTarget.Table.Schema.GuidColumns.Contains(propTarget.ColumnName))
                        {
                            if (IsTruthyComBoolOrInt(inv.Args[0]))
                            {
                                propTarget.Table.Schema.AutoGuidColumns.Add(propTarget.ColumnName);
                            }
                            else
                            {
                                propTarget.Table.Schema.AutoGuidColumns.Remove(propTarget.ColumnName);
                            }
                        }
                    }
                    else if (_standaloneAdoxAutoGenPropByBind.TryGetValue(target, out DraftDaoFieldState? saPropTarget)
                        && saPropTarget.IsGuid)
                    {
                        saPropTarget.IsAutoGuid = IsTruthyComBoolOrInt(inv.Args[0]);
                    }
                    else if (_fieldMetaByBind.TryGetValue(target, out (string FieldsBind, string? ColName, int? ColOrdinal) fldMeta))
                    {
                        RecordExplicitLiteralGuidFromValue(inv.Args[0]);
                        if (_fieldsOwnerRs.TryGetValue(fldMeta.FieldsBind, out string? ownerRs)
                            && _rsAddNewAssignedCols.TryGetValue(ownerRs, out HashSet<string>? assigned)
                            && _rsTargetTableByBind.TryGetValue(ownerRs, out RecordsetTargetTableInfo? rsTarget))
                        {
                            if (!string.IsNullOrEmpty(fldMeta.ColName))
                            {
                                if (rsTarget.AliasToBaseCol.TryGetValue(fldMeta.ColName, out string? mappedBase)
                                    && !string.IsNullOrEmpty(mappedBase))
                                {
                                    assigned.Add(mappedBase);
                                }
                                else
                                {
                                    assigned.Add(fldMeta.ColName);
                                }
                            }
                            else if (fldMeta.ColOrdinal is int ord
                                && ord >= 0
                                && ord < rsTarget.ProjectedCols.Count
                                && rsTarget.ProjectedCols[ord] is { Length: > 0 } projColName)
                            {
                                assigned.Add(projColName);
                            }
                            else
                            {
                                assigned.Add("*");
                            }
                        }
                    }
                }
                else if (string.Equals(inv.Member, "Append", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1)
                {
                    if (_draftColsOwnerByBind.TryGetValue(target, out DraftTableState? colsOwner))
                    {
                        if (targetIid is not null && string.Equals(targetIid, AdoxColumnsIid, StringComparison.OrdinalIgnoreCase))
                        {
                            if (TryReadCapturedBstr(inv.Args[0], out string adoxColName))
                            {
                                bool isGuid = inv.Args.Count >= 2 && TryReadCapturedInt32(inv.Args[1], out int adoxType) && adoxType == 72;
                                colsOwner.Schema.AddColumn(adoxColName, isGuid, isAutoGuid: false);
                            }
                            else if (inv.Args[0].Identity is { Length: > 0 } adoxColId
                                && _standaloneAdoxColByIdentity.TryGetValue(adoxColId, out DraftDaoFieldState? adoxColObj)
                                && !string.IsNullOrEmpty(adoxColObj.Name))
                            {
                                colsOwner.Schema.AddColumn(adoxColObj.Name, adoxColObj.IsGuid, adoxColObj.IsAutoGuid);
                            }
                        }
                        else if (inv.Args[0].Identity is { Length: > 0 } daoFldId
                            && _draftDaoFieldByIdentity.TryGetValue(daoFldId, out DraftDaoFieldState? appendedDaoFld))
                        {
                            colsOwner.Schema.AddColumn(appendedDaoFld.Name, appendedDaoFld.IsGuid, appendedDaoFld.IsAutoGuid);
                        }
                    }
                    else if (_committedColsOwnerByBind.TryGetValue(target, out (string DbPath, string TableName) committedColsOwner))
                    {
                        InvalidateTrackedTableSchema(committedColsOwner.DbPath, committedColsOwner.TableName);
                    }
                    else if (targetDbPath is not null
                        && targetIid is not null
                        && (string.Equals(targetIid, AdoxTablesIid, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(targetIid, DaoTableDefsIid, StringComparison.OrdinalIgnoreCase))
                        && inv.Args[0].Identity is { Length: > 0 } tableId
                        && _draftTableByIdentity.TryGetValue(tableId, out DraftTableState? committedDraft)
                        && !string.IsNullOrWhiteSpace(committedDraft.Name))
                    {
                        GetOrCreateDbTables(targetDbPath)[committedDraft.Name] = committedDraft.Schema.Clone();
                    }
                }
                else if (string.Equals(inv.Member, "Delete", StringComparison.OrdinalIgnoreCase))
                {
                    if (_committedColsOwnerByBind.TryGetValue(target, out (string DbPath, string TableName) delColsOwner))
                    {
                        InvalidateTrackedTableSchema(delColsOwner.DbPath, delColsOwner.TableName);
                    }
                    else if (targetDbPath is not null
                        && targetIid is not null
                        && (string.Equals(targetIid, AdoxTablesIid, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(targetIid, DaoTableDefsIid, StringComparison.OrdinalIgnoreCase)))
                    {
                        string delTbl = inv.Args.Count >= 1 && TryReadCapturedBstr(inv.Args[0], out string tn) ? tn : "";
                        InvalidateTrackedTableSchema(targetDbPath, delTbl);
                    }
                }
                else if (string.Equals(inv.Member, "Execute", StringComparison.OrdinalIgnoreCase)
                    && targetDbPath is not null
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string execSql))
                {
                    ObserveExecutedSql(targetDbPath, execSql);
                }
                else if (string.Equals(inv.Member, "AddNew", StringComparison.OrdinalIgnoreCase)
                    && _rsTargetTableByBind.ContainsKey(target))
                {
                    _rsAddNewAssignedCols[target] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
                else if (string.Equals(inv.Member, "CancelUpdate", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "Edit", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "MoveFirst", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "MoveNext", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "MovePrevious", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "MoveLast", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "Move", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "Requery", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "Resync", StringComparison.OrdinalIgnoreCase))
                {
                    _rsAddNewAssignedCols.Remove(target);
                }
                else if (string.Equals(inv.Member, "Update", StringComparison.OrdinalIgnoreCase)
                    && _rsAddNewAssignedCols.Remove(target, out HashSet<string>? assignedCols)
                    && _rsTargetTableByBind.TryGetValue(target, out RecordsetTargetTableInfo? addTarget)
                    && TryGetTableSchema(addTarget.DbPath, addTarget.TableName, out AutoGuidTableSchema? addSchema))
                {
                    if (!assignedCols.Contains("*"))
                    {
                        foreach (string autoCol in addSchema.AutoGuidColumns)
                        {
                            if (!assignedCols.Contains(autoCol))
                            {
                                addSchema.AutoPopulatedColumns.Add(autoCol);
                            }
                        }
                    }
                }
            }

            // Refresh targetDbPath in case Connection.Open / Catalog.Create / ActiveConnection just updated it.
            _dbPathByBind.TryGetValue(target, out targetDbPath);

            // 3. Recordset Close / Open invalidation.
            if (string.Equals(inv.Member, "Close", StringComparison.OrdinalIgnoreCase))
            {
                InvalidateRecordsetState(target);
            }
            else if (string.Equals(inv.Member, "Open", StringComparison.OrdinalIgnoreCase))
            {
                InvalidateRecordsetState(target);
                if (ok
                    && targetIid is not null
                    && string.Equals(targetIid, AdoRecordsetIid, StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string openSql))
                {
                    string? rsDbPath = targetDbPath;
                    if (inv.Args.Count >= 2)
                    {
                        if (inv.Args[1].Identity is { Length: > 0 } cnId && _dbPathByIdentity.TryGetValue(cnId, out string? cnPath))
                        {
                            rsDbPath = cnPath;
                        }
                        else if (TryReadCapturedBstr(inv.Args[1], out string rsConnStr)
                            && TryExtractDataSourceFromConnectionString(rsConnStr) is { } rsDs)
                        {
                            rsDbPath = NormalizeDbPath(rsDs);
                        }
                    }
                    if (rsDbPath is not null)
                    {
                        SetBindDbPath(target, rsDbPath);
                        BindRecordsetQuery(target, rsDbPath, openSql);
                    }
                }
            }

            // 4. Update bound result tracking.
            if (!string.IsNullOrEmpty(inv.Bind))
            {
                string bind = inv.Bind;
                ClearBind(bind);
                if (ok && inv.Result?.TypeIid is { Length: > 0 } resIid)
                {
                    _bindTypeIid[bind] = resIid;
                    if (inv.Result.Identity is { Length: > 0 } resId)
                    {
                        if (!IsIdentityHeldByAnyBind(resId))
                        {
                            ClearStaleIdentity(resId);
                        }
                        _bindIdentity[bind] = resId;
                    }

                    string? boundDbPath = createdOrOpenedDbPath ?? targetDbPath;
                    if (boundDbPath is not null && IsPathPropagatingIid(resIid))
                    {
                        SetBindDbPath(bind, boundDbPath);
                    }

                    if (string.Equals(inv.Member, "Properties", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(resIid, AdoPropertiesIid, StringComparison.OrdinalIgnoreCase))
                    {
                        if (targetIid is not null && string.Equals(targetIid, AdoConnectionIid, StringComparison.OrdinalIgnoreCase))
                        {
                            _adoPropsOwnerConn[bind] = target;
                        }
                        else if (_adoxColRefByBind.TryGetValue(target, out (DraftTableState Table, string ColumnName) colRef))
                        {
                            _adoxColPropsByBind[bind] = colRef;
                        }
                        else if (_standaloneAdoxColByBind.TryGetValue(target, out DraftDaoFieldState? saCol))
                        {
                            _standaloneAdoxColPropsByBind[bind] = saCol;
                        }
                    }
                    else if (string.Equals(inv.Member, "Columns", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(resIid, AdoxColumnsIid, StringComparison.OrdinalIgnoreCase))
                    {
                        if (_draftTableByBind.TryGetValue(target, out DraftTableState? adoxOwner))
                        {
                            _draftColsOwnerByBind[bind] = adoxOwner;
                        }
                        else if (_committedTableByBind.TryGetValue(target, out (string DbPath, string TableName) committedAdoxOwner))
                        {
                            _committedColsOwnerByBind[bind] = committedAdoxOwner;
                        }
                    }
                    else if ((string.Equals(inv.Member, "TableDefs", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(inv.Member, "Tables", StringComparison.OrdinalIgnoreCase))
                        && (string.Equals(resIid, DaoTableDefIid, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(resIid, AdoxTableIid, StringComparison.OrdinalIgnoreCase))
                        && boundDbPath is not null)
                    {
                        string tblName = inv.Args.Count >= 1 && TryReadCapturedBstr(inv.Args[0], out string tn) ? tn : "";
                        _committedTableByBind[bind] = (boundDbPath, tblName);
                    }
                    else if (string.Equals(inv.Member, "CreateTableDef", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(resIid, DaoTableDefIid, StringComparison.OrdinalIgnoreCase))
                    {
                        var draft = new DraftTableState();
                        if (inv.Args.Count >= 1 && TryReadCapturedBstr(inv.Args[0], out string tdName))
                        {
                            draft.Name = tdName;
                        }
                        _draftTableByBind[bind] = draft;
                        if (inv.Result.Identity is { Length: > 0 } tdId)
                        {
                            _draftTableByIdentity[tdId] = draft;
                        }
                    }
                    else if (string.Equals(inv.Member, "CreateField", StringComparison.OrdinalIgnoreCase)
                        && IsFieldIid(resIid)
                        && inv.Args.Count >= 2
                        && TryReadCapturedBstr(inv.Args[0], out string fldName)
                        && TryReadCapturedInt32(inv.Args[1], out int fldType))
                    {
                        var fld = new DraftDaoFieldState(fldName, isGuid: fldType == 15);
                        _draftDaoFieldByBind[bind] = fld;
                        if (inv.Result.Identity is { Length: > 0 } fldId)
                        {
                            _draftDaoFieldByIdentity[fldId] = fld;
                        }
                    }
                    else if ((string.Equals(inv.Member, "OpenRecordset", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(inv.Member, "Execute", StringComparison.OrdinalIgnoreCase))
                        && IsRecordsetIid(resIid)
                        && boundDbPath is not null
                        && inv.Args.Count >= 1
                        && TryReadCapturedBstr(inv.Args[0], out string rsSql))
                    {
                        BindRecordsetQuery(bind, boundDbPath, rsSql);
                    }
                    else if (string.Equals(inv.Member, "Fields", StringComparison.OrdinalIgnoreCase)
                        && IsFieldsIid(resIid))
                    {
                        if (_draftTableByBind.TryGetValue(target, out DraftTableState? daoTdOwner))
                        {
                            _draftColsOwnerByBind[bind] = daoTdOwner;
                        }
                        else if (_committedTableByBind.TryGetValue(target, out (string DbPath, string TableName) committedDaoOwner))
                        {
                            _committedColsOwnerByBind[bind] = committedDaoOwner;
                        }
                        else
                        {
                            _fieldsOwnerRs[bind] = target;
                            if (_autoColsByRsBind.TryGetValue(target, out AutoGuidSelectColumns? parentAutoCols))
                            {
                                _autoColsByFieldsBind[bind] = parentAutoCols;
                            }
                        }
                    }
                    else if (string.Equals(inv.Member, "Item", StringComparison.OrdinalIgnoreCase) && inv.Args.Count >= 1)
                    {
                        if ((string.Equals(resIid, DaoTableDefIid, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(resIid, AdoxTableIid, StringComparison.OrdinalIgnoreCase))
                            && targetIid is not null
                            && (string.Equals(targetIid, DaoTableDefsIid, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(targetIid, AdoxTablesIid, StringComparison.OrdinalIgnoreCase))
                            && boundDbPath is not null)
                        {
                            string tblName = TryReadCapturedBstr(inv.Args[0], out string tn) ? tn : "";
                            _committedTableByBind[bind] = (boundDbPath, tblName);
                        }
                        else if (string.Equals(resIid, AdoPropertyIid, StringComparison.OrdinalIgnoreCase))
                        {
                            if (_adoPropsOwnerConn.TryGetValue(target, out string? dsOwnerConn)
                                && TryReadCapturedBstr(inv.Args[0], out string adoPropName)
                                && string.Equals(adoPropName, "Data Source", StringComparison.OrdinalIgnoreCase))
                            {
                                _adoDataSourcePropOwnerConn[bind] = dsOwnerConn;
                            }
                            else if (_adoxColPropsByBind.TryGetValue(target, out (DraftTableState Table, string ColumnName) colPropOwner)
                                && TryReadCapturedBstr(inv.Args[0], out string adoxPropName)
                                && IsAutoGenerateAdoxPropertyName(adoxPropName))
                            {
                                _adoxAutoGenPropByBind[bind] = colPropOwner;
                            }
                            else if (_standaloneAdoxColPropsByBind.TryGetValue(target, out DraftDaoFieldState? saPropOwner)
                                && TryReadCapturedBstr(inv.Args[0], out string saPropName)
                                && IsAutoGenerateAdoxPropertyName(saPropName))
                            {
                                _standaloneAdoxAutoGenPropByBind[bind] = saPropOwner;
                            }
                        }
                        else if (string.Equals(resIid, AdoxColumnIid, StringComparison.OrdinalIgnoreCase)
                            && _draftColsOwnerByBind.TryGetValue(target, out DraftTableState? adoxColsTbl))
                        {
                            string? resolvedColName = null;
                            if (TryReadCapturedBstr(inv.Args[0], out string byName))
                            {
                                resolvedColName = byName;
                            }
                            else if (TryReadCapturedInt32(inv.Args[0], out int byOrd)
                                && byOrd >= 0 && byOrd < adoxColsTbl.Schema.Columns.Count)
                            {
                                resolvedColName = adoxColsTbl.Schema.Columns[byOrd];
                            }
                            if (!string.IsNullOrEmpty(resolvedColName))
                            {
                                _adoxColRefByBind[bind] = (adoxColsTbl, resolvedColName);
                            }
                        }
                        else if (IsFieldIid(resIid))
                        {
                            string? itemName = TryReadCapturedBstr(inv.Args[0], out string n) ? n : null;
                            int? itemOrd = TryReadCapturedInt32(inv.Args[0], out int o) ? o : null;
                            _fieldMetaByBind[bind] = (target, itemName, itemOrd);

                            if (_autoColsByFieldsBind.TryGetValue(target, out AutoGuidSelectColumns? autoCols)
                                && ((itemOrd is int ordVal && autoCols.Ordinals.Contains(ordVal))
                                    || (itemName is not null && autoCols.Names.Contains(itemName))))
                            {
                                _autoGuidFieldBinds.Add(bind);
                            }
                        }
                    }
                }
            }

            return resultKind;
        }

        private void ObserveExecutedSql(string dbPath, string sql)
        {
            RecordExplicitLiteralGuidsFromText(sql);
            ReadOnlySpan<char> span = sql.AsSpan().TrimStart();
            int pos = 0;
            if (TryConsumeKeyword(span, ref pos, "CREATE") && TryConsumeKeyword(span, ref pos, "TABLE"))
            {
                if (TryReadSqlIdentifier(span, ref pos, out string tableName)
                    && TryExtractParenthesizedGroup(span, ref pos, out ReadOnlySpan<char> body)
                    && SplitTopLevelCommaItems(body) is { } items)
                {
                    var schema = new AutoGuidTableSchema();
                    foreach (string rawItem in items)
                    {
                        ReadOnlySpan<char> item = rawItem.AsSpan().Trim();
                        if (item.IsEmpty
                            || StartsWithKeyword(item, "CONSTRAINT")
                            || StartsWithKeyword(item, "PRIMARY")
                            || StartsWithKeyword(item, "UNIQUE")
                            || StartsWithKeyword(item, "FOREIGN")
                            || StartsWithKeyword(item, "CHECK"))
                        {
                            continue;
                        }
                        int ip = 0;
                        if (!TryReadSqlIdentifier(item, ref ip, out string colName))
                        {
                            continue;
                        }
                        if (!TryReadSqlIdentifier(item, ref ip, out string typeName))
                        {
                            schema.AddColumn(colName, isGuid: false, isAutoGuid: false);
                            continue;
                        }
                        bool isGuid = string.Equals(typeName, "UNIQUEIDENTIFIER", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(typeName, "GUID", StringComparison.OrdinalIgnoreCase);
                        bool isAuto = isGuid && ColumnDefHasDefaultGenGuidOrAutoIncrement(item[ip..]);
                        schema.AddColumn(colName, isGuid, isAuto);
                    }
                    GetOrCreateDbTables(dbPath)[tableName] = schema;
                }
                return;
            }

            pos = 0;
            if (TryConsumeKeyword(span, ref pos, "ALTER") && TryConsumeKeyword(span, ref pos, "TABLE"))
            {
                if (!TryReadSqlIdentifier(span, ref pos, out string tableName)
                    || !TryGetTableSchema(dbPath, tableName, out AutoGuidTableSchema? schema))
                {
                    return;
                }
                if (TryConsumeKeyword(span, ref pos, "ADD"))
                {
                    if (StartsWithKeyword(span[pos..], "CONSTRAINT")
                        || StartsWithKeyword(span[pos..], "PRIMARY")
                        || StartsWithKeyword(span[pos..], "UNIQUE")
                        || StartsWithKeyword(span[pos..], "FOREIGN")
                        || StartsWithKeyword(span[pos..], "CHECK"))
                    {
                        return;
                    }
                    // Gate 4 Major 2: multi-column ADD (`ALTER TABLE T ADD COLUMN A LONG, B TEXT(10)`)
                    // shifts/extends schema ordinals beyond a single column; fail closed by invalidating.
                    List<string>? addItems = SplitTopLevelCommaItems(span[pos..].Trim().TrimEnd(';'));
                    if (addItems is null || addItems.Count != 1)
                    {
                        InvalidateTrackedTableSchema(dbPath, tableName);
                        return;
                    }
                    TryConsumeKeyword(span, ref pos, "COLUMN");
                    if (TryReadSqlIdentifier(span, ref pos, out string colName)
                        && TryReadSqlIdentifier(span, ref pos, out string typeName))
                    {
                        bool isGuid = string.Equals(typeName, "UNIQUEIDENTIFIER", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(typeName, "GUID", StringComparison.OrdinalIgnoreCase);
                        bool isAuto = isGuid && ColumnDefHasDefaultGenGuidOrAutoIncrement(span[pos..]);
                        schema.AddColumn(colName, isGuid, isAuto);
                    }
                    else
                    {
                        InvalidateTrackedTableSchema(dbPath, tableName);
                    }
                }
                else if (TryConsumeKeyword(span, ref pos, "ALTER"))
                {
                    TryConsumeKeyword(span, ref pos, "COLUMN");
                    if (!TryReadSqlIdentifier(span, ref pos, out string colName))
                    {
                        return;
                    }
                    if (TryConsumeKeyword(span, ref pos, "SET") && TryConsumeKeyword(span, ref pos, "DEFAULT"))
                    {
                        ReadOnlySpan<char> expr = span[pos..].Trim().TrimEnd(';').Trim();
                        if (schema.GuidColumns.Contains(colName) && IsBareGenGuidCall(expr))
                        {
                            schema.AutoGuidColumns.Add(colName);
                        }
                        else
                        {
                            schema.AutoGuidColumns.Remove(colName);
                        }
                    }
                    else if (TryConsumeKeyword(span, ref pos, "DROP") && TryConsumeKeyword(span, ref pos, "DEFAULT"))
                    {
                        schema.AutoGuidColumns.Remove(colName);
                    }
                    else
                    {
                        // Gate 4 Major 2: `ALTER TABLE T ALTER COLUMN G <new-type>` without SET/DROP DEFAULT
                        // can change the column away from auto-GUID; fail closed on that column.
                        schema.GuidColumns.Remove(colName);
                        schema.AutoGuidColumns.Remove(colName);
                        schema.AutoPopulatedColumns.Remove(colName);
                    }
                }
                else if (TryConsumeKeyword(span, ref pos, "DROP"))
                {
                    if (StartsWithKeyword(span[pos..], "CONSTRAINT"))
                    {
                        return;
                    }
                    TryConsumeKeyword(span, ref pos, "COLUMN");
                    if (TryReadSqlIdentifier(span, ref pos, out string colName))
                    {
                        schema.DropColumn(colName);
                    }
                }
                return;
            }

            pos = 0;
            if (TryConsumeKeyword(span, ref pos, "DROP") && TryConsumeKeyword(span, ref pos, "TABLE"))
            {
                if (TryReadSqlIdentifier(span, ref pos, out string tableName)
                    && _tablesByDb.TryGetValue(dbPath, out Dictionary<string, AutoGuidTableSchema>? tables))
                {
                    tables.Remove(tableName);
                }
                return;
            }

            pos = 0;
            if (TryConsumeKeyword(span, ref pos, "INSERT"))
            {
                TryConsumeKeyword(span, ref pos, "INTO");
                if (!TryReadSqlIdentifier(span, ref pos, out string tableName)
                    || !TryGetTableSchema(dbPath, tableName, out AutoGuidTableSchema? schema)
                    || schema.AutoGuidColumns.Count == 0)
                {
                    return;
                }
                List<string>? insertCols = null;
                SkipWhitespace(span, ref pos);
                if (pos < span.Length && span[pos] == '(')
                {
                    if (!TryExtractParenthesizedGroup(span, ref pos, out ReadOnlySpan<char> colsSpan)
                        || SplitTopLevelCommaItems(colsSpan) is not { } rawCols)
                    {
                        return;
                    }
                    insertCols = new List<string>(rawCols.Count);
                    foreach (string rc in rawCols)
                    {
                        int cp = 0;
                        if (!TryReadSqlIdentifier(rc.AsSpan(), ref cp, out string cName))
                        {
                            return;
                        }
                        insertCols.Add(cName);
                    }
                }
                SkipWhitespace(span, ref pos);
                List<string>? valuesList = null;
                if (TryConsumeKeyword(span, ref pos, "VALUES")
                    && TryExtractParenthesizedGroup(span, ref pos, out ReadOnlySpan<char> valsSpan))
                {
                    valuesList = SplitTopLevelCommaItems(valsSpan);
                }

                if (insertCols is not null)
                {
                    foreach (string autoCol in schema.AutoGuidColumns.ToArray())
                    {
                        int colIdx = insertCols.FindIndex(c => string.Equals(c, autoCol, StringComparison.OrdinalIgnoreCase));
                        if (colIdx < 0)
                        {
                            schema.AutoPopulatedColumns.Add(autoCol);
                        }
                        else if (valuesList is not null && colIdx < valuesList.Count)
                        {
                            if (IsBareGenGuidCall(valuesList[colIdx].AsSpan()))
                            {
                                schema.AutoPopulatedColumns.Add(autoCol);
                            }
                        }
                        else
                        {
                            // Gate 4 Minor 7: `INSERT INTO T (..., G) SELECT ...` copies non-literal GUIDs
                            // whose values cannot be observed in SQL text; fail closed on that column.
                            schema.AutoGuidColumns.Remove(autoCol);
                            schema.AutoPopulatedColumns.Remove(autoCol);
                        }
                    }
                }
                else if (valuesList is not null && valuesList.Count == schema.Columns.Count)
                {
                    for (int ci = 0; ci < schema.Columns.Count; ci++)
                    {
                        if (schema.AutoGuidColumns.Contains(schema.Columns[ci])
                            && IsBareGenGuidCall(valuesList[ci].AsSpan()))
                        {
                            schema.AutoPopulatedColumns.Add(schema.Columns[ci]);
                        }
                    }
                }
                else if (valuesList is null)
                {
                    // `INSERT INTO T SELECT ...` without a column list can populate every column with
                    // non-literal fixture GUIDs; fail closed.
                    schema.AutoGuidColumns.Clear();
                    schema.AutoPopulatedColumns.Clear();
                }
                return;
            }

            pos = 0;
            if (TryConsumeKeyword(span, ref pos, "UPDATE")
                && TryReadSqlIdentifier(span, ref pos, out string updTableName)
                && TryGetTableSchema(dbPath, updTableName, out AutoGuidTableSchema? updSchema)
                && updSchema.AutoGuidColumns.Count > 0)
            {
                // Gate 4 Minor 7: if UPDATE assigns an auto-GUID column from a non-literal expression
                // (e.g. another column), fail closed on that column.
                int setPos = FindTopLevelKeyword(span[pos..], "SET");
                if (setPos >= 0)
                {
                    ReadOnlySpan<char> afterSet = span[(pos + setPos + 3)..];
                    int wherePos = FindTopLevelKeyword(afterSet, "WHERE");
                    ReadOnlySpan<char> assignmentsSpan = (wherePos >= 0 ? afterSet[..wherePos] : afterSet).Trim().TrimEnd(';');
                    if (SplitTopLevelCommaItems(assignmentsSpan) is { } assignments)
                    {
                        foreach (string rawAssign in assignments)
                        {
                            ReadOnlySpan<char> assign = rawAssign.AsSpan().Trim();
                            int ap = 0;
                            if (!TryReadSqlIdentifier(assign, ref ap, out string targetCol))
                            {
                                continue;
                            }
                            if (ap < assign.Length && assign[ap] == '.')
                            {
                                ap++;
                                if (!TryReadSqlIdentifier(assign, ref ap, out targetCol))
                                {
                                    continue;
                                }
                            }
                            if (!updSchema.AutoGuidColumns.Contains(targetCol))
                            {
                                continue;
                            }
                            if (ap < assign.Length && assign[ap] == '=')
                            {
                                ReadOnlySpan<char> rhs = assign[(ap + 1)..].Trim();
                                if (!ContainsGuidLiteral(rhs) && !IsBareGenGuidCall(rhs))
                                {
                                    updSchema.AutoGuidColumns.Remove(targetCol);
                                    updSchema.AutoPopulatedColumns.Remove(targetCol);
                                }
                            }
                        }
                    }
                }
            }
        }

        private void BindRecordsetQuery(string rsBind, string dbPath, string sqlOrTable)
        {
            string trimmed = sqlOrTable.Trim();
            if (trimmed.Length == 0)
            {
                return;
            }
            if (TryGetTableSchema(dbPath, trimmed.Trim('[', ']'), out AutoGuidTableSchema? directSchema))
            {
                string tblName = trimmed.Trim('[', ']');
                var directAliasMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (string c in directSchema.Columns)
                {
                    directAliasMap.TryAdd(c, c);
                }
                _rsTargetTableByBind[rsBind] = new RecordsetTargetTableInfo(dbPath, tblName, [.. directSchema.Columns], directAliasMap);
                if (directSchema.AutoPopulatedColumns.Count > 0)
                {
                    var ords = new HashSet<int>();
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int idx = 0; idx < directSchema.Columns.Count; idx++)
                    {
                        if (directSchema.AutoPopulatedColumns.Contains(directSchema.Columns[idx]))
                        {
                            ords.Add(idx);
                            names.Add(directSchema.Columns[idx]);
                        }
                    }
                    if (ords.Count > 0)
                    {
                        _autoColsByRsBind[rsBind] = new AutoGuidSelectColumns(ords, names, tblName, dbPath);
                    }
                }
                return;
            }

            if (TryResolveSelectAutoGuidColumns(
                dbPath,
                trimmed,
                out string? singleTable,
                out IReadOnlyList<string?>? projectedCols,
                out Dictionary<string, string?>? aliasToBaseCol,
                out AutoGuidSelectColumns? selectCols))
            {
                if (singleTable is not null)
                {
                    _rsTargetTableByBind[rsBind] = new RecordsetTargetTableInfo(
                        dbPath,
                        singleTable,
                        projectedCols ?? [],
                        aliasToBaseCol ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
                }
                if (selectCols is not null)
                {
                    _autoColsByRsBind[rsBind] = selectCols;
                }
            }
        }

        private bool TryResolveSelectAutoGuidColumns(
            string dbPath,
            string sql,
            out string? singleTableName,
            out IReadOnlyList<string?>? projectedCols,
            out Dictionary<string, string?>? aliasToBaseCol,
            out AutoGuidSelectColumns? columns)
        {
            singleTableName = null;
            projectedCols = null;
            aliasToBaseCol = null;
            columns = null;
            ReadOnlySpan<char> span = sql.AsSpan().TrimStart();
            if (!StartsWithKeyword(span, "SELECT"))
            {
                return false;
            }
            int pos = 6;
            SkipWhitespace(span, ref pos);
            while (pos < span.Length)
            {
                if (TryConsumeKeyword(span, ref pos, "DISTINCTROW")
                    || TryConsumeKeyword(span, ref pos, "DISTINCT")
                    || TryConsumeKeyword(span, ref pos, "ALL"))
                {
                    continue;
                }
                if (TryConsumeKeyword(span, ref pos, "TOP"))
                {
                    while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
                    {
                        pos++;
                    }
                    SkipWhitespace(span, ref pos);
                    TryConsumeKeyword(span, ref pos, "PERCENT");
                    continue;
                }
                break;
            }

            var items = new List<string>();
            int itemStart = pos;
            int depth = 0;
            char quote = '\0';
            bool inBracket = false;
            bool stoppedAtFrom = false;
            while (pos < span.Length)
            {
                char ch = span[pos];
                if (quote != '\0')
                {
                    if (ch == quote)
                    {
                        if (pos + 1 < span.Length && span[pos + 1] == quote)
                        {
                            pos += 2;
                            continue;
                        }
                        quote = '\0';
                    }
                    pos++;
                    continue;
                }
                if (inBracket)
                {
                    if (ch == ']')
                    {
                        inBracket = false;
                    }
                    pos++;
                    continue;
                }
                if (ch is '\'' or '"' or '#')
                {
                    quote = ch;
                    pos++;
                    continue;
                }
                if (ch == '[')
                {
                    inBracket = true;
                    pos++;
                    continue;
                }
                if (ch == '(')
                {
                    depth++;
                    pos++;
                    continue;
                }
                if (ch == ')')
                {
                    if (depth == 0)
                    {
                        return false;
                    }
                    depth--;
                    pos++;
                    continue;
                }
                if (depth == 0)
                {
                    if (ch == ',')
                    {
                        items.Add(span[itemStart..pos].ToString());
                        pos++;
                        itemStart = pos;
                        continue;
                    }
                    if (ch == ';')
                    {
                        break;
                    }
                    if (pos == itemStart || !IsIdentChar(span[pos - 1]))
                    {
                        if (StartsWithKeyword(span[pos..], "INTO") || StartsWithKeyword(span[pos..], "UNION"))
                        {
                            return false;
                        }
                        if (StartsWithKeyword(span[pos..], "FROM"))
                        {
                            stoppedAtFrom = true;
                            break;
                        }
                    }
                }
                pos++;
            }

            if (quote != '\0' || inBracket || depth != 0 || !stoppedAtFrom)
            {
                return false;
            }
            items.Add(span[itemStart..pos].ToString());

            ReadOnlySpan<char> fromTail = span[pos..];
            if (ContainsTopLevelUnion(fromTail))
            {
                return false;
            }
            int fp = 4; // skip "FROM"
            SkipWhitespace(fromTail, ref fp);
            if (fp >= fromTail.Length || fromTail[fp] == '(')
            {
                return false;
            }
            if (!TryReadSqlIdentifier(fromTail, ref fp, out string tableName))
            {
                return false;
            }
            string? tableAlias = null;
            SkipWhitespace(fromTail, ref fp);
            if (TryConsumeKeyword(fromTail, ref fp, "AS"))
            {
                if (!TryReadSqlIdentifier(fromTail, ref fp, out tableAlias))
                {
                    return false;
                }
            }
            else if (fp < fromTail.Length
                && !IsSelectClauseStopKeyword(fromTail[fp..])
                && fromTail[fp] != ','
                && fromTail[fp] != ';'
                && !StartsWithJoinKeyword(fromTail[fp..]))
            {
                TryReadSqlIdentifier(fromTail, ref fp, out tableAlias);
            }
            SkipWhitespace(fromTail, ref fp);
            // Reject multi-table comma joins or explicit JOINs.
            if (fp < fromTail.Length
                && fromTail[fp] != ';'
                && !IsSelectClauseStopKeyword(fromTail[fp..]))
            {
                return false;
            }

            if (!TryGetTableSchema(dbPath, tableName, out AutoGuidTableSchema? schema))
            {
                return false;
            }
            singleTableName = tableName;

            var ordinals = new HashSet<int>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var earlierNonAutoNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projList = new List<string?>();
            var aliasMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            int outOrdinal = 0;

            foreach (string rawItem in items)
            {
                ReadOnlySpan<char> item = rawItem.AsSpan().Trim();
                if (item.IsEmpty)
                {
                    return false;
                }
                if (item.Equals("*", StringComparison.Ordinal)
                    || IsWildcardForTable(item, tableName, tableAlias))
                {
                    foreach (string col in schema.Columns)
                    {
                        projList.Add(col);
                        aliasMap.TryAdd(col, col);
                        if (schema.AutoPopulatedColumns.Contains(col))
                        {
                            ordinals.Add(outOrdinal);
                            if (!earlierNonAutoNames.Contains(col))
                            {
                                names.Add(col);
                            }
                        }
                        else
                        {
                            earlierNonAutoNames.Add(col);
                        }
                        outOrdinal++;
                    }
                    continue;
                }

                SplitSelectItemAlias(item, out ReadOnlySpan<char> expr, out string? alias);
                if (TryMatchBareTableColumn(expr, tableName, tableAlias, out string? bareCol))
                {
                    projList.Add(bareCol);
                    string effectiveName = !string.IsNullOrEmpty(alias) ? alias : bareCol!;
                    aliasMap.TryAdd(effectiveName, bareCol);
                    if (schema.AutoPopulatedColumns.Contains(bareCol!))
                    {
                        ordinals.Add(outOrdinal);
                        if (!earlierNonAutoNames.Contains(effectiveName))
                        {
                            names.Add(effectiveName);
                        }
                    }
                    else
                    {
                        earlierNonAutoNames.Add(effectiveName);
                    }
                }
                else
                {
                    projList.Add(null);
                    if (!string.IsNullOrEmpty(alias))
                    {
                        aliasMap.TryAdd(alias, null);
                        earlierNonAutoNames.Add(alias);
                    }
                    else if (TryExtractSimpleColumnName(expr, out string nonAutoCol))
                    {
                        aliasMap.TryAdd(nonAutoCol, null);
                        earlierNonAutoNames.Add(nonAutoCol);
                    }
                    else
                    {
                        earlierNonAutoNames.Add($"Expr{1000 + outOrdinal}");
                    }
                }
                outOrdinal++;
            }

            projectedCols = projList;
            aliasToBaseCol = aliasMap;
            if (ordinals.Count > 0)
            {
                columns = new AutoGuidSelectColumns(ordinals, names, tableName, dbPath);
            }
            return true;
        }

        private static bool IsSelectClauseStopKeyword(ReadOnlySpan<char> s) =>
            StartsWithKeyword(s, "WHERE")
            || StartsWithKeyword(s, "GROUP")
            || StartsWithKeyword(s, "HAVING")
            || StartsWithKeyword(s, "ORDER");

        private static bool StartsWithJoinKeyword(ReadOnlySpan<char> s) =>
            StartsWithKeyword(s, "JOIN")
            || StartsWithKeyword(s, "INNER")
            || StartsWithKeyword(s, "LEFT")
            || StartsWithKeyword(s, "RIGHT")
            || StartsWithKeyword(s, "CROSS");

        private static bool IsWildcardForTable(ReadOnlySpan<char> item, string tableName, string? tableAlias)
        {
            if (!item.EndsWith(".*", StringComparison.Ordinal))
            {
                return false;
            }
            ReadOnlySpan<char> qualifier = item[..^2].Trim();
            if (qualifier.Length >= 2 && qualifier[0] == '[' && qualifier[^1] == ']')
            {
                qualifier = qualifier[1..^1];
            }
            return qualifier.Equals(tableName, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(tableAlias) && qualifier.Equals(tableAlias, StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryMatchBareTableColumn(ReadOnlySpan<char> expr, string tableName, string? tableAlias, out string? colName)
        {
            colName = null;
            expr = expr.Trim();
            if (expr.IsEmpty)
            {
                return false;
            }
            int pos = 0;
            if (!TryReadSqlIdentifier(expr, ref pos, out string first))
            {
                return false;
            }
            SkipWhitespace(expr, ref pos);
            if (pos == expr.Length)
            {
                colName = first;
                return true;
            }
            if (expr[pos] == '.')
            {
                if (!string.Equals(first, tableName, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrEmpty(tableAlias) || !string.Equals(first, tableAlias, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
                pos++;
                if (!TryReadSqlIdentifier(expr, ref pos, out string second))
                {
                    return false;
                }
                SkipWhitespace(expr, ref pos);
                if (pos == expr.Length)
                {
                    colName = second;
                    return true;
                }
            }
            return false;
        }

        private void RecordExplicitLiteralGuidsFromText(string text)
        {
            ReadOnlySpan<char> span = text.AsSpan();
            for (int i = 0; i + 36 <= span.Length; i++)
            {
                if (span[i + 8] == '-'
                    && span[i + 13] == '-'
                    && span[i + 18] == '-'
                    && span[i + 23] == '-'
                    && Guid.TryParseExact(span.Slice(i, 36), "D", out Guid parsed))
                {
                    _explicitLiteralGuids.Add(parsed);
                    i += 35;
                }
            }
        }

        private void RecordExplicitLiteralGuidFromValue(CapturedValue val)
        {
            if (TryReadCapturedBstr(val, out string s))
            {
                RecordExplicitLiteralGuidsFromText(s);
            }
            else if (TryReadGeneratedGuidValue(val, out Guid g, out _))
            {
                _explicitLiteralGuids.Add(g);
            }
        }

        private static bool ContainsGuidLiteral(ReadOnlySpan<char> span)
        {
            for (int i = 0; i + 36 <= span.Length; i++)
            {
                if (span[i + 8] == '-'
                    && span[i + 13] == '-'
                    && span[i + 18] == '-'
                    && span[i + 23] == '-'
                    && Guid.TryParseExact(span.Slice(i, 36), "D", out _))
                {
                    return true;
                }
            }
            return false;
        }

        private static int FindTopLevelKeyword(ReadOnlySpan<char> span, string keyword)
        {
            int depth = 0;
            char quote = '\0';
            bool inBracket = false;
            for (int i = 0; i < span.Length; i++)
            {
                char ch = span[i];
                if (quote != '\0')
                {
                    if (ch == quote)
                    {
                        if (i + 1 < span.Length && span[i + 1] == quote)
                        {
                            i++;
                            continue;
                        }
                        quote = '\0';
                    }
                    continue;
                }
                if (inBracket)
                {
                    if (ch == ']')
                    {
                        inBracket = false;
                    }
                    continue;
                }
                if (ch is '\'' or '"' or '#')
                {
                    quote = ch;
                    continue;
                }
                if (ch == '[')
                {
                    inBracket = true;
                    continue;
                }
                if (ch == '(')
                {
                    depth++;
                    continue;
                }
                if (ch == ')' && depth > 0)
                {
                    depth--;
                    continue;
                }
                if (depth == 0
                    && (i == 0 || !IsIdentChar(span[i - 1]))
                    && StartsWithKeyword(span[i..], keyword))
                {
                    return i;
                }
            }
            return -1;
        }

        private void InvalidateTrackedTableSchema(string dbPath, string tableName)
        {
            if (!_tablesByDb.TryGetValue(dbPath, out Dictionary<string, AutoGuidTableSchema>? tables))
            {
                return;
            }
            if (string.IsNullOrEmpty(tableName))
            {
                tables.Clear();
            }
            else
            {
                tables.Remove(tableName);
            }
        }

        private Dictionary<string, AutoGuidTableSchema> GetOrCreateDbTables(string dbPath)
        {
            if (!_tablesByDb.TryGetValue(dbPath, out Dictionary<string, AutoGuidTableSchema>? tables))
            {
                tables = new Dictionary<string, AutoGuidTableSchema>(StringComparer.OrdinalIgnoreCase);
                _tablesByDb[dbPath] = tables;
            }
            return tables;
        }

        private bool TryGetTableSchema(string dbPath, string tableName, out AutoGuidTableSchema schema)
        {
            if (_tablesByDb.TryGetValue(dbPath, out Dictionary<string, AutoGuidTableSchema>? tables)
                && tables.TryGetValue(tableName, out AutoGuidTableSchema? found))
            {
                schema = found;
                return true;
            }
            schema = default!;
            return false;
        }

        private void SetBindDbPath(string bind, string dbPath)
        {
            _dbPathByBind[bind] = dbPath;
            if (_bindIdentity.TryGetValue(bind, out string? id))
            {
                _dbPathByIdentity[id] = dbPath;
            }
        }

        private string NormalizeDbPath(string rawPath)
        {
            string trimmed = rawPath.Trim();
            if (_attemptBackslash.Length > 0 && ContainsDirectory(trimmed, _attemptBackslash, _attemptForward))
            {
                trimmed = Replace(trimmed, _attemptBackslash, _attemptForward);
            }
            return trimmed.Replace('/', '\\');
        }

        private void InvalidateRecordsetState(string rsBind)
        {
            _autoColsByRsBind.Remove(rsBind);
            _rsTargetTableByBind.Remove(rsBind);
            _rsAddNewAssignedCols.Remove(rsBind);

            List<string>? childFields = null;
            foreach (KeyValuePair<string, string> kv in _fieldsOwnerRs)
            {
                if (string.Equals(kv.Value, rsBind, StringComparison.Ordinal))
                {
                    childFields ??= [];
                    childFields.Add(kv.Key);
                }
            }
            if (childFields is not null)
            {
                foreach (string fb in childFields)
                {
                    InvalidateFieldsState(fb);
                }
            }
        }

        private void InvalidateFieldsState(string fieldsBind)
        {
            _autoColsByFieldsBind.Remove(fieldsBind);
            _fieldsOwnerRs.Remove(fieldsBind);

            List<string>? childFieldBinds = null;
            foreach (KeyValuePair<string, (string FieldsBind, string? ColName, int? ColOrdinal)> kv in _fieldMetaByBind)
            {
                if (string.Equals(kv.Value.FieldsBind, fieldsBind, StringComparison.Ordinal))
                {
                    childFieldBinds ??= [];
                    childFieldBinds.Add(kv.Key);
                }
            }
            if (childFieldBinds is not null)
            {
                foreach (string f in childFieldBinds)
                {
                    _autoGuidFieldBinds.Remove(f);
                    _fieldMetaByBind.Remove(f);
                }
            }
        }

        private void ClearBind(string bind)
        {
            InvalidateRecordsetState(bind);
            InvalidateFieldsState(bind);

            _bindTypeIid.Remove(bind);
            if (_bindIdentity.Remove(bind, out string? releasedId) && !IsIdentityHeldByAnyBind(releasedId))
            {
                ClearStaleIdentity(releasedId);
            }
            _dbPathByBind.Remove(bind);
            _adoPropsOwnerConn.Remove(bind);
            _adoDataSourcePropOwnerConn.Remove(bind);
            _draftTableByBind.Remove(bind);
            _draftColsOwnerByBind.Remove(bind);
            _adoxColRefByBind.Remove(bind);
            _adoxColPropsByBind.Remove(bind);
            _adoxAutoGenPropByBind.Remove(bind);
            _standaloneAdoxColByBind.Remove(bind);
            _standaloneAdoxColPropsByBind.Remove(bind);
            _standaloneAdoxAutoGenPropByBind.Remove(bind);
            _draftDaoFieldByBind.Remove(bind);
            _committedTableByBind.Remove(bind);
            _committedColsOwnerByBind.Remove(bind);
            _autoGuidFieldBinds.Remove(bind);
            _fieldMetaByBind.Remove(bind);
        }

        private bool IsIdentityHeldByAnyBind(string id)
        {
            foreach (string heldId in _bindIdentity.Values)
            {
                if (string.Equals(heldId, id, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private void ClearStaleIdentity(string id)
        {
            _dbPathByIdentity.Remove(id);
            _draftTableByIdentity.Remove(id);
            _standaloneAdoxColByIdentity.Remove(id);
            _draftDaoFieldByIdentity.Remove(id);
        }

        private static bool IsPathPropagatingIid(string iid) =>
            string.Equals(iid, DaoDatabaseIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoTableDefsIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoTableDefIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoConnectionIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoRecordsetIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoRecordsetIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoRecordset2Iid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoxCatalogIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoxTablesIid, StringComparison.OrdinalIgnoreCase);

        private static bool IsRecordsetIid(string iid) =>
            string.Equals(iid, AdoRecordsetIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoRecordsetIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoRecordset2Iid, StringComparison.OrdinalIgnoreCase);

        private static bool IsFieldsIid(string iid) =>
            string.Equals(iid, AdoFieldsIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoFieldsIid, StringComparison.OrdinalIgnoreCase);

        private static bool IsFieldIid(string iid) =>
            string.Equals(iid, AdoFieldIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoFieldIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoField2Iid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoField3Iid, StringComparison.OrdinalIgnoreCase);
    }
}
