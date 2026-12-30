namespace CalcDb.Probes.Cards;

/// <summary>
/// W-06 / R-EXPR-1 / R-SQL-1 — Wave W223-Win live ACE 16 probe round 5 (<c>r-q129-expr-funcs</c>)
/// ready-gating <c>v1.4.1</c> <c>M5</c> (<c>TypeNameTag</c>, <c>VarTypeTag</c>, <c>IsDateType</c>,
/// <c>IsNumericType</c>, <c>InStrStartBound</c>, <c>ReplaceCount</c>, <c>DomainFunction</c>,
/// <c>Function</c>, <c>ParameterMarker</c>, and high-value <c>Scalar.*</c> coercions:
/// <c>BooleanComparison</c>, <c>DateAgainstText</c>, <c>DateTruthValue</c>,
/// <c>StoredDecimalArithmetic</c>, <c>NullArgument</c>).
///
/// Builds compact identical ACCDB (<c>dbVersion120 = 128</c>) and Jet 4 MDB (<c>dbVersion40 = 64</c>)
/// fixtures (<c>r-q129-expr-funcs-accdb</c>, <c>r-q129-expr-funcs-mdb</c>) and captures 14 paired
/// ACCDB + MDB live ACE 16 probes:
/// (1) <c>create-expr-funcs-{accdb,mdb}</c>: builds <c>One</c>, <c>TAll</c> (all Jet/ACE column types),
///     <c>TDec</c> (ADO DDL <c>DECIMAL(18,2)</c>/<c>(18,4)</c>/<c>(28,0)</c>), <c>TDom</c>,
///     <c>TDomEmpty</c>, <c>TDomDec</c>, saved query <c>QDom</c>, <c>TVal</c>, and ACCDB-only
///     <c>TAccdb</c> (<c>BIGINT</c>, <c>DATETIME2</c>);
/// (2) <c>info-instr-replace-bounds-{accdb,mdb}</c>: <c>VarType</c>/<c>TypeName</c>/<c>IsDate</c>/
///     <c>IsNumeric</c> over every column type, parameter tag (<c>VT_UI1</c>, <c>VT_BOOL</c>,
///     <c>VT_EMPTY</c>, <c>VT_ARRAY|VT_UI1</c>), computed <c>CByte</c>/<c>CBool</c>, and ACCDB
///     <c>BigInt</c>/<c>DateTime2</c>; plus <c>InStr</c>/<c>InStrRev</c>/<c>InStrB</c> start/compare
///     bounds (<c>0</c>, <c>-1</c>, <c>2^30</c>, <c>2^30+1</c>, <c>int.MaxValue-1</c>,
///     <c>int.MaxValue</c>, <c>&gt;int.MaxValue</c>, <c>Null</c>, <c>1.6</c>, <c>'2'</c>,
///     <c>compare = -1..4, Null</c>) and <c>Replace</c> count/start/compare bounds;
/// (3) <c>domain-functions-core-{accdb,mdb}</c>: <c>DFirst</c>/<c>DLast</c>/<c>DStDev</c>/
///     <c>DStDevP</c>/<c>DVar</c>/<c>DVarP</c> (+ core <c>DLookup</c>/<c>DCount</c>/<c>DSum</c>/
///     <c>DAvg</c>/<c>DMin</c>/<c>DMax</c>) across 0/1/2+/all-Null/mixed rows, every column type,
///     criteria forms, saved query domain, aggregate expressions inside domain functions,
///     <c>FindFirst</c>, and ADO SQL;
/// (4) <c>scalar-bool-date-coercions-{accdb,mdb}</c>: <c>BooleanComparison</c> across every operand
///     origin (Literal, StoredField, Computed, Parameter, Derived, <c>CInt</c>) &amp; operator in
///     <c>SELECT</c>/<c>WHERE</c>, <c>DateAgainstText</c> across Literal/StoredField/FunctionResult/
///     Parameter/Derived, and <c>DateTruthValue</c>/<c>TextTruthValue</c> across <c>WHERE</c>/
///     <c>IIf</c>/<c>Not</c>/<c>And</c>/<c>Or</c>/<c>Xor</c>/<c>Eqv</c>/<c>Imp</c>;
/// (5) <c>scalar-decimal-and-null-args-{accdb,mdb}</c>: <c>StoredDecimalArithmetic</c> across all
///     7 binary operators + unary <c>-</c> against <c>Decimal(18,4)</c>, <c>Byte</c>, <c>Int</c>,
///     <c>Long</c>, <c>Single</c>, <c>Double</c>, <c>Currency</c>, <c>Boolean</c>, <c>Date</c>,
///     numeric <c>Text</c>, <c>Null</c>, parameter, overflow (<c>Decimal(28,0)</c>), ACCDB
///     <c>BigInt</c> (DAO + ADO), plus comprehensive <c>NullArgument</c> matrix across scalar,
///     string, math, date, conversion, byte-string, and <c>Partition</c> functions;
/// (6) <c>func-availability-contexts-{accdb,mdb}</c>: bracketed/qualified spellings, <c>Cos</c>/
///     <c>Tan</c>/2-arg <c>CDec</c>/<c>Input</c>/<c>ColumnHistory</c>/<c>COALESCE</c>/<c>UPPER</c>/
///     <c>DFirst</c>/<c>Nz</c>/<c>GenGUID</c>/unknown functions across <c>SELECT</c>,
///     <c>FindFirst</c>, <c>Field.ValidationRule</c>, <c>Field.DefaultValue</c>, and ACCDB
///     <c>Calculated</c> columns, plus host-clock <c>DefaultValue</c> on <c>Binary</c>/<c>Ole</c>/
///     <c>Guid</c>/<c>DateTime2</c> and paren-less clock defaults, keeping full page bytes before
///     and after every mutating write;
/// (7) <c>param-markers-contexts-{accdb,mdb}</c>: foreign (<c>@p</c>, <c>:p</c>) and positional
///     (<c>?</c>) markers across lexer edge shapes, multi-marker / mixed / <c>UNION</c> / subquery /
///     derived / crosstab / <c>ORDER BY</c> / <c>GROUP BY</c> / <c>TOP</c> / <c>IN</c>, supplying
///     parameter values via DAO <c>QueryDef</c> and <c>ADODB.Command</c>, and parameter markers in
///     <c>FindFirst</c>, <c>ValidationRule</c>, <c>DefaultValue</c>, and ACCDB <c>Calculated</c>
///     columns, keeping full page bytes before and after every mutating write.
/// </summary>
public sealed class RQ129ExprFuncs : ICard
{
    private const string Card = "r-q129-expr-funcs";
    private const string FixturePrefix = "r-q129-expr-funcs";
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";
    private const int FullReadBytes = 1_048_576;
    private static readonly string[] Refs = ["W-06", "R-EXPR-1", "R-SQL-1"];

    public IEnumerable<Probe> Probes()
    {
        foreach (var (format, version) in new[] { ("accdb", Dao.Version120), ("mdb", Dao.Version40) })
        {
            bool isAccdb = format == "accdb";
            yield return CreateFixture(format, version, isAccdb);
            yield return InfoInStrReplaceBounds(format, isAccdb);
            yield return DomainFunctionsCore(format, isAccdb);
            yield return ScalarBoolDateCoercions(format);
            yield return ScalarDecimalAndNullArgs(format, isAccdb);
            yield return FuncAvailabilityContexts(format, isAccdb);
            yield return ParamMarkersContexts(format, isAccdb);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 1. Fixture creation (ACCDB dbVersion120 = 128 and Jet 4 MDB dbVersion40 = 64)

    private static Probe CreateFixture(string format, int version, bool isAccdb) =>
        new(Card, "create-expr-funcs-" + format, Refs,
            $"Compact M5 expression/function/domain/coercion/param fixture in {format.ToUpperInvariant()} (dbVersion={version}): " +
            "One(1), TAll(4 rows across all Jet/ACE column types), TDec(4 rows via ADO DDL: DECIMAL(18,2), (18,4), (28,0)), " +
            "TDom(8 rows across 1-row, mixed+Null, all-Null, non-numeric text groups), TDomEmpty(0), TDomDec(6 rows), " +
            "saved QueryDef QDom, writable TVal(1 row)" +
            (isAccdb ? ", and ACCDB-only TAccdb(3 rows: BIGINT, DATETIME2)." : "."),
            p =>
            {
                string file = $"{FixturePrefix}-{format}.{format}";
                p.Modules("before-create").Create().Modules("after-create").Get("eng", "Version")
                    .CallBind("db", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
                    .Get("db", "Version");

                // One
                Exec(p, "CREATE TABLE One (Id LONG CONSTRAINT PK_One PRIMARY KEY)");
                Exec(p, "INSERT INTO One (Id) VALUES (1)");

                // TAll: every Jet/ACE column type
                Exec(p,
                    "CREATE TABLE TAll (" +
                    "Id LONG CONSTRAINT PK_TAll PRIMARY KEY, " +
                    "CBool YESNO, CByte BYTE, CInt SHORT, CLng LONG, CSng SINGLE, CDbl DOUBLE, CCur CURRENCY, " +
                    "CDt DATETIME, CTxt TEXT(32), CTxtNum TEXT(32), CTxtDate TEXT(32), CTxtEmpty TEXT(32), " +
                    "CMemo MEMO, CBin BINARY(4), CLongBin LONGBINARY, CGuid GUID)");

                string[] allCols =
                [
                    "Id", "CBool", "CByte", "CInt", "CLng", "CSng", "CDbl", "CCur",
                    "CDt", "CTxt", "CTxtNum", "CTxtDate", "CTxtEmpty", "CMemo", "CBin", "CLongBin", "CGuid"
                ];
                Arg[][] allRows =
                [
                    [
                        A.I4(1), A.Bool(true), A.UI1(7), A.I2(-12), A.I4(1000), A.R4(1.5f), A.R8(2.5), A.Cy(12.34m),
                        A.Date(new DateTime(2026, 5, 1)), A.Str("hello"), A.Str("123.45"), A.Str("2026-05-01"), A.Str(""),
                        A.Str("memo-1"), A.Bytes(0x01, 0x02, 0x03, 0x04), A.Bytes(0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F),
                        A.Str("{11111111-1111-1111-1111-111111111111}")
                    ],
                    [
                        A.I4(2), A.Bool(false), A.UI1(0), A.I2(0), A.I4(0), A.R4(0.0f), A.R8(0.0), A.Cy(0.0m),
                        A.Date(0.0), A.Str("0"), A.Str("0"), A.Str("05/01/2026"), A.Str(" "),
                        A.Str("memo-2"), A.Bytes(0x00, 0x00, 0x00, 0x00), A.Bytes(0x01, 0x02),
                        A.Str("{22222222-2222-2222-2222-222222222222}")
                    ],
                    [
                        A.I4(3), A.Bool(true), A.UI1(255), A.I2(32767), A.I4(2000), A.R4(-3.25f), A.R8(-4.5), A.Cy(-5.25m),
                        A.Date(new DateTime(2026, 5, 2, 12, 30, 0)), A.Str("0.0"), A.Str("-5.5"), A.Str("not-a-date"), A.Str("00"),
                        A.Str("memo-3"), A.Bytes(0xFF, 0xFF, 0xFF, 0xFF), A.Bytes(0xFF),
                        A.Str("{33333333-3333-3333-3333-333333333333}")
                    ],
                    [
                        A.I4(4), A.Bool(false), A.Null, A.Null, A.Null, A.Null, A.Null, A.Null,
                        A.Null, A.Null, A.Null, A.Null, A.Null,
                        A.Null, A.Null, A.Null, A.Null
                    ],
                ];
                InsertRows(p, "TAll", allCols, allRows);

                // TDom + TDomEmpty
                const string domSchema =
                    "Id LONG CONSTRAINT PK_{0} PRIMARY KEY, Grp LONG, " +
                    "CLng LONG, CDbl DOUBLE, CCur CURRENCY, CBool YESNO, CDt DATETIME, " +
                    "CTxt TEXT(32), CTxtNum TEXT(32), CMemo MEMO, CBin BINARY(4), CGuid GUID";
                Exec(p, "CREATE TABLE TDom (" + string.Format(domSchema, "TDom") + ")");
                Exec(p, "CREATE TABLE TDomEmpty (" + string.Format(domSchema, "TDomEmpty") + ")");

                string[] domCols = ["Id", "Grp", "CLng", "CDbl", "CCur", "CBool", "CDt", "CTxt", "CTxtNum", "CMemo", "CBin", "CGuid"];
                Arg[][] domRows =
                [
                    // Grp 1: single row (discriminates sample DStDev/DVar vs population DStDevP/DVarP)
                    [
                        A.I4(1), A.I4(1), A.I4(10), A.R8(10.5), A.Cy(10.25m), A.Bool(true),
                        A.Date(new DateTime(2026, 5, 1)), A.Str("alpha"), A.Str("10.5"), A.Str("memo-g1"),
                        A.Bytes(0x01, 0x02, 0x03, 0x04), A.Str("{11111111-1111-1111-1111-111111111111}")
                    ],
                    // Grp 2: 3 rows (2 numeric + 1 Null)
                    [
                        A.I4(2), A.I4(2), A.I4(10), A.R8(1.5), A.Cy(10.00m), A.Bool(true),
                        A.Date(new DateTime(2026, 5, 1)), A.Str("b1"), A.Str("10"), A.Str("memo-g2a"),
                        A.Bytes(0x02, 0x03, 0x04, 0x05), A.Str("{22222222-2222-2222-2222-222222222222}")
                    ],
                    [
                        A.I4(3), A.I4(2), A.I4(20), A.R8(4.5), A.Cy(20.00m), A.Bool(false),
                        A.Date(new DateTime(2026, 5, 3)), A.Str("b2"), A.Str("20"), A.Str("memo-g2b"),
                        A.Bytes(0x03, 0x04, 0x05, 0x06), A.Str("{33333333-3333-3333-3333-333333333333}")
                    ],
                    [
                        A.I4(4), A.I4(2), A.Null, A.Null, A.Null, A.Bool(false),
                        A.Null, A.Null, A.Null, A.Null,
                        A.Null, A.Null
                    ],
                    // Grp 3: 2 all-Null rows
                    [
                        A.I4(5), A.I4(3), A.Null, A.Null, A.Null, A.Bool(false),
                        A.Null, A.Null, A.Null, A.Null,
                        A.Null, A.Null
                    ],
                    [
                        A.I4(6), A.I4(3), A.Null, A.Null, A.Null, A.Bool(false),
                        A.Null, A.Null, A.Null, A.Null,
                        A.Null, A.Null
                    ],
                    // Grp 4: 2 rows with non-numeric text and signed numbers
                    [
                        A.I4(7), A.I4(4), A.I4(-5), A.R8(-2.0), A.Cy(-5.00m), A.Bool(true),
                        A.Date(new DateTime(2026, 5, 10)), A.Str("notnum1"), A.Str("notnum1"), A.Str("memo-g4a"),
                        A.Bytes(0x07, 0x07, 0x07, 0x07), A.Str("{44444444-4444-4444-4444-444444444444}")
                    ],
                    [
                        A.I4(8), A.I4(4), A.I4(15), A.R8(6.0), A.Cy(15.00m), A.Bool(false),
                        A.Date(new DateTime(2026, 5, 20)), A.Str("notnum2"), A.Str("notnum2"), A.Str("memo-g4b"),
                        A.Bytes(0x08, 0x08, 0x08, 0x08), A.Str("{55555555-5555-5555-5555-555555555555}")
                    ],
                ];
                InsertRows(p, "TDom", domCols, domRows);

                // Saved query QDom
                p.CallBind("qdom", "db", "CreateQueryDef", A.Str("QDom"),
                    A.Str("SELECT Id, Grp, CLng, CDbl, CCur, CTxt FROM TDom WHERE Grp = 2"))
                    .Release("qdom");

                // Writable TVal for ValidationRule / DefaultValue / Calculated column probes
                Exec(p,
                    "CREATE TABLE TVal (" +
                    "Id LONG CONSTRAINT PK_TVal PRIMARY KEY, " +
                    "N LONG, S TEXT(32), D DATETIME, B BINARY(4), O LONGBINARY, G GUID)");
                InsertRows(p, "TVal", ["Id", "N", "S", "D", "B", "O", "G"],
                [
                    [
                        A.I4(1), A.I4(5), A.Str("ok"), A.Date(new DateTime(2026, 5, 1)),
                        A.Bytes(0x01, 0x02, 0x03, 0x04), A.Bytes(0x0A, 0x0B),
                        A.Str("{11111111-1111-1111-1111-111111111111}")
                    ]
                ]);

                if (isAccdb)
                {
                    Exec(p, "CREATE TABLE TAccdb (Id LONG CONSTRAINT PK_TAccdb PRIMARY KEY, CBig BIGINT, CDt2 DATETIME2)");
                    Exec(p, "INSERT INTO TAccdb (Id, CBig, CDt2) VALUES (1, 10000000000, #2026-05-01 12:30:45#)");
                    Exec(p, "INSERT INTO TAccdb (Id, CBig, CDt2) VALUES (2, -5, #1899-12-30#)");
                    Exec(p, "INSERT INTO TAccdb (Id, CBig, CDt2) VALUES (3, Null, Null)");
                }

                p.Errors().Call("db", "Close").Release("db");

                // ADO DDL for explicit-precision DECIMAL tables TDec & TDomDec (identical in ACCDB & Jet 4 MDB)
                p.Create("ADODB.Connection", "cn")
                    .Put("cn", "Provider", A.Str(AceProvider))
                    .GetBind("cnp", "cn", "Properties").Item("cds", "cnp", A.Str("Data Source"))
                    .Put("cds", "Value", A.Out(file)).Release("cds").Release("cnp")
                    .Call("cn", "Open");
                p.Call("cn", "Execute", A.Str(
                    "CREATE TABLE TDec (Id INTEGER CONSTRAINT PK_TDec PRIMARY KEY, " +
                    "D2 DECIMAL(18,2), D4 DECIMAL(18,4), D28 DECIMAL(28,0))"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDec (Id, D2, D4, D28) VALUES (1, 12.34, 1.2345, 9999999999999999999999999999)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDec (Id, D2, D4, D28) VALUES (2, -5.50, 2.0000, 1000000000000000000000000000)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDec (Id, D2, D4, D28) VALUES (3, 0.00, 0.0000, 0)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDec (Id, D2, D4, D28) VALUES (4, Null, Null, Null)"));

                p.Call("cn", "Execute", A.Str(
                    "CREATE TABLE TDomDec (Id INTEGER CONSTRAINT PK_TDomDec PRIMARY KEY, Grp INTEGER, D2 DECIMAL(18,2))"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDomDec (Id, Grp, D2) VALUES (1, 1, 10.25)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDomDec (Id, Grp, D2) VALUES (2, 2, 10.00)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDomDec (Id, Grp, D2) VALUES (3, 2, 20.00)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDomDec (Id, Grp, D2) VALUES (4, 2, Null)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDomDec (Id, Grp, D2) VALUES (5, 3, Null)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDomDec (Id, Grp, D2) VALUES (6, 3, Null)"));

                p.Call("cn", "Close").Release("cn").Release("eng");
                p.Modules("after-close").Files("after-close", keep: true);
            })
        { CreatesFixture = true };

    // -----------------------------------------------------------------------------------------------
    // 2. VarType / TypeName / IsDate / IsNumeric + InStr / InStrRev / InStrB / Replace edge bounds

    private static Probe InfoInStrReplaceBounds(string format, bool isAccdb) =>
        new(Card, "info-instr-replace-bounds-" + format, Refs,
            "VarType/TypeName/IsDate/IsNumeric across every Access column type, parameter VARIANT tag (VT_UI1, VT_BOOL, " +
            "VT_EMPTY, VT_ARRAY|VT_UI1), computed CByte/CBool, and ACCDB BigInt/DateTime2; plus InStr/InStrRev/InStrB " +
            "start/compare bounds and Replace count/start/compare bounds.",
            p =>
            {
                p.EngineLite().OpenDb();

                // 2A. VarType / TypeName / IsDate / IsNumeric across TAll rows (Id IN (1, 4): non-Null & Null)
                string[] tallCols =
                [
                    "CBool", "CByte", "CInt", "CLng", "CSng", "CDbl", "CCur",
                    "CDt", "CTxt", "CTxtNum", "CTxtDate", "CTxtEmpty", "CMemo", "CBin", "CLongBin", "CGuid"
                ];
                foreach (string col in tallCols)
                {
                    Query(p, "vt_" + col,
                        $"SELECT Id, VarType({col}) AS VT, TypeName({col}) AS TN, IsDate({col}) AS IsDt, IsNumeric({col}) AS INum FROM TAll WHERE Id IN (1, 4) ORDER BY Id",
                        Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                }

                // Individual checks on CBin, CLongBin, CGuid in case multi-column SELECT fails on one function
                foreach (string col in new[] { "CBin", "CLongBin", "CGuid" })
                {
                    foreach (string fn in new[] { "VarType", "TypeName", "IsDate", "IsNumeric" })
                    {
                        Query(p, $"s_{fn}_{col}",
                            $"SELECT Id, {fn}({col}) AS V FROM TAll WHERE Id IN (1, 4) ORDER BY Id",
                            Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                    }
                }

                // TDec (Decimal 18,2 and 28,0)
                foreach (string col in new[] { "D2", "D28" })
                {
                    Query(p, "vt_" + col,
                        $"SELECT Id, VarType({col}) AS VT, TypeName({col}) AS TN, IsDate({col}) AS IsDt, IsNumeric({col}) AS INum FROM TDec WHERE Id IN (1, 4) ORDER BY Id",
                        Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                }

                // ACCDB-only: BigInt & DateTime2 (read row 0 via Field.Value for non-Null Id=1 and Null Id=3 so exact error codes show)
                if (isAccdb)
                {
                    foreach (string fn in new[] { "VarType", "TypeName", "IsDate", "IsNumeric" })
                    {
                        Query(p, $"ac_{fn}_CBig",
                            $"SELECT Id, {fn}(CBig) AS V FROM TAccdb ORDER BY Id",
                            Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                        Query(p, $"ac_{fn}_CDt2_nn",
                            $"SELECT Id, {fn}(CDt2) AS V FROM TAccdb WHERE Id = 1",
                            Dao.OpenSnapshot, readMeta: true, checkErrors: true, readRow0: true);
                        Query(p, $"ac_{fn}_CDt2_n",
                            $"SELECT Id, {fn}(CDt2) AS V FROM TAccdb WHERE Id = 3",
                            Dao.OpenSnapshot, readMeta: true, checkErrors: true, readRow0: true);
                    }
                }

                // Literals, computed expressions, Empty via QueryDef parameter & IIf
                foreach (var (tag, expr) in new[]
                {
                    ("lit_null", "Null"),
                    ("lit_true", "True"),
                    ("lit_false", "False"),
                    ("fn_cbyte", "CByte(7)"),
                    ("fn_cbool", "CBool(1)"),
                    ("fn_cmp", "(1 = 1)"),
                    ("lit_hex", "0x0102"),
                    ("txt_num", "'123.45'"),
                    ("txt_date", "'2026-05-01'"),
                    ("txt_empty", "''"),
                    ("iif_null", "IIf(False, 1, Null)"),
                })
                {
                    Query(p, "ex_" + tag,
                        $"SELECT VarType({expr}) AS VT, TypeName({expr}) AS TN, IsDate({expr}) AS IsDt, IsNumeric({expr}) AS INum FROM One",
                        Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                }

                // Parameter VARIANT tags via temp QueryDef: Byte (VT_UI1), Bit (VT_BOOL), Variant/Empty, Binary, LongBinary
                foreach (var (tag, sql, val) in new[]
                {
                    ("p_byte", "PARAMETERS p BYTE; SELECT VarType(p) AS VT, TypeName(p) AS TN, IsDate(p) AS IsDt, IsNumeric(p) AS INum FROM One", A.UI1(7)),
                    ("p_bit", "PARAMETERS p BIT; SELECT VarType(p) AS VT, TypeName(p) AS TN, IsDate(p) AS IsDt, IsNumeric(p) AS INum FROM One", A.Bool(true)),
                    ("p_empty", "PARAMETERS p VALUE; SELECT VarType(p) AS VT, TypeName(p) AS TN, IsDate(p) AS IsDt, IsNumeric(p) AS INum FROM One", A.Empty),
                    ("p_var_byte", "PARAMETERS p VALUE; SELECT VarType(p) AS VT, TypeName(p) AS TN, IsDate(p) AS IsDt, IsNumeric(p) AS INum FROM One", A.UI1(7)),
                    ("p_bin_vt", "PARAMETERS p BINARY; SELECT VarType(p) AS VT FROM One", A.Bytes(0x01, 0x02, 0x03, 0x04)),
                    ("p_bin_tn", "PARAMETERS p BINARY; SELECT TypeName(p) AS TN FROM One", A.Bytes(0x01, 0x02, 0x03, 0x04)),
                    ("p_bin_id", "PARAMETERS p BINARY; SELECT IsDate(p) AS IsDt FROM One", A.Bytes(0x01, 0x02, 0x03, 0x04)),
                    ("p_bin_in", "PARAMETERS p BINARY; SELECT IsNumeric(p) AS INum FROM One", A.Bytes(0x01, 0x02, 0x03, 0x04)),
                    ("p_lbin_vt", "PARAMETERS p LONGBINARY; SELECT VarType(p) AS VT FROM One", A.Bytes(0x0A, 0x0B)),
                    ("p_lbin_tn", "PARAMETERS p LONGBINARY; SELECT TypeName(p) AS TN FROM One", A.Bytes(0x0A, 0x0B)),
                    ("p_lbin_id", "PARAMETERS p LONGBINARY; SELECT IsDate(p) AS IsDt FROM One", A.Bytes(0x0A, 0x0B)),
                    ("p_lbin_in", "PARAMETERS p LONGBINARY; SELECT IsNumeric(p) AS INum FROM One", A.Bytes(0x0A, 0x0B)),
                })
                {
                    QueryParam(p, tag, sql, [("p", val)], readMeta: true);
                }

                // 2B. InStr start & compare bounds (including exact open range 2^30+1..int.MaxValue-1)
                foreach (var (tag, expr) in new[]
                {
                    ("is_2arg", "InStr('abc', 'b')"),
                    ("is_st0", "InStr(0, 'abc', 'b')"),
                    ("is_stm1", "InStr(-1, 'abc', 'b')"),
                    ("is_st1", "InStr(1, 'abc', 'b')"),
                    ("is_st4", "InStr(4, 'abc', 'b')"),
                    ("is_st2p30", "InStr(1073741824, 'abc', 'b')"),
                    ("is_st2p30p1", "InStr(1073741825, 'abc', 'b')"),
                    ("is_st2p30p1_e", "InStr(1073741825, 'abc', '')"),
                    ("is_stimaxm1", "InStr(2147483646, 'abc', 'b')"),
                    ("is_stimax", "InStr(2147483647, 'abc', 'b')"),
                    ("is_stover", "InStr(2147483648, 'abc', 'b')"),
                    ("is_stnull", "InStr(Null, 'abc', 'b')"),
                    ("is_st16", "InStr(1.6, 'abc', 'b')"),
                    ("is_ststr", "InStr('2', 'abc', 'b')"),
                    ("is_cmp0", "InStr(1, 'ABC', 'b', 0)"),
                    ("is_cmp1", "InStr(1, 'ABC', 'b', 1)"),
                    ("is_cmp2", "InStr(1, 'ABC', 'b', 2)"),
                    ("is_cmp3", "InStr(1, 'ABC', 'b', 3)"),
                    ("is_cmp4", "InStr(1, 'ABC', 'b', 4)"),
                    ("is_cmpm1", "InStr(1, 'ABC', 'b', -1)"),
                    ("is_cmpnull", "InStr(1, 'ABC', 'b', Null)"),
                    ("is_n1_cmpn", "InStr(1, Null, 'a', Null)"),
                    ("is_n2_cmpn", "InStr(1, 'a', Null, Null)"),
                    ("is_n0_n1", "InStr(Null, Null, 'a')"),
                    ("is_sharp_c3", "InStr(1, 'aß', 'ss', 3)"),
                })
                {
                    Query(p, tag, $"SELECT {expr} AS V FROM One", Dao.OpenSnapshot, readMeta: true, checkErrors: true, readRow0: tag == "bl_lt_txt");
                }

                // 2C. InStrRev & InStrB start/compare bounds
                foreach (var (tag, expr) in new[]
                {
                    ("ir_def", "InStrRev('abca', 'a')"),
                    ("ir_st0", "InStrRev('abc', 'b', 0)"),
                    ("ir_stm1", "InStrRev('abc', 'b', -1)"),
                    ("ir_stm2", "InStrRev('abc', 'b', -2)"),
                    ("ir_st10", "InStrRev('abc', 'b', 10)"),
                    ("ir_st2p30", "InStrRev('abc', 'b', 1073741824)"),
                    ("ir_st2p30p1", "InStrRev('abc', 'b', 1073741825)"),
                    ("ir_stimaxm1", "InStrRev('abc', 'b', 2147483646)"),
                    ("ir_stimax", "InStrRev('abc', 'b', 2147483647)"),
                    ("ir_stover", "InStrRev('abc', 'b', 2147483648)"),
                    ("ir_cmp0", "InStrRev('ABC', 'b', -1, 0)"),
                    ("ir_cmp1", "InStrRev('ABC', 'b', -1, 1)"),
                    ("ir_cmp2", "InStrRev('ABC', 'b', -1, 2)"),
                    ("ir_cmp3", "InStrRev('ABC', 'b', -1, 3)"),
                    ("ir_cmp4", "InStrRev('ABC', 'b', -1, 4)"),
                    ("ir_cmpm1", "InStrRev('ABC', 'b', -1, -1)"),
                    ("ir_cmpnull", "InStrRev('ABC', 'b', -1, Null)"),
                    ("ib_cmp2", "InStrB(1, 'ABC', 'b', 2)"),
                    ("ib_cmp3", "InStrB(1, 'ABC', 'b', 3)"),
                    ("ib_cmpm1", "InStrB(1, 'ABC', 'b', -1)"),
                    ("ib_n0_n1", "InStrB(Null, Null, 'a')"),
                    ("ib_n1_cmpn", "InStrB(1, Null, 'a', Null)"),
                })
                {
                    Query(p, tag, $"SELECT {expr} AS V FROM One", Dao.OpenSnapshot, readMeta: true, checkErrors: true, readRow0: tag == "bl_lt_txt");
                }

                // 2D. Replace count / start / compare bounds
                foreach (var (tag, expr) in new[]
                {
                    ("rp_cm1", "Replace('aaa', 'a', 'b', 1, -1)"),
                    ("rp_c0", "Replace('aaa', 'a', 'b', 1, 0)"),
                    ("rp_c1", "Replace('aaa', 'a', 'b', 1, 1)"),
                    ("rp_cm2", "Replace('aaa', 'a', 'b', 1, -2)"),
                    ("rp_cm100", "Replace('aaa', 'a', 'b', 1, -100)"),
                    ("rp_cnull", "Replace('aaa', 'a', 'b', 1, Null)"),
                    ("rp_st0", "Replace('aaa', 'a', 'b', 0)"),
                    ("rp_stm1", "Replace('aaa', 'a', 'b', -1)"),
                    ("rp_st2", "Replace('aaa', 'a', 'b', 2)"),
                    ("rp_st10", "Replace('aaa', 'a', 'b', 10)"),
                    ("rp_stnull", "Replace('aaa', 'a', 'b', Null)"),
                    ("rp_st16", "Replace('aaa', 'a', 'b', 1.6)"),
                    ("rp_ststr", "Replace('aaa', 'a', 'b', '2')"),
                    ("rp_cmp0", "Replace('AaA', 'a', 'b', 1, -1, 0)"),
                    ("rp_cmp1", "Replace('AaA', 'a', 'b', 1, -1, 1)"),
                    ("rp_cmp2", "Replace('AaA', 'a', 'b', 1, -1, 2)"),
                    ("rp_cmp3", "Replace('AaA', 'a', 'b', 1, -1, 3)"),
                    ("rp_cmp4", "Replace('AaA', 'a', 'b', 1, -1, 4)"),
                    ("rp_cmpm1", "Replace('AaA', 'a', 'b', 1, -1, -1)"),
                    ("rp_cmpnull", "Replace('AaA', 'a', 'b', 1, -1, Null)"),
                    ("rp_st_cnt_n", "Replace('aaa', 'a', 'b', Null, Null)"),
                    ("rp_expr_n", "Replace(Null, 'a', 'b', Null, Null)"),
                })
                {
                    Query(p, tag, $"SELECT {expr} AS V FROM One", Dao.OpenSnapshot, readMeta: true, checkErrors: true, readRow0: tag == "bl_lt_txt");
                }

                p.FinishLite("db").Release("db").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 3. DomainEvaluator: DFirst / DLast / DStDev / DStDevP / DVar / DVarP (+ core D*) across DAO & ADO

    private static Probe DomainFunctionsCore(string format, bool isAccdb) =>
        new(Card, "domain-functions-core-" + format, Refs,
            "DFirst/DLast/DStDev/DStDevP/DVar/DVarP (+ DLookup/DCount/DSum/DAvg/DMin/DMax) across 0-row, 1-row, " +
            "2+-row mixed Null, and all-Null groups; every Access column type (Long, Double, Currency, Decimal(18,2), " +
            "Date, Boolean, Text, numeric Text, GUID, Binary, Memo, ACCDB BigInt/DateTime2); criteria/Null/saved-query/" +
            "aggregate-expr forms; FindFirst; and ADO SQL.",
            p =>
            {
                p.EngineLite().OpenDb();

                string[] targetDoms = ["DFirst", "DLast", "DStDev", "DStDevP", "DVar", "DVarP"];

                // 3A. Cardinality matrix on CLng: empty table, unmatched criteria, 1 row, 2+ mixed Null, all-Null
                foreach (var (gtag, domain, crit) in new[]
                {
                    ("empty_tbl", "TDomEmpty", (string?)null),
                    ("unmatched", "TDom", "Grp = 99"),
                    ("one_row", "TDom", "Grp = 1"),
                    ("mixed2p", "TDom", "Grp = 2"),
                    ("all_null", "TDom", "Grp = 3"),
                })
                {
                    string critArg = crit is null ? "" : $", '{crit}'";
                    string cols = string.Join(", ", targetDoms.Select(fn => $"{fn}('CLng', '{domain}'{critArg}) AS {fn}_V, VarType({fn}('CLng', '{domain}'{critArg})) AS {fn}_VT"));
                    Query(p, "card_" + gtag, $"SELECT {cols} FROM One", Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                }

                // 3B. Column type matrix for DFirst/DLast/DStDev/DStDevP/DVar/DVarP (individual queries so failures don't mask siblings)
                foreach (var (col, crit) in new[]
                {
                    ("CDbl", "Grp = 2"),
                    ("CCur", "Grp = 2"),
                    ("CBool", "Grp = 2"),
                    ("CDt", "Grp = 2"),
                    ("CTxtNum", "Grp = 2"),
                    ("CTxt", "Grp = 4"),
                    ("CMemo", "Grp = 2"),
                    ("CBin", "Grp = 2"),
                    ("CGuid", "Grp = 2"),
                })
                {
                    foreach (string fn in targetDoms)
                    {
                        Query(p, $"ty_{fn}_{col}",
                            $"SELECT {fn}('{col}', 'TDom', '{crit}') AS V, VarType({fn}('{col}', 'TDom', '{crit}')) AS VT FROM One",
                            Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                    }
                }

                // Decimal(18,2) on TDomDec across 1-row, 2+ mixed, all-Null
                foreach (int grp in new[] { 1, 2, 3 })
                {
                    foreach (string fn in targetDoms)
                    {
                        Query(p, $"dec_{fn}_g{grp}",
                            $"SELECT {fn}('D2', 'TDomDec', 'Grp = {grp}') AS V, VarType({fn}('D2', 'TDomDec', 'Grp = {grp}')) AS VT FROM One",
                            Dao.OpenSnapshot, readMeta: true, checkDecProps: true, checkErrors: true);
                    }
                }

                // ACCDB BigInt & DateTime2
                if (isAccdb)
                {
                    foreach (string col in new[] { "CBig", "CDt2" })
                    {
                        foreach (string fn in targetDoms)
                        {
                            Query(p, $"ac_{fn}_{col}",
                                $"SELECT {fn}('{col}', 'TAccdb') AS V FROM One",
                                Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                        }
                    }
                }

                // 3C. Criteria, Null args, saved query, missing domain, invalid criteria, aggregate-in-domain
                foreach (var (tag, expr) in new[]
                {
                    ("crit_omitted", "DFirst('CLng', 'TDom')"),
                    ("crit_null", "DFirst('CLng', 'TDom', Null)"),
                    ("crit_empty", "DFirst('CLng', 'TDom', '')"),
                    ("crit_bad", "DFirst('CLng', 'TDom', 'Grp = #')"),
                    ("crit_qdom_df", "DFirst('CLng', 'QDom')"),
                    ("crit_qdom_dl", "DLast('CLng', 'QDom')"),
                    ("crit_qdom_sd", "DStDev('CLng', 'QDom')"),
                    ("crit_qdom_vp", "DVarP('CLng', 'QDom')"),
                    ("missing_dom", "DFirst('CLng', 'NoSuchTbl')"),
                    ("null_expr", "DFirst(Null, 'TDom')"),
                    ("null_dom", "DFirst('CLng', Null)"),
                    ("empty_expr", "DFirst('', 'TDom')"),
                    ("empty_dom", "DFirst('CLng', '')"),
                    ("dl_null_expr", "DLast(Null, 'TDom')"),
                    ("sd_null_expr", "DStDev(Null, 'TDom')"),
                    ("sd_null_dom", "DStDev('CLng', Null)"),
                    ("sd_crit_null", "DStDev('CLng', 'TDom', Null)"),
                    ("sd_crit_empty", "DStDev('CLng', 'TDom', '')"),
                    // Core D* baseline comparison on Grp=2 and empty
                    ("core_g2", "DLookup('CLng','TDom','Grp=2')"),
                    ("core_dc", "DCount('CLng','TDom','Grp=2')"),
                    ("core_ds", "DSum('CLng','TDom','Grp=2')"),
                    ("core_da", "DAvg('CLng','TDom','Grp=2')"),
                    ("core_dmin", "DMin('CLng','TDom','Grp=2')"),
                    ("core_dmax", "DMax('CLng','TDom','Grp=2')"),
                    // Aggregate expression inside domain functions (DomainEvaluator.cs:890)
                    ("agg_dlookup", "DLookup('Sum(CLng)', 'TDom', 'Grp=2')"),
                    ("agg_dfirst", "DFirst('Sum(CLng)', 'TDom', 'Grp=2')"),
                    ("agg_dlast", "DLast('Sum(CLng)', 'TDom', 'Grp=2')"),
                    ("agg_dsum", "DSum('Max(CLng)', 'TDom', 'Grp=2')"),
                    ("agg_dcount", "DCount('Sum(CLng)', 'TDom', 'Grp=2')"),
                    ("agg_dstdev", "DStDev('Sum(CLng)', 'TDom', 'Grp=2')"),
                })
                {
                    Query(p, tag, $"SELECT {expr} AS V FROM One", Dao.OpenSnapshot, readMeta: true, checkErrors: true, readRow0: tag == "bl_lt_txt");
                }

                // 3D. Domain functions in Recordset.FindFirst (non-SQL context)
                p.OpenRs("rfind", "db", "TDom", Dao.OpenDynaset);
                foreach (string crit in new[] { "CLng = DFirst('CLng', 'TDom')", "CLng = DStDev('CLng', 'TDom')" })
                {
                    p.Call("rfind", "FindFirst", A.Str(crit)).Errors().Get("rfind", "NoMatch");
                }
                p.Call("rfind", "Close").Release("rfind");

                p.Call("db", "Close").Release("db").Release("eng");

                // 3E. ADO SQL domain functions (exact ADODB Field.Type, DefinedSize, Precision, NumericScale, Value)
                OpenAdoConnection(p, "cn");
                foreach (var (tag, sql) in new[]
                {
                    ("ado_g1", "SELECT DFirst('CLng','TDom','Grp=1') AS DF, DLast('CLng','TDom','Grp=1') AS DL, DStDev('CLng','TDom','Grp=1') AS SD, DStDevP('CLng','TDom','Grp=1') AS SDP, DVar('CLng','TDom','Grp=1') AS DV, DVarP('CLng','TDom','Grp=1') AS DVP FROM One"),
                    ("ado_g2", "SELECT DFirst('CLng','TDom','Grp=2') AS DF, DLast('CLng','TDom','Grp=2') AS DL, DStDev('CLng','TDom','Grp=2') AS SD, DStDevP('CLng','TDom','Grp=2') AS SDP, DVar('CLng','TDom','Grp=2') AS DV, DVarP('CLng','TDom','Grp=2') AS DVP FROM One"),
                    ("ado_dec", "SELECT DFirst('D2','TDomDec','Grp=2') AS DF, DLast('D2','TDomDec','Grp=2') AS DL, DStDev('D2','TDomDec','Grp=2') AS SD, DStDevP('D2','TDomDec','Grp=2') AS SDP, DVar('D2','TDomDec','Grp=2') AS DV, DVarP('D2','TDomDec','Grp=2') AS DVP FROM One"),
                    ("ado_memo", "SELECT DFirst('CMemo','TDom','Grp=2') AS DF, DLast('CMemo','TDom','Grp=2') AS DL FROM One"),
                    ("ado_guid", "SELECT DFirst('CGuid','TDom','Grp=2') AS DF, DLast('CGuid','TDom','Grp=2') AS DL FROM One"),
                })
                {
                    AdoQuery(p, tag, sql);
                }
                p.Call("cn", "Close").Release("cn").Files("after-close");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 4. Scalar.* coercions: BooleanComparison, DateAgainstText, DateTruthValue (+ TextTruthValue)

    private static Probe ScalarBoolDateCoercions(string format) =>
        new(Card, "scalar-bool-date-coercions-" + format, Refs,
            "ScalarKernel BooleanComparison across Literal/StoredField/Computed/Parameter/Derived/CInt origins and " +
            "all 6 operators in SELECT & WHERE; DateAgainstText across Literal/StoredField/FunctionResult/Parameter/" +
            "Derived; DateTruthValue & TextTruthValue across WHERE/IIf/Not/And/Or/Xor/Eqv/Imp.",
            p =>
            {
                p.EngineLite().OpenDb();

                // 4A. BooleanComparison — literals & zero-like text spellings
                foreach (var (tag, expr) in new[]
                {
                    ("bl_eq_m1", "True = -1"),
                    ("bl_eq_1", "True = 1"),
                    ("bl_eq_0", "False = 0"),
                    ("bl_lt", "True < False"),
                    ("bl_gt", "True > False"),
                    ("bl_eq_tstr", "True = 'True'"),
                    ("bl_eq_m1str", "True = '-1'"),
                    ("bl_eq_1str", "True = '1'"),
                    ("bl_eq_0str", "True = '0'"),
                    ("bl_eq_00", "True = '00'"),
                    ("bl_eq_0d0", "True = '0.0'"),
                    ("bl_eq_sp0", "True = ' 0 '"),
                    ("bl_eq_m0", "True = '-0'"),
                    ("bl_eq_emp", "True = ''"),
                    ("bl_eq_dt", "True = #2026-05-01#"),
                    ("bl_eq_dt0", "True = #1899-12-30#"),
                    ("bf_eq_dt0", "False = #1899-12-30#"),
                    ("bl_lt_txt", "True < '0'"),
                    ("bf_lt_txt", "False < '0'"),
                    ("bf_le_txt", "False <= '0'"),
                    ("bf_gt_txt", "False > '-1'"),
                    // Computed Boolean vs Date/Text/Number (ScalarKernel.cs:559)
                    ("bc_eq_dt", "(1=1) = #2026-05-01#"),
                    ("bc_ne_dt", "(1=1) <> #2026-05-01#"),
                    ("bc_lt_dt", "(1=1) < #2026-05-01#"),
                    ("bc_gt_dt0", "(1=1) > #1899-12-30#"),
                    ("bc_cbool_dt", "CBool(1) = #2026-05-01#"),
                    ("bc_cbool_lt_dt", "CBool(0) < #2026-05-01#"),
                    ("bc_eq_txt", "(1=1) = '-1'"),
                    ("bc_lt_txt", "(1=1) < '0'"),
                    // CInt vs Text (ScalarKernel.cs:412)
                    ("ci_m1_ne", "CInt(-1) <> '-1'"),
                    ("ci_m1_lt", "CInt(-1) < '0'"),
                    ("ci_0_gt", "CInt(0) > '-1'"),
                    ("ci_5_eq", "CInt(5) = '5'"),
                    ("ci_5_lt", "CInt(5) < '6'"),
                })
                {
                    Query(p, tag, $"SELECT {expr} AS V FROM One", Dao.OpenSnapshot, readMeta: true, checkErrors: true, readRow0: tag == "bl_lt_txt");
                }

                // Stored CBool vs Byte/Int/Long/Single/Double/Currency/Decimal/Date/Text across =, <>, <, <=, >, >= (SELECT + WHERE)
                Query(p, "bf_num_sel",
                    "SELECT Id, CBool = CByte AS eB, CBool < CByte AS lB, CBool = CInt AS eI, CBool < CInt AS lI, " +
                    "CBool = CLng AS eL, CBool <= CLng AS leL, CBool = CSng AS eS, CBool > CSng AS gS, " +
                    "CBool = CDbl AS eD, CBool >= CDbl AS geD, CBool = CCur AS eC, CBool <> CCur AS neC, " +
                    "CBool = CDt AS eDt, CBool < CDt AS lDt FROM TAll WHERE Id IN (1, 2) ORDER BY Id",
                    Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                Query(p, "bf_dec_sel",
                    "SELECT TAll.Id, TAll.CBool = TDec.D2 AS eDec, TAll.CBool < TDec.D2 AS lDec, TAll.CBool > TDec.D2 AS gDec " +
                    "FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id WHERE TAll.Id IN (1, 2, 3) ORDER BY TAll.Id",
                    Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                foreach (var (tag, where) in new[]
                {
                    ("bf_w_eq_num", "CBool = CByte"),
                    ("bf_w_lt_num", "CBool < CLng"),
                    ("bf_w_lt_dt", "CBool < CDt"),
                    ("bf_w_eq_txt", "CBool = CTxt"),
                    ("bl_w_eq_0d0", "True = CTxt"),
                    ("bc_w_lt_dt", "(1=1) < CDt"),
                })
                {
                    Query(p, tag, $"SELECT Id FROM TAll WHERE {where} ORDER BY Id", Dao.OpenSnapshot, checkErrors: true);
                }

                // Parameter Bit vs StoredField / Literal / Parameter / Number / Date / Text (ScalarKernel.cs:381, 565)
                foreach (var (tag, sql) in new[]
                {
                    ("bp_lt_fld", "PARAMETERS pB BIT; SELECT Id, pB < CBool AS L, pB <= CBool AS LE, pB > CBool AS G FROM TAll WHERE Id IN (1,2) ORDER BY Id"),
                    ("bp_eq_pb", "PARAMETERS pB BIT; SELECT pB = pB AS E, pB < pB AS L FROM One"),
                    ("bp_num", "PARAMETERS pB BIT; SELECT Id, pB = CLng AS EL, pB < CLng AS LL, pB = CDbl AS ED FROM TAll WHERE Id IN (1,2) ORDER BY Id"),
                    ("bp_dt", "PARAMETERS pB BIT; SELECT Id, pB = CDt AS EDt, pB < CDt AS LDt FROM TAll WHERE Id IN (1,2) ORDER BY Id"),
                    ("bp_txt_eq", "PARAMETERS pB BIT; SELECT Id, pB = CTxt AS ET FROM TAll WHERE Id = 1"),
                    ("bp_txt_lt", "PARAMETERS pB BIT; SELECT Id, pB < CTxt AS LT FROM TAll WHERE Id = 1"),
                })
                {
                    QueryParam(p, tag, sql, [("pB", A.Bool(true))], readRow0: tag is "bp_txt_eq" or "bp_txt_lt");
                }

                // Derived Boolean column vs Literal / StoredField / Number / Date / Text (ScalarKernel.cs:381, 565 & SelectCursor.cs:8966)
                foreach (var (tag, sql) in new[]
                {
                    ("bd_bool", "SELECT Sub.Id, Sub.CBool = True AS ET, Sub.CBool < False AS LF, Sub.CBool = Sub.CBool AS ES FROM (SELECT Id, CBool FROM TAll WHERE Id IN (1,2)) AS Sub ORDER BY Sub.Id"),
                    ("bd_num", "SELECT Sub.Id, Sub.CBool = Sub.CLng AS EL, Sub.CBool < Sub.CLng AS LL FROM (SELECT Id, CBool, CLng FROM TAll WHERE Id IN (1,2)) AS Sub ORDER BY Sub.Id"),
                    ("bd_dt", "SELECT Sub.Id, Sub.CBool = Sub.CDt AS EDt, Sub.CBool < Sub.CDt AS LDt FROM (SELECT Id, CBool, CDt FROM TAll WHERE Id IN (1,2)) AS Sub ORDER BY Sub.Id"),
                    ("bd_txt_eq", "SELECT Sub.Id, Sub.CBool = Sub.CTxt AS ET FROM (SELECT Id, CBool, CTxt FROM TAll WHERE Id = 1) AS Sub"),
                    ("bd_txt_lt", "SELECT Sub.Id, Sub.CBool < Sub.CTxt AS LT FROM (SELECT Id, CBool, CTxt FROM TAll WHERE Id = 1) AS Sub"),
                    ("bd_where", "SELECT Sub.Id FROM (SELECT Id, CBool FROM TAll) AS Sub WHERE Sub.CBool = True ORDER BY Sub.Id"),
                })
                {
                    Query(p, tag, sql, Dao.OpenSnapshot, checkErrors: true, readRow0: tag is "bd_txt_eq" or "bd_txt_lt");
                }

                // 4B. DateAgainstText across Literal, StoredField, FunctionResult, Parameter, Derived (SELECT & WHERE)
                foreach (var (tag, sql) in new[]
                {
                    ("dt_lit_iso", "SELECT #2026-05-01# = '2026-05-01' AS E, #2026-05-01# = '05/01/2026' AS EU, #2026-05-01# < '2026-05-02' AS L, #2026-05-01# = 'not-a-date' AS Bad FROM One"),
                    ("dt_lit_col", "SELECT Id, #2026-05-01# = CTxtDate AS E, #2026-05-01# < CTxtDate AS L FROM TAll WHERE Id IN (1, 2, 3) ORDER BY Id"),
                    ("dt_fld_lit_eq", "SELECT Id, CDt = '2026-05-01' AS E FROM TAll WHERE Id = 1"),
                    ("dt_fld_lit_lt", "SELECT Id, CDt < '2026-05-02' AS L FROM TAll WHERE Id = 1"),
                    ("dt_fld_col_eq", "SELECT Id, CDt = CTxtDate AS E FROM TAll WHERE Id = 1"),
                    ("dt_fld_col_lt", "SELECT Id, CDt < CTxtDate AS L FROM TAll WHERE Id = 1"),
                    ("dt_col_fld_eq", "SELECT Id, CTxtDate = CDt AS E FROM TAll WHERE Id = 1"),
                    ("dt_w_lit_eq", "SELECT Id FROM TAll WHERE CDt = '2026-05-01'"),
                    ("dt_w_col_eq", "SELECT Id FROM TAll WHERE CDt = CTxtDate"),
                    ("dt_fn_cdate", "SELECT CDate('2026-05-01') = '2026-05-01' AS E, CDate('2026-05-01') < '2026-05-02' AS L, 'abc' > CDate('2026-05-01') AS G FROM One"),
                    ("dt_fn_ser", "SELECT DateSerial(2026, 5, 1) = '2026-05-01' AS E, DateSerial(2026, 5, 1) < 'abc' AS L FROM One"),
                    ("dt_fn_col", "SELECT Id, DateSerial(2026, 5, 1) = CTxtDate AS E, DateSerial(2026, 5, 1) < CTxtDate AS L FROM TAll WHERE Id = 1"),
                    ("dt_der_lit_eq", "SELECT Sub.CDt = '2026-05-01' AS E FROM (SELECT Id, CDt, CTxtDate FROM TAll WHERE Id = 1) AS Sub"),
                    ("dt_der_lit_lt", "SELECT Sub.CDt < '2026-05-02' AS L FROM (SELECT Id, CDt, CTxtDate FROM TAll WHERE Id = 1) AS Sub"),
                    ("dt_der_col_eq", "SELECT Sub.CDt = Sub.CTxtDate AS E FROM (SELECT Id, CDt, CTxtDate FROM TAll WHERE Id = 1) AS Sub"),
                    ("dt_der_w", "SELECT Sub.Id FROM (SELECT Id, CDt FROM TAll) AS Sub WHERE Sub.CDt = '2026-05-01'"),
                })
                {
                    Query(p, tag, sql, Dao.OpenSnapshot, readMeta: true, checkErrors: true,
                        readRow0: tag.StartsWith("dt_fld_") || tag.StartsWith("dt_col_") || tag.StartsWith("dt_der_"));
                }
                foreach (var (tag, sql) in new[]
                {
                    ("dt_par_eq", "PARAMETERS pD DATETIME; SELECT pD = '2026-05-01' AS E FROM One"),
                    ("dt_par_lt", "PARAMETERS pD DATETIME; SELECT pD < '2026-05-02' AS L FROM One"),
                    ("dt_par_gt", "PARAMETERS pD DATETIME; SELECT 'abc' > pD AS G FROM One"),
                })
                {
                    QueryParam(p, tag, sql, [("pD", A.Date(new DateTime(2026, 5, 1)))]);
                }

                // 4C. DateTruthValue & TextTruthValue across WHERE, IIf, Not, And, Or, Xor, Eqv, Imp
                foreach (var (tag, sql) in new[]
                {
                    ("dv_w_col", "SELECT Id FROM TAll WHERE CDt ORDER BY Id"),
                    ("dv_w_not", "SELECT Id FROM TAll WHERE Not CDt ORDER BY Id"),
                    ("dv_w_lit0", "SELECT Id FROM One WHERE #1899-12-30#"),
                    ("dv_w_lit1", "SELECT Id FROM One WHERE #2026-05-01#"),
                    ("dv_iif_col", "SELECT Id, IIf(CDt, 1, 0) AS V FROM TAll ORDER BY Id"),
                    ("dv_iif_lit", "SELECT IIf(#1899-12-30#, 1, 0) AS Z, IIf(#2026-05-01#, 1, 0) AS NZ, IIf(Null, 1, 0) AS N FROM One"),
                    ("dv_not_col", "SELECT Id, Not CDt AS V, VarType(Not CDt) AS VT FROM TAll ORDER BY Id"),
                    ("dv_and_col", "SELECT Id, CDt And True AS V, VarType(CDt And True) AS VT FROM TAll ORDER BY Id"),
                    ("dv_or_col", "SELECT Id, CDt Or False AS V, VarType(CDt Or False) AS VT FROM TAll ORDER BY Id"),
                    ("dv_xor_col", "SELECT Id, CDt Xor True AS V FROM TAll ORDER BY Id"),
                    ("dv_eqv_col", "SELECT Id, CDt Eqv True AS V FROM TAll ORDER BY Id"),
                    ("dv_imp_col", "SELECT Id, CDt Imp False AS V FROM TAll ORDER BY Id"),
                    ("dv_lit_ops", "SELECT Not #1899-12-30# AS N0, Not #2026-05-01# AS N1, #1899-12-30# And True AS A0, #2026-05-01# And True AS A1, #1899-12-30# Or False AS O0 FROM One"),
                    ("tv_ops", "SELECT Not '' AS NE, Not '0' AS N0, '' And True AS AE, '0' And True AS A0, '' Or False AS OE, '0' Or False AS O0 FROM One"),
                })
                {
                    Query(p, tag, sql, Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                }

                p.FinishLite("db").Release("db").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 5. StoredDecimalArithmetic + NullArgument matrix

    private static Probe ScalarDecimalAndNullArgs(string format, bool isAccdb) =>
        new(Card, "scalar-decimal-and-null-args-" + format, Refs,
            "StoredDecimalArithmetic across +, -, *, /, \\, Mod, ^, unary - against Decimal(18,4), Byte, Int, Long, " +
            "Single, Double, Currency, Boolean, Date, numeric Text, Null, parameter, overflow Decimal(28,0), and ACCDB " +
            "BigInt (DAO + ADO); plus comprehensive NullArgument matrix across scalar, string, math, date, conversion, " +
            "byte-string, and Partition functions.",
            p =>
            {
                p.EngineLite().OpenDb();

                // 5A. StoredDecimalArithmetic: D2 (12.34) & D4 (1.2345) across all 7 ops + unary minus
                foreach (var (tag, expr) in new[]
                {
                    ("dec_neg", "-D2"),
                    ("dec_d2_add_d4", "D2 + D4"),
                    ("dec_d2_sub_d4", "D2 - D4"),
                    ("dec_d2_mul_d4", "D2 * D4"),
                    ("dec_d2_div_d4", "D2 / D4"),
                    ("dec_d2_idiv_d4", "D2 \\ D4"),
                    ("dec_d2_mod_d4", "D2 Mod D4"),
                    ("dec_d2_pow_d4", "D2 ^ D4"),
                    ("dec_d4_sub_d2", "D4 - D2"),
                    ("dec_d4_div_d2", "D4 / D2"),
                    ("dec_lit_sub", "10 - D2"),
                    ("dec_lit_mul", "2 * D2"),
                    ("dec_lit_div", "10 / D2"),
                    ("dec_lit_idiv", "10 \\ D2"),
                    ("dec_lit_mod", "10 Mod D2"),
                    ("dec_lit_pow", "2 ^ D2"),
                    ("dec_r_sub_lit", "D2 - 1"),
                    ("dec_r_idiv_lit", "D2 \\ 2"),
                    ("dec_r_mod_lit", "D2 Mod 3"),
                    ("dec_r_pow_lit", "D2 ^ 2"),
                    ("dec_null_sub", "D2 - Null"),
                    ("dec_null_ladd", "Null + D2"),
                    ("dec_null_lsub", "Null - D2"),
                    ("dec_null_lmul", "Null * D2"),
                    ("dec_null_ldiv", "Null / D2"),
                    ("dec_ovf_add", "D28 + 1"),
                    ("dec_ovf_mul", "D28 * 10"),
                    ("dec_ovf_neg", "-D28"),
                })
                {
                    Query(p, tag,
                        $"SELECT {expr} AS V, VarType({expr}) AS VT, TypeName({expr}) AS TN FROM TDec WHERE Id = 1",
                        Dao.OpenSnapshot, readMeta: true, checkDecProps: true, checkErrors: true, readRow0: tag == "dec_ovf_mul");
                }

                // D2 joined with TAll row 1 against every Access scalar column type (+, -, *, /)
                foreach (var (colTag, col) in new[]
                {
                    ("byte", "TAll.CByte"),
                    ("int", "TAll.CInt"),
                    ("lng", "TAll.CLng"),
                    ("sng", "TAll.CSng"),
                    ("dbl", "TAll.CDbl"),
                    ("cur", "TAll.CCur"),
                    ("bool", "TAll.CBool"),
                    ("dt", "TAll.CDt"),
                    ("txtnum", "TAll.CTxtNum"),
                })
                {
                    foreach (var (opTag, op) in new[] { ("add", "+"), ("sub", "-"), ("mul", "*"), ("div", "/") })
                    {
                        Query(p, $"dm_{colTag}_{opTag}",
                            $"SELECT TDec.D2 {op} {col} AS V, VarType(TDec.D2 {op} {col}) AS VT FROM TDec INNER JOIN TAll ON TDec.Id = TAll.Id WHERE TDec.Id = 1",
                            Dao.OpenSnapshot, readMeta: true, checkDecProps: true, checkErrors: true);
                    }
                }

                // Parameter Long with stored Decimal
                foreach (var (tag, sql) in new[]
                {
                    ("dp_sub", "PARAMETERS pL LONG; SELECT D2 - pL AS V, VarType(D2 - pL) AS VT FROM TDec WHERE Id = 1"),
                    ("dp_lsub", "PARAMETERS pL LONG; SELECT pL - D2 AS V, VarType(pL - D2) AS VT FROM TDec WHERE Id = 1"),
                    ("dp_div", "PARAMETERS pL LONG; SELECT D2 / pL AS V, VarType(D2 / pL) AS VT FROM TDec WHERE Id = 1"),
                    ("dp_ldiv", "PARAMETERS pL LONG; SELECT pL / D2 AS V, VarType(pL / D2) AS VT FROM TDec WHERE Id = 1"),
                })
                {
                    QueryParam(p, tag, sql, [("pL", A.I4(4))], readMeta: true);
                }

                // ACCDB BigInt with stored Decimal
                if (isAccdb)
                {
                    foreach (var (opTag, expr) in new[]
                    {
                        ("bg_add", "TAccdb.CBig + TDec.D2"),
                        ("bg_sub", "TAccdb.CBig - TDec.D2"),
                        ("bg_mul", "TAccdb.CBig * TDec.D2"),
                        ("bg_div", "TAccdb.CBig / TDec.D2"),
                        ("bg_radd", "TDec.D2 + TAccdb.CBig"),
                    })
                    {
                        Query(p, opTag,
                            $"SELECT {expr} AS V, VarType({expr}) AS VT FROM TAccdb INNER JOIN TDec ON TAccdb.Id = TDec.Id WHERE TDec.Id = 1",
                            Dao.OpenSnapshot, readMeta: true, checkErrors: true);
                    }
                }

                // 5B. Comprehensive NullArgument matrix (brief list + every exact open NotModelledCase.NullArgument site)
                foreach (var (tag, expr) in new[]
                {
                    // Math & rounding
                    ("na_abs", "Abs(Null)"),
                    ("na_int", "Int(Null)"),
                    ("na_fix", "Fix(Null)"),
                    ("na_rnd1", "Round(Null)"),
                    ("na_rnd2a", "Round(Null, 2)"),
                    ("na_rnd2b", "Round(1.234, Null)"),
                    ("na_sqr", "Sqr(Null)"),
                    ("na_log", "Log(Null)"),
                    ("na_exp", "Exp(Null)"),
                    // String core
                    ("na_left1", "Left(Null, 2)"),
                    ("na_left2", "Left('abc', Null)"),
                    ("na_left12", "Left(Null, Null)"),
                    ("na_right1", "Right(Null, 2)"),
                    ("na_right2", "Right('abc', Null)"),
                    ("na_right12", "Right(Null, Null)"),
                    ("na_len", "Len(Null)"),
                    ("na_trim", "Trim(Null)"),
                    ("na_lcase", "LCase(Null)"),
                    ("na_ucase", "UCase(Null)"),
                    ("na_space", "Space(Null)"),
                    ("na_str1", "String(Null, 'a')"),
                    ("na_str2", "String(3, Null)"),
                    ("na_chr", "Chr(Null)"),
                    ("na_asc", "Asc(Null)"),
                    // Exact open Mid / Mid$ / LeftB / RightB / MidB / InStr / InStrRev / InStrB / Replace Null combinations
                    ("na_mid_nn", "Mid(Null, Null)"),
                    ("na_mid_ann", "Mid('abc', Null, Null)"),
                    ("na_mid_nnn", "Mid(Null, Null, Null)"),
                    ("na_mid_numn", "Mid(123, Null)"),
                    ("na_midd_sn", "Mid$('abc', Null)"),
                    ("na_midd_sn1", "Mid$('abc', Null, 1)"),
                    ("na_midd_s1n", "Mid$('abc', 1, Null)"),
                    ("na_lb_nn", "LeftB(Null, Null)"),
                    ("na_rb_nn", "RightB(Null, Null)"),
                    ("na_mb_nn", "MidB(Null, Null)"),
                    ("na_mb_nn1", "MidB(Null, Null, 1)"),
                    ("na_mb_ann", "MidB('abc', Null, Null)"),
                    ("na_mb_n1n", "MidB(Null, 1, Null)"),
                    ("na_mb_an", "MidB('abc', Null)"),
                    ("na_ir_n1", "InStrRev(Null, 'a')"),
                    ("na_ir_n2", "InStrRev('a', Null)"),
                    ("na_ir_n3", "InStrRev('a', 'a', Null)"),
                    ("na_ib_n0n2", "InStrB(Null, 'a', Null)"),
                    ("na_ib_n0n3", "InStrB(Null, 'a', 'a', Null)"),
                    // Date & Format
                    ("na_dadd_i", "DateAdd(Null, 1, #2026-05-01#)"),
                    ("na_dadd_n", "DateAdd('d', Null, #2026-05-01#)"),
                    ("na_dadd_d", "DateAdd('d', 1, Null)"),
                    ("na_ddif_i", "DateDiff(Null, #2026-05-01#, #2026-05-02#)"),
                    ("na_ddif_d1", "DateDiff('d', Null, #2026-05-02#)"),
                    ("na_ddif_d2", "DateDiff('d', #2026-05-01#, Null)"),
                    ("na_dprt_i", "DatePart(Null, #2026-05-01#)"),
                    ("na_dprt_d", "DatePart('yyyy', Null)"),
                    ("na_dser_y", "DateSerial(Null, 5, 1)"),
                    ("na_tser_h", "TimeSerial(Null, 0, 0)"),
                    ("na_fmt1", "Format(Null, '0.00')"),
                    ("na_fmt2", "Format(12.3, Null)"),
                    // Control & conversions
                    ("na_nz", "Nz(Null, 0)"),
                    ("na_iif", "IIf(Null, 1, 2)"),
                    ("na_switch", "Switch(Null, 1, True, 2)"),
                    ("na_choose1", "Choose(Null, 'a', 'b')"),
                    ("na_choose2", "Choose(1, Null, 'b')"),
                    ("na_clng", "CLng(Null)"),
                    ("na_cdbl", "CDbl(Null)"),
                    ("na_ccur", "CCur(Null)"),
                    ("na_cdate", "CDate(Null)"),
                    ("na_cstr", "CStr(Null)"),
                    ("na_cbool", "CBool(Null)"),
                    ("na_cbyte", "CByte(Null)"),
                    ("na_cint", "CInt(Null)"),
                    ("na_csng", "CSng(Null)"),
                    ("na_cdec2a", "CDec(Null, 2)"),
                    ("na_cdec2b", "CDec(1, Null)"),
                    // Exact open Partition Null-vs-invalid sibling precedence (BoundExpression.FunctionsPartC.cs:1453-1471)
                    ("na_pt_badst", "Partition(Null, -1, 10, 5)"),
                    ("na_pt_badsp", "Partition(Null, 10, 5, 5)"),
                    ("na_pt_badiv", "Partition(Null, 0, 10, 0)"),
                    ("na_pt_badnum", "Partition('bad', Null, 10, 5)"),
                    ("na_pt_st_badsp", "Partition(5, Null, 'bad', 5)"),
                    ("na_pt_sp_badiv", "Partition(5, 0, Null, 0)"),
                    ("na_pt_iv_badst", "Partition(5, -1, 10, Null)"),
                })
                {
                    Query(p, tag, $"SELECT {expr} AS V FROM One", Dao.OpenSnapshot, readMeta: true, checkErrors: true, readRow0: tag == "bl_lt_txt");
                }

                p.Call("db", "Close").Release("db").Release("eng");

                // 5C. ADO check of key StoredDecimalArithmetic results (Precision / NumericScale / Value)
                OpenAdoConnection(p, "cn");
                foreach (var (tag, sql) in new[]
                {
                    ("ado_d2_d4", "SELECT D2 + D4 AS A, D2 - D4 AS S, D2 * D4 AS M, D2 / D4 AS Q, -D2 AS Neg FROM TDec WHERE Id = 1"),
                    ("ado_d2_mix", "SELECT TDec.D2 + TAll.CLng AS DL, TDec.D2 * TAll.CCur AS DC, TDec.D2 / TAll.CDbl AS DD, TDec.D2 - TAll.CByte AS DB FROM TDec INNER JOIN TAll ON TDec.Id = TAll.Id WHERE TDec.Id = 1"),
                })
                {
                    AdoQuery(p, tag, sql);
                }
                p.Call("cn", "Close").Release("cn").Files("after-close");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 6. Function availability across contexts (SELECT, FindFirst, ValidationRule, DefaultValue, Calculated)

    private static Probe FuncAvailabilityContexts(string format, bool isAccdb) =>
        new(Card, "func-availability-contexts-" + format, Refs,
            "Open NotModelled.Function sites across SELECT, Recordset.FindFirst, Field.ValidationRule, " +
            "Field.DefaultValue, and (ACCDB) Calculated columns: bracketed/qualified spellings, Cos/Tan, 2-arg CDec, " +
            "Input, ColumnHistory, COALESCE, UPPER, DFirst, Nz, GenGUID, unknown names, IMEStatus/IsMissing/IsObject " +
            "in Calculated, and host-clock DefaultValue on Binary/Ole/Guid/DateTime2 + paren-less Date/Now/Time. " +
            "Keeps full page bytes before and after every mutating write.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: false);

                // 6A. Read-only SELECT checks: bracketed/qualified spellings, unknown names, Input
                foreach (var (tag, expr) in new[]
                {
                    ("sel_brk_abs", "[Abs](-1)"),
                    ("sel_brk_len", "[Len]('a')"),
                    ("sel_brk_cos", "[Cos](0)"),
                    ("sel_vba_abs", "VBA.Abs(-1)"),
                    ("sel_vbabrk_abs", "[VBA].[Abs](-1)"),
                    ("sel_bt_abs", "`Abs`(-1)"),
                    ("sel_unknown", "TotallyUnknownFn(1)"),
                    ("sel_input", "Input(1, 1)"),
                    ("sel_genguid", "GenGUID()"),
                })
                {
                    Query(p, tag, $"SELECT {expr} AS V FROM One", Dao.OpenSnapshot, checkErrors: true);
                }

                // 6B. Read-only Recordset.FindFirst checks
                p.OpenRs("rf", "db", "TAll", Dao.OpenDynaset);
                foreach (string crit in new[]
                {
                    "[Len]('a') = 1",
                    "VBA.Abs(-1) = 1",
                    "Input(1, 1) = 'a'",
                    "UPPER('a') = 'A'",
                    "GETDATE() = CDt",
                    "NoSuchFunc(1) = 1",
                    "TotallyUnknownFn(1) = 1",
                    "Nz(CLng, 0) = 1000",
                    "GenGUID() = CGuid",
                    "CDec(CLng, 2) = 0",
                })
                {
                    p.Call("rf", "FindFirst", A.Str(crit)).Errors().Get("rf", "NoMatch");
                }
                p.Call("rf", "Close").Release("rf");

                // 6C. Mutating property / DDL checks — capture full page bytes before and after EVERY write!
                KeepPages(p, "before-writes");

                p.GetBind("tdfs", "db", "TableDefs").Call("tdfs", "Refresh")
                    .Item("tv", "tdfs", A.Str("TVal"))
                    .GetBind("flds", "tv", "Fields")
                    .Item("fn", "flds", A.Str("N"))
                    .Item("fs", "flds", A.Str("S"))
                    .Item("fd", "flds", A.Str("D"))
                    .Item("fb", "flds", A.Str("B"))
                    .Item("fo", "flds", A.Str("O"))
                    .Item("fg", "flds", A.Str("G"));

                // ValidationRule on TVal.N
                foreach (var (tag, rule) in new[]
                {
                    ("vr_cos", "Cos([N]) > -2"),
                    ("vr_tan", "Tan([N]) < 100"),
                    ("vr_cdec2", "CDec([N], 2) = 0"),
                    ("vr_input", "Input(1, 1) = 'a'"),
                    ("vr_colhist", "ColumnHistory('TVal','S','') = ''"),
                    ("vr_coalesce", "COALESCE([N], 0) > 0"),
                    ("vr_upper", "UPPER('a') = 'A'"),
                    ("vr_dfirst", "DFirst('N', 'TVal') > 0"),
                    ("vr_nz", "Nz([N], 0) > 0"),
                    ("vr_genguid", "GenGUID() <> ''"),
                    ("vr_unknown", "TotallyUnknownFn(1) > 0"),
                    ("vr_brk_abs", "[Abs]([N]) > 0"),
                    ("vr_clear", ""),
                })
                {
                    p.Put("fn", "ValidationRule", A.Str(rule)).Errors();
                    KeepPages(p, "after_" + tag);
                }

                // DefaultValue on TVal.N
                foreach (var (tag, defVal) in new[]
                {
                    ("dv_cos", "Cos(0)"),
                    ("dv_tan", "Tan(0)"),
                    ("dv_cdec2", "CDec(1, 2)"),
                    ("dv_input", "Input(1, 1)"),
                    ("dv_colhist", "ColumnHistory('TVal','S','')"),
                    ("dv_coalesce", "COALESCE(1, 2)"),
                    ("dv_upper", "UPPER('a')"),
                    ("dv_dfirst", "DFirst('N', 'TVal')"),
                    ("dv_nz", "Nz(Null, 1)"),
                    ("dv_unknown", "TotallyUnknownFn(1)"),
                    ("dv_brk_abs", "[Abs](-1)"),
                    ("dv_clear", ""),
                })
                {
                    p.Put("fn", "DefaultValue", A.Str(defVal)).Errors();
                    KeepPages(p, "after_" + tag);
                }

                // Host-clock DefaultValue on unrecorded column types (Binary, Ole, Guid) + paren-less Date/Now/Time
                foreach (var (tag, fldObj, defVal) in new[]
                {
                    ("clk_bin_date", "fb", "Date()"),
                    ("clk_bin_timer", "fb", "Timer()"),
                    ("clk_ole_now", "fo", "Now()"),
                    ("clk_guid_date", "fg", "Date()"),
                    ("clk_guid_gg", "fg", "GenGUID()"),
                    ("clk_dt_bare_d", "fd", "Date"),
                    ("clk_dt_bare_n", "fd", "Now"),
                    ("clk_txt_bare_t", "fs", "Time"),
                })
                {
                    p.Put(fldObj, "DefaultValue", A.Str(defVal)).Errors();
                    KeepPages(p, "after_" + tag);
                }

                // Insert a row into TVal to observe runtime evaluation of any accepted defaults
                p.OpenRs("rins", "db", "TVal", Dao.OpenTable)
                    .Call("rins", "AddNew")
                    .Put("rins", "Collect", A.I4(2), A.Str("Id"))
                    .Call("rins", "Update").Errors()
                    .Call("rins", "Close").Release("rins");
                KeepPages(p, "after_tval_insert");
                Query(p, "tval_row2", "SELECT Id, N, S, D, B, O, G FROM TVal WHERE Id = 2", Dao.OpenSnapshot, readMeta: true, checkErrors: true);

                p.Release("fg").Release("fo").Release("fb").Release("fd").Release("fs").Release("fn")
                    .Release("flds").Release("tv");

                // ACCDB-only: Calculated column expressions + DATETIME2 clock default
                if (isAccdb)
                {
                    p.Item("ta", "tdfs", A.Str("TAccdb"))
                        .GetBind("taf", "ta", "Fields")
                        .Item("fdt2", "taf", A.Str("CDt2"))
                        .Put("fdt2", "DefaultValue", A.Str("Now()")).Errors();
                    KeepPages(p, "after_dt2_now_def");
                    p.Put("fdt2", "DefaultValue", A.Str("Date")).Errors();
                    KeepPages(p, "after_dt2_bare_date_def");
                    p.Release("fdt2").Release("taf").Release("ta");

                    // Test Calculated columns on a fresh table TCalc
                    Exec(p, "CREATE TABLE TCalc (Id LONG CONSTRAINT PK_TCalc PRIMARY KEY, N LONG)");
                    KeepPages(p, "after_create_tcalc");
                    p.Call("tdfs", "Refresh").Item("tc", "tdfs", A.Str("TCalc")).GetBind("tcf", "tc", "Fields");

                    foreach (var (tag, colName, expr, fieldType) in new[]
                    {
                        ("cc_cos", "CCos", "Cos([N])", 7),
                        ("cc_tan", "CTan", "Tan([N])", 7),
                        ("cc_ime", "CIme", "IMEStatus()", 4),
                        ("cc_ismis", "CIsMis", "IsMissing([N])", 1),
                        ("cc_isobj", "CIsObj", "IsObject([N])", 1),
                        ("cc_input", "CInp", "Input(1, 1)", 10),
                        ("cc_colhist", "CCh", "ColumnHistory('TCalc','N','')", 10),
                        ("cc_coalesce", "CCoa", "COALESCE([N], 0)", 4),
                        ("cc_unknown", "CUnk", "TotallyUnknownFn(1)", 4),
                        ("cc_dfirst", "CDf", "DFirst('N', 'TCalc')", 4),
                        ("cc_genguid", "CGg", "GenGUID()", 10),
                        ("cc_brk_abs", "CBrk", "[Abs]([N])", 4),
                    })
                    {
                        p.CallBind("cf", "tc", "CreateField", A.Str(colName), A.I4(fieldType))
                            .Put("cf", "Expression", A.Str(expr)).Errors()
                            .Call("tcf", "Append", A.Obj("cf")).Errors()
                            .Release("cf");
                        KeepPages(p, "after_" + tag);
                    }
                    p.Release("tcf").Release("tc");
                }

                p.Release("tdfs").Call("db", "Close").Release("db").Release("eng");
                p.Files("after-close", keep: true);
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 7. ParameterMarker across SQL clauses, DAO QueryDef, ADODB.Command, FindFirst, ValRule, Default, Calc

    private static Probe ParamMarkersContexts(string format, bool isAccdb) =>
        new(Card, "param-markers-contexts-" + format, Refs,
            "Open NotModelled.ParameterMarker sites across lexer edge forms (@p(1), 1@p, bare @/:, @@FOO, ?abc), " +
            "multi-marker/mixed/UNION/subquery/derived/crosstab/ORDER BY/GROUP BY/TOP/IN SQL clauses, value binding " +
            "via DAO QueryDef and ADODB.Command, and FindFirst/ValidationRule/DefaultValue/Calculated contexts. " +
            "Keeps full page bytes before and after every mutating write.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: false);

                // 7A. Lexer / Syntax edge shapes in SELECT
                foreach (var (tag, sql) in new[]
                {
                    ("lx_at_call", "SELECT @p(1) FROM One"),
                    ("lx_col_call", "SELECT :p(1) FROM One"),
                    ("lx_q_call", "SELECT ?(1) FROM One"),
                    ("lx_1atp", "SELECT 1@p FROM One"),
                    ("lx_1colp", "SELECT 1:p FROM One"),
                    ("lx_bare_at", "SELECT @ FROM One"),
                    ("lx_bare_col", "SELECT : FROM One"),
                    ("lx_at2_foo", "SELECT @@FOO FROM One"),
                    ("lx_qabc", "SELECT ?abc FROM One"),
                })
                {
                    Query(p, tag, sql, Dao.OpenSnapshot, checkErrors: true);
                }

                // 7B. Foreign (@p, :p) & positional (?) markers in SQL clauses (unbound OpenRecordset)
                foreach (var (tag, sql) in new[]
                {
                    ("sq_2at", "SELECT @a, @b FROM One"),
                    ("sq_2at_w", "SELECT Id FROM TAll WHERE CLng = @a AND CInt = @b"),
                    ("sq_2col_w", "SELECT Id FROM TAll WHERE CLng = :a OR CInt = :b"),
                    ("sq_at_brk", "SELECT Id FROM TAll WHERE CLng = @a AND CInt = [p]"),
                    ("sq_at_decl", "PARAMETERS [x] LONG; SELECT Id FROM TAll WHERE CLng = @a AND CInt = [x]"),
                    ("sq_union_at", "SELECT Id FROM TAll WHERE CLng = @p UNION SELECT Id FROM TAll WHERE CLng = 1000"),
                    ("sq_union_q", "SELECT Id FROM TAll WHERE CLng = ? UNION SELECT Id FROM TAll WHERE CLng = 1000"),
                    ("sq_sub_at", "SELECT Id FROM TAll WHERE Id IN (SELECT Id FROM TAll WHERE CLng = @p)"),
                    ("sq_sub_q", "SELECT Id FROM TAll WHERE Id IN (SELECT Id FROM TAll WHERE CLng = ?)"),
                    ("sq_der_at", "SELECT S.Id FROM (SELECT Id FROM TAll WHERE CLng = @p) AS S"),
                    ("sq_der_q", "SELECT S.Id FROM (SELECT Id FROM TAll WHERE CLng = ?) AS S"),
                    ("sq_xtab_at", "TRANSFORM Count(Id) SELECT CBool FROM TAll WHERE CLng = @p GROUP BY CBool PIVOT CInt"),
                    ("sq_xtab_q", "TRANSFORM Count(Id) SELECT CBool FROM TAll WHERE CLng = ? GROUP BY CBool PIVOT CInt"),
                    // ORDER BY / GROUP BY / TOP / IN
                    ("sq_ord_brk", "SELECT Id FROM TAll ORDER BY [p]"),
                    ("sq_ord_q", "SELECT Id FROM TAll ORDER BY ?"),
                    ("sq_grp_brk", "SELECT Count(Id) FROM TAll GROUP BY [p]"),
                    ("sq_grp_q", "SELECT Count(Id) FROM TAll GROUP BY ?"),
                    ("sq_top_brk", "SELECT TOP [p] Id FROM TAll"),
                    ("sq_top_q", "SELECT TOP ? Id FROM TAll"),
                    ("sq_in_brk", "SELECT Id FROM TAll WHERE CLng IN ([p1], [p2])"),
                    ("sq_in_q", "SELECT Id FROM TAll WHERE CLng IN (?, ?)"),
                })
                {
                    Query(p, tag, sql, Dao.OpenSnapshot, checkErrors: true);
                }

                // 7C. Supplying parameter values via temp DAO QueryDef (inspect Parameters.Count & Name, bind, OpenRecordset)
                foreach (var (tag, sql, binds) in new (string, string, (int Index, Arg Val)[])[]
                {
                    ("qd_sel_at", "SELECT @p AS V FROM One", [(0, A.I4(42))]),
                    ("qd_w_at", "SELECT Id FROM TAll WHERE CLng = @p", [(0, A.I4(1000))]),
                    ("qd_sel_col", "SELECT :p AS V FROM One", [(0, A.I4(42))]),
                    ("qd_w_col", "SELECT Id FROM TAll WHERE CLng = :p", [(0, A.I4(1000))]),
                    ("qd_sel_q", "SELECT ? AS V FROM One", [(0, A.I4(42))]),
                    ("qd_w_q", "SELECT Id FROM TAll WHERE CLng = ?", [(0, A.I4(1000))]),
                    ("qd_2at_w", "SELECT Id FROM TAll WHERE CLng = @a AND CInt = @b", [(0, A.I4(1000)), (1, A.I2(-12))]),
                    ("qd_sub_at", "SELECT Id FROM TAll WHERE Id IN (SELECT Id FROM TAll WHERE CLng = @p)", [(0, A.I4(1000))]),
                    ("qd_sub_q", "SELECT Id FROM TAll WHERE Id IN (SELECT Id FROM TAll WHERE CLng = ?)", [(0, A.I4(1000))]),
                    ("qd_in_q", "SELECT Id FROM TAll WHERE CLng IN (?, ?) ORDER BY Id", [(0, A.I4(1000)), (1, A.I4(2000))]),
                    ("qd_ord_brk", "SELECT Id FROM TAll ORDER BY [p]", [(0, A.I4(1))]),
                    ("qd_grp_brk", "SELECT Count(Id) AS C FROM TAll GROUP BY [p]", [(0, A.I4(1))]),
                })
                {
                    QueryParamByIndex(p, tag, sql, binds);
                }

                // 7D. Non-SQL: FindFirst with parameter markers & undeclared param
                // NOTE: ACE 16.0.20729.20032 crashes with 0xC0000005 (Access Violation) on FindFirst("CLng = ?")
                // (observed in .oracle-runs/attempts/r-q129-param-markers-contexts-accdb.a1 at path 671).
                p.OpenRs("rf", "db", "TAll", Dao.OpenDynaset);
                foreach (string crit in new[] { "CLng = @p", "CLng = :p", "CLng = [undeclared_param]" })
                {
                    p.Call("rf", "FindFirst", A.Str(crit)).Errors().Get("rf", "NoMatch");
                }
                p.Call("rf", "Close").Release("rf");

                // 7E. Mutating non-SQL: ValidationRule, DefaultValue, and ACCDB Calculated column (keep full page bytes!)
                KeepPages(p, "before-writes");
                p.GetBind("tdfs", "db", "TableDefs").Call("tdfs", "Refresh")
                    .Item("tv", "tdfs", A.Str("TVal"))
                    .GetBind("flds", "tv", "Fields")
                    .Item("fn", "flds", A.Str("N"));

                foreach (var (tag, rule) in new[]
                {
                    ("vr_q", "= ?"),
                    ("vr_at", "= @p"),
                    ("vr_col", "= :p"),
                    ("vr_undec", "= [undeclared_param]"),
                    ("vr_clr", ""),
                })
                {
                    p.Put("fn", "ValidationRule", A.Str(rule)).Errors();
                    KeepPages(p, "after_" + tag);
                }

                foreach (var (tag, defVal) in new[]
                {
                    ("dv_q", "?"),
                    ("dv_at", "@p"),
                    ("dv_col", ":p"),
                    ("dv_undec", "[undeclared_param]"),
                    ("dv_clr", ""),
                })
                {
                    p.Put("fn", "DefaultValue", A.Str(defVal)).Errors();
                    KeepPages(p, "after_" + tag);
                }

                p.Release("fn").Release("flds").Release("tv");

                if (isAccdb)
                {
                    Exec(p, "CREATE TABLE TCalcP (Id LONG CONSTRAINT PK_TCalcP PRIMARY KEY, N LONG)");
                    KeepPages(p, "after_create_tcalcp");
                    p.Call("tdfs", "Refresh").Item("tc", "tdfs", A.Str("TCalcP")).GetBind("tcf", "tc", "Fields");
                    foreach (var (tag, colName, expr) in new[]
                    {
                        ("cc_q", "CQ", "[N] + ?"),
                        ("cc_at", "CAt", "[N] + @p"),
                        ("cc_col", "CCol", "[N] + :p"),
                        ("cc_undec", "CUndec", "[N] + [undeclared_param]"),
                    })
                    {
                        p.CallBind("cf", "tc", "CreateField", A.Str(colName), A.I4(4))
                            .Put("cf", "Expression", A.Str(expr)).Errors()
                            .Call("tcf", "Append", A.Obj("cf")).Errors()
                            .Release("cf");
                        KeepPages(p, "after_" + tag);
                    }
                    p.Release("tcf").Release("tc");
                }

                p.Release("tdfs").Call("db", "Close").Release("db").Release("eng");

                // 7F. ADODB.Command parameter markers (?, @p, :p)
                OpenAdoConnection(p, "cn");
                foreach (var (tag, sql, val) in new[]
                {
                    ("ado_cmd_sel_q", "SELECT ? AS V FROM One", A.I4(42)),
                    ("ado_cmd_w_q", "SELECT Id FROM TAll WHERE CLng = ?", A.I4(1000)),
                    ("ado_cmd_w_at", "SELECT Id FROM TAll WHERE CLng = @p", A.I4(1000)),
                    ("ado_cmd_w_col", "SELECT Id FROM TAll WHERE CLng = :p", A.I4(1000)),
                    ("ado_cmd_sub_q", "SELECT Id FROM TAll WHERE Id IN (SELECT Id FROM TAll WHERE CLng = ?)", A.I4(1000)),
                })
                {
                    p.Create("ADODB.Command", "cmd")
                        .PutRef("cmd", "ActiveConnection", "cn")
                        .Put("cmd", "CommandType", A.I4(1))
                        .Put("cmd", "CommandText", A.Str(sql))
                        .CallBind("prm", "cmd", "CreateParameter", A.Str("p0"), A.I4(3), A.I4(1), A.I4(4), val)
                        .GetBind("prms", "cmd", "Parameters")
                        .Call("prms", "Append", A.Obj("prm"))
                        .Release("prms").Release("prm")
                        .CallBind("ars_" + tag, "cmd", "Execute");
                    ReadAdoErrors(p);
                    p.Get("ars_" + tag, "EOF")
                        .Call("ars_" + tag, "GetRows")
                        .Call("ars_" + tag, "Close").Release("ars_" + tag)
                        .Release("cmd");
                }
                p.Call("cn", "Close").Release("cn").Files("after-close", keep: true);
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static void Exec(P p, string sql) =>
        p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));

    private static void InsertRows(P p, string table, string[] cols, IEnumerable<Arg[]> rows)
    {
        string rs = "ins_" + table;
        p.OpenRs(rs, "db", table, Dao.OpenTable).GetBind(rs + "_f", rs, "Fields");
        for (int i = 0; i < cols.Length; i++)
            p.Item($"{rs}_c{i}", rs + "_f", A.Str(cols[i]));
        foreach (Arg[] row in rows)
        {
            p.Call(rs, "AddNew");
            for (int i = 0; i < cols.Length; i++)
                p.Put($"{rs}_c{i}", "Value", row[i]);
            p.Call(rs, "Update");
        }
        for (int i = cols.Length - 1; i >= 0; i--)
            p.Release($"{rs}_c{i}");
        p.Release(rs + "_f").Call(rs, "Close").Release(rs);
    }

    private static void Query(
        P p,
        string rs,
        string sql,
        int rsType,
        bool readMeta = false,
        bool checkDecProps = false,
        bool checkErrors = false,
        bool readRow0 = false)
    {
        p.OpenRs(rs, "db", sql, rsType);
        if (checkErrors)
            p.Errors();
        if (readMeta)
        {
            p.GetBind(rs + "_f", rs, "Fields")
                .Each(rs + "_f", "f", 16, b =>
                {
                    b.Get("f", "Name").Get("f", "Type").Get("f", "Size");
                    if (checkDecProps)
                    {
                        b.GetBind("fp", "f", "Properties");
                        foreach (string prop in new[] { "Precision", "Scale" })
                        {
                            string pr = "fp_" + prop;
                            b.Item(pr, "fp", A.Str(prop)).Get(pr, "Value").Release(pr);
                        }
                        b.Release("fp");
                    }
                })
                .Release(rs + "_f");
        }
        p.Get(rs, "EOF");
        if (readRow0)
        {
            p.ReadRow(rs, 16);
            if (checkErrors)
                p.Errors();
        }
        p.Call(rs, "GetRows", A.I4(64));
        if (checkErrors)
            p.Errors();
        p.Call(rs, "Close").Release(rs);
    }

    private static void QueryParam(P p, string tag, string sql, (string Name, Arg Val)[] binds, bool readMeta = false, bool readRow0 = false)
    {
        string qd = "qd_" + tag;
        string rs = "rs_" + tag;
        p.CallBind(qd, "db", "CreateQueryDef", A.Str(""), A.Str(sql)).Errors()
            .GetBind(qd + "_p", qd, "Parameters");
        foreach (var (name, val) in binds)
        {
            string pr = qd + "_" + name;
            p.Item(pr, qd + "_p", A.Str(name)).Put(pr, "Value", val).Errors().Release(pr);
        }
        p.Release(qd + "_p")
            .CallBind(rs, qd, "OpenRecordset", A.I4(Dao.OpenSnapshot)).Errors();
        if (readMeta)
        {
            p.GetBind(rs + "_f", rs, "Fields")
                .Each(rs + "_f", "f", 16, b => b.Get("f", "Name").Get("f", "Type").Get("f", "Size"))
                .Release(rs + "_f");
        }
        p.Get(rs, "EOF");
        if (readRow0)
            p.ReadRow(rs, 16).Errors();
        p.Call(rs, "GetRows", A.I4(64)).Errors()
            .Call(rs, "Close").Release(rs)
            .Call(qd, "Close").Release(qd);
    }

    private static void QueryParamByIndex(P p, string tag, string sql, (int Index, Arg Val)[] binds)
    {
        string qd = "qdi_" + tag;
        string rs = "rsi_" + tag;
        p.CallBind(qd, "db", "CreateQueryDef", A.Str(""), A.Str(sql)).Errors()
            .GetBind(qd + "_p", qd, "Parameters")
            .Get(qd + "_p", "Count")
            .Each(qd + "_p", "pi", 8, b => b.Get("pi", "Name").Get("pi", "Type"));
        foreach (var (idx, val) in binds)
        {
            string pr = $"{qd}_p{idx}";
            p.Item(pr, qd + "_p", A.I4(idx)).Put(pr, "Value", val).Errors().Release(pr);
        }
        p.Release(qd + "_p")
            .CallBind(rs, qd, "OpenRecordset", A.I4(Dao.OpenSnapshot)).Errors()
            .Get(rs, "EOF").Call(rs, "GetRows", A.I4(64)).Errors()
            .Call(rs, "Close").Release(rs)
            .Call(qd, "Close").Release(qd);
    }

    private static void KeepPages(P p, string label) =>
        p.FilePages(label)
            .NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, FullReadBytes, keep: true)
            .NativeClose("pages");

    private static void OpenAdoConnection(P p, string cn) =>
        p.Create("ADODB.Connection", cn)
            .Put(cn, "Provider", A.Str(AceProvider))
            .GetBind(cn + "_p", cn, "Properties")
            .Item(cn + "_ds", cn + "_p", A.Str("Data Source"))
            .Put(cn + "_ds", "Value", A.In("main"))
            .Release(cn + "_ds").Release(cn + "_p")
            .Call(cn, "Open");

    private static void AdoQuery(P p, string tag, string sql)
    {
        string rs = "ars_" + tag;
        p.Create("ADODB.Recordset", rs)
            .Call(rs, "Open", A.Str(sql), A.Obj("cn"), A.I4(3), A.I4(1));
        ReadAdoErrors(p);
        p.GetBind(rs + "_f", rs, "Fields")
            .Each(rs + "_f", "af", 16, b => b
                .Get("af", "Name").Get("af", "Type").Get("af", "DefinedSize")
                .Get("af", "Precision").Get("af", "NumericScale"))
            .Release(rs + "_f")
            .Get(rs, "EOF")
            .Call(rs, "GetRows");
        ReadAdoErrors(p);
        p.Call(rs, "Close").Release(rs);
    }

    private static void ReadAdoErrors(P p, string cn = "cn") =>
        p.GetBind("cerrs", cn, "Errors")
            .Get("cerrs", "Count")
            .Each("cerrs", "ce", 8, b => b
                .Get("ce", "Number").Get("ce", "Description").Get("ce", "Source")
                .Get("ce", "NativeError").Get("ce", "SQLState"))
            .Release("cerrs");
}
