using System.Security.Cryptography;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 154 Track 2 (<c>R-CAT-1</c>, <c>R-FMT-1</c>, <c>R-FMT-2</c>): closes the final two
/// <c>r-q77-lab-ready-gate</c> probes with 0-finding <see cref="NativeImageComparison"/> parity on every kept snapshot:
/// <list type="bullet">
/// <item><c>evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order</c> (<c>5b8e327f08.a1</c>
/// <c>after-setup-close</c>): braced-GUID DAO relation name <c>{11111111-1111-1111-1111-111111111111}</c> on ACCDB
/// General 1033/0 alongside <c>_Under</c>, <c>A_Rel</c>, <c>M_Rel</c>, and <c>PK_RelC</c>.</item>
/// <item><c>evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl</c> (<c>d131660665.a1</c>
/// <c>after-qd-close</c>, <c>after-excl-1ix-close</c>, <c>after-excl-close</c>, <c>after-shared-1ix-open</c>,
/// <c>after-shared-2ix-open</c>, <c>after-shared-close</c>, <c>after-ansi-ado-close</c>): exclusive and shared ACCDB
/// <c>TableDefs.Append</c> with <c>Counter</c> + scalar fields and 1–2 draft indexes (<c>PrimaryKey</c> + non-unique
/// <c>IX_T</c>), including deferred shared draft-index flushing and burst absorption.</item>
/// </list>
/// </summary>
public sealed class Wave154R77BracedRelAndDraftIndexTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private const string R77RelationsRelPath =
        @"evidence\r-q77-lab-ready-gate\adox-columns-order-ado-find-skip-and-relations-order\r-q77-lab-ready-gate.adox-columns-order-ado-find-skip-and-relations-order.5b8e327f08.a1.json";

    private const string R77DraftIndexRelPath =
        @"evidence\r-q77-lab-ready-gate\querydef-action-params-tabledefs-append-and-ansi92-ddl\r-q77-lab-ready-gate.querydef-action-params-tabledefs-append-and-ansi92-ddl.d131660665.a1.json";

    private const string BracedGuidRel = "{11111111-1111-1111-1111-111111111111}";
    private const ulong FixedTs = 0x40E6A2B93C4A6224UL;

    [Fact]
    public void R77_BracedGuidRelationNameAndFullSetup_ZeroFindingNativeImageParity()
    {
        // evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order (5b8e327f08.a1 calls 3-61)
        byte[] aceAfterSetup = ReadHandle(R77RelationsRelPath, "p0");
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral() with { CreationDateBits = FixedTs }, D);

        using WritableSqlFixture db = OpenExclusive(empty, FixedTs);
        foreach (string sql in new[]
        {
            "CREATE TABLE Emp (EmpId LONG CONSTRAINT PK_Emp PRIMARY KEY, DeptId LONG NOT NULL, EName TEXT(40))",
            "CREATE TABLE TFind (Id LONG CONSTRAINT PK_TFind PRIMARY KEY, K LONG)",
            "INSERT INTO TFind VALUES (1, 10)",
            "INSERT INTO TFind VALUES (2, 20)",
            "INSERT INTO TFind VALUES (3, 10)",
            "INSERT INTO TFind VALUES (4, 10)",
            "INSERT INTO TFind VALUES (5, 30)",
            "CREATE TABLE RelP (Id LONG CONSTRAINT PK_RelP PRIMARY KEY)",
            "CREATE TABLE RelC (Id LONG CONSTRAINT PK_RelC PRIMARY KEY, P1 LONG, P2 LONG, P3 LONG, P4 LONG)",
        })
        {
            ActionOutcome o = ActionExecutor.Execute(sql, db, options: 128);
            Assert.True(o.Succeeded, $"{sql}: {o.Failure}");
        }

        (string Name, string ChildCol)[] relSpecs =
        [
            ("M_Rel", "P1"),
            (BracedGuidRel, "P2"),
            ("_Under", "P3"),
            ("A_Rel", "P4"),
        ];
        foreach ((string relName, string childCol) in relSpecs)
        {
            SchemaOutcome relOut = db.OpenSchemaWriter(out _)!.AddForeignKey(
                db.Workspace,
                new AddForeignKeyRequest("RelC", new NewForeignKey(relName, [childCol], "RelP", ["Id"]), SchemaRoute.Dao),
                FixedTs,
                FixedTs);
            Assert.True(relOut.Succeeded, $"{relName}: {relOut.Refused?.NotWritten ?? relOut.Accepted.Detail}");
            db.OnSchemaPublished(relOut.ExtentPages);
        }

        foreach (string qName in new[] { "M_Qry", "{BraceQry}", "_UnderQry", "A_Qry" })
        {
            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile("SELECT EmpId FROM Emp");
            Assert.True(compiled.Succeeded, $"{qName}: {compiled.Failure}");
            SchemaOutcome qOut = db.OpenSchemaWriter(out _)!.CreateQueryDef(
                db.Workspace,
                new CreateQueryDefRequest(qName, compiled.Family, compiled.Rows!),
                FixedTs,
                FixedTs,
                out _);
            Assert.True(qOut.Succeeded, $"{qName}: {qOut.Refused?.NotWritten ?? qOut.Accepted.Detail}");
            db.OnSchemaPublished(qOut.ExtentPages);
        }

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }

        TableDefinition relC = db.Table("RelC")!;
        Assert.Equal(
            ["_Under", BracedGuidRel, "A_Rel", "M_Rel", "PK_RelC"],
            [.. relC.LogicalIndexes.Select(li => li.Name)]);
        TableDefinition relP = db.Table("RelP")!;
        Assert.Equal(
            [".rB", ".rC", ".rD", ".rE", "PK_RelP"],
            [.. relP.LogicalIndexes.Select(li => li.Name)]);

        byte[] candidate = db.Image.Snapshot();
        NativeImageVerdict verdict = NativeImageComparison.Compare(aceAfterSetup, candidate, D);
        Assert.True(verdict.Matched, string.Join(Environment.NewLine, verdict.Findings.Select(f => $"{f.View}/{f.Code} at {f.Path}: {f.Message}")));
        Assert.Empty(verdict.Findings);
    }

    [Fact]
    public void R77_BracedGuidRelationName_NegativeBoundariesRefused()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral() with { CreationDateBits = FixedTs }, D);
        using (var db = new WritableSqlFixture((byte[])empty.Clone()) { DateBitsProvider = () => FixedTs })
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE RelP (Id LONG CONSTRAINT PK_RelP PRIMARY KEY)", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE RelC (Id LONG CONSTRAINT PK_RelC PRIMARY KEY, P1 LONG, P2 LONG, P3 LONG)", db, options: 128).Succeeded);

            // 1. Non-GUID braced relation name is refused by name without writing.
            SchemaOutcome nonGuid = db.OpenSchemaWriter(out _)!.AddForeignKey(
                db.Workspace,
                new AddForeignKeyRequest("RelC", new NewForeignKey("{BraceRel}", ["P1"], "RelP", ["Id"]), SchemaRoute.Dao),
                FixedTs,
                FixedTs);
            Assert.NotNull(nonGuid.Refused);
            Assert.Null(nonGuid.Refused!.Value.Error);
            Assert.False(nonGuid.PublishedAny);

            // 2. SQL route braced GUID FK is refused by name without writing.
            SchemaOutcome sqlRoute = db.OpenSchemaWriter(out _)!.AddForeignKey(
                db.Workspace,
                new AddForeignKeyRequest("RelC", new NewForeignKey(BracedGuidRel, ["P1"], "RelP", ["Id"]), SchemaRoute.Sql),
                FixedTs,
                FixedTs);
            Assert.NotNull(sqlRoute.Refused);
            Assert.Null(sqlRoute.Refused!.Value.Error);
            Assert.False(sqlRoute.PublishedAny);

            // 3. First braced GUID DAO relation succeeds, then a SECOND braced GUID relation on the same child table is refused.
            SchemaOutcome firstGuid = db.OpenSchemaWriter(out _)!.AddForeignKey(
                db.Workspace,
                new AddForeignKeyRequest("RelC", new NewForeignKey(BracedGuidRel, ["P1"], "RelP", ["Id"]), SchemaRoute.Dao),
                FixedTs,
                FixedTs);
            Assert.True(firstGuid.Succeeded, firstGuid.Refused?.NotWritten);
            db.OnSchemaPublished(firstGuid.ExtentPages);

            SchemaOutcome secondGuid = db.OpenSchemaWriter(out _)!.AddForeignKey(
                db.Workspace,
                new AddForeignKeyRequest("RelC", new NewForeignKey("{22222222-2222-2222-2222-222222222222}", ["P2"], "RelP", ["Id"]), SchemaRoute.Dao),
                FixedTs,
                FixedTs);
            Assert.NotNull(secondGuid.Refused);
            Assert.Null(secondGuid.Refused!.Value.Error);
            Assert.False(secondGuid.PublishedAny);

            // 4. Digit-leading DAO relation added while a braced GUID FK exists on RelC is refused ('{' vs '0' not recorded).
            SchemaOutcome digitNeighbour = db.OpenSchemaWriter(out _)!.AddForeignKey(
                db.Workspace,
                new AddForeignKeyRequest("RelC", new NewForeignKey("0_Rel", ["P3"], "RelP", ["Id"]), SchemaRoute.Dao),
                FixedTs,
                FixedTs);
            Assert.NotNull(digitNeighbour.Refused);
            Assert.Null(digitNeighbour.Refused!.Value.Error);
            Assert.False(digitNeighbour.PublishedAny);
        }

        // 5. Braced GUID relation against an existing digit-leading index (0_ix) is refused without writing.
        using (var dbDigit = new WritableSqlFixture((byte[])empty.Clone()) { DateBitsProvider = () => FixedTs })
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE RelP (Id LONG CONSTRAINT PK_RelP PRIMARY KEY)", dbDigit, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE RelC (Id LONG CONSTRAINT PK_RelC PRIMARY KEY, P1 LONG, K LONG)", dbDigit, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX 0_ix ON RelC (K)", dbDigit, options: 128).Succeeded);

            SchemaOutcome againstDigit = dbDigit.OpenSchemaWriter(out _)!.AddForeignKey(
                dbDigit.Workspace,
                new AddForeignKeyRequest("RelC", new NewForeignKey(BracedGuidRel, ["P1"], "RelP", ["Id"]), SchemaRoute.Dao),
                FixedTs,
                FixedTs);
            Assert.NotNull(againstDigit.Refused);
            Assert.Null(againstDigit.Refused!.Value.Error);
            Assert.False(againstDigit.PublishedAny);
        }

        // 6. Jet 4 MDB braced GUID DAO relation is refused without writing.
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral() with { CreationDateBits = FixedTs }, D);
        using (var mdb = new WritableSqlFixture(emptyMdb) { DateBitsProvider = () => FixedTs })
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE RelP (Id LONG CONSTRAINT PK_RelP PRIMARY KEY)", mdb, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE RelC (Id LONG CONSTRAINT PK_RelC PRIMARY KEY, P1 LONG)", mdb, options: 128).Succeeded);

            SchemaOutcome mdbGuid = mdb.OpenSchemaWriter(out _)!.AddForeignKey(
                mdb.Workspace,
                new AddForeignKeyRequest("RelC", new NewForeignKey(BracedGuidRel, ["P1"], "RelP", ["Id"]), SchemaRoute.Dao),
                FixedTs,
                FixedTs);
            Assert.NotNull(mdbGuid.Refused);
            Assert.Null(mdbGuid.Refused!.Value.Error);
            Assert.False(mdbGuid.PublishedAny);
        }

        // 7. Non-General-1033/0 collation (German 1031) braced GUID DAO relation is refused without writing.
        TextSortOrder german = new(1031, 0, 0);
        Assert.True(NewDatabaseRequest.TryGetNativeCodePage(german, out ushort germanCp));
        byte[] germanAccdb = NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(FileFormat.Ace2007, german, germanCp, FixedTs), D);
        using (var deDb = new WritableSqlFixture(germanAccdb) { DateBitsProvider = () => FixedTs })
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE RelP (Id LONG CONSTRAINT PK_RelP PRIMARY KEY)", deDb, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE RelC (Id LONG CONSTRAINT PK_RelC PRIMARY KEY, P1 LONG)", deDb, options: 128).Succeeded);

            SchemaOutcome deGuid = deDb.OpenSchemaWriter(out _)!.AddForeignKey(
                deDb.Workspace,
                new AddForeignKeyRequest("RelC", new NewForeignKey(BracedGuidRel, ["P1"], "RelP", ["Id"]), SchemaRoute.Dao),
                FixedTs,
                FixedTs);
            Assert.NotNull(deGuid.Refused);
            Assert.Null(deGuid.Refused!.Value.Error);
            Assert.False(deGuid.PublishedAny);
        }
    }

    [Fact]
    public void R77_ExclusiveAndSharedAccdbDraftIndexes_ZeroFindingNativeImageParityAcrossAllSnapshots()
    {
        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1)
        byte[] pex0 = ReadHandle(R77DraftIndexRelPath, "pex0");
        byte[] pex1 = ReadHandle(R77DraftIndexRelPath, "pex1");
        byte[] pex3 = ReadHandle(R77DraftIndexRelPath, "pex3");
        byte[] psh0 = ReadHandle(R77DraftIndexRelPath, "psh0");
        byte[] psh1 = ReadHandle(R77DraftIndexRelPath, "psh1");
        byte[] psh2 = ReadHandle(R77DraftIndexRelPath, "psh2");
        byte[] psh3 = ReadHandle(R77DraftIndexRelPath, "psh3");
        byte[] pqd = ReadHandle(R77DraftIndexRelPath, "pqd");
        byte[] pan0 = ReadHandle(R77DraftIndexRelPath, "pan0");
        byte[] pan1 = ReadHandle(R77DraftIndexRelPath, "pan1");

        NewField[] tFields =
        [
            new NewField("Id", NewFieldType.Counter),
            new NewField("B", NewFieldType.Byte),
            new NewField("S", NewFieldType.Short),
            new NewField("D", NewFieldType.Double),
            new NewField("Dt", NewFieldType.DateTime),
            new NewField("T", NewFieldType.Text, Size: 30),
        ];
        NewIndex pkIdx = new("PrimaryKey", ["Id"], PrimaryKey: true, Unique: true);
        NewIndex ixT = new("IX_T", ["T"], PrimaryKey: false, Unique: false);

        // 1. Exclusive ACCDB session 1: T1Ix (6 fields + PrimaryKey) -> Close -> pex1 (after-excl-1ix-close)
        byte[] afterExcl1;
        using (WritableSqlFixture dex1 = OpenExclusive(pex0, FixedTs))
        {
            SchemaOutcome o1 = dex1.OpenSchemaWriter(out _)!.CreateTable(
                dex1.Workspace,
                new CreateTableRequest("T1Ix", tFields, SchemaRoute.Dao, Indexes: [pkIdx]),
                FixedTs,
                FixedTs);
            Assert.True(o1.Succeeded, o1.Refused?.NotWritten ?? o1.Accepted.Detail);
            dex1.OnSchemaPublished(o1.ExtentPages);
            Assert.True(dex1.Workspace.NeedsCloseCommit(dex1.Cache));
            Assert.Equal(MutationOpen.None, dex1.Workspace.PublishCloseCommit(dex1.Cache).Open);
            afterExcl1 = dex1.Image.Snapshot();
        }
        Assert.Equal(pex1.Length, afterExcl1.Length);
        Assert.Equal(pex1[0x0E00], afterExcl1[0x0E00]); // 0x09
        AssertZeroFindings(pex1, afterExcl1, openDb: false, "after-excl-1ix-close");

        // 2. Exclusive ACCDB session 2: T2Ix (6 fields + PrimaryKey + non-unique IX_T) -> Close -> pex3 (after-excl-close)
        byte[] afterExcl2;
        using (WritableSqlFixture dex2 = OpenExclusive(afterExcl1, FixedTs))
        {
            SchemaOutcome o2 = dex2.OpenSchemaWriter(out _)!.CreateTable(
                dex2.Workspace,
                new CreateTableRequest("T2Ix", tFields, SchemaRoute.Dao, Indexes: [pkIdx, ixT]),
                FixedTs,
                FixedTs);
            Assert.True(o2.Succeeded, o2.Refused?.NotWritten ?? o2.Accepted.Detail);
            dex2.OnSchemaPublished(o2.ExtentPages);
            Assert.True(dex2.Workspace.NeedsCloseCommit(dex2.Cache));
            Assert.Equal(MutationOpen.None, dex2.Workspace.PublishCloseCommit(dex2.Cache).Open);

            TableDefinition t2 = dex2.Table("T2Ix")!;
            Assert.Equal(["IX_T", "PrimaryKey"], [.. t2.LogicalIndexes.Select(li => li.Name)]);
            Assert.Equal(0x89, t2.PhysicalIndexes[0].Flags);
            Assert.Equal(0x80, t2.PhysicalIndexes[1].Flags);
            afterExcl2 = dex2.Image.Snapshot();
        }
        Assert.Equal(pex3.Length, afterExcl2.Length);
        Assert.Equal(pex3[0x0E00], afterExcl2[0x0E00]); // 0x11
        AssertZeroFindings(pex3, afterExcl2, openDb: false, "after-excl-close");

        // 3. Shared ACCDB single session: T1Ix (open -> psh1) -> T2Ix (open -> psh2) -> Close (closed -> psh3)
        using (var dsh = new WritableSqlFixture((byte[])psh0.Clone()) { DateBitsProvider = () => FixedTs })
        {
            SchemaOutcome s1 = dsh.OpenSchemaWriter(out _)!.CreateTable(
                dsh.Workspace,
                new CreateTableRequest("T1Ix", tFields, SchemaRoute.Dao, Indexes: [pkIdx]),
                FixedTs,
                FixedTs);
            Assert.True(s1.Succeeded, s1.Refused?.NotWritten ?? s1.Accepted.Detail);
            dsh.OnSchemaPublished(s1.ExtentPages);

            byte[] open1 = dsh.Image.Snapshot();
            Assert.Equal(psh1.Length, open1.Length); // 45 pages
            Assert.Equal(psh1[0x0E02], open1[0x0E02]); // 0x06
            Assert.Empty(dsh.Table("T1Ix")!.LogicalIndexes);
            AssertZeroFindings(psh1, open1, openDb: true, "after-shared-1ix-open");

            SchemaOutcome s2 = dsh.OpenSchemaWriter(out _)!.CreateTable(
                dsh.Workspace,
                new CreateTableRequest("T2Ix", tFields, SchemaRoute.Dao, Indexes: [pkIdx, ixT]),
                FixedTs,
                FixedTs);
            Assert.True(s2.Succeeded, s2.Refused?.NotWritten ?? s2.Accepted.Detail);
            dsh.OnSchemaPublished(s2.ExtentPages);

            byte[] open2 = dsh.Image.Snapshot();
            Assert.Equal(psh2.Length, open2.Length); // 48 pages
            Assert.Equal(psh2[0x0E02], open2[0x0E02]); // 0x0C
            Assert.Equal(["PrimaryKey"], [.. dsh.Table("T1Ix")!.LogicalIndexes.Select(li => li.Name)]);
            Assert.Empty(dsh.Table("T2Ix")!.LogicalIndexes);
            AssertZeroFindings(psh2, open2, openDb: true, "after-shared-2ix-open");

            Assert.True(dsh.Workspace.NeedsCloseCommit(dsh.Cache));
            Assert.Equal(MutationOpen.None, dsh.Workspace.PublishCloseCommit(dsh.Cache).Open);
            dsh.OnSchemaPublished(dsh.Cache.KnownExtentPages);

            byte[] closed = dsh.Image.Snapshot();
            Assert.Equal(psh3.Length, closed.Length); // 50 pages
            Assert.Equal(psh3[0x0E02], closed[0x0E02]); // 0x0E
            Assert.Equal(["PrimaryKey"], [.. dsh.Table("T1Ix")!.LogicalIndexes.Select(li => li.Name)]);
            Assert.Equal(["IX_T", "PrimaryKey"], [.. dsh.Table("T2Ix")!.LogicalIndexes.Select(li => li.Name)]);
            AssertZeroFindings(psh3, closed, openDb: false, "after-shared-close");
        }

        // 4. Verify remaining kept snapshots in d131660665.a1: after-qd-close (pqd) & after-ansi-ado-close (pan1).
        byte[] blankQd = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral() with { CreationDateBits = FixedTs }, D);
        using (WritableSqlFixture dqd = OpenExclusive(blankQd, FixedTs))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TQ (Id LONG CONSTRAINT PK_TQ PRIMARY KEY, B BYTE, Tag TEXT(20))", dqd, options: 128).Succeeded);
            (string Name, string Sql)[] qds =
            [
                ("QInsP", "PARAMETERS pId Long, pB Byte, pTag Text(20); INSERT INTO TQ (Id, B, Tag) VALUES ([pId], [pB], [pTag])"),
                ("QDelP", "PARAMETERS pB Byte; DELETE FROM TQ WHERE B = [pB]"),
                ("QInsImp", "INSERT INTO TQ (Id, B, Tag) VALUES ([pId], [pB], [pTag])"),
            ];
            foreach ((string name, string sql) in qds)
            {
                QueryDefinitionCompilation c = QueryDefinitionCompiler.Compile(sql);
                Assert.True(c.Succeeded, $"{name}: {c.Failure}");
                SchemaOutcome qo = dqd.OpenSchemaWriter(out _)!.CreateQueryDef(
                    dqd.Workspace, new CreateQueryDefRequest(name, c.Family, c.Rows!), FixedTs, FixedTs, out _);
                Assert.True(qo.Succeeded, $"{name}: {qo.Refused?.NotWritten ?? qo.Accepted.Detail}");
                dqd.OnSchemaPublished(qo.ExtentPages);
            }
            Assert.True(ActionExecutor.Execute("INSERT INTO TQ (Id, B, Tag) VALUES (1, 42, 'row1')", dqd, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO TQ (Id, B, Tag) VALUES (2, 255, 'row2')", dqd, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("DELETE FROM TQ WHERE B = 42", dqd, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO TQ (Id, B, Tag) VALUES (3, 77, 'imp')", dqd, options: 128).Succeeded);
            if (dqd.Workspace.NeedsCloseCommit(dqd.Cache))
            {
                Assert.Equal(MutationOpen.None, dqd.Workspace.PublishCloseCommit(dqd.Cache).Open);
            }
            AssertZeroFindings(pqd, dqd.Image.Snapshot(), openDb: false, "after-qd-close");
        }

        using (var dansi = new WritableSqlFixture((byte[])pan0.Clone()) { DateBitsProvider = () => FixedTs })
        {
            ActionOutcome cAnsi = ActionExecutor.Execute(
                "CREATE TABLE AnsiT1 (Id INT CONSTRAINT PK_Ansi1 PRIMARY KEY, C_Tiny TINYINT, C_SmallDt SMALLDATETIME, C_NChar NCHAR(10), C_NVarChar NVARCHAR(20), C_NText NTEXT, C_Num NUMERIC(8, 3))",
                dansi,
                source: ActionErrorSource.Ado,
                options: 128);
            Assert.True(cAnsi.Succeeded, cAnsi.Failure?.ToString());
            foreach (string ins in new[]
            {
                "INSERT INTO AnsiT1 VALUES (1, 200, '2026-05-01 12:30:00', 'abc', 'def', 'longtext', 12345.678)",
                "INSERT INTO AnsiT1 VALUES (2, -1, '2026-05-01', 'x', 'y', 'z', 1.5)",
                "INSERT INTO AnsiT1 VALUES (3, 256, '2026-05-01', 'x', 'y', 'z', 1.5)",
            })
            {
                ActionOutcome insOut = ActionExecutor.Execute(ins, dansi, source: ActionErrorSource.Ado, options: 128);
                Assert.True(insOut.Succeeded, $"{ins}: {insOut.Failure}");
            }
            if (dansi.Workspace.NeedsCloseCommit(dansi.Cache))
            {
                Assert.Equal(MutationOpen.None, dansi.Workspace.PublishCloseCommit(dansi.Cache).Open);
            }
            AssertZeroFindings(pan1, dansi.Image.Snapshot(), openDb: false, "after-ansi-ado-close");
        }
    }

    [Fact]
    public void R77_DraftIndexes_NegativeBoundariesAndInterveningWriteFlush()
    {
        NewField[] tFields =
        [
            new NewField("Id", NewFieldType.Counter),
            new NewField("B", NewFieldType.Byte),
            new NewField("S", NewFieldType.Short),
            new NewField("D", NewFieldType.Double),
            new NewField("Dt", NewFieldType.DateTime),
            new NewField("T", NewFieldType.Text, Size: 30),
        ];
        NewIndex pkIdx = new("PrimaryKey", ["Id"], PrimaryKey: true, Unique: true);
        NewIndex ixT = new("IX_T", ["T"], PrimaryKey: false, Unique: false);

        // 1. Jet 4 MDB with 2 draft indexes is refused by name.
        byte[] emptyMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral() with { CreationDateBits = FixedTs }, D);
        using (var mdb = new WritableSqlFixture(emptyMdb) { DateBitsProvider = () => FixedTs })
        {
            SchemaOutcome o = mdb.OpenSchemaWriter(out _)!.CreateTable(
                mdb.Workspace,
                new CreateTableRequest("T2Mdb", tFields, SchemaRoute.Dao, Indexes: [pkIdx, ixT]),
                FixedTs,
                FixedTs);
            Assert.NotNull(o.Refused);
            Assert.Null(o.Refused!.Value.Error);
            Assert.False(o.PublishedAny);
        }

        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral() with { CreationDateBits = FixedTs }, D);

        // 2. Unrecorded 2nd draft index neighbours on ACCDB DAO (Unique, Descending, non-Text, 3 indexes,
        //    explicit Counter Seed/Increment, Counter not at column 0) stay refused without writing.
        using (var dsh = new WritableSqlFixture((byte[])emptyAccdb.Clone()) { DateBitsProvider = () => FixedTs })
        {
            SchemaOutcome uniqSecond = dsh.OpenSchemaWriter(out _)!.CreateTable(
                dsh.Workspace,
                new CreateTableRequest("TUq2", tFields, SchemaRoute.Dao, Indexes: [pkIdx, new NewIndex("UX_T", ["T"], PrimaryKey: false, Unique: true)]),
                FixedTs,
                FixedTs);
            Assert.NotNull(uniqSecond.Refused);
            Assert.False(uniqSecond.PublishedAny);

            SchemaOutcome descSecond = dsh.OpenSchemaWriter(out _)!.CreateTable(
                dsh.Workspace,
                new CreateTableRequest("TDesc2", tFields, SchemaRoute.Dao, Indexes: [pkIdx, new NewIndex("IX_T", ["T"], PrimaryKey: false, Unique: false, Descending: [true])]),
                FixedTs,
                FixedTs);
            Assert.NotNull(descSecond.Refused);
            Assert.False(descSecond.PublishedAny);

            SchemaOutcome nonTextSecond = dsh.OpenSchemaWriter(out _)!.CreateTable(
                dsh.Workspace,
                new CreateTableRequest("TNum2", tFields, SchemaRoute.Dao, Indexes: [pkIdx, new NewIndex("IX_S", ["S"], PrimaryKey: false, Unique: false)]),
                FixedTs,
                FixedTs);
            Assert.NotNull(nonTextSecond.Refused);
            Assert.False(nonTextSecond.PublishedAny);

            SchemaOutcome threeIndexes = dsh.OpenSchemaWriter(out _)!.CreateTable(
                dsh.Workspace,
                new CreateTableRequest("TThree", tFields, SchemaRoute.Dao, Indexes: [pkIdx, ixT, new NewIndex("IX_T2", ["T"], PrimaryKey: false, Unique: false)]),
                FixedTs,
                FixedTs);
            Assert.NotNull(threeIndexes.Refused);
            Assert.False(threeIndexes.PublishedAny);

            SchemaOutcome seededCounter = dsh.OpenSchemaWriter(out _)!.CreateTable(
                dsh.Workspace,
                new CreateTableRequest("TSeed", [new NewField("Id", NewFieldType.Counter, Seed: 10, Increment: 2), new NewField("T", NewFieldType.Text, Size: 30)], SchemaRoute.Dao, Indexes: [pkIdx, ixT]),
                FixedTs,
                FixedTs);
            Assert.NotNull(seededCounter.Refused);
            Assert.False(seededCounter.PublishedAny);

            SchemaOutcome nonFirstCounter = dsh.OpenSchemaWriter(out _)!.CreateTable(
                dsh.Workspace,
                new CreateTableRequest("TNonZero", [new NewField("B", NewFieldType.Byte), new NewField("Id", NewFieldType.Counter), new NewField("T", NewFieldType.Text, Size: 30)], SchemaRoute.Dao, Indexes: [pkIdx, ixT]),
                FixedTs,
                FixedTs);
            Assert.NotNull(nonFirstCounter.Refused);
            Assert.False(nonFirstCounter.PublishedAny);

            // 3. While DraftTableDefIndexes is pending, an un-flushed row INSERT refuses by name (never silently
            //    corrupting PrimaryKey with a stale 0-index EditContext); once flushed, reserved leaf pages stay
            //    consumed out of the session reserved extent and PrimaryKey 3022 is enforced.
            SchemaOutcome created = dsh.OpenSchemaWriter(out _)!.CreateTable(
                dsh.Workspace,
                new CreateTableRequest("TFlush", tFields, SchemaRoute.Dao, Indexes: [pkIdx, ixT]),
                FixedTs,
                FixedTs);
            Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
            dsh.OnSchemaPublished(created.ExtentPages);

            ActionOutcome unflushedInsert = ActionExecutor.Execute("INSERT INTO TFlush (Id, B, S, D, Dt, T) VALUES (1, 1, 2, 3.5, #2026-05-01#, 'alpha')", dsh, options: 128);
            Assert.False(unflushedInsert.Succeeded);
            Assert.True(unflushedInsert.Failure!.IsNotModelled);

            Assert.Equal(MutationOpen.None, dsh.Workspace.FlushDeferredCatalogCommitIfAny(dsh.Cache).Open);
            dsh.OnSchemaPublished(dsh.Cache.KnownExtentPages);
            Assert.Equal(["IX_T", "PrimaryKey"], [.. dsh.Table("TFlush")!.LogicalIndexes.Select(li => li.Name)]);

            Assert.True(ActionExecutor.Execute("INSERT INTO TFlush (Id, B, S, D, Dt, T) VALUES (1, 1, 2, 3.5, #2026-05-01#, 'alpha')", dsh, options: 128).Succeeded);
            dsh.OnSchemaPublished(dsh.Cache.KnownExtentPages);

            ActionOutcome dupPk = ActionExecutor.Execute("INSERT INTO TFlush (Id, B, S, D, Dt, T) VALUES (1, 1, 2, 3.5, #2026-05-01#, 'beta')", dsh, options: 128);
            Assert.False(dupPk.Succeeded);
            Assert.Equal(3022, dupPk.Failure!.Number);

            Assert.Equal(MutationOpen.None, dsh.Workspace.PublishCloseCommit(dsh.Cache).Open);
            NativeImageReport standalone = NativeImageInspector.VerifyStandalone(dsh.Image.Snapshot(), D);
            Assert.Empty(standalone.Findings);
        }

        // 4. Exclusive ACCDB Counter + draft PK with unrecorded Currency column, Required=true, Seed/Increment, or generated PK name stays refused without writing.
        using (WritableSqlFixture dex = OpenExclusive(emptyAccdb, FixedTs))
        {
            SchemaOutcome withCur = dex.OpenSchemaWriter(out _)!.CreateTable(
                dex.Workspace,
                new CreateTableRequest("TCur", [new NewField("Id", NewFieldType.Counter), new NewField("C", NewFieldType.Currency)], SchemaRoute.Dao, Indexes: [pkIdx]),
                FixedTs,
                FixedTs);
            Assert.NotNull(withCur.Refused);
            Assert.False(withCur.PublishedAny);

            SchemaOutcome withReq = dex.OpenSchemaWriter(out _)!.CreateTable(
                dex.Workspace,
                new CreateTableRequest("TReq", [new NewField("Id", NewFieldType.Counter), new NewField("T", NewFieldType.Text, Size: 20, Required: true)], SchemaRoute.Dao, Indexes: [pkIdx]),
                FixedTs,
                FixedTs);
            Assert.NotNull(withReq.Refused);
            Assert.False(withReq.PublishedAny);

            SchemaOutcome withSeed = dex.OpenSchemaWriter(out _)!.CreateTable(
                dex.Workspace,
                new CreateTableRequest("TExSeed", [new NewField("Id", NewFieldType.Counter, Seed: 5, Increment: 1), new NewField("B", NewFieldType.Byte), new NewField("T", NewFieldType.Text, Size: 20)], SchemaRoute.Dao, Indexes: [pkIdx]),
                FixedTs,
                FixedTs);
            Assert.NotNull(withSeed.Refused);
            Assert.False(withSeed.PublishedAny);

            SchemaOutcome withGenName = dex.OpenSchemaWriter(out _)!.CreateTable(
                dex.Workspace,
                new CreateTableRequest("TExGen", [new NewField("Id", NewFieldType.Counter), new NewField("B", NewFieldType.Byte), new NewField("T", NewFieldType.Text, Size: 20)], SchemaRoute.Dao, Indexes: [new NewIndex("PrimaryKey", ["Id"], PrimaryKey: true, Unique: true, IsGeneratedName: true)]),
                FixedTs,
                FixedTs);
            Assert.NotNull(withGenName.Refused);
            Assert.False(withGenName.PublishedAny);
        }
    }

    private static void AssertZeroFindings(byte[] oracle, byte[] candidate, bool openDb, string label)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(
            oracle,
            candidate,
            D,
            options: new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: openDb));
        Assert.True(
            verdict.Matched,
            $"{label}: {string.Join(Environment.NewLine, verdict.Findings.Select(f => $"{f.View}/{f.Code} at {f.Path}: {f.Message}"))}");
        Assert.Empty(verdict.Findings);
    }

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private sealed class ExclusivePublisherWrapper(IPublicationTarget inner) : IPublicationTarget
    {
        public bool IsExclusiveSession(PageCache cache) => true;

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
            => inner.Writable(cache, pages, out failure);
    }

    private static WritableSqlFixture OpenExclusive(byte[] image, ulong ts)
    {
        var db = new WritableSqlFixture((byte[])image.Clone()) { DateBitsProvider = () => ts };
        db.Workspace.Publisher = new ExclusivePublisherWrapper(db);
        return db;
    }

    [Fact]
    public void R77_DraftTableDefIndexes_NewBurstFlushSqlCreateAndUnrecordedFollowUpsRemainConsistent()
    {
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral() with { CreationDateBits = FixedTs }, D);
        NewField[] tFields =
        [
            new NewField("Id", NewFieldType.Counter),
            new NewField("T", NewFieldType.Text, Size: 30),
        ];
        NewIndex pkIdx = new("PrimaryKey", ["Id"], PrimaryKey: true, Unique: true);
        NewIndex ixT = new("IX_T", ["T"], PrimaryKey: false, Unique: false);

        // 1. New-burst (>= ObservedNewBurstMin) DAO TableDefs.Append flushes DraftTableDefIndexes, refreshes
        //    sessionReserved + effectivePageCount, and leaves a 0-finding standalone image at Close.
        using (var dBurst = new WritableSqlFixture((byte[])emptyAccdb.Clone()) { DateBitsProvider = () => FixedTs })
        {
            TimeSpan now = TimeSpan.FromSeconds(1);
            dBurst.Workspace.Clock = () => now;

            SchemaOutcome t1 = dBurst.OpenSchemaWriter(out _)!.CreateTable(
                dBurst.Workspace,
                new CreateTableRequest("T1Burst", tFields, SchemaRoute.Dao, Indexes: [pkIdx, ixT]),
                FixedTs,
                FixedTs);
            Assert.True(t1.Succeeded, t1.Refused?.NotWritten ?? t1.Accepted.Detail);
            dBurst.OnSchemaPublished(t1.ExtentPages);

            now += TransactionCoordinator.ObservedNewBurstMin + TimeSpan.FromMilliseconds(100);
            SchemaOutcome t2 = dBurst.OpenSchemaWriter(out _)!.CreateTable(
                dBurst.Workspace,
                new CreateTableRequest("T2Burst", tFields, SchemaRoute.Dao, Indexes: [pkIdx]),
                FixedTs,
                FixedTs);
            Assert.True(t2.Succeeded, t2.Refused?.NotWritten ?? t2.Accepted.Detail);
            dBurst.OnSchemaPublished(t2.ExtentPages);

            Assert.Equal(MutationOpen.None, dBurst.Workspace.PublishCloseCommit(dBurst.Cache).Open);
            Assert.Empty(NativeImageInspector.VerifyStandalone(dBurst.Image.Snapshot(), D).Findings);
        }

        // 2. SQL CREATE TABLE after a pending DraftTableDefIndexes flushes cleanly, refreshes reserved pages & extent,
        //    and leaves a 0-finding standalone image at Close.
        using (var dSql = new WritableSqlFixture((byte[])emptyAccdb.Clone()) { DateBitsProvider = () => FixedTs })
        {
            SchemaOutcome t1 = dSql.OpenSchemaWriter(out _)!.CreateTable(
                dSql.Workspace,
                new CreateTableRequest("TDaoFirst", tFields, SchemaRoute.Dao, Indexes: [pkIdx]),
                FixedTs,
                FixedTs);
            Assert.True(t1.Succeeded, t1.Refused?.NotWritten ?? t1.Accepted.Detail);
            dSql.OnSchemaPublished(t1.ExtentPages);

            ActionOutcome tSql = ActionExecutor.Execute(
                "CREATE TABLE TSqlSecond (Id LONG CONSTRAINT PK_Sql PRIMARY KEY)",
                dSql,
                options: 128);
            Assert.True(tSql.Succeeded, tSql.Failure?.ToString());
            dSql.OnSchemaPublished(dSql.Cache.KnownExtentPages);

            Assert.Equal(MutationOpen.None, dSql.Workspace.PublishCloseCommit(dSql.Cache).Open);
            Assert.Empty(NativeImageInspector.VerifyStandalone(dSql.Image.Snapshot(), D).Findings);
        }

        // 3. Unrecorded follow-ups while DraftTableDefIndexes is pending (CreateQueryDef, RenameTable, failing
        //    draft TableDefs.Append) refuse without writing or corrupting reserved leaf pages; Close stays 0-finding.
        using (var dGuard = new WritableSqlFixture((byte[])emptyAccdb.Clone()) { DateBitsProvider = () => FixedTs })
        {
            SchemaOutcome t1 = dGuard.OpenSchemaWriter(out _)!.CreateTable(
                dGuard.Workspace,
                new CreateTableRequest("TGuard", tFields, SchemaRoute.Dao, Indexes: [pkIdx, ixT]),
                FixedTs,
                FixedTs);
            Assert.True(t1.Succeeded, t1.Refused?.NotWritten ?? t1.Accepted.Detail);
            dGuard.OnSchemaPublished(t1.ExtentPages);

            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile("SELECT Id FROM TGuard");
            Assert.True(compiled.Succeeded, compiled.Failure?.ToString());
            SchemaOutcome qOut = dGuard.OpenSchemaWriter(out _)!.CreateQueryDef(
                dGuard.Workspace,
                new CreateQueryDefRequest("QGuard", compiled.Family, compiled.Rows!),
                FixedTs,
                FixedTs,
                out _);
            Assert.False(qOut.Succeeded);
            Assert.False(qOut.PublishedAny);

            SchemaOutcome renOut = dGuard.OpenSchemaWriter(out _)!.RenameTable(
                dGuard.Workspace,
                new RenameTableRequest("TGuard", "TGuard2", SchemaRoute.Dao),
                FixedTs);
            Assert.False(renOut.Succeeded);
            Assert.False(renOut.PublishedAny);

            SchemaOutcome failDraft = dGuard.OpenSchemaWriter(out _)!.CreateTable(
                dGuard.Workspace,
                new CreateTableRequest("TBad256", [new NewField("S", NewFieldType.Text, Size: 256)], SchemaRoute.Dao),
                FixedTs,
                FixedTs);
            Assert.False(failDraft.Succeeded);
            Assert.False(failDraft.PublishedAny);

            Assert.Equal(MutationOpen.None, dGuard.Workspace.PublishCloseCommit(dGuard.Cache).Open);
            Assert.Empty(NativeImageInspector.VerifyStandalone(dGuard.Image.Snapshot(), D).Findings);
        }
    }
}
