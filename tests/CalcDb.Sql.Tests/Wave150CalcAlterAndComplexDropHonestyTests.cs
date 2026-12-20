using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Isam.Transactions;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 150 Track 2 tests for:
/// <list type="bullet">
/// <item><c>evidence/r-cplx-rebuild/calc-schema-change</c> (<c>c1a2d8eff3.a1</c> calls 43, 62, 77..80, 84, 92):
/// shared ACCDB SQL <c>ALTER TABLE ... ALTER COLUMN</c> on a table whose calculated column references a missing/renamed
/// field fails DAO <c>3799</c> (<c>"Could not find field 'A'."</c>) with 0 bytes written; valid calculated-table and
/// non-SQL/exclusive/non-type-change neighbours refuse honestly as <c>NotModelled.DdlAlterColumnOnCalculatedTable</c>.</item>
/// <item><c>evidence/r-cplx-rebuild/desc-rename-drop</c> (<c>3644cd1ae0.a1</c> calls 17, 50, 83, 99, 111),
/// <c>evidence/r-fix-cat-txn/cx-drop-complex-column-refreshed</c> (<c>fbd01cceae.a1</c>), and
/// <c>evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb</c> (<c>a2871bf4f5.a1</c>): shared ACCDB SQL
/// <c>ALTER TABLE ... DROP COLUMN</c> on trailing complex (<c>0x12</c>) columns succeeds while unrecorded neighbours
/// (DAO/ADO routes, non-trailing complex columns, etc.) refuse honestly as <c>NotModelled.DdlDropComplexColumn</c>
/// (instead of falsely raising ACE <c>3280</c> from internal complex indexes) and regular indexed columns still raise
/// <c>3280</c>.</item>
/// </list>
/// </summary>
public sealed class Wave150CalcAlterAndComplexDropHonestyTests
{
    private const string CalcRebuildAccdbSha = "da6db6ad8b79a461db18ca2d4392132713ea644815152641ef6193290c5fdfd5";
    private const string MvTextAccdbSha = "2233efae95e2757c5009cbf3df66b9232d3440de6b5176e0ec4ed8ff730d81ba";

    [Fact]
    public void Calc_schema_change_alter_column_raises_3799_on_dangling_calculated_field_and_refuses_unrecorded_neighbours()
    {
        // evidence/r-cplx-rebuild/calc-schema-change (c1a2d8eff3.a1 calls 43, 62, 77..80, 84, 92).
        using var db = new WritableSqlFixture(CalcRebuildAccdbSha);

        // 1. Before rename (all calculated expressions valid): ALTER COLUMN B TEXT(10) is unrecorded -> NotModelled, 0 B written.
        byte[] beforeValid = db.Image.Snapshot();
        ActionOutcome validCalcAlter = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN B TEXT(10)", db);
        Assert.False(validCalcAlter.Succeeded);
        Assert.True(validCalcAlter.Failure!.IsNotModelled);
        Assert.Contains("NotModelled.DdlAlterColumnOnCalculatedTable", validCalcAlter.Failure.Message, StringComparison.Ordinal);
        Assert.Equal(beforeValid, db.Image.Snapshot());

        // 2. Rename T.A -> A2 (call 43) and DROP COLUMN D (call 62).
        SchemaWriter? sw = db.OpenSchemaWriter(out string? swFail);
        Assert.NotNull(sw);
        Assert.Null(swFail);
        SchemaOutcome renameA = sw!.RenameColumn(db.Workspace, new RenameColumnRequest("T", "A", "A2", SchemaRoute.Dao), db.NowDateBits());
        Assert.True(renameA.Succeeded, renameA.Refused?.ToString() ?? renameA.Accepted.Detail);
        db.OnSchemaPublished(renameA.ExtentPages);

        ActionOutcome dropD = ActionExecutor.Execute("ALTER TABLE T DROP COLUMN D", db);
        Assert.True(dropD.Succeeded, dropD.Failure?.ToString());

        // 3. Call 77: ALTER TABLE T ALTER COLUMN B TEXT(10) -> DAO 3799 "Could not find field 'A'." with 0 B written.
        byte[] beforeCall77 = db.Image.Snapshot();
        ActionOutcome alterB = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN B TEXT(10)", db);
        Assert.False(alterB.Succeeded);
        Assert.NotNull(alterB.Failure);
        Assert.False(alterB.Failure!.IsNotModelled);
        Assert.Equal(3799, alterB.Failure.Number);
        Assert.Equal("Could not find field 'A'.", alterB.Failure.Message);
        Assert.Equal(beforeCall77, db.Image.Snapshot());
        Assert.Equal(NativeTypes.Double, db.Table("T")!.Columns.Single(c => c.Name == "B").TypeCode);

        // 4. Unrecorded neighbours on the same broken-calculated table refuse honestly with 0 B written:
        //    ADO route, SetRequired (NOT NULL), ReseedCounter (AutoNumber), and null RuleBinder.
        ActionOutcome adoAlter = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN B TEXT(10)", db, source: ActionErrorSource.Ado);
        Assert.False(adoAlter.Succeeded);
        Assert.True(adoAlter.Failure!.IsNotModelled);
        Assert.Contains("NotModelled.DdlAlterColumnOnCalculatedTable", adoAlter.Failure.Message, StringComparison.Ordinal);
        Assert.Equal(beforeCall77, db.Image.Snapshot());

        ActionOutcome setReq = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN B DOUBLE NOT NULL", db);
        Assert.False(setReq.Succeeded);
        Assert.True(setReq.Failure!.IsNotModelled);
        Assert.Contains("NotModelled.DdlAlterColumnOnCalculatedTable", setReq.Failure.Message, StringComparison.Ordinal);
        Assert.Equal(beforeCall77, db.Image.Snapshot());

        // Gate 4 Finding 3: ModifyTypeOrSize combined with NOT NULL (SetRequired: true) must NOT slip into 3799.
        ActionOutcome widenNotNull = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN S TEXT(50) NOT NULL", db);
        Assert.False(widenNotNull.Succeeded);
        Assert.True(widenNotNull.Failure!.IsNotModelled);
        Assert.Contains("NotModelled.DdlAlterColumnOnCalculatedTable", widenNotNull.Failure.Message, StringComparison.Ordinal);
        Assert.Equal(beforeCall77, db.Image.Snapshot());

        ActionOutcome reseed = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN ID COUNTER(10, 1)", db);
        Assert.False(reseed.Succeeded);
        Assert.True(reseed.Failure!.IsNotModelled);
        Assert.Contains("NotModelled.DdlAlterColumnOnCalculatedTable", reseed.Failure.Message, StringComparison.Ordinal);
        Assert.Equal(beforeCall77, db.Image.Snapshot());

        SchemaWriter swDirect = db.OpenSchemaWriter(out _)!;
        SchemaOutcome noBinder = swDirect.AlterModifyColumn(
            db.Workspace,
            new AlterModifyColumnRequest("T", "B", AlterColumnKind.ModifyTypeOrSize, SchemaRoute.Sql, TargetType: NewFieldType.Text, TargetSize: 10, RuleBinder: null),
            db.NowDateBits());
        Assert.False(noBinder.Succeeded);
        Assert.Null(noBinder.Refused?.Error);
        Assert.Contains("NotModelled.DdlAlterColumnOnCalculatedTable", noBinder.Refused?.NotWritten, StringComparison.Ordinal);
        Assert.Equal(beforeCall77, db.Image.Snapshot());

        // Exclusive session neighbour: refuses honestly (0 B written) rather than generalizing shared 3799.
        using var dbExcl = new WritableSqlFixture(beforeCall77, exclusive: true);
        ActionOutcome excl = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN B TEXT(10)", dbExcl);
        Assert.False(excl.Succeeded);
        Assert.True(excl.Failure!.IsNotModelled);
        Assert.Contains("NotModelled.DdlAlterColumnOnCalculatedTable", excl.Failure.Message, StringComparison.Ordinal);
        Assert.Equal(beforeCall77, dbExcl.Image.Snapshot());

        // 5. Call 92 still succeeds: ALTER TABLE T DROP COLUMN C_text.
        using var db2 = new WritableSqlFixture(beforeCall77);
        ActionOutcome dropCalc = ActionExecutor.Execute("ALTER TABLE T DROP COLUMN C_text", db2);
        Assert.True(dropCalc.Succeeded, dropCalc.Failure?.ToString());
        Assert.DoesNotContain(db2.Table("T")!.Columns, c => c.Name == "C_text");
    }

    [Fact]
    public void Drop_complex_column_refuses_honestly_as_NotModelled_instead_of_false_3280_while_pk_still_raises_3280()
    {
        // evidence/r-cplx-rebuild/desc-rename-drop (3644cd1ae0.a1 calls 17, 50, 83, 99, 111) and
        // evidence/r-fix-cat-txn/cx-drop-complex-column-refreshed (fbd01cceae.a1).
        using var db = new WritableSqlFixture(MvTextAccdbSha);

        // Call 17: T.Tags -> Tags2
        SchemaWriter sw1 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome renField = sw1.RenameColumn(db.Workspace, new RenameColumnRequest("T", "Tags", "Tags2", SchemaRoute.Dao), db.NowDateBits());
        Assert.True(renField.Succeeded, renField.Refused?.ToString() ?? renField.Accepted.Detail);
        db.OnSchemaPublished(renField.ExtentPages);

        // Call 50: T -> T2
        SchemaWriter sw2 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome renTable = sw2.RenameTable(db.Workspace, new RenameTableRequest("T", "T2", SchemaRoute.Dao), db.NowDateBits());
        Assert.True(renTable.Succeeded, renTable.Refused?.ToString() ?? renTable.Accepted.Detail);
        db.OnSchemaPublished(renTable.ExtentPages);

        // Call 83: Append ComplexLong (104) field Extra
        SchemaWriter sw3 = db.OpenSchemaWriter(out _)!;
        SchemaOutcome addExtra = sw3.AddField(
            db.Workspace,
            new AddFieldRequest("T2", new NewField("Extra", NewFieldType.ComplexLong), SchemaRoute.Dao),
            db.NowDateBits());
        Assert.True(addExtra.Succeeded, addExtra.Refused?.ToString() ?? addExtra.Accepted.Detail);
        db.OnSchemaPublished(addExtra.ExtentPages);

        byte[] beforeDrops = db.Image.Snapshot();

        // Unrecorded neighbours (DAO route, ADO route, exclusive session, non-trailing Tags2) refuse honestly as
        // NotModelled.DdlDropComplexColumn before the 3280 index check, writing 0 B.
        SchemaWriter swDirect = db.OpenSchemaWriter(out _)!;
        SchemaOutcome daoDrop = swDirect.AlterDropColumn(db.Workspace, new AlterDropColumnRequest("T2", "Extra", SchemaRoute.Dao), db.NowDateBits());
        Assert.False(daoDrop.Succeeded);
        Assert.Null(daoDrop.Refused?.Error);
        Assert.StartsWith("NotModelled.DdlDropComplexColumn:", daoDrop.Refused?.NotWritten, StringComparison.Ordinal);
        Assert.Equal(beforeDrops, db.Image.Snapshot());

        ActionOutcome adoDrop = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Extra", db, source: ActionErrorSource.Ado);
        Assert.False(adoDrop.Succeeded);
        Assert.True(adoDrop.Failure!.IsNotModelled);
        Assert.Equal("NotModelled.DdlDropComplexColumn", adoDrop.Failure.NotModelled);
        Assert.Equal(beforeDrops, db.Image.Snapshot());

        ActionOutcome nonTrailingDrop = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Tags2", db);
        Assert.False(nonTrailingDrop.Succeeded);
        Assert.True(nonTrailingDrop.Failure!.IsNotModelled);
        Assert.Equal("NotModelled.DdlDropComplexColumn", nonTrailingDrop.Failure.NotModelled);
        Assert.Equal(beforeDrops, db.Image.Snapshot());

        // Control: dropping indexed PK column ID still raises ACE 3280 with 0 B written.
        ActionOutcome dropId = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN ID", db);
        Assert.False(dropId.Succeeded);
        Assert.NotNull(dropId.Failure);
        Assert.False(dropId.Failure!.IsNotModelled);
        Assert.Equal(3280, dropId.Failure.Number);
        Assert.Equal(beforeDrops, db.Image.Snapshot());

        // Wave 156 (evidence/r-q88-ready-gate/ddl-drop-complex-empty-and-populated-accdb a2871bf4f5.a1;
        // evidence/r-cplx-rebuild/desc-rename-drop 3644cd1ae0.a1 calls 99, 111): shared ACCDB SQL DROP COLUMN
        // succeeds for trailing ComplexLong Extra and then ComplexText Tags2.
        ActionOutcome dropExtra = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Extra", db);
        Assert.True(dropExtra.Succeeded, dropExtra.Failure?.ToString());
        Assert.DoesNotContain(db.Table("T2")!.Columns, c => c.Name == "Extra");

        ActionOutcome dropTags2 = ActionExecutor.Execute("ALTER TABLE T2 DROP COLUMN Tags2", db);
        Assert.True(dropTags2.Succeeded, dropTags2.Failure?.ToString());
        Assert.DoesNotContain(db.Table("T2")!.Columns, c => c.Name == "Tags2");
        Assert.DoesNotContain(db.Table("T2")!.Columns, c => c.TypeCode == NativeTypes.Complex);
    }
}
