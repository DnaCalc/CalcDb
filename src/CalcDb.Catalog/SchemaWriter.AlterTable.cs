using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

public sealed partial class SchemaWriter
{
    /// <summary>
    /// SQL/ADO <c>ALTER TABLE ... ADD COLUMN ...</c> (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/add-*</c>,
    /// <c>ext-bigint-alter-accdb-dao</c>, <c>ext-datetime2-alter-accdb-dao</c>,
    /// <c>evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-*</c>):
    /// appends one column block at <c>PhysicalNumber = ColumnId = MaxColumns</c> (updating <c>MaxColumns</c>,
    /// <c>ColumnCount</c>, and <c>VariableColumns</c>), appends two empty inline map rows for <c>Memo</c>, upgrades
    /// page 0 offset 20 and writes <c>FCMin*Ver</c> <c>LvProp</c> for ACCDB <c>BIGINT</c>/<c>DATETIME2</c>, writes
    /// <c>Required</c> and/or ADO <c>DefaultValue</c> incrementally to <c>MSysObjects.LvProp</c> (without backfilling
    /// existing data pages), and updates <c>MSysObjects.DateUpdate</c>.
    /// </summary>
    public SchemaOutcome AlterAddColumn(TransactionCoordinator workspace, AlterAddColumnRequest request, ulong dateUpdateBits, Func<int, bool>? acceptsError = null)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 2 || (workspace.Depth == 2 && (isJet4Mdb || request.Route != SchemaRoute.Sql || request.Field.Type != NewFieldType.Long)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: ALTER TABLE ADD COLUMN inside nested BeginTrans (depth > 2, or non-ACCDB / non-SQL / non-Long depth 2) is not recorded"), default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            // evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb (12304ba162.a1: Extra TEXT(20), ACCDB & Jet 4 MDB),
            // evidence/r-q98-ready-gate/ddl-txn-addcol-createindex-parent-table-rollback-commit-accdb-mdb (b5b92e02aa.a1: Z LONG, ACCDB & Jet 4 MDB),
            // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 19, 30, 46, 61, 273),
            // evidence/r-txn-1/ddl-alter-index-drop-rollback (5e3982acf6.a1: Z LONG, ACCDB),
            // evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb (d02599cf7d.a1 call 84: ADO Extra TEXT(10), ACCDB),
            // and evidence/r-oledb-odbc/txn-ddl-rollback (a6ef84f627.a1 & b6e0df0330.a1 calls 13, 61: ADO Extra1/Extra2 TEXT(5), ACCDB):
            // depth-1 shared SQL single-column nullable Text or Long (ACCDB/MDB), depth-2 shared ACCDB SQL nullable Long,
            // and depth-1 shared ACCDB ADO single-column nullable Text, without inline constraints/defaults/ext.
            NewField d1Field = request.Field;
            bool admittedD1RouteAndType = request.Route == SchemaRoute.Sql
                ? (workspace.Depth == 1 ? d1Field.Type is NewFieldType.Text or NewFieldType.Long : (!isJet4Mdb && d1Field.Type == NewFieldType.Long))
                : (workspace.Depth == 1 && request.Route == SchemaRoute.Ado && !isJet4Mdb && d1Field.Type == NewFieldType.Text);
            if (!admittedD1RouteAndType
                || workspace.IsExclusiveSession(_cache)
                || workspace.TryPeekDeferredCatalogCommit(_cache, out _)
                || request.AdditionalFields is { Count: > 0 }
                || request.InlineUniqueIndex is not null
                || request.InlineForeignKey is not null
                || d1Field.Required
                || d1Field.DefaultValue is not null
                || d1Field.FixedLayout
                || d1Field.AllowZeroLength
                || d1Field.UnicodeCompression
                || d1Field.Seed is not null
                || d1Field.Increment is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: ALTER TABLE ADD COLUMN inside BeginTrans is recorded only for shared SQL single-column nullable Text or Long (ACCDB/MDB), or shared ACCDB ADO single-column nullable Text, without constraints or defaults (evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb, evidence/r-q98-ready-gate/ddl-txn-addcol-createindex-parent-table-rollback-commit-accdb-mdb, evidence/r-oledb-odbc/txn-ddl-rollback)"), default, _pageCount);
            }
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AlterAddColumn while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AlterAddColumn on {request.Route} route is not recorded"), default, _pageCount);
        }
        if (FlushPendingDaoDropColumn(workspace, out bool flushedAddDaoDrop, out CatalogSnapshot activeAddCatalog) is { } addFlushFail)
        {
            return addFlushFail;
        }
        return WithFlushedDaoDrop(
            AlterAddColumnCore(workspace, request, dateUpdateBits, acceptsError, isJet4Mdb, activeAddCatalog),
            flushedAddDaoDrop);
    }

    private SchemaOutcome AlterAddColumnCore(
        TransactionCoordinator workspace,
        AlterAddColumnRequest request,
        ulong dateUpdateBits,
        Func<int, bool>? acceptsError,
        bool isJet4Mdb,
        CatalogSnapshot activeAddCatalog)
    {
        if (FindTableIn(activeAddCatalog, request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        // evidence/r-oledb-odbc/txn-ddl-rollback (a6ef84f627.a1 & b6e0df0330.a1 calls 13, 61: ALTER TABLE Items ADD COLUMN Extra1/Extra2 TEXT(5)):
        // shared ACCDB ADO nullable Text ADD COLUMN inside depth-1 BeginTrans on an LVAL-bearing single-page table preserves
        // existing LvalColumnMaps verbatim without touching LVAL maps or pages.
        bool allowDepth1LvalTable = !isJet4Mdb && request.Route == SchemaRoute.Ado && request.Field.Type == NewFieldType.Text;
        if (workspace.Depth > 0
            && (table.TableType != 0x4E
                || table.Segments.Count > 1
                || table.MaxColumns != table.Columns.Count
                || (table.LongValueMaps.Count > 0 && !allowDepth1LvalTable)
                || table.Columns.Any(c => c.TypeCode == NativeTypes.Complex || ScalarCodecs.IsCalculated(c, _d.Payload) || c.CalculatedResultType is not null)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "NotModelled.TransactionalDdlOverlay: ALTER TABLE ADD COLUMN on multi-page, dropped-column-gap, LVAL (outside ACCDB ADO nullable Text), complex, calculated, or system TableDef inside BeginTrans is not recorded (evidence/r-q94-ready-gate/txn-ddl-begintrans-commit-rollback-accdb-mdb, evidence/r-oledb-odbc/txn-ddl-rollback)"), default, _pageCount);
        }
        if (request.InlineUniqueIndex is not null && request.InlineForeignKey is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ADD COLUMN combining both inline UNIQUE and inline FOREIGN KEY is not recorded"), default, _pageCount);
        }
        bool hasInlineUnique = request.InlineUniqueIndex is not null;
        bool hasInlineFk = request.InlineForeignKey is not null;
        if ((hasInlineUnique || hasInlineFk) && request.AdditionalFields is { Count: > 0 })
        {
            return new SchemaOutcome(new SchemaRefusal(null, "multi-column ALTER TABLE ADD COLUMN with inline constraints is not recorded"), default, _pageCount);
        }
        if (request.AdditionalFields is { Count: > 0 } extraFields)
        {
            return AlterAddMultipleLongColumnsCore(workspace, entry, table, request, extraFields, dateUpdateBits, isJet4Mdb);
        }
        NewField f = request.Field;
        if (!IsValidName(f.Name) || f.Name.Length > 64)
        {
            // evidence/r-q103-ready-gate/sql-syntax-roworder-and-ddl-fieldname-pair-accdb-mdb (d0faa914be.a1 call 238):
            // ALTER TABLE ADD COLUMN with a 65-character field name fails 3125.
            return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
        }
        foreach (ColumnDescriptor existing in table.Columns)
        {
            switch (FieldNameLookupClashOf(existing.Name, f.Name, _sortOrder, out string? clashUndecided))
            {
                case FieldNameClash.Duplicate:
                    return new SchemaOutcome(new SchemaRefusal(3380, null), default, _pageCount);
                case FieldNameClash.Undecided:
                    return new SchemaOutcome(new SchemaRefusal(null, clashUndecided), default, _pageCount);
            }
        }
        if (f.AllowZeroLength || f.UnicodeCompression || f.Seed is not null || f.Increment is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' with AllowZeroLength/UnicodeCompression/Seed/Increment is not recorded"), default, _pageCount);
        }
        if (hasInlineUnique)
        {
            NewIndex uq = request.InlineUniqueIndex!;
            // evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb (5fb76f825f.a1 p1-xa-unique:
            // ALTER TABLE At ADD COLUMN XA TEXT(5) UNIQUE): shared ACCDB SQL single-page TDEF unnamed ascending TEXT(1..255) UNIQUE.
            if (isJet4Mdb
                || workspace.IsExclusiveSession(_cache)
                || request.Route != SchemaRoute.Sql
                || table.TableType != 0x4E
                || table.Segments.Count > 1
                || table.MaxColumns != table.Columns.Count
                || table.LongValueMaps.Count > 0
                || table.Columns.Any(c => c.TypeCode == NativeTypes.Complex || ScalarCodecs.IsCalculated(c, _d.Payload) || c.CalculatedResultType is not null)
                || f.Type != NewFieldType.Text
                || f.Required
                || f.DefaultValue is not null
                || f.FixedLayout
                || !uq.IsGeneratedName
                || uq.PrimaryKey
                || !uq.Unique
                || uq.DisallowNull
                || uq.IgnoreNull
                || uq.Fields.Count != 1
                || !string.Equals(uq.Fields[0], f.Name, StringComparison.Ordinal)
                || (uq.Descending is { Count: > 0 } && uq.Descending[0]))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' with inline UNIQUE on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (type={f.Type}, excl={workspace.IsExclusiveSession(_cache)}, segments={table.Segments.Count}, generated={uq.IsGeneratedName}) is not recorded (evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb)"), default, _pageCount);
            }
            if (table.LogicalIndexes.Count >= 32)
            {
                return new SchemaOutcome(new SchemaRefusal(3626, null), default, _pageCount);
            }
        }
        if (hasInlineFk)
        {
            NewForeignKey fk = request.InlineForeignKey!;
            // evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb (5fb76f825f.a1 p4-uq-fk:
            // ALTER TABLE At ADD COLUMN XB LONG REFERENCES One (ID)): shared ACCDB SQL single-page TDEF unnamed 1-col LONG REFERENCES.
            if (isJet4Mdb
                || workspace.IsExclusiveSession(_cache)
                || request.Route != SchemaRoute.Sql
                || table.TableType != 0x4E
                || table.Segments.Count > 1
                || table.LongValueMaps.Count > 0
                || table.Columns.Any(c => c.TypeCode == NativeTypes.Complex || ScalarCodecs.IsCalculated(c, _d.Payload) || c.CalculatedResultType is not null)
                || f.Type != NewFieldType.Long
                || f.Required
                || f.DefaultValue is not null
                || f.VariableLayout
                || !fk.IsGeneratedName
                || fk.OnDeleteCascade
                || fk.OnUpdateCascade
                || fk.Unique
                || fk.DontEnforce
                || fk.Fields.Count != 1
                || fk.ReferencedFields.Count != 1
                || !string.Equals(fk.Fields[0], f.Name, StringComparison.Ordinal)
                || CatalogRelationshipContext.NamesEqual(entry.Name, fk.ReferencedTable))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' with inline FOREIGN KEY on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (type={f.Type}, excl={workspace.IsExclusiveSession(_cache)}, segments={table.Segments.Count}, generated={fk.IsGeneratedName}) is not recorded (evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb)"), default, _pageCount);
            }
            if (table.LogicalIndexes.Count >= 32)
            {
                return new SchemaOutcome(new SchemaRefusal(3626, null), default, _pageCount);
            }
        }
        bool isExt = f.Type is NewFieldType.BigInt or NewFieldType.DateTime2;
        bool isMemo = f.Type == NewFieldType.Memo;
        bool isCounter = f.Type == NewFieldType.Counter;
        if (isExt)
        {
            if (isJet4Mdb
                && workspace.Depth == 0
                && !f.Required
                && f.DefaultValue is null
                && request.Route is SchemaRoute.Sql or SchemaRoute.Ado)
            {
                if (workspace.IsExclusiveSession(_cache) && (request.Route != SchemaRoute.Sql || isJet4Mdb))
                {
                    // evidence/r-q58-ready-gate/ddl-alter-mdb-excl-bigint-dt2:
                    // Exclusive Jet 4 MDB refuses ALTER TABLE ADD COLUMN BIGINT/DATETIME2 with 3001, writes only a lazy-burst
                    // page-0 0xE00 counter commit (+1 on first, +0 on immediate second), and requires Close (+1 at Close).
                    if (acceptsError is not null && !acceptsError(3001))
                    {
                        return new SchemaOutcome(new SchemaRefusal(3001, null), default, _pageCount, PublishedAny: false);
                    }
                    (MutationOpen open, string? detail) = workspace.PublishCounterCommit(_cache, CommitMode.LazyBurst);
                    if (open != MutationOpen.None)
                    {
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, open, detail), _pageCount);
                    }
                    workspace.MarkCloseCommitRequired(_cache);
                    return new SchemaOutcome(new SchemaRefusal(3001, null), new AcceptOutcome(true), _pageCount, PublishedAny: true);
                }

                // evidence/r-q57-ready-gate/ddl-alter-add-dec28-sql-mdb (751e6d834e):
                // Shared Jet 4 MDB refuses ALTER TABLE ADD COLUMN BIGINT/DATETIME2 with 3001, reserves the 32-page
                // page-1 extent / consumes 1 rolled-back page (flushing any prior rolled-back page), and steps 0xE02 +1.
                IReadOnlyList<uint> priorRolledBack = workspace.PendingRolledBackPages(_cache);
                IReadOnlyList<uint> failReserved = workspace.SessionReservedPages(_cache);
                bool reserveExtent = !workspace.HasGlobalMapAllocationOrReservation(_cache) && failReserved.Count == 0;
                if (reserveExtent || priorRolledBack.Count > 0 || failReserved.Count > 0)
                {
                    if (acceptsError is not null && !acceptsError(3001))
                    {
                        return new SchemaOutcome(new SchemaRefusal(3001, null), default, _pageCount, PublishedAny: false);
                    }
                    List<uint> newlyRolledBack = [];
                    AcceptOutcome rollbackStep = workspace.AcceptSchemaChange(
                        _cache,
                        ObjectSemantics,
                        p => CompileRelationMismatch3368Rollback(p, priorRolledBack, failReserved, reserveExtent, pagesToRollBack: 1, newlyRolledBack));
                    if (!Published(rollbackStep))
                    {
                        return new SchemaOutcome(null, rollbackStep, _pageCount);
                    }
                    if (priorRolledBack.Count > 0)
                    {
                        workspace.RemoveReleasedAtClose(_cache, priorRolledBack);
                    }
                    workspace.SetPendingRolledBackPages(_cache, newlyRolledBack);
                    return new SchemaOutcome(new SchemaRefusal(3001, null), rollbackStep, _pageCount, PublishedAny: true);
                }
            }
            // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 call 174,
            // after-sql-close page 0 offset 20 = 5, page 83 TNum9 TDEF col 10 C_BigInt, page 86 FCMin*Ver LvProp):
            // ADO ALTER TABLE ADD COLUMN BIGINT on an empty ACCDB table without NOT NULL/DEFAULT writes the same
            // version-5 upgrade, BigInt column descriptor, and FCMin*Ver LvProp as SQL DAO.
            bool allowAdoEmptyBigInt = f.Type == NewFieldType.BigInt
                && request.Route == SchemaRoute.Ado
                && !isJet4Mdb
                && !workspace.IsExclusiveSession(_cache)
                && table.RowCount == 0
                && !f.Required
                && f.DefaultValue is null;
            if (!allowAdoEmptyBigInt
                && (isJet4Mdb || request.Route != SchemaRoute.Sql || (f.Type != NewFieldType.BigInt && table.RowCount > 0) || f.Required || f.DefaultValue is not null))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN {f.Type} on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q44-ddl-alter-types/ext-*-alter-accdb-dao, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)"), default, _pageCount);
            }
        }
        else if (isMemo)
        {
            if (f.Required || f.DefaultValue is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN MEMO on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q44-ddl-alter-types/add-memo-empty-accdb-dao, r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-*, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.DateTime)
        {
            bool admittedDateTime =
                (request.Route == SchemaRoute.Ado && !f.Required && f.DefaultValue is not null)
                || (request.Route == SchemaRoute.Sql && !f.Required && f.DefaultValue is null);
            if (!admittedDateTime)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN DATETIME on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-*, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.Decimal)
        {
            if (request.Route != SchemaRoute.Ado || (isJet4Mdb && table.RowCount > 0) || f.Required || f.DefaultValue is not null || f.ImplicitDecimalPrecision || f.Precision is < 1 or > 28 || f.Scale > f.Precision)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN DECIMAL({f.Precision},{f.Scale}) on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q51-codecs-props-compact/dec-desc-keys-*, r-q56-dao-ddl-props/ddl-alter-add-dec28-ado-accdb)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.YesNo)
        {
            if (request.Route != SchemaRoute.Sql || f.Required || f.DefaultValue is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN YESNO on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q55-cat-pct/ddl-alter-add-yesno-accdb, r-q56-dao-ddl-props/ddl-alter-add-yesno-mdb, r-q67-ready-gate/calc-recompute-and-text-date-accdb)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.Guid)
        {
            if (isJet4Mdb || request.Route != SchemaRoute.Ado || table.RowCount > 0 || f.Required || f.DefaultValue is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN GUID on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q58-ready-gate/ddl-ado-guid-default-genguid-accdb records empty ACCDB ADO GUID DEFAULT only)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.Double)
        {
            // evidence/r-q64-ready-gate/ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb (7569501987.a1: empty ACCDB SQL),
            // evidence/r-fmt-1/create-accdb-renamed-dropped (707d415853.a1 call 18: exclusive populated ACCDB SQL),
            // evidence/r-fmt-1/create-mdb-renamed-dropped (bcb57ae4a6.a1 call 18: exclusive populated Jet 4 MDB SQL),
            // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 54, 282: empty ACCDB & Jet 4 MDB SQL DOUBLE NOT NULL).
            bool allowedEmptyAccdbNullableDouble = !isJet4Mdb && table.RowCount == 0 && !f.Required;
            bool allowedEmptySharedDoubleNotNull = !workspace.IsExclusiveSession(_cache) && table.RowCount == 0 && f.Required;
            bool allowedExclusivePopulatedDouble = workspace.IsExclusiveSession(_cache) && table.RowCount > 0 && !f.Required;
            if ((!allowedEmptyAccdbNullableDouble && !allowedEmptySharedDoubleNotNull && !allowedExclusivePopulatedDouble) || request.Route != SchemaRoute.Sql || f.DefaultValue is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN DOUBLE on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (excl={workspace.IsExclusiveSession(_cache)}, rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q64-ready-gate/ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb, evidence/r-fmt-1/create-accdb-renamed-dropped, evidence/r-fmt-1/create-mdb-renamed-dropped, evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb)"), default, _pageCount);
            }
        }
        else if (f.Type == NewFieldType.Short)
        {
            if (isJet4Mdb || request.Route != SchemaRoute.Sql || f.Required || f.DefaultValue is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN SHORT on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (required={f.Required}, default={f.DefaultValue is not null}) is not recorded (evidence/r-q75-lab-ready-gate/excl-ddl-alter-column-and-drop-counter-accdb 3b32fa1655.a1 records ACCDB SQL SHORT)"), default, _pageCount);
            }
        }
        else if (isCounter)
        {
            // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1 mdb-p2-counter, accdb-p2-counter)
            // and r-def-expr-sql/ddl-alter-column-forms:
            // shared SQL ALTER TABLE ADD COLUMN COUNTER on a populated ordinary single-page non-LVAL table without
            // existing AutoNumber, dropped columns, Complex, or Calculated columns (2nd SQL COUNTER fails 3090 in DdlBinder;
            // prior ADD COLUMN / LvProp rows are retained because r-def-expr-sql/ddl-alter-column-forms adds X1, X2 NOT NULL,
            // and X4, X5 before X8 COUNTER).
            if (request.Route != SchemaRoute.Sql
                || workspace.IsExclusiveSession(_cache)
                || f.Required
                || f.DefaultValue is not null
                || table.RowCount == 0
                || table.TableType != 0x4E
                || table.Segments.Count > 1
                || table.MaxColumns != table.Columns.Count
                || table.AutoNumber != 0
                || table.AutoNumberIncrement != 1
                || table.LongValueMaps.Count > 0
                || table.Columns.Any(c => c.IsAutoNumber || c.TypeCode == NativeTypes.Complex || ScalarCodecs.IsCalculated(c, _d.Payload) || c.CalculatedResultType is not null))
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN COUNTER on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} '{entry.Name}' (excl={workspace.IsExclusiveSession(_cache)}, rows={table.RowCount}, required={f.Required}, default={f.DefaultValue is not null}, segments={table.Segments.Count}, maxCols={table.MaxColumns}/{table.Columns.Count}, lval={table.LongValueMaps.Count}, auto={table.AutoNumber}/{table.AutoNumberIncrement}) is not recorded (evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb records shared SQL on a populated ordinary single-page non-LVAL table without dropped/AutoNumber/Complex/Calculated columns)"),
                    default,
                    _pageCount);
            }
        }
        else if (f.Type is not (NewFieldType.Long or NewFieldType.Text))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN of type {f.Type} is not recorded (recorded: Long, Text, Memo, DateTime, Decimal, BigInt, DateTime2 in r-q44, r-q49, r-q51)"), default, _pageCount);
        }
        if (f.Type == NewFieldType.Text && f.Size is < 1 or > 255)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN Text field '{f.Name}' of size {f.Size}"), default, _pageCount);
        }
        if (f.Required)
        {
            bool admittedRequired =
                (f.Type == NewFieldType.Long && request.Route == SchemaRoute.Sql && f.DefaultValue is null && (!isJet4Mdb || table.RowCount == 0 || !workspace.IsExclusiveSession(_cache)))
                || (f.Type == NewFieldType.Double && request.Route == SchemaRoute.Sql && f.DefaultValue is null && table.RowCount == 0 && !workspace.IsExclusiveSession(_cache))
                || (f.Type == NewFieldType.Long && request.Route == SchemaRoute.Ado && f.DefaultValue is not null)
                || (f.Type == NewFieldType.Text && f.DefaultValue is null && ((!isJet4Mdb && request.Route == SchemaRoute.Sql) || table.RowCount == 0));
            if (!admittedRequired)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' {f.Type} NOT NULL on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, default={f.DefaultValue is not null}) is not recorded (recorded: SQL Long NOT NULL, empty SQL Double NOT NULL, empty SQL/ADO Text NOT NULL, ADO Long NOT NULL DEFAULT)"), default, _pageCount);
            }
        }
        if (f.DefaultValue is not null)
        {
            if (request.Route != SchemaRoute.Ado)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN DEFAULT on {request.Route} route is not recorded (ADO only; DAO fails 3293 at SQL parse)"), default, _pageCount);
            }
            DefaultValueCheckKind defCheck = ClassifyDefaultValue(f.Type, f.DefaultValue, out _, out string? defUndecided, isJet4Mdb);
            if (defCheck != DefaultValueCheckKind.Valid)
            {
                return new SchemaOutcome(new SchemaRefusal(null, defUndecided ?? $"failing ALTER TABLE ADD COLUMN DEFAULT ({defCheck}) post-failure bytes are not recorded"), default, _pageCount);
            }
        }

        bool isMultiPageTdef = table.Segments.Count > 1;
        TableDefSpec spec;
        byte[]? storedSingleTdef = null;
        uint[]? multiPageSegmentNumbers = null;
        if (!isMultiPageTdef)
        {
            if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } singleSpec)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
            }
            if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, singleSpec))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
            }
            spec = singleSpec;
            storedSingleTdef = storedTdef;
        }
        else
        {
            // BUG-HRV-147; evidence/r-q84-ready-gate/compact-and-alter-multipage-tabledef-accdb (8615c973d3.a1
            // call 33: ALTER TABLE Wide ADD COLUMN C121 LONG, after-compact -> after-alter pages 41, 43):
            // only 2-page ACCDB SQL shared-session ADD COLUMN LONG (no Required/Default/dropped-column gap)
            // on an ordinary user table is recorded; all other multi-page TableDef shapes remain refused by name.
            if (isJet4Mdb
                || table.Segments.Count != 2
                || table.TableType != 0x4E
                || request.Route != SchemaRoute.Sql
                || workspace.IsExclusiveSession(_cache)
                || f.Type != NewFieldType.Long
                || f.Required
                || f.DefaultValue is not null
                || table.MaxColumns != table.Columns.Count)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' ({f.Type}) on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} {table.Segments.Count}-page TableDef '{entry.Name}' is not recorded (evidence/r-q84-ready-gate/compact-and-alter-multipage-tabledef-accdb records shared ACCDB SQL ADD COLUMN LONG on a 2-page ordinary TableDef)"),
                    default,
                    _pageCount);
            }
            spec = BuildMultiPageTableDefSpec(table);
            multiPageSegmentNumbers = [.. table.Segments.Select(s => s.Page)];
            byte[][] storedSegments = new byte[multiPageSegmentNumbers.Length][];
            for (int sIdx = 0; sIdx < multiPageSegmentNumbers.Length; sIdx++)
            {
                if (PinCopy(multiPageSegmentNumbers[sIdx]) is not { } segBytes)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {multiPageSegmentNumbers[sIdx]} could not be pinned"), default, _pageCount);
                }
                storedSegments[sIdx] = segBytes;
            }
            if (!LiveMultiPageTableDefMatchesStored(storedSegments, multiPageSegmentNumbers, spec))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s {table.Segments.Count}-page TableDef holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
            }
        }
        if (table.MaxColumns < table.Columns.Count)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN on '{entry.Name}' with MaxColumns ({table.MaxColumns}) < Columns.Count ({table.Columns.Count}) is not valid"), default, _pageCount);
        }
        // evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb (5fb76f825f.a1 p2-alter-dt, p4-uq-fk):
        // after an earlier ALTER COLUMN raises a middle column's PhysicalNumber past later columns (e.g. [0,1,5,3,4]),
        // shared ACCDB SQL ADD COLUMN YESNO and ADD COLUMN LONG REFERENCES admit distinct PhysicalNumbers < MaxColumns.
        bool allowOutOfOrderPhys = !isJet4Mdb
            && !workspace.IsExclusiveSession(_cache)
            && request.Route == SchemaRoute.Sql
            && !isMultiPageTdef
            && (f.Type == NewFieldType.YesNo || hasInlineFk);
        HashSet<int>? seenPhysNums = allowOutOfOrderPhys ? [] : null;
        for (int i = 0; i < table.Columns.Count; i++)
        {
            int phys = table.Columns[i].PhysicalNumber;
            if (phys >= table.MaxColumns
                || (allowOutOfOrderPhys
                    ? !seenPhysNums!.Add(phys)
                    : (i > 0 && phys <= table.Columns[i - 1].PhysicalNumber)))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN on '{entry.Name}' with out-of-order physical column numbering is not recorded"), default, _pageCount);
            }
        }

        int fixedEnd = 0;
        List<(int Start, int End)>? liveFixedIntervals = table.MaxColumns > table.Columns.Count ? [] : null;
        foreach (ColumnDescriptor existingCol in table.Columns)
        {
            if (existingCol.IsFixed && existingCol.TypeCode != NativeTypes.Boolean)
            {
                int colEnd = existingCol.FixedOffset + existingCol.Length;
                fixedEnd = Math.Max(fixedEnd, colEnd);
                liveFixedIntervals?.Add((existingCol.FixedOffset, colEnd));
            }
        }
        // evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb (5fb76f825f.a1 p4-uq-fk At.XB):
        // after earlier ALTER COLUMN / DROP COLUMN leave an abandoned fixed-offset gap (e.g. [4..12)), ACE places a newly
        // added fixed-width column at the first free fixed-offset gap wide enough to hold it (fixOff=4 for XB LONG).
        int newFixedOffset = fixedEnd;
        bool foundInteriorFixedGap = false;
        bool hasInteriorFixedGap = false;
        if (liveFixedIntervals is not null)
        {
            liveFixedIntervals.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            int cursor = 0;
            foreach ((int start, int end) in liveFixedIntervals)
            {
                if (start > cursor)
                {
                    hasInteriorFixedGap = true;
                    if (hasInlineFk && f.Type == NewFieldType.Long && !foundInteriorFixedGap && start - cursor >= 4)
                    {
                        newFixedOffset = cursor;
                        foundInteriorFixedGap = true;
                    }
                }
                if (end > cursor)
                {
                    cursor = end;
                }
            }
        }
        // evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb, r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-mdb (after-s6-ado-excl-add-def):
        // after DROP COLUMN leaves a gap (MaxColumns > Columns.Count), ADD COLUMN assigns PhysicalNumber = MaxColumns,
        // re-sequences ColumnId on existing columns to 0..Columns.Count-1, and assigns the new column ColumnId = Columns.Count.
        ushort nextPhysNum = (ushort)table.MaxColumns;
        ushort nextColId = (ushort)table.Columns.Count;
        ushort variables = spec.VariableColumns;
        uint sortInfo = (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);
        ColumnSpec newCol;
        int addedFixedBytes = 0;
        switch (f.Type)
        {
            case NewFieldType.Long:
                addedFixedBytes = 4;
                newCol = new ColumnSpec(f.Name, NativeTypes.Long, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, (ushort)newFixedOffset, 4);
                break;
            case NewFieldType.Counter:
                addedFixedBytes = 4;
                newCol = new ColumnSpec(f.Name, NativeTypes.Long, nextPhysNum, variables, nextColId, sortInfo, AutoNumberColumnFlags, 0x00, (ushort)fixedEnd, 4);
                break;
            case NewFieldType.Short:
                addedFixedBytes = 2;
                newCol = new ColumnSpec(f.Name, NativeTypes.Integer, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 2);
                break;
            case NewFieldType.Double:
                addedFixedBytes = 8;
                newCol = new ColumnSpec(f.Name, NativeTypes.Double, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                break;
            case NewFieldType.DateTime:
                addedFixedBytes = 8;
                newCol = new ColumnSpec(f.Name, NativeTypes.DateTime, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                break;
            case NewFieldType.DateTime2:
                addedFixedBytes = 42;
                newCol = new ColumnSpec(f.Name, NativeTypes.ExtendedDateTime, nextPhysNum, variables, nextColId, DateTime2TypeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 42);
                break;
            case NewFieldType.Text:
                newCol = new ColumnSpec(f.Name, NativeTypes.Text, nextPhysNum, variables, nextColId, sortInfo, VariableColumnFlags, 0x00, 0, (ushort)(f.Size * 2));
                variables++;
                break;
            case NewFieldType.Memo:
                newCol = new ColumnSpec(f.Name, NativeTypes.Memo, nextPhysNum, variables, nextColId, sortInfo, VariableColumnFlags, 0x00, 0, 0);
                variables++;
                break;
            case NewFieldType.BigInt:
                newCol = new ColumnSpec(f.Name, NativeTypes.BigInt, nextPhysNum, variables, nextColId, sortInfo, VariableColumnFlags, 0x00, 0, 8);
                variables++;
                break;
            case NewFieldType.Decimal:
                // evidence/r-q51-codecs-props-compact/dec-desc-keys-accdb, dec-desc-keys-mdb, seek-args-decimal-accdb, seek-args-decimal-mdb:
                // fixed 17-byte Numeric column with TypeInfo = precision | (scale << 8).
                addedFixedBytes = 17;
                newCol = new ColumnSpec(f.Name, NativeTypes.Numeric, nextPhysNum, variables, nextColId, f.Precision | ((uint)f.Scale << 8), FixedColumnFlags, 0x00, (ushort)fixedEnd, 17);
                break;
            case NewFieldType.YesNo:
                // evidence/r-q55-cat-pct/ddl-alter-add-yesno-accdb: Boolean lives in row null bitmap (FixedOffset=0, Length=1);
                // existing data pages are untouched and missing/zero bits read back as False.
                newCol = new ColumnSpec(f.Name, NativeTypes.Boolean, nextPhysNum, variables, nextColId, sortInfo, FixedColumnFlags, 0x00, 0, 1);
                break;
            case NewFieldType.Guid:
                newCol = new ColumnSpec(f.Name, NativeTypes.Guid, nextPhysNum, variables, nextColId, sortInfo, VariableColumnFlags, 0x00, 0, 16);
                variables++;
                break;
            default:
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN of unrecorded type {f.Type}"), default, _pageCount);
        }
        // evidence/r-fmt-1/create-accdb-renamed-dropped (707d415853.a1 call 18, r-fmt-1-accdb-renamed-dropped.accdb page 42),
        // evidence/r-fmt-1/create-mdb-renamed-dropped (bcb57ae4a6.a1 call 18, r-fmt-1-mdb-renamed-dropped.mdb page 19):
        // after DROP COLUMN B removes a single trailing fixed column (no interior fixed-offset gap among live fixed
        // columns, at least one live fixed column remaining, and no dropped variable column), exclusive populated SQL
        // ALTER TABLE ADD COLUMN D DOUBLE appends at fixedEnd (fixOff=4, len=8, phys=MaxColumns, colId=Columns.Count)
        // without rewriting existing rows.
        bool allowedTailDroppedDouble = f.Type == NewFieldType.Double
            && request.Route == SchemaRoute.Sql
            && !f.Required
            && f.DefaultValue is null
            && workspace.IsExclusiveSession(_cache)
            && table.RowCount > 0
            && table.MaxColumns == table.Columns.Count + 1
            && liveFixedIntervals is { Count: > 0 }
            && !hasInteriorFixedGap
            && spec.VariableColumns == table.Columns.Count(static c => !c.IsFixed);
        if (addedFixedBytes > 0 && table.MaxColumns > table.Columns.Count && !(hasInlineFk && foundInteriorFixedGap) && !allowedTailDroppedDouble)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN fixed-width column '{f.Name}' after DROP COLUMN (MaxColumns={table.MaxColumns} > Columns.Count={table.Columns.Count}) is not recorded (evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb and excl-alter-add-drop-mdb record variable-width TEXT after DROP COLUMN)"), default, _pageCount);
        }
        int newFixedEnd = Math.Max(fixedEnd, newFixedOffset + addedFixedBytes);
        if (newFixedEnd > ushort.MaxValue)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"fixed column bytes ({newFixedEnd}) exceed 16-bit FixedOffset range"), default, _pageCount);
        }

        byte lvalOwnedSlot = 0;
        byte lvalFreeSlot = 0;
        List<LvalColumnMapSpec> newLvalMaps = [.. spec.LvalColumnMaps];
        if (isMemo)
        {
            if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } mapPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s maps are not on one readable map page"), default, _pageCount);
            }
            if (_d.DataPage.Owner.Read(mapPage) != 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} has owner {_d.DataPage.Owner.Read(mapPage)}, expected 0"), default, _pageCount);
            }
            ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
            if (mapRowCount + 2 > MaxSinglePageMaps)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page holds {mapRowCount} maps: appending 2 LVAL maps exceeds single-page capacity ({MaxSinglePageMaps})"), default, _pageCount);
            }
            byte[] mapDryRun = mapPage.ToArray();
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            string? mapFail2 = null;
            if (!DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalOwnedSlot, out string? mapFail1)
                || !DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalFreeSlot, out mapFail2)
                || lvalOwnedSlot != (byte)mapRowCount
                || lvalFreeSlot != (byte)(mapRowCount + 1))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} cannot append 2 LVAL maps: {mapFail1 ?? mapFail2 ?? "unexpected slot"}"), default, _pageCount);
            }
            newLvalMaps.Add(new LvalColumnMapSpec(nextPhysNum, new RowLocator(table.OwnedMap.Page, lvalOwnedSlot), new RowLocator(table.OwnedMap.Page, lvalFreeSlot)));
        }

        List<ColumnSpec> updatedExistingCols = new(spec.Columns.Count + 1);
        for (int i = 0; i < spec.Columns.Count; i++)
        {
            ColumnSpec c = spec.Columns[i];
            updatedExistingCols.Add(c.ColumnId == (ushort)i ? c : c with { ColumnId = (ushort)i });
        }
        updatedExistingCols.Add(newCol);
        TableDefSpec newSpec = spec with
        {
            AutoNumber = isCounter ? table.RowCount : spec.AutoNumber,
            AutoNumberIncrement = isCounter ? 1 : spec.AutoNumberIncrement,
            MaxColumns = (ushort)(table.MaxColumns + 1),
            VariableColumns = variables,
            Columns = updatedExistingCols,
            LvalColumnMaps = newLvalMaps,
        };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        (uint Page, byte[] Bytes)[] newTdefPageEdits;
        if (!isMultiPageTdef)
        {
            if (encodedLen > maxSinglePage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef with column '{f.Name}' needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes); growing 1-page to multi-page on ALTER TABLE ADD COLUMN is not recorded"), default, _pageCount);
            }
            newTdefPageEdits = [(table.FirstPage, EncodeTableDefPreservingTail(newSpec, storedSingleTdef!))];
        }
        else
        {
            int newPageCount = TableDefEncoder.RequiredPageCount(encodedLen, _d);
            if (newPageCount != 2
                || encodedLen <= _d.PageSize
                || (encodedLen - _d.PageSize) > (maxSinglePage - _d.TableDef.ContinuationDataOffset))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef with column '{f.Name}' needs {encodedLen} bytes ({newPageCount} pages); only 2-page -> 2-page multi-page ALTER TABLE ADD COLUMN within final-page free-space capacity is recorded"), default, _pageCount);
            }
            byte[][] encodedPages = [new byte[_d.PageSize], new byte[_d.PageSize]];
            TableDefEncoder.EncodePages(encodedPages, multiPageSegmentNumbers!, newSpec, _d);
            newTdefPageEdits =
            [
                (multiPageSegmentNumbers![0], encodedPages[0]),
                (multiPageSegmentNumbers[1], encodedPages[1]),
            ];
        }

        if (hasInlineUnique)
        {
            NewIndex uq = request.InlineUniqueIndex!;
            if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } uqMapPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s maps are not on one readable map page"), default, _pageCount);
            }
            if (!TryValidateSinglePageTableMaps(entry, table, uqMapPage, enforceMapRowLimit: true, out string? uqMapFail))
            {
                return new SchemaOutcome(new SchemaRefusal(null, uqMapFail), default, _pageCount);
            }
            byte uqMapSlot = (byte)_d.DataPage.RowCount.Read(uqMapPage);
            byte[] uqMapDryRun = uqMapPage.ToArray();
            if (!DataPages.TryAppendRow(uqMapDryRun, MapDeclaration.EncodeInline(0, [0], _d), _d, out byte uqDrySlot, out string? uqMapAppendFail)
                || uqDrySlot != uqMapSlot)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} cannot append map slot {uqMapSlot}: {uqMapAppendFail ?? $"landed at slot {uqDrySlot}"}"), default, _pageCount);
            }
            byte[] colAddedTdefBytes = newTdefPageEdits[0].Bytes;
            TableDefSegmentView? uqStream = TableDefSegmentView.Open(table.FirstPage, pg => pg == table.FirstPage ? colAddedTdefBytes : null, _d, 1, out string? uqStreamFail);
            TableDefinition? colAddedTable = uqStream is null ? null : TableDefDecoder.Decode(uqStream, table.FirstPage, _d, out uqStreamFail);
            if (colAddedTable is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"altered TableDef for '{entry.Name}' could not be decoded: {uqStreamFail}"), default, _pageCount);
            }
            if (ExistingIndexesRefusal(colAddedTable, uq, request.Route) is { } existingUqRefusal)
            {
                return new SchemaOutcome(existingUqRefusal, default, _pageCount);
            }
            if (!BuildIndexLeaf(colAddedTable, uq, out byte[] uqLeafBytes, out uint uqEntryCount, out uint uqUniqueCount, out _, out _, out _, out string? uqBuildFail))
            {
                return new SchemaOutcome(new SchemaRefusal(null, uqBuildFail), default, _pageCount);
            }
            TableDefSpec sizedUqSpec = WithIndex(newSpec, uq, new RowLocator(table.OwnedMap.Page, uqMapSlot), 0, uqEntryCount, uqUniqueCount);
            int uqEncodedLen = EncodedTableDefLength(sizedUqSpec);
            if (uqEncodedLen > maxSinglePage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef with column '{f.Name}' and UNIQUE index '{uq.Name}' needs {uqEncodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)"), default, _pageCount);
            }
            bool uqPublishedAny = false;
            if (workspace.Depth == 0 && workspace.PendingRolledBackPages(_cache).Count > 0)
            {
                SchemaOutcome uqFlush = FlushPendingRolledBackPages(workspace);
                if (!uqFlush.Succeeded)
                {
                    return uqFlush;
                }
                uqPublishedAny |= uqFlush.PublishedAny;
            }
            if (TryFlushPendingQueryDef(workspace, out bool uqFlushedQd, out SchemaOutcome? uqQdFail))
            {
                return uqQdFail!.Value with { PublishedAny = uqQdFail.Value.PublishedAny || uqPublishedAny };
            }
            uqPublishedAny |= uqFlushedQd;
            IReadOnlyList<uint> uqSessionReserved = workspace.SessionReservedPages(_cache);
            bool uqUseExtentReservation = !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
            ulong uqExtent = _pageCount;
            AcceptOutcome uqAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileAlterAddColumnWithUniqueIndex(
                    p,
                    entry,
                    table,
                    newSpec,
                    storedSingleTdef!,
                    uq,
                    uqMapSlot,
                    uqLeafBytes,
                    uqEntryCount,
                    uqUniqueCount,
                    dateUpdateBits,
                    uqSessionReserved,
                    uqUseExtentReservation,
                    out uqExtent));
            return new SchemaOutcome(null, uqAccepted, uqAccepted.Accepted ? uqExtent : _pageCount, PublishedAny: (workspace.Depth == 0 && Published(uqAccepted)) || uqPublishedAny);
        }

        if (hasInlineFk)
        {
            NewForeignKey inlineFk = request.InlineForeignKey!;
            byte[] colAddedTdefBytes = newTdefPageEdits[0].Bytes;
            TableDefSegmentView? fkStream = TableDefSegmentView.Open(table.FirstPage, pg => pg == table.FirstPage ? colAddedTdefBytes : null, _d, 1, out string? fkStreamFail);
            TableDefinition? colAddedTable = fkStream is null ? null : TableDefDecoder.Decode(fkStream, table.FirstPage, _d, out fkStreamFail);
            if (colAddedTable is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"altered TableDef for '{entry.Name}' could not be decoded: {fkStreamFail}"), default, _pageCount);
            }
            (string Name, byte TypeCode, bool IsAutoNumber)[] fkChildCols = [.. colAddedTable.Columns.Select(c => (c.Name, c.TypeCode, c.IsAutoNumber))];
            if (PrepareForeignKeyState(
                entry.Name,
                colAddedTable,
                fkChildCols,
                inlineFk,
                isAlterTable: true,
                request.Route,
                out PreparedForeignKey? preparedInlineFk,
                isAlterAddColumnInlineFk: true,
                childSpecOverride: newSpec) is { } fkRefusal)
            {
                return new SchemaOutcome(fkRefusal, default, _pageCount);
            }
            bool fkPublishedAny = false;
            if (workspace.Depth == 0 && workspace.PendingRolledBackPages(_cache).Count > 0)
            {
                SchemaOutcome fkFlush = FlushPendingRolledBackPages(workspace);
                if (!fkFlush.Succeeded)
                {
                    return fkFlush;
                }
                fkPublishedAny |= fkFlush.PublishedAny;
            }
            if (TryFlushPendingQueryDef(workspace, out bool fkFlushedQd, out SchemaOutcome? fkQdFail))
            {
                return fkQdFail!.Value with { PublishedAny = fkQdFail.Value.PublishedAny || fkPublishedAny };
            }
            fkPublishedAny |= fkFlushedQd;
            IReadOnlyList<uint> fkSessionReserved = workspace.SessionReservedPages(_cache);
            bool fkUseExtentReservation = !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
            ulong fkExtent = _pageCount;
            AcceptOutcome fkAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileAddForeignKey(
                    p,
                    entry,
                    colAddedTable,
                    inlineFk,
                    preparedInlineFk!,
                    dateUpdateBits,
                    dateUpdateBits,
                    fkSessionReserved,
                    fkUseExtentReservation,
                    [],
                    out fkExtent),
                baseExtentPages: _pageCount);
            return new SchemaOutcome(null, fkAccepted, fkAccepted.Accepted ? fkExtent : _pageCount, PublishedAny: (workspace.Depth == 0 && Published(fkAccepted)) || fkPublishedAny);
        }

        List<(uint Page, byte Slot, byte[] Body)> counterRowRewrites = [];
        if (isCounter)
        {
            // evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb (6b9988aeca.a1 mdb-p2-counter, accdb-p2-counter):
            // rewrite every live row in OwnedMap order with sequential 1-based LE int32 AutoNumber values (1..RowCount).
            byte[] newTdefSingleBytes = newTdefPageEdits[0].Bytes;
            TableDefSegmentView? newStream = TableDefSegmentView.Open(table.FirstPage, pg => pg == table.FirstPage ? newTdefSingleBytes : null, _d, 1, out string? newStreamFail);
            TableDefinition? newTable = newStream is null ? null : TableDefDecoder.Decode(newStream, table.FirstPage, _d, out newStreamFail);
            if (newTable is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"altered TableDef for '{entry.Name}' could not be decoded: {newStreamFail}"), default, _pageCount);
            }
            ColumnDescriptor counterColDesc = newTable.Columns[^1];
            IReadOnlyList<uint>? ownedPages = UsageMaps.Pages(Source, _d, table.OwnedMap, _pageCount, out TraversalFailure? ownedFail);
            if (ownedPages is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s OwnedMap could not be read: {ownedFail?.Predicate}"), default, _pageCount);
            }
            if (ownedPages.Count != 1)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN COUNTER on '{entry.Name}' spanning {ownedPages.Count} data pages is not recorded (evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb records single data page)"), default, _pageCount);
            }
            byte[] workBuffer = new byte[RowEncoder.MaxOrdinaryRowBytes];
            uint assignedCounter = 0;
            foreach (uint pageNum in ownedPages)
            {
                byte[]? pageCopy = PinCopy(pageNum);
                if (pageCopy is null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} data page {pageNum} could not be pinned"), default, _pageCount);
                }
                if (_d.DataPage.Kind.Read(pageCopy) != 0x01 || DataPages.IsLvalPage(pageCopy, _d))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} owned page {pageNum} is not an ordinary data page"), default, _pageCount);
                }
                int slotCount = (int)_d.DataPage.RowCount.Read(pageCopy);
                for (int slot = 0; slot < slotCount; slot++)
                {
                    SlotView? sv = DataPages.CheckedSlot(pageCopy, slot, _d, out string? slotFail);
                    if (sv is not { } view)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} page {pageNum} slot {slot}: {slotFail}"), default, _pageCount);
                    }
                    if (view.Deleted)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN COUNTER on '{entry.Name}' over deleted row slot ({pageNum}, {slot}) is not recorded (evidence/r-q88-ready-gate/ddl-add-counter-notnull-uq-tilde-numeric-accdb-mdb records live slots only)"), default, _pageCount);
                    }
                    if (view.Overflow)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN COUNTER over overflow row ({pageNum}, {slot}) on '{entry.Name}' is not recorded"), default, _pageCount);
                    }
                    using RowView? resolved = RowResolver.Resolve(Source, _d, new RowId(pageNum, (byte)slot), out TraversalFailure? rowFail);
                    if (resolved is not { } rowView || rowView.Data != rowView.Root)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} row ({pageNum}, {slot}) could not be resolved as an in-page row: {rowFail?.Predicate}"), default, _pageCount);
                    }
                    if (assignedCounter == uint.MaxValue)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN COUNTER on '{entry.Name}' exceeded 32-bit AutoNumber range"), default, _pageCount);
                    }
                    assignedCounter++;
                    byte[] counterBytes = new byte[4];
                    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(counterBytes, assignedCounter);
                    if (!RowEncoder.TryRewriteAlteredColumn(rowView.Body, table, newTable, counterColDesc, EncodedField.OfBytes(counterBytes), _d, workBuffer, out int writtenLen, out string? rewriteFail))
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN COUNTER '{f.Name}' row ({pageNum}, {slot}): {rewriteFail}"), default, _pageCount);
                    }
                    byte[] newRowBytes = workBuffer.AsSpan(0, writtenLen).ToArray();
                    if (!DataPages.TryReplaceRow(pageCopy, slot, newRowBytes, _d, out string? repFail))
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN COUNTER '{f.Name}' row ({pageNum}, {slot}) does not fit in page {pageNum} (overflow/page split on ADD COLUMN COUNTER is not recorded): {repFail}"), default, _pageCount);
                    }
                    counterRowRewrites.Add((pageNum, (byte)slot, newRowBytes));
                }
                // R-FMT-2 / RowWriter.FreeMapJoinsAbove (2040 bytes): refuse if counter backfill drops FreeCount to/below 2040.
                const ulong DataPageFreeMapJoinsAbove = 2040;
                ulong remainingFree = _d.DataPage.FreeCount.Read(pageCopy);
                if (remainingFree <= DataPageFreeMapJoinsAbove)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN COUNTER '{f.Name}' on '{entry.Name}' shrinks data page {pageNum} free space to {remainingFree} bytes (<= {DataPageFreeMapJoinsAbove}): FreeMap update during ADD COLUMN COUNTER is not recorded"), default, _pageCount);
                }
            }
            if (assignedCounter != table.RowCount)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} scan backfilled {assignedCounter} live rows, but TableDef.RowCount is {table.RowCount}"), default, _pageCount);
            }
        }

        List<DaoPropertyStep> propSteps = [];
        IReadOnlyList<string>? extBaseNames = null;
        IReadOnlyList<PropertyMap>? extBaseMaps = null;
        bool setDateUpdateBeforeSpill = false;
        if (isExt || f.Required || f.DefaultValue is not null)
        {
            if (!TryReadTableLvProp(entry, out LongValuePlan? oldPlan, out List<string> baseNames, out List<PropertyMap> baseMaps, out SchemaRefusal? lvRefusal))
            {
                return new SchemaOutcome(lvRefusal, default, _pageCount);
            }
            if (isExt && oldPlan is not null)
            {
                // evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1 call 24,
                // accdb-seeded page 0 offset 20 = 0x06, page 49 slots 0..4 deleted, slot 5 live 16.0.12600.10000):
                // SQL ALTER TABLE ADD COLUMN DATETIME2 on an empty ACCDB table whose SingleRow LvProp holds only the 3
                // BigInt FCMin*Ver ObjectValues properties upgrades those properties in place to DateTime2MinVersion.
                byte[] bigIntMinVersionBytes = System.Text.Encoding.Unicode.GetBytes(BigIntMinVersion);
                bool isExistingBigIntFeatureVersionOnly = f.Type == NewFieldType.DateTime2
                    && request.Route == SchemaRoute.Sql
                    && !isJet4Mdb
                    && table.RowCount == 0
                    && !f.Required
                    && f.DefaultValue is null
                    && oldPlan is { Form: LongValueForm.SingleRow }
                    && baseMaps.Count == 1
                    && baseMaps[0].Kind == PropertySectionKind.ObjectValues
                    && baseMaps[0].MapName.Length == 0
                    && baseMaps[0].Properties.Count == FeatureMinVersionNames.Length
                    && Enumerable.Range(0, FeatureMinVersionNames.Length).All(idx =>
                        string.Equals(baseMaps[0].Properties[idx].Name, FeatureMinVersionNames[idx], StringComparison.Ordinal)
                        && baseMaps[0].Properties[idx].Flags == 0x00
                        && baseMaps[0].Properties[idx].NativeType == NativeTypes.Text
                        && baseMaps[0].Properties[idx].Payload.AsSpan().SequenceEqual(bigIntMinVersionBytes));
                if (!isExistingBigIntFeatureVersionOnly
                    && (oldPlan is { Form: LongValueForm.Chain }
                        || baseMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues)))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN {f.Type} on '{entry.Name}' that already holds {(oldPlan is { Form: LongValueForm.Chain } ? "chained" : "non-ColumnValues")} MSysObjects.LvProp is not recorded (evidence/r-q44-ddl-alter-types/ext-*-alter-accdb-dao, r-q58-ready-gate/ddl-alter-add-dt2-existing-lvprop-accdb)"), default, _pageCount);
                }
                if (oldPlan is { Form: LongValueForm.Inline })
                {
                    string ver = f.Type == NewFieldType.BigInt ? BigIntMinVersion : DateTime2MinVersion;
                    List<string> step0Names = [.. baseNames];
                    if (!step0Names.Contains(FeatureMinVersionNames[0], StringComparer.Ordinal))
                    {
                        step0Names.Add(FeatureMinVersionNames[0]);
                    }
                    PropertyMap[] step0Maps = [.. baseMaps, new PropertyMap(PropertySectionKind.ObjectValues, "", [FeatureVersionProperty(FeatureMinVersionNames[0], ver)])];
                    setDateUpdateBeforeSpill = PropertyBlob.Encode(step0Names, step0Maps).Length > LongValuePlan.InlinePayloadMax;
                }
                extBaseNames = [.. baseNames];
                extBaseMaps = [.. baseMaps];
            }
            if (f.Required || f.DefaultValue is not null)
            {
                if (baseMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' with NOT NULL/DEFAULT on '{entry.Name}' whose MSysObjects.LvProp holds non-ColumnValues sections (e.g. CheckConstraints) is not recorded"), default, _pageCount);
                }
                if (baseMaps.Any(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, f.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"table '{entry.Name}' MSysObjects.LvProp already holds a ColumnValues section for '{f.Name}'"), default, _pageCount);
                }
                propSteps = BuildSqlAdoPropertySteps([f], baseNames, baseMaps);
                // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 68, 296 TAddPop_Ado):
                // shared ADO ALTER TABLE ADD COLUMN LONG DEFAULT <val> NOT NULL on a populated table with null LvProp writes
                // Required + DefaultValue into MSysObjects.LvProp and leaves existing rows NULL without backfilling.
                bool admittedPopulatedAdoLongDefNotNull = oldPlan is null
                    && !workspace.IsExclusiveSession(_cache)
                    && request.Route == SchemaRoute.Ado
                    && f.Type == NewFieldType.Long
                    && f.Required
                    && f.DefaultValue is not null
                    && f.DefaultBeforeNotNull;
                if (propSteps.Count > 1 && !(oldPlan is { Form: LongValueForm.SingleRow } || (oldPlan is null && table.RowCount == 0) || admittedPopulatedAdoLongDefNotNull))
                {
                    return new SchemaOutcome(
                        new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN '{f.Name}' combining NOT NULL and DEFAULT on '{entry.Name}' when MSysObjects.LvProp is not already SingleRow LVAL (or empty table null LvProp) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)"),
                        default,
                        _pageCount);
                }
                foreach (DaoPropertyStep step in propSteps)
                {
                    int blobLen = PropertyBlob.Encode(step.Names, step.Maps).Length;
                    if (blobLen > LongValuePlan.SingleRowPayloadMax)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN property blob ({blobLen} bytes) exceeds single-row LVAL limit ({LongValuePlan.SingleRowPayloadMax})"), default, _pageCount);
                    }
                }
                if (oldPlan is { Form: LongValueForm.Inline } && propSteps.Count > 0)
                {
                    int step0Len = PropertyBlob.Encode(propSteps[0].Names, propSteps[0].Maps).Length;
                    setDateUpdateBeforeSpill = step0Len > LongValuePlan.InlinePayloadMax;
                }
            }
        }

        bool publishedAny = false;
        if (workspace.Depth == 0 && workspace.PendingRolledBackPages(_cache).Count > 0)
        {
            // evidence/r-q57-ready-gate/ddl-alter-add-dec28-sql-mdb (751e6d834e, after-ado-dec28):
            // a succeeding ALTER TABLE ADD COLUMN flushes pending rolled-back pages (+1 commit) before adding the column.
            SchemaOutcome flushOutcome = FlushPendingRolledBackPages(workspace);
            if (!flushOutcome.Succeeded)
            {
                return flushOutcome;
            }
            publishedAny |= flushOutcome.PublishedAny;
        }
        if (TryFlushPendingQueryDef(workspace, out bool flushedQueryDef, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value with { PublishedAny = qdFlushFail.Value.PublishedAny || publishedAny };
        }
        publishedAny |= flushedQueryDef;

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = workspace.Depth == 0 && !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAlterAddColumn(
                p,
                entry,
                table,
                newTdefPageEdits,
                counterRowRewrites,
                isMemo,
                lvalOwnedSlot,
                lvalFreeSlot,
                f.Type == NewFieldType.BigInt,
                f.Type == NewFieldType.DateTime2,
                extBaseNames,
                extBaseMaps,
                propSteps,
                setDateUpdateBeforeSpill,
                dateUpdateBits,
                sessionReserved,
                useSessionExtentReservation,
                out extent));
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: (workspace.Depth == 0 && Published(accepted)) || publishedAny);
    }

    private CompiledChange CompileAlterAddColumn(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        IReadOnlyList<(uint Page, byte[] Bytes)> newTdefPages,
        IReadOnlyList<(uint Page, byte Slot, byte[] Body)> rowRewrites,
        bool addLvalMaps,
        byte lvalOwnedSlot,
        byte lvalFreeSlot,
        bool hasBigInt,
        bool hasDateTime2,
        IReadOnlyList<string>? extBaseNames,
        IReadOnlyList<PropertyMap>? extBaseMaps,
        IReadOnlyList<DaoPropertyStep> propSteps,
        bool setDateUpdateBeforeSpill,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (addLvalMaps)
        {
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            if (!work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalOwnedSlot, _d), PageRole.Map))
                || !work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalFreeSlot, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
        }
        for (int i = 0; i < newTdefPages.Count; i++)
        {
            if (!work.Apply(new PageEdit(newTdefPages[i].Page, new WholePage(newTdefPages[i].Bytes), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        foreach ((uint pageNum, byte slot, byte[] body) in rowRewrites)
        {
            if (!work.Apply(new PageEdit(pageNum, new DataPageReplaceRowDelta(slot, body, _d), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }
        if (hasBigInt || hasDateTime2)
        {
            if (PinCopy(0) is not { } page0)
            {
                return NotWritten("page 0 could not be read for version upgrade");
            }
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
            if (setDateUpdateBeforeSpill && !work.SetDateUpdate(this, entry, dateUpdateBits))
            {
                return work.NotWritten();
            }
            if (!ApplyFeatureVersionProperties(
                work,
                p.Overlay,
                allocator,
                entry.Root,
                hasBigInt,
                hasDateTime2,
                dateUpdateBits,
                releasedAtClose,
                useSessionExtentReservation: useSessionExtentReservation,
                reservedExtentPages: reservedExtentPages,
                baseNames: extBaseNames,
                baseMaps: extBaseMaps))
            {
                return work.NotWritten();
            }
        }
        else if (propSteps.Count > 0)
        {
            // When MSysObjects.LvProp shrinks from an inline blob to a 12-byte LVAL reference during ADD COLUMN
            // (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb after-add-s-live), ACE first updates
            // DateUpdate in place on the inline row (visible in the vacated bytes) before rewriting LvProp to LVAL.
            if (setDateUpdateBeforeSpill && !work.SetDateUpdate(this, entry, dateUpdateBits))
            {
                return work.NotWritten();
            }
            for (int s = 0; s < propSteps.Count; s++)
            {
                DaoPropertyStep step = propSteps[s];
                if (!ApplyObjectProperties(
                    work,
                    p.Overlay,
                    allocator,
                    entry.Root,
                    step.Maps,
                    dateUpdateBits,
                    releasedAtClose,
                    explicitNames: step.Names,
                    useSessionExtentReservation: s == 0 && useSessionExtentReservation,
                    reservedExtentPages: s == 0 ? reservedExtentPages : null,
                    allowSharedLvalPage: true))
                {
                    return work.NotWritten();
                }
            }
        }
        else
        {
            if (!work.SetDateUpdate(this, entry, dateUpdateBits))
            {
                return work.NotWritten();
            }
        }
        return BuildCompiledChange(work, p, allocator, releasedAtClose, reservedExtentPages, out extent, isAlterAddColumn: true);
    }

    private CompiledChange CompileAlterAddColumnWithUniqueIndex(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        TableDefSpec colAddedSpec,
        byte[] storedSingleTdef,
        NewIndex inlineUniqueIndex,
        byte mapSlot,
        byte[] leafBytes,
        uint entryCount,
        uint uniqueEntryCount,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        uint firstFreeBefore = 0;
        byte[] globalMapBefore = [];
        bool captureForExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
        if (captureForExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? captureFailure))
        {
            return NotWritten(captureFailure);
        }
        if (work.Allocate(allocator) is not { } rootPage)
        {
            return work.NotWritten();
        }
        if (!work.Apply(new PageEdit(rootPage, new WholePage(leafBytes), PageRole.Index))
            || !ApplyOwnedMapDeclaration(work, allocator, table.OwnedMap.Page, mapSlot, [rootPage]))
        {
            return work.NotWritten();
        }
        TableDefSpec finalSpec = WithIndex(
            colAddedSpec,
            inlineUniqueIndex,
            new RowLocator(table.OwnedMap.Page, mapSlot),
            rootPage,
            entryCount,
            uniqueEntryCount);
        byte[] finalTdefBytes = EncodeTableDefPreservingTail(finalSpec, storedSingleTdef);
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(finalTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        ulong currentExtent = PageAllocator.ExtentOf(_cache, Math.Max(_pageCount, allocator.ExtentPages), p.Overlay);
        if (!work.SetDateUpdate(this, entry, dateUpdateBits, currentExtent))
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
        return BuildCompiledChange(work, p, allocator, releasedAtClose, reservedExtentPages, out extent);
    }

    /// <summary>
    /// SQL/ADO <c>ALTER TABLE ... ALTER COLUMN ...</c> (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/alt-*</c>,
    /// <c>evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-*</c>,
    /// <c>evidence/r-q85-ready-gate/alter-column-chained-on-populated-table-accdb</c>):
    /// handles <see cref="AlterColumnKind.SetRequired"/> (LvProp only; <c>Long</c> and ACCDB SQL <c>Double</c>, even with existing <c>Null</c> rows),
    /// <see cref="AlterColumnKind.ClearRequiredNoOp"/> (ACE 0-byte no-op), <see cref="AlterColumnKind.SetDefault"/> (ADO LvProp),
    /// <see cref="AlterColumnKind.DropDefault"/> (ADO LvProp preserving <c>Names</c>), and <see cref="AlterColumnKind.ModifyTypeOrSize"/>
    /// (<c>Long-&gt;Double</c>, <c>Double-&gt;Text</c>, <c>Long-&gt;Text</c>, <c>Text-&gt;Memo</c> allocating 2 empty LVAL maps on the table map page
    /// with inline Memo compression, and <c>Text-&gt;Text</c> with optional ADO <c>DEFAULT</c> or ACCDB SQL widen + <c>NOT NULL</c>:
    /// allocates a new physical/variable slot preserving ordinal and <c>ColumnId</c>, and rewrites existing rows in place using ACE's
    /// reused 4,096-byte scratch buffer via <see cref="RowEncoder.TryRewriteAlteredColumn"/>).
    /// </summary>
    public SchemaOutcome AlterModifyColumn(TransactionCoordinator workspace, AlterModifyColumnRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ALTER COLUMN inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache) && (request.Route != SchemaRoute.Sql || isJet4Mdb))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ALTER COLUMN in an exclusive session is not recorded"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AlterModifyColumn while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AlterModifyColumn on {request.Route} route is not recorded"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(request.ColumnName, colNames, out int colIdx, out string? colUndecided))
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided), default, _pageCount);
        }
        if (colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(3381, null), default, _pageCount);
        }
        ColumnDescriptor col = table.Columns[colIdx];
        if (col.TypeCode == NativeTypes.Complex)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on Complex (0x12) column '{col.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (ScalarCodecs.IsCalculated(col, _d.Payload) || col.CalculatedResultType is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.DdlCalculatedColumn: ALTER TABLE ALTER COLUMN on calculated column '{col.Name}' is not recorded"), default, _pageCount);
        }
        if (table.Columns.Any(c => ScalarCodecs.IsCalculated(c, _d.Payload) || c.CalculatedResultType is not null))
        {
            // evidence/r-cplx-rebuild/calc-schema-change (c1a2d8eff3.a1 calls 77..80, 84): shared ACCDB SQL
            // ALTER TABLE ... ALTER COLUMN B TEXT(10) on a table whose calculated column(s) reference a missing/renamed
            // field fails DAO 3799 ("Could not find field 'A'.") with 0 bytes written. All other ALTER COLUMN shapes
            // on tables containing calculated columns (valid calculated expressions, ADO/exclusive routes, NOT NULL,
            // SET/DROP DEFAULT, COUNTER, indexed/AutoNumber targets) are unrecorded and refuse by name.
            if (!isJet4Mdb
                && !workspace.IsExclusiveSession(_cache)
                && request.Route == SchemaRoute.Sql
                && request.Kind == AlterColumnKind.ModifyTypeOrSize
                && !request.SetRequired
                && request.DefaultValue is null
                && request.TargetType is { } calcTargetType
                && (calcTargetType != NewFieldType.Text || request.TargetSize is >= 1 and <= 255)
                && !col.IsAutoNumber
                && !ColumnIsIndexed(table, col)
                && request.RuleBinder is { } calcBinder)
            {
                byte[]? calcRawLvProp = TryReadTableLvPropRaw(entry, EffectiveOverlay(workspace));
                PropertyBlob? calcBlob = calcRawLvProp is { Length: > 0 } ? PropertyBlob.Read(calcRawLvProp, out _) : null;
                if (calcBlob is not null)
                {
                    foreach (ColumnDescriptor calcCol in table.Columns)
                    {
                        if (calcCol.CalculatedResultType is null && !ScalarCodecs.IsCalculated(calcCol, _d.Payload))
                        {
                            continue;
                        }
                        PropertyMap? calcMap = calcBlob.Map(PropertySectionKind.ColumnValues, calcCol.Name);
                        StoredProperty? exprProp = calcMap?.Properties.FirstOrDefault(static p => string.Equals(p.Name, "Expression", StringComparison.OrdinalIgnoreCase));
                        if (exprProp is null)
                        {
                            continue;
                        }
                        PropertyValue decoded = PropertyBlob.Decode(exprProp);
                        string? exprText = decoded.Failure is null ? decoded.Text?.TrimEnd('\0') : null;
                        if (!string.IsNullOrWhiteSpace(exprText)
                            && calcBinder.FindMissingCalculatedField(table, calcCol, exprText) is { } missingField)
                        {
                            return new SchemaOutcome(new SchemaRefusal(3799, null, $"Could not find field '{missingField}'."), default, _pageCount);
                        }
                    }
                }
            }
            return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.DdlAlterColumnOnCalculatedTable: ALTER TABLE ALTER COLUMN '{col.Name}' ({request.Kind}) on table '{entry.Name}' with calculated columns is not recorded"), default, _pageCount);
        }
        if (request.Kind == AlterColumnKind.ReseedCounter)
        {
            if (!col.IsAutoNumber)
            {
                // evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb (after-alter-t3-3259): non-AutoNumber -> COUNTER fails 3259, 0 bytes changed.
                return new SchemaOutcome(new SchemaRefusal(3259, null), default, _pageCount);
            }
            if (isJet4Mdb || request.Route != SchemaRoute.Sql || col.TypeCode != NativeTypes.Long)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' COUNTER on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (type=0x{col.TypeCode:X2}) is not recorded (evidence/r-q55-cat-pct/ddl-alter-col-counter-accdb records ACCDB SQL Long AutoNumber)"), default, _pageCount);
            }
            if (request.CounterSeed is not int seed || request.CounterIncrement is not int inc)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ReseedCounter on '{col.Name}' requires CounterSeed and CounterIncrement"), default, _pageCount);
            }
            if (inc == 0)
            {
                return new SchemaOutcome(new SchemaRefusal(3001, null), default, _pageCount);
            }
            long initial = (long)seed - inc;
            if (initial is < int.MinValue or > int.MaxValue)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"COUNTER({seed}, {inc}) on '{col.Name}': seed - increment overflows signed 32-bit int"), default, _pageCount);
            }
            uint newLast = unchecked((uint)(int)initial);
            if (TryFlushPendingQueryDef(workspace, out bool reseedFlushedQd, out SchemaOutcome? reseedQdFail))
            {
                return reseedQdFail!.Value;
            }
            AcceptOutcome reseedAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileReseedCounter(p, table, newLast, inc));
            return new SchemaOutcome(null, reseedAccepted, _pageCount, PublishedAny: Published(reseedAccepted) || reseedFlushedQd);
        }
        if (col.IsAutoNumber)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on AutoNumber/COUNTER column '{col.Name}' is not recorded (evidence/r-q44-ddl-alter-types and r-q49-dt2-draftprops record non-AutoNumber columns only)"), default, _pageCount);
        }

        if (request.Kind == AlterColumnKind.ClearRequiredNoOp)
        {
            // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 106, 322 TTxt_Emp
            // and calls 176, 366 TNum_Idx): empty nullable SQL same-size Text -> Text and nullable ADO same-type Double -> Double
            // on a plain single-column non-unique ascending index are 0-byte no-ops on both ACCDB and Jet 4 MDB.
            bool admittedNoOpText = !workspace.IsExclusiveSession(_cache)
                && request.Route == SchemaRoute.Sql
                && !request.RequireExistingNotNull
                && !request.ExplicitNull
                && table.RowCount == 0
                && !ColumnIsIndexed(table, col)
                && col.TypeCode == NativeTypes.Text
                && !col.IsFixed;
            bool admittedNoOpAdoDouble = false;
            if (!workspace.IsExclusiveSession(_cache)
                && request.Route == SchemaRoute.Ado
                && !request.RequireExistingNotNull
                && !request.ExplicitNull
                && col.TypeCode == NativeTypes.Double)
            {
                List<PhysicalIndex> doublePis = [.. table.PhysicalIndexes.Where(pi => pi.Columns.Any(ic => ic.PhysicalNumber == col.PhysicalNumber))];
                if (doublePis.Count == 1)
                {
                    PhysicalIndex pi = doublePis[0];
                    List<LogicalIndex> doubleLis = [.. table.LogicalIndexes.Where(li => li.PhysicalNumber == pi.Number)];
                    admittedNoOpAdoDouble = doubleLis.Count == 1
                        && doubleLis[0].IndexType == 0
                        && pi.Flags == PlainIndexFlags
                        && pi.Columns.Count == 1
                        && pi.Columns[0].Ascending;
                }
            }
            bool admittedNoOpLong = request.Route == SchemaRoute.Sql
                && !(isJet4Mdb && (workspace.IsExclusiveSession(_cache) || table.RowCount == 0))
                && !(table.RowCount > 0 && workspace.IsExclusiveSession(_cache))
                && !ColumnIsIndexed(table, col)
                && col.TypeCode == NativeTypes.Long;
            if (!admittedNoOpLong && !admittedNoOpText && !admittedNoOpAdoDouble)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' NULL/no-op on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, excl={workspace.IsExclusiveSession(_cache)}, type=0x{col.TypeCode:X2}) is not recorded (evidence/r-q44-ddl-alter-types/alt-notnull-toggle-accdb-dao, evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb, evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb, evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb)"), default, _pageCount);
            }
            if (admittedNoOpText || admittedNoOpAdoDouble)
            {
                if (!TryReadTableLvProp(entry, out _, out _, out List<PropertyMap> noOpMaps, out SchemaRefusal? noOpLvRefusal, allowOverflowRow: true))
                {
                    return new SchemaOutcome(noOpLvRefusal, default, _pageCount);
                }
                bool isAlreadyRequired = noOpMaps.Any(m =>
                    m.Kind == PropertySectionKind.ColumnValues
                    && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase)
                    && m.Properties.Any(p => string.Equals(p.Name, "Required", StringComparison.Ordinal) && p.Payload.Length > 0 && p.Payload[0] != 0));
                if (isAlreadyRequired)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' no-op on Required=True column is not recorded (evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb records nullable columns only)"), default, _pageCount);
                }
            }
            if (request.RequireExistingNotNull)
            {
                if (!TryReadTableLvProp(entry, out _, out _, out List<PropertyMap> clearMaps, out SchemaRefusal? clearLvRefusal))
                {
                    return new SchemaOutcome(clearLvRefusal, default, _pageCount);
                }
                bool hasRequiredTrue = clearMaps.Any(m =>
                    m.Kind == PropertySectionKind.ColumnValues
                    && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase)
                    && m.Properties.Any(p => string.Equals(p.Name, "Required", StringComparison.Ordinal) && p.Payload.Length > 0 && p.Payload[0] != 0));
                if (!hasRequiredTrue)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"no-op ALTER TABLE ALTER COLUMN '{col.Name}' omitting NULL/NOT NULL on a nullable column is not recorded (evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb records Required=True columns only)"), default, _pageCount);
                }
            }
            // evidence/r-q44-ddl-alter-types/alt-notnull-toggle-accdb-dao (after-ddl-2),
            // evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 p0-alter-base -> p1-b-long-null), and
            // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 97, 106, 285, 286):
            // ALTER COLUMN <col> LONG NULL / ALTER COLUMN <col> LONG writes 0 bytes (Required stays unchanged) on ACCDB & Jet 4 MDB.
            return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
        }

        if (request.Kind == AlterColumnKind.SetRequired)
        {
            bool setRequiredTypeAdmitted =
                col.TypeCode == NativeTypes.Long
                || (!isJet4Mdb && !workspace.IsExclusiveSession(_cache) && col.TypeCode == NativeTypes.Double);
            if (request.Route != SchemaRoute.Sql || ColumnIsIndexed(table, col) || !setRequiredTypeAdmitted)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' NOT NULL on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, type=0x{col.TypeCode:X2}) is not recorded (evidence/r-q44-ddl-alter-types/alt-notnull-toggle-accdb-dao, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb, r-q85-ready-gate/alter-column-chained-on-populated-table-accdb)"), default, _pageCount);
            }
            if (!TryReadTableLvProp(entry, out LongValuePlan? reqOldPlan, out List<string> reqNames, out List<PropertyMap> reqMaps, out SchemaRefusal? reqLvRefusal))
            {
                return new SchemaOutcome(reqLvRefusal, default, _pageCount);
            }
            if (reqOldPlan is { Form: LongValueForm.Chain }
                || (isJet4Mdb && reqOldPlan is not null)
                || (col.TypeCode == NativeTypes.Double && reqMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues)))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' NOT NULL on '{entry.Name}' with {(isJet4Mdb ? "existing Jet 4 MDB" : reqOldPlan is { Form: LongValueForm.Chain } ? "chained" : "non-ColumnValues")} MSysObjects.LvProp is not recorded"), default, _pageCount);
            }
            UpsertColumnProperty(reqNames, reqMaps, col.Name, SqlFieldRequired);
            if (col.TypeCode == NativeTypes.Double)
            {
                int reqBlobLen = PropertyBlob.Encode(reqNames, reqMaps).Length;
                if (reqBlobLen == LongValuePlan.InlinePayloadMax + 1)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' NOT NULL property blob is 65 bytes (unrecorded band between inline 64 and LVAL 66)"), default, _pageCount);
                }
            }
            if (TryFlushPendingQueryDef(workspace, out bool reqFlushedQd, out SchemaOutcome? reqQdFail))
            {
                return reqQdFail!.Value;
            }
            ulong reqExtent = _pageCount;
            AcceptOutcome reqAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileAlterColumnLvPropOnly(p, entry.Root, reqNames, [.. reqMaps], dateUpdateBits, workspace.SessionReservedPages(_cache), !workspace.HasGlobalMapActivity(_cache), out reqExtent));
            return new SchemaOutcome(null, reqAccepted, reqAccepted.Accepted ? reqExtent : _pageCount, PublishedAny: Published(reqAccepted) || reqFlushedQd);
        }

        if (request.Kind is AlterColumnKind.SetDefault or AlterColumnKind.DropDefault)
        {
            if (request.Route != SchemaRoute.Ado)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN {request.Kind} on {request.Route} route is not recorded (ADO only; DAO fails 3293 at SQL parse)"), default, _pageCount);
            }
            if (ColumnIsIndexed(table, col))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN {request.Kind} on indexed/PRIMARY KEY column '{col.Name}' is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb record unindexed columns only)"), default, _pageCount);
            }
            if (!TryReadTableLvProp(entry, out LongValuePlan? defOldPlan, out List<string> defNames, out List<PropertyMap> defMaps, out SchemaRefusal? defLvRefusal))
            {
                return new SchemaOutcome(defLvRefusal, default, _pageCount);
            }
            if (defOldPlan is not { Form: LongValueForm.SingleRow } || defMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' {request.Kind} when MSysObjects.LvProp is not already ColumnValues-only SingleRow LVAL is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb)"), default, _pageCount);
            }
            if (request.Kind == AlterColumnKind.SetDefault)
            {
                if (request.DefaultValue is null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, "ALTER COLUMN SET DEFAULT requires a default expression"), default, _pageCount);
                }
                NewFieldType? fieldType = NewFieldTypeOf(col);
                if (fieldType is null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN SET DEFAULT on column '{col.Name}' of type 0x{col.TypeCode:X2} is not recorded"), default, _pageCount);
                }
                if (ClassifyDefaultValue(fieldType.Value, request.DefaultValue, out _, out string? defUndecided, isJet4Mdb) != DefaultValueCheckKind.Valid)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, defUndecided ?? $"failing ALTER COLUMN SET DEFAULT post-failure bytes are not recorded"), default, _pageCount);
                }
                UpsertColumnProperty(defNames, defMaps, col.Name, DefaultValueProperty(request.DefaultValue));
            }
            else
            {
                int mapIdx = defMaps.FindIndex(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase));
                if (mapIdx < 0)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN '{col.Name}' DROP DEFAULT when the column has no DefaultValue property is not recorded"), default, _pageCount);
                }
                List<StoredProperty> kept = [.. defMaps[mapIdx].Properties.Where(p => !string.Equals(p.Name, "DefaultValue", StringComparison.Ordinal))];
                if (kept.Count == defMaps[mapIdx].Properties.Count)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN '{col.Name}' DROP DEFAULT when the column has no DefaultValue property is not recorded"), default, _pageCount);
                }
                if (kept.Count == 0)
                {
                    defMaps.RemoveAt(mapIdx);
                }
                else
                {
                    defMaps[mapIdx] = new PropertyMap(defMaps[mapIdx].Kind, defMaps[mapIdx].MapName, kept);
                }
                if (defMaps.Count == 0)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN '{col.Name}' DROP DEFAULT leaving zero property maps in MSysObjects.LvProp is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb retain sibling column maps)"), default, _pageCount);
                }
            }
            int defBlobLen = PropertyBlob.Encode(defNames, defMaps).Length;
            if (defBlobLen <= LongValuePlan.InlinePayloadMax || defBlobLen > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN {request.Kind} property blob ({defBlobLen} bytes) outside SingleRow LVAL range ({LongValuePlan.InlinePayloadMax + 1}..{LongValuePlan.SingleRowPayloadMax}) is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb)"), default, _pageCount);
            }
            if (TryFlushPendingQueryDef(workspace, out bool defFlushedQd, out SchemaOutcome? defQdFail))
            {
                return defQdFail!.Value;
            }
            ulong defExtent = _pageCount;
            AcceptOutcome defAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileAlterColumnLvPropOnly(p, entry.Root, defNames, [.. defMaps], dateUpdateBits, workspace.SessionReservedPages(_cache), !workspace.HasGlobalMapActivity(_cache), out defExtent));
            return new SchemaOutcome(null, defAccepted, defAccepted.Accepted ? defExtent : _pageCount, PublishedAny: Published(defAccepted) || defFlushedQd);
        }

        // AlterColumnKind.ModifyTypeOrSize
        if (request.TargetType is not { } targetType)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE ALTER COLUMN ModifyTypeOrSize requires a TargetType"), default, _pageCount);
        }
        bool isExclusive = workspace.IsExclusiveSession(_cache);
        int indexedPhysIdx = -1;
        bool isColIndexed = ColumnIsIndexed(table, col);
        if (isColIndexed)
        {
            // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 153-155, 348-350
            // TNum_IdxEmp, TNum_Idx, TNum_Pk on ACCDB & Jet 4 MDB):
            // shared SQL ALTER COLUMN LONG -> DOUBLE admits a single-column ascending non-FK index (empty or populated) or
            // empty single-column PK, replacing its map slot and rebuilding its single-page leaf with Double keys.
            // evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb (63802b5fea.a1 calls 201,
            // 232, 280, 301 MM_Dao, MM_Ado on ACCDB & Jet 4 MDB):
            // shared SQL ALTER COLUMN narrowing an indexed variable TEXT column (plain ascending single-column index 0x80)
            // truncates rows and rebuilds the single-page leaf with truncated Text keys; ADO refuses ACE 3163 when any row exceeds TargetSize.
            bool canTryIndexedLongToDouble = !isExclusive
                && request.Route == SchemaRoute.Sql
                && request.DefaultValue is null
                && !request.SetRequired
                && col.TypeCode == NativeTypes.Long
                && targetType == NewFieldType.Double;
            bool canTryIndexedTextNarrow = !isExclusive
                && request.Route is SchemaRoute.Sql or SchemaRoute.Ado
                && request.DefaultValue is null
                && !request.SetRequired
                && col.TypeCode == NativeTypes.Text
                && !col.IsFixed
                && targetType == NewFieldType.Text
                && request.TargetSize * 2 < col.Length;
            if (!canTryIndexedLongToDouble && !canTryIndexedTextNarrow)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on indexed column '{col.Name}' is not recorded"), default, _pageCount);
            }
            for (int pi = 0; pi < table.PhysicalIndexes.Count; pi++)
            {
                if (table.PhysicalIndexes[pi].Columns.Any(ic => ic.PhysicalNumber == col.PhysicalNumber))
                {
                    if (indexedPhysIdx >= 0)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on column '{col.Name}' participating in multiple physical indexes is not recorded"), default, _pageCount);
                    }
                    indexedPhysIdx = pi;
                }
            }
            PhysicalIndex targetPi = table.PhysicalIndexes[indexedPhysIdx];
            List<LogicalIndex> logicalsOnPi = [.. table.LogicalIndexes.Where(li => li.PhysicalNumber == targetPi.Number)];
            bool isRecordedPlainAscIndex = logicalsOnPi.Count == 1
                && logicalsOnPi[0].IndexType == 0
                && targetPi.Flags == PlainIndexFlags
                && targetPi.Columns.Count == 1
                && targetPi.Columns[0].Ascending;
            bool isRecordedEmptyPkIndex = canTryIndexedLongToDouble
                && table.RowCount == 0
                && logicalsOnPi.Count == 1
                && logicalsOnPi[0].IndexType == _d.IndexDescriptor.PrimaryKeyType
                && targetPi.Flags == PrimaryKeyIndexFlags
                && targetPi.Columns.Count == 1
                && targetPi.Columns[0].Ascending;
            if (!isRecordedPlainAscIndex && !isRecordedEmptyPkIndex)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on indexed column '{col.Name}' (logicals={logicalsOnPi.Count}, flags=0x{targetPi.Flags:X2}, cols={targetPi.Columns.Count}, rows={table.RowCount}) is not recorded (evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb and evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb record single-column plain ascending index 0x80 and empty Long->Double PK 0x89)"), default, _pageCount);
            }
        }
        if ((col.ExtendedFlags & 0x01) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN on compressed Text column '{col.Name}' is not recorded"), default, _pageCount);
        }
        bool isSharedSqlNumericSuccess = !isExclusive
            && request.Route == SchemaRoute.Sql
            && request.DefaultValue is null
            && !request.SetRequired
            && ((col.TypeCode == NativeTypes.Byte && targetType == NewFieldType.Short)
                || (col.TypeCode == NativeTypes.Integer && targetType == NewFieldType.Long)
                || (col.TypeCode == NativeTypes.Long && targetType == NewFieldType.Double)
                || (col.TypeCode == NativeTypes.Double && targetType == NewFieldType.Long)
                || (!isJet4Mdb && col.TypeCode == NativeTypes.Long && targetType == NewFieldType.Short)
                || (!isJet4Mdb && col.TypeCode == NativeTypes.Integer && targetType == NewFieldType.Byte));
        // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 52, 258, 259):
        // LONG -> BYTE (ACCDB & MDB) and LONG -> SHORT (MDB) are recorded only as 0-byte ACE 3464 overflow refusals.
        bool isSharedSqlNumericOverflowOnly = !isExclusive
            && request.Route == SchemaRoute.Sql
            && request.DefaultValue is null
            && !request.SetRequired
            && table.RowCount > 0
            && col.TypeCode == NativeTypes.Long
            && (targetType == NewFieldType.Byte || (isJet4Mdb && targetType == NewFieldType.Short));
        bool isSharedSqlNumericChain = isSharedSqlNumericSuccess || isSharedSqlNumericOverflowOnly;
        // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 119-122, 335-338
        // TTxt_Ado, TTxt_WithNull; calls 175, 365 TNum_AdoPop);
        // evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb (63802b5fea.a1 calls 230,
        // 232, 299, 301 MM2_Ado, MM_Ado on ACCDB & Jet 4 MDB):
        // shared ADO admits Text widen+NOT NULL, Text/Memo narrow to Text (failing ACE 3163 when any row exceeds TargetSize), and Long -> Double.
        bool isAdoTextNarrowing3163Check = !isExclusive
            && request.Route == SchemaRoute.Ado
            && request.DefaultValue is null
            && targetType == NewFieldType.Text
            && ((col.TypeCode == NativeTypes.Text && !col.IsFixed && request.TargetSize * 2 < col.Length)
                || (!request.SetRequired && col.TypeCode == NativeTypes.Memo));
        bool isAdoTextWidenNotNull = !isExclusive
            && request.Route == SchemaRoute.Ado
            && request.DefaultValue is null
            && request.SetRequired
            && col.TypeCode == NativeTypes.Text
            && !col.IsFixed
            && targetType == NewFieldType.Text
            && request.TargetSize * 2 > col.Length;
        bool isSharedAdoLongToDouble = !isExclusive
            && request.Route == SchemaRoute.Ado
            && request.DefaultValue is null
            && !request.SetRequired
            && col.TypeCode == NativeTypes.Long
            && targetType == NewFieldType.Double;
        bool admittedTransition =
            isSharedSqlNumericChain
            || isSharedAdoLongToDouble
            || isAdoTextWidenNotNull
            || isAdoTextNarrowing3163Check
            || (col.TypeCode == NativeTypes.Long && targetType == NewFieldType.Double && !isJet4Mdb && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Long && targetType == NewFieldType.DateTime && !isJet4Mdb && !isExclusive && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Boolean && targetType == NewFieldType.DateTime && !isJet4Mdb && !isExclusive && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Integer && targetType == NewFieldType.Long && !isJet4Mdb && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Double && targetType == NewFieldType.Text && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Text && targetType == NewFieldType.Long && !isJet4Mdb && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Text && !col.IsFixed && targetType == NewFieldType.Memo && !isExclusive && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Memo && targetType == NewFieldType.Text && !isExclusive && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Memo && targetType == NewFieldType.Double && !isJet4Mdb && !isExclusive && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Double && targetType == NewFieldType.YesNo && !isJet4Mdb && !isExclusive && request.Route == SchemaRoute.Sql && request.DefaultValue is null && !request.SetRequired)
            || (col.TypeCode == NativeTypes.Long && targetType == NewFieldType.Text && request.DefaultValue is null && !request.SetRequired
                && ((!isJet4Mdb && (request.Route == SchemaRoute.Sql || (request.Route == SchemaRoute.Ado && table.RowCount == 0))) || (isJet4Mdb && request.Route == SchemaRoute.Sql)))
            || (col.TypeCode == NativeTypes.Text && targetType == NewFieldType.Text && request.DefaultValue is null
                && request.Route == SchemaRoute.Sql
                && (request.SetRequired ? (!col.IsFixed && !isExclusive && request.TargetSize * 2 != col.Length) : (!isJet4Mdb || (!isExclusive && !col.IsFixed)) && request.TargetSize * 2 != col.Length))
            || (col.TypeCode == NativeTypes.Text && targetType == NewFieldType.Text && request.DefaultValue is not null && !request.SetRequired
                && request.Route == SchemaRoute.Ado && request.TargetSize * 2 > col.Length);
        if (!admittedTransition)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' from type 0x{col.TypeCode:X2} (len {col.Length}) to {targetType}({request.TargetSize}) on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (rows={table.RowCount}, default={request.DefaultValue is not null}, required={request.SetRequired}) is not recorded (recorded: ACCDB SQL Long->Double/Double->Text/Text->Memo/Text widen+narrow/Text widen+NOT NULL, empty ACCDB ADO Long->Text, MDB SQL Long->Text, ADO Text widen+DEFAULT)"), default, _pageCount);
        }
        if (targetType == NewFieldType.Text && request.TargetSize is < 1 or > 255)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' to Text({request.TargetSize}) outside 1..255"), default, _pageCount);
        }

        List<string>? modNames = null;
        PropertyMap[]? modMaps = null;
        bool modSetDateUpdateBeforeSpill = false;
        if (!TryReadTableLvProp(entry, out LongValuePlan? modOldPlan, out List<string> existingModNames, out List<PropertyMap> existingModMaps, out SchemaRefusal? modLvRefusal, allowOverflowRow: true))
        {
            return new SchemaOutcome(modLvRefusal, default, _pageCount);
        }
        if (request.SetRequired)
        {
            if (modOldPlan is { Form: LongValueForm.Chain } || existingModMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' with NOT NULL when MSysObjects.LvProp holds chained or non-ColumnValues sections is not recorded"), default, _pageCount);
            }
            bool alreadyRequired = existingModMaps.Any(m =>
                m.Kind == PropertySectionKind.ColumnValues
                && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase)
                && m.Properties.Any(p => string.Equals(p.Name, "Required", StringComparison.Ordinal) && p.Payload.Length > 0 && p.Payload[0] != 0));
            if (!alreadyRequired)
            {
                if (modOldPlan is not null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' with NOT NULL when MSysObjects.LvProp already exists for another column is not recorded"), default, _pageCount);
                }
                UpsertColumnProperty(existingModNames, existingModMaps, col.Name, SqlFieldRequired);
                int reqBlobLen = PropertyBlob.Encode(existingModNames, existingModMaps).Length;
                if (reqBlobLen > LongValuePlan.InlinePayloadMax)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' with NOT NULL whose MSysObjects.LvProp blob ({reqBlobLen} bytes) exceeds inline limit ({LongValuePlan.InlinePayloadMax} bytes) is not recorded"), default, _pageCount);
                }
                modNames = existingModNames;
                modMaps = [.. existingModMaps];
            }
        }
        else if (request.DefaultValue is not null)
        {
            if (request.Route != SchemaRoute.Ado)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN ... DEFAULT on {request.Route} route is not recorded (ADO only)"), default, _pageCount);
            }
            if (modOldPlan is not { Form: LongValueForm.SingleRow } || existingModMaps.Any(m => m.Kind != PropertySectionKind.ColumnValues))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' ... DEFAULT when MSysObjects.LvProp is not already ColumnValues-only SingleRow LVAL is not recorded (evidence/r-q49-dt2-draftprops/ddl-default-alter-ado-accdb, ddl-default-alter-ado-mdb)"), default, _pageCount);
            }
            if (ClassifyDefaultValue(targetType, request.DefaultValue, out _, out string? modDefUndecided, isJet4Mdb) != DefaultValueCheckKind.Valid)
            {
                return new SchemaOutcome(new SchemaRefusal(null, modDefUndecided ?? "failing ALTER TABLE ALTER COLUMN DEFAULT post-failure bytes are not recorded"), default, _pageCount);
            }
            UpsertColumnProperty(existingModNames, existingModMaps, col.Name, DefaultValueProperty(request.DefaultValue));
            int modBlobLen = PropertyBlob.Encode(existingModNames, existingModMaps).Length;
            if (modBlobLen <= LongValuePlan.InlinePayloadMax || modBlobLen > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER COLUMN DEFAULT property blob ({modBlobLen} bytes) outside SingleRow LVAL range ({LongValuePlan.InlinePayloadMax + 1}..{LongValuePlan.SingleRowPayloadMax}) is not recorded"), default, _pageCount);
            }
            modNames = existingModNames;
            modMaps = [.. existingModMaps];
        }
        else if (modOldPlan is not null)
        {
            bool requiredOnlyColumnValuesLvProp = existingModMaps.All(m =>
                m.Kind == PropertySectionKind.ColumnValues
                && m.Properties.All(p => string.Equals(p.Name, "Required", StringComparison.Ordinal)));
            bool preserveExistingTableLvProp =
                (request.Route == SchemaRoute.Ado
                    && col.TypeCode == NativeTypes.Text
                    && !col.IsFixed
                    && targetType == NewFieldType.Text
                    && request.TargetSize is int adoNarrowSize
                    && adoNarrowSize * 2 < col.Length)
                || (request.Route == SchemaRoute.Sql
                && ((col.TypeCode == NativeTypes.Long && targetType == NewFieldType.Text)
                    || (col.TypeCode == NativeTypes.Double && targetType == NewFieldType.Text)
                    || (!isJet4Mdb && col.TypeCode == NativeTypes.Integer && targetType == NewFieldType.Long)
                    || (!isJet4Mdb && col.TypeCode == NativeTypes.Text && targetType == NewFieldType.Long)
                    || (col.TypeCode == NativeTypes.Text && !col.IsFixed && targetType == NewFieldType.Text)
                    || (requiredOnlyColumnValuesLvProp && !isJet4Mdb && !isExclusive && col.TypeCode == NativeTypes.Text && !col.IsFixed && targetType == NewFieldType.Memo)
                    || (requiredOnlyColumnValuesLvProp && !isJet4Mdb && !isExclusive && col.TypeCode == NativeTypes.Memo && targetType == NewFieldType.Double)
                    || (requiredOnlyColumnValuesLvProp && !isJet4Mdb && !isExclusive && col.TypeCode == NativeTypes.Double && targetType == NewFieldType.YesNo)
                    || (requiredOnlyColumnValuesLvProp && !isJet4Mdb && !isExclusive && col.TypeCode == NativeTypes.Boolean && targetType == NewFieldType.DateTime)
                    || (requiredOnlyColumnValuesLvProp && !isJet4Mdb && !isExclusive && col.TypeCode == NativeTypes.Long && targetType == NewFieldType.DateTime)));
            if (!preserveExistingTableLvProp)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' type/size change without DEFAULT on '{entry.Name}' with existing MSysObjects.LvProp is not recorded"), default, _pageCount);
            }
        }

        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }

        ushort newPhys = spec.MaxColumns;
        ushort newMaxCols = (ushort)(spec.MaxColumns + 1);
        ushort newVarCols = spec.VariableColumns;
        uint sortInfo = (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);
        ColumnSpec oldColSpec = spec.Columns[colIdx];
        ColumnSpec newColSpec;
        bool addLvalMaps = targetType == NewFieldType.Memo;
        byte lvalOwnedSlot = 0;
        byte lvalFreeSlot = 0;
        List<LvalColumnMapSpec> newLvalMaps = [.. spec.LvalColumnMaps];
        (uint MapPage, byte OwnedSlot, byte FreeSlot)? lvalMapsToDelete = null;
        List<uint>? releasedLvalPages = null;
        if (col.UsesLongValueStorage)
        {
            // evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 p3-b-memo -> p4-b-double):
            // altering an inline-only Memo column to Double deletes its 2 empty LVAL map slots on the table map page
            // and removes the column's LvalColumnMap entry from the TableDef.
            // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 accdb-after-g2-alter
            // pages 1, 57, 58, 61; mdb-after-g2-alter pages 1, 34): altering Memo -> Text(n) deletes the 2 LVAL map
            // slots, removes LvalColumnMaps, leaves the old LVAL page body intact, and frees its owned LVAL pages on
            // page 1 at Close.
            int lvIdx = newLvalMaps.FindIndex(m => m.PhysicalNumber == col.PhysicalNumber);
            if (lvIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"LVAL column '{col.Name}' has no LVAL map entry in '{entry.Name}' TableDef"), default, _pageCount);
            }
            LvalColumnMapSpec lvMap = newLvalMaps[lvIdx];
            if (lvMap.OwnedMap.Page != table.OwnedMap.Page || lvMap.FreeMap.Page != table.OwnedMap.Page)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"LVAL column '{col.Name}' maps are not on table map page {table.OwnedMap.Page}"), default, _pageCount);
            }
            if (PinCopy(table.OwnedMap.Page) is not { } lvMapPage
                || DataPages.CheckedSlot(lvMapPage, lvMap.OwnedMap.Row, _d, out _) is not { Deleted: false } lvOwnedSlot
                || DataPages.CheckedSlot(lvMapPage, lvMap.FreeMap.Row, _d, out _) is not { Deleted: false } lvFreeSlot
                || MapDeclaration.Decode(lvMapPage.AsSpan(lvOwnedSlot.Start, lvOwnedSlot.Length), _d, out _) is not { IsInline: true }
                || MapDeclaration.Decode(lvMapPage.AsSpan(lvFreeSlot.Start, lvFreeSlot.Length), _d, out _) is not { IsInline: true })
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' from Memo with indirect or unreadable LVAL maps is not recorded"), default, _pageCount);
            }
            IReadOnlyList<uint>? lvOwned = UsageMaps.Pages(Source, _d, lvMap.OwnedMap, _pageCount, out TraversalFailure? lvOwnedFail);
            IReadOnlyList<uint>? lvFree = UsageMaps.Pages(Source, _d, lvMap.FreeMap, _pageCount, out TraversalFailure? lvFreeFail);
            if (lvOwned is null || lvFree is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' from Memo LVAL maps could not be read: {lvOwnedFail?.Predicate ?? lvFreeFail?.Predicate}"), default, _pageCount);
            }
            if (targetType == NewFieldType.Text)
            {
                // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 accdb-after-g2-alter,
                // mdb-after-g2-alter): 0 or 1 LVAL page;
                // evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb (63802b5fea.a1
                // hma0 -> hma1, hmm0 -> hmm1 MM2_Dao): multi-page LVAL chains + single-row LVAL pages are all released
                // in page 1 at Close when converting Memo -> Text(255).
                if (!lvFree.All(lvOwned.Contains))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' from Memo to Text with mismatched LVAL maps ({lvOwned.Count} owned, {lvFree.Count} free) is not recorded"), default, _pageCount);
                }
                if (lvOwned.Count > 0)
                {
                    releasedLvalPages = [.. lvOwned];
                }
            }
            else if (lvOwned.Count > 0 || lvFree.Count > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' from Memo with non-empty LVAL maps is not recorded ({lvOwned.Count} owned)"), default, _pageCount);
            }
            newLvalMaps.RemoveAt(lvIdx);
            lvalMapsToDelete = (table.OwnedMap.Page, lvMap.OwnedMap.Row, lvMap.FreeMap.Row);
        }
        if (addLvalMaps)
        {
            if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } mapPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s maps are not on one readable map page"), default, _pageCount);
            }
            if (_d.DataPage.Owner.Read(mapPage) != 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} has owner {_d.DataPage.Owner.Read(mapPage)}, expected 0"), default, _pageCount);
            }
            ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
            if (mapRowCount + 2 > MaxSinglePageMaps)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page holds {mapRowCount} maps: appending 2 LVAL maps exceeds single-page capacity ({MaxSinglePageMaps})"), default, _pageCount);
            }
            for (int mapSlotIdx = 0; mapSlotIdx < (int)mapRowCount; mapSlotIdx++)
            {
                SlotView? mapSlot = DataPages.CheckedSlot(mapPage, mapSlotIdx, _d, out string? mapSlotFail);
                if (mapSlot is not { } ms || ms.Deleted)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} slot {mapSlotIdx} is {(mapSlot is null ? mapSlotFail : "deleted")}: appending 2 LVAL maps for ALTER COLUMN '{col.Name}' MEMO after deleted map slots is not recorded"), default, _pageCount);
                }
            }
            byte[] mapDryRun = mapPage.ToArray();
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            string? mapFail2 = null;
            if (!DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalOwnedSlot, out string? mapFail1)
                || !DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalFreeSlot, out mapFail2)
                || lvalOwnedSlot != (byte)mapRowCount
                || lvalFreeSlot != (byte)(mapRowCount + 1))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} cannot append 2 LVAL maps: {mapFail1 ?? mapFail2 ?? "unexpected slot"}"), default, _pageCount);
            }
            newLvalMaps.Add(new LvalColumnMapSpec(newPhys, new RowLocator(table.OwnedMap.Page, lvalOwnedSlot), new RowLocator(table.OwnedMap.Page, lvalFreeSlot)));
        }
        if (targetType == NewFieldType.Memo)
        {
            ushort newVarIdx = spec.VariableColumns;
            newVarCols = (ushort)(spec.VariableColumns + 1);
            newColSpec = oldColSpec with
            {
                TypeCode = NativeTypes.Memo,
                PhysicalNumber = newPhys,
                VariableIndex = newVarIdx,
                TypeInfo = sortInfo,
                Flags = VariableColumnFlags,
                ExtendedFlags = 0x00,
                FixedOffset = 0,
                Length = 0,
            };
        }
        else if (targetType == NewFieldType.YesNo)
        {
            // evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 p4-b-double -> p5-b-yesno):
            // Yes/No column uses mask-bit storage (FixedColumnFlags, FixedOffset=0, Length=1, VariableIndex=VariableColumns).
            newColSpec = oldColSpec with
            {
                TypeCode = NativeTypes.Boolean,
                PhysicalNumber = newPhys,
                VariableIndex = spec.VariableColumns,
                TypeInfo = sortInfo,
                Flags = FixedColumnFlags,
                ExtendedFlags = 0x00,
                FixedOffset = 0,
                Length = 1,
            };
        }
        else if (targetType is NewFieldType.Byte or NewFieldType.Short or NewFieldType.Long or NewFieldType.Double or NewFieldType.DateTime)
        {
            int droppedCols = spec.MaxColumns - spec.Columns.Count;
            int droppedVarCols = spec.VariableColumns - table.Columns.Count(c => !c.IsFixed);
            int fixedEnd = 0;
            ushort targetLength = targetType switch
            {
                NewFieldType.Byte => 1,
                NewFieldType.Short => 2,
                NewFieldType.Long => 4,
                _ => 8,
            };
            bool checkFixedGap = droppedCols != droppedVarCols
                && (isSharedSqlNumericChain
                    || (targetType == NewFieldType.DateTime && col.TypeCode is NativeTypes.Boolean or NativeTypes.Long)
                    || (targetType == NewFieldType.Double && col.TypeCode == NativeTypes.Memo));
            List<(int Start, int End)>? liveFixedForGap = checkFixedGap ? [] : null;
            foreach (ColumnDescriptor existingCol in table.Columns)
            {
                if (existingCol.IsFixed && existingCol.TypeCode != NativeTypes.Boolean)
                {
                    int colEnd = existingCol.FixedOffset + existingCol.Length;
                    fixedEnd = Math.Max(fixedEnd, colEnd);
                    liveFixedForGap?.Add((existingCol.FixedOffset, colEnd));
                }
            }
            bool hasLargeFixedGap = false;
            int interiorGapBytes = 0;
            int? firstFitOffset = null;
            if (liveFixedForGap is not null)
            {
                liveFixedForGap.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                int cursor = 0;
                foreach ((int start, int end) in liveFixedForGap)
                {
                    if (start > cursor)
                    {
                        int gap = start - cursor;
                        interiorGapBytes += gap;
                        if (firstFitOffset is null && gap >= targetLength)
                        {
                            firstFitOffset = cursor;
                        }
                        if (gap >= 8)
                        {
                            hasLargeFixedGap = true;
                        }
                    }
                    if (end > cursor)
                    {
                        cursor = end;
                    }
                }
            }
            if (droppedCols != droppedVarCols
                && !isSharedSqlNumericChain
                && !((targetType == NewFieldType.DateTime
                        && col.TypeCode == NativeTypes.Boolean
                        && droppedCols - droppedVarCols is 1 or 2
                        && interiorGapBytes is > 0 and < 8
                        && !hasLargeFixedGap)
                    || (targetType == NewFieldType.Double
                        && col.TypeCode == NativeTypes.Memo
                        && droppedCols - droppedVarCols == 1
                        && interiorGapBytes is > 0 and < 8
                        && !hasLargeFixedGap)
                    || (targetType == NewFieldType.DateTime
                        && col.TypeCode == NativeTypes.Long
                        && !isJet4Mdb
                        && !isExclusive
                        && droppedCols - droppedVarCols == 1
                        && interiorGapBytes == 0
                        && !hasLargeFixedGap)))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' to fixed {targetType} after an earlier dropped/altered fixed column (MaxColumns={spec.MaxColumns}, Columns={spec.Columns.Count}, DroppedVar={droppedVarCols}) is not recorded"), default, _pageCount);
            }
            // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 accdb-after-g2-alter
            // TNum p49/p52: BYTE->SHORT->LONG->DOUBLE->LONG places final LONG in interior gap [4..8);
            // TNum2 p53/p56: DOUBLE->LONG->SHORT->BYTE places SHORT in [4..6) and BYTE at [6..7)):
            // numeric fixed transitions use first-fit over interior gaps between currently live fixed columns.
            int targetOffset = isSharedSqlNumericChain && firstFitOffset is int fit ? fit : fixedEnd;
            if (targetOffset + targetLength > ushort.MaxValue)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"fixed column bytes ({targetOffset + targetLength}) exceed 16-bit FixedOffset range"), default, _pageCount);
            }
            byte targetCode = targetType switch
            {
                NewFieldType.Byte => NativeTypes.Byte,
                NewFieldType.Short => NativeTypes.Integer,
                NewFieldType.Double => NativeTypes.Double,
                NewFieldType.DateTime => NativeTypes.DateTime,
                _ => NativeTypes.Long,
            };
            newColSpec = oldColSpec with
            {
                TypeCode = targetCode,
                PhysicalNumber = newPhys,
                VariableIndex = spec.VariableColumns,
                TypeInfo = sortInfo,
                Flags = FixedColumnFlags,
                ExtendedFlags = 0x00,
                FixedOffset = (ushort)targetOffset,
                Length = targetLength,
            };
        }
        else
        {
            ushort newVarIdx = spec.VariableColumns;
            newVarCols = (ushort)(spec.VariableColumns + 1);
            newColSpec = oldColSpec with
            {
                TypeCode = NativeTypes.Text,
                PhysicalNumber = newPhys,
                VariableIndex = newVarIdx,
                TypeInfo = sortInfo,
                Flags = VariableColumnFlags,
                ExtendedFlags = 0x00,
                FixedOffset = 0,
                Length = (ushort)(request.TargetSize * 2),
            };
        }

        List<ColumnSpec> newCols = [.. spec.Columns];
        newCols[colIdx] = newColSpec;
        TableDefSpec newSpec = spec with
        {
            MaxColumns = newMaxCols,
            VariableColumns = newVarCols,
            Columns = newCols,
            LvalColumnMaps = newLvalMaps,
        };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s altered TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)"), default, _pageCount);
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        // Validate single-page index map replacement if altering an indexed Long -> Double column
        // (evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb TNum_IdxEmp, TNum_Idx, TNum_Pk).
        RowLocator oldIdxMapLoc = default;
        uint oldIdxRootPage = 0;
        byte newIdxMapSlot = 0;
        byte[]? rebuiltIdxLeafBytes = null;
        uint rebuiltIdxEntryCount = 0;
        uint rebuiltIdxUniqueCount = 0;
        if (indexedPhysIdx >= 0)
        {
            PhysicalIndexSpec targetPiSpec = spec.PhysicalIndexes[indexedPhysIdx];
            oldIdxMapLoc = targetPiSpec.OwnedMap;
            oldIdxRootPage = targetPiSpec.RootPage;
            if (oldIdxMapLoc.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } idxMapPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s index map is not on table map page {table.OwnedMap.Page}"), default, _pageCount);
            }
            if (DataPages.CheckedSlot(idxMapPage, oldIdxMapLoc.Row, _d, out _) is not { Deleted: false }
                || MapPages.InlinePages(idxMapPage, oldIdxMapLoc.Row, _d, out _) is not { Count: 1 } oldIdxOwnedPages
                || oldIdxOwnedPages[0] != oldIdxRootPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' over multi-page or unreadable index map is not recorded"), default, _pageCount);
            }
            ulong mapRowCount = _d.DataPage.RowCount.Read(idxMapPage);
            if (mapRowCount + 1 > MaxSinglePageMaps)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page holds {mapRowCount} maps: appending replacement index map exceeds single-page capacity ({MaxSinglePageMaps})"), default, _pageCount);
            }
            byte[] mapDryRun = idxMapPage.ToArray();
            if (!DataPages.TryAppendRow(mapDryRun, MapDeclaration.EncodeInline(0, [0], _d), _d, out newIdxMapSlot, out string? idxMapAppFail)
                || newIdxMapSlot != (byte)mapRowCount)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} cannot append replacement index map: {idxMapAppFail ?? $"unexpected slot {newIdxMapSlot}"}"), default, _pageCount);
            }
            rebuiltIdxLeafBytes = EmptyLeaf(table.FirstPage);
        }

        List<(uint Page, byte Slot, byte[] Body)> rowRewrites = [];
        if (table.RowCount > 0)
        {
            TableDefSegmentView? newStream = TableDefSegmentView.Open(table.FirstPage, pg => pg == table.FirstPage ? newTdefBytes : null, _d, 1, out string? newStreamFail);
            TableDefinition? newTable = newStream is null ? null : TableDefDecoder.Decode(newStream, table.FirstPage, _d, out newStreamFail);
            if (newTable is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"altered TableDef for '{entry.Name}' could not be decoded: {newStreamFail}"), default, _pageCount);
            }
            ColumnDescriptor newColDesc = newTable.Columns[colIdx];
            IndexColumn[]? rebuiltIdxSpecs = indexedPhysIdx >= 0 ? [new IndexColumn(newPhys, Ascending: true, AscendingColumnFlags)] : null;
            ColumnDescriptor[]? rebuiltIdxCols = indexedPhysIdx >= 0 ? [newColDesc] : null;
            HashSet<byte[]>? rebuiltSeenKeys = indexedPhysIdx >= 0 ? new HashSet<byte[]>(ByteArrayEqualityComparer.Instance) : null;
            IReadOnlyList<uint>? ownedPages = UsageMaps.Pages(Source, _d, table.OwnedMap, _pageCount, out TraversalFailure? ownedFail);
            if (ownedPages is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s OwnedMap could not be read: {ownedFail?.Predicate}"), default, _pageCount);
            }
            byte[] workBuffer = new byte[RowEncoder.MaxOrdinaryRowBytes];
            uint rewrittenCount = 0;
            foreach (uint pageNum in ownedPages)
            {
                byte[]? pageCopy = PinCopy(pageNum);
                if (pageCopy is null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} data page {pageNum} could not be pinned"), default, _pageCount);
                }
                if (_d.DataPage.Kind.Read(pageCopy) != 0x01 || DataPages.IsLvalPage(pageCopy, _d))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} owned page {pageNum} is not an ordinary data page"), default, _pageCount);
                }
                int slotCount = (int)_d.DataPage.RowCount.Read(pageCopy);
                for (int slot = 0; slot < slotCount; slot++)
                {
                    SlotView? sv = DataPages.CheckedSlot(pageCopy, slot, _d, out string? slotFail);
                    if (sv is not { } view)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} page {pageNum} slot {slot}: {slotFail}"), default, _pageCount);
                    }
                    if (view.Deleted)
                    {
                        continue;
                    }
                    if (view.Overflow)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN over overflow row ({pageNum}, {slot}) on '{entry.Name}' is not recorded"), default, _pageCount);
                    }
                    using RowView? resolved = RowResolver.Resolve(Source, _d, new RowId(pageNum, (byte)slot), out TraversalFailure? rowFail);
                    if (resolved is not { } rowView || rowView.Data != rowView.Root)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} row ({pageNum}, {slot}) could not be resolved as an in-page row: {rowFail?.Predicate}"), default, _pageCount);
                    }
                    NativeValue oldVal = FieldDecoder.Read(rowView, table, col, Source, _d);
                    if (oldVal.Kind == NativeKind.Failed)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} row ({pageNum}, {slot}) column '{col.Name}': {oldVal.Failure}"), default, _pageCount);
                    }
                    if (isAdoTextNarrowing3163Check
                        && oldVal.Kind == NativeKind.Text
                        && oldVal.Text is { Length: > 0 } adoTextVal
                        && adoTextVal.Length > request.TargetSize)
                    {
                        // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb (12d4695c51.a1 calls 120, 121, 336, 337 TTxt_Ado):
                        // ADO ALTER TABLE ALTER COLUMN narrowing TEXT below an existing row's length fails ACE 3163 with 0 bytes written.
                        return new SchemaOutcome(new SchemaRefusal(3163, null, "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data."), default, _pageCount, PublishedAny: false);
                    }
                    bool allowSetRequiredOverNullText = col.TypeCode == NativeTypes.Text && !col.IsFixed && targetType == NewFieldType.Text && !isExclusive;
                    if (request.SetRequired && oldVal.Kind == NativeKind.Null && !allowSetRequiredOverNullText)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' widening with NOT NULL over an existing Null value at row ({pageNum}, {slot}) is not recorded (evidence/r-q85-ready-gate/alter-column-chained-on-populated-table-accdb records non-Null rows on Code TEXT(30) NOT NULL)"), default, _pageCount);
                    }
                    if (!TryConvertAlteredColumnValue(oldVal, targetType, request.TargetSize, out EncodedField newEncoded, out bool isOverflow3464, out string? convFail))
                    {
                        // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 51, 52, 258, 259):
                        // narrowing numeric ALTER COLUMN overflowing target Short/Byte/Long range fails ACE 3464 with 0 bytes written.
                        if (isOverflow3464 && isSharedSqlNumericChain)
                        {
                            return new SchemaOutcome(new SchemaRefusal(3464, null), default, _pageCount, PublishedAny: false);
                        }
                        // evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb
                        // (d9d4fff664.a1 p0-base -> p1-after-3464) & evidence/r-def-expr-sql/ddl-alter-column-forms
                        // (35853bfb43.a1 call 150): shared ACCDB SQL ALTER COLUMN Text -> Long on unambiguous
                        // alphabetic non-boolean text ('abc', 'def') fails ACE 3464 with 0 bytes changed across all
                        // pages and RecordsAffected = 0 (keeping OLEAUT32-coercible/numeric/empty/whitespace strings refused).
                        if (col.TypeCode == NativeTypes.Text
                            && targetType == NewFieldType.Long
                            && !isJet4Mdb
                            && !isExclusive
                            && request.Route == SchemaRoute.Sql
                            && oldVal.Kind == NativeKind.Text
                            && oldVal.Text is { Length: > 0 } rawText
                            && rawText.All(char.IsLetter)
                            && !string.Equals(rawText, "True", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(rawText, "False", StringComparison.OrdinalIgnoreCase))
                        {
                            return new SchemaOutcome(new SchemaRefusal(3464, null), default, _pageCount, PublishedAny: false);
                        }
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' row ({pageNum}, {slot}): {convFail}"), default, _pageCount);
                    }
                    if (indexedPhysIdx >= 0)
                    {
                        NativeValue newKeyVal;
                        if (oldVal.Kind == NativeKind.Null)
                        {
                            newKeyVal = NativeValue.Null;
                        }
                        else if (targetType == NewFieldType.Double)
                        {
                            newKeyVal = new NativeValue(NativeKind.Double) { Bits = BitConverter.DoubleToUInt64Bits((double)oldVal.Integer) };
                        }
                        else
                        {
                            string rawKeyText = oldVal.Text ?? "";
                            newKeyVal = new NativeValue(NativeKind.Text) { Text = rawKeyText.Length > request.TargetSize ? rawKeyText[..request.TargetSize] : rawKeyText };
                        }
                        byte[]? encodedKey = IndexEntryInsert.EncodeKey(rebuiltIdxCols!, rebuiltIdxSpecs!, [newKeyVal], out string? keyFail);
                        if (encodedKey is null)
                        {
                            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' rebuilt index key: {keyFail}"), default, _pageCount);
                        }
                        rebuiltSeenKeys!.Add(encodedKey);
                        byte[] entryBytes = IndexEntryInsert.EncodeEntry(encodedKey, new RowId(pageNum, (byte)slot));
                        if (!IndexEntryInsert.TryApply(rebuiltIdxLeafBytes!, entryBytes, _d, out _, allowRecompress: false))
                        {
                            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' rebuilt index exceeds one leaf page (multi-leaf rebuild is not recorded)"), default, _pageCount);
                        }
                        rebuiltIdxEntryCount++;
                    }
                    if (!RowEncoder.TryRewriteAlteredColumn(rowView.Body, table, newTable, newColDesc, newEncoded, _d, workBuffer, out int writtenLen, out string? rewriteFail))
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' row ({pageNum}, {slot}): {rewriteFail}"), default, _pageCount);
                    }
                    byte[] newRowBytes = workBuffer.AsSpan(0, writtenLen).ToArray();
                    if (!DataPages.TryReplaceRow(pageCopy, slot, newRowBytes, _d, out string? repFail))
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' row ({pageNum}, {slot}) does not fit in page {pageNum} (overflow/page split on ALTER COLUMN is not recorded): {repFail}"), default, _pageCount);
                    }
                    rowRewrites.Add((pageNum, (byte)slot, newRowBytes));
                    rewrittenCount++;
                }
            }
            if (rewrittenCount != table.RowCount)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} scan rewrote {rewrittenCount} live rows, but TableDef.RowCount is {table.RowCount}"), default, _pageCount);
            }
            if (rebuiltSeenKeys is not null)
            {
                rebuiltIdxUniqueCount = (uint)rebuiltSeenKeys.Count;
            }
        }
        if (isAdoTextNarrowing3163Check)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ADO ALTER TABLE ALTER COLUMN '{col.Name}' narrowing TEXT({request.TargetSize}) without overflowing rows is not recorded (evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb records 3163 overflow only)"), default, _pageCount);
        }
        if (isSharedSqlNumericOverflowOnly)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ALTER COLUMN '{col.Name}' from Long to {targetType} without overflowing rows on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} is not recorded (evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb records 3464 overflow only)"), default, _pageCount);
        }

        if (TryFlushPendingQueryDef(workspace, out bool flushedQueryDef, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value;
        }
        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAlterModifyColumn(
                p,
                entry,
                table,
                newSpec,
                storedTdef,
                newTdefBytes,
                indexedPhysIdx,
                oldIdxMapLoc,
                oldIdxRootPage,
                newIdxMapSlot,
                newPhys,
                rebuiltIdxLeafBytes,
                rebuiltIdxEntryCount,
                rebuiltIdxUniqueCount,
                addLvalMaps,
                lvalOwnedSlot,
                lvalFreeSlot,
                lvalMapsToDelete,
                releasedLvalPages,
                rowRewrites,
                modNames,
                modMaps,
                modSetDateUpdateBeforeSpill,
                dateUpdateBits,
                sessionReserved,
                useSessionExtentReservation,
                out extent));
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted) || flushedQueryDef, RowsAffected: accepted.Accepted && request.Route == SchemaRoute.Sql ? rowRewrites.Count : 0);
    }

    private CompiledChange CompileReseedCounter(
        FileParticipant p,
        TableDefinition table,
        uint newAutoNumberLast,
        int newIncrement)
    {
        var work = new Work(p);
        byte[] lastBytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(lastBytes, newAutoNumberLast);
        if (!work.Apply(new PageEdit(table.FirstPage, new BytePatch(_d.TableDef.AutoNumber.Offset, lastBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (newIncrement != table.AutoNumberIncrement)
        {
            byte[] incBytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(incBytes, newIncrement);
            if (!work.Apply(new PageEdit(table.FirstPage, new BytePatch(_d.TableDef.AutoNumberIncrement.Offset, incBytes), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }
        return work.Change(_cache);
    }

    private CompiledChange CompileAlterColumnLvPropOnly(
        FileParticipant p,
        RowId objectRow,
        IReadOnlyList<string> explicitNames,
        PropertyMap[] propMaps,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            objectRow,
            propMaps,
            dateUpdateBits,
            releasedAtClose,
            explicitNames: explicitNames,
            useSessionExtentReservation: useSessionExtentReservation,
            reservedExtentPages: reservedExtentPages,
            allowSharedLvalPage: true))
        {
            return work.NotWritten();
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

    private CompiledChange CompileAlterModifyColumn(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        TableDefSpec newSpec,
        byte[] storedTdef,
        byte[] newTdefBytes,
        int indexedPhysIdx,
        RowLocator oldIdxMapLoc,
        uint oldIdxRootPage,
        byte newIdxMapSlot,
        ushort newColPhysNum,
        byte[]? rebuiltIdxLeafBytes,
        uint rebuiltIdxEntryCount,
        uint rebuiltIdxUniqueCount,
        bool addLvalMaps,
        byte lvalOwnedSlot,
        byte lvalFreeSlot,
        (uint MapPage, byte OwnedSlot, byte FreeSlot)? lvalMapsToDelete,
        IReadOnlyList<uint>? releasedLvalPages,
        IReadOnlyList<(uint Page, byte Slot, byte[] Body)> rowRewrites,
        IReadOnlyList<string>? explicitNames,
        PropertyMap[]? propMaps,
        bool setDateUpdateBeforeSpill,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (indexedPhysIdx >= 0)
        {
            if (!allocator.CanFree(p.Overlay, oldIdxRootPage, out string? idxFreeFail))
            {
                return NotWritten(idxFreeFail);
            }
            uint firstFreeBefore = 0;
            byte[] globalMapBefore = [];
            bool captureIdxExtent = useSessionExtentReservation && !allocator.HasSessionReservedPages;
            if (captureIdxExtent && !allocator.TryCaptureGlobalFreeMap(p.Overlay, out firstFreeBefore, out globalMapBefore, out string? capFail, allowFreeInsideExtent: true))
            {
                return NotWritten(capFail);
            }
            if (work.Allocate(allocator) is not { } newIdxLeafPage)
            {
                return work.NotWritten();
            }
            if (newIdxLeafPage >= MapDeclaration.DefaultInlineBitmapBytes * 8)
            {
                work.Fail($"ALTER TABLE ALTER COLUMN rebuilt index leaf page {newIdxLeafPage} exceeds inline map capacity ({MapDeclaration.DefaultInlineBitmapBytes * 8}): rebased index map is not recorded");
                return work.NotWritten();
            }
            if (!ApplyMapBit(work, p.Overlay, oldIdxMapLoc, oldIdxRootPage, member: false, out _)
                || !work.Apply(new PageEdit(oldIdxMapLoc.Page, new DataPageDeleteDelta(oldIdxMapLoc.Row, _d), PageRole.Map))
                || !work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(MapDeclaration.EncodeInline(0, [newIdxLeafPage], _d), newIdxMapSlot, _d), PageRole.Map))
                || !work.Apply(new PageEdit(newIdxLeafPage, new WholePage(rebuiltIdxLeafBytes!), PageRole.Index)))
            {
                return work.NotWritten();
            }
            releasedAtClose.Add(oldIdxRootPage);
            List<PhysicalIndexSpec> updatedPhysicals = [.. newSpec.PhysicalIndexes];
            PhysicalIndexSpec oldPi = updatedPhysicals[indexedPhysIdx];
            updatedPhysicals[indexedPhysIdx] = oldPi with
            {
                Columns = [new IndexColumn(newColPhysNum, Ascending: true, AscendingColumnFlags)],
                OwnedMap = new RowLocator(table.OwnedMap.Page, newIdxMapSlot),
                RootPage = newIdxLeafPage,
                EntryCount = rebuiltIdxEntryCount,
                UniqueEntryCount = rebuiltIdxUniqueCount,
            };
            newTdefBytes = EncodeTableDefPreservingTail(newSpec with { PhysicalIndexes = updatedPhysicals }, storedTdef);
            if (captureIdxExtent && CanReserveWithinBlock(allocator, firstFreeBefore, globalMapBefore))
            {
                List<PageEdit> reserveEdits = [];
                List<uint> reserved = [];
                if (!allocator.TryReserveExtent(firstFreeBefore, globalMapBefore, reserveEdits, reserved, out string? reserveFail, allowCrossByteWithinBlock: true))
                {
                    work.Fail(reserveFail!);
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
        if (lvalMapsToDelete is { } delMaps)
        {
            if (!work.Apply(new PageEdit(delMaps.MapPage, new DataPageDeleteDelta(delMaps.OwnedSlot, _d), PageRole.Map))
                || !work.Apply(new PageEdit(delMaps.MapPage, new DataPageDeleteDelta(delMaps.FreeSlot, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
            if (releasedLvalPages is { Count: > 0 })
            {
                foreach (uint lvPg in releasedLvalPages)
                {
                    if (!releasedAtClose.Contains(lvPg))
                    {
                        releasedAtClose.Add(lvPg);
                    }
                }
            }
        }
        if (addLvalMaps)
        {
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            if (!work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalOwnedSlot, _d), PageRole.Map))
                || !work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalFreeSlot, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
        }
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        foreach ((uint pageNum, byte slot, byte[] body) in rowRewrites)
        {
            if (!work.Apply(new PageEdit(pageNum, new DataPageReplaceRowDelta(slot, body, _d), PageRole.Data)))
            {
                return work.NotWritten();
            }
        }
        if (propMaps is not null)
        {
            if (setDateUpdateBeforeSpill && !work.SetDateUpdate(this, entry, dateUpdateBits))
            {
                return work.NotWritten();
            }
            if (!ApplyObjectProperties(
                work,
                p.Overlay,
                allocator,
                entry.Root,
                propMaps,
                dateUpdateBits,
                releasedAtClose,
                explicitNames: explicitNames,
                useSessionExtentReservation: useSessionExtentReservation,
                reservedExtentPages: reservedExtentPages,
                allowSharedLvalPage: true))
            {
                return work.NotWritten();
            }
        }
        else if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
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
    /// SQL/ADO <c>ALTER TABLE ... DROP COLUMN ...</c> (W-07 / R-CAT-1; <c>evidence/r-q44-ddl-alter-types/dropcol-*</c>):
    /// refuses any indexed/PK/FK column with ACE 3280 (0 bytes written); for an unindexed column, removes its column
    /// descriptor from the TableDef without changing <c>MaxColumns</c>, <c>VariableColumns</c>, or any surviving
    /// column's numbering/offset (re-encoding via <see cref="EncodeTableDefPreservingTail"/>), deletes an empty Memo
    /// column's two map slots from the table's map page, leaves existing data pages untouched, and updates
    /// <c>MSysObjects.DateUpdate</c>.
    /// </summary>
    public SchemaOutcome AlterDropColumn(TransactionCoordinator workspace, AlterDropColumnRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        bool isDaoDepth1Drop = workspace.Depth == 1
            && request.Route == SchemaRoute.Dao
            && !isJet4Mdb
            && !workspace.IsExclusiveSession(_cache)
            && (request.AdditionalColumnNames is null || request.AdditionalColumnNames.Count == 0);
        if (workspace.Depth > 0 && !isDaoDepth1Drop)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "ALTER TABLE DROP COLUMN inside BeginTrans is recorded only for shared ACCDB DAO TableDef.Fields.Delete at depth 1 (evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb)"), default, _pageCount);
        }
        if (request.Route is not (SchemaRoute.Sql or SchemaRoute.Ado or SchemaRoute.Dao))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AlterDropColumn on {request.Route} route is not recorded"), default, _pageCount);
        }
        bool isDao = request.Route == SchemaRoute.Dao;
        if (isDao && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDef.Fields.Delete in an exclusive session is not recorded (evidence/r-q57-ready-gate/dao-fields-delete-unindexed-accdb)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AlterDropColumn while deferred RenameIndex/SetTableAttributes Close edits are pending is not recorded"), _pageCount);
        }
        bool flushedPriorDeferred = false;
        if (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? pendingDeferred)
            && (isDao || pendingDeferred!.Kind == DeferredCatalogCommitKind.QueryDef || IsPendingDaoDropColumnCommit(pendingDeferred)))
        {
            // r-q57-ready-gate/dao-fields-delete-unindexed-accdb: a queued DAO Fields.Delete flushes (+1 on 0xE02)
            // at the start of the next Fields.Delete (even before a failing 3280 lookup on an indexed column).
            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
            if (flushOpen != MutationOpen.None)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
            }
            flushedPriorDeferred = true;
        }
        CatalogSnapshot activeCatalog = flushedPriorDeferred
            ? (CatalogBootstrap.Open(_cache, _d, Math.Max(_pageCount, _cache.KnownExtentPages), out _, readProperties: false) ?? _catalog)
            : _catalog;
        CatalogEntry? foundEntry = null;
        if (activeCatalog.TablesContainer is { } containerId)
        {
            foreach (CatalogEntry candidate in activeCatalog.Entries)
            {
                if (candidate.Type == TableObjectType
                    && candidate.ParentId == containerId
                    && TablesContainerNamesEqual(candidate.Name, request.Table))
                {
                    foundEntry = candidate;
                    break;
                }
            }
        }
        if (foundEntry is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN on '{request.Table}', which the catalog does not list"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (request.AdditionalColumnNames is { Count: > 0 } extraDropNames)
        {
            return AlterDropMultipleLongColumnsCore(workspace, entry, table, request, extraDropNames, dateUpdateBits, isJet4Mdb, flushedPriorDeferred);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(request.ColumnName, colNames, out int colIdx, out string? colUndecided))
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(isDao ? 3265 : 3381, null), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        ColumnDescriptor col = table.Columns[colIdx];
        if (col.TypeCode == NativeTypes.Complex)
        {
            // evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb (a2871bf4f5.a1 p0..p4-compact),
            // evidence/r-cplx-rebuild/desc-rename-drop (3644cd1ae0.a1 calls 99, 111), and
            // evidence/r-fix-cat-txn/cx-drop-complex-column-refreshed (fbd01cceae.a1): check Complex (0x12) BEFORE
            // ColumnIsIndexed so its internal complex index never triggers a false ACE 3280 (BUG-CRB-061).
            return AlterDropComplexColumn(
                workspace,
                activeCatalog,
                entry,
                table,
                colIdx,
                request,
                dateUpdateBits,
                isJet4Mdb,
                flushedPriorDeferred);
        }
        if (ColumnIsIndexed(table, col))
        {
            // evidence/r-q44-ddl-alter-types/dropcol-indexed-err-accdb-dao, r-q57-ready-gate/dao-fields-delete-unindexed-accdb:
            // ACE 3280, 0 extra bytes written after any prior deferred delete flush.
            return new SchemaOutcome(new SchemaRefusal(3280, null), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (col.IsAutoNumber)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN on AutoNumber/COUNTER column '{col.Name}' is not recorded (evidence/r-q44-ddl-alter-types/dropcol-* records non-AutoNumber columns only)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (table.Columns.Count <= 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN of the last remaining column '{col.Name}' on '{entry.Name}' is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (!TryReadTableLvProp(entry, out LongValuePlan? oldPlan, out List<string> lvNames, out List<PropertyMap> baseMaps, out SchemaRefusal? lvRefusal))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        bool hasColumnValuesForDropped = oldPlan is not null
            && baseMaps.Any(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase));
        bool hasOnlyAllowedObjectValues = oldPlan is null || baseMaps
            .Where(m => m.Kind != PropertySectionKind.ColumnValues)
            .All(m => m.Kind == PropertySectionKind.ObjectValues
                && m.MapName.Length == 0
                && m.Properties.All(p => FeatureMinVersionNames.Contains(p.Name, StringComparer.Ordinal)));
        bool tableHasCalculated = table.Columns.Any(c => ScalarCodecs.IsCalculated(c, _d.Payload));
        // evidence/r-q67-ready-gate/calc-recompute-and-text-date-accdb (69ae3fe147.a1 call 430): ALTER TABLE CD2 DROP COLUMN C drops calculated C when remaining SingleRow LvProp stays > InlinePayloadMax.
        bool allowSqlCalculatedLvPropUpdate = !isDao && hasColumnValuesForDropped && hasOnlyAllowedObjectValues && tableHasCalculated;
        bool requiredOnlyColumnValues = oldPlan is not null
            && baseMaps.All(m => m.Kind == PropertySectionKind.ColumnValues
                && m.Properties.All(p => string.Equals(p.Name, "Required", StringComparison.Ordinal)));
        // evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb (d9d4fff664.a1 p1-after-3464 -> p2-after-drop-notnull)
        // & evidence/r-def-expr-sql/ddl-alter-column-forms (35853bfb43.a1 call 231):
        // shared ACCDB SQL ALTER TABLE DROP COLUMN on a Required-only ColumnValues LvProp removes ONLY the dropped column's
        // ColumnValues chunk while retaining the MR2 Names dictionary when the remaining blob fits inline (<= 64 B:
        // 28-byte inline Names-only blob in p1 -> p2, or SingleRow -> Inline shrink per evidence/r-q37-valrule-put/remove-rule-shrink-inline-accdb).
        if (isDaoDepth1Drop && col.TypeCode != NativeTypes.Long)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"DAO TableDef.Fields.Delete of non-Long column '{col.Name}' inside BeginTrans is not recorded (evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        bool allowSqlRequiredOnlyLvPropUpdate = (!isDao || isDaoDepth1Drop)
            && !isJet4Mdb
            && !workspace.IsExclusiveSession(_cache)
            && (request.Route == SchemaRoute.Sql || isDaoDepth1Drop)
            && hasColumnValuesForDropped
            && !tableHasCalculated
            && requiredOnlyColumnValues
            && oldPlan is { Form: LongValueForm.Inline or LongValueForm.SingleRow };
        if (oldPlan is not null
            && (!hasOnlyAllowedObjectValues
                || (!isDao && hasColumnValuesForDropped && !allowSqlCalculatedLvPropUpdate && !allowSqlRequiredOnlyLvPropUpdate)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN '{col.Name}' on '{entry.Name}' when MSysObjects.LvProp holds non-ColumnValues sections or a ColumnValues section for '{col.Name}' is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }

        List<LvalColumnMapSpec> newLvalMaps = [.. spec.LvalColumnMaps];
        (uint MapPage, byte OwnedSlot, byte FreeSlot)? lvalMapsToDelete = null;
        bool colHasLvalMap = newLvalMaps.Any(m => m.PhysicalNumber == col.PhysicalNumber);
        if (col.UsesLongValueStorage || colHasLvalMap)
        {
            if (ScalarCodecs.IsCalculated(col, _d.Payload) && (col.CalculatedResultType == NativeTypes.Memo || col.TypeCode == NativeTypes.Memo || colHasLvalMap))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.DropCalculatedMemoColumn: ALTER TABLE DROP COLUMN / Fields.Delete of Calculated Memo column '{col.Name}' on '{entry.Name}' is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (col.TypeCode == NativeTypes.Memo && (isJet4Mdb || isDao || table.RowCount > 0))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN MEMO '{col.Name}' on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} with {table.RowCount} rows is not recorded (evidence/r-q44-ddl-alter-types/dropcol-memo-empty-accdb-dao records empty ACCDB SQL)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (col.TypeCode == NativeTypes.Ole && (isJet4Mdb || !isDao))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN OLE '{col.Name}' on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} is not recorded (evidence/r-q57-ready-gate/dao-fields-delete-unindexed-accdb records ACCDB DAO)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            int lvIdx = newLvalMaps.FindIndex(m => m.PhysicalNumber == col.PhysicalNumber);
            if (lvIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"LVAL column '{col.Name}' has no LVAL map entry in '{entry.Name}' TableDef"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            LvalColumnMapSpec lvMap = newLvalMaps[lvIdx];
            if (lvMap.OwnedMap.Page != table.OwnedMap.Page || lvMap.FreeMap.Page != table.OwnedMap.Page)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"LVAL column '{col.Name}' maps are not on table map page {table.OwnedMap.Page}"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            IReadOnlyList<uint>? lvOwned = UsageMaps.Pages(Source, _d, lvMap.OwnedMap, _pageCount, out TraversalFailure? lvOwnedFail);
            IReadOnlyList<uint>? lvFree = UsageMaps.Pages(Source, _d, lvMap.FreeMap, _pageCount, out TraversalFailure? lvFreeFail);
            if (lvOwned is null || lvFree is null || lvOwned.Count > 0 || lvFree.Count > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN '{col.Name}' with non-empty LVAL maps is not recorded ({lvOwnedFail?.Predicate ?? lvFreeFail?.Predicate ?? $"{lvOwned?.Count} owned"})"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            newLvalMaps.RemoveAt(lvIdx);
            lvalMapsToDelete = (table.OwnedMap.Page, lvMap.OwnedMap.Row, lvMap.FreeMap.Row);
        }

        List<ColumnSpec> remainingCols = [.. spec.Columns];
        remainingCols.RemoveAt(colIdx);
        TableDefSpec newSpec = spec with
        {
            Columns = remainingCols,
            LvalColumnMaps = newLvalMaps,
        };
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        if (isDao && !isDaoDepth1Drop)
        {
            if (TryBuildDeferredDaoDropColumn(
                entry,
                table,
                col,
                newTdefBytes,
                lvalMapsToDelete,
                hasColumnValuesForDropped ? (oldPlan!, lvNames, baseMaps) : null,
                dateUpdateBits,
                out DeferredCatalogCommit? deferredDrop,
                out string? dropFail) is not true)
            {
                return new SchemaOutcome(new SchemaRefusal(null, dropFail), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            workspace.SetDeferredCatalogCommit(_cache, deferredDrop!);
            return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: flushedPriorDeferred);
        }

        (uint OldPage, byte OldSlot, byte NewSlot, byte[] FilteredBlob, byte[] NewLvPropField)? sqlLvPropUpdate = null;
        if (allowSqlCalculatedLvPropUpdate)
        {
            PropertyMap[] filteredMaps = [.. baseMaps.Where(m => !(m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase)))];
            if (filteredMaps.Length == 0 || oldPlan!.Form != LongValueForm.SingleRow)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN '{col.Name}' whose MSysObjects.LvProp leaves {filteredMaps.Length} section(s) from {oldPlan?.Form} is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            byte[] filteredBlob = PropertyBlob.Encode(lvNames, filteredMaps);
            if (filteredBlob.Length <= LongValuePlan.InlinePayloadMax || filteredBlob.Length > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN '{col.Name}' whose MSysObjects.LvProp blob becomes {filteredBlob.Length} bytes is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            uint oldPage = oldPlan.First.Page;
            byte oldSlot = oldPlan.First.Row;
            byte[]? oldLvalPage = PinCopy(oldPage);
            if (oldLvalPage is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} could not be pinned"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            int freeBytes = (int)_d.DataPage.FreeCount.Read(oldLvalPage);
            int rowCount = (int)_d.DataPage.RowCount.Read(oldLvalPage);
            int needed = filteredBlob.Length + _d.DataPage.SlotEntryBytes;
            if (freeBytes < needed || rowCount >= _d.DataPage.WriterSlotLimit)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects.LvProp LVAL page {oldPage} lacks room ({freeBytes} B free, {needed} B needed) for ALTER TABLE DROP COLUMN"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            byte newSlot = (byte)rowCount;
            byte[] newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)filteredBlob.Length, new RowLocator(oldPage, newSlot), 0);
            sqlLvPropUpdate = (oldPage, oldSlot, newSlot, filteredBlob, newLvPropField);
        }

        (IReadOnlyList<string> Names, PropertyMap[] FilteredMaps)? sqlRequiredLvPropUpdate = null;
        if (allowSqlRequiredOnlyLvPropUpdate)
        {
            PropertyMap[] filteredMaps = [.. baseMaps.Where(m => !(m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase)))];
            int filteredLen = PropertyBlob.Encode(lvNames, filteredMaps).Length;
            if (filteredLen > LongValuePlan.InlinePayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE DROP COLUMN '{col.Name}' whose MSysObjects.LvProp blob becomes {filteredLen} bytes (> inline {LongValuePlan.InlinePayloadMax} B) is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            sqlRequiredLvPropUpdate = (lvNames, filteredMaps);
        }

        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAlterDropColumn(p, entry, table, newTdefBytes, lvalMapsToDelete, dateUpdateBits, sqlLvPropUpdate, sqlRequiredLvPropUpdate));
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: Published(accepted) || flushedPriorDeferred);
    }

    private bool TryBuildDeferredDaoDropColumn(
        CatalogEntry entry,
        TableDefinition table,
        ColumnDescriptor col,
        byte[] newTdefBytes,
        (uint MapPage, byte OwnedSlot, byte FreeSlot)? lvalMapsToDelete,
        (LongValuePlan OldPlan, List<string> Names, List<PropertyMap> BaseMaps)? lvPropUpdate,
        ulong dateUpdateBits,
        out DeferredCatalogCommit? deferredCommit,
        out string? failure)
    {
        deferredCommit = null;
        failure = null;
        List<PageEdit> edits = [];
        List<LockResource> footprint = [];
        static void AddLock(List<LockResource> list, LockResource r)
        {
            if (!list.Contains(r))
            {
                list.Add(r);
            }
        }

        if (lvalMapsToDelete is { } mm)
        {
            edits.Add(new PageEdit(mm.MapPage, new DataPageDeleteDelta(mm.OwnedSlot, _d), PageRole.Map));
            edits.Add(new PageEdit(mm.MapPage, new DataPageDeleteDelta(mm.FreeSlot, _d), PageRole.Map));
            AddLock(footprint, new LockResource(mm.MapPage, LockPurpose.Map));
        }
        edits.Add(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog));
        AddLock(footprint, new LockResource(table.FirstPage, LockPurpose.TableDef));

        byte[]? newLvPropField = null;
        if (lvPropUpdate is { } lv)
        {
            PropertyMap[] filteredMaps = [.. lv.BaseMaps.Where(m => !(m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, col.Name, StringComparison.OrdinalIgnoreCase)))];
            if (filteredMaps.Length == 0 || lv.OldPlan.Form != LongValueForm.SingleRow)
            {
                failure = $"DAO TableDef.Fields.Delete '{col.Name}' whose MSysObjects.LvProp leaves {filteredMaps.Length} section(s) from {lv.OldPlan.Form} is not recorded";
                return false;
            }
            byte[] filteredBlob = PropertyBlob.Encode(lv.Names, filteredMaps);
            if (filteredBlob.Length <= LongValuePlan.InlinePayloadMax || filteredBlob.Length > LongValuePlan.SingleRowPayloadMax)
            {
                failure = $"DAO TableDef.Fields.Delete '{col.Name}' whose MSysObjects.LvProp blob becomes {filteredBlob.Length} bytes (outside SingleRow LVAL) is not recorded";
                return false;
            }
            uint oldPage = lv.OldPlan.First.Page;
            byte oldSlot = lv.OldPlan.First.Row;
            byte[]? oldLvalPage = PinCopy(oldPage);
            if (oldLvalPage is null)
            {
                failure = $"MSysObjects.LvProp LVAL page {oldPage} could not be pinned";
                return false;
            }
            int freeBytes = (int)_d.DataPage.FreeCount.Read(oldLvalPage);
            int rowCount = (int)_d.DataPage.RowCount.Read(oldLvalPage);
            int needed = filteredBlob.Length + _d.DataPage.SlotEntryBytes;
            if (freeBytes < needed || rowCount >= _d.DataPage.WriterSlotLimit)
            {
                failure = $"MSysObjects.LvProp LVAL page {oldPage} lacks room ({freeBytes} B free, {needed} B needed) for DAO TableDef.Fields.Delete";
                return false;
            }
            byte newSlot = (byte)rowCount;
            edits.Add(new PageEdit(oldPage, new LvalAppendDelta(filteredBlob, newSlot, _d), PageRole.Data));
            edits.Add(new PageEdit(oldPage, new LvalDeleteDelta(oldSlot, _d), PageRole.Data));
            AddLock(footprint, new LockResource(oldPage, LockPurpose.DataPage));
            newLvPropField = LongValuePlan.EncodeReference(LongValueForm.SingleRow, (uint)filteredBlob.Length, new RowLocator(oldPage, newSlot), 0);
        }

        if (!TryBuildObjectRowUpdateEdit(entry, newLvPropField, newFlags: null, dateUpdateBits, pageBytesOverride: default, out PageEdit objEdit, out failure))
        {
            return false;
        }
        edits.Add(objEdit);
        AddLock(footprint, new LockResource(entry.Root.Page, LockPurpose.DataPage));

        deferredCommit = new DeferredCatalogCommit(edits, footprint, Kind: DeferredCatalogCommitKind.TableDefAppend);
        return true;
    }

    private CompiledChange CompileAlterDropColumn(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        (uint MapPage, byte OwnedSlot, byte FreeSlot)? memoMapsToDelete,
        ulong dateUpdateBits,
        (uint OldPage, byte OldSlot, byte NewSlot, byte[] FilteredBlob, byte[] NewLvPropField)? lvPropUpdate = null,
        (IReadOnlyList<string> Names, PropertyMap[] FilteredMaps)? requiredLvPropUpdate = null)
    {
        var work = new Work(p);
        if (memoMapsToDelete is { } mm)
        {
            if (!work.Apply(new PageEdit(mm.MapPage, new DataPageDeleteDelta(mm.OwnedSlot, _d), PageRole.Map))
                || !work.Apply(new PageEdit(mm.MapPage, new DataPageDeleteDelta(mm.FreeSlot, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
        }
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (requiredLvPropUpdate is { } reqLv)
        {
            var allocator = new PageAllocator(_cache, _d, _pageCount);
            List<uint> releasedAtClose = [];
            if (!ApplyObjectProperties(
                work,
                p.Overlay,
                allocator,
                entry.Root,
                reqLv.FilteredMaps,
                dateUpdateBits,
                releasedAtClose,
                explicitNames: reqLv.Names,
                allowShrinkToInline: true,
                allowSharedLvalPage: false))
            {
                return work.NotWritten();
            }
            return work.Change(_cache, releasedAtClose);
        }
        if (lvPropUpdate is { } lv)
        {
            if (!work.Apply(new PageEdit(lv.OldPage, new LvalAppendDelta(lv.FilteredBlob, lv.NewSlot, _d), PageRole.Data))
                || !work.Apply(new PageEdit(lv.OldPage, new LvalDeleteDelta(lv.OldSlot, _d), PageRole.Data)))
            {
                return work.NotWritten();
            }
            if (!TryBuildObjectRowUpdateEdit(entry, lv.NewLvPropField, newFlags: null, dateUpdateBits, pageBytesOverride: default, out PageEdit objEdit, out string? objFailure))
            {
                work.Fail(objFailure!);
                return work.NotWritten();
            }
            if (!work.Apply(objEdit))
            {
                return work.NotWritten();
            }
            return work.Change(_cache);
        }
        if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    /// <summary>
    /// DAO <c>TableDef.Fields(col).Name = newName</c> (W-07 / R-CAT-1, R-PRESERVE-1;
    /// <c>evidence/r-q55-cat-pct/rename-col-idx-rel-bytes</c>, <c>rename-col-val-bytes</c>,
    /// <c>r-cat-1/rename-column</c>, <c>r-cat-1b/rename-field-in-*</c>):
    /// rewrites the TableDef column name (indexes reference columns by <c>PhysicalNumber</c>, so index keys and blocks stay
    /// untouched), updates any matching <c>ColumnValues</c> map key in <c>MSysObjects.LvProp</c> without rewriting
    /// <c>TableDef.ValidationRule</c> or saved <c>QueryDef</c> SQL, updates <c>MSysObjects.DateUpdate</c>, and propagates
    /// the column name into matching <c>MSysRelationships</c> rows (<c>szColumn</c> / <c>szReferencedColumn</c>).
    /// </summary>
    public SchemaOutcome RenameColumn(TransactionCoordinator workspace, RenameColumnRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameColumn inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (isJet4Mdb && !workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameColumn on a shared Jet 4 MDB is not recorded (evidence/r-fmt-1/create-mdb-renamed-dropped records exclusive Jet 4 MDB DAO Field.Name put only)"), default, _pageCount);
        }
        // Exclusive-session RenameColumn is recorded by evidence/r-q2-fmt-sort/calc-recompute-accdb call 207 (CD2.Fields("A").Name = "A2")
        // and evidence/r-fmt-1/create-mdb-renamed-dropped call 12 (T.Fields("A").Name = "A_renamed").
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on {request.Route} route is not recorded (only DAO Field.Name put is recorded)"), default, _pageCount);
        }
        if (FlushPendingDaoDropColumn(workspace, out bool flushedDaoDrop, out CatalogSnapshot activeRenameCatalog) is { } renameFlushFail)
        {
            return renameFlushFail;
        }
        return WithFlushedDaoDrop(
            RenameColumnCore(workspace, request, dateUpdateBits, activeRenameCatalog, isJet4Mdb),
            flushedDaoDrop);
    }

    private SchemaOutcome RenameColumnCore(
        TransactionCoordinator workspace,
        RenameColumnRequest request,
        ulong dateUpdateBits,
        CatalogSnapshot activeRenameCatalog,
        bool isJet4Mdb)
    {
        DeferredCatalogCommit? priorDeferred = null;
        if (workspace.HasDeferredDeleteCounts(_cache)
            || (workspace.TryPeekDeferredCatalogCommit(_cache, out priorDeferred) && priorDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend)
            || HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RenameColumn while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        if (FindTableIn(activeRenameCatalog, request.Table) is not { } entry || entry.Type != TableObjectType || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on '{request.Table}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(request.ColumnName, colNames, out int colIdx, out string? colUndecided))
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided), default, _pageCount);
        }
        if (colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"column '{request.ColumnName}' was not found on table '{entry.Name}'"), default, _pageCount);
        }
        ColumnDescriptor col = table.Columns[colIdx];
        if (!IsValidName(request.NewName) || request.NewName.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn to invalid or >64-char name '{request.NewName}' is not recorded (error number not probed in r-q55)"), default, _pageCount);
        }
        for (int i = 0; i < colNames.Length; i++)
        {
            FieldNameClash clash = FieldNameLookupClashOf(colNames[i], request.NewName, _sortOrder, out string? clashUndecided);
            if (clash == FieldNameClash.Undecided)
            {
                return new SchemaOutcome(new SchemaRefusal(null, clashUndecided), default, _pageCount);
            }
            if (clash == FieldNameClash.Duplicate)
            {
                string why = i == colIdx
                    ? $"no-op or case-only RenameColumn '{col.Name}' -> '{request.NewName}' is not recorded"
                    : $"RenameColumn '{col.Name}' -> '{request.NewName}' duplicates existing column '{colNames[i]}' (error number not probed in r-q55)";
                return new SchemaOutcome(new SchemaRefusal(null, why), default, _pageCount);
            }
        }
        // r-q2-fmt-sort/calc-recompute-accdb call 207: renaming a base column on a table with calculated columns succeeds
        // while leaving dependent calculated expressions stale;
        // r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages (6ab1f9442f.a1 calls 59..66) & r-cplx-rebuild/desc-rename-drop:
        // renaming a complex column (0x12) updates TDEF column name, MSysObjects.DateUpdate, and MSysComplexColumns.ColumnName;
        // renaming a calculated column itself or a non-complex column on a table owning complex columns stays refused.
        bool isComplexColumn = col.TypeCode == 0x12;
        bool tableHasComplex = table.Columns.Any(c => c.TypeCode == 0x12);
        if (ScalarCodecs.IsCalculated(col, _d.Payload) || (tableHasComplex && !isComplexColumn))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on table '{entry.Name}' with complex or calculated column '{col.Name}' is not recorded"), default, _pageCount);
        }
        TableDefinition? complexColsTable = null;
        RowId? complexColRoot = null;
        if (isComplexColumn)
        {
            if (workspace.IsExclusiveSession(_cache) || priorDeferred is not null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on complex column '{entry.Name}.{col.Name}' in exclusive mode or with pending deferred catalog commit is not recorded (r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages)"), default, _pageCount);
            }
            if (SystemTable("MSysComplexColumns", out string? ccTableFail) is not { } ccTable)
            {
                return new SchemaOutcome(new SchemaRefusal(null, ccTableFail), default, _pageCount);
            }
            IReadOnlyList<SystemRow>? ccRows = SystemTables.Read(
                _cache,
                _d,
                _catalog,
                _pageCount,
                "MSysComplexColumns",
                [("ConceptualTableID", NativeTypes.Long), ("ColumnName", NativeTypes.Text)],
                out string? ccReadFail,
                _overlay);
            if (ccRows is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"MSysComplexColumns could not be read: {ccReadFail}"), default, _pageCount);
            }
            foreach (SystemRow ccRow in ccRows)
            {
                if ((int)ccRow[0].Integer != entry.Id)
                {
                    continue;
                }
                FieldNameClash ccClash = FieldNameLookupClashOf(ccRow[1].Text ?? "", col.Name, _sortOrder, out string? ccUndecided);
                if (ccClash == FieldNameClash.Undecided)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, ccUndecided), default, _pageCount);
                }
                if (ccClash == FieldNameClash.Duplicate)
                {
                    if (complexColRoot is not null)
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"multiple MSysComplexColumns rows match '{entry.Name}.{col.Name}'"), default, _pageCount);
                    }
                    complexColRoot = ccRow.Root;
                }
            }
            if (complexColRoot is null)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"no MSysComplexColumns row matches complex column '{entry.Name}.{col.Name}'"), default, _pageCount);
            }
            complexColsTable = ccTable;
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }
        if (!TryReadTableLvProp(entry, out _, out List<string> lvNames, out List<PropertyMap> lvMaps, out SchemaRefusal? lvRefusal))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        if (lvMaps.Any(m => m.Kind == PropertySectionKind.ObjectValues && m.Properties.Any(p => string.Equals(p.Name, "CheckConstraints", StringComparison.Ordinal))))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on '{entry.Name}' with CheckConstraints is not recorded"), default, _pageCount);
        }
        PropertyMap[]? updatedLvMaps = null;
        for (int i = 0; i < lvMaps.Count; i++)
        {
            PropertyMap map = lvMaps[i];
            if (map.Kind != PropertySectionKind.ColumnValues || map.MapName is null)
            {
                continue;
            }
            FieldNameClash mapClash = FieldNameLookupClashOf(map.MapName, col.Name, _sortOrder, out string? mapUndecided);
            if (mapClash == FieldNameClash.Undecided)
            {
                return new SchemaOutcome(new SchemaRefusal(null, mapUndecided), default, _pageCount);
            }
            if (mapClash == FieldNameClash.Duplicate)
            {
                updatedLvMaps ??= [.. lvMaps];
                updatedLvMaps[i] = new PropertyMap(map.Kind, request.NewName, map.Properties);
            }
        }
        if (SystemTable(_d.Catalog.RelationshipTableName, out string? relTableFail) is not { } relTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, relTableFail), default, _pageCount);
        }
        IReadOnlyList<SystemRow>? relRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, _d.Catalog.RelationshipTableName, _d.Catalog.RelationshipFields, out string? relReadFail, _overlay);
        if (relRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysRelationships could not be read: {relReadFail}"), default, _pageCount);
        }
        List<(RowId Root, bool RenameFkCol, bool RenamePkCol)> relUpdates = [];
        foreach (SystemRow r in relRows)
        {
            string obj = r[1].Text ?? "";
            string fkCol = r[2].Text ?? "";
            string refObj = r[3].Text ?? "";
            string pkCol = r[4].Text ?? "";
            bool renameFk = false;
            if (TablesContainerNamesEqual(obj, entry.Name))
            {
                FieldNameClash c = FieldNameLookupClashOf(fkCol, col.Name, _sortOrder, out string? cu);
                if (c == FieldNameClash.Undecided)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, cu), default, _pageCount);
                }
                renameFk = c == FieldNameClash.Duplicate;
            }
            bool renamePk = false;
            if (TablesContainerNamesEqual(refObj, entry.Name))
            {
                FieldNameClash c = FieldNameLookupClashOf(pkCol, col.Name, _sortOrder, out string? cu);
                if (c == FieldNameClash.Undecided)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, cu), default, _pageCount);
                }
                renamePk = c == FieldNameClash.Duplicate;
            }
            if (renameFk || renamePk)
            {
                relUpdates.Add((r.Root, renameFk, renamePk));
            }
        }
        if (isJet4Mdb && (updatedLvMaps is not null || relUpdates.Count > 0 || isComplexColumn))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on Jet 4 MDB '{entry.Name}.{col.Name}' with LvProp ColumnValues, MSysRelationships, or complex-column updates is not recorded (evidence/r-fmt-1/create-mdb-renamed-dropped)"), default, _pageCount);
        }
        if (isComplexColumn && (updatedLvMaps is not null || relUpdates.Count > 0))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameColumn on complex column '{entry.Name}.{col.Name}' with LvProp ColumnValues or MSysRelationships updates is not recorded (r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages)"), default, _pageCount);
        }

        List<ColumnSpec> newCols = [.. spec.Columns];
        newCols[colIdx] = newCols[colIdx] with { Name = request.NewName };
        TableDefSpec newSpec = spec with { Columns = newCols };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s altered TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)"), default, _pageCount);
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRenameColumn(
                p,
                entry,
                table,
                newTdefBytes,
                updatedLvMaps is null ? null : lvNames,
                updatedLvMaps,
                relTable,
                relUpdates,
                complexColsTable,
                complexColRoot,
                request.NewName,
                dateUpdateBits,
                sessionReserved,
                useSessionExtentReservation,
                priorDeferred,
                out extent),
            allowPendingDeferredKind: priorDeferred?.Kind);
        if (priorDeferred is not null && Published(accepted))
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }
        if (complexColRoot is not null && Published(accepted))
        {
            // r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages (6ab1f9442f.a1 before-rename-close -> after-field-rename-close):
            // complex column rename advances page 0 offset 3586 by +2 (TDEF/MSysObjects commit + MSysComplexColumns commit).
            (MutationOpen counterOpen, string? counterDetail) = workspace.PublishCounterCommit(_cache);
            if (counterOpen != MutationOpen.None)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, counterOpen, counterDetail), extent, PublishedAny: true);
            }
        }
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    private CompiledChange CompileRenameColumn(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        IReadOnlyList<string>? lvNames,
        PropertyMap[]? updatedLvMaps,
        TableDefinition relTable,
        IReadOnlyList<(RowId Root, bool RenameFkCol, bool RenamePkCol)> relUpdates,
        TableDefinition? complexColsTable,
        RowId? complexColRoot,
        string newColName,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        DeferredCatalogCommit? absorbedDeferred,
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
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (updatedLvMaps is not null)
        {
            if (!ApplyObjectProperties(
                work,
                p.Overlay,
                allocator,
                entry.Root,
                updatedLvMaps,
                dateUpdateBits,
                releasedAtClose,
                explicitNames: lvNames,
                useSessionExtentReservation: useSessionExtentReservation,
                allowShrinkToInline: true,
                allowTwoPageChain: true,
                refuse65ByteBlob: false,
                reservedExtentPages: reservedExtentPages,
                allowSharedLvalPage: true))
            {
                return work.NotWritten();
            }
        }
        else if (!work.SetDateUpdate(this, entry, dateUpdateBits))
        {
            return work.NotWritten();
        }
        if (relUpdates.Count > 0)
        {
            int szColOrd = Ordinal(relTable, "szColumn");
            int szRefColOrd = Ordinal(relTable, "szReferencedColumn");
            foreach ((RowId relRoot, bool renameFk, bool renamePk) in relUpdates)
            {
                if (!work.UpdateRow(this, relTable, _d.Catalog.RelationshipTableName, relRoot, values =>
                {
                    if (renameFk)
                    {
                        values[szColOrd] = new NativeValue(NativeKind.Text) { Text = newColName };
                    }
                    if (renamePk)
                    {
                        values[szRefColOrd] = new NativeValue(NativeKind.Text) { Text = newColName };
                    }
                }))
                {
                    return work.NotWritten();
                }
            }
        }
        if (complexColsTable is not null && complexColRoot is { } ccRoot)
        {
            int colNameOrd = Ordinal(complexColsTable, "ColumnName");
            if (!work.UpdateRow(this, complexColsTable, "MSysComplexColumns", ccRoot, values =>
            {
                values[colNameOrd] = new NativeValue(NativeKind.Text) { Text = newColName };
            }))
            {
                return work.NotWritten();
            }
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
    /// DAO <c>TableDefs(table).Name = newName</c> (W-07 / R-CAT-1, R-PRESERVE-1;
    /// <c>evidence/r-q55-cat-pct/rename-table-qd-rel-bytes</c>, <c>r-q-fmt-sort/rename-variants-accdb</c>,
    /// <c>r-cat-1b/rename-table-in-relation</c>, <c>r-cat-1b/rename-table-dependent-query</c>,
    /// <c>r-q49/held-tabledefs-dao-mutations-*</c>):
    /// updates the table's <c>MSysObjects.Name</c> (updating the <c>ParentIdName</c> index and leaving the <c>Id</c>
    /// index and TDEF page untouched) and <c>MSysObjects.DateUpdate</c>, propagates the new table name into matching
    /// <c>MSysRelationships</c> rows (<c>szObject</c> / <c>szReferencedObject</c> and their indexes), and leaves saved
    /// <c>QueryDef</c> SQL untouched.
    /// </summary>
    public SchemaOutcome RenameTable(TransactionCoordinator workspace, RenameTableRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameTable inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (isJet4Mdb && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RenameTable in an exclusive Jet 4 MDB session is not recorded (evidence/r-q76-lab-ready-gate/jet4-mdb-ddl-fields-delete-rename-relations-and-union records shared MDB)"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on {request.Route} route is not recorded (only DAO TableDef.Name put is recorded)"), default, _pageCount);
        }
        DeferredCatalogCommit? priorDeferred = null;
        bool exclusiveAccdb = !isJet4Mdb && workspace.IsExclusiveSession(_cache);
        IReadOnlyList<PageEdit> allCloseEdits = workspace.PeekDeferredCloseEdits(_cache);
        List<PageEdit> absorbedCloseEdits = [];
        List<PageEdit> remainingCloseEdits = [];
        if (exclusiveAccdb && !HasNonObjectRowCatalogCloseEdits(workspace))
        {
            absorbedCloseEdits.AddRange(allCloseEdits);
        }
        else if (!exclusiveAccdb && !HasPendingCatalogCloseEdits(workspace))
        {
            // evidence/r-q61-ready-gate/dao-draft-setters-after-attach-txn-accdb (0ce50534c5): pre-Close DAO TableDef.Name
            // rename absorbs pending MSysObjects count edits (page 2) while leaving MSysACEs counts (page 3) deferred
            // until Database.Close.
            uint objectsPage = _catalog.ObjectTable.FirstPage;
            foreach (PageEdit edit in allCloseEdits)
            {
                if (edit.Page == objectsPage && edit.Delta is TableDefUniqueCountsDelta)
                {
                    absorbedCloseEdits.Add(edit);
                }
                else
                {
                    remainingCloseEdits.Add(edit);
                }
            }
        }
        if (workspace.HasDeferredDeleteCounts(_cache)
            || (workspace.TryPeekDeferredCatalogCommit(_cache, out priorDeferred) && priorDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend)
            || (exclusiveAccdb ? HasNonObjectRowCatalogCloseEdits(workspace) : HasPendingCatalogCloseEdits(workspace)))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RenameTable while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        CatalogEntry? entry = FindTable(request.Table);
        bool isLinkedTable = entry?.Type == (short)6;
        if (entry is null || (!isLinkedTable && entry.Type != TableObjectType) || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on '{request.Table}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        if (isJet4Mdb && isLinkedTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on linked table '{entry.Name}' in a Jet 4 MDB file is not recorded"), default, _pageCount);
        }
        if (!IsValidName(request.NewName) || request.NewName.Length > 64)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable to invalid or >64-char name '{request.NewName}' is not recorded (error number not probed in r-q55)"), default, _pageCount);
        }
        if (TablesContainerNamesEqual(entry.Name, request.NewName) || FindTablesContainerEntry(request.NewName) is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable '{entry.Name}' -> '{request.NewName}' to an existing/same table name is not recorded (error number not probed in r-q55)"), default, _pageCount);
        }
        bool hasComplexOrCalculatedColumns = false;
        if (!isLinkedTable)
        {
            if (!TryReadTableLvProp(entry, out _, out _, out List<PropertyMap> lvMaps, out SchemaRefusal? lvRefusal))
            {
                return new SchemaOutcome(lvRefusal, default, _pageCount);
            }
            if (lvMaps.Any(m => m.Kind == PropertySectionKind.ObjectValues && m.Properties.Any(p => string.Equals(p.Name, "CheckConstraints", StringComparison.Ordinal))))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on '{entry.Name}' with CheckConstraints is not recorded"), default, _pageCount);
            }
            if (Table(entry, out string? tableFail) is not { } table)
            {
                return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
            }
            // r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages (6ab1f9442f.a1 calls 73..85) & r-cplx-rebuild/desc-rename-drop:
            // renaming a shared ACCDB TableDef owning complex (0x12) and/or calculated columns updates only page 0, MSysObjects
            // (Name/DateUpdate), and ParentIdName index, leaving TDEF, CalcCol.Expression, MSysComplexColumns, and f_* untouched.
            if (table.Columns.Any(c => c.TypeCode == 0x12 || ScalarCodecs.IsCalculated(c, _d.Payload)))
            {
                if (isJet4Mdb || exclusiveAccdb || priorDeferred is not null || absorbedCloseEdits.Count > 0)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on '{entry.Name}' with complex/calculated columns in MDB, exclusive mode, or with pending deferred edits is not recorded (r-q78-dao-inproc-ready-gate/cplx-calc-rename-pages)"), default, _pageCount);
                }
                hasComplexOrCalculatedColumns = true;
            }
        }
        if (SystemTable(_d.Catalog.RelationshipTableName, out string? relTableFail) is not { } relTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, relTableFail), default, _pageCount);
        }
        IReadOnlyList<SystemRow>? relRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, _d.Catalog.RelationshipTableName, _d.Catalog.RelationshipFields, out string? relReadFail, _overlay);
        if (relRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysRelationships could not be read: {relReadFail}"), default, _pageCount);
        }
        List<(RowId Root, bool RenameObj, bool RenameRefObj)> relUpdates = [];
        foreach (SystemRow r in relRows)
        {
            bool renameObj = TablesContainerNamesEqual(r[1].Text ?? "", entry.Name);
            bool renameRefObj = TablesContainerNamesEqual(r[3].Text ?? "", entry.Name);
            if (renameObj || renameRefObj)
            {
                relUpdates.Add((r.Root, renameObj, renameRefObj));
            }
        }
        if ((isJet4Mdb || hasComplexOrCalculatedColumns) && relUpdates.Count > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RenameTable on {(isJet4Mdb ? "Jet 4 MDB" : "complex/calculated")} table '{entry.Name}' with MSysRelationships rows is not recorded"), default, _pageCount);
        }

        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRenameObjectRow(p, entry, request.NewName, relTable, relUpdates, dateUpdateBits, out extent, priorDeferred, absorbedCloseEdits),
            allowPendingDeferredKind: priorDeferred?.Kind);
        if (Published(accepted))
        {
            if (priorDeferred is not null)
            {
                workspace.ClearDeferredCatalogCommit(_cache);
            }
            if (absorbedCloseEdits.Count > 0)
            {
                workspace.ClearDeferredCloseEdits(_cache);
                if (remainingCloseEdits.Count > 0)
                {
                    workspace.AppendDeferredCloseEdits(_cache, remainingCloseEdits);
                }
            }
        }
        return new SchemaOutcome(null, accepted, Published(accepted) ? extent : _pageCount, PublishedAny: Published(accepted));
    }

    /// <summary>
    /// Attached DAO <c>_TableDef.Attributes = value</c> put on an ACCDB database (W-07 / R-CAT-1;
    /// <c>evidence/r-q57-ready-gate/rename-index-and-tdef-attrs-accdb</c>) or <c>dbHiddenObject (1)</c> on an exclusive
    /// Jet 4 MDB database (<c>evidence/r-fix-cat-txn/create-catalog-mdb</c>): maps <c>dbHiddenObject (1)</c> onto
    /// <c>Flags |= 1</c> and <c>dbSystemObject (0x80000000)</c> onto <c>Flags |= 0x80000002</c> together with
    /// <c>MSysObjects.DateUpdate</c>, queued in <see cref="TransactionCoordinator.AppendDeferredCloseEdits"/> so 0 bytes
    /// reach disk until <c>Database.Close</c>.
    /// </summary>
    public SchemaOutcome SetTableAttributes(TransactionCoordinator workspace, SetTableAttributesRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetTableAttributes inside BeginTrans is not recorded"), default, _pageCount);
        }
        bool exclusiveSession = workspace.IsExclusiveSession(_cache);
        // evidence/r-fix-cat-txn/create-catalog-mdb (9f4fcccda2.a1 call 19, frozen output r-fix-cat-txn-catalog-mdb.mdb):
        // Jet 4 MDB SetTableAttributes is recorded only for exclusive dbHiddenObject (1).
        if (isJet4Mdb && (!exclusiveSession || request.Attributes != 1))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetTableAttributes 0x{request.Attributes:X8} on {(exclusiveSession ? "exclusive" : "shared")} Jet 4 MDB is not recorded (only exclusive Jet 4 MDB dbHiddenObject=1 is recorded: evidence/r-fix-cat-txn/create-catalog-mdb)"), default, _pageCount);
        }
        // r-def-cat-txn/rb-compact-hidden-attributes (2b2fad159c.a1 call 11): dbHiddenObject (1) is recorded in an exclusive ACCDB session.
        if (exclusiveSession && request.Attributes != 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetTableAttributes 0x{request.Attributes:X8} in an exclusive session is not recorded (only dbHiddenObject=1 is recorded: r-def-cat-txn/rb-compact-hidden-attributes)"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetTableAttributes on {request.Route} route is not recorded (only DAO TableDef.Attributes put is recorded)"), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache)
            || (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? pendingDeferred)
                && !(exclusiveSession && pendingDeferred!.Kind == DeferredCatalogCommitKind.QueryDef)))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "SetTableAttributes while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        CatalogEntry? entry = FindTable(request.Table);
        bool isLinkedClearSavePwd = entry is not null
            && !exclusiveSession
            && request.Attributes == 0
            && entry.Type == AttachedTableObjectType
            && !string.IsNullOrEmpty(entry.Connect)
            && entry.Flags == LinkedClearSavePwdFlag
            && workspace.PeekDeferredCloseEdits(_cache).Count == 0;
        if (!isLinkedClearSavePwd && request.Attributes is not (1 or unchecked((int)0x80000000)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetTableAttributes 0x{request.Attributes:X8} on '{request.Table}' is not recorded (only dbHiddenObject=1, dbSystemObject=0x80000000, and linked-table 0 clearing MSysObjects.Flags=0x00200000 are recorded: r-q57-ready-gate/rename-index-and-tdef-attrs-accdb, r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages)"), default, _pageCount);
        }
        if (entry is null || (!isLinkedClearSavePwd && entry.Type != TableObjectType) || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetTableAttributes on '{request.Table}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        if (pendingDeferred is not null && pendingDeferred.Edits.Any(e => e.Page == entry.Root.Page))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "SetTableAttributes while a deferred QueryDef commit touches the same MSysObjects page is not recorded"), _pageCount);
        }
        byte[]? effectiveObjPage = EffectivePageCopy(workspace, entry.Root.Page);
        if (effectiveObjPage is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"MSysObjects page {entry.Root.Page} could not be pinned"), default, _pageCount);
        }
        // r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages (0509ce8de5.a1 after-attr0-open -> after-attr0-close):
        // setting Attributes = 0 on an attached linked table with MSysObjects.Flags == 0x00200000 clears Flags to 0
        // and updates DateUpdate on Close, leaving MSysObjects.Connect untouched.
        int? newFlags = isLinkedClearSavePwd ? 0 : null;
        int? setFlagsMask = isLinkedClearSavePwd ? null : (request.Attributes == 1 ? 1 : unchecked((int)0x80000002));
        if (!TryBuildObjectRowUpdateEdit(entry, newLvPropField: null, newFlags: newFlags, dateUpdateBits, effectiveObjPage, out PageEdit objEdit, out string? objFail, flagsOrMask: setFlagsMask))
        {
            return new SchemaOutcome(new SchemaRefusal(null, objFail), default, _pageCount);
        }

        UpsertDeferredCloseEdits(workspace, [objEdit]);
        return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
    }

    /// <summary>
    /// Attached DAO <c>Field.OrdinalPosition = value</c> put on a single-page ACCDB or depth-0 Jet 4 MDB user table
    /// (W-07 / R-CAT-1; <c>evidence/r-q58-ready-gate/coll-fields-ordinalposition-accdb</c>,
    /// <c>evidence/r-q59-ready-gate/ordinalposition-neighbors-accdb-mdb</c>, <c>evidence/r-fmt-1/create-mdb-ordinal</c>):
    /// refuses negative <paramref name="ordinalPosition"/> with DAO 3219 (<c>Invalid operation</c>) and 0 bytes written;
    /// otherwise updates the target column's stored <c>ColumnId</c>, sorts columns by <c>OrdinalPosition</c> (and agrees
    /// on duplicate ties where name order and fixed-before-variable/physical order coincide, refusing unrecorded tie
    /// disagreements), updates <c>MSysObjects.DateUpdate</c>, and queues the TableDef + MSysObjects rewrite via
    /// <see cref="UpsertDeferredCloseEdits"/> so 0 bytes reach disk until <c>Database.Close</c> (or before a recorded
    /// exclusive depth-0 SQL <c>INSERT</c> on that table).
    /// </summary>
    public SchemaOutcome SetFieldOrdinalPosition(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        int ordinalPosition,
        ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true, out bool isJet4Mdb) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetFieldOrdinalPosition inside nested BeginTrans (Depth > 1) is not recorded"), default, _pageCount);
        }
        if (isJet4Mdb && workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "SetFieldOrdinalPosition in Jet 4 MDB inside BeginTrans is not recorded (evidence/r-q59-ready-gate/ordinalposition-neighbors-accdb-mdb; evidence/r-fmt-1/create-mdb-ordinal records exclusive depth-0 Jet 4 MDB)"), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache) || workspace.TryPeekDeferredCatalogCommit(_cache, out _))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "SetFieldOrdinalPosition while deferred catalog/delete counts are pending is not recorded"), _pageCount);
        }
        if (ordinalPosition < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(3219, null), default, _pageCount);
        }
        if (ordinalPosition > short.MaxValue)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetFieldOrdinalPosition {ordinalPosition} on '{tableName}.{columnName}' exceeds Int16 max ({short.MaxValue}) and is not recorded"), default, _pageCount);
        }
        if (FindTable(tableName) is not { } entry || entry.Type != TableObjectType || (entry.Flags & unchecked((int)0x80000002)) != 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"SetFieldOrdinalPosition on '{tableName}' (missing, system, or linked table) is not recorded"), default, _pageCount);
        }
        if (Table(entry, out string? tableFail) is not { } baseTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFail), default, _pageCount);
        }
        if (baseTable.TableType != UserTableType)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} is not a user table (type {baseTable.TableType:X2})"), default, _pageCount);
        }
        if (workspace.Depth == 1)
        {
            string[] diskColNames = [.. baseTable.Columns.Select(c => c.Name)];
            if (!TryMatchFieldName(columnName, diskColNames, out int diskColIdx, out string? diskColUndecided) || diskColIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, diskColUndecided ?? $"SetFieldOrdinalPosition on '{entry.Name}.{columnName}', which the table does not have"), default, _pageCount);
            }
            AcceptOutcome txnAccepted = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileSetFieldOrdinalPosition(p, entry, baseTable.FirstPage, columnName, (ushort)ordinalPosition, dateUpdateBits));
            return new SchemaOutcome(null, txnAccepted, _pageCount, PublishedAny: Published(txnAccepted));
        }

        byte[]? effectiveTdef = EffectivePageCopy(workspace, baseTable.FirstPage);
        if (effectiveTdef is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name} TableDef page {baseTable.FirstPage} could not be pinned"), default, _pageCount);
        }
        if (!TryBuildOrdinalPositionTableDef(entry, baseTable.FirstPage, effectiveTdef, columnName, (ushort)ordinalPosition, out byte[]? newTdefBytes, out string? tdefFail, out bool colNotFoundOrUndecided))
        {
            return new SchemaOutcome(new SchemaRefusal(null, tdefFail), default, _pageCount);
        }

        string? objFail = null;
        byte[]? effectiveObjPage = EffectivePageCopy(workspace, entry.Root.Page);
        if (effectiveObjPage is null
            || !TryBuildObjectRowUpdateEdit(entry, newLvPropField: null, newFlags: null, dateUpdateBits, effectiveObjPage, out PageEdit objEdit, out objFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, objFail ?? $"MSysObjects page {entry.Root.Page} could not be pinned"), default, _pageCount);
        }

        UpsertDeferredCloseEdits(workspace, [new PageEdit(baseTable.FirstPage, new WholePage(newTdefBytes!), PageRole.Catalog), objEdit], isOrdinalPosition: true);
        return new SchemaOutcome(null, new AcceptOutcome(true, null, MutationOpen.None, null), _pageCount, PublishedAny: false);
    }

    private CompiledChange CompileSetFieldOrdinalPosition(
        FileParticipant p,
        CatalogEntry entry,
        uint tdefFirstPage,
        string columnName,
        ushort ordinalPosition,
        ulong dateUpdateBits)
    {
        var work = new Work(p);
        var source = new PageSource(_cache, p.Overlay);
        using PinLeaseResult tdefPin = source.PinLease(tdefFirstPage);
        if (!tdefPin.Succeeded)
        {
            return NotWritten($"{entry.Name} TableDef page {tdefFirstPage} could not be pinned");
        }
        byte[] effectiveTdef = tdefPin.Bytes.ToArray();
        if (!TryBuildOrdinalPositionTableDef(entry, tdefFirstPage, effectiveTdef, columnName, ordinalPosition, out byte[]? newTdefBytes, out string? tdefFail, out _))
        {
            return NotWritten(tdefFail!);
        }
        using PinLeaseResult objPin = source.PinLease(entry.Root.Page);
        if (!objPin.Succeeded)
        {
            return NotWritten($"MSysObjects page {entry.Root.Page} could not be pinned");
        }
        if (!TryBuildObjectRowUpdateEdit(entry, newLvPropField: null, newFlags: null, dateUpdateBits, objPin.Bytes, out PageEdit objEdit, out string? objFail))
        {
            return NotWritten(objFail!);
        }
        if (!work.Apply(new PageEdit(tdefFirstPage, new WholePage(newTdefBytes!), PageRole.Catalog))
            || !work.Apply(objEdit))
        {
            return work.NotWritten();
        }
        return work.Change(_cache);
    }

    private bool TryBuildOrdinalPositionTableDef(
        CatalogEntry entry,
        uint firstPage,
        byte[] effectiveTdef,
        string columnName,
        ushort ordinalPosition,
        out byte[]? newTdefBytes,
        out string? failure,
        out bool colNotFoundOrUndecided)
    {
        newTdefBytes = null;
        failure = null;
        colNotFoundOrUndecided = false;
        if (_d.TableDef.NextPage.Read(effectiveTdef) != 0)
        {
            failure = $"{entry.Name} has a multi-page TableDef: Field.OrdinalPosition rewrite on multi-page TableDef is not recorded";
            return false;
        }
        TableDefSegmentView? effStream = TableDefSegmentView.Open(
            firstPage,
            pg => pg == firstPage ? effectiveTdef : PinCopy(pg) ?? [],
            _d,
            16,
            out string? streamFail);
        if (effStream is null || TableDefDecoder.Decode(effStream, firstPage, _d, out streamFail) is not { } effectiveTable)
        {
            failure = $"{entry.Name}'s effective TableDef could not be decoded: {streamFail}";
            return false;
        }
        if (TableDefEncoder.SpecOf(effectiveTable, out string? specFailure) is not { } spec)
        {
            failure = $"{entry.Name}'s TableDef: {specFailure}";
            return false;
        }
        if (!LiveTableDefMatchesStored(effectiveTdef, spec))
        {
            failure = $"{entry.Name}'s TableDef page {firstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)";
            return false;
        }

        string[] colNames = [.. spec.Columns.Select(c => c.Name)];
        if (!TryMatchFieldName(columnName, colNames, out int colIdx, out string? colUndecided) || colIdx < 0)
        {
            colNotFoundOrUndecided = true;
            failure = colUndecided ?? $"SetFieldOrdinalPosition on '{entry.Name}.{columnName}', which the table does not have";
            return false;
        }

        List<ColumnSpec> reordered = [.. spec.Columns];
        reordered[colIdx] = reordered[colIdx] with { ColumnId = ordinalPosition };

        // r-q59-ready-gate/ordinalposition-neighbors-accdb-mdb: duplicate OrdinalPosition values break ties alphabetically by column name.
        reordered.Sort((a, b) =>
        {
            int cmpId = a.ColumnId.CompareTo(b.ColumnId);
            if (cmpId != 0)
            {
                return cmpId;
            }
            int cmpName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return cmpName != 0 ? cmpName : a.PhysicalNumber.CompareTo(b.PhysicalNumber);
        });

        TableDefSpec newSpec = spec with { Columns = reordered };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            failure = $"{entry.Name}'s reordered TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)";
            return false;
        }
        newTdefBytes = EncodeTableDefPreservingTail(newSpec, effectiveTdef);
        return true;
    }

    private static bool ColumnIsIndexed(TableDefinition table, ColumnDescriptor col)
    {
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            foreach (IndexColumn ic in pi.Columns)
            {
                if (ic.PhysicalNumber == col.PhysicalNumber)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static NewFieldType? NewFieldTypeOf(ColumnDescriptor col) => col.TypeCode switch
    {
        NativeTypes.Boolean => NewFieldType.YesNo,
        NativeTypes.Byte => NewFieldType.Byte,
        NativeTypes.Integer => NewFieldType.Short,
        NativeTypes.Long => col.IsAutoNumber ? NewFieldType.Counter : NewFieldType.Long,
        NativeTypes.Currency => NewFieldType.Currency,
        NativeTypes.Single => NewFieldType.Single,
        NativeTypes.Double => NewFieldType.Double,
        NativeTypes.DateTime => NewFieldType.DateTime,
        NativeTypes.Text => NewFieldType.Text,
        NativeTypes.Memo => NewFieldType.Memo,
        NativeTypes.Ole => NewFieldType.Ole,
        NativeTypes.Guid => NewFieldType.Guid,
        NativeTypes.Numeric => NewFieldType.Decimal,
        NativeTypes.BigInt => NewFieldType.BigInt,
        NativeTypes.ExtendedDateTime => NewFieldType.DateTime2,
        _ => null,
    };

    private static bool TryConvertAlteredColumnValue(
        NativeValue oldVal,
        NewFieldType targetType,
        int targetSize,
        out EncodedField encoded,
        out bool isOverflow3464,
        out string? failure)
    {
        encoded = default;
        isOverflow3464 = false;
        failure = null;
        if (oldVal.Kind == NativeKind.Null)
        {
            if (targetType == NewFieldType.YesNo)
            {
                failure = "converting Null to YesNo on ALTER COLUMN is not recorded";
                return false;
            }
            encoded = EncodedField.Null;
            return true;
        }
        if (targetType == NewFieldType.Byte && oldVal.Kind is NativeKind.Integer or NativeKind.Long)
        {
            long v = oldVal.Integer;
            if (v is < byte.MinValue or > byte.MaxValue)
            {
                // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 52, 259):
                // 0-byte ACE 3464 overflow is recorded for Long -> Byte (Short -> Byte overflow is not recorded).
                isOverflow3464 = oldVal.Kind == NativeKind.Long;
                failure = $"value {v} overflows Byte (0..255)";
                return false;
            }
            encoded = EncodedField.OfBytes([(byte)v]);
            return true;
        }
        if (targetType == NewFieldType.Short && oldVal.Kind is NativeKind.Byte or NativeKind.Long)
        {
            long v = oldVal.Integer;
            if (v is < short.MinValue or > short.MaxValue)
            {
                // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 51, 258):
                // 0-byte ACE 3464 overflow is recorded for Long -> Short.
                isOverflow3464 = oldVal.Kind == NativeKind.Long;
                failure = $"value {v} overflows Short (-32768..32767)";
                return false;
            }
            byte[] bytes = new byte[2];
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(bytes, (short)v);
            encoded = EncodedField.OfBytes(bytes);
            return true;
        }
        if (targetType == NewFieldType.Long && oldVal.Kind == NativeKind.Double)
        {
            // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb (d63ac5c958.a1 calls 46, 48, 56, 60, 257, 261):
            // Double -> Long uses banker's rounding (70000.5 -> 70000, 12.6 -> 13, 200.4 -> 200).
            // Non-finite and out-of-Int32-range Double -> Long overflow are not recorded (refused by name).
            double dblVal = BitConverter.UInt64BitsToDouble(oldVal.Bits);
            if (!double.IsFinite(dblVal))
            {
                failure = $"non-finite Double {dblVal} cannot convert to Long";
                return false;
            }
            double rounded = Math.Round(dblVal, MidpointRounding.ToEven);
            if (rounded is < int.MinValue or > int.MaxValue)
            {
                failure = $"Double {dblVal} overflows Long";
                return false;
            }
            byte[] bytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, (int)rounded);
            encoded = EncodedField.OfBytes(bytes);
            return true;
        }
        if (targetType == NewFieldType.Double && oldVal.Kind is NativeKind.Long or NativeKind.Text)
        {
            double dblVal;
            if (oldVal.Kind == NativeKind.Long)
            {
                dblVal = (double)oldVal.Integer;
            }
            else
            {
                string text = oldVal.Text ?? "";
                const System.Globalization.NumberStyles memoDoubleStyles =
                    System.Globalization.NumberStyles.AllowLeadingSign
                    | System.Globalization.NumberStyles.AllowDecimalPoint
                    | System.Globalization.NumberStyles.AllowExponent;
                if (!double.TryParse(text, memoDoubleStyles, System.Globalization.CultureInfo.InvariantCulture, out dblVal)
                    || !double.IsFinite(dblVal)
                    || (double.IsNegative(dblVal) && dblVal == 0.0))
                {
                    failure = $"converting Text/Memo value '{text}' to Double is not recorded";
                    return false;
                }
            }
            byte[] bytes = new byte[8];
            BitConverter.TryWriteBytes(bytes, dblVal);
            encoded = EncodedField.OfBytes(bytes);
            return true;
        }
        if (targetType == NewFieldType.YesNo && oldVal.Kind == NativeKind.Double)
        {
            // evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 p4-b-double -> p5-b-yesno):
            // Double 1.0, 2.0, 3.0 -> YesNo -1, -1, -1 (non-zero -> True, 0.0 -> False).
            double dblVal = BitConverter.UInt64BitsToDouble(oldVal.Bits);
            if (!double.IsFinite(dblVal))
            {
                failure = $"converting non-finite Double value '{dblVal}' to YesNo is not recorded";
                return false;
            }
            encoded = EncodedField.OfBoolean(dblVal != 0.0);
            return true;
        }
        if (targetType == NewFieldType.DateTime && oldVal.Kind is NativeKind.Long or NativeKind.Boolean)
        {
            // evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb (5fb76f825f.a1 p2-alter-dt):
            // Long 1,2,3 -> VT_DATE 1.0,2.0,3.0; YesNo -1,0,0 -> VT_DATE -1.0,0.0,0.0.
            if (oldVal.Kind == NativeKind.Long && oldVal.Integer is < -657434 or > 2958465)
            {
                failure = $"converting out-of-range Long value {oldVal.Integer} to DateTime is not recorded (OLE Automation date range is -657434..2958465)";
                encoded = default;
                return false;
            }
            double oaDate = oldVal.Kind == NativeKind.Long
                ? (double)oldVal.Integer
                : (oldVal.Boolean ? -1.0 : 0.0);
            byte[] bytes = new byte[8];
            BitConverter.TryWriteBytes(bytes, oaDate);
            encoded = EncodedField.OfBytes(bytes);
            return true;
        }
        if (targetType == NewFieldType.Long && oldVal.Kind is NativeKind.Integer or NativeKind.Text)
        {
            int intVal;
            if (oldVal.Kind == NativeKind.Integer)
            {
                intVal = checked((int)oldVal.Integer);
            }
            else
            {
                string text = oldVal.Text ?? "";
                if (!int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out intVal))
                {
                    failure = $"converting Text value '{text}' to Long is not recorded";
                    return false;
                }
            }
            byte[] bytes = new byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes, intVal);
            encoded = EncodedField.OfBytes(bytes);
            return true;
        }
        if (targetType == NewFieldType.Memo && oldVal.Kind == NativeKind.Text)
        {
            string text = oldVal.Text ?? "";
            int rawLength = text.Length * 2;
            if (rawLength > LongValuePlan.InlinePayloadMax)
            {
                failure = $"converting Text value of {rawLength} raw UTF-16 bytes (> {LongValuePlan.InlinePayloadMax}) to off-page LVAL Memo is not recorded (evidence/r-q85-ready-gate/alter-column-chained-on-populated-table-accdb records inline Memo <= {LongValuePlan.InlinePayloadMax} raw bytes)";
                return false;
            }
            if (!TextCodec.TryEncode(text, TextCompressionPolicy.CompressIfShorter, out byte[]? payload, out string? encFail) || payload is null)
            {
                failure = encFail ?? "failed to encode Memo payload";
                return false;
            }
            // evidence/r-q85-ready-gate/alter-column-chained-on-populated-table-accdb (9356c52093.a1 p1 page 45):
            // inline Memo uses CompressIfShorter ("hi" uncompressed 4 B, "there" compressed 7 B with FF FE prefix).
            encoded = EncodedField.OfBytes(LongValuePlan.EncodeInline(payload));
            return true;
        }
        if (targetType == NewFieldType.Text)
        {
            string? text = null;
            if (oldVal.Kind == NativeKind.Long)
            {
                text = oldVal.Integer.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (text.Length > targetSize)
                {
                    failure = $"converted Long value '{text}' exceeds target Text({targetSize}) length (truncation on Long->Text is not recorded)";
                    return false;
                }
            }
            else if (oldVal.Kind == NativeKind.Double)
            {
                double d = BitConverter.UInt64BitsToDouble(oldVal.Bits);
                if (!double.IsFinite(d) || (double.IsNegative(d) && d == 0.0))
                {
                    failure = $"converting Double value {d:R} to Text is not recorded (evidence/r-q44-ddl-alter-types/alt-long-double-text-rows-accdb-dao, r-q65-ready-gate/schemawriter-mdb-props-and-validation-accdb-mdb)";
                    return false;
                }
                text = d.ToString("G15", System.Globalization.CultureInfo.InvariantCulture);
                if (text.Length > targetSize)
                {
                    failure = $"converted Double value '{text}' exceeds target Text({targetSize}) length (truncation on Double->Text is not recorded)";
                    return false;
                }
            }
            else if (oldVal.Kind == NativeKind.Text)
            {
                text = oldVal.Text ?? "";
                if (text.Length > targetSize)
                {
                    // evidence/r-q44-ddl-alter-types/alt-text-widen-narrow-rows-accdb-dao: narrowing truncates to targetSize chars.
                    text = text[..targetSize];
                }
            }
            if (text is not null)
            {
                // ACE writes converted/widened/narrowed Text values as uncompressed UTF-16LE (no FF FE prefix;
                // evidence/r-q44-ddl-alter-types/alt-long-double-text-rows-*, alt-long-text-rows-mdb-dao, alt-text-widen-narrow-rows-*).
                encoded = EncodedField.OfBytes(System.Text.Encoding.Unicode.GetBytes(text));
                return true;
            }
        }
        failure = $"converting existing value of kind {oldVal.Kind} to {targetType} is not recorded";
        return false;
    }

    /// <summary>
    /// Attached DAO <c>TableDef.CreateField</c> + <c>Fields.Append</c> on an empty or populated ACCDB or Jet 4 MDB
    /// table (W-07 / R-CAT-1, R-DAO-1; <c>evidence/r-q46-dao-ddl-multi/cf-attached-scalar-accdb</c>,
    /// <c>cf-attached-scalar-mdb</c>, <c>cf-attached-decimal-accdb</c>, <c>cf-attached-decimal-mdb</c>):
    /// <list type="bullet">
    /// <item>Validates ACCDB or Jet 4 MDB, depth 0, valid field name (3125), and case-insensitive uniqueness against
    /// existing columns (3191 from <c>DAO.TableDef</c>, 0 bytes written).</item>
    /// <item>Admits the 12 non-Counter scalar/Text/Memo/OLE/GUID DAO types plus attached <c>Decimal(38, 0)</c>
    /// (<c>TypeCode 0x10, TypeInfo 0x00000026, Flags 0x03, Length 17</c>); refuses Counter, fixed Binary, BigInt,
    /// DateTime2, and non-(38,0) Decimal by name.</item>
    /// <item>Commit 1 rewrites the TableDef page (appending two empty inline map rows to the table's map page for
    /// Memo/OLE) and writes Step 1 of the field's DAO <c>LvProp</c> (<c>AllowZeroLength</c> for Text/Memo,
    /// <c>Required</c> for all others; Boolean True = <c>0xFF</c>), absorbing a pending
    /// <see cref="DeferredCatalogCommitKind.TableDefAppend"/> on the same TableDef within 0.50 s or flushing it after
    /// 1.0 s. For Text/Memo, Commit 2 writes <c>Required</c>. Queues a deferred TableDef commit on
    /// <c>table.FirstPage</c> (+1 about 0.5 s later or at Close).</item>
    /// </list>
    /// </summary>
    public SchemaOutcome AddField(TransactionCoordinator workspace, AddFieldRequest request, ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: true) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "attached DAO TableDef.Fields.Append inside nested BeginTrans (depth > 1) is not recorded (qualified.md R-TXN-1 4nfc Open)"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "AddField while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (workspace.Depth > 0 && workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "attached DAO TableDef.Fields.Append inside BeginTrans on an exclusive session is not recorded (4nfc)"), default, _pageCount);
        }
        if (workspace.Depth > 0
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? pendingInTxn)
            && pendingInTxn!.Kind != DeferredCatalogCommitKind.TableDefAppend)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO TableDef.Fields.Append inside BeginTrans while a deferred catalog commit ({pendingInTxn.Kind}) is pending is not recorded (4nfc)"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AddField on {request.Route} route is not recorded (only DAO attached TableDef.Fields.Append is recorded in cf-attached-*)"), default, _pageCount);
        }
        if (workspace.Depth == 1 && (request.Field.Type != NewFieldType.Long || request.Field.Required || request.Field.AllowZeroLength))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO TableDef.Fields.Append of {request.Field.Type} (Required={request.Field.Required}, AllowZeroLength={request.Field.AllowZeroLength}) inside BeginTrans is not recorded (evidence/r-q53-conv-abspos-subq-loc/dao-ddl-begintrans-* records non-required Long only)"), default, _pageCount);
        }
        if (FlushPendingDaoDropColumn(workspace, out bool flushedDaoDropInAdd, out CatalogSnapshot activeAddFieldCatalog) is { } addFieldFlushFail)
        {
            return addFieldFlushFail;
        }
        return WithFlushedDaoDrop(
            AddFieldCore(workspace, request, dateUpdateBits, activeAddFieldCatalog),
            flushedDaoDropInAdd);
    }

    private static bool IsComplexFieldType(NewFieldType type) => type is
        NewFieldType.ComplexByte or NewFieldType.ComplexShort or NewFieldType.ComplexLong
        or NewFieldType.ComplexSingle or NewFieldType.ComplexDouble or NewFieldType.ComplexGuid
        or NewFieldType.ComplexDecimal or NewFieldType.ComplexText or NewFieldType.Attachment;

    private SchemaOutcome AddFieldCore(
        TransactionCoordinator workspace,
        AddFieldRequest request,
        ulong dateUpdateBits,
        CatalogSnapshot activeAddFieldCatalog)
    {
        if (FindTableIn(activeAddFieldCatalog, request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached TableDef.Fields.Append on '{request.Table}', which the catalog does not list"), default, _pageCount);
        }
        if (CatalogObjectClassifier.IsHiddenComplexTableEntry(entry))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached TableDef.Fields.Append on hidden complex backing table '{entry.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount);
        }
        if (Table(entry, out string? tableFailure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFailure), default, _pageCount);
        }
        NewField f = request.Field;
        if (!IsValidName(f.Name))
        {
            return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
        }
        switch (FieldNameClashOf(table.Columns.Select(c => c.Name), f.Name, _sortOrder, out string? dupUndecided))
        {
            case FieldNameClash.Duplicate:
                // evidence/r-q46-dao-ddl-multi/cf-attached-scalar-accdb, cf-attached-scalar-mdb (after-dup-err):
                // case-insensitive duplicate field fails 3191 from DAO.TableDef with 0 bytes written.
                return new SchemaOutcome(new SchemaRefusal(3191, null), default, _pageCount);
            case FieldNameClash.Undecided:
                return new SchemaOutcome(new SchemaRefusal(null, dupUndecided), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(
                null,
                new AcceptOutcome(
                    false,
                    null,
                    MutationOpen.Publication,
                    "attached DAO TableDef.Fields.Append while an open Recordset holds deferred Delete TableDef counts awaiting rs.Close is not recorded"),
                _pageCount);
        }
        if (f.UnicodeCompression)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append with UnicodeCompression on '{f.Name}' is not recorded"), default, _pageCount);
        }
        if (IsComplexFieldType(f.Type) || f.AppendOnly)
        {
            return AddComplexOrAppendOnlyField(
                workspace,
                entry,
                table,
                f,
                request.Route,
                dateUpdateBits,
                request.ComplexFlatGuid,
                request.VhGuid,
                request.VhTypeGuid,
                request.VhModifiedGuid);
        }
        if (f.Expression is { } calcExpr)
        {
            if (FileRefusal(allowJet4Mdb: false) is { } calcFileRefusal)
            {
                return new SchemaOutcome(calcFileRefusal, default, _pageCount);
            }
            if (workspace.Depth > 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' inside BeginTrans is not recorded"), default, _pageCount);
            }
            if (request.RuleBinder is not { } calcBinder)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' requires a rule binder"), default, _pageCount);
            }
            if (ValidateAddedCalculatedField(entry, table, f, calcExpr, calcBinder, EffectiveOverlay(workspace)) is { } calcRefusal)
            {
                return new SchemaOutcome(calcRefusal, default, _pageCount);
            }
            if ((table.RowCount != 0 || table.MaxColumns != table.Columns.Count) && workspace.IsExclusiveSession(_cache))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.CalculatedAppendExclusive: attached DAO Fields.Append of calculated column '{f.Name}' on exclusive session table '{entry.Name}' (rows={table.RowCount}, MaxColumns={table.MaxColumns}/{table.Columns.Count}) is not recorded"), default, _pageCount);
            }
            if ((table.RowCount != 0 || table.MaxColumns != table.Columns.Count) && f.Type != NewFieldType.Long)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.CalculatedAppendBackfillType: attached DAO Fields.Append of calculated {f.Type} column '{f.Name}' on table '{entry.Name}' (rows={table.RowCount}, MaxColumns={table.MaxColumns}/{table.Columns.Count}) is not recorded (evidence/r-q88-ready-gate/calc-append-after-drop-and-broken-insert-accdb records Long only)"), default, _pageCount);
            }
            if (f.Required || f.AllowZeroLength)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' with Required={f.Required}, AllowZeroLength={f.AllowZeroLength} is not recorded"), default, _pageCount);
            }
            if (f.Type is not (NewFieldType.YesNo or NewFieldType.Byte or NewFieldType.Short or NewFieldType.Long
                or NewFieldType.Currency or NewFieldType.Single or NewFieldType.Double or NewFieldType.DateTime
                or NewFieldType.Text or NewFieldType.Memo or NewFieldType.Decimal))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' of type {f.Type} is not recorded"), default, _pageCount);
            }
        }
        else if (f.Type is not (NewFieldType.Long or NewFieldType.Text or NewFieldType.Memo or NewFieldType.Decimal))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of {f.Type} field '{f.Name}' is not recorded (only Long, Text, Memo, Decimal(38,0), ComplexText(109), ComplexLong(104), and Attachment(101) are recorded in evidence/r-q46-dao-ddl-multi/cf-attached-*, r-dao-1b/coll-append-field-existing-rows, r-q63-ready-gate/complex-fields-and-column-history-accdb, and r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb)"), default, _pageCount);
        }
        if (f.Required && f.Type != NewFieldType.Long)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append with Required=True on {f.Type} field '{f.Name}' is not recorded (only Long Required=True is recorded in evidence/r-q46-dao-ddl-multi/cf-attached-scalar-*)"), default, _pageCount);
        }
        if (f.AllowZeroLength && f.Type != NewFieldType.Text)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append with AllowZeroLength=True on {f.Type} field '{f.Name}' is not recorded (only Text AllowZeroLength=True is recorded in evidence/r-q46-dao-ddl-multi/cf-attached-scalar-*)"), default, _pageCount);
        }
        if (f.Type == NewFieldType.Decimal && (f.Precision != 38 || f.Scale != 0))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of Decimal({f.Precision}, {f.Scale}) field '{f.Name}': only Decimal(38, 0) from CreateField(..., 20) is recorded (evidence/r-q46-dao-ddl-multi/cf-attached-decimal-*)"), default, _pageCount);
        }
        if (f.Type == NewFieldType.Text && f.Size is < 1 or > 255)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Text field '{f.Name}' of size {f.Size}"), default, _pageCount);
        }

        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce: rewriting it would lose them (R-PRESERVE-1)"), default, _pageCount);
        }
        if (f.Expression is null)
        {
            if (table.MaxColumns != table.Columns.Count)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append on '{entry.Name}' with MaxColumns ({table.MaxColumns}) != Columns.Count ({table.Columns.Count}) (e.g. after DROP COLUMN) is not recorded"), default, _pageCount);
            }
            for (int i = 0; i < table.Columns.Count; i++)
            {
                ColumnDescriptor existing = table.Columns[i];
                if (existing.TypeCode == NativeTypes.Complex && (existing.ExtendedFlags & 0x20) != 0)
                {
                    continue;
                }
                if (existing.PhysicalNumber >= table.Columns.Count)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append on '{entry.Name}' with non-contiguous column numbering (column {i}: col={existing.ColumnId}, phys={existing.PhysicalNumber}) is not recorded"), default, _pageCount);
                }
            }
        }
        else
        {
            if (table.MaxColumns < table.Columns.Count || table.MaxColumns >= 255)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' on '{entry.Name}' with MaxColumns={table.MaxColumns}, Columns.Count={table.Columns.Count} is not recorded"), default, _pageCount);
            }
            for (int i = 0; i < table.Columns.Count; i++)
            {
                ColumnDescriptor existing = table.Columns[i];
                if (existing.TypeCode == NativeTypes.Complex && (existing.ExtendedFlags & 0x20) != 0)
                {
                    continue;
                }
                if (existing.PhysicalNumber >= table.MaxColumns)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of calculated column '{f.Name}' on '{entry.Name}' with out-of-range physical numbering (column {i}: col={existing.ColumnId}, phys={existing.PhysicalNumber}, max={table.MaxColumns}) is not recorded"), default, _pageCount);
                }
            }
        }

        int fixedEnd = 0;
        int maxUserColId = -1;
        foreach (ColumnDescriptor existingCol in table.Columns)
        {
            if (existingCol.TypeCode != NativeTypes.Complex || (existingCol.ExtendedFlags & 0x20) == 0)
            {
                maxUserColId = Math.Max(maxUserColId, existingCol.ColumnId);
            }
            if (existingCol.IsFixed && existingCol.TypeCode != NativeTypes.Boolean)
            {
                fixedEnd = Math.Max(fixedEnd, existingCol.FixedOffset + existingCol.Length);
            }
        }
        ushort nextColNum = f.Expression is not null ? (ushort)table.MaxColumns : (ushort)table.Columns.Count;
        ushort nextColId = (ushort)(maxUserColId + 1);
        ushort variables = spec.VariableColumns;
        uint sortInfo = (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);
        uint typeInfo = f.Type switch
        {
            NewFieldType.Text => sortInfo,
            NewFieldType.Decimal => f.Precision | ((uint)f.Scale << 8),
            _ => 0u,
        };
        ColumnSpec newCol;
        int addedFixedBytes = 0;
        bool isLval = f.Type is NewFieldType.Memo or NewFieldType.Ole;
        if (f.Expression is not null)
        {
            // r-q59-ready-gate/calc-field-expression-accdb, r-cplx-rebuild/create-cx-calc (da6db6ad8b79), and
            // r-q81-ready-gate/chained-calc-column-and-zero-len-ole-accdb (0ed0144840.a1 page 42):
            // calculated columns always use Flags=0x02 (variable), ExtendedFlags=0xC0, TypeInfo=0,
            // Length=509 (Text), 0 (Memo), or 39 (fixed/Decimal), with TypeCode 0x03 for YesNo, 0x07 for Decimal, and 0x0A for Memo.
            byte calcTypeCode = CalculatedStorageTypeCode(f.Type);
            ushort calcLength = f.Type switch
            {
                NewFieldType.Text => 509,
                NewFieldType.Memo => 0,
                _ => 39,
            };
            newCol = new ColumnSpec(f.Name, calcTypeCode, nextColNum, variables, nextColId, 0u, VariableColumnFlags, CalculatedColumnExtendedFlags, 0, calcLength);
            variables++;
        }
        else switch (f.Type)
            {
                case NewFieldType.YesNo:
                    newCol = new ColumnSpec(f.Name, NativeTypes.Boolean, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, 0, 1);
                    break;
                case NewFieldType.Byte:
                    addedFixedBytes = 1;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Byte, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 1);
                    break;
                case NewFieldType.Short:
                    addedFixedBytes = 2;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Integer, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 2);
                    break;
                case NewFieldType.Long:
                    addedFixedBytes = 4;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Long, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 4);
                    break;
                case NewFieldType.Currency:
                    addedFixedBytes = 8;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Currency, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                    break;
                case NewFieldType.Single:
                    addedFixedBytes = 4;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Single, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 4);
                    break;
                case NewFieldType.Double:
                    addedFixedBytes = 8;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Double, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                    break;
                case NewFieldType.DateTime:
                    addedFixedBytes = 8;
                    newCol = new ColumnSpec(f.Name, NativeTypes.DateTime, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 8);
                    break;
                case NewFieldType.Guid:
                    addedFixedBytes = 16;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Guid, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 16);
                    break;
                case NewFieldType.Decimal:
                    addedFixedBytes = 17;
                    newCol = new ColumnSpec(f.Name, NativeTypes.Numeric, nextColNum, variables, nextColId, typeInfo, FixedColumnFlags, 0x00, (ushort)fixedEnd, 17);
                    break;
                case NewFieldType.VarBinary:
                    newCol = new ColumnSpec(f.Name, NativeTypes.Binary, nextColNum, variables, nextColId, typeInfo, VariableColumnFlags, 0x00, 0, (ushort)f.Size);
                    variables++;
                    break;
                case NewFieldType.Text:
                    newCol = new ColumnSpec(f.Name, NativeTypes.Text, nextColNum, variables, nextColId, typeInfo, VariableColumnFlags, 0x00, 0, (ushort)(f.Size * 2));
                    variables++;
                    break;
                case NewFieldType.Ole:
                case NewFieldType.Memo:
                    newCol = new ColumnSpec(f.Name, f.Type == NewFieldType.Memo ? NativeTypes.Memo : NativeTypes.Ole, nextColNum, variables, nextColId, typeInfo, VariableColumnFlags, 0x00, 0, 0);
                    variables++;
                    break;
                default:
                    return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append of unrecorded field type {f.Type}"), default, _pageCount);
            }
        if (addedFixedBytes > 0 && table.MaxColumns > table.Columns.Count)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN fixed-width column '{f.Name}' after DROP COLUMN (MaxColumns={table.MaxColumns} > Columns.Count={table.Columns.Count}) is not recorded (evidence/r-q54-excl-ddl-ix-cmd/excl-alter-add-drop-accdb and excl-alter-add-drop-mdb record variable-width TEXT after DROP COLUMN)"), default, _pageCount);
        }
        if (fixedEnd + addedFixedBytes > ushort.MaxValue)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"fixed column bytes ({fixedEnd + addedFixedBytes}) exceed 16-bit FixedOffset range"), default, _pageCount);
        }

        byte lvalOwnedSlot = 0;
        byte lvalFreeSlot = 0;
        List<LvalColumnMapSpec> newLvalMaps = [.. spec.LvalColumnMaps];
        if (isLval)
        {
            if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } mapPage)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s maps are not on one readable map page"), default, _pageCount);
            }
            if (_d.DataPage.Owner.Read(mapPage) != 0)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} has owner {_d.DataPage.Owner.Read(mapPage)}, expected 0"), default, _pageCount);
            }
            ulong mapRowCount = _d.DataPage.RowCount.Read(mapPage);
            if (mapRowCount + 2 > MaxSinglePageMaps)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page holds {mapRowCount} maps: appending 2 LVAL maps exceeds single-page capacity ({MaxSinglePageMaps})"), default, _pageCount);
            }
            byte[] mapDryRun = mapPage.ToArray();
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            string? mapFail2 = null;
            if (!DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalOwnedSlot, out string? mapFail1)
                || !DataPages.TryAppendRow(mapDryRun, emptyInlineMap, _d, out lvalFreeSlot, out mapFail2)
                || lvalOwnedSlot != (byte)mapRowCount
                || lvalFreeSlot != (byte)(mapRowCount + 1))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s map page {table.OwnedMap.Page} cannot append 2 LVAL maps: {mapFail1 ?? mapFail2 ?? "unexpected slot"}"), default, _pageCount);
            }
            newLvalMaps.Add(new LvalColumnMapSpec(nextColNum, new RowLocator(table.OwnedMap.Page, lvalOwnedSlot), new RowLocator(table.OwnedMap.Page, lvalFreeSlot)));
        }

        // Read and decode existing MSysObjects.LvProp before building TableDefSpec so calculated-column appends can
        // revalidate existing calculated columns (clearing bit 0x80 on broken expressions: 0xC0 -> 0x40) and backfill
        // populated data pages (evidence/r-q88-ready-gate/calc-append-after-drop-and-broken-insert-accdb 862886c39b.a1).
        if (!TryReadTableLvProp(entry, out _, out List<string> baseNames, out List<PropertyMap> baseMaps, out SchemaRefusal? lvRefusal, EffectiveOverlay(workspace)))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount);
        }
        foreach (PropertyMap m in baseMaps)
        {
            if (m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, f.Name, StringComparison.OrdinalIgnoreCase))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"table '{entry.Name}' MSysObjects.LvProp already holds a ColumnValues section for '{m.MapName}'"), default, _pageCount);
            }
        }

        List<ColumnSpec> updatedExistingCols = [.. spec.Columns];
        List<PageEdit>? calcBackfillEdits = null;
        if (f.Expression is { } addedCalcExpr)
        {
            TableDefinition boundTable = table;
            if (baseMaps.Count > 0)
            {
                byte[] existingPropBytes = PropertyBlob.Encode(baseNames, baseMaps);
                if (PropertyBlob.Read(existingPropBytes, out _) is { } existingPropBlob)
                {
                    boundTable = ScalarCodecs.BindCalculatedResults(table, existingPropBlob, _d.Payload);
                }
            }
            var newColDesc = new ColumnDescriptor
            {
                Ordinal = boundTable.Columns.Count,
                Name = f.Name,
                TypeCode = newCol.TypeCode,
                PhysicalNumber = newCol.PhysicalNumber,
                VariableIndex = newCol.VariableIndex,
                ColumnId = newCol.ColumnId,
                TypeInfo = 0u,
                Flags = newCol.Flags,
                ExtendedFlags = newCol.ExtendedFlags,
                FixedOffset = 0,
                Length = newCol.Length,
                IsFixed = false,
                CalculatedResultType = NativeTypeOf(f.Type),
            };
            var probeTable = new TableDefinition
            {
                FirstPage = boundTable.FirstPage,
                Segments = boundTable.Segments,
                RowCount = boundTable.RowCount,
                TableType = boundTable.TableType,
                MaxColumns = boundTable.MaxColumns + 1,
                VariableColumns = boundTable.VariableColumns + 1,
                ColumnCount = boundTable.ColumnCount + 1,
                LogicalIndexCount = boundTable.LogicalIndexCount,
                RealIndexCount = boundTable.RealIndexCount,
                OwnedMap = boundTable.OwnedMap,
                FreeMap = boundTable.FreeMap,
                Columns = [.. boundTable.Columns, newColDesc],
            };
            HashSet<int> brokenExistingOrdinals = [];
            if (!TryRevalidateExistingCalculatedColumnsForAppend(boundTable, probeTable, baseMaps, request.RuleBinder!, updatedExistingCols, brokenExistingOrdinals, out string? revalFail))
            {
                return new SchemaOutcome(new SchemaRefusal(null, revalFail), default, _pageCount);
            }
            if (brokenExistingOrdinals.Count > 0)
            {
                using ICalculatedExpression? addedBound = request.RuleBinder!.BindCalculated(
                    probeTable,
                    newColDesc,
                    addedCalcExpr,
                    admissionOnly: false,
                    out CalculatedBindStatus addedStatus,
                    out string? addedDetail);
                if (addedStatus != CalculatedBindStatus.Admitted || addedBound is null)
                {
                    return new SchemaOutcome(new SchemaRefusal(null, addedDetail ?? $"NotModelled.CalculatedAppendBind: calculated column '{newColDesc.Name}' could not be bound ({addedStatus})"), default, _pageCount);
                }
                foreach (int depOrd in addedBound.ReferencedColumnOrdinals)
                {
                    if (brokenExistingOrdinals.Contains(depOrd))
                    {
                        return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.CalculatedAppendBrokenDependency: calculated column '{newColDesc.Name}' references broken calculated column '{boundTable.Columns[depOrd].Name}'"), default, _pageCount);
                    }
                }
            }
            if (boundTable.RowCount > 0)
            {
                if (!TryBuildCalculatedBackfillPageEdits(boundTable, probeTable, newColDesc, addedCalcExpr, request.RuleBinder!, brokenExistingOrdinals, out calcBackfillEdits, out string? backfillFail))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, backfillFail), default, _pageCount);
                }
            }
        }

        TableDefSpec newSpec = spec with
        {
            MaxColumns = (ushort)(spec.MaxColumns + 1),
            VariableColumns = variables,
            Columns = [.. updatedExistingCols, newCol],
            LvalColumnMaps = newLvalMaps,
        };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef with field '{f.Name}' needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes; multi-page TableDef is not recorded)"), default, _pageCount);
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        List<DaoPropertyStep> steps = BuildDaoPropertySteps([f], baseNames, baseMaps);
        foreach (DaoPropertyStep step in steps)
        {
            int blobLen = PropertyBlob.Encode(step.Names, step.Maps).Length;
            if (blobLen > LongValuePlan.SingleRowPayloadMax)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"attached DAO Fields.Append property blob ({blobLen} bytes) exceeds single-row LVAL limit ({LongValuePlan.SingleRowPayloadMax}): chained MSysObjects.LvProp is not recorded"), default, _pageCount);
            }
        }

        DeferredCatalogCommit? absorbedDeferred = null;
        DeferredCatalogCommitKind? allowedPendingKind = null;
        bool flushedPriorDeferred = false;
        if (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred))
        {
            if (priorDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend || priorDeferred.PendingTableDefPage != table.FirstPage)
            {
                return new SchemaOutcome(
                    null,
                    new AcceptOutcome(
                        false,
                        null,
                        MutationOpen.Publication,
                        $"attached DAO Fields.Append on '{entry.Name}' (page {table.FirstPage}) while a deferred catalog commit of kind {priorDeferred.Kind} on page {priorDeferred.PendingTableDefPage} is pending is not recorded"),
                    _pageCount);
            }
            if (workspace.Depth > 0)
            {
                // Preserve deferred MSysACEs / TableDefAppend across BeginTrans .. Rollback/CommitTrans until Close
                // (evidence/r-q60-ready-gate/dao-props-and-rich-tables-accdb-mdb: page 3 updates only at Close).
                allowedPendingKind = DeferredCatalogCommitKind.TableDefAppend;
            }
            else if (priorDeferred.Edits.Any(e => e.Page != table.FirstPage))
            {
                (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                if (flushOpen != MutationOpen.None)
                {
                    return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                }
                flushedPriorDeferred = true;
            }
            else
            {
                TimeSpan elapsed = workspace.Clock() - priorDeferred.QueuedAt!.Value;
                if (elapsed < TransactionCoordinator.ObservedSameBurstMax)
                {
                    absorbedDeferred = priorDeferred;
                    allowedPendingKind = DeferredCatalogCommitKind.TableDefAppend;
                }
                else if (elapsed >= TransactionCoordinator.ObservedNewBurstMin)
                {
                    (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
                    if (flushOpen != MutationOpen.None)
                    {
                        return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
                    }
                    flushedPriorDeferred = true;
                }
                else
                {
                    return new SchemaOutcome(
                        null,
                        new AcceptOutcome(
                            false,
                            null,
                            MutationOpen.CommitBurstGap,
                            $"elapsed {elapsed.TotalSeconds:F3} s since the previous DAO TableDef write falls in the unobserved [{TransactionCoordinator.ObservedSameBurstMax.TotalSeconds:F2} s, {TransactionCoordinator.ObservedNewBurstMin.TotalSeconds:F1} s) deferred-TableDef window"),
                        _pageCount);
                }
            }
        }

        IReadOnlyList<uint> sessionReserved1 = workspace.SessionReservedPages(_cache);
        bool useExtent1 = workspace.Depth == 0 && !workspace.HasGlobalMapActivity(_cache);
        bool allowNonContigAddField = workspace.Depth == 1
            && !workspace.IsExclusiveSession(_cache)
            && workspace.AllowNonContiguousReserved(_cache);
        ulong extent = _pageCount;
        AcceptOutcome commit1 = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAddFieldCommit1(
                p,
                entry,
                table,
                newTdefBytes,
                isLval,
                lvalOwnedSlot,
                lvalFreeSlot,
                steps[0],
                dateUpdateBits,
                sessionReserved1,
                useExtent1,
                out extent,
                calcBackfillEdits,
                upgradeToAce2010: f.Expression is not null,
                allowNonContiguousReserved: allowNonContigAddField),
            allowPendingDeferredKind: allowedPendingKind,
            baseExtentPages: _pageCount);
        bool commit1Ok = workspace.Depth > 0 ? commit1.Accepted : Published(commit1);
        if (!commit1Ok)
        {
            return new SchemaOutcome(null, commit1, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (absorbedDeferred is not null)
        {
            workspace.ClearDeferredCatalogCommit(_cache);
        }

        for (int s = 1; s < steps.Count; s++)
        {
            DaoPropertyStep propStep = steps[s];
            ulong published = extent;
            IReadOnlyList<uint> sessionReservedNext = workspace.SessionReservedPages(_cache);
            bool useExtentNext = workspace.Depth == 0 && !workspace.HasGlobalMapActivity(_cache);
            AcceptOutcome stepOutcome = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileDaoPropertyStep(p, entry.Root, propStep, dateUpdateBits, published, sessionReservedNext, useExtentNext, allowSharedLvalPage: true, out extent),
                allowPendingDeferredKind: workspace.Depth > 0 ? allowedPendingKind : null);
            bool stepOk = workspace.Depth > 0 ? stepOutcome.Accepted : Published(stepOutcome);
            if (!stepOk)
            {
                string why = stepOutcome.Detail ?? stepOutcome.Error?.Describe() ?? stepOutcome.Open.ToString();
                return new SchemaOutcome(
                    null,
                    commit1 with
                    {
                        Error = stepOutcome.Error,
                        Open = stepOutcome.Open == MutationOpen.None && stepOutcome.Error is null ? MutationOpen.Publication : stepOutcome.Open,
                        Detail = $"attached DAO Fields.Append of {entry.Name}.{f.Name}: commit {s + 1} of {steps.Count} failed after TableDef was updated: {why}",
                    },
                    Math.Max(published, _cache.KnownExtentPages),
                    PublishedAny: workspace.Depth == 0);
            }
        }

        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(null, commit1, extent, PublishedAny: false);
        }

        workspace.SetDeferredCatalogCommit(
            _cache,
            new DeferredCatalogCommit(
                [new PageEdit(table.FirstPage, NoOpPageDelta.Instance, PageRole.Catalog)],
                [new LockResource(table.FirstPage, LockPurpose.TableDef)],
                Kind: DeferredCatalogCommitKind.TableDefAppend,
                QueuedAt: workspace.Clock(),
                PendingTableDefPage: table.FirstPage));
        return new SchemaOutcome(null, commit1, extent, PublishedAny: true);
    }

    private CompiledChange CompileAddFieldCommit1(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        byte[] newTdefBytes,
        bool addLvalMaps,
        byte lvalOwnedSlot,
        byte lvalFreeSlot,
        DaoPropertyStep firstStep,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        bool useSessionExtentReservation,
        out ulong extent,
        IReadOnlyList<PageEdit>? backfillEdits = null,
        bool upgradeToAce2010 = false,
        bool allowNonContiguousReserved = false)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved, allowNonContiguousReserved: allowNonContiguousReserved);
        List<uint> releasedAtClose = [];
        List<uint> reservedExtentPages = [];
        if (addLvalMaps)
        {
            byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
            if (!work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalOwnedSlot, _d), PageRole.Map))
                || !work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(emptyInlineMap, lvalFreeSlot, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }
        }
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(newTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }
        if (backfillEdits is { Count: > 0 })
        {
            foreach (PageEdit backfillEdit in backfillEdits)
            {
                if (!work.Apply(backfillEdit))
                {
                    return work.NotWritten();
                }
            }
        }
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            entry.Root,
            firstStep.Maps,
            dateUpdateBits,
            releasedAtClose,
            explicitNames: firstStep.Names,
            useSessionExtentReservation: useSessionExtentReservation,
            reservedExtentPages: reservedExtentPages,
            allowSharedLvalPage: true))
        {
            return work.NotWritten();
        }
        if (upgradeToAce2010)
        {
            if (PinCopy(0) is not { } page0)
            {
                return NotWritten("page 0 could not be read for Ace2010 version upgrade");
            }
            byte currentVersion = (byte)_d.Header.Version.Read(page0);
            byte upgradedVersion = LargeFileMode.UpgradePreservingSeal(currentVersion, Ace2010VersionCode);
            if (upgradedVersion != currentVersion)
            {
                // evidence/r-q97-ready-gate/compact-repair-and-encrypted-compact-kept-pages-accdb-mdb
                // (b99afe390d.a1 call 15, accdb-before-compact page 0 +0x14 -> 0x03):
                // appending a calculated column to an Ace2007 table upgrades page 0 offset 0x14 to Ace2010 (0x03),
                // preserving any Page 0 0x80 LargeActive safety seal (A-04 §2.3 D-LARGE-3).
                if (!work.Apply(new PageEdit(0, new BytePatch(_d.Header.Version.Offset, [upgradedVersion]), PageRole.NativeState)))
                {
                    return work.NotWritten();
                }
            }
        }
        if (allocator.NewlyReservedExtentPages.Count > 0)
        {
            reservedExtentPages.AddRange(allocator.NewlyReservedExtentPages);
            releasedAtClose.AddRange(allocator.NewlyReservedExtentPages);
        }
        foreach (uint gapPage in allocator.ZeroGapPages)
        {
            if (!work.Apply(new PageEdit(gapPage, new WholePage(new byte[_d.PageSize]), PageRole.Data)))
            {
                return work.NotWritten();
            }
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

    private static SchemaOutcome WithFlushedDaoDrop(SchemaOutcome outcome, bool flushed) =>
        flushed && !outcome.PublishedAny ? outcome with { PublishedAny = true } : outcome;

    private static bool IsPendingDaoDropColumnCommit(DeferredCatalogCommit? pending) =>
        pending is { Kind: DeferredCatalogCommitKind.DaoDropColumn }
        || pending is { Kind: DeferredCatalogCommitKind.TableDefAppend, PendingTableDefPage: null };

    private SchemaOutcome? FlushPendingDaoDropColumn(
        TransactionCoordinator workspace,
        out bool flushed,
        out CatalogSnapshot activeCatalog)
    {
        flushed = false;
        activeCatalog = _catalog;
        if (workspace.Depth == 0
            && workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? pending)
            && IsPendingDaoDropColumnCommit(pending))
        {
            (MutationOpen flushOpen, string? flushDetail) = workspace.FlushDeferredCatalogCommit(_cache);
            if (flushOpen != MutationOpen.None)
            {
                return new SchemaOutcome(null, new AcceptOutcome(false, null, flushOpen, flushDetail), _pageCount);
            }
            flushed = true;
            activeCatalog = CatalogBootstrap.Open(_cache, _d, Math.Max(_pageCount, _cache.KnownExtentPages), out _, readProperties: false) ?? _catalog;
        }
        return null;
    }

    // evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb (ce8b1c4425.a1 p0 -> p1:
    // ALTER TABLE At ADD COLUMN X4 LONG, X5 LONG): single atomic TableDef rewrite + single commit (+1 on 0xE02).
    private SchemaOutcome AlterAddMultipleLongColumnsCore(
        TransactionCoordinator workspace,
        CatalogEntry entry,
        TableDefinition table,
        AlterAddColumnRequest request,
        IReadOnlyList<NewField> extraFields,
        ulong dateUpdateBits,
        bool isJet4Mdb)
    {
        if (isJet4Mdb
            || workspace.IsExclusiveSession(_cache)
            || request.Route != SchemaRoute.Sql
            || table.TableType != 0x4E
            || table.Segments.Count != 1
            || table.MaxColumns != table.Columns.Count
            || extraFields.Count != 1)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"multi-column ALTER TABLE ADD COLUMN ({1 + extraFields.Count} columns) on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (type=0x{table.TableType:X2}, exclusive={workspace.IsExclusiveSession(_cache)}, segments={table.Segments.Count}, gap={table.MaxColumns != table.Columns.Count}) is not recorded (evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb records 2-column shared ACCDB SQL single-page TableDef without dropped-column gaps)"),
                default,
                _pageCount);
        }
        List<NewField> allFields = new(1 + extraFields.Count) { request.Field };
        allFields.AddRange(extraFields);
        if (table.Columns.Count + allFields.Count > 255)
        {
            return new SchemaOutcome(new SchemaRefusal(3190, null), default, _pageCount);
        }
        List<string> seenNames = [.. table.Columns.Select(c => c.Name)];
        foreach (NewField f in allFields)
        {
            if (!IsValidName(f.Name))
            {
                return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
            }
            if (f.Name.Length > 64)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN field name '{f.Name}' longer than 64 characters is not recorded"), default, _pageCount);
            }
            foreach (string existing in seenNames)
            {
                switch (FieldNameLookupClashOf(existing, f.Name, _sortOrder, out string? clashUndecided))
                {
                    case FieldNameClash.Duplicate:
                        return new SchemaOutcome(new SchemaRefusal(3380, null), default, _pageCount);
                    case FieldNameClash.Undecided:
                        return new SchemaOutcome(new SchemaRefusal(null, clashUndecided), default, _pageCount);
                }
            }
            seenNames.Add(f.Name);
            if (f.Type != NewFieldType.Long
                || f.Required
                || f.DefaultValue is not null
                || f.AllowZeroLength
                || f.UnicodeCompression
                || f.Seed is not null
                || f.Increment is not null
                || f.Expression is not null
                || f.AutoIncr
                || f.VariableLayout
                || f.FixedLayout)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"multi-column ALTER TABLE ADD COLUMN '{f.Name}' ({f.Type}, Required={f.Required}, Default={f.DefaultValue is not null}) is not recorded (evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb records nullable unconstrained LONG columns only)"),
                    default,
                    _pageCount);
            }
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount);
        }
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (table.Columns[i].PhysicalNumber >= table.MaxColumns
                || (i > 0 && table.Columns[i].PhysicalNumber <= table.Columns[i - 1].PhysicalNumber))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"ALTER TABLE ADD COLUMN on '{entry.Name}' with out-of-order physical column numbering is not recorded"), default, _pageCount);
            }
        }
        int fixedEnd = 0;
        foreach (ColumnDescriptor existingCol in table.Columns)
        {
            if (existingCol.IsFixed && existingCol.TypeCode != NativeTypes.Boolean)
            {
                fixedEnd = Math.Max(fixedEnd, existingCol.FixedOffset + existingCol.Length);
            }
        }
        int totalAddedFixedBytes = allFields.Count * 4;
        if (fixedEnd + totalAddedFixedBytes > ushort.MaxValue)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"fixed column bytes ({fixedEnd + totalAddedFixedBytes}) exceed 16-bit FixedOffset range"), default, _pageCount);
        }
        uint sortInfo = (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);
        List<ColumnSpec> updatedCols = new(spec.Columns.Count + allFields.Count);
        for (int i = 0; i < spec.Columns.Count; i++)
        {
            ColumnSpec c = spec.Columns[i];
            updatedCols.Add(c.ColumnId == (ushort)i ? c : c with { ColumnId = (ushort)i });
        }
        for (int i = 0; i < allFields.Count; i++)
        {
            NewField f = allFields[i];
            ushort physNum = (ushort)(table.MaxColumns + i);
            ushort colId = (ushort)(table.Columns.Count + i);
            ushort offset = (ushort)(fixedEnd + i * 4);
            updatedCols.Add(new ColumnSpec(f.Name, NativeTypes.Long, physNum, spec.VariableColumns, colId, sortInfo, FixedColumnFlags, 0x00, offset, 4));
        }
        TableDefSpec newSpec = spec with
        {
            MaxColumns = (ushort)(table.MaxColumns + allFields.Count),
            Columns = updatedCols,
        };
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(newSpec);
        if (encodedLen > maxSinglePage)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef with {allFields.Count} added columns needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)"), default, _pageCount);
        }
        (uint Page, byte[] Bytes)[] newTdefPageEdits = [(table.FirstPage, EncodeTableDefPreservingTail(newSpec, storedTdef))];

        bool publishedAny = false;
        if (workspace.Depth == 0 && workspace.PendingRolledBackPages(_cache).Count > 0)
        {
            SchemaOutcome flushOutcome = FlushPendingRolledBackPages(workspace);
            if (!flushOutcome.Succeeded)
            {
                return flushOutcome;
            }
            publishedAny |= flushOutcome.PublishedAny;
        }
        if (TryFlushPendingQueryDef(workspace, out bool flushedQueryDef, out SchemaOutcome? qdFlushFail))
        {
            return qdFlushFail!.Value with { PublishedAny = qdFlushFail.Value.PublishedAny || publishedAny };
        }
        publishedAny |= flushedQueryDef;

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        bool useSessionExtentReservation = !workspace.IsExclusiveSession(_cache) && !workspace.HasGlobalMapActivity(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAlterAddColumn(
                p,
                entry,
                table,
                newTdefPageEdits,
                [],
                false,
                0,
                0,
                false,
                false,
                null,
                null,
                [],
                false,
                dateUpdateBits,
                sessionReserved,
                useSessionExtentReservation,
                out extent));
        return new SchemaOutcome(null, accepted, accepted.Accepted ? extent : _pageCount, PublishedAny: (workspace.Depth == 0 && Published(accepted)) || publishedAny);
    }

    // evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb (ce8b1c4425.a1 p2b -> p3:
    // ALTER TABLE At DROP COLUMN X4, X5): single atomic TableDef rewrite + single commit (+1 on 0xE02).
    private SchemaOutcome AlterDropMultipleLongColumnsCore(
        TransactionCoordinator workspace,
        CatalogEntry entry,
        TableDefinition table,
        AlterDropColumnRequest request,
        IReadOnlyList<string> extraNames,
        ulong dateUpdateBits,
        bool isJet4Mdb,
        bool flushedPriorDeferred)
    {
        if (isJet4Mdb
            || workspace.IsExclusiveSession(_cache)
            || request.Route != SchemaRoute.Sql
            || table.TableType != 0x4E
            || table.Segments.Count != 1
            || extraNames.Count != 1)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"multi-column ALTER TABLE DROP COLUMN ({1 + extraNames.Count} columns) on {(isJet4Mdb ? "Jet 4 MDB" : "ACCDB")} {request.Route} (type=0x{table.TableType:X2}, exclusive={workspace.IsExclusiveSession(_cache)}, segments={table.Segments.Count}) is not recorded (evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb records 2-column shared ACCDB SQL single-page TableDef)"),
                default,
                _pageCount,
                PublishedAny: flushedPriorDeferred);
        }
        List<string> allNames = new(1 + extraNames.Count) { request.ColumnName };
        allNames.AddRange(extraNames);
        string[] colNames = [.. table.Columns.Select(c => c.Name)];
        HashSet<int> dropIndices = [];
        foreach (string name in allNames)
        {
            if (!TryMatchFieldName(name, colNames, out int colIdx, out string? colUndecided))
            {
                return new SchemaOutcome(new SchemaRefusal(null, colUndecided), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (colIdx < 0)
            {
                return new SchemaOutcome(new SchemaRefusal(3381, null), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (!dropIndices.Add(colIdx))
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"multi-column ALTER TABLE DROP COLUMN repeating column '{table.Columns[colIdx].Name}' is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            ColumnDescriptor col = table.Columns[colIdx];
            if (col.TypeCode == NativeTypes.Complex)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"NotModelled.DdlDropComplexColumn: ALTER TABLE DROP COLUMN on Complex (0x12) column '{col.Name}' is not recorded (BUG-CRB-061)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (ColumnIsIndexed(table, col))
            {
                return new SchemaOutcome(new SchemaRefusal(3280, null), default, _pageCount, PublishedAny: flushedPriorDeferred);
            }
            if (col.IsAutoNumber
                || col.TypeCode != NativeTypes.Long
                || col.UsesLongValueStorage
                || ScalarCodecs.IsCalculated(col, _d.Payload))
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"multi-column ALTER TABLE DROP COLUMN on '{col.Name}' (type 0x{col.TypeCode:X2}, AutoNumber={col.IsAutoNumber}, Calculated={ScalarCodecs.IsCalculated(col, _d.Payload)}) is not recorded (evidence/r-q87-ready-gate/ddl-multi-add-col-and-2col-unique-accdb records non-indexed non-AutoNumber LONG columns only)"),
                    default,
                    _pageCount,
                    PublishedAny: flushedPriorDeferred);
            }
        }
        if (table.Columns.Count - dropIndices.Count < 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"multi-column ALTER TABLE DROP COLUMN removing all columns on '{entry.Name}' is not recorded"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (!TryReadTableLvProp(entry, out LongValuePlan? oldPlan, out _, out List<PropertyMap> baseMaps, out SchemaRefusal? lvRefusal))
        {
            return new SchemaOutcome(lvRefusal, default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (oldPlan is not null)
        {
            bool hasOnlyAllowedObjectValues = baseMaps
                .Where(m => m.Kind != PropertySectionKind.ColumnValues)
                .All(m => m.Kind == PropertySectionKind.ObjectValues
                    && m.MapName.Length == 0
                    && m.Properties.All(p => FeatureMinVersionNames.Contains(p.Name, StringComparer.Ordinal)));
            bool hasDroppedColumnValues = dropIndices.Any(idx =>
                baseMaps.Any(m => m.Kind == PropertySectionKind.ColumnValues
                    && string.Equals(m.MapName, table.Columns[idx].Name, StringComparison.OrdinalIgnoreCase)));
            if (!hasOnlyAllowedObjectValues || hasDroppedColumnValues)
            {
                return new SchemaOutcome(
                    new SchemaRefusal(null, $"multi-column ALTER TABLE DROP COLUMN on '{entry.Name}' when MSysObjects.LvProp holds non-ColumnValues sections or ColumnValues for a dropped column is not recorded"),
                    default,
                    _pageCount,
                    PublishedAny: flushedPriorDeferred);
            }
        }
        if (TableDefEncoder.SpecOf(table, out string? specFailure) is not { } spec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef: {specFailure}"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, spec))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)"), default, _pageCount, PublishedAny: flushedPriorDeferred);
        }
        List<ColumnSpec> remainingCols = new(spec.Columns.Count - dropIndices.Count);
        for (int i = 0; i < spec.Columns.Count; i++)
        {
            if (!dropIndices.Contains(i))
            {
                remainingCols.Add(spec.Columns[i]);
            }
        }
        TableDefSpec newSpec = spec with { Columns = remainingCols };
        byte[] newTdefBytes = EncodeTableDefPreservingTail(newSpec, storedTdef);

        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileAlterDropColumn(p, entry, table, newTdefBytes, null, dateUpdateBits, null));
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: Published(accepted) || flushedPriorDeferred);
    }
}
