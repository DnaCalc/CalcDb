using CalcDb.Expressions.Host;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions;

/// <summary>Whether a function name is available in the standalone expression service (II-10 §13, EXPR-INVENTORY).</summary>
public enum FunctionAvailability : byte
{
    /// <summary>Bound to a kernel operation.</summary>
    Available,

    /// <summary>Not known to standalone ACE: 3072 "Unknown function name" in a Find criteria.</summary>
    Unknown,

    /// <summary>A domain aggregate: 3072 "Function is not available in expressions" in a Find criteria.</summary>
    Domain,

    /// <summary>Blocked in queries: 3072 "Function is not available in expressions" (r-def-expr-sql/expr-filehandle-functions-unopened: Input).</summary>
    NotAvailableInQuery,
}

/// <summary>Expression-layer functions evaluated directly in <see cref="ExpressionEvaluator"/> rather than as one <see cref="ScalarOperation"/>.</summary>
internal enum ExprFunction : byte
{
    None,
    InStr,
    StrComp,
    IIf,
    Switch,
    Choose,
    String,
    StringDollar,
    VarType,
    TypeName,
    Space,
    SpaceDollar,
    Trim,
    TrimDollar,
    LTrim,
    LTrimDollar,
    RTrim,
    RTrimDollar,
    ChrW,
    ChrWDollar,
    ChrDollar,
    Asc,
    AscW,
    Sqr,
    Exp,
    Log,
    Sin,
    Cos,
    Tan,
    Atn,
    CVDate,
    LeftDollar,
    RightDollar,
    MidDollar,
    UCaseDollar,
    LCase,
    LCaseDollar,
    LenB,
    LeftB,
    RightB,
    MidB,
    InStrB,
    InStrRev,
    Hex,
    HexDollar,
    Oct,
    OctDollar,
    IsNumeric,
    IsDate,
    Replace,
    StrReverse,
    Format,
    FormatDollar,
    FormatNumber,
    FormatCurrency,
    FormatPercent,
    FormatDateTime,
    DateAdd,
    DateDiff,
    DatePart,
    Weekday,
    WeekdayName,
    MonthName,
    Year,
    Month,
    Day,
    Hour,
    Minute,
    Second,
    DateValue,
    TimeValue,
    TimeSerial,
    Date,
    Now,
    Time,
    Timer,
    Rnd,
    StrConv,
    AscB,
    Str,
    StrDollar,
    PPmt,
    IPmt,
    Pmt,
    FV,
    PV,
    NPer,
    Rate,
    DDB,
    SLN,
    SYD,
    Partition,
    RGB,
    QBColor,
    IMEStatus,
    IsMissing,
    IsObject,
    GenGUID,
}

/// <summary>
/// The functions an expression may call (II-10 §13: an inventory of executable descriptors). Available: the kernel's
/// functions and the expression-layer functions decided by retained records (qualified.md "R-EXPR-1 Branch B,
/// EXPR-RUNTIME"; r-expr-1, r-expr-1b, r-wire, r-def-expr-sql, r-q3-sql, r-q4-values). Unknown: the names standalone ACE
/// lacks (qualified.md "function availability": Nz, CVErr, …; r-expr-1b/str-chr-asc-range ChrB; r-expr-1b/num-sqr-exp-log-trig
/// Atan2, Pi, Sinh, Sec, Tanh, Cot). Domain: the domain aggregates (DMax asked in Find). Any other name is not in this
/// inventory: the binder names it instead of guessing whether ACE knows it.
/// </summary>
public static class FunctionInventory
{
    /// <summary>A function's availability, its kernel operation (null for expression-layer, Unknown, and Domain entries) and its result's static type.</summary>
    public readonly record struct Entry(FunctionAvailability Availability, ScalarOperation? Operation, StaticType Type);

    /// <summary>
    /// Capability and host-family metadata for a function in <see cref="FunctionInventory"/>
    /// (II-10 §§22–23; <c>evidence/r-access-host/eval-context</c>, <c>sandbox-control</c>).
    /// </summary>
    public readonly record struct FunctionMetadata(
        string CanonicalName,
        FunctionAvailability Availability,
        FunctionSemanticFamily Family,
        string PolicyCapabilityIdentity,
        bool IsSandboxBlockedInExpressionService,
        bool RequiresHostContext);

    private readonly record struct Record(Entry Entry, ExprFunction Function, FunctionMetadata Metadata);

    private static readonly Dictionary<string, Record> Names = Build();

    public static Entry? Resolve(string name) => Names.TryGetValue(name, out Record r) ? r.Entry : null;

    /// <summary>Return capability/host-family metadata for <paramref name="name"/> without altering standalone <see cref="Resolve"/>.</summary>
    public static FunctionMetadata? ResolveMetadata(string name) => Names.TryGetValue(name, out Record r) ? r.Metadata : null;

    internal static ExprFunction ResolveExpressionFunction(string name) => Names.TryGetValue(name, out Record r) ? r.Function : ExprFunction.None;

    private static Dictionary<string, Record> Build()
    {
        var names = new Dictionary<string, Record>(StringComparer.OrdinalIgnoreCase);
        void Available(string name, ScalarOperation op, StaticType type = StaticType.Value) =>
            names.Add(name, new Record(
                new Entry(FunctionAvailability.Available, op, type),
                ExprFunction.None,
                new FunctionMetadata(name, FunctionAvailability.Available, FunctionSemanticFamily.Builtin, BuiltinCapability(name), false, false)));
        void Expr(string name, ExprFunction fn, StaticType type = StaticType.Value) =>
            names.Add(name, new Record(
                new Entry(FunctionAvailability.Available, null, type),
                fn,
                new FunctionMetadata(name, FunctionAvailability.Available, FunctionSemanticFamily.Builtin, BuiltinCapability(name), false, false)));

        static string BuiltinCapability(string name) => name.ToUpperInvariant() switch
        {
            "DATE" or "NOW" or "TIME" or "TIMER" => HostCapabilityIds.BuiltinClock,
            "RND" => HostCapabilityIds.BuiltinRnd,
            "GENGUID" => HostCapabilityIds.BuiltinGuid,
            "IMESTATUS" => HostCapabilityIds.BuiltinIme,
            "VARTYPE" or "TYPENAME" or "ISNULL" or "ISEMPTY" or "ISERROR" or "ISNUMERIC" or "ISDATE" or "ISMISSING" or "ISOBJECT" => HostCapabilityIds.BuiltinInspection,
            _ => HostCapabilityIds.BuiltinScalar,
        };

        Available("CBool", ScalarOperation.CBool, StaticType.Boolean);
        Available("CByte", ScalarOperation.CByte);
        Available("CInt", ScalarOperation.CInt);
        Available("CLng", ScalarOperation.CLng);
        Available("CSng", ScalarOperation.CSng);
        Available("CDbl", ScalarOperation.CDbl);
        Available("CCur", ScalarOperation.CCur);
        Available("CDate", ScalarOperation.CDate);
        Available("CStr", ScalarOperation.CStr);
        Available("CVar", ScalarOperation.CVar, StaticType.Unknown);
        Available("CDec", ScalarOperation.CDec);
        Available("Int", ScalarOperation.Int);
        Available("Fix", ScalarOperation.Fix);
        Available("Abs", ScalarOperation.Abs);
        Available("Sgn", ScalarOperation.Sgn);
        Available("Round", ScalarOperation.Round);
        Available("IsNull", ScalarOperation.IsNull, StaticType.Boolean);
        Available("IsEmpty", ScalarOperation.IsEmpty, StaticType.Boolean);
        Available("IsError", ScalarOperation.IsError, StaticType.Boolean);
        Available("Len", ScalarOperation.Len);
        Available("UCase", ScalarOperation.UCase);
        Available("Chr", ScalarOperation.Chr);
        Available("Val", ScalarOperation.Val);
        Available("Left", ScalarOperation.Left);
        Available("Right", ScalarOperation.Right);
        Available("Mid", ScalarOperation.Mid);
        Available("DateSerial", ScalarOperation.DateSerial);

        Expr("InStr", ExprFunction.InStr);
        Expr("StrComp", ExprFunction.StrComp);
        Expr("IIf", ExprFunction.IIf, StaticType.Unknown);
        Expr("Switch", ExprFunction.Switch, StaticType.Unknown);
        Expr("Choose", ExprFunction.Choose, StaticType.Unknown);
        Expr("String", ExprFunction.String);
        Expr("String$", ExprFunction.StringDollar);
        Expr("VarType", ExprFunction.VarType);
        Expr("TypeName", ExprFunction.TypeName);
        Expr("Space", ExprFunction.Space);
        Expr("Space$", ExprFunction.SpaceDollar);
        Expr("Trim", ExprFunction.Trim);
        Expr("Trim$", ExprFunction.TrimDollar);
        Expr("LTrim", ExprFunction.LTrim);
        Expr("LTrim$", ExprFunction.LTrimDollar);
        Expr("RTrim", ExprFunction.RTrim);
        Expr("RTrim$", ExprFunction.RTrimDollar);
        Expr("ChrW", ExprFunction.ChrW);
        Expr("ChrW$", ExprFunction.ChrWDollar);
        Expr("Chr$", ExprFunction.ChrDollar);
        Expr("Asc", ExprFunction.Asc);
        Expr("AscW", ExprFunction.AscW);
        Expr("Sqr", ExprFunction.Sqr);
        Expr("Exp", ExprFunction.Exp);
        Expr("Log", ExprFunction.Log);
        Expr("Sin", ExprFunction.Sin);
        Expr("Cos", ExprFunction.Cos);
        Expr("Tan", ExprFunction.Tan);
        Expr("Atn", ExprFunction.Atn);
        Expr("CVDate", ExprFunction.CVDate);
        Expr("Left$", ExprFunction.LeftDollar);
        Expr("Right$", ExprFunction.RightDollar);
        Expr("Mid$", ExprFunction.MidDollar);
        Expr("UCase$", ExprFunction.UCaseDollar);
        Expr("LCase", ExprFunction.LCase);
        Expr("LCase$", ExprFunction.LCaseDollar);
        Expr("LenB", ExprFunction.LenB);
        Expr("LeftB", ExprFunction.LeftB);
        Expr("RightB", ExprFunction.RightB);
        Expr("MidB", ExprFunction.MidB);
        Expr("InStrB", ExprFunction.InStrB);
        Expr("InStrRev", ExprFunction.InStrRev);
        Expr("Hex", ExprFunction.Hex);
        Expr("Hex$", ExprFunction.HexDollar);
        Expr("Oct", ExprFunction.Oct);
        Expr("Oct$", ExprFunction.OctDollar);
        Expr("IsNumeric", ExprFunction.IsNumeric, StaticType.Boolean);
        Expr("IsDate", ExprFunction.IsDate, StaticType.Boolean);
        Expr("Replace", ExprFunction.Replace);
        Expr("StrReverse", ExprFunction.StrReverse);
        Expr("Format", ExprFunction.Format);
        Expr("Format$", ExprFunction.FormatDollar);
        Expr("FormatNumber", ExprFunction.FormatNumber);
        Expr("FormatCurrency", ExprFunction.FormatCurrency);
        Expr("FormatPercent", ExprFunction.FormatPercent);
        Expr("FormatDateTime", ExprFunction.FormatDateTime);
        Expr("DateAdd", ExprFunction.DateAdd);
        Expr("DateDiff", ExprFunction.DateDiff);
        Expr("DatePart", ExprFunction.DatePart);
        Expr("Weekday", ExprFunction.Weekday);
        Expr("WeekdayName", ExprFunction.WeekdayName);
        Expr("MonthName", ExprFunction.MonthName);
        Expr("Year", ExprFunction.Year);
        Expr("Month", ExprFunction.Month);
        Expr("Day", ExprFunction.Day);
        Expr("Hour", ExprFunction.Hour);
        Expr("Minute", ExprFunction.Minute);
        Expr("Second", ExprFunction.Second);
        Expr("DateValue", ExprFunction.DateValue);
        Expr("TimeValue", ExprFunction.TimeValue);
        Expr("TimeSerial", ExprFunction.TimeSerial);
        // evidence/r-wire/expr-clock-random (calls 4..5, 9..10), r-expr-1/runtime-rnd-now (calls 37..39),
        // r-expr-1b/meta-conversion-field-types (calls 157..162), r-expr-1b/info-result-vartype-text-date (calls 171..182),
        // r-def-cursor-dao/query-field-metadata-expressions (call 5, 7[7].*), r-fix-cursor-dao/field-metadata-rw (call 22),
        // r-ado-1b/fields-meta-expressions (calls 15..19, 32..36),
        // r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (calls 184..231): Date(), Now(), Time()
        // bind in Query, Find, ValidationRule (field & table), and DefaultValue (DateTime/Text/Memo/Long);
        // CalculatedColumn fails 3859.
        Expr("Date", ExprFunction.Date);
        Expr("Now", ExprFunction.Now);
        Expr("Time", ExprFunction.Time);
        // r-q72-polish-ready-gate/timer-find-ado-dao-defaults-accdb, r-wire/expr-clock-random,
        // r-expr-1b/info-result-vartype-text-date: 0-arity Timer() returns Single (VT_R4) seconds since local midnight
        // in Query, Find, DefaultValue, ValidationRule; stays refused (3859) in CalculatedColumn.
        Expr("Timer", ExprFunction.Timer);
        Expr("Rnd", ExprFunction.Rnd);
        Expr("StrConv", ExprFunction.StrConv);
        Expr("AscB", ExprFunction.AscB);
        Expr("Str", ExprFunction.Str);
        Expr("Str$", ExprFunction.StrDollar);
        Expr("PPmt", ExprFunction.PPmt);
        Expr("IPmt", ExprFunction.IPmt);
        Expr("Pmt", ExprFunction.Pmt);
        // r-expr-1/inv-number-conversion-financial (723a60fdb5.a1 calls #165..#201): financial functions return Double (VT_R8).
        Expr("FV", ExprFunction.FV);
        Expr("PV", ExprFunction.PV);
        Expr("NPer", ExprFunction.NPer);
        Expr("Rate", ExprFunction.Rate);
        Expr("DDB", ExprFunction.DDB);
        Expr("SLN", ExprFunction.SLN);
        Expr("SYD", ExprFunction.SYD);
        Expr("Partition", ExprFunction.Partition);
        Expr("RGB", ExprFunction.RGB);
        Expr("QBColor", ExprFunction.QBColor);
        Expr("IMEStatus", ExprFunction.IMEStatus);
        Expr("IsMissing", ExprFunction.IsMissing, StaticType.Boolean);
        Expr("IsObject", ExprFunction.IsObject, StaticType.Boolean);
        // evidence/r-q58-ready-gate/ddl-ado-guid-default-genguid-accdb: GenGUID() is available only in DefaultValue expressions
        // (queries continue to fail 3085 and Find fails 3072 via ExpressionProgram.Builder.Call).
        Expr("GenGUID", ExprFunction.GenGUID, StaticType.Value);

        // Standalone ACE unknown functions (3085 in queries, 3072 in Find):
        // qualified.md "function availability"; r-expr-1b/sandbox-system-and-file-functions,
        // r-expr-1b/sandbox-access-hosted-names, r-expr-1b/sandbox-vba-library;
        // r-def-expr-sql/expr-filehandle-functions-unopened; r-def-cat-txn/fmt-guid-genguid-values;
        // r-expr-1b/str-chr-asc-range (ChrB); r-expr-1b/num-sqr-exp-log-trig (Atan2..Cot).
        // ColumnHistory is handled in Query (3085, evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb call 125)
        // and Find (3072, evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb call 144);
        // other contexts (DefaultValue/ValidationRule) stay NotModelled.Function.
        foreach (string name in new[]
        {
            "Environ", "Environ$", "CurDir", "CurDir$", "Dir", "Dir$",
            "FileLen", "FileDateTime", "GetAttr", "Command", "Command$",
            "Randomize", "FreeFile", "EOF", "LOF", "Loc", "Seek", "FileAttr",
            "Error", "Error$", "Err", "Erl",
        })
        {
            names.Add(name, new Record(
                new Entry(FunctionAvailability.Unknown, null, StaticType.Unknown),
                ExprFunction.None,
                new FunctionMetadata(name, FunctionAvailability.Unknown, FunctionSemanticFamily.AccessHost, HostCapabilityIds.SandboxSystem(name), IsSandboxBlockedInExpressionService: true, RequiresHostContext: true)));
        }
        foreach (string name in new[]
        {
            "Nz", "CVErr", "IsArray", "Eval", "Join", "Split",
            "Filter", "UBound", "CurrentUser", "CurrentDb", "CLngLng", "CLngPtr",
            "Spc", "Tab", "TempVars", "SysCmd", "IsLoaded", "HyperlinkPart",
        })
        {
            names.Add(name, new Record(
                new Entry(FunctionAvailability.Unknown, null, StaticType.Unknown),
                ExprFunction.None,
                new FunctionMetadata(name, FunctionAvailability.Unknown, FunctionSemanticFamily.AccessHost, HostCapabilityIds.AccessHost(name), IsSandboxBlockedInExpressionService: false, RequiresHostContext: true)));
        }
        foreach (string name in new[]
        {
            "Log10", "ChrB", "Atan2", "Pi", "Sinh", "Sec", "Tanh", "Cot",
            // r-cat-1/field-rules #31..35 (Field.DefaultValue put fails 3388 DAO.Field).
            "NoSuchFunction",
        })
        {
            names.Add(name, new Record(
                new Entry(FunctionAvailability.Unknown, null, StaticType.Unknown),
                ExprFunction.None,
                new FunctionMetadata(name, FunctionAvailability.Unknown, FunctionSemanticFamily.Builtin, "builtin.unknown." + name.ToLowerInvariant(), IsSandboxBlockedInExpressionService: false, RequiresHostContext: false)));
        }
        // r-def-expr-sql/expr-domain-aggregate-values adds DStDev, DStDevP, DVar, DVarP alongside the 8 core domain functions.
        foreach (string name in new[] { "DLookup", "DSum", "DCount", "DMax", "DMin", "DFirst", "DLast", "DAvg", "DStDev", "DStDevP", "DVar", "DVarP" })
        {
            names.Add(name, new Record(
                new Entry(FunctionAvailability.Domain, null, StaticType.Unknown),
                ExprFunction.None,
                new FunctionMetadata(name, FunctionAvailability.Domain, FunctionSemanticFamily.Database, HostCapabilityIds.Domain(name), IsSandboxBlockedInExpressionService: false, RequiresHostContext: false)));
        }
        // r-def-expr-sql/expr-filehandle-functions-unopened (#168, #175): Input(...) fails 3072 "Function is not available in expressions" in queries.
        names.Add("Input", new Record(
            new Entry(FunctionAvailability.NotAvailableInQuery, null, StaticType.Unknown),
            ExprFunction.None,
            new FunctionMetadata("Input", FunctionAvailability.NotAvailableInQuery, FunctionSemanticFamily.AccessHost, HostCapabilityIds.SandboxSystem("input"), IsSandboxBlockedInExpressionService: true, RequiresHostContext: true)));
        return names;
    }

    /// <summary>
    /// Non-Jet SQL function names recorded as 3085 ("Undefined function '…' in expression.") in queries by
    /// <c>evidence/r-def-expr-sql/expr-nonjet-function-names</c> and <c>evidence/r-fix-expr-sql/array-functions-split-only</c>
    /// (kept query-only unless also recorded in <see cref="FindRecordedUnknownFunctions"/> so unprobed Find criteria
    /// retain <c>NotModelled.Function</c>).
    /// </summary>
    private static readonly HashSet<string> QueryOnlyUnknownFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "COALESCE", "NULLIF", "IFNULL", "CONVERT",
        "UPPER", "LOWER", "LENGTH", "CHAR_LENGTH", "CHARACTER_LENGTH", "SUBSTRING", "SUBSTR", "CONCAT",
        "GETDATE", "SYSDATE", "TODAY",
        "CEILING", "CEIL", "FLOOR", "POWER", "SQRT", "TRUNC", "TRUNCATE", "RAND", "RANDOM", "NEWID", "UUID",
        "STR_TO_DATE", "DATE_ADD",
        "REPLICATE", "REVERSE", "STUFF", "CHARINDEX", "ASCII", "CHAR", "NCHAR", "UNICODE",
        "SIGN", "LN",
        "USER", "DATABASE", "VERSION", "LAST_INSERT_ID", "DB_NAME", "OBJECT_ID",
        // r-expr-1/bind-names-and-literals (6d103e5942.a1 call 61: SELECT NoSuchFunc(1) FROM One -> 3085);
        // r-def-expr-sql/params-undeclared-host-names (80b9661c4f.a1 calls 333.count, 335: SELECT ID FROM Dm WHERE ID = NoSuch(1) -> 3085).
        "NoSuchFunc", "NoSuch",
        // r-fix-expr-sql/array-functions-split-only (0b22e64004.a1 calls 51, 95, 216, 227, 238):
        // LBound, IRR, NPV, MIRR fail 3085 in standalone queries (and 3072 in FindFirst via FindRecordedUnknownFunctions).
        "LBound", "IRR", "NPV", "MIRR",
    };

    /// <summary>
    /// Subset of standalone-unknown function names additionally recorded as 3072 (<c>"Unknown function name"</c>)
    /// in <c>FindFirst</c> criteria by
    /// <c>evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb</c> (calls 144..149) and
    /// <c>evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb</c> (<c>c68b9d07f5.a1</c> call 360: <c>LBound</c>).
    /// Non-Find non-Query contexts (e.g. <c>DefaultValue</c>/<c>ValidationRule</c>) remain <c>NotModelled.Function</c>.
    /// </summary>
    private static readonly HashSet<string> FindRecordedUnknownFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ColumnHistory", "COALESCE", "SQRT", "IRR", "NPV", "MIRR", "LBound",
    };

    public static bool IsQueryOnlyUnknownFunction(string name) => QueryOnlyUnknownFunctions.Contains(name);

    public static bool IsFindRecordedUnknownFunction(string name) => FindRecordedUnknownFunctions.Contains(name);
}