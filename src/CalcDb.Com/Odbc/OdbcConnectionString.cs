using System.Text;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Parsed ODBC connection string (<c>DBQ=</c>, <c>Driver=</c>, <c>ReadOnly=</c>, <c>Pwd=</c>, <c>Uid=</c>, <c>DSN=</c>)
/// following ODBC 3.8 brace-escaping rules (<c>{...}</c> with <c>}}</c> escape; II-14 §31; A-02 <c>R-ODBC-1</c> <c>ODBC-LOAD</c>).
/// </summary>
internal sealed class OdbcConnectionString
{
    private readonly Dictionary<string, string> _attributes;

    private OdbcConnectionString(Dictionary<string, string> attributes)
    {
        _attributes = attributes;
    }

    public string Driver => Get("Driver");
    public string Dsn => Get("DSN");
    public string Dbq => Get("DBQ") is { Length: > 0 } dbq ? dbq : Get("Database");
    public string Uid => Get("Uid") is { Length: > 0 } uid ? uid : Get("User");
    public string Password => Get("Pwd") is { Length: > 0 } pwd ? pwd : Get("Password");

    public bool? ReadOnly
    {
        get
        {
            string raw = Get("ReadOnly");
            if (raw.Length == 0)
            {
                return null;
            }
            if (raw.Equals("1", StringComparison.Ordinal) ||
                raw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (raw.Equals("0", StringComparison.Ordinal) ||
                raw.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                raw.Equals("no", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return null;
        }
    }

    public string Get(string key) =>
        _attributes.TryGetValue(key, out string? value) ? value : string.Empty;

    public IReadOnlyDictionary<string, string> Attributes => _attributes;

    public static bool TryParse(string raw, out OdbcConnectionString? parsed, out string? error)
    {
        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        int n = raw.Length;

        while (i < n)
        {
            while (i < n && (raw[i] == ';' || char.IsWhiteSpace(raw[i])))
            {
                i++;
            }
            if (i >= n)
            {
                break;
            }

            int keyStart = i;
            while (i < n && raw[i] != '=' && raw[i] != ';')
            {
                i++;
            }
            if (i >= n || raw[i] != '=')
            {
                parsed = null;
                error = $"Invalid connection string attribute near position {keyStart}: missing '='.";
                return false;
            }

            string key = raw.Substring(keyStart, i - keyStart).Trim();
            if (key.Length == 0)
            {
                parsed = null;
                error = $"Invalid connection string attribute near position {keyStart}: empty keyword.";
                return false;
            }
            i++; // consume '='

            while (i < n && char.IsWhiteSpace(raw[i]))
            {
                i++;
            }

            string value;
            if (i < n && raw[i] == '{')
            {
                i++; // consume '{'
                StringBuilder sb = new();
                bool closed = false;
                while (i < n)
                {
                    if (raw[i] == '}')
                    {
                        if (i + 1 < n && raw[i + 1] == '}')
                        {
                            sb.Append('}');
                            i += 2;
                            continue;
                        }
                        i++; // consume closing '}'
                        closed = true;
                        break;
                    }
                    sb.Append(raw[i]);
                    i++;
                }
                if (!closed)
                {
                    parsed = null;
                    error = $"Unterminated braced value for keyword '{key}'.";
                    return false;
                }
                // Skip optional trailing spaces before ';' or end.
                while (i < n && char.IsWhiteSpace(raw[i]))
                {
                    i++;
                }
                if (i < n && raw[i] != ';')
                {
                    parsed = null;
                    error = $"Unexpected character '{raw[i]}' after braced value for keyword '{key}'.";
                    return false;
                }
                value = sb.ToString();
            }
            else
            {
                int valStart = i;
                while (i < n && raw[i] != ';')
                {
                    i++;
                }
                value = raw.Substring(valStart, i - valStart).Trim();
            }

            // ODBC precedence: first occurrence of a keyword wins if duplicated.
            map.TryAdd(key, value);
        }

        parsed = new OdbcConnectionString(map);
        error = null;
        return true;
    }

    /// <summary>
    /// Formats a completed output connection string for <c>SQLDriverConnectW</c> (without leaking password secrets).
    /// </summary>
    public string FormatCompleted(string resolvedFullPath, bool effectiveReadOnly)
    {
        string driver = Driver.Length > 0 ? Driver : "CalcDb ODBC Driver";
        StringBuilder sb = new();
        sb.Append("DRIVER=");
        AppendFormattedValue(sb, driver);
        sb.Append(";DBQ=");
        AppendFormattedValue(sb, resolvedFullPath);
        sb.Append(";ReadOnly=");
        sb.Append(effectiveReadOnly ? '1' : '0');
        sb.Append(";UID=");
        AppendFormattedValue(sb, Uid.Length > 0 ? Uid : "Admin");
        sb.Append(';');
        return sb.ToString();
    }

    private static void AppendFormattedValue(StringBuilder sb, string value)
    {
        bool needsBraces =
            value.IndexOfAny([';', '{', '}', '(', ')', '[', ']', ',', '?', '*', '=', '!', '@', ' ']) >= 0;
        if (!needsBraces)
        {
            sb.Append(value);
            return;
        }
        sb.Append('{');
        foreach (char c in value)
        {
            if (c == '}')
            {
                sb.Append("}}");
            }
            else
            {
                sb.Append(c);
            }
        }
        sb.Append('}');
    }

    public static OdbcConnectionString FromDirectConnect(string resolvedFullPath, string uid)
    {
        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase)
        {
            ["DBQ"] = resolvedFullPath,
            ["UID"] = uid.Length > 0 ? uid : "Admin",
        };
        return new OdbcConnectionString(map);
    }
}
