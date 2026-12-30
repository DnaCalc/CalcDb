using CalcDb.Com.Com;
using CalcDb.Foundation;

namespace CalcDb.Com.Ado;

/// <summary>
/// Client-batch editing, <c>UpdateBatch</c>, <c>CancelBatch</c>, <c>Resync</c>, <c>MarshalOptions</c>, and
/// <see cref="ClientBatchRowSource"/> position/session synchronization helpers for <see cref="RecordsetObject"/>
/// (W-09/edit-client-batch, II-12).
/// </summary>
internal sealed unsafe partial class RecordsetObject
{
    /// <summary>
    /// Synchronizes a <see cref="ClientBatchRowSource"/> view against its shared <see cref="ClientRowBuffer"/>
    /// and re-anchors <see cref="_position"/>, <see cref="_bof"/>, and <see cref="_eof"/> onto the active row
    /// whenever <see cref="ClientRowBuffer.Version"/> changes (sibling <c>Clone</c> mutations, <c>CancelBatch</c>,
    /// <c>UpdateBatch</c>, or <c>Resync</c>) (BUG-CRB-040; W-09/edit-client-batch).
    /// </summary>
    private void SyncClientBatchPosition(ClientRow? preferredRow = null, bool resetFromEmptyOnReappear = false)
    {
        if (_rows is not ClientBatchRowSource cb)
        {
            return;
        }
        cb.EnsureViewSynced();
        if (preferredRow is null && !resetFromEmptyOnReappear && _syncedClientBatchVersion == cb.Buffer.Version)
        {
            return;
        }
        _syncedClientBatchVersion = cb.Buffer.Version;

        ClientRow? restoredFromDeleted = null;
        if (cb.IsDeletedCurrent)
        {
            if (cb.ActiveRow is { State: not (ClientRowState.Deleted or ClientRowState.Purged) } restored)
            {
                // Sibling Clone resurrected our deleted current row (e.g., via CancelBatch): clear deleted-current
                // state and re-anchor onto the live restored row.
                cb.ClearTransientRowState();
                restoredFromDeleted = restored;
            }
            else
            {
                int clamped = Math.Clamp(cb.DeletedSlotIndex, 0, cb.View.Count);
                cb.ClampDeletedSlotIndex(clamped);
                _position = clamped;
                return;
            }
        }
        if (cb.NoCurrentAfterCancelAdd)
        {
            return;
        }
        if (cb.View.Count == 0)
        {
            _bof = true;
            _eof = true;
            _position = 0;
            return;
        }

        if ((_bof || _eof) && restoredFromDeleted is null)
        {
            if (resetFromEmptyOnReappear)
            {
                _bof = false;
                _eof = false;
                _position = 0;
                cb.TrySeek(0, out _);
            }
            else if (_eof && !_bof)
            {
                _position = cb.View.Count;
            }
            else if (_bof && !_eof)
            {
                _position = -1;
            }
            return;
        }

        ClientRow? anchor = preferredRow ?? restoredFromDeleted ?? cb.CurrentRow;
        if (anchor is not null)
        {
            int idx = cb.IndexOfRow(anchor);
            if (idx >= 0)
            {
                _position = idx;
                _bof = false;
                _eof = false;
                cb.TrySeek(idx, out _);
                return;
            }
            // r-ado-1b/view-filter-addnew #47: off-view current row under string Filter stays current with AbsolutePosition=-1
            // while the row itself is still alive.
            if (_position < 0 && anchor.State is not (ClientRowState.Deleted or ClientRowState.Purged))
            {
                return;
            }
            // Sibling Clone deleted or purged our current row: retain deleted-row handle semantics with an
            // accurate resume slot so subsequent MoveNext/MovePrevious neither skip nor repeat surviving rows.
            if (preferredRow is null && anchor.State is ClientRowState.Deleted or ClientRowState.Purged)
            {
                int slot = cb.EstimateResumeSlot(anchor, _position);
                cb.SetDeletedCurrent(anchor, slot);
                _position = slot;
                return;
            }
        }

        _position = _position < 0 || _position >= cb.View.Count ? 0 : _position;
        _bof = false;
        _eof = false;
        cb.TrySeek(_position, out _);
    }

    private CallResult ClientAddNew(ClientBatchRowSource cb, ReadOnlySpan<nint> args)
    {
        nint fieldArg = args.Length > 0 ? args[0] : 0;
        nint valueArg = args.Length > 1 ? args[1] : 0;
        bool fieldMissing = IsMissingArg(fieldArg);
        bool valueMissing = IsMissingArg(valueArg);
        if (fieldMissing != valueMissing)
        {
            return FailAdo(AdoErrors.ArgumentsWrongType);
        }
        if (!fieldMissing && (IsArrayArg(fieldArg) || IsArrayArg(valueArg)))
        {
            return NotImplemented("Recordset.AddNew with array FieldList/Values arguments (belongs to a later stretch)");
        }

        int targetOrdinal = -1;
        if (!fieldMissing && !TryResolveFieldOrdinal(fieldArg, allowEmptyAsItemNotFound: false, out targetOrdinal, out Failure? fieldRefusal))
        {
            return fieldRefusal is not null ? CallResult.Fail(fieldRefusal) : FailAdo(AdoErrors.ItemNotFound);
        }

        // Implicitly accept any prior unposted local edit on (3,3,4) or flush on (3,3,3).
        if (FlushPendingEdit(out _) is { } flushErr)
        {
            return flushErr;
        }

        EnsureInitialPositionRealized();
        SyncClientBatchPosition();
        _posBeforeAddNew = _position;
        _bofBeforeAddNew = _bof;
        _eofBeforeAddNew = _eof;

        AdoEvents.WillMove(_events, AdoEventReason.Move, AdoEventStatus.Ok, this);
        AdoEvents.WillChangeRecord(_events, AdoEventReason.AddNew, 1, this);
        cb.HasMutated = true;
        ClientRow newRow = cb.Buffer.AddNewRow();
        _position = cb.AppendAddedRowToView(newRow);
        _syncedClientBatchVersion = cb.Buffer.Version;
        ResetChunkState();
        _bof = false;
        _eof = false;
        _bothBofEofAfterForwardMove = false;
        _pendingForwardGetRowsZeroBackwards = false;
        _suspendedAfterForwardMoveLast = false;
        AdoEvents.RecordChangeComplete(_events, AdoEventReason.AddNew, 1, null, AdoEventStatus.Ok, this);
        AdoEvents.MoveComplete(_events, AdoEventReason.Move, null, AdoEventStatus.Ok, this);

        if (fieldMissing)
        {
            return CallResult.Nothing;
        }

        TryRefreshClientBufferBinding(cb);
        if (!cb.Buffer.TryStageFieldPut(newRow, targetOrdinal, valueArg, Decl.Iid, out MappedProviderError? putErr, out Failure? putRefusal))
        {
            cb.Buffer.CancelRow(newRow);
            cb.ClearTransientRowState();
            cb.EnsureViewSynced();
            _syncedClientBatchVersion = cb.Buffer.Version;
            RestorePreAddNewPosition();
            if (putErr is { } pe)
            {
                ReportProviderError(pe);
                return CallResult.Fail(pe.ComFailure);
            }
            return CallResult.Fail(putRefusal!);
        }
        CallResult updRes = ClientUpdate(cb, ReadOnlySpan<nint>.Empty);
        if (updRes.Failure is not null && !cb.IsBatchOptimistic)
        {
            cb.Buffer.CancelRow(newRow);
            cb.ClearTransientRowState();
            cb.EnsureViewSynced();
            _syncedClientBatchVersion = cb.Buffer.Version;
            RestorePreAddNewPosition();
        }
        return updRes;
    }

    private CallResult ClientUpdate(ClientBatchRowSource cb, ReadOnlySpan<nint> args)
    {
        SyncClientBatchPosition();
        nint fieldArg = args.Length > 0 ? args[0] : 0;
        nint valueArg = args.Length > 1 ? args[1] : 0;
        bool fieldMissing = IsMissingArg(fieldArg);
        bool valueMissing = IsMissingArg(valueArg);
        if (fieldMissing != valueMissing)
        {
            return FailAdo(AdoErrors.ArgumentsWrongType);
        }
        if (!fieldMissing && (IsArrayArg(fieldArg) || IsArrayArg(valueArg)))
        {
            return NotImplemented("Recordset.Update with array Fields/Values arguments (belongs to a later stretch)");
        }

        EnsureInitialPositionRealized();
        if (!fieldMissing)
        {
            if (!TryResolveFieldOrdinal(fieldArg, allowEmptyAsItemNotFound: true, out int ordinal, out Failure? fieldRefusal))
            {
                return fieldRefusal is not null ? CallResult.Fail(fieldRefusal) : FailAdo(AdoErrors.ItemNotFound);
            }
            if (cb.ActiveRow is not { } targetRow || (_bof || _eof))
            {
                return FailAdo(AdoErrors.NoCurrentRecord);
            }
            TryRefreshClientBufferBinding(cb);
            if (!cb.Buffer.TryStageFieldPut(targetRow, ordinal, valueArg, Decl.Iid, out MappedProviderError? putErr, out Failure? putRefusal))
            {
                if (putErr is { } pe)
                {
                    ReportProviderError(pe);
                    return CallResult.Fail(pe.ComFailure);
                }
                return CallResult.Fail(putRefusal!);
            }
        }

        if (cb.ActiveRow is not { } row || row.State == ClientRowState.Purged || (!cb.IsDeletedCurrent && (_bof || _eof)))
        {
            return fieldMissing ? CallResult.Nothing : FailAdo(AdoErrors.NoCurrentRecord);
        }

        if (cb.IsBatchOptimistic)
        {
            // r-q48-ado-batch-edits/client-deferred-vs-immediate-accdb, r-q48-ado-batch-edits/client-deferred-vs-immediate-mdb,
            // r-q48-ado-batch-edits/client-addnew-channels-status-accdb, r-q48-ado-batch-edits/batch-filter-sort-find-edits-accdb,
            // r-ado-1b/view-filter-addnew: local Update on (3,3,4) writes 0 B, keeps EditMode=1/2 & Status=2/1,
            // re-evaluates string Filter (off-view non-matching row stays current with AbsolutePosition=-1),
            // and repositions immediately when Sort is active.
            row.HasUnpostedPut = false;
            row.HasUnpostedAdd = false;
            if (_filterExpr is not null)
            {
                if (!cb.RebuildView(_filterGroup, _filterExpr, _sortSpec, null, out Failure? filtFail))
                {
                    return CallResult.Fail(filtFail!);
                }
                int idx = cb.IndexOfRow(row);
                if (idx >= 0)
                {
                    _position = idx;
                    _bof = false;
                    _eof = false;
                }
                else
                {
                    cb.SetOffViewCurrent(row);
                    _position = -1;
                    _bof = false;
                    _eof = false;
                }
                _syncedClientBatchVersion = cb.Buffer.Version;
                return CallResult.Nothing;
            }
            if (_sortSpec is not null && _sortSpec.Keys.Length > 0)
            {
                int newIdx = cb.ReSortKeepingCurrent(_sortSpec, out Failure? sortFail);
                if (sortFail is not null)
                {
                    return CallResult.Fail(sortFail);
                }
                if (newIdx >= 0)
                {
                    _position = newIdx;
                }
            }
            _syncedClientBatchVersion = cb.Buffer.Version;
            return CallResult.Nothing;
        }

        // Client (3,3,3) immediate optimistic: flush immediately to the database (Status -> 0, EditMode -> 0).
        cb.HasMutated = true;
        if (!row.IsPending)
        {
            return CallResult.Nothing;
        }
        if (TryEnsureClientBufferBoundForWrite(cb, out _) is { } updBindFail)
        {
            return updBindFail;
        }
        AdoEvents.WillChangeRecord(_events, AdoEventReason.Update, 1, this);
        BatchRowOutcome outcome = cb.Buffer.FlushImmediateRow(row, CurrentUpdateCriteria, CurrentUpdateResync);
        if (!outcome.Succeeded)
        {
            if (outcome.ProviderError is { } pe)
            {
                ReportProviderError(pe);
                AdoEvents.RecordChangeComplete(_events, AdoEventReason.Update, 1, _activeConnection?.FirstErrorObject, AdoEventStatus.ErrorsOccurred, this);
                return CallResult.Fail(pe.ComFailure);
            }
            return CallResult.Fail(outcome.Refusal!);
        }
        if (_sortSpec is not null && _sortSpec.Keys.Length > 0)
        {
            int newIdx = cb.ReSortKeepingCurrent(_sortSpec, out Failure? sortFail);
            if (sortFail is not null)
            {
                return CallResult.Fail(sortFail);
            }
            if (newIdx >= 0)
            {
                _position = newIdx;
            }
        }
        _syncedClientBatchVersion = cb.Buffer.Version;
        ClearConnectionErrors();
        AdoEvents.RecordChangeComplete(_events, AdoEventReason.Update, 1, null, AdoEventStatus.Ok, this);
        return CallResult.Nothing;
    }

    private CallResult ClientCancelUpdate(ClientBatchRowSource cb)
    {
        SyncClientBatchPosition();
        EnsureInitialPositionRealized();
        if (_bof || _eof || cb.NoCurrentAfterCancelAdd || cb.ActiveRow is not { } row)
        {
            // r-ado-1b/batch-cancel #35: CancelUpdate at EOF fails 0x800A0BCD.
            return FailAdo(AdoErrors.NoCurrentRecord);
        }
        bool wasNew = row.State == ClientRowState.New;
        bool wasModified = row.State == ClientRowState.Modified;
        if (wasNew)
        {
            AdoEvents.WillChangeRecord(_events, AdoEventReason.UndoAddNew, 1, this);
            cb.Buffer.CancelRow(row);
            cb.SetNoCurrentAfterCancelAdd();
            _syncedClientBatchVersion = cb.Buffer.Version;
            AdoEvents.RecordChangeComplete(_events, AdoEventReason.UndoAddNew, 1, null, AdoEventStatus.Ok, this);
        }
        else if (wasModified)
        {
            AdoEvents.WillChangeRecord(_events, AdoEventReason.UndoUpdate, 1, this);
            cb.Buffer.CancelRow(row);
            if (_sortSpec is not null && _sortSpec.Keys.Length > 0)
            {
                int newIdx = cb.ReSortKeepingCurrent(_sortSpec, out _);
                if (newIdx >= 0)
                {
                    _position = newIdx;
                }
            }
            _syncedClientBatchVersion = cb.Buffer.Version;
            AdoEvents.RecordChangeComplete(_events, AdoEventReason.UndoUpdate, 1, null, AdoEventStatus.Ok, this);
        }
        else
        {
            cb.Buffer.CancelRow(row);
            _syncedClientBatchVersion = cb.Buffer.Version;
        }
        return CallResult.Nothing;
    }

    private CallResult ClientDelete(ClientBatchRowSource cb, ReadOnlySpan<nint> args)
    {
        SyncClientBatchPosition();
        int affect = 1;
        if (args.Length > 0 && args[0] != 0 && !TypedCall.IsMissing(Args.Cell(args[0])))
        {
            if (AdoArgs.Int32(args[0]) is not int parsed)
            {
                return FailAdo(AdoErrors.ArgumentsWrongType);
            }
            affect = parsed;
        }
        if (affect is 2 or 3)
        {
            // r-q48-ado-batch-edits/batch-delete-scopes-accdb, r-q48-ado-batch-edits/batch-delete-scopes-mdb: Delete(2) (any filter) and Delete(3) fail 0x800A0C93.
            return FailAdo(AdoErrors.NotAllowedInContext);
        }
        if (affect != 1)
        {
            // r-q48-ado-batch-edits/batch-delete-scopes-accdb, r-q48-ado-batch-edits/batch-delete-scopes-mdb: Delete(99) fails 0x800A0BB9.
            return FailAdo(AdoErrors.ArgumentsWrongType);
        }

        EnsureInitialPositionRealized();
        if (_bof || _eof || cb.NoCurrentAfterCancelAdd || cb.IsDeletedCurrent || cb.ActiveRow is not { } row || row.State is ClientRowState.Deleted or ClientRowState.Purged)
        {
            return FailAdo(AdoErrors.NoCurrentRecord);
        }

        if (_events.HasSinks)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoClientDeleteEvents",
                "Client Recordset.Delete with RecordsetEvents sink is not recorded"));
        }

        cb.HasMutated = true;
        int slotIndex = _position;
        if (cb.IsBatchOptimistic)
        {
            cb.Buffer.StageDelete(row);
            cb.SetDeletedCurrent(row, slotIndex);
            _position = cb.DeletedSlotIndex;
            _syncedClientBatchVersion = cb.Buffer.Version;
            return CallResult.Nothing;
        }

        // Client (3,3,3) immediate optimistic: delete immediately from the database (Status -> 262144).
        if (row.State == ClientRowState.New)
        {
            cb.Buffer.StageDelete(row);
            cb.SetDeletedCurrent(row, slotIndex);
            _position = cb.DeletedSlotIndex;
            _syncedClientBatchVersion = cb.Buffer.Version;
            ClearConnectionErrors();
            return CallResult.Nothing;
        }

        if (TryEnsureClientBufferBoundForWrite(cb, out _) is { } delBindFail)
        {
            return delBindFail;
        }
        ClientRowState prevState = row.State;
        row.State = ClientRowState.Deleted;
        BatchRowOutcome outcome = cb.Buffer.FlushImmediateRow(row, CurrentUpdateCriteria, CurrentUpdateResync);
        if (!outcome.Succeeded)
        {
            row.State = prevState;
            if (outcome.ProviderError is { } pe)
            {
                ReportProviderError(pe);
                return CallResult.Fail(pe.ComFailure);
            }
            return CallResult.Fail(outcome.Refusal!);
        }
        cb.SetDeletedCurrent(row, slotIndex);
        _position = cb.DeletedSlotIndex;
        _syncedClientBatchVersion = cb.Buffer.Version;
        ClearConnectionErrors();
        return CallResult.Nothing;
    }

    private CallResult UpdateBatch(ReadOnlySpan<nint> args)
    {
        if (!IsOpen)
        {
            return FailAdo(AdoErrors.ObjectClosed);
        }
        bool affectOmitted = IsMissingArg(args.Length == 0 ? 0 : args[0]);
        int affect = 3; // adAffectAll default (r-q48-ado-batch-edits/batch-update-scopes-args-accdb)
        if (!affectOmitted)
        {
            if (AdoArgs.Int32(args[0]) is not int parsed)
            {
                return FailAdo(AdoErrors.ArgumentsWrongType);
            }
            affect = parsed;
        }
        if (_effectiveLockType == 1)
        {
            // r-q48-ado-batch-edits/batch-update-scopes-args-accdb #122, #155;
            // evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 call 204:
            // read-only ACCDB (3,3,1) and (2,3,1) with omitted/AffectCurrent(1)/AffectAll(3) fail 0x800A0CB3.
            if (!_isMdb && affect is 1 or 3 && ((_effectiveCursorLocation == 3 && _effectiveCursorType == 3) || (_effectiveCursorLocation == 2 && _effectiveCursorType == 3)))
            {
                return FailAdo(AdoErrors.UpdatingNotSupported);
            }
            return NotImplemented($"Recordset.UpdateBatch({affect}) on read-only cursor (mdb={_isMdb}, {_effectiveCursorLocation}, {_effectiveCursorType}, 1) (not recorded)");
        }
        if (_effectiveLockType == 3)
        {
            // r-q48-ado-batch-edits/batch-update-scopes-args-accdb #133, #144;
            // evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 call 210:
            // ACCDB optimistic (3,3,3) and (2,1,3) UpdateBatch(omitted/1/3) succeed as no-op.
            if (!_isMdb && affect is 1 or 3 && ((_effectiveCursorLocation == 3 && _effectiveCursorType == 3) || (_effectiveCursorLocation == 2 && _effectiveCursorType == 1)))
            {
                return CallResult.Nothing;
            }
            return NotImplemented($"Recordset.UpdateBatch({affect}) on optimistic cursor (mdb={_isMdb}, {_effectiveCursorLocation}, {_effectiveCursorType}, 3) (not recorded)");
        }
        if (_rows is ClientBatchRowSource { Buffer.IsFabricated: true })
        {
            return NotImplemented("Recordset.UpdateBatch on a fabricated connectionless Recordset (not recorded)");
        }
        if (_rows is not ClientBatchRowSource cb || !cb.IsBatchOptimistic)
        {
            return NotImplemented("Recordset.UpdateBatch on a non-batch cursor");
        }
        if (affect is not (1 or 2 or 3))
        {
            // r-q48-ado-batch-edits/batch-update-scopes-args-accdb #33, #39: UpdateBatch(0|99) on (3,3,4) fails 0x800A0BB9.
            return FailAdo(AdoErrors.ArgumentsWrongType);
        }
        if (_activeConnection is not null && !_activeConnection.TryEnsureConnected(out CallResult? batchConnRes))
        {
            return batchConnRes!.Value;
        }
        if (_activeConnection is null || !_activeConnection.IsOpen)
        {
            return FailAdo(AdoErrors.ConnectionCannotBeUsed);
        }
        if (_activeConnection.OpenSession is null)
        {
            return NotImplemented("Recordset.UpdateBatch on a non-ACE connection (not recorded)");
        }
        if (cb.Buffer.NeedsSessionBind(_activeConnection.OpenSession, CurrentUniqueTable))
        {
            // r-ado-1b/persist-reconnect-adtg #41-57, r-ado-1b/persist-reconnect-xml #41-57:
            // reconnected or connection-switched persisted Recordset binds to the live ACE table (Unique Table override or persisted base table).
            if (!cb.Buffer.TryBindToSession(_activeConnection.OpenSession, CurrentUniqueTable, out MappedProviderError? bindErr, out Failure? bindRefusal))
            {
                if (bindErr is { } pe)
                {
                    ReportProviderError(pe);
                    return CallResult.Fail(pe.ComFailure);
                }
                return CallResult.Fail(bindRefusal!);
            }
        }

        SyncClientBatchPosition();
        IReadOnlyList<ClientRow> targets;
        if (affect == 1) // adAffectCurrent
        {
            EnsureInitialPositionRealized();
            if (cb.ActiveRow is not { } curRow || (!cb.IsDeletedCurrent && (_bof || _eof)))
            {
                return FailAdo(AdoErrors.NoCurrentRecord);
            }
            targets = [curRow];
        }
        else if (affect == 2) // adAffectGroup
        {
            if (_filterGroup is not (1 or 3 or 5) || cb.View.Count == 0)
            {
                return FailAdo(AdoErrors.NotAllowedInContext);
            }
            targets = [.. cb.View];
        }
        else // adAffectAll (3)
        {
            targets = [.. cb.Buffer.Rows];
        }

        _activeConnection.OpenSession.Core.RefreshTableBeforeWrite(cb.Buffer.TableName);
        ClientRow? activeBeforeFlush = !_bof && !_eof && !cb.IsDeletedCurrent ? cb.ActiveRow : null;
        int slotBeforeFlush = _position;
        List<BatchRowOutcome> outcomes = cb.Buffer.FlushBatch(
            targets,
            CurrentUpdateCriteria,
            CurrentUpdateResync,
            onWillRow: _events.HasSinks ? _ => AdoEvents.WillChangeRecord(_events, AdoEventReason.Update, 1, this) : null);

        var errorEntries = new List<AdoErrorEntry>();
        MappedProviderError? firstProviderError = null;
        Failure? firstRefusal = null;
        foreach (BatchRowOutcome o in outcomes)
        {
            if (o.Refusal is not null && firstRefusal is null)
            {
                firstRefusal = o.Refusal;
            }
            if (o.ProviderError is { } pe)
            {
                firstProviderError ??= pe;
                errorEntries.Add(pe.ErrorEntry);
            }
        }

        if (errorEntries.Count > 0)
        {
            _activeConnection.ReplaceProviderErrors([.. errorEntries]);
            if (outcomes.Any(o => o.ProviderError is { } pe && IsRecordIsDeletedOnCommand(pe)))
            {
                _activeConnection.MarkDeletedRecordCommandTable(cb.Buffer.TableName);
            }
        }
        else if (firstRefusal is null)
        {
            ClearConnectionErrors();
        }

        if (_events.HasSinks)
        {
            foreach (BatchRowOutcome o in outcomes)
            {
                if (o.Succeeded)
                {
                    AdoEvents.RecordChangeComplete(_events, AdoEventReason.Update, 1, null, AdoEventStatus.Ok, this);
                }
                else if (o.ProviderError is { } pe)
                {
                    var errObj = new AdoErrorObject(pe.ErrorEntry);
                    try
                    {
                        AdoEvents.RecordChangeComplete(_events, AdoEventReason.Update, 1, errObj, AdoEventStatus.ErrorsOccurred, this);
                    }
                    finally
                    {
                        errObj.Release();
                    }
                }
            }
        }

        if (activeBeforeFlush is { State: ClientRowState.Purged })
        {
            // r-ado-1b/batch-update-resync #183-185: when UpdateBatch purges the current row (e.g., Update Resync = 8 without bit 1
            // on an AutoNumber PK), the cursor sits on that purged row (Status=262144, Field.Value -> 0x80040E23).
            cb.EnsureViewSynced();
            cb.SetDeletedCurrent(activeBeforeFlush, slotBeforeFlush);
            _position = cb.DeletedSlotIndex;
            _syncedClientBatchVersion = cb.Buffer.Version;
        }
        else
        {
            // BUG-CRB-040: re-anchor _position/_bof/_eof onto activeBeforeFlush after UpdateBatch rebuilds _view.
            SyncClientBatchPosition(preferredRow: activeBeforeFlush);
        }
        if (firstRefusal is not null)
        {
            return CallResult.Fail(firstRefusal);
        }
        if (firstProviderError is { } firstErr)
        {
            return CallResult.Fail(firstErr.ComFailure);
        }
        return CallResult.Nothing;
    }

    private static bool IsRecordIsDeletedOnCommand(MappedProviderError err) =>
        err.ComFailure.HelpContext == 5003167
        && err.ComFailure.ErrorInfoIid == AdoObject.IidCommand
        && err.ErrorEntry.NativeError == -66585593;

    private CallResult CancelBatch(ReadOnlySpan<nint> args)
    {
        if (!IsOpen)
        {
            return FailAdo(AdoErrors.ObjectClosed);
        }
        bool affectOmitted = IsMissingArg(args.Length == 0 ? 0 : args[0]);
        int affect = 3; // adAffectAll default (r-q48-ado-batch-edits/batch-cancel-scopes-accdb)
        if (!affectOmitted)
        {
            if (AdoArgs.Int32(args[0]) is not int parsed)
            {
                return FailAdo(AdoErrors.ArgumentsWrongType);
            }
            affect = parsed;
        }
        if (affect is not (1 or 2 or 3))
        {
            return FailAdo(AdoErrors.ArgumentsWrongType);
        }
        if (_rows is KeysetRowSource
            && _openedCommandType == AdoSqlText.AdCmdText
            && _effectiveCursorLocation == 2
            && _effectiveCursorType == 1
            && _effectiveLockType == 3
            && affectOmitted)
        {
            // r-ado-1b/batch-cancel #72-#82: CancelBatch() with omitted AffectRecords on an open server keyset (2,1,3)
            // cancels any pending edit (EditMode -> 0) and clears Connection.Errors.
            CallResult cancelRes = CancelUpdate();
            if (cancelRes.Failure is not null)
            {
                return cancelRes;
            }
            ClearConnectionErrors();
            return CallResult.Nothing;
        }
        if (_rows is ClientBatchRowSource { Buffer.IsFabricated: true })
        {
            return NotImplemented("Recordset.CancelBatch on a fabricated connectionless Recordset (not recorded)");
        }
        if (_rows is not ClientBatchRowSource cb || !cb.IsBatchOptimistic)
        {
            return NotImplemented("Recordset.CancelBatch on a non-batch cursor (not recorded)");
        }

        SyncClientBatchPosition();
        if (affect == 1) // adAffectCurrent
        {
            EnsureInitialPositionRealized();
            if (cb.ActiveRow is not { } curRow || (!cb.IsDeletedCurrent && (_bof || _eof)))
            {
                return FailAdo(AdoErrors.NoCurrentRecord);
            }
            bool wasNew = curRow.State == ClientRowState.New;
            int slot = _position;
            cb.Buffer.CancelBatchRows([curRow], affectScope: 1);
            if (wasNew)
            {
                // r-q48-ado-batch-edits/batch-cancel-scopes-accdb: CancelBatch(1) on pending AddNew sets Status=262144 (adRecDBDeleted).
                cb.SetDeletedCurrent(curRow, slot);
                _position = cb.DeletedSlotIndex;
                _syncedClientBatchVersion = cb.Buffer.Version;
            }
            else if (_filterGroup is 1 or 2 or 3 or 5 && _sortSpec is not null && _sortSpec.Keys.Length > 0)
            {
                int newIdx = cb.ReSortKeepingCurrent(_sortSpec, out _);
                if (newIdx >= 0)
                {
                    _position = newIdx;
                }
                _syncedClientBatchVersion = cb.Buffer.Version;
            }
            else
            {
                SyncClientBatchPosition(preferredRow: curRow);
            }
            ClearConnectionErrors();
            return CallResult.Nothing;
        }

        if (affect == 2) // adAffectGroup
        {
            if (_filterGroup is not (1 or 5) || cb.View.Count == 0)
            {
                return FailAdo(AdoErrors.NotAllowedInContext);
            }
            ClientRow? activeBeforeGroupCancel = !_bof && !_eof && !cb.IsDeletedCurrent ? cb.ActiveRow : null;
            ClientRow[] groupRows = [.. cb.View];
            cb.Buffer.CancelBatchRows(groupRows, affectScope: 2);
            cb.ClearTransientRowState();
            SyncClientBatchPosition(preferredRow: activeBeforeGroupCancel, resetFromEmptyOnReappear: true);
            ClearConnectionErrors();
            return CallResult.Nothing;
        }

        // adAffectAll (3)
        ClientRow? activeBeforeCancel = !_bof && !_eof && !cb.IsDeletedCurrent ? cb.ActiveRow : null;
        bool currentWasNew = activeBeforeCancel is { State: ClientRowState.New };
        int slotBeforeCancel = _position;
        ClientRow[] allRows = [.. cb.Buffer.Rows];
        cb.Buffer.CancelBatchRows(allRows, affectScope: 3);
        if (currentWasNew && activeBeforeCancel is not null)
        {
            // r-q48-ado-batch-edits/client-batch-pending-ops-accdb #576: CancelBatch(3) while on a pending AddNew
            // purges the row and leaves the cursor on that deleted slot (EditMode=0, Status=262144).
            cb.SetDeletedCurrent(activeBeforeCancel, slotBeforeCancel);
            _position = cb.DeletedSlotIndex;
            _syncedClientBatchVersion = cb.Buffer.Version;
            ClearConnectionErrors();
            return CallResult.Nothing;
        }
        cb.ClearTransientRowState();
        // BUG-CRB-040: re-anchor onto activeBeforeCancel under active Sort/Filter instead of jumping by stale numeric index.
        SyncClientBatchPosition(preferredRow: activeBeforeCancel, resetFromEmptyOnReappear: true);
        ClearConnectionErrors();
        return CallResult.Nothing;
    }

    private CallResult Resync(ReadOnlySpan<nint> args)
    {
        if (!IsOpen)
        {
            return FailAdo(AdoErrors.ObjectClosed);
        }
        bool affectMissing = args.Length == 0 || args[0] == 0 || TypedCall.IsMissing(Args.Cell(args[0]));
        bool resyncMissing = args.Length < 2 || args[1] == 0 || TypedCall.IsMissing(Args.Cell(args[1]));

        if (_rows is ClientBatchRowSource cb)
        {
            int clientAffect = 3; // adAffectAll default (r-q48-ado-batch-edits/resync-omitted-and-group-accdb)
            if (!affectMissing)
            {
                if (AdoArgs.Int32(args[0]) is not int parsedAff)
                {
                    return FailAdo(AdoErrors.ArgumentsWrongType);
                }
                clientAffect = parsedAff;
            }
            int clientResync = 2; // adResyncAllValues default (r-q48-ado-batch-edits/resync-omitted-and-group-accdb)
            if (!resyncMissing)
            {
                if (AdoArgs.Int32(args[1]) is not int parsedRes)
                {
                    return FailAdo(AdoErrors.ArgumentsWrongType);
                }
                clientResync = parsedRes;
            }
            if (clientAffect is not (1 or 2 or 3) || clientResync is not (1 or 2))
            {
                return FailAdo(AdoErrors.ArgumentsWrongType);
            }
            if (cb.Buffer.IsFabricated)
            {
                return NotImplemented("Recordset.Resync on a fabricated connectionless Recordset (not recorded)");
            }
            if (_activeConnection is not null && !_activeConnection.TryEnsureConnected(out CallResult? resyncConnRes))
            {
                return resyncConnRes!.Value;
            }
            if (_activeConnection is null || !_activeConnection.IsOpen)
            {
                return FailAdo(AdoErrors.ConnectionCannotBeUsed);
            }
            if (_activeConnection.OpenSession is null)
            {
                return NotImplemented("Recordset.Resync on a non-ACE connection (not recorded)");
            }
            if (cb.Buffer.NeedsSessionBind(_activeConnection.OpenSession, CurrentUniqueTable))
            {
                if (!cb.Buffer.TryBindToSession(_activeConnection.OpenSession, CurrentUniqueTable, out MappedProviderError? bindErr, out Failure? bindRefusal))
                {
                    if (bindErr is { } pe)
                    {
                        ReportProviderError(pe);
                        return CallResult.Fail(pe.ComFailure);
                    }
                    return CallResult.Fail(bindRefusal!);
                }
            }

            SyncClientBatchPosition();
            if (!cb.IsBatchOptimistic && cb.ActiveRow is { IsPending: true, HasUnpostedPut: true })
            {
                // r-ado-1b/edit-pending-ops #195-#205: Resync on client immediate (3,3,3) implicitly flushes an
                // unposted pending edit to the database before resyncing.
                if (FlushPendingEdit(out _) is { } flushFail)
                {
                    return flushFail;
                }
            }

            IReadOnlyList<ClientRow> targets;
            if (clientAffect == 1)
            {
                EnsureInitialPositionRealized();
                if (cb.ActiveRow is not { } curRow || (!cb.IsDeletedCurrent && (_bof || _eof)))
                {
                    return FailAdo(AdoErrors.NoCurrentRecord);
                }
                targets = [curRow];
            }
            else if (clientAffect == 2)
            {
                if (_filterGroup is not (1 or 5) || cb.View.Count == 0)
                {
                    return FailAdo(AdoErrors.NotAllowedInContext);
                }
                targets = [.. cb.View];
            }
            else
            {
                targets = [.. cb.Buffer.Rows.Where(static r => r.State != ClientRowState.Purged)];
            }

            // r-q2-ado-misc/ado-events-recordset-batch #60: Resync fires all WillChangeRecord(8, 1) first, then all RecordChangeComplete(8, 1).
            if (_events.HasSinks)
            {
                foreach (ClientRow _ in targets)
                {
                    AdoEvents.WillChangeRecord(_events, AdoEventReason.Resynch, 1, this);
                }
            }

            ClientRow? activeBeforeResync = !_bof && !_eof && !cb.IsDeletedCurrent ? cb.ActiveRow : null;
            bool ok = cb.Buffer.TryResync(targets, clientAffect, clientResync, out List<MappedProviderError> errors, out Failure? resyncRefusal);
            SyncClientBatchPosition(preferredRow: activeBeforeResync);
            if (resyncRefusal is not null)
            {
                return CallResult.Fail(resyncRefusal);
            }
            if (!ok)
            {
                _activeConnection.ReplaceProviderErrors([.. errors.Select(e => e.ErrorEntry)]);
                if (errors.Any(IsRecordIsDeletedOnCommand))
                {
                    _activeConnection.MarkDeletedRecordCommandTable(cb.Buffer.TableName);
                }
                if (_events.HasSinks)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoResyncFailedWithEvents",
                        "Failed client Recordset.Resync with RecordsetEvents sink is not recorded"));
                }
                return CallResult.Fail(errors[0].ComFailure);
            }
            if (_events.HasSinks)
            {
                foreach (ClientRow _ in targets)
                {
                    AdoEvents.RecordChangeComplete(_events, AdoEventReason.Resynch, 1, null, AdoEventStatus.Ok, this);
                }
            }
            ClearConnectionErrors();
            return CallResult.Nothing;
        }

        if (IsClientCursor && _rows is MemoryRowSource && _effectiveLockType == 1)
        {
            int clientAff = 3;
            if (!affectMissing)
            {
                if (AdoArgs.Int32(args[0]) is not int parsedAff)
                {
                    return FailAdo(AdoErrors.ArgumentsWrongType);
                }
                clientAff = parsedAff;
            }
            int clientRes = 2;
            if (!resyncMissing)
            {
                if (AdoArgs.Int32(args[1]) is not int parsedRes)
                {
                    return FailAdo(AdoErrors.ArgumentsWrongType);
                }
                clientRes = parsedRes;
            }
            if (clientAff is not (1 or 2 or 3) || clientRes is not (1 or 2))
            {
                return FailAdo(AdoErrors.ArgumentsWrongType);
            }
            if (_activeConnection is not null && !_activeConnection.TryEnsureConnected(out CallResult? staticConnRes))
            {
                return staticConnRes!.Value;
            }
            if (_activeConnection is null || !_activeConnection.IsOpen)
            {
                return FailAdo(AdoErrors.ConnectionCannotBeUsed);
            }
            if (clientAff == 3 && clientRes == 2)
            {
                if (_events.HasSinks)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoResyncFailedWithEvents",
                        "Failed client Recordset.Resync with RecordsetEvents sink is not recorded"));
                }
                MappedProviderError err = AdoSqlErrors.InsufficientBaseTableInfo();
                _activeConnection.ReplaceProviderErrors([err.ErrorEntry]);
                return CallResult.Fail(err.ComFailure);
            }
        }
        if (affectMissing || resyncMissing)
        {
            return NotImplemented($"Recordset.Resync with omitted AffectRecords or ResyncValues arguments on a {(IsClientCursor ? "client" : "server")} cursor (not recorded)");
        }
        int? affect = AdoArgs.Int32(args[0]);
        int? resync = AdoArgs.Int32(args[1]);
        if (!IsClientCursor && _openedCommandType != AdoSqlText.AdCmdTableDirect)
        {
            // r-ado-1b/values-keyset-conflict #69: Resync(1, 1);
            // evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 call 144: Resync(1, 2)
            // on updatable server keyset (1, 3) -> 0x800A0CB3.
            if (affect == 1 && resync is 1 or 2
                && _effectiveCursorType == 1 && _effectiveLockType == 3
                && _rows is KeysetRowSource { IsUpdatable: true })
            {
                return FailAdo(AdoErrors.RefreshingUnderlyingNotSupported);
            }
            // r-oledb-odbc/rowlife-clone-delete-requery #39 (1, 3), r-ado-1b/rs-cache-same-connection #469 (1, 1) & #556 (3, 1):
            // Resync(3, 2) on recorded server keyset/static cursors -> 0x800A0CB3.
            if (affect == 3 && resync == 2
                && ((_effectiveCursorType == 1 && _effectiveLockType is 1 or 3)
                    || (_effectiveCursorType == 3 && _effectiveLockType == 1)))
            {
                return FailAdo(AdoErrors.RefreshingUnderlyingNotSupported);
            }
        }
        return NotImplemented($"Recordset.Resync(AffectRecords={affect?.ToString() ?? "non-int"}, ResyncValues={resync?.ToString() ?? "non-int"}) on this cursor (not recorded)");
    }

    private void TryRefreshClientBufferBinding(ClientBatchRowSource cb)
    {
        if (cb.Buffer.IsFabricated)
        {
            return;
        }
        if (_activeConnection is { IsOpen: true, OpenSession: { } liveSession }
            && cb.Buffer.NeedsSessionBind(liveSession, CurrentUniqueTable))
        {
            if (!cb.Buffer.TryBindToSession(liveSession, CurrentUniqueTable, out _, out _)
                && cb.Buffer.Session is not null
                && !ReferenceEquals(cb.Buffer.Session, liveSession))
            {
                cb.Buffer.ClearSessionBinding();
            }
        }
    }

    private CallResult? TryEnsureClientBufferBoundForWrite(ClientBatchRowSource cb, out bool isProviderError)
    {
        isProviderError = false;
        if (cb.Buffer.IsFabricated)
        {
            return null;
        }
        if (_activeConnection is { IsOpen: true, OpenSession: { } liveSession }
            && cb.Buffer.NeedsSessionBind(liveSession, CurrentUniqueTable))
        {
            if (!cb.Buffer.TryBindToSession(liveSession, CurrentUniqueTable, out MappedProviderError? bindErr, out Failure? bindRefusal))
            {
                if (bindErr is { } pe)
                {
                    isProviderError = true;
                    ReportProviderError(pe);
                    return CallResult.Fail(pe.ComFailure);
                }
                return CallResult.Fail(bindRefusal!);
            }
        }
        return null;
    }

    /// <summary>
    /// Recordset.MarshalOptions put (r-q48-ado-batch-edits/client-marshal-options-accdb, r-q48-ado-batch-edits/client-marshal-options-mdb):
    /// closed -> 0x800A0E78; server -> 0x800A0CB3; open client accepts 0 (adMarshalAll) or 1 (adMarshalModifiedOnly),
    /// out-of-range Int32 -> 0x800A0BB9, non-numeric string -> Provider 0x80020005 Type mismatch + Connection.Errors[0].
    /// </summary>
    private CallResult PutMarshalOptions(nint arg)
    {
        if (!IsOpen)
        {
            return FailAdo(AdoErrors.ObjectClosed);
        }
        if (!IsClientCursor)
        {
            return FailAdo(AdoErrors.MarshalOptionsClientOnly);
        }
        if (arg == 0)
        {
            return FailAdo(AdoErrors.ArgumentsWrongType);
        }
        if (AdoArgs.Int32(arg) is not int val)
        {
            MappedProviderError err = AdoSqlErrors.TypeMismatchOn(Decl.Iid);
            ReportProviderError(err);
            return CallResult.Fail(err.ComFailure);
        }
        if (val is not (0 or 1))
        {
            return FailAdo(AdoErrors.ArgumentsWrongType);
        }
        _marshalOptions = val;
        return CallResult.Nothing;
    }
}
