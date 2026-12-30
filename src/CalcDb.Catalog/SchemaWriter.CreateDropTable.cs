using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

public sealed partial class SchemaWriter
{
    /// <summary>
    /// CREATE TABLE through <paramref name="workspace"/>'s coordinator: checked (<see cref="Check"/>), compiled on the
    /// file's participant and accepted as a catalog change (published at once outside a level). On the DAO route ACE
    /// commits the table row together with field 1's <c>LvProp</c> (<c>Required = False</c>) in Commit 1, then commits
    /// once per remaining field <c>2..N</c> in definition order (<c>N</c> synchronous commits at return:
    /// <c>evidence/r-q15-ddl-open/counter-dao-append-pages</c>, <c>evidence/r-q28-schema-write-open/dao-fields-4-timing</c>,
    /// <c>evidence/r-q41-create-session-counter/ddl-tabledefs-append-*</c>), and queues a deferred TableDef page rewrite
    /// (+1 about 0.5 s later, absorbed into the next exclusive <c>TableDefs.Append</c> when sooner, or flushed first at
    /// <c>Database.Close</c> before the Close commit for <c>N+2</c> total). A DAO Append inside BeginTrans is refused by
    /// name: its frames joining the level are not recorded (task 4nfc).
    /// </summary>
    public SchemaOutcome CreateTable(TransactionCoordinator workspace, CreateTableRequest request, ulong dateCreateBits, ulong dateUpdateBits, Func<int, bool>? acceptsError = null) =>
        CreateTableCore(workspace, request, dateCreateBits, dateUpdateBits, acceptsError, allowExclusiveMultiFieldRollbackPrefix: false, suppressDeferredTableDefAppend: false);

    private SchemaOutcome CreateTableCore(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        Func<int, bool>? acceptsError,
        bool allowExclusiveMultiFieldRollbackPrefix,
        bool suppressDeferredTableDefAppend)
    {
        bool exclusiveSession = workspace.IsExclusiveSession(_cache);
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        if (CheckCore(request, out IReadOnlyList<PreparedForeignKey> preparedFks, out DaoDraftErrorInfo draftError, exclusiveSession, sessionReserved, allowExclusiveMultiFieldRollbackPrefix, inTransaction: workspace.Depth > 0) is { } refused)
        {
            if (draftError.Stage != DaoDraftFailStage.None && request.Route == SchemaRoute.Dao)
            {
                if (acceptsError is not null && !acceptsError(draftError.Error))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableDaoDraftErrorRollback(workspace, request, draftError, dateCreateBits, dateUpdateBits, sessionReserved, refused);
            }
            if (refused.Error == 3191 && request.Route == SchemaRoute.Dao)
            {
                return CreateTableDaoDuplicateRollback(workspace, request, dateCreateBits, dateUpdateBits, refused);
            }
            if (refused.Error == 3001 && request.Route == SchemaRoute.Dao)
            {
                if (acceptsError is not null && !acceptsError(3001))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableDaoGuidAutoIncrRollback(workspace, request, dateCreateBits, dateUpdateBits, sessionReserved, refused);
            }
            if (refused.Error is 3859 or 3950 && request.Route == SchemaRoute.Dao)
            {
                if (acceptsError is not null && !acceptsError(refused.Error.Value))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableDaoCalculatedRollback(workspace, request, dateCreateBits, dateUpdateBits, sessionReserved, refused);
            }
            if ((refused.Error == 3380 && request.Route is SchemaRoute.Sql or SchemaRoute.Ado)
                || (refused.Error == 3191 && request.IsMakeTable && request.Route == SchemaRoute.Sql))
            {
                if (acceptsError is not null && !acceptsError(refused.Error.Value))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableSqlAdoDuplicateRollback(
                    workspace,
                    refused,
                    allowJet4Mdb: request.IsMakeTable,
                    allowExclusiveJet4MdbSql: refused.Error == 3380 && request.Route == SchemaRoute.Sql && !request.IsMakeTable);
            }
            if (refused.Error == 3001 && request.Route is SchemaRoute.Sql or SchemaRoute.Ado)
            {
                if (acceptsError is not null && !acceptsError(3001))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableSqlAdoDuplicateRollback(workspace, refused, allowJet4Mdb: true);
            }
            if (refused.Error is 3000 or 3355 && request.Route == SchemaRoute.Ado)
            {
                if (acceptsError is not null && !acceptsError(refused.Error.Value))
                {
                    return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
                }
                return CreateTableAdoDefaultErrorRollback(workspace, request, exclusiveSession, sessionReserved, refused);
            }
            if (refused.Error == 3010 && request.Route == SchemaRoute.Dao
                && workspace.Depth == 0
                && !exclusiveSession
                && !IsJet4Mdb(PinCopy(0) ?? [])
                && !workspace.TryPeekDeferredCatalogCommit(_cache, out _)
                && (acceptsError is null || acceptsError(3010)))
            {
                // evidence/r-q15-ddl-open/dup-append-dao (3010, ef2a588a15.a1.json):
                // shared ACCDB TableDefs.Append for an already-existing table writes +2 on 0xE02 without touching catalog or TDEF pages.
                (MutationOpen c1Open, string? c1Detail) = workspace.PublishCounterCommit(_cache);
                if (c1Open != MutationOpen.None)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, c1Open, c1Detail), _pageCount, PublishedAny: false);
                }
                (MutationOpen c2Open, string? c2Detail) = workspace.PublishCounterCommit(_cache);
                if (c2Open != MutationOpen.None)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, c2Open, c2Detail), _pageCount, PublishedAny: true);
                }
                return new SchemaOutcome(refused, default, _pageCount, PublishedAny: true);
            }
            if (refused.Error == 3010 && request.Route == SchemaRoute.Sql
                && !request.IsMakeTable
                && workspace.Depth == 0
                && !workspace.TryPeekDeferredCatalogCommit(_cache, out _)
                && (acceptsError is null || acceptsError(3010)))
            {
                if (!workspace.HasGlobalMapAllocationOrReservation(_cache) && sessionReserved.Count == 0)
                {
                    // evidence/r-q66-ready-gate/value-diff-defaults-and-dup-create-sql-accdb (69b549cbae.a1.json calls 125-144, 159-179):
                    // shared ACCDB/MDB SQL CREATE TABLE 3010 reserves the 32-page GlobalMap extent (+1 on 0xE02) and frees it at Close (+1 on 0xE02);
                    // exclusive ACCDB/MDB SQL CREATE TABLE 3010 writes +1 counter commit and +1 at Close (+2 total on 0xE00).
                    if (exclusiveSession)
                    {
                        (MutationOpen c1Open, string? c1Detail) = workspace.PublishCounterCommit(_cache);
                        if (c1Open != MutationOpen.None)
                        {
                            return new SchemaOutcome(null, new AcceptOutcome(false, null, c1Open, c1Detail), _pageCount, PublishedAny: false);
                        }
                        workspace.MarkCloseCommitRequired(_cache);
                        return new SchemaOutcome(refused, default, _pageCount, PublishedAny: true);
                    }
                    AcceptOutcome reserveStep = workspace.AcceptSchemaChange(
                        _cache,
                        ObjectSemantics,
                        p => CompileRelationMismatch3368Rollback(p, [], sessionReserved, reserveExtent: true, pagesToRollBack: 0, []));
                    if (!Published(reserveStep))
                    {
                        return new SchemaOutcome(null, reserveStep, _pageCount);
                    }
                    return new SchemaOutcome(refused, reserveStep, _pageCount, PublishedAny: true);
                }
                IReadOnlyList<uint> priorSqlRolledBack = workspace.PendingRolledBackPages(_cache);
                if (!exclusiveSession && !IsJet4Mdb(PinCopy(0) ?? []) && (sessionReserved.Count > 0 || priorSqlRolledBack.Count > 0))
                {
                    // evidence/r-q67-ready-gate/coll-append-and-enum-mutation-accdb (9757512bd7.a1.json calls 63[1..11]):
                    // repeated SQL CREATE TABLE 3010 after an active extent reservation frees prior PendingRolledBackPages,
                    // consumes 2 pages per failure (spilling interior tail -> next 32-page extent), and queues those 2
                    // pages in PendingRolledBackPages for the next failure or Close.
                    List<uint> newlyRolledBack = [];
                    AcceptOutcome sqlDupStep = workspace.AcceptSchemaChange(
                        _cache,
                        ObjectSemantics,
                        p => CompileSql3010LoopRollback(p, priorSqlRolledBack, sessionReserved, newlyRolledBack));
                    if (!Published(sqlDupStep))
                    {
                        return new SchemaOutcome(null, sqlDupStep, _pageCount);
                    }
                    if (priorSqlRolledBack.Count > 0)
                    {
                        workspace.RemoveReleasedAtClose(_cache, priorSqlRolledBack);
                    }
                    workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
                    if (newlyRolledBack.Count > 0)
                    {
                        // evidence/r-q91-ready-gate/ddl-same-session-surrogate-3010-then-tilde-accdb (60519135b0.a1
                        // db2-p1-after-tilde): after a SQL CREATE TABLE 3010 consumes 2 pages from the active extent,
                        // a subsequent same-session plain SQL CREATE TABLE flushes those 2 rolled-back pages free on
                        // page 1 (all-zero on disk) and skips past them to the next reserved pages.
                        workspace.MarkPendingSql3010ReservedGap(_cache);
                    }
                    return new SchemaOutcome(refused, sqlDupStep, _pageCount, PublishedAny: true);
                }
            }
            return new SchemaOutcome(refused, default, _pageCount);
        }
        if (workspace.Depth > 2 || (workspace.Depth == 2 && request.Route != SchemaRoute.Sql))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE inside nested BeginTrans (depth > 2, or non-SQL depth 2) is not recorded (qualified.md R-TXN-1 4nfc Open; evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && exclusiveSession)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE inside BeginTrans on an exclusive session is not recorded (4nfc)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE inside BeginTrans while a deferred catalog commit is pending is not recorded (4nfc)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "CreateTable while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        bool hasExtendedType = request.Fields.Any(f => f.Type is NewFieldType.BigInt or NewFieldType.DateTime2);
        bool hasDefault = request.Route == SchemaRoute.Ado && request.Fields.Any(f => f.DefaultValue is not null);
        if (workspace.Depth > 0 && workspace.HasPublishedGlobalMapActivity(_cache))
        {
            IReadOnlyList<uint> txnReserved = workspace.SessionReservedPages(_cache);
            bool allowReservedInTxn = !exclusiveSession
                && request.Route is SchemaRoute.Sql or SchemaRoute.Dao or SchemaRoute.Ado
                && !request.IsMakeTable
                && preparedFks.Count == 0
                && request.CheckConstraint is null
                && !hasExtendedType
                && !hasDefault
                && !request.Fields.Any(f => f.Required)
                && txnReserved.Count >= 2 + request.AllIndexes.Count;
            if (!allowReservedInTxn)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE inside BeginTrans after prior published global-map activity is not recorded (4nfc)"), default, _pageCount);
            }
        }
        if (hasDefault && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ADO CREATE TABLE with DEFAULT inside BeginTrans is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-* run outside BeginTrans)"), default, _pageCount);
        }
        if (hasExtendedType && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE with BIGINT/DATETIME2 inside BeginTrans is not recorded (evidence/r-q44-ddl-alter-types/ext-* run outside BeginTrans)"), default, _pageCount);
        }
        if (request.IsMakeTable && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SELECT ... INTO inside BeginTrans is not recorded (4nfc)"), default, _pageCount);
        }
        if (preparedFks.Count > 0 && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE with FOREIGN KEY inside BeginTrans is not recorded (evidence/r-q34-ddl-sweep/fk-* run outside BeginTrans)"), default, _pageCount);
        }
        if (request.AllIndexes.Count == 1 && !request.AllIndexes[0].PrimaryKey && request.AllIndexes[0].Unique && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE with UNIQUE constraint without PRIMARY KEY inside BeginTrans is not recorded (evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb)"), default, _pageCount);
        }
        if (IsSingleMemoIndexedTable(request) && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE with Memo PRIMARY KEY or UNIQUE constraint inside BeginTrans is not recorded (evidence/r-sort-3b/memo-index-ddl MI3/MI4/MI5 run at depth 0 only)"), default, _pageCount);
        }
        if (request.CheckConstraint is not null && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE with CHECK constraint inside BeginTrans is not recorded (evidence/r-q34-ddl-sweep/alt-check-empty-accdb-ado, evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Dao && request.AllIndexes.Count > 0 && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append with draft indexes inside BeginTrans is not recorded (4nfc)"), default, _pageCount);
        }
        if (IsRecordedAdoPkUniqueNotNullShape(request, exclusiveSession) && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ADO CREATE TABLE with PRIMARY KEY, UNIQUE, and NOT NULL inside BeginTrans is not recorded (evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb, evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-mdb)"), default, _pageCount);
        }
        if (request.Fields.Count == 0 && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "0-column CREATE TABLE inside BeginTrans is not recorded (evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb)"), default, _pageCount);
        }
        if (request.Fields.Any(static f => f.FixedLayout) && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE TABLE with fixed-layout CHAR/NCHAR inside BeginTrans is not recorded (evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Dao && workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(
                null,
                new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    "DAO TableDefs.Append while an open Recordset holds deferred Delete TableDef counts awaiting rs.Close is not recorded (qualified.md R-FMT-2, R-CRASH-1 r-q41; evidence/r-q17-growth/retire-rs-delete-au1)"),
                _pageCount);
        }

        DeferredCatalogCommit? absorbedDeferred = null;
        bool flushedPriorDeferred = false;
        bool isAdox = request.IsAdox;
        if (isAdox && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ADOX CreateTable inside BeginTrans is not recorded"), default, _pageCount);
        }
        List<DaoPropertyStep> daoSteps = request.Route == SchemaRoute.Dao
            ? BuildDaoPropertySteps(request.Fields, tableValidationRule: request.ValidationRule, tableValidationText: request.ValidationText)
            : isAdox
                ? BuildAdoxPropertySteps(request.Fields)
                : [];
        ulong effectivePageCount = _pageCount;
        // evidence/r-q49-dt2-draftprops/draft-field-defaults-*, draft-field-attrs-ordpos-*, draft-field-valrule-*,
        // draft-props-full-*, draft-props-errors-*, dt2-dao-createfield-addnew-accdb, r-q47/bi-dao-createfield-addnew-accdb:
        // on shared-session DAO TableDefs.Append, MSysObjects (page 2) counts update live only when the table has
        // DefaultValue, field/table ValidationRule, calculated Expression, BigInt, or DateTime2; plain/Required/AZL/OrdPos
        // tables (and shared ACCDB draft-indexed tables) defer both page 2 (MSysObjects) and page 3 (MSysACEs) counts to Close.
        bool daoUpdatesObjectsCountsLive = request.ValidationRule is not null
            || request.Fields.Any(static f =>
                f.DefaultValue is not null
                || f.ValidationRule is not null
                || f.Expression is not null
                || f.Type is NewFieldType.BigInt or NewFieldType.DateTime2);
        if (request.Route == SchemaRoute.Sql
            && !request.IsMakeTable
            && preparedFks.Count == 0
            && !hasExtendedType
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? sqlPriorDeferred)
            && ((!exclusiveSession
                    && sqlPriorDeferred!.Kind is DeferredCatalogCommitKind.QueryDef or DeferredCatalogCommitKind.TableDefAppend or DeferredCatalogCommitKind.DraftTableDefIndexes)
                || (exclusiveSession && sqlPriorDeferred!.Kind == DeferredCatalogCommitKind.QueryDef)))
        {
            // evidence/r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb, qd-deferred-then-ddl-mdb (after-qd1-then-sql-ddl),
            // evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb (d0faa914be.a1 calls 120->128
            // ACCDB and 308->312 MDB; accdb-after-all page 4 MSysQueries RowCount=7, mdb-after-all):
            // SQL CREATE TABLE immediately after CreateQueryDef (shared or exclusive session) flushes the deferred QueryDef
            // commit (MSysQueries TableDef counts) before publishing CREATE TABLE.
            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
            if (flushOpen != MutationOpen.None)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), effectivePageCount);
            }
            flushedPriorDeferred = true;
            sessionReserved = workspace.SessionReservedPages(_cache);
            effectivePageCount = Math.Max(effectivePageCount, _cache.KnownExtentPages);
        }
        if (request.Route == SchemaRoute.Dao
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred))
        {
            if (priorDeferred!.Kind == DeferredCatalogCommitKind.QueryDef)
            {
                // evidence/r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb, qd-deferred-then-ddl-mdb (after-qd2-then-dao-tdf, after-s2-close):
                // DAO TableDefs.Append immediately after CreateQueryDef absorbs the deferred QueryDef commit into
                // Commit 1 (+1 on 0xE02, writing MSysQueries TableDef counts) and defers MSysObjects/MSysACEs TableDef
                // counts to the trailing TableDefAppend deferred commit (+2 at Close: deferred counts + extent return).
                byte[] qdFirstBlob = request.Fields.Count == 1
                    ? PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])])
                    : [];
                if (exclusiveSession
                    || request.Fields.Count != 1
                    || request.AllIndexes.Count > 0
                    || request.HasForeignKeys
                    || hasExtendedType
                    || daoSteps.Count != 1
                    || qdFirstBlob.Length > LongValuePlan.InlinePayloadMax)
                {
                    return new SchemaOutcome(
                        null,
                        new AcceptOutcome(
                            false,
                            null,
                            MutationOpen.Publication,
                            "a DAO TableDefs.Append (exclusive, multi-field, indexed, FK, extended-type, AutoNumber/Text/Memo, or LVAL-spilling) while a QueryDef deferred catalog commit is pending is not recorded (evidence/r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-accdb records a 1-Long-field inline-LvProp shared TableDefs.Append)"),
                        effectivePageCount);
                }
                absorbedDeferred = priorDeferred;
            }
            else if (priorDeferred.Kind is not (DeferredCatalogCommitKind.TableDefAppend or DeferredCatalogCommitKind.DraftTableDefIndexes))
            {
                return new SchemaOutcome(
                    null,
                    new AcceptOutcome(
                        false,
                        null,
                        MutationOpen.Publication,
                        "a DAO TableDefs.Append while an unknown deferred catalog commit is pending is not recorded"),
                    effectivePageCount);
            }
            else
            {
                // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 132 Tm_BigInt,
                // 192 Dt_BigInt, 252 Nw_BigInt, 312 Ti_BigInt): shared ACCDB non-indexed DAO TableDefs.Append with
                // BigInt absorbs a still-pending TableDefAppend deferred commit like scalar DAO tables (DateTime2 stays refused).
                bool allowSharedDaoDeferredContinuation = !exclusiveSession
                    && !request.Fields.Any(f => f.Expression is not null)
                    && (request.AllIndexes.Count == 0
                        || (!IsJet4Mdb(PinCopy(0) ?? []) && request.AllIndexes.Count is 1 or 2 && !daoUpdatesObjectsCountsLive))
                    && !request.HasForeignKeys
                    && !request.Fields.Any(static f => f.Type == NewFieldType.DateTime2)
                    && (!request.Fields.Any(static f => f.Type == NewFieldType.BigInt)
                        || (priorDeferred.Kind == DeferredCatalogCommitKind.TableDefAppend
                            && !IsJet4Mdb(PinCopy(0) ?? [])
                            && request.AllIndexes.Count == 0));
                if (allowSharedDaoDeferredContinuation)
                {
                    // evidence/r-q49-dt2-draftprops/draft-field-defaults-*, draft-field-attrs-ordpos-*, draft-field-valrule-*:
                    // consecutive shared-session DAO TableDefs.Append calls absorb a still-pending TableDefAppend deferred
                    // commit into Commit 1 (+0 extra commits) within ObservedSameBurstMax, flush after ObservedNewBurstMin,
                    // and refuse the unobserved [ObservedSameBurstMax, ObservedNewBurstMin) gap.
                    if (priorDeferred.QueuedAt is { } queuedAt)
                    {
                        TimeSpan elapsed = workspace.Clock() - queuedAt;
                        if (elapsed < TransactionCoordinator.ObservedSameBurstMax)
                        {
                            absorbedDeferred = priorDeferred;
                        }
                        else if (elapsed >= TransactionCoordinator.ObservedNewBurstMin)
                        {
                            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                            if (flushOpen != MutationOpen.None)
                            {
                                return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), effectivePageCount);
                            }
                            flushedPriorDeferred = true;
                            sessionReserved = workspace.SessionReservedPages(_cache);
                            effectivePageCount = Math.Max(effectivePageCount, _cache.KnownExtentPages);
                        }
                        else
                        {
                            return new SchemaOutcome(
                                null,
                                new AcceptOutcome(
                                    false,
                                    null,
                                    MutationOpen.CommitBurstGap,
                                    $"elapsed {elapsed.TotalSeconds:F3} s since the previous DAO TableDefs.Append falls in the unobserved [{TransactionCoordinator.ObservedSameBurstMax.TotalSeconds:F2} s, {TransactionCoordinator.ObservedNewBurstMin.TotalSeconds:F1} s) deferred-TableDef window (evidence/r-q41-create-session-counter/ddl-tabledefs-append-*, r-q49-dt2-draftprops/draft-field-*)"),
                                effectivePageCount);
                        }
                    }
                    else
                    {
                        absorbedDeferred = priorDeferred;
                    }
                }
                else if (request.Fields.Any(f => f.Expression is not null))
                {
                    // Calculated-column follow-up appends flush pending TableDefAppend before committing.
                    (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                    if (flushOpen != MutationOpen.None)
                    {
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), effectivePageCount);
                    }
                    flushedPriorDeferred = true;
                    sessionReserved = workspace.SessionReservedPages(_cache);
                    effectivePageCount = Math.Max(effectivePageCount, _cache.KnownExtentPages);
                }
                else if (!exclusiveSession || priorDeferred.Kind == DeferredCatalogCommitKind.DraftTableDefIndexes)
                {
                    return new SchemaOutcome(
                        null,
                        new AcceptOutcome(
                            false,
                            null,
                            MutationOpen.Publication,
                            $"a shared DAO TableDefs.Append with draft indexes, ForeignKey, or BigInt/DateTime2 while a prior deferred TableDef write (page {priorDeferred.PendingTableDefPage}) is pending is not recorded"),
                        effectivePageCount);
                }
                else
                {
                    byte[] firstBlob = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])]);
                    if (request.Fields.Count != 1
                        || request.AllIndexes.Count > 0
                        || request.HasForeignKeys
                        || firstBlob.Length > LongValuePlan.InlinePayloadMax)
                    {
                        return new SchemaOutcome(
                            null,
                            new AcceptOutcome(
                                false,
                                null,
                                MutationOpen.Publication,
                                $"a multi-field, indexed, or LVAL-spilling DAO TableDefs.Append while a prior deferred TableDef write (page {priorDeferred.PendingTableDefPage}) is pending is not recorded (evidence/r-q41-create-session-counter/ddl-tabledefs-append-* records 1-Long-field inline-LvProp tables)"),
                            effectivePageCount);
                    }
                    TimeSpan elapsed = workspace.Clock() - priorDeferred.QueuedAt!.Value;
                    if (elapsed < TransactionCoordinator.ObservedSameBurstMax)
                    {
                        absorbedDeferred = priorDeferred;
                    }
                    else if (elapsed >= TransactionCoordinator.ObservedNewBurstMin)
                    {
                        (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                        if (flushOpen != MutationOpen.None)
                        {
                            return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), effectivePageCount);
                        }
                        flushedPriorDeferred = true;
                        sessionReserved = workspace.SessionReservedPages(_cache);
                        effectivePageCount = Math.Max(effectivePageCount, _cache.KnownExtentPages);
                    }
                    else
                    {
                        return new SchemaOutcome(
                            null,
                            new AcceptOutcome(
                                false,
                                null,
                                MutationOpen.CommitBurstGap,
                                $"elapsed {elapsed.TotalSeconds:F3} s since the previous DAO TableDefs.Append falls in the unobserved [{TransactionCoordinator.ObservedSameBurstMax.TotalSeconds:F2} s, {TransactionCoordinator.ObservedNewBurstMin.TotalSeconds:F1} s) deferred-TableDef window (evidence/r-q41-create-session-counter/ddl-tabledefs-append-*)"),
                            effectivePageCount);
                    }
                }
            }
        }

        if (workspace.Depth == 0 && workspace.PendingRolledBackPages(_cache).Count > 0)
        {
            SchemaOutcome flushRb = FlushPendingRolledBackPages(workspace);
            if (!flushRb.Succeeded)
            {
                return flushRb;
            }
            flushedPriorDeferred |= flushRb.PublishedAny;
        }

        bool deferCatalogCountsAfterQueryDef = absorbedDeferred is { Kind: DeferredCatalogCommitKind.QueryDef };
        bool daoWithDraftIndexes = request.Route == SchemaRoute.Dao && request.AllIndexes.Count > 0;
        bool isJet4MdbCreate = IsJet4Mdb(PinCopy(0) ?? []);
        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1
        // after-shared-1ix-open, after-shared-2ix-open, after-shared-close):
        // shared ACCDB TableDefs.Append for the recorded Counter + scalar (Byte/Short/Double/DateTime/Text) shape with
        // 1-2 draft indexes writes the table (0 indexes) + LvProp commits synchronously with deferred
        // MSysObjects/MSysACEs counts and a 32-page session extent reservation, then defers attaching the draft
        // index(es) to the next burst TableDefs.Append Commit 1 (absorbed, +0 extra commits) or Close (+1 commit).
        bool deferDaoDraftIndexes = daoWithDraftIndexes
            && !exclusiveSession
            && !isJet4MdbCreate
            && workspace.Depth == 0
            && !suppressDeferredTableDefAppend
            && !deferCatalogCountsAfterQueryDef
            && !daoUpdatesObjectsCountsLive
            && request.Fields.Count >= 2
            && request.Fields[0].Type == NewFieldType.Counter
            && request.Fields[0].Seed is null
            && request.Fields[0].Increment is null
            && request.Fields.Skip(1).All(static f =>
                !f.AutoIncr
                && f.Type is NewFieldType.Byte
                    or NewFieldType.Short
                    or NewFieldType.Double
                    or NewFieldType.DateTime
                    or NewFieldType.Text);
        bool deferDaoObjectsCountsToClose = request.Route == SchemaRoute.Dao
            && !exclusiveSession
            && workspace.Depth == 0
            && !suppressDeferredTableDefAppend
            && !deferCatalogCountsAfterQueryDef
            && (!daoWithDraftIndexes || deferDaoDraftIndexes)
            && !daoUpdatesObjectsCountsLive;
        bool deferDaoAcesCountsToClose = request.Route == SchemaRoute.Dao
            && !exclusiveSession
            && workspace.Depth == 0
            && !suppressDeferredTableDefAppend
            && !deferCatalogCountsAfterQueryDef
            && (!daoWithDraftIndexes || deferDaoDraftIndexes);
        bool deferCatalogCounts = !suppressDeferredTableDefAppend && (deferCatalogCountsAfterQueryDef || deferDaoObjectsCountsToClose);
        bool deferAcesCounts = !suppressDeferredTableDefAppend && (deferCatalogCountsAfterQueryDef || deferDaoAcesCountsToClose);
        bool allowSharedDaoBigIntWithReserved = request.Route == SchemaRoute.Dao
            && !exclusiveSession
            && !isJet4MdbCreate
            && request.AllIndexes.Count == 0
            && preparedFks.Count == 0
            && !request.Fields.Any(static f => f.Expression is not null)
            && request.Fields.Any(static f => f.Type == NewFieldType.BigInt)
            && !request.Fields.Any(static f => f.Type == NewFieldType.DateTime2);
        bool allowedWithReserved =
            (request.Route is SchemaRoute.Sql or SchemaRoute.Ado && !request.IsMakeTable)
            || (hasDefault && preparedFks.Count == 0 && !hasExtendedType)
            || (request.IsMakeTable && preparedFks.Count == 0 && !request.Fields.Any(f => f.Required))
            || allowSharedDaoBigIntWithReserved
            || (request.Route == SchemaRoute.Dao
                && !hasExtendedType
                && preparedFks.Count == 0
                && (request.AllIndexes.Count == 0
                    || (deferDaoDraftIndexes
                        && (absorbedDeferred is { Kind: DeferredCatalogCommitKind.TableDefAppend or DeferredCatalogCommitKind.DraftTableDefIndexes } || flushedPriorDeferred))))
            || deferCatalogCountsAfterQueryDef;
        if (sessionReserved.Count > 0 && !allowedWithReserved)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"CREATE TABLE {request.Name} (route={request.Route}, fk={preparedFks.Count > 0}, ext={hasExtendedType}, required={request.Fields.Any(f => f.Required)}, default={hasDefault}) while a session page-1 extent reservation is pending is not recorded"),
                default,
                effectivePageCount,
                PublishedAny: flushedPriorDeferred);
        }
        if (hasDefault && sessionReserved.Count == 0 && workspace.HasGlobalMapActivity(_cache))
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"ADO CREATE TABLE {request.Name} with DEFAULT after prior global-map activity with no pending session extent reservation is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-create-ado-accdb, ddl-default-create-ado-mdb)"),
                default,
                effectivePageCount,
                PublishedAny: flushedPriorDeferred);
        }
        bool allowSharedRollbackExtent =
            !isAdox
            && !isJet4MdbCreate
            && workspace.Depth == 0
            && request.Route == SchemaRoute.Sql
            && !request.IsMakeTable
            && preparedFks.Count == 0
            && request.CheckConstraint is null
            && !hasExtendedType
            && !request.Fields.Any(f => f.Required);
        if (allowSharedRollbackExtent && sessionReserved.Count == 0)
        {
            sessionReserved = workspace.SessionReservedPages(_cache, includeSharedRollbackExtent: true);
        }
        bool useSessionExtentReservation =
            !isAdox
            && workspace.Depth == 0
            && !workspace.HasGlobalMapAllocationOrReservation(_cache)
            && sessionReserved.Count == 0
            && (((request.Route is SchemaRoute.Sql or SchemaRoute.Ado)
                    && (hasDefault
                        || preparedFks.Count > 0
                        || request.CheckConstraint is not null
                        || (!exclusiveSession
                            && (request.AllIndexes.Count == 0
                                || ((request.AllIndexes.All(i => i.PrimaryKey)
                                        || (request.AllIndexes.Count == 1 && !request.AllIndexes[0].PrimaryKey && request.AllIndexes[0].Unique))
                                    && _catalog.LocalTables(_d).All(e => (e.Flags & unchecked((int)0x80000002)) != 0 || e.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)))
                                || request.Fields.Any(f => f.Required || f.Type == NewFieldType.Guid)
                                || (request.Route == SchemaRoute.Sql && isJet4MdbCreate)
                                || workspace.ReleasesAtClose(_cache)))))
                || (request.Route == SchemaRoute.Dao && !exclusiveSession && (!daoWithDraftIndexes || deferDaoDraftIndexes))
                || deferCatalogCountsAfterQueryDef);
        if (daoWithDraftIndexes && workspace.IsExclusiveSession(_cache) && isJet4MdbCreate)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append with draft indexes in an exclusive session is not recorded (evidence/r-q52-ddl-make-domain/dao-idx-empty-accdb, dao-idx-empty-mdb record shared sessions)"), default, effectivePageCount, PublishedAny: flushedPriorDeferred);
        }
        CreateTableRequest compileRequest = daoWithDraftIndexes ? request with { Indexes = null } : request;
        ulong extent = effectivePageCount;
        uint tdefPage = 0;
        RowId objectRow = default;
        bool allowSqlSinglePkSharedLval = request.Route == SchemaRoute.Sql
            && !request.HasForeignKeys
            && !hasDefault
            && request.CheckConstraint is null
            && (request.AllIndexes.Count == 0 || (request.AllIndexes.Count == 1 && request.AllIndexes[0].PrimaryKey && request.AllIndexes[0].Fields.Count == 1));
        bool allowAdoPkUniqueNotNullSharedLval = workspace.Depth == 0 && IsRecordedAdoPkUniqueNotNullShape(request, exclusiveSession);
        bool allowFkNotNullSharedLval = workspace.Depth == 0
            && !exclusiveSession
            && preparedFks.Count == 1
            && request.Route is SchemaRoute.Sql or SchemaRoute.Ado
            && !hasDefault
            && request.CheckConstraint is null
            && request.Fields.Any(static f => f.Required);
        bool allowSql3010NonContiguousReserved = !isAdox
            && !exclusiveSession
            && !isJet4MdbCreate
            && workspace.Depth == 0
            && request.Route == SchemaRoute.Sql
            && !request.IsMakeTable
            && preparedFks.Count == 0
            && request.CheckConstraint is null
            && !hasExtendedType
            && !request.Fields.Any(f => f.Required)
            && request.AllIndexes.Count == 0
            && workspace.HasPendingSql3010ReservedGap(_cache);
        bool allowAdoTxnDdlNonContiguousReserved = !isAdox
            && !exclusiveSession
            && !isJet4MdbCreate
            && workspace.Depth == 1
            && request.Route == SchemaRoute.Ado
            && !request.IsMakeTable
            && workspace.HasPendingTxnDdlReservedGap(_cache);
        bool allowDaoSharedLvalSpill = workspace.Depth == 0 && !isJet4MdbCreate && request.Route == SchemaRoute.Dao && request.AllIndexes.Count == 0;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTable(p, compileRequest, preparedFks, dateCreateBits, dateUpdateBits, initialLvProp: null, firstDaoStep: request.Route == SchemaRoute.Dao && daoSteps.Count > 0 ? daoSteps[0] : null, out tdefPage, out _, out objectRow, out _, out extent, absorbedDeferred, sessionReserved, useSessionExtentReservation, deferCatalogCounts: deferCatalogCounts, allowNonContiguousReserved: allowSql3010NonContiguousReserved || allowAdoTxnDdlNonContiguousReserved || (!isAdox && workspace.AllowNonContiguousReserved(_cache) && (allowSharedRollbackExtent || (!request.IsMakeTable && !exclusiveSession && (workspace.Depth == 0 ? request.Route is SchemaRoute.Sql or SchemaRoute.Ado : (request.Route is SchemaRoute.Sql or SchemaRoute.Dao || (!isJet4MdbCreate && request.Route == SchemaRoute.Ado)))))), allowSharedLvalPage: request.Route == SchemaRoute.Dao || exclusiveSession || isAdox || allowSqlSinglePkSharedLval || allowAdoPkUniqueNotNullSharedLval || allowFkNotNullSharedLval, deferAcesCounts: deferAcesCounts, reusableExtentSession: !isAdox && workspace.Depth == 0 && !exclusiveSession && workspace.HasReusableExtentSession(_cache), allowPastExtentGap: !exclusiveSession, basePageCount: effectivePageCount, allowSharedLvalSpill: allowDaoSharedLvalSpill),
            allowPendingDeferredKind: absorbedDeferred?.Kind,
            baseExtentPages: effectivePageCount);
        if (!accepted.Accepted)
        {
            return new SchemaOutcome(null, accepted, effectivePageCount, PublishedAny: flushedPriorDeferred);
        }
        if (workspace.Depth > 0)
        {
            workspace.RecordTxnCreatedTable(_cache, request.Name, isDao: request.Route == SchemaRoute.Dao);
        }
        bool publishedFirst = Published(accepted);
        if ((request.Route != SchemaRoute.Dao && !isAdox) || (!publishedFirst && workspace.Depth == 0))
        {
            return new SchemaOutcome(null, accepted, extent, PublishedAny: publishedFirst || flushedPriorDeferred);
        }
        if (absorbedDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        if (daoSteps.Count == 0 && !daoWithDraftIndexes)
        {
            if (deferDaoObjectsCountsToClose)
            {
                TableDefinition objectsDefZero = _catalog.ObjectTable;
                int[] objIdxIncrementsZero = [.. objectsDefZero.PhysicalIndexes.Select(i => i.Number)];
                workspace.AppendDeferredCloseEdits(_cache, [new PageEdit(objectsDefZero.FirstPage, new TableDefUniqueCountsDelta(objIdxIncrementsZero, _d, rowCountDelta: 1), PageRole.Catalog)]);
            }
            if (deferDaoAcesCountsToClose && SystemTable("MSysACEs", out _) is { } acesDefZero)
            {
                int[] aceIdxIncrementsZero = acesDefZero.PhysicalIndexes.Count > 0 ? [acesDefZero.PhysicalIndexes[0].Number] : [];
                workspace.AppendDeferredCloseEdits(_cache, [new PageEdit(acesDefZero.FirstPage, new TableDefUniqueCountsDelta(aceIdxIncrementsZero, _d, rowCountDelta: DefaultAdminSecurity.NewTableAces.Count), PageRole.Catalog)]);
            }
            // evidence/r-q46-dao-ddl-multi/cf-autoincr-accdb, cf-autoincr-mdb: AutoNumber-only table writes 0 LvProp
            // properties (no Commit 2 to force Commit 1 synchronously, so ACE's write-behind writes Commit 1 at ~500ms:
            // 0 B at after-append-return, +1 at after-append-1500ms, +1 at after-close = +2 total). Per
            // TransactionCoordinator's write-behind choice (W-05/resolution-live-rollback), CalcDb publishes Commit 1
            // synchronously at return (+1) and queues no trailing deferred TableDef commit, then writes +1 at Close,
            // matching ACE's after-append-1500ms and after-close images byte-for-byte.
            return new SchemaOutcome(null, accepted, extent, PublishedAny: publishedFirst);
        }
        for (int s = isAdox ? 0 : 1; s < daoSteps.Count; s++)
        {
            DaoPropertyStep propStep = daoSteps[s];
            ulong published = extent;
            IReadOnlyList<uint> stepReserved = workspace.SessionReservedPages(_cache);
            AcceptOutcome step = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDaoPropertyStep(p, objectRow, propStep, dateUpdateBits, published, sessionReserved: stepReserved, useSessionExtentReservation: false, allowSharedLvalPage: request.Route == SchemaRoute.Dao || exclusiveSession || daoWithDraftIndexes || isAdox, out extent, allowSharedLvalSpill: allowDaoSharedLvalSpill, reusableExtentSession: !isAdox && workspace.Depth == 0 && !exclusiveSession && workspace.HasReusableExtentSession(_cache)));
            bool stepOk = workspace.Depth > 0 ? step.Accepted : Published(step);
            if (!stepOk)
            {
                // The table row and the commits before this one are published: the table exists, and the outcome names
                // the step that failed with the extent the file has now.
                string why = step.Detail ?? step.Error?.Describe() ?? step.Open.ToString();
                return new SchemaOutcome(
                    null,
                    accepted with
                    {
                        Error = step.Error,
                        Open = step.Open == MutationOpen.None && step.Error is null ? MutationOpen.Publication : step.Open,
                        Detail = $"DAO TableDefs.Append of {request.Name}: commit {s + 1} of {daoSteps.Count} (LvProp step for field {propStep.FieldName}) failed after the table row was published: {why}",
                    },
                    Math.Max(published, _cache.KnownExtentPages),
                    PublishedAny: publishedFirst);
            }
        }
        if (workspace.Depth > 0)
        {
            // 4nfc (evidence/r-q28-schema-write-open/txn-dao-append-1-commit, txn-dao-append-3-commit,
            // evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-accdb, dao-ddl-begintrans-mdb):
            // inside depth-1 BeginTrans, all LvProp steps join the overlay and CommitTrans publishes them in one commit
            // with no trailing deferred TableDef commit.
            return new SchemaOutcome(null, accepted, extent, PublishedAny: false);
        }
        if (daoWithDraftIndexes)
        {
            CatalogSnapshot? reloadedCatalog = CatalogBootstrap.Open(_cache, _d, extent, out CatalogFailure? reloadFail);
            if (reloadedCatalog is null)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"DAO TableDefs.Append of {request.Name}: catalog reload before draft index failed: {reloadFail}"), extent, PublishedAny: true);
            }
            var idxWriter = new SchemaWriter(_cache, _d, reloadedCatalog, extent, _sortOrder, _overlay);
            if (deferDaoDraftIndexes)
            {
                // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1
                // after-shared-1ix-open, after-shared-2ix-open, after-shared-close) and r-q52/dao-idx-empty-accdb:
                // queue the 1-2 draft indexes into DeferredCatalogCommit so open-session snapshots match ACE 16's
                // write-behind disk image, a consecutive burst TableDefs.Append absorbs them into Commit 1 (+0 commits),
                // and Database.Close (or any intervening write) flushes them in 1 commit before the Close commit.
                IReadOnlyList<uint> afterStepsReserved = workspace.SessionReservedPages(_cache);
                int idxCount = request.AllIndexes.Count;
                bool contiguousReserved = afterStepsReserved.Count >= idxCount;
                for (int i = 0; contiguousReserved && i < idxCount; i++)
                {
                    if (afterStepsReserved[i] != extent + (ulong)i)
                    {
                        contiguousReserved = false;
                    }
                }
                if (!contiguousReserved)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"DAO TableDefs.Append of {request.Name}: reserved extent lacks {idxCount} contiguous page(s) at {extent} for deferred draft indexes"), extent, PublishedAny: true);
                }
                uint[] leafPages = [.. afterStepsReserved.Take(idxCount)];
                if (!idxWriter.TryBuildDraftIndexesPlan(request.Name, request.AllIndexes, leafPages, out List<PageEdit> deferredIdxEdits, out List<LockResource> deferredIdxFootprint, out string? planFail))
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"DAO TableDefs.Append of {request.Name}: deferred draft index plan failed: {planFail}"), extent, PublishedAny: true);
                }
                if (deferDaoObjectsCountsToClose)
                {
                    TableDefinition draftObjectsDef = _catalog.ObjectTable;
                    int[] draftObjIdxIncrements = [.. draftObjectsDef.PhysicalIndexes.Select(i => i.Number)];
                    workspace.AppendDeferredCloseEdits(_cache, [new PageEdit(draftObjectsDef.FirstPage, new TableDefUniqueCountsDelta(draftObjIdxIncrements, _d, rowCountDelta: 1), PageRole.Catalog)]);
                }
                if (deferDaoAcesCountsToClose && SystemTable("MSysACEs", out _) is { } draftAcesDef)
                {
                    int[] draftAceIdxIncrements = draftAcesDef.PhysicalIndexes.Count > 0 ? [draftAcesDef.PhysicalIndexes[0].Number] : [];
                    workspace.AppendDeferredCloseEdits(_cache, [new PageEdit(draftAcesDef.FirstPage, new TableDefUniqueCountsDelta(draftAceIdxIncrements, _d, rowCountDelta: DefaultAdminSecurity.NewTableAces.Count), PageRole.Catalog)]);
                }
                workspace.SetDeferredCatalogCommit(
                    _cache,
                    new DeferredCatalogCommit(
                        deferredIdxEdits,
                        deferredIdxFootprint,
                        Kind: DeferredCatalogCommitKind.DraftTableDefIndexes,
                        QueuedAt: workspace.Clock(),
                        PendingTableDefPage: tdefPage,
                        ConsumedReservedPages: leafPages));
                return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
            }
            if (exclusiveSession)
            {
                // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1
                // after-excl-1ix-close, after-excl-close) and r-q75/excl-ddl-alter-column-and-drop-counter-accdb:
                // exclusive ACCDB attaches all 1-2 draft indexes in ONE commit (+1 on 0xE00), then Close adds +1.
                SchemaOutcome batchOutcome = idxWriter.AttachExclusiveDraftIndexes(workspace, request.Name, request.AllIndexes);
                extent = Math.Max(extent, batchOutcome.ExtentPages);
                if (!batchOutcome.Succeeded)
                {
                    return new SchemaOutcome(batchOutcome.Refused, batchOutcome.Accepted, extent, PublishedAny: true);
                }
                return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
            }
            foreach (NewIndex draftIdx in request.AllIndexes)
            {
                SchemaOutcome idxOutcome = idxWriter.CreateIndex(workspace, new CreateIndexRequest(request.Name, draftIdx, SchemaRoute.Dao), dateUpdateBits, acceptsError, fromDraftTableCreate: true);
                extent = Math.Max(extent, idxOutcome.ExtentPages);
                if (!idxOutcome.Succeeded)
                {
                    return new SchemaOutcome(idxOutcome.Refused, idxOutcome.Accepted, extent, PublishedAny: true);
                }
            }
            return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
        }
        if (suppressDeferredTableDefAppend || isAdox)
        {
            if (isAdox)
            {
                workspace.MarkCloseCommitRequired(_cache);
            }
            return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
        }
        List<PageEdit> deferredTdefEdits = [new PageEdit(tdefPage, NoOpPageDelta.Instance, PageRole.Catalog)];
        List<LockResource> deferredTdefFootprint = [new LockResource(tdefPage, LockPurpose.TableDef)];
        if (deferCatalogCounts)
        {
            TableDefinition objectsDef = _catalog.ObjectTable;
            int[] objIdxIncrements = [.. objectsDef.PhysicalIndexes.Select(i => i.Number)];
            var objCountEdit = new PageEdit(objectsDef.FirstPage, new TableDefUniqueCountsDelta(objIdxIncrements, _d, rowCountDelta: 1), PageRole.Catalog);
            if (deferCatalogCountsAfterQueryDef)
            {
                deferredTdefEdits.Add(objCountEdit);
                deferredTdefFootprint.Add(new LockResource(objectsDef.FirstPage, LockPurpose.TableDef));
            }
            else
            {
                // evidence/r-q49-dt2-draftprops/draft-field-defaults-*, draft-field-attrs-ordpos-*, draft-props-errors-*:
                // MSysObjects TableDef counts for tables without DefaultValue/ValidationRule/Expression/BigInt/DateTime2
                // defer until Database.Close (not flushed by the 1500 ms deferred-TableDef pause).
                workspace.AppendDeferredCloseEdits(_cache, [objCountEdit]);
            }
        }
        if (deferAcesCounts && SystemTable("MSysACEs", out _) is { } acesDef)
        {
            int[] aceIdxIncrements = acesDef.PhysicalIndexes.Count > 0 ? [acesDef.PhysicalIndexes[0].Number] : [];
            var aceCountEdit = new PageEdit(acesDef.FirstPage, new TableDefUniqueCountsDelta(aceIdxIncrements, _d, rowCountDelta: DefaultAdminSecurity.NewTableAces.Count), PageRole.Catalog);
            if (deferCatalogCountsAfterQueryDef)
            {
                deferredTdefEdits.Add(aceCountEdit);
                deferredTdefFootprint.Add(new LockResource(acesDef.FirstPage, LockPurpose.TableDef));
            }
            else
            {
                // evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb: MSysACEs TableDef counts defer until
                // Database.Close and fold into the extent-return Close commit (+1 total on 0xE02 at Close).
                workspace.AppendDeferredCloseEdits(_cache, [aceCountEdit]);
            }
        }
        workspace.SetDeferredCatalogCommit(
            _cache,
            new DeferredCatalogCommit(
                deferredTdefEdits,
                deferredTdefFootprint,
                Kind: DeferredCatalogCommitKind.TableDefAppend,
                QueuedAt: workspace.Clock(),
                PendingTableDefPage: tdefPage));
        return new SchemaOutcome(null, accepted, extent, PublishedAny: true);
    }

    /// <summary>
    /// Failed shared-session DAO <c>TableDefs.Append</c> rollback matching all 7 error cases of
    /// <c>evidence/r-q49-dt2-draftprops/draft-props-errors-accdb</c> (pages 44–61) and
    /// <c>draft-props-errors-mdb</c> (pages 21–38):
    /// <list type="bullet">
    /// <item><see cref="DaoDraftFailStage.BeforeFieldAdded"/> (<c>E_AutoText</c> 3001, <c>E_TwoAuto</c> 3090,
    /// <c>E_Text256</c> 3017) with 0 prefix LvProp steps: single commit creating + dropping TDEF
    /// (<c>DefinitionLength = 0x0FF8</c> when 0 columns) and map page (2 deleted rows), inserting + deleting
    /// <c>MSysObjects</c> and <c>MSysACEs</c>, draining prior deferred close counts, and queueing pages in
    /// <see cref="PhysicalChange.ReleasedAtClose"/>.</item>
    /// <item><see cref="DaoDraftFailStage.DuringFieldProperty"/> (<c>E_FValSyn</c> 3320, <c>E_FValCross</c> 3783,
    /// <c>E_BadDefSyn</c> 3320): commits prefix fields + failing field's <c>Required=False</c> (spilling LvProp LVAL on
    /// <c>E_FValCross</c>), then shrinks TDEF in-place (preserving leftover column tail with <c>00 00</c> after
    /// <c>FF FF</c>), drops TDEF (<c>0x08</c>), deletes <c>MSysObjects</c> (releasing emptied LVAL page <c>0x09</c>),
    /// deletes <c>MSysACEs</c> and map rows, and drains prior deferred close counts.</item>
    /// <item><see cref="DaoDraftFailStage.DuringTableProperty"/> (<c>E_TdValMiss</c> 3799): commits all fields, then
    /// drops TDEF intact (<c>0x08</c>) with the same catalog cleanup.</item>
    /// </list>
    /// </summary>
    private SchemaOutcome CreateTableDaoDraftErrorRollback(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        DaoDraftErrorInfo draftError,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        SchemaRefusal refused)
    {
        if (workspace.Depth > 0 || workspace.IsExclusiveSession(_cache) || request.AllIndexes.Count > 0 || request.HasForeignKeys)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback outside shared depth-0 non-indexed session is not recorded (r-q49-dt2-draftprops/draft-props-errors-*)"),
                default,
                _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace) || workspace.HasDeferredDeleteCounts(_cache) || workspace.PendingRolledBackPages(_cache).Count > 0)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback while pending catalog close edits, deferred delete counts, or rolled-back pages exist is not recorded"),
                default,
                _pageCount);
        }
        if (sessionReserved.Count < 2)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback without an active 32-page session extent reservation ({sessionReserved.Count} reserved pages) is not recorded (r-q49-dt2-draftprops/draft-props-errors-*)"),
                default,
                _pageCount);
        }
        DeferredCatalogCommit? absorbedDeferred = null;
        bool flushedPriorDeferred = false;
        if (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred))
        {
            if (priorDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback while a non-TableDefAppend deferred catalog commit is pending is not recorded"),
                    default,
                    _pageCount);
            }
            if (priorDeferred.QueuedAt is { } queuedAt)
            {
                TimeSpan elapsed = workspace.Clock() - queuedAt;
                if (elapsed < TransactionCoordinator.ObservedSameBurstMax)
                {
                    absorbedDeferred = priorDeferred;
                }
                else if (elapsed >= TransactionCoordinator.ObservedNewBurstMin)
                {
                    (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                    if (flushOpen != MutationOpen.None)
                    {
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                    }
                    flushedPriorDeferred = true;
                    sessionReserved = workspace.SessionReservedPages(_cache);
                }
                else
                {
                    return new SchemaOutcome(
                        null,
                        new AcceptOutcome(
                            false,
                            null,
                            MutationOpen.CommitBurstGap,
                            $"elapsed {elapsed.TotalSeconds:F3} s since the previous DAO TableDefs.Append falls in the unobserved [{TransactionCoordinator.ObservedSameBurstMax.TotalSeconds:F2} s, {TransactionCoordinator.ObservedNewBurstMin.TotalSeconds:F1} s) deferred-TableDef window"),
                        _pageCount);
                }
            }
            else
            {
                absorbedDeferred = priorDeferred;
            }
        }
        IReadOnlyList<PageEdit> drainedCloseEdits = workspace.PeekDeferredCloseEdits(_cache);
        const bool reserveExtent = false;

        if (draftError.Stage == DaoDraftFailStage.BeforeFieldAdded)
        {
            NewField[] prefix = [.. request.Fields.Take(draftError.FailingFieldIndex)];
            if (prefix.Any(static f => f.Expression is not null || f.Type is NewFieldType.Memo or NewFieldType.Ole or NewFieldType.BigInt or NewFieldType.DateTime2 || f.OrdinalPosition is not null))
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback with Memo/OLE/Calculated/Extended/OrdinalPosition prefix is not recorded"),
                    default,
                    _pageCount,
                    PublishedAny: flushedPriorDeferred);
            }
            List<DaoPropertyStep> prefixSteps = BuildDaoPropertySteps(prefix);
            if (prefixSteps.Count > 0)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback after {prefixSteps.Count} committed LvProp prefix step(s) is not recorded (r-q49-dt2-draftprops/draft-props-errors-* records 0-step prefixes)"),
                    default,
                    _pageCount,
                    PublishedAny: flushedPriorDeferred);
            }
            CreateTableRequest prefixReq = request with { Fields = prefix, ValidationRule = null, ValidationText = null, RuleBinder = null };
            ulong extent = _pageCount;
            AcceptOutcome combined = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileCreateAndDropDaoTable(
                    p,
                    prefixReq,
                    dateCreateBits,
                    dateUpdateBits,
                    absorbedDeferred,
                    drainedCloseEdits,
                    sessionReserved,
                    reserveExtent,
                    out extent),
                allowPendingDeferredKind: absorbedDeferred?.Kind,
                baseExtentPages: _pageCount);
            if (!Published(combined))
            {
                return new SchemaOutcome(null, combined, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (absorbedDeferred is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            if (drainedCloseEdits.Count > 0)
            {
                workspace.ClearDeferredCloseEdits(_cache);
            }
            return new SchemaOutcome(refused, combined, extent, PublishedAny: true);
        }

        if (draftError.Stage is DaoDraftFailStage.DuringFieldProperty or DaoDraftFailStage.DuringTableProperty)
        {
            bool shrinkLastColumn = draftError.Stage == DaoDraftFailStage.DuringFieldProperty;
            int addedCount = shrinkLastColumn ? draftError.FailingFieldIndex + 1 : request.Fields.Count;
            NewField[] addedFields = new NewField[addedCount];
            for (int i = 0; i < addedCount; i++)
            {
                NewField src = request.Fields[i];
                if (src.Expression is not null || src.Type is NewFieldType.Memo or NewFieldType.Ole or NewFieldType.BigInt or NewFieldType.DateTime2 || src.OrdinalPosition is not null)
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback with Memo/OLE/Calculated/Extended/OrdinalPosition column '{src.Name}' is not recorded"),
                        default,
                        _pageCount,
                        PublishedAny: flushedPriorDeferred);
                }
                if (shrinkLastColumn && i == addedCount - 1)
                {
                    int propCount = (src.DefaultValue is not null ? 1 : 0) + (src.ValidationRule is not null ? 1 : 0) + (src.ValidationText is not null ? 1 : 0);
                    if (src.Type != NewFieldType.Long || src.Required || src.AllowZeroLength || propCount != 1 || src.ValidationText is not null)
                    {
                        return new SchemaOutcome(
                            new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback on non-Long, Required/AZL, or multi-property failing field '{src.Name}' is not recorded (r-q49-dt2-draftprops/draft-props-errors-* records single DefaultValue or ValidationRule on Long)"),
                            default,
                            _pageCount,
                            PublishedAny: flushedPriorDeferred);
                    }
                    addedFields[i] = src with { DefaultValue = null, ValidationRule = null, ValidationText = null };
                }
                else
                {
                    if (src.Type != NewFieldType.Long || src.Required || src.AllowZeroLength || src.DefaultValue is not null || src.ValidationRule is not null || src.ValidationText is not null)
                    {
                        return new SchemaOutcome(
                            new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback with decorated or non-Long prefix column '{src.Name}' is not recorded (r-q49-dt2-draftprops/draft-props-errors-* records plain Long prefix columns)"),
                            default,
                            _pageCount,
                            PublishedAny: flushedPriorDeferred);
                    }
                    addedFields[i] = src;
                }
            }
            CreateTableRequest addedReq = request with { Fields = addedFields, ValidationRule = null, ValidationText = null, RuleBinder = null };
            List<DaoPropertyStep> steps = BuildDaoPropertySteps(addedReq.Fields);
            if (steps.Count == 0)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"DAO TableDefs.Append error {draftError.Error} rollback with 0 LvProp steps is not recorded"),
                    default,
                    _pageCount,
                    PublishedAny: flushedPriorDeferred);
            }
            if (CheckLvPropSteps(addedReq, steps, allowMultiLvalWrite: true, allowWithIndexesAndSharedLval: false, sessionReserved: sessionReserved, allowSharedLval: true) is { } lvRefusal)
            {
                return new SchemaOutcome(lvRefusal, default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            ulong extent = _pageCount;
            uint tdefPage = 0;
            uint mapPage = 0;
            RowId objectRow = default;
            List<RowId> aceRows = [];
            AcceptOutcome createStep = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileCreateTable(
                    p,
                    addedReq,
                    preparedFks: [],
                    dateCreateBits,
                    dateUpdateBits,
                    initialLvProp: null,
                    firstDaoStep: steps[0],
                    out tdefPage,
                    out mapPage,
                    out objectRow,
                    out aceRows,
                    out extent,
                    absorbedDeferred: absorbedDeferred,
                    sessionReserved: sessionReserved,
                    useSessionExtentReservation: reserveExtent,
                    deferCatalogCounts: false,
                    allowSharedLvalPage: true,
                    deferAcesCounts: false,
                    unfinalizedLastColumnId: shrinkLastColumn),
                allowPendingDeferredKind: absorbedDeferred?.Kind,
                baseExtentPages: _pageCount);
            if (!Published(createStep))
            {
                return new SchemaOutcome(null, createStep, _pageCount);
            }
            if (absorbedDeferred is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            for (int s = 1; s < steps.Count; s++)
            {
                DaoPropertyStep propStep = steps[s];
                ulong published = extent;
                IReadOnlyList<uint> stepReserved = workspace.SessionReservedPages(_cache);
                AcceptOutcome step = workspace.AcceptSchemaChange(
                    _cache,
                    ObjectSemantics,
                    p => CompileDaoPropertyStep(p, objectRow, propStep, dateUpdateBits, published, sessionReserved: stepReserved, useSessionExtentReservation: false, allowSharedLvalPage: true, out extent));
                if (!Published(step))
                {
                    return new SchemaOutcome(null, step, Math.Max(published, _cache.KnownExtentPages), PublishedAny: true);
                }
            }
            TableDefSpec? shrunkSpec = null;
            if (shrinkLastColumn)
            {
                TableDefSpec addedSpec = Spec(addedReq, mapPage);
                List<ColumnSpec> keptCols = [.. addedSpec.Columns.Take(addedSpec.Columns.Count - 1)];
                ushort keptVars = (ushort)keptCols.Count(static c => (c.Flags & 0x01) == 0);
                shrunkSpec = addedSpec with
                {
                    MaxColumns = (ushort)addedSpec.Columns.Count,
                    VariableColumns = keptVars,
                    Columns = keptCols,
                };
            }
            ulong publishedBeforeDrop = extent;
            AcceptOutcome dropStep = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDropCreatedTable(
                    p,
                    tdefPage,
                    mapPage,
                    objectRow,
                    aceRows,
                    publishedBeforeDrop,
                    queueReleasedAtClose: true,
                    shrunkTableDefSpec: shrunkSpec,
                    extraCloseEdits: drainedCloseEdits,
                    catalogDelete: true));
            if (!Published(dropStep))
            {
                return new SchemaOutcome(null, dropStep, Math.Max(publishedBeforeDrop, _cache.KnownExtentPages), PublishedAny: true);
            }
            if (drainedCloseEdits.Count > 0)
            {
                workspace.ClearDeferredCloseEdits(_cache);
            }
            return new SchemaOutcome(refused, dropStep, extent, PublishedAny: true);
        }

        return new SchemaOutcome(new SchemaRefusal(null, $"unhandled DAO draft error stage {draftError.Stage}"), default, _pageCount);
    }

    /// <summary>
    /// Colliding SQL or ADO <c>CREATE TABLE</c> (evidence/r-q28-schema-write-open/pair-sql-Aa-aA, pair-sql-fe-FE,
    /// pair-sql-nfc-nfd, pair-sql-ae-lig, pair-sql-sz-ss, pair-ado-Aa-aA, pair-ado-fe-FE, pair-ado-nfc-nfd,
    /// pair-ado-ae-lig, pair-ado-sz-ss): every colliding record has the exact same <c>after-close</c> file
    /// (SHA-256 <c>ba316904...</c>): page 0 offset 3586 <c>00 -&gt; 02</c> (two commits), page 2 (<c>MSysObjects</c>
    /// TableDef) offsets 67 and 79 (<c>UniqueEntryCount</c> of physical indexes 0 and 1) <c>12 -&gt; 13</c> with
    /// <c>RowCount</c> unchanged, page 3 (<c>MSysACEs</c> TableDef) offset 67 (<c>UniqueEntryCount</c> of physical
    /// index 0) <c>12 -&gt; 13</c> with <c>RowCount</c> unchanged, and every other page untouched. Page 2 and 3 hashes
    /// equal <c>pair-dao-Aa-aA</c> (whose pages are kept). Writes Commit 1 (catalog <c>UniqueEntryCount</c> increments,
    /// page 0 +1) and Commit 2 (<see cref="TransactionCoordinator.PublishCounterCommit"/>, page 0 +1) without editing
    /// page 1 or setting <see cref="PhysicalChange.ReleasedAtClose"/>, so <c>Database.Close</c> writes no third commit.
    /// Note: the records capture <c>before-open</c> and <c>after-close</c> only, not an intermediate snapshot between
    /// <c>Execute</c> and <c>Close</c> (mid-session commit timing stays Open).
    /// </summary>
    private SchemaOutcome CreateTableSqlAdoDuplicateRollback(TransactionCoordinator workspace, SchemaRefusal refused, bool allowJet4Mdb, bool allowExclusiveJet4MdbSql = false)
    {
        bool isJet4Mdb = IsJet4Mdb(PinCopy(0) ?? []);
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool isExclusive = workspace.IsExclusiveSession(_cache);
        bool exclusiveJet4MdbSql = isJet4Mdb
            && allowExclusiveJet4MdbSql
            && isExclusive;
        if (!allowJet4Mdb && isJet4Mdb && !exclusiveJet4MdbSql)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, "SQL/ADO CREATE TABLE with duplicate field in a Jet 4 MDB: page-0 and catalog-count writes are not recorded (evidence/r-q28-schema-write-open/pair-sql-*, pair-ado-* are ACCDB only; exclusive-session SQL 3380 is recorded in evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb d0faa914be.a1 calls 276, 342)"),
                default,
                _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"SQL/ADO CREATE TABLE {refused.Error} rollback inside BeginTrans: page-0 and catalog-count writes are not recorded"),
                default,
                _pageCount);
        }
        if (!isJet4Mdb && !isExclusive && sessionReserved.Count >= 2)
        {
            if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
            {
                return new SchemaOutcome(new SchemaRefusal(null, acesFailure), default, _pageCount);
            }
            int[] objectIndexes = [.. _catalog.ObjectTable.PhysicalIndexes.Select(i => i.Number)];
            int[] aceIndexes = [.. aces.PhysicalIndexes.Select(i => i.Number)];
            workspace.RecordReservedPageRollback(
                _cache,
                [sessionReserved[0], sessionReserved[1]],
                [(_catalog.ObjectTable.FirstPage, objectIndexes), (aces.FirstPage, aceIndexes)]);
            return new SchemaOutcome(refused, default, _pageCount, PublishedAny: false);
        }
        AcceptOutcome countsStep = workspace.AcceptSchemaChange(_cache, ObjectSemantics, CompileDuplicateCatalogCounts);
        if (!Published(countsStep))
        {
            return new SchemaOutcome(null, countsStep, _pageCount);
        }
        (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
        if (counterOpen != MutationOpen.None)
        {
            return new SchemaOutcome(
                null,
                countsStep with
                {
                    Open = counterOpen,
                    Detail = $"SQL/ADO CREATE TABLE duplicate-field rollback: second page-0 commit failed after catalog counts were published: {counterDetail ?? counterOpen.ToString()}",
                },
                _pageCount,
                PublishedAny: true);
        }
        return new SchemaOutcome(refused, countsStep, _pageCount, PublishedAny: true);
    }

    /// <summary>
    /// Failing ADO <c>CREATE TABLE ... DEFAULT</c> (ACE 3000 type mismatch or 3355 unrecognized field reference;
    /// <c>evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb</c>, <c>ddl-default-eval-edge-ado-mdb</c>,
    /// <c>TE_BadType</c> and <c>TE_BadCol</c>): when a session page-1 extent reservation holds at least 2 pages and the
    /// table has no indexes/FK, ACE consumes 2 reserved pages (TableDef + map page), immediately sets their free bits in
    /// page 1, increments <c>MSysObjects</c> and <c>MSysACEs</c> <c>UniqueEntryCount</c> (+1) with <c>RowCount</c>
    /// unchanged, and publishes 1 commit (+1 at page 0 offset <c>0xE02</c>) before returning 3000 or 3355. Without a
    /// prior session extent reservation (or with indexes/FK or inside <c>BeginTrans</c>), the post-failure page bytes
    /// are not recorded and are refused honestly by name.
    /// </summary>
    private SchemaOutcome CreateTableAdoDefaultErrorRollback(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        bool exclusiveSession,
        IReadOnlyList<uint> sessionReserved,
        SchemaRefusal refused)
    {
        if (exclusiveSession)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback in an exclusive session is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb)"), default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback inside BeginTrans is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb)"), default, _pageCount);
        }
        if (request.AllIndexes.Count > 0 || request.HasForeignKeys)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback on a table with indexes or FOREIGN KEY is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb records plain unindexed TE_BadType/TE_BadCol)"), default, _pageCount);
        }
        if (sessionReserved.Count < 2)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback without at least 2 pending session-reserved pages ({sessionReserved.Count} available) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb)"), default, _pageCount);
        }
        int defaultFieldCount = 0;
        for (int i = 0; i < request.Fields.Count; i++)
        {
            NewField field = request.Fields[i];
            if (field.DefaultValue is not null)
            {
                defaultFieldCount++;
            }
            if (!IsValidName(field.Name)
                || field.Required
                || field.UnicodeCompression
                || field.AllowZeroLength
                || field.Seed is not null
                || field.Increment is not null
                || field.Type is NewFieldType.Memo or NewFieldType.Ole or NewFieldType.BigInt or NewFieldType.DateTime2
                || (field.Type == NewFieldType.Text && field.Size is < 1 or > 255))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback on table '{request.Name}' with field '{field.Name}' ({field.Type}, required={field.Required}, comp={field.UnicodeCompression}) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb records plain Long tables)"), default, _pageCount);
            }
            for (int j = 0; j < i; j++)
            {
                if (FieldNameLookupClashOf(request.Fields[j].Name, field.Name, _sortOrder, out _) != FieldNameClash.None)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback combined with duplicate or undecided field name '{field.Name}' is not recorded"), default, _pageCount);
                }
            }
        }
        if (defaultFieldCount != 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO CREATE TABLE {refused.Error} DEFAULT rollback with {defaultFieldCount} DEFAULT columns (e.g. an earlier valid DEFAULT) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-eval-edge-ado-accdb, ddl-default-eval-edge-ado-mdb)"), default, _pageCount);
        }
        AcceptOutcome step = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTableDefaultErrorRollback(p, sessionReserved[0], sessionReserved[1]));
        if (!Published(step))
        {
            return new SchemaOutcome(null, step, _pageCount);
        }
        return new SchemaOutcome(refused, step, _pageCount, PublishedAny: true);
    }

    private CompiledChange CompileCreateTableDefaultErrorRollback(FileParticipant p, uint reservedPage0, uint reservedPage1)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount);
        if (allocator.Free(p.Overlay, reservedPage0, out string? freeFail0) is not { } freeEdit0)
        {
            return NotWritten(freeFail0);
        }
        if (!work.Apply(freeEdit0))
        {
            return work.NotWritten();
        }
        if (allocator.Free(p.Overlay, reservedPage1, out string? freeFail1) is not { } freeEdit1)
        {
            return NotWritten(freeFail1);
        }
        if (!work.Apply(freeEdit1))
        {
            return work.NotWritten();
        }
        TableDefinition objects = _catalog.ObjectTable;
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        int[] objectIndexes = [.. objects.PhysicalIndexes.Select(i => i.Number)];
        int[] aceIndexes = [.. aces.PhysicalIndexes.Select(i => i.Number)];
        if (!work.Apply(new PageEdit(objects.FirstPage, new TableDefUniqueCountsDelta(objectIndexes, _d), PageRole.Catalog))
            || !work.Apply(new PageEdit(aces.FirstPage, new TableDefUniqueCountsDelta(aceIndexes, _d), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        return work.Change(_cache, consumedReservedPages: [reservedPage0, reservedPage1]);
    }

    /// <summary>
    /// Draft DAO TableDefs.Append with a duplicate second field (evidence/r-q28-schema-write-open/pair-dao-a-a,
    /// pair-dao-Aa-aA, pair-dao-fe-FE, pair-dao-nfc-nfd, pair-dao-ae-lig, pair-dao-sz-ss): ACE commits the 1-field
    /// table (TableDef page, map page, MSysObjects row with field 0's inline LvProp, and 2 MSysACEs rows), then
    /// immediately drops it in a second commit (marking TableDef kind 0x08, deleting the map rows, MSysObjects row
    /// and MSysACEs rows, queueing TableDef and map pages in ReleasedAtClose so Close frees them in page 1 as commit 3),
    /// and returns 3191 from DAO.TableDef.
    /// </summary>
    private SchemaOutcome CreateTableDaoDuplicateRollback(TransactionCoordinator workspace, CreateTableRequest request, ulong dateCreateBits, ulong dateUpdateBits, SchemaRefusal refused)
    {
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append with duplicate field inside BeginTrans: not recorded (task 4nfc)"), default, _pageCount);
        }
        CreateTableRequest firstOnly = request with { Fields = [request.Fields[0]] };
        byte[] firstLvProp = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])]);
        if (firstLvProp.Length > LongValuePlan.InlinePayloadMax)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDefs.Append with duplicate field '{request.Fields[0].Name}' LvProp ({firstLvProp.Length} bytes) exceeds inline payload limit"), default, _pageCount);
        }
        ulong extent = _pageCount;
        uint tdefPage = 0;
        uint mapPage = 0;
        RowId objectRow = default;
        List<RowId> aceRows = [];
        AcceptOutcome createStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTable(p, firstOnly, preparedFks: [], dateCreateBits, dateUpdateBits, firstLvProp, firstDaoStep: null, out tdefPage, out mapPage, out objectRow, out aceRows, out extent));
        if (!Published(createStep))
        {
            return new SchemaOutcome(null, createStep, _pageCount);
        }
        ulong published = extent;
        AcceptOutcome dropStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropCreatedTable(p, tdefPage, mapPage, objectRow, aceRows, published));
        if (!Published(dropStep))
        {
            string why = dropStep.Detail ?? dropStep.Error?.Describe() ?? dropStep.Open.ToString();
            return new SchemaOutcome(
                null,
                createStep with
                {
                    Error = dropStep.Error,
                    Open = dropStep.Open == MutationOpen.None && dropStep.Error is null ? MutationOpen.Publication : dropStep.Open,
                    Detail = $"DAO TableDefs.Append of {request.Name} (duplicate field 3191 rollback): drop commit failed after the 1-field table was published: {why}",
                },
                Math.Max(published, _cache.KnownExtentPages),
                PublishedAny: true);
        }
        return new SchemaOutcome(refused, dropStep, extent, PublishedAny: true);
    }

    private SchemaOutcome CreateTableDaoGuidAutoIncrRollback(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        SchemaRefusal refused,
        bool flushedPriorDeferred = false,
        ulong basePageCount = 0)
    {
        ulong effectivePageCount = Math.Max(_pageCount, basePageCount);
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append with GUID AutoIncr inside BeginTrans is not recorded"), default, effectivePageCount, PublishedAny: flushedPriorDeferred);
        }
        CreateTableRequest firstOnly = request with { Fields = [request.Fields[0]] };
        byte[] firstLvProp = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])]);
        if (firstLvProp.Length > LongValuePlan.InlinePayloadMax)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDefs.Append with GUID AutoIncr field '{request.Fields[0].Name}' LvProp ({firstLvProp.Length} bytes) exceeds inline payload limit"), default, effectivePageCount, PublishedAny: flushedPriorDeferred);
        }
        bool reserveExtent = !workspace.IsExclusiveSession(_cache)
            && !workspace.HasGlobalMapAllocationOrReservation(_cache)
            && sessionReserved.Count == 0;
        ulong extent = effectivePageCount;
        uint tdefPage = 0;
        uint mapPage = 0;
        RowId objectRow = default;
        List<RowId> aceRows = [];
        AcceptOutcome createStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTable(
                p,
                firstOnly,
                preparedFks: [],
                dateCreateBits,
                dateUpdateBits,
                firstLvProp,
                firstDaoStep: null,
                out tdefPage,
                out mapPage,
                out objectRow,
                out aceRows,
                out extent,
                sessionReserved: sessionReserved,
                useSessionExtentReservation: reserveExtent,
                basePageCount: effectivePageCount));
        if (!Published(createStep))
        {
            return new SchemaOutcome(null, createStep, effectivePageCount, PublishedAny: flushedPriorDeferred);
        }
        ulong published = extent;
        AcceptOutcome dropStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropCreatedTable(p, tdefPage, mapPage, objectRow, aceRows, published));
        if (!Published(dropStep))
        {
            string why = dropStep.Detail ?? dropStep.Error?.Describe() ?? dropStep.Open.ToString();
            return new SchemaOutcome(
                null,
                createStep with
                {
                    Error = dropStep.Error,
                    Open = dropStep.Open == MutationOpen.None && dropStep.Error is null ? MutationOpen.Publication : dropStep.Open,
                    Detail = $"DAO TableDefs.Append of {request.Name} (GUID AutoIncr 3001 rollback): drop commit failed after the 1-field table was published: {why}",
                },
                Math.Max(published, _cache.KnownExtentPages),
                PublishedAny: true);
        }
        return new SchemaOutcome(refused, dropStep, extent, PublishedAny: true);
    }

    private SchemaOutcome CreateTableDaoCalculatedRollback(
        TransactionCoordinator workspace,
        CreateTableRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        SchemaRefusal refused)
    {
        if (workspace.Depth > 0 || request.RuleBinder is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append failing 3859 outside depth 0 is not recorded"), default, _pageCount);
        }
        bool hasPendingDeferred = workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred);
        if (hasPendingDeferred
            && (!workspace.IsExclusiveSession(_cache)
                || priorDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend
                || refused.Error != 3859))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append failing 3859 while a deferred catalog commit is pending is not recorded (2cc45b2b5b.a1)"), default, _pageCount);
        }
        ValidateCalculatedFields(request, Spec(request, 0), request.RuleBinder, out int badIdx);
        if (badIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append failing 3859 has no failing calculated field index"), default, _pageCount);
        }
        bool useSingleLongHelper = badIdx == 1
            && request.Fields[0].Expression is null
            && request.Fields[0].Type == NewFieldType.Long
            && !request.Fields[0].Required
            && !request.Fields[0].AllowZeroLength
            && request.Fields[0].DefaultValue is null
            && request.Fields[0].ValidationRule is null
            && request.AllIndexes.Count == 0;
        NewField[] prefix = [];
        CreateTableRequest? prefixRequest = null;
        byte[]? prefixLvProp = null;
        if (badIdx == 0)
        {
            if (!workspace.IsExclusiveSession(_cache) || request.AllIndexes.Count > 0 || request.HasForeignKeys)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append failing 3859 on field 0 in a shared/indexed/FK session has no kept-page rollback record"), default, _pageCount);
            }
        }
        else if (useSingleLongHelper)
        {
            byte[] firstLvProp = PropertyBlob.Encode([new PropertyMap(PropertySectionKind.ColumnValues, request.Fields[0].Name, [DaoFieldRequired])]);
            if (firstLvProp.Length > LongValuePlan.InlinePayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDefs.Append with GUID AutoIncr field '{request.Fields[0].Name}' LvProp ({firstLvProp.Length} bytes) exceeds inline payload limit"), default, _pageCount);
            }
        }
        else
        {
            prefix = [.. request.Fields.Take(badIdx)];
            if (prefix.Any(f => f.Expression is not null || f.Type is NewFieldType.Memo or NewFieldType.Ole) || request.AllIndexes.Count > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDefs.Append failing 3859 at field index {badIdx} with calculated/LVAL/indexed prefix is not recorded"), default, _pageCount);
            }
            prefixRequest = request with { Fields = prefix, RuleBinder = null };
            List<DaoPropertyStep> prefixSteps = BuildDaoPropertySteps(prefixRequest.Fields);
            prefixLvProp = prefixSteps.Count > 0 ? PropertyBlob.Encode(prefixSteps[^1].Names, prefixSteps[^1].Maps) : null;
        }

        // All upfront refusal checks passed: flush pending exclusive TableDefAppend commit before rollback writes
        // (evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete 6e2891041b.a1 call 41, after-accdb-setup-close).
        bool flushedPriorDeferred = false;
        ulong effectivePageCount = _pageCount;
        if (hasPendingDeferred)
        {
            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
            if (flushOpen != MutationOpen.None)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), effectivePageCount);
            }
            flushedPriorDeferred = true;
            sessionReserved = workspace.SessionReservedPages(_cache);
            effectivePageCount = Math.Max(effectivePageCount, _cache.KnownExtentPages);
        }

        if (badIdx == 0)
        {
            // evidence/r-q61-ready-gate/calc-excl-and-eval-errors-accdb (2cc45b2b5b.a1, calc-excl-bad0.accdb and CDbad0b):
            // exclusive field-0 3859 writes a 0-field TableDef + Map with LvProp=null (+1) and immediately drops it
            // without queueing ReleasedAtClose (+1 drop -> +2 total commits on 0xE00, 0 at Close).
            bool hadPriorGlobalMap = workspace.HasGlobalMapAllocationOrReservation(_cache);
            CreateTableRequest zeroField = request with { Fields = [], RuleBinder = null };
            uint zTdef = 0;
            uint zMap = 0;
            RowId zObj = default;
            List<RowId> zAces = [];
            ulong zExtent = effectivePageCount;
            AcceptOutcome zCreate = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileCreateTable(
                    p,
                    zeroField,
                    preparedFks: [],
                    dateCreateBits,
                    dateUpdateBits,
                    initialLvProp: null,
                    firstDaoStep: null,
                    out zTdef,
                    out zMap,
                    out zObj,
                    out zAces,
                    out zExtent,
                    sessionReserved: sessionReserved,
                    useSessionExtentReservation: false,
                    basePageCount: effectivePageCount));
            if (!Published(zCreate))
            {
                return new SchemaOutcome(null, zCreate, effectivePageCount, PublishedAny: flushedPriorDeferred);
            }
            ulong zPublished = zExtent;
            AcceptOutcome zDrop = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDropCreatedTable(p, zTdef, zMap, zObj, zAces, zPublished, queueReleasedAtClose: false));
            if (Published(zDrop) && !hadPriorGlobalMap)
            {
                workspace.ClearAllocatedGlobalMapForImmediateDrop(_cache);
            }
            return Published(zDrop)
                ? new SchemaOutcome(refused, zDrop, zExtent, PublishedAny: true)
                : new SchemaOutcome(null, zDrop, Math.Max(zPublished, _cache.KnownExtentPages), PublishedAny: true);
        }
        if (useSingleLongHelper)
        {
            return CreateTableDaoGuidAutoIncrRollback(
                workspace,
                request,
                dateCreateBits,
                dateUpdateBits,
                sessionReserved,
                refused,
                flushedPriorDeferred: flushedPriorDeferred,
                basePageCount: effectivePageCount);
        }
        if (prefixLvProp is { Length: > LongValuePlan.InlinePayloadMax })
        {
            // Run multi-step prefix creation followed by drop when prefix LvProp spills to LVAL (r-q64 calc-excl-multiprefix-rollback-accdb / calc-dependency-accdb).
            SchemaOutcome created = CreateTableCore(workspace, prefixRequest!, dateCreateBits, dateUpdateBits, acceptsError: null, allowExclusiveMultiFieldRollbackPrefix: true, suppressDeferredTableDefAppend: true);
            if (!created.Succeeded)
            {
                return flushedPriorDeferred && !created.PublishedAny
                    ? created with { ExtentPages = Math.Max(created.ExtentPages, effectivePageCount), PublishedAny = true }
                    : created;
            }
            ulong extentAfterCreate = Math.Max(created.ExtentPages, _cache.KnownExtentPages);
            CatalogSnapshot? freshCatalog = CatalogBootstrap.Open(_cache, _d, extentAfterCreate, out CatalogFailure? catFail, readProperties: false);
            if (freshCatalog is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDefs.Append failing 3859 rollback could not reopen catalog: {catFail?.Detail}"), created.Accepted, extentAfterCreate, PublishedAny: true);
            }
            SchemaOutcome dropped = new SchemaWriter(_cache, _d, freshCatalog, extentAfterCreate, _sortOrder, _overlay)
                .DropTable(workspace, new DropTableRequest(request.Name, SchemaRoute.Dao));
            return dropped.Succeeded
                ? new SchemaOutcome(refused, dropped.Accepted, dropped.ExtentPages, PublishedAny: true)
                : dropped;
        }
        bool reserveExtent = !workspace.IsExclusiveSession(_cache)
            && !workspace.HasGlobalMapAllocationOrReservation(_cache)
            && sessionReserved.Count == 0;
        uint tdefPage = 0;
        uint mapPage = 0;
        RowId objectRow = default;
        List<RowId> aceRows = [];
        ulong extent = effectivePageCount;
        AcceptOutcome createStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateTable(
                p,
                prefixRequest!,
                preparedFks: [],
                dateCreateBits,
                dateUpdateBits,
                prefixLvProp,
                firstDaoStep: null,
                out tdefPage,
                out mapPage,
                out objectRow,
                out aceRows,
                out extent,
                sessionReserved: sessionReserved,
                useSessionExtentReservation: reserveExtent,
                basePageCount: effectivePageCount));
        if (!Published(createStep))
        {
            return new SchemaOutcome(null, createStep, effectivePageCount, PublishedAny: flushedPriorDeferred);
        }
        ulong published = extent;
        AcceptOutcome dropStep = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropCreatedTable(p, tdefPage, mapPage, objectRow, aceRows, published));
        return Published(dropStep)
            ? new SchemaOutcome(refused, dropStep, extent, PublishedAny: true)
            : new SchemaOutcome(null, dropStep, Math.Max(published, _cache.KnownExtentPages), PublishedAny: true);
    }

    private CompiledChange CompileSql3010LoopRollback(
        FileParticipant p,
        IReadOnlyList<uint> priorRolledBack,
        IReadOnlyList<uint> sessionReserved,
        List<uint> newlyRolledBack)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved, allowNonContiguousReserved: true, reusableExtentSession: true, allowInteriorReserved: true, allowPastExtentGap: true);
        foreach (uint freed in priorRolledBack)
        {
            if (allocator.Free(p.Overlay, freed, out string? freeFail) is not { } freeEdit)
            {
                return NotWritten(freeFail);
            }
            if (!work.Apply(freeEdit))
            {
                return work.NotWritten();
            }
        }
        if (work.Allocate(allocator, allowInteriorReserved: true, allowFreeInsideExtent: true) is not { } pg0
            || work.Allocate(allocator, allowInteriorReserved: true, allowFreeInsideExtent: true) is not { } pg1)
        {
            return work.NotWritten();
        }
        newlyRolledBack.Add(pg0);
        newlyRolledBack.Add(pg1);
        List<uint> reservedExtentPages = [.. allocator.NewlyReservedExtentPages];
        List<uint> releasedAtClose = [.. allocator.NewlyReservedExtentPages];
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages);
    }

    /// <summary>
    /// Whether this file has pending rolled-back pages in <paramref name="workspace"/> eligible for a global-map free flush.
    /// </summary>
    public bool HasPendingRolledBackPages(TransactionCoordinator workspace) =>
        workspace.Depth == 0
        && !workspace.IsExclusiveSession(_cache)
        && workspace.PendingRolledBackPages(_cache).Count > 0;

    /// <summary>
    /// Free any pending rolled-back pages in page 1 (+1 commit) before executing or rejecting a subsequent DDL statement
    /// (<c>evidence/r-q57-ready-gate/ddl-alter-add-dec28-sql-mdb</c>).
    /// </summary>
    public SchemaOutcome FlushPendingRolledBackPages(TransactionCoordinator workspace)
    {
        if (workspace.Depth > 0 || workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
        }
        IReadOnlyList<uint> pendingRolledBack = workspace.PendingRolledBackPages(_cache);
        if (pendingRolledBack.Count == 0)
        {
            return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
        }
        AcceptOutcome freeOutcome = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileFreePagesOnGlobalMap(p, pendingRolledBack));
        if (!Published(freeOutcome))
        {
            return new SchemaOutcome(null, freeOutcome, _pageCount, PublishedAny: false);
        }
        workspace.RemoveReleasedAtClose(_cache, pendingRolledBack);
        workspace.SetPendingRolledBackPages(_cache, []);
        return new SchemaOutcome(null, freeOutcome, _pageCount, PublishedAny: true);
    }

    private CompiledChange CompileFreePagesOnGlobalMap(FileParticipant p, IReadOnlyList<uint> pages)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount);
        foreach (uint page in pages)
        {
            if (allocator.Free(p.Overlay, page, out string? freeFail) is not { } freeEdit)
            {
                return NotWritten(freeFail);
            }
            if (!work.Apply(freeEdit))
            {
                return work.NotWritten();
            }
        }
        return work.Change(_cache);
    }

    /// <summary>
    /// DROP TABLE of a table without rows or indexes (evidence/r-q11-ddl-closure/create-then-drop,
    /// evidence/r-q15-ddl-open/counter-drop-pages, drop-then-create): delete its MSysObjects row and its MSysACEs rows,
    /// delete its maps' rows from its map page, mark the TableDef page's first byte <see cref="DroppedTableDefKind"/>,
    /// and queue the TableDef page and map page in <see cref="PhysicalChange.ReleasedAtClose"/> so page 1 stays untouched
    /// until <see cref="TransactionCoordinator.PublishCloseCommit"/> frees them at Database.Close (a same-session
    /// CREATE TABLE therefore takes fresh pages rather than reusing the dropped ones, and a DROP TABLE-only session still
    /// writes its closing commit). The catalog tables' row counts go down and their DistinctCount words stay (pages 2 and
    /// 3). The extent does not shrink.
    /// </summary>
    /// <summary>
    /// Pre-flight check for multi-table SQL <c>DROP TABLE T1, T2</c>
    /// (<c>evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb</c> <c>fe54e1aabd.a1</c> <c>p6</c>,
    /// <c>evidence/r-def-expr-sql/ddl-drop-and-missing-objects</c> call 87): verifies upfront before any table is dropped
    /// that the database is a shared autocommit ACCDB and every target is a distinct existing local non-complex user
    /// table outside relationships.
    /// </summary>
    public SchemaRefusal? CheckMultiDropTable(TransactionCoordinator workspace, IReadOnlyList<DropTableRequest> requests)
    {
        if (FileRefusal(allowJet4Mdb: true, out _) is { } file)
        {
            return file;
        }
        if (workspace.Depth > 0)
        {
            return new SchemaRefusal(null, "multi-table DROP TABLE inside BeginTrans is not recorded (evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb)");
        }
        if (workspace.IsExclusiveSession(_cache))
        {
            return new SchemaRefusal(null, "multi-table DROP TABLE on an exclusive session is not recorded (evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb)");
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaRefusal(null, "multi-table DROP TABLE while deferred catalog Close edits are pending is not recorded");
        }
        if (requests.Count != 2)
        {
            return new SchemaRefusal(null, $"multi-table DROP TABLE with {requests.Count} table(s) is not recorded (evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb p6 and evidence/r-def-expr-sql/ddl-drop-and-missing-objects call 87 record 2 tables)");
        }
        IReadOnlyList<Relationship>? existingRels = RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out _, _overlay);
        if (existingRels is null)
        {
            return new SchemaRefusal(null, "multi-table DROP TABLE: MSysRelationships could not be read");
        }
        IReadOnlyList<SystemRow>? complexColRows = SystemTables.Read(
            _cache,
            _d,
            _catalog,
            _pageCount,
            "MSysComplexColumns",
            [("ConceptualTableID", NativeTypes.Long), ("FlatTableID", NativeTypes.Long)],
            out string? ccMultiFail,
            _overlay);
        if (complexColRows is null && ccMultiFail is not null)
        {
            return new SchemaRefusal(null, $"multi-table DROP TABLE: MSysComplexColumns could not be read: {ccMultiFail}");
        }
        List<string> seen = new(requests.Count);
        foreach (DropTableRequest req in requests)
        {
            if (req.Route is not (SchemaRoute.Sql or SchemaRoute.Ado))
            {
                return new SchemaRefusal(null, $"multi-table DROP TABLE on {req.Route} route is not recorded");
            }
            if (FindTable(req.Table) is not { } entry)
            {
                return new SchemaRefusal(null, $"multi-table DROP TABLE: table '{req.Table}' does not exist");
            }
            if (entry.Type == AttachedTableObjectType || CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
            {
                return new SchemaRefusal(null, $"multi-table DROP TABLE on linked or hidden complex table '{entry.Name}' is not recorded");
            }
            if (seen.Any(s => CatalogRelationshipContext.NamesEqual(s, entry.Name)))
            {
                return new SchemaRefusal(null, $"multi-table DROP TABLE repeats table '{entry.Name}'");
            }
            seen.Add(entry.Name);
            if (complexColRows is not null && complexColRows.Any(r =>
                (r[0].Kind == NativeKind.Long && r[0].Integer == entry.Id)
                || (r[1].Kind == NativeKind.Long && r[1].Integer == entry.Id)))
            {
                return new SchemaRefusal(null, $"multi-table DROP TABLE on complex/backing table '{entry.Name}' in MSysComplexColumns is not recorded");
            }
            if (Table(entry, out string? tblFail) is not { } table)
            {
                return new SchemaRefusal(null, tblFail ?? $"multi-table DROP TABLE: table '{entry.Name}' could not be read");
            }
            if (table.Columns.Any(static c => c.TypeCode == NativeTypes.Complex))
            {
                return new SchemaRefusal(null, $"multi-table DROP TABLE on complex table '{entry.Name}' is not recorded");
            }
            if (table.LogicalIndexes.Any(li => li.IndexType == _d.IndexDescriptor.ForeignKeyType || li.RelatedTable != 0))
            {
                return new SchemaRefusal(null, $"multi-table DROP TABLE on table '{entry.Name}' with relationship index in TableDef is not recorded");
            }
            foreach (Relationship rel in existingRels)
            {
                if (CatalogRelationshipContext.NamesEqual(rel.Table, entry.Name)
                    || CatalogRelationshipContext.NamesEqual(rel.ForeignTable, entry.Name))
                {
                    return new SchemaRefusal(null, $"multi-table DROP TABLE on table '{entry.Name}' participating in relationship '{rel.Name}' is not recorded");
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Atomically drop multiple unrelated local user tables in one SQL <c>DROP TABLE T1, T2</c> statement
    /// (<c>evidence/r-q86-ready-gate/ddl-fk-unique-no-pk-empty-multidrop-accdb</c> <c>fe54e1aabd.a1</c> <c>p6</c>:
    /// page 0 commit counter rises by +1 live + +1 at Close = +2 total, matching ACE).
    /// </summary>
    public SchemaOutcome DropTables(TransactionCoordinator workspace, IReadOnlyList<DropTableRequest> requests)
    {
        if (CheckMultiDropTable(workspace, requests) is { } refused)
        {
            return new SchemaOutcome(refused, default, _pageCount);
        }
        List<(CatalogEntry Entry, TableDefinition Table)> targets = new(requests.Count);
        foreach (DropTableRequest req in requests)
        {
            CatalogEntry entry = FindTable(req.Table)!;
            if (Table(entry, out string? failure) is not { } table)
            {
                return new SchemaOutcome(new SchemaRefusal(null, failure), default, _pageCount);
            }
            if (!TryReadTableLvProp(entry, out LongValuePlan? lvPlan, out _, out List<PropertyMap> dropLvMaps, out SchemaRefusal? lvRefusal, overlay: null))
            {
                return new SchemaOutcome(lvRefusal, default, _pageCount);
            }
            if (lvPlan is not (null or { Form: LongValueForm.Inline or LongValueForm.SingleRow })
                || dropLvMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"multi-table DROP TABLE of '{entry.Name}' with external LvProp or non-ColumnValues sections is not recorded"), default, _pageCount);
            }
            targets.Add((entry, table));
        }
        if (CheckConstraintCatalog.Read(_cache, _d, _catalog, _pageCount, out string? checkReadFail, overlay: null) is not { } checkEntries)
        {
            return new SchemaOutcome(new SchemaRefusal(null, checkReadFail ?? "MSysObjects CHECK constraint catalog could not be read"), default, _pageCount);
        }
        foreach (CheckConstraintCatalogEntry checkEntry in checkEntries)
        {
            foreach ((CatalogEntry entry, _) in targets)
            {
                if (!string.IsNullOrEmpty(checkEntry.TableName)
                    && FieldNameLookupClashOf(checkEntry.TableName, entry.Name, _sortOrder, out _) == FieldNameClash.Duplicate)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"multi-table DROP TABLE of '{entry.Name}' with CHECK constraint '{checkEntry.Name}' is not recorded"), default, _pageCount);
                }
            }
        }
        if (TryFlushPendingQueryDef(workspace, out bool flushedPriorDeferred, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value;
        }
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropTables(p, targets));
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: Published(accepted) || flushedPriorDeferred);
    }

    public SchemaOutcome DropTable(TransactionCoordinator workspace, DropTableRequest request)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 2 || (workspace.Depth == 2 && (isJet4Mdb || request.Route != SchemaRoute.Sql)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DROP TABLE inside nested BeginTrans (depth > 2, or non-ACCDB / non-SQL depth 2) is not recorded (qualified.md R-TXN-1 4nfc Open; evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DropTable while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of {request.Table}, which the catalog does not list (ACE's refusal is not recorded)"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (entry.Type == AttachedTableObjectType)
        {
            return DropLinkedTable(workspace, entry, request, isJet4Mdb);
        }
        bool isSameTxnCreated = workspace.Depth > 0 && workspace.IsTxnCreatedTable(_cache, entry.Name);
        if (workspace.Depth == 2 && isSameTxnCreated)
        {
            // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 call 62)
            // records depth-2 DROP TABLE only on an already-persisted table (BaseT), not on a depth-1-created table.
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of transaction-created table '{entry.Name}' inside nested depth-2 BeginTrans is not recorded (evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && !isSameTxnCreated && request.Route != SchemaRoute.Sql && (request.Route != SchemaRoute.Dao || isJet4Mdb))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of existing persisted table '{entry.Name}' inside BeginTrans is not recorded for {request.Route} or Jet 4 MDB (evidence/r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb records DAO ACCDB; evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb records SQL ACCDB and Jet 4 MDB)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DROP TABLE inside BeginTrans on an exclusive session is not recorded (4nfc)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DROP TABLE inside BeginTrans while a deferred catalog commit is pending is not recorded (4nfc)"), default, _pageCount);
        }
        if (Table(entry, out string? failure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, failure), default, _pageCount);
        }
        PrivateOverlay? dropOverlay = EffectiveOverlay(workspace);
        ulong dropExtent = EffectiveExtent(dropOverlay);
        List<SystemRow> complexRowsToDelete = [];
        List<(CatalogEntry FlatEntry, TableDefinition FlatTable)> complexBackingTables = [];
        TableDefinition? complexColsTable = null;
        if (SystemTables.Read(_cache, _d, _catalog, dropExtent, "MSysComplexColumns", [("ConceptualTableID", NativeTypes.Long), ("FlatTableID", NativeTypes.Long)], out string? ccDropFail, dropOverlay) is { } ccDropRows)
        {
            foreach (SystemRow ccRow in ccDropRows)
            {
                if (ccRow[1].Kind == NativeKind.Long && ccRow[1].Integer == entry.Id)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}', which is referenced as FlatTableID in MSysComplexColumns, is not recorded (BUG-CRB-061)"), default, _pageCount);
                }
                if (ccRow[0].Kind == NativeKind.Long && ccRow[0].Integer == entry.Id)
                {
                    complexRowsToDelete.Add(ccRow);
                }
            }
        }
        else if (ccDropFail is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}': MSysComplexColumns could not be read: {ccDropFail}"), default, _pageCount);
        }
        bool hasComplexColumns = table.Columns.Any(c => c.TypeCode == NativeTypes.Complex) || complexRowsToDelete.Count > 0;
        if (hasComplexColumns)
        {
            if (workspace.Depth > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}' inside BeginTrans is not recorded (BUG-CRB-061 / 4nfc)"), default, _pageCount);
            }
            if (complexRowsToDelete.Count == 0 || SystemTable("MSysComplexColumns", out string? ccTblFail) is not { } resolvedCcTable)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}' without readable MSysComplexColumns rows is not recorded"), default, _pageCount);
            }
            complexColsTable = resolvedCcTable;
            HashSet<int> seenFlatIds = [];
            foreach (SystemRow ccRow in complexRowsToDelete)
            {
                if (ccRow[1].Kind != NativeKind.Long)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}': MSysComplexColumns row has non-Long FlatTableID"), default, _pageCount);
                }
                int flatId = (int)ccRow[1].Integer;
                if (!seenFlatIds.Add(flatId))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}': duplicate FlatTableID {flatId} in MSysComplexColumns is not recorded"), default, _pageCount);
                }
                CatalogEntry? flatEntry = _catalog.Entries.FirstOrDefault(e => e.Id == flatId);
                if (flatEntry is null || Table(flatEntry, out string? flatFail) is not { } flatTable)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of complex table '{entry.Name}': backing table {flatId} could not be opened"), default, _pageCount);
                }
                complexBackingTables.Add((flatEntry, flatTable));
            }
        }
        if (workspace.Depth > 0 && (table.LongValueMaps.Count > 0 || (!isSameTxnCreated && ((request.Route != SchemaRoute.Sql && table.RowCount > 0) || table.Columns.Any(c => c.IsAutoNumber)))))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of table '{entry.Name}' (rows={table.RowCount}, lval={table.LongValueMaps.Count}) inside BeginTrans is not recorded (4nfc / r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb / r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb)"), default, _pageCount);
        }
        List<Relationship> childRelationships = [];
        if (RelationshipCatalog.Read(_cache, _d, _catalog, dropExtent, out string? relReadFailure, dropOverlay) is { } existingRels)
        {
            foreach (Relationship rel in existingRels)
            {
                if (CatalogRelationshipContext.NamesEqual(rel.Table, entry.Name))
                {
                    // r-def-cat-txn/cat-drop-table-in-relation (calls 13, 39), r-fix-cat-txn/cat-drop-table-in-relation
                    // (calls 20, 60), r-def-expr-sql/ddl-drop-and-missing-objects (calls 62, 67),
                    // r-q74-lab-ready-gate/com-stream-dao-readonly-find-olechunk-accdb (call 206):
                    // dropping the primary/parent table of a relationship (including self-ref) fails 3281.
                    return new SchemaOutcome(new SchemaRefusal(3281, null), default, _pageCount);
                }
                if (CatalogRelationshipContext.NamesEqual(rel.ForeignTable, entry.Name))
                {
                    childRelationships.Add(rel);
                }
            }
        }
        else
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}': MSysRelationships could not be read: {relReadFailure}"), default, _pageCount);
        }
        ChildRelationDropPlan? childRelPlan = null;
        if (childRelationships.Count == 0)
        {
            if (table.LogicalIndexes.Any(li => li.IndexType == _d.IndexDescriptor.ForeignKeyType || li.RelatedTable != 0))
            {
                // Table participates in a relationship via its TableDef foreign-key index.
                return new SchemaOutcome(new SchemaRefusal(3281, null), default, _pageCount);
            }
        }
        else
        {
            if (table.LogicalIndexes.Any(li => li.IndexType == _d.IndexDescriptor.ForeignKeyType && li.RelatedTableType == ParentRelatedTableType))
            {
                // Table has a parent relationship index in its TableDef.
                return new SchemaOutcome(new SchemaRefusal(3281, null), default, _pageCount);
            }
            if (request.Route != SchemaRoute.Sql)
            {
                // DAO TableDefs.Delete of foreign/child table participating in a relationship refuses 3281
                // (only SQL DROP TABLE removes child-side relationships: r-fix-cat-txn/cat-drop-table-in-relation).
                return new SchemaOutcome(new SchemaRefusal(3281, null), default, _pageCount);
            }
            if (isJet4Mdb)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' participating in a relationship on Jet 4 MDB is not recorded (r-fix-cat-txn/cat-drop-table-in-relation and r-def-expr-sql/ddl-drop-and-missing-objects record ACCDB only)"), default, _pageCount);
            }
            if (workspace.IsExclusiveSession(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' participating in a relationship in an exclusive session is not recorded (r-fix-cat-txn/cat-drop-table-in-relation records shared sessions only)"), default, _pageCount);
            }
            if (workspace.Depth > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' participating in a relationship inside BeginTrans is not recorded"), default, _pageCount);
            }
            if (childRelationships.Count > 1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' participating in {childRelationships.Count} relationships is not recorded (r-fix-cat-txn/cat-drop-table-in-relation records a single child relationship)"), default, _pageCount);
            }
            Relationship singleChildRel = childRelationships[0];
            if ((singleChildRel.Attributes & DontEnforceRelationGrbit) != 0 || singleChildRel.Columns.Count != 1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of foreign/child table '{entry.Name}' in {singleChildRel.Columns.Count}-column{((singleChildRel.Attributes & DontEnforceRelationGrbit) != 0 ? " DontEnforce" : "")} relationship '{singleChildRel.Name}' is not recorded (r-fix-cat-txn/cat-drop-table-in-relation records 1-column enforced relationships)"), default, _pageCount);
            }
            if (!TryPrepareChildRelationDropPlan(entry, table, childRelationships, out childRelPlan, out SchemaRefusal? childRelRefusal))
            {
                return new SchemaOutcome(childRelRefusal, default, _pageCount);
            }
        }
        if (!hasComplexColumns && isJet4Mdb && table.RowCount > 0 && table.Columns.Any(c => c.IsAutoNumber))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of populated table '{entry.Name}' with AutoNumber/COUNTER column is not recorded (evidence/r-q15-ddl-open/counter-drop-pages records empty Counter table; evidence/r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb and drop-populated-indexed-lval-mdb record non-Counter Long PK)"), default, _pageCount);
        }
        if (!TryReadTableLvProp(entry, out LongValuePlan? lvPlan, out _, out List<PropertyMap> dropLvMaps, out SchemaRefusal? lvRefusal, dropOverlay))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        bool externalLvalBlocked = lvPlan switch
        {
            { Form: LongValueForm.Inline } or null => false,
            { Form: LongValueForm.SingleRow } => workspace.Depth > 0,
            _ => true,
        };
        // evidence/r-lock-3-4-txn/read-schema-held-descriptors (f506c177f9.a1.json participant b calls 35-37, 44):
        // ACCDB depth-0 SQL DROP TABLE on a plain non-complex table with ObjectValues("") containing user Description succeeds.
        bool unrecordedLvSection = dropLvMaps.Any(m =>
            m.Kind != PropertySectionKind.ColumnValues
            && !(m.Kind == PropertySectionKind.ObjectValues
                && m.MapName.Length == 0
                && m.Properties.Count > 0
                && ((hasComplexColumns
                        && m.Properties.All(p => string.Equals(p.Name, "AppendOnly", StringComparison.Ordinal)))
                    || (!hasComplexColumns
                        && !isJet4Mdb
                        && workspace.Depth == 0
                        && request.Route == SchemaRoute.Sql
                        && m.Properties.All(p => string.Equals(p.Name, "Description", StringComparison.Ordinal))))));
        if (externalLvalBlocked || unrecordedLvSection)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}' with external MSysObjects.LvProp LVAL pages or non-ColumnValues LvProp sections (e.g. CheckConstraints) is not recorded"), default, _pageCount);
        }
        foreach ((CatalogEntry flatEntry, _) in complexBackingTables)
        {
            if (!TryReadTableLvProp(flatEntry, out LongValuePlan? flatLvPlan, out _, out List<PropertyMap> flatLvMaps, out SchemaRefusal? flatLvRefusal, dropOverlay))
            {
                string detail = flatLvRefusal?.NotWritten ?? $"backing table '{flatEntry.Name}' MSysObjects.LvProp could not be read";
                return new SchemaOutcome(new SchemaRefusal(flatLvRefusal?.Error, $"NotModelled.DropComplexBackingLvProp: DROP TABLE of '{entry.Name}': {detail}"), default, _pageCount);
            }
            bool flatExternalLvalBlocked = flatLvPlan is not (null or { Form: LongValueForm.Inline or LongValueForm.SingleRow });
            bool flatUnrecordedLvSection = flatLvMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues);
            if (flatExternalLvalBlocked || flatUnrecordedLvSection)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.DropComplexBackingLvProp: DROP TABLE of '{entry.Name}': backing table '{flatEntry.Name}' has external MSysObjects.LvProp LVAL pages or non-ColumnValues LvProp sections"), default, _pageCount);
            }
        }
        if (CheckConstraintCatalog.Read(_cache, _d, _catalog, dropExtent, out string? checkReadFail, dropOverlay) is not { } checkEntries)
        {
            return new SchemaOutcome(new SchemaRefusal(null, checkReadFail ?? "MSysObjects CHECK constraint catalog could not be read"), default, _pageCount);
        }
        foreach (CheckConstraintCatalogEntry checkEntry in checkEntries)
        {
            if (string.IsNullOrEmpty(checkEntry.TableName))
            {
                if (checkEntry.NotAdmitted is not null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}' with unattributed MSysObjects Type = 9 CHECK constraint row '{checkEntry.Name}' is not recorded"), default, _pageCount);
                }
                continue;
            }
            FieldNameClash checkTableClash = FieldNameLookupClashOf(checkEntry.TableName, entry.Name, _sortOrder, out string? checkUndecided);
            if (checkTableClash == FieldNameClash.Undecided)
            {
                return new SchemaOutcome(new SchemaRefusal(null, checkUndecided ?? $"undecided CHECK constraint table comparison for '{checkEntry.TableName}'"), default, _pageCount);
            }
            if (checkTableClash == FieldNameClash.Duplicate)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP TABLE of '{entry.Name}' with MSysObjects Type = 9 CHECK constraint '{checkEntry.Name}' is not recorded"), default, _pageCount);
            }
        }
        if (TryFlushPendingQueryDef(workspace, out bool flushedPriorDeferred, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value;
        }
        bool inSameTxn = isSameTxnCreated;
        bool clearIndexMapBits = workspace.Depth > 0;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropTable(p, entry, table, inSameTxn, clearIndexMapBits, complexColsTable, complexRowsToDelete, complexBackingTables, childRelPlan));
        if (accepted.Accepted)
        {
            if (isSameTxnCreated)
            {
                workspace.RemoveTxnCreatedTable(_cache, entry.Name);
            }
            else if (workspace.Depth > 0)
            {
                workspace.RecordTxnDroppedPersistedTable(_cache);
            }
        }
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: (workspace.Depth == 0 && Published(accepted)) || flushedPriorDeferred);
    }

    /// <summary>
    /// Compile CREATE TABLE on <paramref name="p"/> (evidence/r-q11-ddl-closure, create-one-long and its variants):
    /// allocate the TableDef page, its map page and each index's leaf, in that order (create-primary-key: 42, 43, 44);
    /// write the TableDef, the map page (owned and free maps, empty, then one map per index holding its leaf) and the
    /// empty leaves; insert the table's MSysObjects row (Id the TableDef page, ParentId the Tables container, Type 1,
    /// Flags 0, the two dates, Owner the masked Admin SID, and optional inline LvProp) and its two MSysACEs rows. The
    /// dates are the OLE DATE bits of the clock readings (per run in ACE too: create-one-long a1 against a2 differ only there).
    /// When <paramref name="preparedFk"/> is present (evidence/r-q34-ddl-sweep/fk-*), attaches the relationship after
    /// creating the table so <c>MSysRelationships</c>'s first data page (if empty) allocates before the child FK leaf.
    /// </summary>
    private CompiledChange CompileCreateTable(
        FileParticipant p,
        CreateTableRequest request,
        IReadOnlyList<PreparedForeignKey> preparedFks,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        byte[]? initialLvProp,
        DaoPropertyStep? firstDaoStep,
        out uint tdefPage,
        out uint mapPage,
        out RowId objectRow,
        out List<RowId> aceRows,
        out ulong extent,
        DeferredCatalogCommit? absorbedDeferred = null,
        IReadOnlyList<uint>? sessionReserved = null,
        bool useSessionExtentReservation = false,
        bool deferCatalogCounts = false,
        bool allowNonContiguousReserved = false,
        bool allowSharedLvalPage = false,
        bool? deferAcesCounts = null,
        bool reusableExtentSession = false,
        bool allowPastExtentGap = false,
        bool unfinalizedLastColumnId = false,
        ulong? basePageCount = null,
        bool allowSharedLvalSpill = false)
    {
        tdefPage = 0;
        mapPage = 0;
        objectRow = default;
        aceRows = [];
        ulong initialExtent = basePageCount ?? _pageCount;
        extent = initialExtent;
        var work = new Work(p);
        bool hasDefault = request.Route == SchemaRoute.Ado && request.Fields.Any(f => f.DefaultValue is not null);
        // r-q62-ready-gate/cross-session-refresh-cache-idle8-accdb (dcc762e017.a1 call 136 M_Dao2): on Jet 4 MDB, an
        // in-process peer session (M_Ado2) can extend the file past this session's still-reserved page-1 extent block;
        // reuse of those already-zeroed interior reserved pages remains valid inside the extended file.
        bool allowInteriorReserved = reusableExtentSession;
        var allocator = new PageAllocator(
            _cache,
            _d,
            initialExtent,
            sessionReserved,
            allowNonContiguousReserved: hasDefault || preparedFks.Count > 0 || allowNonContiguousReserved,
            reusableExtentSession: reusableExtentSession,
            allowInteriorReserved: allowInteriorReserved,
            allowPastExtentGap: allowPastExtentGap);
        if (absorbedDeferred is not null)
        {
            if (absorbedDeferred.ConsumedReservedPages is { Count: > 0 } absorbedReserved)
            {
                foreach (uint expectedPage in absorbedReserved)
                {
                    if (work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } allocatedAbsorbed
                        || allocatedAbsorbed != expectedPage)
                    {
                        return NotWritten($"absorbed deferred catalog page {expectedPage} did not match next reserved page");
                    }
                }
            }
            foreach (PageEdit edit in absorbedDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure, allowFreeInsideExtent: true))
        {
            return NotWritten(captureFailure);
        }
        if (work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } allocatedTdef
            || work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } allocatedMap)
        {
            return work.NotWritten();
        }
        tdefPage = allocatedTdef;
        mapPage = allocatedMap;
        // When SQL/ADO CREATE TABLE declares a FOREIGN KEY on an earlier column than a UNIQUE index
        // (r-q50-jk44-ddl-vis/ddl-multi-constraint-table-*: PK_Child on col 0, FK_Child_P on col 1, UQ_Child_Code on col 2;
        // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb C_Comb_Dao, C_FkUq_Dao, C_Comb_Ado),
        // ACE allocates PK leaf, then attaches FK (allocating MSysRelationships data page + FK leaf, logical 1), then
        // allocates and appends the trailing UNIQUE index (logical 2, map slot 4). When UNIQUE precedes FK
        // (evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb TDrop_Ado), PK & UNIQUE are
        // allocated inline first and FK is attached afterwards.
        bool fkBeforeTrailingUnique = false;
        if (preparedFks.Count == 1 && request.Route is SchemaRoute.Sql or SchemaRoute.Ado && request.AllIndexes.Count == 2)
        {
            string fkFieldName = request.AllForeignKeys[0].Fields[0];
            string uqFieldName = request.AllIndexes[1].Fields[0];
            int fkOrd = -1;
            int uqOrd = -1;
            for (int fi = 0; fi < request.Fields.Count; fi++)
            {
                if (fkOrd < 0 && string.Equals(request.Fields[fi].Name, fkFieldName, StringComparison.OrdinalIgnoreCase))
                {
                    fkOrd = fi;
                }
                if (uqOrd < 0 && string.Equals(request.Fields[fi].Name, uqFieldName, StringComparison.OrdinalIgnoreCase))
                {
                    uqOrd = fi;
                }
            }
            fkBeforeTrailingUnique = fkOrd >= 0 && uqOrd >= 0 && fkOrd < uqOrd;
        }
        // evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-accdb (43e345d671.a1 after-parent p42..46),
        // evidence/r-q50-jk44-ddl-vis/ddl-multi-constraint-table-mdb (9aca92bcb7.a1 after-parent p19..23):
        // ADO CREATE TABLE with PK + UNIQUE and NOT NULL (no FK/DEFAULT/CHECK) allocates PK leaf (p44/p21),
        // writes MSysObjects.LvProp (allocating LVAL page p45/p22), then attaches the trailing UNIQUE leaf (p46/p23).
        bool deferTrailingUniqueAfterLvProp = IsRecordedAdoPkUniqueNotNullShape(request, exclusiveSession: false);
        int initialIndexCount = (fkBeforeTrailingUnique || deferTrailingUniqueAfterLvProp) ? 1 : request.AllIndexes.Count;
        List<uint> leaves = [];
        for (int i = 0; i < initialIndexCount; i++)
        {
            if (work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } leaf)
            {
                return work.NotWritten();
            }
            leaves.Add(leaf);
        }
        TableDefSpec spec = Spec(request, mapPage);
        if (unfinalizedLastColumnId && spec.Columns.Count > 0)
        {
            // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p50 0x61) & -mdb (p27 0x61):
            // when a field fails validation before OrdinalPosition finalization, its in-progress descriptor's ColumnId is 0.
            List<ColumnSpec> adjustedCols = [.. spec.Columns];
            adjustedCols[^1] = adjustedCols[^1] with { ColumnId = 0 };
            spec = spec with { Columns = adjustedCols };
        }
        bool lvalMapsBeforeIndex = IsSingleMemoIndexedTable(request);
        for (int i = 0; i < initialIndexCount; i++)
        {
            byte indexMapRow = lvalMapsBeforeIndex
                ? (byte)(2 + (spec.LvalColumnMaps.Count * 2) + i)
                : (byte)(2 + i);
            spec = WithIndex(spec, request.AllIndexes[i], new RowLocator(mapPage, indexMapRow), leaves[i]);
        }
        int tdefLen = TableDefEncoder.EncodedLength(spec, _d);
        int tdefPageCount = TableDefEncoder.RequiredPageCount(tdefLen, _d);
        List<uint> tdefPageNumbers = [tdefPage];
        for (int i = 1; i < tdefPageCount; i++)
        {
            if (work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } contPage)
            {
                return work.NotWritten();
            }
            tdefPageNumbers.Add(contPage);
        }
        extent = allocator.ExtentPages;

        byte[][] tdefPages = [.. Enumerable.Range(0, tdefPageCount).Select(_ => new byte[_d.PageSize])];
        TableDefEncoder.EncodePages(tdefPages, tdefPageNumbers, spec, _d);
        byte[] map = new byte[_d.PageSize];
        // Map page rows: 0 = table owned, 1 = table free. For single-column Memo PK/UNIQUE tables
        // (evidence/r-sort-3b/memo-index-ddl MI3 p53, MI4 p56, MI5 p59), LVAL (owned, free) occupy rows 2..3 and
        // the index map occupies row 4; otherwise inline index maps precede LVAL pairs (r-q34-ddl-sweep/lval-pk-*).
        uint[][] mapRows = lvalMapsBeforeIndex
            ? [
                [],
                [],
                .. Enumerable.Repeat<uint[]>([], spec.LvalColumnMaps.Count * 2),
                .. leaves.Select(l => new[] { l }),
            ]
            : [
                [],
                [],
                .. leaves.Select(l => new[] { l }),
                .. Enumerable.Repeat<uint[]>([], spec.LvalColumnMaps.Count * 2),
            ];
        if (!TryInitializeMapPage(map, mapRows, out string? mapInitFail))
        {
            return NotWritten($"{request.Name} map page initialization failed: {mapInitFail}");
        }
        for (int i = 0; i < tdefPageCount; i++)
        {
            if (!work.Apply(new PageEdit(tdefPageNumbers[i], new WholePage(tdefPages[i]), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        if (!work.Apply(new PageEdit(mapPage, new WholePage(map), PageRole.Map))
            || !leaves.All(leaf => work.Apply(new PageEdit(leaf, new WholePage(EmptyLeaf(allocatedTdef)), PageRole.Index))))
        {
            return work.NotWritten();
        }

        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] row = new NativeValue[objects.Columns.Count];
        Array.Fill(row, NativeValue.Null);
        Set(objects, row, "Id", Long((int)tdefPage));
        Set(objects, row, "ParentId", Long(_catalog.TablesContainer!.Value));
        Set(objects, row, "Name", new NativeValue(NativeKind.Text) { Text = request.Name });
        Set(objects, row, "Type", new NativeValue(NativeKind.Integer) { Integer = TableObjectType });
        Set(objects, row, "Flags", Long(NewTableFlags));
        Set(objects, row, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, row, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits });
        Set(objects, row, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (initialLvProp is not null)
        {
            Set(objects, row, "LvProp", new NativeValue(NativeKind.LongBinary) { Bytes = initialLvProp });
        }
        if (!work.Insert(this, objects, row, out objectRow, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: deferCatalogCounts))
        {
            return work.NotWritten();
        }

        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
        {
            NativeValue[] ace = new NativeValue[aces.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(aces, ace, "ObjectId", Long((int)tdefPage));
            Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(aces, ace, "ACM", Long(acm));
            Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
            if (!work.Insert(this, aces, ace, out RowId aceRow, extent: allocator.ExtentPages, externalAllocator: allocator, deferTableDefCountUpdate: deferAcesCounts ?? deferCatalogCounts))
            {
                return work.NotWritten();
            }
            aceRows.Add(aceRow);
        }
        List<uint> releasedAtClose = [];
        if (request.Route == SchemaRoute.Dao && initialLvProp is null && firstDaoStep is { } daoStep)
        {
            if (!ApplyObjectProperties(work, p.Overlay, allocator, objectRow, daoStep.Maps, dateUpdateBits, releasedAtClose, explicitNames: daoStep.Names, allowSharedLvalPage: allowSharedLvalPage, allowSharedLvalSpill: allowSharedLvalSpill))
            {
                return work.NotWritten();
            }
            bool daoHasBigInt = request.Fields.Any(f => f.Type == NewFieldType.BigInt);
            bool daoHasDateTime2 = request.Fields.Any(f => f.Type == NewFieldType.DateTime2);
            bool daoHasCalculated = request.Fields.Any(f => f.Expression is not null);
            if (daoHasBigInt || daoHasDateTime2 || daoHasCalculated)
            {
                // evidence/r-q59-ready-gate/calc-field-expression-accdb (pg1 p0+20 -> 0x03),
                // evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb (p0+20 -> 0x05),
                // evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb (p0+20 -> 0x06):
                // upgrade page 0 offset 20 in Commit 1 alongside TDEF + MSysObjects + MSysACEs.
                byte requiredVersion = daoHasDateTime2 ? Ace2019VersionCode
                    : daoHasBigInt ? Ace2016VersionCode
                    : Ace2010VersionCode;
                byte currentVersion = (byte)_d.Header.Version.Read(page0);
                byte upgradedVersion = LargeFileMode.UpgradePreservingSeal(currentVersion, requiredVersion);
                if (upgradedVersion != currentVersion)
                {
                    if (!work.Apply(new PageEdit(0, new BytePatch(_d.Header.Version.Offset, [upgradedVersion]), PageRole.NativeState)))
                    {
                        return work.NotWritten();
                    }
                }
            }
        }
        if (request.Route is SchemaRoute.Sql or SchemaRoute.Ado && !request.IsAdox)
        {
            bool useMultiSteps = hasDefault || request.CheckConstraint is not null;
            if (useMultiSteps)
            {
                List<DaoPropertyStep> defaultSteps = BuildSqlAdoPropertySteps(request.Fields, checkConstraint: request.CheckConstraint);
                for (int s = 0; s < defaultSteps.Count; s++)
                {
                    DaoPropertyStep step = defaultSteps[s];
                    ulong stepDate = s == defaultSteps.Count - 1 ? dateUpdateBits : dateCreateBits;
                    if (!ApplyObjectProperties(
                        work,
                        p.Overlay,
                        allocator,
                        objectRow,
                        step.Maps,
                        stepDate,
                        releasedAtClose,
                        explicitNames: step.Names,
                        useSessionExtentReservation: false,
                        deferExtentReservation: true,
                        allowSharedLvalPage: true))
                    {
                        return work.NotWritten();
                    }
                }
            }
            else
            {
                List<NewField> requiredFields = [.. request.Fields.Where(f => f.Required)];
                for (int k = 1; k <= requiredFields.Count; k++)
                {
                    if (!ApplyFieldProperties(work, p.Overlay, allocator, objectRow, requiredFields, k, SqlFieldRequired, dateUpdateBits, releasedAtClose, allowSharedLvalPage: allowSharedLvalPage, deferExtentReservation: captureForExtent))
                    {
                        return work.NotWritten();
                    }
                }
            }
            bool hasBigInt = request.Fields.Any(f => f.Type == NewFieldType.BigInt);
            bool hasDateTime2 = request.Fields.Any(f => f.Type == NewFieldType.DateTime2);
            if (hasBigInt || hasDateTime2)
            {
                // evidence/r-q44-ddl-alter-types/ext-bigint-create-accdb-*, ext-datetime2-create-accdb-*,
                // ext-both-accdb-dao, evidence/r-q36-publication-bytes/create-nullfix-ext-accdb:
                // upgrade page 0 offset 20 (0x02 -> 0x05 for BIGINT, -> 0x06 for DATETIME2) and write
                // FCMinReadVer, FCMinWriteVer, FCMinDesignVer incrementally to MSysObjects.LvProp (3 slots per type).
                byte requiredVersion = hasDateTime2 ? Ace2019VersionCode : Ace2016VersionCode;
                byte currentVersion = (byte)_d.Header.Version.Read(page0);
                byte upgradedVersion = LargeFileMode.UpgradePreservingSeal(currentVersion, requiredVersion);
                if (upgradedVersion != currentVersion)
                {
                    if (!work.Apply(new PageEdit(0, new BytePatch(_d.Header.Version.Offset, [upgradedVersion]), PageRole.NativeState)))
                    {
                        return work.NotWritten();
                    }
                }
                if (!ApplyFeatureVersionProperties(work, p.Overlay, allocator, objectRow, hasBigInt, hasDateTime2, dateUpdateBits, releasedAtClose))
                {
                    return work.NotWritten();
                }
            }
        }
        if (deferTrailingUniqueAfterLvProp)
        {
            NewIndex trailingIndex = request.AllIndexes[1];
            byte trailingMapSlot = (byte)(2 + initialIndexCount + (spec.LvalColumnMaps.Count * 2));
            if (work.Allocate(allocator, allowInteriorReserved: allowInteriorReserved, allowFreeInsideExtent: allowInteriorReserved) is not { } trailingLeaf)
            {
                return work.NotWritten();
            }
            TableDefSpec specWithTrailing = WithIndex(spec, trailingIndex, new RowLocator(mapPage, trailingMapSlot), trailingLeaf);
            int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
            int encodedLen = EncodedTableDefLength(specWithTrailing);
            if (encodedLen > maxSinglePage)
            {
                work.Fail($"{request.Name}'s TableDef with UNIQUE '{trailingIndex.Name}' needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
                return work.NotWritten();
            }
            byte[] updatedTdefBytes = EncodeTableDefPreservingTail(specWithTrailing, ReadOnlySpan<byte>.Empty);
            if (!ApplyOwnedMapDeclaration(work, allocator, mapPage, trailingMapSlot, [trailingLeaf])
                || !work.Apply(new PageEdit(trailingLeaf, new WholePage(EmptyLeaf(tdefPage)), PageRole.Index))
                || !work.Apply(new PageEdit(tdefPage, new WholePage(updatedTdefBytes), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        if (preparedFks.Count > 0)
        {
            // evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb, r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-mdb (C3 page 58 slot 7, C4 page 63 slot 5):
            // inline FK index map row is appended AFTER any trailing LVAL column (owned, free) map pairs.
            // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1 C_Multi_Dao, C_MultiT_Dao, C_Multi_Ado):
            // multiple inline/table-level FKs attach sequentially in declaration order, incrementing map slot and logical index ID.
            TableDefSpec currentSpec = spec;
            IReadOnlyList<NewForeignKey> allFks = request.AllForeignKeys;
            for (int fkIdx = 0; fkIdx < preparedFks.Count; fkIdx++)
            {
                byte fkMapSlot = (byte)(2 + initialIndexCount + (spec.LvalColumnMaps.Count * 2) + fkIdx);
                if (!CompileAttachForeignKey(
                    work,
                    p.Overlay,
                    allocator,
                    request.Name,
                    tdefPage,
                    mapPage,
                    fkMapSlot,
                    currentSpec,
                    allFks[fkIdx],
                    preparedFks[fkIdx],
                    aces,
                    keystream,
                    dateCreateBits,
                    dateUpdateBits,
                    existingChildEntryForDateUpdate: null,
                    trailingIndex: (fkIdx == preparedFks.Count - 1 && fkBeforeTrailingUnique) ? request.AllIndexes[1] : null,
                    childSpecAfterFkOut: out currentSpec))
                {
                    return work.NotWritten();
                }
            }
            spec = currentSpec;
        }
        if (request.CheckConstraint is { } chk)
        {
            HashSet<int> usedNegIds = [.. _catalog.Entries.Where(e => e.Id < 0).Select(e => e.Id)];
            foreach (PreparedForeignKey pFk in preparedFks)
            {
                usedNegIds.Add(pFk.NextRelationshipObjectId);
            }
            int nextNegId = preparedFks.Count > 0
                ? preparedFks[^1].NextRelationshipObjectId + 1
                : (usedNegIds.Count > 0 ? usedNegIds.Max() + 1 : int.MinValue);
            while (usedNegIds.Contains(nextNegId))
            {
                nextNegId++;
            }
            string[] fieldNames = [.. request.Fields.Select(f => f.Name)];
            if (!TryMatchFieldName(chk.ColumnName, fieldNames, out int chkColIdx, out string? chkColUndecided) || chkColIdx < 0)
            {
                work.Fail(chkColUndecided ?? $"CHECK constraint '{chk.Name}' names column '{chk.ColumnName}', which table '{request.Name}' does not have");
                return work.NotWritten();
            }
            string canonicalChkCol = request.Fields[chkColIdx].Name;
            string dbText;
            if (chk.SecondColumnName is not null)
            {
                if (!TryMatchFieldName(chk.SecondColumnName, fieldNames, out int chkCol2Idx, out string? chkCol2Undecided) || chkCol2Idx < 0)
                {
                    work.Fail(chkCol2Undecided ?? $"CHECK constraint '{chk.Name}' names second column '{chk.SecondColumnName}', which table '{request.Name}' does not have");
                    return work.NotWritten();
                }
                string canonicalChkCol2 = request.Fields[chkCol2Idx].Name;
                dbText = $"\u0001{(char)request.Name.Length}{request.Name}\u0002{(char)canonicalChkCol.Length}{canonicalChkCol}{(char)canonicalChkCol2.Length}{canonicalChkCol2}";
            }
            else
            {
                dbText = $"\u0001{(char)request.Name.Length}{request.Name}\u0001{(char)canonicalChkCol.Length}{canonicalChkCol}";
            }
            string? connFail = null;
            if (!TryEncodeCompressedLatin1Text(dbText, out byte[]? dbPayload, out string? dbFail)
                || !TryEncodeCompressedLatin1Text(chk.Expression.Trim(), out byte[]? connPayload, out connFail))
            {
                work.Fail($"CHECK constraint '{chk.Name}': {dbFail ?? connFail}");
                return work.NotWritten();
            }
            if (!InsertCheckConstraintObjectRow(work, p.Overlay, nextNegId, request.Name, chk.Name, dbPayload!, connPayload!, dateCreateBits, dateUpdateBits))
            {
                return work.NotWritten();
            }
        }
        foreach (uint gapPage in allocator.ZeroGapPages)
        {
            if (!work.Apply(new PageEdit(gapPage, new WholePage(new byte[_d.PageSize]), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }
        List<uint> reservedExtentPages = [];
        if (captureForExtent && allocator.AllocatedCount > 0)
        {
            // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 192-200, DraftT):
            // shared ACCDB DAO TableDefs.Append allocates up to 3 interior pages (TDEF, usage map, LVAL) inside the file extent.
            // evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb (41c3afcc2c.a1 mdb-2b-after-ddl / mdb-2c-ado-client, TNew2):
            // shared Jet 4 MDB SQL CREATE TABLE with a single-column PRIMARY KEY allocates 3 interior pages (TDEF, usage map, PK leaf) inside the file extent.
            bool allowMdbSqlSinglePkInterior = request.Route == SchemaRoute.Sql
                && !IsVerifiedAccdb
                && !request.HasForeignKeys
                && request.CheckConstraint is null
                && request.AllIndexes.Count == 1
                && request.AllIndexes[0].PrimaryKey
                && request.AllIndexes[0].Fields.Count == 1;
            int maxInteriorPages = (request.Route == SchemaRoute.Dao && IsVerifiedAccdb) || allowMdbSqlSinglePkInterior ? 3 : 2;
            if (firstFreeBefore < _pageCount && !request.IsMakeTable
                && (!CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore)
                    || allocator.AllocatedPages.Count(pg => pg < _pageCount) > maxInteriorPages))
            {
                work.Fail($"CREATE TABLE starting at interior free page {firstFreeBefore} (< {_pageCount}) with unrecorded spill or >{maxInteriorPages} interior pages is not recorded (r-q67/EnumWide, r-q72-q1, r-q72-q6, evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb, evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb)");
                return work.NotWritten();
            }
            uint reserveAnchor = (request.IsMakeTable && firstFreeBefore < _pageCount && allocator.AllocatedPages.Any(pg => pg >= _pageCount))
                ? (uint)_pageCount
                : firstFreeBefore;
            if (CanReserveWithinBlock(allocator, reserveAnchor, globalMapBefore))
            {
                List<PageEdit> reserveEdits = [];
                List<uint> reserved = [];
                if (!allocator.TryReserveExtent(reserveAnchor, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
                {
                    work.Fail(reserveFailure!);
                    return work.NotWritten();
                }
                foreach (PageEdit edit in reserveEdits)
                {
                    if (!work.Apply(edit))
                    {
                        return work.NotWritten();
                    }
                }
                reservedExtentPages.AddRange(reserved);
                releasedAtClose.AddRange(reserved);
            }
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(extent, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null);
    }

    /// <summary>
    /// Compile Commit 1 of a colliding SQL or ADO <c>CREATE TABLE</c> (evidence/r-q28-schema-write-open/pair-sql-*,
    /// pair-ado-*): increments <c>UniqueEntryCount</c> (<c>word1</c>) by 1 on <c>MSysObjects</c> (page 2, physical
    /// indexes 0 and 1, offsets 67 and 79) and <c>MSysACEs</c> (page 3, physical index 0, offset 67) while leaving
    /// <c>RowCount</c> and every other page untouched.
    /// </summary>
    private CompiledChange CompileDuplicateCatalogCounts(FileParticipant p)
    {
        var work = new Work(p);
        TableDefinition objects = _catalog.ObjectTable;
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        int[] objectIndexes = [.. objects.PhysicalIndexes.Select(i => i.Number)];
        int[] aceIndexes = [.. aces.PhysicalIndexes.Select(i => i.Number)];
        if (!work.Apply(new PageEdit(objects.FirstPage, new TableDefUniqueCountsDelta(objectIndexes, _d), PageRole.Catalog))
            || !work.Apply(new PageEdit(aces.FirstPage, new TableDefUniqueCountsDelta(aceIndexes, _d), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    /// <summary>
    /// Compile a single-commit create-and-drop for a failed DAO <c>TableDefs.Append</c> with 0 prefix LvProp steps
    /// (<c>evidence/r-q49-dt2-draftprops/draft-props-errors-accdb</c> pages 44–47 &amp; 60–61, <c>-mdb</c> pages 21–24
    /// &amp; 37–38: <c>E_AutoText</c> 3001, <c>E_TwoAuto</c> 3090, <c>E_Text256</c> 3017).
    /// </summary>
    private CompiledChange CompileCreateAndDropDaoTable(
        FileParticipant p,
        CreateTableRequest prefixRequest,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        DeferredCatalogCommit? absorbedDeferred,
        IReadOnlyList<PageEdit> extraCloseEdits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        if (absorbedDeferred is not null)
        {
            foreach (PageEdit edit in absorbedDeferred.Edits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
        }
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure, allowFreeInsideExtent: true))
        {
            return NotWritten(captureFailure);
        }
        if (work.Allocate(allocator) is not { } tdefPage
            || work.Allocate(allocator) is not { } mapPage)
        {
            return work.NotWritten();
        }
        extent = allocator.ExtentPages;
        TableDefSpec spec = Spec(prefixRequest, mapPage);
        byte[] tdefBytes = new byte[_d.PageSize];
        TableDefEncoder.Encode(tdefBytes, spec, _d);
        if (spec.Columns.Count == 0)
        {
            // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb (p44, p60 offset 0x08) & -mdb (p21, p37):
            // a freshly initialized 0-column TableDef page carries DefinitionLength = 0x0FF8 (PageSize - 8) until a column is added.
            _d.TableDef.DefinitionLength.Write(tdefBytes, (ulong)(_d.PageSize - _d.TableDef.ContinuationDataOffset));
        }
        tdefBytes[_d.DataPage.Kind.Offset] = DroppedTableDefKind;
        byte[] mapBytes = new byte[_d.PageSize];
        MapPages.Initialize(mapBytes, [[], []], _d);
        if (!work.Apply(new PageEdit(tdefPage, new WholePage(tdefBytes), PageRole.Catalog))
            || !work.Apply(new PageEdit(mapPage, new WholePage(mapBytes), PageRole.Map))
            || !work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(0, _d), PageRole.Map))
            || !work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(1, _d), PageRole.Map)))
        {
            return work.NotWritten();
        }
        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] row = new NativeValue[objects.Columns.Count];
        Array.Fill(row, NativeValue.Null);
        Set(objects, row, "Id", Long((int)tdefPage));
        Set(objects, row, "ParentId", Long(_catalog.TablesContainer!.Value));
        Set(objects, row, "Name", new NativeValue(NativeKind.Text) { Text = prefixRequest.Name });
        Set(objects, row, "Type", new NativeValue(NativeKind.Integer) { Integer = TableObjectType });
        Set(objects, row, "Flags", Long(NewTableFlags));
        Set(objects, row, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, row, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits });
        Set(objects, row, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (!work.Insert(this, objects, row, out RowId objectRow, extent: allocator.ExtentPages, externalAllocator: allocator))
        {
            return work.NotWritten();
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        List<RowId> aceRows = [];
        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
        {
            NativeValue[] ace = new NativeValue[aces.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(aces, ace, "ObjectId", Long((int)tdefPage));
            Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(aces, ace, "ACM", Long(acm));
            Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
            if (!work.Insert(this, aces, ace, out RowId aceRow, extent: allocator.ExtentPages, externalAllocator: allocator))
            {
                return work.NotWritten();
            }
            aceRows.Add(aceRow);
        }
        if (!work.Delete(this, objects, objectRow, allocator.ExtentPages, catalogDelete: true))
        {
            return work.NotWritten();
        }
        foreach (RowId aceRow in aceRows)
        {
            if (!work.Delete(this, aces, aceRow, allocator.ExtentPages, catalogDelete: true))
            {
                return work.NotWritten();
            }
        }
        foreach (PageEdit closeEdit in extraCloseEdits)
        {
            if (!work.Apply(closeEdit))
            {
                return work.NotWritten();
            }
        }
        List<uint> releasedAtClose = [tdefPage, mapPage];
        List<uint> reservedExtentPages = [];
        if (captureForExtent && allocator.AllocatedCount > 0 && CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore))
        {
            List<PageEdit> reserveEdits = [];
            List<uint> reserved = [];
            if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFailure, allowCrossByteWithinBlock: true))
            {
                work.Fail(reserveFailure!);
                return work.NotWritten();
            }
            foreach (PageEdit edit in reserveEdits)
            {
                if (!work.Apply(edit))
                {
                    return work.NotWritten();
                }
            }
            reservedExtentPages.AddRange(reserved);
            releasedAtClose.AddRange(reserved);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(extent, allocator.ExtentPages), p.Overlay);
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages);
    }

    /// <summary>
    /// Compile the rollback drop of a table just inserted in Commit 1 of a failing draft DAO TableDefs.Append
    /// (evidence/r-q28-schema-write-open/pair-dao-*, evidence/r-q49-dt2-draftprops/draft-props-errors-*): deletes the
    /// MSysObjects row (and releases any emptied LvProp LVAL page as 0x09 when <paramref name="catalogDelete"/> is true)
    /// and its two MSysACEs rows, deletes both map rows on <paramref name="mapPage"/>, optionally shrinks
    /// <paramref name="tdefPage"/> in-place, marks <paramref name="tdefPage"/> kind <see cref="DroppedTableDefKind"/>
    /// (0x08), and queues freed pages in <see cref="PhysicalChange.ReleasedAtClose"/> so page 1 frees them at Close.
    /// </summary>
    private CompiledChange CompileDropCreatedTable(
        FileParticipant p,
        uint tdefPage,
        uint mapPage,
        RowId objectRow,
        IReadOnlyList<RowId> aceRows,
        ulong currentExtent,
        bool queueReleasedAtClose = true,
        TableDefSpec? shrunkTableDefSpec = null,
        IReadOnlyList<PageEdit>? extraCloseEdits = null,
        bool catalogDelete = false)
    {
        var work = new Work(p);
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        List<uint> freedPages = [tdefPage, mapPage];
        List<uint> deleteReleased = [];
        if (!work.Delete(this, _catalog.ObjectTable, objectRow, currentExtent, catalogDelete: catalogDelete, releasedAtClose: deleteReleased))
        {
            return work.NotWritten();
        }
        foreach (RowId aceRow in aceRows)
        {
            if (!work.Delete(this, aces, aceRow, currentExtent, catalogDelete: catalogDelete, releasedAtClose: deleteReleased))
            {
                return work.NotWritten();
            }
        }
        foreach (uint pg in deleteReleased)
        {
            if (!freedPages.Contains(pg))
            {
                freedPages.Add(pg);
            }
        }
        var allocator = new PageAllocator(_cache, _d, currentExtent);
        foreach (uint freed in new[] { tdefPage, mapPage })
        {
            if (queueReleasedAtClose)
            {
                if (!allocator.CanFree(p.Overlay, freed, out string? freeFailure))
                {
                    return NotWritten(freeFailure);
                }
            }
            else
            {
                if (allocator.Free(p.Overlay, freed, out string? freeFailure) is not { } freeEdit)
                {
                    return NotWritten(freeFailure);
                }
                if (!work.Apply(freeEdit))
                {
                    return work.NotWritten();
                }
            }
        }
        IPageDelta tdefDropDelta = shrunkTableDefSpec is not null
            ? new ShrinkAndDropTableDefDelta(shrunkTableDefSpec, _d)
            : new BytePatch(_d.DataPage.Kind.Offset, [DroppedTableDefKind]);
        if (!work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(0, _d), PageRole.Map))
            || !work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(1, _d), PageRole.Map))
            || !work.Apply(new PageEdit(tdefPage, tdefDropDelta, PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (extraCloseEdits is not null)
        {
            foreach (PageEdit closeEdit in extraCloseEdits)
            {
                if (!work.Apply(closeEdit))
                {
                    return work.NotWritten();
                }
            }
        }
        return work.Change(_cache, queueReleasedAtClose ? freedPages : null);
    }

    private IReadOnlyList<uint>? ReadMapPagesForDrop(RowLocator map, out string? failure)
    {
        var source = new PageSource(_cache, _overlay);
        if (UsageMaps.Pages(source, _d, map, _pageCount, out TraversalFailure? travFail) is not { } pages)
        {
            failure = travFail?.Predicate ?? "usage map could not be read";
            return null;
        }
        using PinLeaseResult pin = source.PinLease(map.Page);
        if (pin.Succeeded && DataPages.CheckedSlot(pin.Bytes, map.Row, _d, out _) is { } slotView)
        {
            MapDeclaration? decl = MapDeclaration.Decode(pin.Bytes.Slice(slotView.Start, slotView.Length), _d, out _);
            if (decl is { IsInline: false })
            {
                List<uint> all = [.. pages];
                foreach (uint bmp in decl.BitmapPages)
                {
                    if (bmp != 0)
                    {
                        all.Add(bmp);
                    }
                }
                failure = null;
                return all;
            }
        }
        failure = null;
        return pages;
    }

    private bool IsLargeFileModeEnabled()
    {
        if (PinCopy(0) is not { } page0)
        {
            return false;
        }
        if (ProfileSelector.Select(page0, out FileProfile? profile, _d) != ProfileRefusal.None || profile is not { IsAce: true })
        {
            return false;
        }
        if (profile.IsLargeFileSealed)
        {
            return true;
        }
        return LargeFileProperty.TryRead(_catalog, new PageSource(_cache, _overlay), _d, out bool? enabled, out _)
            && enabled == true;
    }

    private bool TryValidateInlineFreeMapForDrop(RowLocator freeMap, string label, out string? failure) =>
        TryValidateFreeMapForDrop(freeMap, label, allowType1FreeMap: false, out _, out failure);

    private bool TryValidateFreeMapForDrop(
        RowLocator freeMap,
        string label,
        bool allowType1FreeMap,
        out List<uint> extraBitmapPages,
        out string? failure)
    {
        extraBitmapPages = [];
        var source = new PageSource(_cache, _overlay);
        using PinLeaseResult pin = source.PinLease(freeMap.Page);
        if (!pin.Succeeded)
        {
            failure = $"{label}: map page {freeMap.Page} could not be pinned";
            return false;
        }
        if (DataPages.CheckedSlot(pin.Bytes, freeMap.Row, _d, out string? slotFail) is not { Deleted: false } slotView)
        {
            failure = $"{label}: {slotFail ?? $"FreeMap slot {freeMap.Row} is deleted or unreadable"}";
            return false;
        }
        if (MapDeclaration.Decode(pin.Bytes.Slice(slotView.Start, slotView.Length), _d, out string? declFail) is not { } decl)
        {
            failure = $"{label}: {declFail ?? "FreeMap could not be decoded"}";
            return false;
        }
        if (!decl.IsInline)
        {
            if (!allowType1FreeMap)
            {
                int bmpCount = decl.BitmapPages.Count(static p => p != 0);
                failure = $"NotModelled.DropType1FreeMap: {label} uses a type-1 reference usage map ({bmpCount} bitmap page(s)), which is not recorded for DROP TABLE";
                return false;
            }
            foreach (uint bmp in decl.BitmapPages)
            {
                if (bmp != 0)
                {
                    extraBitmapPages.Add(bmp);
                }
            }
        }
        failure = null;
        return true;
    }

    private bool TryValidateRelocatedTableMaps(
        CatalogEntry entry,
        TableDefinition table,
        out HashSet<uint> distinctMapPages,
        out string? failure)
    {
        distinctMapPages = [];
        failure = null;
        string? localFailure = null;
        var claimedByPage = new Dictionary<uint, HashSet<byte>>();
        bool Claim(RowLocator loc, string label)
        {
            if (loc.Page == 0)
            {
                localFailure = $"{entry.Name}'s {label} references page 0";
                return false;
            }
            if (!claimedByPage.TryGetValue(loc.Page, out HashSet<byte>? slots))
            {
                slots = [];
                claimedByPage[loc.Page] = slots;
            }
            if (!slots.Add(loc.Row))
            {
                localFailure = $"{entry.Name}'s {label} duplicates map slot ({loc.Page},{loc.Row})";
                return false;
            }
            return true;
        }

        if (!Claim(table.OwnedMap, "OwnedMap") || !Claim(table.FreeMap, "FreeMap"))
        {
            failure = localFailure;
            return false;
        }
        foreach (PhysicalIndex phys in table.PhysicalIndexes)
        {
            if (!Claim(phys.OwnedMap, $"index {phys.Number} OwnedMap"))
            {
                failure = localFailure;
                return false;
            }
        }
        foreach (LvalColumnMapSpec lval in table.LongValueMaps)
        {
            if (!Claim(lval.OwnedMap, $"LVAL {lval.PhysicalNumber} OwnedMap")
                || !Claim(lval.FreeMap, $"LVAL {lval.PhysicalNumber} FreeMap"))
            {
                failure = localFailure;
                return false;
            }
        }

        foreach ((uint mp, HashSet<byte> claimedSlots) in claimedByPage)
        {
            if (PinCopy(mp) is not { } mapPageBytes)
            {
                failure = $"{entry.Name}'s map page {mp} could not be read";
                return false;
            }
            if (mapPageBytes[_d.DataPage.Kind.Offset] != 0x01
                || DataPages.IsLvalPage(mapPageBytes, _d)
                || _d.DataPage.Owner.Read(mapPageBytes) != 0)
            {
                failure = $"{entry.Name}'s map page {mp} is not a valid owner=0 UsageMap page";
                return false;
            }
            ulong rowCount = _d.DataPage.RowCount.Read(mapPageBytes);
            foreach (byte slot in claimedSlots)
            {
                if (slot >= rowCount || DataPages.CheckedSlot(mapPageBytes, slot, _d, out _) is not { Deleted: false })
                {
                    failure = $"{entry.Name}'s map slot ({mp},{slot}) is deleted or unreadable";
                    return false;
                }
            }
            for (ulong s = 0; s < rowCount; s++)
            {
                if (claimedSlots.Contains((byte)s))
                {
                    continue;
                }
                if (DataPages.CheckedSlot(mapPageBytes, (byte)s, _d, out _) is not { Deleted: true })
                {
                    failure = $"{entry.Name}'s map page {mp} has an unrelated live slot {s}";
                    return false;
                }
            }
            distinctMapPages.Add(mp);
        }
        return true;
    }

    private bool TryValidateSinglePageTableMaps(
        CatalogEntry entry,
        TableDefinition table,
        byte[] mapPage,
        bool enforceMapRowLimit,
        out string? failure)
    {
        failure = null;
        int expectedMapRows = 2 + table.PhysicalIndexes.Count + (table.LongValueMaps.Count * 2);
        ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
        bool mapsValid = table.OwnedMap.Row == 0 && table.FreeMap.Row == 1
            && _d.DataPage.Owner.Read(mapPage) == 0
            && (!enforceMapRowLimit || mapRowCount < MaxSinglePageMaps)
            && mapRowCount >= (ulong)expectedMapRows;
        if (mapsValid)
        {
            bool[] used = new bool[(int)mapRowCount];
            used[0] = true;
            used[1] = true;
            static bool Claim(RowLocator loc, uint mapPageNum, bool[] usedSlots) =>
                loc.Page == mapPageNum && loc.Row < usedSlots.Length && !usedSlots[loc.Row] && (usedSlots[loc.Row] = true);
            foreach (PhysicalIndex phys in table.PhysicalIndexes)
            {
                mapsValid &= Claim(phys.OwnedMap, table.OwnedMap.Page, used);
            }
            foreach (LvalColumnMapSpec lval in table.LongValueMaps)
            {
                mapsValid &= Claim(lval.OwnedMap, table.OwnedMap.Page, used)
                    && Claim(lval.FreeMap, table.OwnedMap.Page, used);
            }
            for (int slot = 0; mapsValid && slot < used.Length; slot++)
            {
                if (used[slot])
                {
                    if (DataPages.CheckedSlot(mapPage, (byte)slot, _d, out _) is not { Deleted: false })
                    {
                        mapsValid = false;
                    }
                }
                else if (DataPages.CheckedSlot(mapPage, (byte)slot, _d, out _) is not { Deleted: true })
                {
                    mapsValid = false;
                }
            }
        }
        if (!mapsValid)
        {
            failure = $"{entry.Name}'s map page holds {mapRowCount} maps (expected {expectedMapRows} live slots covering table owned/free, {table.PhysicalIndexes.Count} index(es) and {table.LongValueMaps.Count} LVAL column(s))";
            return false;
        }
        return true;
    }

    private sealed record DropTableTargetPlan(
        CatalogEntry Entry,
        TableDefinition Table,
        uint MapPage,
        List<uint> OwnedPages,
        List<(uint Page, byte Slot)> SecondaryOwnedSlots,
        List<(uint Page, byte Slot)> SecondaryFreeSlots,
        RowLocator OwnedMapLocator,
        RowLocator FreeMapLocator,
        List<(int Offset, byte Mask)>? SameTxnIndexMapClears,
        bool DeleteAces,
        bool InSameTxn);

    private bool TryPrepareSingleTableDropPlan(
        CatalogEntry entry,
        TableDefinition table,
        bool inSameTxn,
        bool clearIndexMapBits,
        bool deleteAces,
        out DropTableTargetPlan? plan,
        out string? failure)
    {
        plan = null;
        bool allowLargeFile = IsLargeFileModeEnabled();
        if (table.Segments.Count != 1 && !allowLargeFile)
        {
            failure = $"NotModelled.DropMultiSegmentTableDef: DROP TABLE of '{entry.Name}' spanning {table.Segments.Count} TableDef pages is not recorded";
            return false;
        }
        uint mapPageNumber = table.OwnedMap.Page;
        byte[]? primaryMapPage = PinCopy(mapPageNumber);
        List<uint> ownedPages = [];
        HashSet<uint> ownedSet = [];
        void AddOwnedPage(uint pg)
        {
            if (ownedSet.Add(pg))
            {
                ownedPages.Add(pg);
            }
        }
        void AddOwned(IReadOnlyList<uint> pages)
        {
            foreach (uint pg in pages)
            {
                AddOwnedPage(pg);
            }
        }

        foreach (var seg in table.Segments)
        {
            AddOwnedPage(seg.Page);
        }
        if (ownedPages.Count == 0)
        {
            AddOwnedPage(table.FirstPage);
        }

        if (allowLargeFile)
        {
            if (!TryValidateRelocatedTableMaps(entry, table, out HashSet<uint> distinctMapPages, out failure))
            {
                return false;
            }
            foreach (uint mp in distinctMapPages.Order())
            {
                AddOwnedPage(mp);
            }
        }
        else
        {
            if (table.FreeMap.Page != mapPageNumber || primaryMapPage is null)
            {
                failure = $"{entry.Name}'s maps are not on one readable map page";
                return false;
            }
            if (!TryValidateSinglePageTableMaps(entry, table, primaryMapPage, enforceMapRowLimit: false, out failure))
            {
                return false;
            }
            AddOwnedPage(mapPageNumber);
        }

        if (!TryValidateFreeMapForDrop(table.FreeMap, $"{entry.Name}'s FreeMap", allowLargeFile, out List<uint> freeMapBitmaps, out failure))
        {
            return false;
        }
        AddOwned(freeMapBitmaps);

        if (ReadMapPagesForDrop(table.OwnedMap, out string? dataMapFail) is not { } dataPages)
        {
            failure = $"{entry.Name}'s OwnedMap: {dataMapFail}";
            return false;
        }
        AddOwned(dataPages);

        List<(uint Page, byte Slot)> secondaryOwnedSlots = [];
        List<(uint Page, byte Slot)> secondaryFreeSlots = [];
        List<(int Offset, byte Mask)>? sameTxnIndexMapClears = null;
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (ReadMapPagesForDrop(pi.OwnedMap, out string? idxMapFail) is not { } idxPages)
            {
                failure = $"{entry.Name}'s index {pi.Number} OwnedMap: {idxMapFail}";
                return false;
            }
            AddOwned(idxPages);
            secondaryOwnedSlots.Add((pi.OwnedMap.Page, pi.OwnedMap.Row));
            if ((inSameTxn || clearIndexMapBits) && pi.OwnedMap.Page == mapPageNumber && primaryMapPage is not null)
            {
                foreach (uint idxPg in idxPages)
                {
                    if (MapPages.TryInlineBit(primaryMapPage, pi.OwnedMap.Row, idxPg, _d, out int bitOff, out byte bitMask, out _))
                    {
                        (sameTxnIndexMapClears ??= []).Add((bitOff, bitMask));
                    }
                }
            }
        }
        foreach (LvalColumnMapSpec lv in table.LongValueMaps)
        {
            if (ReadMapPagesForDrop(lv.OwnedMap, out string? lvMapFail) is not { } lvPages)
            {
                failure = $"{entry.Name}'s LVAL column {lv.PhysicalNumber} OwnedMap: {lvMapFail}";
                return false;
            }
            if (!TryValidateFreeMapForDrop(lv.FreeMap, $"{entry.Name}'s LVAL column {lv.PhysicalNumber} FreeMap", allowLargeFile, out List<uint> lvFreeBitmaps, out failure))
            {
                return false;
            }
            AddOwned(lvPages);
            AddOwned(lvFreeBitmaps);
            secondaryOwnedSlots.Add((lv.OwnedMap.Page, lv.OwnedMap.Row));
            secondaryFreeSlots.Add((lv.FreeMap.Page, lv.FreeMap.Row));
        }
        secondaryOwnedSlots.Sort(static (a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Slot.CompareTo(b.Slot));
        secondaryFreeSlots.Sort(static (a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Slot.CompareTo(b.Slot));

        plan = new DropTableTargetPlan(
            entry,
            table,
            mapPageNumber,
            ownedPages,
            secondaryOwnedSlots,
            secondaryFreeSlots,
            table.OwnedMap,
            table.FreeMap,
            sameTxnIndexMapClears,
            deleteAces,
            inSameTxn);
        return true;
    }

    private sealed record ChildRelationDropPlan(
        TableDefinition RelationshipsTable,
        IReadOnlyList<RowId> RelationObjectRows,
        IReadOnlyList<RowId> RelationAceRows,
        IReadOnlyList<RowId> RelationCatalogRows,
        IReadOnlyList<(uint ParentPage, byte[] UpdatedParentTdef)> UpdatedParentTdefs);

    private bool TryPrepareChildRelationDropPlan(
        CatalogEntry childEntry,
        TableDefinition childTable,
        IReadOnlyList<Relationship> childRelationships,
        out ChildRelationDropPlan? plan,
        out SchemaRefusal? refusal)
    {
        plan = null;
        refusal = null;
        if (SystemTable("MSysRelationships", out string? relTableFailure) is not { } relationshipsTable)
        {
            refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': MSysRelationships could not be read: {relTableFailure}");
            return false;
        }
        IReadOnlyList<SystemRow>? objRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysObjects",
            [("Id", NativeTypes.Long), ("ParentId", NativeTypes.Long), ("Name", NativeTypes.Text), ("Type", NativeTypes.Integer)], out string? objReadFail, _overlay);
        if (objRows is null)
        {
            refusal = new SchemaRefusal(null, "MSysObjects: " + objReadFail);
            return false;
        }
        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs",
            [("ObjectId", NativeTypes.Long)], out string? aceReadFail, _overlay);
        if (aceRows is null)
        {
            refusal = new SchemaRefusal(null, "MSysACEs: " + aceReadFail);
            return false;
        }
        IReadOnlyList<SystemRow>? relRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysRelationships",
            [("szRelationship", NativeTypes.Text)], out string? relRowsFail, _overlay);
        if (relRows is null)
        {
            refusal = new SchemaRefusal(null, "MSysRelationships: " + relRowsFail);
            return false;
        }

        List<RowId> relObjRows = [];
        List<RowId> relAceRows = [];
        List<RowId> relCatRows = [];
        Dictionary<uint, (CatalogEntry ParentEntry, TableDefinition ParentTable, HashSet<uint> ChildLogicalNumbers)> parentRemovals = [];

        foreach (Relationship rel in childRelationships)
        {
            SystemRow? relObjRow = null;
            foreach (SystemRow r in objRows)
            {
                if (r[1].Kind == NativeKind.Long && (int)r[1].Integer == RelationshipsContainerId
                    && r[3].Kind == NativeKind.Integer && r[3].Integer == RelationshipObjectType
                    && r[2].Kind == NativeKind.Text && r[2].Text is { } n)
                {
                    FieldNameClash clash = FieldNameLookupClashOf(n, rel.Name, _sortOrder, out string? clashUndecided);
                    if (clash == FieldNameClash.Undecided)
                    {
                        refusal = new SchemaRefusal(null, clashUndecided);
                        return false;
                    }
                    if (clash == FieldNameClash.Duplicate)
                    {
                        relObjRow = r;
                        break;
                    }
                }
            }
            if (relObjRow is null || relObjRow[0].Kind != NativeKind.Long)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': MSysObjects Type 8 row for relationship '{rel.Name}' was not found");
                return false;
            }
            int relObjId = (int)relObjRow[0].Integer;
            relObjRows.Add(relObjRow.Root);
            foreach (SystemRow ace in aceRows)
            {
                if (ace[0].Kind == NativeKind.Long && (int)ace[0].Integer == relObjId)
                {
                    relAceRows.Add(ace.Root);
                }
            }
            int relRowCountBefore = relCatRows.Count;
            foreach (SystemRow rr in relRows)
            {
                if (rr[0].Kind == NativeKind.Text && rr[0].Text is { } rn)
                {
                    FieldNameClash clash = FieldNameLookupClashOf(rn, rel.Name, _sortOrder, out string? clashUndecided);
                    if (clash == FieldNameClash.Undecided)
                    {
                        refusal = new SchemaRefusal(null, clashUndecided);
                        return false;
                    }
                    if (clash == FieldNameClash.Duplicate)
                    {
                        relCatRows.Add(rr.Root);
                    }
                }
            }
            if (relCatRows.Count == relRowCountBefore)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': MSysRelationships rows for '{rel.Name}' were not found");
                return false;
            }

            string? parentFail = null;
            if (FindTable(rel.Table) is not { } parentEntry || Table(parentEntry, out parentFail) is not { } parentTable)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': parent table '{rel.Table}' for relationship '{rel.Name}' could not be read: {parentFail}");
                return false;
            }
            LogicalIndex? childFkLogical = null;
            foreach (LogicalIndex li in childTable.LogicalIndexes)
            {
                if (li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ChildRelatedTableType)
                {
                    FieldNameClash clash = FieldNameComparison.ConstraintNameLookupClashOf(li.Name, rel.Name, _sortOrder, out string? clashUndecided);
                    if (clash == FieldNameClash.Undecided)
                    {
                        refusal = new SchemaRefusal(null, clashUndecided);
                        return false;
                    }
                    if (clash == FieldNameClash.Duplicate)
                    {
                        childFkLogical = li;
                        break;
                    }
                }
            }
            if (childFkLogical is null)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': child table has no FK logical index matching '{rel.Name}'");
                return false;
            }
            if (!parentRemovals.TryGetValue(parentTable.FirstPage, out var entryBucket))
            {
                entryBucket = (parentEntry, parentTable, []);
                parentRemovals[parentTable.FirstPage] = entryBucket;
            }
            entryBucket.ChildLogicalNumbers.Add((uint)childFkLogical.Number);
        }

        List<(uint ParentPage, byte[] UpdatedParentTdef)> updatedParents = [];
        foreach ((uint parentPage, (CatalogEntry parentEntry, TableDefinition parentTable, HashSet<uint> childLogicalNums)) in parentRemovals)
        {
            if (TableDefEncoder.SpecOf(parentTable, out string? pSpecFail) is not { } parentSpec)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': parent table '{parentEntry.Name}' TableDef: {pSpecFail}");
                return false;
            }
            if (PinCopy(parentPage) is not { } pStored || !LiveTableDefMatchesStored(pStored, parentSpec))
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': parent table '{parentEntry.Name}' TableDef page {parentPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)");
                return false;
            }
            List<LogicalIndexSpec> remainingParentLogicals = [];
            int matchedCount = 0;
            foreach (LogicalIndexSpec li in parentSpec.LogicalIndexes)
            {
                if (li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ParentRelatedTableType
                    && li.RelatedTable == childTable.FirstPage
                    && childLogicalNums.Contains(li.RelatedIndex))
                {
                    matchedCount++;
                    continue;
                }
                remainingParentLogicals.Add(li);
            }
            if (matchedCount != childLogicalNums.Count)
            {
                refusal = new SchemaRefusal(null, $"DROP TABLE of '{childEntry.Name}': parent table '{parentEntry.Name}' matched {matchedCount} of {childLogicalNums.Count} hidden relationship logical indexes");
                return false;
            }
            TableDefSpec newParentSpec = parentSpec with { LogicalIndexes = remainingParentLogicals };
            updatedParents.Add((parentPage, EncodeTableDefPreservingTail(newParentSpec, pStored)));
        }

        plan = new ChildRelationDropPlan(relationshipsTable, relObjRows, relAceRows, relCatRows, updatedParents);
        return true;
    }

    private CompiledChange CompileDropTables(
        FileParticipant p,
        IReadOnlyList<(CatalogEntry Entry, TableDefinition Table)> targets)
    {
        var work = new Work(p);
        List<DropTableTargetPlan> plans = new(targets.Count);
        foreach ((CatalogEntry entry, TableDefinition table) in targets)
        {
            if (!TryPrepareSingleTableDropPlan(entry, table, inSameTxn: false, clearIndexMapBits: false, deleteAces: true, out DropTableTargetPlan? plan, out string? planFail))
            {
                return NotWritten(planFail!);
            }
            plans.Add(plan!);
        }

        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs", [("ObjectId", NativeTypes.Long)], out string? readFailure, _overlay);
        if (aceRows is null)
        {
            return NotWritten("MSysACEs: " + readFailure);
        }

        List<uint> releasedPages = [];
        HashSet<uint> releasedSet = [];
        void AddReleasedPage(uint pg)
        {
            if (releasedSet.Add(pg))
            {
                releasedPages.Add(pg);
            }
        }
        foreach (DropTableTargetPlan plan in plans)
        {
            foreach (uint pg in plan.OwnedPages)
            {
                AddReleasedPage(pg);
            }
        }

        foreach (DropTableTargetPlan plan in plans)
        {
            List<uint> objReleased = [];
            if (!work.Delete(this, _catalog.ObjectTable, plan.Entry.Root, catalogDelete: true, releasedAtClose: objReleased))
            {
                return work.NotWritten();
            }
            foreach (uint pg in objReleased)
            {
                AddReleasedPage(pg);
            }
            foreach (SystemRow ace in aceRows.Where(r => r[0].Kind == NativeKind.Long && r[0].Integer == plan.Entry.Id))
            {
                List<uint> aceReleased = [];
                if (!work.Delete(this, aces, ace.Root, releasedAtClose: aceReleased))
                {
                    return work.NotWritten();
                }
                foreach (uint pg in aceReleased)
                {
                    AddReleasedPage(pg);
                }
            }
        }

        var allocator = new PageAllocator(_cache, _d, _pageCount);
        foreach (uint freed in releasedPages)
        {
            if (!allocator.CanFree(p.Overlay, freed, out string? freeFailure))
            {
                return NotWritten(freeFailure);
            }
        }

        foreach (DropTableTargetPlan plan in plans)
        {
            foreach ((uint mapPage, byte slot) in plan.SecondaryOwnedSlots)
            {
                if (!work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(slot, _d), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
            foreach ((uint mapPage, byte slot) in plan.SecondaryFreeSlots)
            {
                if (!work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(slot, _d), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
            if (!work.Apply(new PageEdit(plan.OwnedMapLocator.Page, new DataPageDeleteDelta(plan.OwnedMapLocator.Row, _d), PageRole.Map))
                || !work.Apply(new PageEdit(plan.FreeMapLocator.Page, new DataPageDeleteDelta(plan.FreeMapLocator.Row, _d), PageRole.Map))
                || !work.Apply(new PageEdit(plan.Table.FirstPage, new BytePatch(_d.DataPage.Kind.Offset, [DroppedTableDefKind]), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
            for (int segIdx = 1; segIdx < plan.Table.Segments.Count; segIdx++)
            {
                if (!work.Apply(new PageEdit(plan.Table.Segments[segIdx].Page, new BytePatch(_d.DataPage.Kind.Offset, [DroppedTableDefKind]), PageRole.Catalog)))
                {
                    return work.NotWritten();
                }
            }
        }
        return work.Change(_cache, releasedPages);
    }

    private CompiledChange CompileDropTable(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        bool inSameTxn = false,
        bool clearIndexMapBits = false,
        TableDefinition? complexColsTable = null,
        IReadOnlyList<SystemRow>? complexRowsToDelete = null,
        IReadOnlyList<(CatalogEntry FlatEntry, TableDefinition FlatTable)>? complexBackingTables = null,
        ChildRelationDropPlan? childRelationPlan = null)
    {
        var work = new Work(p);
        List<DropTableTargetPlan> plans = [];
        if (complexBackingTables is { Count: > 0 })
        {
            foreach ((CatalogEntry flatEntry, TableDefinition flatTable) in complexBackingTables)
            {
                if (!TryPrepareSingleTableDropPlan(flatEntry, flatTable, inSameTxn: false, clearIndexMapBits: false, deleteAces: false, out DropTableTargetPlan? flatPlan, out string? flatFail))
                {
                    return NotWritten(flatFail!);
                }
                plans.Add(flatPlan!);
            }
        }
        if (!TryPrepareSingleTableDropPlan(entry, table, inSameTxn, clearIndexMapBits, deleteAces: true, out DropTableTargetPlan? hostPlan, out string? hostFail))
        {
            return NotWritten(hostFail!);
        }
        plans.Add(hostPlan!);

        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs", [("ObjectId", NativeTypes.Long)], out string? readFailure, _overlay);
        if (aceRows is null)
        {
            return NotWritten("MSysACEs: " + readFailure);
        }

        List<uint> releasedPages = [];
        HashSet<uint> releasedSet = [];
        void AddReleasedPage(uint pg)
        {
            if (releasedSet.Add(pg))
            {
                releasedPages.Add(pg);
            }
        }
        foreach (DropTableTargetPlan plan in plans)
        {
            foreach (uint pg in plan.OwnedPages)
            {
                AddReleasedPage(pg);
            }
        }

        if (childRelationPlan is not null)
        {
            // r-def-cat-txn/cat-drop-table-in-relation (call 26), r-fix-cat-txn/cat-drop-table-in-relation
            // (calls 40, 44-51, 82-93), r-def-expr-sql/ddl-drop-and-missing-objects (calls 72, 77):
            // remove foreign/child-side relationship catalog rows and parent hidden .r* logical indexes before dropping the child table.
            foreach (RowId relObjRow in childRelationPlan.RelationObjectRows)
            {
                List<uint> relReleased = [];
                if (!work.Delete(this, _catalog.ObjectTable, relObjRow, catalogDelete: true, releasedAtClose: relReleased))
                {
                    return work.NotWritten();
                }
                foreach (uint pg in relReleased)
                {
                    AddReleasedPage(pg);
                }
            }
            foreach (RowId relAceRow in childRelationPlan.RelationAceRows)
            {
                List<uint> relReleased = [];
                if (!work.Delete(this, aces, relAceRow, catalogDelete: true, releasedAtClose: relReleased))
                {
                    return work.NotWritten();
                }
                foreach (uint pg in relReleased)
                {
                    AddReleasedPage(pg);
                }
            }
            foreach (RowId relRow in childRelationPlan.RelationCatalogRows)
            {
                List<uint> relReleased = [];
                if (!work.Delete(this, childRelationPlan.RelationshipsTable, relRow, catalogDelete: true, releasedAtClose: relReleased))
                {
                    return work.NotWritten();
                }
                foreach (uint pg in relReleased)
                {
                    AddReleasedPage(pg);
                }
            }
            foreach ((uint parentPage, byte[] updatedParentTdef) in childRelationPlan.UpdatedParentTdefs)
            {
                if (!work.Apply(new PageEdit(parentPage, new WholePage(updatedParentTdef), PageRole.Catalog)))
                {
                    return work.NotWritten();
                }
            }
        }

        if (complexColsTable is not null && complexRowsToDelete is { Count: > 0 })
        {
            foreach (SystemRow ccRow in complexRowsToDelete)
            {
                List<uint> ccReleased = [];
                if (!work.Delete(this, complexColsTable, ccRow.Root, releasedAtClose: ccReleased))
                {
                    return work.NotWritten();
                }
                foreach (uint pg in ccReleased)
                {
                    AddReleasedPage(pg);
                }
            }
        }

        foreach (DropTableTargetPlan plan in plans)
        {
            List<uint> objReleased = [];
            // evidence/r-q54-excl-ddl-ix-cmd/qd-deferred-then-ddl-mdb (call 89 DROP TABLE T2):
            // catalogDelete: true allows removing an MSysObjects row with inline LvProp on Jet 4 MDB as well as ACCDB.
            if (!work.Delete(this, _catalog.ObjectTable, plan.Entry.Root, catalogDelete: true, releasedAtClose: objReleased))
            {
                return work.NotWritten();
            }
            foreach (uint pg in objReleased)
            {
                AddReleasedPage(pg);
            }
            if (plan.DeleteAces)
            {
                foreach (SystemRow ace in aceRows.Where(r => r[0].Kind == NativeKind.Long && r[0].Integer == plan.Entry.Id))
                {
                    List<uint> aceReleased = [];
                    if (!work.Delete(this, aces, ace.Root, releasedAtClose: aceReleased))
                    {
                        return work.NotWritten();
                    }
                    foreach (uint pg in aceReleased)
                    {
                        AddReleasedPage(pg);
                    }
                }
            }
        }

        var allocator = new PageAllocator(_cache, _d, _pageCount);
        foreach (uint freed in releasedPages)
        {
            // Verify every owned page is currently allocated in page 1 without editing page 1 during the statement:
            // evidence/r-q15-ddl-open/counter-drop-pages, evidence/r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb,
            // r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-mdb, r-q73-lab-ready-gate/drop-table-after-drop-index-and-complex-drop-accdb:
            // leave page 1 untouched live and free all owned pages in page 1 at Close.
            if (!allocator.CanFree(p.Overlay, freed, out string? freeFailure))
            {
                return NotWritten(freeFailure);
            }
        }

        foreach (DropTableTargetPlan plan in plans)
        {
            // evidence/r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-accdb, r-q54-excl-ddl-ix-cmd/drop-populated-indexed-lval-mdb (page 43 / page 20):
            // ACE deletes secondary OwnedMap slots in ascending slot order (e.g. PK=2, LVAL owned=3, IX=5), then
            // secondary FreeMap slots (LVAL free=4), then table OwnedMap (0) and FreeMap (1).
            if (plan.SameTxnIndexMapClears is not null)
            {
                foreach ((int bitOff, byte bitMask) in plan.SameTxnIndexMapClears)
                {
                    if (!work.Apply(new PageEdit(plan.MapPage, new BitDelta(bitOff, 0, bitMask), PageRole.Map)))
                    {
                        return work.NotWritten();
                    }
                }
            }
            foreach ((uint mapPage, byte slot) in plan.SecondaryOwnedSlots)
            {
                if (!work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(slot, _d), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
            foreach ((uint mapPage, byte slot) in plan.SecondaryFreeSlots)
            {
                if (!work.Apply(new PageEdit(mapPage, new DataPageDeleteDelta(slot, _d), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
            IPageDelta tdefDropDelta;
            if (plan.InSameTxn)
            {
                tdefDropDelta = new BytePatch(0, BuildSameTxnDroppedTableDefPage(plan.MapPage));
            }
            else if (p.Overlay.ContainsChangedPage(plan.Table.FirstPage))
            {
                // evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb (12304ba162.a1 accdb-after-commit page 46,
                // mdb-after-commit page 23): dropping an existing persisted table whose TDEF was edited earlier in the same
                // BeginTrans (e.g. DROP INDEX IX_DropMe ON TDropMe -> DROP TABLE TDropMe) discards the in-txn TDEF rewrite
                // and publishes the pre-txn base TDEF bytes with byte 0 patched to 0x08 (DroppedTableDefKind).
                using PinLeaseResult basePin = _cache.PinLease(plan.Table.FirstPage);
                if (!basePin.Succeeded)
                {
                    return NotWritten($"base TableDef page {plan.Table.FirstPage} could not be pinned for transactional DROP TABLE");
                }
                byte[] restoredTdef = basePin.Bytes.ToArray();
                restoredTdef[_d.DataPage.Kind.Offset] = DroppedTableDefKind;
                tdefDropDelta = new WholePage(restoredTdef);
            }
            else
            {
                tdefDropDelta = new BytePatch(_d.DataPage.Kind.Offset, [DroppedTableDefKind]);
            }
            if (!work.Apply(new PageEdit(plan.OwnedMapLocator.Page, new DataPageDeleteDelta(plan.OwnedMapLocator.Row, _d), PageRole.Map))
                || !work.Apply(new PageEdit(plan.FreeMapLocator.Page, new DataPageDeleteDelta(plan.FreeMapLocator.Row, _d), PageRole.Map))
                || !work.Apply(new PageEdit(plan.Table.FirstPage, tdefDropDelta, PageRole.Catalog)))
            {
                return work.NotWritten();
            }
            for (int segIdx = 1; segIdx < plan.Table.Segments.Count; segIdx++)
            {
                if (!work.Apply(new PageEdit(plan.Table.Segments[segIdx].Page, new BytePatch(_d.DataPage.Kind.Offset, [DroppedTableDefKind]), PageRole.Catalog)))
                {
                    return work.NotWritten();
                }
            }
        }
        return work.Change(_cache, releasedPages);
    }

    /// <summary>
    /// Empty dropped TableDef image written when a table created inside depth-1 BeginTrans is dropped in the same
    /// transaction before CommitTrans (<c>evidence/r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-accdb</c> page 46,
    /// <c>evidence/r-q53-conv-abspos-subq-loc/txnddl-commit-rollback-mdb</c> page 23).
    /// </summary>
    private byte[] BuildSameTxnDroppedTableDefPage(uint mapPageNumber)
    {
        byte[] page = new byte[_d.PageSize];
        page[0] = DroppedTableDefKind;
        page[1] = 0x01;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(2, 2), 0x0FB7);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(8, 4), 0x00000FF8u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(12, 4), 0x00000659u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(24, 4), 1u);
        page[40] = UserTableType;
        page[55] = 0x00;
        page[56] = (byte)(mapPageNumber & 0xFF);
        page[57] = (byte)((mapPageNumber >> 8) & 0xFF);
        page[58] = (byte)((mapPageNumber >> 16) & 0xFF);
        page[59] = 0x01;
        page[60] = (byte)(mapPageNumber & 0xFF);
        page[61] = (byte)((mapPageNumber >> 8) & 0xFF);
        page[62] = (byte)((mapPageNumber >> 16) & 0xFF);
        page[63] = 0xFF;
        page[64] = 0xFF;
        return page;
    }
}
