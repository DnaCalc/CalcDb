using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 190 Track 1 (<c>W-07/R-TXN-1</c>): verifies depth-2 <see cref="TransactionCoordinator"/> schema frame
/// merge/discard semantics grounded in <c>evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb</c>
/// (<c>6ca1ce97e1.a1</c> calls 62-119, 255-295).
/// </summary>
public sealed class Wave190TxnDepth2SchemaTests
{
    private const string EditFixture = "71c42e613e63fe3e63f039644361c9de802a35d12605ec28ea0daa75f697f72b";

    [Fact]
    public void Depth2_inner_commit_merges_txn_created_table_tracking_and_outer_rollback_clears_all()
    {
        using var file = new CalcDb.Isam.Tests.Edit.ReplayFixture(EditFixture);
        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = file,
            Scheduler = new CalcDb.Isam.Tests.Edit.CountingScheduler(),
            Clock = static () => TimeSpan.Zero,
        };

        Assert.Null(ws.BeginTrans());
        ws.RecordTxnCreatedTable(file.Cache, "TxOuter");
        Assert.True(ws.IsTxnCreatedTable(file.Cache, "TxOuter"));
        Assert.False(ws.IsTxnCreatedTable(file.Cache, "TxInner"));

        Assert.Null(ws.BeginTrans());
        ws.RecordTxnCreatedTable(file.Cache, "TxInner");
        ws.RecordTxnDroppedPersistedTable(file.Cache);
        Assert.True(ws.IsTxnCreatedTable(file.Cache, "TxOuter"));
        Assert.True(ws.IsTxnCreatedTable(file.Cache, "TxInner"));

        // Inner CommitTrans merges TxInner and dropped-persisted flag into depth-1 frame.
        ResolutionOutcome innerCommit = ws.CommitTrans();
        Assert.True(innerCommit.Succeeded, $"{innerCommit.Open}: {innerCommit.Detail}");
        Assert.Equal(1, ws.Depth);
        Assert.True(ws.IsTxnCreatedTable(file.Cache, "TxOuter"));
        Assert.True(ws.IsTxnCreatedTable(file.Cache, "TxInner"));

        // Outer Rollback clears both outer and merged inner state.
        ResolutionOutcome outerRb = ws.Rollback();
        Assert.True(outerRb.Succeeded, $"{outerRb.Open}: {outerRb.Detail}");
        Assert.Equal(0, ws.Depth);
        Assert.False(ws.IsTxnCreatedTable(file.Cache, "TxOuter"));
        Assert.False(ws.IsTxnCreatedTable(file.Cache, "TxInner"));
    }

    [Fact]
    public void Depth2_inner_rollback_discards_inner_tracking_while_preserving_outer_frame()
    {
        using var file = new CalcDb.Isam.Tests.Edit.ReplayFixture(EditFixture);
        using var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = file,
            Scheduler = new CalcDb.Isam.Tests.Edit.CountingScheduler(),
            Clock = static () => TimeSpan.Zero,
        };

        Assert.Null(ws.BeginTrans());
        ws.RecordTxnCreatedTable(file.Cache, "TxKeep");

        Assert.Null(ws.BeginTrans());
        ws.RecordTxnCreatedTable(file.Cache, "TxDiscard");
        ws.RecordTxnDroppedPersistedTable(file.Cache);
        Assert.True(ws.IsTxnCreatedTable(file.Cache, "TxDiscard"));

        // Inner Rollback discards TxDiscard while preserving TxKeep.
        ResolutionOutcome innerRb = ws.Rollback();
        Assert.True(innerRb.Succeeded, $"{innerRb.Open}: {innerRb.Detail}");
        Assert.Equal(1, ws.Depth);
        Assert.True(ws.IsTxnCreatedTable(file.Cache, "TxKeep"));
        Assert.False(ws.IsTxnCreatedTable(file.Cache, "TxDiscard"));

        ResolutionOutcome outerCommit = ws.CommitTrans();
        Assert.True(outerCommit.Succeeded, $"{outerCommit.Open}: {outerCommit.Detail}");
        Assert.Equal(0, ws.Depth);
    }
}
