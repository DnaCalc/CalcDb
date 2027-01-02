using System.Security.Cryptography;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Storage;
using CalcDb.Values;
using Xunit.Abstractions;
using CalcDb.Isam.Transactions;
using System.Runtime.InteropServices;
using CalcDb.Foundation;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 190 Track 1 parity tests replaying retained ACE 16 records in <c>evidence/r-q102-ready-gate</c>:
/// <list type="bullet">
/// <item><c>action-joined-readonly-and-external-in-accdb-mdb</c> (<c>8d25b5407e.a1</c>): joined UPDATE/DELETE across
/// ACCDB and Jet 4 MDB, including unindexed non-unique <c>B_NoPk</c> UPDATE, grouped <c>Q_BGrp</c> UPDATE (3073) and
/// DELETE (3086 vs <c>DELETE DISTINCTROW</c>), non-unique DELETE (3167 vs <c>DELETE DISTINCTROW</c>), missing target (3128),
/// standalone <c>Nz</c> (3085), and 0-finding <see cref="NativeImageComparison"/>.</item>
/// <item><c>ddl-txn-overlay-inuse-and-draft-props-accdb-mdb</c> (<c>6ca1ce97e1.a1</c>): depth-1/depth-2 transactional DDL
/// overlays (ACCDB and Jet 4 MDB), DAO <c>Fields.Append</c>/<c>Fields.Delete</c> inside <c>BeginTrans</c>, and ACCDB
/// <c>DraftT.N2</c> (<c>Long Required=True</c>) with 0-finding <see cref="NativeImageComparison"/>.</item>
/// <item><c>querydef-mvf-join-delimited-and-params-accdb</c> (<c>3ecc609562.a1</c>): MVF <c>.Value</c> joins with
/// aliases/WHERE/GROUP BY/ORDER BY DESC/IS NULL, delimited identifiers (<c>[a.b]</c> 3125/3126, <c>[My Table]</c>,
/// <c>[Col 1]</c>, <c>[a-b]</c>, <c>`Back Col`</c>, <c>[Select]</c>), distinct positional <c>?</c> markers, and
/// <c>Long</c> vs undeclared parameter ordered comparisons, with 0-finding <see cref="NativeImageComparison"/>.</item>
/// </list>
/// </summary>
public sealed class Wave190R102JoinedTxnDdlQueryDefTests(ITestOutputHelper output)
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;

    private const string R102JoinedRelPath =
        "evidence/r-q102-ready-gate/action-joined-readonly-and-external-in-accdb-mdb/r-q102-ready-gate.action-joined-readonly-and-external-in-accdb-mdb.8d25b5407e.a1.json";

    private const string R102TxnDdlRelPath =
        "evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb/r-q102-ready-gate.ddl-txn-overlay-inuse-and-draft-props-accdb-mdb.6ca1ce97e1.a1.json";

    private const string R102QdRelPath =
        "evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb/r-q102-ready-gate.querydef-mvf-join-delimited-and-params-accdb.3ecc609562.a1.json";

    private static byte[] ReadHandle(string relPath, string handleName)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(SqlFixture.Root(), relPath));
        HandleEvent ev = record.Capture!.Events.OfType<HandleEvent>()
            .First(e => e.Op == "read" && e.Handle == handleName && e.Bytes is { Length: > 0 });
        byte[] bytes = Convert.FromHexString(ev.Bytes!);
        Assert.Equal(ev.BytesSha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private static string[] ReadRows(WritableSqlFixture db, string sql, NativeVariant?[]? parameters = null)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(plan);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, parameters, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cur);

        List<string> rows = [];
        cur!.MoveFirst();
        while (!cur.Eof)
        {
            Assert.Null(cur.FetchFailure);
            string[] cells = new string[cur.Columns.Count];
            for (int i = 0; i < cur.Columns.Count; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                cells[i] = FormatCaptured(SqlFixture.Capture(v));
            }
            rows.Add(string.Join("|", cells));
            cur.MoveNext();
        }
        Assert.Null(cur.FetchFailure);
        return [.. rows];
    }

    private static string FormatCaptured(CapturedValue v) => v.VtName switch
    {
        "VT_NULL" => "NULL",
        "VT_BSTR" => v.Text!,
        "VT_I2" or "VT_I4" or "VT_I8" or "VT_UI1" or "VT_BOOL" => v.Integer!,
        _ => v.Display!,
    };

    private static void AssertAceActionFailure(WritableSqlFixture db, string sql, int expectedNumber)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: DbFailOnError);
        Assert.False(res.Succeeded, $"Expected ACE {expectedNumber} for: {sql}");
        Assert.NotNull(res.Failure);
        Assert.Equal(expectedNumber, res.Failure!.Number);
    }

    [Theory]
    [InlineData("ham0", "ham1", true)]
    [InlineData("hmm0", "hmm1", false)]
    public void R102_joined_dml_accdb_and_mdb_matches_ace_calls_and_kept_pages(
        string beforeHandle,
        string afterHandle,
        bool checkNz)
    {
        byte[] before = ReadHandle(R102JoinedRelPath, beforeHandle);
        byte[] expectedAfter = ReadHandle(R102JoinedRelPath, afterHandle);

        using var db = new WritableSqlFixture((byte[])before.Clone());

        // Calls 57/321: UPDATE A INNER JOIN B ON A.ID = B.ID SET A.V = B.W, A.Label = B.Tag -> RecordsAffected=2
        ActionOutcome u1 = ActionExecutor.Execute(
            "UPDATE A INNER JOIN B ON A.ID = B.ID SET A.V = B.W, A.Label = B.Tag", db, DbFailOnError);
        Assert.True(u1.Succeeded, u1.Failure?.ToString());
        Assert.Equal(2, u1.RecordsAffected);
        Assert.Equal(
            ["1|10|111|b1", "2|20|222|b2", "3|30|300|a3", "4|40|400|a4"],
            ReadRows(db, "SELECT ID, K, V, Label FROM A ORDER BY ID"));

        // Calls 63/327: UPDATE A LEFT JOIN B ON A.ID = B.ID SET A.V = IIf(IsNull(B.W), -1, B.W + 1) -> RecordsAffected=4
        ActionOutcome u2 = ActionExecutor.Execute(
            "UPDATE A LEFT JOIN B ON A.ID = B.ID SET A.V = IIf(IsNull(B.W), -1, B.W + 1)", db, DbFailOnError);
        Assert.True(u2.Succeeded, u2.Failure?.ToString());
        Assert.Equal(4, u2.RecordsAffected);
        Assert.Equal(
            ["1|10|112|b1", "2|20|223|b2", "3|30|-1|a3", "4|40|-1|a4"],
            ReadRows(db, "SELECT ID, K, V, Label FROM A ORDER BY ID"));

        // Call 69 (ACCDB): standalone Nz -> 3085
        if (checkNz)
        {
            AssertAceActionFailure(db, "UPDATE A LEFT JOIN B ON A.ID = B.ID SET A.Label = Nz(B.Tag, 'none')", 3085);
        }

        // Calls 78/333: UPDATE A INNER JOIN B_NoPk ON A.K = B_NoPk.K SET A.V = B_NoPk.W -> RecordsAffected=3, K=20 keeps 601
        ActionOutcome u3 = ActionExecutor.Execute(
            "UPDATE A INNER JOIN B_NoPk ON A.K = B_NoPk.K SET A.V = B_NoPk.W", db, DbFailOnError);
        Assert.True(u3.Succeeded, u3.Failure?.ToString());
        Assert.Equal(3, u3.RecordsAffected);
        Assert.Equal(
            ["1|10|500", "2|20|601", "3|30|-1", "4|40|-1"],
            ReadRows(db, "SELECT ID, K, V FROM A ORDER BY ID"));

        // Calls 84/339: UPDATE A INNER JOIN Q_BGrp -> 3073
        AssertAceActionFailure(db, "UPDATE A INNER JOIN Q_BGrp ON A.ID = Q_BGrp.ID SET A.V = Q_BGrp.SumW", 3073);

        // Calls 93/348: DELETE A_Del1.* FROM A_Del1 INNER JOIN B -> RecordsAffected=2
        ActionOutcome d1 = ActionExecutor.Execute(
            "DELETE A_Del1.* FROM A_Del1 INNER JOIN B ON A_Del1.ID = B.ID", db, DbFailOnError);
        Assert.True(d1.Succeeded, d1.Failure?.ToString());
        Assert.Equal(2, d1.RecordsAffected);
        Assert.Equal(["3|30|3"], ReadRows(db, "SELECT ID, K, V FROM A_Del1 ORDER BY ID"));

        // Calls 99/350: DELETE A_Del2.* FROM A_Del2 INNER JOIN B_NoPk -> 3167 (rolled back cleanly)
        AssertAceActionFailure(db, "DELETE A_Del2.* FROM A_Del2 INNER JOIN B_NoPk ON A_Del2.K = B_NoPk.K", 3167);

        // Calls 108/359: DELETE DISTINCTROW A_Del2.* FROM A_Del2 INNER JOIN B_NoPk -> RecordsAffected=2
        ActionOutcome d2 = ActionExecutor.Execute(
            "DELETE DISTINCTROW A_Del2.* FROM A_Del2 INNER JOIN B_NoPk ON A_Del2.K = B_NoPk.K", db, DbFailOnError);
        Assert.True(d2.Succeeded, d2.Failure?.ToString());
        Assert.Equal(2, d2.RecordsAffected);
        Assert.Equal(["3|30|3"], ReadRows(db, "SELECT ID, K, V FROM A_Del2 ORDER BY ID"));

        // Calls 114/361: DELETE DISTINCTROW A_Del3.* FROM A_Del3 INNER JOIN B -> RecordsAffected=2
        ActionOutcome d3 = ActionExecutor.Execute(
            "DELETE DISTINCTROW A_Del3.* FROM A_Del3 INNER JOIN B ON A_Del3.ID = B.ID", db, DbFailOnError);
        Assert.True(d3.Succeeded, d3.Failure?.ToString());
        Assert.Equal(2, d3.RecordsAffected);
        Assert.Equal(["3|30|3"], ReadRows(db, "SELECT ID, K, V FROM A_Del3 ORDER BY ID"));

        // Calls 120/363: DELETE FROM A_Del4 INNER JOIN B -> 3128
        AssertAceActionFailure(db, "DELETE FROM A_Del4 INNER JOIN B ON A_Del4.ID = B.ID", 3128);

        // Calls 129/364: DELETE A_Del4.* FROM A_Del4 INNER JOIN Q_BGrp -> 3086
        AssertAceActionFailure(db, "DELETE A_Del4.* FROM A_Del4 INNER JOIN Q_BGrp ON A_Del4.ID = Q_BGrp.ID", 3086);

        // Calls 138/365: DELETE DISTINCTROW A_Del4.* FROM A_Del4 INNER JOIN Q_BGrp -> RecordsAffected=2
        ActionOutcome d4 = ActionExecutor.Execute(
            "DELETE DISTINCTROW A_Del4.* FROM A_Del4 INNER JOIN Q_BGrp ON A_Del4.ID = Q_BGrp.ID", db, DbFailOnError);
        Assert.True(d4.Succeeded, d4.Failure?.ToString());
        Assert.Equal(2, d4.RecordsAffected);
        Assert.Equal(["3|30|3"], ReadRows(db, "SELECT ID, K, V FROM A_Del4 ORDER BY ID"));

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }

        NativeImageVerdict verdict = NativeImageComparison.Compare(expectedAfter, db.Image.Snapshot(), D);
        Assert.Empty(verdict.Findings);
    }

    [Fact]
    public void R102_draft_props_accdb_draftT_n2_long_required_matches_ace_image()
    {
        byte[] before = ReadHandle(R102TxnDdlRelPath, "ha2");
        byte[] expectedAfter = ReadHandle(R102TxnDdlRelPath, "ha3");

        using var db = new WritableSqlFixture((byte[])before.Clone());
        var req = new CreateTableRequest(
            "DraftT",
            [
                new NewField("S1", NewFieldType.Text, Size: 60, Required: true, AllowZeroLength: true, DefaultValue: "'def'", ValidationRule: "<>'bad'", ValidationText: "not bad", OrdinalPosition: 1),
                new NewField("ID", NewFieldType.Counter, OrdinalPosition: 0),
                new NewField("N2", NewFieldType.Long, Required: true, DefaultValue: "42", ValidationRule: ">0", ValidationText: "pos", OrdinalPosition: 2),
            ],
            SchemaRoute.Dao);
        SchemaOutcome create = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, req, db.NowDateBits(), db.NowDateBits());
        Assert.True(create.Succeeded, create.Refused?.NotWritten ?? create.Accepted.Detail);
        db.OnSchemaPublished(create.ExtentPages);

        // Call 204: af1.DefaultValue("'ghi'") on attached DraftT.S1
        SchemaOutcome putDef = db.OpenSchemaWriter(out _)!.SetFieldMetadata(
            db.Workspace,
            "DraftT",
            "S1",
            FieldMetadataProperty.DefaultValue,
            defaultValue: "'ghi'",
            dateUpdateBits: db.NowDateBits());
        Assert.True(putDef.Succeeded, putDef.Refused?.NotWritten ?? putDef.Accepted.Detail);
        db.OnSchemaPublished(putDef.ExtentPages);

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }

        NativeImageVerdict verdict = NativeImageComparison.Compare(expectedAfter, db.Image.Snapshot(), D);
        if (verdict.Findings.Count > 0)
        {
            foreach (var f in verdict.Findings)
            {
                output.WriteLine($"FINDING: {f}");
            }
        }
        Assert.Empty(verdict.Findings);
    }

    [Fact]
    public void R102_txn_ddl_overlay_accdb_matches_ace_calls_and_kept_pages()
    {
        byte[] before = ReadHandle(R102TxnDdlRelPath, "ha0");
        byte[] expectedAfterTxn = ReadHandle(R102TxnDdlRelPath, "ha1");

        using var db = new WritableSqlFixture((byte[])before.Clone());

        // Calls 15-25: depth-1 CommitTrans (CREATE TABLE Tx1 + INSERT + CREATE INDEX on Text + ALTER ADD Long + UPDATE)
        Assert.Null(db.Workspace.BeginTrans());
        Assert.True(ActionExecutor.Execute("CREATE TABLE Tx1 (ID LONG CONSTRAINT PK_Tx1 PRIMARY KEY, S TEXT(20))", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Tx1 (ID, S) VALUES (1, 'one')", db, DbFailOnError).Succeeded);
        ActionOutcome ix1 = ActionExecutor.Execute("CREATE INDEX IX_Tx1_S ON Tx1 (S)", db, DbFailOnError);
        Assert.True(ix1.Succeeded, ix1.Failure?.ToString());
        ActionOutcome alt1 = ActionExecutor.Execute("ALTER TABLE Tx1 ADD COLUMN Extra LONG", db, DbFailOnError);
        Assert.True(alt1.Succeeded, alt1.Failure?.ToString());
        Assert.True(ActionExecutor.Execute("UPDATE Tx1 SET Extra = 42 WHERE ID = 1", db, DbFailOnError).Succeeded);
        Assert.Equal(["1|one|42"], ReadRows(db, "SELECT ID, S, Extra FROM Tx1"));
        ResolutionOutcome c1 = db.Workspace.CommitTrans();
        Assert.True(c1.Succeeded, $"{c1.Open}: {c1.Detail}");

        // Calls 26-37: depth-1 Rollback (CREATE TABLE TxRb + INSERT + CREATE INDEX on Text + ALTER BaseT + DROP TABLE Tx1)
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome ctRb = ActionExecutor.Execute("CREATE TABLE TxRb (ID LONG CONSTRAINT PK_TxRb PRIMARY KEY, S TEXT(20))", db, DbFailOnError);
        Assert.True(ctRb.Succeeded, ctRb.Failure?.ToString());
        ActionOutcome insRb = ActionExecutor.Execute("INSERT INTO TxRb (ID, S) VALUES (1, 'gone')", db, DbFailOnError);
        Assert.True(insRb.Succeeded, insRb.Failure?.ToString());
        ActionOutcome ixRb = ActionExecutor.Execute("CREATE INDEX IX_TxRb ON TxRb (S)", db, DbFailOnError);
        Assert.True(ixRb.Succeeded, ixRb.Failure?.ToString());
        ActionOutcome altRb = ActionExecutor.Execute("ALTER TABLE BaseT ADD COLUMN RbCol LONG", db, DbFailOnError);
        Assert.True(altRb.Succeeded, altRb.Failure?.ToString());
        ActionOutcome drop1 = ActionExecutor.Execute("DROP TABLE Tx1", db, DbFailOnError);
        Assert.True(drop1.Succeeded, drop1.Failure?.ToString());
        Assert.Null(BoundSelect.Prepare("SELECT COUNT(*) FROM Tx1", db, out SqlFailure? tx1Gone));
        Assert.Equal(3078, tx1Gone?.Number);
        ResolutionOutcome rb1 = db.Workspace.Rollback();
        Assert.True(rb1.Succeeded, $"{rb1.Open}: {rb1.Detail}");
        db.OnSchemaPublished(db.PageCount);
        Assert.Null(BoundSelect.Prepare("SELECT COUNT(*) FROM TxRb", db, out SqlFailure? txRbGone));
        Assert.Equal(3078, txRbGone?.Number);
        Assert.Equal(["1|one|42"], ReadRows(db, "SELECT ID, S, Extra FROM Tx1"));

        // Calls 39-55: depth-2 inner CommitTrans + outer Rollback
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome ctOuter = ActionExecutor.Execute("CREATE TABLE TxOuter (ID LONG CONSTRAINT PK_TxO PRIMARY KEY, V LONG)", db, DbFailOnError);
        Assert.True(ctOuter.Succeeded, ctOuter.Failure?.ToString());
        ActionOutcome insOuter = ActionExecutor.Execute("INSERT INTO TxOuter (ID, V) VALUES (1, 100)", db, DbFailOnError);
        Assert.True(insOuter.Succeeded, insOuter.Failure?.ToString());
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome ctInner = ActionExecutor.Execute("CREATE TABLE TxInner (ID LONG CONSTRAINT PK_TxI PRIMARY KEY, S TEXT(10))", db, DbFailOnError);
        Assert.True(ctInner.Succeeded, ctInner.Failure?.ToString());
        ActionOutcome insInner = ActionExecutor.Execute("INSERT INTO TxInner (ID, S) VALUES (1, 'in')", db, DbFailOnError);
        Assert.True(insInner.Succeeded, insInner.Failure?.ToString());
        ActionOutcome ixInner = ActionExecutor.Execute("CREATE INDEX IX_TxInner ON TxInner (S)", db, DbFailOnError);
        Assert.True(ixInner.Succeeded, ixInner.Failure?.ToString());
        ActionOutcome altInner = ActionExecutor.Execute("ALTER TABLE TxOuter ADD COLUMN AddedInInner LONG", db, DbFailOnError);
        Assert.True(altInner.Succeeded, altInner.Failure?.ToString());
        Assert.True(ActionExecutor.Execute("UPDATE TxOuter SET AddedInInner = 7 WHERE ID = 1", db, DbFailOnError).Succeeded);
        ResolutionOutcome c2 = db.Workspace.CommitTrans();
        Assert.True(c2.Succeeded, $"{c2.Open}: {c2.Detail}");
        db.OnSchemaPublished(db.PageCount);
        Assert.Equal(["1|100|7"], ReadRows(db, "SELECT ID, V, AddedInInner FROM TxOuter"));
        ResolutionOutcome rb2 = db.Workspace.Rollback();
        Assert.True(rb2.Succeeded, $"{rb2.Open}: {rb2.Detail}");
        db.OnSchemaPublished(db.PageCount);
        Assert.Null(BoundSelect.Prepare("SELECT COUNT(*) FROM TxOuter", db, out SqlFailure? txOGone));
        Assert.Equal(3078, txOGone?.Number);
        Assert.Null(BoundSelect.Prepare("SELECT COUNT(*) FROM TxInner", db, out SqlFailure? txIGone));
        Assert.Equal(3078, txIGone?.Number);

        // Calls 56-73: depth-2 inner Rollback + outer CommitTrans
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome ctKeep = ActionExecutor.Execute("CREATE TABLE TxKeep (ID LONG CONSTRAINT PK_TxK PRIMARY KEY, V LONG)", db, DbFailOnError);
        Assert.True(ctKeep.Succeeded, ctKeep.Failure?.ToString());
        ActionOutcome insKeep = ActionExecutor.Execute("INSERT INTO TxKeep (ID, V) VALUES (1, 11)", db, DbFailOnError);
        Assert.True(insKeep.Succeeded, insKeep.Failure?.ToString());
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome ctDisc = ActionExecutor.Execute("CREATE TABLE TxDiscard (ID LONG CONSTRAINT PK_TxD PRIMARY KEY)", db, DbFailOnError);
        Assert.True(ctDisc.Succeeded, ctDisc.Failure?.ToString());
        ActionOutcome altDisc = ActionExecutor.Execute("ALTER TABLE TxKeep ADD COLUMN DiscardedCol LONG", db, DbFailOnError);
        Assert.True(altDisc.Succeeded, altDisc.Failure?.ToString());
        ActionOutcome dropBase = ActionExecutor.Execute("DROP TABLE BaseT", db, DbFailOnError);
        Assert.True(dropBase.Succeeded, dropBase.Failure?.ToString());
        ResolutionOutcome rbInner = db.Workspace.Rollback();
        Assert.True(rbInner.Succeeded, $"{rbInner.Open}: {rbInner.Detail}");
        db.OnSchemaPublished(db.PageCount);
        Assert.Equal(["1|10"], ReadRows(db, "SELECT ID, V FROM BaseT"));
        ResolutionOutcome cOuter = db.Workspace.CommitTrans();
        Assert.True(cOuter.Succeeded, $"{cOuter.Open}: {cOuter.Detail}");
        db.OnSchemaPublished(db.PageCount);
        Assert.Equal(["1|11"], ReadRows(db, "SELECT ID, V FROM TxKeep"));
        Assert.Null(BoundSelect.Prepare("SELECT COUNT(*) FROM TxDiscard", db, out SqlFailure? txDGone));
        Assert.Equal(3078, txDGone?.Number);

        // Calls 78-102: depth-1 DAO TableDef.Fields.Append / Fields.Delete rollback & commit
        Assert.Null(db.Workspace.BeginTrans());
        SchemaOutcome daoAddRb = db.OpenSchemaWriter(out _)!.AddField(
            db.Workspace, new AddFieldRequest("TxKeep", new NewField("DaoColRb", NewFieldType.Long), SchemaRoute.Dao), db.NowDateBits());
        Assert.True(daoAddRb.Succeeded, daoAddRb.Refused?.NotWritten ?? daoAddRb.Accepted.Detail);
        Assert.True(db.Workspace.Rollback().Succeeded);
        db.OnSchemaPublished(db.PageCount);

        Assert.Null(db.Workspace.BeginTrans());
        SchemaOutcome daoAddOk = db.OpenSchemaWriter(out _)!.AddField(
            db.Workspace, new AddFieldRequest("TxKeep", new NewField("DaoColOk", NewFieldType.Long), SchemaRoute.Dao), db.NowDateBits());
        Assert.True(daoAddOk.Succeeded, daoAddOk.Refused?.NotWritten ?? daoAddOk.Accepted.Detail);
        Assert.True(db.Workspace.CommitTrans().Succeeded);
        db.OnSchemaPublished(db.PageCount);

        Assert.Null(db.Workspace.BeginTrans());
        SchemaOutcome daoDelRb = db.OpenSchemaWriter(out _)!.AlterDropColumn(
            db.Workspace, new AlterDropColumnRequest("TxKeep", "DaoColOk", SchemaRoute.Dao), db.NowDateBits());
        Assert.True(daoDelRb.Succeeded, daoDelRb.Refused?.NotWritten ?? daoDelRb.Accepted.Detail);
        Assert.True(db.Workspace.Rollback().Succeeded);
        db.OnSchemaPublished(db.PageCount);

        Assert.Null(db.Workspace.BeginTrans());
        SchemaOutcome daoDelOk = db.OpenSchemaWriter(out _)!.AlterDropColumn(
            db.Workspace, new AlterDropColumnRequest("TxKeep", "DaoColOk", SchemaRoute.Dao), db.NowDateBits());
        Assert.True(daoDelOk.Succeeded, daoDelOk.Refused?.NotWritten ?? daoDelOk.Accepted.Detail);
        Assert.True(db.Workspace.CommitTrans().Succeeded);
        db.OnSchemaPublished(db.PageCount);

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }

        NativeImageVerdict verdict = NativeImageComparison.Compare(expectedAfterTxn, db.Image.Snapshot(), D);
        if (verdict.Findings.Count > 0)
        {
            foreach (var f in verdict.Findings)
            {
                output.WriteLine($"FINDING: {f}");
            }
        }
        Assert.Empty(verdict.Findings);
    }

    [Fact]
    public void R102_txn_ddl_overlay_mdb_matches_ace_calls_and_kept_pages()
    {
        byte[] before = ReadHandle(R102TxnDdlRelPath, "hm0");
        byte[] expectedAfterAll = ReadHandle(R102TxnDdlRelPath, "hm1");

        using var db = new WritableSqlFixture((byte[])before.Clone());

        // Calls 269-274: MDB depth-1 CommitTrans
        Assert.Null(db.Workspace.BeginTrans());
        Assert.True(ActionExecutor.Execute("CREATE TABLE Tx1 (ID LONG CONSTRAINT PK_Tx1 PRIMARY KEY, S TEXT(20))", db, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Tx1 (ID, S) VALUES (1, 'one')", db, DbFailOnError).Succeeded);
        ActionOutcome ix1 = ActionExecutor.Execute("CREATE INDEX IX_Tx1_S ON Tx1 (S)", db, DbFailOnError);
        Assert.True(ix1.Succeeded, ix1.Failure?.ToString());
        ActionOutcome alt1 = ActionExecutor.Execute("ALTER TABLE Tx1 ADD COLUMN Extra LONG", db, DbFailOnError);
        Assert.True(alt1.Succeeded, alt1.Failure?.ToString());
        ResolutionOutcome c1 = db.Workspace.CommitTrans();
        Assert.True(c1.Succeeded, $"{c1.Open}: {c1.Detail}");

        // Calls 275-281: MDB depth-2 inner CommitTrans + outer Rollback
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome mCtOuter = ActionExecutor.Execute("CREATE TABLE TxOuter (ID LONG CONSTRAINT PK_TxO PRIMARY KEY, V LONG)", db, DbFailOnError);
        Assert.True(mCtOuter.Succeeded, mCtOuter.Failure?.ToString());
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome mCtInner = ActionExecutor.Execute("CREATE TABLE TxInner (ID LONG CONSTRAINT PK_TxI PRIMARY KEY, S TEXT(10))", db, DbFailOnError);
        Assert.True(mCtInner.Succeeded, mCtInner.Failure?.ToString());
        Assert.True(db.Workspace.CommitTrans().Succeeded);
        db.OnSchemaPublished(db.PageCount);
        ResolutionOutcome rb2 = db.Workspace.Rollback();
        Assert.True(rb2.Succeeded, $"{rb2.Open}: {rb2.Detail}");
        db.OnSchemaPublished(db.PageCount);
        Assert.Null(BoundSelect.Prepare("SELECT COUNT(*) FROM TxOuter", db, out SqlFailure? txOGone));
        Assert.Equal(3078, txOGone?.Number);

        // Calls 282-292: MDB depth-2 inner Rollback + outer CommitTrans
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome mCtKeep = ActionExecutor.Execute("CREATE TABLE TxKeep (ID LONG CONSTRAINT PK_TxK PRIMARY KEY, V LONG)", db, DbFailOnError);
        Assert.True(mCtKeep.Succeeded, mCtKeep.Failure?.ToString());
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome mCtDisc = ActionExecutor.Execute("CREATE TABLE TxDiscard (ID LONG CONSTRAINT PK_TxD PRIMARY KEY)", db, DbFailOnError);
        Assert.True(mCtDisc.Succeeded, mCtDisc.Failure?.ToString());
        Assert.True(db.Workspace.Rollback().Succeeded);
        db.OnSchemaPublished(db.PageCount);
        ResolutionOutcome cOuter = db.Workspace.CommitTrans();
        Assert.True(cOuter.Succeeded, $"{cOuter.Open}: {cOuter.Detail}");
        db.OnSchemaPublished(db.PageCount);
        Assert.Equal(["0"], ReadRows(db, "SELECT COUNT(*) FROM TxKeep"));
        Assert.Null(BoundSelect.Prepare("SELECT COUNT(*) FROM TxDiscard", db, out SqlFailure? txDGone));
        Assert.Equal(3078, txDGone?.Number);

        // Calls 297-303: MDB depth-1 DAO Fields.Append + Rollback
        Assert.Null(db.Workspace.BeginTrans());
        SchemaOutcome daoAddRb = db.OpenSchemaWriter(out _)!.AddField(
            db.Workspace, new AddFieldRequest("TxKeep", new NewField("DaoColRb", NewFieldType.Long), SchemaRoute.Dao), db.NowDateBits());
        Assert.True(daoAddRb.Succeeded, daoAddRb.Refused?.NotWritten ?? daoAddRb.Accepted.Detail);
        Assert.True(db.Workspace.Rollback().Succeeded);
        db.OnSchemaPublished(db.PageCount);

        // Calls 307-309: MDB TUse setup
        ActionOutcome mTuse = ActionExecutor.Execute("CREATE TABLE TUse (ID LONG CONSTRAINT PK_TUse PRIMARY KEY, A LONG, B TEXT(20))", db, DbFailOnError);
        Assert.True(mTuse.Succeeded, mTuse.Failure?.ToString());
        ActionOutcome mTuseIx = ActionExecutor.Execute("CREATE INDEX IX_TUse_A ON TUse (A)", db, DbFailOnError);
        Assert.True(mTuseIx.Succeeded, mTuseIx.Failure?.ToString());
        ActionOutcome mTuseIns = ActionExecutor.Execute("INSERT INTO TUse (ID, A, B) VALUES (1, 10, 'x')", db, DbFailOnError);
        Assert.True(mTuseIns.Succeeded, mTuseIns.Failure?.ToString());

        // Calls 326-345: MDB DraftT
        var draftReq = new CreateTableRequest(
            "DraftT",
            [
                new NewField("S1", NewFieldType.Text, Size: 45, Required: true, AllowZeroLength: true, DefaultValue: "'abc'", ValidationRule: "<>'bad'", ValidationText: "not bad", OrdinalPosition: 1),
                new NewField("ID", NewFieldType.Counter, OrdinalPosition: 0),
            ],
            SchemaRoute.Dao);
        SchemaOutcome draftRes = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, draftReq, db.NowDateBits(), db.NowDateBits());
        Assert.True(draftRes.Succeeded, draftRes.Refused?.NotWritten ?? draftRes.Accepted.Detail);
        db.OnSchemaPublished(draftRes.ExtentPages);

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }

        NativeImageVerdict verdict = NativeImageComparison.Compare(expectedAfterAll, db.Image.Snapshot(), D);
        if (verdict.Findings.Count > 0)
        {
            foreach (var f in verdict.Findings)
            {
                output.WriteLine($"FINDING: {f}");
            }
        }
        Assert.Empty(verdict.Findings);
    }

    private static string CreateQdAndRender(WritableSqlFixture fixture, string name, string sql)
    {
        QueryDefinitionCompilation comp = QueryDefinitionCompiler.Compile(sql);
        Assert.True(comp.Succeeded, $"{name}: {comp.Failure}");
        SchemaOutcome res = fixture.OpenSchemaWriter(out _)!.CreateQueryDef(
            fixture.Workspace,
            new CreateQueryDefRequest(name, comp.Family, comp.Rows!),
            fixture.NowDateBits(),
            fixture.NowDateBits(),
            out _);
        Assert.True(res.Succeeded, $"{name}: {res.Refused?.NotWritten ?? res.Accepted.Detail}");
        fixture.OnSchemaPublished(res.ExtentPages);
        CatalogSnapshot cat = CatalogBootstrap.Open(fixture.Cache, D, fixture.PageCount, out _, readProperties: true)!;
        QueryCatalog qc = QueryCatalog.Read(fixture.Cache, D, cat, fixture.PageCount, out _)!;
        SavedQuery? saved = qc.Queries.FirstOrDefault(q => string.Equals(q.Entry.Name, name, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(saved);
        RenderedSql rendered = QuerySql.Render(saved.WithPendingFamily(comp.Family));
        Assert.Null(rendered.NotModelled);
        Assert.NotNull(rendered.Text);
        return rendered.Text!;
    }

    private static NativeVariant MakeTextVariant(string text, List<nint> bstrs)
    {
        nint p = Bstrs.FromBytes(MemoryMarshal.AsBytes(text.AsSpan()));
        bstrs.Add(p);
        return new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = p };
    }

    private static NativeVariant MakeInt32Variant(int value) =>
        new() { Vt = (ushort)VarType.I4, Int64 = value };

    [Fact]
    public void R102_txn_ddl_overlay_accdb_inuse_snapshot_ha1_to_ha2_matches_ace_image()
    {
        byte[] startImg = ReadHandle(R102TxnDdlRelPath, "ha1");
        byte[] expectedAfterInUse = ReadHandle(R102TxnDdlRelPath, "ha2");
        using var db = new WritableSqlFixture((byte[])startImg.Clone());

        ActionOutcome ct = ActionExecutor.Execute("CREATE TABLE TUse (ID LONG CONSTRAINT PK_TUse PRIMARY KEY, A LONG, B TEXT(20))", db, DbFailOnError);
        Assert.True(ct.Succeeded, ct.Failure?.ToString());
        ActionOutcome ci = ActionExecutor.Execute("CREATE INDEX IX_TUse_A ON TUse (A)", db, DbFailOnError);
        Assert.True(ci.Succeeded, ci.Failure?.ToString());
        ActionOutcome ins = ActionExecutor.Execute("INSERT INTO TUse (ID, A, B) VALUES (1, 10, 'x')", db, DbFailOnError);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());
        ActionOutcome ins2 = ActionExecutor.Execute("INSERT INTO TUse (ID, A, B) VALUES (2, 20, 'y')", db, DbFailOnError);
        Assert.True(ins2.Succeeded, ins2.Failure?.ToString());
        // Call 149: DROP COLUMN A (indexed) fails DAO 3280; Call 150: DROP TABLE NoSuchTable fails DAO 3376.
        AssertAceActionFailure(db, "ALTER TABLE TUse DROP COLUMN A", 3280);
        AssertAceActionFailure(db, "DROP TABLE NoSuchTable", 3376);

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }

        NativeImageVerdict verdict = NativeImageComparison.Compare(expectedAfterInUse, db.Image.Snapshot(), D);
        foreach (var f in verdict.Findings)
        {
            output.WriteLine($"FINDING: {f}");
        }
        Assert.Empty(verdict.Findings);
    }

    [Fact]
    public void R102_querydef_mvf_delimited_and_params_accdb_matches_ace_calls_and_all_kept_pages()
    {
        byte[] startImg = ReadHandle(R102QdRelPath, "h0");
        byte[] expectedAfterMvf = ReadHandle(R102QdRelPath, "h1");
        byte[] expectedAfterDelim = ReadHandle(R102QdRelPath, "h2");
        byte[] expectedAfterParam = ReadHandle(R102QdRelPath, "h3");

        // Verify call 69: CREATE TABLE [BadDot] ([a.b] TEXT(20)) fails DAO 3125.
        using (var badDb = new WritableSqlFixture((byte[])startImg.Clone()))
        {
            AssertAceActionFailure(badDb, "CREATE TABLE [BadDot] ([a.b] TEXT(20))", 3125);
        }

        // Phase 1 (h0 -> h1): MVF .Value QueryDefs + SQL readback + execution + 0-finding parity.
        using (var db = new WritableSqlFixture((byte[])startImg.Clone()))
        {
            string sqlMvfInner = CreateQdAndRender(
                db,
                "Q_MvfInner",
                "SELECT T1.ID, T1.Name, T1.Tags.Value AS TagVal, T2.Score FROM T1 INNER JOIN T2 ON T1.Tags.Value = T2.Tag ORDER BY T1.ID, T1.Tags.Value");
            Assert.Equal(
                "SELECT T1.ID, T1.Name, T1.Tags.Value AS TagVal, T2.Score\r\nFROM T1 INNER JOIN T2 ON T1.Tags.Value = T2.Tag\r\nORDER BY T1.ID, T1.Tags.Value;\r\n",
                sqlMvfInner);
            Assert.Equal(
                ["1|Alpha|blue|20", "1|Alpha|red|10", "2|Beta|blue|20"],
                ReadRows(db, sqlMvfInner));

            string sqlMvfLeft = CreateQdAndRender(
                db,
                "Q_MvfLeft",
                "SELECT T1.ID, T1.Name, T1.Tags.Value AS TagVal, T2.Score FROM T1 LEFT JOIN T2 ON T1.Tags.Value = T2.Tag ORDER BY T1.ID, T1.Tags.Value");
            Assert.Equal(
                "SELECT T1.ID, T1.Name, T1.Tags.Value AS TagVal, T2.Score\r\nFROM T1 LEFT JOIN T2 ON T1.Tags.Value = T2.Tag\r\nORDER BY T1.ID, T1.Tags.Value;\r\n",
                sqlMvfLeft);
            Assert.Equal(
                ["1|Alpha|blue|20", "1|Alpha|red|10", "2|Beta|blue|20", "2|Beta|green|NULL", "3|Gamma|NULL|NULL"],
                ReadRows(db, sqlMvfLeft));

            string sqlMvfGrp = CreateQdAndRender(
                db,
                "Q_MvfWhereGrpOrd",
                "SELECT T1.Tags.Value AS TagVal, COUNT(*) AS Cnt, SUM(T2.Score) AS SumScore FROM T1 INNER JOIN T2 ON T1.Tags.Value = T2.Tag WHERE T1.Tags.Value <> 'yellow' GROUP BY T1.Tags.Value ORDER BY T1.Tags.Value DESC");
            Assert.Equal(
                "SELECT T1.Tags.Value AS TagVal, COUNT(*) AS Cnt, SUM(T2.Score) AS SumScore\r\nFROM T1 INNER JOIN T2 ON T1.Tags.Value = T2.Tag\r\nWHERE T1.Tags.Value <> 'yellow'\r\nGROUP BY T1.Tags.Value\r\nORDER BY T1.Tags.Value DESC;\r\n",
                sqlMvfGrp);
            Assert.Equal(
                ["red|1|10", "blue|2|40"],
                ReadRows(db, sqlMvfGrp));

            string sqlMvfNull = CreateQdAndRender(
                db,
                "Q_MvfNull",
                "SELECT T1.ID, T1.Tags.Value AS TagVal FROM T1 WHERE T1.Tags.Value IS NULL OR T1.Tags.Value = 'red' ORDER BY T1.ID");
            Assert.Equal(
                "SELECT T1.ID, T1.Tags.Value AS TagVal\r\nFROM T1\r\nWHERE T1.Tags.Value IS NULL OR T1.Tags.Value = 'red'\r\nORDER BY T1.ID;\r\n",
                sqlMvfNull);
            Assert.Equal(
                ["1|red", "3|NULL"],
                ReadRows(db, sqlMvfNull));

            if (db.Workspace.NeedsCloseCommit(db.Cache))
            {
                Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            }

            NativeImageVerdict v1 = NativeImageComparison.Compare(expectedAfterMvf, db.Image.Snapshot(), D);
            foreach (var f in v1.Findings)
            {
                output.WriteLine($"H1 FINDING: {f}");
            }
            Assert.Empty(v1.Findings);
        }

        // Phase 2 (h1 -> h2): Delimited identifiers (3126 bad dot + SELECT/INSERT/UPDATE/DELETE QueryDefs & execution + 0-finding parity).
        using (var db = new WritableSqlFixture((byte[])expectedAfterMvf.Clone()))
        {
            // Call 131: Q_DelimBadDot -> DAO 3126 "Invalid bracketing of name '[a.b]'."
            QueryDefinitionCompilation badDotQd = QueryDefinitionCompiler.Compile("INSERT INTO [My Table] ([ID], [a.b]) VALUES (9, 'bad')");
            Assert.False(badDotQd.Succeeded);
            Assert.Equal(3126, badDotQd.Failure?.Number);
            Assert.Equal("Invalid bracketing of name '[a.b]'.", badDotQd.Failure?.Message);

            // Calls 132-153: Q_DelimSel
            string sqlDelimSel = CreateQdAndRender(
                db,
                "Q_DelimSel",
                "SELECT [My Table].[ID], [My Table].[Col 1], [My Table].[a-b], [My Table].`Back Col`, [My Table].[Select] FROM [My Table] WHERE [Col 1] >= 10 ORDER BY [Select]");
            Assert.Equal(
                "SELECT [My Table].[ID], [My Table].[Col 1], [My Table].[a-b], [My Table].`Back Col`, [My Table].[Select]\r\nFROM [My Table]\r\nWHERE [Col 1] >= 10\r\nORDER BY [Select];\r\n",
                sqlDelimSel);
            using (BoundSelect? selPlan = BoundSelect.Prepare(sqlDelimSel, db, out SqlFailure? selFail))
            {
                Assert.Null(selFail);
                Assert.NotNull(selPlan);
                Assert.Equal(["ID", "Col 1", "a-b", "Back Col", "Select"], selPlan.Columns.Select(static c => c.Name).ToArray());
            }
            Assert.Equal(["1|10|d1|bc1|100", "2|20|d2|bc2|200"], ReadRows(db, sqlDelimSel));

            // Calls 157-160: Q_DelimIns
            string sqlDelimIns = CreateQdAndRender(
                db,
                "Q_DelimIns",
                "INSERT INTO [My Table] ([ID], [Col 1], [a-b], `Back Col`, [Select]) VALUES (3, 30, 'd3', 'bc3', 300)");
            Assert.Equal(
                "INSERT INTO [My Table] ( ID, [Col 1], [a-b], [Back Col], [Select] )\r\nVALUES (3, 30, 'd3', 'bc3', 300);\r\n",
                sqlDelimIns);
            ActionOutcome insRes = ActionExecutor.Execute(sqlDelimIns, db, DbFailOnError);
            Assert.True(insRes.Succeeded, insRes.Failure?.ToString());
            Assert.Equal(1, insRes.RecordsAffected);

            // Calls 162-165: Q_DelimUpd
            string sqlDelimUpd = CreateQdAndRender(
                db,
                "Q_DelimUpd",
                "UPDATE [My Table] SET [Col 1] = [Col 1] + 5, `Back Col` = 'bc3-u', [Select] = 305 WHERE [a-b] = 'd3'");
            Assert.Equal(
                "UPDATE [My Table] SET [Col 1] = [Col 1] + 5, [Back Col] = 'bc3-u', [Select] = 305\r\nWHERE [a-b] = 'd3';\r\n",
                sqlDelimUpd);
            ActionOutcome updRes = ActionExecutor.Execute(sqlDelimUpd, db, DbFailOnError);
            Assert.True(updRes.Succeeded, updRes.Failure?.ToString());
            Assert.Equal(1, updRes.RecordsAffected);

            // Calls 167-170: Q_DelimDel
            string sqlDelimDel = CreateQdAndRender(
                db,
                "Q_DelimDel",
                "DELETE FROM [My Table] WHERE [Col 1] = 35 AND [Select] = 305");
            Assert.Equal(
                "DELETE *\r\nFROM [My Table]\r\nWHERE [Col 1] = 35 AND [Select] = 305;\r\n",
                sqlDelimDel);
            ActionOutcome delRes = ActionExecutor.Execute(sqlDelimDel, db, DbFailOnError);
            Assert.True(delRes.Succeeded, delRes.Failure?.ToString());
            Assert.Equal(1, delRes.RecordsAffected);

            Assert.Equal(
                ["1|10|d1|bc1|100", "2|20|d2|bc2|200"],
                ReadRows(db, "SELECT [ID], [Col 1], [a-b], [Back Col], [Select] FROM [My Table] ORDER BY [ID]"));

            if (db.Workspace.NeedsCloseCommit(db.Cache))
            {
                Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            }

            NativeImageVerdict v2 = NativeImageComparison.Compare(expectedAfterDelim, db.Image.Snapshot(), D);
            foreach (var f in v2.Findings)
            {
                output.WriteLine($"H2 FINDING: {f}");
            }
            Assert.Empty(v2.Findings);
        }

        // Phase 3 (h2 -> h3): Parameter QueryDefs (?, named, mixed, PARAMETERS + ?, PARAMETERS + named) + execution + 0-finding parity.
        using (var db = new WritableSqlFixture((byte[])expectedAfterDelim.Clone()))
        {
            List<nint> bstrs = [];
            try
            {
                // Calls 197-201 & 316-324: Q_ParamQ
                string sqlParamQ = CreateQdAndRender(
                    db,
                    "Q_ParamQ",
                    "SELECT ID, Cat, Amt FROM PData WHERE Cat = ? AND Amt >= ? ORDER BY ID");
                Assert.Equal("SELECT ID, Cat, Amt\r\nFROM PData\r\nWHERE Cat = ? AND Amt >= ?\r\nORDER BY ID;\r\n", sqlParamQ);
                using (BoundSelect? pq = BoundSelect.Prepare(sqlParamQ, db, out SqlFailure? pqFail))
                {
                    Assert.Null(pqFail);
                    Assert.NotNull(pq);
                    Assert.Equal(2, pq.Parameters.Count);
                    Assert.Equal("?", pq.Parameters[0].Name);
                    Assert.Equal("?", pq.Parameters[1].Name);
                    using SelectCursor? missing = SelectCursor.Open(pq, db, ResultKind.Snapshot, null, out SqlFailure? missFail);
                    Assert.Null(missing);
                    Assert.Equal(3061, missFail?.Number);
                    Assert.Equal("Too few parameters. Expected 2.", missFail?.Message);
                }
                Assert.Equal(["2|x|20"], ReadRows(db, sqlParamQ, [MakeTextVariant("x", bstrs), MakeInt32Variant(15)]));

                // Calls 205-223: Q_ParamNamed (undeclared [p2] bound as Text "15" via DAO OR Long 15 via ADO)
                string sqlParamNamed = CreateQdAndRender(
                    db,
                    "Q_ParamNamed",
                    "SELECT ID, Cat, Amt FROM PData WHERE Cat = [p1] AND Amt >= [p2] ORDER BY ID");
                Assert.Equal("SELECT ID, Cat, Amt\r\nFROM PData\r\nWHERE Cat = [p1] AND Amt >= [p2]\r\nORDER BY ID;\r\n", sqlParamNamed);
                Assert.Equal(["2|x|20"], ReadRows(db, sqlParamNamed, [MakeTextVariant("x", bstrs), MakeTextVariant("15", bstrs)]));
                Assert.Equal(["2|x|20"], ReadRows(db, sqlParamNamed, [MakeTextVariant("x", bstrs), MakeInt32Variant(15)]));

                // Calls 230-247: Q_ParamMixed (? + [p2])
                string sqlParamMixed = CreateQdAndRender(
                    db,
                    "Q_ParamMixed",
                    "SELECT ID, Cat, Amt FROM PData WHERE Cat = ? AND Amt >= [p2] ORDER BY ID");
                Assert.Equal("SELECT ID, Cat, Amt\r\nFROM PData\r\nWHERE Cat = ? AND Amt >= [p2]\r\nORDER BY ID;\r\n", sqlParamMixed);
                using (BoundSelect? pm = BoundSelect.Prepare(sqlParamMixed, db, out SqlFailure? pmFail))
                {
                    Assert.Null(pmFail);
                    Assert.NotNull(pm);
                    Assert.Equal(2, pm.Parameters.Count);
                    Assert.Equal("?", pm.Parameters[0].Name);
                    Assert.Equal("[p2]", pm.Parameters[1].Name);
                }
                Assert.Equal(["2|x|20"], ReadRows(db, sqlParamMixed, [MakeTextVariant("x", bstrs), MakeTextVariant("15", bstrs)]));

                // Calls 254-270: Q_ParamDeclQ (2 declared + 2 positional ? = Expected 4)
                string sqlParamDeclQ = CreateQdAndRender(
                    db,
                    "Q_ParamDeclQ",
                    "PARAMETERS [p1] TEXT(10), [p2] LONG; SELECT ID, Cat, Amt FROM PData WHERE Cat = ? AND Amt >= ? ORDER BY ID");
                Assert.Equal("PARAMETERS [p1] Text ( 10 ), [p2] Long;\r\nSELECT ID, Cat, Amt\r\nFROM PData\r\nWHERE Cat = ? AND Amt >= ?\r\nORDER BY ID;\r\n", sqlParamDeclQ);
                using (BoundSelect? pdq = BoundSelect.Prepare(sqlParamDeclQ, db, out SqlFailure? pdqFail))
                {
                    Assert.Null(pdqFail);
                    Assert.NotNull(pdq);
                    Assert.Equal(4, pdq.Parameters.Count);
                    using SelectCursor? twoOnly = SelectCursor.Open(pdq, db, ResultKind.Snapshot, [MakeTextVariant("x", bstrs), MakeInt32Variant(15), null, null], out SqlFailure? twoFail);
                    Assert.Null(twoOnly);
                    Assert.Equal(3061, twoFail?.Number);
                    Assert.Equal("Too few parameters. Expected 4.", twoFail?.Message);
                }

                // Calls 275-292: Q_ParamDeclNamed
                string sqlParamDeclNamed = CreateQdAndRender(
                    db,
                    "Q_ParamDeclNamed",
                    "PARAMETERS [p1] TEXT(10), [p2] LONG; SELECT ID, Cat, Amt FROM PData WHERE Cat = [p1] AND Amt >= [p2] ORDER BY ID");
                Assert.Equal("PARAMETERS [p1] Text ( 10 ), [p2] Long;\r\nSELECT ID, Cat, Amt\r\nFROM PData\r\nWHERE Cat = [p1] AND Amt >= [p2]\r\nORDER BY ID;\r\n", sqlParamDeclNamed);
                Assert.Equal(["2|x|20"], ReadRows(db, sqlParamDeclNamed, [MakeTextVariant("x", bstrs), MakeInt32Variant(15)]));
            }
            finally
            {
                foreach (nint bstr in bstrs)
                {
                    Bstrs.Free(bstr);
                }
            }

            if (db.Workspace.NeedsCloseCommit(db.Cache))
            {
                Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            }

            NativeImageVerdict v3 = NativeImageComparison.Compare(expectedAfterParam, db.Image.Snapshot(), D);
            foreach (var f in v3.Findings)
            {
                output.WriteLine($"H3 FINDING: {f}");
            }
            Assert.Empty(v3.Findings);
        }
    }

    [Fact]
    public void R102_negative_boundaries_remain_refused_by_name()
    {
        byte[] qdImg = ReadHandle(R102QdRelPath, "h0");
        using var db = new WritableSqlFixture((byte[])qdImg.Clone());

        // Unrecorded delimited punctuation ('!' in FROM source) remains NotModelled.QueryDefDelimitedIdentifier.
        QueryDefinitionCompilation bangQd = QueryDefinitionCompiler.Compile("SELECT ID FROM [My!Table]");
        Assert.False(bangQd.Succeeded);
        Assert.Equal("NotModelled.QueryDefDelimitedIdentifier", bangQd.Failure?.NotModelled);

        // Unrecorded delimited alias remains NotModelled.QueryDefDelimitedIdentifier.
        QueryDefinitionCompilation aliasQd = QueryDefinitionCompiler.Compile("SELECT ID AS [Bad Alias] FROM PData");
        Assert.False(aliasQd.Succeeded);
        Assert.Equal("NotModelled.QueryDefDelimitedIdentifier", aliasQd.Failure?.NotModelled);

        // Sealed in r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (sq_2at, sq_sub_q):
        // multiple foreign @ markers and positional ? inside a subquery bind cleanly (2 and 1 parameters).
        using (BoundSelect? multiAtPlan = BoundSelect.Prepare("SELECT ID FROM PData WHERE Cat = @a AND Amt = @b", db, out SqlFailure? multiAt))
        {
            Assert.Null(multiAt);
            Assert.Equal(2, multiAtPlan!.Parameters.Count);
        }
        using (BoundSelect? subQPlan = BoundSelect.Prepare("SELECT ID FROM PData WHERE ID IN (SELECT ID FROM PData WHERE Amt = ?)", db, out SqlFailure? subQ))
        {
            Assert.Null(subQ);
            Assert.Single(subQPlan!.Parameters);
        }

        // 3-part MVF .Value outside JOIN ON on a non-MVF join remains NotModelled.MvfJoinClause.
        Assert.Null(BoundSelect.Prepare("SELECT T1.ID, T1.Tags.Value FROM T1 INNER JOIN PData ON T1.ID = PData.ID", db, out SqlFailure? nonMvfJoin));
        Assert.Equal("NotModelled.MvfJoinClause", nonMvfJoin?.NotModelled);

        // Unrecorded MVF QueryDef shape (single-table GROUP BY on MVF .Value) remains NotModelled.QueryDefMvfJoin.
        QueryDefinitionCompilation mvfGrpSingle = QueryDefinitionCompiler.Compile("SELECT T1.Tags.Value AS TagVal, COUNT(*) AS Cnt FROM T1 GROUP BY T1.Tags.Value");
        Assert.True(mvfGrpSingle.Succeeded);
        SchemaOutcome mvfRefused = db.OpenSchemaWriter(out _)!.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest("Q_BadMvfSingleGrp", mvfGrpSingle.Family, mvfGrpSingle.Rows!),
            db.NowDateBits(),
            db.NowDateBits(),
            out _);
        Assert.False(mvfRefused.Succeeded);
        Assert.Contains("NotModelled.QueryDefMvfJoin", mvfRefused.Refused?.NotWritten ?? "");

        // Gate 4 Major #2: unqualified 2-part MVF reference refuses NotModelled.QueryDefMvfJoin instead of silently writing without a helper.
        QueryDefinitionCompilation unqualMvf = QueryDefinitionCompiler.Compile("SELECT ID, Tags.Value AS TagVal FROM T1");
        Assert.True(unqualMvf.Succeeded);
        SchemaOutcome unqualMvfRes = db.OpenSchemaWriter(out _)!.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest("Q_BadUnqualMvf", unqualMvf.Family, unqualMvf.Rows!),
            db.NowDateBits(),
            db.NowDateBits(),
            out _);
        Assert.False(unqualMvfRes.Succeeded);
        Assert.Contains("NotModelled.QueryDefMvfJoin", unqualMvfRes.Refused?.NotWritten ?? "");

        // Gate 4 Major #3: unrecorded MVF WHERE (non-.Value column) & unrecorded aggregate (AVG) refuse NotModelled.QueryDefMvfJoin.
        foreach (string badMvfSql in new[]
        {
            "SELECT T1.ID, T1.Tags.Value AS TagVal, T2.Score FROM T1 INNER JOIN T2 ON T1.Tags.Value = T2.Tag WHERE T1.ID > 1",
            "SELECT T1.Tags.Value AS TagVal, AVG(T2.Score) AS AvgScore FROM T1 INNER JOIN T2 ON T1.Tags.Value = T2.Tag GROUP BY T1.Tags.Value",
        })
        {
            QueryDefinitionCompilation badComp = QueryDefinitionCompiler.Compile(badMvfSql);
            Assert.True(badComp.Succeeded);
            SchemaOutcome badRes = db.OpenSchemaWriter(out _)!.CreateQueryDef(
                db.Workspace,
                new CreateQueryDefRequest("Q_BadMvfShape", badComp.Family, badComp.Rows!),
                db.NowDateBits(),
                db.NowDateBits(),
                out _);
            Assert.False(badRes.Succeeded);
            Assert.Contains("NotModelled.QueryDefMvfJoin", badRes.Refused?.NotWritten ?? "");
        }

        // Sealed in r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (qd_sel_q):
        // supplying parameter values to non-WHERE '?' (projection) opens and projects the supplied value.
        using (BoundSelect? projQ = BoundSelect.Prepare("SELECT ? FROM PData", db, out SqlFailure? projFail))
        {
            Assert.Null(projFail);
            Assert.NotNull(projQ);
            using SelectCursor? omitted = SelectCursor.Open(projQ, db, ResultKind.Snapshot, null, out SqlFailure? omitFail);
            Assert.Null(omitted);
            Assert.Equal(3061, omitFail?.Number);
            using SelectCursor? supplied = SelectCursor.Open(projQ, db, ResultKind.Snapshot, [MakeInt32Variant(1)], out SqlFailure? supFail);
            Assert.Null(supFail);
            Assert.NotNull(supplied);
        }

        // Gate 4 Major #1: depth-2 DROP TABLE of a depth-1-created table stays refused and does not corrupt parent TxnCreatedTables.
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome outerCreate = ActionExecutor.Execute("CREATE TABLE TxParentOnly (ID LONG CONSTRAINT PK_TxPO PRIMARY KEY)", db, DbFailOnError);
        Assert.True(outerCreate.Succeeded, outerCreate.Failure?.ToString());
        Assert.True(db.Workspace.IsTxnCreatedTable(db.Cache, "TxParentOnly"));
        Assert.Null(db.Workspace.BeginTrans());
        ActionOutcome innerDropCreated = ActionExecutor.Execute("DROP TABLE TxParentOnly", db, DbFailOnError);
        Assert.False(innerDropCreated.Succeeded);
        Assert.Equal("NotModelled.SchemaWriter", innerDropCreated.Failure?.NotModelled);
        Assert.Contains("depth-2 BeginTrans", innerDropCreated.Failure?.Message);
        Assert.True(db.Workspace.Rollback().Succeeded);
        Assert.True(db.Workspace.IsTxnCreatedTable(db.Cache, "TxParentOnly"));
        Assert.True(db.Workspace.Rollback().Succeeded);
    }
}
