using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 163 Track 1 — Mechanical early-bound COM vtable default-argument sweep across every DAO and ADO interface
/// method/property in <see cref="DaoTypes"/> and <see cref="AdoTypes"/> that accepts optional <c>VARIANT</c>,
/// <c>PTR VT_VARIANT</c>, or default scalar parameters (W-08, W-09, II-13 §3, R-ACT-1 ACT-ABI, R-DAO-1, R-ADO-1).
/// <para>
/// Exercises each method via both late-bound <c>IDispatch::Invoke</c> (<c>cArgs = 0</c>, trailing omitted, explicit
/// <c>VT_ERROR DISP_E_PARAMNOTFOUND</c>, <c>VT_BYREF</c> forms) and raw early-bound COM vtable function-pointer calls
/// passing exact IDL default values (<c>0</c>, <c>1</c>, <c>-1</c>, <c>""</c>, null <c>BSTR</c>, <c>Missing</c>,
/// <c>NULL</c>/<c>Missing</c>/live <c>VARIANT*</c>).
/// </para>
/// </summary>
[Collection("ModuleLifetimeViolations")]
public sealed unsafe class ComEarlyBoundDefaultArgsSweepTests : ComManagedTestBase
{
    [DllImport("oleaut32.dll")]
    private static extern int SetErrorInfo(uint dwReserved, nint perrinfo);

    [DllImport("oleaut32.dll")]
    private static extern int GetErrorInfo(uint dwReserved, nint* pperrinfo);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(NativeVariant* pvarg);

    private static NativeVariant MissingVar()
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.Error;
        *(int*)&v.Int64 = HResults.DISP_E_PARAMNOTFOUND;
        return v;
    }

    private static NativeVariant I4Var(int value)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.I4;
        *(int*)&v.Int64 = value;
        return v;
    }

    private static NativeVariant BoolVar(bool value)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.Bool;
        *(short*)&v.Int64 = value ? (short)-1 : (short)0;
        return v;
    }

    private static NativeVariant BstrVar(string s)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.Bstr;
        v.Pointer = Marshal.StringToBSTR(s);
        return v;
    }

    private static NativeVariant DispatchVar(nint p)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.Dispatch;
        v.Pointer = p;
        return v;
    }

    private static void ClearVar(ref NativeVariant v)
    {
        if ((VarType)v.Vt == VarType.Bstr && v.Pointer != 0)
        {
            Marshal.FreeBSTR(v.Pointer);
        }
        else if ((VarType)v.Vt is VarType.Dispatch or VarType.Unknown && v.Pointer != 0)
        {
            Marshal.Release(v.Pointer);
        }
        else if ((v.Vt & (ushort)VarType.Array) != 0 && v.Pointer != 0)
        {
            fixed (NativeVariant* pv = &v)
            {
                _ = VariantClear(pv);
            }
        }
        v = default;
    }

    private static nint* VtableOf(nint comPtr) => *(nint**)comPtr;

    private static int SlotOf(InterfaceDecl decl, string name, InvokeKind kind = InvokeKind.Method) =>
        decl.Member(name, kind).Slot;

    private static string ReadAndClearErrorInfo()
    {
        nint errInfo = 0;
        if (GetErrorInfo(0, &errInfo) != 0 || errInfo == 0)
        {
            return "(no IErrorInfo)";
        }
        try
        {
            nint descBstr = 0;
            int hr = ((delegate* unmanaged<nint, nint*, int>)(*(nint**)errInfo)[4])(errInfo, &descBstr);
            string desc = hr == 0 && descBstr != 0 ? Marshal.PtrToStringBSTR(descBstr) : "(none)";
            if (descBstr != 0)
            {
                Marshal.FreeBSTR(descBstr);
            }
            return desc;
        }
        finally
        {
            Marshal.Release(errInfo);
        }
    }

    private static void AssertVtableOk(int hr, string label)
    {
        if (hr != HResults.S_OK)
        {
            string info = ReadAndClearErrorInfo();
            Assert.Fail($"{label}: expected S_OK, got 0x{unchecked((uint)hr):X8} ({info})");
        }
    }

    private static void AssertLateOk(DispatchObject target, string name, InvokeKind kind, params NativeVariant[] argsInOrder)
    {
        int hr = InvokeLate(target, name, kind, out NativeVariant res, out string err, argsInOrder);
        if (res.Vt != 0)
        {
            ClearVar(ref res);
        }
        Assert.True(hr == HResults.S_OK, $"Late {target.Declaration.Name}.{name} failed 0x{unchecked((uint)hr):X8}: {err}");
    }

    private static int InvokeLate(DispatchObject target, string name, InvokeKind kind, out NativeVariant result, out string errDesc, params NativeVariant[] argsInOrder)
    {
        _ = SetErrorInfo(0, 0);
        int dispId;
        fixed (char* pName = name)
        {
            char* ptr = pName;
            Assert.Equal(HResults.S_OK, target.GetIds(&ptr, 1, &dispId));
        }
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
        NativeVariant localResult = default;
        ExcepInfo ei = default;
        uint argErr = 0;
        int hr = target.Invoke(dispId, (ushort)kind, &dp, &localResult, &ei, &argErr);
        result = localResult;
        errDesc = ei.Description != 0 ? Marshal.PtrToStringBSTR(ei.Description) : ReadAndClearErrorInfo();
        if (ei.Source != 0) Bstrs.Free(ei.Source);
        if (ei.Description != 0) Bstrs.Free(ei.Description);
        if (ei.HelpFile != 0) Bstrs.Free(ei.HelpFile);
        return hr;
    }

    private static nint TakeDispatch(CallResult res)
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

    // -------------------------------------------------------------------------
    // 1. Metadata audit: verify every declared optional/default parameter type
    //    on implemented DAO & ADO interfaces is accounted for.
    // -------------------------------------------------------------------------

    [Fact]
    public void Metadata_Audit_All_Optional_And_Default_Parameter_Types_In_DaoTypes_And_AdoTypes()
    {
        // Trigger static registration of DAO and ADO declarations.
        _ = CreateDaoEngine();
        _ = CreateAdoConnection();

        List<string> unsupported = [];
        foreach (LibraryDecl lib in new[] { DaoTypes.Library, AdoTypes.Library })
        {
            foreach (InterfaceDecl iface in lib.Interfaces)
            {
                foreach (MemberDecl member in iface.Members)
                {
                    foreach (ParamDecl param in member.Parameters)
                    {
                        if (!param.Optional)
                        {
                            continue;
                        }
                        string scalar = DeclarationIndex.Scalar(iface, param.Type);
                        bool supportedByTypedCall =
                            scalar == "VT_VARIANT"
                            || scalar == "PTR VT_VARIANT"
                            || TypedCall.ScalarType(scalar) is not null
                            || scalar.StartsWith("PTR USERDEFINED ", StringComparison.Ordinal)
                            || scalar is "VT_DISPATCH" or "VT_UNKNOWN";
                        if (!supportedByTypedCall)
                        {
                            unsupported.Add($"{lib.Name}.{iface.Name}.{member.Name}({param.Name}: {param.Type} -> {scalar})");
                        }
                    }
                }
            }
        }
        Assert.Empty(unsupported);
    }

    // -------------------------------------------------------------------------
    // 2. DAO Early-Bound Vtable Default-Argument Sweep (ACCDB & Jet 4 MDB)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dao_EarlyBound_Vtable_And_LateBound_Default_Argument_Sweep(bool isMdb)
    {
        long violationsBefore = ModuleLifetime.LifecycleViolations;
        string ext = isMdb ? ".mdb" : ".accdb";
        int version = isMdb ? DbVersion40 : DbVersion120;
        string path = TempPath(ext);
        string createdViaVtablePath = TempPath(ext);
        string createdViaLatePath = TempPath(ext);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        nint pEng = eng.Head(0);
        NativeVariant missing = MissingVar();
        NativeVariant byRefMissing = default;
        byRefMissing.Vt = (ushort)(VarType.ByRef | VarType.Variant);
        byRefMissing.Pointer = (nint)(&missing);

        // --- DBEngine.Idle (late omitted, late Missing, vtable &Missing) ---
        AssertLateOk(eng, "Idle", InvokeKind.Method);
        AssertLateOk(eng, "Idle", InvokeKind.Method, missing);
        AssertVtableOk(
            ((delegate* unmanaged<nint, NativeVariant*, int>)VtableOf(pEng)[SlotOf(DaoTypes.DBEngine, "Idle")])(pEng, &missing),
            "DBEngine.Idle(&Missing)");

        // --- DBEngine.CreateWorkspace (late 3 args, late Missing, vtable &Missing) ---
        NativeVariant vWsLateName = BstrVar("ws_late_sw");
        NativeVariant vWsLateUser = BstrVar("Admin");
        NativeVariant vWsLatePwd = BstrVar("");
        try
        {
            Assert.Equal(HResults.S_OK, InvokeLate(eng, "CreateWorkspace", InvokeKind.Method, out NativeVariant wsLateVar, out _,
                vWsLateName, vWsLateUser, vWsLatePwd));
            Assert.Equal((ushort)VarType.Dispatch, wsLateVar.Vt);
            Marshal.Release(wsLateVar.Pointer);
        }
        finally
        {
            ClearVar(ref vWsLateName);
            ClearVar(ref vWsLateUser);
            ClearVar(ref vWsLatePwd);
        }

        nint bWsName = Marshal.StringToBSTR("ws_vt_sw");
        nint bAdmin = Marshal.StringToBSTR("Admin");
        nint bEmpty = Marshal.StringToBSTR("");
        nint wsVtPtr = 0;
        try
        {
            AssertVtableOk(
                ((delegate* unmanaged<nint, nint, nint, nint, NativeVariant*, nint*, int>)VtableOf(pEng)[SlotOf(DaoTypes.DBEngine, "CreateWorkspace")])(
                    pEng, bWsName, bAdmin, bEmpty, &missing, &wsVtPtr),
                "DBEngine.CreateWorkspace(..., &Missing)");
            Assert.NotEqual(0, wsVtPtr);
            // Workspace.CommitTrans(0) inside BeginTrans via vtable
            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(wsVtPtr)[SlotOf(DaoTypes.Workspace, "BeginTrans")])(wsVtPtr), "Workspace.BeginTrans");
            AssertVtableOk(((delegate* unmanaged<nint, int, int>)VtableOf(wsVtPtr)[SlotOf(DaoTypes.Workspace, "CommitTrans")])(wsVtPtr, 0), "Workspace.CommitTrans(0)");
            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(wsVtPtr)[SlotOf(DaoTypes.Workspace, "Close")])(wsVtPtr), "Workspace.Close");
            Marshal.Release(wsVtPtr);
            wsVtPtr = 0;

            // --- DBEngine.BeginTrans / CommitTrans(0) (late 0 args, late 0, vtable 0) ---
            AssertLateOk(eng, "BeginTrans", InvokeKind.Method);
            AssertLateOk(eng, "CommitTrans", InvokeKind.Method);
            AssertLateOk(eng, "BeginTrans", InvokeKind.Method);
            AssertLateOk(eng, "CommitTrans", InvokeKind.Method, I4Var(0));
            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pEng)[SlotOf(DaoTypes.DBEngine, "BeginTrans")])(pEng), "DBEngine.BeginTrans");
            AssertVtableOk(((delegate* unmanaged<nint, int, int>)VtableOf(pEng)[SlotOf(DaoTypes.DBEngine, "CommitTrans")])(pEng, 0), "DBEngine.CommitTrans(0)");

            // --- DBEngine.CreateDatabase (late with Version, vtable with &Version and &Missing) ---
            nint bPath = Marshal.StringToBSTR(path);
            nint bCreatedVt = Marshal.StringToBSTR(createdViaVtablePath);
            nint bLocale = Marshal.StringToBSTR(DbLangGeneral);
            NativeVariant vVer = I4Var(version);
            nint pDb = 0;
            nint pDbDefaultOpt = 0;
            try
            {
                AssertVtableOk(
                    ((delegate* unmanaged<nint, nint, nint, NativeVariant*, nint*, int>)VtableOf(pEng)[SlotOf(DaoTypes.DBEngine, "CreateDatabase")])(
                        pEng, bPath, bLocale, &vVer, &pDb),
                    "DBEngine.CreateDatabase(path, locale, &version)");
                Assert.NotEqual(0, pDb);

                if (!isMdb)
                {
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, nint, nint, NativeVariant*, nint*, int>)VtableOf(pEng)[SlotOf(DaoTypes.DBEngine, "CreateDatabase")])(
                            pEng, bCreatedVt, bLocale, &missing, &pDbDefaultOpt),
                        "DBEngine.CreateDatabase(path, locale, &Missing)");
                    Assert.NotEqual(0, pDbDefaultOpt);
                    AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pDbDefaultOpt)[SlotOf(DaoTypes.Database, "Close")])(pDbDefaultOpt), "CreateDatabase(&Missing).Close");
                    Marshal.Release(pDbDefaultOpt);
                    pDbDefaultOpt = 0;

                    NativeVariant bLateP = BstrVar(createdViaLatePath);
                    NativeVariant bLateL = BstrVar(DbLangGeneral);
                    try
                    {
                        Assert.Equal(HResults.S_OK, InvokeLate(eng, "CreateDatabase", InvokeKind.Method, out NativeVariant dbLateVar, out _, bLateP, bLateL));
                        Assert.Equal((ushort)VarType.Dispatch, dbLateVar.Vt);
                        nint pDbLate = dbLateVar.Pointer;
                        AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pDbLate)[SlotOf(DaoTypes.Database, "Close")])(pDbLate), "CreateDatabase(late).Close");
                        Marshal.Release(pDbLate);
                    }
                    finally
                    {
                        ClearVar(ref bLateP);
                        ClearVar(ref bLateL);
                    }
                }

                DatabaseObject db = ComObject.Recover<DatabaseObject>(pDb);

                // --- Database.Execute (late 1 arg, late Missing, late 128, vtable &Missing, vtable &128) ---
                string ddlParent = "CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, Name TEXT(20))";
                string ddlChild = "CREATE TABLE Child (CID LONG CONSTRAINT PK_Child PRIMARY KEY, PID LONG)";
                nint bDdlParent = Marshal.StringToBSTR(ddlParent);
                nint bDdlChild = Marshal.StringToBSTR(ddlChild);
                NativeVariant vFailOnError = I4Var(128);
                try
                {
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, nint, NativeVariant*, int>)VtableOf(pDb)[SlotOf(DaoTypes.Database, "Execute")])(pDb, bDdlParent, &missing),
                        "Database.Execute(sql, &Missing)");
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, nint, NativeVariant*, int>)VtableOf(pDb)[SlotOf(DaoTypes.Database, "Execute")])(pDb, bDdlChild, &vFailOnError),
                        "Database.Execute(sql, &128)");
                }
                finally
                {
                    Marshal.FreeBSTR(bDdlParent);
                    Marshal.FreeBSTR(bDdlChild);
                }
                NativeVariant bIns1 = BstrVar("INSERT INTO Parent (ID, Name) VALUES (1, 'Alpha')");
                NativeVariant bIns2 = BstrVar("INSERT INTO Parent (ID, Name) VALUES (2, 'Beta')");
                NativeVariant bIns3 = BstrVar("INSERT INTO Parent (ID, Name) VALUES (3, 'Gamma')");
                try
                {
                    AssertLateOk(db, "Execute", InvokeKind.Method, bIns1);
                    AssertLateOk(db, "Execute", InvokeKind.Method, bIns2, missing);
                    AssertLateOk(db, "Execute", InvokeKind.Method, bIns3, I4Var(128));
                }
                finally
                {
                    ClearVar(ref bIns1);
                    ClearVar(ref bIns2);
                    ClearVar(ref bIns3);
                }

                // --- Database.CreateTableDef / TableDef.CreateField / CreateIndex / CreateProperty ---
                nint pTdDraft = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pDb)[SlotOf(DaoTypes.Database, "CreateTableDef")])(
                        pDb, &missing, &missing, &missing, &missing, &pTdDraft),
                    "Database.CreateTableDef(&Missing*4)");
                Assert.NotEqual(0, pTdDraft);
                nint pFldDraft = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pTdDraft)[SlotOf(DaoTypes.TableDef, "CreateField")])(
                        pTdDraft, &missing, &missing, &missing, &pFldDraft),
                    "TableDef.CreateField(&Missing*3)");
                Assert.NotEqual(0, pFldDraft);
                nint pFldProp = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pFldDraft)[SlotOf(DaoTypes.Field, "CreateProperty")])(
                        pFldDraft, &missing, &missing, &missing, &missing, &pFldProp),
                    "Field.CreateProperty(&Missing*4)");
                Assert.NotEqual(0, pFldProp);
                Marshal.Release(pFldProp);
                Marshal.Release(pFldDraft);

                nint pIdxDraft = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, nint*, int>)
                        VtableOf(pTdDraft)[SlotOf(DaoTypes.TableDef, "CreateIndex")])(
                        pTdDraft, &missing, &pIdxDraft),
                    "TableDef.CreateIndex(&Missing)");
                Assert.NotEqual(0, pIdxDraft);
                nint pIdxFld = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pIdxDraft)[SlotOf(DaoTypes.Index, "CreateField")])(
                        pIdxDraft, &missing, &missing, &missing, &pIdxFld),
                    "Index.CreateField(&Missing*3)");
                Assert.NotEqual(0, pIdxFld);
                Marshal.Release(pIdxFld);
                Marshal.Release(pIdxDraft);

                nint pTdProp = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pTdDraft)[SlotOf(DaoTypes.TableDef, "CreateProperty")])(
                        pTdDraft, &missing, &missing, &missing, &missing, &pTdProp),
                    "TableDef.CreateProperty(&Missing*4)");
                Assert.NotEqual(0, pTdProp);
                Marshal.Release(pTdProp);
                Marshal.Release(pTdDraft);

                // --- Database.CreateProperty / CreateRelation / Relation.CreateField ---
                nint pDbProp = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pDb)[SlotOf(DaoTypes.Database, "CreateProperty")])(
                        pDb, &missing, &missing, &missing, &missing, &pDbProp),
                    "Database.CreateProperty(&Missing*4)");
                Assert.NotEqual(0, pDbProp);
                Marshal.Release(pDbProp);

                nint pRelDraft = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pDb)[SlotOf(DaoTypes.Database, "CreateRelation")])(
                        pDb, &missing, &missing, &missing, &missing, &pRelDraft),
                    "Database.CreateRelation(&Missing*4)");
                Assert.NotEqual(0, pRelDraft);
                nint pRelFld = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pRelDraft)[SlotOf(DaoTypes.Relation, "CreateField")])(
                        pRelDraft, &missing, &missing, &missing, &pRelFld),
                    "Relation.CreateField(&Missing*3)");
                Assert.NotEqual(0, pRelFld);
                Marshal.Release(pRelFld);
                Marshal.Release(pRelDraft);

                // --- Database.CreateQueryDef + QueryDef.OpenRecordset / Execute / CreateProperty ---
                NativeVariant vQName = BstrVar("QSel");
                NativeVariant vQSql = BstrVar("SELECT ID, Name FROM Parent ORDER BY ID");
                NativeVariant vQActName = BstrVar("QAct");
                NativeVariant vQActSql = BstrVar("UPDATE Parent SET Name = 'Alpha' WHERE ID = 1");
                nint pQdSel = 0;
                nint pQdAct = 0;
                try
                {
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, nint*, int>)
                            VtableOf(pDb)[SlotOf(DaoTypes.Database, "CreateQueryDef")])(
                            pDb, &vQName, &vQSql, &pQdSel),
                        "Database.CreateQueryDef(name, sql)");
                    Assert.NotEqual(0, pQdSel);
                    nint pQdRs = 0;
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                            VtableOf(pQdSel)[SlotOf(DaoTypes.QueryDef, "OpenRecordset")])(
                            pQdSel, &missing, &missing, &missing, &pQdRs),
                        "QueryDef.OpenRecordset(&Missing*3)");
                    Assert.NotEqual(0, pQdRs);
                    AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pQdRs)[SlotOf(DaoTypes.Recordset2, "Close")])(pQdRs), "QdRs.Close");
                    Marshal.Release(pQdRs);

                    nint pQdProp = 0;
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                            VtableOf(pQdSel)[SlotOf(DaoTypes.QueryDef, "CreateProperty")])(
                            pQdSel, &missing, &missing, &missing, &missing, &pQdProp),
                        "QueryDef.CreateProperty(&Missing*4)");
                    Assert.NotEqual(0, pQdProp);
                    Marshal.Release(pQdProp);
                    Marshal.Release(pQdSel);
                    pQdSel = 0;

                    AssertVtableOk(
                        ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, nint*, int>)
                            VtableOf(pDb)[SlotOf(DaoTypes.Database, "CreateQueryDef")])(
                            pDb, &vQActName, &vQActSql, &pQdAct),
                        "Database.CreateQueryDef(act)");
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, NativeVariant*, int>)VtableOf(pQdAct)[SlotOf(DaoTypes.QueryDef, "Execute")])(pQdAct, &missing),
                        "QueryDef.Execute(&Missing)");
                    Marshal.Release(pQdAct);
                    pQdAct = 0;
                }
                finally
                {
                    ClearVar(ref vQName);
                    ClearVar(ref vQSql);
                    ClearVar(ref vQActName);
                    ClearVar(ref vQActSql);
                    if (pQdSel != 0) Marshal.Release(pQdSel);
                    if (pQdAct != 0) Marshal.Release(pQdAct);
                }

                // Close initial CreateDatabase handle and reopen via OpenDatabase vtable with &Missing*3
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pDb)[SlotOf(DaoTypes.Database, "Close")])(pDb), "CreateDb.Close");
                Marshal.Release(pDb);
                pDb = 0;

                AssertVtableOk(
                    ((delegate* unmanaged<nint, nint, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pEng)[SlotOf(DaoTypes.DBEngine, "OpenDatabase")])(
                        pEng, bPath, &missing, &missing, &missing, &pDb),
                    "DBEngine.OpenDatabase(path, &Missing*3)");
                Assert.NotEqual(0, pDb);
                db = ComObject.Recover<DatabaseObject>(pDb);

                // --- TableDef.OpenRecordset(&Missing, &Missing) ---
                nint pTds = TakeDispatch(Get(db, "TableDefs"));
                nint pParentTd = TakeDispatch(Get(ComObject.Recover<DispatchObject>(pTds), "Item", "Parent"));
                nint pTdRs = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pParentTd)[SlotOf(DaoTypes.TableDef, "OpenRecordset")])(
                        pParentTd, &missing, &missing, &pTdRs),
                    "TableDef.OpenRecordset(&Missing, &Missing)");
                Assert.NotEqual(0, pTdRs);
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pTdRs)[SlotOf(DaoTypes.Recordset2, "Close")])(pTdRs), "TdRs.Close");
                Marshal.Release(pTdRs);
                Marshal.Release(pParentTd);
                Marshal.Release(pTds);

                // --- Database.OpenRecordset + Recordset2 vtable sweep (table-type 1, dynaset 2, snapshot 4, SELECT dynaset 2) ---
                SweepDaoRecordsetVtable(pDb, "Parent", 1, isTable: true, isMdb: isMdb);
                SweepDaoRecordsetVtable(pDb, "Parent", 2, isTable: false, isMdb: isMdb);
                SweepDaoRecordsetVtable(pDb, "Parent", 4, isTable: false, isMdb: isMdb);
                SweepDaoRecordsetVtable(pDb, "SELECT ID, Name FROM Parent ORDER BY ID", 2, isTable: false, isMdb: isMdb);

                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pDb)[SlotOf(DaoTypes.Database, "Close")])(pDb), "OpenDb.Close");
                Marshal.Release(pDb);
                pDb = 0;
            }
            finally
            {
                if (pDb != 0) Marshal.Release(pDb);
                if (pDbDefaultOpt != 0) Marshal.Release(pDbDefaultOpt);
                Marshal.FreeBSTR(bPath);
                Marshal.FreeBSTR(bCreatedVt);
                Marshal.FreeBSTR(bLocale);
            }
        }
        finally
        {
            if (wsVtPtr != 0) Marshal.Release(wsVtPtr);
            Marshal.FreeBSTR(bWsName);
            Marshal.FreeBSTR(bAdmin);
            Marshal.FreeBSTR(bEmpty);
        }

        Assert.Equal(violationsBefore, ModuleLifetime.LifecycleViolations);
    }

    private static void SweepDaoRecordsetVtable(nint pDb, string source, int rsType, bool isTable, bool isMdb)
    {
        NativeVariant missing = MissingVar();
        NativeVariant vType = I4Var(rsType);
        nint bSrc = Marshal.StringToBSTR(source);
        nint pRs = 0;
        try
        {
            AssertVtableOk(
                ((delegate* unmanaged<nint, nint, NativeVariant*, NativeVariant*, NativeVariant*, nint*, int>)
                    VtableOf(pDb)[SlotOf(DaoTypes.Database, "OpenRecordset")])(
                    pDb, bSrc, &vType, &missing, &missing, &pRs),
                $"Database.OpenRecordset({source}, {rsType}, &Missing, &Missing)");
            Assert.NotEqual(0, pRs);
            DispatchObject rsObj = ComObject.Recover<DispatchObject>(pRs);

            // MoveLast(0), MoveFirst(), MoveNext(), MovePrevious() via vtable and late-bound;
            // ByRef MoveLast(Options) is unrecorded (open for r-q94) and stays refused as NotModelled.MoveLastOptionsType.
            AssertVtableOk(((delegate* unmanaged<nint, int, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "MoveLast")])(pRs, 0), $"RS({rsType}).MoveLast(0)");
            AssertLateOk(rsObj, "MoveLast", InvokeKind.Method);
            AssertLateOk(rsObj, "MoveLast", InvokeKind.Method, I4Var(0));
            int zeroI4 = 0;
            NativeVariant byRefZeroI4 = default;
            byRefZeroI4.Vt = (ushort)(VarType.ByRef | VarType.I4);
            byRefZeroI4.Pointer = (nint)(&zeroI4);
            int byRefMoveLastHr = InvokeLate(rsObj, "MoveLast", InvokeKind.Method, out NativeVariant byRefMoveLastRes, out string byRefMoveLastErr, byRefZeroI4);
            ClearVar(ref byRefMoveLastRes);
            Assert.Equal(HResults.DISP_E_EXCEPTION, byRefMoveLastHr);
            Assert.Contains("NotModelled.MoveLastOptionsType", byRefMoveLastErr);
            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "MoveFirst")])(pRs), $"RS({rsType}).MoveFirst");
            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "MoveNext")])(pRs), $"RS({rsType}).MoveNext");
            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "MovePrevious")])(pRs), $"RS({rsType}).MovePrevious");

            // Move(1, &Missing), late Move(1), and ByRef Move (ACCDB recorded by r-q2-cursor-dao/byref-dao-move-seek;
            // Jet 4 MDB ByRef Move stays refused as NotModelled.MoveArgumentType, open for r-q94).
            AssertVtableOk(((delegate* unmanaged<nint, int, NativeVariant*, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "Move")])(pRs, 1, &missing), $"RS({rsType}).Move(1, &Missing)");
            AssertLateOk(rsObj, "Move", InvokeKind.Method, I4Var(-1));
            int oneI4 = 1;
            NativeVariant byRefOneI4 = default;
            byRefOneI4.Vt = (ushort)(VarType.ByRef | VarType.I4);
            byRefOneI4.Pointer = (nint)(&oneI4);
            NativeVariant byRefMissingVar = default;
            byRefMissingVar.Vt = (ushort)(VarType.ByRef | VarType.Variant);
            byRefMissingVar.Pointer = (nint)(&missing);
            if (!isMdb)
            {
                AssertLateOk(rsObj, "Move", InvokeKind.Method, byRefOneI4, byRefMissingVar);
                AssertLateOk(rsObj, "Move", InvokeKind.Method, I4Var(-1));
            }
            else
            {
                int mdbByRefHr = InvokeLate(rsObj, "Move", InvokeKind.Method, out NativeVariant mdbByRefRes, out string mdbByRefErr, byRefOneI4, byRefMissingVar);
                ClearVar(ref mdbByRefRes);
                Assert.Equal(HResults.DISP_E_EXCEPTION, mdbByRefHr);
                Assert.Contains("NotModelled.MoveArgumentType", mdbByRefErr);
            }

            // GetRows(&Missing) and GetRows(&2) via vtable
            NativeVariant rows1 = default;
            AssertVtableOk(((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "GetRows")])(pRs, &missing, &rows1), $"RS({rsType}).GetRows(&Missing)");
            ClearVar(ref rows1);
            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "MoveFirst")])(pRs), $"RS({rsType}).MoveFirst2");
            NativeVariant vTwo = I4Var(2);
            NativeVariant rows2 = default;
            AssertVtableOk(((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "GetRows")])(pRs, &vTwo, &rows2), $"RS({rsType}).GetRows(&2)");
            ClearVar(ref rows2);

            // Requery(&Missing): table-type dbOpenTable is not Restartable -> DAO 3251 (0x800A0CB3); dynaset/snapshot succeed.
            int reqHr = ((delegate* unmanaged<nint, NativeVariant*, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "Requery")])(pRs, &missing);
            if (isTable)
            {
                Assert.Equal(unchecked((int)0x800A0CB3), reqHr);
                _ = ReadAndClearErrorInfo();
                int lateReqHr = InvokeLate(rsObj, "Requery", InvokeKind.Method, out NativeVariant lateReqRes, out _);
                ClearVar(ref lateReqRes);
                Assert.Equal(HResults.DISP_E_EXCEPTION, lateReqHr);
            }
            else
            {
                AssertVtableOk(reqHr, $"RS({rsType}).Requery(&Missing)");
            }

            // Edit + CancelUpdate(1) + Edit + Update(1, 0) on updatable cursors
            if (rsType != 4)
            {
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "MoveFirst")])(pRs), $"RS({rsType}).MoveFirstEdit");
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "Edit")])(pRs), $"RS({rsType}).Edit1");
                AssertVtableOk(((delegate* unmanaged<nint, int, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "CancelUpdate")])(pRs, 1), $"RS({rsType}).CancelUpdate(1)");

                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "Edit")])(pRs), $"RS({rsType}).Edit2");
                AssertVtableOk(((delegate* unmanaged<nint, int, short, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "Update")])(pRs, 1, 0), $"RS({rsType}).Update(1, 0)");
            }

            if (isTable)
            {
                // Seek("=", &1, &Missing * 12) via vtable
                nint bIdx = Marshal.StringToBSTR("PK_Parent");
                nint bEq = Marshal.StringToBSTR("=");
                NativeVariant k1 = I4Var(2);
                try
                {
                    AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "Index", InvokeKind.PropertyPut)])(pRs, bIdx), "TableRS.Index = PK_Parent");
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, nint, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, NativeVariant*, int>)
                            VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "Seek")])(
                            pRs, bEq, &k1, &missing, &missing, &missing, &missing, &missing, &missing, &missing, &missing, &missing, &missing, &missing, &missing),
                        "TableRS.Seek('=', &2, &Missing*12)");
                }
                finally
                {
                    Marshal.FreeBSTR(bIdx);
                    Marshal.FreeBSTR(bEq);
                }
            }
            else
            {
                // FindFirst / FindNext / FindPrevious / FindLast via vtable
                nint bCrit = Marshal.StringToBSTR("ID >= 1");
                try
                {
                    AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "FindFirst")])(pRs, bCrit), $"RS({rsType}).FindFirst");
                    AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "FindNext")])(pRs, bCrit), $"RS({rsType}).FindNext");
                    AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "FindLast")])(pRs, bCrit), $"RS({rsType}).FindLast");
                    AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "FindPrevious")])(pRs, bCrit), $"RS({rsType}).FindPrevious");
                }
                finally
                {
                    Marshal.FreeBSTR(bCrit);
                }

                // Recordset.OpenRecordset(&Missing, &Missing) on non-table recordset
                nint pChildRs = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, nint*, int>)
                        VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "OpenRecordset")])(
                        pRs, &missing, &missing, &pChildRs),
                    $"RS({rsType}).OpenRecordset(&Missing, &Missing)");
                Assert.NotEqual(0, pChildRs);
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pChildRs)[SlotOf(DaoTypes.Recordset2, "Close")])(pChildRs), $"ChildRS({rsType}).Close");
                Marshal.Release(pChildRs);
            }

            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(DaoTypes.Recordset2, "Close")])(pRs), $"RS({rsType}).Close");
        }
        finally
        {
            if (pRs != 0) Marshal.Release(pRs);
            Marshal.FreeBSTR(bSrc);
        }
    }

    // -------------------------------------------------------------------------
    // 3. ADO Early-Bound Vtable Default-Argument Sweep
    // -------------------------------------------------------------------------

    [Fact]
    public void Ado_EarlyBound_Vtable_And_LateBound_Default_Argument_Sweep()
    {
        long violationsBefore = ModuleLifetime.LifecycleViolations;
        string path = TempPath(".accdb");
        string savePath = TempPath(".adtg");

        // Seed ACCDB via DAO
        DatabaseObject seedDb = CreateDaoDatabase(path, DbVersion120);
        Ok(Method(seedDb, "Execute", "CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY, Label TEXT(30))", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO Items (ID, Label) VALUES (1, 'One')", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO Items (ID, Label) VALUES (2, 'Two')", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO Items (ID, Label) VALUES (3, 'Three')", 128));
        Ok(Method(seedDb, "Close"));

        NativeVariant missing = MissingVar();
        nint bEmpty = Marshal.StringToBSTR("");
        nint bConnStr = Marshal.StringToBSTR($"Provider={AceProvider};Data Source={path}");
        nint bProvider = Marshal.StringToBSTR(AceProvider);
        nint bPath = Marshal.StringToBSTR(path);
        try
        {
            // --- ADODB.Connection.Open via vtable with IDL defaults ("", "", "", -1) after setting Provider + ConnectionString ---
            AdoConnectionObject cn1 = CreateAdoConnection();
            nint pCn1 = cn1.Head(0);
            AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pCn1)[SlotOf(AdoTypes.Connection, "Provider", InvokeKind.PropertyPut)])(pCn1, bProvider), "Conn1.Provider=");
            AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pCn1)[SlotOf(AdoTypes.Connection, "ConnectionString", InvokeKind.PropertyPut)])(pCn1, bPath), "Conn1.ConnectionString=");
            AssertVtableOk(
                ((delegate* unmanaged<nint, nint, nint, nint, int, int>)VtableOf(pCn1)[SlotOf(AdoTypes.Connection, "Open")])(
                    pCn1, bEmpty, bEmpty, bEmpty, -1),
                "Conn1.Open(\"\", \"\", \"\", -1) [IDL defaults]");
            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pCn1)[SlotOf(AdoTypes.Connection, "Close")])(pCn1), "Conn1.Close");

            // --- ADODB.Connection.Open with MSPersist via vtable IDL defaults ("", "", "", -1) ---
            AdoConnectionObject cnPersist = CreateAdoConnection();
            nint pCnPersist = cnPersist.Head(0);
            nint bMsPersist = Marshal.StringToBSTR("MSPersist");
            try
            {
                AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pCnPersist)[SlotOf(AdoTypes.Connection, "Provider", InvokeKind.PropertyPut)])(pCnPersist, bMsPersist), "Persist.Provider=");
                AssertVtableOk(
                    ((delegate* unmanaged<nint, nint, nint, nint, int, int>)VtableOf(pCnPersist)[SlotOf(AdoTypes.Connection, "Open")])(
                        pCnPersist, bEmpty, bEmpty, bEmpty, -1),
                    "Persist.Open(\"\", \"\", \"\", -1) [IDL defaults]");
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pCnPersist)[SlotOf(AdoTypes.Connection, "Close")])(pCnPersist), "Persist.Close");
            }
            finally
            {
                Marshal.FreeBSTR(bMsPersist);
            }

            // --- ADODB.Connection.Open via vtable with null BSTRs (0, 0, 0, -1) ---
            AdoConnectionObject cn2 = CreateAdoConnection();
            nint pCn2 = cn2.Head(0);
            AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pCn2)[SlotOf(AdoTypes.Connection, "ConnectionString", InvokeKind.PropertyPut)])(pCn2, bConnStr), "Conn2.ConnectionString=");
            AssertVtableOk(
                ((delegate* unmanaged<nint, nint, nint, nint, int, int>)VtableOf(pCn2)[SlotOf(AdoTypes.Connection, "Open")])(
                    pCn2, 0, 0, 0, -1),
                "Conn2.Open(null, null, null, -1)");

            // --- ADODB.Connection.Execute via vtable: NULL RecordsAffected, &Missing RecordsAffected, &liveVar RecordsAffected ---
            nint bSelSql = Marshal.StringToBSTR("SELECT ID, Label FROM Items ORDER BY ID");
            nint bUpdSql = Marshal.StringToBSTR("UPDATE Items SET Label = 'OneX' WHERE ID = 1");
            try
            {
                nint pExecRs1 = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, nint, NativeVariant*, int, nint*, int>)VtableOf(pCn2)[SlotOf(AdoTypes.Connection, "Execute")])(
                        pCn2, bSelSql, null, -1, &pExecRs1),
                    "Connection.Execute(sql, NULL, -1)");
                Assert.NotEqual(0, pExecRs1);
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pExecRs1)[SlotOf(AdoTypes.Recordset, "Close")])(pExecRs1), "ExecRs1.Close");
                Marshal.Release(pExecRs1);

                nint pExecRs2 = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, nint, NativeVariant*, int, nint*, int>)VtableOf(pCn2)[SlotOf(AdoTypes.Connection, "Execute")])(
                        pCn2, bSelSql, &missing, -1, &pExecRs2),
                    "Connection.Execute(sql, &Missing, -1)");
                Assert.NotEqual(0, pExecRs2);
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pExecRs2)[SlotOf(AdoTypes.Recordset, "Close")])(pExecRs2), "ExecRs2.Close");
                Marshal.Release(pExecRs2);

                NativeVariant raOut = default;
                nint pExecRs3 = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, nint, NativeVariant*, int, nint*, int>)VtableOf(pCn2)[SlotOf(AdoTypes.Connection, "Execute")])(
                        pCn2, bUpdSql, &raOut, 128, &pExecRs3),
                    "Connection.Execute(UPDATE, &raOut, 128)");
                Assert.Equal((ushort)VarType.I4, raOut.Vt);
                Assert.Equal(1, *(int*)&raOut.Int64);
                if (pExecRs3 != 0) Marshal.Release(pExecRs3);

                // --- ADODB.Connection.OpenSchema(20, &Missing, &Missing) ---
                nint pSchemaRs = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, int, NativeVariant*, NativeVariant*, nint*, int>)VtableOf(pCn2)[SlotOf(AdoTypes.Connection, "OpenSchema")])(
                        pCn2, 20, &missing, &missing, &pSchemaRs),
                    "Connection.OpenSchema(adSchemaTables, &Missing, &Missing)");
                Assert.NotEqual(0, pSchemaRs);
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pSchemaRs)[SlotOf(AdoTypes.Recordset, "Close")])(pSchemaRs), "SchemaRs.Close");
                Marshal.Release(pSchemaRs);

                // --- ADODB.Command.CreateParameter & Command.Execute via vtable ---
                AdoCommandObject cmd = CreateAdoCommand();
                nint pCmd = cmd.Head(0);
                AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pCmd)[SlotOf(AdoTypes.Command, "ActiveConnection", InvokeKind.PropertyPutRef)])(pCmd, pCn2), "Cmd.ActiveConnection=");
                AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pCmd)[SlotOf(AdoTypes.Command, "CommandText", InvokeKind.PropertyPut)])(pCmd, bSelSql), "Cmd.CommandText=");

                nint pParamDefault = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, nint, int, int, int, NativeVariant*, nint*, int>)VtableOf(pCmd)[SlotOf(AdoTypes.Command, "CreateParameter")])(
                        pCmd, bEmpty, 0, 1, 0, &missing, &pParamDefault),
                    "Command.CreateParameter(\"\", 0, 1, 0, &Missing)");
                Assert.NotEqual(0, pParamDefault);
                Marshal.Release(pParamDefault);

                nint pParamNullBstr = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, nint, int, int, int, NativeVariant*, nint*, int>)VtableOf(pCmd)[SlotOf(AdoTypes.Command, "CreateParameter")])(
                        pCmd, 0, 0, 1, 0, &missing, &pParamNullBstr),
                    "Command.CreateParameter(null, 0, 1, 0, &Missing)");
                Assert.NotEqual(0, pParamNullBstr);
                Marshal.Release(pParamNullBstr);

                nint pCmdRs1 = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int, nint*, int>)VtableOf(pCmd)[SlotOf(AdoTypes.Command, "Execute")])(
                        pCmd, null, null, -1, &pCmdRs1),
                    "Command.Execute(NULL, NULL, -1)");
                Assert.NotEqual(0, pCmdRs1);
                AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pCmdRs1)[SlotOf(AdoTypes.Recordset, "Close")])(pCmdRs1), "CmdRs1.Close");
                Marshal.Release(pCmdRs1);

                NativeVariant cmdRa = default;
                AssertVtableOk(((delegate* unmanaged<nint, nint, int>)VtableOf(pCmd)[SlotOf(AdoTypes.Command, "CommandText", InvokeKind.PropertyPut)])(pCmd, bUpdSql), "Cmd.CommandText=UPDATE");
                nint pCmdRs2 = 0;
                AssertVtableOk(
                    ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int, nint*, int>)VtableOf(pCmd)[SlotOf(AdoTypes.Command, "Execute")])(
                        pCmd, &cmdRa, &missing, 128, &pCmdRs2),
                    "Command.Execute(&cmdRa, &Missing, 128)");
                Assert.Equal((ushort)VarType.I4, cmdRa.Vt);
                Assert.Equal(1, *(int*)&cmdRa.Int64);
                if (pCmdRs2 != 0) Marshal.Release(pCmdRs2);

                // Unconnected Command.Execute(NULL, NULL, -1) -> 0x800A0E7D (matching late-bound Execute())
                AdoCommandObject unconnectedCmd = CreateAdoCommand();
                nint pUnconnCmd = unconnectedCmd.Head(0);
                nint pUnconnRs = 0;
                int unconnHr = ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int, nint*, int>)VtableOf(pUnconnCmd)[SlotOf(AdoTypes.Command, "Execute")])(
                    pUnconnCmd, null, null, -1, &pUnconnRs);
                Assert.Equal(unchecked((int)0x800A0E7D), unconnHr);
                Assert.Equal(0, pUnconnRs);
                _ = ReadAndClearErrorInfo();

                // --- ADODB.Recordset vtable sweep (server keyset + client batch) ---
                AdoRecordsetObject rs = CreateAdoRecordset();
                nint pRs = rs.Head(0);
                NativeVariant vSrc = BstrVar("SELECT ID, Label FROM Items ORDER BY ID");
                NativeVariant vCn = DispatchVar(pCn2);
                try
                {
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int, int, int, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "Open")])(
                            pRs, &vSrc, &vCn, 1, 3, 1),
                        "Recordset.Open(src, cn, adOpenKeyset, adLockOptimistic, adCmdText)");

                    // Move(1, &Missing), Find(crit, 0, 1, &Missing), GetRows(-1, &Missing, &Missing), Requery(-1)
                    AssertVtableOk(((delegate* unmanaged<nint, int, NativeVariant*, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "Move")])(pRs, 1, &missing), "ADO RS.Move(1, &Missing)");
                    AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "MoveFirst")])(pRs), "ADO RS.MoveFirst");

                    nint bFindCrit = Marshal.StringToBSTR("ID = 2");
                    try
                    {
                        AssertVtableOk(
                            ((delegate* unmanaged<nint, nint, int, int, NativeVariant*, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "Find")])(
                                pRs, bFindCrit, 0, 1, &missing),
                            "ADO RS.Find(crit, 0, 1, &Missing)");
                    }
                    finally
                    {
                        Marshal.FreeBSTR(bFindCrit);
                    }

                    NativeVariant adoRows = default;
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, int, NativeVariant*, NativeVariant*, NativeVariant*, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "GetRows")])(
                            pRs, -1, &missing, &missing, &adoRows),
                        "ADO RS.GetRows(-1, &Missing, &Missing)");
                    ClearVar(ref adoRows);

                    AssertVtableOk(((delegate* unmanaged<nint, int, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "Requery")])(pRs, -1), "ADO RS.Requery(-1)");

                    // AddNew(&Missing, &Missing) + Update(&Missing, &Missing) + Delete(1)
                    AssertVtableOk(((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "AddNew")])(pRs, &missing, &missing), "ADO RS.AddNew(&Missing, &Missing)");
                    nint pFlds = TakeDispatch(Get(rs, "Fields"));
                    DispatchObject fldsObj = ComObject.Recover<DispatchObject>(pFlds);
                    DispatchObject fId = Item(fldsObj, "ID");
                    DispatchObject fLbl = Item(fldsObj, "Label");
                    Ok(Put(fId, "Value", 4));
                    Ok(Put(fLbl, "Value", "Four"));
                    Marshal.Release(pFlds);
                    AssertVtableOk(((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "Update")])(pRs, &missing, &missing), "ADO RS.Update(&Missing, &Missing)");
                    AssertVtableOk(((delegate* unmanaged<nint, int, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "Delete")])(pRs, 1), "ADO RS.Delete(adAffectCurrent=1)");

                    // NextRecordset(NULL) -> expected ADO error 0x800A0CB3 (not E_NOTIMPL / crash)
                    nint pNextRs = 0;
                    int nextHr = ((delegate* unmanaged<nint, NativeVariant*, nint*, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "NextRecordset")])(pRs, null, &pNextRs);
                    Assert.Equal(unchecked((int)0x800A0CB3), nextHr);
                    Assert.Equal(0, pNextRs);
                    _ = ReadAndClearErrorInfo();

                    AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pRs)[SlotOf(AdoTypes.Recordset, "Close")])(pRs), "ADO RS.Close");

                    // Client batch Recordset: Save(&savePath, 0), Clone(-1), Resync(3, 2), UpdateBatch(3), CancelBatch(3), GetString(2, -1, "", "", "")
                    AdoRecordsetObject rsBatch = CreateAdoRecordset();
                    nint pBatch = rsBatch.Head(0);
                    AssertVtableOk(((delegate* unmanaged<nint, int, int>)VtableOf(pBatch)[SlotOf(AdoTypes.Recordset, "CursorLocation", InvokeKind.PropertyPut)])(pBatch, 3), "Batch.CursorLocation=3");
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, NativeVariant*, NativeVariant*, int, int, int, int>)VtableOf(pBatch)[SlotOf(AdoTypes.Recordset, "Open")])(
                            pBatch, &vSrc, &vCn, 3, 4, -1),
                        "Batch.Open(src, cn, adOpenStatic, adLockBatchOptimistic, -1)");

                    nint pClone = 0;
                    AssertVtableOk(((delegate* unmanaged<nint, int, nint*, int>)VtableOf(pBatch)[SlotOf(AdoTypes.Recordset, "Clone")])(pBatch, -1, &pClone), "Batch.Clone(-1)");
                    Assert.NotEqual(0, pClone);
                    AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pClone)[SlotOf(AdoTypes.Recordset, "Close")])(pClone), "Batch Clone.Close");
                    Marshal.Release(pClone);

                    NativeVariant vSavePath = BstrVar(savePath);
                    try
                    {
                        AssertVtableOk(
                            ((delegate* unmanaged<nint, NativeVariant*, int, int>)VtableOf(pBatch)[SlotOf(AdoTypes.Recordset, "Save")])(
                                pBatch, &vSavePath, 0),
                            "Batch.Save(&path, adPersistADTG=0)");
                    }
                    finally
                    {
                        ClearVar(ref vSavePath);
                    }

                    AssertVtableOk(((delegate* unmanaged<nint, int, int>)VtableOf(pBatch)[SlotOf(AdoTypes.Recordset, "CancelBatch")])(pBatch, 3), "Batch.CancelBatch(adAffectAll=3)");
                    AssertVtableOk(((delegate* unmanaged<nint, int, int>)VtableOf(pBatch)[SlotOf(AdoTypes.Recordset, "UpdateBatch")])(pBatch, 3), "Batch.UpdateBatch(adAffectAll=3)");
                    AssertVtableOk(((delegate* unmanaged<nint, int, int, int>)VtableOf(pBatch)[SlotOf(AdoTypes.Recordset, "Resync")])(pBatch, 3, 2), "Batch.Resync(3, 2)");

                    nint clipBstr = 0;
                    AssertVtableOk(
                        ((delegate* unmanaged<nint, int, int, nint, nint, nint, nint*, int>)VtableOf(pBatch)[SlotOf(AdoTypes.Recordset, "GetString")])(
                            pBatch, 2, -1, bEmpty, bEmpty, bEmpty, &clipBstr),
                        "Batch.GetString(2, -1, \"\", \"\", \"\")");
                    Assert.NotEqual(0, clipBstr);
                    string clip = Marshal.PtrToStringBSTR(clipBstr);
                    Marshal.FreeBSTR(clipBstr);
                    Assert.Equal("1\tOneX\r2\tTwo\r3\tThree\r", clip);

                    AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pBatch)[SlotOf(AdoTypes.Recordset, "Close")])(pBatch), "Batch.Close");
                }
                finally
                {
                    ClearVar(ref vSrc);
                }
            }
            finally
            {
                Marshal.FreeBSTR(bSelSql);
                Marshal.FreeBSTR(bUpdSql);
            }

            AssertVtableOk(((delegate* unmanaged<nint, int>)VtableOf(pCn2)[SlotOf(AdoTypes.Connection, "Close")])(pCn2), "Conn2.Close");
        }
        finally
        {
            Marshal.FreeBSTR(bEmpty);
            Marshal.FreeBSTR(bConnStr);
            Marshal.FreeBSTR(bProvider);
            Marshal.FreeBSTR(bPath);
        }

        Assert.Equal(violationsBefore, ModuleLifetime.LifecycleViolations);
    }
}
