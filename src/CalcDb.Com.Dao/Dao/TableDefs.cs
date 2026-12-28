using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Format;
using CalcDb.Values;

namespace CalcDb.Com.Dao;

/// <summary>
/// A read-only definition collection (TableDefs, a TableDef's Fields and Indexes, an Index's Fields; R-DAO-1 DAO-COLL):
/// Count, Item by name or ordinal, Refresh. A member wrapper is shared while a client holds it (DAO-ID) and made anew
/// after its last release. <see cref="Denied"/>, when set, is the failure every member gives (ACE refuses the Indexes of
/// a system table to the default Admin with 3110).
/// </summary>
internal sealed unsafe class DefinitionCollection : DaoObject, IDaoEnumerableCollection
{
    private static readonly Dictionary<InterfaceDecl, (nint Vtable, OperationTable Operations)> Shapes = new(ReferenceEqualityComparer.Instance);

    private readonly (nint Vtable, OperationTable Operations) _shape;
    private readonly DatabaseObject _database;
    private IReadOnlyList<string> _names;
    private CollectionNames _lookup;
    private Func<DefinitionCollection, int, DaoObject> _make;
    private readonly Dictionary<int, DaoObject> _held = [];

    /// <summary>
    /// The membership as the Database lists it now, for a collection whose members a catalog change alters
    /// (TableDefs, Relations); null for a fixed collection. When a catalog read cannot succeed, returns a failure
    /// reason and leaves the existing members unchanged. The Database relists its one TableDefs object after each
    /// catalog change, so a client that holds it, or fetches it again, sees the new table
    /// (r-q15-ddl-open/lv-rewrite-byte-n: db.TableDefs after the Append is the same object, u6, and Item("T") finds
    /// the new table; r-cat-1/names: Refresh after the Appends, Count 11). Relations stays as last read across SQL
    /// DDL until Refresh reloads it (r-def-cat-txn/cat-drop-table-in-relation #44-45, #140, #188-189;
    /// r-fix-cat-txn/cat-drop-table-in-relation #46-48, #159, #205-207; first fetch after DDL:
    /// r-ddl-limits/accdb-fk-alter #69-70).
    /// </summary>
    public Func<(IReadOnlyList<string> Names, Func<DefinitionCollection, int, DaoObject> Make, string? Failure)>? Membership { get; init; }

    /// <summary>
    /// When true, <see cref="Relist"/> re-binds currently held member wrappers by their name instead of clearing them
    /// (r-dao-1-err-1/draft-querydef: QueryDefs.Refresh keeps identity of held QueryDef wrappers).
    /// </summary>
    public bool PreserveHeldByName { get; init; }

    /// <summary>
    /// When true, <see cref="Relist"/> keeps surviving members in their prior collection order and appends newly
    /// discovered members at the end (r-q2-cursor-dao/enum-refresh-during-walk: TableDefs.Refresh appends new table
    /// <c>Rf1</c> after <c>T</c> instead of re-sorting it before <c>Sm</c>).
    /// </summary>
    public bool AppendNewOnRelist { get; init; }

    /// <summary>Optional hook run before Count / Item / _NewEnum reads (e.g. QueryDefs PageTimeout refresh).</summary>
    public Action<DefinitionCollection>? BeforeRead { get; init; }

    /// <summary>Optional hook run before Refresh relists membership (e.g. TableDefs / QueryDefs PageTimeout refresh).</summary>
    public Action<DefinitionCollection>? BeforeRefresh { get; init; }

    /// <summary>True when <paramref name="name"/> is present in this collection's current membership.</summary>
    public bool ContainsName(string name) => _lookup.Find(name) is not null;

    /// <summary>List the members again from <see cref="Membership"/>; held member wrappers stay valid for their clients.</summary>
    public string? Relist(bool appendNew = false, (string OldName, string NewName)? renamed = null, List<DaoObject>? evicted = null)
    {
        if (Membership is { } membership)
        {
            (IReadOnlyList<string> names, Func<DefinitionCollection, int, DaoObject> make, string? failure) = membership();
            if (failure is not null)
            {
                return failure;
            }
            if (appendNew && _names.Count > 0)
            {
                var newIndexByName = new Dictionary<string, int>(names.Count, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < names.Count; i++)
                {
                    newIndexByName.TryAdd(names[i], i);
                }
                var orderedNames = new List<string>(names.Count);
                var indexMap = new List<int>(names.Count);
                var seen = new bool[names.Count];
                for (int i = 0; i < _names.Count; i++)
                {
                    string lookupName = renamed is { } r && string.Equals(_names[i], r.OldName, StringComparison.OrdinalIgnoreCase)
                        ? r.NewName
                        : _names[i];
                    if (newIndexByName.TryGetValue(lookupName, out int newIdx) && !seen[newIdx])
                    {
                        seen[newIdx] = true;
                        orderedNames.Add(names[newIdx]);
                        indexMap.Add(newIdx);
                    }
                }
                for (int i = 0; i < names.Count; i++)
                {
                    if (!seen[i])
                    {
                        orderedNames.Add(names[i]);
                        indexMap.Add(i);
                    }
                }
                Func<DefinitionCollection, int, DaoObject> innerMake = make;
                int[] map = [.. indexMap];
                names = orderedNames;
                make = (c, i) => innerMake(c, map[i]);
            }
            Dictionary<string, DaoObject>? preserved = null;
            if (PreserveHeldByName && _held.Count > 0)
            {
                preserved = new Dictionary<string, DaoObject>(_held.Count, StringComparer.OrdinalIgnoreCase);
                foreach ((int oldIndex, DaoObject wrapper) in _held)
                {
                    if ((uint)oldIndex < (uint)_names.Count)
                    {
                        string keyName = renamed is { } r && string.Equals(_names[oldIndex], r.OldName, StringComparison.OrdinalIgnoreCase)
                            ? r.NewName
                            : _names[oldIndex];
                        preserved.TryAdd(keyName, wrapper);
                    }
                }
            }
            (_names, _lookup, _make) = (names, new CollectionNames(names, _normalizeComposed), make);
            _held.Clear(); // the ordinals change
            if (preserved is not null)
            {
                for (int i = 0; i < _names.Count; i++)
                {
                    if (preserved.Remove(_names[i], out DaoObject? wrapper))
                    {
                        _held[i] = wrapper;
                    }
                }
                if (evicted is not null && preserved.Count > 0)
                {
                    evicted.AddRange(preserved.Values);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Register an already-created live wrapper under its member <paramref name="name"/> so subsequent
    /// <c>Item</c> lookups return that exact COM identity (r-cat-1/temporary-querydef, r-dao-1-err-1/draft-querydef).
    /// </summary>
    public void RegisterHeld(string name, DaoObject wrapper)
    {
        if (_lookup.Find(name) is int ordinal)
        {
            _held[ordinal] = wrapper;
        }
    }

    /// <summary>Return the currently held member wrapper for <paramref name="name"/>, or null if none is held.</summary>
    public DaoObject? FindHeld(string name) =>
        _lookup.Find(name) is int ordinal && _held.TryGetValue(ordinal, out DaoObject? held) ? held : null;

    /// <summary>Snapshot all currently held members in ordinal order so an owner can rebind or invalidate them.</summary>
    public IReadOnlyList<(string Name, DaoObject Wrapper)> SnapshotHeld()
    {
        if (_held.Count == 0)
        {
            return [];
        }
        List<(string Name, DaoObject Wrapper)> result = new(_held.Count);
        foreach ((int ordinal, DaoObject wrapper) in _held.OrderBy(kv => kv.Key))
        {
            if ((uint)ordinal < (uint)_names.Count)
            {
                result.Add((_names[ordinal], wrapper));
            }
        }
        return result;
    }

    /// <summary>
    /// Replace this collection's membership in place while keeping the collection's COM identity
    /// (<c>r-cat-1/held-sql-replace</c>, <c>r-dao-1-err-1/query-sql-rewrite</c>: <c>QueryDef.Parameters</c> stays
    /// the same COM object across <c>qd.SQL = ...</c>, preserving surviving held <c>Parameter</c> wrappers).
    /// </summary>
    public void Rebind(
        IReadOnlyList<string> names,
        Func<DefinitionCollection, int, DaoObject> make,
        IReadOnlyDictionary<int, DaoObject>? preservedHeld = null,
        string? gap = null,
        (int Number, string Text)? countDenied = null,
        string? itemGap = null,
        (int Number, string Text)? denied = null,
        Func<string, int?>? alternateNameLookup = null)
    {
        _names = names;
        _lookup = new CollectionNames(names, _normalizeComposed);
        _make = make;
        Gap = gap;
        CountDenied = countDenied;
        ItemGap = itemGap;
        Denied = denied;
        AlternateNameLookup = alternateNameLookup;
        _held.Clear();
        if (preservedHeld is not null)
        {
            foreach ((int ordinal, DaoObject wrapper) in preservedHeld)
            {
                if ((uint)ordinal < (uint)_names.Count)
                {
                    _held[ordinal] = wrapper;
                }
            }
        }
    }

    /// <param name="holdsDatabase">False for the Database's own TableDefs, which the Database keeps (a reference back would be a cycle).</param>
    /// <param name="normalizeComposed">True for NFC-normalized lookups (Fields, etc.); false for TableDefs, which matches ordinal case-insensitively without composing NFD names (r-cat-1/names #150).</param>
    /// <param name="parentOwner">Optional parent DAO wrapper kept alive via AddRef for this collection's lifetime (non-owning cache on parent, no COM cycle).</param>
    /// <param name="onParentReleased">Optional callback run in <see cref="OnFinalRelease"/> before releasing <paramref name="parentOwner"/> to clear the parent's cache slot.</param>
    public DefinitionCollection(
        InterfaceDecl decl,
        string source,
        DatabaseObject database,
        IReadOnlyList<string> names,
        Func<DefinitionCollection, int, DaoObject> make,
        bool holdsDatabase = true,
        bool normalizeComposed = true,
        DaoObject? parentOwner = null,
        Action<DefinitionCollection>? onParentReleased = null)
        : this(decl, Shape(decl), source, database, names, make, holdsDatabase, normalizeComposed, parentOwner, onParentReleased)
    {
    }

    private DefinitionCollection(
        InterfaceDecl decl,
        (nint Vtable, OperationTable Operations) shape,
        string source,
        DatabaseObject database,
        IReadOnlyList<string> names,
        Func<DefinitionCollection, int, DaoObject> make,
        bool holdsDatabase,
        bool normalizeComposed,
        DaoObject? parentOwner,
        Action<DefinitionCollection>? onParentReleased)
        : base(decl, shape.Vtable, database.Engine, source)
    {
        _shape = shape;
        _database = database;
        _normalizeComposed = normalizeComposed;
        _names = names;
        _lookup = new CollectionNames(names, normalizeComposed);
        _make = make;
        _holdsDatabase = holdsDatabase;
        _parentOwner = parentOwner;
        _onParentReleased = onParentReleased;
        if (holdsDatabase)
        {
            database.AddRef();
        }
        _parentOwner?.AddRef();
    }

    private readonly bool _holdsDatabase;
    private readonly bool _normalizeComposed;
    private readonly DaoObject? _parentOwner;
    private readonly Action<DefinitionCollection>? _onParentReleased;
    private int _activeEnumerators;

    /// <summary>The collection's Append (TableDefs.Append, QueryDefs.Append); null where the slice has none.</summary>
    public Func<DefinitionCollection, nint, CallResult>? Appender { get; init; }

    /// <summary>The collection's Delete (QueryDefs.Delete, W-07/saved-definition); null where the slice has none.</summary>
    public Func<DefinitionCollection, nint, CallResult>? Deleter { get; init; }

    /// <summary>When set and returning true, the collection's owner (e.g. a deleted QueryDef) is invalid -> 3420.</summary>
    public Func<bool>? IsOwnerInvalid { get; init; }

    /// <summary>The failure every member gives instead of an answer (number and text), or null.</summary>
    public (int Number, string Text)? Denied { get; set; }

    /// <summary>A named gap: when set, Count and Item give it as not implemented (a membership CalcDb cannot yet decide).</summary>
    public string? Gap { get; set; }

    /// <summary>
    /// The source of the 3420 a member gives after its Database closed, when it is the owner's rather than the
    /// collection's (r-dao-1-err-1/life-database-workspace-close: TableDefs.Count and Containers.Count from DAO.Database,
    /// Indexes.Count from DAO.TableDef, Parameters.Count from DAO.QueryDef); null for the collection's own.
    /// </summary>
    public string? ClosedSource { get; init; }

    /// <summary>
    /// The source of the 3265 for Item("") when it is the owner's (r-dao-1-err-1/coll-name-variants: a TableDef's
    /// Fields.Item("") from DAO.TableDef, every other missing name from DAO.Fields); null for the collection's own.
    /// </summary>
    public string? EmptyNameSource { get; init; }

    /// <summary>
    /// Item with an object index as ACE answers it for this collection (r-dao-1-err-1/coll-tabledefs-index-variants:
    /// TableDefs.Item(Database) 3421 from DAO.TableDefs, Errors 3001 then 3421), or null where no record shows it (named).
    /// </summary>
    public (int Number, string Text)? ObjectIndexFailure { get; init; }

    /// <summary>
    /// Whether Item cuts a name at its first NUL (r-dao-1-err-1/coll-name-variants: TableDefs.Item("T\0") is T, where
    /// that record's Fields lookups keep the NUL).
    /// </summary>
    public bool NameEndsAtNul { get; init; }

    /// <summary>ACE's failure of Count alone (Parameters.Count 3060, r-sql-1/b-parameters), or null.</summary>
    public (int Number, string Text)? CountDenied { get; set; }

    /// <summary>A named gap of Item alone, when Count answers (or fails as ACE does) and Item is not recorded.</summary>
    public string? ItemGap { get; set; }

    /// <summary>
    /// Optional fallback string-name lookup when <see cref="CollectionLookup.Find"/> does not match <see cref="_lookup"/>
    /// (e.g. DAO <c>Parameters.Item("[p]")</c> matching the exact bracketed parameter name in addition to unbracketed <c>"p"</c>;
    /// evidence/r-fix-expr-sql/parameters-values-set call 26).
    /// </summary>
    public Func<string, int?>? AlternateNameLookup { get; set; }

    public override bool Invalid => _database.Closed || (IsOwnerInvalid?.Invoke() ?? false);

    public DatabaseObject Database => _database;

    protected override OperationTable Table => _shape.Operations;

    private static (nint, OperationTable) Shape(InterfaceDecl decl)
    {
        lock (Shapes)
        {
            if (!Shapes.TryGetValue(decl, out (nint, OperationTable) shape))
            {
                OperationTable operations = new OperationTable(decl)
                    .Get("Count", (self, args) => Live(self, c =>
                    {
                        c.BeforeRead?.Invoke(c);
                        return c.Gap is { } gap ? CallResult.Fail(Failure.NotImplemented(gap))
                            : c.CountDenied is { } denied ? c.Fail(denied.Number, denied.Text) : Int16(c._names.Count);
                    }))
                    .Get("Item", (self, args) =>
                    {
                        nint index = args[0];
                        return Live(self, c =>
                        {
                            c.BeforeRead?.Invoke(c);
                            return (c.Gap ?? c.ItemGap) is { } gap ? CallResult.Fail(Failure.NotImplemented(gap)) : c.Item(index);
                        });
                    })
                    .Method("_NewEnum", (self, args) => Live(self, c =>
                    {
                        c.BeforeRead?.Invoke(c);
                        return (c.Gap ?? c.ItemGap) is { } gap ? CallResult.Fail(Failure.NotImplemented(gap))
                            : c.CountDenied is { } denied ? c.Fail(denied.Number, denied.Text) : NewEnumResult(c);
                    }))
                    .Method("Refresh", (self, args) => Live(self, c => c.Refresh()));
                if (decl.MembersNamed("Append").Length > 0)
                {
                    operations = operations.Method("Append", (self, args) => { nint item = args[0]; return Live(self, c => c.Appender is { } append ? append(c, item) : CallResult.Fail(Failure.NotImplemented(c.Source + ".Append"))); });
                }
                if (decl.MembersNamed("Delete").Length > 0)
                {
                    operations = operations.Method("Delete", (self, args) => { nint name = args[0]; return Live(self, c => c.Deleter is { } delete ? delete(c, name) : CallResult.Fail(Failure.NotImplemented(c.Source + ".Delete"))); });
                }
                shape = (DualEntries.Build(decl), operations);
                Shapes[decl] = shape;
            }
            return shape;
        }
    }

    private static CallResult Live(ComObject self, Func<DefinitionCollection, CallResult> op)
    {
        var c = (DefinitionCollection)self;
        if (c.Invalid)
        {
            string source = !c._database.Closed && c.OwnerInvalidSource is { } owner ? owner : c.ClosedSource ?? c.Source;
            return CallResult.Fail(Failure.Dao(3420, source, DaoErrors.ObjectInvalid));
        }
        return c.Denied is { } denied ? c.Fail(denied.Number, denied.Text) : op(c);
    }

    /// <summary>The explicit Refresh: list the members again, then tell the owner which wrappers were held before (<see cref="Refreshed"/>).</summary>
    private CallResult Refresh()
    {
        BeforeRefresh?.Invoke(this);
        IReadOnlyList<(string Name, DaoObject Wrapper)> held = Refreshed is null ? [] : SnapshotHeld();
        if (Relist(appendNew: AppendNewOnRelist && _activeEnumerators > 0) is { } fail)
        {
            if (fail.StartsWith("NotModelled.SortOrder:", StringComparison.Ordinal))
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.SortOrder", fail["NotModelled.SortOrder:".Length..].TrimStart()));
            }
            if (fail.StartsWith("NotModelled.IndexNameOrder:", StringComparison.Ordinal))
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.IndexNameOrder", fail["NotModelled.IndexNameOrder:".Length..].TrimStart()));
            }
            return CallResult.Fail(Failure.NotImplemented(fail));
        }
        Refreshed?.Invoke(this, held);
        return CallResult.Nothing;
    }

    /// <summary>
    /// Called after an explicit Refresh with the member wrappers held before it (TableDefs: a TableDef whose table another
    /// binding dropped becomes invalid, r-q47-bigint-expr-edges/mh-held-tdf-after-drop-*); null for the other collections.
    /// </summary>
    public Action<DefinitionCollection, IReadOnlyList<(string Name, DaoObject Wrapper)>>? Refreshed { get; init; }

    /// <summary>
    /// The source of the 3420 a member gives when <see cref="IsOwnerInvalid"/> holds while the Database is open, when it is
    /// the owner's (a dropped TableDef's Fields.Count from DAO.TableDef, r-q47-bigint-expr-edges/mh-held-tdf-after-drop-*
    /// call 125); null for <see cref="ClosedSource"/> or the collection's own.
    /// </summary>
    public string? OwnerInvalidSource { get; set; }

    internal CallResult Item(nint index)
    {
        int? ordinal = CollectionLookup.Find(index, _lookup, out bool objectIndex);
        if (objectIndex)
        {
            return ObjectIndexFailure is { } refused
                ? CallResult.Fail(Failure.Dao(refused.Number, Source, refused.Text) with { Preceding = Failure.Dao(3001, "DAO.TableDefs", DaoErrors.InvalidArgument) })
                : CallResult.Fail(Failure.NotImplemented("a definition collection's Item with an object index"));
        }
        if (ordinal is null && NameEndsAtNul && index != 0 && Args.TypeOf(index) == Foundation.VarType.Bstr && Args.Text(index) is { } text && text.IndexOf('\0') is int nul and >= 0)
        {
            ordinal = _lookup.Find(text.AsSpan(0, nul));
        }
        if (ordinal is null && AlternateNameLookup is { } altLookup && index != 0 && Args.TypeOf(index) == Foundation.VarType.Bstr && Args.Text(index) is { } altText)
        {
            ordinal = altLookup(altText);
        }
        if (ordinal is not int i)
        {
            return EmptyNameSource is { } owner && Args.TypeOf(index) == Foundation.VarType.Bstr && Args.Text(index) is ""
                ? CallResult.Fail(Failure.Dao(3265, owner, DaoErrors.ItemNotFound))
                : Fail(3265, DaoErrors.ItemNotFound);
        }
        if (_held.TryGetValue(i, out DaoObject? held))
        {
            return Object(held);
        }
        DaoObject made = _make(this, i);
        _held[i] = made;
        CallResult result = Object(made);
        made.Release();
        return result;
    }

    /// <summary>A member's last release: the next Item makes a new wrapper.</summary>
    public void Released(DaoObject member)
    {
        foreach (KeyValuePair<int, DaoObject> kv in _held.Where(kv => ReferenceEquals(kv.Value, member)).ToArray())
        {
            _held.Remove(kv.Key);
        }
    }

    bool IDaoEnumerableCollection.IsEnumInvalid => Invalid;
    string IDaoEnumerableCollection.EnumClosedSource => !Database.Closed && OwnerInvalidSource is { } owner ? owner : ClosedSource ?? Source;
    int IDaoEnumerableCollection.EnumCount => _names.Count;
    void IDaoEnumerableCollection.AddRefCollection()
    {
        _activeEnumerators++;
        AddRef();
    }
    void IDaoEnumerableCollection.ReleaseCollection()
    {
        _activeEnumerators--;
        Release();
    }

    nint IDaoEnumerableCollection.EnumDispatchAt(int index)
    {
        nint dispatch;
        if (_held.TryGetValue(index, out DaoObject? held))
        {
            held.QueryInterface(ComIids.IDispatch, &dispatch);
            return dispatch;
        }
        DaoObject made = _make(this, index);
        _held[index] = made;
        made.QueryInterface(ComIids.IDispatch, &dispatch);
        made.Release();
        return dispatch;
    }

    protected override void OnFinalRelease()
    {
        _onParentReleased?.Invoke(this);
        _parentOwner?.Release();
        if (_holdsDatabase)
        {
            _database.Release();
        }
    }
}

/// <summary>
/// A TableDef of a read-only Database (II-06; W-08/native-read): the catalog row (name, flags, dates) and the decoded
/// TableDef (row count, columns, indexes). A system table shows no Fields and refuses its Indexes to the default Admin
/// (r-cat-1b/tabledef-members-ddl: Fields.Count 0, Indexes.Count 3110). Attributes is the catalog Flags value as ACE
/// reports it for these tables (dbSystemObject 0x80000000 for MSys tables, 0 for the user tables observed).
/// </summary>
internal sealed unsafe class TableDefObject : DaoObject
{
    internal const int SystemObjectFlag = unchecked((int)0x80000000);
    internal const int AttachedTableFlag = 0x40000000;
    internal const int AttachExclusiveFlag = 0x00010000;
    internal const int AttachSavePwdFlag = 0x00020000;
    // evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb (316ee3e8e7.a1
    // calls 18, 24, 41, 46, after-link-excl, after-link-excl-createdb): ACE stores MSysObjects.Flags = 0x40200000
    // (0x40000000 | 0x00200000) for dbAttachExclusive linked Access tables (Type == 6) and exposes
    // TableDef.Attributes = 0x40010000 (1073807360 = dbAttachedTable | dbAttachExclusive), Updatable = False.
    // evidence/r-enc-link/create-linked (71871f1208ea): MSysObjects.Flags stores 0x20000000 | 0x00200000 on LKP
    // (CalcDb SchemaWriter.CreateLinkedTable writes 0x20200000 with dbAttachSavePWD and 0x00200000 without),
    // while plain LK stores 0x00200000 with empty Connect;
    // evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages (0509ce8de5.a1 after-refresh-open ->
    // after-attr0-close): ACE RefreshLink stores 0x00200000 with non-empty Connect and Attributes = 0 clears Flags
    // to 0 while leaving MSysObjects.Connect untouched (DAO exposes dbAttachSavePWD = 0x00020000).
    internal const int CatalogAttachExclusiveFlag = 0x40000000;
    internal const int CatalogAttachSavePwdFlag = 0x20000000;
    internal const int CatalogLinkedSavePwdFlag = 0x00200000;

    internal static bool HasCatalogAttachExclusive(CatalogEntry entry) =>
        (entry.Flags & CatalogAttachExclusiveFlag) != 0;

    internal static bool HasCatalogAttachSavePwd(CatalogEntry entry) =>
        (entry.Flags & CatalogAttachSavePwdFlag) != 0
        || ((entry.Flags & CatalogLinkedSavePwdFlag) != 0 && !string.IsNullOrEmpty(entry.Connect));

    internal static int CatalogLinkedDaoAttributes(CatalogEntry entry) =>
        (HasCatalogAttachExclusive(entry) ? AttachExclusiveFlag : 0)
        | (HasCatalogAttachSavePwd(entry) ? AttachSavePwdFlag : 0);
    private const int InternalTableFlagsMask = 0x00040000 | 0x00000008;

    private static readonly InterfaceDecl Decl = DaoTypes.TableDef;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, t => Text(t._entry.Name)))
        .Put("Name", (self, args) => { nint value = args[^1]; return Live(self, t => t.PutName(value)); })
        .Get("Attributes", (self, args) => Live(self, t => t.IsLinked
            ? t._entry.Type == 6
                ? Int32(AttachedTableFlag | ((t._sessionAttributesOverride ?? CatalogLinkedDaoAttributes(t._entry)) & (AttachExclusiveFlag | AttachSavePwdFlag)))
                : t.LinkedNotModelled("TableDef.Attributes")
            : Int32((t._sessionAttributesOverride ?? t._entry.Flags) & ~InternalTableFlagsMask)))
        // evidence/r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages (0509ce8de5.a1 calls 19-21, 37-38) and
        // evidence/r-enc-link/link-credentials (08abb7d03d.a1 calls 58, 62-63): TableDef.Attributes = 0 on an attached
        // Access linked table (Type == 6) routes through SchemaWriter.SetTableAttributes to clear MSysObjects.Flags.
        .Put("Attributes", (self, args) => { nint value = args[^1]; return Live(self, t => t.IsLinked && t._entry.Type != 6 ? t.LinkedNotModelled("TableDef.Attributes put") : t.PutAttributes(value)); })
        .Get("Connect", (self, args) => Live(self, t => t.IsLinked
            ? t._entry.Type == 6 ? Text(t.EffectiveConnect) : t.LinkedNotModelled("TableDef.Connect")
            : Text("")))
        .Put("Connect", (self, args) => { nint value = args[^1]; return Live(self, t => t.PutConnect(value)); })
        .Get("SourceTableName", (self, args) => Live(self, t => t.IsLinked
            ? t._entry.Type == 6 ? Text(t._entry.ForeignName ?? "") : t.LinkedNotModelled("TableDef.SourceTableName")
            : Text("")))
        // f814d88706.a1 calls 78, 92: mutating SourceTableName after Append fails 3268 (local & linked) without IErrorInfo.
        .Put("SourceTableName", (self, args) => Live(self, t => t.Fail(3268, DaoErrors.CannotSetOnceInCollection)))
        .Get("Updatable", (self, args) => Live(self, t => t.IsLinked
            ? t._entry.Type == 6 ? Bool(false) : t.LinkedNotModelled("TableDef.Updatable")
            : t._owner.Database.InheritedWritable
                ? DatabaseObject.InheritedWriteRefusal("TableDef.Updatable")
                : Bool(!t._owner.Database.ReadOnly)))
        .Get("DateCreated", (self, args) => Live(self, t => t.DroppedByPeer ? DroppedDate : CatalogDates.Date(t._entry.DateCreateBits)))
        .Get("LastUpdated", (self, args) => Live(self, t => t.DroppedByPeer ? DroppedDate : CatalogDates.Date(t._entry.DateUpdateBits)))
        .Get("RecordCount", (self, args) => Live(self, t => t.IsLinked
            ? t._entry.Type == 6 ? Int32(0) : t.LinkedNotModelled("TableDef.RecordCount")
            : t.RecordCountValue()))
        .Get("ValidationRule", (self, args) => Live(self, t => t.IsLinked
            ? t._entry.Type == 6 ? Text("") : t.LinkedNotModelled("TableDef.ValidationRule")
            : t.StoredText("ValidationRule")))
        .Put("ValidationRule", (self, args) => { nint value = args[^1]; return Live(self, t => t.IsLinked ? t.LinkedNotModelled("TableDef.ValidationRule put") : t.PutValidationProperty(FieldValidationProperty.ValidationRule, value)); })
        .Get("ValidationText", (self, args) => Live(self, t => t.IsLinked
            ? t._entry.Type == 6 ? Text("") : t.LinkedNotModelled("TableDef.ValidationText")
            : t.StoredText("ValidationText")))
        .Put("ValidationText", (self, args) => { nint value = args[^1]; return Live(self, t => t.IsLinked ? t.LinkedNotModelled("TableDef.ValidationText put") : t.PutValidationProperty(FieldValidationProperty.ValidationText, value)); })
        .Get("Properties", (self, args) => Live(self, t => t.IsLinked ? t.LinkedNotModelled("TableDef.Properties") : t.PropertiesCollection()))
        .Get("ConflictTable", (self, args) => Live(self, t => t.IsLinked ? t.LinkedNotModelled("TableDef.ConflictTable") : t.Fail(3032, DaoErrors.CannotPerform)))
        .Get("ReplicaFilter", (self, args) => Live(self, t => t.IsLinked ? t.LinkedNotModelled("TableDef.ReplicaFilter") : t.Fail(3032, DaoErrors.CannotPerform)))
        .Get("Fields", (self, args) => Live(self, t => t.FieldsCollection()))
        .Get("Indexes", (self, args) => Live(self, t => t.IsLinked && t._entry.Type != 6 ? t.LinkedNotModelled("TableDef.Indexes") : t.IndexesCollection()))
        .Method("RefreshLink", (self, args) => Live(self, t => t.RefreshLink()))
        .Method("CreateField", (self, args) => { nint name = args.Length > 0 ? args[0] : 0, type = args.Length > 1 ? args[1] : 0, size = args.Length > 2 ? args[2] : 0; return Live(self, t => t.CreateField(name, type, size)); })
        .Method("CreateIndex", (self, args) => { nint name = args.Length > 0 ? args[0] : 0; return Live(self, t => t.IsLinked && t._entry.Type != 6 ? t.LinkedNotModelled("TableDef.CreateIndex") : NewIndexObject.Create(t.Engine, name)); })
        .Method("CreateProperty", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint type = args.Length > 1 ? args[1] : 0;
            nint value = args.Length > 2 ? args[2] : 0;
            nint ddl = args.Length > 3 ? args[3] : 0;
            return Live(self, t => t.IsLinked ? t.LinkedNotModelled("TableDef.CreateProperty") : PropertyObject.CreateDraft(t.Engine, t.Source, name, type, value, ddl));
        })
        .Method("OpenRecordset", (self, args) => { nint type = args.Length > 0 ? args[0] : 0, options = args.Length > 1 ? args[1] : 0; return Live(self, t => t.IsLinked ? t.LinkedNotModelled("TableDef.OpenRecordset") : t.OpenRecordset(type, options)); });

    private readonly DefinitionCollection _owner;
    private CatalogEntry _entry;
    private int? _sessionAttributesOverride;
    private string? _sessionConnect;
    private string? _pendingConnect;
    private List<string>? _sessionFieldOrder;
    private bool _relistFieldsFromCache;
    private bool _suppressReloadOnRelist;
    private DefinitionCollection? _fields;
    private DefinitionCollection? _indexes;
    private PropertiesObject? _properties;

    public TableDefObject(DefinitionCollection owner, CatalogEntry entry) : base(Decl, Vtable, owner.Engine, "DAO.TableDef")
    {
        _owner = owner;
        _entry = entry;
        owner.AddRef();
        owner.Database.TrackTableDef(this);
        LoadLinkedOrLocalMetadata();
    }

    private void LoadLinkedOrLocalMetadata()
    {
        if (!IsLinked)
        {
            Definition = _owner.Database.Definition(_entry, out _definitionFailure);
            Blob = _owner.Database.Blob(_entry, out _blobFailure);
            return;
        }
        if (_entry.Type == 6
            && !string.IsNullOrWhiteSpace(_entry.Database)
            && !string.IsNullOrWhiteSpace(_entry.ForeignName))
        {
            (Definition, Blob, _linkedTargetError, _definitionFailure, _) = _owner.Database.InspectLinkedTable(_entry.Database, _entry.ForeignName, _entry.Connect);
            _blobFailure = Definition is null ? _definitionFailure : null;
        }
    }

    private string EffectiveConnect =>
        _sessionConnect
        ?? _owner.Database.SessionLinkedConnect(_entry.Id)
        ?? (string.IsNullOrEmpty(_entry.Database)
            ? ""
            : (string.IsNullOrEmpty(_entry.Connect) ? "" : _entry.Connect.TrimEnd(';')) + ";DATABASE=" + _entry.Database);

    internal void SetSessionConnect(string connect)
    {
        _sessionConnect = connect;
        _pendingConnect = null;
    }

    internal void OnLinkedRefreshed(CatalogEntry updatedEntry, string sessionConnect, TableDefinition? def, PropertyBlob? blob)
    {
        _entry = updatedEntry;
        _sessionAttributesOverride = null;
        _sessionConnect = sessionConnect;
        _pendingConnect = null;
        _linkedTargetError = LinkedTargetError.None;
        Definition = def;
        Blob = blob;
        _definitionFailure = def is null ? "linked table target definition unavailable" : null;
        _blobFailure = null;
        _sessionFieldOrder = null;
        _fields?.Relist();
        _indexes?.Relist();
    }

    private LinkedTargetError _linkedTargetError;
    private string? _definitionFailure;
    private string? _blobFailure;

    /// <summary>The table's MR2 property blob (CAT-P): its own map and one map per column with stored properties.</summary>
    public PropertyBlob? Blob { get; private set; }

    public string Name => _entry.Name;

    /// <summary>The catalog row this TableDef was made from (or last refreshed to).</summary>
    internal CatalogEntry Entry => _entry;

    /// <summary>Whether this TableDef is a linked table (MSysObjects Type 4 ODBC or 6 Access).</summary>
    internal bool IsLinked => _entry.Type is 4 or 6;

    public override bool Invalid => _dropped || _owner.Database.Closed;

    private bool _dropped;

    /// <summary>
    /// Whether another binding of the file dropped this table and the owning TableDefs has not been refreshed since
    /// (<c>evidence/r-q47-bigint-expr-edges/mh-held-tdf-after-drop-*</c> calls 39–101): the cached metadata still answers
    /// (Name, RecordCount, Attributes, Fields.Count, a field's Name and Type, Indexes.Count), DateCreated and LastUpdated
    /// read <c>VT_DATE 0</c>, and OpenRecordset and Fields.Append fail 3078.
    /// </summary>
    internal bool DroppedByPeer => _owner.Database.DroppedByPeer(_entry);

    /// <summary>
    /// Whether this handle itself dropped this table via SQL <c>DROP TABLE</c> and <c>TableDefs.Refresh</c> has not run since
    /// (<c>r-fix-cursor-dao/deleted-tabledef-held-calls</c> calls 19–47): <c>Name</c> stays valid, <c>Fields.Count</c> is 0,
    /// <c>CreateIndex</c>/<c>Indexes</c> succeed, and <c>Indexes.Append</c> fails 3011 + 3078 until <c>Refresh()</c>.
    /// </summary>
    internal bool LocallyDropped => !DroppedByPeer && CurrentLocalTableEntry() is null;

    private CatalogEntry? CurrentLocalTableEntry()
    {
        CatalogSnapshot catalog = _owner.Database.Catalog;
        if (catalog.TablesContainer is not int container)
        {
            return null;
        }
        short localTableType = _owner.Database.Format.Catalog.LocalTableType;

        // O(1) primary lookup by Id via CatalogSnapshot.ById (CAT-04; W-01/perf Wave 9).
        IReadOnlyList<CatalogEntry> byId = catalog.ById(_entry.Id).Entries;
        for (int i = 0; i < byId.Count; i++)
        {
            CatalogEntry e = byId[i];
            bool typeMatches = IsLinked ? e.Type is 4 or 6 : e.Type == localTableType;
            if (e.ParentId == container
                && typeMatches
                && string.Equals(e.Name, _entry.Name, StringComparison.OrdinalIgnoreCase))
            {
                return e;
            }
        }

        // Fallback: r-q-cursor-dao/id-recreate-same-name-held (#33, #55, #71): SQL DROP TABLE + CREATE TABLE of the
        // same name creates a new catalog entry while a held TableDefObject (not invalidated by TableDefs.Delete) remains live.
        IEnumerable<CatalogEntry> entries = IsLinked
            ? catalog.Entries.Where(e => e.ParentId == container && e.Type is 4 or 6)
            : catalog.LocalTables(_owner.Database.Format);
        foreach (CatalogEntry e in entries)
        {
            if ((e.Flags & DatabaseObject.HiddenFromTableDefs) == 0
                && string.Equals(e.Name, _entry.Name, StringComparison.OrdinalIgnoreCase))
            {
                return e;
            }
        }
        return null;
    }

    internal void RebindIfRecreated()
    {
        if (!Invalid && !DroppedByPeer && CurrentLocalTableEntry() is { } updated && updated.Id != _entry.Id)
        {
            _owner.Database.InvalidateTableDefRowCount(_entry.Id);
            _owner.Database.InvalidateIndexDistinctCounts(_entry.Id);
            _owner.Database.InvalidateTableDefFields(_entry.Id);
            Refresh();
            _fields?.Relist();
            _indexes?.Relist();
        }
    }

    internal void RebindOrRefreshDefinition()
    {
        if (Invalid || DroppedByPeer)
        {
            return;
        }
        if (CurrentLocalTableEntry() is { } updated)
        {
            if (updated.Id != _entry.Id)
            {
                _owner.Database.InvalidateTableDefRowCount(_entry.Id);
                _owner.Database.InvalidateIndexDistinctCounts(_entry.Id);
                _owner.Database.InvalidateTableDefFields(_entry.Id);
                Refresh();
                _sessionAttributesOverride = null;
                _sessionConnect = null;
                _pendingConnect = null;
                _fields?.Relist();
                RefreshHeldFieldsFromDefinition(clearValidationOverride: true);
                _indexes?.Relist();
            }
            else
            {
                _entry = updated;
                _sessionAttributesOverride = null;
                _sessionConnect = null;
                _pendingConnect = null;
                LoadLinkedOrLocalMetadata();
                _properties = null; // non-owning cache; any held PropertiesObject keeps this TableDef alive until its OnFinalRelease
                _suppressReloadOnRelist = true;
                try
                {
                    _fields?.Relist();
                    RefreshHeldFieldsFromDefinition(clearValidationOverride: true);
                    _indexes?.Relist();
                }
                finally
                {
                    _suppressReloadOnRelist = false;
                }
            }
        }
        else if (!IsLinked)
        {
            Definition = _owner.Database.Definition(_entry, out _definitionFailure);
        }
    }

    private CallResult RecordCountValue()
    {
        RebindIfRecreated();
        if (!DroppedByPeer
            && !LocallyDropped
            && _owner.Database.Workspace.Transactions.Depth == 0
            && _owner.Database.Session.TryGetExternalPreservedRowCount(_entry.Id) is int externalCached)
        {
            return Int32(externalCached);
        }
        if (_owner.Database.TryGetCachedTableDefRowCount(_entry.Id) is int cached)
        {
            return Int32(cached);
        }
        if (!DroppedByPeer && !LocallyDropped)
        {
            Definition = _owner.Database.Definition(_entry, out _definitionFailure);
        }
        if (Definition is not { } d)
        {
            return DefinitionFailure();
        }
        // qualified.md (r-q19-growth-open): TableDef.RecordCount remembers its first read in the Database session until TableDefs.Refresh.
        int count = (int)d.RowCount;
        _owner.Database.CacheTableDefRowCount(_entry.Id, count);
        return Int32(count);
    }

    /// <summary>DateCreated and LastUpdated of a TableDef whose table another binding dropped: VT_DATE 0 (mh-held-tdf-after-drop-* calls 51, 55).</summary>
    private static CallResult DroppedDate => CallResult.OfScalar(Foundation.VarType.Date, 0L);

    /// <summary>
    /// The owning TableDefs was refreshed after another binding dropped this table: every member of this TableDef, its
    /// Fields and Indexes collections and its fields fail 3420 from now on (mh-held-tdf-after-drop-* calls 113–143).
    /// </summary>
    internal void InvalidateDropped() => _dropped = true;

    public TableDefinition? Definition { get; private set; }

    internal bool IsSystem => (_entry.Flags & SystemObjectFlag) != 0;

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) =>
        member.Name is "Fields" or "Indexes" or "Properties";

    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, Foundation.VarType sourceType) =>
        member.Kind == InvokeKind.PropertyPut && member.Name is "ValidationRule" or "ValidationText" or "Name" && sourceType != Foundation.VarType.Bstr
            ? Failure.NotImplemented($"TableDef.{member.Name} put of variant type {sourceType} (not recorded)")
            : member.Kind == InvokeKind.PropertyPut && member.Name == "Attributes" && sourceType is not (Foundation.VarType.I4 or Foundation.VarType.I2)
                ? Failure.NotImplemented($"TableDef.Attributes put of variant type {sourceType} (not recorded)")
                : null;

    /// <summary>Update this TableDef's cached catalog entry after an in-place rename and reload its definition and blob.</summary>
    internal void UpdateRenamedEntry(CatalogEntry entry)
    {
        _entry = entry;
        _sessionAttributesOverride = null;
        Refresh();
    }

    internal void SetSessionAttributes(int attributes) => _sessionAttributesOverride = attributes;

    private CallResult PutAttributes(nint valueArg)
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt is not (Foundation.VarType.I4 or Foundation.VarType.I2) || Args.Int32(valueArg, omitted: null) is not { } attributes)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.Attributes put of variant type {vt} (not recorded)"));
        }
        return _owner.Database.SetTableAttributes(this, attributes);
    }

    private CallResult PutName(nint valueArg)
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.Name put of variant type {vt} (not recorded)"));
        }
        string newName = Args.Text(valueArg) ?? "";
        return _owner.Database.RenameTable(this, newName);
    }

    private CallResult PutConnect(nint valueArg)
    {
        if (!IsLinked)
        {
            // f814d88706.a1 call 77: TableDef.Connect put on a local table fails 3219 without IErrorInfo.
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (_entry.Type != 6)
        {
            return LinkedNotModelled("TableDef.Connect put");
        }
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.Connect put of variant type {vt} (not recorded)"));
        }
        string text = Args.Text(valueArg) ?? "";
        _pendingConnect = text;
        _sessionConnect = text;
        return CallResult.Nothing;
    }

    private CallResult RefreshLink()
    {
        if (!IsLinked)
        {
            // f814d88706.a1 call 79: local TableDef.RefreshLink fails 3219 without IErrorInfo.
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (_entry.Type != 6)
        {
            return LinkedNotModelled("TableDef.RefreshLink");
        }
        return _owner.Database.RefreshLinkedTable(this, _pendingConnect ?? EffectiveConnect);
    }

    /// <summary>
    /// Reload this TableDef's catalog row, TableDef page, and MR2 property blob after a property put or catalog DDL
    /// published a new catalog image, keeping held <see cref="DefinitionFieldObject"/> wrappers live against the
    /// updated blob (W-08, r-q37; W-07, r-q46).
    /// </summary>
    internal void Refresh(bool preserveProperties = false)
    {
        if (DroppedByPeer)
        {
            // evidence/r-q106-ready-gate/action-deleted-record-and-multiuser-lock-edges-accdb-mdb
            // (c25c5afc7d.a1 calls a:185-190 ACCDB, a:368-373 MDB):
            // after a peer drops the table and Idle(8) refreshes the catalog, a held TableDef and its
            // Fields collection keep their cached metadata (Name, Fields.Count, Fields.Refresh() all succeed
            // hr=0) until TableDefs.Refresh() invalidates the TableDef.
            return;
        }
        CatalogEntry? updated = CurrentLocalTableEntry();
        if (updated is not null)
        {
            _entry = updated;
        }
        LoadLinkedOrLocalMetadata();
        if (!preserveProperties)
        {
            _properties = null; // non-owning cache; any held PropertiesObject keeps this TableDef alive until its OnFinalRelease
        }
    }

    internal CallResult LinkedNotModelled(string member) =>
        CallResult.Fail(Failure.NotModelled("NotModelled.LinkedTableDef", $"{member} on linked TableDef '{_entry.Name}' is not modelled (Track B)"));

    private static CallResult Live(ComObject self, Func<TableDefObject, CallResult> op)
    {
        var t = (TableDefObject)self;
        return t.Invalid ? t.Fail(3420, DaoErrors.ObjectInvalid) : op(t);
    }

    private CallResult DefinitionFailure() => CallResult.Fail(Failure.NotImplemented("TableDef member when the TableDef cannot be read: " + _definitionFailure));

    internal bool HasBlobFailure => _blobFailure is not null;

    internal CallResult BlobFailure() => CallResult.Fail(Failure.NotImplemented("TableDef member when the property blob cannot be read: " + _blobFailure));

    /// <summary>ValidationRule and ValidationText: the stored value of the table's own map (CAT-P), "" when none is stored.</summary>
    private CallResult StoredText(string name)
    {
        RebindIfRecreated();
        if (_blobFailure is not null)
        {
            return BlobFailure();
        }
        StoredProperty? stored = Blob?.ObjectMap?.Properties.FirstOrDefault(p => p.Name == name);
        return stored is null ? Text("") : PropertyObject.StoredValue(stored);
    }

    private CallResult PutValidationProperty(FieldValidationProperty property, nint valueArg)
    {
        RebindIfRecreated();
        if (DroppedByPeer)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put on a TableDef dropped by another binding (not recorded)"));
        }
        if (LocallyDropped)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put on a locally dropped TableDef (not recorded)"));
        }
        if (_owner.Database.ReadOnly)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put on a read-only Database (not recorded)"));
        }
        if (_owner.Database.InheritedWritable)
        {
            return DatabaseObject.InheritedWriteRefusal($"TableDef.{property} put");
        }
        if (IsSystem)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put on a system table (not recorded)"));
        }
        if (_owner.Database.Workspace.Transactions.Depth > 0)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put inside BeginTrans (not recorded)"));
        }
        if (Definition is not { } definition)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put when the TableDef cannot be read"));
        }
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotImplemented($"TableDef.{property} put of variant type {vt} (not recorded)"));
        }
        string text = Args.Text(valueArg) ?? "";
        return _owner.Database.SetTableValidationProperty(this, definition, property, text);
    }

    /// <summary>The 12 built-ins, then the table's own stored properties (r-dao-1b/tabledef-properties-enumerated: Description, r-q51-codecs-props-compact/prop-tdf-lifecycle-accdb).</summary>
    private CallResult PropertiesCollection()
    {
        if (AcquirePropertiesCollection(out CallResult? error) is not { } props)
        {
            return error!.Value;
        }
        CallResult result = Object(props);
        props.Release();
        return result;
    }

    private CallResult CreateField(nint name, nint type, nint size) =>
        NewFieldObject.Create(Engine, forAttachedTable: true, isJet4: _owner.Database.Profile.Format == FileFormat.Jet4, name, type, size);

    private CallResult FieldsCollection()
    {
        if (AcquireFieldsCollection(out CallResult? error) is not { } fields)
        {
            return error!.Value;
        }
        CallResult result = Object(fields);
        fields.Release();
        return result;
    }

    internal DefinitionCollection? AcquireFieldsCollection() => AcquireFieldsCollection(out _);

    private DefinitionCollection? AcquireFieldsCollection(out CallResult? error)
    {
        error = null;
        RebindIfRecreated();
        if (!LocallyDropped && !IsLinked && Definition is not { } d)
        {
            error = DefinitionFailure();
            return null;
        }
        if (_fields is { } existing)
        {
            existing.AddRef();
            return existing;
        }
        (IReadOnlyList<string> names, Func<DefinitionCollection, int, DaoObject> make, _) = FieldsMembership(reload: false);
        var created = new DefinitionCollection(
            DaoTypes.Fields,
            "DAO.Fields",
            _owner.Database,
            names,
            make,
            parentOwner: this,
            onParentReleased: ClearFieldsCache)
        {
            ClosedSource = "DAO.TableDef", // 3420 after Close from the owner (r-q-wire/retain-tabledef-after-db-close call 19)
            EmptyNameSource = "DAO.TableDef", // r-dao-1-err-1/coll-name-variants: Item("") of a TableDef's Fields
            Membership = () => FieldsMembership(reload: !_relistFieldsFromCache),
            Refreshed = (_, _) => RefreshHeldFieldsFromDefinition(),
            PreserveHeldByName = true,
            Appender = (c, arg) => c.Database.AppendField(this, c, arg),
            Deleter = (c, nameArg) => IsLinked
                ? LinkedNotModelled("TableDef.Fields.Delete")
                : c.Database.DeleteField(this, c, nameArg),
            Gap = IsLinked && Definition is null && _linkedTargetError != LinkedTargetError.UnrecognizedFormat
                ? $"NotModelled.LinkedTableDefFields: TableDef.Fields membership on linked table '{_entry.Name}' is not modelled (Track B)"
                : null,
            IsOwnerInvalid = () => _dropped,
            OwnerInvalidSource = "DAO.TableDef", // r-q47-bigint-expr-edges/mh-held-tdf-after-drop-* call 125
            ObjectIndexFailure = (3421, DaoErrors.ConversionError), // r-q-cursor-dao/errorder-dispatch-ordinal-by-collection call 30
        };
        _fields = created;
        return created;
    }

    private void ClearFieldsCache(DefinitionCollection collection)
    {
        if (ReferenceEquals(_fields, collection))
        {
            _fields = null;
        }
    }

    internal void RelistFieldsFromCache((string OldName, string NewName)? renamed = null)
    {
        if (_fields is null)
        {
            return;
        }
        _relistFieldsFromCache = true;
        try
        {
            _fields.Relist(renamed: renamed);
        }
        finally
        {
            _relistFieldsFromCache = false;
        }
    }

    internal void NotifyFieldRenamed(string oldName, string newName)
    {
        if (_sessionFieldOrder is null)
        {
            return;
        }
        for (int i = 0; i < _sessionFieldOrder.Count; i++)
        {
            if (string.Equals(_sessionFieldOrder[i], oldName, StringComparison.OrdinalIgnoreCase))
            {
                _sessionFieldOrder[i] = newName;
                break;
            }
        }
    }

    internal void RefreshHeldFieldsFromDefinition(bool clearValidationOverride = false)
    {
        if (_fields is null || Definition is not { } d)
        {
            return;
        }
        foreach ((string _, DaoObject wrapper) in _fields.SnapshotHeld())
        {
            if (wrapper is NewFieldObject nf)
            {
                nf.MarkRefreshed();
            }
            DefinitionFieldObject? field = wrapper switch
            {
                DefinitionFieldObject defField => defField,
                NewFieldObject { AttachedField: { } attached } => attached,
                _ => null,
            };
            if (field is not null)
            {
                ColumnDescriptor? match = d.Columns.FirstOrDefault(c => string.Equals(c.Name, field.Name, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    field.UpdateColumn(match);
                    if (clearValidationOverride)
                    {
                        field.ResetValidationRuleOverride();
                    }
                    field.InvalidateProperties();
                }
                else
                {
                    field.InvalidateDeleted();
                    if (wrapper is NewFieldObject deletedNew)
                    {
                        deletedNew.InvalidateDeleted();
                    }
                }
            }
        }
    }

    internal static bool IsVisibleTableDefColumn(ColumnDescriptor column) =>
        !(column.TypeCode == NativeTypes.Complex && (column.ExtendedFlags & 0x20) != 0);

    private (IReadOnlyList<string> Names, Func<DefinitionCollection, int, DaoObject> Make, string? Failure) FieldsMembership(bool reload)
    {
        if (LocallyDropped || (IsLinked && Definition is null))
        {
            return ([], static (_, _) => throw new InvalidOperationException(), null);
        }
        if (reload && !_suppressReloadOnRelist)
        {
            _owner.Database.ClearUnrefreshedAppendedComplexFields(_entry.Id);
            Refresh();
        }
        if (Definition is not { } d)
        {
            return ([], static (_, _) => throw new InvalidOperationException(), "TableDef cannot be read: " + _definitionFailure);
        }
        if (IsSystem)
        {
            return ([], static (_, _) => throw new InvalidOperationException(), null);
        }
        // r-cplx-rebuild/calc-schema-change calls 69, 84, 99, 127 &
        // evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb (a2871bf4f5.a1 calls 90-93):
        // TableDef.Fields stays cached in the Database session across SQL ALTER TABLE DROP COLUMN (including complex
        // column DAO Type, e.g. 109 after MSysComplexColumns row removal) until TableDef.Fields.Refresh() or
        // TableDefs.Refresh(), while DAO Field.Name put, Fields.Append, and Fields.Delete update that cached membership in place.
        if (!reload && !IsLinked && !DroppedByPeer
            && _owner.Database.TryGetCachedTableDefFields(_entry.Id) is { } cachedEntries)
        {
            (ColumnDescriptor Column, PropertyBlob? Blob, int? CachedComplexDaoType)[] cached = [.. cachedEntries];
            _sessionFieldOrder = [.. cached.Select(c => c.Column.Name)];
            return ([.. cached.Select(c => c.Column.Name)], (c, i) => new DefinitionFieldObject(c, this, cached[i].Column, null, i, cachedBlob: cached[i].Blob, cachedComplexDaoType: cached[i].CachedComplexDaoType), null);
        }
        ColumnDescriptor[] visibleColumns = [.. d.Columns.Where(IsVisibleTableDefColumn)];
        // Keep the TableDef.Fields collection in its initial session order across Field.OrdinalPosition puts and
        // Fields.Refresh() (r-dao-1b/coll-fields-ordinalposition #20-21, r-q58-ready-gate/coll-fields-ordinalposition-accdb #39-40),
        // while reconciling appended/deleted columns and refreshing each ColumnDescriptor (including its updated ColumnId).
        if (_sessionFieldOrder is null)
        {
            _sessionFieldOrder = [.. visibleColumns.Select(c => c.Name)];
        }
        else
        {
            List<string> next = new(visibleColumns.Length);
            foreach (string existing in _sessionFieldOrder)
            {
                if (visibleColumns.Any(c => string.Equals(c.Name, existing, StringComparison.OrdinalIgnoreCase)))
                {
                    next.Add(existing);
                }
            }
            foreach (ColumnDescriptor col in visibleColumns)
            {
                if (!next.Any(n => string.Equals(n, col.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    next.Add(col.Name);
                }
            }
            _sessionFieldOrder = next;
        }
        var ordered = new (ColumnDescriptor Column, int? CachedComplexDaoType)[_sessionFieldOrder.Count];
        int tableId = (int)d.FirstPage;
        for (int i = 0; i < _sessionFieldOrder.Count; i++)
        {
            string colName = _sessionFieldOrder[i];
            ColumnDescriptor col = visibleColumns.First(c => string.Equals(c.Name, colName, StringComparison.OrdinalIgnoreCase));
            int? complexDaoType = col.TypeCode == NativeTypes.Complex
                ? (_owner.Database.IsUnrefreshedAppendedComplexField(_entry.Id, col.Name)
                    ? NativeTypes.Complex
                    : _owner.Database.ResolveTableComplexColumnDaoType(this, tableId, col.Name))
                : null;
            ordered[i] = (col, complexDaoType);
        }
        if (!IsLinked && !DroppedByPeer)
        {
            _owner.Database.CacheTableDefFields(_entry.Id, ordered, Blob);
        }
        return ([.. ordered.Select(c => c.Column.Name)], (c, i) => new DefinitionFieldObject(c, this, ordered[i].Column, null, i, cachedBlob: Blob, cachedComplexDaoType: ordered[i].CachedComplexDaoType), null);
    }

    private CallResult IndexesCollection()
    {
        if (AcquireIndexesCollection(out CallResult? error) is not { } indexes)
        {
            return error!.Value;
        }
        CallResult result = Object(indexes);
        indexes.Release();
        return result;
    }

    internal DefinitionCollection? AcquireIndexesCollection() => AcquireIndexesCollection(out _);

    private DefinitionCollection? AcquireIndexesCollection(out CallResult? error)
    {
        error = null;
        RebindIfRecreated();
        if (Definition is not { } d)
        {
            error = DefinitionFailure();
            return null;
        }
        if (_indexes is { } existing)
        {
            existing.AddRef();
            return existing;
        }
        (IReadOnlyList<string> names, Func<DefinitionCollection, int, DaoObject> make, string? fail) = IndexesMembership(reload: false);
        if (fail is not null)
        {
            string detail = fail.StartsWith("NotModelled.IndexNameOrder:", StringComparison.Ordinal)
                ? fail["NotModelled.IndexNameOrder:".Length..].TrimStart()
                : fail;
            error = CallResult.Fail(Failure.NotModelled("NotModelled.IndexNameOrder", detail));
            return null;
        }
        var created = new DefinitionCollection(
            DaoTypes.Indexes,
            "DAO.Indexes",
            _owner.Database,
            names,
            make,
            parentOwner: this,
            onParentReleased: ClearIndexesCache)
        {
            Denied = IsSystem ? (3110, DaoErrors.NoReadDefinitions(_entry.Name)) : null,
            ClosedSource = "DAO.TableDef", // 3420 after Close from the owner (r-dao-1-err-1/life-database-workspace-close)
            ObjectIndexFailure = (3421, DaoErrors.ConversionError), // r-q-cursor-dao/errorder-dispatch-ordinal-by-collection call 36
            Membership = () => IndexesMembership(reload: true),
            BeforeRefresh = _ => _owner.Database.InvalidateIndexDistinctCounts(_entry.Id),
            Refreshed = static (_, held) =>
            {
                foreach ((string _, DaoObject wrapper) in held)
                {
                    if (wrapper is NewIndexObject nix)
                    {
                        nix.MarkRefreshed();
                    }
                }
            },
            PreserveHeldByName = true,
            Appender = (c, arg) => c.Database.AppendIndex(this, c, arg),
            Deleter = (c, nameArg) => c.Database.DeleteIndex(this, c, nameArg),
            IsOwnerInvalid = () => _dropped, // r-q47-bigint-expr-edges/mh-held-tdf-after-drop-* call 137: 3420 from DAO.TableDef
            OwnerInvalidSource = "DAO.TableDef",
        };
        _indexes = created;
        return created;
    }

    private void ClearIndexesCache(DefinitionCollection collection)
    {
        if (ReferenceEquals(_indexes, collection))
        {
            _indexes = null;
        }
    }

    private (IReadOnlyList<string> Names, Func<DefinitionCollection, int, DaoObject> Make, string? Failure) IndexesMembership(bool reload)
    {
        if (reload)
        {
            if (!_suppressReloadOnRelist)
            {
                Refresh();
            }
        }
        if (Definition is not { } d)
        {
            return ([], static (_, _) => throw new InvalidOperationException(), "TableDef cannot be read: " + _definitionFailure);
        }
        LogicalIndex[] listed = [];
        if (!IsSystem)
        {
            LogicalIndex[]? sorted = _owner.Database.Collation is { Sort: not null } order
                ? ListedIndexes.Of(d, _owner.Database.Format.IndexDescriptor, order)
                : ListedIndexes.OfPlainNames(d, _owner.Database.Format.IndexDescriptor);
            if (sorted is null)
            {
                return ([], static (_, _) => throw new InvalidOperationException(), $"NotModelled.IndexNameOrder: the Indexes of '{_entry.Name}' in a sort order outside the General family or with unrecorded characters in index names (FMT1-INDEX-ENUM was asked under General)");
            }
            listed = sorted;
            if (reload && _indexes is not null)
            {
                foreach (LogicalIndex li in listed)
                {
                    DaoObject? held = _indexes.FindHeld(li.Name);
                    if (held is IndexObject ix)
                    {
                        ix.Rebind(d, li);
                    }
                    else if (held is NewIndexObject nix)
                    {
                        nix.Rebind(d, li);
                    }
                }
            }
        }
        return ([.. listed.Select(i => i.Name)], (c, i) => new IndexObject(this, c, d, listed[i]), null);
    }

    /// <summary>
    /// <c>_TableDef.OpenRecordset(Type, Options)</c> (dispid 1610809362; W-08 / R-DAO-1 / R-FMT-1): opens a recordset
    /// (omitted default / <c>dbOpenTable (1)</c> / <c>dbOpenDynaset (2)</c> / <c>dbOpenSnapshot (4)</c>, omitted
    /// <c>Options</c>) over a live local table via <see cref="DatabaseObject.OpenLocalTableRecordset"/>
    /// (<c>r-fmt-1/read-accdb-*</c>, <c>r-fmt-1/read-mdb-*</c>, <c>r-wire/ident-tabledef-vs-recordset</c> call 15,
    /// <c>r-fix-fmt-sort/fmt1-*</c>, <c>r-q74-lab-ready-gate/com-stream-dao-readonly-find-olechunk-accdb</c> calls 232-233; system tables fail 3112
    /// from <c>DAO.Database</c>). Deleted/stale TableDefs, <c>Type</c> outside <c>1|2|4</c>, non-numeric <c>Type</c>, and
    /// explicit <c>Options</c> stay refused by name.
    /// </summary>
    private CallResult OpenRecordset(nint typeArg, nint optionsArg)
    {
        CatalogEntry? liveEntry = _owner.Database.Catalog.LocalTables(_owner.Database.Format)
            .FirstOrDefault(e => e.Id == _entry.Id && string.Equals(e.Name, _entry.Name, StringComparison.OrdinalIgnoreCase));
        NativeVariant optionsDeref = optionsArg != 0 ? ByRefValues.Dereference(Args.Cell(optionsArg)) : default;
        bool optionsMissing = optionsArg == 0 || TypedCall.IsMissing(&optionsDeref);
        NativeVariant typeDeref = typeArg != 0 ? ByRefValues.Dereference(Args.Cell(typeArg)) : default;
        bool typeMissing = typeArg == 0 || TypedCall.IsMissing(&typeDeref);
        if (liveEntry is null)
        {
            // Another binding of the file dropped the table: dbOpenSnapshot (VT_I2/VT_I4 4) with Options omitted fails 3078 from
            // DAO.Database (r-q47-bigint-expr-edges/mh-held-tdf-after-drop-accdb calls 75, 102, 202).
            if (DroppedByPeer && optionsMissing && !typeMissing)
            {
                Foundation.VarType droppedTypeVt = (Foundation.VarType)typeDeref.Vt;
                int? droppedRequestedType = droppedTypeVt switch
                {
                    Foundation.VarType.I2 => (short)typeDeref.Int64,
                    Foundation.VarType.I4 => (int)typeDeref.Int64,
                    _ => null,
                };
                if (droppedRequestedType == 4)
                {
                    return CallResult.Fail(Failure.Dao(3078, "DAO.Database", global::CalcDb.Sql.SqlMessages.NoInputTable(_entry.Name)));
                }
            }
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.TableDefOpenRecordsetStale",
                $"TableDef.OpenRecordset on deleted or stale TableDef '{_entry.Name}' (3265/3420/3011 is not recorded)"));
        }
        if (!optionsMissing)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.TableDefOpenRecordsetOptions",
                $"TableDef.OpenRecordset with explicit Options ({(Foundation.VarType)optionsDeref.Vt}) is not recorded (only omitted Options is recorded)"));
        }
        int? recordsetType = null;
        if (!typeMissing)
        {
            Foundation.VarType typeVt = (Foundation.VarType)typeDeref.Vt;
            if (typeVt is not (Foundation.VarType.I2 or Foundation.VarType.I4))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.TableDefOpenRecordsetArguments",
                    $"TableDef.OpenRecordset with Type of variant type {typeVt} is not recorded (only VT_I2/VT_I4 1, 2, or 4 is recorded)"));
            }
            int requestedType = typeVt == Foundation.VarType.I2 ? (short)typeDeref.Int64 : (int)typeDeref.Int64;
            if (requestedType is not (1 or 2 or 4))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.TableDefOpenRecordsetType",
                    $"TableDef.OpenRecordset with Type {requestedType} is not recorded (only 1, 2, or 4 is recorded)"));
            }
            recordsetType = requestedType;
        }
        if (_owner.Database.Workspace.Transactions.Depth == 0)
        {
            _owner.Database.RefreshIfPageTimeoutExpired();
            liveEntry = _owner.Database.Catalog.LocalTables(_owner.Database.Format)
                .FirstOrDefault(e => e.Id == _entry.Id && string.Equals(e.Name, _entry.Name, StringComparison.OrdinalIgnoreCase));
            if (liveEntry is null)
            {
                if (DroppedByPeer && optionsMissing && recordsetType == 4)
                {
                    return CallResult.Fail(Failure.Dao(3078, "DAO.Database", global::CalcDb.Sql.SqlMessages.NoInputTable(_entry.Name)));
                }
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.TableDefOpenRecordsetStale",
                    $"TableDef.OpenRecordset on deleted or stale TableDef '{_entry.Name}' (3265/3420/3011 is not recorded)"));
            }
        }
        return _owner.Database.OpenLocalTableRecordset(liveEntry, type: recordsetType, options: 0, lockEdit: null, fromTableDef: true);
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _fields = null;
        _indexes = null;
        _properties = null;
        _owner.Database.UntrackTableDef(this);
        _owner.Released(this);
        _owner.Release();
    }

    internal PropertiesObject? AcquirePropertiesCollection(out CallResult? error)
    {
        error = null;
        if (IsLinked)
        {
            error = LinkedNotModelled("TableDef.Properties");
            return null;
        }
        if (_blobFailure is not null)
        {
            error = BlobFailure();
            return null;
        }
        if (_properties is { } existing)
        {
            existing.AddRef();
            return existing;
        }
        PropertyMutationHost? host = IsSystem
            ? null
            : new PropertyMutationHost(
                Append: prop => _owner.Database.MutateUserProperty(_entry.Root, $"TableDef '{_entry.Name}'", PropertySectionKind.ObjectValues, "", prop.Name, prop, isAppend: true, tableDef: this),
                Update: prop => _owner.Database.MutateUserProperty(_entry.Root, $"TableDef '{_entry.Name}'", PropertySectionKind.ObjectValues, "", prop.Name, prop, isAppend: false, tableDef: this),
                Delete: name => _owner.Database.MutateUserProperty(_entry.Root, $"TableDef '{_entry.Name}'", PropertySectionKind.ObjectValues, "", name, propertyValue: null, isAppend: false, tableDef: this),
                Refresh: () =>
                {
                    _owner.Database.RefreshIfPageTimeoutExpired();
                    Refresh(preserveProperties: true);
                    return _blobFailure is not null
                        ? (null, BlobFailure())
                        : (BuiltInProperties.With(BuiltInProperties.TableDef, Blob?.ObjectMap), null);
                });
        var created = new PropertiesObject(
            this,
            BuiltInProperties.With(BuiltInProperties.TableDef, Blob?.ObjectMap),
            host,
            holdsOwner: true,
            onOwnerReleased: ClearPropertiesCache);
        _properties = created;
        return created;
    }

    private void ClearPropertiesCache(PropertiesObject properties)
    {
        if (ReferenceEquals(_properties, properties))
        {
            _properties = null;
        }
    }
}

/// <summary>
/// The logical indexes a TableDef lists (qualified.md R-FMT-1 FMT1-INDEX-ENUM; task 6fsf): in name order under the
/// database's text order (General: underscore before digits before letters, upper and lower case together:
/// r-q-fmt-sort/index-enum-order-accdb), without the foreign-key entries on a relationship's primary side. Those entries
/// (index type 2, related-table type 1; named ".rF" and ".rB" in r-dao-1b-rich, three characters stored and decoded in
/// full) are never listed: r-dao-1b/index-members-each lists Parent's five indexes without ".rF" and Child's PK_Child and
/// RelMain (type 2, related-table type 2, the secondary side) without ".rB".
/// </summary>
internal static class ListedIndexes
{
    /// <summary>The related-table type of a relationship's primary side (II-05 §1.3: 1 primary, 2 secondary).</summary>
    private const byte PrimarySide = 1;

    public static LogicalIndex[]? Of(IReadOnlyList<LogicalIndex> stored, IndexDescriptorRules rules, CalcDb.Values.Scalar.TextCollation order) =>
        OfCore(Visible(stored, rules, definition: null), order);

    public static LogicalIndex[]? Of(TableDefinition definition, IndexDescriptorRules rules, CalcDb.Values.Scalar.TextCollation order) =>
        OfCore(Visible(definition.LogicalIndexes, rules, definition), order);

    private static LogicalIndex[]? OfCore(IEnumerable<LogicalIndex> visible, CalcDb.Values.Scalar.TextCollation order)
    {
        // Stable insertion sort checking TryCompare so unrecorded non-General characters return null cleanly instead of throwing.
        LogicalIndex[] items = [.. visible];
        for (int i = 1; i < items.Length; i++)
        {
            LogicalIndex key = items[i];
            int j = i - 1;
            while (j >= 0)
            {
                if (!order.TryCompare(items[j].Name, key.Name, out int cmp))
                {
                    return null;
                }
                if (cmp <= 0)
                {
                    break;
                }
                items[j + 1] = items[j];
                j--;
            }
            items[j + 1] = key;
        }
        return items;
    }

    /// <summary>
    /// The listed indexes in a sort order CalcDb has no collation for (outside the General family): in name order when no
    /// name pair's order can depend on the sort order, that is, when each adjacent pair first differs at two ASCII letters
    /// or digits, compared case-insensitively (r-sort-3b/lu-unique-survivors, CollatingOrder 2057: IX_K, IX_KD, PK_T and
    /// PK_UQ, UX_K in name order). Null when a pair first differs elsewhere (an underscore, punctuation, a non-ASCII unit).
    /// </summary>
    public static LogicalIndex[]? OfPlainNames(IReadOnlyList<LogicalIndex> stored, IndexDescriptorRules rules) =>
        OfPlainNamesCore(Visible(stored, rules, definition: null));

    public static LogicalIndex[]? OfPlainNames(TableDefinition definition, IndexDescriptorRules rules) =>
        OfPlainNamesCore(Visible(definition.LogicalIndexes, rules, definition));

    private static LogicalIndex[]? OfPlainNamesCore(IEnumerable<LogicalIndex> visible)
    {
        LogicalIndex[] listed = [.. visible.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)];
        for (int k = 1; k < listed.Length; k++)
        {
            string a = listed[k - 1].Name, b = listed[k].Name;
            int at = 0;
            while (at < a.Length && at < b.Length && char.ToUpperInvariant(a[at]) == char.ToUpperInvariant(b[at]))
            {
                at++;
            }
            // One name a prefix of the other orders the same in every sort order; two equal names keep their stored order.
            if (at < a.Length && at < b.Length && !(char.IsAsciiLetterOrDigit(a[at]) && char.IsAsciiLetterOrDigit(b[at])))
            {
                return null;
            }
        }
        return listed;
    }

    private static IEnumerable<LogicalIndex> Visible(IReadOnlyList<LogicalIndex> stored, IndexDescriptorRules rules, TableDefinition? definition)
    {
        if (definition is null)
        {
            return stored.Where(i => !(i.IndexType == rules.ForeignKeyType && i.RelatedTableType == PrimarySide));
        }
        var physByNum = new Dictionary<int, PhysicalIndex>(definition.PhysicalIndexes.Count);
        foreach (PhysicalIndex p in definition.PhysicalIndexes)
        {
            physByNum[p.Number] = p;
        }
        HashSet<int>? complexColNums = null;
        foreach (ColumnDescriptor col in definition.Columns)
        {
            if (col.TypeCode == NativeTypes.Complex)
            {
                (complexColNums ??= []).Add(col.PhysicalNumber);
            }
        }
        return stored.Where(i =>
        {
            if (i.IndexType == rules.ForeignKeyType && i.RelatedTableType == PrimarySide)
            {
                return false;
            }
            if (physByNum.TryGetValue(i.PhysicalNumber, out PhysicalIndex? phys))
            {
                if ((phys.ExtendedFlags & 0x02) != 0)
                {
                    return false;
                }
                if (complexColNums is not null && phys.Columns.Any(ic => complexColNums.Contains(ic.PhysicalNumber)))
                {
                    return false;
                }
            }
            return true;
        });
    }
}

/// <summary>
/// An Index of a TableDef (II-05 §1; r-cat-1b/index-members-ddl, evidence/r-q-fmt-sort/dc-rules-accdb,
/// evidence/r-q10-statistics-words): Primary and Foreign from the logical index type, Unique, IgnoreNulls and Required
/// from the physical tree's flags, Clustered False, DistinctCount the physical index's stored UniqueEntryCount word
/// (word1), and its Fields.
/// </summary>
internal sealed unsafe class IndexObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Index;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, x => Text(x._logical.Name)))
        .Put("Name", (self, args) => { nint value = args[^1]; return Live(self, x => x.PutName(value)); })
        .Get("Primary", (self, args) => Live(self, x => Bool(x._logical.IndexType == x.Rules.PrimaryKeyType)))
        .Put("Primary", (self, args) => Live(self, x => x.Fail(3268, DaoErrors.CannotSetOnceInCollection)))
        .Get("Foreign", (self, args) => Live(self, x => Bool(x._logical.IndexType == x.Rules.ForeignKeyType)))
        .Get("Unique", (self, args) => Live(self, x => Bool(x._physical.Unique(x.Rules))))
        .Put("Unique", (self, args) => Live(self, x => x.Fail(3268, DaoErrors.CannotSetOnceInCollection)))
        .Get("IgnoreNulls", (self, args) => Live(self, x => Bool(x._physical.IgnoreNulls(x.Rules))))
        .Put("IgnoreNulls", (self, args) => Live(self, x => x.Fail(3268, DaoErrors.CannotSetOnceInCollection)))
        .Get("Required", (self, args) => Live(self, x => Bool(x._physical.Required(x.Rules))))
        .Put("Required", (self, args) => Live(self, x => x.Fail(3268, DaoErrors.CannotSetOnceInCollection)))
        .Get("Clustered", (self, args) => Live(self, x => Bool(false)))
        .Put("Clustered", (self, args) => Live(self, x => x.Fail(3268, DaoErrors.CannotSetOnceInCollection)))
        .Get("DistinctCount", (self, args) => Live(self, x => x.DistinctCount()))
        .Get("Fields", (self, args) => Live(self, x => x.FieldsCollection()))
        .Get("Properties", (self, args) => Live(self, x => x.PropertiesCollection()))
        .Method("CreateField", (self, args) => { nint name = args.Length > 0 ? args[0] : 0; return Live(self, x => NewIndexFieldObject.Create(x.Engine, name)); })
        .Method("CreateProperty", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint type = args.Length > 1 ? args[1] : 0;
            nint value = args.Length > 2 ? args[2] : 0;
            nint ddl = args.Length > 3 ? args[3] : 0;
            return Live(self, x =>
                x._tableDef.IsLinked
                    ? x._tableDef.LinkedNotModelled("Index.CreateProperty")
                    : !x._owner.Database.Profile.IsAce
                        ? CallResult.Fail(Failure.NotModelled(
                            "NotModelled.IndexCreatePropertyMdb",
                            "Index.CreateProperty on Jet 4 MDB is not recorded (only ACCDB is recorded in evidence/r-fix-cat-txn/create-props-accdb)"))
                        : PropertyObject.CreateDraft(x.Engine, x.Source, name, type, value, ddl));
        });

    private readonly TableDefObject _tableDef;
    private readonly DefinitionCollection _owner;
    private TableDefinition _table;
    private LogicalIndex _logical;
    private PhysicalIndex _physical;
    private DefinitionCollection? _fields;
    private PropertiesObject? _properties;
    private bool _deleted;

    public override bool Invalid => _deleted || _owner.Invalid;

    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, Foundation.VarType sourceType) =>
        member.Kind == InvokeKind.PropertyPut && member.Name == "Name" && sourceType != Foundation.VarType.Bstr
            ? Failure.NotImplemented($"Index.Name put of variant type {sourceType} (not recorded)")
            : null;

    private CallResult PutName(nint valueArg)
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotImplemented($"Index.Name put of variant type {vt} (not recorded)"));
        }
        string newName = Args.Text(valueArg) ?? "";
        return _owner.Database.RenameIndex(_tableDef, _owner, this, _logical, newName);
    }

    internal void Rebind(TableDefinition table, LogicalIndex logical)
    {
        if (table.PhysicalOf(logical) is { } physical)
        {
            _table = table;
            _logical = logical;
            _physical = physical;
            if (_fields is not null)
            {
                ColumnDescriptor[] columns = [.. physical.Columns.Select(ic => table.Columns.First(c => c.PhysicalNumber == ic.PhysicalNumber))];
                var preserved = new Dictionary<int, DaoObject>();
                IReadOnlyList<(string Name, DaoObject Wrapper)> snap = _fields.SnapshotHeld();
                List<(int SnapIndex, DefinitionFieldObject Field)>? remaining = null;
                for (int s = 0; s < snap.Count; s++)
                {
                    if (snap[s].Wrapper is not DefinitionFieldObject f)
                    {
                        continue;
                    }
                    int newOrd = Array.FindIndex(columns, c => string.Equals(c.Name, snap[s].Name, StringComparison.OrdinalIgnoreCase));
                    if (newOrd >= 0 && !preserved.ContainsKey(newOrd))
                    {
                        f.UpdateIndexColumn(columns[newOrd], physical.Columns[newOrd], newOrd);
                        f.InvalidateProperties();
                        preserved[newOrd] = f;
                    }
                    else
                    {
                        (remaining ??= []).Add((s, f));
                    }
                }
                if (remaining is not null)
                {
                    foreach ((int _, DefinitionFieldObject f) in remaining)
                    {
                        int oldPhys = f.Column.PhysicalNumber;
                        int newOrd = Array.FindIndex(columns, c => c.PhysicalNumber == oldPhys);
                        if (newOrd >= 0 && !preserved.ContainsKey(newOrd))
                        {
                            f.UpdateIndexColumn(columns[newOrd], physical.Columns[newOrd], newOrd);
                            f.InvalidateProperties();
                            preserved[newOrd] = f;
                        }
                        else
                        {
                            f.InvalidateDeleted();
                        }
                    }
                }
                _fields.Rebind(
                    [.. columns.Select(c => c.Name)],
                    (c, i) => new DefinitionFieldObject(c, null, columns[i], physical.Columns[i], i),
                    preservedHeld: preserved,
                    gap: _fields.Gap,
                    countDenied: _fields.CountDenied,
                    itemGap: _fields.ItemGap);
            }
        }
    }

    internal void InvalidateDeleted()
    {
        _deleted = true;
        if (_fields is not null)
        {
            _fields.OwnerInvalidSource = "DAO.Index"; // r-q52-ddl-make-domain/dao-idx-errors-accdb, dao-idx-errors-mdb call 469
        }
    }

    public IndexObject(TableDefObject tableDef, DefinitionCollection owner, TableDefinition table, LogicalIndex logical) : base(Decl, Vtable, owner.Engine, "DAO.Index")
    {
        _tableDef = tableDef;
        _owner = owner;
        _table = table;
        _logical = logical;
        _physical = table.PhysicalOf(logical)!;
        tableDef.AddRef();
        owner.AddRef();
    }

    private IndexDescriptorRules Rules => _owner.Database.Format.IndexDescriptor;

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) => member.Name == "Fields";

    private static CallResult Live(ComObject self, Func<IndexObject, CallResult> op)
    {
        var x = (IndexObject)self;
        return x.Invalid ? x.Fail(3420, DaoErrors.ObjectInvalid) : op(x);
    }

    /// <summary>
    /// Cached distinct key count from the TableDef snapshot captured when the index was first read or last refreshed
    /// (<c>r-q-cursor-dao/index-distinctcount-dml</c> calls #13-#17,
    /// <c>r-def-cat-txn/fmt-index-growth-ladder</c> 67fe73c02a.a1 calls #16/#33/#50/#67/#84:
    /// stays stale across DML and wrapper release/re-fetch until <c>Indexes.Refresh()</c> or <c>TableDefs.Refresh()</c>).
    /// </summary>
    private CallResult DistinctCount()
    {
        if (_owner.Database.TryGetCachedIndexDistinctCount(_tableDef.Entry.Id, _logical.Name) is int cached)
        {
            return Int32(cached);
        }
        // On a cache miss (e.g. after TableDefs.Refresh() reloaded _tableDef.Definition), prefer the
        // live PhysicalIndex from _tableDef.Definition so a held IndexObject never re-caches a stale count.
        PhysicalIndex currentPhysical = _physical;
        if (_tableDef.Definition is { } currentDef
            && currentDef.LogicalIndexes.FirstOrDefault(li => string.Equals(li.Name, _logical.Name, StringComparison.OrdinalIgnoreCase)) is { } currentLogical
            && currentDef.PhysicalOf(currentLogical) is { } livePhysical)
        {
            _table = currentDef;
            _logical = currentLogical;
            _physical = livePhysical;
            currentPhysical = livePhysical;
        }
        int count = (int)currentPhysical.UniqueEntryCount;
        _owner.Database.CacheIndexDistinctCount(_tableDef.Entry.Id, _logical.Name, count);
        return Int32(count);
    }

    private CallResult FieldsCollection()
    {
        if (_fields is { } existing)
        {
            return Object(existing);
        }
        ColumnDescriptor[] columns = [.. _physical.Columns.Select(ic => _table.Columns.First(c => c.PhysicalNumber == ic.PhysicalNumber))];
        var created = new DefinitionCollection(
            DaoTypes.IndexFields,
            "DAO.Fields", // an index field's Item(99) is 3265 from DAO.Fields (r-dao-1b/coll-item-table-family)
            _owner.Database,
            [.. columns.Select(c => c.Name)],
            (c, i) => new DefinitionFieldObject(c, null, columns[i], _physical.Columns[i], i),
            parentOwner: this,
            onParentReleased: ClearFieldsCache)
        {
            Appender = static (c, _) => c.Fail(3219, DaoErrors.InvalidOperation), // r-q52-ddl-make-domain/dao-idx-errors-accdb, dao-idx-errors-mdb call 369
            Deleter = static (c, _) => c.Fail(3219, DaoErrors.InvalidOperation), // r-dao-1b/coll-append-delete-unsupported call 36
            IsOwnerInvalid = () => Invalid,
        };
        _fields = created;
        CallResult result = Object(created);
        created.Release();
        return result;
    }

    private void ClearFieldsCache(DefinitionCollection collection)
    {
        if (ReferenceEquals(_fields, collection))
        {
            _fields = null;
        }
    }

    private CallResult PropertiesCollection()
    {
        if (!_tableDef.IsLinked && _owner.Database.Profile.IsAce && _tableDef.HasBlobFailure)
        {
            return _tableDef.BlobFailure();
        }
        return PropertiesObject.CachedResult(ref _properties, () =>
        {
            bool supportsUserProps = !_tableDef.IsLinked && !_tableDef.IsSystem && _owner.Database.Profile.IsAce;
            PropertyMap? stored = supportsUserProps ? _tableDef.Blob?.Map(PropertySectionKind.IndexValues, _logical.Name) : null;
            PropertyMutationHost? host = !supportsUserProps
                ? null
                : new PropertyMutationHost(
                    Append: prop => _owner.Database.MutateUserProperty(_tableDef.Entry.Root, $"Index '{_tableDef.Name}.{_logical.Name}'", PropertySectionKind.IndexValues, _logical.Name, prop.Name, prop, isAppend: true, tableDef: _tableDef),
                    Update: prop => _owner.Database.MutateUserProperty(_tableDef.Entry.Root, $"Index '{_tableDef.Name}.{_logical.Name}'", PropertySectionKind.IndexValues, _logical.Name, prop.Name, prop, isAppend: false, tableDef: _tableDef),
                    Delete: name => _owner.Database.MutateUserProperty(_tableDef.Entry.Root, $"Index '{_tableDef.Name}.{_logical.Name}'", PropertySectionKind.IndexValues, _logical.Name, name, propertyValue: null, isAppend: false, tableDef: _tableDef),
                    Refresh: () =>
                    {
                        _owner.Database.RefreshIfPageTimeoutExpired();
                        _tableDef.Refresh(preserveProperties: true);
                        return _tableDef.HasBlobFailure
                            ? (null, _tableDef.BlobFailure())
                            : (BuiltInProperties.With(BuiltInProperties.Index, _tableDef.Blob?.Map(PropertySectionKind.IndexValues, _logical.Name)), null);
                    });
            return new PropertiesObject(this, BuiltInProperties.With(BuiltInProperties.Index, stored), host, holdsOwner: true, onOwnerReleased: ClearPropertiesCache);
        });
    }

    private void ClearPropertiesCache(PropertiesObject properties)
    {
        if (ReferenceEquals(_properties, properties))
        {
            _properties = null;
        }
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _fields = null;
        _properties = null;
        _owner.Released(this);
        _owner.Release();
        _tableDef.Release();
    }
}

/// <summary>
/// A Field of a definition (a TableDef's or an Index's Fields; Field3). A TableDef field (r-dao-1b/field-members-typed-
/// each, field-properties-enumerated; r-cat-1b/field-members-builtin) answers Name, Type, Size, OrdinalPosition and
/// CollectionIndex from the column; its stored column properties (CAT-P: DefaultValue, ValidationRule, ValidationText
/// as "" and Required, AllowZeroLength as False when none is stored); SourceTable and SourceField (its own table and
/// name), AppendOnly False, Expression "", Scale 0 outside Decimal, Attributes by <see cref="ColumnFacts.Attributes"/>
/// and CollatingOrder by <see cref="ColumnFacts.CollatingOrder"/>; Value 3219 with an IErrorInfo, ValidateOnSet,
/// ForeignName and ComplexType 3219, FieldSize 3267, OriginalValue and VisibleValue 3251 (members of a recordset field
/// only). An index field (r-dao-1b/indexfield-members-each) answers only Name, Attributes (dbDescending 1 for a
/// descending column, else 0; r-cat-1b/index-members-ddl) and CollectionIndex: every other member is 3219 (Value with
/// an IErrorInfo), FieldSize 3267, OriginalValue and VisibleValue 3251. Not yet: Precision (1033 for Long and Text in
/// field-properties-enumerated, a value no probe has separated from the collating order), DataUpdatable on a writable
/// open (False read-only) and an index field's Properties.
/// </summary>
internal sealed unsafe class DefinitionFieldObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Field3;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, f => Text(f._column.Name)))
        .Put("Name", (self, args) => { nint value = args[^1]; return Live(self, f => f.PutName(value)); })
        .Get("Type", (self, args) => Live(self, f => f.OfColumnOrTable(t => f.ResolveDaoType(t) is int type ? Int16(type) : CallResult.Fail(Failure.NotImplemented($"Field.Type of native type {f._column.TypeCode}")))))
        .Put("Type", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("Size", (self, args) => Live(self, f => f.OfColumnOrTable(_ => ColumnFacts.Size(f._column) is int s ? Int32(s) : CallResult.Fail(Failure.NotImplemented($"Field.Size of native type {f._column.TypeCode}")))))
        // r-q-cursor-dao/draft-setters-after-attach-txn calls 19-23: Field.Size put on an appended TableDef field fails 3219 ("Invalid operation.", DAO.Field).
        .Put("Size", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("OrdinalPosition", (self, args) => Live(self, f => f.OfColumnOrTable(_ => Int16(f._column.ColumnId))))
        .Put("OrdinalPosition", (self, args) => { nint value = args[^1]; return Live(self, f => f.PutOrdinalPosition(value)); })
        // CollectionIndex of a definition field is 0 at every ordinal, unlike a recordset field's (r-dao-1b/field-members-
        // typed-each: 14 TableDef fields; indexfield-members-each: the second field of a two-field index).
        .Get("CollectionIndex", (self, args) => Live(self, f => Int16(0)))
        // A TableDef field is never dbUpdatableField (r-dao-1b/field-members-typed-each, r-cat-1b/field-members-builtin: 17, 2, 1).
        .Get("Attributes", (self, args) => Live(self, f => f._indexColumn is { } ic ? Int32(ic.Ascending ? 0 : 1)
            : ColumnFacts.Attributes(f._column, updatable: false) is int a ? Int32(a) : CallResult.Fail(Failure.NotModelled("NotModelled.FieldAttributes", $"Field.Attributes of the column {f._column.Name} (calculated, auto-GUID or hyperlink: not recorded)"))))
        .Put("Attributes", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("SourceTable", (self, args) => Live(self, f => f.OfTable(t => Text(t.IsLinked && !string.IsNullOrEmpty(t.Entry.ForeignName) ? t.Entry.ForeignName : t.Name))))
        .Get("SourceField", (self, args) => Live(self, f => f.OfTable(t => Text(f._column.Name))))
        .Get("CollatingOrder", (self, args) => Live(self, f => f.OfTable(t => ColumnFacts.TryCollatingOrder(f._column, out int co)
            ? Int32(co)
            : CallResult.Fail(Failure.NotModelled("NotModelled.FieldCollatingOrder", $"Field.CollatingOrder of column '{f._column.Name}' with sort TypeInfo 0x{f._column.TypeInfo:X8} (sort order is not recorded)")))))
        .Get("DefaultValue", (self, args) => Live(self, f => f.Stored("DefaultValue", Text(""))))
        .Put("DefaultValue", (self, args) => { nint value = args[^1]; return Live(self, f => f.PutDefaultValue(value)); })
        .Get("ValidationRule", (self, args) => Live(self, f => f.GetValidationRule()))
        .Put("ValidationRule", (self, args) => { nint value = args[^1]; return Live(self, f => f.PutValidationProperty(FieldValidationProperty.ValidationRule, value)); })
        .Get("ValidationText", (self, args) => Live(self, f => f.Stored("ValidationText", Text(""))))
        .Put("ValidationText", (self, args) => { nint value = args[^1]; return Live(self, f => f.PutValidationProperty(FieldValidationProperty.ValidationText, value)); })
        .Get("Required", (self, args) => Live(self, f => f.Stored("Required", Bool(false))))
        .Put("Required", (self, args) => { nint value = args[^1]; return Live(self, f => f.PutRequired(value)); })
        .Get("AllowZeroLength", (self, args) => Live(self, f => f.Stored("AllowZeroLength", Bool(false))))
        .Put("AllowZeroLength", (self, args) => { nint value = args[^1]; return Live(self, f => f.PutAllowZeroLength(value)); })
        .Get("IsComplex", (self, args) => Live(self, f => f.OfTable(_ => Bool(f._column.TypeCode == NativeTypes.Complex))))
        .Get("AppendOnly", (self, args) => Live(self, f => f.OfTable(t => Bool(f._column.TypeCode == NativeTypes.Memo && ColumnFacts.IsAppendOnly(t.Blob, f._column)))))
        .Put("AppendOnly", (self, args) => { nint value = args[^1]; return Live(self, f => f.PutAppendOnly(value)); })
        .Get("Expression", (self, args) => Live(self, f => f.Stored("Expression", Text(""))))
        .Put("Expression", (self, args) => { nint value = args[^1]; return Live(self, f => f.PutExpression(value)); })
        // Field.Precision (evidence/r-q54-excl-ddl-ix-cmd/field-meta-and-lockwait-accdb, field-meta-and-lockwait-mdb,
        // evidence/r-q53-conv-abspos-subq-loc/dao-draft-decimal-accdb, dao-draft-decimal-mdb,
        // evidence/r-q59-ready-gate/calc-field-expression-accdb call 113[4], r-q-fmt-sort/calc-types-accdb call 727,
        // evidence/r-cplx-rebuild/{read-cx-attach,read-cx-mv-text,read-cx-types} calls 18[*].15[22].2):
        // VT_I2 declared precision on Decimal (e.g. 18 on DECIMAL(18,4), 38 on DAO dbDecimal), VT_I2 0 on calculated Decimal,
        // VT_I2 1033 on other types with General (1033) collating order, VT_I2 0 on Neutral (1024) collating order,
        // VT_I2 1 on complex columns with CollatingOrder 1.
        .Get("Precision", (self, args) => Live(self, f => f.OfTable(t => f._column.CalculatedResultType == NativeTypes.Numeric
            ? Int16(0)
            : f._column.TypeCode == NativeTypes.Numeric
                ? Int16(f._column.NumericPrecision)
                : ColumnFacts.TryCollatingOrder(f._column, out int precisionCo)
                    ? precisionCo switch
                    {
                        1033 => Int16(1033),
                        1024 => Int16(0),
                        1 => Int16(1),
                        var co => CallResult.Fail(Failure.NotModelled("NotModelled.FieldPrecisionCollatingOrder", $"Field.Precision with CollatingOrder {co} (only 1, 1024 and 1033 are recorded)")),
                    }
                    : CallResult.Fail(Failure.NotModelled("NotModelled.FieldPrecisionCollatingOrder", $"Field.Precision with sort TypeInfo 0x{f._column.TypeInfo:X8} (sort order is not recorded)")))))
        .Get("Scale", (self, args) => Live(self, f => f.OfTable(t => f._column.CalculatedResultType == NativeTypes.Numeric ? Int16(0) : f._column.TypeCode == NativeTypes.Numeric ? Int16(f._column.NumericScale) : Int16(0))))
        // r-fix-cursor-dao/updatable-members-rw call 69[0..13].1: TableDef Field.DataUpdatable is False on writable open too.
        .Get("DataUpdatable", (self, args) => Live(self, f => f.OfTable(_ => Bool(false))))
        .Get("Value", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation, publishesErrorInfo: true)))
        .Get("ValidateOnSet", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("ForeignName", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("ComplexType", (self, args) => Live(self, f => f.OfTable(t => f._column.TypeCode == NativeTypes.Complex ? f.CreateComplexTypeObject(t) : f.Fail(3219, DaoErrors.InvalidOperation))))
        .Get("FieldSize", (self, args) => Live(self, f => f.Fail(3267, DaoErrors.RecordsetFieldOnly)))
        .Get("OriginalValue", (self, args) => Live(self, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("VisibleValue", (self, args) => Live(self, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("Properties", (self, args) => Live(self, f => f.PropertiesCollection(f._table)))
        .Method("CreateProperty", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint type = args.Length > 1 ? args[1] : 0;
            nint value = args.Length > 2 ? args[2] : 0;
            nint ddl = args.Length > 3 ? args[3] : 0;
            return Live(self, f => PropertyObject.CreateDraft(f.Engine, f.Source, name, type, value, ddl));
        });

    private readonly DefinitionCollection _owner;
    private readonly TableDefObject? _table;
    private readonly bool _isComplexSubField;
    private ColumnDescriptor _column;
    private IndexColumn? _indexColumn;
    private int _ordinal;
    private readonly PropertyBlob? _cachedBlob;
    private int? _cachedComplexDaoType;
    private PropertiesObject? _properties;
    private bool _validationRuleRead;
    private string? _validationRuleOverride;
    private bool _deleted;

    internal int Ordinal => _ordinal;

    internal ColumnDescriptor Column => _column;

    internal string Name => _column.Name;

    internal void UpdateColumn(ColumnDescriptor column)
    {
        _column = column;
        if (_table is { } t && column.TypeCode == NativeTypes.Complex)
        {
            int tableId = t.Definition is { } d ? (int)d.FirstPage : t.Entry.Id;
            _cachedComplexDaoType = _owner.Database.ResolveTableComplexColumnDaoType(t, tableId, column.Name) ?? _cachedComplexDaoType;
        }
        else if (column.TypeCode != NativeTypes.Complex)
        {
            _cachedComplexDaoType = null;
        }
    }

    private int? ResolveDaoType(TableDefObject? t)
    {
        int tableId = t?.Definition is { } d ? (int)d.FirstPage : t?.Entry.Id ?? 0;
        if ((_column.CalculatedResultType ?? _column.TypeCode) == NativeTypes.Complex)
        {
            if (t is not null && _owner.Database.IsUnrefreshedAppendedComplexField(t.Entry.Id, _column.Name))
            {
                // evidence/r-def-cat-txn/cx-drop-complex-column-then-compact (4becf71f99.a1 calls 69[2].1, 89[2].1)
                // and evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb (calls 53[2..3].1):
                // until TableDef.Fields.Refresh(), TableDefs.Refresh(), or reopen, an appended complex field reports 18.
                return NativeTypes.Complex;
            }
            int? live = t is not null
                ? _owner.Database.ResolveTableComplexColumnDaoType(t, tableId, _column.Name)
                : _owner.Database.ResolveComplexColumnDaoType(tableId, _column.Name);
            if (live is int resolved)
            {
                return resolved;
            }
            if (_cachedComplexDaoType is int cached)
            {
                return cached;
            }
        }
        return ColumnFacts.DaoType(_column, _owner.Database, tableId, t);
    }

    internal void UpdateIndexColumn(ColumnDescriptor column, IndexColumn indexColumn, int ordinal)
    {
        _column = column;
        _indexColumn = indexColumn;
        _ordinal = ordinal;
    }

    internal void InvalidateDeleted()
    {
        _deleted = true;
        InvalidateProperties();
    }

    /// <summary>
    /// Held <c>Field3</c> reads <c>ValidationRule</c> as empty after <c>Field.Name</c> put until reopen
    /// (<c>r-cat-1b/rename-field-in-validation-expr</c> #17, <c>r-q55-cat-pct/rename-col-val-bytes</c> #14 vs #45).
    /// </summary>
    internal void ClearRenamedValidationRule() => _validationRuleOverride = "";

    internal void ResetValidationRuleOverride() => _validationRuleOverride = null;

    /// <param name="table">The TableDef of a TableDef field; null for an index field or a ComplexType sub-field, whose further members are not yet built.</param>
    public DefinitionFieldObject(DefinitionCollection owner, TableDefObject? table, ColumnDescriptor column, IndexColumn? indexColumn, int ordinal, bool isComplexSubField = false, PropertyBlob? cachedBlob = null, int? cachedComplexDaoType = null) : base(Decl, Vtable, owner.Engine, "DAO.Field")
    {
        _owner = owner;
        _table = table;
        _isComplexSubField = isComplexSubField;
        _column = column;
        _indexColumn = indexColumn;
        _ordinal = ordinal;
        _cachedBlob = cachedBlob;
        _cachedComplexDaoType = cachedComplexDaoType;
        owner.AddRef();
        table?.AddRef();
    }

    /// <summary>Invalid once its Database closed, its field was deleted, or its TableDef was invalidated.</summary>
    public override bool Invalid => _deleted || _owner.Invalid;

    protected override OperationTable Table => Operations;

    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, Foundation.VarType sourceType)
    {
        if (member.Kind != InvokeKind.PropertyPut)
        {
            return null;
        }
        if (member.Name == "AllowZeroLength")
        {
            return sourceType != Foundation.VarType.Bool
                ? Failure.NotImplemented($"Field.AllowZeroLength put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "Required")
        {
            return sourceType != Foundation.VarType.Bool
                ? Failure.NotImplemented($"Field.Required put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "AppendOnly")
        {
            return sourceType != Foundation.VarType.Bool
                ? Failure.NotImplemented($"Field.AppendOnly put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "DefaultValue")
        {
            return sourceType != Foundation.VarType.Bstr
                ? Failure.NotImplemented($"Field.DefaultValue put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "Expression")
        {
            return sourceType != Foundation.VarType.Bstr
                ? Failure.NotImplemented($"Field.Expression put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "Name")
        {
            return sourceType != Foundation.VarType.Bstr
                ? Failure.NotImplemented($"Field.Name put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "OrdinalPosition")
        {
            return sourceType is not (Foundation.VarType.I2 or Foundation.VarType.I4)
                ? Failure.NotImplemented($"Field.OrdinalPosition put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name is not ("ValidationRule" or "ValidationText"))
        {
            return null;
        }
        if (sourceType != Foundation.VarType.Bstr && (Invalid || _table is null))
        {
            return Failure.NotImplemented($"Field.{member.Name} put of variant type {sourceType} on a closed or index Field (qualified.md r-q37 Open)");
        }
        return sourceType is not (Foundation.VarType.Bstr or Foundation.VarType.Null)
            ? Failure.NotImplemented($"Field.{member.Name} put of variant type {sourceType} (qualified.md r-q37 Open)")
            : null;
    }

    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion) =>
        member.Kind == InvokeKind.PropertyPut && member.Name is "ValidationRule" or "ValidationText"
            && !Invalid && _table is not null
            && conversion.Reason == ArgumentConversionReason.TypeMismatch
            && conversion.SourceType == Foundation.VarType.Null
            ? Failure.Dao(3421, Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true }
            : null;

    private static CallResult Live(ComObject self, Func<DefinitionFieldObject, CallResult> op)
    {
        var f = (DefinitionFieldObject)self;
        return f.Invalid ? f.Fail(3420, DaoErrors.ObjectInvalid) : op(f);
    }

    /// <summary>A member of a TableDef field; an index field or read-only ComplexType sub-field answers 3219 without an IErrorInfo (r-dao-1b/indexfield-members-each).</summary>
    private CallResult OfTable(Func<TableDefObject, CallResult> op) =>
        _table is { } t ? op(t) : Fail(3219, DaoErrors.InvalidOperation);

    private CallResult OfColumnOrTable(Func<TableDefObject?, CallResult> op) =>
        _table is { } t ? op(t) : _isComplexSubField ? op(null) : Fail(3219, DaoErrors.InvalidOperation);

    private PropertyBlob? EffectiveBlob(TableDefObject t) =>
        t.Definition?.Columns.Any(c => string.Equals(c.Name, _column.Name, StringComparison.OrdinalIgnoreCase)) == true
            ? t.Blob
            : (_cachedBlob ?? t.Blob);

    /// <summary>The column's stored map in the table's blob (CAT-P), by the column's exact name.</summary>
    private PropertyMap? ColumnMap(TableDefObject t) => EffectiveBlob(t)?.Map(PropertySectionKind.ColumnValues, _column.Name);

    private CallResult Stored(string name, CallResult unset) => OfTable(t => ColumnFacts.Stored(EffectiveBlob(t), _column, name, unset));

    /// <summary>
    /// <c>Field.ValidationRule</c> get: a read on a <see cref="DefinitionFieldObject"/> that has not yet been read returns
    /// the stored NUL-terminated Memo bytes (<c>evidence/r-q37-valrule-put/rule-alone-accdb</c>,
    /// <c>evidence/r-q37-valrule-put/rule-alone-mdb</c>, <c>evidence/r-q37-valrule-put/replace-rule-same-session-accdb</c>,
    /// <c>evidence/r-q42-field-rule-and/put-forms-accdb</c> and <c>put-forms-mdb</c> rows 16-17, 68-69,
    /// <c>evidence/r-q42-field-rule-and/edge-forms-accdb</c> and <c>edge-forms-mdb</c> rows 62-63, 70-71);
    /// once <c>ValidationRule</c> has been read on this COM object, a subsequent non-empty put returns the written text
    /// without a trailing NUL (<c>evidence/r-cat-1/field-rules</c> rows 16, 25-26, 106;
    /// <c>evidence/r-expr-1/mut-validation-rules</c> rows 16, 18, 36, 38;
    /// <c>evidence/r-q42-field-rule-and/put-forms-accdb</c> and <c>put-forms-mdb</c> rows 18-19..88-89), while disk bytes keep the NUL.
    /// </summary>
    private CallResult GetValidationRule() => OfTable(t =>
    {
        _validationRuleRead = true;
        return _validationRuleOverride is not null ? Text(_validationRuleOverride) : ColumnFacts.Stored(EffectiveBlob(t), _column, "ValidationRule", Text(""));
    });

    private CallResult PutExpression(nint valueArg) => OfTable(_ =>
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.Expression put of variant type {vt} (not recorded)"));
        }
        return Fail(3191, DaoErrors.CannotDefineFieldMoreThanOnce);
    });

    /// <summary>
    /// Write <c>Field.ValidationRule</c> or <c>Field.ValidationText</c> on a stored table's field (W-08, tasks 9dvt and
    /// nk97; qualified.md <c>r-q37</c>, <c>evidence/r-q42-field-rule-and/</c>): <c>VT_NULL</c> raises DAO 3421 with
    /// <c>IErrorInfo</c> before touching the database; other non-BSTR variants refuse by name.
    /// </summary>
    private CallResult PutValidationProperty(FieldValidationProperty property, nint valueArg) => OfTable(t =>
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt == Foundation.VarType.Null)
        {
            return Fail(3421, DaoErrors.ConversionError, publishesErrorInfo: true);
        }
        if (vt != Foundation.VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.{property} put of variant type {vt} (qualified.md r-q37 Open)"));
        }
        string text = Args.Text(valueArg) ?? "";
        CallResult result = _owner.Database.SetFieldValidationProperty(t, this, _column, property, text);
        if (result.Failure is null && property == FieldValidationProperty.ValidationRule)
        {
            _validationRuleOverride = text.Length == 0 || !_validationRuleRead ? null : text;
        }
        return result;
    });

    /// <summary>
    /// Write <c>Field.AllowZeroLength</c> on a stored empty table's Text field (W-08, task nk97;
    /// <c>evidence/r-q42-field-rule-and/</c>): only <c>VT_BOOL</c> is recorded; other variants refuse by name.
    /// </summary>
    private CallResult PutAllowZeroLength(nint valueArg) => OfTable(t =>
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bool)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.AllowZeroLength put of variant type {vt} (not recorded)"));
        }
        bool allow = Args.Bool(valueArg, omitted: false)!.Value;
        return _owner.Database.SetFieldAllowZeroLength(t, this, _column, allow);
    });

    private CallResult PutRequired(nint valueArg) => OfTable(t =>
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bool)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.Required put of variant type {vt} (not recorded)"));
        }
        bool required = Args.Bool(valueArg, omitted: false)!.Value;
        return _owner.Database.SetFieldMetadata(t, this, _column, FieldMetadataProperty.Required, required: required, defaultValue: null);
    });

    internal CallResult PutAppendOnly(nint valueArg) => OfTable(t =>
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bool)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.AppendOnly put of variant type {vt} (not recorded)"));
        }
        bool appendOnly = Args.Bool(valueArg, omitted: false)!.Value;
        return _owner.Database.SetFieldMetadata(t, this, _column, FieldMetadataProperty.AppendOnly, required: appendOnly, defaultValue: null);
    });

    internal CallResult PutAppendOnlyViaProperty(nint valueArg, bool propertyValueRead) => OfTable(t =>
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bool)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.AppendOnly put of variant type {vt} (not recorded)"));
        }
        bool appendOnly = Args.Bool(valueArg, omitted: false)!.Value;
        return _owner.Database.SetFieldAppendOnlyViaProperty(t, this, _column, appendOnly, propertyValueRead);
    });

    private CallResult CreateComplexTypeObject(TableDefObject t)
    {
        var ct = new ComplexTypeObject(Engine, _owner.Database, t, _column, () => _deleted);
        CallResult res = Object(ct);
        ct.Release();
        return res;
    }

    private CallResult PutDefaultValue(nint valueArg) => OfTable(t =>
    {
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.DefaultValue put of variant type {vt} (not recorded)"));
        }
        string text = Args.Text(valueArg) ?? "";
        return _owner.Database.SetFieldMetadata(t, this, _column, FieldMetadataProperty.DefaultValue, required: null, defaultValue: text);
    });

    internal void InvalidateProperties()
    {
        _properties = null; // non-owning cache; any held PropertiesObject keeps this Field alive until its OnFinalRelease
    }

    private CallResult PutName(nint valueArg)
    {
        if (_table is not { } t)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.Name put on an Index Field (not recorded)"));
        }
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt != Foundation.VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.Name put of variant type {vt} (not recorded)"));
        }
        string newName = Args.Text(valueArg) ?? "";
        return _owner.Database.RenameField(t, _owner, this, _column, newName);
    }

    private CallResult PutOrdinalPosition(nint valueArg)
    {
        if (_table is not { } t)
        {
            return CallResult.Fail(Failure.NotImplemented("Field.OrdinalPosition put on an Index Field (not recorded)"));
        }
        Foundation.VarType vt = Args.TypeOf(valueArg);
        if (vt is not (Foundation.VarType.I2 or Foundation.VarType.I4) || Args.Int32(valueArg, omitted: null) is not int ordinalPosition)
        {
            return CallResult.Fail(Failure.NotImplemented($"Field.OrdinalPosition put of variant type {vt} (not recorded)"));
        }
        return _owner.Database.SetFieldOrdinalPosition(t, this, _column, ordinalPosition);
    }

    /// <summary>
    /// A table field's Properties are the 24 built-ins for its DAO type plus any stored column properties (field-properties-enum
    /// lists Description, 25). An index field's collection has Count 24, its entries named (r-dao-1b/indexfield-members-each
    /// records only the Count).
    /// </summary>
    private CallResult PropertiesCollection(TableDefObject? t)
    {
        if (AcquirePropertiesCollection(out CallResult? error) is not { } props)
        {
            return error!.Value;
        }
        CallResult result = Object(props);
        props.Release();
        return result;
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _properties = null;
        _table?.Release();
        _owner.Released(this);
        _owner.Release();
    }

    internal PropertiesObject? AcquirePropertiesCollection(out CallResult? error)
    {
        error = null;
        if (_table is not { } t)
        {
            if (_properties is { } existingIndexProps)
            {
                existingIndexProps.AddRef();
                return existingIndexProps;
            }
            var createdIndexProps = new PropertiesObject(
                this,
                24,
                "the Properties entries of an index field (indexfield-members-each records only Count 24)",
                holdsOwner: true,
                onOwnerReleased: ClearPropertiesCache);
            _properties = createdIndexProps;
            return createdIndexProps;
        }
        if (ResolveDaoType(t) is not int type)
        {
            error = CallResult.Fail(Failure.NotImplemented($"Field.Properties of native type {_column.TypeCode}"));
            return null;
        }
        if (_properties is { } existing)
        {
            existing.AddRef();
            return existing;
        }
        PropertyMutationHost? host = t.IsSystem
            ? null
            : new PropertyMutationHost(
                Append: prop => _owner.Database.MutateUserProperty(t.Entry.Root, $"Field '{t.Name}.{_column.Name}'", PropertySectionKind.ColumnValues, _column.Name, prop.Name, prop, isAppend: true, tableDef: t),
                Update: prop => _owner.Database.MutateUserProperty(t.Entry.Root, $"Field '{t.Name}.{_column.Name}'", PropertySectionKind.ColumnValues, _column.Name, prop.Name, prop, isAppend: false, tableDef: t),
                Delete: name => _owner.Database.MutateUserProperty(t.Entry.Root, $"Field '{t.Name}.{_column.Name}'", PropertySectionKind.ColumnValues, _column.Name, name, propertyValue: null, isAppend: false, tableDef: t),
                Refresh: () =>
                {
                    _owner.Database.RefreshIfPageTimeoutExpired();
                    t.Refresh(preserveProperties: true);
                    return t.HasBlobFailure
                        ? (null, t.BlobFailure())
                        : (BuiltInProperties.With(BuiltInProperties.TableDefField((short)type), ColumnMap(t)), null);
                });
        var created = new PropertiesObject(
            this,
            BuiltInProperties.With(BuiltInProperties.TableDefField((short)type), ColumnMap(t)),
            host,
            holdsOwner: true,
            onOwnerReleased: ClearPropertiesCache);
        _properties = created;
        return created;
    }

    private void ClearPropertiesCache(PropertiesObject properties)
    {
        if (ReferenceEquals(_properties, properties))
        {
            _properties = null;
        }
    }
}

/// <summary>The DAO Type and Size of a column, shared by recordset and definition fields (R-FMT-1 FMT1-FAMILIES).</summary>
internal static class ColumnFacts
{
    /// <summary>
    /// DataTypeEnum: native 1-12 and 15 are DAO's own numbers, NUMERIC is dbDecimal 20 (FMT1-DECIMAL); a calculated
    /// column reports its result type, not its stored code (r-cplx-rebuild/calc-schema-change: C_bool 1, C_dec 20).
    /// </summary>
    public static int? DaoType(ColumnDescriptor column, DatabaseObject? database, int tableId, TableDefObject? table = null)
    {
        if ((column.CalculatedResultType ?? column.TypeCode) == NativeTypes.Complex && database is not null)
        {
            int? resolved = table is not null
                ? database.ResolveTableComplexColumnDaoType(table, tableId, column.Name)
                : database.ResolveComplexColumnDaoType(tableId, column.Name);
            if (resolved is int type)
            {
                return type;
            }
        }
        return DaoType(column);
    }

    public static int? DaoType(ColumnDescriptor column) => (column.CalculatedResultType ?? column.TypeCode) switch
    {
        NativeTypes.Numeric => 20,
        NativeTypes.BigInt => 16,
        NativeTypes.ExtendedDateTime => 26,
        NativeTypes.Complex => 18,
        var t and (>= 1 and <= 12 or 15) => t,
        _ => null,
    };

    public static bool IsAppendOnly(PropertyBlob? blob, ColumnDescriptor column)
    {
        StoredProperty? prop = blob?.Map(PropertySectionKind.ColumnValues, column.Name)?.Properties
            .FirstOrDefault(p => string.Equals(p.Name, "AppendOnly", StringComparison.OrdinalIgnoreCase));
        return prop is not null && prop.Payload.Length > 0 && prop.Payload[0] != 0;
    }

    /// <summary>
    /// FieldAttributeEnum of a stored column (R-FMT-1 FMT1-FAMILIES: one value per family in ACCDB and MDB): dbFixedField 1
    /// for a fixed-length column, dbVariableField 2 otherwise, plus dbAutoIncrField 16 for AutoNumber (r-dao-1b/field-members-
    /// typed-each: AutoNumber 17, Text and Memo 2, the numeric, Date, Yes/No and Decimal families 1, OLE and GUID 2;
    /// r-cat-1b/field-members-builtin). A recordset field adds dbUpdatableField 32 when its data is updatable
    /// (r-cursor-1b/option-readonly-write: 33 on a writable dynaset, 1 with dbReadOnly). A calculated column and the
    /// replication and auto-GUID (on updatable/non-GUID) flags are not recorded: null. Hyperlink Memo (<see cref="HyperlinkFlag"/>)
    /// returns <c>dbHyperlinkField | dbVariableField</c> (<c>32770</c>) on non-updatable <c>TableDef</c> fields and null on updatable recordset fields.
    /// </summary>
    public static int? Attributes(ColumnDescriptor column, bool updatable)
    {
        if (column.CalculatedResultType is not null)
        {
            // r-q59-ready-gate/calc-field-expression-accdb call 113, r-q-fmt-sort/calc-types-accdb:
            // TableDef calculated columns report dbVariableField (2); recordset DataUpdatable/Attributes stay refused.
            return updatable ? null : 2;
        }
        if ((column.Flags & HyperlinkFlag) != 0)
        {
            // BUG-HRV-007 (lab-hrv-b1 Northwind.accdb): TableDef Hyperlink Memo reports dbHyperlinkField | dbVariableField (32770 = 0x8002);
            // updatable Recordset Hyperlink attributes remain unrecorded/refused.
            return updatable ? null : (HyperlinkFieldAttribute | (column.IsFixed ? 1 : 2));
        }
        // evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb (4081d67d77.a1 call 86[1].2):
        // TableDef AutoGenerate GUID column (Flags=0x43) reports dbFixedField (1).
        if ((column.Flags & AutoGuidFlag) != 0 && (updatable || column.TypeCode != NativeTypes.Guid))
        {
            return null;
        }
        // Fixed vs variable follows the stored TableDef column flag directly: SQL-created GUID has Flags=0x02
        // (IsFixed=false -> dbVariableField 2 in r-dao-1b/field-members-typed-each), while DAO-created GUID has
        // Flags=0x03 (IsFixed=true -> dbFixedField 1 in r-q46-dao-ddl-multi/cf-guid-accdb, cf-guid-mdb, cf-multi-mixed-*).
        int attributes = column.IsFixed ? 1 : 2;
        return attributes | (column.IsAutoNumber ? 16 : 0) | (updatable ? 32 : 0);
    }

    /// <summary>
    /// A field's CollatingOrder is its column's, not the database's: a Decimal's declared precision (r-dao-1b/field-
    /// members-typed-each 38 for a CreateField(name, 20) column, r-fix-fmt-sort/fmt2-scalar-admission-decimal 18); any
    /// other column's sort word (column block bytes 11-12, <see cref="ColumnDescriptor.TypeInfo"/>), 0 reading as
    /// dbSortNeutral 1024 (r-cat-1b/field-members-builtin: 1033 for its Text fields, 1024 for Long, Memo, Date and Yes/No;
    /// field-members-typed-each: 1033 for every family of that file).
    /// </summary>
    public static bool TryCollatingOrder(ColumnDescriptor column, out int collatingOrder)
    {
        if (column.TypeCode == NativeTypes.Numeric && column.CalculatedResultType is null)
        {
            collatingOrder = column.NumericPrecision;
            return true;
        }
        // Byte +2 of column.TypeInfo is the sort descriptor Reserved byte (e.g. 1 for German Phonebook 0x00010407);
        // byte +3 is Version (1 for ACE 2010 General). Field.CollatingOrder for non-zero Reserved and for the
        // unsupported-OS 0x9999 sentinel (evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb
        // 88d96758fb.a1 records only Database.CollatingOrder = 39065, not Field.CollatingOrder) is unrecorded.
        if (column.TypeCode is NativeTypes.Text or NativeTypes.Memo
            && (((column.TypeInfo >> 16) & 0xFF) != 0
                || (ushort)column.TypeInfo == LocaleTextKeys.UnsupportedLang9999Id))
        {
            collatingOrder = 0;
            return false;
        }
        collatingOrder = (ushort)column.TypeInfo is 0 ? 1024 : (ushort)column.TypeInfo;
        return true;
    }

    public static int CollatingOrder(ColumnDescriptor column) => column.TypeCode == NativeTypes.Numeric && column.CalculatedResultType is null
        ? column.NumericPrecision
        : (ushort)column.TypeInfo is 0 ? 1024 : (ushort)column.TypeInfo;

    /// <summary>Auto-GUID flag 0x40 (recorded on TableDef GUID columns) and hyperlink flag 0x80 (32770 on non-updatable TableDef fields).</summary>
    private const byte AutoGuidFlag = 0x40;
    private const byte HyperlinkFlag = 0x80;
    private const int HyperlinkFieldAttribute = 0x8000;

    /// <summary>A stored column property of <paramref name="name"/> in the table's blob (CAT-P), or <paramref name="unset"/> when none is stored.</summary>
    public static CallResult Stored(PropertyBlob? blob, ColumnDescriptor column, string name, CallResult unset)
    {
        StoredProperty? stored = blob?.Map(PropertySectionKind.ColumnValues, column.Name)?.Properties.FirstOrDefault(p => p.Name == name);
        return stored is null ? unset : PropertyObject.StoredValue(stored);
    }

    /// <summary>Size: calculated columns report their result type size (Text 243, Decimal 16, Memo 0, fixed sizes); stored columns read Text halved, Memo/OLE 0, fixed length.</summary>
    public static int? Size(ColumnDescriptor column)
    {
        if (column.CalculatedResultType is byte resultType)
        {
            // r-q59-ready-gate/calc-field-expression-accdb call 113, r-q-fmt-sort/calc-types-accdb:
            return resultType switch
            {
                NativeTypes.Boolean or NativeTypes.Byte => 1,
                NativeTypes.Integer => 2,
                NativeTypes.Long or NativeTypes.Single => 4,
                NativeTypes.Currency or NativeTypes.Double or NativeTypes.DateTime => 8,
                NativeTypes.Text => 243,
                NativeTypes.Memo => 0,
                NativeTypes.Numeric => 16,
                _ => null,
            };
        }
        return column.TypeCode switch
        {
            NativeTypes.Text => column.Length / 2,
            NativeTypes.Ole or NativeTypes.Memo => 0,
            // Decimal: 16 for the ADO DDL columns (FMT1-DECIMAL, precision 1 to 28), 20 for DAO CreateField's precision 38
            // (r-dec-read/*-daofield-*); other precisions are not observed.
            NativeTypes.Numeric => column.NumericPrecision is >= 1 and <= 28 ? 16 : column.NumericPrecision == 38 ? 20 : null,
            NativeTypes.BigInt => 8,
            NativeTypes.ExtendedDateTime => 42,
            NativeTypes.Complex => 4,
            >= 1 and <= 9 or 15 => column.Length,
            _ => null,
        };
    }
}

/// <summary>
/// <c>DAO.ComplexType</c> (<c>{0000009D-0000-0010-8000-00AA006D2EA4}</c>) returned by <c>Field3.ComplexType</c>
/// on complex TableDef columns (evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb call 53).
/// </summary>
internal sealed unsafe class ComplexTypeObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.ComplexType;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Fields", (self, _) =>
        {
            var ct = (ComplexTypeObject)self;
            if (ct.Invalid)
            {
                return ct.Fail(3420, DaoErrors.ObjectInvalid);
            }
            return ct.FieldsCollection();
        });

    private readonly DatabaseObject _database;
    private readonly TableDefObject _table;
    private readonly ColumnDescriptor _column;
    private readonly Func<bool>? _isHostFieldDeleted;
    private DefinitionCollection? _fields;

    public ComplexTypeObject(EngineState engine, DatabaseObject database, TableDefObject table, ColumnDescriptor column, Func<bool>? isHostFieldDeleted = null)
        : base(Decl, Vtable, engine, "DAO.ComplexType")
    {
        _database = database;
        _table = table;
        _column = column;
        _isHostFieldDeleted = isHostFieldDeleted;
        database.AddRef();
        table.AddRef();
    }

    public override bool Invalid => _database.Closed || _table.Invalid || (_isHostFieldDeleted?.Invoke() ?? false);

    protected override OperationTable Table => Operations;

    private CallResult FieldsCollection()
    {
        if (_fields is { } existing)
        {
            return Object(existing);
        }
        (IReadOnlyList<string> names, Func<DefinitionCollection, int, DaoObject> make, string? fail) = ResolveFields();
        if (fail is not null)
        {
            return CallResult.Fail(Failure.NotImplemented(fail));
        }
        var created = new DefinitionCollection(
            DaoTypes.Fields,
            "DAO.Fields",
            _database,
            names,
            make,
            parentOwner: this,
            onParentReleased: ClearFieldsCache)
        {
            IsOwnerInvalid = () => _table.Invalid || (_isHostFieldDeleted?.Invoke() ?? false),
            OwnerInvalidSource = "DAO.TableDef",
        };
        _fields = created;
        CallResult result = Object(created);
        created.Release();
        return result;
    }

    private void ClearFieldsCache(DefinitionCollection collection)
    {
        if (ReferenceEquals(_fields, collection))
        {
            _fields = null;
        }
    }

    private (IReadOnlyList<string> Names, Func<DefinitionCollection, int, DaoObject> Make, string? Failure) ResolveFields()
    {
        int tableId = _table.Definition is { } def ? (int)def.FirstPage : _table.Entry.Id;
        ColumnDescriptor[]? cols = _database.ResolveComplexValueColumns(_table, tableId, _column.Name, out string? fail);
        if (cols is null)
        {
            return ([], static (_, _) => throw new InvalidOperationException(), fail);
        }
        return ([.. cols.Select(c => c.Name)], (c, i) => new DefinitionFieldObject(c, null, cols[i], null, i, isComplexSubField: true), null);
    }

    protected override void OnFinalRelease()
    {
        _fields = null;
        _table.Release();
        _database.Release();
    }
}