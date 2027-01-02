using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Ado;

/// <summary>A dynamic property's descriptor (II-12 §16 PropertyDescriptor): exact public name, type and attributes.</summary>
internal sealed record PropertyDescriptor(string Name, int Type, int Attributes);

internal enum PropertySlotKind
{
    /// <summary>Closed-phase initialization property (writable via Property.Value before Open).</summary>
    ClosedInit,

    /// <summary>Open-phase Data Source Info, echoed initialization, or Autocommit Isolation Levels entry ([0..79]: read-only 0x80040E21).</summary>
    OpenReadOnly,

    /// <summary>Open-phase Jet OLEDB session property ([80..100]: mutating while open was not asked).</summary>
    OpenSession,

    /// <summary>
    /// Client Recordset writable Int32 property whose Type, Attributes, default, and validation rules are recorded
    /// (r-q48-ado-batch-edits/client-props-inventory-accdb, r-ado-1b/batch-update-criteria, batch-update-resync).
    /// </summary>
    ClientRecordsetWritable,

    /// <summary>
    /// Client Recordset read-only or unrecorded-put property whose Name, Type, Attributes, and default Value are recorded
    /// (r-q48-ado-batch-edits/client-props-inventory-accdb [0..102]).
    /// </summary>
    ClientRecordsetRecordedRead,

    /// <summary>
    /// Server Recordset or Field property whose Name, Type, Attributes, and Value are recorded while put is not recorded
    /// (evidence/r-oledb-odbc/prop-rowset-requests, update-others-visible, buffer-typed-server, buffer-typed-client).
    /// </summary>
    RecordedReadOnly,

    /// <summary>
    /// Client optimistic (3,3,3) Field.Properties("OPTIMIZE") slot whose Boolean Value is writable and reads back
    /// (evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb 3d1ef04b43.a1 calls 81-84).
    /// </summary>
    ClientFieldOptimizeWritable,

    /// <summary>
    /// Bound ACCDB Command property on non-adModeRead or non-adCmdText Commands whose 88 names and ordinal order
    /// are recorded while Type, Attributes, Value, BSTR miss, and puts are not recorded
    /// (evidence/r-q-ado-misc/props-lookup-refresh 0b8d3b783c.a1 calls 38-43).
    /// </summary>
    NameOnlyUnrecorded,

    /// <summary>
    /// Bound Command read-only (Attributes=513) property: writing the current value is a no-op S_OK;
    /// writing a different value fails 0x80040E21 ADODB.Property without IErrorInfo
    /// (evidence/r-oledb-odbc/prop-command-set-execute bb46830709.a1 calls 20, 39, 58, 153, 172).
    /// </summary>
    CommandReadOnly,

    /// <summary>
    /// Bound Command writable (Attributes=1537) property with recorded put/execute semantics:
    /// Bookmarkable, Hold Rows, Others' Changes Visible, and Updatability
    /// (evidence/r-oledb-odbc/prop-command-set-execute bb46830709.a1 calls 77, 96, 115, 134).
    /// </summary>
    CommandWritable,
}

/// <summary>A property's current value; the collection owns it, so every wrapper of the entry sees the same value.</summary>
internal sealed class PropertySlot(PropertyDescriptor descriptor, OwnedVariant value, PropertySlotKind kind) : IDisposable
{
    public PropertyDescriptor Descriptor { get; } = descriptor;

    public OwnedVariant Value { get; set; } = value;

    public PropertySlotKind Kind { get; } = kind;

    /// <summary>True once a caller wrote this closed-phase slot through Property.Value.</summary>
    public bool Modified { get; set; }

    public void Dispose() => Value.Dispose();
}

/// <summary>
/// The ACE provider's dynamic Connection.Properties inventories (R-ADO-1 ADO-PROPS):
/// 31 initialization entries while closed (r-q-ado-misc/props-conn-inventory, r-fix-wire-ado/ado-open-provider-property-ace-first),
/// 101 entries while open (50 Data Source Info + 29 echoed init properties + Autocommit Isolation Levels + 21 Jet OLEDB session properties),
/// returning to 31 entries after Close.
/// </summary>
internal static class AceProperties
{
    private const int ReadOnlyAttr = 513; // adPropRequired | adPropRead as captured
    private const int ReadWriteAttr = 1537;

    /// <summary>
    /// CalcDb proprietary Large-File Mode ADO/OLE DB property and connection-string key name (<c>"CalcDbLargeFile"</c>,
    /// <c>VT_BOOL</c>, lookup-by-name-only so <c>Connection.Properties.Count</c> stays strictly ACE-exact at 31 closed /
    /// 101 open; A-04 §§3.1, 6.6, Book v1.3 <c>RC-65</c>, <c>T-LARGE-15</c>, <c>N8</c>).
    /// </summary>
    internal const string CalcDbLargeFilePropertyName = "CalcDbLargeFile";

    public static bool IsCalcDbLargeFileKey(string key) =>
        string.Equals(key, CalcDbLargeFilePropertyName, StringComparison.OrdinalIgnoreCase);

    public static bool TryParseCalcDbLargeFileValue(string value, out bool enabled)
    {
        string trimmed = value.Trim();
        if (string.Equals(trimmed, "1", StringComparison.Ordinal)
            || string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "-1", StringComparison.Ordinal))
        {
            enabled = true;
            return true;
        }
        if (string.Equals(trimmed, "0", StringComparison.Ordinal)
            || string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            enabled = false;
            return true;
        }
        enabled = false;
        return false;
    }

    public static PropertySlot CreateClosedCalcDbLargeFileSlot() =>
        new(new PropertyDescriptor(CalcDbLargeFilePropertyName, 11, ReadWriteAttr), OwnedVariant.FromBoolean(false), PropertySlotKind.ClosedInit);

    public static PropertySlot CreateOpenCalcDbLargeFileSlot(bool isLargeFile) =>
        new(new PropertyDescriptor(CalcDbLargeFilePropertyName, 11, ReadOnlyAttr), OwnedVariant.FromBoolean(isLargeFile), PropertySlotKind.OpenReadOnly);

    public static PropertySlot CreateOpenPageTimeoutSlot() =>
        new(new PropertyDescriptor("Jet OLEDB:Page Timeout", 3, ReadWriteAttr), OwnedVariant.FromInt32(0), PropertySlotKind.OpenSession);

    private static readonly (string Name, int Type, int Attributes, Func<OwnedVariant> Value)[] InitInventory =
    [
        ("Cache Authentication", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true)),
        ("Encrypt Password", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false)),
        ("Mask Password", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false)),
        ("Password", 8, ReadWriteAttr, () => OwnedVariant.FromText("")),
        ("User ID", 8, ReadWriteAttr, () => OwnedVariant.FromText("Admin")),
        ("Data Source", 8, ReadWriteAttr, () => OwnedVariant.FromText("")),
        ("Window Handle", 20, ReadWriteAttr, () => OwnedVariant.FromInt64(0)),
        ("Mode", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(16)),
        ("Prompt", 2, ReadWriteAttr, () => OwnedVariant.FromInt16(4)),
        ("Extended Properties", 8, ReadWriteAttr, () => OwnedVariant.FromText("")),
        ("Locale Identifier", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(1033)),
        ("OLE DB Services", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(-6)),
        ("Persist Security Info", 11, ReadWriteAttr, OwnedVariant.Empty),
        ("Jet OLEDB:System database", 8, ReadWriteAttr, () => OwnedVariant.FromText("")),
        ("Jet OLEDB:Registry Path", 8, ReadWriteAttr, () => OwnedVariant.FromText("")),
        ("Jet OLEDB:Database Password", 8, ReadWriteAttr, () => OwnedVariant.FromText("")),
        ("Jet OLEDB:Engine Type", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Database Locking Mode", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(1)),
        ("Jet OLEDB:Global Partial Bulk Ops", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(2)),
        ("Jet OLEDB:Global Bulk Transactions", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(1)),
        ("Jet OLEDB:New Database Password", 8, ReadWriteAttr, () => OwnedVariant.FromText("")),
        ("Jet OLEDB:Create System Database", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Encrypt Database", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Don't Copy Locale on Compact", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Compact Without Replica Repair", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:SFP", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Compact Reclaimed Space Amount", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Support Complex Data", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Bypass UserInfo Validation", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Limited DB Caching", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Bypass ChoiceField Validation", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false)),
    ];

    /// <summary>The 50 OLE DB Data Source Info entries at open ordinals [0..49] (r-q-ado-misc/props-conn-inventory, r-fix-wire-ado/ado-open-provider-property-ace-first).</summary>
    private static readonly (string Name, int Type, Func<string, OwnedVariant> Value)[] OpenDataSourceInfo =
    [
        ("Current Catalog", 8, _ => OwnedVariant.Empty()),
        ("Active Sessions", 3, _ => OwnedVariant.FromInt32(128)),
        ("Asynchable Commit", 11, _ => OwnedVariant.FromBoolean(false)),
        ("Catalog Location", 3, _ => OwnedVariant.FromInt32(1)),
        ("Catalog Term", 8, _ => OwnedVariant.FromText("Database")),
        ("Column Definition", 3, _ => OwnedVariant.FromInt32(1)),
        ("NULL Concatenation Behavior", 3, _ => OwnedVariant.FromInt32(2)),
        ("Data Source Name", 8, ds => OwnedVariant.FromText(ds)),
        ("Read-Only Data Source", 11, _ => OwnedVariant.FromBoolean(false)),
        ("DBMS Name", 8, _ => OwnedVariant.FromText("MS Jet")),
        ("DBMS Version", 8, _ => OwnedVariant.FromText("04.00.0000")),
        ("GROUP BY Support", 3, _ => OwnedVariant.FromInt32(4)),
        ("Heterogeneous Table Support", 3, _ => OwnedVariant.FromInt32(2)),
        ("Identifier Case Sensitivity", 3, _ => OwnedVariant.FromInt32(8)),
        ("Maximum Index Size", 3, _ => OwnedVariant.FromInt32(255)),
        ("Maximum Row Size", 3, _ => OwnedVariant.FromInt32(4049)),
        ("Maximum Row Size Includes BLOB", 11, _ => OwnedVariant.FromBoolean(false)),
        ("Maximum Tables in SELECT", 3, _ => OwnedVariant.FromInt32(0)),
        ("Multiple Storage Objects", 11, _ => OwnedVariant.FromBoolean(false)),
        ("Multi-Table Update", 11, _ => OwnedVariant.FromBoolean(true)),
        ("NULL Collation Order", 3, _ => OwnedVariant.FromInt32(4)),
        ("OLE Object Support", 3, _ => OwnedVariant.FromInt32(1)),
        ("ORDER BY Columns in Select List", 11, _ => OwnedVariant.FromBoolean(false)),
        ("Prepare Abort Behavior", 3, _ => OwnedVariant.FromInt32(1)),
        ("Prepare Commit Behavior", 3, _ => OwnedVariant.FromInt32(2)),
        ("Procedure Term", 8, _ => OwnedVariant.FromText("STORED QUERY")),
        ("Provider Name", 8, _ => OwnedVariant.FromText("MSJETOLEDB40.DLL")),
        ("OLE DB Version", 8, _ => OwnedVariant.FromText("02.10")),
        ("Provider Version", 8, _ => OwnedVariant.FromText("04.00.8015")),
        ("Schema Term", 8, _ => OwnedVariant.FromText("Schema")),
        ("Schema Usage", 3, _ => OwnedVariant.FromInt32(0)),
        ("SQL Support", 3, _ => OwnedVariant.FromInt32(512)),
        ("Structured Storage", 3, _ => OwnedVariant.FromInt32(9)),
        ("Subquery Support", 3, _ => OwnedVariant.FromInt32(63)),
        ("Isolation Levels", 3, _ => OwnedVariant.FromInt32(4096)),
        ("Isolation Retention", 3, _ => OwnedVariant.FromInt32(9)),
        ("Table Term", 8, _ => OwnedVariant.FromText("Table")),
        ("User Name", 8, _ => OwnedVariant.FromText("Admin")),
        ("Pass By Ref Accessors", 11, _ => OwnedVariant.FromBoolean(false)),
        ("Transaction DDL", 3, _ => OwnedVariant.FromInt32(16)),
        ("Asynchable Abort", 11, _ => OwnedVariant.FromBoolean(false)),
        ("Data Source Object Threading Model", 3, _ => OwnedVariant.FromInt32(1)),
        ("Output Parameter Availability", 3, _ => OwnedVariant.FromInt32(1)),
        ("Persistent ID Type", 3, _ => OwnedVariant.FromInt32(4)),
        ("Multiple Parameter Sets", 11, _ => OwnedVariant.FromBoolean(true)),
        ("Rowset Conversions on Command", 11, _ => OwnedVariant.FromBoolean(true)),
        ("Multiple Results", 3, _ => OwnedVariant.FromInt32(0)),
        ("Provider Friendly Name", 8, _ => OwnedVariant.FromText("Microsoft OLE DB Provider for Jet")),
        ("Alter Column Support", 3, _ => OwnedVariant.FromInt32(36)),
        ("Open Rowset Support", 3, _ => OwnedVariant.FromInt32(2)),
    ];

    /// <summary>The 21 Jet OLEDB session properties at open ordinals [80..100].</summary>
    private static readonly (string Name, int Type, Func<OwnedVariant> Value)[] OpenSessionProperties =
    [
        ("Jet OLEDB:ODBC Command Time Out", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Max Locks Per File", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Implicit Commit Sync", 11, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Flush Transaction Timeout", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Lock Delay", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Max Buffer Size", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:User Commit Sync", 11, () => OwnedVariant.FromBoolean(true)),
        ("Jet OLEDB:Lock Retry", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Exclusive Async Delay", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Shared Async Delay", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Page Timeout", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Recycle Long-Valued Pages", 11, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Reset ISAM Stats", 11, () => OwnedVariant.FromBoolean(true)),
        ("Jet OLEDB:Connection Control", 3, () => OwnedVariant.FromInt32(2)),
        ("Jet OLEDB:ODBC Parsing", 11, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Page Locks to Table Lock", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Sandbox Mode", 11, () => OwnedVariant.FromBoolean(false)),
        ("Jet OLEDB:Transaction Commit Mode", 3, () => OwnedVariant.FromInt32(0)),
        ("Jet OLEDB:Password Encryption Provider", 8, () => OwnedVariant.FromText("")),
        ("Jet OLEDB:Password Encryption Algorithm", 8, () => OwnedVariant.FromText("")),
        ("Jet OLEDB:Password Encryption Key Length", 3, () => OwnedVariant.FromInt32(0)),
    ];

    public static bool TryFindInitEntry(string key, out int dataType, out bool caseVariant)
    {
        caseVariant = false;
        foreach (var entry in InitInventory)
        {
            if (string.Equals(entry.Name, key, StringComparison.Ordinal))
            {
                dataType = entry.Type;
                return true;
            }
            if (string.Equals(entry.Name, key, StringComparison.OrdinalIgnoreCase))
            {
                caseVariant = true;
            }
        }
        dataType = 0;
        return false;
    }

    /// <summary>
    /// Closed DBPROPSET_DBINIT inventory for default provider MSDASQL (14 items, Attributes = 1537):
    /// r-str-ado-act/ado-open-provider-property (#14[0..13], #20[0..13], #42[0..13], #62[0..13]),
    /// r-fix-wire-ado/ado-provider-pin-isolated (#23).
    /// </summary>
    private static readonly (string Name, int Type, int Attributes, Func<OwnedVariant> Value)[] MsdasqlInitInventory =
    [
        ("Password", 8, ReadWriteAttr, static () => OwnedVariant.Empty()),
        ("Persist Security Info", 11, ReadWriteAttr, static () => OwnedVariant.Empty()),
        ("User ID", 8, ReadWriteAttr, static () => OwnedVariant.Empty()),
        ("Data Source", 8, ReadWriteAttr, static () => OwnedVariant.Empty()),
        ("Window Handle", 20, ReadWriteAttr, static () => OwnedVariant.Empty()),
        ("Location", 8, ReadWriteAttr, static () => OwnedVariant.Empty()),
        ("Mode", 3, ReadWriteAttr, static () => OwnedVariant.Empty()),
        ("Prompt", 2, ReadWriteAttr, static () => OwnedVariant.FromInt16(4)),
        ("Connect Timeout", 3, ReadWriteAttr, static () => OwnedVariant.FromInt32(15)),
        ("Extended Properties", 8, ReadWriteAttr, static () => OwnedVariant.Empty()),
        ("Locale Identifier", 3, ReadWriteAttr, static () => OwnedVariant.FromInt32(unchecked((int)SessionLocale.Lcid))),
        ("Initial Catalog", 8, ReadWriteAttr, static () => OwnedVariant.Empty()),
        ("OLE DB Services", 3, ReadWriteAttr, static () => OwnedVariant.FromInt32(-5)),
        ("General Timeout", 3, ReadWriteAttr, static () => OwnedVariant.Empty()),
    ];

    public static PropertySlot[] CreateClosed(int? modeOverride = null) =>
        BuildClosedInitSlots(InitInventory, modeOverride);

    public static PropertySlot[] CreateClosedMsdasql(int? modeOverride = null) =>
        BuildClosedInitSlots(MsdasqlInitInventory, modeOverride);

    private static PropertySlot[] BuildClosedInitSlots(
        (string Name, int Type, int Attributes, Func<OwnedVariant> Value)[] inventory,
        int? modeOverride)
    {
        var slots = new PropertySlot[inventory.Length];
        for (int i = 0; i < inventory.Length; i++)
        {
            var e = inventory[i];
            OwnedVariant value = modeOverride is int m && e.Name == "Mode"
                ? OwnedVariant.FromInt32(m)
                : e.Value();
            slots[i] = new PropertySlot(new PropertyDescriptor(e.Name, e.Type, e.Attributes), value, PropertySlotKind.ClosedInit);
        }
        return slots;
    }

    public static PropertySlot[] CreateOpen(
        IReadOnlyDictionary<string, OwnedVariant> initValues,
        string dataSource,
        int effectiveMode,
        int engineType,
        int lockingMode)
    {
        var slots = new List<PropertySlot>(101);
        foreach (var info in OpenDataSourceInfo)
        {
            slots.Add(new PropertySlot(
                new PropertyDescriptor(info.Name, info.Type, ReadOnlyAttr),
                info.Value(dataSource),
                PropertySlotKind.OpenReadOnly));
        }
        foreach (var init in InitInventory)
        {
            if (init.Name == "Persist Security Info")
            {
                continue;
            }
            if (init.Name == "OLE DB Services")
            {
                // evidence/r-oledb-odbc/act-services-variants (2aaae78a8b.a1 calls 12-14, 58-60, 104-106, 150, 196)
                // and evidence/r-oledb-odbc/act-provider-identity (25acbba9f2.a1 call 159):
                // open Connection.Properties retains "OLE DB Services" (Value = captured, Attributes = 1537) when
                // OLE DB Services is -1, -2, or -4 (DBPROPVAL_OS_CLIENTCURSOR bit 0x04 set) and omits it (0x800A0CC1)
                // when -5, 0, or default -6.
                if (!initValues.TryGetValue(init.Name, out OwnedVariant? servicesVal)
                    || TryReadInt32(servicesVal) is not (-1 or -2 or -4))
                {
                    continue;
                }
            }
            OwnedVariant value = init.Name switch
            {
                "Data Source" => OwnedVariant.FromText(dataSource),
                "Mode" => OwnedVariant.FromInt32(effectiveMode),
                "Jet OLEDB:Engine Type" => OwnedVariant.FromInt32(engineType),
                "Jet OLEDB:Database Locking Mode" => OwnedVariant.FromInt32(lockingMode),
                _ => initValues.TryGetValue(init.Name, out OwnedVariant? captured)
                    ? captured.CopyPreservingReference()
                    : init.Value(),
            };
            slots.Add(new PropertySlot(
                new PropertyDescriptor(init.Name, init.Type, init.Attributes),
                value,
                PropertySlotKind.OpenReadOnly));
        }
        slots.Add(new PropertySlot(
            new PropertyDescriptor("Autocommit Isolation Levels", 3, ReadOnlyAttr),
            OwnedVariant.FromInt32(4096),
            PropertySlotKind.OpenReadOnly));
        foreach (var session in OpenSessionProperties)
        {
            slots.Add(new PropertySlot(
                new PropertyDescriptor(session.Name, session.Type, ReadWriteAttr),
                session.Value(),
                PropertySlotKind.OpenSession));
        }
        return [.. slots];
    }

    /// <summary>
    /// Exact 103 client Recordset dynamic properties [0..102] for updatable client cursors (3,3,4) and (3,3,3)
    /// (r-q48-ado-batch-edits/client-props-inventory-accdb #22-#23, #126-#131).
    /// </summary>
    private static readonly (string Name, int Type, int Attributes, Func<OwnedVariant> Value, PropertySlotKind Kind)[] ClientRecordsetInventory =
    [
        ("IAccessor", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IChapteredRowset", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IColumnsInfo", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IColumnsRowset", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IConnectionPointContainer", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IConvertType", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("ILockBytes", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowset", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IDBAsynchStatus", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IParentRowset", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetChange", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetExactScroll", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetFind", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetIdentity", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetInfo", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetLocate", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetRefresh", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetResynch", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetScroll", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetUpdate", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetView", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IRowsetIndex", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("ISequentialStream", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IStorage", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("IStream", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("ISupportErrorInfo", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Preserve on Abort", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Access Order", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(2), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Append-Only Rowset", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Blocking Storage Objects", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Use Bookmarks", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Skip Deleted Bookmarks", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Bookmark Type", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(1), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Cache Deferred Columns", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Fetch Backwards", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Hold Rows", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Scroll Backwards", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Change Inserted Rows", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Column Privileges", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Command Time Out", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(0), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Preserve on Commit", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Defer Column", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Delay Storage Object Updates", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Private1", 8, ReadWriteAttr, () => OwnedVariant.FromText(""), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Filter Operations", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(27), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Find Operations", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(27), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Hidden Columns", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(0), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Immobile Rows", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Literal Bookmarks", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Literal Row Identity", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Maximum Open Rows", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(0), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Maximum Pending Rows", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(0), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Maximum Rows", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(0), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Column Writable", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Memory Usage", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(0), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Notification Granularity", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(1), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Notification Phases", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(31), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Column Set Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row Delete Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row First Change Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row Insert Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row Resynchronization Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Rowset Release Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Rowset Fetch Position Change Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row Undo Change Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row Undo Delete Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row Undo Insert Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row Update Notification", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Bookmarks Ordered", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Others' Inserts Visible", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Others' Changes Visible", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Own Inserts Visible", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Own Changes Visible", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Quick Restart", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Reentrant Events", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Remove Deleted Rows", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Report Multiple Changes", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Return Pending Inserts", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row Privileges", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Asynchronous Rowset Processing", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(16), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Row Threading Model", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(1), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Server Cursor", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Strong Row Identity", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Objects Transacted", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Unique Rows", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Updatability", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(7), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Batch Size", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(15), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Update Criteria", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(2), PropertySlotKind.ClientRecordsetWritable),
        ("Background Fetch Size", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(15), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Initial Fetch Size", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(50), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Background thread Priority", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(3), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Cache Child Rows", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Maintain Change Status", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Auto Recalc", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(1), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Unique Table", 8, ReadWriteAttr, () => OwnedVariant.FromText(""), PropertySlotKind.ClientRecordsetWritable),
        ("Unique Schema", 8, ReadWriteAttr, () => OwnedVariant.FromText(""), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Unique Catalog", 8, ReadWriteAttr, () => OwnedVariant.FromText(""), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Resync Command", 8, ReadWriteAttr, () => OwnedVariant.FromText(""), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Cursor Engine Version", 3, ReadOnlyAttr, () => OwnedVariant.FromInt32(100), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Reshape Name", 8, ReadOnlyAttr, () => OwnedVariant.FromText(""), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Update Resync", 3, ReadWriteAttr, () => OwnedVariant.FromInt32(1), PropertySlotKind.ClientRecordsetWritable),
        ("Release Shape On Disconnect", 11, ReadWriteAttr, () => OwnedVariant.FromBoolean(false), PropertySlotKind.ClientRecordsetRecordedRead),
        ("Bookmarkable", 11, ReadOnlyAttr, () => OwnedVariant.FromBoolean(true), PropertySlotKind.ClientRecordsetRecordedRead),
    ];

    public static PropertySlot[] CreateClientRecordsetSlots()
    {
        var slots = new PropertySlot[ClientRecordsetInventory.Length];
        for (int i = 0; i < ClientRecordsetInventory.Length; i++)
        {
            var e = ClientRecordsetInventory[i];
            slots[i] = new PropertySlot(new PropertyDescriptor(e.Name, e.Type, e.Attributes), e.Value(), e.Kind);
        }
        return slots;
    }

    /// <summary>
    /// All 88 server Recordset dynamic properties with exact recorded Name, Type, Value, and Attributes
    /// (evidence/r-oledb-odbc/prop-rowset-requests q1..q4, q6..q8; evidence/r-oledb-odbc/update-others-visible k1..k3).
    /// </summary>
    public static PropertySlot[] CreateServerRecordsetSlots(
        int effectiveCursorType,
        int effectiveLockType,
        bool hasBookmarks,
        bool isTableDirect,
        bool othersChangesVisible)
    {
        bool scrollable = effectiveCursorType != 0;
        bool updatable = effectiveLockType != 1;
        bool pessimistic = effectiveLockType == 2;
        int grbit = effectiveCursorType switch
        {
            0 => 128,
            3 => 160,
            _ => 176,
        };
        return CreateServerRowsetSlots(
            isCommand: false,
            scrollable,
            updatable,
            pessimistic,
            hasBookmarks,
            isTableDirect,
            othersChangesVisible,
            grbit);
    }

    /// <summary>
    /// All 88 bound ACCDB Command dynamic properties with exact recorded Name, Type, Value, and Attributes
    /// (evidence/r-oledb-odbc/prop-command-set-execute bb46830709.a1 calls 15[0..87];
    /// evidence/r-q-ado-misc/props-lookup-refresh 0b8d3b783c.a1 calls 42-43).
    /// </summary>
    public static PropertySlot[] CreateBoundCommandSlots() =>
        CreateServerRowsetSlots(
            isCommand: true,
            scrollable: false,
            updatable: false,
            pessimistic: false,
            hasBookmarks: false,
            isTableDirect: false,
            othersChangesVisible: false,
            grbit: 0);

    private static PropertySlot[] CreateServerRowsetSlots(
        bool isCommand,
        bool scrollable,
        bool updatable,
        bool pessimistic,
        bool hasBookmarks,
        bool isTableDirect,
        bool othersChangesVisible,
        int grbit)
    {
        PropertySlotKind SlotKind(string name, int attr)
        {
            if (!isCommand)
            {
                return PropertySlotKind.RecordedReadOnly;
            }
            if (attr == ReadOnlyAttr)
            {
                return PropertySlotKind.CommandReadOnly;
            }
            return name is "Bookmarkable" or "Hold Rows" or "Others' Changes Visible" or "Updatability"
                ? PropertySlotKind.CommandWritable
                : PropertySlotKind.RecordedReadOnly;
        }

        PropertySlot Bool(string name, int attr, bool v) =>
            new(new PropertyDescriptor(name, 11, attr), OwnedVariant.FromBoolean(v), SlotKind(name, attr));
        PropertySlot Int(string name, int attr, int v) =>
            new(new PropertyDescriptor(name, 3, attr), OwnedVariant.FromInt32(v), SlotKind(name, attr));
        PropertySlot Str(string name, int attr, string v) =>
            new(new PropertyDescriptor(name, 8, attr), OwnedVariant.FromText(v), SlotKind(name, attr));

        return
        [
            Bool("Preserve on Abort", ReadOnlyAttr, false),
            Bool("Blocking Storage Objects", ReadOnlyAttr, true),
            Bool("Use Bookmarks", ReadWriteAttr, scrollable),
            Bool("Skip Deleted Bookmarks", ReadOnlyAttr, false),
            Int("Bookmark Type", ReadOnlyAttr, 1),
            Bool("Cache Deferred Columns", ReadOnlyAttr, false),
            Bool("Fetch Backwards", ReadWriteAttr, scrollable),
            Bool("Hold Rows", ReadWriteAttr, scrollable),
            Bool("Scroll Backwards", ReadWriteAttr, scrollable),
            Bool("Column Privileges", ReadOnlyAttr, true),
            Bool("Preserve on Commit", ReadOnlyAttr, true),
            Bool("Defer Column", ReadOnlyAttr, true),
            Bool("Delay Storage Object Updates", ReadOnlyAttr, true),
            Bool("Immobile Rows", ReadOnlyAttr, false),
            Bool("Literal Bookmarks", ReadOnlyAttr, false),
            Bool("Literal Row Identity", ReadOnlyAttr, false),
            Int("Maximum Open Rows", ReadOnlyAttr, scrollable ? 0 : 1),
            Int("Maximum Pending Rows", ReadOnlyAttr, 1),
            Int("Maximum Rows", ReadOnlyAttr, 0),
            Bool("Column Writable", ReadOnlyAttr, true),
            Int("Memory Usage", ReadOnlyAttr, 0),
            Int("Notification Phases", ReadOnlyAttr, 27),
            Bool("Bookmarks Ordered", ReadOnlyAttr, false),
            Bool("Others' Inserts Visible", ReadOnlyAttr, false),
            Bool("Others' Changes Visible", ReadWriteAttr, othersChangesVisible),
            Bool("Own Inserts Visible", ReadWriteAttr, scrollable),
            Bool("Own Changes Visible", ReadWriteAttr, scrollable),
            Bool("Quick Restart", ReadWriteAttr, isCommand || scrollable),
            Bool("Reentrant Events", ReadOnlyAttr, false),
            Bool("Remove Deleted Rows", ReadOnlyAttr, true),
            Bool("Report Multiple Changes", ReadOnlyAttr, true),
            Bool("Row Privileges", ReadOnlyAttr, false),
            Int("Row Threading Model", ReadOnlyAttr, 1),
            Bool("Objects Transacted", ReadOnlyAttr, true),
            Int("Updatability", ReadWriteAttr, updatable ? 7 : 0),
            Bool("Strong Row Identity", ReadOnlyAttr, false),
            Bool("IAccessor", ReadOnlyAttr, true),
            Bool("IColumnsInfo", ReadOnlyAttr, true),
            Bool("IColumnsRowset", ReadWriteAttr, !isCommand),
            Bool("IConnectionPointContainer", ReadWriteAttr, !isCommand && !isTableDirect),
            Bool("IRowset", ReadOnlyAttr, true),
            Bool("IRowsetChange", ReadWriteAttr, updatable),
            Bool("IRowsetIdentity", ReadWriteAttr, false),
            Bool("IRowsetInfo", ReadOnlyAttr, true),
            Bool("IRowsetLocate", ReadWriteAttr, hasBookmarks),
            Bool("IRowsetResynch", ReadOnlyAttr, false),
            Bool("IRowsetScroll", ReadWriteAttr, false),
            Bool("IRowsetUpdate", ReadWriteAttr, updatable),
            Bool("ISupportErrorInfo", ReadWriteAttr, false),
            Bool("ILockBytes", ReadWriteAttr, false),
            Bool("ISequentialStream", ReadWriteAttr, true),
            Bool("IStorage", ReadOnlyAttr, false),
            Bool("IStream", ReadOnlyAttr, false),
            Bool("IRowsetIndex", ReadWriteAttr, isTableDirect),
            Int("Column Set Notification", ReadOnlyAttr, 3),
            Int("Row Delete Notification", ReadOnlyAttr, 3),
            Int("Row First Change Notification", ReadOnlyAttr, 3),
            Int("Row Insert Notification", ReadOnlyAttr, 3),
            Int("Row Resynchronization Notification", ReadOnlyAttr, 3),
            Int("Rowset Release Notification", ReadOnlyAttr, 3),
            Int("Rowset Fetch Position Change Notification", ReadOnlyAttr, 3),
            Int("Row Undo Change Notification", ReadOnlyAttr, 3),
            Int("Row Undo Delete Notification", ReadOnlyAttr, 3),
            Int("Row Undo Insert Notification", ReadOnlyAttr, 3),
            Int("Row Update Notification", ReadOnlyAttr, 3),
            Bool("Append-Only Rowset", ReadWriteAttr, false),
            Bool("Change Inserted Rows", ReadOnlyAttr, true),
            Bool("Return Pending Inserts", ReadOnlyAttr, false),
            Bool("IConvertType", ReadOnlyAttr, true),
            Int("Notification Granularity", ReadOnlyAttr, 2),
            Int("Access Order", ReadOnlyAttr, 2),
            Int("Lock Mode", ReadWriteAttr, pessimistic ? 2 : 1),
            Bool("Server Data on Insert", ReadWriteAttr, true),
            Bool("IRowsetCurrentIndex", ReadWriteAttr, isTableDirect),
            Bool("Jet OLEDB:Validate Rules On Set", ReadWriteAttr, false),
            Int("Jet OLEDB:Fat Cursor Cache Size", ReadWriteAttr, 0),
            Bool("Jet OLEDB:Enable Fat Cursors", ReadWriteAttr, false),
            Int("Jet OLEDB:Partial Bulk Ops", ReadWriteAttr, 0),
            Str("Jet OLEDB:Pass Through Query Connect String", ReadWriteAttr, ""),
            Bool("Jet OLEDB:ODBC Pass-Through Statement", ReadWriteAttr, false),
            Int("Jet OLEDB:Grbit Value", ReadWriteAttr, isCommand ? 0 : grbit),
            Int("Jet OLEDB:Use Grbit", ReadWriteAttr, 0),
            Bool("Jet OLEDB:Stored Query", ReadWriteAttr, false),
            Int("Jet OLEDB:Locking Granularity", ReadWriteAttr, 2),
            Int("Jet OLEDB:Bulk Transactions", ReadWriteAttr, 0),
            Bool("Jet OLEDB:Inconsistent", ReadWriteAttr, true),
            Bool("Jet OLEDB:Pass Through Query Bulk-Op", ReadWriteAttr, false),
            Bool("Bookmarkable", ReadWriteAttr, hasBookmarks),
        ];
    }

    /// <summary>
    /// The 5 dynamic properties of an open server-cursor Field
    /// (evidence/r-oledb-odbc/buffer-typed-server #16-44, evidence/r-oledb-odbc/act-describe-adodb #30,
    /// evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb 3d1ef04b43.a1 calls 46[0]-46[2],
    /// evidence/r-q121-ado-field-props-and-binary-getrows/field-props-server-accdb 82ffda6a77.a1,
    /// field-props-server-mdb 723240074f.a1).
    /// </summary>
    public static PropertySlot[] CreateFieldServerSlots(AdoFieldDescriptor desc) =>
    [
        new(new PropertyDescriptor("BASECOLUMNNAME", 202, 1), desc.PropertyBaseColumnName is { } col ? OwnedVariant.FromText(col) : OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
        new(new PropertyDescriptor("BASETABLENAME", 202, 1), desc.ServerPropertyBaseTableName is { } tbl ? OwnedVariant.FromText(tbl) : OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
        new(new PropertyDescriptor("ISAUTOINCREMENT", 11, 1), OwnedVariant.FromBoolean(desc.PropertyIsAutoIncrement), PropertySlotKind.RecordedReadOnly),
        new(new PropertyDescriptor("ISCASESENSITIVE", 11, 1), OwnedVariant.FromBoolean(false), PropertySlotKind.RecordedReadOnly),
        new(new PropertyDescriptor("COLLATINGSEQUENCE", 3, 1), OwnedVariant.FromInt32(1033), PropertySlotKind.RecordedReadOnly),
    ];

    /// <summary>
    /// The 9 dynamic properties of an open client-cursor read-only (3,3,1) Field
    /// (evidence/r-oledb-odbc/buffer-typed-client #19-47,
    /// evidence/r-q121-ado-field-props-and-binary-getrows/field-props-client-accdb 2c3b6f3497.a1,
    /// field-props-client-mdb 9f017a74b5.a1):
    /// all metadata slots report NULL / False; OPTIMIZE is writable (VT_BOOL True/False) on base columns.
    /// </summary>
    public static PropertySlot[] CreateFieldClientReadOnlySlots(AdoFieldDescriptor desc)
    {
        PropertySlotKind optimizeKind = desc.IsBaseTableColumn
            ? PropertySlotKind.ClientFieldOptimizeWritable
            : PropertySlotKind.RecordedReadOnly;
        return
        [
            new(new PropertyDescriptor("BASECOLUMNNAME", 202, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("BASETABLENAME", 202, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("BASECATALOGNAME", 202, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("BASESCHEMANAME", 202, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("KEYCOLUMN", 11, 1), OwnedVariant.FromBoolean(false), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("ISAUTOINCREMENT", 11, 1), OwnedVariant.FromBoolean(false), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("RELATIONCONDITIONS", 204, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("CALCULATIONINFO", 204, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("OPTIMIZE", 11, 1), OwnedVariant.FromBoolean(false), optimizeKind),
        ];
    }

    /// <summary>
    /// The 9 dynamic properties of an open client-cursor optimistic (3,3,3) or batch-optimistic (3,3,4) Field
    /// (evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb 3d1ef04b43.a1 calls 78[0]-78[2], 79-84,
    /// evidence/r-q121-ado-field-props-and-binary-getrows/field-props-client-accdb 2c3b6f3497.a1,
    /// field-props-client-mdb 9f017a74b5.a1, field-props-keys-and-miss-accdb f1639a74eb.a1,
    /// field-props-keys-and-miss-mdb ee8a3c19db.a1):
    /// BASECOLUMNNAME, BASETABLENAME, BASECATALOGNAME (Null), BASESCHEMANAME (Null), KEYCOLUMN, ISAUTOINCREMENT,
    /// RELATIONCONDITIONS (Null), CALCULATIONINFO (Null), and OPTIMIZE (writable VT_BOOL True/False on base columns).
    /// </summary>
    public static PropertySlot[] CreateFieldClientOptimisticSlots(AdoFieldDescriptor desc)
    {
        PropertySlotKind optimizeKind = desc.IsBaseTableColumn
            ? PropertySlotKind.ClientFieldOptimizeWritable
            : PropertySlotKind.RecordedReadOnly;
        return
        [
            new(new PropertyDescriptor("BASECOLUMNNAME", 202, 1), desc.PropertyBaseColumnName is { } col ? OwnedVariant.FromText(col) : OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("BASETABLENAME", 202, 1), desc.PropertyBaseTableName is { } tbl ? OwnedVariant.FromText(tbl) : OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("BASECATALOGNAME", 202, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("BASESCHEMANAME", 202, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("KEYCOLUMN", 11, 1), OwnedVariant.FromBoolean(desc.IsKeyColumn), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("ISAUTOINCREMENT", 11, 1), OwnedVariant.FromBoolean(desc.PropertyIsAutoIncrement), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("RELATIONCONDITIONS", 204, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("CALCULATIONINFO", 204, 1), OwnedVariant.Null(), PropertySlotKind.RecordedReadOnly),
            new(new PropertyDescriptor("OPTIMIZE", 11, 1), OwnedVariant.FromBoolean(false), optimizeKind),
        ];
    }

    /// <summary>
    /// 88-slot name-only inventory for bound ACCDB Commands outside the recorded <c>adModeRead (1)</c> +
    /// <c>adCmdText (1)</c> + non-prepared shape (evidence/r-q-ado-misc/props-lookup-refresh 0b8d3b783c.a1 calls 38-43):
    /// exposes ordinal/name enumeration and <c>Name</c> while refusing <c>Type</c>, <c>Attributes</c>, <c>Value</c>, and puts.
    /// </summary>
    public static PropertySlot[] CreateBoundCommandNameOnlySlots()
    {
        PropertySlot[] full = CreateBoundCommandSlots();
        PropertySlot[] nameOnly = new PropertySlot[full.Length];
        for (int i = 0; i < full.Length; i++)
        {
            nameOnly[i] = new PropertySlot(full[i].Descriptor, OwnedVariant.Empty(), PropertySlotKind.NameOnlyUnrecorded);
            full[i].Dispose();
        }
        return nameOnly;
    }

    private static unsafe int? TryReadInt32(OwnedVariant variant) =>
        variant.Type switch
        {
            VarType.I4 => (int)variant.Pointer->Int64,
            VarType.I2 => (short)variant.Pointer->Int64,
            _ => null,
        };
}

internal enum PropertiesMode : byte
{
    /// <summary>Connection.Properties: full closed/open inventory, lazy phase refresh, Item miss -> 0x800A0CC1, Refresh -> S_OK.</summary>
    Connection,

    /// <summary>
    /// Open server Recordset: full 88-property inventory with Name, Type, Value, and Attributes
    /// (evidence/r-oledb-odbc/prop-rowset-requests; evidence/r-oledb-odbc/update-others-visible;
    /// evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb 3d1ef04b43.a1).
    /// Supports Count, ordinal Item(0..87), exact/case-insensitive name lookup, and BSTR miss -> 0x800A0CC1 (IErrorInfo absent);
    /// Refresh, out-of-range ordinals, and puts refuse by name.
    /// </summary>
    ServerRecordset,

    /// <summary>
    /// ACCDB client read-only (3,3,1) Recordset: only "Others' Changes Visible", "Own Changes Visible",
    /// "Remove Deleted Rows" (evidence/r-oledb-odbc/update-others-visible k4 #84-96), "Preserve on Commit",
    /// and "Preserve on Abort" (evidence/r-oledb-odbc/txn-held-rows 91a0129038.a1 #64-72) are recorded;
    /// other names, ordinals, and puts refuse by name.
    /// </summary>
    ClientReadOnlyAccdb,

    /// <summary>
    /// Open Field.Properties: 5-property server inventory (evidence/r-oledb-odbc/buffer-typed-server,
    /// evidence/r-oledb-odbc/act-describe-adodb, evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb),
    /// 9-property client read-only inventory (evidence/r-oledb-odbc/buffer-typed-client), or 9-property client optimistic
    /// inventory with populated base/key metadata and writable OPTIMIZE (evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb).
    /// BSTR name misses fail 0x800A0CC1 (IErrorInfo absent).
    /// </summary>
    Field,

    /// <summary>
    /// ACCDB client batch-optimistic (3,3,4) Recordset: full 103-property inventory from
    /// evidence/r-q48-ado-batch-edits/client-props-inventory-accdb, with writable "Update Criteria" (0..3)
    /// and "Update Resync" (0..15).
    /// </summary>
    ClientRecordset,

    /// <summary>
    /// ACCDB client optimistic (3,3,3) Recordset: Count (103), reads of "Update Criteria" (2) and "Update Resync" (1)
    /// (evidence/r-q48-ado-batch-edits/client-props-inventory-accdb #121-131), reads of "Bookmarkable", "IRowsetIdentity",
    /// "Preserve on Commit", and "Preserve on Abort" (all True, Attributes=513), and unknown BSTR name -> 0x800A0CC1
    /// (evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb 3d1ef04b43.a1 calls 54-75);
    /// all other in-inventory names, ordinals, and puts refuse by name.
    /// </summary>
    ClientOptimisticAccdb,

    /// <summary>
    /// Jet 4 MDB client batch-optimistic (3,3,4) Recordset: only "Update Criteria" (0..3 read/write) is recorded
    /// (evidence/r-q48-ado-batch-edits/conflict-update-criteria-mdb); Count, "Update Resync", and other names refuse by name.
    /// </summary>
    ClientBatchMdb,

    /// <summary>
    /// ACCDB server read-only (1,1) / Dynamic-downgraded (2,1) Recordset: only "Others' Changes Visible",
    /// "Own Changes Visible", and "Remove Deleted Rows" are recorded (evidence/r-oledb-odbc/update-others-visible k1, k3);
    /// Count, ordinals, and all other names refuse by name.
    /// </summary>
    ServerRecordsetVisibilityOnly,

    /// <summary>
    /// Jet 4 MDB server ForwardOnly (2,0,1) Recordset: only unknown BSTR lookup miss -> 0x800A0CC1 (IErrorInfo absent,
    /// clears Connection.Errors) is recorded (evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-mdb
    /// ee8a3c19db.a1 calls 635-639); Count, ordinals, and in-inventory reads refuse by name.
    /// </summary>
    ServerRecordsetMdbForwardMissOnly,

    /// <summary>
    /// Bound ACCDB Command on <c>adModeRead (1)</c> + <c>adCmdText (1)</c> + non-prepared (server cursor):
    /// full 88-property inventory with Name, Type, Value, and Attributes, ordinal and BSTR lookup
    /// (miss -> 0x800A0CC1, IErrorInfo absent), read-only put validation, and recorded writable puts
    /// (evidence/r-oledb-odbc/prop-command-set-execute bb46830709.a1).
    /// </summary>
    BoundCommand,

    /// <summary>
    /// Bound ACCDB Command outside the recorded <c>adModeRead (1)</c> + <c>adCmdText (1)</c> + non-prepared shape:
    /// 88-property Count, ordinal Item(0..87).Name, and Close invalidation (0x800A0D5C); Type, Value, Attributes,
    /// BSTR lookup miss, and puts refuse by name (evidence/r-q-ado-misc/props-lookup-refresh 0b8d3b783c.a1 calls 38-43).
    /// </summary>
    BoundCommandNameOnly,
}

/// <summary>
/// A Connection's, Recordset's, or Command's Properties collection (II-12 §16; r-q-ado-misc/props-conn-inventory,
/// props-lookup-refresh, r-fix-wire-ado/ado-open-provider-property-ace-first, r-oledb-odbc/prop-jet-options).
/// Connection.Properties preserves COM identity across Open/Close and refreshes lazily; Recordset and Command
/// Properties invalidate both the collection and held Property wrappers (0x800A0D5C) on Close or ActiveConnection change.
/// </summary>
internal sealed class PropertiesObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoTypes.Properties;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = BuildOperations(Decl);
    // evidence/r-q2-fmt-sort/adox-autogenerate-accdb (683bf498b2.a1 seq 27, 44),
    // evidence/r-q74-lab-ready-gate/adox-types-create-views-delete-and-parentcatalog-accdb (8cfe58fbd6.a1):
    // ADOX.Column.Properties shares IID {00000504-...} with ADODB.Properties but dispatches Count on DISPID 1610743808
    // (Refresh 1610743810) and Property.Name/Type/Attributes on DISPID 1/2/3 per AdoxTypes (msadox.dll).
    private static readonly InterfaceDecl AdoxDecl = AdoxRegistration.Use(AdoxTypes.Properties);
    private static readonly nint AdoxVtable = DualEntries.Build(AdoxDecl);
    private static readonly OperationTable AdoxOperations = BuildOperations(AdoxDecl);

    private static OperationTable BuildOperations(InterfaceDecl decl) => new OperationTable(decl)
        .Get("Count", (self, args) => ((PropertiesObject)self).GetCount())
        .Get("Item", (self, args) => ((PropertiesObject)self).Item(args[0]))
        .Method("Refresh", (self, args) => ((PropertiesObject)self).Refresh());

    private readonly Action _onLookupMiss;
    private readonly Action<AdoErrorEntry[]> _onReadOnlyPropertyPut;
    private readonly Action<int>? _onPageTimeoutChanged;
    private readonly Func<bool>? _isReadOnlySession;
    private readonly PropertiesMode _mode;
    private readonly bool _allowStringMiss;
    private readonly bool _useAdoxDecl;
    private bool _restrictInventoryToNamedLookup;
    private bool _pendingRestrictInventoryToNamedLookup;
    private PropertySlot[] _slots;
    private PropertyObject?[] _wrappers;
    private string[] _names;
    private PropertySlot[] _namedOnlySlots;
    private PropertyObject?[] _namedOnlyWrappers;
    private Func<PropertySlot[]>? _pendingFactory;
    private Func<PropertySlot[]>? _pendingNamedOnlyFactory;
    private string? _pendingRefusal;
    private string? _pageTimeoutOnlyRefusal;
    private bool _invalid;

    public PropertiesObject(
        PropertySlot[] initialSlots,
        Action onLookupMiss,
        Action<AdoErrorEntry[]> onReadOnlyPropertyPut,
        PropertiesMode mode = PropertiesMode.Connection,
        bool allowStringMiss = false,
        bool restrictInventoryToNamedLookup = false,
        bool useAdoxDecl = false,
        PropertySlot[]? initialNamedOnlySlots = null,
        Action<int>? onPageTimeoutChanged = null,
        Func<bool>? isReadOnlySession = null) : base(useAdoxDecl ? AdoxDecl : Decl, useAdoxDecl ? AdoxVtable : Vtable, "ADODB.Properties")
    {
        _slots = initialSlots;
        _wrappers = new PropertyObject?[initialSlots.Length];
        _names = [.. initialSlots.Select(s => s.Descriptor.Name)];
        _namedOnlySlots = initialNamedOnlySlots ?? [];
        _namedOnlyWrappers = new PropertyObject?[_namedOnlySlots.Length];
        _onLookupMiss = onLookupMiss;
        _onReadOnlyPropertyPut = onReadOnlyPropertyPut;
        _onPageTimeoutChanged = onPageTimeoutChanged;
        _isReadOnlySession = isReadOnlySession;
        _mode = mode;
        _allowStringMiss = allowStringMiss;
        _useAdoxDecl = useAdoxDecl;
        _restrictInventoryToNamedLookup = restrictInventoryToNamedLookup;
        _pendingRestrictInventoryToNamedLookup = restrictInventoryToNamedLookup;
    }

    protected override OperationTable Table => _useAdoxDecl ? AdoxOperations : Operations;

    private PropertyObject WrapSlot(PropertySlot slot) =>
        new(slot, _onReadOnlyPropertyPut, _useAdoxDecl, _onLookupMiss, _onPageTimeoutChanged, _isReadOnlySession);

    /// <summary>
    /// Schedule a phase transition (Open, Close, or failed-Open reset). Open keeps held closed-phase Property wrappers
    /// readable until Properties is next touched (r-oledb-odbc/prop-jet-options j9/j10;
    /// r-fix-wire-ado/ado-open-provider-property-ace-first); Close passes <paramref name="invalidateWrappersImmediately"/>
    /// so held open-phase session Property wrappers immediately fail 0x800A0D5C
    /// (evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-accdb, ado-page-timeout-put-mdb calls 90-92).
    /// </summary>
    public void MarkStale(
        Func<PropertySlot[]> nextSlots,
        bool restrictInventoryToNamedLookup = false,
        Func<PropertySlot[]>? nextNamedOnlySlots = null,
        bool invalidateWrappersImmediately = false)
    {
        _pendingRefusal = null;
        _pageTimeoutOnlyRefusal = null;
        _pendingFactory = nextSlots;
        _pendingNamedOnlyFactory = nextNamedOnlySlots;
        _pendingRestrictInventoryToNamedLookup = restrictInventoryToNamedLookup;
        if (invalidateWrappersImmediately)
        {
            InvalidateAndReleaseWrappers();
            Array.Clear(_wrappers);
            Array.Clear(_namedOnlyWrappers);
        }
    }

    /// <summary>
    /// Schedule an unrecorded phase where touching <c>Properties</c> (<c>Count</c>, <c>Item</c>, <c>Refresh</c>)
    /// refuses by name until the next <see cref="MarkStale"/> transition (e.g. Jet 4 MDB opened with Mode=3).
    /// </summary>
    public void MarkUnrecorded(string reason)
    {
        _pendingFactory = null;
        _pendingNamedOnlyFactory = null;
        _pageTimeoutOnlyRefusal = null;
        _pendingRefusal = reason;
    }

    /// <summary>
    /// Schedule a Jet 4 MDB default Mode=16 open phase where only <c>Item("Jet OLEDB:Page Timeout")</c> is recorded
    /// (evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-mdb 4dffe1d02c.a1 calls 12-18) while <c>Count</c>,
    /// <c>Refresh</c>, and all other <c>Item(...)</c> lookups remain refused by name.
    /// </summary>
    public void MarkPageTimeoutOnly(string reason, Func<PropertySlot[]> pageTimeoutSlotFactory)
    {
        _pendingRefusal = null;
        _pageTimeoutOnlyRefusal = reason;
        _pendingFactory = pageTimeoutSlotFactory;
        _pendingNamedOnlyFactory = null;
        _pendingRestrictInventoryToNamedLookup = false;
    }

    /// <summary>
    /// Invalidate this Properties collection and all held Property wrappers (0x800A0D5C, IErrorInfo absent) when the
    /// owning Recordset closes or Command's ActiveConnection changes/closes (evidence/r-q-ado-misc/props-lookup-refresh #40-43).
    /// </summary>
    public void Invalidate()
    {
        if (_invalid)
        {
            return;
        }
        _invalid = true;
        _pendingFactory = null;
        _pendingNamedOnlyFactory = null;
        _pendingRefusal = null;
        _pageTimeoutOnlyRefusal = null;
        InvalidateAndReleaseWrappers();
        DisposeSlots();
        _slots = [];
        _wrappers = [];
        _names = [];
        _namedOnlySlots = [];
        _namedOnlyWrappers = [];
    }

    public IReadOnlyList<PropertySlot> ReadSlotsForOpen()
    {
        EnsureFresh();
        return _slots;
    }

    /// <summary>
    /// Read a lookup-by-name-only boolean slot (such as <c>"CalcDbLargeFile"</c>) before Open without
    /// altering enumerated <see cref="ReadSlotsForOpen"/> count (31/101; A-04 §6.6, N8).
    /// </summary>
    public unsafe bool TryReadNamedOnlyBoolForOpen(string name, out bool value, out bool modified)
    {
        EnsureFresh();
        for (int i = 0; i < _namedOnlySlots.Length; i++)
        {
            if (string.Equals(_namedOnlySlots[i].Descriptor.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                OwnedVariant v = _namedOnlySlots[i].Value;
                value = v.Type == VarType.Bool && (short)v.Pointer->Int64 != 0;
                modified = _namedOnlySlots[i].Modified;
                return true;
            }
        }
        value = false;
        modified = false;
        return false;
    }

    /// <summary>Read an Int32 slot by exact name from an open client Recordset Properties collection (e.g. "Update Criteria", "Update Resync").</summary>
    public unsafe int ReadClientInt32(string name, int fallback)
    {
        if (_invalid)
        {
            return fallback;
        }
        for (int i = 0; i < _slots.Length; i++)
        {
            if (string.Equals(_names[i], name, StringComparison.Ordinal))
            {
                OwnedVariant v = _slots[i].Value;
                return v.Type == VarType.I4 ? (int)v.Pointer->Int64 : fallback;
            }
        }
        return fallback;
    }

    /// <summary>Read a Boolean slot by exact name from an open Properties collection.</summary>
    public unsafe bool ReadBool(string name, bool fallback)
    {
        if (_invalid)
        {
            return fallback;
        }
        for (int i = 0; i < _slots.Length; i++)
        {
            if (string.Equals(_names[i], name, StringComparison.Ordinal))
            {
                OwnedVariant v = _slots[i].Value;
                return v.Type == VarType.Bool ? (short)v.Pointer->Int64 != 0 : fallback;
            }
        }
        return fallback;
    }

    /// <summary>Read a BSTR slot by exact name from an open client Recordset Properties collection (e.g. "Unique Table").</summary>
    public unsafe string ReadClientText(string name, string fallback)
    {
        if (_invalid)
        {
            return fallback;
        }
        for (int i = 0; i < _slots.Length; i++)
        {
            if (string.Equals(_names[i], name, StringComparison.Ordinal))
            {
                OwnedVariant v = _slots[i].Value;
                return v.Type == VarType.Bstr ? (Args.Text((nint)v.Pointer) ?? fallback) : fallback;
            }
        }
        return fallback;
    }

    private void EnsureFresh()
    {
        if (_pendingFactory is null)
        {
            return;
        }
        Func<PropertySlot[]> factory = _pendingFactory;
        Func<PropertySlot[]>? namedOnlyFactory = _pendingNamedOnlyFactory;
        _pendingFactory = null;
        _pendingNamedOnlyFactory = null;
        PropertySlot[] nextSlots = factory();
        PropertySlot[] nextNamedOnly = namedOnlyFactory?.Invoke() ?? [];
        InvalidateAndReleaseWrappers();
        DisposeSlots();
        _slots = nextSlots;
        _wrappers = new PropertyObject?[nextSlots.Length];
        _names = [.. nextSlots.Select(s => s.Descriptor.Name)];
        _namedOnlySlots = nextNamedOnly;
        _namedOnlyWrappers = new PropertyObject?[nextNamedOnly.Length];
        _restrictInventoryToNamedLookup = _pendingRestrictInventoryToNamedLookup;
    }

    private CallResult GetCount()
    {
        if (_invalid)
        {
            return Fail(AdoErrors.ObjectNoLongerValid, publishesErrorInfo: false);
        }
        if (_pendingRefusal is { } refusal)
        {
            return NotImplemented(refusal);
        }
        if (_pageTimeoutOnlyRefusal is { } ptCountRefusal)
        {
            return NotImplemented(ptCountRefusal);
        }
        if (_mode is PropertiesMode.ClientBatchMdb or PropertiesMode.ClientReadOnlyAccdb or PropertiesMode.ServerRecordsetVisibilityOnly or PropertiesMode.ServerRecordsetMdbForwardMissOnly)
        {
            return NotImplemented($"{_mode} Recordset.Properties.Count (not recorded)");
        }
        EnsureFresh();
        if (_restrictInventoryToNamedLookup)
        {
            return CallResult.Fail(Failure.NotModelled(
                "NotModelled.AdoOpenPropertiesOleDbServicesInventory",
                "Connection.Properties.Count while open with non-default OLE DB Services is not recorded (evidence/r-oledb-odbc/act-services-variants queries named properties only)"));
        }
        return Int32(_slots.Length);
    }

    private CallResult Refresh()
    {
        if (_invalid)
        {
            return Fail(AdoErrors.ObjectNoLongerValid, publishesErrorInfo: false);
        }
        if (_pendingRefusal is { } refusal)
        {
            return NotImplemented(refusal);
        }
        if (_pageTimeoutOnlyRefusal is { } ptRefreshRefusal)
        {
            return NotImplemented(ptRefreshRefusal);
        }
        if (_mode != PropertiesMode.Connection)
        {
            return NotImplemented("Recordset/Command.Properties.Refresh (not recorded)");
        }
        EnsureFresh();
        return CallResult.Nothing;
    }

    private unsafe CallResult Item(nint index)
    {
        if (_invalid)
        {
            return Fail(AdoErrors.ObjectNoLongerValid, publishesErrorInfo: false);
        }
        if (_pendingRefusal is { } refusal)
        {
            return NotImplemented(refusal);
        }
        if (_pageTimeoutOnlyRefusal is { } ptItemRefusal)
        {
            if (Args.Text(index) is { } ptKey
                && string.Equals(ptKey, "Jet OLEDB:Page Timeout", StringComparison.Ordinal))
            {
                EnsureFresh();
                if (_slots.Length == 1)
                {
                    return Object(_wrappers[0] ??= WrapSlot(_slots[0]));
                }
            }
            return NotImplemented(ptItemRefusal);
        }
        EnsureFresh();
        if (_mode == PropertiesMode.ClientOptimisticAccdb)
        {
            // evidence/r-q48-ado-batch-edits/client-props-inventory-accdb #121-131 ("Update Criteria", "Update Resync") and
            // evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb 3d1ef04b43.a1 calls 54-75
            // ("Bookmarkable", "IRowsetIdentity", "Preserve on Commit", "Preserve on Abort", and unknown BSTR -> 0x800A0CC1).
            NativeVariant deref = index != 0 ? ByRefValues.Dereference(Args.Cell(index)) : default;
            VarType indexVt = index != 0 ? (VarType)deref.Vt : VarType.Empty;
            if (indexVt == VarType.Bstr)
            {
                string optName = deref.Pointer != 0 ? System.Runtime.InteropServices.Marshal.PtrToStringBSTR(deref.Pointer) : "";
                bool recordedRead = string.Equals(optName, "Update Criteria", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(optName, "Update Resync", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(optName, "Bookmarkable", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(optName, "IRowsetIdentity", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(optName, "Preserve on Commit", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(optName, "Preserve on Abort", StringComparison.OrdinalIgnoreCase);
                for (int i = 0; i < _names.Length; i++)
                {
                    if (string.Equals(_names[i], optName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!recordedRead)
                        {
                            return NotImplemented($"Client optimistic (3,3,3) Recordset.Properties.Item('{optName}') (not recorded)");
                        }
                        if (_wrappers[i] is null)
                        {
                            PropertySlot readOnlySlot = new(_slots[i].Descriptor, _slots[i].Value.CopyPreservingReference(), PropertySlotKind.ClientRecordsetRecordedRead);
                            _slots[i].Value.Dispose();
                            _slots[i] = readOnlySlot;
                            _wrappers[i] = WrapSlot(_slots[i]);
                        }
                        return Object(_wrappers[i]!);
                    }
                }
                _onLookupMiss();
                return Fail(AdoErrors.ItemNotFound, publishesErrorInfo: false);
            }
            return NotImplemented("Client optimistic (3,3,3) Recordset.Properties.Item with ordinal or unrecorded index form");
        }
        if (_mode == PropertiesMode.ClientBatchMdb)
        {
            // r-q48-ado-batch-edits/conflict-update-criteria-mdb: only "Update Criteria" is recorded on Jet 4 MDB (3,3,4).
            if (Args.Text(index) is { } mdbName && string.Equals(mdbName, "Update Criteria", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < _names.Length; i++)
                {
                    if (string.Equals(_names[i], mdbName, StringComparison.OrdinalIgnoreCase))
                    {
                        return Object(_wrappers[i] ??= WrapSlot(_slots[i]));
                    }
                }
            }
            return NotImplemented("Jet 4 MDB client Recordset.Properties.Item outside 'Update Criteria' (not recorded)");
        }
        if (_mode == PropertiesMode.ClientRecordset)
        {
            NativeVariant deref = index != 0 ? ByRefValues.Dereference(Args.Cell(index)) : default;
            VarType indexVt = index != 0 ? (VarType)deref.Vt : VarType.Empty;
            if (indexVt is VarType.I2 or VarType.I4)
            {
                int clientOrd = indexVt == VarType.I2 ? (short)deref.Int64 : (int)deref.Int64;
                if (clientOrd >= 0 && clientOrd < _slots.Length)
                {
                    return Object(_wrappers[clientOrd] ??= WrapSlot(_slots[clientOrd]));
                }
            }
            else if (indexVt == VarType.Bstr)
            {
                string clientName = deref.Pointer != 0 ? System.Runtime.InteropServices.Marshal.PtrToStringBSTR(deref.Pointer) : "";
                for (int i = 0; i < _names.Length; i++)
                {
                    if (string.Equals(_names[i], clientName, StringComparison.OrdinalIgnoreCase))
                    {
                        return Object(_wrappers[i] ??= WrapSlot(_slots[i]));
                    }
                }
                return NotImplemented($"Client Recordset.Properties.Item('{clientName}') miss (not recorded)");
            }
            return NotImplemented("Client Recordset.Properties.Item with out-of-range ordinal or unrecorded index form");
        }
        if (_mode is PropertiesMode.ClientReadOnlyAccdb or PropertiesMode.ServerRecordsetVisibilityOnly)
        {
            // evidence/r-oledb-odbc/update-others-visible k1/k3/k4: visibility/delete-row reads on server (1,1)/(2,1) and client (3,3,1);
            // evidence/r-oledb-odbc/txn-held-rows (91a0129038.a1 calls 64-71): "Preserve on Commit" and "Preserve on Abort" (both True, Attributes=513) on client (3,3,1).
            bool allowPreserveOnClientReadOnly = _mode == PropertiesMode.ClientReadOnlyAccdb;
            if (Args.Text(index) is { } roName
                && (string.Equals(roName, "Others' Changes Visible", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(roName, "Own Changes Visible", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(roName, "Remove Deleted Rows", StringComparison.OrdinalIgnoreCase)
                    || (allowPreserveOnClientReadOnly
                        && (string.Equals(roName, "Preserve on Commit", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(roName, "Preserve on Abort", StringComparison.OrdinalIgnoreCase)))))
            {
                for (int i = 0; i < _names.Length; i++)
                {
                    if (string.Equals(_names[i], roName, StringComparison.OrdinalIgnoreCase))
                    {
                        return Object(_wrappers[i] ??= WrapSlot(_slots[i]));
                    }
                }
            }
            string label = _mode == PropertiesMode.ClientReadOnlyAccdb ? "Client read-only (3,3,1)" : "Server read-only (1,1)/(2,1)";
            return NotImplemented($"{label} Recordset.Properties.Item outside recorded visibility/preservation properties (not recorded)");
        }
        if (_mode == PropertiesMode.ServerRecordsetMdbForwardMissOnly)
        {
            // evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-mdb (ee8a3c19db.a1 calls 635-639):
            // unknown BSTR lookup on Jet 4 MDB server ForwardOnly (2,0,1) Recordset.Properties clears Connection.Errors
            // and fails 0x800A0CC1 (IErrorInfo absent).
            NativeVariant deref = index != 0 ? ByRefValues.Dereference(Args.Cell(index)) : default;
            if (index != 0 && (VarType)deref.Vt == VarType.Bstr)
            {
                string propName = deref.Pointer != 0 ? System.Runtime.InteropServices.Marshal.PtrToStringBSTR(deref.Pointer) : "";
                bool inInventory = false;
                for (int i = 0; i < _names.Length; i++)
                {
                    if (string.Equals(_names[i], propName, StringComparison.OrdinalIgnoreCase))
                    {
                        inInventory = true;
                        break;
                    }
                }
                if (!inInventory)
                {
                    _onLookupMiss();
                    return Fail(AdoErrors.ItemNotFound, publishesErrorInfo: false);
                }
            }
            return NotImplemented("Jet 4 MDB server ForwardOnly Recordset.Properties.Item outside unknown BSTR miss (not recorded)");
        }
        if (_mode is PropertiesMode.ServerRecordset or PropertiesMode.Field or PropertiesMode.BoundCommand or PropertiesMode.BoundCommandNameOnly)
        {
            string kindLabel = _mode switch
            {
                PropertiesMode.Field => "Field",
                PropertiesMode.BoundCommand or PropertiesMode.BoundCommandNameOnly => "Command",
                _ => "Server Recordset",
            };
            NativeVariant deref = index != 0 ? ByRefValues.Dereference(Args.Cell(index)) : default;
            VarType indexVt = index != 0 ? (VarType)deref.Vt : VarType.Empty;
            if (indexVt is VarType.I2 or VarType.I4)
            {
                int ord = indexVt == VarType.I2 ? (short)deref.Int64 : (int)deref.Int64;
                if (ord >= 0 && ord < _slots.Length)
                {
                    return Object(_wrappers[ord] ??= WrapSlot(_slots[ord]));
                }
                // evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-accdb (f1639a74eb.a1),
                // field-props-keys-and-miss-mdb (ee8a3c19db.a1): out-of-range ordinal (-1, Count) on Field.Properties
                // clears Connection.Errors and fails 0x800A0CC1 (IErrorInfo absent) across all 7 cursor tuples.
                if (_mode == PropertiesMode.Field)
                {
                    _onLookupMiss();
                    return Fail(AdoErrors.ItemNotFound, publishesErrorInfo: false);
                }
            }
            else if (indexVt == VarType.Bstr)
            {
                string propName = deref.Pointer != 0 ? System.Runtime.InteropServices.Marshal.PtrToStringBSTR(deref.Pointer) : "";
                for (int i = 0; i < _names.Length; i++)
                {
                    if (string.Equals(_names[i], propName, StringComparison.OrdinalIgnoreCase))
                    {
                        return Object(_wrappers[i] ??= WrapSlot(_slots[i]));
                    }
                }
                // evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb (3d1ef04b43.a1 calls 43, 46[0]-46[2]),
                // evidence/r-q121-ado-field-props-and-binary-getrows/field-props-keys-and-miss-accdb (f1639a74eb.a1),
                // field-props-keys-and-miss-mdb (ee8a3c19db.a1): missing BSTR property name clears Connection.Errors
                // and fails 0x800A0CC1 (IErrorInfo absent); unrecorded cursor shapes stay refused by name.
                if (_allowStringMiss)
                {
                    _onLookupMiss();
                    return Fail(AdoErrors.ItemNotFound, publishesErrorInfo: false);
                }
                return NotImplemented($"{kindLabel}.Properties.Item('{propName}') miss (not recorded)");
            }
            return NotImplemented($"{kindLabel}.Properties.Item with out-of-range ordinal or unrecorded index form");
        }
        if (_restrictInventoryToNamedLookup)
        {
            NativeVariant idxDeref = ByRefValues.Dereference(Args.Cell(index));
            if (idxDeref.Type != VarType.Bstr)
            {
                return CallResult.Fail(Failure.NotModelled(
                    "NotModelled.AdoOpenPropertiesOleDbServicesInventory",
                    "Connection.Properties.Item(ordinal) while open with non-default OLE DB Services is not recorded (evidence/r-oledb-odbc/act-services-variants queries named properties only)"));
            }
        }
        switch (AdoLookup.Find(index, _names, out int ordinal))
        {
            case AdoLookup.Outcome.Found:
                return Object(_wrappers[ordinal] ??= WrapSlot(_slots[ordinal]));
            case AdoLookup.Outcome.NotFound:
                if (_namedOnlySlots.Length > 0 && Args.Text(index) is { } namedKey)
                {
                    for (int i = 0; i < _namedOnlySlots.Length; i++)
                    {
                        if (string.Equals(_namedOnlySlots[i].Descriptor.Name, namedKey, StringComparison.OrdinalIgnoreCase))
                        {
                            return Object(_namedOnlyWrappers[i] ??= WrapSlot(_namedOnlySlots[i]));
                        }
                    }
                }
                // r-q-cursor-dao/errado-clear-by-operation, r-oledb-odbc/act-provider-identity, prop-jet-options j3:
                // Properties.Item lookup miss clears Connection.Errors and omits IErrorInfo in both closed and open phases.
                _onLookupMiss();
                return Fail(AdoErrors.ItemNotFound, publishesErrorInfo: false);
            default:
                return NotImplemented("Properties.Item with this index form (not asked)");
        }
    }

    private void InvalidateAndReleaseWrappers()
    {
        foreach (PropertyObject? p in _wrappers)
        {
            if (p is not null)
            {
                p.Invalidate();
                p.Release();
            }
        }
        foreach (PropertyObject? p in _namedOnlyWrappers)
        {
            if (p is not null)
            {
                p.Invalidate();
                p.Release();
            }
        }
    }

    private void DisposeSlots()
    {
        foreach (PropertySlot slot in _slots)
        {
            slot.Dispose();
        }
        foreach (PropertySlot slot in _namedOnlySlots)
        {
            slot.Dispose();
        }
    }

    protected override void OnFinalRelease()
    {
        InvalidateAndReleaseWrappers();
        DisposeSlots();
    }
}

/// <summary>
/// A dynamic ADODB.Property wrapper: Name, Type, Attributes and Value of its slot. Becomes invalid (0x800A0D5C,
/// IErrorInfo absent) once its owning Properties collection refreshes across Open/Close or is invalidated.
/// </summary>
internal sealed unsafe class PropertyObject : AdoObject
{
    private static readonly InterfaceDecl Decl = AdoTypes.Property;
    private static readonly nint Vtable = DualEntries.Build(Decl);
    private static readonly OperationTable Operations = BuildOperations(Decl);
    private static readonly InterfaceDecl AdoxDecl = AdoxRegistration.Use(AdoxTypes.Property);
    private static readonly nint AdoxVtable = DualEntries.Build(AdoxDecl);
    private static readonly OperationTable AdoxOperations = BuildOperations(AdoxDecl);

    private static OperationTable BuildOperations(InterfaceDecl decl) => new OperationTable(decl)
        .Get("Name", (self, args) => ((PropertyObject)self).Live(p => Text(p._slot.Descriptor.Name)))
        .Get("Type", (self, args) => ((PropertyObject)self).Live(p => p.GetTypeValue()))
        .Get("Attributes", (self, args) => ((PropertyObject)self).Live(p => p.GetAttributes()))
        .Get("Value", (self, args) => ((PropertyObject)self).Live(p => p.GetValue()))
        .Put("Value", (self, args) =>
        {
            nint arg = args[0];
            return ((PropertyObject)self).Live(p => p.PutValue(arg));
        });

    private readonly PropertySlot _slot;
    private readonly Action<AdoErrorEntry[]> _onReadOnlyPropertyPut;
    private readonly Action? _onClearErrors;
    private readonly Action<int>? _onPageTimeoutChanged;
    private readonly Func<bool>? _isReadOnlySession;
    private readonly bool _useAdoxDecl;
    private bool _invalid;

    public PropertyObject(
        PropertySlot slot,
        Action<AdoErrorEntry[]> onReadOnlyPropertyPut,
        bool useAdoxDecl = false,
        Action? onClearErrors = null,
        Action<int>? onPageTimeoutChanged = null,
        Func<bool>? isReadOnlySession = null)
        : base(useAdoxDecl ? AdoxDecl : Decl, useAdoxDecl ? AdoxVtable : Vtable, "ADODB.Property")
    {
        _slot = slot;
        _onReadOnlyPropertyPut = onReadOnlyPropertyPut;
        _useAdoxDecl = useAdoxDecl;
        _onClearErrors = onClearErrors;
        _onPageTimeoutChanged = onPageTimeoutChanged;
        _isReadOnlySession = isReadOnlySession;
    }

    protected override OperationTable Table => _useAdoxDecl ? AdoxOperations : Operations;

    public void Invalidate() => _invalid = true;

    private CallResult Live(Func<PropertyObject, CallResult> op) =>
        _invalid ? Fail(AdoErrors.ObjectNoLongerValid, publishesErrorInfo: false) : op(this);

    private CallResult GetTypeValue() => _slot.Kind == PropertySlotKind.NameOnlyUnrecorded
        ? NotImplemented($"Property.Type on '{_slot.Descriptor.Name}' (not recorded)")
        : Int32(_slot.Descriptor.Type);

    private CallResult GetAttributes() => _slot.Kind == PropertySlotKind.NameOnlyUnrecorded
        ? NotImplemented($"Property.Attributes on '{_slot.Descriptor.Name}' (not recorded)")
        : Int32(_slot.Descriptor.Attributes);

    private CallResult GetValue() => _slot.Kind == PropertySlotKind.NameOnlyUnrecorded
        ? NotImplemented($"Property.Value on '{_slot.Descriptor.Name}' (not recorded)")
        : CallResult.Of(_slot.Value.CopyPreservingReference());

    private CallResult PutValue(nint arg)
    {
        if (arg == 0)
        {
            return NotImplemented("Property.Value = Missing");
        }
        if (_slot.Kind is PropertySlotKind.ClientRecordsetRecordedRead or PropertySlotKind.RecordedReadOnly or PropertySlotKind.NameOnlyUnrecorded)
        {
            return NotImplemented($"Property.Value = ... on '{_slot.Descriptor.Name}' (not recorded)");
        }
        if (_slot.Kind == PropertySlotKind.CommandReadOnly)
        {
            // evidence/r-oledb-odbc/prop-command-set-execute (bb46830709.a1 calls 20, 39, 58, 153, 172):
            // Putting a read-only (Attributes=513) Command property to its current value succeeds as a no-op (call 39);
            // putting a different value fails 0x80040E21 ADODB.Property "Read-only property value was not set." without IErrorInfo.
            NativeVariant* raw = Args.Cell(arg);
            if (((VarType)raw->Vt & VarType.ByRef) != 0 && raw->Pointer == 0)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoCommandPropertyPutType", $"Command.Properties(\"{_slot.Descriptor.Name}\").Value = null ByRef is not recorded"));
            }
            NativeVariant deref = ByRefValues.Dereference(raw);
            if (_slot.Descriptor.Type == 3)
            {
                if ((VarType)deref.Vt != VarType.I4)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.AdoCommandPropertyPutType", $"Command.Properties(\"{_slot.Descriptor.Name}\").Value = {(VarType)deref.Vt} is not recorded"));
                }
                int incoming = (int)deref.Int64;
                int current = _slot.Value.Type == VarType.I4 ? (int)_slot.Value.Pointer->Int64 : 0;
                return incoming == current
                    ? CallResult.Nothing
                    : CallResult.Fail(ReadOnlyPropertyFailure("ADODB.Property", Decl.Iid, publishesErrorInfo: false));
            }
            if (_slot.Descriptor.Type == 11)
            {
                if ((VarType)deref.Vt != VarType.Bool)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.AdoCommandPropertyPutType", $"Command.Properties(\"{_slot.Descriptor.Name}\").Value = {(VarType)deref.Vt} is not recorded"));
                }
                bool incoming = (short)deref.Int64 != 0;
                bool current = _slot.Value.Type == VarType.Bool && (short)_slot.Value.Pointer->Int64 != 0;
                return incoming == current
                    ? CallResult.Nothing
                    : CallResult.Fail(ReadOnlyPropertyFailure("ADODB.Property", Decl.Iid, publishesErrorInfo: false));
            }
            return CallResult.Fail(Failure.NotModelled("NotModelled.AdoCommandPropertyPutType", $"Command.Properties(\"{_slot.Descriptor.Name}\").Value put for type {_slot.Descriptor.Type} is not recorded"));
        }
        if (_slot.Kind == PropertySlotKind.CommandWritable)
        {
            // evidence/r-oledb-odbc/prop-command-set-execute (bb46830709.a1 calls 77, 96, 115, 134):
            // Bookmarkable = True, Hold Rows = True, Others' Changes Visible = True, Updatability = 7.
            NativeVariant* raw = Args.Cell(arg);
            if (((VarType)raw->Vt & VarType.ByRef) != 0 && raw->Pointer == 0)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoCommandPropertyPutType", $"Command.Properties(\"{_slot.Descriptor.Name}\").Value = null ByRef is not recorded"));
            }
            NativeVariant deref = ByRefValues.Dereference(raw);
            if (_slot.Descriptor.Name == "Updatability")
            {
                if ((VarType)deref.Vt != VarType.I4)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.AdoCommandPropertyPutType", $"Command.Properties(\"Updatability\").Value = {(VarType)deref.Vt} is not recorded"));
                }
                int intVal = (int)deref.Int64;
                if (intVal != 7)
                {
                    return CallResult.Fail(Failure.NotModelled("NotModelled.AdoCommandPropertyPutValue", $"Command.Properties(\"Updatability\").Value = {intVal} is not recorded (only 7 is recorded)"));
                }
                _slot.Value.Dispose();
                _slot.Value = OwnedVariant.FromInt32(7);
                _slot.Modified = true;
                return CallResult.Nothing;
            }
            if ((VarType)deref.Vt != VarType.Bool)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoCommandPropertyPutType", $"Command.Properties(\"{_slot.Descriptor.Name}\").Value = {(VarType)deref.Vt} is not recorded"));
            }
            bool flag = (short)deref.Int64 != 0;
            if (!flag)
            {
                return CallResult.Fail(Failure.NotModelled("NotModelled.AdoCommandPropertyPutValue", $"Command.Properties(\"{_slot.Descriptor.Name}\").Value = False is not recorded"));
            }
            _slot.Value.Dispose();
            _slot.Value = OwnedVariant.FromBoolean(true);
            _slot.Modified = true;
            return CallResult.Nothing;
        }
        if (_slot.Kind == PropertySlotKind.ClientFieldOptimizeWritable)
        {
            // evidence/r-q81-ready-gate/ado-server-rs-and-field-properties-accdb (3d1ef04b43.a1 calls 82-84),
            // evidence/r-q121-ado-field-props-and-binary-getrows/field-props-client-accdb (2c3b6f3497.a1 calls 776-918),
            // field-props-client-mdb (9f017a74b5.a1 calls 776-918):
            // Client (3,3,1), (3,3,3), (3,3,4) Field.Properties("OPTIMIZE").Value accepts VT_BOOL True (-1) and False (0)
            // and reads back the written value; non-Boolean values were not recorded and refuse by name.
            NativeVariant deref = ByRefValues.Dereference(Args.Cell(arg));
            if ((VarType)deref.Vt != VarType.Bool)
            {
                return NotImplemented("Client Field.Properties(\"OPTIMIZE\").Value = non-Boolean (not recorded)");
            }
            bool flag = (short)deref.Int64 != 0;
            _slot.Value.Dispose();
            _slot.Value = OwnedVariant.FromBoolean(flag);
            _slot.Modified = true;
            return CallResult.Nothing;
        }
        if (_slot.Kind == PropertySlotKind.ClientRecordsetWritable)
        {
            if (_slot.Descriptor.Name == "Unique Table")
            {
                // r-ado-1b/persist-reconnect-adtg #53, r-ado-1b/persist-reconnect-xml #53:
                // "Unique Table" accepts a BSTR table name on an open client batch Recordset.
                if (Args.Text(arg) is not string tableText)
                {
                    return NotImplemented("Client Recordset.Properties(\"Unique Table\").Value = non-BSTR (not recorded)");
                }
                _slot.Value.Dispose();
                _slot.Value = OwnedVariant.FromText(tableText);
                _slot.Modified = true;
                return CallResult.Nothing;
            }
            // r-q48-ado-batch-edits/client-props-inventory-accdb #26-#40, #50-#85:
            // non-integer -> 0x800A0D5D (ADODB.Property, helpContext 1240652, IErrorInfo absent, Errors.Count 0);
            // out-of-range Int32 -> 0x80040E21 (ADODB.Property, helpContext 1240640, IErrorInfo absent) + 2 Connection.Errors.
            if (AdoArgs.Int32(arg) is not int intVal)
            {
                return Fail(AdoErrors.WrongValueType, publishesErrorInfo: false);
            }
            bool valid = _slot.Descriptor.Name switch
            {
                "Update Criteria" => intVal is >= 0 and <= 3,
                "Update Resync" => intVal is >= 0 and <= 15,
                _ => false,
            };
            if (!valid)
            {
                _onReadOnlyPropertyPut(
                [
                    new AdoErrorEntry(HResultErrorsOccurred, CursorEngineSource, CursorEngineMultipleStepDescription, "", 0, "", 0),
                    new AdoErrorEntry(HResultErrorsOccurred, "ADODB.Property", InvalidPropertyValueDescription, "", ProviderHelpContext, "", HResultErrorsOccurred),
                ]);
                return CallResult.Fail(InvalidPropertyValueFailure("ADODB.Property", Decl.Iid, publishesErrorInfo: false));
            }
            _slot.Value.Dispose();
            _slot.Value = OwnedVariant.FromInt32(intVal);
            _slot.Modified = true;
            return CallResult.Nothing;
        }
        if (_slot.Kind == PropertySlotKind.OpenReadOnly)
        {
            // r-ado-1b/conn-set-while-open: 2 entries in Connection.Errors, 0x80040E21, IErrorInfo absent.
            _onReadOnlyPropertyPut(
            [
                new AdoErrorEntry(HResultErrorsOccurred, AceEngineSource, MultipleStepDescription, "", 0, "", 0),
                new AdoErrorEntry(HResultErrorsOccurred, "ADODB.Property", ReadOnlyPropertyDescription, "", ProviderHelpContext, "", HResultErrorsOccurred),
            ]);
            return CallResult.Fail(ReadOnlyPropertyFailure("ADODB.Property", Decl.Iid, publishesErrorInfo: false));
        }
        if (_slot.Kind == PropertySlotKind.OpenSession)
        {
            if (_slot.Descriptor.Name == "Jet OLEDB:Page Timeout")
            {
                if (_isReadOnlySession?.Invoke() == true)
                {
                    return NotImplemented("Property.Value = ... on 'Jet OLEDB:Page Timeout' on a read-only (Mode=adModeRead) connection (not recorded)");
                }
                // evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-accdb (5f3e8d0bf1.a1 calls 24-88),
                // evidence/r-q127-dao-ado-cursor/ado-page-timeout-put-mdb (4dffe1d02c.a1 calls 24-88):
                // positive coercible values (VT_I4, VT_I2, numeric VT_BSTR, VT_R8 via banker's rounding) succeed
                // without clearing Connection.Errors and update the session's EffectivePageTimeoutMs;
                // non-positive coercible values (0, -1, VT_EMPTY -> 0, VT_BOOL True -> -1) fail 0x80040E21
                // (ADODB.Property, IErrorInfo absent) and populate 2 Connection.Errors;
                // non-coercible VT_BSTR ("abc") and VT_NULL (DISP_E_TYPEMISMATCH) clear Connection.Errors and fail 0x800A0D5D
                // (ADODB.Property, helpContext 1240652, IErrorInfo absent).
                NativeVariant* raw = Args.Cell(arg);
                if (((VarType)raw->Vt & VarType.ByRef) != 0 && raw->Pointer == 0)
                {
                    return NotImplemented("Property.Value = null ByRef on 'Jet OLEDB:Page Timeout' (not recorded)");
                }
                NativeVariant deref = ByRefValues.Dereference(raw);
                VarType vt = (VarType)deref.Vt;
                if (vt is not (VarType.I4 or VarType.I2 or VarType.Bstr or VarType.Null or VarType.Empty or VarType.Bool or VarType.R8))
                {
                    return NotImplemented($"Property.Value = {vt} on 'Jet OLEDB:Page Timeout' (not recorded)");
                }
                OwnedVariant? coerced = OwnedVariant.ChangeType(&deref, VarType.I4, SessionLocale.Lcid, out int changeHr);
                if (coerced is null)
                {
                    if (vt is VarType.Bstr or VarType.Null && changeHr == HResultTypeMismatch)
                    {
                        _onClearErrors?.Invoke();
                        return Fail(AdoErrors.WrongValueType, publishesErrorInfo: false);
                    }
                    return NotImplemented($"Property.Value = non-coercible {vt} (0x{changeHr:X8}) on 'Jet OLEDB:Page Timeout' (not recorded)");
                }
                int pageTimeoutMs = (int)coerced.Pointer->Int64;
                if (pageTimeoutMs <= 0)
                {
                    coerced.Dispose();
                    _onReadOnlyPropertyPut(
                    [
                        new AdoErrorEntry(HResultErrorsOccurred, AceEngineSource, MultipleStepDescription, "", 0, "", 0),
                        new AdoErrorEntry(HResultErrorsOccurred, "ADODB.Property", InvalidPropertyValueDescription, "", ProviderHelpContext, "", HResultErrorsOccurred),
                    ]);
                    return CallResult.Fail(InvalidPropertyValueFailure("ADODB.Property", Decl.Iid, publishesErrorInfo: false));
                }
                _slot.Value.Dispose();
                _slot.Value = coerced;
                _slot.Modified = true;
                _onPageTimeoutChanged?.Invoke(pageTimeoutMs);
                return CallResult.Nothing;
            }
            return NotImplemented($"Property.Value = ... on open session property '{_slot.Descriptor.Name}' (not asked)");
        }
        if ((_slot.Descriptor.Attributes & 1024) == 0)
        {
            return NotImplemented($"Property.Value = ... on read-only init property '{_slot.Descriptor.Name}' (not asked)");
        }
        VarType target = AdoValues.VarTypeOf(_slot.Descriptor.Type) ?? VarType.Empty;
        OwnedVariant? converted = target == VarType.Empty ? null : OwnedVariant.ChangeType(Args.Cell(arg), target, SessionLocale.Lcid, out _);
        if (converted is null)
        {
            return NotImplemented($"Property.Value = a value that does not convert to type {_slot.Descriptor.Type} (not asked)");
        }
        _slot.Value.Dispose();
        _slot.Value = converted;
        _slot.Modified = true;
        return CallResult.Nothing;
    }
}
