using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Portable;

namespace CalcDb.Isam.Portable;

/// <summary>
/// Real DAO 12.0 identities, DISPIDs, constants, and immutable <see cref="PortableTypeLibrary"/> factory for
/// <c>W-08/portable-caller</c> (<c>69q3</c>; <c>FND-TYPE</c>, <c>WASM-ABI</c>, <c>T-INT-42/43</c>, <c>T-PLAT-01/02</c>).
/// Every GUID, CLSID, DISPID, and parameter name matches the captured ACE DAO 12.0 type library
/// (<c>evidence/r-dao-1-err-1/manifest-library</c>, library <c>DAO {4AC9E1DA-5BAD-4AC7-86E3-24F4CDCECA28} 12.0</c>).
/// </summary>
public static class PortableDaoTypeCatalog
{
    public const string DaoCompatProgId = "DAO.DBEngine.120";
    public const string CalcDbOwnProgId = "CalcDb.DBEngine.120";

    /// <summary>DAO 12.0 type library GUID (<c>r-dao-1-err-1/manifest-library</c>).</summary>
    public static readonly Guid LibraryId = new("4AC9E1DA-5BAD-4AC7-86E3-24F4CDCECA28");

    /// <summary>Coclass CLSIDs from <c>r-dao-1-err-1/manifest-library</c>.</summary>
    public static readonly Guid ClsidDbEngine = new("CD7791B9-43FD-42C5-AE42-8DD2811F0419");
    public static readonly Guid ClsidCalcDbEngine = new("7B634B9E-7C91-4B2C-A6CE-1D44C2A6C120");
    public static readonly Guid ClsidPrivDbEngine = new("6F3DD387-5AF2-492B-BDE2-30FF2F451241");

    /// <summary>Interface IIDs from <c>r-dao-1-err-1/manifest-library</c>.</summary>
    public static readonly Guid IidDao = new("0000000A-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidCollection = new("000000A0-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidDynaCollection = new("000000A2-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidDbEngine = new("00000021-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidDatabase = new("00000071-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidTableDefs = new("0000004B-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidTableDef = new("00000049-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidFields = new("00000053-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidField = new("00000051-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidIndexes = new("0000005B-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidIndex = new("00000059-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidRecordset = new("00000031-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidErrors = new("00000025-0000-0010-8000-00AA006D2EA4");
    public static readonly Guid IidError = new("00000023-0000-0010-8000-00AA006D2EA4");

    /// <summary>Portable browser runtime lifecycle outgoing event interface IID (<c>FND-EVENT</c>, <c>T-INT-45</c>).</summary>
    public static readonly Guid IidPortableRuntimeEvents = new("D94A2210-18C4-4F92-8B1E-08A000000001");

    // DAO RecordsetTypeEnum constants (r-dao-1-err-1/manifest-library).
    public const short DbOpenTable = 1;
    public const short DbOpenDynaset = 2;
    public const short DbOpenSnapshot = 4;
    public const short DbOpenForwardOnly = 8;

    // Collection base DISPIDs (r-dao-1-err-1/manifest-library).
    public const int DispIdCollectionCount = 1610743808;
    public const int DispIdCollectionNewEnum = PortableHResults.DISPID_NEWENUM; // -4
    public const int DispIdCollectionRefresh = 1610743810;
    public const int DispIdDynaAppend = 1610809344;
    public const int DispIdDynaDelete = 1610809345;
    public const int DispIdItem = PortableHResults.DISPID_VALUE; // 0

    // _DBEngine DISPIDs.
    public const int DispIdDbEngineVersion = 1610809344;
    public const int DispIdDbEngineErrors = 1610809352;
    public const int DispIdDbEngineOpenDatabase = 1610809358;
    public const int DispIdDbEngineCreateDatabase = 1610809359;
    public const int DispIdDbEngineCompactDatabase = 1610809354;

    // Database DISPIDs.
    public const int DispIdDatabaseCollatingOrder = 1610809344;
    public const int DispIdDatabaseConnect = 1610809345;
    public const int DispIdDatabaseName = 1610809346;
    public const int DispIdDatabaseTransactions = 1610809349;
    public const int DispIdDatabaseUpdatable = 1610809350;
    public const int DispIdDatabaseVersion = 1610809351;
    public const int DispIdDatabaseTableDefs = PortableHResults.DISPID_VALUE; // 0
    public const int DispIdDatabaseClose = 1610809358;
    public const int DispIdDatabaseExecute = 1610809359;
    public const int DispIdDatabaseOpenRecordset = 1610809383;

    // _TableDef DISPIDs.
    public const int DispIdTableDefAttributes = 1610809344;
    public const int DispIdTableDefConnect = 1610809346;
    public const int DispIdTableDefName = 1610809350;
    public const int DispIdTableDefSourceTableName = 1610809352;
    public const int DispIdTableDefUpdatable = 1610809354;
    public const int DispIdTableDefRecordCount = 1610809359;
    public const int DispIdTableDefFields = PortableHResults.DISPID_VALUE; // 0
    public const int DispIdTableDefIndexes = 1610809361;
    public const int DispIdTableDefOpenRecordset = 1610809362;

    // _Field DISPIDs.
    public const int DispIdFieldCollatingOrder = 1610809344;
    public const int DispIdFieldType = 1610809345;
    public const int DispIdFieldName = 1610809347;
    public const int DispIdFieldSize = 1610809349;
    public const int DispIdFieldSourceField = 1610809351;
    public const int DispIdFieldSourceTable = 1610809352;
    public const int DispIdFieldValue = PortableHResults.DISPID_VALUE; // 0
    public const int DispIdFieldAttributes = 1610809355;
    public const int DispIdFieldOrdinalPosition = 1610809357;
    public const int DispIdFieldRequired = 1610809367;
    public const int DispIdFieldAllowZeroLength = 1610809369;
    public const int DispIdFieldDataUpdatable = 1610809371;
    public const int DispIdFieldCollectionIndex = 1610809378;
    public const int DispIdFieldFieldSize = 1610809381;

    // _Index DISPIDs.
    public const int DispIdIndexName = 1610809344;
    public const int DispIdIndexForeign = 1610809346;
    public const int DispIdIndexUnique = 1610809347;
    public const int DispIdIndexClustered = 1610809349;
    public const int DispIdIndexRequired = 1610809351;
    public const int DispIdIndexIgnoreNulls = 1610809353;
    public const int DispIdIndexPrimary = 1610809355;
    public const int DispIdIndexDistinctCount = 1610809357;
    public const int DispIdIndexFields = 1610809358;

    // Recordset DISPIDs.
    public const int DispIdRecordsetBof = 101;
    public const int DispIdRecordsetBookmark = 102;
    public const int DispIdRecordsetBookmarkable = 103;
    public const int DispIdRecordsetEof = 105;
    public const int DispIdRecordsetIndex = 107;
    public const int DispIdRecordsetName = 111;
    public const int DispIdRecordsetNoMatch = 112;
    public const int DispIdRecordsetType = 115;
    public const int DispIdRecordsetRecordCount = 116;
    public const int DispIdRecordsetUpdatable = 117;
    public const int DispIdRecordsetPercentPosition = 123;
    public const int DispIdRecordsetAbsolutePosition = 124;
    public const int DispIdRecordsetEditMode = 125;
    public const int DispIdRecordsetFields = PortableHResults.DISPID_VALUE; // 0
    public const int DispIdRecordsetIndexes = 130;
    public const int DispIdRecordsetAddNew = 132;
    public const int DispIdRecordsetClose = 133;
    public const int DispIdRecordsetDelete = 135;
    public const int DispIdRecordsetEdit = 136;
    public const int DispIdRecordsetMoveFirst = 141;
    public const int DispIdRecordsetMoveNext = 143;
    public const int DispIdRecordsetMovePrevious = 144;
    public const int DispIdRecordsetSeek = 145;
    public const int DispIdRecordsetClone = 147;
    public const int DispIdRecordsetMove = 149;
    public const int DispIdRecordsetUpdate = 168;
    public const int DispIdRecordsetMoveLast = 169;
    public const int DispIdRecordsetCollect = -8;

    // Error DISPIDs.
    public const int DispIdErrorNumber = 1610743808;
    public const int DispIdErrorSource = 1610743809;
    public const int DispIdErrorDescription = PortableHResults.DISPID_VALUE; // 0
    public const int DispIdErrorHelpFile = 1610743811;
    public const int DispIdErrorHelpContext = 1610743812;

    // Real ACE DAO 12.0 vtable slots (byte offset / 8 on x64 from r-dao-1-err-1/manifest-library / Dao.g.cs):
    // _Field::get_Value = offset 136 (slot 17), _Field::get_Attributes = offset 152 (slot 19, II-14 §1 slot 19 witness).
    public const int VtableSlotFieldValueGet = 17;
    public const int VtableSlotFieldAttributesGet = 19;
    public const int VtableSlotDbEngineOpenDatabase = 22;
    public const int VtableSlotDatabaseOpenRecordset = 47;
    public const int VtableSlotRecordsetMoveNext = 59;
    public const int VtableSlotRecordsetSeek = 61;

    /// <summary>
    /// Builds the immutable DAO 12.0 <see cref="PortableTypeLibrary"/> for <paramref name="target"/> (validated against
    /// <see cref="TargetDeclarations.Wasm32Ilp32"/> by default).
    /// </summary>
    public static PortableServiceResult<PortableTypeLibrary> CreateLibrary(TargetDeclaration? target = null)
    {
        TargetDeclaration effective = target ?? TargetDeclarations.Wasm32Ilp32;
        PortableTypeDescriptor[] types =
        [
            BuildDaoBase(),
            BuildCollectionBase(),
            BuildDynaCollectionBase(),
            BuildDbEngineInterface(),
            BuildDbEngineCoclass(),
            BuildDatabaseInterface(),
            BuildTableDefsInterface(),
            BuildTableDefInterface(),
            BuildFieldsInterface(),
            BuildFieldInterface(),
            BuildIndexesInterface(),
            BuildIndexInterface(),
            BuildRecordsetInterface(),
            BuildErrorsInterface(),
            BuildErrorInterface(),
        ];

        return PortableTypeLibrary.Create(
            LibraryId,
            "DAO",
            TargetDeclarations.Wasm32Ilp32,
            effective,
            types);
    }

    private static PortableTypeDescriptor BuildDaoBase() => new()
    {
        TypeId = IidDao,
        Name = "_DAO",
        Kind = PortableTypeKind.Interface,
        Members = [],
    };

    private static PortableTypeDescriptor BuildCollectionBase() => new()
    {
        TypeId = IidCollection,
        Name = "_Collection",
        Kind = PortableTypeKind.Interface,
        Members =
        [
            PropGet(DispIdCollectionCount, "Count", VarType.I2, vtableSlot: 7),
            Method(DispIdCollectionNewEnum, "_NewEnum", VarType.Unknown, vtableSlot: 8),
            Method(DispIdCollectionRefresh, "Refresh", VarType.Empty, vtableSlot: 9),
        ],
    };

    private static PortableTypeDescriptor BuildDynaCollectionBase() => new()
    {
        TypeId = IidDynaCollection,
        Name = "_DynaCollection",
        Kind = PortableTypeKind.Interface,
        BaseTypeId = IidCollection,
        Members =
        [
            Method(DispIdDynaAppend, "Append", VarType.Empty, vtableSlot: 10, Param("Object", 0, VarType.Variant)),
            Method(DispIdDynaDelete, "Delete", VarType.Empty, vtableSlot: 11, Param("Name", 0, VarType.Bstr)),
        ],
    };

    private static PortableTypeDescriptor BuildDbEngineInterface() => new()
    {
        TypeId = IidDbEngine,
        Name = "_DBEngine",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidDao,
        Members =
        [
            PropGet(DispIdDbEngineVersion, "Version", VarType.Bstr, vtableSlot: 8),
            PropGet(DispIdDbEngineErrors, "Errors", VarType.Dispatch, vtableSlot: 16),
            Method(
                DispIdDbEngineOpenDatabase,
                "OpenDatabase",
                VarType.Dispatch,
                vtableSlot: VtableSlotDbEngineOpenDatabase,
                Param("Name", 0, VarType.Bstr),
                OptionalParam("Options", 1, VarType.Variant),
                OptionalParam("ReadOnly", 2, VarType.Variant),
                OptionalParam("Connect", 3, VarType.Variant)),
            Method(
                DispIdDbEngineCreateDatabase,
                "CreateDatabase",
                VarType.Dispatch,
                vtableSlot: 23,
                Param("Name", 0, VarType.Bstr),
                Param("Locale", 1, VarType.Bstr),
                OptionalParam("Option", 2, VarType.Variant)),
            Method(
                DispIdDbEngineCompactDatabase,
                "CompactDatabase",
                VarType.Empty,
                vtableSlot: 18,
                Param("SrcName", 0, VarType.Bstr),
                Param("DstName", 1, VarType.Bstr),
                OptionalParam("DstLocale", 2, VarType.Variant),
                OptionalParam("Options", 3, VarType.Variant),
                OptionalParam("SrcLocale", 4, VarType.Variant)),
        ],
    };

    private static PortableTypeDescriptor BuildDbEngineCoclass() => new()
    {
        TypeId = ClsidDbEngine,
        Name = "DBEngine",
        Kind = PortableTypeKind.Coclass,
        DefaultInterfaceId = IidDbEngine,
    };

    private static PortableTypeDescriptor BuildDatabaseInterface() => new()
    {
        TypeId = IidDatabase,
        Name = "Database",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidDao,
        Members =
        [
            PropGet(DispIdDatabaseCollatingOrder, "CollatingOrder", VarType.I4, vtableSlot: 8),
            PropGet(DispIdDatabaseConnect, "Connect", VarType.Bstr, vtableSlot: 9),
            PropGet(DispIdDatabaseName, "Name", VarType.Bstr, vtableSlot: 10),
            PropGet(DispIdDatabaseTransactions, "Transactions", VarType.Bool, vtableSlot: 13),
            PropGet(DispIdDatabaseUpdatable, "Updatable", VarType.Bool, vtableSlot: 14),
            PropGet(DispIdDatabaseVersion, "Version", VarType.Bstr, vtableSlot: 15),
            PropGet(DispIdDatabaseTableDefs, "TableDefs", VarType.Dispatch, vtableSlot: 17),
            Method(DispIdDatabaseClose, "Close", VarType.Empty, vtableSlot: 22),
            Method(
                DispIdDatabaseExecute,
                "Execute",
                VarType.Empty,
                vtableSlot: 23,
                Param("Query", 0, VarType.Bstr),
                OptionalParam("Options", 1, VarType.Variant)),
            Method(
                DispIdDatabaseOpenRecordset,
                "OpenRecordset",
                VarType.Dispatch,
                vtableSlot: VtableSlotDatabaseOpenRecordset,
                Param("Name", 0, VarType.Bstr),
                OptionalParam("Type", 1, VarType.Variant),
                OptionalParam("Options", 2, VarType.Variant),
                OptionalParam("LockEdit", 3, VarType.Variant)),
        ],
    };

    private static PortableTypeDescriptor BuildTableDefsInterface() => new()
    {
        TypeId = IidTableDefs,
        Name = "TableDefs",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidDynaCollection,
        Members =
        [
            IndexedPropGet(DispIdItem, "Item", VarType.Dispatch, vtableSlot: 12, Param("Item", 0, VarType.Variant)),
        ],
    };

    private static PortableTypeDescriptor BuildTableDefInterface() => new()
    {
        TypeId = IidTableDef,
        Name = "_TableDef",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidDao,
        Members =
        [
            PropGet(DispIdTableDefAttributes, "Attributes", VarType.I4, vtableSlot: 8),
            PropGet(DispIdTableDefConnect, "Connect", VarType.Bstr, vtableSlot: 10),
            PropGet(DispIdTableDefName, "Name", VarType.Bstr, vtableSlot: 14),
            PropGet(DispIdTableDefSourceTableName, "SourceTableName", VarType.Bstr, vtableSlot: 16),
            PropGet(DispIdTableDefUpdatable, "Updatable", VarType.Bool, vtableSlot: 18),
            PropGet(DispIdTableDefRecordCount, "RecordCount", VarType.I4, vtableSlot: 23),
            PropGet(DispIdTableDefFields, "Fields", VarType.Dispatch, vtableSlot: 24),
            PropGet(DispIdTableDefIndexes, "Indexes", VarType.Dispatch, vtableSlot: 25),
            Method(
                DispIdTableDefOpenRecordset,
                "OpenRecordset",
                VarType.Dispatch,
                vtableSlot: 26,
                OptionalParam("Type", 0, VarType.Variant),
                OptionalParam("Options", 1, VarType.Variant)),
        ],
    };

    private static PortableTypeDescriptor BuildFieldsInterface() => new()
    {
        TypeId = IidFields,
        Name = "Fields",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidDynaCollection,
        Members =
        [
            IndexedPropGet(DispIdItem, "Item", VarType.Dispatch, vtableSlot: 12, Param("Item", 0, VarType.Variant)),
        ],
    };

    private static PortableTypeDescriptor BuildFieldInterface() => new()
    {
        TypeId = IidField,
        Name = "_Field",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidDao,
        Members =
        [
            PropGet(DispIdFieldCollatingOrder, "CollatingOrder", VarType.I4, vtableSlot: 8),
            PropGet(DispIdFieldType, "Type", VarType.I2, vtableSlot: 9),
            PropGet(DispIdFieldName, "Name", VarType.Bstr, vtableSlot: 11),
            PropGet(DispIdFieldSize, "Size", VarType.I4, vtableSlot: 13),
            PropGet(DispIdFieldSourceField, "SourceField", VarType.Bstr, vtableSlot: 15),
            PropGet(DispIdFieldSourceTable, "SourceTable", VarType.Bstr, vtableSlot: 16),
            // Exact ACE DAO 12.0 _Field slots (Dao.g.cs: Value get=17, put=18, Attributes=19, OrdinalPosition=21).
            PropGet(DispIdFieldValue, "Value", VarType.Variant, vtableSlot: VtableSlotFieldValueGet),
            PropPut(DispIdFieldValue, "Value", vtableSlot: 18, Param("rhs", 0, VarType.Variant)),
            PropGet(DispIdFieldAttributes, "Attributes", VarType.I4, vtableSlot: VtableSlotFieldAttributesGet),
            PropGet(DispIdFieldOrdinalPosition, "OrdinalPosition", VarType.I2, vtableSlot: 21),
            PropGet(DispIdFieldRequired, "Required", VarType.Bool, vtableSlot: 31),
            PropGet(DispIdFieldAllowZeroLength, "AllowZeroLength", VarType.Bool, vtableSlot: 33),
            PropGet(DispIdFieldDataUpdatable, "DataUpdatable", VarType.Bool, vtableSlot: 35),
            PropGet(DispIdFieldCollectionIndex, "CollectionIndex", VarType.I2, vtableSlot: 42),
            PropGet(DispIdFieldFieldSize, "FieldSize", VarType.I4, vtableSlot: 45),
        ],
    };

    private static PortableTypeDescriptor BuildIndexesInterface() => new()
    {
        TypeId = IidIndexes,
        Name = "Indexes",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidDynaCollection,
        Members =
        [
            IndexedPropGet(DispIdItem, "Item", VarType.Dispatch, vtableSlot: 12, Param("Item", 0, VarType.Variant)),
        ],
    };

    private static PortableTypeDescriptor BuildIndexInterface() => new()
    {
        TypeId = IidIndex,
        Name = "_Index",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidDao,
        Members =
        [
            PropGet(DispIdIndexName, "Name", VarType.Bstr, vtableSlot: 8),
            PropGet(DispIdIndexForeign, "Foreign", VarType.Bool, vtableSlot: 10),
            PropGet(DispIdIndexUnique, "Unique", VarType.Bool, vtableSlot: 11),
            PropGet(DispIdIndexClustered, "Clustered", VarType.Bool, vtableSlot: 13),
            PropGet(DispIdIndexRequired, "Required", VarType.Bool, vtableSlot: 15),
            PropGet(DispIdIndexIgnoreNulls, "IgnoreNulls", VarType.Bool, vtableSlot: 17),
            PropGet(DispIdIndexPrimary, "Primary", VarType.Bool, vtableSlot: 19),
            PropGet(DispIdIndexDistinctCount, "DistinctCount", VarType.I4, vtableSlot: 21),
            PropGet(DispIdIndexFields, "Fields", VarType.Dispatch, vtableSlot: 22),
        ],
    };

    private static PortableTypeDescriptor BuildRecordsetInterface() => new()
    {
        TypeId = IidRecordset,
        Name = "Recordset",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidDao,
        Members =
        [
            PropGet(DispIdRecordsetBof, "BOF", VarType.Bool, vtableSlot: 8),
            PropGet(DispIdRecordsetBookmark, "Bookmark", VarType.Array | VarType.UI1, vtableSlot: 9),
            PropPut(DispIdRecordsetBookmark, "Bookmark", vtableSlot: 10, Param("rhs", 0, VarType.Variant)),
            PropGet(DispIdRecordsetBookmarkable, "Bookmarkable", VarType.Bool, vtableSlot: 11),
            PropGet(DispIdRecordsetEof, "EOF", VarType.Bool, vtableSlot: 13),
            PropGet(DispIdRecordsetIndex, "Index", VarType.Bstr, vtableSlot: 16),
            PropPut(DispIdRecordsetIndex, "Index", vtableSlot: 17, Param("rhs", 0, VarType.Bstr)),
            PropGet(DispIdRecordsetName, "Name", VarType.Bstr, vtableSlot: 22),
            PropGet(DispIdRecordsetNoMatch, "NoMatch", VarType.Bool, vtableSlot: 23),
            PropGet(DispIdRecordsetType, "Type", VarType.I2, vtableSlot: 27),
            PropGet(DispIdRecordsetRecordCount, "RecordCount", VarType.I4, vtableSlot: 28),
            PropGet(DispIdRecordsetUpdatable, "Updatable", VarType.Bool, vtableSlot: 29),
            PropGet(DispIdRecordsetPercentPosition, "PercentPosition", VarType.R4, vtableSlot: 37),
            PropPut(DispIdRecordsetPercentPosition, "PercentPosition", vtableSlot: 38, Param("rhs", 0, VarType.R4)),
            PropGet(DispIdRecordsetAbsolutePosition, "AbsolutePosition", VarType.I4, vtableSlot: 39),
            PropPut(DispIdRecordsetAbsolutePosition, "AbsolutePosition", vtableSlot: 40, Param("rhs", 0, VarType.I4)),
            PropGet(DispIdRecordsetEditMode, "EditMode", VarType.I2, vtableSlot: 41),
            PropGet(DispIdRecordsetFields, "Fields", VarType.Dispatch, vtableSlot: 45),
            PropGet(DispIdRecordsetIndexes, "Indexes", VarType.Dispatch, vtableSlot: 46),
            Method(DispIdRecordsetAddNew, "AddNew", VarType.Empty, vtableSlot: 48),
            Method(DispIdRecordsetClose, "Close", VarType.Empty, vtableSlot: 49),
            Method(DispIdRecordsetDelete, "Delete", VarType.Empty, vtableSlot: 51),
            Method(DispIdRecordsetEdit, "Edit", VarType.Empty, vtableSlot: 52),
            Method(DispIdRecordsetMoveFirst, "MoveFirst", VarType.Empty, vtableSlot: 57),
            Method(DispIdRecordsetMoveNext, "MoveNext", VarType.Empty, vtableSlot: VtableSlotRecordsetMoveNext),
            Method(DispIdRecordsetMovePrevious, "MovePrevious", VarType.Empty, vtableSlot: 60),
            Method(
                DispIdRecordsetSeek,
                "Seek",
                VarType.Empty,
                vtableSlot: VtableSlotRecordsetSeek,
                Param("Comparison", 0, VarType.Bstr),
                Param("Key1", 1, VarType.Variant),
                OptionalParam("Key2", 2, VarType.Variant),
                OptionalParam("Key3", 3, VarType.Variant),
                OptionalParam("Key4", 4, VarType.Variant),
                OptionalParam("Key5", 5, VarType.Variant),
                OptionalParam("Key6", 6, VarType.Variant),
                OptionalParam("Key7", 7, VarType.Variant),
                OptionalParam("Key8", 8, VarType.Variant),
                OptionalParam("Key9", 9, VarType.Variant),
                OptionalParam("Key10", 10, VarType.Variant),
                OptionalParam("Key11", 11, VarType.Variant),
                OptionalParam("Key12", 12, VarType.Variant),
                OptionalParam("Key13", 13, VarType.Variant)),
            Method(DispIdRecordsetClone, "Clone", VarType.Dispatch, vtableSlot: 63),
            Method(
                DispIdRecordsetMove,
                "Move",
                VarType.Empty,
                vtableSlot: 65,
                Param("Rows", 0, VarType.I4),
                OptionalParam("StartBookmark", 1, VarType.Variant)),
            Method(
                DispIdRecordsetUpdate,
                "Update",
                VarType.Empty,
                vtableSlot: 89,
                OptionalParamWithDefault("UpdateType", 0, VarType.I4, static () => OwnedVariant.FromInt32(1)),
                OptionalParamWithDefault("Force", 1, VarType.Bool, static () => OwnedVariant.FromBoolean(false))),
            Method(
                DispIdRecordsetMoveLast,
                "MoveLast",
                VarType.Empty,
                vtableSlot: 90,
                OptionalParamWithDefault("Options", 0, VarType.I4, static () => OwnedVariant.FromInt32(0))),
            IndexedPropGet(DispIdRecordsetCollect, "Collect", VarType.Variant, vtableSlot: 73, Param("Item", 0, VarType.Variant)),
        ],
    };

    private static PortableTypeDescriptor BuildErrorsInterface() => new()
    {
        TypeId = IidErrors,
        Name = "Errors",
        Kind = PortableTypeKind.Dispatch,
        BaseTypeId = IidCollection,
        Members =
        [
            IndexedPropGet(DispIdItem, "Item", VarType.Dispatch, vtableSlot: 10, Param("Item", 0, VarType.Variant)),
        ],
    };

    private static PortableTypeDescriptor BuildErrorInterface() => new()
    {
        TypeId = IidError,
        Name = "Error",
        Kind = PortableTypeKind.Dispatch,
        Members =
        [
            PropGet(DispIdErrorNumber, "Number", VarType.I4, vtableSlot: 7),
            PropGet(DispIdErrorSource, "Source", VarType.Bstr, vtableSlot: 8),
            PropGet(DispIdErrorDescription, "Description", VarType.Bstr, vtableSlot: 9),
            PropGet(DispIdErrorHelpFile, "HelpFile", VarType.Bstr, vtableSlot: 10),
            PropGet(DispIdErrorHelpContext, "HelpContext", VarType.I4, vtableSlot: 11),
        ],
    };

    private static PortableMemberDescriptor PropGet(int dispId, string name, VarType returnType, int? vtableSlot) => new()
    {
        DispId = dispId,
        Name = name,
        InvokeKind = PortableInvokeKind.PropertyGet,
        ReturnType = returnType,
        VtableSlot = vtableSlot,
    };

    private static PortableMemberDescriptor IndexedPropGet(int dispId, string name, VarType returnType, int? vtableSlot, params PortableParameterDescriptor[] parameters) => new()
    {
        DispId = dispId,
        Name = name,
        InvokeKind = PortableInvokeKind.PropertyGet,
        ReturnType = returnType,
        VtableSlot = vtableSlot,
        Parameters = parameters,
    };

    private static PortableMemberDescriptor PropPut(int dispId, string name, int? vtableSlot, params PortableParameterDescriptor[] parameters) => new()
    {
        DispId = dispId,
        Name = name,
        InvokeKind = PortableInvokeKind.PropertyPut,
        ReturnType = VarType.Empty,
        VtableSlot = vtableSlot,
        Parameters = parameters,
    };

    private static PortableMemberDescriptor Method(int dispId, string name, VarType returnType, int? vtableSlot, params PortableParameterDescriptor[] parameters) => new()
    {
        DispId = dispId,
        Name = name,
        InvokeKind = PortableInvokeKind.Method,
        ReturnType = returnType,
        VtableSlot = vtableSlot,
        Parameters = parameters,
    };

    private static PortableParameterDescriptor Param(string name, int ordinal, VarType declaredType) => new()
    {
        Name = name,
        Ordinal = ordinal,
        DeclaredType = declaredType,
        Flags = PortableParameterAttributes.In,
    };

    private static PortableParameterDescriptor OptionalParam(string name, int ordinal, VarType declaredType) => new()
    {
        Name = name,
        Ordinal = ordinal,
        DeclaredType = declaredType,
        Flags = PortableParameterAttributes.In | PortableParameterAttributes.Optional,
    };

    private static PortableParameterDescriptor OptionalParamWithDefault(
        string name,
        int ordinal,
        VarType declaredType,
        Func<OwnedVariant> defaultFactory) => new()
    {
        Name = name,
        Ordinal = ordinal,
        DeclaredType = declaredType,
        Flags = PortableParameterAttributes.In | PortableParameterAttributes.Optional | PortableParameterAttributes.HasDefault,
        DefaultValueFactory = defaultFactory,
    };
}
