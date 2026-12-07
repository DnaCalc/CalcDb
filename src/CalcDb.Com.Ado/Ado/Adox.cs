using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Ado;

internal static class AdoxRegistration
{
    internal static InterfaceDecl Use(InterfaceDecl declaration)
    {
        DeclarationIndex.RegisterCompanion(AdoxTypes.Library);
        return declaration;
    }

    internal static unsafe bool IsIntegerVariant(nint arg)
    {
        if (arg == 0)
        {
            return false;
        }
        NativeVariant raw = ByRefValues.Dereference(Args.Cell(arg));
        return raw.Type is VarType.I2 or VarType.I4 or VarType.I1 or VarType.UI1 or VarType.UI2 or VarType.UI4 or VarType.I8 or VarType.UI8;
    }
}

/// <summary>
/// Minimal ADOX.Catalog implementation supporting ActiveConnection, Tables, and Tables.Append for ACCDB
/// (evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb 4081d67d77.a1 calls 21-67).
/// </summary>
internal sealed unsafe class AdoxCatalogObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Catalog);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Tables", static (self, _) => ((AdoxCatalogObject)self).GetTables())
        .Get("ActiveConnection", static (self, _) => ((AdoxCatalogObject)self).GetActiveConnection())
        .Put("ActiveConnection", static (self, args) => ((AdoxCatalogObject)self).PutActiveConnection(args[0]))
        .PutRef("ActiveConnection", static (self, args) => ((AdoxCatalogObject)self).PutActiveConnection(args[0]));

    private ConnectionObject? _activeConnection;
    private AdoxTablesObject? _tables;

    private AdoxCatalogObject() : base(Decl, Vtable, "ADOX.Catalog")
    {
    }

    public static int Create(HostBinding binding, nint outer, in Guid iid, nint* result) =>
        Publish(new AdoxCatalogObject(), outer, iid, result);

    protected override OperationTable Table => Operations;

    internal ConnectionObject? ActiveConnection => _activeConnection;

    private CallResult GetTables()
    {
        _tables ??= new AdoxTablesObject(this);
        return Object(_tables);
    }

    private CallResult GetActiveConnection() =>
        _activeConnection is { } cn ? Object(cn) : CallResult.Of(OwnedVariant.Empty());

    private CallResult PutActiveConnection(nint arg)
    {
        if (arg == 0 || (AdoArgs.IsObject(arg) && Args.Cell(arg)->Pointer == 0))
        {
            _activeConnection?.Release();
            _activeConnection = null;
            return CallResult.Nothing;
        }
        if (AdoArgs.ObjectOf<ConnectionObject>(arg) is not { } connection)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogConnectionString",
                "ADOX.Catalog.ActiveConnection with a connection string or foreign connection is not recorded"));
        }
        if (!connection.IsOpen || connection.IsPersistenceOpen || connection.OpenSession is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogClosedConnection",
                "ADOX.Catalog.ActiveConnection on a closed or MSPersist Connection is not recorded"));
        }
        connection.AddRef();
        _activeConnection?.Release();
        _activeConnection = connection;
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        _tables?.InvalidateOwner();
        _tables?.Release();
        _tables = null;
        _activeConnection?.Release();
        _activeConnection = null;
        base.OnFinalRelease();
    }
}

/// <summary>ADOX.Tables collection on <see cref="AdoxCatalogObject"/>.</summary>
internal sealed unsafe class AdoxTablesObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Tables);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", static (self, _) => ((AdoxTablesObject)self).GetCount())
        .Method("Refresh", static (self, _) => ((AdoxTablesObject)self).Refresh())
        .Get("Item", static (self, args) => ((AdoxTablesObject)self).Item(args[0]))
        .Method("Append", static (self, args) => ((AdoxTablesObject)self).Append(args[0]));

    private AdoxCatalogObject? _catalog;

    public AdoxTablesObject(AdoxCatalogObject catalog) : base(Decl, Vtable, "ADOX.Tables")
    {
        _catalog = catalog;
    }

    protected override OperationTable Table => Operations;

    internal void InvalidateOwner() => _catalog = null;

    private AdoOpenSession? ActiveSession(out Failure? refusal)
    {
        if (_catalog is null || _catalog.ActiveConnection is not { IsOpen: true, OpenSession: { } session })
        {
            refusal = Failure.NotModelled(
                "NotModelled.AdoxNoActiveConnection",
                "ADOX.Tables requires an open CalcDb ADODB.Connection assigned to Catalog.ActiveConnection");
            return null;
        }
        refusal = null;
        return session;
    }

    private static List<CatalogEntry> UserTables(AdoOpenSession session) =>
        [.. session.Catalog.LocalTables(session.Format).Where(static e =>
            !e.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase)
            && !e.Name.StartsWith('~'))];

    private CallResult GetCount()
    {
        if (ActiveSession(out Failure? refusal) is not { } session)
        {
            return CallResult.Fail(refusal!);
        }
        return Int32(UserTables(session).Count);
    }

    private CallResult Refresh()
    {
        if (ActiveSession(out Failure? refusal) is null)
        {
            return CallResult.Fail(refusal!);
        }
        return CallResult.Nothing;
    }

    private CallResult Item(nint arg)
    {
        if (ActiveSession(out Failure? refusal) is not { } session)
        {
            return CallResult.Fail(refusal!);
        }
        List<CatalogEntry> tables = UserTables(session);
        CatalogEntry? target = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < tables.Count)
            {
                target = tables[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            target = tables.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxTablesItemMissing",
                "ADOX.Tables.Item not found or unrecorded index form"));
        }
        var table = new AdoxTableObject(target.Name, _catalog);
        if (session.Definition(target, out _) is { } def)
        {
            foreach (ColumnDescriptor col in def.Columns)
            {
                int dataType = col.TypeCode switch
                {
                    NativeTypes.Long => 3,
                    NativeTypes.Text => 202,
                    NativeTypes.Guid => 72,
                    _ => 0,
                };
                bool nullable = (col.Flags & 0x02) != 0;
                table.PopulateExistingColumn(col.Name, dataType, col.TypeCode == NativeTypes.Text ? col.Length / 2 : 0, col.IsAutoNumber, !nullable);
            }
        }
        CallResult res = Object(table);
        table.Release();
        return res;
    }

    private CallResult Append(nint arg)
    {
        if (ActiveSession(out Failure? refusal) is not { } session)
        {
            return CallResult.Fail(refusal!);
        }
        if (Args.ObjectOf<AdoxTableObject>(arg) is not { } draft)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxTablesAppendArgument",
                "ADOX.Tables.Append with a non-Table object is not recorded"));
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxReadOnly",
                "ADOX.Tables.Append on a read-only Connection is not recorded"));
        }
        if (!session.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxNonAccdb",
                "ADOX.Tables.Append on a non-ACCDB file is not recorded"));
        }
        if (session.Transactions.Depth != 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxInsideTransaction",
                "ADOX.Tables.Append inside a transaction is not recorded"));
        }
        if (draft.ColumnsCollection.Count == 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxEmptyTable",
                "ADOX.Tables.Append with zero columns is not recorded"));
        }
        var fields = new NewField[draft.ColumnsCollection.Count];
        for (int i = 0; i < draft.ColumnsCollection.Count; i++)
        {
            if (draft.ColumnsCollection[i].ToNewField(out string? notModelled) is not { } field)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxColumn", notModelled!));
            }
            fields[i] = field;
        }
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.SchemaWriter",
                writerFailure ?? "SchemaWriter unavailable"));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        var request = new CreateTableRequest(draft.TableName, fields, SchemaRoute.Ado, IsAdox: true);
        SchemaOutcome outcome = writer.CreateTable(session.Transactions, request, nowBits, nowBits);
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCreateTableRefused",
                refused.NotWritten ?? $"ADOX table '{draft.TableName}' refused with ACE error {refused.Error}"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCreateTableAcceptedError",
                mutErr.Describe()));
        }
        return CallResult.Nothing;
    }
}

/// <summary>ADOX.Table object (coclass CLSID {00000609-0000-0010-8000-00AA006D2EA4}, default interface _Table).</summary>
internal sealed unsafe class AdoxTableObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Table);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Columns", static (self, _) => ((AdoxTableObject)self).GetColumns())
        .Get("Name", static (self, _) => Text(((AdoxTableObject)self).TableName))
        .Put("Name", static (self, args) => ((AdoxTableObject)self).PutName(args[0]))
        .Get("Type", static (_, _) => Text("TABLE"))
        .Get("ParentCatalog", static (self, _) => ((AdoxTableObject)self).GetParentCatalog())
        .Put("ParentCatalog", static (self, args) => ((AdoxTableObject)self).PutParentCatalog(args[0]))
        .PutRef("ParentCatalog", static (self, args) => ((AdoxTableObject)self).PutParentCatalog(args[0]));

    private readonly AdoxColumnsObject _columns;
    private AdoxCatalogObject? _parentCatalog;
    private string _name;

    public AdoxTableObject(string name = "", AdoxCatalogObject? parentCatalog = null) : base(Decl, Vtable, "ADOX.Table")
    {
        _name = name;
        _parentCatalog = parentCatalog;
        _parentCatalog?.AddRef();
        _columns = new AdoxColumnsObject(this);
    }

    public static int Create(HostBinding binding, nint outer, in Guid iid, nint* result) =>
        Publish(new AdoxTableObject(), outer, iid, result);

    protected override OperationTable Table => Operations;

    internal string TableName => _name;

    internal AdoxCatalogObject? ParentCatalog => _parentCatalog;

    internal IReadOnlyList<AdoxColumnObject> ColumnsCollection => _columns.Items;

    internal void PopulateExistingColumn(string name, int dataType, int definedSize, bool autoIncrement, bool required) =>
        _columns.PopulateExisting(name, dataType, definedSize, autoIncrement, required);

    private CallResult GetColumns() => Object(_columns);

    private CallResult PutName(nint arg)
    {
        if (Args.Text(arg) is not { } name)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxTableName",
                "ADOX.Table.Name requires a BSTR string"));
        }
        _name = name;
        return CallResult.Nothing;
    }

    private CallResult GetParentCatalog() =>
        _parentCatalog is { } cat ? Object(cat) : CallResult.Of(OwnedVariant.Empty());

    private CallResult PutParentCatalog(nint arg)
    {
        if (arg == 0 || (AdoArgs.IsObject(arg) && Args.Cell(arg)->Pointer == 0))
        {
            _parentCatalog?.Release();
            _parentCatalog = null;
            return CallResult.Nothing;
        }
        if (Args.ObjectOf<AdoxCatalogObject>(arg) is not { } catalog)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxTableParentCatalog",
                "ADOX.Table.ParentCatalog requires a CalcDb ADOX.Catalog"));
        }
        catalog.AddRef();
        _parentCatalog?.Release();
        _parentCatalog = catalog;
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        _parentCatalog?.Release();
        _parentCatalog = null;
        _columns.InvalidateTable();
        _columns.Release();
        base.OnFinalRelease();
    }
}

/// <summary>ADOX.Columns collection on <see cref="AdoxTableObject"/>.</summary>
internal sealed unsafe class AdoxColumnsObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Columns);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", static (self, _) => Int32(((AdoxColumnsObject)self)._items.Count))
        .Method("Refresh", static (_, _) => CallResult.Nothing)
        .Get("Item", static (self, args) => ((AdoxColumnsObject)self).Item(args[0]))
        .Method("Append", static (self, args) => ((AdoxColumnsObject)self).Append(args));

    private AdoxTableObject? _table;
    private readonly List<AdoxColumnObject> _items = [];

    public AdoxColumnsObject(AdoxTableObject table) : base(Decl, Vtable, "ADOX.Columns")
    {
        _table = table;
    }

    protected override OperationTable Table => Operations;

    internal IReadOnlyList<AdoxColumnObject> Items => _items;

    internal void InvalidateTable() => _table = null;

    internal void PopulateExisting(string name, int dataType, int definedSize, bool autoIncrement, bool required)
    {
        var col = new AdoxColumnObject(name, dataType, definedSize, _table?.ParentCatalog);
        if (autoIncrement)
        {
            col.SetInitialBool("Autoincrement", true);
        }
        col.SetInitialBool("Nullable", !required);
        _items.Add(col);
    }

    private CallResult Item(nint arg)
    {
        AdoxColumnObject? match = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < _items.Count)
            {
                match = _items[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            match = _items.FirstOrDefault(c => string.Equals(c.ColumnName, name, StringComparison.OrdinalIgnoreCase));
        }
        if (match is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxColumnsItemMissing",
                "ADOX.Columns.Item not found or unrecorded index form"));
        }
        return Object(match);
    }

    private CallResult Append(ReadOnlySpan<nint> args)
    {
        if (args.Length == 0 || args[0] == 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxColumnsAppendArgument",
                "ADOX.Columns.Append requires a column name or Column object"));
        }
        if (Args.ObjectOf<AdoxColumnObject>(args[0]) is { } columnObj)
        {
            if (_items.Contains(columnObj))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxColumnsDuplicate",
                    "ADOX.Columns.Append with an already-appended Column is not recorded"));
            }
            if (columnObj.ParentCatalog is null && _table?.ParentCatalog is { } cat)
            {
                columnObj.SetParentCatalog(cat);
            }
            columnObj.AddRef();
            _items.Add(columnObj);
            return CallResult.Nothing;
        }
        if (Args.Text(args[0]) is not { } colName)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxColumnsAppendArgument",
                "ADOX.Columns.Append requires a BSTR name or ADOX.Column"));
        }
        int dataType = 202;
        if (args.Length > 1 && args[1] != 0)
        {
            if (AdoArgs.Int32(args[1]) is not int dt)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxColumnsAppendType",
                    "ADOX.Columns.Append Type argument must be an integer DataTypeEnum"));
            }
            dataType = dt;
        }
        int definedSize = 0;
        if (args.Length > 2 && args[2] != 0)
        {
            if (AdoArgs.Int32(args[2]) is not int sz)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxColumnsAppendDefinedSize",
                    "ADOX.Columns.Append DefinedSize argument must be an integer"));
            }
            definedSize = sz;
        }
        _items.Add(new AdoxColumnObject(colName, dataType, definedSize, _table?.ParentCatalog));
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        _table = null;
        foreach (AdoxColumnObject col in _items)
        {
            col.Release();
        }
        _items.Clear();
        base.OnFinalRelease();
    }
}

/// <summary>ADOX.Column with ACE's 15-entry Property inventory (683bf498b2.a1, 4081d67d77.a1).</summary>
internal sealed unsafe class AdoxColumnObject : AdoObject
{
    private const int ReadWriteAttr = 1537;

    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Column);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", static (self, _) => Text(((AdoxColumnObject)self)._name))
        .Put("Name", static (self, args) => ((AdoxColumnObject)self).PutName(args[0]))
        .Get("DefinedSize", static (self, _) => Int32(((AdoxColumnObject)self)._definedSize))
        .Put("DefinedSize", static (self, args) => ((AdoxColumnObject)self).PutDefinedSize(args[0]))
        .Get("Type", static (self, _) => Int32(((AdoxColumnObject)self)._dataType))
        .Put("Type", static (self, args) => ((AdoxColumnObject)self).PutDataType(args[0]))
        .Get("Properties", static (self, _) => Object(((AdoxColumnObject)self)._properties))
        .Get("ParentCatalog", static (self, _) => ((AdoxColumnObject)self).GetParentCatalog());

    private static readonly (string Name, int Type)[] ColumnPropertyDefs =
    [
        ("Autoincrement", 11),
        ("Default", 8),
        ("Description", 8),
        ("Nullable", 11),
        ("Fixed Length", 11),
        ("Seed", 3),
        ("Increment", 3),
        ("Jet OLEDB:Column Validation Text", 8),
        ("Jet OLEDB:Column Validation Rule", 8),
        ("Jet OLEDB:IISAM Not Last Column", 11),
        ("Jet OLEDB:AutoGenerate", 11),
        ("Jet OLEDB:One BLOB per Page", 11),
        ("Jet OLEDB:Compressed UNICODE Strings", 11),
        ("Jet OLEDB:Allow Zero Length", 11),
        ("Jet OLEDB:Hyperlink", 11),
    ];

    private readonly PropertySlot[] _slots;
    private readonly PropertiesObject _properties;
    private AdoxCatalogObject? _parentCatalog;
    private string _name;
    private int _dataType;
    private int _definedSize;

    public AdoxColumnObject(string name, int dataType, int definedSize, AdoxCatalogObject? parentCatalog) : base(Decl, Vtable, "ADOX.Column")
    {
        _name = name;
        _dataType = dataType;
        _definedSize = definedSize;
        _parentCatalog = parentCatalog;
        _parentCatalog?.AddRef();
        _slots = new PropertySlot[ColumnPropertyDefs.Length];
        for (int i = 0; i < ColumnPropertyDefs.Length; i++)
        {
            (string propName, int propType) = ColumnPropertyDefs[i];
            _slots[i] = new PropertySlot(new PropertyDescriptor(propName, propType, ReadWriteAttr), OwnedVariant.Empty(), PropertySlotKind.ClosedInit);
        }
        _properties = new PropertiesObject(_slots, static () => { }, static _ => { });
    }

    protected override OperationTable Table => Operations;

    internal string ColumnName => _name;

    internal AdoxCatalogObject? ParentCatalog => _parentCatalog;

    internal void SetParentCatalog(AdoxCatalogObject catalog)
    {
        catalog.AddRef();
        _parentCatalog?.Release();
        _parentCatalog = catalog;
    }

    internal void SetInitialBool(string name, bool value)
    {
        foreach (PropertySlot slot in _slots)
        {
            if (string.Equals(slot.Descriptor.Name, name, StringComparison.Ordinal))
            {
                slot.Value.Dispose();
                slot.Value = OwnedVariant.FromBoolean(value);
                slot.Modified = true;
                return;
            }
        }
    }

    internal NewField? ToNewField(out string? notModelled)
    {
        foreach (PropertySlot slot in _slots)
        {
            if (!slot.Modified)
            {
                continue;
            }
            if (slot.Descriptor.Name is not ("Autoincrement" or "Nullable" or "Jet OLEDB:AutoGenerate" or "Jet OLEDB:Compressed UNICODE Strings"))
            {
                notModelled = $"ADOX.Column property '{slot.Descriptor.Name}' is not modelled";
                return null;
            }
        }
        bool autoIncrement = ReadModifiedBool("Autoincrement") ?? false;
        bool? nullable = ReadModifiedBool("Nullable");
        bool autoGenerate = ReadModifiedBool("Jet OLEDB:AutoGenerate") ?? false;
        bool unicodeCompression = ReadModifiedBool("Jet OLEDB:Compressed UNICODE Strings") ?? true;
        bool required = nullable is bool n ? !n : true;

        switch (_dataType)
        {
            case 3: // adInteger
                if (autoGenerate)
                {
                    notModelled = "ADOX adInteger column with Jet OLEDB:AutoGenerate=True is not recorded";
                    return null;
                }
                if (autoIncrement)
                {
                    notModelled = null;
                    return new NewField(_name, NewFieldType.Counter);
                }
                notModelled = null;
                return new NewField(_name, NewFieldType.Long, Required: required);
            case 202: // adVarWChar
                if (autoIncrement || autoGenerate)
                {
                    notModelled = "ADOX adVarWChar column with Autoincrement or AutoGenerate is not recorded";
                    return null;
                }
                int size = _definedSize > 0 ? _definedSize : 255;
                notModelled = null;
                return new NewField(_name, NewFieldType.Text, Size: size, Required: required, UnicodeCompression: unicodeCompression);
            case 72: // adGUID
                if (autoIncrement)
                {
                    notModelled = "ADOX adGUID column with Autoincrement=True is not recorded";
                    return null;
                }
                if (autoGenerate)
                {
                    notModelled = null;
                    return new NewField(_name, NewFieldType.Guid, AutoGenerateGuid: true);
                }
                notModelled = null;
                return new NewField(_name, NewFieldType.Guid, Required: required);
            default:
                notModelled = $"ADOX DataTypeEnum {_dataType} is not modelled";
                return null;
        }
    }

    private bool? ReadModifiedBool(string name)
    {
        foreach (PropertySlot slot in _slots)
        {
            if (slot.Modified && string.Equals(slot.Descriptor.Name, name, StringComparison.Ordinal))
            {
                return slot.Value.Type == VarType.Bool ? slot.Value.Pointer->Int64 != 0 : null;
            }
        }
        return null;
    }

    private CallResult PutName(nint arg)
    {
        if (Args.Text(arg) is not { } name)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxColumnName", "ADOX.Column.Name requires a BSTR"));
        }
        _name = name;
        return CallResult.Nothing;
    }

    private CallResult PutDefinedSize(nint arg)
    {
        if (AdoArgs.Int32(arg) is not int size)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxColumnDefinedSize", "ADOX.Column.DefinedSize requires an Int32"));
        }
        _definedSize = size;
        return CallResult.Nothing;
    }

    private CallResult PutDataType(nint arg)
    {
        if (AdoArgs.Int32(arg) is not int dt)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxColumnType", "ADOX.Column.Type requires DataTypeEnum"));
        }
        _dataType = dt;
        return CallResult.Nothing;
    }

    private CallResult GetParentCatalog() =>
        _parentCatalog is { } cat ? Object(cat) : CallResult.Of(OwnedVariant.Empty());

    protected override void OnFinalRelease()
    {
        _parentCatalog?.Release();
        _parentCatalog = null;
        _properties.Invalidate();
        _properties.Release();
        base.OnFinalRelease();
    }
}
