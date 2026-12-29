using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 46 Track A SQL executor and DDL binder parity tests:
/// <list type="bullet">
/// <item><c>evidence/r-q64-ready-gate/roworder-multikey-ties-and-derived-accdb</c> (<c>0a884ddbeb.a1</c>):
/// <c>TMix15</c> reverse, <c>TMix16</c> all-4 direction combinations across Snapshot/ForwardOnly and indexed Dynaset,
/// <c>TMix20</c>, <c>TMemo18</c> (+1 insertion order), <c>TGrp</c> 18-group qsort (with distinct-key grouped ties refused),
/// derived <c>TMix16</c>, and distinct-key <c>N &gt;= 16</c> multi-level quicksort (<c>TBucket</c>).</item>
/// <item><c>evidence/r-q64-ready-gate/ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb</c> (<c>7569501987.a1</c>):
/// SQL DDL binder admission for 3-column non-unique <c>Long</c> indexes (<c>IX_ABC</c>, <c>IX_MixDesc</c>), nullable
/// <c>ALTER TABLE ADD COLUMN DOUBLE</c>, and end-to-end DDL index/constraint shapes (<c>UX_AB_IGN</c>, <c>IX_C_DIS</c>,
/// <c>UQ_BC</c>, <c>UQ_PA_K</c>, <c>FK_CH</c>, <c>IX_CHD</c>); execution completes end-to-end through <c>SchemaWriter</c> on ACCDB and Jet 4 MDB (ACCDB <c>ADD COLUMN DOUBLE</c> / <c>IX_CHD</c>; MDB <c>ADD COLUMN</c> remains <c>NotModelled.SchemaWriter</c>).</item>
/// </list>
/// </summary>
public sealed class Wave46TrackASqlTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";

    [Fact]
    public void R_q64_roworder_multikey_memo_grouped_and_derived_match_ace16_or_refuse_honestly()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        Assert.True(ActionExecutor.Execute("CREATE TABLE Seq (n LONG)", db).Succeeded);
        for (int n = 1; n <= 10; n++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO Seq VALUES ({n})", db).Succeeded);
        }

        // TMix15 (0a884ddbeb.a1 #52): 15 multi-key ties under Snapshot ORDER BY K1 ASC, K2 DESC reverse [15..1].
        Assert.True(ActionExecutor.Execute("CREATE TABLE TMix15 (ID LONG CONSTRAINT PK_TM15 PRIMARY KEY, K1 LONG, K2 TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix15 (ID, K1, K2) SELECT n, 1, 'a' FROM Seq", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix15 (ID, K1, K2) SELECT n + 10, 1, 'a' FROM Seq WHERE n <= 5", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_TM15 ON TMix15 (K1, K2 DESC)", db).Succeeded);
        Assert.Equal(Enumerable.Range(1, 15).Reverse().ToArray(), ReadIds(db, "SELECT ID FROM TMix15 ORDER BY K1 ASC, K2 DESC", ResultKind.Snapshot));

        // TMix16 (0a884ddbeb.a1 #53-#57): all 4 ASC/DESC combinations across Snapshot (4) and ForwardOnly (8) use ACE 16 qsort(16);
        // indexed Dynaset (2) ORDER BY K1 ASC, K2 DESC matches IX_TM16 and preserves PK/storage order [1..16].
        Assert.True(ActionExecutor.Execute("CREATE TABLE TMix16 (ID LONG CONSTRAINT PK_TM16 PRIMARY KEY, K1 LONG, K2 TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix16 (ID, K1, K2) SELECT ID, K1, K2 FROM TMix15", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix16 VALUES (16, 1, 'a')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_TM16 ON TMix16 (K1, K2 DESC)", db).Succeeded);

        int[] qsort16 = [9, 2, 3, 4, 5, 6, 1, 8, 16, 10, 11, 12, 13, 14, 15, 7];
        Assert.Equal(qsort16, ReadIds(db, "SELECT ID FROM TMix16 ORDER BY K1 ASC, K2 ASC", ResultKind.Snapshot));
        Assert.Equal(qsort16, ReadIds(db, "SELECT ID FROM TMix16 ORDER BY K1 ASC, K2 DESC", ResultKind.Snapshot));
        Assert.Equal(qsort16, ReadIds(db, "SELECT ID FROM TMix16 ORDER BY K1 DESC, K2 ASC", ResultKind.ForwardOnly));
        Assert.Equal(qsort16, ReadIds(db, "SELECT ID FROM TMix16 ORDER BY K1 DESC, K2 DESC", ResultKind.ForwardOnly));
        Assert.Equal(Enumerable.Range(1, 16).ToArray(), ReadIds(db, "SELECT ID FROM TMix16 ORDER BY K1 ASC, K2 DESC", ResultKind.Dynaset));

        // <= 15 mixed ForwardOnly reverses ties (-1); unindexed mixed Dynaset succeeds deterministically under Book v1.3 RC-66.
        Assert.Equal(
            Enumerable.Range(1, 15).Reverse().ToArray(),
            ReadIds(db, "SELECT ID FROM TMix15 ORDER BY K1 DESC, K2 ASC", ResultKind.ForwardOnly));
        Assert.Equal(
            Enumerable.Range(1, 16).ToArray(),
            ReadIds(db, "SELECT ID FROM TMix16 ORDER BY K1 DESC, K2 ASC", ResultKind.Dynaset).Order().ToArray());

        // TMix20 (0a884ddbeb.a1 #58): 20 multi-key ties under mixed Snapshot ORDER BY K1 ASC, K2 DESC use ACE 16 qsort(20).
        Assert.True(ActionExecutor.Execute("CREATE TABLE TMix20 (ID LONG CONSTRAINT PK_TM20 PRIMARY KEY, K1 LONG, K2 TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix20 (ID, K1, K2) SELECT n, 1, 'a' FROM Seq", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix20 (ID, K1, K2) SELECT n + 10, 1, 'a' FROM Seq", db).Succeeded);
        Assert.Equal(
            [11, 2, 3, 4, 5, 6, 7, 8, 1, 10, 20, 12, 13, 14, 15, 16, 17, 18, 19, 9],
            ReadIds(db, "SELECT ID FROM TMix20 ORDER BY K1 ASC, K2 DESC", ResultKind.Snapshot));

        // TMemo18 (0a884ddbeb.a1 #61-#62): 18 rows sharing a 255-'a' prefix preserve insertion/PK order [1..18] for ASC (Snapshot) and DESC (ForwardOnly).
        Assert.True(ActionExecutor.Execute("CREATE TABLE TMemo18 (ID LONG CONSTRAINT PK_TMM PRIMARY KEY, M MEMO, K1 LONG)", db).Succeeded);
        string prefix255 = new('a', 255);
        for (int i = 1; i <= 18; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TMemo18 VALUES ({i}, '{prefix255}{i}', 1)", db).Succeeded);
        }
        Assert.Equal(Enumerable.Range(1, 18).ToArray(), ReadIds(db, "SELECT ID FROM TMemo18 ORDER BY M", ResultKind.Snapshot));
        Assert.Equal(Enumerable.Range(1, 18).ToArray(), ReadIds(db, "SELECT ID FROM TMemo18 ORDER BY M DESC", ResultKind.ForwardOnly));

        // TGrp (0a884ddbeb.a1 #63): 18 tied groups under GROUP BY G ORDER BY Count(*) use ACE 16 qsort(18).
        Assert.True(ActionExecutor.Execute("CREATE TABLE TGrp (ID LONG CONSTRAINT PK_TG PRIMARY KEY, G LONG, V LONG)", db).Succeeded);
        for (int g = 1; g <= 18; g++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TGrp VALUES ({g}, {g}, 1)", db).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO TGrp VALUES ({g + 20}, {g}, 2)", db).Succeeded);
        }
        Assert.Equal(
            [10, 2, 3, 4, 5, 6, 7, 1, 9, 18, 11, 12, 13, 14, 15, 16, 17, 8],
            ReadIds(db, "SELECT G, Count(*) AS Cnt FROM TGrp GROUP BY G ORDER BY Count(*)", ResultKind.Snapshot));

        // Book v1.3 RC-66 (SemanticContract): distinct-key >= 16 grouped sort succeeds deterministically,
        // placing the unique highest-count group (G = 1, Cnt = 3) last and preserving all 17 tied groups (G = 2..18).
        Assert.True(ActionExecutor.Execute("INSERT INTO TGrp VALUES (100, 1, 3)", db).Succeeded);
        int[] grpOrdered = ReadIds(db, "SELECT G, Count(*) AS Cnt FROM TGrp GROUP BY G ORDER BY Count(*)", ResultKind.Snapshot);
        Assert.Equal(18, grpOrdered.Length);
        Assert.Equal(1, grpOrdered[^1]);
        Assert.Equal(Enumerable.Range(2, 17).ToArray(), grpOrdered[..17].Order().ToArray());

        // Derived TMix16 (0a884ddbeb.a1 #64-#65): ASC Snapshot & DESC ForwardOnly both produce ACE 16 qsort(16).
        Assert.Equal(qsort16, ReadIds(db, "SELECT ID FROM (SELECT ID, K1 FROM TMix16) AS D ORDER BY K1", ResultKind.Snapshot));
        Assert.Equal(qsort16, ReadIds(db, "SELECT ID FROM (SELECT ID, K1 FROM TMix16) AS D ORDER BY K1 DESC", ResultKind.ForwardOnly));

        // TBucket (0a884ddbeb.a1 #79..#84): >= 16 distinct-key multi-level qsort matches ACE 16 verbatim.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TBucket (ID LONG CONSTRAINT PK_TB PRIMARY KEY, K1 LONG, K2 TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TBucket (ID, K1, K2) SELECT n, 1, 'a' FROM Seq", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TBucket (ID, K1, K2) SELECT n + 10, 2, 'a' FROM Seq", db).Succeeded);
        Assert.Equal(
            [10, 2, 3, 4, 5, 6, 7, 8, 1, 9, 20, 12, 13, 14, 15, 16, 17, 18, 19, 11],
            ReadIds(db, "SELECT ID FROM TBucket ORDER BY K1, K2", ResultKind.Snapshot));
        Assert.Equal(
            [11, 19, 18, 17, 16, 15, 14, 13, 12, 20, 2, 3, 4, 5, 6, 7, 8, 1, 10, 9],
            ReadIds(db, "SELECT ID FROM TBucket ORDER BY K1 DESC, K2 ASC", ResultKind.ForwardOnly));
    }

    [Fact]
    public void R_q64_ddl_binder_and_schemawriter_admit_3col_long_and_add_double_accdb_mdb()
    {
        foreach (string fixtureSha in new[] { EmptyAccdbSha, EmptyMdbSha })
        {
            using var db = new WritableSqlFixture(ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(fixtureSha));
            Assert.True(ActionExecutor.Execute("CREATE TABLE Ix (ID LONG CONSTRAINT PK_Ix PRIMARY KEY, A LONG, B LONG, C LONG)", db).Succeeded);

            // 7569501987.a1 calls 111, 112, 130: 3-col non-unique Long CREATE INDEX binds in DdlBinder and succeeds in SchemaWriter.
            foreach (string sql in new[] { "CREATE INDEX IX_ABC ON Ix (A, B DESC, C)", "CREATE INDEX IX_MixDesc ON Ix (A DESC, B, C DESC)" })
            {
                BoundDdl? bound = DdlBinder.Prepare(sql, db, out SqlFailure? bindFail);
                Assert.True(bindFail is null, bindFail?.ToString());
                Assert.NotNull(bound);
                ActionOutcome outcome = ActionExecutor.Execute(sql, db);
                Assert.True(outcome.Succeeded, outcome.Failure?.ToString());
            }

            // 7569501987.a1 calls 113-116, 131-133: 2-col DESC/ASC UNIQUE IGNORE NULL, 1-col DESC DISALLOW NULL, and ALTER TABLE UNIQUE execute cleanly.
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_AB_IGN ON Ix (A DESC, B ASC) WITH IGNORE NULL", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_C_DIS ON Ix (C DESC) WITH DISALLOW NULL", db).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE Ix ADD CONSTRAINT UQ_BC UNIQUE (B, C)", db).Succeeded);

            // 7569501987.a1 calls 117-121, 134-137: ALTER TABLE PA UNIQUE, ALTER TABLE CH FK;
            // ADD COLUMN D DOUBLE and IX_CHD ON CH (PID DESC, D ASC) are recorded on ACCDB (calls 120-121), explicit NotModelled.SchemaWriter on MDB.
            Assert.True(ActionExecutor.Execute("CREATE TABLE PA (ID LONG CONSTRAINT PK_PA PRIMARY KEY, K TEXT(10))", db).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE PA ADD CONSTRAINT UQ_PA_K UNIQUE (K)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE CH (CID LONG CONSTRAINT PK_CH PRIMARY KEY, PID LONG)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE CH ADD CONSTRAINT FK_CH FOREIGN KEY (PID) REFERENCES PA (ID)", db).Succeeded);

            ActionOutcome addDblExec = ActionExecutor.Execute("ALTER TABLE CH ADD COLUMN D DOUBLE", db);
            if (fixtureSha == EmptyAccdbSha)
            {
                Assert.True(addDblExec.Succeeded, addDblExec.Failure?.ToString());
                ActionOutcome ixChdExec = ActionExecutor.Execute("CREATE INDEX IX_CHD ON CH (PID DESC, D ASC)", db);
                Assert.True(ixChdExec.Succeeded, ixChdExec.Failure?.ToString());
            }
            else
            {
                Assert.False(addDblExec.Succeeded);
                Assert.Equal("NotModelled.SchemaWriter", addDblExec.Failure?.NotModelled);
            }

            // Unrecorded ADD COLUMN DOUBLE combinations (ADO, DEFAULT) and SINGLE NOT NULL stay refused in DdlBinder;
            // SQL ADD COLUMN DOUBLE NOT NULL is now recorded in evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 54, 239).
            Assert.Null(DdlBinder.Prepare("ALTER TABLE CH ADD COLUMN D2 SINGLE NOT NULL", db, out SqlFailure? nnSngFail));
            Assert.Equal("NotModelled.DdlAlterTable", nnSngFail?.NotModelled);
            Assert.Null(DdlBinder.Prepare("ALTER TABLE CH ADD COLUMN D2 DOUBLE", db, out SqlFailure? adoDblFail, SchemaRoute.Ado));
            Assert.Equal("NotModelled.DdlAlterTable", adoDblFail?.NotModelled);
        }
    }

    private static int[] ReadIds(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, bindFail?.ToString());
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.True(openFail is null, openFail?.ToString());
        Assert.NotNull(cursor);
        var ids = new List<int>();
        while (!cursor!.Eof)
        {
            Assert.True(cursor.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            ids.Add((int)v.Int64);
            cursor.MoveNext();
        }
        return [.. ids];
    }

    private static void AssertRowOrderRefused(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, bindFail?.ToString());
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.True(openFail is null, openFail?.ToString());
        Assert.NotNull(cursor);
        bool sawRowOrder = false;
        while (!cursor!.Eof)
        {
            if (!cursor.Read(0, out _, out SqlFailure? readFail))
            {
                Assert.Equal("NotModelled.RowOrder", readFail?.NotModelled);
                sawRowOrder = true;
                break;
            }
            cursor.MoveNext();
        }
        Assert.True(sawRowOrder, $"Expected NotModelled.RowOrder for: {sql}");
    }
}
