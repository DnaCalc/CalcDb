using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CalcDb.Evidence;

namespace CalcDb.Corpus;

public static partial class CallTraceComparison
{
    private const string AdoFieldsIid = "{00001564-0000-0010-8000-00AA006D2EA4}";
    private const string AdoFieldIid = "{00001569-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxCatalogIid = "{00000603-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxTablesIid = "{00000611-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxViewsIid = "{00000614-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxProceduresIid = "{00000626-0000-0010-8000-00AA006D2EA4}";

    private const string DaoTableDefIid = "{00000049-0000-0010-8000-00AA006D2EA4}";
    private const string DaoTableDefsIid = "{0000004B-0000-0010-8000-00AA006D2EA4}";
    private const string DaoQueryDefIid = "{00000079-0000-0010-8000-00AA006D2EA4}";
    private const string DaoQueryDefsIid = "{0000007B-0000-0010-8000-00AA006D2EA4}";
    private const string DaoDocumentIid = "{00000099-0000-0010-8000-00AA006D2EA4}";
    private const string DaoPropertyIid = "{00000027-0000-0010-8000-00AA006D2EA4}";
    private const string DaoFieldsIid = "{00000053-0000-0010-8000-00AA006D2EA4}";
    private const string DaoFieldIid = "{00000051-0000-0010-8000-00AA006D2EA4}";
    private const string DaoField2Iid = "{00000054-0000-0010-8000-00AA006D2EA4}";
    private const string DaoField3Iid = "{00000057-0000-0010-8000-00AA006D2EA4}";
    private const string DaoRecordsetIid = "{00000031-0000-0010-8000-00AA006D2EA4}";
    private const string DaoRecordset2Iid = "{00000035-0000-0010-8000-00AA006D2EA4}";

    // Plausible modern OLE Automation date bounds (2000-01-01 .. 2099-12-31) so zero (1899-12-30), sentinel,
    // NaN/Infinity, or bogus historical timestamps never normalize as live wall-clock values.
    private const double MinLiveClockOaDate = 36526.0;
    private const double MaxLiveClockOaDate = 73051.0;
    private const string LiveClockDatePlaceholder = "<live-clock-date>";

    private enum LiveClockValueKind
    {
        None = 0,
        OpenSchemaDateField = 1,
        OpenSchemaGetRows = 2,
        DaoCatalogDateProperty = 3,
        SqlNowColumn = 4,
    }

    private sealed record NowColumnSet(HashSet<int> Ordinals, HashSet<string> Aliases);

    /// <summary>
    /// Normalize live wall-clock <c>VT_DATE</c> (<c>vt == 7</c>) call results whose bits necessarily differ between
    /// runs (<see cref="LiveClockValuesNormalization"/>):
    /// <list type="number">
    /// <item>ADO <c>OpenSchema(16)</c> (<c>adSchemaProcedures</c>), <c>OpenSchema(20)</c> (<c>adSchemaTables</c>), and
    /// <c>OpenSchema(23)</c> (<c>adSchemaViews</c>) <c>DATE_CREATED</c> and <c>DATE_MODIFIED</c> values (via
    /// <c>Field.Value</c> or <c>GetRows</c>) when the capture created a database or catalog object earlier in the run
    /// (<c>evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb</c> <c>46c36f97ba.a1</c>
    /// calls <c>87</c>/<c>92[0..1].1[6..7].0</c>, <c>95</c>/<c>100[0].1[7..8].0</c>, <c>255</c>/<c>260[0..1].1[6..7].0</c>,
    /// <c>263</c>/<c>268[0].1[7..8].0</c>).</item>
    /// <item>DAO <c>DateCreated</c> and <c>LastUpdated</c> property values (via <c>Property.Value</c> or direct
    /// <c>_TableDef</c>/<c>_QueryDef</c>/<c>Document</c> getter) when the capture created a database or catalog object
    /// earlier in the run (<c>evidence/r-q-fmt-sort/query-props-accdb</c> <c>06338a8d15.a1</c> calls
    /// <c>65[0..7].5[1..2].2</c>).</item>
    /// <item>SQL <c>SELECT ..., Now() [AS alias] ...</c> projection column <c>Field.Value</c> results
    /// (<c>evidence/r-ado-1b/fields-meta-expressions</c> <c>79b112b382.a1</c> calls <c>15</c>/<c>21[0].1[17].0</c>,
    /// <c>32</c>/<c>38[0].1[17].0</c>).</item>
    /// </list>
    /// Both captures must independently prove the exact live-clock slot and return valid finite modern <c>VT_DATE</c>
    /// values (<c>[36526.0, 73051.0]</c>) with <c>hr=0x00000000</c>.
    /// </summary>
    private static void NormalizeLiveClockValues(
        CaptureEvent[] expectedEvents,
        CaptureEvent[] actualEvents,
        JsonNode[] expectedNodes,
        JsonNode[] actualNodes,
        List<string> notes)
    {
        var expTracker = new LiveClockCaptureTracker();
        var actTracker = new LiveClockCaptureTracker();
        int openSchemaNormalized = 0;
        int daoPropNormalized = 0;
        int sqlNowNormalized = 0;

        int minLen = Math.Min(expectedEvents.Length, actualEvents.Length);
        for (int i = 0; i < minLen; i++)
        {
            LiveClockValueKind expKind = expTracker.Observe(expectedEvents[i], out int expSchemaId);
            LiveClockValueKind actKind = actTracker.Observe(actualEvents[i], out int actSchemaId);

            if (expKind == LiveClockValueKind.None || expKind != actKind)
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

            if (expKind == LiveClockValueKind.OpenSchemaGetRows)
            {
                if (expSchemaId == actSchemaId
                    && TryNormalizeOpenSchemaGetRowsDates(expInv, actInv, expectedNodes[i], actualNodes[i], expSchemaId, out int cellsNormalized))
                {
                    openSchemaNormalized += cellsNormalized;
                }
                continue;
            }

            if (expInv.Result is not { } expRes || actInv.Result is not { } actRes)
            {
                continue;
            }
            if (!TryReadModernLiveClockDate(expRes, out _)
                || !TryReadModernLiveClockDate(actRes, out _)
                || string.Equals(expRes.Bits, actRes.Bits, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (expectedNodes[i] is not JsonObject expObj || actualNodes[i] is not JsonObject actObj
                || expObj["result"] is not JsonObject expResNode || actObj["result"] is not JsonObject actResNode)
            {
                continue;
            }

            NormalizeDateJsonNode(expResNode);
            NormalizeDateJsonNode(actResNode);

            switch (expKind)
            {
                case LiveClockValueKind.OpenSchemaDateField:
                    openSchemaNormalized++;
                    break;
                case LiveClockValueKind.DaoCatalogDateProperty:
                    daoPropNormalized++;
                    break;
                case LiveClockValueKind.SqlNowColumn:
                    sqlNowNormalized++;
                    break;
            }
        }

        if (openSchemaNormalized > 0)
        {
            notes.Add($"{LiveClockValuesNormalization}: normalized {openSchemaNormalized} run-created OpenSchema DATE_CREATED/DATE_MODIFIED VT_DATE value(s)");
        }
        if (daoPropNormalized > 0)
        {
            notes.Add($"{LiveClockValuesNormalization}: normalized {daoPropNormalized} run-created DAO DateCreated/LastUpdated VT_DATE value(s)");
        }
        if (sqlNowNormalized > 0)
        {
            notes.Add($"{LiveClockValuesNormalization}: normalized {sqlNowNormalized} SQL SELECT Now() VT_DATE value(s)");
        }
    }

    private static void NormalizeDateJsonNode(JsonObject dateNode)
    {
        dateNode["bits"] = LiveClockDatePlaceholder;
        if (dateNode.ContainsKey("display"))
        {
            dateNode["display"] = LiveClockDatePlaceholder;
        }
    }

    private static bool TryNormalizeOpenSchemaGetRowsDates(
        InvokeEvent expInv,
        InvokeEvent actInv,
        JsonNode expNode,
        JsonNode actNode,
        int schemaId,
        out int normalizedCount)
    {
        normalizedCount = 0;
        if (!TryGetOpenSchemaDateLayout(schemaId, out int expectedCols, out int dateCol1, out int dateCol2))
        {
            return false;
        }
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
            || expArr.Bounds[0].Count != expectedCols
            || actArr.Bounds[0].Count != expectedCols
            || expArr.Bounds[1].LowerBound != 0
            || actArr.Bounds[1].LowerBound != 0
            || expArr.Bounds[1].Count != actArr.Bounds[1].Count
            || expArr.Elements is null
            || actArr.Elements is null)
        {
            return false;
        }

        int rowCount = checked((int)expArr.Bounds[1].Count);
        int total = checked(expectedCols * rowCount);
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

        for (int r = 0; r < rowCount; r++)
        {
            int rowBase = r * expectedCols;
            foreach (int col in (ReadOnlySpan<int>)[dateCol1, dateCol2])
            {
                int idx = rowBase + col;
                CapturedValue ev = expArr.Elements[idx];
                CapturedValue av = actArr.Elements[idx];
                if (TryReadModernLiveClockDate(ev, out _)
                    && TryReadModernLiveClockDate(av, out _)
                    && !string.Equals(ev.Bits, av.Bits, StringComparison.OrdinalIgnoreCase)
                    && expElems[idx] is JsonObject en
                    && actElems[idx] is JsonObject an)
                {
                    NormalizeDateJsonNode(en);
                    NormalizeDateJsonNode(an);
                    normalizedCount++;
                }
            }
        }

        return normalizedCount > 0;
    }

    private static bool TryGetOpenSchemaDateLayout(int schemaId, out int columnCount, out int dateCreatedCol, out int dateModifiedCol)
    {
        switch (schemaId)
        {
            case 16: // adSchemaProcedures: 8 cols, col 6 = DATE_CREATED, col 7 = DATE_MODIFIED
                columnCount = 8;
                dateCreatedCol = 6;
                dateModifiedCol = 7;
                return true;
            case 20: // adSchemaTables: 9 cols, col 7 = DATE_CREATED, col 8 = DATE_MODIFIED
            case 23: // adSchemaViews: 9 cols, col 7 = DATE_CREATED, col 8 = DATE_MODIFIED
                columnCount = 9;
                dateCreatedCol = 7;
                dateModifiedCol = 8;
                return true;
            default:
                columnCount = 0;
                dateCreatedCol = -1;
                dateModifiedCol = -1;
                return false;
        }
    }

    private static bool TryReadModernLiveClockDate(CapturedValue val, out double oaDate)
    {
        oaDate = 0;
        if (val.Vt != 7 || val.Unsupported is not null || val.Bits is not { Length: 16 } hex)
        {
            return false;
        }
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return false;
        }
        if (bytes.Length != 8)
        {
            return false;
        }
        double d = BitConverter.ToDouble(bytes, 0);
        if (!double.IsFinite(d) || d < MinLiveClockOaDate || d > MaxLiveClockOaDate)
        {
            return false;
        }
        oaDate = d;
        return true;
    }

    private static bool TryReadCapturedBstr(CapturedValue val, out string text)
    {
        if (val.Vt != 8)
        {
            text = "";
            return false;
        }
        if (val.Text is { } direct)
        {
            text = direct;
            return true;
        }
        if (val.Bytes is { Length: > 0 } rawHex && (rawHex.Length & 1) == 0)
        {
            try
            {
                byte[] bytes = Convert.FromHexString(rawHex);
                text = Encoding.Unicode.GetString(bytes, 0, bytes.Length & ~1);
                return true;
            }
            catch (FormatException)
            {
            }
        }
        text = "";
        return false;
    }

    private static bool TryReadCapturedInt32(CapturedValue val, out int number)
    {
        if (val.Vt is 2 or 3 or 17 or 18 or 19 or 20
            && val.Integer is { } raw
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
        {
            return true;
        }
        number = 0;
        return false;
    }

    private static bool IsDaoLiveClockPropertyName(string name) =>
        string.Equals(name, "DateCreated", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "LastUpdated", StringComparison.OrdinalIgnoreCase);

    private static bool IsOpenSchemaDateColumnName(string name) =>
        string.Equals(name, "DATE_CREATED", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "DATE_MODIFIED", StringComparison.OrdinalIgnoreCase);

    private static bool IsLeadingCreateCatalogDdl(string sql)
    {
        ReadOnlySpan<char> s = sql.AsSpan().TrimStart();
        if (!s.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase) || s.Length <= 6 || !char.IsWhiteSpace(s[6]))
        {
            return false;
        }
        s = s[6..].TrimStart();
        return StartsWithKeyword(s, "TABLE")
            || StartsWithKeyword(s, "VIEW")
            || StartsWithKeyword(s, "PROCEDURE")
            || StartsWithKeyword(s, "PROC");
    }

    private static bool StartsWithKeyword(ReadOnlySpan<char> span, string keyword) =>
        span.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)
        && (span.Length == keyword.Length || !IsIdentChar(span[keyword.Length]));

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// Extracts 0-based column ordinals and optional aliases of bare <c>Now()</c> projection items from a top-level
    /// <c>SELECT ... [FROM ...]</c> query (<c>evidence/r-ado-1b/fields-meta-expressions</c> <c>79b112b382.a1</c>
    /// calls <c>15</c>, <c>32</c>). Returns <c>false</c> for non-SELECT SQL or queries with no bare <c>Now()</c> item.
    /// </summary>
    private static bool TryFindNowSelectColumns(string sql, out NowColumnSet columns)
    {
        columns = default!;
        ReadOnlySpan<char> span = sql.AsSpan().TrimStart();
        if (!StartsWithKeyword(span, "SELECT"))
        {
            return false;
        }
        int pos = 6;
        SkipWhitespace(span, ref pos);

        // Skip optional SELECT predicates: ALL, DISTINCT, DISTINCTROW, TOP <n> [PERCENT].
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

        // Split top-level projection items until top-level FROM, INTO, UNION, or ';'.
        var items = new List<string>();
        int itemStart = pos;
        int depth = 0;
        char quote = '\0';
        bool inBracket = false;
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
                if (depth > 0)
                {
                    depth--;
                }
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
                if ((pos == itemStart || !IsIdentChar(span[pos - 1]))
                    && (StartsWithKeyword(span[pos..], "FROM")
                        || StartsWithKeyword(span[pos..], "INTO")
                        || StartsWithKeyword(span[pos..], "UNION")))
                {
                    break;
                }
            }
            pos++;
        }

        if (quote != '\0' || inBracket || depth != 0)
        {
            return false;
        }
        items.Add(span[itemStart..pos].ToString());

        HashSet<int>? ordinals = null;
        HashSet<string>? aliases = null;
        bool sawWildcard = false;

        for (int idx = 0; idx < items.Count; idx++)
        {
            ReadOnlySpan<char> item = items[idx].AsSpan().Trim();
            if (item.IsEmpty)
            {
                return false;
            }
            if (item.Equals("*", StringComparison.Ordinal) || item.EndsWith(".*", StringComparison.Ordinal))
            {
                sawWildcard = true;
                continue;
            }

            SplitSelectItemAlias(item, out ReadOnlySpan<char> expr, out string? alias);
            if (IsBareNowCall(expr))
            {
                ordinals ??= [];
                aliases ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!sawWildcard)
                {
                    ordinals.Add(idx);
                }
                if (!string.IsNullOrEmpty(alias))
                {
                    aliases.Add(alias);
                }
            }
        }

        if (ordinals is null || (ordinals.Count == 0 && (aliases is null || aliases.Count == 0)))
        {
            return false;
        }
        columns = new NowColumnSet(ordinals, aliases ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return true;
    }

    private static void SkipWhitespace(ReadOnlySpan<char> span, ref int pos)
    {
        while (pos < span.Length && char.IsWhiteSpace(span[pos]))
        {
            pos++;
        }
    }

    private static bool TryConsumeKeyword(ReadOnlySpan<char> span, ref int pos, string keyword)
    {
        if (StartsWithKeyword(span[pos..], keyword))
        {
            pos += keyword.Length;
            SkipWhitespace(span, ref pos);
            return true;
        }
        return false;
    }

    private static void SplitSelectItemAlias(ReadOnlySpan<char> item, out ReadOnlySpan<char> expr, out string? alias)
    {
        expr = item;
        alias = null;
        int depth = 0;
        char quote = '\0';
        bool inBracket = false;
        int lastAsPos = -1;

        for (int i = 0; i < item.Length; i++)
        {
            char ch = item[i];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    if (i + 1 < item.Length && item[i + 1] == quote)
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
                && i > 0
                && char.IsWhiteSpace(item[i - 1])
                && i + 2 < item.Length
                && item[i..].StartsWith("AS", StringComparison.OrdinalIgnoreCase)
                && char.IsWhiteSpace(item[i + 2]))
            {
                lastAsPos = i;
            }
        }

        if (lastAsPos > 0)
        {
            expr = item[..lastAsPos].Trim();
            ReadOnlySpan<char> rawAlias = item[(lastAsPos + 2)..].Trim();
            if (rawAlias.Length >= 2 && rawAlias[0] == '[' && rawAlias[^1] == ']')
            {
                rawAlias = rawAlias[1..^1];
            }
            else if (rawAlias.Length >= 2 && rawAlias[0] == '"' && rawAlias[^1] == '"')
            {
                rawAlias = rawAlias[1..^1];
            }
            alias = rawAlias.ToString();
        }
    }

    private static bool IsBareNowCall(ReadOnlySpan<char> expr)
    {
        expr = expr.Trim();
        if (!expr.StartsWith("Now", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        ReadOnlySpan<char> tail = expr[3..].Trim();
        return tail.Length >= 2 && tail[0] == '(' && tail[^1] == ')' && tail[1..^1].Trim().IsEmpty;
    }

    private sealed class LiveClockCaptureTracker
    {
        private readonly Dictionary<string, string> _bindTypeIid = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _openSchemaByRsBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _openSchemaByFieldsBind = new(StringComparer.Ordinal);
        private readonly HashSet<string> _openSchemaDateFieldBinds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _daoLiveClockPropBinds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NowColumnSet> _nowColsByRsBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NowColumnSet> _nowColsByFieldsBind = new(StringComparer.Ordinal);
        private readonly HashSet<string> _nowFieldBinds = new(StringComparer.Ordinal);

        private bool _hasLiveCatalogWrite;

        public LiveClockValueKind Observe(CaptureEvent e, out int schemaId)
        {
            schemaId = 0;
            switch (e)
            {
                case CreateEvent create when !string.IsNullOrEmpty(create.Bind):
                    ClearBind(create.Bind);
                    if (create.Object?.TypeIid is { Length: > 0 } createIid)
                    {
                        _bindTypeIid[create.Bind] = createIid;
                    }
                    return LiveClockValueKind.None;

                case ReleaseEvent release when !string.IsNullOrEmpty(release.Target):
                    ClearBind(release.Target);
                    return LiveClockValueKind.None;

                case InvokeEvent inv:
                    return ObserveInvoke(inv, out schemaId);

                default:
                    return LiveClockValueKind.None;
            }
        }

        private LiveClockValueKind ObserveInvoke(InvokeEvent inv, out int schemaId)
        {
            schemaId = 0;
            bool ok = string.Equals(inv.InvokeHresult, EvidenceSlim.SOk, StringComparison.OrdinalIgnoreCase);
            string target = inv.Target ?? "";
            _bindTypeIid.TryGetValue(target, out string? targetIid);

            LiveClockValueKind resultKind = LiveClockValueKind.None;

            // 1. Classify read calls against bindings established by prior events.
            if (ok)
            {
                if (string.Equals(inv.Member, "Value", StringComparison.OrdinalIgnoreCase) && inv.Args.Count == 0)
                {
                    if (_hasLiveCatalogWrite && _openSchemaDateFieldBinds.Contains(target))
                    {
                        resultKind = LiveClockValueKind.OpenSchemaDateField;
                    }
                    else if (_hasLiveCatalogWrite && _daoLiveClockPropBinds.Contains(target))
                    {
                        resultKind = LiveClockValueKind.DaoCatalogDateProperty;
                    }
                    else if (_nowFieldBinds.Contains(target))
                    {
                        resultKind = LiveClockValueKind.SqlNowColumn;
                    }
                }
                else if (string.Equals(inv.Member, "GetRows", StringComparison.OrdinalIgnoreCase)
                    && _hasLiveCatalogWrite
                    && _openSchemaByRsBind.TryGetValue(target, out int activeSchema)
                    && (inv.Args.Count < 3 || inv.Args[2].Vt is 0 or 10))
                {
                    schemaId = activeSchema;
                    resultKind = LiveClockValueKind.OpenSchemaGetRows;
                }
                else if (IsDaoLiveClockPropertyName(inv.Member)
                    && inv.Flags == 2
                    && inv.Args.Count == 0
                    && _hasLiveCatalogWrite
                    && targetIid is not null
                    && (string.Equals(targetIid, DaoTableDefIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, DaoQueryDefIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, DaoDocumentIid, StringComparison.OrdinalIgnoreCase)))
                {
                    resultKind = LiveClockValueKind.DaoCatalogDateProperty;
                }
            }

            // 2. Update live-catalog-write flag from successful DDL / creation calls.
            if (ok && !_hasLiveCatalogWrite)
            {
                if (string.Equals(inv.Member, "CreateDatabase", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "CreateQueryDef", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(inv.Member, "CreateTableDef", StringComparison.OrdinalIgnoreCase))
                {
                    _hasLiveCatalogWrite = true;
                }
                else if (string.Equals(inv.Member, "Create", StringComparison.OrdinalIgnoreCase)
                    && targetIid is not null
                    && string.Equals(targetIid, AdoxCatalogIid, StringComparison.OrdinalIgnoreCase))
                {
                    _hasLiveCatalogWrite = true;
                }
                else if (string.Equals(inv.Member, "Execute", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string execSql)
                    && IsLeadingCreateCatalogDdl(execSql))
                {
                    _hasLiveCatalogWrite = true;
                }
                else if (string.Equals(inv.Member, "Append", StringComparison.OrdinalIgnoreCase)
                    && targetIid is not null
                    && (string.Equals(targetIid, DaoTableDefsIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, DaoQueryDefsIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, AdoxTablesIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, AdoxViewsIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, AdoxProceduresIid, StringComparison.OrdinalIgnoreCase)))
                {
                    _hasLiveCatalogWrite = true;
                }
            }

            // 3. Update target state on Close / Open / Name.
            if (string.Equals(inv.Member, "Close", StringComparison.OrdinalIgnoreCase))
            {
                _openSchemaByRsBind.Remove(target);
                _nowColsByRsBind.Remove(target);
            }
            else if (string.Equals(inv.Member, "Open", StringComparison.OrdinalIgnoreCase))
            {
                _openSchemaByRsBind.Remove(target);
                _nowColsByRsBind.Remove(target);
                if (ok
                    && targetIid is not null
                    && string.Equals(targetIid, AdoRecordsetIid, StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string openSql)
                    && TryFindNowSelectColumns(openSql, out NowColumnSet openNowCols))
                {
                    _nowColsByRsBind[target] = openNowCols;
                }
            }
            else if (ok
                && string.Equals(inv.Member, "Name", StringComparison.OrdinalIgnoreCase)
                && inv.Args.Count == 0
                && targetIid is not null
                && string.Equals(targetIid, DaoPropertyIid, StringComparison.OrdinalIgnoreCase))
            {
                if (inv.Result is { } nameRes
                    && TryReadCapturedBstr(nameRes, out string propName)
                    && IsDaoLiveClockPropertyName(propName))
                {
                    _daoLiveClockPropBinds.Add(target);
                }
                else
                {
                    _daoLiveClockPropBinds.Remove(target);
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

                    if (string.Equals(inv.Member, "OpenSchema", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(resIid, AdoRecordsetIid, StringComparison.OrdinalIgnoreCase)
                        && inv.Args.Count >= 1
                        && TryReadCapturedInt32(inv.Args[0], out int sid)
                        && TryGetOpenSchemaDateLayout(sid, out _, out _, out _))
                    {
                        _openSchemaByRsBind[bind] = sid;
                    }
                    else if ((string.Equals(inv.Member, "OpenRecordset", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(inv.Member, "Execute", StringComparison.OrdinalIgnoreCase))
                        && IsRecordsetIid(resIid)
                        && inv.Args.Count >= 1
                        && TryReadCapturedBstr(inv.Args[0], out string rsSql)
                        && TryFindNowSelectColumns(rsSql, out NowColumnSet rsNowCols))
                    {
                        _nowColsByRsBind[bind] = rsNowCols;
                    }
                    else if (string.Equals(inv.Member, "Fields", StringComparison.OrdinalIgnoreCase)
                        && IsFieldsIid(resIid))
                    {
                        if (_openSchemaByRsBind.TryGetValue(target, out int parentSchema))
                        {
                            _openSchemaByFieldsBind[bind] = parentSchema;
                        }
                        if (_nowColsByRsBind.TryGetValue(target, out NowColumnSet? parentNowCols))
                        {
                            _nowColsByFieldsBind[bind] = parentNowCols;
                        }
                    }
                    else if (string.Equals(inv.Member, "Item", StringComparison.OrdinalIgnoreCase) && inv.Args.Count >= 1)
                    {
                        if (string.Equals(resIid, AdoFieldIid, StringComparison.OrdinalIgnoreCase)
                            && _openSchemaByFieldsBind.TryGetValue(target, out int fieldsSchema)
                            && TryGetOpenSchemaDateLayout(fieldsSchema, out _, out int dc1, out int dc2)
                            && ((TryReadCapturedInt32(inv.Args[0], out int ord) && (ord == dc1 || ord == dc2))
                                || (TryReadCapturedBstr(inv.Args[0], out string colName) && IsOpenSchemaDateColumnName(colName))))
                        {
                            _openSchemaDateFieldBinds.Add(bind);
                        }
                        if (IsFieldIid(resIid)
                            && _nowColsByFieldsBind.TryGetValue(target, out NowColumnSet? nowCols)
                            && ((TryReadCapturedInt32(inv.Args[0], out int nowOrd) && nowCols.Ordinals.Contains(nowOrd))
                                || (TryReadCapturedBstr(inv.Args[0], out string nowName) && nowCols.Aliases.Contains(nowName))))
                        {
                            _nowFieldBinds.Add(bind);
                        }
                        if (string.Equals(resIid, DaoPropertyIid, StringComparison.OrdinalIgnoreCase)
                            && TryReadCapturedBstr(inv.Args[0], out string itemPropName)
                            && IsDaoLiveClockPropertyName(itemPropName))
                        {
                            _daoLiveClockPropBinds.Add(bind);
                        }
                    }
                }
            }

            return resultKind;
        }

        private void ClearBind(string bind)
        {
            _bindTypeIid.Remove(bind);
            _openSchemaByRsBind.Remove(bind);
            _openSchemaByFieldsBind.Remove(bind);
            _openSchemaDateFieldBinds.Remove(bind);
            _daoLiveClockPropBinds.Remove(bind);
            _nowColsByRsBind.Remove(bind);
            _nowColsByFieldsBind.Remove(bind);
            _nowFieldBinds.Remove(bind);
        }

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
