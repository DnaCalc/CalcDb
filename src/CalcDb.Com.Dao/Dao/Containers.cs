using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Format;

namespace CalcDb.Com.Dao;

/// <summary>
/// A Container (R-DAO-1 DAO-META, qualified): one of the catalog's container rows under the top-level parent
/// (Databases, Relationships, Tables). Owner "", UserName the session's, Inherit True; without a workgroup file,
/// Permissions and AllPermissions give 3358 before a Permissions put is attempted, a Permissions put fails 3358, and
/// subsequent Permissions and AllPermissions reads return 0 (<c>r-q2-cursor-dao/meta-permissions-put-then-read</c>).
/// Documents are its child rows in name order, without the rows TableDefs hides.
/// </summary>
internal sealed unsafe class ContainerObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Container;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, c => Text(c._entry.Name)))
        .Get("Owner", (self, args) => Live(self, c => Text("")))
        .Get("UserName", (self, args) => Live(self, c => Text(c.Database.Workspace.UserName)))
        .Get("Inherit", (self, args) => Live(self, c => Bool(true)))
        .Get("Permissions", (self, args) => Live(self, c => c._permissionsPutAttempted ? Int32(0) : c.Fail(3358, DaoErrors.NoWorkgroupFile)))
        .Get("AllPermissions", (self, args) => Live(self, c => c._permissionsPutAttempted ? Int32(0) : c.Fail(3358, DaoErrors.NoWorkgroupFile)))
        .Put("Permissions", (self, args) => Live(self, c => c.PutPermissions()))
        .Get("Documents", (self, args) => Live(self, c => c.DocumentsCollectionResult()))
        .Get("Properties", (self, args) => Live(self, c => c.PropertiesCollection()));

    private readonly DefinitionCollection _owner;
    private readonly CatalogEntry _entry;
    private DefinitionCollection? _documents;
    private PropertiesObject? _properties;
    private bool _permissionsPutAttempted;

    public ContainerObject(DefinitionCollection owner, CatalogEntry entry) : base(Decl, Vtable, owner.Engine, "DAO.Container")
    {
        _owner = owner;
        _entry = entry;
        owner.AddRef();
    }

    private DatabaseObject Database => _owner.Database;

    public override bool Invalid => Database.Closed;

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) => member.Name == "Documents";

    private static CallResult Live(ComObject self, Func<ContainerObject, CallResult> op)
    {
        var c = (ContainerObject)self;
        return c.Invalid ? c.Fail(3420, DaoErrors.ObjectInvalid) : op(c);
    }

    /// <summary>
    /// Without a workgroup file, <c>Container.Permissions = value</c> fails 3358 from <c>DAO.Container</c> and leaves
    /// subsequent <c>Permissions</c> and <c>AllPermissions</c> gets returning 0 (<c>r-q2-cursor-dao/meta-permissions-put-then-read</c>
    /// calls 44–64).
    /// </summary>
    private CallResult PutPermissions()
    {
        _permissionsPutAttempted = true;
        return Fail(3358, DaoErrors.NoWorkgroupFile);
    }

    private CallResult DocumentsCollectionResult()
    {
        if (_documents is { } existing)
        {
            return Object(existing);
        }
        (IReadOnlyList<string> names, Func<DefinitionCollection, int, DaoObject> make, _) = DocumentsMembership();
        var created = new DefinitionCollection(
            DaoTypes.Documents,
            "DAO.Documents",
            Database,
            names,
            make,
            parentOwner: this,
            onParentReleased: ClearDocumentsCache)
        {
            Membership = DocumentsMembership,
            Refreshed = (_, held) => DocumentsRefreshed(held),
        };
        _documents = created;
        CallResult result = Object(created);
        created.Release();
        return result;
    }

    private void ClearDocumentsCache(DefinitionCollection collection)
    {
        if (ReferenceEquals(_documents, collection))
        {
            _documents = null;
        }
    }

    private CallResult PropertiesCollection() =>
        PropertiesObject.CachedResult(ref _properties, () => new PropertiesObject(this, BuiltInProperties.Container, holdsOwner: true, onOwnerReleased: ClearPropertiesCache));

    private void ClearPropertiesCache(PropertiesObject properties)
    {
        if (ReferenceEquals(_properties, properties))
        {
            _properties = null;
        }
    }

    private (IReadOnlyList<string> Names, Func<DefinitionCollection, int, DaoObject> Make, string? Failure) DocumentsMembership()
    {
        CatalogEntry[] documents = [.. Database.Catalog.Entries.Where(e => e.ParentId == _entry.Id && (e.Flags & DatabaseObject.HiddenFromTableDefs) == 0)
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
        return ([.. documents.Select(e => e.Name)], (c, i) => new DocumentObject(c, this, documents[i]), null);
    }

    private void DocumentsRefreshed(IReadOnlyList<(string Name, DaoObject Wrapper)> held)
    {
        // evidence/r-q68-ready-gate/mdb-pos-create-pages-and-date-append-accdb (27023f7cfd.a1 calls 82-92):
        // Held Document survives DROP TABLE until Documents.Refresh(), then stays 3420 permanently even after CREATE TABLE.
        // BUG-CRB-059 (II-12 §§16, 20; R-DAO-1 DAO-META): match live documents by Entry.Id so in-place table/query
        // renames rebind Document._entry (updating Name, LastUpdated, Properties) instead of falsely becoming 3420.
        CatalogSnapshot catalog = Database.Catalog;
        foreach ((_, DaoObject wrapper) in held)
        {
            if (wrapper is DocumentObject doc && !doc.Invalid)
            {
                CatalogEntry? live = catalog.Entries.FirstOrDefault(e =>
                    e.Id == doc.Entry.Id
                    && e.ParentId == _entry.Id
                    && (e.Flags & DatabaseObject.HiddenFromTableDefs) == 0);
                if (live is null)
                {
                    doc.InvalidateDropped();
                }
                else
                {
                    doc.Rebind(live);
                    _documents?.RegisterHeld(live.Name, doc);
                }
            }
        }
    }

    public string Name => _entry.Name;

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _documents = null;
        _properties = null;
        _owner.Released(this);
        _owner.Release();
    }
}

/// <summary>
/// A Document (DAO-META): a catalog row of its container (a table, a saved query, a relationship, MSysDb). Owner "",
/// UserName the session's, Container its container's name, the catalog dates, Permissions and AllPermissions 3358 until
/// a Permissions put (which fails 3358 and leaves subsequent reads returning 0; <c>r-q2-cursor-dao/meta-permissions-put-then-read</c>),
/// and Properties: 8 built-ins and its stored ones (r-dao-1b/documents-members-each: MSysDb lists 14).
/// </summary>
internal sealed unsafe class DocumentObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Document;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, d => Text(d._entry.Name)))
        .Get("Owner", (self, args) => Live(self, d => Text("")))
        .Get("UserName", (self, args) => Live(self, d => Text(d.Database.Workspace.UserName)))
        // r-dao-1-err-1/sec-default-admin-accdb, sec-default-admin-mdb call 25: Document.UserName put fails 3358 without IErrorInfo.
        .Put("UserName", (self, args) => Live(self, d => d.Fail(3358, DaoErrors.NoWorkgroupFile)))
        .Get("Container", (self, args) => Live(self, d => Text(d._container.Name)))
        .Get("DateCreated", (self, args) => Live(self, d => CatalogDates.Date(d._entry.DateCreateBits)))
        .Get("LastUpdated", (self, args) => Live(self, d => CatalogDates.Date(d._entry.DateUpdateBits)))
        .Get("Permissions", (self, args) => Live(self, d => d._permissionsPutAttempted ? Int32(0) : d.Fail(3358, DaoErrors.NoWorkgroupFile)))
        .Get("AllPermissions", (self, args) => Live(self, d => d._permissionsPutAttempted ? Int32(0) : d.Fail(3358, DaoErrors.NoWorkgroupFile)))
        .Put("Permissions", (self, args) => Live(self, d => d.PutPermissions()))
        .Get("Properties", (self, args) => Live(self, d => d.PropertiesCollection()));

    private readonly DefinitionCollection _owner;
    private readonly ContainerObject _container;
    private CatalogEntry _entry;
    private PropertiesObject? _properties;
    private bool _permissionsPutAttempted;
    private bool _dropped;

    public DocumentObject(DefinitionCollection owner, ContainerObject container, CatalogEntry entry) : base(Decl, Vtable, owner.Engine, "DAO.Document")
    {
        _owner = owner;
        _container = container;
        _entry = entry;
        owner.AddRef();
        container.AddRef();
    }

    internal CatalogEntry Entry => _entry;

    private DatabaseObject Database => _owner.Database;

    public override bool Invalid => _dropped || Database.Closed;

    internal void InvalidateDropped() => _dropped = true;

    protected override OperationTable Table => Operations;

    private static CallResult Live(ComObject self, Func<DocumentObject, CallResult> op)
    {
        var d = (DocumentObject)self;
        return d.Invalid ? d.Fail(3420, DaoErrors.ObjectInvalid) : op(d);
    }

    /// <summary>
    /// Without a workgroup file, <c>Document.Permissions = value</c> fails 3358 from <c>DAO.Document</c> and leaves
    /// subsequent <c>Permissions</c> and <c>AllPermissions</c> gets returning 0 (<c>r-q2-cursor-dao/meta-permissions-put-then-read</c>
    /// calls 16–36).
    /// </summary>
    private CallResult PutPermissions()
    {
        _permissionsPutAttempted = true;
        return Fail(3358, DaoErrors.NoWorkgroupFile);
    }

    private CallResult PropertiesCollection()
    {
        PropertyMap? stored = Database.StoredProperties(_entry, out string? failure);
        if (failure is not null)
        {
            return CallResult.Fail(Failure.NotImplemented("Document.Properties when the property blob cannot be read: " + failure));
        }
        return PropertiesObject.CachedResult(
            ref _properties,
            () => new PropertiesObject(this, BuiltInProperties.With(BuiltInProperties.Document, stored), holdsOwner: true, onOwnerReleased: ClearPropertiesCache));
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
        _properties = null;
        _container.Release();
        _owner.Released(this);
        _owner.Release();
    }

    internal void Rebind(CatalogEntry updated)
    {
        _entry = updated;
        _properties = null; // non-owning cache; any held PropertiesObject keeps this Document alive until its OnFinalRelease
    }
}

/// <summary>
/// A Relation (R-CAT-1 CAT-D; r-dao-1b/relation-members-each): Name, Table, ForeignTable, Attributes from
/// MSysRelationships, PartialReplica 3032, Fields (its column pairs) and 5 built-in Properties.
/// </summary>
internal sealed unsafe class RelationObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Relation;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, r => Text(r._relationship.Name)))
        .Get("Table", (self, args) => Live(self, r => Text(r._relationship.Table)))
        .Get("ForeignTable", (self, args) => Live(self, r => Text(r._relationship.ForeignTable)))
        .Get("Attributes", (self, args) => Live(self, r => Int32(r._relationship.Attributes)))
        .Get("PartialReplica", (self, args) => Live(self, r => r.Fail(3032, DaoErrors.CannotPerform)))
        .Get("Fields", (self, args) => Live(self, r => r.FieldsCollectionResult()))
        .Get("Properties", (self, args) => Live(self, r => r.PropertiesCollection()));

    private readonly DefinitionCollection _owner;
    private readonly Relationship _relationship;
    private DefinitionCollection? _fields;
    private PropertiesObject? _properties;
    private bool _dropped;

    public RelationObject(DefinitionCollection owner, Relationship relationship) : base(Decl, Vtable, owner.Engine, "DAO.Relation")
    {
        _owner = owner;
        _relationship = relationship;
        owner.AddRef();
    }

    public override bool Invalid => _dropped || _owner.Database.Closed;

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) => member.Name == "Fields";

    private static CallResult Live(ComObject self, Func<RelationObject, CallResult> op)
    {
        var r = (RelationObject)self;
        return r.Invalid ? r.Fail(3420, DaoErrors.ObjectInvalid) : op(r);
    }

    private CallResult FieldsCollectionResult()
    {
        if (_fields is { } existing)
        {
            return Object(existing);
        }
        var created = new DefinitionCollection(
            DaoTypes.Fields,
            "DAO.Fields",
            _owner.Database,
            [.. _relationship.Columns.Select(c => c.Referenced)],
            (c, i) => new RelationFieldObject(c, _relationship.Columns[i], i),
            parentOwner: this,
            onParentReleased: ClearFieldsCache)
        {
            IsOwnerInvalid = () => Invalid,
            Deleter = static (c, _) => c.Fail(3219, DaoErrors.InvalidOperation), // r-dao-1b/coll-append-delete-unsupported call 37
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

    private CallResult PropertiesCollection() =>
        PropertiesObject.CachedResult(ref _properties, () => new PropertiesObject(this, BuiltInProperties.Relation, holdsOwner: true, onOwnerReleased: ClearPropertiesCache));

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
    }

    internal Relationship Relationship => _relationship;

    internal string Name => _relationship.Name;

    internal void InvalidateDropped() => _dropped = true;

}

/// <summary>
/// A Field of a Relation (r-dao-1b/relationfield-members-each): Name the primary column, ForeignName the foreign one,
/// CollectionIndex its ordinal; FieldSize 3267, OriginalValue and VisibleValue 3251, Properties with Count 24 (its
/// entries named), and every other Field member 3219.
/// </summary>
internal sealed unsafe class RelationFieldObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Field3;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = Build();

    private readonly DefinitionCollection _owner;
    private readonly RelationshipColumn _column;
    private readonly int _ordinal;
    private PropertiesObject? _properties;

    public RelationFieldObject(DefinitionCollection owner, RelationshipColumn column, int ordinal) : base(Decl, Vtable, owner.Engine, "DAO.Field")
    {
        _owner = owner;
        _column = column;
        _ordinal = ordinal;
        owner.AddRef();
    }

    public override bool Invalid => _owner.Invalid;

    protected override OperationTable Table => Operations;

    private static OperationTable Build()
    {
        var table = new OperationTable(Decl)
            .Get("Name", (self, args) => Live(self, f => Text(f._column.Referenced)))
            .Get("ForeignName", (self, args) => Live(self, f => Text(f._column.Foreign)))
            .Get("CollectionIndex", (self, args) => Live(self, f => Int16(f._ordinal)))
            .Get("FieldSize", (self, args) => Live(self, f => f.Fail(3267, DaoErrors.RecordsetFieldOnly)))
            .Get("OriginalValue", (self, args) => Live(self, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
            .Get("VisibleValue", (self, args) => Live(self, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
            // Field.Value failures publish an IErrorInfo (R-ERR-1 ERR-EXCEP; relationfield-members-each).
            .Get("Value", (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation, publishesErrorInfo: true)))
            // Count 24 as recorded (relationfield-members-each); the entries are not recorded and are named.
            .Get("Properties", (self, args) => Live(self, f => f.PropertiesCollection()));
        foreach (string name in (string[])["AllowZeroLength", "Attributes", "CollatingOrder", "ComplexType", "DataUpdatable", "DefaultValue", "Expression",
                     "OrdinalPosition", "Required", "Size", "SourceField", "SourceTable", "Type", "ValidateOnSet", "ValidationRule", "ValidationText"])
        {
            table.Get(name, (self, args) => Live(self, f => f.Fail(3219, DaoErrors.InvalidOperation)));
        }
        return table;
    }

    private static CallResult Live(ComObject self, Func<RelationFieldObject, CallResult> op)
    {
        var f = (RelationFieldObject)self;
        return f.Invalid ? f.Fail(3420, DaoErrors.ObjectInvalid) : op(f);
    }

    private CallResult PropertiesCollection() =>
        PropertiesObject.CachedResult(
            ref _properties,
            () => new PropertiesObject(this, 24, "the Properties entries of a relation field (relationfield-members-each records only Count 24)", holdsOwner: true, onOwnerReleased: ClearPropertiesCache));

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
        _properties = null;
        _owner.Released(this);
        _owner.Release();
    }
}
