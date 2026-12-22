using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoEnumVariant = CalcDb.Com.Ado.AdoEnumVariant;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 163 Track 1 — Adversarial out-of-order COM lifetime &amp; chained <c>For Each</c> fuzzer across every DAO
/// and ADO parent→collection→item chain (II-13 §4, W-08, W-09, R-DAO-1, R-ADO-1).
/// <para>
/// Exercises transient-parent release before <c>IEnumVARIANT::Next</c>, <c>Skip</c>/<c>Reset</c>/<c>Clone</c>,
/// parent-closed-mid-enumeration, and forward/reverse/interleaved item &amp; enumerator release orders, asserting
/// zero crashes, zero <see cref="ModuleLifetime.LifecycleViolations"/>, and zero leaked COM wrappers.
/// </para>
/// </summary>
[Collection("ModuleLifetimeViolations")]
public sealed unsafe class ComAdversarialLifetimeSweepTests : ComManagedTestBase
{
    private static int s_nextFreshHost = 0x0A65_9900;

    private enum ReleaseOrder
    {
        ForwardEnumLast,
        ReverseEnumFirst,
        InterleavedEnumMiddle,
    }

    private static int GetDispId(nint dispatchPtr, string name)
    {
        fixed (char* pName = name)
        {
            char* ptr = pName;
            int dispId = 0;
            int hr = ((delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)(*(nint**)dispatchPtr)[5])(
                dispatchPtr, (Guid*)null, &ptr, 1, 1033, &dispId);
            Assert.Equal(HResults.S_OK, hr);
            return dispId;
        }
    }

    private static nint InvokeGetDispatch(nint dispatchPtr, string memberName)
    {
        int dispId = GetDispId(dispatchPtr, memberName);
        DispParams dp = default;
        NativeVariant res = default;
        ExcepInfo ei = default;
        uint argErr = 0;
        Guid empty = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dispatchPtr)[6])(
            dispatchPtr, dispId, &empty, 1033, (ushort)InvokeKind.PropertyGet, &dp, &res, &ei, &argErr);
        string errDesc = ei.Description != 0 ? Marshal.PtrToStringBSTR(ei.Description) : "";
        FreeExcepInfo(ref ei);
        Assert.True(hr == HResults.S_OK, $"InvokeGetDispatch({memberName}) failed 0x{unchecked((uint)hr):X8}: {errDesc}");
        Assert.Equal((ushort)VarType.Dispatch, res.Vt);
        Assert.NotEqual(0, res.Pointer);
        return res.Pointer;
    }

    private static nint InvokeItemByName(nint collectionPtr, string key)
    {
        int dispId = GetDispId(collectionPtr, "Item");
        NativeVariant arg = default;
        arg.Vt = (ushort)VarType.Bstr;
        arg.Pointer = Marshal.StringToBSTR(key);
        try
        {
            DispParams dp = new() { Args = (nint)(&arg), ArgCount = 1 };
            NativeVariant res = default;
            ExcepInfo ei = default;
            uint argErr = 0;
            Guid empty = Guid.Empty;
            int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)collectionPtr)[6])(
                collectionPtr, dispId, &empty, 1033, (ushort)InvokeKind.PropertyGet, &dp, &res, &ei, &argErr);
            FreeExcepInfo(ref ei);
            Assert.Equal(HResults.S_OK, hr);
            Assert.Equal((ushort)VarType.Dispatch, res.Vt);
            Assert.NotEqual(0, res.Pointer);
            return res.Pointer;
        }
        finally
        {
            Marshal.FreeBSTR(arg.Pointer);
        }
    }

    private static nint InvokeItemByIndex(nint collectionPtr, int index)
    {
        int dispId = GetDispId(collectionPtr, "Item");
        NativeVariant arg = default;
        arg.Vt = (ushort)VarType.I4;
        *(int*)&arg.Int64 = index;
        DispParams dp = new() { Args = (nint)(&arg), ArgCount = 1 };
        NativeVariant res = default;
        ExcepInfo ei = default;
        uint argErr = 0;
        Guid empty = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)collectionPtr)[6])(
            collectionPtr, dispId, &empty, 1033, (ushort)InvokeKind.PropertyGet, &dp, &res, &ei, &argErr);
        FreeExcepInfo(ref ei);
        Assert.Equal(HResults.S_OK, hr);
        Assert.Equal((ushort)VarType.Dispatch, res.Vt);
        Assert.NotEqual(0, res.Pointer);
        return res.Pointer;
    }

    private static int InvokeGetInt32(nint dispatchPtr, string memberName)
    {
        int dispId = GetDispId(dispatchPtr, memberName);
        DispParams dp = default;
        NativeVariant res = default;
        ExcepInfo ei = default;
        uint argErr = 0;
        Guid empty = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dispatchPtr)[6])(
            dispatchPtr, dispId, &empty, 1033, (ushort)InvokeKind.PropertyGet, &dp, &res, &ei, &argErr);
        FreeExcepInfo(ref ei);
        Assert.Equal(HResults.S_OK, hr);
        return (VarType)res.Vt switch
        {
            VarType.I2 => (short)res.Int64,
            VarType.I4 => (int)res.Int64,
            _ => throw new InvalidOperationException($"Expected I2/I4 for {memberName}, got {(VarType)res.Vt}"),
        };
    }

    private static string TryReadStringProperty(nint dispatchPtr, string memberName)
    {
        int dispId = GetDispId(dispatchPtr, memberName);
        DispParams dp = default;
        NativeVariant res = default;
        ExcepInfo ei = default;
        uint argErr = 0;
        Guid empty = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)dispatchPtr)[6])(
            dispatchPtr, dispId, &empty, 1033, (ushort)InvokeKind.PropertyGet, &dp, &res, &ei, &argErr);
        FreeExcepInfo(ref ei);
        if (hr != HResults.S_OK)
        {
            return $"<hr=0x{unchecked((uint)hr):X8}>";
        }
        if ((VarType)res.Vt == VarType.Bstr)
        {
            string s = res.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(res.Pointer);
            if (res.Pointer != 0) Marshal.FreeBSTR(res.Pointer);
            return s;
        }
        return $"<vt={(VarType)res.Vt}>";
    }

    private static nint OpenEnumVariant(nint collectionPtr)
    {
        int dispId = GetDispId(collectionPtr, "_NewEnum");
        DispParams dp = default;
        NativeVariant res = default;
        ExcepInfo ei = default;
        uint argErr = 0;
        Guid empty = Guid.Empty;
        int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)(*(nint**)collectionPtr)[6])(
            collectionPtr, dispId, &empty, 1033, (ushort)InvokeKind.Method, &dp, &res, &ei, &argErr);
        FreeExcepInfo(ref ei);
        Assert.Equal(HResults.S_OK, hr);
        Assert.Equal((ushort)VarType.Unknown, res.Vt);
        nint unk = res.Pointer;
        Assert.NotEqual(0, unk);
        Guid iidEnum = DaoEnumVariant.IidEnumVariant;
        nint pEnum = 0;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unk)[0])(unk, &iidEnum, &pEnum));
        Marshal.Release(unk);
        Assert.NotEqual(0, pEnum);
        return pEnum;
    }

    private static void FreeExcepInfo(ref ExcepInfo ei)
    {
        if (ei.Source != 0) Bstrs.Free(ei.Source);
        if (ei.Description != 0) Bstrs.Free(ei.Description);
        if (ei.HelpFile != 0) Bstrs.Free(ei.HelpFile);
        ei = default;
    }

    /// <summary>
    /// Enumerates all items from <paramref name="pEnum"/> AFTER every transient parent and collection wrapper has
    /// already been released, exercises <c>Clone</c>/<c>Reset</c>/<c>Skip</c>, reads <paramref name="itemProp"/> on
    /// every yielded item, and releases all items and enumerators in the requested adversarial order.
    /// </summary>
    private static List<string> ExhaustAndReleaseEnum(nint pEnum, string itemProp, ReleaseOrder order, int expectedMinCount)
    {
        List<nint> items = [];
        List<string> labels = [];

        // 1. Enumerate everything via Next(1)
        while (true)
        {
            NativeVariant v = default;
            uint fetched = 0;
            int hr = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)pEnum)[3])(pEnum, 1, &v, &fetched);
            if (hr == HResults.S_FALSE)
            {
                Assert.Equal(0u, fetched);
                break;
            }
            Assert.Equal(HResults.S_OK, hr);
            Assert.Equal(1u, fetched);
            Assert.Equal((ushort)VarType.Dispatch, v.Vt);
            Assert.NotEqual(0, v.Pointer);
            items.Add(v.Pointer);
            labels.Add(TryReadStringProperty(v.Pointer, itemProp));
        }
        Assert.True(items.Count >= expectedMinCount, $"Expected at least {expectedMinCount} enumerated items, got {items.Count}.");

        // 2. Reset, Clone, Skip(1) on clone, release clone
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int>)(*(nint**)pEnum)[5])(pEnum));
        nint pClone = 0;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)(*(nint**)pEnum)[6])(pEnum, &pClone));
        Assert.NotEqual(0, pClone);
        if (items.Count > 0)
        {
            int skipHr = ((delegate* unmanaged<nint, uint, int>)(*(nint**)pClone)[4])(pClone, 1);
            Assert.Equal(HResults.S_OK, skipHr);
        }
        Marshal.Release(pClone);

        // 3. Re-read properties on items BEFORE releasing (verifies none were invalidated prematurely)
        for (int i = 0; i < items.Count; i++)
        {
            _ = TryReadStringProperty(items[i], itemProp);
        }

        // 4. Release items + pEnum in the requested adversarial order
        switch (order)
        {
            case ReleaseOrder.ForwardEnumLast:
                foreach (nint item in items)
                {
                    Marshal.Release(item);
                }
                Marshal.Release(pEnum);
                break;

            case ReleaseOrder.ReverseEnumFirst:
                Marshal.Release(pEnum);
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    // Re-read item after enumerator (which held the last ref to the collection) was released!
                    _ = TryReadStringProperty(items[i], itemProp);
                    Marshal.Release(items[i]);
                }
                break;

            case ReleaseOrder.InterleavedEnumMiddle:
                for (int i = 0; i < items.Count; i += 2)
                {
                    Marshal.Release(items[i]);
                }
                Marshal.Release(pEnum);
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    if ((i & 1) == 1)
                    {
                        _ = TryReadStringProperty(items[i], itemProp);
                        Marshal.Release(items[i]);
                    }
                }
                break;
        }

        return labels;
    }

    /// <summary>
    /// Releases a sequence of transient COM pointers in reverse order (mimicking VBA temporary expression teardown).
    /// </summary>
    private static void ReleaseAll(params nint[] ptrs)
    {
        for (int i = ptrs.Length - 1; i >= 0; i--)
        {
            if (ptrs[i] != 0)
            {
                Marshal.Release(ptrs[i]);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 1. DAO Adversarial Transient-Parent For Each & Out-of-Order Lifetime Fuzzer
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dao_Adversarial_TransientParent_ForEach_And_OutOfOrder_Release_Sweep(bool isMdb)
    {
        long violationsBefore = ModuleLifetime.LifecycleViolations;
        string path = TempPath(isMdb ? ".mdb" : ".accdb");
        int version = isMdb ? DbVersion40 : DbVersion120;

        // Build rich fixture with tables, indexes, relation, saved Select & Parameter queries, and rows.
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject seed = CreateDaoDatabase(path, version, DbLangGeneral, eng);
        Ok(Method(seed, "Execute", "CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, Code TEXT(20), Val LONG)", 128));
        Ok(Method(seed, "Execute", "CREATE UNIQUE INDEX IX_Code ON Parent (Code)", 128));
        Ok(Method(seed, "Execute", "CREATE TABLE Child (CID LONG CONSTRAINT PK_Child PRIMARY KEY, PID LONG CONSTRAINT FK_PC REFERENCES Parent (ID))", 128));
        Ok(Method(seed, "Execute", "INSERT INTO Parent (ID, Code, Val) VALUES (1, 'A', 10)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO Parent (ID, Code, Val) VALUES (2, 'B', 20)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO Child (CID, PID) VALUES (100, 1)", 128));
        _ = Ok(Method(seed, "CreateQueryDef", "QSel", "SELECT ID, Code, Val FROM Parent ORDER BY ID"));
        _ = Ok(Method(seed, "CreateQueryDef", "QParam", "PARAMETERS [pMin] LONG, [pTag] TEXT(20); SELECT ID, Code FROM Parent WHERE Val >= [pMin] AND Code <> [pTag]"));
        Ok(Method(seed, "Close"));

        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, eng);
        nint pEng = eng.Head(0);
        nint pDb = db.Head(0);

        // Trigger a real DAO error so DBEngine.Errors has an item to enumerate.
        CallResult errRes = Method(db, "Execute", "SELECT * FROM NoSuchTableForSweep", 128);
        Assert.NotNull(errRes.Failure);

        foreach (ReleaseOrder order in new[] { ReleaseOrder.ForwardEnumLast, ReleaseOrder.ReverseEnumFirst, ReleaseOrder.InterleavedEnumMiddle })
        {
            // 1. TableDefs("Parent").Indexes — release TableDefs, TableDef, Indexes BEFORE Next
            {
                nint pTds = InvokeGetDispatch(pDb, "TableDefs");
                nint pTd = InvokeItemByName(pTds, "Parent");
                nint pIxs = InvokeGetDispatch(pTd, "Indexes");
                nint pEnum = OpenEnumVariant(pIxs);
                ReleaseAll(pTds, pTd, pIxs);
                List<string> names = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 2);
                Assert.Contains("PK_Parent", names);
                Assert.Contains("IX_Code", names);
            }

            // 2. TableDefs("Parent").Fields — release TableDefs, TableDef, Fields BEFORE Next
            {
                nint pTds = InvokeGetDispatch(pDb, "TableDefs");
                nint pTd = InvokeItemByName(pTds, "Parent");
                nint pFlds = InvokeGetDispatch(pTd, "Fields");
                nint pEnum = OpenEnumVariant(pFlds);
                ReleaseAll(pTds, pTd, pFlds);
                List<string> names = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 3);
                Assert.Equal(["ID", "Code", "Val"], names);
            }

            // 3. TableDefs("Parent").Properties — release TableDefs, TableDef, Properties BEFORE Next
            {
                nint pTds = InvokeGetDispatch(pDb, "TableDefs");
                nint pTd = InvokeItemByName(pTds, "Parent");
                nint pProps = InvokeGetDispatch(pTd, "Properties");
                nint pEnum = OpenEnumVariant(pProps);
                ReleaseAll(pTds, pTd, pProps);
                _ = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 5);
            }

            // 4. TableDefs("Parent").Indexes("PK_Parent").Fields — 4-deep transient chain released BEFORE Next
            {
                nint pTds = InvokeGetDispatch(pDb, "TableDefs");
                nint pTd = InvokeItemByName(pTds, "Parent");
                nint pIxs = InvokeGetDispatch(pTd, "Indexes");
                nint pIx = InvokeItemByName(pIxs, "PK_Parent");
                nint pIxFlds = InvokeGetDispatch(pIx, "Fields");
                nint pEnum = OpenEnumVariant(pIxFlds);
                ReleaseAll(pTds, pTd, pIxs, pIx, pIxFlds);
                List<string> names = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 1);
                Assert.Equal(["ID"], names);
            }

            // 5. TableDefs("Parent").Fields("Code").Properties — 4-deep transient chain released BEFORE Next
            {
                nint pTds = InvokeGetDispatch(pDb, "TableDefs");
                nint pTd = InvokeItemByName(pTds, "Parent");
                nint pFlds = InvokeGetDispatch(pTd, "Fields");
                nint pFld = InvokeItemByName(pFlds, "Code");
                nint pProps = InvokeGetDispatch(pFld, "Properties");
                nint pEnum = OpenEnumVariant(pProps);
                ReleaseAll(pTds, pTd, pFlds, pFld, pProps);
                _ = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 5);
            }

            // 6. QueryDefs("QParam").Parameters — release QueryDefs, QueryDef, Parameters BEFORE Next
            {
                nint pQds = InvokeGetDispatch(pDb, "QueryDefs");
                nint pQd = InvokeItemByName(pQds, "QParam");
                nint pParams = InvokeGetDispatch(pQd, "Parameters");
                nint pEnum = OpenEnumVariant(pParams);
                ReleaseAll(pQds, pQd, pParams);
                List<string> names = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 2);
                Assert.Contains("[pMin]", names);
                Assert.Contains("[pTag]", names);
            }

            // 7. QueryDefs("QSel").Fields — release QueryDefs, QueryDef, Fields BEFORE Next
            {
                nint pQds = InvokeGetDispatch(pDb, "QueryDefs");
                nint pQd = InvokeItemByName(pQds, "QSel");
                nint pFlds = InvokeGetDispatch(pQd, "Fields");
                nint pEnum = OpenEnumVariant(pFlds);
                ReleaseAll(pQds, pQd, pFlds);
                List<string> names = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 3);
                Assert.Equal(["ID", "Code", "Val"], names);
            }

            // 8. Relations("FK_PC").Fields — release Relations, Relation, Fields BEFORE Next
            {
                nint pRels = InvokeGetDispatch(pDb, "Relations");
                nint pRel = InvokeItemByName(pRels, "FK_PC");
                nint pRFlds = InvokeGetDispatch(pRel, "Fields");
                nint pEnum = OpenEnumVariant(pRFlds);
                ReleaseAll(pRels, pRel, pRFlds);
                List<string> names = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 1);
                Assert.Equal(["ID"], names);
            }

            // 9. Database.Properties — release Properties BEFORE Next
            {
                nint pProps = InvokeGetDispatch(pDb, "Properties");
                nint pEnum = OpenEnumVariant(pProps);
                ReleaseAll(pProps);
                _ = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 5);
            }

            // 10. Workspace.Databases — release Workspaces, Workspace, Databases BEFORE Next
            {
                nint pWss = InvokeGetDispatch(pEng, "Workspaces");
                nint pWs = InvokeItemByIndex(pWss, 0);
                nint pDbs = InvokeGetDispatch(pWs, "Databases");
                nint pEnum = OpenEnumVariant(pDbs);
                ReleaseAll(pWss, pWs, pDbs);
                _ = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 1);
            }

            // 11. DBEngine.Workspaces — release Workspaces BEFORE Next
            {
                nint pWss = InvokeGetDispatch(pEng, "Workspaces");
                nint pEnum = OpenEnumVariant(pWss);
                ReleaseAll(pWss);
                _ = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 1);
            }

            // 12. DBEngine.Errors — release Errors BEFORE Next
            {
                nint pErrs = InvokeGetDispatch(pEng, "Errors");
                nint pEnum = OpenEnumVariant(pErrs);
                ReleaseAll(pErrs);
                _ = ExhaustAndReleaseEnum(pEnum, "Description", order, expectedMinCount: 1);
            }

            // 13. Database.Containers("Tables").Documents — release Containers, Container, Documents BEFORE Next
            {
                nint pCts = InvokeGetDispatch(pDb, "Containers");
                nint pCt = InvokeItemByName(pCts, "Tables");
                nint pDocs = InvokeGetDispatch(pCt, "Documents");
                nint pEnum = OpenEnumVariant(pDocs);
                ReleaseAll(pCts, pCt, pDocs);
                List<string> names = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 2);
                Assert.Contains("Parent", names);
            }

            // 14. Recordset.Fields + Recordset.Fields("Code").Properties across Table(1), Dynaset(2), Snapshot(4), SELECT(2/4)
            foreach ((string src, int rsType) in new[] { ("Parent", 1), ("Parent", 2), ("Parent", 4), ("SELECT ID, Code, Val FROM Parent ORDER BY ID", 2), ("SELECT ID, Code, Val FROM Parent ORDER BY ID", 4) })
            {
                DispatchObject rsObj = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", src, rsType)));
                nint pRs = rsObj.Head(0);

                // Recordset.Fields transient release
                nint pFlds = InvokeGetDispatch(pRs, "Fields");
                nint pEnumF = OpenEnumVariant(pFlds);
                ReleaseAll(pFlds);
                List<string> fNames = ExhaustAndReleaseEnum(pEnumF, "Name", order, expectedMinCount: 3);
                Assert.Equal(["ID", "Code", "Val"], fNames);

                // Recordset.Fields("Code").Properties transient release (writable-DB SELECT snapshot base-col is NotModelled)
                if (!(src.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && rsType == 4))
                {
                    nint pFlds2 = InvokeGetDispatch(pRs, "Fields");
                    nint pFld = InvokeItemByName(pFlds2, "Code");
                    nint pProps = InvokeGetDispatch(pFld, "Properties");
                    nint pEnumP = OpenEnumVariant(pProps);
                    ReleaseAll(pFlds2, pFld, pProps);
                    _ = ExhaustAndReleaseEnum(pEnumP, "Name", order, expectedMinCount: 5);
                }

                Ok(Method(rsObj, "Close"));
            }
        }

        // 15. Mid-enumeration parent Close + Release (verifies clean 3420 / 0x800A0D5C without crash or LifecycleViolations)
        {
            DatabaseObject tempDb = OpenDaoPath(path, exclusive: false, readOnly: false, eng);
            nint pTempDb = tempDb.Head(0);
            nint pTds = InvokeGetDispatch(pTempDb, "TableDefs");
            nint pTd = InvokeItemByName(pTds, "Parent");
            nint pIxs = InvokeGetDispatch(pTd, "Indexes");
            nint pEnum = OpenEnumVariant(pIxs);
            ReleaseAll(pTds, pTd, pIxs);

            // Fetch 1 item, then Close tempDb before fetching next item
            NativeVariant first = default;
            uint fetched = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)pEnum)[3])(pEnum, 1, &first, &fetched));
            Assert.Equal(1u, fetched);
            Ok(Method(tempDb, "Close"));

            NativeVariant second = default;
            int hrAfterClose = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)pEnum)[3])(pEnum, 1, &second, &fetched);
            Assert.Equal(unchecked((int)0x800A0D5C), hrAfterClose);

            // Release enumerator before the first yielded item, then release the yielded item
            Marshal.Release(pEnum);
            Marshal.Release(first.Pointer);
        }

        // 16. Deep root-released-first adversarial chains: release Recordset, Database, AND DBEngine BEFORE
        //     releasing child Fields, Field, Properties, and IEnumVARIANT (zero crash, zero LifecycleViolations).
        {
            var freshBinding = new CalcDb.Com.Host.HostBinding(unchecked((uint)Interlocked.Increment(ref s_nextFreshHost)), Standalone: true, 0, 0, 0, 0, 0);
            nint pFreshEng = 0;
            Assert.Equal(HResults.S_OK, DBEngineObject.Create(freshBinding, 0, NativeRoute.IidIDispatch, &pFreshEng));
            DBEngineObject freshEng = ComObject.Recover<DBEngineObject>(pFreshEng);
            nint pFreshDb = TakeRawDispatch(Method(freshEng, "OpenDatabase", path, false, false));
            DatabaseObject freshDb = ComObject.Recover<DatabaseObject>(pFreshDb);
            nint pFreshRs = TakeRawDispatch(Method(freshDb, "OpenRecordset", "Parent", 2));
            DispatchObject freshRs = ComObject.Recover<DispatchObject>(pFreshRs);

            nint pFlds = InvokeGetDispatch(pFreshRs, "Fields");
            nint pFld = InvokeItemByName(pFlds, "Code");
            nint pFldProps = InvokeGetDispatch(pFld, "Properties");
            nint pEnumFldProps = OpenEnumVariant(pFldProps);

            nint pTds = InvokeGetDispatch(pFreshDb, "TableDefs");
            nint pEnumTds = OpenEnumVariant(pTds);
            nint pQds = InvokeGetDispatch(pFreshDb, "QueryDefs");
            nint pEnumQds = OpenEnumVariant(pQds);
            nint pRels = InvokeGetDispatch(pFreshDb, "Relations");
            nint pEnumRels = OpenEnumVariant(pRels);

            // Close and release every parent BEFORE touching or releasing enumerators and items!
            Ok(Method(freshRs, "Close"));
            Ok(Method(freshDb, "Close"));
            ReleaseAll(pFlds, pFld, pFldProps, pTds, pQds, pRels);
            Marshal.Release(pFreshRs);
            Marshal.Release(pFreshDb);
            Assert.Equal(0, Marshal.Release(pFreshEng));

            foreach (nint pE in new[] { pEnumFldProps, pEnumTds, pEnumQds, pEnumRels })
            {
                NativeVariant v = default;
                uint fetched = 0;
                int hr = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)pE)[3])(pE, 1, &v, &fetched);
                Assert.Equal(unchecked((int)0x800A0D5C), hr);
                Assert.Equal(0, Marshal.Release(pE));
            }
        }

        Ok(Method(db, "Close"));

        // 17. Read-only DB SELECT snapshot Recordset.Fields("ID").Properties transient release (after writable db closed)
        {
            DatabaseObject roDb = OpenDaoPath(path, exclusive: false, readOnly: true, eng);
            DispatchObject roRs = Recover<DispatchObject>(Ok(Method(roDb, "OpenRecordset", "SELECT ID, Code, Val FROM Parent ORDER BY ID", 4)));
            nint pRoFlds = InvokeGetDispatch(roRs.Head(0), "Fields");
            nint pRoFld = InvokeItemByName(pRoFlds, "ID");
            nint pRoProps = InvokeGetDispatch(pRoFld, "Properties");
            nint pRoEnumP = OpenEnumVariant(pRoProps);
            ReleaseAll(pRoFlds, pRoFld, pRoProps);
            _ = ExhaustAndReleaseEnum(pRoEnumP, "Name", ReleaseOrder.ReverseEnumFirst, expectedMinCount: 5);
            Ok(Method(roRs, "Close"));
            Ok(Method(roDb, "Close"));
        }

        Assert.Equal(violationsBefore, ModuleLifetime.LifecycleViolations);
    }

    // -------------------------------------------------------------------------
    // 2. ADO Adversarial Transient-Parent & Out-of-Order Lifetime Fuzzer
    // -------------------------------------------------------------------------

    [Fact]
    public void Ado_Adversarial_TransientParent_ForEach_And_OutOfOrder_Release_Sweep()
    {
        long violationsBefore = ModuleLifetime.LifecycleViolations;
        string path = TempPath(".accdb");

        DatabaseObject seed = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Label TEXT(20), Amt LONG)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO T (ID, Label, Amt) VALUES (1, 'One', 10)", 128));
        Ok(Method(seed, "Execute", "INSERT INTO T (ID, Label, Amt) VALUES (2, 'Two', 20)", 128));
        Ok(Method(seed, "Close"));

        // 1. Connection.Errors + Connection.Properties: release Connection & collections BEFORE reading/releasing items
        foreach (ReleaseOrder order in new[] { ReleaseOrder.ForwardEnumLast, ReleaseOrder.ReverseEnumFirst, ReleaseOrder.InterleavedEnumMiddle })
        {
            nint pCn;
            Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &pCn));
            AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(pCn);
            Ok(Put(cn, "Provider", AceProvider));
            Ok(Put(cn, "ConnectionString", path));
            Ok(Method(cn, "Open"));

            // Populate Connection.Errors with a real ACE provider error
            CallResult fail = Method(cn, "Execute", "SELECT * FROM NoSuchAdoTable");
            Assert.NotNull(fail.Failure);

            // Connection.Errors -> Item(0), release Errors and Connection before reading/releasing Error
            nint pErrs = InvokeGetDispatch(pCn, "Errors");
            Assert.Equal(1, InvokeGetInt32(pErrs, "Count"));
            nint pErr0 = InvokeItemByIndex(pErrs, 0);

            // Connection.Properties -> sample items, release Properties before releasing items
            nint pCnProps = InvokeGetDispatch(pCn, "Properties");
            int cnPropCount = InvokeGetInt32(pCnProps, "Count");
            Assert.True(cnPropCount >= 31);
            List<nint> propItems = [];
            for (int i = 0; i < 6; i++)
            {
                propItems.Add(InvokeItemByIndex(pCnProps, i));
            }
            Marshal.Release(pCnProps);

            // Command.Parameters -> manual appended parameters, release Command & Parameters BEFORE releasing Parameter items
            // Use raw vtable for ActiveConnection / Append / Recordset.Open so ComManagedTestBase._cells holds 0 refs on pCn.
            nint pCmd;
            Assert.Equal(HResults.S_OK, AdoCommandObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &pCmd));
            AdoCommandObject cmd = ComObject.Recover<AdoCommandObject>(pCmd);
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, int>)(*(nint**)pCmd)[AdoTypes.Command.Member("ActiveConnection", InvokeKind.PropertyPutRef).Slot])(pCmd, pCn));
            Ok(Put(cmd, "CommandText", "SELECT ID, Label FROM T WHERE ID = ? OR Amt = ?"));
            nint pParams = InvokeGetDispatch(pCmd, "Parameters");
            nint pP1 = TakeRawDispatch(Method(cmd, "CreateParameter", "p1", 3, 1, 0, 1));
            nint pP2 = TakeRawDispatch(Method(cmd, "CreateParameter", "p2", 3, 1, 0, 20));
            nint pP3 = TakeRawDispatch(Method(cmd, "CreateParameter", "p3", 202, 1, 10, "hi"));
            int appendSlot = AdoTypes.Parameters.Member("Append", InvokeKind.Method).Slot;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, int>)(*(nint**)pParams)[appendSlot])(pParams, pP1));
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, int>)(*(nint**)pParams)[appendSlot])(pParams, pP2));
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint, int>)(*(nint**)pParams)[appendSlot])(pParams, pP3));
            List<nint> paramItems = [InvokeItemByIndex(pParams, 0), InvokeItemByIndex(pParams, 1), InvokeItemByIndex(pParams, 2)];
            ReleaseAll(pP1, pP2, pP3, pParams, pCmd);

            // Recordset.Properties & Recordset.Fields (_NewEnum!) across server keyset and client batch
            foreach (bool isClient in new[] { false, true })
            {
                nint pRs;
                Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &pRs));
                AdoRecordsetObject rs = ComObject.Recover<AdoRecordsetObject>(pRs);
                NativeVariant vSql = default;
                vSql.Vt = (ushort)VarType.Bstr;
                vSql.Pointer = Marshal.StringToBSTR("SELECT ID, Label, Amt FROM T ORDER BY ID");
                NativeVariant vCn = default;
                vCn.Vt = (ushort)VarType.Dispatch;
                vCn.Pointer = pCn;
                try
                {
                    int openSlot = AdoTypes.Recordset.Member("Open", InvokeKind.Method).Slot;
                    if (isClient)
                    {
                        Ok(Put(rs, "CursorLocation", 3));
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int, int, int, int>)(*(nint**)pRs)[openSlot])(pRs, &vSql, &vCn, 3, 4, 1));
                    }
                    else
                    {
                        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int, int, int, int>)(*(nint**)pRs)[openSlot])(pRs, &vSql, &vCn, 1, 3, 1));
                    }
                }
                finally
                {
                    Marshal.FreeBSTR(vSql.Pointer);
                }

                // Recordset.Fields For Each with transient Fields released BEFORE Next
                nint pFlds = InvokeGetDispatch(pRs, "Fields");
                nint pEnum = OpenEnumVariant(pFlds);
                Marshal.Release(pFlds);
                List<string> fNames = ExhaustAndReleaseEnum(pEnum, "Name", order, expectedMinCount: 3);
                Assert.Equal(["ID", "Label", "Amt"], fNames);

                // Recordset.Properties items held while Recordset & Properties are released BEFORE items!
                nint pRsProps = InvokeGetDispatch(pRs, "Properties");
                int rsPropCount = InvokeGetInt32(pRsProps, "Count");
                Assert.True(rsPropCount >= 10);
                List<nint> rsPropItems = [InvokeItemByIndex(pRsProps, 0), InvokeItemByIndex(pRsProps, 1), InvokeItemByIndex(pRsProps, 2)];
                Marshal.Release(pRsProps);

                // Also hold a Fields enumerator across Recordset Close + Release!
                nint pFlds2 = InvokeGetDispatch(pRs, "Fields");
                nint pEnumAcrossClose = OpenEnumVariant(pFlds2);
                Marshal.Release(pFlds2);

                Ok(Method(rs, "Close"));
                Marshal.Release(pRs);

                // Next on enumerator after Recordset closed & released must not crash or trigger LifecycleViolations
                NativeVariant afterCloseVar = default;
                uint fetched = 0;
                int afterHr = ((delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)pEnumAcrossClose)[3])(pEnumAcrossClose, 1, &afterCloseVar, &fetched);
                if (afterHr == HResults.S_OK && (VarType)afterCloseVar.Vt == VarType.Dispatch && afterCloseVar.Pointer != 0)
                {
                    Marshal.Release(afterCloseVar.Pointer);
                }
                Marshal.Release(pEnumAcrossClose);

                ReleaseByOrder(rsPropItems, order);
            }

            // Close and release Connection BEFORE releasing Errors, Error, Properties, Parameters!
            Ok(Method(cn, "Close"));
            Marshal.Release(pErrs);
            Assert.Equal(0, Marshal.Release(pCn));

            // Read detached Error & Parameter items after parent Connection/Command/Errors/Parameters are all released
            Assert.NotEqual(0, InvokeGetInt32(pErr0, "Number"));
            _ = TryReadStringProperty(pErr0, "Description");
            Marshal.Release(pErr0);

            foreach (nint pItem in paramItems)
            {
                _ = TryReadStringProperty(pItem, "Name");
            }
            ReleaseByOrder(paramItems, order);
            ReleaseByOrder(propItems, order);
        }

        // 2. Disconnected fabricated ADODB.Recordset Fields For Each with transient Fields & parent Release
        {
            nint pFab;
            Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &pFab));
            AdoRecordsetObject fab = ComObject.Recover<AdoRecordsetObject>(pFab);
            nint pFabFlds = InvokeGetDispatch(pFab, "Fields");
            DispatchObject fabFldsObj = ComObject.Recover<DispatchObject>(pFabFlds);
            Ok(Method(fabFldsObj, "Append", "A", 3));
            Ok(Method(fabFldsObj, "Append", "B", 202, 20));
            Ok(Method(fab, "Open"));
            nint pEnum = OpenEnumVariant(pFabFlds);
            Marshal.Release(pFabFlds);
            List<string> names = ExhaustAndReleaseEnum(pEnum, "Name", ReleaseOrder.ReverseEnumFirst, expectedMinCount: 2);
            Assert.Equal(["A", "B"], names);
            Ok(Method(fab, "Close"));
            Marshal.Release(pFab);
        }

        Assert.Equal(violationsBefore, ModuleLifetime.LifecycleViolations);
    }

    private static nint TakeRawDispatch(CallResult res)
    {
        Ok(res);
        if (res.HasScalar)
        {
            Assert.Equal(VarType.Dispatch, (VarType)res.Scalar.Vt);
            return res.Scalar.Pointer;
        }
        using OwnedVariant v = res.Value!;
        Assert.Equal(VarType.Dispatch, v.Type);
        nint p = v.Pointer->Pointer;
        Marshal.AddRef(p);
        return p;
    }

    private static void ReleaseByOrder(List<nint> items, ReleaseOrder order)
    {
        switch (order)
        {
            case ReleaseOrder.ForwardEnumLast:
                foreach (nint p in items) Marshal.Release(p);
                break;
            case ReleaseOrder.ReverseEnumFirst:
                for (int i = items.Count - 1; i >= 0; i--) Marshal.Release(items[i]);
                break;
            case ReleaseOrder.InterleavedEnumMiddle:
                for (int i = 0; i < items.Count; i += 2) Marshal.Release(items[i]);
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    if ((i & 1) == 1) Marshal.Release(items[i]);
                }
                break;
        }
    }
}
