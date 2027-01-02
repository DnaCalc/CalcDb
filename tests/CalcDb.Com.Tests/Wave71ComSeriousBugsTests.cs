using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using DaoRecordsetObject = CalcDb.Com.Dao.RecordsetObject;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Targeted parity tests for COM fixes across DAO SelectRecordset / Recordset / TableDef and
/// ADO / ADOX (R-DAO-1, R-SQL-2, R-LOCK-2, II-32, W-08 / W-10).
/// </summary>
public sealed unsafe class Wave71ComSeriousBugsTests : ComManagedTestBase
{
    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return (AdoxCatalogObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private nint AllocRawCell(VarType vt, long int64 = 0, nint pointer = 0)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)vt;
        if (pointer != 0)
        {
            cell->Pointer = pointer;
        }
        else
        {
            cell->Int64 = int64;
        }
        // Register null-pointer non-BSTR/array wrappers through a local free list? We pass these
        // straight to CallWithRawCell so they are always freed deterministically.
        return (nint)cell;
    }

    private static CallResult CallWithRawCell(DispatchObject target, string member, InvokeKind kind, nint rawCell)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        var cells = new nint[decl.Parameters.Count];
        cells[0] = rawCell;
        try
        {
            return target.Run(decl, cells);
        }
        finally
        {
            NativeMemory.Free((void*)rawCell);
        }
    }

    private nint AllocByRefVariant(VarType targetVt, long rawInt64)
    {
        var inner = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        inner->Vt = (ushort)targetVt;
        inner->Int64 = rawInt64;
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)(VarType.ByRef | VarType.Variant);
        cell->Pointer = (nint)inner;
        return (nint)cell;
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

    private string CreateSampleFiveRowDb(string tag)
    {
        string path = TempPath($"_{tag}.accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID COUNTER CONSTRAINT PK_T PRIMARY KEY, Name TEXT(40))", 128));
        for (int i = 1; i <= 5; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO T (Name) VALUES ('row{i}')", 128));
        }
        Ok(Method(db, "Close"));
        return path;
    }

    [Fact]
    public void SelectRecordset_UnpopulatedCloneAddedRowBookmarkAndDeletedAddedRowState_MatchDao()
    {
        // II-32 / r-q74-lab-ready-gate/com-stream-dao-readonly-find-olechunk-accdb 09ce34c140.a1 calls 244-257:
        // Moving rs1 to row 3 while unpopulated clone has added rows resolves bookmark 3 to base row 3 (instead
        // of misjumping to an added slot or refusing QueryRecordsetBookmarkRange); deleted added-row bookmarks
        // fail 3167, clear pending edit state, and leave no current record (3021 / -1).
        string path = CreateSampleFiveRowDb("w71_sel_clone_bm");
        DatabaseObject db = OpenDaoPath(path);
        SelectRecordsetObject rs = Recover<SelectRecordsetObject>(
            Ok(Method(db, "OpenRecordset", "SELECT ID, Name FROM T ORDER BY ID", DbOpenDynaset)));
        SelectRecordsetObject clone = Recover<SelectRecordsetObject>(Ok(Method(rs, "Clone")));

        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "Move", 3));
        CallResult bm3Res = Get(rs, "Bookmark");
        Assert.Null(bm3Res.Failure);
        byte[] bm3 = BytesOf(bm3Res);

        // Partially populate clone (only 1 base row materialized), and add 3 rows onto clone so target=3 > RecordCount=1.
        Ok(Method(clone, "MoveFirst"));
        DispatchObject cloneFields = Recover<DispatchObject>(Ok(Get(clone, "Fields")));
        DispatchObject cloneName = Item(cloneFields, "Name");
        for (int a = 0; a < 3; a++)
        {
            Ok(Method(clone, "AddNew"));
            Ok(Put(cloneName, "Value", $"cloneAdd{a}"));
            Ok(Method(clone, "Update"));
        }
        Ok(Put(clone, "Bookmark", bm3));
        Assert.Equal("row4", TextValue(Ok(Get(cloneName, "Value"))));
        Assert.Equal(3, Int32Value(Ok(Get(clone, "AbsolutePosition"))));

        // Deleted added-row bookmark on rs clears pending edit state and resets added-row flags on 3167.
        Ok(Method(rs, "AddNew"));
        DispatchObject rsFields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject rsName = Item(rsFields, "Name");
        Ok(Put(rsName, "Value", "addedA"));
        Ok(Method(rs, "Update"));
        CallResult lastModARes = Get(rs, "LastModified");
        Assert.Null(lastModARes.Failure);
        byte[] bmAddedA = BytesOf(lastModARes);
        Ok(Put(rs, "Bookmark", bmAddedA));
        Ok(Method(rs, "Delete"));

        Ok(Method(rs, "AddNew"));
        Ok(Put(rsName, "Value", "addedB"));
        Ok(Method(rs, "Update"));
        CallResult lastModBRes = Get(rs, "LastModified");
        Assert.Null(lastModBRes.Failure);
        Ok(Put(rs, "Bookmark", BytesOf(lastModBRes)));
        Ok(Method(rs, "Edit"));
        Ok(Put(rsName, "Value", "unsavedB"));

        Failure fDel = Fail(Put(rs, "Bookmark", bmAddedA));
        Assert.Equal(3167, fDel.Number);
        Assert.Equal(0, (short)Ok(Get(rs, "EditMode")).Scalar.Int64);
        Assert.Equal(-1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        Assert.Equal(3021, Fail(Get(rsName, "Value")).Number);

        Ok(Method(clone, "Close"));
        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void DaoAbsolutePositionConversionErrorsAndSelectForwardOnlyPercentPosition_MatchAce16()
    {
        // r-q53-conv-abspos-subq-loc/abspos-get-put-read-accdb b7b8f5d4fd.a1 calls 183, 278, 297:
        // VT_NULL and non-numeric string fail DAO 3421 with IErrorInfo populated;
        // VT_EMPTY coerces to 0; overflow (1e20) stays refused as NotModelled.
        // r-cursor-1b/percent-assign 42041bcb68.a1 seqs 124, 233: PercentPosition conversion error 3421 also publishes IErrorInfo.
        // r-cursor-1 / II-32: PercentPosition put on dbForwardOnly SELECT fails DAO 3219.
        string path = CreateSampleFiveRowDb("w71_abs_pct");
        DatabaseObject db = OpenDaoPath(path);

        SelectRecordsetObject selDyn = Recover<SelectRecordsetObject>(
            Ok(Method(db, "OpenRecordset", "SELECT ID, Name FROM T ORDER BY ID", DbOpenDynaset)));
        foreach (object badArg in new object[] { DbNull(), "abc" })
        {
            Failure fAbs = Fail(Put(selDyn, "AbsolutePosition", badArg));
            Assert.Equal(3421, fAbs.Number);
            Assert.True(fAbs.PublishesErrorInfo);
            Failure fPct = Fail(Put(selDyn, "PercentPosition", badArg));
            Assert.Equal(3421, fPct.Number);
            Assert.True(fPct.PublishesErrorInfo);
        }
        // evidence/r-q117-dao-count-and-positions/positions-put-args-edges-accdb (call 935):
        // SELECT Recordset AbsolutePosition = 1e20 overflows VT_I4 -> DAO 3001 with IErrorInfo populated.
        Failure fOverflow = Fail(Put(selDyn, "AbsolutePosition", 1e20));
        Assert.Equal(3001, fOverflow.Number);
        Assert.True(fOverflow.PublishesErrorInfo);
        Ok(Method(selDyn, "MoveLast"));
        Ok(Put(selDyn, "AbsolutePosition", Empty()));
        Assert.Equal(0, Int32Value(Ok(Get(selDyn, "AbsolutePosition"))));
        Ok(Method(selDyn, "Close"));

        DaoRecordsetObject tblDyn = Recover<DaoRecordsetObject>(
            Ok(Method(db, "OpenRecordset", "T", DbOpenDynaset)));
        foreach (object badArg in new object[] { DbNull(), "abc" })
        {
            Failure fAbs = Fail(Put(tblDyn, "AbsolutePosition", badArg));
            Assert.Equal(3421, fAbs.Number);
            Assert.True(fAbs.PublishesErrorInfo);
            Failure fPct = Fail(Put(tblDyn, "PercentPosition", badArg));
            Assert.Equal(3421, fPct.Number);
            Assert.True(fPct.PublishesErrorInfo);
        }
        // evidence/r-q127-dao-ado-cursor/dao-position-dynaset-select-edges-accdb, -mdb (call 331):
        // table-opened dynaset AbsolutePosition = 1e20 fails DAO 3001 with IErrorInfo.
        Failure tblOverflow = Fail(Put(tblDyn, "AbsolutePosition", 1e20));
        Assert.Equal(3001, tblOverflow.Number);
        Assert.True(tblOverflow.PublishesErrorInfo);
        Ok(Method(tblDyn, "MoveLast"));
        Ok(Put(tblDyn, "AbsolutePosition", Empty()));
        Assert.Equal(0, Int32Value(Ok(Get(tblDyn, "AbsolutePosition"))));
        Ok(Method(tblDyn, "Close"));

        SelectRecordsetObject fwdByType = Recover<SelectRecordsetObject>(
            Ok(Method(db, "OpenRecordset", "SELECT ID FROM T", 8)));
        Assert.Equal(3219, Fail(Put(fwdByType, "PercentPosition", 0.0)).Number);
        Ok(Method(fwdByType, "Close"));

        SelectRecordsetObject fwdByOpt = Recover<SelectRecordsetObject>(
            Ok(Method(db, "OpenRecordset", "SELECT ID FROM T", DbOpenDynaset, 256)));
        Assert.Equal(3219, Fail(Put(fwdByOpt, "PercentPosition", 0.0)).Number);
        Ok(Method(fwdByOpt, "Close"));
    }

    [Fact]
    public void TableDynasetDeletedBookmarkFlagsPercentEditDiscardAndTableDefByRefOpen_MatchAce16()
    {
        // r-q74-lab-ready-gate 09ce34c140.a1 calls 244-257 (deleted Bookmark -> 3167 + no current record),
        // aligned with no-current-record position behavior (r-dao-1b/recordset-members-at-eof) and pending Edit
        // cancellation on position puts (r-q53-conv-abspos-subq-loc/abspos-delete-edit-accdb, r-cursor-1b/percent-assign):
        // after sibling deletion + Bookmark put (3167), GetRows and PercentPosition get fail 3021 while
        // AbsolutePosition get returns -1; SetAbsolutePosition/SetPercentPosition clear the state and discard Edit.
        string path = CreateSampleFiveRowDb("w71_tbl_bm");
        DatabaseObject db = OpenDaoPath(path);
        DaoRecordsetObject rs = Recover<DaoRecordsetObject>(Ok(Method(db, "OpenRecordset", "T", DbOpenDynaset)));
        DaoRecordsetObject clone = Recover<DaoRecordsetObject>(Ok(Method(rs, "Clone")));

        Ok(Method(rs, "MoveFirst"));
        CallResult bm0Res = Get(rs, "Bookmark");
        Assert.Null(bm0Res.Failure);
        byte[] bm0 = BytesOf(bm0Res);
        Ok(Method(rs, "MoveLast"));

        Ok(Method(clone, "MoveFirst"));
        Ok(Method(clone, "Delete"));
        Ok(Method(rs, "MoveFirst"));
        Ok(Method(rs, "MoveNext"));

        Assert.Equal(3167, Fail(Put(rs, "Bookmark", bm0)).Number);
        Assert.Equal(3021, Fail(Method(rs, "GetRows", 1)).Number);
        Assert.Equal(-1, Int32Value(Ok(Get(rs, "AbsolutePosition"))));
        Assert.Equal(3021, Fail(Get(rs, "PercentPosition")).Number);

        Ok(Put(rs, "AbsolutePosition", 0));
        Assert.Equal(0, Int32Value(Ok(Get(rs, "AbsolutePosition"))));

        // Delete another row via clone while rs stays on live row 0, then jump rs to deleted bm1 -> 3167,
        // verify PercentPosition clears _noCurrentAfterDeletedBookmark, and verify PercentPosition discards pending Edit.
        Ok(Method(rs, "MoveNext"));
        CallResult bm1Res = Get(rs, "Bookmark");
        Assert.Null(bm1Res.Failure);
        byte[] bm1 = BytesOf(bm1Res);
        Ok(Put(rs, "AbsolutePosition", 0));
        Ok(Put(clone, "AbsolutePosition", 1));
        Ok(Method(clone, "Delete"));
        Assert.Equal(3167, Fail(Put(rs, "Bookmark", bm1)).Number);
        Ok(Put(rs, "PercentPosition", 0.0));
        Assert.Equal(0, Int32Value(Ok(Get(rs, "AbsolutePosition"))));

        Ok(Method(rs, "Edit"));
        DispatchObject rsName = Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Name");
        Ok(Put(rsName, "Value", "dirty"));
        Ok(Put(rs, "PercentPosition", 50.0));
        Assert.Equal(0, (short)Ok(Get(rs, "EditMode")).Scalar.Int64);

        Ok(Method(clone, "Close"));
        Ok(Method(rs, "Close"));

        // r-wire/opt-openrecordset call 34, r-q47-bigint-expr-edges/mh-held-tdf-after-drop-accdb:
        // TableDef.OpenRecordset dereferences VT_BYREF Type/Options and accepts VT_I2 / VT_I4.
        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        TableDefObject t = Recover<TableDefObject>(Ok(Get(tdfs, "Item", "T")));
        MemberDecl openDecl = t.Declaration.Member("OpenRecordset", InvokeKind.Method);
        nint byRefType = AllocByRefVariant(VarType.I2, 4);
        nint byRefMissingOpt = AllocByRefVariant(VarType.Error, unchecked((int)0x80020004));
        try
        {
            CallResult openedByRef = t.Run(openDecl, [byRefType, byRefMissingOpt]);
            DaoRecordsetObject rsByRef = Recover<DaoRecordsetObject>(Ok(openedByRef));
            Assert.Equal(4, (short)Ok(Get(rsByRef, "Type")).Scalar.Int64);
            Assert.Equal(0, (short)Ok(Get(rsByRef, "Updatable")).Scalar.Int64);
            Ok(Method(rsByRef, "Close"));
        }
        finally
        {
            var vtType = (NativeVariant*)byRefType;
            NativeMemory.Free((void*)vtType->Pointer);
            NativeMemory.Free(vtType);
            var vtOpt = (NativeVariant*)byRefMissingOpt;
            NativeMemory.Free((void*)vtOpt->Pointer);
            NativeMemory.Free(vtOpt);
        }

        // DroppedByPeer path with VT_I2 (4) fails 3078 (r-q47-bigint-expr-edges/mh-held-tdf-after-drop-accdb).
        Ok(Method(db, "Execute", "CREATE TABLE TD (ID LONG)", 128));
        Ok(Method(tdfs, "Refresh"));
        TableDefObject tdPeer = Recover<TableDefObject>(Ok(Get(tdfs, "Item", "TD")));
        DatabaseObject db2 = OpenDaoPath(path);
        Ok(Method(db2, "Execute", "DROP TABLE TD", 128));
        Ok(Method(db2, "Close"));
        Failure fDropped = Fail(Method(tdPeer, "OpenRecordset", (short)4));
        Assert.Equal(3078, fDropped.Number);
    }

    [Fact]
    public void AdoxBoolDirtyUpperBytesSchemaUInt32AndBatchVariantEquals_AreNarrowTyped()
    {
        // ADOX ReadModifiedBool reads only low 16 bits of VT_BOOL even with garbage in upper 48 bits.
        string path = TempPath("_w71_adox_bool.accdb");
        AdoxCatalogObject cat = CreateAdoxCatalog();
        AdoConnectionObject cnCreate = Recover<AdoConnectionObject>(
            Ok(Method(cat, "Create", $"Provider=Microsoft.ACE.OLEDB.16.0;Data Source={path}")));

        DispatchObject tbl = Recover<DispatchObject>(Ok(CallCreateAdoxTable()));
        Ok(Put(tbl, "Name", "BoolTbl"));
        Ok(PutRef(tbl, "ParentCatalog", cat));
        DispatchObject cols = Recover<DispatchObject>(Ok(Get(tbl, "Columns")));
        Ok(Method(cols, "Append", "C", 3)); // adInteger
        DispatchObject col = Item(cols, "C");
        DispatchObject colProps = Recover<DispatchObject>(Ok(Get(col, "Properties")));
        DispatchObject autoIncProp = Item(colProps, "Autoincrement");
        // Write VARIANT_FALSE (low 16 bits == 0) with non-zero garbage in upper 48 bits.
        Ok(CallWithRawCell(autoIncProp, "Value", InvokeKind.PropertyPut,
            AllocRawCell(VarType.Bool, unchecked((long)0x1122_3344_0000_0000L))));
        DispatchObject tables = Recover<DispatchObject>(Ok(Get(cat, "Tables")));
        Ok(Method(tables, "Append", tbl));
        Ok(Method(cnCreate, "Close"));

        DatabaseObject daoCheck = OpenDaoPath(path);
        DispatchObject tdf = Item(Recover<DispatchObject>(Ok(Get(daoCheck, "TableDefs"))), "BoolTbl");
        DispatchObject fld = Item(Recover<DispatchObject>(Ok(Get(tdf, "Fields"))), "C");
        int attrs = Int32Value(Ok(Get(fld, "Attributes")));
        Assert.Equal(0, attrs & 16); // dbAutoIncrField (16) must NOT be set
        Ok(Method(daoCheck, "Close"));

        // AdoSchema CellUInt32 zeros upper 32 bits of VT_UI4 Maxlen on adSchemaDBInfoLiterals (31).
        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject schemaRs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 31)));
        Assert.False((short)Ok(Get(schemaRs, "EOF")).Scalar.Int64 != 0);
        DispatchObject ordField = Item(Recover<DispatchObject>(Ok(Get(schemaRs, "Fields"))), "Maxlen");
        CallResult ordVal = Ok(Get(ordField, "Value"));
        NativeVariant ov = ordVal.HasScalar ? ordVal.Scalar : *ordVal.Value!.Pointer;
        Assert.Equal(VarType.UI4, (VarType)ov.Vt);
        Assert.Equal(0UL, (ulong)ov.Int64 >> 32);
        ordVal.ReleaseUntaken();
        Ok(Method(schemaRs, "Close"));

        // Client batch VariantEquals compares narrow values cleanly on UpdateBatch/Status.
        Ok(Method(cn, "Execute", "CREATE TABLE BatchNarrow (ID LONG CONSTRAINT PK_BN PRIMARY KEY, B BYTE)"));
        Ok(Method(cn, "Execute", "INSERT INTO BatchNarrow VALUES (1, 7)"));
        AdoRecordsetObject batchRs = CreateAdoRecordset();
        Ok(Put(batchRs, "CursorLocation", 3)); // adUseClient
        Ok(Method(batchRs, "Open", "SELECT ID, B FROM BatchNarrow", cn, 3, 4)); // adOpenStatic, adLockBatchOptimistic
        DispatchObject bField = Item(Recover<DispatchObject>(Ok(Get(batchRs, "Fields"))), "B");
        Ok(Put(bField, "Value", (short)9));
        Ok(Put(bField, "Value", (short)7));
        // Updating back or canceling verifies VariantEquals handles UI1 / narrow forms without dirty upper-byte drift.
        Ok(Method(batchRs, "Update"));
        Ok(Method(batchRs, "CancelBatch"));
        Ok(Method(batchRs, "Close"));
        Ok(Method(cn, "Close"));

        CallResult CallCreateAdoxTable()
        {
            nint ptr;
            Assert.Equal(HResults.S_OK, CalcDb.Com.Ado.AdoxTableObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
            return CallResult.OfScalar(VarType.Dispatch, ptr);
        }
    }

    [Fact]
    public void AdoMode1ReadOnlyCoordinatorParamsDeletePropsStrictOrdinalAndFieldsNullBstr_MatchAdo()
    {
        // R-LOCK-2 RO-PAIR: Connection.Open with Mode = 1 (adModeRead) registers ReadOnly=true on the file
        // coordinator so a concurrent exclusive read-only DAO handle can coexist.
        string path = CreateSampleFiveRowDb("w71_ado_ro_misc");
        AdoConnectionObject cnRo = OpenAceConnection(path, mode: 1);
        DatabaseObject daoExclRo = OpenDaoPath(path, exclusive: true, readOnly: true);
        Ok(Method(daoExclRo, "Close"));
        Ok(Method(cnRo, "Close"));

        // Parameters.Delete forces pending derivation first (EnsureDerivedIfPending).
        AdoConnectionObject cn = OpenAceConnection(path);
        AdoCommandObject cmd = CreateAdoCommand();
        Ok(PutRef(cmd, "ActiveConnection", cn));
        Ok(Put(cmd, "CommandText", "SELECT ID FROM T WHERE ID = ?"));
        Ok(Put(cmd, "Prepared", true));
        DispatchObject parms = Recover<DispatchObject>(Ok(Get(cmd, "Parameters")));
        Ok(Method(parms, "Delete", 0));
        Assert.Equal(0, Int32Value(Ok(Get(parms, "Count"))));
        Failure fMissParam = Fail(Method(parms, "Delete", "nope"));
        Assert.Equal(unchecked((int)0x800A0CC1), fMissParam.Scode);

        // PropertiesObject.Item rejects coerced string/Empty/bool/float ordinals on client & server Recordset/Command.
        DispatchObject cmdProps = Recover<DispatchObject>(Ok(Get(cmd, "Properties")));
        foreach (object badIdx in new object[] { "0", Empty(), false, 0.0 })
        {
            Assert.Contains("not implemented", Fail(Get(cmdProps, "Item", badIdx)).Description, StringComparison.OrdinalIgnoreCase);
        }
        AdoRecordsetObject clientRs = CreateAdoRecordset();
        Ok(Put(clientRs, "CursorLocation", 3));
        Ok(Method(clientRs, "Open", "SELECT ID FROM T", cn, 3, 4)); // adOpenStatic, adLockBatchOptimistic -> PropertiesMode.ClientRecordset
        DispatchObject clientProps = Recover<DispatchObject>(Ok(Get(clientRs, "Properties")));
        foreach (object badIdx in new object[] { "0", Empty(), false, 0.0 })
        {
            Assert.Contains("not implemented", Fail(Get(clientProps, "Item", badIdx)).Description, StringComparison.OrdinalIgnoreCase);
        }

        // AdoFieldsObject.Item with null BSTR clears Connection.Errors and returns adErrItemNotFound (0x800A0CC1).
        DispatchObject fields = Recover<DispatchObject>(Ok(Get(clientRs, "Fields")));
        // Produce an error on Connection first so we verify Fields.Item("") clears Connection.Errors too.
        _ = Fail(Method(cn, "Execute", "SELECT * FROM NonExistentTable_W71"));
        DispatchObject cnErrors = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.True(Int32Value(Ok(Get(cnErrors, "Count"))) > 0);
        Failure fNullBstr = Fail(CallWithRawCell(fields, "Item", InvokeKind.PropertyGet, AllocRawCell(VarType.Bstr, pointer: 0)));
        Assert.Equal(unchecked((int)0x800A0CC1), fNullBstr.Scode);
        Assert.Equal(0, Int32Value(Ok(Get(cnErrors, "Count"))));

        // AdoFieldsObject.Item also dereferences VT_BYREF indices (VT_BYREF|VT_I4 and VT_BYREF|VT_BSTR null).
        nint byRefFieldOrd = AllocByRefVariant(VarType.I4, 0);
        nint innerOrd = ((NativeVariant*)byRefFieldOrd)->Pointer;
        try
        {
            DispatchObject f0ByRef = Recover<DispatchObject>(Ok(CallWithRawCell(fields, "Item", InvokeKind.PropertyGet, byRefFieldOrd)));
            Assert.Equal("ID", TextValue(Ok(Get(f0ByRef, "Name"))));
        }
        finally
        {
            NativeMemory.Free((void*)innerOrd);
        }
        nint byRefNullBstr = AllocByRefVariant(VarType.Bstr, 0);
        nint innerBstr = ((NativeVariant*)byRefNullBstr)->Pointer;
        try
        {
            Assert.Equal(unchecked((int)0x800A0CC1), Fail(CallWithRawCell(fields, "Item", InvokeKind.PropertyGet, byRefNullBstr)).Scode);
        }
        finally
        {
            NativeMemory.Free((void*)innerBstr);
        }

        Ok(Method(clientRs, "Close"));
        Ok(Method(cn, "Close"));
    }
}
