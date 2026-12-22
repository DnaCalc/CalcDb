using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Values;
using System.Buffers.Binary;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 163 Track 2 (<c>R-PAR-1</c>, <c>PAR-ERROR</c>, <c>ERR-PARTIAL</c>, <c>R-FMT-2</c>):
/// <list type="bullet">
///   <item>Target 1: replays all write statements and verification queries of
///     <c>evidence/r-par-1/err-write-statements-bad-row</c> (<c>9d02c772fd.a1</c>) verbatim (non-AutoNumber
///     <c>INSERT INTO ... SELECT</c> late div-by-zero <c>dbFailOnError=128</c> rollback + ACE 11;
///     <c>SELECT ... INTO</c> div-by-zero without <c>dbFailOnError</c> writing Null + <c>RecordsAffected=239</c>).</item>
///   <item>Target 2: verifies <c>CalcDb.Sql</c> <see cref="ResultKind.ForwardOnly"/> parity across all 12 queries of
///     <c>evidence/r-par-1/order-recordset-types</c> (<c>e232632274.a1</c>).</item>
///   <item>Target 3: replays <c>CREATE TABLE</c> (SQL &amp; ADO <c>DECIMAL(28,4)</c>) and <c>SELECT ... INTO</c> past
///     page 512 (<c>evidence/r-par-1/create-fold</c>, <c>evidence/r-par-1/create-fold2</c>,
///     <c>evidence/r-q-expr-sql/create-fold</c>) and verifies standalone native image integrity.</item>
/// </list>
/// </summary>
public sealed class Wave163Track2Par1WriteAndFoldTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Par1OrderSha = "4c5b5b2f7749e6bf94d2725f63b2f224bbffed751e1d154af2b2f20a220560b8";
    private const string Par1ErrorSha = "4100848678f01a94f57d313b3d3d95161cbcc8d130d4b4af32deb3ad6364b016";
    private const string Par1ErrorMdbSha = "cfab40fe04530778b05093fe07da084de4e79966894431ace728d84f4408078b";

    [Fact]
    public void Err_write_statements_bad_row_replays_all_statements_verbatim()
    {
        // evidence/r-par-1/err-write-statements-bad-row/r-par-1.err-write-statements-bad-row.9d02c772fd.a1.json
        using var db = new WritableSqlFixture(Par1ErrorSha);

        // Call 5: CREATE TABLE SINK (id LONG, e LONG)
        ActionOutcome createSink = ActionExecutor.Execute("CREATE TABLE SINK (id LONG, e LONG)", db);
        Assert.True(createSink.Succeeded, createSink.Failure?.ToString());

        // Calls 6..15: INSERT INTO SINK without dbFailOnError -> RecordsAffected=239, Count(*)=240, Max(id)=240
        ActionOutcome insNoFail = ActionExecutor.Execute("INSERT INTO SINK (id, e) SELECT id, 1 / zm FROM ER", db, options: 0);
        Assert.True(insNoFail.Succeeded, insNoFail.Failure?.ToString());
        Assert.Equal(239, insNoFail.RecordsAffected);
        List<CapturedValue[]> k1 = db.ReadSelect("SELECT Count(*) AS n, Max(id) AS hi FROM SINK");
        Assert.Single(k1);
        Assert.Equal("240", k1[0][0].Integer);
        Assert.Equal("240", k1[0][1].Integer);

        // Call 21: DELETE FROM SINK
        ActionOutcome delSink = ActionExecutor.Execute("DELETE FROM SINK", db, options: 0);
        Assert.True(delSink.Succeeded, delSink.Failure?.ToString());
        Assert.Equal(240, delSink.RecordsAffected);

        // Calls 22..31: INSERT INTO SINK with dbFailOnError=128 -> ACE 11 ("Division by zero"), RecordsAffected=0, n=0, hi=NULL
        ActionOutcome insFail = ActionExecutor.Execute("INSERT INTO SINK (id, e) SELECT id, 1 / zm FROM ER", db, options: 128);
        Assert.False(insFail.Succeeded);
        Assert.NotNull(insFail.Failure);
        Assert.False(insFail.Failure!.IsNotModelled, insFail.Failure.ToString());
        Assert.Equal(11, insFail.Failure.Number);
        Assert.Equal("Division by zero", insFail.Failure.Message);
        Assert.Equal(0, insFail.RecordsAffected);
        List<CapturedValue[]> k2 = db.ReadSelect("SELECT Count(*) AS n, Max(id) AS hi FROM SINK");
        Assert.Single(k2);
        Assert.Equal("0", k2[0][0].Integer);
        Assert.Equal(1, k2[0][1].Vt); // VT_NULL

        // Calls 37..47: SELECT id, zm AS w INTO EU FROM ER; UPDATE EU SET w = 5 / w (no failOnError) -> RecordsAffected=239, n=240, updated=239
        ActionOutcome makeEu = ActionExecutor.Execute("SELECT id, zm AS w INTO EU FROM ER", db, options: 0);
        Assert.True(makeEu.Succeeded, makeEu.Failure?.ToString());
        ActionOutcome updNoFail = ActionExecutor.Execute("UPDATE EU SET w = 5 / w", db, options: 0);
        Assert.True(updNoFail.Succeeded, updNoFail.Failure?.ToString());
        Assert.Equal(239, updNoFail.RecordsAffected);
        List<CapturedValue[]> k3 = db.ReadSelect("SELECT Count(*) AS n, Sum(IIf(w = 5, 1, 0)) AS updated FROM EU");
        Assert.Single(k3);
        Assert.Equal("240", k3[0][0].Integer);
        Assert.Equal(239.0, BinaryPrimitives.ReadDoubleLittleEndian(Convert.FromHexString(k3[0][1].Bits!)));

        // Calls 53..64: reset EU, UPDATE EU SET w = 5 / w with dbFailOnError=128 -> ACE 11, RecordsAffected=0, n=240, updated=99
        Assert.True(ActionExecutor.Execute("UPDATE EU SET w = 1", db, options: 0).Succeeded);
        Assert.True(ActionExecutor.Execute("UPDATE EU SET w = 0 WHERE id = 100", db, options: 0).Succeeded);
        ActionOutcome updFail = ActionExecutor.Execute("UPDATE EU SET w = 5 / w", db, options: 128);
        Assert.False(updFail.Succeeded);
        Assert.Equal(11, updFail.Failure?.Number);
        Assert.Equal(0, updFail.RecordsAffected);
        List<CapturedValue[]> k4 = db.ReadSelect("SELECT Count(*) AS n, Sum(IIf(w = 5, 1, 0)) AS updated FROM EU");
        Assert.Single(k4);
        Assert.Equal("240", k4[0][0].Integer);
        Assert.Equal(99.0, BinaryPrimitives.ReadDoubleLittleEndian(Convert.FromHexString(k4[0][1].Bits!)));

        // Calls 70..79: SELECT id, 1 / zm AS e INTO EM FROM ER (no failOnError) -> succeeds, RecordsAffected=239, Count(*)=240, id=100 has e=NULL
        ActionOutcome makeEm = ActionExecutor.Execute("SELECT id, 1 / zm AS e INTO EM FROM ER", db, options: 0);
        Assert.True(makeEm.Succeeded, makeEm.Failure?.ToString());
        Assert.Equal(239, makeEm.RecordsAffected);
        List<CapturedValue[]> k5 = db.ReadSelect("SELECT Count(*) AS n FROM EM");
        Assert.Single(k5);
        Assert.Equal("240", k5[0][0].Integer);
        List<CapturedValue[]> badEmRow = db.ReadSelect("SELECT e FROM EM WHERE id = 100");
        Assert.Single(badEmRow);
        Assert.Equal(1, badEmRow[0][0].Vt); // VT_NULL

        // Call 85: db.Close() flushes closing page-1 frees/extent returns before verifying standalone integrity.
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (CalcDb.Isam.Edit.MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(CalcDb.Isam.Edit.MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);
        }
        byte[] finalBytes = db.Image.Snapshot();
        NativeImageReport verified = NativeImageInspector.VerifyStandalone(finalBytes, FormatDescriptor.Jet4Family);
        Assert.True(verified.IsValid, string.Join("; ", verified.Findings));
    }

    [Fact]
    public void Err_write_statements_unrecorded_neighbours_stay_refused()
    {
        using var db = new WritableSqlFixture(Par1ErrorSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE SINK (id LONG, e LONG)", db).Succeeded);

        // ADO route late div0 on non-AutoNumber INSERT ... SELECT stays refused.
        ActionOutcome adoLate = ActionExecutor.Execute(
            "INSERT INTO SINK (id, e) SELECT id, 1 / zm FROM ER",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.False(adoLate.Succeeded);
        Assert.Equal("NotModelled.InsertSelectLateExpressionFailure", adoLate.Failure?.NotModelled);

        // Depth-1 BeginTrans late div0 on non-AutoNumber INSERT ... SELECT stays refused.
        db.Workspace.BeginTrans();
        ActionOutcome txnLate = ActionExecutor.Execute(
            "INSERT INTO SINK (id, e) SELECT id, 1 / zm FROM ER",
            db,
            options: 128);
        Assert.False(txnLate.Succeeded);
        Assert.Equal("NotModelled.InsertSelectLateExpressionFailure", txnLate.Failure?.NotModelled);
        db.Workspace.Rollback();

        // ADO route MakeTable div0 without dbFailOnError stays refused.
        ActionOutcome adoMake = ActionExecutor.Execute(
            "SELECT id, 1 / zm AS e INTO EM_Ado FROM ER",
            db,
            options: 0,
            source: ActionErrorSource.Ado);
        Assert.False(adoMake.Succeeded);
        Assert.Equal("NotModelled.MakeTableExpressionErrorWithoutFailOnError", adoMake.Failure?.NotModelled);
        Assert.Null(db.Table("EM_Ado"));

        // Non-div0 expression error (94 Invalid use of Null) in MakeTable without dbFailOnError stays refused.
        ActionOutcome nonDiv0Make = ActionExecutor.Execute(
            "SELECT id, CLng(IIf(id = 100, Null, id)) AS e INTO EM_Null FROM ER",
            db,
            options: 0);
        Assert.False(nonDiv0Make.Succeeded);
        Assert.Equal("NotModelled.MakeTableExpressionErrorWithoutFailOnError", nonDiv0Make.Failure?.NotModelled);
        Assert.Null(db.Table("EM_Null"));

        // QueryDef route MakeTable div0 without dbFailOnError stays refused.
        ActionOutcome qdMake = ActionExecutor.Execute(
            "SELECT id, 1 / zm AS e INTO EM_Qd FROM ER",
            db,
            options: 0,
            source: ActionErrorSource.QueryDef);
        Assert.False(qdMake.Succeeded);
        Assert.Equal("NotModelled.MakeTableExpressionErrorWithoutFailOnError", qdMake.Failure?.NotModelled);
        Assert.Null(db.Table("EM_Qd"));

        // Binary / OLE target columns stay refused on late div0 INSERT ... SELECT.
        Assert.True(ActionExecutor.Execute("CREATE TABLE SINK_BIN (id LONG, e LONG, b BINARY(8))", db).Succeeded);
        ActionOutcome binLate = ActionExecutor.Execute(
            "INSERT INTO SINK_BIN (id, e) SELECT id, 1 / zm FROM ER",
            db,
            options: 128);
        Assert.False(binLate.Succeeded);
        Assert.Equal("NotModelled.InsertSelectLateExpressionFailure", binLate.Failure?.NotModelled);

        // Jet 4 MDB late div0 INSERT ... SELECT and MakeTable no-fail div0 stay refused (no MDB record).
        using var mdb = new WritableSqlFixture(Par1ErrorMdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE SINK (id LONG, e LONG)", mdb).Succeeded);
        ActionOutcome mdbLate = ActionExecutor.Execute(
            "INSERT INTO SINK (id, e) SELECT id, 1 / zm FROM ER",
            mdb,
            options: 128);
        Assert.False(mdbLate.Succeeded);
        Assert.Equal("NotModelled.InsertSelectLateExpressionFailure", mdbLate.Failure?.NotModelled);

        ActionOutcome mdbMake = ActionExecutor.Execute(
            "SELECT id, 1 / zm AS e INTO EM_Mdb FROM ER",
            mdb,
            options: 0);
        Assert.False(mdbMake.Succeeded);
        Assert.Equal("NotModelled.MakeTableExpressionErrorWithoutFailOnError", mdbMake.Failure?.NotModelled);
        Assert.Null(mdb.Table("EM_Mdb"));
    }

    [Fact]
    public void Create_table_and_maketable_past_512_pages_succeed_and_verify_standalone()
    {
        // evidence/r-par-1/create-fold (5441f0887c.a1 calls 4..203, 308, 438, 608),
        // evidence/r-par-1/create-fold2 (d4013c5c6f.a1 call 618 ADO CREATE TABLE FD ... DECIMAL(28,4)),
        // evidence/r-q-expr-sql/create-fold (calls 43, 45, 47, 49 SELECT ... INTO FLC).
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        Assert.True(ActionExecutor.Execute("CREATE TABLE DG (d LONG CONSTRAINT PK_DG PRIMARY KEY)", db).Succeeded);
        for (int i = 0; i < 16; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO DG VALUES ({i})", db).Succeeded);
        }

        Assert.True(ActionExecutor.Execute("CREATE TABLE NUM (n LONG CONSTRAINT PK_NUM PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO NUM (n) SELECT a.d * 256 + b.d * 16 + c.d + 1 FROM DG AS a, DG AS b, DG AS c ORDER BY a.d, b.d, c.d",
            db).Succeeded);

        // Grow the database cleanly past 512 pages in 900-row batches (staying within WritableSqlFixture's 512-frame
        // PageCache preservation budget per statement while triggering Page 1 promotion to 0x01 + 0x05 bitmap page,
        // mirroring r-par-1/create-fold's >512-page state before call 203).
        Assert.True(ActionExecutor.Execute("CREATE TABLE PAD (id LONG CONSTRAINT PK_PAD PRIMARY KEY, payload TEXT(255))", db).Succeeded);
        string fillText = new('X', 250);
        for (int start = 1; start <= 3600; start += 900)
        {
            int end = start + 899;
            ActionOutcome padIns = ActionExecutor.Execute(
                $"INSERT INTO PAD (id, payload) SELECT n, '{fillText}' FROM NUM WHERE n >= {start} AND n <= {end} ORDER BY n",
                db);
            Assert.True(padIns.Succeeded, $"batch {start}..{end}: {padIns.Failure}");
        }

        Assert.True(db.PageCount >= 512, $"expected file to exceed 512 pages, got {db.PageCount}");

        // r-par-1/create-fold calls 203, 308, 438: SQL CREATE TABLE past 512 pages.
        ActionOutcome fn = ActionExecutor.Execute("CREATE TABLE FN (id LONG CONSTRAINT PK_FN PRIMARY KEY, g LONG, d DOUBLE)", db);
        Assert.True(fn.Succeeded, fn.Failure?.ToString());
        Assert.True(ActionExecutor.Execute("INSERT INTO FN (id, g, d) VALUES (1, 1, Null)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FN (id, g, d) VALUES (2, 1, 1.5)", db).Succeeded);

        ActionOutcome fs = ActionExecutor.Execute("CREATE TABLE FS (id LONG CONSTRAINT PK_FS PRIMARY KEY, g LONG, s SINGLE)", db);
        Assert.True(fs.Succeeded, fs.Failure?.ToString());
        Assert.True(ActionExecutor.Execute("INSERT INTO FS (id, g, s) VALUES (1, 1, 2.5)", db).Succeeded);

        ActionOutcome fc = ActionExecutor.Execute("CREATE TABLE FC (id LONG CONSTRAINT PK_FC PRIMARY KEY, g LONG, c CURRENCY)", db);
        Assert.True(fc.Succeeded, fc.Failure?.ToString());
        Assert.True(ActionExecutor.Execute("INSERT INTO FC (id, g, c) VALUES (1, 1, 10.25)", db).Succeeded);

        // r-par-1/create-fold2 call 618: ADO CREATE TABLE FD with DECIMAL(28,4) past 512 pages.
        ActionOutcome fd = ActionExecutor.Execute(
            "CREATE TABLE FD (id INTEGER CONSTRAINT PK_FD PRIMARY KEY, g INTEGER, x DECIMAL(28,4))",
            db,
            source: ActionErrorSource.Ado);
        Assert.True(fd.Succeeded, fd.Failure?.ToString());
        Assert.True(ActionExecutor.Execute("INSERT INTO FD (id, g, x) VALUES (1, 1, 9999999999999.9999)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FD (id, g, x) VALUES (2, 1, 0.0001)", db).Succeeded);

        // r-q-expr-sql/create-fold call 49: SELECT ... INTO past 512 pages.
        ActionOutcome flc = ActionExecutor.Execute("SELECT id, g, d INTO FLC FROM FN ORDER BY id", db, options: 128);
        Assert.True(flc.Succeeded, flc.Failure?.ToString());
        Assert.Equal(2, flc.RecordsAffected);

        // Negative boundaries: unrecorded DDL and CreateTable sub-shapes past page 510 stay refused.
        ActionOutcome ixPast510 = ActionExecutor.Execute("CREATE INDEX IX_FN_G ON FN (g)", db);
        Assert.False(ixPast510.Succeeded);
        Assert.Equal("NotModelled.SchemaWriterInlineMapRange", ixPast510.Failure?.NotModelled);

        ActionOutcome fkPast510 = ActionExecutor.Execute(
            "CREATE TABLE FN_FK (id LONG CONSTRAINT PK_FNFK PRIMARY KEY, fid LONG, CONSTRAINT FK_FNFK FOREIGN KEY (fid) REFERENCES FN (id))",
            db);
        Assert.False(fkPast510.Succeeded);
        Assert.Equal("NotModelled.SchemaWriterInlineMapRange", fkPast510.Failure?.NotModelled);

        ActionOutcome notNullPast510 = ActionExecutor.Execute(
            "CREATE TABLE FN_NN (id LONG CONSTRAINT PK_FNNN PRIMARY KEY, g LONG NOT NULL)",
            db);
        Assert.False(notNullPast510.Succeeded);
        Assert.Equal("NotModelled.SchemaWriterInlineMapRange", notNullPast510.Failure?.NotModelled);

        ActionOutcome defPast510 = ActionExecutor.Execute(
            "CREATE TABLE FN_DEF (id LONG CONSTRAINT PK_FNDEF PRIMARY KEY, g LONG DEFAULT 1)",
            db,
            source: ActionErrorSource.Ado);
        Assert.False(defPast510.Succeeded);
        Assert.Equal("NotModelled.SchemaWriterInlineMapRange", defPast510.Failure?.NotModelled);

        db.Workspace.BeginTrans();
        ActionOutcome txnCreatePast510 = ActionExecutor.Execute(
            "CREATE TABLE FN_TXN (id LONG CONSTRAINT PK_FNTXN PRIMARY KEY)",
            db);
        Assert.False(txnCreatePast510.Succeeded);
        Assert.Equal("NotModelled.SchemaWriterInlineMapRange", txnCreatePast510.Failure?.NotModelled);
        db.Workspace.Rollback();

        // Read back rows and verify standalone structural integrity of the >512-page file.
        Assert.Equal("2", db.ReadSelect("SELECT Count(*) FROM FN")[0][0].Integer);
        Assert.Equal("2", db.ReadSelect("SELECT Count(*) FROM FD")[0][0].Integer);
        Assert.Equal("2", db.ReadSelect("SELECT Count(*) FROM FLC")[0][0].Integer);

        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (CalcDb.Isam.Edit.MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(CalcDb.Isam.Edit.MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);
        }
        byte[] finalBytes = db.Image.Snapshot();
        NativeImageReport verified = NativeImageInspector.VerifyStandalone(finalBytes, FormatDescriptor.Jet4Family);
        Assert.True(verified.IsValid, string.Join("; ", verified.Findings));
    }

    [Fact]
    public void Order_recordset_types_forward_only_queries_match_sealed_record_in_sql_layer()
    {
        // evidence/r-par-1/order-recordset-types/r-par-1.order-recordset-types.e232632274.a1.json
        // Verifies that CalcDb.Sql's SelectCursor matches all 12 queries (Snapshot=4, Dynaset=2, ForwardOnly=8),
        // including r9 (TOP 20 with ties -> 36 rows), r10 (37 rows), r11 (256 rows), r12 (7 rows).
        string recordPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-par-1",
            "order-recordset-types",
            "r-par-1.order-recordset-types.e232632274.a1.json");
        var db = new SqlFixture(Par1OrderSha);
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);

        var openByHandle = new Dictionary<string, (string Sql, ResultKind Kind)>(StringComparer.Ordinal);
        int verified = 0;

        foreach (InvokeEvent ev in rec.Capture!.Events.OfType<InvokeEvent>())
        {
            if (ev.Member == "OpenRecordset" && ev.Target == "db" && ev.Args.Count >= 2 && ev.Args[0].Text is { } sql && ev.Bind is { } bind)
            {
                ResultKind kind = ev.Args[1].Integer switch
                {
                    "2" => ResultKind.Dynaset,
                    "4" => ResultKind.Snapshot,
                    "8" => ResultKind.ForwardOnly,
                    _ => throw new InvalidOperationException($"Unexpected cursor type: {ev.Args[1].Integer}"),
                };
                openByHandle[bind] = (sql, kind);
            }
            else if (ev.Member == "GetRows" && ev.Result?.Array is { } arr && openByHandle.TryGetValue(ev.Target, out (string Sql, ResultKind Kind) q))
            {
                int cols = (int)arr.Bounds[0].Count;
                int rows = (int)arr.Bounds[1].Count;
                using BoundSelect? plan = BoundSelect.Prepare(q.Sql, db, out SqlFailure? bindFail);
                Assert.True(plan is not null, $"{q.Sql} ({q.Kind}): {bindFail}");
                using SelectCursor? cursor = SelectCursor.Open(plan!, db, q.Kind, [], out SqlFailure? openFail);
                Assert.True(cursor is not null, $"{q.Sql} ({q.Kind}): {openFail}");

                int r = 0;
                while (!cursor!.Eof)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? readFail), $"{q.Sql} ({q.Kind}) row {r} col {c}: {readFail}");
                        CapturedValue expectedCell = arr.Elements![(r * cols) + c];
                        Assert.Equal(expectedCell.Integer, ((int)v.Int64).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    r++;
                    cursor.MoveNext();
                }
                Assert.Equal(rows, r);
                verified++;
            }
        }

        Assert.Equal(12, verified);
    }
}
