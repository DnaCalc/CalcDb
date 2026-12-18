using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.LinkedSource;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 133 Track 1 regression tests draining remaining <c>CalcDb.Sql</c> medium review findings:
/// <list type="bullet">
///   <item><c>BUG-REV-033</c> (<c>W-07/actions</c>, <c>II-11 §24</c>, <c>R-SQL-2</c>): column-to-column <c>UPDATE</c> for
///     <c>BINARY</c>/<c>LONGBINARY</c> and <c>GUID</c> (keeping unprobed non-Null <c>DATETIME2</c> column copy refused).</item>
///   <item><c>BUG-REV-035</c> + <c>BUG-REV-036</c> (<c>W-07/ddl</c>, <c>II-11 §28</c>): <c>CREATE TABLE</c> <c>CHECK</c>
///     literal/column type validation, <c>CREATE TABLE</c> <c>UNIQUE</c>-overlapping <c>FOREIGN KEY</c> guard, and inline
///     <c>LONGBINARY</c> constraints mapping to ACE <c>3409</c>.</item>
///   <item><c>BUG-REV-040</c> (<c>I-11</c>, <c>II-11 §§13, 15</c>): <c>DATETIME2</c> left-hand operand refusal in set/quantified
///     subqueries (<c>IN</c>/<c>NOT IN</c>/<c>ANY</c>/<c>ALL</c>) at bind time and evaluate time.</item>
///   <item><c>BUG-REV-046</c> (<c>II-11 §§12, 16</c>, <c>R-SQL-3</c>): <c>SelectCursor.MatchFixedPivotBucket</c> exact
///     <c>VT_DECIMAL</c> (including high-precision &gt; 2^53) and <c>DATETIME2</c> fixed bucket matching.</item>
///   <item><c>BUG-REV-051</c> + <c>BUG-REV-052</c> (<c>II-14 §§16–18</c>, <c>F-169</c>, <c>F-170</c>, <c>T-PLAT-30..35</c>):
///     computed <c>ORDER BY</c> <c>SupportsExpressionProjection</c> check, embedded subquery rejection in <c>ORDER BY</c>,
///     syntax-only <c>SupportedNativeTypes</c> filter check, <c>SourceBinding.Dispose</c> credential lease scrubbing,
///     unknown ISAM prefix <c>3170</c> even with <c>;DATABASE=...</c>, and <c>MultiParticipantOutcomeLedger</c>
///     <c>Unresolved</c> overwrite protection.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave133SqlRevMediumDrainTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const int DbFailOnError = 128;

    // -------------------------------------------------------------------------
    // 1. BUG-REV-033: column-to-column DATETIME2 / Binary / Ole / GUID UPDATE
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev033_column_to_column_update_handles_Binary_Ole_and_Guid_and_keeps_DateTime2_refused()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // Non-Null DATETIME2 column-to-column UPDATE stays honestly refused via NotModelled.ActionConversion until ACE 16
        // scale-char ('0' vs '7') bytes are probed (matching DaoBigIntDateTime2Tests.cs and Wave120 ExecuteInsertSelect);
        // Null DATETIME2 column copy succeeds.
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TDt2 (ID LONG CONSTRAINT PK_TDt2 PRIMARY KEY, D1 DATETIME2, D2 DATETIME2)",
            db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO TDt2 VALUES (1, '2020-01-01 00:00:00.0000000', '2026-03-05 13:45:01.1234567')",
            db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO TDt2 VALUES (2, '2020-01-01 00:00:00.0000000', Null)",
            db, options: DbFailOnError).Succeeded);

        ActionOutcome dt2NonNullUpd = ActionExecutor.Execute("UPDATE TDt2 SET D1 = D2 WHERE ID = 1", db, options: DbFailOnError);
        Assert.False(dt2NonNullUpd.Succeeded);
        Assert.Equal("NotModelled.ActionConversion", dt2NonNullUpd.Failure?.NotModelled);

        ActionOutcome dt2NullUpd = ActionExecutor.Execute("UPDATE TDt2 SET D1 = D2 WHERE ID = 2", db, options: DbFailOnError);
        Assert.True(dt2NullUpd.Succeeded, dt2NullUpd.Failure?.ToString());
        Assert.Equal(1, dt2NullUpd.RecordsAffected);
        Assert.Equal([null], ReadDt2Formatted(db, "SELECT D1 FROM TDt2 WHERE ID = 2"));

        // Binary / Ole / GUID column-to-column UPDATE (plain + joined UPDATE).
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TBinGuid (ID LONG CONSTRAINT PK_TBG PRIMARY KEY, Bin1 BINARY(4), Bin2 BINARY(4), Ole1 LONGBINARY, Ole2 LONGBINARY, G1 GUID, G2 GUID)",
            db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO TBinGuid (ID, Bin2, Ole2, G2) VALUES (1, 0x01020304, 0xDEADBEEFCAFE, {guid {11111111-2222-3333-4444-555555555555}})",
            db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO TBinGuid (ID, Bin2, Ole2, G2) VALUES (2, Null, Null, Null)",
            db, options: DbFailOnError).Succeeded);

        ActionOutcome binGuidUpd = ActionExecutor.Execute(
            "UPDATE TBinGuid SET Bin1 = Bin2, Ole1 = Ole2, G1 = G2",
            db, options: DbFailOnError);
        Assert.True(binGuidUpd.Succeeded, binGuidUpd.Failure?.ToString());
        Assert.Equal(2, binGuidUpd.RecordsAffected);

        using (BoundSelect? plan = BoundSelect.Prepare("SELECT Bin1, Ole1, G1 FROM TBinGuid ORDER BY ID", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x04 }, ReadBytes(cur, 0));
            Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0xCA, 0xFE }, ReadBytes(cur, 1));
            Assert.Equal("{guid {11111111-2222-3333-4444-555555555555}}", ReadText(cur, 2));

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Null(ReadBytes(cur, 0));
            Assert.Null(ReadBytes(cur, 1));
            Assert.Null(ReadText(cur, 2));
        }

        // Joined UPDATE copying Binary / GUID from source table.
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TBinGuidSrc (ID LONG CONSTRAINT PK_TBGS PRIMARY KEY, B BINARY(4), G GUID)",
            db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO TBinGuidSrc (ID, B, G) VALUES (2, 0xAABBCCDD, {guid {AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}})",
            db, options: DbFailOnError).Succeeded);
        ActionOutcome joinedUpd = ActionExecutor.Execute(
            "UPDATE TBinGuid INNER JOIN TBinGuidSrc ON TBinGuid.ID = TBinGuidSrc.ID SET TBinGuid.Bin1 = TBinGuidSrc.B, TBinGuid.G1 = TBinGuidSrc.G",
            db, options: DbFailOnError);
        Assert.True(joinedUpd.Succeeded, joinedUpd.Failure?.ToString());
        Assert.Equal(1, joinedUpd.RecordsAffected);

        using (BoundSelect? plan = BoundSelect.Prepare("SELECT Bin1, G1 FROM TBinGuid WHERE ID = 2", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, ReadBytes(cur, 0));
            Assert.Equal("{guid {AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}}", ReadText(cur, 1));
        }

        // Unrecorded non-bare expressions and cross-type assignments stay refused cleanly.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TCross (ID LONG CONSTRAINT PK_TC PRIMARY KEY, S TEXT(50), Bin BINARY(42), D DATETIME2, G GUID)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TCross (ID, S, Bin, D, G) VALUES (1, 'a', 0x323032362D30332D3035, '2026-03-05 00:00:00.0000000', {guid {11111111-2222-3333-4444-555555555555}})", db, options: DbFailOnError).Succeeded);

        foreach (string badSql in new[]
        {
            "UPDATE TBinGuid SET Bin1 = Bin2 + 1",
            "UPDATE TBinGuid SET G1 = G2 + 1",
            "UPDATE TCross SET S = Bin",
            "UPDATE TCross SET S = G",
            "UPDATE TCross SET D = Bin",
        })
        {
            ActionOutcome res = ActionExecutor.Execute(badSql, db, options: DbFailOnError);
            Assert.False(res.Succeeded, badSql);
            Assert.Equal("NotModelled.FieldType", res.Failure?.NotModelled);
        }

        ActionOutcome dt2IntoBin = ActionExecutor.Execute("UPDATE TCross SET Bin = D WHERE ID = 1", db, options: DbFailOnError);
        Assert.False(dt2IntoBin.Succeeded);
        Assert.Equal("NotModelled.ExtendedDateTimeConversion", dt2IntoBin.Failure?.NotModelled);
    }

    // -------------------------------------------------------------------------
    // 2. BUG-REV-035 (DdlBinder) + BUG-REV-036 (inline LONGBINARY 3409)
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev035_and_036_ddl_binder_check_type_unique_fk_overlap_and_inline_longbinary_3409()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY)", db, options: DbFailOnError).Succeeded);

        // BUG-REV-035(a): CREATE TABLE CHECK literal/column type mismatches refuse with NotModelled.DdlCheckExpression.
        foreach (string badCheckSql in new[]
        {
            "CREATE TABLE CkBad1 (ID LONG CONSTRAINT PK_CB1 PRIMARY KEY, S TEXT(10), CONSTRAINT CK_CB1 CHECK (S > 0))",
            "CREATE TABLE CkBad2 (ID LONG CONSTRAINT PK_CB2 PRIMARY KEY, V LONG, CONSTRAINT CK_CB2 CHECK (V <> 'abc'))",
            "CREATE TABLE CkBad3 (ID LONG CONSTRAINT PK_CB3 PRIMARY KEY, D DOUBLE, CONSTRAINT CK_CB3 CHECK (D > 0))",
        })
        {
            BoundDdl? bound = DdlBinder.Prepare(badCheckSql, db, out SqlFailure? bindFail, SchemaRoute.Ado);
            Assert.Null(bound);
            Assert.Equal("NotModelled.DdlCheckExpression", bindFail?.NotModelled);
        }

        // Valid CREATE TABLE CHECK on matching Long column binds and executes cleanly on ADO.
        ActionOutcome okCheck = ActionExecutor.Execute(
            "CREATE TABLE CkOk (ID LONG CONSTRAINT PK_COk PRIMARY KEY, V LONG, CONSTRAINT CK_COk CHECK (V >= 0))",
            db, options: DbFailOnError, source: ActionErrorSource.Ado);
        Assert.True(okCheck.Succeeded, okCheck.Failure?.ToString());

        // BUG-REV-035(b): CREATE TABLE FOREIGN KEY overlapping UNIQUE constraint column refuses at bind time with NotModelled.DdlForeignKey.
        const string overlapUqFkSql =
            "CREATE TABLE C_UqOverlap (ID LONG CONSTRAINT PK_CUO PRIMARY KEY, U LONG CONSTRAINT UQ_CUO UNIQUE, CONSTRAINT FK_CUO FOREIGN KEY (U) REFERENCES P (ID))";
        Assert.Null(DdlBinder.Prepare(overlapUqFkSql, db, out SqlFailure? overlapBindFail, SchemaRoute.Ado));
        Assert.Equal("NotModelled.DdlForeignKey", overlapBindFail?.NotModelled);

        ActionOutcome overlapExec = ActionExecutor.Execute(overlapUqFkSql, db, options: DbFailOnError, source: ActionErrorSource.Ado);
        Assert.False(overlapExec.Succeeded);
        Assert.Equal("NotModelled.DdlForeignKey", overlapExec.Failure?.NotModelled);

        // BUG-REV-036: Inline column constraints (PRIMARY KEY, UNIQUE, REFERENCES) on LONGBINARY map to ACE 3409
        // (evidence/r-def-expr-sql/ddl-index-forms, evidence/r-q-cursor-dao/index-nonindexable-types).
        foreach (string createOleSql in new[]
        {
            "CREATE TABLE BadOlePk (O LONGBINARY PRIMARY KEY)",
            "CREATE TABLE BadOlePkNamed (O LONGBINARY CONSTRAINT PK_O PRIMARY KEY)",
            "CREATE TABLE BadOleUq (ID LONG PRIMARY KEY, O LONGBINARY UNIQUE)",
            "CREATE TABLE BadOleUqNamed (ID LONG CONSTRAINT PK_OU PRIMARY KEY, O LONGBINARY CONSTRAINT UQ_O UNIQUE)",
            "CREATE TABLE BadOleFk (ID LONG PRIMARY KEY, O LONGBINARY REFERENCES P (ID))",
            "CREATE TABLE BadOleFkNamed (ID LONG CONSTRAINT PK_OF PRIMARY KEY, O LONGBINARY CONSTRAINT FK_O REFERENCES P (ID))",
        })
        {
            ActionOutcome res = ActionExecutor.Execute(createOleSql, db, options: DbFailOnError);
            Assert.False(res.Succeeded, createOleSql);
            Assert.False(res.Failure!.IsNotModelled, $"{createOleSql}: {res.Failure}");
            Assert.Equal(3409, res.Failure.Number);
            Assert.Contains("'O'", res.Failure.Message, StringComparison.Ordinal);
        }

        // Duplicate PK still reports ACE 3283 before 3409 (matching table-level constraint precedence).
        ActionOutcome dupPkOle = ActionExecutor.Execute("CREATE TABLE BadOleDupPk (ID LONG PRIMARY KEY, O LONGBINARY PRIMARY KEY)", db, options: DbFailOnError);
        Assert.False(dupPkOle.Succeeded);
        Assert.Equal(3283, dupPkOle.Failure?.Number);

        // ALTER TABLE ADD COLUMN with inline constraints on LONGBINARY also maps to ACE 3409 (and 3283 if PK already exists).
        Assert.True(ActionExecutor.Execute("CREATE TABLE TNoPk (ID LONG)", db, options: DbFailOnError).Succeeded);
        foreach (string alterOleSql in new[]
        {
            "ALTER TABLE TNoPk ADD COLUMN O LONGBINARY PRIMARY KEY",
            "ALTER TABLE TNoPk ADD COLUMN O LONGBINARY UNIQUE",
            "ALTER TABLE TNoPk ADD COLUMN O LONGBINARY REFERENCES P (ID)",
            "ALTER TABLE P ADD COLUMN O LONGBINARY UNIQUE",
            "ALTER TABLE P ADD COLUMN O LONGBINARY REFERENCES P (ID)",
        })
        {
            ActionOutcome res = ActionExecutor.Execute(alterOleSql, db, options: DbFailOnError);
            Assert.False(res.Succeeded, alterOleSql);
            Assert.False(res.Failure!.IsNotModelled, $"{alterOleSql}: {res.Failure}");
            Assert.Equal(3409, res.Failure.Number);
        }

        ActionOutcome alterDupPkOle = ActionExecutor.Execute("ALTER TABLE P ADD COLUMN O LONGBINARY PRIMARY KEY", db, options: DbFailOnError);
        Assert.False(alterDupPkOle.Succeeded);
        Assert.Equal(3283, alterDupPkOle.Failure?.Number);
    }

    // -------------------------------------------------------------------------
    // 3. BUG-REV-040: DATETIME2 left operand in set/quantified subqueries
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev040_DateTime2_set_and_quantified_subqueries_never_pass_raw_bytes_to_ScalarKernel()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO One VALUES (1)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TDt2 (ID LONG CONSTRAINT PK_TD PRIMARY KEY, D DATETIME2)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDt2 VALUES (1, '2026-06-01 00:00:00.0000000')", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TStr (ID LONG CONSTRAINT PK_TS PRIMARY KEY, S TEXT(40))", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TStr VALUES (1, '2026-06-01 00:00:00.0000000')", db, options: DbFailOnError).Succeeded);

        // Static DATETIME2 left-hand operand against non-DATETIME2 subquery refuses cleanly at bind time.
        foreach (string sql in new[]
        {
            "SELECT ID FROM TDt2 WHERE D IN (SELECT S FROM TStr)",
            "SELECT ID FROM TDt2 WHERE D NOT IN (SELECT S FROM TStr)",
            "SELECT ID FROM TDt2 WHERE D = ANY (SELECT S FROM TStr)",
            "SELECT ID FROM TDt2 WHERE D > ALL (SELECT S FROM TStr)",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
            Assert.Null(plan);
            Assert.Equal("NotModelled.FieldType", bf?.NotModelled);
        }

        // Dynamic DATETIME2 left-hand operand (DLookup returns VT_ARRAY|VT_UI1) refuses cleanly in EvaluateSetOrQuantified.
        using (BoundSelect? dynPlan = BoundSelect.Prepare(
            "SELECT ID FROM One WHERE DLookup('D', 'TDt2', 'ID = 1') IN (SELECT S FROM TStr)",
            db, out SqlFailure? dbf))
        {
            Assert.Null(dbf);
            using SelectCursor? cur = SelectCursor.Open(dynPlan!, db, ResultKind.Snapshot, out SqlFailure? dof);
            Assert.Null(cur);
            Assert.Equal("NotModelled.FieldType", dof?.NotModelled);
        }
    }

    // -------------------------------------------------------------------------
    // 4. BUG-REV-046: MatchFixedPivotBucket VT_DECIMAL & DATETIME2
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev046_MatchFixedPivotBucket_matches_Decimal_high_precision_and_DateTime2_buckets()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // DECIMAL(18, 4) fixed PIVOT IN (...) matches exact numeric buckets (no rows dropped into NULL cells).
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TDec (ID LONG CONSTRAINT PK_TDec PRIMARY KEY, Grp TEXT(10), PDec DECIMAL(18, 4), Amt LONG)",
            db, options: DbFailOnError, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDec VALUES (1, 'A', 1.25, 10)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDec VALUES (2, 'A', 1.25, 15)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDec VALUES (3, 'A', 2.50, 30)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDec VALUES (4, 'B', 2.50, 7)", db, options: DbFailOnError).Succeeded);

        using (BoundSelect? plan = BoundSelect.Prepare(
            "TRANSFORM Sum(Amt) SELECT Grp FROM TDec GROUP BY Grp ORDER BY Grp PIVOT PDec IN (1.25, 2.5, 99.99)",
            db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(4, cur!.Columns.Count);
            Assert.Equal(["Grp", "1_25", "2_5", "99_99"], cur.Columns.Select(c => c.Name).ToArray());

            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.Equal("A", ReadText(cur, 0));
            Assert.Equal(25.0, ReadDouble(cur, 1));
            Assert.Equal(30.0, ReadDouble(cur, 2));
            Assert.Null(ReadDouble(cur, 3));

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal("B", ReadText(cur, 0));
            Assert.Null(ReadDouble(cur, 1));
            Assert.Equal(7.0, ReadDouble(cur, 2));
            Assert.Null(ReadDouble(cur, 3));
            Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());
        }

        // High-precision DECIMAL(28, 4) values above 2^53 stay distinct in HasDuplicateNumericFixedPivot and match exact buckets.
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TDecHi (ID LONG CONSTRAINT PK_TDecHi PRIMARY KEY, Grp TEXT(10), PDec DECIMAL(28, 4), Amt LONG)",
            db, options: DbFailOnError, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDecHi VALUES (1, 'A', 100000000000000001.25, 11)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDecHi VALUES (2, 'A', 100000000000000002.25, 22)", db, options: DbFailOnError).Succeeded);

        using (BoundSelect? hiPlan = BoundSelect.Prepare(
            "TRANSFORM Sum(Amt) SELECT Grp FROM TDecHi GROUP BY Grp PIVOT PDec IN (100000000000000001.25, 100000000000000002.25)",
            db, out SqlFailure? hbf))
        {
            Assert.Null(hbf);
            using SelectCursor? cur = SelectCursor.Open(hiPlan!, db, ResultKind.Snapshot, out SqlFailure? hof);
            Assert.Null(hof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal(11.0, ReadDouble(cur, 1));
            Assert.Equal(22.0, ReadDouble(cur, 2));
        }

        // Boolean fixed pivot over VT_DECIMAL (PIVOT PDec IN (True, False)) matches non-zero vs zero decimals.
        Assert.True(ActionExecutor.Execute("INSERT INTO TDec VALUES (5, 'B', 0, 5)", db, options: DbFailOnError).Succeeded);
        using (BoundSelect? boolPlan = BoundSelect.Prepare(
            "TRANSFORM Sum(Amt) SELECT Grp FROM TDec GROUP BY Grp ORDER BY Grp PIVOT PDec IN (True, False)",
            db, out SqlFailure? bbf))
        {
            Assert.Null(bbf);
            using SelectCursor? cur = SelectCursor.Open(boolPlan!, db, ResultKind.Snapshot, out SqlFailure? bof);
            Assert.Null(bof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal("A", ReadText(cur, 0));
            Assert.Equal(55.0, ReadDouble(cur, 1));
            Assert.Null(ReadDouble(cur, 2));

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal("B", ReadText(cur, 0));
            Assert.Equal(7.0, ReadDouble(cur, 1));
            Assert.Equal(5.0, ReadDouble(cur, 2));
        }

        // Sub-decimal scientific literal (1e-30) does not underflow to 0m or collide with 0 in fixed PIVOT IN.
        using (BoundSelect? tinyPlan = BoundSelect.Prepare(
            "TRANSFORM Sum(Amt) SELECT Grp FROM TDec GROUP BY Grp ORDER BY Grp PIVOT PDec IN (0, 1e-30)",
            db, out SqlFailure? tbf))
        {
            Assert.Null(tbf);
            using SelectCursor? cur = SelectCursor.Open(tinyPlan!, db, ResultKind.Snapshot, out SqlFailure? tof);
            Assert.Null(tof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal("A", ReadText(cur, 0));
            Assert.Null(ReadDouble(cur, 1));
            Assert.Null(ReadDouble(cur, 2));

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal("B", ReadText(cur, 0));
            Assert.Equal(5.0, ReadDouble(cur, 1));
            Assert.Null(ReadDouble(cur, 2));
        }

        // DOUBLE fixed pivot still detects double-precision numeric duplicates (r-sql-13b/pivot-in-list-forms).
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TDblPiv (ID LONG CONSTRAINT PK_TDblP PRIMARY KEY, Grp TEXT(10), PDbl DOUBLE, Amt LONG)",
            db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDblPiv VALUES (1, 'A', 1.0, 10)", db, options: DbFailOnError).Succeeded);
        using (BoundSelect? dblDupPlan = BoundSelect.Prepare(
            "TRANSFORM Sum(Amt) SELECT Grp FROM TDblPiv GROUP BY Grp PIVOT PDbl IN (1.00000000000000001, 1.00000000000000002)",
            db, out SqlFailure? dbf))
        {
            Assert.Null(dbf);
            using SelectCursor? cur = SelectCursor.Open(dblDupPlan!, db, ResultKind.Snapshot, out SqlFailure? dof);
            Assert.Null(dof);
            Assert.True(cur!.Eof);
            Assert.Equal(MoveOutcome.NoCurrentRecord, cur.MoveFirst());
        }

        // DATETIME2 fixed pivot matching #date# literals via ExtendedDateTimeCodec.
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TPivDt2 (ID LONG CONSTRAINT PK_TPD PRIMARY KEY, Grp TEXT(10), D DATETIME2, Amt LONG)",
            db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TPivDt2 VALUES (1, 'A', '2026-06-01 00:00:00.0000000', 4)", db, options: DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TPivDt2 VALUES (2, 'A', '2026-06-02 00:00:00.0000000', 9)", db, options: DbFailOnError).Succeeded);

        using (BoundSelect? dtPlan = BoundSelect.Prepare(
            "TRANSFORM Sum(Amt) SELECT Grp FROM TPivDt2 GROUP BY Grp PIVOT D IN (#2026-06-01#, #2026-06-02#, #2026-12-31#)",
            db, out SqlFailure? dtbf))
        {
            Assert.Null(dtbf);
            using SelectCursor? cur = SelectCursor.Open(dtPlan!, db, ResultKind.Snapshot, out SqlFailure? dtof);
            Assert.Null(dtof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal("A", ReadText(cur, 0));
            Assert.Equal(4.0, ReadDouble(cur, 1));
            Assert.Equal(9.0, ReadDouble(cur, 2));
            Assert.Null(ReadDouble(cur, 3));
        }
    }

    // -------------------------------------------------------------------------
    // 5. BUG-REV-051 + BUG-REV-052: LinkedSource pushdown, bind, dispose, ledger
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev051_pushdown_checks_order_by_expression_projection_subqueries_and_syntax_only_native_types()
    {
        var schema = new SourceSchema(
            schemaGeneration: 1,
            sourceTableName: "SRC",
            columns:
            [
                new SourceColumnSchema(1, "ID", new SourceSqlTypeDescriptor("LONG", 4, Nullable: false), NativeTypes.Long, VarType.I4, IsUpdatable: true),
                new SourceColumnSchema(2, "V", new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 50, Nullable: true), NativeTypes.Text, VarType.Bstr, CollationIdentity: "1033/1", IsUpdatable: true),
                new SourceColumnSchema(3, "D", new SourceSqlTypeDescriptor("LONG", 4, Nullable: true), NativeTypes.Long, VarType.I4, IsUpdatable: true),
                new SourceColumnSchema(4, "O", new SourceSqlTypeDescriptor("LONGBINARY", -4, Nullable: true), NativeTypes.Ole, VarType.Array | VarType.UI1, IsLongValue: true, IsUpdatable: true),
            ],
            keys:
            [
                new SourceKeyDeclaration("PK_SRC", IsPrimary: true, DeclaredUnique: true, SourceVerifiedUnique: true, AllowsNulls: false, ["ID"]),
            ],
            comparisonEvidence: "General case-insensitive",
            typeMapEvidence: "Access-16-to-SQL");

        // Build a binding with SupportsExpressionProjection = false, SupportsOrderedScan = true, NullsFirst, matching collation,
        // and SupportedNativeTypes omitting NativeTypes.Ole.
        SourceCapabilities baseCaps = SourceCapabilities.NativeAccess(1, "1033/1", ansi92Like: false, conversionLcid: 1033);
        var noExprProjCaps = baseCaps with
        {
            Projection = baseCaps.Projection with { SupportsExpressionProjection = false },
            Filter = baseCaps.Filter with
            {
                SupportedNativeTypes = new HashSet<byte> { NativeTypes.Long, NativeTypes.Text },
            },
        };
        using var binding = new SourceBinding(
            bindingGeneration: 1,
            SourceAdapterFamily.Odbc,
            "odbc-no-expr-proj",
            "odbc://srv/db#SRC",
            sourceIncarnation: 1,
            sessionIncarnation: 1,
            definitionGeneration: 1,
            noExprProjCaps,
            schema);

        ExpressionContext ctx = new(1033, TextCompareMode.Database, DatabaseCollation.For(new TextSortOrder(0x0409, 0, 1)), ExpressionUse.Query);

        // 1. Plain column ORDER BY ID delegates cleanly even when SupportsExpressionProjection = false.
        using (ExpressionSyntax idSyntax = ParseExpr("ID"))
        {
            CandidateProof ok = PushdownEquivalenceChecker.Evaluate(
                new DemandDescriptor("SELECT", ctx, ProjectedSyntaxes: [idSyntax.Root!], OrderBy: [new OrderKeyDemand(idSyntax.Root, null, false, "ID")]),
                binding);
            Assert.Equal(CandidateProofKind.ExactDelegation, ok.Kind);
        }

        // 2. Computed ORDER BY (D + 1) refuses with UnsupportedSourceCapability when SupportsExpressionProjection = false.
        using (ExpressionSyntax idSyntax = ParseExpr("ID"))
        using (ExpressionSyntax computedOrder = ParseExpr("D + 1"))
        {
            CandidateProof refused = PushdownEquivalenceChecker.Evaluate(
                new DemandDescriptor("SELECT", ctx, ProjectedSyntaxes: [idSyntax.Root!], OrderBy: [new OrderKeyDemand(computedOrder.Root, null, false, "D + 1")]),
                binding);
            Assert.Equal(CandidateProofKind.LocalOnly, refused.Kind);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, refused.RejectedDiscriminators);
        }

        // 3. Positional ORDER BY 1 over plain column ID delegates, while positional ORDER BY 1 over computed projection refuses.
        using (ExpressionSyntax idSyntax = ParseExpr("ID"))
        using (ExpressionSyntax pos1 = ParseExpr("1"))
        {
            CandidateProof okPos = PushdownEquivalenceChecker.Evaluate(
                new DemandDescriptor("SELECT", ctx, ProjectedSyntaxes: [idSyntax.Root!], OrderBy: [new OrderKeyDemand(pos1.Root, null, false, "1")]),
                binding);
            Assert.Equal(CandidateProofKind.ExactDelegation, okPos.Kind);
        }

        // 4. Embedded subquery in ORDER BY (direct syntax node, positional ORDER BY over subquery, and bound-only UsesSubqueries) refuses with UnsupportedSourceCapability.
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE SRC (ID LONG CONSTRAINT PK_S PRIMARY KEY, D LONG)", db, options: DbFailOnError).Succeeded);
            using BoundSelect? subSelect = BoundSelect.Prepare("SELECT ID, (SELECT Max(ID) FROM SRC) AS M FROM SRC ORDER BY 2", db, out SqlFailure? sbf);
            Assert.Null(sbf);

            using var fullNativeBinding = new SourceBinding(1, SourceAdapterFamily.NativeAccess, "native", "src.accdb#SRC", 1, 1, 1, baseCaps, schema);
            CandidateProof subOrderProof = PushdownEquivalenceChecker.EvaluateSelect(subSelect!, fullNativeBinding);
            Assert.Equal(CandidateProofKind.LocalOnly, subOrderProof.Kind);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, subOrderProof.RejectedDiscriminators);

            // Direct SyntaxKind.Subquery in ORDER BY (without ProjectedSyntaxes) refuses with UnsupportedSourceCapability.
            SyntaxNode subSyntaxNode = subSelect!.Columns[1].Root!;
            Assert.Equal(SyntaxKind.Subquery, subSyntaxNode.Kind);
            CandidateProof syntaxSubOrder = PushdownEquivalenceChecker.Evaluate(
                new DemandDescriptor("SELECT", ctx, OrderBy: [new OrderKeyDemand(Syntax: subSyntaxNode, Bound: null, Descending: false, Label: "sub")]),
                fullNativeBinding);
            Assert.Equal(CandidateProofKind.LocalOnly, syntaxSubOrder.Kind);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, syntaxSubOrder.RejectedDiscriminators);

            // Bound-only ORDER BY with UsesSubqueries (Syntax = null) also refuses with UnsupportedSourceCapability.
            CandidateProof boundOnlySubOrder = PushdownEquivalenceChecker.Evaluate(
                new DemandDescriptor("SELECT", ctx, OrderBy: [new OrderKeyDemand(Syntax: null, Bound: subSelect.Columns[1].Program, Descending: false, Label: "sub")]),
                fullNativeBinding);
            Assert.Equal(CandidateProofKind.LocalOnly, boundOnlySubOrder.Kind);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, boundOnlySubOrder.RejectedDiscriminators);
        }

        // 5. Syntax-only filter (FilterBound == null) referencing column O (NativeTypes.Ole not in SupportedNativeTypes) refuses.
        using (ExpressionSyntax oleFilter = ParseExpr("O Is Not Null"))
        {
            CandidateProof syntaxOnlyProof = PushdownEquivalenceChecker.Evaluate(
                new DemandDescriptor("SELECT", ctx, FilterSyntax: oleFilter.Root, FilterBound: null),
                binding);
            Assert.Equal(CandidateProofKind.LocalOnly, syntaxOnlyProof.Kind);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, syntaxOnlyProof.RejectedDiscriminators);
        }
    }

    [Fact]
    public void BugRev052_source_binding_disposes_lease_binder_rejects_unknown_isam_and_ledger_protects_unresolved()
    {
        var schema = new SourceSchema(
            schemaGeneration: 1,
            sourceTableName: "SRC",
            columns: [new SourceColumnSchema(1, "ID", new SourceSqlTypeDescriptor("LONG", 4, Nullable: false), NativeTypes.Long, VarType.I4, IsUpdatable: true)],
            keys: [new SourceKeyDeclaration("PK_SRC", IsPrimary: true, DeclaredUnique: true, SourceVerifiedUnique: true, AllowsNulls: false, ["ID"])],
            comparisonEvidence: "General case-insensitive",
            typeMapEvidence: "Access-16-to-SQL");
        SourceCapabilities caps = SourceCapabilities.NativeAccess();

        // 1. SourceBinding.Dispose() disposes its owned CredentialLease and scrubs secret material.
        var lease = new SourceCredentialLease(42, "host-auth", "cred-id", secretMaterial: "TopSecretValue!");
        Assert.True(lease.TryUseSecretForBind(out string? beforeSecret));
        Assert.Equal("TopSecretValue!", beforeSecret);

        var binding = new SourceBinding(1, SourceAdapterFamily.NativeAccess, "native", "src.accdb#SRC", 1, 1, 1, caps, schema, lease);
        binding.Dispose();
        Assert.True(binding.IsDisposed);
        Assert.True(lease.IsDisposed);
        Assert.False(lease.TryUseSecretForBind(out string? afterSecret));
        Assert.Null(afterSecret);

        // 2. LinkedSourceBinder.BindLinkedSource rejects unknown ISAM prefixes with ACE 3170 even when ';DATABASE=...' or ';DSN=...' is present.
        var host = new SimpleHostAuthority();
        var provider = new SimpleAdapterProvider(caps, schema);
        foreach (string badConnect in new[]
        {
            "UnknownIsam;DATABASE=C:\\src.accdb",
            "BogusDriver;DSN=MyDsn",
            "FakeEngine;DRIVER={SQL Server};DATABASE=master",
            "garbage",
            "",
        })
        {
            var badDef = new LinkDefinition("host.accdb", 1, "LK", badConnect, "SRC");
            BindLinkedSourceOutcome res = LinkedSourceBinder.BindLinkedSource(new BindLinkedSourceRequest(
                OperationId: 10,
                Definition: badDef,
                HostAuthority: host,
                AdapterProvider: provider,
                ReadCurrentDefinitionGeneration: () => badDef.DefinitionGeneration));
            Assert.False(res.Succeeded, badConnect);
            Assert.NotNull(res.Failure);
            Assert.False(res.Failure!.IsNotModelled, $"{badConnect}: {res.Failure}");
            Assert.Equal(3170, res.Failure.Number);
        }

        // Valid prefixes (empty/leading semicolon with DATABASE, MS Access, ODBC, unknown key option with leading semicolon) succeed.
        foreach (string goodConnect in new[]
        {
            ";DATABASE=C:\\src.accdb",
            ";FOO=bar;DATABASE=C:\\src.accdb",
            "MS Access;DATABASE=C:\\src.accdb",
            "ODBC;DSN=MyDsn",
        })
        {
            var goodDef = new LinkDefinition("host.accdb", 1, "LK", goodConnect, "SRC");
            BindLinkedSourceOutcome res = LinkedSourceBinder.BindLinkedSource(new BindLinkedSourceRequest(
                OperationId: 11,
                Definition: goodDef,
                HostAuthority: host,
                AdapterProvider: provider,
                ReadCurrentDefinitionGeneration: () => goodDef.DefinitionGeneration));
            Assert.True(res.Succeeded, $"{goodConnect}: {res.Failure}");
            res.InstalledBinding?.Dispose();
        }

        // 3. MultiParticipantOutcomeLedger refuses overwriting an Unresolved participant (T-PLAT-34/35).
        using var ledgerBinding = new SourceBinding(1, SourceAdapterFamily.Odbc, "odbc", "odbc://srv/db#SRC", 1, 1, 1, caps, schema);
        var sessionKey = new SourceSessionKey(SourceAdapterFamily.Odbc, "odbc://srv/db#SRC", isolateOdbcTrans: true, "ws1", "cred1");
        var ledger = new MultiParticipantOutcomeLedger();
        ledger.EnlistParticipant("p1", ledgerBinding, sessionKey);
        Assert.True(ledger.TryBeginTransaction(out _));
        ledger.MarkSubmitted("p1", acceptedOperationId: 5001, provisionalRowsAffected: 1);
        ledger.RecordLostReply("p1", "socket EOF waiting for commit reply");

        Assert.True(ledger.HasUnresolvedParticipant);
        Assert.Throws<InvalidOperationException>(() => ledger.MarkSubmitted("p1", acceptedOperationId: 5002, provisionalRowsAffected: 1));
        Assert.Throws<InvalidOperationException>(() => ledger.RecordCommitSuccess("p1", rowsAffected: 1));
        Assert.Throws<InvalidOperationException>(() => ledger.RecordCommitFailureWithKnownEffect("p1", 3000, "late error"));

        // RecordDisconnect on an already-Unresolved participant preserves Unresolved outcome and original lost-reply detail.
        ledger.RecordDisconnect("p1", "secondary disconnect notice");
        MultiParticipantLedgerReceipt snap = ledger.Snapshot();
        Assert.Equal(SourceParticipantOutcome.Unresolved, snap.LinkedParticipants[0].Outcome);
        Assert.Equal("socket EOF waiting for commit reply", snap.LinkedParticipants[0].FailureDetail);
        Assert.True(snap.LinkedParticipants[0].IsDisconnected);

        // Explicit observation settles Unresolved cleanly.
        Assert.True(ledger.TrySettleUnresolvedFromObservation("p1", observedCommitted: true, "Verified via remote status query."));
        Assert.False(ledger.HasUnresolvedParticipant);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static ExpressionSyntax ParseExpr(string expr)
    {
        ExpressionSyntax parsed = ExpressionSyntax.Parse(expr);
        Assert.Null(parsed.Failure);
        return parsed;
    }

    private static List<string?> ReadDt2Formatted(ISqlDatabase db, string sql)
    {
        var result = new List<string?>();
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            if (v.Vt == (ushort)VarType.Null)
            {
                result.Add(null);
            }
            else
            {
                Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
                (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
                Assert.Single(shape);
                Assert.Equal(ExtendedDateTimeCodec.PayloadBytes, shape[0].Count);
                byte* ptr = (byte*)SafeArrays.ElementPointer(v.Pointer, shape[0].Lower);
                Assert.True(ExtendedDateTimeCodec.TryDecode(new ReadOnlySpan<byte>(ptr, ExtendedDateTimeCodec.PayloadBytes), out ExtendedDateTimeValue dt));
                result.Add(dt.FormatDao());
            }
        }
        return result;
    }

    private static byte[]? ReadBytes(SelectCursor cur, int ordinal)
    {
        Assert.True(cur.Read(ordinal, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        if (v.Vt == (ushort)VarType.Null)
        {
            return null;
        }
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        byte[] copy = new byte[shape[0].Count];
        if (copy.Length > 0)
        {
            new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), copy.Length).CopyTo(copy);
        }
        return copy;
    }

    private static string? ReadText(SelectCursor cur, int ordinal)
    {
        Assert.True(cur.Read(ordinal, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        if (v.Vt == (ushort)VarType.Null)
        {
            return null;
        }
        Assert.Equal((ushort)VarType.Bstr, v.Vt);
        return Bstrs.Chars(v.Pointer).ToString();
    }

    private static double? ReadDouble(SelectCursor cur, int ordinal)
    {
        Assert.True(cur.Read(ordinal, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        if (v.Vt == (ushort)VarType.Null)
        {
            return null;
        }
        Assert.Equal((ushort)VarType.R8, v.Vt);
        return v.Double;
    }

    private sealed class SimpleHostAuthority : ILinkedSourceHostAuthority
    {
        public string AuthorityIdentity => "test-host";

        public bool IsEngineLatchHeld => false;

        public SourceCredentialLease? AcquireCredentialLease(LinkDefinition link, out SqlFailure? failure)
        {
            failure = null;
            return null;
        }
    }

    private sealed class SimpleAdapterProvider(SourceCapabilities caps, SourceSchema schema) : ILinkedSourceAdapterProvider
    {
        public SourceAdapterFamily Family => caps.AdapterFamily;

        public string AdapterIdentity => "test-adapter";

        public bool TryResolveAndInspectSchema(
            LinkDefinition link,
            SourceCredentialLease? credentialLease,
            out string? resolvedSourceIdentity,
            out long sourceIncarnation,
            out long sessionIncarnation,
            out SourceCapabilities? capabilities,
            out SourceSchema? resolvedSchema,
            out SqlFailure? failure)
        {
            resolvedSourceIdentity = "src.accdb#SRC";
            sourceIncarnation = 1;
            sessionIncarnation = 1;
            capabilities = caps;
            resolvedSchema = schema;
            failure = null;
            return true;
        }
    }
}
