using System.Runtime.InteropServices;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.OleDb;

/// <summary>
/// Provenance marker for W-L5/factory-rowset (<c>mzxs</c>; II-14 §§27–30; II-16 §23; A-02 R-OLEDB-1).
/// Keeps direct-vtable / constructed-model verification explicitly distinct from third-party native or managed
/// consumer (<c>System.Data.OleDb</c> / <c>CoCreateInstance</c>) qualification, which stays open until
/// <c>W-L5/commands-updates-consumers</c> (<c>wqqp</c>).
/// </summary>
internal enum OleDbVerificationLane : byte
{
    /// <summary>Direct x64 COM vtable verification in managed/NativeAOT test harness (<c>W-L5/factory-rowset</c>).</summary>
    DirectVtableConstructedModel = 1,

    /// <summary>Observed external native C/C++ OLE DB consumer (reserved for <c>wqqp</c>).</summary>
    ObservedNativeConsumer = 2,

    /// <summary>Observed managed <c>System.Data.OleDb</c> consumer (reserved for <c>wqqp</c>).</summary>
    ObservedManagedOleDbConsumer = 3,
}

/// <summary>
/// Provider provenance snapshot exposed for diagnostics and honesty tests (II-14 §30, R-OLEDB-1):
/// confirms that the activated object is CalcDb's own OLE DB provider over shared <c>CalcDb.Storage</c> /
/// <c>CalcDb.Catalog</c> / <c>CalcDb.Isam</c>, never ACE and never forwarding through DAO or ADO.
/// </summary>
internal sealed record OleDbProviderIdentity(
    Guid Clsid,
    string ProgId,
    string ProviderName,
    string OleDbVersion,
    string DbmsName,
    string DbmsVersion,
    OleDbVerificationLane VerificationLane);

/// <summary>
/// Standard Windows x64 OLE DB interface IIDs (<c>Windows SDK 10.0.26100.0\um\oledb.h</c> and <c>objidl.h</c>;
/// verified against <c>evidence/r-q2-ado-misc/ole-act-datasource-routes</c> and <c>ole-act-datasource-interfaces</c>).
/// </summary>
internal static class OleDbIids
{
    public static readonly Guid IPersist = new("0000010C-0000-0000-C000-000000000046");
    public static readonly Guid IDBInitialize = new("0C733A8B-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IDBProperties = new("0C733A8A-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IDBCreateSession = new("0C733A5D-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IDBInfo = new("0C733A89-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IDBDataSourceAdmin = new("0C733A7A-2A1C-11CE-ADE5-00AA0044773D");

    public static readonly Guid IOpenRowset = new("0C733A69-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid ISessionProperties = new("0C733A85-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IGetDataSource = new("0C733A75-2A1C-11CE-ADE5-00AA0044773D");

    // W-L5/commands-updates-consumers (wqqp) session, command, transaction, schema, stream & error IIDs (Windows SDK 10.0.26100.0).
    public static readonly Guid IDBCreateCommand = new("0C733A1D-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IDBSchemaRowset = new("0C733A7B-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid ITransaction = new("0FB15084-AF41-11CE-BD2B-204C4F4F5020");
    public static readonly Guid ITransactionLocal = new("0C733A5F-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid ITransactionJoin = new("0C733A5E-2A1C-11CE-ADE5-00AA0044773D");

    public static readonly Guid ICommand = new("0C733A63-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid ICommandText = new("0C733A27-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid ICommandProperties = new("0C733A79-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid ICommandPrepare = new("0C733A26-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid ICommandWithParameters = new("0C733A64-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IConvertType = new("0C733A88-2A1C-11CE-ADE5-00AA0044773D");

    public static readonly Guid IRowset = new("0C733A7C-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IRowsetInfo = new("0C733A55-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IAccessor = new("0C733A8C-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IColumnsInfo = new("0C733A11-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IRowsetLocate = new("0C733A7D-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IRowsetChange = new("0C733A05-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IRowsetUpdate = new("0C733A6D-2A1C-11CE-ADE5-00AA0044773D");

    public static readonly Guid ISequentialStream = new("0C733A30-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid IErrorInfo = new("1CF2B120-547D-101B-8E65-08002B2BD119");
    public static readonly Guid IErrorRecords = new("0C733A67-2A1C-11CE-ADE5-00AA0044773D");
    public static readonly Guid ISupportErrorInfo = new("DF0B3D60-548F-101B-8E65-08002B2BD119");
}

/// <summary>Standard OLE DB command dialect GUIDs (<c>oledb.h</c> / <c>oledbguid.h</c>).</summary>
internal static class OleDbDialectGuids
{
    public static readonly Guid Default = new("C8B521FB-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid Sql = new("C8B522D7-5CF3-11CE-ADE5-00AA0044773D");
}

/// <summary>Standard OLE DB schema rowset GUIDs (<c>oledb.h</c> / <c>oledbguid.h</c>).</summary>
internal static class OleDbSchemaGuids
{
    public static readonly Guid Tables = new("C8B52229-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid Columns = new("C8B52214-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid Indexes = new("C8B5221E-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid PrimaryKeys = new("C8B522C5-5CF3-11CE-ADE5-00AA0044773D");
}

/// <summary>Standard OLE DB property-set GUIDs (<c>oledb.h</c> lines 1527–1538) and Jet/ACE DBINIT GUID.</summary>
internal static class OleDbPropSetGuids
{
    public static readonly Guid DataSource = new("C8B522BA-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid DataSourceInfo = new("C8B522BB-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid DbInit = new("C8B522BC-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid Rowset = new("C8B522BE-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid DataSourceAll = new("C8B522C0-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid DataSourceInfoAll = new("C8B522C1-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid RowsetAll = new("C8B522C2-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid Session = new("C8B522C6-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid SessionAll = new("C8B522C7-5CF3-11CE-ADE5-00AA0044773D");
    public static readonly Guid DbInitAll = new("C8B522CA-5CF3-11CE-ADE5-00AA0044773D");

    /// <summary>Jet/ACE provider-specific initialization property set (<c>DBPROPSET_JETOLEDB_DBINIT</c>).</summary>
    public static readonly Guid JetOleDbInit = new("D75E3850-C26C-11D0-95B5-00C04FB68104");
}

/// <summary>Standard OLE DB <c>DBPROP_*</c> property IDs (<c>oledb.h</c> lines 1709–1867).</summary>
internal static class OleDbPropIds
{
    // DBPROPSET_DBINIT
    public const uint AuthPassword = 0x09;
    public const uint AuthPersistSensitiveAuthInfo = 0x0B;
    public const uint AuthUserId = 0x0C;
    public const uint InitDataSource = 0x3B;
    public const uint InitMode = 0x3F;
    public const uint InitPrompt = 0x40;
    public const uint InitProviderString = 0xA0;

    // DBPROPSET_JETOLEDB_DBINIT
    public const uint JetDatabasePassword = 0x02;
    public const uint JetEngineType = 0x03;

    // DBPROPSET_DATASOURCEINFO
    public const uint DbmsName = 0x28;
    public const uint DbmsVer = 0x29;
    public const uint ProviderName = 0x60;
    public const uint ProviderOleDbVer = 0x61;

    // DBPROPSET_SESSION
    public const uint SessAutoCommitIsoLevels = 0xBE;

    // DBPROPSET_ROWSET
    public const uint AbortPreserve = 0x02;
    public const uint Bookmarks = 0x0E;
    public const uint CanFetchBackwards = 0x12;
    public const uint CanHoldRows = 0x13;
    public const uint CanScrollBackwards = 0x15;
    public const uint CommitPreserve = 0x23;
    public const uint ImmobileRows = 0x2F;
    public const uint LiteralBookmarks = 0x43;
    public const uint MaxOpenRows = 0x47;
    public const uint MaxRows = 0x49;
    public const uint OrderedBookmarks = 0x56;
    public const uint OtherInsert = 0x57;
    public const uint OtherUpdateDelete = 0x58;
    public const uint OwnInsert = 0x59;
    public const uint OwnUpdateDelete = 0x5A;
    public const uint Updatability = 0x75;
    public const uint StrongIdentity = 0x77;
    public const uint IAccessor = 0x79;
    public const uint IColumnsInfo = 0x7A;
    public const uint IRowset = 0x7E;
    public const uint IRowsetChange = 0x7F;
    public const uint IRowsetInfo = 0x81;
    public const uint IRowsetLocate = 0x82;
    public const uint IRowsetUpdate = 0x86;
}

/// <summary>Standard OLE DB HRESULTs (<c>oledberr.h</c>).</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Win32 / OLE DB HRESULT constant names.")]
internal static class OleDbHResults
{
    public const int S_FALSE = 1;
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_OUTOFMEMORY = unchecked((int)0x8007000E);
    public const int STG_E_ACCESSDENIED = unchecked((int)0x80030005);
    public const int STG_E_INVALIDPOINTER = unchecked((int)0x80030009);
    public const int STG_E_READFAULT = unchecked((int)0x8003001E);

    public const int DB_E_BADACCESSORHANDLE = unchecked((int)0x80040E00);
    public const int DB_E_READONLYACCESSOR = unchecked((int)0x80040E02);
    public const int DB_E_SCHEMAVIOLATION = unchecked((int)0x80040E03);
    public const int DB_E_BADROWHANDLE = unchecked((int)0x80040E04);
    public const int DB_E_OBJECTOPEN = unchecked((int)0x80040E05);
    public const int DB_E_BADCHAPTER = unchecked((int)0x80040E06);
    public const int DB_E_CANTCONVERTVALUE = unchecked((int)0x80040E07);
    public const int DB_E_BADBINDINFO = unchecked((int)0x80040E08);
    public const int DB_E_NOTAREFERENCECOLUMN = unchecked((int)0x80040E0A);
    public const int DB_E_NOCOMMAND = unchecked((int)0x80040E0C);
    public const int DB_E_BADBOOKMARK = unchecked((int)0x80040E0E);
    public const int DB_E_PARAMNOTOPTIONAL = unchecked((int)0x80040E10);
    public const int DB_E_ERRORSINCOMMAND = unchecked((int)0x80040E14);
    public const int DB_E_CANTCANCEL = unchecked((int)0x80040E15);
    public const int DB_E_DIALECTNOTSUPPORTED = unchecked((int)0x80040E16);
    public const int DB_E_NOTFOUND = unchecked((int)0x80040E19);
    public const int DB_E_NEWLYINSERTED = unchecked((int)0x80040E1B);
    public const int DB_E_UNSUPPORTEDCONVERSION = unchecked((int)0x80040E1D);
    public const int DB_E_BADSTARTPOSITION = unchecked((int)0x80040E1E);
    public const int DB_E_NOTREENTRANT = unchecked((int)0x80040E20);
    public const int DB_E_ERRORSOCCURRED = unchecked((int)0x80040E21);
    public const int DB_E_NOAGGREGATION = unchecked((int)0x80040E22);
    public const int DB_E_DELETEDROW = unchecked((int)0x80040E23);
    public const int DB_E_CANTFETCHBACKWARDS = unchecked((int)0x80040E24);
    public const int DB_E_ROWSNOTRELEASED = unchecked((int)0x80040E25);
    public const int DB_E_CANTSCROLLBACKWARDS = unchecked((int)0x80040E29);
    public const int DB_E_INTEGRITYVIOLATION = unchecked((int)0x80040E2F);
    public const int DB_E_BADTYPENAME = unchecked((int)0x80040E30);
    public const int DB_E_NOTABLE = unchecked((int)0x80040E37);
    public const int DB_E_CONCURRENCYVIOLATION = unchecked((int)0x80040E38);
    public const int DB_E_BADTYPE = unchecked((int)0x80040E3D);
    public const int DB_E_BADRECORDNUM = unchecked((int)0x80040E42);
    public const int DB_E_BADACCESSORFLAGS = unchecked((int)0x80040E46);
    public const int DB_E_NOTPREPARED = unchecked((int)0x80040E4A);
    public const int DB_E_BADACCESSORTYPE = unchecked((int)0x80040E4B);
    public const int DB_E_WRITEONLYACCESSOR = unchecked((int)0x80040E4C);
    public const int DB_SEC_E_AUTH_FAILED = unchecked((int)0x80040E4D);
    public const int DB_E_CANCELED = unchecked((int)0x80040E4E);
    public const int DB_E_PARAMUNAVAILABLE = unchecked((int)0x80040E51);
    public const int DB_E_ALREADYINITIALIZED = unchecked((int)0x80040E52);
    public const int DB_E_NOTSUPPORTED = unchecked((int)0x80040E53);
    public const int DB_E_MAXPENDCHANGESEXCEEDED = unchecked((int)0x80040E54);
    public const int DB_E_BADORDINAL = unchecked((int)0x80040E55);
    public const int DB_E_PENDINGCHANGES = unchecked((int)0x80040E56);
    public const int DB_E_BADPARAMETERNAME = unchecked((int)0x80040E5D);

    public const int XACT_E_CANTRETAIN = unchecked((int)0x8004D001);
    public const int XACT_E_COMMITFAILED = unchecked((int)0x8004D002);
    public const int XACT_E_ISOLATIONLEVEL = unchecked((int)0x8004D008);
    public const int XACT_E_NOASYNC = unchecked((int)0x8004D009);
    public const int XACT_E_NOTRANSACTION = unchecked((int)0x8004D00E);
    public const int XACT_E_NOTSUPPORTED = unchecked((int)0x8004D00F);
    public const int XACT_E_XTIONEXISTS = unchecked((int)0x8004D013);
    public const int XACT_E_INDOUBT = unchecked((int)0x8004D016);
    public const int XACT_E_ABORTED = unchecked((int)0x8004D019);

    public const int DB_S_ROWLIMITEXCEEDED = 0x00040EC0;
    public const int DB_S_BOOKMARKSKIPPED = 0x00040EC3;
    public const int DB_S_ENDOFROWSET = 0x00040EC6;
    public const int DB_S_STOPLIMITREACHED = 0x00040ED6;
    public const int DB_S_ERRORSOCCURRED = 0x00040EDA;
}

/// <summary>Standard OLE DB enums and bitmasks (<c>oledb.h</c>).</summary>
internal static class OleDbConstants
{
    public const nuint DB_NULL_HROW = 0;
    public const nuint DB_NULL_HACCESSOR = 0;
    public const nuint DB_NULL_HCHAPTER = 0;
    public const ulong DB_INVALIDCOLUMN = ulong.MaxValue; // _UI64_MAX on _WIN64

    // DBKIND
    public const uint DBKIND_GUID_NAME = 0;
    public const uint DBKIND_GUID_PROPID = 1;
    public const uint DBKIND_NAME = 2;
    public const uint DBKIND_PGUID_NAME = 3;
    public const uint DBKIND_PGUID_PROPID = 4;
    public const uint DBKIND_PROPID = 5;
    public const uint DBKIND_GUID = 6;

    // DBPROPOPTIONS
    public const uint DBPROPOPTIONS_REQUIRED = 0;
    public const uint DBPROPOPTIONS_OPTIONAL = 1;

    // DBPROPSTATUS
    public const uint DBPROPSTATUS_OK = 0;
    public const uint DBPROPSTATUS_NOTSUPPORTED = 1;
    public const uint DBPROPSTATUS_BADVALUE = 2;
    public const uint DBPROPSTATUS_BADOPTION = 3;
    public const uint DBPROPSTATUS_BADCOLUMN = 4;
    public const uint DBPROPSTATUS_NOTALLSETTABLE = 5;
    public const uint DBPROPSTATUS_NOTSETTABLE = 6;
    public const uint DBPROPSTATUS_NOTSET = 7;
    public const uint DBPROPSTATUS_CONFLICTING = 8;
    public const uint DBPROPSTATUS_NOTAVAILABLE = 9;

    // DBPROPFLAGS
    public const uint DBPROPFLAGS_NOTSUPPORTED = 0;
    public const uint DBPROPFLAGS_DATASOURCE = 0x2;
    public const uint DBPROPFLAGS_DATASOURCEINFO = 0x8;
    public const uint DBPROPFLAGS_DBINIT = 0x10;
    public const uint DBPROPFLAGS_ROWSET = 0x40;
    public const uint DBPROPFLAGS_READ = 0x200;
    public const uint DBPROPFLAGS_WRITE = 0x400;
    public const uint DBPROPFLAGS_REQUIRED = 0x800;
    public const uint DBPROPFLAGS_SESSION = 0x1000;

    // DB_MODE_*
    public const int DB_MODE_READ = 0x01;
    public const int DB_MODE_WRITE = 0x02;
    public const int DB_MODE_READWRITE = 0x03;
    public const int DB_MODE_SHARE_DENY_READ = 0x04;
    public const int DB_MODE_SHARE_DENY_WRITE = 0x08;
    public const int DB_MODE_SHARE_EXCLUSIVE = 0x0C;
    public const int DB_MODE_SHARE_DENY_NONE = 0x10;

    // ISOLATIONLEVEL
    public const int ISOLATIONLEVEL_UNSPECIFIED = unchecked((int)0xFFFFFFFF);
    public const int ISOLATIONLEVEL_CHAOS = 0x0010;
    public const int ISOLATIONLEVEL_READUNCOMMITTED = 0x0100;
    public const int ISOLATIONLEVEL_READCOMMITTED = 0x1000; // 4096 (r-oledb-odbc/prop-connection-inventory)
    public const int ISOLATIONLEVEL_REPEATABLEREAD = 0x10000;
    public const int ISOLATIONLEVEL_SERIALIZABLE = 0x100000;

    // XACTTC
    public const uint XACTTC_NONE = 0;
    public const uint XACTTC_SYNC_PHASEONE = 1;
    public const uint XACTTC_SYNC_PHASETWO = 2;
    public const uint XACTTC_SYNC = 2;
    public const uint XACTTC_ASYNC_PHASEONE = 4;
    public const uint XACTTC_ASYNC = 4;

    // DBPROPVAL_UP_*
    public const int DBPROPVAL_UP_CHANGE = 0x1;
    public const int DBPROPVAL_UP_DELETE = 0x2;
    public const int DBPROPVAL_UP_INSERT = 0x4;
    public const int DBPROPVAL_UP_ALL = DBPROPVAL_UP_CHANGE | DBPROPVAL_UP_DELETE | DBPROPVAL_UP_INSERT;

    // DBPENDINGSTATUS
    public const uint DBPENDINGSTATUS_NEW = 0x1;
    public const uint DBPENDINGSTATUS_CHANGED = 0x2;
    public const uint DBPENDINGSTATUS_DELETED = 0x4;
    public const uint DBPENDINGSTATUS_UNCHANGED = 0x8;
    public const uint DBPENDINGSTATUS_INVALIDROW = 0x10;

    // DBPARAMFLAGS
    public const uint DBPARAMFLAGS_ISINPUT = 0x1;
    public const uint DBPARAMFLAGS_ISOUTPUT = 0x2;
    public const uint DBPARAMFLAGS_ISSIGNED = 0x10;
    public const uint DBPARAMFLAGS_ISNULLABLE = 0x40;
    public const uint DBPARAMFLAGS_ISLONG = 0x80;

    // DBCONVERTFLAGS
    public const uint DBCONVERTFLAGS_COLUMN = 0x0;
    public const uint DBCONVERTFLAGS_PARAMETER = 0x1;
    public const uint DBCONVERTFLAGS_ISLONG = 0x2;
    public const uint DBCONVERTFLAGS_ISFIXEDLENGTH = 0x4;
    public const uint DBCONVERTFLAGS_FROMVARIANT = 0x8;

    // STGM storage flags for DBOBJECT
    public const uint STGM_READ = 0x00000000;
    public const uint STGM_WRITE = 0x00000001;
    public const uint STGM_READWRITE = 0x00000002;
    public const uint STGM_SHARE_DENY_NONE = 0x00000040;
    public const uint STGM_SHARE_EXCLUSIVE = 0x00000010;
    public const uint STGM_SUPPORTED_MASK = STGM_READWRITE | STGM_SHARE_DENY_NONE | STGM_SHARE_EXCLUSIVE;

    // DBACCESSORFLAGS
    public const uint DBACCESSOR_INVALID = 0;
    public const uint DBACCESSOR_PASSBYREF = 0x1;
    public const uint DBACCESSOR_ROWDATA = 0x2;
    public const uint DBACCESSOR_PARAMETERDATA = 0x4;
    public const uint DBACCESSOR_OPTIMIZED = 0x8;
    public const uint DBACCESSOR_INHERITED = 0x10;

    // DBPART
    public const uint DBPART_INVALID = 0;
    public const uint DBPART_VALUE = 0x1;
    public const uint DBPART_LENGTH = 0x2;
    public const uint DBPART_STATUS = 0x4;

    // DBMEMOWNER
    public const uint DBMEMOWNER_CLIENTOWNED = 0;
    public const uint DBMEMOWNER_PROVIDEROWNED = 1;

    // DBPARAMIO
    public const uint DBPARAMIO_NOTPARAM = 0;
    public const uint DBPARAMIO_INPUT = 0x1;
    public const uint DBPARAMIO_OUTPUT = 0x2;

    // DBBINDSTATUS
    public const uint DBBINDSTATUS_OK = 0;
    public const uint DBBINDSTATUS_BADORDINAL = 1;
    public const uint DBBINDSTATUS_UNSUPPORTEDCONVERSION = 2;
    public const uint DBBINDSTATUS_BADBINDINFO = 3;
    public const uint DBBINDSTATUS_BADSTORAGEFLAGS = 4;
    public const uint DBBINDSTATUS_NOINTERFACE = 5;
    public const uint DBBINDSTATUS_MULTIPLESTORAGE = 6;

    // DBSTATUS
    public const uint DBSTATUS_S_OK = 0;
    public const uint DBSTATUS_E_BADACCESSOR = 1;
    public const uint DBSTATUS_E_CANTCONVERTVALUE = 2;
    public const uint DBSTATUS_S_ISNULL = 3;
    public const uint DBSTATUS_S_TRUNCATED = 4;
    public const uint DBSTATUS_E_SIGNMISMATCH = 5;
    public const uint DBSTATUS_E_DATAOVERFLOW = 6;
    public const uint DBSTATUS_E_CANTCREATE = 7;
    public const uint DBSTATUS_E_UNAVAILABLE = 8;
    public const uint DBSTATUS_E_PERMISSIONDENIED = 9;
    public const uint DBSTATUS_E_INTEGRITYVIOLATION = 10;
    public const uint DBSTATUS_E_SCHEMAVIOLATION = 11;
    public const uint DBSTATUS_E_BADSTATUS = 12;
    public const uint DBSTATUS_S_DEFAULT = 13;
    public const uint DBSTATUS_S_IGNORE = 15;

    // DBROWSTATUS
    public const uint DBROWSTATUS_S_OK = 0;
    public const uint DBROWSTATUS_E_CANCELED = 4;
    public const uint DBROWSTATUS_E_CANTRELEASE = 6;
    public const uint DBROWSTATUS_E_CONCURRENCYVIOLATION = 7;
    public const uint DBROWSTATUS_E_DELETED = 8;
    public const uint DBROWSTATUS_E_PENDINGINSERT = 9;
    public const uint DBROWSTATUS_E_NEWLYINSERTED = 10;
    public const uint DBROWSTATUS_E_INTEGRITYVIOLATION = 11;
    public const uint DBROWSTATUS_E_INVALID = 12;
    public const uint DBROWSTATUS_E_MAXPENDCHANGESEXCEEDED = 13;
    public const uint DBROWSTATUS_E_OBJECTOPEN = 14;
    public const uint DBROWSTATUS_E_OUTOFMEMORY = 15;
    public const uint DBROWSTATUS_E_PERMISSIONDENIED = 16;
    public const uint DBROWSTATUS_E_LIMITREACHED = 17;
    public const uint DBROWSTATUS_E_SCHEMAVIOLATION = 18;
    public const uint DBROWSTATUS_E_FAIL = 19;

    // DBCOLUMNFLAGS
    public const uint DBCOLUMNFLAGS_ISBOOKMARK = 0x1;
    public const uint DBCOLUMNFLAGS_MAYDEFER = 0x2;
    public const uint DBCOLUMNFLAGS_WRITE = 0x4;
    public const uint DBCOLUMNFLAGS_WRITEUNKNOWN = 0x8;
    public const uint DBCOLUMNFLAGS_ISFIXEDLENGTH = 0x10;
    public const uint DBCOLUMNFLAGS_ISNULLABLE = 0x20;
    public const uint DBCOLUMNFLAGS_MAYBENULL = 0x40;
    public const uint DBCOLUMNFLAGS_ISLONG = 0x80;
    public const uint DBCOLUMNFLAGS_ISROWID = 0x100;

    // DBTYPE
    public const ushort DBTYPE_EMPTY = 0;
    public const ushort DBTYPE_NULL = 1;
    public const ushort DBTYPE_I2 = 2;
    public const ushort DBTYPE_I4 = 3;
    public const ushort DBTYPE_R4 = 4;
    public const ushort DBTYPE_R8 = 5;
    public const ushort DBTYPE_CY = 6;
    public const ushort DBTYPE_DATE = 7;
    public const ushort DBTYPE_BSTR = 8;
    public const ushort DBTYPE_IDISPATCH = 9;
    public const ushort DBTYPE_ERROR = 10;
    public const ushort DBTYPE_BOOL = 11;
    public const ushort DBTYPE_VARIANT = 12;
    public const ushort DBTYPE_IUNKNOWN = 13;
    public const ushort DBTYPE_DECIMAL = 14;
    public const ushort DBTYPE_I1 = 16;
    public const ushort DBTYPE_UI1 = 17;
    public const ushort DBTYPE_UI2 = 18;
    public const ushort DBTYPE_UI4 = 19;
    public const ushort DBTYPE_I8 = 20;
    public const ushort DBTYPE_UI8 = 21;
    public const ushort DBTYPE_GUID = 72;
    public const ushort DBTYPE_BYTES = 128;
    public const ushort DBTYPE_STR = 129;
    public const ushort DBTYPE_WSTR = 130;
    public const ushort DBTYPE_NUMERIC = 131;
    public const ushort DBTYPE_DBDATE = 133;
    public const ushort DBTYPE_DBTIME = 134;
    public const ushort DBTYPE_DBTIMESTAMP = 135;
    public const ushort DBTYPE_VECTOR = 0x1000;
    public const ushort DBTYPE_ARRAY = 0x2000;
    public const ushort DBTYPE_BYREF = 0x4000;
    public const ushort DBTYPE_RESERVED = 0x8000;

    // Standard bookmark bytes (DBBMK)
    public const byte DBBMK_INVALID = 0;
    public const byte DBBMK_FIRST = 1;
    public const byte DBBMK_LAST = 2;

    // DBCOMPARE
    public const uint DBCOMPARE_LT = 0;
    public const uint DBCOMPARE_EQ = 1;
    public const uint DBCOMPARE_GT = 2;
    public const uint DBCOMPARE_NE = 3;
    public const uint DBCOMPARE_NOTCOMPARABLE = 4;
}

/// <summary>Windows x64 <c>DBID</c> (32 bytes, alignment 8; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
internal unsafe struct DbId
{
    [FieldOffset(0)] public Guid Guid;
    [FieldOffset(0)] public Guid* GuidPtr;
    [FieldOffset(16)] public uint Kind;
    [FieldOffset(24)] public char* Name;
    [FieldOffset(24)] public uint PropId;

    public static DbId FromName(char* name)
    {
        DbId id = default;
        id.Kind = OleDbConstants.DBKIND_NAME;
        id.Name = name;
        return id;
    }

    public readonly bool HasValidGuidForDefaultSet() => Kind switch
    {
        OleDbConstants.DBKIND_NAME or OleDbConstants.DBKIND_PROPID => true,
        OleDbConstants.DBKIND_GUID_NAME or OleDbConstants.DBKIND_GUID_PROPID => Guid == Guid.Empty,
        OleDbConstants.DBKIND_PGUID_NAME or OleDbConstants.DBKIND_PGUID_PROPID => GuidPtr is not null && *GuidPtr == Guid.Empty,
        _ => false,
    };

    public readonly string? TryReadName() => Kind switch
    {
        OleDbConstants.DBKIND_NAME when Name is not null => Marshal.PtrToStringUni((nint)Name),
        OleDbConstants.DBKIND_GUID_NAME when Name is not null && Guid == Guid.Empty => Marshal.PtrToStringUni((nint)Name),
        OleDbConstants.DBKIND_PGUID_NAME when Name is not null && GuidPtr is not null && *GuidPtr == Guid.Empty => Marshal.PtrToStringUni((nint)Name),
        _ => null,
    };
}

/// <summary>Windows x64 <c>DBPROP</c> (72 bytes, alignment 8; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DbProp
{
    public uint PropertyId;
    public uint Options;
    public uint Status;
    public DbId ColId;
    public NativeVariant Value;
}

/// <summary>Windows x64 <c>DBPROPSET</c> (32 bytes, alignment 8; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbPropSet
{
    public DbProp* Properties;
    public uint PropertyCount;
    public Guid PropertySetGuid;
}

/// <summary>Windows x64 <c>DBPROPIDSET</c> (32 bytes, alignment 8; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbPropIdSet
{
    public uint* PropertyIds;
    public uint PropertyIdCount;
    public Guid PropertySetGuid;
}

/// <summary>Windows x64 <c>DBPROPINFO</c> (48 bytes, alignment 8; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbPropInfo
{
    public char* Description;
    public uint PropertyId;
    public uint Flags;
    public ushort VarType;
    public NativeVariant Values;
}

/// <summary>Windows x64 <c>DBPROPINFOSET</c> (32 bytes, alignment 8; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbPropInfoSet
{
    public DbPropInfo* PropertyInfos;
    public uint PropertyInfoCount;
    public Guid PropertySetGuid;
}

/// <summary>Windows x64 <c>DBOBJECT</c> (20 bytes, alignment 4; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DbObject
{
    public uint Flags;
    public Guid Iid;
}

/// <summary>Windows x64 <c>DBBINDEXT</c> (16 bytes, alignment 8; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbBindExt
{
    public byte* Extension;
    public ulong ExtensionLength;
}

/// <summary>Windows x64 <c>DBBINDING</c> (88 bytes, alignment 8; <c>oledb.h</c> lines 1142–1159).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbBinding
{
    public ulong Ordinal;
    public ulong ObValue;
    public ulong ObLength;
    public ulong ObStatus;
    public nint TypeInfo;
    public DbObject* Object;
    public DbBindExt* BindExt;
    public uint Part;
    public uint MemOwner;
    public uint ParamIO;
    public ulong MaxLen;
    public uint Flags;
    public ushort Type;
    public byte Precision;
    public byte Scale;
}

/// <summary>Windows x64 <c>DBCOLUMNINFO</c> (80 bytes, alignment 8; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbColumnInfo
{
    public char* Name;
    public nint TypeInfo;
    public ulong Ordinal;
    public uint Flags;
    public ulong ColumnSize;
    public ushort Type;
    public byte Precision;
    public byte Scale;
    public DbId ColumnId;
}

/// <summary>Windows x64 <c>DB_NUMERIC</c> (19 bytes, pack 1; <c>oledb.h</c>). Note: <see cref="Sign"/> is 1 for non-negative and 0 for negative.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct DbNumeric
{
    public byte Precision;
    public byte Scale;
    public byte Sign;
    public fixed byte Val[16];
}

/// <summary>Windows x64 <c>DBDATE</c> (6 bytes; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct DbDate
{
    public short Year;
    public ushort Month;
    public ushort Day;
}

/// <summary>Windows x64 <c>DBTIME</c> (6 bytes; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct DbTime
{
    public ushort Hour;
    public ushort Minute;
    public ushort Second;
}

/// <summary>Windows x64 <c>DBTIMESTAMP</c> (16 bytes; <c>oledb.h</c>).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct DbTimeStamp
{
    public short Year;
    public ushort Month;
    public ushort Day;
    public ushort Hour;
    public ushort Minute;
    public ushort Second;
    public uint Fraction;
}

/// <summary>Windows x64 <c>DBPARAMS</c> (24 bytes, alignment 8; <c>oledb.h</c> line 2383).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbParams
{
    public byte* Data;
    public ulong ParamSets;
    public nuint Accessor;
}

/// <summary>Windows x64 <c>DBPARAMBINDINFO</c> (32 bytes, alignment 8; <c>oledb.h</c> line 7569).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbParamBindInfo
{
    public char* DataSourceType;
    public char* Name;
    public ulong ParamSize;
    public uint Flags;
    public byte Precision;
    public byte Scale;
}

/// <summary>Windows x64 <c>DBPARAMINFO</c> (48 bytes, alignment 8; <c>oledb.h</c> line 2410).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct DbParamInfo
{
    public uint Flags;
    public ulong Ordinal;
    public char* Name;
    public nint TypeInfo;
    public ulong ParamSize;
    public ushort Type;
    public byte Precision;
    public byte Scale;
}

/// <summary>Windows x64 <c>ERRORINFO</c> (44 bytes, alignment 4; <c>oledb.h</c> line 11671).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct OleDbErrorInfoRecord
{
    public int HrError;
    public uint Minor;
    public Guid Clsid;
    public Guid Iid;
    public int DispId;
}

/// <summary>Windows x64 <c>XACTTRANSINFO</c> (40 bytes, alignment 4; <c>transact.h</c> line 178).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct XactTransInfo
{
    public Guid Uow;
    public int IsoLevel;
    public uint IsoFlags;
    public uint GrfTcSupported;
    public uint GrfRmSupported;
    public uint GrfTcSupportedRetaining;
    public uint GrfRmSupportedRetaining;
}

/// <summary>Windows x64 <c>DISPPARAMS</c> (24 bytes, alignment 8; <c>oaidl.h</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct OleDbDispParams
{
    public NativeVariant* Args;
    public int* NamedArgDispIds;
    public uint ArgCount;
    public uint NamedArgCount;
}

/// <summary>COM task memory allocator (<c>ole32.dll</c> <c>CoTaskMemAlloc</c> / <c>CoTaskMemFree</c>) required by OLE DB out-arrays.</summary>
internal static unsafe partial class OleDbTaskMem
{
    [LibraryImport("ole32.dll")]
    public static partial void* CoTaskMemAlloc(nuint cb);

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(void* pv);

    [LibraryImport("kernel32.dll")]
    public static partial int WideCharToMultiByte(
        uint codePage,
        uint dwFlags,
        char* lpWideCharStr,
        int cchWideChar,
        byte* lpMultiByteStr,
        int cbMultiByte,
        byte* lpDefaultChar,
        int* lpUsedDefaultChar);

    [LibraryImport("kernel32.dll")]
    public static partial int MultiByteToWideChar(
        uint codePage,
        uint dwFlags,
        byte* lpMultiByteStr,
        int cbMultiByte,
        char* lpWideCharStr,
        int cchWideChar);

    /// <summary>
    /// Releases any Automation resource owned by a <see cref="NativeVariant"/> cell through centralized
    /// <c>CalcDb.Values</c> allocators (<c>Bstrs</c> / <c>OwnedVariant</c>, honoring <c>docs/work/oleaut32-usage.md</c>
    /// so <c>oleaut32.dll</c> is never P/Invoked outside <c>CalcDb.Values.OleAut</c>).
    /// </summary>
    public static void ClearVariant(NativeVariant* cell)
    {
        if (cell is null)
        {
            return;
        }
        VarType vt = (VarType)cell->Vt;
        nint ptr = cell->Pointer;
        if (vt == VarType.Bstr && ptr != 0)
        {
            Bstrs.Free(ptr);
        }
        else if ((vt & VarType.Array) != 0 && ptr != 0)
        {
            VarType elem = vt & VarType.TypeMask;
            using OwnedVariant owned = OwnedVariant.TakeArray(ptr, elem);
        }
        else if (vt is VarType.Unknown or VarType.Dispatch && ptr != 0)
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)ptr)[2])(ptr);
        }
        *cell = default;
    }

    public static T* AllocZeroed<T>(nuint count) where T : unmanaged
    {
        if (count == 0)
        {
            return null;
        }
        nuint bytes = checked(count * (nuint)sizeof(T));
        void* p = CoTaskMemAlloc(bytes);
        if (p is null)
        {
            return null;
        }
        NativeMemory.Clear(p, bytes);
        return (T*)p;
    }

    public static void FreePropSets(uint count, DbPropSet* sets)
    {
        if (sets is null)
        {
            return;
        }
        for (uint i = 0; i < count; i++)
        {
            DbProp* props = sets[i].Properties;
            if (props is not null)
            {
                for (uint j = 0; j < sets[i].PropertyCount; j++)
                {
                    ClearVariant(&props[j].Value);
                }
                CoTaskMemFree(props);
            }
        }
        CoTaskMemFree(sets);
    }

    public static void FreePropInfoSets(uint count, DbPropInfoSet* sets, char* descBuffer)
    {
        if (sets is not null)
        {
            for (uint i = 0; i < count; i++)
            {
                DbPropInfo* infos = sets[i].PropertyInfos;
                if (infos is not null)
                {
                    for (uint j = 0; j < sets[i].PropertyInfoCount; j++)
                    {
                        ClearVariant(&infos[j].Values);
                    }
                    CoTaskMemFree(infos);
                }
            }
            CoTaskMemFree(sets);
        }
        if (descBuffer is not null)
        {
            CoTaskMemFree(descBuffer);
        }
    }
}
