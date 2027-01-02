using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

public sealed partial class SchemaWriter
{
    /// <summary>
    /// CREATE [UNIQUE] INDEX on an existing table, empty or populated, with or without existing indexes or LVAL columns
    /// (evidence/r-q11-ddl-closure/create-then-index, evidence/r-q21-ddl-types/ix-*,
    /// evidence/r-q34-ddl-sweep/ix-cat1b-*, ix-nonuq-rows-*, uqix-*, evidence/r-q43-schema-lval-index/ix-lval-*):
    /// allocate the index leaf, add the index's map to
    /// the table's map page (its next row, after the table's owned/free maps, any existing index maps, and any LVAL
    /// column maps), populate the single uncompressed leaf over existing rows through the one ISAM index writer
    /// (<see cref="IndexEntryInsert"/>), rewrite the TableDef keeping physical indexes and 12-byte stats blocks in
    /// creation order (with stats <c>(entries, distinct, 0)</c> for a bulk-built index) and inserting the logical index
    /// in General Legacy (<c>1033/0</c>) name order while keeping its creation-order <c>LogicalNumber</c>, and set the
    /// table's MSysObjects <c>DateUpdate</c> to <paramref name="dateUpdateBits"/>.
    /// </summary>
    public SchemaOutcome CreateIndex(TransactionCoordinator workspace, CreateIndexRequest request, ulong dateUpdateBits, Func<int, bool>? acceptsError = null, bool fromDraftTableCreate = false)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 2 || (workspace.Depth == 2 && isJet4Mdb))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: CREATE INDEX inside nested BeginTrans (depth > 2, or Jet 4 MDB depth 2) is not recorded"), default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            // evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb (12304ba162.a1),
            // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 18, 29, 45, 272):
            // depth-1 (ACCDB/MDB) and depth-2 (ACCDB) SQL non-unique single-column ascending Long or Text CREATE INDEX on a single-page TDEF in a shared session.
            if (request.Route != SchemaRoute.Sql
                || workspace.IsExclusiveSession(_cache)
                || workspace.TryPeekDeferredCatalogCommit(_cache, out _)
                || request.Index.Unique
                || request.Index.PrimaryKey
                || request.Index.DisallowNull
                || request.Index.IgnoreNull
                || request.Index.IsGeneratedName
                || request.Index.Fields.Count != 1
                || (request.Index.Descending is { Count: > 0 } && request.Index.Descending[0]))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: CREATE INDEX inside BeginTrans is recorded only for shared SQL non-unique single-column ascending Long/Text index (evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb, evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb)"), default, _pageCount);
            }
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "CreateIndex while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado or SchemaRoute.Dao))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX on {request.Route} route (only SQL, ADO, and DAO Indexes.Append are recorded: r-q11, r-q21-ddl-types, r-q34-ddl-sweep, r-q52-ddl-make-domain)"), default, _pageCount);
        }
        bool isRecordedAdoMemoCreateIndex = request.Route == SchemaRoute.Ado
            && !workspace.IsExclusiveSession(_cache)
            && !request.FromAlterTableConstraint
            && !request.Index.Unique
            && !request.Index.PrimaryKey
            && !request.Index.DisallowNull
            && !request.Index.IgnoreNull
            && !request.Index.IsGeneratedName
            && request.Index.Fields.Count == 1
            && (request.Index.Descending is null || request.Index.Descending.All(d => !d));
        // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb}:
        // shared SQL & ADO ascending 1-3 column UNIQUE (named, or 1-col unnamed ALTER TABLE ADD UNIQUE)
        // over Long, Text, DateTime, Currency, Double, Guid on both ACCDB and Jet 4 MDB.
        bool isCandidateTargetedUnique = !workspace.IsExclusiveSession(_cache)
            && request.Route is SchemaRoute.Sql or SchemaRoute.Ado
            && request.Index.Unique
            && !request.Index.PrimaryKey
            && !request.Index.DisallowNull
            && !request.Index.IgnoreNull
            && request.Index.Fields.Count is >= 1 and <= 3
            && (!request.Index.IsGeneratedName || request.Index.Fields.Count == 1)
            && (request.Index.Descending is null || request.Index.Descending.All(d => !d));
        if (isJet4Mdb && request.Route == SchemaRoute.Ado && !isRecordedAdoMemoCreateIndex && !isCandidateTargetedUnique)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX on a Jet 4 MDB via ADO is not recorded (only DAO/SQL, single-column ascending non-unique Memo, and 1-3 col ascending UNIQUE are recorded: evidence/r-q34-ddl-sweep, r-q111, r-q128-ddl-targeted)"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX on {request.Table}, which the catalog does not list (ACE's refusal is not recorded)"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? failure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, failure), default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            if (table.TableType != 0x4E
                || table.Segments.Count > 1
                || table.LongValueMaps.Count > 0
                || table.Columns.Any(c => c.TypeCode == NativeTypes.Complex || ScalarCodecs.IsCalculated(c, _d.Payload) || c.CalculatedResultType is not null))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: CREATE INDEX on multi-page, LVAL, complex, calculated, or system TableDef inside BeginTrans is not recorded (evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb)"), default, _pageCount);
            }
            string[] depth1ColNames = [.. table.Columns.Select(c => c.Name)];
            if (!TryMatchFieldName(request.Index.Fields[0], depth1ColNames, out int d1ColIdx, out _)
                || d1ColIdx < 0
                || table.Columns[d1ColIdx].TypeCode is not (NativeTypes.Long or NativeTypes.Text)
                || (workspace.Depth == 2 && table.Columns[d1ColIdx].TypeCode != NativeTypes.Text))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: CREATE INDEX on unrecorded column type inside BeginTrans (evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb, evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb)"), default, _pageCount);
            }
        }
        NewIndex index = request.Index;
        if (request.Route == SchemaRoute.Dao)
        {
            if (index.Fields.Count == 0)
            {
                return new SchemaOutcome(new SchemaRefusal(3264, null), default, _pageCount);
            }
            if (!IsValidName(index.Name))
            {
                return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
            }
            if (index.PrimaryKey && index.IgnoreNull)
            {
                // evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb (TE3 IX_PrimIgn: Primary=-1, IgnoreNulls=-1):
                // ACE coerces Primary + IgnoreNulls to Primary=0, Unique=-1, Required=-1, IgnoreNulls=-1 (flags=0x8B, IndexType=0x00).
                index = index with { PrimaryKey = false, Unique = true, DisallowNull = true };
            }
        }
        if (index.IsGeneratedName && isJet4Mdb && !isCandidateTargetedUnique)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ADD PRIMARY KEY unnamed constraint in a Jet 4 MDB is not recorded (161c1bec14.a1 records CREATE TABLE only)"), default, _pageCount);
        }
        bool allowSqlUniqueLogicalGap = !isJet4Mdb
            && !workspace.IsExclusiveSession(_cache)
            && request.Route == SchemaRoute.Sql
            && index.Unique
            && !index.PrimaryKey
            && !index.DisallowNull
            && !index.IgnoreNull
            && !index.IsGeneratedName
            && index.Fields.Count == 1
            && (index.Descending is null || index.Descending.Count == 0 || !index.Descending[0]);
        // evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb (shared depth-1 SQL),
        // evidence/r-cplx-rebuild/create-rb-rich2-accdb (348ec9331f.a1 call 10),
        // evidence/r-cplx-rebuild/create-rb-rich2-mdb (1de2250d4c.a1 call 10):
        // SQL CREATE INDEX on a table holding a parent-side .r* FK logical index is recorded for shared depth-1 SQL
        // and for exclusive depth-0 non-unique non-primary SQL (without IgnoreNull/DisallowNull) on an empty table
        // (both ACCDB and Jet 4 MDB).
        bool allowSqlParentRelIndex = request.Route == SchemaRoute.Sql
            && ((workspace.Depth == 1 && !workspace.IsExclusiveSession(_cache))
                || (workspace.Depth == 0
                    && workspace.IsExclusiveSession(_cache)
                    && table.RowCount == 0
                    && !index.PrimaryKey
                    && !index.Unique
                    && !index.IgnoreNull
                    && !index.DisallowNull));
        if (ExistingIndexesRefusal(table, index, request.Route, allowLogicalGap: allowSqlUniqueLogicalGap, allowSqlParentRelIndex: allowSqlParentRelIndex) is { } existingRefusal)
        {
            return new SchemaOutcome(existingRefusal, default, _pageCount);
        }
        if (IndexRefusal(index, [.. table.Columns.Select(c => (c.Name, c.TypeCode, c.CalculatedResultType is not null || ScalarCodecs.IsCalculated(c, _d.Payload), c.TypeCode == NativeTypes.Text && c.IsFixed))], allowText: true, allowExtendedCreateIndexTypes: true, route: request.Route) is { } invalid)
        {
            return new SchemaOutcome(invalid, default, _pageCount);
        }
        bool isRecordedMdb3ColUnique = isJet4Mdb
            && request.Route is SchemaRoute.Sql or SchemaRoute.Ado
            && index.Fields.Count == 3
            && index.Unique
            && !index.PrimaryKey
            && !index.DisallowNull
            && !index.IgnoreNull
            && !index.IsGeneratedName
            && (index.Descending is null || index.Descending.All(d => !d))
            && index.Fields.All(fn =>
                TryMatchFieldName(fn, [.. table.Columns.Select(c => c.Name)], out int idxCol, out _)
                && idxCol >= 0
                && table.Columns[idxCol].TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid);
        if (isJet4Mdb && index.Fields.Count == 3 && index.Unique && !isRecordedMdb3ColUnique)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "3-column SQL UNIQUE CREATE INDEX on Jet 4 MDB outside ascending named (Long/Text/DateTime/Currency/Double/Guid) UNIQUE is not recorded (evidence/r-q58, r-q104, r-q128-ddl-targeted)"), default, _pageCount);
        }
        if (index.Fields.Count >= 4
            && (isJet4Mdb
                || workspace.IsExclusiveSession(_cache)
                || request.Route != SchemaRoute.Sql
                || table.RowCount > 0))
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"CREATE INDEX '{index.Name}' of {index.Fields.Count} columns on {(isJet4Mdb ? "Jet 4 MDB" : workspace.IsExclusiveSession(_cache) ? "exclusive session" : table.RowCount > 0 ? "populated table" : request.Route.ToString())} is not recorded (evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb records shared ACCDB SQL empty-table 4–10-column ascending Long CREATE INDEX)"),
                default,
                _pageCount);
        }
        bool isExtendedKeyType = false;
        bool isAccdbOnlyExtendedKeyType = false;
        bool hasNonMemoExtendedKeyType = false;
        bool hasNonDateTimeExtendedKeyType = false;
        bool hasNonDoubleExtendedKeyType = false;
        bool hasNonCurrencyExtendedKeyType = false;
        bool allTargetedUniqueKeyTypes = isCandidateTargetedUnique;
        bool field0IsText = false;
        bool field1IsDateTime = false;
        bool isRecorded2ColMixedTextPartner = request.Route == SchemaRoute.Sql
            && !request.FromAlterTableConstraint
            && !index.Unique
            && !index.PrimaryKey
            && !index.DisallowNull
            && !index.IgnoreNull
            && (index.Descending is null || index.Descending.All(d => !d))
            && index.Fields.Count == 2;
        string[] tableColNames = [.. table.Columns.Select(c => c.Name)];
        for (int fIdx = 0; fIdx < index.Fields.Count; fIdx++)
        {
            string fieldName = index.Fields[fIdx];
            if (TryMatchFieldName(fieldName, tableColNames, out int colIdx, out _) && colIdx >= 0)
            {
                byte tc = table.Columns[colIdx].TypeCode;
                if (tc is not (NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid))
                {
                    allTargetedUniqueKeyTypes = false;
                }
                if (fIdx == 0)
                {
                    field0IsText = tc == NativeTypes.Text;
                    if (!field0IsText)
                    {
                        isRecorded2ColMixedTextPartner = false;
                    }
                }
                else if (fIdx == 1)
                {
                    field1IsDateTime = tc == NativeTypes.DateTime;
                    if (tc is not (NativeTypes.Double or NativeTypes.Currency or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Boolean))
                    {
                        isRecorded2ColMixedTextPartner = false;
                    }
                }
                if (tc is NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Memo
                    or NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt or NativeTypes.ExtendedDateTime
                    or NativeTypes.Currency or NativeTypes.Boolean)
                {
                    isExtendedKeyType = true;
                    if (tc != NativeTypes.Memo)
                    {
                        hasNonMemoExtendedKeyType = true;
                    }
                    if (tc != NativeTypes.DateTime)
                    {
                        hasNonDateTimeExtendedKeyType = true;
                    }
                    if (tc != NativeTypes.Double)
                    {
                        hasNonDoubleExtendedKeyType = true;
                    }
                    if (tc != NativeTypes.Currency)
                    {
                        hasNonCurrencyExtendedKeyType = true;
                    }
                    if (tc is NativeTypes.BigInt or NativeTypes.ExtendedDateTime)
                    {
                        isAccdbOnlyExtendedKeyType = true;
                    }
                }
            }
        }
        bool isRecordedAdoSingleMemoIndex = isRecordedAdoMemoCreateIndex && isExtendedKeyType && !hasNonMemoExtendedKeyType;
        if (isJet4Mdb && request.Route == SchemaRoute.Ado && !isRecordedAdoSingleMemoIndex && !allTargetedUniqueKeyTypes)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX on a Jet 4 MDB via ADO is recorded only for single-column ascending non-unique Memo and 1-3 col ascending UNIQUE (evidence/r-q111, r-q128-ddl-targeted)"), default, _pageCount);
        }
        if (!hasNonCurrencyExtendedKeyType && isExtendedKeyType && !isRecorded2ColMixedTextPartner && !allTargetedUniqueKeyTypes && (isJet4Mdb || request.Route != SchemaRoute.Sql || index.Unique || index.PrimaryKey || index.DisallowNull || index.IgnoreNull))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX on Currency with {(isJet4Mdb ? "Jet 4 MDB" : $"{request.Route}/Unique/Primary/DisallowNull/IgnoreNull")} is not recorded (3b32fa1655.a1 records shared ACCDB SQL non-unique DESC; r-q111 records 2-col ascending (Text, Currency); r-q128-ddl-targeted records shared SQL/ADO ascending UNIQUE)"), default, _pageCount);
        }
        bool isSingleAscDaoAccdb = request.Route == SchemaRoute.Dao
            && !isJet4Mdb
            && index.Fields.Count == 1
            && !(index.Descending is { Count: > 0 } && index.Descending[0])
            && !index.PrimaryKey
            && !index.DisallowNull;
        // evidence/r-q75-lab-ready-gate/createquerydef-params-joins-groupby-accdb (0d71580177.a1):
        // DAO Indexes.Append admits non-unique ASC DateTime (IX_A_Dt, Flags=0x80) and Unique+IgnoreNulls ASC Double (UX_A_Weight, Flags=0x83) on ACCDB.
        // evidence/r-q128-ddl-targeted/drop-cross-route-dao-api-{accdb,mdb} (UQ_DaoCreated_Date on ChildEmpty.PDate):
        // shared DAO Indexes.Append admits ascending 1-col UNIQUE DateTime (Flags=0x81) on empty tables on both ACCDB and Jet 4 MDB.
        bool allowedDaoUniqueDateTime = request.Route == SchemaRoute.Dao
            && !workspace.IsExclusiveSession(_cache)
            && table.RowCount == 0
            && index.Fields.Count == 1
            && !(index.Descending is { Count: > 0 } && index.Descending[0])
            && !index.PrimaryKey
            && index.Unique
            && !index.DisallowNull
            && !index.IgnoreNull
            && !hasNonDateTimeExtendedKeyType;
        bool allowedDaoExtendedAccdb = isSingleAscDaoAccdb
            && ((!hasNonMemoExtendedKeyType && !index.Unique)
                || (!hasNonDateTimeExtendedKeyType && !index.Unique && !index.IgnoreNull)
                || (!hasNonDoubleExtendedKeyType && index.Unique && index.IgnoreNull));
        // evidence/r-q93-ready-gate/memo-index-and-order-by-memo-accdb-mdb (75e53236cb.a1 calls 113..120, mdb-after-ddl p19):
        // DAO Indexes.Append admits non-unique ASC single-column Memo index on Jet 4 MDB only when aliasing an existing physical index on TM(M).
        bool allowedDaoMemoMdb = request.Route == SchemaRoute.Dao
            && isJet4Mdb
            && !hasNonMemoExtendedKeyType
            && index.Fields.Count == 1
            && !(index.Descending is { Count: > 0 } && index.Descending[0])
            && !index.PrimaryKey
            && !index.Unique
            && !index.DisallowNull
            && !index.IgnoreNull
            && TryFindMatchingPhysicalIndex(table, index, out _);
        if (isExtendedKeyType && request.Route != SchemaRoute.Sql && !allowedDaoExtendedAccdb && !allowedDaoUniqueDateTime && !allowedDaoMemoMdb && !isRecordedAdoSingleMemoIndex && !allTargetedUniqueKeyTypes)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX via {request.Route} on extended key type is not recorded (evidence/r-q44, r-q47, r-q49, r-q51, r-q111, r-q128-ddl-targeted)"), default, _pageCount);
        }
        if (!hasNonMemoExtendedKeyType && isExtendedKeyType && (isJet4Mdb || workspace.IsExclusiveSession(_cache))
            && (request.FromAlterTableConstraint || index.Fields.Count != 1 || (index.Descending is not null && index.Descending.Any(d => d))))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX / ALTER TABLE constraint '{index.Name}' on Memo with {(request.FromAlterTableConstraint ? "ALTER TABLE ADD CONSTRAINT" : index.Fields.Count != 1 ? $"{index.Fields.Count} columns" : "DESC")} on {(isJet4Mdb ? "Jet 4 MDB" : "exclusive session")} is not recorded (evidence/r-sort-3b/memo-index-ddl records shared ACCDB SQL only)"), default, _pageCount);
        }
        if (isAccdbOnlyExtendedKeyType && isJet4Mdb)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX on BigInt or DateTime2 on Jet 4 MDB is not valid (ACCDB-only types)"), default, _pageCount);
        }
        if (table.LongValueMaps.Count > 0 && request.Route == SchemaRoute.Ado && !isRecordedAdoSingleMemoIndex)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX via ADO on a table with LVAL column(s) is not recorded (only DAO/SQL is recorded: evidence/r-q21-ddl-types/ix-on-table-with-memo, evidence/r-q43-schema-lval-index/ix-lval-*; ADO single-column ascending non-unique Memo is recorded in evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb)"), default, _pageCount);
        }
        if (index.Fields.Count == 2
            && !hasNonDateTimeExtendedKeyType
            && isExtendedKeyType
            && !isRecorded2ColMixedTextPartner
            && !allTargetedUniqueKeyTypes
            && table.RowCount > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CREATE INDEX '{index.Name}' on populated 2-column DateTime table '{entry.Name}' is not recorded (r-cplx-rebuild/create-rb-rich2-* and evidence/r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb create 2-column DateTime indexes on empty tables only; r-q111 records populated (Text, DateTime); r-q128-ddl-targeted records ascending UNIQUE)"), default, _pageCount);
        }
        if (isJet4Mdb && table.RowCount > 0 && request.Route != SchemaRoute.Dao && !isExtendedKeyType
            && index.Descending is not null && index.Descending.Any(d => d)
            && (request.Route != SchemaRoute.Sql || index.Unique || index.PrimaryKey || index.DisallowNull || index.IgnoreNull))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CREATE INDEX with Long/Text DESC on a populated Jet 4 MDB table (ADO or SQL UNIQUE/PRIMARY/DISALLOW NULL/IGNORE NULL) is not recorded (evidence/r-q52-ddl-make-domain/dao-idx-populated-mdb; evidence/r-q56-dao-ddl-props/ddl-create-idx-desc-rows-mdb)"), default, _pageCount);
        }
        // evidence/r-q52-ddl-make-domain/dao-idx-delete-accdb, dao-idx-delete-mdb (IX_Alias sharing IX_K);
        // evidence/r-q56-dao-ddl-props/dao-idx-append-exclusive-accdb;
        // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb} (cix-cp-3ltd: UIX_CP_T123 sharing UQ_CP_T123):
        // when DAO Indexes.Append or SQL/ADO CREATE UNIQUE INDEX adds a non-PK index with identical columns, sort
        // directions, and physical flags to an existing physical index, ACE aliases that physical index (adds only a
        // LogicalIndex entry, 0 pages allocated). Attached DAO Indexes.Append commits with ACE's lazy burst window.
        DeferredCatalogCommitKind? allowedNoOpTableDef = AllowedNoOpTableDef(workspace, !fromDraftTableCreate && request.Route == SchemaRoute.Dao);
        if ((request.Route == SchemaRoute.Dao || (allTargetedUniqueKeyTypes && !request.FromAlterTableConstraint)) && !index.PrimaryKey
            && TryFindMatchingPhysicalIndex(table, index, out int aliasedPhysicalNumber))
        {
            bool aliasBurstCommit = request.Route == SchemaRoute.Dao && !fromDraftTableCreate;
            AcceptOutcome aliasAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileCreateAliasedIndex(p, entry, table, index, (uint)aliasedPhysicalNumber, dateUpdateBits),
                allowPendingDeferredKind: allowedNoOpTableDef,
                commitMode: aliasBurstCommit ? CommitMode.LazyBurst : CommitMode.Immediate);
            if (Published(aliasAccepted) && allowedNoOpTableDef is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            return new SchemaOutcome(null, aliasAccepted, _pageCount, PublishedAny: Published(aliasAccepted));
        }
        if (!BuildIndexLeaf(table, index, out byte[] leafBytes, out List<byte[]>? sortedEntries, out uint entryCount, out uint uniqueEntryCount, out bool duplicateUnique, out bool duplicateMemoUnique, out bool nullInDisallowOrPrimary, out string? buildFailure))
        {
            if (duplicateMemoUnique)
            {
                // evidence/r-q44-ddl-alter-types/ixtype-memo-rows-accdb-dao (a1 & a2) and ixtype-memo-rows-mdb-dao:
                // CREATE UNIQUE INDEX on a Memo column with colliding 255-char prefixes fails 3022 after two page-0
                // counter commits (0xE02 +2), leaving every other page untouched.
                if (acceptsError is not null && !acceptsError(3022))
                {
                    return new SchemaOutcome(new SchemaRefusal(3022, null), default, _pageCount, PublishedAny: false);
                }
                for (int step = 0; step < 2; step++)
                {
                    (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
                    if (counterOpen != MutationOpen.None)
                    {
                        return new SchemaOutcome(
                            null,
                            new AcceptOutcome(
                                false,
                                null,
                                counterOpen,
                                $"CREATE UNIQUE INDEX Memo duplicate 3022 rollback: page-0 counter commit {step + 1} of 2 failed: {counterDetail ?? counterOpen.ToString()}"),
                            _pageCount,
                            PublishedAny: step > 0);
                    }
                }
                return new SchemaOutcome(new SchemaRefusal(3022, null), default, _pageCount, PublishedAny: true);
            }
            if ((duplicateUnique || nullInDisallowOrPrimary)
                && (request.Route is SchemaRoute.Sql or SchemaRoute.Dao || (request.Route == SchemaRoute.Ado && allTargetedUniqueKeyTypes))
                && !workspace.IsExclusiveSession(_cache))
            {
                int errNum = nullInDisallowOrPrimary ? 3058 : 3022;
                IReadOnlyList<uint> priorRolledBack = workspace.PendingRolledBackPages(_cache);
                IReadOnlyList<uint> failReserved = workspace.SessionReservedPages(_cache);
                bool reserveExtent = !workspace.HasGlobalMapAllocationOrReservation(_cache) && failReserved.Count == 0;
                if (request.Route == SchemaRoute.Dao)
                {
                    if (reserveExtent)
                    {
                        // evidence/r-q52-ddl-make-domain/dao-idx-errors-accdb, dao-idx-errors-mdb (UX_U_Dup 3022):
                        // first global-map activity in the session reserves a 32-page page-1 extent (+1 on 0xE02)
                        // and consumes 1 rolled-back page (released at Close, +1 on 0xE02 -> +2 total).
                        if (acceptsError is not null && !acceptsError(errNum))
                        {
                            return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                        }
                        List<uint> newlyRolledBack = [];
                        AcceptOutcome rollbackStep = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, priorRolledBack, failReserved, reserveExtent: true, pagesToRollBack: 1, newlyRolledBack));
                        if (!Published(rollbackStep))
                        {
                            return new SchemaOutcome(null, rollbackStep, _pageCount);
                        }
                        workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), rollbackStep, _pageCount, PublishedAny: true);
                    }
                    if (failReserved.Count > 0)
                    {
                        // evidence/r-q54-excl-ddl-ix-cmd/ix-unique-dup-3022-bytes-accdb, ix-unique-dup-3022-bytes-mdb
                        // (after-dao-3022 -> after-disallow-null-fail), and dao-idx-errors-* (IX_U_Req 3058 after UX_U_Dup):
                        // when a 32-page session extent is already reserved, DAO Indexes.Append 3022/3058 writes 0 bytes
                        // immediately (+0 on 0xE02) and queues 1 more reserved page in PendingRolledBackPages to be
                        // flushed on the next SQL failure or Close.
                        if (acceptsError is not null && !acceptsError(errNum))
                        {
                            return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                        }
                        uint? nextReserved = null;
                        foreach (uint pg in failReserved)
                        {
                            if (!priorRolledBack.Contains(pg))
                            {
                                nextReserved = pg;
                                break;
                            }
                        }
                        if (nextReserved is not uint consumed)
                        {
                            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"DAO Indexes.Append {errNum} rollback exhausted the 32-page session extent reservation (not recorded)"), _pageCount);
                        }
                        workspace.SetPendingRolledBackPages(_cache, [.. priorRolledBack, consumed]);
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                    }
                }
                // evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb (d9d4fff664.a1
                // p3-after-dt -> p4-after-uq-3022) & evidence/r-def-expr-sql/ddl-alter-column-forms (35853bfb43.a1 call 312):
                // shared ACCDB SQL unnamed ALTER TABLE ... ADD UNIQUE (B) on duplicate ascending DateTime values fails
                // 3022 via CompileRelationMismatch3368Rollback (reserving a 32-page extent when no extent or pending
                // rollback is active, or consuming 1 rolled-back page from an active extent).
                bool allowDateTimeUnique3022 = duplicateUnique
                    && !nullInDisallowOrPrimary
                    && request.Route == SchemaRoute.Sql
                    && !isJet4Mdb
                    && index.IsGeneratedName
                    && index.Unique
                    && !index.PrimaryKey
                    && !index.IgnoreNull
                    && index.Fields.Count == 1
                    && (index.Descending is null || !index.Descending[0])
                    && isExtendedKeyType
                    && !hasNonDateTimeExtendedKeyType;
                if (reserveExtent || priorRolledBack.Count > 0 || allowDateTimeUnique3022)
                {
                    // r-q57-ready-gate/idx-disallow-null-3058-accdb (df99dec5f1): fresh ACCDB DISALLOW NULL runs
                    // CompileRelationMismatch3368Rollback (32-page extent reservation + 1 rolled-back page + 0xE02 +1).
                    // Fresh PRIMARY (ACCDB/MDB) and fresh Jet 4 MDB DISALLOW NULL remain refused.
                    if (nullInDisallowOrPrimary && (index.PrimaryKey || (isJet4Mdb && reserveExtent)))
                    {
                        string detail = index.PrimaryKey
                            ? $"{index.Name}: existing Null row in PRIMARY index in this session state is not recorded (r-q50-jk44-ddl-vis/ddl-index-disallow-primary-rows-accdb and ddl-index-disallow-primary-rows-mdb record 0-byte 3058 after prior global-map activity)"
                            : $"{index.Name}: fresh-session Jet 4 MDB DISALLOW NULL 3058 rollback is not recorded (r-q57-ready-gate/idx-disallow-null-3058-accdb records ACCDB; r-q54-excl-ddl-ix-cmd/ix-unique-dup-3022-bytes-mdb records post-reservation MDB DISALLOW NULL 3058)";
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, detail), _pageCount);
                    }
                    if (acceptsError is not null && !acceptsError(errNum))
                    {
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                    }
                    if (!reserveExtent
                        && failReserved.Count == 0
                        && priorRolledBack.Count > 0
                        && nullInDisallowOrPrimary
                        && !index.Unique
                        && !isJet4Mdb
                        && !workspace.IsExclusiveSession(_cache)
                        && workspace.Depth == 0
                        && request.Route == SchemaRoute.Sql
                        && !index.PrimaryKey
                        && priorRolledBack.All(pg => pg < _pageCount))
                    {
                        // R-CURSOR-1 / R-FMT-2 (evidence/r-q78-dao-inproc-ready-gate/index-null-sorts-after-dup-uxd-pages
                        // a1f032bc49.a1; evidence/r-q2-cursor-dao/index-null-sorts-after-duplicate call 44):
                        // When all pages of the interior block have been consumed (e.g. UxA -> UxB -> UxC -> UxD),
                        // UxD frees the final rolled-back page (+1 on 0xE02, restoring the block) and then re-reserves
                        // the same interior block (+1 on 0xE02, consuming 1 rolled-back page) and marks an extra Close
                        // commit (+2 total on Close when returning all block pages).
                        AcceptOutcome freeStep = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, priorRolledBack, [], reserveExtent: false, pagesToRollBack: 0, []));
                        if (!Published(freeStep))
                        {
                            return new SchemaOutcome(null, freeStep, _pageCount);
                        }
                        workspace.RemoveReleasedAtClose(_cache, priorRolledBack);
                        workspace.SetPendingRolledBackPages(_cache, []);
                        workspace.ClearExhaustedExtentReservation(_cache);

                        List<uint> reReservedRolledBack = [];
                        AcceptOutcome reReserveStep = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, [], [], reserveExtent: true, pagesToRollBack: 1, reReservedRolledBack));
                        if (!Published(reReserveStep))
                        {
                            return new SchemaOutcome(null, reReserveStep, _pageCount, PublishedAny: true);
                        }
                        workspace.SetPendingRolledBackPages(_cache, reReservedRolledBack);
                        workspace.MarkCloseCommitRequired(_cache);
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), reReserveStep, _pageCount, PublishedAny: true);
                    }
                    // evidence/r-q54-excl-ddl-ix-cmd/ix-unique-dup-3022-bytes-accdb, r-q54-excl-ddl-ix-cmd/ix-unique-dup-3022-bytes-mdb,
                    // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb} (err-cd-2dc, err-cd-3ltd, err-cd-cix-cur):
                    // SQL/ADO CREATE UNIQUE INDEX (3022) and post-reservation WITH DISALLOW NULL (3058)
                    // reserve a 32-page page-1 extent on first activity, consume 1 rolled-back page (flushed on the next
                    // failing statement or Close), and step 0xE02 +1. When the active extent is exhausted on a repeated
                    // 3022 (priorRolledBack.Count > 0 && no remaining reserved page outside priorRolledBack), drain & free
                    // priorRolledBack (+1) then re-reserve (+1).
                    bool hasRemainingReserved3022 = failReserved.Any(pg => !priorRolledBack.Contains(pg));
                    if (!reserveExtent
                        && !hasRemainingReserved3022
                        && priorRolledBack.Count > 0
                        && duplicateUnique
                        && !nullInDisallowOrPrimary
                        && allTargetedUniqueKeyTypes)
                    {
                        AcceptOutcome freeStep3022 = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, priorRolledBack, failReserved, reserveExtent: false, pagesToRollBack: 0, []));
                        if (!Published(freeStep3022))
                        {
                            return new SchemaOutcome(null, freeStep3022, _pageCount);
                        }
                        workspace.RemoveReleasedAtClose(_cache, priorRolledBack);
                        workspace.SetPendingRolledBackPages(_cache, []);
                        workspace.ClearExhaustedExtentReservation(_cache);

                        List<uint> reReserved3022 = [];
                        AcceptOutcome reReserveStep3022 = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, [], [], reserveExtent: true, pagesToRollBack: 1, reReserved3022));
                        if (!Published(reReserveStep3022))
                        {
                            return new SchemaOutcome(null, reReserveStep3022, _pageCount, PublishedAny: true);
                        }
                        workspace.SetPendingRolledBackPages(_cache, reReserved3022);
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), reReserveStep3022, _pageCount, PublishedAny: true);
                    }
                    bool effectiveReserveExtent = reserveExtent || (allowDateTimeUnique3022 && failReserved.Count == 0 && priorRolledBack.Count == 0);
                    List<uint> newlyRolledBack = [];
                    AcceptOutcome rollbackStep = workspace.AcceptSchemaChange(
                        _cache,
                        ObjectSemantics,
                        p => CompileRelationMismatch3368Rollback(p, priorRolledBack, failReserved, effectiveReserveExtent, pagesToRollBack: 1, newlyRolledBack));
                    if (!Published(rollbackStep))
                    {
                        return new SchemaOutcome(null, rollbackStep, _pageCount);
                    }
                    if (priorRolledBack.Count > 0)
                    {
                        workspace.RemoveReleasedAtClose(_cache, priorRolledBack);
                    }
                    workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), rollbackStep, _pageCount, PublishedAny: true);
                }
                // evidence/r-q50-jk44-ddl-vis/ddl-index-ignore-null-rows-accdb, ddl-index-ignore-null-rows-mdb,
                // ddl-index-disallow-primary-rows-accdb, ddl-index-disallow-primary-rows-mdb:
                // when the session already has an active reservation with 0 pending rolled-back pages, 0-byte 3058 is
                // recorded for single-column ascending Long PRIMARY / DISALLOW NULL;
                // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 152, 313) &
                // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb} (err-cd-date -> err-cd-2dc -> err-cd-3ltd -> err-cd-cix-cur):
                // first post-reservation 3022 writes 0 bytes immediately on disk and (when a reserved page is available
                // for targeted UNIQUE) records 1 silent rolled-back page in PendingRolledBackPages so subsequent 3022s
                // flush it on page 1 (+1 on 0xE02) and Close returns the full block cleanly.
                byte? singleAscKeyType = index.Fields.Count == 1 && (index.Descending is null || !index.Descending[0])
                    ? table.Columns.FirstOrDefault(c => FieldNameLookupClashOf(c.Name, index.Fields[0], _sortOrder, out _) == FieldNameClash.Duplicate)?.TypeCode
                    : null;
                bool admittedPostRes3058 = nullInDisallowOrPrimary && singleAscKeyType == NativeTypes.Long;
                bool admittedPostRes3022 = duplicateUnique
                    && !nullInDisallowOrPrimary
                    && table.LogicalIndexes.Count > 0
                    && (allTargetedUniqueKeyTypes
                        || (request.Route == SchemaRoute.Sql
                            && index.Unique
                            && !index.PrimaryKey
                            && !index.IgnoreNull
                            && singleAscKeyType == NativeTypes.Text));
                if (admittedPostRes3058 || admittedPostRes3022)
                {
                    if (acceptsError is not null && !acceptsError(errNum))
                    {
                        return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                    }
                    if (admittedPostRes3022 && allTargetedUniqueKeyTypes && failReserved.Count > 0 && priorRolledBack.Count == 0)
                    {
                        workspace.SetPendingRolledBackPages(_cache, [failReserved[0]]);
                    }
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                }
            }
            else if ((duplicateUnique || nullInDisallowOrPrimary)
                && request.Route is SchemaRoute.Sql or SchemaRoute.Dao
                && workspace.IsExclusiveSession(_cache)
                && !isJet4Mdb
                && !(index.IsGeneratedName && !index.PrimaryKey && index.Unique))
            {
                // evidence/r-q61-ready-gate/excl-guid-autoincr-3001-and-ddl-null-indexes-accdb (d4ec3b6579.a1):
                // In an exclusive ACCDB session, 3022 / 3058 after prior global-map activity (UX1) leaves 0 bytes
                // changed (UX_Dup, IX_X2); without prior global-map activity, 3058 writes two page-0 counter commits (+2).
                int errNum = nullInDisallowOrPrimary ? 3058 : 3022;
                if (acceptsError is not null && !acceptsError(errNum))
                {
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                }
                if (workspace.HasGlobalMapAllocationOrReservation(_cache))
                {
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: false);
                }
                if (nullInDisallowOrPrimary)
                {
                    for (int step = 0; step < 2; step++)
                    {
                        (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
                        if (counterOpen != MutationOpen.None)
                        {
                            return new SchemaOutcome(
                                null,
                                new AcceptOutcome(
                                    false,
                                    null,
                                    counterOpen,
                                    $"exclusive CREATE INDEX 3058 rollback: page-0 counter commit {step + 1} of 2 failed: {counterDetail ?? counterOpen.ToString()}"),
                                _pageCount,
                                PublishedAny: step > 0);
                        }
                    }
                    return new SchemaOutcome(new SchemaRefusal(errNum, null), default, _pageCount, PublishedAny: true);
                }
                return new SchemaOutcome(
                    null,
                    new AcceptOutcome(
                        false,
                        null,
                        MutationOpen.Publication,
                        $"{index.Name}: exclusive CREATE UNIQUE INDEX 3022 without prior global-map activity is not recorded (d4ec3b6579.a1 records UX_Dup after UX1)"),
                    _pageCount);
            }
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, buildFailure), _pageCount);
        }
        if (request.FromAlterTableConstraint && !hasNonMemoExtendedKeyType && isExtendedKeyType)
        {
            // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 call 70 UQ_MK): only the 3022 duplicate-prefix refusal
            // path is recorded for ALTER TABLE ADD CONSTRAINT UNIQUE (Memo); succeeding empty/non-colliding creation
            // is not recorded and stays honestly refused.
            return new SchemaOutcome(
                new SchemaRefusal(null, $"succeeding ALTER TABLE ADD CONSTRAINT UNIQUE '{index.Name}' on Memo column without colliding 255-char prefixes is not recorded (evidence/r-sort-3b/memo-index-ddl call 70 records 3022 collision only)"),
                default,
                _pageCount);
        }
        if (index.IsGeneratedName && !index.PrimaryKey && index.Unique && !allTargetedUniqueKeyTypes)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"NotModelled.DdlUnnamedConstraint: succeeding unnamed ALTER TABLE ADD UNIQUE '{index.Name}' on '{entry.Name}' is not recorded outside 1-col SQL/ADO ascending Long/Text/DateTime/Currency/Double/Guid (evidence/r-q128-ddl-targeted/unique-create-and-alter-*)"),
                default,
                _pageCount);
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        IReadOnlyList<uint> rawPendingRolledBack = (!fromDraftTableCreate
            && request.Route == SchemaRoute.Dao
            && workspace.Depth == 0
            && !workspace.IsExclusiveSession(_cache))
            ? workspace.PendingRolledBackPages(_cache)
            : [];
        IReadOnlyList<uint> absorbRolledBack = rawPendingRolledBack.Count > 0
            && sessionReserved.Count > rawPendingRolledBack.Count
            && rawPendingRolledBack.SequenceEqual(sessionReserved.Take(rawPendingRolledBack.Count))
            ? rawPendingRolledBack
            : [];
        // evidence/r-q50-jk44-ddl-vis/ddl-index-opts-empty-mdb, r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb,
        // r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-mdb, r-q52-ddl-make-domain/dao-idx-empty-accdb,
        // r-q52-ddl-make-domain/dao-idx-populated-accdb, r-q56-dao-ddl-props/ddl-create-idx-desc-rows-mdb,
        // r-q57-ready-gate/idx-bulk-null-unique-counts-accdb:
        // CREATE [UNIQUE / WITH IGNORE NULL / DISALLOW NULL / PRIMARY / DESC / non-unique ACCDB] INDEX and DAO Indexes.Append
        // reserve the 32-page session extent on page 1 on first global-map activity (non-unique SQL MDB DESC proven in r-q56;
        // non-unique SQL ACCDB ASC proven in r-q57 IX_N).
        bool hasLogicalIndexGap = table.LogicalIndexes.Any(li => li.Number >= table.LogicalIndexes.Count);
        // evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 p7->p8):
        // after DROP CONSTRAINT PK_At empties the table's indexes and frees its leaf page (page 48) inside the file extent,
        // ALTER TABLE At ADD CONSTRAINT UQ_A UNIQUE (A) reuses that interior free page and reserves within the block.
        bool allowFreeInsideExtentForSingleLeafPk =
            !isJet4Mdb
            && !workspace.IsExclusiveSession(_cache)
            && workspace.Depth == 0
            && request.Route == SchemaRoute.Sql
            && (index.PrimaryKey || (allowSqlUniqueLogicalGap && (hasLogicalIndexGap || table.LogicalIndexes.Count == 0)));
        // evidence/r-q87-ready-gate/ddl-text0-and-2col-desc-index-accdb-mdb (087e46efe3.a1 mdb-p2->mdb-p3, accdb-p2->accdb-p3):
        // 2-column (Text ASC, DateTime DESC) non-unique SQL CREATE INDEX reserves the 32-page session extent on page 1
        // on first global-map activity (+1 on CREATE INDEX, +1 on Close = +2 on 0xE02) in both ACCDB and Jet 4 MDB.
        bool isRecordedTextAscDateTimeDescExtent = request.Route == SchemaRoute.Sql
            && !index.Unique
            && !index.PrimaryKey
            && !index.DisallowNull
            && !index.IgnoreNull
            && index.Fields.Count == 2
            && field0IsText
            && field1IsDateTime
            && isExtendedKeyType
            && !hasNonDateTimeExtendedKeyType
            && index.Descending is [false, true];
        // evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb (r-q112-len-series-sharp-s-v2.a1.json
        // hf1 & hl1) and evidence/r-q-fmt-sort/len-series-sharp-s-accdb: exclusive ACCDB first-table empty SQL
        // CREATE [UNIQUE] INDEX starts the session's 32-page aligned page-1 reservation (same block end 72 as the
        // initial CREATE TABLE on page 42, releasing unused tail at Close) without leaving a warm reservation on
        // plain exclusive CREATE TABLE ... PRIMARY KEY sessions that subsequently enter BeginTrans.
        bool exclusiveFirstTableEmptySqlIndex = workspace.IsExclusiveSession(_cache)
            && !isJet4Mdb
            && request.Route == SchemaRoute.Sql
            && table.RowCount == 0
            && !index.PrimaryKey
            && sessionReserved.Count == 0
            && !workspace.ReleasesAtClose(_cache)
            && !workspace.HasReusableExtentSession(_cache)
            && _catalog.LocalTables(_d).Count(e => (e.Flags & unchecked((int)0x80000002)) == 0 && !e.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)) == 1;
        bool useSessionExtentReservation =
            workspace.Depth == 0
            && (((!workspace.IsExclusiveSession(_cache)
                    && (request.Route == SchemaRoute.Dao
                        || index.IgnoreNull
                        || index.DisallowNull
                        || index.PrimaryKey
                        || isRecordedTextAscDateTimeDescExtent
                        || allTargetedUniqueKeyTypes
                        || ((!isExtendedKeyType || (!isJet4Mdb && request.Route == SchemaRoute.Sql && !index.Unique && (!hasNonDoubleExtendedKeyType || !hasNonCurrencyExtendedKeyType)))
                            && (index.Unique
                                || (request.Route == SchemaRoute.Sql
                                    && (!isJet4Mdb || (index.Descending is not null && index.Descending.Any(d => d)))))))
                    && !workspace.HasGlobalMapAllocationOrReservation(_cache)
                    && sessionReserved.Count == 0))
                || exclusiveFirstTableEmptySqlIndex);
        // evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb (7eededa746.a1 p1 -> p2: X32 IX_X29..IX_X32):
        // 1-page -> 2-page TableDef overflow (IX_X29: page 46 -> 77) and 2-page -> 2-page continuation reallocation
        // (IX_X30..IX_X32: 77 -> 79 -> 81 -> 83, freeing prior continuation pages in page-1 global map at Close)
        // are recorded for shared ACCDB SQL empty-table non-unique single-column ascending Long CREATE INDEX on an
        // ordinary user table without LVAL maps or dropped-column gaps (TableType 0x4E, Segments 1..2).
        bool allowMultiPageTdef = !isJet4Mdb
            && request.Route == SchemaRoute.Sql
            && workspace.Depth == 0
            && !workspace.IsExclusiveSession(_cache)
            && table.TableType == 0x4E
            && table.RowCount == 0
            && table.LongValueMaps.Count == 0
            && table.MaxColumns == table.Columns.Count
            && index.Fields.Count == 1
            && !index.Unique
            && !index.PrimaryKey
            && !index.DisallowNull
            && !index.IgnoreNull
            && (index.Descending is null || !index.Descending[0])
            && !isExtendedKeyType
            && TryMatchFieldName(index.Fields[0], tableColNames, out int multiPageColIdx, out _)
            && multiPageColIdx >= 0
            && table.Columns[multiPageColIdx].TypeCode == NativeTypes.Long;
        if (workspace.Depth > 0 && (sortedEntries is not null || entryCount != table.RowCount || uniqueEntryCount != entryCount))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: multi-leaf, null-key, or duplicate-key CREATE INDEX inside BeginTrans is not recorded (evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb)"), default, _pageCount);
        }
        bool daoBurstCommit = !fromDraftTableCreate && request.Route == SchemaRoute.Dao;
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateIndex(p, entry, table, index, leafBytes, sortedEntries, entryCount, uniqueEntryCount, dateUpdateBits, sessionReserved, useSessionExtentReservation, out extent, absorbRolledBack, reusableExtentSession: workspace.Depth == 0 && !workspace.IsExclusiveSession(_cache) && workspace.HasReusableExtentSession(_cache), allowFreeInsideExtentForSingleLeafPk: allowFreeInsideExtentForSingleLeafPk, allowMultiPageTdef: allowMultiPageTdef),
            allowPendingDeferredKind: allowedNoOpTableDef,
            baseExtentPages: _pageCount,
            commitMode: daoBurstCommit ? CommitMode.LazyBurst : CommitMode.Immediate);
        if (Published(accepted) && allowedNoOpTableDef is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        if (Published(accepted) && absorbRolledBack.Count > 0)
        {
            workspace.RemoveReleasedAtClose(_cache, absorbRolledBack);
            workspace.SetPendingRolledBackPages(_cache, []);
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: workspace.Depth == 0 && Published(accepted));
    }

    /// <summary>
    /// ADO <c>ALTER TABLE ... ADD CONSTRAINT ... CHECK (...)</c> on an empty or populated ACCDB or Jet 4 MDB table
    /// (evidence/r-q34-ddl-sweep/alt-check-empty-accdb-ado, alt-check-empty-mdb-ado, alt-check-rows-accdb-ado,
    /// alt-check-rows-mdb-ado, alt-check-two-accdb-ado; r-q30-sql-check; r-q31-sql-check-2;
    /// evidence/r-q43-schema-lval-index/chk-lvprop-*): in a single commit, update
    /// the table's <c>MSysObjects</c> row (<c>DateUpdate</c> and <c>LvProp</c> holding the object-level
    /// <c>CheckConstraints</c> property merged with any existing <c>ColumnValues</c> / <c>ObjectValues</c> sections,
    /// type <c>0x0C</c>, double-NUL-terminated UTF-16LE pairs through the one shared
    /// <see cref="ApplyObjectProperties"/> writer), then insert a <c>Type = 9</c> <c>MSysObjects</c> row
    /// (<c>Id = 0x80000000</c> then <c>max(negative Id) + 1</c>, <c>ParentId = 0x0F000003</c>,
    /// <c>Flags = 0x10000000</c>, <c>Owner = NULL</c>, inline compressed UTF-16LE <c>Database</c> and <c>Connect</c>,
    /// uncompressed NUL-terminated <c>ForeignName</c>), leaving the table's TableDef and <c>MSysACEs</c> untouched.
    /// </summary>
    public SchemaOutcome AddCheckConstraint(TransactionCoordinator workspace, AddCheckConstraintRequest request, ulong dateCreateBits, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ADD CONSTRAINT CHECK inside BeginTrans is not recorded (evidence/r-q34-ddl-sweep/alt-check-*)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AddCheckConstraint while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route != SchemaRoute.Ado)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on {request.Route} route is not written (DAO fails 3289 without writing: evidence/r-q34-ddl-sweep/alt-check-empty-accdb-dao)"), default, _pageCount);
        }
        if (!IsValidName(request.ConstraintName))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint name {request.ConstraintName} is invalid"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on {request.Table}, which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFailure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFailure), default, _pageCount);
        }
        if (!CheckConstraintExpression.TryParse(request.Expression, out CheckConstraintExpression? parsedExpr, out string? exprFailure))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}': {exprFailure}"), default, _pageCount);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(request.ColumnName, colNames, out int colIdx, out string? colUndecided) || colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided ?? $"CHECK constraint '{request.ConstraintName}' names column '{request.ColumnName}', which table '{entry.Name}' does not have"), default, _pageCount);
        }
        if (!TryMatchFieldName(parsedExpr!.ColumnName, colNames, out int exprColIdx, out string? exprColUndecided) || exprColIdx != colIdx)
        {
            return new SchemaOutcome(new SchemaRefusal(null, exprColUndecided ?? $"CHECK constraint '{request.ConstraintName}' expression column '{parsedExpr.ColumnName}' does not match '{request.ColumnName}'"), default, _pageCount);
        }
        ColumnDescriptor checkedCol = table.Columns[colIdx];
        if ((parsedExpr.LiteralKind == CheckLiteralKind.Long && checkedCol.TypeCode != NativeTypes.Long)
            || (parsedExpr.LiteralKind == CheckLiteralKind.Text && checkedCol.TypeCode != NativeTypes.Text))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' on {checkedCol.Name} (type 0x{checkedCol.TypeCode:X2}) does not match {parsedExpr.LiteralKind} literal"), default, _pageCount);
        }

        string dbText = $"\u0001{(char)entry.Name.Length}{entry.Name}\u0001{(char)checkedCol.Name.Length}{checkedCol.Name}";
        if (!TryEncodeCompressedLatin1Text(dbText, out byte[]? databasePayload, out string? dbEncodeFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' Database field: {dbEncodeFail}"), default, _pageCount);
        }
        if (databasePayload!.Length > LongValuePlan.InlinePayloadMax)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' Database field ({databasePayload.Length} bytes) exceeds inline LVAL limit ({LongValuePlan.InlinePayloadMax}): external MSysObjects.Database is not recorded"), default, _pageCount);
        }
        if (!TryEncodeCompressedLatin1Text(parsedExpr.Expression, out byte[]? connectPayload, out string? connectEncodeFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' Connect field: {connectEncodeFail}"), default, _pageCount);
        }
        if (connectPayload!.Length > LongValuePlan.InlinePayloadMax)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CHECK constraint '{request.ConstraintName}' Connect field ({connectPayload.Length} bytes) exceeds inline LVAL limit ({LongValuePlan.InlinePayloadMax}): external MSysObjects.Connect is not recorded"), default, _pageCount);
        }

        PrivateOverlay? checkOverlay = EffectiveOverlay(workspace);
        ulong checkExtent = EffectiveExtent(checkOverlay);
        bool exclusiveSession = workspace.IsExclusiveSession(_cache);
        if (PrepareCheckConstraintState(
            entry,
            request.ConstraintName,
            parsedExpr,
            isJet4Mdb,
            exclusiveSession,
            checkOverlay,
            checkExtent,
            out int nextId,
            out IReadOnlyList<string> explicitNames,
            out PropertyMap[] newPropMaps,
            out bool updatesExistingLvProp,
            out bool hadExistingCheckConstraints,
            out bool reusedSharedLvProp) is { } checkRefusal)
        {
            return new SchemaOutcome(checkRefusal, default, _pageCount);
        }

        long publicationsBefore = _cache.Counters.Publications;
        if (reusedSharedLvProp
            && (workspace.SessionReservedPages(_cache).Count > 0
                || workspace.HasPendingRollbackGuard(_cache)
                || (publicationsBefore > 0 && !workspace.NeedsCloseCommit(_cache))))
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' sharing an existing MSysObjects.LvProp LVAL page in a session with reserved/rollback Close state or prior non-folded publication is not recorded (evidence/r-oledb-odbc/create-accdb, evidence/r-oledb-odbc/create-mdb, evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb)"),
                default,
                _pageCount);
        }
        if (updatesExistingLvProp && !workspace.NeedsCloseCommit(_cache) && publicationsBefore > 0)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' adding a subsequent CHECK in a session that already published a non-allocating write (without a pending Close commit) is not recorded (r-q34-ddl-sweep/alt-check-two-accdb-ado records a fresh session only)"),
                default,
                _pageCount);
        }

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAddCheckConstraint(
                p,
                entry,
                request.ConstraintName,
                nextId,
                databasePayload,
                connectPayload,
                explicitNames,
                newPropMaps,
                dateCreateBits,
                dateUpdateBits,
                sessionReserved,
                out extent,
                allowSharedLvalPage: reusedSharedLvProp));
        if ((reusedSharedLvProp || updatesExistingLvProp)
            && workspace.Publisher is not null
            && Published(accepted)
            && !workspace.NeedsCloseCommit(_cache)
            && publicationsBefore == 0)
        {
            // evidence/r-oledb-odbc/create-accdb (da5b2f3076.a1), create-mdb (9313b42430.a1), create-v2-*,
            // evidence/r-q34-ddl-sweep/alt-check-two-accdb-ado, evidence/r-q43-schema-lval-index/chk-lvprop-*,
            // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 46-47 ACCDB,
            // 207-208 MDB: C2 ADD CHECK + CDao2 ADD CHECK + Close -> 0x06 -> 0x09 = +3):
            // a fresh shared ADO session that updates or appends onto an existing MSysObjects.LvProp LVAL page
            // (0 pages allocated) advances page 0 +3586 by +1 at Execute and marks a folded Close commit (+1 at Close
            // when no allocating write runs later, yielding +2 for a 1-statement session and +3 for 2 statements + Close).
            workspace.MarkFoldedCloseCommitRequired(_cache);
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    /// <summary>
    /// <c>ALTER TABLE ... ADD CONSTRAINT ... FOREIGN KEY (...) REFERENCES ... (...)</c> (SQL route;
    /// evidence/r-q34-ddl-sweep/alt-fk-*) or DAO <c>Relations.Append</c> (DAO route;
    /// evidence/r-q46-dao-ddl-multi/rel-*, evidence/r-q47-bigint-expr-edges/rel-*): inserts the Type 8
    /// <c>MSysObjects</c> relationship row (under container <c>0x0F000003</c>), its two <c>MSysACEs</c> rows
    /// (<see cref="DefaultAdminSecurity.NewRelationshipAces"/>), and <c>MSysRelationships</c> row(s), and for enforced
    /// relationships attaches the parent <c>.r*</c> and child FK indexes (sharing an existing <c>0x81</c> unique index
    /// when <see cref="NewForeignKey.Unique"/> matches it, supporting self-referencing tables, and using session extent
    /// reservation on the DAO route). Refuses DAO errors 3366, 3012, 3011, 3368, and 3201 with ACE's exact side effects.
    /// </summary>
    public SchemaOutcome AddForeignKey(TransactionCoordinator workspace, AddForeignKeyRequest request, ulong dateCreateBits, ulong dateUpdateBits) =>
        AddForeignKey(workspace, request, dateCreateBits, dateUpdateBits, out _);

    public SchemaOutcome AddForeignKey(
        TransactionCoordinator workspace,
        AddForeignKeyRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        out string? missingTableName)
    {
        missingTableName = null;
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1 || (workspace.Depth == 1 && request.Route != SchemaRoute.Dao))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "adding a FOREIGN KEY / Relation inside BeginTrans is not recorded for SQL or nested depth > 1 (evidence/r-q34-ddl-sweep/alt-fk-*, evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-*)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AddForeignKey while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Dao or SchemaRoute.Ado))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AddForeignKey on {request.Route} route is not recorded (only DAO/SQL/ADO routes are recorded)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Ado && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ADD CONSTRAINT FOREIGN KEY on ADO route in an exclusive session is not recorded (evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb, evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb record shared sessions only)"), default, _pageCount);
        }
        NewForeignKey fk = request.ForeignKey;
        bool isDao = request.Route == SchemaRoute.Dao;
        if (isDao && fk.Fields.Count == 0)
        {
            // evidence/r-q46-dao-ddl-multi/rel-errors-accdb, rel-errors-mdb (after-err-nofields),
            // evidence/r-dao-1-err-1/draft-index-relation: 3366 with 0 bytes written.
            return new SchemaOutcome(new SchemaRefusal(3366, null), default, _pageCount);
        }
        if (isDao)
        {
            // Check duplicate relation name (3012, 0 bytes written) and valid name before table existence (3011)
            // (evidence/r-q46-dao-ddl-multi/rel-errors-accdb, rel-errors-mdb: after-err-dup -> 0 bytes).
            if (CheckDuplicateRelationName(fk.Name, out bool isDuplicate, out string? dupFailure) && isDuplicate)
            {
                return new SchemaOutcome(new SchemaRefusal(3012, null), default, _pageCount);
            }
            if (dupFailure is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, dupFailure), default, _pageCount);
            }
            if (!IsValidName(fk.Name))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relation name '{fk.Name}' is not a valid identifier"), default, _pageCount);
            }
            if (FindTable(fk.ReferencedTable) is null)
            {
                if (workspace.Depth > 0 || (workspace.IsExclusiveSession(_cache) && isJet4Mdb))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Append missing-table 3011 rollback for '{fk.ReferencedTable}' inside BeginTrans or exclusive Jet 4 MDB is not recorded"), default, _pageCount);
                }
                missingTableName = fk.ReferencedTable;
                BufferRelationRollbackCounts(workspace);
                return new SchemaOutcome(new SchemaRefusal(3011, null), default, _pageCount);
            }
            if (FindTable(request.Table) is null)
            {
                if (workspace.Depth > 0 || (workspace.IsExclusiveSession(_cache) && isJet4Mdb))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Append missing-table 3011 rollback for '{request.Table}' inside BeginTrans or exclusive Jet 4 MDB is not recorded"), default, _pageCount);
                }
                missingTableName = request.Table;
                BufferRelationRollbackCounts(workspace);
                return new SchemaOutcome(new SchemaRefusal(3011, null), default, _pageCount);
            }
            if (workspace.Depth > 0 && workspace.IsExclusiveSession(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append inside BeginTrans on an exclusive session is not recorded (4nfc)"), default, _pageCount);
            }
            if (workspace.Depth > 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out _))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append inside BeginTrans while a deferred catalog commit is pending is not recorded (4nfc)"), default, _pageCount);
            }
            if (workspace.Depth > 0 && workspace.HasPublishedGlobalMapActivity(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append inside BeginTrans after prior published global-map activity is not recorded (4nfc)"), default, _pageCount);
            }
        }

        if (FindTable(request.Table) is not { } childEntry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY on {request.Table}, which the catalog does not list"), default, _pageCount);
        }
        if (Table(childEntry, out string? childFailure) is not { } childTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, childFailure), default, _pageCount);
        }
        if (isDao && childTable.LongValueMaps.Count > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"adding a DAO Relation on child table '{childEntry.Name}' with Memo/Ole columns is not recorded (evidence/r-q46-dao-ddl-multi/rel-*)"), default, _pageCount);
        }
        (string Name, byte TypeCode, bool IsAutoNumber)[] childCols = [.. childTable.Columns.Select(c => (c.Name, c.TypeCode, c.IsAutoNumber))];
        if (PrepareForeignKeyState(childEntry.Name, childTable, childCols, fk, isAlterTable: true, request.Route, out PreparedForeignKey? prepared) is { } fkRefusal)
        {
            if (isDao && fkRefusal.Error == 3609)
            {
                if (workspace.Depth > 0
                    || workspace.IsExclusiveSession(_cache)
                    || SystemTable("MSysRelationships", out _) is not { RowCount: > 0 }
                    || workspace.SessionReservedPages(_cache).Count == 0)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append missing-parent-unique-index 3609 rollback outside a shared session with existing relationships and an active page-1 reservation is not recorded (evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb)"), default, _pageCount);
                }
                // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1
                // accdb-rel-after & mdb-rel-after, R_MismatchCnt): 3609 allocates 0 pages (+0 on 0xE02) and buffers
                // MSysObjects (+1 RowCount, +1 UEC) and MSysACEs (+2 RowCount, +1 UEC) count increments until Close.
                BufferRelationRollbackCounts(workspace);
                return new SchemaOutcome(fkRefusal, default, _pageCount);
            }
            if (isDao && fkRefusal.Error == 3368)
            {
                if (workspace.Depth > 0)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append type-mismatch 3368 rollback inside BeginTrans is not recorded"), default, _pageCount);
                }
                return EmitRelation3368Rollback(workspace, fkRefusal);
            }
            if (isDao && fkRefusal.Error == 3201)
            {
                if (workspace.Depth > 0 || (workspace.IsExclusiveSession(_cache) && isJet4Mdb))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Append orphan-row 3201 rollback inside BeginTrans or exclusive Jet 4 MDB is not recorded"), default, _pageCount);
                }
                return EmitRelation3201Rollback(workspace, fkRefusal);
            }
            if (request.Route is SchemaRoute.Sql or SchemaRoute.Ado && fkRefusal.Error == 3379)
            {
                bool isSelfRef3379 = FieldNameLookupClashOf(childEntry.Name, fk.ReferencedTable, _sortOrder, out _) == FieldNameClash.Duplicate;
                bool overlapsPk3379 = childTable.LogicalIndexes.Any(li =>
                    li.IndexType == _d.IndexDescriptor.PrimaryKeyType
                    && childTable.PhysicalOf(li) is { } pkPhys
                    && pkPhys.Columns.Any(pc =>
                        childTable.Columns.FirstOrDefault(c => c.PhysicalNumber == pc.PhysicalNumber) is { } pkCol
                        && fk.Fields.Any(fn => FieldNameLookupClashOf(fn, pkCol.Name, _sortOrder, out _) == FieldNameClash.Duplicate)));
                if (workspace.IsExclusiveSession(_cache)
                    || workspace.Depth > 0
                    || !workspace.HasGlobalMapAllocationOrReservation(_cache)
                    || fk.Fields.Count is < 1 or > 3
                    || isSelfRef3379
                    || overlapsPk3379)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' over existing orphan child row in this session/shape (route={request.Route}, excl={workspace.IsExclusiveSession(_cache)}, depth={workspace.Depth}, hasGlobalMap={workspace.HasGlobalMapAllocationOrReservation(_cache)}, fields={fk.Fields.Count}, selfRef={isSelfRef3379}, overlapsPk={overlapsPk3379}) is not recorded (evidence/r-q100-ready-gate, evidence/r-q128-ddl-targeted/fk-create-and-alter-*)"), default, _pageCount);
                }
                // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb} (err-co-pk, err-co-date, err-co-2comp, err-co-3comp -> closed):
                // each SQL/ADO orphan-row 3379 buffers MSysObjects (+1 RC/+1 UEC) & MSysACEs (+2 RC/+1 UEC) counts for Close
                // (only after any rollback AcceptSchemaChange is published), consumes 1 rolled-back page from the active extent
                // silently on the first 3379 (0 bytes on disk), and on subsequent 3379s frees the prior rolled-back page
                // (+1 on 0xE02, or +2 with re-reservation if the block is exhausted).
                IReadOnlyList<uint> prior3379 = workspace.PendingRolledBackPages(_cache);
                IReadOnlyList<uint> reserved3379 = workspace.SessionReservedPages(_cache);
                if (prior3379.Count > 0)
                {
                    bool hasRemainingReserved = reserved3379.Any(pg => !prior3379.Contains(pg));
                    if (!hasRemainingReserved)
                    {
                        AcceptOutcome freeStep3379 = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, prior3379, reserved3379, reserveExtent: false, pagesToRollBack: 0, []));
                        if (!Published(freeStep3379))
                        {
                            return new SchemaOutcome(null, freeStep3379, _pageCount);
                        }
                        workspace.RemoveReleasedAtClose(_cache, prior3379);
                        workspace.SetPendingRolledBackPages(_cache, []);
                        workspace.ClearExhaustedExtentReservation(_cache);

                        List<uint> reReserved3379 = [];
                        AcceptOutcome reReserveStep3379 = workspace.AcceptSchemaChange(
                            _cache,
                            ObjectSemantics,
                            p => CompileRelationMismatch3368Rollback(p, [], [], reserveExtent: true, pagesToRollBack: 1, reReserved3379));
                        if (!Published(reReserveStep3379))
                        {
                            return new SchemaOutcome(null, reReserveStep3379, _pageCount, PublishedAny: true);
                        }
                        workspace.SetPendingRolledBackPages(_cache, reReserved3379);
                        BufferRelationRollbackCounts(workspace);
                        return new SchemaOutcome(fkRefusal, reReserveStep3379, _pageCount, PublishedAny: true);
                    }
                    List<uint> next3379 = [];
                    AcceptOutcome rb3379 = workspace.AcceptSchemaChange(
                        _cache,
                        ObjectSemantics,
                        p => CompileRelationMismatch3368Rollback(p, prior3379, reserved3379, reserveExtent: false, pagesToRollBack: 1, next3379));
                    if (!Published(rb3379))
                    {
                        return new SchemaOutcome(null, rb3379, _pageCount);
                    }
                    workspace.RemoveReleasedAtClose(_cache, prior3379);
                    workspace.SetPendingRolledBackPages(_cache, next3379);
                    BufferRelationRollbackCounts(workspace);
                    return new SchemaOutcome(fkRefusal, rb3379, _pageCount, PublishedAny: true);
                }
                if (reserved3379.Count > 0)
                {
                    workspace.SetPendingRolledBackPages(_cache, [reserved3379[0]]);
                }
                BufferRelationRollbackCounts(workspace);
            }
            return new SchemaOutcome(fkRefusal, default, _pageCount);
        }

        bool publishedAny = false;
        if (TryFlushPendingQueryDef(workspace, out bool flushedQueryDef, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value;
        }
        publishedAny |= flushedQueryDef;
        IReadOnlyList<uint> pendingRolledBack = workspace.PendingRolledBackPages(_cache);
        if (pendingRolledBack.Count > 0)
        {
            if (workspace.Depth > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "AddForeignKey inside BeginTrans with pending rolled-back pages from an earlier failure is not recorded (4nfc)"), default, _pageCount, PublishedAny: publishedAny);
            }
            IReadOnlyList<uint> preFlushReserved = workspace.SessionReservedPages(_cache);
            bool anyInReserved = pendingRolledBack.Any(pg => preFlushReserved.Contains(pg));
            AcceptOutcome freeOutcome = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => anyInReserved
                    ? CompileRelationMismatch3368Rollback(p, pendingRolledBack, preFlushReserved, reserveExtent: false, pagesToRollBack: 0, [])
                    : CompileFreePagesOnGlobalMap(p, pendingRolledBack));
            if (!Published(freeOutcome))
            {
                return new SchemaOutcome(null, freeOutcome, _pageCount, PublishedAny: publishedAny);
            }
            workspace.RemoveReleasedAtClose(_cache, pendingRolledBack);
            workspace.SetPendingRolledBackPages(_cache, []);
            publishedAny = true;
        }

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useExtentReservation = workspace.Depth == 0 && !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
        IReadOnlyList<PageEdit> deferredCloseEdits = isDao ? workspace.PeekDeferredCloseEdits(_cache) : [];
        DeferredCatalogCommitKind? allowedNoOpTableDef = AllowedNoOpTableDef(workspace, isDao);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAddForeignKey(
                p,
                childEntry,
                childTable,
                fk,
                prepared!,
                dateCreateBits,
                dateUpdateBits,
                sessionReserved,
                useExtentReservation,
                deferredCloseEdits,
                out extent,
                reusableExtentSession: workspace.Depth == 0 && !workspace.IsExclusiveSession(_cache) && workspace.HasReusableExtentSession(_cache)),
            allowPendingDeferredKind: allowedNoOpTableDef,
            baseExtentPages: _pageCount);
        bool publishedMain = workspace.Depth == 0 && Published(accepted);
        if (publishedMain && allowedNoOpTableDef is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        if (publishedMain && isDao && deferredCloseEdits.Count > 0)
        {
            workspace.ClearDeferredCloseEdits(_cache);
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: publishedMain || publishedAny);
    }

    /// <summary>
    /// DAO <c>Relations.Delete(Name)</c> on an ACCDB or Jet 4 MDB database (W-07 / R-CAT-1, R-DAO-1;
    /// <c>evidence/r-q47-bigint-expr-edges/reldel-plain-*</c>, <c>reldel-cascades-*</c>, <c>reldel-noenforce-*</c>,
    /// <c>rel-multi-parent-*</c>): deletes the Type 8 <c>MSysObjects</c> row, its two <c>MSysACEs</c> rows, and all
    /// <c>MSysRelationships</c> rows (decrementing <c>RowCount</c>, leaving <c>UniqueEntryCount</c> untouched). For
    /// enforced relationships, removes the parent <c>.r*</c> logical index without renumbering sibling logical IDs,
    /// removes the child FK logical index (and, when unshared, its physical index, map row, and queues its root page in
    /// <see cref="PhysicalChange.ReleasedAtClose"/>), and updates parent/child <c>DateUpdate</c>. For
    /// <c>dbRelationDontEnforce</c>, leaves TDEFs untouched and marks a closing counter commit (+1 at Close).
    /// </summary>
    public SchemaOutcome DeleteRelation(TransactionCoordinator workspace, DeleteRelationRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1 || (workspace.Depth == 1 && request.Route != SchemaRoute.Dao))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DeleteRelation inside BeginTrans is not recorded for SQL or nested depth > 1 (evidence/r-q47-bigint-expr-edges/reldel-*, evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-*)"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache) && (request.Route != SchemaRoute.Sql || IsJet4Mdb(PinCopy(0) ?? [])))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Delete in an exclusive session is not recorded (evidence/r-q47-bigint-expr-edges/reldel-* and evidence/r-cat-1b/rel-delete-relation record shared sessions only)"), default, _pageCount);
        }
        if (workspace.Depth > 0 && workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO Relations.Delete inside BeginTrans while a deferred catalog commit is pending is not recorded (4nfc)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DeleteRelation while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Dao or SchemaRoute.Sql or SchemaRoute.Ado))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DeleteRelation on {request.Route} route is not recorded (only DAO Relations.Delete and SQL/ADO ALTER TABLE DROP CONSTRAINT FK are recorded)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Ado && (workspace.Depth > 0 || workspace.IsExclusiveSession(_cache)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ADO ALTER TABLE DROP CONSTRAINT (foreign key) inside BeginTrans or an exclusive session is not recorded (evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb)"), default, _pageCount);
        }
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out string? relReadFailure, _overlay) is not { } existingRelationships)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysRelationships could not be read: {relReadFailure}"), default, _pageCount);
        }
        Relationship? targetRel = null;
        foreach (Relationship rel in existingRelationships)
        {
            switch (FieldNameComparison.ConstraintNameLookupClashOf(rel.Name, request.Name, _sortOrder, out string? nameUndecided))
            {
                case FieldNameClash.Duplicate:
                    targetRel = rel;
                    break;
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, nameUndecided), default, _pageCount);
            }
            if (targetRel is not null)
            {
                break;
            }
        }
        if (targetRel is null)
        {
            return new SchemaOutcome(new SchemaRefusal(3265, null), default, _pageCount);
        }

        if (SystemTable("MSysRelationships", out string? relTableFailure) is not { } relationshipsTable
            || SystemTable("MSysACEs", out string? acesFailure) is not { } acesTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "system tables MSysRelationships/MSysACEs could not be read"), default, _pageCount);
        }

        // Locate Type 8 MSysObjects row, MSysACEs rows, and MSysRelationships rows.
        TableDefinition objects = _catalog.ObjectTable;
        IReadOnlyList<SystemRow>? objRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysObjects",
            [("Id", NativeTypes.Long), ("ParentId", NativeTypes.Long), ("Name", NativeTypes.Text), ("Type", NativeTypes.Integer)], out string? objReadFail, _overlay);
        if (objRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysObjects: " + objReadFail), default, _pageCount);
        }
        SystemRow? relObjRow = objRows.FirstOrDefault(r =>
            r[1].Kind == NativeKind.Long && (int)r[1].Integer == RelationshipsContainerId
            && r[3].Kind == NativeKind.Integer && r[3].Integer == RelationshipObjectType
            && r[2].Kind == NativeKind.Text && r[2].Text is { } n
            && FieldNameLookupClashOf(n, targetRel.Name, _sortOrder, out _) == FieldNameClash.Duplicate);
        if (relObjRow is null || relObjRow[0].Kind != NativeKind.Long)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects Type 8 row for relationship '{targetRel.Name}' was not found"), default, _pageCount);
        }
        int relObjId = (int)relObjRow[0].Integer;

        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs",
            [("ObjectId", NativeTypes.Long)], out string? aceReadFail, _overlay);
        if (aceRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysACEs: " + aceReadFail), default, _pageCount);
        }
        List<RowId> aceRowIds = [.. aceRows.Where(r => r[0].Kind == NativeKind.Long && (int)r[0].Integer == relObjId).Select(r => r.Root)];

        IReadOnlyList<SystemRow>? relRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysRelationships",
            [("szRelationship", NativeTypes.Text)], out string? relRowsFail, _overlay);
        if (relRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysRelationships: " + relRowsFail), default, _pageCount);
        }
        List<RowId> relRowIds = [.. relRows.Where(r =>
            r[0].Kind == NativeKind.Text && r[0].Text is { } rn
            && FieldNameLookupClashOf(rn, targetRel.Name, _sortOrder, out _) == FieldNameClash.Duplicate).Select(r => r.Root)];
        if (relRowIds.Count == 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysRelationships rows for '{targetRel.Name}' were not found"), default, _pageCount);
        }

        bool isDontEnforce = (targetRel.Attributes & DontEnforceRelationGrbit) != 0;
        bool isJet4Mdb = IsJet4Mdb(PinCopy(0) ?? []);
        // evidence/r-q47-bigint-expr-edges/reldel-* (1-col ACCDB/MDB),
        // evidence/r-cat-1b/rel-delete-relation (2-col enforced ACCDB),
        // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (2-col SQL MDB),
        // evidence/r-q128-ddl-targeted/drop-constraint-{dao,ado}-{accdb,mdb} & drop-cross-route-dao-api-{accdb,mdb} (FK_Drop2: 2-col enforced across DAO, SQL, ADO on ACCDB & Jet 4 MDB).
        if (targetRel.Columns.Count > 2 || (targetRel.Columns.Count > 1 && isDontEnforce))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of {targetRel.Columns.Count}-column{(isDontEnforce ? " DontEnforce" : "")} relation '{targetRel.Name}' on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} is not recorded (evidence/r-q47, r-cat-1b, r-q104, r-q128-ddl-targeted record 1-2 col enforced and 1-col DontEnforce)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Ado && isDontEnforce)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO ALTER TABLE DROP CONSTRAINT on DontEnforce relation '{targetRel.Name}' is not recorded"), default, _pageCount);
        }
        if (workspace.Depth == 1 && (isDontEnforce || targetRel.Columns.Count != 1))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of {targetRel.Columns.Count}-column{(isDontEnforce ? " DontEnforce" : "")} relation '{targetRel.Name}' inside BeginTrans is not recorded (evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-* records 1-col enforced only)"), default, _pageCount);
        }
        CatalogEntry? parentEntry = null;
        CatalogEntry? childEntry = null;
        byte[]? updatedParentTdef = null;
        byte[]? updatedChildTdef = null;
        RowLocator? mapRowToDelete = null;
        uint? freedLeafPage = null;

        if (!isDontEnforce)
        {
            if (FindTable(targetRel.Table) is not { } pEntry || Table(pEntry, out string? pFail) is not { } parentTable)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"parent table '{targetRel.Table}' for relation '{targetRel.Name}' could not be read"), default, _pageCount);
            }
            if (FindTable(targetRel.ForeignTable) is not { } cEntry || Table(cEntry, out string? cFail) is not { } childTable)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"child table '{targetRel.ForeignTable}' for relation '{targetRel.Name}' could not be read"), default, _pageCount);
            }
            parentEntry = pEntry;
            childEntry = cEntry;
            bool isSelfRef = parentTable.FirstPage == childTable.FirstPage;
            if (isSelfRef)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of self-referencing relation '{targetRel.Name}' is not recorded (evidence/r-q47-bigint-expr-edges/reldel-*)"), default, _pageCount);
            }
            // evidence/r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb (ACCDB DAO populated),
            // evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-mdb (MDB depth-1 DAO populated),
            // evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union (MDB DAO populated),
            // evidence/r-q128-ddl-targeted/drop-constraint-ado-{accdb,mdb} (populated ADO DropTarget).

            if (TableDefEncoder.SpecOf(parentTable, out string? pSpecFail) is not { } parentSpec)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"parent table '{parentEntry.Name}' TableDef: {pSpecFail}"), default, _pageCount);
            }
            if (PinCopy(parentTable.FirstPage) is not { } pStored || !LiveTableDefMatchesStored(pStored, parentSpec))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"parent table '{parentEntry.Name}' TableDef page {parentTable.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
            }

            TableDefSpec childSpec;
            byte[] cStored;
            if (isSelfRef)
            {
                childSpec = parentSpec;
                cStored = pStored;
            }
            else
            {
                if (TableDefEncoder.SpecOf(childTable, out string? cSpecFail) is not { } decodedChildSpec)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"child table '{childEntry.Name}' TableDef: {cSpecFail}"), default, _pageCount);
                }
                if (PinCopy(childTable.FirstPage) is not { } readChildStored || !LiveTableDefMatchesStored(readChildStored, decodedChildSpec))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"child table '{childEntry.Name}' TableDef page {childTable.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
                }
                childSpec = decodedChildSpec;
                cStored = readChildStored;
            }

            int childFkIdx = -1;
            for (int i = 0; i < childSpec.LogicalIndexes.Count; i++)
            {
                LogicalIndexSpec li = childSpec.LogicalIndexes[i];
                if (li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ChildRelatedTableType
                    && FieldNameComparison.ConstraintNameLookupClashOf(li.Name, targetRel.Name, _sortOrder, out _) == FieldNameClash.Duplicate)
                {
                    childFkIdx = i;
                    break;
                }
            }
            if (childFkIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"child table '{childEntry.Name}' has no FK logical index matching '{targetRel.Name}'"), default, _pageCount);
            }
            LogicalIndexSpec childFkLogical = childSpec.LogicalIndexes[childFkIdx];

            int parentRelIdx = -1;
            for (int i = 0; i < parentSpec.LogicalIndexes.Count; i++)
            {
                LogicalIndexSpec li = parentSpec.LogicalIndexes[i];
                if (li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ParentRelatedTableType
                    && li.RelatedTable == childTable.FirstPage
                    && li.RelatedIndex == childFkLogical.LogicalNumber)
                {
                    parentRelIdx = i;
                    break;
                }
            }
            if (parentRelIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"parent table '{parentEntry.Name}' has no hidden relationship logical index referencing '{childEntry.Name}' logical index {childFkLogical.LogicalNumber}"), default, _pageCount);
            }

            List<LogicalIndexSpec> remainingChildLogicals = [.. childSpec.LogicalIndexes];
            remainingChildLogicals.RemoveAt(childFkIdx);
            if (isSelfRef)
            {
                // Remove parent hidden logical index from the same list (re-find by RelatedIndex after removal).
                int selfParentIdx = remainingChildLogicals.FindIndex(li =>
                    li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTableType == ParentRelatedTableType
                    && li.RelatedTable == childTable.FirstPage
                    && li.RelatedIndex == childFkLogical.LogicalNumber);
                if (selfParentIdx >= 0)
                {
                    remainingChildLogicals.RemoveAt(selfParentIdx);
                }
            }

            uint removedPhysNum = childFkLogical.PhysicalNumber;
            bool physStillShared = remainingChildLogicals.Any(li => li.PhysicalNumber == removedPhysNum);
            if (physStillShared)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of shared-physical relation '{targetRel.Name}' (physical index {removedPhysNum} shared with another index) is not recorded (evidence/r-q47-bigint-expr-edges/reldel-*)"), default, _pageCount);
            }
            List<PhysicalIndexSpec> remainingChildPhysicals = [.. childSpec.PhysicalIndexes];
            if (removedPhysNum >= remainingChildPhysicals.Count)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of relation '{targetRel.Name}': physical index {removedPhysNum} is out of range ({remainingChildPhysicals.Count})"), default, _pageCount);
            }
            PhysicalIndexSpec removedPhys = remainingChildPhysicals[(int)removedPhysNum];
            if (PinCopy(removedPhys.OwnedMap.Page) is not { } idxMapPage
                || MapPages.InlinePages(idxMapPage, removedPhys.OwnedMap.Row, _d, out string? idxOwnedFail) is not { } idxOwnedPages)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of '{targetRel.Name}': FK index OwnedMap could not be read"), default, _pageCount);
            }
            if (idxOwnedPages.Count != 1 || idxOwnedPages[0] != removedPhys.RootPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DAO Relations.Delete of multi-page FK index on '{targetRel.Name}' ({idxOwnedPages.Count} owned pages) is not recorded (only single-page empty FK index leaf release is recorded)"), default, _pageCount);
            }
            mapRowToDelete = removedPhys.OwnedMap;
            freedLeafPage = removedPhys.RootPage;
            remainingChildPhysicals.RemoveAt((int)removedPhysNum);
            // evidence/r-q128-ddl-targeted/drop-constraint-{dao,ado}-{accdb,mdb} & drop-cross-route-dao-api-{accdb,mdb} (FK_Drop1, FK_DropCode):
            // removing a non-last FK physical index shifts higher PhysicalNumbers down by 1 while preserving each LogicalNumber.
            for (int i = 0; i < remainingChildLogicals.Count; i++)
            {
                if (remainingChildLogicals[i].PhysicalNumber > removedPhysNum)
                {
                    remainingChildLogicals[i] = remainingChildLogicals[i] with { PhysicalNumber = remainingChildLogicals[i].PhysicalNumber - 1 };
                }
            }

            TableDefSpec newChildSpec = childSpec with
            {
                PhysicalIndexes = remainingChildPhysicals,
                LogicalIndexes = remainingChildLogicals,
            };
            updatedChildTdef = EncodeTableDefPreservingTail(newChildSpec, cStored);

            if (!isSelfRef)
            {
                List<LogicalIndexSpec> remainingParentLogicals = [.. parentSpec.LogicalIndexes];
                remainingParentLogicals.RemoveAt(parentRelIdx);
                TableDefSpec newParentSpec = parentSpec with { LogicalIndexes = remainingParentLogicals };
                updatedParentTdef = EncodeTableDefPreservingTail(newParentSpec, pStored);
            }
        }

        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDeleteRelation(
                p,
                relObjRow.Root,
                acesTable,
                aceRowIds,
                relationshipsTable,
                relRowIds,
                parentEntry,
                childEntry,
                updatedParentTdef,
                updatedChildTdef,
                mapRowToDelete,
                freedLeafPage,
                dateUpdateBits));
        bool published = workspace.Depth == 0 && Published(accepted);
        if (published && freedLeafPage is null)
        {
            // evidence/r-q47-bigint-expr-edges/reldel-noenforce-accdb, reldel-noenforce-mdb:
            // deleting a DontEnforce (or shared-physical) relation touches no page 1 bits, yet ACE still writes +1 on
            // page 0 at Database.Close (+1 at return, 0 at 1500ms, +1 at Close).
            workspace.MarkCloseCommitRequired(_cache);
        }
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: published);
    }

    /// <summary>
    /// Attached DAO <c>_Index.Name = newName</c> put on an ACCDB database (W-07 / R-CAT-1, R-PRESERVE-1;
    /// <c>evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c>): validates the new name (<c>3125</c> invalid,
    /// <c>3284</c> duplicate) and queues the re-sorted TableDef rewrite (via <see cref="EncodeTableDefPreservingTail"/>
    /// preserving tail bytes across sequential renames) plus <c>MSysObjects.DateUpdate</c> in
    /// <see cref="TransactionCoordinator.AppendDeferredCloseEdits"/> so 0 bytes reach disk until <c>Database.Close</c>
    /// (+1 total commit on <c>0xE02</c>).
    /// </summary>
    public SchemaOutcome RenameIndex(TransactionCoordinator workspace, RenameIndexRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: false) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameIndex inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameIndex in an exclusive session is not recorded"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex on {request.Route} route is not recorded (only DAO Index.Name put is recorded)"), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache) || workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RenameIndex while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        if (!IsValidName(request.NewName))
        {
            return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
        }
        if (request.NewName.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex to >64-char name '{request.NewName}' is not recorded"), default, _pageCount);
        }
        if (!SupportsLogicalIndexNameSortOrder())
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders"), default, _pageCount);
        }
        if (!CanCompareLogicalIndexName(request.NewName))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex '{request.NewName}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry || entry.Type != TableObjectType || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex on '{request.Table}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        TableDefSegmentView? stream = TableDefSegmentView.Open((uint)entry.Id, page => EffectivePageCopy(workspace, page), _d, 16, out string? tableFail);
        TableDefinition? table = stream is null ? null : TableDefDecoder.Decode(stream, (uint)entry.Id, _d, out tableFail);
        if (table is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        if (table.TableType != UserTableType)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} is not a user table (type {table.TableType:X2})"), default, _pageCount);
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (EffectivePageCopy(workspace, table.FirstPage) is not { } effectiveTdef || !LiveTableDefMatchesStored(effectiveTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }

        int targetIdx = -1;
        for (int i = 0; i < spec.LogicalIndexes.Count; i++)
        {
            LogicalIndexSpec li = spec.LogicalIndexes[i];
            if (li.IndexType == _d.IndexDescriptor.ForeignKeyType)
            {
                continue;
            }
            switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, request.IndexName, _sortOrder, out string? idxUndecided))
            {
                case FieldNameClash.Duplicate:
                    targetIdx = i;
                    break;
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, idxUndecided), default, _pageCount);
            }
            if (targetIdx >= 0)
            {
                break;
            }
        }
        if (targetIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(3265, null), default, _pageCount);
        }
        for (int i = 0; i < spec.LogicalIndexes.Count; i++)
        {
            LogicalIndexSpec li = spec.LogicalIndexes[i];
            switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, request.NewName, _sortOrder, out string? dupUndecided))
            {
                case FieldNameClash.Duplicate when i != targetIdx:
                    // evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb: renaming ixDesc -> ixMulti fails 3284 with 0 bytes written.
                    return new SchemaOutcome(new SchemaRefusal(3284, null), default, _pageCount);
                case FieldNameClash.Duplicate:
                    return new SchemaOutcome(new SchemaRefusal(null, $"RenameIndex '{request.IndexName}' -> '{request.NewName}' onto same index is not recorded"), default, _pageCount);
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, dupUndecided), default, _pageCount);
            }
            if (!CanCompareLogicalIndexName(li.Name))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"logical index name '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)"), default, _pageCount);
            }
        }

        List<LogicalIndexSpec> renamedLogicals = [.. spec.LogicalIndexes];
        renamedLogicals[targetIdx] = renamedLogicals[targetIdx] with { Name = request.NewName };
        renamedLogicals.Sort((a, b) => CompareLogicalIndexNames(a.Name, b.Name));
        TableDefSpec newSpec = spec with { LogicalIndexes = renamedLogicals };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s renamed index TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)"), default, _pageCount);
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, effectiveTdef);

        string? objFail = null;
        byte[]? effectiveObjPage = EffectivePageCopy(workspace, entry.Root.Page);
        if (effectiveObjPage is null
            || !TryBuildObjectRowUpdateEdit(entry, newLvPropField: null, newFlags: null, dateUpdateBits, effectiveObjPage, out PageEdit objEdit, out objFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, objFail ?? $"MSysObjects page {entry.Root.Page} could not be pinned"), default, _pageCount);
        }

        UpsertDeferredCloseEdits(workspace, [new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog), objEdit]);
        return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
    }

    /// <summary>
    /// SQL <c>DROP INDEX ix ON table</c> and <c>ALTER TABLE table DROP CONSTRAINT pk_or_uq</c>
    /// (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/dropcon-drop-index-accdb-dao</c>,
    /// <c>dropcon-pk-empty-accdb-dao</c>, <c>dropcon-uq-rows-accdb-dao</c>, <c>dropcon-uq-rows-mdb-dao</c>):
    /// removes the last unshared physical index and its logical index from the TableDef via
    /// <see cref="EncodeTableDefPreservingTail"/>, clears the root-page bit in the index's usage-map row BEFORE
    /// deleting that map row slot, queues the single index root page in <see cref="PhysicalChange.ReleasedAtClose"/>
    /// (leaving the root page bytes untouched until Close frees it in page 1), and updates <c>MSysObjects.DateUpdate</c>.
    /// </summary>
    public SchemaOutcome DropIndex(TransactionCoordinator workspace, DropIndexRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: DROP INDEX / DROP CONSTRAINT inside nested BeginTrans (depth > 1) is not recorded"), default, _pageCount);
        }
        if (workspace.Depth == 1
            && (request.Route != SchemaRoute.Sql
                || workspace.IsExclusiveSession(_cache)
                || workspace.TryPeekDeferredCatalogCommit(_cache, out _)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: DROP INDEX inside BeginTrans is recorded only for shared SQL sessions (evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DropIndex while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Dao or SchemaRoute.Ado))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DropIndex on {request.Route} route is not recorded (only SQL/ADO DROP CONSTRAINT/INDEX and DAO Indexes.Delete are recorded: r-q44-ddl-alter-types/dropcon-*, r-q52-ddl-make-domain/dao-idx-delete-*, r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Ado && (workspace.Depth > 0 || workspace.IsExclusiveSession(_cache)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ADO ALTER TABLE DROP CONSTRAINT (index/PK/UNIQUE) inside BeginTrans or an exclusive session is not recorded (evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb)"), default, _pageCount);
        }
        if (request.Route == SchemaRoute.Dao && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO Indexes.Delete in an exclusive session is not recorded (evidence/r-q52-ddl-make-domain/dao-idx-delete-accdb, dao-idx-delete-mdb record shared sessions)"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        // evidence/r-q128-ddl-targeted/drop-constraint-ado-{accdb,mdb}: ADO ALTER TABLE DROP CONSTRAINT is recorded on populated tables as well as empty tables.
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }
        int logicalIdx = -1;
        for (int i = 0; i < spec.LogicalIndexes.Count; i++)
        {
            LogicalIndexSpec li = spec.LogicalIndexes[i];
            if (request.Route != SchemaRoute.Dao && li.IndexType == _d.IndexDescriptor.ForeignKeyType)
            {
                continue;
            }
            if (request.Route == SchemaRoute.Dao && li.IndexType == _d.IndexDescriptor.ForeignKeyType && li.RelatedTableType == ParentRelatedTableType)
            {
                continue;
            }
            switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, request.IndexName, _sortOrder, out string? idxUndecided))
            {
                case FieldNameClash.Duplicate:
                    logicalIdx = i;
                    break;
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, idxUndecided), default, _pageCount);
            }
            if (logicalIdx >= 0)
            {
                break;
            }
        }
        if (logicalIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(request.Route == SchemaRoute.Dao ? 3265 : 3372, null), default, _pageCount);
        }
        LogicalIndexSpec targetLogical = spec.LogicalIndexes[logicalIdx];
        uint removedPhysNum = targetLogical.PhysicalNumber;
        if (removedPhysNum < spec.PhysicalIndexes.Count
            && CatalogObjectClassifier.IsInternalComplexIndex(table, spec.PhysicalIndexes[(int)removedPhysNum]))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX on internal complex (0x12) index '{targetLogical.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        List<LogicalIndexSpec> remainingLogicals = [.. spec.LogicalIndexes];
        remainingLogicals.RemoveAt(logicalIdx);
        if (request.Route == SchemaRoute.Dao
            && (targetLogical.IndexType == _d.IndexDescriptor.ForeignKeyType
                || remainingLogicals.Any(li => li.PhysicalNumber == removedPhysNum && li.IndexType == _d.IndexDescriptor.ForeignKeyType)))
        {
            // evidence/r-q52-ddl-make-domain/dao-idx-errors-accdb, dao-idx-errors-mdb (PK_P and FK_C_P):
            // deleting a PK or FK index used in a relationship fails 3281 with 0 bytes written.
            return new SchemaOutcome(new SchemaRefusal(3281, null), default, _pageCount);
        }
        if (remainingLogicals.Any(li => li.PhysicalNumber == removedPhysNum))
        {
            if (request.Route != SchemaRoute.Dao)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}' whose physical index {removedPhysNum} is shared with another logical index (e.g. a relationship) is not recorded"), default, _pageCount);
            }
            // evidence/r-q52-ddl-make-domain/dao-idx-delete-accdb, dao-idx-delete-mdb (after-del-alias):
            // deleting an aliased DAO index removes only its LogicalIndex entry (no map row deleted, no root page freed, +1 on 0xE02).
            TableDefSpec aliasDropSpec = spec with { LogicalIndexes = remainingLogicals };
            byte[] aliasDropTdef = EncodeTableDefPreservingTail(aliasDropSpec, storedTdef);
            AcceptOutcome aliasDropAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDropAliasedIndex(p, entry, table, aliasDropTdef, dateUpdateBits));
            return new SchemaOutcome(null, aliasDropAccepted, _pageCount, PublishedAny: Published(aliasDropAccepted));
        }
        List<PhysicalIndexSpec> remainingPhysicals = [.. spec.PhysicalIndexes];
        if (removedPhysNum >= remainingPhysicals.Count)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}': physical index {removedPhysNum} is out of range ({remainingPhysicals.Count})"), default, _pageCount);
        }
        PhysicalIndexSpec removedPhys = remainingPhysicals[(int)removedPhysNum];
        bool isUniqueRemoved = (removedPhys.Flags & _d.IndexDescriptor.UniqueFlag) != 0;
        if (request.Route == SchemaRoute.Ado && !isUniqueRemoved && targetLogical.IndexType != _d.IndexDescriptor.PrimaryKeyType)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO DROP INDEX on non-PK/non-UNIQUE index '{targetLogical.Name}' is not recorded (evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb records PK and UNIQUE constraints)"), default, _pageCount);
        }
        // evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-{accdb,mdb}, r-q52/dao-idx-delete-accdb,
        // r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb,
        // evidence/r-q128-ddl-targeted/drop-constraint-{dao,ado}-{accdb,mdb} & drop-cross-route-dao-api-{accdb,mdb}:
        // non-last physical index removal shifts higher PhysicalNumbers down by 1 across SQL, ADO, and DAO on ACCDB & Jet 4 MDB
        // for PK/UNIQUE indexes (and non-unique ACCDB SQL/DAO).
        bool allowedNonLastPhysicalDrop = workspace.IsExclusiveSession(_cache)
            || request.Route == SchemaRoute.Dao
            || (!isJet4Mdb && request.Route == SchemaRoute.Sql)
            || (request.Route is SchemaRoute.Sql or SchemaRoute.Ado && (isUniqueRemoved || targetLogical.IndexType == _d.IndexDescriptor.PrimaryKeyType));
        if (removedPhysNum != remainingPhysicals.Count - 1 && !allowedNonLastPhysicalDrop)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}' of non-last physical index {removedPhysNum} of {remainingPhysicals.Count} in a shared {(isJet4Mdb ? "Jet 4 MDB" : request.Route.ToString())} session is not recorded"), default, _pageCount);
        }
        if (workspace.Depth == 1)
        {
            bool isUnique = (removedPhys.Flags & _d.IndexDescriptor.UniqueFlag) != 0;
            if (table.TableType != 0x4E
                || table.LongValueMaps.Count > 0
                || table.Columns.Any(c => c.TypeCode == NativeTypes.Complex || ScalarCodecs.IsCalculated(c, _d.Payload) || c.CalculatedResultType is not null)
                || targetLogical.IndexType != 0
                || (isJet4Mdb && isUnique)
                || removedPhys.Columns.Count != 1
                || (isJet4Mdb && removedPhysNum != remainingPhysicals.Count - 1))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.TransactionalDdlOverlay: DROP INDEX '{targetLogical.Name}' inside BeginTrans is recorded only for ordinary single-column non-PK indexes (evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb, evidence/r-txn-1/ddl-alter-index-drop-rollback)"), default, _pageCount);
            }
        }
        if (PinCopy(removedPhys.OwnedMap.Page) is not { } idxMapPage
            || MapPages.InlinePages(idxMapPage, removedPhys.OwnedMap.Row, _d, out string? idxOwnedFail) is not { } idxOwnedPages)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}': index OwnedMap could not be read"), default, _pageCount);
        }
        if (idxOwnedPages.Count != 1 || idxOwnedPages[0] != removedPhys.RootPage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DROP INDEX '{targetLogical.Name}' of multi-page index ({idxOwnedPages.Count} owned pages) is not recorded (only single-page index release is recorded)"), default, _pageCount);
        }
        remainingPhysicals.RemoveAt((int)removedPhysNum);
        // evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb, r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-mdb (after-s4-drop-ix):
        // removing a non-last physical index shifts higher PhysicalNumbers down by 1 while preserving each LogicalNumber.
        for (int i = 0; i < remainingLogicals.Count; i++)
        {
            if (remainingLogicals[i].PhysicalNumber > removedPhysNum)
            {
                remainingLogicals[i] = remainingLogicals[i] with { PhysicalNumber = remainingLogicals[i].PhysicalNumber - 1 };
            }
        }
        TableDefSpec newSpec = spec with
        {
            PhysicalIndexes = remainingPhysicals,
            LogicalIndexes = remainingLogicals,
        };
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        bool clearMapBit = workspace.Depth == 0;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropIndex(p, entry, table, newTdefBytes, removedPhys.OwnedMap, removedPhys.RootPage, dateUpdateBits, clearMapBit));
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: workspace.Depth == 0 && Published(accepted));
    }

    private CompiledChange CompileDropIndex(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        RowLocator mapLoc,
        uint rootPage,
        ulong dateUpdateBits,
        bool clearMapBit = true)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount);
        if (!allocator.CanFree(p.Overlay, rootPage, out string? freeFail))
        {
            return NotWritten(freeFail);
        }
        // Depth 0 clears root-page bit in the index's usage-map row BEFORE deleting the map row slot
        // (evidence/r-q44-ddl-alter-types/dropcon-drop-index-*, dropcon-pk-*, dropcon-uq-*);
        // depth-1 BeginTrans deletes the map row slot while leaving the vacated root-page bit intact
        // (evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb 12304ba162.a1 ACCDB page 47 offset 0x0EF7, MDB page 24).
        if ((clearMapBit && !ApplyMapBit(work, p.Overlay, mapLoc, rootPage, member: false, out _))
            || !work.Apply(new PageEdit(mapLoc.Page, new DataPageDeleteDelta(mapLoc.Row, _d), PageRole.Map))
            || !work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache, releasedAtClose: [rootPage]);
    }

    /// <summary>
    /// Inspect whether <paramref name="tableName"/> has an <c>MSysObjects</c> <c>Type = 9</c> CHECK constraint named
    /// <paramref name="constraintName"/> using ACE's sort-order clash rules. Returns <c>false</c> with
    /// <paramref name="failure"/> when the catalog cannot be read or name comparison is undecided (never conflated
    /// with absence).
    /// </summary>
    public bool TryHasCheckConstraint(string tableName, string constraintName, out bool exists, out string? failure, PrivateOverlay? overlay = null)
    {
        exists = false;
        failure = null;
        if (FindTable(tableName) is not { } entry)
        {
            failure = $"table '{tableName}' was not found in the catalog";
            return false;
        }
        PrivateOverlay? activeOverlay = overlay ?? _overlay;
        IReadOnlyList<CheckConstraintCatalogEntry>? constraints = CheckConstraintCatalog.Read(_cache, _d, _catalog, EffectiveExtent(activeOverlay), out string? readFail, activeOverlay);
        if (constraints is null)
        {
            failure = readFail ?? "CheckConstraintCatalog could not be read";
            return false;
        }
        foreach (CheckConstraintCatalogEntry c in constraints)
        {
            FieldNameClash tableClash = FieldNameLookupClashOf(c.TableName, entry.Name, _sortOrder, out string? tableUndecided);
            if (tableClash == FieldNameClash.Undecided)
            {
                failure = tableUndecided ?? $"undecided table name comparison for '{c.TableName}'";
                return false;
            }
            if (tableClash != FieldNameClash.Duplicate)
            {
                continue;
            }
            FieldNameClash conClash = FieldNameComparison.ConstraintNameLookupClashOf(c.Name, constraintName, _sortOrder, out string? conUndecided);
            if (conClash == FieldNameClash.Undecided)
            {
                failure = conUndecided ?? $"undecided constraint name comparison for '{c.Name}'";
                return false;
            }
            if (conClash == FieldNameClash.Duplicate)
            {
                exists = true;
                return true;
            }
        }
        return true;
    }

    /// <summary>
    /// Look up the parent (referenced) table name of relationship <paramref name="relationName"/> in
    /// <c>MSysRelationships</c> so SQL <c>ALTER TABLE ... DROP CONSTRAINT</c> can check parent-table lock status
    /// before rewriting the parent TableDef.
    /// </summary>
    public bool TryGetRelationParentTable(string relationName, out string? parentTableName, out string? failure)
    {
        parentTableName = null;
        failure = null;
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out string? readFail, _overlay) is not { } relationships)
        {
            failure = readFail ?? "MSysRelationships could not be read";
            return false;
        }
        foreach (Relationship rel in relationships)
        {
            FieldNameClash clash = FieldNameComparison.ConstraintNameLookupClashOf(rel.Name, relationName, _sortOrder, out string? undecided);
            if (clash == FieldNameClash.Undecided)
            {
                failure = undecided ?? $"undecided relationship name comparison for '{rel.Name}'";
                return false;
            }
            if (clash == FieldNameClash.Duplicate)
            {
                parentTableName = rel.Table;
                return true;
            }
        }
        return true;
    }

    /// <summary>
    /// ADO <c>ALTER TABLE ... DROP CONSTRAINT ck</c> for a CHECK constraint
    /// (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/dropcon-check-accdb-ado</c>, <c>dropcon-check-mdb-ado</c>):
    /// deletes the Type 9 <c>MSysObjects</c> row FIRST (so vacated bytes on page 17 match ACE), then rewrites the
    /// table's <c>MSysObjects.LvProp</c> to the 40-byte Names-only inline blob (<c>["CheckConstraints"]</c>), releasing
    /// the emptied LVAL page (<c>0x09</c>, clearing page 6 Owned/Free bits, and queueing the page in
    /// <see cref="PhysicalChange.ReleasedAtClose"/> for Close).
    /// </summary>
    public SchemaOutcome DropCheckConstraint(TransactionCoordinator workspace, DropCheckConstraintRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE DROP CONSTRAINT CHECK inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE DROP CONSTRAINT CHECK in an exclusive session is not recorded"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "DropCheckConstraint while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Ado or SchemaRoute.Sql))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DropCheckConstraint on {request.Route} route is not recorded (ADO and DAO SQL only: evidence/r-q44-ddl-alter-types/dropcon-check-*-ado, evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb)"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP CONSTRAINT CHECK on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        PrivateOverlay? dropCheckOverlay = EffectiveOverlay(workspace);
        ulong dropCheckExtent = EffectiveExtent(dropCheckOverlay);
        if (!TryReadTableLvProp(entry, out LongValuePlan? oldPlan, out List<string> names, out List<PropertyMap> maps, out SchemaRefusal? lvRefusal, dropCheckOverlay))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        if (oldPlan is not { Form: LongValueForm.SingleRow }
            || names.Count != 1
            || !string.Equals(names[0], "CheckConstraints", StringComparison.Ordinal)
            || maps.Count != 1
            || maps[0].Kind != PropertySectionKind.ObjectValues
            || maps[0].Properties.Count != 1
            || !string.Equals(maps[0].Properties[0].Name, "CheckConstraints", StringComparison.Ordinal))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP CONSTRAINT '{request.ConstraintName}' on '{entry.Name}' whose MSysObjects.LvProp holds properties beyond a sole SingleRow CheckConstraints entry is not recorded (evidence/r-q44-ddl-alter-types/dropcon-check-*-ado)"), default, _pageCount);
        }
        if (!CheckConstraintsPayload.TryDecode(maps[0].Properties[0].Payload, out List<(string Name, string Expression)> pairs, out string? pairsFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"table '{entry.Name}' CheckConstraints payload: {pairsFail}"), default, _pageCount);
        }
        int matchedPairIndex = -1;
        for (int i = 0; i < pairs.Count; i++)
        {
            switch (FieldNameComparison.ConstraintNameLookupClashOf(pairs[i].Name, request.ConstraintName, _sortOrder, out string? nameUndecided))
            {
                case FieldNameClash.Duplicate:
                    matchedPairIndex = i;
                    break;
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, nameUndecided), default, _pageCount);
            }
            if (matchedPairIndex >= 0)
            {
                break;
            }
        }
        if (matchedPairIndex < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(3755, null), default, _pageCount);
        }
        string matchedPairName = pairs[matchedPairIndex].Name;
        PropertyMap[] remainingMaps = [];
        if (pairs.Count > 1)
        {
            // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 137 ACCDB, 239 MDB):
            // dropping one CHECK constraint while others remain updates the table's SingleRow CheckConstraints LvProp on its LVAL page.
            List<(string Name, string Expression)> remainingPairs = [.. pairs];
            remainingPairs.RemoveAt(matchedPairIndex);
            byte[] remainingPayload = CheckConstraintsPayload.Encode(remainingPairs);
            remainingMaps = [new PropertyMap(PropertySectionKind.ObjectValues, "", [new StoredProperty("CheckConstraints", 0x01, NativeTypes.Memo, remainingPayload)])];
            byte[] newBlob = PropertyBlob.Encode(["CheckConstraints"], remainingMaps);
            if (newBlob.Length <= LongValuePlan.InlinePayloadMax || newBlob.Length > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"remaining CheckConstraints property blob ({newBlob.Length} bytes) on '{entry.Name}' is outside the recorded SingleRow LVAL range"), default, _pageCount);
            }
            var drySource = new PageSource(_cache, dropCheckOverlay);
            byte[]? oldPageCopy = PinCopy(drySource, oldPlan.First.Page);
            if (oldPageCopy is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPlan.First.Page} could not be pinned"), default, _pageCount);
            }
            int freeBytes = (int)_d.DataPage.FreeCount.Read(oldPageCopy);
            int rowCount = (int)_d.DataPage.RowCount.Read(oldPageCopy);
            if (freeBytes < newBlob.Length + _d.DataPage.SlotEntryBytes || rowCount >= _d.DataPage.WriterSlotLimit
                || !DataPages.TryAppendRow(oldPageCopy, newBlob, _d, out _, out string? dryAppendFail, lval: true)
                || !DataPages.TryDeleteSlot(oldPageCopy, oldPlan.First.Row, _d, out dryAppendFail, lval: true)
                || (int)_d.DataPage.FreeCount.Read(oldPageCopy) < LvalFreeMapStaysAtOrAbove)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPlan.First.Page} cannot update remaining CheckConstraints in place"), default, _pageCount);
            }
        }

        IReadOnlyList<SystemRow>? objRows = SystemTables.Read(_cache, _d, _catalog, dropCheckExtent, "MSysObjects",
            [("ParentId", NativeTypes.Long), ("Name", NativeTypes.Text), ("Type", NativeTypes.Integer), ("ForeignName", NativeTypes.Text)], out string? objReadFail, dropCheckOverlay);
        if (objRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysObjects: " + objReadFail), default, _pageCount);
        }
        SystemRow? checkRow = objRows.FirstOrDefault(r =>
            r[0].Kind == NativeKind.Long && (int)r[0].Integer == CheckConstraintCatalog.RecordedParentId
            && r[2].Kind == NativeKind.Integer && r[2].Integer == CheckConstraintCatalog.ObjectType
            && r[1].Kind == NativeKind.Text && r[1].Text is { } n
            && FieldNameComparison.ConstraintNameLookupClashOf(n, matchedPairName, _sortOrder, out _) == FieldNameClash.Duplicate
            && r[3].Kind == NativeKind.Text && r[3].Text is { } fn
            && FieldNameLookupClashOf(fn.TrimEnd('\0'), entry.Name, _sortOrder, out _) == FieldNameClash.Duplicate);
        if (checkRow is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects Type 9 row for CHECK constraint '{request.ConstraintName}' on '{entry.Name}' was not found"), default, _pageCount);
        }

        long publicationsBefore = _cache.Counters.Publications;
        if (remainingMaps.Length > 0 && !workspace.NeedsCloseCommit(_cache) && publicationsBefore > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "dropping one of multiple CHECK constraints after an earlier non-allocating publication is not recorded (evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb records fresh-session and post-allocating sessions only)"), default, _pageCount);
        }
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropCheckConstraint(p, entry.Root, checkRow.Root, remainingMaps, dateUpdateBits));
        if (remainingMaps.Length > 0
            && workspace.Publisher is not null
            && Published(accepted)
            && !workspace.NeedsCloseCommit(_cache)
            && publicationsBefore == 0)
        {
            // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 137 ACCDB:
            // adb3 DROP CONSTRAINT CK_C2_Pos + Close -> +2 page-0 commits): non-allocating in-place LvProp update
            // advances page 0 +3586 by +1 at Execute and folds +1 at Close.
            workspace.MarkFoldedCloseCommitRequired(_cache);
        }
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: Published(accepted));
    }

    private CompiledChange CompileDropCheckConstraint(
        FileParticipant p,
        RowId tableObjectRow,
        RowId checkObjectRow,
        PropertyMap[] remainingMaps,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount);
        List<uint> releasedAtClose = [];
        // evidence/r-q44-ddl-alter-types/dropcon-check-accdb-ado & dropcon-check-mdb-ado (page 17),
        // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 137, 148, 239, 254):
        // delete the Type 9 MSysObjects row FIRST, then either shrink the table's MSysObjects.LvProp to the 40-byte
        // Names-only inline blob (sole CHECK) or rewrite the remaining CheckConstraints pairs in place on its LVAL page.
        if (!work.Delete(this, _catalog.ObjectTable, checkObjectRow, catalogDelete: true, releasedAtClose: releasedAtClose))
        {
            return work.NotWritten();
        }
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            tableObjectRow,
            remainingMaps,
            dateUpdateBits,
            releasedAtClose,
            explicitNames: ["CheckConstraints"],
            allowShrinkToInline: remainingMaps.Length == 0))
        {
            return work.NotWritten();
        }
        return work.Change(_cache, releasedAtClose);
    }

    private bool CheckDuplicateRelationName(string name, out bool isDuplicate, out string? failure)
    {
        isDuplicate = false;
        failure = null;
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out string? relReadFailure, _overlay) is not { } existingRelationships)
        {
            failure = $"MSysRelationships could not be read: {relReadFailure}";
            return false;
        }
        foreach (Relationship rel in existingRelationships)
        {
            switch (FieldNameComparison.ConstraintNameLookupClashOf(rel.Name, name, _sortOrder, out string? undecided))
            {
                case FieldNameClash.Duplicate:
                    isDuplicate = true;
                    return true;
                case FieldNameClash.Undecided:
                    failure = undecided;
                    return false;
            }
        }
        return true;
    }

    private List<PageEdit>? RelationRollbackCountEdits(out string? failure)
    {
        failure = null;
        TableDefinition objects = _catalog.ObjectTable;
        if (SystemTable("MSysACEs", out failure) is not { } aces)
        {
            return null;
        }
        int[] objectIndexes = [.. objects.PhysicalIndexes.Select(i => i.Number)];
        int[] aceIndexes = [.. aces.PhysicalIndexes.Select(i => i.Number)];
        // evidence/r-q46-dao-ddl-multi/rel-errors-*, evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-*:
        // each failed Relations.Append (3011, 3201, 3368) buffers MSysObjects (+1 RowCount, +1 UEC on both indexes)
        // and MSysACEs (+2 RowCount, +1 UEC on index 0), flushed on the next catalog commit or at Database.Close.
        return
        [
            new PageEdit(objects.FirstPage, new TableDefUniqueCountsDelta(objectIndexes, _d, rowCountDelta: 1), PageRole.Catalog),
            new PageEdit(aces.FirstPage, new TableDefUniqueCountsDelta(aceIndexes, _d, rowCountDelta: 2), PageRole.Catalog),
        ];
    }

    private void BufferRelationRollbackCounts(TransactionCoordinator workspace)
    {
        if (RelationRollbackCountEdits(out _) is { } edits)
        {
            workspace.AppendDeferredCloseEdits(_cache, edits);
        }
    }

    private SchemaOutcome EmitRelation3201Rollback(TransactionCoordinator workspace, SchemaRefusal refused)
    {
        if (RelationRollbackCountEdits(out string? countFail) is not { } countEdits)
        {
            return new SchemaOutcome(new SchemaRefusal(null, countFail), default, _pageCount);
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool reserveExtent = !workspace.HasGlobalMapActivity(_cache) && sessionReserved.Count == 0;
        AcceptOutcome step = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRelationOrphan3201Rollback(p, reserveExtent));
        if (!Published(step))
        {
            return new SchemaOutcome(null, step, _pageCount);
        }
        workspace.AppendDeferredCloseEdits(_cache, countEdits);
        return new SchemaOutcome(refused, step, _pageCount, PublishedAny: true);
    }

    private SchemaOutcome EmitRelation3368Rollback(TransactionCoordinator workspace, SchemaRefusal refused)
    {
        if (RelationRollbackCountEdits(out string? countFail) is not { } countEdits)
        {
            return new SchemaOutcome(new SchemaRefusal(null, countFail), default, _pageCount);
        }
        if (SystemTable("MSysRelationships", out string? relFail) is not { } relTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, relFail), default, _pageCount);
        }
        int pagesRolledBack = relTable.RowCount == 0 ? 2 : 1;
        IReadOnlyList<uint> priorRolledBack = workspace.PendingRolledBackPages(_cache);
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool isExclusive = workspace.IsExclusiveSession(_cache);
        if (isExclusive)
        {
            if (workspace.TryPeekDeferredCatalogCommit(_cache, out _) || workspace.HasDeferredDeleteCounts(_cache))
            {
                return new SchemaOutcome(
                    null,
                    new AcceptOutcome(false, null, MutationOpen.Publication, "exclusive-session DAO Relations.Append 3368 rollback while a deferred catalog commit or deferred delete count is pending is not recorded (evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb)"),
                    _pageCount,
                    PublishedAny: false);
            }
            // evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb (73424e6a1c.a1
            // accdb-after-3368-empty, accdb-after-3368-nonempty, accdb-after-3368-twice, accdb-after-createdb-r1-3368,
            // mdb-after-3368-empty, mdb-after-3368-nonempty, mdb-after-3368-twice, mdb-after-createdb-r1-3368):
            // exclusive-session DAO Relations.Append 3368 allocates 0 pages and leaves MSysRelationships untouched,
            // buffering MSysObjects (+1 RowCount, +1 UEC on both indexes) and MSysACEs (+2 RowCount, +1 UEC on index 0)
            // for Close or the next catalog commit. Before any global-map allocation in this session, each 3368 also
            // emits +1 on page 0 0xE00 immediately (plus +1 on Close); after prior global-map activity in the same
            // session (e.g. CreateDatabase -> CREATE TABLE -> R_1 -> 3368), 3368 writes +0 immediately and flushes at Close (+1).
            bool publishedCounter = false;
            if (!workspace.HasGlobalMapActivity(_cache))
            {
                (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
                if (counterOpen != MutationOpen.None)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, counterOpen, counterDetail), _pageCount, PublishedAny: false);
                }
                publishedCounter = true;
            }
            workspace.AppendDeferredCloseEdits(_cache, countEdits);
            return new SchemaOutcome(refused, default, _pageCount, PublishedAny: publishedCounter);
        }
        bool reserveExtent = !workspace.HasGlobalMapActivity(_cache) && sessionReserved.Count == 0;
        if (!isExclusive && relTable.RowCount > 0 && !reserveExtent && priorRolledBack.Count == 0 && sessionReserved.Count > 0)
        {
            // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1
            // accdb-rel-before -> accdb-rel-after, mdb-rel-before -> mdb-rel-after, R_Long_Int & R_Long_Text):
            // when a 32-page session extent is already reserved and MSysRelationships is non-empty, each 3368 consumes
            // 1 reserved page (left in ReleasedAtClose to free at Close and zero-filled as a gap if a later relation
            // allocates past it) without writing page 1 or advancing 0xE02 (+0), and buffers MSysObjects/MSysACEs counts.
            List<uint> silentRolledBack = [];
            AcceptOutcome silentStep = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileRelationMismatch3368Rollback(p, priorRolledBack, sessionReserved, reserveExtent: false, pagesToRollBack: 1, silentRolledBack),
                skipCommitCounter: true);
            if (!Published(silentStep))
            {
                return new SchemaOutcome(null, silentStep, _pageCount);
            }
            workspace.AppendDeferredCloseEdits(_cache, countEdits);
            return new SchemaOutcome(refused, silentStep, _pageCount, PublishedAny: false);
        }
        List<uint> newlyRolledBack = [];
        AcceptOutcome step = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRelationMismatch3368Rollback(p, priorRolledBack, sessionReserved, reserveExtent, pagesRolledBack, newlyRolledBack));
        if (!Published(step))
        {
            return new SchemaOutcome(null, step, _pageCount);
        }
        if (priorRolledBack.Count > 0)
        {
            workspace.RemoveReleasedAtClose(_cache, priorRolledBack);
        }
        workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
        workspace.AppendDeferredCloseEdits(_cache, countEdits);
        return new SchemaOutcome(refused, step, _pageCount, PublishedAny: true);
    }

    private CompiledChange CompileRelationOrphan3201Rollback(FileParticipant p, bool reserveExtent)
    {
        var work = new Work(p);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (reserveExtent)
        {
            var allocator = new PageAllocator(_cache, _d, _pageCount);
            if (!allocator.TryCaptureGlobalFreeMap(p.Overlay, out uint firstFreeBefore, out byte[] globalMapBefore, out string? captureFailure))
            {
                return NotWritten(captureFailure);
            }
            // Reserve the 32-page block starting at firstFreeBefore (clears all free pages in [firstFreeBefore..blockEnd))
            // so page 1 matches rel-errors-accdb/mdb after-err-orphan (00 00 00 00) and Close returns them all.
            uint blockEnd = ((firstFreeBefore / 8) * 8) + 32;
            SortedDictionary<int, byte> clearByOffset = [];
            for (uint page = firstFreeBefore; page < blockEnd; page++)
            {
                if (!MapPages.TryInlineBit(globalMapBefore, _d.Map.GlobalFreeSlot, page, _d, out int offset, out byte mask, out string? bitFail))
                {
                    return NotWritten("the global map reservation: " + bitFail);
                }
                if ((globalMapBefore[offset] & mask) != 0)
                {
                    reservedExtentPages.Add(page);
                    releasedAtClose.Add(page);
                    clearByOffset[offset] = (byte)(clearByOffset.GetValueOrDefault(offset) | mask);
                }
            }
            foreach ((int offset, byte clearMask) in clearByOffset)
            {
                if (!work.Apply(new PageEdit(_d.Map.GlobalMapPage, new BitDelta(offset, 0, clearMask), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
        }
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages);
    }

    private CompiledChange CompileRelationMismatch3368Rollback(
        FileParticipant p,
        IReadOnlyList<uint> priorRolledBack,
        IReadOnlyList<uint> sessionReserved,
        bool reserveExtent,
        int pagesToRollBack,
        List<uint> newlyRolledBack)
    {
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        List<uint> consumedReserved = [];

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

        if (reserveExtent)
        {
            if (!allocator.TryCaptureGlobalFreeMap(p.Overlay, out uint firstFreeBefore, out byte[] globalMapBefore, out string? captureFailure, allowFreeInsideExtent: true))
            {
                return NotWritten(captureFailure);
            }
            uint blockEnd = ((firstFreeBefore / 8) * 8) + 32;
            SortedDictionary<int, byte> clearByOffset = [];
            List<uint> allBlockPages = [];
            for (uint page = firstFreeBefore; page < blockEnd; page++)
            {
                if (!MapPages.TryInlineBit(globalMapBefore, _d.Map.GlobalFreeSlot, page, _d, out int offset, out byte mask, out string? bitFail))
                {
                    return NotWritten("the global map reservation: " + bitFail);
                }
                if ((globalMapBefore[offset] & mask) != 0)
                {
                    allBlockPages.Add(page);
                    clearByOffset[offset] = (byte)(clearByOffset.GetValueOrDefault(offset) | mask);
                }
            }
            if (allBlockPages.Count < pagesToRollBack)
            {
                return NotWritten($"fewer than {pagesToRollBack} free pages in page-1 reservation block for 3368 rollback");
            }
            foreach ((int offset, byte clearMask) in clearByOffset)
            {
                if (!work.Apply(new PageEdit(_d.Map.GlobalMapPage, new BitDelta(offset, 0, clearMask), PageRole.Map)))
                {
                    return work.NotWritten();
                }
            }
            for (int i = 0; i < allBlockPages.Count; i++)
            {
                releasedAtClose.Add(allBlockPages[i]);
                if (i < pagesToRollBack)
                {
                    newlyRolledBack.Add(allBlockPages[i]);
                }
                else
                {
                    reservedExtentPages.Add(allBlockPages[i]);
                }
            }
        }
        else
        {
            foreach (uint pg in sessionReserved)
            {
                if (priorRolledBack.Contains(pg))
                {
                    consumedReserved.Add(pg);
                    continue;
                }
                if (newlyRolledBack.Count < pagesToRollBack)
                {
                    consumedReserved.Add(pg);
                    newlyRolledBack.Add(pg);
                    releasedAtClose.Add(pg);
                }
                if (newlyRolledBack.Count >= pagesToRollBack)
                {
                    break;
                }
            }
            if (newlyRolledBack.Count < pagesToRollBack)
            {
                return NotWritten($"active session extent has fewer than {pagesToRollBack} remaining pages for 3368 rollback");
            }
        }

        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: consumedReserved);
    }

    private CompiledChange CompileDeleteRelation(
        FileParticipant p,
        RowId relObjRow,
        TableDefinition acesTable,
        IReadOnlyList<RowId> aceRowIds,
        TableDefinition relationshipsTable,
        IReadOnlyList<RowId> relRowIds,
        CatalogEntry? parentEntry,
        CatalogEntry? childEntry,
        byte[]? updatedParentTdef,
        byte[]? updatedChildTdef,
        RowLocator? mapRowToDelete,
        uint? freedLeafPage,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        List<uint> releasedAtClose = [];
        if (!work.Delete(this, _catalog.ObjectTable, relObjRow, catalogDelete: true, releasedAtClose: releasedAtClose))
        {
            return work.NotWritten();
        }
        foreach (RowId aceRow in aceRowIds)
        {
            if (!work.Delete(this, acesTable, aceRow, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
        }
        foreach (RowId relRow in relRowIds)
        {
            if (!work.Delete(this, relationshipsTable, relRow, catalogDelete: true, releasedAtClose: releasedAtClose))
            {
                return work.NotWritten();
            }
        }
        if (mapRowToDelete is { } mapLoc && freedLeafPage is uint leaf)
        {
            var allocator = new PageAllocator(_cache, _d, _pageCount);
            if (!allocator.CanFree(p.Overlay, leaf, out string? freeFail))
            {
                return NotWritten(freeFail);
            }
            // evidence/r-q47-bigint-expr-edges/reldel-plain-accdb (page 46): clear the freed leaf bit in the map row
            // BEFORE deleting the map row slot so vacated bytes match ACE byte-for-byte.
            if (!ApplyMapBit(work, p.Overlay, mapLoc, leaf, member: false, out _)
                || !work.Apply(new PageEdit(mapLoc.Page, new DataPageDeleteDelta(mapLoc.Row, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
            releasedAtClose.Add(leaf);
        }
        if (updatedParentTdef is not null && parentEntry is not null)
        {
            if (!work.Apply(new PageEdit((uint)parentEntry.Id, new WholePage(updatedParentTdef), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        if (updatedChildTdef is not null && childEntry is not null)
        {
            if (!work.Apply(new PageEdit((uint)childEntry.Id, new WholePage(updatedChildTdef), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        if (parentEntry is not null && !work.SetDateUpdate(this, parentEntry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        if (childEntry is not null && (parentEntry is null || childEntry.Id != parentEntry.Id)
            && !work.SetDateUpdate(this, childEntry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache, releasedAtClose);
    }

    /// <summary>
    /// Whether <paramref name="tableName"/> is the primary/parent table of any relationship in <c>MSysRelationships</c>
    /// (ACE refuses <c>DROP TABLE</c> with 3281 on the primary side while allowing foreign/child-side <c>DROP TABLE</c>:
    /// <c>r-def-cat-txn/cat-drop-table-in-relation</c>, <c>r-fix-cat-txn/cat-drop-table-in-relation</c>,
    /// <c>r-def-expr-sql/ddl-drop-and-missing-objects</c>).
    /// </summary>
    public bool IsTablePrimaryInRelationship(string tableName)
    {
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out _, _overlay) is not { } existingRels)
        {
            return true;
        }
        foreach (Relationship rel in existingRels)
        {
            if (CatalogRelationshipContext.NamesEqual(rel.Table, tableName))
            {
                return true;
            }
        }
        if (FindTable(tableName) is { } entry && Table(entry, out _) is { } table
            && table.LogicalIndexes.Any(li => li.IndexType == _d.IndexDescriptor.ForeignKeyType && li.RelatedTableType == ParentRelatedTableType))
        {
            return true;
        }
        return false;
    }

    private SchemaRefusal? PrepareCheckConstraintState(
        CatalogEntry entry,
        string constraintName,
        CheckConstraintExpression parsedExpr,
        bool isJet4Mdb,
        bool isExclusiveSession,
        PrivateOverlay? overlay,
        ulong extent,
        out int nextId,
        out IReadOnlyList<string> explicitNames,
        out PropertyMap[] newPropMaps,
        out bool updatesExistingLvProp,
        out bool hadExistingCheckConstraints,
        out bool reusedSharedLvProp)
    {
        nextId = int.MinValue;
        explicitNames = [];
        newPropMaps = [];
        updatesExistingLvProp = false;
        hadExistingCheckConstraints = false;
        reusedSharedLvProp = false;

        PrivateOverlay? effectiveOverlay = overlay ?? _overlay;
        var source = new PageSource(_cache, effectiveOverlay);
        if (CheckConstraintCatalog.Read(_cache, _d, _catalog, extent, out string? ccFailure, effectiveOverlay) is not { } existingChecks)
        {
            return new SchemaRefusal(null, ccFailure ?? "MSysObjects CHECK constraint catalog could not be read");
        }
        foreach (CheckConstraintCatalogEntry existing in existingChecks)
        {
            if (existing.NotAdmitted is not null)
            {
                return new SchemaRefusal(null, existing.NotAdmitted);
            }
        }

        TableDefinition objects = _catalog.ObjectTable;
        ColumnDescriptor idCol = objects.Columns[Ordinal(objects, "Id")];
        ColumnDescriptor parentCol = objects.Columns[Ordinal(objects, "ParentId")];
        ColumnDescriptor nameCol = objects.Columns[Ordinal(objects, "Name")];
        ColumnDescriptor lvPropCol = objects.Columns[Ordinal(objects, "LvProp")];

        int? maxNegativeId = null;
        List<TraversalFailure> objScanFailures = [];
        foreach (RowView row in RowResolver.Scan(source, _d, objects, extent, objScanFailures))
        {
            using (row)
            {
                NativeValue idVal = FieldDecoder.Read(row, objects, idCol, source, _d);
                if (idVal.Kind == NativeKind.Failed)
                {
                    return new SchemaRefusal(null, $"MSysObjects row {row.Root} Id: {idVal.Failure}");
                }
                if (idVal.Kind == NativeKind.Long)
                {
                    int id = (int)idVal.Integer;
                    if (id < 0 && (maxNegativeId is null || id > maxNegativeId.Value))
                    {
                        maxNegativeId = id;
                    }
                }
                NativeValue parentVal = FieldDecoder.Read(row, objects, parentCol, source, _d);
                if (parentVal.Kind == NativeKind.Failed)
                {
                    return new SchemaRefusal(null, $"MSysObjects row {row.Root} ParentId: {parentVal.Failure}");
                }
                if (parentVal.Kind == NativeKind.Long && (int)parentVal.Integer == CheckConstraintCatalog.RecordedParentId)
                {
                    NativeValue existingNameVal = FieldDecoder.Read(row, objects, nameCol, source, _d);
                    if (existingNameVal.Kind == NativeKind.Failed)
                    {
                        return new SchemaRefusal(null, $"MSysObjects row {row.Root} Name: {existingNameVal.Failure}");
                    }
                    if (existingNameVal.Kind == NativeKind.Text && existingNameVal.Text is { } existingName)
                    {
                        switch (FieldNameComparison.ConstraintNameLookupClashOf(existingName, constraintName, _sortOrder, out string? nameUndecided))
                        {
                            case FieldNameClash.Duplicate:
                                return new SchemaRefusal(null, $"CHECK constraint '{constraintName}' clashes with existing constraint '{existingName}' in MSysObjects (duplicate CHECK constraint refusal bytes are not recorded)");
                            case FieldNameClash.Undecided:
                                return new SchemaRefusal(null, nameUndecided);
                        }
                    }
                }
            }
        }
        if (objScanFailures.Count > 0)
        {
            return new SchemaRefusal(null, "MSysObjects scan: " + string.Join("; ", objScanFailures.Select(f => $"{f.At}: {f.Predicate}")));
        }
        if (maxNegativeId == -1)
        {
            return new SchemaRefusal(null, "MSysObjects negative Id range exhausted (0xFFFFFFFF)");
        }
        nextId = maxNegativeId is int maxNeg ? maxNeg + 1 : int.MinValue;

        // Inspect table's existing MSysObjects.LvProp (merge recorded ColumnValues/ObjectValues; refuse unrecorded shapes by name).
        if (!TryReadEditableObjectLvProp(
            entry.Root,
            $"table '{entry.Name}'",
            effectiveOverlay,
            allowChain: false,
            chainRefusalDetail: $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp has form Chain is not recorded (only Inline and SingleRow are recorded: evidence/r-q43-schema-lval-index/chk-lvprop-*)",
            out LongValuePlan? oldPlan,
            out PropertyBlob? decodedBlob,
            out _,
            out SchemaRefusal? lvRefusal))
        {
            return lvRefusal;
        }

        List<(string Name, string Expression)> pairs = [];
        List<string> names = [];
        List<PropertyMap> mergedMaps = [];
        int objectMapIndex = -1;
        int existingCheckPropIndex = -1;
        if (decodedBlob is not null)
        {
            HashSet<string> referencedNames = new(StringComparer.Ordinal);
            // Merge existing ColumnValues (Required, AllowZeroLength, ValidationRule/ValidationText) and ObjectValues
            // (ValidationRule, CheckConstraints) sections in stored order (evidence/r-q43-schema-lval-index/chk-lvprop-*).
            for (int i = 0; i < decodedBlob.Maps.Count; i++)
            {
                PropertyMap map = decodedBlob.Maps[i];
                if (map.Kind == PropertySectionKind.ColumnValues)
                {
                    if (objectMapIndex >= 0)
                    {
                        return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp places ColumnValues after ObjectValues is not recorded (evidence/r-q43-schema-lval-index/chk-lvprop-*)");
                    }
                    foreach (StoredProperty prop in map.Properties)
                    {
                        referencedNames.Add(prop.Name);
                    }
                    mergedMaps.Add(map);
                }
                else if (map.Kind == PropertySectionKind.ObjectValues)
                {
                    if (map.MapName.Length != 0 || objectMapIndex >= 0)
                    {
                        return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp holds multiple or named ObjectValues sections is not recorded");
                    }
                    objectMapIndex = mergedMaps.Count;
                    mergedMaps.Add(map);
                    for (int pi = 0; pi < map.Properties.Count; pi++)
                    {
                        StoredProperty prop = map.Properties[pi];
                        referencedNames.Add(prop.Name);
                        if (!string.Equals(prop.Name, "CheckConstraints", StringComparison.Ordinal))
                        {
                            if (isJet4Mdb)
                            {
                                return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on Jet 4 MDB table '{entry.Name}' whose MSysObjects.LvProp already holds ObjectValues property '{prop.Name}' is not recorded (only ACCDB is recorded: evidence/r-q43-schema-lval-index/chk-lvprop-table-valrule-accdb)");
                            }
                            continue;
                        }
                        if (existingCheckPropIndex >= 0 || prop.Flags != 0x01 || prop.NativeType != NativeTypes.Memo)
                        {
                            return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}': existing CheckConstraints property shape (flags 0x{prop.Flags:X2}, type 0x{prop.NativeType:X2}) is not recorded");
                        }
                        if (!CheckConstraintsPayload.TryDecode(prop.Payload, out List<(string Name, string Expression)> existingPairs, out string? pairsFail))
                        {
                            return new SchemaRefusal(null, $"table '{entry.Name}' existing CheckConstraints property: {pairsFail}");
                        }
                        foreach ((string existingPairName, _) in existingPairs)
                        {
                            switch (FieldNameComparison.ConstraintNameLookupClashOf(existingPairName, constraintName, _sortOrder, out string? pairUndecided))
                            {
                                case FieldNameClash.Duplicate:
                                    return new SchemaRefusal(null, $"CHECK constraint '{constraintName}' clashes with existing CheckConstraints entry '{existingPairName}'");
                                case FieldNameClash.Undecided:
                                    return new SchemaRefusal(null, pairUndecided);
                            }
                        }
                        pairs.AddRange(existingPairs);
                        existingCheckPropIndex = pi;
                        hadExistingCheckConstraints = true;
                    }
                }
                else
                {
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp holds section kind {map.Kind} is not recorded");
                }
            }
            foreach (string dictName in decodedBlob.Names)
            {
                if (!referencedNames.Contains(dictName))
                {
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK on table '{entry.Name}' whose MSysObjects.LvProp dictionary holds unreferenced name '{dictName}' is not recorded (evidence/r-q43-schema-lval-index/chk-lvprop-*)");
                }
            }
            names.AddRange(decodedBlob.Names);
        }

        if (!names.Contains("CheckConstraints", StringComparer.Ordinal))
        {
            names.Add("CheckConstraints");
        }
        pairs.Add((constraintName, parsedExpr.Expression));
        byte[] payloadBytes = CheckConstraintsPayload.Encode(pairs);
        var checkProp = new StoredProperty("CheckConstraints", 0x01, NativeTypes.Memo, payloadBytes);
        if (objectMapIndex >= 0)
        {
            List<StoredProperty> objProps = [.. mergedMaps[objectMapIndex].Properties];
            if (existingCheckPropIndex >= 0)
            {
                objProps[existingCheckPropIndex] = checkProp;
            }
            else
            {
                objProps.Add(checkProp);
            }
            mergedMaps[objectMapIndex] = new PropertyMap(PropertySectionKind.ObjectValues, "", objProps);
        }
        else
        {
            mergedMaps.Add(new PropertyMap(PropertySectionKind.ObjectValues, "", [checkProp]));
        }
        explicitNames = names;
        newPropMaps = [.. mergedMaps];
        byte[] newBlob = PropertyBlob.Encode(explicitNames, newPropMaps);
        if (newBlob.Length <= LongValuePlan.InlinePayloadMax)
        {
            return new SchemaRefusal(null, $"CheckConstraints property blob ({newBlob.Length} bytes) fits inline (<= {LongValuePlan.InlinePayloadMax}): inline CheckConstraints LvProp is not recorded");
        }
        if (newBlob.Length > LongValuePlan.SingleRowPayloadMax)
        {
            return new SchemaRefusal(null, $"CheckConstraints property blob ({newBlob.Length} bytes) exceeds single-row LVAL limit ({LongValuePlan.SingleRowPayloadMax}): chained MSysObjects.LvProp is not recorded");
        }

        if (objects.LongValueMaps.FirstOrDefault(m => m.PhysicalNumber == lvPropCol.PhysicalNumber) is not { } lvMaps)
        {
            return new SchemaRefusal(null, "MSysObjects TableDef names no long-value maps for LvProp");
        }
        if (oldPlan is null or { Form: LongValueForm.Inline })
        {
            IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, lvMaps.FreeMap, extent, out TraversalFailure? freeMapFailure);
            if (freePages is null)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp free map cannot be read: {freeMapFailure?.Predicate}");
            }
            if (freePages.Count > 1)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp free map already holds {freePages.Count} page(s) ({string.Join(", ", freePages)}): choosing among multiple shared MSysObjects.LvProp LVAL pages for ALTER TABLE ADD CONSTRAINT CHECK is not recorded (evidence/r-oledb-odbc/create-accdb, evidence/r-oledb-odbc/create-mdb record 1 free LVAL page)");
            }
            if (freePages.Count == 1)
            {
                // evidence/r-oledb-odbc/create-accdb (da5b2f3076.a1, page 46 row 6),
                // evidence/r-oledb-odbc/create-mdb (9313b42430.a1, page 23 row 6),
                // evidence/r-oledb-odbc/create-v2-accdb (551b9eab3f.a1, page 46 row 6),
                // evidence/r-oledb-odbc/create-v2-mdb (9cf03f6cfa.a1, page 23 row 6),
                // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 47 ACCDB,
                // 208 MDB: CDao2 has null LvProp and appends CheckConstraints onto shared LVAL page 48/25):
                // in a shared ADO session, when a table with null or Inline MSysObjects.LvProp appends CheckConstraints
                // and MSysObjects.LvProp FreeMap holds 1 existing LVAL page with room, ACE appends onto that shared LVAL
                // page without allocating a new page.
                if (isExclusiveSession)
                {
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT CHECK sharing MSysObjects.LvProp LVAL page {freePages[0]} in an exclusive session is not recorded (evidence/r-oledb-odbc/create-accdb, evidence/r-oledb-odbc/create-mdb record shared ADO sessions)");
                }
                uint sharedPage = freePages[0];
                byte[]? sharedCopy = PinCopy(source, sharedPage);
                if (sharedCopy is null)
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {sharedPage} could not be pinned");
                }
                if (!DataPages.IsLvalPage(sharedCopy, _d))
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp free-map page {sharedPage} is not an LVAL page");
                }
                int freeBytes = (int)_d.DataPage.FreeCount.Read(sharedCopy);
                int rowCount = (int)_d.DataPage.RowCount.Read(sharedCopy);
                if (freeBytes < newBlob.Length + _d.DataPage.SlotEntryBytes || rowCount >= _d.DataPage.WriterSlotLimit)
                {
                    return new SchemaRefusal(null, $"CheckConstraints property blob ({newBlob.Length} bytes) does not fit on shared MSysObjects.LvProp LVAL page {sharedPage} ({freeBytes} free bytes, {rowCount} slots): spilling CheckConstraints LvProp past a full shared LVAL page is not recorded");
                }
                if (!DataPages.TryAppendRow(sharedCopy, newBlob, _d, out _, out string? dryAppendFail, lval: true))
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp shared LVAL page {sharedPage} dry-run append: {dryAppendFail}");
                }
                int remainingFree = (int)_d.DataPage.FreeCount.Read(sharedCopy);
                if (remainingFree < LvalFreeMapStaysAtOrAbove)
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp shared LVAL page {sharedPage} would keep {remainingFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
                }
                reusedSharedLvProp = true;
            }
            else
            {
                int freeAfter = (_d.PageSize - _d.DataPage.SlotBase) - (newBlob.Length + _d.DataPage.SlotEntryBytes);
                if (freeAfter < LvalFreeMapStaysAtOrAbove)
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page for CheckConstraints would keep {freeAfter} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
                }
                byte[]? page1 = PinCopy(source, _d.Map.GlobalMapPage);
                if (page1 is null)
                {
                    return new SchemaRefusal(null, $"the global map page {_d.Map.GlobalMapPage} could not be pinned");
                }
                if (MapPages.InlinePages(page1, _d.Map.GlobalFreeSlot, _d, out string? globalFailure) is not { } globalFree || globalFree.Count < 1)
                {
                    return new SchemaRefusal(null, "the global map: " + (globalFailure ?? "no free page available for MSysObjects.LvProp"));
                }
                uint allocatedPage = globalFree[0];
                if (allocatedPage >= InlineMapPageLimit)
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp allocation reaches page {allocatedPage} (>= {InlineMapPageLimit}): MSysObjects.LvProp inline map only covers pages < {InlineMapPageLimit}");
                }
                byte[]? ownedMapPage = PinCopy(source, lvMaps.OwnedMap.Page);
                byte[]? freeMapPage = lvMaps.FreeMap.Page == lvMaps.OwnedMap.Page ? ownedMapPage : PinCopy(source, lvMaps.FreeMap.Page);
                if (ownedMapPage is null || freeMapPage is null)
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp map page {lvMaps.OwnedMap.Page}/{lvMaps.FreeMap.Page} could not be pinned");
                }
                if (!MapPages.TryInlineBit(ownedMapPage, lvMaps.OwnedMap.Row, allocatedPage, _d, out _, out _, out string? ownedFail))
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp owned inline map cannot address page {allocatedPage}: {ownedFail}");
                }
                if (!MapPages.TryInlineBit(freeMapPage, lvMaps.FreeMap.Row, allocatedPage, _d, out _, out _, out string? freeFail))
                {
                    return new SchemaRefusal(null, $"MSysObjects.LvProp free inline map cannot address page {allocatedPage}: {freeFail}");
                }
            }
        }
        else
        {
            updatesExistingLvProp = true;
            uint oldPage = oldPlan.First.Page;
            byte oldSlot = oldPlan.First.Row;
            byte[]? oldPageCopy = PinCopy(source, oldPage);
            if (oldPageCopy is null)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} could not be pinned");
            }
            int freeBytes = (int)_d.DataPage.FreeCount.Read(oldPageCopy);
            int rowCount = (int)_d.DataPage.RowCount.Read(oldPageCopy);
            if (freeBytes < newBlob.Length + _d.DataPage.SlotEntryBytes || rowCount >= _d.DataPage.WriterSlotLimit)
            {
                return new SchemaRefusal(null, $"CheckConstraints property blob ({newBlob.Length} bytes) does not fit on existing MSysObjects.LvProp LVAL page {oldPage} ({freeBytes} free bytes, {rowCount} slots): spilling CheckConstraints LvProp to a second LVAL page is not recorded");
            }
            if (!DataPages.TryAppendRow(oldPageCopy, newBlob, _d, out _, out string? dryAppendFail, lval: true)
                || !DataPages.TryDeleteSlot(oldPageCopy, oldSlot, _d, out dryAppendFail, lval: true))
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} dry-run update: {dryAppendFail}");
            }
            int compactedFree = (int)_d.DataPage.FreeCount.Read(oldPageCopy);
            if (compactedFree < LvalFreeMapStaysAtOrAbove)
            {
                return new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} would keep {compactedFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): leaving or uncertain MSysObjects.LvProp free map is not recorded");
            }
        }

        // ACE does not validate existing rows on ALTER TABLE ADD CONSTRAINT CHECK (r-q-cat-txn-lock/ii11-ado-check-constraint:
        // CK_V2 CHECK (V < 20) succeeds over existing V = 25, leaving the existing row stored and enforcing on later writes;
        // r-q34-ddl-sweep/alt-check-rows-accdb-ado and alt-check-rows-mdb-ado write the same catalog changes as empty tables).
        return null;
    }

    /// <summary>
    /// Encode a Latin-1 (<c>U+0001..U+00FF</c>) string as Jet 4 / ACE compressed UTF-16LE (<c>FF FE</c> followed by
    /// one byte per code unit) for Type 9 <c>MSysObjects.Database</c> and <c>Connect</c> inline Memo fields
    /// (evidence/r-q34-ddl-sweep/alt-check-empty-accdb-ado, alt-check-empty-mdb-ado, alt-check-rows-*, alt-check-two-*).
    /// Non-Latin-1 (&gt; U+00FF) or embedded NUL characters are refused by name.
    /// </summary>
    private static bool TryEncodeCompressedLatin1Text(string text, out byte[]? encoded, out string? failure)
    {
        encoded = null;
        failure = null;
        if (text.Length == 0)
        {
            failure = "empty compressed Memo text is not recorded";
            return false;
        }
        byte[] bytes = new byte[2 + text.Length];
        bytes[0] = 0xFF;
        bytes[1] = 0xFE;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\0' || ch > 0xFF)
            {
                failure = $"character U+{(int)ch:X4} at index {i} is outside the recorded compressed Latin-1 range (U+0001..U+00FF)";
                return false;
            }
            bytes[2 + i] = (byte)ch;
        }
        encoded = bytes;
        return true;
    }

    private CompiledChange CompileAddCheckConstraint(
        FileParticipant p,
        CatalogEntry entry,
        string constraintName,
        int nextId,
        byte[] databasePayload,
        byte[] connectPayload,
        IReadOnlyList<string> explicitNames,
        PropertyMap[] newPropMaps,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        out ulong extent,
        bool allowSharedLvalPage = false)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        // Update the table's MSysObjects row first (resizes/rewrites LvProp and DateUpdate) so the new Type 9 row
        // lands right below it on page 17, matching alt-check-empty-*, alt-check-two-accdb-ado, chk-lvprop-*,
        // evidence/r-oledb-odbc/create-accdb, evidence/r-oledb-odbc/create-mdb, evidence/r-oledb-odbc/create-v2-accdb,
        // and evidence/r-oledb-odbc/create-v2-mdb byte-for-byte.
        if (!ApplyObjectProperties(work, p.Overlay, allocator, entry.Root, newPropMaps, dateUpdateBits, releasedAtClose, explicitNames: explicitNames, allowSharedLvalPage: allowSharedLvalPage))
        {
            return work.NotWritten();
        }
        if (!InsertCheckConstraintObjectRow(work, p.Overlay, nextId, entry.Name, constraintName, databasePayload, connectPayload, dateCreateBits, dateUpdateBits))
        {
            return work.NotWritten();
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        return work.Change(_cache, releasedAtClose, consumedReservedPages: allocator.ConsumedReservedPages);
    }

    private bool InsertCheckConstraintObjectRow(
        Work work,
        PrivateOverlay overlay,
        int id,
        string tableName,
        string constraintName,
        byte[] databasePayload,
        byte[] connectPayload,
        ulong dateCreateBits,
        ulong dateUpdateBits)
    {
        TableDefinition objects = _catalog.ObjectTable;
        var encoded = new EncodedField[objects.Columns.Count];
        Array.Fill(encoded, EncodedField.Null);

        static byte[] U16(short v) { byte[] b = new byte[2]; BitConverter.TryWriteBytes(b, v); return b; }
        static byte[] U32(int v) { byte[] b = new byte[4]; BitConverter.TryWriteBytes(b, v); return b; }
        static byte[] U64(ulong v) { byte[] b = new byte[8]; BitConverter.TryWriteBytes(b, v); return b; }

        encoded[Ordinal(objects, "Id")] = EncodedField.OfBytes(U32(id));
        encoded[Ordinal(objects, "ParentId")] = EncodedField.OfBytes(U32(CheckConstraintCatalog.RecordedParentId));
        encoded[Ordinal(objects, "Name")] = EncodedField.OfBytes(System.Text.Encoding.Unicode.GetBytes(constraintName));
        encoded[Ordinal(objects, "Type")] = EncodedField.OfBytes(U16(CheckConstraintCatalog.ObjectType));
        encoded[Ordinal(objects, "DateCreate")] = EncodedField.OfBytes(U64(dateCreateBits));
        encoded[Ordinal(objects, "DateUpdate")] = EncodedField.OfBytes(U64(dateUpdateBits));
        encoded[Ordinal(objects, "Flags")] = EncodedField.OfBytes(U32(CheckConstraintCatalog.RecordedFlags));
        encoded[Ordinal(objects, "Database")] = EncodedField.OfBytes(LongValuePlan.EncodeInline(databasePayload));
        encoded[Ordinal(objects, "Connect")] = EncodedField.OfBytes(LongValuePlan.EncodeInline(connectPayload));
        encoded[Ordinal(objects, "ForeignName")] = EncodedField.OfBytes(System.Text.Encoding.Unicode.GetBytes(tableName + "\0"));

        if (!RowEncoder.TryEncode(objects, encoded, _d, out byte[]? rowBytes, out string? encodeFailure))
        {
            work.Fail($"MSysObjects Type 9 row '{constraintName}': {encodeFailure}");
            return false;
        }

        var source = new PageSource(_cache, overlay);
        IReadOnlyList<uint>? freePages = UsageMaps.Pages(source, _d, objects.FreeMap, _pageCount, out TraversalFailure? freeFailure);
        if (freePages is null || freePages.Count != 1)
        {
            work.Fail($"MSysObjects free map has {(freePages is null ? freeFailure?.Predicate ?? "error" : $"{freePages.Count} pages")}: inserting Type 9 row into multi-page MSysObjects is not recorded");
            return false;
        }
        uint dataPage = freePages[0];
        using PinLeaseResult dataPin = source.PinLease(dataPage);
        if (!dataPin.Succeeded)
        {
            work.Fail($"MSysObjects data page {dataPage} could not be pinned");
            return false;
        }
        byte[] dataCopy = dataPin.Bytes.ToArray();
        if (!DataPages.TryAppendRow(dataCopy, rowBytes!, _d, out byte expectedSlot, out string? appendFailure))
        {
            work.Fail($"MSysObjects data page {dataPage} cannot fit Type 9 row '{constraintName}': {appendFailure}");
            return false;
        }
        int remainingFree = (int)_d.DataPage.FreeCount.Read(dataCopy);
        if (remainingFree < LvalFreeMapStaysAtOrAbove)
        {
            work.Fail($"MSysObjects data page {dataPage} would keep {remainingFree} free bytes (< {LvalFreeMapStaysAtOrAbove}): MSysObjects FreeMap removal on CHECK insert is not recorded");
            return false;
        }
        if (!work.Apply(new PageEdit(dataPage, new DataPageAppendDelta(rowBytes!, expectedSlot, _d), PageRole.Data)))
        {
            return false;
        }
        RowId newRowId = new(dataPage, expectedSlot);

        int[] allPhys = [.. Enumerable.Range(0, objects.PhysicalIndexes.Count)];
        if (!work.Apply(new PageEdit(objects.FirstPage, new TableDefCountsDelta(1, autoNumberFloor: null, allPhys, _d), PageRole.Catalog)))
        {
            return false;
        }

        NativeValue[] indexedValues = new NativeValue[objects.Columns.Count];
        Array.Fill(indexedValues, NativeValue.Null);
        Set(objects, indexedValues, "Id", Long(id));
        Set(objects, indexedValues, "ParentId", Long(CheckConstraintCatalog.RecordedParentId));
        Set(objects, indexedValues, "Name", new NativeValue(NativeKind.Text) { Text = constraintName });

        foreach (PhysicalIndex pi in objects.PhysicalIndexes)
        {
            using PinLeaseResult idxPin = source.PinLease(pi.RootPage);
            if (!idxPin.Succeeded)
            {
                work.Fail($"MSysObjects index page {pi.RootPage} could not be pinned");
                return false;
            }
            if (_d.DataPage.Kind.Read(idxPin.Bytes) != _d.IndexPage.LeafKind)
            {
                work.Fail($"MSysObjects index {pi.Number} root page {pi.RootPage} is not a leaf: multi-level MSysObjects index insert on CHECK is not recorded");
                return false;
            }
            var keyCols = new ColumnDescriptor[pi.Columns.Count];
            var keyVals = new NativeValue[pi.Columns.Count];
            for (int i = 0; i < pi.Columns.Count; i++)
            {
                int colIndex = -1;
                for (int c = 0; c < objects.Columns.Count; c++)
                {
                    if (objects.Columns[c].PhysicalNumber == pi.Columns[i].PhysicalNumber)
                    {
                        colIndex = c;
                        break;
                    }
                }
                if (colIndex < 0)
                {
                    work.Fail($"MSysObjects index {pi.Number} column physical number {pi.Columns[i].PhysicalNumber} not found");
                    return false;
                }
                keyCols[i] = objects.Columns[colIndex];
                keyVals[i] = indexedValues[colIndex];
            }
            byte[]? key = IndexEntryInsert.EncodeKey(keyCols, pi.Columns, keyVals, out string? keyFailure);
            if (key is null)
            {
                work.Fail($"MSysObjects index {pi.Number} key for '{constraintName}': {keyFailure}");
                return false;
            }
            byte[] entryBytes = IndexEntryInsert.EncodeEntry(key, newRowId);
            byte[] leafCopy = idxPin.Bytes.ToArray();
            if (!IndexEntryInsert.TryApply(leafCopy, entryBytes, _d, out string? leafFailure))
            {
                work.Fail($"MSysObjects index {pi.Number} page {pi.RootPage} cannot fit entry for '{constraintName}': {leafFailure}");
                return false;
            }
            if (!work.Apply(new PageEdit(pi.RootPage, new IndexEntryInsert(entryBytes, _d), PageRole.Index)))
            {
                return false;
            }
        }
        return true;
    }

    private sealed record PreparedForeignKey(
        CatalogEntry? ParentEntry,
        TableDefinition? ParentTable,
        TableDefSpec? ParentSpec,
        LogicalIndex? ParentTargetLogical,
        IReadOnlyList<string> ChildFieldNames,
        IReadOnlyList<string> ParentFieldNames,
        int NextRelationshipObjectId,
        TableDefinition RelationshipsTable,
        TableDefSpec? ChildSpec,
        byte ChildMapSlot,
        byte[]? PopulatedChildLeafBytes,
        uint EntryCount,
        uint UniqueEntryCount,
        uint? SharedChildPhysicalNumber = null,
        bool IsSelfRef = false);

    private static uint LowestUnusedLogicalIndexId(IReadOnlyList<LogicalIndexSpec> logicals, uint? alsoUsed = null)
    {
        for (uint candidate = 0; candidate < 32; candidate++)
        {
            if (candidate == alsoUsed)
            {
                continue;
            }
            bool taken = false;
            for (int i = 0; i < logicals.Count; i++)
            {
                if (logicals[i].LogicalNumber == candidate)
                {
                    taken = true;
                    break;
                }
            }
            if (!taken)
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("Logical index count exceeds ACE limit 32.");
    }

    /// <summary>
    /// Pre-commit validation for attaching a FOREIGN KEY / DAO Relation (shared by <see cref="CreateTable"/> and
    /// <see cref="AddForeignKey"/>; evidence/r-q34-ddl-sweep/fk-*, alt-fk-*; evidence/r-q46-dao-ddl-multi/rel-*;
    /// evidence/r-q47-bigint-expr-edges/rel-*).
    /// </summary>
    private SchemaRefusal? PrepareForeignKeyState(
        string childTableName,
        TableDefinition? childTable,
        IReadOnlyList<(string Name, byte TypeCode, bool IsAutoNumber)> childColumns,
        NewForeignKey fk,
        bool isAlterTable,
        SchemaRoute route,
        out PreparedForeignKey? prepared,
        IReadOnlyList<NewIndex>? createTableIndexes = null,
        bool isAlterAddColumnInlineFk = false,
        TableDefSpec? childSpecOverride = null,
        int? overrideNextRelationshipId = null)
    {
        prepared = null;
        bool isDao = route == SchemaRoute.Dao;
        bool isJet4Mdb = IsJet4Mdb(PinCopy(0) ?? []);
        if (!isDao && (fk.Unique || fk.DontEnforce || (fk.OnUpdateCascade && route != SchemaRoute.Ado)))
        {
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' with UpdateCascade/Unique/DontEnforce on {route} route is not recorded (UpdateCascade is recorded on DAO and ADO; Unique/DontEnforce on DAO only)");
        }
        if (fk.DontEnforce && (fk.Unique || fk.OnUpdateCascade || fk.OnDeleteCascade))
        {
            return new SchemaRefusal(null, $"DAO Relation '{fk.Name}' combining dbRelationDontEnforce with Unique or Cascade attributes is not recorded");
        }
        if (fk.Unique && (fk.OnUpdateCascade || fk.OnDeleteCascade))
        {
            return new SchemaRefusal(null, $"DAO Relation '{fk.Name}' combining dbRelationUnique with Cascade attributes is not recorded");
        }
        if (fk.OnDeleteCascade && !isDao)
        {
            if (route != SchemaRoute.Ado)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' with ON DELETE CASCADE on {route} route is not written (DAO fails 3289 without writing; ADO is recorded in evidence/r-q34-ddl-sweep/fk-cascade-*-ado and evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb)");
            }
        }
        if (isAlterTable && route == SchemaRoute.Ado && (fk.Unique || fk.DontEnforce))
        {
            return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on ADO route with Unique/DontEnforce is not recorded");
        }
        if (!IsValidName(fk.Name))
        {
            return new SchemaRefusal(null, $"FOREIGN KEY constraint name '{fk.Name}' is invalid");
        }
        if (!SupportsLogicalIndexNameSortOrder())
        {
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders (FMT1-INDEX-ENUM)");
        }
        // evidence/r-q34-ddl-sweep, r-q59/r-q60, r-q104, and evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb}:
        // SQL & ADO support 1-3 non-cascading (or 1-2 cascading) column FKs in CREATE TABLE and ALTER TABLE; DAO Relations.Append supports 1-2 columns.
        int maxFkCols = isDao || fk.OnDeleteCascade || fk.OnUpdateCascade ? 2 : 3;
        if (fk.Fields.Count < 1 || fk.Fields.Count > maxFkCols)
        {
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' with {fk.Fields.Count} column(s){(fk.OnDeleteCascade || fk.OnUpdateCascade ? " and CASCADE" : "")} is not recorded on {route} route (1-{maxFkCols} columns are recorded)");
        }
        if (fk.ReferencedFields.Count != fk.Fields.Count)
        {
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' column count ({fk.Fields.Count}) does not match referenced column count ({fk.ReferencedFields.Count})");
        }
        bool isSelfRef = CatalogRelationshipContext.NamesEqual(childTableName, fk.ReferencedTable);
        if (!fk.DontEnforce
            && !CanCompareLogicalIndexName(fk.Name)
            && !(isDao && !isSelfRef && (CanCompareHyphenatedDaoFkNameAgainstExisting(fk.Name, childTable)
                || CanCompareBracedGuidDaoFkNameAgainstExisting(fk.Name, childTable, isJet4Mdb))))
        {
            return new SchemaRefusal(null, $"FOREIGN KEY name '{fk.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names (and recorded hyphenated or ACCDB General 1033/0 braced-GUID DAO relation names) under supported sort orders (FMT1-INDEX-ENUM Open)");
        }
        bool isRecordedAdoSelfRefCascade = isSelfRef
            && isAlterTable
            && route == SchemaRoute.Ado
            && fk.OnDeleteCascade
            && !fk.OnUpdateCascade
            && fk.Fields.Count == 1;
        // evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb (193db78bf7.a1 C_Self_Ado on ACCDB & Jet 4 MDB),
        // evidence/r-q128-ddl-targeted/fk-create-and-alter-ado-{accdb,mdb} (TFkSelf, TFkSelfDel):
        // ADO CREATE TABLE admits single-column named self-referencing Long FK (plain or ON DELETE CASCADE).
        bool isRecordedAdoCreateSelfRef = isSelfRef
            && !isAlterTable
            && route == SchemaRoute.Ado
            && !fk.IsGeneratedName
            && !fk.OnUpdateCascade
            && fk.Fields.Count == 1;
        if (isSelfRef && !isDao && route != SchemaRoute.Sql && !isRecordedAdoSelfRefCascade && !isRecordedAdoCreateSelfRef)
        {
            return new SchemaRefusal(null, $"self-referencing FOREIGN KEY '{fk.Name}' on table '{childTableName}' is not recorded on {route} route (evidence/r-q47, r-q77, r-q104, r-q107, r-q128-ddl-targeted)");
        }

        string[] childColNames = [.. childColumns.Select(c => c.Name)];
        List<string> canonicalChildCols = new(fk.Fields.Count);
        List<(string Name, byte TypeCode, bool IsAutoNumber)> matchedChildCols = new(fk.Fields.Count);
        foreach (string childCol in fk.Fields)
        {
            if (!TryMatchFieldName(childCol, canonicalChildCols, out int seenIdx, out string? dupUndecided))
            {
                return new SchemaRefusal(null, dupUndecided);
            }
            if (seenIdx >= 0)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' repeats child column '{childCol}'");
            }
            if (!TryMatchFieldName(childCol, childColNames, out int matchedIdx, out string? lookupUndecided) || matchedIdx < 0)
            {
                return new SchemaRefusal(null, lookupUndecided ?? $"FOREIGN KEY '{fk.Name}' names child column '{childCol}', which table '{childTableName}' does not have");
            }
            if (!isDao)
            {
                byte tc = childColumns[matchedIdx].TypeCode;
                // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb}:
                // non-self-ref SQL & ADO CREATE TABLE / ALTER TABLE FKs admit 1-3 non-cascading (or 1-2 cascading) columns
                // over Long, Text, DateTime, Currency, Double, Guid (plus existing 1-col ACCDB SQL ALTER TABLE Integer/Short).
                bool isRecordedTargetedFkType = !isSelfRef
                    && route is SchemaRoute.Sql or SchemaRoute.Ado
                    && !fk.Unique
                    && !fk.DontEnforce
                    && (fk.Fields.Count <= 2 || (!fk.OnDeleteCascade && !fk.OnUpdateCascade))
                    && (tc is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid
                        || (isAlterTable && route == SchemaRoute.Sql && fk.Fields.Count == 1 && !isJet4Mdb && tc == NativeTypes.Integer));
                if (childColumns[matchedIdx].IsAutoNumber
                    || (tc != NativeTypes.Long && !isRecordedTargetedFkType))
                {
                    return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on {(childColumns[matchedIdx].IsAutoNumber ? "Counter" : $"native type 0x{tc:X2}")} column '{childColumns[matchedIdx].Name}' on {route} route is not recorded (evidence/r-q34-ddl-sweep, r-q81, r-q100, r-q104, r-q128-ddl-targeted)");
                }
            }
            canonicalChildCols.Add(childColumns[matchedIdx].Name);
            matchedChildCols.Add(childColumns[matchedIdx]);
        }

        CatalogEntry? parentEntry = null;
        TableDefinition? parentTable = null;
        if (!(isSelfRef && childTable is null))
        {
            if (FindTable(fk.ReferencedTable) is not { } foundParentEntry)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' references table '{fk.ReferencedTable}', which the catalog does not list");
            }
            if (Table(foundParentEntry, out string? parentFailure) is not { } foundParentTable)
            {
                return new SchemaRefusal(null, parentFailure);
            }
            parentEntry = foundParentEntry;
            parentTable = foundParentTable;
        }

        if (SystemTable("MSysRelationships", out string? relTableFailure) is not { } relationshipsTable)
        {
            return new SchemaRefusal(null, relTableFailure);
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is null)
        {
            return new SchemaRefusal(null, acesFailure);
        }
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out string? relReadFailure, _overlay) is not { } existingRelationships)
        {
            return new SchemaRefusal(null, $"MSysRelationships could not be read: {relReadFailure}");
        }
        foreach (Relationship rel in existingRelationships)
        {
            switch (FieldNameComparison.ConstraintNameLookupClashOf(rel.Name, fk.Name, _sortOrder, out string? relNameUndecided))
            {
                case FieldNameClash.Duplicate:
                    return isDao
                        ? new SchemaRefusal(3012, null)
                        : new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' clashes with existing relationship '{rel.Name}' in MSysRelationships");
                case FieldNameClash.Undecided:
                    return new SchemaRefusal(null, relNameUndecided);
            }
        }

        TableDefinition objects = _catalog.ObjectTable;
        ColumnDescriptor idCol = objects.Columns[Ordinal(objects, "Id")];
        ColumnDescriptor parentCol = objects.Columns[Ordinal(objects, "ParentId")];
        ColumnDescriptor nameCol = objects.Columns[Ordinal(objects, "Name")];
        ColumnDescriptor typeCol = objects.Columns[Ordinal(objects, "Type")];
        bool foundRelationshipsContainer = false;
        int? maxNegativeId = null;
        List<TraversalFailure> objScanFailures = [];
        var objSource = new PageSource(_cache, _overlay);
        foreach (RowView row in RowResolver.Scan(objSource, _d, objects, _pageCount, objScanFailures))
        {
            using (row)
            {
                NativeValue idVal = FieldDecoder.Read(row, objects, idCol, objSource, _d);
                if (idVal.Kind == NativeKind.Failed)
                {
                    return new SchemaRefusal(null, $"MSysObjects row {row.Root} Id: {idVal.Failure}");
                }
                if (idVal.Kind == NativeKind.Long)
                {
                    int id = (int)idVal.Integer;
                    if (id == RelationshipsContainerId)
                    {
                        NativeValue typeVal = FieldDecoder.Read(row, objects, typeCol, objSource, _d);
                        if (typeVal.Kind == NativeKind.Integer && typeVal.Integer == 3)
                        {
                            foundRelationshipsContainer = true;
                        }
                    }
                    if (id < 0 && (maxNegativeId is null || id > maxNegativeId.Value))
                    {
                        maxNegativeId = id;
                    }
                }
                NativeValue parentVal = FieldDecoder.Read(row, objects, parentCol, objSource, _d);
                if (parentVal.Kind == NativeKind.Failed)
                {
                    return new SchemaRefusal(null, $"MSysObjects row {row.Root} ParentId: {parentVal.Failure}");
                }
                if (parentVal.Kind == NativeKind.Long && (int)parentVal.Integer == RelationshipsContainerId)
                {
                    NativeValue existingNameVal = FieldDecoder.Read(row, objects, nameCol, objSource, _d);
                    if (existingNameVal.Kind == NativeKind.Failed)
                    {
                        return new SchemaRefusal(null, $"MSysObjects row {row.Root} Name: {existingNameVal.Failure}");
                    }
                    if (existingNameVal.Kind == NativeKind.Text && existingNameVal.Text is { } existingName)
                    {
                        switch (FieldNameComparison.ConstraintNameLookupClashOf(existingName, fk.Name, _sortOrder, out string? nameUndecided))
                        {
                            case FieldNameClash.Duplicate:
                                return isDao
                                    ? new SchemaRefusal(3012, null)
                                    : new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' clashes with existing object '{existingName}' in MSysObjects under Relationships container");
                            case FieldNameClash.Undecided:
                                return new SchemaRefusal(null, nameUndecided);
                        }
                    }
                }
            }
        }
        if (objScanFailures.Count > 0)
        {
            return new SchemaRefusal(null, "MSysObjects scan: " + string.Join("; ", objScanFailures.Select(f => $"{f.At}: {f.Predicate}")));
        }
        if (!foundRelationshipsContainer)
        {
            return new SchemaRefusal(null, "MSysObjects has no Relationships container (Id 0x0F000003, Type 3)");
        }
        if (maxNegativeId == -1)
        {
            return new SchemaRefusal(null, "MSysObjects negative Id range exhausted (0xFFFFFFFF)");
        }
        // evidence/r-q47-bigint-expr-edges/rel-multi-parent-accdb, rel-multi-parent-mdb,
        // evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb, r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-mdb:
        // MSysObjects Type 8 negative IDs step from 0x80000000 by maxNegativeId + 1 while any negative row exists.
        // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1,
        // seq 168 c2Keys.Delete("FK_Child2_Parent") -> seq 187 cKeys.Append(FK_ChildT_Parent), final page 17 slot 22
        // & page 8 offset 0x01E0): on ACCDB, when all negative-Id rows have been deleted (maxNegativeId is null) even
        // though MSysRelationships already owns a data page, ACE 16 reuses 0x80000000 (int.MinValue). Jet 4 MDB has
        // no retained record for sole-relation deletion + reuse and stays refused by name.
        if (isJet4Mdb
            && maxNegativeId is null
            && PinCopy(relationshipsTable.OwnedMap.Page) is { } relOwnedMapPage
            && MapPages.InlinePages(relOwnedMapPage, relationshipsTable.OwnedMap.Row, _d, out _) is { Count: > 0 })
        {
            return new SchemaRefusal(null, "adding a FOREIGN KEY / Relation on Jet 4 MDB after deleting the sole/highest Relation (negative MSysObjects.Id reuse after deletion is recorded on ACCDB only: evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb)");
        }
        int nextId = overrideNextRelationshipId ?? (maxNegativeId is int maxNeg ? maxNeg + 1 : int.MinValue);

        if (isSelfRef && childTable is null)
        {
            NewIndex? createPk = createTableIndexes?.FirstOrDefault(static ix => ix.PrimaryKey);
            if (createPk is null || createPk.Fields.Count != fk.ReferencedFields.Count)
            {
                return new SchemaRefusal(null, $"self-referencing CREATE TABLE FOREIGN KEY '{fk.Name}' on '{childTableName}' requires a matching PRIMARY KEY");
            }
            int initialIndexCount = createTableIndexes!.Count;
            if (initialIndexCount + 2 > 32)
            {
                return new SchemaRefusal(null, $"table '{childTableName}' logical index count exceeds ACE limit 32");
            }
            List<string> selfParentCols = new(createPk.Fields.Count);
            for (int i = 0; i < fk.ReferencedFields.Count; i++)
            {
                FieldNameClash clash = FieldNameLookupClashOf(createPk.Fields[i], fk.ReferencedFields[i], _sortOrder, out string? refUndecided);
                if (clash == FieldNameClash.Undecided)
                {
                    return new SchemaRefusal(null, refUndecided);
                }
                if (clash != FieldNameClash.Duplicate)
                {
                    return new SchemaRefusal(null, $"self-referencing FOREIGN KEY '{fk.Name}' references ({string.Join(", ", fk.ReferencedFields)}), which does not match PRIMARY KEY '{createPk.Name}'");
                }
                if (!TryMatchFieldName(createPk.Fields[i], childColNames, out int pColIdx, out string? pLookupUndecided) || pColIdx < 0)
                {
                    return new SchemaRefusal(null, pLookupUndecided ?? $"PRIMARY KEY column '{createPk.Fields[i]}' not found on '{childTableName}'");
                }
                if (childColumns[pColIdx].TypeCode != NativeTypes.Long)
                {
                    return new SchemaRefusal(null, $"self-referencing FOREIGN KEY '{fk.Name}' on column '{childColumns[pColIdx].Name}' of native type 0x{childColumns[pColIdx].TypeCode:X2} is not recorded");
                }
                selfParentCols.Add(childColumns[pColIdx].Name);
            }
            foreach (string childCol in canonicalChildCols)
            {
                foreach (string pkField in createPk.Fields)
                {
                    if (FieldNameLookupClashOf(childCol, pkField, _sortOrder, out string? pkOverlapUndecided) == FieldNameClash.Undecided)
                    {
                        return new SchemaRefusal(null, pkOverlapUndecided);
                    }
                    if (FieldNameLookupClashOf(childCol, pkField, _sortOrder, out _) == FieldNameClash.Duplicate)
                    {
                        return new SchemaRefusal(null, $"self-referencing 1-to-1 FOREIGN KEY '{fk.Name}' overlapping PRIMARY KEY '{createPk.Name}' in CREATE TABLE is not recorded");
                    }
                }
            }
            prepared = new PreparedForeignKey(
                ParentEntry: null,
                ParentTable: null,
                ParentSpec: null,
                ParentTargetLogical: null,
                canonicalChildCols,
                selfParentCols,
                nextId,
                relationshipsTable,
                ChildSpec: null,
                ChildMapSlot: 0,
                PopulatedChildLeafBytes: null,
                EntryCount: 0,
                UniqueEntryCount: 0,
                SharedChildPhysicalNumber: null,
                IsSelfRef: true);
            return null;
        }

        CatalogEntry resolvedParentEntry = parentEntry!;
        TableDefinition resolvedParentTable = parentTable!;

        // dbRelationDontEnforce (2): writes only MSysObjects Type 8 + 2 MSysACEs + MSysRelationships (grbit=2),
        // leaving parent & child TDEFs and DateUpdate 0 bytes changed and bypassing 3368/3201 (rel-noenforce-*, rel-mismatch-3368-*).
        if (fk.DontEnforce)
        {
            if (fk.Fields.Count > 1)
            {
                return new SchemaRefusal(null, $"compound ({fk.Fields.Count}-column) DAO Relation '{fk.Name}' with dbRelationDontEnforce is not recorded");
            }
            if (IsJet4Mdb(PinCopy(0) ?? []) && relationshipsTable.RowCount > 0)
            {
                return new SchemaRefusal(null, $"Jet 4 MDB DAO Relation '{fk.Name}' with dbRelationDontEnforce when MSysRelationships is already non-empty is not recorded (evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-mdb records empty MSysRelationships; non-empty ACCDB is recorded in r-cat-1b/create-rel)");
            }
            string[] parentColNames = [.. resolvedParentTable.Columns.Select(c => c.Name)];
            List<string> canonicalDontEnforceParentCols = new(fk.ReferencedFields.Count);
            foreach (string refField in fk.ReferencedFields)
            {
                if (!TryMatchFieldName(refField, parentColNames, out int pIdx, out string? pUndecided) || pIdx < 0)
                {
                    return new SchemaRefusal(null, pUndecided ?? $"DAO Relation '{fk.Name}' names parent column '{refField}', which table '{resolvedParentEntry.Name}' does not have");
                }
                canonicalDontEnforceParentCols.Add(resolvedParentTable.Columns[pIdx].Name);
            }
            prepared = new PreparedForeignKey(
                resolvedParentEntry,
                resolvedParentTable,
                ParentSpec: null,
                ParentTargetLogical: null,
                canonicalChildCols,
                canonicalDontEnforceParentCols,
                nextId,
                relationshipsTable,
                ChildSpec: null,
                ChildMapSlot: 0,
                PopulatedChildLeafBytes: null,
                EntryCount: 0,
                UniqueEntryCount: 0,
                SharedChildPhysicalNumber: null,
                IsSelfRef: isSelfRef);
            return null;
        }

        if (TableDefEncoder.SpecOf(resolvedParentTable, out string? parentSpecFailure) is not { } parentSpec)
        {
            return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' TableDef: {parentSpecFailure}");
        }
        if (PinCopy(resolvedParentTable.FirstPage) is not { } parentStored || !LiveTableDefMatchesStored(parentStored, parentSpec))
        {
            return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' TableDef page {resolvedParentTable.FirstPage} holds bytes its re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)");
        }
        int parentExtraLogicals = isSelfRef ? 2 : 1;
        if (resolvedParentTable.LogicalIndexes.Count + parentExtraLogicals > 32)
        {
            return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' already has {resolvedParentTable.LogicalIndexes.Count} logical indexes (ACE limit 32)");
        }
        int parentIdxCount = resolvedParentTable.LogicalIndexes.Count;
        for (int i = 0; i < parentIdxCount; i++)
        {
            LogicalIndex li = resolvedParentTable.LogicalIndexes[i];
            if (!CanCompareLogicalIndexName(li.Name) && !li.Name.StartsWith(".r", StringComparison.Ordinal))
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' logical index '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders");
            }
            if (i > 0 && CompareLogicalIndexNames(resolvedParentTable.LogicalIndexes[i - 1].Name, li.Name) >= 0)
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' logical indexes '{resolvedParentTable.LogicalIndexes[i - 1].Name}' and '{li.Name}' are not in expected logical index name order");
            }
        }

        // Match parent target index: PRIMARY KEY or ascending non-PK UNIQUE index
        // (evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-*: DAO UX_P_S on P.S TEXT(10);
        // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb;
        // evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb;
        // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb}: 1-3 col SQL & ADO CREATE/ALTER FKs targeting non-PK UNIQUE indexes over Long/Text/DateTime/Currency/Double/Guid).
        bool allowSqlAdoUniqueTarget = !isDao
            && !isSelfRef
            && route is SchemaRoute.Sql or SchemaRoute.Ado
            && fk.Fields.Count is >= 1 and <= 3
            && matchedChildCols.All(static c => c.TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid);
        LogicalIndex? parentTargetLogical = null;
        PhysicalIndex? parentTargetPhys = null;
        LogicalIndex? matchedDescendingParentIndex = null;
        List<ColumnDescriptor> matchedParentCols = [];
        foreach (LogicalIndex li in resolvedParentTable.LogicalIndexes)
        {
            bool isPk = li.IndexType == _d.IndexDescriptor.PrimaryKeyType;
            if (!isPk && ((!isDao && !allowSqlAdoUniqueTarget) || li.IndexType != 0))
            {
                continue;
            }
            if (resolvedParentTable.PhysicalOf(li) is not { } phys)
            {
                continue;
            }
            if (!isPk && (phys.Flags & UniqueIndexFlag) == 0)
            {
                continue;
            }
            if (phys.Columns.Count != fk.ReferencedFields.Count)
            {
                continue;
            }
            bool allMatch = true;
            bool anyDescending = false;
            List<ColumnDescriptor> cols = new(fk.ReferencedFields.Count);
            for (int i = 0; i < fk.ReferencedFields.Count; i++)
            {
                IndexColumn ic = phys.Columns[i];
                if (!ic.Ascending)
                {
                    anyDescending = true;
                }
                ColumnDescriptor? pc = resolvedParentTable.Columns.FirstOrDefault(c => c.PhysicalNumber == ic.PhysicalNumber);
                if (pc is null)
                {
                    allMatch = false;
                    break;
                }
                FieldNameClash clash = FieldNameLookupClashOf(pc.Name, fk.ReferencedFields[i], _sortOrder, out string? refUndecided);
                if (clash == FieldNameClash.Undecided)
                {
                    return new SchemaRefusal(null, refUndecided);
                }
                if (clash != FieldNameClash.Duplicate)
                {
                    allMatch = false;
                    break;
                }
                cols.Add(pc);
            }
            if (allMatch)
            {
                if (anyDescending)
                {
                    matchedDescendingParentIndex ??= li;
                    continue;
                }
                parentTargetLogical = li;
                parentTargetPhys = phys;
                matchedParentCols = cols;
                if (isPk)
                {
                    break;
                }
            }
        }
        if (parentTargetLogical is null || parentTargetPhys is null)
        {
            if (matchedDescendingParentIndex is not null)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' references descending unique index '{matchedDescendingParentIndex.Name}' on parent table '{resolvedParentEntry.Name}', which is not recorded");
            }
            if (isDao)
            {
                string[] parentColNames = [.. resolvedParentTable.Columns.Select(c => c.Name)];
                bool allParentColsExist = true;
                foreach (string refField in fk.ReferencedFields)
                {
                    if (!TryMatchFieldName(refField, parentColNames, out int pIdx, out string? pLookupUndecided))
                    {
                        return new SchemaRefusal(null, pLookupUndecided);
                    }
                    if (pIdx < 0)
                    {
                        allParentColsExist = false;
                        break;
                    }
                }
                if (allParentColsExist)
                {
                    // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1
                    // calls 186 & 348, R_MismatchCnt: P_Comp(A, B) PK referenced by 1 field A): DAO fails 3609.
                    return new SchemaRefusal(3609, null);
                }
            }
            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' references parent table '{resolvedParentEntry.Name}' ({string.Join(", ", fk.ReferencedFields)}), which has no matching {(isDao || allowSqlAdoUniqueTarget ? "PRIMARY KEY or UNIQUE" : "PRIMARY KEY")} index");
        }

        List<string> canonicalParentCols = new(matchedParentCols.Count);
        for (int i = 0; i < matchedParentCols.Count; i++)
        {
            ColumnDescriptor pCol = matchedParentCols[i];
            (string Name, byte TypeCode, bool IsAutoNumber) cCol = matchedChildCols[i];
            if (pCol.TypeCode != cCol.TypeCode)
            {
                if (isDao)
                {
                    // evidence/r-q47-bigint-expr-edges/rel-mismatch-3368-accdb, rel-mismatch-3368-mdb;
                    // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1):
                    // enforced cross-type mismatch (Long->Text/Short/Double/GUID/Byte, Counter->Short, Short->Long/Byte) fails 3368.
                    return new SchemaRefusal(3368, null);
                }
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' parent column '{pCol.Name}' (0x{pCol.TypeCode:X2}) does not match child column '{cCol.Name}' (0x{cCol.TypeCode:X2})");
            }
            bool isRecordedNonDaoFkType = !isDao
                && (pCol.TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid
                    || (isAlterTable && !isJet4Mdb && route == SchemaRoute.Sql && fk.Fields.Count == 1 && pCol.TypeCode == NativeTypes.Integer));
            // evidence/r-q128-ddl-targeted/drop-cross-route-dao-api-{accdb,mdb} (FK_DaoCreated_Date: Parent(AltDate) -> ChildEmpty(PDate)):
            // DAO Relations.Append also admits 1-col empty plain DateTime relations on ACCDB & Jet 4 MDB.
            bool isRecordedDaoType = isDao && pCol.TypeCode is NativeTypes.Long or NativeTypes.Integer or NativeTypes.Text or NativeTypes.Guid or NativeTypes.DateTime;
            if (!isRecordedNonDaoFkType && !isRecordedDaoType)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on column '{pCol.Name}' of native type 0x{pCol.TypeCode:X2} is not recorded");
            }
            if (cCol.IsAutoNumber)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' on Counter child column '{cCol.Name}' is not recorded");
            }
            if (isDao && fk.Fields.Count > 1)
            {
                if (fk.Fields.Count != 2 || IsJet4Mdb(PinCopy(0) ?? []) || fk.Unique || fk.OnUpdateCascade || fk.OnDeleteCascade || isSelfRef || pCol.TypeCode != NativeTypes.Long)
                {
                    return new SchemaRefusal(null, $"compound ({fk.Fields.Count}-column) DAO Relation '{fk.Name}' with non-plain options, non-Long column, self-ref, or on Jet 4 MDB is not recorded (only plain 2-column Long ACCDB is recorded in evidence/r-q46-dao-ddl-multi/rel-compound-accdb and r-cat-1b/create-rel)");
                }
            }
            if (isDao && pCol.TypeCode is NativeTypes.Text or NativeTypes.Integer or NativeTypes.Guid or NativeTypes.DateTime)
            {
                if (fk.Fields.Count != 1 || fk.Unique || fk.OnUpdateCascade || fk.OnDeleteCascade || isSelfRef || (childTable is not null && childTable.RowCount > 0))
                {
                    return new SchemaRefusal(null, $"DAO Relation '{fk.Name}' on native type 0x{pCol.TypeCode:X2} with populated child table, cascades, Unique, self-ref, or compound columns is not recorded (evidence/r-q47, r-q97, r-q128-ddl-targeted record empty plain 1-col Integer/Text/Guid/DateTime only)");
                }
            }
            canonicalParentCols.Add(pCol.Name);
        }

        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        byte updateAction = fk.OnUpdateCascade ? ForeignKeyUpdateActionCascade : ForeignKeyUpdateActionNone;
        byte deleteAction = fk.OnDeleteCascade ? ForeignKeyDeleteActionCascade : ForeignKeyDeleteActionNone;
        if (!isSelfRef)
        {
            uint previewParentLogicalId = LowestUnusedLogicalIndexId(parentSpec.LogicalIndexes);
            if (previewParentLogicalId >= 32)
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' logical index id {previewParentLogicalId} exceeds ACE 32-index limit ('.rA'..'.rPB')");
            }
            TableDefSpec sizedParentSpec = WithParentRelationshipIndex(
                parentSpec,
                ParentRelationshipIndexName(previewParentLogicalId),
                previewParentLogicalId,
                (uint)parentTargetLogical.PhysicalNumber,
                childFkLogicalNumber: 0,
                childTdefPage: 0,
                updateAction,
                deleteAction);
            int parentEncodedLen = EncodedTableDefLength(sizedParentSpec);
            if (parentEncodedLen > maxSinglePage)
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' TableDef with '{ParentRelationshipIndexName(previewParentLogicalId)}' needs {parentEncodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
            }
        }

        TableDefSpec? childSpec = null;
        byte childMapSlot = 0;
        byte[]? populatedLeafBytes = null;
        uint entryCount = 0;
        uint uniqueEntryCount = 0;
        uint? sharedChildPhysicalNumber = null;
        if (childTable is not null)
        {
            if (fk.Unique && childTable.RowCount > 0)
            {
                return new SchemaRefusal(null, $"DAO Relation '{fk.Name}' with dbRelationUnique on populated child table '{childTableName}' is not recorded (qualified.md r-q47 Open)");
            }
            if (isSelfRef && childTable.RowCount > 0
                && (!isDao || fk.Unique || fk.OnUpdateCascade || fk.Fields.Count != 1 || matchedChildCols[0].TypeCode != NativeTypes.Long))
            {
                return new SchemaRefusal(null, $"self-referencing DAO Relation '{fk.Name}' on populated table '{childTableName}' is not recorded (evidence/r-q47-bigint-expr-edges/rel-selfref-unique-* records empty Node; r-def-cat-txn/cat-rel-self-reference-* records populated 1-col Long plain/delete-cascade)");
            }

            if (!isDao)
            {
                // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1),
                // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb,
                // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb} (ChildPop & ChildOrphan):
                // SQL & ADO ALTER TABLE ADD CONSTRAINT FOREIGN KEY on populated child tables is recorded across
                // 1-3 columns of Long, Text, DateTime, Currency, Double, Guid (Short/Integer remains empty-only).
                bool isUnrecordedPopulatedAlterType = isAlterTable
                    && matchedChildCols.Any(static c => c.TypeCode is not (NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid));
                if (isUnrecordedPopulatedAlterType && childTable.RowCount > 0)
                {
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on populated child table '{childTableName}' ({route} route / native type 0x{matchedChildCols[0].TypeCode:X2}) is not recorded");
                }
                // evidence/r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-accdb, r-q54-excl-ddl-ix-cmd/second-fk-negid-and-lvalchild-mdb (after-fk4-alter-lval-dao),
                // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 121-137),
                // evidence/r-q83-ready-gate/alter-table-add-fk-with-secondary-index-accdb (e0bf968b4d.a1 after-add-fk-main page 46, after-add-fk-main2 page 52),
                // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 153-154, 314-315):
                // child table must hold exactly one single-column PRIMARY KEY plus any FK indexes, and on ACCDB & Jet 4 MDB SQL
                // ALTER TABLE single-column plain Long FK may also hold non-FK secondary indexes (sharing an existing
                // 0x80 ascending physical index on the FK column, or allocating a new 0x80 physical index when none matches).
                bool allowSqlSecondaryIndexes = isAlterTable
                    && route == SchemaRoute.Sql
                    && !isSelfRef
                    && !fk.Unique
                    && !fk.OnUpdateCascade
                    && !fk.OnDeleteCascade
                    && fk.Fields.Count == 1
                    && matchedChildCols[0].TypeCode == NativeTypes.Long;
                int pkCount = 0;
                ColumnDescriptor? pkCol = null;
                bool hasSqlSecondaryIndex = false;
                foreach (LogicalIndex li in childTable.LogicalIndexes)
                {
                    if (li.IndexType == _d.IndexDescriptor.PrimaryKeyType
                        && childTable.PhysicalOf(li) is { } pkPhys
                        && pkPhys.Columns.Count == 1)
                    {
                        pkCount++;
                        pkCol = childTable.Columns.FirstOrDefault(col => col.PhysicalNumber == pkPhys.Columns[0].PhysicalNumber);
                    }
                    else if (li.IndexType == 0 && allowSqlSecondaryIndexes)
                    {
                        if (childTable.PhysicalOf(li) is not { } secPhys)
                        {
                            return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on child table '{childTableName}': secondary index '{li.Name}' has no physical index");
                        }
                        if (secPhys.Columns.Count != 1)
                        {
                            return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on child table '{childTableName}' with multi-column secondary index '{li.Name}' is not recorded (evidence/r-q83-ready-gate/alter-table-add-fk-with-secondary-index-accdb records single-column secondary indexes)");
                        }
                        ColumnDescriptor? secCol = childTable.Columns.FirstOrDefault(c => c.PhysicalNumber == secPhys.Columns[0].PhysicalNumber);
                        if (secPhys.ExtendedFlags != 0 || secCol?.TypeCode == NativeTypes.Complex)
                        {
                            return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on child table '{childTableName}' with internal complex secondary index '{li.Name}' (extFlags 0x{secPhys.ExtendedFlags:X2}) is not recorded (evidence/r-q83-ready-gate/alter-table-add-fk-with-secondary-index-accdb records ordinary scalar secondary indexes only)");
                        }
                        hasSqlSecondaryIndex = true;
                        bool sameColumns = secCol is not null && string.Equals(secCol.Name, canonicalChildCols[0], StringComparison.Ordinal);
                        if (sameColumns)
                        {
                            if (isJet4Mdb)
                            {
                                return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on Jet 4 MDB child table '{childTableName}' sharing secondary index '{li.Name}' on FK column is not recorded (evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb records disjoint secondary indexes on Jet 4 MDB only)");
                            }
                            if (secPhys.Flags != PlainIndexFlags || !secPhys.Columns[0].Ascending)
                            {
                                return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on child table '{childTableName}' sharing non-plain secondary index '{li.Name}' (flags 0x{secPhys.Flags:X2}) on FK column is not recorded (evidence/r-q83-ready-gate/alter-table-add-fk-with-secondary-index-accdb records sharing a 0x80 ascending secondary index only)");
                            }
                            if (sharedChildPhysicalNumber is not null && sharedChildPhysicalNumber != (uint)secPhys.Number)
                            {
                                return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on child table '{childTableName}' with multiple distinct 0x80 physical secondary indexes ({sharedChildPhysicalNumber}, {secPhys.Number}) on '{canonicalChildCols[0]}' is not recorded");
                            }
                            sharedChildPhysicalNumber ??= (uint)secPhys.Number;
                        }
                    }
                    else if (li.IndexType != _d.IndexDescriptor.ForeignKeyType)
                    {
                        return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on child table '{childTableName}' with non-FK secondary index '{li.Name}' is not recorded");
                    }
                }
                if (pkCount != 1 && !(isAlterAddColumnInlineFk && pkCount == 0))
                {
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fk.Name}' on child table '{childTableName}' without a single-column PRIMARY KEY is not recorded");
                }
                if ((isSelfRef || isUnrecordedPopulatedAlterType || (isAlterTable && matchedChildCols.Any(static c => c.TypeCode != NativeTypes.Long)) || (isAlterTable && route == SchemaRoute.Ado) || hasSqlSecondaryIndex) && pkCol is not null && canonicalChildCols.Any(c => FieldNameLookupClashOf(c, pkCol.Name, _sortOrder, out _) == FieldNameClash.Duplicate))
                {
                    return new SchemaRefusal(null, $"{(isSelfRef ? "self-referencing " : "")}1-to-1 FOREIGN KEY '{fk.Name}' overlapping PRIMARY KEY on '{childTableName}' is not recorded");
                }
                if (childTable.LogicalIndexes.Count + 1 > 32)
                {
                    return new SchemaRefusal(null, $"child table '{childTableName}' already has {childTable.LogicalIndexes.Count} logical indexes (ACE limit 32)");
                }
                for (int i = 0; i < childTable.LogicalIndexes.Count; i++)
                {
                    LogicalIndex li = childTable.LogicalIndexes[i];
                    if (!CanCompareLogicalIndexName(li.Name) && !li.Name.StartsWith(".r", StringComparison.Ordinal))
                    {
                        return new SchemaRefusal(null, $"child table '{childTableName}' logical index '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders");
                    }
                    if (i > 0 && CompareLogicalIndexNames(childTable.LogicalIndexes[i - 1].Name, li.Name) >= 0)
                    {
                        return new SchemaRefusal(null, $"child table '{childTableName}' logical indexes '{childTable.LogicalIndexes[i - 1].Name}' and '{li.Name}' are not in expected logical index name order");
                    }
                    switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, fk.Name, _sortOrder, out string? clashUndecided))
                    {
                        case FieldNameClash.Duplicate:
                            return new SchemaRefusal(null, $"FOREIGN KEY '{fk.Name}' clashes with existing logical index '{li.Name}' on '{childTableName}'");
                        case FieldNameClash.Undecided:
                            return new SchemaRefusal(null, clashUndecided);
                    }
                }
            }
            else
            {
                // DAO child table may already hold PK, UNIQUE, non-unique, or prior FK/relationship logical indexes
                // (evidence/r-q47-bigint-expr-edges/rel-selfref-unique-*: Node, C1, C2).
                int childExtraLogicals = isSelfRef ? 2 : 1;
                if (childTable.LogicalIndexes.Count + childExtraLogicals > 32)
                {
                    return new SchemaRefusal(null, $"child table '{childTableName}' already has {childTable.LogicalIndexes.Count} logical indexes (ACE limit 32)");
                }
                for (int i = 0; i < childTable.LogicalIndexes.Count; i++)
                {
                    LogicalIndex li = childTable.LogicalIndexes[i];
                    if (!CanCompareLogicalIndexName(li.Name)
                        && !li.Name.StartsWith(".r", StringComparison.Ordinal)
                        && !(isDao && !isSelfRef && CanCompareExistingBracedGuidDaoFkIndex(li, childTable, fk.Name, isJet4Mdb)))
                    {
                        return new SchemaRefusal(null, $"child table '{childTableName}' logical index '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders");
                    }
                    if (i > 0 && CompareLogicalIndexNames(childTable.LogicalIndexes[i - 1].Name, li.Name) >= 0)
                    {
                        return new SchemaRefusal(null, $"child table '{childTableName}' logical indexes '{childTable.LogicalIndexes[i - 1].Name}' and '{li.Name}' are not in expected logical index name order");
                    }
                    switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, fk.Name, _sortOrder, out string? clashUndecided))
                    {
                        case FieldNameClash.Duplicate:
                            return new SchemaRefusal(null, $"DAO Relation '{fk.Name}' clashes with existing logical index '{li.Name}' on '{childTableName}'");
                        case FieldNameClash.Undecided:
                            return new SchemaRefusal(null, clashUndecided);
                    }
                }
                if (fk.Unique)
                {
                    // evidence/r-q47-bigint-expr-edges/rel-selfref-unique-accdb, rel-selfref-unique-mdb:
                    // dbRelationUnique shares an existing physical index ONLY if its flags == 0x81 (UNIQUE, non-PK,
                    // non-DisallowNull, non-IgnoreNull) and its columns match canonicalChildCols ascending (C2 UX_C2_PID).
                    // PK (0x89 on C1) and non-unique (0x80 on Node) allocate a NEW 0x81 physical index.
                    byte exactUniqueFlags = (byte)(PlainIndexFlags | UniqueIndexFlag);
                    foreach (PhysicalIndex pi in childTable.PhysicalIndexes)
                    {
                        if (pi.Flags != exactUniqueFlags || pi.Columns.Count != canonicalChildCols.Count)
                        {
                            continue;
                        }
                        bool matches = true;
                        for (int ci = 0; ci < pi.Columns.Count; ci++)
                        {
                            if (!pi.Columns[ci].Ascending)
                            {
                                matches = false;
                                break;
                            }
                            ColumnDescriptor? col = childTable.Columns.FirstOrDefault(c => c.PhysicalNumber == pi.Columns[ci].PhysicalNumber);
                            if (col is null || !string.Equals(col.Name, canonicalChildCols[ci], StringComparison.Ordinal))
                            {
                                matches = false;
                                break;
                            }
                        }
                        if (matches)
                        {
                            sharedChildPhysicalNumber = (uint)pi.Number;
                            break;
                        }
                    }
                }
                else if (!fk.OnUpdateCascade && !fk.OnDeleteCascade && !isSelfRef && canonicalChildCols.Count == 1 && childTable.RowCount == 0)
                {
                    // evidence/r-q97-ready-gate/xproc-catalog-visibility-and-relation-type-pairs-accdb-mdb (e0c88af29b.a1
                    // accdb-rel-after page 60 & mdb-rel-after page 37, R_Counter_Long sharing R_Long_Long's physical index 0 on Child.FL):
                    // plain 1-col DAO Relations on an empty child table share an existing 0x80 ascending physical index on the same column.
                    foreach (PhysicalIndex pi in childTable.PhysicalIndexes)
                    {
                        if (pi.Flags != PlainIndexFlags || pi.ExtendedFlags != 0 || pi.Columns.Count != 1 || !pi.Columns[0].Ascending)
                        {
                            continue;
                        }
                        ColumnDescriptor? col = childTable.Columns.FirstOrDefault(c => c.PhysicalNumber == pi.Columns[0].PhysicalNumber);
                        if (col is not null && string.Equals(col.Name, canonicalChildCols[0], StringComparison.Ordinal))
                        {
                            sharedChildPhysicalNumber = (uint)pi.Number;
                            break;
                        }
                    }
                }
            }

            TableDefSpec decodedChildSpec;
            if (isSelfRef)
            {
                decodedChildSpec = parentSpec;
            }
            else if (childSpecOverride is not null)
            {
                decodedChildSpec = childSpecOverride;
            }
            else
            {
                if (TableDefEncoder.SpecOf(childTable, out string? childSpecFailure) is not { } decoded)
                {
                    return new SchemaRefusal(null, $"{childTableName}'s TableDef: {childSpecFailure}");
                }
                if (PinCopy(childTable.FirstPage) is not { } childStored || !LiveTableDefMatchesStored(childStored, decoded))
                {
                    return new SchemaRefusal(null, $"{childTableName}'s TableDef page {childTable.FirstPage} holds bytes its re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)");
                }
                decodedChildSpec = decoded;
            }

            if (childTable.RowCount > 0
                && VerifyChildRowsExistInParent(childTable, canonicalChildCols, resolvedParentEntry.Name, resolvedParentTable, parentTargetLogical, fk.Name, route) is { } orphanRefusal)
            {
                return orphanRefusal;
            }
            if (sharedChildPhysicalNumber is null)
            {
                if (childTable.FreeMap.Page != childTable.OwnedMap.Page || PinCopy(childTable.OwnedMap.Page) is not { } mapPage)
                {
                    return new SchemaRefusal(null, $"{childTableName}'s maps are not on one readable map page");
                }
                ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
                if (childTable.OwnedMap.Row != 0 || childTable.FreeMap.Row != 1 || mapRowCount >= MaxSinglePageMaps)
                {
                    return new SchemaRefusal(null, $"{childTableName}'s map page holds {mapRowCount} maps (must be below {MaxSinglePageMaps})");
                }
                if (_d.DataPage.Owner.Read(mapPage) != 0)
                {
                    return new SchemaRefusal(null, $"{childTableName}'s map page {childTable.OwnedMap.Page} has owner {_d.DataPage.Owner.Read(mapPage)}, expected 0");
                }
                byte[] mapDryRun = mapPage.ToArray();
                if (!DataPages.TryAppendRow(mapDryRun, MapDeclaration.EncodeInline(0, [0], _d), _d, out byte drySlot, out string? mapAppendFailure))
                {
                    return new SchemaRefusal(null, $"{childTableName}'s map page {childTable.OwnedMap.Page} cannot append FK map slot: {mapAppendFailure}");
                }
                childMapSlot = drySlot;

                var fkIndexShape = new NewIndex(fk.Name, canonicalChildCols, PrimaryKey: false, Unique: fk.Unique);
                if (!BuildIndexLeaf(childTable, fkIndexShape, out populatedLeafBytes, out entryCount, out uniqueEntryCount, out _, out _, out _, out string? buildFailure))
                {
                    return new SchemaRefusal(null, buildFailure);
                }
            }

            uint previewChildLogicalId = LowestUnusedLogicalIndexId(decodedChildSpec.LogicalIndexes);
            uint previewParentLogicalIdForChild = isSelfRef
                ? LowestUnusedLogicalIndexId(decodedChildSpec.LogicalIndexes, alsoUsed: previewChildLogicalId)
                : LowestUnusedLogicalIndexId(parentSpec.LogicalIndexes);
            if (previewParentLogicalIdForChild >= 32)
            {
                return new SchemaRefusal(null, $"parent table '{resolvedParentEntry.Name}' logical index id {previewParentLogicalIdForChild} exceeds ACE 32-index limit ('.rA'..'.rPB')");
            }
            TableDefSpec sizedChildSpec = WithForeignKeyIndex(
                decodedChildSpec,
                fk.Name,
                previewChildLogicalId,
                canonicalChildCols,
                sharedChildPhysicalNumber,
                fk.Unique ? (byte)(PlainIndexFlags | UniqueIndexFlag) : PlainIndexFlags,
                sharedChildPhysicalNumber is null ? new RowLocator(childTable.OwnedMap.Page, childMapSlot) : null,
                leaf: 0,
                parentLogicalNumber: previewParentLogicalIdForChild,
                parentTdefPage: resolvedParentTable.FirstPage,
                updateAction,
                deleteAction,
                entryCount,
                uniqueEntryCount);
            if (isSelfRef)
            {
                sizedChildSpec = WithParentRelationshipIndex(
                    sizedChildSpec,
                    ParentRelationshipIndexName(previewParentLogicalIdForChild),
                    previewParentLogicalIdForChild,
                    (uint)parentTargetLogical.PhysicalNumber,
                    childFkLogicalNumber: previewChildLogicalId,
                    childTdefPage: childTable.FirstPage,
                    updateAction,
                    deleteAction);
            }
            int childEncodedLen = EncodedTableDefLength(sizedChildSpec);
            if (childEncodedLen > maxSinglePage)
            {
                return new SchemaRefusal(null, $"{childTableName}'s TableDef with FOREIGN KEY '{fk.Name}' needs {childEncodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
            }
            childSpec = decodedChildSpec;
        }

        prepared = new PreparedForeignKey(
            resolvedParentEntry,
            resolvedParentTable,
            parentSpec,
            parentTargetLogical,
            canonicalChildCols,
            canonicalParentCols,
            nextId,
            relationshipsTable,
            childSpec,
            childMapSlot,
            populatedLeafBytes,
            entryCount,
            uniqueEntryCount,
            sharedChildPhysicalNumber,
            isSelfRef);
        return null;
    }

    private SchemaRefusal? VerifyChildRowsExistInParent(
        TableDefinition childTable,
        IReadOnlyList<string> childFieldNames,
        string parentTableName,
        TableDefinition parentTable,
        LogicalIndex parentTargetLogical,
        string fkName,
        SchemaRoute route)
    {
        var childCols = new ColumnDescriptor[childFieldNames.Count];
        for (int i = 0; i < childFieldNames.Count; i++)
        {
            ColumnDescriptor? col = childTable.Columns.FirstOrDefault(c => c.Name == childFieldNames[i]);
            if (col is null)
            {
                return new SchemaRefusal(null, $"FOREIGN KEY '{fkName}' child column '{childFieldNames[i]}' not found");
            }
            childCols[i] = col;
        }

        var source = new PageSource(_cache, _overlay);
        using TableCursor? parentCursor = TableCursor.Open(source, _d, parentTable, _pageCount, 0, out TraversalFailure? openFailure);
        if (parentCursor is null)
        {
            return new SchemaRefusal(null, $"parent table '{parentTableName}' cursor could not be opened: {openFailure?.Predicate}");
        }
        CalcDb.Isam.IndexRefusal setIdx = parentCursor.SetIndex(parentTargetLogical.Name);
        if (setIdx != CalcDb.Isam.IndexRefusal.None)
        {
            return new SchemaRefusal(null, $"parent table '{parentTableName}' index '{parentTargetLogical.Name}' could not be selected ({setIdx})");
        }

        List<TraversalFailure> scanFailures = [];
        var keys = new SeekKey[childCols.Length];
        foreach (RowView row in RowResolver.Scan(source, _d, childTable, _pageCount, scanFailures))
        {
            using (row)
            {
                bool anyNull = false;
                for (int i = 0; i < childCols.Length; i++)
                {
                    NativeValue v = FieldDecoder.Read(row, childTable, childCols[i], source, _d);
                    if (v.Kind == NativeKind.Null)
                    {
                        anyNull = true;
                        break;
                    }
                    if (v.Kind is not (NativeKind.Long or NativeKind.Text or NativeKind.DateTime or NativeKind.Currency or NativeKind.Double or NativeKind.Guid)
                        || EntryKeys.ValueOf(v) is not { } kv)
                    {
                        return new SchemaRefusal(null, $"FOREIGN KEY '{fkName}' child row {row.Root} column '{childCols[i].Name}' has unexpected value kind {v.Kind}");
                    }
                    keys[i] = new SeekKey(kv);
                }
                if (anyNull)
                {
                    // evidence/r-def-cat-txn/cat-rel-self-reference-plain (306145f8bc.a1 #15),
                    // evidence/r-def-cat-txn/cat-rel-self-reference-cascade (304e55f8dd.a1 #15):
                    // enforced 1-column DAO Relation admits NULL foreign-key values on existing rows (e.g. (1, Null, 'root')).
                    if (route == SchemaRoute.Dao && childCols.Length != 1)
                    {
                        return new SchemaRefusal(null, $"enforced compound DAO Relation '{fkName}' over a child table with NULL foreign-key values is not recorded");
                    }
                    continue;
                }
                CalcDb.Isam.IndexRefusal seek = parentCursor.Seek(SeekOperator.Equal, keys, out bool found);
                if (seek != CalcDb.Isam.IndexRefusal.None)
                {
                    return new SchemaRefusal(null, $"parent table '{parentTableName}' index seek refused ({seek})");
                }
                if (!found)
                {
                    if (route == SchemaRoute.Dao)
                    {
                        // evidence/r-q46-dao-ddl-multi/rel-errors-accdb, rel-errors-mdb (after-err-orphan),
                        // evidence/r-cat-1b/rel-append-over-existing-orphans: orphan child row fails 3201.
                        return new SchemaRefusal(3201, null);
                    }
                    if (route is SchemaRoute.Sql or SchemaRoute.Ado)
                    {
                        // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 155, 316),
                        // evidence/r-q128-ddl-targeted/fk-create-and-alter-{dao,ado}-{accdb,mdb} (err-co-pk, err-co-date, err-co-2comp, err-co-3comp):
                        // SQL & ADO ALTER TABLE ADD CONSTRAINT FOREIGN KEY over existing orphan child row fails 3379 on ACCDB & Jet 4 MDB.
                        return new SchemaRefusal(3379, null);
                    }
                    return new SchemaRefusal(null, $"ALTER TABLE ADD CONSTRAINT FOREIGN KEY '{fkName}': child row {row.Root} has no matching row in parent table '{parentTableName}' (orphan-row refusal bytes are not recorded)");
                }
            }
        }
        if (scanFailures.Count > 0)
        {
            return new SchemaRefusal(null, $"child table scan: {string.Join("; ", scanFailures.Select(f => $"{f.At}: {f.Predicate}"))}");
        }
        return null;
    }

    private CompiledChange CompileAddForeignKey(
        FileParticipant p,
        CatalogEntry childEntry,
        TableDefinition childTable,
        NewForeignKey fk,
        PreparedForeignKey prepared,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        IReadOnlyList<PageEdit> deferredCloseEdits,
        out ulong extent,
        bool reusableExtentSession = false)
    {
        extent = _pageCount;
        var work = new Work(p);
        foreach (PageEdit deferredEdit in deferredCloseEdits)
        {
            if (!work.Apply(deferredEdit))
            {
                return work.NotWritten();
            }
        }
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved, allowNonContiguousReserved: true, reusableExtentSession: reusableExtentSession);
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure))
        {
            return NotWritten(captureFailure);
        }
        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return NotWritten(acesFailure);
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);
        if (!CompileAttachForeignKey(
            work,
            p.Overlay,
            allocator,
            childEntry.Name,
            childTable.FirstPage,
            childTable.OwnedMap.Page,
            prepared.ChildMapSlot,
            prepared.ChildSpec,
            fk,
            prepared,
            aces,
            keystream,
            dateCreateBits,
            dateUpdateBits,
            existingChildEntryForDateUpdate: childEntry))
        {
            return work.NotWritten();
        }
        foreach (uint gapPage in allocator.ZeroGapPages)
        {
            if (!work.Apply(new PageEdit(gapPage, new WholePage(new byte[_d.PageSize]), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }
        List<uint> releasedAtClose = [];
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
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    /// <summary>
    /// Shared relationship attachment compiled by both <see cref="CompileCreateTable"/> and
    /// <see cref="CompileAddForeignKey"/> (evidence/r-q34-ddl-sweep/fk-*, alt-fk-*; evidence/r-q46-dao-ddl-multi/rel-*;
    /// evidence/r-q47-bigint-expr-edges/rel-*): inserts the Type 8 <c>MSysObjects</c> row, its 2 <c>MSysACEs</c> rows
    /// (<see cref="DefaultAdminSecurity.NewRelationshipAces"/>), and <c>MSysRelationships</c> row(s) BEFORE allocating
    /// any child FK index leaf page. For <see cref="NewForeignKey.DontEnforce"/>, returns immediately leaving TDEFs and
    /// <c>DateUpdate</c> untouched. For enforced relationships, attaches the child FK logical/physical index (sharing an
    /// existing <c>0x81</c> or <c>0x80</c> physical index when <see cref="PreparedForeignKey.SharedChildPhysicalNumber"/> is set) and
    /// the parent <c>.r*</c> hidden logical index (combining both on one TDEF rewrite for self-referencing relations),
    /// and updates <c>MSysObjects.DateUpdate</c>.
    /// </summary>
    private bool CompileAttachForeignKey(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        string childTableName,
        uint childTdefPage,
        uint childMapPage,
        byte childMapSlot,
        TableDefSpec? childSpecBeforeFk,
        NewForeignKey fk,
        PreparedForeignKey prepared,
        TableDefinition aces,
        byte[] keystream,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        CatalogEntry? existingChildEntryForDateUpdate,
        NewIndex? trailingIndex = null) =>
        CompileAttachForeignKey(
            work,
            overlay,
            allocator,
            childTableName,
            childTdefPage,
            childMapPage,
            childMapSlot,
            childSpecBeforeFk,
            fk,
            prepared,
            aces,
            keystream,
            dateCreateBits,
            dateUpdateBits,
            existingChildEntryForDateUpdate,
            trailingIndex,
            out _);

    private bool CompileAttachForeignKey(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        string childTableName,
        uint childTdefPage,
        uint childMapPage,
        byte childMapSlot,
        TableDefSpec? childSpecBeforeFk,
        NewForeignKey fk,
        PreparedForeignKey prepared,
        TableDefinition aces,
        byte[] keystream,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        CatalogEntry? existingChildEntryForDateUpdate,
        NewIndex? trailingIndex,
        out TableDefSpec childSpecAfterFkOut)
    {
        childSpecAfterFkOut = childSpecBeforeFk!;
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] relObjRow = new NativeValue[objects.Columns.Count];
        Array.Fill(relObjRow, NativeValue.Null);
        Set(objects, relObjRow, "Id", Long(prepared.NextRelationshipObjectId));
        Set(objects, relObjRow, "ParentId", Long(RelationshipsContainerId));
        Set(objects, relObjRow, "Name", new NativeValue(NativeKind.Text) { Text = fk.Name });
        Set(objects, relObjRow, "Type", new NativeValue(NativeKind.Integer) { Integer = RelationshipObjectType });
        Set(objects, relObjRow, "Flags", Long(NewTableFlags));
        Set(objects, relObjRow, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, relObjRow, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, relObjRow, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (!work.Insert(this, objects, relObjRow, out _, extent: PageAllocator.ExtentOf(_cache, allocator.ExtentPages, overlay), externalAllocator: allocator))
        {
            return false;
        }

        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewRelationshipAces)
        {
            NativeValue[] ace = new NativeValue[aces.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(aces, ace, "ObjectId", Long(prepared.NextRelationshipObjectId));
            Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(aces, ace, "ACM", Long(acm));
            Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
            if (!work.Insert(this, aces, ace, out _, extent: PageAllocator.ExtentOf(_cache, allocator.ExtentPages, overlay), externalAllocator: allocator))
            {
                return false;
            }
        }

        TableDefinition relTable = prepared.RelationshipsTable;
        int grbit = (fk.Unique ? UniqueRelationGrbit : 0)
            | (fk.DontEnforce ? DontEnforceRelationGrbit : 0)
            | (fk.OnUpdateCascade ? UpdateCascadeGrbit : 0)
            | (fk.OnDeleteCascade ? DeleteCascadeGrbit : 0);
        int colCount = prepared.ChildFieldNames.Count;
        for (int icol = 0; icol < colCount; icol++)
        {
            NativeValue[] relRow = new NativeValue[relTable.Columns.Count];
            Array.Fill(relRow, NativeValue.Null);
            Set(relTable, relRow, "szRelationship", new NativeValue(NativeKind.Text) { Text = fk.Name });
            Set(relTable, relRow, "szObject", new NativeValue(NativeKind.Text) { Text = childTableName });
            Set(relTable, relRow, "szColumn", new NativeValue(NativeKind.Text) { Text = prepared.ChildFieldNames[icol] });
            Set(relTable, relRow, "szReferencedObject", new NativeValue(NativeKind.Text) { Text = prepared.IsSelfRef ? childTableName : prepared.ParentEntry!.Name });
            Set(relTable, relRow, "szReferencedColumn", new NativeValue(NativeKind.Text) { Text = prepared.ParentFieldNames[icol] });
            Set(relTable, relRow, "grbit", Long(grbit));
            Set(relTable, relRow, "icolumn", Long(icol));
            Set(relTable, relRow, "ccolumn", Long(colCount));
            if (!work.Insert(this, relTable, relRow, out _, extent: PageAllocator.ExtentOf(_cache, allocator.ExtentPages, overlay), externalAllocator: allocator))
            {
                return false;
            }
        }

        if (fk.DontEnforce)
        {
            return true;
        }

        uint fkLeaf = 0;
        if (prepared.SharedChildPhysicalNumber is null)
        {
            if (work.Allocate(allocator) is not { } allocatedLeaf)
            {
                return false;
            }
            fkLeaf = allocatedLeaf;
        }

        uint childFkLogicalNumber = LowestUnusedLogicalIndexId(childSpecBeforeFk!.LogicalIndexes);
        uint parentRelLogicalNumber = prepared.IsSelfRef
            ? LowestUnusedLogicalIndexId(childSpecBeforeFk.LogicalIndexes, alsoUsed: childFkLogicalNumber)
            : LowestUnusedLogicalIndexId(prepared.ParentSpec!.LogicalIndexes);
        string parentRelIndexName = ParentRelationshipIndexName(parentRelLogicalNumber);
        byte updateAction = fk.OnUpdateCascade ? ForeignKeyUpdateActionCascade : ForeignKeyUpdateActionNone;
        byte deleteAction = fk.OnDeleteCascade ? ForeignKeyDeleteActionCascade : ForeignKeyDeleteActionNone;
        byte childPhysFlags = fk.Unique ? (byte)(PlainIndexFlags | UniqueIndexFlag) : PlainIndexFlags;

        TableDefSpec childSpecAfterFk = WithForeignKeyIndex(
            childSpecBeforeFk,
            fk.Name,
            childFkLogicalNumber,
            prepared.ChildFieldNames,
            prepared.SharedChildPhysicalNumber,
            childPhysFlags,
            prepared.SharedChildPhysicalNumber is null ? new RowLocator(childMapPage, childMapSlot) : null,
            fkLeaf,
            parentRelLogicalNumber,
            prepared.IsSelfRef ? childTdefPage : prepared.ParentTable!.FirstPage,
            updateAction,
            deleteAction,
            prepared.EntryCount,
            prepared.UniqueEntryCount);

        if (prepared.IsSelfRef)
        {
            childSpecAfterFk = WithParentRelationshipIndex(
                childSpecAfterFk,
                parentRelIndexName,
                parentRelLogicalNumber,
                prepared.ParentTargetLogical is { } selfParentTarget ? (uint)selfParentTarget.PhysicalNumber : 0u,
                childFkLogicalNumber,
                childTdefPage,
                updateAction,
                deleteAction);
        }

        uint trailingLeaf = 0;
        byte trailingMapSlot = (byte)(childMapSlot + 1);
        if (trailingIndex is not null)
        {
            if (work.Allocate(allocator) is not { } allocatedTrailing)
            {
                return false;
            }
            trailingLeaf = allocatedTrailing;
            childSpecAfterFk = WithIndex(childSpecAfterFk, trailingIndex, new RowLocator(childMapPage, trailingMapSlot), trailingLeaf);
        }
        childSpecAfterFkOut = childSpecAfterFk;

        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int childEncodedLen = EncodedTableDefLength(childSpecAfterFk);
        if (childEncodedLen > maxSinglePage)
        {
            work.Fail($"{childTableName}'s TableDef with FOREIGN KEY '{fk.Name}' needs {childEncodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
            return false;
        }
        TableDefSpec? parentSpecAfterFk = null;
        if (!prepared.IsSelfRef)
        {
            parentSpecAfterFk = WithParentRelationshipIndex(
                prepared.ParentSpec!,
                parentRelIndexName,
                parentRelLogicalNumber,
                (uint)prepared.ParentTargetLogical!.PhysicalNumber,
                childFkLogicalNumber,
                childTdefPage,
                updateAction,
                deleteAction);
            int parentEncodedLen = EncodedTableDefLength(parentSpecAfterFk);
            if (parentEncodedLen > maxSinglePage)
            {
                string parentName = prepared.ParentEntry?.Name ?? $"TableDef page {prepared.ParentTable!.FirstPage}";
                work.Fail($"{parentName}'s TableDef with FOREIGN KEY '{fk.Name}' needs {parentEncodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
                return false;
            }
        }

        byte[] childTdefBytes = existingChildEntryForDateUpdate is not null && PinCopy(childTdefPage) is { } priorChildPage
            ? EncodeTableDefPreservingTail(childSpecAfterFk, priorChildPage)
            : EncodeTableDefPreservingTail(childSpecAfterFk, ReadOnlySpan<byte>.Empty);

        if (prepared.SharedChildPhysicalNumber is null)
        {
            byte[] fkLeafBytes = prepared.PopulatedChildLeafBytes ?? EmptyLeaf(childTdefPage);
            if (!ApplyOwnedMapDeclaration(work, allocator, childMapPage, childMapSlot, [fkLeaf])
                || !work.Apply(new PageEdit(fkLeaf, new WholePage(fkLeafBytes), PageRole.Index)))
            {
                return false;
            }
        }
        if (trailingIndex is not null)
        {
            if (!ApplyOwnedMapDeclaration(work, allocator, childMapPage, trailingMapSlot, [trailingLeaf])
                || !work.Apply(new PageEdit(trailingLeaf, new WholePage(EmptyLeaf(childTdefPage)), PageRole.Index)))
            {
                return false;
            }
        }
        if (!work.Apply(new PageEdit(childTdefPage, new WholePage(childTdefBytes), PageRole.Catalog)))
        {
            return false;
        }

        if (parentSpecAfterFk is not null)
        {
            byte[] parentTdefBytes = PinCopy(prepared.ParentTable!.FirstPage) is { } priorParentPage
                ? EncodeTableDefPreservingTail(parentSpecAfterFk, priorParentPage)
                : EncodeTableDefPreservingTail(parentSpecAfterFk, ReadOnlySpan<byte>.Empty);
            if (!work.Apply(new PageEdit(prepared.ParentTable.FirstPage, new WholePage(parentTdefBytes), PageRole.Catalog)))
            {
                return false;
            }
        }

        ulong currentExtent = PageAllocator.ExtentOf(_cache, allocator.ExtentPages, overlay);
        if (prepared.ParentEntry is { } parentEntryForDateUpdate
            && !work.SetDateUpdate(this, parentEntryForDateUpdate, dateUpdateBits, currentExtent))
        {
            return false;
        }
        if (!prepared.IsSelfRef
            && existingChildEntryForDateUpdate is not null
            && !work.SetDateUpdate(this, existingChildEntryForDateUpdate, dateUpdateBits, currentExtent))
        {
            return false;
        }
        return true;
    }

    private TableDefSpec WithForeignKeyIndex(
        TableDefSpec spec,
        string name,
        uint logicalNumber,
        IReadOnlyList<string> fieldNames,
        uint? sharedPhysicalNumber,
        byte physicalFlags,
        RowLocator? map,
        uint leaf,
        uint parentLogicalNumber,
        uint parentTdefPage,
        byte updateAction,
        byte deleteAction,
        uint entryCount = 0,
        uint uniqueEntryCount = 0)
    {
        uint targetPhysicalNumber;
        IReadOnlyList<PhysicalIndexSpec> physicals;
        if (sharedPhysicalNumber is uint sharedPhys)
        {
            targetPhysicalNumber = sharedPhys;
            physicals = spec.PhysicalIndexes;
        }
        else
        {
            string[] specNames = [.. spec.Columns.Select(c => c.Name)];
            List<IndexColumn> keyCols = new(fieldNames.Count);
            foreach (string field in fieldNames)
            {
                if (!TryMatchFieldName(field, specNames, out int idx, out string? undecided) || idx < 0)
                {
                    throw new InvalidOperationException(undecided ?? $"Unchecked FOREIGN KEY field {field}.");
                }
                keyCols.Add(new IndexColumn(spec.Columns[idx].PhysicalNumber, Ascending: true, AscendingColumnFlags));
            }
            targetPhysicalNumber = (uint)spec.PhysicalIndexes.Count;
            var physical = new PhysicalIndexSpec(keyCols, map!.Value, leaf, physicalFlags, entryCount, uniqueEntryCount);
            physicals = [.. spec.PhysicalIndexes, physical];
        }
        var logical = new LogicalIndexSpec(
            name,
            logicalNumber,
            targetPhysicalNumber,
            _d.IndexDescriptor.ForeignKeyType,
            ChildRelatedTableType,
            parentLogicalNumber,
            parentTdefPage,
            updateAction,
            deleteAction);
        List<LogicalIndexSpec> logicals = [.. spec.LogicalIndexes];
        if (logicals.Count == 0)
        {
            logicals.Add(logical);
        }
        else
        {
            int at = logicals.FindIndex(existing => CompareLogicalIndexNames(logical.Name, existing.Name) < 0);
            logicals.Insert(at < 0 ? logicals.Count : at, logical);
        }
        return spec with { PhysicalIndexes = physicals, LogicalIndexes = logicals };
    }

    private TableDefSpec WithParentRelationshipIndex(
        TableDefSpec parentSpec,
        string name,
        uint logicalNumber,
        uint parentTargetPhysicalNumber,
        uint childFkLogicalNumber,
        uint childTdefPage,
        byte updateAction,
        byte deleteAction)
    {
        var logical = new LogicalIndexSpec(
            name,
            logicalNumber,
            parentTargetPhysicalNumber,
            _d.IndexDescriptor.ForeignKeyType,
            ParentRelatedTableType,
            childFkLogicalNumber,
            childTdefPage,
            updateAction,
            deleteAction);
        List<LogicalIndexSpec> logicals = [.. parentSpec.LogicalIndexes];
        int at = logicals.FindIndex(existing => CompareLogicalIndexNames(logical.Name, existing.Name) < 0);
        logicals.Insert(at < 0 ? logicals.Count : at, logical);
        return parentSpec with { LogicalIndexes = logicals };
    }

    private CompiledChange CompileCreateIndex(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        NewIndex index,
        byte[] leafBytes,
        List<byte[]>? sortedEntries,
        uint entryCount,
        uint uniqueEntryCount,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent,
        IReadOnlyList<uint>? absorbRolledBack = null,
        bool reusableExtentSession = false,
        bool allowFreeInsideExtentForSingleLeafPk = false,
        bool allowMultiPageTdef = false)
    {
        extent = _pageCount;
        var work = new Work(p);
        bool existingMultiPageTdef = table.Segments.Count > 1;
        TableDefSpec spec;
        byte[]? storedSingle = null;
        uint oldContinuationPage = 0;
        if (!existingMultiPageTdef)
        {
            if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } singleSpec)
            {
                return NotWritten($"{entry.Name}'s TableDef: {specFailure}");
            }
            if (PinCopy(table.FirstPage) is not { } stored || !LiveTableDefMatchesStored(stored, singleSpec))
            {
                return NotWritten($"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its live re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)");
            }
            spec = singleSpec;
            storedSingle = stored;
        }
        else
        {
            if (!allowMultiPageTdef || table.Segments.Count != 2 || table.Segments[0].Page != table.FirstPage)
            {
                return NotWritten($"{entry.Name}'s TableDef spans {table.Segments.Count} pages (multi-page TableDef CREATE INDEX is recorded only for shared ACCDB SQL empty-table non-unique single-column ascending Long CREATE INDEX on a 2-page ordinary TableDef: evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb)");
            }
            spec = BuildMultiPageTableDefSpec(table);
            uint[] existingSegments = [.. table.Segments.Select(s => s.Page)];
            byte[][] storedSegments = new byte[existingSegments.Length][];
            for (int sIdx = 0; sIdx < existingSegments.Length; sIdx++)
            {
                if (PinCopy(existingSegments[sIdx]) is not { } segBytes)
                {
                    return NotWritten($"{entry.Name}'s TableDef page {existingSegments[sIdx]} could not be pinned");
                }
                storedSegments[sIdx] = segBytes;
            }
            if (!LiveMultiPageTableDefMatchesStored(storedSegments, existingSegments, spec))
            {
                return NotWritten($"{entry.Name}'s {table.Segments.Count}-page TableDef holds bytes its live re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)");
            }
            oldContinuationPage = existingSegments[1];
        }
        if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } mapPage)
        {
            return NotWritten($"{entry.Name}'s maps are not on one readable map page");
        }
        int lvalColumns = table.Columns.Count(c => c.UsesLongValueStorage);
        if (lvalColumns != table.LongValueMaps.Count)
        {
            return NotWritten($"{entry.Name} has {lvalColumns} LVAL columns but {table.LongValueMaps.Count} decoded LVAL map entries");
        }
        ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
        if (!TryValidateSinglePageTableMaps(entry, table, mapPage, enforceMapRowLimit: true, out string? mapValidationFail))
        {
            return NotWritten(mapValidationFail!);
        }
        byte mapSlot = (byte)mapRowCount;
        if (_d.DataPage.Owner.Read(mapPage) != 0)
        {
            return NotWritten($"{entry.Name}'s map page {table.OwnedMap.Page} has owner {_d.DataPage.Owner.Read(mapPage)}, expected 0");
        }
        byte[] mapDryRun = mapPage.ToArray();
        if (!DataPages.TryAppendRow(mapDryRun, MapDeclaration.EncodeInline(0, [0], _d), _d, out byte drySlot, out string? mapAppendFailure)
            || drySlot != mapSlot)
        {
            return NotWritten($"{entry.Name}'s map page {table.OwnedMap.Page} cannot append map slot {mapSlot}: {mapAppendFailure ?? $"landed at slot {drySlot}"}");
        }
        TableDefSpec sizedSpec = WithIndex(spec, index, new RowLocator(table.OwnedMap.Page, mapSlot), 0, entryCount, uniqueEntryCount);
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(sizedSpec);
        bool targetMultiPageTdef = encodedLen > maxSinglePage;
        if (targetMultiPageTdef)
        {
            int targetPages = TableDefEncoder.RequiredPageCount(encodedLen, _d);
            if (!allowMultiPageTdef
                || targetPages != 2
                || encodedLen <= _d.PageSize
                || (encodedLen - _d.PageSize) > (maxSinglePage - _d.TableDef.ContinuationDataOffset))
            {
                return NotWritten($"{entry.Name}'s TableDef with index {index.Name} needs {encodedLen} bytes ({targetPages} pages); multi-page TableDef CREATE INDEX is recorded only for 2-page shared ACCDB SQL empty-table non-unique single-column ascending Long CREATE INDEX within final-page free-space capacity (evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb)");
            }
        }
        else if (existingMultiPageTdef)
        {
            return NotWritten($"{entry.Name}'s 2-page TableDef unexpectedly fits in {encodedLen} bytes after CREATE INDEX {index.Name}");
        }
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved, reusableExtentSession: reusableExtentSession);
        if (absorbRolledBack is { Count: > 0 })
        {
            foreach (uint rbPage in absorbRolledBack)
            {
                if (!allocator.TryAllocateFromReserved(p.Overlay, out uint skipped, out string? skipFail) || skipped != rbPage)
                {
                    return NotWritten(skipFail ?? $"rolled-back reserved page {rbPage} did not match reserved slot {skipped}");
                }
                if (allocator.Free(p.Overlay, rbPage, out string? freeFail) is not { } freeEdit || !work.Apply(freeEdit))
                {
                    return NotWritten(freeFail ?? $"freeing rolled-back page {rbPage} failed");
                }
            }
        }
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        bool allowFreeInsideExtent = sortedEntries is not null || allowFreeInsideExtentForSingleLeafPk;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure, allowFreeInsideExtent: allowFreeInsideExtent))
        {
            return NotWritten(captureFailure);
        }

        uint rootPage;
        List<uint> ownedIndexPages = [];
        if (sortedEntries is null)
        {
            if (work.Allocate(allocator) is not { } leaf)
            {
                return work.NotWritten();
            }
            rootPage = leaf;
            ownedIndexPages.Add(leaf);
            if (!work.Apply(new PageEdit(leaf, new WholePage(leafBytes), PageRole.Index)))
            {
                return work.NotWritten();
            }
        }
        else
        {
            if (!BuildAndApplyMultiLeafIndexTree(work, allocator, table.FirstPage, index.Name, sortedEntries, ownedIndexPages, out rootPage))
            {
                return work.NotWritten();
            }
        }
        TableDefSpec finalSpec = WithIndex(spec, index, new RowLocator(table.OwnedMap.Page, mapSlot), rootPage, entryCount, uniqueEntryCount);
        uint? freedOldContinuationPage = null;
        if (!targetMultiPageTdef)
        {
            byte[] tdef = EncodeTableDefPreservingTail(finalSpec, storedSingle!);
            if (!ApplyOwnedMapDeclaration(work, allocator, table.OwnedMap.Page, mapSlot, ownedIndexPages)
                || !work.Apply(new PageEdit(table.FirstPage, new WholePage(tdef), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        else
        {
            if (work.Allocate(allocator) is not { } newContinuationPage)
            {
                return work.NotWritten();
            }
            if (existingMultiPageTdef)
            {
                if (!allocator.CanFree(p.Overlay, oldContinuationPage, out string? freeFail))
                {
                    return NotWritten(freeFail ?? $"cannot free superseded TableDef continuation page {oldContinuationPage}");
                }
                freedOldContinuationPage = oldContinuationPage;
            }
            byte[][] encodedPages = [new byte[_d.PageSize], new byte[_d.PageSize]];
            TableDefEncoder.EncodePages(encodedPages, [table.FirstPage, newContinuationPage], finalSpec, _d);
            if (!ApplyOwnedMapDeclaration(work, allocator, table.OwnedMap.Page, mapSlot, ownedIndexPages)
                || !work.Apply(new PageEdit(table.FirstPage, new WholePage(encodedPages[0]), PageRole.Catalog))
                || !work.Apply(new PageEdit(newContinuationPage, new WholePage(encodedPages[1]), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        List<uint> releasedAtClose = [];
        if (freedOldContinuationPage is uint oldCont)
        {
            releasedAtClose.Add(oldCont);
        }
        List<uint> reservedExtentPages = [];
        if (captureForExtent && allocator.AllocatedCount > 0 && CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore))
        {
            if (firstFreeBefore < _pageCount && !allowFreeInsideExtent)
            {
                return NotWritten($"the lowest free page {firstFreeBefore} lies inside the file extent {_pageCount}: the page-1 reservation extent when free pages lie inside the file is not recorded (R-CRASH-1 CRASH-ORDER Open)");
            }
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
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        bool unreservedAlloc = allocator.AllocatedCount > allocator.ConsumedReservedPages.Count;
        return work.Change(
            _cache,
            releasedAtClose,
            hasReservedExtent: reservedExtentPages.Count > 0,
            reservedExtentPages: reservedExtentPages,
            consumedReservedPages: allocator.ConsumedReservedPages,
            allocatedGlobalMapPages: unreservedAlloc ? [.. allocator.AllocatedPages] : null,
            baseExtentPages: unreservedAlloc ? Math.Max(_pageCount, allocator.ExtentPages) : 0);
    }

    private bool BuildAndApplyMultiLeafIndexTree(
        Work work,
        PageAllocator allocator,
        uint tableFirstPage,
        string indexName,
        List<byte[]> sortedEntries,
        List<uint> ownedIndexPages,
        out uint rootPage)
    {
        rootPage = 0;
        int area = _d.IndexPage.EntryAreaBytes;
        List<(int Start, int Count, int Prefix)> leafSlices = [];
        int idx = 0;
        while (idx < sortedEntries.Count)
        {
            // evidence/r-q67-ready-gate/fgi-fgp-fold-and-locale-extra-accdb (2beab66e9a.a1 pg_f2):
            // ACE fills a new leaf with uncompressed entries until the next entry would overflow EntryAreaBytes.
            // It then computes and locks the common key prefix across those entries, compacts in-place, and keeps
            // appending only while subsequent entries share that locked prefix and fit within EntryAreaBytes
            // (so leaf 298 stops at 544 entries / 892 free bytes when g crosses 0x0FFF -> 0x1000, and leaf 299 keeps prefix=0).
            int start = idx;
            int rawSum = sortedEntries[start].Length;
            idx++;
            while (idx < sortedEntries.Count && rawSum + sortedEntries[idx].Length <= area)
            {
                rawSum += sortedEntries[idx].Length;
                idx++;
            }
            int common = 0;
            if (idx < sortedEntries.Count && idx - start > 1)
            {
                // evidence/r-q96-ready-gate/r-sort-3-bulk-insert-packing-and-mdb-sort-orders-kept-pages
                // (c313cd5030.a1 bulk-accdb-after-incr-ix & bulk-mdb-after-incr-ix, TRepeat IX_KR leaves: prefix=84,
                // free=3398/3398/3400): ACE computes the leaf's common prefix across the FULL entry bytes including
                // shared leading bytes of the 4-byte RowId trailer (not capped at entry.Length - 4).
                common = sortedEntries[start].Length;
                for (int k = start + 1; k < idx; k++)
                {
                    common = Math.Min(common, sortedEntries[start].AsSpan(0, common).CommonPrefixLength(sortedEntries[k]));
                    if (common == 0)
                    {
                        break;
                    }
                }
                if (common > 0)
                {
                    int compressedSum = common;
                    for (int k = start; k < idx; k++)
                    {
                        compressedSum += sortedEntries[k].Length - common;
                    }
                    while (idx < sortedEntries.Count)
                    {
                        byte[] entry = sortedEntries[idx];
                        if (entry.Length < common || !entry.AsSpan(0, common).SequenceEqual(sortedEntries[start].AsSpan(0, common)))
                        {
                            break;
                        }
                        int nextCost = entry.Length - common;
                        if (compressedSum + nextCost > area)
                        {
                            break;
                        }
                        compressedSum += nextCost;
                        idx++;
                    }
                }
            }
            int sliceCount = idx - start;
            leafSlices.Add((start, sliceCount, sliceCount <= 1 ? 0 : common));
        }

        uint[] leafPages = new uint[leafSlices.Count];
        for (int k = 0; k < leafSlices.Count; k++)
        {
            if (work.Allocate(allocator) is not { } allocated)
            {
                return false;
            }
            leafPages[k] = allocated;
            ownedIndexPages.Add(allocated);
        }

        List<(uint Page, byte[] MaxEntry)> currentLevel = new(leafSlices.Count);
        for (int k = 0; k < leafSlices.Count; k++)
        {
            (int start, int count, int prefix) = leafSlices[k];
            List<byte[]> slice = sortedEntries.GetRange(start, count);
            byte[] pageBytes = new byte[_d.PageSize];
            IndexPages.InitializeLeaf(pageBytes, tableFirstPage, _d);
            IndexPages.SetPeers(pageBytes, k > 0 ? leafPages[k - 1] : 0, k + 1 < leafSlices.Count ? leafPages[k + 1] : 0, _d);
            if (!IndexPages.TryWriteEntries(pageBytes, slice, prefix, _d, out string? leafFail))
            {
                work.Fail($"{indexName}: leaf {k}: {leafFail}");
                return false;
            }
            if (!work.Apply(new PageEdit(leafPages[k], new WholePage(pageBytes), PageRole.Index)))
            {
                return false;
            }
            currentLevel.Add((leafPages[k], slice[^1]));
        }

        int level = 1;
        while (currentLevel.Count > 1)
        {
            int singleCost = 0;
            for (int k = 0; k < currentLevel.Count - 1; k++)
            {
                singleCost += currentLevel[k].MaxEntry.Length + 4;
            }
            if (singleCost <= area)
            {
                if (work.Allocate(allocator) is not { } allocatedRoot)
                {
                    return false;
                }
                rootPage = allocatedRoot;
                ownedIndexPages.Add(rootPage);
                List<byte[]> rootEntries = new(currentLevel.Count - 1);
                for (int k = 0; k < currentLevel.Count - 1; k++)
                {
                    rootEntries.Add(IndexPages.InteriorEntry(currentLevel[k].MaxEntry, currentLevel[k].Page));
                }
                byte[] rootBytes = new byte[_d.PageSize];
                IndexPages.InitializeLeaf(rootBytes, tableFirstPage, _d);
                if (!IndexPages.TryMakeInterior(rootBytes, rootEntries, currentLevel[^1].Page, level, _d, out string? rootFail))
                {
                    work.Fail($"{indexName}: root interior level {level}: {rootFail}");
                    return false;
                }
                return work.Apply(new PageEdit(rootPage, new WholePage(rootBytes), PageRole.Index));
            }

            List<(int Start, int Count)> intGroups = [];
            int pos = 0;
            while (pos < currentLevel.Count)
            {
                int gStart = pos;
                int used = 0;
                pos++;
                while (pos < currentLevel.Count)
                {
                    int nextSepBytes = currentLevel[pos - 1].MaxEntry.Length + 4;
                    if (used + nextSepBytes > area)
                    {
                        break;
                    }
                    used += nextSepBytes;
                    pos++;
                }
                int gCount = pos - gStart;
                if (currentLevel.Count - pos == 1 && gCount >= 3)
                {
                    pos--;
                    gCount--;
                }
                intGroups.Add((gStart, gCount));
            }

            uint[] levelPages = new uint[intGroups.Count];
            for (int g = 0; g < intGroups.Count; g++)
            {
                if (work.Allocate(allocator) is not { } intPage)
                {
                    return false;
                }
                levelPages[g] = intPage;
                ownedIndexPages.Add(intPage);
            }

            List<(uint Page, byte[] MaxEntry)> nextLevel = new(intGroups.Count);
            for (int g = 0; g < intGroups.Count; g++)
            {
                (int gStart, int gCount) = intGroups[g];
                List<byte[]> nodeEntries = new(Math.Max(0, gCount - 1));
                for (int k = 0; k < gCount - 1; k++)
                {
                    var child = currentLevel[gStart + k];
                    nodeEntries.Add(IndexPages.InteriorEntry(child.MaxEntry, child.Page));
                }
                uint tailChild = currentLevel[gStart + gCount - 1].Page;
                byte[] nodeBytes = new byte[_d.PageSize];
                IndexPages.InitializeLeaf(nodeBytes, tableFirstPage, _d);
                if (!IndexPages.TryMakeInterior(nodeBytes, nodeEntries, tailChild, level, _d, out string? nodeFail))
                {
                    work.Fail($"{indexName}: interior level {level}: {nodeFail}");
                    return false;
                }
                IndexPages.SetPeers(nodeBytes, g > 0 ? levelPages[g - 1] : 0, g + 1 < intGroups.Count ? levelPages[g + 1] : 0, _d);
                if (!work.Apply(new PageEdit(levelPages[g], new WholePage(nodeBytes), PageRole.Index)))
                {
                    return false;
                }
                nextLevel.Add((levelPages[g], currentLevel[gStart + gCount - 1].MaxEntry));
            }
            currentLevel = nextLevel;
            level++;
        }

        if (currentLevel.Count == 1)
        {
            rootPage = currentLevel[0].Page;
            return true;
        }
        work.Fail($"{indexName}: multi-leaf index produced no root page");
        return false;
    }

    /// <summary>
    /// Build the new index's single uncompressed leaf page over <paramref name="table"/>'s committed rows through the
    /// one ISAM index key/leaf writer (<see cref="IndexEntryInsert"/>; evidence/r-q34-ddl-sweep/ix-nonuq-rows-*,
    /// uqix-rows-*, ix-cat1b-rows-chain-accdb-dao). Returns <c>(entries, distinctKeys)</c> for the new physical index's
    /// 12-byte stats block.
    /// </summary>
    private bool BuildIndexLeaf(
        TableDefinition table,
        NewIndex index,
        out byte[] leafBytes,
        out uint entryCount,
        out uint uniqueEntryCount,
        out bool duplicateUnique,
        out bool duplicateMemoUnique,
        out bool nullInDisallowOrPrimary,
        out string? failure)
    {
        if (!BuildIndexLeaf(
            table,
            index,
            out leafBytes,
            out List<byte[]>? sortedEntries,
            out entryCount,
            out uniqueEntryCount,
            out duplicateUnique,
            out duplicateMemoUnique,
            out nullInDisallowOrPrimary,
            out failure))
        {
            return false;
        }
        if (sortedEntries is not null)
        {
            failure = $"{index.Name}: existing rows exceed one compressed index leaf page (multi-leaf FOREIGN KEY index creation is not recorded)";
            return false;
        }
        return true;
    }

    private bool BuildIndexLeaf(
        TableDefinition table,
        NewIndex index,
        out byte[] leafBytes,
        out List<byte[]>? sortedEntries,
        out uint entryCount,
        out uint uniqueEntryCount,
        out bool duplicateUnique,
        out bool duplicateMemoUnique,
        out bool nullInDisallowOrPrimary,
        out string? failure)
    {
        leafBytes = EmptyLeaf(table.FirstPage);
        sortedEntries = null;
        entryCount = 0;
        uniqueEntryCount = 0;
        duplicateUnique = false;
        duplicateMemoUnique = false;
        nullInDisallowOrPrimary = false;
        failure = null;
        if (table.RowCount == 0)
        {
            return true;
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        var keyCols = new ColumnDescriptor[index.Fields.Count];
        var keySpecs = new IndexColumn[index.Fields.Count];
        for (int i = 0; i < index.Fields.Count; i++)
        {
            if (!TryMatchFieldName(index.Fields[i], colNames, out int colIdx, out string? undecided) || colIdx < 0)
            {
                failure = undecided ?? $"index {index.Name} field {index.Fields[i]} not found";
                return false;
            }
            ColumnDescriptor col = table.Columns[colIdx];
            bool desc = index.Descending is not null && index.Descending[i];
            keyCols[i] = col;
            keySpecs[i] = new IndexColumn((ushort)col.PhysicalNumber, !desc, desc ? DescendingColumnFlags : AscendingColumnFlags);
        }

        List<TraversalFailure> scanFailures = [];
        // Wave 23C: encode each row directly into a single leaf-entry buffer (key || 4-byte RowId trailer), track
        // distinct keys by their prefix without allocating a separate key array, collect entries once in pre-sized
        // storage with an ordered-input flag, and write the leaf in a single O(N) pass instead of O(N^2) TryApply.
        int initialCapacity = (int)Math.Clamp(table.RowCount, 0, 16_384);
        HashSet<byte[]> seenKeys = new(initialCapacity, EntryKeyPrefixComparer.Instance);
        List<byte[]> entries = new(initialCapacity);
        var keyValues = new NativeValue[keyCols.Length];
        uint scannedRows = 0;
        int nullKeyRows = 0;
        string? deferredDuplicateFailure = null;
        bool alreadySorted = true;
        long uncompressedEntryBytes = 0;
        var leafSource = new PageSource(_cache, _overlay);
        foreach (RowView row in RowResolver.Scan(leafSource, _d, table, _pageCount, scanFailures))
        {
            using (row)
            {
                scannedRows++;
                bool allNull = true;
                bool anyNull = false;
                for (int i = 0; i < keyCols.Length; i++)
                {
                    NativeValue v = FieldDecoder.Read(row, table, keyCols[i], leafSource, _d);
                    if (v.Kind == NativeKind.Failed)
                    {
                        failure = $"row {row.Root} column {keyCols[i].Name}: {v.Failure}";
                        return false;
                    }
                    keyValues[i] = v;
                    bool isNull = v.Kind == NativeKind.Null;
                    allNull &= isNull;
                    anyNull |= isNull;
                }
                if (index.IgnoreNull)
                {
                    if (index.DisallowNull && anyNull)
                    {
                        failure = $"{index.Name}: Null row in Required+IgnoreNulls index is not recorded (evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb records empty tables TE3..TE5 only)";
                        return false;
                    }
                    // evidence/r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb, r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-mdb:
                    // WITH IGNORE NULL omits ONLY all-Null tuples; partial-Null tuples in a 2-column ascending Long/Text index ARE stored.
                    if (allNull)
                    {
                        continue;
                    }
                    if (anyNull)
                    {
                        bool recordedPartialIgnoreNull = keyCols.Length == 2
                            && keySpecs.All(k => k.Ascending)
                            && keyCols.All(c => c.TypeCode is NativeTypes.Long or NativeTypes.Text);
                        if (!recordedPartialIgnoreNull)
                        {
                            failure = $"{index.Name}: partial-Null key in multi-column IgnoreNulls index (ACE entry rule is recorded only for 2-column ascending Long/Text in evidence/r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb and ix-existing-nulls-uniq-multi-mdb)";
                            return false;
                        }
                    }
                }
                else if (anyNull)
                {
                    if (index.PrimaryKey || index.DisallowNull)
                    {
                        nullInDisallowOrPrimary = true;
                        failure = $"{index.Name}: existing Null row in {(index.PrimaryKey ? "PRIMARY" : "DISALLOW NULL")} index (3058)";
                        return false;
                    }
                    // evidence/r-q43-schema-lval-index/ix-lval-pk-rows-accdb, ix-lval-pk-rows-mdb, ix-lval-second-uq-rows-accdb;
                    // evidence/r-q51-codecs-props-compact/dec-desc-keys-accdb, dec-desc-keys-mdb, bin-desc-keys-accdb, bin-desc-keys-mdb;
                    // evidence/r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb, ix-existing-nulls-uniq-multi-mdb;
                    // evidence/r-def-cursor-dao/create-main (T.IX_TS unique=8), evidence/r-cursor-1b/create-main (F.IX_S unique=7),
                    // evidence/r-q3-sql/create-main (T9N.IX_T9N_K unique=3 with 5 Nulls), evidence/r-q-fmt-sort/controls-accdb (T.IX_K),
                    // evidence/r-q56-dao-ddl-props/ddl-create-idx-desc-rows-mdb (IX_TND N DESC unique=3, IX_TSD S DESC unique=4, IX_TComp unique=4):
                    // r-q57-ready-gate/idx-bulk-null-unique-counts-accdb (27f3c5d004): bulk CREATE INDEX counts
                    // Null in UniqueEntryCount (= nonNullDistinct + 1) across Long, DateTime (ASC), Text (ASC/DESC), and
                    // ExtendedDateTime (ASC/DESC), including non-IGNORE NULL indexes with multiple Null rows.
                    bool recordedNull =
                        (keyCols.Length == 1 && (
                            (nullKeyRows == 0 && (
                                keyCols[0].TypeCode is NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Guid
                                || (keyCols[0].TypeCode == NativeTypes.Memo && keySpecs[0].Ascending)
                                || (!index.Unique && keyCols[0].TypeCode == NativeTypes.Numeric)))
                            || (!index.Unique && (
                                keyCols[0].TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.ExtendedDateTime or NativeTypes.Binary
                                || (keyCols[0].TypeCode == NativeTypes.DateTime && keySpecs[0].Ascending)))
                            || (keyCols[0].TypeCode == NativeTypes.Text && keySpecs[0].Ascending)
                            || (index.Unique && keyCols[0].TypeCode == NativeTypes.Long && keySpecs[0].Ascending)))
                        || (keyCols.Length == 2
                            && keyCols.All(c => c.TypeCode is NativeTypes.Long or NativeTypes.Text))
                        || (!index.Unique && keySpecs.All(k => k.Ascending)
                            && ((keyCols.Length == 2 && keyCols[0].TypeCode == NativeTypes.Double && keyCols[1].TypeCode == NativeTypes.Text)
                                || (keyCols.Length == 2 && keyCols[0].TypeCode == NativeTypes.Text
                                    && keyCols[1].TypeCode is NativeTypes.Double or NativeTypes.Currency or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Boolean)
                                || (keyCols.Length == 3 && keyCols[0].TypeCode == NativeTypes.Text && keyCols[1].TypeCode == NativeTypes.Long && keyCols[2].TypeCode == NativeTypes.Double)))
                        // r-sql-1/create-accdb-main (#462) & r-sql-1/create-mdb-main (#462): IX_AGI_gd ON AGI (g, d DESC)
                        // over populated 32-row table with 5 Null trailing d values (leading g always non-Null).
                        || (!index.Unique
                            && keyCols.Length == 2
                            && keyCols[0].TypeCode == NativeTypes.Long && keySpecs[0].Ascending
                            && keyCols[1].TypeCode == NativeTypes.Double && !keySpecs[1].Ascending
                            && keyValues[0].Kind != NativeKind.Null)
                        // evidence/r-oledb-odbc/create-accdb (da5b2f3076.a1 call 110; frozen r-oledb-odbc-accdb.accdb)
                        // and evidence/r-oledb-odbc/create-mdb (9313b42430.a1 call 110; frozen r-oledb-odbc-mdb.mdb):
                        // non-unique IX_Items_LD ON Items (L DESC, D) over populated 5-row table with 2 all-Null
                        // (NULL, NULL) rows (a2, c5) stores leaf entries FF 00 and counts them as 1 distinct key in
                        // UniqueEntryCount (= 4) in both ACCDB and Jet 4 MDB.
                        || (!index.Unique
                            && keyCols.Length == 2
                            && keyCols[0].TypeCode == NativeTypes.Long && !keySpecs[0].Ascending
                            && keyCols[1].TypeCode == NativeTypes.Double && keySpecs[1].Ascending
                            && allNull);
                    if (!recordedNull)
                    {
                        failure = $"{index.Name}: existing Null row in non-IGNORE NULL index: bulk-built UniqueEntryCount for {(nullKeyRows > 0 ? "multiple" : keyCols.Length != 1 ? "multi-column" : !keySpecs[0].Ascending ? $"DESC 0x{keyCols[0].TypeCode:X2}" : index.Unique ? $"UNIQUE 0x{keyCols[0].TypeCode:X2}" : $"0x{keyCols[0].TypeCode:X2}")} Null keys is not recorded";
                        return false;
                    }
                    nullKeyRows++;
                }
                if (deferredDuplicateFailure is not null)
                {
                    continue;
                }
                byte[]? entryBytes = IndexEntryInsert.EncodeEntryDirect(keyCols, keySpecs, keyValues, row.Root, out string? keyFailure);
                if (entryBytes is null)
                {
                    failure = $"{index.Name}: {keyFailure}";
                    return false;
                }
                bool isNewKey = seenKeys.Add(entryBytes);
                // evidence/r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-accdb, r-q54-excl-ddl-ix-cmd/ix-existing-nulls-uniq-multi-mdb:
                // in UNIQUE indexes, Null tuples (single-col Null, multi-col (Null,Null), and partial Nulls like (10,Null))
                // do NOT collide; only non-Null duplicate keys fail 3022.
                if ((index.PrimaryKey || index.Unique) && !anyNull && !isNewKey)
                {
                    if (!index.PrimaryKey && index.Unique && keyCols.Length == 1 && keyCols[0].TypeCode == NativeTypes.Memo && keySpecs[0].Ascending)
                    {
                        duplicateMemoUnique = true;
                        failure = $"{index.Name}: duplicate 255-character Memo key prefix in UNIQUE index (3022)";
                        return false;
                    }
                    duplicateUnique = true;
                    string dupMsg = $"{index.Name}: existing duplicate key in {(index.PrimaryKey ? "PRIMARY" : "UNIQUE")} index (3022)";
                    if (index.PrimaryKey || index.DisallowNull)
                    {
                        // r-q-cursor-dao/index-build-order-failure (calls #10, #20, #30) &
                        // r-q2-cursor-dao/index-null-sorts-after-duplicate (call #11):
                        // Null refusal (3058) on PRIMARY / WITH DISALLOW NULL precedes duplicate key
                        // detection (3022) regardless of insertion or key sort order; keep scanning for Null.
                        deferredDuplicateFailure ??= dupMsg;
                        continue;
                    }
                    failure = dupMsg;
                    return false;
                }
                if (alreadySorted && entries.Count > 0 && IndexKeys.Compare(entries[^1], entryBytes) >= 0)
                {
                    alreadySorted = false;
                }
                entries.Add(entryBytes);
                uncompressedEntryBytes += entryBytes.Length;
                entryCount++;
            }
        }
        if (scanFailures.Count > 0)
        {
            failure = $"table scan: {string.Join("; ", scanFailures.Select(f => $"{f.At}: {f.Predicate}"))}";
            return false;
        }
        if (scannedRows != table.RowCount)
        {
            failure = $"table scan read {scannedRows} live rows but TableDef.RowCount is {table.RowCount}";
            return false;
        }
        if (deferredDuplicateFailure is not null)
        {
            failure = deferredDuplicateFailure;
            return false;
        }
        if (index.IgnoreNull && entryCount == 0)
        {
            failure = $"{index.Name}: WITH IGNORE NULL on a populated table where every row is Null (0 entries) is not recorded (evidence/r-q34-ddl-sweep/ix-cat1b-rows-chain-accdb-dao has 2 non-Null entries)";
            return false;
        }
        if (index.Unique && keyCols.Length == 1 && keyCols[0].TypeCode == NativeTypes.Memo && nullKeyRows > 0)
        {
            // evidence/r-q44-ddl-alter-types/ixtype-memo-rows-accdb-dao and ixtype-memo-rows-mdb-dao have a Null row
            // before a 255-char duplicate prefix that fails 3022; a succeeding UNIQUE Memo index with a Null row is not recorded.
            failure = $"{index.Name}: succeeding UNIQUE Memo index containing a Null row is not recorded (evidence/r-q44-ddl-alter-types/ixtype-memo-rows-accdb-dao and evidence/r-q44-ddl-alter-types/ixtype-memo-rows-mdb-dao fail 3022 on duplicate prefix)";
            return false;
        }
        uniqueEntryCount = (uint)seenKeys.Count;
        if (entries.Count > 0)
        {
            if (!alreadySorted)
            {
                entries.Sort(static (a, b) => IndexKeys.Compare(a, b));
            }
            if (uncompressedEntryBytes <= _d.IndexPage.EntryAreaBytes)
            {
                if (!IndexPages.TryWriteEntries(leafBytes, entries, 0, _d, out string? writeFail))
                {
                    failure = $"{index.Name}: {writeFail}";
                    return false;
                }
            }
            else
            {
                int minKeyLen = int.MaxValue;
                for (int i = 0; i < entries.Count; i++)
                {
                    int keyLen = Math.Max(0, entries[i].Length - 4);
                    if (keyLen < minKeyLen)
                    {
                        minKeyLen = keyLen;
                    }
                }
                int common = entries.Count <= 1 ? 0 : Math.Min(IndexPages.CommonPrefix(entries), minKeyLen);
                long used = 0;
                for (int i = 0; i < entries.Count; i++)
                {
                    used += i == 0 ? entries[i].Length : entries[i].Length - common;
                }
                if (used <= _d.IndexPage.EntryAreaBytes)
                {
                    if (!IndexPages.TryWriteEntries(leafBytes, entries, common, _d, out string? compressedFail))
                    {
                        failure = $"{index.Name}: {compressedFail}";
                        return false;
                    }
                }
                else
                {
                    sortedEntries = entries;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Compares leaf-entry buffers by their key prefix (excluding the trailing 4-byte <see cref="RowId"/>),
    /// allowing <see cref="BuildIndexLeaf"/> to track unique keys directly on encoded entries (Wave 23C).
    /// </summary>
    private sealed class EntryKeyPrefixComparer : IEqualityComparer<byte[]>
    {
        public static EntryKeyPrefixComparer Instance { get; } = new();

        public bool Equals(byte[]? x, byte[]? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }
            if (x is null || y is null || x.Length != y.Length || x.Length < 4)
            {
                return false;
            }
            return x.AsSpan(0, x.Length - 4).SequenceEqual(y.AsSpan(0, y.Length - 4));
        }

        public int GetHashCode(byte[] obj)
        {
            var hc = new HashCode();
            hc.AddBytes(obj.AsSpan(0, Math.Max(0, obj.Length - 4)));
            return hc.ToHashCode();
        }
    }

    /// <summary>
    /// A TableDef spec with one more index (r-q11 create-primary-key and create-then-index; r-q21-ddl-types ix-*;
    /// r-q34-ddl-sweep/lval-pk-uq-alltypes-*, ix-cat1b-*, ix-nonuq-rows-*, uqix-*): physical indexes and their 12-byte
    /// stats blocks stay in creation order; logical indexes keep their creation-order <c>LogicalNumber</c> while the
    /// logical array and names are sorted in General Legacy (<c>1033/0</c>) name order (FMT1-INDEX-ENUM); per-column
    /// slot flags 0x01 ascending / 0x00 descending; physical flags 0x89 for primary key (logical type 1) or
    /// 0x80 | Unique(0x01) | IgnoreNull(0x02) | DisallowNull(0x08) (logical type 0).
    /// </summary>
    private TableDefSpec WithIndex(
        TableDefSpec spec,
        NewIndex index,
        RowLocator map,
        uint leaf,
        uint entryCount = 0,
        uint uniqueEntryCount = 0)
    {
        string[] specNames = [.. spec.Columns.Select(c => c.Name)];
        List<IndexColumn> keyCols = [];
        for (int i = 0; i < index.Fields.Count; i++)
        {
            if (!TryMatchFieldName(index.Fields[i], specNames, out int idx, out string? undecided) || idx < 0)
            {
                throw new InvalidOperationException(undecided ?? $"Unchecked index field {index.Fields[i]}.");
            }
            ColumnSpec column = spec.Columns[idx];
            bool desc = index.Descending is not null && index.Descending[i];
            keyCols.Add(new IndexColumn(column.PhysicalNumber, !desc, desc ? DescendingColumnFlags : AscendingColumnFlags));
        }
        byte flags = index.PrimaryKey
            ? PrimaryKeyIndexFlags
            : (byte)(PlainIndexFlags
                | (index.Unique ? UniqueIndexFlag : 0)
                | (index.IgnoreNull ? IgnoreNullIndexFlag : 0)
                | (index.DisallowNull ? DisallowNullIndexFlag : 0));
        var physical = new PhysicalIndexSpec(keyCols, map, leaf, flags, entryCount, uniqueEntryCount);
        var logical = new LogicalIndexSpec(
            index.Name,
            LowestUnusedLogicalIndexId(spec.LogicalIndexes),
            (uint)spec.PhysicalIndexes.Count,
            index.PrimaryKey ? _d.IndexDescriptor.PrimaryKeyType : (byte)0);
        List<LogicalIndexSpec> logicals = [.. spec.LogicalIndexes];
        if (logicals.Count == 0)
        {
            logicals.Add(logical);
        }
        else
        {
            int at = logicals.FindIndex(existing => CompareLogicalIndexNames(logical.Name, existing.Name) < 0);
            logicals.Insert(at < 0 ? logicals.Count : at, logical);
        }
        return spec with { PhysicalIndexes = [.. spec.PhysicalIndexes, physical], LogicalIndexes = logicals };
    }

    /// <summary>
    /// Validate adding <paramref name="newIndex"/> beside <paramref name="table"/>'s existing indexes
    /// (evidence/r-q34-ddl-sweep/ix-cat1b-*, ix-nonuq-rows-withpk-*, uqix-*; FMT1-INDEX-ENUM
    /// evidence/r-q-fmt-sort/index-enum-order-accdb): non-relationship 1-to-1 indexes, &lt; 32 total, no duplicate
    /// name or second primary key, and General Legacy (<c>1033/0</c>) with ASCII <c>[A-Za-z0-9_]</c> names when 2+
    /// logical indexes must be ordered.
    /// </summary>
    private bool TryFindMatchingPhysicalIndex(TableDefinition table, NewIndex index, out int physicalNumber)
    {
        physicalNumber = -1;
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        int[] targetPhysCols = new int[index.Fields.Count];
        byte[] targetColFlags = new byte[index.Fields.Count];
        for (int i = 0; i < index.Fields.Count; i++)
        {
            if (!TryMatchFieldName(index.Fields[i], colNames, out int idx, out _) || idx < 0)
            {
                return false;
            }
            targetPhysCols[i] = table.Columns[idx].PhysicalNumber;
            bool desc = index.Descending is not null && index.Descending[i];
            targetColFlags[i] = desc ? DescendingColumnFlags : AscendingColumnFlags;
        }
        byte targetFlags = index.PrimaryKey
            ? PrimaryKeyIndexFlags
            : (byte)(PlainIndexFlags
                | (index.Unique ? UniqueIndexFlag : 0)
                | (index.IgnoreNull ? IgnoreNullIndexFlag : 0)
                | (index.DisallowNull ? DisallowNullIndexFlag : 0));
        for (int p = 0; p < table.PhysicalIndexes.Count; p++)
        {
            // Restrict alias targets to plain user physical indexes (never PK or FK physical indexes:
            // evidence/r-q52-ddl-make-domain/dao-idx-delete-accdb, dao-idx-delete-mdb records IX_Alias -> IX_K).
            if (table.LogicalIndexes.Any(li => li.PhysicalNumber == p
                && (li.IndexType == _d.IndexDescriptor.PrimaryKeyType || li.IndexType == _d.IndexDescriptor.ForeignKeyType)))
            {
                continue;
            }
            PhysicalIndex existing = table.PhysicalIndexes[p];
            if (existing.Flags != targetFlags || existing.Columns.Count != targetPhysCols.Length)
            {
                continue;
            }
            bool match = true;
            for (int c = 0; c < targetPhysCols.Length; c++)
            {
                if (existing.Columns[c].PhysicalNumber != targetPhysCols[c]
                    || existing.Columns[c].Flags != targetColFlags[c])
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                physicalNumber = p;
                return true;
            }
        }
        return false;
    }

    private CompiledChange CompileCreateAliasedIndex(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        NewIndex index,
        uint physicalNumber,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return NotWritten($"{entry.Name}'s TableDef: {specFailure}");
        }
        if (PinCopy(table.FirstPage) is not { } stored || !LiveTableDefMatchesStored(stored, spec))
        {
            return NotWritten($"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)");
        }
        var logical = new LogicalIndexSpec(index.Name, LowestUnusedLogicalIndexId(spec.LogicalIndexes), physicalNumber, 0);
        List<LogicalIndexSpec> logicals = [.. spec.LogicalIndexes];
        int at = logicals.FindIndex(existing => CompareLogicalIndexNames(logical.Name, existing.Name) < 0);
        logicals.Insert(at < 0 ? logicals.Count : at, logical);
        TableDefSpec newSpec = spec with { LogicalIndexes = logicals };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return NotWritten($"{entry.Name}'s TableDef with aliased index {index.Name} needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
        }
        byte[] tdef = EncodeTableDefPreservingTail(newSpec, stored);
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(tdef), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    private CompiledChange CompileDropAliasedIndex(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    private SchemaRefusal? ExistingIndexesRefusal(
        TableDefinition table,
        NewIndex newIndex,
        SchemaRoute route = SchemaRoute.Sql,
        bool allowLogicalGap = false,
        bool allowSqlParentRelIndex = false)
    {
        bool isDao = route == SchemaRoute.Dao;
        int parentRelCount = !isDao && allowSqlParentRelIndex
            ? table.LogicalIndexes.Count(li =>
                li.IndexType == _d.IndexDescriptor.ForeignKeyType
                && li.RelatedTable != 0
                && li.RelatedTableType == ParentRelatedTableType
                && li.Name.StartsWith(".r", StringComparison.Ordinal))
            : 0;
        if (!isDao && table.LogicalIndexes.Count - parentRelCount != table.PhysicalIndexes.Count)
        {
            return new SchemaRefusal(null, "CREATE INDEX on a table with relationship or aliased logical indexes is not recorded (DDL-SWEEP-2)");
        }
        if (table.LogicalIndexes.Count >= 32)
        {
            return new SchemaRefusal(null, $"CREATE INDEX {newIndex.Name}: table already has {table.LogicalIndexes.Count} indexes (ACE limit 32)");
        }
        if (table.LogicalIndexes.Count == 0)
        {
            return null;
        }
        if (!SupportsLogicalIndexNameSortOrder())
        {
            return new SchemaRefusal(null, $"CREATE INDEX {newIndex.Name} on a table with existing indexes under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders (FMT1-INDEX-ENUM)");
        }
        int count = table.LogicalIndexes.Count;
        int physicalCount = table.PhysicalIndexes.Count;
        HashSet<int> seenLogical = [];
        bool[] seenPhysical = new bool[physicalCount];
        string[] existingNames = new string[count];
        for (int i = 0; i < count; i++)
        {
            LogicalIndex li = table.LogicalIndexes[i];
            if (li.Number < 0 || (!allowLogicalGap && li.Number >= count) || li.Number >= 32 || !seenLogical.Add(li.Number))
            {
                return new SchemaRefusal(null, "CREATE INDEX on a table with non-contiguous logical/physical index numbering (e.g. after DROP INDEX) is not recorded");
            }
            bool isAllowedSqlParentRel = !isDao
                && allowSqlParentRelIndex
                && route == SchemaRoute.Sql
                && li.IndexType == _d.IndexDescriptor.ForeignKeyType
                && li.RelatedTable != 0
                && li.RelatedTableType == ParentRelatedTableType
                && li.Name.StartsWith(".r", StringComparison.Ordinal);
            if (!isDao)
            {
                bool allowedSqlChildFk = route == SchemaRoute.Sql
                    && li.IndexType == _d.IndexDescriptor.ForeignKeyType
                    && li.RelatedTable != 0
                    && li.RelatedTableType == ChildRelatedTableType;
                if (!allowedSqlChildFk
                    && !isAllowedSqlParentRel
                    && ((li.IndexType != 0 && li.IndexType != _d.IndexDescriptor.PrimaryKeyType)
                        || li.RelatedTable != 0 || li.RelatedTableType != 0 || li.RelatedIndex != 0xFFFFFFFFu))
                {
                    return new SchemaRefusal(null, $"CREATE INDEX on a table with relationship logical index '{li.Name}' (type 0x{li.IndexType:X2}) is not recorded (DDL-SWEEP-2)");
                }
                if (li.PhysicalNumber < 0 || li.PhysicalNumber >= physicalCount)
                {
                    return new SchemaRefusal(null, "CREATE INDEX on a table with non-contiguous logical/physical index numbering (e.g. after DROP INDEX) is not recorded");
                }
                if (!isAllowedSqlParentRel)
                {
                    if (seenPhysical[li.PhysicalNumber])
                    {
                        return new SchemaRefusal(null, "CREATE INDEX on a table with non-contiguous logical/physical index numbering (e.g. after DROP INDEX) is not recorded");
                    }
                    seenPhysical[li.PhysicalNumber] = true;
                }
            }
            else if (li.PhysicalNumber < 0 || li.PhysicalNumber >= table.PhysicalIndexes.Count)
            {
                return new SchemaRefusal(null, "CREATE INDEX on a table with non-contiguous logical/physical index numbering (e.g. after DROP INDEX) is not recorded");
            }
            bool isParentRelIndex = (isDao || isAllowedSqlParentRel) && li.IndexType == _d.IndexDescriptor.ForeignKeyType && li.Name.StartsWith(".r", StringComparison.Ordinal);
            bool isSeparatedDaoFk = isDao && li.IndexType == _d.IndexDescriptor.ForeignKeyType && IsSeparatedBeforeHyphen(li.Name, newIndex.Name) && CanEncodeForLogicalIndexSort(li.Name);
            bool prevIsParentRel = i > 0
                && isDao
                && table.LogicalIndexes[i - 1].IndexType == _d.IndexDescriptor.ForeignKeyType
                && table.LogicalIndexes[i - 1].Name.StartsWith(".r", StringComparison.Ordinal);
            bool isSeparatedVersionHistory = li.IndexType == 0
                && li.Name.StartsWith("VersionHistory_", StringComparison.Ordinal)
                && IsSeparatedBeforeHyphen(li.Name, newIndex.Name)
                && (i == 0 || prevIsParentRel || IsSeparatedBeforeHyphen(table.LogicalIndexes[i - 1].Name, li.Name))
                && (i + 1 == count || IsSeparatedBeforeHyphen(li.Name, table.LogicalIndexes[i + 1].Name))
                && CanEncodeForLogicalIndexSort(li.Name);
            bool isSeparatedKorean = IsKoreanAsciiLetterIndexSort(li.Name)
                && IsKoreanAsciiLetterIndexSort(newIndex.Name)
                && LocaleTextKeys.TryCompareRecordedKoreanPrefix(li.Name, newIndex.Name, out _)
                && (i == 0 || LocaleTextKeys.TryCompareRecordedKoreanPrefix(table.LogicalIndexes[i - 1].Name, li.Name, out _))
                && (i + 1 == count || LocaleTextKeys.TryCompareRecordedKoreanPrefix(li.Name, table.LogicalIndexes[i + 1].Name, out _));
            if (!isParentRelIndex && !isSeparatedDaoFk && !isSeparatedVersionHistory && !isSeparatedKorean && !CanCompareLogicalIndexName(li.Name))
            {
                return new SchemaRefusal(null, $"logical index name '{li.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names under supported sort orders (FMT1-INDEX-ENUM Open)");
            }
            if (i > 0 && CompareLogicalIndexNames(table.LogicalIndexes[i - 1].Name, li.Name) >= 0)
            {
                return new SchemaRefusal(null, $"existing logical indexes '{table.LogicalIndexes[i - 1].Name}' and '{li.Name}' are not in supported logical index name order");
            }
            existingNames[i] = li.Name;
        }
        if (!TryMatchFieldName(newIndex.Name, existingNames, out int dupIdx, out string? dupUndecided))
        {
            return new SchemaRefusal(null, dupUndecided);
        }
        if (dupIdx >= 0)
        {
            return isDao
                ? new SchemaRefusal(3284, null)
                : new SchemaRefusal(null, $"index {newIndex.Name} already exists on the table");
        }
        bool newKoreanComparable = IsKoreanAsciiLetterIndexSort(newIndex.Name)
            && (table.LogicalIndexes.Count == 0
                || table.LogicalIndexes.All(li => IsKoreanAsciiLetterIndexSort(li.Name)
                    && LocaleTextKeys.TryCompareRecordedKoreanPrefix(li.Name, newIndex.Name, out _)));
        if (!CanCompareLogicalIndexName(newIndex.Name) && !newKoreanComparable)
        {
            return new SchemaRefusal(null, $"logical index name '{newIndex.Name}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names (plus single-weight Latin-1 letters under General 1033/0, 1033/1) under supported sort orders (FMT1-INDEX-ENUM Open)");
        }
        if (newIndex.PrimaryKey && table.LogicalIndexes.Any(li => li.IndexType == _d.IndexDescriptor.PrimaryKeyType))
        {
            return isDao
                ? new SchemaRefusal(3283, null)
                : new SchemaRefusal(null, $"index {newIndex.Name}: table already has a primary key");
        }
        return null;
    }

    private SortDescriptor? GeneralIndexNameSort() =>
        _sortOrder is { Identifier: TextSortOrder.GeneralIdentifier, Reserved: 0, Version: 0 or 1 }
            ? SortDescriptors.For(_sortOrder, out _)
            : null;

    private bool SupportsLogicalIndexNameSortOrder() =>
        GeneralIndexNameSort() is not null
        || LocaleTextKeys.IsCatalogSupported(_sortOrder);

    private bool CanEncodeForLogicalIndexSort(string name)
    {
        if (GeneralIndexNameSort() is not null)
        {
            return true;
        }
        if (!LocaleTextKeys.IsCatalogSupported(_sortOrder))
        {
            return false;
        }
        byte[] buf = new byte[LocaleTextKeys.MaxFieldBytesFor(name.Length)];
        return LocaleTextKeys.TryEncode(_sortOrder, name, ascending: true, buf, out _, TextKeyExtent.IndexedPrefix);
    }

    private bool CanCompareLogicalIndexName(string name) =>
        (IsAsciiIndexSortName(name)
            || (GeneralIndexNameSort() is { } generalSort && IsGeneralLatin1IndexSortName(name, generalSort)))
        && CanEncodeForLogicalIndexSort(name);

    /// <summary>
    /// ASCII <c>[A-Za-z0-9_]</c> plus single-weight Latin-1 letters (<c>U+00C0..U+00FF</c> with
    /// <see cref="TextRecordClass.International"/> in the active General sort descriptor, automatically excluding
    /// <c>×</c>, <c>÷</c>, <c>Æ</c>/<c>æ</c>, <c>Þ</c>/<c>þ</c>, <c>ß</c>, and under General <c>1033/1</c> the
    /// multi-weight expansions <c>Ü</c>/<c>ü</c>): admitted under General (<c>1033/0</c>, <c>1033/1</c>) per
    /// <c>evidence/r-q90-ready-gate/sort-kana-and-general97-write-keys-accdb-mdb</c> (<c>72f3b3a08e.a1</c>
    /// <c>p1-128</c>/<c>p1-256</c>/<c>p1-64</c>: <c>IX_ä &lt; IX_é &lt; PK_T</c>).
    /// </summary>
    private static bool IsGeneralLatin1IndexSortName(string name, SortDescriptor sort)
    {
        if (name.Length == 0)
        {
            return false;
        }
        foreach (char c in name)
        {
            bool isLatin1SingleLetter = c is >= '\u00C0' and <= '\u00FF'
                && sort.ClassOf(c) == TextRecordClass.International;
            if (!IsAsciiIndexSortChar(c) && !isLatin1SingleLetter)
            {
                return false;
            }
        }
        return true;
    }

    private List<LogicalIndexSpec> InsertLogicalIndexInOrder(IReadOnlyList<LogicalIndexSpec> existingLogicals, LogicalIndexSpec added)
    {
        List<LogicalIndexSpec> logicals = [.. existingLogicals];
        if (logicals.Count == 0)
        {
            logicals.Add(added);
            return logicals;
        }
        int at = logicals.FindIndex(existing => CompareLogicalIndexNames(added.Name, existing.Name) < 0);
        logicals.Insert(at < 0 ? logicals.Count : at, added);
        return logicals;
    }

    private SchemaRefusal? ValidateInternalLogicalIndexInsertion(TableDefinition table, string tableName, string newIndexName)
    {
        if (table.LogicalIndexes.Count >= 32)
        {
            return new SchemaRefusal(null, $"adding logical index '{newIndexName}' on table '{tableName}': table already has {table.LogicalIndexes.Count} logical indexes (ACE limit 32)");
        }
        if (table.LogicalIndexes.Count == 0)
        {
            return null;
        }
        if (!SupportsLogicalIndexNameSortOrder())
        {
            return new SchemaRefusal(null, $"adding logical index '{newIndexName}' on '{tableName}' with existing indexes under sort order {_sortOrder}: logical index name sort order is recorded only for General (1033/0, 1033/1) and supported LocaleTextKeys sort orders (FMT1-INDEX-ENUM)");
        }
        bool newAsciiComparable = CanCompareLogicalIndexName(newIndexName);
        bool newEncodable = newAsciiComparable || CanEncodeForLogicalIndexSort(newIndexName);
        bool newStartsAscii = newIndexName.Length > 0 && IsAsciiIndexSortChar(newIndexName[0]);
        int count = table.LogicalIndexes.Count;
        for (int i = 0; i < count; i++)
        {
            LogicalIndex li = table.LogicalIndexes[i];
            bool liIsAscii = CanCompareLogicalIndexName(li.Name);
            bool liIsParentRel = li.Name.StartsWith(".r", StringComparison.Ordinal) && CanEncodeForLogicalIndexSort(li.Name);
            bool prevIsParentRel = i > 0 && table.LogicalIndexes[i - 1].Name.StartsWith(".r", StringComparison.Ordinal);
            bool nextIsParentRel = i + 1 < count && table.LogicalIndexes[i + 1].Name.StartsWith(".r", StringComparison.Ordinal);
            bool liSeparatedFromNeighbors =
                (i == 0 || prevIsParentRel || IsSeparatedBeforeHyphen(table.LogicalIndexes[i - 1].Name, li.Name))
                && (i + 1 == count || nextIsParentRel || IsSeparatedBeforeHyphen(li.Name, table.LogicalIndexes[i + 1].Name));
            bool liSeparatedKorean = IsKoreanAsciiLetterIndexSort(li.Name)
                && IsKoreanAsciiLetterIndexSort(newIndexName)
                && LocaleTextKeys.TryCompareRecordedKoreanPrefix(li.Name, newIndexName, out _)
                && (i == 0 || LocaleTextKeys.TryCompareRecordedKoreanPrefix(table.LogicalIndexes[i - 1].Name, li.Name, out _))
                && (i + 1 == count || LocaleTextKeys.TryCompareRecordedKoreanPrefix(li.Name, table.LogicalIndexes[i + 1].Name, out _));
            bool liComparable = liIsAscii
                || liIsParentRel
                || liSeparatedKorean
                || (IsSeparatedBeforeHyphen(li.Name, newIndexName) && liSeparatedFromNeighbors && CanEncodeForLogicalIndexSort(li.Name));
            if (!liComparable)
            {
                return new SchemaRefusal(null, $"logical index name '{li.Name}' on '{tableName}': logical index name sort order is recorded only for ASCII [A-Za-z0-9_] names (plus single-weight Latin-1 letters under General 1033/0, 1033/1) under supported sort orders (FMT1-INDEX-ENUM Open)");
            }
            bool pairComparable = newAsciiComparable
                || liSeparatedKorean
                || (newEncodable && (IsSeparatedBeforeHyphen(newIndexName, li.Name) || (liIsParentRel && newStartsAscii)));
            if (!pairComparable)
            {
                return new SchemaRefusal(null, $"logical index name '{newIndexName}' on '{tableName}': logical index name sort order against '{li.Name}' is recorded only for ASCII [A-Za-z0-9_] names (plus single-weight Latin-1 letters under General 1033/0, 1033/1) or names separated before any punctuation under supported sort orders (FMT1-INDEX-ENUM Open)");
            }
            if (i > 0 && CompareLogicalIndexNames(table.LogicalIndexes[i - 1].Name, li.Name) >= 0)
            {
                return new SchemaRefusal(null, $"existing logical indexes '{table.LogicalIndexes[i - 1].Name}' and '{li.Name}' on '{tableName}' are not in supported logical index name order");
            }
            switch (FieldNameComparison.ConstraintNameLookupClashOf(li.Name, newIndexName, _sortOrder, out string? clashUndecided))
            {
                case FieldNameClash.Duplicate:
                    return new SchemaRefusal(null, $"logical index '{newIndexName}' clashes with existing logical index '{li.Name}' on '{tableName}'");
                case FieldNameClash.Undecided:
                    return new SchemaRefusal(null, clashUndecided);
            }
        }
        return null;
    }

    private int CompareLogicalIndexNames(string left, string right)
    {
        if (GeneralIndexNameSort() is { } sort)
        {
            return TextOrder.Compare(sort, left, right);
        }
        if (IsKoreanAsciiLetterIndexSort(left)
            && IsKoreanAsciiLetterIndexSort(right)
            && LocaleTextKeys.TryCompareRecordedKoreanPrefix(left, right, out int koreanCmp))
        {
            return koreanCmp;
        }
        if (LocaleTextKeys.IsCatalogSupported(_sortOrder))
        {
            byte[] bufA = new byte[LocaleTextKeys.MaxFieldBytesFor(left.Length)];
            byte[] bufB = new byte[LocaleTextKeys.MaxFieldBytesFor(right.Length)];
            if (LocaleTextKeys.TryEncode(_sortOrder, left, ascending: true, bufA, out int lenA, TextKeyExtent.IndexedPrefix)
                && LocaleTextKeys.TryEncode(_sortOrder, right, ascending: true, bufB, out int lenB, TextKeyExtent.IndexedPrefix))
            {
                return bufA.AsSpan(0, lenA).SequenceCompareTo(bufB.AsSpan(0, lenB));
            }
        }
        throw new InvalidOperationException($"Unchecked sort order {_sortOrder} when sorting logical indexes '{left}' vs '{right}'.");
    }

    /// <summary>
    /// ASCII letters, digits, and underscore: the recorded name-sort domain of <c>FMT1-INDEX-ENUM</c>
    /// (<c>evidence/r-q-fmt-sort/index-enum-order-accdb</c>: <c>_first &lt; 0_ix &lt; a_ix &lt; B_ix &lt; M_ix &lt; PK_T &lt; Z_ix</c>;
    /// other punctuation and non-ASCII letters are Open).
    /// </summary>
    private static bool IsAsciiIndexSortName(string name)
    {
        if (name.Length == 0)
        {
            return false;
        }
        foreach (char c in name)
        {
            if (!IsAsciiIndexSortChar(c))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsAsciiIndexSortChar(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';

    // evidence/r-q101-ready-gate/sort-remaining-locales-and-collations-accdb-mdb (6c8cade405.a1 after-ko-accdb p42,
    // after-ko-mdb p19): Korean 0x0412 shifts Latin letters uniformly +0x72 while leaving '_' at 2B 03, preserving
    // '_' < 'A'..'Z' logical index name ordering (IX_W < PK_T) without guessing unrecorded B-tree bytes for digits or
    // unwitnessed letters.
    private bool IsKoreanAsciiLetterIndexSort(string name)
    {
        if (_sortOrder is not { Identifier: LocaleTextKeys.KoreanId, Reserved: 0, Version: 0 } || name.Length == 0)
        {
            return false;
        }
        foreach (char c in name)
        {
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_'))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Admits an ASCII hyphenated DAO Relation name (e.g. <c>R_update-cascade</c>, <c>R_delete-cascade</c> in
    /// <c>evidence/r-fix-expr-sql/fk-actions-dao-relations</c> calls 64–70, 119–125) under General collation when every
    /// existing logical index on the child table separates from <paramref name="name"/> strictly before any hyphen,
    /// using only ASCII <c>[A-Za-z0-9_]</c> characters whose sort order is decided by <c>FMT1-INDEX-ENUM</c>.
    /// Neighbours whose relative order would depend on where <c>'-'</c> sorts against <c>'_'</c>/<c>'0'</c>/<c>'a'</c>
    /// remain refused.
    /// </summary>
    private bool CanCompareHyphenatedDaoFkNameAgainstExisting(string name, TableDefinition? childTable)
    {
        if (childTable is null
            || GeneralIndexNameSort() is null
            || name.Length == 0
            || name[0] == '-'
            || name[^1] == '-'
            || name.Contains("--", StringComparison.Ordinal))
        {
            return false;
        }
        bool hasHyphen = false;
        foreach (char c in name)
        {
            if (c == '-')
            {
                hasHyphen = true;
            }
            else if (!IsAsciiIndexSortChar(c))
            {
                return false;
            }
        }
        if (!hasHyphen)
        {
            return false;
        }
        foreach (LogicalIndex existing in childTable.LogicalIndexes)
        {
            if (!IsSeparatedBeforeHyphen(name, existing.Name))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsSeparatedBeforeHyphen(string left, string right)
    {
        int minLen = Math.Min(left.Length, right.Length);
        for (int i = 0; i < minLen; i++)
        {
            char a = left[i];
            char b = right[i];
            if (!IsAsciiIndexSortChar(a) || !IsAsciiIndexSortChar(b))
            {
                return false;
            }
            if (char.ToUpperInvariant(a) != char.ToUpperInvariant(b))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class ByteArrayEqualityComparer : IEqualityComparer<byte[]>
    {
        public static readonly ByteArrayEqualityComparer Instance = new();

        public bool Equals(byte[]? x, byte[]? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.AsSpan().SequenceEqual(y));

        public int GetHashCode(byte[] obj)
        {
            var hash = new HashCode();
            hash.AddBytes(obj);
            return hash.ToHashCode();
        }
    }

    /// <summary>
    /// Validate an index against the recorded shapes (r-q11, r-q21-ddl-types, r-q44-ddl-alter-types/ixtype-*): valid name,
    /// 1–2 distinct Long or Text columns (or single-column Double, DateTime, GUID ASC/DESC, or ascending Memo for
    /// <c>CREATE [UNIQUE] INDEX</c> without PRIMARY/DISALLOW NULL/IGNORE NULL), recorded option combinations (no WITH PRIMARY
    /// + DISALLOW/IGNORE NULL, no DISALLOW NULL + IGNORE NULL).
    /// </summary>
    private SchemaRefusal? IndexRefusal(NewIndex index, IReadOnlyList<(string Name, byte TypeCode, bool IsCalculated, bool IsFixedText)> fields, bool allowText, bool allowExtendedCreateIndexTypes = false, SchemaRoute route = SchemaRoute.Sql)
    {
        bool isDao = route == SchemaRoute.Dao;
        if (!IsValidName(index.Name))
        {
            return isDao
                ? new SchemaRefusal(3125, null)
                : new SchemaRefusal(null, $"index name {index.Name}: an invalid index name's error is not recorded");
        }
        if (index.PrimaryKey && (index.DisallowNull || index.IgnoreNull))
        {
            return new SchemaRefusal(null, $"index {index.Name} combines WITH PRIMARY with DISALLOW/IGNORE NULL (not recorded in r-q21-ddl-types)");
        }
        if (!isDao && index.DisallowNull && index.IgnoreNull)
        {
            return new SchemaRefusal(null, $"index {index.Name} combines DISALLOW NULL and IGNORE NULL (not recorded in r-q21-ddl-types)");
        }
        bool allAsc = index.Descending is null || index.Descending.All(d => !d);
        bool sqlNonUniqueAsc = route == SchemaRoute.Sql
            && !index.Unique
            && !index.PrimaryKey
            && !index.DisallowNull
            && !index.IgnoreNull
            && allAsc;
        if (index.Fields.Count is < 1 or > 10)
        {
            return isDao && index.Fields.Count == 0
                ? new SchemaRefusal(3264, null)
                : new SchemaRefusal(null, $"index {index.Name} of {index.Fields.Count} fields (r-q11/r-q21 record 1–2 field indexes; r-q58/r-q61 record supported 3-column SQL indexes; r-q86 records 4–10-column ascending Long SQL CREATE INDEX)");
        }
        if (index.Descending is not null && index.Descending.Count != index.Fields.Count)
        {
            return new SchemaRefusal(null, $"index {index.Name} Descending length {index.Descending.Count} does not match Fields length {index.Fields.Count}");
        }
        string[] fieldNames = [.. fields.Select(f => f.Name)];
        List<string> seen = [];
        var matchedFields = new (string Name, byte TypeCode, bool IsCalculated, bool IsFixedText)[index.Fields.Count];
        for (int i = 0; i < index.Fields.Count; i++)
        {
            string fieldName = index.Fields[i];
            if (!TryMatchFieldName(fieldName, seen, out int seenIdx, out string? dupUndecided))
            {
                return new SchemaRefusal(null, dupUndecided);
            }
            if (seenIdx >= 0)
            {
                return isDao
                    ? new SchemaRefusal(3285, null)
                    : new SchemaRefusal(null, $"index {index.Name} repeats field {fieldName}");
            }
            seen.Add(fieldName);
            if (!TryMatchFieldName(fieldName, fieldNames, out int matchedIdx, out string? lookupUndecided))
            {
                return new SchemaRefusal(null, lookupUndecided);
            }
            if (matchedIdx < 0)
            {
                return isDao
                    ? new SchemaRefusal(3409, fieldName)
                    : new SchemaRefusal(null, $"index {index.Name} names field {fieldName}, which the table does not have once (ACE's refusal is not recorded)");
            }
            matchedFields[i] = fields[matchedIdx];
        }
        bool allowed3ColLong = index.Fields.Count == 3
            && !index.PrimaryKey
            && !index.DisallowNull
            && !index.IgnoreNull
            && route == SchemaRoute.Sql
            && matchedFields.All(f => f.TypeCode == NativeTypes.Long);
        bool allowed3ColTextLongDouble = index.Fields.Count == 3
            && sqlNonUniqueAsc
            && matchedFields[0].TypeCode == NativeTypes.Text
            && matchedFields[1].TypeCode == NativeTypes.Long
            && matchedFields[2].TypeCode == NativeTypes.Double;
        // evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb (1eef0c664e.a1 after-t3pk page 48):
        // named 3-column ascending SQL PRIMARY KEY on (Long, Short, Text) columns.
        bool allowed3ColSqlPk = index.Fields.Count == 3
            && index.PrimaryKey
            && !index.Unique
            && !index.DisallowNull
            && !index.IgnoreNull
            && allAsc
            && route == SchemaRoute.Sql
            && !allowExtendedCreateIndexTypes
            && matchedFields.All(f => f.TypeCode is NativeTypes.Long or NativeTypes.Integer or NativeTypes.Text);
        // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1 calls 15, 167 UQ_U3_XYZ),
        // evidence/r-q128-ddl-targeted/unique-create-and-alter-{dao,ado}-{accdb,mdb}:
        // ascending 1-3 column SQL & ADO UNIQUE constraints/indexes over Long, Text, DateTime, Currency, Double, Guid.
        bool allowedTargetedUnique = !index.PrimaryKey
            && index.Unique
            && !index.DisallowNull
            && !index.IgnoreNull
            && allAsc
            && route is SchemaRoute.Sql or SchemaRoute.Ado
            && index.Fields.Count is >= 1 and <= 3
            && (!allowExtendedCreateIndexTypes || !index.IsGeneratedName || index.Fields.Count == 1)
            && matchedFields.All(static f => f.TypeCode is NativeTypes.Long or NativeTypes.Text or NativeTypes.DateTime or NativeTypes.Currency or NativeTypes.Double or NativeTypes.Guid);
        bool allowed3ColSqlUnique = index.Fields.Count == 3 && allowedTargetedUnique;
        if (index.Fields.Count == 3 && !allowed3ColLong && !allowed3ColTextLongDouble && !allowed3ColSqlPk && !allowed3ColSqlUnique)
        {
            return new SchemaRefusal(null, $"index {index.Name} of {index.Fields.Count} fields (r-q11/r-q21 record 1–2 field indexes; r-q58/r-q61/r-q82/r-q104/r-q128 record supported 3-column indexes)");
        }
        // evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb (7eededa746.a1 p0 -> p1: IX_W10 on W10(C1..C10)),
        // evidence/r-def-expr-sql/ddl-name-and-size-limits (24eb350589.a1 call 102: IX_W10 on Wi(c1..c10)):
        // non-unique ascending 4..10-column Long SQL CREATE INDEX (shared ACCDB / empty table gated in CreateIndex).
        bool allowedWideSqlLong = index.Fields.Count is >= 4 and <= 10
            && sqlNonUniqueAsc
            && allowExtendedCreateIndexTypes
            && matchedFields.All(f => f.TypeCode == NativeTypes.Long);
        if (index.Fields.Count >= 4 && !allowedWideSqlLong)
        {
            return new SchemaRefusal(null, $"index {index.Name} of {index.Fields.Count} fields (4–10 field indexes are recorded only for shared ACCDB SQL non-unique ascending Long CREATE INDEX: evidence/r-q86-ready-gate/ddl-10col-index-and-32index-multipage-accdb)");
        }
        for (int i = 0; i < matchedFields.Length; i++)
        {
            string fieldName = index.Fields[i];
            if (matchedFields[i].IsCalculated)
            {
                return new SchemaRefusal(null, $"index {index.Name} on calculated column '{fieldName}' is not recorded");
            }
            if (matchedFields[i].IsFixedText)
            {
                return new SchemaRefusal(null, $"index {index.Name} on fixed-layout NCHAR/Text column '{fieldName}' is not recorded (evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl d131660665.a1 AnsiT1 records unindexed NCHAR only)");
            }
            byte tc = matchedFields[i].TypeCode;
            if (tc == NativeTypes.Long || (allowText && tc == NativeTypes.Text))
            {
                continue;
            }
            if (allowedTargetedUnique)
            {
                continue;
            }
            if (tc == NativeTypes.Integer
                && !allowExtendedCreateIndexTypes
                && route == SchemaRoute.Sql
                && index.PrimaryKey
                && (index.Fields.Count == 1 || allowed3ColSqlPk)
                && allAsc)
            {
                // evidence/r-def-cat-txn/cat-rel-type-pairs (faee8cb732.a1 #7),
                // evidence/r-q82-ready-gate/ddl-short-pk-3col-pk-and-notnull-double-accdb (1eef0c664e.a1 TShortPk, TSmallIntPk, T3Pk),
                // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1 ShortParent).
                continue;
            }
            if (tc == NativeTypes.Guid
                && !allowExtendedCreateIndexTypes
                && route == SchemaRoute.Sql
                && index.PrimaryKey
                && index.Fields.Count == 1
                && allAsc)
            {
                // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1 call 11: GuidParent).
                continue;
            }
            if (tc == NativeTypes.DateTime
                && !allowExtendedCreateIndexTypes
                && route == SchemaRoute.Sql
                && !index.DisallowNull
                && !index.IgnoreNull
                && allAsc)
            {
                // evidence/r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb (eec9a5ae3a.a1 calls 11-15, 132-136):
                // SQL CREATE TABLE PK on (DateTime) named, (Long, DateTime) named/unnamed, (Text, DateTime) named;
                // SQL CREATE TABLE named UNIQUE on (DateTime) and (Text, DateTime).
                bool allowedCreateTableDateTimePk = index.PrimaryKey
                    && !index.Unique
                    && ((index.Fields.Count == 1 && !index.IsGeneratedName)
                        || (index.Fields.Count == 2 && matchedFields[0].TypeCode == NativeTypes.Long && matchedFields[1].TypeCode == NativeTypes.DateTime)
                        || (index.Fields.Count == 2 && !index.IsGeneratedName && matchedFields[0].TypeCode == NativeTypes.Text && matchedFields[1].TypeCode == NativeTypes.DateTime));
                bool allowedCreateTableDateTimeUnique = !index.PrimaryKey
                    && index.Unique
                    && !index.IsGeneratedName
                    && (index.Fields.Count == 1
                        || (index.Fields.Count == 2 && matchedFields[0].TypeCode == NativeTypes.Text && matchedFields[1].TypeCode == NativeTypes.DateTime));
                if (allowedCreateTableDateTimePk || allowedCreateTableDateTimeUnique)
                {
                    continue;
                }
            }
            if (tc == NativeTypes.Memo
                && !allowExtendedCreateIndexTypes
                && route == SchemaRoute.Sql
                && index.Fields.Count == 1
                && !index.IsGeneratedName
                && !index.DisallowNull
                && !index.IgnoreNull
                && allAsc
                && (index.PrimaryKey != index.Unique)
                && fields.Count == 1)
            {
                // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 calls 72 MI3, 74 MI4, 76 MI5; frozen r-sort-3b-memo-index-ddl.accdb p53, p56, p59):
                // shared ACCDB SQL single-column Memo CREATE TABLE with named ascending PRIMARY KEY or UNIQUE constraint.
                continue;
            }
            if (allowExtendedCreateIndexTypes && tc is NativeTypes.Double or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Memo
                or NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt or NativeTypes.ExtendedDateTime
                or NativeTypes.Currency or NativeTypes.Boolean)
            {
                bool ascSingle = index.Fields.Count == 1 && !(index.Descending is { Count: > 0 } && index.Descending[0]);
                bool allowedDoubleIgnoreNull = tc == NativeTypes.Double && index.IgnoreNull && !index.PrimaryKey && !index.DisallowNull && ascSingle
                    && (!index.Unique || route == SchemaRoute.Dao);
                bool allowedMixedLongDouble = tc == NativeTypes.Double && index.Fields.Count == 2 && !index.PrimaryKey && !index.Unique && !index.DisallowNull && !index.IgnoreNull
                    && index.Descending is { Count: 2 }
                    && ((index.Descending[0] && !index.Descending[1])
                        || (route == SchemaRoute.Sql && !index.Descending[0] && index.Descending[1]))
                    && matchedFields[0].TypeCode == NativeTypes.Long
                    && matchedFields[1].TypeCode == NativeTypes.Double;
                bool allowedTextAscDateTimeDesc = tc == NativeTypes.DateTime && route == SchemaRoute.Sql
                    && index.Fields.Count == 2 && !index.PrimaryKey && !index.Unique && !index.DisallowNull && !index.IgnoreNull
                    && index.Descending is { Count: 2 } && !index.Descending[0] && index.Descending[1]
                    && matchedFields[0].TypeCode == NativeTypes.Text
                    && matchedFields[1].TypeCode == NativeTypes.DateTime;
                // evidence/r-q105-ready-gate/ddl-datetime-and-composite-pk-index-accdb-mdb (eec9a5ae3a.a1 calls 21, 23, 25, 142, 144, 146):
                // IX_Ser_Day_Desc (Long ASC, DateTime DESC) and ALTER TABLE ADD CONSTRAINT PK_TAlt / UQ_TAltUq (Long, DateTime).
                bool allowedLongAscDateTimeDesc = tc == NativeTypes.DateTime && route == SchemaRoute.Sql
                    && index.Fields.Count == 2 && !index.PrimaryKey && !index.Unique && !index.DisallowNull && !index.IgnoreNull
                    && index.Descending is { Count: 2 } && !index.Descending[0] && index.Descending[1]
                    && matchedFields[0].TypeCode == NativeTypes.Long
                    && matchedFields[1].TypeCode == NativeTypes.DateTime;
                bool allowedAlterLongDateTimeConstraint = tc == NativeTypes.DateTime && route == SchemaRoute.Sql
                    && index.Fields.Count == 2 && !index.IsGeneratedName && !index.DisallowNull && !index.IgnoreNull
                    && allAsc
                    && (index.PrimaryKey != index.Unique)
                    && matchedFields[0].TypeCode == NativeTypes.Long
                    && matchedFields[1].TypeCode == NativeTypes.DateTime;
                bool allowedDoubleTextAsc = tc == NativeTypes.Double && index.Fields.Count == 2 && sqlNonUniqueAsc
                    && matchedFields[0].TypeCode == NativeTypes.Double
                    && matchedFields[1].TypeCode == NativeTypes.Text;
                // evidence/r-sort-3b/memo-index-ddl (0507afe592.a1 calls 66 IX_TKMK, 68 IX_MKTK; frozen r-sort-3b-memo-index-ddl.accdb p50, p51):
                // ACCDB SQL non-unique ascending 2-column (Text, Memo) and (Memo, Text) CREATE INDEX.
                bool allowedMixedTextMemo = tc == NativeTypes.Memo && index.Fields.Count == 2 && sqlNonUniqueAsc
                    && ((matchedFields[0].TypeCode == NativeTypes.Text && matchedFields[1].TypeCode == NativeTypes.Memo)
                        || (matchedFields[0].TypeCode == NativeTypes.Memo && matchedFields[1].TypeCode == NativeTypes.Text));
                // evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb (63802b5fea.a1
                // calls 321-325, 332-336, 378-382, 389-393; hxa, hxm):
                // ACCDB & Jet 4 MDB SQL non-unique ascending 2-column CREATE INDEX on (Text, Double|Currency|DateTime|Guid|YesNo).
                bool allowed2ColMixedTextPartner = index.Fields.Count == 2 && sqlNonUniqueAsc
                    && matchedFields[0].TypeCode == NativeTypes.Text
                    && matchedFields[1].TypeCode is NativeTypes.Double or NativeTypes.Currency or NativeTypes.DateTime or NativeTypes.Guid or NativeTypes.Boolean;
                if (!allowedMixedLongDouble && !allowedTextAscDateTimeDesc && !allowedLongAscDateTimeDesc
                    && !allowedAlterLongDateTimeConstraint && !allowedDoubleTextAsc && !allowedMixedTextMemo
                    && !allowed2ColMixedTextPartner
                    && !(tc == NativeTypes.Double && allowed3ColTextLongDouble)
                    && (tc == NativeTypes.Boolean || index.Fields.Count != 1 || index.PrimaryKey || index.DisallowNull || (index.IgnoreNull && !allowedDoubleIgnoreNull)))
                {
                    return new SchemaRefusal(null, $"index {index.Name} on field {fieldName} (0x{tc:X2}) with multi-column or PRIMARY/DISALLOW NULL/IGNORE NULL options is not recorded (r-q44/r-q47/r-q49/r-q51/r-q59/r-q61/r-q105/r-sort-3b record supported options only)");
                }
                bool desc = index.Descending is not null && index.Descending[i];
                if (tc == NativeTypes.Memo && desc && (route != SchemaRoute.Sql || index.Unique || index.PrimaryKey || index.DisallowNull || index.IgnoreNull || index.Fields.Count != 1))
                {
                    return new SchemaRefusal(null, $"descending index {index.Name} on Memo field {fieldName} outside non-unique single-column ACCDB SQL CREATE INDEX is not recorded (evidence/r-sort-3b/memo-index-ddl records non-unique single-column DESC only)");
                }
                if (tc is NativeTypes.Numeric or NativeTypes.Binary or NativeTypes.BigInt && index.Unique)
                {
                    return new SchemaRefusal(null, $"UNIQUE index {index.Name} on field {fieldName} (0x{tc:X2}) is not recorded (r-q47/r-q51 record non-unique ASC/DESC only)");
                }
                if (tc == NativeTypes.ExtendedDateTime && index.Unique && desc)
                {
                    return new SchemaRefusal(null, $"descending UNIQUE index {index.Name} on DateTime2 field {fieldName} is not recorded (evidence/r-q49-dt2-draftprops/dt2-unique-index-accdb records ascending UNIQUE only)");
                }
                continue;
            }
            if ((isDao || route == SchemaRoute.Sql) && tc == NativeTypes.Ole)
            {
                // evidence/r-q-cursor-dao/index-nonindexable-types (call #31 ixs.Append(IxDaoO) on Ob(O LONGBINARY));
                // evidence/r-q60-ready-gate/dao-indexes-flags-and-nonindexable-accdb (TE IX_DaoOle, TP IX_PopOle, TP IX_SqlOle):
                // Both DAO Indexes.Append and SQL CREATE INDEX reject LONGBINARY/OLE Object fields with 3409 ("Invalid field definition ...").
                return new SchemaRefusal(3409, fieldName);
            }
            return new SchemaRefusal(null, $"index {index.Name} on field {fieldName} of native type 0x{tc:X2} (r-q11/r-q21/r-q44 record Long{(allowText ? ", Text" : "")}{(allowExtendedCreateIndexTypes ? ", Double, DateTime, GUID, and Memo" : "")} keys)");
        }
        return null;
    }

    private byte[] EmptyLeaf(uint owner)
    {
        byte[] leaf = new byte[_d.PageSize];
        IndexPages.InitializeLeaf(leaf, owner, _d);
        return leaf;
    }

    private bool TryBuildDraftIndexesPlan(
        string tableName,
        IReadOnlyList<NewIndex> draftIndexes,
        IReadOnlyList<uint> leafPages,
        out List<PageEdit> edits,
        out List<LockResource> footprint,
        out string? failure)
    {
        edits = [];
        footprint = [];
        failure = null;
        if (FindTable(tableName) is not { } entry)
        {
            failure = $"table '{tableName}' was not found";
            return false;
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            failure = tableFail ?? $"table '{tableName}' could not be read";
            return false;
        }
        if (table.Segments.Count != 1)
        {
            failure = $"{entry.Name}'s TableDef spans {table.Segments.Count} pages";
            return false;
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            failure = specFailure ?? $"{entry.Name}'s TableDef could not be converted";
            return false;
        }
        if (PinCopy(table.FirstPage) is not { } storedSingle || !LiveTableDefMatchesStored(storedSingle, spec))
        {
            failure = $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its live re-encoding does not reproduce";
            return false;
        }
        if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } mapPage)
        {
            failure = $"{entry.Name}'s maps are not on one readable map page";
            return false;
        }
        if (!TryValidateSinglePageTableMaps(entry, table, mapPage, enforceMapRowLimit: true, out string? mapValidationFail))
        {
            failure = mapValidationFail;
            return false;
        }
        byte[] updatedMap = mapPage.ToArray();
        ulong baseSlot = _d.DataPage.RowCount.Read(updatedMap);
        TableDefSpec updatedSpec = spec;
        for (int i = 0; i < draftIndexes.Count; i++)
        {
            uint leaf = leafPages[i];
            if (leaf >= InlineMapPageLimit)
            {
                failure = $"draft index leaf page {leaf} reaches inline map limit ({InlineMapPageLimit})";
                return false;
            }
            byte[] mapRow = MapDeclaration.EncodeInline(0, [leaf], _d);
            if (!DataPages.TryAppendRow(updatedMap, mapRow, _d, out byte actualSlot, out string? appendFail)
                || actualSlot != (byte)(baseSlot + (ulong)i))
            {
                failure = appendFail ?? $"map row for draft index '{draftIndexes[i].Name}' landed at slot {actualSlot}";
                return false;
            }
            updatedSpec = WithIndex(updatedSpec, draftIndexes[i], new RowLocator(table.OwnedMap.Page, actualSlot), leaf, entryCount: 0, uniqueEntryCount: 0);
            edits.Add(new PageEdit(leaf, new WholePage(EmptyLeaf(table.FirstPage)), PageRole.Index));
            footprint.Add(new LockResource(leaf, LockPurpose.IndexLeaf));
        }
        int encodedLen = EncodedTableDefLength(updatedSpec);
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        if (encodedLen > maxSinglePage)
        {
            failure = $"{entry.Name}'s TableDef with {draftIndexes.Count} draft index(es) needs {encodedLen} bytes (single-page max {maxSinglePage})";
            return false;
        }
        byte[] tdef = EncodeTableDefPreservingTail(updatedSpec, storedSingle);
        edits.Add(new PageEdit(table.OwnedMap.Page, new WholePage(updatedMap), PageRole.Map));
        footprint.Add(new LockResource(table.OwnedMap.Page, LockPurpose.Map));
        edits.Add(new PageEdit(table.FirstPage, new WholePage(tdef), PageRole.Catalog));
        footprint.Add(new LockResource(table.FirstPage, LockPurpose.TableDef));
        return true;
    }

    private SchemaOutcome AttachExclusiveDraftIndexes(
        TransactionCoordinator workspace,
        string tableName,
        IReadOnlyList<NewIndex> draftIndexes)
    {
        if (FindTable(tableName) is not { } entry)
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"table '{tableName}' was not found"), _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, tableFail ?? $"table '{tableName}' could not be read"), _pageCount);
        }
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAttachExclusiveDraftIndexes(p, entry, table, draftIndexes, out extent));
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    private CompiledChange CompileAttachExclusiveDraftIndexes(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        IReadOnlyList<NewIndex> draftIndexes,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount);
        uint[] leafPages = new uint[draftIndexes.Count];
        for (int i = 0; i < draftIndexes.Count; i++)
        {
            if (work.Allocate(allocator) is not { } leaf)
            {
                return work.NotWritten();
            }
            leafPages[i] = leaf;
        }
        if (!TryBuildDraftIndexesPlan(entry.Name, draftIndexes, leafPages, out List<PageEdit> edits, out _, out string? planFail))
        {
            return NotWritten(planFail ?? "draft index plan failed");
        }
        foreach (PageEdit edit in edits)
        {
            if (!work.Apply(edit))
            {
                return work.NotWritten();
            }
        }
        extent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        return work.Change(
            _cache,
            [],
            allocatedGlobalMapPages: [.. allocator.AllocatedPages],
            baseExtentPages: Math.Max(_pageCount, allocator.ExtentPages));
    }

    /// <summary>
    /// Exact 38-character ASCII braced GUID relation name (<c>{xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx}</c>), recorded in
    /// <c>evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order</c> (<c>5b8e327f08.a1</c>
    /// calls 24–47, <c>RelC</c> page 52: <c>_Under &lt; {11111111-1111-1111-1111-111111111111} &lt; A_Rel &lt; M_Rel &lt; PK_RelC</c>).
    /// </summary>
    private static bool IsBracedGuidRelationName(string name)
    {
        if (name.Length != 38
            || name[0] != '{'
            || name[37] != '}'
            || name[9] != '-'
            || name[14] != '-'
            || name[19] != '-'
            || name[24] != '-')
        {
            return false;
        }
        for (int i = 1; i < 37; i++)
        {
            if (i is 9 or 14 or 19 or 24)
            {
                continue;
            }
            char c = name[i];
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }
        return true;
    }

    private bool IsRecordedBracedGuidNeighbour(string otherName) =>
        CanCompareLogicalIndexName(otherName)
        && otherName.Length > 0
        && (otherName[0] == '_' || (otherName[0] >= 'A' && otherName[0] <= 'Z') || (otherName[0] >= 'a' && otherName[0] <= 'z'));

    /// <summary>
    /// Admits an ACCDB General 1033/0 braced-GUID DAO Relation name against existing logical indexes on
    /// <paramref name="childTable"/> whose names are ASCII <c>[A-Za-z0-9_]</c> starting with <c>'_'</c> or
    /// <c>[A-Za-z]</c> (<c>5b8e327f08.a1</c> <c>RelC</c>: <c>_Under &lt; {1111...} &lt; A_Rel &lt; M_Rel &lt; PK_RelC</c>).
    /// Neighbours whose order against <c>'{'</c> or another braced GUID is unrecorded (digit-leading names, other
    /// punctuation, or a second braced GUID on the same child table) remain refused.
    /// </summary>
    private bool CanCompareBracedGuidDaoFkNameAgainstExisting(string name, TableDefinition? childTable, bool isJet4Mdb)
    {
        if (isJet4Mdb
            || childTable is null
            || _sortOrder is not { Identifier: TextSortOrder.GeneralIdentifier, Reserved: 0, Version: 0 }
            || !IsBracedGuidRelationName(name))
        {
            return false;
        }
        foreach (LogicalIndex existing in childTable.LogicalIndexes)
        {
            if (!IsRecordedBracedGuidNeighbour(existing.Name))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Admits an existing braced-GUID FK logical index on <paramref name="childTable"/> when adding a subsequent
    /// ACCDB General 1033/0 DAO Relation whose name starts with <c>'_'</c> or <c>[A-Za-z]</c> (<c>5b8e327f08.a1</c>
    /// calls 33–47: <c>_Under</c> and <c>A_Rel</c> appended after <c>{11111111-1111-1111-1111-111111111111}</c>).
    /// </summary>
    private bool CanCompareExistingBracedGuidDaoFkIndex(LogicalIndex li, TableDefinition childTable, string incomingFkName, bool isJet4Mdb)
    {
        if (isJet4Mdb
            || _sortOrder is not { Identifier: TextSortOrder.GeneralIdentifier, Reserved: 0, Version: 0 }
            || li.IndexType != _d.IndexDescriptor.ForeignKeyType
            || !IsBracedGuidRelationName(li.Name)
            || !IsRecordedBracedGuidNeighbour(incomingFkName))
        {
            return false;
        }
        foreach (LogicalIndex other in childTable.LogicalIndexes)
        {
            if (ReferenceEquals(other, li))
            {
                continue;
            }
            if (!IsRecordedBracedGuidNeighbour(other.Name))
            {
                return false;
            }
        }
        return true;
    }
}
