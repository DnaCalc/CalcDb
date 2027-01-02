using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Declarations;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Values;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 228 Phase L2 Remote Integration &amp; Windows COM Wiring regression tests:
/// <list type="number">
///   <item><b>Deliverable 1 (<c>W225B</c> Gate 4 Minor #3):</b> contested deferred/epoch snapshot
///     <see cref="SelectRecordsetObject"/> resolves base <see cref="RowId"/> via
///     <c>SelectCursor.TryStandCurrentRowId</c> with zero extra base-column decodes on the live cache.</item>
///   <item><b>Deliverable 4 (<c>W-05/growth-structural-closure</c>, <c>A-04</c>, <c>gqv4</c>):</b> COM-level
///     Large-File Mode (<c>CalcDbLargeFile=1</c>) DAO <c>Recordset.AddNew</c>/<c>Update</c> regression reproducing
///     <c>CopyHoldingsFrom2to1</c> into a full <c>11</c>-byte-prefix <c>Date</c> index leaf (<c>1,802</c> duplicate
///     rows + uncovered inserts at start, end, and two-leaf middle).</item>
///   <item><b>Deliverable 5 (<c>M4-targeted</c>, <c>evidence/r-q128-ddl-targeted/</c>):</b> 1–3 col <c>UNIQUE</c>/<c>FK</c>,
///     ADO <c>ON UPDATE/DELETE CASCADE</c> vs DAO <c>3289</c>, orphan FK <c>3379</c>, and uniform
///     <c>DROP CONSTRAINT</c> across DAO and ADO on ACCDB and Jet 4 MDB.</item>
///   <item><b>Deliverable 5 (<c>M5</c>, <c>evidence/r-q129-expr-funcs/</c>):</b> <see cref="FieldValidationRuleValidator"/>
///     through live DAO <c>Field.ValidationRule</c> and <c>Field.DefaultValue</c> (<c>3388</c>/<c>3313</c>/<c>3072</c>,
///     ACE <c>13</c> <c>GUID+clock</c> &amp; non-text bare <c>Date</c>/<c>Time</c>, <c>Date()</c>/<c>Timer()</c> on
///     <c>Binary</c>, <c>Now()</c> on <c>LongBinary</c> &amp; <c>DateTime2</c>, bare <c>Now</c>/<c>Time</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave228L2IntegrationTests : ComManagedTestBase
{
    private const int DbFailOnError = 128;

    // -------------------------------------------------------------------------
    // 1. Contested snapshot ResolveIsolatedSnapshotRowId zero-decode parity (W225B)
    // -------------------------------------------------------------------------

    [Fact]
    public void ContestedSnapshot_ResolveIsolatedSnapshotRowId_UsesTryStandCurrentRowId_WithZeroExtraBaseDecodes()
    {
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120, engine: eng);

        Ok(Method(db, "Execute", "CREATE TABLE TSnap (ID LONG CONSTRAINT PK_TSnap PRIMARY KEY, Tag TEXT(40))", DbFailOnError));
        for (int i = 1; i <= 20; i++)
        {
            Ok(Method(db, "Execute", $"INSERT INTO TSnap (ID, Tag) VALUES ({i}, 'before-{i}')", DbFailOnError));
        }

        // Open a Snapshot (lazy/deferred view snapshot) and stand on row 0 without materializing all rows.
        SelectRecordsetObject snap = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", "SELECT ID, Tag FROM TSnap ORDER BY ID", DbOpenSnapshot)));
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(snap, "Fields")));
        DispatchObject fTag = Item(flds, "Tag");
        Assert.Equal("before-1", TextValue(Ok(Get(fTag, "Value"))));

        // Advance PublishedSerial via an overlapping UPDATE so the snapshot becomes contested.
        Ok(Method(db, "Execute", "UPDATE TSnap SET Tag = 'after-' & CStr(ID)", DbFailOnError));

        // Move through rows 2..20 reading ONLY Tag (1 column):
        // With TryStandCurrentRowId wired into ResolveIsolatedSnapshotRowId, each row resolves RowId directly
        // from SelectCursor with ZERO live-cache column decodes (exactly 1 FieldDecode per row for Tag on the
        // isolated snapshot reader, never 2!).
        long decodesBefore = CostCounters.Current.FieldDecodes;
        int rowsChecked = 0;
        for (int expectedId = 2; expectedId <= 20; expectedId++)
        {
            Ok(Method(snap, "MoveNext"));
            Assert.False(BoolValue(Ok(Get(snap, "EOF"))));
            Assert.True(snap.Cursor.TryStandCurrentRowId(out RowId stood));
            Assert.NotEqual(default, stood);
            Assert.Equal($"before-{expectedId}", TextValue(Ok(Get(fTag, "Value"))));
            rowsChecked++;
        }
        long decodesDelta = CostCounters.Current.FieldDecodes - decodesBefore;
        Assert.Equal(19, rowsChecked);
        Assert.Equal(19L, decodesDelta);

        // Also verify contested FindFirst uses TryStandCurrentRowId + isolated snapshot reader (sees 'before-15', not 'after-15').
        Ok(Method(snap, "FindFirst", "Tag = 'before-15'"));
        Assert.False(BoolValue(Ok(Get(snap, "NoMatch"))));
        Assert.Equal("before-15", TextValue(Ok(Get(fTag, "Value"))));

        Ok(Method(snap, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 2. COM Large-File Mode (CalcDbLargeFile=1) gqv4 CopyHoldingsFrom2to1 regression
    // -------------------------------------------------------------------------

    [Fact]
    public void LargeFileMode_DaoAddNewUpdate_CopyHoldings_1802_DatePrefixLeaf_SplitsCleanlyAtStartEndAndMiddle()
    {
        // Reproduces user field bug gqv4 (CopyHoldingsFrom2to1 .AddNew/.Update into full 1,802-entry 11-byte-prefix
        // Date index leaf under CalcDbLargeFile=1, W-05/growth-structural-closure, A-04, R-FMT-2).
        string path = TempPath(".accdb");
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, DbVersion120, locale: DbLangGeneral + ";CalcDbLargeFile=1", engine: eng);
        Assert.Equal(LargeFileState.LargeCapable, db.Session.LargeFileState);

        Ok(Method(db, "Execute", "CREATE TABLE Holdings (Id LONG, TradeDate DATETIME)", DbFailOnError));
        Ok(Method(db, "Execute", "CREATE INDEX IX_TradeDate ON Holdings (TradeDate)", DbFailOnError));

        double baseDate1 = new DateTime(2025, 1, 15, 0, 0, 0, DateTimeKind.Unspecified).ToOADate();
        double earlyDate = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).ToOADate();
        double lateDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).ToOADate();
        double baseDate2 = new DateTime(2027, 6, 1, 0, 0, 0, DateTimeKind.Unspecified).ToOADate();
        double midDate = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Unspecified).ToOADate();

        DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "Holdings", DbOpenTable)));
        DispatchObject rsFlds = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
        DispatchObject fId = Item(rsFlds, "Id");
        DispatchObject fDate = Item(rsFlds, "TradeDate");

        void AddRow(int id, double oaDate)
        {
            Ok(Method(rs, "AddNew"));
            Ok(Put(fId, "Value", id));
            Ok(PutDate(fDate, oaDate));
            Ok(Method(rs, "Update"));
        }

        // 1. Fill root leaf to exact 1,802 duplicate-date entries (11-byte stored prefix, free=1).
        for (int i = 1; i <= 1802; i++)
        {
            AddRow(i, baseDate1);
        }

        // 2. Uncovered insert at START (< #2025-01-15#): triggers ACE 16 exact 2-leaf split (278 prefix=0 / 1,525 prefix=11).
        AddRow(1803, earlyDate);

        // 3. Uncovered insert at END (> #2025-01-15#).
        AddRow(1804, lateDate);

        // 4. Fill a second dense leaf with 1,802 duplicate #2027-06-01# rows, then insert uncovered #2026-06-15# in the MIDDLE!
        for (int i = 2001; i <= 3802; i++)
        {
            AddRow(i, baseDate2);
        }
        AddRow(4001, midDate);
        Ok(Method(rs, "Close"));

        // Verify exact count and index-ordered readback through BOTH Table+Index cursor AND SQL ORDER BY.
        DispatchObject idxRs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", "Holdings", DbOpenTable)));
        Ok(Put(idxRs, "Index", "IX_TradeDate"));
        DispatchObject idxFlds = Recover<DispatchObject>(Ok(Get(idxRs, "Fields")));
        DispatchObject idxId = Item(idxFlds, "Id");
        DispatchObject idxDate = Item(idxFlds, "TradeDate");

        int total = 0;
        double prevDate = double.MinValue;
        int firstId = -1;
        int midObservedId = -1;
        int lateObservedId = -1;
        while (!BoolValue(Ok(Get(idxRs, "EOF"))))
        {
            int curId = Int32Value(Ok(Get(idxId, "Value")));
            double curDate = DateValue(Ok(Get(idxDate, "Value")));
            Assert.True(curDate >= prevDate, $"Index order regressed at row {total}: {curDate} < {prevDate}");
            if (total == 0)
            {
                firstId = curId;
            }
            if (curDate == lateDate)
            {
                lateObservedId = curId;
            }
            if (curDate == midDate)
            {
                midObservedId = curId;
            }
            prevDate = curDate;
            total++;
            Ok(Method(idxRs, "MoveNext"));
        }
        Ok(Method(idxRs, "Close"));

        Assert.Equal(3607, total);
        Assert.Equal(1803, firstId);
        Assert.Equal(1804, lateObservedId);
        Assert.Equal(4001, midObservedId);

        SelectRecordsetObject countRs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT COUNT(*) AS C, MIN(TradeDate) AS MinD, MAX(TradeDate) AS MaxD FROM Holdings", DbOpenSnapshot)));
        DispatchObject cFlds = Recover<DispatchObject>(Ok(Get(countRs, "Fields")));
        Assert.Equal(3607, Int32Value(Ok(Get(Item(cFlds, "C"), "Value"))));
        Assert.Equal(earlyDate, DateValue(Ok(Get(Item(cFlds, "MinD"), "Value"))));
        Assert.Equal(baseDate2, DateValue(Ok(Get(Item(cFlds, "MaxD"), "Value"))));
        Ok(Method(countRs, "Close"));
        Ok(Method(db, "Close"));
    }

    // -------------------------------------------------------------------------
    // 3. M4-targeted DDL through DAO & ADO (r-q128-ddl-targeted, ACCDB & MDB)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void M4Targeted_DdlUniqueFkCascade3289Orphan3379AndDropConstraint_DaoAndAdo_AccdbAndMdb(string ext, int dbVersion)
    {
        // Verifies M4-targeted DDL end-to-end through COM DAO (Database.Execute) and ADO (Connection.Execute & Recordset.Open)
        // on both ACCDB and Jet 4 MDB (evidence/r-q128-ddl-targeted/).
        string path = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject seed = CreateDaoDatabase(path, dbVersion, engine: eng);
        Ok(Method(seed, "Close"));
        DatabaseObject db = OpenDaoPath(path, exclusive: false, readOnly: false, engine: eng);

        // 2-col composite PK + 3-col mixed-type UNIQUE (Long/Text/DateTime) + 3-col Long UNIQUE + duplicate key -> DAO 3022.
        Ok(Method(db, "Execute",
            "CREATE TABLE ParentsPk (PK1 LONG, PK2 LONG, CONSTRAINT PK_P PRIMARY KEY (PK1, PK2))",
            DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO ParentsPk (PK1, PK2) VALUES (1, 10)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO ParentsPk (PK1, PK2) VALUES (2, 20)", DbFailOnError));

        Ok(Method(db, "Execute",
            "CREATE TABLE ParentsMixUq (Id LONG CONSTRAINT PK_PMU PRIMARY KEY, U1 LONG, U2 TEXT(20), U3 DATETIME, CONSTRAINT UQ_PM3 UNIQUE (U1, U2, U3))",
            DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO ParentsMixUq (Id, U1, U2, U3) VALUES (1, 100, 'alpha', #2025-01-15#)", DbFailOnError));
        Failure dupUq = Fail(Method(db, "Execute",
            "INSERT INTO ParentsMixUq (Id, U1, U2, U3) VALUES (2, 100, 'alpha', #2025-01-15#)", DbFailOnError));
        Assert.Equal(FailureKind.Dao, dupUq.Kind);
        Assert.Equal(3022, dupUq.Number);

        Ok(Method(db, "Execute",
            "CREATE TABLE ParentsUq (Id LONG CONSTRAINT PK_PU PRIMARY KEY, A LONG, B LONG, C LONG, CONSTRAINT UQ_P3 UNIQUE (A, B, C))",
            DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO ParentsUq (Id, A, B, C) VALUES (1, 100, 200, 300)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO ParentsUq (Id, A, B, C) VALUES (2, 101, 201, 301)", DbFailOnError));

        // 2-col FK referencing composite PK + 3-col FK referencing non-PK UNIQUE.
        Ok(Method(db, "Execute",
            "CREATE TABLE ChildRefPk (Id LONG CONSTRAINT PK_CRP PRIMARY KEY, P1 LONG, P2 LONG, " +
            "CONSTRAINT FK_CR_PK FOREIGN KEY (P1, P2) REFERENCES ParentsPk (PK1, PK2))",
            DbFailOnError));
        Ok(Method(db, "Execute",
            "INSERT INTO ChildRefPk (Id, P1, P2) VALUES (1, 1, 10)", DbFailOnError));

        Failure badFkPk = Fail(Method(db, "Execute",
            "INSERT INTO ChildRefPk (Id, P1, P2) VALUES (2, 9, 99)", DbFailOnError));
        Assert.Equal(FailureKind.Dao, badFkPk.Kind);
        Assert.Equal(3201, badFkPk.Number);

        Ok(Method(db, "Execute",
            "CREATE TABLE ChildRefUq (Id LONG CONSTRAINT PK_CRU PRIMARY KEY, A LONG, B LONG, C LONG, " +
            "CONSTRAINT FK_CR_UQ FOREIGN KEY (A, B, C) REFERENCES ParentsUq (A, B, C))",
            DbFailOnError));
        Ok(Method(db, "Execute",
            "INSERT INTO ChildRefUq (Id, A, B, C) VALUES (1, 100, 200, 300)", DbFailOnError));

        Failure badFkUq = Fail(Method(db, "Execute",
            "INSERT INTO ChildRefUq (Id, A, B, C) VALUES (2, 999, 888, 777)", DbFailOnError));
        Assert.Equal(FailureKind.Dao, badFkUq.Kind);
        Assert.Equal(3201, badFkUq.Number);

        // DAO ON UPDATE/DELETE CASCADE -> DAO 3289 ("Syntax error in CONSTRAINT clause.").
        Ok(Method(db, "Execute", "CREATE TABLE CasParent (Id LONG CONSTRAINT PK_CP PRIMARY KEY, Code LONG CONSTRAINT UQ_CP UNIQUE)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO CasParent (Id, Code) VALUES (1, 10)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO CasParent (Id, Code) VALUES (2, 20)", DbFailOnError));

        Failure daoCascade = Fail(Method(db, "Execute",
            "CREATE TABLE CasBad (Id LONG CONSTRAINT PK_CB PRIMARY KEY, PId LONG, CONSTRAINT FK_CB FOREIGN KEY (PId) REFERENCES CasParent (Id) ON DELETE CASCADE)",
            DbFailOnError));
        Assert.Equal(FailureKind.Dao, daoCascade.Kind);
        Assert.Equal(3289, daoCascade.Number);

        Failure daoUpdateCascade = Fail(Method(db, "Execute",
            "CREATE TABLE CasBadUpd (Id LONG CONSTRAINT PK_CBU PRIMARY KEY, PId LONG, CONSTRAINT FK_CBU FOREIGN KEY (PId) REFERENCES CasParent (Id) ON UPDATE CASCADE)",
            DbFailOnError));
        Assert.Equal(FailureKind.Dao, daoUpdateCascade.Kind);
        Assert.Equal(3289, daoUpdateCascade.Number);

        // Orphan child rows -> ALTER TABLE ADD CONSTRAINT FOREIGN KEY fails DAO 3379.
        Ok(Method(db, "Execute", "CREATE TABLE OrphanChild (Id LONG CONSTRAINT PK_OC PRIMARY KEY, PId LONG)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO OrphanChild (Id, PId) VALUES (1, 999)", DbFailOnError));
        Failure orphanFk = Fail(Method(db, "Execute",
            "ALTER TABLE OrphanChild ADD CONSTRAINT FK_Orphan FOREIGN KEY (PId) REFERENCES CasParent (Id)", DbFailOnError));
        Assert.Equal(FailureKind.Dao, orphanFk.Kind);
        Assert.Equal(3379, orphanFk.Number);

        // Uniform DROP CONSTRAINT on 2-col FK, 3-col UNIQUE, and 2-col PK via DAO (3-col FK drop stays honestly NotModelled).
        Failure drop3ColFk = Fail(Method(db, "Execute", "ALTER TABLE ChildRefUq DROP CONSTRAINT FK_CR_UQ", DbFailOnError));
        Assert.Equal(FailureKind.NotModelled, drop3ColFk.Kind);
        Ok(Method(db, "Execute", "ALTER TABLE ChildRefPk DROP CONSTRAINT FK_CR_PK", DbFailOnError));
        Ok(Method(db, "Execute", "ALTER TABLE ParentsMixUq DROP CONSTRAINT UQ_PM3", DbFailOnError));
        Ok(Method(db, "Execute", "ALTER TABLE ParentsPk DROP CONSTRAINT PK_P", DbFailOnError));
        Ok(Method(db, "Close"));

        // ADO route on a fresh database: ON UPDATE CASCADE ON DELETE CASCADE + PK+CHECK + uniform DROP CONSTRAINT + Recordset.Open readback.
        string adoPath = TempPath(ext);
        DatabaseObject adoSeed = CreateDaoDatabase(adoPath, dbVersion, engine: eng);
        Ok(Method(adoSeed, "Close"));

        AdoConnectionObject cn = OpenAceConnection(adoPath);
        Ok(Method(cn, "Execute", "CREATE TABLE CasParent (Id LONG CONSTRAINT PK_CP PRIMARY KEY, Code LONG CONSTRAINT UQ_CP UNIQUE)"));
        Ok(Method(cn, "Execute", "INSERT INTO CasParent (Id, Code) VALUES (1, 10)"));
        Ok(Method(cn, "Execute", "INSERT INTO CasParent (Id, Code) VALUES (2, 20)"));
        Ok(Method(cn, "Execute",
            "CREATE TABLE CasChild (Id LONG CONSTRAINT PK_CC PRIMARY KEY, PId LONG, " +
            "CONSTRAINT FK_CC_P FOREIGN KEY (PId) REFERENCES CasParent (Id) ON UPDATE CASCADE ON DELETE CASCADE)"));
        Ok(Method(cn, "Execute", "INSERT INTO CasChild (Id, PId) VALUES (101, 1)"));
        Ok(Method(cn, "Execute", "INSERT INTO CasChild (Id, PId) VALUES (102, 2)"));

        // Cascade UPDATE (1 -> 11) and verify via ADODB.Recordset.Open.
        Ok(Method(cn, "Execute", "UPDATE CasParent SET Id = 11 WHERE Id = 1"));
        AdoRecordsetObject rsAdo = CreateAdoRecordset();
        Ok(Method(rsAdo, "Open", "SELECT PId FROM CasChild WHERE Id = 101", cn, 3, 1));
        Assert.Equal(11, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsAdo, "Fields"))), "PId"), "Value"))));
        Ok(Method(rsAdo, "Close"));

        // Cascade DELETE (Id = 2) removes CasChild row 102.
        Ok(Method(cn, "Execute", "DELETE FROM CasParent WHERE Id = 2"));
        Ok(Method(rsAdo, "Open", "SELECT COUNT(*) AS C FROM CasChild", cn, 3, 1));
        Assert.Equal(1, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rsAdo, "Fields"))), "C"), "Value"))));
        Ok(Method(rsAdo, "Close"));

        // PK+CHECK table + uniform DROP CONSTRAINT on CHECK and CASCADE FK through ADO.
        Ok(Method(cn, "Execute",
            "CREATE TABLE CheckTbl (Id LONG CONSTRAINT PK_CT PRIMARY KEY, Val LONG, CONSTRAINT CK_CT_Val CHECK (Val > 0))"));
        Ok(Method(cn, "Execute", "INSERT INTO CheckTbl (Id, Val) VALUES (1, 5)"));
        Ok(Method(cn, "Execute", "ALTER TABLE CheckTbl DROP CONSTRAINT CK_CT_Val"));
        Ok(Method(cn, "Execute", "INSERT INTO CheckTbl (Id, Val) VALUES (2, -5)"));

        Ok(Method(cn, "Execute", "ALTER TABLE CasChild DROP CONSTRAINT FK_CC_P"));
        Ok(Method(cn, "Execute", "INSERT INTO CasChild (Id, PId) VALUES (103, 999)"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. M5 FieldValidationRuleValidator through DAO (r-q129-expr-funcs)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void M5_FieldValidationRuleAndDefaultValue_DaoErrorsAndHostClockAllowlist_AccdbAndMdb(string ext, int dbVersion)
    {
        // Replays evidence/r-q129-expr-funcs/func-availability-contexts-accdb and func-availability-contexts-mdb
        // through live DAO Field.ValidationRule and Field.DefaultValue puts.
        bool isAccdb = dbVersion == DbVersion120;
        string path = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, dbVersion, engine: eng);

        Ok(Method(db, "Execute",
            "CREATE TABLE TVal (Id COUNTER CONSTRAINT PK_TV PRIMARY KEY, N LONG, S TEXT(40), D DATETIME, B BINARY(16), O LONGBINARY, G GUID)",
            DbFailOnError));
        if (isAccdb)
        {
            Ok(Method(db, "Execute", "CREATE TABLE TDt2 (Id COUNTER CONSTRAINT PK_DT2 PRIMARY KEY, DT2 DATETIME2)", DbFailOnError));
        }

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Ok(Method(tds, "Refresh"));
        DispatchObject td = Item(tds, "TVal");
        DispatchObject flds = Recover<DispatchObject>(Ok(Get(td, "Fields")));
        DispatchObject fN = Item(flds, "N");
        DispatchObject fS = Item(flds, "S");
        DispatchObject fD = Item(flds, "D");
        DispatchObject fB = Item(flds, "B");
        DispatchObject fO = Item(flds, "O");
        DispatchObject fG = Item(flds, "G");

        // --- Field.ValidationRule ---
        Ok(Put(fN, "ValidationRule", "Cos([N]) > -2"));
        Ok(Put(fN, "ValidationRule", "Tan([N]) < 100"));
        Ok(Put(fN, "ValidationRule", "CDec([N], 2) = 0"));

        foreach ((string expr, string expectedRawName) in new[]
        {
            ("ColumnHistory('TVal','S','') = ''", "ColumnHistory"),
            ("COALESCE([N], 0) > 0", "COALESCE"),
            ("UPPER('a') = 'A'", "UPPER"),
            ("DFirst('N', 'TVal') > 0", "DFirst"),
            ("Nz([N], 0) > 0", "Nz"),
            ("TotallyUnknownFn(1) > 0", "TotallyUnknownFn"),
            ("[Abs]([N]) > 0", "[Abs]"),
        })
        {
            Failure vr3388 = Fail(Put(fN, "ValidationRule", expr));
            Assert.Equal(FailureKind.Dao, vr3388.Kind);
            Assert.Equal(3388, vr3388.Number);
            Assert.Equal("DAO.Field", vr3388.Source);
            Assert.Equal($"Unknown function '{expectedRawName}' in validation expression or default value on 'TVal.N'.", vr3388.Description);
            Assert.Equal("jeterr40.chm", vr3388.HelpFile);
            Assert.Equal(5003388, vr3388.HelpContext);
        }

        Failure vrGenGuid = Fail(Put(fN, "ValidationRule", "GenGUID() <> ''"));
        Assert.Equal(FailureKind.Dao, vrGenGuid.Kind);
        Assert.Equal(3313, vrGenGuid.Number);
        Assert.Equal("DAO.Field", vrGenGuid.Source);
        Assert.Equal("Cannot place this validation expression on this field.", vrGenGuid.Description);
        Assert.Equal("jeterr40.chm", vrGenGuid.HelpFile);
        Assert.Equal(5003313, vrGenGuid.HelpContext);

        Ok(Put(fN, "ValidationRule", ""));

        // --- Field.DefaultValue ---
        Ok(Put(fN, "DefaultValue", "Cos(0)"));
        Ok(Put(fN, "DefaultValue", "Tan(0)"));
        Ok(Put(fN, "DefaultValue", "CDec(1, 2)"));

        Failure dvInput = Fail(Put(fN, "DefaultValue", "Input(1, 1)"));
        Assert.Equal(FailureKind.Dao, dvInput.Kind);
        Assert.Equal(3072, dvInput.Number);
        Assert.Equal("DAO.Field", dvInput.Source);
        Assert.Equal("Function is not available in expressions", dvInput.Description);
        Assert.Equal("jeterr40.chm", dvInput.HelpFile);
        Assert.Equal(5003072, dvInput.HelpContext);

        foreach ((string expr, string expectedRawName) in new[]
        {
            ("DFirst('N', 'TVal')", "DFirst"),
            ("Nz(Null, 1)", "Nz"),
            ("TotallyUnknownFn(1)", "TotallyUnknownFn"),
            ("[Abs](-1)", "[Abs]"),
        })
        {
            Failure dv3388 = Fail(Put(fN, "DefaultValue", expr));
            Assert.Equal(FailureKind.Dao, dv3388.Kind);
            Assert.Equal(3388, dv3388.Number);
            Assert.Equal("DAO.Field", dv3388.Source);
            Assert.Equal($"Unknown function '{expectedRawName}' in validation expression or default value on 'TVal.N'.", dv3388.Description);
        }

        // Binary Date()/Timer(), LongBinary Now(), Guid GenGUID() succeed; Guid Date() and bare Date -> DAO 13.
        Ok(Put(fB, "DefaultValue", "Date()"));
        Ok(Put(fB, "DefaultValue", "Timer()"));
        Ok(Put(fO, "DefaultValue", "Now()"));
        Ok(Put(fG, "DefaultValue", "GenGUID()"));

        Failure guidDate = Fail(Put(fG, "DefaultValue", "Date()"));
        Assert.Equal(FailureKind.Dao, guidDate.Kind);
        Assert.Equal(13, guidDate.Number);
        Assert.Equal("DAO.Field", guidDate.Source);
        Assert.Equal("Type mismatch", guidDate.Description);
        Assert.Null(guidDate.HelpFile);
        Assert.Equal(-1, guidDate.HelpContext);

        Failure bareDateOnDt = Fail(Put(fD, "DefaultValue", "Date"));
        Assert.Equal(FailureKind.Dao, bareDateOnDt.Kind);
        Assert.Equal(13, bareDateOnDt.Number);
        Assert.Equal("DAO.Field", bareDateOnDt.Source);
        Assert.Equal("Type mismatch", bareDateOnDt.Description);
        Assert.Null(bareDateOnDt.HelpFile);
        Assert.Equal(-1, bareDateOnDt.HelpContext);

        // Negative boundaries (Gate 4 Major #2): unrecorded host-clock shapes stay refused by name.
        Assert.Equal(FailureKind.NotModelled, Fail(Put(fG, "DefaultValue", "Now()")).Kind);
        Assert.Equal(FailureKind.NotModelled, Fail(Put(fB, "DefaultValue", "Date() + 1")).Kind);
        Assert.Equal(FailureKind.NotModelled, Fail(Put(fO, "DefaultValue", "Now() + 1")).Kind);
        Assert.Equal(FailureKind.NotModelled, Fail(Put(fS, "DefaultValue", "Now")).Kind);
        Assert.Equal(FailureKind.NotModelled, Fail(Put(fD, "DefaultValue", "=Date")).Kind);

        // Bare Now on DateTime and bare Time on Text succeed.
        Ok(Put(fD, "DefaultValue", "Now"));
        Ok(Put(fS, "DefaultValue", "Time"));

        if (isAccdb)
        {
            DispatchObject tdDt2 = Item(tds, "TDt2");
            DispatchObject fDt2 = Item(Recover<DispatchObject>(Ok(Get(tdDt2, "Fields"))), "DT2");
            Ok(Put(fDt2, "DefaultValue", "Now()"));
            Assert.Equal(FailureKind.NotModelled, Fail(Put(fDt2, "DefaultValue", "Now")).Kind);
            Assert.Equal(FailureKind.NotModelled, Fail(Put(fDt2, "DefaultValue", "Now() + 1")).Kind);

            Failure bareDateOnDt2 = Fail(Put(fDt2, "DefaultValue", "Date"));
            Assert.Equal(FailureKind.Dao, bareDateOnDt2.Kind);
            Assert.Equal(13, bareDateOnDt2.Number);
            Assert.Equal("DAO.Field", bareDateOnDt2.Source);
            Assert.Equal("Type mismatch", bareDateOnDt2.Description);
        }

        // Insert a row relying on all applied defaults and verify all 5 columns (S, D, B, O, G).
        Ok(Method(db, "Execute", "INSERT INTO TVal (N) VALUES (42)", DbFailOnError));
        SelectRecordsetObject checkRs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset",
            "SELECT S, D, B, O, G FROM TVal WHERE N = 42", DbOpenSnapshot)));
        DispatchObject chkFlds = Recover<DispatchObject>(Ok(Get(checkRs, "Fields")));
        Assert.Equal("Time", TextValue(Ok(Get(Item(chkFlds, "S"), "Value"))));
        Assert.True(DateValue(Ok(Get(Item(chkFlds, "D"), "Value"))) > 40000.0);

        // Gate 4 Minor #4: verify Binary Timer() (4B float padded to 16B), Ole Now() (8B OA Date), and Guid GenGUID() bytes.
        byte[] binBytes = ByteArrayValue(Ok(Get(Item(chkFlds, "B"), "Value")));
        Assert.Equal(16, binBytes.Length);
        float timerSecs = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(binBytes);
        Assert.InRange(timerSecs, 0f, 86400f);

        byte[] oleBytes = ByteArrayValue(Ok(Get(Item(chkFlds, "O"), "Value")));
        Assert.Equal(8, oleBytes.Length);
        double oleOaDate = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(oleBytes);
        Assert.True(oleOaDate > 40000.0);

        // DAO SELECT Field.Value formats GUID as "{guid {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}}".
        string guidText = TextValue(Ok(Get(Item(chkFlds, "G"), "Value")));
        Assert.StartsWith("{guid {", guidText, StringComparison.Ordinal);
        Assert.EndsWith("}}", guidText, StringComparison.Ordinal);
        Assert.True(Guid.TryParseExact(guidText[6..^1], "B", out Guid parsedGuid), $"Unexpected GUID string '{guidText}'");
        Assert.NotEqual(Guid.Empty, parsedGuid);

        Ok(Method(checkRs, "Close"));
        Ok(Method(db, "Close"));
    }

    private static CallResult PutDate(DispatchObject field, double oaDate)
    {
        NativeVariant cell = new() { Vt = (ushort)VarType.Date, Double = oaDate };
        nint[] args = [(nint)(&cell)];
        return field.Run(field.Declaration.Member("Value", InvokeKind.PropertyPut), args);
    }

    private static double DateValue(CallResult result)
    {
        Assert.True(result.HasScalar);
        Assert.Equal(VarType.Date, (VarType)result.Scalar.Vt);
        return result.Scalar.Double;
    }

    // -------------------------------------------------------------------------
    // 5. r-q126 UNION ALL GetRows good-prefix delivery (f35..f39, ACCDB & MDB)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void RQ126_UnionAll_GetRows_SnapshotDynasetForwardOnly_ReturnsGoodPrefixAndPreservesErrors(string ext, int dbVersion)
    {
        // Replays evidence/r-q126-order-agg-union/union-all-row-failures-accdb and union-all-row-failures-mdb
        // (f35_grows_clng_s, f36_grows_div0_s, f37_grows_clng_d, f38_grows_clng_f, f39_grows_div0_f):
        // multi-column UNION ALL hitting a failing row (CLng 3464 or /0 11) after >= 1 good row returns
        // [0+2, 0+1] with EOF=False across Snapshot (4), Dynaset (2), and ForwardOnly (8) on both ACCDB and Jet 4 MDB.
        string path = TempPath(ext);
        DBEngineObject eng = CreateDaoEngine(fresh: true);
        DatabaseObject db = CreateDaoDatabase(path, dbVersion, engine: eng);

        Ok(Method(db, "Execute", "CREATE TABLE TErr (Id LONG CONSTRAINT PK_TE PRIMARY KEY, Txt TEXT(20), Num LONG, Den LONG)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO TErr (Id, Txt, Num, Den) VALUES (1, '100', 10, 2)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO TErr (Id, Txt, Num, Den) VALUES (2, 'bad', 10, 0)", DbFailOnError));
        Ok(Method(db, "Execute", "INSERT INTO TErr (Id, Txt, Num, Den) VALUES (3, '300', 18, 3)", DbFailOnError));

        const string clngSql = "SELECT Id, CLng(Txt) AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, CLng(Txt) FROM TErr WHERE Id IN (2, 3)";
        const string div0Sql = "SELECT Id, Num / Den AS V FROM TErr WHERE Id = 1 UNION ALL SELECT Id, Num / Den FROM TErr WHERE Id IN (2, 3)";

        foreach ((string sql, int rsType, bool isDiv0) in new[]
        {
            (clngSql, DbOpenSnapshot, false), // f35_grows_clng_s
            (div0Sql, DbOpenSnapshot, true),  // f36_grows_div0_s
            (clngSql, DbOpenDynaset, false),  // f37_grows_clng_d
            (clngSql, 8, false),              // f38_grows_clng_f (dbOpenForwardOnly)
            (div0Sql, 8, true),               // f39_grows_div0_f (dbOpenForwardOnly)
        })
        {
            SelectRecordsetObject rs = Recover<SelectRecordsetObject>(Ok(Method(db, "OpenRecordset", sql, rsType)));
            using (OwnedVariant arr = TakeArray(Ok(Method(rs, "GetRows", 10))))
            {
                Assert.Equal([(0, 2), (0, 1)], SafeArrays.Shape(arr.Pointer->Pointer));
                NativeVariant* idCell = (NativeVariant*)SafeArrays.ElementPointer(arr.Pointer->Pointer, 0, 0);
                NativeVariant* valCell = (NativeVariant*)SafeArrays.ElementPointer(arr.Pointer->Pointer, 1, 0);
                Assert.Equal(VarType.I4, (VarType)idCell->Vt);
                Assert.Equal(1, (int)idCell->Int64);
                if (isDiv0)
                {
                    Assert.Equal(VarType.R8, (VarType)valCell->Vt);
                    Assert.Equal(5.0, valCell->Double);
                }
                else
                {
                    Assert.Equal(VarType.I4, (VarType)valCell->Vt);
                    Assert.Equal(100, (int)valCell->Int64);
                }
            }
            Assert.False(BoolValue(Ok(Get(rs, "EOF"))));
            if (rsType is DbOpenSnapshot or DbOpenDynaset)
            {
                DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
                Assert.Equal(1, Int16Value(Ok(Get(errs, "Count"))));
                DispatchObject err0 = Item(errs, 0);
                Assert.Equal(3071, Int32Value(Ok(Get(err0, "Number"))));
                Assert.Equal("DAO.Recordset", TextValue(Ok(Get(err0, "Source"))));
            }
            Ok(Method(rs, "Close"));
        }

        Ok(Method(db, "Close"));
    }

    private static OwnedVariant TakeArray(CallResult result)
    {
        Assert.True(result.Failure is null, result.Failure?.Description);
        Assert.NotNull(result.Value);
        return result.Value!;
    }

    private static byte[] ByteArrayValue(CallResult result)
    {
        using OwnedVariant arr = TakeArray(result);
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), arr.Pointer->Vt);
        (int Lower, int Count)[] shape = SafeArrays.Shape(arr.Pointer->Pointer);
        Assert.Single(shape);
        return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(arr.Pointer->Pointer, shape[0].Lower), shape[0].Count).ToArray();
    }
}
