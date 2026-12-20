using System.Buffers.Binary;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Expressions;

namespace CalcDb.Sql.Tests;

public sealed class Wave159Track1R76AndRdefClausesTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string RDefExprSqlMainSha = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70";

    [Fact]
    public void R_def_expr_sql_ddl_column_clauses_verifies_standalone_clean()
    {
        // evidence/r-def-expr-sql/ddl-column-clauses (daabe1a05f.a1): replay ALL 36 statements (12 succeeding + 24 failing).
        (string Sql, bool ExpectSuccess)[] stmts =
        [
            ("CREATE TABLE Cc0 (A LONG NOT NULL)", true),
            ("CREATE TABLE Cc1 (A LONG NULL)", true),
            ("CREATE TABLE Cc2 (A LONG DEFAULT 5)", false),
            ("CREATE TABLE Cc3 (A TEXT(10) DEFAULT 'x')", false),
            ("CREATE TABLE Cc4 (A LONG NOT NULL DEFAULT 5)", false),
            ("CREATE TABLE Cc5 (A LONG CONSTRAINT PK_Cc5 PRIMARY KEY)", true),
            ("CREATE TABLE Cc6 (A LONG PRIMARY KEY)", true),
            ("CREATE TABLE Cc7 (A LONG, B LONG, CONSTRAINT PK_Cc7 PRIMARY KEY (A, B))", true),
            ("CREATE TABLE Cc8 (A LONG, B LONG, CONSTRAINT PK_Cc8 PRIMARY KEY (A DESC, B ASC))", false),
            ("CREATE TABLE Cc9 (A LONG, B LONG, UNIQUE (A, B))", true),
            ("CREATE TABLE Cc10 (A LONG UNIQUE, B LONG)", true),
            ("CREATE TABLE Cc11 (A LONG NOT NULL UNIQUE)", true),
            ("CREATE TABLE Cc12 (A LONG PRIMARY KEY, B LONG PRIMARY KEY)", false),
            ("CREATE TABLE Cc13 (A LONG PRIMARY KEY, CONSTRAINT PK2 PRIMARY KEY (A))", false),
            ("CREATE TABLE Cc14 (A LONG, INDEX IX_A (A))", false),
            ("CREATE TABLE Cc15 (A LONG, B LONG, CONSTRAINT CK_15 CHECK (A > B))", false),
            ("CREATE TABLE Cc16 (A LONG CHECK (A > 0))", false),
            ("CREATE TABLE Cc17 (A LONG,)", false),
            ("CREATE TABLE Cc18 ()", false),
            ("CREATE TABLE Cc19", true),
            ("CREATE TABLE Cc20 (A LONG, A LONG)", false),
            ("CREATE TABLE Cc21 (A LONG, a LONG)", false),
            ("CREATE TABLE Cc22 (A)", false),
            ("CREATE TABLE Cc23 (A LONG B LONG)", false),
            ("CREATE TABLE Cc24 (A TEXT(10) COLLATE X)", false),
            ("CREATE TABLE Cc25 (A LONG COMMENT 'x')", false),
            ("CREATE TABLE Cc26 (A LONG AUTO_INCREMENT)", false),
            ("CREATE TABLE Cc27 (A LONG IDENTITY)", false),
            ("CREATE TABLE Cc28 (A LONG UNSIGNED)", false),
            ("CREATE TABLE Cc29 (A LONG REFERENCES One (ID))", true),
            ("CREATE TABLE Cc30 (A LONG REFERENCES One)", true),
            ("CREATE TABLE Cc31 (A LONG, FOREIGN KEY (A) REFERENCES One)", true),
            ("CREATE TABLE Cc32 (A LONG GENERATED ALWAYS AS (1))", false),
            ("CREATE TABLE Cc33 (A LONG, B AS (A + 1))", false),
            ("CREATE TABLE Cc34 (A LONG NOT NULL NULL)", false),
            ("CREATE TABLE Cc35 (A LONG, B LONG, PRIMARY KEY (A) PRIMARY KEY (B))", false),
        ];

        byte[] finalSnap;
        using (var db = new WritableSqlFixture(RDefExprSqlMainSha))
        {
            foreach ((string sql, bool expectSuccess) in stmts)
            {
                ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError);
                Assert.True(res.Succeeded == expectSuccess, $"{sql}: expected Succeeded={expectSuccess}, actual={res.Succeeded}, failure={res.Failure}");
            }

            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);
            finalSnap = db.Image.Snapshot();
        }

        NativeImageReport standalone = NativeImageInspector.VerifyStandalone(finalSnap, D);
        Assert.True(
            standalone.IsValid && standalone.Findings.Count == 0,
            $"ddl-column-clauses standalone findings ({standalone.Findings.Count}): " +
            string.Join(" | ", standalone.Findings.Take(12).Select(f => $"[{f.Severity}] {f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    [Fact]
    public void R_q76_calc_decimal00_accdb_setup_matches_after_accdb_setup_close()
    {
        // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 calls 3-106)
        string recPath = Path.Combine(
            "evidence",
            "r-q76-lab-ready-gate",
            "calc-decimal00-avg-currency-and-joined-delete",
            "r-q76-lab-ready-gate.calc-decimal00-avg-currency-and-joined-delete.6e2891041b.a1.json");
        Dictionary<string, byte[]> snaps = ReadSnapshots(recPath, "q76-q5.accdb");
        byte[] expectedSetup = snaps["after-accdb-setup-close"];

        DatabaseHeader hdr = DatabaseHeader.Decode(expectedSetup, D);
        byte[] decodedPage0 = HeaderMask.Decode(expectedSetup, D);
        ulong creationDate = BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(0x0072, 8));
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, hdr.SortOrder, 1252, creationDate), D);

        using var db = new WritableSqlFixture(fresh, exclusive: true);
        var binder = new ExpressionRuleBinder(db.Context);

        // Call 5-12: TCalcCDecFail (ID LONG, CDec12 DECIMAL Expression="CDec(12)") -> 3950
        SchemaOutcome fail1 = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "TCalcCDecFail",
                [
                    new("ID", NewFieldType.Long),
                    new("CDec12", NewFieldType.Decimal, Precision: 18, Scale: 0, Expression: "CDec(12)"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            creationDate,
            creationDate);
        Assert.False(fail1.Succeeded);
        Assert.Equal(3950, fail1.Refused?.Error);
        if (fail1.PublishedAny)
        {
            db.OnSchemaPublished(fail1.ExtentPages);
        }

        // Call 17-26: TDMul (ID LONG, A LONG, CDecMul DECIMAL Expression="[A] * 2") -> succeeds
        ulong tdMulDate = ReadObjectDateUpdate(expectedSetup, "TDMul");
        SchemaOutcome tdMul = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "TDMul",
                [
                    new("ID", NewFieldType.Long),
                    new("A", NewFieldType.Long),
                    new("CDecMul", NewFieldType.Decimal, Precision: 18, Scale: 0, Expression: "[A] * 2"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            tdMulDate,
            tdMulDate);
        Assert.True(tdMul.Succeeded, tdMul.Refused?.NotWritten ?? tdMul.Accepted.Detail);
        db.OnSchemaPublished(tdMul.ExtentPages);

        // Call 32-41: TDCur (ID LONG, A LONG, CDecCur DECIMAL Expression="CCur([A])") -> 3859
        SchemaOutcome fail2 = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "TDCur",
                [
                    new("ID", NewFieldType.Long),
                    new("A", NewFieldType.Long),
                    new("CDecCur", NewFieldType.Decimal, Precision: 18, Scale: 0, Expression: "CCur([A])"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            tdMulDate,
            tdMulDate);
        Assert.False(fail2.Succeeded);
        Assert.Equal(3859, fail2.Refused?.Error);
        if (fail2.PublishedAny)
        {
            db.OnSchemaPublished(fail2.ExtentPages);
        }

        // Call 47-54: TDLit (ID LONG, CDec12 DECIMAL Expression="12") -> succeeds
        ulong tdLitDate = ReadObjectDateUpdate(expectedSetup, "TDLit");
        SchemaOutcome tdLit = db.OpenSchemaWriter(out _)!.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "TDLit",
                [
                    new("ID", NewFieldType.Long),
                    new("CDec12", NewFieldType.Decimal, Precision: 18, Scale: 0, Expression: "12"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            tdLitDate,
            tdLitDate);
        Assert.True(tdLit.Succeeded, tdLit.Refused?.NotWritten ?? tdLit.Accepted.Detail);
        db.OnSchemaPublished(tdLit.ExtentPages);

        // Calls 60-92: DML + DDL
        foreach (string sql in new[]
        {
            "INSERT INTO TDMul (ID, A) VALUES (1, 10)",
            "INSERT INTO TDMul (ID, A) VALUES (2, -5)",
            "INSERT INTO TDMul (ID, A) VALUES (3, 0)",
            "INSERT INTO TDMul (ID, A) VALUES (4, Null)",
            "INSERT INTO TDLit (ID) VALUES (1)",
        })
        {
            ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError);
            Assert.True(r.Succeeded, $"{sql}: {r.Failure}");
        }

        void ExecDdl(string table, string sql)
        {
            db.DateBitsProvider = () => ReadObjectDateUpdate(expectedSetup, table);
            ActionOutcome r = ActionExecutor.Execute(sql, db, DbFailOnError);
            Assert.True(r.Succeeded, $"{sql}: {r.Failure}");
        }

        ExecDdl("Sales", "CREATE TABLE Sales (Id LONG CONSTRAINT PK_Sales PRIMARY KEY, Grp TEXT(10), UnitPrice CURRENCY, Qty LONG)");
        foreach (string sql in new[]
        {
            "INSERT INTO Sales VALUES (1, 'A', 10.50, 2)",
            "INSERT INTO Sales VALUES (2, 'A', 5.25, 4)",
            "INSERT INTO Sales VALUES (3, 'B', 3.00, 3)",
            "INSERT INTO Sales VALUES (4, 'B', Null, 5)",
        })
            Assert.True(ActionExecutor.Execute(sql, db, DbFailOnError).Succeeded);

        ExecDdl("P", "CREATE TABLE P (Id LONG CONSTRAINT PK_P PRIMARY KEY, Flag LONG, Y LONG)");
        Assert.True(ActionExecutor.Execute("INSERT INTO P VALUES (1, 1, 100)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO P VALUES (2, 10, 200)", db, DbFailOnError).Succeeded);

        ExecDdl("T", "CREATE TABLE T (Id LONG CONSTRAINT PK_T PRIMARY KEY, PId LONG, X LONG)");
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (10, 1, 5)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (11, 1, 6)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (12, 2, 7)", db, DbFailOnError).Succeeded);

        ExecDdl("TDistNoMemo", "CREATE TABLE TDistNoMemo (ID LONG CONSTRAINT PK_TDNM PRIMARY KEY, V LONG)");
        Assert.True(ActionExecutor.Execute("INSERT INTO TDistNoMemo VALUES (1, 20)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDistNoMemo VALUES (2, 10)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDistNoMemo VALUES (3, 20)", db, DbFailOnError).Succeeded);

        ExecDdl("TDist", "CREATE TABLE TDist (ID LONG CONSTRAINT PK_TD PRIMARY KEY, V LONG, M MEMO)");
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist VALUES (1, 20, 'm2')", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDist VALUES (2, 10, 'm1')", db, DbFailOnError).Succeeded);

        ExecDdl("Src", "CREATE TABLE Src (Id LONG CONSTRAINT PK_Src PRIMARY KEY, PId LONG, ReqText TEXT(20), Score LONG)");
        Assert.True(ActionExecutor.Execute("INSERT INTO Src VALUES (1, 1, 'ok', 10)", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Src VALUES (2, 999, Null, -5)", db, DbFailOnError).Succeeded);

        ExecDdl("Parents", "CREATE TABLE Parents (PId LONG CONSTRAINT PK_Par PRIMARY KEY)");
        Assert.True(ActionExecutor.Execute("INSERT INTO Parents VALUES (1)", db, DbFailOnError).Succeeded);

        ExecDdl("Children", "CREATE TABLE Children (Cid LONG CONSTRAINT PK_Ch PRIMARY KEY, PId LONG)");
        ExecDdl("Children", "ALTER TABLE Children ADD CONSTRAINT FK_C_P FOREIGN KEY (PId) REFERENCES Parents (PId)");
        ExecDdl("ReqDst", "CREATE TABLE ReqDst (Cid LONG CONSTRAINT PK_Req PRIMARY KEY, ReqText TEXT(20) NOT NULL)");
        ExecDdl("ValDst", "CREATE TABLE ValDst (Cid LONG CONSTRAINT PK_Val PRIMARY KEY, Score LONG)");

        ulong valDstDate = ReadObjectDateUpdate(expectedSetup, "ValDst");
        SchemaOutcome vr = db.OpenSchemaWriter(out _)!.SetFieldValidationProperty(
            db.Workspace,
            "ValDst",
            "Score",
            FieldValidationProperty.ValidationRule,
            "> 0",
            valDstDate);
        Assert.True(vr.Succeeded, vr.Refused?.NotWritten ?? vr.Accepted.Detail);
        db.OnSchemaPublished(vr.ExtentPages);

        SchemaOutcome vt = db.OpenSchemaWriter(out _)!.SetFieldValidationProperty(
            db.Workspace,
            "ValDst",
            "Score",
            FieldValidationProperty.ValidationText,
            "Score must be positive",
            valDstDate);
        Assert.True(vt.Succeeded, vt.Refused?.NotWritten ?? vt.Accepted.Detail);
        db.OnSchemaPublished(vt.ExtentPages);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        byte[] actualSetup = db.Image.Snapshot();
        AssertNativeImageMatched("r-q76 after-accdb-setup-close", expectedSetup, actualSetup);
    }

    [Fact]
    public void R_q76_calc_decimal00_accdb_session2_matches_kept_snapshots()
    {
        // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 calls 110-198)
        string recPath = Path.Combine(
            "evidence",
            "r-q76-lab-ready-gate",
            "calc-decimal00-avg-currency-and-joined-delete",
            "r-q76-lab-ready-gate.calc-decimal00-avg-currency-and-joined-delete.6e2891041b.a1.json");
        Dictionary<string, byte[]> snaps = ReadSnapshots(recPath, "q76-q5.accdb");

        using var db = new WritableSqlFixture((byte[])snaps["after-accdb-setup-close"].Clone());

        // Call 130: DELETE T.* FROM T INNER JOIN P ON T.PId = P.Id WHERE P.Flag = 1
        ActionOutcome del1 = ActionExecutor.Execute("DELETE T.* FROM T INNER JOIN P ON T.PId = P.Id WHERE P.Flag = 1", db, DbFailOnError);
        Assert.True(del1.Succeeded, del1.Failure?.ToString());
        Assert.Equal(2, del1.RecordsAffected);

        // Call 137: UPDATE T INNER JOIN P ON T.PId = P.Id SET T.X = T.X + 1, P.Y = P.Y + 10 WHERE P.Flag = 10
        ActionOutcome upd = ActionExecutor.Execute("UPDATE T INNER JOIN P ON T.PId = P.Id SET T.X = T.X + 1, P.Y = P.Y + 10 WHERE P.Flag = 10", db, DbFailOnError);
        Assert.True(upd.Succeeded, upd.Failure?.ToString());
        Assert.Equal(1, upd.RecordsAffected);

        // Calls 180, 182, 184: three failing INSERT ... SELECT with dbFailOnError=128
        ActionOutcome f1 = ActionExecutor.Execute("INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id", db, DbFailOnError);
        Assert.True(!f1.Succeeded && f1.Failure?.Number == 3201, $"f1: {f1.Failure}");

        ActionOutcome f2 = ActionExecutor.Execute("INSERT INTO ReqDst (Cid, ReqText) SELECT Id, ReqText FROM Src ORDER BY Id", db, DbFailOnError);
        Assert.True(!f2.Succeeded && f2.Failure?.Number == 3314, $"f2: {f2.Failure}");

        ActionOutcome f3 = ActionExecutor.Execute("INSERT INTO ValDst (Cid, Score) SELECT Id, Score FROM Src ORDER BY Id", db, DbFailOnError);
        Assert.True(!f3.Succeeded && f3.Failure?.Number == 3316, $"f3: {f3.Failure}");

        // Call 186: CreateQueryDef("qInsChildren", "INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id")
        string qSql = "INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id";
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(qSql, connect: null);
        Assert.True(compiled.Succeeded, compiled.Failure?.ToString());
        ulong qDate = ReadObjectDateUpdate(snaps["after-accdb-final-close"], "qInsChildren");
        SchemaOutcome qd = db.OpenSchemaWriter(out _)!.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest("qInsChildren", compiled.Family, compiled.Rows!),
            qDate,
            qDate,
            out _);
        Assert.True(qd.Succeeded, qd.Refused?.NotWritten ?? qd.Accepted.Detail);
        db.OnSchemaPublished(qd.ExtentPages);

        // Call 187: qins.Execute(128) -> 3201
        ActionOutcome qf = ActionExecutor.Execute(qSql, db, DbFailOnError);
        Assert.False(qf.Succeeded);
        Assert.Equal(3201, qf.Failure?.Number);

        // Call 189: qins.Execute(0) -> succeeds with 1 row
        ActionOutcome qok = ActionExecutor.Execute(qSql, db, options: 0);
        Assert.True(qok.Succeeded, qok.Failure?.ToString());
        Assert.Equal(1, qok.RecordsAffected);

        // Open-database snapshot: ACE holds qins.Execute(0) in its 500ms write-behind cache until Close, while CalcDb
        // publishes synchronously; verify our open image is standalone-valid, then compare closed final snapshot byte/4-view.
        NativeImageReport openReport = NativeImageInspector.VerifyStandalone(
            db.Image.Snapshot(),
            D,
            new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: true));
        Assert.True(
            openReport.IsValid && openReport.Findings.Count == 0,
            "r-q76 after-accdb-smp88-open standalone findings: " +
            string.Join(" | ", openReport.Findings.Take(12).Select(f => $"[{f.Severity}] {f.View}/{f.Code}@{f.Path}: {f.Message}")));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertNativeImageMatched("r-q76 after-accdb-final-close", snaps["after-accdb-final-close"], db.Image.Snapshot());
    }

    [Fact]
    public void R_q76_calc_decimal00_mdb_session2_matches_kept_snapshots()
    {
        // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 calls 228-247)
        string recPath = Path.Combine(
            "evidence",
            "r-q76-lab-ready-gate",
            "calc-decimal00-avg-currency-and-joined-delete",
            "r-q76-lab-ready-gate.calc-decimal00-avg-currency-and-joined-delete.6e2891041b.a1.json");
        Dictionary<string, byte[]> snaps = ReadSnapshots(recPath, "q76-q5.mdb");

        using var db = new WritableSqlFixture((byte[])snaps["after-mdb-setup-close"].Clone());

        // Calls 229, 231, 233: three failing INSERT ... SELECT with dbFailOnError=128
        ActionOutcome f1 = ActionExecutor.Execute("INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id", db, DbFailOnError);
        Assert.True(!f1.Succeeded && f1.Failure?.Number == 3201, $"f1: {f1.Failure}");

        ActionOutcome f2 = ActionExecutor.Execute("INSERT INTO ReqDst (Cid, ReqText) SELECT Id, ReqText FROM Src ORDER BY Id", db, DbFailOnError);
        Assert.True(!f2.Succeeded && f2.Failure?.Number == 3314, $"f2: {f2.Failure}");

        ActionOutcome f3 = ActionExecutor.Execute("INSERT INTO ValDst (Cid, Score) SELECT Id, Score FROM Src ORDER BY Id", db, DbFailOnError);
        Assert.True(!f3.Succeeded && f3.Failure?.Number == 3316, $"f3: {f3.Failure}");

        // Call 235: CreateQueryDef("qInsChildren", ...)
        string qSql = "INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id";
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(qSql, connect: null);
        Assert.True(compiled.Succeeded, compiled.Failure?.ToString());
        ulong qDate = ReadObjectDateUpdate(snaps["after-mdb-final-close"], "qInsChildren");
        SchemaOutcome qd = db.OpenSchemaWriter(out _)!.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest("qInsChildren", compiled.Family, compiled.Rows!),
            qDate,
            qDate,
            out _);
        Assert.True(qd.Succeeded, qd.Refused?.NotWritten ?? qd.Accepted.Detail);
        db.OnSchemaPublished(qd.ExtentPages);

        // Call 236: mqins.Execute(128) -> 3201
        ActionOutcome qf = ActionExecutor.Execute(qSql, db, DbFailOnError);
        Assert.False(qf.Succeeded);
        Assert.Equal(3201, qf.Failure?.Number);

        // Call 238: mqins.Execute(0) -> succeeds with 1 row
        ActionOutcome qok = ActionExecutor.Execute(qSql, db, options: 0);
        Assert.True(qok.Succeeded, qok.Failure?.ToString());
        Assert.Equal(1, qok.RecordsAffected);

        // Open-database snapshot: ACE holds mqins.Execute(0) in its 500ms write-behind cache until Close; verify
        // standalone validity while open and 0-finding NativeImageComparison against after-mdb-final-close.
        NativeImageReport openReport = NativeImageInspector.VerifyStandalone(
            db.Image.Snapshot(),
            D,
            new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: true));
        Assert.True(
            openReport.IsValid && openReport.Findings.Count == 0,
            "r-q76 after-mdb-smp88-open standalone findings: " +
            string.Join(" | ", openReport.Findings.Take(12).Select(f => $"[{f.Severity}] {f.View}/{f.Code}@{f.Path}: {f.Message}")));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertNativeImageMatched("r-q76 after-mdb-final-close", snaps["after-mdb-final-close"], db.Image.Snapshot());
    }

    [Fact]
    public void Review12_negative_boundaries_stay_refused_by_name_or_preserve_recorded_shapes()
    {
        string recPath = Path.Combine(
            "evidence",
            "r-q76-lab-ready-gate",
            "calc-decimal00-avg-currency-and-joined-delete",
            "r-q76-lab-ready-gate.calc-decimal00-avg-currency-and-joined-delete.6e2891041b.a1.json");
        Dictionary<string, byte[]> mdbSnaps = ReadSnapshots(recPath, "q76-q5.mdb");

        // 1. Jet 4 MDB peer Workspace after a non-AutoNumber 3201 rollback stays refused before Close
        // (only the owning Workspace is recorded in r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete).
        using (var db = new WritableSqlFixture((byte[])mdbSnaps["after-mdb-setup-close"].Clone()))
        {
            ActionOutcome f1 = ActionExecutor.Execute("INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id", db, DbFailOnError);
            Assert.False(f1.Succeeded);
            Assert.Equal(3201, f1.Failure?.Number);

            QueryDefinitionCompilation qPeerCompiled = QueryDefinitionCompiler.Compile("SELECT PId FROM Parents", connect: null);
            Assert.True(qPeerCompiled.Succeeded);
            using TransactionCoordinator peerWs = db.CreatePeerWorkspace(2);
            SchemaOutcome peerQd = db.OpenSchemaWriter(out _)!.CreateQueryDef(
                peerWs,
                new CreateQueryDefRequest("qPeer", qPeerCompiled.Family, qPeerCompiled.Rows!),
                1,
                1,
                out _);
            Assert.False(peerQd.Succeeded);
            Assert.Equal(MutationOpen.Publication, peerQd.Accepted.Open);

            // Non-allocating peer-Workspace UPDATE on Jet 4 MDB while ws1 holds rollback extent is also refused (Gate 4 Finding #2).
            (TableDefinition parentsDef, TableEditContext parentsCtx) = (db.Table("Parents")!, db.EditContext("Parents", out _)!);
            using TableCursor peerCur = TableCursor.Open(new PageSource(db.Cache), D, parentsDef, db.PageCount, 0, out _)!;
            Assert.Equal(MoveOutcome.Moved, peerCur.MoveFirst());
            using var peerFrame = new EditFrame(parentsCtx, peerCur, peerWs);
            Assert.True(peerFrame.Edit().Succeeded);
            var oneVal = new NativeVariant { Vt = 3, Int64 = 1 };
            Assert.True(peerFrame.Assign(parentsDef.Columns[0], in oneVal).Succeeded);
            UpdateOutcome peerUpd = peerFrame.Update();
            Assert.False(peerUpd.Succeeded);
            Assert.Equal(MutationOpen.Publication, peerUpd.Open);
            Assert.True(peerFrame.CancelUpdate().Succeeded);

            // Jet 4 MDB SQL CREATE TABLE consuming SharedRollbackExtent stays refused (only ACCDB is recorded in rb-pending-extent-ddl-accdb).
            ActionOutcome mdbSqlCreate = ActionExecutor.Execute("CREATE TABLE ExtraMdb (K LONG)", db, DbFailOnError);
            Assert.False(mdbSqlCreate.Succeeded);
            Assert.NotNull(mdbSqlCreate.Failure?.NotModelled);
        }

        // 2. Shared ACCDB 3859 rollback while a TableDefAppend deferred commit is pending stays refused by name
        // (r-q76 call 41 only records exclusive ACCDB CreateDatabase session).
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)), D);
        using (var sharedDb = new WritableSqlFixture((byte[])emptyAccdb.Clone(), exclusive: false))
        {
            var binder = new ExpressionRuleBinder(sharedDb.Context);
            SchemaOutcome first = sharedDb.OpenSchemaWriter(out _)!.CreateTable(
                sharedDb.Workspace,
                new CreateTableRequest("T1", [new("ID", NewFieldType.Long)], SchemaRoute.Dao),
                1,
                1);
            Assert.True(first.Succeeded);
            sharedDb.OnSchemaPublished(first.ExtentPages);
            Assert.True(sharedDb.Workspace.TryPeekDeferredCatalogCommit(sharedDb.Cache, out _));

            SchemaOutcome sharedFail = sharedDb.OpenSchemaWriter(out _)!.CreateTable(
                sharedDb.Workspace,
                new CreateTableRequest(
                    "TBad",
                    [new("ID", NewFieldType.Long), new("A", NewFieldType.Long), new("C", NewFieldType.Decimal, Expression: "CCur([A])")],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                1,
                1);
            Assert.False(sharedFail.Succeeded);
            Assert.NotNull(sharedFail.Refused?.NotWritten);
        }

        // 3. Calculated Decimal storage TypeCode stays 0x10 (Numeric) for non-Int32 literals like r-q59 '[A] * 100000000000000',
        // while writing 0x04 (Long) for Int32 expressions '[A] * 2' and '12' (r-q76).
        using (var calcDb = new WritableSqlFixture((byte[])emptyAccdb.Clone(), exclusive: true))
        {
            var binder = new ExpressionRuleBinder(calcDb.Context);
            SchemaOutcome bigDec = calcDb.OpenSchemaWriter(out _)!.CreateTable(
                calcDb.Workspace,
                new CreateTableRequest(
                    "TBigDec",
                    [
                        new("ID", NewFieldType.Long),
                        new("A", NewFieldType.Long),
                        new("E", NewFieldType.Decimal, Expression: "[A] * 100000000000000"),
                    ],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                1,
                1);
            Assert.True(bigDec.Succeeded, bigDec.Refused?.NotWritten ?? bigDec.Accepted.Detail);
            calcDb.OnSchemaPublished(bigDec.ExtentPages);
            ColumnDescriptor eCol = Assert.Single(calcDb.Table("TBigDec")!.Columns, c => c.Name == "E");
            Assert.Equal(NativeTypes.Numeric, eCol.TypeCode);
            Assert.Equal(NativeTypes.Numeric, eCol.CalculatedResultType);

            // 4. Exclusive 3859 rollback with an unrecorded Memo prefix does NOT prematurely flush pending TableDefAppend (Gate 4 Finding #1).
            Assert.True(calcDb.Workspace.TryPeekDeferredCatalogCommit(calcDb.Cache, out _));
            SchemaOutcome memoPrefixRefused = calcDb.OpenSchemaWriter(out _)!.CreateTable(
                calcDb.Workspace,
                new CreateTableRequest(
                    "TMemoPrefix",
                    [new("ID", NewFieldType.Long), new("M", NewFieldType.Memo), new("C", NewFieldType.Decimal, Expression: "CCur([ID])")],
                    SchemaRoute.Dao,
                    RuleBinder: binder),
                1,
                1);
            Assert.False(memoPrefixRefused.Succeeded);
            Assert.False(memoPrefixRefused.PublishedAny);
            Assert.NotNull(memoPrefixRefused.Refused?.NotWritten);
            Assert.True(calcDb.Workspace.TryPeekDeferredCatalogCommit(calcDb.Cache, out _));
        }
    }

    private static Dictionary<string, byte[]> ReadSnapshots(string relativeRecordPath, string fileSuffix)
    {
        string recordPath = Path.Combine(SqlFixture.Root(), relativeRecordPath);
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? lastLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files" && ev.TryGetProperty("label", out JsonElement labelEl))
            {
                lastLabel = labelEl.GetString();
            }
            else if (kind == "handle"
                && lastLabel is not null
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(fileSuffix, StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && !snapshots.ContainsKey(lastLabel))
            {
                snapshots[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return snapshots;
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

    private static void AssertNativeImageMatched(
        string label,
        byte[] expected,
        byte[] actual,
        NativeImageInspectionOptions? options = null)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(expected, actual, D, options: options);
        if (verdict.Status != ComparisonStatus.Matched || verdict.Findings.Count > 0)
        {
            string details = string.Join(
                Environment.NewLine,
                verdict.Findings.Take(20).Select(f => $"  [{f.View}/{f.Severity}] {f.Code} @ {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})"));
            Assert.Fail($"{label}: NativeImageComparison returned {verdict.Status} with {verdict.Findings.Count} finding(s):{Environment.NewLine}{details}");
        }
    }
}
