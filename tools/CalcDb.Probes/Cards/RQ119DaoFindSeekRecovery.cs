namespace CalcDb.Probes.Cards;

/// <summary>
/// R-CURSOR-1 (CUR-FIND, CUR-SEEK, CUR-POP) / R-DAO-1 / R-ERR-1 / R-EXPR-1 — Wave 216 Cluster 2 ready-gate probes.
/// Principled ACCDB and Jet 4 MDB twins covering:
/// (1) FindFirst/FindLast/FindNext/FindPrevious miss, recovery, and error-state semantics (absent key, unknown column,
///     syntax error, row-dependent divide-by-zero) across First/Middle/Last/BOF/EOF/Empty/PriorMiss on named and SQL
///     Dynaset/Snapshot plus refusal order on Table-type and ForwardOnly recordsets;
/// (2) Find and Seek IDispatch argument coercion (scalar, Empty, Null, Missing, typed &amp; Variant ByRef), Seek Key1/Key2
///     ByRef on ACCDB &amp; MDB, and Seek with omitted sole key across required, nullable, Yes/No, and 2-column indexes;
/// (3) Indexed vs unindexed Text Find across empty string, Null, doubled single/double quotes, prefix/literal/interior
///     LIKE &amp; NOT LIKE, case folding, trailing spaces, and non-ASCII (ä, é, ß) forward and backward;
/// (4) SQL SELECT Find across Dynaset/Snapshot shapes (unordered Snapshot, DISTINCT, GROUP BY, UNION, LEFT JOIN),
///     ambiguous join columns, expression aliases, and deleted/added row interactions (with kept before/after page bytes).
/// </summary>
public sealed class RQ119DaoFindSeekRecovery : ICard
{
    private const string Card = "r-q119-dao-find-seek-recovery";
    private const string Absent = "ID = 99";
    private const string Unknown = "NoSuch = 1";
    private const string Syntax = "N = (40";
    private const string Divide = @"100 \ (ID - 3) > 1000";

    private static readonly string[] FindMethods = ["FindFirst", "FindLast", "FindNext", "FindPrevious"];
    private static readonly string[] Refs = ["R-CURSOR-1", "CUR-FIND", "CUR-SEEK", "CUR-POP", "R-DAO-1", "R-ERR-1", "R-EXPR-1"];

    private enum Start { First, Middle, Last, Bof, Eof, PriorMiss }
    private enum ArgForm { Value, TypedByRef, VariantByRef }

    private static readonly string?[] TextValues =
    [
        "Alpha",
        "beta",
        "Beta",
        "alpha ",
        "",
        null,
        "O'Brien",
        "a\"b",
        "a'b",
        "O''Brien",
        "O'Brien Jr",
        "\u00e9clair",
        "\u00c9clair",
        "Eclair",
        "\u00e4pfel",
        "Stra\u00dfe",
        "Strasse",
        "*",
    ];

    private static readonly string[] IndexedTextPredicates =
    [
        // Empty string & Null
        "S IS NULL", "S = ''", "'' = S", "S <> ''", "S > ''", "S >= ''", "S < ''", "S <= ''",
        "S Like ''", "S Not Like ''", "S Like '*'", "S Not Like '*'", "S Like '?*'",
        // Doubled quotes & delimiters (equality, bounds, prefix/literal/interior LIKE & NOT LIKE)
        "S = \"O'Brien\"", "S = 'O''Brien'", "'O''Brien' = S", "S <> 'O''Brien'",
        "S < 'O''Brien'", "S >= 'O''Brien'", "S = 'a\"b'", "S = \"a\"\"b\"", "S = 'a''b'",
        "S = 'O''''Brien'", "S Like 'O''*'", "S Like 'O''B*'", "S Like 'O''Brien'",
        "S Like 'O''Brien*'", "S Like '*O''B*'", "S Not Like 'O''B*'",
        "S Like 'a''*'", "S Like \"a\"\"*\"", "S Like 'a''b'", "S Like \"a\"\"b\"",
        "S Like 'a[\"]b'", "S Like '[*]'",
        // Case folding & trailing spaces
        "S = 'alpha'", "S = 'ALPHA'", "S = 'alpha '", "S = 'alpha   '",
        "S = 'beta'", "S = 'BETA '", "S Like 'alpha'", "S Like 'alpha '",
        "S Like 'AlphX'", "S Like 'Alpha*'",
        // Non-ASCII (é, É, ä, ß)
        "S = '\u00e9clair'", "S = '\u00c9clair'", "S = 'Eclair'",
        "S Like 'e*'", "S Like '\u00e9*'", "S Like '\u00c9*'", "S Like '*\u00e9*'", "S Not Like '\u00e9*'",
        "S = '\u00e4pfel'", "S Like '\u00e4*'",
        "S = 'Stra\u00dfe'", "S = 'Strasse'", "S Like 'Stra*'",
    ];

    private static readonly string[] IndexedTextBackwardPredicates =
    [
        "S = ''", "'' = S", "S Like ''", "S Like '*'",
        "S = 'O''Brien'", "'O''Brien' = S", "S <> 'O''Brien'", "S Like 'O''B*'", "S Like 'O''Brien'",
        "S Like '*O''B*'", "S = 'alpha '", "S Like 'alpha '",
        "S Like '\u00e9*'", "S = 'Stra\u00dfe'", "S Like '\u00e4*'",
    ];

    public IEnumerable<Probe> Probes()
    {
        foreach (string format in new[] { "accdb", "mdb" })
        {
            string cursor = format == "accdb" ? "r-def-cursor-dao-main" : "r-def-cursor-dao-mdb";
            string textFx = "r-q119-find-text-" + format;

            yield return new Probe(Card, "create-find-text-" + format, Refs,
                $"Create {format.ToUpperInvariant()} fixture {textFx}: paired indexed TI(ID PK, S TEXT(50) + IX_TI_S) and unindexed TU with empty string, Null, quotes, trailing spaces, and non-ASCII (ä, é, ß), plus empty TEmpty and multi-index TSeek. Keeps page bytes before and after DDL/DML.",
                p => CreateFixture(p, format)) { CreatesFixture = true };

            yield return Read("find-miss-recovery-" + format, cursor,
                "FindFirst/FindLast/FindNext/FindPrevious absent-key miss across First, Middle, Last, BOF, EOF, and PriorMiss on named & SQL Dynaset/Snapshot (including FindLast miss position and inward recovery), matched before/after eval error, and refusal order on Table-type & ForwardOnly.",
                FindMissRecovery);

            yield return Read("find-error-state-" + format, cursor,
                "FindFirst/FindLast/FindNext/FindPrevious binding failure (unknown column, syntax error) and row-dependent evaluation failure (100 \\ (ID - 3) > 1000) across First, Middle, Last, BOF, EOF, and PriorMiss on named & SQL Dynaset/Snapshot.",
                FindErrorState);

            yield return Read("find-empty-args-seek-" + format, textFx,
                "Empty table/SQL Find (absent, unknown, syntax, divide), Find IDispatch criteria argument coercion (scalar/Empty/Null/Missing/ByRef, interior & boundary), and Seek comparison/key coercion (Key1/Key2 ByRef, Table vs Dynaset, omitted sole key on required/nullable/YesNo/2-col indexes).",
                FindEmptyArgsSeek);

            yield return Read("find-indexed-text-" + format, textFx,
                "Indexed TI vs unindexed TU Text Find matching IDs on named & SQL Dynaset/Snapshot (forward & backward) across empty string, Null, doubled single/double quotes, LIKE/NOT LIKE prefix/literal/interior, case folding, trailing spaces, and non-ASCII (ä, é, ß).",
                FindIndexedText);

            yield return new Probe(Card, "find-sql-and-deleted-" + format, Refs,
                "SQL SELECT Find across Dynaset/Snapshot shapes (unordered Snapshot, DISTINCT, GROUP BY, UNION, LEFT JOIN), ambiguous join columns, expression aliases, and deleted/added row interactions with before/after kept page bytes.",
                FindSqlAndDeleted) { Fixtures = [("main", cursor)] };
        }
    }

    private static Probe Read(string name, string fixture, string description, Action<P> run) =>
        new(Card, name, Refs, description, p =>
        {
            p.Files("before").Create().Modules("after-create").OpenDb();
            run(p);
            p.Call("db", "Close").Release("db").Release("eng").Files("after").Modules("end");
        }) { Fixtures = [("main", fixture)] };

    // -----------------------------------------------------------------------------------------------
    // 1. Fixture creation (ACCDB & Jet 4 MDB) with kept page bytes

    private static void CreateFixture(P p, string format)
    {
        string file = $"r-q119-find-text-{format}.{format}";
        int version = format == "accdb" ? Dao.Version120 : Dao.Version40;

        p.EngineLite()
            .CallBind("newDb", "eng", "CreateDatabase", A.Out(file), A.Str(Dao.LangGeneral), A.I4(version))
            .Call("newDb", "Close").Release("newDb");
        WorkPages(p, file, "created");

        p.CallBind("db", "eng", "OpenDatabase", A.Out(file), A.Bool(false), A.Bool(false));
        WorkPages(p, file, "opened");

        Exec(p, file, "ti-table", "CREATE TABLE TI (ID LONG CONSTRAINT PK_TI PRIMARY KEY, S TEXT(50))");
        Exec(p, file, "ti-index", "CREATE INDEX IX_TI_S ON TI (S)");
        for (int i = 0; i < TextValues.Length; i++)
        {
            string? val = TextValues[i];
            string lit = val is null ? "NULL" : "'" + val.Replace("'", "''", StringComparison.Ordinal) + "'";
            p.Call("db", "Execute", A.Str($"INSERT INTO TI (ID, S) VALUES ({i + 1}, {lit})"), A.I4(Dao.FailOnError));
        }
        WorkPages(p, file, "ti-rows");

        Exec(p, file, "tu-table", "CREATE TABLE TU (ID LONG CONSTRAINT PK_TU PRIMARY KEY, S TEXT(50))");
        Exec(p, file, "tu-rows", "INSERT INTO TU (ID, S) SELECT ID, S FROM TI ORDER BY ID");

        Exec(p, file, "tempty-table", "CREATE TABLE TEmpty (ID LONG CONSTRAINT PK_TEmpty PRIMARY KEY, V LONG)");

        Exec(p, file, "tseek-table", "CREATE TABLE TSeek (ID LONG CONSTRAINT PK_TSeek PRIMARY KEY, N LONG, F YESNO, A LONG, B LONG)");
        Exec(p, file, "tseek-ix-n", "CREATE INDEX IX_TSeek_N ON TSeek (N)");
        Exec(p, file, "tseek-ix-f", "CREATE INDEX IX_TSeek_F ON TSeek (F)");
        Exec(p, file, "tseek-ix-ab", "CREATE INDEX IX_TSeek_AB ON TSeek (A, B)");
        p.Call("db", "Execute", A.Str("INSERT INTO TSeek (ID, N, F, A, B) VALUES (1, 10, True, 1, 10)"), A.I4(Dao.FailOnError))
            .Call("db", "Execute", A.Str("INSERT INTO TSeek (ID, N, F, A, B) VALUES (2, NULL, False, 1, 20)"), A.I4(Dao.FailOnError))
            .Call("db", "Execute", A.Str("INSERT INTO TSeek (ID, N, F, A, B) VALUES (3, 30, True, 2, 10)"), A.I4(Dao.FailOnError))
            .Call("db", "Execute", A.Str("INSERT INTO TSeek (ID, N, F, A, B) VALUES (4, 40, False, 2, 20)"), A.I4(Dao.FailOnError));
        WorkPages(p, file, "tseek-rows");

        // Verify stored BSTRs in TI before closing.
        p.OpenRs("chk", "db", "SELECT ID, S FROM TI ORDER BY ID", Dao.OpenSnapshot)
            .ReadAll("chk", maxRows: 24, maxFields: 4)
            .Call("chk", "Close").Release("chk");

        p.Call("db", "Close").Release("db").Release("eng");
        WorkPages(p, file, "closed");
        p.Files("after", true).Modules("end");

        static void Exec(P p, string file, string label, string sql)
        {
            p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));
            WorkPages(p, file, label);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 2. Find miss, recovery, matched around eval error, and refusal order

    private static void FindMissRecovery(P p)
    {
        Start[] allStarts = [Start.First, Start.Middle, Start.Last, Start.Bof, Start.Eof, Start.PriorMiss];

        foreach (bool named in new[] { true, false })
        {
            string source = named ? "T" : "SELECT ID, N FROM T ORDER BY ID";

            // Absent key miss across all 6 starts & all 4 Find methods + recovery
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            foreach (Start start in allStarts)
            foreach (string method in FindMethods)
            {
                string rs = $"miss{(named ? "N" : "S")}{type}{start}{method}";
                OpenAndPosition(p, rs, source, type, start);
                FindState(p, rs, readRow: start is not (Start.Bof or Start.Eof));
                p.Call(rs, method, A.Str(Absent));
                FindState(p, rs);
                // Recover from miss (and inward move when started at BOF/EOF)
                if (start is Start.Bof or Start.Eof && method is "FindFirst" or "FindLast")
                {
                    p.Get(rs, "PercentPosition")
                        .Call(rs, start == Start.Bof ? "MoveNext" : "MovePrevious");
                    FindState(p, rs);
                }
                else
                {
                    p.Call(rs, "FindFirst", A.Str("ID = 3"));
                    FindState(p, rs);
                }
                p.Call(rs, "Close").Release(rs);
            }

            // Matched before and after row-dependent evaluation error
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            foreach (string method in FindMethods)
            {
                string rs = $"match{(named ? "N" : "S")}{type}{method}";
                p.OpenRs(rs, "db", source, type).Call(rs, "Move", A.I4(2)); // ID = 3
                FindState(p, rs);
                p.Call(rs, method, A.Str("N = 20 OR N = 40"));
                FindState(p, rs);
                p.Call(rs, method, A.Str(Divide)).Errors();
                FindState(p, rs);
                p.Call(rs, method, A.Str("N > 0"));
                FindState(p, rs);
                p.Call(rs, "Close").Release(rs);
            }
        }

        // Refusal order: Table-type (1) and ForwardOnly (8) with valid, unknown, and syntax criteria
        foreach (int type in new[] { Dao.OpenTable, Dao.OpenForwardOnly })
        {
            string rs = "refused" + type;
            p.OpenRs(rs, "db", "T", type);
            foreach (string method in FindMethods)
            foreach (string filter in new[] { "ID = 3", Unknown, Syntax })
                p.Call(rs, method, A.Str(filter)).Errors().Get(rs, "Collect", A.I4(0)).Get(rs, "RecordCount");
            p.Call(rs, "Close").Release(rs);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 3. Find binding and evaluation error state

    private static void FindErrorState(P p)
    {
        Start[] allStarts = [Start.First, Start.Middle, Start.Last, Start.Bof, Start.Eof, Start.PriorMiss];
        Start[] syntaxStarts = [Start.Middle, Start.Bof, Start.Eof, Start.PriorMiss];

        foreach (bool named in new[] { true, false })
        {
            string source = named ? "T" : "SELECT ID, N FROM T ORDER BY ID";

            RunMatrix(p, named, source, "unk", Unknown, allStarts);
            RunMatrix(p, named, source, "syn", Syntax, syntaxStarts);
            RunMatrix(p, named, source, "div", Divide, allStarts);
        }

        static void RunMatrix(P p, bool named, string source, string tag, string filter, Start[] starts)
        {
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            foreach (Start start in starts)
            foreach (string method in FindMethods)
            {
                string rs = $"{tag}{(named ? "N" : "S")}{type}{start}{method}";
                OpenAndPosition(p, rs, source, type, start);
                FindState(p, rs, readRow: start is not (Start.Bof or Start.Eof));
                p.Call(rs, method, A.Str(filter)).Errors();
                FindState(p, rs);
                p.Call(rs, "Close").Release(rs);
            }
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 4. Empty table Find, Find argument coercion, and Seek argument/missing-sole-key coercion

    private static void FindEmptyArgsSeek(P p)
    {
        // A. Empty table & SQL SELECT Find across all 4 methods and 4 filter classes
        foreach (bool named in new[] { true, false })
        {
            string source = named ? "TEmpty" : "SELECT ID, V FROM TEmpty ORDER BY ID";
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            foreach (string filter in new[] { Absent, Unknown, "V = (40", Divide })
            foreach (string method in FindMethods)
            {
                string rs = $"emp{(named ? "N" : "S")}{type}{method}";
                p.OpenRs(rs, "db", source, type)
                    .Call(rs, method, A.Str(filter)).Errors();
                FindState(p, rs, readRow: false);
                p.Call(rs, "Close").Release(rs);
            }
        }

        // B. Find criteria argument coercion (Value, TypedByRef, VariantByRef) on interior & boundary edges
        foreach (bool named in new[] { true, false })
        {
            string source = named ? "TSeek" : "SELECT ID, N FROM TSeek ORDER BY ID";
            foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
            {
                string rs = $"farg{(named ? "N" : "S")}{type}";
                p.OpenRs(rs, "db", source, type);

                foreach (ArgForm form in Enum.GetValues<ArgForm>())
                foreach (Arg arg in CoercionArgs(form, "ID = 1"))
                {
                    p.Call(rs, "MoveFirst").Call(rs, "MoveNext")
                        .Call(rs, "FindFirst", arg).Errors()
                        .Get(rs, "NoMatch").Get(rs, "Collect", A.I4(0)).Get(rs, "AbsolutePosition");
                }

                // Boundary edges: MoveFirst + FindPrevious and MoveLast + FindNext (no next candidate)
                foreach ((string move, string method) in new[] { ("MoveFirst", "FindPrevious"), ("MoveLast", "FindNext") })
                foreach (Arg arg in new[] { A.I4(1), A.Str("1"), A.Date(1), A.Date(0), A.Empty, A.Null, A.Missing, A.Str(Unknown), A.Str("ID ="), A.Str("ID >= 1") })
                {
                    p.Call(rs, move).Call(rs, method, arg).Errors()
                        .Get(rs, "NoMatch").Get(rs, "Collect", A.I4(0)).Get(rs, "AbsolutePosition");
                }

                p.Call(rs, "Close").Release(rs);
            }
        }

        // C. Seek comparison argument coercion (Table-type PK_TSeek vs Dynaset refusal order)
        foreach (int type in new[] { Dao.OpenTable, Dao.OpenDynaset })
        {
            string rs = "scomp" + type;
            p.OpenRs(rs, "db", "TSeek", type);
            if (type == Dao.OpenTable)
                p.Put(rs, "Index", A.Str("PK_TSeek"));

            foreach (ArgForm form in Enum.GetValues<ArgForm>())
            foreach (Arg arg in CoercionArgs(form, "="))
            {
                p.Call(rs, "MoveFirst").Call(rs, "MoveNext")
                    .Call(rs, "Seek", arg, A.I4(1)).Errors()
                    .Get(rs, "NoMatch").Get(rs, "Collect", A.I4(0));
            }
            p.Call(rs, "Close").Release(rs);
        }

        // D. Seek Key1 & Key2 ByRef arguments (typed & Variant) on 1-col PK_TSeek and 2-col IX_TSeek_AB
        p.OpenRs("skey", "db", "TSeek", Dao.OpenTable).Put("skey", "Index", A.Str("PK_TSeek"));
        foreach (Arg key in new[] { A.ByRef(A.I4(3), typed: true), A.ByRef(A.I4(3), typed: false), A.ByRef(A.Empty), A.ByRef(A.Null) })
            p.Call("skey", "MoveFirst").Call("skey", "Seek", A.Str("="), key).Errors().Get("skey", "NoMatch").Get("skey", "Collect", A.I4(0));

        p.Put("skey", "Index", A.Str("IX_TSeek_AB"));
        foreach ((Arg k1, Arg k2) in new[]
        {
            (A.I4(2), A.ByRef(A.I4(10), typed: true)),
            (A.I4(2), A.ByRef(A.I4(10), typed: false)),
            (A.ByRef(A.I4(2), typed: true), A.ByRef(A.I4(20), typed: true)),
            (A.ByRef(A.I4(2), typed: false), A.ByRef(A.I4(20), typed: false)),
            (A.I4(1), A.ByRef(A.Null)),
        })
        {
            p.Call("skey", "MoveFirst").Call("skey", "Seek", A.Str("="), k1, k2).Errors()
                .Get("skey", "NoMatch").Get("skey", "Collect", A.I4(0));
        }

        // E. Seek with omitted sole key (DISP_E_PARAMNOTFOUND) across 1-col required, 1-col nullable, 1-col Yes/No, and 2-col indexes
        foreach (string index in new[] { "PK_TSeek", "IX_TSeek_N", "IX_TSeek_F", "IX_TSeek_AB" })
        {
            p.Put("skey", "Index", A.Str(index));
            foreach (string op in new[] { "=", ">", ">=", "<=" })
            {
                p.Call("skey", "MoveFirst").Call("skey", "MoveNext")
                    .Call("skey", "Seek", A.Str(op), A.Missing).Errors()
                    .Get("skey", "NoMatch").Get("skey", "BOF").Get("skey", "EOF").Get("skey", "Collect", A.I4(0));
            }
        }
        p.Call("skey", "Close").Release("skey");
    }

    // -----------------------------------------------------------------------------------------------
    // 5. Indexed vs unindexed Text Find

    private static void FindIndexedText(P p)
    {
        foreach (bool named in new[] { true, false })
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        foreach (string table in new[] { "TI", "TU" })
        {
            string source = named ? table : $"SELECT ID, S FROM {table} ORDER BY ID";
            p.OpenRs("rs", "db", source, type);

            // Forward walk across full predicate set
            foreach (string pred in IndexedTextPredicates)
            {
                p.Call("rs", "FindFirst", A.Str(pred))
                    .Until("rs", "NoMatch", 25, b => b.Get("rs", "Collect", A.I4(0)).Call("rs", "FindNext", A.Str(pred)));
            }

            // Backward walk across core quoted, empty, trailing-space, and non-ASCII controls
            if (named)
            {
                foreach (string pred in IndexedTextBackwardPredicates)
                {
                    p.Call("rs", "FindLast", A.Str(pred))
                        .Until("rs", "NoMatch", 25, b => b.Get("rs", "Collect", A.I4(0)).Call("rs", "FindPrevious", A.Str(pred)));
                }
            }

            p.Call("rs", "Close").Release("rs");
        }
    }

    // -----------------------------------------------------------------------------------------------
    // 6. SQL SELECT Find shapes, ambiguous columns, expression aliases, and deleted/added rows

    private static void FindSqlAndDeleted(P p)
    {
        p.Files("before").Create().Modules("after-create");
        InputPages(p, "input");
        p.OpenDb(readOnly: false);
        InputPages(p, "opened");

        // Part A: Read-only SQL SELECT Find shapes (Dynaset & Snapshot)
        foreach (int type in new[] { Dao.OpenDynaset, Dao.OpenSnapshot })
        {
            // Unordered Snapshot & ordered Snapshot / Dynaset
            CheckSqlFind(p, "unord" + type, "SELECT ID, N FROM T", type, ["ID = 4", "N = 40", "ID = 99"]);
            CheckSqlFind(p, "ord" + type, "SELECT ID, N FROM T ORDER BY ID", type, ["ID = 4", "N = 40", "ID = 99"]);
            // DISTINCT, GROUP BY, UNION, LEFT JOIN
            CheckSqlFind(p, "dist" + type, "SELECT DISTINCT N FROM T", type, ["N = 40", "N = 999"]);
            CheckSqlFind(p, "grp" + type, "SELECT N, Count(*) AS C FROM T GROUP BY N", type, ["N = 40", "C = 2", "N = 999"]);
            CheckSqlFind(p, "uni" + type, "SELECT ID FROM PA UNION SELECT ID FROM CH", type, ["ID = 2", "ID = 99"]);
            CheckSqlFind(p, "ljoin" + type, "SELECT PA.ID AS PAID, CH.ID AS CHID, PA.V, CH.W FROM PA LEFT JOIN CH ON PA.ID = CH.PID", type,
                ["PAID = 3", "CHID IS NULL", "W = 'c2'", "PAID = 99"]);

            // Ambiguous join column
            CheckSqlFind(p, "ambig" + type, "SELECT PA.ID, CH.ID, PA.V, CH.W FROM PA INNER JOIN CH ON PA.ID = CH.PID", type,
                ["ID = 1", "PA.ID = 2", "CH.ID = 2", "[PA.ID] = 2", "V = 'p2'"]);

            // Projected expression aliases vs underlying expression/column
            CheckSqlFind(p, "alias" + type, "SELECT ID, N + 1 AS NextN, S & 'x' AS Sx FROM T ORDER BY ID", type,
                ["NextN = 21", "Sx = 'betax'", "N + 1 = 21", "N = 20"]);
        }

        // Part B: Mutating deleted/added row interactions with kept before/after page bytes
        p.OpenRs("rsT", "db", "T", Dao.OpenDynaset)
            .OpenRs("rsSql", "db", "SELECT ID, N FROM T ORDER BY ID", Dao.OpenDynaset);
        FindState(p, "rsT");
        FindState(p, "rsSql");

        // External delete of row 3 (ID = 3) while both dynasets are open on ID = 1
        p.Call("db", "Execute", A.Str("DELETE FROM T WHERE ID = 3"), A.I4(Dao.FailOnError));
        InputPages(p, "after-del-3");

        foreach (string rs in new[] { "rsT", "rsSql" })
        {
            foreach (string pred in new[] { "ID = 3", "N = 40", Divide, Unknown })
            {
                p.Call(rs, "MoveFirst").Call(rs, "FindFirst", A.Str(pred)).Errors();
                FindState(p, rs);
            }
        }

        // Self-delete current row (ID = 4) on named Dynaset rsT, then FindFirst / FindNext / bind error
        p.Call("rsT", "FindFirst", A.Str("ID = 4")).Call("rsT", "Delete");
        InputPages(p, "after-rst-del-4");
        FindState(p, "rsT", readRow: false);
        p.Call("rsT", "FindNext", A.Str("ID = 5")).Errors();
        FindState(p, "rsT");
        p.Call("rsT", "FindFirst", A.Str("ID = 5")).Errors();
        FindState(p, "rsT");
        p.Call("rsT", "FindFirst", A.Str(Unknown)).Errors();
        FindState(p, "rsT");

        // Self-delete current row (ID = 5) on SQL Dynaset rsSql, then criteria failure & valid Find
        p.Call("rsSql", "FindFirst", A.Str("ID = 5")).Call("rsSql", "Delete");
        InputPages(p, "after-rssql-del-5");
        FindState(p, "rsSql", readRow: false);
        p.Call("rsSql", "FindFirst", A.Str(Unknown)).Errors();
        FindState(p, "rsSql", readRow: false);
        p.Call("rsSql", "FindFirst", A.Str("ID = 6")).Errors();
        FindState(p, "rsSql");

        // AddNew + Update on SQL Dynaset rsSql, then criteria failure & valid Find for new row
        p.Call("rsSql", "AddNew")
            .GetBind("flds", "rsSql", "Fields")
            .Item("fid", "flds", A.Str("ID")).Put("fid", "Value", A.I4(9))
            .Item("fn", "flds", A.Str("N")).Put("fn", "Value", A.I4(90))
            .Release("fn").Release("fid").Release("flds")
            .Call("rsSql", "Update");
        InputPages(p, "after-rssql-add-9");
        p.Call("rsSql", "FindFirst", A.Str(Unknown)).Errors();
        FindState(p, "rsSql");
        p.Call("rsSql", "FindFirst", A.Str("ID = 9")).Errors();
        FindState(p, "rsSql");

        p.Call("rsSql", "Close").Release("rsSql")
            .Call("rsT", "Close").Release("rsT")
            .Call("db", "Close").Release("db").Release("eng");
        InputPages(p, "closed");
        p.Files("after", true).Modules("end");
    }

    // -----------------------------------------------------------------------------------------------
    // Helpers

    private static void OpenAndPosition(P p, string rs, string source, int type, Start start)
    {
        p.OpenRs(rs, "db", source, type);
        switch (start)
        {
            case Start.Middle:
                p.Call(rs, "MoveNext");
                break;
            case Start.PriorMiss:
                p.Call(rs, "MoveNext").Call(rs, "FindNext", A.Str(Absent));
                break;
            case Start.Last:
                p.Call(rs, "MoveLast");
                break;
            case Start.Bof:
                p.Call(rs, "MoveFirst").Call(rs, "MovePrevious");
                break;
            case Start.Eof:
                p.Call(rs, "MoveLast").Call(rs, "MoveNext");
                break;
        }
    }

    private static void FindState(P p, string rs, bool readRow = true)
    {
        p.Get(rs, "NoMatch").Get(rs, "BOF").Get(rs, "EOF").Get(rs, "AbsolutePosition").Get(rs, "RecordCount");
        if (readRow)
            p.Get(rs, "Collect", A.I4(0));
    }

    private static void CheckSqlFind(P p, string rs, string sql, int type, string[] criteria)
    {
        p.OpenRs(rs, "db", sql, type);
        foreach (string c in criteria)
        {
            p.Call(rs, "MoveFirst").Call(rs, "FindFirst", A.Str(c)).Errors();
            FindState(p, rs);
        }
        p.Call(rs, "Close").Release(rs);
    }

    private static IEnumerable<Arg> CoercionArgs(ArgForm form, string text)
    {
        Arg[] scalars =
        [
            A.Str(text), A.I2(1), A.I4(1), A.R8(1), A.Date(1), A.Bool(true), A.Bool(false), A.I4(0),
        ];
        foreach (Arg arg in scalars)
            yield return form == ArgForm.Value ? arg : A.ByRef(arg, typed: form == ArgForm.TypedByRef);

        if (form == ArgForm.Value)
        {
            yield return A.Empty;
            yield return A.Null;
            yield return A.Missing;
        }
        else if (form == ArgForm.VariantByRef)
        {
            yield return A.ByRef(A.Empty);
            yield return A.ByRef(A.Null);
        }
    }

    private static void WorkPages(P p, string file, string label) =>
        p.FilePages(label).NativeOpen("pages", "work:" + file, Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, 1048576, keep: true).NativeClose("pages");

    private static void InputPages(P p, string label) =>
        p.FilePages(label).NativeOpen("pages", "input:main", Win.GenericRead, Win.ShareAll)
            .NativeRead("pages", 0, 1048576, keep: true).NativeClose("pages");
}
