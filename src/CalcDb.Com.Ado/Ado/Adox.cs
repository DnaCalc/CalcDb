using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql;
using CalcDb.Storage.Windows;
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

    internal static unsafe bool IsMissingArg(nint arg)
    {
        if (arg == 0)
        {
            return true;
        }
        NativeVariant raw = ByRefValues.Dereference(Args.Cell(arg));
        return TypedCall.IsMissing(&raw);
    }

    internal static unsafe bool IsNothingObject(nint arg)
    {
        if (arg == 0)
        {
            return true;
        }
        NativeVariant raw = ByRefValues.Dereference(Args.Cell(arg));
        return raw.Type is VarType.Dispatch or VarType.Unknown && raw.Pointer == 0;
    }

    internal static T? ObjectOf<T>(nint arg) where T : ComObject => Args.ObjectOf<T>(arg);

    internal static CallResult ItemNotFound(string source) =>
        CallResult.Fail(new Failure(
            FailureKind.Ado,
            unchecked((int)(0x800A0000u | (uint)AdoErrors.ItemNotFound.Code)),
            source,
            AdoErrors.ItemNotFound.Description,
            AdoErrors.HelpFile,
            AdoErrors.ItemNotFound.HelpContext)
        {
            PublishesErrorInfo = false,
        });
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
        .Get("Procedures", static (self, _) => ((AdoxCatalogObject)self).GetProcedures())
        .Get("Views", static (self, _) => ((AdoxCatalogObject)self).GetViews())
        .Get("ActiveConnection", static (self, _) => ((AdoxCatalogObject)self).GetActiveConnection())
        .Put("ActiveConnection", static (self, args) => ((AdoxCatalogObject)self).PutActiveConnection(args[0]))
        .PutRef("ActiveConnection", static (self, args) => ((AdoxCatalogObject)self).PutActiveConnection(args[0]))
        .Method("Create", static (self, args) => ((AdoxCatalogObject)self).CreateDatabase(args[0]));

    private ConnectionObject? _activeConnection;
    private AdoxTablesObject? _tables;
    private AdoxProceduresObject? _procedures;
    private AdoxViewsObject? _views;
    internal bool IsReleased { get; private set; }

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

    private CallResult GetProcedures()
    {
        _procedures ??= new AdoxProceduresObject(this);
        return Object(_procedures);
    }

    private CallResult GetViews()
    {
        _views ??= new AdoxViewsObject(this);
        return Object(_views);
    }

    private CallResult CreateDatabase(nint arg)
    {
        if (Args.Text(arg) is not { } connectString)
        {
            return CallResult.Fail(Failure.NotImplemented("ADOX.Catalog.Create requires a BSTR connection string"));
        }
        ConnectionText parsed = ConnectionText.Parse(connectString);
        if (parsed.Keys.Count == 0 || parsed.Keys.Any(static k => !k.HasEquals))
        {
            // r-q74-lab-ready-gate/adox-types-create-views-delete-and-parentcatalog-accdb 8cfe58fbd6.a1 call 3:
            // bare file paths fail 0x80040E73 with Null EXCEPINFO Source and absent IErrorInfo.
            return CallResult.Fail(new Failure(
                FailureKind.Ado,
                unchecked((int)0x80040E73),
                "",
                "Format of the initialization string does not conform to the OLE DB specification.")
            {
                PublishesErrorInfo = false,
                NullExcepSource = true,
            });
        }
        bool? largeFileMode = null;
        foreach (ConnectionKey key in parsed.Keys)
        {
            if (AceProperties.IsCalcDbLargeFileKey(key.Key))
            {
                if (!AceProperties.TryParseCalcDbLargeFileValue(key.Value, out bool parsedLarge))
                {
                    return CallResult.Fail(new Failure(
                        FailureKind.Ado,
                        unchecked((int)0x800A0BB9),
                        "ADOX.Catalog",
                        $"Invalid value '{key.Value}' for '{key.Key}' (expected True/False/1/0)."));
                }
                if (largeFileMode is bool prev && prev != parsedLarge)
                {
                    return CallResult.Fail(new Failure(
                        FailureKind.Ado,
                        unchecked((int)0x800A0BB9),
                        "ADOX.Catalog",
                        "Conflicting CalcDb Large-File Mode options in ADOX.Catalog.Create connection string."));
                }
                largeFileMode = parsedLarge;
                continue;
            }
            if (!string.Equals(key.Key, "Provider", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(key.Key, "Data Source", StringComparison.OrdinalIgnoreCase))
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxCatalogCreateOptions",
                    $"ADOX.Catalog.Create option '{key.Key}' is not recorded"));
            }
        }
        ConnectionKey[] providerKeys = parsed.Named("Provider", out bool providerCaseVariant);
        if (providerCaseVariant)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogCreateProvider",
                "ADOX.Catalog.Create with non-canonical Provider key casing is not recorded"));
        }
        string[] providers = [.. providerKeys.Select(static k => k.Value).Distinct(StringComparer.Ordinal)];
        if (providers.Length != 1 || !EffectiveProvider.AceNames.Contains(providers[0], StringComparer.Ordinal))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogCreateProvider",
                $"ADOX.Catalog.Create requires an ACE OLE DB Provider ({string.Join(", ", EffectiveProvider.AceNames)})"));
        }
        ConnectionKey[] dsKeys = parsed.Named("Data Source", out bool dsCaseVariant);
        if (dsCaseVariant)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogCreateDataSource",
                "ADOX.Catalog.Create with non-canonical Data Source key casing is not recorded"));
        }
        string[] dataSources = [.. dsKeys.Select(static k => k.Value).Distinct(StringComparer.Ordinal)];
        if (dataSources.Length != 1 || string.IsNullOrWhiteSpace(dataSources[0]))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogCreateDataSource",
                "ADOX.Catalog.Create requires a single non-empty Data Source"));
        }
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(dataSources[0]);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxCatalogCreatePath", ex.Message));
        }
        if (!fullPath.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogCreateNonAccdb",
                "ADOX.Catalog.Create is recorded only for .accdb targets"));
        }
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogCreateMissingDirectory",
                $"Directory '{directory}' does not exist"));
        }

        FormatDescriptor format = FormatDescriptor.Jet4Family;
        NewDatabaseRequest request = NewDatabaseRequest.Accdb(NewDatabaseRequest.GeneralLegacySort) with
        {
            LargeFileMode = largeFileMode == true,
        };
        byte[][] synthesizedPages = NewDatabaseSynthesizer.SynthesizePages(request, format);
        if (SessionFile.CreateNewExclusive(fullPath, out OpenResult opened) is not { } file)
        {
            return CallResult.Fail(Failure.NotModelled(
                opened.AlreadyExists ? "NotModelled.AdoxCatalogCreateAlreadyExists" : "NotModelled.AdoxCatalogCreateFileError",
                $"ADOX.Catalog.Create could not create '{fullPath}' (alreadyExists={opened.AlreadyExists}, pathNotFound={opened.PathNotFound}, win32={opened.NativeError})"));
        }

        bool created = true;
        try
        {
            bool written = SessionFile.WriteNewDatabasePages(file, format, synthesizedPages, out string? writeError);
            file.Dispose();
            if (!written)
            {
                return CallResult.Fail(Failure.NotImplemented("ADOX.Catalog.Create write failed: " + writeError));
            }
            CallResult openRes = ConnectionObject.CreateOpenedAceConnection(connectString, out ConnectionObject? cn);
            if (openRes.Failure is not null || cn is null)
            {
                return openRes.Failure is not null ? openRes : CallResult.Fail(Failure.NotImplemented("ADOX.Catalog.Create open failed"));
            }
            created = false;
            ClearConnectionCaches();
            _activeConnection?.Release();
            _activeConnection = cn;
            return Object(cn);
        }
        finally
        {
            if (created)
            {
                try { File.Delete(fullPath); } catch { }
            }
        }
    }

    private CallResult GetActiveConnection() =>
        _activeConnection is { } cn ? Object(cn) : CallResult.Of(OwnedVariant.Empty());

    private void ClearConnectionCaches()
    {
        _tables?.ClearCache();
        _procedures?.ClearCache();
        _views?.ClearCache();
    }

    internal void EvictCachedView(string name) => _views?.Evict(name);

    internal void EvictCachedProcedure(string name) => _procedures?.Evict(name);

    internal void EvictCachedTable(string name) => _tables?.Evict(name);

    private CallResult PutActiveConnection(nint arg)
    {
        if (AdoxRegistration.IsNothingObject(arg))
        {
            ClearConnectionCaches();
            _activeConnection?.Release();
            _activeConnection = null;
            return CallResult.Nothing;
        }
        if (AdoxRegistration.ObjectOf<ConnectionObject>(arg) is not { } connection)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogConnectionString",
                "ADOX.Catalog.ActiveConnection with a connection string or foreign connection is not recorded"));
        }
        if (!connection.TryEnsureConnected(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (!connection.IsOpen || connection.IsPersistenceOpen || connection.OpenSession is null)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCatalogClosedConnection",
                "ADOX.Catalog.ActiveConnection on a closed or MSPersist Connection is not recorded"));
        }
        if (!ReferenceEquals(_activeConnection, connection))
        {
            ClearConnectionCaches();
        }
        connection.AddRef();
        _activeConnection?.Release();
        _activeConnection = connection;
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        IsReleased = true;
        _tables?.InvalidateOwner();
        _tables?.Release();
        _tables = null;
        _procedures?.InvalidateOwner();
        _procedures?.Release();
        _procedures = null;
        _views?.InvalidateOwner();
        _views?.Release();
        _views = null;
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
        .Method("Append", static (self, args) => ((AdoxTablesObject)self).Append(args[0]))
        .Method("Delete", static (self, args) => ((AdoxTablesObject)self).Delete(args[0]));

    private AdoxCatalogObject? _catalog;
    private readonly Dictionary<string, AdoxTableObject> _tableObjects = new(StringComparer.OrdinalIgnoreCase);

    public AdoxTablesObject(AdoxCatalogObject catalog) : base(Decl, Vtable, "ADOX.Tables")
    {
        _catalog = catalog;
    }

    protected override OperationTable Table => Operations;

    internal void InvalidateOwner() => _catalog = null;

    internal void ClearCache()
    {
        foreach (AdoxTableObject table in _tableObjects.Values)
        {
            table.Release();
        }
        _tableObjects.Clear();
    }

    internal void Evict(string name)
    {
        if (_tableObjects.Remove(name, out AdoxTableObject? table))
        {
            table.Release();
        }
    }

    internal static void RefreshTableMetadata(AdoOpenSession session, AdoxTableObject table)
    {
        if (CatalogTables(session, out _) is not { } tables)
        {
            return;
        }
        ListedTableEntry? live = tables.FirstOrDefault(t => string.Equals(t.Entry.Name, table.TableName, StringComparison.OrdinalIgnoreCase));
        if (live is not null)
        {
            table.SetTableType(live.TableType);
            table.MarkCatalogBound();
            PopulateTableColumns(session, table, live);
        }
    }

    protected override void OnFinalRelease()
    {
        _catalog = null;
        ClearCache();
        base.OnFinalRelease();
    }

    private AdoOpenSession? ActiveSession(out CallResult? errorResult)
    {
        if (_catalog?.ActiveConnection is { } activeConn && !activeConn.TryEnsureConnected(out CallResult? connRes))
        {
            errorResult = connRes;
            return null;
        }
        if (_catalog is null || _catalog.ActiveConnection is not { IsOpen: true, OpenSession: { } session })
        {
            errorResult = CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxNoActiveConnection",
                "ADOX.Tables requires an open CalcDb ADODB.Connection assigned to Catalog.ActiveConnection"));
            return null;
        }
        errorResult = null;
        return session;
    }

    private sealed record ListedTableEntry(CatalogEntry Entry, string TableType);

    private static List<ListedTableEntry>? CatalogTables(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        var entries = new List<ListedTableEntry>();
        if (session.Catalog.TablesContainer is int container)
        {
            foreach (CatalogEntry entry in session.Catalog.Entries)
            {
                if (entry.ParentId != container)
                {
                    continue;
                }
                if (entry.Type == session.Format.Catalog.LocalTableType)
                {
                    if ((entry.Flags & 0x00030000) == 0x00030000)
                    {
                        continue;
                    }
                    entries.Add(new ListedTableEntry(entry, AdoSchema.ClassifyLocalTableType(entry)));
                }
                else if (entry.Type == 6)
                {
                    entries.Add(new ListedTableEntry(entry, "LINK"));
                }
                else if (entry.Type == 4)
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoxOdbcLinkedTable",
                        $"ADOX.Tables on ODBC linked table '{entry.Name}' (MSysObjects Type=4) is not recorded");
                    return null;
                }
                else if (entry.Type == 5
                    && session.FindSavedQuery(entry.Name) is { } sq
                    && AdoSchema.IsZeroParamView(session, sq))
                {
                    entries.Add(new ListedTableEntry(entry, "VIEW"));
                }
            }
        }
        entries.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Entry.Name, b.Entry.Name));
        return entries;
    }

    private CallResult GetCount()
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (CatalogTables(session, out Failure? refusal) is not { } tables)
        {
            return CallResult.Fail(refusal!);
        }
        return Int32(tables.Count);
    }

    private CallResult Refresh()
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (CatalogTables(session, out Failure? refusal) is not { } current)
        {
            return CallResult.Fail(refusal!);
        }
        var currentByName = new Dictionary<string, ListedTableEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (ListedTableEntry item in current)
        {
            currentByName[item.Entry.Name] = item;
        }
        foreach (KeyValuePair<string, AdoxTableObject> pair in _tableObjects.ToArray())
        {
            if (currentByName.TryGetValue(pair.Key, out ListedTableEntry? live))
            {
                pair.Value.SetTableType(live.TableType);
                pair.Value.MarkCatalogBound();
                PopulateTableColumns(session, pair.Value, live);
            }
            else
            {
                pair.Value.Release();
                _tableObjects.Remove(pair.Key);
            }
        }
        return CallResult.Nothing;
    }

    private static int? MapNativeTypeToDataType(byte typeCode) => typeCode switch
    {
        NativeTypes.Boolean => 11,
        NativeTypes.Byte => 17,
        NativeTypes.Integer => 2,
        NativeTypes.Long => 3,
        NativeTypes.Currency => 6,
        NativeTypes.Single => 4,
        NativeTypes.Double => 5,
        NativeTypes.DateTime => 7,
        NativeTypes.Binary => 204,
        NativeTypes.Text => 202,
        NativeTypes.Ole => 205,
        NativeTypes.Memo => 203,
        NativeTypes.Guid => 72,
        NativeTypes.Numeric => 131,
        _ => null,
    };

    /// <summary>Matches <c>TableDefObject.IsVisibleTableDefColumn</c> (omitting hidden complex version-history backing columns).</summary>
    private static bool IsVisibleTableColumn(ColumnDescriptor column) =>
        !(column.TypeCode == NativeTypes.Complex && (column.ExtendedFlags & 0x20) != 0);

    private static void PopulateTableColumns(AdoOpenSession session, AdoxTableObject table, ListedTableEntry target)
    {
        table.ResetColumnsForRefresh();
        table.ResetIndexesAndKeysForRefresh();
        if (target.TableType == "VIEW")
        {
            table.SetColumnsRefusal(Failure.NotModelled(
                "NotModelled.AdoxViewColumns",
                $"ADOX.Table.Columns on VIEW '{target.Entry.Name}' is not recorded"));
            return;
        }
        if (target.TableType == "LINK")
        {
            table.SetColumnsRefusal(Failure.NotModelled(
                "NotModelled.AdoxLinkedTableColumns",
                $"ADOX.Table.Columns on LINK table '{target.Entry.Name}' is not recorded"));
            return;
        }
        if (session.Definition(target.Entry, out string? defErr) is not { } def)
        {
            table.SetColumnsRefusal(Failure.NotModelled(
                "NotModelled.AdoxTableColumns",
                $"ADOX.Table.Columns failed to read definition for '{target.Entry.Name}': {defErr ?? "missing definition"}"));
            return;
        }
        // BUG-HRV-165 (r-q77-lab-ready-gate 5b8e327f08.a1 seq 138-156): ADOX.Table.Columns on a catalog-bound
        // table enumerates visible columns sorted alphabetically by column name ("DeptId", "EmpId", "EName"),
        // matching OLE DB DBSCHEMA_COLUMNS (AdoSchema.cs) while keeping draft Columns.Append order until Refresh.
        PropertyBlob? blob = session.Blob(target.Entry, out _);
        foreach (ColumnDescriptor col in def.Columns
            .Where(IsVisibleTableColumn)
            .OrderBy(static c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            byte effectiveType = col.CalculatedResultType ?? col.TypeCode;
            (_, _, bool lvPropRequired, _) = AdoSchema.ReadColumnProps(blob, col.Name);
            bool nullable = (col.Flags & 0x02) != 0 && effectiveType != NativeTypes.Boolean && !col.IsAutoNumber && !lvPropRequired;
            // Match OLE DB DBSCHEMA_COLUMNS (SchemaCatalogMetadata.TryBuildColumnEntry): every non-Text/Binary/Memo/Ole
            // type (including Guid and Numeric) carries DBCOLUMNFLAGS_ISFIXEDLENGTH -> adColFixed (1).
            bool isFixedAdoxType = effectiveType is not (NativeTypes.Text or NativeTypes.Binary or NativeTypes.Memo or NativeTypes.Ole);
            int columnAttributes = (isFixedAdoxType ? 1 : 0) | (nullable ? 2 : 0);
            if (effectiveType == NativeTypes.Text && col.IsFixed)
            {
                table.PopulateExistingColumn(
                    col.Name,
                    dataType: -1,
                    definedSize: 0,
                    precision: 0,
                    numericScale: 0,
                    autoIncrement: col.IsAutoNumber,
                    required: !nullable,
                    attributes: columnAttributes,
                    typeRefusal: Failure.NotModelled(
                        "NotModelled.AdoxColumnFixedChar",
                        $"ADOX.Column DataTypeEnum for fixed-length NCHAR column '{col.Name}' is not recorded"));
                continue;
            }
            if (MapNativeTypeToDataType(effectiveType) is not int dataType)
            {
                table.PopulateExistingColumn(
                    col.Name,
                    dataType: -1,
                    definedSize: 0,
                    precision: 0,
                    numericScale: 0,
                    autoIncrement: col.IsAutoNumber,
                    required: !nullable,
                    attributes: columnAttributes,
                    typeRefusal: Failure.NotModelled(
                        "NotModelled.AdoxColumnNativeType",
                        $"ADOX.Column DataTypeEnum for native column type code {effectiveType} ('{col.Name}') is not recorded"));
                continue;
            }
            // evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1
            // calls 232[0..9] ACCDB, 377[0..9] Jet 4 MDB): Boolean reports DefinedSize=2, Attributes=1 (adColFixed);
            // Text reports char count, VarBinary reports byte count, other fixed scalar types report DefinedSize=0.
            int definedSize = effectiveType switch
            {
                NativeTypes.Boolean => 2,
                NativeTypes.Text => col.Length / 2,
                NativeTypes.Binary => col.Length,
                _ => 0,
            };
            byte precision = effectiveType == NativeTypes.Numeric
                ? (col.CalculatedResultType is not null ? (byte)28 : col.NumericPrecision)
                : (byte)0;
            byte scale = effectiveType == NativeTypes.Numeric
                ? (col.CalculatedResultType is not null ? (byte)0 : col.NumericScale)
                : (byte)0;
            table.PopulateExistingColumn(col.Name, dataType, definedSize, precision, scale, col.IsAutoNumber, !nullable, columnAttributes, typeRefusal: null);
        }

        // Populate Table.Indexes and Table.Keys (8efbd67ea8.a1 calls 234-239 ACCDB, 379-384 Jet 4 MDB;
        // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb 86a16034a8.a1
        // calls 84-95, 157-169).
        IndexDescriptorRules ixRules = session.Format.IndexDescriptor;
        var physByNum = def.PhysicalIndexes.ToDictionary(static p => p.Number);
        var pkIndexes = new List<(string Name, bool IsUnique, int IndexNulls)>();
        var nonPkIndexes = new List<(string Name, bool IsUnique, int IndexNulls, bool IsForeignKey)>();
        bool hasNonPrimaryUniqueIndex = false;
        foreach (LogicalIndex logical in def.LogicalIndexes)
        {
            if (logical.Name.StartsWith('.'))
            {
                continue;
            }
            if (!physByNum.TryGetValue(logical.PhysicalNumber, out PhysicalIndex? phys))
            {
                continue;
            }
            bool isPk = logical.IndexType == ixRules.PrimaryKeyType;
            bool isFk = logical.IndexType == ixRules.ForeignKeyType;
            bool isUnique = isPk || phys.Unique(ixRules);
            int indexNulls = isPk ? 1 : (phys.IgnoreNulls(ixRules) ? 2 : (phys.Required(ixRules) ? 1 : 0));
            if (isPk)
            {
                pkIndexes.Add((logical.Name, isUnique, indexNulls));
            }
            else
            {
                nonPkIndexes.Add((logical.Name, isUnique, indexNulls, isFk));
                if (isUnique && !isFk)
                {
                    hasNonPrimaryUniqueIndex = true;
                }
            }
        }
        var foreignKeys = new List<(string Name, string RelatedTable)>();
        if (session.Relationships(out _) is { } rels)
        {
            foreach (Relationship rel in rels)
            {
                if (string.Equals(rel.ForeignTable, target.Entry.Name, StringComparison.OrdinalIgnoreCase))
                {
                    foreignKeys.Add((rel.Name, rel.Table));
                }
            }
        }

        pkIndexes.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        nonPkIndexes.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        foreach ((string ixName, bool isUnique, int indexNulls) in pkIndexes)
        {
            table.PopulateExistingIndex(ixName, primaryKey: true, isUnique, indexNulls, isForeignKey: false);
        }
        foreach ((string ixName, bool isUnique, int indexNulls, bool isFk) in nonPkIndexes)
        {
            table.PopulateExistingIndex(ixName, primaryKey: false, isUnique, indexNulls, isForeignKey: isFk);
        }

        if (hasNonPrimaryUniqueIndex)
        {
            table.SetKeysRefusal(Failure.NotModelled(
                "NotModelled.AdoxTableKeysNonPrimary",
                $"ADOX.Table.Keys on table '{target.Entry.Name}' with non-primary unique keys is not recorded"));
        }
        else
        {
            foreach ((string ixName, _, _) in pkIndexes)
            {
                table.PopulateExistingKey(ixName, keyType: 1 /* adKeyPrimary */, relatedTable: "");
            }
            foreignKeys.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            foreach ((string fkName, string relTable) in foreignKeys)
            {
                table.PopulateExistingKey(fkName, keyType: 2 /* adKeyForeign */, relatedTable: relTable);
            }
        }
    }

    private CallResult Item(nint arg)
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (CatalogTables(session, out Failure? refusal) is not { } tables)
        {
            return CallResult.Fail(refusal!);
        }
        ListedTableEntry? target = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < tables.Count)
            {
                target = tables[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            target = tables.FirstOrDefault(t => string.Equals(t.Entry.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null)
        {
            return AdoxRegistration.ItemNotFound("ADOX.Tables");
        }
        if (_tableObjects.TryGetValue(target.Entry.Name, out AdoxTableObject? cached))
        {
            return Object(cached);
        }
        var table = new AdoxTableObject(target.Entry.Name, _catalog, target.TableType);
        table.MarkCatalogBound();
        PopulateTableColumns(session, table, target);
        _tableObjects[target.Entry.Name] = table;
        return Object(table);
    }

    private CallResult Append(nint arg)
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (_catalog!.ActiveConnection!.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (AdoxRegistration.ObjectOf<AdoxTableObject>(arg) is not { } draft)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxTablesAppendArgument",
                "ADOX.Tables.Append with a non-Table object is not recorded"));
        }
        if (draft.IsCatalogBound)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxAlreadyBoundTableAppend",
                "ADOX.Tables.Append with an already catalog-bound Table is not recorded"));
        }
        if (draft.ParentCatalog is { } existingCat && !ReferenceEquals(existingCat, _catalog))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxCrossCatalogAppend",
                "ADOX.Tables.Append with a Table bound to a different ADOX.Catalog is not recorded"));
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxReadOnly",
                "ADOX.Tables.Append on a read-only Connection is not recorded"));
        }
        IReadOnlyList<AdoxKeyObject> draftKeys = draft.KeysCollection;
        bool hasKeys = draftKeys.Count > 0;
        if (!session.Profile.IsAce && !hasKeys)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxNonAccdb",
                "ADOX.Tables.Append without draft Keys on a non-ACCDB file is not recorded"));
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
        List<NewIndex>? draftIndexes = null;
        List<NewForeignKey>? draftForeignKeys = null;
        if (hasKeys)
        {
            // evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1 calls 247-277
            // ACCDB, 392-422 Jet 4 MDB) records only the 1 single-column PK + 1 single-column FK Long/Text shape
            // (ChildAx). Refuse other key shapes and ADOX-specific column types/flags (Guid/Counter/AutoGenerateGuid)
            // until SchemaWriter IsAdox=true supports keyed tables.
            foreach (NewField field in fields)
            {
                if (field.Type is not (NewFieldType.Long or NewFieldType.Text) || field.AutoGenerateGuid)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoxTableKeyColumnShape",
                        $"ADOX.Tables.Append with Keys and column '{field.Name}' (Type={field.Type}, AutoGenerateGuid={field.AutoGenerateGuid}) is not recorded"));
                }
            }
            draftIndexes = [];
            draftForeignKeys = [];
            foreach (AdoxKeyObject key in draftKeys)
            {
                if (string.IsNullOrWhiteSpace(key.KeyName) || key.ColumnsCollection.Count != 1)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoxTableKeysShape",
                        "ADOX.Tables.Append with Keys requires each Key to have a non-empty Name and exactly one Column"));
                }
                if (key.UpdateRule != 0 || key.DeleteRule != 0)
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoxTableKeys",
                        $"ADOX.Key '{key.KeyName}' UpdateRule={key.UpdateRule}/DeleteRule={key.DeleteRule} is not recorded"));
                }
                string[] keyCols = [key.ColumnsCollection[0].ColumnName];
                if (key.KeyType == 1) // adKeyPrimary
                {
                    draftIndexes.Add(new NewIndex(key.KeyName, keyCols, PrimaryKey: true));
                }
                else if (key.KeyType == 2) // adKeyForeign
                {
                    if (string.IsNullOrWhiteSpace(key.RelatedTable))
                    {
                        return CallResult.Fail(Failure.NotModelled(
                            "NotModelled.AdoxTableKeys",
                            $"ADOX foreign Key '{key.KeyName}' requires a non-empty RelatedTable"));
                    }
                    string refCol = key.ColumnsCollection[0].RelatedColumn;
                    if (string.IsNullOrWhiteSpace(refCol))
                    {
                        return CallResult.Fail(Failure.NotModelled(
                            "NotModelled.AdoxTableKeys",
                            $"ADOX foreign Key '{key.KeyName}' requires its key Column to specify RelatedColumn"));
                    }
                    draftForeignKeys.Add(new NewForeignKey(key.KeyName, keyCols, key.RelatedTable, [refCol]));
                }
                else
                {
                    return CallResult.Fail(Failure.NotModelled(
                        "NotModelled.AdoxTableKeys",
                        $"ADOX.Key '{key.KeyName}' with Type={key.KeyType} is not recorded on Tables.Append"));
                }
            }
            if (draftIndexes.Count != 1 || draftForeignKeys.Count != 1)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxTableKeysShape",
                    $"ADOX.Tables.Append with {draftIndexes.Count} primary key(s) and {draftForeignKeys.Count} foreign key(s) is not recorded (only 1 PK + 1 FK is recorded)"));
            }
        }
        if (session.Core.HasPendingExternalCatalogWrites())
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.CrossSessionDdlStaleCatalog",
                "ADOX.Tables.Append on an ADO Connection whose catalog pages were modified by another in-process session is not recorded"));
        }
        session.Core.RefreshBeforeWrite(allPages: false);
        _catalog!.ActiveConnection!.ClearErrors();
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.SchemaWriter",
                writerFailure ?? "SchemaWriter unavailable"));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        // Plain ACCDB draft tables without Keys keep IsAdox=true (r-q68/r-q74 AutoGenerateGuid & column flags);
        // draft tables with PK + FK Keys (evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb
        // 8efbd67ea8.a1 calls 247-277 ACCDB, 392-422 Jet 4 MDB) emit the shared ADO PK+FK CreateTableRequest.
        var request = hasKeys
            ? new CreateTableRequest(
                draft.TableName,
                fields,
                SchemaRoute.Ado,
                Indexes: draftIndexes is { Count: > 0 } ? draftIndexes : null,
                ForeignKeys: draftForeignKeys is { Count: > 0 } ? draftForeignKeys : null,
                IsAdox: false)
            : new CreateTableRequest(draft.TableName, fields, SchemaRoute.Ado, IsAdox: true);
        SchemaOutcome outcome = writer.CreateTable(session.Transactions, request, nowBits, nowBits);
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
            _catalog!.ActiveConnection!.IncrementDdlGeneration();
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
        // Preserve draft object identity and "" Type until Tables.Refresh() (8cfe58fbd6.a1 calls 113-117).
        if (_catalog is not null)
        {
            draft.BindCatalog(_catalog);
        }
        draft.MarkCatalogBound();
        draft.AddRef();
        if (_tableObjects.Remove(draft.TableName, out AdoxTableObject? oldCached))
        {
            oldCached.Release();
        }
        _tableObjects[draft.TableName] = draft;
        return CallResult.Nothing;
    }

    private CallResult Delete(nint arg)
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (_catalog!.ActiveConnection!.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (CatalogTables(session, out Failure? refusal) is not { } tables)
        {
            return CallResult.Fail(refusal!);
        }
        ListedTableEntry? target = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < tables.Count)
            {
                target = tables[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            target = tables.FirstOrDefault(t => string.Equals(t.Entry.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null)
        {
            // r-q74-lab-ready-gate/adox-types-create-views-delete-and-parentcatalog-accdb 8cfe58fbd6.a1 call 127.
            return AdoxRegistration.ItemNotFound("ADOX.Tables");
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxReadOnly",
                "ADOX.Tables.Delete on a read-only Connection is not recorded"));
        }
        if (!session.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxNonAccdb",
                "ADOX.Tables.Delete on a non-ACCDB file is not recorded"));
        }
        if (session.Transactions.Depth != 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxInsideTransaction",
                "ADOX.Tables.Delete inside a transaction is not recorded"));
        }
        if (target.TableType is not ("TABLE" or "VIEW"))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxDeleteSystemTable",
                $"ADOX.Tables.Delete on '{target.Entry.Name}' ({target.TableType}) is not recorded"));
        }
        if (target.TableType == "TABLE" && session.IsTableInUse(target.Entry.Name))
        {
            // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1
            // calls 226-236): deleting a table held open by a Recordset fails 0x80040E40 (ACE 3211), replaces
            // Connection.Errors with one provider entry, and publishes no IErrorInfo.
            string inUseDesc = $"The database engine could not lock table '{target.Entry.Name}' because it is already in use by another person or process.";
            const int inUseHResult = unchecked((int)0x80040E40);
            _catalog!.ActiveConnection!.ReplaceProviderErrors(
            [
                new AdoErrorEntry(
                    inUseHResult,
                    AceEngineSource,
                    inUseDesc,
                    "",
                    5003009,
                    "3211",
                    -534316312),
            ]);
            return CallResult.Fail(new Failure(
                FailureKind.Ado,
                inUseHResult,
                AceEngineSource,
                inUseDesc,
                null,
                5003009)
            {
                PublishesErrorInfo = false,
            });
        }
        if (session.Core.HasPendingExternalCatalogWrites())
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.CrossSessionDdlStaleCatalog",
                "ADOX.Tables.Delete on an ADO Connection whose catalog pages were modified by another in-process session is not recorded"));
        }
        session.Core.RefreshBeforeWrite(allPages: false);
        _catalog!.ActiveConnection!.ClearErrors();
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.SchemaWriter",
                writerFailure ?? "SchemaWriter unavailable"));
        }
        SchemaOutcome outcome = target.TableType == "VIEW"
            ? writer.DeleteQueryDef(session.Transactions, target.Entry.Name, out _, isAdoDdl: true)
            : writer.DropTable(session.Transactions, new DropTableRequest(target.Entry.Name, SchemaRoute.Ado));
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
            _catalog!.ActiveConnection!.IncrementDdlGeneration();
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxDeleteRefused",
                refused.NotWritten ?? $"ADOX delete '{target.Entry.Name}' refused with ACE error {refused.Error}"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxDeleteAcceptedError",
                mutErr.Describe()));
        }
        if (_tableObjects.Remove(target.Entry.Name, out AdoxTableObject? removed))
        {
            removed.Release();
        }
        if (target.TableType == "VIEW")
        {
            _catalog.EvictCachedView(target.Entry.Name);
        }
        return CallResult.Nothing;
    }
}

/// <summary>ADOX.Views collection on <see cref="AdoxCatalogObject"/>.</summary>
internal sealed unsafe class AdoxViewsObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Views);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", static (self, _) => ((AdoxViewsObject)self).GetCount())
        .Method("Refresh", static (self, _) => ((AdoxViewsObject)self).Refresh())
        .Get("Item", static (self, args) => ((AdoxViewsObject)self).Item(args[0]))
        .Method("Append", static (self, args) => ((AdoxViewsObject)self).Append(args[0], args[1]))
        .Method("Delete", static (self, args) => ((AdoxViewsObject)self).Delete(args[0]));

    private AdoxCatalogObject? _catalog;
    private readonly Dictionary<string, AdoxViewObject> _viewObjects = new(StringComparer.OrdinalIgnoreCase);

    public AdoxViewsObject(AdoxCatalogObject catalog) : base(Decl, Vtable, "ADOX.Views")
    {
        _catalog = catalog;
    }

    protected override OperationTable Table => Operations;

    internal void InvalidateOwner() => _catalog = null;

    internal void ClearCache()
    {
        foreach (AdoxViewObject view in _viewObjects.Values)
        {
            view.Release();
        }
        _viewObjects.Clear();
    }

    internal void Evict(string name)
    {
        if (_viewObjects.Remove(name, out AdoxViewObject? view))
        {
            view.Release();
        }
    }

    protected override void OnFinalRelease()
    {
        _catalog = null;
        ClearCache();
        base.OnFinalRelease();
    }

    private AdoOpenSession? ActiveSession(out CallResult? errorResult)
    {
        if (_catalog?.ActiveConnection is { } activeConn && !activeConn.TryEnsureConnected(out CallResult? connRes))
        {
            errorResult = connRes;
            return null;
        }
        if (_catalog is null || _catalog.ActiveConnection is not { IsOpen: true, OpenSession: { } session })
        {
            errorResult = CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxNoActiveConnection",
                "ADOX.Views requires an open CalcDb ADODB.Connection assigned to Catalog.ActiveConnection"));
            return null;
        }
        errorResult = null;
        return session;
    }

    private static List<CatalogEntry> CatalogViews(AdoOpenSession session)
    {
        var views = new List<CatalogEntry>();
        if (session.Catalog.TablesContainer is int container)
        {
            foreach (CatalogEntry entry in session.Catalog.Entries)
            {
                if (entry.ParentId == container
                    && entry.Type == 5
                    && session.FindSavedQuery(entry.Name) is { } sq
                    && AdoSchema.IsZeroParamView(session, sq))
                {
                    views.Add(entry);
                }
            }
        }
        views.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return views;
    }

    private CallResult GetCount()
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        return Int32(CatalogViews(session).Count);
    }

    private CallResult Refresh()
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        var currentNames = new HashSet<string>(CatalogViews(session).Select(static e => e.Name), StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, AdoxViewObject> pair in _viewObjects.ToArray())
        {
            if (!currentNames.Contains(pair.Key))
            {
                pair.Value.Release();
                _viewObjects.Remove(pair.Key);
            }
        }
        return CallResult.Nothing;
    }

    private CallResult Item(nint arg)
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        List<CatalogEntry> views = CatalogViews(session);
        CatalogEntry? target = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < views.Count)
            {
                target = views[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            target = views.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null)
        {
            return AdoxRegistration.ItemNotFound("ADOX.Views");
        }
        if (_viewObjects.TryGetValue(target.Name, out AdoxViewObject? cached))
        {
            return Object(cached);
        }
        var view = new AdoxViewObject(target.Name);
        _viewObjects[target.Name] = view;
        return Object(view);
    }

    private CallResult Append(nint nameArg, nint commandArg)
    {
        // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1
        // calls 196-201): ADOX.Views.Append(name, cmd) creates a saved zero-parameter SELECT query in ACCDB.
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (_catalog!.ActiveConnection!.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxReadOnly", "ADOX.Views.Append on a read-only Connection is not recorded"));
        }
        if (!session.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNonAccdb", "ADOX.Views.Append on a non-ACCDB file is not recorded"));
        }
        if (session.Transactions.Depth != 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxInsideTransaction", "ADOX.Views.Append inside a transaction is not recorded"));
        }
        if (Args.Text(nameArg) is not { } name || string.IsNullOrWhiteSpace(name))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewsAppendArgument", "ADOX.Views.Append requires a non-empty BSTR view name"));
        }
        if (AdoxRegistration.ObjectOf<CommandObject>(commandArg) is not { } cmd)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewsAppendArgument", "ADOX.Views.Append requires an ADODB.Command object"));
        }
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(cmd.CommandTextValue, isAdoDdl: true, allowOwnerAccess: true);
        if (!compiled.Succeeded)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewsAppendSql", compiled.Failure?.Message ?? "ADOX.Views.Append SQL compilation failed"));
        }
        if (compiled.Family != QueryFamily.Select || compiled.Rows!.Any(static r => r.Attribute == QueryAttributes.Parameter))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewsAppendBody", $"ADOX.Views.Append requires a zero-parameter SELECT query (got {compiled.Family})"));
        }
        if (session.Core.HasPendingExternalCatalogWrites())
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CrossSessionDdlStaleCatalog", "ADOX.Views.Append on a Connection with stale catalog pages is not recorded"));
        }
        session.Core.RefreshBeforeWrite(allPages: false);
        _catalog.ActiveConnection.ClearErrors();
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        SchemaOutcome outcome = writer.CreateQueryDef(
            session.Transactions,
            new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!, IsAdoDdl: true),
            nowBits,
            nowBits,
            out _);
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
            _catalog.ActiveConnection.IncrementDdlGeneration();
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewsAppendRefused", refused.NotWritten ?? $"ADOX.Views.Append '{name}' refused with ACE error {refused.Error}"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewsAppendAcceptedError", mutErr.Describe()));
        }
        return CallResult.Nothing;
    }

    private CallResult Delete(nint arg)
    {
        // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1
        // calls 202-208): ADOX.Views.Delete(name) deletes the saved view query in ACCDB.
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (_catalog!.ActiveConnection!.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        List<CatalogEntry> views = CatalogViews(session);
        CatalogEntry? target = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < views.Count)
            {
                target = views[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            target = views.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null)
        {
            return AdoxRegistration.ItemNotFound("ADOX.Views");
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxReadOnly", "ADOX.Views.Delete on a read-only Connection is not recorded"));
        }
        if (!session.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNonAccdb", "ADOX.Views.Delete on a non-ACCDB file is not recorded"));
        }
        if (session.Transactions.Depth != 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxInsideTransaction", "ADOX.Views.Delete inside a transaction is not recorded"));
        }
        if (session.Core.HasPendingExternalCatalogWrites())
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CrossSessionDdlStaleCatalog", "ADOX.Views.Delete on a Connection with stale catalog pages is not recorded"));
        }
        session.Core.RefreshBeforeWrite(allPages: false);
        _catalog.ActiveConnection.ClearErrors();
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        SchemaOutcome outcome = writer.DeleteQueryDef(session.Transactions, target.Name, out _, isAdoDdl: true);
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
            _catalog.ActiveConnection.IncrementDdlGeneration();
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewsDeleteRefused", refused.NotWritten ?? $"ADOX.Views.Delete '{target.Name}' refused with ACE error {refused.Error}"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewsDeleteAcceptedError", mutErr.Describe()));
        }
        Evict(target.Name);
        _catalog.EvictCachedTable(target.Name);
        return CallResult.Nothing;
    }
}

/// <summary>ADOX.View object in <see cref="AdoxViewsObject"/>.</summary>
internal sealed unsafe class AdoxViewObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.View);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", static (self, _) => Text(((AdoxViewObject)self)._name))
        .Get("Command", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewCommand", "ADOX.View.Command is not recorded")))
        .Put("Command", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewCommand", "ADOX.View.Command is not recorded")))
        .PutRef("Command", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewCommand", "ADOX.View.Command is not recorded")))
        .Get("DateCreated", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewDates", "ADOX.View.DateCreated is not recorded")))
        .Get("DateModified", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxViewDates", "ADOX.View.DateModified is not recorded")));

    private readonly string _name;

    public AdoxViewObject(string name) : base(Decl, Vtable, "ADOX.View")
    {
        _name = name;
    }

    protected override OperationTable Table => Operations;
}

/// <summary>ADOX.Procedures collection on <see cref="AdoxCatalogObject"/> (evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb 8efbd67ea8.a1 calls 244-246 ACCDB, 389-391 Jet 4 MDB).</summary>
internal sealed unsafe class AdoxProceduresObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Procedures);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", static (self, _) => ((AdoxProceduresObject)self).GetCount())
        .Method("Refresh", static (self, _) => ((AdoxProceduresObject)self).Refresh())
        .Get("Item", static (self, args) => ((AdoxProceduresObject)self).Item(args[0]))
        .Method("Append", static (self, args) => ((AdoxProceduresObject)self).Append(args[0], args[1]))
        .Method("Delete", static (self, args) => ((AdoxProceduresObject)self).Delete(args[0]));

    private AdoxCatalogObject? _catalog;
    private readonly Dictionary<string, AdoxProcedureObject> _procedureObjects = new(StringComparer.OrdinalIgnoreCase);

    public AdoxProceduresObject(AdoxCatalogObject catalog) : base(Decl, Vtable, "ADOX.Procedures")
    {
        _catalog = catalog;
    }

    protected override OperationTable Table => Operations;

    internal void InvalidateOwner() => _catalog = null;

    internal void ClearCache()
    {
        foreach (AdoxProcedureObject proc in _procedureObjects.Values)
        {
            proc.Release();
        }
        _procedureObjects.Clear();
    }

    internal void Evict(string name)
    {
        if (_procedureObjects.Remove(name, out AdoxProcedureObject? proc))
        {
            proc.Release();
        }
    }

    protected override void OnFinalRelease()
    {
        _catalog = null;
        ClearCache();
        base.OnFinalRelease();
    }

    private AdoOpenSession? ActiveSession(out CallResult? errorResult)
    {
        if (_catalog?.ActiveConnection is { } activeConn && !activeConn.TryEnsureConnected(out CallResult? connRes))
        {
            errorResult = connRes;
            return null;
        }
        if (_catalog is null || _catalog.ActiveConnection is not { IsOpen: true, OpenSession: { } session })
        {
            errorResult = CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxNoActiveConnection",
                "ADOX.Procedures requires an open CalcDb ADODB.Connection assigned to Catalog.ActiveConnection"));
            return null;
        }
        errorResult = null;
        return session;
    }

    private static List<CatalogEntry>? CatalogProcedures(AdoOpenSession session, out Failure? refusal)
    {
        refusal = null;
        var procedures = new List<CatalogEntry>();
        if (session.Catalog.TablesContainer is int container)
        {
            foreach (CatalogEntry entry in session.Catalog.Entries)
            {
                if (entry.ParentId != container || entry.Type != 5)
                {
                    continue;
                }
                if (session.FindSavedQuery(entry.Name) is not { } sq)
                {
                    continue;
                }
                if (sq.Family == QueryFamily.Select)
                {
                    if (!AdoSchema.IsZeroParamView(session, sq))
                    {
                        procedures.Add(entry);
                    }
                }
                else
                {
                    refusal = Failure.NotModelled(
                        "NotModelled.AdoxProcedureFamily",
                        $"ADOX.Procedures for saved query '{entry.Name}' ({sq.Family}) is not recorded");
                    return null;
                }
            }
        }
        procedures.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return procedures;
    }

    private CallResult GetCount()
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (CatalogProcedures(session, out Failure? refusal) is not { } procedures)
        {
            return CallResult.Fail(refusal!);
        }
        return Int32(procedures.Count);
    }

    private CallResult Refresh()
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (CatalogProcedures(session, out Failure? refusal) is not { } procedures)
        {
            return CallResult.Fail(refusal!);
        }
        var currentNames = new HashSet<string>(procedures.Select(static e => e.Name), StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, AdoxProcedureObject> pair in _procedureObjects.ToArray())
        {
            if (!currentNames.Contains(pair.Key))
            {
                pair.Value.Release();
                _procedureObjects.Remove(pair.Key);
            }
        }
        return CallResult.Nothing;
    }

    private CallResult Item(nint arg)
    {
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (CatalogProcedures(session, out Failure? refusal) is not { } procedures)
        {
            return CallResult.Fail(refusal!);
        }
        CatalogEntry? target = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < procedures.Count)
            {
                target = procedures[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            target = procedures.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null)
        {
            return AdoxRegistration.ItemNotFound("ADOX.Procedures");
        }
        if (_procedureObjects.TryGetValue(target.Name, out AdoxProcedureObject? cached))
        {
            return Object(cached);
        }
        var proc = new AdoxProcedureObject(target.Name);
        _procedureObjects[target.Name] = proc;
        return Object(proc);
    }

    private CallResult Append(nint nameArg, nint commandArg)
    {
        // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1
        // calls 213-215): ADOX.Procedures.Append(name, cmd) creates a saved parameterized query in ACCDB.
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (_catalog!.ActiveConnection!.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxReadOnly", "ADOX.Procedures.Append on a read-only Connection is not recorded"));
        }
        if (!session.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNonAccdb", "ADOX.Procedures.Append on a non-ACCDB file is not recorded"));
        }
        if (session.Transactions.Depth != 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxInsideTransaction", "ADOX.Procedures.Append inside a transaction is not recorded"));
        }
        if (Args.Text(nameArg) is not { } name || string.IsNullOrWhiteSpace(name))
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProceduresAppendArgument", "ADOX.Procedures.Append requires a non-empty BSTR procedure name"));
        }
        if (AdoxRegistration.ObjectOf<CommandObject>(commandArg) is not { } cmd)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProceduresAppendArgument", "ADOX.Procedures.Append requires an ADODB.Command object"));
        }
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(cmd.CommandTextValue, isAdoDdl: true);
        if (!compiled.Succeeded)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProceduresAppendSql", compiled.Failure?.Message ?? "ADOX.Procedures.Append SQL compilation failed"));
        }
        if (compiled.Family != QueryFamily.Select || !compiled.Rows!.Any(static r => r.Attribute == QueryAttributes.Parameter))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxProceduresAppendBody",
                $"ADOX.Procedures.Append requires a parameterized SELECT query (got {compiled.Family})"));
        }
        if (session.Core.HasPendingExternalCatalogWrites())
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CrossSessionDdlStaleCatalog", "ADOX.Procedures.Append on a Connection with stale catalog pages is not recorded"));
        }
        session.Core.RefreshBeforeWrite(allPages: false);
        _catalog.ActiveConnection.ClearErrors();
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        SchemaOutcome outcome = writer.CreateQueryDef(
            session.Transactions,
            new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!, IsAdoDdl: true),
            nowBits,
            nowBits,
            out _);
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
            _catalog.ActiveConnection.IncrementDdlGeneration();
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProceduresAppendRefused", refused.NotWritten ?? $"ADOX.Procedures.Append '{name}' refused with ACE error {refused.Error}"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProceduresAppendAcceptedError", mutErr.Describe()));
        }
        return CallResult.Nothing;
    }

    private CallResult Delete(nint arg)
    {
        // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1
        // calls 216-221): ADOX.Procedures.Delete(name) deletes the saved procedure query in ACCDB.
        if (ActiveSession(out CallResult? sessionErr) is not { } session)
        {
            return sessionErr!.Value;
        }
        if (_catalog!.ActiveConnection!.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (CatalogProcedures(session, out Failure? refusal) is not { } procedures)
        {
            return CallResult.Fail(refusal!);
        }
        CatalogEntry? target = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < procedures.Count)
            {
                target = procedures[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            target = procedures.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null)
        {
            return AdoxRegistration.ItemNotFound("ADOX.Procedures");
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxReadOnly", "ADOX.Procedures.Delete on a read-only Connection is not recorded"));
        }
        if (!session.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNonAccdb", "ADOX.Procedures.Delete on a non-ACCDB file is not recorded"));
        }
        if (session.Transactions.Depth != 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxInsideTransaction", "ADOX.Procedures.Delete inside a transaction is not recorded"));
        }
        if (session.Core.HasPendingExternalCatalogWrites())
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CrossSessionDdlStaleCatalog", "ADOX.Procedures.Delete on a Connection with stale catalog pages is not recorded"));
        }
        session.Core.RefreshBeforeWrite(allPages: false);
        _catalog.ActiveConnection.ClearErrors();
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        SchemaOutcome outcome = writer.DeleteQueryDef(session.Transactions, target.Name, out _, isAdoDdl: true);
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
            _catalog.ActiveConnection.IncrementDdlGeneration();
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProceduresDeleteRefused", refused.NotWritten ?? $"ADOX.Procedures.Delete '{target.Name}' refused with ACE error {refused.Error}"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProceduresDeleteAcceptedError", mutErr.Describe()));
        }
        Evict(target.Name);
        return CallResult.Nothing;
    }
}

/// <summary>ADOX.Procedure object in <see cref="AdoxProceduresObject"/>.</summary>
internal sealed unsafe class AdoxProcedureObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Procedure);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", static (self, _) => Text(((AdoxProcedureObject)self)._name))
        .Get("Command", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProcedureCommand", "ADOX.Procedure.Command is not recorded")))
        .Put("Command", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProcedureCommand", "ADOX.Procedure.Command is not recorded")))
        .PutRef("Command", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProcedureCommand", "ADOX.Procedure.Command is not recorded")))
        .Get("DateCreated", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProcedureDates", "ADOX.Procedure.DateCreated is not recorded")))
        .Get("DateModified", static (_, _) => CallResult.Fail(Failure.NotModelled("NotModelled.AdoxProcedureDates", "ADOX.Procedure.DateModified is not recorded")));

    private readonly string _name;

    public AdoxProcedureObject(string name) : base(Decl, Vtable, "ADOX.Procedure")
    {
        _name = name;
    }

    protected override OperationTable Table => Operations;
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
        .Get("Type", static (self, _) => Text(((AdoxTableObject)self)._tableType))
        .Get("Indexes", static (self, _) => ((AdoxTableObject)self).GetIndexes())
        .Get("Keys", static (self, _) => ((AdoxTableObject)self).GetKeys())
        .Get("ParentCatalog", static (self, _) => ((AdoxTableObject)self).GetParentCatalog())
        .Put("ParentCatalog", static (self, args) => ((AdoxTableObject)self).PutParentCatalog(args[0]))
        .PutRef("ParentCatalog", static (self, args) => ((AdoxTableObject)self).PutParentCatalog(args[0]));

    private readonly AdoxColumnsObject _columns;
    private readonly AdoxIndexesObject _indexes;
    private readonly AdoxKeysObject _keys;
    private WeakReference<AdoxCatalogObject>? _parentCatalog;
    private string _name;
    private string _tableType;
    private bool _isCatalogBound;

    public AdoxTableObject(string name = "", AdoxCatalogObject? parentCatalog = null, string tableType = "") : base(Decl, Vtable, "ADOX.Table")
    {
        _name = name;
        _tableType = tableType;
        _parentCatalog = parentCatalog is { IsReleased: false } ? new WeakReference<AdoxCatalogObject>(parentCatalog) : null;
        _columns = new AdoxColumnsObject(this);
        _indexes = new AdoxIndexesObject(this);
        _keys = new AdoxKeysObject(this);
    }

    public static int Create(HostBinding binding, nint outer, in Guid iid, nint* result) =>
        Publish(new AdoxTableObject(), outer, iid, result);

    protected override OperationTable Table => Operations;

    internal string TableName => _name;

    internal bool IsCatalogBound => _isCatalogBound;

    internal void MarkCatalogBound() => _isCatalogBound = true;

    internal void SetTableType(string tableType) => _tableType = tableType;

    internal AdoxCatalogObject? ParentCatalog =>
        _parentCatalog is not null && _parentCatalog.TryGetTarget(out AdoxCatalogObject? cat) && !cat.IsReleased ? cat : null;

    internal IReadOnlyList<AdoxColumnObject> ColumnsCollection => _columns.Items;

    internal IReadOnlyList<AdoxKeyObject> KeysCollection => _keys.Items;

    internal void ResetColumnsForRefresh() => _columns.ResetForRefresh();

    internal void ResetIndexesAndKeysForRefresh()
    {
        _indexes.ResetForRefresh();
        _keys.ResetForRefresh();
    }

    internal void SetColumnsRefusal(Failure? refusal) => _columns.SetRefusal(refusal);

    internal void SetIndexesRefusal(Failure? refusal) => _indexes.SetRefusal(refusal);

    internal void SetKeysRefusal(Failure? refusal) => _keys.SetRefusal(refusal);

    internal void PopulateExistingColumn(
        string name,
        int dataType,
        int definedSize,
        byte precision,
        byte numericScale,
        bool autoIncrement,
        bool required,
        int attributes = 0,
        Failure? typeRefusal = null) =>
        _columns.PopulateExisting(name, dataType, definedSize, precision, numericScale, autoIncrement, required, attributes, typeRefusal);

    internal void PopulateExistingIndex(string name, bool primaryKey, bool unique, int indexNulls = 1, bool isForeignKey = false) =>
        _indexes.PopulateExisting(name, primaryKey, unique, indexNulls, isForeignKey);

    internal void PopulateExistingKey(string name, int keyType, string relatedTable) =>
        _keys.PopulateExisting(name, keyType, relatedTable);

    private CallResult GetColumns() => Object(_columns);

    private CallResult GetIndexes() => Object(_indexes);

    private CallResult GetKeys() => Object(_keys);

    private CallResult PutName(nint arg)
    {
        if (_isCatalogBound)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxLiveTableRename",
                "Renaming a catalog-bound ADOX.Table via Table.Name is not recorded"));
        }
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
        ParentCatalog is { } cat ? Object(cat) : CallResult.Of(OwnedVariant.Empty());

    internal void BindCatalog(AdoxCatalogObject catalog)
    {
        _parentCatalog = new WeakReference<AdoxCatalogObject>(catalog);
        foreach (AdoxColumnObject col in _columns.Items)
        {
            if (col.ParentCatalog is null)
            {
                col.SetParentCatalog(catalog);
            }
        }
    }

    private CallResult PutParentCatalog(nint arg)
    {
        if (AdoxRegistration.IsNothingObject(arg))
        {
            _parentCatalog = null;
            foreach (AdoxColumnObject col in _columns.Items)
            {
                col.ClearParentCatalog();
            }
            return CallResult.Nothing;
        }
        if (AdoxRegistration.ObjectOf<AdoxCatalogObject>(arg) is not { } catalog)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxTableParentCatalog",
                "ADOX.Table.ParentCatalog requires a CalcDb ADOX.Catalog"));
        }
        _parentCatalog = new WeakReference<AdoxCatalogObject>(catalog);
        foreach (AdoxColumnObject col in _columns.Items)
        {
            col.SetParentCatalog(catalog);
        }
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        _parentCatalog = null;
        _columns.InvalidateTable();
        _columns.Release();
        _indexes.InvalidateTable();
        _indexes.Release();
        _keys.InvalidateTable();
        _keys.Release();
        base.OnFinalRelease();
    }
}

/// <summary>ADOX.Indexes collection on <see cref="AdoxTableObject"/> (evidence/r-q109-ready-gate 8efbd67ea8.a1; evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb 86a16034a8.a1 calls 72-113).</summary>
internal sealed unsafe class AdoxIndexesObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Indexes);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", static (self, _) => ((AdoxIndexesObject)self).GetCount())
        .Method("Refresh", static (self, _) => ((AdoxIndexesObject)self).Refresh())
        .Get("Item", static (self, args) => ((AdoxIndexesObject)self).Item(args[0]))
        .Method("Append", static (self, args) => ((AdoxIndexesObject)self).Append(args))
        .Method("Delete", static (self, args) => ((AdoxIndexesObject)self).Delete(args[0]));

    private AdoxTableObject? _table;
    private readonly List<AdoxIndexObject> _items = [];
    private Failure? _refusal;

    public AdoxIndexesObject(AdoxTableObject table) : base(Decl, Vtable, "ADOX.Indexes")
    {
        _table = table;
    }

    protected override OperationTable Table => Operations;

    internal void InvalidateTable() => _table = null;

    internal void SetRefusal(Failure? refusal) => _refusal = refusal;

    internal void ResetForRefresh()
    {
        _refusal = null;
        foreach (AdoxIndexObject idx in _items)
        {
            idx.Release();
        }
        _items.Clear();
    }

    internal void PopulateExisting(string name, bool primaryKey, bool unique, int indexNulls = 1, bool isForeignKey = false) =>
        _items.Add(new AdoxIndexObject(name, primaryKey, unique, indexNulls, clustered: false, isForeignKey));

    private CallResult GetCount() =>
        _refusal is { } r ? CallResult.Fail(r) : Int32(_items.Count);

    private CallResult Refresh()
    {
        if (_table is { IsCatalogBound: true, ParentCatalog.ActiveConnection: { IsOpen: true, OpenSession: { } session } })
        {
            AdoxTablesObject.RefreshTableMetadata(session, _table);
        }
        return CallResult.Nothing;
    }

    private CallResult Item(nint arg)
    {
        if (_refusal is { } r)
        {
            return CallResult.Fail(r);
        }
        AdoxIndexObject? match = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < _items.Count)
            {
                match = _items[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            match = _items.FirstOrDefault(i => string.Equals(i.IndexName, name, StringComparison.OrdinalIgnoreCase));
        }
        return match is not null ? Object(match) : AdoxRegistration.ItemNotFound("ADOX.Indexes");
    }

    private CallResult Append(ReadOnlySpan<nint> args)
    {
        if (_table is not { IsCatalogBound: true })
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxDraftIndexesAppend",
                "ADOX.Indexes.Append on a draft (non-catalog-bound) Table is not recorded"));
        }
        if (_table.ParentCatalog?.ActiveConnection is not { IsOpen: true, OpenSession: { } session } cn)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxNoActiveConnection",
                "ADOX.Indexes.Append requires an open CalcDb ADODB.Connection"));
        }
        if (cn.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxReadOnly", "ADOX.Indexes.Append on a read-only Connection is not recorded"));
        }
        if (!session.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNonAccdb", "ADOX.Indexes.Append on a non-ACCDB file is not recorded"));
        }
        if (session.Transactions.Depth != 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxInsideTransaction", "ADOX.Indexes.Append inside a transaction is not recorded"));
        }
        if (args.Length == 0 || args[0] == 0 || AdoxRegistration.ObjectOf<AdoxIndexObject>(args[0]) is not { } indexObj)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxIndexesAppendArgument",
                "ADOX.Indexes.Append with a non-Index object is not recorded"));
        }
        if (string.IsNullOrWhiteSpace(indexObj.IndexName) || indexObj.ColumnsCollection.Count != 1)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxIndexesAppendShape",
                "ADOX.Indexes.Append is recorded only for a single-column Index with a non-empty Name"));
        }
        if (indexObj.IsPrimaryKey || indexObj.IsUnique || indexObj.IsClustered)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxIndexesAppendShape",
                $"ADOX.Indexes.Append with PrimaryKey={indexObj.IsPrimaryKey}, Unique={indexObj.IsUnique}, Clustered={indexObj.IsClustered} is not recorded"));
        }
        if (indexObj.IndexNulls != 1)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxIndexesAppendNulls",
                $"ADOX.Indexes.Append with IndexNulls={indexObj.IndexNulls} is not recorded (only default adIndexNullsDisallow=1 is recorded)"));
        }
        if (session.Core.HasPendingExternalCatalogWrites())
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CrossSessionDdlStaleCatalog", "ADOX.Indexes.Append on a Connection with stale catalog pages is not recorded"));
        }
        session.Core.RefreshBeforeWrite(allPages: false);
        cn.ClearErrors();
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        string[] colNames = [.. indexObj.ColumnsCollection.Select(static c => c.ColumnName)];
        var newIndex = new NewIndex(
            indexObj.IndexName,
            colNames,
            PrimaryKey: indexObj.IsPrimaryKey,
            Unique: indexObj.IsUnique && !indexObj.IsPrimaryKey,
            DisallowNull: !indexObj.IsPrimaryKey && indexObj.IndexNulls == 1,
            IgnoreNull: !indexObj.IsPrimaryKey && indexObj.IndexNulls == 2);
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        SchemaOutcome outcome = writer.CreateIndex(
            session.Transactions,
            new CreateIndexRequest(_table.TableName, newIndex, SchemaRoute.Sql),
            nowBits);
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
            cn.IncrementDdlGeneration();
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxIndexesAppendRefused",
                refused.NotWritten ?? $"ADOX.Indexes.Append '{indexObj.IndexName}' refused with ACE error {refused.Error}"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxIndexesAppendAcceptedError", mutErr.Describe()));
        }
        AdoxTablesObject.RefreshTableMetadata(session, _table);
        return CallResult.Nothing;
    }

    private CallResult Delete(nint arg)
    {
        if (_table is not { IsCatalogBound: true })
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxDraftIndexesDelete",
                "ADOX.Indexes.Delete on a draft Table is not recorded"));
        }
        if (_table.ParentCatalog?.ActiveConnection is not { IsOpen: true, OpenSession: { } session } cn)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxNoActiveConnection",
                "ADOX.Indexes.Delete requires an open CalcDb ADODB.Connection"));
        }
        if (cn.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxReadOnly", "ADOX.Indexes.Delete on a read-only Connection is not recorded"));
        }
        if (!session.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNonAccdb", "ADOX.Indexes.Delete on a non-ACCDB file is not recorded"));
        }
        if (session.Transactions.Depth != 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxInsideTransaction", "ADOX.Indexes.Delete inside a transaction is not recorded"));
        }
        AdoxIndexObject? target = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < _items.Count)
            {
                target = _items[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            target = _items.FirstOrDefault(i => string.Equals(i.IndexName, name, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null)
        {
            return AdoxRegistration.ItemNotFound("ADOX.Indexes");
        }
        if (target.IsPrimaryKey)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxIndexesDeletePrimaryKey",
                $"ADOX.Indexes.Delete on primary key index '{target.IndexName}' is not recorded"));
        }
        if (target.IsForeignKey)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxIndexesDeleteForeignKey",
                $"ADOX.Indexes.Delete on foreign-key backing index '{target.IndexName}' is not recorded"));
        }
        if (session.Core.HasPendingExternalCatalogWrites())
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CrossSessionDdlStaleCatalog", "ADOX.Indexes.Delete on a Connection with stale catalog pages is not recorded"));
        }
        session.Core.RefreshBeforeWrite(allPages: false);
        cn.ClearErrors();
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        SchemaOutcome outcome = writer.DropIndex(
            session.Transactions,
            new DropIndexRequest(_table.TableName, target.IndexName, SchemaRoute.Sql),
            nowBits);
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
            cn.IncrementDdlGeneration();
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxIndexesDeleteRefused",
                refused.NotWritten ?? $"ADOX.Indexes.Delete '{target.IndexName}' refused with ACE error {refused.Error}"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxIndexesDeleteAcceptedError", mutErr.Describe()));
        }
        AdoxTablesObject.RefreshTableMetadata(session, _table);
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        _table = null;
        ResetForRefresh();
        base.OnFinalRelease();
    }
}

/// <summary>ADOX.Index object (coclass CLSID {0000061E-0000-0010-8000-00AA006D2EA4}, default interface _Index).</summary>
internal sealed unsafe class AdoxIndexObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Index);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", static (self, _) => Text(((AdoxIndexObject)self).IndexName))
        .Put("Name", static (self, args) => ((AdoxIndexObject)self).PutName(args[0]))
        .Get("Clustered", static (self, _) => Bool(((AdoxIndexObject)self)._clustered))
        .Put("Clustered", static (self, args) => ((AdoxIndexObject)self).PutClustered(args[0]))
        .Get("IndexNulls", static (self, _) => Int32(((AdoxIndexObject)self)._indexNulls))
        .Put("IndexNulls", static (self, args) => ((AdoxIndexObject)self).PutIndexNulls(args[0]))
        .Get("PrimaryKey", static (self, _) => Bool(((AdoxIndexObject)self)._primaryKey))
        .Put("PrimaryKey", static (self, args) => ((AdoxIndexObject)self).PutPrimaryKey(args[0]))
        .Get("Unique", static (self, _) => Bool(((AdoxIndexObject)self)._unique))
        .Put("Unique", static (self, args) => ((AdoxIndexObject)self).PutUnique(args[0]))
        .Get("Columns", static (self, _) => Object(((AdoxIndexObject)self)._columns));

    private readonly AdoxColumnsObject _columns;
    private string _name;
    private bool _primaryKey;
    private bool _unique;
    private bool _clustered;
    private int _indexNulls;
    private readonly bool _isForeignKey;

    public AdoxIndexObject(string name = "", bool primaryKey = false, bool unique = false, int indexNulls = 1, bool clustered = false, bool isForeignKey = false) : base(Decl, Vtable, "ADOX.Index")
    {
        _name = name;
        _primaryKey = primaryKey;
        _unique = unique;
        _indexNulls = indexNulls;
        _clustered = clustered;
        _isForeignKey = isForeignKey;
        _columns = new AdoxColumnsObject(table: null);
    }

    public static int Create(HostBinding binding, nint outer, in Guid iid, nint* result) =>
        Publish(new AdoxIndexObject(), outer, iid, result);

    internal string IndexName => _name;

    internal bool IsPrimaryKey => _primaryKey;

    internal bool IsUnique => _unique;

    internal bool IsClustered => _clustered;

    internal bool IsForeignKey => _isForeignKey;

    internal int IndexNulls => _indexNulls;

    internal IReadOnlyList<AdoxColumnObject> ColumnsCollection => _columns.Items;

    protected override OperationTable Table => Operations;

    private CallResult PutName(nint arg)
    {
        if (Args.Text(arg) is not { } name)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxIndexName", "ADOX.Index.Name requires a BSTR"));
        }
        _name = name;
        return CallResult.Nothing;
    }

    private CallResult PutClustered(nint arg)
    {
        if (AdoArgs.Bool(arg) is not bool clustered)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxIndexClustered", "ADOX.Index.Clustered requires a Boolean"));
        }
        _clustered = clustered;
        return CallResult.Nothing;
    }

    private CallResult PutIndexNulls(nint arg)
    {
        if (AdoArgs.Int32(arg) is not int nulls)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxIndexNulls", "ADOX.Index.IndexNulls requires AllowNullsEnum"));
        }
        _indexNulls = nulls;
        return CallResult.Nothing;
    }

    private CallResult PutPrimaryKey(nint arg)
    {
        if (AdoArgs.Bool(arg) is not bool primary)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxIndexPrimaryKey", "ADOX.Index.PrimaryKey requires a Boolean"));
        }
        _primaryKey = primary;
        return CallResult.Nothing;
    }

    private CallResult PutUnique(nint arg)
    {
        if (AdoArgs.Bool(arg) is not bool unique)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxIndexUnique", "ADOX.Index.Unique requires a Boolean"));
        }
        _unique = unique;
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        _columns.InvalidateTable();
        _columns.Release();
        base.OnFinalRelease();
    }
}

/// <summary>ADOX.Keys collection on <see cref="AdoxTableObject"/> (evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb 8efbd67ea8.a1 calls 237-239, 255-276 ACCDB; 382-384, 400-421 Jet 4 MDB).</summary>
internal sealed unsafe class AdoxKeysObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Keys);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Count", static (self, _) => ((AdoxKeysObject)self).GetCount())
        .Method("Refresh", static (self, _) => ((AdoxKeysObject)self).Refresh())
        .Get("Item", static (self, args) => ((AdoxKeysObject)self).Item(args[0]))
        .Method("Append", static (self, args) => ((AdoxKeysObject)self).Append(args))
        .Method("Delete", static (self, args) => ((AdoxKeysObject)self).Delete(args[0]));

    private AdoxTableObject? _table;
    private readonly List<AdoxKeyObject> _items = [];
    private Failure? _refusal;

    public AdoxKeysObject(AdoxTableObject table) : base(Decl, Vtable, "ADOX.Keys")
    {
        _table = table;
    }

    protected override OperationTable Table => Operations;

    internal IReadOnlyList<AdoxKeyObject> Items => _items;

    internal void InvalidateTable() => _table = null;

    internal void SetRefusal(Failure? refusal) => _refusal = refusal;

    internal void ResetForRefresh()
    {
        _refusal = null;
        foreach (AdoxKeyObject key in _items)
        {
            key.Release();
        }
        _items.Clear();
    }

    internal void PopulateExisting(string name, int keyType, string relatedTable) =>
        _items.Add(new AdoxKeyObject(name, keyType, relatedTable));

    private CallResult GetCount() =>
        _refusal is { } r ? CallResult.Fail(r) : Int32(_items.Count);

    private CallResult Refresh()
    {
        if (_table is { IsCatalogBound: true, ParentCatalog.ActiveConnection: { IsOpen: true, OpenSession: { } session } })
        {
            AdoxTablesObject.RefreshTableMetadata(session, _table);
        }
        return CallResult.Nothing;
    }

    private CallResult Item(nint arg)
    {
        if (_refusal is { } r)
        {
            return CallResult.Fail(r);
        }
        AdoxKeyObject? match = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < _items.Count)
            {
                match = _items[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            match = _items.FirstOrDefault(k => string.Equals(k.KeyName, name, StringComparison.OrdinalIgnoreCase));
        }
        return match is not null ? Object(match) : AdoxRegistration.ItemNotFound("ADOX.Keys");
    }

    private CallResult Append(ReadOnlySpan<nint> args)
    {
        if (args.Length == 0 || args[0] == 0 || AdoxRegistration.ObjectOf<AdoxKeyObject>(args[0]) is not { } keyObj)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxKeysAppendArgument",
                "ADOX.Keys.Append with a non-Key object is not recorded"));
        }
        if (_table is { IsCatalogBound: true })
        {
            // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1
            // calls 130-192): live Keys.Append supports PK (Type=1) and FK (Type=2) on catalog-bound ACCDB tables.
            if (_table.ParentCatalog?.ActiveConnection is not { IsOpen: true, OpenSession: { } session } cn)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxNoActiveConnection",
                    "ADOX.Keys.Append requires an open CalcDb ADODB.Connection"));
            }
            if (cn.CheckNotConnectingOrExecuting(out CallResult? connRes))
            {
                return connRes!.Value;
            }
            if (session.ReadOnly)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxReadOnly", "ADOX.Keys.Append on a read-only Connection is not recorded"));
            }
            if (!session.Profile.IsAce)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNonAccdb", "ADOX.Keys.Append on a non-ACCDB file is not recorded"));
            }
            if (session.Transactions.Depth != 0)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxInsideTransaction", "ADOX.Keys.Append inside a transaction is not recorded"));
            }
            if (string.IsNullOrWhiteSpace(keyObj.KeyName) || keyObj.ColumnsCollection.Count == 0)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxLiveKeysAppendShape", "ADOX.Keys.Append requires a Key with a non-empty Name and at least one Column"));
            }
            if (keyObj.UpdateRule != 0 || keyObj.DeleteRule != 0)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxLiveKeysAppendRules", $"ADOX.Key '{keyObj.KeyName}' UpdateRule={keyObj.UpdateRule}/DeleteRule={keyObj.DeleteRule} is not recorded on live Keys.Append"));
            }
            if (session.Core.HasPendingExternalCatalogWrites())
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CrossSessionDdlStaleCatalog", "ADOX.Keys.Append on a Connection with stale catalog pages is not recorded"));
            }
            session.Core.RefreshBeforeWrite(allPages: false);
            cn.ClearErrors();
            if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
            }
            string[] cols = [.. keyObj.ColumnsCollection.Select(static c => c.ColumnName)];
            ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
            SchemaOutcome outcome;
            if (keyObj.KeyType == 1) // adKeyPrimary
            {
                outcome = writer.CreateIndex(
                    session.Transactions,
                    new CreateIndexRequest(_table.TableName, new NewIndex(keyObj.KeyName, cols, PrimaryKey: true), SchemaRoute.Sql),
                    nowBits);
            }
            else if (keyObj.KeyType == 2) // adKeyForeign
            {
                if (string.IsNullOrWhiteSpace(keyObj.RelatedTable))
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxLiveKeysAppend", $"ADOX foreign Key '{keyObj.KeyName}' requires RelatedTable"));
                }
                string[] refCols = new string[keyObj.ColumnsCollection.Count];
                for (int i = 0; i < keyObj.ColumnsCollection.Count; i++)
                {
                    string rc = keyObj.ColumnsCollection[i].RelatedColumn;
                    if (string.IsNullOrWhiteSpace(rc))
                    {
                        return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxLiveKeysAppend", $"ADOX foreign Key '{keyObj.KeyName}' requires RelatedColumn on every column"));
                    }
                    refCols[i] = rc;
                }
                outcome = writer.AddForeignKey(
                    session.Transactions,
                    new AddForeignKeyRequest(_table.TableName, new NewForeignKey(keyObj.KeyName, cols, keyObj.RelatedTable, refCols), SchemaRoute.Sql),
                    nowBits,
                    nowBits);
            }
            else
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxLiveKeysAppend", $"ADOX.Keys.Append with Key Type={keyObj.KeyType} is not recorded"));
            }
            if (outcome.PublishedAny || outcome.Succeeded)
            {
                session.SqlSchemaPublished(outcome.ExtentPages);
                cn.IncrementDdlGeneration();
            }
            if (outcome.Refused is { } refused)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxLiveKeysAppendRefused",
                    refused.NotWritten ?? $"ADOX.Keys.Append '{keyObj.KeyName}' refused with ACE error {refused.Error}"));
            }
            if (outcome.Accepted.Error is { } mutErr)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxLiveKeysAppendAcceptedError", mutErr.Describe()));
            }
            AdoxTablesObject.RefreshTableMetadata(session, _table);
            return CallResult.Nothing;
        }
        if (_items.Contains(keyObj))
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxKeysDuplicate",
                "ADOX.Keys.Append with an already-appended Key is not recorded"));
        }
        keyObj.AddRef();
        _items.Add(keyObj);
        return CallResult.Nothing;
    }

    private CallResult Delete(nint arg)
    {
        if (_table is not { IsCatalogBound: true })
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxDraftKeysDelete", "ADOX.Keys.Delete on a draft Table is not recorded"));
        }
        if (_table.ParentCatalog?.ActiveConnection is not { IsOpen: true, OpenSession: { } session } cn)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNoActiveConnection", "ADOX.Keys.Delete requires an open CalcDb ADODB.Connection"));
        }
        if (cn.CheckNotConnectingOrExecuting(out CallResult? connRes))
        {
            return connRes!.Value;
        }
        if (session.ReadOnly)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxReadOnly", "ADOX.Keys.Delete on a read-only Connection is not recorded"));
        }
        if (!session.Profile.IsAce)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNonAccdb", "ADOX.Keys.Delete on a non-ACCDB file is not recorded"));
        }
        if (session.Transactions.Depth != 0)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxInsideTransaction", "ADOX.Keys.Delete inside a transaction is not recorded"));
        }
        AdoxKeyObject? target = null;
        if (AdoxRegistration.IsIntegerVariant(arg))
        {
            if (AdoArgs.Int32(arg) is int index && index >= 0 && index < _items.Count)
            {
                target = _items[index];
            }
        }
        else if (Args.Text(arg) is { } name)
        {
            target = _items.FirstOrDefault(k => string.Equals(k.KeyName, name, StringComparison.OrdinalIgnoreCase));
        }
        if (target is null)
        {
            return AdoxRegistration.ItemNotFound("ADOX.Keys");
        }
        if (session.Core.HasPendingExternalCatalogWrites())
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.CrossSessionDdlStaleCatalog", "ADOX.Keys.Delete on a Connection with stale catalog pages is not recorded"));
        }
        session.Core.RefreshBeforeWrite(allPages: false);
        cn.ClearErrors();
        if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
        }
        ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
        SchemaOutcome outcome;
        if (target.KeyType == 2) // adKeyForeign
        {
            outcome = writer.DeleteRelation(session.Transactions, new DeleteRelationRequest(target.KeyName, SchemaRoute.Sql), nowBits);
        }
        else if (target.KeyType == 1) // adKeyPrimary
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxKeysDeletePrimaryKey",
                $"ADOX.Keys.Delete on primary key '{target.KeyName}' is not recorded"));
        }
        else
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxKeysDelete", $"ADOX.Keys.Delete for Key Type={target.KeyType} is not recorded"));
        }
        if (outcome.PublishedAny || outcome.Succeeded)
        {
            session.SqlSchemaPublished(outcome.ExtentPages);
            cn.IncrementDdlGeneration();
        }
        if (outcome.Refused is { } refused)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxKeysDeleteRefused",
                refused.NotWritten ?? $"ADOX.Keys.Delete '{target.KeyName}' refused with ACE error {refused.Error}"));
        }
        if (outcome.Accepted.Error is { } mutErr)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxKeysDeleteAcceptedError", mutErr.Describe()));
        }
        AdoxTablesObject.RefreshTableMetadata(session, _table);
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        _table = null;
        ResetForRefresh();
        base.OnFinalRelease();
    }
}

/// <summary>ADOX.Key object (coclass CLSID {00000621-0000-0010-8000-00AA006D2EA4}, default interface _Key).</summary>
internal sealed unsafe class AdoxKeyObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Key);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", static (self, _) => Text(((AdoxKeyObject)self).KeyName))
        .Put("Name", static (self, args) => ((AdoxKeyObject)self).PutName(args[0]))
        .Get("Type", static (self, _) => Int32(((AdoxKeyObject)self).KeyType))
        .Put("Type", static (self, args) => ((AdoxKeyObject)self).PutType(args[0]))
        .Get("RelatedTable", static (self, _) => ((AdoxKeyObject)self).GetRelatedTable())
        .Put("RelatedTable", static (self, args) => ((AdoxKeyObject)self).PutRelatedTable(args[0]))
        .Get("DeleteRule", static (self, _) => Int32(((AdoxKeyObject)self).DeleteRule))
        .Put("DeleteRule", static (self, args) => ((AdoxKeyObject)self).PutDeleteRule(args[0]))
        .Get("UpdateRule", static (self, _) => Int32(((AdoxKeyObject)self).UpdateRule))
        .Put("UpdateRule", static (self, args) => ((AdoxKeyObject)self).PutUpdateRule(args[0]))
        .Get("Columns", static (self, _) => Object(((AdoxKeyObject)self)._columns));

    private readonly AdoxColumnsObject _columns;
    private string _name;
    private int _type;
    private string _relatedTable;
    private int _deleteRule;
    private int _updateRule;

    public AdoxKeyObject(string name = "", int keyType = 1, string relatedTable = "") : base(Decl, Vtable, "ADOX.Key")
    {
        _name = name;
        _type = keyType;
        _relatedTable = relatedTable;
        _columns = new AdoxColumnsObject(table: null);
    }

    public static int Create(HostBinding binding, nint outer, in Guid iid, nint* result) =>
        Publish(new AdoxKeyObject(), outer, iid, result);

    protected override OperationTable Table => Operations;

    internal string KeyName => _name;

    internal int KeyType => _type;

    internal string RelatedTable => _relatedTable;

    internal int DeleteRule => _deleteRule;

    internal int UpdateRule => _updateRule;

    internal IReadOnlyList<AdoxColumnObject> ColumnsCollection => _columns.Items;

    private CallResult PutName(nint arg)
    {
        if (Args.Text(arg) is not { } name)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxKeyName", "ADOX.Key.Name requires a BSTR"));
        }
        _name = name;
        return CallResult.Nothing;
    }

    private CallResult PutType(nint arg)
    {
        if (AdoArgs.Int32(arg) is not int keyType)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxKeyType", "ADOX.Key.Type requires KeyTypeEnum"));
        }
        _type = keyType;
        return CallResult.Nothing;
    }

    private CallResult GetRelatedTable() =>
        // evidence/r-q109-ready-gate/lock-xproc-v12-and-adox-persist-edges-accdb-mdb (8efbd67ea8.a1 calls 238[0].2, 383[0].2):
        // on ACCDB and Jet 4 MDB, ADOX.Key.RelatedTable on an existing non-FK key (PK_Rich, Type = 1 adKeyPrimary)
        // returns VT_BSTR with a null BSTR pointer (bstrVal == 0), not an allocated empty BSTR "".
        string.IsNullOrEmpty(_relatedTable) ? CallResult.OfOwnedBstr(0) : Text(_relatedTable);

    private CallResult PutRelatedTable(nint arg)
    {
        if (Args.Text(arg) is not { } relatedTable)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxKeyRelatedTable", "ADOX.Key.RelatedTable requires a BSTR"));
        }
        _relatedTable = relatedTable;
        return CallResult.Nothing;
    }

    private CallResult PutDeleteRule(nint arg)
    {
        if (AdoArgs.Int32(arg) is not int rule)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxKeyDeleteRule", "ADOX.Key.DeleteRule requires RuleEnum"));
        }
        _deleteRule = rule;
        return CallResult.Nothing;
    }

    private CallResult PutUpdateRule(nint arg)
    {
        if (AdoArgs.Int32(arg) is not int rule)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxKeyUpdateRule", "ADOX.Key.UpdateRule requires RuleEnum"));
        }
        _updateRule = rule;
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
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
        .Get("Count", static (self, _) => ((AdoxColumnsObject)self).GetCount())
        .Method("Refresh", static (self, _) => ((AdoxColumnsObject)self).Refresh())
        .Get("Item", static (self, args) => ((AdoxColumnsObject)self).Item(args[0]))
        .Method("Append", static (self, args) => ((AdoxColumnsObject)self).Append(args));

    private AdoxTableObject? _table;
    private readonly List<AdoxColumnObject> _items = [];
    private Failure? _refusal;

    public AdoxColumnsObject(AdoxTableObject? table) : base(Decl, Vtable, "ADOX.Columns")
    {
        _table = table;
    }

    protected override OperationTable Table => Operations;

    internal IReadOnlyList<AdoxColumnObject> Items => _items;

    internal void InvalidateTable() => _table = null;

    internal void SetRefusal(Failure? refusal) => _refusal = refusal;

    internal void ResetForRefresh()
    {
        _refusal = null;
        foreach (AdoxColumnObject col in _items)
        {
            col.Release();
        }
        _items.Clear();
    }

    internal void PopulateExisting(
        string name,
        int dataType,
        int definedSize,
        byte precision,
        byte numericScale,
        bool autoIncrement,
        bool required,
        int attributes = 0,
        Failure? typeRefusal = null)
    {
        var col = new AdoxColumnObject(name, dataType, definedSize, _table?.ParentCatalog, precision, numericScale, attributes, typeRefusal);
        if (autoIncrement)
        {
            col.SetInitialBool("Autoincrement", true);
        }
        col.SetInitialBool("Nullable", !required);
        _items.Add(col);
    }

    private CallResult GetCount() =>
        _refusal is { } refusal ? CallResult.Fail(refusal) : Int32(_items.Count);

    private CallResult Refresh()
    {
        if (_table is { IsCatalogBound: true, ParentCatalog.ActiveConnection: { IsOpen: true, OpenSession: { } session } })
        {
            AdoxTablesObject.RefreshTableMetadata(session, _table);
        }
        return CallResult.Nothing;
    }

    private CallResult Item(nint arg)
    {
        if (_refusal is { } refusal)
        {
            return CallResult.Fail(refusal);
        }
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
        if (_table is { IsCatalogBound: true })
        {
            // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1
            // calls 28-69): live Columns.Append adds nullable or required columns to catalog-bound ACCDB tables
            // via AlterAddColumn, and refuses pre-append Column.Properties("Default") with 0x80040E21.
            if (_table.ParentCatalog?.ActiveConnection is not { IsOpen: true, OpenSession: { } session } cn)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxNoActiveConnection",
                    "ADOX.Columns.Append requires an open CalcDb ADODB.Connection"));
            }
            if (cn.CheckNotConnectingOrExecuting(out CallResult? connRes))
            {
                return connRes!.Value;
            }
            if (session.ReadOnly)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxReadOnly", "ADOX.Columns.Append on a read-only Connection is not recorded"));
            }
            if (!session.Profile.IsAce)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxNonAccdb", "ADOX.Columns.Append on a non-ACCDB file is not recorded"));
            }
            if (session.Transactions.Depth != 0)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxInsideTransaction", "ADOX.Columns.Append inside a transaction is not recorded"));
            }
            if (args.Length == 0 || args[0] == 0 || AdoxRegistration.ObjectOf<AdoxColumnObject>(args[0]) is not { } liveCol)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxLiveColumnsAppendArgument",
                    "Live ADOX.Columns.Append with a non-Column argument is not recorded"));
            }
            if (liveCol.HasModifiedProperty("Default"))
            {
                const int multiStepHr = unchecked((int)0x80040E21);
                cn.ReplaceProviderErrors(
                [
                    new AdoErrorEntry(
                        multiStepHr,
                        AceEngineSource,
                        MultipleStepDescription,
                        "",
                        5000000,
                        "",
                        0),
                ]);
                return CallResult.Fail(new Failure(
                    FailureKind.Ado,
                    multiStepHr,
                    AceEngineSource,
                    MultipleStepDescription,
                    null,
                    5000000)
                {
                    PublishesErrorInfo = false,
                });
            }
            if (liveCol.ToNewField(out string? liveNotModelled, forLiveAlter: true) is not { } liveField)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxColumn", liveNotModelled!));
            }
            if (session.Core.HasPendingExternalCatalogWrites())
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.CrossSessionDdlStaleCatalog", "ADOX.Columns.Append on a Connection with stale catalog pages is not recorded"));
            }
            session.Core.RefreshBeforeWrite(allPages: false);
            cn.ClearErrors();
            if (session.OpenSchemaWriter(out string? writerFailure) is not { } writer)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.SchemaWriter", writerFailure ?? "SchemaWriter unavailable"));
            }
            SchemaRoute route = liveField.Type is NewFieldType.Decimal or NewFieldType.Guid ? SchemaRoute.Ado : SchemaRoute.Sql;
            ulong nowBits = SchemaWriter.DateBits(DateTime.Now);
            SchemaOutcome outcome = writer.AlterAddColumn(
                session.Transactions,
                new AlterAddColumnRequest(_table.TableName, liveField, route),
                nowBits);
            if (outcome.PublishedAny || outcome.Succeeded)
            {
                session.SqlSchemaPublished(outcome.ExtentPages);
                cn.IncrementDdlGeneration();
            }
            if (outcome.Refused is { } refused)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoxLiveColumnsAppendRefused",
                    refused.NotWritten ?? $"ADOX.Columns.Append '{liveCol.ColumnName}' refused with ACE error {refused.Error}"));
            }
            if (outcome.Accepted.Error is { } mutErr)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxLiveColumnsAppendAcceptedError", mutErr.Describe()));
            }
            AdoxTablesObject.RefreshTableMetadata(session, _table);
            return CallResult.Nothing;
        }
        if (args.Length == 0 || args[0] == 0)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxColumnsAppendArgument",
                "ADOX.Columns.Append requires a column name or Column object"));
        }
        if (AdoxRegistration.ObjectOf<AdoxColumnObject>(args[0]) is { } columnObj)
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
        NativeVariant arg0 = ByRefValues.Dereference(Args.Cell(args[0]));
        if (Args.Text((nint)(&arg0)) is not { } colName)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxColumnsAppendArgument",
                "ADOX.Columns.Append requires a BSTR name or ADOX.Column"));
        }
        int dataType = 202;
        if (args.Length > 1 && !AdoxRegistration.IsMissingArg(args[1]))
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
        if (args.Length > 2 && !AdoxRegistration.IsMissingArg(args[2]))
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

/// <summary>ADOX.Column (coclass CLSID {0000061B-0000-0010-8000-00AA006D2EA4}, default interface _Column) with ACE's 15-entry Property inventory (683bf498b2.a1, 4081d67d77.a1).</summary>
internal sealed unsafe class AdoxColumnObject : AdoObject
{
    private const int ReadWriteAttr = 1537;

    private static readonly InterfaceDecl Decl = AdoxRegistration.Use(AdoxTypes.Column);
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = new OperationTable(Decl)
        .Get("Name", static (self, _) => Text(((AdoxColumnObject)self)._name))
        .Put("Name", static (self, args) => ((AdoxColumnObject)self).PutName(args[0]))
        .Get("Attributes", static (self, _) => ((AdoxColumnObject)self).GetAttributes())
        .Put("Attributes", static (self, args) => ((AdoxColumnObject)self).PutAttributes(args[0]))
        .Get("DefinedSize", static (self, _) => ((AdoxColumnObject)self).GetDefinedSize())
        .Put("DefinedSize", static (self, args) => ((AdoxColumnObject)self).PutDefinedSize(args[0]))
        .Get("NumericScale", static (self, _) => ((AdoxColumnObject)self).GetNumericScale())
        .Put("NumericScale", static (self, args) => ((AdoxColumnObject)self).PutNumericScale(args[0]))
        .Get("Precision", static (self, _) => ((AdoxColumnObject)self).GetPrecision())
        .Put("Precision", static (self, args) => ((AdoxColumnObject)self).PutPrecision(args[0]))
        .Get("RelatedColumn", static (self, _) => Text(((AdoxColumnObject)self)._relatedColumn))
        .Put("RelatedColumn", static (self, args) => ((AdoxColumnObject)self).PutRelatedColumn(args[0]))
        .Get("Type", static (self, _) => ((AdoxColumnObject)self).GetDataType())
        .Put("Type", static (self, args) => ((AdoxColumnObject)self).PutDataType(args[0]))
        .Get("Properties", static (self, _) => ((AdoxColumnObject)self).GetProperties())
        .Get("ParentCatalog", static (self, _) => ((AdoxColumnObject)self).GetParentCatalog())
        .Put("ParentCatalog", static (self, args) => ((AdoxColumnObject)self).PutParentCatalog(args[0]))
        .PutRef("ParentCatalog", static (self, args) => ((AdoxColumnObject)self).PutParentCatalog(args[0]));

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

    private PropertySlot[]? _slots;
    private PropertiesObject? _properties;
    private Dictionary<string, bool>? _initialBools;
    private WeakReference<AdoxCatalogObject>? _parentCatalog;
    private string _name;
    private int _dataType;
    private int _definedSize;
    private int _precision;
    private byte _numericScale;
    private int _attributes;
    private bool _attributesSet;
    private string _relatedColumn = "";
    private Failure? _typeRefusal;

    public AdoxColumnObject(
        string name = "",
        int dataType = 202,
        int definedSize = 0,
        AdoxCatalogObject? parentCatalog = null,
        byte precision = 0,
        byte numericScale = 0,
        int attributes = 0,
        Failure? typeRefusal = null) : base(Decl, Vtable, "ADOX.Column")
    {
        _name = name;
        _dataType = dataType;
        _definedSize = definedSize;
        _precision = precision;
        _numericScale = numericScale;
        _attributes = attributes;
        _typeRefusal = typeRefusal;
        _parentCatalog = parentCatalog is { IsReleased: false } ? new WeakReference<AdoxCatalogObject>(parentCatalog) : null;
    }

    public static int Create(HostBinding binding, nint outer, in Guid iid, nint* result) =>
        Publish(new AdoxColumnObject(), outer, iid, result);

    private CallResult GetAttributes() =>
        _typeRefusal is { } r ? CallResult.Fail(r) : Int32(_attributes);

    private CallResult PutAttributes(nint arg)
    {
        // evidence/r-ado-stream-record-adox/adox-live-append-and-openschema-restrictions-accdb (86a16034a8.a1
        // calls 30, 41, 51): Column.Attributes accepts ColumnAttributesEnum bitmask (0 = required, 1 = adColFixed,
        // 2 = adColNullable, 3 = adColFixed | adColNullable).
        if (AdoArgs.Int32(arg) is not int attrs || attrs is < 0 or > 3)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxColumnAttributes",
                "Setting ADOX.Column.Attributes outside 0..3 is not recorded"));
        }
        _attributes = attrs;
        _attributesSet = true;
        return CallResult.Nothing;
    }

    internal bool HasModifiedProperty(string name)
    {
        if (_slots is null)
        {
            return false;
        }
        foreach (PropertySlot slot in _slots)
        {
            if (slot.Modified && string.Equals(slot.Descriptor.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal string RelatedColumn => _relatedColumn;

    private CallResult PutRelatedColumn(nint arg)
    {
        if (Args.Text(arg) is not { } related)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxColumnRelatedColumn", "ADOX.Column.RelatedColumn requires a BSTR"));
        }
        _relatedColumn = related;
        return CallResult.Nothing;
    }

    private CallResult GetDataType() =>
        _typeRefusal is { } r ? CallResult.Fail(r) : Int32(_dataType);

    private CallResult GetDefinedSize() =>
        _typeRefusal is { } r ? CallResult.Fail(r) : Int32(_definedSize);

    private CallResult GetPrecision() =>
        _typeRefusal is { } r ? CallResult.Fail(r) : Int32(_precision);

    private CallResult GetNumericScale() =>
        _typeRefusal is { } r ? CallResult.Fail(r) : CallResult.OfScalar(VarType.UI1, _numericScale);

    protected override OperationTable Table => Operations;

    internal string ColumnName => _name;

    internal AdoxCatalogObject? ParentCatalog =>
        _parentCatalog is not null && _parentCatalog.TryGetTarget(out AdoxCatalogObject? cat) && !cat.IsReleased ? cat : null;

    internal void SetParentCatalog(AdoxCatalogObject catalog)
    {
        _parentCatalog = new WeakReference<AdoxCatalogObject>(catalog);
    }

    internal void ClearParentCatalog()
    {
        _parentCatalog = null;
    }

    internal void SetInitialBool(string name, bool value)
    {
        if (_slots is null)
        {
            _initialBools ??= new Dictionary<string, bool>(StringComparer.Ordinal);
            _initialBools[name] = value;
            return;
        }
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

    private CallResult GetProperties()
    {
        if (_typeRefusal is { } refusal)
        {
            return CallResult.Fail(refusal);
        }
        if (_properties is null)
        {
            if (ParentCatalog is null)
            {
                // r-q74-lab-ready-gate/adox-types-create-views-delete-and-parentcatalog-accdb 8cfe58fbd6.a1 calls 48-68:
                // accessing Column.Properties before ParentCatalog is bound permanently binds an empty 0-item Properties handle.
                _properties = new PropertiesObject([], static () => { }, static _ => { }, useAdoxDecl: true);
            }
            else
            {
                _slots = new PropertySlot[ColumnPropertyDefs.Length];
                for (int i = 0; i < ColumnPropertyDefs.Length; i++)
                {
                    (string propName, int propType) = ColumnPropertyDefs[i];
                    if (_initialBools is not null && _initialBools.TryGetValue(propName, out bool initVal))
                    {
                        var slot = new PropertySlot(new PropertyDescriptor(propName, propType, ReadWriteAttr), OwnedVariant.FromBoolean(initVal), PropertySlotKind.ClosedInit);
                        slot.Modified = true;
                        _slots[i] = slot;
                    }
                    else
                    {
                        _slots[i] = new PropertySlot(new PropertyDescriptor(propName, propType, ReadWriteAttr), OwnedVariant.Empty(), PropertySlotKind.ClosedInit);
                    }
                }
                _properties = new PropertiesObject(_slots, static () => { }, static _ => { }, useAdoxDecl: true);
            }
        }
        return Object(_properties);
    }

    internal NewField? ToNewField(out string? notModelled, bool forLiveAlter = false)
    {
        if (_slots is not null)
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
        }
        bool autoIncrement = ReadModifiedBool("Autoincrement") ?? false;
        bool? nullable = ReadModifiedBool("Nullable");
        if (nullable is null && _attributesSet)
        {
            nullable = (_attributes & 2) != 0;
        }
        bool autoGenerate = ReadModifiedBool("Jet OLEDB:AutoGenerate") ?? false;
        bool unicodeCompression = ReadModifiedBool("Jet OLEDB:Compressed UNICODE Strings") ?? !forLiveAlter;
        bool required = nullable is bool n ? !n : true;
        bool requiredOther = nullable == false;

        if (_dataType is not (3 or 72) && (autoIncrement || autoGenerate))
        {
            notModelled = $"ADOX DataTypeEnum {_dataType} with Autoincrement or AutoGenerate is not recorded";
            return null;
        }

        if (_definedSize < 0)
        {
            notModelled = $"ADOX negative DefinedSize {_definedSize} is not modelled";
            return null;
        }

        switch (_dataType)
        {
            case 2: // adSmallInt
                notModelled = null;
                return new NewField(_name, NewFieldType.Short, Required: requiredOther);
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
            case 4: // adSingle
                notModelled = null;
                return new NewField(_name, NewFieldType.Single, Required: requiredOther);
            case 5: // adDouble
                notModelled = null;
                return new NewField(_name, NewFieldType.Double, Required: requiredOther);
            case 6: // adCurrency
                notModelled = null;
                return new NewField(_name, NewFieldType.Currency, Required: requiredOther);
            case 7: // adDate
                notModelled = null;
                return new NewField(_name, NewFieldType.DateTime, Required: requiredOther);
            case 11: // adBoolean
                notModelled = null;
                return new NewField(_name, NewFieldType.YesNo, Required: requiredOther);
            case 17: // adUnsignedTinyInt
                notModelled = null;
                return new NewField(_name, NewFieldType.Byte, Required: requiredOther);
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
            case 131: // adNumeric
                if (_precision > 28)
                {
                    notModelled = $"ADOX Decimal Precision {_precision} > 28 is not modelled";
                    return null;
                }
                byte prec = _precision > 0 ? (byte)_precision : (byte)18;
                if (_numericScale > prec)
                {
                    notModelled = $"ADOX Decimal NumericScale {_numericScale} > Precision {prec} is not modelled";
                    return null;
                }
                notModelled = null;
                return new NewField(
                    _name,
                    NewFieldType.Decimal,
                    Precision: prec,
                    Scale: _numericScale,
                    Required: requiredOther,
                    ImplicitDecimalPrecision: _precision == 0);
            case 202: // adVarWChar
                {
                    int size = _definedSize > 0 ? _definedSize : 255;
                    notModelled = null;
                    return new NewField(_name, NewFieldType.Text, Size: size, Required: required, UnicodeCompression: unicodeCompression);
                }
            case 203: // adLongVarWChar
                notModelled = null;
                return new NewField(_name, NewFieldType.Memo, Required: required, UnicodeCompression: unicodeCompression);
            case 204: // adVarBinary
                {
                    int binSize = _definedSize > 0 ? _definedSize : 510;
                    notModelled = null;
                    return new NewField(_name, NewFieldType.VarBinary, Size: binSize, Required: requiredOther);
                }
            case 205: // adLongVarBinary
                notModelled = null;
                return new NewField(_name, NewFieldType.Ole, Required: requiredOther);
            default:
                notModelled = $"ADOX DataTypeEnum {_dataType} is not modelled";
                return null;
        }
    }

    private bool? ReadModifiedBool(string name)
    {
        if (_slots is null)
        {
            return _initialBools is not null && _initialBools.TryGetValue(name, out bool b) ? b : null;
        }
        foreach (PropertySlot slot in _slots)
        {
            if (slot.Modified && string.Equals(slot.Descriptor.Name, name, StringComparison.Ordinal))
            {
                return slot.Value.Type == VarType.Bool ? (short)slot.Value.Pointer->Int64 != 0 : null;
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

    private CallResult PutNumericScale(nint arg)
    {
        if (AdoArgs.Int32(arg) is not int scale || scale is < 0 or > 255)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxColumnNumericScale", "ADOX.Column.NumericScale requires a Byte (0..255)"));
        }
        _numericScale = (byte)scale;
        return CallResult.Nothing;
    }

    private CallResult PutPrecision(nint arg)
    {
        if (AdoArgs.Int32(arg) is not int prec || prec is < 0 or > 255)
        {
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoxColumnPrecision", "ADOX.Column.Precision requires a non-negative Byte (0..255)"));
        }
        _precision = prec;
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
        ParentCatalog is { } cat ? Object(cat) : CallResult.Of(OwnedVariant.Empty());

    private CallResult PutParentCatalog(nint arg)
    {
        if (AdoxRegistration.IsNothingObject(arg))
        {
            _parentCatalog = null;
            return CallResult.Nothing;
        }
        if (AdoxRegistration.ObjectOf<AdoxCatalogObject>(arg) is not { } catalog)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoxColumnParentCatalog",
                "ADOX.Column.ParentCatalog requires a CalcDb ADOX.Catalog"));
        }
        _parentCatalog = new WeakReference<AdoxCatalogObject>(catalog);
        return CallResult.Nothing;
    }

    protected override void OnFinalRelease()
    {
        _parentCatalog = null;
        _properties?.Invalidate();
        _properties?.Release();
        _properties = null;
        base.OnFinalRelease();
    }
}
