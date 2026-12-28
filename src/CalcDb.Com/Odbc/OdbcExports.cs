using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static CalcDb.Com.Odbc.OdbcAbiConstants;

namespace CalcDb.Com.Odbc;

/// <summary>
/// Unmanaged Windows x64 ODBC 3.8 function-pointer dispatch table backed directly by <see cref="OdbcExports"/>'
/// <c>[UnmanagedCallersOnly]</c> entry points (<c>W-L6/manager-handles-descriptors</c>, <c>qpjx</c>;
/// A-02 <c>R-ODBC-1</c> <c>ODBC-LOAD</c>, <c>ODBC-ABI</c>; <c>T-PLAT-58</c>).
/// Allows both NativeAOT DLL exports for <c>odbc32.dll</c> Driver Manager loading and direct x64 ABI invocation
/// from managed tests while keeping <see cref="OdbcDriverIdentity.IsObservedDriverManager"/> honestly <see langword="false"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly unsafe struct OdbcFunctionTable
{
    public readonly delegate* unmanaged[Stdcall]<short, nint, nint*, short> SQLAllocHandle;
    public readonly delegate* unmanaged[Stdcall]<short, nint, short> SQLFreeHandle;
    public readonly delegate* unmanaged[Stdcall]<nint, nint, ushort*, short, ushort*, short, short*, ushort, short> SQLDriverConnectW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, short> SQLConnectW;
    public readonly delegate* unmanaged[Stdcall]<nint, short> SQLDisconnect;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, short> SQLFreeStmt;
    public readonly delegate* unmanaged[Stdcall]<nint, short> SQLCloseCursor;
    public readonly delegate* unmanaged[Stdcall]<short, nint, short, ushort*, int*, ushort*, short, short*, short> SQLGetDiagRecW;
    public readonly delegate* unmanaged[Stdcall]<short, nint, short, short, void*, short, short*, short> SQLGetDiagFieldW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, void*, short, short*, short> SQLGetInfoW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, ushort*, short> SQLGetFunctions;
    public readonly delegate* unmanaged[Stdcall]<nint, int, void*, int, int*, short> SQLGetEnvAttr;
    public readonly delegate* unmanaged[Stdcall]<nint, int, void*, int, short> SQLSetEnvAttr;
    public readonly delegate* unmanaged[Stdcall]<nint, int, void*, int, int*, short> SQLGetConnectAttrW;
    public readonly delegate* unmanaged[Stdcall]<nint, int, void*, int, short> SQLSetConnectAttrW;
    public readonly delegate* unmanaged[Stdcall]<nint, int, void*, int, int*, short> SQLGetStmtAttrW;
    public readonly delegate* unmanaged[Stdcall]<nint, int, void*, int, short> SQLSetStmtAttrW;
    public readonly delegate* unmanaged[Stdcall]<nint, short, short, void*, int, int*, short> SQLGetDescFieldW;
    public readonly delegate* unmanaged[Stdcall]<nint, short, short, void*, int, short> SQLSetDescFieldW;
    public readonly delegate* unmanaged[Stdcall]<nint, short, ushort*, short, short*, short*, short*, nint*, short*, short*, short*, short> SQLGetDescRecW;
    public readonly delegate* unmanaged[Stdcall]<nint, short, short, short, nint, short, short, void*, nint*, nint*, short> SQLSetDescRec;
    public readonly delegate* unmanaged[Stdcall]<nint, nint, short> SQLCopyDesc;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort*, int, short> SQLPrepareW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort*, int, short> SQLExecDirectW;
    public readonly delegate* unmanaged[Stdcall]<nint, short> SQLExecute;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, short, void*, nint, nint*, short> SQLBindCol;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, short, short, short, nuint, short, void*, nint, nint*, short> SQLBindParameter;
    public readonly delegate* unmanaged[Stdcall]<nint, short*, short> SQLNumResultCols;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, ushort*, short, short*, short*, nuint*, short*, short*, short> SQLDescribeColW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, ushort, void*, short, short*, nint*, short> SQLColAttributeW;
    public readonly delegate* unmanaged[Stdcall]<nint, short*, short> SQLNumParams;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, short*, nuint*, short*, short*, short> SQLDescribeParam;
    public readonly delegate* unmanaged[Stdcall]<nint, nint*, short> SQLRowCount;
    public readonly delegate* unmanaged[Stdcall]<nint, short> SQLFetch;
    public readonly delegate* unmanaged[Stdcall]<nint, short, nint, short> SQLFetchScroll;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, short, void*, nint, nint*, short> SQLGetData;
    public readonly delegate* unmanaged[Stdcall]<nint, nint*, short> SQLParamData;
    public readonly delegate* unmanaged[Stdcall]<nint, void*, nint, short> SQLPutData;
    public readonly delegate* unmanaged[Stdcall]<nint, short> SQLMoreResults;
    public readonly delegate* unmanaged[Stdcall]<short, nint, short, short> SQLEndTran;
    public readonly delegate* unmanaged[Stdcall]<nint, short> SQLCancel;
    public readonly delegate* unmanaged[Stdcall]<short, nint, short> SQLCancelHandle;
    public readonly delegate* unmanaged[Stdcall]<nint, nuint, ushort, ushort, short> SQLSetPos;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, ushort*, short, short> SQLTablesW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, ushort*, short, short> SQLColumnsW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, ushort, ushort, short> SQLStatisticsW;
    public readonly delegate* unmanaged[Stdcall]<nint, short, short> SQLGetTypeInfoW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort, ushort*, short, ushort*, short, ushort*, short, ushort, ushort, short> SQLSpecialColumnsW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, short> SQLProceduresW;
    public readonly delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, ushort*, short, short> SQLProcedureColumnsW;

    public OdbcFunctionTable(
        delegate* unmanaged[Stdcall]<short, nint, nint*, short> allocHandle,
        delegate* unmanaged[Stdcall]<short, nint, short> freeHandle,
        delegate* unmanaged[Stdcall]<nint, nint, ushort*, short, ushort*, short, short*, ushort, short> driverConnectW,
        delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, short> connectW,
        delegate* unmanaged[Stdcall]<nint, short> disconnect,
        delegate* unmanaged[Stdcall]<nint, ushort, short> freeStmt,
        delegate* unmanaged[Stdcall]<nint, short> closeCursor,
        delegate* unmanaged[Stdcall]<short, nint, short, ushort*, int*, ushort*, short, short*, short> getDiagRecW,
        delegate* unmanaged[Stdcall]<short, nint, short, short, void*, short, short*, short> getDiagFieldW,
        delegate* unmanaged[Stdcall]<nint, ushort, void*, short, short*, short> getInfoW,
        delegate* unmanaged[Stdcall]<nint, ushort, ushort*, short> getFunctions,
        delegate* unmanaged[Stdcall]<nint, int, void*, int, int*, short> getEnvAttr,
        delegate* unmanaged[Stdcall]<nint, int, void*, int, short> setEnvAttr,
        delegate* unmanaged[Stdcall]<nint, int, void*, int, int*, short> getConnectAttrW,
        delegate* unmanaged[Stdcall]<nint, int, void*, int, short> setConnectAttrW,
        delegate* unmanaged[Stdcall]<nint, int, void*, int, int*, short> getStmtAttrW,
        delegate* unmanaged[Stdcall]<nint, int, void*, int, short> setStmtAttrW,
        delegate* unmanaged[Stdcall]<nint, short, short, void*, int, int*, short> getDescFieldW,
        delegate* unmanaged[Stdcall]<nint, short, short, void*, int, short> setDescFieldW,
        delegate* unmanaged[Stdcall]<nint, short, ushort*, short, short*, short*, short*, nint*, short*, short*, short*, short> getDescRecW,
        delegate* unmanaged[Stdcall]<nint, short, short, short, nint, short, short, void*, nint*, nint*, short> setDescRec,
        delegate* unmanaged[Stdcall]<nint, nint, short> copyDesc,
        delegate* unmanaged[Stdcall]<nint, ushort*, int, short> prepareW,
        delegate* unmanaged[Stdcall]<nint, ushort*, int, short> execDirectW,
        delegate* unmanaged[Stdcall]<nint, short> execute,
        delegate* unmanaged[Stdcall]<nint, ushort, short, void*, nint, nint*, short> bindCol,
        delegate* unmanaged[Stdcall]<nint, ushort, short, short, short, nuint, short, void*, nint, nint*, short> bindParameter,
        delegate* unmanaged[Stdcall]<nint, short*, short> numResultCols,
        delegate* unmanaged[Stdcall]<nint, ushort, ushort*, short, short*, short*, nuint*, short*, short*, short> describeColW,
        delegate* unmanaged[Stdcall]<nint, ushort, ushort, void*, short, short*, nint*, short> colAttributeW,
        delegate* unmanaged[Stdcall]<nint, short*, short> numParams,
        delegate* unmanaged[Stdcall]<nint, ushort, short*, nuint*, short*, short*, short> describeParam,
        delegate* unmanaged[Stdcall]<nint, nint*, short> rowCount,
        delegate* unmanaged[Stdcall]<nint, short> fetch,
        delegate* unmanaged[Stdcall]<nint, short, nint, short> fetchScroll,
        delegate* unmanaged[Stdcall]<nint, ushort, short, void*, nint, nint*, short> getData,
        delegate* unmanaged[Stdcall]<nint, nint*, short> paramData,
        delegate* unmanaged[Stdcall]<nint, void*, nint, short> putData,
        delegate* unmanaged[Stdcall]<nint, short> moreResults,
        delegate* unmanaged[Stdcall]<short, nint, short, short> endTran,
        delegate* unmanaged[Stdcall]<nint, short> cancel,
        delegate* unmanaged[Stdcall]<short, nint, short> cancelHandle,
        delegate* unmanaged[Stdcall]<nint, nuint, ushort, ushort, short> setPos,
        delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, ushort*, short, short> tablesW,
        delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, ushort*, short, short> columnsW,
        delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, ushort, ushort, short> statisticsW,
        delegate* unmanaged[Stdcall]<nint, short, short> getTypeInfoW,
        delegate* unmanaged[Stdcall]<nint, ushort, ushort*, short, ushort*, short, ushort*, short, ushort, ushort, short> specialColumnsW,
        delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, short> proceduresW,
        delegate* unmanaged[Stdcall]<nint, ushort*, short, ushort*, short, ushort*, short, ushort*, short, short> procedureColumnsW)
    {
        SQLAllocHandle = allocHandle;
        SQLFreeHandle = freeHandle;
        SQLDriverConnectW = driverConnectW;
        SQLConnectW = connectW;
        SQLDisconnect = disconnect;
        SQLFreeStmt = freeStmt;
        SQLCloseCursor = closeCursor;
        SQLGetDiagRecW = getDiagRecW;
        SQLGetDiagFieldW = getDiagFieldW;
        SQLGetInfoW = getInfoW;
        SQLGetFunctions = getFunctions;
        SQLGetEnvAttr = getEnvAttr;
        SQLSetEnvAttr = setEnvAttr;
        SQLGetConnectAttrW = getConnectAttrW;
        SQLSetConnectAttrW = setConnectAttrW;
        SQLGetStmtAttrW = getStmtAttrW;
        SQLSetStmtAttrW = setStmtAttrW;
        SQLGetDescFieldW = getDescFieldW;
        SQLSetDescFieldW = setDescFieldW;
        SQLGetDescRecW = getDescRecW;
        SQLSetDescRec = setDescRec;
        SQLCopyDesc = copyDesc;
        SQLPrepareW = prepareW;
        SQLExecDirectW = execDirectW;
        SQLExecute = execute;
        SQLBindCol = bindCol;
        SQLBindParameter = bindParameter;
        SQLNumResultCols = numResultCols;
        SQLDescribeColW = describeColW;
        SQLColAttributeW = colAttributeW;
        SQLNumParams = numParams;
        SQLDescribeParam = describeParam;
        SQLRowCount = rowCount;
        SQLFetch = fetch;
        SQLFetchScroll = fetchScroll;
        SQLGetData = getData;
        SQLParamData = paramData;
        SQLPutData = putData;
        SQLMoreResults = moreResults;
        SQLEndTran = endTran;
        SQLCancel = cancel;
        SQLCancelHandle = cancelHandle;
        SQLSetPos = setPos;
        SQLTablesW = tablesW;
        SQLColumnsW = columnsW;
        SQLStatisticsW = statisticsW;
        SQLGetTypeInfoW = getTypeInfoW;
        SQLSpecialColumnsW = specialColumnsW;
        SQLProceduresW = proceduresW;
        SQLProcedureColumnsW = procedureColumnsW;
    }
}

/// <summary>
/// Native Windows x64 ODBC 3.8 Unicode <c>W</c> exports of <c>CalcDb.dll</c> (<c>W-L6/manager-handles-descriptors</c>,
/// <c>qpjx</c>; II-14 §§31–35; A-02 <c>R-ODBC-1</c> <c>ODBC-LOAD</c>, <c>ODBC-ABI</c>).
/// Every entry point catches managed exceptions so no exception ever crosses the x64 ABI boundary.
/// </summary>
internal static unsafe class OdbcExports
{
    public static OdbcFunctionTable GetFunctionTable() => new(
        &SQLAllocHandle,
        &SQLFreeHandle,
        &SQLDriverConnectW,
        &SQLConnectW,
        &SQLDisconnect,
        &SQLFreeStmt,
        &SQLCloseCursor,
        &SQLGetDiagRecW,
        &SQLGetDiagFieldW,
        &SQLGetInfoW,
        &SQLGetFunctions,
        &SQLGetEnvAttr,
        &SQLSetEnvAttr,
        &SQLGetConnectAttrW,
        &SQLSetConnectAttrW,
        &SQLGetStmtAttrW,
        &SQLSetStmtAttrW,
        &SQLGetDescFieldW,
        &SQLSetDescFieldW,
        &SQLGetDescRecW,
        &SQLSetDescRec,
        &SQLCopyDesc,
        &SQLPrepareW,
        &SQLExecDirectW,
        &SQLExecute,
        &SQLBindCol,
        &SQLBindParameter,
        &SQLNumResultCols,
        &SQLDescribeColW,
        &SQLColAttributeW,
        &SQLNumParams,
        &SQLDescribeParam,
        &SQLRowCount,
        &SQLFetch,
        &SQLFetchScroll,
        &SQLGetData,
        &SQLParamData,
        &SQLPutData,
        &SQLMoreResults,
        &SQLEndTran,
        &SQLCancel,
        &SQLCancelHandle,
        &SQLSetPos,
        &SQLTablesW,
        &SQLColumnsW,
        &SQLStatisticsW,
        &SQLGetTypeInfoW,
        &SQLSpecialColumnsW,
        &SQLProceduresW,
        &SQLProcedureColumnsW);

    [UnmanagedCallersOnly(EntryPoint = "SQLAllocHandle", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLAllocHandle(short handleType, nint inputHandle, nint* outputHandlePtr)
    {
        try { return OdbcDriver.AllocHandle(handleType, inputHandle, outputHandlePtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLFreeHandle", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLFreeHandle(short handleType, nint handle)
    {
        try { return OdbcDriver.FreeHandle(handleType, handle); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLDriverConnectW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLDriverConnectW(
        nint hDbc,
        nint hwnd,
        ushort* inConnectionString,
        short stringLength1,
        ushort* outConnectionString,
        short bufferLength,
        short* stringLength2Ptr,
        ushort driverCompletion)
    {
        try
        {
            return OdbcDriver.DriverConnectW(
                hDbc,
                hwnd,
                inConnectionString,
                stringLength1,
                outConnectionString,
                bufferLength,
                stringLength2Ptr,
                driverCompletion);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLConnectW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLConnectW(
        nint hDbc,
        ushort* serverName,
        short nameLength1,
        ushort* userName,
        short nameLength2,
        ushort* authentication,
        short nameLength3)
    {
        try
        {
            return OdbcDriver.ConnectW(
                hDbc,
                serverName,
                nameLength1,
                userName,
                nameLength2,
                authentication,
                nameLength3);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLDisconnect", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLDisconnect(nint hDbc)
    {
        try { return OdbcDriver.Disconnect(hDbc); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLFreeStmt", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLFreeStmt(nint hStmt, ushort option)
    {
        try { return OdbcDriver.FreeStmt(hStmt, option); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLCloseCursor", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLCloseCursor(nint hStmt)
    {
        try { return OdbcDriver.CloseCursor(hStmt); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetDiagRecW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetDiagRecW(
        short handleType,
        nint handle,
        short recNumber,
        ushort* sqlState,
        int* nativeErrorPtr,
        ushort* messageText,
        short bufferLength,
        short* textLengthPtr)
    {
        try
        {
            return OdbcDriver.GetDiagRecW(
                handleType,
                handle,
                recNumber,
                sqlState,
                nativeErrorPtr,
                messageText,
                bufferLength,
                textLengthPtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetDiagFieldW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetDiagFieldW(
        short handleType,
        nint handle,
        short recNumber,
        short diagIdentifier,
        void* diagInfoPtr,
        short bufferLength,
        short* stringLengthPtr)
    {
        try
        {
            return OdbcDriver.GetDiagFieldW(
                handleType,
                handle,
                recNumber,
                diagIdentifier,
                diagInfoPtr,
                bufferLength,
                stringLengthPtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetInfoW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetInfoW(
        nint hDbc,
        ushort infoType,
        void* infoValuePtr,
        short bufferLength,
        short* stringLengthPtr)
    {
        try
        {
            return OdbcDriver.GetInfoW(
                hDbc,
                infoType,
                infoValuePtr,
                bufferLength,
                stringLengthPtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetFunctions", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetFunctions(nint hDbc, ushort functionId, ushort* supportedPtr)
    {
        try { return OdbcDriver.GetFunctions(hDbc, functionId, supportedPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetEnvAttr", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetEnvAttr(
        nint hEnv,
        int attribute,
        void* valuePtr,
        int bufferLength,
        int* stringLengthPtr)
    {
        try { return OdbcDriver.GetEnvAttr(hEnv, attribute, valuePtr, bufferLength, stringLengthPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLSetEnvAttr", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLSetEnvAttr(nint hEnv, int attribute, void* valuePtr, int stringLength)
    {
        try { return OdbcDriver.SetEnvAttr(hEnv, attribute, valuePtr, stringLength); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetConnectAttrW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetConnectAttrW(
        nint hDbc,
        int attribute,
        void* valuePtr,
        int bufferLength,
        int* stringLengthPtr)
    {
        try { return OdbcDriver.GetConnectAttrW(hDbc, attribute, valuePtr, bufferLength, stringLengthPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLSetConnectAttrW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLSetConnectAttrW(nint hDbc, int attribute, void* valuePtr, int stringLength)
    {
        try { return OdbcDriver.SetConnectAttrW(hDbc, attribute, valuePtr, stringLength); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetStmtAttrW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetStmtAttrW(
        nint hStmt,
        int attribute,
        void* valuePtr,
        int bufferLength,
        int* stringLengthPtr)
    {
        try { return OdbcDriver.GetStmtAttrW(hStmt, attribute, valuePtr, bufferLength, stringLengthPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLSetStmtAttrW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLSetStmtAttrW(nint hStmt, int attribute, void* valuePtr, int stringLength)
    {
        try { return OdbcDriver.SetStmtAttrW(hStmt, attribute, valuePtr, stringLength); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetDescFieldW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetDescFieldW(
        nint hDesc,
        short recNumber,
        short fieldIdentifier,
        void* valuePtr,
        int bufferLength,
        int* stringLengthPtr)
    {
        try
        {
            return OdbcDriver.GetDescFieldW(
                hDesc,
                recNumber,
                fieldIdentifier,
                valuePtr,
                bufferLength,
                stringLengthPtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLSetDescFieldW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLSetDescFieldW(
        nint hDesc,
        short recNumber,
        short fieldIdentifier,
        void* valuePtr,
        int bufferLength)
    {
        try
        {
            return OdbcDriver.SetDescFieldW(
                hDesc,
                recNumber,
                fieldIdentifier,
                valuePtr,
                bufferLength);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetDescRecW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetDescRecW(
        nint hDesc,
        short recNumber,
        ushort* name,
        short bufferLength,
        short* stringLengthPtr,
        short* typePtr,
        short* subTypePtr,
        nint* lengthPtr,
        short* precisionPtr,
        short* scalePtr,
        short* nullablePtr)
    {
        try
        {
            return OdbcDriver.GetDescRecW(
                hDesc,
                recNumber,
                name,
                bufferLength,
                stringLengthPtr,
                typePtr,
                subTypePtr,
                lengthPtr,
                precisionPtr,
                scalePtr,
                nullablePtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLSetDescRec", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLSetDescRec(
        nint hDesc,
        short recNumber,
        short type,
        short subType,
        nint length,
        short precision,
        short scale,
        void* dataPtr,
        nint* stringLengthPtr,
        nint* indicatorPtr)
    {
        try
        {
            return OdbcDriver.SetDescRec(
                hDesc,
                recNumber,
                type,
                subType,
                length,
                precision,
                scale,
                dataPtr,
                stringLengthPtr,
                indicatorPtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLCopyDesc", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLCopyDesc(nint sourceDescHandle, nint targetDescHandle)
    {
        try { return OdbcDriver.CopyDesc(sourceDescHandle, targetDescHandle); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLPrepareW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLPrepareW(nint hStmt, ushort* statementText, int textLength)
    {
        try { return OdbcDriver.PrepareW(hStmt, statementText, textLength); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLExecDirectW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLExecDirectW(nint hStmt, ushort* statementText, int textLength)
    {
        try { return OdbcDriver.ExecDirectW(hStmt, statementText, textLength); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLExecute", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLExecute(nint hStmt)
    {
        try { return OdbcDriver.Execute(hStmt); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLBindCol", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLBindCol(
        nint hStmt,
        ushort columnNumber,
        short targetType,
        void* targetValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr)
    {
        try { return OdbcDriver.BindCol(hStmt, columnNumber, targetType, targetValuePtr, bufferLength, strLenOrIndPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLBindParameter", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLBindParameter(
        nint hStmt,
        ushort parameterNumber,
        short inputOutputType,
        short valueType,
        short parameterType,
        nuint columnSize,
        short decimalDigits,
        void* parameterValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr)
    {
        try
        {
            return OdbcDriver.BindParameter(
                hStmt,
                parameterNumber,
                inputOutputType,
                valueType,
                parameterType,
                columnSize,
                decimalDigits,
                parameterValuePtr,
                bufferLength,
                strLenOrIndPtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLNumResultCols", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLNumResultCols(nint hStmt, short* columnCountPtr)
    {
        try { return OdbcDriver.NumResultCols(hStmt, columnCountPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLDescribeColW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLDescribeColW(
        nint hStmt,
        ushort columnNumber,
        ushort* columnName,
        short bufferLength,
        short* nameLengthPtr,
        short* dataTypePtr,
        nuint* columnSizePtr,
        short* decimalDigitsPtr,
        short* nullablePtr)
    {
        try
        {
            return OdbcDriver.DescribeColW(
                hStmt,
                columnNumber,
                columnName,
                bufferLength,
                nameLengthPtr,
                dataTypePtr,
                columnSizePtr,
                decimalDigitsPtr,
                nullablePtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLColAttributeW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLColAttributeW(
        nint hStmt,
        ushort columnNumber,
        ushort fieldIdentifier,
        void* characterAttributePtr,
        short bufferLength,
        short* stringLengthPtr,
        nint* numericAttributePtr)
    {
        try
        {
            return OdbcDriver.ColAttributeW(
                hStmt,
                columnNumber,
                fieldIdentifier,
                characterAttributePtr,
                bufferLength,
                stringLengthPtr,
                numericAttributePtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLNumParams", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLNumParams(nint hStmt, short* parameterCountPtr)
    {
        try { return OdbcDriver.NumParams(hStmt, parameterCountPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLDescribeParam", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLDescribeParam(
        nint hStmt,
        ushort parameterNumber,
        short* dataTypePtr,
        nuint* parameterSizePtr,
        short* decimalDigitsPtr,
        short* nullablePtr)
    {
        try
        {
            return OdbcDriver.DescribeParam(
                hStmt,
                parameterNumber,
                dataTypePtr,
                parameterSizePtr,
                decimalDigitsPtr,
                nullablePtr);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLRowCount", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLRowCount(nint hStmt, nint* rowCountPtr)
    {
        try { return OdbcDriver.RowCount(hStmt, rowCountPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLFetch", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLFetch(nint hStmt)
    {
        try { return OdbcDriver.Fetch(hStmt); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLFetchScroll", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLFetchScroll(nint hStmt, short fetchOrientation, nint fetchOffset)
    {
        try { return OdbcDriver.FetchScroll(hStmt, fetchOrientation, fetchOffset); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetData", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetData(
        nint hStmt,
        ushort columnNumber,
        short targetType,
        void* targetValuePtr,
        nint bufferLength,
        nint* strLenOrIndPtr)
    {
        try { return OdbcDriver.GetData(hStmt, columnNumber, targetType, targetValuePtr, bufferLength, strLenOrIndPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLParamData", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLParamData(nint hStmt, nint* valuePtrPtr)
    {
        try { return OdbcDriver.ParamData(hStmt, valuePtrPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLPutData", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLPutData(nint hStmt, void* dataPtr, nint strLenOrInd)
    {
        try { return OdbcDriver.PutData(hStmt, dataPtr, strLenOrInd); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLMoreResults", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLMoreResults(nint hStmt)
    {
        try { return OdbcDriver.MoreResults(hStmt); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLEndTran", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLEndTran(short handleType, nint handle, short completionType)
    {
        try { return OdbcDriver.EndTran(handleType, handle, completionType); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLCancel", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLCancel(nint statementHandle)
    {
        try { return OdbcDriver.Cancel(statementHandle); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLCancelHandle", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLCancelHandle(short handleType, nint inputHandle)
    {
        try { return OdbcDriver.CancelHandle(handleType, inputHandle); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLSetPos", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLSetPos(nint hStmt, nuint rowNumber, ushort operation, ushort lockType)
    {
        try { return OdbcDriver.SetPos(hStmt, rowNumber, operation, lockType); }
        catch (Exception) { return SQL_ERROR; }
    }

    // 7 ACE-supported ODBC catalog functions (W-L6, ODBC-CATALOG; r-odbc-1-dm/odbc-catalog-functions-accdb-mdb).
    // SQLPrimaryKeysW and SQLForeignKeysW are intentionally NOT exported, matching ACEODBC.DLL (IM001 from DM).
    [UnmanagedCallersOnly(EntryPoint = "SQLTablesW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLTablesW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort* tableType,
        short nameLength4)
    {
        try
        {
            return OdbcDriver.TablesW(
                hStmt,
                catalogName,
                nameLength1,
                schemaName,
                nameLength2,
                tableName,
                nameLength3,
                tableType,
                nameLength4);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLColumnsW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLColumnsW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort* columnName,
        short nameLength4)
    {
        try
        {
            return OdbcDriver.ColumnsW(
                hStmt,
                catalogName,
                nameLength1,
                schemaName,
                nameLength2,
                tableName,
                nameLength3,
                columnName,
                nameLength4);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLStatisticsW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLStatisticsW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort unique,
        ushort reserved)
    {
        try
        {
            return OdbcDriver.StatisticsW(
                hStmt,
                catalogName,
                nameLength1,
                schemaName,
                nameLength2,
                tableName,
                nameLength3,
                unique,
                reserved);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetTypeInfoW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLGetTypeInfoW(nint hStmt, short dataType)
    {
        try { return OdbcDriver.GetTypeInfoW(hStmt, dataType); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLSpecialColumnsW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLSpecialColumnsW(
        nint hStmt,
        ushort identifierType,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* tableName,
        short nameLength3,
        ushort scope,
        ushort nullable)
    {
        try
        {
            return OdbcDriver.SpecialColumnsW(
                hStmt,
                identifierType,
                catalogName,
                nameLength1,
                schemaName,
                nameLength2,
                tableName,
                nameLength3,
                scope,
                nullable);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLProceduresW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLProceduresW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* procName,
        short nameLength3)
    {
        try
        {
            return OdbcDriver.ProceduresW(
                hStmt,
                catalogName,
                nameLength1,
                schemaName,
                nameLength2,
                procName,
                nameLength3);
        }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLProcedureColumnsW", CallConvs = [typeof(CallConvStdcall)])]
    public static short SQLProcedureColumnsW(
        nint hStmt,
        ushort* catalogName,
        short nameLength1,
        ushort* schemaName,
        short nameLength2,
        ushort* procName,
        short nameLength3,
        ushort* columnName,
        short nameLength4)
    {
        try
        {
            return OdbcDriver.ProcedureColumnsW(
                hStmt,
                catalogName,
                nameLength1,
                schemaName,
                nameLength2,
                procName,
                nameLength3,
                columnName,
                nameLength4);
        }
        catch (Exception) { return SQL_ERROR; }
    }
}
