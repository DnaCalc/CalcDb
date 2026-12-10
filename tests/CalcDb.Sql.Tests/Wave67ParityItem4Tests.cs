using System.Text.Json;

using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 67 Item 4 parity tests:
/// - Empty 0-byte Binary/VarBinary <c>ORDER BY</c> vs index order (<c>39636e482a.a1</c>)
/// - Distinct &amp; <c>GROUP BY</c> first-row <c>RepresentativeSpelling</c> (<c>r-q73-q6.a1</c>)
/// - <c>{guid {...}}</c> literal, DAO coercion, and SQL DML coercion (<c>r-q73-q5b.a1</c>)
/// - <c>DROP TABLE</c> FK-in-use error 3281 (<c>09ce34c140.a1</c>).
/// </summary>
public sealed unsafe class Wave67ParityItem4Tests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    [Fact]
    public void Empty_binary_orderby_sorts_last_asc_first_desc_while_index_keeps_empty_first()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            Path.Combine("r-q74-lab-ready-gate", "empty-binary-ado-write-and-orderby-accdb"));
        using var db = new WritableSqlFixture((byte[])snaps["after-emptybin-dml-close"].Clone());

        // Stored B values via ORDER BY ID: 1(Null), 2(Null), 3(01 02), 4(0-byte SAFEARRAY), 5(61).
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT ID, B FROM TB ORDER BY ID", db, out SqlFailure? sf))
        {
            Assert.Null(sf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal(1, (int)ReadVal(cur, 0).Int64);
            Assert.Equal(VarType.Null, (VarType)ReadVal(cur, 1).Vt);

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(2, (int)ReadVal(cur, 0).Int64);
            Assert.Equal(VarType.Null, (VarType)ReadVal(cur, 1).Vt);

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(3, (int)ReadVal(cur, 0).Int64);
            Assert.Equal([0x01, 0x02], ReadBytes(cur, 1));

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(4, (int)ReadVal(cur, 0).Int64);
            NativeVariant v4 = ReadVal(cur, 1);
            Assert.Equal(VarType.Array | VarType.UI1, (VarType)v4.Vt);
            Assert.Equal([], ReadBytes(cur, 1));

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(5, (int)ReadVal(cur, 0).Int64);
            Assert.Equal([0x61], ReadBytes(cur, 1));
        }

        // evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb (39636e482a.a1):
        // ORDER BY B ASC, ID ASC -> [1, 2, 3, 5, 4]; DESC -> [4, 5, 3, 2, 1].
        Assert.Equal([1, 2, 3, 5, 4], ReadIds(db, "SELECT ID FROM TB ORDER BY B ASC, ID ASC"));
        Assert.Equal([4, 5, 3, 2, 1], ReadIds(db, "SELECT ID FROM TB ORDER BY B DESC, ID DESC"));

        // Fixed-width BINARY(50) zero-padded row 4 sorts before 0102 in ASC and after 0102 in DESC.
        Assert.Equal([1, 2, 4, 3, 5], ReadIds(db, "SELECT ID FROM TB ORDER BY B2 ASC, ID ASC"));
        Assert.Equal([5, 3, 4, 2, 1], ReadIds(db, "SELECT ID FROM TB ORDER BY B2 DESC, ID DESC"));

        // IX_B index scan stores 0-byte row 4 before 0102: [1, 2, 4, 3, 5].
        TableDefinition tb = db.Table("TB")!;
        LogicalIndex ixB = tb.FindIndex("IX_B")!;
        PhysicalIndex pIxB = tb.PhysicalOf(ixB)!;
        var idxIds = new List<int>();
        using (RowReader rows = db.OpenRows(tb, out string? rf)!)
        {
            Assert.Null(rf);
            IndexNavigator nav = db.OpenIndex(tb, pIxB, out string? nf)!;
            Assert.Null(nf);
            for (IndexPosition? pos = nav.First(); pos is { } p; pos = nav.Next(p))
            {
                rows.Position(p.Row);
                FieldResult fr = rows.Read(tb.Columns[0]);
                Assert.True(fr.Succeeded);
                idxIds.Add((int)fr.Value.Integer);
            }
        }
        Assert.Equal([1, 2, 4, 3, 5], idxIds);

        // ORDER BY OLE Object O stays refused as NotModelled.FieldType (39636e482a.a1 seq 236 records ACE 3117).
        using BoundSelect? oleOrder = BoundSelect.Prepare("SELECT ID FROM TB ORDER BY O ASC, ID ASC", db, out SqlFailure? oleFail);
        Assert.Null(oleOrder);
        Assert.NotNull(oleFail);
        Assert.Equal("NotModelled.FieldType", oleFail!.NotModelled);
    }

    [Fact]
    public void Distinct_and_groupby_preserve_first_inserted_representative_spelling_for_r_q73_q6()
    {
        // evidence/r-q73-lab-ready-gate/collation-distinct-groupby-emptybin-and-hyperlink-accdb (r-q73-q6.a1):
        // Forward order T1 returns 'Strasse', 'Norway', 'Paris'; reversed order T2 returns 'Straße', 'Norway  ', 'paris'.
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T1 (ID COUNTER CONSTRAINT PK_T1 PRIMARY KEY, K TEXT(50))", db).Succeeded);
        foreach (string v in new[] { "Strasse", "Straße", "Norway", "Norway  ", "Paris", "paris" })
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO T1 (K) VALUES ('{v}')", db).Succeeded);
        }

        Assert.True(ActionExecutor.Execute("CREATE TABLE T2 (ID COUNTER CONSTRAINT PK_T2 PRIMARY KEY, K TEXT(50))", db).Succeeded);
        foreach (string v in new[] { "Straße", "Strasse", "Norway  ", "Norway", "paris", "Paris" })
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO T2 (K) VALUES ('{v}')", db).Succeeded);
        }

        var d1 = db.ReadSelect("SELECT DISTINCT K FROM T1 ORDER BY K").Select(static r => r[0].Text!).ToArray();
        Assert.Equal(["Norway", "Paris", "Strasse"], d1);

        var d2 = db.ReadSelect("SELECT DISTINCT K FROM T2 ORDER BY K").Select(static r => r[0].Text!).ToArray();
        Assert.Equal(["Norway  ", "paris", "Straße"], d2);

        var g1 = db.ReadSelect("SELECT K, COUNT(*) AS C FROM T1 GROUP BY K ORDER BY K")
            .Select(static r => (r[0].Text!, r[1].Integer!))
            .ToArray();
        Assert.Equal([("Norway", "2"), ("Paris", "2"), ("Strasse", "2")], g1);

        var g2 = db.ReadSelect("SELECT K, COUNT(*) AS C FROM T2 GROUP BY K ORDER BY K")
            .Select(static r => (r[0].Text!, r[1].Integer!))
            .ToArray();
        Assert.Equal([("Norway  ", "2"), ("paris", "2"), ("Straße", "2")], g2);
    }

    [Fact]
    public void Guid_literal_dao_assignment_and_sql_coercion_match_r_q73_q5b()
    {
        // evidence/r-q73-lab-ready-gate/guid-literal-coercion-and-dt2-put-accdb (r-q73-q5b.a1).
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            Path.Combine("r-q73-lab-ready-gate", "guid-literal-coercion-and-dt2-put-accdb"));
        using var db = new WritableSqlFixture((byte[])snaps["after-ddl"].Clone());

        // Calls 19 & 23: DAO Field.Value unwraps "{guid {...}}" while rejecting "not-a-guid" with 3421.
        ColumnDescriptor rCol = db.Table("G")!.Columns.Single(static c => c.Name == "R");
        nint bstrOk = AllocBstr("{guid {22222222-2222-2222-2222-222222222222}}");
        nint bstrBad = AllocBstr("not-a-guid");
        try
        {
            var okVar = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstrOk };
            ConversionResult okDao = AssignmentConversion.Convert(in okVar, rCol, 1033, allowDaoConversions: true);
            Assert.True(okDao.Succeeded, okDao.Error?.ToString());
            Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222").ToByteArray(), okDao.Value.Bytes);

            var badVar = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = bstrBad };
            ConversionResult badDao = AssignmentConversion.Convert(in badVar, rCol, 1033, allowDaoConversions: true);
            Assert.Equal(MutationError.Conversion, badDao.Error?.Number);
        }
        finally
        {
            Bstrs.Free(bstrOk);
            Bstrs.Free(bstrBad);
        }

        // Calls 30-34, 46: verify SELECT & WHERE readback on ACE's closed after-close snapshot, and verify SQL DML
        // INSERT/UPDATE + WHERE round-trip on a fresh contiguous table matching G's schema (avoids after-ddl's page gap 49..72).
        using (var aceClosed = new WritableSqlFixture((byte[])snaps["after-close"].Clone()))
        {
            var aceRows = aceClosed.ReadSelect("SELECT ID, R FROM G ORDER BY ID");
            Assert.Equal("{guid {00000000-0000-0000-0000-000000000000}}", aceRows.Single(static r => r[0].Integer == "1")[1].Text);
            Assert.Equal("{guid {00000000-0000-0000-0000-000000000000}}", aceRows.Single(static r => r[0].Integer == "3")[1].Text);
            Assert.Equal("{guid {44444444-5555-6666-7777-888888888888}}", aceRows.Single(static r => r[0].Integer == "4")[1].Text);
            Assert.Equal("{guid {00000000-0000-0000-0000-000000000000}}", aceRows.Single(static r => r[0].Integer == "5")[1].Text);
            Assert.Equal([4], ReadIds(aceClosed, "SELECT ID FROM G WHERE R = {guid {44444444-5555-6666-7777-888888888888}}"));
            Assert.Equal([], ReadIds(aceClosed, "SELECT ID FROM G WHERE R = '{guid {44444444-5555-6666-7777-888888888888}}'"));
            Assert.Equal([], ReadIds(aceClosed, "SELECT ID FROM G WHERE R = 'not-a-guid'"));
        }

        using var cleanDb = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE G (ID LONG CONSTRAINT PK_G PRIMARY KEY, R GUID)", cleanDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO G (ID, R) VALUES (1, {guid {11111111-1111-1111-1111-111111111111}})", cleanDb, options: 128).Succeeded);
        ActionOutcome ins3 = ActionExecutor.Execute("INSERT INTO G (ID, R) VALUES (3, 'not-a-guid')", cleanDb, options: 128);
        Assert.True(ins3.Succeeded, ins3.Failure?.ToString());
        ActionOutcome ins4 = ActionExecutor.Execute("INSERT INTO G (ID, R) VALUES (4, {guid {44444444-5555-6666-7777-888888888888}})", cleanDb, options: 128);
        Assert.True(ins4.Succeeded, ins4.Failure?.ToString());
        ActionOutcome ins5 = ActionExecutor.Execute("INSERT INTO G (ID, R) VALUES (5, '{guid {55555555-6666-7777-8888-999999999999}}')", cleanDb, options: 128);
        Assert.True(ins5.Succeeded, ins5.Failure?.ToString());
        ActionOutcome upd1 = ActionExecutor.Execute("UPDATE G SET R = 'bad' WHERE ID = 1", cleanDb, options: 128);
        Assert.True(upd1.Succeeded, upd1.Failure?.ToString());
        ActionOutcome insSel = ActionExecutor.Execute("INSERT INTO G (ID, R) SELECT 7, {guid {77777777-7777-7777-7777-777777777777}} FROM G WHERE ID = 1", cleanDb, options: 128);
        Assert.True(insSel.Succeeded, insSel.Failure?.ToString());

        // Non-text expression into GUID remains refused by name.
        ActionOutcome badType = ActionExecutor.Execute("INSERT INTO G (ID, R) VALUES (6, 12345)", cleanDb, options: 128);
        Assert.False(badType.Succeeded);
        Assert.Equal("NotModelled.ActionConversion", badType.Failure!.NotModelled);

        var rows = cleanDb.ReadSelect("SELECT ID, R FROM G ORDER BY ID");
        Assert.Equal("{guid {00000000-0000-0000-0000-000000000000}}", rows.Single(static r => r[0].Integer == "1")[1].Text);
        Assert.Equal("{guid {00000000-0000-0000-0000-000000000000}}", rows.Single(static r => r[0].Integer == "3")[1].Text);
        Assert.Equal("{guid {44444444-5555-6666-7777-888888888888}}", rows.Single(static r => r[0].Integer == "4")[1].Text);
        Assert.Equal("{guid {00000000-0000-0000-0000-000000000000}}", rows.Single(static r => r[0].Integer == "5")[1].Text);
        Assert.Equal("{guid {77777777-7777-7777-7777-777777777777}}", rows.Single(static r => r[0].Integer == "7")[1].Text);

        // Calls 34 & 46: WHERE equality admits unquoted {guid {...}}, returns EOF for quoted '{guid {...}}' and 'not-a-guid'.
        Assert.Equal([4], ReadIds(cleanDb, "SELECT ID FROM G WHERE R = {guid {44444444-5555-6666-7777-888888888888}}"));
        Assert.Equal([], ReadIds(cleanDb, "SELECT ID FROM G WHERE R = '{guid {44444444-5555-6666-7777-888888888888}}'"));
        Assert.Equal([], ReadIds(cleanDb, "SELECT ID FROM G WHERE R = 'not-a-guid'"));
    }

    [Fact]
    public void Drop_table_participating_in_relationship_refuses_with_3281_matching_r_q74_09ce34c140()
    {
        // evidence/r-q74-lab-ready-gate/com-stream-dao-readonly-find-olechunk-accdb (09ce34c140.a1 calls 206, 212[0]).
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            Path.Combine("r-q74-lab-ready-gate", "com-stream-dao-readonly-find-olechunk-accdb"));
        using var db = new WritableSqlFixture((byte[])snaps["after-dao-seed-close"].Clone());
        byte[] before = db.Image.Snapshot();

        ActionOutcome drop = ActionExecutor.Execute("DROP TABLE P1", db, options: 128, source: ActionErrorSource.Database);
        Assert.False(drop.Succeeded);
        Assert.Equal(3281, drop.Failure!.Number);
        Assert.Equal(
            "Cannot delete this index or table. It is either the current index or is used in a relationship.",
            drop.Failure.Message);
        Assert.Equal(before, db.Image.Snapshot());
    }

    [Fact]
    public void Calculated_memo_column_uses_effective_memo_type_for_sql_grouping_join_order_subquery_and_into()
    {
        // BUG-REV-090 (evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb, 60435d744e.a1 handle pc3):
        // Calculated Memo has TypeCode == Text and CalculatedResultType == Memo.
        byte[] image = ReadHandleSnapshot(
            Path.Combine("r-q74-lab-ready-gate", "calc-memo-decimal-empty-accdb"),
            "pc3");
        using var db = new WritableSqlFixture(image);

        // 1. Bare ORDER BY CM treats Calculated Memo as a Memo prefix sort key (MemoPrefix == true),
        //    whereas an expression over CM (ORDER BY CM & '') refuses as NotModelled.LongValueOrder.
        using BoundSelect? bareOrderPlan = BoundSelect.Prepare("SELECT CM FROM TC ORDER BY CM", db, out SqlFailure? bareOrderFail);
        Assert.Null(bareOrderFail);
        Assert.NotNull(bareOrderPlan);
        Assert.True(Assert.Single(bareOrderPlan.Order).MemoPrefix);

        using BoundSelect? exprOrderPlan = BoundSelect.Prepare("SELECT CM FROM TC ORDER BY CM & ''", db, out SqlFailure? orderFail);
        Assert.Null(exprOrderPlan);
        Assert.NotNull(orderFail);
        Assert.Equal("NotModelled.LongValueOrder", orderFail.NotModelled);

        // 2. JOIN ON CM = CM refuses with 3118 (Cannot join on Memo, OLE, or Hyperlink Object).
        using BoundSelect? joinPlan = BoundSelect.Prepare("SELECT a.ID FROM TC AS a INNER JOIN TC AS b ON a.CM = b.CM", db, out SqlFailure? joinFail);
        Assert.Null(joinPlan);
        Assert.NotNull(joinFail);
        Assert.Equal(3118, joinFail.Number);

        // 3. Non-EXISTS scalar subquery returning CM refuses with 3342.
        using BoundSelect? subPlan = BoundSelect.Prepare("SELECT (SELECT TOP 1 CM FROM TC) AS X FROM TC", db, out SqlFailure? subFail);
        Assert.Null(subPlan);
        Assert.NotNull(subFail);
        Assert.Equal(3342, subFail.Number);

        // 4. SELECT ... INTO over calculated column refuses cleanly as NotModelled.MakeTableColumnType.
        ActionOutcome intoOutcome = ActionExecutor.Execute("SELECT CM INTO MT FROM TC", db);
        Assert.False(intoOutcome.Succeeded);
        Assert.Equal("NotModelled.MakeTableColumnType", intoOutcome.Failure!.NotModelled);

        // 5. GROUP BY CM uses effective Memo prefix semantics in SelectCursor (rows <= 255 chars group cleanly; > 255 chars
        //    in pc3 refuse with NotModelled.GroupByLongValue instead of silently treating Calculated Memo as short Text).
        using BoundSelect? shortGroupPlan = BoundSelect.Prepare("SELECT CM, COUNT(*) AS C FROM TC WHERE ID <= 4 GROUP BY CM", db, out SqlFailure? shortGroupFail);
        Assert.Null(shortGroupFail);
        Assert.NotNull(shortGroupPlan);
        using SelectCursor? shortGroupCursor = SelectCursor.Open(shortGroupPlan, db, ResultKind.Snapshot, out SqlFailure? openShortFail);
        Assert.Null(openShortFail);
        Assert.NotNull(shortGroupCursor);
        int groupCount = 0;
        if (shortGroupCursor.MoveFirst() == MoveOutcome.Moved)
        {
            do
            {
                groupCount++;
                _ = ReadVal(shortGroupCursor, 0);
            }
            while (shortGroupCursor.MoveNext() == MoveOutcome.Moved);
        }
        Assert.True(groupCount > 0);

        using BoundSelect? longGroupPlan = BoundSelect.Prepare("SELECT CM, COUNT(*) AS C FROM TC GROUP BY CM", db, out SqlFailure? longGroupFail);
        Assert.Null(longGroupFail);
        Assert.NotNull(longGroupPlan);
        using SelectCursor? longGroupCursor = SelectCursor.Open(longGroupPlan, db, ResultKind.Snapshot, out SqlFailure? openLongFail);
        Assert.Null(longGroupCursor);
        Assert.NotNull(openLongFail);
        Assert.Equal("NotModelled.GroupByLongValue", openLongFail.NotModelled);

        // 6. JOIN ON CDec (TypeCode=Double, CalculatedResultType=Numeric) = CT classifies by effective types (16 vs 10),
        //    not physical Double vs Text (3615), and WHERE CM LIKE 'W*' treats Calculated Memo as NonTextLike.
        using BoundSelect? decJoinPlan = BoundSelect.Prepare("SELECT a.ID FROM TC AS a INNER JOIN TC AS b ON a.CDec = b.CT", db, out SqlFailure? decJoinFail);
        Assert.Null(decJoinPlan);
        Assert.NotNull(decJoinFail);
        Assert.Equal("NotModelled.JoinTypes", decJoinFail.NotModelled);
        Assert.Contains("type 16", decJoinFail.Message, StringComparison.Ordinal);

        using BoundSelect? likePlan = BoundSelect.Prepare("SELECT ID FROM TC WHERE CM LIKE 'W*'", db, out SqlFailure? likeFail);
        Assert.Null(likeFail);
        Assert.NotNull(likePlan);
        Assert.Equal(SingleTableWhereKind.NonTextLike, likePlan.SingleWhereOrder?.Kind);
    }

    private static byte[] ReadHandleSnapshot(string evidenceRelativeDir, string handle)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", evidenceRelativeDir);
        string recordPath = Directory.EnumerateFiles(dir, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.ValueKind == JsonValueKind.String && h.GetString() == handle
                && ev.TryGetProperty("bytes", out JsonElement bytes))
            {
                return Convert.FromHexString(bytes.GetString()!);
            }
        }
        throw new InvalidOperationException($"{evidenceRelativeDir}: no {handle} read in record");
    }

    private static List<int> ReadIds(WritableSqlFixture db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? sf);
        Assert.Null(sf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var ids = new List<int>();
        if (cur!.MoveFirst() == MoveOutcome.Moved)
        {
            do
            {
                ids.Add((int)ReadVal(cur, 0).Int64);
            }
            while (cur.MoveNext() == MoveOutcome.Moved);
        }
        return ids;
    }

    private static nint AllocBstr(string s) =>
        Bstrs.FromUnits(s.Length, s, static (dest, src) => src.AsSpan().CopyTo(dest));

    private static NativeVariant ReadVal(SelectCursor cur, int ordinal)
    {
        Assert.True(cur.Read(ordinal, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        return v;
    }

    private static byte[] ReadBytes(SelectCursor cur, int ordinal)
    {
        NativeVariant v = ReadVal(cur, ordinal);
        Assert.Equal(VarType.Array | VarType.UI1, (VarType)v.Vt);
        nint psa = v.Pointer;
        (int Lower, int Count)[] shape = SafeArrays.Shape(psa);
        int count = shape.Length == 0 ? 0 : shape[0].Count;
        var bytes = new byte[count];
        if (count > 0)
        {
            void* pvData = SafeArrays.ElementPointer(psa, shape[0].Lower);
            new ReadOnlySpan<byte>(pvData, count).CopyTo(bytes);
        }
        return bytes;
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string evidenceRelativeDir)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", evidenceRelativeDir);
        string recordPath = Directory.EnumerateFiles(dir, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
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
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }
}
