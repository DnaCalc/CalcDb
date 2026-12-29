using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Evidence;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 147 Track 2 (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>W-07/ddl-full-coverage</c>):
/// <list type="bullet">
/// <item>End-to-end kept-page replay of <c>evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb</c>
/// (<c>fe54e1aabd.a1</c>, snapshots <c>p0..p6</c>): named FK without PK (<c>Dp2</c>), unnamed UNIQUE without PK
/// (<c>UqAnon</c>), named UNIQUE without PK (<c>UqNamed</c>), unnamed FK without PK (<c>FkAnon</c>),
/// <c>CREATE TABLE EmptyT ()</c> (3292, zero bytes changed), and multi-table <c>DROP TABLE UqAnon, UqNamed</c>
/// with <c>0</c>-finding <see cref="NativeImageComparison"/> at every snapshot <c>p1..p6</c>.</item>
/// <item>End-to-end kept-page replay of <c>evidence/r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb</c>
/// (<c>fa4b19c855.a1</c>, snapshots <c>p0..p4</c>): single-arg <c>COUNTER(1)</c> (<c>C1</c>), explicit AutoNumber
/// under positive non-1 increment (<c>CInc</c>: <c>100 -> 150 -> 155</c>), explicit AutoNumber under negative
/// increment (<c>CNeg</c>: <c>1 -> -10 -> -11</c>), and unchecked Int32 overflow wrap (<c>COvf</c>:
/// <c>2147483647 -> -2147483648 -> -2147483647</c>) with <c>0</c>-finding <see cref="NativeImageComparison"/> at
/// every snapshot <c>p1..p4</c>.</item>
/// <item>Unblocked <c>r-def-expr-sql/ddl-drop-and-missing-objects</c>, <c>ddl-counter-seed-increment</c>, and
/// <c>ddl-column-clauses</c> cases, plus Review #12 negative-boundary guards (Jet 4 MDB, ADO, exclusive session,
/// <c>BeginTrans</c>, multi-column FK/UNIQUE without PK, <c>DROP TABLE A, Missing</c>, <c>COUNTER(seed, 0)</c>,
/// non-integer seed, indexed/INSERT-SELECT non-1 explicit AutoNumber, and negative Int32 underflow).</item>
/// </list>
/// </summary>
public sealed class Wave147R86DdlFkUqCounterTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";

    [Fact]
    public void R_q86_ddl_fk_unique_no_pk_empty_multidrop_accdb_matches_ace_p1_to_p6_with_zero_findings()
    {
        // evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb (fe54e1aabd.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q86-ready-gate", "ddl-fk-unique-no-pk-empty-multidrop-accdb");
        byte[] current = (byte[])snaps["p0"].Clone();

        // Step 1 (p1): CREATE TABLE Dp2 (B LONG, CONSTRAINT FK_Dp2 FOREIGN KEY (B) REFERENCES Dp1 (A))
        using (var db1 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p1"], "Dp2");
            ActionOutcome r1 = ActionExecutor.Execute(
                "CREATE TABLE Dp2 (B LONG, CONSTRAINT FK_Dp2 FOREIGN KEY (B) REFERENCES Dp1 (A))",
                db1,
                DbFailOnError);
            Assert.True(r1.Succeeded, r1.Failure?.ToString());
            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            current = db1.Image.Snapshot();

            TableDefinition dp2 = db1.Table("Dp2")!;
            LogicalIndex fkIx = Assert.Single(dp2.LogicalIndexes);
            Assert.Equal("FK_Dp2", fkIx.Name);
            Assert.Equal(D.IndexDescriptor.ForeignKeyType, fkIx.IndexType);
            Assert.Equal(0, dp2.PhysicalOf(fkIx)!.Flags & D.IndexDescriptor.UniqueFlag);
            AssertNativeImageMatched("r-q86 fk-uq-multidrop p1 (Dp2)", snaps["p1"], current);
        }

        // Step 2 (p2): CREATE TABLE UqAnon (A LONG UNIQUE)
        using (var db2 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2"], "UqAnon");
            ActionOutcome r2 = ActionExecutor.Execute("CREATE TABLE UqAnon (A LONG UNIQUE)", db2, DbFailOnError);
            Assert.True(r2.Succeeded, r2.Failure?.ToString());
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            current = db2.Image.Snapshot();

            TableDefinition uqAnon = db2.Table("UqAnon")!;
            LogicalIndex uqIx = Assert.Single(uqAnon.LogicalIndexes);
            Assert.Matches("^Index_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", uqIx.Name);
            Assert.Equal((byte)0, uqIx.IndexType);
            Assert.NotEqual(0, uqAnon.PhysicalOf(uqIx)!.Flags & D.IndexDescriptor.UniqueFlag);
            AssertNativeImageMatched("r-q86 fk-uq-multidrop p2 (UqAnon)", snaps["p2"], current);
        }

        // Step 3 (p3): CREATE TABLE UqNamed (A LONG CONSTRAINT UQ_A UNIQUE)
        using (var db3 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p3"], "UqNamed");
            ActionOutcome r3 = ActionExecutor.Execute("CREATE TABLE UqNamed (A LONG CONSTRAINT UQ_A UNIQUE)", db3, DbFailOnError);
            Assert.True(r3.Succeeded, r3.Failure?.ToString());
            Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            current = db3.Image.Snapshot();

            TableDefinition uqNamed = db3.Table("UqNamed")!;
            LogicalIndex uqIx = Assert.Single(uqNamed.LogicalIndexes);
            Assert.Equal("UQ_A", uqIx.Name);
            Assert.Equal((byte)0, uqIx.IndexType);
            Assert.NotEqual(0, uqNamed.PhysicalOf(uqIx)!.Flags & D.IndexDescriptor.UniqueFlag);
            AssertNativeImageMatched("r-q86 fk-uq-multidrop p3 (UqNamed)", snaps["p3"], current);
        }

        // Step 4 (p4): CREATE TABLE FkAnon (B LONG REFERENCES Dp1 (A))
        using (var db4 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db4.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p4"], "FkAnon");
            ActionOutcome r4 = ActionExecutor.Execute("CREATE TABLE FkAnon (B LONG REFERENCES Dp1 (A))", db4, DbFailOnError);
            Assert.True(r4.Succeeded, r4.Failure?.ToString());
            Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            current = db4.Image.Snapshot();

            TableDefinition fkAnon = db4.Table("FkAnon")!;
            LogicalIndex fkIx = Assert.Single(fkAnon.LogicalIndexes);
            Assert.Matches("^Rel_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", fkIx.Name);
            Assert.Equal(D.IndexDescriptor.ForeignKeyType, fkIx.IndexType);
            Assert.Equal(0, fkAnon.PhysicalOf(fkIx)!.Flags & D.IndexDescriptor.UniqueFlag);
            AssertNativeImageMatched("r-q86 fk-uq-multidrop p4 (FkAnon)", snaps["p4"], current);
        }

        // Step 5 (p5): CREATE TABLE EmptyT () -> fails 3292 "Syntax error in field definition.", 0 bytes changed.
        using (var db5 = new WritableSqlFixture((byte[])current.Clone()))
        {
            ActionOutcome r5 = ActionExecutor.Execute("CREATE TABLE EmptyT ()", db5, DbFailOnError);
            Assert.False(r5.Succeeded);
            Assert.False(r5.Failure!.IsNotModelled, r5.Failure.ToString());
            Assert.Equal(3292, r5.Failure.Number);
            Assert.Equal("Syntax error in field definition.", r5.Failure.Message);
            Assert.Equal(current, db5.Image.Snapshot());
            AssertNativeImageMatched("r-q86 fk-uq-multidrop p5 (EmptyT)", snaps["p5"], db5.Image.Snapshot());
        }

        // Step 6 (p6): DROP TABLE UqAnon, UqNamed -> drops both tables cleanly; page-0 commit counter rises by +2.
        using (var db6 = new WritableSqlFixture((byte[])current.Clone()))
        {
            ulong commitBefore = D.Header.CommitCounter.Read(db6.Image.Snapshot().AsSpan(0, D.PageSize));
            ActionOutcome r6 = ActionExecutor.Execute("DROP TABLE UqAnon, UqNamed", db6, DbFailOnError);
            Assert.True(r6.Succeeded, r6.Failure?.ToString());
            if (db6.Workspace.NeedsCloseCommit(db6.Cache))
            {
                Assert.Equal(MutationOpen.None, db6.Workspace.PublishCloseCommit(db6.Cache).Open);
            }
            current = db6.Image.Snapshot();

            Assert.Null(db6.Table("UqAnon"));
            Assert.Null(db6.Table("UqNamed"));
            Assert.NotNull(db6.Table("Dp1"));
            Assert.NotNull(db6.Table("Dp2"));
            Assert.NotNull(db6.Table("FkAnon"));
            ulong commitAfter = D.Header.CommitCounter.Read(current.AsSpan(0, D.PageSize));
            Assert.Equal(commitBefore + 2UL, commitAfter);
            AssertNativeImageMatched("r-q86 fk-uq-multidrop p6 (DROP TABLE UqAnon, UqNamed)", snaps["p6"], current);
        }
    }

    [Fact]
    public void R_q86_ddl_counter_seed_inc_and_overflow_accdb_matches_ace_p1_to_p4_with_zero_findings()
    {
        // evidence/r-q86-ready-gate/ddl-counter-seed-inc-and-overflow-accdb (fa4b19c855.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q86-ready-gate", "ddl-counter-seed-inc-and-overflow-accdb");
        byte[] current = (byte[])snaps["p0"].Clone();

        // Step 1 (p1): CREATE TABLE C1 (ID COUNTER(1), V LONG) + 2 inserts -> ID = 1, 2; TDEF AutoNumber=2, Inc=1.
        using (var db1 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p1"], "C1");
            Assert.True(ActionExecutor.Execute("CREATE TABLE C1 (ID COUNTER(1), V LONG)", db1, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO C1 (V) VALUES (10)", db1, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO C1 (V) VALUES (20)", db1, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            current = db1.Image.Snapshot();

            Assert.Equal([(1, 10), (2, 20)], ReadIdV(db1, "C1"));
            AssertNativeImageMatched("r-q86 counter p1 (C1)", snaps["p1"], current);
        }

        // Step 2 (p2): CREATE TABLE CInc (ID COUNTER(100, 5), V LONG) -> 100, explicit 150, implicit 155.
        using (var db2 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2"], "CInc");
            Assert.True(ActionExecutor.Execute("CREATE TABLE CInc (ID COUNTER(100, 5), V LONG)", db2, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO CInc (V) VALUES (1)", db2, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO CInc (ID, V) VALUES (150, 2)", db2, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO CInc (V) VALUES (3)", db2, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            current = db2.Image.Snapshot();

            Assert.Equal([(100, 1), (150, 2), (155, 3)], ReadIdV(db2, "CInc"));
            AssertNativeImageMatched("r-q86 counter p2 (CInc)", snaps["p2"], current);
        }

        // Step 3 (p3): CREATE TABLE CNeg (ID COUNTER(1, -1), V LONG) -> 1, explicit -10, implicit -11.
        using (var db3 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p3"], "CNeg");
            Assert.True(ActionExecutor.Execute("CREATE TABLE CNeg (ID COUNTER(1, -1), V LONG)", db3, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO CNeg (V) VALUES (1)", db3, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO CNeg (ID, V) VALUES (-10, 2)", db3, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO CNeg (V) VALUES (3)", db3, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            current = db3.Image.Snapshot();

            Assert.Equal([(1, 1), (-10, 2), (-11, 3)], ReadIdV(db3, "CNeg"));
            AssertNativeImageMatched("r-q86 counter p3 (CNeg)", snaps["p3"], current);
        }

        // Step 4 (p4): CREATE TABLE COvf (ID COUNTER(2147483647, 1), V LONG) -> 2147483647, -2147483648, -2147483647.
        using (var db4 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db4.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p4"], "COvf");
            Assert.True(ActionExecutor.Execute("CREATE TABLE COvf (ID COUNTER(2147483647, 1), V LONG)", db4, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO COvf (V) VALUES (1)", db4, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO COvf (V) VALUES (2)", db4, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO COvf (V) VALUES (3)", db4, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            current = db4.Image.Snapshot();

            Assert.Equal([(int.MaxValue, 1), (int.MinValue, 2), (int.MinValue + 1, 3)], ReadIdV(db4, "COvf"));
            AssertNativeImageMatched("r-q86 counter p4 (COvf)", snaps["p4"], current);
        }
    }

    [Fact]
    public void Unblocked_def_expr_sql_ddl_cases_and_reverse_direction_explicit_non_unit_counter_match_ace()
    {
        // evidence/r-def-expr-sql/ddl-counter-seed-increment (8a2e127b47.a1 Cs1, Cs5, Cs6, Cs7, Cs9)
        // evidence/r-def-expr-sql/ddl-column-clauses (daabe1a05f.a1 Cc10, Cc29, Cc30, Cc31)
        // evidence/r-def-expr-sql/ddl-drop-and-missing-objects (523ec80d33.a1 Dp1, Dp2, DROP TABLE U, One)
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // Cs1: COUNTER(100, 5) -> 100, 105, explicit 50 (below 105), next 55.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs1 (ID COUNTER(100, 5), V LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs1 (V) VALUES (1)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs1 (V) VALUES (2)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs1 (ID, V) VALUES (50, 3)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs1 (V) VALUES (4)", db, DbFailOnError).Succeeded);
        Assert.Equal([(100, 1), (105, 2), (50, 3), (55, 4)], ReadIdV(db, "Cs1"));

        // Cs5: COUNTER(1, -1) -> 1, 0, explicit 50 (above 0), next 49.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs5 (ID COUNTER(1, -1), V LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs5 (V) VALUES (1)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs5 (V) VALUES (2)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs5 (ID, V) VALUES (50, 3)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs5 (V) VALUES (4)", db, DbFailOnError).Succeeded);
        Assert.Equal([(1, 1), (0, 2), (50, 3), (49, 4)], ReadIdV(db, "Cs5"));

        // Cs7: COUNTER(2147483647, 1) -> 2147483647, -2147483648, explicit 50, next 51.
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cs7 (ID COUNTER(2147483647, 1), V LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs7 (V) VALUES (1)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs7 (V) VALUES (2)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs7 (ID, V) VALUES (50, 3)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Cs7 (V) VALUES (4)", db, DbFailOnError).Succeeded);
        Assert.Equal([(int.MaxValue, 1), (int.MinValue, 2), (50, 3), (51, 4)], ReadIdV(db, "Cs7"));

        // Cc10, Cc29, Cc30, Cc31, and multi-table DROP TABLE.
        Assert.True(ActionExecutor.Execute("CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc10 (A LONG UNIQUE, B LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc29 (A LONG REFERENCES One (ID))", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc30 (A LONG REFERENCES One)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Cc31 (A LONG, FOREIGN KEY (A) REFERENCES One)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE U (X LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE V (X LONG)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("DROP TABLE U, V", db, DbFailOnError).Succeeded);
        Assert.Null(db.Table("U"));
        Assert.Null(db.Table("V"));
    }

    [Fact]
    public void Review12_negative_boundaries_stay_refused_by_name_or_exact_ace_error()
    {
        // 1. ACCDB boundaries: ADO route, BeginTrans, multi-column UNIQUE/FK without PK,
        //    DROP TABLE A, Missing / duplicate / related / in-use, COUNTER(seed, 0), non-integer seed,
        //    INSERT...SELECT non-1 explicit AutoNumber, BeginTrans non-1 explicit AutoNumber, negative underflow.
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE P1 (A LONG CONSTRAINT PK_P1 PRIMARY KEY)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE P2 (A LONG, B LONG, CONSTRAINT PK_P2 PRIMARY KEY (A, B))", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE T1 (X LONG)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (X LONG)", db, DbFailOnError).Succeeded);

            // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-ado-accdb (c167a5fac7.a1 L2):
            // standalone ADO Long UNIQUE without PK is now admitted; ADO FK without PK and single-arg COUNTER stay refused.
            Assert.True(ActionExecutor.Execute("CREATE TABLE UqAdo (A LONG UNIQUE)", db, DbFailOnError, source: ActionErrorSource.Ado).Succeeded);
            Assert.Equal("NotModelled.DdlForeignKey",
                ActionExecutor.Execute("CREATE TABLE FkAdo (B LONG, CONSTRAINT FK_Ado FOREIGN KEY (B) REFERENCES P1 (A))", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlForeignKey",
                ActionExecutor.Execute("CREATE TABLE FkAnonAdo (B LONG REFERENCES P1 (A))", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            // 2-table ADO DROP TABLE T1, T2 is now admitted (evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb
            // d63ac5c958.a1 calls 212, 367); 3-table ADO multi-drop stays refused by name.
            Assert.Equal("NotModelled.DdlMultiDropTable",
                ActionExecutor.Execute("DROP TABLE T1, T2, P1", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlCounterSingleArg",
                ActionExecutor.Execute("CREATE TABLE C1Ado (ID COUNTER(1), V LONG)", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);

            // 2-column unnamed & named Long UNIQUE without PK are now admitted
            // (evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb p2;
            // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-accdb L5/L6);
            // 3-column UNIQUE and multi-column FK without PK stay refused.
            Assert.True(ActionExecutor.Execute("CREATE TABLE Uq2NoPk (A LONG, B LONG, UNIQUE (A, B))", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE Uq2NamedNoPk (A LONG, B LONG, CONSTRAINT UQ_AB UNIQUE (A, B))", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.DdlUniqueConstraint",
                ActionExecutor.Execute("CREATE TABLE Uq3NoPk (A LONG, B LONG, C LONG, UNIQUE (A, B, C))", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlForeignKey",
                ActionExecutor.Execute("CREATE TABLE Fk2NoPk (A LONG, B LONG, CONSTRAINT FK_AB FOREIGN KEY (A, B) REFERENCES P2 (A, B))", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlForeignKey",
                ActionExecutor.Execute("CREATE TABLE Fk2AnonNoPk (A LONG, B LONG, FOREIGN KEY (A, B) REFERENCES P2 (A, B))", db, DbFailOnError).Failure?.NotModelled);
            // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1 C_UnnIn_Dao):
            // unnamed single-column Long FK alongside a named single-column PK now succeeds; unnamed 2-column FK with PK stays refused.
            Assert.True(ActionExecutor.Execute("CREATE TABLE FkAnonWithPk (ID LONG CONSTRAINT PK_FkW PRIMARY KEY, B LONG REFERENCES P1 (A))", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.DdlForeignKey",
                ActionExecutor.Execute("CREATE TABLE Fk2AnonWithPk (ID LONG CONSTRAINT PK_Fk2W PRIMARY KEY, A LONG, B LONG, FOREIGN KEY (A, B) REFERENCES P2 (A, B))", db, DbFailOnError).Failure?.NotModelled);
            // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1 p3 Cc11),
            // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-accdb (80793e22c2.a1 L7, L8, L9):
            // single-column Long NOT NULL UNIQUE without PK (inline named/unnamed, table-level named) succeeds;
            // table-level unnamed NOT NULL UNIQUE, sibling NOT NULL, and BIGINT/DATETIME2 combined with standalone UNIQUE stay refused.
            Assert.True(ActionExecutor.Execute("CREATE TABLE UqNnNoPk (A LONG NOT NULL UNIQUE)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE UqNamedNnNoPk (A LONG NOT NULL CONSTRAINT UQ_A UNIQUE)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE UqTblNamedNnNoPk (A LONG NOT NULL, CONSTRAINT UQ_A2 UNIQUE (A))", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.DdlColumnNotNull",
                ActionExecutor.Execute("CREATE TABLE UqTblNnNoPk (A LONG NOT NULL, UNIQUE (A))", db, DbFailOnError).Failure?.NotModelled);
            // Gate 4 Finding 4: sibling NOT NULL and BIGINT/DATETIME2 combined with standalone UNIQUE stay refused.
            Assert.Equal("NotModelled.DdlColumnNotNull",
                ActionExecutor.Execute("CREATE TABLE UqSibNnNoPk (A LONG UNIQUE, B LONG NOT NULL)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE UqBigIntNoPk (A LONG UNIQUE, B BIGINT)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE UqDt2NoPk (A LONG UNIQUE, B DATETIME2)", db, DbFailOnError).Failure?.NotModelled);

            // Multi-table DROP TABLE partial/duplicate/related/3-table stays refused without dropping T1!
            Assert.True(ActionExecutor.Execute("CREATE TABLE T3 (X LONG)", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.DdlMultiDropTable",
                ActionExecutor.Execute("DROP TABLE T1, T2, T3", db, DbFailOnError).Failure?.NotModelled);
            Assert.NotNull(db.Table("T1"));
            Assert.NotNull(db.Table("T2"));
            Assert.NotNull(db.Table("T3"));
            Assert.Equal("NotModelled.DdlMultiDropTable",
                ActionExecutor.Execute("DROP TABLE T1, MissingTbl", db, DbFailOnError).Failure?.NotModelled);
            Assert.NotNull(db.Table("T1"));
            Assert.Equal("NotModelled.DdlMultiDropTable",
                ActionExecutor.Execute("DROP TABLE T1, T1", db, DbFailOnError).Failure?.NotModelled);
            Assert.NotNull(db.Table("T1"));
            Assert.True(ActionExecutor.Execute("CREATE TABLE Ch (B LONG REFERENCES P1 (A))", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.DdlMultiDropTable",
                ActionExecutor.Execute("DROP TABLE T1, Ch", db, DbFailOnError).Failure?.NotModelled);
            Assert.NotNull(db.Table("T1"));
            Assert.NotNull(db.Table("Ch"));

            // COUNTER(seed, 0), non-integer seed, ALTER COLUMN single-arg COUNTER, seed-inc Int32 overflow.
            Assert.Equal(3001, ActionExecutor.Execute("CREATE TABLE BadZero (ID COUNTER(1, 0), V LONG)", db, DbFailOnError).Failure?.Number);
            Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE BadFloat (ID COUNTER(1.5), V LONG)", db, DbFailOnError).Failure?.Number);
            Assert.Equal(3292, ActionExecutor.Execute("CREATE TABLE BadFloat2 (ID COUNTER(1.5, 1), V LONG)", db, DbFailOnError).Failure?.Number);
            Assert.Equal("NotModelled.DdlCounterOverflow",
                ActionExecutor.Execute("CREATE TABLE BadMin (ID COUNTER(-2147483648), V LONG)", db, DbFailOnError).Failure?.NotModelled);
            Assert.True(ActionExecutor.Execute("CREATE TABLE AltC (ID COUNTER(1, 1), V LONG)", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.DdlCounterSingleArg",
                ActionExecutor.Execute("ALTER TABLE AltC ALTER COLUMN ID COUNTER(10)", db, DbFailOnError).Failure?.NotModelled);

            // Negative Int32 underflow and INSERT...SELECT / BeginTrans non-1 explicit AutoNumber stay refused.
            Assert.True(ActionExecutor.Execute("CREATE TABLE CMin (ID COUNTER(-2147483647, -2), V LONG)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO CMin (V) VALUES (1)", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.Edit.AutoNumberOverflow",
                ActionExecutor.Execute("INSERT INTO CMin (V) VALUES (2)", db, DbFailOnError).Failure?.NotModelled);

            Assert.True(ActionExecutor.Execute("CREATE TABLE CIncSel (ID COUNTER(100, 5), V LONG)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE Src (ID LONG, V LONG)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO Src (ID, V) VALUES (150, 2)", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.Edit.AutoNumberIncrement",
                ActionExecutor.Execute("INSERT INTO CIncSel (ID, V) SELECT ID, V FROM Src", db, DbFailOnError).Failure?.NotModelled);

            // Gate 4 Findings 1 & 2: options: 0, ADO route, INSERT...SELECT, indexed table wrap, and failed Update counter restore.
            Assert.Equal("NotModelled.Edit.AutoNumberIncrement",
                ActionExecutor.Execute("INSERT INTO CIncSel (ID, V) VALUES (150, 2)", db, options: 0).Failure?.NotModelled);
            Assert.Equal("NotModelled.Edit.AutoNumberIncrement",
                ActionExecutor.Execute("INSERT INTO CIncSel (ID, V) VALUES (150, 2)", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);

            Assert.True(ActionExecutor.Execute("CREATE TABLE CIncReq (ID COUNTER(100, 5), V LONG NOT NULL)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO CIncReq (V) VALUES (1)", db, DbFailOnError).Succeeded);
            TableEditContext reqCtx = db.EditContext("CIncReq", out _)!;
            Assert.Equal(100, reqCtx.Counter!.Last);
            ActionOutcome reqFail = ActionExecutor.Execute("INSERT INTO CIncReq (ID, V) VALUES (150, NULL)", db, DbFailOnError);
            Assert.False(reqFail.Succeeded);
            Assert.Equal(3314, reqFail.Failure?.Number);
            Assert.Equal(100, reqCtx.Counter!.Last); // Failed non-1 explicit insert must NOT corrupt in-memory counter.

            Assert.True(ActionExecutor.Execute("CREATE TABLE COvfBound (ID COUNTER(2147483647, 1), V LONG)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO COvfBound (V) VALUES (1)", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.Edit.AutoNumberOverflow",
                ActionExecutor.Execute("INSERT INTO COvfBound (V) VALUES (2)", db, options: 0).Failure?.NotModelled);
            Assert.Equal("NotModelled.Edit.AutoNumberOverflow",
                ActionExecutor.Execute("INSERT INTO COvfBound (V) VALUES (2)", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.Edit.AutoNumberOverflow",
                ActionExecutor.Execute("INSERT INTO COvfBound (V) SELECT V FROM Src", db, DbFailOnError).Failure?.NotModelled);

            Assert.True(ActionExecutor.Execute("CREATE TABLE COvfPk (ID COUNTER(2147483647, 1) CONSTRAINT PK_COvfPk PRIMARY KEY, V LONG)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO COvfPk (V) VALUES (1)", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.Edit.AutoNumberOverflow",
                ActionExecutor.Execute("INSERT INTO COvfPk (V) VALUES (2)", db, DbFailOnError).Failure?.NotModelled);

            // BeginTrans boundaries: UNIQUE no-PK, FK no-PK, multi-drop, non-1 explicit AutoNumber, COvf wrap.
            Assert.True(ActionExecutor.Execute("CREATE TABLE COvfTxn (ID COUNTER(2147483647, 1), V LONG)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO COvfTxn (V) VALUES (1)", db, DbFailOnError).Succeeded);
            Assert.Null(db.Workspace.BeginTrans());
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE UqTxn (A LONG UNIQUE)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE FkTxn (B LONG REFERENCES P1 (A))", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlMultiDropTable",
                ActionExecutor.Execute("DROP TABLE T1, T2", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.Edit.AutoNumberIncrement",
                ActionExecutor.Execute("INSERT INTO CIncSel (ID, V) VALUES (150, 2)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.Edit.AutoNumberOverflow",
                ActionExecutor.Execute("INSERT INTO COvfTxn (V) VALUES (2)", db, DbFailOnError).Failure?.NotModelled);
            Assert.True(db.Workspace.Rollback().Succeeded);
        }

        // 2. Exclusive session boundaries stay refused by name.
        byte[] exclSeed;
        using (var setup = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE P1 (A LONG CONSTRAINT PK_P1 PRIMARY KEY)", setup, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE T1 (X LONG)", setup, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (X LONG)", setup, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE CIncExcl (ID COUNTER(100, 5), V LONG)", setup, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE COvfExcl (ID COUNTER(2147483647, 1), V LONG)", setup, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO COvfExcl (V) VALUES (1)", setup, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, setup.Workspace.PublishCloseCommit(setup.Cache).Open);
            exclSeed = setup.Image.Snapshot();
        }
        using (var excl = new WritableSqlFixture(exclSeed, exclusive: true))
        {
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE UqExcl (A LONG UNIQUE)", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE FkExcl (B LONG REFERENCES P1 (A))", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlMultiDropTable",
                ActionExecutor.Execute("DROP TABLE T1, T2", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.Edit.AutoNumberIncrement",
                ActionExecutor.Execute("INSERT INTO CIncExcl (ID, V) VALUES (150, 2)", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.Edit.AutoNumberOverflow",
                ActionExecutor.Execute("INSERT INTO COvfExcl (V) VALUES (2)", excl, DbFailOnError).Failure?.NotModelled);
        }

        // 3. Jet 4 MDB boundaries stay refused by name.
        byte[] emptyMdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha);
        using (var mdb = new WritableSqlFixture(emptyMdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE P1 (A LONG CONSTRAINT PK_P1 PRIMARY KEY)", mdb, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE T1 (X LONG)", mdb, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (X LONG)", mdb, DbFailOnError).Succeeded);

            // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-mdb (8a343b0d0d.a1 L2):
            // shared Jet 4 MDB standalone Long UNIQUE without PK is now admitted.
            Assert.True(ActionExecutor.Execute("CREATE TABLE UqMdb (A LONG UNIQUE)", mdb, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE FkMdb (B LONG, CONSTRAINT FK_Mdb FOREIGN KEY (B) REFERENCES P1 (A))", mdb, DbFailOnError).Failure?.NotModelled);
            // evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb (f7209ae831.a1 mdb-p3 Cc29):
            // unnamed 1-col Long FK without PK on shared Jet 4 MDB is now admitted; named no-PK FK on MDB stays refused.
            Assert.True(ActionExecutor.Execute("CREATE TABLE FkAnonMdb (B LONG REFERENCES P1 (A))", mdb, DbFailOnError).Succeeded);
            // 2-table Jet 4 MDB DROP TABLE T1, T2 is now admitted (evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb
            // d63ac5c958.a1 calls 354, 367); 3-table Jet 4 MDB multi-drop stays refused by name.
            Assert.Equal("NotModelled.DdlMultiDropTable",
                ActionExecutor.Execute("DROP TABLE T1, T2, P1", mdb, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE C1Mdb (ID COUNTER(1), V LONG)", mdb, DbFailOnError).Failure?.NotModelled);
        }
    }

    private static List<(int Id, int V)> ReadIdV(WritableSqlFixture db, string table)
    {
        using BoundSelect plan = BoundSelect.Prepare($"SELECT ID, V FROM {table} ORDER BY V", db, out SqlFailure? sf)!;
        Assert.Null(sf);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out sf)!;
        Assert.Null(sf);
        var rows = new List<(int, int)>();
        while (!cur.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out _));
            Assert.True(cur.Read(1, out NativeVariant v1, out _));
            rows.Add(((int)v0.Int64, (int)v1.Int64));
            cur.MoveNext();
        }
        return rows;
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        TableDefinition objs = cat.ObjectTable;
        ColumnDescriptor nameCol = objs.FindColumn("Name")!;
        ColumnDescriptor dateCol = objs.FindColumn("DateUpdate")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, objs, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult name = cur.Read(nameCol);
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.OrdinalIgnoreCase))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }
}
