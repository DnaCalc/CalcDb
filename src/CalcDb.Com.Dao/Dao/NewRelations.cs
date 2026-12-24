using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;

namespace CalcDb.Com.Dao;

/// <summary>
/// A draft Relation made by <c>Database.CreateRelation(Name, Table, ForeignTable, Attributes)</c> and not yet appended
/// (II-12 DAO definition objects; W-07 / R-CAT-1, R-DAO-1; evidence/r-q46-dao-ddl-multi/rel-*,
/// evidence/r-q47-bigint-expr-edges/rel-*, evidence/r-dao-1-err-1/draft-index-relation): holds Name, Table (primary
/// table), ForeignTable (foreign/child table), Attributes (<c>dbRelationUnique=1</c>, <c>dbRelationDontEnforce=2</c>,
/// <c>dbRelationUpdateCascade=256</c>, <c>dbRelationDeleteCascade=4096</c>, or <c>4352</c>), and draft Fields
/// (<c>Name</c> = parent column, <c>ForeignName</c> = child column).
/// </summary>
internal sealed unsafe class NewRelationObject : DaoObject
{
    public const int DbRelationUnique = 1;
    public const int DbRelationDontEnforce = 2;
    public const int DbRelationUpdateCascade = 256;
    public const int DbRelationDeleteCascade = 4096;

    private static readonly InterfaceDecl Decl = DaoTypes.Relation;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => ForwardOrDraft(self, "Name", InvokeKind.PropertyGet, args, r => Text(r.Name)))
        .Put("Name", (self, args) => { nint v = args[^1]; return ForwardOrDraft(self, "Name", InvokeKind.PropertyPut, args, r => { r.Name = Args.Text(v) ?? ""; return CallResult.Nothing; }); })
        .Get("Table", (self, args) => ForwardOrDraft(self, "Table", InvokeKind.PropertyGet, args, r => Text(r.PrimaryTable)))
        .Put("Table", (self, args) => { nint v = args[^1]; return ForwardOrDraft(self, "Table", InvokeKind.PropertyPut, args, r => { r.PrimaryTable = Args.Text(v) ?? ""; return CallResult.Nothing; }); })
        .Get("ForeignTable", (self, args) => ForwardOrDraft(self, "ForeignTable", InvokeKind.PropertyGet, args, r => Text(r.ForeignTable)))
        .Put("ForeignTable", (self, args) => { nint v = args[^1]; return ForwardOrDraft(self, "ForeignTable", InvokeKind.PropertyPut, args, r => { r.ForeignTable = Args.Text(v) ?? ""; return CallResult.Nothing; }); })
        .Get("Attributes", (self, args) => ForwardOrDraft(self, "Attributes", InvokeKind.PropertyGet, args, r => Int32(r.Attributes)))
        .Put("Attributes", (self, args) => { nint v = args[^1]; return ForwardOrDraft(self, "Attributes", InvokeKind.PropertyPut, args, r => r.SetAttributes(v)); })
        .Get("PartialReplica", (self, args) => ForwardOrDraft(self, "PartialReplica", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotModelled("NotModelled.DraftRelationPartialReplica", "Relation.PartialReplica on a draft Relation is not recorded"))))
        .Get("Fields", (self, args) => ForwardOrDraft(self, "Fields", InvokeKind.PropertyGet, args, r => Object(r.Fields)))
        .Get("Properties", (self, args) => ForwardOrDraft(self, "Properties", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotModelled("NotModelled.DraftRelationProperties", "Relation.Properties on a draft Relation is not recorded"))))
        .Method("CreateField", (self, args) => { nint name = args.Length > 0 ? args[0] : 0; return ForwardOrDraft(self, "CreateField", InvokeKind.Method, args, r => r.CreateField(name)); });

    private readonly DatabaseObject _database;
    private DefinitionCollection? _attachedOwner;
    private RelationObject? _attachedRelation;

    public NewRelationObject(DatabaseObject database, string name, string table, string foreignTable, int attributes)
        : base(Decl, Vtable, database.Engine, "DAO.Relation")
    {
        _database = database;
        Name = name;
        PrimaryTable = table;
        ForeignTable = foreignTable;
        Attributes = attributes;
        Created = DateTime.Now;
        Fields = new NewRelationFieldsObject(this);
    }

    public string Name { get; private set; }

    public string PrimaryTable { get; private set; }

    public string ForeignTable { get; private set; }

    public int Attributes { get; private set; }

    public DateTime Created { get; }

    public NewRelationFieldsObject Fields { get; }

    /// <summary>True once appended to <c>Database.Relations</c> (<c>evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb</c> calls 40–42, 178–180).</summary>
    public bool IsAttached => _attachedRelation is not null;

    internal RelationObject? AttachedRelation => _attachedRelation;

    public override bool Invalid => IsFinalReleased || _attachedRelation is { Invalid: true } || _database.Closed;

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) => member.Name == "Fields";

    internal void Attach(DefinitionCollection owner, Relationship relationship)
    {
        _attachedOwner = owner;
        _attachedRelation = new RelationObject(owner, relationship);
    }

    internal void InvalidateDropped() => _attachedRelation?.InvalidateDropped();

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        Fields.Release();
        if (_attachedOwner is not null)
        {
            _attachedOwner.Released(this);
            _attachedOwner = null;
        }
        if (_attachedRelation is not null)
        {
            _attachedRelation.Release();
            _attachedRelation = null;
        }
    }

    private static CallResult ForwardOrDraft(ComObject self, string memberName, InvokeKind kind, ReadOnlySpan<nint> args, Func<NewRelationObject, CallResult> draftOp)
    {
        var r = (NewRelationObject)self;
        if (r._attachedRelation is { } attached)
        {
            return attached.Run(Decl.Member(memberName, kind), args);
        }
        return r.Invalid ? r.Fail(3420, DaoErrors.ObjectInvalid) : draftOp(r);
    }

    private CallResult SetAttributes(nint value)
    {
        if (Args.Int32(value, null) is not int attr)
        {
            return CallResult.Fail(Failure.NotImplemented("Relation.Attributes put of a value that does not convert to an integer"));
        }
        Attributes = attr;
        return CallResult.Nothing;
    }

    private CallResult CreateField(nint nameArg)
    {
        string fieldName = nameArg == 0 ? "" : Args.Text(nameArg) ?? "";
        var field = new NewRelationFieldObject(this, fieldName);
        CallResult result = Object(field);
        field.Release();
        return result;
    }

    /// <summary>Lower this draft Relation into an <see cref="AddForeignKeyRequest"/> on <see cref="SchemaRoute.Dao"/>.</summary>
    public AddForeignKeyRequest? Request(out string? notWritten)
    {
        notWritten = null;
        if (Attributes is not (0 or DbRelationUnique or DbRelationDontEnforce or DbRelationUpdateCascade or DbRelationDeleteCascade or (DbRelationUpdateCascade | DbRelationDeleteCascade)))
        {
            notWritten = $"Relations.Append with Attributes={Attributes} (only 0, dbRelationUnique=1, dbRelationDontEnforce=2, dbRelationUpdateCascade=256, dbRelationDeleteCascade=4096, and 4352 are recorded)";
            return null;
        }
        List<string> parentCols = new(Fields.Members.Count);
        List<string> childCols = new(Fields.Members.Count);
        foreach (NewRelationFieldObject f in Fields.Members)
        {
            if (f.Name.Length == 0 || f.ForeignName.Length == 0)
            {
                notWritten = $"Relations.Append with empty relation field Name ('{f.Name}') or ForeignName ('{f.ForeignName}') is not recorded";
                return null;
            }
            parentCols.Add(f.Name);
            childCols.Add(f.ForeignName);
        }
        var fk = new NewForeignKey(
            Name,
            childCols,
            PrimaryTable,
            parentCols,
            OnDeleteCascade: (Attributes & DbRelationDeleteCascade) != 0,
            OnUpdateCascade: (Attributes & DbRelationUpdateCascade) != 0,
            Unique: (Attributes & DbRelationUnique) != 0,
            DontEnforce: (Attributes & DbRelationDontEnforce) != 0);
        return new AddForeignKeyRequest(ForeignTable, fk, SchemaRoute.Dao);
    }
}

/// <summary>The Fields collection of a draft <see cref="NewRelationObject"/>.</summary>
internal sealed unsafe class NewRelationFieldsObject : DaoObject, IDaoEnumerableCollection
{
    private static readonly InterfaceDecl Decl = DaoTypes.Fields;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => Live(self, c => Int16(c._members.Count)))
        .Get("Item", (self, args) => { nint index = args[0]; return Live(self, c => c.Item(index)); })
        .Method("Append", (self, args) => { nint field = args[0]; return Live(self, c => c.Append(field)); })
        .Method("Delete", (self, args) => Live(self, _ => CallResult.Fail(Failure.NotModelled("NotModelled.DraftRelationFieldsDelete", "Delete on a draft Relation.Fields collection is not recorded"))))
        .Method("Refresh", (self, args) => Live(self, _ => CallResult.Nothing))
        .Method("_NewEnum", (self, args) => Live(self, c => NewEnumResult(c)));

    private readonly NewRelationObject _relation;
    private readonly List<NewRelationFieldObject> _members = [];

    public NewRelationFieldsObject(NewRelationObject relation) : base(Decl, Vtable, relation.Engine, "DAO.Fields") => _relation = relation;

    public IReadOnlyList<NewRelationFieldObject> Members => _members;

    public override bool Invalid => _relation.Invalid;

    protected override OperationTable Table => Operations;

    EngineState IDaoEnumerableCollection.Engine => Engine;

    bool IDaoEnumerableCollection.IsEnumInvalid => Invalid;

    string IDaoEnumerableCollection.EnumClosedSource => Source;

    int IDaoEnumerableCollection.EnumCount => _members.Count;

    nint IDaoEnumerableCollection.EnumDispatchAt(int index)
    {
        nint dispatch;
        _members[index].QueryInterface(ComIids.IDispatch, &dispatch);
        return dispatch;
    }

    void IDaoEnumerableCollection.AddRefCollection() => AddRef();

    void IDaoEnumerableCollection.ReleaseCollection() => Release();

    private static CallResult Live(ComObject self, Func<NewRelationFieldsObject, CallResult> op)
    {
        var c = (NewRelationFieldsObject)self;
        return c.Invalid ? c.Fail(3420, DaoErrors.ObjectInvalid) : op(c);
    }

    private CallResult Item(nint index)
    {
        int? ordinal = CollectionLookup.Find(index, new CollectionNames([.. _members.Select(m => m.Name)]), out bool objectIndex);
        if (objectIndex)
        {
            return CallResult.Fail(Failure.NotImplemented("Relation.Fields.Item with an object index"));
        }
        return ordinal is int i ? Object(_members[i]) : Fail(3265, DaoErrors.ItemNotFound);
    }

    private CallResult Append(nint arg)
    {
        if (_relation.IsAttached)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AttachedRelationFieldsAppend",
                "Fields.Append on an already-appended Relation is not recorded"));
        }
        if (Args.ObjectOf<NewRelationFieldObject>(arg) is not { } field)
        {
            return CallResult.Fail(Failure.NotImplemented("Relation.Fields.Append of an argument that is not a CalcDb draft Relation Field"));
        }
        if (field.AppendedTo is not null)
        {
            return Fail(3367, DaoErrors.AlreadyInCollection);
        }
        field.AddRef();
        field.AppendedTo = this;
        _members.Add(field);
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        foreach (NewRelationFieldObject f in _members)
        {
            f.Release();
        }
        _members.Clear();
    }
}

/// <summary>A draft Field created by <c>Relation.CreateField(Name)</c> (holds <c>Name</c> and <c>ForeignName</c>).</summary>
internal sealed unsafe class NewRelationFieldObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Field3;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => Live(self, f => Text(f.Name)))
        .Put("Name", (self, args) => { nint v = args[^1]; return Live(self, f => { f.Name = Args.Text(v) ?? ""; return CallResult.Nothing; }); })
        .Get("ForeignName", (self, args) => Live(self, f => Text(f.ForeignName)))
        .Put("ForeignName", (self, args) => { nint v = args[^1]; return Live(self, f => { f.ForeignName = Args.Text(v) ?? ""; return CallResult.Nothing; }); });

    private readonly NewRelationObject _relation;

    public NewRelationFieldObject(NewRelationObject relation, string name) : base(Decl, Vtable, relation.Engine, "DAO.Field")
    {
        _relation = relation;
        Name = name;
        ForeignName = "";
    }

    public string Name { get; private set; }

    public string ForeignName { get; private set; }

    public NewRelationFieldsObject? AppendedTo { get; set; }

    public override bool Invalid => _relation.Invalid || (AppendedTo is { Invalid: true });

    protected override OperationTable Table => Operations;

    private static CallResult Live(ComObject self, Func<NewRelationFieldObject, CallResult> op)
    {
        var f = (NewRelationFieldObject)self;
        return f.Invalid ? f.Fail(3420, DaoErrors.ObjectInvalid) : op(f);
    }
}
