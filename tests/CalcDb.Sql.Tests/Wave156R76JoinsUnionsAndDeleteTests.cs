using System.Text.Json;

using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 156 Track 2 SQL parity tests for <c>r-q76-lab-ready-gate</c>:
/// <list type="bullet">
/// <item><c>evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts</c> (<c>60c3603df0.a1</c>)</item>
/// <item><c>evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion</c> (<c>b14a7ad016.a1</c>)</item>
/// </list>
/// </summary>
public sealed unsafe class Wave156R76JoinsUnionsAndDeleteTests
{
    [Fact]
    public void Target1_left_join_preserved_side_on_predicate_matches_oracle_and_refuses_unrecorded_neighbours()
    {
        // evidence/r-q76-lab-ready-gate/having-without-groupby-and-join-on-conjuncts (60c3603df0.a1 calls 47-48):
        // LEFT JOIN ... ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') ORDER BY c.CustomerID, o.OrderID
        // drops Bob (City='Lyon') and emits matched rows for Alice (101, 102) and Cara (104).
        byte[] image = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "having-without-groupby-and-join-on-conjuncts"),
            "after-setup-close");
        using var db = new WritableSqlFixture(image);

        const string sql =
            "SELECT c.CustomerID, c.CustName, o.OrderID FROM Customers AS c "
            + "LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') "
            + "ORDER BY c.CustomerID, o.OrderID";

        var rows = db.ReadSelect(sql);
        Assert.Equal(3, rows.Count);
        Assert.Equal(["1", "Alice", "101"], [rows[0][0].Integer!, rows[0][1].Text!, rows[0][2].Integer!]);
        Assert.Equal(["1", "Alice", "102"], [rows[1][0].Integer!, rows[1][1].Text!, rows[1][2].Integer!]);
        Assert.Equal(["3", "Cara", "104"], [rows[2][0].Integer!, rows[2][1].Text!, rows[2][2].Integer!]);

        // Unrecorded Dynaset neighbour refuses cleanly at Open time.
        using (BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            Assert.Null(SelectCursor.Open(plan, db, ResultKind.Dynaset, out SqlFailure? dynFail));
            Assert.NotNull(dynFail);
            Assert.Equal("NotModelled.OuterJoinPreservedSideOnPredicate", dynFail!.NotModelled);
        }

        // Unrecorded bind-time neighbours stay refused by name:
        // RIGHT JOIN, unordered LEFT JOIN, mixed preserved-only + right-only conjuncts, WHERE, DISTINCT, GROUP BY,
        // and derived-table wrapping.
        string[] refusedQueries =
        [
            "SELECT c.CustomerID, o.OrderID FROM Orders AS o RIGHT JOIN Customers AS c ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') ORDER BY c.CustomerID",
            "SELECT c.CustomerID, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND c.City = 'Paris')",
            "SELECT c.CustomerID, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND c.City = 'Paris' AND o.Shipped = True) ORDER BY c.CustomerID",
            "SELECT c.CustomerID, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') WHERE c.CustomerID > 0 ORDER BY c.CustomerID",
            "SELECT DISTINCT c.CustomerID, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') ORDER BY c.CustomerID",
            "SELECT c.CustomerID, COUNT(o.OrderID) AS Cnt FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') GROUP BY c.CustomerID ORDER BY c.CustomerID",
            "SELECT sub.CustomerID FROM (SELECT c.CustomerID, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') ORDER BY c.CustomerID) AS sub",
        ];
        foreach (string refused in refusedQueries)
        {
            using BoundSelect? plan = BoundSelect.Prepare(refused, db, out SqlFailure? fail);
            Assert.Null(plan);
            Assert.NotNull(fail);
            Assert.True(
                fail!.NotModelled == "NotModelled.OuterJoinPreservedSideOnPredicate",
                $"Expected NotModelled.OuterJoinPreservedSideOnPredicate for [{refused}], got: {fail}");
        }

        // INSERT ... SELECT with a preserved-side outer ON stays refused by name.
        Assert.True(ActionExecutor.Execute("CREATE TABLE JoinDst (CustomerID LONG, OrderID LONG)", db, options: 128).Succeeded);
        ActionOutcome insJoin = ActionExecutor.Execute(
            "INSERT INTO JoinDst SELECT c.CustomerID, o.OrderID FROM Customers AS c LEFT JOIN Orders AS o ON (c.CustomerID = o.CustomerID AND c.City = 'Paris') ORDER BY c.CustomerID",
            db,
            options: 128);
        Assert.False(insJoin.Succeeded);
        Assert.Equal("NotModelled.OuterJoinPreservedSideOnPredicate", insJoin.Failure?.NotModelled);

        // Adding an unmatched 'Paris' row (CustomerID=4, Dave) hits the undecided pre-filter vs inner-join demotion branch
        // and refuses honestly at Open time rather than guessing.
        Assert.True(ActionExecutor.Execute("INSERT INTO Customers VALUES (4, 'Dave', 'Paris')", db, options: 128).Succeeded);
        using (BoundSelect plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            Assert.Null(SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail));
            Assert.NotNull(openFail);
            Assert.Equal("NotModelled.OuterJoinPreservedSideOnPredicate", openFail!.NotModelled);
        }
    }

    [Fact]
    public void Target2_union_null_first_with_shadowing_alias_in_where_and_delete_forms_match_oracle()
    {
        // evidence/r-q76-lab-ready-gate/union-null-param-and-insert-note-coercion (b14a7ad016.a1 calls 24-46, 97-115).
        byte[] image = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "union-null-param-and-insert-note-coercion"),
            "after-setup-close");
        using var db = new WritableSqlFixture(image);

        // Calls 24-28: SELECT 1 AS Id, Null AS Tag FROM T WHERE ID = 1 UNION ALL SELECT 2, 'x' FROM T WHERE ID = 1
        // WHERE ID = 1 binds to T.ID (1 row from Arm 1, not 2), Field[0] = ("Id", Type 4, Size 4), Field[1] = ("Tag", Type 10, Size 255).
        const string unionNullText =
            "SELECT 1 AS Id, Null AS Tag FROM T WHERE ID = 1 UNION ALL SELECT 2, 'x' FROM T WHERE ID = 1";
        using (BoundSelect plan = BoundSelect.Prepare(unionNullText, db, out SqlFailure? bindFail)!)
        {
            Assert.Null(bindFail);
            Assert.Equal(2, plan.Columns.Count);
            Assert.Equal("Id", plan.Columns[0].Name);
            Assert.Equal(4, plan.Columns[0].FieldType);
            Assert.Equal(4, plan.Columns[0].Size);
            Assert.Equal("Tag", plan.Columns[1].Name);
            Assert.Equal(10, plan.Columns[1].FieldType);
            Assert.Equal(255, plan.Columns[1].Size);

            using SelectCursor cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? openFail)!;
            Assert.Null(openFail);
            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant r0c0, out _));
            Assert.True(cur.Read(1, out NativeVariant r0c1, out _));
            Assert.Equal((ushort)VarType.I4, r0c0.Vt);
            Assert.Equal(1, (int)r0c0.Int64);
            Assert.Equal((ushort)VarType.Null, r0c1.Vt);

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.True(cur.Read(0, out NativeVariant r1c0, out _));
            Assert.True(cur.Read(1, out NativeVariant r1c1, out _));
            Assert.Equal((ushort)VarType.I4, r1c0.Vt);
            Assert.Equal(2, (int)r1c0.Int64);
            Assert.Equal((ushort)VarType.Bstr, r1c1.Vt);
            Assert.Equal("x", Bstrs.Chars(r1c1.Pointer).ToString());
            SelectValues.Clear(ref r1c1);

            Assert.Equal(MoveOutcome.ReachedBoundary, cur.MoveNext());
        }

        // Calls 31-42: all-Null UNION ALL (Type 9, Size 510, 2 NULL rows) and all-Null UNION (1 NULL row).
        using (BoundSelect allNullAll = BoundSelect.Prepare(
            "SELECT Null AS V FROM T WHERE ID = 1 UNION ALL SELECT Null FROM T WHERE ID = 2", db, out SqlFailure? bf2)!)
        {
            Assert.Null(bf2);
            Assert.Equal(9, allNullAll.Columns[0].FieldType);
            Assert.Equal(510, allNullAll.Columns[0].Size);
        }
        Assert.Equal(2, db.ReadSelect("SELECT Null AS V FROM T WHERE ID = 1 UNION ALL SELECT Null FROM T WHERE ID = 2").Count);
        Assert.Single(db.ReadSelect("SELECT Null AS V FROM T WHERE ID = 1 UNION SELECT Null FROM T WHERE ID = 2"));

        // Calls 45-46: UNION ALL / UNION with unresolved NoSuchCol -> 3061 at open.
        foreach (string badUnion in new[]
        {
            "SELECT ID, Tag FROM T UNION ALL SELECT ID, NoSuchCol FROM T",
            "SELECT ID, Tag FROM T UNION SELECT ID, NoSuchCol FROM T",
        })
        {
            using BoundSelect p = BoundSelect.Prepare(badUnion, db, out SqlFailure? bf)!;
            Assert.Null(bf);
            Assert.Null(SelectCursor.Open(p, db, ResultKind.Snapshot, out SqlFailure? of));
            Assert.Equal(3061, of?.Number);
        }

        // Calls 79-88: 3 AutoT inserts -> after-autot-before-reopen-close structural parity.
        Assert.True(ActionExecutor.Execute("INSERT INTO AutoT (Title) VALUES ('r1')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO AutoT (Title) VALUES ('r2')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO AutoT (Title) VALUES ('r3')", db, options: 128).Succeeded);
        byte[] oraAfterAuto = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "union-null-param-and-insert-note-coercion"),
            "after-autot-before-reopen-close");
        Assert.Empty(NativeImageComparison.Compare(oraAfterAuto, db.Image.Snapshot(), FormatDescriptor.Jet4Family).Findings);

        // Calls 97-104: UPDATE T, unbracketed NOTE in INSERT column list -> 3134; in SELECT -> 3061.
        Assert.True(ActionExecutor.Execute("UPDATE T SET V = 11 WHERE ID = 1", db, options: 128).Succeeded);
        Assert.Equal(3134, ActionExecutor.Execute("INSERT INTO MissingTbl (ID, NOTE) VALUES (1, 'x')", db, options: 128).Failure?.Number);
        Assert.Equal(3134, ActionExecutor.Execute("INSERT INTO T (ID, NOTE) VALUES (9, 'x')", db, options: 128).Failure?.Number);
        using (BoundSelect pNote = BoundSelect.Prepare("SELECT ID, NOTE FROM T", db, out SqlFailure? bfNote)!)
        {
            Assert.Null(bfNote);
            Assert.Null(SelectCursor.Open(pNote, db, ResultKind.Snapshot, out SqlFailure? ofNote));
            Assert.Equal(3061, ofNote?.Number);
        }

        // Calls 105-120: single-table DELETE ignores invalid target specifiers and deletes matching rows,
        // matching after-delete-checks-close structurally.
        ActionOutcome d1 = ActionExecutor.Execute("DELETE WrongTable.* FROM DelT WHERE ID = 1", db, options: 128);
        Assert.True(d1.Succeeded);
        Assert.Equal(1, d1.RecordsAffected);

        ActionOutcome d2 = ActionExecutor.Execute("DELETE NoSuchCol FROM DelT WHERE ID = 2", db, options: 128);
        Assert.True(d2.Succeeded);
        Assert.Equal(1, d2.RecordsAffected);

        ActionOutcome d3 = ActionExecutor.Execute("DELETE DelT.NoSuchCol FROM DelT WHERE ID = 3", db, options: 128);
        Assert.True(d3.Succeeded);
        Assert.Equal(1, d3.RecordsAffected);

        Assert.True(ActionExecutor.Execute("INSERT INTO DelT VALUES (4, 'w')", db, options: 128).Succeeded);

        ActionOutcome d4 = ActionExecutor.Execute("DELETE DelT.* FROM DelT AS d", db, options: 128);
        Assert.True(d4.Succeeded);
        Assert.Equal(1, d4.RecordsAffected);

        var leftRows = db.ReadSelect("SELECT COUNT(*) AS DelTRowsLeft FROM DelT");
        Assert.Single(leftRows);
        Assert.Equal("0", leftRows[0][0].Integer);

        byte[] oraAfterDel = ReadSetupSnapshot(
            Path.Combine("r-q76-lab-ready-gate", "union-null-param-and-insert-note-coercion"),
            "after-delete-checks-close");
        Assert.Empty(NativeImageComparison.Compare(
            oraAfterDel,
            db.Image.Snapshot(),
            FormatDescriptor.Jet4Family,
            options: new NativeImageInspectionOptions(AllowDeferredGlobalFreeOnOpenDatabase: true)).Findings);

        // Unrecorded AliasShadowsColumn WHERE neighbours stay refused (DISTINCT, DISTINCTROW, TOP, GROUP BY, joined WHERE, derived table, inner derived query, MakeTable, INSERT ... SELECT).
        foreach (string refused in new[]
        {
            "SELECT DISTINCT 1 AS Id FROM T WHERE ID = 1",
            "SELECT DISTINCTROW 1 AS Id FROM T WHERE ID = 1",
            "SELECT TOP 1 1 AS Id FROM T WHERE ID = 1",
            "SELECT 1 AS Id, COUNT(*) AS C FROM T WHERE ID = 1 GROUP BY V",
            "SELECT 'x' AS Tag FROM T INNER JOIN AutoT ON T.ID = AutoT.AId WHERE Tag = 'a'",
            "SELECT 1 AS Id FROM (SELECT ID FROM T) AS Sub WHERE ID = 1",
            "SELECT Sub.Id FROM (SELECT 1 AS Id FROM T WHERE ID = 1) AS Sub",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(refused, db, out SqlFailure? fail);
            Assert.Null(plan);
            Assert.NotNull(fail);
            Assert.Equal("NotModelled.AliasShadowsColumn", fail!.NotModelled);
        }

        ActionOutcome makeShadow = ActionExecutor.Execute("SELECT 1 AS Id INTO MT_ShadowWhere FROM T WHERE ID = 1", db, options: 128);
        Assert.False(makeShadow.Succeeded);
        Assert.Equal("NotModelled.AliasShadowsColumn", makeShadow.Failure?.NotModelled);

        Assert.True(ActionExecutor.Execute("CREATE TABLE ShadowDst (ID LONG)", db, options: 128).Succeeded);
        ActionOutcome insShadow = ActionExecutor.Execute("INSERT INTO ShadowDst SELECT 1 AS ID FROM T WHERE ID = 1", db, options: 128);
        Assert.False(insShadow.Succeeded);
        Assert.Equal("NotModelled.AliasShadowsColumn", insShadow.Failure?.NotModelled);
    }

    private static byte[] ReadSetupSnapshot(string relativeFolder, string snapshotName)
    {
        string evidenceDir = Path.Combine(SqlFixture.Root(), "evidence", relativeFolder);
        string recordPath = Directory.GetFiles(evidenceDir, "*.a1.json").Single();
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
                && label == snapshotName
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Snapshot '{snapshotName}' not found in {recordPath}.");
    }
}
