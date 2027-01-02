using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 97 Track 1 ACE 16 SQL &amp; Expressions parity tests (<c>W-06/W-07/R-EXPR-1/R-SQL-1/R-SQL-2/R-SQL-3/R-PAR-1/R-DDL-1</c>):
/// <list type="bullet">
///   <item><c>r-cplx-rebuild/create-rb-rich-accdb</c>, <c>r-cplx-rebuild/create-rb-rich-mdb</c> (#12..#35, seq 33-34) &amp; <c>r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion</c> (#98):
///     unbracketed reserved word <c>NOTE</c> fails parse 3134 in <c>INSERT INTO</c> column lists and 3144 in <c>UPDATE SET</c>, while <c>[Note]</c> succeeds.</item>
///   <item><c>r-sql-13b/agg-min-max-text</c> (#5..#35) &amp; <c>r-q-expr-sql/eq-repr-order</c> (#7..#161):
///     <c>Min</c>/<c>Max</c> preserve first-seen non-Memo spelling for ASCII case and (General collation) <c>æ</c>/<c>ae</c> ligature, <c>Min</c> returns <c>" "</c> over <c>""</c> followed by <c>" "</c>,
///     and General-collation <c>GROUP BY</c>, <c>DISTINCT</c>, and <c>UNION</c> admit <c>æ</c>/<c>ae</c> representative spelling (first-seen for &lt;= 15 rows and ACE 16 quicksort representative for &gt;= 16 rows) while unprobed <c>Min</c>/<c>Max</c> neighbours stay refused.</item>
///   <item><c>r-sql-13b/join-nesting-four-tables</c> (#5, #15, #65, #85, #105) &amp; <c>r-sql-1/b-join-nesting</c> (#26):
///     multi-table nested Snapshot bare-column <c>LONG</c> equality joins (&lt;= 6 rows/table, single-page, no WHERE) follow ACE's recursive outer/inner-reversed order.</item>
///   <item><c>r-sql-13b/join-on-predicate-forms</c> (#5..#135) &amp; <c>r-def-expr-sql/sql-join-syntax-forms</c> (#147):
///     small unindexed single-page non-<c>=</c> <c>ON</c> Snapshot <c>INNER</c> (outer=right forward, inner=left forward) and <c>LEFT</c> (outer=left forward, inner=right forward) joins, plus exact 3075 <c>Between operator without And</c> excerpt.</item>
///   <item><c>r-sql-13b/memo-compare-scope</c> (#5, #15, #25) &amp; <c>r-sql-1/b-join-bound-types</c> (#6, #16, #26, #36):
///     exact 3118 Memo join message, Snapshot Memo self-comma-join order, self <c>INNER JOIN</c> on <c>Left(a.m, 255) = b.t</c>, and cross-numeric <c>INNER JOIN</c> (<c>Single=Double</c>, <c>Currency=Double</c>, <c>Currency=DECIMAL(p&lt;=28)</c>).</item>
///   <item><c>r-fix-expr-sql/eq-decimal-bigint-groups</c> (#29..#130):
///     <c>N.c = ND.x</c> join order and <c>Decimal</c>/<c>BigInt</c> <c>GROUP BY</c> + <c>UNION ALL</c> queries.</item>
///   <item><c>r-sql-1/b-name-resolution</c> (#94), <c>r-sql-1/b-output-names</c> (#38, #50), <c>r-sql-1/order-nulls-text</c> (#66):
///     undeclared parameter <c>Size=0</c>/<c>SourceTable=""</c>/<c>SourceField=""</c> (preserving <c>VT_NULL-&gt;0</c> / <c>VT_BSTR-&gt;10</c>), bound expression <c>Field.Size</c>, and plain bare aliased shadowing-alias reference (<c>SELECT id AS t, t AS x</c>).</item>
///   <item><c>r-q-expr-sql/fold-scan-FLG</c>, <c>fold-scan-FLI</c>, <c>r-par-1/fold-double-large-groups</c>, <c>fold-double-large-var</c>, <c>order-groupby-output-order</c>:
///     physical scan order for indexed <c>GROUP BY</c> aggregates without spurious <c>NotModelled.FeedOrderIndex</c>.</item>
///   <item><c>r-q-expr-sql/act-owneraccess-routes</c> (#8..#63):
///     <c>CREATE TABLE Ow/Ow2</c> with primary keys + <c>INSERT INTO Ow2 (ID, V) SELECT ID, V FROM Ow WITH OWNERACCESS OPTION</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave97SqlExprParityTests
{
    private const string Sql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";
    private const string Sql1AccdbMainSha = "994665d7ae99924b0265535182f532d2f9ebfeb67690b4fa241efcc539f28c65";
    private const string Rq32MdbSha = "cbce097e8ef4b8b84f6244a661c7e386a2469aab64057be068e5a169a2e3b1f2";
    private const string FixSql1Sha = "4da03bd3e91da6cc916cb2d6d6eb9473c38d7d54b8276baa0cf941167dfe6ff7";
    private const string Par1Fold2Sha = "625d3ab4b8527cd1d7dfe8f23e73436c58618ca104ca30733ec50b785fffa57e";
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    // ---- Rule 1: Reserved word NOTE in INSERT INTO / UPDATE SET ----------------------------------------------------

    [Fact]
    public void Rule1_UnbracketedNote_FailsParse3134InInsertAnd3144InUpdate_BracketedNoteSucceeds()
    {
        // evidence/r-cplx-rebuild/create-rb-rich-accdb & create-rb-rich-mdb (#12..#35):
        // unbracketed Note in INSERT INTO Parent (Code, Name, Note) fails parse 3134 before table-existence check (3192).
        ActionSyntax? ins = ActionParser.Parse("INSERT INTO MissingParent (Code, Name, Note) VALUES ('C1', 'N1', 'x')", out SqlFailure? insFail);
        Assert.Null(ins);
        Assert.NotNull(insFail);
        Assert.False(insFail!.IsNotModelled);
        Assert.Equal(SqlPhase.Parse, insFail.Phase);
        Assert.Equal(3134, insFail.Number);
        Assert.Equal(SqlMessages.InsertSyntaxError, insFail.Message);

        // evidence/r-cplx-rebuild/create-rb-rich-accdb (seq 33-34) & r-cplx-rebuild/create-rb-rich-mdb:
        // unbracketed Note in UPDATE SET fails parse 3144 before table-existence check (3078).
        ActionSyntax? upd = ActionParser.Parse("UPDATE MissingParent SET Note = 'x'", out SqlFailure? updFail);
        Assert.Null(upd);
        Assert.NotNull(updFail);
        Assert.False(updFail!.IsNotModelled);
        Assert.Equal(SqlPhase.Parse, updFail.Phase);
        Assert.Equal(3144, updFail.Number);
        Assert.Equal(SqlMessages.UpdateSyntaxError, updFail.Message);

        // Bracketed [Note] parses and executes cleanly in both INSERT and UPDATE.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(DdlExecutor.Execute("CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, [Note] TEXT(50))", db).Succeeded);
        ActionOutcome okIns = ActionExecutor.Execute("INSERT INTO Parent (ID, [Note]) VALUES (1, 'hello')", db, options: 128);
        Assert.True(okIns.Succeeded, okIns.Failure?.ToString());
        ActionOutcome okUpd = ActionExecutor.Execute("UPDATE Parent SET [Note] = 'world' WHERE ID = 1", db, options: 128);
        Assert.True(okUpd.Succeeded, okUpd.Failure?.ToString());
        Assert.Equal("world", db.ReadSelect("SELECT [Note] FROM Parent WHERE ID = 1")[0][0].Text);
    }

    // ---- Rule 2: Min/Max spelling & æ/ae representative spelling ---------------------------------------------------

    [Fact]
    public void Rule2_MinMaxTextSpelling_MatchesAggMinMaxTextAndEqReprOrder_RefusesUnprobedNeighbours()
    {
        // evidence/r-sql-13b/agg-min-max-text (#5, #15, #25, #35):
        // TB rows: 1:"b", 2:"B", 3:Null, 4:"a", 5:"", 6:"ä", 7:" ", 8:"A".
        var db = new SqlFixture(Sql13bMainSha);
        var r1 = ReadRows(db, "SELECT Min(t) AS lo, Max(t) AS hi FROM TB");
        Assert.Single(r1);
        Assert.Equal(" ", r1[0][0]);
        Assert.Equal("b", r1[0][1]);

        var r2 = ReadRows(db, "SELECT Min(t) AS lo, Max(t) AS hi FROM TB WHERE Len(t) > 0 AND t <> ' '");
        Assert.Single(r2);
        Assert.Equal("a", r2[0][0]);
        Assert.Equal("b", r2[0][1]);

        var r3 = ReadRows(db, "SELECT Min(UCase(t)) AS lo, Max(UCase(t)) AS hi FROM TB");
        Assert.Single(r3);
        Assert.Equal(" ", r3[0][0]);
        Assert.Equal("B", r3[0][1]);

        // evidence/r-q-expr-sql/eq-repr-order (#7..#161): Eq1 ('ae','æ','AE'), Eq2 ('æ','ae','AE'), Eq3 (indexed 'ae','æ','AE').
        using var wdb = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(DdlExecutor.Execute("CREATE TABLE Eq1 (id LONG, t TEXT(20))", wdb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq1 VALUES (1, 'ae')", wdb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq1 VALUES (2, 'æ')", wdb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq1 VALUES (3, 'AE')", wdb, options: 128).Succeeded);

        Assert.Equal("ae", wdb.ReadSelect("SELECT DISTINCT t FROM Eq1")[0][0].Text);
        Assert.Equal("ae", wdb.ReadSelect("SELECT t, Count(*) AS c FROM Eq1 GROUP BY t")[0][0].Text);
        Assert.Equal("ae", wdb.ReadSelect("SELECT Min(t) AS lo FROM Eq1")[0][0].Text);
        Assert.Equal("ae", wdb.ReadSelect("SELECT Max(t) AS hi FROM Eq1")[0][0].Text);
        Assert.Equal("ae", wdb.ReadSelect("SELECT t FROM Eq1 UNION SELECT t FROM Eq1")[0][0].Text);

        Assert.True(DdlExecutor.Execute("CREATE TABLE Eq2 (id LONG, t TEXT(20))", wdb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq2 VALUES (1, 'æ')", wdb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq2 VALUES (2, 'ae')", wdb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq2 VALUES (3, 'AE')", wdb, options: 128).Succeeded);

        Assert.Equal("æ", wdb.ReadSelect("SELECT DISTINCT t FROM Eq2")[0][0].Text);
        Assert.Equal("æ", wdb.ReadSelect("SELECT t, Count(*) AS c FROM Eq2 GROUP BY t")[0][0].Text);
        Assert.Equal("æ", wdb.ReadSelect("SELECT Min(t) AS lo FROM Eq2")[0][0].Text);
        Assert.Equal("æ", wdb.ReadSelect("SELECT Max(t) AS hi FROM Eq2")[0][0].Text);

        // evidence/r-q126-order-agg-union/agg-mixed-and-edge-types-{accdb,mdb} (a52, a57, a58):
        // "" tied with " " returns " "; non-empty trailing-space ties keep first-seen spelling ("abc").
        Assert.True(DdlExecutor.Execute("CREATE TABLE MEdge (id LONG, t TEXT(20))", wdb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO MEdge VALUES (1, '')", wdb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO MEdge VALUES (2, ' ')", wdb, options: 128).Succeeded);
        Assert.Equal(" ", wdb.ReadSelect("SELECT Max(t) AS hi FROM MEdge")[0][0].Text);

        Assert.True(DdlExecutor.Execute("CREATE TABLE MEdge2 (id LONG, t TEXT(20))", wdb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO MEdge2 VALUES (1, 'abc')", wdb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO MEdge2 VALUES (2, 'abc ')", wdb, options: 128).Succeeded);
        Assert.Equal("abc", wdb.ReadSelect("SELECT Min(t) AS lo FROM MEdge2")[0][0].Text);

        // evidence/r-q78-dao-inproc-ready-gate/distinct-ae-spelling-threshold (b4887e5bdd.a1):
        // <= 15 input rows DISTINCT and UNION preserve first-seen spelling ("ae" on 4-row Eq4 and 7-row Eq4 UNION Eq1).
        Assert.True(DdlExecutor.Execute("CREATE TABLE Eq4 (id LONG, t TEXT(20))", wdb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq4 VALUES (1, 'ae')", wdb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq4 VALUES (2, 'æ')", wdb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq4 VALUES (3, 'AE')", wdb, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Eq4 VALUES (4, 'zz')", wdb, options: 128).Succeeded);
        Assert.Equal("ae", wdb.ReadSelect("SELECT DISTINCT t FROM Eq4")[0][0].Text);
        Assert.Equal("ae", wdb.ReadSelect("SELECT t FROM Eq4 UNION SELECT t FROM Eq1")[0][0].Text);

        // >= 16 input rows (r-sql-1/eq-distinct-text #6 & union-types #46) now match ACE 16's exact quicksort representative ("æ"):
        var sql1 = new SqlFixture(Sql1AccdbMainSha);
        var distinctS = ReadRows(sql1, "SELECT DISTINCT t FROM S");
        Assert.Equal(11, distinctS.Count);
        Assert.Equal("\u00E6", distinctS[7][0]);
        var unionLS = ReadRows(sql1, "SELECT name AS v FROM L UNION SELECT t FROM S");
        Assert.Equal(13, unionLS.Count);
        Assert.Equal("\u00E6", unionLS[8][0]);
        // While GROUP BY t on S (r-sql-1/eq-distinct-text #16) returns first-seen "ae" cleanly:
        var grpS = ReadRows(sql1, "SELECT t, Count(*) AS c FROM S GROUP BY t");
        Assert.Contains(grpS, r => Equals(r[0], "ae") && Equals(r[1], 2));
    }

    // ---- Rule 3: Multi-table nested LONG equality joins ------------------------------------------------------------

    [Fact]
    public void Rule3_NestedLongEqualityJoins_MatchJoinNestingFourTablesAndBJoinNesting()
    {
        // evidence/r-sql-13b/join-nesting-four-tables (#5, #15, #65, #85, #105):
        var db13b = new SqlFixture(Sql13bMainSha);
        var r85 = ReadRows(db13b, "SELECT JA.a, JB.h, JC.k, JD.e FROM (JA INNER JOIN JB ON JA.a = JB.b) INNER JOIN (JC INNER JOIN JD ON JC.c = JD.d) ON JB.b = JC.c");
        Assert.Equal(2, r85.Count);
        Assert.Equal([1, "q", "cc", "d1"], r85[0]);
        Assert.Equal([1, "p", "cc", "d1"], r85[1]);

        var r5 = ReadRows(db13b, "SELECT JA.a, JB.h, JC.k, JD.e FROM ((JA INNER JOIN JB ON JA.a = JB.b) INNER JOIN JC ON JB.b = JC.c) INNER JOIN JD ON JC.c = JD.d");
        Assert.Equal(2, r5.Count);
        Assert.Equal([1, "q", "cc", "d1"], r5[0]);
        Assert.Equal([1, "p", "cc", "d1"], r5[1]);

        var r15 = ReadRows(db13b, "SELECT JA.a, JB.h, JC.k, JD.e FROM ((JA LEFT JOIN JB ON JA.a = JB.b) LEFT JOIN JC ON JB.b = JC.c) LEFT JOIN JD ON JC.c = JD.d");
        Assert.Equal(5, r15.Count);
        Assert.Equal([1, "q", "cc", "d1"], r15[0]);
        Assert.Equal([1, "p", "cc", "d1"], r15[1]);
        Assert.Equal([2, null, null, null], r15[2]);
        Assert.Equal([null, null, null, null], r15[3]);
        Assert.Equal([4, null, null, null], r15[4]);

        // evidence/r-sql-1/b-join-nesting (#26): (L LEFT JOIN R) LEFT JOIN RX reverses R -> (1,11), (1,10), (2,12), (3,Null).
        var db1 = new SqlFixture(Sql1AccdbMainSha);
        var b26 = ReadRows(db1, "SELECT L.id, R.rid, RX.rid FROM (L LEFT JOIN R ON L.id = R.lid) LEFT JOIN RX ON R.rid = RX.rid");
        Assert.Equal(4, b26.Count);
        Assert.Equal([1, 11, null], b26[0]);
        Assert.Equal([1, 10, null], b26[1]);
        Assert.Equal([2, 12, null], b26[2]);
        Assert.Equal([3, null, null], b26[3]);

        // Book v1.3 RC-66 (SemanticContract): indexed 3-table INNER JOIN succeeds deterministically with exact 4 rows.
        Assert.Equal(4, ReadRows(db1, "SELECT R.rid, RX.rid, L.id FROM (L INNER JOIN R ON L.id = R.lid) INNER JOIN RX ON R.lid = RX.lid").Count);
    }

    // ---- Rule 4: Non-equality ON joins & exact 3075 Between / 3118 Memo excerpts -----------------------------------

    [Fact]
    public void Rule4_NonEqualityOnJoinsAndExact3075Between3118MemoExcerpts()
    {
        var db13b = new SqlFixture(Sql13bMainSha);

        // evidence/r-sql-13b/join-on-predicate-forms (#5 INNER <, #25 LEFT <>, #135 LEFT IN):
        var r5 = ReadRows(db13b, "SELECT JA.a, JB.b FROM JA INNER JOIN JB ON JA.a < JB.b");
        Assert.Equal(3, r5.Count);
        Assert.Equal([1, 5], r5[0]);
        Assert.Equal([2, 5], r5[1]);
        Assert.Equal([4, 5], r5[2]);

        var r25 = ReadRows(db13b, "SELECT JA.a, JB.b FROM JA LEFT JOIN JB ON JA.a <> JB.b");
        Assert.Equal(8, r25.Count);
        Assert.Equal([2, 1], r25[1]);
        Assert.Equal([2, 1], r25[2]);
        Assert.Equal([2, 5], r25[3]);

        var r135 = ReadRows(db13b, "SELECT JA.a, JB.b FROM JA LEFT JOIN JB ON JA.a IN (JB.b, 2)");
        Assert.Equal(8, r135.Count);
        Assert.Equal([2, 1], r135[2]);
        Assert.Equal([2, 1], r135[3]);
        Assert.Equal([2, null], r135[4]);
        Assert.Equal([2, 5], r135[5]);

        // evidence/r-sql-13b/join-on-predicate-forms (#125): exact 3075 Between excerpt with ExcerptExact = true.
        BoundSelect? bet = BoundSelect.Prepare("SELECT JA.a, JB.b FROM JA INNER JOIN JB ON JA.a BETWEEN JB.b AND 4", db13b, out SqlFailure? betFail);
        Assert.Null(bet);
        Assert.NotNull(betFail);
        Assert.True(betFail!.ExcerptExact);
        Assert.Equal(3075, betFail.Number);
        Assert.Equal("Between operator without And in query expression 'JA.a BETWEEN JB.'.", betFail.Message);

        // evidence/r-sql-13b/memo-compare-scope (#5/#6) & r-sql-1/b-join-bound-types (#6/#7): exact 3118 Memo join message.
        BoundSelect? memoJoin = BoundSelect.Prepare("SELECT a.id, b.id FROM MMP AS a INNER JOIN MMP AS b ON a.m = b.m WHERE a.id < b.id", db13b, out SqlFailure? memoFail);
        Assert.Null(memoJoin);
        Assert.NotNull(memoFail);
        Assert.True(memoFail!.ExcerptExact);
        Assert.Equal(3118, memoFail.Number);
        Assert.Equal("Cannot join on Memo, OLE, or Hyperlink Object (a.m=b.m).", memoFail.Message);

        // evidence/r-sql-13b/memo-compare-scope (#25): Snapshot comma self-join over MMP with Memo WHERE runs outer=b forward, inner=a forward.
        var mmp25 = ReadRows(db13b, "SELECT a.id, b.id FROM MMP AS a, MMP AS b WHERE a.m < b.m AND a.id < b.id");
        Assert.True(mmp25.Count > 10);
        Assert.Equal([1, 2], mmp25[0]);
        Assert.Equal([1, 3], mmp25[1]);
        Assert.Equal([2, 3], mmp25[2]);

        // Book v1.3 RC-66 (SemanticContract): discriminating non-= INNER JOIN and comma join with PK equality
        // execute deterministically with exact row-multiset completeness; unprobed Between / compound Memo ON
        // syntax errors still keep ExcerptExact=false.
        Assert.NotEmpty(ReadRows(db13b, "SELECT JA.a, JB.b FROM JA INNER JOIN JB ON JA.a <> JB.b"));
        Assert.NotEmpty(ReadRows(db13b, "SELECT a.id, b.id FROM MMP AS a, MMP AS b WHERE a.id = b.id AND a.m IS NOT NULL"));
        BoundSelect? numBet = BoundSelect.Prepare("SELECT JA.a, JB.b FROM JA INNER JOIN JB ON JA.a BETWEEN 1 AND 4", db13b, out SqlFailure? numBetFail);
        Assert.Null(numBet);
        Assert.NotNull(numBetFail);
        Assert.False(numBetFail!.ExcerptExact);
        BoundSelect? compoundMemo = BoundSelect.Prepare("SELECT a.id, b.id FROM MMP AS a INNER JOIN MMP AS b ON a.m = b.m AND a.id = b.id", db13b, out SqlFailure? compoundMemoFail);
        Assert.Null(compoundMemo);
        Assert.NotNull(compoundMemoFail);
        Assert.False(compoundMemoFail!.ExcerptExact);
    }

    // ---- Rule 5: Cross-numeric & self-expression INNER JOINs -------------------------------------------------------

    [Fact]
    public void Rule5_CrossNumericAndSelfExpressionInnerJoins_MatchBJoinBoundTypesAndEqDecimalBigIntGroups()
    {
        // evidence/r-sql-1/b-join-bound-types (#16 Left(a.m, 255) = b.t, #26 N.s = N.d, #36 N.c = N.d):
        var db1 = new SqlFixture(Sql1AccdbMainSha);
        var j16 = ReadRows(db1, "SELECT a.id, b.id FROM S AS a INNER JOIN S AS b ON Left(a.m, 255) = b.t");
        Assert.True(j16.Count > 10);
        Assert.Equal([2, 2], j16[0]);
        Assert.Equal([3, 3], j16[1]);
        Assert.Equal([4, 3], j16[2]);

        var j26 = ReadRows(db1, "SELECT a.id, b.id FROM N AS a INNER JOIN N AS b ON a.s = b.d");
        Assert.Equal([6, 1], j26[0]);
        Assert.Equal([1, 1], j26[1]);

        var j36 = ReadRows(db1, "SELECT a.id, b.id FROM N AS a INNER JOIN N AS b ON a.c = b.d");
        Assert.Equal([6, 1], j36[0]);
        Assert.Equal([1, 1], j36[1]);

        // evidence/r-fix-expr-sql/eq-decimal-bigint-groups (#29/#33 N.c = ND.x, #40..#130 GROUP BY + UNION ALL):
        var fix = new SqlFixture(FixSql1Sha);
        var eq29 = ReadRows(fix, "SELECT a.id, b.id FROM N AS a INNER JOIN ND AS b ON a.c = b.x");
        Assert.Equal(6, eq29.Count);
        Assert.Equal([6, 1], eq29[0]);
        Assert.Equal([1, 1], eq29[1]);
        Assert.Equal([3, 3], eq29[2]);
        Assert.Equal([4, 4], eq29[3]);
        Assert.Equal([6, 6], eq29[4]);
        Assert.Equal([1, 6], eq29[5]);

        // Verify all subsequent SQL queries (#40, #58, #76, #94, #112, #130) in eq-decimal-bigint-groups open and read cleanly.
        Assert.Equal(5, ReadRows(fix, "SELECT x, Count(*) AS n FROM ND GROUP BY x").Count);
        Assert.Equal(3, ReadRows(fix, "SELECT v, Count(*) AS n FROM NB GROUP BY v").Count);
        Assert.Equal(6, ReadRows(fix, "SELECT v, Count(*) AS n FROM (SELECT c AS v FROM N UNION ALL SELECT x FROM ND) GROUP BY v").Count);
        Assert.Equal(6, ReadRows(fix, "SELECT v, Count(*) AS n FROM (SELECT x AS v FROM ND UNION ALL SELECT c FROM N) GROUP BY v").Count);
        Assert.Equal(6, ReadRows(fix, "SELECT v, Count(*) AS n FROM (SELECT v FROM NB UNION ALL SELECT d FROM N) GROUP BY v").Count);
        Assert.Equal(6, ReadRows(fix, "SELECT v, Count(*) AS n FROM (SELECT d AS v FROM N UNION ALL SELECT v FROM NB) GROUP BY v").Count);

        // Book v1.3 RC-66 (SemanticContract): reversed cross-numeric pair (Double=Single) and indexed bare right column
        // in self expr INNER JOIN succeed deterministically with exact row-multiset parity.
        Assert.Equal(j26.Count, ReadRows(db1, "SELECT a.id, b.id FROM N AS a INNER JOIN N AS b ON a.d = b.s").Count);
        Assert.Equal(16, ReadRows(db1, "SELECT a.id, b.id FROM S AS a INNER JOIN S AS b ON a.id + 0 = b.id").Count);
    }

    // ---- Rule 6: Parameter metadata, Expression Field.Size, and Plain Shadowing Alias ------------------------------

    [Fact]
    public void Rule6_UndeclaredParamMetadata_ExpressionSize_AndPlainShadowingAlias()
    {
        var db1 = new SqlFixture(Sql1AccdbMainSha);

        // evidence/r-sql-1/b-name-resolution (#94): SELECT nosuch FROM L with parameter "2" -> Type 10, Size 0, SourceTable "", SourceField "".
        using (BoundSelect plan = Prepare(db1, "SELECT nosuch FROM L"))
        {
            Assert.Equal(0, plan.Columns[0].Size);
            Assert.Equal("", plan.Columns[0].SourceTable);
            Assert.Equal("", plan.Columns[0].SourceField);

            NativeVariant strVal = new() { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromUnits(1, "2", static (dest, src) => src.AsSpan().CopyTo(dest)) };
            try
            {
                using SelectCursor? cur = SelectCursor.Open(plan, db1, ResultKind.Snapshot, [strVal], out SqlFailure? fail);
                Assert.Null(fail);
                Assert.Equal(10, cur!.FieldType(0, out _));
            }
            finally
            {
                SelectValues.Clear(ref strVal);
            }

            // evidence/r-expr-1/a-parameter-inputs (#533/#556): undeclared parameter bound to Null reports Field.Type 0.
            NativeVariant nullVal = new() { Vt = (ushort)VarType.Null };
            using (SelectCursor? cur = SelectCursor.Open(plan, db1, ResultKind.Snapshot, [nullVal], out SqlFailure? fail))
            {
                Assert.Null(fail);
                Assert.Equal(0, cur!.FieldType(0, out _));
            }
        }

        // evidence/r-sql-1/b-output-names (#38, #50): output column names/types/source provenance on bound expressions.
        using (BoundSelect plan = Prepare(db1, "SELECT id + 1, name & 'x', id FROM L"))
        {
            Assert.Equal("Expr1000", plan.Columns[0].Name);
            Assert.Equal(4, plan.Columns[0].FieldType);
            Assert.Equal("L", plan.Columns[0].SourceTable);
            Assert.Equal("id", plan.Columns[0].SourceField);
            Assert.Equal("Expr1001", plan.Columns[1].Name);
            Assert.Equal(10, plan.Columns[1].FieldType);
            Assert.Equal("L", plan.Columns[1].SourceTable);
            Assert.Equal("name", plan.Columns[1].SourceField);
        }

        // evidence/r-sql-1/order-nulls-text (#66): SELECT id AS t, t AS x FROM S ORDER BY t binds x to S.id while ORDER BY t sorts by S.t.
        using (BoundSelect plan = Prepare(db1, "SELECT id AS t, t AS x FROM S WHERE id <= 3 ORDER BY t"))
        {
            Assert.Equal("S", plan.Columns[1].SourceTable);
            Assert.Equal("id", plan.Columns[1].SourceField);
            Assert.Equal(4, plan.Columns[1].FieldType);
            Assert.Equal(4, plan.Columns[1].Size);
        }
        var aliased = ReadRows(db1, "SELECT id AS t, t AS x FROM S WHERE id IN (1, 2, 13) ORDER BY t");
        Assert.Equal(3, aliased.Count);
        Assert.Equal([1, 1], aliased[0]);   // t = Null
        Assert.Equal([2, 2], aliased[1]);   // t = ""
        Assert.Equal([13, 13], aliased[2]); // t = " abc"

        // evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion (b14a7ad016.a1 calls 24-28):
        // in a plain single-table SELECT, WHERE resolves to the base table column rather than the shadowing SELECT alias.
        using (BoundSelect wherePlan = Prepare(db1, "SELECT id AS t FROM S WHERE t = 'a'"))
        {
            Assert.Single(wherePlan.Columns);
            Assert.Equal("t", wherePlan.Columns[0].Name);
            Assert.Equal("id", wherePlan.Columns[0].SourceField);
        }
        var whereFiltered = ReadRows(db1, "SELECT id AS t FROM S WHERE t = ' abc'");
        Assert.Single(whereFiltered);
        Assert.Equal(13, whereFiltered[0][0]);

        // Refused AliasShadowsColumn neighbours stay refused (compound expression, forward reference, DISTINCT+WHERE, GROUP BY+WHERE, undeclared-param target, multi-hop chain).
        AssertBindNotModelled(db1, "SELECT id AS t, t + 1 AS x FROM S", "NotModelled.AliasShadowsColumn");
        AssertBindNotModelled(db1, "SELECT t AS x, id AS t FROM S", "NotModelled.AliasShadowsColumn");
        AssertBindNotModelled(db1, "SELECT DISTINCT id AS t FROM S WHERE t = 'a'", "NotModelled.AliasShadowsColumn");
        AssertBindNotModelled(db1, "SELECT id AS t FROM S WHERE t = 'a' GROUP BY id", "NotModelled.AliasShadowsColumn");
        AssertBindNotModelled(db1, "SELECT nosuch AS t, t AS x FROM S", "NotModelled.AliasShadowsColumn");
        AssertBindNotModelled(db1, "SELECT id AS t, t AS m, m AS x FROM S", "NotModelled.AliasShadowsColumn");
    }

    // ---- Rule 7: Indexed GROUP BY physical scan order (FLG/FLI) ----------------------------------------------------

    [Fact]
    public void Rule7_IndexedGroupByPhysicalScan_MatchesFoldScanAndFoldDoubleLargeGroups()
    {
        // evidence/r-par-1/fold-double-large-groups (#55/#59) & r-q-expr-sql/fold-scan-FLG/FLI:
        // indexed GROUP BY over FLI uses physical page scan order (matching ACE bit-for-bit).
        var db = new SqlFixture(Par1Fold2Sha);
        var fli = ReadRows(db, "SELECT g, Sum(d) AS s FROM FLI GROUP BY g");
        Assert.Equal(3, fli.Count);
        Assert.Equal(1, fli[0][0]);
        Assert.Equal(2, fli[1][0]);
        Assert.Equal(3, fli[2][0]);
        Assert.Equal(9007199254740992.0, Convert.ToDouble(fli[0][1]));
        Assert.Equal(9007199254745088.0, Convert.ToDouble(fli[1][1]));
        Assert.Equal(1360.0, Convert.ToDouble(fli[2][1]));

        // Book v1.3 RC-66: filtered indexed GROUP BY (WHERE on indexed group key) executes deterministically in physical scan order.
        var fliFiltered = ReadRows(db, "SELECT g, Sum(d) AS s FROM FLI WHERE g >= 2 GROUP BY g");
        Assert.Equal(2, fliFiltered.Count);
        Assert.Equal(2, fliFiltered[0][0]);
        Assert.Equal(3, fliFiltered[1][0]);
        Assert.Equal(9007199254745088.0, Convert.ToDouble(fliFiltered[0][1]));
        Assert.Equal(1360.0, Convert.ToDouble(fliFiltered[1][1]));
    }

    // ---- Rule 8: act-owneraccess-routes (#8..#63) ------------------------------------------------------------------

    [Theory]
    [InlineData(Sql1AccdbMainSha)]
    [InlineData(Rq32MdbSha)]
    public void Rule8_ActOwnerAccessRoutes_InsertSelectWithPkAndOwnerAccessOption(string fixtureSha)
    {
        // evidence/r-q-expr-sql/act-owneraccess-routes (#8..#63 ACCDB, #148..#203 MDB):
        using var db = new WritableSqlFixture(fixtureSha);
        ActionOutcome c1 = ActionExecutor.Execute("CREATE TABLE Ow (ID LONG CONSTRAINT PK_Ow PRIMARY KEY, V LONG)", db, options: 128);
        Assert.True(c1.Succeeded, c1.Failure?.ToString());
        ActionOutcome c2 = ActionExecutor.Execute("CREATE TABLE Ow2 (ID LONG CONSTRAINT PK_Ow2 PRIMARY KEY, V LONG)", db, options: 128);
        Assert.True(c2.Succeeded, c2.Failure?.ToString());
        ActionOutcome i1 = ActionExecutor.Execute("INSERT INTO Ow VALUES (1, 10)", db, options: 128);
        Assert.True(i1.Succeeded, i1.Failure?.ToString());
        ActionOutcome i2 = ActionExecutor.Execute("INSERT INTO Ow VALUES (2, 20)", db, options: 128);
        Assert.True(i2.Succeeded, i2.Failure?.ToString());

        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO Ow2 (ID, V) SELECT ID, V FROM Ow WITH OWNERACCESS OPTION", db, options: 128);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        Assert.Equal(2, ins.RecordsAffected);

        var rows = db.ReadSelect("SELECT ID, V FROM Ow2 ORDER BY ID");
        Assert.Equal(2, rows.Count);
        Assert.Equal("1", rows[0][0].Integer);
        Assert.Equal("10", rows[0][1].Integer);
        Assert.Equal("2", rows[1][0].Integer);
        Assert.Equal("20", rows[1][1].Integer);
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(plan);
        return plan!;
    }

    private static List<object?[]> ReadRows(ISqlDatabase db, string sql)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        var rows = new List<object?[]>();
        for (MoveOutcome move = cursor!.MoveFirst(); move == MoveOutcome.Moved; move = cursor.MoveNext())
        {
            var row = new object?[plan.Columns.Count];
            for (int c = 0; c < row.Length; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[c] = Unbox(v);
            }
            rows.Add(row);
        }
        Assert.Null(cursor.FetchFailure);
        return rows;
    }

    private static object? Unbox(in NativeVariant v) => (VarType)v.Vt switch
    {
        VarType.Null or VarType.Empty => null,
        VarType.I2 => (int)(short)v.Int64,
        VarType.I4 => (int)v.Int64,
        VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64),
        VarType.R8 => v.Double,
        VarType.Currency => decimal.FromOACurrency(v.Int64),
        VarType.Bstr => Bstrs.Chars(v.Pointer).ToString(),
        VarType.Bool => (short)v.Int64 != 0,
        VarType.I8 => v.Int64,
        _ => v.Vt.ToString(),
    };

    private static void AssertReadNotModelled(ISqlDatabase db, string sql, string expectedName)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);
        Assert.Equal(MoveOutcome.Moved, cursor!.MoveFirst());
        Assert.False(cursor.Read(0, out _, out SqlFailure? readFail), $"Expected {expectedName} for: {sql}");
        Assert.NotNull(readFail);
        Assert.Equal(expectedName, readFail!.NotModelled);
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string expectedName)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(cursor);
        Assert.NotNull(fail);
        Assert.True(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(expectedName, fail.NotModelled);
    }

    private static void AssertBindNotModelled(ISqlDatabase db, string sql, string expectedName)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.True(fail!.IsNotModelled, fail.ToString());
        Assert.Equal(expectedName, fail.NotModelled);
    }
}
