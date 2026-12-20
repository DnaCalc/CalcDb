using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 157 Track 1 (<c>R-SQL-2</c>, <c>SQL-ACT-DDL</c>, <c>R-CAT-1</c>, <c>CAT-D</c>, <c>R-FMT-1</c>, <c>W-07</c>):
/// <list type="bullet">
/// <item>End-to-end kept-page replay of <c>evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb</c>
/// (<c>f7209ae831.a1</c>, ALL 6 kept <c>accdb-p1..accdb-p3</c> and <c>mdb-p1..mdb-p3</c> snapshots) with
/// <c>0</c>-finding <see cref="NativeImageComparison"/> across BOTH ACCDB and Jet 4 MDB:
/// <c>CREATE TABLE Dt34 (K LONG, C CHAR)</c>, <c>CREATE TABLE Dt35 (K LONG, C CHAR(10))</c>,
/// <c>CREATE TABLE Cc19</c> (0-column table), and unnamed <c>REFERENCES</c> (<c>Cc29</c>, <c>Cc30</c>, <c>Cc31</c>).</item>
/// <item>End-to-end kept-page replay of <c>evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb</c>
/// (<c>5fb76f825f.a1</c>, ALL 4 kept <c>p1-xa-unique</c>, <c>p2-alter-dt</c>, <c>p3-drop-col-pk</c>, <c>p4-uq-fk</c>
/// snapshots) with <c>0</c>-finding <see cref="NativeImageComparison"/>:
/// <c>ALTER TABLE At ADD COLUMN XA TEXT(5) UNIQUE</c>, <c>ALTER COLUMN B DATETIME</c> (from <c>LONG</c>),
/// <c>ALTER COLUMN B2 DATETIME</c> (from <c>YESNO</c>), <c>DROP X1</c>, <c>DROP CONSTRAINT PK_At</c>,
/// <c>ADD CONSTRAINT UQ_A UNIQUE (A)</c>, and <c>ADD COLUMN XB LONG REFERENCES One (ID)</c>, plus
/// <see cref="RecordsAffectedState"/> parity.</item>
/// <item>Review #12 negative-boundary guards ensuring unrecorded neighbouring tuples remain refused by name or exact ACE error.</item>
/// </list>
/// </summary>
public sealed class Wave157R89DdlCharZeroColAndAlterTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";

    [Fact]
    public void R_q89_probe1_accdb_char_zero_col_and_unnamed_fk_matches_p1_to_p3_with_zero_findings()
    {
        // evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb (f7209ae831.a1, ACCDB)
        Dictionary<string, byte[]> snaps = ReadProbe1Snapshots("accdb");
        ReplayProbe1("r-q89 Probe 1 ACCDB", snaps, "accdb");
    }

    [Fact]
    public void R_q89_probe1_mdb_char_zero_col_and_unnamed_fk_matches_p1_to_p3_with_zero_findings()
    {
        // evidence/r-q89-ready-gate/ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb (f7209ae831.a1, Jet 4 MDB)
        Dictionary<string, byte[]> snaps = ReadProbe1Snapshots("mdb");
        ReplayProbe1("r-q89 Probe 1 MDB", snaps, "mdb");
    }

    private static void ReplayProbe1(string labelPrefix, Dictionary<string, byte[]> snaps, string prefix)
    {
        byte[] current = (byte[])snaps[$"{prefix}-p0"].Clone();

        // Step 1 (p1): CREATE TABLE Dt34 (K LONG, C CHAR) and Dt35 (K LONG, C CHAR(10)) -> fixed-width Text (IsFixed=true, Length=510/20).
        using (var db1 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p1"], "Dt34");
            ActionOutcome dt34Out = ActionExecutor.Execute("CREATE TABLE Dt34 (K LONG, C CHAR)", db1, DbFailOnError);
            Assert.True(dt34Out.Succeeded, dt34Out.Failure?.ToString());

            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p1"], "Dt35");
            ActionOutcome dt35Out = ActionExecutor.Execute("CREATE TABLE Dt35 (K LONG, C CHAR(10))", db1, DbFailOnError);
            Assert.True(dt35Out.Succeeded, dt35Out.Failure?.ToString());

            ColumnDescriptor c34 = Assert.Single(db1.Table("Dt34")!.Columns, c => c.Name == "C");
            Assert.Equal(NativeTypes.Text, c34.TypeCode);
            Assert.Equal(510, c34.Length);
            Assert.True(c34.IsFixed);

            ColumnDescriptor c35 = Assert.Single(db1.Table("Dt35")!.Columns, c => c.Name == "C");
            Assert.Equal(NativeTypes.Text, c35.TypeCode);
            Assert.Equal(20, c35.Length);
            Assert.True(c35.IsFixed);

            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            current = db1.Image.Snapshot();
            AssertNativeImageMatched($"{labelPrefix} {prefix}-p1", snaps[$"{prefix}-p1"], current);
        }

        // Step 2 (p2): CREATE TABLE Cc19 (0-column table, Fields.Count = 0).
        using (var db2 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p2"], "Cc19");
            ActionOutcome cc19Out = ActionExecutor.Execute("CREATE TABLE Cc19", db2, DbFailOnError);
            Assert.True(cc19Out.Succeeded, cc19Out.Failure?.ToString());

            TableDefinition cc19 = db2.Table("Cc19")!;
            Assert.Empty(cc19.Columns);
            Assert.Equal(0, cc19.MaxColumns);
            Assert.Equal(0, cc19.VariableColumns);

            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            current = db2.Image.Snapshot();
            AssertNativeImageMatched($"{labelPrefix} {prefix}-p2", snaps[$"{prefix}-p2"], current);
        }

        // Step 3 (p3): Unnamed REFERENCES (Cc29, Cc30, Cc31) -> Rel_<8HEX>_<4HEX>_<4HEX> + Foreign=-1 index.
        using (var db3 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p3"], "Cc29");
            ActionOutcome cc29Out = ActionExecutor.Execute("CREATE TABLE Cc29 (A LONG REFERENCES One (ID))", db3, DbFailOnError);
            Assert.True(cc29Out.Succeeded, cc29Out.Failure?.ToString());

            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p3"], "Cc30");
            ActionOutcome cc30Out = ActionExecutor.Execute("CREATE TABLE Cc30 (A LONG REFERENCES One)", db3, DbFailOnError);
            Assert.True(cc30Out.Succeeded, cc30Out.Failure?.ToString());

            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps[$"{prefix}-p3"], "Cc31");
            ActionOutcome cc31Out = ActionExecutor.Execute("CREATE TABLE Cc31 (A LONG, FOREIGN KEY (A) REFERENCES One)", db3, DbFailOnError);
            Assert.True(cc31Out.Succeeded, cc31Out.Failure?.ToString());

            foreach (string tblName in new[] { "Cc29", "Cc30", "Cc31" })
            {
                TableDefinition td = db3.Table(tblName)!;
                LogicalIndex fkIdx = Assert.Single(td.LogicalIndexes);
                Assert.Matches("^Rel_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", fkIdx.Name);
                Assert.Equal((byte)2, fkIdx.IndexType);
                Assert.Equal((byte)0x02, fkIdx.RelatedTableType);
            }

            Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            current = db3.Image.Snapshot();
            AssertNativeImageMatched($"{labelPrefix} {prefix}-p3", snaps[$"{prefix}-p3"], current);
        }
    }

    [Fact]
    public void R_q89_probe2_accdb_alter_unique_datetime_drop_and_fk_matches_p1_to_p4_with_zero_findings()
    {
        // evidence/r-q89-ready-gate/ddl-alter-col-datetime-drop-constraint-and-fk-accdb (5fb76f825f.a1)
        Dictionary<string, byte[]> snaps = ReadProbe2Snapshots();
        byte[] current = (byte[])snaps["p0"].Clone();

        // Simulate RecordsAffected across the session sequence (initial last DML = 1 from setup INSERT INTO At).
        var recAffected = new RecordsAffectedState();
        recAffected.Apply(ActionOutcome.Ok(1));

        // Step 1 (p1-xa-unique): ALTER TABLE At ADD COLUMN XA TEXT(5) UNIQUE
        using (var db1 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db1.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p1-xa-unique"], "At");
            ActionOutcome addXa = ActionExecutor.Execute("ALTER TABLE At ADD COLUMN XA TEXT(5) UNIQUE", db1, DbFailOnError);
            Assert.True(addXa.Succeeded, addXa.Failure?.ToString());
            Assert.True(addXa.PreservesRecordsAffected);
            recAffected.Apply(addXa);
            Assert.Equal(1, recAffected.Current);

            TableDefinition at1 = db1.Table("At")!;
            ColumnDescriptor xaCol = Assert.Single(at1.Columns, c => c.Name == "XA");
            Assert.Equal(NativeTypes.Text, xaCol.TypeCode);
            Assert.Equal(10, xaCol.Length);
            Assert.False(xaCol.IsFixed);
            LogicalIndex uqXa = Assert.Single(at1.LogicalIndexes, i => i.Name.StartsWith("Index_", StringComparison.Ordinal));
            Assert.Matches("^Index_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", uqXa.Name);
            Assert.Equal((byte)0, uqXa.IndexType);
            Assert.Equal((byte)0x81, at1.PhysicalOf(uqXa)!.Flags);

            Assert.Equal(MutationOpen.None, db1.Workspace.PublishCloseCommit(db1.Cache).Open);
            current = db1.Image.Snapshot();
            AssertNativeImageMatched("r-q89 Probe 2 p1-xa-unique", snaps["p1-xa-unique"], current);
        }

        // Step 2 (p2-alter-dt): ALTER COLUMN B DATETIME (from LONG), ADD COLUMN B2 YESNO, UPDATE B2=-1 WHERE ID=1, ALTER COLUMN B2 DATETIME (from YESNO)
        using (var db2 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db2.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p2-alter-dt"], "At");
            ActionOutcome alterB = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B DATETIME", db2, DbFailOnError);
            Assert.True(alterB.Succeeded, alterB.Failure?.ToString());
            Assert.False(alterB.PreservesRecordsAffected);
            Assert.Equal(3, alterB.RecordsAffected);
            recAffected.Apply(alterB);
            Assert.Equal(3, recAffected.Current);

            ActionOutcome addB2 = ActionExecutor.Execute("ALTER TABLE At ADD COLUMN B2 YESNO", db2, DbFailOnError);
            Assert.True(addB2.Succeeded, addB2.Failure?.ToString());
            ActionOutcome updB2 = ActionExecutor.Execute("UPDATE At SET B2 = -1 WHERE ID = 1", db2, DbFailOnError);
            Assert.True(updB2.Succeeded, updB2.Failure?.ToString());
            ActionOutcome alterB2 = ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B2 DATETIME", db2, DbFailOnError);
            Assert.True(alterB2.Succeeded, alterB2.Failure?.ToString());
            Assert.Equal(3, alterB2.RecordsAffected);
            recAffected.Apply(alterB2);
            Assert.Equal(3, recAffected.Current);

            IReadOnlyList<NativeVariant[]> rows = QueryAll(db2, "SELECT ID, B, B2 FROM At ORDER BY ID", 3);
            Assert.Equal(3, rows.Count);
            Assert.Equal([(1L, 1.0, -1.0), (2L, 2.0, 0.0), (3L, 3.0, 0.0)],
                [.. rows.Select(r => (r[0].Int64, r[1].Double, r[2].Double))]);
            Assert.All(rows, r =>
            {
                Assert.Equal(7, r[1].Vt);
                Assert.Equal(7, r[2].Vt);
            });

            Assert.Equal(MutationOpen.None, db2.Workspace.PublishCloseCommit(db2.Cache).Open);
            current = db2.Image.Snapshot();
            AssertNativeImageMatched("r-q89 Probe 2 p2-alter-dt", snaps["p2-alter-dt"], current);
        }

        // Step 3 (p3-drop-col-pk): ALTER TABLE At DROP X1, ALTER TABLE At DROP CONSTRAINT PK_At
        using (var db3 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db3.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p3-drop-col-pk"], "At");
            ActionOutcome dropX1 = ActionExecutor.Execute("ALTER TABLE At DROP X1", db3, DbFailOnError);
            Assert.True(dropX1.Succeeded, dropX1.Failure?.ToString());
            Assert.True(dropX1.PreservesRecordsAffected);
            recAffected.Apply(dropX1);
            Assert.Equal(3, recAffected.Current);

            ActionOutcome dropPk = ActionExecutor.Execute("ALTER TABLE At DROP CONSTRAINT PK_At", db3, DbFailOnError);
            Assert.True(dropPk.Succeeded, dropPk.Failure?.ToString());
            Assert.True(dropPk.PreservesRecordsAffected);
            recAffected.Apply(dropPk);
            Assert.Equal(3, recAffected.Current);

            TableDefinition at3 = db3.Table("At")!;
            Assert.Equal(["ID", "A", "B", "XA", "B2"], [.. at3.Columns.Select(c => c.Name)]);
            LogicalIndex remIdx = Assert.Single(at3.LogicalIndexes);
            Assert.StartsWith("Index_", remIdx.Name, StringComparison.Ordinal);

            Assert.Equal(MutationOpen.None, db3.Workspace.PublishCloseCommit(db3.Cache).Open);
            current = db3.Image.Snapshot();
            AssertNativeImageMatched("r-q89 Probe 2 p3-drop-col-pk", snaps["p3-drop-col-pk"], current);
        }

        // Step 4 (p4-uq-fk): ALTER TABLE At ADD CONSTRAINT UQ_A UNIQUE (A), ALTER TABLE At ADD COLUMN XB LONG REFERENCES One (ID)
        using (var db4 = new WritableSqlFixture((byte[])current.Clone()))
        {
            db4.DateBitsProvider = () => ReadObjectDateUpdate(snaps["p4-uq-fk"], "At");
            ActionOutcome addUqA = ActionExecutor.Execute("ALTER TABLE At ADD CONSTRAINT UQ_A UNIQUE (A)", db4, DbFailOnError);
            Assert.True(addUqA.Succeeded, addUqA.Failure?.ToString());
            Assert.True(addUqA.PreservesRecordsAffected);
            recAffected.Apply(addUqA);
            Assert.Equal(3, recAffected.Current);

            ActionOutcome addXb = ActionExecutor.Execute("ALTER TABLE At ADD COLUMN XB LONG REFERENCES One (ID)", db4, DbFailOnError);
            Assert.True(addXb.Succeeded, addXb.Failure?.ToString());
            Assert.True(addXb.PreservesRecordsAffected);
            recAffected.Apply(addXb);
            Assert.Equal(3, recAffected.Current);

            TableDefinition at4 = db4.Table("At")!;
            Assert.Equal(3, at4.LogicalIndexes.Count);
            Assert.Contains(at4.LogicalIndexes, i => i.Name == "UQ_A" && i.IndexType == 0);
            LogicalIndex fkXb = Assert.Single(at4.LogicalIndexes, i => i.IndexType == 2 && i.RelatedTableType == 0x02);
            Assert.Matches("^Rel_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$", fkXb.Name);

            Assert.Equal(MutationOpen.None, db4.Workspace.PublishCloseCommit(db4.Cache).Open);
            current = db4.Image.Snapshot();
            AssertNativeImageMatched("r-q89 Probe 2 p4-uq-fk", snaps["p4-uq-fk"], current);
        }
    }

    [Fact]
    public void Review12_negative_boundaries_stay_refused_by_name_or_exact_ace_error()
    {
        // 1. Shared ACCDB boundaries
        using (var db = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE At (ID LONG CONSTRAINT PK_At PRIMARY KEY, A TEXT(10), B LONG, S SHORT, D DOUBLE, DT DATETIME)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO At (ID, A, B, S, D, DT) VALUES (1, 'x', 1, 2, 3.5, #2020-01-01#)", db, DbFailOnError).Succeeded);

            // CHAR boundaries: NOT NULL, CHAR(0), CHAR(256)->3382, indexed CHAR, CHAR with PK/FK, ALTER TABLE ADD/ALTER CHAR, ADO CHAR with NOT NULL/compression.
            Assert.Equal("NotModelled.DdlColumnNotNull",
                ActionExecutor.Execute("CREATE TABLE BadCharNn (K LONG, C CHAR(10) NOT NULL)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlTextZeroSize",
                ActionExecutor.Execute("CREATE TABLE BadChar0 (K LONG, C CHAR(0))", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal(3382,
                ActionExecutor.Execute("CREATE TABLE BadChar256 (K LONG, C CHAR(256))", db, DbFailOnError).Failure?.Number);
            Assert.Equal("NotModelled.DdlFieldType",
                ActionExecutor.Execute("CREATE TABLE BadCharUq (K LONG, C CHAR(10) UNIQUE)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE BadCharPk (K LONG CONSTRAINT PK_Bc PRIMARY KEY, C CHAR(10))", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE BadCharSibNn (K LONG NOT NULL, C CHAR(10))", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE BadCharMemo (C CHAR(10), M MEMO)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlFieldType",
                ActionExecutor.Execute("CREATE TABLE BadCharAdo (K LONG, C CHAR(10))", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN C1 CHAR(10)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN A CHAR(10)", db, DbFailOnError).Failure?.NotModelled);

            // 0-column CREATE TABLE boundaries: ADO route, BeginTrans, CREATE TABLE Bad () -> 3292.
            Assert.Equal("NotModelled.DdlEmptyTable",
                ActionExecutor.Execute("CREATE TABLE EmptyAdo", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal(3292,
                ActionExecutor.Execute("CREATE TABLE EmptyParens ()", db, DbFailOnError).Failure?.Number);

            // ALTER TABLE ADD COLUMN inline UNIQUE / REFERENCES boundaries:
            // named UNIQUE, LONG UNIQUE, NOT NULL UNIQUE, ADO UNIQUE, TEXT REFERENCES, omitted ref column, self-ref, named FK, CASCADE, ADO FK.
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN U1 TEXT(5) CONSTRAINT UQ_U1 UNIQUE", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN U2 LONG UNIQUE", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN U3 TEXT(5) NOT NULL UNIQUE", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN U4 TEXT(5) UNIQUE", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN F1 LONG CONSTRAINT FK_F1 REFERENCES One (ID)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN F2 LONG REFERENCES One", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN F3 LONG REFERENCES At (ID)", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN F4 LONG REFERENCES One (ID)", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN F5 LONG REFERENCES One (ID) ON DELETE CASCADE", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal(3289,
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN F6 LONG REFERENCES One (ID) ON DELETE CASCADE", db, DbFailOnError).Failure?.Number);

            // ALTER COLUMN ... DATETIME boundaries: from TEXT/SHORT/DOUBLE, no-op DATETIME->DATETIME, NOT NULL, ADO, indexed PK column.
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN A DATETIME", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN S DATETIME", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN D DATETIME", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN DT DATETIME", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.DdlAlterTable",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B DATETIME NOT NULL", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B DATETIME", db, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN ID DATETIME", db, DbFailOnError).Failure?.NotModelled);

            // Gate 4 boundary checks: out-of-range Long -> DateTime, trailing dropped fixed column -> Boolean/DateTime & inline FK, and dropped/Memo tables on inline UNIQUE.
            Assert.True(ActionExecutor.Execute("CREATE TABLE OorDt (ID LONG, B LONG)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO OorDt (ID, B) VALUES (1, 5000000)", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE OorDt ALTER COLUMN B DATETIME", db, DbFailOnError).Failure?.NotModelled);

            Assert.True(ActionExecutor.Execute("CREATE TABLE TrailDrop (ID LONG, X1 DOUBLE, B2 YESNO)", db, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("ALTER TABLE TrailDrop DROP COLUMN X1", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE TrailDrop ALTER COLUMN B2 DATETIME", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE TrailDrop ADD COLUMN XA TEXT(5) UNIQUE", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE TrailDrop ADD COLUMN XB LONG REFERENCES One (ID)", db, DbFailOnError).Failure?.NotModelled);

            Assert.True(ActionExecutor.Execute("CREATE TABLE MemoHost (ID LONG, M MEMO)", db, DbFailOnError).Succeeded);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE MemoHost ADD COLUMN XA TEXT(5) UNIQUE", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE MemoHost ADD COLUMN XB LONG REFERENCES One (ID)", db, DbFailOnError).Failure?.NotModelled);

            // BeginTrans boundaries: 0-column CREATE TABLE and CHAR CREATE TABLE stay refused inside BeginTrans.
            Assert.Null(db.Workspace.BeginTrans());
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE EmptyTxn", db, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE CharTxn (K LONG, C CHAR(10))", db, DbFailOnError).Failure?.NotModelled);
            Assert.True(db.Workspace.Rollback().Succeeded);
        }

        // 2. Exclusive ACCDB session boundaries stay refused by name.
        byte[] exclSeed;
        using (var setup = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", setup, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE At (ID LONG CONSTRAINT PK_At PRIMARY KEY, B LONG)", setup, DbFailOnError).Succeeded);
            Assert.Equal(MutationOpen.None, setup.Workspace.PublishCloseCommit(setup.Cache).Open);
            exclSeed = setup.Image.Snapshot();
        }
        using (var excl = new WritableSqlFixture(exclSeed, exclusive: true))
        {
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE CharExcl (K LONG, C CHAR(10))", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE EmptyExcl", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN XA TEXT(5) UNIQUE", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B DATETIME", excl, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN XB LONG REFERENCES One (ID)", excl, DbFailOnError).Failure?.NotModelled);
        }

        // 3. Jet 4 MDB boundaries: Probe 1 admitted (CHAR, 0-col, unnamed FK), Probe 2 ALTER forms stay refused on MDB.
        byte[] emptyMdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha);
        using (var mdb = new WritableSqlFixture(emptyMdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", mdb, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE At (ID LONG CONSTRAINT PK_At PRIMARY KEY, B LONG)", mdb, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE CharMdb (K LONG, C CHAR(10))", mdb, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE EmptyMdb", mdb, DbFailOnError).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE FkAnonMdb (A LONG REFERENCES One)", mdb, DbFailOnError).Succeeded);

            // Unrecorded Jet 4 MDB neighbours stay refused by name:
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE FkNamedMdb (A LONG, CONSTRAINT FK_NamedMdb FOREIGN KEY (A) REFERENCES One (ID))", mdb, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN XA TEXT(5) UNIQUE", mdb, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ALTER COLUMN B DATETIME", mdb, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("ALTER TABLE At ADD COLUMN XB LONG REFERENCES One (ID)", mdb, DbFailOnError).Failure?.NotModelled);
            Assert.Equal("NotModelled.SchemaWriter",
                ActionExecutor.Execute("CREATE TABLE CharAdoMdb (K LONG, C NCHAR(10))", mdb, DbFailOnError, source: ActionErrorSource.Ado).Failure?.NotModelled);
        }
    }

    private static IReadOnlyList<NativeVariant[]> QueryAll(WritableSqlFixture db, string sql, int colCount)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [], out SqlFailure? openFail);
        Assert.Null(openFail);
        List<NativeVariant[]> rows = [];
        while (!cur!.Eof)
        {
            var vals = new NativeVariant[colCount];
            for (int i = 0; i < colCount; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                vals[i] = v;
            }
            rows.Add(vals);
            if (cur.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
        }
        return rows;
    }

    private static void AssertNativeImageMatched(string label, byte[] oracleBytes, byte[] candidateBytes)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleBytes, candidateBytes, D);
        if (verdict.Status != ComparisonStatus.Matched || verdict.Findings.Count > 0)
        {
            string details = string.Join(
                Environment.NewLine,
                verdict.Findings.Take(20).Select(f => $"  [{f.View}/{f.Severity}] {f.Code} @ {f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})"));
            Assert.Fail($"{label}: NativeImageComparison returned {verdict.Status} with {verdict.Findings.Count} finding(s):{Environment.NewLine}{details}");
        }
    }

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        TableDefinition objs = cat.ObjectTable;
        ColumnDescriptor nameCol = objs.FindColumn("Name")!;
        ColumnDescriptor dateCol = objs.FindColumn("DateUpdate")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, objs, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult name = cur.Read(nameCol);
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.OrdinalIgnoreCase))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }

    private static Dictionary<string, byte[]> ReadProbe1Snapshots(string targetPrefix)
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q89-ready-gate",
            "ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb",
            "r-q89-ready-gate.ddl-char-fixed-and-zero-col-fk-ref-accdb-mdb.f7209ae831.a1.json");
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? lastLabel = null;
        string expectedSuffix = targetPrefix == "mdb" ? ".mdb" : ".accdb";
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files" && ev.TryGetProperty("label", out JsonElement labelEl))
            {
                lastLabel = labelEl.GetString();
            }
            else if (kind == "handle"
                && lastLabel is not null
                && lastLabel.StartsWith(targetPrefix + "-", StringComparison.Ordinal)
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && !snapshots.ContainsKey(lastLabel))
            {
                snapshots[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return snapshots;
    }

    private static Dictionary<string, byte[]> ReadProbe2Snapshots()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q89-ready-gate",
            "ddl-alter-col-datetime-drop-constraint-and-fk-accdb",
            "r-q89-ready-gate.ddl-alter-col-datetime-drop-constraint-and-fk-accdb.5fb76f825f.a1.json");
        var snapshots = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        string? lastLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files" && ev.TryGetProperty("label", out JsonElement labelEl))
            {
                lastLabel = labelEl.GetString();
            }
            else if (kind == "handle"
                && lastLabel is not null
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(".accdb", StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl)
                && !snapshots.ContainsKey(lastLabel))
            {
                snapshots[lastLabel] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return snapshots;
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CalcDb.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
