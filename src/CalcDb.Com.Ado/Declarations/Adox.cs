// Captured ADOX companion library declarations (ADOX {00000600-0000-0010-8000-00AA006D2EA4} 6.0):
// evidence/r-oledb-odbc/act-describe-companion-libraries/r-oledb-odbc.act-describe-companion-libraries.e074bad337.a1.json
using System.Runtime.InteropServices;

namespace CalcDb.Com.Declarations;

#pragma warning disable CA1707, IDE1006
internal static unsafe partial class AdoxTypes
{
    public static readonly InterfaceDecl Catalog = new("_Catalog", new Guid("00000603-0000-0010-8000-00AA006D2EA4"), 144, "IDispatch", 0x10C0, 0x11C0,
    [
        new(0, "Tables", (InvokeKind)2, 56, "PTR USERDEFINED Tables", []),
        new(1, "ActiveConnection", (InvokeKind)2, 64, "VT_VARIANT", []),
        new(1, "ActiveConnection", (InvokeKind)4, 72, "VT_VOID", [new("", "VT_VARIANT", 0x1)]),
        new(1, "ActiveConnection", (InvokeKind)8, 80, "VT_VOID", [new("", "VT_DISPATCH", 0x1)]),
        new(2, "Procedures", (InvokeKind)2, 88, "PTR USERDEFINED Procedures", []),
        new(3, "Views", (InvokeKind)2, 96, "PTR USERDEFINED Views", []),
        new(4, "Groups", (InvokeKind)2, 104, "PTR USERDEFINED Groups", []),
        new(5, "Users", (InvokeKind)2, 112, "PTR USERDEFINED Users", []),
        new(6, "Create", (InvokeKind)1, 120, "VT_VARIANT", [new("ConnectString", "VT_BSTR", 0x1)]),
        new(7, "GetObjectOwner", (InvokeKind)1, 128, "VT_BSTR", [new("ObjectName", "VT_BSTR", 0x1), new("ObjectType", "USERDEFINED ObjectTypeEnum", 0x1), new("ObjectTypeId", "VT_VARIANT", 0x11)]),
        new(8, "SetObjectOwner", (InvokeKind)1, 136, "VT_VOID", [new("ObjectName", "VT_BSTR", 0x1), new("ObjectType", "USERDEFINED ObjectTypeEnum", 0x1), new("UserName", "VT_BSTR", 0x1), new("ObjectTypeId", "VT_VARIANT", 0x11)]),
    ],
    [
        new(0, "Tables", (InvokeKind)2, 56, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Tables", 0xA)]),
        new(1, "ActiveConnection", (InvokeKind)2, 64, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_VARIANT", 0xA)]),
        new(1, "ActiveConnection", (InvokeKind)4, 72, 0x0, "VT_HRESULT", [new("pVal", "VT_VARIANT", 0x1)]),
        new(1, "ActiveConnection", (InvokeKind)8, 80, 0x0, "VT_HRESULT", [new("pVal", "VT_DISPATCH", 0x1)]),
        new(2, "Procedures", (InvokeKind)2, 88, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Procedures", 0xA)]),
        new(3, "Views", (InvokeKind)2, 96, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Views", 0xA)]),
        new(4, "Groups", (InvokeKind)2, 104, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Groups", 0xA)]),
        new(5, "Users", (InvokeKind)2, 112, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Users", 0xA)]),
        new(6, "Create", (InvokeKind)1, 120, 0x0, "VT_HRESULT", [new("ConnectString", "VT_BSTR", 0x1), new("Connection", "PTR VT_VARIANT", 0xA)]),
        new(7, "GetObjectOwner", (InvokeKind)1, 128, 0x0, "VT_HRESULT", [new("ObjectName", "VT_BSTR", 0x1), new("ObjectType", "USERDEFINED ObjectTypeEnum", 0x1), new("ObjectTypeId", "VT_VARIANT", 0x11), new("OwnerName", "PTR VT_BSTR", 0xA)]),
        new(8, "SetObjectOwner", (InvokeKind)1, 136, 0x0, "VT_HRESULT", [new("ObjectName", "VT_BSTR", 0x1), new("ObjectType", "USERDEFINED ObjectTypeEnum", 0x1), new("UserName", "VT_BSTR", 0x1), new("ObjectTypeId", "VT_VARIANT", 0x11)]),
    ], &Fill_Catalog);

    public static readonly InterfaceDecl Views = new("Views", new Guid("00000614-0000-0010-8000-00AA006D2EA4"), 104, "IDispatch", 0x10C0, 0x11C0,
    [
        new(1610743808, "Count", (InvokeKind)2, 56, "VT_I4", []),
        new(-4, "_NewEnum", (InvokeKind)1, 64, "VT_UNKNOWN", []),
        new(1610743810, "Refresh", (InvokeKind)1, 72, "VT_VOID", []),
        new(0, "Item", (InvokeKind)2, 80, "PTR USERDEFINED View", [new("Item", "VT_VARIANT", 0x1)]),
        new(1610809345, "Append", (InvokeKind)1, 88, "VT_VOID", [new("Name", "VT_BSTR", 0x1), new("Command", "VT_DISPATCH", 0x1)]),
        new(1610809346, "Delete", (InvokeKind)1, 96, "VT_VOID", [new("Item", "VT_VARIANT", 0x1)]),
    ],
    [
        new(1610743808, "Count", (InvokeKind)2, 56, 0x0, "VT_HRESULT", [new("c", "PTR VT_I4", 0xA)]),
        new(-4, "_NewEnum", (InvokeKind)1, 64, 0x1, "VT_HRESULT", [new("ppvObject", "PTR VT_UNKNOWN", 0xA)]),
        new(1610743810, "Refresh", (InvokeKind)1, 72, 0x0, "VT_HRESULT", []),
        new(0, "Item", (InvokeKind)2, 80, 0x0, "VT_HRESULT", [new("Item", "VT_VARIANT", 0x1), new("ppvObject", "PTR PTR USERDEFINED View", 0xA)]),
        new(1610809345, "Append", (InvokeKind)1, 88, 0x0, "VT_HRESULT", [new("Name", "VT_BSTR", 0x1), new("Command", "VT_DISPATCH", 0x1)]),
        new(1610809346, "Delete", (InvokeKind)1, 96, 0x0, "VT_HRESULT", [new("Item", "VT_VARIANT", 0x1)]),
    ], &Fill_Views);

    public static readonly InterfaceDecl View = new("View", new Guid("00000613-0000-0010-8000-00AA006D2EA4"), 104, "IDispatch", 0x10C0, 0x11C0,
    [
        new(0, "Command", (InvokeKind)2, 56, "VT_VARIANT", []),
        new(0, "Command", (InvokeKind)4, 64, "VT_VOID", [new("", "VT_VARIANT", 0x1)]),
        new(0, "Command", (InvokeKind)8, 72, "VT_VOID", [new("", "VT_DISPATCH", 0x1)]),
        new(1, "Name", (InvokeKind)2, 80, "VT_BSTR", []),
        new(2, "DateCreated", (InvokeKind)2, 88, "VT_VARIANT", []),
        new(3, "DateModified", (InvokeKind)2, 96, "VT_VARIANT", []),
    ],
    [
        new(0, "Command", (InvokeKind)2, 56, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_VARIANT", 0xA)]),
        new(0, "Command", (InvokeKind)4, 64, 0x0, "VT_HRESULT", [new("pVal", "VT_VARIANT", 0x1)]),
        new(0, "Command", (InvokeKind)8, 72, 0x0, "VT_HRESULT", [new("pVal", "VT_DISPATCH", 0x1)]),
        new(1, "Name", (InvokeKind)2, 80, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_BSTR", 0xA)]),
        new(2, "DateCreated", (InvokeKind)2, 88, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_VARIANT", 0xA)]),
        new(3, "DateModified", (InvokeKind)2, 96, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_VARIANT", 0xA)]),
    ], &Fill_View);

    public static readonly InterfaceDecl Tables = new("Tables", new Guid("00000611-0000-0010-8000-00AA006D2EA4"), 104, "IDispatch", 0x10C0, 0x11C0,
    [
        new(1610743808, "Count", (InvokeKind)2, 56, "VT_I4", []),
        new(-4, "_NewEnum", (InvokeKind)1, 64, "VT_UNKNOWN", []),
        new(1610743810, "Refresh", (InvokeKind)1, 72, "VT_VOID", []),
        new(0, "Item", (InvokeKind)2, 80, "PTR USERDEFINED Table", [new("Item", "VT_VARIANT", 0x1)]),
        new(1610809345, "Append", (InvokeKind)1, 88, "VT_VOID", [new("Item", "VT_VARIANT", 0x1)]),
        new(1610809346, "Delete", (InvokeKind)1, 96, "VT_VOID", [new("Item", "VT_VARIANT", 0x1)]),
    ],
    [
        new(1610743808, "Count", (InvokeKind)2, 56, 0x0, "VT_HRESULT", [new("c", "PTR VT_I4", 0xA)]),
        new(-4, "_NewEnum", (InvokeKind)1, 64, 0x1, "VT_HRESULT", [new("ppvObject", "PTR VT_UNKNOWN", 0xA)]),
        new(1610743810, "Refresh", (InvokeKind)1, 72, 0x0, "VT_HRESULT", []),
        new(0, "Item", (InvokeKind)2, 80, 0x0, "VT_HRESULT", [new("Item", "VT_VARIANT", 0x1), new("ppvObject", "PTR PTR USERDEFINED Table", 0xA)]),
        new(1610809345, "Append", (InvokeKind)1, 88, 0x0, "VT_HRESULT", [new("Item", "VT_VARIANT", 0x1)]),
        new(1610809346, "Delete", (InvokeKind)1, 96, 0x0, "VT_HRESULT", [new("Item", "VT_VARIANT", 0x1)]),
    ], &Fill_Tables);

    public static readonly InterfaceDecl Table = new("_Table", new Guid("00000610-0000-0010-8000-00AA006D2EA4"), 152, "IDispatch", 0x10C0, 0x11C0,
    [
        new(0, "Columns", (InvokeKind)2, 56, "PTR USERDEFINED Columns", []),
        new(1, "Name", (InvokeKind)2, 64, "VT_BSTR", []),
        new(1, "Name", (InvokeKind)4, 72, "VT_VOID", [new("", "VT_BSTR", 0x1)]),
        new(2, "Type", (InvokeKind)2, 80, "VT_BSTR", []),
        new(3, "Indexes", (InvokeKind)2, 88, "PTR USERDEFINED Indexes", []),
        new(4, "Keys", (InvokeKind)2, 96, "PTR USERDEFINED Keys", []),
        new(5, "Properties", (InvokeKind)2, 104, "PTR USERDEFINED Properties", []),
        new(6, "DateCreated", (InvokeKind)2, 112, "VT_VARIANT", []),
        new(7, "DateModified", (InvokeKind)2, 120, "VT_VARIANT", []),
        new(8, "ParentCatalog", (InvokeKind)2, 128, "PTR USERDEFINED _Catalog", []),
        new(8, "ParentCatalog", (InvokeKind)4, 136, "VT_VOID", [new("", "PTR USERDEFINED _Catalog", 0x1)]),
        new(8, "ParentCatalog", (InvokeKind)8, 144, "VT_VOID", [new("", "PTR USERDEFINED _Catalog", 0x1)]),
    ],
    [
        new(0, "Columns", (InvokeKind)2, 56, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Columns", 0xA)]),
        new(1, "Name", (InvokeKind)2, 64, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_BSTR", 0xA)]),
        new(1, "Name", (InvokeKind)4, 72, 0x0, "VT_HRESULT", [new("pVal", "VT_BSTR", 0x1)]),
        new(2, "Type", (InvokeKind)2, 80, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_BSTR", 0xA)]),
        new(3, "Indexes", (InvokeKind)2, 88, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Indexes", 0xA)]),
        new(4, "Keys", (InvokeKind)2, 96, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Keys", 0xA)]),
        new(5, "Properties", (InvokeKind)2, 104, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Properties", 0xA)]),
        new(6, "DateCreated", (InvokeKind)2, 112, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_VARIANT", 0xA)]),
        new(7, "DateModified", (InvokeKind)2, 120, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_VARIANT", 0xA)]),
        new(8, "ParentCatalog", (InvokeKind)2, 128, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED _Catalog", 0xA)]),
        new(8, "ParentCatalog", (InvokeKind)4, 136, 0x0, "VT_HRESULT", [new("ppvObject", "PTR USERDEFINED _Catalog", 0x1)]),
        new(8, "ParentCatalog", (InvokeKind)8, 144, 0x0, "VT_HRESULT", [new("ppvObject", "PTR USERDEFINED _Catalog", 0x1)]),
    ], &Fill_Table);

    public static readonly InterfaceDecl Columns = new("Columns", new Guid("0000061D-0000-0010-8000-00AA006D2EA4"), 104, "IDispatch", 0x10C0, 0x11C0,
    [
        new(1610743808, "Count", (InvokeKind)2, 56, "VT_I4", []),
        new(-4, "_NewEnum", (InvokeKind)1, 64, "VT_UNKNOWN", []),
        new(1610743810, "Refresh", (InvokeKind)1, 72, "VT_VOID", []),
        new(0, "Item", (InvokeKind)2, 80, "PTR USERDEFINED Column", [new("Item", "VT_VARIANT", 0x1)]),
        new(1610809345, "Append", (InvokeKind)1, 88, "VT_VOID", [new("Item", "VT_VARIANT", 0x1), new("Type", "USERDEFINED DataTypeEnum", 0x31, new(3, 202L, null, null)), new("DefinedSize", "VT_I4", 0x31, new(3, 0L, null, null))]),
        new(1610809346, "Delete", (InvokeKind)1, 96, "VT_VOID", [new("Item", "VT_VARIANT", 0x1)]),
    ],
    [
        new(1610743808, "Count", (InvokeKind)2, 56, 0x0, "VT_HRESULT", [new("c", "PTR VT_I4", 0xA)]),
        new(-4, "_NewEnum", (InvokeKind)1, 64, 0x1, "VT_HRESULT", [new("ppvObject", "PTR VT_UNKNOWN", 0xA)]),
        new(1610743810, "Refresh", (InvokeKind)1, 72, 0x0, "VT_HRESULT", []),
        new(0, "Item", (InvokeKind)2, 80, 0x0, "VT_HRESULT", [new("Item", "VT_VARIANT", 0x1), new("ppvObject", "PTR PTR USERDEFINED Column", 0xA)]),
        new(1610809345, "Append", (InvokeKind)1, 88, 0x0, "VT_HRESULT", [new("Item", "VT_VARIANT", 0x1), new("Type", "USERDEFINED DataTypeEnum", 0x31, new(3, 202L, null, null)), new("DefinedSize", "VT_I4", 0x31, new(3, 0L, null, null))]),
        new(1610809346, "Delete", (InvokeKind)1, 96, 0x0, "VT_HRESULT", [new("Item", "VT_VARIANT", 0x1)]),
    ], &Fill_Columns);

    public static readonly InterfaceDecl Column = new("_Column", new Guid("0000061C-0000-0010-8000-00AA006D2EA4"), 216, "IDispatch", 0x10C0, 0x11C0,
    [
        new(0, "Name", (InvokeKind)2, 56, "VT_BSTR", []),
        new(0, "Name", (InvokeKind)4, 64, "VT_VOID", [new("", "VT_BSTR", 0x1)]),
        new(1, "Attributes", (InvokeKind)2, 72, "USERDEFINED ColumnAttributesEnum", []),
        new(1, "Attributes", (InvokeKind)4, 80, "VT_VOID", [new("", "USERDEFINED ColumnAttributesEnum", 0x1)]),
        new(3, "DefinedSize", (InvokeKind)2, 88, "VT_I4", []),
        new(3, "DefinedSize", (InvokeKind)4, 96, "VT_VOID", [new("", "VT_I4", 0x1)]),
        new(4, "NumericScale", (InvokeKind)2, 104, "VT_UI1", []),
        new(4, "NumericScale", (InvokeKind)4, 112, "VT_VOID", [new("", "VT_UI1", 0x1)]),
        new(5, "Precision", (InvokeKind)2, 120, "VT_I4", []),
        new(5, "Precision", (InvokeKind)4, 128, "VT_VOID", [new("", "VT_I4", 0x1)]),
        new(6, "RelatedColumn", (InvokeKind)2, 136, "VT_BSTR", []),
        new(6, "RelatedColumn", (InvokeKind)4, 144, "VT_VOID", [new("", "VT_BSTR", 0x1)]),
        new(7, "SortOrder", (InvokeKind)2, 152, "USERDEFINED SortOrderEnum", []),
        new(7, "SortOrder", (InvokeKind)4, 160, "VT_VOID", [new("", "USERDEFINED SortOrderEnum", 0x1)]),
        new(8, "Type", (InvokeKind)2, 168, "USERDEFINED DataTypeEnum", []),
        new(8, "Type", (InvokeKind)4, 176, "VT_VOID", [new("", "USERDEFINED DataTypeEnum", 0x1)]),
        new(9, "Properties", (InvokeKind)2, 184, "PTR USERDEFINED Properties", []),
        new(10, "ParentCatalog", (InvokeKind)2, 192, "PTR USERDEFINED _Catalog", []),
        new(10, "ParentCatalog", (InvokeKind)4, 200, "VT_VOID", [new("", "PTR USERDEFINED _Catalog", 0x1)]),
        new(10, "ParentCatalog", (InvokeKind)8, 208, "VT_VOID", [new("", "PTR USERDEFINED _Catalog", 0x1)]),
    ],
    [
        new(0, "Name", (InvokeKind)2, 56, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_BSTR", 0xA)]),
        new(0, "Name", (InvokeKind)4, 64, 0x0, "VT_HRESULT", [new("pVal", "VT_BSTR", 0x1)]),
        new(1, "Attributes", (InvokeKind)2, 72, 0x0, "VT_HRESULT", [new("pVal", "PTR USERDEFINED ColumnAttributesEnum", 0xA)]),
        new(1, "Attributes", (InvokeKind)4, 80, 0x0, "VT_HRESULT", [new("pVal", "USERDEFINED ColumnAttributesEnum", 0x1)]),
        new(3, "DefinedSize", (InvokeKind)2, 88, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_I4", 0xA)]),
        new(3, "DefinedSize", (InvokeKind)4, 96, 0x0, "VT_HRESULT", [new("pVal", "VT_I4", 0x1)]),
        new(4, "NumericScale", (InvokeKind)2, 104, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_UI1", 0xA)]),
        new(4, "NumericScale", (InvokeKind)4, 112, 0x0, "VT_HRESULT", [new("pVal", "VT_UI1", 0x1)]),
        new(5, "Precision", (InvokeKind)2, 120, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_I4", 0xA)]),
        new(5, "Precision", (InvokeKind)4, 128, 0x0, "VT_HRESULT", [new("pVal", "VT_I4", 0x1)]),
        new(6, "RelatedColumn", (InvokeKind)2, 136, 0x0, "VT_HRESULT", [new("pVal", "PTR VT_BSTR", 0xA)]),
        new(6, "RelatedColumn", (InvokeKind)4, 144, 0x0, "VT_HRESULT", [new("pVal", "VT_BSTR", 0x1)]),
        new(7, "SortOrder", (InvokeKind)2, 152, 0x0, "VT_HRESULT", [new("pVal", "PTR USERDEFINED SortOrderEnum", 0xA)]),
        new(7, "SortOrder", (InvokeKind)4, 160, 0x0, "VT_HRESULT", [new("pVal", "USERDEFINED SortOrderEnum", 0x1)]),
        new(8, "Type", (InvokeKind)2, 168, 0x0, "VT_HRESULT", [new("pVal", "PTR USERDEFINED DataTypeEnum", 0xA)]),
        new(8, "Type", (InvokeKind)4, 176, 0x0, "VT_HRESULT", [new("pVal", "USERDEFINED DataTypeEnum", 0x1)]),
        new(9, "Properties", (InvokeKind)2, 184, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED Properties", 0xA)]),
        new(10, "ParentCatalog", (InvokeKind)2, 192, 0x0, "VT_HRESULT", [new("ppvObject", "PTR PTR USERDEFINED _Catalog", 0xA)]),
        new(10, "ParentCatalog", (InvokeKind)4, 200, 0x0, "VT_HRESULT", [new("ppvObject", "PTR USERDEFINED _Catalog", 0x1)]),
        new(10, "ParentCatalog", (InvokeKind)8, 208, 0x0, "VT_HRESULT", [new("ppvObject", "PTR USERDEFINED _Catalog", 0x1)]),
    ], &Fill_Column);

    public static readonly EnumDecl DataTypeEnumDecl = new("DataTypeEnum", new Guid("0000051F-0000-0010-8000-00AA006D2EA4"), [("adEmpty", 1073741824, 0, 0x0), ("adInteger", 1073741827, 3, 0x0), ("adGUID", 1073741844, 72, 0x0), ("adVarWChar", 1073741854, 202, 0x0)]);

    public static readonly EnumDecl ColumnAttributesEnumDecl = new("ColumnAttributesEnum", Guid.Empty, [("adColFixed", 1073741824, 1, 0x0), ("adColNullable", 1073741825, 2, 0x0)]);

    public static readonly EnumDecl SortOrderEnumDecl = new("SortOrderEnum", Guid.Empty, [("adSortAscending", 1073741824, 1, 0x0), ("adSortDescending", 1073741825, 2, 0x0)]);

    public static readonly EnumDecl ObjectTypeEnumDecl = new("ObjectTypeEnum", Guid.Empty, [("adPermObjProviderSpecific", 1073741824, -1, 0x0), ("adPermObjTable", 1073741825, 1, 0x0), ("adPermObjColumn", 1073741826, 2, 0x0), ("adPermObjDatabase", 1073741827, 3, 0x0), ("adPermObjProcedure", 1073741828, 4, 0x0), ("adPermObjView", 1073741829, 5, 0x0)]);

    public static readonly CoclassDecl CatalogClass = new("Catalog", new Guid("00000602-0000-0010-8000-00AA006D2EA4"), 0x2, [("_Catalog", 1)]);

    public static readonly CoclassDecl TableClass = new("Table", new Guid("00000609-0000-0010-8000-00AA006D2EA4"), 0x2, [("_Table", 1)]);

    public static readonly CoclassDecl ColumnClass = new("Column", new Guid("0000061B-0000-0010-8000-00AA006D2EA4"), 0x2, [("_Column", 1)]);

    public static readonly LibraryDecl Library = new("ADOX", new Guid("00000600-0000-0010-8000-00AA006D2EA4"), 6, 0, 0,
        new(3, 8, "Microsoft ADO Ext. 6.0 for DDL and Security", ["_Catalog", "Tables", "Views", "View", "_Table", "Columns", "_Column", "Catalog", "Table", "Column", "DataTypeEnum", "ColumnAttributesEnum", "SortOrderEnum", "ObjectTypeEnum"], []),
        [Catalog, Tables, Views, View, Table, Columns, Column],
        [DataTypeEnumDecl, ColumnAttributesEnumDecl, SortOrderEnumDecl, ObjectTypeEnumDecl],
        [CatalogClass, TableClass, ColumnClass]);

    private static void Fill_Catalog(nint* table)
    {
        table[7] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Catalog_7;
        table[8] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Catalog_8;
        table[9] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Catalog_9;
        table[10] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Catalog_10;
        table[11] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Catalog_11;
        table[12] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Catalog_12;
        table[13] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Catalog_13;
        table[14] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Catalog_14;
        table[15] = (nint)(delegate* unmanaged<nint, nint, nint, int>)&U_Catalog_15;
        table[16] = (nint)(delegate* unmanaged<nint, nint, int, nint, nint, int>)&U_Catalog_16;
        table[17] = (nint)(delegate* unmanaged<nint, nint, int, nint, nint, int>)&U_Catalog_17;
    }

    [UnmanagedCallersOnly]
    private static int U_Catalog_7(nint self, nint r) => Com.TypedCall.Run(self, Catalog, 7, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Catalog_8(nint self, nint r) => Com.TypedCall.Run(self, Catalog, 8, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Catalog_9(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Catalog, 9, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Catalog_10(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Catalog, 10, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Catalog_11(nint self, nint r) => Com.TypedCall.Run(self, Catalog, 11, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Catalog_12(nint self, nint r) => Com.TypedCall.Run(self, Catalog, 12, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Catalog_13(nint self, nint r) => Com.TypedCall.Run(self, Catalog, 13, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Catalog_14(nint self, nint r) => Com.TypedCall.Run(self, Catalog, 14, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Catalog_15(nint self, nint a0, nint r)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Catalog, 15, raw, 1, r);
    }

    [UnmanagedCallersOnly]
    private static int U_Catalog_16(nint self, nint a0, int a1, nint a2, nint r)
    {
        ulong* raw = stackalloc ulong[3]; raw[0] = (ulong)a0; raw[1] = (ulong)(uint)a1; raw[2] = (ulong)a2; return Com.TypedCall.Run(self, Catalog, 16, raw, 3, r);
    }

    [UnmanagedCallersOnly]
    private static int U_Catalog_17(nint self, nint a0, int a1, nint a2, nint a3)
    {
        ulong* raw = stackalloc ulong[4]; raw[0] = (ulong)a0; raw[1] = (ulong)(uint)a1; raw[2] = (ulong)a2; raw[3] = (ulong)a3; return Com.TypedCall.Run(self, Catalog, 17, raw, 4, 0);
    }

    private static void Fill_Tables(nint* table)
    {
        table[7] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Tables_7;
        table[8] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Tables_8;
        table[9] = (nint)(delegate* unmanaged<nint, int>)&U_Tables_9;
        table[10] = (nint)(delegate* unmanaged<nint, nint, nint, int>)&U_Tables_10;
        table[11] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Tables_11;
        table[12] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Tables_12;
    }

    [UnmanagedCallersOnly]
    private static int U_Tables_7(nint self, nint r) => Com.TypedCall.Run(self, Tables, 7, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Tables_8(nint self, nint r) => Com.TypedCall.Run(self, Tables, 8, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Tables_9(nint self) => Com.TypedCall.Run(self, Tables, 9, null, 0, 0);

    [UnmanagedCallersOnly]
    private static int U_Tables_10(nint self, nint a0, nint r)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Tables, 10, raw, 1, r);
    }

    [UnmanagedCallersOnly]
    private static int U_Tables_11(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Tables, 11, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Tables_12(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Tables, 12, raw, 1, 0);
    }

    private static void Fill_Table(nint* table)
    {
        table[7] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_7;
        table[8] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_8;
        table[9] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_9;
        table[10] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_10;
        table[11] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_11;
        table[12] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_12;
        table[13] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_13;
        table[14] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_14;
        table[15] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_15;
        table[16] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_16;
        table[17] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_17;
        table[18] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Table_18;
    }

    [UnmanagedCallersOnly]
    private static int U_Table_7(nint self, nint r) => Com.TypedCall.Run(self, Table, 7, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Table_8(nint self, nint r) => Com.TypedCall.Run(self, Table, 8, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Table_9(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Table, 9, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Table_10(nint self, nint r) => Com.TypedCall.Run(self, Table, 10, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Table_11(nint self, nint r) => Com.TypedCall.Run(self, Table, 11, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Table_12(nint self, nint r) => Com.TypedCall.Run(self, Table, 12, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Table_13(nint self, nint r) => Com.TypedCall.Run(self, Table, 13, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Table_14(nint self, nint r) => Com.TypedCall.Run(self, Table, 14, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Table_15(nint self, nint r) => Com.TypedCall.Run(self, Table, 15, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Table_16(nint self, nint r) => Com.TypedCall.Run(self, Table, 16, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Table_17(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Table, 17, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Table_18(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Table, 18, raw, 1, 0);
    }

    private static void Fill_Columns(nint* table)
    {
        table[7] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Columns_7;
        table[8] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Columns_8;
        table[9] = (nint)(delegate* unmanaged<nint, int>)&U_Columns_9;
        table[10] = (nint)(delegate* unmanaged<nint, nint, nint, int>)&U_Columns_10;
        table[11] = (nint)(delegate* unmanaged<nint, nint, int, int, int>)&U_Columns_11;
        table[12] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Columns_12;
    }

    [UnmanagedCallersOnly]
    private static int U_Columns_7(nint self, nint r) => Com.TypedCall.Run(self, Columns, 7, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Columns_8(nint self, nint r) => Com.TypedCall.Run(self, Columns, 8, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Columns_9(nint self) => Com.TypedCall.Run(self, Columns, 9, null, 0, 0);

    [UnmanagedCallersOnly]
    private static int U_Columns_10(nint self, nint a0, nint r)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Columns, 10, raw, 1, r);
    }

    [UnmanagedCallersOnly]
    private static int U_Columns_11(nint self, nint a0, int a1, int a2)
    {
        ulong* raw = stackalloc ulong[3]; raw[0] = (ulong)a0; raw[1] = (ulong)(uint)a1; raw[2] = (ulong)(uint)a2; return Com.TypedCall.Run(self, Columns, 11, raw, 3, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Columns_12(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Columns, 12, raw, 1, 0);
    }

    private static void Fill_Column(nint* table)
    {
        table[7] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_7;
        table[8] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_8;
        table[9] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_9;
        table[10] = (nint)(delegate* unmanaged<nint, int, int>)&U_Column_10;
        table[11] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_11;
        table[12] = (nint)(delegate* unmanaged<nint, int, int>)&U_Column_12;
        table[13] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_13;
        table[14] = (nint)(delegate* unmanaged<nint, byte, int>)&U_Column_14;
        table[15] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_15;
        table[16] = (nint)(delegate* unmanaged<nint, int, int>)&U_Column_16;
        table[17] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_17;
        table[18] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_18;
        table[19] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_19;
        table[20] = (nint)(delegate* unmanaged<nint, int, int>)&U_Column_20;
        table[21] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_21;
        table[22] = (nint)(delegate* unmanaged<nint, int, int>)&U_Column_22;
        table[23] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_23;
        table[24] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_24;
        table[25] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_25;
        table[26] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Column_26;
    }

    [UnmanagedCallersOnly]
    private static int U_Column_7(nint self, nint r) => Com.TypedCall.Run(self, Column, 7, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_8(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Column, 8, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Column_9(nint self, nint r) => Com.TypedCall.Run(self, Column, 9, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_10(nint self, int a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)(uint)a0; return Com.TypedCall.Run(self, Column, 10, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Column_11(nint self, nint r) => Com.TypedCall.Run(self, Column, 11, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_12(nint self, int a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)(uint)a0; return Com.TypedCall.Run(self, Column, 12, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Column_13(nint self, nint r) => Com.TypedCall.Run(self, Column, 13, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_14(nint self, byte a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = a0; return Com.TypedCall.Run(self, Column, 14, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Column_15(nint self, nint r) => Com.TypedCall.Run(self, Column, 15, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_16(nint self, int a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)(uint)a0; return Com.TypedCall.Run(self, Column, 16, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Column_17(nint self, nint r) => Com.TypedCall.Run(self, Column, 17, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_18(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Column, 18, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Column_19(nint self, nint r) => Com.TypedCall.Run(self, Column, 19, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_20(nint self, int a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)(uint)a0; return Com.TypedCall.Run(self, Column, 20, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Column_21(nint self, nint r) => Com.TypedCall.Run(self, Column, 21, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_22(nint self, int a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)(uint)a0; return Com.TypedCall.Run(self, Column, 22, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Column_23(nint self, nint r) => Com.TypedCall.Run(self, Column, 23, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_24(nint self, nint r) => Com.TypedCall.Run(self, Column, 24, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Column_25(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Column, 25, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Column_26(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Column, 26, raw, 1, 0);
    }

    private static void Fill_Views(nint* table)
    {
        table[7] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Views_7;
        table[8] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Views_8;
        table[9] = (nint)(delegate* unmanaged<nint, int>)&U_Views_9;
        table[10] = (nint)(delegate* unmanaged<nint, nint, nint, int>)&U_Views_10;
        table[11] = (nint)(delegate* unmanaged<nint, nint, nint, int>)&U_Views_11;
        table[12] = (nint)(delegate* unmanaged<nint, nint, int>)&U_Views_12;
    }

    [UnmanagedCallersOnly]
    private static int U_Views_7(nint self, nint r) => Com.TypedCall.Run(self, Views, 7, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Views_8(nint self, nint r) => Com.TypedCall.Run(self, Views, 8, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_Views_9(nint self) => Com.TypedCall.Run(self, Views, 9, null, 0, 0);

    [UnmanagedCallersOnly]
    private static int U_Views_10(nint self, nint a0, nint r)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Views, 10, raw, 1, r);
    }

    [UnmanagedCallersOnly]
    private static int U_Views_11(nint self, nint a0, nint a1)
    {
        ulong* raw = stackalloc ulong[2]; raw[0] = (ulong)a0; raw[1] = (ulong)a1; return Com.TypedCall.Run(self, Views, 11, raw, 2, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_Views_12(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, Views, 12, raw, 1, 0);
    }

    private static void Fill_View(nint* table)
    {
        table[7] = (nint)(delegate* unmanaged<nint, nint, int>)&U_View_7;
        table[8] = (nint)(delegate* unmanaged<nint, nint, int>)&U_View_8;
        table[9] = (nint)(delegate* unmanaged<nint, nint, int>)&U_View_9;
        table[10] = (nint)(delegate* unmanaged<nint, nint, int>)&U_View_10;
        table[11] = (nint)(delegate* unmanaged<nint, nint, int>)&U_View_11;
        table[12] = (nint)(delegate* unmanaged<nint, nint, int>)&U_View_12;
    }

    [UnmanagedCallersOnly]
    private static int U_View_7(nint self, nint r) => Com.TypedCall.Run(self, View, 7, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_View_8(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, View, 8, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_View_9(nint self, nint a0)
    {
        ulong* raw = stackalloc ulong[1]; raw[0] = (ulong)a0; return Com.TypedCall.Run(self, View, 9, raw, 1, 0);
    }

    [UnmanagedCallersOnly]
    private static int U_View_10(nint self, nint r) => Com.TypedCall.Run(self, View, 10, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_View_11(nint self, nint r) => Com.TypedCall.Run(self, View, 11, null, 0, r);

    [UnmanagedCallersOnly]
    private static int U_View_12(nint self, nint r) => Com.TypedCall.Run(self, View, 12, null, 0, r);
}
