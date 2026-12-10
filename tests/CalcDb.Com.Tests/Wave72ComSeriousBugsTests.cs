using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Targeted parity and regression tests for COM/ADO/ADOX/DAO fixes in Wave 72
/// (R-ADO-1, R-ADOX-1, R-DAO-1, R-SQL-1, II-12, II-13, W-08, W-09).
/// </summary>
public sealed unsafe class Wave72ComSeriousBugsTests : ComManagedTestBase
{
    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return (AdoxCatalogObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private DispatchObject CreateAdoxTable()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, CalcDb.Com.Ado.AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private nint AllocByRefVariant(VarType targetVt, long rawInt64 = 0, nint rawPointer = 0)
    {
        var inner = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        inner->Vt = (ushort)targetVt;
        if (rawPointer != 0)
        {
            inner->Pointer = rawPointer;
        }
        else
        {
            inner->Int64 = rawInt64;
        }
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)(VarType.ByRef | VarType.Variant);
        cell->Pointer = (nint)inner;
        return (nint)cell;
    }

    private static void FreeByRefVariant(nint outerCell, bool freeInnerBstr = false)
    {
        var cell = (NativeVariant*)outerCell;
        var inner = (NativeVariant*)cell->Pointer;
        if (inner is not null)
        {
            if (freeInnerBstr && (VarType)inner->Vt == VarType.Bstr && inner->Pointer != 0)
            {
                Marshal.FreeBSTR(inner->Pointer);
            }
            NativeMemory.Free(inner);
        }
        NativeMemory.Free(cell);
    }

    private nint AllocDirectByRef(VarType targetVt, long rawInt64 = 0, nint rawPointer = 0)
    {
        nint* slot = (nint*)NativeMemory.AllocZeroed((nuint)sizeof(nint) * 2);
        if (rawPointer != 0)
        {
            slot[0] = rawPointer;
        }
        else
        {
            *(long*)slot = rawInt64;
        }
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)(VarType.ByRef | targetVt);
        cell->Pointer = (nint)slot;
        return (nint)cell;
    }

    private static void FreeDirectByRef(nint outerCell, bool freeBstrSlot = false)
    {
        var cell = (NativeVariant*)outerCell;
        if (cell->Pointer != 0)
        {
            if (freeBstrSlot)
            {
                nint bstr = *(nint*)cell->Pointer;
                if (bstr != 0)
                {
                    Marshal.FreeBSTR(bstr);
                }
            }
            NativeMemory.Free((void*)cell->Pointer);
        }
        NativeMemory.Free(cell);
    }

    private static byte[] BytesOf(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Single(shape);
        byte[] bytes = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), shape[0].Count).ToArray();
        result.ReleaseUntaken();
        return bytes;
    }

    private static object?[,] VariantGridOf(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Array | VarType.Variant, (VarType)v.Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
        Assert.Equal(2, shape.Length);
        var grid = new object?[shape[0].Count, shape[1].Count];
        for (int c = 0; c < shape[0].Count; c++)
        {
            for (int r = 0; r < shape[1].Count; r++)
            {
                NativeVariant* elem = (NativeVariant*)SafeArrays.ElementPointer(
                    v.Pointer, shape[0].Lower + c, shape[1].Lower + r);
                grid[c, r] = (VarType)elem->Vt switch
                {
                    VarType.I4 => *(int*)&elem->Int64,
                    VarType.I2 => *(short*)&elem->Int64,
                    VarType.UI1 => *(byte*)&elem->Int64,
                    VarType.Bstr => elem->Pointer == 0 ? "" : Marshal.PtrToStringBSTR(elem->Pointer),
                    VarType.Null => DBNull.Value,
                    VarType.Empty => null,
                    _ => (VarType)elem->Vt,
                };
            }
        }
        result.ReleaseUntaken();
        return grid;
    }

    private static string InvokeDispatchStringMethod(DispatchObject target, string member, params NativeVariant[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, InvokeKind.Method);
        NativeVariant* rgvarg = stackalloc NativeVariant[Math.Max(args.Length, 1)];
        for (int i = 0; i < args.Length; i++)
        {
            rgvarg[args.Length - 1 - i] = args[i];
        }
        DispParams dp = new() { Args = args.Length > 0 ? (nint)rgvarg : 0, ArgCount = (uint)args.Length };
        NativeVariant result = default;
        ExcepInfo ex = default;
        uint argErr = 0;
        nint disp = 0;
        Assert.Equal(HResults.S_OK, target.QueryInterface(NativeRoute.IidIDispatch, &disp));
        try
        {
            nint* vt = *(nint**)disp;
            Guid iidNull = Guid.Empty;
            int hr = ((delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)vt[6])(
                disp, decl.MemberId, &iidNull, 1033, 1, &dp, &result, &ex, &argErr);
            Assert.Equal(HResults.S_OK, hr);
            Assert.Equal((ushort)VarType.Bstr, result.Vt);
            return result.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(result.Pointer);
        }
        finally
        {
            _ = VariantClear(&result);
            if (ex.Source != 0) Marshal.FreeBSTR(ex.Source);
            if (ex.Description != 0) Marshal.FreeBSTR(ex.Description);
            if (ex.HelpFile != 0) Marshal.FreeBSTR(ex.HelpFile);
            if (disp != 0) Marshal.Release(disp);
        }
    }

    private static CallResult CallWithRawCell(DispatchObject target, string member, InvokeKind kind, params nint[] cells)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        var argPtrs = new nint[decl.Parameters.Count];
        for (int i = 0; i < cells.Length && i < argPtrs.Length; i++)
        {
            argPtrs[i] = cells[i];
        }
        return target.Run(decl, argPtrs);
    }

    private string CreateSampleDb(string tag)
    {
        string path = TempPath($"_{tag}.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(40), B BYTE, O LONGBINARY)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T (Name, B) VALUES ('alpha', 10)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T (Name, B) VALUES ('beta', 20)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T (Name, B) VALUES ('gamma', 30)", 128));
        Ok(Method(db, "Close"));
        return path;
    }

    // -------------------------------------------------------------------------
    // 1. BUG-REV-075: AdoBulk.GetString chunk guard, ByRef Empty optional args,
    //    and AdoEnumVariant.QueryInterfaceEntry null iid guard.
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev075_AdoBulkGetStringChunkGuardByRefEmptyAndEnumVariantNullIid()
    {
        string path = CreateSampleDb("w72_bulk_rev075");
        AdoConnectionObject cn = OpenAceConnection(path);

        // Seed OLE column O on row 1 so Field.GetChunk activates chunk state on (2, 0, 1) and (3, 3, 1).
        AdoRecordsetObject seedRs = CreateAdoRecordset();
        Ok(Method(seedRs, "Open", "SELECT ID, O FROM T ORDER BY ID", cn, 1, 3, 1));
        DispatchObject seedO = Item(Recover<DispatchObject>(Ok(Get(seedRs, "Fields"))), "O");
        Ok(Put(seedO, "Value", new byte[] { 1, 2, 3, 4, 5, 6 }));
        Ok(Method(seedRs, "Update"));
        Ok(Method(seedRs, "Close"));

        // Server ForwardOnly (2, 0, 1): GetString refuses before row-seeking loop so row cursor stays on row 1.
        AdoRecordsetObject srvRs = CreateAdoRecordset();
        Ok(Put(srvRs, "CursorLocation", 2));
        Ok(Method(srvRs, "Open", "SELECT ID, Name, O FROM T ORDER BY ID", cn, 0, 1, 1));
        DispatchObject srvFields = Recover<DispatchObject>(Ok(Get(srvRs, "Fields")));
        DispatchObject srvO = Item(srvFields, "O");
        byte[] chunk = BytesOf(Ok(Method(srvO, "GetChunk", 2)));
        Assert.Equal(2, chunk.Length);
        Failure fSrvGetString = Fail(Method(srvRs, "GetString"));
        Assert.StartsWith("NotModelled.AdoGetStringAfterGetChunk", fSrvGetString.Description, StringComparison.Ordinal);
        // Cursor was NOT drained to EOF by the loop; MoveNext moves to row 2 (ID = 2).
        Ok(Method(srvRs, "MoveNext"));
        Assert.False((short)Ok(Get(srvRs, "EOF")).Scalar.Int64 != 0);
        Assert.Equal(2, Int32Value(Ok(Get(Item(srvFields, "ID"), "Value"))));
        Ok(Method(srvRs, "Close"));

        // Client Static (3, 3, 1): GetString refuses NotModelled.AdoGetChunkNavigation before loop; stays at row 1.
        AdoRecordsetObject cliChunkRs = CreateAdoRecordset();
        Ok(Put(cliChunkRs, "CursorLocation", 3));
        Ok(Method(cliChunkRs, "Open", "SELECT ID, Name, O FROM T ORDER BY ID", cn, 3, 1, 1));
        DispatchObject cliO = Item(Recover<DispatchObject>(Ok(Get(cliChunkRs, "Fields"))), "O");
        _ = Ok(Method(cliO, "GetChunk", 2));
        Failure fCliGetString = Fail(Method(cliChunkRs, "GetString"));
        Assert.StartsWith("NotModelled.AdoGetChunkNavigation", fCliGetString.Description, StringComparison.Ordinal);
        Assert.Equal(1, Int32Value(Ok(Get(cliChunkRs, "AbsolutePosition"))));
        Ok(Method(cliChunkRs, "Close"));

        // ByRef VT_VARIANT -> VT_EMPTY optional args on GetRows & GetString, plus ByRef VT_VARIANT -> VT_BSTR delimiter.
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Put(rs, "CursorLocation", 3));
        Ok(Method(rs, "Open", "SELECT ID, Name FROM T ORDER BY ID", cn, 3, 1, 1));

        nint byRefEmpty1 = AllocByRefVariant(VarType.Empty);
        nint byRefEmpty2 = AllocByRefVariant(VarType.Empty);
        nint byRefEmpty3 = AllocByRefVariant(VarType.Empty);
        nint byRefEmpty4 = AllocByRefVariant(VarType.Empty);
        nint byRefEmpty5 = AllocByRefVariant(VarType.Empty);
        nint sepBstr = Marshal.StringToBSTR("|");
        nint byRefSep = AllocByRefVariant(VarType.Bstr, rawPointer: sepBstr);
        try
        {
            CallResult grRes = Ok(CallWithRawCell(rs, "GetRows", InvokeKind.Method, byRefEmpty1, byRefEmpty2, byRefEmpty3));
            object?[,] grid = VariantGridOf(grRes);
            Assert.Equal(2, grid.GetLength(0));
            Assert.Equal(3, grid.GetLength(1));
            Assert.Equal(1, grid[0, 0]);
            Assert.Equal("gamma", grid[1, 2]);
            Assert.True((short)Ok(Get(rs, "EOF")).Scalar.Int64 != 0);

            Ok(Method(rs, "MoveFirst"));
            string gsDefault = TextValue(Ok(CallWithRawCell(rs, "GetString", InvokeKind.Method,
                byRefEmpty1, byRefEmpty2, byRefEmpty3, byRefEmpty4, byRefEmpty5)));
            Assert.Equal("1\talpha\r2\tbeta\r3\tgamma\r", gsDefault);

            // Via IDispatch::Invoke (exercising HasNonBstrGetStringDelimiter with ByRef Variant -> BSTR).
            Ok(Method(rs, "MoveFirst"));
            using OwnedVariant missingFmt = OwnedVariant.Missing();
            using OwnedVariant missingRows = OwnedVariant.Missing();
            string gsDispatch = InvokeDispatchStringMethod(rs, "GetString",
                *missingFmt.Pointer,
                *missingRows.Pointer,
                *(NativeVariant*)byRefSep);
            Assert.Equal("1|alpha\r2|beta\r3|gamma\r", gsDispatch);
        }
        finally
        {
            FreeByRefVariant(byRefEmpty1);
            FreeByRefVariant(byRefEmpty2);
            FreeByRefVariant(byRefEmpty3);
            FreeByRefVariant(byRefEmpty4);
            FreeByRefVariant(byRefEmpty5);
            FreeByRefVariant(byRefSep, freeInnerBstr: true);
        }

        // AdoEnumVariant.QueryInterfaceEntry: null iid or null result returns E_POINTER instead of crashing.
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        CallResult enumRes = Ok(Method(fields, "_NewEnum"));
        using OwnedVariant enumVal = enumRes.Value!;
        nint enumPtr = enumVal.Pointer->Pointer;
        nint* enumVt = *(nint**)enumPtr;
        var qi = (delegate* unmanaged<nint, Guid*, nint*, int>)enumVt[0];
        nint dummyOut = 0;
        Guid iidUnknown = new("00000000-0000-0000-C000-000000000046");
        Assert.Equal(HResults.E_POINTER, qi(enumPtr, null, &dummyOut));
        Assert.Equal(HResults.E_POINTER, qi(enumPtr, &iidUnknown, null));
        Assert.Equal(HResults.E_POINTER, qi(enumPtr, null, null));

        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. BUG-REV-081: ADOX Column.ParentCatalog Put/PutRef, Tables.Append ParentCatalog
    //    binding, Columns.Append DISP_E_PARAMNOTFOUND optional args, ByRef Nothing, and
    //    AdoSchema Definition/Relationships error propagation.
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev081_AdoxColumnParentCatalogMissingAppendArgsByRefNothingAndSchemaErrors()
    {
        string path = TempPath("_w72_adox_rev081.accdb");
        AdoxCatalogObject cat = CreateAdoxCatalog();
        AdoConnectionObject cn = Recover<AdoConnectionObject>(
            Ok(Method(cat, "Create", $"Provider=Microsoft.ACE.OLEDB.16.0;Data Source={path}")));

        // 1) AdoxColumnObject.PutRef / Put("ParentCatalog") unlocks Properties("Autoincrement") on a draft Column.
        DispatchObject tbl1 = CreateAdoxTable();
        Ok(Put(tbl1, "Name", "TColParent"));
        DispatchObject cols1 = Recover<DispatchObject>(Ok(Get(tbl1, "Columns")));
        Ok(Method(cols1, "Append", "ID", 3));
        DispatchObject colId = Item(cols1, "ID");
        Assert.Equal(VarType.Empty, (VarType)Ok(Get(colId, "ParentCatalog")).Scalar.Vt);
        Ok(PutRef(colId, "ParentCatalog", cat));
        Assert.Same(cat, Recover<AdoxCatalogObject>(Ok(Get(colId, "ParentCatalog"))));
        DispatchObject idProps = Recover<DispatchObject>(Ok(Get(colId, "Properties")));
        Assert.Equal(15, Int32Value(Ok(Get(idProps, "Count"))));
        Ok(Put(Item(idProps, "Autoincrement"), "Value", true));

        // Also test Put("ParentCatalog", ByRef Nothing) and Put("ParentCatalog", cat).
        nint byRefDispNull = AllocDirectByRef(VarType.Dispatch, rawPointer: 0);
        try
        {
            Ok(CallWithRawCell(colId, "ParentCatalog", InvokeKind.PropertyPutRef, byRefDispNull));
            Assert.Equal(VarType.Empty, (VarType)Ok(Get(colId, "ParentCatalog")).Scalar.Vt);
            Ok(Put(colId, "ParentCatalog", cat));
            Assert.Same(cat, Recover<AdoxCatalogObject>(Ok(Get(colId, "ParentCatalog"))));
        }
        finally
        {
            FreeDirectByRef(byRefDispNull);
        }

        // 2) AdoxColumnsObject.Append with DISP_E_PARAMNOTFOUND omitted optional Type/DefinedSize
        //    (evidence/r-q68-ready-gate/adox-autogenerate-and-ado-ddl-guid-accdb 4081d67d77.a1,
        //     evidence/r-q74-lab-ready-gate/adox-types-create-views-delete-and-parentcatalog-accdb 8cfe58fbd6.a1, R-ADOX-1).
        Ok(Method(cols1, "Append", "Label", Missing(), 50));
        DispatchObject colLabel = Item(cols1, "Label");
        Assert.Equal(202, Int32Value(Ok(Get(colLabel, "Type"))));
        Assert.Equal(50, Int32Value(Ok(Get(colLabel, "DefinedSize"))));

        nint byRefMissingType = AllocByRefVariant(VarType.Error, unchecked((int)0x80020004));
        nint byRefMissingSize = AllocByRefVariant(VarType.Error, unchecked((int)0x80020004));
        try
        {
            nint nameCell = AllocArg("Notes");
            Ok(CallWithRawCell(cols1, "Append", InvokeKind.Method, nameCell, byRefMissingType, byRefMissingSize));
            DispatchObject colNotes = Item(cols1, "Notes");
            Assert.Equal(202, Int32Value(Ok(Get(colNotes, "Type"))));
            Assert.Equal(0, Int32Value(Ok(Get(colNotes, "DefinedSize"))));
        }
        finally
        {
            FreeByRefVariant(byRefMissingType);
            FreeByRefVariant(byRefMissingSize);
        }

        // 3) AdoxTablesObject.Append binds _catalog onto draft table (and columns with null ParentCatalog).
        DispatchObject tblDraft = CreateAdoxTable();
        Ok(Put(tblDraft, "Name", "TDraftBound"));
        DispatchObject colsDraft = Recover<DispatchObject>(Ok(Get(tblDraft, "Columns")));
        Ok(Method(colsDraft, "Append", "ID", 3));
        DispatchObject draftId = Item(colsDraft, "ID");
        Assert.Equal(VarType.Empty, (VarType)Ok(Get(tblDraft, "ParentCatalog")).Scalar.Vt);
        Assert.Equal(VarType.Empty, (VarType)Ok(Get(draftId, "ParentCatalog")).Scalar.Vt);

        DispatchObject tables = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        Ok(Method(tables, "Append", tbl1));
        Ok(Method(tables, "Append", tblDraft));
        Assert.Same(cat, Recover<AdoxCatalogObject>(Ok(Get(tblDraft, "ParentCatalog"))));
        Assert.Same(cat, Recover<AdoxCatalogObject>(Ok(Get(draftId, "ParentCatalog"))));
        Assert.Same(cat, Recover<AdoxCatalogObject>(Ok(Get(Item(tables, "TDraftBound"), "ParentCatalog"))));

        // 4) ByRef Nothing (VT_BYREF|VT_DISPATCH -> 0 and VT_BYREF|VT_VARIANT -> VT_DISPATCH(0)) on
        //    AdoxTableObject.PutParentCatalog and AdoxCatalogObject.PutActiveConnection.
        nint byRefDirectNothing = AllocDirectByRef(VarType.Dispatch, rawPointer: 0);
        nint byRefVarNothing = AllocByRefVariant(VarType.Dispatch, rawPointer: 0);
        try
        {
            DispatchObject tblNothing = CreateAdoxTable();
            Ok(PutRef(tblNothing, "ParentCatalog", cat));
            Assert.Same(cat, Recover<AdoxCatalogObject>(Ok(Get(tblNothing, "ParentCatalog"))));
            Ok(CallWithRawCell(tblNothing, "ParentCatalog", InvokeKind.PropertyPutRef, byRefDirectNothing));
            Assert.Equal(VarType.Empty, (VarType)Ok(Get(tblNothing, "ParentCatalog")).Scalar.Vt);

            Ok(PutRef(tblNothing, "ParentCatalog", cat));
            Ok(CallWithRawCell(tblNothing, "ParentCatalog", InvokeKind.PropertyPut, byRefVarNothing));
            Assert.Equal(VarType.Empty, (VarType)Ok(Get(tblNothing, "ParentCatalog")).Scalar.Vt);

            Ok(CallWithRawCell(cat, "ActiveConnection", InvokeKind.PropertyPutRef, byRefDirectNothing));
            Assert.Equal(VarType.Empty, (VarType)Ok(Get(cat, "ActiveConnection")).Scalar.Vt);
            Ok(PutRef(cat, "ActiveConnection", cn));
            Assert.Same(cn, Recover<AdoConnectionObject>(Ok(Get(cat, "ActiveConnection"))));
            Ok(CallWithRawCell(cat, "ActiveConnection", InvokeKind.PropertyPut, byRefVarNothing));
            Assert.Equal(VarType.Empty, (VarType)Ok(Get(cat, "ActiveConnection")).Scalar.Vt);
        }
        finally
        {
            FreeDirectByRef(byRefDirectNothing);
            FreeByRefVariant(byRefVarNothing);
        }
        Ok(Method(cn, "Close"));

        // 5) AdoSchema error propagation (R-ADO-1 ADO-SCHEMA, evidence/r-q62-ready-gate/...b4f49df021.a1):
        //    corrupted user TableDef page and corrupted MSysRelationships TableDef page must refuse by name
        //    instead of silently dropping tables or constraints.
        string schemaBase = TempPath("_w72_schema_base.accdb");
        DatabaseObject daoSeed = CreateDaoDatabase(schemaBase);
        Ok(Method(daoSeed, "Execute", "CREATE TABLE Parent (ID LONG CONSTRAINT PK_P PRIMARY KEY)", 128));
        Ok(Method(daoSeed, "Execute", "CREATE TABLE Child (CID LONG CONSTRAINT PK_C PRIMARY KEY, PID LONG, CONSTRAINT FK_C FOREIGN KEY (PID) REFERENCES Parent (ID))", 128));
        uint childPageId = (uint)daoSeed.Catalog.LocalTables(daoSeed.Format)
            .First(e => string.Equals(e.Name, "Child", StringComparison.OrdinalIgnoreCase)).Id;
        uint relPageId = (uint)daoSeed.Catalog.LocalTables(daoSeed.Format)
            .First(e => string.Equals(e.Name, "MSysRelationships", StringComparison.OrdinalIgnoreCase)).Id;
        Ok(Method(daoSeed, "Close"));

        string badTdefPath = TempPath("_w72_schema_bad_tdef.accdb");
        byte[] tdefBytes = File.ReadAllBytes(schemaBase);
        tdefBytes[(int)childPageId * 4096] = 0xFF;
        File.WriteAllBytes(badTdefPath, tdefBytes);

        AdoConnectionObject badTdefCn = OpenAceConnection(badTdefPath);
        foreach (int schemaId in new[] { 4, 12, 28, 27, 6, 8, 10 })
        {
            Failure f = Fail(Method(badTdefCn, "OpenSchema", schemaId));
            Assert.StartsWith("NotModelled.AdoOpenSchema", f.Description, StringComparison.Ordinal);
        }
        AdoxCatalogObject badCat = CreateAdoxCatalog();
        Ok(PutRef(badCat, "ActiveConnection", badTdefCn));
        DispatchObject badTables = Recover<DispatchObject>(Ok(Get(badCat, "Tables")));
        DispatchObject badChildCols = Recover<DispatchObject>(Ok(Get(Item(badTables, "Child"), "Columns")));
        Failure fBadCols = Fail(Get(badChildCols, "Count"));
        Assert.StartsWith("NotModelled.AdoxTableColumns", fBadCols.Description, StringComparison.Ordinal);
        Ok(Method(badTdefCn, "Close"));

        string badRelPath = TempPath("_w72_schema_bad_rel.accdb");
        byte[] relBytes = File.ReadAllBytes(schemaBase);
        relBytes[(int)relPageId * 4096] = 0xFF;
        File.WriteAllBytes(badRelPath, relBytes);

        AdoConnectionObject badRelCn = OpenAceConnection(badRelPath);
        foreach (int schemaId in new[] { 27, 6, 8, 9, 10 })
        {
            Failure f = Fail(Method(badRelCn, "OpenSchema", schemaId));
            Assert.StartsWith("NotModelled.AdoOpenSchema", f.Description, StringComparison.Ordinal);
        }
        Ok(Method(badRelCn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. BUG-REV-084: Recordset ByRef Variant dereferencing in TryResolveFieldOrdinal,
    //    IsArrayArg, IsNonBstrDelimiter, PutFilter; UpdateBatch refusal message.
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev084_RecordsetByRefFieldOrdinalArrayFilterAndUpdateBatchMessage()
    {
        string path = CreateSampleDb("w72_rs_rev084");
        AdoConnectionObject cn = OpenAceConnection(path);

        // Server Keyset (2, 1, 3): AddNew/Update with VT_BYREF|VT_VARIANT -> VT_BSTR field name,
        // Update with VT_BYREF|VT_VARIANT -> VT_EMPTY -> 0x800A0CC1, and ByRef Variant -> Array.
        AdoRecordsetObject ks = CreateAdoRecordset();
        Ok(Put(ks, "CursorLocation", 2));
        Ok(Method(ks, "Open", "SELECT ID, Name FROM T ORDER BY ID", cn, 1, 3, 1));
        nint nameBstr = Marshal.StringToBSTR("Name");
        nint byRefFieldName = AllocByRefVariant(VarType.Bstr, rawPointer: nameBstr);
        nint byRefFieldEmpty = AllocByRefVariant(VarType.Empty);
        nint valUpdated = AllocArg("alpha-upd");
        nint valAdded = AllocArg("delta");
        nint psaArr = SafeArrays.Create(VarType.Variant, (0, 1));
        nint byRefArr = AllocByRefVariant(VarType.Array | VarType.Variant, rawPointer: psaArr);
        try
        {
            Ok(CallWithRawCell(ks, "Update", InvokeKind.Method, byRefFieldName, valUpdated));
            Assert.Equal("alpha-upd", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ks, "Fields"))), "Name"), "Value"))));

            Ok(CallWithRawCell(ks, "AddNew", InvokeKind.Method, byRefFieldName, valAdded));
            Assert.Equal("delta", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(ks, "Fields"))), "Name"), "Value"))));

            Failure fEmptyUpd = Fail(CallWithRawCell(ks, "Update", InvokeKind.Method, byRefFieldEmpty, valUpdated));
            Assert.Equal(unchecked((int)0x800A0CC1), fEmptyUpd.Scode);

            Failure fArrAdd = Fail(CallWithRawCell(ks, "AddNew", InvokeKind.Method, byRefArr, byRefArr));
            Assert.Contains("array FieldList/Values", fArrAdd.Description, StringComparison.Ordinal);

            Failure fArrUpd = Fail(CallWithRawCell(ks, "Update", InvokeKind.Method, byRefArr, byRefArr));
            Assert.Contains("array Fields/Values", fArrUpd.Description, StringComparison.Ordinal);
        }
        finally
        {
            FreeByRefVariant(byRefFieldName, freeInnerBstr: true);
            FreeByRefVariant(byRefFieldEmpty);
            _ = SafeArrayDestroy(psaArr);
            FreeByRefVariant(byRefArr);
        }
        Ok(Method(ks, "Close"));

        // Client Batch (3, 3, 4): Update/AddNew & PutFilter with VT_BYREF|VT_VARIANT -> VT_I4 / VT_BSTR.
        AdoRecordsetObject cb = CreateAdoRecordset();
        Ok(Put(cb, "CursorLocation", 3));
        Ok(Method(cb, "Open", "SELECT ID, Name FROM T ORDER BY ID", cn, 3, 4, 1));

        nint filterStr = Marshal.StringToBSTR("ID > 1");
        nint byRefFilterStr = AllocByRefVariant(VarType.Bstr, rawPointer: filterStr);
        nint byRefFilterNone = AllocByRefVariant(VarType.I4, rawInt64: 0);
        try
        {
            Ok(CallWithRawCell(cb, "Filter", InvokeKind.PropertyPut, byRefFilterStr));
            Assert.Equal(3, Int32Value(Ok(Get(cb, "RecordCount"))));
            Ok(CallWithRawCell(cb, "Filter", InvokeKind.PropertyPut, byRefFilterNone));
            Assert.Equal(4, Int32Value(Ok(Get(cb, "RecordCount"))));
        }
        finally
        {
            FreeByRefVariant(byRefFilterStr, freeInnerBstr: true);
            FreeByRefVariant(byRefFilterNone);
        }
        Ok(Method(cb, "Close"));
        Ok(Method(cn, "Close"));

        // Fabricated connectionless Recordset.UpdateBatch reports "Recordset.UpdateBatch...", not "CancelBatch".
        AdoRecordsetObject fab = CreateAdoRecordset();
        DispatchObject fabFields = Recover<DispatchObject>(Ok(Get(fab, "Fields")));
        Ok(Method(fabFields, "Append", "A", 3));
        Ok(Method(fab, "Open"));
        Failure fFabUpd = Fail(Method(fab, "UpdateBatch"));
        Assert.Contains("Recordset.UpdateBatch on a fabricated connectionless Recordset", fFabUpd.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("CancelBatch", fFabUpd.Description, StringComparison.Ordinal);
        Ok(Method(fab, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. BUG-REV-087: Recordset.Open omitted Source, null BSTR ("") across
    //    PutSort/PutSource/PutActiveConnection/Open, and PutSort/Find ByRef Null/Empty.
    // -------------------------------------------------------------------------

    [Fact]
    public void BugRev087_RecordsetOpenMissingSourceNullBstrAndSortFindByRefVariants()
    {
        string path = CreateSampleDb("w72_rs_rev087");
        AdoConnectionObject cn = OpenAceConnection(path);

        // 1) Open with pre-assigned Source and omitted DISP_E_PARAMNOTFOUND Source argument.
        AdoRecordsetObject rsMissingSrc = CreateAdoRecordset();
        Ok(Put(rsMissingSrc, "CursorLocation", 3));
        Ok(Put(rsMissingSrc, "Source", "SELECT ID, Name FROM T ORDER BY ID"));
        Ok(Method(rsMissingSrc, "Open", Missing(), cn, 3, 1, 1));
        Assert.Equal(3, Int32Value(Ok(Get(rsMissingSrc, "RecordCount"))));
        Ok(Method(rsMissingSrc, "Close"));

        // Also with VT_BYREF|VT_VARIANT -> DISP_E_PARAMNOTFOUND on Source, CursorType, LockType, and Options.
        nint byRefMissingSrc = AllocByRefVariant(VarType.Error, unchecked((int)0x80020004));
        try
        {
            Ok(CallWithRawCell(rsMissingSrc, "Open", InvokeKind.Method, byRefMissingSrc, AllocArg(cn), byRefMissingSrc, byRefMissingSrc, byRefMissingSrc));
            Assert.Equal(3, Int32Value(Ok(Get(rsMissingSrc, "RecordCount"))));
        }
        finally
        {
            FreeByRefVariant(byRefMissingSrc);
        }

        // 2) Null BSTR (VT_BSTR with Pointer == 0) treated as "" in PutSort, PutSource, Open, PutActiveConnection.
        nint nullBstrCell = AllocArg("");
        Marshal.FreeBSTR(((NativeVariant*)nullBstrCell)->Pointer);
        ((NativeVariant*)nullBstrCell)->Pointer = 0;

        Ok(Put(rsMissingSrc, "Sort", "ID DESC"));
        Assert.Equal("ID DESC", TextValue(Ok(Get(rsMissingSrc, "Sort"))));
        Ok(CallWithRawCell(rsMissingSrc, "Sort", InvokeKind.PropertyPut, nullBstrCell));
        CallResult sortAfterRes = Ok(Get(rsMissingSrc, "Sort"));
        NativeVariant sortAfter = sortAfterRes.HasScalar ? sortAfterRes.Scalar : *sortAfterRes.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)sortAfter.Vt);
        Assert.Equal(0, sortAfter.Pointer);
        sortAfterRes.ReleaseUntaken();

        // PutSort / Find with VT_BYREF|VT_VARIANT -> VT_NULL, and Find with VT_BYREF|VT_VARIANT -> VT_EMPTY SkipRecords.
        nint byRefNull = AllocByRefVariant(VarType.Null);
        nint byRefEmpty = AllocByRefVariant(VarType.Empty);
        nint byRefMissingSkip = AllocByRefVariant(VarType.Error, unchecked((int)0x80020004));
        try
        {
            Failure fSortNull = Fail(CallWithRawCell(rsMissingSrc, "Sort", InvokeKind.PropertyPut, byRefNull));
            Assert.Equal(HResults.DISP_E_TYPEMISMATCH, fSortNull.Scode);

            Failure fFindNull = Fail(CallWithRawCell(rsMissingSrc, "Find", InvokeKind.Method, byRefNull));
            Assert.Equal(HResults.DISP_E_TYPEMISMATCH, fFindNull.Scode);

            Ok(Method(rsMissingSrc, "MoveFirst"));
            Ok(CallWithRawCell(rsMissingSrc, "Find", InvokeKind.Method, AllocArg("ID = 2"), byRefEmpty));
            Assert.Equal(2, Int32Value(Ok(Get(rsMissingSrc, "AbsolutePosition"))));

            Ok(Method(rsMissingSrc, "MoveFirst"));
            Ok(CallWithRawCell(rsMissingSrc, "Find", InvokeKind.Method, AllocArg("ID = 3"), byRefMissingSkip));
            Assert.Equal(3, Int32Value(Ok(Get(rsMissingSrc, "AbsolutePosition"))));
        }
        finally
        {
            FreeByRefVariant(byRefNull);
            FreeByRefVariant(byRefEmpty);
            FreeByRefVariant(byRefMissingSkip);
        }

        // PutActiveConnection(nullBstr) on open client batch cursor routes to MSDASQL refusal (text.Length == 0).
        AdoRecordsetObject rsConnNullBstr = CreateAdoRecordset();
        Ok(Put(rsConnNullBstr, "CursorLocation", 3));
        Ok(Method(rsConnNullBstr, "Open", "SELECT ID, Name FROM T ORDER BY ID", cn, 3, 4, 1));
        Failure fPutCnEmpty = Fail(CallWithRawCell(rsConnNullBstr, "ActiveConnection", InvokeKind.PropertyPut, nullBstrCell));
        Assert.NotEqual(unchecked((int)0x800A0E79), fPutCnEmpty.Scode); // did not fall through to ObjectOpen
        Ok(Method(rsConnNullBstr, "Close"));

        // PutSource(nullBstr) sets Source = "" and Open(nullBstr, cn) fails CommandTextNotSet (0x80040E0C).
        AdoRecordsetObject rsNullSource = CreateAdoRecordset();
        Ok(Put(rsNullSource, "Source", "SELECT ID FROM T"));
        Ok(CallWithRawCell(rsNullSource, "Source", InvokeKind.PropertyPut, nullBstrCell));
        Assert.Equal("", TextValue(Ok(Get(rsNullSource, "Source"))));

        Failure fOpenNullSrc = Fail(CallWithRawCell(rsNullSource, "Open", InvokeKind.Method, nullBstrCell, AllocArg(cn), AllocArg(3), AllocArg(1), AllocArg(1)));
        Assert.Equal(unchecked((int)0x80040E0C), fOpenNullSrc.Scode);

        Ok(Method(rsMissingSrc, "Close"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. BUG-SMP-109 COM side (evidence/r-q77-lab-ready-gate/...d131660665.a1):
    //    Implicit bracketed parameter lookup without brackets + Direction=1,
    //    and PARAMETERS p Byte value bounds (255 ok, 256 / -1 -> 3421).
    // -------------------------------------------------------------------------

    [Fact]
    public void BugSmp109_DaoParametersImplicitBracketLookupDirectionAndByteBounds_MatchAce16()
    {
        string path = CreateSampleDb("w72_qd_smp109");
        DatabaseObject db = OpenDaoPath(path);

        // Implicit bracketed parameter "[pTag]": Name is "[pTag]", Type is 10, Direction is 1 (d131660665.a1 calls 58-70),
        // and Parameters("pTag") resolves without brackets (d131660665.a1 calls 72-74).
        QueryDefObject qImp = Recover<QueryDefObject>(
            Ok(Method(db, "CreateQueryDef", "QSelImp", "SELECT ID, Name FROM T WHERE Name = [pTag]")));
        DispatchObject impParams = Recover<DispatchObject>(Ok(Get(qImp, "Parameters")));
        Assert.Equal((short)1, Int16Value(Ok(Get(impParams, "Count"))));
        DispatchObject pByOrd = Item(impParams, 0);
        Assert.Equal("[pTag]", TextValue(Ok(Get(pByOrd, "Name"))));
        Assert.Equal((short)10, Int16Value(Ok(Get(pByOrd, "Type"))));
        Assert.Equal((short)1, Int16Value(Ok(Get(pByOrd, "Direction"))));
        DispatchObject pByUnbracketed = Item(impParams, "pTag");
        Assert.Same(pByOrd, pByUnbracketed);
        Ok(Put(pByUnbracketed, "Value", "beta"));
        SelectRecordsetObject rsImp = Recover<SelectRecordsetObject>(Ok(Method(qImp, "OpenRecordset", DbOpenSnapshot)));
        Assert.Equal(2, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsImp, "Fields"))), "ID"), "Value"))));
        Ok(Method(rsImp, "Close"));

        // PARAMETERS p Byte on temporary QueryDef (d131660665.a1 calls 85-104):
        // Type = 2, Value = 20 -> VT_UI1 20, Value = 255 succeeds, Value = 256 / -1 refuse 3421 (0x800A0D5D).
        QueryDefObject qByte = Recover<QueryDefObject>(
            Ok(Method(db, "CreateQueryDef", "", "PARAMETERS p Byte; SELECT p AS POut, ID, B FROM T WHERE B = p")));
        DispatchObject byteParams = Recover<DispatchObject>(Ok(Get(qByte, "Parameters")));
        DispatchObject pByte = Item(byteParams, "p");
        Assert.Equal((short)2, Int16Value(Ok(Get(pByte, "Type"))));
        Ok(Put(pByte, "Value", 20));
        SelectRecordsetObject rsByte = Recover<SelectRecordsetObject>(Ok(Method(qByte, "OpenRecordset", DbOpenSnapshot)));
        DispatchObject rsByteFields = Recover<DispatchObject>(Ok(Get(rsByte, "Fields")));
        Assert.Equal((short)2, Int16Value(Ok(Get(Item(rsByteFields, 0), "Type"))));
        CallResult pOutVal = Ok(Get(Item(rsByteFields, 0), "Value"));
        Assert.Equal(VarType.UI1, (VarType)pOutVal.Scalar.Vt);
        Assert.Equal(20, (byte)pOutVal.Scalar.Int64);
        Ok(Method(rsByte, "Close"));

        Ok(Put(pByte, "Value", 255));
        foreach (int outOfRange in new[] { 256, -1 })
        {
            Failure fOverflow = Fail(Put(pByte, "Value", outOfRange));
            Assert.Equal(3421, fOverflow.Number);
            Assert.Equal(unchecked((int)0x800A0D5D), fOverflow.Scode);
            Assert.Equal("DAO.Parameter", fOverflow.Source);
            Assert.Equal("Data type conversion error.", fOverflow.Description);
            Assert.Equal("jeterr40.chm", fOverflow.HelpFile);
            Assert.Equal(5003421, fOverflow.HelpContext);
            Assert.False(fOverflow.PublishesErrorInfo);
        }
        // Prior valid value (255) is preserved across failed Value puts.
        CallResult kept = Ok(Get(pByte, "Value"));
        Assert.Equal(VarType.UI1, (VarType)kept.Scalar.Vt);
        Assert.Equal(255, (byte)kept.Scalar.Int64);

        Ok(Method(qByte, "Close"));
        Ok(Method(db, "Close"));
    }

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(NativeVariant* pvarg);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayDestroy(nint psa);
}
