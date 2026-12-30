using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;

namespace CalcDb.Catalog;

/// <summary>One catalog object's identity projection (II-06 §2), copied out of its row; the row root is kept for preservation.</summary>
public sealed record CatalogEntry(int Id, int ParentId, string Name, short Type, int Flags, RowId Root)
{
    /// <summary>The raw LvProp payload, when present (an MR2 property blob, decoded lazily by the property grammar).</summary>
    public byte[]? Properties { get; init; }

    /// <summary>The exact DATE bits of DateCreate and DateUpdate (DAO TableDef DateCreated, LastUpdated), when the row has them.</summary>
    public ulong? DateCreateBits { get; init; }

    public ulong? DateUpdateBits { get; init; }

    /// <summary>The stored MSysObjects.Connect string for attached/linked objects (Type == 6), null when absent or local.</summary>
    public string? Connect { get; init; }

    /// <summary>The resolved backing database path stored in MSysObjects.Database for Access attached tables (Type == 6).</summary>
    public string? Database { get; init; }

    /// <summary>The source object name stored in MSysObjects.ForeignName for attached/linked tables (Type == 6).</summary>
    public string? ForeignName { get; init; }
}

/// <summary>A lookup result that never resolves ambiguity silently (II-06 §1).</summary>
public enum LookupKind
{
    Unique,
    Ambiguous,
    Absent,
}

public sealed record Lookup(LookupKind Kind, IReadOnlyList<CatalogEntry> Entries)
{
    public CatalogEntry Single => Kind == LookupKind.Unique ? Entries[0] : throw new InvalidOperationException($"Lookup is {Kind}.");
}

/// <summary>
/// The immutable catalog snapshot (II-06 §1): every object's identity, the discovered namespaces, and lookups by id and
/// by (parent, exact name). Name lookup here is exact code-unit equality; Access's identifier equality is a separately
/// evidenced rule (II-06 §1) and is not assumed.
/// </summary>
public sealed class CatalogSnapshot
{
    private readonly Dictionary<int, CatalogEntry> _byIdSingle;
    private readonly Dictionary<int, List<CatalogEntry>>? _byIdMulti;
    private readonly Dictionary<(int, string), CatalogEntry> _byNameSingle;
    private readonly Dictionary<(int, string), List<CatalogEntry>>? _byNameMulti;
    private readonly Dictionary<short, List<CatalogEntry>> _byType;

    internal CatalogSnapshot(TableDefinition objectTable, IReadOnlyList<CatalogEntry> entries, int? tablesContainer, IReadOnlyList<string> anomalies)
    {
        ObjectTable = objectTable;
        Entries = entries;
        TablesContainer = tablesContainer;
        Anomalies = anomalies;
        _byIdSingle = new Dictionary<int, CatalogEntry>(entries.Count);
        _byNameSingle = new Dictionary<(int, string), CatalogEntry>(entries.Count);
        _byType = new Dictionary<short, List<CatalogEntry>>(8);
        Dictionary<int, List<CatalogEntry>>? byIdMulti = null;
        Dictionary<(int, string), List<CatalogEntry>>? byNameMulti = null;
        for (int i = 0; i < entries.Count; i++)
        {
            CatalogEntry e = entries[i];
            if (byIdMulti is not null && byIdMulti.TryGetValue(e.Id, out List<CatalogEntry>? dupIds))
            {
                dupIds.Add(e);
            }
            else if (!_byIdSingle.TryAdd(e.Id, e))
            {
                byIdMulti ??= [];
                byIdMulti[e.Id] = [_byIdSingle[e.Id], e];
            }

            var nameKey = (e.ParentId, e.Name);
            if (byNameMulti is not null && byNameMulti.TryGetValue(nameKey, out List<CatalogEntry>? dupNames))
            {
                dupNames.Add(e);
            }
            else if (!_byNameSingle.TryAdd(nameKey, e))
            {
                byNameMulti ??= [];
                byNameMulti[nameKey] = [_byNameSingle[nameKey], e];
            }

            if (!_byType.TryGetValue(e.Type, out List<CatalogEntry>? typeList))
            {
                _byType[e.Type] = typeList = [];
            }
            typeList.Add(e);
        }
        _byIdMulti = byIdMulti;
        _byNameMulti = byNameMulti;
    }

    public TableDefinition ObjectTable { get; }

    public IReadOnlyList<CatalogEntry> Entries { get; }

    /// <summary>The Id of the discovered Tables container, or null when it was absent or ambiguous.</summary>
    public int? TablesContainer { get; }

    /// <summary>Audit anomalies (duplicate ids, ambiguous containers): kept as diagnostics, never resolved by choice.</summary>
    public IReadOnlyList<string> Anomalies { get; }

    public Lookup ById(int id)
    {
        if (_byIdMulti is not null && _byIdMulti.TryGetValue(id, out List<CatalogEntry>? multi))
        {
            return new Lookup(LookupKind.Ambiguous, multi);
        }
        return _byIdSingle.TryGetValue(id, out CatalogEntry? single)
            ? new Lookup(LookupKind.Unique, [single])
            : new Lookup(LookupKind.Absent, []);
    }

    public Lookup ByName(int parent, string exactName)
    {
        var key = (parent, exactName);
        if (_byNameMulti is not null && _byNameMulti.TryGetValue(key, out List<CatalogEntry>? multi))
        {
            return new Lookup(LookupKind.Ambiguous, multi);
        }
        return _byNameSingle.TryGetValue(key, out CatalogEntry? single)
            ? new Lookup(LookupKind.Unique, [single])
            : new Lookup(LookupKind.Absent, []);
    }

    /// <summary>All catalog entries with <see cref="CatalogEntry.Type"/> equal to <paramref name="objectType"/> in encounter order (O(1) bucket lookup).</summary>
    public IReadOnlyList<CatalogEntry> EntriesOfType(short objectType) =>
        _byType.TryGetValue(objectType, out List<CatalogEntry>? list) ? list : [];

    /// <summary>The local tables (type 1) in the Tables container.</summary>
    public IEnumerable<CatalogEntry> LocalTables(FormatDescriptor d) =>
        TablesContainer is int container ? EntriesOfType(d.Catalog.LocalTableType).Where(e => e.ParentId == container) : [];

    /// <summary>The attached (linked) tables (type 6) in the Tables container.</summary>
    public IEnumerable<CatalogEntry> AttachedTables() =>
        TablesContainer is int container ? EntriesOfType(6).Where(e => e.ParentId == container) : [];
}

/// <summary>Why a catalog could not be opened.</summary>
public enum CatalogFailureKind
{
    /// <summary>
    /// The catalog root page is not a TableDef: the pages are not plaintext under this profile, as in an encrypted
    /// database. Encryption is the later W-L1 capability; R-ENC-1 ENC-PROFILE decides its detection from file-visible
    /// fields. No page of such a file is interpreted as plaintext.
    /// </summary>
    NotPlaintext,

    /// <summary>A malformed or unexpected catalog structure (a bad row, a missing required field, a scan failure).</summary>
    Malformed,
}

public sealed record CatalogFailure(CatalogFailureKind Kind, string Detail)
{
    public override string ToString() => $"{Kind}: {Detail}";
}

/// <summary>BootstrapCatalog (II-06 §1): the object table from the profile's root, its rows through the ordinary ISAM scan.</summary>
public static class CatalogBootstrap
{
    public static CatalogSnapshot? Open(PageCache cache, FormatDescriptor d, ulong pageCount, out CatalogFailure? failure, bool readProperties = false, PrivateOverlay? overlay = null)
    {
        var source = new PageSource(cache, overlay);
        CatalogSnapshot? snapshot = Open(source, d, pageCount, out string? detail, readProperties);
        failure = detail is null ? null : new CatalogFailure(IsPlaintextRoot(source, d, pageCount) ? CatalogFailureKind.Malformed : CatalogFailureKind.NotPlaintext, detail);
        return snapshot;
    }

    /// <summary>
    /// Distinguishes a readable non-TableDef catalog root page (<see cref="CatalogFailureKind.NotPlaintext"/>) from a
    /// truncated or unreadable plaintext file (<see cref="CatalogFailureKind.Malformed"/>; BUG-REV-021).
    /// </summary>
    private static bool IsPlaintextRoot(PageSource source, FormatDescriptor d, ulong pageCount)
    {
        if (pageCount <= d.Catalog.ObjectTableRoot)
        {
            return true;
        }
        using PinLeaseResult pin = source.PinLease(d.Catalog.ObjectTableRoot);
        return !pin.Succeeded || pin.Bytes[d.DataPage.Kind.Offset] == 0x02;
    }

    private static readonly ConditionalWeakTable<PageCache, CatalogFragmentCache> s_fragmentCaches = new();

    private readonly record struct PageDependency(uint Page, ImageId Image, ulong Serial);

    private sealed class CatalogPageFragment
    {
        public CatalogPageFragment(
            ImageId pageImage,
            ulong pageSerial,
            ulong objectTableSerial,
            FormatDescriptor format,
            bool readProperties,
            CatalogEntry[] entries,
            PageDependency[]? lvalDeps)
        {
            PageImage = pageImage;
            PageSerial = pageSerial;
            ObjectTableSerial = objectTableSerial;
            Format = format;
            ReadProperties = readProperties;
            LvalDeps = lvalDeps;

            bool hasProperties = false;
            CatalogEntry[] owned = entries.Length == 0 ? [] : new CatalogEntry[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                CatalogEntry e = entries[i];
                if (e.Properties is { Length: > 0 } props)
                {
                    hasProperties = true;
                    owned[i] = e with { Properties = props.ToArray() };
                }
                else
                {
                    owned[i] = e;
                }
            }
            Entries = owned;
            HasAnyProperties = hasProperties;
        }

        public ImageId PageImage { get; }
        public ulong PageSerial { get; }
        public ulong ObjectTableSerial { get; }
        public FormatDescriptor Format { get; }
        public bool ReadProperties { get; }
        public CatalogEntry[] Entries { get; }
        public bool HasAnyProperties { get; }
        public PageDependency[]? LvalDeps { get; }

        public bool IsValid(
            ImageId pageImage,
            ulong pageSerial,
            ulong objectTableSerial,
            FormatDescriptor format,
            bool readProperties,
            PageCache cache)
        {
            if (PageImage != pageImage
                || PageSerial != pageSerial
                || ObjectTableSerial != objectTableSerial
                || !ReferenceEquals(Format, format)
                || ReadProperties != readProperties)
            {
                return false;
            }
            if (LvalDeps is { Length: > 0 } deps)
            {
                for (int i = 0; i < deps.Length; i++)
                {
                    PageDependency dep = deps[i];
                    if (cache.CurrentImage(dep.Page) != dep.Image
                        || cache.StructuralCommitSerial(dep.Page) != dep.Serial)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        public void CopyForSnapshot(List<CatalogEntry> destination)
        {
            if (!HasAnyProperties)
            {
                destination.AddRange(Entries);
                return;
            }
            for (int i = 0; i < Entries.Length; i++)
            {
                CatalogEntry e = Entries[i];
                destination.Add(e.Properties is { Length: > 0 } props
                    ? e with { Properties = props.ToArray() }
                    : e);
            }
        }
    }

    /// <summary>
    /// Per-cache immutable catalog-page fragment store (Wave 23D): caches decoded single-page <c>MSysObjects</c>
    /// <see cref="TableDefinition"/> and per-data-page <see cref="CatalogEntry"/> fragments keyed by exact page
    /// <see cref="ImageId"/>, <see cref="PageCache.StructuralCommitSerial"/>, and single-row LVAL page dependencies so
    /// successive DDL reloads skip re-decoding unchanged catalog pages. Because only <c>TableDefCountsDelta</c> has
    /// <see cref="IPageDelta.PreservesTableDefMapLocators"/> = <see langword="true"/>, unchanged data-page fragments
    /// remain valid across count-only <c>MSysObjects</c> updates while the <see cref="TableDefinition"/> itself is
    /// re-decoded whenever its root <see cref="ImageId"/> changes.
    /// </summary>
    private sealed class CatalogFragmentCache
    {
        private struct PageSlot
        {
            public CatalogPageFragment? WithoutProperties;
            public CatalogPageFragment? WithProperties;
        }

        private readonly Lock _lock = new();
        private ImageId _tdefImage;
        private ulong _tdefSerial;
        private FormatDescriptor? _tdefFormat;
        private TableDefinition? _tdef;
        private readonly Dictionary<uint, PageSlot> _pages = [];

        public TableDefinition? TryGetObjectTable(ImageId image, ulong serial, FormatDescriptor d)
        {
            lock (_lock)
            {
                return _tdef is not null
                    && _tdefImage == image
                    && _tdefSerial == serial
                    && ReferenceEquals(_tdefFormat, d)
                        ? _tdef
                        : null;
            }
        }

        public TableDefinition SetObjectTable(ImageId image, ulong serial, FormatDescriptor d, TableDefinition table)
        {
            TableDefinition frozen = FreezeTableDefinition(table);
            lock (_lock)
            {
                if (_tdef is not null && (_tdefSerial != serial || !ReferenceEquals(_tdefFormat, d)))
                {
                    _pages.Clear();
                }
                _tdefImage = image;
                _tdefSerial = serial;
                _tdefFormat = d;
                _tdef = frozen;
            }
            return frozen;
        }

        public CatalogPageFragment? TryGetPage(
            uint pageNumber,
            ImageId pageImage,
            ulong pageSerial,
            ulong objectTableSerial,
            FormatDescriptor d,
            bool readProperties,
            PageCache cache)
        {
            CatalogPageFragment? fragment;
            lock (_lock)
            {
                if (!_pages.TryGetValue(pageNumber, out PageSlot slot))
                {
                    return null;
                }
                fragment = readProperties ? slot.WithProperties : slot.WithoutProperties;
                if (fragment is null)
                {
                    return null;
                }
            }
            return fragment.IsValid(pageImage, pageSerial, objectTableSerial, d, readProperties, cache)
                ? fragment
                : null;
        }

        public void SetPage(uint pageNumber, CatalogPageFragment fragment)
        {
            lock (_lock)
            {
                _pages.TryGetValue(pageNumber, out PageSlot slot);
                if (fragment.ReadProperties)
                {
                    slot.WithProperties = fragment;
                }
                else
                {
                    slot.WithoutProperties = fragment;
                }
                _pages[pageNumber] = slot;
            }
        }

        public void RemovePage(uint pageNumber)
        {
            lock (_lock)
            {
                _pages.Remove(pageNumber);
            }
        }

        public void PruneUnownedPages(IReadOnlyList<uint> ownedPages)
        {
            lock (_lock)
            {
                if (_pages.Count <= ownedPages.Count)
                {
                    return;
                }
                HashSet<uint> owned = new(ownedPages.Count);
                for (int i = 0; i < ownedPages.Count; i++)
                {
                    owned.Add(ownedPages[i]);
                }
                List<uint>? stale = null;
                foreach (uint page in _pages.Keys)
                {
                    if (!owned.Contains(page))
                    {
                        stale ??= [];
                        stale.Add(page);
                    }
                }
                if (stale is not null)
                {
                    for (int i = 0; i < stale.Count; i++)
                    {
                        _pages.Remove(stale[i]);
                    }
                }
            }
        }

        private static TableDefinition FreezeTableDefinition(TableDefinition table) =>
            table with
            {
                Segments = ImmutableArray.CreateRange(table.Segments),
                Columns = ImmutableArray.CreateRange(table.Columns),
                PhysicalIndexes = ImmutableArray.CreateRange(table.PhysicalIndexes),
                LogicalIndexes = ImmutableArray.CreateRange(table.LogicalIndexes),
                LongValueMaps = ImmutableArray.CreateRange(table.LongValueMaps),
            };
    }

    private static CatalogSnapshot? Open(PageSource source, FormatDescriptor d, ulong pageCount, out string? failure, bool readProperties)
    {
        failure = null;
        uint root = d.Catalog.ObjectTableRoot;
        bool useCache = source.Overlay is null && !source.HasWorkingPages;
        PageCache cache = source.Cache;
        CatalogFragmentCache? fragmentCache = useCache ? s_fragmentCaches.GetOrCreateValue(cache) : null;

        TableDefinition? objectTable = null;
        ulong objectTableSerial = 0;
        bool objectTableCacheable = false;
        if (useCache)
        {
            ulong rootSerialBefore = cache.StructuralCommitSerial(root);
            ImageId rootImageHint = cache.CurrentImage(root);
            TableDefinition? cachedTdef = rootImageHint != default
                ? fragmentCache!.TryGetObjectTable(rootImageHint, rootSerialBefore, d)
                : null;
            if (cachedTdef is not null)
            {
                objectTable = cachedTdef;
                objectTableSerial = rootSerialBefore;
                objectTableCacheable = true;
            }
            else
            {
                // Pin the root page directly so we bind the decoded TableDefinition to the exact ImageId whose bytes
                // were copied, preventing a concurrent count-only publication from poisoning the cache (Wave 23D M1).
                ImageId pinnedRootImage = default;
                byte[]? rootBytes = null;
                using (PinLeaseResult rootPin = source.PinLease(root))
                {
                    if (rootPin.Succeeded)
                    {
                        pinnedRootImage = rootPin.Image;
                        rootBytes = rootPin.Bytes.ToArray();
                    }
                }
                TableDefSegmentView? view = TableDefSegmentView.Open(
                    root,
                    p => p == root && rootBytes is not null ? rootBytes : Page(source, p),
                    d,
                    64,
                    out string? viewFailure);
                if (view is null)
                {
                    failure = "object table: " + viewFailure;
                    return null;
                }
                objectTable = TableDefDecoder.Decode(view, root, d, out string? decodeFailure);
                if (objectTable is null)
                {
                    failure = "object table: " + decodeFailure;
                    return null;
                }
                ulong rootSerialAfter = cache.StructuralCommitSerial(root);
                if (objectTable.Segments.Count == 1
                    && rootSerialBefore == rootSerialAfter
                    && pinnedRootImage != default
                    && cache.CurrentImage(root) == pinnedRootImage)
                {
                    objectTable = fragmentCache!.SetObjectTable(pinnedRootImage, rootSerialAfter, d, objectTable);
                    objectTableSerial = rootSerialAfter;
                    objectTableCacheable = true;
                }
            }
        }
        else
        {
            TableDefSegmentView? view = TableDefSegmentView.Open(root, p => Page(source, p), d, 64, out string? viewFailure);
            if (view is null)
            {
                failure = "object table: " + viewFailure;
                return null;
            }
            objectTable = TableDefDecoder.Decode(view, root, d, out string? decodeFailure);
            if (objectTable is null)
            {
                failure = "object table: " + decodeFailure;
                return null;
            }
        }

        // Bind the required projection by name and native type from the object table's own descriptor.
        ColumnDescriptor? idCol = null;
        ColumnDescriptor? parentCol = null;
        ColumnDescriptor? nameCol = null;
        ColumnDescriptor? typeCol = null;
        ColumnDescriptor? flagsCol = null;
        IReadOnlyList<ColumnDescriptor> objCols = objectTable.Columns;
        foreach ((string reqName, byte reqType) in d.Catalog.RequiredFields)
        {
            ColumnDescriptor? matched = null;
            int matchCount = 0;
            for (int cIdx = 0; cIdx < objCols.Count; cIdx++)
            {
                if (objCols[cIdx].Name == reqName)
                {
                    matched = objCols[cIdx];
                    matchCount++;
                }
            }
            if (matchCount != 1 || matched!.TypeCode != reqType)
            {
                failure = $"object table: required field {reqName} (type {reqType}) is {(matchCount == 0 ? "missing" : matchCount > 1 ? "ambiguous" : $"of type {matched!.TypeCode}")}";
                return null;
            }
            switch (reqName)
            {
                case "Id": idCol = matched; break;
                case "ParentId": parentCol = matched; break;
                case "Name": nameCol = matched; break;
                case "Type": typeCol = matched; break;
                case "Flags": flagsCol = matched; break;
            }
        }
        if (idCol is null || parentCol is null || nameCol is null || typeCol is null || flagsCol is null)
        {
            failure = "object table: missing required catalog column";
            return null;
        }
        ColumnDescriptor? lvProp = null;
        int lvPropCount = 0;
        ColumnDescriptor? dateCreate = null;
        int dateCreateCount = 0;
        ColumnDescriptor? dateUpdate = null;
        int dateUpdateCount = 0;
        ColumnDescriptor? connectCol = null;
        int connectCount = 0;
        ColumnDescriptor? databaseCol = null;
        int databaseCount = 0;
        ColumnDescriptor? foreignNameCol = null;
        int foreignNameCount = 0;
        for (int cIdx = 0; cIdx < objCols.Count; cIdx++)
        {
            ColumnDescriptor c = objCols[cIdx];
            if (c.Name == "LvProp") { lvProp = c; lvPropCount++; }
            else if (c.Name == "DateCreate" && c.TypeCode == NativeTypes.DateTime) { dateCreate = c; dateCreateCount++; }
            else if (c.Name == "DateUpdate" && c.TypeCode == NativeTypes.DateTime) { dateUpdate = c; dateUpdateCount++; }
            else if (c.Name == "Connect" && c.TypeCode == NativeTypes.Memo) { connectCol = c; connectCount++; }
            else if (c.Name == "Database" && c.TypeCode == NativeTypes.Memo) { databaseCol = c; databaseCount++; }
            else if (c.Name == "ForeignName" && c.TypeCode == NativeTypes.Text) { foreignNameCol = c; foreignNameCount++; }
        }
        string? duplicateOptionalName =
            lvPropCount > 1 ? "LvProp"
            : dateCreateCount > 1 ? "DateCreate"
            : dateUpdateCount > 1 ? "DateUpdate"
            : connectCount > 1 ? "Connect"
            : databaseCount > 1 ? "Database"
            : foreignNameCount > 1 ? "ForeignName"
            : null;
        if (duplicateOptionalName is not null)
        {
            failure = $"object table: duplicate optional catalog column '{duplicateOptionalName}'";
            return null;
        }

        int initialEntriesCap = (int)Math.Clamp(objectTable.RowCount, 16, 65_536);
        var entries = new List<CatalogEntry>(initialEntriesCap);
        if (objectTableCacheable)
        {
            var failures = new List<TraversalFailure>();
            IReadOnlyList<uint>? ownedPages = UsageMaps.Pages(source, d, objectTable.OwnedMap, pageCount, out TraversalFailure? mapFailure);
            if (ownedPages is null)
            {
                failures.Add(mapFailure!);
                failure = "object table scan: " + string.Join("; ", failures.Select(f => $"{f.At}: {f.Predicate}"));
                return null;
            }
            for (int pIdx = 0; pIdx < ownedPages.Count; pIdx++)
            {
                uint pageNumber = ownedPages[pIdx];
                ulong pageSerialBefore = cache.StructuralCommitSerial(pageNumber);
                int fallbackSlots = -1;
                using (PinLeaseResult pagePin = source.PinLease(pageNumber))
                {
                    if (!pagePin.Succeeded)
                    {
                        failures.Add(new TraversalFailure($"page {pageNumber} could not be pinned", new RowId(pageNumber, 0)));
                        continue;
                    }
                    ReadOnlySpan<byte> pageBytes = pagePin.Bytes;
                    if (pageBytes[0] != 0x01 || DataPages.IsLvalPage(pageBytes, d) || d.DataPage.Owner.Read(pageBytes) != objectTable.FirstPage)
                    {
                        continue;
                    }
                    ulong pageSerialAfter = cache.StructuralCommitSerial(pageNumber);
                    ImageId pageImage = pagePin.Image;
                    if (pageSerialBefore == pageSerialAfter
                        && fragmentCache!.TryGetPage(pageNumber, pageImage, pageSerialAfter, objectTableSerial, d, readProperties, cache) is { } cachedFragment)
                    {
                        cachedFragment.CopyForSnapshot(entries);
                        continue;
                    }

                    int slots = Math.Min((int)d.DataPage.RowCount.Read(pageBytes), d.DataPage.ReaderSlotCapacity);
                    // Pre-check slots so any live overflow row or corrupt slot releases pagePin before per-row
                    // resolution, preserving 1-frame overflow cache support (Wave 23D M2) and identical failure accumulation (m5).
                    for (int s = 0; s < slots; s++)
                    {
                        SlotView? slotCheck = DataPages.CheckedSlot(pageBytes, s, d, out _);
                        if (slotCheck is not { } svCheck || (!svCheck.Deleted && svCheck.Overflow))
                        {
                            fallbackSlots = slots;
                            break;
                        }
                    }

                    if (fallbackSlots < 0)
                    {
                        List<CatalogEntry> pageEntries = new(slots);
                        List<PageDependency>? lvalDeps = null;
                        bool pageCacheable = pageSerialBefore == pageSerialAfter;
                        for (int s = 0; s < slots; s++)
                        {
                            RowId rootId = new(pageNumber, (byte)s);
                            SlotView sv = DataPages.CheckedSlot(pageBytes, s, d, out _)!.Value;
                            if (sv.Deleted)
                            {
                                continue;
                            }
                            ReadOnlySpan<byte> rowBody = pageBytes.Slice(sv.Start, sv.Length);
                            if (!RowEnvelope.TryOpen(rowBody, d, out RowEnvelope env, out string? envFail))
                            {
                                failure = $"object table row {rootId}: {envFail}";
                                return null;
                            }
                            int knownFixedEnd = objectTable.KnownFixedEnd(env.ColumnCount, d);
                            NativeValue id = FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, idCol, source, d);
                            if (id.Kind == NativeKind.Failed) { failure = $"object table row {rootId}: {id.Failure}"; return null; }
                            NativeValue parent = FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, parentCol, source, d);
                            if (parent.Kind == NativeKind.Failed) { failure = $"object table row {rootId}: {parent.Failure}"; return null; }
                            NativeValue name = FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, nameCol, source, d);
                            if (name.Kind == NativeKind.Failed) { failure = $"object table row {rootId}: {name.Failure}"; return null; }
                            NativeValue type = FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, typeCol, source, d);
                            if (type.Kind == NativeKind.Failed) { failure = $"object table row {rootId}: {type.Failure}"; return null; }
                            NativeValue flags = FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, flagsCol, source, d);
                            if (flags.Kind == NativeKind.Failed) { failure = $"object table row {rootId}: {flags.Failure}"; return null; }

                            NativeValue? props = null;
                            if (readProperties && lvProp is not null)
                            {
                                if (!TryTrackSinglePageLvalBefore(rowBody, in env, knownFixedEnd, lvProp, cache, out uint lvPage, out ImageId lvImgBefore, out ulong lvSerBefore, out bool depTrackable))
                                {
                                    pageCacheable = false;
                                }
                                NativeValue propVal = FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, lvProp, source, d);
                                if (propVal.Kind == NativeKind.Failed)
                                {
                                    failure = $"object table row {rootId} LvProp: {propVal.Failure}";
                                    return null;
                                }
                                props = propVal;
                                if (pageCacheable && depTrackable && lvPage != 0)
                                {
                                    if (!TryConfirmSinglePageLvalAfter(lvPage, lvImgBefore, lvSerBefore, cache, ref lvalDeps))
                                    {
                                        pageCacheable = false;
                                    }
                                }
                            }

                            string? connect = null;
                            string? database = null;
                            string? foreignName = null;
                            if ((short)type.Integer == 6)
                            {
                                if (connectCol is not null)
                                {
                                    if (!TryTrackSinglePageLvalBefore(rowBody, in env, knownFixedEnd, connectCol, cache, out uint lvPage, out ImageId lvImgBefore, out ulong lvSerBefore, out bool depTrackable))
                                    {
                                        pageCacheable = false;
                                    }
                                    NativeValue v = FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, connectCol, source, d);
                                    if (v.Kind == NativeKind.Failed) { failure = $"object table row {rootId} Connect: {v.Failure}"; return null; }
                                    connect = v.Kind == NativeKind.Text ? v.Text : null;
                                    if (pageCacheable && depTrackable && lvPage != 0 && !TryConfirmSinglePageLvalAfter(lvPage, lvImgBefore, lvSerBefore, cache, ref lvalDeps))
                                    {
                                        pageCacheable = false;
                                    }
                                }
                                if (databaseCol is not null)
                                {
                                    if (!TryTrackSinglePageLvalBefore(rowBody, in env, knownFixedEnd, databaseCol, cache, out uint lvPage, out ImageId lvImgBefore, out ulong lvSerBefore, out bool depTrackable))
                                    {
                                        pageCacheable = false;
                                    }
                                    NativeValue v = FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, databaseCol, source, d);
                                    if (v.Kind == NativeKind.Failed) { failure = $"object table row {rootId} Database: {v.Failure}"; return null; }
                                    database = v.Kind == NativeKind.Text ? v.Text : null;
                                    if (pageCacheable && depTrackable && lvPage != 0 && !TryConfirmSinglePageLvalAfter(lvPage, lvImgBefore, lvSerBefore, cache, ref lvalDeps))
                                    {
                                        pageCacheable = false;
                                    }
                                }
                                if (foreignNameCol is not null)
                                {
                                    NativeValue v = FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, foreignNameCol, source, d);
                                    if (v.Kind == NativeKind.Failed) { failure = $"object table row {rootId} ForeignName: {v.Failure}"; return null; }
                                    foreignName = v.Kind == NativeKind.Text ? v.Text : null;
                                }
                            }
                            NativeValue? created = dateCreate is null ? null : FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, dateCreate, source, d);
                            NativeValue? updated = dateUpdate is null ? null : FieldDecoder.ReadFromBody(rowBody, in env, knownFixedEnd, dateUpdate, source, d);
                            pageEntries.Add(new CatalogEntry((int)id.Integer, (int)parent.Integer, name.Text ?? "", (short)type.Integer, (int)flags.Integer, rootId)
                            {
                                Properties = props?.Bytes,
                                DateCreateBits = created is { Kind: NativeKind.DateTime } c ? c.Bits : null,
                                DateUpdateBits = updated is { Kind: NativeKind.DateTime } u ? u.Bits : null,
                                Connect = connect,
                                Database = database,
                                ForeignName = foreignName,
                            });
                        }

                        if (pageCacheable
                            && (cache.StructuralCommitSerial(pageNumber) != pageSerialAfter
                                || cache.CurrentImage(pageNumber) != pageImage))
                        {
                            pageCacheable = false;
                        }

                        CatalogEntry[] pageEntriesArr = pageEntries.Count == 0 ? [] : [.. pageEntries];
                        if (pageCacheable)
                        {
                            fragmentCache!.SetPage(pageNumber, new CatalogPageFragment(
                                pageImage,
                                pageSerialAfter,
                                objectTableSerial,
                                d,
                                readProperties,
                                pageEntriesArr,
                                lvalDeps is { Count: > 0 } ? [.. lvalDeps] : null));
                        }
                        else
                        {
                            fragmentCache!.RemovePage(pageNumber);
                        }
                        entries.AddRange(pageEntriesArr);
                    }
                }

                if (fallbackSlots >= 0)
                {
                    fragmentCache!.RemovePage(pageNumber);
                    for (int s = 0; s < fallbackSlots; s++)
                    {
                        using RowView? resolvedRow = RowResolver.Resolve(source, d, new RowId(pageNumber, (byte)s), out TraversalFailure? resolveFail);
                        if (resolveFail is not null)
                        {
                            failures.Add(resolveFail);
                        }
                        if (resolvedRow is not { } live)
                        {
                            continue;
                        }
                        if (!TryDecodeCatalogEntryFromRow(live, objectTable, source, d, readProperties, idCol, parentCol, nameCol, typeCol, flagsCol, lvProp, dateCreate, dateUpdate, connectCol, databaseCol, foreignNameCol, out CatalogEntry? decodedEntry, out failure))
                        {
                            return null;
                        }
                        entries.Add(decodedEntry!);
                    }
                }
            }
            if (failures.Count > 0)
            {
                failure = "object table scan: " + string.Join("; ", failures.Select(f => $"{f.At}: {f.Predicate}"));
                return null;
            }
            fragmentCache!.PruneUnownedPages(ownedPages);
        }
        else
        {
            var failures = new List<TraversalFailure>();
            foreach (RowView row in RowResolver.Scan(source, d, objectTable, pageCount, failures))
            {
                using (row)
                {
                    if (!TryDecodeCatalogEntryFromRow(row, objectTable, source, d, readProperties, idCol, parentCol, nameCol, typeCol, flagsCol, lvProp, dateCreate, dateUpdate, connectCol, databaseCol, foreignNameCol, out CatalogEntry? decoded, out failure))
                    {
                        return null;
                    }
                    entries.Add(decoded!);
                }
            }
            if (failures.Count > 0)
            {
                failure = "object table scan: " + string.Join("; ", failures.Select(f => $"{f.At}: {f.Predicate}"));
                return null;
            }
        }

        // Single-pass anomaly and Tables container detection without LINQ GroupBy/Where allocations (Wave 23D).
        var anomalies = new List<string>();
        var idCounts = new Dictionary<int, int>(entries.Count);
        bool anyDuplicateId = false;
        int containerCount = 0;
        int containerId = 0;
        int topLevelParent = d.Catalog.TopLevelParent;
        string tablesContainerName = d.Catalog.TablesContainerName;
        for (int i = 0; i < entries.Count; i++)
        {
            CatalogEntry e = entries[i];
            if (idCounts.TryGetValue(e.Id, out int cnt))
            {
                idCounts[e.Id] = cnt + 1;
                anyDuplicateId = true;
            }
            else
            {
                idCounts[e.Id] = 1;
            }
            if (e.ParentId == topLevelParent && e.Name == tablesContainerName)
            {
                containerCount++;
                containerId = e.Id;
            }
        }
        if (anyDuplicateId)
        {
            var emitted = new HashSet<int>();
            for (int i = 0; i < entries.Count; i++)
            {
                int dupId = entries[i].Id;
                if (idCounts[dupId] > 1 && emitted.Add(dupId))
                {
                    anomalies.Add($"id {dupId} is shared by {idCounts[dupId]} rows");
                }
            }
        }
        if (containerCount != 1)
        {
            anomalies.Add($"{containerCount} '{tablesContainerName}' containers under the top-level parent");
        }
        return new CatalogSnapshot(objectTable, entries, containerCount == 1 ? containerId : null, anomalies);
    }

    private static bool TryTrackSinglePageLvalBefore(
        ReadOnlySpan<byte> rowBody,
        in RowEnvelope env,
        int knownFixedEnd,
        ColumnDescriptor col,
        PageCache cache,
        out uint lvPage,
        out ImageId imgBefore,
        out ulong serialBefore,
        out bool trackable)
    {
        lvPage = 0;
        imgBefore = default;
        serialBefore = 0;
        trackable = true;
        if (!col.UsesLongValueStorage || col.PhysicalNumber >= env.ColumnCount || !env.MaskBit(col.PhysicalNumber))
        {
            return true;
        }
        FieldRead fr = env.ReadField(col, knownFixedEnd);
        if (fr.Outcome != FieldOutcome.Bytes)
        {
            return true;
        }
        ReadOnlySpan<byte> field = rowBody[fr.Start..fr.End];
        if (field.Length < LongValuePlan.DefinitionBytes)
        {
            trackable = false;
            return false;
        }
        uint formBits = BinaryPrimitives.ReadUInt32LittleEndian(field) & 0xC0000000u;
        if (formBits == 0x80000000u)
        {
            return true; // inline LVAL: fully self-contained in the data page
        }
        if (formBits == 0x40000000u)
        {
            RowLocator loc = RowLocator.Decode(field.Slice(4, 4));
            if (loc.Page == 0)
            {
                trackable = false;
                return false;
            }
            lvPage = loc.Page;
            imgBefore = cache.CurrentImage(lvPage);
            serialBefore = cache.StructuralCommitSerial(lvPage);
            return true;
        }
        trackable = false;
        return false; // chained or unrecognized LVAL
    }

    private static bool TryConfirmSinglePageLvalAfter(
        uint lvPage,
        ImageId imgBefore,
        ulong serialBefore,
        PageCache cache,
        ref List<PageDependency>? deps)
    {
        ImageId imgAfter = cache.CurrentImage(lvPage);
        ulong serialAfter = cache.StructuralCommitSerial(lvPage);
        if (imgAfter == default || (imgBefore != default && imgAfter != imgBefore) || serialAfter != serialBefore)
        {
            return false;
        }
        deps ??= [];
        for (int i = 0; i < deps.Count; i++)
        {
            if (deps[i].Page == lvPage)
            {
                return deps[i].Image == imgAfter && deps[i].Serial == serialAfter;
            }
        }
        deps.Add(new PageDependency(lvPage, imgAfter, serialAfter));
        return true;
    }

    private static bool TryDecodeCatalogEntryFromRow(
        RowView row,
        TableDefinition objectTable,
        PageSource source,
        FormatDescriptor d,
        bool readProperties,
        ColumnDescriptor idCol,
        ColumnDescriptor parentCol,
        ColumnDescriptor nameCol,
        ColumnDescriptor typeCol,
        ColumnDescriptor flagsCol,
        ColumnDescriptor? lvProp,
        ColumnDescriptor? dateCreate,
        ColumnDescriptor? dateUpdate,
        ColumnDescriptor? connectCol,
        ColumnDescriptor? databaseCol,
        ColumnDescriptor? foreignNameCol,
        out CatalogEntry? entry,
        out string? failure)
    {
        entry = null;
        failure = null;
        NativeValue id = FieldDecoder.Read(row, objectTable, idCol, source, d);
        if (id.Kind == NativeKind.Failed) { failure = $"object table row {row.Root}: {id.Failure}"; return false; }
        NativeValue parent = FieldDecoder.Read(row, objectTable, parentCol, source, d);
        if (parent.Kind == NativeKind.Failed) { failure = $"object table row {row.Root}: {parent.Failure}"; return false; }
        NativeValue name = FieldDecoder.Read(row, objectTable, nameCol, source, d);
        if (name.Kind == NativeKind.Failed) { failure = $"object table row {row.Root}: {name.Failure}"; return false; }
        NativeValue type = FieldDecoder.Read(row, objectTable, typeCol, source, d);
        if (type.Kind == NativeKind.Failed) { failure = $"object table row {row.Root}: {type.Failure}"; return false; }
        NativeValue flags = FieldDecoder.Read(row, objectTable, flagsCol, source, d);
        if (flags.Kind == NativeKind.Failed) { failure = $"object table row {row.Root}: {flags.Failure}"; return false; }
        NativeValue? props = readProperties && lvProp is not null ? FieldDecoder.Read(row, objectTable, lvProp, source, d) : null;
        if (props is { Kind: NativeKind.Failed } failedProps)
        {
            failure = $"object table row {row.Root} LvProp: {failedProps.Failure}";
            return false;
        }
        string? connect = null;
        string? database = null;
        string? foreignName = null;
        if ((short)type.Integer == 6)
        {
            if (connectCol is not null)
            {
                NativeValue v = FieldDecoder.Read(row, objectTable, connectCol, source, d);
                if (v.Kind == NativeKind.Failed) { failure = $"object table row {row.Root} Connect: {v.Failure}"; return false; }
                connect = v.Kind == NativeKind.Text ? v.Text : null;
            }
            if (databaseCol is not null)
            {
                NativeValue v = FieldDecoder.Read(row, objectTable, databaseCol, source, d);
                if (v.Kind == NativeKind.Failed) { failure = $"object table row {row.Root} Database: {v.Failure}"; return false; }
                database = v.Kind == NativeKind.Text ? v.Text : null;
            }
            if (foreignNameCol is not null)
            {
                NativeValue v = FieldDecoder.Read(row, objectTable, foreignNameCol, source, d);
                if (v.Kind == NativeKind.Failed) { failure = $"object table row {row.Root} ForeignName: {v.Failure}"; return false; }
                foreignName = v.Kind == NativeKind.Text ? v.Text : null;
            }
        }
        NativeValue? created = dateCreate is null ? null : FieldDecoder.Read(row, objectTable, dateCreate, source, d);
        NativeValue? updated = dateUpdate is null ? null : FieldDecoder.Read(row, objectTable, dateUpdate, source, d);
        entry = new CatalogEntry((int)id.Integer, (int)parent.Integer, name.Text ?? "", (short)type.Integer, (int)flags.Integer, row.Root)
        {
            Properties = props?.Bytes,
            DateCreateBits = created is { Kind: NativeKind.DateTime } c ? c.Bits : null,
            DateUpdateBits = updated is { Kind: NativeKind.DateTime } u ? u.Bits : null,
            Connect = connect,
            Database = database,
            ForeignName = foreignName,
        };
        return true;
    }

    internal static ReadOnlyMemory<byte>? Page(PageSource source, uint page)
    {
        using PinLeaseResult pin = source.PinLease(page);
        return pin.Succeeded ? pin.Bytes.ToArray() : null;
    }

    internal static ReadOnlyMemory<byte>? Page(PageCache cache, uint page) => Page(new PageSource(cache), page);
}