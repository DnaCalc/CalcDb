using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoParameterObject = CalcDb.Com.Ado.ParameterObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Catalog;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Odbc;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 119 Track 2 DAO/ADO QueryDef, Parameter, Property, Schema, and ODBC refresh safety tests
/// (<c>BUG-CRB-075</c>, <c>BUG-CRB-076</c>, Wave 116 <see cref="OdbcOpenDatabase"/> follow-up;
/// <c>II-12</c>, <c>II-13 §§5–9</c>, <c>docs/work/oleaut32-usage.md</c> Rule 1, <c>W-09</c>):
/// <list type="bullet">
///   <item><see cref="QueryDefObject"/> held <see cref="ParameterObject"/> invalidation/rebind on SQL rewrite and draft append,
///     <c>_unusableTextParameter</c> preservation across <see cref="QueryDefObject.ApplySavedSqlUpdate"/>
///     (<c>r-fix-wire-ado/param-select-text-fresh</c> #279–#315), and <see cref="QueryFieldsObject"/> <c>_NewEnum</c>
///     plus <c>QueryDef.Fields.Append</c> (<c>Missing</c> 3001, <c>Null</c> 3421, live <c>Field</c> 3273 per <c>r-q120</c>;
///     unrecorded VarTypes such as <c>VT_I4</c> stay refused with <c>NotModelled.QueryDefFieldsAppend</c>).</item>
///   <item><see cref="DaoLongValueChunks.AppendChunk"/> unified <see cref="Bstrs"/> allocator usage (Rule 1).</item>
///   <item><see cref="IndexObject.Rebind"/> column-name matching for held index field wrappers.</item>
///   <item>Draft <see cref="PropertyObject.PutType"/> refusal after <c>Value</c> is set (<c>NotModelled.DraftPropertyTypeChangeAfterValue</c>)
///     and <c>VT_BYREF | VT_VARIANT</c> handling in <c>CreateProperty</c> / <c>Property.Value</c> / <c>Properties.Item</c>.</item>
///   <item><c>AdoFieldValues.ActualSizeOf</c> returning <c>8</c> for non-Null <c>adBigInt</c> (20).</item>
///   <item><see cref="AdoParameterObject.SetValue"/> 1-level <c>VT_BYREF</c> dereference, null <c>BSTR</c> safety,
///     and <c>Bstrs.Chars</c> in <c>AdoCommandParameters</c>.</item>
///   <item><c>AdoSchema</c> nested saved views (<c>V2</c> over <c>V1</c>), view-cycle safety, and early-refusal cleanup.</item>
///   <item><see cref="AdoConnectionObject.OpenSchema"/> <c>VT_BYREF | VT_VARIANT</c> <c>Restrictions</c> &amp; <c>SchemaID</c> handling,
///     and <c>PutProvider</c> <c>_properties</c> release.</item>
///   <item><see cref="OdbcOpenDatabase.RefreshExternalCommittedWrites"/> re-queueing <see cref="ExternalInvalidationReceipt.SkippedActiveLoadPages"/>.</item>
/// </list>
/// </summary>
public sealed class Wave119DaoAdoQueryDefParamSchemaSafetyTests : ComManagedTestBase
{
    private static void AssertDaoError(CallResult result, int number, string source)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(number, f.Number);
        Assert.Equal(source, f.Source);
    }

    private static VarType ResultVarType(CallResult res)
    {
        VarType vt = res.Value is not null ? res.Value.Type : res.Scalar.Type;
        res.ReleaseUntaken();
        return vt;
    }

    private static unsafe nint AllocByRefVariant(VarType innerVt, long innerInt64 = 0, nint innerPointer = 0)
    {
        var inner = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        inner->Vt = (ushort)innerVt;
        inner->Int64 = innerInt64;
        if (innerPointer != 0)
        {
            inner->Pointer = innerPointer;
        }
        var outer = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        outer->Vt = (ushort)(VarType.ByRef | VarType.Variant);
        outer->Pointer = (nint)inner;
        return (nint)outer;
    }

    private static unsafe nint AllocNullBstrCell()
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.Bstr;
        cell->Pointer = 0;
        return (nint)cell;
    }

    private static unsafe nint AllocRawBstrCell(nint bstr)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        cell->Vt = (ushort)VarType.Bstr;
        cell->Pointer = bstr;
        return (nint)cell;
    }

    private static unsafe void FreeManualCell(nint cellPtr)
    {
        if (cellPtr == 0)
        {
            return;
        }
        var cell = (NativeVariant*)cellPtr;
        if (((VarType)cell->Vt & VarType.ByRef) != 0 && cell->Pointer != 0)
        {
            NativeMemory.Free((void*)cell->Pointer);
        }
        NativeMemory.Free(cell);
    }

    // -------------------------------------------------------------------------
    // Bundle 1.1a — Held ParameterObject invalidation & rebind across SQL rewrite / draft Append
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb075_QueryDefHeldParameterInvalidatesOnDropAndRebindsOnReorderAndDraftAppend()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, A TEXT(20), B TEXT(20))", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'one', 'x')", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2, 'two', 'y')", DbVersion120));

        // Temporary QueryDef: hold p1, then drop it via SQL rewrite -> must fail DAO 3420 (never IndexOutOfRangeException).
        DispatchObject tmpQd = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "SELECT ID, A FROM T WHERE A = [p1]")));
        DispatchObject tmpParams = Recover<DispatchObject>(Ok(Get(tmpQd, "Parameters")));
        DispatchObject p1 = Item(tmpParams, "p1");
        Ok(Put(p1, "Value", "one"));
        Assert.Equal("one", TextValue(Ok(Get(p1, "Value"))));

        // Reorder: add [p0] before [p1] -> p1 rebinds cleanly to index 1.
        Ok(Put(tmpQd, "SQL", "SELECT ID, A FROM T WHERE B = [p0] AND A = [p1]"));
        Ok(Put(p1, "Value", "two"));
        Assert.Equal("two", TextValue(Ok(Get(p1, "Value"))));

        // Drop all parameters -> held p1 is invalidated (DAO 3420 on Value get and put).
        Ok(Put(tmpQd, "SQL", "SELECT ID, A FROM T"));
        AssertDaoError(Get(p1, "Value"), 3420, "DAO.Parameter");
        AssertDaoError(Put(p1, "Value", "still"), 3420, "DAO.Parameter");

        // Draft QueryDef appended to QueryDefs: held parameter rebinds cleanly across TransitionToSaved -> ResetPlan.
        DispatchObject draft = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef")));
        Ok(Put(draft, "Name", "QDraft"));
        Ok(Put(draft, "SQL", "PARAMETERS pId Long; SELECT A FROM T WHERE ID = pId"));
        DispatchObject draftParams = Recover<DispatchObject>(Ok(Get(draft, "Parameters")));
        DispatchObject draftP = Item(draftParams, "pId");
        DispatchObject qdefs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        Ok(Method(qdefs, "Append", draft));

        Ok(Put(draftP, "Value", 2));
        Assert.Equal(2, Int32Value(Ok(Get(draftP, "Value"))));
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(draft, "OpenRecordset", DbOpenSnapshot)));
        Assert.Equal("two", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "A"), "Value"))));
        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Bundle 1.1b — ApplySavedSqlUpdate preserves _unusableTextParameter
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BugCrb075_ApplySavedSqlUpdatePreservesUnusableLongTextParameterFlag(bool oddByte)
    {
        // r-fix-wire-ado/param-select-text-fresh #279-#315: LongText odd-byte BSTR (0x41) and lone UTF-16 surrogate
        // keep/read Parameter.Value, then fail DAO 3061 on OpenRecordset; ApplySavedSqlUpdate must preserve
        // _unusableTextParameter across a saved QueryDef.SQL rewrite (both held and unheld Parameter wrappers).
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, V MEMO)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'ok')", DbVersion120));

        // 1) Verify temporary LongText QueryDef sets _unusableTextParameter via ParameterObject.Assign and fails 3061.
        DispatchObject tmpQd = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "", "PARAMETERS p LongText; SELECT ID, V FROM T WHERE V = p")));
        DispatchObject tmpPrms = Recover<DispatchObject>(Ok(Get(tmpQd, "Parameters")));
        DispatchObject tmpP = Item(tmpPrms, "p");
        nint rawBstr = oddByte
            ? Bstrs.FromBytes([0x41])
            : Bstrs.FromBytes([0x00, 0xD8]); // lone high surrogate U+D800
        nint cell = AllocRawBstrCell(rawBstr);
        try
        {
            MemberDecl valuePut = tmpP.Declaration.Member("Value", InvokeKind.PropertyPut);
            Ok(tmpP.Run(valuePut, [cell]));
        }
        finally
        {
            FreeManualCell(cell);
            Bstrs.Free(rawBstr);
        }
        AssertDaoError(Method(tmpQd, "OpenRecordset", DbOpenSnapshot), 3061);

        // 2) Saved QueryDef with _unusableTextParameter set: rewrite saved SQL via Put("SQL", ...) -> ApplySavedSqlUpdate
        // must preserve _unusableTextParameter so OpenRecordset still fails 3061 until a clean value replaces it.
        QueryDefObject savedQd = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef", "QUnusable", "PARAMETERS p Text ( 50 ); SELECT ID, V FROM T WHERE V = p")));
        DispatchObject savedPrms = Recover<DispatchObject>(Ok(Get(savedQd, "Parameters")));
        DispatchObject savedP = Item(savedPrms, "p");
        nint savedBstr = oddByte
            ? Bstrs.FromBytes([0x41])
            : Bstrs.FromBytes([0x00, 0xD8]);
        Assert.True(savedQd.TrySetParameterValue(0, new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = savedBstr }, unusableTextValue: true));
        AssertDaoError(Method(savedQd, "OpenRecordset", DbOpenSnapshot), 3061);

        // Rewrite saved QueryDef.SQL keeping parameter p (runs Database.UpdateQueryDefSql -> ApplySavedSqlUpdate).
        Ok(Put(savedQd, "SQL", "PARAMETERS p Text ( 50 ); SELECT ID FROM T WHERE V = p"));
        AssertDaoError(Method(savedQd, "OpenRecordset", DbOpenSnapshot), 3061);

        // Assigning a valid text value clears _unusableTextParameter -> OpenRecordset succeeds.
        Ok(Put(savedP, "Value", "ok"));
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(savedQd, "OpenRecordset", DbOpenSnapshot)));
        Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "ID"), "Value"))));
        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Bundle 1.1c — QueryFieldsObject _NewEnum & Append refusal
    // -------------------------------------------------------------------------

    [Fact]
    public unsafe void BugCrb075_QueryFieldsObjectEnumeratesViaNewEnumAndRefusesUnrecordedAppend()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, Name TEXT(20), Qty LONG)", DbVersion120));
        DispatchObject qd = Recover<DispatchObject>(Ok(Method(db, "CreateQueryDef", "QCols", "SELECT ID, Name, Qty FROM T")));
        DispatchObject qf = Recover<DispatchObject>(Ok(Get(qd, "Fields")));

        // Enumerate via _NewEnum (DISPID -4) and verify select-list order + Reset/Skip + invalidation on Close.
        CallResult enumRes = Ok(Method(qf, "_NewEnum"));
        Assert.NotNull(enumRes.Value);
        Assert.Equal(VarType.Unknown, enumRes.Value!.Type);
        nint unkPtr = enumRes.Value.Pointer->Pointer;
        nint enumPtr = 0;
        var qi = (delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unkPtr)[0];
        Guid iidEnum = DaoEnumVariant.IidEnumVariant;
        Assert.Equal(HResults.S_OK, qi(unkPtr, &iidEnum, &enumPtr));
        try
        {
            var next = (delegate* unmanaged<nint, uint, NativeVariant*, uint*, int>)(*(nint**)enumPtr)[3];
            var skip = (delegate* unmanaged<nint, uint, int>)(*(nint**)enumPtr)[4];
            var reset = (delegate* unmanaged<nint, int>)(*(nint**)enumPtr)[5];

            List<string> names = [];
            NativeVariant slot = default;
            uint fetched = 0;
            while (next(enumPtr, 1, &slot, &fetched) == HResults.S_OK && fetched == 1)
            {
                Assert.Equal(VarType.Dispatch, slot.Type);
                DispatchObject fld = ComObject.Recover<DispatchObject>(slot.Pointer);
                names.Add(TextValue(Ok(Get(fld, "Name"))));
                Marshal.Release(slot.Pointer);
                slot = default;
            }
            Assert.Equal(["ID", "Name", "Qty"], names);

            // Reset + Skip(1) + Next yields "Name".
            Assert.Equal(HResults.S_OK, reset(enumPtr));
            Assert.Equal(HResults.S_OK, skip(enumPtr, 1));
            Assert.Equal(HResults.S_OK, next(enumPtr, 1, &slot, &fetched));
            Assert.Equal(1u, fetched);
            Assert.Equal("Name", TextValue(Ok(Get(ComObject.Recover<DispatchObject>(slot.Pointer), "Name"))));
            Marshal.Release(slot.Pointer);
            slot = default;

            // r-dao-1b/coll-append-delete-unsupported call 38, r-q120-dao-field-info-and-querydef-fields/qdf-lifecycle-*:
            // Delete and Append(valid Field) both fail 3273 (MethodNotApplicable).
            AssertDaoError(Method(qf, "Delete", "ID"), 3273, "DAO.Fields");
            AssertDaoError(Method(qf, "Append", Item(qf, 0)), 3273, "DAO.Fields");

            // Closing database invalidates enumerator -> Next returns 0x800A0D5C (DAO 3420).
            Ok(Method(db, "Close"));
            Assert.Equal(unchecked((int)0x800A0D5C), next(enumPtr, 1, &slot, &fetched));
        }
        finally
        {
            Marshal.Release(enumPtr);
            enumRes.ReleaseUntaken();
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.2 — DaoLongValueChunks.AppendChunk unified Bstrs allocator
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb075_DaoAppendChunkUsesUnifiedBstrsAllocatorForMemoAndOle()
    {
        // r-fix-wire-ado/chunk-memo-text-append-fieldsize, chunk-ole-append-fieldsize:
        // Memo odd-byte BSTR starts empty via Bstrs.Empty/Bstrs.Free and fails 3702; even-byte BSTR appends cleanly;
        // OLE BSTR appends raw bytes via Bstrs.Bytes without Marshal.StringToBSTR/Marshal.FreeBSTR.
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE Chunks (ID LONG PRIMARY KEY, M MEMO, B LONGBINARY)", DbVersion120));
        Ok(Method(db, "Execute", "INSERT INTO Chunks (ID, M, B) VALUES (1, 'seed', NULL)", DbVersion120));

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "Chunks", DbOpenTable)));
        Ok(Method(rs, "MoveFirst"));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject mFld = Item(flds, "M");
        DispatchObject bFld = Item(flds, "B");
        MemberDecl appendMemo = mFld.Declaration.Member("AppendChunk", InvokeKind.Method);
        MemberDecl appendOle = bFld.Declaration.Member("AppendChunk", InvokeKind.Method);

        Ok(Method(rs, "Edit"));
        nint oddBstr = Bstrs.FromBytes([0x41]);
        nint oddCell = AllocRawBstrCell(oddBstr);
        try
        {
            AssertDaoError(mFld.Run(appendMemo, [oddCell]), 3702, "DAO.Field");
        }
        finally
        {
            FreeManualCell(oddCell);
            Bstrs.Free(oddBstr);
        }

        Ok(Method(mFld, "AppendChunk", "hello-"));
        Ok(Method(mFld, "AppendChunk", "world"));

        nint oleBstr = Bstrs.FromBytes([0x01, 0x02, 0x03]);
        nint oleCell = AllocRawBstrCell(oleBstr);
        try
        {
            Ok(bFld.Run(appendOle, [oleCell]));
        }
        finally
        {
            FreeManualCell(oleCell);
            Bstrs.Free(oleBstr);
        }
        Ok(Method(rs, "Update"));

        Ok(Method(rs, "MoveFirst"));
        Assert.Equal("hello-world", TextValue(Ok(Get(mFld, "Value"))));
        Assert.Equal(3, Int32Value(Ok(Get(bFld, "FieldSize"))));
        Ok(Method(rs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Bundle 1.3 — IndexObject.Rebind column-name matching
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb075_IndexRebindMatchesHeldIndexFieldByColumnNameAndInvalidatesDropped()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, ColA LONG, ColB LONG, ColC LONG)", DbVersion120));
        Ok(Method(db, "Execute", "CREATE INDEX IX_AB ON T (ColA, ColB)", DbVersion120));

        DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        TableDefObject td = Recover<TableDefObject>(Ok(Get(tdfs, "Item", "T")));
        DispatchObject idxs = Recover<DispatchObject>(Ok(Get(td, "Indexes")));
        IndexObject idx = Recover<IndexObject>(Ok(Get(idxs, "Item", "IX_AB")));
        DispatchObject idxFields = Recover<DispatchObject>(Ok(Get(idx, "Fields")));
        DispatchObject heldColB = Item(idxFields, 1);
        Assert.Equal("ColB", TextValue(Ok(Get(heldColB, "Name"))));

        // Rebind to a synthetic TableDefinition where IX_AB now has (ColB) at ordinal 0 (ColA removed).
        TableDefinition cur = td.Definition!;
        ColumnDescriptor colB = cur.Columns.First(c => c.Name == "ColB");
        ColumnDescriptor colC = cur.Columns.First(c => c.Name == "ColC");
        LogicalIndex ixLogical = cur.LogicalIndexes.First(l => l.Name == "IX_AB");
        PhysicalIndex ixPhys = cur.PhysicalOf(ixLogical)!;

        var reorderedPhys = ixPhys with { Columns = [new IndexColumn(colB.PhysicalNumber, Ascending: true, Flags: 0x01)] };
        var reorderedTable = cur with
        {
            PhysicalIndexes = [.. cur.PhysicalIndexes.Select(p => p.Number == ixPhys.Number ? reorderedPhys : p)],
        };
        idx.Rebind(reorderedTable, ixLogical);

        // Held ColB wrapper stays named "ColB" and shares identity with idx.Fields(0).
        Assert.Equal("ColB", TextValue(Ok(Get(heldColB, "Name"))));
        Assert.Equal("ColB", TextValue(Ok(Get(Item(idxFields, 0), "Name"))));

        // Rebind to (ColC) where ColB is dropped -> held ColB wrapper is invalidated (DAO 3420).
        var droppedPhys = ixPhys with { Columns = [new IndexColumn(colC.PhysicalNumber, Ascending: true, Flags: 0x01)] };
        var droppedTable = cur with
        {
            PhysicalIndexes = [.. cur.PhysicalIndexes.Select(p => p.Number == ixPhys.Number ? droppedPhys : p)],
        };
        idx.Rebind(droppedTable, ixLogical);

        AssertDaoError(Get(heldColB, "Name"), 3420, "DAO.Field");
        Assert.Equal("ColC", TextValue(Ok(Get(Item(idxFields, 0), "Name"))));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Bundle 1.4 — Draft PropertyObject.PutType & ByRef Variant args
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb075_DraftPropertyPutTypeRefusesAfterValueAndHandlesByRefVariantArgs()
    {
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);

        // r-dao-1-err-1/prop-user-lifecycle call 22: unvalued draft Property can change Type cleanly.
        DispatchObject draft = Recover<DispatchObject>(Ok(Method(db, "CreateProperty", "P1", 10)));
        Ok(Put(draft, "Type", 4)); // Text -> Long before Value is set
        Assert.Equal(4, (int)Int16Value(Ok(Get(draft, "Type"))));
        Ok(Put(draft, "Value", 42));
        Assert.Equal(42, Int32Value(Ok(Get(draft, "Value"))));

        // Any Type put after Value is set (same-type or different-type) refuses honestly (never guesses unrecorded ACE behavior or corrupts _draftPayload).
        Failure sameTypeFail = Fail(Put(draft, "Type", 4));
        Assert.StartsWith("NotModelled.DraftPropertyTypeChangeAfterValue", sameTypeFail.Description, StringComparison.Ordinal);
        Failure changeFail = Fail(Put(draft, "Type", 10));
        Assert.StartsWith("NotModelled.DraftPropertyTypeChangeAfterValue", changeFail.Description, StringComparison.Ordinal);
        Assert.Equal(4, (int)Int16Value(Ok(Get(draft, "Type"))));
        Assert.Equal(42, Int32Value(Ok(Get(draft, "Value"))));

        // ByRef Variant Null/Empty/Missing checks on CreateProperty, Property.Value, and Properties.Item.
        nint byRefNull = AllocByRefVariant(VarType.Null);
        nint byRefEmpty = AllocByRefVariant(VarType.Empty);
        nint byRefMissing = AllocByRefVariant(VarType.Error, unchecked((int)0x80020004));
        nint nameBstr = Bstrs.FromUnits(4, "PByR", static (d, s) => s.AsSpan().CopyTo(d));
        nint byRefName = AllocByRefVariant(VarType.Bstr, innerPointer: nameBstr);
        nint byRefTypeLong = AllocByRefVariant(VarType.I4, 4);
        nint missNameBstr = Bstrs.FromUnits(8, "NoSuchPr", static (d, s) => s.AsSpan().CopyTo(d));
        nint byRefMissName = AllocByRefVariant(VarType.Bstr, innerPointer: missNameBstr);
        nint byRefBadOrd = AllocByRefVariant(VarType.I4, 999);
        try
        {
            MemberDecl createProp = db.Declaration.Member("CreateProperty", InvokeKind.Method);
            MemberDecl valuePut = draft.Declaration.Member("Value", InvokeKind.PropertyPut);

            // ByRef Variant Null/Empty Value fails 3385 (User-defined properties do not support a Null value).
            AssertDaoError(db.Run(createProp, [byRefName, byRefTypeLong, byRefNull, byRefMissing]), 3385, "DAO.Property");
            AssertDaoError(draft.Run(valuePut, [byRefNull]), 3385, "DAO.Property");
            AssertDaoError(draft.Run(valuePut, [byRefEmpty]), 3385, "DAO.Property");

            // ByRef Variant Missing Value is treated as omitted (succeeds with unvalued draft).
            DispatchObject draft2 = Recover<DispatchObject>(Ok(db.Run(createProp, [byRefName, byRefTypeLong, byRefMissing, byRefMissing])));
            Assert.Equal("PByR", TextValue(Ok(Get(draft2, "Name"))));
            Assert.Equal(VarType.Null, ResultVarType(Ok(Get(draft2, "Value"))));

            // ByRef Variant Null Name or Type fails 3421.
            AssertDaoError(db.Run(createProp, [byRefNull, byRefTypeLong, byRefMissing, byRefMissing]), 3421, "DAO.Property");
            AssertDaoError(db.Run(createProp, [byRefName, byRefNull, byRefMissing, byRefMissing]), 3421, "DAO.Property");

            // Properties.Item with ByRef Variant missing name -> 3270; out-of-range ordinal -> 3265.
            DispatchObject props = Recover<DispatchObject>(Ok(Get(db, "Properties")));
            MemberDecl itemGet = props.Declaration.Member("Item", InvokeKind.PropertyGet);
            AssertDaoError(props.Run(itemGet, [byRefMissName]), 3270, "DAO.Properties");
            AssertDaoError(props.Run(itemGet, [byRefBadOrd]), 3265, "DAO.Properties");
        }
        finally
        {
            FreeManualCell(byRefNull);
            FreeManualCell(byRefEmpty);
            FreeManualCell(byRefMissing);
            FreeManualCell(byRefName);
            FreeManualCell(byRefTypeLong);
            FreeManualCell(byRefMissName);
            FreeManualCell(byRefBadOrd);
            Bstrs.Free(nameBstr);
            Bstrs.Free(missNameBstr);
        }

        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // Bundle 2.1 — AdoFieldValues.ActualSizeOf adBigInt (20) == 8
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb076_AdoBigIntActualSizeReturns8ForBaseColumnAndExpression()
    {
        // r-q47-bigint-expr-edges/bi-params-ado-cmd-accdb #86, bi-select-arith-dao-ado-accdb #154
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE BigT (ID LONG PRIMARY KEY, BigVal BIGINT)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO BigT VALUES (1, 5000000000)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO BigT VALUES (2, NULL)", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT BigVal, BigVal + 1 AS BigExpr FROM BigT ORDER BY ID")));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fBase = Item(flds, "BigVal");
        DispatchObject fExpr = Item(flds, "BigExpr");

        // Row 1 (non-Null): ActualSize == 8 for both base adBigInt column and adBigInt expression.
        Assert.Equal(20, Int32Value(Ok(Get(fBase, "Type"))));
        Assert.Equal(8, Int32Value(Ok(Get(fBase, "ActualSize"))));
        Assert.Equal(20, Int32Value(Ok(Get(fExpr, "Type"))));
        Assert.Equal(8, Int32Value(Ok(Get(fExpr, "ActualSize"))));

        // Row 2 (Null): ActualSize == 0.
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(0, Int32Value(Ok(Get(fBase, "ActualSize"))));
        Assert.Equal(0, Int32Value(Ok(Get(fExpr, "ActualSize"))));

        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // Bundle 2.2 — ADO ParameterObject.SetValue ByRef Variant, null BSTR, & Bstrs.Chars
    // -------------------------------------------------------------------------

    [Fact]
    public unsafe void BugCrb076_AdoParameterSetValueHandlesByRefVariantNullEmptyBytesAndNullBstr()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, V TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (20, 'twenty')", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoCommandObject cmd = CreateAdoCommand();

        // adInteger (3): ByRef Variant Null -> VT_NULL, ByRef Variant Empty -> VT_EMPTY.
        AdoParameterObject pInt = Recover<AdoParameterObject>(Ok(Method(cmd, "CreateParameter", "pI", 3, 1, 0, 7)));
        MemberDecl valPut = pInt.Declaration.Member("Value", InvokeKind.PropertyPut);

        nint byRefNull = AllocByRefVariant(VarType.Null);
        nint byRefEmpty = AllocByRefVariant(VarType.Empty);
        nint byRefOverI4 = AllocByRefVariant(VarType.I4, 40000);
        using OwnedVariant byteArrayOwner = OwnedVariant.TakeArray(SafeArrays.Create(VarType.UI1, (0, 3)), VarType.UI1);
        nint byteArray = byteArrayOwner.Pointer->Pointer;
        new byte[] { 0x10, 0x20, 0x30 }.CopyTo(new Span<byte>(SafeArrays.ElementPointer(byteArray, 0), 3));
        nint byRefBytes = AllocByRefVariant(VarType.Array | VarType.UI1, innerPointer: byteArray);
        nint nullBstrCell = AllocNullBstrCell();
        nint byRefNullBstr = AllocByRefVariant(VarType.Bstr, innerPointer: 0);
        try
        {
            Ok(pInt.Run(valPut, [byRefNull]));
            Assert.Equal(VarType.Null, ResultVarType(Ok(Get(pInt, "Value"))));

            Ok(pInt.Run(valPut, [byRefEmpty]));
            Assert.Equal(VarType.Empty, ResultVarType(Ok(Get(pInt, "Value"))));

            // adSmallInt (2) overflow via ByRef Variant I4 -> 0x8002000A (Out of present range).
            AdoParameterObject pSmall = Recover<AdoParameterObject>(Ok(Method(cmd, "CreateParameter", "pS", 2, 1, 0, 1)));
            Failure overFail = Fail(pSmall.Run(pSmall.Declaration.Member("Value", InvokeKind.PropertyPut), [byRefOverI4]));
            Assert.Equal(unchecked((int)0x8002000A), overFail.Scode);

            // adVarBinary (204) via ByRef Variant Byte() succeeds cleanly.
            AdoParameterObject pBin = Recover<AdoParameterObject>(Ok(Method(cmd, "CreateParameter", "pB", 204, 1, 16)));
            Ok(pBin.Run(pBin.Declaration.Member("Value", InvokeKind.PropertyPut), [byRefBytes]));
            Assert.Equal(VarType.Array | VarType.UI1, ResultVarType(Ok(Get(pBin, "Value"))));

            // adVarWChar (202) with null BSTR (direct & ByRef Variant) succeeds safely with length 0.
            AdoParameterObject pTxt = Recover<AdoParameterObject>(Ok(Method(cmd, "CreateParameter", "pT", 202, 1, 10)));
            Ok(pTxt.Run(pTxt.Declaration.Member("Value", InvokeKind.PropertyPut), [nullBstrCell]));
            Ok(pTxt.Run(pTxt.Declaration.Member("Value", InvokeKind.PropertyPut), [byRefNullBstr]));

            // Untyped parameter (Type == 0) with ByRef Variant Null succeeds cleanly.
            AdoParameterObject pUntyped = Recover<AdoParameterObject>(Ok(Method(cmd, "CreateParameter", "pU", 0, 1, 0)));
            Ok(pUntyped.Run(pUntyped.Declaration.Member("Value", InvokeKind.PropertyPut), [byRefNull]));
            Assert.Equal(VarType.Null, ResultVarType(Ok(Get(pUntyped, "Value"))));
        }
        finally
        {
            FreeManualCell(byRefNull);
            FreeManualCell(byRefEmpty);
            FreeManualCell(byRefOverI4);
            FreeManualCell(byRefBytes);
            FreeManualCell(nullBstrCell);
            FreeManualCell(byRefNullBstr);
        }

        // Exercise AdoCommandParameters.TryCoerceBstrForLongColumnComparison using Bstrs.Chars.
        AdoConnectionObject cn = OpenAceConnection(path);
        AdoCommandObject execCmd = CreateAdoCommand();
        Ok(PutRef(execCmd, "ActiveConnection", cn));
        Ok(Put(execCmd, "CommandText", "SELECT V FROM T WHERE ID = ?"));
        DispatchObject prms = Recover<DispatchObject>(Ok(Get(execCmd, "Parameters")));
        AdoParameterObject pStr = Recover<AdoParameterObject>(Ok(Method(execCmd, "CreateParameter", "p", 202, 1, 10, "20")));
        Ok(Method(prms, "Append", pStr));
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(execCmd, "Execute")));
        Assert.Equal("twenty", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "V"), "Value"))));
        Ok(Method(rs, "Close"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // Bundle 2.3 — AdoSchema nested saved views & cycle guard
    // -------------------------------------------------------------------------

    [Fact]
    public void BugCrb076_AdoSchemaHandlesNestedSavedViewsAndCyclicViewWithoutCrash()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY, Name TEXT(20))", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO T VALUES (1, 'alpha')", DbVersion120));
        Ok(Method(seed, "CreateQueryDef", "V1", "SELECT ID, Name FROM T"));
        Ok(Method(seed, "CreateQueryDef", "V2", "SELECT ID, Name FROM V1"));
        Ok(Method(seed, "CreateQueryDef", "QParamV1", "PARAMETERS p Long; SELECT ID, Name FROM V1 WHERE ID = p"));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);

        // adSchemaTables (20): both V1 and nested V2 classify as "VIEW".
        AdoRecordsetObject rsTables = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 20)));
        Dictionary<string, string> tableTypes = new(StringComparer.OrdinalIgnoreCase);
        while (!BoolValue(Ok(Get(rsTables, "EOF"))))
        {
            DispatchObject f = Recover<DispatchObject>(Ok(Get(rsTables, "Fields")));
            tableTypes[TextValue(Ok(Get(Item(f, "TABLE_NAME"), "Value")))] = TextValue(Ok(Get(Item(f, "TABLE_TYPE"), "Value")));
            Ok(Method(rsTables, "MoveNext"));
        }
        Assert.Equal("VIEW", tableTypes["V1"]);
        Assert.Equal("VIEW", tableTypes["V2"]);
        Ok(Method(rsTables, "Close"));

        // adSchemaColumns (4): nested view V2 exposes ID and Name columns cleanly.
        AdoRecordsetObject rsCols = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 4)));
        List<string> v2Cols = [];
        while (!BoolValue(Ok(Get(rsCols, "EOF"))))
        {
            DispatchObject f = Recover<DispatchObject>(Ok(Get(rsCols, "Fields")));
            if (string.Equals(TextValue(Ok(Get(Item(f, "TABLE_NAME"), "Value"))), "V2", StringComparison.OrdinalIgnoreCase))
            {
                v2Cols.Add(TextValue(Ok(Get(Item(f, "COLUMN_NAME"), "Value"))));
            }
            Ok(Method(rsCols, "MoveNext"));
        }
        Assert.Equal(["ID", "Name"], v2Cols);
        Ok(Method(rsCols, "Close"));

        // adSchemaProcedures (16): parameterized query over V1 classifies as procedure (type 3); V1 and V2 are excluded.
        AdoRecordsetObject rsProcs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 16)));
        List<(string Name, short Type)> procs = [];
        while (!BoolValue(Ok(Get(rsProcs, "EOF"))))
        {
            DispatchObject f = Recover<DispatchObject>(Ok(Get(rsProcs, "Fields")));
            procs.Add((TextValue(Ok(Get(Item(f, "PROCEDURE_NAME"), "Value"))), Int16Value(Ok(Get(Item(f, "PROCEDURE_TYPE"), "Value")))));
            Ok(Method(rsProcs, "MoveNext"));
        }
        Assert.Single(procs);
        Assert.Equal(("QParamV1", (short)3), procs[0]);
        Ok(Method(rsProcs, "Close"));

        // adSchemaViews (23): nested view IS_UPDATABLE is unrecorded -> honest NotModelled.QueryUpdatable.DerivedTable refusal.
        Failure viewsRefusal = Fail(Method(cn, "OpenSchema", 23));
        Assert.StartsWith("NotModelled.QueryUpdatable.DerivedTable", viewsRefusal.Description, StringComparison.Ordinal);

        Ok(Method(cn, "Close"));

        // Self-cyclic saved view VCyc: OpenSchema(20) & OpenSchema(4) must terminate cleanly without stack overflow.
        DatabaseObject seed2 = OpenDaoPath(path);
        Ok(Method(seed2, "CreateQueryDef", "VCyc", "SELECT * FROM VCyc"));
        Ok(Method(seed2, "Close"));

        AdoConnectionObject cn2 = OpenAceConnection(path);
        AdoRecordsetObject rsTables2 = Recover<AdoRecordsetObject>(Ok(Method(cn2, "OpenSchema", 20)));
        Ok(Method(rsTables2, "Close"));
        AdoRecordsetObject rsCols2 = Recover<AdoRecordsetObject>(Ok(Method(cn2, "OpenSchema", 4)));
        Ok(Method(rsCols2, "Close"));
        Ok(Method(cn2, "Close"));

        // Gate 4 Finding #1 regression: nested views projecting single-column computed expressions (CStr(ID), ID + 1)
        // must NOT fabricate base-column metadata in adSchemaColumns; create outer view first so BuildColumns visits
        // the DerivedColumn before the inner view and asserts refusal specifically on VOuterExpr.S / VOuterArith.N.
        string exprPath = TempPath(".accdb");
        DatabaseObject exprSeed = CreateDaoDatabase(exprPath);
        Ok(Method(exprSeed, "Execute", "CREATE TABLE T (ID COUNTER PRIMARY KEY, Name TEXT(20))", DbVersion120));
        Ok(Method(exprSeed, "CreateQueryDef", "VOuterExpr", "SELECT S FROM VExpr"));
        Ok(Method(exprSeed, "CreateQueryDef", "VExpr", "SELECT CStr(ID) AS S FROM T"));
        Ok(Method(exprSeed, "Close"));

        AdoConnectionObject exprCn = OpenAceConnection(exprPath);
        Failure exprColRefusal = Fail(Method(exprCn, "OpenSchema", 4));
        Assert.StartsWith("NotModelled.AdoOpenSchemaViewExpressionColumn", exprColRefusal.Description, StringComparison.Ordinal);
        Assert.Contains("VOuterExpr.S", exprColRefusal.Description, StringComparison.Ordinal);
        Ok(Method(exprCn, "Close"));

        string arithPath = TempPath(".accdb");
        DatabaseObject arithSeed = CreateDaoDatabase(arithPath);
        Ok(Method(arithSeed, "Execute", "CREATE TABLE T (ID COUNTER PRIMARY KEY, Name TEXT(20))", DbVersion120));
        Ok(Method(arithSeed, "CreateQueryDef", "VOuterArith", "SELECT N FROM VArith"));
        Ok(Method(arithSeed, "CreateQueryDef", "VArith", "SELECT ID + 1 AS N FROM T"));
        Ok(Method(arithSeed, "Close"));

        AdoConnectionObject arithCn = OpenAceConnection(arithPath);
        Failure arithColRefusal = Fail(Method(arithCn, "OpenSchema", 4));
        Assert.StartsWith("NotModelled.AdoOpenSchemaViewExpressionColumn", arithColRefusal.Description, StringComparison.Ordinal);
        Assert.Contains("VOuterArith.N", arithColRefusal.Description, StringComparison.Ordinal);
        Ok(Method(arithCn, "Close"));
    }

    // -------------------------------------------------------------------------
    // Bundle 2.4 — Connection.OpenSchema ByRef Restrictions & SchemaID
    // -------------------------------------------------------------------------

    [Fact]
    public unsafe void BugCrb076_OpenSchemaDereferencesByRefRestrictionsAndSchemaId()
    {
        // r-str-ado-act/ado-schema #66/#69, r-q54-excl-ddl-ix-cmd/ado-openschema-accdb #112, r-oledb-odbc/schema-others #220
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE T (ID LONG PRIMARY KEY)", DbVersion120));
        Ok(Method(seed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(path);
        MemberDecl openSchema = cn.Declaration.Member("OpenSchema", InvokeKind.Method);

        nint schema20 = AllocByRefVariant(VarType.I4, 20);
        nint schemaNeg1 = AllocByRefVariant(VarType.I4, -1);
        nint byRefEmpty = AllocByRefVariant(VarType.Empty);
        nint byRefNull = AllocByRefVariant(VarType.Null);
        nint byRefMissing = AllocByRefVariant(VarType.Error, unchecked((int)0x80020004));
        nint scalarBstr = Bstrs.FromUnits(1, "T", static (d, s) => s.AsSpan().CopyTo(d));
        nint byRefBstr = AllocByRefVariant(VarType.Bstr, innerPointer: scalarBstr);
        nint zeroGuidBstr = Bstrs.FromUnits(38, "{00000000-0000-0000-0000-000000000000}", static (d, s) => s.AsSpan().CopyTo(d));
        nint byRefZeroGuid = AllocByRefVariant(VarType.Bstr, innerPointer: zeroGuidBstr);
        using OwnedVariant varArrOwner = OwnedVariant.TakeArray(SafeArrays.Create(VarType.Variant, (0, 1)), VarType.Variant);
        nint varArr = varArrOwner.Pointer->Pointer;
        nint byRefVarArr = AllocByRefVariant(VarType.Array | VarType.Variant, innerPointer: varArr);
        try
        {
            // ByRef Variant Empty / Null / Missing succeed unrestricted (never fake 0x800A0CB3).
            AdoRecordsetObject rsEmpty = Recover<AdoRecordsetObject>(Ok(cn.Run(openSchema, [schema20, byRefEmpty, byRefMissing])));
            Ok(Method(rsEmpty, "Close"));

            AdoRecordsetObject rsNull = Recover<AdoRecordsetObject>(Ok(cn.Run(openSchema, [schema20, byRefNull, byRefEmpty])));
            Ok(Method(rsNull, "Close"));

            AdoRecordsetObject rsMissing = Recover<AdoRecordsetObject>(Ok(cn.Run(openSchema, [schema20, byRefMissing, byRefMissing])));
            Ok(Method(rsMissing, "Close"));

            // ByRef Variant Array(...) on adSchemaTables (20) now succeeds (86a16034a8.a1);
            // unrecorded schema (adSchemaViews = 23) still refuses honestly as NotModelled.AdoOpenSchemaRestrictions.
            AdoRecordsetObject rsArr = Recover<AdoRecordsetObject>(Ok(cn.Run(openSchema, [schema20, byRefVarArr, byRefMissing])));
            Ok(Method(rsArr, "Close"));

            nint schema23 = AllocByRefVariant(VarType.I4, 23);
            try
            {
                Failure arrFail = Fail(cn.Run(openSchema, [schema23, byRefVarArr, byRefMissing]));
                Assert.StartsWith("NotModelled.AdoOpenSchemaRestrictions", arrFail.Description, StringComparison.Ordinal);
            }
            finally
            {
                FreeManualCell(schema23);
            }

            // ByRef Variant BSTR fails 0x800A0CB3 (r-q54-excl-ddl-ix-cmd/ado-openschema-accdb #112).
            Failure bstrFail = Fail(cn.Run(openSchema, [schema20, byRefBstr, byRefMissing]));
            Assert.Equal(unchecked((int)0x800A0CB3), bstrFail.Scode);

            // ByRef Variant zero-GUID SchemaID with adSchemaProviderSpecific (-1) fails 0x800A0CB3 (r-oledb-odbc/schema-others #220).
            Failure guidFail = Fail(cn.Run(openSchema, [schemaNeg1, byRefMissing, byRefZeroGuid]));
            Assert.Equal(unchecked((int)0x800A0CB3), guidFail.Scode);
        }
        finally
        {
            FreeManualCell(schema20);
            FreeManualCell(schemaNeg1);
            FreeManualCell(byRefEmpty);
            FreeManualCell(byRefNull);
            FreeManualCell(byRefMissing);
            FreeManualCell(byRefBstr);
            FreeManualCell(byRefZeroGuid);
            FreeManualCell(byRefVarArr);
            Bstrs.Free(scalarBstr);
            Bstrs.Free(zeroGuidBstr);
        }

        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // Wave 116 Follow-Up — OdbcOpenDatabase.RefreshExternalCommittedWrites re-queues SkippedActiveLoadPages
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Wave116FollowUp_OdbcOpenDatabaseRequeuesSkippedActiveLoadPages()
    {
        string path = TempPath(".accdb");
        DatabaseObject seed = CreateDaoDatabase(path);
        Ok(Method(seed, "Execute", "CREATE TABLE OdbcT (ID LONG PRIMARY KEY, V LONG)", DbVersion120));
        Ok(Method(seed, "Execute", "INSERT INTO OdbcT VALUES (1, 10)", DbVersion120));
        Ok(Method(seed, "Close"));

        SessionFile file = SessionFile.OpenReader(path, out _)!;
        byte[] header = new byte[4096];
        Assert.Equal(TransferStatus.Complete, file.ReadAt(0, header).Status);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(header, out FileProfile? profile));
        FormatDescriptor fmt = profile!.Descriptor;
        ulong pages = file.GetExtent() / (ulong)fmt.PageSize;

        byte[] overridePage = new byte[fmt.PageSize];
        var baseSource = new FilePageSource(file, (uint)fmt.PageSize, pages, file.GetExtent());
        var gate = new GatedFileSource(baseSource, overridePage);
        var cache = new PageCache(gate, file.Incarnation, fmt.PageSize, 16);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, fmt, pages, out _, readProperties: true)!;

        var session = new ComDatabaseSession(
            file,
            lockFile: null,
            cache,
            profile,
            DatabaseHeader.Decode(header, fmt),
            pages,
            catalog,
            readOnly: true,
            "Wave119OdbcTest",
            exclusive: false);

        using OdbcOpenDatabase odbcDb = OdbcOpenDatabase.CreateFromSession(Path.GetFullPath(path), session, file, isReadOnly: true);

        ulong targetPage = (ulong)(uint)catalog.LocalTables(fmt).First(e => e.Name == "OdbcT").Id;
        Assert.False(odbcDb.Cache.IsResident(odbcDb.Cache.CurrentImage(targetPage)));

        // Block an active Pin load on targetPage using a dedicated thread so parallel xUnit ThreadPool load cannot starve startup.
        gate.BlockPage = targetPage;
        Task<PinResult> blockedLoad = Task.Factory.StartNew(() => odbcDb.Cache.Pin(targetPage), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(gate.LoadStarted.Wait(TimeSpan.FromSeconds(15)));

        // Queue external committed write notification for targetPage and refresh while active load is in flight.
        odbcDb.RecordExternalDiskWrite([targetPage], pages);
        Assert.True(odbcDb.HasPendingExternalPage(targetPage));

        odbcDb.RefreshExternalCommittedWrites();

        // SkippedActiveLoadPages must have been re-queued into _pendingExternalPages (never dropped).
        Assert.True(odbcDb.HasPendingExternalPage(targetPage));

        // Let the blocked load settle with old bytes.
        gate.AllowFinish.Set();
        using (PagePin stalePin = (await blockedLoad.WaitAsync(TimeSpan.FromSeconds(15))).Pin!)
        {
            Assert.NotNull(stalePin);
        }

        // Now update the backing override bytes and refresh again: re-queued targetPage invalidates cleanly!
        overridePage[0] = 0x5A;
        gate.UseOverride = true;
        gate.BlockPage = null;

        odbcDb.RefreshExternalCommittedWrites();
        Assert.False(odbcDb.HasPendingExternalPage(targetPage));

        Assert.Equal((byte)0x5A, ReadFirstByte(odbcDb.Cache, targetPage));
    }

    private static byte ReadFirstByte(PageCache cache, ulong page)
    {
        using PagePin pin = cache.Pin(page).Pin!;
        return pin.Bytes[0];
    }

    private sealed class GatedFileSource(IPageSource inner, byte[] overridePage) : IPageSource
    {
        public ulong? BlockPage { get; set; }
        public bool UseOverride { get; set; }
        public ManualResetEventSlim LoadStarted { get; } = new(false);
        public ManualResetEventSlim AllowFinish { get; } = new(false);

        public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
        {
            if (BlockPage == image.Page.PageNumber)
            {
                LoadStarted.Set();
                AllowFinish.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            if (UseOverride)
            {
                overridePage.CopyTo(frame.Span);
                return PageLoad.Complete;
            }
            return inner.Load(image, frame, unwanted);
        }
    }
}
