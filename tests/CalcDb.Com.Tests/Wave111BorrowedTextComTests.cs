using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Values;
using Xunit.Abstractions;
using CalcDb.Foundation;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Serialized collection for COM allocation-budget tests (The Plan §3.2, D-STRING-1, RQ-PERF-01, RQ-PERF-02, II-15 §28).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ComAllocationBudgets
{
    public const string Name = "COM Allocation budgets";
}

/// <summary>
/// Wave 111 borrowed-text consumer tests for DAO and ADO (D-STRING-1, RQ-PERF-01, RQ-PERF-02, II-15 §28, The Plan §3.2,
/// perf-text-borrowed-consumers): verifies byte-exact BSTR parity across compressed 0xFF 0xFE, uncompressed UTF-16LE,
/// surrogates, trailing spaces, NULL, and empty string values, and locks managed allocation budgets for 2,048-row
/// Big.V scans and GetRows across DAO and ADO cursor routes.
/// </summary>
[Collection(ComAllocationBudgets.Name)]
public sealed unsafe class Wave111BorrowedTextComTests(ITestOutputHelper output) : ComManagedTestBase
{
    private const string BigFixture = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012"; // r-q-cursor-dao-main.accdb

    [Fact]
    public void Dao_and_Ado_Big_V_scans_stay_within_borrowed_text_allocation_budgets()
    {
        string dbPath = CopyFixture(BigFixture, ".accdb");

        // 1. DAO TableRecordset Fields("V").Value scan (warm second pass)
        DatabaseObject daoDb = OpenDaoPath(dbPath);
        DaoRecordsetObject daoTable = Recover<DaoRecordsetObject>(Ok(Method(daoDb, "OpenRecordset", "Big", DbOpenTable)));
        DispatchObject daoFields = Recover<DispatchObject>(Ok(Get(daoTable, "Fields")));
        DispatchObject daoFieldV = Item(daoFields, "V");
        (long daoTableBytes, int daoTableRows, long daoTableChars) = MeasureFieldValueScan(daoTable, daoFieldV);
        output.WriteLine($"DAO TableRecordset Fields(\"V\").Value: {daoTableBytes} B / {daoTableRows} rows = {daoTableBytes / (double)daoTableRows:F2} B/row (chars={daoTableChars})");
        Assert.Equal(2048, daoTableRows);
        Assert.Equal(2048 * 100, daoTableChars);
        Assert.True(daoTableBytes / (double)daoTableRows < 48, $"DAO TableRecordset: {daoTableBytes / (double)daoTableRows:F2} B/row");

        // 2. DAO TableRecordset GetRows(2048)
        Ok(Method(daoTable, "MoveFirst"));
        MemberDecl daoGetRowsDecl = daoTable.Declaration.Member("GetRows", InvokeKind.Method);
        nint count2048 = AllocArg(2048);
        nint[] oneArg = [count2048];
        // warm once
        CallResult warmDaoGr = daoTable.Run(daoGetRowsDecl, oneArg);
        Assert.Null(warmDaoGr.Failure);
        ReleaseResult(warmDaoGr);
        Ok(Method(daoTable, "MoveFirst"));
        long beforeDaoGr = GC.GetAllocatedBytesForCurrentThread();
        CallResult measuredDaoGr = daoTable.Run(daoGetRowsDecl, oneArg);
        long daoGrBytes = GC.GetAllocatedBytesForCurrentThread() - beforeDaoGr;
        Assert.Null(measuredDaoGr.Failure);
        ReleaseResult(measuredDaoGr);
        output.WriteLine($"DAO TableRecordset GetRows(2048): {daoGrBytes} B / 2048 rows = {daoGrBytes / 2048.0:F2} B/row");
        Assert.True(daoGrBytes / 2048.0 < 160, $"DAO TableRecordset GetRows: {daoGrBytes / 2048.0:F2} B/row");
        Ok(Method(daoTable, "Close"));

        // 3. DAO SelectRecordset Fields("V").Value scan (warm second pass)
        SelectRecordsetObject daoSelect = Recover<SelectRecordsetObject>(Ok(Method(daoDb, "OpenRecordset", "SELECT ID, V FROM Big", DbOpenSnapshot)));
        DispatchObject daoSelFields = Recover<DispatchObject>(Ok(Get(daoSelect, "Fields")));
        DispatchObject daoSelFieldV = Item(daoSelFields, "V");
        (long daoSelBytes, int daoSelRows, long daoSelChars) = MeasureFieldValueScan(daoSelect, daoSelFieldV);
        output.WriteLine($"DAO SelectRecordset Fields(\"V\").Value: {daoSelBytes} B / {daoSelRows} rows = {daoSelBytes / (double)daoSelRows:F2} B/row (chars={daoSelChars})");
        Assert.Equal(2048, daoSelRows);
        Assert.Equal(2048 * 100, daoSelChars);
        Assert.True(daoSelBytes / (double)daoSelRows < 64, $"DAO SelectRecordset: {daoSelBytes / (double)daoSelRows:F2} B/row");
        Ok(Method(daoSelect, "Close"));
        Ok(Method(daoDb, "Close"));

        // 4. ADO TableRowSource (adCmdTableDirect = 512, server cursor) Fields("V").Value scan
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);
        AdoRecordsetObject adoTable = CreateAdoRecordset();
        Ok(Put(adoTable, "CursorLocation", 2));
        Ok(Method(adoTable, "Open", "Big", cn, 1, 1, 512));
        DispatchObject adoTableFields = Recover<DispatchObject>(Ok(Get(adoTable, "Fields")));
        DispatchObject adoTableFieldV = Item(adoTableFields, "V");
        (long adoTableBytes, int adoTableRows, long adoTableChars) = MeasureFieldValueScan(adoTable, adoTableFieldV);
        output.WriteLine($"ADO TableRowSource Fields(\"V\").Value: {adoTableBytes} B / {adoTableRows} rows = {adoTableBytes / (double)adoTableRows:F2} B/row (chars={adoTableChars})");
        Assert.Equal(2048, adoTableRows);
        Assert.Equal(2048 * 100, adoTableChars);
        Assert.True(adoTableBytes / (double)adoTableRows < 24, $"ADO TableRowSource: {adoTableBytes / (double)adoTableRows:F2} B/row");
        Ok(Method(adoTable, "Close"));

        // 5. ADO KeysetRowSource (server Keyset=1, Optimistic=3, table source) Fields("V").Value scan
        AdoRecordsetObject adoKeyset = CreateAdoRecordset();
        Ok(Put(adoKeyset, "CursorLocation", 2));
        Ok(Method(adoKeyset, "Open", "Big", cn, 1, 3, 2));
        DispatchObject adoKeysetFields = Recover<DispatchObject>(Ok(Get(adoKeyset, "Fields")));
        DispatchObject adoKeysetFieldV = Item(adoKeysetFields, "V");
        (long adoKeysetBytes, int adoKeysetRows, long adoKeysetChars) = MeasureFieldValueScan(adoKeyset, adoKeysetFieldV);
        output.WriteLine($"ADO KeysetRowSource Fields(\"V\").Value: {adoKeysetBytes} B / {adoKeysetRows} rows = {adoKeysetBytes / (double)adoKeysetRows:F2} B/row (chars={adoKeysetChars})");
        Assert.Equal(2048, adoKeysetRows);
        Assert.Equal(2048 * 100, adoKeysetChars);
        Assert.True(adoKeysetBytes / (double)adoKeysetRows < 24, $"ADO KeysetRowSource: {adoKeysetBytes / (double)adoKeysetRows:F2} B/row");
        Ok(Method(adoKeyset, "Close"));

        // 6. ADO SelectRowSource (server Static=3, ReadOnly=1, SQL SELECT) Fields("V").Value scan
        AdoRecordsetObject adoSelect = CreateAdoRecordset();
        Ok(Put(adoSelect, "CursorLocation", 2));
        Ok(Method(adoSelect, "Open", "SELECT ID, V FROM Big", cn, 3, 1, 1));
        DispatchObject adoSelectFields = Recover<DispatchObject>(Ok(Get(adoSelect, "Fields")));
        DispatchObject adoSelectFieldV = Item(adoSelectFields, "V");
        (long adoSelectBytes, int adoSelectRows, long adoSelectChars) = MeasureFieldValueScan(adoSelect, adoSelectFieldV);
        output.WriteLine($"ADO SelectRowSource Fields(\"V\").Value: {adoSelectBytes} B / {adoSelectRows} rows = {adoSelectBytes / (double)adoSelectRows:F2} B/row (chars={adoSelectChars})");
        Assert.Equal(2048, adoSelectRows);
        Assert.Equal(2048 * 100, adoSelectChars);
        Assert.True(adoSelectBytes / (double)adoSelectRows < 16, $"ADO SelectRowSource: {adoSelectBytes / (double)adoSelectRows:F2} B/row");

        // 7. ADO SelectRowSource GetRows(-1)
        Ok(Method(adoSelect, "MoveFirst"));
        MemberDecl adoGetRowsDecl = adoSelect.Declaration.Member("GetRows", InvokeKind.Method);
        nint[] adoGrArgs = [AllocArg(-1), 0, 0];
        CallResult warmAdoGr = adoSelect.Run(adoGetRowsDecl, adoGrArgs);
        Assert.Null(warmAdoGr.Failure);
        ReleaseResult(warmAdoGr);
        Ok(Method(adoSelect, "MoveFirst"));
        long beforeAdoGr = GC.GetAllocatedBytesForCurrentThread();
        CallResult measuredAdoGr = adoSelect.Run(adoGetRowsDecl, adoGrArgs);
        long adoGrBytes = GC.GetAllocatedBytesForCurrentThread() - beforeAdoGr;
        Assert.Null(measuredAdoGr.Failure);
        ReleaseResult(measuredAdoGr);
        output.WriteLine($"ADO SelectRowSource GetRows(-1): {adoGrBytes} B / 2048 rows = {adoGrBytes / 2048.0:F2} B/row");
        Assert.True(adoGrBytes / 2048.0 < 16, $"ADO SelectRowSource GetRows: {adoGrBytes / 2048.0:F2} B/row");
        Ok(Method(adoSelect, "Close"));

        // 8. ADO ClientBatchRowSource (adUseClient=3, Static=3, BatchOptimistic=4) Open + Fields("V").Value scan
        // Warm once
        AdoRecordsetObject adoClientWarm = CreateAdoRecordset();
        Ok(Put(adoClientWarm, "CursorLocation", 3));
        Ok(Method(adoClientWarm, "Open", "Big", cn, 3, 4, 2));
        Ok(Method(adoClientWarm, "Close"));

        AdoRecordsetObject adoClient = CreateAdoRecordset();
        Ok(Put(adoClient, "CursorLocation", 3));
        MemberDecl openDecl = adoClient.Declaration.Member("Open", InvokeKind.Method);
        nint[] openArgs = [AllocArg("Big"), AllocArg(cn), AllocArg(3), AllocArg(4), AllocArg(2)];
        long beforeClientOpen = GC.GetAllocatedBytesForCurrentThread();
        CallResult openRes = adoClient.Run(openDecl, openArgs);
        long clientOpenBytes = GC.GetAllocatedBytesForCurrentThread() - beforeClientOpen;
        Assert.Null(openRes.Failure);
        output.WriteLine($"ADO ClientBatchRowSource Open(2048 rows): {clientOpenBytes} B / 2048 rows = {clientOpenBytes / 2048.0:F2} B/row");
        Assert.True(clientOpenBytes / 2048.0 < 750, $"ADO ClientBatchRowSource Open: {clientOpenBytes / 2048.0:F2} B/row");

        DispatchObject adoClientFields = Recover<DispatchObject>(Ok(Get(adoClient, "Fields")));
        DispatchObject adoClientFieldV = Item(adoClientFields, "V");
        (long adoClientBytes, int adoClientRows, long adoClientChars) = MeasureFieldValueScan(adoClient, adoClientFieldV);
        output.WriteLine($"ADO ClientBatchRowSource Fields(\"V\").Value: {adoClientBytes} B / {adoClientRows} rows = {adoClientBytes / (double)adoClientRows:F2} B/row (chars={adoClientChars})");
        Assert.Equal(2048, adoClientRows);
        Assert.Equal(2048 * 100, adoClientChars);
        Assert.True(adoClientBytes / (double)adoClientRows < 16, $"ADO ClientBatchRowSource: {adoClientBytes / (double)adoClientRows:F2} B/row");
        Ok(Method(adoClient, "Close"));
        Ok(Method(cn, "Close"));
    }

    private static (long Bytes, int Rows, long TotalChars) MeasureFieldValueScan(DispatchObject rs, DispatchObject fieldV)
    {
        MemberDecl moveFirstDecl = rs.Declaration.Member("MoveFirst", InvokeKind.Method);
        MemberDecl moveNextDecl = rs.Declaration.Member("MoveNext", InvokeKind.Method);
        MemberDecl eofDecl = rs.Declaration.Member("EOF", InvokeKind.PropertyGet);
        MemberDecl valueDecl = fieldV.Declaration.Member("Value", InvokeKind.PropertyGet);

        // Warm pass (populates caches, cursors, rowIds)
        _ = RunScan(rs, fieldV, moveFirstDecl, moveNextDecl, eofDecl, valueDecl);

        long before = GC.GetAllocatedBytesForCurrentThread();
        (int rows, long chars) = RunScan(rs, fieldV, moveFirstDecl, moveNextDecl, eofDecl, valueDecl);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        return (bytes, rows, chars);
    }

    private static (int Rows, long TotalChars) RunScan(
        DispatchObject rs,
        DispatchObject fieldV,
        MemberDecl moveFirstDecl,
        MemberDecl moveNextDecl,
        MemberDecl eofDecl,
        MemberDecl valueDecl)
    {
        int rows = 0;
        long totalChars = 0;
        _ = rs.Run(moveFirstDecl, []);
        while (true)
        {
            CallResult eofRes = rs.Run(eofDecl, []);
            bool eof = eofRes.HasScalar ? (short)eofRes.Scalar.Int64 != 0 : (short)eofRes.Value!.Pointer->Int64 != 0;
            ReleaseResult(eofRes);
            if (eof)
            {
                break;
            }
            CallResult valRes = fieldV.Run(valueDecl, []);
            NativeVariant v = valRes.HasScalar ? valRes.Scalar : *valRes.Value!.Pointer;
            if ((VarType)v.Vt == VarType.Bstr && v.Pointer != 0)
            {
                totalChars += Bstrs.Chars(v.Pointer).Length;
            }
            ReleaseResult(valRes);
            rows++;
            CallResult nextRes = rs.Run(moveNextDecl, []);
            ReleaseResult(nextRes);
        }
        return (rows, totalChars);
    }

    private static void ReleaseResult(CallResult result)
    {
        if (result.Value is { } owned)
        {
            owned.Dispose();
        }
        else
        {
            result.ReleaseUntaken();
        }
    }

    [Fact]
    public void Dao_and_Ado_borrowed_text_reads_preserve_compressed_uncompressed_surrogate_spaces_null_and_empty()
    {
        string dbPath = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(dbPath);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(255), M MEMO)", DbVersion120));
        // Row 1: ASCII compressed (0xFF 0xFE) with trailing spaces
        string row1V = "compressed ascii value with trailing spaces   ";
        string row1M = "compressed memo value   ";
        // Row 2: Uncompressed UTF-16LE with non-ASCII (German umlauts, Euro, CJK) and UTF-16 surrogate pair (U+1F600)
        string row2V = "äöüß€日本語\uD83D\uDE00end ";
        string row2M = "memo-äöüß€日本語-\uD83D\uDE00";
        // Row 3: Leading U+FEFF (BOM code unit) + ASCII
        string row3V = "\uFEFFleading-bom";
        string row3M = "\uFEFFmemo-bom";
        // Row 4: Empty string "" (distinct from NULL!)
        // Row 5: SQL NULL
        DaoRecordsetObject rsSeed = Recover<DaoRecordsetObject>(Ok(Method(seed, "OpenRecordset", "T", DbOpenTable)));
        DispatchObject seedFields = Recover<DispatchObject>(Ok(Get(rsSeed, "Fields")));
        DispatchObject fId = Item(seedFields, "ID");
        DispatchObject fV = Item(seedFields, "V");
        DispatchObject fM = Item(seedFields, "M");

        void InsertRow(int id, object? v, object? m)
        {
            Ok(Method(rsSeed, "AddNew"));
            Ok(Put(fId, "Value", id));
            Ok(Put(fV, "Value", v ?? DbNull()));
            Ok(Put(fM, "Value", m ?? DbNull()));
            Ok(Method(rsSeed, "Update"));
        }

        InsertRow(1, row1V, row1M);
        InsertRow(2, row2V, row2M);
        InsertRow(3, row3V, row3M);
        InsertRow(4, "", "");
        InsertRow(5, null, null);
        Ok(Method(rsSeed, "Close"));
        Ok(Method(seed, "Close"));

        (int Id, string? V, string? M)[] expected =
        [
            (1, row1V, row1M),
            (2, row2V, row2M),
            (3, row3V, row3M),
            (4, "", ""),
            (5, null, null),
        ];

        // 1. DAO TableRecordset & GetRows
        DatabaseObject daoDb = OpenDaoPath(dbPath);
        DaoRecordsetObject daoTbl = Recover<DaoRecordsetObject>(Ok(Method(daoDb, "OpenRecordset", "T", DbOpenTable)));
        AssertRowsMatch(daoTbl, expected, "DAO TableRecordset");
        Ok(Method(daoTbl, "MoveFirst"));
        AssertGetRowsMatch(Ok(Method(daoTbl, "GetRows", 5)), expected, "DAO TableRecordset GetRows");
        Ok(Method(daoTbl, "Close"));

        // 2. DAO SelectRecordset & GetRows
        SelectRecordsetObject daoSel = Recover<SelectRecordsetObject>(Ok(Method(daoDb, "OpenRecordset", "SELECT ID, V, M FROM T ORDER BY ID", DbOpenSnapshot)));
        AssertRowsMatch(daoSel, expected, "DAO SelectRecordset");
        Ok(Method(daoSel, "MoveFirst"));
        AssertGetRowsMatch(Ok(Method(daoSel, "GetRows", 5)), expected, "DAO SelectRecordset GetRows");
        Ok(Method(daoSel, "Close"));
        Ok(Method(daoDb, "Close"));

        // 3. ADO TableRowSource (adCmdTableDirect), KeysetRowSource, SelectRowSource, ClientBatchRowSource & GetRows
        AdoConnectionObject cn = OpenAceConnection(dbPath, mode: 3);

        AdoRecordsetObject adoTbl = CreateAdoRecordset();
        Ok(Put(adoTbl, "CursorLocation", 2));
        Ok(Method(adoTbl, "Open", "T", cn, 1, 1, 512));
        AssertRowsMatch(adoTbl, expected, "ADO TableRowSource");
        Ok(Method(adoTbl, "MoveFirst"));
        AssertGetRowsMatch(Ok(Method(adoTbl, "GetRows", -1)), expected, "ADO TableRowSource GetRows");
        Ok(Method(adoTbl, "Close"));

        AdoRecordsetObject adoKeyset = CreateAdoRecordset();
        Ok(Put(adoKeyset, "CursorLocation", 2));
        Ok(Method(adoKeyset, "Open", "T", cn, 1, 3, 2));
        AssertRowsMatch(adoKeyset, expected, "ADO KeysetRowSource");
        Ok(Method(adoKeyset, "Close"));

        AdoRecordsetObject adoSel = CreateAdoRecordset();
        Ok(Put(adoSel, "CursorLocation", 2));
        Ok(Method(adoSel, "Open", "SELECT ID, V, M FROM T ORDER BY ID", cn, 3, 1, 1));
        AssertRowsMatch(adoSel, expected, "ADO SelectRowSource");
        Ok(Method(adoSel, "MoveFirst"));
        AssertGetRowsMatch(Ok(Method(adoSel, "GetRows", -1)), expected, "ADO SelectRowSource GetRows");
        Ok(Method(adoSel, "Close"));

        AdoRecordsetObject adoClient = CreateAdoRecordset();
        Ok(Put(adoClient, "CursorLocation", 3));
        Ok(Method(adoClient, "Open", "T", cn, 3, 4, 2));
        AssertRowsMatch(adoClient, expected, "ADO ClientBatchRowSource");
        Ok(Method(adoClient, "MoveFirst"));
        AssertGetRowsMatch(Ok(Method(adoClient, "GetRows", -1)), expected, "ADO ClientBatchRowSource GetRows");
        Ok(Method(adoClient, "Close"));

        Ok(Method(cn, "Close"));
    }

    private void AssertRowsMatch(DispatchObject rs, (int Id, string? V, string? M)[] expected, string route)
    {
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Item(fields, "ID");
        DispatchObject fV = Item(fields, "V");
        DispatchObject fM = Item(fields, "M");
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))), $"{route} row {i} unexpected EOF");
            Assert.Equal(expected[i].Id, Int32Value(Ok(Get(fId, "Value"))));
            AssertNullableBstr(Ok(Get(fV, "Value")), expected[i].V, $"{route} row {i} V");
            AssertNullableBstr(Ok(Get(fM, "Value")), expected[i].M, $"{route} row {i} M");
            Ok(Method(rs, "MoveNext"));
        }
        Assert.True(BoolValue(Ok(Get(rs, "EOF"))), $"{route} expected EOF after {expected.Length} rows");
    }

    private static void AssertNullableBstr(CallResult res, string? expected, string label)
    {
        try
        {
            NativeVariant v = res.HasScalar ? res.Scalar : *res.Value!.Pointer;
            if (expected is null)
            {
                Assert.True((VarType)v.Vt == VarType.Null, $"{label}: expected VT_NULL, got {(VarType)v.Vt}");
                return;
            }
            Assert.True((VarType)v.Vt == VarType.Bstr, $"{label}: expected VT_BSTR, got {(VarType)v.Vt}");
            Assert.NotEqual((nint)0, v.Pointer);
            string actual = new string(Bstrs.Chars(v.Pointer));
            Assert.Equal(expected, actual);
        }
        finally
        {
            ReleaseResult(res);
        }
    }

    private static void AssertGetRowsMatch(CallResult res, (int Id, string? V, string? M)[] expected, string route)
    {
        try
        {
            NativeVariant arrVar = res.HasScalar ? res.Scalar : *res.Value!.Pointer;
            Assert.Equal(VarType.Array | VarType.Variant, (VarType)arrVar.Vt);
            nint psa = arrVar.Pointer;
            (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
            Assert.Equal(2, shape.Length);
            Assert.Equal(3, shape[0].Count);
            Assert.Equal(expected.Length, shape[1].Count);
            for (int r = 0; r < expected.Length; r++)
            {
                NativeVariant* idCell = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, r);
                NativeVariant* vCell = (NativeVariant*)SafeArrays.ElementPointer(psa, 1, r);
                NativeVariant* mCell = (NativeVariant*)SafeArrays.ElementPointer(psa, 2, r);
                Assert.Equal(VarType.I4, (VarType)idCell->Vt);
                Assert.Equal(expected[r].Id, (int)idCell->Int64);
                AssertCellText(vCell, expected[r].V, $"{route}[{r}].V");
                AssertCellText(mCell, expected[r].M, $"{route}[{r}].M");
            }
        }
        finally
        {
            ReleaseResult(res);
        }
    }

    private static void AssertCellText(NativeVariant* cell, string? expected, string label)
    {
        if (expected is null)
        {
            Assert.True((VarType)cell->Vt == VarType.Null, $"{label}: expected VT_NULL, got {(VarType)cell->Vt}");
            return;
        }
        Assert.True((VarType)cell->Vt == VarType.Bstr, $"{label}: expected VT_BSTR, got {(VarType)cell->Vt}");
        Assert.NotEqual((nint)0, cell->Pointer);
        Assert.Equal(expected, new string(Bstrs.Chars(cell->Pointer)));
    }
}
