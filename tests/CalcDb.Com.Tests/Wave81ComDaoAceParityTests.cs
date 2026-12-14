using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 81 Track 2 COM/DAO ACE 16 parity tests:
/// <list type="bullet">
/// <item><c>SELECT @@IDENTITY AS &lt;alias&gt; FROM &lt;table&gt;</c>
/// (<c>r-def-expr-sql/expr-nonjet-function-names</c> #546).</item>
/// <item>Odd-byte <c>VT_BSTR</c> assigned to DAO <c>Text</c> (<c>0x800A0FCB</c>) vs <c>Memo</c> (<c>0x800A0E76</c>)
/// <c>Field.Value</c> (<c>r-def-expr-sql/create-main</c> #122/#123/#127/#128,
/// <c>r-def-expr-sql/create-mdb</c> #122/#123/#127/#128, <c>r-wire/put-tags-text</c> #70,
/// <c>r-wire/put-tags-memo</c> #70).</item>
/// <item>Linked-table <c>TableDef.Connect</c> preserving the session's verbatim relative string across
/// <c>TableDef</c> release/re-fetch while persisting the full path on reopen/compact
/// (<c>r-def-cat-txn/link-accdb-host-mdb-source</c> #15, <c>r-def-cat-txn/link-keyless-source-updatable</c> #15/#51,
/// <c>r-def-cat-txn/rb-compact-linked-database</c> #18/#35).</item>
/// <item><c>r-err-1b</c> DAO COM error parity: <c>arg-execute-options-99999</c> (#7/#15, 3001),
/// <c>asg-integer-from-text</c> (#11/#20, 3421), and <c>lock-native-sharenone-open</c> (#7/#12/#17, 3045;
/// <c>r-lock-1-2/{accdb,mdb}-native-rw-share0-then-dao-*</c> #3).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave81ComDaoAceParityTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;
    private const int DbFailOnError = 128;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w81-com-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<OwnedVariant> _ownedVariants = [];
    private readonly List<nint> _held = [];
    private readonly Dictionary<ComObject, nint> _ptrs = new(ReferenceEqualityComparer.Instance);
    private readonly EngineState _engine = new(new HostBinding(0xDA0_0810, Standalone: true, 0, 0, 0, 0, 0));

    public void Dispose()
    {
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (OwnedVariant ov in _ownedVariants)
        {
            ov.Dispose();
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr && v->Pointer != 0)
            {
                Marshal.FreeBSTR(v->Pointer);
            }
            NativeMemory.Free((void*)cell);
        }
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private DBEngineObject CreateEngine()
    {
        nint engine;
        Assert.Equal(0, DBEngineObject.Create(_engine.Binding, 0, NativeRoute.IidIDispatch, &engine));
        _held.Add(engine);
        return ComObject.Recover<DBEngineObject>(engine);
    }

    private nint Arg(object? value)
    {
        var v = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        switch (value)
        {
            case int i:
                v->Vt = (ushort)VarType.I4;
                v->Int64 = (uint)i;
                break;
            case bool b:
                v->Vt = (ushort)VarType.Bool;
                v->Int64 = b ? 0xFFFF : 0;
                break;
            case string text:
                v->Vt = (ushort)VarType.Bstr;
                v->Pointer = Marshal.StringToBSTR(text);
                break;
            case DispatchObject obj:
                nint ptr = _ptrs[obj];
                Marshal.AddRef(ptr);
                _held.Add(ptr);
                v->Vt = (ushort)VarType.Dispatch;
                v->Pointer = ptr;
                break;
        }
        _cells.Add((nint)v);
        return (nint)v;
    }

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyGet), [.. args.Select(Arg)]);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.PropertyPut), [.. args.Select(Arg)]);

    private CallResult PutRawBstr(DispatchObject target, string member, byte[] rawBytes)
    {
        OwnedVariant ov = OwnedVariant.FromBstrBytes(rawBytes);
        _ownedVariants.Add(ov);
        return target.Run(target.Declaration.Member(member, InvokeKind.PropertyPut), [(nint)ov.Pointer]);
    }

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        target.Run(target.Declaration.Member(member, InvokeKind.Method), [.. args.Select(Arg)]);

    private T As<T>(CallResult r) where T : ComObject
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint ptr = r.OwnsScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        Assert.NotEqual(0, ptr);
        if (!r.OwnsScalar)
        {
            Marshal.AddRef(ptr);
            r.Value!.Dispose();
        }
        _held.Add(ptr);
        T obj = ComObject.Recover<T>(ptr);
        _ptrs[obj] = ptr;
        return obj;
    }

    private static string TextOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        nint bstr = r.HasScalar ? r.Scalar.Pointer : r.Value!.Pointer->Pointer;
        string s = new(Bstrs.Chars(bstr));
        r.ReleaseUntaken();
        r.Value?.Dispose();
        return s;
    }

    private static int IntOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        int value = (VarType)r.Scalar.Vt == VarType.I2 ? (short)r.Scalar.Int64 : (int)r.Scalar.Int64;
        r.ReleaseUntaken();
        return value;
    }

    private static bool BoolOf(CallResult r)
    {
        Assert.True(r.Failure is null, r.Failure?.Description);
        Assert.Equal(VarType.Bool, (VarType)r.Scalar.Vt);
        bool value = (short)r.Scalar.Int64 != 0;
        r.ReleaseUntaken();
        return value;
    }

    private static void AssertNotModelled(CallResult r, string expectedName)
    {
        Assert.NotNull(r.Failure);
        Assert.Equal(FailureKind.NotModelled, r.Failure!.Kind);
        Assert.StartsWith(expectedName + ":", r.Failure.Description);
    }

    private void AssertFirstEngineError(
        DBEngineObject engine,
        int expectedNumber,
        string expectedSource,
        string expectedDescription,
        string expectedHelpFile,
        int expectedHelpContext)
    {
        ErrorsObject errs = As<ErrorsObject>(Get(engine, "Errors"));
        Assert.Equal(1, IntOf(Get(errs, "Count")));
        ErrorObject err = As<ErrorObject>(Get(errs, "Item", 0));
        Assert.Equal(expectedNumber, IntOf(Get(err, "Number")));
        Assert.Equal(expectedSource, TextOf(Get(err, "Source")));
        Assert.Equal(expectedDescription, TextOf(Get(err, "Description")));
        Assert.Equal(expectedHelpFile, TextOf(Get(err, "HelpFile")));
        Assert.Equal(expectedHelpContext, IntOf(Get(err, "HelpContext")));
    }

    [Fact]
    public void Dao_SelectIdentity_From_SingleRowTable_Matches_Oracle_And_Refuses_Unrecorded_Neighbors()
    {
        // r-def-expr-sql/expr-nonjet-function-names (d5108985ae.a1) call 546: SELECT @@IDENTITY AS v FROM One
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "identity-from.accdb");
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(db, "Execute", "CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO One (ID) VALUES (1)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE TABLE EmptyT (ID LONG CONSTRAINT PK_EmptyT PRIMARY KEY)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE TABLE Two (ID LONG CONSTRAINT PK_Two PRIMARY KEY)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Two (ID) VALUES (1)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Two (ID) VALUES (2)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "CREATE TABLE Au (ID COUNTER CONSTRAINT PK_Au PRIMARY KEY, V TEXT(10))", DbFailOnError).Failure);

        // Before any AutoNumber insert: 1 row, field "v", Type 4 (dbLong), Value 0.
        IdentityRecordsetObject rs0 = As<IdentityRecordsetObject>(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS v FROM One", 4));
        Assert.False(BoolOf(Get(rs0, "EOF")));
        IdentityFieldsObject flds0 = As<IdentityFieldsObject>(Get(rs0, "Fields"));
        Assert.Equal(1, IntOf(Get(flds0, "Count")));
        IdentityFieldObject fld0 = As<IdentityFieldObject>(Get(flds0, "Item", 0));
        Assert.Equal("v", TextOf(Get(fld0, "Name")));
        Assert.Equal(4, IntOf(Get(fld0, "Type")));
        Assert.Equal(0, IntOf(Get(fld0, "Value")));
        Assert.Null(Method(rs0, "MoveNext").Failure);
        Assert.True(BoolOf(Get(rs0, "EOF")));
        Assert.Null(Method(rs0, "Close").Failure);

        // After an AutoNumber insert: reflects LastIdentity (1).
        Assert.Null(Method(db, "Execute", "INSERT INTO Au (V) VALUES ('a')", DbFailOnError).Failure);
        IdentityRecordsetObject rs1 = As<IdentityRecordsetObject>(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS v FROM One;", 4));
        IdentityFieldsObject flds1 = As<IdentityFieldsObject>(Get(rs1, "Fields"));
        IdentityFieldObject fld1 = As<IdentityFieldObject>(Get(flds1, "Item", "v"));
        Assert.Equal(1, IntOf(Get(fld1, "Value")));
        Assert.Null(Method(rs1, "Close").Failure);

        // Unrecorded neighbors refuse cleanly by name.
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS v FROM EmptyT", 4), "NotModelled.IdentityFromRowCount");
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS v FROM Two", 4), "NotModelled.IdentityFromRowCount");
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS v FROM NoSuchTable", 4), "NotModelled.IdentityFromSource");
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY FROM One", 4), "NotModelled.ParameterMarker");
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS [v] FROM One", 4), "NotModelled.ParameterMarker");
        AssertNotModelled(Method(db, "OpenRecordset", "SELECT @@IDENTITY AS v FROM One", 2), "NotModelled.IdentityRecordsetType");

        Assert.Null(Method(db, "Close").Failure);
    }

    [Theory]
    [InlineData("odd-bstr-accdb.accdb", DbVersion120)]
    [InlineData("odd-bstr-mdb.mdb", DbVersion40)]
    public void Dao_Field_Value_OddByteBstr_On_Text_And_Memo_Matches_Oracle(string fileName, int dbVersion)
    {
        // r-def-expr-sql/create-main (e7178cf25c.a1) & create-mdb (a43fed511f.a1) calls 122, 123, 127, 128;
        // r-wire/put-tags-text (662c462ba7.a1) & put-tags-memo (dfd771dd2c.a1) call 70.
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, fileName);
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, dbVersion));
        Assert.Null(Method(db, "Execute", "CREATE TABLE Tx (ID LONG CONSTRAINT PK_Tx PRIMARY KEY, T TEXT(255), M MEMO)", DbFailOnError).Failure);

        RecordsetObject rs = As<RecordsetObject>(Method(db, "OpenRecordset", "Tx", 1));
        FieldsObject fields = As<FieldsObject>(Get(rs, "Fields"));
        FieldObject fId = As<FieldObject>(Get(fields, "Item", "ID"));
        FieldObject fText = As<FieldObject>(Get(fields, "Item", "T"));
        FieldObject fMemo = As<FieldObject>(Get(fields, "Item", "M"));

        foreach ((int id, byte[] oddBytes) in new[] { (4, new byte[] { 0x41 }), (5, new byte[] { 0x41, 0x00, 0x42 }) })
        {
            Assert.Null(Method(rs, "AddNew").Failure);
            Assert.Null(Put(fId, "Value", id).Failure);

            // Text column: scode=0x800A0FCB (4043), source="DAO.Field", helpFile=null, helpContext=-1, IErrorInfo present.
            CallResult textPut = PutRawBstr(fText, "Value", oddBytes);
            Failure textFail = Assert.IsType<Failure>(textPut.Failure);
            Assert.Equal(FailureKind.Dao, textFail.Kind);
            Assert.Equal(unchecked((int)0x800A0FCB), textFail.Scode);
            Assert.Equal("DAO.Field", textFail.Source);
            Assert.Equal("Number of bytes of a UNICODE string is not even.", textFail.Description);
            Assert.Null(textFail.HelpFile);
            Assert.Equal(-1, textFail.HelpContext);
            Assert.True(textFail.PublishesErrorInfo);
            AssertFirstEngineError(engine, 4043, "DAO.Field", "Number of bytes of a UNICODE string is not even.", "", -1);

            // Verify EXCEPINFO and IErrorInfo channel exactness.
            ExcepInfo excep = default;
            Assert.Equal(HResults.DISP_E_EXCEPTION, ErrorPublication.ToExcepInfo(textFail, &excep));
            Assert.Equal(unchecked((int)0x800A0FCB), excep.Scode);
            Assert.Equal(0, excep.HelpFile);
            Assert.Equal(uint.MaxValue, excep.HelpContext);
            if (excep.Source != 0) Marshal.FreeBSTR(excep.Source);
            if (excep.Description != 0) Marshal.FreeBSTR(excep.Description);

            // Memo column: scode=0x800A0E76 (3702), source="DAO.Field", helpFile="jeterr40.chm", helpContext=5003702, IErrorInfo present.
            CallResult memoPut = PutRawBstr(fMemo, "Value", oddBytes);
            Failure memoFail = Assert.IsType<Failure>(memoPut.Failure);
            Assert.Equal(FailureKind.Dao, memoFail.Kind);
            Assert.Equal(unchecked((int)0x800A0E76), memoFail.Scode);
            Assert.Equal("DAO.Field", memoFail.Source);
            Assert.Equal("The width of a Unicode text column must be an even number of bytes.", memoFail.Description);
            Assert.Equal("jeterr40.chm", memoFail.HelpFile);
            Assert.Equal(5003702, memoFail.HelpContext);
            Assert.True(memoFail.PublishesErrorInfo);
            AssertFirstEngineError(engine, 3702, "DAO.Field", "The width of a Unicode text column must be an even number of bytes.", "jeterr40.chm", 5003702);

            // Update still succeeds with T left Null and M set to "" (create-main/create-mdb #124/#129, str-stored-length-and-codes ID=4,5, r-wire/put-tags-memo ID=16).
            Assert.Null(Method(rs, "Update").Failure);
        }

        // Even 2-byte unpaired surrogate BSTR succeeds on both Text and Memo (calls 132, 133).
        Assert.Null(Method(rs, "AddNew").Failure);
        Assert.Null(Put(fId, "Value", 6).Failure);
        Assert.Null(PutRawBstr(fText, "Value", new byte[] { 0x00, 0xD8 }).Failure);
        Assert.Null(PutRawBstr(fMemo, "Value", new byte[] { 0x00, 0xD8 }).Failure);
        Assert.Null(Method(rs, "Update").Failure);

        Assert.Null(Method(rs, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);
    }

    [Fact]
    public void Dao_LinkedTable_Connect_Preserves_SessionRelativeString_And_FullPathAfterCompact()
    {
        // r-def-cat-txn/link-accdb-host-mdb-source (5085d85b58.a1) #15,
        // r-def-cat-txn/link-keyless-source-updatable (8283670b75.a1) #15/#51,
        // r-def-cat-txn/rb-compact-linked-database (dd637da92d.a1) #18/#35.
        DBEngineObject engine = CreateEngine();
        string srcPath = Path.Combine(_dir, "lksrc.mdb");
        string hostPath = Path.Combine(_dir, "host.accdb");
        string compactedPath = Path.Combine(_dir, "host-compacted.accdb");

        DatabaseObject srcDb = As<DatabaseObject>(Method(engine, "CreateDatabase", srcPath, DbLangGeneral, DbVersion40));
        Assert.Null(Method(srcDb, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)", DbFailOnError).Failure);
        Assert.Null(Method(srcDb, "Execute", "INSERT INTO T (ID, V) VALUES (1, 10)", DbFailOnError).Failure);
        Assert.Null(Method(srcDb, "Close").Failure);

        string relativeSrc = Path.GetRelativePath(Environment.CurrentDirectory, srcPath);
        string relativeConnect = ";DATABASE=" + relativeSrc;
        string fullConnect = ";DATABASE=" + Path.GetFullPath(srcPath);

        DatabaseObject hostDb = As<DatabaseObject>(Method(engine, "CreateDatabase", hostPath, DbLangGeneral, DbVersion120));

        // CreateTableDef -> TableDefs.Append -> release draft (mirrors calls 4..11 in the records).
        CallResult draftRes = Method(hostDb, "CreateTableDef", "LK", 0, "T", relativeConnect);
        Assert.True(draftRes.Failure is null, draftRes.Failure?.Description);
        nint draftPtr = draftRes.OwnsScalar ? draftRes.Scalar.Pointer : draftRes.Value!.Pointer->Pointer;
        NewTableDefObject draft = ComObject.Recover<NewTableDefObject>(draftPtr);
        _ptrs[draft] = draftPtr;
        DefinitionCollection tds1 = As<DefinitionCollection>(Get(hostDb, "TableDefs"));
        Assert.Null(Method(tds1, "Append", draft).Failure);
        _ptrs.Remove(draft);
        if (draftRes.OwnsScalar)
        {
            Marshal.Release(draftPtr);
        }
        else
        {
            draftRes.Value!.Dispose();
        }

        // Re-fetch via TableDefs.Item("LK") after releasing the draft: session Connect stays relative.
        DefinitionCollection tds2 = As<DefinitionCollection>(Get(hostDb, "TableDefs"));
        TableDefObject ld1 = As<TableDefObject>(Get(tds2, "Item", "LK"));
        Assert.Equal("LK", TextOf(Get(ld1, "Name")));
        Assert.Equal(relativeConnect, TextOf(Get(ld1, "Connect")));
        Assert.Equal("T", TextOf(Get(ld1, "SourceTableName")));

        // After a failed DDL on linked table (3611), re-fetched Connect still stays relative.
        CallResult ddlFail = Method(hostDb, "Execute", "CREATE UNIQUE INDEX UX_T ON LK (ID)");
        Assert.Equal(3611, Assert.IsType<Failure>(ddlFail.Failure).Number);
        TableDefObject ld2 = As<TableDefObject>(Get(tds2, "Item", "LK"));
        Assert.Equal(relativeConnect, TextOf(Get(ld2, "Connect")));

        Assert.Null(Method(hostDb, "Close").Failure);

        // After Close + CompactDatabase + OpenDatabase, Connect reflects persisted full path (rb-compact-linked-database #35).
        Assert.Null(Method(engine, "CompactDatabase", hostPath, compactedPath, DbLangGeneral, DbVersion120).Failure);
        DatabaseObject reopened = As<DatabaseObject>(Method(engine, "OpenDatabase", compactedPath, false, true));
        DefinitionCollection tdsAfter = As<DefinitionCollection>(Get(reopened, "TableDefs"));
        TableDefObject ldAfter = As<TableDefObject>(Get(tdsAfter, "Item", "LK"));
        Assert.Equal(fullConnect, TextOf(Get(ldAfter, "Connect")));
        Assert.Null(Method(reopened, "Close").Failure);
    }

    [Fact]
    public void Dao_Execute_InvalidOptions_99999_Fails_3001_Without_IErrorInfo()
    {
        // r-err-1b/arg-execute-options-99999 (60e220179a.a1) calls 7, 11, 15.
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "exec-opts.accdb");
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(db, "Execute", "CREATE TABLE Q (ID LONG CONSTRAINT PK_Q PRIMARY KEY, V TEXT(20))", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO Q (ID, V) VALUES (1, 'a')", DbFailOnError).Failure);

        CallResult bad1 = Method(db, "Execute", "UPDATE Q SET V = V WHERE ID = 999", 99999);
        Failure fail1 = Assert.IsType<Failure>(bad1.Failure);
        Assert.Equal(FailureKind.Dao, fail1.Kind);
        Assert.Equal(unchecked((int)0x800A0BB9), fail1.Scode);
        Assert.Equal("DAO.Database", fail1.Source);
        Assert.Equal("Invalid argument.", fail1.Description);
        Assert.Equal("jeterr40.chm", fail1.HelpFile);
        Assert.Equal(5003001, fail1.HelpContext);
        Assert.False(fail1.PublishesErrorInfo);
        AssertFirstEngineError(engine, 3001, "DAO.Database", "Invalid argument.", "jeterr40.chm", 5003001);

        // Subsequent snapshot OpenRecordset preserves DBEngine.Errors (calls 11..13).
        SelectRecordsetObject snap = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT ID, V FROM Q ORDER BY ID", 4));
        AssertFirstEngineError(engine, 3001, "DAO.Database", "Invalid argument.", "jeterr40.chm", 5003001);

        // Repeat produces the exact same 3001 (call 15).
        CallResult bad2 = Method(db, "Execute", "UPDATE Q SET V = V WHERE ID = 999", 99999);
        Assert.Equal(3001, Assert.IsType<Failure>(bad2.Failure).Number);
        AssertFalseErrorInfo(bad2.Failure!);

        // Unprobed in-enum bit (dbSeeChanges = 512) stays NotModelled.ExecuteOptions.
        AssertNotModelled(Method(db, "Execute", "UPDATE Q SET V = V WHERE ID = 999", 512), "NotModelled.ExecuteOptions");

        Assert.Null(Method(snap, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);
    }

    [Fact]
    public void Dao_SelectDynaset_AssignIntegerFromText_Fails_3421_With_IErrorInfo()
    {
        // r-err-1b/asg-integer-from-text (ddd85241a5.a1) calls 11, 15, 20.
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "asg-int-text.accdb");
        DatabaseObject db = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(db, "Execute", "CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY, Cnt SHORT)", DbFailOnError).Failure);
        Assert.Null(Method(db, "Execute", "INSERT INTO P (ID, Cnt) VALUES (1, 10)", DbFailOnError).Failure);

        SelectRecordsetObject rs = As<SelectRecordsetObject>(Method(db, "OpenRecordset", "SELECT * FROM P WHERE ID = 1", 2));
        SelectFieldsObject fields = As<SelectFieldsObject>(Get(rs, "Fields"));
        Assert.Null(Method(rs, "Edit").Failure);
        SelectFieldObject fCnt = As<SelectFieldObject>(Get(fields, "Item", "Cnt"));

        CallResult put1 = Put(fCnt, "Value", "abc");
        Failure fail1 = Assert.IsType<Failure>(put1.Failure);
        Assert.Equal(FailureKind.Dao, fail1.Kind);
        Assert.Equal(unchecked((int)0x800A0D5D), fail1.Scode);
        Assert.Equal("DAO.Field", fail1.Source);
        Assert.Equal("Data type conversion error.", fail1.Description);
        Assert.Equal("jeterr40.chm", fail1.HelpFile);
        Assert.Equal(5003421, fail1.HelpContext);
        Assert.True(fail1.PublishesErrorInfo);
        AssertFirstEngineError(engine, 3421, "DAO.Field", "Data type conversion error.", "jeterr40.chm", 5003421);

        // Repeat produces the exact same 3421 with IErrorInfo (call 20).
        CallResult put2 = Put(fCnt, "Value", "abc");
        Failure fail2 = Assert.IsType<Failure>(put2.Failure);
        Assert.Equal(3421, fail2.Number);
        Assert.True(fail2.PublishesErrorInfo);

        Assert.Null(Method(rs, "Close").Failure);
        Assert.Null(Method(db, "Close").Failure);
    }

    [Fact]
    public void Dao_OpenDatabase_NativeShareNone_Fails_3045_Without_IErrorInfo()
    {
        // r-err-1b/lock-native-sharenone-open (d9733b1cb9.a1) calls 7, 12, 17;
        // r-lock-1-2/{accdb,mdb}-native-rw-share0-then-dao-{shared,excl}-{ro,rw} call 3.
        DBEngineObject engine = CreateEngine();
        string path = Path.Combine(_dir, "sharenone.accdb");
        DatabaseObject seed = As<DatabaseObject>(Method(engine, "CreateDatabase", path, DbLangGeneral, DbVersion120));
        Assert.Null(Method(seed, "Close").Failure);

        string expectedDesc = $"Could not use '{path}'; file already in use.";
        using (var nativeLock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            foreach ((bool excl, bool ro) in new[] { (false, false), (false, true), (true, false), (true, true) })
            {
                CallResult openFail = Method(engine, "OpenDatabase", path, excl, ro);
                Failure fail = Assert.IsType<Failure>(openFail.Failure);
                Assert.Equal(FailureKind.Dao, fail.Kind);
                Assert.Equal(unchecked((int)0x800A0BE5), fail.Scode);
                Assert.Equal("DAO.Workspace", fail.Source);
                Assert.Equal(expectedDesc, fail.Description);
                Assert.Equal("jeterr40.chm", fail.HelpFile);
                Assert.Equal(5003045, fail.HelpContext);
                Assert.False(fail.PublishesErrorInfo);
                AssertFirstEngineError(engine, 3045, "DAO.Workspace", expectedDesc, "jeterr40.chm", 5003045);
            }
        }

        // After releasing the native share=0 lock, OpenDatabase succeeds while DBEngine.Errors keeps 3045 (calls 12..17).
        DatabaseObject roDb = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, true));
        AssertFirstEngineError(engine, 3045, "DAO.Workspace", expectedDesc, "jeterr40.chm", 5003045);
        DatabaseObject rwDb = As<DatabaseObject>(Method(engine, "OpenDatabase", path, false, false));
        AssertFirstEngineError(engine, 3045, "DAO.Workspace", expectedDesc, "jeterr40.chm", 5003045);
        Assert.Null(Method(rwDb, "Close").Failure);
        Assert.Null(Method(roDb, "Close").Failure);
    }

    private static void AssertFalseErrorInfo(Failure failure) => Assert.False(failure.PublishesErrorInfo);
}
