using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// End-to-end SQL tests for <c>W-05/growth-structural-closure</c>: multi-leaf bulk <c>CREATE INDEX</c> over 600+ rows,
/// SQL <c>UPDATE</c> moving index keys across leaf fences (forward, backward, and emptying leaves), and unfiltered SQL
/// <c>DELETE FROM</c> on multi-page tables with Memo LVAL columns and multiple indexes.
/// </summary>
public sealed class GrowthStructuralClosureSqlTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static byte[] FreshEmptyAccdb() =>
        ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);

    private static void ExecOk(string sql, WritableSqlFixture db, int? expectedAffected = null)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db);
        Assert.True(outcome.Succeeded, $"{sql} -> {outcome.Failure}");
        if (expectedAffected is { } n)
        {
            Assert.Equal(n, outcome.RecordsAffected);
        }
    }

    private static long QueryScalarLong(string sql, WritableSqlFixture db)
    {
        using BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? prepFail)!;
        Assert.Null(prepFail);
        using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out SqlFailure? openFail)!;
        Assert.Null(openFail);
        Assert.False(cur.Eof);
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail));
        Assert.Null(readFail);
        return v.Int64;
    }

    private static void AssertInspectorClean(byte[] image)
    {
        InspectionReport report = Inspector.Inspect(image);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
    }

    [Fact]
    public void Bulk_create_index_on_650_row_table_and_sql_queries_succeed()
    {
        using var db = new WritableSqlFixture(FreshEmptyAccdb());
        ExecOk("CREATE TABLE T (id LONG, code TEXT(50))", db, expectedAffected: 0);

        const int totalRows = 650;
        for (int i = 0; i < totalRows; i++)
        {
            int perm = ((i * 89) + 7) % totalRows;
            ExecOk($"INSERT INTO T (id, code) VALUES ({perm}, 'CODE-{perm:D4}-ROW')", db, expectedAffected: 1);
        }

        ExecOk("CREATE INDEX IX_Code ON T (code)", db, expectedAffected: 0);
        ExecOk("CREATE UNIQUE INDEX UX_Id ON T (id)", db, expectedAffected: 0);

        Assert.Equal(totalRows, QueryScalarLong("SELECT COUNT(*) FROM T", db));
        Assert.Equal(423L, QueryScalarLong("SELECT id FROM T WHERE code = 'CODE-0423-ROW'", db));
        Assert.Equal(100L, QueryScalarLong("SELECT COUNT(*) FROM T WHERE id BETWEEN 100 AND 199", db));

        using (BoundSelect plan = BoundSelect.Prepare("SELECT id, code FROM T ORDER BY code", db, out SqlFailure? prepFail)!)
        {
            Assert.Null(prepFail);
            using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out SqlFailure? openFail)!;
            Assert.Null(openFail);
            int expected = 0;
            while (!cur.Eof)
            {
                Assert.True(cur.Read(0, out NativeVariant idVal, out _));
                Assert.Equal(expected, (int)idVal.Int64);
                expected++;
                cur.MoveNext();
            }
            Assert.Equal(totalRows, expected);
        }

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertInspectorClean(db.Image.Snapshot());
    }

    [Fact]
    public void Sql_update_crossing_index_leaves_and_unfiltered_delete_with_lval_and_multi_index()
    {
        using var db = new WritableSqlFixture(FreshEmptyAccdb());
        ExecOk("CREATE TABLE T (id LONG CONSTRAINT PK_T PRIMARY KEY, k TEXT(180), notes MEMO)", db, expectedAffected: 0);
        ExecOk("CREATE INDEX IX_K ON T (k)", db, expectedAffected: 0);

        const int totalRows = 60;
        string KeyStr(int bucket, int n) => $"B{bucket:D2}-{n:D4}-" + new string('A', 150);
        string LongNotes = new('L', 4_800);

        for (int i = 0; i < totalRows; i++)
        {
            string memo = i % 4 == 0 ? LongNotes : $"note-{i}";
            ExecOk($"INSERT INTO T (id, k, notes) VALUES ({i}, '{KeyStr(i / 20, i)}', '{memo}')", db, expectedAffected: 1);
        }

        // Move row 0 forward across leaves and row 59 backward across leaves.
        ExecOk($"UPDATE T SET k = '{KeyStr(99, 999)}' WHERE id = 0", db, expectedAffected: 1);
        ExecOk($"UPDATE T SET k = '{KeyStr(0, 0)}' WHERE id = 59", db, expectedAffected: 1);

        Assert.Equal(0L, QueryScalarLong($"SELECT id FROM T WHERE k = '{KeyStr(99, 999)}'", db));
        Assert.Equal(59L, QueryScalarLong($"SELECT id FROM T WHERE k = '{KeyStr(0, 0)}'", db));
        Assert.Equal(totalRows, QueryScalarLong("SELECT COUNT(*) FROM T", db));

        // Unfiltered DELETE on multi-page table with Memo LVAL (single-row + chain) and multiple indexes.
        ExecOk("DELETE FROM T", db, expectedAffected: totalRows);
        Assert.Equal(0L, QueryScalarLong("SELECT COUNT(*) FROM T", db));

        // Insert fresh row after unfiltered DELETE.
        ExecOk("INSERT INTO T (id, k, notes) VALUES (777, 'FRESH-AFTER-DELETE', 'ok')", db, expectedAffected: 1);
        Assert.Equal(1L, QueryScalarLong("SELECT COUNT(*) FROM T", db));
        Assert.Equal(777L, QueryScalarLong("SELECT id FROM T WHERE k = 'FRESH-AFTER-DELETE'", db));

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertInspectorClean(db.Image.Snapshot());
    }
}
