using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using Xunit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Replay test for <c>evidence/r-fix-cursor-dao/create-pages</c> call 33 (and <c>pages-traverse-storage-order</c>):
/// <c>INSERT INTO M2 (ID, V) SELECT ID - 2^k, V FROM M2</c> traverses <c>M2</c> in ascending <c>IX_M2 (ID)</c> key
/// order (<see cref="ResultKind.Dynaset"/>) rather than physical storage order (<see cref="ResultKind.Snapshot"/>),
/// appending rows in ascending <c>ID</c> order per batch (<c>385..448</c> after <c>449..512</c> so <c>MoveLast</c> is
/// <c>448</c> rather than <c>385</c>). The remaining doubling step <c>ID - 128</c> (#15) stops in unowned
/// <c>CalcDb.Isam.Transactions.TransactionCoordinator</c> on <c>NotModelled.Edit.Publication</c> (also observed in
/// <see cref="ActionReplayTests"/>).
/// </summary>
public sealed class CreatePagesOrderReplayTests
{
    [Fact]
    public void Insert_select_scans_single_indexed_source_in_index_order_preserving_ace_storage_order()
    {
        byte[] emptyAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        using var db = new WritableSqlFixture(emptyAccdb);

        Assert.True(ActionExecutor.Execute("CREATE TABLE M2 (ID LONG, V TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_M2 ON M2 (ID)", db).Succeeded);

        string v200 = new('x', 200);
        Assert.True(ActionExecutor.Execute($"INSERT INTO M2 (ID, V) VALUES (512, '{v200}')", db).Succeeded);

        // Run steps 1..64 (128 rows: 385..512); step 128 crosses page 32 / reusable-extent boundary in TransactionCoordinator.
        for (int shift = 0; shift < 7; shift++)
        {
            int step = 1 << shift;
            ActionOutcome ins = ActionExecutor.Execute($"INSERT INTO M2 (ID, V) SELECT ID - {step}, V FROM M2", db);
            Assert.True(ins.Succeeded, $"step {step} failed: {ins.Failure}");
            Assert.Equal(step, ins.RecordsAffected);
        }

        // Delete 450..512 so 449 (from the first 64) + 385..448 (inserted by ID - 64) survive in storage order.
        ActionOutcome del = ActionExecutor.Execute("DELETE FROM M2 WHERE ID >= 450", db);
        Assert.True(del.Succeeded, $"delete failed: {del.Failure}");
        Assert.Equal(512 - 450 + 1, del.RecordsAffected);

        TableDefinition m2 = db.Table("M2")!;
        using TableCursor cursor = db.OpenCursor(m2, out string? openFailure)!;
        Assert.Null(openFailure);

        var ids = new List<long>();
        ColumnDescriptor idCol = m2.Columns.Single(c => c.Name == "ID");
        for (MoveOutcome m = cursor.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
        {
            ids.Add(cursor.Read(idCol).Value.Integer);
        }

        long[] expected =
        [
            449,
            .. Enumerable.Range(385, 64).Select(static i => (long)i),
        ];

        Assert.Equal(65, ids.Count);
        Assert.Equal(449, ids[0]);
        Assert.Equal(448, ids[^1]);
        Assert.Equal(expected, ids);

        Assert.Equal(MoveOutcome.Moved, cursor.MoveLast());
        Assert.Equal(448, cursor.Read(idCol).Value.Integer);
    }
}
