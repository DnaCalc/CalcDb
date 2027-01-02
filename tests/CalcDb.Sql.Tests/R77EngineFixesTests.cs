using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Parity tests for the r-q77 engine fixes:
/// <list type="bullet">
/// <item><c>BUG-HRV-139</c>, <c>BUG-HRV-149</c>, <c>BUG-HRV-158</c>, <c>BUG-HRV-150</c>, <c>BUG-HRV-152</c>,
/// <c>BUG-HRV-157</c>, <c>BUG-HRV-171</c>: <c>evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr</c> (<c>354891b4ce.a1</c>).</item>
/// <item><c>BUG-SMP-109</c>, <c>BUG-HRV-146</c>: <c>evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl</c> (<c>d131660665.a1</c>).</item>
/// </list>
/// </summary>
public sealed class R77EngineFixesTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void Sibling_select_aliases_expand_while_where_and_orderby_raise_3061_and_shadowing_stays_refused()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 208-217).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE SrcExpr (Id LONG CONSTRAINT PK_SrcExpr PRIMARY KEY, A LONG, B LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO SrcExpr VALUES (1, 10, 20)", db).Succeeded);

        List<Cell[]> r1 = ReadAllRows(db, "SELECT A + 1 AS X, X * 2 AS Y FROM SrcExpr", out IReadOnlyList<ResultColumn> c1);
        Assert.Single(r1);
        Assert.Equal(["X", "Y"], c1.Select(c => c.Name).ToArray());
        Assert.Equal([4, 4], c1.Select(c => c.FieldType).ToArray());
        Assert.Equal((VarType.I4, 11), (r1[0][0].Vt, r1[0][0].I4));
        Assert.Equal((VarType.I4, 22), (r1[0][1].Vt, r1[0][1].I4));

        List<Cell[]> r2 = ReadAllRows(db, "SELECT A AS X, X + 1 AS Y FROM SrcExpr", out _);
        Assert.Single(r2);
        Assert.Equal(10, r2[0][0].I4);
        Assert.Equal(11, r2[0][1].I4);

        // Chained 3-step sibling alias and ORDER BY positional reference to an alias-expanded expression.
        List<Cell[]> r3 = ReadAllRows(db, "SELECT A AS W, W + 1 AS X, X * 2 AS Y FROM SrcExpr ORDER BY 3", out _);
        Assert.Single(r3);
        Assert.Equal([10, 11, 22], [.. r3[0].Select(v => v.I4)]);

        // WHERE X > 5 and ORDER BY X treat X as an unbound parameter -> 3061 ("Too few parameters. Expected 1.").
        AssertSelectOpenError(db, "SELECT A + 1 AS X FROM SrcExpr WHERE X > 5", 3061);
        AssertSelectOpenError(db, "SELECT A + 1 AS X FROM SrcExpr ORDER BY X", 3061);

        // Alias shadowing a base column stays refused cleanly (NotModelled.AliasShadowsColumn).
        using BoundSelect? shadowed = BoundSelect.Prepare("SELECT A AS Id, Id + 1 AS NextId FROM SrcExpr", db, out SqlFailure? shadowFail);
        Assert.Null(shadowed);
        Assert.Equal("NotModelled.AliasShadowsColumn", shadowFail?.NotModelled);
    }

    [Fact]
    public void Insert_into_select_without_column_list_fails_3352_on_unaliased_expr_and_3127_on_aliased()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 154-157).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE SrcExpr (Id LONG CONSTRAINT PK_SE PRIMARY KEY, A LONG, B LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE DstExpr (Id LONG CONSTRAINT PK_DE PRIMARY KEY, S LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO SrcExpr VALUES (1, 10, 20)", db).Succeeded);

        ActionOutcome o1 = ActionExecutor.Execute("INSERT INTO DstExpr SELECT A + B FROM SrcExpr", db);
        Assert.False(o1.Succeeded);
        Assert.Equal(3352, o1.Failure?.Number);
        Assert.Equal("No destination field name in INSERT INTO statement (A + B).", o1.Failure?.Message);

        ActionOutcome o2 = ActionExecutor.Execute("INSERT INTO DstExpr SELECT A + B AS Other FROM SrcExpr", db);
        Assert.False(o2.Succeeded);
        Assert.Equal(3127, o2.Failure?.Number);
    }

    [Fact]
    public void Self_referencing_and_one_to_one_sql_ddl_foreign_keys_enforce_and_match_ace16_layout()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 113-137).
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        // 1. CREATE TABLE SelfA with inline self-FK.
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE SelfA (Id LONG CONSTRAINT PK_SelfA PRIMARY KEY, ParentId LONG, CONSTRAINT FK_SelfA FOREIGN KEY (ParentId) REFERENCES SelfA (Id))",
            db).Succeeded);
        TableDefinition selfA = db.Table("SelfA")!;
        Assert.Equal(2, selfA.PhysicalIndexes.Count);
        Assert.Equal(D.IndexDescriptor.PrimaryKeyType | D.IndexDescriptor.UniqueFlag | D.IndexDescriptor.RequiredFlag | 0x80, selfA.PhysicalIndexes[0].Flags);
        Assert.Equal((byte)0x80, selfA.PhysicalIndexes[1].Flags);
        Assert.Equal(3, selfA.LogicalIndexes.Count);
        Assert.Contains(selfA.LogicalIndexes, li => li.Name == "PK_SelfA" && li.IndexType == D.IndexDescriptor.PrimaryKeyType);
        Assert.Contains(selfA.LogicalIndexes, li => li.Name == "FK_SelfA" && li.IndexType == D.IndexDescriptor.ForeignKeyType);
        Assert.Contains(selfA.LogicalIndexes, li => li.Name.StartsWith(".r", StringComparison.Ordinal) && li.IndexType == D.IndexDescriptor.ForeignKeyType);

        Assert.True(ActionExecutor.Execute("INSERT INTO SelfA VALUES (1, NULL)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO SelfA VALUES (2, 1)", db).Succeeded);
        ActionOutcome selfAOrphan = ActionExecutor.Execute("INSERT INTO SelfA VALUES (3, 99)", db, options: 128);
        Assert.False(selfAOrphan.Succeeded);
        Assert.Equal(3201, selfAOrphan.Failure?.Number);
        ActionOutcome selfADelParent = ActionExecutor.Execute("DELETE FROM SelfA WHERE Id = 1", db, options: 128);
        Assert.False(selfADelParent.Succeeded);
        Assert.Equal(3200, selfADelParent.Failure?.Number);

        // 2. ALTER TABLE SelfB ADD CONSTRAINT FK_SelfB.
        Assert.True(ActionExecutor.Execute("CREATE TABLE SelfB (Id LONG CONSTRAINT PK_SelfB PRIMARY KEY, ParentId LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE SelfB ADD CONSTRAINT FK_SelfB FOREIGN KEY (ParentId) REFERENCES SelfB (Id)", db).Succeeded);
        TableDefinition selfB = db.Table("SelfB")!;
        Assert.Equal(2, selfB.PhysicalIndexes.Count);
        Assert.Equal(3, selfB.LogicalIndexes.Count);
        Assert.True(ActionExecutor.Execute("INSERT INTO SelfB VALUES (1, NULL)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO SelfB VALUES (2, 1)", db).Succeeded);
        ActionOutcome selfBOrphan = ActionExecutor.Execute("INSERT INTO SelfB VALUES (3, 99)", db, options: 128);
        Assert.Equal(3201, selfBOrphan.Failure?.Number);
        ActionOutcome selfBDelParent = ActionExecutor.Execute("DELETE FROM SelfB WHERE Id = 1", db, options: 128);
        Assert.Equal(3200, selfBDelParent.Failure?.Number);

        // 3. 1-to-1 PK-overlapping FK on OneC -> OneP (Attributes = 0, 2 physical indexes).
        Assert.True(ActionExecutor.Execute("CREATE TABLE OneP (Id LONG CONSTRAINT PK_OneP PRIMARY KEY, PVal TEXT(20))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE OneC (Id LONG CONSTRAINT PK_OneC PRIMARY KEY, CVal TEXT(20))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE OneC ADD CONSTRAINT FK_OneC_OneP FOREIGN KEY (Id) REFERENCES OneP (Id)", db).Succeeded);
        TableDefinition oneC = db.Table("OneC")!;
        Assert.Equal(2, oneC.PhysicalIndexes.Count);
        Assert.Equal((byte)0x80, oneC.PhysicalIndexes[1].Flags);
        Assert.Equal(2, oneC.LogicalIndexes.Count);

        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _, overlay: db.Workspace.OverlayOf(db.Cache))!;
        IReadOnlyList<Relationship> rels = RelationshipCatalog.Read(db.Cache, D, cat, db.PageCount, out _, db.Workspace.OverlayOf(db.Cache))!;
        Relationship oneRel = rels.Single(r => r.Name == "FK_OneC_OneP");
        Assert.Equal(0, oneRel.Attributes);

        Assert.True(ActionExecutor.Execute("INSERT INTO OneP VALUES (1, 'p1')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO OneC VALUES (1, 'c1')", db).Succeeded);
        Assert.Equal(3201, ActionExecutor.Execute("INSERT INTO OneC VALUES (99, 'bad')", db, options: 128).Failure?.Number);
        Assert.Equal(3022, ActionExecutor.Execute("INSERT INTO OneC VALUES (1, 'dup')", db, options: 128).Failure?.Number);
        Assert.Equal(3200, ActionExecutor.Execute("DELETE FROM OneP WHERE Id = 1", db, options: 128).Failure?.Number);
    }

    [Fact]
    public void Parent_sql_delete_failing_multiple_fks_reports_first_in_msysrelationships_order()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 146-150).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Par2 (Id LONG CONSTRAINT PK_Par2 PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE ChA (Id LONG CONSTRAINT PK_ChA PRIMARY KEY, PId LONG CONSTRAINT FK_ChA REFERENCES Par2(Id))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE ChB (Id LONG CONSTRAINT PK_ChB PRIMARY KEY, PId LONG CONSTRAINT FK_ChB REFERENCES Par2(Id))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Par2 VALUES (1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO ChA VALUES (1, 1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO ChB VALUES (1, 1)", db).Succeeded);

        ActionOutcome del = ActionExecutor.Execute("DELETE FROM Par2 WHERE Id = 1", db, options: 128);
        Assert.False(del.Succeeded);
        Assert.Equal(3200, del.Failure?.Number);
        Assert.Contains("ChA", del.Failure?.Message);
    }

    [Fact]
    public void Sum_iif_conditional_supports_currency_and_all_recorded_numeric_types_with_zero_or_null()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 180-193).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute(
            "CREATE TABLE TSum (Id COUNTER CONSTRAINT PK_TSum PRIMARY KEY, Flag LONG, C_YesNo YESNO, C_Byte BYTE, C_Short SHORT, C_Long LONG, C_Sng SINGLE, C_Dbl DOUBLE, C_Cur CURRENCY)",
            db).Succeeded);
        BoundDdl addDec = DdlBinder.Prepare("ALTER TABLE TSum ADD COLUMN C_Dec DECIMAL(10, 4)", db, out SqlFailure? addDecFail, SchemaRoute.Ado)!;
        Assert.Null(addDecFail);
        Assert.True(DdlExecutor.Execute(addDec, db, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE TSum ADD COLUMN C_BigInt BIGINT", db).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO TSum (Flag, C_YesNo, C_Byte, C_Short, C_Long, C_Sng, C_Dbl, C_Cur, C_Dec, C_BigInt) VALUES (1, -1, 2, 3, 4, 1.5, 2.5, 10.25, 12.3456, 100)",
            db).Succeeded);
        Assert.True(ActionExecutor.Execute(
            "INSERT INTO TSum (Flag, C_YesNo, C_Byte, C_Short, C_Long, C_Sng, C_Dbl, C_Cur, C_Dec, C_BigInt) VALUES (0, 0, 5, 6, 7, 3.5, 4.5, 99.75, 50.0, 200)",
            db).Succeeded);

        foreach (string elseArm in new[] { "0", "Null" })
        {
            string sql =
                $"SELECT Sum(IIf(Flag=1, Id, {elseArm})) AS S_Id, " +
                $"Sum(IIf(Flag=1, C_YesNo, {elseArm})) AS S_Yn, " +
                $"Sum(IIf(Flag=1, C_Byte, {elseArm})) AS S_By, " +
                $"Sum(IIf(Flag=1, C_Short, {elseArm})) AS S_Sh, " +
                $"Sum(IIf(Flag=1, C_Long, {elseArm})) AS S_Lg, " +
                $"Sum(IIf(Flag=1, C_Sng, {elseArm})) AS S_Sg, " +
                $"Sum(IIf(Flag=1, C_Dbl, {elseArm})) AS S_Db, " +
                $"Sum(IIf(Flag=1, C_Cur, {elseArm})) AS S_Cu, " +
                $"Sum(IIf(Flag=1, C_Dec, {elseArm})) AS S_Dc " +
                "FROM TSum";
            List<Cell[]> rows = ReadAllRows(db, sql, out IReadOnlyList<ResultColumn> cols);
            Assert.Single(rows);
            Assert.Equal([7, 7, 7, 7, 7, 7, 7, 5, 7], cols.Select(c => c.FieldType).ToArray());
            Assert.All(cols, c => Assert.Equal(8, c.Size));
            Assert.Equal(VarType.R8, rows[0][0].Vt);
            Assert.Equal(1.0, rows[0][0].R8);
            Assert.Equal(-1.0, rows[0][1].R8);
            Assert.Equal(2.0, rows[0][2].R8);
            Assert.Equal(3.0, rows[0][3].R8);
            Assert.Equal(4.0, rows[0][4].R8);
            Assert.Equal(1.5, rows[0][5].R8);
            Assert.Equal(2.5, rows[0][6].R8);
            Assert.Equal(VarType.Currency, rows[0][7].Vt);
            Assert.Equal(102500L, rows[0][7].Cy);
            Assert.Equal(VarType.R8, rows[0][8].Vt);
            Assert.Equal(12.3456, rows[0][8].R8, 4);
        }

        // evidence/r-q126-order-agg-union/mixed-order-group-distinct-accdb (m41) & agg-mixed-and-edge-types-accdb (a64, a67):
        // Sum(IIf(Flag=1, C_BigInt, 0)) now binds as Double (Field.Type 7, Size 8) and executes cleanly.
        using (BoundSelect? biPlan = BoundSelect.Prepare("SELECT Sum(IIf(Flag=1, C_BigInt, 0)) AS S_Bi FROM TSum", db, out SqlFailure? biFail))
        {
            Assert.Null(biFail);
            Assert.NotNull(biPlan);
            Assert.Equal(7, biPlan!.Columns[0].FieldType);
            Assert.Equal(8, biPlan.Columns[0].Size);
        }
    }

    [Fact]
    public void Group_by_datepart_projects_long_and_alias_fails_3122()
    {
        // evidence/r-q77-lab-ready-gate/compactor-complex-self-fk-insert-select-and-group-expr (354891b4ce.a1 calls 199-207).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TEv (Id LONG CONSTRAINT PK_TEv PRIMARY KEY, Dt DATETIME, Amt CURRENCY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TEv VALUES (1, #2025-01-10#, 10.00)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TEv VALUES (2, #2025-01-20#, 20.00)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TEv VALUES (3, #2025-02-05#, 30.00)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TEv VALUES (4, #2026-01-15#, 40.00)", db).Succeeded);

        List<Cell[]> r1 = ReadAllRows(db, "SELECT DatePart('yyyy', Dt) AS Yr, Sum(Amt) AS Tot FROM TEv GROUP BY DatePart('yyyy', Dt) ORDER BY DatePart('yyyy', Dt)", out IReadOnlyList<ResultColumn> c1);
        Assert.Equal(2, r1.Count);
        Assert.Equal([4, 5], c1.Select(c => c.FieldType).ToArray());
        Assert.Equal((VarType.I4, 2025), (r1[0][0].Vt, r1[0][0].I4));
        Assert.Equal((VarType.Currency, 600000L), (r1[0][1].Vt, r1[0][1].Cy));
        Assert.Equal((VarType.I4, 2026), (r1[1][0].Vt, r1[1][0].I4));
        Assert.Equal((VarType.Currency, 400000L), (r1[1][1].Vt, r1[1][1].Cy));

        List<Cell[]> r2 = ReadAllRows(db, "SELECT DatePart('m', Dt) AS Mo, Count(*) AS Cnt FROM TEv GROUP BY DatePart('m', Dt) ORDER BY 1", out _);
        Assert.Equal(2, r2.Count);
        Assert.Equal((1, 3), (r2[0][0].I4, r2[0][1].I4));
        Assert.Equal((2, 1), (r2[1][0].I4, r2[1][1].I4));

        using BoundSelect? aliasFailPlan = BoundSelect.Prepare("SELECT DatePart('yyyy', Dt) AS Yr, Sum(Amt) AS Tot FROM TEv GROUP BY Yr", db, out SqlFailure? aliasFail);
        Assert.Null(aliasFailPlan);
        Assert.Equal(3122, aliasFail?.Number);
    }

    [Fact]
    public unsafe void Querydef_insert_and_delete_parameters_including_byte_compile_save_and_render()
    {
        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 calls 5-75).
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        QueryDefinitionCompilation qInsP = QueryDefinitionCompiler.Compile(
            "PARAMETERS pId Long, pB Byte, pTag Text(20); INSERT INTO TQ (Id, B, Tag) VALUES ([pId], [pB], [pTag]);");
        Assert.True(qInsP.Succeeded, qInsP.Failure?.ToString());
        Assert.Equal(QueryFamily.Append, qInsP.Family);
        SaveAndRenderQuery(db, "QInsP", qInsP, "PARAMETERS pId Long, pB Byte, pTag Text ( 20 );\r\nINSERT INTO TQ ( Id, B, Tag )\r\nVALUES ([pId], [pB], [pTag]);\r\n");

        QueryDefinitionCompilation qDelP = QueryDefinitionCompiler.Compile(
            "PARAMETERS pB Byte; DELETE FROM TQ WHERE B = [pB];");
        Assert.True(qDelP.Succeeded, qDelP.Failure?.ToString());
        Assert.Equal(QueryFamily.Delete, qDelP.Family);
        SaveAndRenderQuery(db, "QDelP", qDelP, "PARAMETERS pB Byte;\r\nDELETE *\r\nFROM TQ\r\nWHERE B = [pB];\r\n");

        QueryDefinitionCompilation qInsImp = QueryDefinitionCompiler.Compile(
            "INSERT INTO TQ (Id, B, Tag) VALUES ([pId], [pB], [pTag]);");
        Assert.True(qInsImp.Succeeded, qInsImp.Failure?.ToString());
        Assert.Equal(QueryFamily.Append, qInsImp.Family);
        SaveAndRenderQuery(db, "QInsImp", qInsImp, "INSERT INTO TQ ( Id, B, Tag )\r\nVALUES ([pId], [pB], [pTag]);\r\n");

        Assert.True(ActionExecutor.Execute("CREATE TABLE TQ (Id LONG CONSTRAINT PK_TQ PRIMARY KEY, B BYTE, Tag TEXT(20))", db).Succeeded);
        using BoundAction? boundInsP = BoundAction.Prepare(
            "PARAMETERS pId Long, pB Byte, pTag Text(20); INSERT INTO TQ (Id, B, Tag) VALUES ([pId], [pB], [pTag]);",
            db,
            out SqlFailure? insBindFail);
        Assert.Null(insBindFail);
        Assert.Equal([4, 2, 10], boundInsP!.Parameters.Select(p => p.DaoType).ToArray());

        using BoundAction? boundInsImp = BoundAction.Prepare(
            "INSERT INTO TQ (Id, B, Tag) VALUES ([pId], [pB], [pTag]);",
            db,
            out SqlFailure? impBindFail);
        Assert.Null(impBindFail);
        Assert.Equal(["[pId]", "[pB]", "[pTag]"], boundInsImp!.Parameters.Select(p => p.Name).ToArray());
        Assert.Equal([10, 10, 10], boundInsImp.Parameters.Select(p => p.DaoType).ToArray());

        // d131660665.a1 calls 75-79: undeclared implicit [pId]/[pB] accept VT_I4 3, 77 and execute QInsImp.
        var vId = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 };
        var vB = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 77 };
        using OwnedVariant tagText = OwnedVariant.FromText("imp");
        Assert.Null(SqlParameters.Adapt(boundInsImp.Parameters[0], in vId, db.Context, out NativeVariant adaptedId));
        Assert.Null(SqlParameters.Adapt(boundInsImp.Parameters[1], in vB, db.Context, out NativeVariant adaptedB));
        Assert.Null(SqlParameters.Adapt(boundInsImp.Parameters[2], *tagText.Pointer, db.Context, out NativeVariant adaptedTag));
        try
        {
            ActionOutcome insImpOutcome = ActionExecutor.Execute(
                boundInsImp,
                db,
                options: 128,
                parameters: [adaptedId, adaptedB, adaptedTag]);
            Assert.True(insImpOutcome.Succeeded, insImpOutcome.Failure?.ToString());
            Assert.Equal(1, insImpOutcome.RecordsAffected);
        }
        finally
        {
            SqlParameters.Release(ref adaptedId);
            SqlParameters.Release(ref adaptedB);
            SqlParameters.Release(ref adaptedTag);
        }

        // d131660665.a1 calls 85-115: PARAMETERS p Byte; SELECT p AS POut, Id, B FROM TQ WHERE B = p.
        using BoundSelect? byteSelect = BoundSelect.Prepare(
            "PARAMETERS p Byte; SELECT p AS POut, Id, B FROM TQ WHERE B = p;",
            db,
            out SqlFailure? byteBindFail);
        Assert.Null(byteBindFail);
        Assert.Equal((2, (int?)2), (byteSelect!.Parameters[0].DaoType, byteSelect.Parameters[0].FieldType));
        Assert.Equal((2, 1), (byteSelect.Columns[0].FieldType, byteSelect.Columns[0].Size));

        var v255 = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 255 };
        var v256 = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 256 };
        var vNeg1 = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = -1 };
        Assert.Null(SqlParameters.Adapt(byteSelect.Parameters[0], in v255, db.Context, out NativeVariant adapted255));
        Assert.Equal((ushort)VarType.UI1, adapted255.Vt);
        Assert.Equal(255L, adapted255.Int64);
        SqlParameters.Release(ref adapted255);
        Assert.Equal(3421, SqlParameters.Adapt(byteSelect.Parameters[0], in v256, db.Context, out _)?.Number);
        Assert.Equal(3421, SqlParameters.Adapt(byteSelect.Parameters[0], in vNeg1, db.Context, out _)?.Number);

        Assert.Null(SqlParameters.Adapt(byteSelect.Parameters[0], in vB, db.Context, out NativeVariant adapted77));
        try
        {
            using SelectCursor? byteCursor = SelectCursor.Open(byteSelect, db, ResultKind.Snapshot, [adapted77], out SqlFailure? byteOpenFail);
            Assert.Null(byteOpenFail);
            Assert.False(byteCursor!.Eof);
            Assert.True(byteCursor.Read(0, out NativeVariant pOutVal, out _));
            Assert.True(byteCursor.Read(1, out NativeVariant idVal, out _));
            Assert.True(byteCursor.Read(2, out NativeVariant bVal, out _));
            Assert.Equal((ushort)VarType.UI1, pOutVal.Vt);
            Assert.Equal(77L, pOutVal.Int64);
            Assert.Equal((ushort)VarType.I4, idVal.Vt);
            Assert.Equal(3L, idVal.Int64);
            Assert.Equal((ushort)VarType.UI1, bVal.Vt);
            Assert.Equal(77L, bVal.Int64);
        }
        finally
        {
            SqlParameters.Release(ref adapted77);
        }
    }

    [Fact]
    public void Ado_ansi92_ddl_types_create_write_and_roundtrip_matching_ace16()
    {
        // evidence/r-q77-lab-ready-gate/querydef-action-params-tabledefs-append-and-ansi92-ddl (d131660665.a1 calls 305-346).
        using var db = new WritableSqlFixture(EmptyAccdbSha);

        string ddl = "CREATE TABLE AnsiT1 (Id INT CONSTRAINT PK_Ansi1 PRIMARY KEY, C_Tiny TINYINT, C_SmallDt SMALLDATETIME, C_NChar NCHAR(10), C_NVarChar NVARCHAR(20), C_NText NTEXT, C_Num NUMERIC(8, 3))";
        BoundDdl? plan = DdlBinder.Prepare(ddl, db, out SqlFailure? ddlFail, SchemaRoute.Ado);
        Assert.Null(ddlFail);
        Assert.True(DdlExecutor.Execute(plan!, db, source: ActionErrorSource.Ado).Succeeded);

        TableDefinition td = db.Table("AnsiT1")!;
        Assert.Equal((NativeTypes.Byte, true, 1), (td.Columns[1].TypeCode, td.Columns[1].IsFixed, td.Columns[1].Length));
        Assert.Equal((NativeTypes.DateTime, true, 8), (td.Columns[2].TypeCode, td.Columns[2].IsFixed, td.Columns[2].Length));
        Assert.Equal((NativeTypes.Text, true, 20), (td.Columns[3].TypeCode, td.Columns[3].IsFixed, td.Columns[3].Length));
        Assert.Equal((NativeTypes.Text, false, 40), (td.Columns[4].TypeCode, td.Columns[4].IsFixed, td.Columns[4].Length));
        Assert.Equal((NativeTypes.Memo, false, 0), (td.Columns[5].TypeCode, td.Columns[5].IsFixed, td.Columns[5].Length));
        Assert.Equal((NativeTypes.Numeric, true, (byte)8, (byte)3), (td.Columns[6].TypeCode, td.Columns[6].IsFixed, td.Columns[6].NumericPrecision, td.Columns[6].NumericScale));

        Assert.True(ActionExecutor.Execute("INSERT INTO AnsiT1 VALUES (1, 200, '2026-02-15 14:30:00', 'abc', 'def', 'longtext', 12345.678)", db, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO AnsiT1 VALUES (2, -1, '2026-02-01', 'x', 'y', 'z', 1.5)", db, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO AnsiT1 VALUES (3, 256, '2026-02-01', 'x', 'y', 'z', 1.5)", db, source: ActionErrorSource.Ado).Succeeded);

        List<Cell[]> rows = ReadAllRows(db, "SELECT Id, C_Tiny, C_NChar, C_NVarChar, C_NText, C_Num FROM AnsiT1 ORDER BY Id", out _);
        Assert.Equal(3, rows.Count);
        Assert.Equal((byte)200, rows[0][1].UI1);
        Assert.Equal("abc       ", rows[0][2].Text);
        Assert.Equal("def", rows[0][3].Text);
        Assert.Equal("longtext", rows[0][4].Text);
        Assert.Equal(12345.678m, rows[0][5].Dec);

        Assert.Equal((byte)255, rows[1][1].UI1);
        Assert.Equal("x         ", rows[1][2].Text);
        Assert.Equal(1.5m, rows[1][5].Dec);

        Assert.Equal((byte)0, rows[2][1].UI1);

        // Unrecorded NCHAR/ANSI-92 neighbours stay refused by name (Gate 4 Findings #2/#3):
        // indexing NCHAR, NCHAR NOT NULL / WITH COMPRESSION, and ANSI-92 types in ALTER TABLE ADD COLUMN / CREATE PROCEDURE.
        Assert.Equal("NotModelled.DdlUniqueConstraint", ActionExecutor.Execute(
            "CREATE TABLE BadNcUq (Id INT CONSTRAINT PK_BadNcUq PRIMARY KEY, Nc NCHAR(10) CONSTRAINT UQ_BadNc UNIQUE)",
            db, source: ActionErrorSource.Ado).Failure?.NotModelled);
        Assert.Equal("NotModelled.SchemaWriter", ActionExecutor.Execute(
            "CREATE INDEX IX_Nc ON AnsiT1 (C_NChar)",
            db, source: ActionErrorSource.Ado).Failure?.NotModelled);
        Assert.Null(DdlBinder.Prepare("CREATE TABLE BadNcNn (Id INT CONSTRAINT PK_BadNcNn PRIMARY KEY, Nc NCHAR(10) NOT NULL)", db, out SqlFailure? ncNnFail, SchemaRoute.Ado));
        Assert.Equal("NotModelled.DdlColumnNotNull", ncNnFail?.NotModelled);
        Assert.Null(DdlBinder.Prepare("ALTER TABLE AnsiT1 ADD COLUMN C2 NCHAR(10)", db, out SqlFailure? altNcFail, SchemaRoute.Ado));
        Assert.Equal("NotModelled.DdlAlterTypeSyntax", altNcFail?.NotModelled);
        Assert.Null(DdlBinder.Prepare("ALTER TABLE AnsiT1 ADD COLUMN C3 NVARCHAR(10)", db, out SqlFailure? altNvcFail, SchemaRoute.Ado));
        Assert.Equal("NotModelled.DdlAlterTypeSyntax", altNvcFail?.NotModelled);
    }

    private sealed record Cell(VarType Vt, int I4 = 0, byte UI1 = 0, double R8 = 0, long Cy = 0, string? Text = null, decimal Dec = 0);

    private static void SaveAndRenderQuery(WritableSqlFixture db, string name, QueryDefinitionCompilation compiled, string expectedRendered)
    {
        SchemaWriter writer = db.OpenSchemaWriter(out _)!;
        SchemaOutcome outcome = writer.CreateQueryDef(db.Workspace, new CreateQueryDefRequest(name, compiled.Family, compiled.Rows!), 0, 0, out _);
        Assert.True(outcome.Succeeded, $"{name}: {outcome.Refused?.NotWritten ?? outcome.Accepted.Detail}");
        db.OnSchemaPublished(outcome.ExtentPages);
        if (db.Workspace.NeedsCloseCommit(db.Cache))
        {
            Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        }
        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, D, db.PageCount, out _)!;
        SavedQuery q = QueryCatalog.Read(db.Cache, D, cat, db.PageCount, out _)!.Queries.Single(x => x.Name == name);
        RenderedSql rendered = QuerySql.Render(q);
        Assert.Null(rendered.NotModelled);
        Assert.Equal(expectedRendered, rendered.Text);
    }

    private static List<Cell[]> ReadAllRows(ISqlDatabase db, string sql, out IReadOnlyList<ResultColumn> columns)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, bindFail?.ToString());
        columns = [.. plan!.Columns];
        using SelectCursor? cursor = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.True(openFail is null, openFail?.ToString());
        Assert.NotNull(cursor);
        var rows = new List<Cell[]>();
        while (!cursor!.Eof)
        {
            var row = new Cell[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[i] = (VarType)v.Vt switch
                {
                    VarType.I4 => new Cell(VarType.I4, I4: (int)v.Int64),
                    VarType.UI1 => new Cell(VarType.UI1, UI1: (byte)v.Int64),
                    VarType.R8 => new Cell(VarType.R8, R8: v.Double),
                    VarType.Currency => new Cell(VarType.Currency, Cy: v.Int64),
                    VarType.Bstr => new Cell(VarType.Bstr, Text: new string(Bstrs.Chars(v.Pointer))),
                    VarType.Decimal => new Cell(VarType.Decimal, Dec: OwnedVariant.ReadDecimal(v).ToDecimal()),
                    _ => new Cell((VarType)v.Vt),
                };
            }
            rows.Add(row);
            cursor.MoveNext();
        }
        return rows;
    }

    private static void AssertSelectOpenError(ISqlDatabase db, string sql, int expectedError)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        if (bindFail is not null)
        {
            Assert.Equal(expectedError, bindFail.Number);
            return;
        }
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(cursor);
        Assert.Equal(expectedError, openFail?.Number);
    }
}
