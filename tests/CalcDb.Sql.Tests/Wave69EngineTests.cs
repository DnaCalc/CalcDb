using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql.LinkedSource;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

public sealed unsafe class Wave69EngineTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void R_q76_having_without_groupby_fails_3091_matching_ace16()
    {
        // BUG-REV-045: evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts (60c3603df0.a1 calls 29-37).
        byte[] image = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "having-without-groupby-and-join-on-conjuncts"));
        using var db = new WritableSqlFixture(image);

        AssertBindAce3091(db, "SELECT ID FROM T HAVING V > 2", "HAVING clause (V>2) without grouping or aggregation.");
        AssertBindAce3091(db, "SELECT ID FROM T HAVING ID > 1", "HAVING clause (ID>1) without grouping or aggregation.");
        AssertBindAce3091(db, "SELECT ID FROM T WHERE ID > 1 HAVING ID < 3", "HAVING clause (ID<3) without grouping or aggregation.");
        AssertBindAce3091(db, "SELECT ID FROM T HAVING NoSuchCol = 1", "HAVING clause (NoSuchCol=1) without grouping or aggregation.");
        AssertBindAce3091(db, "SELECT ID FROM T HAVING 1/0 = 1", "HAVING clause (1/0=1) without grouping or aggregation.");

        ActionOutcome makeFail = ActionExecutor.Execute("SELECT ID INTO THavOut FROM T HAVING ID > 1", db, options: 128);
        Assert.False(makeFail.Succeeded);
        Assert.Equal(3091, makeFail.Failure?.Number);
        Assert.Equal("HAVING clause (ID>1) without grouping or aggregation.", makeFail.Failure?.Message);

        ActionOutcome makeNoCol = ActionExecutor.Execute("SELECT ID INTO THavErr FROM T HAVING NoSuchCol = 1", db, options: 128);
        Assert.False(makeNoCol.Succeeded);
        Assert.Equal(3091, makeNoCol.Failure?.Number);
        Assert.Equal("HAVING clause (NoSuchCol=1) without grouping or aggregation.", makeNoCol.Failure?.Message);
    }

    [Fact]
    public void R_q76_join_on_parenthesized_and_multi_conjunct_predicates_match_ace16()
    {
        // BUG-SMP-085: evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts (60c3603df0.a1 calls 38-60).
        byte[] image = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "having-without-groupby-and-join-on-conjuncts"));
        using var db = new WritableSqlFixture(image);

        // Call 38-39: LEFT JOIN ... ON (c.CustomerID = o.CustomerID AND o.Shipped = True)
        var rj1 = db.ReadSelect(
            "SELECT c.CustomerID, c.CustName, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND o.Shipped = True) ORDER BY c.CustomerID, o.OrderID");
        Assert.Equal(3, rj1.Count);
        Assert.Equal(["1", "Alice", "101"], [rj1[0][0].Integer!, rj1[0][1].Text!, rj1[0][2].Integer!]);
        Assert.Equal(new string?[] { "2", "Bob", null }, new string?[] { rj1[1][0].Integer, rj1[1][1].Text, rj1[1][2].Integer });
        Assert.Equal(["3", "Cara", "104"], [rj1[2][0].Integer!, rj1[2][1].Text!, rj1[2][2].Integer!]);

        // Call 42: Unparenthesized LEFT JOIN ... ON c.CustomerID = o.CustomerID AND o.Shipped = True -> 3296.
        AssertBindAce(
            db,
            "SELECT c.CustomerID, c.CustName, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON c.CustomerID = o.CustomerID AND o.Shipped = True ORDER BY c.CustomerID, o.OrderID",
            3296);

        // Call 43-44: LEFT JOIN ... ON (c.CustomerID = o.CustomerID AND o.Freight > 15)
        var rj2 = db.ReadSelect(
            "SELECT c.CustomerID, c.CustName, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND o.Freight > 15) ORDER BY c.CustomerID, o.OrderID");
        Assert.Equal(3, rj2.Count);
        Assert.Equal(["1", "Alice", "101"], [rj2[0][0].Integer!, rj2[0][1].Text!, rj2[0][2].Integer!]);
        Assert.Equal(["2", "Bob", "103"], [rj2[1][0].Integer!, rj2[1][1].Text!, rj2[1][2].Integer!]);
        Assert.Equal(["3", "Cara", "104"], [rj2[2][0].Integer!, rj2[2][1].Text!, rj2[2][2].Integer!]);

        // Call 47-48: LEFT JOIN ... ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') drops Bob (Lyon) and emits
        // matched rows for Alice and Cara (evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts 60c3603df0.a1 calls 47-48).
        var rj3 = db.ReadSelect(
            "SELECT c.CustomerID, c.CustName, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') ORDER BY c.CustomerID, o.OrderID");
        Assert.Equal(3, rj3.Count);
        Assert.Equal(["1", "Alice", "101"], [rj3[0][0].Integer!, rj3[0][1].Text!, rj3[0][2].Integer!]);
        Assert.Equal(["1", "Alice", "102"], [rj3[1][0].Integer!, rj3[1][1].Text!, rj3[1][2].Integer!]);
        Assert.Equal(["3", "Cara", "104"], [rj3[2][0].Integer!, rj3[2][1].Text!, rj3[2][2].Integer!]);

        // Sealed in r-q125-sql-clauses/outer-join-preserved-on-{accdb,mdb} (p14_par_right):
        // RIGHT JOIN with parenthesized preserved-side ON predicate matches LEFT JOIN semantics.
        var rj3Right = db.ReadSelect(
            "SELECT c.CustomerID, c.CustName, o.OrderID FROM Orders AS o RIGHT JOIN Customers AS c ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') ORDER BY c.CustomerID, o.OrderID");
        Assert.Equal(3, rj3Right.Count);
        Assert.Equal(["1", "Alice", "101"], [rj3Right[0][0].Integer!, rj3Right[0][1].Text!, rj3Right[0][2].Integer!]);
        Assert.Equal(["1", "Alice", "102"], [rj3Right[1][0].Integer!, rj3Right[1][1].Text!, rj3Right[1][2].Integer!]);
        Assert.Equal(["3", "Cara", "104"], [rj3Right[2][0].Integer!, rj3Right[2][1].Text!, rj3Right[2][2].Integer!]);

        // Call 51-52: INNER JOIN ... ON (c.CustomerID = o.CustomerID AND o.Shipped = True)
        var rj4 = db.ReadSelect(
            "SELECT c.CustomerID, c.CustName, o.OrderID FROM Customers AS c INNER JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND o.Shipped = True) ORDER BY c.CustomerID, o.OrderID");
        Assert.Equal(2, rj4.Count);
        Assert.Equal(["1", "Alice", "101"], [rj4[0][0].Integer!, rj4[0][1].Text!, rj4[0][2].Integer!]);
        Assert.Equal(["3", "Cara", "104"], [rj4[1][0].Integer!, rj4[1][1].Text!, rj4[1][2].Integer!]);

        // Call 55-56: Self-join INNER JOIN ... ON (a.City = b.City AND a.CustomerID < b.CustomerID)
        var rj5 = db.ReadSelect(
            "SELECT a.CustomerID AS Id1, b.CustomerID AS Id2, a.City FROM Customers AS a INNER JOIN Customers AS b ON (a.City = b.City AND a.CustomerID < b.CustomerID) ORDER BY a.City, a.CustomerID, b.CustomerID");
        Assert.Single(rj5);
        Assert.Equal(["1", "3", "Paris"], [rj5[0][0].Integer!, rj5[0][1].Integer!, rj5[0][2].Text!]);

        // Call 59-60: Unparenthesized INNER JOIN ... ON a.Id = b.Id AND a.F = b.F (both conjuncts reference both sides)
        var rj6 = db.ReadSelect(
            "SELECT a.Id, a.F, a.Tag, b.Val FROM PairA AS a INNER JOIN PairB AS b ON a.Id = b.Id AND a.F = b.F ORDER BY a.Id, a.F");
        Assert.Single(rj6);
        Assert.Equal(["1", "10", "a1", "b1"], [rj6[0][0].Integer!, rj6[0][1].Integer!, rj6[0][2].Text!, rj6[0][3].Text!]);
    }

    [Fact]
    public void Sum_and_Avg_of_calculated_currency_column_bind_and_emit_VT_CY()
    {
        // BUG-SMP-100: Calculated Currency stores TypeCode=7 (Double) with CalculatedResultType=5 (Currency);
        // SUM(CalcCurrency) must bind FieldType=5 and return VT_CY (not VT_R8).
        byte[] empty = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using var db = new WritableSqlFixture(empty);
        SchemaWriter writer = db.OpenSchemaWriter(out _)!;
        var binder = new ExpressionRuleBinder(db.Context);
        SchemaOutcome created = writer.CreateTable(
            db.Workspace,
            new CreateTableRequest(
                "CalcCurT",
                [
                    new NewField("ID", NewFieldType.Long),
                    new NewField("Price", NewFieldType.Currency),
                    new NewField("LineTotal", NewFieldType.Currency, Expression: "[Price] * 2"),
                ],
                SchemaRoute.Dao,
                RuleBinder: binder),
            dateCreateBits: 0x40E6A2B93C4A6224UL,
            dateUpdateBits: 0x40E6A2B93C4A6224UL);
        Assert.True(created.Succeeded, $"{created.Refused} {created.Accepted}");
        db.OnSchemaPublished(created.ExtentPages);

        Assert.True(ActionExecutor.Execute("INSERT INTO CalcCurT (ID, Price) VALUES (1, 1.25)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO CalcCurT (ID, Price) VALUES (2, 2.50)", db).Succeeded);

        using BoundSelect? sumPlan = BoundSelect.Prepare("SELECT SUM(LineTotal) AS S, AVG(LineTotal) AS A, VAR(LineTotal) AS V FROM CalcCurT", db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        Assert.Equal(5, sumPlan!.Columns[0].FieldType);
        Assert.Equal(5, sumPlan.Columns[1].FieldType);
        Assert.Equal(7, sumPlan.Columns[2].FieldType);

        using SelectCursor? cur = SelectCursor.Open(sumPlan, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.True(cur.Read(0, out NativeVariant sumVal, out _));
        Assert.Equal((ushort)VarType.Currency, sumVal.Vt);
        Assert.Equal(75_000L, sumVal.Int64); // 7.50

        Assert.True(cur.Read(1, out NativeVariant avgVal, out _));
        Assert.Equal((ushort)VarType.Currency, avgVal.Vt);
        Assert.Equal(37_500L, avgVal.Int64); // 3.75

        Assert.True(cur.Read(2, out NativeVariant varVal, out _));
        Assert.Equal((ushort)VarType.R8, varVal.Vt);
    }

    [Fact]
    public void Filtered_outer_join_update_evaluates_where_before_null_extended_target_check()
    {
        // BUG-REV-088: UPDATE C RIGHT JOIN P ... SET C.V = 99 WHERE C.ID IS NOT NULL must filter out NULL-extended
        // unmatched P rows via WHERE before rejecting NullExtendedUpdateTarget.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE P (ID LONG PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE C (ID LONG PRIMARY KEY, PId LONG, V LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO P VALUES (1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO P VALUES (2)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO C VALUES (10, 1, 5)", db).Succeeded);

        ActionOutcome filteredRight = ActionExecutor.Execute(
            "UPDATE C RIGHT JOIN P ON C.PId = P.ID SET C.V = 99 WHERE C.ID IS NOT NULL",
            db,
            options: 128);
        Assert.True(filteredRight.Succeeded, filteredRight.Failure?.ToString());
        Assert.Equal(1, filteredRight.RecordsAffected);
        Assert.Equal(["99"], db.ReadSelect("SELECT V FROM C WHERE ID = 10").Select(r => r[0].Integer!).ToArray());

        // Unfiltered RIGHT JOIN matching NULL-extended target still refuses by name.
        ActionOutcome unfilteredRight = ActionExecutor.Execute(
            "UPDATE C RIGHT JOIN P ON C.PId = P.ID SET C.V = 77",
            db,
            options: 128);
        Assert.False(unfilteredRight.Succeeded);
        Assert.Equal("NotModelled.NullExtendedUpdateTarget", unfilteredRight.Failure?.NotModelled);
    }

    [Fact]
    public void Wrapped_guid_literals_succeed_while_quoted_guid_strings_coerce_to_empty_guid()
    {
        // BUG-REV-089: allowGuidLiteralText must follow runtime ValueIsGuid / LastReadIsGuid, not static AST/field presence.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE G (ID LONG PRIMARY KEY, V GUID)", db).Succeeded);

        // Wrapped true {guid {...}} literals succeed without corruption to Guid.Empty.
        Assert.True(ActionExecutor.Execute("INSERT INTO G (ID, V) VALUES (1, IIf(True, {guid {11111111-2222-3333-4444-555555555555}}, Null))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO G (ID, V) VALUES (2, Switch(True, {guid {22222222-2222-3333-4444-555555555555}}))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO G (ID, V) VALUES (3, Choose(1, {guid {33333333-2222-3333-4444-555555555555}}))", db).Succeeded);

        var inserted = db.ReadSelect("SELECT ID, V FROM G ORDER BY ID");
        Assert.Equal("{guid {11111111-2222-3333-4444-555555555555}}", inserted[0][1].Text);
        Assert.Equal("{guid {22222222-2222-3333-4444-555555555555}}", inserted[1][1].Text);
        Assert.Equal("{guid {33333333-2222-3333-4444-555555555555}}", inserted[2][1].Text);

        // Quoted string '{guid {...}}' alongside a GUID column in IIf coerces to Guid.Empty instead of parsing as a GUID
        // (evidence/r-q73-lab-ready-gate/guid-literal-coercion-and-dt2-put-accdb, r-q73-q5b.a1 calls 30, 32, 33).
        const string emptyGuid = "{guid {00000000-0000-0000-0000-000000000000}}";
        ActionOutcome insQuoted = ActionExecutor.Execute(
            "INSERT INTO G (ID, V) VALUES (4, IIf(False, {guid {44444444-2222-3333-4444-555555555555}}, '{guid {44444444-2222-3333-4444-555555555555}}'))",
            db,
            options: 128);
        Assert.True(insQuoted.Succeeded, insQuoted.Failure?.ToString());
        Assert.Equal(emptyGuid, db.ReadSelect("SELECT V FROM G WHERE ID = 4")[0][0].Text);

        ActionOutcome insSelQuoted = ActionExecutor.Execute(
            "INSERT INTO G (ID, V) SELECT 5, IIf(False, {guid {55555555-2222-3333-4444-555555555555}}, '{guid {55555555-2222-3333-4444-555555555555}}') FROM G WHERE ID = 1",
            db,
            options: 128);
        Assert.True(insSelQuoted.Succeeded, insSelQuoted.Failure?.ToString());
        Assert.Equal(emptyGuid, db.ReadSelect("SELECT V FROM G WHERE ID = 5")[0][0].Text);

        ActionOutcome updQuoted = ActionExecutor.Execute(
            "UPDATE G SET V = IIf(False, {guid {44444444-2222-3333-4444-555555555555}}, '{guid {44444444-2222-3333-4444-555555555555}}') WHERE ID = 1",
            db,
            options: 128);
        Assert.True(updQuoted.Succeeded, updQuoted.Failure?.ToString());
        Assert.Equal(emptyGuid, db.ReadSelect("SELECT V FROM G WHERE ID = 1")[0][0].Text);

        // UPDATE with wrapped {guid {...}} literal succeeds.
        ActionOutcome updTrue = ActionExecutor.Execute(
            "UPDATE G SET V = IIf(True, {guid {66666666-2222-3333-4444-555555555555}}, '{guid {66666666-2222-3333-4444-555555555555}}') WHERE ID = 1",
            db,
            options: 128);
        Assert.True(updTrue.Succeeded, updTrue.Failure?.ToString());
        Assert.Equal("{guid {66666666-2222-3333-4444-555555555555}}", db.ReadSelect("SELECT V FROM G WHERE ID = 1")[0][0].Text);

        // SELECT and INSERT ... SELECT with wrapped {guid {...}} literal preserve the real GUID value instead of Guid.Empty.
        var selWrapped = db.ReadSelect(
            "SELECT ID, IIf(True, {guid {77777777-2222-3333-4444-555555555555}}, '{guid {88888888-2222-3333-4444-555555555555}}') AS V2 FROM G WHERE ID = 1");
        Assert.Equal("{guid {77777777-2222-3333-4444-555555555555}}", selWrapped[0][1].Text);

        ActionOutcome insSelWrapped = ActionExecutor.Execute(
            "INSERT INTO G (ID, V) SELECT 6, IIf(True, {guid {77777777-2222-3333-4444-555555555555}}, '{guid {88888888-2222-3333-4444-555555555555}}') FROM G WHERE ID = 1",
            db,
            options: 128);
        Assert.True(insSelWrapped.Succeeded, insSelWrapped.Failure?.ToString());
        Assert.Equal("{guid {77777777-2222-3333-4444-555555555555}}", db.ReadSelect("SELECT V FROM G WHERE ID = 6")[0][0].Text);
    }

    [Fact]
    public void LinkedSource_SourceParameterBinding_and_OriginalValue_handle_SafeArray_and_ByRef_before_Base()
    {
        // BUG-REV-050: VT_ARRAY | VT_UI1 must read SAFEARRAY bytes rather than treating pointer as scalar Byte; VT_BYREF refuses.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        var binBinding = new SourceParameterBinding(
            0,
            "@pBin",
            new SourceSqlTypeDescriptor("varbinary", 0, MaxLength: 4, Precision: null, Scale: null, TimePrecision: null, Nullable: true),
            VarType.Array | VarType.UI1,
            NativeTypes.Binary,
            VarType.Array | VarType.UI1);

        short byRefVal = 7;
        var byRefVar = new NativeVariant { Vt = (ushort)(VarType.ByRef | VarType.I2), Pointer = (nint)(&byRefVal) };
        Assert.False(binBinding.TryBindValue(byRefVar, db.Context, out _, out SqlFailure? byRefFail));
        Assert.Equal("NotModelled.LinkedSource.ByRefParameter", byRefFail?.NotModelled);

        // Scalar VT_UI1 must fail 3464 against VT_ARRAY | VT_UI1 parameter.
        var scalarByte = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 0x2A };
        Assert.False(binBinding.TryBindValue(scalarByte, db.Context, out _, out SqlFailure? scalarMismatch));
        Assert.Equal(3464, scalarMismatch?.Number);

        // Valid 3-byte SAFEARRAY binds into BinaryBytes cleanly.
        nint psa = SafeArrays.Create(VarType.UI1, (0, 3));
        using (OwnedVariant ownedArr = OwnedVariant.TakeArray(psa, VarType.UI1))
        {
            byte* elem = (byte*)SafeArrays.ElementPointer(psa, 0);
            elem[0] = 0xAA;
            elem[1] = 0xBB;
            elem[2] = 0xCC;
            Assert.True(binBinding.TryBindValue(*ownedArr.Pointer, db.Context, out BoundSourceParameter? bound, out SqlFailure? okFail), okFail?.ToString());
            Assert.Equal([0xAA, 0xBB, 0xCC], bound!.BinaryBytes.ToArray());
        }

        // SourceOriginalValue.MatchesTyped distinguishes VT_UI1 scalar from VT_ARRAY | VT_UI1.
        var origArr = new SourceOriginalValue("B", VarType.Array | VarType.UI1, NativeTypes.Binary, false, BinaryBytes: new byte[] { 1, 2 });
        var curArrSame = new SourceOriginalValue("B", VarType.Array | VarType.UI1, NativeTypes.Binary, false, BinaryBytes: new byte[] { 1, 2 });
        var curArrDiff = new SourceOriginalValue("B", VarType.Array | VarType.UI1, NativeTypes.Binary, false, BinaryBytes: new byte[] { 1, 3 });
        var curScalar = new SourceOriginalValue("B", VarType.UI1, NativeTypes.Byte, false, Int64Bits: 0);
        Assert.True(origArr.MatchesTyped(curArrSame, caseInsensitiveText: true));
        Assert.False(origArr.MatchesTyped(curArrDiff, caseInsensitiveText: true));
        Assert.False(origArr.MatchesTyped(curScalar, caseInsensitiveText: true));
    }

    [Fact]
    public void Turkish_1055_ddl_and_dml_succeed_for_Id_vs_ID_and_Price_vs_price()
    {
        // BUG-CRB-134 #2: Turkish (1055/0) database CREATE INDEX IX_ID ON T (ID) and ALTER TABLE T ALTER COLUMN price DOUBLE.
        var turkish = new TextSortOrder(1055, 0, 0);
        Assert.True(NewDatabaseRequest.TryGetNativeCodePage(turkish, out ushort cp));
        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2027, 1, 1).ToOADate());
        byte[] blank = NewDatabaseSynthesizer.SynthesizeImage(new NewDatabaseRequest(FileFormat.Ace2007, turkish, cp, ts), D);
        using var db = new WritableSqlFixture(blank);

        Assert.True(ActionExecutor.Execute("CREATE TABLE T (Id LONG, Price LONG)", db).Succeeded);
        ActionOutcome idx = ActionExecutor.Execute("CREATE INDEX IX_ID ON T (ID)", db);
        Assert.True(idx.Succeeded, idx.Failure?.ToString());
        ActionOutcome alt = ActionExecutor.Execute("ALTER TABLE T ALTER COLUMN price DOUBLE", db);
        Assert.True(alt.Succeeded, alt.Failure?.ToString());
    }

    [Fact]
    public void R_q76_sql_parameters_i4_to_text_and_bstr_to_datetime_and_union_null_match_ace16()
    {
        // BUG-SMP-081, BUG-SMP-082, BUG-SMP-084:
        // evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion (b14a7ad016.a1 calls 24-59).
        byte[] image = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "union-null-param-and-insert-note-coercion"));
        using var db = new WritableSqlFixture(image);

        // BUG-SMP-084 calls 24-28: Null first arm + Text literal in UNION ALL -> Type 10, Size 255.
        using (BoundSelect? u1Plan = BoundSelect.Prepare(
            "SELECT 1 AS OutId, Null AS Tag FROM T WHERE ID = 1 UNION ALL SELECT 2, 'x' FROM T WHERE ID = 1",
            db,
            out SqlFailure? u1BindFail))
        {
            Assert.Null(u1BindFail);
            Assert.Equal(10, u1Plan!.Columns[1].FieldType);
            Assert.Equal(255, u1Plan.Columns[1].Size);
            using SelectCursor? u1Cur = SelectCursor.Open(u1Plan, db, ResultKind.Snapshot, out SqlFailure? u1OpenFail);
            Assert.Null(u1OpenFail);
            Assert.Equal(MoveOutcome.Moved, u1Cur!.MoveFirst());
            Assert.True(u1Cur.Read(1, out NativeVariant r0v1, out _));
            Assert.Equal((ushort)VarType.Null, r0v1.Vt);
            Assert.Equal(MoveOutcome.Moved, u1Cur.MoveNext());
            Assert.True(u1Cur.Read(1, out NativeVariant r1v1, out _));
            Assert.Equal("x", Bstrs.Chars(r1v1.Pointer).ToString());
        }

        // BUG-SMP-084 calls 31-38: All-Null UNION ALL -> Type 9 (dbBinary), Size 510, 2 Null rows.
        using (BoundSelect? u2Plan = BoundSelect.Prepare(
            "SELECT Null AS V FROM T WHERE ID = 1 UNION ALL SELECT Null FROM T WHERE ID = 2",
            db,
            out SqlFailure? u2BindFail))
        {
            Assert.Null(u2BindFail);
            Assert.Equal(9, u2Plan!.Columns[0].FieldType);
            Assert.Equal(510, u2Plan.Columns[0].Size);
            var rows = db.ReadSelect("SELECT Null AS V FROM T WHERE ID = 1 UNION ALL SELECT Null FROM T WHERE ID = 2");
            Assert.Equal(2, rows.Count);
            Assert.Null(rows[0][0].Text);
            Assert.Null(rows[1][0].Text);
        }

        // BUG-SMP-084 calls 41-42: All-Null distinct UNION -> deduplicates to 1 Null row.
        var u3Rows = db.ReadSelect("SELECT Null AS V FROM T WHERE ID = 1 UNION SELECT Null FROM T WHERE ID = 2");
        Assert.Single(u3Rows);

        // BUG-SMP-082 calls 45-46: UNION / UNION ALL with unbound implicit parameter fails 3061 ("Too few parameters. Expected 1.").
        foreach (string sql in new[]
        {
            "SELECT ID, Tag FROM T UNION ALL SELECT ID, NoSuchCol FROM T",
            "SELECT ID, Tag FROM T UNION SELECT ID, NoSuchCol FROM T",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fBind);
            Assert.Null(fBind);
            Assert.Null(SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? fOpen));
            Assert.Equal(3061, fOpen?.Number);
            Assert.Equal("Too few parameters. Expected 1.", fOpen?.Message);

            // If bound, remains refused honestly by name rather than guessing output type.
            var one = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 };
            Assert.Null(SelectCursor.Open(plan!, db, ResultKind.Snapshot, [one], out SqlFailure? fBoundOpen));
            Assert.Equal("NotModelled.UnionType", fBoundOpen?.NotModelled);
        }

        // BUG-SMP-081 calls 47-59: Parameter.Value coercions I4->Text, BSTR->DateTime, invalid->3421.
        using BoundSelect? pPlan = BoundSelect.Prepare(
            "PARAMETERS pLong Long, pTxt Text(30), pDt DateTime; SELECT pLong AS L, pTxt AS T, pDt AS D FROM T WHERE ID = 1",
            db,
            out SqlFailure? pBindFail);
        Assert.Null(pBindFail);
        var pI4 = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 123 };
        Assert.Null(SqlParameters.Adapt(pPlan!.Parameters[1], pI4, db.Context, out NativeVariant adaptedTxt));
        Assert.Equal((ushort)VarType.Bstr, adaptedTxt.Vt);
        Assert.Equal("123", Bstrs.Chars(adaptedTxt.Pointer).ToString());
        SqlParameters.Release(ref adaptedTxt);

        using OwnedVariant isoDate = OwnedVariant.FromText("2026-01-15");
        Assert.Null(SqlParameters.Adapt(pPlan.Parameters[2], *isoDate.Pointer, db.Context, out NativeVariant adaptedDate));
        Assert.Equal((ushort)VarType.Date, adaptedDate.Vt);
        Assert.Equal(46037.0, adaptedDate.Double);

        using OwnedVariant badDate = OwnedVariant.FromText("not-a-date");
        Assert.Equal(3421, SqlParameters.Adapt(pPlan.Parameters[2], *badDate.Pointer, db.Context, out _)?.Number);

        using OwnedVariant numStrDate = OwnedVariant.FromText("5");
        Assert.Equal(3421, SqlParameters.Adapt(pPlan.Parameters[2], *numStrDate.Pointer, db.Context, out _)?.Number);

        // Undeclared implicit parameter converts VT_I4 via CStr to VT_BSTR (evidence/r-expr-1/b-numeric-text-compare #234,
        // r-expr-1/pat-06-null-and-operand-order #280, d131660665.a1 calls 75-78).
        var undeclaredTextParam = new QueryParameter("pC", 10, Declared: false, FieldType: null);
        Assert.Null(SqlParameters.Adapt(undeclaredTextParam, pI4, db.Context, out NativeVariant undeclaredTxt));
        try
        {
            Assert.Equal((ushort)VarType.Bstr, undeclaredTxt.Vt);
            Assert.Equal("123", Bstrs.Chars(undeclaredTxt.Pointer).ToString());
        }
        finally
        {
            SqlParameters.Release(ref undeclaredTxt);
        }
    }

    private static void AssertBindAce3091(WritableSqlFixture db, string sql, string expectedMessage)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? f);
        Assert.Null(plan);
        Assert.NotNull(f);
        Assert.Equal(3091, f!.Number);
        Assert.Equal(expectedMessage, f.Message);
    }

    private static void AssertBindAce(WritableSqlFixture db, string sql, int expectedAceError)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? f);
        Assert.Null(plan);
        Assert.NotNull(f);
        Assert.Equal(expectedAceError, f!.Number);
    }

    private static byte[] ReadSetupSnapshot(string evidenceRelDir, string targetLabel = "after-setup-close")
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", evidenceRelDir);
        string recordPath = Directory.EnumerateFiles(dir, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        string? label = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                label = ev.GetProperty("label").GetString();
            }
            else if (kind == "handle"
                && label == targetLabel
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Missing {targetLabel} snapshot in {recordPath}");
    }

    [Fact]
    public void Joined_derived_scope_resolve_and_joined_update_refusal_handle_ambiguity_and_nonupdatable_sources()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG PRIMARY KEY, V LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE U (ID LONG PRIMARY KEY, W LONG)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (1, 10)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO U VALUES (1, 20)", db, options: 128).Succeeded);

        // 1. Ambiguous column across base and joined derived subquery -> 3079 (not hidden by base column).
        AssertBindAce(db, "SELECT V FROM T INNER JOIN (SELECT ID, W AS V FROM U) AS S ON T.ID = S.ID", 3079);

        // 2. Ambiguous column across two derived subqueries -> 3079.
        AssertBindAce(
            db,
            "SELECT X FROM (SELECT ID, V AS X FROM T) AS A INNER JOIN (SELECT ID, W AS X FROM U) AS B ON A.ID = B.ID",
            3079);

        // 3. Sealed in r-q125-sql-clauses/action-joined-update-{accdb,mdb} (u07-join-der, u08-join-der-agg, u10-join-set-der):
        // ungrouped single-table derived subquery in joined UPDATE succeeds (writing through to underlying base table),
        // unknown column on derived target stays NotModelled.UnknownUpdateColumn, and grouped derived subquery fails ACE 3073.
        ActionOutcome updDerivedQual = ActionExecutor.Execute(
            "UPDATE T INNER JOIN (SELECT ID, W FROM U) AS S ON T.ID = S.ID SET S.W = 99",
            db, options: 128);
        Assert.True(updDerivedQual.Succeeded, updDerivedQual.Failure?.ToString());
        Assert.Equal(1, updDerivedQual.RecordsAffected);
        Assert.Equal("99", db.ReadSelect("SELECT W FROM U WHERE ID = 1")[0][0].Integer);

        ActionOutcome updDerivedTargetUnknown = ActionExecutor.Execute(
            "UPDATE T INNER JOIN (SELECT ID, W FROM U) AS S ON T.ID = S.ID SET S.NoCol = 99",
            db, options: 128);
        Assert.False(updDerivedTargetUnknown.Succeeded);
        Assert.Equal("NotModelled.UnknownUpdateColumn", updDerivedTargetUnknown.Failure?.NotModelled);

        // INNER JOIN / LEFT JOIN UPDATE with a grouped derived subquery fails ACE 3073 ("Operation must use an updateable query.").
        ActionOutcome updJoinedAgg = ActionExecutor.Execute(
            "UPDATE T INNER JOIN (SELECT ID, SUM(W) AS SW FROM U GROUP BY ID) AS S ON T.ID = S.ID SET T.V = S.SW",
            db, options: 128);
        Assert.False(updJoinedAgg.Succeeded);
        Assert.Equal(3073, updJoinedAgg.Failure?.Number);
        Assert.Equal(SqlMessages.NotUpdateable, updJoinedAgg.Failure?.Message);

        ActionOutcome updJoinedPlainDerived = ActionExecutor.Execute(
            "UPDATE T INNER JOIN (SELECT ID, W FROM U) AS S ON T.ID = S.ID SET T.V = S.W",
            db, options: 128);
        Assert.True(updJoinedPlainDerived.Succeeded, updJoinedPlainDerived.Failure?.ToString());
        Assert.Equal(1, updJoinedPlainDerived.RecordsAffected);
        Assert.Equal("99", db.ReadSelect("SELECT V FROM T WHERE ID = 1")[0][0].Integer);

        ActionOutcome updLeftJoinAgg = ActionExecutor.Execute(
            "UPDATE T LEFT JOIN (SELECT ID, SUM(W) AS SW FROM U GROUP BY ID) AS S ON T.ID = S.ID SET T.V = S.SW",
            db, options: 128);
        Assert.False(updLeftJoinAgg.Succeeded);
        Assert.Equal(3073, updLeftJoinAgg.Failure?.Number);

        // 4. Unqualified SET target matching both base table and derived subquery -> 3079.
        ActionOutcome updUnqualAmb = ActionExecutor.Execute(
            "UPDATE T INNER JOIN (SELECT ID, W AS V FROM U) AS S ON T.ID = S.ID SET V = 99",
            db, options: 128);
        Assert.False(updUnqualAmb.Succeeded);
        Assert.Equal(3079, updUnqualAmb.Failure?.Number);
    }

    [Fact]
    public void R_q76_calc_decimal00_avg_currency_joined_dml_distinct_and_smp88_match_oracle()
    {
        // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1).
        byte[] accdbSetup = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "calc-decimal00-avg-currency-and-joined-delete"),
            "after-accdb-setup-close");

        using (var db = new WritableSqlFixture(accdbSetup))
        {
            // Calls 116-120: calculated Decimal scale 0 in SELECT.
            var dmRows = db.ReadSelect("SELECT ID, CDecMul FROM TDMul ORDER BY ID");
            Assert.Equal(4, dmRows.Count);
            Assert.Equal("1", dmRows[0][0].Integer);
            Assert.Equal(new DecimalParts(0, 0, 0, 20), dmRows[0][1].Decimal);
            Assert.Equal("2", dmRows[1][0].Integer);
            Assert.Equal(new DecimalParts(0, 0x80, 0, 10), dmRows[1][1].Decimal);
            Assert.Equal("3", dmRows[2][0].Integer);
            Assert.Equal(new DecimalParts(0, 0, 0, 0), dmRows[2][1].Decimal);
            Assert.Null(dmRows[3][1].Decimal);
            Assert.Equal(new DecimalParts(0, 0, 0, 12), db.ReadSelect("SELECT CDec12 FROM TDLit")[0][0].Decimal);

            // Calls 124-127: Avg/Min/Max/Sum(UnitPrice * Qty) bind FieldType=5 Size=8 and evaluate VT_CY.
            using (BoundSelect aggPlan = BoundSelect.Prepare(
                "SELECT Grp, Avg(UnitPrice * Qty) AS AvgExt, Min(UnitPrice * Qty) AS MinExt, Max(UnitPrice * Qty) AS MaxExt, Sum(UnitPrice * Qty) AS SumExt FROM Sales GROUP BY Grp ORDER BY Grp",
                db,
                out SqlFailure? aggFail)!)
            {
                Assert.Null(aggFail);
                Assert.Equal([(10, 10), (5, 8), (5, 8), (5, 8), (5, 8)], aggPlan.Columns.Select(c => (c.FieldType!.Value, c.Size!.Value)).ToArray());
                using SelectCursor cur = SelectCursor.Open(aggPlan, db, ResultKind.Snapshot, out SqlFailure? curFail)!;
                Assert.Null(curFail);
                Assert.False(cur.Eof);
                Assert.True(cur.Read(1, out NativeVariant vAvg, out _));
                Assert.Equal((ushort)VarType.Currency, vAvg.Vt);
                Assert.Equal(210_000L, vAvg.Int64);
            }

            // Call 130 & 136 & 137: Joined DELETE T.*, DELETE without target -> 3128, multi-table UPDATE T.X / P.Y.
            ActionOutcome badDel = ActionExecutor.Execute("DELETE FROM T INNER JOIN P ON T.PId = P.Id WHERE P.Flag = 1", db, options: 128);
            Assert.False(badDel.Succeeded);
            Assert.Equal(3128, badDel.Failure?.Number);

            ActionOutcome joinDel = ActionExecutor.Execute("DELETE T.* FROM T INNER JOIN P ON T.PId = P.Id WHERE P.Flag = 1", db, options: 128);
            Assert.True(joinDel.Succeeded, joinDel.Failure?.ToString());
            Assert.Equal(2, joinDel.RecordsAffected);

            ActionOutcome multiUpd = ActionExecutor.Execute(
                "UPDATE T INNER JOIN P ON T.PId = P.Id SET T.X = T.X + 1, P.Y = P.Y + 10 WHERE P.Flag = 10",
                db, options: 128);
            Assert.True(multiUpd.Succeeded, multiUpd.Failure?.ToString());
            Assert.Equal(1, multiUpd.RecordsAffected);
            Assert.Equal("8", db.ReadSelect("SELECT X FROM T WHERE Id = 12")[0][0].Integer);
            Assert.Equal("210", db.ReadSelect("SELECT Y FROM P WHERE Id = 2")[0][0].Integer);

            // Calls 151-177 (BUG-REV-037): DISTINCT */T.*/T.V ... ORDER BY V, DISTINCT M <= 255, derived DISTINCT Memo Open, derived ORDER BY M.
            Assert.Equal(["2", "1", "3"], db.ReadSelect("SELECT DISTINCT * FROM TDistNoMemo ORDER BY V").Select(r => r[0].Integer!).ToArray());
            Assert.Equal(["2", "1", "3"], db.ReadSelect("SELECT DISTINCT TDistNoMemo.* FROM TDistNoMemo ORDER BY V").Select(r => r[0].Integer!).ToArray());
            Assert.Equal(["10", "20"], db.ReadSelect("SELECT DISTINCT TDistNoMemo.V FROM TDistNoMemo ORDER BY V").Select(r => r[0].Integer!).ToArray());
            Assert.Equal(["10", "20"], db.ReadSelect("SELECT DISTINCT V FROM TDistNoMemo ORDER BY TDistNoMemo.V").Select(r => r[0].Integer!).ToArray());
            Assert.Equal(["m1", "m2"], db.ReadSelect("SELECT DISTINCT M FROM TDist ORDER BY M").Select(r => r[0].Text!).ToArray());
            Assert.Equal(["2", "1"], db.ReadSelect("SELECT ID, M FROM (SELECT ID, M FROM TDist) AS sub ORDER BY M").Select(r => r[0].Integer!).ToArray());
            // Call 172-173 (r-q76 6e2891041b.a1; r-q94 8c2c193330.a1 #20/#109): unfiltered derived-table SELECT DISTINCT Memo collapses to first row.
            Assert.Equal(["m2"], db.ReadSelect("SELECT DISTINCT M FROM (SELECT M FROM TDist) AS sub").Select(r => r[0].Text!).ToArray());

            // BUG-SMP-088 ACCDB: QueryDef INSERT ... SELECT ... ORDER BY and failed INSERT ... SELECT 3201/3314/3316 with RecordsAffected=0.
            QueryDefinitionCompilation qd = QueryDefinitionCompiler.Compile("INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id");
            Assert.True(qd.Succeeded, qd.Failure?.ToString());
            Assert.Contains(qd.Rows!, r => r.Attribute == QueryAttributes.OrderBy && r.Expression == "Id");

            ActionOutcome fkFail = ActionExecutor.Execute("INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id", db, options: 128);
            Assert.False(fkFail.Succeeded);
            Assert.Equal(3201, fkFail.Failure?.Number);
            Assert.Equal(0, fkFail.RecordsAffected);

            ActionOutcome reqFail = ActionExecutor.Execute("INSERT INTO ReqDst (Cid, ReqText) SELECT Id, ReqText FROM Src ORDER BY Id", db, options: 128);
            Assert.False(reqFail.Succeeded);
            Assert.True(reqFail.Failure?.Number == 3314, reqFail.Failure?.ToString());
            Assert.Equal(0, reqFail.RecordsAffected);

            ActionOutcome valFail = ActionExecutor.Execute("INSERT INTO ValDst (Cid, Score) SELECT Id, Score FROM Src ORDER BY Id", db, options: 128);
            Assert.False(valFail.Succeeded);
            Assert.True(valFail.Failure?.Number == 3316, valFail.Failure?.ToString());
            Assert.Equal(0, valFail.RecordsAffected);
        }

        // BUG-SMP-088 Jet 4 MDB (calls 229-234): consecutive 3201/3314/3316 empty-target rollbacks in one session
        // fail with RecordsAffected=0 and persist TableDef counters via SharedRollbackExtent.
        byte[] mdbSetup = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "calc-decimal00-avg-currency-and-joined-delete"),
            "after-mdb-setup-close");
        using (var mdb = new WritableSqlFixture((byte[])mdbSetup.Clone()))
        {
            ActionOutcome mFk = ActionExecutor.Execute("INSERT INTO Children (Cid, PId) SELECT Id, PId FROM Src ORDER BY Id", mdb, options: 128);
            Assert.False(mFk.Succeeded);
            Assert.True(mFk.Failure?.Number == 3201, mFk.Failure?.ToString());
            Assert.Equal(0, mFk.RecordsAffected);

            ActionOutcome mReq = ActionExecutor.Execute("INSERT INTO ReqDst (Cid, ReqText) SELECT Id, ReqText FROM Src ORDER BY Id", mdb, options: 128);
            Assert.False(mReq.Succeeded);
            Assert.True(mReq.Failure?.Number == 3314, mReq.Failure?.ToString());
            Assert.Equal(0, mReq.RecordsAffected);

            ActionOutcome mVal = ActionExecutor.Execute("INSERT INTO ValDst (Cid, Score) SELECT Id, Score FROM Src ORDER BY Id", mdb, options: 128);
            Assert.False(mVal.Succeeded);
            Assert.True(mVal.Failure?.Number == 3316, mVal.Failure?.ToString());
            Assert.Equal(0, mVal.RecordsAffected);
        }
    }

    [Fact]
    public void R_q76_datetime2_in_and_weekday_match_oracle()
    {
        // BUG-REV-030: evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion (b14a7ad016.a1 calls 66-77).
        byte[] accdbSetup = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "union-null-param-and-insert-note-coercion"),
            "after-setup-close");
        using var db = new WritableSqlFixture(accdbSetup);

        Assert.Equal(["2"], db.ReadSelect("SELECT ID FROM DtT WHERE D IN (#2024-01-01#, #1899-12-30#) ORDER BY ID").Select(r => r[0].Integer!).ToArray());
        Assert.Equal(["2", "3"], db.ReadSelect("SELECT ID FROM DtT WHERE D IN ('2026-03-05 13:45:01.1234567', #2024-01-01#) ORDER BY ID").Select(r => r[0].Integer!).ToArray());

        using (BoundSelect p3464 = BoundSelect.Prepare("SELECT ID FROM DtT WHERE D IN (D2) ORDER BY ID", db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            Assert.Null(SelectCursor.Open(p3464, db, ResultKind.Snapshot, out SqlFailure? openFail));
            Assert.Equal(3464, openFail?.Number);
        }

        var wd = db.ReadSelect("SELECT ID, Weekday(D) AS WD FROM DtT ORDER BY ID");
        Assert.Equal(4, wd.Count);
        Assert.Equal(["1", "2"], [wd[0][0].Integer!, wd[0][1].Integer!]);
        Assert.Equal(["2", "2"], [wd[1][0].Integer!, wd[1][1].Integer!]);
        Assert.Equal(["3", "5"], [wd[2][0].Integer!, wd[2][1].Integer!]);
        Assert.Null(wd[3][1].Integer);
    }
}
