namespace CalcDb.Probes.Cards;

/// <summary>
/// W-06 / R-SQL-1 / R-EXPR-1 — Wave W223-Win live ACE 16 probe round 2 (<c>r-q126-order-agg-union</c>)
/// ready-gating <c>v1.4.1</c> <c>M2-core</c> (unified relational order <c>MixedOrderTypes</c>, runtime mixed-VT &amp;
/// edge-type aggregates <c>AggregateArgumentType</c>, <c>MinEmptyText</c>, <c>MinMaxSpelling</c>, and UNION arm-type
/// unification, conversions &amp; <c>UNION ALL</c> row-failure delivery <c>UnionType</c>/<c>UnionConversion</c>/
/// <c>UnionAllRowFailure</c>).
/// Builds compact identical ACCDB (<c>dbVersion120 = 128</c>) and Jet 4 MDB (<c>dbVersion40 = 64</c>) fixtures
/// (<c>r-q126-order-agg-union-accdb</c>, <c>r-q126-order-agg-union-mdb</c>) and captures 12 paired ACCDB + MDB
/// live ACE 16 probes:
/// (1) <c>create-order-agg-union-{accdb,mdb}</c>: builds <c>TAll</c> (all scalar/Binary/GUID/Memo types + pure numeric
///     and all-Null bare Text), <c>TDec</c> (ADO DDL <c>DECIMAL(18,2)</c>/<c>(18,4)</c>/<c>(18,10)</c>/<c>(28,4)</c>),
///     <c>TDec38</c> (DAO <c>CreateField(20)</c> Precision-38 Scale-0), <c>TSpell</c> (empty string, spaces, ASCII case,
///     German <c>ß</c>/<c>ss</c>, <c>ae</c>/<c>æ</c>, trailing spaces), <c>TErr</c> (div-by-zero &amp; bad <c>CLng</c>),
///     <c>One</c>, and ACCDB-only <c>TAccdb</c> (<c>BIGINT</c>, <c>DATETIME2</c>);
/// (2) <c>mixed-order-group-distinct-{accdb,mdb}</c>: cross-type <c>IIf</c>/<c>Switch</c> expressions across
///     <c>ORDER BY ASC/DESC</c> (projected and unprojected), <c>GROUP BY</c>, <c>SELECT DISTINCT</c>,
///     <c>TRANSFORM ... PIVOT</c>, and <c>DMin</c>/<c>DMax</c>;
/// (3) <c>agg-mixed-and-edge-types-{accdb,mdb}</c>: <c>SUM</c>/<c>AVG</c>/<c>MIN</c>/<c>MAX</c>/<c>STDEV</c>/<c>STDEVP</c>/
///     <c>VAR</c>/<c>VARP</c>/<c>COUNT</c>/<c>FIRST</c>/<c>LAST</c> over runtime mixed-VT <c>IIf</c>/<c>Switch</c>,
///     pure bare columns (numeric/empty/all-Null Text, Boolean, Date, Decimal 18,2/18,4/18,10/38,0, Currency, Single,
///     Byte, GUID, Binary, Memo, ACCDB BigInt/DateTime2), expressions, derived tables, <c>MinEmptyText</c>, and
///     <c>MinMaxSpelling</c>;
/// (4) <c>union-types-core-{accdb,mdb}</c>: pairwise <c>UNION</c>/<c>UNION ALL</c> across all non-Decimal scalar types,
///     <c>Single</c>, <c>Date</c>, <c>Binary(4)/(8)</c>, <c>GUID</c>, <c>Memo</c> sizes, <c>Null</c>-first arms &amp;
///     <c>ORDER BY</c>, <c>Yes/No + Null</c>, <c>CSng</c>, mixed <c>UNION</c>/<c>UNION ALL</c>, and ACCDB
///     <c>BigInt</c>/<c>DateTime2</c>;
/// (5) <c>union-types-decimal-{accdb,mdb}</c>: <c>DECIMAL(18,2)/(18,4)/(18,10)/(28,4)</c> pairwise <c>UNION</c> &amp;
///     <c>UNION ALL</c> with every type, rescaling/overflow, derived vs top-level, through both DAO (<c>Type</c>/<c>Size</c>/
///     <c>Properties("Precision"/"Scale")</c>) and ADO (<c>Type</c>/<c>DefinedSize</c>/<c>Precision</c>/<c>NumericScale</c>);
/// (6) <c>union-all-row-failures-{accdb,mdb}</c>: <c>1/0</c> and <c>CLng('bad')</c> failures in arm 1/2, row 0 vs later
///     row, single/multi-column, with/without <c>ORDER BY</c>, mixed <c>UNION</c>/<c>UNION ALL</c>, derived-table
///     <c>UNION ALL</c>, across Snapshot/Dynaset/ForwardOnly, testing <c>MoveNext</c>, <c>Field.Value</c>,
///     <c>MoveLast</c>, <c>MovePrevious</c>, <c>Move</c>, and <c>GetRows</c>.
/// </summary>
public sealed class RQ126OrderAggUnion : ICard
{
    private const string Card = "r-q126-order-agg-union";
    private const string FixturePrefix = "r-q126-order-agg-union";
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";
    private static readonly string[] Refs = ["W-06", "R-SQL-1", "R-EXPR-1"];

    public IEnumerable<Probe> Probes()
    {
        foreach (var (format, version) in new[] { ("accdb", Dao.Version120), ("mdb", Dao.Version40) })
        {
            bool isAccdb = format == "accdb";
            yield return CreateFixture(format, version, isAccdb);
            yield return MixedOrderGroupDistinct(format, isAccdb);
            yield return AggMixedAndEdgeTypes(format, isAccdb);
            yield return UnionTypesCore(format, isAccdb);
            yield return UnionTypesDecimal(format, isAccdb);
            yield return UnionAllRowFailures(format);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 1. Fixture creation (ACCDB dbVersion120 = 128 and Jet 4 MDB dbVersion40 = 64)

    private static Probe CreateFixture(string format, int version, bool isAccdb) =>
        new(Card, "create-order-agg-union-" + format, Refs,
            $"Compact M2-core order/agg/union fixture in {format.ToUpperInvariant()} (dbVersion={version}): " +
            "TAll(5 rows across all Jet/ACE types including numeric/all-Null Text, Binary(4), Binary(8), GUID, Memo), " +
            "TDec(5 rows via ADO DDL: DECIMAL(18,2), (18,4), (18,10), (28,4)), TDec38(3 rows: DAO CreateField(20) 38,0), " +
            "TSpell(24 rows across 7 spelling/empty-text groups), TErr(4 rows for div-by-zero & CLng failures), One(1)" +
            (isAccdb ? ", and ACCDB-only TAccdb(5 rows: BIGINT, DATETIME2)." : "."),
            p =>
            {
                string file = $"{FixturePrefix}-{format}.{format}";
                p.Modules("before-create").Create().Modules("after-create").Get("eng", "Version")
                    .CallBind("db", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
                    .Get("db", "Version");

                PopulateDaoTables(p, isAccdb);

                p.Call("db", "Close").Release("db");

                // ADO DDL for explicit-precision DECIMAL table TDec (identical in ACCDB & Jet 4 MDB)
                p.Create("ADODB.Connection", "cn")
                    .Put("cn", "Provider", A.Str(AceProvider))
                    .GetBind("cnp", "cn", "Properties").Item("cds", "cnp", A.Str("Data Source"))
                    .Put("cds", "Value", A.Out(file)).Release("cds").Release("cnp")
                    .Call("cn", "Open");
                p.Call("cn", "Execute", A.Str(
                    "CREATE TABLE TDec (Id INTEGER CONSTRAINT PK_TDec PRIMARY KEY, " +
                    "D2 DECIMAL(18,2), D4 DECIMAL(18,4), D10 DECIMAL(18,10), D28 DECIMAL(28,4))"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDec (Id, D2, D4, D10, D28) VALUES (1, -5.50, -5.5000, 1.1234567890, 999999999999999999999999.0000)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDec (Id, D2, D4, D10, D28) VALUES (2, 10.25, 10.2500, 2.0000000000, 1.2500)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDec (Id, D2, D4, D10, D28) VALUES (3, 2.00, 2.0005, 0.0000000001, -1.2500)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDec (Id, D2, D4, D10, D28) VALUES (4, 0.00, 0.0000, 0.0000000000, 0.0000)"));
                p.Call("cn", "Execute", A.Str("INSERT INTO TDec (Id, D2, D4, D10, D28) VALUES (5, Null, Null, Null, Null)"));
                p.Call("cn", "Close").Release("cn");

                p.Release("eng").Modules("after-close").Files("after-close", keep: true);
            })
        { CreatesFixture = true };

    private static void PopulateDaoTables(P p, bool isAccdb)
    {
        Exec(p,
            "CREATE TABLE TAll (" +
            "Id LONG CONSTRAINT PK_TAll PRIMARY KEY, " +
            "CByte BYTE, CInt SHORT, CLng LONG, CSng SINGLE, CDbl DOUBLE, CCur CURRENCY, " +
            "CBool YESNO, CDt DATETIME, CTxt TEXT(20), CTxtNum TEXT(20), CTxtNull TEXT(20), " +
            "CMemo MEMO, CBin BINARY(4), CBin8 BINARY(8), CGuid GUID)");

        string[] cols =
        [
            "Id", "CByte", "CInt", "CLng", "CSng", "CDbl", "CCur",
            "CBool", "CDt", "CTxt", "CTxtNum", "CTxtNull", "CMemo", "CBin", "CBin8", "CGuid"
        ];
        Arg[][] rows =
        [
            [
                A.I4(1), A.UI1(1), A.I2(-5), A.I4(-5), A.R4(-5.5f), A.R8(-5.5), A.Cy(-5.5m),
                A.Bool(true), A.Date(new DateTime(2024, 1, 2)), A.Str("10"), A.Str("10.5"), A.Null,
                A.Str("m10"), A.Bytes(0x01, 0x02, 0x03, 0x04), A.Bytes(0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08),
                A.Str("{00000001-0000-0000-0000-000000000001}")
            ],
            [
                A.I4(2), A.UI1(10), A.I2(10), A.I4(10), A.R4(10.25f), A.R8(10.25), A.Cy(10.25m),
                A.Bool(false), A.Date(new DateTime(2024, 6, 15, 12, 0, 0)), A.Str("2"), A.Str("2.25"), A.Null,
                A.Str("m2"), A.Bytes(0x05, 0x06, 0x07, 0x08), A.Bytes(0x05, 0x06, 0x07, 0x08, 0x01, 0x02, 0x03, 0x04),
                A.Str("{00000005-0000-0000-0000-000000000005}")
            ],
            [
                A.I4(3), A.UI1(2), A.I2(2), A.I4(2), A.R4(2.0f), A.R8(2.0), A.Cy(2.0m),
                A.Bool(true), A.Date(0.0), A.Str("abc"), A.Str("-5"), A.Null,
                A.Str("mabc"), A.Bytes(0x01, 0x02, 0x03, 0x00), A.Bytes(0x01, 0x02, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00),
                A.Str("{00000002-0000-0000-0000-000000000002}")
            ],
            [
                A.I4(4), A.UI1(0), A.I2(0), A.I4(0), A.R4(0.0f), A.R8(0.0), A.Cy(0.0m),
                A.Bool(false), A.Date(new DateTime(2024, 1, 1)), A.Str(""), A.Str("0"), A.Null,
                A.Str(""), A.Bytes(0x00, 0x00, 0x00, 0x00), A.Bytes(0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00),
                A.Str("{00000000-0000-0000-0000-000000000000}")
            ],
            [
                A.I4(5), A.Null, A.Null, A.Null, A.Null, A.Null, A.Null,
                A.Bool(false), A.Null, A.Null, A.Null, A.Null,
                A.Null, A.Null, A.Null, A.Null
            ],
        ];
        InsertRows(p, "TAll", cols, rows);

        // Precision-38 Scale-0 Decimal via DAO TableDef.CreateField(20)
        Exec(p, "CREATE TABLE TDec38 (Id LONG CONSTRAINT PK_TDec38 PRIMARY KEY)");
        p.AddDecimalField("TDec38", "N");
        Exec(p, "INSERT INTO TDec38 (Id, N) VALUES (1, 10)");
        Exec(p, "INSERT INTO TDec38 (Id, N) VALUES (2, 20)");
        Exec(p, "INSERT INTO TDec38 (Id, N) VALUES (3, Null)");

        // Spelling & empty-string aggregate table TSpell
        Exec(p, "CREATE TABLE TSpell (Id LONG CONSTRAINT PK_TSpell PRIMARY KEY, Grp LONG, Kind TEXT(8), S TEXT(32))");
        (int Id, int Grp, string Kind, Arg S)[] spellRows =
        [
            // Grp 1: "" mixed with Null, " ", "  ", "a"
            (1,  1, "k1", A.Str("")),
            (2,  1, "k1", A.Null),
            (3,  1, "k1", A.Str(" ")),
            (4,  1, "k2", A.Str("  ")),
            (5,  1, "k2", A.Str("a")),
            // Grp 2: "" is the ONLY non-null value
            (6,  2, "k1", A.Null),
            (7,  2, "k1", A.Str("")),
            (8,  2, "k2", A.Str("")),
            // Grp 3: ASCII case ties (lower -> UPPER -> Title)
            (9,  3, "k1", A.Str("alpha")),
            (10, 3, "k1", A.Str("ALPHA")),
            (11, 3, "k1", A.Str("Alpha")),
            (12, 3, "k2", A.Str("beta")),
            (13, 3, "k2", A.Str("BETA")),
            // Grp 4: ASCII case ties reversed (Title -> lower -> UPPER)
            (14, 4, "k1", A.Str("Beta")),
            (15, 4, "k1", A.Str("beta")),
            (16, 4, "k2", A.Str("Alpha")),
            (17, 4, "k2", A.Str("alpha")),
            // Grp 5: German ß vs ss and ae vs æ
            (18, 5, "k1", A.Str("straße")),
            (19, 5, "k1", A.Str("strasse")),
            (20, 5, "k1", A.Str("STRASSE")),
            (21, 5, "k2", A.Str("ae")),
            (22, 5, "k2", A.Str("æ")),
            // Grp 6: trailing spaces ("a", "a ", "a  ")
            (23, 6, "k1", A.Str("a")),
            (24, 6, "k1", A.Str("a ")),
            (25, 6, "k1", A.Str("a  ")),
            // Grp 7: trailing spaces reversed ("a  ", "a ", "a")
            (26, 7, "k1", A.Str("a  ")),
            (27, 7, "k1", A.Str("a ")),
            (28, 7, "k1", A.Str("a")),
        ];
        InsertRows(p, "TSpell", ["Id", "Grp", "Kind", "S"],
            spellRows.Select(r => new Arg[] { A.I4(r.Id), A.I4(r.Grp), A.Str(r.Kind), r.S }));

        // UNION ALL row-failure table TErr
        Exec(p, "CREATE TABLE TErr (Id LONG CONSTRAINT PK_TErr PRIMARY KEY, Num LONG, Den LONG, Txt TEXT(16), Tag TEXT(8))");
        Exec(p, "INSERT INTO TErr (Id, Num, Den, Txt, Tag) VALUES (1, 10, 2, '100', 'ok1')");
        Exec(p, "INSERT INTO TErr (Id, Num, Den, Txt, Tag) VALUES (2, 20, 0, 'bad', 'err2')");
        Exec(p, "INSERT INTO TErr (Id, Num, Den, Txt, Tag) VALUES (3, 30, 5, '300', 'ok3')");
        Exec(p, "INSERT INTO TErr (Id, Num, Den, Txt, Tag) VALUES (4, 40, 0, 'bad4', 'err4')");

        // Single-row helper table One
        Exec(p, "CREATE TABLE One (Id LONG CONSTRAINT PK_One PRIMARY KEY)");
        Exec(p, "INSERT INTO One (Id) VALUES (1)");

        if (isAccdb)
        {
            Exec(p, "CREATE TABLE TAccdb (Id LONG CONSTRAINT PK_TAccdb PRIMARY KEY, CBig BIGINT, CDt2 DATETIME2)");
            Exec(p, "INSERT INTO TAccdb (Id, CBig, CDt2) VALUES (1, -5, #2024-01-02#)");
            Exec(p, "INSERT INTO TAccdb (Id, CBig, CDt2) VALUES (2, 10, #2024-06-15 12:00:00#)");
            Exec(p, "INSERT INTO TAccdb (Id, CBig, CDt2) VALUES (3, 3000000000, #1899-12-30#)");
            Exec(p, "INSERT INTO TAccdb (Id, CBig, CDt2) VALUES (4, 0, #2024-01-01#)");
            Exec(p, "INSERT INTO TAccdb (Id, CBig, CDt2) VALUES (5, Null, Null)");
        }
    }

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

    // -----------------------------------------------------------------------------------------------
    // 2. Cross-type ORDER BY / GROUP BY / DISTINCT / PIVOT / DMin-DMax (MixedOrderTypes)

    private static Probe MixedOrderGroupDistinct(string format, bool isAccdb) =>
        new(Card, "mixed-order-group-distinct-" + format, Refs,
            $"Cross-type ORDER BY / GROUP BY / DISTINCT / PIVOT / DMin-DMax on {format.ToUpperInvariant()} (MixedOrderTypes): " +
            "mixed-VT IIf/Switch across Null, Byte/Int/Long/Single/Double/Currency/Decimal, Boolean, Date, Text (numeric '10'/'2' " +
            "vs non-numeric 'abc' vs ''), Binary, GUID" + (isAccdb ? ", BigInt, DateTime2" : "") +
            " — checking Field.Type/Size metadata, ASC/DESC order, unprojected ORDER BY, GROUP BY merging (10 vs '10'), " +
            "SELECT DISTINCT dedup, TRANSFORM PIVOT, and DMin/DMax.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                var queries = new List<(string Name, string Sql, bool Meta)>
                {
                    // 1. Long + Text (numeric '10'/'2', non-numeric 'abc', '', Null) — ASC, DESC, unprojected, GROUP BY, DISTINCT
                    ("m01_lng_txt_asc",   "SELECT Id, Switch(Id=1, CLng(10), Id=2, '2', Id=3, 'abc', Id=4, '', Id=5, Null) AS V FROM TAll ORDER BY Switch(Id=1, CLng(10), Id=2, '2', Id=3, 'abc', Id=4, '', Id=5, Null) ASC, Id", true),
                    ("m02_lng_txt_desc",  "SELECT Id, Switch(Id=1, CLng(10), Id=2, '2', Id=3, 'abc', Id=4, '', Id=5, Null) AS V FROM TAll ORDER BY Switch(Id=1, CLng(10), Id=2, '2', Id=3, 'abc', Id=4, '', Id=5, Null) DESC, Id", false),
                    ("m03_lng_txt_unproj","SELECT Id FROM TAll ORDER BY Switch(Id=1, CLng(10), Id=2, '2', Id=3, 'abc', Id=4, '', Id=5, Null) ASC, Id", false),
                    ("m04_lng_txt_tie_g", "SELECT Switch(Id=1, CLng(10), Id=2, '10', Id=3, CLng(2), Id=4, '2', Id=5, Null) AS V, Count(*) AS Cnt, Min(Id) AS MinId FROM TAll GROUP BY Switch(Id=1, CLng(10), Id=2, '10', Id=3, CLng(2), Id=4, '2', Id=5, Null) ORDER BY 1", true),
                    ("m05_lng_txt_tie_d", "SELECT DISTINCT Switch(Id=1, CLng(10), Id=2, '10', Id=3, CLng(2), Id=4, '2', Id=5, Null) AS V FROM TAll ORDER BY 1", true),
                    ("m06_iif_lng_txt",   "SELECT Id, IIf(Id <= 2, CLng, CTxt) AS V FROM TAll ORDER BY IIf(Id <= 2, CLng, CTxt) ASC, Id", true),

                    // 2. Double/Currency/Boolean/Date + Text
                    ("m07_dbl_txt_asc",   "SELECT Id, IIf(Id <= 2, CDbl, CTxt) AS V FROM TAll ORDER BY IIf(Id <= 2, CDbl, CTxt) ASC, Id", true),
                    ("m08_cur_txt_asc",   "SELECT Id, IIf(Id <= 2, CCur, CTxt) AS V FROM TAll ORDER BY IIf(Id <= 2, CCur, CTxt) ASC, Id", true),
                    ("m09_bool_txt_asc",  "SELECT Id, IIf(Id <= 2, CBool, CTxt) AS V FROM TAll ORDER BY IIf(Id <= 2, CBool, CTxt) ASC, Id", true),
                    ("m10_dt_txt_asc",    "SELECT Id, Switch(Id=1, CDt, Id=2, '2024-01-01', Id=3, 'abc', Id=4, '', Id=5, Null) AS V FROM TAll ORDER BY 2 ASC, Id", true),

                    // 3. Decimal mixed with Long, Double, Currency, Boolean, Date, Text (ASC, GROUP BY, DISTINCT)
                    ("m11_dec_lng_asc",   "SELECT TAll.Id, IIf(TAll.Id <= 2, TDec.D4, TAll.CLng) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 2 ASC, TAll.Id", true),
                    ("m12_dec_dbl_asc",   "SELECT TAll.Id, IIf(TAll.Id <= 2, TDec.D4, TAll.CDbl) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 2 ASC, TAll.Id", true),
                    ("m13_dec_cur_asc",   "SELECT TAll.Id, IIf(TAll.Id <= 2, TDec.D4, TAll.CCur) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 2 ASC, TAll.Id", true),
                    ("m14_dec_bool_asc",  "SELECT TAll.Id, IIf(TAll.Id <= 2, TDec.D4, TAll.CBool) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 2 ASC, TAll.Id", true),
                    ("m15_dec_dt_asc",    "SELECT TAll.Id, IIf(TAll.Id <= 2, TDec.D4, TAll.CDt) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 2 ASC, TAll.Id", true),
                    ("m16_dec_txt_asc",   "SELECT TAll.Id, IIf(TAll.Id <= 2, TDec.D4, TAll.CTxt) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 2 ASC, TAll.Id", true),
                    ("m17_dec_lng_grp",   "SELECT IIf(TAll.Id <= 2, TDec.D4, TAll.CLng) AS V, Count(*) AS Cnt FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id GROUP BY IIf(TAll.Id <= 2, TDec.D4, TAll.CLng) ORDER BY 1", true),
                    ("m18_dec_dbl_dist",  "SELECT DISTINCT IIf(TAll.Id = 1, TDec.D4, IIf(TAll.Id = 2, -5.5, TAll.CDbl)) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 1", true),

                    // 4. Date mixed with Long, Double, Currency, Boolean
                    ("m19_dt_lng_asc",    "SELECT Id, IIf(Id <= 2, CDt, CLng) AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m20_dt_dbl_asc",    "SELECT Id, IIf(Id <= 2, CDt, CDbl) AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m21_dt_cur_asc",    "SELECT Id, IIf(Id <= 2, CDt, CCur) AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m22_dt_bool_asc",   "SELECT Id, IIf(Id <= 2, CDt, CBool) AS V FROM TAll ORDER BY 2 ASC, Id", true),

                    // 5. Boolean mixed with Long, Double, Currency + Null/Empty/""/0/False
                    ("m23_bool_lng_asc",  "SELECT Id, IIf(Id <= 2, CBool, CLng) AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m24_bool_lng_grp",  "SELECT IIf(Id = 1, True, IIf(Id = 2, -1, IIf(Id = 3, False, 0))) AS V, Count(*) AS Cnt FROM TAll GROUP BY IIf(Id = 1, True, IIf(Id = 2, -1, IIf(Id = 3, False, 0))) ORDER BY 1", true),
                    ("m25_null_emp_0_f",  "SELECT Id, Switch(Id=1, Null, Id=2, '', Id=3, 0, Id=4, False, Id=5, '0') AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m26_num_ladder",    "SELECT TAll.Id, Switch(TAll.Id=1, TAll.CByte, TAll.Id=2, TAll.CInt, TAll.Id=3, TAll.CSng, TAll.Id=4, TAll.CCur, TAll.Id=5, TDec.D4) AS V FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id ORDER BY 2 ASC, TAll.Id", true),

                    // 6. Binary & GUID mixed with Long, Text, each other, Null
                    ("m27_bin_lng_asc",   "SELECT Id, IIf(Id <= 2, CBin, CLng) AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m28_bin_txt_asc",   "SELECT Id, IIf(Id <= 2, CBin, CTxt) AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m29_bin_guid_asc",  "SELECT Id, IIf(Id <= 2, CBin, CGuid) AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m30_guid_lng_asc",  "SELECT Id, IIf(Id <= 2, CGuid, CLng) AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m31_guid_txt_asc",  "SELECT Id, IIf(Id <= 2, CGuid, CTxt) AS V FROM TAll ORDER BY 2 ASC, Id", true),
                    ("m32_bin_lng_grp",   "SELECT IIf(Id <= 2, CBin, CLng) AS V, Count(*) AS Cnt FROM TAll GROUP BY IIf(Id <= 2, CBin, CLng)", true),
                    ("m33_guid_txt_grp",  "SELECT IIf(Id <= 2, CGuid, CTxt) AS V, Count(*) AS Cnt FROM TAll GROUP BY IIf(Id <= 2, CGuid, CTxt)", true),

                    // 7. TRANSFORM ... PIVOT over mixed heading types (Double+Text, Currency+Text, Date+Text, Bool+Text, Decimal+Text)
                    ("m34_piv_dbl_txt",   "TRANSFORM Count(Id) SELECT 1 AS K FROM TAll GROUP BY 1 PIVOT IIf(Id <= 2, CDbl, CTxt)", true),
                    ("m35_piv_cur_txt",   "TRANSFORM Count(Id) SELECT 1 AS K FROM TAll GROUP BY 1 PIVOT IIf(Id <= 2, CCur, CTxt)", true),
                    ("m36_piv_dt_txt",    "TRANSFORM Count(Id) SELECT 1 AS K FROM TAll GROUP BY 1 PIVOT IIf(Id <= 2, CDt, CTxt)", true),
                    ("m37_piv_bool_txt",  "TRANSFORM Count(Id) SELECT 1 AS K FROM TAll GROUP BY 1 PIVOT IIf(Id <= 2, CBool, CTxt)", true),
                    ("m38_piv_dec_txt",   "TRANSFORM Count(TAll.Id) SELECT 1 AS K FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id GROUP BY 1 PIVOT IIf(TAll.Id <= 2, TDec.D4, TAll.CTxt)", true),

                    // 8. DomainEvaluator DMin / DMax over mixed-type expressions
                    ("m39_dmin_mix",      "SELECT DMin(\"IIf(Id<=2, CLng, CTxt)\", \"TAll\") AS Mn, DMax(\"IIf(Id<=2, CLng, CTxt)\", \"TAll\") AS Mx FROM One", true),
                    ("m40_dmin_dec_lng",  "SELECT DMin(\"D4\", \"TDec\") AS Mn, DMax(\"D4\", \"TDec\") AS Mx FROM One", true),
                };

                if (isAccdb)
                {
                    queries.AddRange(
                    [
                        ("m41_big_lng_asc",  "SELECT TAll.Id, IIf(TAll.Id <= 2, TAccdb.CBig, TAll.CLng) AS V FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id ORDER BY 2 ASC, TAll.Id", true),
                        ("m42_big_dbl_asc",  "SELECT TAll.Id, IIf(TAll.Id <= 2, TAccdb.CBig, TAll.CDbl) AS V FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id ORDER BY 2 ASC, TAll.Id", true),
                        ("m43_big_cur_asc",  "SELECT TAll.Id, IIf(TAll.Id <= 2, TAccdb.CBig, TAll.CCur) AS V FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id ORDER BY 2 ASC, TAll.Id", true),
                        ("m44_big_dec_asc",  "SELECT TDec.Id, IIf(TDec.Id <= 2, TAccdb.CBig, TDec.D4) AS V FROM TDec INNER JOIN TAccdb ON TDec.Id = TAccdb.Id ORDER BY 2 ASC, TDec.Id", true),
                        ("m45_big_txt_asc",  "SELECT TAll.Id, IIf(TAll.Id <= 2, TAccdb.CBig, TAll.CTxt) AS V FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id ORDER BY 2 ASC, TAll.Id", true),
                        ("m46_big_dt_asc",   "SELECT TAll.Id, IIf(TAll.Id <= 2, TAccdb.CBig, TAll.CDt) AS V FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id ORDER BY 2 ASC, TAll.Id", true),
                        ("m47_dt2_dt_asc",   "SELECT TAll.Id, IIf(TAll.Id <= 2, TAccdb.CDt2, TAll.CDt) AS V FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id ORDER BY 2 ASC, TAll.Id", true),
                        ("m48_dt2_txt_asc",  "SELECT TAll.Id, IIf(TAll.Id <= 2, TAccdb.CDt2, TAll.CTxt) AS V FROM TAll INNER JOIN TAccdb ON TAll.Id = TAccdb.Id ORDER BY 2 ASC, TAll.Id", true),
                    ]);
                }

                foreach (var (name, sql, meta) in queries)
                    Query(p, name, sql, Dao.OpenSnapshot, readMeta: meta, checkErrors: true);

                p.FinishLite("db").Release("db").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 3. Runtime mixed-VT & edge-type aggregates + MinEmptyText + MinMaxSpelling

    private static Probe AggMixedAndEdgeTypes(string format, bool isAccdb) =>
        new(Card, "agg-mixed-and-edge-types-" + format, Refs,
            $"Runtime mixed-VT & edge-type aggregates, MinEmptyText, and MinMaxSpelling on {format.ToUpperInvariant()}: " +
            "SUM/AVG/MIN/MAX/STDEV/STDEVP/VAR/VARP/COUNT/FIRST/LAST over mixed-VT IIf/Switch (Long/Double/Currency/Decimal/" +
            "Boolean/Date/numeric-Text/non-numeric-Text/empty-Text/Null/Binary/GUID), pure bare columns (CTxtNum, CTxtNull, " +
            "empty Text, Boolean, Date, Decimal 18,2/18,4/18,10/38,0, Currency, Single, Byte, GUID, Binary, Memo" +
            (isAccdb ? ", BigInt, DateTime2" : "") + "), expression & derived-table aggregates, and TSpell MinEmptyText/" +
            "MinMaxSpelling (ungrouped, grouped, expression, derived, crosstab).",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                var queries = new List<(string Name, string Sql, bool DecMeta)>
                {
                    // --- Part A: Runtime mixed-VT IIf / Switch aggregates ---
                    ("a01_mix_ld_all",    "SELECT Sum(IIf(Id<=2, CLng, CDbl)) AS S, Avg(IIf(Id<=2, CLng, CDbl)) AS A, Min(IIf(Id<=2, CLng, CDbl)) AS Mn, Max(IIf(Id<=2, CLng, CDbl)) AS Mx, StDev(IIf(Id<=2, CLng, CDbl)) AS Sd, StDevP(IIf(Id<=2, CLng, CDbl)) AS Sdp, Var(IIf(Id<=2, CLng, CDbl)) AS Vr, VarP(IIf(Id<=2, CLng, CDbl)) AS Vrp, Count(IIf(Id<=2, CLng, CDbl)) AS C, First(IIf(Id<=2, CLng, CDbl)) AS F, Last(IIf(Id<=2, CLng, CDbl)) AS L FROM TAll", false),
                    ("a02_mix_lc_all",    "SELECT Sum(IIf(Id<=2, CLng, CCur)) AS S, Avg(IIf(Id<=2, CLng, CCur)) AS A, Min(IIf(Id<=2, CLng, CCur)) AS Mn, Max(IIf(Id<=2, CLng, CCur)) AS Mx, StDev(IIf(Id<=2, CLng, CCur)) AS Sd, Var(IIf(Id<=2, CLng, CCur)) AS Vr, First(IIf(Id<=2, CLng, CCur)) AS F, Last(IIf(Id<=2, CLng, CCur)) AS L FROM TAll", false),
                    ("a03_mix_cd_all",    "SELECT Sum(IIf(Id<=2, CCur, CDbl)) AS S, Avg(IIf(Id<=2, CCur, CDbl)) AS A, Min(IIf(Id<=2, CCur, CDbl)) AS Mn, Max(IIf(Id<=2, CCur, CDbl)) AS Mx, StDev(IIf(Id<=2, CCur, CDbl)) AS Sd, Var(IIf(Id<=2, CCur, CDbl)) AS Vr FROM TAll", false),
                    ("a04_mix_c_numt",    "SELECT Sum(IIf(Id<=2, CCur, '12.5')) AS S, Avg(IIf(Id<=2, CCur, '12.5')) AS A, StDev(IIf(Id<=2, CCur, '12.5')) AS Sd, Min(IIf(Id<=2, CCur, '12.5')) AS Mn, Max(IIf(Id<=2, CCur, '12.5')) AS Mx FROM TAll", false),
                    ("a05_mix_c_badt",    "SELECT Sum(IIf(Id<=2, CCur, 'abc')) AS S FROM TAll", false),
                    ("a06_mix_dec_l",     "SELECT Sum(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS S, Avg(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS A, StDev(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS Sd, Min(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS Mn, Max(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS Mx, First(IIf(TAll.Id<=2, TDec.D4, TAll.CLng)) AS F FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id", true),
                    ("a07_mix_dec_d",     "SELECT Sum(IIf(TAll.Id<=2, TDec.D4, TAll.CDbl)) AS S, Avg(IIf(TAll.Id<=2, TDec.D4, TAll.CDbl)) AS A, StDev(IIf(TAll.Id<=2, TDec.D4, TAll.CDbl)) AS Sd, Min(IIf(TAll.Id<=2, TDec.D4, TAll.CDbl)) AS Mn FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id", true),
                    ("a08_mix_dec_c",     "SELECT Sum(IIf(TAll.Id<=2, TDec.D4, TAll.CCur)) AS S, Avg(IIf(TAll.Id<=2, TDec.D4, TAll.CCur)) AS A, StDev(IIf(TAll.Id<=2, TDec.D4, TAll.CCur)) AS Sd FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id", true),
                    ("a09_mix_dec_t",     "SELECT Sum(IIf(TAll.Id<=2, TDec.D4, '12.5')) AS S, Avg(IIf(TAll.Id<=2, TDec.D4, '12.5')) AS A FROM TAll INNER JOIN TDec ON TAll.Id = TDec.Id", true),
                    ("a10_mix_lb_all",    "SELECT Sum(IIf(Id<=2, CLng, CBool)) AS S, Avg(IIf(Id<=2, CLng, CBool)) AS A, StDev(IIf(Id<=2, CLng, CBool)) AS Sd, Min(IIf(Id<=2, CLng, CBool)) AS Mn, Max(IIf(Id<=2, CLng, CBool)) AS Mx FROM TAll", false),
                    ("a11_mix_ldt_all",   "SELECT Sum(IIf(Id<=2, CLng, CDt)) AS S, Avg(IIf(Id<=2, CLng, CDt)) AS A, StDev(IIf(Id<=2, CLng, CDt)) AS Sd, Min(IIf(Id<=2, CLng, CDt)) AS Mn, Max(IIf(Id<=2, CLng, CDt)) AS Mx FROM TAll", false),
                    ("a12_mix_l_numt",    "SELECT Sum(IIf(Id<=2, CLng, '12.5')) AS S, Avg(IIf(Id<=2, CLng, '12.5')) AS A, StDev(IIf(Id<=2, CLng, '12.5')) AS Sd, Var(IIf(Id<=2, CLng, '12.5')) AS Vr, Min(IIf(Id<=2, CLng, '12.5')) AS Mn, Max(IIf(Id<=2, CLng, '12.5')) AS Mx FROM TAll", false),
                    ("a13_mix_l_badt_s",  "SELECT Sum(IIf(Id<=2, CLng, 'abc')) AS S FROM TAll", false),
                    ("a14_mix_l_badt_a",  "SELECT Avg(IIf(Id<=2, CLng, 'abc')) AS A FROM TAll", false),
                    ("a15_mix_l_badt_sd", "SELECT StDev(IIf(Id<=2, CLng, 'abc')) AS Sd FROM TAll", false),
                    ("a16_mix_l_badt_mn", "SELECT Min(IIf(Id<=2, CLng, 'abc')) AS Mn, Max(IIf(Id<=2, CLng, 'abc')) AS Mx FROM TAll", false),
                    ("a17_mix_l_empt_s",  "SELECT Sum(IIf(Id<=2, CLng, '')) AS S FROM TAll", false),
                    ("a18_mix_l_null",    "SELECT Sum(IIf(Id<=2, CLng, Null)) AS S, Avg(IIf(Id<=2, CLng, Null)) AS A, Min(IIf(Id<=2, CLng, Null)) AS Mn, Max(IIf(Id<=2, CLng, Null)) AS Mx, StDev(IIf(Id<=2, CLng, Null)) AS Sd, First(IIf(Id<=2, CLng, Null)) AS F, Last(IIf(Id<=2, CLng, Null)) AS L FROM TAll", false),
                    ("a19_sw_multi_num",  "SELECT Sum(Switch(Id=1, CLng, Id=2, CDbl, Id=3, CCur, Id=4, CBool, Id=5, Null)) AS S, Avg(Switch(Id=1, CLng, Id=2, CDbl, Id=3, CCur, Id=4, CBool, Id=5, Null)) AS A, StDev(Switch(Id=1, CLng, Id=2, CDbl, Id=3, CCur, Id=4, CBool, Id=5, Null)) AS Sd, Min(Switch(Id=1, CLng, Id=2, CDbl, Id=3, CCur, Id=4, CBool, Id=5, Null)) AS Mn, Max(Switch(Id=1, CLng, Id=2, CDbl, Id=3, CCur, Id=4, CBool, Id=5, Null)) AS Mx FROM TAll", false),
                    ("a20_sw_num_t_dt",   "SELECT Sum(Switch(Id=1, CLng, Id=2, '12.5', Id=3, CDt, Id=4, CBool, Id=5, Null)) AS S, Avg(Switch(Id=1, CLng, Id=2, '12.5', Id=3, CDt, Id=4, CBool, Id=5, Null)) AS A, Min(Switch(Id=1, CLng, Id=2, '12.5', Id=3, CDt, Id=4, CBool, Id=5, Null)) AS Mn FROM TAll", false),
                    ("a21_mix_l_bin_s",   "SELECT Sum(IIf(Id<=2, CLng, CBin)) AS S FROM TAll", false),
                    ("a22_mix_l_bin_mn",  "SELECT Min(IIf(Id<=2, CLng, CBin)) AS Mn, Max(IIf(Id<=2, CLng, CBin)) AS Mx, First(IIf(Id<=2, CLng, CBin)) AS F, Last(IIf(Id<=2, CLng, CBin)) AS L FROM TAll", false),
                    ("a23_mix_l_guid_s",  "SELECT Sum(IIf(Id<=2, CLng, CGuid)) AS S FROM TAll", false),
                    ("a24_mix_l_guid_mn", "SELECT Min(IIf(Id<=2, CLng, CGuid)) AS Mn, Max(IIf(Id<=2, CLng, CGuid)) AS Mx, First(IIf(Id<=2, CLng, CGuid)) AS F, Last(IIf(Id<=2, CLng, CGuid)) AS L FROM TAll", false),

                    // --- Part B: Pure bare-column & edge-type aggregates ---
                    ("a25_txtnum_sum",    "SELECT Sum(CTxtNum) AS S, Avg(CTxtNum) AS A FROM TAll", false),
                    ("a26_txtnum_stat",   "SELECT StDev(CTxtNum) AS Sd, StDevP(CTxtNum) AS Sdp, Var(CTxtNum) AS Vr, VarP(CTxtNum) AS Vrp, Min(CTxtNum) AS Mn, Max(CTxtNum) AS Mx, Count(CTxtNum) AS C, First(CTxtNum) AS F, Last(CTxtNum) AS L FROM TAll", false),
                    ("a27_txtnull_sum",   "SELECT Sum(CTxtNull) AS S, Avg(CTxtNull) AS A, StDev(CTxtNull) AS Sd, Var(CTxtNull) AS Vr, Min(CTxtNull) AS Mn, Max(CTxtNull) AS Mx, Count(CTxtNull) AS C FROM TAll", false),
                    ("a28_txtempty_sum",  "SELECT Sum(CTxtNum) AS S, Avg(CTxtNum) AS A, StDev(CTxtNum) AS Sd, Min(CTxtNum) AS Mn, Max(CTxtNum) AS Mx FROM TAll WHERE Id = 99", false),
                    ("a29_bool_all",      "SELECT Sum(CBool) AS S, Avg(CBool) AS A, Min(CBool) AS Mn, Max(CBool) AS Mx, StDev(CBool) AS Sd, StDevP(CBool) AS Sdp, Var(CBool) AS Vr, VarP(CBool) AS Vrp, Count(CBool) AS C, First(CBool) AS F, Last(CBool) AS L FROM TAll", false),
                    ("a30_dt_all",        "SELECT Sum(CDt) AS S, Avg(CDt) AS A, Min(CDt) AS Mn, Max(CDt) AS Mx, StDev(CDt) AS Sd, StDevP(CDt) AS Sdp, Var(CDt) AS Vr, VarP(CDt) AS Vrp, Count(CDt) AS C, First(CDt) AS F, Last(CDt) AS L FROM TAll", false),
                    ("a31_byte_all",      "SELECT Sum(CByte) AS S, Avg(CByte) AS A, Min(CByte) AS Mn, Max(CByte) AS Mx, StDev(CByte) AS Sd, StDevP(CByte) AS Sdp, Var(CByte) AS Vr, VarP(CByte) AS Vrp, Count(CByte) AS C, First(CByte) AS F, Last(CByte) AS L FROM TAll", false),
                    ("a32_sng_all",       "SELECT Sum(CSng) AS S, Avg(CSng) AS A, Min(CSng) AS Mn, Max(CSng) AS Mx, StDev(CSng) AS Sd, StDevP(CSng) AS Sdp, Var(CSng) AS Vr, VarP(CSng) AS Vrp, Count(CSng) AS C, First(CSng) AS F, Last(CSng) AS L FROM TAll", false),
                    ("a33_cur_all",       "SELECT Sum(CCur) AS S, Avg(CCur) AS A, Min(CCur) AS Mn, Max(CCur) AS Mx, StDev(CCur) AS Sd, StDevP(CCur) AS Sdp, Var(CCur) AS Vr, VarP(CCur) AS Vrp, Count(CCur) AS C, First(CCur) AS F, Last(CCur) AS L FROM TAll", false),
                    ("a34_d2_all",        "SELECT Sum(D2) AS S, Avg(D2) AS A, Min(D2) AS Mn, Max(D2) AS Mx, StDev(D2) AS Sd, StDevP(D2) AS Sdp, Var(D2) AS Vr, VarP(D2) AS Vrp, Count(D2) AS C, First(D2) AS F, Last(D2) AS L FROM TDec", true),
                    ("a35_d10_all",       "SELECT Sum(D10) AS S, Avg(D10) AS A, Min(D10) AS Mn, Max(D10) AS Mx, StDev(D10) AS Sd, StDevP(D10) AS Sdp, Var(D10) AS Vr, VarP(D10) AS Vrp, Count(D10) AS C, First(D10) AS F, Last(D10) AS L FROM TDec", true),
                    ("a36_guid_ok",       "SELECT Min(CGuid) AS Mn, Max(CGuid) AS Mx, Count(CGuid) AS C, First(CGuid) AS F, Last(CGuid) AS L FROM TAll", false),
                    ("a37_guid_sum",      "SELECT Sum(CGuid) AS S FROM TAll", false),
                    ("a38_bin_ok",        "SELECT Min(CBin) AS Mn, Max(CBin) AS Mx, Count(CBin) AS C, First(CBin) AS F, Last(CBin) AS L FROM TAll", false),
                    ("a39_bin_sum",       "SELECT Sum(CBin) AS S FROM TAll", false),
                    ("a40_memo_ok",       "SELECT Count(CMemo) AS C, First(CMemo) AS F, Last(CMemo) AS L FROM TAll", false),
                    ("a41_memo_min",      "SELECT Min(CMemo) AS Mn FROM TAll", false),

                    // Precision-38 Scale-0 Decimal (TDec38): isolated MIN/MAX, Null-only row, mixed Null+non-null
                    ("a42_d38_min_nn",    "SELECT Min(N) AS Mn FROM TDec38 WHERE Id <= 2", true),
                    ("a43_d38_max_nn",    "SELECT Max(N) AS Mx FROM TDec38 WHERE Id <= 2", true),
                    ("a44_d38_sum_nl",    "SELECT Sum(N) AS S, Min(N) AS Mn, Max(N) AS Mx, Count(N) AS C FROM TDec38 WHERE Id = 3", true),
                    ("a45_d38_min_all",   "SELECT Min(N) AS Mn, Max(N) AS Mx FROM TDec38", true),
                    ("a46_d38_cnt_fl",    "SELECT Count(N) AS C, First(N) AS F, Last(N) AS L FROM TDec38 WHERE Id <= 2", true),

                    // Expression & derived-table aggregates
                    ("a47_expr_ops",      "SELECT First(CLng+1) AS F1, Last(CLng+1) AS L1, StDev(CLng+1) AS Sd1, Var(CLng+1) AS Vr1, Avg(CCur+1) AS Ac, Min(CCur+1) AS Mnc, First(CTxt & '') AS Ft, Last(CTxt & '') AS Lt FROM TAll", false),
                    ("a48_expr_dec_dt",   "SELECT Sum(D4+1) AS Sd4, Avg(D4+1) AS Ad4, StDev(D4+1) AS St4, Min(D4+1) AS Mnd4, Max(D4+1) AS Mxd4 FROM TDec", true),
                    ("a49_expr_dt_bool",  "SELECT Min(CDt+1) AS Mndt, Max(CDt+1) AS Mxdt, Sum(Not CBool) AS Sb, Min(Not CBool) AS Mnb, First(Not CBool) AS Fb FROM TAll", false),
                    ("a50_der_scalar",    "SELECT Sum(d.CByte) AS Sb, Avg(d.CInt) AS Ai, StDev(d.CSng) AS Sds, Min(d.CBool) AS Mnb, First(d.CDt) AS Fdt, Last(d.CTxt) AS Lt, Min(d.CBin) AS Mnbin, Max(d.CGuid) AS Mxg, Sum(d.E) AS Se, Min(d.E) AS Mne, First(d.E) AS Fe FROM (SELECT CByte, CInt, CSng, CBool, CDt, CTxt, CBin, CGuid, CLng + 1 AS E FROM TAll) AS d", false),
                    ("a51_der_dec",       "SELECT Sum(d.D4) AS S, Avg(d.D4) AS A, Min(d.D4) AS Mn, Max(d.D4) AS Mx, StDev(d.D4) AS Sd, First(d.D4) AS F, Last(d.D4) AS L FROM (SELECT D4 FROM TDec) AS d", true),

                    // --- Part C: MinEmptyText & MinMaxSpelling (TSpell) ---
                    ("a52_sp_grp1_ungr",  "SELECT Min(S) AS Mn, Max(S) AS Mx FROM TSpell WHERE Grp = 1", false),
                    ("a53_sp_grp2_ungr",  "SELECT Min(S) AS Mn, Max(S) AS Mx FROM TSpell WHERE Grp = 2", false),
                    ("a54_sp_grp3_ungr",  "SELECT Min(S) AS Mn, Max(S) AS Mx FROM TSpell WHERE Grp = 3", false),
                    ("a55_sp_grp4_ungr",  "SELECT Min(S) AS Mn, Max(S) AS Mx FROM TSpell WHERE Grp = 4", false),
                    ("a56_sp_grp5_ungr",  "SELECT Min(S) AS Mn, Max(S) AS Mx FROM TSpell WHERE Grp = 5", false),
                    ("a57_sp_grp6_ungr",  "SELECT Min(S) AS Mn, Max(S) AS Mx FROM TSpell WHERE Grp = 6", false),
                    ("a58_sp_grp7_ungr",  "SELECT Min(S) AS Mn, Max(S) AS Mx FROM TSpell WHERE Grp = 7", false),
                    ("a59_sp_grouped",    "SELECT Grp, Min(S) AS Mn, Max(S) AS Mx FROM TSpell GROUP BY Grp ORDER BY Grp", false),
                    ("a60_sp_expr_ungr",  "SELECT Min(S & '') AS Mn, Max(S & '') AS Mx FROM TSpell WHERE Grp = 2", false),
                    ("a61_sp_expr_grp",   "SELECT Grp, Min(S & '') AS Mn, Max(S & '') AS Mx FROM TSpell WHERE Grp IN (1, 2, 3, 5, 6) GROUP BY Grp ORDER BY Grp", false),
                    ("a62_sp_der_grp",    "SELECT d.Grp, Min(d.S) AS Mn, Max(d.S) AS Mx FROM (SELECT Grp, S FROM TSpell) AS d GROUP BY d.Grp ORDER BY d.Grp", false),
                    ("a63_sp_xtab",       "TRANSFORM Min(S) SELECT Grp FROM TSpell WHERE Grp IN (1, 2, 3) GROUP BY Grp PIVOT Kind", false),
                };

                if (isAccdb)
                {
                    queries.AddRange(
                    [
                        ("a64_big_all",    "SELECT Sum(CBig) AS S, Avg(CBig) AS A, Min(CBig) AS Mn, Max(CBig) AS Mx, StDev(CBig) AS Sd, StDevP(CBig) AS Sdp, Var(CBig) AS Vr, VarP(CBig) AS Vrp, Count(CBig) AS C, First(CBig) AS F, Last(CBig) AS L FROM TAccdb", false),
                        ("a65_dt2_ok",     "SELECT Min(CDt2) AS Mn, Max(CDt2) AS Mx, Count(CDt2) AS C, First(CDt2) AS F, Last(CDt2) AS L FROM TAccdb", false),
                        ("a66_dt2_sum",    "SELECT Sum(CDt2) AS S FROM TAccdb", false),
                        ("a67_der_big",    "SELECT Sum(d.CBig) AS S, Avg(d.CBig) AS A, Min(d.CBig) AS Mn, Max(d.CBig) AS Mx, First(d.CBig) AS F, Min(d.CDt2) AS Mndt2 FROM (SELECT CBig, CDt2 FROM TAccdb) AS d", false),
                    ]);
                }

                foreach (var (name, sql, decMeta) in queries)
                    Query(p, name, sql, Dao.OpenSnapshot, readMeta: true, readDecProps: decMeta, checkErrors: true, moveFirstBeforeMeta: true);

                p.FinishLite("db").Release("db").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 4. UNION arm-type matrix (non-Decimal core, Null-first, Memo, Yes/No, Binary, GUID, ACCDB BigInt/DateTime2)

    private static Probe UnionTypesCore(string format, bool isAccdb) =>
        new(Card, "union-types-core-" + format, Refs,
            $"Pairwise UNION & UNION ALL arm-type matrix on {format.ToUpperInvariant()} (non-Decimal core): " +
            "Single with YesNo/Byte/Int/Currency/Date; Date with YesNo/Byte/Int/Single/Currency/Binary/GUID; " +
            "Binary(4) with Binary(4)/(8)/Long/Text/Memo/GUID; GUID with GUID/Long/Text/Memo; Memo Field.Size matrix; " +
            "Null-first UNION & UNION ALL across Byte/Int/Single/Memo/Binary/GUID + ORDER BY on Null-first non-text distinct UNION; " +
            "YesNo + Null DESC/multi-col/TOP/mixed; CSng expression arm; mixed UNION/UNION ALL; non-numeric Text/Date conversions" +
            (isAccdb ? "; plus ACCDB BigInt & DateTime2 pairwise matrix." : "."),
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                var queries = new List<(string Name, string Sql)>
                {
                    // Single paired with unrecorded types (UNION ALL & UNION)
                    ("u01_sng_bool_a",  "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CBool FROM TAll WHERE Id <= 2"),
                    ("u02_sng_byte_a",  "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CByte FROM TAll WHERE Id <= 2"),
                    ("u03_sng_int_a",   "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CInt FROM TAll WHERE Id <= 2"),
                    ("u04_sng_cur_a",   "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CCur FROM TAll WHERE Id <= 2"),
                    ("u05_cur_sng_a",   "SELECT CCur AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CSng FROM TAll WHERE Id <= 2"),
                    ("u06_sng_dt_a",    "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CDt FROM TAll WHERE Id <= 2"),
                    ("u07_sng_cur_u",   "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION SELECT CCur FROM TAll WHERE Id <= 2"),

                    // Date paired with unrecorded types
                    ("u08_dt_bool_a",   "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CBool FROM TAll WHERE Id <= 2"),
                    ("u09_dt_byte_a",   "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CByte FROM TAll WHERE Id <= 2"),
                    ("u10_dt_int_a",    "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CInt FROM TAll WHERE Id <= 2"),
                    ("u11_dt_cur_a",    "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CCur FROM TAll WHERE Id <= 2"),
                    ("u12_dt_txt_bad",  "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 3"),
                    ("u13_dt_bin_a",    "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CBin FROM TAll WHERE Id <= 2"),
                    ("u14_dt_guid_a",   "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CGuid FROM TAll WHERE Id <= 2"),

                    // Binary & GUID pairs (UNION ALL & UNION)
                    ("u15_bin4_bin4_u", "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION SELECT CBin FROM TAll WHERE Id <= 3"),
                    ("u16_bin4_bin8_a", "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CBin8 FROM TAll WHERE Id <= 2"),
                    ("u17_bin4_bin8_u", "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION SELECT CBin8 FROM TAll WHERE Id <= 2"),
                    ("u18_bin_lng_a",   "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2"),
                    ("u19_bin_txt_a",   "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 2"),
                    ("u20_bin_memo_a",  "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("u21_bin_guid_a",  "SELECT CBin AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CGuid FROM TAll WHERE Id <= 2"),
                    ("u22_guid_guid_u", "SELECT CGuid AS X FROM TAll WHERE Id <= 2 UNION SELECT CGuid FROM TAll WHERE Id <= 3"),
                    ("u23_guid_lng_a",  "SELECT CGuid AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2"),
                    ("u24_guid_txt_a",  "SELECT CGuid AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 2"),
                    ("u25_guid_memo_a", "SELECT CGuid AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),

                    // Memo Field.Size matrix (UNION ALL vs UNION)
                    ("u26_byte_memo_a", "SELECT CByte AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("u27_int_memo_a",  "SELECT CInt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("u28_sng_memo_a",  "SELECT CSng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("u29_dbl_memo_a",  "SELECT CDbl AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("u30_cur_memo_a",  "SELECT CCur AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("u31_dt_memo_a",   "SELECT CDt AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("u32_memo_lng_a",  "SELECT CMemo AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2"),
                    ("u33_dbl_memo_u",  "SELECT CDbl AS X FROM TAll WHERE Id <= 2 UNION SELECT CMemo FROM TAll WHERE Id <= 2"),

                    // Null-first UNION ALL & distinct UNION across unrecorded types + ORDER BY on Null-first
                    ("u34_nl_byte_a",   "SELECT Null AS X FROM One UNION ALL SELECT CByte FROM TAll WHERE Id <= 2"),
                    ("u35_nl_int_a",    "SELECT Null AS X FROM One UNION ALL SELECT CInt FROM TAll WHERE Id <= 2"),
                    ("u36_nl_sng_a",    "SELECT Null AS X FROM One UNION ALL SELECT CSng FROM TAll WHERE Id <= 2"),
                    ("u37_nl_memo_a",   "SELECT Null AS X FROM One UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("u38_nl_bin_u",    "SELECT Null AS X FROM One UNION SELECT CBin FROM TAll WHERE Id <= 2"),
                    ("u39_nl_guid_u",   "SELECT Null AS X FROM One UNION SELECT CGuid FROM TAll WHERE Id <= 2"),
                    ("u40_nl_byte_u",   "SELECT Null AS X FROM One UNION SELECT CByte FROM TAll WHERE Id <= 2"),
                    ("u41_nl_int_u",    "SELECT Null AS X FROM One UNION SELECT CInt FROM TAll WHERE Id <= 2"),
                    ("u42_nl_sng_u",    "SELECT Null AS X FROM One UNION SELECT CSng FROM TAll WHERE Id <= 2"),
                    ("u43_nl_memo_u",   "SELECT Null AS X FROM One UNION SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("u44_nl_lng_ord",  "SELECT Null AS X FROM One UNION SELECT CLng FROM TAll WHERE Id <= 3 ORDER BY 1 ASC"),
                    ("u45_nl_lng_ordd", "SELECT Null AS X FROM One UNION SELECT CLng FROM TAll WHERE Id <= 3 ORDER BY 1 DESC"),
                    ("u46_nl_dbl_ord",  "SELECT Null AS X FROM One UNION SELECT CDbl FROM TAll WHERE Id <= 3 ORDER BY 1 ASC"),
                    ("u47_nl_cur_ord",  "SELECT Null AS X FROM One UNION SELECT CCur FROM TAll WHERE Id <= 3 ORDER BY 1 ASC"),
                    ("u48_nl_dt_ord",   "SELECT Null AS X FROM One UNION SELECT CDt FROM TAll WHERE Id <= 3 ORDER BY 1 ASC"),

                    // Yes/No + Null ordered & mixed shapes
                    ("u49_yn_nl_desc",  "SELECT CBool AS X FROM TAll WHERE Id <= 2 UNION SELECT Null FROM One ORDER BY 1 DESC"),
                    ("u50_yn_nl_2col",  "SELECT CBool AS X, Id AS K FROM TAll WHERE Id <= 2 UNION SELECT Null, 99 FROM One ORDER BY 1, 2"),
                    ("u51_yn_nl_top1",  "SELECT TOP 1 CBool AS X FROM TAll WHERE Id <= 2 UNION SELECT Null FROM One ORDER BY 1 ASC"),
                    ("u52_yn_nl_mix",   "SELECT CBool AS X FROM TAll WHERE Id <= 2 UNION SELECT Null FROM One UNION ALL SELECT CBool FROM TAll WHERE Id = 1"),
                    ("u53_all_nl_mix",  "SELECT Null AS X FROM One UNION SELECT Null FROM One UNION ALL SELECT Null FROM One"),

                    // CSng expression arm & conversions (Long + non-numeric Text, YesNo + Int)
                    ("u54_csng_lng_a",  "SELECT CSng(CLng) AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2"),
                    ("u55_csng_cur_a",  "SELECT CSng(CLng) AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CCur FROM TAll WHERE Id <= 2"),
                    ("u56_csng_txt_a",  "SELECT CSng(CLng) AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 2"),
                    ("u57_csng_nl_a",   "SELECT CSng(CLng) AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT Null FROM One"),
                    ("u58_lng_badtxt",  "SELECT CLng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 3"),
                    ("u59_bool_int_a",  "SELECT CBool AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT CInt FROM TAll WHERE Id <= 2"),
                };

                if (isAccdb)
                {
                    queries.AddRange(
                    [
                        // ACCDB BigInt pairwise matrix
                        ("u60_big_byte_a",  "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CByte FROM TAll WHERE Id <= 2"),
                        ("u61_big_int_a",   "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CInt FROM TAll WHERE Id <= 2"),
                        ("u62_big_lng_a",   "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2"),
                        ("u63_big_sng_a",   "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CSng FROM TAll WHERE Id <= 2"),
                        ("u64_big_cur_a",   "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CCur FROM TAll WHERE Id <= 2"),
                        ("u65_big_bool_a",  "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CBool FROM TAll WHERE Id <= 2"),
                        ("u66_big_dt_a",    "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CDt FROM TAll WHERE Id <= 2"),
                        ("u67_big_txt_a",   "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 2"),
                        ("u68_big_memo_a",  "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                        ("u69_big_bin_a",   "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CBin FROM TAll WHERE Id <= 2"),
                        ("u70_big_guid_a",  "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CGuid FROM TAll WHERE Id <= 2"),
                        ("u71_nl_big_u",    "SELECT Null AS X FROM One UNION SELECT CBig FROM TAccdb WHERE Id <= 2"),
                        ("u72_big_big_u",   "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION SELECT CBig FROM TAccdb WHERE Id <= 3"),

                        // ACCDB DateTime2 pairwise matrix
                        ("u73_dt2_dt2_a",   "SELECT CDt2 AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CDt2 FROM TAccdb WHERE Id <= 3"),
                        ("u74_dt2_dt2_u",   "SELECT CDt2 AS X FROM TAccdb WHERE Id <= 2 UNION SELECT CDt2 FROM TAccdb WHERE Id <= 3"),
                        ("u75_dt2_dt_a",    "SELECT CDt2 AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CDt FROM TAll WHERE Id <= 2"),
                        ("u76_dt2_lng_a",   "SELECT CDt2 AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2"),
                        ("u77_dt2_txt_a",   "SELECT CDt2 AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 2"),
                        ("u78_dt2_memo_a",  "SELECT CDt2 AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                        ("u79_dt2_big_a",   "SELECT CDt2 AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT CBig FROM TAccdb WHERE Id <= 2"),
                        ("u80_nl_dt2_a",    "SELECT Null AS X FROM One UNION ALL SELECT CDt2 FROM TAccdb WHERE Id <= 2"),
                    ]);
                }

                foreach (var (name, sql) in queries)
                    Query(p, name, sql, Dao.OpenSnapshot, readMeta: true, checkErrors: true);

                p.FinishLite("db").Release("db").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 5. UNION Decimal precision/scale/rescaling/overflow matrix (DAO + ADO metadata & values)

    private static Probe UnionTypesDecimal(string format, bool isAccdb) =>
        new(Card, "union-types-decimal-" + format, Refs,
            $"Decimal UNION & UNION ALL type unification, precision/scale, rescaling & overflow on {format.ToUpperInvariant()} " +
            "(DAO Field.Type/Size/Properties(Precision,Scale) + ADO Field.Type/DefinedSize/Precision/NumericScale + values): " +
            "DECIMAL(18,2)/(18,4)/(18,10)/(28,4) pairwise, with Byte/Int/Long/Single/Double/Currency/Boolean/Date/Text/Memo/" +
            "Binary/GUID/Null" + (isAccdb ? "/BigInt/DateTime2" : "") + ", rescaling overflow, and derived-table vs top-level.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                var queries = new List<(string Name, string Sql)>
                {
                    ("d01_d2_d4_a",     "SELECT D2 AS X FROM TDec WHERE Id <= 3 UNION ALL SELECT D4 FROM TDec WHERE Id <= 3"),
                    ("d02_d4_d2_a",     "SELECT D4 AS X FROM TDec WHERE Id <= 3 UNION ALL SELECT D2 FROM TDec WHERE Id <= 3"),
                    ("d03_d2_d4_u",     "SELECT D2 AS X FROM TDec WHERE Id <= 3 UNION SELECT D4 FROM TDec WHERE Id <= 3"),
                    ("d04_d2_d10_a",    "SELECT D2 AS X FROM TDec WHERE Id <= 3 UNION ALL SELECT D10 FROM TDec WHERE Id <= 3"),
                    ("d05_d2_d10_u",    "SELECT D2 AS X FROM TDec WHERE Id <= 3 UNION SELECT D10 FROM TDec WHERE Id <= 3"),
                    ("d06_d4_byte_a",   "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CByte FROM TAll WHERE Id <= 2"),
                    ("d07_d4_int_a",    "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CInt FROM TAll WHERE Id <= 2"),
                    ("d08_d4_lng_a",    "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CLng FROM TAll WHERE Id <= 2"),
                    ("d09_lng_d4_a",    "SELECT CLng AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT D4 FROM TDec WHERE Id <= 2"),
                    ("d10_d4_sng_a",    "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CSng FROM TAll WHERE Id <= 2"),
                    ("d11_d4_dbl_a",    "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CDbl FROM TAll WHERE Id <= 2"),
                    ("d12_dbl_d4_a",    "SELECT CDbl AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT D4 FROM TDec WHERE Id <= 2"),
                    ("d13_d2_cur_a",    "SELECT D2 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CCur FROM TAll WHERE Id <= 2"),
                    ("d14_cur_d2_a",    "SELECT CCur AS X FROM TAll WHERE Id <= 2 UNION ALL SELECT D2 FROM TDec WHERE Id <= 2"),
                    ("d15_d2_cur_u",    "SELECT D2 AS X FROM TDec WHERE Id <= 2 UNION SELECT CCur FROM TAll WHERE Id <= 2"),
                    ("d16_d4_bool_a",   "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CBool FROM TAll WHERE Id <= 2"),
                    ("d17_d4_dt_a",     "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CDt FROM TAll WHERE Id <= 2"),
                    ("d18_d4_txt_a",    "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CTxt FROM TAll WHERE Id <= 3"),
                    ("d19_d4_memo_a",   "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CMemo FROM TAll WHERE Id <= 2"),
                    ("d20_d4_bin_a",    "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CBin FROM TAll WHERE Id <= 2"),
                    ("d21_d4_guid_a",   "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CGuid FROM TAll WHERE Id <= 2"),
                    ("d22_d2_nl_a",     "SELECT D2 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT Null FROM One"),
                    ("d23_nl_d2_a",     "SELECT Null AS X FROM One UNION ALL SELECT D2 FROM TDec WHERE Id <= 2"),
                    ("d24_nl_d2_u",     "SELECT Null AS X FROM One UNION SELECT D2 FROM TDec WHERE Id <= 2"),
                    ("d25_d28_d10_a",   "SELECT D28 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT D10 FROM TDec WHERE Id <= 2"),
                    ("d26_d28_d10_u",   "SELECT D28 AS X FROM TDec WHERE Id <= 2 UNION SELECT D10 FROM TDec WHERE Id <= 2"),
                    ("d27_d2_d4_der",   "SELECT X FROM (SELECT D2 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT D4 FROM TDec WHERE Id <= 2) AS u"),
                };

                if (isAccdb)
                {
                    queries.AddRange(
                    [
                        ("d28_d4_big_a",    "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CBig FROM TAccdb WHERE Id <= 2"),
                        ("d29_big_d4_a",    "SELECT CBig AS X FROM TAccdb WHERE Id <= 2 UNION ALL SELECT D4 FROM TDec WHERE Id <= 2"),
                        ("d30_d4_dt2_a",    "SELECT D4 AS X FROM TDec WHERE Id <= 2 UNION ALL SELECT CDt2 FROM TAccdb WHERE Id <= 2"),
                    ]);
                }

                // 1) DAO pass with Precision/Scale properties
                foreach (var (name, sql) in queries)
                    Query(p, name, sql, Dao.OpenSnapshot, readMeta: true, readDecProps: true, checkErrors: true, moveFirstBeforeMeta: true);

                p.Call("db", "Close").Release("db");

                // 2) ADO read-only pass on key Decimal pairs to capture ADO Precision & NumericScale directly
                p.Create("ADODB.Connection", "cn")
                    .Put("cn", "Provider", A.Str(AceProvider))
                    .Put("cn", "Mode", A.I4(1))
                    .GetBind("cnp", "cn", "Properties").Item("cds", "cnp", A.Str("Data Source"))
                    .Put("cds", "Value", A.In()).Release("cds").Release("cnp")
                    .Call("cn", "Open");

                string[] adoSample =
                [
                    "d01_d2_d4_a", "d02_d4_d2_a", "d03_d2_d4_u", "d04_d2_d10_a",
                    "d08_d4_lng_a", "d09_lng_d4_a", "d11_d4_dbl_a", "d13_d2_cur_a",
                    "d14_cur_d2_a", "d22_d2_nl_a", "d23_nl_d2_a", "d25_d28_d10_a", "d27_d2_d4_der"
                ];
                foreach (string key in adoSample)
                {
                    var (_, sql) = queries.First(q => q.Name == key);
                    string ars = "ado_" + key;
                    p.Create("ADODB.Recordset", ars)
                        .Call(ars, "Open", A.Str(sql), A.Obj("cn"), A.I4(3), A.I4(1), A.I4(1))
                        .GetBind(ars + "_f", ars, "Fields")
                        .Each(ars + "_f", "af", 8, b => b.Get("af", "Name").Get("af", "Type").Get("af", "DefinedSize").Get("af", "Precision").Get("af", "NumericScale"))
                        .Release(ars + "_f")
                        .Get(ars, "EOF")
                        .Call(ars, "GetRows")
                        .Call(ars, "Close").Release(ars);
                }

                p.FinishLite("cn").Release("cn").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // 6. UNION ALL row-failure delivery (UnionAllRowFailure)

    private static Probe UnionAllRowFailures(string format) =>
        new(Card, "union-all-row-failures-" + format, Refs,
            $"UNION ALL row-failure delivery on {format.ToUpperInvariant()} (UnionAllRowFailure): " +
            "Num/Den (div-by-zero) and CLng(Txt) (type mismatch) in arm 1 row 0, arm 1 later row, arm 2 row 0, arm 2 later row, " +
            "single-col and multi-col, with/without ORDER BY (on failing vs non-failing col), distinct UNION, mixed UNION/UNION ALL, " +
            "derived-table UNION ALL (with/without TOP 1 and WHERE), across Snapshot (4), Dynaset (2), and ForwardOnly (8), " +
            "probing MoveNext+Field.Value, MoveLast, MovePrevious, Move(+2/-1), and GetRows.",
            p =>
            {
                p.EngineLite().OpenDb(readOnly: true);

                // A. Step-by-step MoveNext + Field.Value + Errors across positions, generators, single/multi-col, cursor types
                (string Name, string Sql, int RsType)[] stepCases =
                [
                    // Arm 1 row 0 fails (CLng & 1/0)
                    ("f01_a1r0_clng_s",  "SELECT CLng(Txt) AS V FROM TErr WHERE Id IN (2, 3) UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 1", Dao.OpenSnapshot),
                    ("f02_a1r0_div0_s",  "SELECT Num / Den AS V FROM TErr WHERE Id IN (2, 3) UNION ALL SELECT Num / Den FROM TErr WHERE Id = 1", Dao.OpenSnapshot),
                    ("f03_a1r0_clng_d",  "SELECT CLng(Txt) AS V FROM TErr WHERE Id IN (2, 3) UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 1", Dao.OpenDynaset),
                    ("f04_a1r0_clng_f",  "SELECT CLng(Txt) AS V FROM TErr WHERE Id IN (2, 3) UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 1", Dao.OpenForwardOnly),

                    // Arm 1 later row fails (row 1)
                    ("f05_a1r1_clng_s",  "SELECT CLng(Txt) AS V FROM TErr WHERE Id IN (1, 2) UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 3", Dao.OpenSnapshot),
                    ("f06_a1r1_div0_s",  "SELECT Num / Den AS V FROM TErr WHERE Id IN (1, 2) UNION ALL SELECT Num / Den FROM TErr WHERE Id = 3", Dao.OpenSnapshot),
                    ("f07_a1r1_clng_d",  "SELECT CLng(Txt) AS V FROM TErr WHERE Id IN (1, 2) UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 3", Dao.OpenDynaset),
                    ("f08_a1r1_clng_f",  "SELECT CLng(Txt) AS V FROM TErr WHERE Id IN (1, 2) UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 3", Dao.OpenForwardOnly),

                    // Arm 2 row 0 fails & Arm 2 later row fails
                    ("f09_a2r0_clng_s",  "SELECT CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id IN (2, 3)", Dao.OpenSnapshot),
                    ("f10_a2r0_div0_s",  "SELECT Num / Den AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Num / Den FROM TErr WHERE Id IN (2, 3)", Dao.OpenSnapshot),
                    ("f11_a2r0_div0_d",  "SELECT Num / Den AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Num / Den FROM TErr WHERE Id IN (2, 3)", Dao.OpenDynaset),
                    ("f12_a2r0_div0_f",  "SELECT Num / Den AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Num / Den FROM TErr WHERE Id IN (2, 3)", Dao.OpenForwardOnly),
                    ("f13_a2r1_clng_s",  "SELECT CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id IN (3, 4)", Dao.OpenSnapshot),

                    // Multi-column UNION ALL (failing in col 2, col 1 ok)
                    ("f14_mcol_clng_s",  "SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)", Dao.OpenSnapshot),
                    ("f15_mcol_div0_s",  "SELECT Id, Num / Den AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, Num / Den FROM TErr WHERE Id IN (2, 3)", Dao.OpenSnapshot),
                    ("f16_mcol_clng_d",  "SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)", Dao.OpenDynaset),
                    ("f17_mcol_clng_f",  "SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)", Dao.OpenForwardOnly),

                    // ORDER BY on UNION ALL (by non-failing Id vs by failing V)
                    ("f18_ord_id_clng",  "SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3) ORDER BY Id", Dao.OpenSnapshot),
                    ("f19_ord_id_div0",  "SELECT Id, Num / Den AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, Num / Den FROM TErr WHERE Id IN (2, 3) ORDER BY Id", Dao.OpenSnapshot),
                    ("f20_ord_v_div0",   "SELECT Num / Den AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Num / Den FROM TErr WHERE Id IN (2, 3) ORDER BY 1", Dao.OpenSnapshot),

                    // Distinct UNION & Mixed UNION / UNION ALL
                    ("f21_dist_div0",    "SELECT Num / Den AS V FROM TErr WHERE Id = 1 UNION SELECT Num / Den FROM TErr WHERE Id IN (2, 3)", Dao.OpenSnapshot),
                    ("f22_mix_err_ua",   "SELECT CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION SELECT CLng(Txt) FROM TErr WHERE Id = 3 UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id IN (2, 4)", Dao.OpenSnapshot),
                    ("f23_mix_err_u",    "SELECT CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION SELECT CLng(Txt) FROM TErr WHERE Id = 2 UNION ALL SELECT CLng(Txt) FROM TErr WHERE Id = 3", Dao.OpenSnapshot),

                    // Derived-table / subquery UNION ALL
                    ("f24_der_all",      "SELECT * FROM (SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)) AS u", Dao.OpenSnapshot),
                    ("f25_der_div0",     "SELECT * FROM (SELECT Id, Num / Den AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, Num / Den FROM TErr WHERE Id IN (2, 3)) AS u", Dao.OpenSnapshot),
                    ("f26_der_top1",     "SELECT TOP 1 * FROM (SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)) AS u", Dao.OpenSnapshot),
                    ("f27_der_whr_ok",   "SELECT * FROM (SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)) AS u WHERE Id = 1", Dao.OpenSnapshot),
                ];

                foreach (var (name, sql, rsType) in stepCases)
                    StepReadUnion(p, name, sql, rsType);

                // B. MoveLast, MovePrevious, Move(+2/-1), and GetRows on failing UNION ALL (CLng & Div0, Snapshot/Dynaset/ForwardOnly)
                string sqlClng = "SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)";
                string sqlDiv0 = "SELECT Id, Num / Den AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, Num / Den FROM TErr WHERE Id IN (2, 3)";

                // MoveLast on Snapshot & Dynaset
                foreach (var (tag, sql, rsType) in new[]
                {
                    ("f28_mlast_clng_s", sqlClng, Dao.OpenSnapshot),
                    ("f29_mlast_div0_s", sqlDiv0, Dao.OpenSnapshot),
                    ("f30_mlast_clng_d", sqlClng, Dao.OpenDynaset),
                })
                {
                    p.OpenRs(tag, "db", sql, rsType).Errors()
                        .Call(tag, "MoveLast").Errors()
                        .Get(tag, "EOF").Get(tag, "BOF").Get(tag, "RecordCount")
                        .ReadRow(tag, 4).Errors()
                        .Call(tag, "Close").Release(tag);
                }

                // MoveNext past failing row (row 0 -> row 1 fail -> row 2 ok), then MovePrevious back onto failing row 1, then MovePrevious to row 0
                foreach (var (tag, sql, rsType) in new[]
                {
                    ("f31_mprev_clng_s", sqlClng, Dao.OpenSnapshot),
                    ("f32_mprev_div0_s", sqlDiv0, Dao.OpenSnapshot),
                })
                {
                    p.OpenRs(tag, "db", sql, rsType).Errors()
                        .Call(tag, "MoveNext").Errors() // onto row 1 (fail)
                        .ReadRow(tag, 4).Errors()
                        .Call(tag, "MoveNext").Errors() // onto row 2 (ok)
                        .ReadRow(tag, 4).Errors()
                        .Call(tag, "MovePrevious").Errors() // back onto row 1 (fail?)
                        .ReadRow(tag, 4).Errors()
                        .Call(tag, "MovePrevious").Errors() // back onto row 0 (ok)
                        .ReadRow(tag, 4).Errors()
                        .Call(tag, "Close").Release(tag);
                }

                // Move(+2) jumping over failing row 1 to row 2, then Move(-1) landing on failing row 1
                foreach (var (tag, sql) in new[]
                {
                    ("f33_move_clng_s", sqlClng),
                    ("f34_move_div0_s", sqlDiv0),
                })
                {
                    p.OpenRs(tag, "db", sql, Dao.OpenSnapshot).Errors()
                        .Call(tag, "Move", A.I4(2)).Errors()
                        .Get(tag, "EOF").ReadRow(tag, 4).Errors()
                        .Call(tag, "Move", A.I4(-1)).Errors()
                        .Get(tag, "EOF").ReadRow(tag, 4).Errors()
                        .Call(tag, "Close").Release(tag);
                }

                // GetRows(10) across failing row on Snapshot, Dynaset, ForwardOnly
                foreach (var (tag, sql, rsType) in new[]
                {
                    ("f35_grows_clng_s", sqlClng, Dao.OpenSnapshot),
                    ("f36_grows_div0_s", sqlDiv0, Dao.OpenSnapshot),
                    ("f37_grows_clng_d", sqlClng, Dao.OpenDynaset),
                    ("f38_grows_clng_f", sqlClng, Dao.OpenForwardOnly),
                    ("f39_grows_div0_f", sqlDiv0, Dao.OpenForwardOnly),
                })
                {
                    p.OpenRs(tag, "db", sql, rsType).Errors()
                        .Call(tag, "GetRows", A.I4(10)).Errors()
                        .Get(tag, "EOF")
                        .Call(tag, "Close").Release(tag);
                }

                p.FinishLite("db").Release("db").Release("eng");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static void Exec(P p, string sql) =>
        p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));

    private static void Query(
        P p,
        string rs,
        string sql,
        int rsType,
        bool readMeta = false,
        bool readDecProps = false,
        bool checkErrors = false,
        bool moveFirstBeforeMeta = false)
    {
        p.OpenRs(rs, "db", sql, rsType);
        if (checkErrors)
            p.Errors();
        if (moveFirstBeforeMeta)
        {
            p.Call(rs, "MoveFirst");
            if (checkErrors)
                p.Errors();
        }
        if (readMeta)
        {
            p.GetBind(rs + "_f", rs, "Fields")
                .Each(rs + "_f", "f", 16, b =>
                {
                    b.Get("f", "Name").Get("f", "Type").Get("f", "Size");
                    if (readDecProps)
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
        p.Get(rs, "EOF")
            .Call(rs, "GetRows", A.I4(64));
        if (checkErrors)
            p.Errors();
        p.Call(rs, "Close").Release(rs);
    }

    private static void StepReadUnion(P p, string rs, string sql, int rsType)
    {
        p.OpenRs(rs, "db", sql, rsType).Errors()
            .Until(rs, "EOF", 6, b => b
                .ReadRow(rs, 4).Errors()
                .Call(rs, "MoveNext").Errors())
            .Call(rs, "Close").Release(rs);
    }
}
