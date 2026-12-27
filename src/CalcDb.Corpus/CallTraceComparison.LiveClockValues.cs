using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CalcDb.Evidence;

namespace CalcDb.Corpus;

public static partial class CallTraceComparison
{
    private const string AdoConnectionIid = "{00001550-0000-0010-8000-00AA006D2EA4}";
    private const string AdoPropertiesIid = "{00000504-0000-0010-8000-00AA006D2EA4}";
    private const string AdoPropertyIid = "{00000503-0000-0010-8000-00AA006D2EA4}";
    private const string AdoFieldsIid = "{00001564-0000-0010-8000-00AA006D2EA4}";
    private const string AdoFieldIid = "{00001569-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxCatalogIid = "{00000603-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxTablesIid = "{00000611-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxViewsIid = "{00000614-0000-0010-8000-00AA006D2EA4}";
    private const string AdoxProceduresIid = "{00000626-0000-0010-8000-00AA006D2EA4}";

    private const string DaoDatabaseIid = "{00000071-0000-0010-8000-00AA006D2EA4}";
    private const string DaoTableDefIid = "{00000049-0000-0010-8000-00AA006D2EA4}";
    private const string DaoTableDefsIid = "{0000004B-0000-0010-8000-00AA006D2EA4}";
    private const string DaoQueryDefIid = "{00000079-0000-0010-8000-00AA006D2EA4}";
    private const string DaoQueryDefsIid = "{0000007B-0000-0010-8000-00AA006D2EA4}";
    private const string DaoContainersIid = "{00000095-0000-0010-8000-00AA006D2EA4}";
    private const string DaoContainerIid = "{00000091-0000-0010-8000-00AA006D2EA4}";
    private const string DaoDocumentsIid = "{0000009B-0000-0010-8000-00AA006D2EA4}";
    private const string DaoDocumentIid = "{00000099-0000-0010-8000-00AA006D2EA4}";
    private const string DaoPropertiesIid = "{00000029-0000-0010-8000-00AA006D2EA4}";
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
    private const string LiveClockDateOnlyPlaceholder = "<live-clock-date-only>";

    private enum LiveClockValueKind
    {
        None = 0,
        OpenSchemaDateField = 1,
        OpenSchemaGetRows = 2,
        DaoCatalogDateProperty = 3,
        SqlNowColumn = 4,
        SqlDateColumn = 5,
    }

    private enum SqlClockExprKind
    {
        None = 0,
        Now = 1,
        Date = 2,
    }

    private sealed record LiveClockSelectColumnSet(
        Dictionary<int, SqlClockExprKind> Ordinals,
        Dictionary<string, SqlClockExprKind> Aliases);

    /// <summary>
    /// Normalize live wall-clock <c>VT_DATE</c> (<c>vt == 7</c>) call results whose bits necessarily differ between
    /// runs (<see cref="LiveClockValuesNormalization"/>):
    /// <list type="number">
    /// <item>ADO <c>OpenSchema(16)</c> (<c>adSchemaProcedures</c>), <c>OpenSchema(20)</c> (<c>adSchemaTables</c>;
    /// 9-column <c>DATE_CREATED</c>/<c>DATE_MODIFIED</c> layout in <c>evidence/r-q54-excl-ddl-ix-cmd/ado-openschema-accdb</c>),
    /// and <c>OpenSchema(23)</c> (<c>adSchemaViews</c>) <c>DATE_CREATED</c> and <c>DATE_MODIFIED</c> values (via
    /// <c>Field.Value</c> or <c>GetRows</c>) on a database created or catalog-mutated earlier in the run
    /// (<c>evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb</c> <c>46c36f97ba.a1</c>
    /// calls <c>87</c>/<c>92[0..1].1[6..7].0</c>, <c>95</c>/<c>100[0].1[7..8].0</c>, <c>255</c>/<c>260[0..1].1[6..7].0</c>,
    /// <c>263</c>/<c>268[0].1[7..8].0</c>).</item>
    /// <item>DAO <c>DateCreated</c> and <c>LastUpdated</c> property values on <c>_TableDef</c>/<c>_QueryDef</c>/<c>Document</c>
    /// (via <c>Property.Value</c> or direct getter) for a database created or catalog-mutated earlier in the run
    /// (<c>evidence/r-q-fmt-sort/query-props-accdb</c> <c>06338a8d15.a1</c> calls <c>65[0..7].5[1..2].2</c>).</item>
    /// <item>SQL <c>SELECT ..., Now() [AS alias] ...</c> and <c>SELECT ..., Date() [AS alias] ...</c> (non-<c>UNION</c>,
    /// non-shadowed) projection column <c>Field.Value</c> results (<c>evidence/r-ado-1b/fields-meta-expressions</c>
    /// <c>79b112b382.a1</c> calls <c>15</c>/<c>21[0].1[17].0</c>, <c>32</c>/<c>38[0].1[17].0</c>;
    /// <c>evidence/r-cplx-rebuild/calc-admission</c> <c>5dd6393f7b.a1</c> calls <c>27</c>-<c>28</c> and
    /// <c>56</c>-<c>57</c>).</item>
    /// </list>
    /// Both captures must independently prove the exact live-clock slot (scoped per database path for catalog dates)
    /// and return valid finite modern <c>VT_DATE</c> values (<c>[36526.0, 73051.0]</c>) with <c>hr=0x00000000</c>.
    /// </summary>
    private static void NormalizeLiveClockValues(
        CaptureEvent[] expectedEvents,
        CaptureEvent[] actualEvents,
        JsonNode[] expectedNodes,
        JsonNode[] actualNodes,
        string oracleAttemptDirectory,
        string candidateAttemptDirectory,
        List<string> notes)
    {
        var expTracker = new LiveClockCaptureTracker(oracleAttemptDirectory);
        var actTracker = new LiveClockCaptureTracker(candidateAttemptDirectory);
        int openSchemaNormalized = 0;
        int daoPropNormalized = 0;
        int sqlNowNormalized = 0;
        int sqlDateNormalized = 0;

        int minLen = Math.Min(expectedEvents.Length, actualEvents.Length);
        for (int i = 0; i < minLen; i++)
        {
            LiveClockValueKind expKind = expTracker.Observe(expectedEvents, i, out int expSchemaId);
            LiveClockValueKind actKind = actTracker.Observe(actualEvents, i, out int actSchemaId);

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
            if (!TryReadModernLiveClockDate(expRes, out double expOaDate)
                || !TryReadModernLiveClockDate(actRes, out double actOaDate)
                || string.Equals(expRes.Bits, actRes.Bits, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (expKind == LiveClockValueKind.SqlDateColumn
                && (Math.Truncate(expOaDate) != expOaDate || Math.Truncate(actOaDate) != actOaDate))
            {
                continue;
            }
            if (expectedNodes[i] is not JsonObject expObj || actualNodes[i] is not JsonObject actObj
                || expObj["result"] is not JsonObject expResNode || actObj["result"] is not JsonObject actResNode)
            {
                continue;
            }

            string placeholder = expKind == LiveClockValueKind.SqlDateColumn
                ? LiveClockDateOnlyPlaceholder
                : LiveClockDatePlaceholder;
            NormalizeDateJsonNode(expResNode, placeholder);
            NormalizeDateJsonNode(actResNode, placeholder);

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
                case LiveClockValueKind.SqlDateColumn:
                    sqlDateNormalized++;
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
        if (sqlDateNormalized > 0)
        {
            notes.Add($"{LiveClockValuesNormalization}: normalized {sqlDateNormalized} SQL SELECT Date() VT_DATE value(s)");
        }
    }

    private static void NormalizeDateJsonNode(JsonObject dateNode, string placeholder = LiveClockDatePlaceholder)
    {
        dateNode["bits"] = placeholder;
        if (dateNode.ContainsKey("display"))
        {
            dateNode["display"] = placeholder;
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
    /// Extracts 0-based column ordinals and non-shadowed aliases of bare <c>Now()</c> and <c>Date()</c> projection
    /// items from a non-<c>UNION</c>, non-<c>INTO</c> top-level <c>SELECT ... [FROM ...]</c> query
    /// (<c>evidence/r-ado-1b/fields-meta-expressions</c> <c>79b112b382.a1</c> calls <c>15</c>, <c>32</c>;
    /// <c>evidence/r-cplx-rebuild/calc-admission</c> <c>5dd6393f7b.a1</c> calls <c>27</c>, <c>56</c>).
    /// Returns <c>false</c> for non-<c>SELECT</c>, <c>UNION</c>, <c>SELECT ... INTO</c>, or queries with no bare
    /// <c>Now()</c>/<c>Date()</c> item; refuses alias lookup whenever an earlier non-clock column or wildcard (<c>*</c>)
    /// could shadow the alias.
    /// </summary>
    private static bool TryFindLiveClockSelectColumns(string sql, out LiveClockSelectColumnSet columns)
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

        // Split top-level projection items until top-level FROM or ';'; immediately reject INTO / UNION.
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

        if (quote != '\0' || inBracket || depth != 0)
        {
            return false;
        }
        items.Add(span[itemStart..pos].ToString());

        // Gate 4 Finding 1: scan past FROM so any top-level UNION branch (whose later rows may carry deterministic
        // dates) disqualifies the entire query from live-clock Now() normalization.
        if (stoppedAtFrom && ContainsTopLevelUnion(span[pos..]))
        {
            return false;
        }

        Dictionary<int, SqlClockExprKind>? ordinals = null;
        Dictionary<string, SqlClockExprKind>? aliases = null;
        var earlierNonClockNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            SqlClockExprKind clockKind = ClassifyBareClockCall(expr);
            if (clockKind != SqlClockExprKind.None)
            {
                // Gate 4 Finding 4: once a wildcard appeared earlier, neither ordinal nor alias is safe (unknown table
                // columns may shadow the alias); also skip aliases already claimed by an earlier non-clock column.
                if (sawWildcard)
                {
                    continue;
                }
                ordinals ??= [];
                ordinals[idx] = clockKind;
                if (!string.IsNullOrEmpty(alias) && !earlierNonClockNames.Contains(alias))
                {
                    aliases ??= new Dictionary<string, SqlClockExprKind>(StringComparer.OrdinalIgnoreCase);
                    aliases.TryAdd(alias, clockKind);
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(alias))
                {
                    earlierNonClockNames.Add(alias);
                }
                else if (TryExtractSimpleColumnName(expr, out string colName))
                {
                    earlierNonClockNames.Add(colName);
                }
                else
                {
                    earlierNonClockNames.Add($"Expr{1000 + idx}");
                }
            }
        }

        if (ordinals is null || (ordinals.Count == 0 && (aliases is null || aliases.Count == 0)))
        {
            return false;
        }
        columns = new LiveClockSelectColumnSet(ordinals, aliases ?? new Dictionary<string, SqlClockExprKind>(StringComparer.OrdinalIgnoreCase));
        return true;
    }

    private static bool ContainsTopLevelUnion(ReadOnlySpan<char> tail)
    {
        int depth = 0;
        char quote = '\0';
        bool inBracket = false;
        for (int i = 0; i < tail.Length; i++)
        {
            char ch = tail[i];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    if (i + 1 < tail.Length && tail[i + 1] == quote)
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
                if (depth > 0)
                {
                    depth--;
                }
                continue;
            }
            if (depth == 0
                && (i == 0 || !IsIdentChar(tail[i - 1]))
                && StartsWithKeyword(tail[i..], "UNION"))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryExtractSimpleColumnName(ReadOnlySpan<char> expr, out string name)
    {
        expr = expr.Trim();
        int lastDot = expr.LastIndexOf('.');
        if (lastDot >= 0 && lastDot + 1 < expr.Length)
        {
            expr = expr[(lastDot + 1)..].Trim();
        }
        if (expr.Length >= 2 && expr[0] == '[' && expr[^1] == ']')
        {
            name = expr[1..^1].ToString();
            return name.Length > 0;
        }
        if (expr.Length == 0)
        {
            name = "";
            return false;
        }
        for (int i = 0; i < expr.Length; i++)
        {
            if (!IsIdentChar(expr[i]))
            {
                name = "";
                return false;
            }
        }
        name = expr.ToString();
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

    private enum SelectItemTokenKind
    {
        Ident,
        Quoted,
        Bracketed,
        Paren,
        Punct,
    }

    private static void SplitSelectItemAlias(ReadOnlySpan<char> item, out ReadOnlySpan<char> expr, out string? alias)
    {
        item = item.Trim();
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
                && (char.IsWhiteSpace(item[i - 1]) || (!IsIdentChar(item[i - 1]) && item[i - 1] != '.'))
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
            alias = UnwrapSelectAliasToken(item[(lastAsPos + 2)..].Trim());
            return;
        }

        // Gate 4 Major 1: Jet/ACE SQL also allows whitespace-separated implicit aliases without AS
        // (e.g. `SELECT #2024-01-01# X, Date() AS X` or `SELECT OtherGuid G, G`). Tokenize top-level
        // spans so a trailing implicit alias is recognized and cannot bypass shadowing protection.
        var tokens = new List<(int Start, int End, SelectItemTokenKind Kind)>();
        int pos = 0;
        while (pos < item.Length)
        {
            while (pos < item.Length && char.IsWhiteSpace(item[pos]))
            {
                pos++;
            }
            if (pos >= item.Length)
            {
                break;
            }
            int start = pos;
            char ch = item[pos];
            if (ch is '\'' or '"' or '#')
            {
                char q = ch;
                pos++;
                while (pos < item.Length)
                {
                    if (item[pos] == q)
                    {
                        if (pos + 1 < item.Length && item[pos + 1] == q)
                        {
                            pos += 2;
                            continue;
                        }
                        pos++;
                        break;
                    }
                    pos++;
                }
                tokens.Add((start, pos, SelectItemTokenKind.Quoted));
            }
            else if (ch == '[')
            {
                pos++;
                while (pos < item.Length && item[pos] != ']')
                {
                    pos++;
                }
                if (pos < item.Length)
                {
                    pos++;
                }
                tokens.Add((start, pos, SelectItemTokenKind.Bracketed));
            }
            else if (ch == '(')
            {
                int pDepth = 1;
                pos++;
                char pQuote = '\0';
                bool pBracket = false;
                while (pos < item.Length && pDepth > 0)
                {
                    char pc = item[pos];
                    if (pQuote != '\0')
                    {
                        if (pc == pQuote)
                        {
                            if (pos + 1 < item.Length && item[pos + 1] == pQuote)
                            {
                                pos += 2;
                                continue;
                            }
                            pQuote = '\0';
                        }
                    }
                    else if (pBracket)
                    {
                        if (pc == ']')
                        {
                            pBracket = false;
                        }
                    }
                    else if (pc is '\'' or '"' or '#')
                    {
                        pQuote = pc;
                    }
                    else if (pc == '[')
                    {
                        pBracket = true;
                    }
                    else if (pc == '(')
                    {
                        pDepth++;
                    }
                    else if (pc == ')')
                    {
                        pDepth--;
                    }
                    pos++;
                }
                tokens.Add((start, pos, SelectItemTokenKind.Paren));
            }
            else if (IsIdentChar(ch))
            {
                pos++;
                while (pos < item.Length && IsIdentChar(item[pos]))
                {
                    pos++;
                }
                tokens.Add((start, pos, SelectItemTokenKind.Ident));
            }
            else
            {
                pos++;
                tokens.Add((start, pos, SelectItemTokenKind.Punct));
            }
        }

        if (tokens.Count >= 2)
        {
            (int Start, int End, SelectItemTokenKind Kind) last = tokens[^1];
            (int Start, int End, SelectItemTokenKind Kind) prev = tokens[^2];
            if (last.Start > prev.End
                && CanEndSqlExpr(item[prev.Start..prev.End], prev.Kind)
                && IsImplicitAliasCandidate(item[last.Start..last.End], last.Kind))
            {
                expr = item[..last.Start].Trim();
                alias = UnwrapSelectAliasToken(item[last.Start..last.End]);
            }
        }
    }

    private static string UnwrapSelectAliasToken(ReadOnlySpan<char> rawAlias)
    {
        if (rawAlias.Length >= 2 && rawAlias[0] == '[' && rawAlias[^1] == ']')
        {
            rawAlias = rawAlias[1..^1];
        }
        else if (rawAlias.Length >= 2 && rawAlias[0] == '"' && rawAlias[^1] == '"')
        {
            rawAlias = rawAlias[1..^1];
        }
        return rawAlias.ToString();
    }

    private static bool CanEndSqlExpr(ReadOnlySpan<char> token, SelectItemTokenKind kind)
    {
        if (kind is SelectItemTokenKind.Quoted or SelectItemTokenKind.Bracketed or SelectItemTokenKind.Paren)
        {
            return true;
        }
        if (kind != SelectItemTokenKind.Ident)
        {
            return false;
        }
        return !IsSqlOperatorKeyword(token);
    }

    private static bool IsImplicitAliasCandidate(ReadOnlySpan<char> token, SelectItemTokenKind kind)
    {
        if (kind == SelectItemTokenKind.Bracketed)
        {
            return token.Length >= 3 && token[0] == '[' && token[^1] == ']';
        }
        if (kind == SelectItemTokenKind.Quoted)
        {
            return token.Length >= 3 && token[0] == '"' && token[^1] == '"';
        }
        if (kind != SelectItemTokenKind.Ident || token.IsEmpty)
        {
            return false;
        }
        char first = token[0];
        if (!char.IsLetter(first) && first != '_')
        {
            return false;
        }
        return !IsSqlOperatorKeyword(token)
            && !token.Equals("NULL", StringComparison.OrdinalIgnoreCase)
            && !token.Equals("TRUE", StringComparison.OrdinalIgnoreCase)
            && !token.Equals("FALSE", StringComparison.OrdinalIgnoreCase)
            && !token.Equals("ASC", StringComparison.OrdinalIgnoreCase)
            && !token.Equals("DESC", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSqlOperatorKeyword(ReadOnlySpan<char> token) =>
        token.Equals("AND", StringComparison.OrdinalIgnoreCase)
        || token.Equals("OR", StringComparison.OrdinalIgnoreCase)
        || token.Equals("NOT", StringComparison.OrdinalIgnoreCase)
        || token.Equals("XOR", StringComparison.OrdinalIgnoreCase)
        || token.Equals("EQV", StringComparison.OrdinalIgnoreCase)
        || token.Equals("IMP", StringComparison.OrdinalIgnoreCase)
        || token.Equals("MOD", StringComparison.OrdinalIgnoreCase)
        || token.Equals("IS", StringComparison.OrdinalIgnoreCase)
        || token.Equals("IN", StringComparison.OrdinalIgnoreCase)
        || token.Equals("LIKE", StringComparison.OrdinalIgnoreCase)
        || token.Equals("BETWEEN", StringComparison.OrdinalIgnoreCase);

    private static SqlClockExprKind ClassifyBareClockCall(ReadOnlySpan<char> expr)
    {
        expr = expr.Trim();
        if (expr.StartsWith("Now", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> tail = expr[3..].Trim();
            if (tail.Length >= 2 && tail[0] == '(' && tail[^1] == ')' && tail[1..^1].Trim().IsEmpty)
            {
                return SqlClockExprKind.Now;
            }
        }
        else if (expr.StartsWith("Date", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> tail = expr[4..].Trim();
            if (tail.Length >= 2 && tail[0] == '(' && tail[^1] == ')' && tail[1..^1].Trim().IsEmpty)
            {
                return SqlClockExprKind.Date;
            }
        }
        return SqlClockExprKind.None;
    }

    private static string? TryExtractDataSourceFromConnectionString(string connStr)
    {
        ReadOnlySpan<char> span = connStr.AsSpan();
        int pos = 0;
        while (pos < span.Length)
        {
            int semi = span[pos..].IndexOf(';');
            ReadOnlySpan<char> part = semi < 0 ? span[pos..] : span.Slice(pos, semi);
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                ReadOnlySpan<char> key = part[..eq].Trim();
                if (key.Equals("Data Source", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("DBQ", StringComparison.OrdinalIgnoreCase))
                {
                    ReadOnlySpan<char> val = part[(eq + 1)..].Trim();
                    if (val.Length >= 2 && ((val[0] == '"' && val[^1] == '"') || (val[0] == '\'' && val[^1] == '\'')))
                    {
                        val = val[1..^1].Trim();
                    }
                    return val.IsEmpty ? null : val.ToString();
                }
            }
            if (semi < 0)
            {
                break;
            }
            pos += semi + 1;
        }
        return null;
    }

    private sealed class LiveClockCaptureTracker(string attemptDirectory)
    {
        private readonly string _attemptBackslash = attemptDirectory.TrimEnd('\\', '/').Replace('/', '\\');
        private readonly string _attemptForward = attemptDirectory.TrimEnd('\\', '/').Replace('\\', '/');

        private readonly Dictionary<string, string> _bindTypeIid = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _dbPathByBind = new(StringComparer.Ordinal);
        private readonly HashSet<string> _liveCatalogWriteDbPaths = new(StringComparer.OrdinalIgnoreCase);

        // ADO Connection -> Properties -> Property("Data Source") parent chain for extracting the connection's DB path.
        private readonly Dictionary<string, string> _adoPropsOwnerConn = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _adoDataSourcePropOwnerConn = new(StringComparer.Ordinal);

        // OpenSchema(16/20/23) tracking + Recordset -> Fields -> Field parent chain for cascading invalidation.
        private readonly Dictionary<string, int> _openSchemaByRsBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _openSchemaByFieldsBind = new(StringComparer.Ordinal);
        private readonly HashSet<string> _openSchemaDateFieldBinds = new(StringComparer.Ordinal);

        // DAO TableDef/QueryDef/Document -> Properties -> Property("DateCreated"/"LastUpdated") chain.
        private readonly HashSet<string> _daoCatalogPropsBinds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _daoCatalogPropBinds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _daoLiveClockPropBinds = new(StringComparer.Ordinal);

        // SQL SELECT Now()/Date() tracking + Recordset -> Fields -> Field parent chain.
        private readonly Dictionary<string, LiveClockSelectColumnSet> _clockColsByRsBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, LiveClockSelectColumnSet> _clockColsByFieldsBind = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SqlClockExprKind> _clockFieldBinds = new(StringComparer.Ordinal);

        // Parent-child links so Close / Open / Release / rebind cascade-invalidate child Fields / Field bindings.
        private readonly Dictionary<string, string> _fieldsOwnerRs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _fieldOwnerFields = new(StringComparer.Ordinal);

        public LiveClockValueKind Observe(CaptureEvent[] events, int index, out int schemaId)
        {
            schemaId = 0;
            CaptureEvent e = events[index];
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

                case EnumEvent en when en.ProgramPath.EndsWith(".next", StringComparison.Ordinal)
                    && en.Steps.Count > 0
                    && en.Steps[0].Op == "Next"
                    && en.Steps[0].Hresult == EvidenceSlim.SOk
                    && en.Steps[0].Fetched > 0:
                    if (TryFindEnumItemReleaseBind(events, index, en.ProgramPath) is { } enumBind)
                    {
                        ClearBind(enumBind);
                        if (en.Steps[0].Item?.TypeIid is { Length: > 0 } itemIid)
                        {
                            _bindTypeIid[enumBind] = itemIid;
                        }
                        if (_dbPathByBind.TryGetValue(en.Target, out string? enumParentDb))
                        {
                            _dbPathByBind[enumBind] = enumParentDb;
                        }
                    }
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
            _dbPathByBind.TryGetValue(target, out string? targetDbPath);

            LiveClockValueKind resultKind = LiveClockValueKind.None;

            // 1. Classify read calls against bindings established by prior events.
            if (ok)
            {
                if (string.Equals(inv.Member, "Value", StringComparison.OrdinalIgnoreCase) && inv.Args.Count == 0)
                {
                    if (_openSchemaDateFieldBinds.Contains(target) && IsLiveCatalogWritePath(targetDbPath))
                    {
                        resultKind = LiveClockValueKind.OpenSchemaDateField;
                    }
                    else if (_daoLiveClockPropBinds.Contains(target) && IsLiveCatalogWritePath(targetDbPath))
                    {
                        resultKind = LiveClockValueKind.DaoCatalogDateProperty;
                    }
                    else if (_clockFieldBinds.TryGetValue(target, out SqlClockExprKind fieldClockKind))
                    {
                        resultKind = fieldClockKind == SqlClockExprKind.Date
                            ? LiveClockValueKind.SqlDateColumn
                            : LiveClockValueKind.SqlNowColumn;
                    }
                }
                else if (string.Equals(inv.Member, "GetRows", StringComparison.OrdinalIgnoreCase)
                    && _openSchemaByRsBind.TryGetValue(target, out int activeSchema)
                    && IsLiveCatalogWritePath(targetDbPath)
                    && (inv.Args.Count < 3 || inv.Args[2].Vt is 0 or 10))
                {
                    schemaId = activeSchema;
                    resultKind = LiveClockValueKind.OpenSchemaGetRows;
                }
                else if (IsDaoLiveClockPropertyName(inv.Member)
                    && inv.Flags == 2
                    && inv.Args.Count == 0
                    && IsLiveCatalogWritePath(targetDbPath)
                    && targetIid is not null
                    && IsDaoCatalogObjectIid(targetIid))
                {
                    resultKind = LiveClockValueKind.DaoCatalogDateProperty;
                }
            }

            // 2. Track per-database paths and per-database live catalog writes.
            string? createdOrOpenedDbPath = null;
            if (ok)
            {
                if (string.Equals(inv.Member, "CreateDatabase", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string rawCreatePath))
                {
                    createdOrOpenedDbPath = NormalizeDbPath(rawCreatePath);
                    _liveCatalogWriteDbPaths.Add(createdOrOpenedDbPath);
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
                        _liveCatalogWriteDbPaths.Add(createdOrOpenedDbPath);
                        _dbPathByBind[target] = createdOrOpenedDbPath;
                    }
                }
                else if (string.Equals(inv.Member, "ConnectionString", StringComparison.OrdinalIgnoreCase)
                    && targetIid is not null
                    && string.Equals(targetIid, AdoConnectionIid, StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string cnStr)
                    && TryExtractDataSourceFromConnectionString(cnStr) is { } cnDs)
                {
                    _dbPathByBind[target] = NormalizeDbPath(cnDs);
                }
                else if (string.Equals(inv.Member, "Value", StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && _adoDataSourcePropOwnerConn.TryGetValue(target, out string? ownerConn)
                    && TryReadCapturedBstr(inv.Args[0], out string propDs)
                    && !string.IsNullOrWhiteSpace(propDs))
                {
                    _dbPathByBind[ownerConn] = NormalizeDbPath(propDs);
                }
                else if (string.Equals(inv.Member, "Open", StringComparison.OrdinalIgnoreCase)
                    && targetIid is not null
                    && string.Equals(targetIid, AdoConnectionIid, StringComparison.OrdinalIgnoreCase)
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string openConnStr)
                    && TryExtractDataSourceFromConnectionString(openConnStr) is { } openDs)
                {
                    _dbPathByBind[target] = NormalizeDbPath(openDs);
                }
                else if (string.Equals(inv.Member, "CreateQueryDef", StringComparison.OrdinalIgnoreCase)
                    && targetDbPath is not null
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string qdName)
                    && !string.IsNullOrWhiteSpace(qdName))
                {
                    // Gate 4 Finding 3: only persisted (named) QueryDefs write to MSysObjects; unnamed "" drafts do not.
                    _liveCatalogWriteDbPaths.Add(targetDbPath);
                }
                else if (string.Equals(inv.Member, "Execute", StringComparison.OrdinalIgnoreCase)
                    && targetDbPath is not null
                    && inv.Args.Count >= 1
                    && TryReadCapturedBstr(inv.Args[0], out string execSql)
                    && IsLeadingCreateCatalogDdl(execSql))
                {
                    _liveCatalogWriteDbPaths.Add(targetDbPath);
                }
                else if (string.Equals(inv.Member, "Append", StringComparison.OrdinalIgnoreCase)
                    && targetDbPath is not null
                    && targetIid is not null
                    && (string.Equals(targetIid, DaoTableDefsIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, DaoQueryDefsIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, AdoxTablesIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, AdoxViewsIid, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetIid, AdoxProceduresIid, StringComparison.OrdinalIgnoreCase)))
                {
                    _liveCatalogWriteDbPaths.Add(targetDbPath);
                }
            }

            // Refresh targetDbPath in case Connection.Open / Catalog.Create just updated it.
            _dbPathByBind.TryGetValue(target, out targetDbPath);

            // 3. Update target state on Close / Open / Name (with cascading child invalidation for Recordset reuse).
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
                    && TryReadCapturedBstr(inv.Args[0], out string openSql)
                    && TryFindLiveClockSelectColumns(openSql, out LiveClockSelectColumnSet openClockCols))
                {
                    _clockColsByRsBind[target] = openClockCols;
                }
            }
            else if (ok
                && string.Equals(inv.Member, "Name", StringComparison.OrdinalIgnoreCase)
                && inv.Args.Count == 0
                && _daoCatalogPropBinds.Contains(target))
            {
                // Gate 4 Finding 6: only DAO Properties originating from _TableDef/_QueryDef/Document qualify.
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

                    // Propagate database path from created/opened DB or parent object.
                    string? boundDbPath = createdOrOpenedDbPath ?? targetDbPath;
                    if (boundDbPath is not null && IsDbPathPropagatingIid(resIid))
                    {
                        _dbPathByBind[bind] = boundDbPath;
                    }

                    // Track ADO Connection -> Properties -> Property("Data Source") to capture Data Source assignment.
                    if (string.Equals(inv.Member, "Properties", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(resIid, AdoPropertiesIid, StringComparison.OrdinalIgnoreCase)
                        && targetIid is not null
                        && string.Equals(targetIid, AdoConnectionIid, StringComparison.OrdinalIgnoreCase))
                    {
                        _adoPropsOwnerConn[bind] = target;
                    }
                    else if (string.Equals(inv.Member, "Item", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(resIid, AdoPropertyIid, StringComparison.OrdinalIgnoreCase)
                        && _adoPropsOwnerConn.TryGetValue(target, out string? dsOwnerConn)
                        && inv.Args.Count >= 1
                        && TryReadCapturedBstr(inv.Args[0], out string adoPropName)
                        && string.Equals(adoPropName, "Data Source", StringComparison.OrdinalIgnoreCase))
                    {
                        _adoDataSourcePropOwnerConn[bind] = dsOwnerConn;
                    }

                    // Track DAO _TableDef/_QueryDef/Document -> Properties -> Property chain.
                    if (string.Equals(inv.Member, "Properties", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(resIid, DaoPropertiesIid, StringComparison.OrdinalIgnoreCase)
                        && targetIid is not null
                        && IsDaoCatalogObjectIid(targetIid))
                    {
                        _daoCatalogPropsBinds.Add(bind);
                    }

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
                        && TryFindLiveClockSelectColumns(rsSql, out LiveClockSelectColumnSet rsClockCols))
                    {
                        _clockColsByRsBind[bind] = rsClockCols;
                    }
                    else if (string.Equals(inv.Member, "Fields", StringComparison.OrdinalIgnoreCase)
                        && IsFieldsIid(resIid))
                    {
                        _fieldsOwnerRs[bind] = target;
                        if (_openSchemaByRsBind.TryGetValue(target, out int parentSchema))
                        {
                            _openSchemaByFieldsBind[bind] = parentSchema;
                        }
                        if (_clockColsByRsBind.TryGetValue(target, out LiveClockSelectColumnSet? parentClockCols))
                        {
                            _clockColsByFieldsBind[bind] = parentClockCols;
                        }
                    }
                    else if (string.Equals(inv.Member, "Item", StringComparison.OrdinalIgnoreCase) && inv.Args.Count >= 1)
                    {
                        if (IsFieldIid(resIid))
                        {
                            _fieldOwnerFields[bind] = target;
                        }
                        if (string.Equals(resIid, AdoFieldIid, StringComparison.OrdinalIgnoreCase)
                            && _openSchemaByFieldsBind.TryGetValue(target, out int fieldsSchema)
                            && TryGetOpenSchemaDateLayout(fieldsSchema, out _, out int dc1, out int dc2)
                            && ((TryReadCapturedInt32(inv.Args[0], out int ord) && (ord == dc1 || ord == dc2))
                                || (TryReadCapturedBstr(inv.Args[0], out string colName) && IsOpenSchemaDateColumnName(colName))))
                        {
                            _openSchemaDateFieldBinds.Add(bind);
                        }
                        if (IsFieldIid(resIid)
                            && _clockColsByFieldsBind.TryGetValue(target, out LiveClockSelectColumnSet? clockCols))
                        {
                            if (TryReadCapturedInt32(inv.Args[0], out int clockOrd)
                                && clockCols.Ordinals.TryGetValue(clockOrd, out SqlClockExprKind ordClockKind))
                            {
                                _clockFieldBinds[bind] = ordClockKind;
                            }
                            else if (TryReadCapturedBstr(inv.Args[0], out string clockName)
                                && clockCols.Aliases.TryGetValue(clockName, out SqlClockExprKind nameClockKind))
                            {
                                _clockFieldBinds[bind] = nameClockKind;
                            }
                        }
                        if (string.Equals(resIid, DaoPropertyIid, StringComparison.OrdinalIgnoreCase)
                            && _daoCatalogPropsBinds.Contains(target))
                        {
                            _daoCatalogPropBinds.Add(bind);
                            if (TryReadCapturedBstr(inv.Args[0], out string itemPropName)
                                && IsDaoLiveClockPropertyName(itemPropName))
                            {
                                _daoLiveClockPropBinds.Add(bind);
                            }
                        }
                    }
                }
            }

            return resultKind;
        }

        private bool IsLiveCatalogWritePath(string? dbPath) =>
            dbPath is not null && _liveCatalogWriteDbPaths.Contains(dbPath);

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
            _openSchemaByRsBind.Remove(rsBind);
            _clockColsByRsBind.Remove(rsBind);

            // Gate 4 Finding 2: cascade-invalidate any held child Fields and Field bindings when rs closes/reopens/releases.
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
            _openSchemaByFieldsBind.Remove(fieldsBind);
            _clockColsByFieldsBind.Remove(fieldsBind);
            _fieldsOwnerRs.Remove(fieldsBind);

            List<string>? childFieldBinds = null;
            foreach (KeyValuePair<string, string> kv in _fieldOwnerFields)
            {
                if (string.Equals(kv.Value, fieldsBind, StringComparison.Ordinal))
                {
                    childFieldBinds ??= [];
                    childFieldBinds.Add(kv.Key);
                }
            }
            if (childFieldBinds is not null)
            {
                foreach (string f in childFieldBinds)
                {
                    _openSchemaDateFieldBinds.Remove(f);
                    _clockFieldBinds.Remove(f);
                    _fieldOwnerFields.Remove(f);
                }
            }
        }

        private void ClearBind(string bind)
        {
            InvalidateRecordsetState(bind);
            InvalidateFieldsState(bind);

            _bindTypeIid.Remove(bind);
            _dbPathByBind.Remove(bind);
            _adoPropsOwnerConn.Remove(bind);
            _adoDataSourcePropOwnerConn.Remove(bind);
            _openSchemaDateFieldBinds.Remove(bind);
            _daoCatalogPropsBinds.Remove(bind);
            _daoCatalogPropBinds.Remove(bind);
            _daoLiveClockPropBinds.Remove(bind);
            _clockFieldBinds.Remove(bind);
            _fieldOwnerFields.Remove(bind);
        }

        private static string? TryFindEnumItemReleaseBind(CaptureEvent[] events, int enumIndex, string progPath)
        {
            string itemPrefix = progPath[..^"next".Length];
            string expectedReleasePath = itemPrefix + "release";
            for (int j = enumIndex + 1; j < events.Length; j++)
            {
                string nextPath = events[j].ProgramPath;
                if (!nextPath.StartsWith(itemPrefix, StringComparison.Ordinal))
                {
                    break;
                }
                if (nextPath == expectedReleasePath && events[j] is ReleaseEvent rel && !string.IsNullOrEmpty(rel.Target))
                {
                    return rel.Target;
                }
            }
            return null;
        }

        private static bool IsDaoCatalogObjectIid(string iid) =>
            string.Equals(iid, DaoTableDefIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoQueryDefIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoDocumentIid, StringComparison.OrdinalIgnoreCase);

        private static bool IsDbPathPropagatingIid(string iid) =>
            string.Equals(iid, DaoDatabaseIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoTableDefsIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoTableDefIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoQueryDefsIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoQueryDefIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoContainersIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoContainerIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoDocumentsIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoDocumentIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoPropertiesIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, DaoPropertyIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoConnectionIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoRecordsetIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoFieldsIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoFieldIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoxCatalogIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoxTablesIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoxViewsIid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(iid, AdoxProceduresIid, StringComparison.OrdinalIgnoreCase);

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
