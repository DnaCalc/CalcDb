using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Evidence;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 29 COM DAO/ADO behavioral parity tests covering:
/// <list type="bullet">
/// <item><c>r-cursor-1b/edit-pending-ops</c> (#661-#698): <c>AddNew</c> + <c>Move(0)</c> discards buffer, sets <c>EditMode = 0</c>, returns <c>VT_NULL</c> on <c>Field.Value</c> until next move/edit, while <c>Edit</c> + <c>Move(0)</c> and <c>AddNew</c> + <c>MoveNext</c> read stored row values.</item>
/// <item><c>r-def-cursor-dao/prov-join-field-change</c> (#22-#24) &amp; <c>prov-inconsistent-referential-integrity</c> (#11-#13, #55-#57, #70-#73): consistent join <c>Update</c> with unmatched FK fails <c>3101</c> (<c>0x800A0C1D</c>), while <c>dbInconsistent</c> (16) <c>Edit</c> + <c>Update</c> keeps <c>3201</c>.</item>
/// <item><c>r-dao-1b/property-append-all-types</c> (#137, #159) &amp; <c>r-cat-1/create-accdb-properties</c> (#98) &amp; <c>r-cat-1/properties</c> (#6[27].2): <c>dbGUID</c> (15) user properties accept GUID BSTRs, read back as <c>"{guid {...}}"</c>, and refuse <c>VT_ARRAY|VT_UI1</c> with <c>3421</c>; <c>dbDecimal</c> (20) encodes 16-byte <c>tagDEC</c> and reads back <c>VT_DECIMAL 0</c>.</item>
/// <item><c>r-fix-wire-ado/create-fdec-dao-put</c> (#134, #137[6].1, #142, #156[1].2, #173[1].2): <c>DECIMAL(18,4)</c> and <c>DECIMAL(28,0)</c> <c>Field.Size</c> returns <c>16</c> on both <c>TableDef</c> and <c>SelectRecordset</c> fields (while <c>Decimal(38)</c> stays <c>20</c>).</item>
/// <item>Exclusive-session Catalog/SchemaWriter guards: shared-session <c>QueryDef.Name</c>, <c>Field3.DefaultValue</c>, and <c>Field3.Required</c> succeed; exclusive-session <c>TableDef.Name</c> (<c>r-q-fmt-sort/rename-variants-accdb</c>) and <c>Field.DefaultValue</c> (<c>r-cursor-1/create-edit</c>) remain cleanly refused.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave29ComDaoAdoBehTests : IDisposable
{
    private const string Cursor1bMainAccdb = "47f8fa36bfcd0df6185061dc39e47fd46cdac20f372942f9a8ff3a177a8bfbf6";
    private const string DefCursorDaoMainAccdb = "e6c0d23cc00a646991cc7c6cabd74305f2bc15ce8267745527e686ac13dd8dc0";
    private const string Cat1PropertiesAccdb = "5c245d5304016b35aba3d8b3bc5e3eb7876668656b2b9e3fba3b769c76e90186";
    private const string Cat1EmptyAccdb = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Dao1bRichAccdb = "3b512c8f10e3ab22e434d9d6e69435bf231a310044b20cdb1c03069c1be34e95";
    private const string Cat1bBaseAccdb = "c875186a30d15756bfd03332da860ad60a9f6e14c470d0cf585e5617d8ae08a3";
    private const string Cat1CatalogAccdb = "539d0ab1aae940f21988c78da32ac02cd7d07c2c8c4a79814157ea2d443b203c";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA02_9000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD02_9000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _adoConnections = [];
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly List<nint> _held = [];
    private DBEngineObject? _eng;

    public void Dispose()
    {
        for (int i = _databases.Count - 1; i >= 0; i--)
        {
            if (!_databases[i].Closed)
            {
                _ = Method(_databases[i], "Close");
            }
        }
        for (int i = _adoConnections.Count - 1; i >= 0; i--)
        {
            _ = Method(_adoConnections[i], "Close");
        }
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        foreach (nint ptr in _held)
        {
            Marshal.Release(ptr);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if (v->Vt == (ushort)VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free(v);
        }
        foreach (string path in _files)
        {
            try { if (File.Exists(path)) { File.Delete(path); } } catch { }
        }
    }

    [Fact]
    public void AddNew_followed_by_MoveZero_reads_Null_then_clears_on_MoveNext_and_Edit_MoveZero_reads_stored()
    {
        // Replays r-cursor-1b/edit-pending-ops (#177-#184 Edit+Move(0), #661-#698 AddNew+Move(0) -> VT_NULL, MoveNext -> stored).
        DatabaseObject db = OpenDao(Cursor1bMainAccdb, readOnly: false);
        RecordsetObject rs = Recover<RecordsetObject>(Ok(Method(db, "OpenRecordset", "F", 2)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Item(flds, "ID");
        DispatchObject fN = Item(flds, "N");

        Assert.Equal(1, Int32Value(Ok(Get(fId, "Value"))));
        Assert.Equal(10, Int32Value(Ok(Get(fN, "Value"))));

        // Control: Edit + assign + Move(0) discards edit and reads stored value (10), not Null.
        Ok(Method(rs, "Edit"));
        Ok(Put(fN, "Value", 777));
        Ok(Method(rs, "Move", 0));
        Assert.Equal((short)0, Int16Value(Ok(Get(rs, "EditMode"))));
        Assert.Equal(10, Int32Value(Ok(Get(fN, "Value"))));

        // AddNew + assign + Move(0) -> EditMode=0, Field.Value=VT_NULL, CancelUpdate=3020.
        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 20));
        Ok(Put(fN, "Value", 999));
        Ok(Method(rs, "Move", 0));
        Assert.Equal((short)0, Int16Value(Ok(Get(rs, "EditMode"))));
        Assert.False(BoolValue(Ok(Get(rs, "BOF"))));
        Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
        Assert.Equal(VarType.Null, ResultVarType(Ok(Get(fId, "Value"))));
        Assert.Equal(VarType.Null, ResultVarType(Ok(Get(fN, "Value"))));
        AssertDaoError(Method(rs, "CancelUpdate"), 3020, "DAO.Recordset", errorInfo: false);

        // Next MoveNext clears the post-AddNew-Move(0) Null state and reads row 1 (ID=2, N=20).
        Ok(Method(rs, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(fId, "Value"))));
        Assert.Equal(20, Int32Value(Ok(Get(fN, "Value"))));

        // AddNew + MoveNext directly (no Move(0)) also reads row 2 (ID=3, N=30).
        Ok(Method(rs, "AddNew"));
        Ok(Put(fId, "Value", 21));
        Ok(Put(fN, "Value", 888));
        Ok(Method(rs, "MoveNext"));
        Assert.Equal((short)0, Int16Value(Ok(Get(rs, "EditMode"))));
        Assert.Equal(3, Int32Value(Ok(Get(fId, "Value"))));
        Assert.Equal(30, Int32Value(Ok(Get(fN, "Value"))));

        Ok(Method(rs, "Close"));
    }

    [Fact]
    public void Consistent_join_Update_with_unmatched_foreign_key_fails_3101_while_inconsistent_keeps_3201()
    {
        // Replays r-def-cursor-dao/prov-join-field-change (#22-#24) and prov-inconsistent-referential-integrity (#11-#13, #55-#57, #70-#73).
        DatabaseObject db = OpenDao(DefCursorDaoMainAccdb, readOnly: false);
        const string sql = "SELECT PA.ID AS PAID, PA.V, CH.ID AS CHID, CH.PID, CH.W FROM PA INNER JOIN CH ON PA.ID = CH.PID ORDER BY CH.ID";

        // 1. Consistent join (Options omitted = 0): Edit CH.PID = 99 -> Update fails 3101 (0x800A0C1D).
        SelectRecordsetObject rsCons = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, 2)));
        DispatchObject pidCons = Item(Recover<DispatchObject>(Ok(Get(rsCons, "Fields"))), "PID");
        Ok(Method(rsCons, "Edit"));
        Ok(Put(pidCons, "Value", 99));
        Failure consFail = Fail(Method(rsCons, "Update"));
        Assert.Equal(FailureKind.Dao, consFail.Kind);
        Assert.Equal(3101, consFail.Number);
        Assert.Equal(unchecked((int)0x800A0C1D), consFail.Scode);
        Assert.Equal("DAO.Recordset", consFail.Source);
        Assert.Equal("The Microsoft Access database engine cannot find a record in the table 'PA' with key matching field(s) 'PID'.", consFail.Description);
        Assert.False(consFail.PublishesErrorInfo);
        Assert.Equal((short)1, Int16Value(Ok(Get(rsCons, "EditMode"))));
        Ok(Method(rsCons, "CancelUpdate"));
        Ok(Method(rsCons, "Close"));

        // 2. Explicit dbConsistent (32): AddNew CH with valid PK and unmatched FK CH.PID = 99 -> Update fails 3101 (0x800A0C1D).
        SelectRecordsetObject rsConsAdd = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, 2, 32)));
        DispatchObject fldsAdd = Recover<DispatchObject>(Ok(Get(rsConsAdd, "Fields")));
        Ok(Method(rsConsAdd, "AddNew"));
        Ok(Put(Item(fldsAdd, "CHID"), "Value", 99));
        Ok(Put(Item(fldsAdd, "PID"), "Value", 99));
        Ok(Put(Item(fldsAdd, "W"), "Value", "orphan"));
        AssertDaoError(
            Method(rsConsAdd, "Update"),
            3101,
            "DAO.Recordset",
            errorInfo: false,
            "The Microsoft Access database engine cannot find a record in the table 'PA' with key matching field(s) 'PID'.");
        Ok(Method(rsConsAdd, "CancelUpdate"));

        // 2b. Explicit dbConsistent (32) Call 70..73: AddNew omitting CH.ID (Null PK) with unmatched CH.PID = 99 -> Update still fails 3101 (before 3058).
        Ok(Method(rsConsAdd, "AddNew"));
        Ok(Put(Item(fldsAdd, "PID"), "Value", 99));
        Ok(Put(Item(fldsAdd, "W"), "Value", "orphan"));
        AssertDaoError(
            Method(rsConsAdd, "Update"),
            3101,
            "DAO.Recordset",
            errorInfo: false,
            "The Microsoft Access database engine cannot find a record in the table 'PA' with key matching field(s) 'PID'.");
        Ok(Method(rsConsAdd, "CancelUpdate"));
        Ok(Method(rsConsAdd, "Close"));

        // 3. dbInconsistent (16): Edit CH.PID = 99 -> Update fails 3201 (0x800A0C81); Call 26..29 AddNew omitting CH.ID with CH.PID = 99 -> Update fails 3058.
        SelectRecordsetObject rsInc = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, 2, 16)));
        DispatchObject fldsInc = Recover<DispatchObject>(Ok(Get(rsInc, "Fields")));
        DispatchObject pidInc = Item(fldsInc, "PID");
        Ok(Method(rsInc, "Edit"));
        Ok(Put(pidInc, "Value", 99));
        AssertDaoError(Method(rsInc, "Update"), 3201, "DAO.Recordset", errorInfo: false);
        Ok(Method(rsInc, "CancelUpdate"));
        Ok(Method(rsInc, "AddNew"));
        Ok(Put(pidInc, "Value", 99));
        Ok(Put(Item(fldsInc, "W"), "Value", "orphan"));
        AssertDaoError(Method(rsInc, "Update"), 3058, "DAO.Recordset", errorInfo: false);
        Ok(Method(rsInc, "CancelUpdate"));
        Ok(Method(rsInc, "Close"));
    }

    [Fact]
    public void Guid_user_property_reads_formatted_bstr_accepts_guid_bstr_and_refuses_byte_array_3421()
    {
        // 1. r-cat-1/properties #6[27].0-.3: persisted PGuidType (Type=15) reads "{guid {00112233-4455-6677-8899-AABBCCDDEEFF}}".
        DatabaseObject dbProps = OpenDao(Cat1PropertiesAccdb, readOnly: true);
        DispatchObject pColl = Recover<DispatchObject>(Ok(Get(dbProps, "Properties")));
        DispatchObject pGuid = Item(pColl, "PGuidType");
        Assert.Equal((short)15, Int16Value(Ok(Get(pGuid, "Type"))));
        Assert.Equal("{guid {00112233-4455-6677-8899-AABBCCDDEEFF}}", TextValue(Ok(Get(pGuid, "Value"))));
        Assert.False(BoolValue(Ok(Get(pGuid, "Inherited"))));

        // 2. r-cat-1/create-accdb-properties #98-#100: CreateProperty("PGuidType", 15, "{...}") + Append + reopen round-trip.
        string createdPath = CopyFixture(Cat1EmptyAccdb, ".accdb");
        DatabaseObject dbCreate = OpenDaoPath(createdPath, readOnly: false);
        DispatchObject createProps = Recover<DispatchObject>(Ok(Get(dbCreate, "Properties")));
        DispatchObject draftGuid = Recover<DispatchObject>(Ok(Method(dbCreate, "CreateProperty", "PGuidType", 15, "{00112233-4455-6677-8899-aabbccddeeff}")));
        Assert.Equal("{guid {00112233-4455-6677-8899-AABBCCDDEEFF}}", TextValue(Ok(Get(draftGuid, "Value"))));
        Ok(Method(createProps, "Append", draftGuid));
        Ok(Method(dbCreate, "Close"));

        DatabaseObject dbReopen = OpenDaoPath(createdPath, readOnly: true);
        DispatchObject reopenedGuid = Item(Recover<DispatchObject>(Ok(Get(dbReopen, "Properties"))), "PGuidType");
        Assert.Equal((short)15, Int16Value(Ok(Get(reopenedGuid, "Type"))));
        Assert.Equal("{guid {00112233-4455-6677-8899-AABBCCDDEEFF}}", TextValue(Ok(Get(reopenedGuid, "Value"))));
        Ok(Method(dbReopen, "Close"));

        // 3. r-dao-1b/property-append-all-types #137: CreateProperty("AP_guid", 15, VT_ARRAY|VT_UI1) fails 3421 (0x800A0D5D) from DAO.Property.
        DatabaseObject dbRich = OpenDao(Dao1bRichAccdb, readOnly: false);
        byte[] rawGuidBytes = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0x00];
        Failure guidBytesFail = Fail(Method(dbRich, "CreateProperty", "AP_guid", 15, rawGuidBytes));
        Assert.Equal(FailureKind.Dao, guidBytesFail.Kind);
        Assert.Equal(3421, guidBytesFail.Number);
        Assert.Equal(unchecked((int)0x800A0D5D), guidBytesFail.Scode);
        Assert.Equal("DAO.Property", guidBytesFail.Source);
        Assert.False(guidBytesFail.PublishesErrorInfo);

        // 4. r-dao-1b/property-append-all-types #159..169: dbDecimal (20) user property encodes tagDEC and reads VT_DECIMAL 0.
        DispatchObject apDecimal = Recover<DispatchObject>(Ok(Method(dbRich, "CreateProperty", "AP_decimal", 20, 1.25)));
        Assert.Equal((short)20, Int16Value(Ok(Get(apDecimal, "Type"))));
        CallResult decValBefore = Ok(Get(apDecimal, "Value"));
        NativeVariant* decPtrBefore = decValBefore.Value!.Pointer;
        Assert.Equal((ushort)VarType.Decimal, decPtrBefore->Vt);
        Assert.Equal(0, decPtrBefore->Reserved1);
        Assert.Equal(0, decPtrBefore->Reserved2);
        Assert.Equal(0, decPtrBefore->Reserved3);
        Assert.Equal(0L, decPtrBefore->Int64);
        decValBefore.ReleaseUntaken();
        DispatchObject richProps = Recover<DispatchObject>(Ok(Get(dbRich, "Properties")));
        Ok(Method(richProps, "Append", apDecimal));
        Assert.Equal((short)20, Int16Value(Ok(Get(Item(richProps, "AP_decimal"), "Type"))));
    }

    [Fact]
    public void Decimal_precision_18_and_28_Size_returns_16_across_TableDef_and_SelectRecordset_fields()
    {
        // Replays r-fix-wire-ado/create-fdec-dao-put (#16, #132-#145, #156[1].2, #173[1].2):
        // DECIMAL(18,4) and DECIMAL(28,0) report Size=16 on TableDef Field, Properties("Size"), and SelectRecordset Field.
        string path = CopyFixture(Cat1EmptyAccdb, ".accdb");
        AdoConnectionObject cn = OpenAdoPath(path);
        Ok(Method(cn, "Execute", "CREATE TABLE WD (ID INTEGER CONSTRAINT PK_WD PRIMARY KEY, FDecS DECIMAL(18,4), FDecI DECIMAL(28,0))", null, 129));
        Ok(Method(cn, "Close"));

        DatabaseObject db = OpenDaoPath(path, readOnly: true);
        DispatchObject td = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "WD");
        DispatchObject tdf = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        DispatchObject dfS = Item(tdf, "FDecS");
        Assert.Equal((short)20, Int16Value(Ok(Get(dfS, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(dfS, "Size"))));
        Assert.Equal(16, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(dfS, "Properties"))), "Size"), "Value"))));
        DispatchObject dfI = Item(tdf, "FDecI");
        Assert.Equal((short)20, Int16Value(Ok(Get(dfI, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(dfI, "Size"))));

        SelectRecordsetObject sFDecS = Recover<SelectRecordsetObject>(Ok(Method(
            db, "OpenRecordset", "SELECT ID, FDecS FROM WD WHERE ID BETWEEN 1300 AND 1309 ORDER BY ID", 4)));
        DispatchObject sFDecSf = Recover<DispatchObject>(Ok(Get(sFDecS, "Fields")));
        Assert.Equal((short)2, Int16Value(Ok(Get(sFDecSf, "Count"))));
        DispatchObject sFDecSd = Item(sFDecSf, 1);
        Assert.Equal("FDecS", TextValue(Ok(Get(sFDecSd, "Name"))));
        Assert.Equal((short)20, Int16Value(Ok(Get(sFDecSd, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(sFDecSd, "Size"))));
        Assert.Equal(1, Int32Value(Ok(Get(sFDecSd, "Attributes"))));
        Ok(Method(sFDecS, "Close"));

        SelectRecordsetObject sFDecI = Recover<SelectRecordsetObject>(Ok(Method(
            db, "OpenRecordset", "SELECT ID, FDecI FROM WD WHERE ID BETWEEN 1310 AND 1319 ORDER BY ID", 4)));
        DispatchObject sFDecId = Item(Recover<DispatchObject>(Ok(Get(sFDecI, "Fields"))), 1);
        Assert.Equal((short)20, Int16Value(Ok(Get(sFDecId, "Type"))));
        Assert.Equal(16, Int32Value(Ok(Get(sFDecId, "Size"))));
        Ok(Method(sFDecI, "Close"));
    }

    [Fact]
    public void Unowned_Catalog_SchemaWriter_stops_remain_refused_cleanly()
    {
        // Shared-session QueryDef.Name, Field3.DefaultValue, and Field3.Required are wired in Wave 32;
        // exclusive-session TableDef.Name is enabled per r-q58-ready-gate/dao-delete-rel-and-tdef-in-txn-accdb;
        // exclusive-session Field3.DefaultValue (r-cursor-1/create-edit #12) still refuses cleanly in CalcDb.Catalog.
        DatabaseObject dbB = OpenDao(Cat1bBaseAccdb, readOnly: false);
        DispatchObject qd = Recover<DispatchObject>(Ok(Method(dbB, "CreateQueryDef", "QOpen", "SELECT * FROM T")));
        Ok(Put(qd, "Name", "QOpenRenamed"));
        Assert.Equal("QOpenRenamed", TextValue(Ok(Get(qd, "Name"))));
        DispatchObject td = Item(Recover<DispatchObject>(Ok(Get(dbB, "TableDefs"))), "T");
        DispatchObject fA = Item(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "A");
        Ok(Put(fA, "DefaultValue", "abc"));
        Assert.Equal("abc", TextValue(Ok(Get(fA, "DefaultValue"))));

        DispatchObject fB = Item(Recover<DispatchObject>(Ok(Get(td, "Fields"))), "B");
        Ok(Put(fB, "Required", true));
        Assert.True(BoolValue(Ok(Get(fB, "Required"))));

        string exclPath = Path.Combine(Path.GetTempPath(), $"calcdb-w32-excl-{Guid.NewGuid():N}.accdb");
        _files.Add(exclPath);
        DBEngineObject eng = OpenEngine();
        DatabaseObject dbExcl = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", exclPath, ";LANGID=0x0409;CP=1252;COUNTRY=0;")));
        _databases.Add(dbExcl);
        Ok(Method(dbExcl, "Execute", "CREATE TABLE ET (ID LONG CONSTRAINT PK_ET PRIMARY KEY, A TEXT(10))"));
        DispatchObject etd = Item(Recover<DispatchObject>(Ok(Get(dbExcl, "TableDefs"))), "ET");
        Ok(Put(etd, "Name", "ETRenamed"));
        Assert.Equal("ETRenamed", TextValue(Ok(Get(etd, "Name"))));
        DispatchObject efA = Item(Recover<DispatchObject>(Ok(Get(etd, "Fields"))), "A");
        Ok(Put(efA, "DefaultValue", "abc"));
        Assert.Equal("abc", TextValue(Ok(Get(efA, "DefaultValue"))));
        Failure reqFail = Fail(Put(efA, "Required", true));
        Assert.Equal(FailureKind.NotImplemented, reqFail.Kind);
        Assert.Contains("Field.Required", reqFail.Description, StringComparison.Ordinal);
    }

    private DBEngineObject OpenEngine()
    {
        if (_eng is not null)
        {
            return _eng;
        }
        nint ptr;
        Assert.Equal(HResults.S_OK, DBEngineObject.Create(_daoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        _eng = ComObject.Recover<DBEngineObject>(ptr);
        return _eng;
    }

    private DatabaseObject OpenDao(string sha256, bool readOnly) =>
        OpenDaoPath(CopyFixture(sha256, ".accdb"), readOnly);

    private DatabaseObject OpenDaoPath(string path, bool readOnly)
    {
        Ok(DatabaseObject.Open(OpenEngine().Engine.DefaultWorkspace, path, exclusive: false, readOnly: readOnly, out DatabaseObject? db));
        Assert.NotNull(db);
        _databases.Add(db!);
        return db!;
    }

    private AdoConnectionObject OpenAdoPath(string path)
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        Ok(Method(cn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};"));
        _adoConnections.Add(cn);
        return cn;
    }

    private string CopyFixture(string sha256, string extension)
    {
        string path = TempPath(extension);
        File.WriteAllBytes(path, ArtifactStore.ForRepository(RepoRoot()).ReadAll(sha256));
        return path;
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w29-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
        return path;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("CalcDb.slnx not found");
    }

    private DispatchObject Item(DispatchObject coll, object key) =>
        Recover<DispatchObject>(Ok(Get(coll, "Item", key)));

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, object? value) =>
        Call(target, member, InvokeKind.PropertyPut, value);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            cells[i] = Arg(args[i]);
        }
        return target.Run(decl, cells);
    }

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case bool b:
                cell->Vt = (ushort)VarType.Bool;
                cell->Int64 = b ? -1 : 0;
                break;
            case int i:
                cell->Vt = (ushort)VarType.I4;
                cell->Int64 = i;
                break;
            case double d:
                cell->Vt = (ushort)VarType.R8;
                cell->Double = d;
                break;
            case string str:
                cell->Vt = (ushort)VarType.Bstr;
                cell->Pointer = Marshal.StringToBSTR(str);
                break;
            case byte[] bytes:
                nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
                if (bytes.Length > 0)
                {
                    bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
                }
                OwnedVariant ov = OwnedVariant.TakeArray(psa, VarType.UI1);
                _ownedVariants.Add(ov);
                *cell = *ov.Pointer;
                break;
            case ComObject obj:
                nint disp;
                Assert.Equal(HResults.S_OK, obj.QueryInterface(ComIids.IDispatch, &disp));
                _held.Add(disp);
                cell->Vt = (ushort)VarType.Dispatch;
                cell->Pointer = disp;
                break;
            default:
                throw new NotSupportedException(value.GetType().FullName);
        }
        return (nint)cell;
    }

    private static CallResult Ok(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        return result;
    }

    private static Failure Fail(CallResult result)
    {
        Assert.NotNull(result.Failure);
        return result.Failure!;
    }

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return val;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }

    private static VarType ResultVarType(CallResult result) =>
        (VarType)(result.HasScalar ? result.Scalar.Vt : result.Value!.Pointer->Vt);

    private static void AssertNotModelled(CallResult result, string expectedName)
    {
        Assert.NotNull(result.Failure);
        Assert.Equal(FailureKind.NotModelled, result.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", result.Failure.Description);
    }

    private static void AssertDaoError(CallResult result, int number, string expectedSource, bool errorInfo, string? expectedDescription = null)
    {
        Assert.NotNull(result.Failure);
        Assert.True(result.Failure!.Kind == FailureKind.Dao, $"Expected Dao {number}, got {result.Failure.Kind}: {result.Failure.Description}");
        Assert.Equal(number, result.Failure.Number);
        Assert.Equal(expectedSource, result.Failure.Source);
        Assert.Equal(errorInfo, result.Failure.PublishesErrorInfo);
        if (expectedDescription is not null)
        {
            Assert.Equal(expectedDescription, result.Failure.Description);
        }
    }
}
