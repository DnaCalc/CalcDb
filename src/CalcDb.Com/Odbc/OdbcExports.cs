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
    public readonly delegate* unmanaged<short, nint, nint*, short> SQLAllocHandle;
    public readonly delegate* unmanaged<short, nint, short> SQLFreeHandle;
    public readonly delegate* unmanaged<nint, nint, ushort*, short, ushort*, short, short*, ushort, short> SQLDriverConnectW;
    public readonly delegate* unmanaged<nint, ushort*, short, ushort*, short, ushort*, short, short> SQLConnectW;
    public readonly delegate* unmanaged<nint, short> SQLDisconnect;
    public readonly delegate* unmanaged<nint, ushort, short> SQLFreeStmt;
    public readonly delegate* unmanaged<nint, short> SQLCloseCursor;
    public readonly delegate* unmanaged<short, nint, short, ushort*, int*, ushort*, short, short*, short> SQLGetDiagRecW;
    public readonly delegate* unmanaged<short, nint, short, short, void*, short, short*, short> SQLGetDiagFieldW;
    public readonly delegate* unmanaged<nint, ushort, void*, short, short*, short> SQLGetInfoW;
    public readonly delegate* unmanaged<nint, ushort, ushort*, short> SQLGetFunctions;
    public readonly delegate* unmanaged<nint, int, void*, int, int*, short> SQLGetEnvAttr;
    public readonly delegate* unmanaged<nint, int, void*, int, short> SQLSetEnvAttr;
    public readonly delegate* unmanaged<nint, int, void*, int, int*, short> SQLGetConnectAttrW;
    public readonly delegate* unmanaged<nint, int, void*, int, short> SQLSetConnectAttrW;
    public readonly delegate* unmanaged<nint, int, void*, int, int*, short> SQLGetStmtAttrW;
    public readonly delegate* unmanaged<nint, int, void*, int, short> SQLSetStmtAttrW;
    public readonly delegate* unmanaged<nint, short, short, void*, int, int*, short> SQLGetDescFieldW;
    public readonly delegate* unmanaged<nint, short, short, void*, int, short> SQLSetDescFieldW;
    public readonly delegate* unmanaged<nint, short, ushort*, short, short*, short*, short*, nint*, short*, short*, short*, short> SQLGetDescRecW;
    public readonly delegate* unmanaged<nint, short, short, short, nint, short, short, void*, nint*, nint*, short> SQLSetDescRec;
    public readonly delegate* unmanaged<nint, nint, short> SQLCopyDesc;

    public OdbcFunctionTable(
        delegate* unmanaged<short, nint, nint*, short> allocHandle,
        delegate* unmanaged<short, nint, short> freeHandle,
        delegate* unmanaged<nint, nint, ushort*, short, ushort*, short, short*, ushort, short> driverConnectW,
        delegate* unmanaged<nint, ushort*, short, ushort*, short, ushort*, short, short> connectW,
        delegate* unmanaged<nint, short> disconnect,
        delegate* unmanaged<nint, ushort, short> freeStmt,
        delegate* unmanaged<nint, short> closeCursor,
        delegate* unmanaged<short, nint, short, ushort*, int*, ushort*, short, short*, short> getDiagRecW,
        delegate* unmanaged<short, nint, short, short, void*, short, short*, short> getDiagFieldW,
        delegate* unmanaged<nint, ushort, void*, short, short*, short> getInfoW,
        delegate* unmanaged<nint, ushort, ushort*, short> getFunctions,
        delegate* unmanaged<nint, int, void*, int, int*, short> getEnvAttr,
        delegate* unmanaged<nint, int, void*, int, short> setEnvAttr,
        delegate* unmanaged<nint, int, void*, int, int*, short> getConnectAttrW,
        delegate* unmanaged<nint, int, void*, int, short> setConnectAttrW,
        delegate* unmanaged<nint, int, void*, int, int*, short> getStmtAttrW,
        delegate* unmanaged<nint, int, void*, int, short> setStmtAttrW,
        delegate* unmanaged<nint, short, short, void*, int, int*, short> getDescFieldW,
        delegate* unmanaged<nint, short, short, void*, int, short> setDescFieldW,
        delegate* unmanaged<nint, short, ushort*, short, short*, short*, short*, nint*, short*, short*, short*, short> getDescRecW,
        delegate* unmanaged<nint, short, short, short, nint, short, short, void*, nint*, nint*, short> setDescRec,
        delegate* unmanaged<nint, nint, short> copyDesc)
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
        &SQLCopyDesc);

    [UnmanagedCallersOnly(EntryPoint = "SQLAllocHandle")]
    public static short SQLAllocHandle(short handleType, nint inputHandle, nint* outputHandlePtr)
    {
        try { return OdbcDriver.AllocHandle(handleType, inputHandle, outputHandlePtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLFreeHandle")]
    public static short SQLFreeHandle(short handleType, nint handle)
    {
        try { return OdbcDriver.FreeHandle(handleType, handle); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLDriverConnectW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLConnectW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLDisconnect")]
    public static short SQLDisconnect(nint hDbc)
    {
        try { return OdbcDriver.Disconnect(hDbc); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLFreeStmt")]
    public static short SQLFreeStmt(nint hStmt, ushort option)
    {
        try { return OdbcDriver.FreeStmt(hStmt, option); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLCloseCursor")]
    public static short SQLCloseCursor(nint hStmt)
    {
        try { return OdbcDriver.CloseCursor(hStmt); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetDiagRecW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLGetDiagFieldW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLGetInfoW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLGetFunctions")]
    public static short SQLGetFunctions(nint hDbc, ushort functionId, ushort* supportedPtr)
    {
        try { return OdbcDriver.GetFunctions(hDbc, functionId, supportedPtr); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetEnvAttr")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLSetEnvAttr")]
    public static short SQLSetEnvAttr(nint hEnv, int attribute, void* valuePtr, int stringLength)
    {
        try { return OdbcDriver.SetEnvAttr(hEnv, attribute, valuePtr, stringLength); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetConnectAttrW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLSetConnectAttrW")]
    public static short SQLSetConnectAttrW(nint hDbc, int attribute, void* valuePtr, int stringLength)
    {
        try { return OdbcDriver.SetConnectAttrW(hDbc, attribute, valuePtr, stringLength); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetStmtAttrW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLSetStmtAttrW")]
    public static short SQLSetStmtAttrW(nint hStmt, int attribute, void* valuePtr, int stringLength)
    {
        try { return OdbcDriver.SetStmtAttrW(hStmt, attribute, valuePtr, stringLength); }
        catch (Exception) { return SQL_ERROR; }
    }

    [UnmanagedCallersOnly(EntryPoint = "SQLGetDescFieldW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLSetDescFieldW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLGetDescRecW")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLSetDescRec")]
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

    [UnmanagedCallersOnly(EntryPoint = "SQLCopyDesc")]
    public static short SQLCopyDesc(nint sourceDescHandle, nint targetDescHandle)
    {
        try { return OdbcDriver.CopyDesc(sourceDescHandle, targetDescHandle); }
        catch (Exception) { return SQL_ERROR; }
    }
}
