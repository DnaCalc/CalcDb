using System.Runtime.InteropServices;

using AdoCommandObject = CalcDb.Com.Ado.CommandObject;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoFieldDescriptor = CalcDb.Com.Ado.AdoFieldDescriptor;
using AdoFieldValues = CalcDb.Com.Ado.AdoFieldValues;
using AdoParameterObject = CalcDb.Com.Ado.ParameterObject;
using AdoParametersObject = CalcDb.Com.Ado.ParametersObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using AdoSqlText = CalcDb.Com.Ado.AdoSqlText;
using AdoxCatalogObject = CalcDb.Com.Ado.AdoxCatalogObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 108 Track 2 — Phase 1 High-Severity DAO &amp; ADO Lifecycle, Rebind, and Metadata Safety tests
/// (II-08, II-12 §§2–8 &amp; §§16–18, II-13, W-07, W-08, W-09, R-DAO-1, R-ADO-1, R-TXN-1):
/// <list type="bullet">
///   <item><c>BUG-CRB-045</c>: DAO <c>QueryDefObject.Plan()</c>/<c>ResetPlan()</c> held <c>ParameterObject</c> rebind/invalidation &amp; bounds safety;
///   <c>PropertiesObject</c>/<c>RecordsetsObject</c> owner-detach on <c>OnFinalRelease()</c>; <c>TableDefObject.RebindOrRefreshDefinition()</c> in-place DDL reload.</item>
///   <item><c>BUG-CRB-046</c>: ADO <c>ConnectionObject.OnFinalRelease()</c> live rollback &amp; <c>CloseCommit</c>;
///   <c>CommandObject.SetActiveConnectionInternal()</c> derived parameter reset &amp; <c>ParametersObject.DetachOwner()</c>;
///   <c>AdoxTablesObject</c> <c>LvProp</c> <c>Required</c> &amp; honest column types + <c>AdoSchema.BuildColumns</c> hidden complex filtering;
///   <c>AdoSqlText.RewriteQuestionMarkParameters</c> backtick-quoted identifiers.</item>
///   <item>Wave 107 Track 2 Gate 4 follow-up: <c>AdoFieldValues.Clone</c>/<c>ActualSizeOf</c> <c>SafeArrays.Shape</c> 1-D rank guard (<c>NotModelled.AdoFieldBinaryRank</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave108DaoAdoLifecycleSafetyTests : ComManagedTestBase
{
    private AdoxCatalogObject CreateAdoxCatalog()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        return (AdoxCatalogObject)Recover<DispatchObject>(CallResult.OfScalar(VarType.Dispatch, ptr));
    }

    private static int IntValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        int val = (VarType)v.Vt switch
        {
            VarType.I2 => unchecked((short)v.Int64),
            VarType.I4 => unchecked((int)v.Int64),
            _ => throw new InvalidOperationException($"Expected VT_I2 or VT_I4, got {(VarType)v.Vt}."),
        };
        result.ReleaseUntaken();
        return val;
    }

    private static (T Obj, nint Ptr) TakeUnowned<T>(CallResult result) where T : ComObject
    {
        Ok(result);
        nint ptr;
        if (result.HasScalar)
        {
            Assert.Equal(VarType.Dispatch, (VarType)result.Scalar.Vt);
            ptr = result.Scalar.Pointer;
            Assert.NotEqual(0, ptr);
            // Ownership transfers directly from CallResult's scalar to caller.
        }
        else
        {
            using OwnedVariant v = result.Value!;
            Assert.Equal(VarType.Dispatch, v.Type);
            ptr = v.Pointer->Pointer;
            Assert.NotEqual(0, ptr);
            Marshal.AddRef(ptr);
        }
        return (ComObject.Recover<T>(ptr), ptr);
    }

    private static void AssertDao3420(CallResult result)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Dao, result.Failure!.Kind);
        Assert.Equal(3420, result.Failure.Scode & 0xFFFF);
        Assert.Equal(DaoErrors.ObjectInvalid, result.Failure.Description);
    }

    private static void AssertAdoObjectNoLongerValid(CallResult result)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.Ado, result.Failure!.Kind);
        Assert.Equal(unchecked((int)0x800A0D5C), result.Failure.Scode);
    }

    // -------------------------------------------------------------------------
    // 1. BUG-CRB-045 — QueryDefObject.Plan() schema-change rebind & invalidation
    // -------------------------------------------------------------------------

    [Fact]
    public void Target1_QueryDef_SchemaChangeReplan_RebindsSurvivingParameterAndInvalidatesRemovedParameter()
    {
        // II-12 §§2-8, R-DAO-1, r-dao-1-err-1/query-sql-rewrite:
        // When DDL changes the schema so an implicit parameter becomes a base column and shifts surviving
        // BoundParameters indices, Plan() must rebind surviving held ParameterObjects to their new BoundIndex
        // and invalidate removed ones (DAO 3420) without IndexOutOfRangeException or BSTR leaks.
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1)", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (2)", 128));

        // Before ALTER TABLE, "Extra" does not exist in T so it binds as implicit parameter index 0,
        // and [pId] binds as parameter index 1.
        QueryDefObject qd = Recover<QueryDefObject>(Ok(Method(
            db,
            "CreateQueryDef",
            "QRebind",
            "SELECT ID, Extra FROM T WHERE ID = [pId]")));

        DispatchObject prms = Recover<DispatchObject>(Ok(Get(qd, "Parameters")));
        Assert.Equal(2, IntValue(Ok(Get(prms, "Count"))));

        ParameterObject pExtra = Recover<ParameterObject>(Ok(Get(prms, "Item", "Extra")));
        ParameterObject pId = Recover<ParameterObject>(Ok(Get(prms, "Item", "pId")));
        Ok(Put(pExtra, "Value", "before-ddl"));
        Ok(Put(pId, "Value", 2));
        Assert.Equal("before-ddl", TextValue(Ok(Get(pExtra, "Value"))));
        Assert.Equal("2", TextValue(Ok(Get(pId, "Value"))));

        // Add column Extra to T: bumps SqlSchemaGeneration; Extra ceases to be a parameter and pId shifts from slot 1 to slot 0.
        Ok(Method(db, "Execute", "ALTER TABLE T ADD COLUMN Extra LONG", 128));
        Ok(Method(db, "Execute", "UPDATE T SET Extra = ID * 10", 128));

        // Opening the QueryDef triggers Plan() re-plan on schema generation change.
        DispatchObject rs1 = Recover<DispatchObject>(Ok(Method(qd, "OpenRecordset", DbOpenSnapshot)));
        DispatchObject rs1Fields = Recover<DispatchObject>(Ok(Get(rs1, "Fields")));
        Assert.Equal(2, IntValue(Ok(Get(Recover<DispatchObject>(Ok(Get(rs1Fields, "Item", "ID"))), "Value"))));
        Assert.Equal(20, IntValue(Ok(Get(Recover<DispatchObject>(Ok(Get(rs1Fields, "Item", "Extra"))), "Value"))));
        Ok(Method(rs1, "Close"));

        // Surviving parameter pId must be rebound to slot 0 (no IndexOutOfRangeException, preserved value = "2").
        Assert.Equal(1, IntValue(Ok(Get(prms, "Count"))));
        Assert.Equal("2", TextValue(Ok(Get(pId, "Value"))));
        Ok(Put(pId, "Value", 1));
        Assert.Equal("1", TextValue(Ok(Get(pId, "Value"))));

        // Removed parameter pExtra must be permanently invalidated (DAO 3420) on both get and put (no slot shift, no BSTR leak).
        AssertDao3420(Get(pExtra, "Value"));
        AssertDao3420(Put(pExtra, "Value", "must-not-overwrite-pId-or-leak"));
        AssertDao3420(Get(pExtra, "Name"));

        // Verify pId was NOT overwritten by the refused pExtra.Value put, and opens row 1 cleanly.
        Assert.Equal("1", TextValue(Ok(Get(pId, "Value"))));
        DispatchObject rs2 = Recover<DispatchObject>(Ok(Method(qd, "OpenRecordset", DbOpenSnapshot)));
        DispatchObject rs2Fields = Recover<DispatchObject>(Ok(Get(rs2, "Fields")));
        Assert.Equal(1, IntValue(Ok(Get(Recover<DispatchObject>(Ok(Get(rs2Fields, "Item", "ID"))), "Value"))));
        Assert.Equal(10, IntValue(Ok(Get(Recover<DispatchObject>(Ok(Get(rs2Fields, "Item", "Extra"))), "Value"))));
        Ok(Method(rs2, "Close"));
    }

    [Fact]
    public void Target2_QueryDef_ResetPlan_OnDraftSqlAppendAndRefresh_InvalidatesHeldParameters()
    {
        // II-12 §§2-8, R-DAO-1: ResetPlan() from PutSql (draft/temp), TransitionToSaved (QueryDefs.Append),
        // and RebindAfterRefresh (QueryDefs.Refresh) invalidates held ParameterObjects & detached Parameters collections.
        string path = TempPath(".accdb");
        DatabaseObject db = CreateDaoDatabase(path);
        Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(40))", 128));
        Ok(Method(db, "Execute", "INSERT INTO T VALUES (1, 'one')", 128));

        // Part A: Temporary QueryDef SQL put triggers ResetPlan().
        QueryDefObject tempQd = Recover<QueryDefObject>(Ok(Method(
            db,
            "CreateQueryDef",
            "",
            "PARAMETERS pA Text, pB Long; SELECT ID, V FROM T WHERE ID = pB")));
        DispatchObject tempPrms = Recover<DispatchObject>(Ok(Get(tempQd, "Parameters")));
        ParameterObject pA = Recover<ParameterObject>(Ok(Get(tempPrms, "Item", "pA")));
        ParameterObject pB = Recover<ParameterObject>(Ok(Get(tempPrms, "Item", "pB")));
        Ok(Put(pA, "Value", "hello"));
        Ok(Put(pB, "Value", 1));

        // Rewrite SQL to drop pA and keep only pB (shifting pB from slot 1 to slot 0).
        Ok(Put(tempQd, "SQL", "PARAMETERS pB Long; SELECT ID, V FROM T WHERE ID = pB"));

        // Removed parameter pA must fail DAO 3420 cleanly (no IndexOutOfRangeException, no slot shift, no BSTR leak).
        AssertDao3420(Get(pA, "Value"));
        AssertDao3420(Put(pA, "Value", "leaked-bstr-check"));
        // Held Parameters collection keeps COM identity and rebinds in place; surviving pB is rebound to slot 0!
        Assert.Equal(1, IntValue(Ok(Get(tempPrms, "Count"))));
        Assert.Same(pB, Recover<ParameterObject>(Ok(Get(tempPrms, "Item", "pB"))));
        Ok(Put(pB, "Value", 1));
        Assert.Equal(1, IntValue(Ok(Get(pB, "Value"))));

        // Part B: Draft QueryDef TransitionToSaved via QueryDefs.Append triggers ResetPlan() and rebinds surviving p1.
        QueryDefObject unnamedDraft = Recover<QueryDefObject>(Ok(Method(db, "CreateQueryDef")));
        Ok(Put(unnamedDraft, "Name", "QDraft2"));
        Ok(Put(unnamedDraft, "SQL", "PARAMETERS p1 Long; SELECT ID FROM T WHERE ID = p1"));
        DispatchObject draftPrms = Recover<DispatchObject>(Ok(Get(unnamedDraft, "Parameters")));
        ParameterObject draftP1 = Recover<ParameterObject>(Ok(Get(draftPrms, "Item", "p1")));
        Ok(Put(draftP1, "Value", 1));

        DispatchObject qdfs = Recover<DispatchObject>(Ok(Get(db, "QueryDefs")));
        Ok(Method(qdfs, "Append", unnamedDraft));
        Assert.Equal(1, IntValue(Ok(Get(draftPrms, "Count"))));
        Ok(Put(draftP1, "Value", 1));
        Assert.Equal(1, IntValue(Ok(Get(draftP1, "Value"))));

        // Part C: RebindAfterRefresh via QueryDefs.Refresh triggers ResetPlan(): drops old p1 (DAO 3420) and rebinds collection to pNew.
        DatabaseObject peer = OpenDaoPath(path, readOnly: false);
        QueryDefObject heldSaved = Recover<QueryDefObject>(Ok(Get(qdfs, "Item", "QDraft2")));
        DispatchObject savedPrms = Recover<DispatchObject>(Ok(Get(heldSaved, "Parameters")));
        ParameterObject savedP1 = Recover<ParameterObject>(Ok(Get(savedPrms, "Item", "p1")));
        Ok(Put(savedP1, "Value", 1));

        DispatchObject peerQdfs = Recover<DispatchObject>(Ok(Get(peer, "QueryDefs")));
        QueryDefObject peerQd = Recover<QueryDefObject>(Ok(Get(peerQdfs, "Item", "QDraft2")));
        Ok(Put(peerQd, "SQL", "PARAMETERS pNew Long; SELECT ID FROM T WHERE ID = pNew"));

        Ok(Method(qdfs, "Refresh"));
        AssertDao3420(Get(savedP1, "Value"));
        AssertDao3420(Put(savedP1, "Value", 7));
        Assert.Equal(1, IntValue(Ok(Get(savedPrms, "Count"))));
        Assert.Equal("pNew", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(savedPrms, "Item", 0))), "Name"))));
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-045 — DAO PropertiesObject & RecordsetsObject owner lifetime
    // -------------------------------------------------------------------------

    [Fact]
    public void Target3_DaoProperties_And_Recordsets_AfterOwnerFinalRelease_Fail3420WithoutUafOrCycles()
    {
        // II-12 §§2-8, II-13, R-DAO-1:
        // Releasing a DAO owner (Field, TableDef, QueryDef, Database) while a caller still holds its Properties,
        // Property, or Recordsets wrapper must detach the owner during OnFinalRelease() so subsequent calls fail
        // DAO 3420 cleanly instead of invoking on a final-released ComObject, with zero COM reference cycles.
        string path = TempPath(".accdb");
        {
            DatabaseObject setup = CreateDaoDatabase(path);
            Ok(Method(setup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(40))", 128));
            QueryDefObject q = Recover<QueryDefObject>(Ok(Method(setup, "CreateQueryDef", "Q1", "SELECT ID, V FROM T")));
            _ = q;
            Ok(Method(setup, "Close"));
        }

        // Open Database manually (untracked by base _held list so we control exact Release counts).
        (DatabaseObject db, nint dbPtr) = TakeUnowned<DatabaseObject>(Method(CreateDaoEngine(), "OpenDatabase", path, false, false));

        (DispatchObject dbProps, nint dbPropsPtr) = TakeUnowned<DispatchObject>(Get(db, "Properties"));
        (DispatchObject dbNameProp, nint dbNamePropPtr) = TakeUnowned<DispatchObject>(Get(dbProps, "Item", "Name"));
        (DispatchObject rsets, nint rsetsPtr) = TakeUnowned<DispatchObject>(Get(db, "Recordsets"));
        Assert.Equal(0, IntValue(Ok(Get(rsets, "Count"))));
        Assert.Equal(path, TextValue(Ok(Get(dbNameProp, "Value"))));

        // TableDef + Field Properties lifetime across owner final release.
        (DispatchObject tdfs, nint tdfsPtr) = TakeUnowned<DispatchObject>(Get(db, "TableDefs"));
        (TableDefObject tdf, nint tdfPtr) = TakeUnowned<TableDefObject>(Get(tdfs, "Item", "T"));
        (DispatchObject tdfProps, nint tdfPropsPtr) = TakeUnowned<DispatchObject>(Get(tdf, "Properties"));
        (DispatchObject tdfNameProp, nint tdfNamePropPtr) = TakeUnowned<DispatchObject>(Get(tdfProps, "Item", "Name"));
        Assert.Equal("T", TextValue(Ok(Get(tdfNameProp, "Value"))));

        (DispatchObject flds, nint fldsPtr) = TakeUnowned<DispatchObject>(Get(tdf, "Fields"));
        (DispatchObject fld, nint fldPtr) = TakeUnowned<DispatchObject>(Get(flds, "Item", "ID"));
        (DispatchObject fldProps, nint fldPropsPtr) = TakeUnowned<DispatchObject>(Get(fld, "Properties"));
        (DispatchObject fldNameProp, nint fldNamePropPtr) = TakeUnowned<DispatchObject>(Get(fldProps, "Item", "Name"));
        Assert.Equal("ID", TextValue(Ok(Get(fldNameProp, "Value"))));

        // Releasing fld while fldProps & fldNameProp are held keeps fld alive via child-owns-parent COM lifetime
        // (supporting VBA transient-parent For Each without UAF or cycles); releasing fldNameProp & fldProps then drops all to 0.
        Assert.Equal(1, Marshal.Release(fldPtr));
        Assert.True(IntValue(Ok(Get(fldProps, "Count"))) > 0);
        Assert.Equal("ID", TextValue(Ok(Get(fldNameProp, "Value"))));
        Assert.Equal(0, Marshal.Release(fldNamePropPtr));
        Assert.Equal(0, Marshal.Release(fldPropsPtr));

        // Release flds, then release tdf while tdfProps & tdfNameProp are held: tdf stays alive until its Properties release.
        Marshal.Release(fldsPtr);
        Assert.Equal(1, Marshal.Release(tdfPtr));
        Assert.True(IntValue(Ok(Get(tdfProps, "Count"))) > 0);
        Assert.Equal("T", TextValue(Ok(Get(tdfNameProp, "Value"))));
        Assert.Equal(0, Marshal.Release(tdfNamePropPtr));
        Assert.Equal(0, Marshal.Release(tdfPropsPtr));
        Marshal.Release(tdfsPtr);

        // QueryDef Properties lifetime: child-owns-parent keeps qd alive while qdProps/qdNameProp are held, then drops cleanly to 0.
        (DispatchObject qdfs, nint qdfsPtr) = TakeUnowned<DispatchObject>(Get(db, "QueryDefs"));
        (QueryDefObject qd, nint qdPtr) = TakeUnowned<QueryDefObject>(Get(qdfs, "Item", "Q1"));
        (DispatchObject qdProps, nint qdPropsPtr) = TakeUnowned<DispatchObject>(Get(qd, "Properties"));
        (DispatchObject qdNameProp, nint qdNamePropPtr) = TakeUnowned<DispatchObject>(Get(qdProps, "Item", "Name"));
        Assert.Equal("Q1", TextValue(Ok(Get(qdNameProp, "Value"))));
        Assert.Equal(1, Marshal.Release(qdPtr));
        Assert.True(IntValue(Ok(Get(qdProps, "Count"))) > 0);
        Assert.Equal("Q1", TextValue(Ok(Get(qdNameProp, "Value"))));
        Assert.Equal(0, Marshal.Release(qdNamePropPtr));
        Assert.Equal(0, Marshal.Release(qdPropsPtr));

        // Parameterized QueryDef Parameters lifetime: Parameters keeps QueryDef alive (For Each p In db.QueryDefs("Q").Parameters),
        // then releases cleanly to refcount 0 with zero cycles when Parameters is released.
        (QueryDefObject paramQd, nint paramQdPtr) = TakeUnowned<QueryDefObject>(Method(db, "CreateQueryDef", "", "PARAMETERS p1 Long; SELECT ID FROM T WHERE ID = p1"));
        (DispatchObject paramQdsPrms, nint paramQdsPrmsPtr) = TakeUnowned<DispatchObject>(Get(paramQd, "Parameters"));
        Assert.Equal(1, IntValue(Ok(Get(paramQdsPrms, "Count"))));
        Assert.Equal(1, Marshal.Release(paramQdPtr));
        Assert.Equal(1, IntValue(Ok(Get(paramQdsPrms, "Count"))));
        (DispatchObject p0, nint p0Ptr) = TakeUnowned<DispatchObject>(Get(paramQdsPrms, "Item", 0));
        Assert.Equal("p1", TextValue(Ok(Get(p0, "Name"))));
        Assert.Equal(0, Marshal.Release(p0Ptr));
        Assert.Equal(0, Marshal.Release(paramQdsPrmsPtr));
        Marshal.Release(qdfsPtr);

        // Final-release db WITHOUT calling Close() while dbProps, dbNameProp, and rsets are held!
        Assert.Equal(0, Marshal.Release(dbPtr));
        AssertDao3420(Get(rsets, "Count"));
        AssertDao3420(Get(dbProps, "Count"));
        AssertDao3420(Get(dbNameProp, "Value"));

        // Releasing all held children reaches refcount 0 (zero COM reference cycles).
        Assert.Equal(0, Marshal.Release(rsetsPtr));
        Assert.Equal(0, Marshal.Release(dbNamePropPtr));
        Assert.Equal(0, Marshal.Release(dbPropsPtr));
    }

    // -------------------------------------------------------------------------
    // 3. BUG-CRB-045 — TableDefObject.RebindOrRefreshDefinition() on in-place DDL
    // -------------------------------------------------------------------------

    [Fact]
    public void Target4_TableDefsRefresh_InPlaceDdl_RefreshesHeldTableDefColumnsIndexesAndBlob()
    {
        // II-12 §§2-8, R-DAO-1: When TableDefs.Refresh() runs after in-place DDL (updated.Id == _entry.Id),
        // held TableDefObject wrappers must reload Definition AND Blob, invalidate _properties,
        // and relist _fields (calling RefreshHeldFieldsFromDefinition) and _indexes.
        string path = TempPath(".accdb");
        DatabaseObject db1 = CreateDaoDatabase(path);
        Ok(Method(db1, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, A LONG)", 128));

        DispatchObject tdfs1 = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
        Ok(Method(tdfs1, "Refresh"));
        TableDefObject heldTd = Recover<TableDefObject>(Ok(Get(tdfs1, "Item", "T")));
        DispatchObject heldFields = Recover<DispatchObject>(Ok(Get(heldTd, "Fields")));
        DispatchObject heldFieldA = Recover<DispatchObject>(Ok(Get(heldFields, "Item", "A")));
        DispatchObject heldIndexes = Recover<DispatchObject>(Ok(Get(heldTd, "Indexes")));
        DispatchObject heldProps = Recover<DispatchObject>(Ok(Get(heldTd, "Properties")));
        _ = heldProps;

        Assert.Equal(2, IntValue(Ok(Get(heldFields, "Count"))));
        Assert.Equal(1, IntValue(Ok(Get(heldIndexes, "Count"))));
        Assert.Equal("", TextValue(Ok(Get(heldTd, "ValidationRule"))));

        // Perform in-place DDL & LvProp updates (same MSysObjects Id) via peer session + db1.
        DatabaseObject db2 = OpenDaoPath(path, readOnly: false);
        Ok(Method(db2, "Execute", "ALTER TABLE T ADD COLUMN B TEXT(20)", 128));
        Ok(Method(db2, "Execute", "CREATE INDEX IX_A ON T (A)", 128));
        DispatchObject tdfs2 = Recover<DispatchObject>(Ok(Get(db2, "TableDefs")));
        Ok(Method(tdfs2, "Refresh"));
        TableDefObject peerTd = Recover<TableDefObject>(Ok(Get(tdfs2, "Item", "T")));
        Ok(Put(peerTd, "ValidationRule", "[A] > 0"));
        DispatchObject peerFieldA = Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(peerTd, "Fields"))), "Item", "A")));
        Ok(Put(peerFieldA, "Required", true));

        // Refresh TableDefs on db1: held TableDef, Fields, Indexes, and Properties must reflect all in-place changes!
        Ok(Method(tdfs1, "Refresh"));

        Assert.Equal(3, IntValue(Ok(Get(heldFields, "Count"))));
        Assert.Equal("B", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(heldFields, "Item", "B"))), "Name"))));
        Assert.Equal(2, IntValue(Ok(Get(heldIndexes, "Count"))));
        Assert.Equal("IX_A", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(heldIndexes, "Item", "IX_A"))), "Name"))));
        Assert.Equal("[A] > 0", TextValue(Ok(Get(heldTd, "ValidationRule"))).TrimEnd('\0'));
        Assert.Equal("[A] > 0", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(heldTd, "Properties"))), "Item", "ValidationRule"))), "Value"))).TrimEnd('\0'));
        Assert.True(BoolValue(Ok(Get(heldFieldA, "Required"))));
        Assert.True(BoolValue(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(heldFieldA, "Properties"))), "Item", "Required"))), "Value"))));
    }

    // -------------------------------------------------------------------------
    // 4. BUG-CRB-046 — ConnectionObject.OnFinalRelease() rollback & CloseCommit
    // -------------------------------------------------------------------------

    [Fact]
    public void Target5_AdoConnection_OnFinalRelease_RollsBackLiveBeginTransAndFlushesCloseCommit()
    {
        // II-08, II-12 §16, R-ADO-1, R-TXN-1:
        // Releasing an open ADODB.Connection without calling Close() must physically roll back any active
        // BeginTrans frames and flush CloseCommit once Depth == 0, matching explicit Close() / DAO DatabaseObject.
        string path = TempPath(".accdb");
        {
            DatabaseObject setup = CreateDaoDatabase(path);
            Ok(Method(setup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(40))", 128));
            Ok(Method(setup, "Execute", "INSERT INTO T VALUES (1, 'committed')", 128));
            Ok(Method(setup, "Close"));
        }

        // Open ADO connection manually (untracked) so we can trigger OnFinalRelease() directly without Close().
        nint cnPtr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &cnPtr));
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(cnPtr);
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};"));

        // Committed write (leaves close-commit obligations) followed by nested uncommitted BeginTrans (depth 2).
        Ok(Method(cn, "Execute", "INSERT INTO T VALUES (2, 'persisted-before-txn')", Missing(), 128)).ReleaseUntaken();
        Assert.Equal(1, IntValue(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "UPDATE T SET V = 'dirty-lvl1' WHERE ID = 1", Missing(), 128)).ReleaseUntaken();
        Assert.Equal(2, IntValue(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "INSERT INTO T VALUES (3, 'uncommitted-lvl2')", Missing(), 128)).ReleaseUntaken();

        // Final-release WITHOUT calling RollbackTrans() or Close().
        Assert.Equal(0, Marshal.Release(cnPtr));

        // Reopen with a fresh DAO database (independent file open) and verify committed rows survived and uncommitted rows rolled back.
        DatabaseObject verify = OpenDaoPath(path, readOnly: false);
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(verify, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", DbOpenSnapshot)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Recover<DispatchObject>(Ok(Get(flds, "Item", "ID")));
        DispatchObject fV = Recover<DispatchObject>(Ok(Get(flds, "Item", "V")));

        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(1, IntValue(Ok(Get(fId, "Value"))));
        Assert.Equal("committed", TextValue(Ok(Get(fV, "Value"))));
        Ok(Method(rs, "MoveNext"));

        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(2, IntValue(Ok(Get(fId, "Value"))));
        Assert.Equal("persisted-before-txn", TextValue(Ok(Get(fV, "Value"))));
        Ok(Method(rs, "MoveNext"));

        Assert.True(BoolValue(Ok(Get(rs, "EOF"))));
        Ok(Method(rs, "Close"));
    }

    // -------------------------------------------------------------------------
    // 5. BUG-CRB-046 — CommandObject ActiveConnection switch & Parameters detach
    // -------------------------------------------------------------------------

    [Fact]
    public void Target6_AdoCommand_ActiveConnectionSwitch_ResetsDerivedParams_PreservesManual_AndDetachesOnRelease()
    {
        // II-12 §17, R-ADO-1, evidence/r-ado-1b/param-connection-change calls 28-36:
        // Switching ActiveConnection resets derived Parameters so the new connection derives fresh parameters,
        // preserves manually appended Parameters, and Command.OnFinalRelease() detaches ParametersObject cleanly.
        string pathA = TempPath(".accdb");
        string pathB = TempPath(".accdb");
        {
            DatabaseObject dbA = CreateDaoDatabase(pathA);
            Ok(Method(dbA, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(40))", 128));
            Ok(Method(dbA, "Execute", "INSERT INTO T VALUES (1, 'alpha')", 128));
            Ok(Method(dbA, "Close"));

            DatabaseObject dbB = CreateDaoDatabase(pathB);
            Ok(Method(dbB, "Execute", "CREATE TABLE OtherTbl (ID LONG)", 128));
            Ok(Method(dbB, "Close"));
        }

        AdoConnectionObject cnA = OpenAceConnection(pathA);
        AdoConnectionObject cnA2 = OpenAceConnection(pathA);
        AdoConnectionObject cnB = OpenAceConnection(pathB);

        // Part A: Derived parameters reset on ActiveConnection switch.
        AdoCommandObject cmd = CreateAdoCommand();
        Ok(PutRef(cmd, "ActiveConnection", cnA));
        Ok(Put(cmd, "CommandText", "SELECT ID, V FROM T WHERE ID = ?"));
        Ok(Put(cmd, "CommandType", 1));
        AdoParametersObject prs = Recover<AdoParametersObject>(Ok(Get(cmd, "Parameters")));
        Ok(Method(prs, "Refresh"));
        Assert.Equal(1, IntValue(Ok(Get(prs, "Count"))));
        AdoParameterObject pFromA = Recover<AdoParameterObject>(Ok(Get(prs, "Item", 0)));

        // Switch to cnB where table T does not exist: derived count must re-derive to 0 (not keep stale 1 from cnA!).
        Ok(PutRef(cmd, "ActiveConnection", cnB));
        Assert.Equal(0, IntValue(Ok(Get(prs, "Count"))));

        // Switch to cnA2 where table T exists: must derive a fresh Parameter wrapper (different identity from pFromA).
        Ok(PutRef(cmd, "ActiveConnection", cnA2));
        Assert.Equal(1, IntValue(Ok(Get(prs, "Count"))));
        AdoParameterObject pFromA2 = Recover<AdoParameterObject>(Ok(Get(prs, "Item", 0)));
        Assert.NotSame(pFromA, pFromA2);
        Ok(Put(pFromA2, "Value", 1));
        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cmd, "Execute")));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal("alpha", TextValue(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Item", "V"))), "Value"))));
        Ok(Method(rs, "Close"));

        // Part B: Manually appended parameters are preserved across ActiveConnection switch.
        AdoCommandObject manualCmd = CreateAdoCommand();
        Ok(PutRef(manualCmd, "ActiveConnection", cnA));
        Ok(Put(manualCmd, "CommandText", "SELECT ID, V FROM T WHERE ID = ?"));
        Ok(Put(manualCmd, "CommandType", 1));
        AdoParametersObject manualPrs = Recover<AdoParametersObject>(Ok(Get(manualCmd, "Parameters")));
        AdoParameterObject manualP = Recover<AdoParameterObject>(Ok(Method(manualCmd, "CreateParameter", "pId", 3, 1, 0, 1)));
        Ok(Method(manualPrs, "Append", manualP));
        Ok(PutRef(manualCmd, "ActiveConnection", cnA2));
        Assert.Equal(1, IntValue(Ok(Get(manualPrs, "Count"))));
        Assert.Same(manualP, Recover<AdoParameterObject>(Ok(Get(manualPrs, "Item", 0))));

        // Part B2: Scalar Parameters bound via Execute(ra, scalar) must not leak across ActiveConnection switch.
        AdoCommandObject scalarCmd = CreateAdoCommand();
        Ok(PutRef(scalarCmd, "ActiveConnection", cnA));
        Ok(Put(scalarCmd, "CommandText", "SELECT ID, V FROM T WHERE ID = ?"));
        Ok(Put(scalarCmd, "CommandType", 1));
        AdoRecordsetObject rsScalar1 = Recover<AdoRecordsetObject>(Ok(Method(scalarCmd, "Execute", Missing(), 1)));
        Assert.False(BoolValue(Ok(Get(rsScalar1, "EOF"))));
        Ok(Method(rsScalar1, "Close"));
        Ok(PutRef(scalarCmd, "ActiveConnection", cnA2));
        // Switching ActiveConnection must clear _lastScalarParam so Execute() with omitted Parameters fails missing-param, not rebinding cnA's scalar 1.
        Failure missingAfterSwitch = Fail(Method(scalarCmd, "Execute"));
        Assert.Equal(FailureKind.Ado, missingAfterSwitch.Kind);

        // Part C: Final-releasing CommandObject detaches held ParametersObject cleanly (0x800A0D5C, no UAF).
        nint cmdPtr;
        Assert.Equal(HResults.S_OK, AdoCommandObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &cmdPtr));
        AdoCommandObject rawCmd = ComObject.Recover<AdoCommandObject>(cmdPtr);
        Ok(PutRef(rawCmd, "ActiveConnection", cnA));
        Ok(Put(rawCmd, "CommandText", "SELECT ID FROM T WHERE ID = ?"));
        Ok(Put(rawCmd, "CommandType", 1));
        (AdoParametersObject heldPrs, nint heldPrsPtr) = TakeUnowned<AdoParametersObject>(Get(rawCmd, "Parameters"));
        Assert.Equal(1, IntValue(Ok(Get(heldPrs, "Count"))));

        Assert.Equal(0, Marshal.Release(cmdPtr));
        AssertAdoObjectNoLongerValid(Get(heldPrs, "Count"));
        AssertAdoObjectNoLongerValid(Get(heldPrs, "Item", 0));
        AssertAdoObjectNoLongerValid(Method(heldPrs, "Refresh"));
        AssertAdoObjectNoLongerValid(Method(heldPrs, "Delete", 0));
        Assert.Equal(0, Marshal.Release(heldPrsPtr));
    }

    // -------------------------------------------------------------------------
    // 6. BUG-CRB-046 — ADOX LvProp Required/honest types & AdoSchema hidden complex
    // -------------------------------------------------------------------------

    [Fact]
    public void Target7_Adox_ReadsLvPropRequiredAndHonestTypes_AndAdoSchemaFiltersHiddenComplexColumns()
    {
        // II-12 §§16-18, R-ADO-1, evidence/r-q74-lab-ready-gate/adox-types-create-views-delete-and-parentcatalog-accdb,
        // evidence/r-q77-lab-ready-gate/adox-columns-order-ado-find-skip-and-relations-order:
        // ADOX.Table.Columns must report honest DataTypeEnum codes (never fabricated 0), compute Nullable from
        // MSysObjects.LvProp Required (and non-nullable Boolean / AutoNumber), and both ADOX & AdoSchema.BuildColumns
        // must omit hidden internal complex version-history backing columns (ExtendedFlags & 0x20).
        string path = TempPath(".accdb");
        {
            DatabaseObject db = CreateDaoDatabase(path);
            Ok(Method(db, "Execute", "CREATE TABLE TMeta (ID COUNTER CONSTRAINT PK_TMeta PRIMARY KEY, ReqLong LONG NOT NULL, OptLong LONG, Flag BIT, OptText TEXT(20), Notes MEMO)", 128));
            // Enable AppendOnly on Notes so ACE/CalcDb creates the hidden internal complex version-history backing column.
            DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
            Ok(Method(tdfs, "Refresh"));
            TableDefObject td = Recover<TableDefObject>(Ok(Get(tdfs, "Item", "TMeta")));
            DispatchObject notesFld = Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "Item", "Notes")));
            Ok(Put(notesFld, "AppendOnly", true));
            Ok(Method(db, "Close"));
        }

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoxCatalogObject cat = CreateAdoxCatalog();
        Ok(PutRef(cat, "ActiveConnection", cn));
        DispatchObject tbl = Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(cat, "Tables"))), "Item", "TMeta")));
        DispatchObject cols = Recover<DispatchObject>(Ok(Get(tbl, "Columns")));

        Assert.Equal(6, IntValue(Ok(Get(cols, "Count"))));

        void AssertCol(string name, int expectedType, bool expectedNullable)
        {
            DispatchObject col = Recover<DispatchObject>(Ok(Get(cols, "Item", name)));
            Assert.Equal(expectedType, IntValue(Ok(Get(col, "Type"))));
            DispatchObject colProps = Recover<DispatchObject>(Ok(Get(col, "Properties")));
            Assert.Equal(expectedNullable, BoolValue(Ok(Get(Recover<DispatchObject>(Ok(Get(colProps, "Item", "Nullable"))), "Value"))));
        }

        AssertCol("ID", 3, expectedNullable: false);         // AutoNumber -> adInteger, Nullable=False
        AssertCol("ReqLong", 3, expectedNullable: false);    // NOT NULL (LvProp Required=True) -> adInteger, Nullable=False
        AssertCol("OptLong", 3, expectedNullable: true);     // Nullable Long -> adInteger, Nullable=True
        AssertCol("Flag", 11, expectedNullable: false);      // BIT -> adBoolean, Nullable=False
        AssertCol("OptText", 202, expectedNullable: true);   // TEXT(20) -> adVarWChar, Nullable=True
        AssertCol("Notes", 203, expectedNullable: true);     // MEMO (AppendOnly) -> adLongVarWChar, Nullable=True

        // AdoSchema.BuildColumns (adSchemaColumns = 4) must also omit the hidden complex version-history column
        // instead of failing NotModelled.AdoOpenSchemaColumnType, and emit contiguous ordinals 1..6.
        AdoRecordsetObject schemaRs = Recover<AdoRecordsetObject>(Ok(Method(cn, "OpenSchema", 4)));
        DispatchObject sFields = Recover<DispatchObject>(Ok(Get(schemaRs, "Fields")));
        DispatchObject fTbl = Recover<DispatchObject>(Ok(Get(sFields, "Item", "TABLE_NAME")));
        DispatchObject fCol = Recover<DispatchObject>(Ok(Get(sFields, "Item", "COLUMN_NAME")));
        DispatchObject fOrd = Recover<DispatchObject>(Ok(Get(sFields, "Item", "ORDINAL_POSITION")));
        DispatchObject fNull = Recover<DispatchObject>(Ok(Get(sFields, "Item", "IS_NULLABLE")));

        var seen = new Dictionary<string, (double Ordinal, bool Nullable)>(StringComparer.OrdinalIgnoreCase);
        while (!BoolValue(Ok(Get(schemaRs, "EOF"))))
        {
            if (string.Equals(TextValue(Ok(Get(fTbl, "Value"))), "TMeta", StringComparison.OrdinalIgnoreCase))
            {
                string colName = TextValue(Ok(Get(fCol, "Value")));
                double ord = DoubleValue(Ok(Get(fOrd, "Value")));
                bool isNull = BoolValue(Ok(Get(fNull, "Value")));
                seen[colName] = (ord, isNull);
            }
            Ok(Method(schemaRs, "MoveNext"));
        }
        Ok(Method(schemaRs, "Close"));

        Assert.Equal(6, seen.Count);
        Assert.Equal([1.0, 2.0, 3.0, 4.0, 5.0, 6.0], seen.Values.Select(v => v.Ordinal).OrderBy(x => x).ToArray());
        Assert.False(seen["ID"].Nullable);
        Assert.False(seen["ReqLong"].Nullable);
        Assert.True(seen["OptLong"].Nullable);
        Assert.False(seen["Flag"].Nullable);
        Assert.True(seen["OptText"].Nullable);
        Assert.True(seen["Notes"].Nullable);
    }

    // -------------------------------------------------------------------------
    // 7. BUG-CRB-046 — AdoSqlText.RewriteQuestionMarkParameters backtick quotes
    // -------------------------------------------------------------------------

    [Fact]
    public void Target8_AdoSqlText_RewriteQuestionMarkParameters_SkipsBacktickQuotedIdentifiers()
    {
        // II-11, II-12 §17, R-SQL-1 (r-q3-sql/backtick-names):
        // Backtick-quoted identifiers (`...`) must be skipped identically to bracketed identifiers ([...]).
        string r1 = AdoSqlText.RewriteQuestionMarkParameters("SELECT `A?B` FROM T WHERE ID = ?", out int c1);
        Assert.Equal(1, c1);
        Assert.Equal("SELECT `A?B` FROM T WHERE ID = [__ado_p1]", r1);

        string r2 = AdoSqlText.RewriteQuestionMarkParameters(
            "SELECT `A?B`, [C?D], 'e?f', \"g?h\", #2025-01-01?# FROM `Tbl?1` WHERE X = ? AND Y = ?",
            out int c2);
        Assert.Equal(2, c2);
        Assert.Equal(
            "SELECT `A?B`, [C?D], 'e?f', \"g?h\", #2025-01-01?# FROM `Tbl?1` WHERE X = [__ado_p1] AND Y = [__ado_p2]",
            r2);

        string r3 = AdoSqlText.RewriteQuestionMarkParameters("SELECT `A?B", out int c3);
        Assert.Equal(0, c3);
        Assert.Equal("SELECT `A?B", r3);

        // End-to-end ADODB.Command execution using backtick-quoted column containing '?'.
        string path = TempPath(".accdb");
        {
            DatabaseObject db = CreateDaoDatabase(path);
            Ok(Method(db, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, `A?B` LONG)", 128));
            Ok(Method(db, "Execute", "INSERT INTO T (ID, `A?B`) VALUES (7, 42)", 128));
            Ok(Method(db, "Close"));
        }

        AdoConnectionObject cn = OpenAceConnection(path);
        AdoCommandObject cmd = CreateAdoCommand();
        Ok(PutRef(cmd, "ActiveConnection", cn));
        Ok(Put(cmd, "CommandText", "SELECT `A?B` FROM T WHERE ID = ?"));
        Ok(Put(cmd, "CommandType", 1));
        AdoParametersObject prs = Recover<AdoParametersObject>(Ok(Get(cmd, "Parameters")));
        Assert.Equal(1, IntValue(Ok(Get(prs, "Count"))));
        Ok(Put(Recover<AdoParameterObject>(Ok(Get(prs, "Item", 0))), "Value", 7));

        AdoRecordsetObject rs = Recover<AdoRecordsetObject>(Ok(Method(cmd, "Execute")));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(42, IntValue(Ok(Get(Recover<DispatchObject>(Ok(Get(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Item", 0))), "Value"))));
        Ok(Method(rs, "Close"));
    }

    // -------------------------------------------------------------------------
    // 8. Wave 107 Track 2 follow-up — AdoFieldValues SafeArrays.Shape rank guard
    // -------------------------------------------------------------------------

    [Fact]
    public void Target9_AdoFieldValues_CloneAndActualSize_RefuseNon1DBinarySafeArray()
    {
        // II-02, II-12 §18: Non-1D VT_ARRAY | VT_UI1 payloads must be refused with NotModelled.AdoFieldBinaryRank
        // instead of indexing SafeArrays.Shape(psa)[0] blindly.
        nint psa2d = SafeArrays.Create(VarType.UI1, (0, 2), (0, 3));
        using OwnedVariant arr2d = OwnedVariant.TakeArray(psa2d, VarType.UI1);

        Assert.False(AdoFieldValues.TryClone(arr2d, out OwnedVariant? badClone, out Failure? cloneRefusal));
        Assert.Null(badClone);
        Assert.NotNull(cloneRefusal);
        Assert.StartsWith("NotModelled.AdoFieldBinaryRank:", cloneRefusal!.Description);

        InvalidOperationException cloneEx = Assert.Throws<InvalidOperationException>(() => AdoFieldValues.Clone(arr2d));
        Assert.StartsWith("NotModelled.AdoFieldBinaryRank:", cloneEx.Message);

        var varBinDesc = new AdoFieldDescriptor("B", 204, 10, 255, 255, 0, false, null, 0);
        var longBinDesc = new AdoFieldDescriptor("O", 205, 0, 255, 255, 0, false, null, 0);

        Assert.False(AdoFieldValues.TryActualSizeOf(arr2d, varBinDesc, isClientCursor: true, out _, out Failure? sizeRefusal1));
        Assert.StartsWith("NotModelled.AdoFieldBinaryRank:", sizeRefusal1!.Description);
        Assert.False(AdoFieldValues.TryActualSizeOf(arr2d, longBinDesc, isClientCursor: false, out _, out Failure? sizeRefusal2));
        Assert.StartsWith("NotModelled.AdoFieldBinaryRank:", sizeRefusal2!.Description);

        InvalidOperationException sizeEx = Assert.Throws<InvalidOperationException>(() => AdoFieldValues.ActualSizeOf(arr2d, varBinDesc, isClientCursor: true));
        Assert.StartsWith("NotModelled.AdoFieldBinaryRank:", sizeEx.Message);

        // Positive control: 1D byte SAFEARRAY still clones and reports exact ActualSize.
        nint psa1d = SafeArrays.Create(VarType.UI1, (0, 4));
        new ReadOnlySpan<byte>([10, 20, 30, 40]).CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa1d, 0), 4));
        using OwnedVariant arr1d = OwnedVariant.TakeArray(psa1d, VarType.UI1);

        using OwnedVariant cloned = AdoFieldValues.Clone(arr1d);
        Assert.Equal(VarType.Array | VarType.UI1, cloned.Type);
        Assert.Equal(4, AdoFieldValues.ActualSizeOf(cloned, varBinDesc, isClientCursor: true));
        Assert.Equal(4, AdoFieldValues.ActualSizeOf(cloned, longBinDesc, isClientCursor: false));
    }
}
