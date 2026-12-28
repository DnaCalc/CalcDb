using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Catalog;

/// <summary>
/// Shared catalog-backed referential integrity context for one open database (W-05/fk-cascades; II-06 §3). Reuses the
/// already-opened <see cref="RelationshipCatalog.Read"/> list without opening a second <c>MSysRelationships</c> reader,
/// and resolves related tables through the session's shared <see cref="TableEditContext"/> cache so cascaded child rows
/// share the session's <see cref="MutationSemantics"/> and <see cref="SameWidthWriter"/>.
/// </summary>
public sealed class CatalogRelationshipContext(
    PageCache cache,
    FormatDescriptor d,
    IReadOnlyList<Relationship> relationships,
    ulong pageCount,
    Func<string, TableEditContext?> resolveEditContext)
{
    internal const int DbRelationUnique = 1;
    internal const int DbRelationDontEnforce = 2;
    internal const int DbRelationUpdateCascade = 256;
    internal const int DbRelationDeleteCascade = 4096;

    public IReadOnlyList<Relationship> Relationships => relationships;

    internal PageCache Cache => cache;

    internal FormatDescriptor Format => d;

    internal ulong PageCount => pageCount;

    /// <summary>Whether any relationship in <c>MSysRelationships</c> names <paramref name="tableName"/> as primary or foreign table.</summary>
    public bool HasRelationships(string tableName) =>
        relationships.Any(r => NamesEqual(r.Table, tableName) || NamesEqual(r.ForeignTable, tableName));

    /// <summary>
    /// Create the <see cref="IRelationshipProbe"/> for <paramref name="tableName"/>, or null when no relationship in
    /// <c>MSysRelationships</c> names it. Does not invoke the edit-context resolver during construction.
    /// </summary>
    public IRelationshipProbe? ForTable(string tableName, TableDefinition table)
    {
        List<Relationship> asParent = [];
        List<Relationship> asChild = [];
        foreach (Relationship r in relationships)
        {
            if (NamesEqual(r.Table, tableName))
            {
                asParent.Add(r);
            }
            if (NamesEqual(r.ForeignTable, tableName))
            {
                asChild.Add(r);
            }
        }
        if (asParent.Count == 0 && asChild.Count == 0)
        {
            return null;
        }
        return new CatalogRelationshipProbe(this, tableName, table, asParent, asChild);
    }

    internal TableEditContext? ResolveEditContext(string name) => resolveEditContext(name);

    internal bool HasEnforcedParentRelationships(string tableName) =>
        relationships.Any(r => NamesEqual(r.Table, tableName) && !IsDontEnforce(r.Attributes));

    internal bool HasOtherEnforcedChildRelationshipOnColumn(string tableName, string excludeRelationName, string foreignColumnName) =>
        relationships.Any(r =>
            NamesEqual(r.ForeignTable, tableName)
            && !NamesEqual(r.Name, excludeRelationName)
            && !IsDontEnforce(r.Attributes)
            && r.Columns.Any(c => NamesEqual(c.Foreign, foreignColumnName)));

    /// <summary>
    /// Composed case-insensitive identifier comparison matching <see cref="SchemaWriter"/> (R-CAT-1 CAT-B, FormC),
    /// using <see cref="SchemaWriter.SafeNormalizeFormC"/> so unpaired UTF-16 surrogates in sibling table names
    /// (<c>evidence/r-q87-ready-gate/ddl-drop-index-populated-surrogate-and-text0-accdb</c> <c>9d43a9f66d.a1</c> p2/p3)
    /// do not throw <see cref="ArgumentException"/>.
    /// </summary>
    public static bool NamesEqual(string a, string b) =>
        string.Equals(SchemaWriter.SafeNormalizeFormC(a), SchemaWriter.SafeNormalizeFormC(b), StringComparison.OrdinalIgnoreCase);

    internal static bool IsDontEnforce(int attributes) => (attributes & DbRelationDontEnforce) != 0;

    internal static bool IsAdmittedAttributes(int attributes) => attributes is
        0
        or DbRelationUnique
        or DbRelationDontEnforce
        or DbRelationUpdateCascade
        or DbRelationDeleteCascade
        or (DbRelationUpdateCascade | DbRelationDeleteCascade);
}

/// <summary>
/// Per-table <see cref="IRelationshipProbe"/> backed by <see cref="CatalogRelationshipContext"/>.
/// Rules and citations:
/// <list type="bullet">
/// <item><b>3201 child check</b>: <c>r-cat-1b/rel-orphan-insert</c>, <c>r-q-cursor-dao/edit-fk-violation</c>,
/// <c>r-fix-cursor-dao/con-fk-orphan-insert-failonerror</c>, <c>r-def-cat-txn/cat-rel-compound-key-enforcement</c>
/// (MATCH FULL on INSERT: all-Null FK admitted, partial-Null FK 3201, all-non-Null LONG FK must match parent PK).</item>
/// <item><b>3200 parent check</b>: <c>r-cat-1b/rel-parent-delete-by-attributes</c>,
/// <c>rel-parent-key-update-by-attributes</c>, <c>r-q-cursor-dao/edit-fk-violation</c>,
/// <c>r-err-1b/con-fk-parent-delete</c>.</item>
/// <item><b>Attributes (grbit)</b>: 0 (plain), 1 (dbRelationUnique — orphan INSERT only; parent DELETE/UPDATE with
/// matching child refused by name), 2 (dbRelationDontEnforce — skipped), 256 (dbRelationUpdateCascade), 4096
/// (dbRelationDeleteCascade), 4352 (both); any other bitmask is refused by name before any skip or empty-table shortcut.</item>
/// <item><b>Cascades</b>: single-column LONG leaf-child cascades into at most one child table (with no blocking child on
/// the same parent row) inside SQL action statements (<c>workspace.InStatement</c>; cascade DELETE also at explicit
/// transaction depth 1 per <c>r-def-cat-txn/txn-cascade-delete-rollback-and-commit</c>; cascade UPDATE outside explicit
/// transactions only), per <c>r-cat-1b/rel-parent-delete-by-attributes</c>, <c>rel-parent-key-update-by-attributes</c>,
/// <c>r-fix-expr-sql/fk-actions-dao-relations</c>, <c>r-sql-2-3/act-cascade</c>.</item>
/// </list>
/// </summary>
internal sealed class CatalogRelationshipProbe(
    CatalogRelationshipContext context,
    string tableName,
    TableDefinition table,
    IReadOnlyList<Relationship> asParent,
    IReadOnlyList<Relationship> asChild) : IRelationshipProbe
{
    private sealed record ParentIndexPlan(
        TableEditContext ParentCtx,
        bool Found,
        LogicalIndex? Index,
        PhysicalIndex? DirectPhysical,
        ColumnDescriptor[]? IndexCols,
        bool SupportedRefCols,
        ColumnDescriptor? UnsupportedRefCol);

    private sealed class ChildRelationPlan
    {
        public required Relationship Relation { get; init; }
        public required bool AdmittedAttributes { get; init; }
        public required bool DontEnforce { get; init; }
        public required bool IsSelfRef { get; init; }
        public required ColumnDescriptor[]? FkCols { get; init; }
        public required bool SupportedFkCols { get; init; }
        public required ColumnDescriptor? UnsupportedFkCol { get; init; }
        public required bool IsTextFk { get; init; }
        public required ColumnDescriptor[]? SelfParentCols { get; init; }
        public required string[] RefColNames { get; init; }

        // Atomically published immutable parent index plan, invalidated whenever ParentCtx reference changes (Astra m3).
        public ParentIndexPlan? CachedParentPlan;
    }

    private readonly ChildRelationPlan[] _childPlans = BuildChildPlans(table, asChild);

    private static ChildRelationPlan[] BuildChildPlans(TableDefinition table, IReadOnlyList<Relationship> asChild)
    {
        if (asChild.Count == 0)
        {
            return [];
        }
        var plans = new ChildRelationPlan[asChild.Count];
        for (int i = 0; i < asChild.Count; i++)
        {
            Relationship r = asChild[i];
            bool admitted = CatalogRelationshipContext.IsAdmittedAttributes(r.Attributes);
            bool dontEnforce = CatalogRelationshipContext.IsDontEnforce(r.Attributes);
            bool isSelfRef = CatalogRelationshipContext.NamesEqual(r.Table, r.ForeignTable);
            ColumnDescriptor[]? fkCols = null;
            bool supportedFk = false;
            ColumnDescriptor? unsupportedFk = null;
            bool isTextFk = false;
            ColumnDescriptor[]? selfParentCols = null;
            if (admitted && !dontEnforce && TryResolveColumns(table, r.Columns, foreign: true, out fkCols))
            {
                supportedFk = IsSupportedRelationKeyColumns(fkCols!, out unsupportedFk);
                if (supportedFk)
                {
                    isTextFk = IsTextRelation(fkCols!);
                }
                if (isSelfRef)
                {
                    TryResolveColumns(table, r.Columns, foreign: false, out selfParentCols);
                }
            }
            string[] refColNames = new string[r.Columns.Count];
            for (int c = 0; c < r.Columns.Count; c++)
            {
                refColNames[c] = r.Columns[c].Referenced;
            }
            plans[i] = new ChildRelationPlan
            {
                Relation = r,
                AdmittedAttributes = admitted,
                DontEnforce = dontEnforce,
                IsSelfRef = isSelfRef,
                FkCols = fkCols,
                SupportedFkCols = supportedFk,
                UnsupportedFkCol = unsupportedFk,
                IsTextFk = isTextFk,
                SelfParentCols = selfParentCols,
                RefColNames = refColNames,
            };
        }
        return plans;
    }

    public bool HasEnforcedParentRelations { get; } = asParent.Any(r => !CatalogRelationshipContext.IsDontEnforce(r.Attributes));

    public string? CheckDeleteAttributes()
    {
        foreach (Relationship r in asParent)
        {
            if (!CatalogRelationshipContext.IsAdmittedAttributes(r.Attributes))
            {
                return $"relationship '{r.Name}' has unrecorded Attributes 0x{r.Attributes:X}";
            }
        }
        return null;
    }

    private readonly record struct ChildFailure(string ParentTable, Relationship Relation, bool IsPartialNull);

    private static bool HasComplexOrAppendOnlyBacking(MutationSemantics semantics) =>
        semantics.HasAppendOnlyColumns
        || semantics.Table.Columns.Any(static c => c.TypeCode == NativeTypes.Complex);

    private bool HasCalculatedColumns(MutationSemantics semantics) =>
        semantics.HasCalculatedColumns
        || semantics.Table.Columns.Any(c => ScalarCodecs.IsCalculated(c, context.Format.Payload));

    public RelationshipOutcome CheckUpdate(
        ReadOnlySpan<NativeValue> candidate,
        ReadOnlySpan<NativeValue> originals,
        bool isEdit,
        RowId? self,
        TransactionCoordinator workspace)
    {
        List<ChildFailure>? childFailures = null;
        int totalChildFailureRelations = 0;
        bool anyNonLongChildFailure = false;
        List<string>? parentFailures = null;
        bool anyNonLongParentFailure = false;
        List<string>? cascadingTables = null;
        List<CascadeStep>? cascades = null;
        string? openDetail = null;

        // Part A: Child-side checks (3201 when FK is partial-Null on INSERT or missing in parent PK).
        for (int planIdx = 0; planIdx < _childPlans.Length; planIdx++)
        {
            ChildRelationPlan plan = _childPlans[planIdx];
            Relationship r = plan.Relation;
            if (!plan.AdmittedAttributes)
            {
                openDetail ??= $"relationship '{r.Name}' has unrecorded Attributes 0x{r.Attributes:X}";
                continue;
            }
            if (plan.DontEnforce)
            {
                continue;
            }
            bool isSelfRef = plan.IsSelfRef;
            if (isEdit && isSelfRef && (!workspace.InStatement || r.Attributes != 0 || r.Columns.Count != 1))
            {
                openDetail ??= $"UPDATE on self-referencing table '{tableName}' (relationship '{r.Name}') is not recorded";
                continue;
            }
            if (plan.FkCols is not { } fkCols)
            {
                openDetail ??= $"relationship '{r.Name}' references missing foreign column on '{tableName}'";
                continue;
            }
            if (isEdit && !AnyChanged(fkCols, candidate, originals))
            {
                continue;
            }
            if (!plan.SupportedFkCols)
            {
                openDetail ??= $"relationship '{r.Name}' foreign-key column '{tableName}.{plan.UnsupportedFkCol!.Name}' (type {plan.UnsupportedFkCol.TypeCode}) is not recorded";
                continue;
            }
            // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1 call 118):
            // UPDATE Emp1 SET MgrId = 2 WHERE ID = 1 updates a single-column LONG self-ref FK column in SQL.
            if (isEdit && isSelfRef && !(workspace.InStatement && fkCols.Length == 1 && fkCols[0].TypeCode == NativeTypes.Long && r.Attributes == 0))
            {
                openDetail ??= $"UPDATE on self-referencing table '{tableName}' (relationship '{r.Name}') is not recorded";
                continue;
            }
            bool isTextFk = plan.IsTextFk;
            if (isTextFk)
            {
                // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1 calls 53-55):
                // single-column TEXT child RI is recorded only for non-self-ref SQL INSERT (Attributes != dbRelationUnique).
                if (!workspace.InStatement || isEdit || isSelfRef || r.Attributes == CatalogRelationshipContext.DbRelationUnique)
                {
                    openDetail ??= $"TEXT foreign-key child check on relationship '{r.Name}' for {(isEdit ? "UPDATE" : isSelfRef ? "self-reference" : !workspace.InStatement ? "non-SQL recordset edit" : "dbRelationUnique")} is not recorded";
                    continue;
                }
            }

            NativeValue singleFkValue = default;
            NativeValue[]? multiFkValues = null;
            int nullCount = 0;
            bool anyOrigNull = false;
            if (fkCols.Length == 1)
            {
                singleFkValue = candidate[fkCols[0].Ordinal];
                if (singleFkValue.Kind == NativeKind.Null)
                {
                    nullCount = 1;
                }
                if (isEdit && originals[fkCols[0].Ordinal].Kind == NativeKind.Null)
                {
                    anyOrigNull = true;
                }
            }
            else
            {
                multiFkValues = new NativeValue[fkCols.Length];
                for (int i = 0; i < fkCols.Length; i++)
                {
                    multiFkValues[i] = candidate[fkCols[i].Ordinal];
                    if (multiFkValues[i].Kind == NativeKind.Null)
                    {
                        nullCount++;
                    }
                    if (isEdit && originals[fkCols[i].Ordinal].Kind == NativeKind.Null)
                    {
                        anyOrigNull = true;
                    }
                }
            }
            ReadOnlySpan<NativeValue> fkValues = fkCols.Length == 1
                ? MemoryMarshal.CreateReadOnlySpan(ref singleFkValue, 1)
                : multiFkValues;

            // Updating a child FK column to Null, a compound FK from Null, or a recordset Edit/Update from Null is not recorded;
            // SQL UPDATE of a single-column Long FK from Null to non-Null runs the parent PK lookup
            // (evidence/r-def-cat-txn/cat-rel-cascade-cycle 58eafda6ec.a1 #45: UPDATE A SET BID = 1 WHERE ID = 1).
            if (isEdit && (nullCount > 0 || (anyOrigNull && (fkCols.Length != 1 || !workspace.InStatement))))
            {
                openDetail ??= $"updating a child foreign-key column to or from Null on relationship '{r.Name}' is not recorded";
                continue;
            }
            // ACE uses MATCH FULL on INSERT (r-def-cat-txn/cat-rel-compound-key-enforcement, r-cat-1b/rel-orphan-insert):
            // all-Null admits without parent lookup; partial-Null fails 3201.
            if (nullCount == fkCols.Length)
            {
                continue;
            }
            if (nullCount > 0)
            {
                totalChildFailureRelations++;
                AddDistinctChildFailure(childFailures ??= [], r, isPartialNull: true);
                continue;
            }
            if (!IsSupportedRelationKeyValues(fkCols, fkValues, out NativeKind badFkKind))
            {
                openDetail ??= $"relationship '{r.Name}' foreign-key value kind {badFkKind} is not recorded";
                continue;
            }

            TableEditContext? parentCtx = context.ResolveEditContext(r.Table);
            if (parentCtx is null)
            {
                openDetail ??= $"parent table '{r.Table}' of relationship '{r.Name}' could not be opened";
                continue;
            }
            TableDefinition parentTable = parentCtx.Semantics.Table;
            ParentIndexPlan? parentPlan = Volatile.Read(ref plan.CachedParentPlan);
            if (parentPlan is null || !ReferenceEquals(parentPlan.ParentCtx, parentCtx))
            {
                bool foundIdx = TryFindIndex(parentTable, plan.RefColNames, preferredName: null, requirePrimaryKey: true, allowUniqueFallback: true, out LogicalIndex? resolvedIdx, out ColumnDescriptor[]? resolvedCols);
                bool supportedRef = false;
                ColumnDescriptor? unsupportedRef = null;
                if (foundIdx)
                {
                    supportedRef = IsSupportedRelationKeyColumns(resolvedCols!, out unsupportedRef);
                }
                parentPlan = new ParentIndexPlan(
                    parentCtx,
                    foundIdx,
                    resolvedIdx,
                    foundIdx && resolvedIdx is not null ? parentTable.PhysicalOf(resolvedIdx) : null,
                    resolvedCols,
                    supportedRef,
                    unsupportedRef);
                Volatile.Write(ref plan.CachedParentPlan, parentPlan);
            }
            if (!parentPlan.Found)
            {
                openDetail ??= $"parent table '{r.Table}' has no matching primary-key or unique index in relationship column order for '{r.Name}' (permuted compound orders are not recorded)";
                continue;
            }
            if (!parentPlan.SupportedRefCols)
            {
                openDetail ??= $"relationship '{r.Name}' referenced column '{r.Table}.{parentPlan.UnsupportedRefCol!.Name}' (type {parentPlan.UnsupportedRefCol.TypeCode}) is not recorded";
                continue;
            }

            if (isSelfRef)
            {
                if (plan.SelfParentCols is not { } selfParentCols)
                {
                    openDetail ??= $"self-referencing relationship '{r.Name}' references missing column on '{tableName}'";
                    continue;
                }
                bool matchesSelf = true;
                for (int i = 0; i < selfParentCols.Length; i++)
                {
                    NativeValue parentVal = candidate[selfParentCols[i].Ordinal];
                    if (parentVal.Kind == NativeKind.Null || !NativeValue.SameStored(fkValues[i], parentVal))
                    {
                        matchesSelf = false;
                        break;
                    }
                }
                if (matchesSelf)
                {
                    // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1 call 117):
                    // INSERT INTO Emp1 VALUES (5, 5, 'Self') satisfies its own single-column LONG self-ref FK in SQL.
                    if (!isEdit && workspace.InStatement && fkCols.Length == 1 && fkCols[0].TypeCode == NativeTypes.Long && r.Attributes == 0)
                    {
                        continue;
                    }
                    openDetail ??= $"self-referencing row referencing itself on relationship '{r.Name}' is not recorded";
                    continue;
                }
            }

            if (!TryHasMatchingRow(parentTable, parentPlan.Index!, parentPlan.DirectPhysical, parentPlan.IndexCols!, fkValues, workspace, isSelfRef ? self : null, out bool hasMatch, out bool hitSelfOnly, out string? probeFail))
            {
                openDetail ??= $"relationship '{r.Name}' parent lookup failed: {probeFail}";
                continue;
            }
            if (hitSelfOnly)
            {
                openDetail ??= $"self-referencing row referencing itself on relationship '{r.Name}' is not recorded";
                continue;
            }
            if (!hasMatch)
            {
                totalChildFailureRelations++;
                anyNonLongChildFailure |= isTextFk;
                AddDistinctChildFailure(childFailures ??= [], r, isPartialNull: false);
            }
        }

        // Part B: Parent-side checks on Edit when a referenced parent key column changes.
        if (isEdit)
        {
            foreach (Relationship r in asParent)
            {
                if (!CatalogRelationshipContext.IsAdmittedAttributes(r.Attributes))
                {
                    openDetail ??= $"relationship '{r.Name}' has unrecorded Attributes 0x{r.Attributes:X}";
                    continue;
                }
                if (CatalogRelationshipContext.IsDontEnforce(r.Attributes))
                {
                    continue;
                }
                bool isSelfRef = CatalogRelationshipContext.NamesEqual(r.Table, r.ForeignTable);
                if (isSelfRef && (!workspace.InStatement || r.Attributes != 0 || r.Columns.Count != 1))
                {
                    openDetail ??= $"UPDATE on self-referencing table '{tableName}' (relationship '{r.Name}') is not recorded";
                    continue;
                }
                if (!TryResolveColumns(table, r.Columns, foreign: false, out ColumnDescriptor[]? refCols))
                {
                    openDetail ??= $"relationship '{r.Name}' references missing primary column on '{tableName}'";
                    continue;
                }
                if (!AnyChanged(refCols!, candidate, originals))
                {
                    continue;
                }
                if (isSelfRef)
                {
                    openDetail ??= $"UPDATE on self-referencing table '{tableName}' referenced key (relationship '{r.Name}') is not recorded";
                    continue;
                }
                if (!IsSupportedRelationKeyColumns(refCols!, out ColumnDescriptor? unsupportedRef))
                {
                    openDetail ??= $"relationship '{r.Name}' referenced column '{tableName}.{unsupportedRef!.Name}' (type {unsupportedRef.TypeCode}) is not recorded";
                    continue;
                }
                bool isTextRef = IsTextRelation(refCols!);
                if (isTextRef && (!workspace.InStatement || r.Attributes == CatalogRelationshipContext.DbRelationUnique))
                {
                    openDetail ??= $"TEXT parent key UPDATE check on relationship '{r.Name}' for {(!workspace.InStatement ? "non-SQL recordset edit" : "dbRelationUnique")} is not recorded";
                    continue;
                }
                string[] refColNames = [.. r.Columns.Select(c => c.Referenced)];
                if (!TryFindIndex(table, refColNames, preferredName: null, requirePrimaryKey: true, allowUniqueFallback: false, out LogicalIndex? parentPkIndex, out ColumnDescriptor[]? parentPkCols))
                {
                    openDetail ??= $"parent table '{tableName}' has no matching primary-key index in relationship column order for '{r.Name}' (non-PK unique parent key UPDATE and permuted compound orders are not recorded)";
                    continue;
                }

                var oldValues = new NativeValue[refCols!.Length];
                var newValues = new NativeValue[refCols.Length];
                bool anyOldNull = false;
                for (int i = 0; i < refCols.Length; i++)
                {
                    oldValues[i] = originals[refCols[i].Ordinal];
                    newValues[i] = candidate[refCols[i].Ordinal];
                    anyOldNull |= oldValues[i].Kind == NativeKind.Null;
                }
                if (anyOldNull)
                {
                    openDetail ??= $"updating a parent row with Null in referenced column of relationship '{r.Name}' is not recorded";
                    continue;
                }
                if (!IsSupportedRelationKeyValues(refCols!, oldValues, out NativeKind badOldKind))
                {
                    openDetail ??= $"relationship '{r.Name}' referenced key value kind {badOldKind} is not recorded";
                    continue;
                }
                if (isTextRef && newValues[0].Kind == NativeKind.Text && table.PhysicalOf(parentPkIndex!) is { } parentPkPhys)
                {
                    byte[]? oldKeyBytes = IndexEntryInsert.EncodeKey(parentPkCols!, parentPkPhys.Columns, oldValues, out string? oldKeyFail, valuesByColumnOrdinal: false);
                    byte[]? newKeyBytes = oldKeyBytes is null ? null : IndexEntryInsert.EncodeKey(parentPkCols!, parentPkPhys.Columns, newValues, out string? newKeyFail, valuesByColumnOrdinal: false);
                    if (oldKeyBytes is null || newKeyBytes is null)
                    {
                        openDetail ??= $"relationship '{r.Name}' TEXT key comparison encoding failed: {oldKeyFail}";
                        continue;
                    }
                    if (oldKeyBytes.AsSpan().SequenceEqual(newKeyBytes))
                    {
                        openDetail ??= $"collation-equal parent TEXT key UPDATE on relationship '{r.Name}' (case-only or trailing-space change) is not recorded";
                        continue;
                    }
                }

                bool isUpdateCascade = (r.Attributes & CatalogRelationshipContext.DbRelationUpdateCascade) != 0;
                TableEditContext? childCtx = context.ResolveEditContext(r.ForeignTable);
                if (childCtx is null)
                {
                    openDetail ??= $"child table '{r.ForeignTable}' of relationship '{r.Name}' could not be opened";
                    continue;
                }
                TableDefinition childTable = childCtx.Semantics.Table;
                string[] fkColNames = [.. r.Columns.Select(c => c.Foreign)];
                if (!TryFindIndex(childTable, fkColNames, preferredName: r.Name, requirePrimaryKey: false, allowUniqueFallback: false, out LogicalIndex? childIndex, out ColumnDescriptor[]? childIndexCols))
                {
                    openDetail ??= $"child table '{r.ForeignTable}' has no matching index in relationship column order for '{r.Name}'";
                    continue;
                }
                if (!IsSupportedRelationKeyColumns(childIndexCols!, out ColumnDescriptor? unsupportedChildFk))
                {
                    openDetail ??= $"relationship '{r.Name}' foreign-key column '{r.ForeignTable}.{unsupportedChildFk!.Name}' (type {unsupportedChildFk.TypeCode}) is not recorded";
                    continue;
                }
                if (!TryFindMatchingRows(childTable, childIndex!, childIndexCols!, oldValues, workspace, excludeSelf: null, stopAfterFirst: !isUpdateCascade, out List<RowId> childMatches, out _, out string? probeFail))
                {
                    openDetail ??= $"relationship '{r.Name}' child lookup failed: {probeFail}";
                    continue;
                }
                if (childMatches.Count == 0)
                {
                    continue;
                }

                // Parent key UPDATE with matching child under dbRelationUnique (Attributes = 1) is not recorded
                // (rel-parent-key-update-by-attributes only runs while Child6 is empty).
                if (r.Attributes == CatalogRelationshipContext.DbRelationUnique)
                {
                    openDetail ??= $"parent key UPDATE with matching child row under dbRelationUnique (Attributes = 1) on '{r.Name}' is not recorded";
                    continue;
                }
                // Updating a referenced parent key to Null is not recorded (even without update cascade).
                if (newValues.Any(v => v.Kind == NativeKind.Null))
                {
                    openDetail ??= $"updating referenced parent key to Null on relationship '{r.Name}' is not recorded";
                    continue;
                }

                if (!isUpdateCascade)
                {
                    anyNonLongParentFailure |= isTextRef;
                    AddDistinct(parentFailures ??= [], r.ForeignTable);
                    continue;
                }

                if (!TryPlanUpdateCascades(r, childCtx, childMatches, newValues, workspace, ref cascades, out string? cascadeOpen))
                {
                    openDetail ??= cascadeOpen;
                }
                else
                {
                    // r-q73-q4.a1 Part C: multiple cascading FKs onto distinct columns of the same child table
                    // combine into a single child table update; different child tables stay refused cleanly.
                    AddDistinct(cascadingTables ??= [], r.ForeignTable);
                }
            }
        }

        if (childFailures is null && parentFailures is null && cascadingTables is null && openDetail is null && cascades is null)
        {
            return RelationshipOutcome.Admit(null);
        }
        return CombineOutcome(childFailures ?? [], parentFailures ?? [], cascadingTables ?? [], openDetail, cascades, isEdit: isEdit, inStatement: workspace.InStatement, totalChildFailureRelations: totalChildFailureRelations, anyNonLongChildFailure: anyNonLongChildFailure, anyNonLongParentFailure: anyNonLongParentFailure);
    }

    public RelationshipOutcome CheckDelete(
        ReadOnlySpan<NativeValue> originals,
        RowId self,
        TransactionCoordinator workspace)
    {
        List<string> parentFailures = [];
        bool anyNonLongParentFailure = false;
        List<string> cascadingTables = [];
        List<CascadeStep>? cascades = null;
        string? openDetail = null;

        foreach (Relationship r in asParent)
        {
            if (!CatalogRelationshipContext.IsAdmittedAttributes(r.Attributes))
            {
                openDetail ??= $"relationship '{r.Name}' has unrecorded Attributes 0x{r.Attributes:X}";
                continue;
            }
            if (CatalogRelationshipContext.IsDontEnforce(r.Attributes))
            {
                continue;
            }
            if (!TryResolveColumns(table, r.Columns, foreign: false, out ColumnDescriptor[]? refCols))
            {
                openDetail ??= $"relationship '{r.Name}' references missing primary column on '{tableName}'";
                continue;
            }
            if (!IsSupportedRelationKeyColumns(refCols!, out ColumnDescriptor? unsupportedRef))
            {
                openDetail ??= $"relationship '{r.Name}' referenced column '{tableName}.{unsupportedRef!.Name}' (type {unsupportedRef.TypeCode}) is not recorded";
                continue;
            }
            bool isTextRef = IsTextRelation(refCols!);
            bool isSelfRef = CatalogRelationshipContext.NamesEqual(r.Table, r.ForeignTable);
            if (isTextRef && (!workspace.InStatement || isSelfRef || r.Attributes == CatalogRelationshipContext.DbRelationUnique))
            {
                openDetail ??= $"TEXT parent DELETE check on relationship '{r.Name}' for {(isSelfRef ? "self-reference" : !workspace.InStatement ? "non-SQL recordset delete" : "dbRelationUnique")} is not recorded";
                continue;
            }
            string[] refColNames = [.. r.Columns.Select(c => c.Referenced)];
            if (!TryFindIndex(table, refColNames, preferredName: null, requirePrimaryKey: true, allowUniqueFallback: true, out _, out _))
            {
                openDetail ??= $"parent table '{tableName}' has no matching primary-key or unique index in relationship column order for '{r.Name}' (permuted compound orders are not recorded)";
                continue;
            }

            var oldValues = new NativeValue[refCols!.Length];
            bool anyOldNull = false;
            for (int i = 0; i < refCols.Length; i++)
            {
                oldValues[i] = originals[refCols[i].Ordinal];
                anyOldNull |= oldValues[i].Kind == NativeKind.Null;
            }
            if (anyOldNull)
            {
                openDetail ??= $"deleting a parent row with Null in referenced column of relationship '{r.Name}' is not recorded";
                continue;
            }
            if (!IsSupportedRelationKeyValues(refCols!, oldValues, out NativeKind badOldKind))
            {
                openDetail ??= $"relationship '{r.Name}' referenced key value kind {badOldKind} is not recorded";
                continue;
            }

            bool isDeleteCascade = (r.Attributes & CatalogRelationshipContext.DbRelationDeleteCascade) != 0;
            TableEditContext? childCtx = context.ResolveEditContext(r.ForeignTable);
            if (childCtx is null)
            {
                openDetail ??= $"child table '{r.ForeignTable}' of relationship '{r.Name}' could not be opened";
                continue;
            }
            TableDefinition childTable = childCtx.Semantics.Table;
            string[] fkColNames = [.. r.Columns.Select(c => c.Foreign)];
            if (!TryFindIndex(childTable, fkColNames, preferredName: r.Name, requirePrimaryKey: false, allowUniqueFallback: false, out LogicalIndex? childIndex, out ColumnDescriptor[]? childIndexCols))
            {
                openDetail ??= $"child table '{r.ForeignTable}' has no matching index in relationship column order for '{r.Name}'";
                continue;
            }
            if (!IsSupportedRelationKeyColumns(childIndexCols!, out ColumnDescriptor? unsupportedFk))
            {
                openDetail ??= $"relationship '{r.Name}' foreign-key column '{r.ForeignTable}.{unsupportedFk!.Name}' (type {unsupportedFk.TypeCode}) is not recorded";
                continue;
            }
            if (!TryFindMatchingRows(childTable, childIndex!, childIndexCols!, oldValues, workspace, isSelfRef ? self : null, stopAfterFirst: !isDeleteCascade, out List<RowId> childMatches, out bool hitSelfOnly, out string? probeFail))
            {
                openDetail ??= $"relationship '{r.Name}' child lookup failed: {probeFail}";
                continue;
            }
            if (hitSelfOnly)
            {
                openDetail ??= $"deleting a self-referencing row referencing itself on '{r.Name}' is not recorded";
                continue;
            }
            if (childMatches.Count == 0)
            {
                continue;
            }

            // Parent DELETE with matching child under dbRelationUnique (Attributes = 1) is not recorded
            // (rel-parent-delete-by-attributes only runs while Child6 is empty).
            if (r.Attributes == CatalogRelationshipContext.DbRelationUnique)
            {
                openDetail ??= $"parent DELETE with matching child row under dbRelationUnique (Attributes = 1) on '{r.Name}' is not recorded";
                continue;
            }

            if (!isDeleteCascade)
            {
                anyNonLongParentFailure |= isTextRef;
                AddDistinct(parentFailures, r.ForeignTable);
                continue;
            }
            if (!TryPlanDeleteCascades(r, isSelfRef, isTextRef, self, childCtx, childMatches, workspace, ref cascades, out string? cascadeOpen))
            {
                openDetail ??= cascadeOpen;
            }
            else
            {
                AddDistinct(cascadingTables, r.ForeignTable);
            }
        }

        return CombineOutcome([], parentFailures, cascadingTables, openDetail, cascades, isDelete: true, anyNonLongParentFailure: anyNonLongParentFailure);
    }

    private bool TryPlanUpdateCascades(
        Relationship r,
        TableEditContext childCtx,
        List<RowId> childMatches,
        NativeValue[] newValues,
        TransactionCoordinator workspace,
        ref List<CascadeStep>? cascades,
        out string? openDetail)
    {
        openDetail = null;
        string childName = childCtx.Semantics.TableName;
        TableDefinition childTable = childCtx.Semantics.Table;
        if (!workspace.InStatement)
        {
            openDetail = $"update cascade on '{r.Name}' outside a SQL action statement (recordset Edit/Update) is not recorded";
            return false;
        }
        if (workspace.Depth > 0)
        {
            openDetail = $"update cascade on '{r.Name}' inside an explicit transaction (depth {workspace.Depth}) is not recorded";
            return false;
        }
        // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1 calls 103, 206):
        // 2-column LONG composite-key UPDATE CASCADE on ACCDB and Jet 4 MDB (Parent2 -> ChildCasc).
        if (r.Columns.Count is < 1 or > 2)
        {
            openDetail = $"compound-key ({r.Columns.Count}-column) update cascade on '{r.Name}' is not recorded";
            return false;
        }
        if (context.HasEnforcedParentRelationships(childName))
        {
            openDetail = $"multi-level update cascade through child table '{childName}' on '{r.Name}' is not recorded";
            return false;
        }
        var fkCols = new ColumnDescriptor[r.Columns.Count];
        for (int k = 0; k < r.Columns.Count; k++)
        {
            ColumnDescriptor? fkCol = childTable.Columns.FirstOrDefault(c => CatalogRelationshipContext.NamesEqual(c.Name, r.Columns[k].Foreign));
            if (fkCol is null)
            {
                openDetail = $"child column '{r.Columns[k].Foreign}' not found on '{childName}'";
                return false;
            }
            if (fkCol.IsAutoNumber)
            {
                openDetail = $"update cascade into AutoNumber column '{childName}.{fkCol.Name}' is not recorded";
                return false;
            }
            bool supportedCascadeKey = (fkCol.TypeCode == NativeTypes.Long && newValues[k].Kind == NativeKind.Long)
                // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1 call 58):
                // UPDATE Currencies SET CcyCode = 'EUX' WHERE CcyCode = 'EUR' cascades TEXT(3) parent key to FxTrades.
                || (r.Columns.Count == 1 && fkCol.TypeCode == NativeTypes.Text && newValues[k].Kind == NativeKind.Text);
            if (!supportedCascadeKey)
            {
                openDetail = $"update cascade on key '{childName}.{fkCol.Name}' (type {fkCol.TypeCode}, value {newValues[k].Kind}) is not recorded";
                return false;
            }
            if (fkCol.TypeCode == NativeTypes.Text && (newValues[k].Text is not { } newText || newText.Length > fkCol.Length / 2))
            {
                openDetail = $"update cascade of TEXT value exceeding child column '{childName}.{fkCol.Name}' width ({fkCol.Length / 2} chars) is not recorded";
                return false;
            }
            if (context.HasOtherEnforcedChildRelationshipOnColumn(childName, r.Name, fkCol.Name))
            {
                openDetail = $"update cascade into shared foreign-key column '{childName}.{fkCol.Name}' is not recorded";
                return false;
            }
            if (childCtx.Semantics.Columns[fkCol.Ordinal].Rule is not null)
            {
                openDetail = $"update cascade into child table '{childName}' with validation rules is not recorded";
                return false;
            }
            if (childCtx.Semantics.Indexes.Any(ix => ix.Unique && ix.Columns.Any(c => c.Ordinal == fkCol.Ordinal)))
            {
                openDetail = $"update cascade into unique-indexed column '{childName}.{fkCol.Name}' is not recorded";
                return false;
            }
            fkCols[k] = fkCol;
        }
        if (HasCalculatedColumns(childCtx.Semantics))
        {
            openDetail = $"update cascade into child table '{childName}' with calculated column(s) is not recorded (BUG-CRB-038)";
            return false;
        }
        if (childCtx.Semantics.TableRule is not null)
        {
            openDetail = $"update cascade into child table '{childName}' with validation rules is not recorded";
            return false;
        }

        PrivateOverlay? overlay = workspace.OverlayOf(context.Cache);
        var source = new PageSource(context.Cache, overlay);
        cascades ??= [];
        Dictionary<(TableEditContext, RowId), CascadeStep>? existingSteps = null;
        if (cascades.Count > 0 || childMatches.Count > 1)
        {
            existingSteps = new Dictionary<(TableEditContext, RowId), CascadeStep>(cascades.Count + childMatches.Count, CascadeKeyComparer.Instance);
            for (int ci = 0; ci < cascades.Count; ci++)
            {
                CascadeStep s = cascades[ci];
                if (s.Kind == RowChangeKind.Modify)
                {
                    existingSteps.TryAdd((s.TargetContext, s.TargetRow), s);
                }
            }
        }
        foreach (RowId childRow in childMatches)
        {
            if (workspace.HasAcceptedChange(childCtx.Semantics, childRow))
            {
                openDetail = $"update cascade on '{r.Name}' meets child row {childRow} already changed by this Workspace (chained-key or overlapping cascade is not recorded)";
                return false;
            }
            CascadeStep? existingStep = null;
            if (existingSteps is not null)
            {
                existingSteps.TryGetValue((childCtx, childRow), out existingStep);
            }
            if (existingStep is not null)
            {
                for (int k = 0; k < fkCols.Length; k++)
                {
                    existingStep.NewValues![fkCols[k].Ordinal] = newValues[k];
                }
                continue;
            }
            using RowView? resolved = RowResolver.Resolve(source, context.Format, childRow, out TraversalFailure? resolveFailure);
            if (resolved is not { } rowView)
            {
                openDetail = $"child row {childRow} on '{childName}' could not be read: {resolveFailure?.Predicate ?? "deleted"}";
                return false;
            }
            var childValues = new NativeValue[childTable.Columns.Count];
            for (int i = 0; i < childValues.Length; i++)
            {
                childValues[i] = FieldDecoder.Read(rowView, childTable, childTable.Columns[i], source, context.Format);
                if (childValues[i].Kind == NativeKind.Failed)
                {
                    openDetail = $"child row {childRow} column '{childTable.Columns[i].Name}' could not be read: {childValues[i].Failure}";
                    return false;
                }
            }
            for (int k = 0; k < fkCols.Length; k++)
            {
                childValues[fkCols[k].Ordinal] = newValues[k];
            }
            var step = new CascadeStep(childCtx, childRow, RowChangeKind.Modify, childValues);
            cascades.Add(step);
            existingSteps?.TryAdd((childCtx, childRow), step);
        }
        return true;
    }

    private bool TryPlanDeleteCascades(
        Relationship r,
        bool isSelfRef,
        bool isTextKey,
        RowId rootSelf,
        TableEditContext childCtx,
        List<RowId> childMatches,
        TransactionCoordinator workspace,
        ref List<CascadeStep>? cascades,
        out string? openDetail)
    {
        openDetail = null;
        string childName = childCtx.Semantics.TableName;
        if (HasComplexOrAppendOnlyBacking(childCtx.Semantics))
        {
            openDetail = $"delete cascade into child table '{childName}' with complex, Attachment, or AppendOnly VersionHistory backing table(s) is not recorded; refusing before mutation to prevent orphaned backing rows/LVAL chains (BUG-CRB-038)";
            return false;
        }
        if (!workspace.InStatement)
        {
            openDetail = $"delete cascade on '{r.Name}' outside a SQL action statement (recordset Delete) is not recorded";
            return false;
        }
        if (workspace.Depth > (isTextKey ? 0 : 1))
        {
            openDetail = $"delete cascade on '{r.Name}' inside an explicit transaction (depth {workspace.Depth}) is not recorded";
            return false;
        }
        // evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1 calls 88, 108, 211):
        // 2-column LONG leaf-child DELETE CASCADE on ACCDB and Jet 4 MDB (PUniq -> CUniq2, Parent2 -> ChildCasc).
        bool isRecorded2ColLeafDelete = r.Columns.Count == 2
            && !isTextKey
            && !isSelfRef
            && !context.HasEnforcedParentRelationships(childName)
            && workspace.Depth == 0;
        if (r.Columns.Count != 1 && !isRecorded2ColLeafDelete)
        {
            openDetail = $"compound-key delete cascade on '{r.Name}' is not recorded";
            return false;
        }
        foreach (RelationshipColumn rc in r.Columns)
        {
            if (context.HasOtherEnforcedChildRelationshipOnColumn(childName, r.Name, rc.Foreign))
            {
                openDetail = $"delete cascade into shared foreign-key column '{childName}.{rc.Foreign}' is not recorded";
                return false;
            }
        }

        // Single-hop fast path when child table has no enforced parent relationships of its own.
        if (!isSelfRef && !context.HasEnforcedParentRelationships(childName))
        {
            cascades ??= [];
            var seenDeletes = new HashSet<(TableEditContext, RowId)>(cascades.Count + childMatches.Count, CascadeKeyComparer.Instance);
            for (int ci = 0; ci < cascades.Count; ci++)
            {
                CascadeStep s = cascades[ci];
                if (s.Kind == RowChangeKind.Delete)
                {
                    seenDeletes.Add((s.TargetContext, s.TargetRow));
                }
            }
            foreach (RowId childRow in childMatches)
            {
                if (workspace.HasAcceptedChange(childCtx.Semantics, childRow))
                {
                    openDetail = $"delete cascade on '{r.Name}' meets child row {childRow} already changed by this Workspace";
                    return false;
                }
                if (!seenDeletes.Add((childCtx, childRow)))
                {
                    continue;
                }
                cascades.Add(new CascadeStep(childCtx, childRow, RowChangeKind.Delete, null));
            }
            return true;
        }

        // Recursive / cyclic delete cascade BFS:
        // - evidence/r-def-cat-txn/cat-rel-self-reference-cascade (304e55f8dd.a1 #32, #40): self-referencing 1-col Long delete cascade (S -> S).
        // - evidence/r-def-cat-txn/cat-rel-cascade-cycle (58eafda6ec.a1 #49): mutual 2-table 1-col Long delete cascade cycle (A <-> B).
        // Any multi-level graph outside these two recorded shapes (e.g., 3-table chain A -> B -> C or non-cascade blocking child) stays refused by name.
        static string NormName(string n) => SchemaWriter.SafeNormalizeFormC(n).ToUpperInvariant();
        string rootNorm = NormName(tableName);
        string childNorm = NormName(childName);

        var visited = new HashSet<(string TableNorm, RowId Row)> { (rootNorm, rootSelf) };
        var queue = new Queue<(TableEditContext Ctx, RowId Row)>();
        foreach (RowId childRow in childMatches)
        {
            if (visited.Add((childNorm, childRow)))
            {
                queue.Enqueue((childCtx, childRow));
            }
        }

        var seenPlanned = new HashSet<(TableEditContext, RowId)>(CascadeKeyComparer.Instance);
        if (cascades is not null)
        {
            for (int ci = 0; ci < cascades.Count; ci++)
            {
                CascadeStep s = cascades[ci];
                if (s.Kind == RowChangeKind.Delete)
                {
                    seenPlanned.Add((s.TargetContext, s.TargetRow));
                }
            }
        }
        List<CascadeStep> planned = [];
        var source = new PageSource(context.Cache, workspace.OverlayOf(context.Cache));
        while (queue.Count > 0)
        {
            (TableEditContext curCtx, RowId curRow) = queue.Dequeue();
            string curName = curCtx.Semantics.TableName;
            if (HasComplexOrAppendOnlyBacking(curCtx.Semantics))
            {
                openDetail = $"delete cascade into table '{curName}' with complex, Attachment, or AppendOnly VersionHistory backing table(s) is not recorded; refusing before mutation to prevent orphaned backing rows/LVAL chains (BUG-CRB-038)";
                return false;
            }
            if (workspace.HasAcceptedChange(curCtx.Semantics, curRow))
            {
                openDetail = $"delete cascade on '{r.Name}' meets child row {curRow} already changed by this Workspace";
                return false;
            }
            if (seenPlanned.Add((curCtx, curRow)))
            {
                planned.Add(new CascadeStep(curCtx, curRow, RowChangeKind.Delete, null));
            }

            List<Relationship> curAsParent = [];
            foreach (Relationship candidateRel in context.Relationships)
            {
                if (CatalogRelationshipContext.NamesEqual(candidateRel.Table, curName)
                    && !CatalogRelationshipContext.IsDontEnforce(candidateRel.Attributes))
                {
                    curAsParent.Add(candidateRel);
                }
            }
            if (curAsParent.Count == 0)
            {
                continue;
            }

            TableDefinition curTable = curCtx.Semantics.Table;
            using RowView? resolved = RowResolver.Resolve(source, context.Format, curRow, out TraversalFailure? readFail);
            if (resolved is not { } curView)
            {
                openDetail = $"delete cascade on '{r.Name}' could not read row {curRow} of '{curName}': {readFail?.Predicate ?? "deleted"}";
                return false;
            }

            string expectedMutualForeign = CatalogRelationshipContext.NamesEqual(curName, tableName) ? childName : tableName;
            foreach (Relationship nextRel in curAsParent)
            {
                bool nextIsSelfRef = CatalogRelationshipContext.NamesEqual(nextRel.Table, nextRel.ForeignTable);
                bool allowedEdge = isSelfRef
                    ? nextIsSelfRef && CatalogRelationshipContext.NamesEqual(nextRel.Name, r.Name)
                    : !nextIsSelfRef && CatalogRelationshipContext.NamesEqual(nextRel.ForeignTable, expectedMutualForeign);
                if (!allowedEdge
                    || !CatalogRelationshipContext.IsAdmittedAttributes(nextRel.Attributes)
                    || (nextRel.Attributes & CatalogRelationshipContext.DbRelationDeleteCascade) == 0
                    || nextRel.Columns.Count != 1)
                {
                    openDetail = $"multi-level delete cascade through child table '{curName}' on '{nextRel.Name}' is not recorded";
                    return false;
                }
                if (context.HasOtherEnforcedChildRelationshipOnColumn(nextRel.ForeignTable, nextRel.Name, nextRel.Columns[0].Foreign))
                {
                    openDetail = $"delete cascade into shared foreign-key column '{nextRel.ForeignTable}.{nextRel.Columns[0].Foreign}' is not recorded";
                    return false;
                }
                if (!TryResolveColumns(curTable, nextRel.Columns, foreign: false, out ColumnDescriptor[]? curRefCols)
                    || !AllLongColumns(curRefCols!, out _))
                {
                    openDetail = $"delete cascade on '{nextRel.Name}' referenced column on '{curName}' is not a single LONG column";
                    return false;
                }
                NativeValue keyVal = FieldDecoder.Read(curView, curTable, curRefCols![0], source, context.Format);
                if (keyVal.Kind == NativeKind.Null)
                {
                    continue;
                }
                if (keyVal.Kind != NativeKind.Long)
                {
                    openDetail = $"delete cascade on '{nextRel.Name}' referenced key value kind {keyVal.Kind} is not LONG";
                    return false;
                }
                TableEditContext? nextCtx = context.ResolveEditContext(nextRel.ForeignTable);
                if (nextCtx is null)
                {
                    openDetail = $"child table '{nextRel.ForeignTable}' of relationship '{nextRel.Name}' could not be opened";
                    return false;
                }
                TableDefinition nextTable = nextCtx.Semantics.Table;
                string[] nextFkCols = [nextRel.Columns[0].Foreign];
                if (!TryFindIndex(nextTable, nextFkCols, preferredName: nextRel.Name, requirePrimaryKey: false, allowUniqueFallback: false, out LogicalIndex? nextIndex, out ColumnDescriptor[]? nextIndexCols)
                    || !AllLongColumns(nextIndexCols!, out _))
                {
                    openDetail = $"child table '{nextRel.ForeignTable}' has no matching LONG index for '{nextRel.Name}'";
                    return false;
                }
                if (!TryFindMatchingRows(nextTable, nextIndex!, nextIndexCols!, [keyVal], workspace, nextIsSelfRef ? curRow : null, stopAfterFirst: false, out List<RowId> nextMatches, out bool hitSelfOnly, out string? probeFail))
                {
                    openDetail = $"relationship '{nextRel.Name}' child lookup failed: {probeFail}";
                    return false;
                }
                if (hitSelfOnly)
                {
                    openDetail = $"deleting a self-referencing row referencing itself on '{nextRel.Name}' is not recorded";
                    return false;
                }
                string nextNorm = NormName(nextCtx.Semantics.TableName);
                foreach (RowId nextRow in nextMatches)
                {
                    if (visited.Add((nextNorm, nextRow)))
                    {
                        queue.Enqueue((nextCtx, nextRow));
                    }
                }
            }
        }
        cascades ??= [];
        cascades.AddRange(planned);
        return true;
    }

    /// <summary>
    /// Zero-allocation first-match FK probe (W-01/perf Wave 13C) for non-Null single/compound LONG keys, avoiding
    /// <see cref="List{T}"/>, <see cref="IndexNavigator"/>, and <see cref="IndexPages.Decode"/> on the common hit/miss
    /// path while preserving exact OwnedMap and stored-row verification and falling back to
    /// <see cref="TryFindMatchingRows"/> on any non-standard edge.
    /// </summary>
    private bool TryHasMatchingRow(
        TableDefinition targetTable,
        LogicalIndex logicalIndex,
        PhysicalIndex? directPhysical,
        ColumnDescriptor[] indexCols,
        ReadOnlySpan<NativeValue> keyValues,
        TransactionCoordinator workspace,
        RowId? excludeSelf,
        out bool hasMatch,
        out bool hitSelfOnly,
        out string? failure)
    {
        hasMatch = false;
        hitSelfOnly = false;
        failure = null;

        if (directPhysical is not null
            && directPhysical.Columns.Count == indexCols.Length
            && keyValues.Length == indexCols.Length
            && indexCols.Length is > 0 and <= 64
            && AllLongColumns(indexCols, out _)
            && AllLongValues(keyValues, out _))
        {
            Span<byte> keyBuf = stackalloc byte[indexCols.Length * 8];
            int keyLen = 0;
            bool encodedAll = true;
            for (int i = 0; i < indexCols.Length; i++)
            {
                bool asc = directPhysical.Columns[i].Ascending;
                if (IndexKeys.CodecFor(indexCols[i], out _, asc) is not { } codec
                    || EntryKeys.ValueOf(keyValues[i]) is not { } kv
                    || !IndexKeys.TryWriteField(keyBuf[keyLen..], codec, asc, kv, out int written))
                {
                    encodedAll = false;
                    break;
                }
                keyLen += written;
            }
            if (encodedAll && keyLen < IndexKeys.MaxUnshortenedKey)
            {
                PrivateOverlay? overlay = workspace.OverlayOf(context.Cache);
                var source = new PageSource(context.Cache, overlay);
                ulong extent = PageAllocator.ExtentOf(context.Cache, context.PageCount, overlay);
                if (IndexEntryInsert.TryFindFirstExactKey(source, context.Format, directPhysical, targetTable.FirstPage, keyBuf[..keyLen], excludeSelf, out bool directFound, out RowId matchRow)
                    && (!directFound || matchRow.Page != 0))
                {
                    RowLocator effectiveOwned = UsageMapRelocator.ResolveEffectiveMapLocator(targetTable, targetTable.OwnedMap, context.Cache, context.Format, overlay, edits: null);
                    if (!directFound)
                    {
                        if (effectiveOwned.Page != 0
                            && !UsageMaps.TryContainsValidatedPage(source, context.Format, effectiveOwned, extent, 0, out _, out TraversalFailure? ownedFail))
                        {
                            failure = ownedFail?.Predicate ?? $"owned map for '{logicalIndex.Name}' could not be validated";
                            return false;
                        }
                        hasMatch = false;
                        return true;
                    }
                    if (effectiveOwned.Page != 0)
                    {
                        if (!UsageMaps.TryContainsValidatedPage(source, context.Format, effectiveOwned, extent, matchRow.Page, out bool pageOwned, out TraversalFailure? pageOwnerFail))
                        {
                            failure = pageOwnerFail?.Predicate ?? $"owned map for '{logicalIndex.Name}' could not be validated";
                            return false;
                        }
                        if (!pageOwned)
                        {
                            failure = $"index '{logicalIndex.Name}' entry {matchRow} references unowned data page {matchRow.Page}";
                            return false;
                        }
                    }
                    using RowView? resolved = RowResolver.Resolve(source, context.Format, matchRow, out TraversalFailure? rowFail);
                    if (resolved is not { } rowView)
                    {
                        failure = rowFail?.Predicate ?? $"index '{logicalIndex.Name}' entry {matchRow} points to a deleted row";
                        return false;
                    }
                    for (int i = 0; i < indexCols.Length; i++)
                    {
                        NativeValue storedVal = FieldDecoder.Read(rowView, targetTable, indexCols[i], source, context.Format);
                        if (storedVal.Kind == NativeKind.Failed)
                        {
                            failure = $"column '{indexCols[i].Name}' could not be read during index verification: {storedVal.Failure}";
                            return false;
                        }
                        if (!NativeValue.SameStored(storedVal, keyValues[i]))
                        {
                            failure = $"index '{logicalIndex.Name}' entry {matchRow} disagrees with stored column '{indexCols[i].Name}'";
                            return false;
                        }
                    }
                    hasMatch = true;
                    return true;
                }
            }
        }

        if (!TryFindMatchingRows(targetTable, logicalIndex, indexCols, keyValues, workspace, excludeSelf, stopAfterFirst: true, out List<RowId> matches, out hitSelfOnly, out failure))
        {
            return false;
        }
        hasMatch = matches.Count > 0;
        return true;
    }

    /// <summary>
    /// Probe <paramref name="logicalIndex"/> on <paramref name="targetTable"/> through the one ISAM <see cref="TableCursor.Seek"/>
    /// path (the same key encoder as <see cref="StoredUniqueProbe"/>), reading through the Workspace's private overlay.
    /// </summary>
    private bool TryFindMatchingRows(
        TableDefinition targetTable,
        LogicalIndex logicalIndex,
        ColumnDescriptor[] indexCols,
        ReadOnlySpan<NativeValue> keyValues,
        TransactionCoordinator workspace,
        RowId? excludeSelf,
        bool stopAfterFirst,
        out List<RowId> matches,
        out bool hitSelfOnly,
        out string? failure)
    {
        matches = [];
        hitSelfOnly = false;
        failure = null;

        PrivateOverlay? overlay = workspace.OverlayOf(context.Cache);
        var source = new PageSource(context.Cache, overlay);
        ulong extent = PageAllocator.ExtentOf(context.Cache, context.PageCount, overlay);

        // Direct IndexNavigator O(log N) fast-path for non-Null single/compound LONG keys (CAT-05 / ISAM-07):
        // avoids TableCursor.Open (UsageMaps.Pages list allocation), ScanNavigator, RowBinding, and PositionState,
        // while preserving full OwnedMap validation (M2), cycle-bounded leaf walk (M3 / T-IDX-24), and stored-row
        // key + page-ownership verification on every admitted match (B2).
        PhysicalIndex? directPhysical = targetTable.PhysicalOf(logicalIndex);
        if (directPhysical is not null
            && directPhysical.Columns.Count == indexCols.Length
            && keyValues.Length == indexCols.Length
            && indexCols.Length is > 0 and <= 64
            && AllLongColumns(indexCols, out _)
            && AllLongValues(keyValues, out _))
        {
            Span<byte> keyBuf = stackalloc byte[indexCols.Length * 8];
            int keyLen = 0;
            bool encodedAll = true;
            for (int i = 0; i < indexCols.Length; i++)
            {
                bool asc = directPhysical.Columns[i].Ascending;
                if (IndexKeys.CodecFor(indexCols[i], out _, asc) is not { } codec
                    || EntryKeys.ValueOf(keyValues[i]) is not { } kv
                    || !IndexKeys.TryWriteField(keyBuf[keyLen..], codec, asc, kv, out int written))
                {
                    encodedAll = false;
                    break;
                }
                keyLen += written;
            }
            if (encodedAll && keyLen < IndexKeys.MaxUnshortenedKey)
            {
                ReadOnlySpan<byte> targetKey = keyBuf[..keyLen];
                var nav = new IndexNavigator(source, context.Format, directPhysical, targetTable.FirstPage);
                if (!nav.TryCollectPrefix(targetKey, matches, exactKey: true, excludeSelf: excludeSelf, stopAfterFirst: stopAfterFirst, out bool directHitSelf))
                {
                    failure = nav.LastFailure?.Predicate ?? $"index '{logicalIndex.Name}' traversal failed";
                    return false;
                }
                RowLocator effectiveOwned = UsageMapRelocator.ResolveEffectiveMapLocator(targetTable, targetTable.OwnedMap, context.Cache, context.Format, overlay, edits: null);
                if (matches.Count == 0)
                {
                    if (effectiveOwned.Page != 0
                        && !UsageMaps.TryContainsValidatedPage(source, context.Format, effectiveOwned, extent, 0, out _, out TraversalFailure? ownedFail))
                    {
                        failure = ownedFail?.Predicate ?? $"owned map for '{logicalIndex.Name}' could not be validated";
                        return false;
                    }
                }
                else
                {
                    uint lastVerifiedOwnedPage = 0;
                    for (int m = 0; m < matches.Count; m++)
                    {
                        RowId matchRow = matches[m];
                        if (effectiveOwned.Page != 0 && matchRow.Page != lastVerifiedOwnedPage)
                        {
                            if (!UsageMaps.TryContainsValidatedPage(source, context.Format, effectiveOwned, extent, matchRow.Page, out bool pageOwned, out TraversalFailure? pageOwnerFail))
                            {
                                failure = pageOwnerFail?.Predicate ?? $"owned map for '{logicalIndex.Name}' could not be validated";
                                return false;
                            }
                            if (!pageOwned)
                            {
                                failure = $"index '{logicalIndex.Name}' entry {matchRow} references unowned data page {matchRow.Page}";
                                return false;
                            }
                            lastVerifiedOwnedPage = matchRow.Page;
                        }
                        using RowView? resolved = RowResolver.Resolve(source, context.Format, matchRow, out TraversalFailure? rowFail);
                        if (resolved is not { } rowView)
                        {
                            failure = rowFail?.Predicate ?? $"index '{logicalIndex.Name}' entry {matchRow} points to a deleted row";
                            return false;
                        }
                        for (int i = 0; i < indexCols.Length; i++)
                        {
                            NativeValue storedVal = FieldDecoder.Read(rowView, targetTable, indexCols[i], source, context.Format);
                            if (storedVal.Kind == NativeKind.Failed)
                            {
                                failure = $"column '{indexCols[i].Name}' could not be read during index verification: {storedVal.Failure}";
                                return false;
                            }
                            if (!NativeValue.SameStored(storedVal, keyValues[i]))
                            {
                                failure = $"index '{logicalIndex.Name}' entry {matchRow} disagrees with stored column '{indexCols[i].Name}'";
                                return false;
                            }
                        }
                    }
                }
                hitSelfOnly = matches.Count == 0 && directHitSelf;
                return true;
            }
        }

        var keys = new SeekKey[keyValues.Length];
        for (int i = 0; i < keyValues.Length; i++)
        {
            if (EntryKeys.ValueOf(keyValues[i]) is not { } kv)
            {
                failure = $"key value kind {keyValues[i].Kind} cannot be encoded";
                return false;
            }
            keys[i] = new SeekKey(kv);
        }
        using TableCursor? cursor = TableCursor.Open(source, context.Format, targetTable, extent, 0, out TraversalFailure? openFailure);
        if (cursor is null)
        {
            failure = openFailure?.Predicate ?? "cursor could not be opened";
            return false;
        }
        IndexRefusal setIdx = cursor.SetIndex(logicalIndex.Name);
        if (setIdx != IndexRefusal.None)
        {
            failure = $"SetIndex '{logicalIndex.Name}' refused ({setIdx})";
            return false;
        }
        IndexRefusal seek = cursor.Seek(SeekOperator.Equal, keys, out bool found);
        if (seek != IndexRefusal.None)
        {
            failure = $"Seek on '{logicalIndex.Name}' refused ({seek})";
            return false;
        }
        if (!found)
        {
            return true;
        }

        PhysicalIndex? physicalIndex = targetTable.PhysicalOf(logicalIndex);
        bool useEncodedKeyCompare = indexCols.Any(static c => c.TypeCode == NativeTypes.Text);
        byte[]? targetKeyBytes = null;
        if (useEncodedKeyCompare)
        {
            if (physicalIndex is null)
            {
                failure = $"physical index for '{logicalIndex.Name}' not found";
                return false;
            }
            targetKeyBytes = IndexEntryInsert.EncodeKey(indexCols, physicalIndex.Columns, keyValues.ToArray(), out string? targetKeyFail, valuesByColumnOrdinal: false);
            if (targetKeyBytes is null)
            {
                failure = $"key encoding for '{logicalIndex.Name}' failed: {targetKeyFail}";
                return false;
            }
        }

        bool hitSelf = false;
        bool first = true;
        NativeValue[]? rowKeyValues = useEncodedKeyCompare ? new NativeValue[indexCols.Length] : null;
        while (!cursor.Eof)
        {
            if (!first)
            {
                bool same = true;
                for (int i = 0; i < indexCols.Length; i++)
                {
                    FieldResult read = cursor.Read(indexCols[i]);
                    if (!read.Succeeded)
                    {
                        failure = $"column '{indexCols[i].Name}' could not be read during index walk: {read.Detail}";
                        return false;
                    }
                    if (useEncodedKeyCompare)
                    {
                        rowKeyValues![i] = read.Value;
                    }
                    else if (!NativeValue.SameStored(read.Value, keyValues[i]))
                    {
                        same = false;
                        break;
                    }
                }
                if (same && useEncodedKeyCompare)
                {
                    byte[]? rowKeyBytes = IndexEntryInsert.EncodeKey(indexCols, physicalIndex!.Columns, rowKeyValues!, out string? rowKeyFail, valuesByColumnOrdinal: false);
                    if (rowKeyBytes is null)
                    {
                        failure = $"key encoding during index walk of '{logicalIndex.Name}' failed: {rowKeyFail}";
                        return false;
                    }
                    same = rowKeyBytes.AsSpan().SequenceEqual(targetKeyBytes);
                }
                if (!same)
                {
                    break;
                }
            }
            first = false;

            if (cursor.CurrentRow is not { } row)
            {
                failure = "cursor had no current row after Seek";
                return false;
            }
            if (excludeSelf is { } selfRow && row == selfRow)
            {
                hitSelf = true;
            }
            else
            {
                matches.Add(row);
                if (stopAfterFirst)
                {
                    break;
                }
            }

            MoveOutcome moved = cursor.MoveNext();
            if (moved is not MoveOutcome.Moved and not MoveOutcome.ReachedBoundary)
            {
                failure = cursor.LastTraversalFailure?.Predicate ?? $"MoveNext failed ({moved})";
                return false;
            }
        }

        hitSelfOnly = matches.Count == 0 && hitSelf;
        return true;
    }

    private bool TryFindIndex(
        TableDefinition targetTable,
        IReadOnlyList<string> colNames,
        string? preferredName,
        bool requirePrimaryKey,
        bool allowUniqueFallback,
        out LogicalIndex? matched,
        out ColumnDescriptor[]? indexCols)
    {
        matched = null;
        indexCols = null;
        IndexDescriptorRules rules = context.Format.IndexDescriptor;

        if (!requirePrimaryKey
            && preferredName is not null
            && targetTable.FindIndex(preferredName) is { } prefLogical
            && targetTable.PhysicalOf(prefLogical) is { } prefPhysical
            && TryMatchColumnsExact(targetTable, prefPhysical, colNames, out indexCols))
        {
            matched = prefLogical;
            return true;
        }

        LogicalIndex? fallbackUnique = null;
        ColumnDescriptor[]? fallbackUniqueCols = null;
        foreach (LogicalIndex logical in targetTable.LogicalIndexes)
        {
            bool isPk = logical.IndexType == rules.PrimaryKeyType;
            if (requirePrimaryKey && !isPk && !(allowUniqueFallback && logical.IndexType == 0))
            {
                continue;
            }
            if (targetTable.PhysicalOf(logical) is not { } physical)
            {
                continue;
            }
            if (requirePrimaryKey && !isPk && (physical.Flags & rules.UniqueFlag) == 0)
            {
                continue;
            }
            if (TryMatchColumnsExact(targetTable, physical, colNames, out ColumnDescriptor[]? cols))
            {
                if (!requirePrimaryKey || isPk)
                {
                    matched = logical;
                    indexCols = cols;
                    return true;
                }
                fallbackUnique ??= logical;
                fallbackUniqueCols ??= cols;
            }
        }
        if (fallbackUnique is not null)
        {
            matched = fallbackUnique;
            indexCols = fallbackUniqueCols;
            return true;
        }
        return false;
    }

    private static bool TryMatchColumnsExact(
        TableDefinition targetTable,
        PhysicalIndex physical,
        IReadOnlyList<string> colNames,
        out ColumnDescriptor[]? indexCols)
    {
        indexCols = null;
        if (physical.Columns.Count != colNames.Count)
        {
            return false;
        }
        var cols = new ColumnDescriptor[colNames.Count];
        for (int i = 0; i < physical.Columns.Count; i++)
        {
            ColumnDescriptor? col = targetTable.Columns.FirstOrDefault(c => c.PhysicalNumber == physical.Columns[i].PhysicalNumber);
            if (col is null || !CatalogRelationshipContext.NamesEqual(col.Name, colNames[i]))
            {
                return false;
            }
            cols[i] = col;
        }
        indexCols = cols;
        return true;
    }

    private static bool TryResolveColumns(TableDefinition tbl, IReadOnlyList<RelationshipColumn> cols, bool foreign, out ColumnDescriptor[]? resolved)
    {
        var list = new ColumnDescriptor[cols.Count];
        for (int i = 0; i < cols.Count; i++)
        {
            string colName = foreign ? cols[i].Foreign : cols[i].Referenced;
            ColumnDescriptor? col = tbl.Columns.FirstOrDefault(c => CatalogRelationshipContext.NamesEqual(c.Name, colName));
            if (col is null)
            {
                resolved = null;
                return false;
            }
            list[i] = col;
        }
        resolved = list;
        return true;
    }

    private static bool AllLongColumns(ColumnDescriptor[] cols, out ColumnDescriptor? nonLong)
    {
        for (int i = 0; i < cols.Length; i++)
        {
            if (cols[i].TypeCode != NativeTypes.Long)
            {
                nonLong = cols[i];
                return false;
            }
        }
        nonLong = null;
        return true;
    }

    private static bool AllLongValues(ReadOnlySpan<NativeValue> values, out NativeKind badKind)
    {
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i].Kind != NativeKind.Long)
            {
                badKind = values[i].Kind;
                return false;
            }
        }
        badKind = NativeKind.Null;
        return true;
    }

    private static bool AnyChanged(ColumnDescriptor[] cols, ReadOnlySpan<NativeValue> candidate, ReadOnlySpan<NativeValue> originals)
    {
        for (int i = 0; i < cols.Length; i++)
        {
            int ord = cols[i].Ordinal;
            if (!NativeValue.SameStored(candidate[ord], originals[ord]))
            {
                return true;
            }
        }
        return false;
    }

    private static void AddDistinct(List<string> list, string name)
    {
        if (!list.Any(existing => CatalogRelationshipContext.NamesEqual(existing, name)))
        {
            list.Add(name);
        }
    }

    private static void AddDistinctChildFailure(List<ChildFailure> list, Relationship relation, bool isPartialNull)
    {
        if (!list.Any(existing => CatalogRelationshipContext.NamesEqual(existing.ParentTable, relation.Table)))
        {
            list.Add(new ChildFailure(relation.Table, relation, isPartialNull));
        }
    }

    private static RelationshipOutcome CombineOutcome(
        List<ChildFailure> childFailures,
        List<string> parentFailures,
        List<string> cascadingTables,
        string? openDetail,
        List<CascadeStep>? cascades,
        bool isDelete = false,
        bool isEdit = false,
        bool inStatement = false,
        int totalChildFailureRelations = 0,
        bool anyNonLongChildFailure = false,
        bool anyNonLongParentFailure = false)
    {
        if (childFailures.Count > 0 && parentFailures.Count > 0)
        {
            return RelationshipOutcome.AmbiguousOrder($"both child (3201: {string.Join(", ", childFailures.Select(static f => f.ParentTable))}) and parent (3200: {string.Join(", ", parentFailures)}) referential checks failed on the same row");
        }
        if (childFailures.Count > 1)
        {
            // R-CAT-1 CAT-D (evidence/r-q-cat-txn-lock/cat-d-two-relations-shared-fk-columns 9659b7f177.a1 call 78):
            // on SQL INSERT (InStatement) into a child table with exactly two failing enforced single-column LONG
            // relations (Attributes == 0, non-self-ref) sharing the same FK column where both miss their parent PK and
            // MSysRelationships encounter order agrees with relation-name and parent-table-name order, ACE reports 3201
            // naming the first parent table. Every other multi-FK conflict (distinct FK columns, UPDATE, recordset
            // AddNew, order disagreement, partial-Null, 3+ failing relations, non-LONG) stays refused.
            bool isRecordedSharedFkInsertOrder = !isEdit
                && !isDelete
                && inStatement
                && !anyNonLongChildFailure
                && childFailures.Count == 2
                && totalChildFailureRelations == 2
                && !childFailures[0].IsPartialNull
                && !childFailures[1].IsPartialNull
                && childFailures[0].Relation.Attributes == 0
                && childFailures[1].Relation.Attributes == 0
                && childFailures[0].Relation.Columns.Count == 1
                && childFailures[1].Relation.Columns.Count == 1
                && !CatalogRelationshipContext.NamesEqual(childFailures[0].Relation.Table, childFailures[0].Relation.ForeignTable)
                && !CatalogRelationshipContext.NamesEqual(childFailures[1].Relation.Table, childFailures[1].Relation.ForeignTable)
                && CatalogRelationshipContext.NamesEqual(childFailures[0].Relation.Columns[0].Foreign, childFailures[1].Relation.Columns[0].Foreign)
                && StringComparer.OrdinalIgnoreCase.Compare(childFailures[0].Relation.Name, childFailures[1].Relation.Name) <= 0
                && StringComparer.OrdinalIgnoreCase.Compare(childFailures[0].ParentTable, childFailures[1].ParentTable) <= 0;
            if (!isRecordedSharedFkInsertOrder)
            {
                return RelationshipOutcome.AmbiguousOrder($"multiple enforced relationships failed 3201 ({string.Join(", ", childFailures.Select(static f => f.ParentTable))}): reporting order is open (qualified.md CAT-D Open)");
            }
        }
        if ((!isDelete || anyNonLongParentFailure) && parentFailures.Count > 1)
        {
            return RelationshipOutcome.AmbiguousOrder($"multiple enforced relationships failed 3200 ({string.Join(", ", parentFailures)}): reporting order is open");
        }
        if (parentFailures.Count > 0 && cascadingTables.Count > 0)
        {
            return RelationshipOutcome.NotModelled($"a parent mutation with both a blocking child ({string.Join(", ", parentFailures)}) and a cascading child ({string.Join(", ", cascadingTables)}) on the same row is not recorded");
        }
        if (cascadingTables.Count > 1)
        {
            return RelationshipOutcome.NotModelled($"a single parent mutation cascading across multiple relationships ({string.Join(", ", cascadingTables)}) is not recorded");
        }
        if (openDetail is not null)
        {
            return RelationshipOutcome.NotModelled(openDetail);
        }
        if (childFailures.Count >= 1)
        {
            return RelationshipOutcome.MissingParent(childFailures[0].ParentTable);
        }
        if (parentFailures.Count >= 1)
        {
            // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 146-150):
            // parent DELETE failing 2+ enforced FKs reports the first failing FK (3200) in MSysRelationships creation order.
            return RelationshipOutcome.HasChildren(parentFailures[0]);
        }
        return RelationshipOutcome.Admit(cascades is { Count: > 0 } ? cascades : null);
    }

    private static bool IsSupportedRelationKeyColumns(ColumnDescriptor[] cols, out ColumnDescriptor? unsupported)
    {
        if (cols.Length == 1 && cols[0].TypeCode == NativeTypes.Text)
        {
            // evidence/r-q81-ready-gate/alter-table-add-fk-text-column-accdb (032a4b69bb.a1 calls 53-65):
            // single-column TEXT FK enforcement (3201, 3200, UPDATE/DELETE CASCADE).
            unsupported = null;
            return true;
        }
        return AllLongColumns(cols, out unsupported);
    }

    private static bool IsSupportedRelationKeyValues(ColumnDescriptor[] cols, ReadOnlySpan<NativeValue> values, out NativeKind badKind)
    {
        if (cols.Length == 1 && cols[0].TypeCode == NativeTypes.Text)
        {
            if (values[0].Kind == NativeKind.Text)
            {
                badKind = NativeKind.Null;
                return true;
            }
            badKind = values[0].Kind;
            return false;
        }
        return AllLongValues(values, out badKind);
    }

    private static bool IsTextRelation(ColumnDescriptor[] cols) => cols.Length == 1 && cols[0].TypeCode == NativeTypes.Text;

    private sealed class CascadeKeyComparer : IEqualityComparer<(TableEditContext Ctx, RowId Row)>
    {
        public static readonly CascadeKeyComparer Instance = new();

        public bool Equals((TableEditContext Ctx, RowId Row) x, (TableEditContext Ctx, RowId Row) y) =>
            ReferenceEquals(x.Ctx, y.Ctx) && x.Row == y.Row;

        public int GetHashCode((TableEditContext Ctx, RowId Row) obj) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Ctx), obj.Row);
    }
}
