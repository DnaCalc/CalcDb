using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com;

/// <summary>
/// Shared external companion-lock enforcement for OLE DB (<c>OleDbCommand.cs</c>) and ODBC
/// (<c>OdbcStatementExecution.cs</c>) SQL DML (<c>INSERT</c>/<c>UPDATE</c>/<c>DELETE</c>/<c>SELECT ... INTO</c>) and
/// DDL (<c>CREATE</c>/<c>ALTER</c>/<c>DROP</c>) execution paths (Wave 207 Track 1 follow-up to Wave 206
/// <c>BUG-PEER-LOCK-ADMISSION</c>; mirrors DAO <c>DatabaseSql.cs</c> and ADO <c>Connection.cs</c>).
/// </summary>
internal static class ExternalSqlLockGuard
{
    private const string RecordLockedMessage = "Could not update; currently locked.";

    private static string RecordLockedByUser(string user, string machine) =>
        $"Could not update; currently locked by user '{user}' on machine '{machine}'.";

    private static string TableExclusivelyLockedByUser(string table, string user, string machine) =>
        $"Table '{table}' is exclusively locked by user '{user}' on machine '{machine}'.";

    /// <summary>
    /// Acquire exclusive external table locks across all local tables targeted by a DDL statement in ascending
    /// <c>tableDefPage</c> order. Releases any partial acquisitions before returning <see langword="false"/>.
    /// </summary>
    public static bool TryAcquireForDdl(
        ComDatabaseSession session,
        string sql,
        DdlStatement? parsedDdl,
        LockWaitPolicy waitPolicy,
        out List<ulong>? acquiredTableDefPages,
        out SqlFailure? failure,
        Action? onCatalogReloaded = null)
    {
        acquiredTableDefPages = null;
        failure = null;

        if (session.ReadOnly || session.Exclusive)
        {
            return true;
        }
        if (!session.HasExternalLockFile)
        {
            failure = SqlFailure.Ace(SqlPhase.Bind, 3262, "Could not lock table; companion lock file is not active.");
            return false;
        }

        // Gate 4 Finding #2: refresh external OS writes and catalog BEFORE resolving DDL target tableDefPages
        // so tables created or recreated by peer processes are locked at their current TableDef page.
        if (session.RefreshIfExternalOsWrite())
        {
            _ = session.ReloadCatalogFromCache(_ => false, onCatalogReloaded);
        }
        session.RefreshBeforeWrite(allPages: false);

        DdlStatement? stmt = parsedDdl;
        if (stmt is null && DdlParser.IsDdlLeadingKeyword(sql))
        {
            stmt = DdlParser.Parse(sql, out _, allowAdoCheck: true);
        }
        if (stmt is null)
        {
            return true;
        }

        var targets = new SortedDictionary<ulong, string>();
        foreach (string targetTable in ExtractDdlTargetTables(stmt))
        {
            CatalogEntry? entry = session.Catalog.LocalTables(session.Format)
                .FirstOrDefault(e => string.Equals(e.Name, targetTable, StringComparison.OrdinalIgnoreCase));
            if (entry is null || entry.Id <= 0)
            {
                continue;
            }
            ulong tableDefPage = (ulong)(uint)entry.Id;
            targets.TryAdd(tableDefPage, entry.Name);
        }

        if (targets.Count == 0)
        {
            return true;
        }

        List<ulong> held = new(targets.Count);
        foreach ((ulong tableDefPage, string tableName) in targets)
        {
            if (!session.TryAcquireExternalTableExclusiveLock(
                    tableDefPage,
                    waitPolicy,
                    out bool acquiredLock,
                    out string holderUser,
                    out string holderMachine))
            {
                ReleaseDdlLocks(session, held);
                failure = string.Equals(holderUser, "Admin", StringComparison.Ordinal)
                    ? SqlFailure.Ace(SqlPhase.Bind, 3211, SqlMessages.TableInUse(tableName))
                    : SqlFailure.Ace(SqlPhase.Bind, 3262, SqlMessages.TableLockedByUser(tableName, holderUser, holderMachine));
                return false;
            }
            if (acquiredLock)
            {
                held.Add(tableDefPage);
            }
            session.RefreshTableBeforeWrite(tableName);
        }

        if (held.Count > 0)
        {
            acquiredTableDefPages = held;
        }
        return true;
    }

    public static void ReleaseDdlLocks(ComDatabaseSession session, List<ulong>? acquiredTableDefPages)
    {
        if (acquiredTableDefPages is null)
        {
            return;
        }
        for (int i = acquiredTableDefPages.Count - 1; i >= 0; i--)
        {
            session.ReleaseExternalTableExclusiveLock(acquiredTableDefPages[i]);
        }
    }

    /// <summary>
    /// Probe external table locks (target write-intent/exclusive and source read/exclusive) and acquire exclusive
    /// companion page write locks on affected local data pages before running a DML <see cref="BoundAction"/>.
    /// </summary>
    public static bool TryAcquireForAction(
        ComDatabaseSession session,
        ComSqlDatabase sqlDb,
        BoundAction plan,
        IReadOnlyList<NativeVariant?>? parameters,
        PrivateOverlay? overlay,
        LockWaitPolicy waitPolicy,
        out List<ulong>? acquiredPages,
        out SqlFailure? failure)
    {
        acquiredPages = null;
        failure = null;

        if (session.ReadOnly || session.Exclusive)
        {
            return true;
        }
        if (!session.HasExternalLockFile)
        {
            failure = SqlFailure.Ace(SqlPhase.Bind, 3262, "Could not lock table; companion lock file is not active.");
            return false;
        }

        // Step 1: Probe target table write-intent & exclusive locks (blocks on peer dbDenyWrite / dbDenyRead / DDL exclusive).
        if (plan.TargetTable is { FirstPage: > 0 } targetTable
            && !sqlDb.IsLinkedTargetTable(targetTable)
            && !session.TryProbeExternalTableForWrite(
                targetTable.FirstPage,
                waitPolicy,
                out ExternalTableLockConflict conflict,
                out string holderUser,
                out string holderMachine))
        {
            failure = conflict == ExternalTableLockConflict.Exclusive
                ? SqlFailure.Ace(SqlPhase.Bind, 3261, TableExclusivelyLockedByUser(plan.TargetName, holderUser, holderMachine))
                : SqlFailure.Ace(SqlPhase.Bind, 3262, SqlMessages.TableLockedByUser(plan.TargetName, holderUser, holderMachine));
            return false;
        }

        // Step 2: Probe any source SELECT or joined UPDATE tables for peer exclusive DDL/dbDenyRead locks
        // (Gate 4 Finding #6: cover plan.UpdateSelect.Sources as well as plan.SourceSelect.Sources).
        if (!TryProbeSelectSourcesNotExclusivelyLocked(session, sqlDb, plan.SourceSelect, skipTargetPage: 0UL, waitPolicy, out failure)
            || !TryProbeSelectSourcesNotExclusivelyLocked(session, sqlDb, plan.UpdateSelect, skipTargetPage: plan.TargetTable?.FirstPage ?? 0UL, waitPolicy, out failure))
        {
            return false;
        }

        // Step 3: Collect and lock affected local target data pages in ascending order.
        if (plan.TargetTable is not { FirstPage: > 0 } target || sqlDb.IsLinkedTargetTable(target))
        {
            return true;
        }

        session.RefreshIfExternalOsWrite();

        HashSet<ulong> targetPages = [];
        if (plan.Kind is ActionKind.Update or ActionKind.Delete)
        {
            bool mustLockAllOwnedPages = plan.UpdateSelect is not null
                || (plan.Parameters.Count > 0 && (parameters is null || parameters.Count < plan.Parameters.Count));

            if (!mustLockAllOwnedPages)
            {
                using TableCursor? cursor = sqlDb.OpenCursor(target, out _);
                if (cursor is not null)
                {
                    ActionPredicateRow? rowAdapter = plan.Where is not null
                        ? new ActionPredicateRow(cursor, parameters)
                        : null;
                    using ExpressionEvaluator? whereEval = plan.Where?.CreateEvaluator();
                    for (MoveOutcome step = cursor.MoveFirst(); step == MoveOutcome.Moved; step = cursor.MoveNext())
                    {
                        if (whereEval is not null)
                        {
                            RowTest verdict = whereEval.Test(rowAdapter!);
                            if (verdict == RowTest.Failed || rowAdapter!.AccessedUnsupportedSlot)
                            {
                                // Gate 4 Finding #6: if WHERE hits a subquery slot or fails evaluation,
                                // fall back to locking all owned data pages rather than skipping locks.
                                mustLockAllOwnedPages = true;
                                break;
                            }
                            if (verdict == RowTest.NoMatch)
                            {
                                continue;
                            }
                        }
                        if (cursor.CurrentRow is { } current)
                        {
                            targetPages.Add(current.Page);
                        }
                    }
                }
            }

            if (mustLockAllOwnedPages && target.OwnedMap.Page != 0)
            {
                ulong extent = overlay is null ? session.PageCount : PageAllocator.ExtentOf(session.Cache, session.PageCount, overlay);
                if (UsageMaps.Pages(new PageSource(session.Cache, overlay), session.Format, target.OwnedMap, extent, out _) is { Count: > 0 } ownedPages)
                {
                    foreach (uint p in ownedPages)
                    {
                        if (p != 0)
                        {
                            targetPages.Add(p);
                        }
                    }
                }
            }
        }
        else if (plan.Kind is ActionKind.InsertValues or ActionKind.InsertSelect)
        {
            if (session.TryFindFirstFreeDataPage(target, overlay, out ulong appendPage))
            {
                targetPages.Add(appendPage);
            }
        }

        if (targetPages.Count == 0)
        {
            return true;
        }

        List<ulong> sortedPages = [.. targetPages];
        sortedPages.Sort();
        List<ulong> held = new(sortedPages.Count);
        foreach (ulong page in sortedPages)
        {
            if (!session.TryAcquireExternalPageLock(
                    page,
                    waitPolicy,
                    out string pageHolderUser,
                    out string pageHolderMachine,
                    out ExternalPageLockConflict pageConflict))
            {
                ReleasePageLocks(session, held);
                failure = pageConflict == ExternalPageLockConflict.RowLocked
                    ? SqlFailure.Ace(SqlPhase.Execute, 3218, RecordLockedMessage)
                    : SqlFailure.Ace(SqlPhase.Execute, 3260, RecordLockedByUser(pageHolderUser, pageHolderMachine));
                return false;
            }
            held.Add(page);
        }

        ulong[] refreshTargets = new ulong[held.Count + 1];
        refreshTargets[0] = 0UL;
        for (int i = 0; i < held.Count; i++)
        {
            refreshTargets[i + 1] = held[i];
        }
        try
        {
            session.RefreshExternallyModifiedPages(refreshTargets);
        }
        catch
        {
            ReleasePageLocks(session, held);
            throw;
        }

        acquiredPages = held;
        return true;
    }

    /// <summary>
    /// Acquire external DDL or DML locks for an un-prepared/ad-hoc SQL statement (e.g. <c>SELECT ... INTO</c> fallback).
    /// </summary>
    public static bool TryAcquireForAdhocSql(
        ComDatabaseSession session,
        ComSqlDatabase sqlDb,
        string sql,
        IReadOnlyList<NativeVariant?>? parameters,
        PrivateOverlay? overlay,
        LockWaitPolicy waitPolicy,
        out List<ulong>? acquiredDdlPages,
        out List<ulong>? acquiredDataPages,
        out SqlFailure? failure,
        Action? onCatalogReloaded = null)
    {
        acquiredDdlPages = null;
        acquiredDataPages = null;
        failure = null;

        if (session.ReadOnly || session.Exclusive)
        {
            return true;
        }

        string trimmed = sql.Trim();
        if (DdlParser.IsDdlLeadingKeyword(trimmed))
        {
            return TryAcquireForDdl(session, trimmed, parsedDdl: null, waitPolicy, out acquiredDdlPages, out failure, onCatalogReloaded);
        }

        if (ActionParser.IsAction(trimmed))
        {
            using BoundAction? plan = BoundAction.Prepare(sql, sqlDb, out _);
            if (plan is not null)
            {
                return TryAcquireForAction(session, sqlDb, plan, parameters, overlay, waitPolicy, out acquiredDataPages, out failure);
            }
        }

        return true;
    }

    private static bool TryProbeSelectSourcesNotExclusivelyLocked(
        ComDatabaseSession session,
        ComSqlDatabase sqlDb,
        BoundSelect? select,
        ulong skipTargetPage,
        LockWaitPolicy waitPolicy,
        out SqlFailure? failure)
    {
        failure = null;
        if (select is null)
        {
            return true;
        }
        foreach (SourceSlot slot in select.Sources)
        {
            if (slot.Table is { FirstPage: > 0 } srcTbl
                && srcTbl.FirstPage != skipTargetPage
                && !sqlDb.IsLinkedTargetTable(srcTbl)
                && !session.TryProbeExternalTableNotExclusivelyLocked(
                    srcTbl.FirstPage,
                    waitPolicy,
                    out string srcUser,
                    out string srcMachine))
            {
                failure = SqlFailure.Ace(SqlPhase.Bind, 3261, TableExclusivelyLockedByUser(slot.TableName, srcUser, srcMachine));
                return false;
            }
        }
        return true;
    }

    public static void ReleasePageLocks(ComDatabaseSession session, List<ulong>? acquiredPages)
    {
        if (acquiredPages is null)
        {
            return;
        }
        for (int i = acquiredPages.Count - 1; i >= 0; i--)
        {
            session.ReleaseExternalPageLock(acquiredPages[i]);
        }
    }

    private static IEnumerable<string> ExtractDdlTargetTables(DdlStatement statement)
    {
        switch (statement)
        {
            case CreateTableStatement create:
                foreach (DdlColumnDef col in create.Columns)
                {
                    foreach (DdlColumnConstraint cc in col.Constraints)
                    {
                        if (cc.Kind == DdlConstraintKind.ForeignKey && cc.RefTable is { } refTable)
                        {
                            yield return refTable;
                        }
                    }
                }
                foreach (DdlTableConstraint tc in create.TableConstraints)
                {
                    if (tc.Kind == DdlConstraintKind.ForeignKey && tc.RefTable is { } refTable)
                    {
                        yield return refTable;
                    }
                }
                break;
            case DropTableStatement drop:
                foreach (string table in drop.TableNames)
                {
                    yield return table;
                }
                break;
            case CreateIndexStatement index:
                yield return index.TableName;
                break;
            case DropIndexStatement index:
                yield return index.TableName;
                break;
            case AlterTableStatement alter:
                yield return alter.TableName;
                switch (alter.Action)
                {
                    case AddConstraintAlterAction { Constraint: { Kind: DdlConstraintKind.ForeignKey, RefTable: { } refTable } }:
                        yield return refTable;
                        break;
                    case AddColumnsAlterAction addCols:
                        foreach (DdlColumnDef col in addCols.Columns)
                        {
                            foreach (DdlColumnConstraint cc in col.Constraints)
                            {
                                if (cc.Kind == DdlConstraintKind.ForeignKey && cc.RefTable is { } colRefTable)
                                {
                                    yield return colRefTable;
                                }
                            }
                        }
                        break;
                }
                break;
        }
    }

    private sealed class ActionPredicateRow(IRecordCursor reader, IReadOnlyList<NativeVariant?>? parameters) : IExpressionRow
    {
        private const int ParameterSlot0 = 1 << 20; // Matches CalcDb.Sql.BoundSelect.ParameterSlot0.

        public bool AccessedUnsupportedSlot { get; private set; }

        public IRecordCursor? Source(int source) => source == 0 ? reader : null;

        public NativeVariant Slot(int slot)
        {
            if (slot < ParameterSlot0)
            {
                AccessedUnsupportedSlot = true;
                return default;
            }
            int index = slot - ParameterSlot0;
            if (parameters is not null && (uint)index < (uint)parameters.Count && parameters[index] is { } value)
            {
                return value;
            }
            AccessedUnsupportedSlot = true;
            return default;
        }
    }
}
