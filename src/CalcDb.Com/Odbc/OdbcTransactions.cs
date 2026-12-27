using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Per-connection transaction participant outcome recorded by <c>SQLEndTran</c>
/// (II-14 §35; <c>W-L6/mutation-transaction-cancel</c>, <c>p2bs</c>; <c>T-PLAT-64</c>, <c>ODBC-TXN</c>).
/// </summary>
internal enum OdbcTransactionParticipantDisposition : byte
{
    NoOp = 1,
    Committed = 2,
    RolledBack = 3,
    Failed = 4,
    UncertainOutcome = 5,
}

/// <summary>
/// Per-connection receipt produced by <c>SQLEndTran</c> (both connection and environment scope).
/// Preserves the underlying shared <see cref="ResolutionReceipt"/> from <c>W-05/resolution-live-rollback</c>
/// so an uncertain commit/rollback is never hidden under a generic disconnected error or replayed.
/// </summary>
internal sealed record OdbcTransactionParticipantReceipt(
    nint ConnectionHandle,
    string DatabasePath,
    short CompletionType,
    OdbcTransactionParticipantDisposition Disposition,
    string SqlState,
    int NativeError,
    string Message,
    ResolutionReceipt? IsamReceipt,
    bool HadUnresolvedEffects);

/// <summary>
/// Environment-level receipt aggregating every connected DBC's independent outcome during
/// <c>SQLEndTran(SQL_HANDLE_ENV, ...)</c> (no implicit two-phase commit or fabricated rollback; II-14 §35, <c>T-PLAT-64</c>).
/// </summary>
internal sealed record OdbcEnvironmentEndTranReceipt(
    short CompletionType,
    IReadOnlyList<OdbcTransactionParticipantReceipt> Participants,
    bool AllSucceeded);

/// <summary>
/// Coordinates ODBC 3.8 autocommit/manual-commit transitions and <c>SQLEndTran</c> directly over
/// shared <see cref="TransactionCoordinator"/> (<c>W-05/resolution-live-rollback</c>; II-14 §35; <c>T-PLAT-64</c>).
/// </summary>
internal static class OdbcTransactionManager
{
    /// <summary>
    /// Lazily starts a real <see cref="TransactionCoordinator"/> manual transaction when
    /// <c>SQL_ATTR_AUTOCOMMIT == SQL_AUTOCOMMIT_OFF</c> and the connection is not yet in a transaction.
    /// </summary>
    public static bool EnsureManualTransactionStarted(OdbcConnectionHandle dbc, OdbcHandle diagnosticTarget)
    {
        if (dbc.State == OdbcConnectionState.Unresolved)
        {
            diagnosticTarget.Diagnostics.PostError(
                "HY010",
                0,
                "Function sequence error: connection has an unresolved transaction outcome; do not replay mutations.");
            return false;
        }
        if (dbc.Autocommit != SQL_AUTOCOMMIT_OFF)
        {
            return true;
        }
        if (dbc.State == OdbcConnectionState.InManualTransaction)
        {
            return true;
        }
        if (dbc.Database is not { } db)
        {
            diagnosticTarget.Diagnostics.PostError("08003", 0, "Connection not open.");
            return false;
        }

        if (db.Transactions.BeginTrans(out MutationOpen beginOpen, out string? beginDetail) is { } mutErr)
        {
            diagnosticTarget.Diagnostics.PostError("HY000", mutErr.Number, mutErr.Describe());
            return false;
        }
        if (beginOpen != MutationOpen.None)
        {
            string reason = beginDetail ?? $"NotModelled.Edit.{beginOpen}";
            dbc.LastRefusalReason = reason;
            diagnosticTarget.Diagnostics.PostError("HY000", 0, reason);
            return false;
        }

        dbc.State = OdbcConnectionState.InManualTransaction;
        return true;
    }

    /// <summary>
    /// Handles <c>SQLSetConnectAttrW(SQL_ATTR_AUTOCOMMIT, ...)</c> per ODBC 3.8:
    /// switching <c>OFF -> ON</c> while a manual transaction is active commits that transaction first.
    /// </summary>
    public static short SwitchAutocommit(OdbcConnectionHandle dbc, uint targetAutocommit)
    {
        if (dbc.State == OdbcConnectionState.Unresolved)
        {
            return dbc.Diagnostics.PostError(
                "HY010",
                0,
                "Function sequence error: connection has an unresolved transaction outcome.");
        }
        if (dbc.HasActiveOrUnresolvedOperations)
        {
            return dbc.Diagnostics.PostError(
                "HY010",
                0,
                "Function sequence error: cannot change SQL_ATTR_AUTOCOMMIT while a statement operation is active or unresolved.");
        }

        if (targetAutocommit == dbc.Autocommit)
        {
            return SQL_SUCCESS;
        }

        if (targetAutocommit == SQL_AUTOCOMMIT_ON && dbc.State == OdbcConnectionState.InManualTransaction)
        {
            OdbcTransactionParticipantReceipt receipt = EndConnectionTransaction(dbc, SQL_COMMIT, clearDiagnostics: false);
            if (receipt.Disposition is OdbcTransactionParticipantDisposition.Failed or OdbcTransactionParticipantDisposition.UncertainOutcome)
            {
                // Keep Autocommit OFF when the implicit commit failed or remained uncertain.
                return SQL_ERROR;
            }
        }

        dbc.Autocommit = targetAutocommit;
        return SQL_SUCCESS;
    }

    public static short EndTran(OdbcHandleTable handles, short handleType, nint handle, short completionType)
    {
        if (handleType == SQL_HANDLE_DBC)
        {
            if (!handles.TryGet(SQL_HANDLE_DBC, handle, out OdbcConnectionHandle? dbc) || dbc is null)
            {
                return SQL_INVALID_HANDLE;
            }

            dbc.Diagnostics.Clear();
            dbc.LastRefusalReason = null;

            if (completionType is not (SQL_COMMIT or SQL_ROLLBACK))
            {
                return dbc.Diagnostics.PostError("HY012", 0, $"Invalid transaction operation code {completionType}.");
            }
            if (dbc.State == OdbcConnectionState.Allocated || dbc.Database is null)
            {
                return dbc.Diagnostics.PostError("08003", 0, "Connection not open.");
            }

            OdbcTransactionParticipantReceipt receipt = EndConnectionTransaction(dbc, completionType, clearDiagnostics: false);
            return receipt.Disposition is OdbcTransactionParticipantDisposition.Failed or OdbcTransactionParticipantDisposition.UncertainOutcome
                ? SQL_ERROR
                : SQL_SUCCESS;
        }

        if (handleType == SQL_HANDLE_ENV)
        {
            if (!handles.TryGet(SQL_HANDLE_ENV, handle, out OdbcEnvironmentHandle? env) || env is null)
            {
                return SQL_INVALID_HANDLE;
            }

            env.Diagnostics.Clear();
            env.LastRefusalReason = null;

            if (completionType is not (SQL_COMMIT or SQL_ROLLBACK))
            {
                return env.Diagnostics.PostError("HY012", 0, $"Invalid transaction operation code {completionType}.");
            }

            OdbcConnectionHandle[] connections = env.GetConnectionsSnapshot();
            List<OdbcTransactionParticipantReceipt> receipts = new(connections.Length);
            bool anyFailed = false;

            // II-14 §35 / T-PLAT-64: iterate EVERY connected DBC independently (no implicit 2PC, no fabricated rollback
            // of earlier committed connections when a later connection fails or has an uncertain outcome).
            foreach (OdbcConnectionHandle dbc in connections)
            {
                if (dbc.State == OdbcConnectionState.Allocated || dbc.Database is null)
                {
                    continue;
                }

                OdbcTransactionParticipantReceipt receipt = EndConnectionTransaction(dbc, completionType, clearDiagnostics: true);
                receipts.Add(receipt);

                if (receipt.Disposition is OdbcTransactionParticipantDisposition.Failed or OdbcTransactionParticipantDisposition.UncertainOutcome)
                {
                    anyFailed = true;
                    // Post per-connection summary diagnostic on ENV while preserving full diagnostic on failing DBC.
                    env.Diagnostics.PostError(
                        receipt.SqlState,
                        receipt.NativeError,
                        $"SQLEndTran(ENV) participant 0x{dbc.HandleValue:X} ({Path.GetFileName(receipt.DatabasePath)}) {receipt.Disposition}: {receipt.Message}",
                        connectionName: receipt.DatabasePath);
                }
            }

            env.LastEndTranReceipt = new OdbcEnvironmentEndTranReceipt(completionType, receipts, AllSucceeded: !anyFailed);
            return anyFailed ? SQL_ERROR : SQL_SUCCESS;
        }

        return SQL_INVALID_HANDLE;
    }

    internal static OdbcTransactionParticipantReceipt EndConnectionTransaction(
        OdbcConnectionHandle dbc,
        short completionType,
        bool clearDiagnostics)
    {
        if (clearDiagnostics)
        {
            dbc.Diagnostics.Clear();
            dbc.LastRefusalReason = null;
        }

        OdbcOpenDatabase? db = dbc.Database;
        string dbPath = db?.FullPath ?? string.Empty;

        if (db is null || dbc.State == OdbcConnectionState.Allocated)
        {
            const string msg = "Connection not open.";
            dbc.Diagnostics.PostError("08003", 0, msg);
            return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
                dbc.HandleValue,
                dbPath,
                completionType,
                OdbcTransactionParticipantDisposition.Failed,
                "08003",
                0,
                msg,
                IsamReceipt: null,
                HadUnresolvedEffects: false));
        }

        if (dbc.HasActiveOrUnresolvedOperations)
        {
            const string msg = "Function sequence error: statement operation is active or unresolved on this connection.";
            dbc.Diagnostics.PostError("HY010", 0, msg);
            return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
                dbc.HandleValue,
                dbPath,
                completionType,
                OdbcTransactionParticipantDisposition.Failed,
                "HY010",
                0,
                msg,
                IsamReceipt: null,
                HadUnresolvedEffects: dbc.State == OdbcConnectionState.Unresolved));
        }

        TransactionCoordinator tx = db.Transactions;

        // Already Unresolved: never replay on SQL_COMMIT; on SQL_ROLLBACK drive shared W-05/resolution-live-rollback!
        if (dbc.State == OdbcConnectionState.Unresolved)
        {
            if (completionType == SQL_ROLLBACK && tx.UnresolvedAttempts.Count > 0)
            {
                using OdbcOperationCancellationOwner rbOpOwner = new(dbc.HandleValue, SQL_HANDLE_DBC, dbc.NextOperationIncarnation());
                dbc.ActiveConnectionOperation = rbOpOwner;
                try
                {
                    return ResolveUnresolvedViaLiveRollback(dbc, db, tx, rbOpOwner);
                }
                finally
                {
                    dbc.ActiveConnectionOperation = null;
                }
            }

            string unresolvedMsg = completionType == SQL_COMMIT
                ? "Function sequence error: connection has an unresolved transaction outcome; commit replay is prohibited."
                : "Function sequence error: connection has an unresolved transaction outcome with no recoverable live rollback attempt.";
            dbc.Diagnostics.PostError("HY010", 0, unresolvedMsg);
            return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
                dbc.HandleValue,
                dbPath,
                completionType,
                OdbcTransactionParticipantDisposition.UncertainOutcome,
                "HY010",
                0,
                unresolvedMsg,
                IsamReceipt: dbc.LastTransactionReceipt?.IsamReceipt ?? tx.LastResolutionReceipt,
                HadUnresolvedEffects: true));
        }

        // Connected without an active manual transaction: close open cursors (SQL_CB_CLOSE) and succeed as NoOp.
        if (dbc.State == OdbcConnectionState.Connected || tx.Depth == 0)
        {
            db.ReleaseAllTxnExternalLocks();
            dbc.CloseOpenCursorsForTransactionEnd();
            dbc.State = OdbcConnectionState.Connected;
            return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
                dbc.HandleValue,
                dbPath,
                completionType,
                OdbcTransactionParticipantDisposition.NoOp,
                "00000",
                0,
                string.Empty,
                IsamReceipt: null,
                HadUnresolvedEffects: false));
        }

        // Active manual transaction (InManualTransaction, tx.Depth > 0).
        using OdbcOperationCancellationOwner opOwner = new(dbc.HandleValue, SQL_HANDLE_DBC, dbc.NextOperationIncarnation());
        dbc.ActiveConnectionOperation = opOwner;
        try
        {
            return completionType == SQL_COMMIT
                ? CommitActiveManualTransaction(dbc, db, tx, opOwner)
                : RollbackActiveManualTransaction(dbc, db, tx, opOwner);
        }
        finally
        {
            dbc.ActiveConnectionOperation = null;
        }
    }

    private static OdbcTransactionParticipantReceipt CommitActiveManualTransaction(
        OdbcConnectionHandle dbc,
        OdbcOpenDatabase db,
        TransactionCoordinator tx,
        OdbcOperationCancellationOwner opOwner)
    {
        bool hadSchemaChanges = tx.Depth == 1 && tx.HasSchemaChanges(db.Cache);
        db.RefreshBeforeWrite(allPages: false);

        ResolutionReceipt receipt = tx.ResolveOutermost(forceFlush: false, cancellation: opOwner.Token);
        bool hasUnresolved = tx.UnresolvedAttempts.Count > 0 ||
            receipt.LogicalScopeOutcome is ResolutionLogicalOutcome.Uncertain or ResolutionLogicalOutcome.PartialFailure;

        if (receipt.LogicalScopeOutcome == ResolutionLogicalOutcome.Committed && !hasUnresolved)
        {
            opOwner.SettleCompleted();
            if (tx.Depth == 0)
            {
                db.ReleaseAllTxnExternalLocks();
            }
            dbc.CloseOpenCursorsForTransactionEnd();
            if (hadSchemaChanges && tx.Depth == 0)
            {
                db.OnCommittedSchemaChanges();
            }
            else
            {
                db.InvalidateSqlCache();
            }
            dbc.State = tx.Depth > 0 ? OdbcConnectionState.InManualTransaction : OdbcConnectionState.Connected;
            return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
                dbc.HandleValue,
                db.FullPath,
                SQL_COMMIT,
                OdbcTransactionParticipantDisposition.Committed,
                "00000",
                0,
                string.Empty,
                IsamReceipt: receipt,
                HadUnresolvedEffects: false));
        }

        if (hasUnresolved)
        {
            opOwner.SettleFailed();
            dbc.State = OdbcConnectionState.Unresolved;
            dbc.CloseOpenCursorsForTransactionEnd();
            string msg = receipt.PrimaryError ?? "Transaction outcome uncertain after native write failure.";
            dbc.Diagnostics.PostError(
                "08007",
                0,
                $"Connection failure during transaction commit (ResolutionSerial={receipt.ResolutionSerial}, Outcome={receipt.LogicalScopeOutcome}): {msg}",
                connectionName: db.FullPath);
            return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
                dbc.HandleValue,
                db.FullPath,
                SQL_COMMIT,
                OdbcTransactionParticipantDisposition.UncertainOutcome,
                "08007",
                0,
                msg,
                IsamReceipt: receipt,
                HadUnresolvedEffects: true));
        }

        // Private failure before any native disk effects: preserve honest failure without corrupting disk state.
        if (opOwner.IsCancelRequested)
        {
            opOwner.SettleCanceled();
        }
        else
        {
            opOwner.SettleFailed();
        }
        dbc.State = tx.Depth > 0 ? OdbcConnectionState.InManualTransaction : OdbcConnectionState.Connected;
        string failMsg = receipt.PrimaryError ?? "Transaction commit failed before native publication.";
        string failState = opOwner.IsCancelRequested ? "HY008" : "HY000";
        dbc.Diagnostics.PostError(failState, 0, failMsg, connectionName: db.FullPath);
        return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
            dbc.HandleValue,
            db.FullPath,
            SQL_COMMIT,
            OdbcTransactionParticipantDisposition.Failed,
            failState,
            0,
            failMsg,
            IsamReceipt: receipt,
            HadUnresolvedEffects: false));
    }

    private static OdbcTransactionParticipantReceipt RollbackActiveManualTransaction(
        OdbcConnectionHandle dbc,
        OdbcOpenDatabase db,
        TransactionCoordinator tx,
        OdbcOperationCancellationOwner opOwner)
    {
        ResolutionOutcome outcome = tx.Rollback();
        bool hasUnresolved = tx.UnresolvedAttempts.Count > 0;

        if (outcome.Succeeded && !hasUnresolved)
        {
            opOwner.SettleCompleted();
            if (tx.Depth == 0)
            {
                db.ReleaseAllTxnExternalLocks();
            }
            dbc.CloseOpenCursorsForTransactionEnd();
            db.InvalidateSqlCache();
            dbc.State = tx.Depth > 0 ? OdbcConnectionState.InManualTransaction : OdbcConnectionState.Connected;
            return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
                dbc.HandleValue,
                db.FullPath,
                SQL_ROLLBACK,
                OdbcTransactionParticipantDisposition.RolledBack,
                "00000",
                0,
                string.Empty,
                IsamReceipt: tx.LastRollbackReceipt,
                HadUnresolvedEffects: false));
        }

        opOwner.SettleFailed();
        string msg = outcome.Error?.Describe() ?? outcome.Detail ?? "Transaction rollback failed.";
        int nativeErr = outcome.Error?.Number ?? 0;

        if (hasUnresolved)
        {
            dbc.State = OdbcConnectionState.Unresolved;
            dbc.CloseOpenCursorsForTransactionEnd();
            dbc.Diagnostics.PostError("08007", nativeErr, $"Connection failure during transaction rollback: {msg}", connectionName: db.FullPath);
            return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
                dbc.HandleValue,
                db.FullPath,
                SQL_ROLLBACK,
                OdbcTransactionParticipantDisposition.UncertainOutcome,
                "08007",
                nativeErr,
                msg,
                IsamReceipt: tx.LastRollbackReceipt ?? tx.LastResolutionReceipt,
                HadUnresolvedEffects: true));
        }

        dbc.State = tx.Depth > 0 ? OdbcConnectionState.InManualTransaction : OdbcConnectionState.Connected;
        dbc.Diagnostics.PostError("HY000", nativeErr, msg, connectionName: db.FullPath);
        return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
            dbc.HandleValue,
            db.FullPath,
            SQL_ROLLBACK,
            OdbcTransactionParticipantDisposition.Failed,
            "HY000",
            nativeErr,
            msg,
            IsamReceipt: tx.LastRollbackReceipt,
            HadUnresolvedEffects: false));
    }

    private static OdbcTransactionParticipantReceipt ResolveUnresolvedViaLiveRollback(
        OdbcConnectionHandle dbc,
        OdbcOpenDatabase db,
        TransactionCoordinator tx,
        OdbcOperationCancellationOwner opOwner)
    {
        ResolutionReceipt rbReceipt = tx.ResolveLiveRollback(cancellation: opOwner.Token);
        bool stillUnresolved = tx.UnresolvedAttempts.Count > 0 ||
            rbReceipt.LogicalScopeOutcome != ResolutionLogicalOutcome.RolledBack;

        if (!stillUnresolved)
        {
            opOwner.SettleCompleted();
            if (tx.Depth == 0)
            {
                db.ReleaseAllTxnExternalLocks();
            }
            dbc.CloseOpenCursorsForTransactionEnd();
            db.InvalidateSqlCache();
            dbc.State = tx.Depth > 0 ? OdbcConnectionState.InManualTransaction : OdbcConnectionState.Connected;
            return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
                dbc.HandleValue,
                db.FullPath,
                SQL_ROLLBACK,
                OdbcTransactionParticipantDisposition.RolledBack,
                "00000",
                0,
                string.Empty,
                IsamReceipt: rbReceipt,
                HadUnresolvedEffects: false));
        }

        // Remains unresolved: retain Unresolved state and exact rollback receipt.
        opOwner.SettleFailed();
        dbc.State = OdbcConnectionState.Unresolved;
        string msg = rbReceipt.PrimaryError ?? "Live rollback of unresolved transaction failed or remained uncertain.";
        dbc.Diagnostics.PostError(
            "08007",
            0,
            $"Live rollback failed (ResolutionSerial={rbReceipt.ResolutionSerial}, Outcome={rbReceipt.LogicalScopeOutcome}): {msg}",
            connectionName: db.FullPath);
        return RecordReceipt(dbc, new OdbcTransactionParticipantReceipt(
            dbc.HandleValue,
            db.FullPath,
            SQL_ROLLBACK,
            OdbcTransactionParticipantDisposition.UncertainOutcome,
            "08007",
            0,
            msg,
            IsamReceipt: rbReceipt,
            HadUnresolvedEffects: true));
    }

    private static OdbcTransactionParticipantReceipt RecordReceipt(
        OdbcConnectionHandle dbc,
        OdbcTransactionParticipantReceipt receipt)
    {
        dbc.LastTransactionReceipt = receipt;
        return receipt;
    }
}
