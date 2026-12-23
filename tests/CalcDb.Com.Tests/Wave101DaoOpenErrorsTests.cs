using CalcDb.Com.Com;
using CalcDb.Com.Dao;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 101 Track 2 (R-LOCK-1, R-LINK-1, R-TXN-1, R-DAO-1):
/// <list type="number">
/// <item>Extended-length <c>\\?\</c> path handling in <c>Workspace.OpenDatabase</c>
/// (<c>r-q-cat-txn-lock/ex-alias-extended-path-unheld-control</c>, <c>r-lock-1-2/*-alias-*-extended</c>).</item>
/// <item>External-database <c>SELECT ... IN '...'</c>, <c>[;DATABASE=...].T</c>, <c>INSERT ... IN '...'</c>, and
/// <c>SELECT ... INTO ... FROM T IN '...'</c> errors (<c>r-fix-cat-txn/link-select-in-clause-forms-columns</c>).</item>
/// <item>Opening a <c>SELECT</c> snapshot at workspace transaction nesting depth 6 or 7 fails DAO 3003 from
/// <c>DAO.Database</c> (<c>r-fix-cat-txn/nest-depth-recordset-writes-fresh-witness</c>).</item>
/// </list>
/// </summary>
public sealed class Wave101DaoOpenErrorsTests : ComManagedTestBase
{
    private const string BigLockAccdb = "ce6ac2bcde18c0513544b58829bcc900c4d215f74c06ce55a9ba1b6b19b33585"; // r-q-cat-txn-lock-big-accdb.accdb
    private const string LinkSourceAccdb = "f4232ac752cc4e2355b57df308a327468c52dc4545a1af050baaf1ed173d5f0a"; // r-def-cat-txn-lksrc-accdb.accdb
    private const string Txn1bAccdb = "cde7b712cc54e824851b29bf6e711b875a9018edb83b623b81a13a3798799ddb"; // r-txn-1b-main-accdb.accdb

    private static void AssertExactDaoFailure(
        CallResult result,
        int expectedNumber,
        string expectedSource,
        string expectedDescription,
        string expectedHelpFile = "jeterr40.chm")
    {
        Failure f = Fail(result);
        Assert.Equal(FailureKind.Dao, f.Kind);
        Assert.Equal(expectedNumber, f.Number);
        Assert.Equal(unchecked((int)0x800A0000) | expectedNumber, f.Scode);
        Assert.Equal(expectedSource, f.Source);
        Assert.Equal(expectedDescription, f.Description);
        Assert.Equal(expectedHelpFile, f.HelpFile);
        Assert.Equal(5000000 + expectedNumber, f.HelpContext);
        Assert.False(f.PublishesErrorInfo);
    }

    private void AssertLastEngineError(DBEngineObject eng, int expectedNumber, string expectedSource, string expectedDescription)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)1, Int16Value(Ok(Get(errs, "Count"))));
        DispatchObject err = Item(errs, 0);
        Assert.Equal(expectedNumber, Int32Value(Ok(Get(err, "Number"))));
        Assert.Equal(expectedDescription, TextValue(Ok(Get(err, "Description"))));
        Assert.Equal(expectedSource, TextValue(Ok(Get(err, "Source"))));
    }

    [Fact]
    public void ExtendedPathOpenDatabase_ReadOnlyAndAliases_MatchesOracle()
    {
        // evidence/r-q-cat-txn-lock/ex-alias-extended-path-unheld-control (bec7a662a8.a1 calls 6..77):
        // plain, forward-slash, dot-segment, and uppercase spellings open read-only and read T;
        // \\?\C:\... (exclusive=false, readOnly=true) fails DAO 3043 from DAO.Workspace without IErrorInfo,
        // and DBEngine.Errors retains 3043 across subsequent successful OpenDatabase calls.
        string path = CopyFixture(BigLockAccdb, ".accdb");
        DBEngineObject eng = CreateDaoEngine();

        DispatchObject initialErrs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        Assert.Equal((short)0, Int16Value(Ok(Get(initialErrs, "Count"))));

        DatabaseObject plain = OpenDaoPath(path, exclusive: false, readOnly: true, engine: eng);
        SelectRecordsetObject rsPlain = Recover<SelectRecordsetObject>(Ok(Method(plain, "OpenRecordset", "SELECT COUNT(*), MAX(LEN(M)) FROM T", DbOpenSnapshot)));
        DispatchObject plainFields = Recover<DispatchObject>(Ok(Get(rsPlain, "Fields")));
        Assert.Equal(2048, Int32Value(Ok(Get(Item(plainFields, 0), "Value"))));
        Assert.Equal(2000, Int32Value(Ok(Get(Item(plainFields, 1), "Value"))));
        Ok(Method(rsPlain, "Close"));
        Ok(Method(plain, "Close"));

        const string msg3043 = "Your network access was interrupted. To continue, close the database, and then open it again.";
        string extendedPath = @"\\?\" + Path.GetFullPath(path);
        AssertExactDaoFailure(Method(eng, "OpenDatabase", extendedPath, false, true), 3043, "DAO.Workspace", msg3043);
        AssertLastEngineError(eng, 3043, "DAO.Workspace", msg3043);

        // r-lock-1-2/{accdb,mdb}-alias-inproc-extended call 25: exclusive=true, readOnly=false also fails 3043.
        AssertExactDaoFailure(Method(eng, "OpenDatabase", extendedPath, true, false), 3043, "DAO.Workspace", msg3043);

        // Call 36 (forward slashes), call 51 (dot segment), call 66 (uppercase) all succeed while Errors keeps 3043.
        string slashPath = path.Replace('\\', '/');
        DatabaseObject slashes = OpenDaoPath(slashPath, exclusive: false, readOnly: true, engine: eng);
        AssertLastEngineError(eng, 3043, "DAO.Workspace", msg3043);
        Ok(Method(slashes, "Close"));

        string dir = Path.GetDirectoryName(path)!;
        string file = Path.GetFileName(path);
        string dotPath = Path.Combine(dir, ".", file);
        DatabaseObject dot = OpenDaoPath(dotPath, exclusive: false, readOnly: true, engine: eng);
        Ok(Method(dot, "Close"));

        DatabaseObject upper = OpenDaoPath(path.ToUpperInvariant(), exclusive: false, readOnly: true, engine: eng);
        Ok(Method(upper, "Close"));

        // Refused unprobed neighbours: (exclusive=true, readOnly=true) on \\?\, \\?\UNC\..., and \\.\...
        Failure unprobedExclRo = Fail(Method(eng, "OpenDatabase", extendedPath, true, true));
        Assert.Equal(FailureKind.NotModelled, unprobedExclRo.Kind);
        Assert.StartsWith("NotModelled.ExtendedPathOpenDatabase:", unprobedExclRo.Description, StringComparison.Ordinal);

        Failure unprobedUnc = Fail(Method(eng, "OpenDatabase", @"\\?\UNC\server\share\db.accdb", false, true));
        Assert.Equal(FailureKind.NotModelled, unprobedUnc.Kind);
        Assert.StartsWith("NotModelled.ExtendedPathOpenDatabase:", unprobedUnc.Description, StringComparison.Ordinal);

        Failure unprobedDevice = Fail(Method(eng, "OpenDatabase", @"\\.\C:\fake.accdb", false, true));
        Assert.Equal(FailureKind.NotModelled, unprobedDevice.Kind);
        Assert.StartsWith("NotModelled.DeviceNamespacePathOpenDatabase:", unprobedDevice.Description, StringComparison.Ordinal);

        Failure unprobedPwd = Fail(Method(eng, "OpenDatabase", extendedPath, false, true, ";pwd=secret"));
        Assert.Equal(FailureKind.NotModelled, unprobedPwd.Kind);
        Assert.StartsWith("NotModelled.ExtendedPathOpenDatabase:", unprobedPwd.Description, StringComparison.Ordinal);
    }

    [Fact]
    public void ExternalInClauseForms_OpenRecordsetAndExecute_MatchesOracle()
    {
        // evidence/r-fix-cat-txn/link-select-in-clause-forms-columns (1c51682b47.a1 calls 3..80):
        // existing external ACCDB source fails DAO 3251 from DAO.Database without IErrorInfo across all 5 SELECT forms
        // plus INSERT INTO ... (cols) IN '...' SELECT ... FROM ... IN '...' and SELECT * INTO ... FROM ... IN '...';
        // missing IN 'path' fails DAO 3024 with full resolved path.
        string dir = CreateTempDir("calcdb-w101-linkin-");
        string hostPath = Path.Combine(dir, "scratch-link-in.accdb");
        string srcPath = Path.Combine(dir, "r-def-cat-txn-lksrc-accdb.accdb");
        string missingPath = Path.Combine(dir, "r-fix-cat-txn-no-such-file.accdb");

        File.WriteAllBytes(srcPath, Evidence.ArtifactStore.ForRepository(DeclarationGenerationTests.Root()).ReadAll(LinkSourceAccdb));

        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = CreateDaoDatabase(hostPath, engine: eng);

        const string msg3251 = "Operation is not supported for this type of object.";
        string[] forms3251 =
        [
            $"SELECT * FROM T IN '{srcPath}' ORDER BY ID",
            $"SELECT * FROM [;DATABASE={srcPath}].T ORDER BY ID",
            $"SELECT * FROM [MS Access;DATABASE={srcPath}].T ORDER BY ID",
            $"SELECT * FROM T IN '' [MS Access;DATABASE={srcPath}] ORDER BY ID",
            $"SELECT * FROM T IN '' [;DATABASE={srcPath}] ORDER BY ID",
        ];

        foreach (string sql in forms3251)
        {
            AssertExactDaoFailure(Method(db, "OpenRecordset", sql, DbOpenSnapshot), 3251, "DAO.Database", msg3251);
            AssertLastEngineError(eng, 3251, "DAO.Database", msg3251);
        }

        // Call 57: missing file in IN '...' fails DAO 3024 with full path.
        AssertExactDaoFailure(
            Method(db, "OpenRecordset", $"SELECT * FROM T IN '{missingPath}'", DbOpenSnapshot),
            3024,
            "DAO.Database",
            $"Could not find file '{Path.GetFullPath(missingPath)}'.");
        AssertLastEngineError(eng, 3024, "DAO.Database", $"Could not find file '{Path.GetFullPath(missingPath)}'.");

        // Call 67: INSERT INTO T (ID, V, S) IN '...' SELECT ID + 100, V, S FROM T IN '...' -> 3251, RecordsAffected = 0.
        AssertExactDaoFailure(
            Method(db, "Execute", $"INSERT INTO T (ID, V, S) IN '{srcPath}' SELECT ID + 100, V, S FROM T IN '{srcPath}'"),
            3251,
            "DAO.Database",
            msg3251);
        Assert.Equal(0, Int32Value(Ok(Get(db, "RecordsAffected"))));
        AssertLastEngineError(eng, 3251, "DAO.Database", msg3251);

        // Call 78: SELECT * INTO Local FROM T IN '...' -> 3251, RecordsAffected = 0.
        AssertExactDaoFailure(
            Method(db, "Execute", $"SELECT * INTO Local FROM T IN '{srcPath}'"),
            3251,
            "DAO.Database",
            msg3251);
        Assert.Equal(0, Int32Value(Ok(Get(db, "RecordsAffected"))));
        AssertLastEngineError(eng, 3251, "DAO.Database", msg3251);

        // evidence/r-def-cat-txn/link-select-in-clause-forms (9488b2e273.a1 call 57, programPath 32):
        // Columnless INSERT INTO T IN '...' SELECT ID + 100, V, S FROM T IN '...' -> DAO 3352, RecordsAffected = 0.
        const string msg3352 = "No destination field name in INSERT INTO statement (ID + 100).";
        AssertExactDaoFailure(
            Method(db, "Execute", $"INSERT INTO T IN '{srcPath}' SELECT ID + 100, V, S FROM T IN '{srcPath}'"),
            3352,
            "DAO.Database",
            msg3352);
        Assert.Equal(0, Int32Value(Ok(Get(db, "RecordsAffected"))));
        AssertLastEngineError(eng, 3352, "DAO.Database", msg3352);

        // Refused unprobed neighbours for columnless INSERT INTO ... IN '...':
        // all bare field names, aliased expression, star projection, Options=128, and missing target file stay NotModelled.ExternalDatabaseAction.
        string[] refusedColumnlessInserts =
        [
            $"INSERT INTO T IN '{srcPath}' SELECT ID, V, S FROM T IN '{srcPath}'",
            $"INSERT INTO T IN '{srcPath}' SELECT ID + 100 AS ID, V, S FROM T IN '{srcPath}'",
            $"INSERT INTO T IN '{srcPath}' SELECT * FROM T IN '{srcPath}'",
            $"INSERT INTO T IN '{missingPath}' SELECT ID + 100, V, S FROM T IN '{srcPath}'",
        ];
        foreach (string sql in refusedColumnlessInserts)
        {
            Failure refusedInsert = Fail(Method(db, "Execute", sql));
            Assert.Equal(FailureKind.NotModelled, refusedInsert.Kind);
            Assert.StartsWith("NotModelled.ExternalDatabaseAction:", refusedInsert.Description, StringComparison.Ordinal);
        }

        Failure noColsOpt128 = Fail(Method(db, "Execute", $"INSERT INTO T IN '{srcPath}' SELECT ID + 100, V, S FROM T IN '{srcPath}'", 128));
        Assert.Equal(FailureKind.NotModelled, noColsOpt128.Kind);
        Assert.StartsWith("NotModelled.ExternalDatabaseAction:", noColsOpt128.Description, StringComparison.Ordinal);

        Failure missingBracketDot = Fail(Method(db, "OpenRecordset", $"SELECT * FROM [;DATABASE={missingPath}].T ORDER BY ID", DbOpenSnapshot));
        Assert.Equal(FailureKind.NotModelled, missingBracketDot.Kind);
        Assert.StartsWith("NotModelled.ExternalSource:", missingBracketDot.Description, StringComparison.Ordinal);

        // evidence/r-q97-ready-gate/linked-tables-in-clause-and-ddl-refreshed-accdb-mdb (0d00124a46.a1 call 38):
        // DbOpenDynaset (2) on SELECT ... FROM T IN '<src>' ORDER BY ID is now sealed -> DAO 3251.
        AssertExactDaoFailure(
            Method(db, "OpenRecordset", $"SELECT * FROM T IN '{srcPath}' ORDER BY ID", DbOpenDynaset),
            3251,
            "DAO.Database",
            msg3251);

        // Unprobed neighbour: DbOpenDynaset (2) on [;DATABASE=...].T stays refused as NotModelled.ExternalSource.
        Failure dynasetBracket = Fail(Method(db, "OpenRecordset", $"SELECT * FROM [;DATABASE={srcPath}].T ORDER BY ID", DbOpenDynaset));
        Assert.Equal(FailureKind.NotModelled, dynasetBracket.Kind);
        Assert.StartsWith("NotModelled.ExternalSource:", dynasetBracket.Description, StringComparison.Ordinal);

        // Refused neighbour: missing parent directory in IN 'path' must not map to 3024.
        string missingDirPath = Path.Combine(dir, "no-such-dir", "missing.accdb");
        Failure missingDirIn = Fail(Method(db, "OpenRecordset", $"SELECT * FROM T IN '{missingDirPath}'", DbOpenSnapshot));
        Assert.Equal(FailureKind.NotModelled, missingDirIn.Kind);
        Assert.StartsWith("NotModelled.ExternalSource:", missingDirIn.Description, StringComparison.Ordinal);

        // Refused neighbour: MDB external target stays NotModelled.ExternalSource and creates no .ldb lockfile.
        string mdbSrcPath = Path.Combine(dir, "ext-mdb-src.mdb");
        DatabaseObject mdbSrc = CreateDaoDatabase(mdbSrcPath, options: DbVersion40, engine: eng);
        Ok(Method(mdbSrc, "Execute", "CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY)", 128));
        Ok(Method(mdbSrc, "Close"));
        string mdbLockPath = Path.ChangeExtension(mdbSrcPath, ".ldb");
        Assert.False(File.Exists(mdbLockPath));
        Failure mdbExternal = Fail(Method(db, "OpenRecordset", $"SELECT * FROM T IN '{mdbSrcPath}' ORDER BY ID", DbOpenSnapshot));
        Assert.Equal(FailureKind.NotModelled, mdbExternal.Kind);
        Assert.StartsWith("NotModelled.ExternalSource:", mdbExternal.Description, StringComparison.Ordinal);

        // Refused neighbour: Jet 4 MDB host executing columnless INSERT INTO T IN '<mdb>' SELECT ID + 100 ... stays NotModelled.ExternalDatabaseAction.
        string mdbHostPath = Path.Combine(dir, "ext-mdb-host.mdb");
        DatabaseObject mdbHost = CreateDaoDatabase(mdbHostPath, options: DbVersion40, engine: eng);
        Failure mdbNoColsInsert = Fail(Method(mdbHost, "Execute", $"INSERT INTO T IN '{mdbSrcPath}' SELECT ID + 100, V, S FROM T IN '{mdbSrcPath}'"));
        Assert.Equal(FailureKind.NotModelled, mdbNoColsInsert.Kind);
        Assert.StartsWith("NotModelled.ExternalDatabaseAction:", mdbNoColsInsert.Description, StringComparison.Ordinal);
        Ok(Method(mdbHost, "Close"));
        Assert.False(File.Exists(mdbLockPath));

        // Refused neighbour: self-referencing IN '<hostPath>' stays NotModelled.ExternalSource.
        Failure selfIn = Fail(Method(db, "OpenRecordset", $"SELECT * FROM T IN '{hostPath}' ORDER BY ID", DbOpenSnapshot));
        Assert.Equal(FailureKind.NotModelled, selfIn.Kind);
        Assert.StartsWith("NotModelled.ExternalSource:", selfIn.Description, StringComparison.Ordinal);

        // Refused neighbour: syntax error in SELECT projection is rejected by SqlParser (3075), never masked as 3251/3024.
        AssertDaoError(Method(db, "OpenRecordset", $"SELECT 1, , 2 FROM T IN '{srcPath}'", DbOpenSnapshot), 3075);
    }

    [Fact]
    public void NestDepth_AggregateSnapshotOpen_Fails3003AtDepth6And7AndRecoversAtDepth5()
    {
        // evidence/r-fix-cat-txn/nest-depth-recordset-writes-fresh-witness (d2af9cf041.a1 calls 3..255):
        // BeginTrans succeeds 1..7 and fails 3003 (DAO.Workspace) at 8;
        // rw.Update fails 3003 (DAO.Recordset) at depth 6..7;
        // db.OpenRecordset("SELECT SUM(V) AS Tot, COUNT(*) AS Cnt FROM Lv", 4) succeeds at depth 0..5,
        // fails 3003 (DAO.Database) at depth 6..7, and succeeds again after Rollback to depth 5.
        string path = CopyFixture(Txn1bAccdb, ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);
        DispatchObject wss = Recover<DispatchObject>(Ok(Get(eng, "Workspaces")));
        DispatchObject ws = Item(wss, 0);

        DispatchObject rw = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "Lv", DbOpenDynaset)));

        static double ReadSum(Wave101DaoOpenErrorsTests self, DatabaseObject d)
        {
            SelectRecordsetObject snap = self.Recover<SelectRecordsetObject>(Ok(self.Method(d, "OpenRecordset", "SELECT SUM(V) AS Tot, COUNT(*) AS Cnt FROM Lv", DbOpenSnapshot)));
            Assert.False(BoolValue(Ok(self.Get(snap, "EOF"))));
            DispatchObject flds = self.Recover<DispatchObject>(Ok(self.Get(snap, "Fields")));
            double tot = DoubleValue(Ok(self.Get(self.Item(flds, 0), "Value")));
            Assert.Equal(24, Int32Value(Ok(self.Get(self.Item(flds, 1), "Value"))));
            Ok(self.Method(snap, "Close"));
            return tot;
        }

        Assert.Equal(0.0, ReadSum(this, db));

        const string msg3003 = "Could not start transaction; too many transactions already nested.";
        int[] expectedSums = [1, 3, 7, 15, 31];
        for (int n = 1; n <= 5; n++)
        {
            Ok(Method(ws, "BeginTrans"));
            Ok(Method(rw, "MoveFirst"));
            Ok(Method(rw, "Move", n - 1));
            Ok(Method(rw, "Edit"));
            DispatchObject sf = Recover<DispatchObject>(Ok(Get(rw, "Fields")));
            Ok(Put(Item(sf, "V"), "Value", 1 << (n - 1)));
            Ok(Method(rw, "Update"));
            Assert.Equal((double)expectedSums[n - 1], ReadSum(this, db));
        }

        // Depth 6: BeginTrans succeeds, rw.Update fails 3003 (DAO.Recordset), SELECT snapshot OpenRecordset fails 3003 (DAO.Database).
        Ok(Method(ws, "BeginTrans"));
        Ok(Method(rw, "MoveFirst"));
        Ok(Method(rw, "Move", 5));
        Ok(Method(rw, "Edit"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rw, "Fields"))), "V"), "Value", 32));
        AssertExactDaoFailure(Method(rw, "Update"), 3003, "DAO.Recordset", msg3003);
        AssertExactDaoFailure(
            Method(db, "OpenRecordset", "SELECT SUM(V) AS Tot, COUNT(*) AS Cnt FROM Lv", DbOpenSnapshot),
            3003,
            "DAO.Database",
            msg3003);
        AssertLastEngineError(eng, 3003, "DAO.Database", msg3003);

        // Refused neighbour at depth 6: plain unordered non-aggregated SELECT snapshot stays NotModelled.NestedTransactionSelect.
        Failure plainSnapDepth6 = Fail(Method(db, "OpenRecordset", "SELECT * FROM Lv", DbOpenSnapshot));
        Assert.Equal(FailureKind.NotModelled, plainSnapDepth6.Kind);
        Assert.StartsWith("NotModelled.NestedTransactionSelect:", plainSnapDepth6.Description, StringComparison.Ordinal);

        // Depth 7: BeginTrans succeeds (Errors retains 3003 from DAO.Database), Update and OpenRecordset fail 3003.
        Ok(Method(ws, "BeginTrans"));
        AssertLastEngineError(eng, 3003, "DAO.Database", msg3003);
        Ok(Method(rw, "MoveFirst"));
        Ok(Method(rw, "Move", 6));
        Ok(Method(rw, "Edit"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rw, "Fields"))), "V"), "Value", 64));
        AssertExactDaoFailure(Method(rw, "Update"), 3003, "DAO.Recordset", msg3003);
        AssertExactDaoFailure(
            Method(db, "OpenRecordset", "SELECT SUM(V) AS Tot, COUNT(*) AS Cnt FROM Lv", DbOpenSnapshot),
            3003,
            "DAO.Database",
            msg3003);

        // 8th BeginTrans fails 3003 (DAO.Workspace).
        AssertExactDaoFailure(Method(ws, "BeginTrans"), 3003, "DAO.Workspace", msg3003);

        // Rollback 7 -> 6: still fails 3003 (DAO.Database).
        Ok(Method(ws, "Rollback"));
        AssertExactDaoFailure(
            Method(db, "OpenRecordset", "SELECT SUM(V) AS Tot, COUNT(*) AS Cnt FROM Lv", DbOpenSnapshot),
            3003,
            "DAO.Database",
            msg3003);

        // Rollback 6 -> 5: OpenRecordset succeeds again with Tot=31.
        Ok(Method(ws, "Rollback"));
        Assert.Equal(31.0, ReadSum(this, db));

        // Roll back remaining 5 levels -> 0; 6th Rollback fails 3034 (DAO.Workspace); Tot=0.
        for (int i = 0; i < 5; i++)
        {
            Ok(Method(ws, "Rollback"));
        }
        AssertExactDaoFailure(
            Method(ws, "Rollback"),
            3034,
            "DAO.Workspace",
            "You tried to commit or rollback a transaction without first beginning a transaction.");
        Assert.Equal(0.0, ReadSum(this, db));
        Ok(Method(rw, "Close"));
    }
}
