using System.IO;
using CalcDb.Catalog;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Foundation;
using CalcDb.Storage;
using CalcDb.Storage.Windows;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 181 Track 2 managed COM tests covering:
/// <list type="bullet">
/// <item><c>dbAttachExclusive</c> (<c>65536 = 0x00010000</c>) DAO <c>CreateTableDef</c> / <c>TableDefs.Append</c>
/// pass-through and exclusive linked-source open holding OS <c>FileShare.None</c> until host <c>Database.Close()</c>
/// (<c>evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb</c> <c>316ee3e8e7.a1</c>
/// calls 3–51; <c>evidence/r-def-cat-txn/link-xproc-attach-exclusive-source</c> <c>1280b0fb68.a1</c>).</item>
/// <item><c>Relations.Append(rel)</c> followed by <c>Relations.Refresh()</c> and <c>Relations.Item(0)</c> COM object
/// identity reuse on ACCDB and Jet 4 MDB
/// (<c>evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb</c> <c>73424e6a1c.a1</c>
/// calls 34–46 ACCDB, calls 172–184 MDB).</item>
/// <item><c>r-lock-1-2</c> alias path casing and canonicalization for <c>Database.Name</c> and DAO <c>3045</c>
/// (<c>evidence/r-lock-1-2/accdb-alias-inproc-upper</c> <c>1357241a98.a1</c> calls 4, 11, 18, 25, 32;
/// <c>evidence/r-lock-1-2/mdb-alias-inproc-upper</c> <c>5bf781ab53.a1</c> calls 4, 11, 18, 25, 32;
/// <c>evidence/r-lock-1-2/accdb-alias-xproc-dot</c> <c>8866fe5ffa.a1</c> b:3;
/// <c>evidence/r-lock-1-2/accdb-alias-xproc-slashes</c> <c>36143a6fb9.a1</c> b:3;
/// <c>evidence/r-lock-1-2/accdb-alias-xproc-upper</c> <c>50c89c651f.a1</c> b:3;
/// <c>evidence/r-lock-1-2/mdb-alias-xproc-upper</c> <c>2b684a9763.a1</c> b:3).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave181ComAttachExclusiveRelationIdentityAndAliasTests : ComManagedTestBase
{
    private const int DbAttachExclusive = 65536;
    private const int DbAttachedTableExclusive = 0x40010000; // 1073807360 = dbAttachedTable | dbAttachExclusive
    private const int DbFailOnError = 128;
    private const int HResultSharingViolation = unchecked((int)0x80070020); // Win32 ERROR_SHARING_VIOLATION (32)

    [Fact]
    public void AttachExclusive_CreateTableDef_Append_And_Readback_Matches_R_q98_316ee3e8e7()
    {
        // Replays evidence/r-q98-ready-gate/link-attachexclusive-and-excl-drop-complex-null-lvprop-accdb
        // (316ee3e8e7.a1 calls 3-51) for both reopened-exclusive and direct CreateDatabase hosts.
        string dir = CreateTempDir("calcdb-w181-attachexcl-");
        string srcPath = Path.Combine(dir, "q98-link-src.accdb");
        string hostPath = Path.Combine(dir, "q98-link-host.accdb");
        string hostCreateDbPath = Path.Combine(dir, "q98-link-host-createdb.accdb");

        DBEngineObject eng = CreateDaoEngine(fresh: true);

        DatabaseObject lsrc = CreateDaoDatabase(srcPath, DbVersion120, engine: eng);
        Ok(Method(lsrc, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, S TEXT(20))", DbFailOnError));
        Ok(Method(lsrc, "Execute", "INSERT INTO T (ID, V, S) VALUES (1, 10, 's1')", DbFailOnError));
        Ok(Method(lsrc, "Execute", "INSERT INTO T (ID, V, S) VALUES (2, 20, 's2')", DbFailOnError));
        Ok(Method(lsrc, "Close"));

        // Case 1: Reopened exclusive host (calls 9-33).
        DatabaseObject lh0 = CreateDaoDatabase(hostPath, DbVersion120, engine: eng);
        Ok(Method(lh0, "Close"));

        DatabaseObject lh1 = OpenDaoPath(hostPath, exclusive: true, readOnly: false, engine: eng);
        string connect = $";DATABASE={srcPath}";
        NewTableDefObject lk1 = Recover<NewTableDefObject>(Ok(Method(lh1, "CreateTableDef", "LK", DbAttachExclusive, "T", connect)));
        DispatchObject lhts1 = Recover<DispatchObject>(Ok(Get(lh1, "TableDefs")));
        Ok(Method(lhts1, "Append", lk1));
        Assert.Equal(DbAttachedTableExclusive, Int32Value(Ok(Get(lk1, "Attributes"))));
        Assert.False(BoolValue(Ok(Get(lk1, "Updatable"))));

        DispatchObject lk1r = Item(lhts1, "LK");
        Assert.Equal("LK", TextValue(Ok(Get(lk1r, "Name"))));
        Assert.Equal(DbAttachedTableExclusive, Int32Value(Ok(Get(lk1r, "Attributes"))));
        Assert.Equal(connect, TextValue(Ok(Get(lk1r, "Connect"))));
        Assert.Equal("T", TextValue(Ok(Get(lk1r, "SourceTableName"))));
        Assert.False(BoolValue(Ok(Get(lk1r, "Updatable"))));

        DispatchObject lrs1 = Recover<DispatchObject>(Ok(Method(lh1, "OpenRecordset", "SELECT * FROM LK ORDER BY ID", DbOpenSnapshot)));
        List<(int Id, int V, string S)> rows = ReadIdVS(lrs1);
        Assert.Equal([(1, 10, "s1"), (2, 20, "s2")], rows);
        Ok(Method(lrs1, "Close"));
        Ok(Method(lh1, "Close"));

        // Case 2: Direct CreateDatabase host (calls 39-50).
        DatabaseObject lhc = CreateDaoDatabase(hostCreateDbPath, DbVersion120, engine: eng);
        NewTableDefObject lkc = Recover<NewTableDefObject>(Ok(Method(lhc, "CreateTableDef", "LK", DbAttachExclusive, "T", connect)));
        DispatchObject lhtsc = Recover<DispatchObject>(Ok(Get(lhc, "TableDefs")));
        Ok(Method(lhtsc, "Append", lkc));

        DispatchObject lkcr = Item(lhtsc, "LK");
        Assert.Equal(DbAttachedTableExclusive, Int32Value(Ok(Get(lkcr, "Attributes"))));
        Assert.Equal(connect, TextValue(Ok(Get(lkcr, "Connect"))));
        Assert.Equal("T", TextValue(Ok(Get(lkcr, "SourceTableName"))));
        Assert.False(BoolValue(Ok(Get(lkcr, "Updatable"))));
        Ok(Method(lhc, "Close"));

        // Verify persisted MSysObjects.Flags == 0x40200000 on reopen.
        DatabaseObject verify = OpenDaoPath(hostPath, exclusive: false, readOnly: true, engine: eng);
        CatalogEntry? persistedLk = verify.Catalog.Entries.FirstOrDefault(e => e.Type == 6 && string.Equals(e.Name, "LK", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(persistedLk);
        Assert.Equal(0x40200000, persistedLk!.Flags);
        Ok(Method(verify, "Close"));
    }

    [Fact]
    public void AttachExclusive_Holds_Exclusive_Os_And_Dao_Lock_Until_Host_Close_Matches_1280b0fb68()
    {
        // Replays evidence/r-def-cat-txn/link-xproc-attach-exclusive-source (1280b0fb68.a1):
        // Participant A creates LK with dbAttachExclusive (65536), queries SELECT * FROM LK ORDER BY ID,
        // and holds the linked source exclusively (no .laccdb, OS FileShare.None -> Win32 32,
        // Participant B OpenDatabase RO & RW -> DAO 3045) until Participant A closes its host Database.
        string dir = CreateTempDir("calcdb-w181-attachexcl-xproc-");
        string srcPath = Path.Combine(dir, "r-def-cat-txn-lksrc-accdb.accdb");
        string hostPath = Path.Combine(dir, "r-def-cat-txn-link-ex-host.accdb");
        string srcLockPath = LockFile.PathFor(srcPath, isJet4: false);

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);

        DatabaseObject setup = CreateDaoDatabase(srcPath, DbVersion120, engine: engA);
        Ok(Method(setup, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG, S TEXT(20))", DbFailOnError));
        for (int i = 1; i <= 5; i++)
        {
            Ok(Method(setup, "Execute", $"INSERT INTO T (ID, V, S) VALUES ({i}, {i * 10}, 's{i}')", DbFailOnError));
        }
        Ok(Method(setup, "Close"));

        // Participant A creates host, appends LK with dbAttachExclusive (65536), and reads LK.
        DatabaseObject dbA = CreateDaoDatabase(hostPath, DbVersion120, engine: engA);
        NewTableDefObject lk = Recover<NewTableDefObject>(Ok(Method(dbA, "CreateTableDef", "LK", DbAttachExclusive, "T", $";DATABASE={srcPath}")));
        DispatchObject tdsA = Recover<DispatchObject>(Ok(Get(dbA, "TableDefs")));
        Ok(Method(tdsA, "Append", lk));

        DispatchObject r1 = Recover<DispatchObject>(Ok(Method(dbA, "OpenRecordset", "SELECT * FROM LK ORDER BY ID", DbOpenSnapshot)));
        List<(int Id, int V, string S)> rows = ReadIdVS(r1);
        Assert.Equal([(1, 10, "s1"), (2, 20, "s2"), (3, 30, "s3"), (4, 40, "s4"), (5, 50, "s5")], rows);

        // Exclusive linked open must NOT create a .laccdb lock file on lksrc.
        Assert.False(File.Exists(srcLockPath));

        // Participant B: OpenDatabase(lksrc, Exclusive=False, ReadOnly=True) -> DAO 3045 (b:3).
        Failure roFail = Fail(Method(engB, "OpenDatabase", srcPath, false, true));
        AssertDaoFailureExact(roFail, 3045, "DAO.Workspace", DaoErrors.FileAlreadyInUse(srcPath), "jeterr40.chm", 5003045, publishesErrorInfo: false);

        // Participant B: OpenDatabase(lksrc, Exclusive=False, ReadOnly=False) -> DAO 3045 (b:12).
        Failure rwFail = Fail(Method(engB, "OpenDatabase", srcPath, false, false));
        AssertDaoFailureExact(rwFail, 3045, "DAO.Workspace", DaoErrors.FileAlreadyInUse(srcPath), "jeterr40.chm", 5003045, publishesErrorInfo: false);

        // Participant B native open (GENERIC_READ, FILE_SHARE_READ = 1) -> Win32 error 32 ERROR_SHARING_VIOLATION (b:21).
        IOException shareEx = Assert.Throws<IOException>(() =>
        {
            using FileStream _ = new(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        });
        Assert.Equal(HResultSharingViolation, shareEx.HResult);

        // Closing r1 alone still retains the exclusive linked session on dbA until dbA.Close().
        Ok(Method(r1, "Close"));
        Failure stillLocked = Fail(Method(engB, "OpenDatabase", srcPath, false, false));
        Assert.Equal(3045, stillLocked.Number);

        // Participant A closes host Database -> exclusive lock on lksrc is released.
        Ok(Method(dbA, "Close"));

        // Participant B now succeeds (b:25, b:29, b:34).
        DatabaseObject d2 = OpenDaoPath(srcPath, exclusive: false, readOnly: false, engine: engB);
        DispatchObject c2 = Recover<DispatchObject>(Ok(Method(d2, "OpenRecordset", "SELECT COUNT(*) FROM T", DbOpenSnapshot)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(c2, "Fields")));
        Assert.Equal(5, Int32Value(Ok(Get(Item(flds, 0), "Value"))));
        Ok(Method(c2, "Close"));
        Ok(Method(d2, "Close"));

        using (FileStream n2 = new(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.True(n2.Length > 0);
        }
    }

    [Fact]
    public void AttachExclusive_Unrecorded_Neighbours_Refuse_By_Name()
    {
        string dir = CreateTempDir("calcdb-w181-attachexcl-neg-");
        string srcPath = Path.Combine(dir, "src.accdb");
        string hostPath = Path.Combine(dir, "host.accdb");
        string mdbHostPath = Path.Combine(dir, "host.mdb");

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject src = CreateDaoDatabase(srcPath, DbVersion120, engine: eng);
        Ok(Method(src, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", DbFailOnError));
        Ok(Method(src, "Close"));

        // 1. Local table with draft Attributes = dbAttachExclusive -> NotModelled.LocalTableDefDraftAttributes.
        DatabaseObject host = CreateDaoDatabase(hostPath, DbVersion120, engine: eng);
        NewTableDefObject localDraft = Recover<NewTableDefObject>(Ok(Method(host, "CreateTableDef", "LocalExcl", DbAttachExclusive)));
        DispatchObject localFields = Recover<DispatchObject>(Ok(Get(localDraft, "Fields")));
        DispatchObject idField = Recover<DispatchObject>(Ok(Method(localDraft, "CreateField", "ID", 4)));
        Ok(Method(localFields, "Append", idField));
        DispatchObject tds = Recover<DispatchObject>(Ok(Get(host, "TableDefs")));
        Failure localFail = Fail(Method(tds, "Append", localDraft));
        Assert.Equal(FailureKind.NotModelled, localFail.Kind);
        Assert.StartsWith("NotModelled.LocalTableDefDraftAttributes:", localFail.Description, StringComparison.Ordinal);

        // 2. dbAttachExclusive combined with PWD= -> NotModelled.LinkedTableDefAttachExclusiveWithPassword.
        NewTableDefObject pwdDraft = Recover<NewTableDefObject>(Ok(Method(host, "CreateTableDef", "LKPwd", DbAttachExclusive, "T", $";DATABASE={srcPath};PWD=secret")));
        Failure pwdFail = Fail(Method(tds, "Append", pwdDraft));
        Assert.Equal(FailureKind.NotModelled, pwdFail.Kind);
        Assert.StartsWith("NotModelled.LinkedTableDefAttachExclusiveWithPassword:", pwdFail.Description, StringComparison.Ordinal);

        // 3. Valid dbAttachExclusive link on exclusive ACCDB, then query via ADO -> NotModelled.AttachExclusiveLinkedTable.
        NewTableDefObject validLk = Recover<NewTableDefObject>(Ok(Method(host, "CreateTableDef", "LK", DbAttachExclusive, "T", $";DATABASE={srcPath}")));
        Ok(Method(tds, "Append", validLk));
        Ok(Method(host, "Close"));

        ConnectionObject adoConn = CreateAdoConnection();
        Ok(Method(adoConn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={hostPath};"));
        Failure adoFail = Fail(Method(adoConn, "Execute", "SELECT * FROM LK"));
        Assert.Equal(FailureKind.NotModelled, adoFail.Kind);
        Assert.StartsWith("NotModelled.AttachExclusiveLinkedTable:", adoFail.Description, StringComparison.Ordinal);
        Ok(Method(adoConn, "Close"));

        // 4. dbAttachExclusive on Jet 4 MDB -> refused honestly (not written).
        DatabaseObject mdbHost = CreateDaoDatabase(mdbHostPath, DbVersion40, engine: eng);
        NewTableDefObject mdbLk = Recover<NewTableDefObject>(Ok(Method(mdbHost, "CreateTableDef", "LK", DbAttachExclusive, "T", $";DATABASE={srcPath}")));
        DispatchObject mdbTds = Recover<DispatchObject>(Ok(Get(mdbHost, "TableDefs")));
        Failure mdbFail = Fail(Method(mdbTds, "Append", mdbLk));
        Assert.Equal(FailureKind.Dao, mdbFail.Kind);
        Assert.Equal(3845, mdbFail.Number); // MDB host cannot link ACCDB source
        Ok(Method(mdbHost, "Close"));
    }

    [Theory]
    [InlineData("rel-ident.accdb", DbVersion120)]
    [InlineData("rel-ident.mdb", DbVersion40)]
    public void Relations_Append_Refresh_Item0_Reuses_Appended_Com_Identity_Matches_73424e6a1c(string fileName, int version)
    {
        // Replays evidence/r-q98-ready-gate/excl-dao-relations-append-3368-rollback-kept-pages-accdb-mdb
        // (73424e6a1c.a1 calls 34-46 ACCDB, calls 172-184 MDB):
        // CreateRelation("R_1", "P_Long", "F", 0) -> Fields.Append -> Relations.Append(u11) -> Relations.Refresh()
        // -> Relations.Item(0) returns the exact same COM object identity u11.
        string dir = CreateTempDir("calcdb-w181-rel-ident-");
        string path = Path.Combine(dir, fileName);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db0 = CreateDaoDatabase(path, version, engine: eng);
        Ok(Method(db0, "Execute", "CREATE TABLE P_Long (ID LONG CONSTRAINT PK_PL PRIMARY KEY)", DbFailOnError));
        Ok(Method(db0, "Execute", "CREATE TABLE F (ID LONG CONSTRAINT PK_F PRIMARY KEY, L LONG, I SHORT, T10 TEXT(10))", DbFailOnError));
        Ok(Method(db0, "Close"));

        DatabaseObject db = OpenDaoPath(path, exclusive: true, readOnly: false, engine: eng);
        NewRelationObject ar2 = Recover<NewRelationObject>(Ok(Method(db, "CreateRelation", "R_1", "P_Long", "F", 0)));
        NewRelationFieldObject arf2 = Recover<NewRelationFieldObject>(Ok(Method(ar2, "CreateField", "ID")));
        Ok(Put(arf2, "ForeignName", "L"));
        NewRelationFieldsObject arfs2 = Recover<NewRelationFieldsObject>(Ok(Get(ar2, "Fields")));
        Ok(Method(arfs2, "Append", arf2));

        DispatchObject arels2 = Recover<DispatchObject>(Ok(Get(db, "Relations")));
        Ok(Method(arels2, "Append", ar2));
        Ok(Method(arels2, "Refresh"));
        Assert.Equal((short)1, Int16Value(Ok(Get(arels2, "Count"))));

        // Item(0) and Item("R_1") must return the exact appended COM identity ar2.
        DispatchObject ar2c = Item(arels2, 0);
        DispatchObject ar2ByName = Item(arels2, "R_1");
        Assert.Same(ar2, ar2c);
        Assert.Same(ar2, ar2ByName);
        Assert.Equal("R_1", TextValue(Ok(Get(ar2c, "Name"))));
        Assert.Equal("P_Long", TextValue(Ok(Get(ar2c, "Table"))));
        Assert.Equal("F", TextValue(Ok(Get(ar2c, "ForeignTable"))));
        Assert.Equal(0, Int32Value(Ok(Get(ar2c, "Attributes"))));

        // Attached relation members work through the reused wrapper.
        DispatchObject relProps = Recover<DispatchObject>(Ok(Get(ar2c, "Properties")));
        Assert.Equal((short)5, Int16Value(Ok(Get(relProps, "Count"))));
        Failure partialFail = Fail(Get(ar2c, "PartialReplica"));
        Assert.Equal(3032, partialFail.Number);
        DispatchObject attachedFields = Recover<DispatchObject>(Ok(Get(ar2c, "Fields")));
        Assert.Equal((short)1, Int16Value(Ok(Get(attachedFields, "Count"))));

        // Negative boundaries: re-appending attached Relation or mutating its draft Fields refuse by name.
        Failure reappendFail = Fail(Method(arels2, "Append", ar2));
        Assert.Equal(FailureKind.NotModelled, reappendFail.Kind);
        Assert.StartsWith("NotModelled.RelationsReappendAttached:", reappendFail.Description, StringComparison.Ordinal);

        NewRelationFieldObject extraField = new(ar2, "ID");
        try
        {
            Failure appendDraftFieldFail = Fail(Method(arfs2, "Append", extraField));
            Assert.Equal(FailureKind.NotModelled, appendDraftFieldFail.Kind);
            Assert.StartsWith("NotModelled.AttachedRelationFieldsAppend:", appendDraftFieldFail.Description, StringComparison.Ordinal);
        }
        finally
        {
            extraField.Release();
        }

        Ok(Method(db, "Close"));

        // Separate shared DB (where Relations.Delete is recorded) to verify Append -> Refresh -> Item(0) identity reuse -> Delete invalidates held wrapper (3420).
        string sharedPath = Path.Combine(dir, "shared-" + fileName);
        DatabaseObject sharedSeed = CreateDaoDatabase(sharedPath, version, engine: eng);
        Ok(Method(sharedSeed, "Execute", "CREATE TABLE P_Long (ID LONG CONSTRAINT PK_PL PRIMARY KEY)", DbFailOnError));
        Ok(Method(sharedSeed, "Execute", "CREATE TABLE F (ID LONG CONSTRAINT PK_F PRIMARY KEY, L LONG)", DbFailOnError));
        Ok(Method(sharedSeed, "Close"));

        DatabaseObject sharedDb = OpenDaoPath(sharedPath, exclusive: false, readOnly: false, engine: eng);
        DispatchObject sharedRels = Recover<DispatchObject>(Ok(Get(sharedDb, "Relations")));

        NewRelationObject sr = Recover<NewRelationObject>(Ok(Method(sharedDb, "CreateRelation", "R_Shared", "P_Long", "F", 0)));
        NewRelationFieldObject srf = Recover<NewRelationFieldObject>(Ok(Method(sr, "CreateField", "ID")));
        Ok(Put(srf, "ForeignName", "L"));
        NewRelationFieldsObject srfs = Recover<NewRelationFieldsObject>(Ok(Get(sr, "Fields")));
        Ok(Method(srfs, "Append", srf));
        Ok(Method(sharedRels, "Append", sr));
        Ok(Method(sharedRels, "Refresh"));
        Assert.Same(sr, Item(sharedRels, 0));

        Ok(Method(sharedRels, "Delete", "R_Shared"));
        Failure deletedFail = Fail(Get(sr, "Name"));
        Assert.Equal(3420, deletedFail.Number);

        // Gate 4 Major #1 regression guard: releasing a draft/appended NewRelationObject while retaining its
        // pre-Append NewRelationFieldsObject marks it final-released so retained Fields immediately fails 3420.
        NewRelationObject tempRel = new(sharedDb, "R_Orphaned", "P_Long", "F", 0);
        NewRelationFieldsObject retainedFields = Recover<NewRelationFieldsObject>(Ok(Get(tempRel, "Fields")));
        tempRel.Release();
        Assert.Equal(3420, Fail(Get(retainedFields, "Count")).Number);

        Ok(Method(sharedDb, "Close"));
    }

    [Theory]
    [InlineData("r-lock-1-2-accdb.accdb", DbVersion120)]
    [InlineData("r-lock-1-2-mdb.mdb", DbVersion40)]
    public void Alias_Inproc_Upper_Preserves_Dir_Casing_And_Resolves_OnDisk_Filename_Matches_R_lock_1_2(string fileName, int version)
    {
        // Replays evidence/r-lock-1-2/accdb-alias-inproc-upper (1357241a98.a1 calls 4, 11, 18, 22-25, 32)
        // and evidence/r-lock-1-2/mdb-alias-inproc-upper (5bf781ab53.a1 calls 4, 11, 18, 22-25, 32).
        string dir = CreateTempDir("calcdb-w181-alias-upper-");
        string inputsDir = Path.Combine(dir, "inputs");
        Directory.CreateDirectory(inputsDir);
        string normalPath = Path.Combine(inputsDir, fileName);
        string upperPath = normalPath.ToUpperInvariant();
        string expectedFreshUpperName = Path.Combine(inputsDir.ToUpperInvariant(), fileName);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject seed = CreateDaoDatabase(normalPath, version, engine: eng);
        Ok(Method(seed, "Close"));

        // Call 4: d1 opens normalPath exclusively; call 11: d2 joins with ALL-UPPERCASE path.
        // Call 18: d2.Name returns d1's already-open pooled path casing.
        DatabaseObject d1 = OpenDaoPath(normalPath, exclusive: true, readOnly: false, engine: eng);
        DatabaseObject d2 = OpenDaoPath(upperPath, exclusive: false, readOnly: false, engine: eng);
        Assert.Equal(normalPath, TextValue(Ok(Get(d2, "Name"))));
        Ok(Method(d1, "Close"));
        Ok(Method(d2, "Close"));

        // Call 25: fresh open d3 with ALL-UPPERCASE path after pool is empty.
        // Call 32: d3.Name keeps caller's uppercase directory path while restoring on-disk lowercase filename.
        DatabaseObject d3 = OpenDaoPath(upperPath, exclusive: true, readOnly: false, engine: eng);
        Assert.Equal(expectedFreshUpperName, TextValue(Ok(Get(d3, "Name"))));

        // Call 33: d4 joins d3's pooled session with normalPath -> reuses d3's pooled Name.
        DatabaseObject d4 = OpenDaoPath(normalPath, exclusive: false, readOnly: false, engine: eng);
        Assert.Equal(expectedFreshUpperName, TextValue(Ok(Get(d4, "Name"))));
        Ok(Method(d4, "Close"));
        Ok(Method(d3, "Close"));
    }

    [Theory]
    [InlineData("r-lock-1-2-accdb.accdb", DbVersion120)]
    [InlineData("r-lock-1-2-mdb.mdb", DbVersion40)]
    public void Alias_Xproc_3045_Canonicalizes_Dot_And_Slashes_And_Preserves_Upper_Matches_R_lock_1_2(string fileName, int version)
    {
        // Replays:
        // - evidence/r-lock-1-2/accdb-alias-xproc-dot (8866fe5ffa.a1 b:3) -> canonicalized full path
        // - evidence/r-lock-1-2/accdb-alias-xproc-slashes (36143a6fb9.a1 b:3) -> canonicalized full path
        // - evidence/r-lock-1-2/accdb-alias-xproc-upper (50c89c651f.a1 b:3) -> uppercase full path
        // - evidence/r-lock-1-2/mdb-alias-xproc-dot (53aeb84485.a1 b:3) -> raw caller dot path
        // - evidence/r-lock-1-2/mdb-alias-xproc-slashes (fc8c272019.a1 b:3) -> raw caller slash path
        // - evidence/r-lock-1-2/mdb-alias-xproc-upper (2b684a9763.a1 b:3) -> uppercase raw path
        bool isAccdb = version == DbVersion120;
        string dir = CreateTempDir("calcdb-w181-alias-xproc-");
        string inputsDir = Path.Combine(dir, "inputs");
        Directory.CreateDirectory(inputsDir);
        string canonicalPath = Path.Combine(inputsDir, fileName);
        string dotPath = Path.Combine(inputsDir, ".", fileName);
        string slashPath = canonicalPath.Replace('\\', '/');
        string upperPath = canonicalPath.ToUpperInvariant();

        DBEngineObject engA = CreateDaoEngine(fresh: true);
        DBEngineObject engB = CreateDaoEngine(fresh: true);

        DatabaseObject seed = CreateDaoDatabase(canonicalPath, version, engine: engA);
        Ok(Method(seed, "Close"));

        // Participant A holds file exclusively.
        DatabaseObject dbA = OpenDaoPath(canonicalPath, exclusive: true, readOnly: false, engine: engA);

        // Participant B with dot segment -> ACCDB canonicalizes \.\, MDB preserves raw caller path.
        Failure dotFail = Fail(Method(engB, "OpenDatabase", dotPath, false, false));
        AssertDaoFailureExact(dotFail, 3045, "DAO.Workspace", DaoErrors.FileAlreadyInUse(isAccdb ? canonicalPath : dotPath), "jeterr40.chm", 5003045, publishesErrorInfo: false);

        // Participant B with forward slashes -> ACCDB canonicalizes '/', MDB preserves raw caller path.
        Failure slashFail = Fail(Method(engB, "OpenDatabase", slashPath, false, false));
        AssertDaoFailureExact(slashFail, 3045, "DAO.Workspace", DaoErrors.FileAlreadyInUse(isAccdb ? canonicalPath : slashPath), "jeterr40.chm", 5003045, publishesErrorInfo: false);

        // Participant B with uppercase -> 3045 preserves uppercase casing on both ACCDB and MDB.
        Failure upperFail = Fail(Method(engB, "OpenDatabase", upperPath, false, false));
        AssertDaoFailureExact(upperFail, 3045, "DAO.Workspace", DaoErrors.FileAlreadyInUse(upperPath), "jeterr40.chm", 5003045, publishesErrorInfo: false);

        Ok(Method(dbA, "Close"));
    }

    private List<(int Id, int V, string S)> ReadIdVS(DispatchObject rs)
    {
        List<(int Id, int V, string S)> rows = [];
        while (!BoolValue(Ok(Get(rs, "EOF"))))
        {
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            int id = Int32Value(Ok(Get(Item(fields, 0), "Value")));
            int v = Int32Value(Ok(Get(Item(fields, 1), "Value")));
            string s = TextValue(Ok(Get(Item(fields, 2), "Value")));
            rows.Add((id, v, s));
            Ok(Method(rs, "MoveNext"));
        }
        return rows;
    }

    private static void AssertDaoFailureExact(Failure f, int number, string source, string description, string? helpFile, int helpContext, bool publishesErrorInfo)
    {
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(number, f.Number);
        Assert.Equal(source, f.Source);
        Assert.Equal(description, f.Description);
        Assert.Equal(helpFile, f.HelpFile);
        Assert.Equal(helpContext, f.HelpContext);
        Assert.Equal(publishesErrorInfo, f.PublishesErrorInfo);
    }
}
