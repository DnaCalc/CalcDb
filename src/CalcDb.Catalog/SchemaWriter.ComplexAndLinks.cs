using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;

namespace CalcDb.Catalog;

public sealed partial class SchemaWriter
{
    private const short AttachedTableObjectType = 6;
    // evidence/r-enc-link/create-linked (92c44b92f7.a1 output 71871f1208ea page 17: LK = 0x00200000, LKP = 0x20200000),
    // evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb (f814d88706.a1 page 17: LK1/LK2/refresh = 0x00200000),
    // evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages (0509ce8de5.a1 page 17: LKP before=0x20200000, refresh=0x00200000, attr0=0x00000000).
    private const int AttachedTableFlags = 0x00200000;
    private const int AttachedSavePwdFlags = 0x20000000;
    private const int LinkedClearSavePwdFlag = AttachedTableFlags;
    private const int HiddenComplexTableFlags = CatalogObjectClassifier.HiddenComplexTableFlags;
    private const int VersionHistoryComplexTypeFlags = CatalogObjectClassifier.VersionHistoryComplexTypeFlags;
    // R-COMPLEX-1 (evidence/r-cplx-rebuild/create-cx-types MByte, create-cx-attach T, create-cx-mv-text T,
    // evidence/r-fix-cat-txn/create-cx-types-accdb MByte..MText, create-cx-history-accdb T,
    // evidence/r-q2-ado-misc/create-cx T, evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb pg1->pg2..pg4,
    // evidence/r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb pgc0->pgc1, pgh0->pgh1->pgh2,
    // evidence/r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb pgcx0->pgcx1, pgh0->pgh1):
    // ACE 16 sets bit 0x00040000 on the host table's MSysObjects.Flags while it carries any 0x12 complex or
    // VersionHistory column, and clears bit 0x00040000 when the sole VersionHistory column is torn down.
    private const int ComplexHostTableFlag = 0x00040000;
    private const int ComplexTypeByteObjectId = 23;
    private const int ComplexTypeShortObjectId = 25;
    private const int ComplexTypeLongObjectId = 27;
    private const int ComplexTypeSingleObjectId = 29;
    private const int ComplexTypeDoubleObjectId = 31;
    private const int ComplexTypeGuidObjectId = 33;
    private const int ComplexTypeDecimalObjectId = 35;
    private const int ComplexTypeTextObjectId = 37;
    private const int ComplexTypeAttachmentObjectId = 39;
    private const byte ComplexColumnFlags = 0x07;
    private const byte ComplexHiddenExtendedFlags = 0x20;
    private const byte FlatFkScalarColumnFlags = 0x06;
    private const byte FlatSecondaryIndexFlags = 0x88;

    // R-COMPLEX-1 (evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr 354891b4ce.a1
    // pages 42/59/61, evidence/r-fix-cat-txn/create-cx-history-accdb f1375ec3f6.a1, and
    // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb pages 59/61):
    // ACE 16 emits fixed VersionHistory and Modified GUIDs (with exact lowercase '4c59' in Modified_*),
    // while randomizing only MSysComplexTypeVH_<32hex>, f_<32hex>_VersionHistory_*, and the host index suffix.
    private const string AceVersionHistoryGuid36 = "F5F8918F-0A3F-4DA9-AE71-184EE5012880";
    private const string AceVersionHistoryModifiedGuid36 = "F9B5E312-4155-4c59-9AAE-391C1B295827";
    private static readonly Guid AceVersionHistoryModifiedGuid = Guid.Parse(AceVersionHistoryModifiedGuid36);

    private static readonly StoredProperty DaoAppendOnlyTrue = new("AppendOnly", 0x01, NativeTypes.Boolean, [0x01, 0x00, 0x00, 0x00]);
    private static readonly StoredProperty DaoAppendOnlyFalse = new("AppendOnly", 0x01, NativeTypes.Boolean, [0x00, 0x00, 0x00, 0x00]);

    /// <summary>
    /// Append an Access attached/linked table (<c>dbAttachedTable = 6</c>, <c>Database = fullPath</c>,
    /// <c>ForeignName = sourceTable</c>, <c>Connect = NULL</c>) to <c>MSysObjects</c> and <c>MSysACEs</c>
    /// (evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb).
    /// </summary>
    public SchemaOutcome CreateLinkedTable(
        TransactionCoordinator workspace,
        CreateLinkedTableRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: false) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDefs.Append for a linked table inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"CreateLinkedTable on {request.Route} route is not recorded"), default, _pageCount);
        }
        if (request.Connect is not null && !IsRecordedAccessLinkedConnect(request.Connect, request.SavePassword))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CreateLinkedTable with non-Access MSysObjects.Connect (e.g. ODBC) is not recorded"), default, _pageCount);
        }
        if (!IsValidName(request.Name))
        {
            return new SchemaOutcome(new SchemaRefusal(3125, null), default, _pageCount);
        }
        if (FindTablesContainerEntry(request.Name) is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(3010, null), default, _pageCount);
        }
        if (string.IsNullOrWhiteSpace(request.ForeignName) || string.IsNullOrWhiteSpace(request.DatabasePath))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "CreateLinkedTable requires non-empty ForeignName and DatabasePath"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "CreateLinkedTable while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "CreateLinkedTable while deferred Delete counts are pending is not recorded"), _pageCount);
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return new SchemaOutcome(new SchemaRefusal(null, acesFailure), default, _pageCount);
        }
        if (AllocateNextNegativeObjectId() is not { } linkId)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "no negative Int32 MSysObjects.Id remains available for a linked table"), default, _pageCount);
        }

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileCreateLinkedTable(p, aces, linkId, request.Name, request.ForeignName, request.DatabasePath, request.Connect, request.SavePassword, dateCreateBits, dateUpdateBits, sessionReserved, out extent));
        return new SchemaOutcome(null, accepted, extent, PublishedAny: Published(accepted));
    }

    /// <summary>
    /// Refresh an existing Access attached/linked table (<c>TableDef.RefreshLink</c>), writing a new
    /// <c>MSysObjects</c> (<c>Id = next free negative Int32</c>) + 2 <c>MSysACEs</c> rows with the updated
    /// <c>Database</c> path and deleting the prior rows (evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb).
    /// </summary>
    public SchemaOutcome RefreshLink(
        TransactionCoordinator workspace,
        RefreshLinkedTableRequest request,
        ulong dateCreateBits,
        ulong dateUpdateBits)
    {
        if (FileRefusal(allowJet4Mdb: false) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DAO TableDef.RefreshLink inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (request.Route != SchemaRoute.Dao)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"RefreshLink on {request.Route} route is not recorded"), default, _pageCount);
        }
        if (request.Connect is not null && !IsRecordedAccessLinkedConnect(request.Connect, request.SavePassword))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RefreshLink with non-Access MSysObjects.Connect (e.g. ODBC) is not recorded"), default, _pageCount);
        }
        if (string.IsNullOrWhiteSpace(request.DatabasePath))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "RefreshLink requires a non-empty DatabasePath"), default, _pageCount);
        }
        if (FindTable(request.Table) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(3265, null), default, _pageCount);
        }
        if (entry.Type != AttachedTableObjectType)
        {
            // evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb (call 79 loc.RefreshLink):
            // calling RefreshLink on a local table fails 3219 (Invalid operation).
            return new SchemaOutcome(new SchemaRefusal(3219, null), default, _pageCount);
        }
        if (string.IsNullOrWhiteSpace(entry.ForeignName))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"linked table '{entry.Name}' has no ForeignName in MSysObjects"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RefreshLink while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "RefreshLink while deferred Delete counts are pending is not recorded"), _pageCount);
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return new SchemaOutcome(new SchemaRefusal(null, acesFailure), default, _pageCount);
        }
        if (AllocateNextNegativeObjectId() is not { } newLinkId)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "no negative Int32 MSysObjects.Id remains available for RefreshLink"), default, _pageCount);
        }

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        ulong extent = _pageCount;
        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileRefreshLinkedTable(p, aces, entry, newLinkId, request.DatabasePath, request.Connect, request.SavePassword, dateCreateBits, dateUpdateBits, sessionReserved, out extent));
        return new SchemaOutcome(null, accepted, extent, PublishedAny: Published(accepted));
    }

    private SchemaOutcome DropLinkedTable(
        TransactionCoordinator workspace,
        CatalogEntry entry,
        DropTableRequest request,
        bool isJet4Mdb)
    {
        if (isJet4Mdb)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DROP/Delete of a linked table in Jet 4 MDB is not recorded"), default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "DROP/Delete of a linked table inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (request.Route is not (SchemaRoute.Dao or SchemaRoute.Sql))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"Delete of linked table '{entry.Name}' on {request.Route} route is not recorded"), default, _pageCount);
        }
        if (workspace.IsExclusiveSession(_cache))
        {
            return new SchemaOutcome(new SchemaRefusal(null, "Delete of a linked table in an exclusive session is not recorded"), default, _pageCount);
        }
        if (RelationshipCatalog.Read(_cache, _d, _catalog, _pageCount, out string? relReadFailure, _overlay) is { } existingRels)
        {
            foreach (Relationship rel in existingRels)
            {
                if (CatalogRelationshipContext.NamesEqual(rel.Table, entry.Name)
                    || CatalogRelationshipContext.NamesEqual(rel.ForeignTable, entry.Name))
                {
                    return new SchemaOutcome(new SchemaRefusal(null, $"Delete of linked table '{entry.Name}', which participates in relationship '{rel.Name}', is not recorded"), default, _pageCount);
                }
            }
        }
        else
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"Delete of linked table '{entry.Name}': MSysRelationships could not be read: {relReadFailure}"), default, _pageCount);
        }
        if (SystemTable("MSysACEs", out string? acesFailure) is not { } aces)
        {
            return new SchemaOutcome(new SchemaRefusal(null, acesFailure), default, _pageCount);
        }

        AcceptOutcome accepted = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileDropLinkedTable(p, entry, aces));
        return new SchemaOutcome(null, accepted, _pageCount, PublishedAny: Published(accepted));
    }

    private int? AllocateNextNegativeObjectId()
    {
        HashSet<int> usedIds = [.. _catalog.Entries.Select(e => e.Id)];
        int id = int.MinValue;
        while (usedIds.Contains(id))
        {
            if (id == -1)
            {
                return null;
            }
            id++;
        }
        return id;
    }

    private static bool IsRecordedAccessLinkedConnect(string connect, bool savePassword) =>
        savePassword && connect.StartsWith("MS Access;PWD=", StringComparison.OrdinalIgnoreCase);

    private CompiledChange CompileCreateLinkedTable(
        FileParticipant p,
        TableDefinition aces,
        int linkId,
        string name,
        string foreignName,
        string databasePath,
        string? connect,
        bool savePassword,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);
        if (!InsertLinkedObjectAndAces(work, allocator, aces, keystream, linkId, _catalog.TablesContainer!.Value, name, foreignName, databasePath, connect, savePassword, dateCreateBits, dateUpdateBits))
        {
            return work.NotWritten();
        }
        return BuildCompiledChange(work, p, allocator, releasedAtClose: null, reservedExtentPages: null, out extent, usePageCountFloorForBaseExtent: false);
    }

    private CompiledChange CompileRefreshLinkedTable(
        FileParticipant p,
        TableDefinition aces,
        CatalogEntry entry,
        int newLinkId,
        string newDatabasePath,
        string? connect,
        bool savePassword,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);
        List<uint> releasedAtClose = [];
        List<LockResource> extraFootprint = [];
        // R-LINK-1 (evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages 0509ce8de5.a1;
        // evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb f814d88706.a1 after-refresh-lk1):
        // RefreshLink deletes the old MSysObjects row (clearing any chained Lv OLE pages from MSysObjects.Lv's owned
        // map immediately and releasing them in page 1 at Database.Close) and writes MSysObjects.Flags = 0x00200000
        // (AttachedTableFlags, without the 0x20000000 create-time SavePWD bit).
        if (!DeleteLinkedObjectAndAces(work, p, aces, entry, releasedAtClose, allowChainedCatalogOleReleaseAtClose: true, extraFootprint: extraFootprint))
        {
            return work.NotWritten();
        }
        if (!InsertLinkedObjectAndAces(work, allocator, aces, keystream, newLinkId, entry.ParentId, entry.Name, entry.ForeignName!, newDatabasePath, connect, savePassword, dateCreateBits, dateUpdateBits, savePasswordFlags: 0))
        {
            return work.NotWritten();
        }
        CompiledChange compiled = BuildCompiledChange(work, p, allocator, releasedAtClose, reservedExtentPages: null, out extent, usePageCountFloorForBaseExtent: false);
        return compiled.Change is { } phys && extraFootprint.Count > 0
            ? new CompiledChange(phys.WithExtraFootprint(extraFootprint), compiled.NotWritten, compiled.Error)
            : compiled;
    }

    private CompiledChange CompileDropLinkedTable(FileParticipant p, CatalogEntry entry, TableDefinition aces)
    {
        var work = new Work(p);
        List<uint> releasedAtClose = [];
        if (!DeleteLinkedObjectAndAces(work, p, aces, entry, releasedAtClose, allowChainedCatalogOleReleaseAtClose: false))
        {
            return work.NotWritten();
        }
        return work.Change(_cache, releasedAtClose);
    }

    private bool DeleteLinkedObjectAndAces(
        Work work,
        FileParticipant participant,
        TableDefinition aces,
        CatalogEntry entry,
        List<uint> releasedAtClose,
        bool allowChainedCatalogOleReleaseAtClose,
        List<LockResource>? extraFootprint = null)
    {
        IReadOnlyList<SystemRow>? aceRows = SystemTables.Read(_cache, _d, _catalog, _pageCount, "MSysACEs", [("ObjectId", NativeTypes.Long)], out string? readFailure, _overlay);
        if (aceRows is null)
        {
            work.Fail("MSysACEs: " + readFailure);
            return false;
        }
        if (allowChainedCatalogOleReleaseAtClose)
        {
            using MutationSemantics objSemantics = MutationSemantics.Compile(_catalog.ObjectTable.FirstPage.ToString(), _catalog.ObjectTable, null, NoRules.Instance, _d.IndexDescriptor);
            CompiledChange compiled = Writer(_catalog.ObjectTable).CompileDelete(
                objSemantics,
                entry.Root,
                participant.Overlay,
                catalogDelete: true,
                allowChainedCatalogOleReleaseAtClose: true);
            if (compiled.Change is not { } change)
            {
                work.Fail($"row {entry.Root} of TableDef {_catalog.ObjectTable.FirstPage}: {compiled.NotWritten}");
                return false;
            }
            foreach (PageEdit e in change.Edits)
            {
                if (!work.Apply(e))
                {
                    return false;
                }
            }
            if (extraFootprint is not null && change.Footprint.Count > 0)
            {
                extraFootprint.AddRange(change.Footprint);
            }
            if (change.ReleasedAtClose.Count > 0)
            {
                releasedAtClose.AddRange(change.ReleasedAtClose);
            }
        }
        else if (!work.Delete(this, _catalog.ObjectTable, entry.Root, catalogDelete: true, releasedAtClose: releasedAtClose))
        {
            return false;
        }
        foreach (SystemRow ace in aceRows.Where(r => r[0].Kind == NativeKind.Long && r[0].Integer == entry.Id))
        {
            if (!work.Delete(this, aces, ace.Root, releasedAtClose: releasedAtClose))
            {
                return false;
            }
        }
        return true;
    }

    private bool InsertLinkedObjectAndAces(
        Work work,
        PageAllocator allocator,
        TableDefinition aces,
        byte[] keystream,
        int linkId,
        int parentId,
        string name,
        string foreignName,
        string databasePath,
        string? connect,
        bool savePassword,
        ulong dateCreateBits,
        ulong dateUpdateBits,
        int savePasswordFlags = AttachedSavePwdFlags)
    {
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] row = new NativeValue[objects.Columns.Count];
        Array.Fill(row, NativeValue.Null);
        Set(objects, row, "Id", Long(linkId));
        Set(objects, row, "ParentId", Long(parentId));
        Set(objects, row, "Name", new NativeValue(NativeKind.Text) { Text = name });
        Set(objects, row, "Type", new NativeValue(NativeKind.Integer) { Integer = AttachedTableObjectType });
        // evidence/r-enc-link/create-linked (92c44b92f7.a1 output 71871f1208ea page 17): CreateLinkedTable writes
        // 0x00200000 for plain LK and 0x20200000 (0x00200000 | 0x20000000) with dbAttachSavePWD on LKP;
        // evidence/r-q63-ready-gate/linked-tabledef-metadata-and-delete-accdb (f814d88706.a1) &
        // evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages (0509ce8de5.a1): RefreshLink writes 0x00200000.
        Set(objects, row, "Flags", Long(NewTableFlags | AttachedTableFlags | (savePassword ? savePasswordFlags : 0)));
        Set(objects, row, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateCreateBits });
        Set(objects, row, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits });
        Set(objects, row, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (connect is not null)
        {
            Set(objects, row, "Connect", new NativeValue(NativeKind.Text) { Text = connect });
        }
        Set(objects, row, "Database", new NativeValue(NativeKind.Text) { Text = databasePath });
        Set(objects, row, "ForeignName", new NativeValue(NativeKind.Text) { Text = foreignName });
        if (!work.Insert(this, objects, row, out _, extent: allocator.ExtentPages, externalAllocator: allocator))
        {
            return false;
        }

        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
        {
            NativeValue[] ace = new NativeValue[aces.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(aces, ace, "ObjectId", Long(linkId));
            Set(aces, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(aces, ace, "ACM", Long(acm));
            Set(aces, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = false });
            if (!work.Insert(this, aces, ace, out _, extent: allocator.ExtentPages, externalAllocator: allocator))
            {
                return false;
            }
        }
        return true;
    }

    // -------------------------------------------------------------------------
    // Complex columns (dbComplexText=109, dbComplexLong=104, dbAttachment=101) and Memo AppendOnly
    // -------------------------------------------------------------------------

    private SchemaOutcome AddComplexOrAppendOnlyField(
        TransactionCoordinator workspace,
        CatalogEntry entry,
        TableDefinition table,
        NewField f,
        SchemaRoute route,
        ulong dateUpdateBits,
        Guid? flatGuidOverride = null,
        Guid? vhGuidOverride = null,
        Guid? vhTypeGuidOverride = null,
        Guid? vhModifiedGuidOverride = null)
    {
        if (FileRefusal(allowJet4Mdb: false) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0
            || route != SchemaRoute.Dao
            || (workspace.IsExclusiveSession(_cache) && !IsComplexFieldType(f.Type)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"adding complex or AppendOnly field '{f.Name}' inside BeginTrans, exclusive session, or on {route} is not recorded"), default, _pageCount);
        }
        if (workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "adding complex/AppendOnly field while deferred delete commits are pending is not recorded"), _pageCount);
        }
        if (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorAddDeferred)
            && priorAddDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend)
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"adding complex/AppendOnly field while deferred catalog commit ({priorAddDeferred.Kind}) is pending is not recorded"), _pageCount);
        }
        if (f.Required || f.AllowZeroLength || f.UnicodeCompression || f.Expression is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"adding complex/AppendOnly field '{f.Name}' with Required/AllowZeroLength/UnicodeCompression/Expression is not recorded"), default, _pageCount);
        }
        if (!IsComplexFieldType(f.Type) && !(f.Type == NewFieldType.Memo && f.AppendOnly))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"AppendOnly on {f.Type} field '{f.Name}' is not recorded (only Memo supports AppendOnly)"), default, _pageCount);
        }
        if (!TryValidateAppendSchemaState(entry, table, requireRoomForColumn: true, out TableDefSpec? baseSpec, out string? appendStateFail) || baseSpec is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, appendStateFail ?? $"table '{entry.Name}' TableDef cannot be updated cleanly for complex/AppendOnly append"), default, _pageCount);
        }
        if (SystemTable("MSysComplexColumns", out string? complexColsFail) is not { } complexColsTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, complexColsFail), default, _pageCount);
        }
        if (SystemTable("MSysACEs", out string? acesFail) is not { } acesTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, acesFail), default, _pageCount);
        }

        IReadOnlyList<SystemRow>? existingComplexRows = SystemTables.Read(
            _cache,
            _d,
            _catalog,
            _pageCount,
            "MSysComplexColumns",
            [("ComplexID", NativeTypes.Long), ("ComplexTypeObjectID", NativeTypes.Long), ("ConceptualTableID", NativeTypes.Long), ("FlatTableID", NativeTypes.Long), ("ColumnName", NativeTypes.Text)],
            out string? ccReadFail,
            _overlay);
        if (existingComplexRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysComplexColumns: " + ccReadFail), default, _pageCount);
        }

        if (IsComplexFieldType(f.Type))
        {
            int nextComplexId = existingComplexRows.Count == 0 ? 1 : existingComplexRows.Max(r => (int)r[0].Integer) + 1;
            string guid32 = (flatGuidOverride ?? Guid.NewGuid()).ToString("N").ToUpperInvariant();
            string idxName = Truncate64($"{f.Name}_{guid32}");
            if (ValidateInternalLogicalIndexInsertion(table, entry.Name, idxName) is { } idxRefusal)
            {
                return new SchemaOutcome(idxRefusal, default, _pageCount);
            }
            IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
            ulong extent = _pageCount;
            DeferredCatalogCommitKind? allowedPendingKind =
                workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred)
                && priorDeferred!.Kind == DeferredCatalogCommitKind.TableDefAppend
                    ? DeferredCatalogCommitKind.TableDefAppend
                    : null;
            AcceptOutcome outcome = workspace.AcceptSchemaChange(
                _cache,
                ObjectSemantics,
                p => CompileAppendComplexField(p, entry, table, baseSpec, f, complexColsTable, acesTable, nextComplexId, guid32, dateUpdateBits, sessionReserved, out extent),
                allowPendingDeferredKind: allowedPendingKind);
            return new SchemaOutcome(null, outcome, extent, PublishedAny: Published(outcome));
        }

        // Memo with AppendOnly = true pre-append: first attach Memo to T, then create or reuse VersionHistory!
        return SetOrAppendMemoAppendOnly(
            workspace,
            entry,
            table,
            baseSpec,
            f.Name,
            isNewMemoColumn: true,
            complexColsTable,
            acesTable,
            existingComplexRows,
            dateUpdateBits,
            vhGuidOverride,
            vhTypeGuidOverride,
            vhModifiedGuidOverride,
            flatGuidOverride);
    }

    public SchemaOutcome SetFieldAppendOnly(
        TransactionCoordinator workspace,
        string tableName,
        string columnName,
        bool appendOnly,
        ulong dateUpdateBits,
        uint? longValueTicks = null,
        Guid? vhGuidOverride = null,
        Guid? vhTypeGuidOverride = null,
        Guid? vhModifiedGuidOverride = null,
        Guid? flatGuidOverride = null)
    {
        if (FileRefusal(allowJet4Mdb: false) is { } file)
        {
            return new SchemaOutcome(file, default, _pageCount);
        }
        if (workspace.Depth > 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "setting Field.AppendOnly inside BeginTrans is not recorded"), default, _pageCount);
        }
        if (HasPendingCatalogCloseEdits(workspace))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "setting Field.AppendOnly while deferred RenameIndex/SetTableAttributes/SetFieldOrdinalPosition Close edits are pending is not recorded"), _pageCount);
        }
        if (FlushPendingDaoDropColumn(workspace, out bool flushedAoDaoDrop, out CatalogSnapshot activeAoCatalog) is { } aoFlushFail)
        {
            return aoFlushFail;
        }
        if (workspace.HasDeferredDeleteCounts(_cache))
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, "setting Field.AppendOnly while deferred delete commits are pending is not recorded"), _pageCount, PublishedAny: flushedAoDaoDrop);
        }
        if (workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorAoDeferred)
            && priorAoDeferred!.Kind != DeferredCatalogCommitKind.TableDefAppend)
        {
            return new SchemaOutcome(null, new AcceptOutcome(false, null, MutationOpen.Publication, $"setting Field.AppendOnly while deferred catalog commit ({priorAoDeferred.Kind}) is pending is not recorded"), _pageCount, PublishedAny: flushedAoDaoDrop);
        }
        if (FindTableIn(activeAoCatalog, tableName) is not { } entry)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.AppendOnly on missing table '{tableName}'"), default, _pageCount, PublishedAny: flushedAoDaoDrop);
        }
        if (Table(entry, out string? tableFailure) is not { } table)
        {
            return new SchemaOutcome(new SchemaRefusal(null, tableFailure), default, _pageCount);
        }
        if (!TryMatchFieldName(columnName, [.. table.Columns.Select(c => c.Name)], out int colIdx, out string? colUndecided) || colIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, colUndecided ?? $"setting Field.AppendOnly on missing column '{tableName}.{columnName}'"), default, _pageCount);
        }
        ColumnDescriptor col = table.Columns[colIdx];
        if (col.TypeCode != NativeTypes.Memo || col.CalculatedResultType is not null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"setting Field.AppendOnly on non-Memo column '{entry.Name}.{col.Name}' (0x{col.TypeCode:X2}) is not recorded"), default, _pageCount);
        }
        if (!TryValidateAppendSchemaState(entry, table, requireRoomForColumn: appendOnly, out TableDefSpec? baseSpec, out string? aoStateFail) || baseSpec is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, aoStateFail ?? $"table '{entry.Name}' TableDef cannot be updated cleanly for AppendOnly"), default, _pageCount);
        }
        if (SystemTable("MSysComplexColumns", out string? complexColsFail) is not { } complexColsTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, complexColsFail), default, _pageCount);
        }
        if (SystemTable("MSysACEs", out string? acesFail) is not { } acesTable)
        {
            return new SchemaOutcome(new SchemaRefusal(null, acesFail), default, _pageCount);
        }
        IReadOnlyList<SystemRow>? existingComplexRows = SystemTables.Read(
            _cache,
            _d,
            _catalog,
            _pageCount,
            "MSysComplexColumns",
            [("ComplexID", NativeTypes.Long), ("ComplexTypeObjectID", NativeTypes.Long), ("ConceptualTableID", NativeTypes.Long), ("FlatTableID", NativeTypes.Long), ("ColumnName", NativeTypes.Text)],
            out string? ccReadFail,
            _overlay);
        if (existingComplexRows is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, "MSysComplexColumns: " + ccReadFail), default, _pageCount);
        }

        SchemaOutcome aoOutcome = !appendOnly
            ? ClearMemoAppendOnly(
                workspace,
                entry,
                table,
                baseSpec,
                col.Name,
                complexColsTable,
                existingComplexRows,
                dateUpdateBits)
            : SetOrAppendMemoAppendOnly(
                workspace,
                entry,
                table,
                baseSpec,
                col.Name,
                isNewMemoColumn: false,
                complexColsTable,
                acesTable,
                existingComplexRows,
                dateUpdateBits,
                vhGuidOverride,
                vhTypeGuidOverride,
                vhModifiedGuidOverride,
                flatGuidOverride);
        return aoOutcome with { PublishedAny = aoOutcome.PublishedAny || flushedAoDaoDrop };
    }

    private bool TryValidateAppendSchemaState(CatalogEntry entry, TableDefinition table, bool requireRoomForColumn, out TableDefSpec? spec, out string? failure)
    {
        spec = null;
        failure = null;
        if (TableDefEncoder.SpecOf(table, out string? specFail) is not { } s)
        {
            failure = $"{entry.Name}'s TableDef: {specFail}";
            return false;
        }
        if (PinCopy(table.FirstPage) is not { } storedTdef || !LiveTableDefMatchesStored(storedTdef, s))
        {
            failure = $"{entry.Name}'s TableDef page {table.FirstPage} holds bytes its re-encoding does not reproduce (R-PRESERVE-1)";
            return false;
        }
        if (requireRoomForColumn && table.MaxColumns >= 255)
        {
            failure = $"NotModelled.MaxColumnsLimit: table '{entry.Name}' has MaxColumns={table.MaxColumns} (>= 255)";
            return false;
        }
        if (table.MaxColumns != table.Columns.Count)
        {
            failure = $"NotModelled.ComplexAppendAfterDropColumn: table '{entry.Name}' has MaxColumns ({table.MaxColumns}) != Columns.Count ({table.Columns.Count}); complex/AppendOnly update after DROP COLUMN is not recorded";
            return false;
        }
        spec = s;
        return true;
    }

    private SchemaOutcome SetOrAppendMemoAppendOnly(
        TransactionCoordinator workspace,
        CatalogEntry entry,
        TableDefinition table,
        TableDefSpec baseSpec,
        string memoName,
        bool isNewMemoColumn,
        TableDefinition complexColsTable,
        TableDefinition acesTable,
        IReadOnlyList<SystemRow> existingComplexRows,
        ulong dateUpdateBits,
        Guid? vhGuidOverride,
        Guid? vhTypeGuidOverride,
        Guid? vhModifiedGuidOverride,
        Guid? flatGuidOverride)
    {
        SystemRow? existingVhRow = existingComplexRows.FirstOrDefault(r =>
            r[2].Kind == NativeKind.Long
            && r[2].Integer == entry.Id
            && r[4].Kind == NativeKind.Text
            && r[4].Text is { } cname
            && cname.StartsWith("VersionHistory_", StringComparison.Ordinal));

        CatalogEntry? vhTypeEntry = null;
        TableDefinition? vhTypeTable = null;
        CatalogEntry? vhFlatEntry = null;
        TableDefinition? vhFlatTable = null;
        if (existingVhRow is not null)
        {
            int vhTypeId = (int)existingVhRow[1].Integer;
            int vhFlatId = (int)existingVhRow[3].Integer;
            vhTypeEntry = _catalog.Entries.FirstOrDefault(e => e.Id == vhTypeId);
            vhFlatEntry = _catalog.Entries.FirstOrDefault(e => e.Id == vhFlatId);
            if (vhTypeEntry is null || vhFlatEntry is null
                || Table(vhTypeEntry, out _) is not { } vt
                || Table(vhFlatEntry, out _) is not { } vf)
            {
                return new SchemaOutcome(new SchemaRefusal(null, $"existing VersionHistory tables for '{entry.Name}' could not be opened"), default, _pageCount);
            }
            vhTypeTable = vt;
            vhFlatTable = vf;
        }

        if (TryLoadEditableTableLvProp(entry, out List<string> baseNames, out List<PropertyMap> baseMaps, EffectiveOverlay(workspace)) is { } lvFail)
        {
            return lvFail;
        }
        bool alreadyAppendOnly =
            HasAppendOnlyEnabled(baseMaps, memoName)
            || (vhTypeTable is not null && vhTypeTable.Columns.Any(c => string.Equals(c.Name, memoName, StringComparison.OrdinalIgnoreCase)))
            || (vhFlatTable is not null && vhFlatTable.Columns.Any(c => string.Equals(c.Name, memoName, StringComparison.OrdinalIgnoreCase)));
        if (alreadyAppendOnly)
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"NotModelled.RepeatAppendOnlyTrue: setting Field.AppendOnly = True on '{entry.Name}.{memoName}' which already has AppendOnly enabled is not recorded"),
                default,
                _pageCount);
        }

        if (table.RowCount > 0 && (existingVhRow is not null || isNewMemoColumn || table.Columns.Any(static c => c.TypeCode == NativeTypes.Complex)))
        {
            return new SchemaOutcome(
                new SchemaRefusal(null, $"setting Field.AppendOnly on populated table '{entry.Name}' with existing Complex/VersionHistory column or new Memo column is not recorded"),
                default,
                _pageCount);
        }

        int nextComplexId = existingComplexRows.Count == 0 ? 1 : existingComplexRows.Max(r => (int)r[0].Integer) + 1;
        string vhGuid36 = vhGuidOverride is { } vhOv
            ? vhOv.ToString("D").ToUpperInvariant()
            : AceVersionHistoryGuid36;
        string vhTypeGuid32 = (vhTypeGuidOverride ?? Guid.NewGuid()).ToString("N").ToUpperInvariant();
        string vhModifiedGuid36 = vhModifiedGuidOverride is null || vhModifiedGuidOverride.Value == AceVersionHistoryModifiedGuid
            ? AceVersionHistoryModifiedGuid36
            : vhModifiedGuidOverride.Value.ToString("D").ToUpperInvariant();
        string flatGuid32 = (flatGuidOverride ?? Guid.NewGuid()).ToString("N").ToUpperInvariant();
        if (existingVhRow is null)
        {
            string vhIdxName = Truncate64($"VersionHistory_{vhGuid36[..Math.Min(16, vhGuid36.Length)]}_{flatGuid32}");
            if (ValidateInternalLogicalIndexInsertion(table, entry.Name, vhIdxName) is { } vhIdxRefusal)
            {
                return new SchemaOutcome(vhIdxRefusal, default, _pageCount);
            }
        }

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        ulong extent = _pageCount;
        DeferredCatalogCommitKind? allowedPendingKind =
            workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred)
            && priorDeferred!.Kind == DeferredCatalogCommitKind.TableDefAppend
                ? DeferredCatalogCommitKind.TableDefAppend
                : null;
        AcceptOutcome outcome = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileMemoAppendOnly(
                p,
                entry,
                table,
                baseSpec,
                memoName,
                isNewMemoColumn,
                baseNames,
                baseMaps,
                complexColsTable,
                acesTable,
                nextComplexId,
                existingVhRow is not null,
                vhTypeEntry,
                vhTypeTable,
                vhFlatEntry,
                vhFlatTable,
                vhGuid36,
                vhTypeGuid32,
                vhModifiedGuid36,
                flatGuid32,
                dateUpdateBits,
                sessionReserved,
                out extent),
            allowPendingDeferredKind: allowedPendingKind);
        return new SchemaOutcome(null, outcome, extent, PublishedAny: Published(outcome));
    }

    /// <summary>
    /// Clear <c>Field.AppendOnly = False</c> on a Memo column (R-COMPLEX-1,
    /// <c>evidence/r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb/18c6720253.a1.json</c>
    /// <c>q65-hist.accdb</c> <c>after-hist-updates-false-close</c>): when no other Memo column uses
    /// VersionHistory, removes the hidden <c>VersionHistory_&lt;GUID&gt;</c> column/index/map slot from the host
    /// table (preserving <c>MaxColumns</c>), deletes the <c>MSysComplexColumns</c> row, drops
    /// <c>MSysComplexTypeVH_*</c> and <c>f_*_VersionHistory_*</c> (dropping the Memo column prior to
    /// <see cref="DroppedTableDefKind"/> <c>0x08</c> and keeping <c>MSysACEs</c> rows intact), frees all owned
    /// pages on Page 1, and updates <c>MSysObjects.LvProp</c> (<c>AppendOnly = False</c>, clearing
    /// <c>ObjectValues("")</c> <c>AppendOnly</c> and shrinking to inline if <= 64 bytes).
    /// </summary>
    private SchemaOutcome ClearMemoAppendOnly(
        TransactionCoordinator workspace,
        CatalogEntry entry,
        TableDefinition table,
        TableDefSpec baseSpec,
        string memoName,
        TableDefinition complexColsTable,
        IReadOnlyList<SystemRow> existingComplexRows,
        ulong dateUpdateBits)
    {
        if (TryLoadEditableTableLvProp(entry, out List<string> baseNames, out List<PropertyMap> baseMaps, EffectiveOverlay(workspace)) is { } lvFail)
        {
            return lvFail;
        }
        if (!TryBuildClearedAppendOnlyProperties(baseNames, baseMaps, memoName, out List<string> nextNames, out List<PropertyMap> nextMaps, out string? propFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, propFail), default, _pageCount);
        }

        SystemRow[] tableComplexRows =
        [
            .. existingComplexRows.Where(r => r[2].Kind == NativeKind.Long && r[2].Integer == entry.Id),
        ];
        SystemRow? existingVhRow = tableComplexRows.FirstOrDefault(r =>
            r[4].Kind == NativeKind.Text
            && r[4].Text is { } cname
            && cname.StartsWith("VersionHistory_", StringComparison.Ordinal));
        if (existingVhRow is null)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"clearing Field.AppendOnly (False) on '{entry.Name}.{memoName}' without a VersionHistory entry is not recorded"), default, _pageCount);
        }
        if (tableComplexRows.Length > 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"clearing Field.AppendOnly (False) on '{entry.Name}' with multiple MSysComplexColumns entries ({tableComplexRows.Length}) is not recorded"), default, _pageCount);
        }

        int vhTypeId = (int)existingVhRow[1].Integer;
        int vhFlatId = (int)existingVhRow[3].Integer;
        string vhColName = existingVhRow[4].Text!;
        CatalogEntry? vhTypeEntry = _catalog.Entries.FirstOrDefault(e => e.Id == vhTypeId);
        CatalogEntry? vhFlatEntry = _catalog.Entries.FirstOrDefault(e => e.Id == vhFlatId);
        if (vhTypeEntry is null || vhFlatEntry is null
            || Table(vhTypeEntry, out _) is not { } vhTypeTable
            || Table(vhFlatEntry, out _) is not { } vhFlatTable
            || TableDefEncoder.SpecOf(vhTypeTable, out _) is not { } vhTypeSpec
            || TableDefEncoder.SpecOf(vhFlatTable, out _) is not { } vhFlatSpec)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"existing VersionHistory tables for '{entry.Name}' could not be opened cleanly"), default, _pageCount);
        }
        if (vhTypeTable.Columns.Count != 2 || vhFlatTable.Columns.Count != 4
            || vhTypeTable.Columns.All(c => !string.Equals(c.Name, memoName, StringComparison.OrdinalIgnoreCase))
            || vhFlatTable.Columns.All(c => !string.Equals(c.Name, memoName, StringComparison.OrdinalIgnoreCase)))
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"clearing Field.AppendOnly (False) while other AppendOnly Memo columns share VersionHistory on '{entry.Name}' is not recorded"), default, _pageCount);
        }

        int vhColSpecIdx = -1;
        for (int i = 0; i < baseSpec.Columns.Count; i++)
        {
            ColumnSpec c = baseSpec.Columns[i];
            if (c.TypeCode == NativeTypes.Complex && string.Equals(c.Name, vhColName, StringComparison.OrdinalIgnoreCase))
            {
                vhColSpecIdx = i;
                break;
            }
        }
        if (vhColSpecIdx < 0)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"hidden column '{vhColName}' not found in '{entry.Name}' TableDef"), default, _pageCount);
        }
        ushort vhPhysColNum = baseSpec.Columns[vhColSpecIdx].PhysicalNumber;
        int vhPhysIdx = -1;
        for (int i = 0; i < baseSpec.PhysicalIndexes.Count; i++)
        {
            PhysicalIndexSpec pi = baseSpec.PhysicalIndexes[i];
            if (pi.Columns.Count == 1 && pi.Columns[0].PhysicalNumber == vhPhysColNum)
            {
                vhPhysIdx = i;
                break;
            }
        }
        int vhLogIdx = -1;
        int vhLogCount = 0;
        for (int i = 0; i < baseSpec.LogicalIndexes.Count; i++)
        {
            if (baseSpec.LogicalIndexes[i].PhysicalNumber == (uint)vhPhysIdx)
            {
                vhLogIdx = i;
                vhLogCount++;
            }
        }
        if (vhPhysIdx != baseSpec.PhysicalIndexes.Count - 1
            || vhLogIdx < 0
            || vhLogCount != 1)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"clearing Field.AppendOnly (False) when '{vhColName}' is not the trailing physical index with a single logical index on '{entry.Name}' is not recorded"), default, _pageCount);
        }
        PhysicalIndexSpec vhPhys = baseSpec.PhysicalIndexes[vhPhysIdx];
        if (vhPhys.OwnedMap.Page != table.OwnedMap.Page)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"'{entry.Name}' VersionHistory index map page {vhPhys.OwnedMap.Page} != {table.OwnedMap.Page}"), default, _pageCount);
        }
        if (ReadMapPagesForDrop(vhPhys.OwnedMap, out string? vhPagesFail) is not { } vhIdxPages)
        {
            return new SchemaOutcome(new SchemaRefusal(null, $"'{entry.Name}' VersionHistory OwnedMap: {vhPagesFail}"), default, _pageCount);
        }
        string? flatDropFail = null;
        if (!TryBuildBackingDropPlan(vhTypeEntry, vhTypeTable, vhTypeSpec, memoName, out BackingDropPlan? vhTypePlan, out string? typeDropFail)
            || !TryBuildBackingDropPlan(vhFlatEntry, vhFlatTable, vhFlatSpec, memoName, out BackingDropPlan? vhFlatPlan, out flatDropFail))
        {
            return new SchemaOutcome(new SchemaRefusal(null, typeDropFail ?? flatDropFail), default, _pageCount);
        }

        IReadOnlyList<uint> sessionReserved = workspace.SessionReservedPages(_cache);
        ulong extent = _pageCount;
        DeferredCatalogCommitKind? allowedPendingKind =
            workspace.TryPeekDeferredCatalogCommit(_cache, out DeferredCatalogCommit? priorDeferred)
            && priorDeferred!.Kind == DeferredCatalogCommitKind.TableDefAppend
                ? DeferredCatalogCommitKind.TableDefAppend
                : null;
        AcceptOutcome outcome = workspace.AcceptSchemaChange(
            _cache,
            ObjectSemantics,
            p => CompileClearMemoAppendOnly(
                p,
                entry,
                table,
                baseSpec,
                vhColSpecIdx,
                vhPhysIdx,
                vhLogIdx,
                vhIdxPages,
                existingVhRow.Root,
                complexColsTable,
                vhTypePlan!,
                vhFlatPlan!,
                nextNames,
                nextMaps,
                dateUpdateBits,
                sessionReserved,
                out extent),
            allowPendingDeferredKind: allowedPendingKind);
        return new SchemaOutcome(null, outcome, extent, PublishedAny: Published(outcome));
    }

    private sealed record BackingDropPlan(
        CatalogEntry Entry,
        uint FirstPage,
        uint MapPage,
        byte[] DroppedTableDefBytes,
        IReadOnlyList<uint> ReleasedPages,
        IReadOnlyList<byte> SecondaryOwnedSlots,
        IReadOnlyList<byte> SecondaryFreeSlots);

    private bool TryBuildBackingDropPlan(
        CatalogEntry entry,
        TableDefinition table,
        TableDefSpec spec,
        string memoName,
        out BackingDropPlan? plan,
        out string? failure)
    {
        plan = null;
        failure = null;
        uint mapPage = table.OwnedMap.Page;
        if (table.FreeMap.Page != mapPage || table.OwnedMap.Row != 0 || table.FreeMap.Row != 1)
        {
            failure = $"{entry.Name} map layout is not on a single map page with OwnedMap=0, FreeMap=1";
            return false;
        }
        int colIdx = -1;
        for (int i = 0; i < spec.Columns.Count; i++)
        {
            if (string.Equals(spec.Columns[i].Name, memoName, StringComparison.OrdinalIgnoreCase))
            {
                colIdx = i;
                break;
            }
        }
        if (colIdx < 0)
        {
            failure = $"{entry.Name} does not contain column '{memoName}'";
            return false;
        }
        ColumnSpec droppedCol = spec.Columns[colIdx];
        List<ColumnSpec> nextCols = [.. spec.Columns];
        nextCols.RemoveAt(colIdx);
        List<LvalColumnMapSpec> nextLvalMaps = [.. spec.LvalColumnMaps.Where(m => m.PhysicalNumber != droppedCol.PhysicalNumber)];
        TableDefSpec droppedSpec = spec with
        {
            Columns = nextCols,
            LvalColumnMaps = nextLvalMaps,
        };
        byte[]? priorBackingPage = PinCopy(table.FirstPage);
        byte[] tdefBytes = priorBackingPage is not null
            ? EncodeTableDefPreservingTail(droppedSpec, priorBackingPage)
            : EncodeTableDefPreservingTail(droppedSpec, []);
        tdefBytes[_d.DataPage.Kind.Offset] = DroppedTableDefKind;

        List<uint> released = [table.FirstPage, mapPage];
        HashSet<uint> seen = [table.FirstPage, mapPage];
        void AddRange(IReadOnlyList<uint> pages)
        {
            foreach (uint pg in pages)
            {
                if (seen.Add(pg))
                {
                    released.Add(pg);
                }
            }
        }
        if (ReadMapPagesForDrop(table.OwnedMap, out string? dataFail) is not { } dataPages)
        {
            failure = $"{entry.Name} OwnedMap: {dataFail}";
            return false;
        }
        if (!TryValidateInlineFreeMapForDrop(table.FreeMap, $"{entry.Name} FreeMap", out failure))
        {
            return false;
        }
        AddRange(dataPages);

        List<byte> secOwned = [];
        List<byte> secFree = [];
        foreach (PhysicalIndex pi in table.PhysicalIndexes)
        {
            if (pi.OwnedMap.Page != mapPage)
            {
                failure = $"{entry.Name} index {pi.Number} map page {pi.OwnedMap.Page} != {mapPage}";
                return false;
            }
            if (ReadMapPagesForDrop(pi.OwnedMap, out string? idxFail) is not { } idxPages)
            {
                failure = $"{entry.Name} index {pi.Number} OwnedMap: {idxFail}";
                return false;
            }
            AddRange(idxPages);
            secOwned.Add(pi.OwnedMap.Row);
        }
        foreach (LvalColumnMapSpec lv in table.LongValueMaps)
        {
            if (lv.OwnedMap.Page != mapPage || lv.FreeMap.Page != mapPage)
            {
                failure = $"{entry.Name} LVAL column {lv.PhysicalNumber} map page mismatch";
                return false;
            }
            if (ReadMapPagesForDrop(lv.OwnedMap, out string? lvFail) is not { } lvPages)
            {
                failure = $"{entry.Name} LVAL column {lv.PhysicalNumber} OwnedMap: {lvFail}";
                return false;
            }
            if (!TryValidateInlineFreeMapForDrop(lv.FreeMap, $"{entry.Name} LVAL column {lv.PhysicalNumber} FreeMap", out failure))
            {
                return false;
            }
            AddRange(lvPages);
            secOwned.Add(lv.OwnedMap.Row);
            secFree.Add(lv.FreeMap.Row);
        }
        secOwned.Sort();
        secFree.Sort();

        plan = new BackingDropPlan(entry, table.FirstPage, mapPage, tdefBytes, released, secOwned, secFree);
        return true;
    }

    private static bool TryBuildClearedAppendOnlyProperties(
        List<string> baseNames,
        List<PropertyMap> baseMaps,
        string memoName,
        out List<string> nextNames,
        out List<PropertyMap> nextMaps,
        out string? failure)
    {
        nextNames = [];
        nextMaps = [];
        failure = null;

        int colIdx = baseMaps.FindIndex(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, memoName, StringComparison.OrdinalIgnoreCase));
        if (colIdx < 0)
        {
            failure = $"clearing Field.AppendOnly (False) when column '{memoName}' has no AppendOnly property is not recorded";
            return false;
        }
        StoredProperty? aoProp = baseMaps[colIdx].Properties.FirstOrDefault(p => string.Equals(p.Name, "AppendOnly", StringComparison.Ordinal));
        if (aoProp is null || aoProp.Payload.Length != 4 || aoProp.Payload[0] == 0)
        {
            failure = $"clearing Field.AppendOnly (False) when column '{memoName}' AppendOnly is not True is not recorded";
            return false;
        }

        foreach (PropertyMap m in baseMaps)
        {
            if (m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0)
            {
                List<StoredProperty> filteredObj = [.. m.Properties.Where(p => !string.Equals(p.Name, "AppendOnly", StringComparison.Ordinal))];
                if (filteredObj.Count > 0)
                {
                    nextMaps.Add(m with { Properties = filteredObj });
                }
            }
            else if (m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, memoName, StringComparison.OrdinalIgnoreCase))
            {
                bool onlyDefaultAppendOnlyTriple = m.Properties.All(p =>
                    string.Equals(p.Name, "AppendOnly", StringComparison.Ordinal)
                    || (string.Equals(p.Name, "AllowZeroLength", StringComparison.Ordinal) && p.Payload is [0, 0, 0, 0])
                    || (string.Equals(p.Name, "Required", StringComparison.Ordinal) && p.Payload is [0, 0, 0, 0]));
                List<StoredProperty> colProps = onlyDefaultAppendOnlyTriple
                    ? [DaoAppendOnlyFalse]
                    : [.. m.Properties.Select(p => string.Equals(p.Name, "AppendOnly", StringComparison.Ordinal) ? DaoAppendOnlyFalse : p)];
                nextMaps.Add(new PropertyMap(PropertySectionKind.ColumnValues, m.MapName, colProps));
            }
            else
            {
                nextMaps.Add(m);
            }
        }

        HashSet<string> usedNames = new(StringComparer.Ordinal);
        foreach (PropertyMap m in nextMaps)
        {
            foreach (StoredProperty p in m.Properties)
            {
                usedNames.Add(p.Name);
            }
        }
        foreach (string n in baseNames)
        {
            if (usedNames.Contains(n))
            {
                nextNames.Add(n);
            }
        }
        if (usedNames.Contains("AppendOnly") && !nextNames.Contains("AppendOnly", StringComparer.Ordinal))
        {
            nextNames.Add("AppendOnly");
        }
        return true;
    }

    private CompiledChange CompileClearMemoAppendOnly(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        TableDefSpec baseSpec,
        int vhColSpecIdx,
        int vhPhysIdx,
        int vhLogIdx,
        IReadOnlyList<uint> vhIdxPages,
        RowId complexColsRow,
        TableDefinition complexColsTable,
        BackingDropPlan vhTypePlan,
        BackingDropPlan vhFlatPlan,
        List<string> nextNames,
        List<PropertyMap> nextMaps,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        List<uint> releasedAtClose = [];

        // 1. Remove VersionHistory_<GUID> column, index, and map slot from host table T (preserving MaxColumns).
        PhysicalIndexSpec vhPhys = baseSpec.PhysicalIndexes[vhPhysIdx];
        foreach (uint pg in vhIdxPages)
        {
            if (!allocator.CanFree(p.Overlay, pg, out string? freeFail))
            {
                return NotWritten(freeFail);
            }
            if (!ApplyMapBit(work, p.Overlay, vhPhys.OwnedMap, pg, member: false, out _))
            {
                return work.NotWritten();
            }
            releasedAtClose.Add(pg);
        }
        if (!work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageDeleteDelta(vhPhys.OwnedMap.Row, _d), PageRole.Map)))
        {
            return work.NotWritten();
        }
        List<ColumnSpec> nextCols = [.. baseSpec.Columns];
        nextCols.RemoveAt(vhColSpecIdx);
        List<PhysicalIndexSpec> nextPhys = [.. baseSpec.PhysicalIndexes];
        nextPhys.RemoveAt(vhPhysIdx);
        List<LogicalIndexSpec> nextLog = [.. baseSpec.LogicalIndexes];
        nextLog.RemoveAt(vhLogIdx);
        byte[]? storedHPage = PinCopy(table.FirstPage);
        // ACE tears down VersionHistory in two TableDef rewrites on the live page: drop the VersionHistory
        // physical/logical index first, then drop the hidden VersionHistory_<GUID> column, preserving tail bytes
        // beyond (end + 8) after each shrink (18c6720253.a1 pgh1 -> pgh2 page 42).
        TableDefSpec indexDroppedSpec = baseSpec with
        {
            PhysicalIndexes = nextPhys,
            LogicalIndexes = nextLog,
        };
        byte[] midTdefBytes = storedHPage is not null
            ? EncodeTableDefPreservingTail(indexDroppedSpec, storedHPage)
            : EncodeTableDefPreservingTail(indexDroppedSpec, []);
        TableDefSpec updatedHSpec = indexDroppedSpec with
        {
            Columns = nextCols,
        };
        byte[] hTdefBytes = EncodeTableDefPreservingTail(updatedHSpec, midTdefBytes);
        if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(hTdefBytes), PageRole.Catalog)))
        {
            return work.NotWritten();
        }

        // 2. Delete the MSysComplexColumns row and drop MSysComplexTypeVH_* and f_*_VersionHistory_* without deleting MSysACEs.
        if (!work.Delete(this, complexColsTable, complexColsRow, releasedAtClose: releasedAtClose)
            || !DropVersionHistoryBackingTable(work, p.Overlay, allocator, releasedAtClose, vhTypePlan)
            || !DropVersionHistoryBackingTable(work, p.Overlay, allocator, releasedAtClose, vhFlatPlan))
        {
            return work.NotWritten();
        }

        // 3. Rewrite host table's MSysObjects.LvProp (AppendOnly = False; allow shrinking SingleRow LVAL back to inline)
        //    and clear host complex bit 0x00040000 (r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb pgh1 -> pgh2).
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            entry.Root,
            [.. nextMaps],
            dateUpdateBits,
            releasedAtClose,
            explicitNames: nextNames,
            allowShrinkToInline: true,
            allowSharedLvalPage: true,
            updatedFlags: entry.Flags & ~ComplexHostTableFlag))
        {
            return work.NotWritten();
        }
        return BuildCompiledChange(work, p, allocator, releasedAtClose, reservedExtentPages: null, out extent, usePageCountFloorForBaseExtent: false);
    }

    private bool DropVersionHistoryBackingTable(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        List<uint> releasedAtClose,
        BackingDropPlan plan)
    {
        if (!work.Delete(this, _catalog.ObjectTable, plan.Entry.Root, catalogDelete: true, releasedAtClose: releasedAtClose))
        {
            return false;
        }
        foreach (uint freed in plan.ReleasedPages)
        {
            if (!allocator.CanFree(overlay, freed, out string? freeFail))
            {
                work.Fail(freeFail!);
                return false;
            }
            releasedAtClose.Add(freed);
        }
        foreach (byte slot in plan.SecondaryOwnedSlots)
        {
            if (!work.Apply(new PageEdit(plan.MapPage, new DataPageDeleteDelta(slot, _d), PageRole.Map)))
            {
                return false;
            }
        }
        foreach (byte slot in plan.SecondaryFreeSlots)
        {
            if (!work.Apply(new PageEdit(plan.MapPage, new DataPageDeleteDelta(slot, _d), PageRole.Map)))
            {
                return false;
            }
        }
        return work.Apply(new PageEdit(plan.MapPage, new DataPageDeleteDelta(0, _d), PageRole.Map))
            && work.Apply(new PageEdit(plan.MapPage, new DataPageDeleteDelta(1, _d), PageRole.Map))
            && work.Apply(new PageEdit(plan.FirstPage, new WholePage(plan.DroppedTableDefBytes), PageRole.Catalog));
    }

    private CompiledChange CompileAppendComplexField(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        TableDefSpec baseSpec,
        NewField f,
        TableDefinition complexColsTable,
        TableDefinition acesTable,
        int complexId,
        string guid32,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);
        uint sortInfo = SortTypeInfo();

        string flatName = Truncate64($"f_{guid32}_{f.Name}");
        if (!TryBuildComplexFlatTable(
            work,
            p.Overlay,
            allocator,
            acesTable,
            keystream,
            flatName,
            entry.Name,
            f.Name,
            f.Type,
            sortInfo,
            dateUpdateBits,
            out uint flatTdefPage))
        {
            return work.NotWritten();
        }

        // Insert MSysComplexColumns row (23=Byte, 25=Short, 27=Long, 29=Single, 31=Double, 33=GUID, 35=Decimal, 37=Text, 39=Attachment).
        int complexTypeObjectId = f.Type switch
        {
            NewFieldType.ComplexByte => ComplexTypeByteObjectId,
            NewFieldType.ComplexShort => ComplexTypeShortObjectId,
            NewFieldType.ComplexLong => ComplexTypeLongObjectId,
            NewFieldType.ComplexSingle => ComplexTypeSingleObjectId,
            NewFieldType.ComplexDouble => ComplexTypeDoubleObjectId,
            NewFieldType.ComplexGuid => ComplexTypeGuidObjectId,
            NewFieldType.ComplexDecimal => ComplexTypeDecimalObjectId,
            NewFieldType.Attachment => ComplexTypeAttachmentObjectId,
            _ => ComplexTypeTextObjectId,
        };
        if (!InsertMSysComplexColumnsRow(work, allocator, complexColsTable, complexTypeObjectId, (int)flatTdefPage, entry.Id, complexId, f.Name))
        {
            return work.NotWritten();
        }

        // Allocate T's index leaf, update T's map page, and rewrite T's TableDef with the 0x12 column + index.
        if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } tMapPage)
        {
            return NotWritten($"{entry.Name}'s maps are not on one readable map page");
        }
        byte[] tMapDry = tMapPage.ToArray();
        if (work.Allocate(allocator) is not { } tLeafPage)
        {
            return work.NotWritten();
        }
        if (!TryEncodeRebasedInlineMap([tLeafPage], out byte[] tIdxMap, out string? idxMapFail))
        {
            return NotWritten($"{entry.Name} complex index map encode failed: {idxMapFail}");
        }
        if (!DataPages.TryAppendRow(tMapDry, tIdxMap, _d, out byte tIdxSlot, out string? mapFail))
        {
            return NotWritten($"{entry.Name} map page append failed: {mapFail}");
        }
        if (!work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(tIdxMap, tIdxSlot, _d), PageRole.Map))
            || !work.Apply(new PageEdit(tLeafPage, new WholePage(EmptyLeaf(table.FirstPage)), PageRole.Index)))
        {
            return work.NotWritten();
        }

        if (baseSpec.MaxColumns >= 255 || baseSpec.MaxColumns < baseSpec.Columns.Count)
        {
            return NotWritten($"NotModelled.MaxColumnsLimit: table '{entry.Name}' MaxColumns={baseSpec.MaxColumns} (Columns={baseSpec.Columns.Count}) cannot accept another complex column");
        }
        ushort nextColNum = baseSpec.MaxColumns;
        ushort nextColId = NextUserColumnId(table);
        ushort fixedEnd = FixedEndOf(table);
        var newCol = new ColumnSpec(f.Name, NativeTypes.Complex, nextColNum, baseSpec.VariableColumns, nextColId, (uint)complexId, ComplexColumnFlags, 0x00, fixedEnd, 4);

        uint physNum = (uint)baseSpec.PhysicalIndexes.Count;
        uint logNum = LowestUnusedLogicalIndexId(baseSpec.LogicalIndexes);
        string idxName = Truncate64($"{f.Name}_{guid32}");
        var newPhys = new PhysicalIndexSpec([new(nextColNum, true, AscendingColumnFlags)], new RowLocator(table.OwnedMap.Page, tIdxSlot), tLeafPage, PrimaryKeyIndexFlags, ExtendedFlags: 0x02);
        var newLog = new LogicalIndexSpec(idxName, logNum, physNum, 0x00);

        TableDefSpec updatedSpec = baseSpec with
        {
            MaxColumns = checked((ushort)(baseSpec.MaxColumns + 1)),
            Columns = SortColumnsForTableDef([.. baseSpec.Columns, newCol]),
            PhysicalIndexes = [.. baseSpec.PhysicalIndexes, newPhys],
            LogicalIndexes = InsertLogicalIndexInOrder(baseSpec.LogicalIndexes, newLog),
        };
        if (!WriteTableDefAndUpdateDate(work, allocator, entry, table.FirstPage, updatedSpec, dateUpdateBits, updatedFlags: entry.Flags | ComplexHostTableFlag))
        {
            return work.NotWritten();
        }
        return BuildCompiledChange(work, p, allocator, releasedAtClose: null, reservedExtentPages: null, out extent, usePageCountFloorForBaseExtent: false);
    }

    private CompiledChange CompileMemoAppendOnly(
        FileParticipant p,
        CatalogEntry entry,
        TableDefinition table,
        TableDefSpec baseSpec,
        string memoName,
        bool isNewMemoColumn,
        List<string> baseNames,
        List<PropertyMap> baseMaps,
        TableDefinition complexColsTable,
        TableDefinition acesTable,
        int complexId,
        bool vhExists,
        CatalogEntry? existingVhTypeEntry,
        TableDefinition? existingVhTypeTable,
        CatalogEntry? existingVhFlatEntry,
        TableDefinition? existingVhFlatTable,
        string vhGuid36,
        string vhTypeGuid32,
        string vhModifiedGuid36,
        string flatGuid32,
        ulong dateUpdateBits,
        IReadOnlyList<uint> sessionReserved,
        out ulong extent)
    {
        extent = _pageCount;
        var work = new Work(p);
        var allocator = new PageAllocator(_cache, _d, _pageCount, sessionReserved);
        if (PinCopy(0) is not { } page0)
        {
            return NotWritten("page 0 could not be read for the SID keystream");
        }
        byte[] keystream = DefaultAdminSecurity.Keystream(page0, _d);

        TableDefSpec currentSpec = baseSpec;
        if (table.FreeMap.Page != table.OwnedMap.Page || PinCopy(table.OwnedMap.Page) is not { } tMapBytes)
        {
            return NotWritten($"{entry.Name}'s maps are not on one readable map page");
        }
        byte[] tMapDry = tMapBytes.ToArray();

        // 1. If AppendOnly is set pre-append on a brand new Memo field, append the Memo column onto T first.
        if (isNewMemoColumn)
        {
            if (!TryAppendLvalColumnToTableDef(work, allocator, tMapDry, table.OwnedMap.Page, currentSpec, memoName, nextColId: NextUserColumnId(currentSpec), colIdExplicit: null, out currentSpec, out string? addMemoFail))
            {
                return NotWritten(addMemoFail);
            }
        }

        // 2. Create MSysComplexTypeVH_* and f_*_VersionHistory_* if not yet created for T, or append Memo column to existing ones.
        if (!vhExists)
        {
            string modifiedColName = $"Modified_{vhModifiedGuid36}";
            string vhTypeName = Truncate64($"MSysComplexTypeVH_{vhTypeGuid32}");
            if (!CreateVersionHistoryTypeTable(work, allocator, acesTable, keystream, vhTypeName, modifiedColName, memoName, dateUpdateBits, out uint vhTypePage))
            {
                return work.NotWritten();
            }
            string vhColBase = $"VersionHistory_{vhGuid36}";
            string vhFlatName = Truncate64($"f_{flatGuid32}_{vhColBase}");
            if (!CreateVersionHistoryFlatTable(work, allocator, acesTable, keystream, vhFlatName, entry.Name, vhColBase, modifiedColName, memoName, dateUpdateBits, out uint vhFlatPage))
            {
                return work.NotWritten();
            }
            if (!InsertMSysComplexColumnsRow(work, allocator, complexColsTable, (int)vhTypePage, (int)vhFlatPage, entry.Id, complexId, vhColBase))
            {
                return work.NotWritten();
            }

            // Add hidden fVersionHistory_<GUID36> (0x12, ColId=0, ExtFlags=0x20) + index on T.
            if (work.Allocate(allocator) is not { } tVhLeaf)
            {
                return work.NotWritten();
            }
            if (!TryEncodeRebasedInlineMap([tVhLeaf], out byte[] tVhIdxMap, out string? vhMapFail))
            {
                return NotWritten($"{entry.Name} VersionHistory index map encode failed: {vhMapFail}");
            }
            if (!DataPages.TryAppendRow(tMapDry, tVhIdxMap, _d, out byte tVhSlot, out string? slotFail))
            {
                return NotWritten($"{entry.Name} VersionHistory map append failed: {slotFail}");
            }
            if (!work.Apply(new PageEdit(table.OwnedMap.Page, new DataPageAppendDelta(tVhIdxMap, tVhSlot, _d), PageRole.Map)))
            {
                return work.NotWritten();
            }

            if (currentSpec.MaxColumns >= 255 || currentSpec.MaxColumns < currentSpec.Columns.Count)
            {
                return NotWritten($"NotModelled.MaxColumnsLimit: table '{entry.Name}' MaxColumns={currentSpec.MaxColumns} (Columns={currentSpec.Columns.Count}) cannot accept hidden VersionHistory column");
            }
            ushort vhColNum = currentSpec.MaxColumns;
            ushort vhFixedEnd = FixedEndOf(currentSpec);
            var vhCol = new ColumnSpec(vhColBase, NativeTypes.Complex, vhColNum, currentSpec.VariableColumns, 0, (uint)complexId, ComplexColumnFlags, ComplexHiddenExtendedFlags, vhFixedEnd, 4);
            string vhIdxName = Truncate64($"VersionHistory_{vhGuid36[..Math.Min(16, vhGuid36.Length)]}_{flatGuid32}");
            uint vhLogNum = LowestUnusedLogicalIndexId(currentSpec.LogicalIndexes);
            var vhPhys = new PhysicalIndexSpec([new(vhColNum, true, AscendingColumnFlags)], new RowLocator(table.OwnedMap.Page, tVhSlot), tVhLeaf, PrimaryKeyIndexFlags, ExtendedFlags: 0x02);
            var vhLog = new LogicalIndexSpec(vhIdxName, vhLogNum, (uint)currentSpec.PhysicalIndexes.Count, 0x00);

            byte[] tVhLeafBytes = EmptyLeaf(table.FirstPage);
            uint complexCounter = 0;
            List<(uint Page, byte Slot, byte[] Body)> rowRewrites = [];
            TableDefSpec provisionalSpec = currentSpec with
            {
                MaxColumns = checked((ushort)(currentSpec.MaxColumns + 1)),
                Columns = SortColumnsForTableDef([.. currentSpec.Columns, vhCol]),
                PhysicalIndexes = [.. currentSpec.PhysicalIndexes, vhPhys],
                LogicalIndexes = InsertLogicalIndexInOrder(currentSpec.LogicalIndexes, vhLog),
            };

            if (table.RowCount > 0)
            {
                int maxSingle = _d.PageSize - _d.TableDef.ContinuationDataOffset;
                int provisionalLen = EncodedTableDefLength(provisionalSpec);
                if (provisionalLen > maxSingle)
                {
                    return NotWritten($"{entry.Name} TableDef stream ({provisionalLen} bytes) exceeds one page for populated AppendOnly");
                }
                byte[] probeTdef = new byte[_d.PageSize];
                TableDefEncoder.Encode(probeTdef, provisionalSpec, _d);
                TableDefSegmentView? newStream = TableDefSegmentView.Open(table.FirstPage, pg => pg == table.FirstPage ? probeTdef : null, _d, 1, out string? streamFail);
                TableDefinition? newTable = newStream is null ? null : TableDefDecoder.Decode(newStream, table.FirstPage, _d, out streamFail);
                if (newTable is null)
                {
                    return NotWritten($"{entry.Name} TableDef decode for populated AppendOnly failed: {streamFail}");
                }
                ColumnDescriptor? vhColDesc = newTable.Columns.FirstOrDefault(c => c.PhysicalNumber == vhColNum);
                if (vhColDesc is null)
                {
                    return NotWritten($"{entry.Name} VersionHistory column {vhColBase} missing from decoded TableDef");
                }
                var pSource = new PageSource(_cache, p.Overlay);
                IReadOnlyList<uint>? ownedPages = UsageMaps.Pages(pSource, _d, table.OwnedMap, _pageCount, out TraversalFailure? ownedFail);
                if (ownedPages is null)
                {
                    return NotWritten($"{entry.Name} OwnedMap could not be read: {ownedFail?.Predicate}");
                }

                List<byte[]> vhIndexEntries = [];
                byte[] idxScratch = new byte[IndexKeys.MaxFieldBytes + _d.IndexPage.LeafTrailerBytes];
                byte[] workBuffer = new byte[RowEncoder.MaxOrdinaryRowBytes];
                byte[] fixedIdBytes = new byte[4];
                foreach (uint pageNum in ownedPages)
                {
                    if (PinCopy(pageNum) is not { } pageCopy)
                    {
                        return NotWritten($"{entry.Name} data page {pageNum} could not be pinned");
                    }
                    if (_d.DataPage.Kind.Read(pageCopy) != 0x01 || DataPages.IsLvalPage(pageCopy, _d))
                    {
                        return NotWritten($"{entry.Name} owned page {pageNum} is not an ordinary data page");
                    }
                    int slotCount = (int)_d.DataPage.RowCount.Read(pageCopy);
                    for (int slot = 0; slot < slotCount; slot++)
                    {
                        SlotView? sv = DataPages.CheckedSlot(pageCopy, slot, _d, out string? rowSlotFail);
                        if (sv is not { } view)
                        {
                            return NotWritten($"{entry.Name} page {pageNum} slot {slot}: {rowSlotFail}");
                        }
                        if (view.Deleted)
                        {
                            continue;
                        }
                        if (view.Overflow)
                        {
                            return NotWritten($"{entry.Name} AppendOnly on overflow row ({pageNum}, {slot}) is not recorded");
                        }
                        using RowView? resolved = RowResolver.Resolve(pSource, _d, new RowId(pageNum, (byte)slot), out TraversalFailure? rowFail);
                        if (resolved is not { } rowView || rowView.Data != rowView.Root)
                        {
                            return NotWritten($"{entry.Name} row ({pageNum}, {slot}) could not be resolved as an in-page row: {rowFail?.Predicate}");
                        }
                        uint cid = ++complexCounter;
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fixedIdBytes, cid);
                        if (!RowEncoder.TryRewriteAlteredColumn(
                                rowView.Body,
                                table,
                                newTable,
                                vhColDesc,
                                EncodedField.OfBytes(fixedIdBytes.ToArray()),
                                _d,
                                workBuffer,
                                out int writtenLen,
                                out string? rewriteFail))
                        {
                            return NotWritten($"{entry.Name} AppendOnly row ({pageNum}, {slot}) rewrite failed: {rewriteFail}");
                        }
                        byte[] newRowBytes = workBuffer.AsSpan(0, writtenLen).ToArray();
                        if (!DataPages.TryReplaceRow(pageCopy, slot, newRowBytes, _d, out string? repFail))
                        {
                            return NotWritten($"{entry.Name} AppendOnly row ({pageNum}, {slot}) does not fit on page {pageNum}: {repFail}");
                        }
                        rowRewrites.Add((pageNum, (byte)slot, newRowBytes));
                        if (!IndexKeys.TryWriteField(idxScratch, NativeTypes.Long, ascending: true, new KeyValue(KeyValueKind.Integer, Integer: cid), out int keyLen))
                        {
                            return NotWritten($"{entry.Name} VersionHistory key encode failed");
                        }
                        NewDatabaseSynthesizer.WriteLeafTrailer(idxScratch.AsSpan(keyLen, 4), pageNum, (byte)slot);
                        vhIndexEntries.Add(idxScratch.AsSpan(0, keyLen + 4).ToArray());
                    }
                }
                if (complexCounter != table.RowCount)
                {
                    return NotWritten($"{entry.Name} AppendOnly scan rewrote {complexCounter} live rows, but TableDef.RowCount is {table.RowCount}");
                }
                vhIndexEntries.Sort(static (a, b) => IndexKeys.Compare(a, b));
                if (!IndexPages.TryWriteEntries(tVhLeafBytes, vhIndexEntries, prefixLength: 0, _d, out string? leafFail))
                {
                    return NotWritten($"{entry.Name} VersionHistory index leaf overflow: {leafFail}");
                }
            }

            if (!work.Apply(new PageEdit(tVhLeaf, new WholePage(tVhLeafBytes), PageRole.Index)))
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

            vhPhys = vhPhys with { EntryCount = complexCounter, UniqueEntryCount = complexCounter };
            currentSpec = provisionalSpec with
            {
                ComplexAutoNumber = complexCounter,
                PhysicalIndexes = [.. currentSpec.PhysicalIndexes, vhPhys],
            };
        }
        else
        {
            if (!AppendMemoToExistingVersionHistoryTable(work, allocator, existingVhTypeEntry!, existingVhTypeTable!, memoName, colIdExplicit: 0, insertBeforeTrailingColumn: false, dateUpdateBits)
                || !AppendMemoToExistingVersionHistoryTable(work, allocator, existingVhFlatEntry!, existingVhFlatTable!, memoName, colIdExplicit: 0, insertBeforeTrailingColumn: true, dateUpdateBits))
            {
                return work.NotWritten();
            }
        }

        // 3. Rewrite T's TableDef if we added the Memo column and/or fVersionHistory_<GUID36>, preserving tail bytes (R-PRESERVE-1).
        if (currentSpec != baseSpec)
        {
            int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
            int encodedLen = EncodedTableDefLength(currentSpec);
            if (encodedLen > maxSinglePage)
            {
                return NotWritten($"{entry.Name}'s TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
            }
            byte[]? priorTdefPage = PinCopy(new PageSource(_cache, p.Overlay), table.FirstPage);
            if (priorTdefPage is null)
            {
                return NotWritten($"{entry.Name}'s TableDef page {table.FirstPage} could not be read");
            }
            byte[] tdefBytes = EncodeTableDefPreservingTail(currentSpec, priorTdefPage);
            if (!work.Apply(new PageEdit(table.FirstPage, new WholePage(tdefBytes), PageRole.Catalog)))
            {
                return work.NotWritten();
            }
        }

        // 4. Update T's MSysObjects.LvProp with AllowZeroLength=False, Required=False, AppendOnly=True on memoName
        //    and AppendOnly=True on ObjectValues("") (complex-fields-and-column-history-accdb page 58), and set host
        //    complex bit 0x00040000 on T's MSysObjects.Flags (r-fix-cat-txn/create-cx-history-accdb, r-q65 pgh0->pgh1, r-q68 pgh0->pgh1).
        UpdateAppendOnlyPropertyMaps(baseNames, baseMaps, memoName, isNewMemoColumn);
        List<uint> releasedAtClose = [];
        if (!ApplyObjectProperties(
            work,
            p.Overlay,
            allocator,
            entry.Root,
            [.. baseMaps],
            dateUpdateBits,
            releasedAtClose,
            explicitNames: baseNames,
            allowSharedLvalPage: true,
            updatedFlags: entry.Flags | ComplexHostTableFlag))
        {
            return work.NotWritten();
        }
        return BuildCompiledChange(work, p, allocator, releasedAtClose, reservedExtentPages: null, out extent, usePageCountFloorForBaseExtent: false);
    }

    private bool TryBuildComplexFlatTable(
        Work work,
        PrivateOverlay overlay,
        PageAllocator allocator,
        TableDefinition acesTable,
        byte[] keystream,
        string flatTableName,
        string hostTableName,
        string columnName,
        NewFieldType fieldType,
        uint sortInfo,
        ulong dateUpdateBits,
        out uint flatTdefPage)
    {
        flatTdefPage = 0;
        if (work.Allocate(allocator) is not { } tdefPage
            || work.Allocate(allocator) is not { } mapPage
            || work.Allocate(allocator) is not { } leaf0
            || work.Allocate(allocator) is not { } leaf1
            || work.Allocate(allocator) is not { } leaf2)
        {
            return false;
        }
        flatTdefPage = tdefPage;

        string idColName = Truncate64($"_{columnName}");
        string fkColName = Truncate64($"{hostTableName}_{columnName}");
        TableDefSpec flatSpec;
        uint[][] mapRows;
        string lvPropColName;
        if (fieldType is NewFieldType.ComplexText or NewFieldType.ComplexDecimal)
        {
            // r-q2-ado-misc/create-cx (7391ca9d) & r-fix-cat-txn/create-cx-types-accdb (4bc0cb15ada7):
            // dbComplexText(109) and dbComplexDecimal(108) both use VarCols=3 with variable Value column
            // (Text: Type=0x0A, Flags=0x02, Len=510, TypeInfo=sortInfo; Decimal: Type=0x10, Flags=0x02, Len=9, TypeInfo=0x00000012).
            byte valueNativeType = fieldType == NewFieldType.ComplexDecimal ? NativeTypes.Numeric : NativeTypes.Text;
            uint valueTypeInfo = fieldType == NewFieldType.ComplexDecimal ? 0x00000012u : sortInfo;
            ushort valueLength = fieldType == NewFieldType.ComplexDecimal ? (ushort)9 : (ushort)510;
            flatSpec = new TableDefSpec(
                TableType: UserTableType,
                RowCount: 0,
                AutoNumber: 0,
                MaxColumns: 3,
                VariableColumns: 3,
                OwnedMap: new RowLocator(mapPage, 0),
                FreeMap: new RowLocator(mapPage, 1),
                Columns:
                [
                    new(idColName, NativeTypes.Long, 2, 2, 0, 0, VariableColumnFlags, 0x08, 0, 4),
                    // ACE 16 writes FixedOffset=0 on the variable-slot-only complex FK scalar column (evidence/r-q2-ado-misc/create-cx 7391ca9d page 45).
                    new(fkColName, NativeTypes.Long, 1, 1, 0, 0, FlatFkScalarColumnFlags, 0x04, 0, 4),
                    new("Value", valueNativeType, 0, 0, 0, valueTypeInfo, VariableColumnFlags, 0x00, 0, valueLength),
                ],
                PhysicalIndexes:
                [
                    new([new(1, true, AscendingColumnFlags)], new RowLocator(mapPage, 2), leaf0, PrimaryKeyIndexFlags),
                    new([new(2, true, AscendingColumnFlags)], new RowLocator(mapPage, 3), leaf1, FlatSecondaryIndexFlags),
                    new([new(2, true, AscendingColumnFlags), new(0, true, AscendingColumnFlags)], new RowLocator(mapPage, 4), leaf2, PrimaryKeyIndexFlags),
                ],
                LogicalIndexes:
                [
                    new(idColName, 1, 1, 0x00),
                    new("IdxFKPrimaryScalar", 2, 2, 0x00),
                    new("MSysComplexPKIndex", 0, 0, 0x01),
                ],
                LvalColumnMaps: []);
            mapRows = [[], [], [leaf0], [leaf1], [leaf2]];
            lvPropColName = "Value";
        }
        else if (fieldType is NewFieldType.ComplexByte or NewFieldType.ComplexShort or NewFieldType.ComplexLong
            or NewFieldType.ComplexSingle or NewFieldType.ComplexDouble or NewFieldType.ComplexGuid)
        {
            // evidence/r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb (pgcx1 f_*_Nums)
            // and evidence/r-fix-cat-txn/create-cx-types-accdb (4bc0cb15ada7):
            // fixed scalar complex types (102..107) write fixed Value (Flags=0x03, off=0, sortInfo, len=1/2/4/4/8/16),
            // <Host>_<Col> (Flags=0x06, ext=0x04, var=0, len=4), and _<Col> (Flags=0x02, ext=0x08, var=1, len=4).
            (byte valueNativeType, ushort valueLength) = fieldType switch
            {
                NewFieldType.ComplexByte => (NativeTypes.Byte, (ushort)1),
                NewFieldType.ComplexShort => (NativeTypes.Integer, (ushort)2),
                NewFieldType.ComplexLong => (NativeTypes.Long, (ushort)4),
                NewFieldType.ComplexSingle => (NativeTypes.Single, (ushort)4),
                NewFieldType.ComplexDouble => (NativeTypes.Double, (ushort)8),
                _ => (NativeTypes.Guid, (ushort)16),
            };
            flatSpec = new TableDefSpec(
                TableType: UserTableType,
                RowCount: 0,
                AutoNumber: 0,
                MaxColumns: 3,
                VariableColumns: 2,
                OwnedMap: new RowLocator(mapPage, 0),
                FreeMap: new RowLocator(mapPage, 1),
                Columns:
                [
                    new(idColName, NativeTypes.Long, 2, 1, 0, 0, VariableColumnFlags, 0x08, 0, 4),
                    new(fkColName, NativeTypes.Long, 1, 0, 0, 0, FlatFkScalarColumnFlags, 0x04, 0, 4),
                    new("Value", valueNativeType, 0, 0, 0, sortInfo, FixedColumnFlags, 0x00, 0, valueLength),
                ],
                PhysicalIndexes:
                [
                    new([new(1, true, AscendingColumnFlags)], new RowLocator(mapPage, 2), leaf0, PrimaryKeyIndexFlags),
                    new([new(2, true, AscendingColumnFlags)], new RowLocator(mapPage, 3), leaf1, FlatSecondaryIndexFlags),
                    new([new(2, true, AscendingColumnFlags), new(0, true, AscendingColumnFlags)], new RowLocator(mapPage, 4), leaf2, PrimaryKeyIndexFlags),
                ],
                LogicalIndexes:
                [
                    new(idColName, 1, 1, 0x00),
                    new("IdxFKPrimaryScalar", 2, 2, 0x00),
                    new("MSysComplexPKIndex", 0, 0, 0x01),
                ],
                LvalColumnMaps: []);
            mapRows = [[], [], [leaf0], [leaf1], [leaf2]];
            lvPropColName = "Value";
        }
        else
        {
            flatSpec = new TableDefSpec(
                TableType: UserTableType,
                RowCount: 0,
                AutoNumber: 0,
                MaxColumns: 8,
                VariableColumns: 6,
                OwnedMap: new RowLocator(mapPage, 0),
                FreeMap: new RowLocator(mapPage, 1),
                Columns:
                [
                    new(idColName, NativeTypes.Long, 7, 5, 0, 0, VariableColumnFlags, 0x08, 0, 4),
                    new("FileData", NativeTypes.Ole, 0, 0, 0, sortInfo, VariableColumnFlags, 0x10, 0, 0),
                    new("FileFlags", NativeTypes.Long, 1, 1, 0, sortInfo, FixedColumnFlags, 0x10, 0, 4),
                    new("FileName", NativeTypes.Text, 2, 1, 0, sortInfo, VariableColumnFlags, 0x10, 0, 510),
                    new("FileTimeStamp", NativeTypes.DateTime, 3, 2, 0, sortInfo, FixedColumnFlags, 0x10, 4, 8),
                    new("FileType", NativeTypes.Text, 4, 2, 0, sortInfo, VariableColumnFlags, 0x10, 0, 510),
                    new("FileURL", NativeTypes.Memo, 5, 3, 0, sortInfo, VariableColumnFlags, 0x10, 0, 0),
                    new(fkColName, NativeTypes.Long, 6, 4, 0, 0, FlatFkScalarColumnFlags, 0x04, 0, 4),
                ],
                PhysicalIndexes:
                [
                    new([new(6, true, AscendingColumnFlags)], new RowLocator(mapPage, 6), leaf0, PrimaryKeyIndexFlags),
                    new([new(7, true, AscendingColumnFlags)], new RowLocator(mapPage, 7), leaf1, FlatSecondaryIndexFlags),
                    new([new(7, true, AscendingColumnFlags), new(2, true, AscendingColumnFlags)], new RowLocator(mapPage, 8), leaf2, PrimaryKeyIndexFlags),
                ],
                LogicalIndexes:
                [
                    new(idColName, 1, 1, 0x00),
                    new("IdxFKPrimaryScalar", 2, 2, 0x00),
                    new("MSysComplexPKIndex", 0, 0, 0x01),
                ],
                LvalColumnMaps:
                [
                    new(0, new RowLocator(mapPage, 2), new RowLocator(mapPage, 3)),
                    new(5, new RowLocator(mapPage, 4), new RowLocator(mapPage, 5)),
                ]);
            mapRows = [[], [], [], [], [], [], [leaf0], [leaf1], [leaf2]];
            lvPropColName = "FileData";
        }

        byte[] tdefBytes = new byte[_d.PageSize];
        TableDefEncoder.Encode(tdefBytes, flatSpec, _d);
        byte[] mapBytes = new byte[_d.PageSize];
        if (!TryInitializeMapPage(mapBytes, mapRows, out string? mapInitFail))
        {
            work.Fail($"{flatTableName} map page initialization failed: {mapInitFail}");
            return false;
        }

        if (!work.Apply(new PageEdit(tdefPage, new WholePage(tdefBytes), PageRole.Catalog))
            || !work.Apply(new PageEdit(mapPage, new WholePage(mapBytes), PageRole.Map))
            || !work.Apply(new PageEdit(leaf0, new WholePage(EmptyLeaf(tdefPage)), PageRole.Index))
            || !work.Apply(new PageEdit(leaf1, new WholePage(EmptyLeaf(tdefPage)), PageRole.Index))
            || !work.Apply(new PageEdit(leaf2, new WholePage(EmptyLeaf(tdefPage)), PageRole.Index)))
        {
            return false;
        }

        if (!InsertHiddenTableCatalogRows(work, allocator, acesTable, keystream, tdefPage, flatTableName, HiddenComplexTableFlags, dateUpdateBits, inheritableAces: true, out RowId objRow))
        {
            return false;
        }

        List<uint> unusedReleased = [];
        return ApplyObjectProperties(
            work,
            overlay,
            allocator,
            objRow,
            [new PropertyMap(PropertySectionKind.ColumnValues, lvPropColName, [DaoFieldRequired])],
            dateUpdateBits,
            unusedReleased,
            explicitNames: ["Required"],
            allowSharedLvalPage: true);
    }

    private bool CreateVersionHistoryTypeTable(
        Work work,
        PageAllocator allocator,
        TableDefinition acesTable,
        byte[] keystream,
        string vhTypeName,
        string modifiedColName,
        string memoName,
        ulong dateUpdateBits,
        out uint vhTypePage)
    {
        vhTypePage = 0;
        if (work.Allocate(allocator) is not { } tdefPage
            || work.Allocate(allocator) is not { } mapPage)
        {
            return false;
        }
        vhTypePage = tdefPage;

        TableDefSpec spec = new(
            TableType: UserTableType,
            RowCount: 0,
            AutoNumber: 0,
            MaxColumns: 2,
            VariableColumns: 2,
            OwnedMap: new RowLocator(mapPage, 0),
            FreeMap: new RowLocator(mapPage, 1),
            Columns:
            [
                // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 page 59),
                // evidence/r-fix-cat-txn/create-cx-history-accdb (f1375ec3f6.a1), and
                // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb (page 59):
                // MSysComplexTypeVH_* stores Modified_* at PhysicalNumber=1, VariableIndex=1, ColumnId=0
                // and the first Memo column at PhysicalNumber=0, VariableIndex=0, ColumnId=0 (LvalColumnMaps phys=0).
                new(modifiedColName, NativeTypes.DateTime, 1, 1, 0, 0, VariableColumnFlags, 0x00, 0, 8),
                new(memoName, NativeTypes.Memo, 0, 0, 0, 0, VariableColumnFlags, 0x00, 0, 0),
            ],
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: [new(0, new RowLocator(mapPage, 2), new RowLocator(mapPage, 3))]);

        byte[] tdefBytes = new byte[_d.PageSize];
        TableDefEncoder.Encode(tdefBytes, spec, _d);
        byte[] mapBytes = new byte[_d.PageSize];
        MapPages.Initialize(mapBytes, [[], [], [], []], _d);

        if (!work.Apply(new PageEdit(tdefPage, new WholePage(tdefBytes), PageRole.Catalog))
            || !work.Apply(new PageEdit(mapPage, new WholePage(mapBytes), PageRole.Map)))
        {
            return false;
        }
        return InsertHiddenTableCatalogRows(work, allocator, acesTable, keystream, tdefPage, vhTypeName, VersionHistoryComplexTypeFlags, dateUpdateBits, inheritableAces: false, out _);
    }

    private bool CreateVersionHistoryFlatTable(
        Work work,
        PageAllocator allocator,
        TableDefinition acesTable,
        byte[] keystream,
        string vhFlatName,
        string hostTableName,
        string vhColBase,
        string modifiedColName,
        string memoName,
        ulong dateUpdateBits,
        out uint vhFlatPage)
    {
        vhFlatPage = 0;
        if (work.Allocate(allocator) is not { } tdefPage
            || work.Allocate(allocator) is not { } mapPage
            || work.Allocate(allocator) is not { } leaf0
            || work.Allocate(allocator) is not { } leaf1)
        {
            return false;
        }
        vhFlatPage = tdefPage;

        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 page 61),
        // evidence/r-fix-cat-txn/create-cx-history-accdb (f1375ec3f6.a1), and
        // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb (page 61):
        // flat ID column & secondary logical index are named _VersionHistory_<GUID>, all columns use ColumnId=0 and FixedOffset=0.
        string idColName = Truncate64($"_{vhColBase}");
        string fkColName = Truncate64($"{hostTableName}_{vhColBase}");
        TableDefSpec spec = new(
            TableType: UserTableType,
            RowCount: 0,
            AutoNumber: 0,
            MaxColumns: 4,
            VariableColumns: 4,
            OwnedMap: new RowLocator(mapPage, 0),
            FreeMap: new RowLocator(mapPage, 1),
            Columns:
            [
                new(idColName, NativeTypes.Long, 3, 3, 0, 0, VariableColumnFlags, 0x08, 0, 4),
                new(modifiedColName, NativeTypes.DateTime, 0, 0, 0, 0, VariableColumnFlags, 0x00, 0, 8),
                new(memoName, NativeTypes.Memo, 1, 1, 0, 0, VariableColumnFlags, 0x00, 0, 0),
                new(fkColName, NativeTypes.Long, 2, 2, 0, 0, FlatFkScalarColumnFlags, 0x04, 0, 4),
            ],
            PhysicalIndexes:
            [
                new([new(2, true, AscendingColumnFlags)], new RowLocator(mapPage, 4), leaf0, PrimaryKeyIndexFlags),
                new([new(3, true, AscendingColumnFlags)], new RowLocator(mapPage, 5), leaf1, FlatSecondaryIndexFlags),
            ],
            LogicalIndexes:
            [
                new(idColName, 1, 1, 0x00),
                new("MSysComplexPKIndex", 0, 0, 0x01),
            ],
            LvalColumnMaps: [new(1, new RowLocator(mapPage, 2), new RowLocator(mapPage, 3))]);

        byte[] tdefBytes = new byte[_d.PageSize];
        TableDefEncoder.Encode(tdefBytes, spec, _d);
        byte[] mapBytes = new byte[_d.PageSize];
        if (!TryInitializeMapPage(mapBytes, [[], [], [], [], [leaf0], [leaf1]], out string? mapInitFail))
        {
            work.Fail($"{vhFlatName} map page initialization failed: {mapInitFail}");
            return false;
        }

        if (!work.Apply(new PageEdit(tdefPage, new WholePage(tdefBytes), PageRole.Catalog))
            || !work.Apply(new PageEdit(mapPage, new WholePage(mapBytes), PageRole.Map))
            || !work.Apply(new PageEdit(leaf0, new WholePage(EmptyLeaf(tdefPage)), PageRole.Index))
            || !work.Apply(new PageEdit(leaf1, new WholePage(EmptyLeaf(tdefPage)), PageRole.Index)))
        {
            return false;
        }
        return InsertHiddenTableCatalogRows(work, allocator, acesTable, keystream, tdefPage, vhFlatName, HiddenComplexTableFlags, dateUpdateBits, inheritableAces: true, out _);
    }

    private bool AppendMemoToExistingVersionHistoryTable(
        Work work,
        PageAllocator allocator,
        CatalogEntry tableEntry,
        TableDefinition def,
        string memoName,
        ushort? colIdExplicit,
        bool insertBeforeTrailingColumn,
        ulong dateUpdateBits)
    {
        if (TableDefEncoder.SpecOf(def, out string? specFail) is not { } spec)
        {
            work.Fail($"{tableEntry.Name}: {specFail}");
            return false;
        }
        if (def.FreeMap.Page != def.OwnedMap.Page || PinCopy(def.OwnedMap.Page) is not { } mapPage)
        {
            work.Fail($"{tableEntry.Name}'s maps are not on one map page");
            return false;
        }
        byte[] mapDry = mapPage.ToArray();
        ushort nextColId = colIdExplicit ?? (ushort)(spec.Columns.Max(c => c.ColumnId) + 1);
        if (!TryAppendLvalColumnToTableDef(work, allocator, mapDry, def.OwnedMap.Page, spec, memoName, nextColId, colIdExplicit, out TableDefSpec updatedSpec, out string? fail, insertBeforeTrailingColumn))
        {
            work.Fail(fail!);
            return false;
        }
        return WriteTableDefAndUpdateDate(work, allocator, tableEntry, def.FirstPage, updatedSpec, dateUpdateBits);
    }

    private bool TryAppendLvalColumnToTableDef(
        Work work,
        PageAllocator allocator,
        byte[] mapDry,
        uint mapPageNumber,
        TableDefSpec spec,
        string columnName,
        ushort nextColId,
        ushort? colIdExplicit,
        out TableDefSpec updatedSpec,
        out string? failure,
        bool insertBeforeTrailingColumn = false)
    {
        updatedSpec = spec;
        failure = null;
        if (spec.MaxColumns >= 255 || spec.MaxColumns < spec.Columns.Count)
        {
            failure = $"NotModelled.MaxColumnsLimit: MaxColumns={spec.MaxColumns} (Columns={spec.Columns.Count}) cannot accept another LVAL column";
            return false;
        }
        byte[] emptyInlineMap = MapDeclaration.EncodeInline(0, [], _d);
        if (!DataPages.TryAppendRow(mapDry, emptyInlineMap, _d, out byte ownedSlot, out failure)
            || !DataPages.TryAppendRow(mapDry, emptyInlineMap, _d, out byte freeSlot, out failure))
        {
            return false;
        }
        if (!work.Apply(new PageEdit(mapPageNumber, new DataPageAppendDelta(emptyInlineMap, ownedSlot, _d), PageRole.Map))
            || !work.Apply(new PageEdit(mapPageNumber, new DataPageAppendDelta(emptyInlineMap, freeSlot, _d), PageRole.Map)))
        {
            failure = "map page edit failed";
            return false;
        }
        ushort nextColNum = spec.MaxColumns;
        ushort colId = colIdExplicit ?? nextColId;
        var memoCol = new ColumnSpec(columnName, NativeTypes.Memo, nextColNum, spec.VariableColumns, colId, 0, VariableColumnFlags, 0x00, 0, 0);
        // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb (pg4 page 59 MSysComplexTypeVH_*,
        // page 61 f_*_VersionHistory_*): all columns carry ColumnId = 0, so SortColumnsForTableDef (which sorts by
        // (ColumnId, PhysicalNumber)) would scramble ACE 16's descriptor order. Preserve ACE's order directly:
        // MSysComplexTypeVH_* appends after existing memos ([Modified_*, Notes, NotesPre]); f_*_VersionHistory_*
        // inserts before the trailing <Host>_VersionHistory_* FK column ([_VersionHistory_*, Modified_*, Notes, NotesPre, T_VersionHistory_*]).
        IReadOnlyList<ColumnSpec> updatedColumns;
        if (colIdExplicit == 0)
        {
            updatedColumns = insertBeforeTrailingColumn && spec.Columns.Count > 0
                ? [.. spec.Columns.Take(spec.Columns.Count - 1), memoCol, spec.Columns[^1]]
                : [.. spec.Columns, memoCol];
        }
        else
        {
            updatedColumns = SortColumnsForTableDef([.. spec.Columns, memoCol]);
        }
        updatedSpec = spec with
        {
            MaxColumns = checked((ushort)(spec.MaxColumns + 1)),
            VariableColumns = checked((ushort)(spec.VariableColumns + 1)),
            Columns = updatedColumns,
            LvalColumnMaps = [.. spec.LvalColumnMaps, new LvalColumnMapSpec(nextColNum, new RowLocator(mapPageNumber, ownedSlot), new RowLocator(mapPageNumber, freeSlot))],
        };
        return true;
    }

    /// <summary>
    /// Insert the <c>MSysObjects</c> and <c>MSysACEs</c> rows for a hidden complex flat table (<c>f_*</c>, flags
    /// <c>0x800A0000</c>) or VersionHistory type table (<c>MSysComplexTypeVH_*</c>, flags <c>0x80030000</c>).
    /// ACE 16 writes <c>FInheritable = true</c> on <c>f_*</c> complex/VersionHistory flat tables and
    /// <c>FInheritable = false</c> on <c>MSysComplexTypeVH_*</c> type tables across all retained records
    /// (<c>evidence/r-cplx-rebuild/create-cx-types</c>, <c>evidence/r-cplx-rebuild/create-cx-attach</c>,
    /// <c>evidence/r-cplx-rebuild/create-cx-mv-text</c>, <c>evidence/r-q2-ado-misc/create-cx</c>,
    /// <c>evidence/r-fix-cat-txn/create-cx-history-accdb</c>,
    /// <c>evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb</c>,
    /// <c>evidence/r-q65-ready-gate/complex-fields-bookmark-and-appendonly-edges-accdb</c>,
    /// <c>evidence/r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb</c>, and
    /// <c>evidence/r-q73-lab-ready-gate/drop-table-after-drop-index-and-complex-drop-accdb</c>, page 41).
    /// </summary>
    private bool InsertHiddenTableCatalogRows(
        Work work,
        PageAllocator allocator,
        TableDefinition acesTable,
        byte[] keystream,
        uint tdefPage,
        string tableName,
        int flags,
        ulong dateUpdateBits,
        bool inheritableAces,
        out RowId objectRow)
    {
        TableDefinition objects = _catalog.ObjectTable;
        NativeValue[] row = new NativeValue[objects.Columns.Count];
        Array.Fill(row, NativeValue.Null);
        Set(objects, row, "Id", Long((int)tdefPage));
        Set(objects, row, "ParentId", Long(_catalog.TablesContainer!.Value));
        Set(objects, row, "Name", new NativeValue(NativeKind.Text) { Text = tableName });
        Set(objects, row, "Type", new NativeValue(NativeKind.Integer) { Integer = TableObjectType });
        Set(objects, row, "Flags", Long(flags));
        Set(objects, row, "DateCreate", new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits });
        Set(objects, row, "DateUpdate", new NativeValue(NativeKind.DateTime) { Bits = dateUpdateBits });
        Set(objects, row, "Owner", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(DefaultAdminSecurity.Admin, keystream) });
        if (!work.Insert(this, objects, row, out objectRow, extent: allocator.ExtentPages, externalAllocator: allocator))
        {
            return false;
        }
        foreach ((byte[] sid, int acm) in DefaultAdminSecurity.NewTableAces)
        {
            NativeValue[] ace = new NativeValue[acesTable.Columns.Count];
            Array.Fill(ace, NativeValue.Null);
            Set(acesTable, ace, "ObjectId", Long((int)tdefPage));
            Set(acesTable, ace, "SID", new NativeValue(NativeKind.Binary) { Bytes = DefaultAdminSecurity.Mask(sid, keystream) });
            Set(acesTable, ace, "ACM", Long(acm));
            Set(acesTable, ace, "FInheritable", new NativeValue(NativeKind.Boolean) { Boolean = inheritableAces });
            if (!work.Insert(this, acesTable, ace, out _, extent: allocator.ExtentPages, externalAllocator: allocator))
            {
                return false;
            }
        }
        return true;
    }

    private bool InsertMSysComplexColumnsRow(
        Work work,
        PageAllocator allocator,
        TableDefinition complexColsTable,
        int complexTypeObjectId,
        int flatTableId,
        int conceptualTableId,
        int complexId,
        string columnName)
    {
        NativeValue[] ccRow = new NativeValue[complexColsTable.Columns.Count];
        Array.Fill(ccRow, NativeValue.Null);
        Set(complexColsTable, ccRow, "ComplexTypeObjectID", Long(complexTypeObjectId));
        Set(complexColsTable, ccRow, "FlatTableID", Long(flatTableId));
        Set(complexColsTable, ccRow, "ConceptualTableID", Long(conceptualTableId));
        Set(complexColsTable, ccRow, "ComplexID", Long(complexId));
        Set(complexColsTable, ccRow, "ColumnName", new NativeValue(NativeKind.Text) { Text = columnName });
        return work.Insert(this, complexColsTable, ccRow, out _, extent: allocator.ExtentPages, externalAllocator: allocator);
    }

    private bool WriteTableDefAndUpdateDate(
        Work work,
        PageAllocator allocator,
        CatalogEntry entry,
        uint tdefPage,
        TableDefSpec updatedSpec,
        ulong dateUpdateBits,
        int? updatedFlags = null)
    {
        int maxSinglePage = _d.PageSize - _d.TableDef.ContinuationDataOffset;
        int encodedLen = EncodedTableDefLength(updatedSpec);
        if (encodedLen > maxSinglePage)
        {
            work.Fail($"{entry.Name}'s TableDef needs {encodedLen} bytes, exceeding one single-page TableDef ({maxSinglePage} bytes)");
            return false;
        }
        byte[]? priorPage = PinCopy(new PageSource(_cache, work.Overlay), tdefPage);
        if (priorPage is null)
        {
            work.Fail($"{entry.Name}'s TableDef page {tdefPage} could not be read");
            return false;
        }
        byte[] newTdefBytes = EncodeTableDefPreservingTail(updatedSpec, priorPage);
        return work.Apply(new PageEdit(tdefPage, new WholePage(newTdefBytes), PageRole.Catalog))
            && work.SetDateUpdate(this, entry, dateUpdateBits, allocator.ExtentPages, updatedFlags);
    }

    private static bool HasAppendOnlyEnabled(List<PropertyMap> maps, string memoName)
    {
        foreach (PropertyMap m in maps)
        {
            if (m.Kind == PropertySectionKind.ColumnValues
                && string.Equals(m.MapName, memoName, StringComparison.OrdinalIgnoreCase))
            {
                foreach (StoredProperty p in m.Properties)
                {
                    if (string.Equals(p.Name, "AppendOnly", StringComparison.Ordinal))
                    {
                        foreach (byte b in p.Payload)
                        {
                            if (b != 0)
                            {
                                return true;
                            }
                        }
                    }
                }
            }
        }
        return false;
    }

    private static void UpdateAppendOnlyPropertyMaps(List<string> names, List<PropertyMap> maps, string memoName, bool appendOnlyFirst)
    {
        foreach (string n in new[] { "AllowZeroLength", "Required", "AppendOnly" })
        {
            if (!names.Contains(n, StringComparer.Ordinal))
            {
                names.Add(n);
            }
        }
        int colIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ColumnValues && string.Equals(m.MapName, memoName, StringComparison.OrdinalIgnoreCase));
        List<StoredProperty> colProps = colIdx >= 0 ? [.. maps[colIdx].Properties] : [];
        if (appendOnlyFirst)
        {
            SetOrAddProp(colProps, DaoAppendOnlyTrue);
            SetOrAddProp(colProps, DaoFieldAllowZeroLengthFalse);
            SetOrAddProp(colProps, DaoFieldRequired);
        }
        else
        {
            SetOrAddProp(colProps, DaoFieldAllowZeroLengthFalse);
            SetOrAddProp(colProps, DaoFieldRequired);
            SetOrAddProp(colProps, DaoAppendOnlyTrue);
        }
        if (colIdx >= 0)
        {
            maps[colIdx] = new PropertyMap(PropertySectionKind.ColumnValues, maps[colIdx].MapName, colProps);
        }
        else
        {
            maps.Add(new PropertyMap(PropertySectionKind.ColumnValues, memoName, colProps));
        }

        int objIdx = maps.FindIndex(m => m.Kind == PropertySectionKind.ObjectValues && m.MapName.Length == 0);
        List<StoredProperty> objProps = objIdx >= 0 ? [.. maps[objIdx].Properties] : [];
        SetOrAddProp(objProps, DaoAppendOnlyTrue);
        var objMap = new PropertyMap(PropertySectionKind.ObjectValues, "", objProps);
        if (objIdx >= 0)
        {
            maps[objIdx] = objMap;
        }
        else
        {
            int insertAt = colIdx >= 0 ? colIdx + 1 : maps.Count;
            maps.Insert(insertAt, objMap);
        }
    }

    private static void SetOrAddProp(List<StoredProperty> props, StoredProperty prop)
    {
        int i = props.FindIndex(p => string.Equals(p.Name, prop.Name, StringComparison.Ordinal));
        if (i >= 0)
        {
            props[i] = prop;
        }
        else
        {
            props.Add(prop);
        }
    }

    private static IReadOnlyList<ColumnSpec> SortColumnsForTableDef(List<ColumnSpec> columns)
    {
        columns.Sort(static (a, b) =>
        {
            int c = a.ColumnId.CompareTo(b.ColumnId);
            return c != 0 ? c : a.PhysicalNumber.CompareTo(b.PhysicalNumber);
        });
        return columns;
    }

    private uint SortTypeInfo() =>
        (uint)_sortOrder.Identifier | ((uint)_sortOrder.Reserved << 16) | ((uint)(byte)_sortOrder.Version << 24);

    private static ushort NextUserColumnId(TableDefinition table)
    {
        int max = -1;
        foreach (ColumnDescriptor c in table.Columns)
        {
            if (c.TypeCode != NativeTypes.Complex || (c.ExtendedFlags & ComplexHiddenExtendedFlags) == 0)
            {
                max = Math.Max(max, c.ColumnId);
            }
        }
        return (ushort)(max + 1);
    }

    private static ushort NextUserColumnId(TableDefSpec spec)
    {
        int max = -1;
        foreach (ColumnSpec c in spec.Columns)
        {
            if (c.TypeCode != NativeTypes.Complex || (c.ExtendedFlags & ComplexHiddenExtendedFlags) == 0)
            {
                max = Math.Max(max, c.ColumnId);
            }
        }
        return (ushort)(max + 1);
    }

    private static ushort FixedEndOf(TableDefinition table)
    {
        int fixedEnd = 0;
        foreach (ColumnDescriptor c in table.Columns)
        {
            if (c.IsFixed && c.TypeCode != NativeTypes.Boolean)
            {
                fixedEnd = Math.Max(fixedEnd, c.FixedOffset + c.Length);
            }
        }
        return (ushort)fixedEnd;
    }

    private static ushort FixedEndOf(TableDefSpec spec)
    {
        int fixedEnd = 0;
        foreach (ColumnSpec c in spec.Columns)
        {
            if ((c.Flags & 0x01) != 0 && c.TypeCode != NativeTypes.Boolean)
            {
                fixedEnd = Math.Max(fixedEnd, c.FixedOffset + c.Length);
            }
        }
        return (ushort)fixedEnd;
    }

    private static string Truncate64(string name) => name.Length <= 64 ? name : name[..64];
}
