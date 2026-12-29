using System.Globalization;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 115 Track 2 safety and binder regression tests covering <c>BUG-CRB-057</c> and <c>BUG-CRB-063</c>
/// (<c>II-10 §5</c>, <c>II-11 §§2-3, 9, 12-15, 28</c>, <c>R-SQL-1</c>, <c>R-SQL-2</c>, <c>R-CAT-1 CAT-Q</c>,
/// <c>R-SORT-3 Length510</c>).
/// </summary>
public sealed unsafe class Wave115SqlActionBinderSafetyTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Ado1bMainSha = "612dea90cd639ee52fd6abacf9033b19957eb30aa50f187b3774d50a74e33ea7";
    private const string WireDaoSha = "76ceb0c44e385678689da7e1bdb328c9c25230c28e1c18475ca13e7b01db85b7";

    // -------------------------------------------------------------------------
    // Bundle 1.1: ActionExecutor.CollectCandidates checks reader.Scan.LastFailure
    // -------------------------------------------------------------------------

    [Fact]
    public void Action_update_and_delete_abort_before_mutating_when_table_scan_hits_corrupt_page()
    {
        using var seed = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TScan (ID LONG, Pad TEXT(250))", seed, options: 128).Succeeded);
        string pad = new('x', 240);
        for (int i = 1; i <= 40; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TScan (ID, Pad) VALUES ({i}, '{pad}')", seed, options: 128).Succeeded);
        }
        TableDefinition table = seed.Table("TScan")!;
        IReadOnlyList<uint>? owned = UsageMaps.Pages(seed.Cache, FormatDescriptor.Jet4Family, table.OwnedMap, seed.Image.PageCount, out _);
        Assert.NotNull(owned);
        Assert.True(owned!.Count >= 2, $"expected >= 2 data pages, got {owned.Count}");

        byte[] baseImg = seed.Image.Snapshot();
        uint secondPage = owned[1];
        int pageSize = FormatDescriptor.Jet4Family.PageSize;

        // Corrupt the 2nd data page's first slot offset (offset 14..15) so DataPages.CheckedSlot fails during storage scan.
        byte[] updImg = (byte[])baseImg.Clone();
        int badSlotOffset = (int)(secondPage * pageSize) + 14;
        updImg[badSlotOffset] = 0xFF;
        updImg[badSlotOffset + 1] = 0x1F;
        using (var db = new WritableSqlFixture(updImg))
        {
            ActionOutcome upd = ActionExecutor.Execute("UPDATE TScan SET Pad = 'mutated' WHERE ID >= 1", db, options: 128);
            Assert.False(upd.Succeeded);
            Assert.Equal("NotModelled.Storage", upd.Failure!.NotModelled);

            // Row 1 on the intact first page must not have been mutated.
            Assert.Equal(baseImg.AsSpan((int)(owned[0] * pageSize), pageSize).ToArray(),
                db.Image.Snapshot().AsSpan((int)(owned[0] * pageSize), pageSize).ToArray());
        }

        byte[] delImg = (byte[])baseImg.Clone();
        delImg[badSlotOffset] = 0xFF;
        delImg[badSlotOffset + 1] = 0x1F;
        using (var db = new WritableSqlFixture(delImg))
        {
            ActionOutcome del = ActionExecutor.Execute("DELETE FROM TScan WHERE ID >= 1", db, options: 128);
            Assert.False(del.Succeeded);
            Assert.Equal("NotModelled.Storage", del.Failure!.NotModelled);

            // Row 1 on the intact first page must not have been deleted.
            Assert.Equal(baseImg.AsSpan((int)(owned[0] * pageSize), pageSize).ToArray(),
                db.Image.Snapshot().AsSpan((int)(owned[0] * pageSize), pageSize).ToArray());
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.2: PIVOT ... IN (...) quote unescaping, ScalarLiterals.TryDate,
    //             and unrecorded expression refusal
    // -------------------------------------------------------------------------

    [Fact]
    public void Pivot_in_unescapes_doubled_quotes_parses_dates_via_ole_and_refuses_unrecorded_expressions()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE Names (Grp TEXT(10), LastName TEXT(40), Amt LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Names VALUES ('g1', 'O''Brien', 10)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Names VALUES ('g1', 'Bob\"s', 25)", db).Succeeded);

        using (BoundSelect? plan = BoundSelect.Prepare(
            "TRANSFORM Sum(Amt) SELECT Grp FROM Names GROUP BY Grp PIVOT LastName IN ('O''Brien', \"Bob\"\"s\")",
            db,
            out SqlFailure? f))
        {
            Assert.Null(f);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["Grp", "O'Brien", "Bob\"s"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(cur.Read(1, out NativeVariant v1, out _));
            Assert.True(cur.Read(2, out NativeVariant v2, out _));
            Assert.Equal(10.0, v1.Double);
            Assert.Equal(25.0, v2.Double);
        }

        // #date# literals in PIVOT ... IN (...) parse via ScalarLiterals.TryDate (US literal locale 1033).
        Assert.True(ActionExecutor.Execute("CREATE TABLE Dates (Grp TEXT(10), Dt DATETIME, Amt LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Dates VALUES ('g1', #1/15/2024#, 7)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO Dates VALUES ('g1', #2024-02-03#, 9)", db).Succeeded);

        using (BoundSelect? dPlan = BoundSelect.Prepare(
            "TRANSFORM Sum(Amt) SELECT Grp FROM Dates GROUP BY Grp PIVOT Dt IN (#1/15/2024#, #2024-02-03#)",
            db,
            out SqlFailure? df))
        {
            Assert.Null(df);
            using SelectCursor? cur = SelectCursor.Open(dPlan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(["Grp", "2024/01/15", "2024/02/03"], cur!.Columns.Select(c => c.Name).ToArray());
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(cur.Read(1, out NativeVariant v1, out _));
            Assert.True(cur.Read(2, out NativeVariant v2, out _));
            Assert.Equal(7.0, v1.Double);
            Assert.Equal(9.0, v2.Double);
        }

        // Unrecorded non-literal expressions in PIVOT IN (...) refuse with NotModelled.PivotInExpression
        // (while recorded r-sql-13b/pivot-in-list-forms calls 25/75/85 stay admitted in Wave41CrosstabSqlTests).
        foreach (string exprSql in new[]
        {
            "TRANSFORM Sum(Amt) SELECT Grp FROM Names GROUP BY Grp PIVOT LastName IN (1 + 2)",
            "TRANSFORM Sum(Amt) SELECT Grp FROM Names GROUP BY Grp PIVOT LastName IN ('a' + 1)",
            "TRANSFORM Sum(Amt) SELECT Grp FROM Names GROUP BY Grp PIVOT LastName IN ('a' + 'b')",
            "TRANSFORM Sum(Amt) SELECT Grp FROM Names GROUP BY Grp PIVOT LastName IN ('a' = 'b')",
            "TRANSFORM Sum(Amt) SELECT Grp FROM Names GROUP BY Grp PIVOT LastName IN (Not True)",
        })
        {
            using BoundSelect? bad = BoundSelect.Prepare(exprSql, db, out SqlFailure? badFail);
            Assert.Null(bad);
            Assert.Equal("NotModelled.PivotInExpression", badFail?.NotModelled);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 1.3: ConvertForColumn DECIMAL(38, 0) VariantChangeTypeEx hr mapping
    // -------------------------------------------------------------------------

    [Fact]
    public void Decimal38_action_conversion_maps_type_mismatch_3464_overflow_6_and_nofail_update()
    {
        // evidence/r-ado-1b/param-decimal-scale & r-q53-conv-abspos-subq-loc/dao-draft-decimal-accdb:
        // r-ado-1b-main.accdb table T has column N of type DECIMAL(38, 0).
        using var db = new WritableSqlFixture(Ado1bMainSha);
        TableDefinition t = db.Table("T")!;
        ColumnDescriptor decCol = t.Columns.Single(c => c.Name == "N");
        Assert.Equal(NativeTypes.Numeric, decCol.TypeCode);
        Assert.Equal(38, decCol.NumericPrecision);
        Assert.Equal(0, decCol.NumericScale);

        // Bad text -> ACE 3464 (DataTypeMismatch), not NotModelled.ActionConversion.
        ActionOutcome badText = ActionExecutor.Execute("INSERT INTO T (ID, N) VALUES (901, 'abc')", db, options: 128);
        Assert.False(badText.Succeeded);
        Assert.False(badText.Failure!.IsNotModelled, badText.Failure.ToString());
        Assert.Equal(3464, badText.Failure.Number);

        // Overflow -> ACE 6 (Overflow), not NotModelled.ActionConversion.
        ActionOutcome overflow = ActionExecutor.Execute("INSERT INTO T (ID, N) VALUES (902, 99999999999999999999999999999)", db, options: 128);
        Assert.False(overflow.Succeeded);
        Assert.False(overflow.Failure!.IsNotModelled, overflow.Failure.ToString());
        Assert.Equal(6, overflow.Failure.Number);

        // UPDATE without dbFailOnError coerces failed RHS conversion cleanly instead of aborting NotModelled.ActionConversion.
        ActionOutcome updNoFail = ActionExecutor.Execute("UPDATE T SET N = 'abc' WHERE ID = 1", db, options: 0);
        Assert.True(updNoFail.Succeeded, updNoFail.Failure?.ToString());
    }

    // -------------------------------------------------------------------------
    // Bundle 1.4: CREATE VIEW / CREATE PROCEDURE trailing ;; / tokens,
    //             bracketed procedure params, and QueryDefinitionCompiler startFlag
    // -------------------------------------------------------------------------

    [Fact]
    public void Create_view_and_procedure_reject_trailing_semicolons_and_preserve_bracketed_params()
    {
        // Double semicolon / trailing tokens after terminating ';' refuse via NotModelled.DdlTrailingAfterSemicolon (matching ExpectEnd).
        foreach (string badSql in new[]
        {
            "CREATE VIEW V1 AS SELECT ID FROM T;;",
            "CREATE VIEW V1 AS SELECT ID FROM T; ;",
            "CREATE VIEW V1 AS SELECT ID FROM T; EXTRA",
            "CREATE PROCEDURE P1 AS SELECT ID FROM T;;",
            "CREATE PROCEDURE P1 (pId LONG) AS UPDATE T SET A = 1 WHERE ID = pId;;",
            "CREATE PROCEDURE P1 (pId LONG) AS SELECT ID FROM T WHERE ID = pId; SELECT 1",
            "CREATE PROCEDURE P1 AS PARAMETERS p Long; SELECT ID FROM T WHERE ID = p;;",
        })
        {
            Assert.Null(DdlParser.Parse(badSql, out SqlFailure? f, allowAdoCheck: true));
            Assert.NotNull(f);
            Assert.Equal("NotModelled.DdlTrailingAfterSemicolon", f!.NotModelled);
        }

        // Single trailing semicolon remains accepted (including semicolon inside string literal).
        Assert.NotNull(DdlParser.Parse("CREATE VIEW V1 AS SELECT ';' FROM T;", out SqlFailure? ok1, allowAdoCheck: true));
        Assert.Null(ok1);
        Assert.NotNull(DdlParser.Parse("CREATE PROCEDURE P1 (pId LONG) AS SELECT ID FROM T WHERE ID = pId;", out SqlFailure? ok2, allowAdoCheck: true));
        Assert.Null(ok2);

        // CREATE VIEW with leading PARAMETERS reaches DdlBinder's NotModelled.DdlCreateViewParameters instead of failing at parse.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG, A TEXT(20))", db).Succeeded);
        ActionOutcome viewParams = ActionExecutor.Execute(
            "CREATE VIEW VParam AS PARAMETERS p Long; SELECT ID FROM T WHERE ID = p",
            db,
            source: ActionErrorSource.Ado);
        Assert.False(viewParams.Succeeded);
        Assert.Equal("NotModelled.DdlCreateViewParameters", viewParams.Failure!.NotModelled);

        // Bracketed parameter names keep bracketing instead of splitting/injecting into PARAMETERS SQL.

        ActionOutcome spacedParam = ActionExecutor.Execute(
            "CREATE PROCEDURE PSpaced ([my param] LONG) AS SELECT ID, A FROM T WHERE ID = [my param]",
            db,
            source: ActionErrorSource.Ado);
        Assert.True(spacedParam.Succeeded, spacedParam.Failure?.ToString());

        // Injection-like bracketed parameter name compiles as a single bracketed parameter, never two parameters.
        ActionOutcome singleInjected = ActionExecutor.Execute(
            "CREATE PROCEDURE PBracket ([p Long, q] LONG) AS SELECT ID FROM T WHERE ID = [p Long, q]",
            db,
            source: ActionErrorSource.Ado);
        Assert.True(singleInjected.Succeeded, singleInjected.Failure?.ToString());

        CatalogSnapshot cat = CatalogBootstrap.Open(db.Cache, FormatDescriptor.Jet4Family, db.Image.PageCount, out _)!;
        QueryCatalog qcat = QueryCatalog.Read(db.Cache, FormatDescriptor.Jet4Family, cat, db.Image.PageCount, out _)!;
        SavedQuery qSpaced = qcat.Queries.Single(q => q.Name == "PSpaced");
        Assert.Single(qSpaced.DeclaredParameters);
        Assert.Equal("[my param]", qSpaced.DeclaredParameters[0].Name);
        SavedQuery qBracket = qcat.Queries.Single(q => q.Name == "PBracket");
        Assert.Single(qBracket.DeclaredParameters);
        Assert.Equal("[p Long, q]", qBracket.DeclaredParameters[0].Name);

        // Whitespace-only or inner-bracket parameter names refuse with NotModelled.QueryDefDelimitedIdentifier.
        ActionOutcome badParam = ActionExecutor.Execute(
            "CREATE PROCEDURE PBad ([   ] LONG) AS SELECT ID FROM T",
            db,
            source: ActionErrorSource.Ado);
        Assert.False(badParam.Succeeded);
        Assert.Equal("NotModelled.QueryDefDelimitedIdentifier", badParam.Failure!.NotModelled);

        ActionOutcome nestedBracket = ActionExecutor.Execute(
            "CREATE PROCEDURE PBad2 ([a[b] LONG) AS SELECT ID FROM T",
            db,
            source: ActionErrorSource.Ado);
        Assert.False(nestedBracket.Succeeded);
        Assert.Equal("NotModelled.QueryDefDelimitedIdentifier", nestedBracket.Failure!.NotModelled);
    }

    [Fact]
    public void Query_definition_compiler_threads_start_flag_to_union_select_into_and_crosstab()
    {
        foreach (string sql in new[]
        {
            "SELECT ID FROM T1 UNION SELECT ID FROM T2",
            "SELECT ID INTO TOut FROM T1",
            "TRANSFORM Sum(Amt) SELECT Grp FROM T1 GROUP BY Grp PIVOT Piv",
        })
        {
            QueryDefinitionCompilation dao = QueryDefinitionCompiler.Compile(sql, isAdoDdl: false);
            Assert.True(dao.Succeeded, dao.Failure?.ToString());
            Assert.Equal((short)0, dao.Rows!.First(r => r.Attribute == QueryAttributes.Start).Flag);

            QueryDefinitionCompilation ado = QueryDefinitionCompiler.Compile(sql, isAdoDdl: true);
            Assert.True(ado.Succeeded, ado.Failure?.ToString());
            Assert.Equal((short)1, ado.Rows!.First(r => r.Attribute == QueryAttributes.Start).Flag);
        }
    }

    // -------------------------------------------------------------------------
    // Bundle 2: GroupScope ExtendedDateTime, BindOrderClause IsGuid,
    //           BindUnion MemoPrefix, Star/UnionScope AllowBareBinary,
    //           QueryParameter.Declaring, and DdlBinder calculated-column guard
    // -------------------------------------------------------------------------

    [Fact]
    public void Group_by_extended_datetime_and_grouped_guid_aggregate_order_by_work()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TDt2 (ID LONG, D DATETIME2)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDt2 VALUES (1, '2024-01-01 00:00:00.1234567')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDt2 VALUES (2, '2024-01-01 00:00:00.1234567')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDt2 VALUES (3, '2025-06-15 12:30:00.0000001')", db, options: 128).Succeeded);

        // GroupScope.Substitute propagates IsExtendedDateTime so SELECT D, COUNT(*) FROM TDt2 GROUP BY D binds and executes.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT D, Count(*) AS Cnt FROM TDt2 GROUP BY D ORDER BY D", db, out SqlFailure? f))
        {
            Assert.Null(f);
            Assert.Equal(26, plan!.Columns[0].FieldType);
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            var counts = new List<int>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(1, out NativeVariant cntVar, out _));
                counts.Add((int)cntVar.Int64);
            }
            Assert.Equal([2, 1], counts);
        }

        // BindOrderClause propagates IsGuid on bare GUID aggregates (ORDER BY Min(G) / ORDER BY 2) using ACE GuidTextOrder.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TGuid (Grp TEXT(10), G GUID)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TGuid VALUES ('B', '{00000001-0000-0000-0000-000000000000}')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TGuid VALUES ('A', '{00000000-0000-0000-0000-000000000001}')", db, options: 128).Succeeded);

        foreach (string sql in new[]
        {
            "SELECT Grp, Min(G) AS Mg FROM TGuid GROUP BY Grp ORDER BY Min(G)",
            "SELECT Grp, Min(G) AS Mg FROM TGuid GROUP BY Grp ORDER BY 2",
        })
        {
            using BoundSelect? gPlan = BoundSelect.Prepare(sql, db, out SqlFailure? gf);
            Assert.Null(gf);
            Assert.True(gPlan!.Order[0].IsGuid);
            using SelectCursor? cur = SelectCursor.Open(gPlan, db, ResultKind.Snapshot, out SqlFailure? gof);
            Assert.Null(gof);
            var grps = new List<string>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant gVar, out _));
                grps.Add(Bstrs.Chars(gVar.Pointer).ToString());
            }
            Assert.Equal(["A", "B"], grps);
        }
    }

    [Fact]
    public void Union_order_by_memo_sets_memo_prefix_and_star_binary_and_union_null_order_by_bind()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TM1 (ID LONG, M MEMO)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TM2 (ID LONG, M MEMO)", db).Succeeded);
        string prefix = new('a', 255);
        Assert.True(ActionExecutor.Execute($"INSERT INTO TM1 VALUES (1, '{prefix}Z')", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO TM2 VALUES (2, '{prefix}A')", db).Succeeded);

        // Both named and positional UnionOrderBy over Memo set MemoPrefix = true (R-SORT-3 Length510).
        // With ID tiebreaker, equal 255-unit prefixes tie and fall through to ID ASC (1 before 2, even though char 256 is 'Z' vs 'A').
        foreach (string sql in new[]
        {
            "SELECT ID, M FROM TM1 UNION ALL SELECT ID, M FROM TM2 ORDER BY M, ID",
            "SELECT ID, M FROM TM1 UNION ALL SELECT ID, M FROM TM2 ORDER BY 2, 1",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? f);
            Assert.Null(f);
            Assert.True(plan!.Order[0].MemoPrefix);
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            var ids = new List<int>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                ids.Add((int)v.Int64);
            }
            Assert.Equal([1, 2], ids);
        }

        // Book v1.3 RC-66 (SemanticContract): equal 255-unit Memo prefixes on UNION ALL ORDER BY succeed deterministically
        // with exact row-multiset completeness [1, 2].
        foreach (string sql in new[]
        {
            "SELECT ID, M FROM TM1 UNION ALL SELECT ID, M FROM TM2 ORDER BY M",
            "SELECT ID, M FROM TM1 UNION ALL SELECT ID, M FROM TM2 ORDER BY 2",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? f);
            Assert.Null(f);
            Assert.True(plan!.Order[0].MemoPrefix);
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            var ids = new List<int>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                ids.Add((int)v.Int64);
            }
            Assert.Equal([1, 2], ids.Order().ToArray());
        }

        // UnionScope.Substitute propagates AllowBareBinary on all-Null UNION (DaoType 9) for ORDER BY name/pos.
        using (BoundSelect? nullUnion = BoundSelect.Prepare("SELECT Null AS X FROM TM1 UNION ALL SELECT Null FROM TM2 ORDER BY X", db, out SqlFailure? nf))
        {
            Assert.Null(nf);
            Assert.NotNull(nullUnion);
            using SelectCursor? cur = SelectCursor.Open(nullUnion!, db, ResultKind.Snapshot, out SqlFailure? nof);
            Assert.Null(nof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant nv, out SqlFailure? nrf), nrf?.ToString());
            Assert.Equal((ushort)VarType.Null, nv.Vt);
        }

        // Star over derived table with Binary/OLE columns binds and reads VT_ARRAY|VT_UI1 payloads cleanly.
        var wireDb = new SqlFixture(WireDaoSha);
        using (BoundSelect? starBin = BoundSelect.Prepare("SELECT * FROM (SELECT ID, FBin, FOle FROM W WHERE ID = 1001) AS S", wireDb, out SqlFailure? sf))
        {
            Assert.Null(sf);
            Assert.Equal(3, starBin!.Columns.Count);
            Assert.Equal(9, starBin.Columns[1].FieldType);
            Assert.Equal(11, starBin.Columns[2].FieldType);
            using SelectCursor? cur = SelectCursor.Open(starBin, wireDb, ResultKind.Snapshot, out SqlFailure? sof);
            Assert.Null(sof);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(1, out NativeVariant bv, out SqlFailure? bf), bf?.ToString());
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), bv.Vt);
            Assert.True(cur.Read(2, out NativeVariant ov, out SqlFailure? of2), of2?.ToString());
            Assert.Equal((ushort)VarType.Null, ov.Vt);
        }
    }

    [Fact]
    public void Query_parameter_declaring_maps_bigint_binary_and_guid_safely()
    {
        var db = new SqlFixture(Ado1bMainSha);
        using (BoundSelect? bi = BoundSelect.Prepare("PARAMETERS p BigInt; SELECT p AS V FROM T", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            Assert.Single(bi!.Parameters);
            Assert.Equal(VarType.I8, bi.Parameters[0].Declaring);
        }
        using (BoundSelect? bin = BoundSelect.Prepare("PARAMETERS p1 Binary, p2 LongBinary; SELECT p1, p2 FROM T", db, out SqlFailure? binf))
        {
            Assert.Null(binf);
            Assert.Equal(VarType.Array | VarType.UI1, bin!.Parameters[0].Declaring);
            Assert.Equal(VarType.Array | VarType.UI1, bin.Parameters[1].Declaring);
        }
        using (BoundSelect? gp = BoundSelect.Prepare("PARAMETERS p Guid; SELECT p FROM T", db, out SqlFailure? gpf))
        {
            Assert.Null(gpf);
            Assert.Single(gp!.Parameters);
        }
        // Non-bare expression or unrecorded GUID field = GUID param comparison stays refused by name.
        using (BoundSelect? gpBad = BoundSelect.Prepare("PARAMETERS p Guid; SELECT ID FROM T WHERE G = p", db, out SqlFailure? gpBadFail))
        {
            Assert.Null(gpBad);
            Assert.Equal("NotModelled.FieldType", gpBadFail?.NotModelled);
        }
    }

    [Fact]
    public void Alter_column_on_calculated_column_refuses_while_drop_input_column_preserves_ace_behavior()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        SchemaWriter writer = db.OpenSchemaWriter(out string? wFail)!;
        Assert.Null(wFail);
        SchemaOutcome cr = writer.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "CalcT",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("A", NewFieldType.Long),
                    new NewField("B", NewFieldType.Text, 20),
                    new NewField("C", NewFieldType.Text, 255, Expression: "[B] & '-calc'"),
                    new NewField("N", NewFieldType.Long, Expression: "[A] * 2"),
                ],
                SchemaRoute.Dao,
                RuleBinder: new ExpressionRuleBinder(db.Context)),
            0,
            0);
        Assert.True(cr.Succeeded, cr.Refused?.ToString() ?? cr.Accepted.Detail);
        db.OnSchemaPublished(cr.ExtentPages);
        Assert.True(ActionExecutor.Execute("INSERT INTO CalcT (ID, A, B) VALUES (1, 5, 'x')", db).Succeeded);

        // ALTER COLUMN (modify type, NOT NULL, SET DEFAULT, DROP DEFAULT) targeting a calculated column refuses cleanly.
        foreach (string ddl in new[]
        {
            "ALTER TABLE CalcT ALTER COLUMN C TEXT(50)",
            "ALTER TABLE CalcT ALTER COLUMN N LONG NOT NULL",
            "ALTER TABLE CalcT ALTER COLUMN C SET DEFAULT 'x'",
            "ALTER TABLE CalcT ALTER COLUMN C DROP DEFAULT",
        })
        {
            ActionOutcome res = ActionExecutor.Execute(ddl, db, source: ActionErrorSource.Ado);
            Assert.False(res.Succeeded);
            Assert.Equal("NotModelled.DdlCalculatedColumn", res.Failure!.NotModelled);
        }

        // evidence/r-q2-fmt-sort/calc-recompute-accdb (#175) & r-q67-ready-gate/calc-recompute-and-text-date-accdb (#410):
        // ACE allows ALTER TABLE ... DROP COLUMN A even when calculated column N references A.
        ActionOutcome dropInput = ActionExecutor.Execute("ALTER TABLE CalcT DROP COLUMN A", db);
        Assert.True(dropInput.Succeeded, dropInput.Failure?.ToString());
    }
}
