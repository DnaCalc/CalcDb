using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;

namespace CalcDb.Com.Dao;

/// <summary>
/// A TableDef made by <c>Database.CreateTableDef</c> and not yet appended (II-12 DAO definition objects; W-07/native-metadata-write):
/// its name and the fields appended to it, which <c>TableDefs.Append</c> lowers to a catalog change
/// (<see cref="DatabaseObject.AppendTableDef"/>). Members as recorded in r-dao-1-err-1/draft-tabledef-field (a missing,
/// empty or Empty name reads ""; Null is 3421 at CreateTableDef) and r-q11-ddl-closure/append-dao. The clock reading at
/// CreateTableDef is the new row's DateCreate (ACE's DAO row has DateCreate earlier than DateUpdate, append-dao; which
/// of ACE's calls takes each reading is not recorded, and both differ in every run).
/// </summary>
internal sealed unsafe class NewTableDefObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.TableDef;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => ForwardOrDraft(self, "Name", InvokeKind.PropertyGet, args, t => Text(t.Name)))
        // A draft's Name put is kept and read back (draft-tabledef-field: Name = "D1x", then "D1x"); a name is checked at Append.
        .Put("Name", (self, args) => { nint value = args[^1]; return ForwardOrDraft(self, "Name", InvokeKind.PropertyPut, args, t => { t._draftName = Args.Text(value) ?? ""; return CallResult.Nothing; }); })
        .Get("Attributes", (self, args) => ForwardOrDraft(self, "Attributes", InvokeKind.PropertyGet, args, t => Int32(t._draftAttributes)))
        .Put("Attributes", (self, args) => { nint value = args[^1]; return ForwardOrDraft(self, "Attributes", InvokeKind.PropertyPut, args, t => t.SetDraftAttributes(value)); })
        .Get("Connect", (self, args) => ForwardOrDraft(self, "Connect", InvokeKind.PropertyGet, args, t => Text(t._connect)))
        .Put("Connect", (self, args) => { nint value = args[^1]; return ForwardOrDraft(self, "Connect", InvokeKind.PropertyPut, args, t => { t._connect = Args.Text(value) ?? ""; return CallResult.Nothing; }); })
        .Get("SourceTableName", (self, args) => ForwardOrDraft(self, "SourceTableName", InvokeKind.PropertyGet, args, t => Text(t._sourceTableName)))
        .Put("SourceTableName", (self, args) => { nint value = args[^1]; return ForwardOrDraft(self, "SourceTableName", InvokeKind.PropertyPut, args, t => { t._sourceTableName = Args.Text(value) ?? ""; return CallResult.Nothing; }); })
        .Get("Updatable", (self, args) => ForwardOrDraft(self, "Updatable", InvokeKind.PropertyGet, args, t => t._database.ReadOnly
            ? CallResult.Fail(Failure.NotModelled("NotModelled.DraftTableDefUpdatableReadOnly", "draft TableDef.Updatable on a read-only Database is not recorded"))
            : t._database.InheritedWritable
                ? DatabaseObject.InheritedWriteRefusal("draft TableDef.Updatable")
                : Bool(true)))
        .Get("RecordCount", (self, args) => ForwardOrDraft(self, "RecordCount", InvokeKind.PropertyGet, args, _ => Int32(0)))
        .Get("ValidationRule", (self, args) => ForwardOrDraft(self, "ValidationRule", InvokeKind.PropertyGet, args, t => Text(t._validationRule)))
        .Put("ValidationRule", (self, args) => { nint value = args[^1]; return ForwardOrDraft(self, "ValidationRule", InvokeKind.PropertyPut, args, t => t.SetValidationRule(value)); })
        .Get("ValidationText", (self, args) => ForwardOrDraft(self, "ValidationText", InvokeKind.PropertyGet, args, t => Text(t._validationText)))
        .Put("ValidationText", (self, args) => { nint value = args[^1]; return ForwardOrDraft(self, "ValidationText", InvokeKind.PropertyPut, args, t => t.SetValidationText(value)); })
        .Get("ConflictTable", (self, args) => ForwardOrDraft(self, "ConflictTable", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotImplemented("Draft TableDef.ConflictTable get is not recorded"))))
        .Get("ReplicaFilter", (self, args) => ForwardOrDraft(self, "ReplicaFilter", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotImplemented("Draft TableDef.ReplicaFilter get is not recorded"))))
        .Method("CreateField", (self, args) => { nint name = args.Length > 0 ? args[0] : 0, type = args.Length > 1 ? args[1] : 0, size = args.Length > 2 ? args[2] : 0; return ForwardOrDraft(self, "CreateField", InvokeKind.Method, args, t => t.CreateField(name, type, size)); })
        .Method("CreateIndex", (self, args) => { nint name = args.Length > 0 ? args[0] : 0; return ForwardOrDraft(self, "CreateIndex", InvokeKind.Method, args, t => NewIndexObject.Create(t.Engine, name)); })
        .Method("CreateProperty", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint type = args.Length > 1 ? args[1] : 0;
            nint value = args.Length > 2 ? args[2] : 0;
            nint ddl = args.Length > 3 ? args[3] : 0;
            return ForwardOrDraft(self, "CreateProperty", InvokeKind.Method, args, t => PropertyObject.CreateDraft(t.Engine, t.Source, name, type, value, ddl));
        })
        .Get("Properties", (self, args) =>
        {
            var t = (NewTableDefObject)self;
            if (t._attachedTableDef is { } attached && t._properties is { } existing)
            {
                if (t.Invalid)
                {
                    return t.Fail(3420, DaoErrors.ObjectInvalid);
                }
                if (attached.AcquirePropertiesCollection(out CallResult? error) is { } attachedProps)
                {
                    attachedProps.Release();
                    return Object(existing);
                }
                return error!.Value;
            }
            return ForwardOrDraft(self, "Properties", InvokeKind.PropertyGet, args, x => Object(x._properties ??= new PropertiesObject(x, BuiltInProperties.TableDef, new PropertyMutationHost(null, null, null, DetachedAppendErrorSource: "DAO.Properties"))));
        })
        .Get("Fields", (self, args) => ForwardOrDraft(self, "Fields", InvokeKind.PropertyGet, args, t => Object(t.Fields)))
        .Get("Indexes", (self, args) => ForwardOrDraft(self, "Indexes", InvokeKind.PropertyGet, args, t => Object(t.Indexes)))
        .Method("RefreshLink", (self, args) => ForwardOrDraft(self, "RefreshLink", InvokeKind.Method, args, t => t.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("DateCreated", (self, args) => ForwardOrDraft(self, "DateCreated", InvokeKind.PropertyGet, args, t => t._appendedDateBits is { } bits ? CatalogDates.Date(bits) : t.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("LastUpdated", (self, args) => ForwardOrDraft(self, "LastUpdated", InvokeKind.PropertyGet, args, t => t._appendedDateBits is { } bits ? CatalogDates.Date(bits) : t.Fail(3219, DaoErrors.InvalidOperation)))
        .Method("OpenRecordset", static (self, args) => ForwardOrDraft(self, "OpenRecordset", InvokeKind.Method, args, _ => CallResult.Fail(Failure.NotModelled("NotModelled.DraftTableDefOpenRecordset", "TableDef.OpenRecordset on a draft (unappended) TableDef is not recorded"))));

    private readonly DatabaseObject _database;
    private string _draftName;
    private PropertiesObject? _properties;
    private ulong? _appendedDateBits;
    private TableDefObject? _attachedTableDef;
    private DefinitionCollection? _attachedTableDefs;
    private string _connect;
    private string _sourceTableName;
    private int _draftAttributes;
    private string _validationRule = "";
    private string _validationText = "";

    public NewTableDefObject(DatabaseObject database, string name, int attributes = 0, string sourceTableName = "", string connect = "") : base(Decl, Vtable, database.Engine, "DAO.TableDef")
    {
        _database = database;
        _draftName = name;
        _draftAttributes = attributes;
        _sourceTableName = sourceTableName;
        _connect = connect;
        Created = DateTime.Now;
        Fields = new NewFieldsObject(this);
        Indexes = new NewIndexesObject(this);
    }

    public string Name => _attachedTableDef?.Name ?? _draftName;

    public string Connect => _connect;

    public string SourceTableName => _sourceTableName;

    public int DraftAttributes => _draftAttributes;

    private CallResult SetDraftAttributes(nint value)
    {
        if (Args.Int32(value, omitted: null) is not int attrs)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftTableDefAttributes", $"draft TableDef.Attributes put of variant type {Args.TypeOf(value)} is not recorded"));
        }
        if (attrs is not (0 or TableDefObject.AttachSavePwdFlag))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftTableDefAttributes", $"draft TableDef.Attributes put of {attrs} is not recorded (only 0 and dbAttachSavePWD=131072 are recorded in r-enc-link/create-linked)"));
        }
        // r-enc-link/create-linked call 39: lkp.Attributes = 131072 (dbAttachSavePWD) before TableDefs.Append.
        _draftAttributes = attrs;
        return CallResult.Nothing;
    }

    public DateTime Created { get; }

    internal TableDefObject? AttachedTableDef => _attachedTableDef;

    internal string DraftValidationRule => _validationRule;

    internal string DraftValidationText => _validationText;

    internal void MarkAppended(ulong dateBits) => _appendedDateBits = dateBits;

    internal void Attach(TableDefObject attachedTable, DefinitionCollection? ownerCollection = null)
    {
        attachedTable.AddRef();
        _attachedTableDefs?.Released(this);
        _attachedTableDef?.Release();
        _attachedTableDef = attachedTable;
        _attachedTableDefs = ownerCollection;
        _properties?.SetForwardTarget(() => _attachedTableDef is { } t
            ? (t.AcquirePropertiesCollection(out CallResult? err), err)
            : (null, null));
        Fields.Attach(attachedTable);
        Indexes.Attach(attachedTable);
        if (attachedTable.Definition is { } attachedDef)
        {
            if (Fields.Members.Count > 0 && attachedTable.AcquireFieldsCollection() is { } attachedFields)
            {
                try
                {
                    for (int i = 0; i < Fields.Members.Count; i++)
                    {
                        NewFieldObject df = Fields.Members[i];
                        int colIdx = i < attachedDef.Columns.Count && string.Equals(attachedDef.Columns[i].Name, df.Name, StringComparison.OrdinalIgnoreCase)
                            ? i
                            : -1;
                        if (colIdx < 0)
                        {
                            for (int c = 0; c < attachedDef.Columns.Count; c++)
                            {
                                if (string.Equals(attachedDef.Columns[c].Name, df.Name, StringComparison.OrdinalIgnoreCase))
                                {
                                    colIdx = c;
                                    break;
                                }
                            }
                        }
                        if (colIdx >= 0)
                        {
                            ColumnDescriptor col = attachedDef.Columns[colIdx];
                            df.Attach(attachedTable, attachedFields, col, col.Ordinal);
                            attachedFields.RegisterHeld(col.Name, df);
                        }
                    }
                }
                finally
                {
                    attachedFields.Release();
                }
            }
            if (Indexes.Members.Count > 0 && attachedTable.AcquireIndexesCollection() is { } attachedIndexes)
            {
                try
                {
                    foreach (NewIndexObject dx in Indexes.Members)
                    {
                        if (attachedDef.LogicalIndexes.FirstOrDefault(li => string.Equals(li.Name, dx.Name, StringComparison.OrdinalIgnoreCase)) is { } logical)
                        {
                            dx.Attach(attachedTable, attachedIndexes, attachedDef, logical);
                            attachedIndexes.RegisterHeld(logical.Name, dx);
                        }
                    }
                }
                finally
                {
                    attachedIndexes.Release();
                }
            }
        }
    }

    /// <summary>The draft's Fields: one collection object for the draft's life (the collection keeps the draft alive while held).</summary>
    public NewFieldsObject Fields { get; }

    /// <summary>The draft's Indexes: one collection object for the draft's life (<c>r-q52-ddl-make-domain/dao-idx-empty-*</c>).</summary>
    public NewIndexesObject Indexes { get; }

    public override bool Invalid => _attachedTableDef?.Invalid ?? _database.Closed;

    protected override OperationTable Table => Operations;

    protected override bool IsCollectionPropertyGet(MemberDecl member) =>
        member.Name is "Fields" or "Indexes" or "Properties";

    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType)
    {
        if (member.Kind != InvokeKind.PropertyPut)
        {
            return null;
        }
        if (_attachedTableDef is not null)
        {
            if (member.Name is "ValidationRule" or "ValidationText" or "Name" && sourceType != VarType.Bstr)
            {
                return Failure.NotImplemented($"TableDef.{member.Name} put of variant type {sourceType} (not recorded)");
            }
            if (member.Name == "Attributes" && sourceType is not (VarType.I4 or VarType.I2))
            {
                return Failure.NotImplemented($"TableDef.Attributes put of variant type {sourceType} (not recorded)");
            }
            return null;
        }
        if (member.Name is "ValidationRule" or "ValidationText" && sourceType != VarType.Bstr)
        {
            return Failure.NotModelled("NotModelled.DraftTableDefProperty", $"Draft TableDef.{member.Name} put of variant type {sourceType} is not recorded");
        }
        return null;
    }

    private CallResult SetValidationRule(nint value)
    {
        if (Args.TypeOf(value) != VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftTableDefProperty", $"Draft TableDef.ValidationRule put of variant type {Args.TypeOf(value)} is not recorded"));
        }
        _validationRule = Args.Text(value) ?? "";
        return CallResult.Nothing;
    }

    private CallResult SetValidationText(nint value)
    {
        if (Args.TypeOf(value) != VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftTableDefProperty", $"Draft TableDef.ValidationText put of variant type {Args.TypeOf(value)} is not recorded"));
        }
        _validationText = Args.Text(value) ?? "";
        return CallResult.Nothing;
    }

    private static CallResult ForwardOrDraft(ComObject self, string memberName, InvokeKind kind, ReadOnlySpan<nint> args, Func<NewTableDefObject, CallResult> draftOp)
    {
        var t = (NewTableDefObject)self;
        if (t._attachedTableDef is { } attached)
        {
            return attached.Run(Decl.Member(memberName, kind), args);
        }
        return t._database.Closed ? t.Fail(3420, DaoErrors.ObjectInvalid) : draftOp(t);
    }

    /// <summary>
    /// CreateField(Name, Type, Size) on a draft TableDef (r-dao-1-err-1/draft-tabledef-field,
    /// r-q46-dao-ddl-multi/cf-*): omitted arguments read "", 0 and 0; Type 9999 is 3259 from DAO.Field;
    /// complex types 101..109, dbBigInt (16), and draft dbDecimal (20) are refused by name; the 13 non-Decimal
    /// DAO types (1..12, 15) are accepted with ACE's exact default Size.
    /// </summary>
    private CallResult CreateField(nint name, nint type, nint size) =>
        NewFieldObject.Create(Engine, forAttachedTable: false, isJet4: _database.Profile.Format == FileFormat.Jet4, name, type, size);

    /// <summary>The typed request this draft appends as: its fields in Append order, by the DAO route.</summary>
    public CreateTableRequest? Request(out string? notWritten, out string? notModelledCode, IMutationRuleBinder? ruleBinder = null)
    {
        notWritten = null;
        notModelledCode = null;
        if (_validationRule.Length == 0 && _validationText.Length > 0)
        {
            notModelledCode = "NotModelled.DraftTableDefValidationAppend";
            notWritten = $"TableDefs.Append of draft TableDef '{Name}' with table-level ValidationText without ValidationRule is not recorded (r-q49-dt2-draftprops/draft-field-valrule-*, draft-props-full-*)";
            return null;
        }
        bool targetIsJet4 = _database.Profile.Format == FileFormat.Jet4;
        bool targetIsExclusive = _database.Exclusive;
        List<NewField> fields = [];
        foreach (NewFieldObject f in Fields.Members)
        {
            if (f.ToNewField(forAttachedTable: false, out string? fieldNotWritten, out string? fieldNotModelled, targetIsJet4, targetIsExclusive) is not { } field)
            {
                notWritten = fieldNotWritten;
                notModelledCode = fieldNotModelled;
                return null;
            }
            fields.Add(field);
        }
        foreach (NewIndexObject ix in Indexes.Members)
        {
            if (ix.HasUnprobedRequiredAfterClearUnique)
            {
                notModelledCode = "NotModelled.DraftIndexClearUniqueWithoutRequired";
                notWritten = "appending a draft Index after Primary = True; Unique = False without setting Required is not recorded";
                return null;
            }
        }
        List<NewIndex>? indexes = Indexes.Members.Count > 0
            ? [.. Indexes.Members.Select(ix => ix.ToNewIndex())]
            : null;
        return new CreateTableRequest(
            Name,
            fields,
            SchemaRoute.Dao,
            Indexes: indexes,
            RuleBinder: ruleBinder,
            ValidationRule: _validationRule.Length > 0 ? _validationRule : null,
            ValidationText: _validationText.Length > 0 ? _validationText : null);
    }

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _attachedTableDefs?.Released(this);
        _attachedTableDefs = null;
        _properties?.DetachOwner();
        _properties?.Release();
        _properties = null;
        Fields.Release();
        Indexes.Release();
        _attachedTableDef?.Release();
        _attachedTableDef = null;
    }
}

/// <summary>
/// The Fields of a draft TableDef (r-dao-1-err-1/draft-tabledef-field): Append keeps the field object; appending the same
/// object twice is 3367 from DAO.Fields, while another object of the same name is accepted (the record appends two
/// fields named "A"); Count counts them. Once the draft TableDef is appended (<c>NewTableDefObject.AttachedTableDef</c>),
/// forwards Count, Item, Append, Delete, Refresh, and enumeration to the attached collection.
/// </summary>
internal sealed unsafe class NewFieldsObject : DaoObject
{
    private static readonly InterfaceDecl Decl = DaoTypes.Fields;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", (self, args) => ForwardOrDraft(self, "Count", InvokeKind.PropertyGet, args, c => Int16(c._members.Count)))
        .Get("Item", (self, args) => ForwardOrDraft(self, "Item", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotImplemented("Draft TableDef.Fields.Item is not recorded"))))
        .Method("Append", (self, args) => { nint field = args[0]; return ForwardOrDraft(self, "Append", InvokeKind.Method, args, c => c.Append(field)); })
        .Method("Delete", (self, args) => ForwardOrDraft(self, "Delete", InvokeKind.Method, args, _ => CallResult.Fail(Failure.NotImplemented("Draft TableDef.Fields.Delete is not recorded"))))
        .Method("Refresh", (self, args) => ForwardOrDraft(self, "Refresh", InvokeKind.Method, args, _ => CallResult.Nothing))
        .Method("_NewEnum", (self, args) => ForwardOrDraft(self, "_NewEnum", InvokeKind.Method, args, _ => CallResult.Fail(Failure.NotImplemented("Draft TableDef.Fields._NewEnum is not recorded"))));

    private readonly NewTableDefObject _table;
    private readonly List<NewFieldObject> _members = [];
    private TableDefObject? _attachedTableDef;

    public NewFieldsObject(NewTableDefObject table) : base(Decl, Vtable, table.Engine, "DAO.Fields") => _table = table;

    public IReadOnlyList<NewFieldObject> Members => _members;

    public override bool Invalid => (_attachedTableDef ?? _table.AttachedTableDef)?.Invalid ?? _table.Invalid;

    protected override OperationTable Table => Operations;

    internal void Attach(TableDefObject attachedTable)
    {
        attachedTable.AddRef();
        _attachedTableDef?.Release();
        _attachedTableDef = attachedTable;
    }

    private static CallResult ForwardOrDraft(ComObject self, string memberName, InvokeKind kind, ReadOnlySpan<nint> args, Func<NewFieldsObject, CallResult> draftOp)
    {
        var c = (NewFieldsObject)self;
        if ((c._attachedTableDef ?? c._table.AttachedTableDef) is { } attached && attached.AcquireFieldsCollection() is { } attachedFields)
        {
            try
            {
                return attachedFields.Run(Decl.Member(memberName, kind), args);
            }
            finally
            {
                attachedFields.Release();
            }
        }
        return c.Invalid ? c.Fail(3420, DaoErrors.ObjectInvalid) : draftOp(c);
    }

    /// <summary>
    /// Append: 3367 when the field is in a draft's Fields already, this one or another draft's (draft-tabledef-field:
    /// appending u15 again to its own draft, and to the draft D2).
    /// </summary>
    private CallResult Append(nint arg)
    {
        if (Args.ObjectOf<NewFieldObject>(arg) is not { } field)
        {
            return CallResult.Fail(Failure.NotImplemented("Fields.Append of an argument that is not a CalcDb draft Field"));
        }
        if (field.AppendedTo is not null || field.IsAttached)
        {
            return Fail(3367, DaoErrors.AlreadyInCollection);
        }
        field.AddRef(); // the collection's reference
        field.AppendedTo = this;
        _members.Add(field);
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        foreach (NewFieldObject f in _members)
        {
            f.Release();
        }
        _members.Clear();
        _attachedTableDef?.Release();
        _attachedTableDef = null;
    }
}

/// <summary>
/// A Field made by a draft or attached TableDef's CreateField (r-dao-1-err-1/draft-tabledef-field,
/// r-q46-dao-ddl-multi/cf-*, r-dao-1b/coll-append-field-existing-rows). Before Append, it exposes Name, Type, Size,
/// and Attributes (with ACE's exact default Size per DAO type; attached dbDecimal(20) exposes Type=16, Size=8,
/// Attributes=0 before Append) and accepts puts for Type (dbLong/dbText), Attributes (dbAutoIncrField=16), Required,
/// AllowZeroLength, DefaultValue, ValidationRule, and ValidationText. Once appended to an attached TableDef's Fields
/// collection, it binds to the live column and keeps its COM identity (coll-append-field-existing-rows: u6).
/// </summary>
internal sealed unsafe class NewFieldObject : DaoObject
{
    public const short DbBoolean = 1;
    public const short DbByte = 2;
    public const short DbInteger = 3;
    public const short DbLong = 4;
    public const short DbCurrency = 5;
    public const short DbSingle = 6;
    public const short DbDouble = 7;
    public const short DbDate = 8;
    public const short DbBinary = 9;
    public const short DbText = 10;
    public const short DbLongBinary = 11;
    public const short DbMemo = 12;
    public const short DbGUID = 15;
    public const short DbBigInt = 16;
    public const short DbDecimal = 20;
    public const short DbDateTimeExtended = 26;
    public const short DbAttachment = 101;
    public const short DbComplexByte = 102;
    public const short DbComplexInteger = 103;
    public const short DbComplexLong = 104;
    public const short DbComplexSingle = 105;
    public const short DbComplexDouble = 106;
    public const short DbComplexGUID = 107;
    public const short DbComplexDecimal = 108;
    public const short DbComplexText = 109;

    internal enum DraftExtendedKind : byte
    {
        None,
        BigInt,
        DateTime2,
    }

    private static readonly InterfaceDecl Decl = DaoTypes.Field3;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", (self, args) => ForwardOrDraft(self, "Name", InvokeKind.PropertyGet, args, f => Text(f.Name)))
        .Put("Name", (self, args) => { nint value = args[^1]; return ForwardOrDraft(self, "Name", InvokeKind.PropertyPut, args, f => f.PutDraftName(value)); })
        .Get("Type", (self, args) =>
        {
            var f = (NewFieldObject)self;
            if (f.Invalid)
            {
                return f.Fail(3420, DaoErrors.ObjectInvalid);
            }
            if (f._attachedField is not null && !f._refreshed && f.Type is >= DbAttachment and <= DbComplexText)
            {
                // r-q63-ready-gate/complex-fields-and-column-history-accdb calls 53[2..3].1:
                // immediately after Fields.Append on the same TableDef before Refresh/reopen, ACE reports raw Complex code 18;
                // once TableDef.Fields.Refresh() runs, it resolves to 101..109 via DefinitionFieldObject.
                return Int16(NativeTypes.Complex);
            }
            return ForwardOrDraft(self, "Type", InvokeKind.PropertyGet, args, x => Int16(x.Type));
        })
        .Get("Size", (self, args) => ForwardOrDraft(self, "Size", InvokeKind.PropertyGet, args, f => Int32(f.Size)))
        // r-q61-ready-gate/dao-draft-setters-after-attach-txn-accdb call 35: Field.Size put on an attached field returns 3219 ("Invalid operation.", DAO.Field).
        .Put("Size", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "Size", InvokeKind.PropertyPut, args, f => f.SetSize(val)); })
        .Get("Attributes", (self, args) => ForwardOrDraft(self, "Attributes", InvokeKind.PropertyGet, args, f => Int32(f._attributes)))
        .Get("OrdinalPosition", (self, args) => ForwardOrDraft(self, "OrdinalPosition", InvokeKind.PropertyGet, args, f => Int16(f._ordinalPosition)))
        .Put("OrdinalPosition", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "OrdinalPosition", InvokeKind.PropertyPut, args, f => f.SetOrdinalPosition(val)); })
        .Get("CollectionIndex", (self, args) => ForwardOrDraft(self, "CollectionIndex", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldCollectionIndex", "Field.CollectionIndex on an unappended draft Field is not recorded"))))
        .Get("Required", (self, args) => ForwardOrDraft(self, "Required", InvokeKind.PropertyGet, args, f => Bool(f.RequiredPut ?? false)))
        .Get("AllowZeroLength", (self, args) => ForwardOrDraft(self, "AllowZeroLength", InvokeKind.PropertyGet, args, f => Bool(f.AllowZeroLengthPut ?? false)))
        .Get("CollatingOrder", (self, args) => ForwardOrDraft(self, "CollatingOrder", InvokeKind.PropertyGet, args, f => f.Type == DbLong ? Int32(1024) : CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldCollatingOrder", $"Field.CollatingOrder on an unappended draft Field of DAO type {f.Type} is not recorded (dbLong is recorded in r-q49-dt2-draftprops/draft-props-errors-*)"))))
        .Get("SourceTable", (self, args) => ForwardOrDraft(self, "SourceTable", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldSourceTable", "Field.SourceTable on an unappended draft Field is not recorded"))))
        .Get("SourceField", (self, args) => ForwardOrDraft(self, "SourceField", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldSourceField", "Field.SourceField on an unappended draft Field is not recorded"))))
        .Get("DefaultValue", (self, args) => ForwardOrDraft(self, "DefaultValue", InvokeKind.PropertyGet, args, f => Text(f.PropertiesPut.GetValueOrDefault("DefaultValue") ?? "")))
        .Get("ValidationRule", (self, args) => ForwardOrDraft(self, "ValidationRule", InvokeKind.PropertyGet, args, f => Text(f.PropertiesPut.GetValueOrDefault("ValidationRule") ?? "")))
        .Get("ValidationText", (self, args) => ForwardOrDraft(self, "ValidationText", InvokeKind.PropertyGet, args, f => Text(f.PropertiesPut.GetValueOrDefault("ValidationText") ?? "")))
        .Get("IsComplex", (self, args) => ForwardOrDraft(self, "IsComplex", InvokeKind.PropertyGet, args, f => Bool(f.Type is >= DbAttachment and <= DbComplexText)))
        .Get("AppendOnly", (self, args) => ForwardOrDraft(self, "AppendOnly", InvokeKind.PropertyGet, args, f => f._appendOnly is { } ao ? Bool(ao) : CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldAppendOnly", "Field.AppendOnly on an unappended draft Field is not recorded"))))
        .Put("AppendOnly", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "AppendOnly", InvokeKind.PropertyPut, args, f => f.SetAppendOnly(val)); })
        .Get("Expression", (self, args) => ForwardOrDraft(self, "Expression", InvokeKind.PropertyGet, args, f => f.PropertiesPut.TryGetValue("Expression", out string? expr) ? Text(expr) : CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldExpression", "Field.Expression on an unappended draft Field is not recorded"))))
        .Get("Scale", (self, args) => ForwardOrDraft(self, "Scale", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldScale", "Field.Scale on an unappended draft Field is not recorded"))))
        .Get("DataUpdatable", (self, args) => ForwardOrDraft(self, "DataUpdatable", InvokeKind.PropertyGet, args, _ => CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldDataUpdatable", "Field.DataUpdatable on an unappended draft Field is not recorded"))))
        .Get("Value", (self, args) => ForwardOrDraft(self, "Value", InvokeKind.PropertyGet, args, f => f.Fail(3219, DaoErrors.InvalidOperation, publishesErrorInfo: true)))
        .Get("ValidateOnSet", (self, args) => ForwardOrDraft(self, "ValidateOnSet", InvokeKind.PropertyGet, args, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("ForeignName", (self, args) => ForwardOrDraft(self, "ForeignName", InvokeKind.PropertyGet, args, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("ComplexType", (self, args) => ForwardOrDraft(self, "ComplexType", InvokeKind.PropertyGet, args, f => f.Fail(3219, DaoErrors.InvalidOperation)))
        .Get("FieldSize", (self, args) => ForwardOrDraft(self, "FieldSize", InvokeKind.PropertyGet, args, f => f.Fail(3267, DaoErrors.RecordsetFieldOnly)))
        .Get("OriginalValue", (self, args) => ForwardOrDraft(self, "OriginalValue", InvokeKind.PropertyGet, args, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("VisibleValue", (self, args) => ForwardOrDraft(self, "VisibleValue", InvokeKind.PropertyGet, args, f => f.Fail(3251, DaoErrors.NotSupportedForType)))
        .Get("Properties", (self, args) =>
        {
            var f = (NewFieldObject)self;
            if (f._attachedField is { } attached && f._properties is { } existing)
            {
                if (f.Invalid)
                {
                    return f.Fail(3420, DaoErrors.ObjectInvalid);
                }
                if (attached.AcquirePropertiesCollection(out CallResult? error) is { } attachedProps)
                {
                    attachedProps.Release();
                    return Object(existing);
                }
                return error!.Value;
            }
            return ForwardOrDraft(self, "Properties", InvokeKind.PropertyGet, args, x => Object(x._properties ??= new PropertiesObject(x, BuiltInProperties.TableDefField(x.Type), new PropertyMutationHost(null, null, null, DetachedAppendErrorSource: "DAO.Property"))));
        })
        .Method("CreateProperty", (self, args) =>
        {
            nint name = args.Length > 0 ? args[0] : 0;
            nint type = args.Length > 1 ? args[1] : 0;
            nint value = args.Length > 2 ? args[2] : 0;
            nint ddl = args.Length > 3 ? args[3] : 0;
            return ForwardOrDraft(self, "CreateProperty", InvokeKind.Method, args, f => PropertyObject.CreateDraft(f.Engine, f.Source, name, type, value, ddl));
        })
        .Put("Type", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "Type", InvokeKind.PropertyPut, args, f => f.SetType(val)); })
        .Put("Attributes", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "Attributes", InvokeKind.PropertyPut, args, f => f.SetAttributes(val)); })
        .Put("DefaultValue", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "DefaultValue", InvokeKind.PropertyPut, args, f => f.Keep("DefaultValue", val, v => Args.TypeOf(v) == VarType.Bstr)); })
        .Put("ValidationRule", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "ValidationRule", InvokeKind.PropertyPut, args, f => f.Keep("ValidationRule", val, v => Args.TypeOf(v) == VarType.Bstr)); })
        .Put("ValidationText", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "ValidationText", InvokeKind.PropertyPut, args, f => f.Keep("ValidationText", val, v => Args.TypeOf(v) == VarType.Bstr)); })
        .Put("Expression", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "Expression", InvokeKind.PropertyPut, args, f => f.Keep("Expression", val, v => Args.TypeOf(v) == VarType.Bstr && (Args.Text(v)?.Length ?? 0) > 0)); })
        .Put("Required", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "Required", InvokeKind.PropertyPut, args, f => f.SetRequired(val)); })
        .Put("AllowZeroLength", (self, args) => { nint val = args[^1]; return ForwardOrDraft(self, "AllowZeroLength", InvokeKind.PropertyPut, args, f => f.SetAllowZeroLength(val)); });

    private readonly bool _isJet4;
    private readonly bool _forAttachedTable;
    private bool _refreshed;
    private int _attributes;
    private short _ordinalPosition;
    private bool _ordinalPositionSet;
    private bool? _appendOnly;
    private DefinitionCollection? _attachedOwner;
    private DefinitionFieldObject? _attachedField;
    private PropertiesObject? _properties;

    internal void MarkRefreshed() => _refreshed = true;

    /// <summary>The draft Fields this field was appended to, or null.</summary>
    public NewFieldsObject? AppendedTo { get; set; }

    /// <summary>True once this field has been appended to an attached TableDef's Fields collection.</summary>
    public bool IsAttached => _attachedField is not null;

    /// <summary>The attached <see cref="DefinitionFieldObject"/> once appended, or null while draft.</summary>
    internal DefinitionFieldObject? AttachedField => _attachedField;

    /// <summary>True when created via attached <c>TableDef.CreateField(name, 20)</c> (dbDecimal).</summary>
    public bool IsAttachedDecimal { get; private set; }

    /// <summary>Distinguishes draft <c>dbBigInt</c> (16 -> draft Type=19) and <c>dbDateTimeExtended</c> (26 -> draft Type=20).</summary>
    internal DraftExtendedKind ExtendedKind { get; private set; }

    /// <summary>Explicit <c>Required</c> put on the draft field, or null if unset.</summary>
    public bool? RequiredPut { get; private set; }

    /// <summary>Explicit <c>AllowZeroLength</c> put on the draft field, or null if unset.</summary>
    public bool? AllowZeroLengthPut { get; private set; }

    /// <summary>Other property puts kept for Append (DefaultValue, ValidationRule, ValidationText), by name.</summary>
    public Dictionary<string, string> PropertiesPut { get; } = [];

    private bool _deleted;

    internal void InvalidateDeleted()
    {
        _deleted = true;
        _attachedField?.InvalidateDeleted();
    }

    public override bool Invalid => _deleted
        || (_attachedOwner is { } owner && owner.Invalid)
        || (_attachedField is { } af && af.Invalid)
        || (AppendedTo is { Invalid: true });

    private static CallResult ForwardOrDraft(ComObject self, string memberName, InvokeKind kind, ReadOnlySpan<nint> args, Func<NewFieldObject, CallResult> draftOp)
    {
        var f = (NewFieldObject)self;
        if (f._attachedField is { } attached)
        {
            return attached.Run(Decl.Member(memberName, kind), args);
        }
        return f.Invalid ? f.Fail(3420, DaoErrors.ObjectInvalid) : draftOp(f);
    }

    protected override Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType)
    {
        if (member.Kind != InvokeKind.PropertyPut)
        {
            return null;
        }
        if (member.Name == "Name")
        {
            return sourceType != VarType.Bstr
                ? Failure.NotImplemented($"Field.Name put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (!IsAttached)
        {
            return member.Name switch
            {
                "OrdinalPosition" when sourceType is not (VarType.I2 or VarType.I4) =>
                    Failure.NotModelled("NotModelled.DraftFieldOrdinalPositionPut", $"Draft Field.OrdinalPosition put of variant type {sourceType} is not recorded"),
                "Attributes" when sourceType is not (VarType.I2 or VarType.I4) =>
                    Failure.NotModelled("NotModelled.DraftFieldProperty", $"Draft Field.Attributes put of variant type {sourceType} is not recorded"),
                "Required" or "AllowZeroLength" when sourceType != VarType.Bool =>
                    Failure.NotModelled("NotModelled.DraftFieldProperty", $"Draft Field.{member.Name} put of variant type {sourceType} is not recorded"),
                "DefaultValue" or "ValidationRule" or "ValidationText" or "Expression" when sourceType != VarType.Bstr =>
                    Failure.NotModelled("NotModelled.DraftFieldProperty", $"Draft Field.{member.Name} put of variant type {sourceType} is not recorded"),
                _ => null,
            };
        }
        if (member.Name == "OrdinalPosition")
        {
            return sourceType is not (VarType.I2 or VarType.I4)
                ? Failure.NotImplemented($"Field.OrdinalPosition put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "AllowZeroLength")
        {
            return sourceType != VarType.Bool
                ? Failure.NotImplemented($"Field.AllowZeroLength put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "Required")
        {
            return sourceType != VarType.Bool
                ? Failure.NotImplemented($"Field.Required put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "DefaultValue")
        {
            return sourceType != VarType.Bstr
                ? Failure.NotImplemented($"Field.DefaultValue put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name == "Expression")
        {
            return sourceType != VarType.Bstr
                ? Failure.NotImplemented($"Field.Expression put of variant type {sourceType} (not recorded)")
                : null;
        }
        if (member.Name is "ValidationRule" or "ValidationText")
        {
            if (sourceType != VarType.Bstr && Invalid)
            {
                return Failure.NotImplemented($"Field.{member.Name} put of variant type {sourceType} on a closed Field (qualified.md r-q37 Open)");
            }
            return sourceType is not (VarType.Bstr or VarType.Null)
                ? Failure.NotImplemented($"Field.{member.Name} put of variant type {sourceType} (qualified.md r-q37 Open)")
                : null;
        }
        return null;
    }

    protected override Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion)
    {
        if (member.Kind != InvokeKind.PropertyPut)
        {
            return null;
        }
        if (!IsAttached && !Invalid && member.Name == "OrdinalPosition"
            && conversion.Reason == ArgumentConversionReason.Overflow
            && conversion.SourceType == VarType.I4)
        {
            // r-q49-dt2-draftprops/draft-props-errors-accdb & r-q49-dt2-draftprops/draft-props-errors-mdb call 108:
            // draft Field.OrdinalPosition = 32768 (VT_I4 overflow into VT_I2) fails DAO 3001 ("Invalid argument.") from DAO.Field with IErrorInfo.
            return Failure.Dao(3001, Source, DaoErrors.InvalidArgument) with { PublishesErrorInfo = true };
        }
        if (IsAttached && !Invalid && member.Name is "ValidationRule" or "ValidationText"
            && conversion.Reason == ArgumentConversionReason.TypeMismatch
            && conversion.SourceType == VarType.Null)
        {
            return Failure.Dao(3421, Source, DaoErrors.ConversionError) with { PublishesErrorInfo = true };
        }
        return null;
    }

    /// <summary>
    /// Shared factory for draft (<c>NewTableDefObject.CreateField</c>) and attached (<c>TableDefObject.CreateField</c>)
    /// fields (r-dao-1-err-1/draft-tabledef-field, r-q46-dao-ddl-multi/cf-*, r-wire/opt-createfield).
    /// </summary>
    public static CallResult Create(EngineState engine, bool forAttachedTable, bool isJet4, nint name, nint type, nint size)
    {
        bool nameOmitted = name == 0 || TypedCall.IsMissing(Args.Cell(name));
        string fieldName;
        if (nameOmitted)
        {
            fieldName = "";
        }
        else if (Args.TypeOf(name) is VarType.Empty or VarType.Null)
        {
            // r-wire/opt-createfield calls 95, 101: draft CreateField(VT_EMPTY) and CreateField(VT_NULL)
            // fail DAO 3001 ("Invalid argument.") from DAO.TableDef without IErrorInfo.
            return forAttachedTable
                ? CallResult.Fail(Failure.NotModelled("NotModelled.DaoAttachedCreateFieldArgType", $"attached TableDef.CreateField Name with {Args.TypeOf(name)} is not recorded"))
                : CallResult.Fail(Failure.Dao(3001, "DAO.TableDef", DaoErrors.InvalidArgument));
        }
        else
        {
            fieldName = Args.Text(name) ?? "";
        }
        if (fieldName.Length > 64)
        {
            // r-q-cat-txn-lock/cat-b-names-fields-indexes-relations call 114: attached ACCDB TableDef.CreateField with a
            // >64-character name fails DAO 3001 ("Invalid argument.") from DAO.TableDef without IErrorInfo.
            return forAttachedTable && !isJet4
                ? CallResult.Fail(Failure.Dao(3001, "DAO.TableDef", DaoErrors.InvalidArgument))
                : CallResult.Fail(Failure.NotModelled(
                    "NotModelled.DaoCreateFieldNameOver64",
                    $"CreateField with a >64-character name ({(forAttachedTable ? "attached" : "draft")}, {(isJet4 ? "Jet 4 MDB" : "ACCDB")}) is not recorded"));
        }

        bool typeOmitted = type == 0 || TypedCall.IsMissing(Args.Cell(type));
        int? fieldType;
        if (typeOmitted)
        {
            fieldType = 0;
        }
        else if (Args.TypeOf(type) is VarType.Empty or VarType.Null)
        {
            // r-wire/opt-createfield calls 17, 23, 71: draft CreateField with VT_EMPTY or VT_NULL Type
            // fails DAO 3421 ("Data type conversion error.") from DAO.TableDef without IErrorInfo.
            return forAttachedTable
                ? CallResult.Fail(Failure.NotModelled("NotModelled.DaoAttachedCreateFieldArgType", $"attached TableDef.CreateField Type with {Args.TypeOf(type)} is not recorded"))
                : CallResult.Fail(Failure.Dao(3421, "DAO.TableDef", DaoErrors.ConversionError));
        }
        else
        {
            fieldType = Args.Int32(type, null);
            if (fieldType is null && !forAttachedTable && Args.TypeOf(type) == VarType.Bstr)
            {
                // r-q49-dt2-draftprops/draft-props-errors-accdb & r-q49-dt2-draftprops/draft-props-errors-mdb call 73:
                // draft CreateField("B2", "bad") fails DAO 3421 ("Data type conversion error.") from DAO.TableDef without IErrorInfo.
                return CallResult.Fail(Failure.Dao(3421, "DAO.TableDef", DaoErrors.ConversionError));
            }
        }

        bool sizeOmitted = size == 0 || TypedCall.IsMissing(Args.Cell(size));
        int? fieldSize;
        if (sizeOmitted)
        {
            fieldSize = 0;
        }
        else if (Args.TypeOf(size) is VarType.Empty or VarType.Null)
        {
            // r-wire/opt-createfield calls 41, 47: draft CreateField with VT_EMPTY or VT_NULL Size
            // fails DAO 3421 ("Data type conversion error.") from DAO.TableDef without IErrorInfo.
            return forAttachedTable
                ? CallResult.Fail(Failure.NotModelled("NotModelled.DaoAttachedCreateFieldArgType", $"attached TableDef.CreateField Size with {Args.TypeOf(size)} is not recorded"))
                : CallResult.Fail(Failure.Dao(3421, "DAO.TableDef", DaoErrors.ConversionError));
        }
        else
        {
            fieldSize = Args.Int32(size, null);
            if (fieldSize is null && !forAttachedTable && Args.TypeOf(size) == VarType.Bstr)
            {
                // r-q49-dt2-draftprops/draft-props-errors-accdb & r-q49-dt2-draftprops/draft-props-errors-mdb call 83:
                // draft CreateField("B4", 10, "bad") fails DAO 3421 ("Data type conversion error.") from DAO.TableDef without IErrorInfo.
                return CallResult.Fail(Failure.Dao(3421, "DAO.TableDef", DaoErrors.ConversionError));
            }
        }

        if (fieldType is not int t || fieldSize is not int s)
        {
            return CallResult.Fail(Failure.NotImplemented("CreateField with a Type or Size that does not convert to a number"));
        }
        if (t == 9999 || (!forAttachedTable && t == -1))
        {
            // r-dao-1-err-1/draft-tabledef-field (9999), r-q49-dt2-draftprops/draft-props-errors-accdb & r-q49-dt2-draftprops/draft-props-errors-mdb call 68 (-1 on draft):
            // invalid field type fails DAO 3259 ("Invalid field data type.") from DAO.Field without IErrorInfo.
            return CallResult.Fail(Failure.Dao(3259, "DAO.Field", DaoErrors.InvalidFieldType));
        }
        if (t is >= 101 and <= 109)
        {
            if (forAttachedTable && !isJet4)
            {
                // evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb calls 26-34;
                // evidence/r-q68-ready-gate/edit-pub-and-cx-history-persist-accdb (50cf0fcf65.a1 calls 84-89);
                // evidence/r-fix-cat-txn/create-cx-types-accdb (4bc0cb15ada7):
                // attached CreateField(name, 101..109) on ACCDB returns a draft Field (Type=101..109, Size=4, Attributes=0)
                // ready for TableDef.Fields.Append.
                var cxField = new NewFieldObject(engine, fieldName, (short)t, size: 4, isAttachedDecimal: false, forAttachedTable: forAttachedTable);
                CallResult cxResult = Object(cxField);
                cxField.Release();
                return cxResult;
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.DaoCreateFieldComplexType", $"TableDef.CreateField of complex DAO type {t} (101..109) is not modelled"));
        }
        if (t == DbBigInt)
        {
            if (forAttachedTable)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.DaoAttachedCreateFieldBigInt", "attached TableDef.CreateField of dbBigInt (16) is not recorded (only draft CreateField is recorded in evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb)"));
            }
            if (isJet4)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.DaoCreateFieldBigIntMdb", "draft TableDef.CreateField of dbBigInt (16) on Jet 4 MDB is not recorded (only ACCDB is recorded in evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb)"));
            }
            // evidence/r-q47-bigint-expr-edges/bi-dao-createfield-addnew-accdb:
            // draft CreateField("B", 16) returns a draft Field with Type=19, Size=8, Attributes=0 before Append.
            var biField = new NewFieldObject(engine, fieldName, type: 19, size: 8, isAttachedDecimal: false, extendedKind: DraftExtendedKind.BigInt, forAttachedTable: forAttachedTable);
            CallResult biResult = Object(biField);
            biField.Release();
            return biResult;
        }
        if (t == DbDateTimeExtended)
        {
            if (forAttachedTable)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.DaoAttachedCreateFieldDateTime2", "attached TableDef.CreateField of dbDateTimeExtended (26) is not recorded (only draft CreateField is recorded in evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb)"));
            }
            if (isJet4)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.DaoCreateFieldDateTime2Mdb", "draft TableDef.CreateField of dbDateTimeExtended (26) on Jet 4 MDB is not recorded (only ACCDB is recorded in evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb)"));
            }
            // evidence/r-q49-dt2-draftprops/dt2-dao-createfield-addnew-accdb:
            // draft CreateField("D", 26) returns a draft Field with Type=20, Size=42, Attributes=0 before Append.
            var dt2Field = new NewFieldObject(engine, fieldName, type: 20, size: 42, isAttachedDecimal: false, extendedKind: DraftExtendedKind.DateTime2, forAttachedTable: forAttachedTable);
            CallResult dt2Result = Object(dt2Field);
            dt2Field.Release();
            return dt2Result;
        }
        if (t == DbDecimal)
        {
            // evidence/r-q46-dao-ddl-multi/cf-attached-decimal-accdb, cf-attached-decimal-mdb,
            // evidence/r-q53-conv-abspos-subq-loc/dao-draft-decimal-accdb, dao-draft-decimal-mdb:
            // both draft and attached CreateField(name, 20[, 16]) return a draft Field with Type=16, Size=8, Attributes=0.
            var decField = new NewFieldObject(engine, fieldName, type: DbBigInt, size: 8, isAttachedDecimal: true, isJet4: isJet4, forAttachedTable: forAttachedTable);
            CallResult decResult = Object(decField);
            decField.Release();
            return decResult;
        }
        int resolvedSize;
        switch (t)
        {
            case 0:
                // r-wire/opt-createfield calls 65-69: omitted Type (0) keeps Size = 0 even when Size = 20 is supplied.
                if (!typeOmitted && !sizeOmitted && s != 0)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.DaoCreateFieldExplicitZeroTypeSize",
                        $"TableDef.CreateField with explicit Type = 0 and non-zero Size = {s} is not recorded"));
                }
                resolvedSize = 0;
                break;
            case DbBoolean:
            case DbByte:
                resolvedSize = 1;
                break;
            case DbInteger:
                resolvedSize = 2;
                break;
            case DbLong:
            case DbSingle:
                resolvedSize = 4;
                break;
            case DbCurrency:
            case DbDouble:
            case DbDate:
                resolvedSize = 8;
                break;
            case DbBinary:
                resolvedSize = sizeOmitted ? 0 : s;
                break;
            case DbText:
                // evidence/r-q46-dao-ddl-multi/cf-text-default-accdb: omitted Size reads 0 on draft, writes 0x01FE (255 chars).
                resolvedSize = sizeOmitted ? 0 : s;
                break;
            case DbLongBinary:
            case DbMemo:
                resolvedSize = 0;
                break;
            case DbGUID:
                resolvedSize = 16;
                break;
            default:
                return CallResult.Fail(Failure.NotModelled("NotModelled.DaoCreateFieldType", $"CreateField of DAO type {t} is not recorded"));
        }
        var field = new NewFieldObject(engine, fieldName, (short)t, resolvedSize, isAttachedDecimal: false, isJet4: isJet4, forAttachedTable: forAttachedTable);
        CallResult result = Object(field);
        field.Release();
        return result;
    }

    public NewField? ToNewField(bool forAttachedTable, out string? notWritten, out string? notModelledCode, bool targetIsJet4 = false, bool targetIsExclusive = false)
    {
        notWritten = null;
        notModelledCode = null;
        if (forAttachedTable && _ordinalPositionSet)
        {
            notModelledCode = "NotModelled.DraftFieldOrdinalPositionAppend";
            notWritten = $"Fields.Append of field '{Name}' with explicit OrdinalPosition={_ordinalPosition} on an attached TableDef is not recorded (draft TableDefs.Append is recorded in r-q49-dt2-draftprops/draft-field-attrs-ordpos-*)";
            return null;
        }
        short? ordinalPosition = !forAttachedTable && _ordinalPositionSet ? _ordinalPosition : null;
        if (forAttachedTable && PropertiesPut.Count > 0)
        {
            // r-cplx-rebuild/calc-admission, r-fix-cat-txn/calc-admission-refreshed, r-cplx-rebuild/create-cx-calc:
            // Expression put is admitted on attached TableDef.Fields.Append; other draft properties remain refused.
            string[] unrecorded = [.. PropertiesPut.Keys.Where(k => !string.Equals(k, "Expression", StringComparison.Ordinal))];
            if (unrecorded.Length > 0)
            {
                notWritten = $"Fields.Append of a field with {string.Join(", ", unrecorded)} put (not written yet: W-07/native-metadata-write)";
                return null;
            }
        }
        foreach (string key in PropertiesPut.Keys)
        {
            if (key is not ("DefaultValue" or "ValidationRule" or "ValidationText" or "Expression"))
            {
                notWritten = $"TableDefs.Append of a field with {key} put (not written yet: W-07/native-metadata-write)";
                return null;
            }
        }
        string? defaultValue = PropertiesPut.GetValueOrDefault("DefaultValue");
        string? validationRule = PropertiesPut.GetValueOrDefault("ValidationRule");
        string? validationText = PropertiesPut.GetValueOrDefault("ValidationText");
        string? expression = PropertiesPut.GetValueOrDefault("Expression");
        bool isAutoIncr = (_attributes & 16) != 0;
        if (!forAttachedTable)
        {
            if (isAutoIncr && (IsAttachedDecimal || Type is not (DbLong or DbGUID or DbText)))
            {
                notModelledCode = "NotModelled.DraftFieldAutoIncrInvalidTypeAppend";
                notWritten = $"TableDefs.Append of a field of DAO type {Type} with dbAutoIncrField (16) is not recorded (Text DAO 3001 is recorded in r-q49-dt2-draftprops/draft-props-errors-*)";
                return null;
            }
            // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 seq 124, 144, 169, 194, 229, 249, 269, 294),
            // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 186, 200, 212[0].3, 304, 308, 316[0].3):
            // ACCDB (shared or exclusive) and shared Jet 4 MDB same-format draft dbLong with Attributes = 17 (dbFixedField | dbAutoIncrField)
            // lower to AutoNumber (NewFieldType.Counter); exclusive Jet 4 MDB stays refused by name.
            bool allowedDraftAttrs = _attributes == 0
                || (!IsAttachedDecimal && _attributes == 16 && Type is DbLong or DbGUID or DbText)
                || (!IsAttachedDecimal && _isJet4 == targetIsJet4 && (!targetIsJet4 || !targetIsExclusive) && _attributes == 17 && Type == DbLong)
                || (!IsAttachedDecimal && _attributes == 1 && Type == DbLong)
                || (!IsAttachedDecimal && _attributes == 2 && Type == DbText);
            if (!allowedDraftAttrs)
            {
                notModelledCode = "NotModelled.DraftFieldAttributesAppend";
                notWritten = $"TableDefs.Append of field '{Name}' (DAO type {Type}) with Attributes={_attributes} is not recorded";
                return null;
            }
        }
        else
        {
            if (isAutoIncr)
            {
                notWritten = "attached TableDef.Fields.Append of an AutoNumber (dbAutoIncrField) field is not recorded";
                return null;
            }
            if (_attributes != 0)
            {
                notModelledCode = "NotModelled.AttachedFieldAttributesAppend";
                notWritten = $"attached TableDef.Fields.Append of field '{Name}' with explicit Attributes={_attributes} is not recorded";
                return null;
            }
        }
        if (IsAttachedDecimal)
        {
            if (AllowZeroLengthPut == true)
            {
                notWritten = $"{(forAttachedTable ? "attached TableDef.Fields.Append" : "TableDefs.Append")} of dbDecimal with AllowZeroLength=True is not recorded";
                return null;
            }
            return new NewField(
                Name,
                NewFieldType.Decimal,
                Precision: 38,
                Scale: 0,
                Required: RequiredPut ?? false,
                DefaultValue: defaultValue,
                ValidationRule: validationRule,
                ValidationText: validationText,
                Expression: expression,
                OrdinalPosition: ordinalPosition);
        }

        bool required = RequiredPut ?? false;
        bool azl = AllowZeroLengthPut ?? false;
        if (ExtendedKind == DraftExtendedKind.BigInt)
        {
            if (forAttachedTable)
            {
                notWritten = "attached TableDef.Fields.Append of dbBigInt is not recorded";
                return null;
            }
            return new NewField(Name, NewFieldType.BigInt, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
        }
        if (ExtendedKind == DraftExtendedKind.DateTime2)
        {
            if (forAttachedTable)
            {
                notWritten = "attached TableDef.Fields.Append of dbDateTimeExtended is not recorded";
                return null;
            }
            return new NewField(Name, NewFieldType.DateTime2, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
        }
        switch (Type)
        {
            case DbBoolean:
                return new NewField(Name, NewFieldType.YesNo, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbByte:
                return new NewField(Name, NewFieldType.Byte, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbInteger:
                return new NewField(Name, NewFieldType.Short, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbLong:
                return new NewField(Name, isAutoIncr ? NewFieldType.Counter : NewFieldType.Long, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbCurrency:
                return new NewField(Name, NewFieldType.Currency, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbSingle:
                return new NewField(Name, NewFieldType.Single, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbDouble:
                return new NewField(Name, NewFieldType.Double, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbDate:
                return new NewField(Name, NewFieldType.DateTime, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbBinary:
                return new NewField(Name, NewFieldType.VarBinary, Size: Size, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbText:
                return new NewField(Name, NewFieldType.Text, Size: Size == 0 ? 255 : Size, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, AutoIncr: isAutoIncr, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbLongBinary:
                return new NewField(Name, NewFieldType.Ole, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, OrdinalPosition: ordinalPosition);
            case DbMemo:
                return new NewField(Name, NewFieldType.Memo, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, Expression: expression, AppendOnly: _appendOnly ?? false, OrdinalPosition: ordinalPosition);
            case DbAttachment:
            case DbComplexByte:
            case DbComplexInteger:
            case DbComplexLong:
            case DbComplexSingle:
            case DbComplexDouble:
            case DbComplexGUID:
            case DbComplexDecimal:
            case DbComplexText:
                if (!forAttachedTable)
                {
                    notWritten = $"TableDefs.Append of complex DAO type {Type} is not recorded";
                    return null;
                }
                return new NewField(
                    Name,
                    Type switch
                    {
                        DbComplexByte => NewFieldType.ComplexByte,
                        DbComplexInteger => NewFieldType.ComplexShort,
                        DbComplexLong => NewFieldType.ComplexLong,
                        DbComplexSingle => NewFieldType.ComplexSingle,
                        DbComplexDouble => NewFieldType.ComplexDouble,
                        DbComplexGUID => NewFieldType.ComplexGuid,
                        DbComplexDecimal => NewFieldType.ComplexDecimal,
                        DbComplexText => NewFieldType.ComplexText,
                        _ => NewFieldType.Attachment,
                    },
                    Required: required,
                    AllowZeroLength: azl,
                    DefaultValue: defaultValue,
                    ValidationRule: validationRule,
                    ValidationText: validationText,
                    Expression: expression);
            case DbGUID:
                return new NewField(Name, NewFieldType.Guid, Required: required, AllowZeroLength: azl, DefaultValue: defaultValue, ValidationRule: validationRule, ValidationText: validationText, AutoIncr: isAutoIncr, Expression: expression, OrdinalPosition: ordinalPosition);
            default:
                notWritten = $"{(forAttachedTable ? "Fields.Append" : "TableDefs.Append")} of a field of DAO type {Type}";
                return null;
        }
    }

    /// <summary>Bind this Field to its persisted column after an attached <c>TableDef.Fields.Append</c> succeeds.</summary>
    public void Attach(TableDefObject table, DefinitionCollection owner, ColumnDescriptor column, int ordinal, int? cachedComplexDaoType = null)
    {
        _attachedOwner = owner;
        _attachedField = new DefinitionFieldObject(owner, table, column, indexColumn: null, ordinal, cachedComplexDaoType: cachedComplexDaoType);
        _properties?.SetForwardTarget(() => _attachedField is { } fld
            ? (fld.AcquirePropertiesCollection(out CallResult? err), err)
            : (null, null));
    }

    private CallResult SetType(nint value)
    {
        VarType vt = Args.TypeOf(value);
        if (vt is not (VarType.I2 or VarType.I4) || Args.Int32(value, null) is not int typeVal)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldType", $"a draft field's Type put of a {vt} value (integer dbLong, dbText, and dbMemo are accepted)"));
        }
        if (AppendedTo is not null)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldType", "Field.Type put after draft Fields.Append is not recorded"));
        }
        if (!_forAttachedTable && !_isJet4 && typeVal == 999)
        {
            // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 call 190):
            // invalid ACCDB draft Field.Type = 999 pre-Fields.Append fails DAO 3259 ("Invalid field data type.") from DAO.Field without IErrorInfo.
            return Fail(3259, DaoErrors.InvalidFieldType);
        }
        bool allowedTarget = typeVal is DbLong or DbText
            || (!_forAttachedTable && typeVal == DbMemo);
        if (!allowedTarget)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldType", $"a draft field's Type put of {typeVal.ToString(System.Globalization.CultureInfo.InvariantCulture)} (dbLong, dbText, and draft dbMemo are accepted)"));
        }
        short newType = (short)typeVal;
        // BUG-CRB-090 + evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 178-180, 299-301):
        // keep draft Size aligned with CreateField's recorded defaults when Type changes (dbLong -> 4, dbText/dbMemo -> 0).
        if (newType == DbLong)
        {
            Size = 4;
        }
        else if ((newType == DbText && Type != DbText) || newType == DbMemo)
        {
            Size = 0;
        }
        Type = newType;
        IsAttachedDecimal = false;
        ExtendedKind = DraftExtendedKind.None;
        _properties?.RefreshBuiltInFieldType(newType);
        return CallResult.Nothing;
    }

    private CallResult SetSize(nint value)
    {
        // evidence/r-q102-ready-gate/ddl-txn-overlay-inuse-and-draft-props-accdb-mdb (6ca1ce97e1.a1 calls 175, 177, 180, 182, 188, 298, 301):
        // - ACCDB draft TableDef Field: positive integer Size on dbText (pre- or post-Fields.Append, including >255 until TableDefs.Append)
        //   and on dbLong pre-Fields.Append (Size=8 accepted, persists as 4).
        // - Jet 4 MDB draft TableDef Field: positive integer Size <= 255 on dbText pre-Fields.Append.
        VarType vt = Args.TypeOf(value);
        if (!_forAttachedTable
            && vt is VarType.I2 or VarType.I4
            && Args.Int32(value, null) is int sizeVal
            && sizeVal > 0
            && !IsAttachedDecimal
            && ExtendedKind == DraftExtendedKind.None)
        {
            bool recorded = !_isJet4
                ? (Type == DbText || (Type == DbLong && AppendedTo is null))
                : (Type == DbText && AppendedTo is null && sizeVal <= 255);
            if (recorded)
            {
                Size = sizeVal;
                return CallResult.Nothing;
            }
        }
        return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldSizePut", "Field.Size put on an unappended draft Field is not recorded"));
    }

    private CallResult SetAttributes(nint value)
    {
        if (Args.Int32(value, null) is not int attrs)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldProperty", $"a draft field's Attributes put of a {Args.TypeOf(value)} value is not recorded"));
        }
        // r-q49-dt2-draftprops/draft-field-attrs-ordpos-accdb & r-q49-dt2-draftprops/draft-field-attrs-ordpos-mdb #12, #21, #30 (16, 1, 2);
        // r-q49-dt2-draftprops/draft-props-errors-accdb & r-q49-dt2-draftprops/draft-props-errors-mdb #93, #98, #137 (-1, 9999, 16 on Text):
        // draft Field.Attributes accepts any Int32 and reads it back verbatim until TableDefs.Append.
        _attributes = attrs;
        return CallResult.Nothing;
    }

    private CallResult SetOrdinalPosition(nint value)
    {
        if (Args.Int32(value, null) is not int pos)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldOrdinalPositionPut", $"a draft field's OrdinalPosition put of a {Args.TypeOf(value)} value is not recorded"));
        }
        if (pos > short.MaxValue)
        {
            // r-q49-dt2-draftprops/draft-props-errors-accdb & r-q49-dt2-draftprops/draft-props-errors-mdb call 108:
            // draft Field.OrdinalPosition = 32768 fails DAO 3001 ("Invalid argument.") from DAO.Field with IErrorInfo and keeps prior value.
            return Fail(3001, DaoErrors.InvalidArgument, publishesErrorInfo: true);
        }
        if (pos < short.MinValue)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldOrdinalPositionPut", $"a draft field's OrdinalPosition put of negative Int16 overflow {pos} is not recorded"));
        }
        if (pos < 0)
        {
            // r-q49-dt2-draftprops/draft-props-errors-accdb & r-q49-dt2-draftprops/draft-props-errors-mdb call 103:
            // draft Field.OrdinalPosition = -1 fails DAO 3219 ("Invalid operation.") from DAO.Field without IErrorInfo and keeps prior value.
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        // r-q49-dt2-draftprops/draft-field-attrs-ordpos-accdb & r-q49-dt2-draftprops/draft-field-attrs-ordpos-mdb calls 51, 60, 68, 88, 95:
        // non-negative Int16 OrdinalPosition is stored and read back verbatim.
        _ordinalPosition = (short)pos;
        _ordinalPositionSet = true;
        return CallResult.Nothing;
    }

    private CallResult SetAppendOnly(nint value)
    {
        if (Args.TypeOf(value) != VarType.Bool)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldProperty", $"a draft field's AppendOnly put of a {Args.TypeOf(value)} value is not recorded"));
        }
        bool appendOnly = Args.Bool(value, omitted: false)!.Value;
        if (!appendOnly || Type != DbMemo)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldProperty", $"a draft field's AppendOnly put of {appendOnly} on DAO type {Type} is not recorded (only AppendOnly=True on dbMemo is recorded in evidence/r-q63-ready-gate/complex-fields-and-column-history-accdb)"));
        }
        _appendOnly = true;
        return CallResult.Nothing;
    }

    private CallResult SetRequired(nint value)
    {
        if (IsAttached)
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (Args.TypeOf(value) != VarType.Bool)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldProperty", $"a draft field's Required put of a {Args.TypeOf(value)} value is not recorded"));
        }
        RequiredPut = Args.Bool(value, omitted: false)!.Value;
        return CallResult.Nothing;
    }

    private CallResult SetAllowZeroLength(nint value)
    {
        if (IsAttached)
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (Args.TypeOf(value) != VarType.Bool)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldProperty", $"a draft field's AllowZeroLength put of a {Args.TypeOf(value)} value is not recorded"));
        }
        bool azl = Args.Bool(value, omitted: false)!.Value;
        if ((IsAttachedDecimal || Type == DbLong) && azl)
        {
            // evidence/r-q53-conv-abspos-subq-loc/dao-draft-decimal-accdb, dao-draft-decimal-mdb call 99 (dbDecimal),
            // evidence/r-q49-dt2-draftprops/draft-props-errors-accdb, draft-props-errors-mdb calls 88, 118 (dbLong):
            // AllowZeroLength = True fails 3219 from DAO.Field without IErrorInfo and stays False.
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (azl && Type is not (DbText or DbMemo))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldAllowZeroLengthType", $"a draft field's AllowZeroLength = True on DAO type {Type} is not recorded"));
        }
        AllowZeroLengthPut = azl;
        return CallResult.Nothing;
    }

    private CallResult PutDraftName(nint valueArg)
    {
        VarType vt = Args.TypeOf(valueArg);
        if (vt != VarType.Bstr)
        {
            return CallResult.Fail(Failure.NotImplemented($"Draft Field.Name put of variant type {vt} (not recorded)"));
        }
        Name = Args.Text(valueArg) ?? "";
        return CallResult.Nothing;
    }

    private CallResult Keep(string name, nint value, Func<nint, bool> recorded)
    {
        if (IsAttached)
        {
            return Fail(3219, DaoErrors.InvalidOperation);
        }
        if (!recorded(value))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.DraftFieldProperty", $"a draft field's {name} put of a {Args.TypeOf(value)} value or one not recorded (r-cat-1b/create-props)"));
        }
        PropertiesPut[name] = Args.Text(value) ?? "";
        return CallResult.Nothing;
    }

    public NewFieldObject(EngineState engine, string name, short type, int size, bool isAttachedDecimal = false, DraftExtendedKind extendedKind = DraftExtendedKind.None, bool isJet4 = false, bool forAttachedTable = false)
        : base(Decl, Vtable, engine, "DAO.Field")
    {
        _isJet4 = isJet4;
        _forAttachedTable = forAttachedTable;
        Name = name;
        Type = type;
        Size = size;
        IsAttachedDecimal = isAttachedDecimal;
        ExtendedKind = extendedKind;
    }

    public string Name { get; private set; }

    public short Type { get; private set; }

    public int Size { get; private set; }

    protected override OperationTable Table => Operations;

    protected override void OnFinalRelease()
    {
        MarkFinalReleased();
        _properties?.DetachOwner();
        _properties?.Release();
        _properties = null;
        if (_attachedOwner is not null)
        {
            _attachedOwner.Released(this);
            _attachedOwner = null;
        }
        if (_attachedField is not null)
        {
            _attachedField.Release();
            _attachedField = null;
        }
    }
}
