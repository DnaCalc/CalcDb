using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 162 Track 3 — Replays sealed ACE 16 evidence for:
/// <list type="bullet">
///   <item>Defect 1: <c>Recordset.Collect</c> (<c>DISPID -8</c>) and late-bound <c>Recordset.Fields</c>
///   (<c>DISPID_VALUE = 0</c>) <c>DISPATCH_PROPERTYPUT</c> across table-type (1), table snapshot (4),
///   <c>SELECT</c> dynaset (2), and <c>SELECT</c> snapshot (4) on both ACCDB (<c>128</c>) and Jet 4 MDB (<c>64</c>),
///   including exact <c>IErrorInfo</c> presence/absence, <c>DBEngine.Errors</c>, and kept-page byte parity
///   (<c>evidence/r-q92-ready-gate/dao-collect-put-table-and-select-accdb-mdb</c> <c>89b44ef035.a1</c>).</item>
///   <item>Defect 2: Nonzero integer <c>MoveLast(Options)</c> (<c>1</c>, <c>1024</c>, <c>-1</c>) returning DAO <c>3001</c>
///   (<c>"Invalid argument."</c>, <c>"DAO.Recordset"</c>, no <c>IErrorInfo</c>, 1 <c>DBEngine.Errors</c> entry) across
///   ACCDB and Jet 4 MDB, table (1), dynaset (2), and snapshot (4)
///   (<c>evidence/r-q92-ready-gate/dao-movelast-options-and-mdb-select-recordcount</c> <c>1e6fc7047b.a1</c>).</item>
///   <item>Defect 3: Jet 4 MDB <c>SELECT</c> / <c>SELECT DISTINCT</c> <c>RecordCount</c> population ladders (dynaset 2 and
///   snapshot 4, non-empty and empty <c>3021</c>) and 1-column MDB <c>GetRows(RecordCount)</c> / <c>GetRows(10000)</c>
///   (<c>evidence/r-q92-ready-gate/dao-movelast-options-and-mdb-select-recordcount</c> <c>1e6fc7047b.a1</c>).</item>
///   <item>Negative boundaries for every unrecorded neighbouring tuple.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave162Defects1And3CollectAndMdbRecordCountTests : ComManagedTestBase
{
    [DllImport("oleaut32.dll")]
    private static extern int SetErrorInfo(uint dwReserved, nint perrinfo);

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint dwReserved, nint* pperrinfo);

    private readonly record struct RawInvokeOutcome(
        int HResult,
        int Scode,
        string? Source,
        string? Description,
        uint HelpContext,
        bool HasErrorInfo,
        NativeVariant Result);

    private static int GetDispId(DispatchObject target, string name)
    {
        fixed (char* pName = name)
        {
            char* namePtr = pName;
            int dispId = 0;
            Assert.Equal(HResults.S_OK, target.GetIds(&namePtr, 1, &dispId));
            return dispId;
        }
    }

    private static RawInvokeOutcome InvokeRaw(
        DispatchObject target,
        int dispId,
        InvokeKind kind,
        params NativeVariant[] argsInOrder)
    {
        _ = SetErrorInfo(0, 0);
        int count = argsInOrder.Length;
        NativeVariant* rgvarg = stackalloc NativeVariant[Math.Max(count, 1)];
        for (int i = 0; i < count; i++)
        {
            rgvarg[count - 1 - i] = argsInOrder[i];
        }
        int propPutId = -3;
        bool isPut = kind is InvokeKind.PropertyPut or InvokeKind.PropertyPutRef;
        DispParams dp = new()
        {
            Args = count > 0 ? (nint)rgvarg : 0,
            NamedArgs = isPut ? (nint)(&propPutId) : 0,
            ArgCount = (uint)count,
            NamedArgCount = isPut ? 1u : 0u,
        };
        NativeVariant result = default;
        ExcepInfo excep = default;
        uint argErr = 0;
        int hr = target.Invoke(dispId, (ushort)kind, &dp, &result, &excep, &argErr);
        nint errInfo = 0;
        bool hasErrorInfo = GetErrorInfo(0, &errInfo) == 0 && errInfo != 0;
        if (errInfo != 0)
        {
            Marshal.Release(errInfo);
        }
        string? src = excep.Source != 0 ? Marshal.PtrToStringBSTR(excep.Source) : null;
        string? desc = excep.Description != 0 ? Marshal.PtrToStringBSTR(excep.Description) : null;
        uint helpContext = excep.HelpContext;
        if (excep.Source != 0) Bstrs.Free(excep.Source);
        if (excep.Description != 0) Bstrs.Free(excep.Description);
        if (excep.HelpFile != 0) Bstrs.Free(excep.HelpFile);
        return new RawInvokeOutcome(hr, excep.Scode, src, desc, helpContext, hasErrorInfo, result);
    }

    private static RawInvokeOutcome InvokeByName(
        DispatchObject target,
        string member,
        InvokeKind kind,
        params NativeVariant[] argsInOrder)
    {
        int dispId = GetDispId(target, member);
        return InvokeRaw(target, dispId, kind, argsInOrder);
    }

    private static NativeVariant BstrVar(string s) => new() { Vt = (ushort)VarType.Bstr, Pointer = Marshal.StringToBSTR(s) };

    private static NativeVariant I4Var(int v) => new() { Vt = (ushort)VarType.I4, Int64 = v };

    private static NativeVariant MissingVar() => new() { Vt = (ushort)VarType.Error, Int64 = HResults.DISP_E_PARAMNOTFOUND };

    private static void FreeVar(ref NativeVariant v)
    {
        if ((VarType)v.Vt == VarType.Bstr && v.Pointer != 0)
        {
            Marshal.FreeBSTR(v.Pointer);
        }
        else if ((VarType)v.Vt is VarType.Dispatch or VarType.Unknown && v.Pointer != 0)
        {
            Marshal.Release(v.Pointer);
        }
        v = default;
    }

    private static string TakeBstr(RawInvokeOutcome outcome)
    {
        Assert.Equal(HResults.S_OK, outcome.HResult);
        Assert.Equal((ushort)VarType.Bstr, outcome.Result.Vt);
        string text = outcome.Result.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(outcome.Result.Pointer);
        NativeVariant v = outcome.Result;
        FreeVar(ref v);
        return text;
    }

    private static void AssertRawDaoError(
        RawInvokeOutcome outcome,
        int expectedNumber,
        string expectedSource,
        string expectedDescription,
        bool expectedErrorInfo)
    {
        Assert.Equal(HResults.DISP_E_EXCEPTION, outcome.HResult);
        Assert.Equal(unchecked((int)0x800A0000) | expectedNumber, outcome.Scode);
        Assert.Equal(expectedSource, outcome.Source);
        Assert.Equal(expectedDescription, outcome.Description);
        Assert.Equal((uint)(5000000 + expectedNumber), outcome.HelpContext);
        Assert.Equal(expectedErrorInfo, outcome.HasErrorInfo);
    }

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.NotModelled, f.Kind);
        Assert.StartsWith(expectedName + ":", f.Description, StringComparison.Ordinal);
    }

    private void AssertSingleEngineError(DBEngineObject eng, int expectedNumber, string expectedSource, string expectedDescription)
    {
        DispatchObject errors = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal(1, Int16Value(Ok(Get(errors, "Count"))));
        DispatchObject item = Recover<DispatchObject>(Ok(Get(errors, "Item", 0)));
        Assert.Equal(expectedNumber, Int32Value(Ok(Get(item, "Number"))));
        Assert.Equal(expectedSource, TextValue(Ok(Get(item, "Source"))));
        Assert.Equal(expectedDescription, TextValue(Ok(Get(item, "Description"))));
    }

    private static byte[] ExtractNativeReadBytes(string recordRelPath, string handleName)
    {
        string fullPath = Path.Combine(DeclarationGenerationTests.Root(), recordRelPath);
        using FileStream fs = File.OpenRead(fullPath);
        using JsonDocument doc = JsonDocument.Parse(fs);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("event", out JsonElement evKind)
                && evKind.GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op)
                && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handle)
                && handle.GetString() == handleName)
            {
                return Convert.FromHexString(ev.GetProperty("bytes").GetString()!);
            }
        }
        throw new InvalidOperationException($"Handle '{handleName}' nativeRead bytes not found in {fullPath}.");
    }

    private static string[] ReadSingleColumnSafeArray(CallResult result)
    {
        Ok(result);
        using OwnedVariant arr = result.Value!;
        Assert.Equal(VarType.Array | VarType.Variant, arr.Type);
        nint psa = arr.Pointer->Pointer;
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        Assert.Equal(2, shape.Length);
        Assert.Equal(0, shape[0].Lower);
        Assert.Equal(1, shape[0].Count);
        Assert.Equal(0, shape[1].Lower);
        int rows = shape[1].Count;
        string[] values = new string[rows];
        for (int r = 0; r < rows; r++)
        {
            NativeVariant* cell = (NativeVariant*)SafeArrays.ElementPointer(psa, 0, r);
            Assert.Equal((ushort)VarType.Bstr, cell->Vt);
            values[r] = cell->Pointer == 0 ? "" : Marshal.PtrToStringBSTR(cell->Pointer);
        }
        return values;
    }

    // -------------------------------------------------------------------------
    // 1. Defect 1 — Full replay of evidence/r-q92-ready-gate/dao-collect-put-table-and-select-accdb-mdb (89b44ef035.a1)
    //    across ACCDB (128) and Jet 4 MDB (64), including kept-page byte parity
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Defect1_CollectAndFieldsPropertyPut_MatchesSealedRecordAndKeptPages(bool jet4Mdb)
    {
        const string RecordPath = "evidence/r-q92-ready-gate/dao-collect-put-table-and-select-accdb-mdb/r-q92-ready-gate.dao-collect-put-table-and-select-accdb-mdb.89b44ef035.a1.json";
        byte[] beforeBytes = ExtractNativeReadBytes(RecordPath, jet4Mdb ? "hm0" : "ha0");
        byte[] expectedAfterBytes = ExtractNativeReadBytes(RecordPath, jet4Mdb ? "hm1" : "ha1");

        string path = TempPath(jet4Mdb ? ".mdb" : ".accdb");
        File.WriteAllBytes(path, beforeBytes);

        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));

        // Helper BSTRs disposed in finally.
        NativeVariant vCode = BstrVar("Code");
        NativeVariant vCurr = BstrVar("CurrencyCode");
        NativeVariant vNoSuch = BstrVar("NoSuch");
        NativeVariant vNoEdit = BstrVar("NOEDIT");
        NativeVariant vX = BstrVar("X");
        NativeVariant vZzz = BstrVar("ZZZ");
        NativeVariant vZzy = BstrVar("ZZY");
        NativeVariant vZzw = BstrVar("ZZW");
        NativeVariant vZzx = BstrVar("ZZX");
        NativeVariant vZze = BstrVar("ZZE");
        NativeVariant vRo = BstrVar("RO");
        NativeVariant vOverCurr = BstrVar("12345678901");
        NativeVariant vOverCode = BstrVar("123456789012345678901");
        NativeVariant vZzTest = BstrVar("ZZTEST.JO");
        NativeVariant vZzLate = BstrVar("ZZLATE.JO");
        NativeVariant vZzTest2 = BstrVar("ZZTEST2.JO");
        NativeVariant vZzCancel = BstrVar("ZZCANCEL.JO");
        NativeVariant vZzLate2 = BstrVar("ZZLATE2.JO");
        NativeVariant vUsd = BstrVar("USD");
        NativeVariant vGbp = BstrVar("GBP");
        NativeVariant vEur = BstrVar("EUR");
        NativeVariant vJpy = BstrVar("JPY");

        try
        {
            // A. Table-type (1): Master with Index = "Code", Seek "=", "NED.JO".
            RecordsetObject tbl = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "Master", 1)));
            Ok(Put(tbl, "Index", "Code"));
            Ok(Method(tbl, "Seek", "=", "NED.JO"));
            Assert.False(BoolValue(Ok(Get(tbl, "NoMatch"))));
            Assert.Equal("ZAc", TakeBstr(InvokeByName(tbl, "Collect", InvokeKind.PropertyGet, vCurr)));

            // Collect put without Edit -> 3020 from DAO.Field, NO IErrorInfo, DBEngine.Errors 1 entry.
            AssertRawDaoError(
                InvokeByName(tbl, "Collect", InvokeKind.PropertyPut, vCurr, vNoEdit),
                3020, "DAO.Field", "Update or CancelUpdate without AddNew or Edit.", expectedErrorInfo: false);
            AssertSingleEngineError(eng, 3020, "DAO.Field", "Update or CancelUpdate without AddNew or Edit.");

            // Collect put missing field -> 3265 from DAO.Fields, NO IErrorInfo, BEFORE no-edit check.
            AssertRawDaoError(
                InvokeByName(tbl, "Collect", InvokeKind.PropertyPut, vNoSuch, vX),
                3265, "DAO.Fields", "Item not found in this collection.", expectedErrorInfo: false);
            AssertSingleEngineError(eng, 3265, "DAO.Fields", "Item not found in this collection.");

            // Late-bound Fields (DISPID_VALUE=0) PropertyPut without Edit -> 3020 from DAO.Field, WITH IErrorInfo.
            AssertRawDaoError(
                InvokeRaw(tbl, 0, InvokeKind.PropertyPut, vCurr, vNoEdit),
                3020, "DAO.Field", "Update or CancelUpdate without AddNew or Edit.", expectedErrorInfo: true);
            AssertSingleEngineError(eng, 3020, "DAO.Field", "Update or CancelUpdate without AddNew or Edit.");

            // Late-bound Fields PropertyPut missing field -> 3265 from DAO.Fields, NO IErrorInfo.
            AssertRawDaoError(
                InvokeRaw(tbl, 0, InvokeKind.PropertyPut, vNoSuch, vX),
                3265, "DAO.Fields", "Item not found in this collection.", expectedErrorInfo: false);
            AssertSingleEngineError(eng, 3265, "DAO.Fields", "Item not found in this collection.");

            // 1-arg Fields("X") PropertyPut -> 3251 from DAO.Fields, WITH IErrorInfo.
            AssertRawDaoError(
                InvokeRaw(tbl, 0, InvokeKind.PropertyPut, vX),
                3251, "DAO.Fields", "Operation is not supported for this type of object.", expectedErrorInfo: true);

            // Edit + Collect put + CancelUpdate reverts.
            Ok(Method(tbl, "Edit"));
            Assert.Equal(HResults.S_OK, InvokeByName(tbl, "Collect", InvokeKind.PropertyPut, vCurr, vZzz).HResult);
            Assert.Equal("ZZZ", TakeBstr(InvokeByName(tbl, "Collect", InvokeKind.PropertyGet, vCurr)));
            Ok(Method(tbl, "CancelUpdate"));
            Assert.Equal("ZAc", TakeBstr(InvokeByName(tbl, "Collect", InvokeKind.PropertyGet, vCurr)));

            // Edit + Collect put + Update persists.
            Ok(Method(tbl, "Edit"));
            Assert.Equal(HResults.S_OK, InvokeByName(tbl, "Collect", InvokeKind.PropertyPut, vCurr, vZzz).HResult);
            Ok(Method(tbl, "Update"));
            Ok(Method(tbl, "Seek", "=", "NED.JO"));
            Assert.False(BoolValue(Ok(Get(tbl, "NoMatch"))));
            Assert.Equal("ZZZ", TakeBstr(InvokeByName(tbl, "Collect", InvokeKind.PropertyGet, vCurr)));

            if (!jet4Mdb)
            {
                // ACCDB Edit error checks: missing field 3265, over-length Collect 3163 (no IErrorInfo),
                // over-length Fields 3163 (with IErrorInfo).
                Ok(Method(tbl, "Edit"));
                AssertRawDaoError(
                    InvokeByName(tbl, "Collect", InvokeKind.PropertyPut, vNoSuch, vX),
                    3265, "DAO.Fields", "Item not found in this collection.", expectedErrorInfo: false);
                AssertRawDaoError(
                    InvokeByName(tbl, "Collect", InvokeKind.PropertyPut, vCurr, vOverCurr),
                    3163, "DAO.Field", "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.",
                    expectedErrorInfo: false);
                AssertRawDaoError(
                    InvokeRaw(tbl, 0, InvokeKind.PropertyPut, vCurr, vOverCurr),
                    3163, "DAO.Field", "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.",
                    expectedErrorInfo: true);
                AssertSingleEngineError(eng, 3163, "DAO.Field", "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.");
                Ok(Method(tbl, "CancelUpdate"));
            }

            // Edit + Fields("CurrencyCode") = "ZZY" + Update.
            Ok(Method(tbl, "Edit"));
            Assert.Equal(HResults.S_OK, InvokeRaw(tbl, 0, InvokeKind.PropertyPut, vCurr, vZzy).HResult);
            if (!jet4Mdb)
            {
                Assert.Equal("ZZY", TakeBstr(InvokeByName(tbl, "Collect", InvokeKind.PropertyGet, vCurr)));
            }
            Ok(Method(tbl, "Update"));
            Ok(Method(tbl, "Seek", "=", "NED.JO"));
            Assert.Equal("ZZY", TakeBstr(InvokeByName(tbl, "Collect", InvokeKind.PropertyGet, vCurr)));

            if (!jet4Mdb)
            {
                // ACCDB ordinal index Fields(1) = "ZZW" + Update.
                Ok(Method(tbl, "Edit"));
                Assert.Equal(HResults.S_OK, InvokeRaw(tbl, 0, InvokeKind.PropertyPut, I4Var(1), vZzw).HResult);
                Ok(Method(tbl, "Update"));
                Ok(Method(tbl, "Seek", "=", "NED.JO"));
                Assert.Equal("ZZW", TakeBstr(InvokeByName(tbl, "Collect", InvokeKind.PropertyGet, I4Var(1))));
            }

            // AddNew + Collect put + Update.
            Ok(Method(tbl, "AddNew"));
            Assert.Equal(HResults.S_OK, InvokeByName(tbl, "Collect", InvokeKind.PropertyPut, vCode, vZzTest).HResult);
            Assert.Equal(HResults.S_OK, InvokeByName(tbl, "Collect", InvokeKind.PropertyPut, vCurr, vUsd).HResult);
            Ok(Method(tbl, "Update"));
            Ok(Method(tbl, "Seek", "=", "ZZTEST.JO"));
            Assert.False(BoolValue(Ok(Get(tbl, "NoMatch"))));
            Assert.Equal("USD", TakeBstr(InvokeByName(tbl, "Collect", InvokeKind.PropertyGet, vCurr)));

            // AddNew + Fields PropertyPut + Update.
            Ok(Method(tbl, "AddNew"));
            Assert.Equal(HResults.S_OK, InvokeRaw(tbl, 0, InvokeKind.PropertyPut, vCode, vZzLate).HResult);
            Assert.Equal(HResults.S_OK, InvokeRaw(tbl, 0, InvokeKind.PropertyPut, vCurr, vGbp).HResult);
            Ok(Method(tbl, "Update"));
            Ok(Method(tbl, "Seek", "=", "ZZLATE.JO"));
            Assert.False(BoolValue(Ok(Get(tbl, "NoMatch"))));
            Assert.Equal("GBP", TakeBstr(InvokeByName(tbl, "Collect", InvokeKind.PropertyGet, vCurr)));

            Ok(Method(tbl, "Close"));

            // B. Table snapshot (4): Collect put -> 3027 no IErrorInfo (missing field 3265 first!), Fields put -> 3027 with IErrorInfo.
            RecordsetObject snap = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "Master", 4)));
            AssertRawDaoError(
                InvokeByName(snap, "Collect", InvokeKind.PropertyPut, vCurr, vRo),
                3027, "DAO.Field", "Cannot update. Database or object is read-only.", expectedErrorInfo: false);
            if (!jet4Mdb)
            {
                AssertSingleEngineError(eng, 3027, "DAO.Field", "Cannot update. Database or object is read-only.");
                AssertRawDaoError(
                    InvokeByName(snap, "Collect", InvokeKind.PropertyPut, vNoSuch, vRo),
                    3265, "DAO.Fields", "Item not found in this collection.", expectedErrorInfo: false);
            }
            AssertRawDaoError(
                InvokeRaw(snap, 0, InvokeKind.PropertyPut, vCurr, vRo),
                3027, "DAO.Field", "Cannot update. Database or object is read-only.", expectedErrorInfo: true);
            Ok(Method(snap, "Close"));

            // C. SELECT dynaset (2): Edit+CancelUpdate, Edit+Fields+Update, AddNew+Collect+Update, AddNew+CancelUpdate,
            //    AddNew+Fields+Update, AddNew missing field 3265, AddNew over-length 3163.
            SelectRecordsetObject sel = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Master WHERE Code='NED.JO'", 2)));
            Ok(Method(sel, "Edit"));
            Assert.Equal(HResults.S_OK, InvokeByName(sel, "Collect", InvokeKind.PropertyPut, vCurr, vZzx).HResult);
            Assert.Equal("ZZX", TakeBstr(InvokeByName(sel, "Collect", InvokeKind.PropertyGet, vCurr)));
            Ok(Method(sel, "CancelUpdate"));
            Assert.Equal(jet4Mdb ? "ZZY" : "ZZW", TakeBstr(InvokeByName(sel, "Collect", InvokeKind.PropertyGet, vCurr)));

            Ok(Method(sel, "Edit"));
            Assert.Equal(HResults.S_OK, InvokeRaw(sel, 0, InvokeKind.PropertyPut, vCurr, vZze).HResult);
            Ok(Method(sel, "Update"));
            Assert.Equal("ZZE", TakeBstr(InvokeByName(sel, "Collect", InvokeKind.PropertyGet, vCurr)));

            Ok(Method(sel, "AddNew"));
            Assert.Equal(HResults.S_OK, InvokeByName(sel, "Collect", InvokeKind.PropertyPut, vCode, vZzTest2).HResult);
            Assert.Equal(HResults.S_OK, InvokeByName(sel, "Collect", InvokeKind.PropertyPut, vCurr, vEur).HResult);
            Ok(Method(sel, "Update"));

            Ok(Method(sel, "AddNew"));
            Assert.Equal(HResults.S_OK, InvokeByName(sel, "Collect", InvokeKind.PropertyPut, vCode, vZzCancel).HResult);
            Ok(Method(sel, "CancelUpdate"));

            Ok(Method(sel, "AddNew"));
            Assert.Equal(HResults.S_OK, InvokeRaw(sel, 0, InvokeKind.PropertyPut, vCode, vZzLate2).HResult);
            Assert.Equal(HResults.S_OK, InvokeRaw(sel, 0, InvokeKind.PropertyPut, vCurr, vJpy).HResult);
            Ok(Method(sel, "Update"));

            Ok(Method(sel, "AddNew"));
            AssertRawDaoError(
                InvokeByName(sel, "Collect", InvokeKind.PropertyPut, vNoSuch, vX),
                3265, "DAO.Fields", "Item not found in this collection.", expectedErrorInfo: false);
            if (!jet4Mdb)
            {
                AssertSingleEngineError(eng, 3265, "DAO.Fields", "Item not found in this collection.");
            }
            AssertRawDaoError(
                InvokeByName(sel, "Collect", InvokeKind.PropertyPut, vCode, vOverCode),
                3163, "DAO.Field", "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.",
                expectedErrorInfo: false);
            if (!jet4Mdb)
            {
                AssertSingleEngineError(eng, 3163, "DAO.Field", "The field is too small to accept the amount of data you attempted to add. Try inserting or pasting less data.");
            }
            Ok(Method(sel, "CancelUpdate"));
            Ok(Method(sel, "Close"));

            // D. SELECT snapshot (4): Collect -> 3027 no IErrorInfo, Fields -> 3027 with IErrorInfo.
            SelectRecordsetObject selSnap = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT * FROM Master WHERE Code='NED.JO'", 4)));
            AssertRawDaoError(
                InvokeByName(selSnap, "Collect", InvokeKind.PropertyPut, vCurr, vRo),
                3027, "DAO.Field", "Cannot update. Database or object is read-only.", expectedErrorInfo: false);
            AssertRawDaoError(
                InvokeRaw(selSnap, 0, InvokeKind.PropertyPut, vCurr, vRo),
                3027, "DAO.Field", "Cannot update. Database or object is read-only.", expectedErrorInfo: true);
            Ok(Method(selSnap, "Close"));

            // E. Verify final 6 rows match ACE 16.
            SelectRecordsetObject chk = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT Code, CurrencyCode FROM Master ORDER BY Code ASC", 4)));
            List<(string Code, string Currency)> rows = [];
            while (!BoolValue(Ok(Get(chk, "EOF"))))
            {
                rows.Add((
                    TakeBstr(InvokeByName(chk, "Collect", InvokeKind.PropertyGet, I4Var(0))),
                    TakeBstr(InvokeByName(chk, "Collect", InvokeKind.PropertyGet, I4Var(1)))));
                Ok(Method(chk, "MoveNext"));
            }
            Ok(Method(chk, "Close"));

            Assert.Equal(
                [
                    ("ABG.JO", "ZAc"),
                    ("NED.JO", "ZZE"),
                    ("ZZLATE.JO", "GBP"),
                    ("ZZLATE2.JO", "JPY"),
                    ("ZZTEST.JO", "USD"),
                    ("ZZTEST2.JO", "EUR"),
                ],
                rows);

            Ok(Method(db, "Close"));

            // F. Kept-page byte parity against sealed ACE 16 after-writes snapshot:
            // Every byte of all 46 ACCDB pages (including p0+0xE02 = 0x02 and changed TDEF/data/index pages 42, 44, 45)
            // and all 23 Jet 4 MDB pages (including p0+0xE02 = 0x02 and changed pages 19, 21, 22) matches ACE 16
            // bit-for-bit (0 diffs) because opening an unmoved local-table snapshot (asnap/msnap) does not end the lazy burst.
            byte[] actualAfterBytes = File.ReadAllBytes(path);
            Assert.Equal(expectedAfterBytes.Length, actualAfterBytes.Length);
            Assert.Equal(expectedAfterBytes[0xE02], actualAfterBytes[0xE02]);
            List<string> diffs = [];
            int pageCount = expectedAfterBytes.Length / 4096;
            for (int p = 0; p < pageCount; p++)
            {
                int pageBase = p * 4096;
                for (int off = 0; off < 4096; off++)
                {
                    byte eb = expectedAfterBytes[pageBase + off];
                    byte ab = actualAfterBytes[pageBase + off];
                    if (eb != ab)
                    {
                        diffs.Add($"p{p}+0x{off:X3}: exp=0x{eb:X2} act=0x{ab:X2}");
                        if (diffs.Count >= 40)
                        {
                            break;
                        }
                    }
                }
                if (diffs.Count >= 40)
                {
                    break;
                }
            }
            Assert.True(diffs.Count == 0, $"Byte diffs ({diffs.Count}+): " + string.Join(", ", diffs));
        }
        finally
        {
            FreeVar(ref vCode);
            FreeVar(ref vCurr);
            FreeVar(ref vNoSuch);
            FreeVar(ref vNoEdit);
            FreeVar(ref vX);
            FreeVar(ref vZzz);
            FreeVar(ref vZzy);
            FreeVar(ref vZzw);
            FreeVar(ref vZzx);
            FreeVar(ref vZze);
            FreeVar(ref vRo);
            FreeVar(ref vOverCurr);
            FreeVar(ref vOverCode);
            FreeVar(ref vZzTest);
            FreeVar(ref vZzLate);
            FreeVar(ref vZzTest2);
            FreeVar(ref vZzCancel);
            FreeVar(ref vZzLate2);
            FreeVar(ref vUsd);
            FreeVar(ref vGbp);
            FreeVar(ref vEur);
            FreeVar(ref vJpy);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Defects 2 & 3 — Full replay of evidence/r-q92-ready-gate/dao-movelast-options-and-mdb-select-recordcount (1e6fc7047b.a1)
    // -------------------------------------------------------------------------

    private string CreateGroupsFixture(bool jet4Mdb)
    {
        string path = TempPath(jet4Mdb ? ".mdb" : ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", jet4Mdb ? DbVersion40 : DbVersion120)));
        Ok(Method(db, "Execute", "CREATE TABLE Groups (Code TEXT(20), [Group] TEXT(40))", 128));
        Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('ABG.JO', 'Banks')", 128));
        Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('NED.JO', 'Banks')", 128));
        Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('SBK.JO', 'Banks')", 128));
        if (jet4Mdb)
        {
            Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('4SI.JO', 'AllShares')", 128));
            Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('ABG.JO', 'AllShares')", 128));
            Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('ANG.JO', 'AllShares')", 128));
            Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('NED.JO', 'AllShares')", 128));
            Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('SHP.JO', 'AllShares')", 128));
            Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('ANG.JO', 'Gold')", 128));
            Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('GFI.JO', 'Gold')", 128));
            Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('SHP.JO', 'Retail')", 128));
            Ok(Method(db, "Execute", "INSERT INTO Groups (Code, [Group]) VALUES ('TFG.JO', 'Retail')", 128));
        }
        Ok(Method(db, "Close"));
        return path;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Defect2_MoveLastOptionsMatrix_MatchesSealedRecordAcrossMdbAndAccdb(bool jet4Mdb)
    {
        // evidence/r-q92-ready-gate/dao-movelast-options-and-mdb-select-recordcount (1e6fc7047b.a1 calls 27..69, 190..220)
        string path = CreateGroupsFixture(jet4Mdb);
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));

        const string BanksSql = "SELECT Code FROM Groups WHERE [Group]='Banks' ORDER BY Code ASC";
        (string Source, int CursorType, int ExpectedCount)[] cases =
        [
            ("Groups", 1, jet4Mdb ? 12 : 3),
            (BanksSql, 2, 3),
            (BanksSql, 4, 3),
        ];

        foreach ((string source, int cursorType, int expectedCount) in cases)
        {
            DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", source, cursorType)));
            Assert.Equal(HResults.S_OK, InvokeByName(rs, "MoveLast", InvokeKind.Method).HResult);
            Assert.Equal(expectedCount, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(HResults.S_OK, InvokeByName(rs, "MoveLast", InvokeKind.Method, I4Var(0)).HResult);
            Assert.Equal(expectedCount, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(HResults.S_OK, InvokeByName(rs, "MoveLast", InvokeKind.Method, MissingVar()).HResult);

            foreach (int badOpt in new[] { 1, 1024, -1 })
            {
                AssertRawDaoError(
                    InvokeByName(rs, "MoveLast", InvokeKind.Method, I4Var(badOpt)),
                    3001, "DAO.Recordset", "Invalid argument.", expectedErrorInfo: false);
                AssertSingleEngineError(eng, 3001, "DAO.Recordset", "Invalid argument.");
            }
            Ok(Method(rs, "Close"));
        }

        Ok(Method(db, "Close"));
    }

    [Fact]
    public void Defect3_MdbSelectAndDistinctRecordCountAndGetRows10000_MatchesSealedRecord()
    {
        // evidence/r-q92-ready-gate/dao-movelast-options-and-mdb-select-recordcount (1e6fc7047b.a1 calls 70..186)
        string path = CreateGroupsFixture(jet4Mdb: true);
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject mdb = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, false, false)));

        // q0d1: unordered WHERE-filtered MDB dynaset -> RecordCount ladder 1 -> 1, 2, 3 -> EOF 3.
        {
            SelectRecordsetObject q0d1 = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT Code FROM Groups WHERE [Group]='Banks'", 2)));
            Assert.Equal(1, Int32Value(Ok(Get(q0d1, "RecordCount"))));
            List<(string Code, int Count)> seen = [];
            while (!BoolValue(Ok(Get(q0d1, "EOF"))))
            {
                string code = TakeBstr(InvokeByName(q0d1, "Collect", InvokeKind.PropertyGet, I4Var(0)));
                int rc = Int32Value(Ok(Get(q0d1, "RecordCount")));
                seen.Add((code, rc));
                Ok(Method(q0d1, "MoveNext"));
            }
            Assert.Equal([("ABG.JO", 1), ("NED.JO", 2), ("SBK.JO", 3)], seen);
            Assert.Equal(3, Int32Value(Ok(Get(q0d1, "RecordCount"))));
            Ok(Method(q0d1, "Close"));
        }

        // q0s1: unordered WHERE-filtered MDB snapshot -> 1 at open, MoveLast(0) -> 3.
        {
            SelectRecordsetObject q0s1 = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT Code FROM Groups WHERE [Group]='Banks'", 4)));
            Assert.Equal(1, Int32Value(Ok(Get(q0s1, "RecordCount"))));
            Ok(Method(q0s1, "MoveLast", 0));
            Assert.Equal(3, Int32Value(Ok(Get(q0s1, "RecordCount"))));
            Ok(Method(q0s1, "Close"));
        }

        // q1d1/q1d2/q1s1: WHERE + ORDER BY on unindexed MDB table -> 3 at open, GetRows(3) & GetRows(10000).
        const string Q1 = "SELECT Code FROM Groups WHERE [Group]='Banks' ORDER BY Code ASC";
        foreach (int type in new[] { 2, 4 })
        {
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", Q1, type)));
            Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "MoveLast", 0));
            Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
            Assert.Equal(["ABG.JO", "NED.JO", "SBK.JO"], ReadSingleColumnSafeArray(Method(rs, "GetRows", 3)));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(3, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(["ABG.JO", "NED.JO", "SBK.JO"], ReadSingleColumnSafeArray(Method(rs, "GetRows", 10_000)));
            Ok(Method(rs, "Close"));
        }

        // q1d2 walk loop: RecordCount stays 3 on every row and EOF.
        {
            SelectRecordsetObject q1d2 = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", Q1, 2)));
            Assert.Equal(3, Int32Value(Ok(Get(q1d2, "RecordCount"))));
            List<(string Code, int Count)> seen = [];
            while (!BoolValue(Ok(Get(q1d2, "EOF"))))
            {
                seen.Add((TakeBstr(InvokeByName(q1d2, "Collect", InvokeKind.PropertyGet, I4Var(0))), Int32Value(Ok(Get(q1d2, "RecordCount")))));
                Ok(Method(q1d2, "MoveNext"));
            }
            Assert.Equal([("ABG.JO", 3), ("NED.JO", 3), ("SBK.JO", 3)], seen);
            Assert.Equal(3, Int32Value(Ok(Get(q1d2, "RecordCount"))));
            Ok(Method(q1d2, "MoveFirst"));
            Assert.Equal(["ABG.JO", "NED.JO", "SBK.JO"], ReadSingleColumnSafeArray(Method(q1d2, "GetRows", 10_000)));
            Ok(Method(q1d2, "Close"));
        }

        // q2d1/q2d2/q2s1: SELECT DISTINCT [Group] FROM Groups (dynaset 2 & snapshot 4) -> 4 at open, during walk, GetRows(4) & GetRows(10000).
        const string Q2 = "SELECT DISTINCT [Group] FROM Groups";
        string[] expectedGroups = ["AllShares", "Banks", "Gold", "Retail"];
        foreach (int type in new[] { 2, 4 })
        {
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", Q2, type)));
            Assert.Equal(4, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "MoveLast", 0));
            Assert.Equal(4, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(expectedGroups, ReadSingleColumnSafeArray(Method(rs, "GetRows", 4)));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(expectedGroups, ReadSingleColumnSafeArray(Method(rs, "GetRows", 10_000)));
            Ok(Method(rs, "Close"));
        }
        {
            SelectRecordsetObject q2d2 = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", Q2, 2)));
            List<(string Group, int Count)> seen = [];
            while (!BoolValue(Ok(Get(q2d2, "EOF"))))
            {
                seen.Add((TakeBstr(InvokeByName(q2d2, "Collect", InvokeKind.PropertyGet, I4Var(0))), Int32Value(Ok(Get(q2d2, "RecordCount")))));
                Ok(Method(q2d2, "MoveNext"));
            }
            Assert.Equal([("AllShares", 4), ("Banks", 4), ("Gold", 4), ("Retail", 4)], seen);
            Assert.Equal(4, Int32Value(Ok(Get(q2d2, "RecordCount"))));
            Ok(Method(q2d2, "Close"));
        }

        // q3d1/q3d2/q3s1: SELECT DISTINCT [Group] FROM Groups WHERE [Code]='NED.JO' ORDER BY [Group] ASC -> 2 at open & walk, GetRows(2) & GetRows(10000).
        const string Q3 = "SELECT DISTINCT [Group] FROM Groups WHERE [Code]='NED.JO' ORDER BY [Group] ASC";
        foreach (int type in new[] { 2, 4 })
        {
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", Q3, type)));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "MoveLast", 0));
            Assert.Equal(2, Int32Value(Ok(Get(rs, "RecordCount"))));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(["AllShares", "Banks"], ReadSingleColumnSafeArray(Method(rs, "GetRows", 2)));
            Ok(Method(rs, "MoveFirst"));
            Assert.Equal(["AllShares", "Banks"], ReadSingleColumnSafeArray(Method(rs, "GetRows", 10_000)));
            Ok(Method(rs, "Close"));
        }

        // q4d1/q4s1: empty SELECT DISTINCT -> BOF=True, EOF=True, RecordCount=0; MoveLast(0)/MoveFirst/GetRows(1)/GetRows(10000) fail 3021 without IErrorInfo.
        const string Q4 = "SELECT DISTINCT [Group] FROM Groups WHERE [Code]='NOPE'";
        foreach (int type in new[] { 2, 4 })
        {
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", Q4, type)));
            Assert.True(BoolValue(Ok(Get(rs, "BOF"))));
            Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
            Assert.Equal(0, Int32Value(Ok(Get(rs, "RecordCount"))));
            AssertRawDaoError(InvokeByName(rs, "MoveLast", InvokeKind.Method, I4Var(0)), 3021, "DAO.Recordset", "No current record.", expectedErrorInfo: false);
            Assert.Equal(0, Int32Value(Ok(Get(rs, "RecordCount"))));
            AssertRawDaoError(InvokeByName(rs, "MoveFirst", InvokeKind.Method), 3021, "DAO.Recordset", "No current record.", expectedErrorInfo: false);
            AssertRawDaoError(InvokeByName(rs, "GetRows", InvokeKind.Method, I4Var(1)), 3021, "DAO.Recordset", "No current record.", expectedErrorInfo: false);
            AssertRawDaoError(InvokeByName(rs, "GetRows", InvokeKind.Method, I4Var(10_000)), 3021, "DAO.Recordset", "No current record.", expectedErrorInfo: false);
            Ok(Method(rs, "Close"));
        }

        Ok(Method(mdb, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. Negative-boundary checks: unrecorded neighbours stay refused by name
    // -------------------------------------------------------------------------

    [Fact]
    public void NegativeBoundaries_UnrecordedNeighboursStayRefusedByName()
    {
        string mdbPath = CreateGroupsFixture(jet4Mdb: true);
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject mdb = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", mdbPath, false, false)));

        NativeVariant vCode = BstrVar("Code");
        NativeVariant vVal = BstrVar("VAL");
        NativeVariant vExtra = BstrVar("EXTRA");
        try
        {
            // Table-opened dynaset (2) without Edit fails 3020, forward-only (8) fails 3027 (DAO.Field, no IErrorInfo;
            // evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-mdb calls 28, 95); MoveLast(1) stays refused.
            RecordsetObject tblDyn = Recover<RecordsetObject>(Ok(Method(mdb, "OpenRecordset", "Groups", 2)));
            Failure tblDynPut = Fail(Put(tblDyn, "Collect", "Code", "X"));
            Assert.Equal(3020, tblDynPut.Number);
            Assert.Equal("DAO.Field", tblDynPut.Source);
            Assert.False(tblDynPut.PublishesErrorInfo);
            Assert.Equal(FailureKind.NotImplemented, Fail(Method(tblDyn, "MoveLast", 1)).Kind);
            Ok(Method(tblDyn, "Close"));

            RecordsetObject tblFwd = Recover<RecordsetObject>(Ok(Method(mdb, "OpenRecordset", "Groups", 8)));
            Failure tblFwdPut = Fail(Put(tblFwd, "Collect", "Code", "X"));
            Assert.Equal(3027, tblFwdPut.Number);
            Assert.Equal("DAO.Field", tblFwdPut.Source);
            Assert.False(tblFwdPut.PublishesErrorInfo);
            Assert.Equal(FailureKind.NotImplemented, Fail(Method(tblFwd, "MoveLast", 1)).Kind);
            Ok(Method(tblFwd, "Close"));

            // SELECT forward-only (8) reports 1 at open (evidence/r-q117-dao-count-and-positions/plain-mdb),
            // Collect put fails 3027 DAO.Field without IErrorInfo (evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-mdb call 40);
            // r-q124-getrows-ceiling: exact 3035 threshold (178_956_971) and shrunk middle-band GetRows(65_537) / GetRows(301).
            SelectRecordsetObject selFwd = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT Code FROM Groups", 8)));
            Failure selFwdPut = Fail(Put(selFwd, "Collect", "Code", "X"));
            Assert.Equal(3027, selFwdPut.Number);
            Assert.Equal("DAO.Field", selFwdPut.Source);
            Assert.False(selFwdPut.PublishesErrorInfo);
            Assert.Equal(FailureKind.NotImplemented, Fail(Method(selFwd, "MoveLast", 1)).Kind);
            Assert.Equal(1, Int32Value(Ok(Get(selFwd, "RecordCount"))));
            Failure selFwd3035 = Fail(Method(selFwd, "GetRows", 178_956_971));
            Assert.Equal(FailureKind.Dao, selFwd3035.Kind);
            Assert.Equal(3035, selFwd3035.Number);
            using (OwnedVariant fwdGrid = Ok(Method(selFwd, "GetRows", 65_537)).Value!)
            {
                Assert.Equal(1, SafeArrays.Shape(fwdGrid.Pointer->Pointer)[0].Count);
                Assert.True(SafeArrays.Shape(fwdGrid.Pointer->Pointer)[1].Count > 0);
            }
            Ok(Method(selFwd, "Close"));

            SelectRecordsetObject selOpt256 = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT DISTINCT [Group] FROM Groups", 4, 256)));
            Ok(Method(selOpt256, "MoveNext"));
            AssertNotModelled(Get(selOpt256, "RecordCount"), "NotModelled.QueryRecordCount.ForwardOnlyOption");
            Failure selOpt3035 = Fail(Method(selOpt256, "GetRows", 178_956_971));
            Assert.Equal(FailureKind.Dao, selOpt3035.Kind);
            Assert.Equal(3035, selOpt3035.Number);
            using (OwnedVariant optGrid = Ok(Method(selOpt256, "GetRows", 301)).Value!)
            {
                Assert.Equal(1, SafeArrays.Shape(optGrid.Pointer->Pointer)[0].Count);
                Assert.True(SafeArrays.Shape(optGrid.Pointer->Pointer)[1].Count > 0);
            }
            Ok(Method(selOpt256, "Close"));

            // SELECT dynaset expression column Collect put fails 3020 without Edit and 3164 during Edit
            // (DAO.Field, no IErrorInfo; evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-mdb calls 181, 184).
            SelectRecordsetObject selExpr = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT Code, Code & '!' AS Tagged FROM Groups", 2)));
            Failure selExprNoEdit = Fail(Put(selExpr, "Collect", "Tagged", "X"));
            Assert.Equal(3020, selExprNoEdit.Number);
            Assert.Equal("DAO.Field", selExprNoEdit.Source);
            Assert.False(selExprNoEdit.PublishesErrorInfo);
            Ok(Method(selExpr, "Edit"));
            Failure selExprEdit = Fail(Put(selExpr, "Collect", "Tagged", "X"));
            Assert.Equal(3164, selExprEdit.Number);
            Assert.Equal("DAO.Field", selExprEdit.Source);
            Assert.False(selExprEdit.PublishesErrorInfo);
            Ok(Method(selExpr, "CancelUpdate"));
            Ok(Method(selExpr, "Close"));

            // Multi-column unindexed MDB SELECT DISTINCT is eager full at open (evidence/r-q117-dao-count-and-positions/summary-mdb).
            SelectRecordsetObject multiDistinct = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT DISTINCT Code, [Group] FROM Groups", 2)));
            Assert.True(Int32Value(Ok(Get(multiDistinct, "RecordCount"))) > 0);
            Ok(Method(multiDistinct, "Close"));

            // 1-arg Fields PropertyPut on SELECT Recordset stays refused (only table-type 1 is recorded).
            SelectRecordsetObject sel1Arg = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT Code FROM Groups", 2)));
            RawInvokeOutcome sel1ArgPut = InvokeRaw(sel1Arg, 0, InvokeKind.PropertyPut, vCode);
            Assert.Equal(HResults.DISP_E_EXCEPTION, sel1ArgPut.HResult);
            Assert.Equal(HResults.E_NOTIMPL, sel1ArgPut.Scode);
            Ok(Method(sel1Arg, "Close"));

            // Fields PropertyPut with 3 arguments stays refused (E_NOTIMPL).
            RecordsetObject tbl = Recover<RecordsetObject>(Ok(Method(mdb, "OpenRecordset", "Groups", 1)));
            RawInvokeOutcome threeArgPut = InvokeRaw(tbl, 0, InvokeKind.PropertyPut, vCode, vVal, vExtra);
            Assert.Equal(HResults.DISP_E_EXCEPTION, threeArgPut.HResult);
            Assert.Equal(HResults.E_NOTIMPL, threeArgPut.Scode);
            Ok(Method(tbl, "Close"));

            // Other read-only collections (Database.TableDefs) keep WrongInvokeKindFailure (3001 from DAO.Database).
            AssertRawDaoError(
                InvokeByName(mdb, "TableDefs", InvokeKind.PropertyPut, vCode, vVal),
                3001, "DAO.Database", "Invalid argument.", expectedErrorInfo: true);

            // Jet 4 MDB GROUP BY, UNION, and TOP RecordCount match ACCDB (evidence/r-q117-dao-count-and-positions/summary-mdb, join-union-pivot-mdb).
            foreach ((string sql, int expectedOpenCount) in new (string, int)[]
            {
                ("SELECT [Group], Count(*) AS C FROM Groups GROUP BY [Group] ORDER BY [Group]", 4),
                ("SELECT Code FROM Groups WHERE [Group]='Banks' UNION SELECT Code FROM Groups WHERE [Group]='Gold'", 5),
                ("SELECT TOP 2 Code FROM Groups ORDER BY Code", 1),
            })
            {
                SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", sql, 2)));
                Assert.Equal(expectedOpenCount, Int32Value(Ok(Get(rs, "RecordCount"))));
                Ok(Method(rs, "Close"));
            }

            // r-q124-getrows-ceiling: exact 3035 ceilings and shrunk middle-band GetRows(65_537) on MDB.
            SelectRecordsetObject oneCol = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT Code FROM Groups", 2)));
            Failure one3035 = Fail(Method(oneCol, "GetRows", 178_956_971));
            Assert.Equal(FailureKind.Dao, one3035.Kind);
            Assert.Equal(3035, one3035.Number);
            using (OwnedVariant oneGrid = Ok(Method(oneCol, "GetRows", 65_537)).Value!)
            {
                Assert.Equal(1, SafeArrays.Shape(oneGrid.Pointer->Pointer)[0].Count);
                Assert.True(SafeArrays.Shape(oneGrid.Pointer->Pointer)[1].Count > 0);
            }
            Ok(Method(oneCol, "Close"));

            SelectRecordsetObject threeCol = Recover<SelectRecordsetObject>(Ok(Method(mdb, "OpenRecordset", "SELECT Code, [Group], Code AS C2 FROM Groups", 2)));
            Failure three3035 = Fail(Method(threeCol, "GetRows", 59_652_324));
            Assert.Equal(FailureKind.Dao, three3035.Kind);
            Assert.Equal(3035, three3035.Number);
            using (OwnedVariant threeGrid = Ok(Method(threeCol, "GetRows", 65_537)).Value!)
            {
                Assert.Equal(3, SafeArrays.Shape(threeGrid.Pointer->Pointer)[0].Count);
                Assert.True(SafeArrays.Shape(threeGrid.Pointer->Pointer)[1].Count > 0);
            }
            Ok(Method(threeCol, "Close"));
        }
        finally
        {
            FreeVar(ref vCode);
            FreeVar(ref vVal);
            FreeVar(ref vExtra);
        }

        Ok(Method(mdb, "Close"));

        // Read-only table-type Collect put fails 3020 from DAO.Field without IErrorInfo
        // (evidence/r-q127-dao-ado-cursor/dao-collect-put-edit-mdb call 10).
        DatabaseObject mdbRo = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", mdbPath, false, true)));
        RecordsetObject tblRo = Recover<RecordsetObject>(Ok(Method(mdbRo, "OpenRecordset", "Groups", 1)));
        Failure tblRoPut = Fail(Put(tblRo, "Collect", "Code", "X"));
        Assert.Equal(3020, tblRoPut.Number);
        Assert.Equal("DAO.Field", tblRoPut.Source);
        Assert.False(tblRoPut.PublishesErrorInfo);
        Ok(Method(tblRo, "Close"));
        Ok(Method(mdbRo, "Close"));
    }
}
