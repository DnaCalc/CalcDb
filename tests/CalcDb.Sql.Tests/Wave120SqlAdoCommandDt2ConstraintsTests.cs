using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 120 Track 1 SQL regression tests (<c>BUG-CRB-077</c>; <c>II-08 §§4–6</c>, <c>II-13 §4</c>,
/// <c>R-SQL-2</c>, <c>R-ADO-1</c>, <c>R-DDL-1</c>, <c>W-07</c>):
/// <list type="bullet">
///   <item><see cref="ActionErrorSource.AdoCommand"/> routing safety across <see cref="DdlExecutor"/> and
///     <see cref="ActionExecutor"/>: read-only DML and DDL keep <see cref="SqlFailure.ReadOnlyInfo"/> null
///     (never fabricating DAO <c>3073</c>/<c>3086</c>/<c>3370</c>), writable DDL refuses honestly as
///     <c>NotModelled.AdoCommandDdl</c> (never misrouting to <see cref="SchemaRoute.Sql"/>), and unrecorded
///     <c>SELECT ... INTO</c>, <c>CHECK</c>-table DML, and text overflow stay refused by name.</item>
///   <item><c>ActionExecutor.ExecuteInsertSelect</c> keeps non-Null <c>DATETIME2</c> column-to-column copy
///     honestly refused as <c>NotModelled.ActionConversion</c> (until ACE 16 row encoding for
///     <c>INSERT ... SELECT</c> <c>DATETIME2</c> is probed), while copying Null <c>DATETIME2</c> rows cleanly.</item>
///   <item><c>ActionBinder</c> <c>BindMakeTable</c> duplicate-column checks honor
///     <see cref="FieldNameComparison.FieldNameClashOf"/> (matching <see cref="SchemaWriter.CreateTable"/>),
///     and unrecorded <c>MapMakeTableField</c> types (<c>GUID</c> base column; computed <c>Bit</c>/<c>Byte</c>/
///     <c>Single</c>) stay refused as <c>NotModelled.MakeTableColumnType</c>.</item>
///   <item><see cref="DdlBinder"/> cross-kind duplicate constraint name checks in <c>CREATE TABLE</c>
///     (<c>UNIQUE</c> vs <c>FOREIGN KEY</c>, <c>PRIMARY KEY</c>/<c>UNIQUE</c>/<c>FOREIGN KEY</c> vs <c>CHECK</c>)
///     and <c>ALTER TABLE ADD CONSTRAINT</c> (against both <c>table.LogicalIndexes</c> and <c>MSysObjects</c>
///     <c>Type = 9</c> <c>CHECK</c> constraints).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave120SqlAdoCommandDt2ConstraintsTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    // -------------------------------------------------------------------------
    // 1. ActionErrorSource.AdoCommand routing safety across DdlExecutor & ActionExecutor
    // -------------------------------------------------------------------------

    [Fact]
    public void AdoCommand_refuses_unrecorded_DDL_MakeTable_and_CHECK_DML_and_clears_ReadOnlyInfo()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // Seed tables via recorded ADO Connection.Execute route
        // (r-q34-ddl-sweep/alt-check-empty-accdb-ado, r-q52-ddl-make-domain/maketable-ado-accdb).
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TPlain (ID LONG CONSTRAINT PK_TPlain PRIMARY KEY, V LONG, S TEXT(4))",
            db,
            options: 128,
            source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "ALTER TABLE TPlain ADD CONSTRAINT CK_TPlain_V CHECK (V >= 0)",
            db,
            options: 128,
            source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TSrc (ID LONG CONSTRAINT PK_TSrc PRIMARY KEY, V LONG)",
            db,
            options: 128,
            source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TSrc (ID, V) VALUES (1, 10)", db, options: 128, source: ActionErrorSource.AdoCommand).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TSrc (ID, V) VALUES (2, 20)", db, options: 128, source: ActionErrorSource.AdoCommand).Succeeded);

        // DdlExecutor: AdoCommand refuses writable DDL honestly (never misrouting to SchemaRoute.Sql).
        ActionOutcome cmdCreate = ActionExecutor.Execute(
            "CREATE TABLE TCmdDdl (ID LONG)",
            db,
            options: 128,
            source: ActionErrorSource.AdoCommand);
        Assert.False(cmdCreate.Succeeded);
        Assert.Equal("NotModelled.AdoCommandDdl", cmdCreate.Failure!.NotModelled);
        Assert.Null(db.Table("TCmdDdl"));

        BoundDdl? boundDdl = DdlBinder.Prepare("CREATE TABLE TCmdBound (ID LONG)", db, out SqlFailure? bindFail, SchemaRoute.Ado);
        Assert.Null(bindFail);
        ActionOutcome cmdBoundDdl = DdlExecutor.Execute(boundDdl!, db, options: 128, source: ActionErrorSource.AdoCommand);
        Assert.False(cmdBoundDdl.Succeeded);
        Assert.Equal("NotModelled.AdoCommandDdl", cmdBoundDdl.Failure!.NotModelled);

        // ActionExecutor: unrecorded SELECT ... INTO via AdoCommand stays refused as NotModelled.MakeTableRoute.
        ActionOutcome makeTable = ActionExecutor.Execute(
            "SELECT ID, V INTO TCmdCopy FROM TSrc ORDER BY ID",
            db,
            options: 128,
            source: ActionErrorSource.AdoCommand);
        Assert.False(makeTable.Succeeded);
        Assert.Equal("NotModelled.MakeTableRoute", makeTable.Failure!.NotModelled);
        Assert.Null(db.Table("TCmdCopy"));

        // ActionExecutor: unrecorded multi-row CHECK-table INSERT ... SELECT via AdoCommand stays refused as NotModelled.Edit.Rule.
        ActionOutcome multiIns = ActionExecutor.Execute(
            "INSERT INTO TPlain (ID, V) SELECT ID, V FROM TSrc ORDER BY ID",
            db,
            options: 128,
            source: ActionErrorSource.AdoCommand);
        Assert.False(multiIns.Succeeded);
        Assert.Equal("NotModelled.Edit.Rule", multiIns.Failure!.NotModelled);

        // Text overflow on AdoCommand keeps its distinct NotModelled.AdoCommandTextOverflow refusal (vs Ado 3163).
        ActionOutcome textOverflow = ActionExecutor.Execute(
            "INSERT INTO TPlain (ID, V, S) VALUES (99, 1, 'TOOLONG')",
            db,
            options: 128,
            source: ActionErrorSource.AdoCommand);
        Assert.False(textOverflow.Succeeded);
        Assert.Equal("NotModelled.AdoCommandTextOverflow", textOverflow.Failure!.NotModelled);

        // Read-only handles: both DML and DDL via AdoCommand keep ReadOnlyInfo null (matching Ado, not DAO 3073/3086/3370).
        byte[] snapshot = db.Image.Snapshot();
        using var roDb = new WritableSqlFixture(snapshot, readOnly: true);

        ActionOutcome roDml = ActionExecutor.Execute(
            "UPDATE TSrc SET V = 99 WHERE ID = 1",
            roDb,
            options: 128,
            source: ActionErrorSource.AdoCommand);
        Assert.False(roDml.Succeeded);
        Assert.Equal("NotModelled.ReadOnlyAction", roDml.Failure!.NotModelled);
        Assert.Null(roDml.Failure.ReadOnlyInfo);

        ActionOutcome roDdl = ActionExecutor.Execute(
            "CREATE TABLE TRoNew (ID LONG)",
            roDb,
            options: 128,
            source: ActionErrorSource.AdoCommand);
        Assert.False(roDdl.Succeeded);
        Assert.Equal("NotModelled.ReadOnlyAction", roDdl.Failure!.NotModelled);
        Assert.Null(roDdl.Failure.ReadOnlyInfo);

        BoundDdl? boundDrop = DdlBinder.Prepare("DROP TABLE TSrc", roDb, out SqlFailure? dropBindFail, SchemaRoute.Ado);
        Assert.Null(dropBindFail);
        ActionOutcome roBoundDdl = DdlExecutor.Execute(boundDrop!, roDb, options: 128, source: ActionErrorSource.AdoCommand);
        Assert.False(roBoundDdl.Succeeded);
        Assert.Equal("NotModelled.ReadOnlyAction", roBoundDdl.Failure!.NotModelled);
        Assert.Null(roBoundDdl.Failure.ReadOnlyInfo);
    }

    // -------------------------------------------------------------------------
    // 2. ActionExecutor.ExecuteInsertSelect DATETIME2 honest refusal until probed
    // -------------------------------------------------------------------------

    [Fact]
    public void ExecuteInsertSelect_copies_Null_DateTime2_and_keeps_non_Null_DateTime2_refused_until_probed()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // r-q49-dt2-draftprops/dt2-ddl-insert-bounds-accdb: INSERT VALUES string literals are recorded;
        // INSERT ... SELECT copying non-Null DATETIME2 has no retained ACE 16 record (qualified.md:1306
        // documents DML-route encoding splits) and stays honestly refused as NotModelled.ActionConversion.
        Assert.True(ActionExecutor.Execute("CREATE TABLE SrcDt (ID LONG CONSTRAINT PK_SrcDt PRIMARY KEY, D DATETIME2)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE DstDt (ID LONG CONSTRAINT PK_DstDt PRIMARY KEY, D DATETIME2)", db, options: 128).Succeeded);

        Assert.True(ActionExecutor.Execute("INSERT INTO SrcDt (ID, D) VALUES (1, Null)", db, options: 128).Succeeded);
        ActionOutcome copyNull = ActionExecutor.Execute("INSERT INTO DstDt (ID, D) SELECT ID, D FROM SrcDt", db, options: 128);
        Assert.True(copyNull.Succeeded, copyNull.Failure?.ToString());
        Assert.Equal(1, copyNull.RecordsAffected);

        Assert.True(ActionExecutor.Execute("INSERT INTO SrcDt (ID, D) VALUES (2, '2026-03-05 13:45:01.1234567')", db, options: 128).Succeeded);
        ActionOutcome copyNonNull = ActionExecutor.Execute(
            "INSERT INTO DstDt (ID, D) SELECT ID, D FROM SrcDt WHERE ID = 2",
            db,
            options: 128);
        Assert.False(copyNonNull.Succeeded);
        Assert.Equal("NotModelled.ActionConversion", copyNonNull.Failure!.NotModelled);
    }

    // -------------------------------------------------------------------------
    // 3. ActionBinder MakeTable FieldNameClashOf & unrecorded type refusals
    // -------------------------------------------------------------------------

    [Fact]
    public void ActionBinder_MakeTable_detects_FormC_duplicates_and_keeps_unrecorded_types_refused()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TCol (ID LONG CONSTRAINT PK_TCol PRIMARY KEY, V LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TCol (ID, V) VALUES (1, 10)", db, options: 128).Succeeded);

        // SELECT ... INTO duplicate output column detection honors FormC equivalence (r-q52-ddl-make-domain/maketable-errors-dao-accdb -> 3191).
        ActionOutcome makeDupFormC = ActionExecutor.Execute(
            "SELECT ID AS [F\u00E9], V AS [Fe\u0301] INTO MT_DupFormC FROM TCol",
            db,
            options: 128);
        Assert.False(makeDupFormC.Succeeded);
        Assert.Equal(3191, makeDupFormC.Failure!.Number);

        // Trailing-space output column clash is undecided in FieldNameComparison -> NotModelled.ActionFieldNamePair.
        ActionOutcome makeUndecided = ActionExecutor.Execute(
            "SELECT ID AS [Col], V AS [Col ] INTO MT_Undecided FROM TCol",
            db,
            options: 128);
        Assert.False(makeUndecided.Succeeded);
        Assert.Equal("NotModelled.ActionFieldNamePair", makeUndecided.Failure!.NotModelled);

        // Unrecorded MakeTable types (base GUID; computed Bit/Byte/Single) stay honestly refused as NotModelled.MakeTableColumnType.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TGuid (ID LONG CONSTRAINT PK_TGuid PRIMARY KEY, G GUID, Flg YESNO)", db, options: 128).Succeeded);
        foreach (string unrecordedMakeSql in new[]
        {
            "SELECT ID, G INTO MT_Guid FROM TGuid",
            "PARAMETERS p Bit; SELECT ID, p AS B INTO MT_Bool FROM TGuid",
            "PARAMETERS p Byte; SELECT ID, p AS ByCol INTO MT_Byte FROM TCol",
            "PARAMETERS p Single; SELECT ID, p AS SngCol INTO MT_Sng FROM TCol",
        })
        {
            ActionOutcome res = ActionExecutor.Execute(unrecordedMakeSql, db, options: 128);
            Assert.False(res.Succeeded, unrecordedMakeSql);
            Assert.Equal("NotModelled.MakeTableColumnType", res.Failure!.NotModelled);
        }
    }

    // -------------------------------------------------------------------------
    // 4. DdlBinder cross-kind duplicate constraint names (CREATE TABLE & ALTER TABLE)
    // -------------------------------------------------------------------------

    [Fact]
    public void DdlBinder_refuses_cross_kind_duplicate_constraint_names_in_CreateTable_and_AlterTable()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY)", db, options: 128).Succeeded);

        // CREATE TABLE: FOREIGN KEY clashing with UNIQUE constraint name (case-insensitive).
        ActionOutcome uqFk = ActionExecutor.Execute(
            "CREATE TABLE C_UqFk (ID LONG CONSTRAINT PK_C1 PRIMARY KEY, Code TEXT(10) CONSTRAINT C_Same UNIQUE, PID LONG, CONSTRAINT c_same FOREIGN KEY (PID) REFERENCES P (ID))",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.False(uqFk.Succeeded);
        Assert.Equal("NotModelled.DdlForeignKey", uqFk.Failure!.NotModelled);

        // CREATE TABLE: CHECK clashing with PRIMARY KEY, UNIQUE, or FOREIGN KEY constraint name.
        foreach (string createDupCheckSql in new[]
        {
            "CREATE TABLE C_PkChk (ID LONG CONSTRAINT Same_Name PRIMARY KEY, V LONG, CONSTRAINT same_name CHECK (V >= 0))",
            "CREATE TABLE C_UqChk (ID LONG CONSTRAINT PK_C2 PRIMARY KEY, Code TEXT(10) CONSTRAINT Same_Name UNIQUE, V LONG, CONSTRAINT same_name CHECK (V >= 0))",
            "CREATE TABLE C_FkChk (ID LONG CONSTRAINT PK_C3 PRIMARY KEY, PID LONG, V LONG, CONSTRAINT Same_Name FOREIGN KEY (PID) REFERENCES P (ID), CONSTRAINT same_name CHECK (V >= 0))",
        })
        {
            ActionOutcome res = ActionExecutor.Execute(createDupCheckSql, db, options: 128, source: ActionErrorSource.Ado);
            Assert.False(res.Succeeded, createDupCheckSql);
            Assert.Equal("NotModelled.DdlDuplicateConstraintName", res.Failure!.NotModelled);
        }

        // ALTER TABLE ADD CONSTRAINT: seed table with PK, UNIQUE, and CHECK constraints.
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TAlt (ID LONG CONSTRAINT PK_TAlt PRIMARY KEY, Code TEXT(10) CONSTRAINT UQ_TAlt UNIQUE, PID LONG, V LONG, W LONG)",
            db,
            options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "ALTER TABLE TAlt ADD CONSTRAINT CK_TAlt CHECK (V >= 0)",
            db,
            options: 128,
            source: ActionErrorSource.Ado).Succeeded);

        // CHECK clashing with existing PK, existing UNIQUE, or existing CHECK (case-insensitive).
        foreach (string dupCheckSql in new[]
        {
            "ALTER TABLE TAlt ADD CONSTRAINT pk_talt CHECK (W >= 0)",
            "ALTER TABLE TAlt ADD CONSTRAINT uq_talt CHECK (W >= 0)",
            "ALTER TABLE TAlt ADD CONSTRAINT ck_talt CHECK (W >= 0)",
        })
        {
            ActionOutcome res = ActionExecutor.Execute(dupCheckSql, db, options: 128, source: ActionErrorSource.Ado);
            Assert.False(res.Succeeded, dupCheckSql);
            Assert.Equal("NotModelled.DdlDuplicateConstraintName", res.Failure!.NotModelled);
        }

        // UNIQUE and FOREIGN KEY clashing with existing MSysObjects Type = 9 CHECK constraint name.
        ActionOutcome uqVsCheck = ActionExecutor.Execute(
            "ALTER TABLE TAlt ADD CONSTRAINT ck_talt UNIQUE (W)",
            db,
            options: 128);
        Assert.False(uqVsCheck.Succeeded);
        Assert.Equal("NotModelled.DdlDuplicateConstraintName", uqVsCheck.Failure!.NotModelled);

        ActionOutcome fkVsCheck = ActionExecutor.Execute(
            "ALTER TABLE TAlt ADD CONSTRAINT ck_talt FOREIGN KEY (PID) REFERENCES P (ID)",
            db,
            options: 128);
        Assert.False(fkVsCheck.Succeeded);
        Assert.Equal("NotModelled.DdlDuplicateConstraintName", fkVsCheck.Failure!.NotModelled);

        // PRIMARY KEY clashing with existing MSysObjects Type = 9 CHECK constraint name on a PK-less table.
        using var dbNoPk = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TNoPk (ID LONG, V LONG)", dbNoPk, options: 128).Succeeded);
        ActionOutcome addSharedCheck = ActionExecutor.Execute(
            "ALTER TABLE TNoPk ADD CONSTRAINT CK_Shared CHECK (V >= 0)",
            dbNoPk,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.True(addSharedCheck.Succeeded, addSharedCheck.Failure?.ToString());

        ActionOutcome pkVsCheck = ActionExecutor.Execute(
            "ALTER TABLE TNoPk ADD CONSTRAINT ck_shared PRIMARY KEY (ID)",
            dbNoPk,
            options: 128);
        Assert.False(pkVsCheck.Succeeded);
        Assert.Equal("NotModelled.DdlDuplicateConstraintName", pkVsCheck.Failure!.NotModelled);
    }
}
