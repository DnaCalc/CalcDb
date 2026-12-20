using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 146 Track 1 SQL tests (<c>R-DAO-1</c>, <c>R-SQL-2</c>, <c>R-CAT-1</c>, <c>W-07/ddl-full-coverage</c>):
/// <list type="bullet">
///   <item>Saved ACCDB DAO <c>QBiIns.Execute(128)</c> BigInt parameter execution and negative boundaries
///   (<c>evidence/r-q47-bigint-expr-edges/bi-params-dao-querydef-accdb</c>, <c>20a9cbf2ff.a2</c> calls 184–225).</item>
///   <item>Cleanly-decided syntax/error rules and honest <c>NotModelled.*</c> boundaries across the four
///   <c>r-def-expr-sql</c> DDL probes (<c>evidence/r-def-expr-sql/ddl-drop-and-missing-objects</c>,
///   <c>evidence/r-def-expr-sql/ddl-counter-seed-increment</c>,
///   <c>evidence/r-def-expr-sql/ddl-column-clauses</c>,
///   <c>evidence/r-def-expr-sql/ddl-name-and-size-limits</c>).</item>
/// </list>
/// </summary>
public sealed class Wave146QBiInsAndDefDdlTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const int DbFailOnError = 128;

    private static WritableSqlFixture OpenEmptyAccdb() =>
        new(ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha));

    private static NativeVariant I4(int value) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)value };

    private static NativeVariant I8(long value) => new() { Vt = (ushort)VarType.I8, Int64 = value };

    private static NativeVariant NullVar() => new() { Vt = (ushort)VarType.Null };

    private static BoundAction BindAction(string sql, WritableSqlFixture db)
    {
        ActionSyntax? syntax = ActionParser.Parse(sql, out SqlFailure? parseFail);
        Assert.Null(parseFail);
        Assert.NotNull(syntax);
        BoundAction? plan = BoundAction.Bind(syntax!, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);
        return plan!;
    }

    [Fact]
    public void QBiIns_recorded_saved_dao_insert_values_writes_zero_bigint_and_matches_20a9cbf2ff()
    {
        using WritableSqlFixture db = OpenEmptyAccdb();
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B BIGINT)", db, DbFailOnError).Succeeded);

        const string sql = "PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, pv);";
        using (BoundAction plan = BindAction(sql, db))
        {
            ActionOutcome outcome = ActionExecutor.Execute(
                plan,
                db,
                options: DbFailOnError,
                parameters: [I4(99), I8(9223372036854775806L)],
                source: ActionErrorSource.QueryDef,
                allowRecordedDaoBigIntParameters: true);
            Assert.Null(outcome.Failure);
            Assert.True(outcome.Succeeded);
            Assert.Equal(1, outcome.RecordsAffected);
        }

        using BoundSelect? selPlan = BoundSelect.Prepare("SELECT ID, B FROM T WHERE ID = 99", db, out SqlFailure? selBindFail);
        Assert.Null(selBindFail);
        using SelectCursor? rs = SelectCursor.Open(selPlan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(rs);
        Assert.Equal(MoveOutcome.Moved, rs!.MoveFirst());
        Assert.True(rs.Read(0, out NativeVariant idVar, out SqlFailure? f0), f0?.ToString());
        Assert.True(rs.Read(1, out NativeVariant bVar, out SqlFailure? f1), f1?.ToString());
        Assert.Equal((ushort)VarType.I4, idVar.Vt);
        Assert.Equal(99, (int)idVar.Int64);
        Assert.Equal((ushort)VarType.I8, bVar.Vt);
        Assert.Equal(0L, bVar.Int64);
        Assert.Equal(MoveOutcome.ReachedBoundary, rs.MoveNext());
    }

    [Fact]
    public void QBiIns_unrecorded_neighbours_stay_refused_by_name()
    {
        using WritableSqlFixture db = OpenEmptyAccdb();
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, B BIGINT)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (1, 10)", db, DbFailOnError).Succeeded);

        const string qInsSql = "PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, pv);";
        using (BoundAction plan = BindAction(qInsSql, db))
        {
            // Gate flag false (e.g. temp QueryDef, exclusive, MDB, BeginTrans)
            ActionOutcome flagOff = ActionExecutor.Execute(plan, db, DbFailOnError, [I4(2), I8(123L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: false);
            Assert.Equal("NotModelled.BigIntParameterExecution", flagOff.Failure?.NotModelled);

            // Non-QueryDef route (Database / ADO)
            ActionOutcome adoRoute = ActionExecutor.Execute(plan, db, DbFailOnError, [I4(2), I8(123L)], ActionErrorSource.AdoCommand, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", adoRoute.Failure?.NotModelled);

            // Options without dbFailOnError (options == 0)
            ActionOutcome noFailOnErr = ActionExecutor.Execute(plan, db, 0, [I4(2), I8(123L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", noFailOnErr.Failure?.NotModelled);

            // VT_NULL on BigInt parameter is unprobed for QBiIns
            ActionOutcome nullBigInt = ActionExecutor.Execute(plan, db, DbFailOnError, [I4(2), NullVar()], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", nullBigInt.Failure?.NotModelled);

            // abortOnSuccess (Recordset.Open action probe)
            ActionOutcome abortProbe = ActionExecutor.Execute(plan, db, DbFailOnError, [I4(2), I8(123L)], ActionErrorSource.QueryDef, abortOnSuccess: true, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", abortProbe.Failure?.NotModelled);
        }

        // UPDATE with BigInt parameter
        using (BoundAction upd = BindAction("PARAMETERS pid Long, pv BigInt; UPDATE T SET B = pv WHERE ID = pid;", db))
        {
            ActionOutcome r = ActionExecutor.Execute(upd, db, DbFailOnError, [I4(1), I8(5L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // DELETE with BigInt parameter
        using (BoundAction del = BindAction("PARAMETERS pv BigInt; DELETE FROM T WHERE B = pv;", db))
        {
            ActionOutcome r = ActionExecutor.Execute(del, db, DbFailOnError, [I8(10L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // Compound expression referencing BigInt parameter
        using (BoundAction exprPlan = BindAction("PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, pv + 1);", db))
        {
            ActionOutcome r = ActionExecutor.Execute(exprPlan, db, DbFailOnError, [I4(3), I8(5L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // BigInt parameter targeting a non-BigInt (Long) column
        using (BoundAction wrongCol = BindAction("PARAMETERS pv BigInt; INSERT INTO T (ID, B) VALUES (pv, 0);", db))
        {
            ActionOutcome r = ActionExecutor.Execute(wrongCol, db, DbFailOnError, [I8(4L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // Unused declared BigInt parameter
        using (BoundAction unused = BindAction("PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, 0);", db))
        {
            ActionOutcome r = ActionExecutor.Execute(unused, db, DbFailOnError, [I4(5), I8(9L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // Multiple BigInt parameters in one INSERT VALUES
        using (BoundAction twoBigInts = BindAction("PARAMETERS pid Long, pv1 BigInt, pv2 BigInt; INSERT INTO T (ID, B) VALUES (pid, pv1);", db))
        {
            ActionOutcome r = ActionExecutor.Execute(twoBigInts, db, DbFailOnError, [I4(6), I8(1L), I8(2L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // Mixed non-Long (Double) + BigInt parameters
        using (BoundAction mixedType = BindAction("PARAMETERS pd Double, pv BigInt; INSERT INTO T (ID, B) VALUES (pd, pv);", db))
        {
            var r8 = new NativeVariant { Vt = (ushort)VarType.R8, Double = 7.0 };
            ActionOutcome r = ActionExecutor.Execute(mixedType, db, DbFailOnError, [r8, I8(1L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // Single-parameter BigInt (arity != 2)
        using (BoundAction oneParam = BindAction("PARAMETERS pv BigInt; INSERT INTO T (ID, B) VALUES (8, pv);", db))
        {
            ActionOutcome r = ActionExecutor.Execute(oneParam, db, DbFailOnError, [I8(1L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // Omitted explicit column list (INSERT INTO T VALUES (pid, pv))
        using (BoundAction noColList = BindAction("PARAMETERS pid Long, pv BigInt; INSERT INTO T VALUES (pid, pv);", db))
        {
            ActionOutcome r = ActionExecutor.Execute(noColList, db, DbFailOnError, [I4(9), I8(1L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // WITH OWNERACCESS OPTION
        using (BoundAction ownerAccess = BindAction("PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pid, pv) WITH OWNERACCESS OPTION;", db))
        {
            ActionOutcome r = ActionExecutor.Execute(ownerAccess, db, DbFailOnError, [I4(10), I8(1L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // Unused BigInt parameter (useCount == 0)
        using (BoundAction unusedParam = BindAction("PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID) VALUES (pid);", db))
        {
            ActionOutcome r = ActionExecutor.Execute(unusedParam, db, DbFailOnError, [I4(11), I8(1L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }

        // Repeated BigInt parameter across non-BIGINT + BIGINT columns
        using (BoundAction dupUse = BindAction("PARAMETERS pid Long, pv BigInt; INSERT INTO T (ID, B) VALUES (pv, pv);", db))
        {
            ActionOutcome r = ActionExecutor.Execute(dupUse, db, DbFailOnError, [I4(12), I8(1L)], ActionErrorSource.QueryDef, allowRecordedDaoBigIntParameters: true);
            Assert.Equal("NotModelled.BigIntParameterExecution", r.Failure?.NotModelled);
        }
    }

    [Fact]
    public void Def_expr_sql_ddl_decided_rules_and_unrecorded_page_layout_boundaries_hold()
    {
        using WritableSqlFixture db = OpenEmptyAccdb();

        // 1. evidence/r-def-expr-sql/ddl-drop-and-missing-objects (523ec80d33.a1)
        Assert.True(ActionExecutor.Execute("CREATE TABLE Dp1 (A LONG CONSTRAINT PK_Dp1 PRIMARY KEY)", db, DbFailOnError).Succeeded);
        // Call 12: CREATE TABLE with named FK and no PK (recorded in r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb p1).
        Assert.True(ActionExecutor.Execute("CREATE TABLE Dp2 (B LONG, CONSTRAINT FK_Dp2 FOREIGN KEY (B) REFERENCES Dp1 (A))", db, DbFailOnError).Succeeded);
        // Decided syntax/error rules: 3376, 3295, 3755, 3381.
        Assert.Equal(3376, ActionExecutor.Execute("DROP TABLE Nope", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3295, ActionExecutor.Execute("DROP TABLE IF EXISTS Nope", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3295, ActionExecutor.Execute("DROP VIEW Nope", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3295, ActionExecutor.Execute("DROP PROCEDURE Nope", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3755, ActionExecutor.Execute("ALTER TABLE Dp1 DROP CONSTRAINT Nope", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3381, ActionExecutor.Execute("ALTER TABLE Dp1 DROP COLUMN Nope", db, DbFailOnError).Failure?.Number);
        // Multi-table DROP TABLE with a missing table (partial rollback unrecorded) stays refused by name.
        Assert.Equal("NotModelled.DdlMultiDropTable",
            ActionExecutor.Execute("DROP TABLE Dp1, Nope", db, DbFailOnError).Failure?.NotModelled);

        // 2. evidence/r-def-expr-sql/ddl-counter-seed-increment (8a2e127b47.a1)
        Assert.Equal(3001, ActionExecutor.Execute("CREATE TABLE Cs4 (A COUNTER(1, 0), B LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE Cs8 (A COUNTER(1.5, 1), B LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE Cs10 (A IDENTITY(7, 3), B LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3090, ActionExecutor.Execute("CREATE TABLE Cs11 (A COUNTER(1, 1), C COUNTER(1, 1), B LONG)", db, DbFailOnError).Failure?.Number);
        // Single-arg COUNTER(1) and explicit AutoNumber under non-1 increment (recorded in r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb p1-p3).
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs9 (A COUNTER(1), B LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs1 (A COUNTER(100, 5), B LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs1 (B) VALUES (1)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs1 (A, B) VALUES (50, 3)", db, DbFailOnError).Succeeded);

        // 3. evidence/r-def-expr-sql/ddl-column-clauses (daabe1a05f.a1)
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc0 (A LONG NOT NULL)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc1 (A LONG NULL)", db, DbFailOnError).Succeeded);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc2 (A LONG DEFAULT 5)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc3 (A TEXT(10) DEFAULT 'x')", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc4 (A LONG NOT NULL DEFAULT 5)", db, DbFailOnError).Failure?.Number);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc5 (A LONG CONSTRAINT PK_Cc5 PRIMARY KEY)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc6 (A LONG PRIMARY KEY)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc7 (A LONG, B LONG, CONSTRAINT PK_Cc7 PRIMARY KEY (A, B))", db, DbFailOnError).Succeeded);
        Assert.Equal(3289, ActionExecutor.Execute("CREATE TABLE Cc8 (A LONG, B LONG, CONSTRAINT PK_Cc8 PRIMARY KEY (A DESC, B ASC))", db, DbFailOnError).Failure?.Number);
        // Call 52 (Cc9): 2-column unnamed UNIQUE without PK is now admitted (evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb p2).
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc9 (A LONG, B LONG, UNIQUE (A, B))", db, DbFailOnError).Succeeded);
        Assert.Equal(3283, ActionExecutor.Execute("CREATE TABLE Cc12 (A LONG PRIMARY KEY, B LONG PRIMARY KEY)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3283, ActionExecutor.Execute("CREATE TABLE Cc13 (A LONG PRIMARY KEY, CONSTRAINT PK2 PRIMARY KEY (A))", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE Cc14 (A LONG, INDEX IX_A (A))", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3289, ActionExecutor.Execute("CREATE TABLE Cc15 (A LONG, B LONG, CONSTRAINT CK_15 CHECK (A > B))", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc16 (A LONG CHECK (A > 0))", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE Cc17 (A LONG,)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE Cc18 ()", db, DbFailOnError).Failure?.Number);
        // Call 102 (Cc19): 0-column CREATE TABLE is now admitted (evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb accdb-p2, mdb-p2).
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc19", db, DbFailOnError).Succeeded);
        Assert.Equal(3380, ActionExecutor.Execute("CREATE TABLE Cc20 (A LONG, A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3380, ActionExecutor.Execute("CREATE TABLE Cc21 (A LONG, a LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE Cc22 (A)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc23 (A LONG B LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc24 (A TEXT(10) COLLATE X)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc25 (A LONG COMMENT 'x')", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc26 (A LONG AUTO_INCREMENT)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc27 (A LONG IDENTITY)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc28 (A LONG UNSIGNED)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc32 (A LONG GENERATED ALWAYS AS (1))", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE Cc33 (A LONG, B AS (A + 1))", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE Cc34 (A LONG NOT NULL NULL)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE Cc35 (A LONG, B LONG, PRIMARY KEY (A) PRIMARY KEY (B))", db, DbFailOnError).Failure?.Number);

        // 4. evidence/r-def-expr-sql/ddl-name-and-size-limits (24eb350589.a1)
        string name64 = new('T', 64);
        string name65 = new('T', 65);
        Assert.True(ActionExecutor.Execute($"CREATE TABLE {name64} (A LONG)", db, DbFailOnError).Succeeded);
        Assert.Equal(3125, ActionExecutor.Execute($"CREATE TABLE {name65} (A LONG)", db, DbFailOnError).Failure?.Number);
        // Call 37: named single-column Long UNIQUE without PK (recorded in r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb p3).
        string k64 = new('K', 64);
        string k65 = new('K', 65);
        Assert.True(ActionExecutor.Execute($"CREATE TABLE Nl3 (A LONG, CONSTRAINT {k64} UNIQUE (A))", db, DbFailOnError).Succeeded);
        Assert.Equal(3125,
            ActionExecutor.Execute($"CREATE TABLE Nl4 (A LONG, CONSTRAINT {k65} UNIQUE (A))", db, DbFailOnError).Failure?.Number);
        // 255 columns succeeds; 256 fails 3190.
        string cols255 = string.Join(", ", Enumerable.Range(1, 255).Select(i => $"c{i} LONG"));
        string cols256 = string.Join(", ", Enumerable.Range(1, 256).Select(i => $"c{i} LONG"));
        Assert.True(ActionExecutor.Execute($"CREATE TABLE Wc255 ({cols255})", db, DbFailOnError).Succeeded);
        Assert.Equal(3190, ActionExecutor.Execute($"CREATE TABLE Wc256 ({cols256})", db, DbFailOnError).Failure?.Number);
        // 10-col ascending Long index succeeds (evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb p1,
        // evidence/r-def-expr-sql/ddl-name-and-size-limits call 102); 11-col index fails 3277 (call 107).
        string cols12 = string.Join(", ", Enumerable.Range(1, 12).Select(i => $"c{i} LONG"));
        Assert.True(ActionExecutor.Execute($"CREATE TABLE Wi ({cols12})", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_W10 ON Wi (c1, c2, c3, c4, c5, c6, c7, c8, c9, c10)", db, DbFailOnError).Succeeded);
        Assert.Equal(3277,
            ActionExecutor.Execute("CREATE INDEX IX_W11 ON Wi (c1, c2, c3, c4, c5, c6, c7, c8, c9, c10, c11)", db, DbFailOnError).Failure?.Number);
        // Special table name syntax/error boundaries (calls 282-437).
        Assert.True(ActionExecutor.Execute("CREATE TABLE [a b] (A LONG)", db, DbFailOnError).Succeeded);
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE [a.b] (A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE [a!b] (A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE [a]]b] (A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE [ a] (A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.True(ActionExecutor.Execute("CREATE TABLE [a ] (A LONG)", db, DbFailOnError).Succeeded);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE [] (A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE [ ] (A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE [a\u0000b] (A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE [a\u0009b] (A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.Equal(3125, ActionExecutor.Execute("CREATE TABLE [a\r\nb] (A LONG)", db, DbFailOnError).Failure?.Number);
        Assert.True(ActionExecutor.Execute("CREATE TABLE [Tä€] (A LONG)", db, DbFailOnError).Succeeded);
        Assert.Equal(3290, ActionExecutor.Execute("CREATE TABLE [T`T] (A LONG)", db, DbFailOnError).Failure?.Number);
    }
}
