using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql.Specialization;
using CalcDb.Sql.Spill;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 192 Track 1 ACE 16 SQL/DDL/Catalog/RI regression tests grounded in sealed records:
/// <list type="bullet">
///   <item><c>evidence/r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb</c> (<c>6ff0510799.a1</c>,
///     7 kept snapshots): multi-column <c>UNIQUE</c>, <c>FOREIGN KEY</c> referencing non-PK <c>UNIQUE</c> &amp; composite
///     2-col <c>PK</c>, DAO <c>3289</c> vs ADO <c>CASCADE</c>, self-referencing <c>Emp1</c>/<c>Emp2</c>, partial-NULL
///     composite FK <c>3201</c>, and <c>ALTER TABLE ... DROP CONSTRAINT</c> (incl. <c>3755</c>) on ACCDB &amp; Jet 4 MDB
///     with 0 <see cref="NativeImageComparison"/> findings.</item>
///   <item><c>evidence/r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb</c> (<c>db321fee93.a1</c>):
///     eager ordered single-table <c>WHERE</c> failures (<c>11</c> / <c>3464</c>), <c>IIf</c>/<c>UNION [ALL]</c>/<c>COUNT</c>/<c>ORDER BY</c>
///     <c>Field.Type</c> and <c>Field.Size</c> across <c>GUID</c>/<c>BINARY</c>/<c>VARBINARY</c>/<c>LONGBINARY</c>/<c>DECIMAL(18,4)</c>/<c>BIGINT</c>/<c>DATETIME2</c>.</item>
///   <item><c>evidence/r-q104-ready-gate/lock-xproc-compact-and-ddl-under-ado-accdb-mdb</c> (<c>41c3afcc2c.a1</c>):
///     Jet 4 MDB interior free page single-PK SQL <c>CREATE TABLE</c> allocation and structural parity against kept MDB snapshots.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave192R104DdlFkFieldTypeAndMdbInteriorTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;

    // -------------------------------------------------------------------------
    // 1. D1: r-q104-ready-gate/ddl-unique-fk-and-alter-constraints-accdb-mdb (6ff0510799.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q104_ddl_unique_fk_cascade_selfref_and_drop_constraint_replay_accdb_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q104-ready-gate",
            "ddl-unique-fk-and-alter-constraints-accdb-mdb");

        Assert.True(snaps.ContainsKey("accdb-empty"));
        Assert.True(snaps.ContainsKey("accdb-after-unique"));
        Assert.True(snaps.ContainsKey("accdb-after-fks"));
        Assert.True(snaps.ContainsKey("accdb-after-drop"));

        // Verify empty snapshot standalone cleanly.
        Assert.Empty(NativeImageInspector.VerifyStandalone(snaps["accdb-empty"], D).Findings);

        // Session 1: UNIQUE constraints + DML (calls 11-48) -> accdb-after-unique
        byte[] img = (byte[])snaps["accdb-empty"].Clone();
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "CREATE TABLE U1 (ID LONG CONSTRAINT PK_U1 PRIMARY KEY, A LONG, B TEXT(20), CONSTRAINT UQ_U1_AB UNIQUE (A, B))");
            ExecDdl(db, "CREATE TABLE U2 (ID LONG PRIMARY KEY, Code TEXT(20) UNIQUE)");
            ExecDdl(db, "CREATE TABLE U2M (ID LONG CONSTRAINT PK_U2M PRIMARY KEY, C1 LONG, C2 LONG, UNIQUE (C1, C2))");
            ExecDdl(db, "CREATE TABLE U3 (ID LONG CONSTRAINT PK_U3 PRIMARY KEY, X LONG, Y LONG, Z TEXT(10))");
            ExecDdl(db, "ALTER TABLE U3 ADD CONSTRAINT UQ_U3_XYZ UNIQUE (X, Y, Z)");

            ExecAction(db, "INSERT INTO U1 VALUES (1, 10, 'a')");
            AssertActionAceError(db, "INSERT INTO U1 VALUES (2, 10, 'a')", 3022);
            ExecAction(db, "INSERT INTO U1 VALUES (3, NULL, 'a')");
            ExecAction(db, "INSERT INTO U1 VALUES (4, NULL, 'a')");
            ExecAction(db, "INSERT INTO U1 VALUES (5, NULL, NULL)");
            ExecAction(db, "INSERT INTO U1 VALUES (6, NULL, NULL)");

            ExecAction(db, "INSERT INTO U2 VALUES (1, 'c1')");
            AssertActionAceError(db, "INSERT INTO U2 VALUES (2, 'c1')", 3022);
            ExecAction(db, "INSERT INTO U2 VALUES (3, NULL)");
            ExecAction(db, "INSERT INTO U2 VALUES (4, NULL)");

            ExecAction(db, "INSERT INTO U3 VALUES (1, 1, 2, 'k')");
            AssertActionAceError(db, "INSERT INTO U3 VALUES (2, 1, 2, 'k')", 3022);
            ExecAction(db, "INSERT INTO U3 VALUES (3, 1, NULL, 'k')");
            ExecAction(db, "INSERT INTO U3 VALUES (4, 1, NULL, 'k')");

            FlushClose(db);
            img = db.Image.Snapshot();
        }
        AssertZeroStructuralFindings(snaps["accdb-after-unique"], img, "accdb-after-unique");

        // Session 2: CREATE TABLE FK / PUniq / Parent2 / Emp1 / Emp2 + DAO 3289 on CASCADE (calls 55-64)
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "CREATE TABLE PUniq (ID LONG CONSTRAINT PK_PUniq PRIMARY KEY, Code TEXT(10) CONSTRAINT UQ_PUniq_Code UNIQUE, P1 LONG, P2 LONG, CONSTRAINT UQ_PUniq_P12 UNIQUE (P1, P2))");
            ExecDdl(db, "CREATE TABLE CUniq (CID LONG CONSTRAINT PK_CUniq PRIMARY KEY, RefCode TEXT(10) CONSTRAINT FK_CUniq_Code REFERENCES PUniq (Code))");
            ExecDdl(db, "CREATE TABLE CUniq2 (CID LONG CONSTRAINT PK_CUniq2 PRIMARY KEY, R1 LONG, R2 LONG)");
            ExecDdl(db, "CREATE TABLE Parent2 (P1 LONG, P2 LONG, Label TEXT(20), CONSTRAINT PK_Parent2 PRIMARY KEY (P1, P2))");
            ExecDdl(db, "CREATE TABLE ChildNoAct (CID LONG CONSTRAINT PK_CNA PRIMARY KEY, P1 LONG, P2 LONG, CONSTRAINT FK_CNA_P2 FOREIGN KEY (P1, P2) REFERENCES Parent2 (P1, P2))");
            ExecDdl(db, "CREATE TABLE ChildCasc (CID LONG CONSTRAINT PK_CC PRIMARY KEY, P1 LONG, P2 LONG)");
            AssertDdlAceError(db, "ALTER TABLE ChildCasc ADD CONSTRAINT FK_CC_P2 FOREIGN KEY (P1, P2) REFERENCES Parent2 (P1, P2) ON UPDATE CASCADE ON DELETE CASCADE", SchemaRoute.Sql, 3289);
            ExecDdl(db, "CREATE TABLE Emp1 (ID LONG CONSTRAINT PK_Emp1 PRIMARY KEY, MgrId LONG CONSTRAINT FK_Emp1_Mgr REFERENCES Emp1 (ID), Name TEXT(20))");
            ExecDdl(db, "CREATE TABLE Emp2 (ID LONG CONSTRAINT PK_Emp2 PRIMARY KEY, MgrId LONG, Name TEXT(20))");

            FlushClose(db);
            img = db.Image.Snapshot();
        }

        // Session 3 (ADO): ALTER TABLE ADD CONSTRAINT CASCADE FKs (calls 74-77)
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "ALTER TABLE CUniq2 ADD CONSTRAINT FK_CUniq2_P12 FOREIGN KEY (R1, R2) REFERENCES PUniq (P1, P2) ON DELETE CASCADE", SchemaRoute.Ado);
            ExecDdl(db, "ALTER TABLE ChildCasc ADD CONSTRAINT FK_CC_P2 FOREIGN KEY (P1, P2) REFERENCES Parent2 (P1, P2) ON UPDATE CASCADE ON DELETE CASCADE", SchemaRoute.Ado);
            ExecDdl(db, "ALTER TABLE Emp2 ADD CONSTRAINT FK_Emp2_Mgr FOREIGN KEY (MgrId) REFERENCES Emp2 (ID) ON DELETE CASCADE", SchemaRoute.Ado);

            FlushClose(db);
            img = db.Image.Snapshot();
        }

        // Session 4 (DAO): RI & Cascade DML (calls 80-133) -> accdb-after-fks
        using (var db = new WritableSqlFixture(img))
        {
            ExecAction(db, "INSERT INTO PUniq VALUES (1, 'K1', 100, 200)");
            ExecAction(db, "INSERT INTO PUniq VALUES (2, 'K2', 100, 201)");
            ExecAction(db, "INSERT INTO CUniq VALUES (1, 'K1')");
            ExecAction(db, "INSERT INTO CUniq VALUES (2, NULL)");
            AssertActionAceError(db, "INSERT INTO CUniq VALUES (3, 'NOPE')", 3201);
            AssertActionAceError(db, "DELETE FROM PUniq WHERE ID = 1", 3200);

            ExecAction(db, "INSERT INTO CUniq2 VALUES (1, 100, 201)");
            AssertActionAceError(db, "INSERT INTO CUniq2 VALUES (2, 100, 999)", 3201);
            ExecAction(db, "DELETE FROM PUniq WHERE ID = 2");
            Assert.Equal([0], QueryInts(db, "SELECT COUNT(*) FROM CUniq2"));

            ExecAction(db, "INSERT INTO Parent2 VALUES (10, 20, 'p1')");
            ExecAction(db, "INSERT INTO Parent2 VALUES (30, 40, 'p2')");
            ExecAction(db, "INSERT INTO ChildNoAct VALUES (1, 10, 20)");
            AssertActionAceError(db, "INSERT INTO ChildNoAct VALUES (2, 10, NULL)", 3201);
            ExecAction(db, "INSERT INTO ChildNoAct VALUES (3, NULL, NULL)");
            AssertActionAceError(db, "INSERT INTO ChildNoAct VALUES (4, 10, 99)", 3201);
            AssertActionAceError(db, "DELETE FROM Parent2 WHERE P1 = 10 AND P2 = 20", 3200);
            AssertActionAceError(db, "UPDATE Parent2 SET P2 = 21 WHERE P1 = 10 AND P2 = 20", 3200);

            ExecAction(db, "INSERT INTO ChildCasc VALUES (1, 30, 40)");
            AssertActionAceError(db, "INSERT INTO ChildCasc VALUES (2, 30, 99)", 3201);
            ExecAction(db, "UPDATE Parent2 SET P2 = 41 WHERE P1 = 30 AND P2 = 40");
            List<object?[]> ccRows = ReadRows(db, "SELECT CID, P1, P2 FROM ChildCasc");
            Assert.Single(ccRows);
            Assert.Equal(new object?[] { 1, 30, 41 }, ccRows[0]);
            ExecAction(db, "DELETE FROM Parent2 WHERE P1 = 30 AND P2 = 41");
            Assert.Equal([0], QueryInts(db, "SELECT COUNT(*) FROM ChildCasc"));

            ExecAction(db, "INSERT INTO Emp1 VALUES (1, NULL, 'CEO')");
            ExecAction(db, "INSERT INTO Emp1 VALUES (2, 1, 'VP')");
            ExecAction(db, "INSERT INTO Emp1 VALUES (3, 2, 'Dir')");
            AssertActionAceError(db, "INSERT INTO Emp1 VALUES (4, 99, 'Orphan')", 3201);
            ExecAction(db, "INSERT INTO Emp1 VALUES (5, 5, 'Self')");
            ExecAction(db, "UPDATE Emp1 SET MgrId = 2 WHERE ID = 1");
            AssertActionAceError(db, "DELETE FROM Emp1 WHERE ID = 1", 3200);

            ExecAction(db, "INSERT INTO Emp2 VALUES (1, NULL, 'CEO')");
            ExecAction(db, "INSERT INTO Emp2 VALUES (2, 1, 'VP')");
            ExecAction(db, "INSERT INTO Emp2 VALUES (3, 2, 'Dir')");
            AssertActionAceError(db, "INSERT INTO Emp2 VALUES (4, 99, 'Orphan')", 3201);
            ExecAction(db, "DELETE FROM Emp2 WHERE ID = 1");
            Assert.Equal([0], QueryInts(db, "SELECT COUNT(*) FROM Emp2"));

            FlushClose(db);
            img = db.Image.Snapshot();
        }
        AssertZeroStructuralFindings(snaps["accdb-after-fks"], img, "accdb-after-fks");

        // Session 5 (DAO): DROP CONSTRAINT (FK & UNIQUE & missing 3755, calls 140-151) -> accdb-after-drop
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "ALTER TABLE ChildCasc DROP CONSTRAINT FK_CC_P2");
            ExecAction(db, "INSERT INTO ChildCasc VALUES (99, 999, 999)");
            ExecDdl(db, "ALTER TABLE ChildNoAct DROP CONSTRAINT FK_CNA_P2");
            ExecDdl(db, "ALTER TABLE U3 DROP CONSTRAINT UQ_U3_XYZ");
            ExecAction(db, "INSERT INTO U3 VALUES (10, 1, 2, 'k')");
            ExecDdl(db, "ALTER TABLE U1 DROP CONSTRAINT UQ_U1_AB");
            AssertDdlAceError(db, "ALTER TABLE U1 DROP CONSTRAINT NoSuchConstraint", SchemaRoute.Sql, 3755);

            FlushClose(db);
            img = db.Image.Snapshot();
        }
        AssertZeroStructuralFindings(snaps["accdb-after-drop"], img, "accdb-after-drop");
    }

    [Fact]
    public void R_q104_ddl_unique_fk_cascade_selfref_and_drop_constraint_replay_mdb_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q104-ready-gate",
            "ddl-unique-fk-and-alter-constraints-accdb-mdb");

        Assert.True(snaps.ContainsKey("mdb-empty"));
        Assert.True(snaps.ContainsKey("mdb-after-fks"));
        Assert.True(snaps.ContainsKey("mdb-after-drop"));

        Assert.Empty(NativeImageInspector.VerifyStandalone(snaps["mdb-empty"], D).Findings);

        // Session 1 (DAO): UNIQUE + FK tables (calls 165-180)
        byte[] img = (byte[])snaps["mdb-empty"].Clone();
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "CREATE TABLE U1 (ID LONG CONSTRAINT PK_U1 PRIMARY KEY, A LONG, B TEXT(20), CONSTRAINT UQ_U1_AB UNIQUE (A, B))");
            ExecDdl(db, "CREATE TABLE U3 (ID LONG CONSTRAINT PK_U3 PRIMARY KEY, X LONG, Y LONG, Z TEXT(10))");
            ExecDdl(db, "ALTER TABLE U3 ADD CONSTRAINT UQ_U3_XYZ UNIQUE (X, Y, Z)");
            ExecAction(db, "INSERT INTO U1 VALUES (1, 10, 'a')");
            AssertActionAceError(db, "INSERT INTO U1 VALUES (2, 10, 'a')", 3022);
            ExecAction(db, "INSERT INTO U1 VALUES (3, NULL, 'a')");
            ExecAction(db, "INSERT INTO U1 VALUES (4, NULL, 'a')");
            ExecAction(db, "INSERT INTO U3 VALUES (1, 1, 2, 'k')");
            AssertActionAceError(db, "INSERT INTO U3 VALUES (2, 1, 2, 'k')", 3022);

            ExecDdl(db, "CREATE TABLE PUniq (ID LONG CONSTRAINT PK_PUniq PRIMARY KEY, Code TEXT(10) CONSTRAINT UQ_PUniq_Code UNIQUE, P1 LONG, P2 LONG, CONSTRAINT UQ_PUniq_P12 UNIQUE (P1, P2))");
            ExecDdl(db, "CREATE TABLE CUniq (CID LONG CONSTRAINT PK_CUniq PRIMARY KEY, RefCode TEXT(10) CONSTRAINT FK_CUniq_Code REFERENCES PUniq (Code))");
            ExecDdl(db, "CREATE TABLE Parent2 (P1 LONG, P2 LONG, Label TEXT(20), CONSTRAINT PK_Parent2 PRIMARY KEY (P1, P2))");
            ExecDdl(db, "CREATE TABLE ChildNoAct (CID LONG CONSTRAINT PK_CNA PRIMARY KEY, P1 LONG, P2 LONG, CONSTRAINT FK_CNA_P2 FOREIGN KEY (P1, P2) REFERENCES Parent2 (P1, P2))");
            ExecDdl(db, "CREATE TABLE ChildCasc (CID LONG CONSTRAINT PK_CC PRIMARY KEY, P1 LONG, P2 LONG)");
            ExecDdl(db, "CREATE TABLE Emp2 (ID LONG CONSTRAINT PK_Emp2 PRIMARY KEY, MgrId LONG, Name TEXT(20))");

            FlushClose(db);
            img = db.Image.Snapshot();
        }

        // Session 2 (ADO): CASCADE FKs (calls 190-192)
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "ALTER TABLE ChildCasc ADD CONSTRAINT FK_CC_P2 FOREIGN KEY (P1, P2) REFERENCES Parent2 (P1, P2) ON UPDATE CASCADE ON DELETE CASCADE", SchemaRoute.Ado);
            ExecDdl(db, "ALTER TABLE Emp2 ADD CONSTRAINT FK_Emp2_Mgr FOREIGN KEY (MgrId) REFERENCES Emp2 (ID) ON DELETE CASCADE", SchemaRoute.Ado);

            FlushClose(db);
            img = db.Image.Snapshot();
        }

        // Session 3 (DAO): RI & Cascade DML (calls 195-228) -> mdb-after-fks
        using (var db = new WritableSqlFixture(img))
        {
            ExecAction(db, "INSERT INTO PUniq VALUES (1, 'K1', 100, 200)");
            ExecAction(db, "INSERT INTO CUniq VALUES (1, 'K1')");
            AssertActionAceError(db, "INSERT INTO CUniq VALUES (2, 'NOPE')", 3201);
            AssertActionAceError(db, "DELETE FROM PUniq WHERE ID = 1", 3200);

            ExecAction(db, "INSERT INTO Parent2 VALUES (10, 20, 'p1')");
            ExecAction(db, "INSERT INTO Parent2 VALUES (30, 40, 'p2')");
            ExecAction(db, "INSERT INTO ChildNoAct VALUES (1, 10, 20)");
            AssertActionAceError(db, "INSERT INTO ChildNoAct VALUES (2, 10, NULL)", 3201);
            AssertActionAceError(db, "INSERT INTO ChildNoAct VALUES (3, 10, 99)", 3201);
            AssertActionAceError(db, "DELETE FROM Parent2 WHERE P1 = 10 AND P2 = 20", 3200);

            ExecAction(db, "INSERT INTO ChildCasc VALUES (1, 30, 40)");
            ExecAction(db, "UPDATE Parent2 SET P2 = 41 WHERE P1 = 30 AND P2 = 40");
            List<object?[]> ccRows = ReadRows(db, "SELECT CID, P1, P2 FROM ChildCasc");
            Assert.Single(ccRows);
            Assert.Equal(new object?[] { 1, 30, 41 }, ccRows[0]);
            ExecAction(db, "DELETE FROM Parent2 WHERE P1 = 30 AND P2 = 41");
            Assert.Equal([0], QueryInts(db, "SELECT COUNT(*) FROM ChildCasc"));

            ExecAction(db, "INSERT INTO Emp2 VALUES (1, NULL, 'CEO')");
            ExecAction(db, "INSERT INTO Emp2 VALUES (2, 1, 'VP')");
            AssertActionAceError(db, "INSERT INTO Emp2 VALUES (3, 99, 'Orphan')", 3201);
            ExecAction(db, "DELETE FROM Emp2 WHERE ID = 1");
            Assert.Equal([0], QueryInts(db, "SELECT COUNT(*) FROM Emp2"));

            FlushClose(db);
            img = db.Image.Snapshot();
        }
        AssertZeroStructuralFindings(snaps["mdb-after-fks"], img, "mdb-after-fks");

        // Session 4 (DAO): DROP CONSTRAINT (calls 235-240) -> mdb-after-drop
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "ALTER TABLE ChildCasc DROP CONSTRAINT FK_CC_P2");
            ExecAction(db, "INSERT INTO ChildCasc VALUES (99, 999, 999)");
            ExecDdl(db, "ALTER TABLE U3 DROP CONSTRAINT UQ_U3_XYZ");
            ExecAction(db, "INSERT INTO U3 VALUES (10, 1, 2, 'k')");
            AssertDdlAceError(db, "ALTER TABLE U1 DROP CONSTRAINT NoSuchConstraint", SchemaRoute.Sql, 3755);

            FlushClose(db);
            img = db.Image.Snapshot();
        }
        AssertZeroStructuralFindings(snaps["mdb-after-drop"], img, "mdb-after-drop");
    }

    [Fact]
    public void R_q104_ddl_negative_boundaries_stay_refused_by_name()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q104-ready-gate",
            "ddl-unique-fk-and-alter-constraints-accdb-mdb");
        using var db = new WritableSqlFixture((byte[])snaps["accdb-empty"].Clone());

        // 6 indexes (PK + 5 UNIQUEs) in CREATE TABLE stays refused by name (PK + up to 4 UNIQUEs is now recorded in evidence/r-q128-ddl-targeted/create-ddl-targeted-* DropTarget).
        AssertDdlNotModelled(
            db,
            "CREATE TABLE TooManyUq (ID LONG CONSTRAINT PK_T PRIMARY KEY, A LONG CONSTRAINT UQ1 UNIQUE, B LONG CONSTRAINT UQ2 UNIQUE, C LONG CONSTRAINT UQ3 UNIQUE, D LONG CONSTRAINT UQ4 UNIQUE, E LONG CONSTRAINT UQ5 UNIQUE)",
            SchemaRoute.Sql);

        // Self-referencing UPDATE modifying PK ID (not MgrId) stays refused by name.
        ExecDdl(db, "CREATE TABLE EmpNeg (ID LONG CONSTRAINT PK_EN PRIMARY KEY, MgrId LONG CONSTRAINT FK_EN REFERENCES EmpNeg (ID))");
        ExecAction(db, "INSERT INTO EmpNeg VALUES (1, NULL)");
        ExecAction(db, "INSERT INTO EmpNeg VALUES (2, 1)");
        ActionOutcome selfPkUpdate = ActionExecutor.Execute("UPDATE EmpNeg SET ID = 10 WHERE ID = 1", db, DbFailOnError);
        Assert.False(selfPkUpdate.Succeeded);
        Assert.True(selfPkUpdate.Failure is { IsNotModelled: true }, $"Expected NotModelled on self-ref PK update, got {selfPkUpdate.Failure}");

        // Unnamed ADO ALTER TABLE ADD FOREIGN KEY stays refused by name (named ADO ALTER FK without cascade is now recorded in evidence/r-q128-ddl-targeted/fk-create-and-alter-ado-*).
        ExecDdl(db, "CREATE TABLE PNeg (ID LONG CONSTRAINT PK_PN PRIMARY KEY)");
        ExecDdl(db, "CREATE TABLE CNeg (CID LONG CONSTRAINT PK_CN PRIMARY KEY, PID LONG)");
        AssertDdlNotModelled(
            db,
            "ALTER TABLE CNeg ADD FOREIGN KEY (PID) REFERENCES PNeg (ID)",
            SchemaRoute.Ado);
    }

    // -------------------------------------------------------------------------
    // 2. D2: r-q104-ready-gate/dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb (db321fee93.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q104_where_failures_and_fieldtype_projections_match_accdb_and_mdb_records()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q104-ready-gate",
            "dao-recordcount-fetchfailure-and-fieldtype-edges-accdb-mdb");

        using (var db = new WritableSqlFixture((byte[])snaps["accdb-seeded"].Clone()))
        {
            // Eager WHERE failures across Dynaset, Snapshot, ForwardOnly (calls 162, 171, 177, 183, 191, 195).
            foreach (ResultKind kind in new[] { ResultKind.Dynaset, ResultKind.Snapshot, ResultKind.ForwardOnly })
            {
                AssertOpenAceError(db, "SELECT ID FROM TFail WHERE 1 / (ID - 2) <> 0 ORDER BY ID", 11, kind);
                AssertOpenAceError(db, "SELECT ID FROM TFail WHERE CInt(S) > 0 ORDER BY ID", 3464, kind);
            }
            // Negative boundary: fieldless constant WHERE stays NotModelled.WhereFailureAtOpen.
            AssertOpenNotModelled(db, "SELECT ID FROM TFail WHERE CInt('x') = 1 ORDER BY ID", "NotModelled.WhereFailureAtOpen");

            // IIf(ID = 1, col, Null) across GUID, Bin16, VBin, LBin, Dec18, B, D2 (calls 201-253).
            using (BoundSelect plan = Prepare(db, "SELECT ID, IIf(ID = 1, G, Null) AS IG, IIf(ID = 1, Bin16, Null) AS IB16, IIf(ID = 1, VBin, Null) AS IVB, IIf(ID = 1, LBin, Null) AS ILB, IIf(ID = 1, Dec18, Null) AS IDec, IIf(ID = 1, B, Null) AS IB, IIf(ID = 1, D2, Null) AS ID2 FROM FT ORDER BY ID"))
            using (SelectCursor cur = Open(plan, db))
            {
                AssertFieldTypeAndSize(plan, cur, 0, 4, 4);
                AssertFieldTypeAndSize(plan, cur, 1, 15, 16);
                AssertFieldTypeAndSize(plan, cur, 2, 9, null); // DAO Field.Size maps Expression Type 9 -> 0
                AssertFieldTypeAndSize(plan, cur, 3, 9, null);
                AssertFieldTypeAndSize(plan, cur, 4, 9, null);
                AssertFieldTypeAndSize(plan, cur, 5, 7, null); // DAO Field.Size maps Expression Type 7 -> 8
                AssertFieldTypeAndSize(plan, cur, 6, 16, null); // DAO Field.Size maps Expression Type 16 -> 8
                AssertFieldTypeAndSize(plan, cur, 7, 26, null); // DAO Field.Size maps Expression Type 26 -> 42

                Assert.False(cur.Eof);
                Assert.Equal("{guid {11111111-2222-3333-4444-555555555555}}", ReadBstr(cur, 1));
                Assert.True(cur.LastReadIsGuid);
                Assert.Equal(16, ReadByteArray(cur, 2).Length);
                Assert.Equal(new byte[] { 0xBB, 0x02 }, ReadByteArray(cur, 3));
                Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, ReadByteArray(cur, 4));
                Assert.Equal(123.4567, ReadDouble(cur, 5), 10);
                Assert.Equal(3000000001L, ReadInt64(cur, 6));
                Assert.Equal("05/01/2026 12:34:56.0000000", ReadBstr(cur, 7));

                cur.MoveNext();
                for (int c = 1; c <= 7; c++)
                {
                    Assert.True(cur.Read(c, out NativeVariant nv, out _));
                    Assert.Equal((ushort)VarType.Null, nv.Vt);
                }
            }

            // IIf(IsNull(col), fallback, col) for GUID, Dec18, B (calls 256-280).
            using (BoundSelect plan = Prepare(db, "SELECT ID, IIf(IsNull(G), {00000000-0000-0000-0000-000000000000}, G) AS CG, IIf(IsNull(Dec18), 0, Dec18) AS CDec, IIf(IsNull(B), 0, B) AS CB FROM FT ORDER BY ID"))
            using (SelectCursor cur = Open(plan, db))
            {
                AssertFieldTypeAndSize(plan, cur, 1, 15, 16);
                AssertFieldTypeAndSize(plan, cur, 2, 7, null);
                AssertFieldTypeAndSize(plan, cur, 3, 16, null);

                // Row 1
                Assert.Equal("{guid {11111111-2222-3333-4444-555555555555}}", ReadBstr(cur, 1));
                Assert.Equal(123.4567, ReadDouble(cur, 2), 10);
                Assert.Equal(3000000001L, ReadInt64(cur, 3));

                // Row 2 (Null coalesced)
                cur.MoveNext();
                Assert.Equal("{guid {00000000-0000-0000-0000-000000000000}}", ReadBstr(cur, 1));
                Assert.True(cur.LastReadIsGuid);
                Assert.Equal(0.0, ReadDouble(cur, 2), 10);
                Assert.Equal(0L, ReadInt64(cur, 3));

                // Row 3
                cur.MoveNext();
                Assert.Equal("{guid {00000001-0002-0003-0004-000000000005}}", ReadBstr(cur, 1));
                Assert.Equal(-50.25, ReadDouble(cur, 2), 10);
                Assert.Equal(-3000000001L, ReadInt64(cur, 3));
            }

            // IIf(IsNull(D2), '2000-01-01 00:00:00.0000000', D2) -> Type 10, Size 0; row 1 read fails 3071 via IsNull(D2) (calls 283-297), row 2 reads fallback text.
            using (BoundSelect plan = Prepare(db, "SELECT ID, IIf(IsNull(D2), '2000-01-01 00:00:00.0000000', D2) AS CD2 FROM FT ORDER BY ID"))
            using (SelectCursor cur = Open(plan, db))
            {
                AssertFieldTypeAndSize(plan, cur, 1, 10, null);
                Assert.False(cur.Read(1, out _, out SqlFailure? cd2Fail));
                Assert.Equal(3071, cd2Fail!.Number);
                cur.MoveNext();
                Assert.Equal("2000-01-01 00:00:00.0000000", ReadBstr(cur, 1));
            }

            // col UNION ALL Null (calls 301-335): Dec18 rescales to scale 10!
            using (BoundSelect plan = Prepare(db, "SELECT ID, G, Bin16, VBin, Dec18, B FROM FT WHERE ID = 1 UNION ALL SELECT 99, Null, Null, Null, Null, Null FROM FT WHERE ID = 1"))
            using (SelectCursor cur = Open(plan, db))
            {
                AssertFieldTypeAndSize(plan, cur, 0, 4, 4);
                AssertFieldTypeAndSize(plan, cur, 1, 15, 16);
                AssertFieldTypeAndSize(plan, cur, 2, 9, 16);
                AssertFieldTypeAndSize(plan, cur, 3, 9, 32);
                AssertFieldTypeAndSize(plan, cur, 4, 20, 16);
                AssertFieldTypeAndSize(plan, cur, 5, 16, 8);

                Assert.Equal("{guid {11111111-2222-3333-4444-555555555555}}", ReadBstr(cur, 1));
                Assert.True(cur.Read(4, out NativeVariant decAll, out _));
                DecimalValue dvAll = OwnedVariant.ReadDecimal(decAll);
                Assert.Equal((byte)10, dvAll.Scale);
                Assert.Equal(123.4567m, dvAll.ToDecimal());
                Assert.Equal(3000000001L, ReadInt64(cur, 5));
            }

            // col UNION Null (calls 338-372): Dec18 keeps scale 4!
            using (BoundSelect plan = Prepare(db, "SELECT ID, G, Bin16, VBin, Dec18, B FROM FT WHERE ID = 1 UNION SELECT 99, Null, Null, Null, Null, Null FROM FT WHERE ID = 1"))
            using (SelectCursor cur = Open(plan, db))
            {
                AssertFieldTypeAndSize(plan, cur, 1, 15, 16);
                AssertFieldTypeAndSize(plan, cur, 2, 9, 16);
                AssertFieldTypeAndSize(plan, cur, 3, 9, 32);
                AssertFieldTypeAndSize(plan, cur, 4, 20, 16);
                AssertFieldTypeAndSize(plan, cur, 5, 16, 8);

                Assert.True(cur.Read(4, out NativeVariant decDist, out _));
                DecimalValue dvDist = OwnedVariant.ReadDecimal(decDist);
                Assert.Equal((byte)4, dvDist.Scale);
                Assert.Equal(123.4567m, dvDist.ToDecimal());
            }

            // D2 UNION ALL Null -> 3464 (call 375).
            AssertBindAceError(db, "SELECT ID, D2 FROM FT WHERE ID = 1 UNION ALL SELECT 99, Null FROM FT WHERE ID = 1", 3464);

            // Null UNION ALL col (calls 376-410): Dec18 -> (20, 510) scale 10, B -> (16, 510), G -> (15, 16), Bin16 -> (9, 16), VBin -> (9, 32).
            using (BoundSelect plan = Prepare(db, "SELECT 0 AS ID, Null AS G, Null AS Bin16, Null AS VBin, Null AS Dec18, Null AS B FROM FT WHERE ID = 1 UNION ALL SELECT ID, G, Bin16, VBin, Dec18, B FROM FT WHERE ID = 1"))
            using (SelectCursor cur = Open(plan, db))
            {
                AssertFieldTypeAndSize(plan, cur, 1, 15, 16);
                AssertFieldTypeAndSize(plan, cur, 2, 9, 16);
                AssertFieldTypeAndSize(plan, cur, 3, 9, 32);
                AssertFieldTypeAndSize(plan, cur, 4, 20, 510);
                AssertFieldTypeAndSize(plan, cur, 5, 16, 510);

                cur.MoveNext();
                Assert.True(cur.Read(4, out NativeVariant decRev, out _));
                DecimalValue dvRev = OwnedVariant.ReadDecimal(decRev);
                Assert.Equal((byte)10, dvRev.Scale);
                Assert.Equal(123.4567m, dvRev.ToDecimal());
                Assert.Equal(3000000001L, ReadInt64(cur, 5));
            }

            // evidence/r-q126-order-agg-union/union-types-core-accdb (u39, u71, u73) & union-types-decimal-accdb (d24):
            // Null UNION Dec18/BigInt -> Text (10, 255); Null UNION G stays NotModelled.UnionType (ACE u39 truncates to [Null]); D2 UNION Null -> ACE 3464.
            using (BoundSelect pDecNull = Prepare(db, "SELECT Null AS Dec18 FROM FT WHERE ID = 1 UNION SELECT Dec18 FROM FT WHERE ID = 1"))
            {
                Assert.Equal(10, pDecNull.Columns[0].FieldType);
                Assert.Equal(255, pDecNull.Columns[0].Size);
            }
            using (BoundSelect pBigNull = Prepare(db, "SELECT Null AS B FROM FT WHERE ID = 1 UNION SELECT B FROM FT WHERE ID = 1"))
            {
                Assert.Equal(10, pBigNull.Columns[0].FieldType);
                Assert.Equal(255, pBigNull.Columns[0].Size);
            }
            AssertBindNotModelled(db, "SELECT Null AS G FROM FT WHERE ID = 1 UNION SELECT G FROM FT WHERE ID = 1", "NotModelled.UnionType");
            Assert.Null(BoundSelect.Prepare("SELECT D2 FROM FT WHERE ID = 1 UNION SELECT Null FROM FT WHERE ID = 1", db, out SqlFailure? d2UnionFail));
            Assert.Equal(3464, d2UnionFail?.Number);

            // COUNT(col) across all types (calls 413-462).
            List<object?[]> cntRows = ReadRows(db, "SELECT COUNT(*) AS CA, COUNT(G) AS CG, COUNT(Bin16) AS CB16, COUNT(VBin) AS CVB, COUNT(LBin) AS CLB, COUNT(M) AS CM, COUNT(Dec18) AS CDec, COUNT(B) AS CB, COUNT(D2) AS CD2 FROM FT");
            Assert.Single(cntRows);
            Assert.Equal(new object?[] { 3, 2, 2, 2, 2, 2, 2, 2, 2 }, cntRows[0]);

            // Sealed in r-q125-sql-clauses/groupby-having-orderby-{accdb,mdb} (o16_gid_iif_pos):
            // positional ORDER BY 2 over a GUID IIf projection (Field.Type 15) is admitted and sorts NULL before GUIDs.
            List<object?[]> ordGuidIif = ReadRows(db, "SELECT ID, IIf(ID = 1, G, Null) AS IG FROM FT ORDER BY 2, 1");
            Assert.Equal(3, ordGuidIif.Count);
            Assert.Null(ordGuidIif[0][1]);
            Assert.Null(ordGuidIif[1][1]);
            Assert.NotNull(ordGuidIif[2][1]);
            AssertBindNotModelled(db, "SELECT DISTINCT IIf(ID = 1, LBin, Null) AS ILB FROM FT", "NotModelled.FieldType");
            using (BoundSelect pBinGuid = Prepare(db, "SELECT ID, IIf(ID = 1, Bin16, G) AS Mixed FROM FT"))
            {
                Assert.Equal(10, pBinGuid.Columns[1].FieldType);
            }
            AssertBindNotModelled(db, "SELECT ID, IIf(IsNull(Bin16), Bin16, Null) AS Bad FROM FT", "NotModelled.FieldType");

            // Live W-14B planner must NOT emit a covering-only index scan for ConditionalPlan projections (Gate 4 #1).
            using (BoundSelect specPlan = Prepare(db, "SELECT ID, IIf(ID = 1, G, Null) AS IG FROM FT ORDER BY ID"))
            {
                (CalcDb.Sql.Planning.PhysicalPlan phys, _) = SelectCursor.ExplainPlan(specPlan, db, ResultKind.Snapshot);
                Assert.DoesNotContain(phys.EnumerateNodes(), static n => n.Kind == CalcDb.Sql.Planning.PhysicalOperatorKind.CoveringIndexScan);
                using SelectCursor specCur = SelectCursor.Open(specPlan, db, ResultKind.Snapshot, [], new SqlExecutionOptions(), out SqlFailure? specFail)!;
                Assert.Null(specFail);
                Assert.False(specCur.ExecutedCoveringIndexScan);
                Assert.Equal("{guid {11111111-2222-3333-4444-555555555555}}", ReadBstr(specCur, 1));
            }

            // ORDER BY Bin16, VBin, G (calls 465-474).
            Assert.Equal([2, 3, 1], QueryInts(db, "SELECT ID FROM FT ORDER BY Bin16"));
            Assert.Equal([2, 3, 1], QueryInts(db, "SELECT ID FROM FT ORDER BY VBin"));
            Assert.Equal([2, 3, 1], QueryInts(db, "SELECT ID FROM FT ORDER BY G"));
        }

        // Jet 4 MDB replay (calls 334, 554-592).
        using (var mdb = new WritableSqlFixture((byte[])snaps["mdb-seeded"].Clone()))
        {
            AssertOpenAceError(mdb, "SELECT ID FROM TFail WHERE CInt(S) > 0 ORDER BY ID", 3464, ResultKind.Dynaset);

            using (BoundSelect plan = Prepare(mdb, "SELECT ID, IIf(ID = 1, G, Null) AS IG, IIf(ID = 1, Bin16, Null) AS IB16, IIf(ID = 1, VBin, Null) AS IVB, IIf(ID = 1, LBin, Null) AS ILB, IIf(ID = 1, Dec18, Null) AS IDec FROM FT ORDER BY ID"))
            using (SelectCursor cur = Open(plan, mdb))
            {
                AssertFieldTypeAndSize(plan, cur, 1, 15, 16);
                AssertFieldTypeAndSize(plan, cur, 2, 9, null);
                AssertFieldTypeAndSize(plan, cur, 3, 9, null);
                AssertFieldTypeAndSize(plan, cur, 4, 9, null);
                AssertFieldTypeAndSize(plan, cur, 5, 7, null);
                Assert.Equal("{guid {11111111-2222-3333-4444-555555555555}}", ReadBstr(cur, 1));
                Assert.Equal(123.4567, ReadDouble(cur, 5), 10);
            }

            List<object?[]> mCnt = ReadRows(mdb, "SELECT COUNT(*) AS CA, COUNT(G) AS CG, COUNT(Bin16) AS CB16, COUNT(VBin) AS CVB, COUNT(LBin) AS CLB, COUNT(M) AS CM, COUNT(Dec18) AS CDec FROM FT");
            Assert.Single(mCnt);
            Assert.Equal(new object?[] { 2, 1, 1, 1, 1, 1, 1 }, mCnt[0]);
        }
    }

    // -------------------------------------------------------------------------
    // 3. D3: Jet 4 MDB interior free page CREATE TABLE (41c3afcc2c.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q104_mdb_interior_free_page_single_pk_create_table_matches_41c3afcc2c_structurally()
    {
        Dictionary<string, byte[]> snaps = ReadAllDbSnapshots(
            "r-q104-ready-gate",
            "lock-xproc-compact-and-ddl-under-ado-accdb-mdb");

        Assert.True(snaps.ContainsKey("mdb-init"));
        Assert.True(snaps.ContainsKey("mdb-final"));

        byte[] img = (byte[])snaps["mdb-init"].Clone();

        // Session 2a: CREATE TABLE TNew1, CREATE INDEX IX_TL_V, ALTER TABLE TL ADD COLUMN Extra1, DROP TABLE TNew1.
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "CREATE TABLE TNew1 (ID LONG CONSTRAINT PK_TN1 PRIMARY KEY)");
            ExecDdl(db, "CREATE INDEX IX_TL_V ON TL (V)");
            ExecDdl(db, "ALTER TABLE TL ADD COLUMN Extra1 LONG");
            ExecDdl(db, "DROP TABLE TNew1");
            FlushClose(db);
            img = db.Image.Snapshot();
        }

        // Session 2b: CREATE TABLE TNew2 (ID LONG CONSTRAINT PK_TN2 PRIMARY KEY) allocates 3 interior pages (23, 24, 25 < 27),
        // followed by ALTER TABLE TL ADD COLUMN Extra2 LONG and CREATE INDEX IX_TL_Pad ON TL (Pad).
        using (var db = new WritableSqlFixture(img))
        {
            ulong pagesBefore = db.PageCount;
            ExecDdl(db, "CREATE TABLE TNew2 (ID LONG CONSTRAINT PK_TN2 PRIMARY KEY)");
            CatalogEntry? tnew2 = db.Catalog.Entries.FirstOrDefault(e => string.Equals(e.Name, "TNew2", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(tnew2);
            Assert.True((ulong)tnew2!.Id < pagesBefore, $"Expected TNew2 TDEF page {tnew2.Id} to reuse interior free page < {pagesBefore}");
            ExecDdl(db, "ALTER TABLE TL ADD COLUMN Extra2 LONG");
            ExecDdl(db, "CREATE INDEX IX_TL_Pad ON TL (Pad)");
            FlushClose(db);
            img = db.Image.Snapshot();
        }

        // Session 2c: ALTER TABLE TL ADD COLUMN Extra3, CREATE INDEX IX_TL_E2, DROP TABLE TNew2.
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "ALTER TABLE TL ADD COLUMN Extra3 LONG");
            ExecDdl(db, "CREATE INDEX IX_TL_E2 ON TL (Extra2)");
            ExecDdl(db, "DROP TABLE TNew2");
            FlushClose(db);
            img = db.Image.Snapshot();
        }

        // Session 2d: ALTER TABLE TL ADD COLUMN Extra4, DROP TABLE TL -> matches kept mdb-final with 0 findings!
        using (var db = new WritableSqlFixture(img))
        {
            ExecDdl(db, "ALTER TABLE TL ADD COLUMN Extra4 LONG");
            ExecDdl(db, "DROP TABLE TL");
            FlushClose(db);
            img = db.Image.Snapshot();
        }

        AssertZeroStructuralFindings(snaps["mdb-final"], img, "mdb-final");

        // Negative boundary: Jet 4 MDB SQL CREATE TABLE needing >3 interior pages (PK + 2 UNIQUEs = 5 pages) starting at an interior free page stays refused.
        byte[] negImg = (byte[])snaps["mdb-init"].Clone();
        using (var db = new WritableSqlFixture(negImg))
        {
            ExecDdl(db, "CREATE TABLE TNew1 (ID LONG CONSTRAINT PK_TN1 PRIMARY KEY)");
            ExecDdl(db, "CREATE INDEX IX_TL_V ON TL (V)");
            ExecDdl(db, "ALTER TABLE TL ADD COLUMN Extra1 LONG");
            ExecDdl(db, "DROP TABLE TNew1");
            FlushClose(db);
            negImg = db.Image.Snapshot();
        }
        using (var db = new WritableSqlFixture(negImg))
        {
            AssertDdlNotModelled(
                db,
                "CREATE TABLE TTooManyInterior (ID LONG CONSTRAINT PK_TI PRIMARY KEY, A LONG CONSTRAINT UQ_A UNIQUE, B LONG CONSTRAINT UQ_B UNIQUE)",
                SchemaRoute.Sql);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void AssertZeroStructuralFindings(byte[] oracleBytes, byte[] candidateBytes, string label)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D, maxFindings: 64);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"[{label}] Expected 0 structural findings, got {verdict.Status} ({verdict.Findings.Count}): "
            + string.Join(" | ", verdict.Findings.Take(10).Select(static f => $"{f.Code}@{f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
    }

    private static void ExecDdl(WritableSqlFixture db, string sql, SchemaRoute route = SchemaRoute.Sql)
    {
        ActionOutcome res = DdlExecutor.Execute(
            sql,
            db,
            options: DbFailOnError,
            source: route == SchemaRoute.Ado ? ActionErrorSource.Ado : ActionErrorSource.Database);
        Assert.True(res.Succeeded, $"{sql} ({route}): {res.Failure}");
    }

    private static void AssertDdlAceError(WritableSqlFixture db, string sql, SchemaRoute route, int expectedAce)
    {
        ActionOutcome res = DdlExecutor.Execute(
            sql,
            db,
            options: DbFailOnError,
            source: route == SchemaRoute.Ado ? ActionErrorSource.Ado : ActionErrorSource.Database);
        Assert.False(res.Succeeded, $"Expected ACE {expectedAce} for {sql}");
        Assert.NotNull(res.Failure);
        Assert.False(res.Failure!.IsNotModelled, $"Expected ACE {expectedAce}, got NotModelled: {res.Failure}");
        Assert.Equal(expectedAce, res.Failure.Number);
    }

    private static void AssertDdlNotModelled(WritableSqlFixture db, string sql, SchemaRoute route)
    {
        ActionOutcome res = DdlExecutor.Execute(
            sql,
            db,
            options: DbFailOnError,
            source: route == SchemaRoute.Ado ? ActionErrorSource.Ado : ActionErrorSource.Database);
        Assert.False(res.Succeeded, $"Expected NotModelled for {sql}");
        Assert.True(res.Failure is { IsNotModelled: true }, $"Expected NotModelled for {sql}, got {res.Failure}");
    }

    private static void ExecAction(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.True(res.Succeeded, $"{sql}: {res.Failure}");
    }

    private static void AssertActionAceError(WritableSqlFixture db, string sql, int expectedAce)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError);
        Assert.False(res.Succeeded, $"Expected ACE {expectedAce} for {sql}");
        Assert.NotNull(res.Failure);
        Assert.False(res.Failure!.IsNotModelled, $"Expected ACE {expectedAce}, got NotModelled: {res.Failure}");
        Assert.Equal(expectedAce, res.Failure.Number);
    }

    private static BoundSelect Prepare(WritableSqlFixture db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.True(plan is not null, $"{sql}: {bf}");
        return plan!;
    }

    private static SelectCursor Open(BoundSelect plan, WritableSqlFixture db, ResultKind kind = ResultKind.Snapshot)
    {
        SelectCursor? cur = SelectCursor.Open(plan, db, kind, [], out SqlFailure? of);
        Assert.True(cur is not null, $"{plan.Source}: {of}");
        return cur!;
    }

    private static void AssertOpenAceError(WritableSqlFixture db, string sql, int expectedAce, ResultKind kind = ResultKind.Snapshot)
    {
        using BoundSelect plan = Prepare(db, sql);
        SelectCursor? cur = SelectCursor.Open(plan, db, kind, [], out SqlFailure? of);
        cur?.Dispose();
        Assert.Null(cur);
        Assert.NotNull(of);
        Assert.False(of!.IsNotModelled, $"Expected ACE {expectedAce} for {sql}, got {of}");
        Assert.Equal(expectedAce, of.Number);
    }

    private static void AssertOpenNotModelled(WritableSqlFixture db, string sql, string expectedTag)
    {
        using BoundSelect plan = Prepare(db, sql);
        SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, [], out SqlFailure? of);
        cur?.Dispose();
        Assert.Null(cur);
        Assert.NotNull(of);
        Assert.Equal(expectedTag, of!.NotModelled);
    }

    private static void AssertBindAceError(WritableSqlFixture db, string sql, int expectedAce)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(plan);
        Assert.NotNull(bf);
        Assert.False(bf!.IsNotModelled, $"Expected ACE {expectedAce} for {sql}, got {bf}");
        Assert.Equal(expectedAce, bf.Number);
    }

    private static void AssertBindNotModelled(WritableSqlFixture db, string sql, string expectedTag)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(plan);
        Assert.NotNull(bf);
        Assert.Equal(expectedTag, bf!.NotModelled);
    }

    private static void AssertFieldTypeAndSize(BoundSelect plan, SelectCursor cur, int col, int expectedType, int? expectedSize)
    {
        int? actualType = cur.FieldType(col, out _);
        Assert.Equal(expectedType, actualType);
        Assert.Equal(expectedSize, plan.Columns[col].Size);
    }

    private static string ReadBstr(SelectCursor cur, int col)
    {
        Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? f), $"col {col}: {f}");
        Assert.Equal((ushort)VarType.Bstr, v.Vt);
        return v.Pointer == 0 ? "" : Bstrs.Chars(v.Pointer).ToString();
    }

    private static byte[] ReadByteArray(SelectCursor cur, int col)
    {
        Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? f), $"col {col}: {f}");
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
        (int lower, int count) = SafeArrays.Shape(v.Pointer)[0];
        return new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, lower), count).ToArray();
    }

    private static double ReadDouble(SelectCursor cur, int col)
    {
        Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? f), $"col {col}: {f}");
        Assert.Equal((ushort)VarType.R8, v.Vt);
        return v.Double;
    }

    private static long ReadInt64(SelectCursor cur, int col)
    {
        Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? f), $"col {col}: {f}");
        Assert.Equal((ushort)VarType.I8, v.Vt);
        return v.Int64;
    }

    private static int[] QueryInts(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor cur = Open(plan, db);
        var values = new List<int>();
        for (; !cur.Eof; cur.MoveNext())
        {
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            values.Add((int)v.Int64);
        }
        return [.. values];
    }

    private static List<object?[]> ReadRows(WritableSqlFixture db, string sql)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor cur = Open(plan, db);
        var rows = new List<object?[]>();
        for (; !cur.Eof; cur.MoveNext())
        {
            object?[] row = new object?[cur.Columns.Count];
            for (int c = 0; c < cur.Columns.Count; c++)
            {
                Assert.True(cur.Read(c, out NativeVariant v, out SqlFailure? rf), $"{sql} col {c}: {rf}");
                row[c] = v.Vt switch
                {
                    (ushort)VarType.Empty or (ushort)VarType.Null => null,
                    (ushort)VarType.I2 => (short)v.Int64,
                    (ushort)VarType.I4 => (int)v.Int64,
                    (ushort)VarType.I8 => v.Int64,
                    (ushort)VarType.R8 => v.Double,
                    (ushort)VarType.Bstr => v.Pointer == 0 ? "" : Bstrs.Chars(v.Pointer).ToString(),
                    _ => v.Int64,
                };
            }
            rows.Add(row);
        }
        return rows;
    }

    private static void FlushClose(WritableSqlFixture db)
    {
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            (MutationOpen open, string? detail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, open);
            Assert.Null(detail);
            db.OnSchemaPublished(db.PageCount);
        }
    }

    private static Dictionary<string, byte[]> ReadAllDbSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= D.PageSize)
                {
                    result[currentLabel] = bytes;
                    currentLabel = null;
                }
            }
        }
        return result;
    }
}
