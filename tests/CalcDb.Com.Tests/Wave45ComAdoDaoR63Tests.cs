using System.Runtime.InteropServices;

using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoObjectBase = CalcDb.Com.Ado.AdoObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 45 Track A parity tests (R-ADO-1, R-CAT-1, R-EXPR-1, R-CURSOR-1):
/// <list type="bullet">
/// <item><c>evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb</c> (<c>d02599cf7d.a1</c>): whitespace <c>Open("   ")</c> ACE 3055, <c>provider=</c> case-insensitive key, multi-key token without <c>'='</c>, <c>User ID=admin</c>, <c>Options=0|32</c>, matching <c>Properties("Data Source")</c> + <c>Open</c>, <c>MSPersist</c> <c>Options=16</c> (<c>State=2</c>), server <c>(1,3) Resync(1,2)</c> <c>0x800A0CB3</c>, <c>cn2</c> visibility/conflict <c>0x80040E38</c>, and client <c>(3,3,1)</c>/<c>(3,3,3) UpdateBatch(1)</c>.</item>
/// <item><c>evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb</c> (<c>c7b9842800.a1</c>): <c>Field.DefaultValue</c> admits <c>42</c>, <c>Date()</c>, <c>Now()</c>, <c>Time()</c>, <c>=UCase('hi')</c>, <c>Rnd()</c>, and fails <c>"abc"</c> with <c>0x800A000D</c> and <c>1/0</c> with <c>0x800A000B</c> from <c>DAO.Field</c> without <c>IErrorInfo</c>.</item>
/// <item><c>evidence/r-q63-ready-gate/percent-position-table-and-index-accdb-mdb</c> (<c>57a61528a5.a1</c>): unpopulated <c>Dynaset</c> <c>PercentPosition = 50</c> -> <c>0</c>, <c>FindFirst("ID = 40")</c>, <c>MoveLast</c>, and ordered <c>Snapshot</c> <c>PercentPosition = 50</c> -> <c>FindFirst("ID = 40")</c> -> <c>MoveLast</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave45ComAdoDaoR63Tests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion120 = 128;
    private const string AceProvider = "Microsoft.ACE.OLEDB.12.0";

    private static int s_nextIdentity;
    private readonly HostBinding _daoBinding = new(unchecked((uint)(0xDA04_5000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly HostBinding _adoBinding = new(unchecked((uint)(0xAD04_5000 + Interlocked.Increment(ref s_nextIdentity))), Standalone: true, 0, 0, 0, 0, 0);
    private readonly List<string> _files = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly List<AdoConnectionObject> _adoConnections = [];
    private readonly List<nint> _cells = [];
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
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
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
            try { File.Delete(path); } catch { }
            try { File.Delete(Path.ChangeExtension(path, ".laccdb")); } catch { }
        }
    }

    [Fact]
    public void R63_ado_connection_open_execute_cursors_visibility_and_batch_match_d02599cf7d()
    {
        // Replays evidence/r-q63-ready-gate/ado-batch-and-cursor-visibility-accdb d02599cf7d.a1 calls 19..214.
        string path = TempPath(".accdb");
        DatabaseObject seedDb = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, DbLangGeneral, DbVersion120)));
        _databases.Add(seedDb);
        Ok(Method(seedDb, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(30))", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO T VALUES (1, 'one')", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO T VALUES (2, 'two')", 128));
        Ok(Method(seedDb, "Execute", "INSERT INTO T VALUES (3, 'three')", 128));
        Ok(Method(seedDb, "CreateQueryDef", "QT", "SELECT ID, V FROM T ORDER BY ID;"));
        Ok(Method(seedDb, "Close"));

        // Calls 19..28: Execute while closed, whitespace Open("   ") & ConnectionString="   "; Open() -> ACE 3055,
        // case-insensitive "provider=" key + Provider getter + Open.
        AdoConnectionObject c1 = CreateAdoConnection();
        Failure closedExec = Fail(Method(c1, "Execute", "SELECT 1", Missing(), 1));
        Assert.Equal(unchecked((int)0x800A0E78), closedExec.Scode);
        Assert.Equal("ADODB.Connection", closedExec.Source);

        Ok(Put(c1, "Provider", AceProvider));
        Failure wsOpenArg = Fail(Method(c1, "Open", "   "));
        AssertAce3055(wsOpenArg);

        Ok(Put(c1, "ConnectionString", "   "));
        Failure wsOpenProp = Fail(Method(c1, "Open"));
        AssertAce3055(wsOpenProp);

        Ok(Put(c1, "ConnectionString", $"provider={AceProvider};Data Source={path}"));
        Assert.Equal(AceProvider, TextValue(Ok(Get(c1, "Provider"))));
        Ok(Method(c1, "Open"));
        Assert.Equal(1, Int32Value(Ok(Get(c1, "State"))));
        Ok(Method(c1, "Close"));

        // Calls 31..43: extra token without '=', open-state Locale Identifier=1031 -> 0x800A0E79,
        // User ID=admin, Options=0 (State=1), Options=32 (S_OK, State=0, Close -> 0x800A0E78).
        AdoConnectionObject c2 = CreateAdoConnection();
        Ok(Method(c2, "Open", $"Provider={AceProvider};Data Source={path};bogusflag"));
        Assert.Equal(1, Int32Value(Ok(Get(c2, "State"))));
        Failure whileOpen = Fail(Method(c2, "Open", $"Provider={AceProvider};Data Source={path};Locale Identifier=1031"));
        Assert.Equal(unchecked((int)0x800A0E79), whileOpen.Scode);
        Ok(Method(c2, "Close"));

        // Unprobed closed Locale Identifier=1031 keeps explicit NotImplemented refusal.
        Failure closedLocale1031 = Fail(Method(c2, "Open", $"Provider={AceProvider};Data Source={path};Locale Identifier=1031"));
        Assert.Equal(FailureKind.NotImplemented, closedLocale1031.Kind);

        Ok(Method(c2, "Open", $"Provider={AceProvider};Data Source={path};User ID=admin"));
        Assert.Equal(1, Int32Value(Ok(Get(c2, "State"))));
        Ok(Method(c2, "Close"));

        Ok(Method(c2, "Open", $"Provider={AceProvider};Data Source={path}", Missing(), Missing(), 0));
        Assert.Equal(1, Int32Value(Ok(Get(c2, "State"))));
        Ok(Method(c2, "Close"));

        Ok(Method(c2, "Open", $"Provider={AceProvider};Data Source={path}", Missing(), Missing(), 32));
        Assert.Equal(0, Int32Value(Ok(Get(c2, "State"))));
        Failure closeAfter32 = Fail(Method(c2, "Close"));
        Assert.Equal(unchecked((int)0x800A0E78), closeAfter32.Scode);

        // Calls 46..57: Properties("Data Source") full path + Open("...Data Source=relative"), MSPersist Options=16 -> State=2.
        AdoConnectionObject c3 = CreateAdoConnection();
        Ok(Put(c3, "Provider", AceProvider));
        DispatchObject c3Props = Recover<DispatchObject>(Ok(Get(c3, "Properties")));
        Ok(Put(Item(c3Props, "Data Source"), "Value", Path.GetFullPath(path)));
        string relPath = Path.GetRelativePath(Environment.CurrentDirectory, path);
        Ok(Method(c3, "Open", $"Provider={AceProvider};Data Source={relPath}"));
        Assert.Equal(1, Int32Value(Ok(Get(c3, "State"))));
        Ok(Method(c3, "Close"));

        Ok(Put(c3, "Provider", "MSPersist"));
        using (CalcDb.Com.Ado.AdoAsyncTestHooks.PauseScope persistGate = CalcDb.Com.Ado.AdoAsyncTestHooks.PauseAsyncCompletion())
        {
            Ok(Method(c3, "Open", Missing(), Missing(), Missing(), 16));
            Assert.Equal(2, Int32Value(Ok(Get(c3, "State"))));
            persistGate.Release();
        }

        // Calls 60..113: cn DDL/transaction rollback & commit + Execute CommandTypes 2/512/4 + cn2 open.
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        Ok(Put(cn, "Mode", 3));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(cn, "Properties"))), "Data Source"), "Value", path));
        Ok(Method(cn, "Open"));

        AdoRecordsetObject rTbl = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "T", Missing(), 2)));
        Assert.Equal(2, Int32Value(Ok(Get(Recover<DispatchObject>(Ok(Get(rTbl, "Fields"))), "Count"))));
        Ok(Method(rTbl, "Close"));

        AdoRecordsetObject rTd = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "T", Missing(), 512)));
        Ok(Method(rTd, "Close"));

        AdoRecordsetObject rSp = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "QT", Missing(), 4)));
        Assert.False(BoolValue(Ok(Get(rSp, "EOF"))));
        Ok(Method(rSp, "Close"));

        // Calls 81..95 (d02599cf7d.a1): ADO CREATE TABLE inside BeginTrans + RollbackTrans / CommitTrans;
        // BUG-CRB-083 Slice 1 makes uncommitted overlay tables (T_Txn) visible via AdoOpenSession.Catalog, so ALTER TABLE T_Txn
        // now binds cleanly and hits the same CalcDb.Sql 4nfc transactional-DDL refusal (NotModelled.TransactionalDdlOverlay) as ALTER TABLE T
        // (ACE 16 d02599cf7d seq 84 returns S_OK; AlterAddColumn inside depth-1 txn remains Open in CalcDb.Sql Track 1).
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Ok(Method(cn, "Execute", "CREATE TABLE T_Txn (ID LONG CONSTRAINT PK_TT PRIMARY KEY)"));
        Failure alterInTxn = Fail(Method(cn, "Execute", "ALTER TABLE T_Txn ADD COLUMN X TEXT(10)"));
        Assert.Equal(FailureKind.NotModelled, alterInTxn.Kind);
        Assert.Contains("NotModelled.TransactionalDdlOverlay", alterInTxn.Description);
        Failure alterCommittedInTxn = Fail(Method(cn, "Execute", "ALTER TABLE T ADD COLUMN X TEXT(10)"));
        Assert.Equal(FailureKind.NotModelled, alterCommittedInTxn.Kind);
        Assert.Contains("NotModelled.TransactionalDdlOverlay", alterCommittedInTxn.Description);
        Ok(Method(cn, "RollbackTrans"));
        Failure txnRolledBack = Fail(Method(cn, "Execute", "SELECT COUNT(*) FROM T_Txn"));
        Assert.Equal(unchecked((int)0x80040E37), txnRolledBack.Scode);

        // Second BeginTrans on cn after T_Txn's rollback extent stays honestly refused as NotModelled.SchemaWriter (4nfc);
        // a clean ADO connection without prior published global-map activity commits T_Ado inside BeginTrans (d02599cf7d.a1 calls 93-95).
        Assert.Equal(1, Int32Value(Ok(Method(cn, "BeginTrans"))));
        Failure secondTxnCreate = Fail(Method(cn, "Execute", "CREATE TABLE T_Ado (ID LONG CONSTRAINT PK_TA PRIMARY KEY, V TEXT(10))"));
        Assert.Equal(FailureKind.NotModelled, secondTxnCreate.Kind);
        Assert.StartsWith("NotModelled.SchemaWriter:", secondTxnCreate.Description);
        Ok(Method(cn, "RollbackTrans"));

        Ok(Method(cn, "Execute", "ALTER TABLE T ADD COLUMN Extra LONG"));

        string commitPath = TempPath(".accdb");
        File.Copy(path, commitPath, overwrite: true);
        AdoConnectionObject cnCommit = CreateAdoConnection();
        Ok(Put(cnCommit, "Provider", AceProvider));
        Ok(Put(cnCommit, "Mode", 3));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(cnCommit, "Properties"))), "Data Source"), "Value", commitPath));
        Ok(Method(cnCommit, "Open"));
        Assert.Equal(1, Int32Value(Ok(Method(cnCommit, "BeginTrans"))));
        Ok(Method(cnCommit, "Execute", "CREATE TABLE T_Ado (ID LONG CONSTRAINT PK_TA PRIMARY KEY, V TEXT(10))"));
        Ok(Method(cnCommit, "CommitTrans"));
        Ok(Method(cnCommit, "Execute", "INSERT INTO T_Ado VALUES (1, 'ok')"));
        Ok(Method(cnCommit, "Close"));

        AdoConnectionObject cn2 = CreateAdoConnection();
        Ok(Put(cn2, "Provider", AceProvider));
        Ok(Put(cn2, "Mode", 3));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(cn2, "Properties"))), "Data Source"), "Value", path));
        Ok(Method(cn2, "Open"));

        // Calls 115..131: cursor negotiation (0,1)->(0,1), (2,3)->(1,3), (1,4)->(1,4) & Supports(65536).
        AdoRecordsetObject rsFo = CreateAdoRecordset();
        Ok(Method(rsFo, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 0, 1, 1));
        Assert.Equal(0, Int32Value(Ok(Get(rsFo, "CursorType"))));
        Assert.Equal(1, Int32Value(Ok(Get(rsFo, "LockType"))));
        Ok(Method(rsFo, "Close"));

        AdoRecordsetObject rsDyn = CreateAdoRecordset();
        Ok(Method(rsDyn, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 2, 3, 1));
        Assert.Equal(1, Int32Value(Ok(Get(rsDyn, "CursorType"))));
        Assert.Equal(3, Int32Value(Ok(Get(rsDyn, "LockType"))));
        Ok(Method(rsDyn, "Close"));

        AdoRecordsetObject rsSb = CreateAdoRecordset();
        Ok(Method(rsSb, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 1, 4, 1));
        Assert.Equal(1, Int32Value(Ok(Get(rsSb, "CursorType"))));
        Assert.Equal(4, Int32Value(Ok(Get(rsSb, "LockType"))));
        Assert.True(BoolValue(Ok(Method(rsSb, "Supports", 65536))));
        Ok(Method(rsSb, "Close"));

        // Calls 134..166: keyset (1,3,1) & static (3,1,1) vs cn2 UPDATE/INSERT, Resync(1,2)->0x800A0CB3, Requery->0x800A0D5C.
        AdoRecordsetObject rsKs = CreateAdoRecordset();
        Ok(Method(rsKs, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 1, 3, 1));
        AdoRecordsetObject rsSt = CreateAdoRecordset();
        Ok(Method(rsSt, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 1, 1));
        Assert.Equal(3, Int32Value(Ok(Get(rsSt, "CursorType"))));
        Assert.Equal(1, Int32Value(Ok(Get(rsSt, "LockType"))));

        Ok(Method(cn2, "Execute", "UPDATE T SET V = 'updated1' WHERE ID = 1"));
        Ok(Method(cn2, "Execute", "INSERT INTO T (ID, V) VALUES (10, 'ten')"));

        DispatchObject ksFields = Recover<DispatchObject>(Ok(Get(rsKs, "Fields")));
        DispatchObject ksV = Item(ksFields, 1);
        Assert.Equal("one", TextValue(Ok(Get(ksV, "Value"))));
        Failure resyncKs = Fail(Method(rsKs, "Resync", 1, 2));
        Assert.Equal(unchecked((int)0x800A0CB3), resyncKs.Scode);
        Assert.Equal("ADODB.Recordset", resyncKs.Source);
        Assert.Equal("one", TextValue(Ok(Get(ksV, "Value"))));
        Ok(Method(rsKs, "MoveLast"));
        DispatchObject ksI = Item(ksFields, 0);
        Assert.Equal(3, Int32Value(Ok(Get(ksI, "Value"))));
        Ok(Method(rsKs, "Requery"));
        Ok(Method(rsKs, "MoveLast"));
        Assert.Equal(unchecked((int)0x800A0D5C), Fail(Get(ksI, "Value")).Scode);
        Ok(Method(rsKs, "Close"));

        DispatchObject stFields = Recover<DispatchObject>(Ok(Get(rsSt, "Fields")));
        Assert.Equal("one", TextValue(Ok(Get(Item(stFields, 1), "Value"))));
        Ok(Method(rsSt, "MoveLast"));
        Assert.Equal(3, Int32Value(Ok(Get(Item(stFields, 0), "Value"))));
        Ok(Method(rsSt, "Close"));

        // Calls 169..211: Client batch (3,4,1) CancelBatch(1)/UpdateBatch(1)/UpdateBatch(3)->0x80040E38,
        // (3,1,1) UpdateBatch(1)->0x800A0CB3, and (3,3,1) UpdateBatch(1)->S_OK.
        AdoRecordsetObject rsBat = CreateAdoRecordset();
        Ok(Put(rsBat, "CursorLocation", 3));
        Ok(Method(rsBat, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 4, 1));
        DispatchObject bf = Recover<DispatchObject>(Ok(Get(rsBat, "Fields")));
        DispatchObject bid = Item(bf, "ID");
        DispatchObject bv = Item(bf, "V");
        Ok(Put(bv, "Value", "batch1"));
        Ok(Method(rsBat, "MoveNext"));
        Ok(Method(rsBat, "Delete", 1));
        Ok(Method(rsBat, "AddNew"));
        Ok(Put(bid, "Value", 20));
        Ok(Put(bv, "Value", "twenty"));
        Ok(Method(rsBat, "Update"));
        Ok(Method(rsBat, "CancelBatch", 1));
        Ok(Method(rsBat, "AddNew"));
        Ok(Put(bid, "Value", 21));
        Ok(Put(bv, "Value", "twentyone"));
        Ok(Method(rsBat, "Update"));
        Ok(Method(rsBat, "UpdateBatch", 1));

        Failure conflict = Fail(Method(rsBat, "UpdateBatch", 3));
        Assert.Equal(unchecked((int)0x80040E38), conflict.Scode);
        Assert.Equal("Microsoft Cursor Engine", conflict.Source);
        Assert.Equal(AdoObjectBase.ConcurrencyConflictDescription, conflict.Description);
        Ok(Method(rsBat, "Close"));

        AdoRecordsetObject rsRo = CreateAdoRecordset();
        Ok(Put(rsRo, "CursorLocation", 3));
        Ok(Method(rsRo, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 1, 1));
        Failure roBatch1 = Fail(Method(rsRo, "UpdateBatch", 1));
        Assert.Equal(unchecked((int)0x800A0CB3), roBatch1.Scode);
        Assert.Equal("ADODB.Recordset", roBatch1.Source);
        Ok(Method(rsRo, "Close"));

        AdoRecordsetObject rsOpt = CreateAdoRecordset();
        Ok(Put(rsOpt, "CursorLocation", 3));
        Ok(Method(rsOpt, "Open", "SELECT ID, V FROM T ORDER BY ID", cn, 3, 3, 1));
        Ok(Method(rsOpt, "UpdateBatch", 1));
        Ok(Method(rsOpt, "Close"));
    }

    [Fact]
    public void R63_field_defaultvalue_validation_and_eval_errors_match_c7b9842800()
    {
        // Replays evidence/r-q63-ready-gate/edit-publication-remaining-accdb-mdb c7b9842800.a1 calls 244..262.
        string path = TempPath(".accdb");
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, DbLangGeneral, DbVersion120)));
        _databases.Add(db);

        Ok(Method(db, "Execute",
            "CREATE TABLE TDef (ID LONG CONSTRAINT PK_TDef PRIMARY KEY, DConst LONG, DDate DATETIME, DNow DATETIME, DTime DATETIME, DExpr TEXT(30), DRnd DOUBLE, DCur CURRENCY, DBad LONG, DBadInt SHORT, DBadByte BYTE, DBadSng SINGLE)",
            128));
        DispatchObject td = Item(Recover<DispatchObject>(Ok(Get(db, "TableDefs"))), "TDef");

        Ok(Put(FieldObj(td, "DConst"), "DefaultValue", "42"));
        Ok(Put(FieldObj(td, "DExpr"), "DefaultValue", "=UCase('hi')"));
        Ok(Put(FieldObj(td, "DRnd"), "DefaultValue", "Rnd()"));

        Assert.Equal("42", TextValue(Ok(Get(FieldObj(td, "DConst"), "DefaultValue"))));
        Assert.Equal("=UCase('hi')", TextValue(Ok(Get(FieldObj(td, "DExpr"), "DefaultValue"))));
        Assert.Equal("Rnd()", TextValue(Ok(Get(FieldObj(td, "DRnd"), "DefaultValue"))));

        // Date(), Now(), and Time() pass validation AND persist on DateTime (0x08) columns (c7b9842800.a1 calls 251..255).
        Ok(Put(FieldObj(td, "DExpr"), "DefaultValue", "Date()"));
        Assert.Equal("Date()", TextValue(Ok(Get(FieldObj(td, "DExpr"), "DefaultValue"))));
        Ok(Put(FieldObj(td, "DExpr"), "DefaultValue", "Now()"));
        Assert.Equal("Now()", TextValue(Ok(Get(FieldObj(td, "DExpr"), "DefaultValue"))));
        Ok(Put(FieldObj(td, "DExpr"), "DefaultValue", "Time()"));
        Assert.Equal("Time()", TextValue(Ok(Get(FieldObj(td, "DExpr"), "DefaultValue"))));
        Ok(Put(FieldObj(td, "DExpr"), "DefaultValue", "=UCase('hi')"));

        var dtCtx = db.CreateExpressionContext(CalcDb.Values.Scalar.ExpressionUse.DefaultValue);
        var tdefEntry = db.Catalog.LocalTables(db.Format).First(e => e.Name == "TDef");
        var dtCol = db.Definition(tdefEntry, out _)!.Columns.First(c => c.Name == "DDate");
        Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TDef", dtCol, "Date()", dtCtx));
        Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TDef", dtCol, "Now()", dtCtx));
        Assert.Null(FieldValidationRuleValidator.ValidateDefaultValue("TDef", dtCol, "Time()", dtCtx));
        Ok(Put(FieldObj(td, "DDate"), "DefaultValue", "Date()"));
        Ok(Put(FieldObj(td, "DNow"), "DefaultValue", "Now()"));
        Ok(Put(FieldObj(td, "DTime"), "DefaultValue", "Time()"));
        Assert.Equal("Date()", TextValue(Ok(Get(FieldObj(td, "DDate"), "DefaultValue"))));
        Assert.Equal("Now()", TextValue(Ok(Get(FieldObj(td, "DNow"), "DefaultValue"))));
        Assert.Equal("Time()", TextValue(Ok(Get(FieldObj(td, "DTime"), "DefaultValue"))));

        DispatchObject fBad = FieldObj(td, "DBad");
        Failure mismatch = Fail(Put(fBad, "DefaultValue", "\"abc\""));
        Assert.Equal(unchecked((int)0x800A000D), mismatch.Scode);
        Assert.Equal("DAO.Field", mismatch.Source);
        Assert.Equal("Type mismatch", mismatch.Description);
        Assert.Null(mismatch.HelpFile);
        Assert.Equal(-1, mismatch.HelpContext);
        Assert.False(mismatch.PublishesErrorInfo);

        Failure divZero = Fail(Put(fBad, "DefaultValue", "1/0"));
        Assert.Equal(unchecked((int)0x800A000B), divZero.Scode);
        Assert.Equal("DAO.Field", divZero.Source);
        Assert.Equal("Division by zero", divZero.Description);
        Assert.Null(divZero.HelpFile);
        Assert.Equal(-1, divZero.HelpContext);
        Assert.False(divZero.PublishesErrorInfo);

        // Host-clock Now()/Date()/Time() are admitted on LONG (evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb b4ce3ced09.a1 calls 184..195, 225..231)
        // and on SHORT (Integer), DOUBLE, and CURRENCY (evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb bf094a5daa.a1 calls 153..277):
        // SHORT Date()/Now() overflow Int16 -> DAO 6 (0x800A0006, "Overflow", DAO.Field, no IErrorInfo), while SHORT Time() succeeds;
        // unrecorded non-admitted numeric types (BYTE, SINGLE) keep NotModelled.Function.
        Ok(Put(fBad, "DefaultValue", "Now()"));
        Assert.Equal("Now()", TextValue(Ok(Get(fBad, "DefaultValue"))));

        DispatchObject fDbl = FieldObj(td, "DRnd");
        Ok(Put(fDbl, "DefaultValue", "=Date()"));
        Assert.Equal("=Date()", TextValue(Ok(Get(fDbl, "DefaultValue"))));
        Ok(Put(fDbl, "DefaultValue", "=Now()"));
        Assert.Equal("=Now()", TextValue(Ok(Get(fDbl, "DefaultValue"))));
        Ok(Put(fDbl, "DefaultValue", "=Time()"));
        Assert.Equal("=Time()", TextValue(Ok(Get(fDbl, "DefaultValue"))));

        DispatchObject fCur = FieldObj(td, "DCur");
        Ok(Put(fCur, "DefaultValue", "=Date()"));
        Assert.Equal("=Date()", TextValue(Ok(Get(fCur, "DefaultValue"))));
        Ok(Put(fCur, "DefaultValue", "=Now()"));
        Assert.Equal("=Now()", TextValue(Ok(Get(fCur, "DefaultValue"))));
        Ok(Put(fCur, "DefaultValue", "=Time()"));
        Assert.Equal("=Time()", TextValue(Ok(Get(fCur, "DefaultValue"))));

        DispatchObject fShort = FieldObj(td, "DBadInt");
        Failure nowOnInt = Fail(Put(fShort, "DefaultValue", "Now()"));
        Assert.Equal(unchecked((int)0x800A0006), nowOnInt.Scode);
        Assert.Equal("DAO.Field", nowOnInt.Source);
        Assert.Equal("Overflow", nowOnInt.Description);
        Assert.Null(nowOnInt.HelpFile);
        Assert.Equal(-1, nowOnInt.HelpContext);
        Assert.False(nowOnInt.PublishesErrorInfo);

        Failure dateOnInt = Fail(Put(fShort, "DefaultValue", "=Date()"));
        Assert.Equal(unchecked((int)0x800A0006), dateOnInt.Scode);
        Assert.Equal("DAO.Field", dateOnInt.Source);
        Assert.Equal("Overflow", dateOnInt.Description);
        Assert.Null(dateOnInt.HelpFile);
        Assert.Equal(-1, dateOnInt.HelpContext);
        Assert.False(dateOnInt.PublishesErrorInfo);

        Ok(Put(fShort, "DefaultValue", "=Time()"));
        Assert.Equal("=Time()", TextValue(Ok(Get(fShort, "DefaultValue"))));

        // Unrecorded BYTE, SINGLE, and DATETIME2 columns retain their named NotModelled refusals for host-clock defaults.
        Failure nowOnByte = Fail(Put(FieldObj(td, "DBadByte"), "DefaultValue", "Now()"));
        Assert.Equal(FailureKind.NotModelled, nowOnByte.Kind);
        Assert.StartsWith("NotModelled.Function:", nowOnByte.Description);

        Failure nowOnSingle = Fail(Put(FieldObj(td, "DBadSng"), "DefaultValue", "Now()"));
        Assert.Equal(FailureKind.NotModelled, nowOnSingle.Kind);
        Assert.StartsWith("NotModelled.Function:", nowOnSingle.Description);

        CalcDb.Format.ColumnDescriptor dt2Col = dtCol with
        {
            Name = "DT2",
            TypeCode = CalcDb.Format.NativeTypes.ExtendedDateTime,
            Length = 42,
        };
        Failure? dateOnDt2 = FieldValidationRuleValidator.ValidateDefaultValue("TDef", dt2Col, "Date()", dtCtx);
        Assert.NotNull(dateOnDt2);
        Assert.Equal(FailureKind.NotModelled, dateOnDt2.Kind);
        Assert.StartsWith("NotModelled.ExtendedDateTimeClockDefault:", dateOnDt2.Description);

        // Draft TableDefs.Append parity for SHORT =Date() / =Now() overflow (bf094a5daa.a1 calls 153..176)
        // on a shared session (SchemaWriter admits DAO draft DefaultValue on shared sessions).
        string sharedPath = TempPath(".accdb");
        DispatchObject engine = OpenEngine();
        DatabaseObject seedDb = Recover<DatabaseObject>(Ok(Method(engine, "CreateDatabase", sharedPath, DbLangGeneral, DbVersion120)));
        Ok(Method(seedDb, "Close"));
        DatabaseObject sharedDb = Recover<DatabaseObject>(Ok(Method(engine, "OpenDatabase", sharedPath, false, false)));
        _databases.Add(sharedDb);
        DispatchObject tdefs = Recover<DispatchObject>(Ok(Get(sharedDb, "TableDefs")));
        foreach ((string tblName, string expr) in new[] { ("TDvShortDate", "=Date()"), ("TDvShortNow", "=Now()") })
        {
            DispatchObject draftTd = Recover<DispatchObject>(Ok(Method(sharedDb, "CreateTableDef", tblName)));
            DispatchObject draftFields = Recover<DispatchObject>(Ok(Get(draftTd, "Fields")));
            DispatchObject fId = Recover<DispatchObject>(Ok(Method(draftTd, "CreateField", "Id", 4)));
            Ok(Method(draftFields, "Append", fId));
            DispatchObject fS = Recover<DispatchObject>(Ok(Method(draftTd, "CreateField", "S", 3)));
            Ok(Put(fS, "DefaultValue", expr));
            Ok(Method(draftFields, "Append", fS));
            Failure draftOverflow = Fail(Method(tdefs, "Append", draftTd));
            Assert.Equal(unchecked((int)0x800A0006), draftOverflow.Scode);
            Assert.Equal("DAO.Field", draftOverflow.Source);
            Assert.Equal("Overflow", draftOverflow.Description);
            Assert.Null(draftOverflow.HelpFile);
            Assert.Equal(-1, draftOverflow.HelpContext);
            Assert.False(draftOverflow.PublishesErrorInfo);
        }
    }

    [Fact]
    public void R63_selectrecordset_percentposition_dynaset_findfirst_and_snapshot_match_57a61528a5()
    {
        // Replays evidence/r-q63-ready-gate/percent-position-table-and-index-accdb-mdb 57a61528a5.a1 calls 17..30, 154..201.
        string path = TempPath(".accdb");
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(OpenEngine(), "CreateDatabase", path, DbLangGeneral, DbVersion120)));
        _databases.Add(db);

        Ok(Method(db, "Execute",
            "CREATE TABLE MultiT (ID COUNTER CONSTRAINT PK_MultiT PRIMARY KEY, G LONG, V LONG, Pad1 TEXT(250), Pad2 TEXT(250))",
            128));
        Ok(Method(db, "Execute", "CREATE INDEX IX_Desc ON MultiT (V DESC)", 128));
        Ok(Method(db, "Execute", "CREATE INDEX IX_Comp ON MultiT (G ASC, V DESC)", 128));
        string pad1 = new('a', 250);
        string pad2 = new('b', 250);
        Ok(Method(db, "Execute", $"INSERT INTO MultiT (G, V, Pad1, Pad2) VALUES (1, 10, '{pad1}', '{pad2}')", 128));
        Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 2, V + 1, Pad1, Pad2 FROM MultiT", 128));
        Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 1, V + 2, Pad1, Pad2 FROM MultiT", 128));
        Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 3, V + 4, Pad1, Pad2 FROM MultiT", 128));
        Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 2, V + 8, Pad1, Pad2 FROM MultiT", 128));
        Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 1, V + 16, Pad1, Pad2 FROM MultiT", 128));
        Ok(Method(db, "Execute", "INSERT INTO MultiT (G, V, Pad1, Pad2) SELECT 3, V + 32, Pad1, Pad2 FROM MultiT", 128));
        Ok(Method(db, "Execute", "DELETE FROM MultiT WHERE ID >= 15 AND ID <= 28", 128));

        // Calls 154..180: unpopulated Dynaset (RecordCount=1 -> PercentPosition=50 stays on row 0),
        // FindFirst("ID = 40") -> AbsPos 25 / Pct 50, MoveLast -> 50 / 49 / 98, PercentPosition(25) -> ID 13 / AbsPos 12 / Pct 24.
        SelectRecordsetObject dyn = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, G, V FROM MultiT ORDER BY ID", 2)));
        DispatchObject dynId = FieldObj(dyn, "ID");
        Assert.Equal(1, Int32Value(Ok(Get(dyn, "RecordCount"))));
        Assert.Equal(0, Int32Value(Ok(Get(dyn, "AbsolutePosition"))));
        Assert.Equal(0f, SingleValue(Ok(Get(dyn, "PercentPosition"))));
        Ok(Put(dyn, "PercentPosition", 50));
        Assert.Equal(1, Int32Value(Ok(Get(dyn, "RecordCount"))));
        Assert.Equal(0, Int32Value(Ok(Get(dyn, "AbsolutePosition"))));
        Assert.Equal(0f, SingleValue(Ok(Get(dyn, "PercentPosition"))));
        Assert.Equal(1, Int32Value(Ok(Get(dynId, "Value"))));

        Ok(Method(dyn, "FindFirst", "ID = 40"));
        Assert.False(BoolValue(Ok(Get(dyn, "NoMatch"))));
        Assert.Equal(25, Int32Value(Ok(Get(dyn, "AbsolutePosition"))));
        Assert.Equal(50f, SingleValue(Ok(Get(dyn, "PercentPosition"))));

        Ok(Method(dyn, "MoveLast"));
        Assert.Equal(50, Int32Value(Ok(Get(dyn, "RecordCount"))));
        Assert.Equal(49, Int32Value(Ok(Get(dyn, "AbsolutePosition"))));
        Assert.Equal(98f, SingleValue(Ok(Get(dyn, "PercentPosition"))));

        Ok(Put(dyn, "PercentPosition", 25));
        Assert.Equal(13, Int32Value(Ok(Get(dynId, "Value"))));
        Assert.Equal(12, Int32Value(Ok(Get(dyn, "AbsolutePosition"))));
        Assert.Equal(24f, SingleValue(Ok(Get(dyn, "PercentPosition"))));
        Ok(Method(dyn, "Close"));

        // Calls 181..201: ordered Snapshot (50 rows at open), PercentPosition(50) -> ID 53 / AbsPos 25 / Pct 50,
        // FindFirst("ID = 40") -> AbsPos 38 / Pct 76, MoveLast -> AbsPos 49 / Pct 98.
        SelectRecordsetObject snap = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, G, V FROM MultiT ORDER BY G ASC, V DESC", 4)));
        DispatchObject snapId = FieldObj(snap, "ID");
        Assert.Equal(50, Int32Value(Ok(Get(snap, "RecordCount"))));
        Assert.Equal(0, Int32Value(Ok(Get(snap, "AbsolutePosition"))));
        Assert.Equal(0f, SingleValue(Ok(Get(snap, "PercentPosition"))));

        Ok(Put(snap, "PercentPosition", 50));
        Assert.Equal(53, Int32Value(Ok(Get(snapId, "Value"))));
        Assert.Equal(25, Int32Value(Ok(Get(snap, "AbsolutePosition"))));
        Assert.Equal(50f, SingleValue(Ok(Get(snap, "PercentPosition"))));

        Ok(Method(snap, "FindFirst", "ID = 40"));
        Assert.Equal(38, Int32Value(Ok(Get(snap, "AbsolutePosition"))));
        Assert.Equal(76f, SingleValue(Ok(Get(snap, "PercentPosition"))));

        Ok(Method(snap, "MoveLast"));
        Assert.Equal(49, Int32Value(Ok(Get(snap, "AbsolutePosition"))));
        Assert.Equal(98f, SingleValue(Ok(Get(snap, "PercentPosition"))));
        Ok(Method(snap, "Close"));
    }

    private static void AssertAce3055(Failure f)
    {
        Assert.Equal(unchecked((int)0x80004005), f.Scode);
        Assert.Equal("Microsoft Access Database Engine", f.Source);
        Assert.Equal("Not a valid file name.", f.Description);
        Assert.Null(f.HelpFile);
        Assert.Equal(5003055, f.HelpContext);
        Assert.Equal(AdoObjectBase.IidDbInitialize, f.ErrorInfoIid);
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

    private AdoConnectionObject CreateAdoConnection()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        AdoConnectionObject cn = ComObject.Recover<AdoConnectionObject>(ptr);
        _adoConnections.Add(cn);
        return cn;
    }

    private AdoRecordsetObject CreateAdoRecordset()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoRecordsetObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<AdoRecordsetObject>(ptr);
    }

    private string TempPath(string extension)
    {
        string path = Path.Combine(Path.GetTempPath(), $"calcdb-w45-r63-{Guid.NewGuid():N}{extension}");
        _files.Add(path);
        return path;
    }

    private DispatchObject Item(DispatchObject coll, object key) =>
        Recover<DispatchObject>(Ok(Get(coll, "Item", key)));

    private DispatchObject FieldObj(DispatchObject owner, object key) =>
        Item(Recover<DispatchObject>(Ok(Get(owner, "Fields"))), key);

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

    private sealed class MissingArg;
    private static MissingArg Missing() => new();

    private nint Arg(object? value)
    {
        NativeVariant* cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
            case MissingArg:
                cell->Vt = (ushort)VarType.Error;
                cell->Int64 = unchecked((int)0x80020004);
                break;
            case null:
                cell->Vt = (ushort)VarType.Empty;
                break;
            case DBNull:
                cell->Vt = (ushort)VarType.Null;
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
        int value = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return value;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool value = (short)v.Int64 != 0;
        result.ReleaseUntaken();
        return value;
    }

    private static float SingleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R4, (VarType)v.Vt);
        float value = BitConverter.Int32BitsToSingle(unchecked((int)v.Int64));
        result.ReleaseUntaken();
        return value;
    }

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Bstrs.Chars(v.Pointer).ToString();
        result.ReleaseUntaken();
        return text;
    }
}
