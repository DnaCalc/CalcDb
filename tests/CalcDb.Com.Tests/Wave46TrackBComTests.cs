using System.Buffers.Binary;
using System.Runtime.InteropServices;

using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 46 Track B end-to-end COM DAO &amp; ADO parity tests for r-q64 ready-gate closures and r-enc-link:
/// Database.NewPassword + encryption lifecycle (<c>a68320f3ea.a1</c>), ADO database password auth (<c>4ffeffe8cc.a1</c>),
/// multi-prefix Calc 3859 exclusive/shared rollback (<c>1850163806.a1</c>), FR/TP/Rich properties &amp; relations
/// (<c>897d2eb44b.a1</c>), shared dup-append 3010 0xE02 (<c>ef2a588a15.a1</c>), and locale FieldNameComparison + DDL
/// index shapes across ACCDB and Jet 4 MDB (<c>7569501987.a1</c>).
/// </summary>
public sealed unsafe class Wave46TrackBComTests : IDisposable
{
    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion40Encrypt = 66;
    private const int DbVersion120 = 128;
    private const int DbVersion140 = 256;
    private const int DbOpenDynaset = 2;
    private const int DbOpenSnapshot = 4;
    private const int DbRelationUpdateCascade = 256;

    private readonly string _dir = Directory.CreateTempSubdirectory("calcdb-w46b-com-").FullName;
    private readonly List<nint> _cells = [];
    private readonly List<nint> _held = [];
    private readonly List<DatabaseObject> _databases = [];
    private readonly EngineState _daoEngine = new(new HostBinding(0xDA0_46B0, Standalone: true, 0, 0, 0, 0, 0));
    private readonly HostBinding _adoBinding = new(0xAD0_46B0, Standalone: true, 0, 0, 0, 0, 0);

    public void Dispose()
    {
        foreach (DatabaseObject db in _databases)
        {
            try
            {
                Method(db, "Close");
            }
            catch
            {
            }
        }
        for (int i = _held.Count - 1; i >= 0; i--)
        {
            Marshal.Release(_held[i]);
        }
        foreach (nint cell in _cells)
        {
            var v = (NativeVariant*)cell;
            if ((VarType)v->Vt == VarType.Bstr)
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

    [Fact]
    public void R_q64_dao_newpassword_encrypt_and_compact_accdb_mdb()
    {
        DBEngineObject eng = OpenEngine();

        // 1. Jet 4 MDB (64): CreateDatabase, table + rows, close, OpenDatabase(excl=true), NewPassword("", "pw-a").
        string mdbPath = TempPath("q64-enc.mdb");
        DatabaseObject dm0 = CreateDb(eng, mdbPath, DbLangGeneral, DbVersion40);
        Ok(Method(dm0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(dm0, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(dm0, "Execute", "INSERT INTO T VALUES (2, 'b')", 128));
        CloseDb(dm0);

        DatabaseObject dm1 = OpenDaoPath(eng, mdbPath, exclusive: true, readOnly: false);
        Ok(Method(dm1, "NewPassword", "", "pw-a"));
        CloseDb(dm1);

        // Protected Jet 4 MDB inspection: Jet4PasswordOnly and opens only with ";pwd=pw-a".
        DatabaseProtectionInfo? protMdb = DatabaseProtection.Inspect(File.ReadAllBytes(mdbPath), FormatDescriptor.Jet4Family);
        Assert.NotNull(protMdb);
        Assert.Equal(DatabaseProtectionKind.Jet4PasswordOnly, protMdb!.Kind);

        AssertDaoFailure(Method(eng, "OpenDatabase", mdbPath, false, true), 3031, "DAO.Workspace", "Not a valid password.");

        // Read-only NewPassword -> 3027; shared NewPassword -> 3621.
        DatabaseObject dmRo = OpenDaoPath(eng, mdbPath, exclusive: true, readOnly: true, ";pwd=pw-a");
        AssertDaoFailure(Method(dmRo, "NewPassword", "pw-a", "pw-b"), 3027, "DAO.Database", "Cannot update. Database or object is read-only.");
        CloseDb(dmRo);

        DatabaseObject dmSh = OpenDaoPath(eng, mdbPath, exclusive: false, readOnly: false, ";pwd=pw-a");
        AssertDaoFailure(Method(dmSh, "NewPassword", "pw-a", "pw-b"), 3621, "DAO.Database", "Cannot change password on a shared open database.");
        // Shared pool join authentication checks wrong password on second shared open too.
        AssertDaoFailure(Method(eng, "OpenDatabase", mdbPath, false, false, ";pwd=wrong"), 3031, "DAO.Workspace", "Not a valid password.");
        CloseDb(dmSh);

        // Wrong old password, semicolon, >20 chars -> 3031; in-process join against exclusive RW enforces auth; valid -> ok.
        DatabaseObject dmRw = OpenDaoPath(eng, mdbPath, exclusive: true, readOnly: false, ";pwd=pw-a");
        AssertDaoFailure(Method(eng, "OpenDatabase", mdbPath, false, true), 3031, "DAO.Workspace", "Not a valid password.");
        AssertDaoFailure(Method(dmRw, "NewPassword", "wrong", "pw-c"), 3031, "DAO.Database", "Not a valid password.");
        AssertDaoFailure(Method(dmRw, "NewPassword", "pw-a", "pw;bad"), 3031, "DAO.Database", "Not a valid password.");
        AssertDaoFailure(Method(dmRw, "NewPassword", "pw-a", "123456789012345678901"), 3031, "DAO.Database", "Not a valid password.");
        Ok(Method(dmRw, "NewPassword", "pw-a", "pw-b"));
        CloseDb(dmRw);

        // Clear Jet 4 password and verify plain reopen + row data preserved.
        DatabaseObject dmCl = OpenDaoPath(eng, mdbPath, exclusive: true, readOnly: false, ";pwd=pw-b");
        Ok(Method(dmCl, "NewPassword", "pw-b", ""));
        CloseDb(dmCl);

        DatabaseProtectionInfo? clearedMdb = DatabaseProtection.Inspect(File.ReadAllBytes(mdbPath), FormatDescriptor.Jet4Family);
        Assert.NotNull(clearedMdb);
        Assert.Equal(DatabaseProtectionKind.None, clearedMdb!.Kind);
        DatabaseObject dmReopen = OpenDaoPath(eng, mdbPath, exclusive: false, readOnly: true);
        AssertQuerySingleScalar(dmReopen, "SELECT COUNT(*) FROM T", 2);
        CloseDb(dmReopen);

        // 2. Jet 4 Option=66 (dbVersion40 | dbEncrypt) + ";pwd=pw66".
        string mdb66 = TempPath("q64-enc-66.mdb");
        DatabaseObject dm66 = CreateDb(eng, mdb66, DbLangGeneral + ";pwd=pw66", DbVersion40Encrypt);
        CloseDb(dm66);
        DatabaseProtectionInfo? prot66 = DatabaseProtection.Inspect(File.ReadAllBytes(mdb66), FormatDescriptor.Jet4Family);
        Assert.NotNull(prot66);
        Assert.Equal(DatabaseProtectionKind.Jet4Encrypted, prot66!.Kind);
        DatabaseObject dm66Open = OpenDaoPath(eng, mdb66, exclusive: false, readOnly: true, ";pwd=pw66");
        CloseDb(dm66Open);

        // 3. ACCDB 12.0 (128): live held Dynaset across NewPassword("", "pwl") + DML + Snapshot + auth + Compact rekey/clear + 130->3001.
        string accdbPath = TempPath("q64-enc.accdb");
        DatabaseObject da0 = CreateDb(eng, accdbPath, DbLangGeneral, DbVersion120);
        Ok(Method(da0, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V TEXT(20))", 128));
        Ok(Method(da0, "Execute", "INSERT INTO T VALUES (1, 'a')", 128));
        Ok(Method(da0, "Execute", "INSERT INTO T VALUES (2, 'b')", 128));
        CloseDb(da0);

        DatabaseObject da1 = OpenDaoPath(eng, accdbPath, exclusive: true, readOnly: false);
        DispatchObject rsHeld = Recover<DispatchObject>(Ok(Method(da1, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", DbOpenDynaset)));
        DispatchObject rhf = Recover<DispatchObject>(Ok(Get(rsHeld, "Fields")));
        DispatchObject rhfId = Item(rhf, "ID");
        DispatchObject rhfV = Item(rhf, "V");
        Assert.Equal(1, Int32Value(Ok(Get(rhfId, "Value"))));
        Assert.Equal("a", TextValue(Ok(Get(rhfV, "Value"))));

        // Rekey while held Dynaset is open (ENC-LIFE / a68320f3ea.a1 call 72).
        Ok(Method(da1, "NewPassword", "", "pwl"));

        Ok(Method(rsHeld, "MoveNext"));
        Assert.Equal(2, Int32Value(Ok(Get(rhfId, "Value"))));
        Assert.Equal("b", TextValue(Ok(Get(rhfV, "Value"))));

        Ok(Method(da1, "Execute", "UPDATE T SET V = 'b2' WHERE ID = 2", 128));
        DispatchObject rsSnap = Recover<DispatchObject>(Ok(Method(da1, "OpenRecordset", "SELECT ID, V FROM T ORDER BY ID", DbOpenSnapshot)));
        Assert.False(BoolValue(Ok(Get(rsSnap, "EOF"))));
        DispatchObject snapFlds = Recover<DispatchObject>(Ok(Get(rsSnap, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(Item(snapFlds, 0), "Value"))));
        Assert.Equal("a", TextValue(Ok(Get(Item(snapFlds, 1), "Value"))));
        Ok(Method(rsSnap, "MoveNext"));
        Assert.False(BoolValue(Ok(Get(rsSnap, "EOF"))));
        Assert.Equal(2, Int32Value(Ok(Get(Item(snapFlds, 0), "Value"))));
        Assert.Equal("b2", TextValue(Ok(Get(Item(snapFlds, 1), "Value"))));
        Ok(Method(rsSnap, "MoveNext"));
        Assert.True(BoolValue(Ok(Get(rsSnap, "EOF"))));
        Ok(Method(rsSnap, "Close"));
        Ok(Method(rsHeld, "Close"));
        CloseDb(da1);

        // Missing / empty / wrong-case password open failures -> 3031.
        AssertDaoFailure(Method(eng, "OpenDatabase", accdbPath, false, true), 3031, "DAO.Workspace", "Not a valid password.");
        AssertDaoFailure(Method(eng, "OpenDatabase", accdbPath, false, true, ";pwd="), 3031, "DAO.Workspace", "Not a valid password.");
        AssertDaoFailure(Method(eng, "OpenDatabase", accdbPath, false, true, ";pwd=PWL"), 3031, "DAO.Workspace", "Not a valid password.");

        // CompactDatabase ACCDB rekey ("pwl" -> "pwn"), keep pwd without ";pwd=", clear pwd with explicit ";pwd=", and 130 -> 3001.
        string accdbRekey = TempPath("q64-enc-rekey.accdb");
        Ok(Method(eng, "CompactDatabase", accdbPath, accdbRekey, DbLangGeneral + ";pwd=pwn", DbVersion120, ";pwd=pwl"));

        string accdbKeep = TempPath("q64-enc-keep.accdb");
        Ok(Method(eng, "CompactDatabase", accdbRekey, accdbKeep, DbLangGeneral, DbVersion120, ";pwd=pwn"));
        AssertDaoFailure(Method(eng, "OpenDatabase", accdbKeep, false, true), 3031, "DAO.Workspace", "Not a valid password.");
        DatabaseObject daKeep = OpenDaoPath(eng, accdbKeep, exclusive: false, readOnly: true, ";pwd=pwn");
        AssertQuerySingleScalar(daKeep, "SELECT COUNT(*) FROM T", 2);
        CloseDb(daKeep);

        string accdbDec = TempPath("q64-enc-decrypted.accdb");
        Ok(Method(eng, "CompactDatabase", accdbRekey, accdbDec, DbLangGeneral + ";pwd=", DbVersion120, ";pwd=pwn"));
        DatabaseObject daDec = OpenDaoPath(eng, accdbDec, exclusive: false, readOnly: true);
        AssertQuerySingleScalar(daDec, "SELECT COUNT(*) FROM T", 2);
        CloseDb(daDec);

        AssertDaoFailure(
            Method(eng, "CompactDatabase", accdbPath, TempPath("q64-enc-130-fail.accdb"), DbLangGeneral, 130, ";pwd=pwl"),
            3001,
            "DAO.DbEngine",
            "Invalid argument.");
        // 93a1983f9e.a1 call 78: Options=0 on encrypted 03 01 ACCDB succeeds, preserving Agile 03 01 encryption.
        string accdbZeroOpt = TempPath("q64-enc-opt0-ok.accdb");
        Ok(Method(eng, "CompactDatabase", accdbPath, accdbZeroOpt, DbLangGeneral, 0, ";pwd=pwl"));
        DatabaseObject daZeroOpt = OpenDaoPath(eng, accdbZeroOpt, exclusive: false, readOnly: true, ";pwd=pwl");
        AssertQuerySingleScalar(daZeroOpt, "SELECT COUNT(*) FROM T", 2);
        CloseDb(daZeroOpt);

        // Clear ACCDB password via NewPassword("pwl", "") and reopen without pwd.
        DatabaseObject daClr = OpenDaoPath(eng, accdbPath, exclusive: true, readOnly: false, ";pwd=pwl");
        Ok(Method(daClr, "NewPassword", "pwl", ""));
        CloseDb(daClr);
        DatabaseObject daPlainAgain = OpenDaoPath(eng, accdbPath, exclusive: false, readOnly: true);
        AssertQuerySingleScalar(daPlainAgain, "SELECT COUNT(*) FROM T", 2);
        CloseDb(daPlainAgain);

        // 4. ACCDB 14.0 (256) NewPassword("", "pw14").
        string accdb256 = TempPath("q64-enc-256.accdb");
        DatabaseObject d256 = CreateDb(eng, accdb256, DbLangGeneral, DbVersion140);
        Ok(Method(d256, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", 128));
        CloseDb(d256);

        DatabaseObject d256p = OpenDaoPath(eng, accdb256, exclusive: true, readOnly: false);
        Ok(Method(d256p, "NewPassword", "", "pw14"));
        CloseDb(d256p);

        AssertDaoFailure(Method(eng, "OpenDatabase", accdb256, false, true), 3031, "DAO.Workspace", "Not a valid password.");
        DatabaseObject d256Reopen = OpenDaoPath(eng, accdb256, exclusive: false, readOnly: true, ";pwd=pw14");
        CloseDb(d256Reopen);
    }

    [Fact]
    public void R_enc_ado_password_open_and_query_mdb_accdb()
    {
        DBEngineObject eng = OpenEngine();
        string mdbPwd = TempPath("ado-pwd.mdb");
        DatabaseObject dm = CreateDb(eng, mdbPwd, DbLangGeneral + ";pwd=secret1", DbVersion40);
        Ok(Method(dm, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, M TEXT(20))", 128));
        Ok(Method(dm, "Execute", "INSERT INTO T VALUES (1, 'alpha')", 128));
        Ok(Method(dm, "Execute", "INSERT INTO T VALUES (2, 'beta')", 128));
        CloseDb(dm);

        string accdbPwd = TempPath("ado-pwd.accdb");
        DatabaseObject da = CreateDb(eng, accdbPwd, DbLangGeneral + ";pwd=secret1", DbVersion120);
        Ok(Method(da, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, M TEXT(20))", 128));
        Ok(Method(da, "Execute", "INSERT INTO T VALUES (1, 'alpha')", 128));
        Ok(Method(da, "Execute", "INSERT INTO T VALUES (2, 'beta')", 128));
        CloseDb(da);

        foreach (string path in new[] { mdbPwd, accdbPwd })
        {
            // No password -> 0x80040E4D, "Not a valid password.", HelpContext 5003031, SQLState "3031", NativeError -124782449.
            DispatchObject cnNone = CreateAdoConnection();
            Ok(Put(cnNone, "Provider", "Microsoft.ACE.OLEDB.12.0"));
            DispatchObject propsNone = Recover<DispatchObject>(Ok(Get(cnNone, "Properties")));
            Ok(Put(Item(propsNone, "Data Source"), "Value", path));
            AssertAdoAuthFailure(cnNone, Method(cnNone, "Open"));

            // Wrong password -> same 0x80040E4D error.
            DispatchObject cnWrong = CreateAdoConnection();
            Ok(Put(cnWrong, "Provider", "Microsoft.ACE.OLEDB.12.0"));
            DispatchObject propsWrong = Recover<DispatchObject>(Ok(Get(cnWrong, "Properties")));
            Ok(Put(Item(propsWrong, "Data Source"), "Value", path));
            Ok(Put(Item(propsWrong, "Jet OLEDB:Database Password"), "Value", "wrong-pass"));
            AssertAdoAuthFailure(cnWrong, Method(cnWrong, "Open"));

            // Correct password -> opens cleanly and queries rows.
            DispatchObject cnOk = CreateAdoConnection();
            Ok(Put(cnOk, "Provider", "Microsoft.ACE.OLEDB.12.0"));
            DispatchObject propsOk = Recover<DispatchObject>(Ok(Get(cnOk, "Properties")));
            Ok(Put(Item(propsOk, "Data Source"), "Value", path));
            Ok(Put(Item(propsOk, "Jet OLEDB:Database Password"), "Value", "secret1"));
            Ok(Method(cnOk, "Open"));

            DispatchObject rs = Recover<DispatchObject>(Ok(Method(cnOk, "Execute", "SELECT COUNT(*) AS N, SUM(LEN(M)) AS LM FROM T")));
            DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Assert.Equal(2, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
            Assert.Equal(9.0, DoubleValue(Ok(Get(Item(flds, 1), "Value"))));
            Ok(Method(rs, "Close"));
            Ok(Method(cnOk, "Close"));
        }
    }

    [Fact]
    public void R_q64_dao_calc_multiprefix_3859_rollback_excl_and_shared()
    {
        DBEngineObject eng = OpenEngine();

        // 1. q64-calc-types.accdb: CTBool..CTDbl (7) succeed, then CTDate (DateAdd) -> 3859 rollback.
        string typesPath = TempPath("q64-calc-types.accdb");
        DatabaseObject db1 = CreateDb(eng, typesPath, DbLangGeneral, DbVersion120);
        DispatchObject tds1 = Recover<DispatchObject>(Ok(Get(db1, "TableDefs")));
        AppendSimpleCalcTable(db1, tds1, "CTBool", 1, "[A] > 0");
        AppendSimpleCalcTable(db1, tds1, "CTByte", 2, "[A] + 1");
        AppendSimpleCalcTable(db1, tds1, "CTInt", 3, "[A] * 2");
        AppendSimpleCalcTable(db1, tds1, "CTLong", 4, "[A] * 1000");
        AppendSimpleCalcTable(db1, tds1, "CTCur", 5, "[A] * 1.25");
        AppendSimpleCalcTable(db1, tds1, "CTSgl", 6, "[A] / 2");
        AppendSimpleCalcTable(db1, tds1, "CTDbl", 7, "[A] * 1.5");
        CloseDb(db1);

        DatabaseObject db1b = OpenDaoPath(eng, typesPath, exclusive: true, readOnly: false);
        DispatchObject tds1b = Recover<DispatchObject>(Ok(Get(db1b, "TableDefs")));
        CallResult ctDateRes = AppendSimpleCalcTableResult(db1b, tds1b, "CTDate", 8, "DateAdd('d', [A], #1/1/2000#)");
        AssertDaoFailure(
            ctDateRes,
            3859,
            "DAO.TableDef",
            "The expression DateAdd('d', [A], #1/1/2000#) cannot be used in a calculated column.");
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal(1, Int16Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Item(errs, 0);
        Assert.Equal(3859, Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal("DAO.TableDef", TextValue(Ok(Get(err0, "Source"))));

        AssertDaoFailure(
            Method(db1b, "Execute", "INSERT INTO CTDate (ID, A) VALUES (1, 5)", 128),
            3192,
            "DAO.Database");
        CloseDb(db1b);

        // 2. q64-calc-dep.accdb: exclusive CD (CStr) -> 3859 rollback, then exclusive CD6 (6-col LVAL prefix) -> 3859 + TAfter reuse.
        string depPath = TempPath("q64-calc-dep.accdb");
        CloseDb(CreateDb(eng, depPath, DbLangGeneral, DbVersion120));

        DatabaseObject db2b = OpenDaoPath(eng, depPath, exclusive: true, readOnly: false);
        DispatchObject tds2b = Recover<DispatchObject>(Ok(Get(db2b, "TableDefs")));
        DispatchObject tcd = Recover<DispatchObject>(Ok(Method(db2b, "CreateTableDef", "CD")));
        DispatchObject fcd = Recover<DispatchObject>(Ok(Get(tcd, "Fields")));
        Ok(Method(fcd, "Append", Recover<DispatchObject>(Ok(Method(tcd, "CreateField", "ID", 4)))));
        Ok(Method(fcd, "Append", Recover<DispatchObject>(Ok(Method(tcd, "CreateField", "A", 4)))));
        Ok(Method(fcd, "Append", Recover<DispatchObject>(Ok(Method(tcd, "CreateField", "B", 10, 20)))));
        DispatchObject fcdc = Recover<DispatchObject>(Ok(Method(tcd, "CreateField", "C", 10, 255)));
        Ok(Put(fcdc, "Expression", "[B] & '-' & CStr([A])"));
        Ok(Method(fcd, "Append", fcdc));
        AssertDaoFailure(
            Method(tds2b, "Append", tcd),
            3859,
            "DAO.TableDef",
            "The expression [B] & '-' & CStr([A]) cannot be used in a calculated column.");
        CloseDb(db2b);

        DatabaseObject db2c = OpenDaoPath(eng, depPath, exclusive: true, readOnly: false);
        DispatchObject tds2c = Recover<DispatchObject>(Ok(Get(db2c, "TableDefs")));
        CallResult cd6Res = AppendCd6Table(db2c, tds2c, "CD6");
        AssertDaoFailure(
            cd6Res,
            3859,
            "DAO.TableDef",
            "The expression DateAdd('d', [A], #1/1/2000#) cannot be used in a calculated column.");
        Ok(Method(db2c, "Execute", "CREATE TABLE TAfter (ID LONG CONSTRAINT PK_TAfter PRIMARY KEY, V TEXT(10))", 128));
        CloseDb(db2c);

        DatabaseObject db2r = OpenDaoPath(eng, depPath, exclusive: false, readOnly: true);
        DispatchObject tds2r = Recover<DispatchObject>(Ok(Get(db2r, "TableDefs")));
        Assert.Equal(6, Int16Value(Ok(Get(tds2r, "Count"))));
        Assert.Equal("TAfter", TextValue(Ok(Get(Item(tds2r, 5), "Name"))));
        CloseDb(db2r);

        // 3. q64-calc-dep-sh.accdb: shared CD6S -> 3859 rollback, TableDefs.Count remains 5.
        string depShPath = TempPath("q64-calc-dep-sh.accdb");
        CloseDb(CreateDb(eng, depShPath, DbLangGeneral, DbVersion120));

        DatabaseObject db3 = OpenDaoPath(eng, depShPath, exclusive: false, readOnly: false);
        DispatchObject tds3 = Recover<DispatchObject>(Ok(Get(db3, "TableDefs")));
        CallResult cd6ShRes = AppendCd6Table(db3, tds3, "CD6S");
        AssertDaoFailure(
            cd6ShRes,
            3859,
            "DAO.TableDef",
            "The expression DateAdd('d', [A], #1/1/2000#) cannot be used in a calculated column.");
        CloseDb(db3);

        DatabaseObject db3r = OpenDaoPath(eng, depShPath, exclusive: false, readOnly: true);
        DispatchObject tds3r = Recover<DispatchObject>(Ok(Get(db3r, "TableDefs")));
        Assert.Equal(5, Int16Value(Ok(Get(tds3r, "Count"))));
        CloseDb(db3r);
    }

    [Fact]
    public void R_q64_dao_fr_tp_rich_and_dup_append_shared()
    {
        DBEngineObject eng = OpenEngine();

        // 1. q64-sort3-fr.accdb: FR rows via Recordset + 7 multi-key ASC/DESC indexes (897d2eb44b.a1).
        string frPath = TempPath("q64-sort3-fr.accdb");
        DatabaseObject dfr = CreateDb(eng, frPath, DbLangGeneral, DbVersion120);
        Ok(Method(dfr, "Execute", "CREATE TABLE FR (ID LONG CONSTRAINT PK_FR PRIMARY KEY, K TEXT(20), N LONG, D DOUBLE)", 128));
        DispatchObject rsFr = Recover<DispatchObject>(Ok(Method(dfr, "OpenRecordset", "FR", 1)));
        DispatchObject rfrf = Recover<DispatchObject>(Ok(Get(rsFr, "Fields")));
        InsertFrRow(rsFr, rfrf, 1, DBNull.Value, DBNull.Value, DBNull.Value);
        InsertFrRow(rsFr, rfrf, 2, "", 0, 0.0);
        InsertFrRow(rsFr, rfrf, 3, "a", 256, 1.5);
        InsertFrRow(rsFr, rfrf, 4, "a", -1, -1.5);
        Ok(Method(rsFr, "Close"));
        CloseDb(dfr);

        DatabaseObject dfr2 = OpenDaoPath(eng, frPath, exclusive: false, readOnly: false);
        Ok(Method(dfr2, "Execute", "CREATE INDEX IX_FKN ON FR (K, N)", 128));
        Ok(Method(dfr2, "Execute", "CREATE INDEX IX_FNK ON FR (N, K)", 128));
        Ok(Method(dfr2, "Execute", "CREATE INDEX IX_FKdN ON FR (K DESC, N)", 128));
        Ok(Method(dfr2, "Execute", "CREATE INDEX IX_FKNd ON FR (K, N DESC)", 128));
        Ok(Method(dfr2, "Execute", "CREATE INDEX IX_FNdKd ON FR (N DESC, K DESC)", 128));
        Ok(Method(dfr2, "Execute", "CREATE INDEX IX_FKN3 ON FR (K, N, D)", 128));
        Ok(Method(dfr2, "Execute", "CREATE INDEX IX_FDK ON FR (D, K)", 128));
        CloseDb(dfr2);

        DatabaseObject dfrVerify = OpenDaoPath(eng, frPath, exclusive: false, readOnly: true);
        AssertQueryIds(dfrVerify, "SELECT ID FROM FR ORDER BY K, N", [1, 2, 4, 3]);
        AssertQueryIds(dfrVerify, "SELECT ID FROM FR ORDER BY D DESC, K", [3, 2, 4, 1]);
        CloseDb(dfrVerify);

        // 2. q64-create-props.accdb: TP draft + attached properties (897d2eb44b.a1).
        string tpPath = TempPath("q64-create-props.accdb");
        DatabaseObject dcp = CreateDb(eng, tpPath, DbLangGeneral, DbVersion120);
        DispatchObject tp = Recover<DispatchObject>(Ok(Method(dcp, "CreateTableDef", "TP")));
        DispatchObject tpf = Recover<DispatchObject>(Ok(Get(tp, "Fields")));

        DispatchObject tp1 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "ID", 4)));
        Ok(Put(tp1, "Attributes", 16));
        Ok(Method(tpf, "Append", tp1));

        DispatchObject tp2 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "TxtDef", 10, 20)));
        Ok(Put(tp2, "DefaultValue", "\"abc\""));
        Ok(Method(tpf, "Append", tp2));

        DispatchObject tp3 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "NumDef", 4)));
        Ok(Put(tp3, "DefaultValue", "5"));
        Ok(Method(tpf, "Append", tp3));

        DispatchObject tp4 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "Req", 10, 10)));
        Ok(Put(tp4, "Required", true));
        Ok(Method(tpf, "Append", tp4));

        DispatchObject tp5 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "ZLTrue", 10, 10)));
        Ok(Put(tp5, "AllowZeroLength", true));
        Ok(Method(tpf, "Append", tp5));

        DispatchObject tp6 = Recover<DispatchObject>(Ok(Method(tp, "CreateField", "ValFld", 4)));
        Ok(Put(tp6, "ValidationRule", "> 0"));
        Ok(Put(tp6, "ValidationText", "must be > 0"));
        Ok(Method(tpf, "Append", tp6));

        Ok(Method(Recover<DispatchObject>(Ok(Get(dcp, "TableDefs"))), "Append", tp));
        CloseDb(dcp);

        DatabaseObject dcp2 = OpenDaoPath(eng, tpPath, exclusive: false, readOnly: false);
        DispatchObject tpAttached = Item(Recover<DispatchObject>(Ok(Get(dcp2, "TableDefs"))), "TP");
        Ok(Put(tpAttached, "ValidationRule", "[NumDef] >= 0"));
        Ok(Put(tpAttached, "ValidationText", "bad row"));
        DispatchObject tblDescProp = Recover<DispatchObject>(Ok(Method(tpAttached, "CreateProperty", "Description", 10, "TP table")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(tpAttached, "Properties"))), "Append", tblDescProp));
        DispatchObject txtField = Item(Recover<DispatchObject>(Ok(Get(tpAttached, "Fields"))), "TxtDef");
        DispatchObject fldCapProp = Recover<DispatchObject>(Ok(Method(txtField, "CreateProperty", "Caption", 10, "Text Cap")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(txtField, "Properties"))), "Append", fldCapProp));
        CloseDb(dcp2);

        DatabaseObject dcp3 = OpenDaoPath(eng, tpPath, exclusive: false, readOnly: true);
        DispatchObject tpRead = Item(Recover<DispatchObject>(Ok(Get(dcp3, "TableDefs"))), "TP");
        Assert.Equal("[NumDef] >= 0", TextValue(Ok(Get(tpRead, "ValidationRule"))));
        Assert.Equal("bad row", TextValue(Ok(Get(tpRead, "ValidationText"))));
        Assert.Equal("TP table", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(tpRead, "Properties"))), "Description"), "Value"))));
        DispatchObject txtRead = Item(Recover<DispatchObject>(Ok(Get(tpRead, "Fields"))), "TxtDef");
        Assert.Equal("Text Cap", TextValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(txtRead, "Properties"))), "Caption"), "Value"))));
        CloseDb(dcp3);

        // 3. q64-rich.accdb & q64-rich.mdb: RelMain (256), Typed + TLong.Required = true (+ TDec 20 on ACCDB).
        foreach ((string name, int version, bool addDec) in new[]
        {
            ("q64-rich.accdb", DbVersion120, true),
            ("q64-rich.mdb", DbVersion40, false),
        })
        {
            string richPath = TempPath(name);
            DatabaseObject dr = CreateDb(eng, richPath, DbLangGeneral, version);
            Ok(Method(dr, "Execute", "CREATE TABLE Parent (ID LONG CONSTRAINT PK_Parent PRIMARY KEY, [Name] TEXT(30) NOT NULL, Qty LONG, [Value] DOUBLE)", 128));
            Ok(Method(dr, "Execute", "INSERT INTO Parent VALUES (1, 'one', 10, 1.5)", 128));
            Ok(Method(dr, "Execute", "CREATE TABLE Child (CID COUNTER CONSTRAINT PK_Child PRIMARY KEY, PID LONG, [Text] TEXT(10))", 128));
            Ok(Method(dr, "Execute", "INSERT INTO Child (PID, [Text]) VALUES (1, 'a')", 128));

            DispatchObject rel = Recover<DispatchObject>(Ok(Method(dr, "CreateRelation", "RelMain", "Parent", "Child", DbRelationUpdateCascade)));
            DispatchObject relFld = Recover<DispatchObject>(Ok(Method(rel, "CreateField", "ID")));
            Ok(Put(relFld, "ForeignName", "PID"));
            Ok(Method(Recover<DispatchObject>(Ok(Get(rel, "Fields"))), "Append", relFld));
            Ok(Method(Recover<DispatchObject>(Ok(Get(dr, "Relations"))), "Append", rel));
            CloseDb(dr);

            DatabaseObject dr2 = OpenDaoPath(eng, richPath, exclusive: false, readOnly: false);
            Ok(Method(dr2, "Execute", "CREATE TABLE Typed (ID LONG CONSTRAINT PK_Typed PRIMARY KEY, TLong LONG, TInt SHORT, TDouble DOUBLE)", 128));
            Ok(Method(dr2, "Execute", "INSERT INTO Typed VALUES (1, 42, 7, 2.5)", 128));
            DispatchObject typedTd = Item(Recover<DispatchObject>(Ok(Get(dr2, "TableDefs"))), "Typed");
            DispatchObject typedFields = Recover<DispatchObject>(Ok(Get(typedTd, "Fields")));
            if (addDec)
            {
                DispatchObject decFld = Recover<DispatchObject>(Ok(Method(typedTd, "CreateField", "TDec", 20)));
                Ok(Method(typedFields, "Append", decFld));
            }
            DispatchObject tLong = Item(typedFields, "TLong");
            Ok(Put(tLong, "Required", true));
            CloseDb(dr2);

            DatabaseObject dr3 = OpenDaoPath(eng, richPath, exclusive: false, readOnly: true);
            DispatchObject relRead = Item(Recover<DispatchObject>(Ok(Get(dr3, "Relations"))), "RelMain");
            Assert.Equal(DbRelationUpdateCascade, Int32Value(Ok(Get(relRead, "Attributes"))));
            DispatchObject typedRead = Item(Recover<DispatchObject>(Ok(Get(dr3, "TableDefs"))), "Typed");
            DispatchObject typedFldsRead = Recover<DispatchObject>(Ok(Get(typedRead, "Fields")));
            Assert.True(BoolValue(Ok(Get(Item(typedFldsRead, "TLong"), "Required"))));
            if (addDec)
            {
                Assert.Equal(20, Int16Value(Ok(Get(Item(typedFldsRead, "TDec"), "Type"))));
            }
            CloseDb(dr3);
        }

        // 4. Shared dup-append 3010: page 0 offset 3586 (0xE02) advances by +2 without modifying catalog/TDEF pages (ef2a588a15.a1).
        string dupPath = TempPath("dup-append-shared.accdb");
        DatabaseObject dDup1 = CreateDb(eng, dupPath, DbLangGeneral, DbVersion120);
        Ok(Method(dDup1, "Execute", "CREATE TABLE T (n LONG)", 128));
        CloseDb(dDup1);

        byte[] beforeDup = File.ReadAllBytes(dupPath);
        DatabaseObject dDup2 = OpenDaoPath(eng, dupPath, exclusive: false, readOnly: false);
        DispatchObject tdDup = Recover<DispatchObject>(Ok(Method(dDup2, "CreateTableDef", "T")));
        Ok(Method(Recover<DispatchObject>(Ok(Get(tdDup, "Fields"))), "Append", Recover<DispatchObject>(Ok(Method(tdDup, "CreateField", "n", 4)))));
        AssertDaoFailure(
            Method(Recover<DispatchObject>(Ok(Get(dDup2, "TableDefs"))), "Append", tdDup),
            3010,
            "DAO.TableDefs",
            "Table 'T' already exists.");
        CloseDb(dDup2);

        byte[] afterDup = File.ReadAllBytes(dupPath);
        Assert.Equal(beforeDup.Length, afterDup.Length);
        uint before0xE02 = BinaryPrimitives.ReadUInt32LittleEndian(beforeDup.AsSpan(0xE02, 4));
        uint after0xE02 = BinaryPrimitives.ReadUInt32LittleEndian(afterDup.AsSpan(0xE02, 4));
        Assert.Equal(before0xE02 + 2u, after0xE02);
        Assert.True(beforeDup.AsSpan(4096).SequenceEqual(afterDup.AsSpan(4096)));
    }

    [Fact]
    public void R_q64_sql_ddl_index_shapes_and_remaining_locale_field_pairs()
    {
        DBEngineObject eng = OpenEngine();

        // 1. 0x0809 (British): ae/æ, ss/ß, Fé/Fe\u0301 collide (3380); e/é distinct; IX_LU2(ß)/IX_LU3(Fe\u0301) bind.
        DatabaseObject dbLu = CreateDb(eng, TempPath("q64-fn-lu.accdb"), ";LANGID=0x0809;CP=1252;COUNTRY=0", DbVersion120);
        Assert.Equal(2057, Int32Value(Ok(Get(dbLu, "CollatingOrder"))));
        Ok(Method(dbLu, "Execute", "CREATE TABLE UQ2 (ID LONG CONSTRAINT PK_UQ2 PRIMARY KEY, K TEXT(40))", 128));
        Ok(Method(dbLu, "Execute", "CREATE UNIQUE INDEX UX_K ON UQ2 (K)", 128));
        Ok(Method(dbLu, "Execute", "CREATE TABLE UQD2 (ID LONG CONSTRAINT PK_UQD2 PRIMARY KEY, K TEXT(40))", 128));
        Ok(Method(dbLu, "Execute", "CREATE UNIQUE INDEX UX_KD ON UQD2 (K DESC)", 128));
        AssertDaoFailure(Method(dbLu, "Execute", "CREATE TABLE PLU1 (Aa LONG, aA TEXT(10))", 128), 3380, "DAO.Database", "Field 'aA' already exists in table 'PLU1'.");
        AssertDaoFailure(Method(dbLu, "Execute", "CREATE TABLE PLU2 (ae LONG, æ TEXT(10))", 128), 3380, "DAO.Database", "Field 'æ' already exists in table 'PLU2'.");
        AssertDaoFailure(Method(dbLu, "Execute", "CREATE TABLE PLU3 (ss LONG, ß TEXT(10))", 128), 3380, "DAO.Database", "Field 'ß' already exists in table 'PLU3'.");
        AssertDaoFailure(Method(dbLu, "Execute", "CREATE TABLE PLU4 (Fé LONG, Fe\u0301 TEXT(10))", 128), 3380, "DAO.Database", "Field 'Fe\u0301' already exists in table 'PLU4'.");
        Ok(Method(dbLu, "Execute", "CREATE TABLE PLU5 (e LONG, é TEXT(10))", 128));
        Ok(Method(dbLu, "Execute", "CREATE TABLE PLU_IX (ID LONG CONSTRAINT PK_PLUIX PRIMARY KEY, Aa LONG, ss LONG, Fé LONG)", 128));
        Ok(Method(dbLu, "Execute", "CREATE INDEX IX_LU1 ON PLU_IX (aa)", 128));
        Ok(Method(dbLu, "Execute", "CREATE INDEX IX_LU2 ON PLU_IX (ß)", 128));
        Ok(Method(dbLu, "Execute", "CREATE INDEX IX_LU3 ON PLU_IX (Fe\u0301)", 128));
        CloseDb(dbLu);

        // 2. 0x0427 (Lithuanian): y/Y collides; Baltic diacritics + i/y distinct; IX_LTY(i) / IX_LTC(c) -> 3409.
        DatabaseObject dbLt = CreateDb(eng, TempPath("q64-fn-lt.accdb"), ";LANGID=0x0427;CP=1257;COUNTRY=0", DbVersion120);
        foreach (string ddl in new[]
        {
            "CREATE TABLE PLT1 (i LONG, y TEXT(10))",
            "CREATE TABLE PLT2 (a LONG, ą TEXT(10))",
            "CREATE TABLE PLT3 (c LONG, č TEXT(10))",
            "CREATE TABLE PLT4 (e LONG, ę TEXT(10))",
            "CREATE TABLE PLT5 (e LONG, ė TEXT(10))",
            "CREATE TABLE PLT6 (s LONG, š TEXT(10))",
            "CREATE TABLE PLT7 (u LONG, ų TEXT(10))",
            "CREATE TABLE PLT8 (u LONG, ū TEXT(10))",
            "CREATE TABLE PLT9 (z LONG, ž TEXT(10))",
        })
        {
            Ok(Method(dbLt, "Execute", ddl, 128));
        }
        AssertDaoFailure(Method(dbLt, "Execute", "CREATE TABLE PLT10 (y LONG, Y TEXT(10))", 128), 3380, "DAO.Database", "Field 'Y' already exists in table 'PLT10'.");
        Ok(Method(dbLt, "Execute", "CREATE TABLE PLT_IX (ID LONG CONSTRAINT PK_PLTIX PRIMARY KEY, y LONG, č LONG)", 128));
        AssertDaoFailure(Method(dbLt, "Execute", "CREATE INDEX IX_LTY ON PLT_IX (i)", 128), 3409, "DAO.Database", "Invalid field definition 'i' in definition of index or relationship.");
        AssertDaoFailure(Method(dbLt, "Execute", "CREATE INDEX IX_LTC ON PLT_IX (c)", 128), 3409, "DAO.Database", "Invalid field definition 'c' in definition of index or relationship.");
        CloseDb(dbLt);

        // 3. 0x0405 (Czech): ch/CH, ss/ß collide; carons distinct; IX_CSCH(Ch) binds, IX_CSC(c) -> 3409.
        DatabaseObject dbCs = CreateDb(eng, TempPath("q64-fn-cs.accdb"), ";LANGID=0x0405;CP=1250;COUNTRY=0", DbVersion120);
        AssertDaoFailure(Method(dbCs, "Execute", "CREATE TABLE PCS1 (ch LONG, CH TEXT(10))", 128), 3380, "DAO.Database", "Field 'CH' already exists in table 'PCS1'.");
        foreach (string ddl in new[]
        {
            "CREATE TABLE PCS2 (c LONG, č TEXT(10))",
            "CREATE TABLE PCS3 (r LONG, ř TEXT(10))",
            "CREATE TABLE PCS4 (s LONG, š TEXT(10))",
            "CREATE TABLE PCS5 (z LONG, ž TEXT(10))",
            "CREATE TABLE PCS6 (u LONG, ů TEXT(10))",
            "CREATE TABLE PCS7 (e LONG, ě TEXT(10))",
            "CREATE TABLE PCS8 (d LONG, ď TEXT(10))",
            "CREATE TABLE PCS9 (t LONG, ť TEXT(10))",
            "CREATE TABLE PCS10 (n LONG, ň TEXT(10))",
        })
        {
            Ok(Method(dbCs, "Execute", ddl, 128));
        }
        AssertDaoFailure(Method(dbCs, "Execute", "CREATE TABLE PCS11 (ss LONG, ß TEXT(10))", 128), 3380, "DAO.Database", "Field 'ß' already exists in table 'PCS11'.");
        Ok(Method(dbCs, "Execute", "CREATE TABLE PCS_IX (ID LONG CONSTRAINT PK_PCSIX PRIMARY KEY, ch LONG, č LONG)", 128));
        Ok(Method(dbCs, "Execute", "CREATE INDEX IX_CSCH ON PCS_IX (Ch)", 128));
        AssertDaoFailure(Method(dbCs, "Execute", "CREATE INDEX IX_CSC ON PCS_IX (c)", 128), 3409, "DAO.Database", "Invalid field definition 'c' in definition of index or relationship.");
        CloseDb(dbCs);

        // 4. 0x0407 (German): o/ö, oe/ö, u/ü, ue/ü distinct; ae/Æ collides; IX_DEO(o) -> 3409, IX_DESS(ß) binds.
        DatabaseObject dbDe = CreateDb(eng, TempPath("q64-fn-de.accdb"), ";LANGID=0x0407;CP=1252;COUNTRY=0", DbVersion120);
        Ok(Method(dbDe, "Execute", "CREATE TABLE PDE4 (o LONG, ö TEXT(10))", 128));
        Ok(Method(dbDe, "Execute", "CREATE TABLE PDE5 (oe LONG, ö TEXT(10))", 128));
        Ok(Method(dbDe, "Execute", "CREATE TABLE PDE6 (u LONG, ü TEXT(10))", 128));
        Ok(Method(dbDe, "Execute", "CREATE TABLE PDE7 (ue LONG, ü TEXT(10))", 128));
        AssertDaoFailure(Method(dbDe, "Execute", "CREATE TABLE PDE8 (ae LONG, Æ TEXT(10))", 128), 3380, "DAO.Database", "Field 'Æ' already exists in table 'PDE8'.");
        Ok(Method(dbDe, "Execute", "CREATE TABLE PDE_IX (ID LONG CONSTRAINT PK_PDEIX PRIMARY KEY, ö LONG, ss LONG)", 128));
        AssertDaoFailure(Method(dbDe, "Execute", "CREATE INDEX IX_DEO ON PDE_IX (o)", 128), 3409, "DAO.Database", "Invalid field definition 'o' in definition of index or relationship.");
        Ok(Method(dbDe, "Execute", "CREATE INDEX IX_DESS ON PDE_IX (ß)", 128));
        CloseDb(dbDe);

        // 5. 0x041D (Swedish): v/w, a/å, a/ä, o/ö, y/ü distinct; ae/æ collides; IX_SVV(w)/IX_SVA(a) -> 3409.
        DatabaseObject dbSv = CreateDb(eng, TempPath("q64-fn-sv.accdb"), ";LANGID=0x041D;CP=1252;COUNTRY=0", DbVersion120);
        Ok(Method(dbSv, "Execute", "CREATE TABLE PSV1 (v LONG, w TEXT(10))", 128));
        Ok(Method(dbSv, "Execute", "CREATE TABLE PSV2 (a LONG, å TEXT(10))", 128));
        Ok(Method(dbSv, "Execute", "CREATE TABLE PSV3 (a LONG, ä TEXT(10))", 128));
        Ok(Method(dbSv, "Execute", "CREATE TABLE PSV4 (o LONG, ö TEXT(10))", 128));
        Ok(Method(dbSv, "Execute", "CREATE TABLE PSV5 (y LONG, ü TEXT(10))", 128));
        AssertDaoFailure(Method(dbSv, "Execute", "CREATE TABLE PSV6 (ae LONG, æ TEXT(10))", 128), 3380, "DAO.Database", "Field 'æ' already exists in table 'PSV6'.");
        Ok(Method(dbSv, "Execute", "CREATE TABLE PSV_IX (ID LONG CONSTRAINT PK_PSVIX PRIMARY KEY, v LONG, å LONG)", 128));
        AssertDaoFailure(Method(dbSv, "Execute", "CREATE INDEX IX_SVV ON PSV_IX (w)", 128), 3409, "DAO.Database", "Invalid field definition 'w' in definition of index or relationship.");
        AssertDaoFailure(Method(dbSv, "Execute", "CREATE INDEX IX_SVA ON PSV_IX (a)", 128), 3409, "DAO.Database", "Invalid field definition 'a' in definition of index or relationship.");
        CloseDb(dbSv);

        // 6. 0x040A (Spanish Modern): n/ñ distinct; ll/LL and ch/CH collide.
        DatabaseObject dbEs = CreateDb(eng, TempPath("q64-fn-es.accdb"), ";LANGID=0x040A;CP=1252;COUNTRY=0", DbVersion120);
        Ok(Method(dbEs, "Execute", "CREATE TABLE PES1 (n LONG, ñ TEXT(10))", 128));
        AssertDaoFailure(Method(dbEs, "Execute", "CREATE TABLE PES2 (ll LONG, LL TEXT(10))", 128), 3380, "DAO.Database", "Field 'LL' already exists in table 'PES2'.");
        AssertDaoFailure(Method(dbEs, "Execute", "CREATE TABLE PES3 (ch LONG, CH TEXT(10))", 128), 3380, "DAO.Database", "Field 'CH' already exists in table 'PES3'.");
        CloseDb(dbEs);

        // 7. q64-idx-shape.accdb & q64-idx-shape.mdb full DDL execution via COM DAO.
        DatabaseObject dixa = CreateDb(eng, TempPath("q64-idx-shape.accdb"), DbLangGeneral, DbVersion120);
        Ok(Method(dixa, "Execute", "CREATE TABLE Ix (ID LONG CONSTRAINT PK_Ix PRIMARY KEY, A LONG, B LONG, C LONG)", 128));
        Ok(Method(dixa, "Execute", "CREATE INDEX IX_ABC ON Ix (A, B DESC, C)", 128));
        Ok(Method(dixa, "Execute", "CREATE INDEX IX_MixDesc ON Ix (A DESC, B, C DESC)", 128));
        Ok(Method(dixa, "Execute", "CREATE UNIQUE INDEX UX_AB_IGN ON Ix (A DESC, B ASC) WITH IGNORE NULL", 128));
        Ok(Method(dixa, "Execute", "CREATE INDEX IX_C_DIS ON Ix (C DESC) WITH DISALLOW NULL", 128));
        Ok(Method(dixa, "Execute", "ALTER TABLE Ix ADD CONSTRAINT UQ_BC UNIQUE (B, C)", 128));
        Ok(Method(dixa, "Execute", "CREATE TABLE PA (ID LONG CONSTRAINT PK_PA PRIMARY KEY, K TEXT(10))", 128));
        Ok(Method(dixa, "Execute", "ALTER TABLE PA ADD CONSTRAINT UQ_PA_K UNIQUE (K)", 128));
        Ok(Method(dixa, "Execute", "CREATE TABLE CH (CID LONG CONSTRAINT PK_CH PRIMARY KEY, PID LONG)", 128));
        Ok(Method(dixa, "Execute", "ALTER TABLE CH ADD CONSTRAINT FK_CH FOREIGN KEY (PID) REFERENCES PA (ID)", 128));
        Ok(Method(dixa, "Execute", "ALTER TABLE CH ADD COLUMN D DOUBLE", 128));
        Ok(Method(dixa, "Execute", "CREATE INDEX IX_CHD ON CH (PID DESC, D ASC)", 128));
        CloseDb(dixa);

        DatabaseObject dixm = CreateDb(eng, TempPath("q64-idx-shape.mdb"), DbLangGeneral, DbVersion40);
        Ok(Method(dixm, "Execute", "CREATE TABLE Ix (ID LONG CONSTRAINT PK_Ix PRIMARY KEY, A LONG, B LONG, C LONG)", 128));
        Ok(Method(dixm, "Execute", "CREATE INDEX IX_ABC ON Ix (A, B DESC, C)", 128));
        Ok(Method(dixm, "Execute", "CREATE UNIQUE INDEX UX_AB_IGN ON Ix (A DESC, B ASC) WITH IGNORE NULL", 128));
        Ok(Method(dixm, "Execute", "CREATE INDEX IX_C_DIS ON Ix (C DESC) WITH DISALLOW NULL", 128));
        Ok(Method(dixm, "Execute", "ALTER TABLE Ix ADD CONSTRAINT UQ_BC UNIQUE (B, C)", 128));
        Ok(Method(dixm, "Execute", "CREATE TABLE PA (ID LONG CONSTRAINT PK_PA PRIMARY KEY, K TEXT(10))", 128));
        Ok(Method(dixm, "Execute", "CREATE TABLE CH (CID LONG CONSTRAINT PK_CH PRIMARY KEY, PID LONG)", 128));
        Ok(Method(dixm, "Execute", "ALTER TABLE CH ADD CONSTRAINT FK_CH FOREIGN KEY (PID) REFERENCES PA (ID)", 128));
        CloseDb(dixm);
    }

    private void AppendSimpleCalcTable(DatabaseObject db, DispatchObject tds, string name, int fieldType, string expr)
    {
        Ok(AppendSimpleCalcTableResult(db, tds, name, fieldType, expr));
    }

    private CallResult AppendSimpleCalcTableResult(DatabaseObject db, DispatchObject tds, string name, int fieldType, string expr)
    {
        DispatchObject td = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", name)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        Ok(Method(flds, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)))));
        Ok(Method(flds, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "A", 4)))));
        DispatchObject fc = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C", fieldType)));
        Ok(Put(fc, "Expression", expr));
        Ok(Method(flds, "Append", fc));
        return Method(tds, "Append", td);
    }

    private CallResult AppendCd6Table(DatabaseObject db, DispatchObject tds, string name)
    {
        DispatchObject td = Recover<DispatchObject>(Ok(Method(db, "CreateTableDef", name)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        Ok(Method(flds, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "ID", 4)))));
        Ok(Method(flds, "Append", Recover<DispatchObject>(Ok(Method(td, "CreateField", "A", 4)))));
        DispatchObject b1 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "B1", 10, 30)));
        Ok(Put(b1, "DefaultValue", "'default_alpha_value_1'"));
        Ok(Method(flds, "Append", b1));
        DispatchObject b2 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "B2", 10, 30)));
        Ok(Put(b2, "DefaultValue", "'default_beta_value_2'"));
        Ok(Method(flds, "Append", b2));
        DispatchObject b3 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "B3", 10, 30)));
        Ok(Put(b3, "DefaultValue", "'default_gamma_value_3'"));
        Ok(Method(flds, "Append", b3));
        DispatchObject b4 = Recover<DispatchObject>(Ok(Method(td, "CreateField", "B4", 10, 30)));
        Ok(Put(b4, "ValidationRule", "<>''"));
        Ok(Method(flds, "Append", b4));
        DispatchObject fc = Recover<DispatchObject>(Ok(Method(td, "CreateField", "C", 8)));
        Ok(Put(fc, "Expression", "DateAdd('d', [A], #1/1/2000#)"));
        Ok(Method(flds, "Append", fc));
        return Method(tds, "Append", td);
    }

    private void InsertFrRow(DispatchObject rs, DispatchObject fields, int id, object k, object n, object d)
    {
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(fields, "ID"), "Value", id));
        Ok(Put(Item(fields, "K"), "Value", k));
        Ok(Put(Item(fields, "N"), "Value", n));
        Ok(Put(Item(fields, "D"), "Value", d));
        Ok(Method(rs, "Update"));
    }

    private void AssertQueryIds(DatabaseObject db, string sql, int[] expectedIds)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject idFld = Item(flds, 0);
        var actual = new List<int>();
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            actual.Add(Int32Value(Ok(Get(idFld, "Value"))));
            Ok(Method(rs, "MoveNext"));
        }
        Ok(Method(rs, "Close"));
        Assert.Equal(expectedIds, actual);
    }

    private void AssertQuerySingleScalar(DatabaseObject db, string sql, int expected)
    {
        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", sql, DbOpenSnapshot)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        Assert.Equal(expected, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
        Ok(Method(rs, "Close"));
    }

    private void AssertAdoAuthFailure(DispatchObject cn, CallResult openRes)
    {
        Failure f = Fail(openRes);
        Assert.Equal(unchecked((int)0x80040E4D), f.Scode);
        Assert.Equal("Microsoft Access Database Engine", f.Source);
        Assert.Equal("Not a valid password.", f.Description);
        Assert.Equal(5003031, f.HelpContext);

        DispatchObject errs = Recover<DispatchObject>(Ok(Get(cn, "Errors")));
        Assert.Equal(1, Int32Value(Ok(Get(errs, "Count"))));
        DispatchObject err0 = Item(errs, 0);
        Assert.Equal(-2147217843, Int32Value(Ok(Get(err0, "Number"))));
        Assert.Equal("Not a valid password.", TextValue(Ok(Get(err0, "Description"))));
        Assert.Equal("3031", TextValue(Ok(Get(err0, "SQLState"))));
        Assert.Equal(-124782449, Int32Value(Ok(Get(err0, "NativeError"))));

        Failure execClosed = Fail(Method(cn, "Execute", "SELECT COUNT(*) FROM T"));
        Assert.Equal(unchecked((int)0x800A0E78), execClosed.Scode);
    }

    private static void AssertDaoFailure(CallResult result, int number, string source, string? description = null)
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(number, f.Number);
        Assert.Equal(source, f.Source);
        if (description is not null)
        {
            Assert.Equal(description, f.Description);
        }
    }

    private string TempPath(string fileName) => Path.Combine(_dir, fileName);

    private DBEngineObject OpenEngine()
    {
        nint ptr;
        Assert.Equal(0, DBEngineObject.Create(_daoEngine.Binding, 0, NativeRoute.IidIDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<DBEngineObject>(ptr);
    }

    private DatabaseObject CreateDb(DBEngineObject eng, string path, string locale, int option)
    {
        DatabaseObject db = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, locale, option)));
        _databases.Add(db);
        return db;
    }

    private DatabaseObject OpenDaoPath(DBEngineObject eng, string path, bool exclusive, bool readOnly, string? connect = null)
    {
        DatabaseObject db = connect is null
            ? Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, exclusive, readOnly)))
            : Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", path, exclusive, readOnly, connect)));
        _databases.Add(db);
        return db;
    }

    private void CloseDb(DatabaseObject db)
    {
        Ok(Method(db, "Close"));
        _databases.Remove(db);
    }

    private DispatchObject CreateAdoConnection()
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, ConnectionObject.Create(_adoBinding, 0, ComIids.IDispatch, &ptr));
        _held.Add(ptr);
        return ComObject.Recover<DispatchObject>(ptr);
    }

    private DispatchObject Item(DispatchObject collection, object key) =>
        Recover<DispatchObject>(Ok(Get(collection, "Item", key)));

    private CallResult Method(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.Method, args);

    private CallResult Get(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyGet, args);

    private CallResult Put(DispatchObject target, string member, params object?[] args) =>
        Call(target, member, InvokeKind.PropertyPut, args);

    private CallResult Call(DispatchObject target, string member, InvokeKind kind, params object?[] args)
    {
        MemberDecl decl = target.Declaration.Member(member, kind);
        nint[] cells = new nint[decl.Parameters.Count];
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is not null)
            {
                cells[i] = AllocArg(args[i]);
            }
        }
        return target.Run(decl, cells);
    }

    private nint AllocArg(object? value)
    {
        var cell = (NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(NativeVariant));
        _cells.Add((nint)cell);
        switch (value)
        {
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

    private T Recover<T>(CallResult result) where T : ComObject
    {
        Assert.True(result.HasScalar && (VarType)result.Scalar.Vt == VarType.Dispatch, result.Failure?.Description);
        T obj = ComObject.Recover<T>(result.Scalar.Pointer);
        _held.Add(result.Scalar.Pointer);
        return obj;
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

    private static string TextValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bstr, (VarType)v.Vt);
        string text = Marshal.PtrToStringBSTR(v.Pointer);
        result.ReleaseUntaken();
        return text;
    }

    private static short Int16Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I2, (VarType)v.Vt);
        short val = unchecked((short)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static int Int32Value(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.I4, (VarType)v.Vt);
        int val = unchecked((int)v.Int64);
        result.ReleaseUntaken();
        return val;
    }

    private static double DoubleValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.R8, (VarType)v.Vt);
        double val = v.Double;
        result.ReleaseUntaken();
        return val;
    }

    private static bool BoolValue(CallResult result)
    {
        NativeVariant v = result.HasScalar ? result.Scalar : *result.Value!.Pointer;
        Assert.Equal(VarType.Bool, (VarType)v.Vt);
        bool val = unchecked((short)v.Int64) != 0;
        result.ReleaseUntaken();
        return val;
    }

    [Fact]
    public void OpenDatabase_with_vt_null_connect_succeeds_like_empty()
    {
        // Regression guard for evidence/r-fix-wire-ado/opt-opendatabase-connect-null.
        DBEngineObject eng = OpenEngine();
        string accdbPath = TempPath("open-null-connect.accdb");
        DatabaseObject created = CreateDb(eng, accdbPath, DbLangGeneral, DbVersion120);
        Ok(Method(created, "Close"));

        DatabaseObject opened = Recover<DatabaseObject>(Ok(Method(eng, "OpenDatabase", accdbPath, null, null, DBNull.Value)));
        Assert.True(BoolValue(Ok(Get(opened, "Updatable"))));
        Ok(Method(opened, "Close"));
    }
}
