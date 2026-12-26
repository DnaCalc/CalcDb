using System.Runtime.InteropServices;
using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Corpus;
using CalcDb.Isam.Transactions;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 200 Track 1 (R-CURSOR-1 / R-SORT-3 / R-SQL-1 / R-CAT-1 / R-COMPLEX-1):
/// replays the three sealed ready-gate records:
/// <list type="bullet">
/// <item><c>evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb</c> (<c>765275189b.a1</c>):
/// all newly closed <c>QueryRecordCount.*</c> and <c>DynasetOrder.*</c> shapes on both ACCDB and Jet 4 MDB.</item>
/// <item><c>evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb</c> (<c>88d96758fb.a1</c>):
/// indexed Memo lifecycle across ACCDB <c>1033/0</c>, ACCDB <c>1033/1</c>, and Jet 4 MDB <c>1033/0</c>
/// (with kept-page <see cref="NativeImageComparison"/>), <c>1033/1</c> <c>AscendingSingleNonUnique</c> <c>LIKE</c>/<c>NOT LIKE</c>,
/// and all 7 recorded non-General locales (<c>0x0407</c>, <c>0x040A</c>, <c>0x040C</c>, <c>0x0405</c>, <c>0x041D</c>, <c>0x041F</c>, <c>0x0411</c>).</item>
/// <item><c>evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb</c> (<c>ac089f671a.a1</c>):
/// <c>ClearMemoAppendOnly</c> idempotent <c>False -> False</c> 0-byte no-op + direct <c>True -> False</c>
/// (with kept-page <see cref="NativeImageComparison"/>), plus exclusive <c>CreateDatabase</c> DDL (<c>TDrop_Ado</c>, <c>TAgg</c>)
/// on both ACCDB and Jet 4 MDB.</item>
/// </list>
/// </summary>
public sealed class Wave200R109R110EngineClosureTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const string HistoryToggleInputSha = "2c2eff8f0734"; // prefix check only; loaded by exact path below

    private static Dictionary<string, byte[]> ReadKeptSnapshots(string card, string question)
    {
        string folder = Path.Combine(SqlFixture.Root(), "evidence", card, question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handle) && handle.ValueKind == JsonValueKind.String
                && ev.TryGetProperty("bytes", out JsonElement bytes) && bytes.ValueKind == JsonValueKind.String)
            {
                result[handle.GetString()!] = Convert.FromHexString(bytes.GetString()!);
            }
        }
        return result;
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        Assert.True(failure is null, $"Bind failed for '{sql}': {failure}");
        Assert.NotNull(plan);
        return plan!;
    }

    private static SelectCursor Open(BoundSelect plan, ISqlDatabase db, ResultKind kind, NativeVariant?[]? parameters = null)
    {
        SelectCursor? cur = SelectCursor.Open(plan, db, kind, parameters, out SqlFailure? failure);
        Assert.True(failure is null, $"Open failed ({kind}): {failure}");
        Assert.NotNull(cur);
        return cur!;
    }

    private static long RecordCountOf(SelectCursor cursor)
    {
        Assert.True(cursor.TryRecordCount(out long count, out string? openName, out string? openDetail), $"{openName}: {openDetail}");
        return count;
    }

    private static List<object?[]> Drain(SelectCursor cursor)
    {
        var rows = new List<object?[]>();
        while (!cursor.Eof)
        {
            var row = new object?[cursor.Columns.Count];
            for (int i = 0; i < row.Length; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[i] = (VarType)v.Vt switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.I2 => (short)v.Int64,
                    VarType.I4 => (int)v.Int64,
                    VarType.I8 => v.Int64,
                    VarType.UI1 => (byte)v.Int64,
                    VarType.Bool => (short)v.Int64 != 0,
                    VarType.R4 => BitConverter.Int32BitsToSingle(unchecked((int)v.Int64)),
                    VarType.R8 => v.Double,
                    VarType.Date => v.Double,
                    VarType.Currency => v.Int64 / 10000m,
                    VarType.Bstr => v.Pointer == 0 ? "" : Bstrs.Chars(v.Pointer).ToString(),
                    _ => v.Int64,
                };
            }
            rows.Add(row);
            _ = cursor.MoveNext();
        }
        return rows;
    }

    // -------------------------------------------------------------------------
    // Cluster 1A: QueryRecordCount.* (r-q109 765275189b.a1, ACCDB & Jet 4 MDB)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("ha0")]
    [InlineData("hm0")]
    public void R_q109_query_recordcount_matrix_matches_ace_on_accdb_and_mdb(string handle)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q109-ready-gate", "vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb");
        using var db = new WritableSqlFixture(snaps[handle]);

        // ForwardOnly (8): ORDER BY = 1 -> 2 -> -1 at EOF
        using (BoundSelect plan = Prepare(db, "SELECT ID, V FROM T ORDER BY ID"))
        using (SelectCursor cur = Open(plan, db, ResultKind.ForwardOnly))
        {
            Assert.Equal(1, RecordCountOf(cur));
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(2, RecordCountOf(cur));
            while (!cur.Eof)
            {
                _ = cur.MoveNext();
            }
            Assert.Equal(-1, RecordCountOf(cur));
        }

        // ForwardOnly (8): derived table = 1 -> 2 -> -1 at EOF
        using (BoundSelect plan = Prepare(db, "SELECT * FROM (SELECT ID, V FROM T) AS D"))
        using (SelectCursor cur = Open(plan, db, ResultKind.ForwardOnly))
        {
            Assert.Equal(1, RecordCountOf(cur));
            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            Assert.Equal(2, RecordCountOf(cur));
            while (!cur.Eof)
            {
                _ = cur.MoveNext();
            }
            Assert.Equal(-1, RecordCountOf(cur));
        }

        // ForwardOnly (8): FROM-less SELECT 1 AS X = 1 -> -1 at EOF
        using (BoundSelect plan = Prepare(db, "SELECT 1 AS X"))
        using (SelectCursor cur = Open(plan, db, ResultKind.ForwardOnly))
        {
            Assert.Equal(1, RecordCountOf(cur));
            _ = cur.MoveNext();
            Assert.True(cur.Eof);
            Assert.Equal(-1, RecordCountOf(cur));
        }

        // Empty ForwardOnly stays refused by name (negative boundary)
        using (BoundSelect plan = Prepare(db, "SELECT ID, V FROM T WHERE ID < 0 ORDER BY ID"))
        using (SelectCursor cur = Open(plan, db, ResultKind.ForwardOnly))
        {
            Assert.False(cur.TryRecordCount(out _, out string? openName, out _));
            Assert.Equal("NotModelled.QueryRecordCount.ForwardOnly", openName);
        }

        foreach (ResultKind kind in new[] { ResultKind.Snapshot, ResultKind.Dynaset })
        {
            // UNION ALL: 1 -> 2 -> 8
            using (BoundSelect plan = Prepare(db, "SELECT ID, V FROM T UNION ALL SELECT ID, V FROM T"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(2, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(8, RecordCountOf(cur));
            }

            // UNION ... ORDER BY: eager 4 -> 4 -> 4
            using (BoundSelect plan = Prepare(db, "SELECT ID, V FROM T UNION SELECT ID, V FROM T ORDER BY ID DESC"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(4, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(4, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(4, RecordCountOf(cur));
            }

            // 3-arm UNION: eager 3 -> 3 -> 3
            using (BoundSelect plan = Prepare(db, "SELECT ID, V FROM T WHERE ID = 1 UNION SELECT ID, V FROM T WHERE ID = 2 UNION SELECT ID, V FROM T WHERE ID = 3"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(3, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(3, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(3, RecordCountOf(cur));
            }

            // Derived table: 1 -> 4 -> 4
            using (BoundSelect plan = Prepare(db, "SELECT * FROM (SELECT ID, V FROM T) AS D"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(4, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(4, RecordCountOf(cur));
            }

            // FROM-less SELECT 1 AS X: 1 -> 1
            using (BoundSelect plan = Prepare(db, "SELECT 1 AS X"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(1, RecordCountOf(cur));
            }

            // INNER JOIN without ORDER BY: 1 -> 2 -> 2
            using (BoundSelect plan = Prepare(db, "SELECT T.ID, T2.W FROM T INNER JOIN T2 ON T.ID = T2.FK"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(2, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(2, RecordCountOf(cur));
            }

            // LEFT JOIN ... WHERE ... ORDER BY: eager 4 -> 4 -> 4
            using (BoundSelect plan = Prepare(db, "SELECT T.ID, T2.W FROM T LEFT JOIN T2 ON T.ID = T2.FK WHERE T.ID >= 1 ORDER BY T.ID"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(4, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(4, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(4, RecordCountOf(cur));
            }

            // GROUP BY ... TOP 2: 1 -> 2 -> 2
            using (BoundSelect plan = Prepare(db, "SELECT TOP 2 Tag, Sum(V) AS S FROM T GROUP BY Tag ORDER BY Tag"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(2, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(2, RecordCountOf(cur));
            }

            // GROUP BY + DISTINCT: eager 3 -> 3 -> 3
            using (BoundSelect plan = Prepare(db, "SELECT DISTINCT Tag, Count(*) AS C FROM T GROUP BY Tag"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(3, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(3, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(3, RecordCountOf(cur));
            }

            // TRANSFORM Sum(V) SELECT K ... PIVOT P: 1 -> 2 -> 3
            using (BoundSelect plan = Prepare(db, "TRANSFORM Sum(V) SELECT K FROM TX GROUP BY K PIVOT P"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(2, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(3, RecordCountOf(cur));
            }

            // TRANSFORM Sum(V) SELECT DISTINCT K ... PIVOT P: 1 -> 2 -> 3
            using (BoundSelect plan = Prepare(db, "TRANSFORM Sum(V) SELECT DISTINCT K FROM TX GROUP BY K PIVOT P"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(2, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(3, RecordCountOf(cur));
            }

            // Negative boundary: >2-row GROUP BY TOP partial MoveNext refuses by name before MoveLast
            using (BoundSelect plan = Prepare(db, "SELECT TOP 3 Tag, Sum(V) AS S FROM T GROUP BY Tag ORDER BY Tag"))
            using (SelectCursor cur = Open(plan, db, kind))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.False(cur.TryRecordCount(out _, out string? openName, out _));
                Assert.Equal("NotModelled.QueryRecordCount.GroupByTopPartialMove", openName);
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(3, RecordCountOf(cur));
            }
        }
    }

    // -------------------------------------------------------------------------
    // Cluster 1B: DynasetOrder.* (r-q109 765275189b.a1, ACCDB & Jet 4 MDB)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("ha0")]
    [InlineData("hm0")]
    public void R_q109_dynaset_order_composite_pk_and_competing_indexes_match_ace(string handle)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q109-ready-gate", "vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb");
        using var db = new WritableSqlFixture(snaps[handle]);

        // Composite PK: WHERE A = 1 AND B BETWEEN 10 AND 20 -> (1,10,'r3'), (1,15,'r4'), (1,20,'r2')
        using (BoundSelect plan = Prepare(db, "SELECT A, B, V FROM TCPK WHERE A = 1 AND B BETWEEN 10 AND 20"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Dynaset))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Equal(["r3", "r4", "r2"], rows.Select(r => (string)r[2]!).ToArray());
        }

        // Composite PK: reversed BETWEEN 20 AND 10 -> (1,10,'r3'), (1,15,'r4'), (1,20,'r2')
        using (BoundSelect plan = Prepare(db, "SELECT A, B, V FROM TCPK WHERE A = 1 AND B BETWEEN 20 AND 10"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Dynaset))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Equal(["r3", "r4", "r2"], rows.Select(r => (string)r[2]!).ToArray());
        }

        // Composite PK: leading-column range WHERE A >= 2 -> (2,10,'r6'), (2,30,'r1'), (3,5,'r5')
        using (BoundSelect plan = Prepare(db, "SELECT A, B, V FROM TCPK WHERE A >= 2"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Dynaset))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Equal(["r6", "r1", "r5"], rows.Select(r => (string)r[2]!).ToArray());
        }

        // Composite PK: parameterized WHERE A = pA AND B >= pB (pA=1, pB=15) -> (1,15,'r4'), (1,20,'r2'), (1,25,'r7')
        using (BoundSelect plan = Prepare(db, "PARAMETERS pA LONG, pB LONG; SELECT A, B, V FROM TCPK WHERE A = pA AND B >= pB"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Dynaset, [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 15 }]))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Equal(["r4", "r2", "r7"], rows.Select(r => (string)r[2]!).ToArray());
        }

        // Competing indexes (UX unique on U vs IX non-unique on X, no PK):
        // SELECT * FROM TComp orders by UX (ID = 2, 4, 1, 3)
        using (BoundSelect plan = Prepare(db, "SELECT ID, U, X, V FROM TComp"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Dynaset))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Equal([2, 4, 1, 3], rows.Select(r => (int)r[0]!).ToArray());
        }

        // WHERE X >= 100 orders by IX (ID = 3, 1, 4, 2)
        using (BoundSelect plan = Prepare(db, "SELECT ID, U, X, V FROM TComp WHERE X >= 100"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Dynaset))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Equal([3, 1, 4, 2], rows.Select(r => (int)r[0]!).ToArray());
        }
    }

    // -------------------------------------------------------------------------
    // Cluster 2A: Indexed Memo lifecycle (r-q109 88d96758fb.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("h128_0", "h128_1", "h128_2", true, false)]
    [InlineData("h256_0", "h256_1", null, false, false)]
    [InlineData("h64_0", "h64_1", "h64_2", false, true)]
    public void R_q109_indexed_memo_lifecycle_queries_seek_dml_and_drop_index(
        string setupHandle,
        string dmlHandle,
        string? dropIxHandle,
        bool testShortUpper3022,
        bool isMdb)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q109-ready-gate", "sort-memo-indexing-and-collation-corners-accdb-mdb");
        byte[] setupBytes = snaps[setupHandle];
        using var db = new WritableSqlFixture(setupBytes);

        // 1. UNIQUE Memo index collision checks on TMU (255-char prefix -> 3022, 'short'/'SHORT' -> 3022)
        ActionOutcome dup260 = ActionExecutor.Execute("INSERT INTO TMU VALUES (2, String(260, 'a') & '2')", db, options: 128);
        Assert.False(dup260.Succeeded);
        Assert.Equal(3022, dup260.Failure?.Number);
        if (testShortUpper3022)
        {
            ActionOutcome dupCase = ActionExecutor.Execute("INSERT INTO TMU VALUES (4, 'SHORT')", db, options: 128);
            Assert.False(dupCase.Succeeded);
            Assert.Equal(3022, dupCase.Failure?.Number);
        }

        // 2. ORDER BY M ASC & DESC on TM (88d96758fb.a1 calls 52/56, 136/140, 243/247):
        // under 1033/1 (h256_0), 255*'x' encodes to 510+ bytes + ID > 510 so FinishComposite's 2-byte digest orders [9, 8, 10] ASC.
        int[] expectedAsc = setupHandle == "h256_0"
            ? [1, 2, 4, 3, 5, 6, 7, 9, 8, 10]
            : [1, 2, 4, 3, 5, 6, 7, 8, 9, 10];
        using (BoundSelect plan = Prepare(db, "SELECT ID, Len(M) AS L, Left(M, 8) AS H, Right(M, 4) AS T FROM TM ORDER BY M ASC, ID ASC"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Equal(expectedAsc, rows.Select(r => (int)r[0]!).ToArray());
        }
        using (BoundSelect plan = Prepare(db, "SELECT ID, Len(M) AS L, Left(M, 8) AS H, Right(M, 4) AS T FROM TM ORDER BY M DESC, ID ASC"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Equal([8, 9, 10, 6, 7, 5, 3, 4, 2, 1], rows.Select(r => (int)r[0]!).ToArray());
        }

        // 3. SELECT DISTINCT M FROM TM -> ACE 3163
        using (BoundSelect plan = Prepare(db, "SELECT DISTINCT M FROM TM"))
        {
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, null, out SqlFailure? distinctFail);
            Assert.Null(cur);
            Assert.NotNull(distinctFail);
            Assert.Equal(3163, distinctFail!.Number);
        }

        // 4. SELECT M, Count(*) AS C FROM TM GROUP BY M -> 255-char truncation (Count=3 for 255*'x', Count=2 for 'ßeta')
        using (BoundSelect plan = Prepare(db, "SELECT M, Count(*) AS C FROM TM GROUP BY M"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Equal(7, rows.Count);
            Assert.Null(rows[0][0]);
            Assert.Equal(1, rows[0][1]);
            Assert.Equal("", rows[1][0]);
            Assert.Equal(1, rows[1][1]);
            Assert.Equal("Alpha", rows[2][0]);
            Assert.Equal(1, rows[2][1]);
            Assert.Equal("beta", rows[3][0]);
            Assert.Equal(1, rows[3][1]);
            Assert.Equal("café", rows[4][0]);
            Assert.Equal(1, rows[4][1]);
            Assert.Equal("ßeta", rows[5][0]);
            Assert.Equal(2, rows[5][1]);
            Assert.Equal(new string('x', 255), rows[6][0]);
            Assert.Equal(3, rows[6][1]);
        }

        // 5. TableCursor Index="IX_M" Seek (= / >= / > on short, 255-char, >255-char -> NoMatch)
        TableDefinition tm = db.Table("TM")!;
        ColumnDescriptor idCol = tm.Columns.Single(c => c.Name == "ID");
        using (TableCursor tc = db.OpenCursor(tm, out string? curErr)!)
        {
            Assert.Null(curErr);
            Assert.Equal(IndexRefusal.None, tc.SetIndex("IX_M"));

            Assert.Equal(IndexRefusal.None, tc.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText("alpha".AsMemory()))], out bool found));
            Assert.True(found);
            Assert.Equal(4, unchecked((int)tc.Read(idCol).Value.Bits));

            Assert.Equal(IndexRefusal.None, tc.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText("ßeta".AsMemory()))], out found));
            Assert.True(found);
            Assert.Equal(6, unchecked((int)tc.Read(idCol).Value.Bits));

            string x255 = new('x', 255);
            Assert.Equal(IndexRefusal.None, tc.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(x255.AsMemory()))], out found));
            Assert.True(found);
            Assert.Equal(8, unchecked((int)tc.Read(idCol).Value.Bits));

            string x260A = new string('x', 260) + "A";
            Assert.Equal(IndexRefusal.None, tc.Seek(SeekOperator.Equal, [new SeekKey(KeyValue.OfText(x260A.AsMemory()))], out found));
            Assert.False(found);

            Assert.Equal(IndexRefusal.None, tc.Seek(SeekOperator.GreaterOrEqual, [new SeekKey(KeyValue.OfText(x255.AsMemory()))], out found));
            Assert.True(found);
            Assert.Equal(8, unchecked((int)tc.Read(idCol).Value.Bits));

            Assert.Equal(IndexRefusal.None, tc.Seek(SeekOperator.Greater, [new SeekKey(KeyValue.OfText(x255.AsMemory()))], out found));
            Assert.False(found);
        }

        // 6. UPDATE (short->261, 261->short, 261->NULL) + DELETE on indexed Memo + structural comparison against kept dml snapshot
        using var dmlDb = new WritableSqlFixture(setupBytes);
        ActionOutcome u1 = ActionExecutor.Execute("UPDATE TM SET M = String(260, 'y') & 'Z' WHERE ID = 3", dmlDb, options: 128);
        Assert.True(u1.Succeeded, $"u1 failed ({setupHandle}): {u1.Failure}");
        ActionOutcome u2 = ActionExecutor.Execute("UPDATE TM SET M = 'shortened' WHERE ID = 9", dmlDb, options: 128);
        Assert.True(u2.Succeeded, $"u2 failed ({setupHandle}): {u2.Failure}");
        ActionOutcome u3 = ActionExecutor.Execute("UPDATE TM SET M = NULL WHERE ID = 10", dmlDb, options: 128);
        Assert.True(u3.Succeeded, $"u3 failed ({setupHandle}): {u3.Failure}");
        ActionOutcome d1 = ActionExecutor.Execute("DELETE FROM TM WHERE ID = 8", dmlDb, options: 128);
        Assert.True(d1.Succeeded, $"d1 failed ({setupHandle}): {d1.Failure}");
        (MutationOpen closeOpen1, string? closeDetail1) = dmlDb.Workspace.PublishCloseCommit(dmlDb.Cache);
        Assert.Equal(MutationOpen.None, closeOpen1);
        Assert.Null(closeDetail1);

        NativeImageVerdict dmlVerdict = NativeImageComparison.Compare(snaps[dmlHandle], dmlDb.Image.Snapshot(), D);
        Assert.True(dmlVerdict.Findings.Count == 0, $"DML structural findings ({setupHandle} -> {dmlHandle}): {string.Join("; ", dmlVerdict.Findings)}");

        // 7. DROP INDEX IX_M ON TM against kept dropix snapshot
        using var dropDb = new WritableSqlFixture(snaps[dmlHandle]);
        ActionOutcome dropOut = ActionExecutor.Execute("DROP INDEX IX_M ON TM", dropDb);
        Assert.True(dropOut.Succeeded, dropOut.Failure?.ToString());
        (MutationOpen closeOpen2, string? closeDetail2) = dropDb.Workspace.PublishCloseCommit(dropDb.Cache);
        Assert.Equal(MutationOpen.None, closeOpen2);
        Assert.Null(closeDetail2);

        if (dropIxHandle is not null)
        {
            NativeImageVerdict dropVerdict = NativeImageComparison.Compare(snaps[dropIxHandle], dropDb.Image.Snapshot(), D);
            Assert.True(dropVerdict.Findings.Count == 0, $"DROP INDEX structural findings ({dmlHandle} -> {dropIxHandle}, mdb={isMdb}): {string.Join("; ", dropVerdict.Findings)}");
        }
    }

    // -------------------------------------------------------------------------
    // Cluster 2B: 1033/1 AscendingSingleNonUnique LIKE/NOT LIKE (88d96758fb.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q109_general_1033_1_ascending_single_non_unique_like_and_not_like_match_ace()
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q109-ready-gate", "sort-memo-indexing-and-collation-corners-accdb-mdb");
        using var db = new WritableSqlFixture(snaps["h256_2"]);

        using (BoundSelect plan = Prepare(db, "SELECT ID, S FROM TA WHERE S LIKE 'ab*' ORDER BY ID"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            Assert.Equal([1, 2, 3], Drain(cur).Select(r => (int)r[0]!).ToArray());
        }

        using (BoundSelect plan = Prepare(db, "SELECT ID, S FROM TA WHERE S LIKE 'ß*' ORDER BY ID"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            Assert.Equal([5, 6, 7], Drain(cur).Select(r => (int)r[0]!).ToArray());
        }

        using (BoundSelect plan = Prepare(db, "SELECT ID, S FROM TA WHERE S LIKE 'café*' ORDER BY ID"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            Assert.Equal([8, 9], Drain(cur).Select(r => (int)r[0]!).ToArray());
        }

        using (BoundSelect plan = Prepare(db, "SELECT ID, S FROM TA WHERE S NOT LIKE 'ab*' ORDER BY ID"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            Assert.Equal([4, 5, 6, 7, 8, 9, 10, 11, 13], Drain(cur).Select(r => (int)r[0]!).ToArray());
        }

        using (BoundSelect plan = Prepare(db, "SELECT ID, S FROM TA ORDER BY S, ID"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            Assert.Equal([12, 13, 4, 1, 2, 3, 11, 8, 9, 10, 5, 6, 7], Drain(cur).Select(r => (int)r[0]!).ToArray());
        }

        // Negative boundary: unrecorded non-prefix NOT LIKE under 1033/1 stays refused by name.
        using BoundSelect? nonPrefix = BoundSelect.Prepare("SELECT ID FROM TA WHERE S NOT LIKE '*b*'", db, out SqlFailure? npFail);
        Assert.Null(nonPrefix);
        Assert.Equal("NotModelled.IndexedLike", npFail?.NotModelled);
    }

    // -------------------------------------------------------------------------
    // Cluster 2C: 7 Non-General Locales ORDER BY, StrComp(..., 1), LIKE (88d96758fb.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("hde", new[] { 7, 6, 5, 8, 1, 2, 3, 4 }, "SELECT StrComp('ß','ss',1) AS C1, StrComp('ä','ae',1) AS C2, StrComp('ä','a',1) AS C3", new short[] { 0, -1, 1 }, "SELECT ID, S FROM T WHERE S LIKE 'ß*' ORDER BY ID", new[] { 1, 2, 3, 4 })]
    [InlineData("hes", new[] { 1, 3, 2, 4, 5, 7, 6, 8, 9, 11, 10, 12 }, "SELECT StrComp('ch','cz',1) AS C1, StrComp('ll','lz',1) AS C2, StrComp('ñ','n',1) AS C3", new short[] { -1, -1, 1 }, "SELECT ID, S FROM T WHERE S LIKE 'c*' ORDER BY ID", new[] { 1, 3 })]
    [InlineData("hfr", new[] { 5, 6, 1, 3, 2, 4 }, "SELECT StrComp('coté','côte',1) AS C1, StrComp('ae','æ',1) AS C2", new short[] { -1, 0 }, "SELECT ID, S FROM T WHERE S LIKE 'co*' ORDER BY ID", new[] { 1, 2 })]
    [InlineData("hcs", new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }, "SELECT StrComp('ch','h',1) AS C1, StrComp('č','c',1) AS C2, StrComp('ř','r',1) AS C3", new short[] { -1, 1, 1 }, "SELECT ID, S FROM T WHERE S LIKE 'c*' ORDER BY ID", new[] { 1 })]
    [InlineData("hsv", new[] { 1, 6, 7, 2, 3, 4, 5 }, "SELECT StrComp('å','z',1) AS C1, StrComp('ä','a',1) AS C2, StrComp('v','w',1) AS C3", new short[] { -1, 1, -1 }, "SELECT ID, S FROM T WHERE S LIKE 'a*' ORDER BY ID", new[] { 1 })]
    [InlineData("htr", new[] { 3, 4, 6, 1, 2, 5 }, "SELECT StrComp('i','I',1) AS C1, StrComp('i','İ',1) AS C2, StrComp('ı','I',1) AS C3", new short[] { 0, -1, 1 }, "SELECT ID, S FROM T WHERE S LIKE 'i*' ORDER BY ID", new[] { 1, 2, 5 })]
    [InlineData("hja", new[] { 1, 2, 3, 4, 8, 5, 6, 7 }, "SELECT StrComp('あ','ア',1) AS C1, StrComp('ア','ｱ',1) AS C2", new short[] { 0, 0 }, "SELECT ID, S FROM T WHERE S LIKE 'あ*' ORDER BY ID", new[] { 3, 4, 8 })]
    public void R_q109_non_general_locales_order_by_strcomp_and_like_match_ace(
        string handle,
        int[] expectedOrderIds,
        string strCompSql,
        short[] expectedStrComp,
        string likeSql,
        int[] expectedLikeIds)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q109-ready-gate", "sort-memo-indexing-and-collation-corners-accdb-mdb");
        using var db = new WritableSqlFixture(snaps[handle]);

        using (BoundSelect plan = Prepare(db, "SELECT ID, S FROM T ORDER BY S, ID"))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            Assert.Equal(expectedOrderIds, Drain(cur).Select(r => (int)r[0]!).ToArray());
        }

        using (BoundSelect plan = Prepare(db, strCompSql))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            List<object?[]> rows = Drain(cur);
            Assert.Single(rows);
            Assert.Equal(expectedStrComp, rows[0].Select(v => (short)v!).ToArray());
        }

        using (BoundSelect plan = Prepare(db, likeSql))
        using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
        {
            Assert.Equal(expectedLikeIds, Drain(cur).Select(r => (int)r[0]!).ToArray());
        }

        if (handle == "hde")
        {
            // Additional recorded German LIKE 'a*' -> [5:'ae', 7:'a'] (excludes 'ä', call 320).
            using BoundSelect plan = Prepare(db, "SELECT ID, S FROM T WHERE S LIKE 'a*' ORDER BY ID");
            using SelectCursor cur = Open(plan, db, ResultKind.Snapshot);
            Assert.Equal([5, 7], Drain(cur).Select(r => (int)r[0]!).ToArray());
        }
    }

    // -------------------------------------------------------------------------
    // Cluster 3A: ClearMemoAppendOnly (r-q110 ac089f671a.a1 & r-cplx-rebuild)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q110_clear_memo_appendonly_false_to_false_noop_and_true_to_false_match_ace()
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q110-ready-gate", "ddl-compact-and-field-properties-edges-accdb-mdb");
        const ulong fixedDateBits = 0x40E6B1E0F2520000UL;

        // 1. Idempotent False -> False on fresh Memo column (hao0 -> hao1): pure 0-byte no-op.
        byte[] hao0 = snaps["hao0"];
        using (var db = new WritableSqlFixture(hao0))
        {
            SchemaOutcome noop = db.OpenSchemaWriter(out _)!.SetFieldAppendOnly(db.Workspace, "TH", "Notes", appendOnly: false, fixedDateBits);
            Assert.True(noop.Succeeded, noop.Refused?.NotWritten ?? noop.Accepted.Detail);
            Assert.False(noop.PublishedAny);
            Assert.Equal(hao0, db.Image.Snapshot());
            Assert.Equal(snaps["hao1"], db.Image.Snapshot());
        }

        // 2. Direct True -> False after edits (hao3 -> hao4): 0 structural findings vs ACE's 18 changed pages.
        using (var db = new WritableSqlFixture(snaps["hao3"]))
        {
            SchemaOutcome clear = db.OpenSchemaWriter(out _)!.SetFieldAppendOnly(db.Workspace, "TH", "Notes", appendOnly: false, fixedDateBits);
            Assert.True(clear.Succeeded, clear.Refused?.NotWritten ?? clear.Accepted.Detail);
            db.OnSchemaPublished(clear.ExtentPages);
            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            NativeImageVerdict verdict = NativeImageComparison.Compare(snaps["hao4"], db.Image.Snapshot(), D);
            Assert.True(verdict.Findings.Count == 0, $"ClearMemoAppendOnly structural findings: {string.Join("; ", verdict.Findings)}");
        }

        // 3. Post-clear UPDATE + idempotent False -> False (hao4 -> hao5): 0 structural findings.
        using (var db = new WritableSqlFixture(snaps["hao4"]))
        {
            Assert.True(ActionExecutor.Execute("UPDATE TH SET Notes = 'v3' WHERE ID = 1", db).Succeeded);
            byte[] afterUpdate = db.Image.Snapshot();
            SchemaOutcome postNoop = db.OpenSchemaWriter(out _)!.SetFieldAppendOnly(db.Workspace, "TH", "Notes", appendOnly: false, fixedDateBits);
            Assert.True(postNoop.Succeeded, postNoop.Refused?.NotWritten ?? postNoop.Accepted.Detail);
            Assert.False(postNoop.PublishedAny);
            Assert.Equal(afterUpdate, db.Image.Snapshot());

            NativeImageVerdict verdict = NativeImageComparison.Compare(snaps["hao5"], db.Image.Snapshot(), D);
            Assert.True(verdict.Findings.Count == 0, $"Post-clear no-op structural findings: {string.Join("; ", verdict.Findings)}");
        }

        // 4. Replay r-cplx-rebuild/history-toggle-delete False -> False no-op on r-cplx-rebuild-cx-history.accdb.
        string histPath = Path.Combine(SqlFixture.Root(), "evidence", "artifacts", "2c2eff8f07348be3d413138e6a04e0f0956275126f41555c7be2cc26e97d3531");
        if (File.Exists(histPath))
        {
            byte[] histBytes = File.ReadAllBytes(histPath);
            using var histDb = new WritableSqlFixture(histBytes);
            SchemaOutcome histNoop = histDb.OpenSchemaWriter(out _)!.SetFieldAppendOnly(histDb.Workspace, "T", "Notes", appendOnly: false, fixedDateBits);
            Assert.True(histNoop.Succeeded, histNoop.Refused?.NotWritten ?? histNoop.Accepted.Detail);
            Assert.False(histNoop.PublishedAny);
            Assert.Equal(histBytes, histDb.Image.Snapshot());
        }
    }

    // -------------------------------------------------------------------------
    // Cluster 3B: Exclusive CreateDatabase DDL (TDrop_Ado & TAgg, ac089f671a.a1)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false, "hexa")]
    [InlineData(true, "hexm")]
    public void R_q110_exclusive_createdatabase_ddl_tdrop_ado_and_tagg_match_ace_structurally(bool isMdb, string handle)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q110-ready-gate", "ddl-compact-and-field-properties-edges-accdb-mdb");
        DateTime ts = new(2026, 12, 26, 11, 15, 22, DateTimeKind.Utc);
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(
            isMdb ? NewDatabaseRequest.Jet4MdbGeneral(ts) : NewDatabaseRequest.AccdbGeneral(ts));

        using var db = new WritableSqlFixture(fresh, exclusive: true);

        Assert.True(ActionExecutor.Execute("CREATE TABLE DParent (ID LONG CONSTRAINT PK_DP PRIMARY KEY)", db).Succeeded);
        ActionOutcome dropAdo = ActionExecutor.Execute(
            "CREATE TABLE TDrop_Ado (ID LONG CONSTRAINT PK_TDA PRIMARY KEY, U TEXT(20) CONSTRAINT UQ_TDA UNIQUE, PID LONG CONSTRAINT FK_TDA REFERENCES DParent(ID))",
            db);
        Assert.True(dropAdo.Succeeded, dropAdo.Failure?.ToString());

        string tAggDdl = isMdb
            ? "CREATE TABLE TAgg (ID LONG CONSTRAINT PK_TAgg PRIMARY KEY, B BYTE, I SHORT, L LONG, S SINGLE, D DOUBLE, C CURRENCY, DT DATETIME, YN YESNO, T TEXT(20), M MEMO, BIN BINARY(8), G GUID)"
            : "CREATE TABLE TAgg (ID LONG CONSTRAINT PK_TAgg PRIMARY KEY, B BYTE, I SHORT, L LONG, S SINGLE, D DOUBLE, C CURRENCY, DT DATETIME, YN YESNO, T TEXT(20), M MEMO, BIN BINARY(8), G GUID, BI BIGINT, DT2 DATETIME2)";
        ActionOutcome tAgg = ActionExecutor.Execute(tAggDdl, db);
        Assert.True(tAgg.Succeeded, tAgg.Failure?.ToString());

        Assert.True(ActionExecutor.Execute("INSERT INTO DParent VALUES (1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TDrop_Ado VALUES (10, 'u1', 1)", db).Succeeded);

        string tAggInsert = isMdb
            ? "INSERT INTO TAgg VALUES (1, 7, -12, 100000, 1.5, 2.25, 19.95, #2026-01-15#, True, 'hi', 'memo text', NULL, '{12345678-1234-1234-1234-1234567890AB}')"
            : "INSERT INTO TAgg VALUES (1, 7, -12, 100000, 1.5, 2.25, 19.95, #2026-01-15#, True, 'hi', 'memo text', NULL, '{12345678-1234-1234-1234-1234567890AB}', 9000000000, #2026-01-15 12:34:56#)";
        ActionOutcome ins = ActionExecutor.Execute(tAggInsert, db);
        Assert.True(ins.Succeeded, ins.Failure?.ToString());

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        NativeImageVerdict verdict = NativeImageComparison.Compare(snaps[handle], db.Image.Snapshot(), D);
        Assert.True(verdict.Findings.Count == 0, $"Exclusive DDL ({handle}) structural findings: {string.Join("; ", verdict.Findings)}");
    }

    [Theory]
    [InlineData("h128_0", FileFormat.Ace2007, (sbyte)0, true)]
    [InlineData("h256_0", FileFormat.Ace2010, (sbyte)1, false)]
    [InlineData("h64_0", FileFormat.Jet4, (sbyte)0, false)]
    public void R_q109_indexed_memo_ddl_setup_create_unique_index_matches_ace_structurally(
        string expectedHandle,
        FileFormat format,
        sbyte sortVersion,
        bool insertShortRow)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q109-ready-gate", "sort-memo-indexing-and-collation-corners-accdb-mdb");
        DateTime ts = new(2026, 12, 26, 10, 37, 10, DateTimeKind.Utc);
        var req = new NewDatabaseRequest(
            format,
            new TextSortOrder(1033, 0, sortVersion),
            NewDatabaseRequest.WesternCodePage,
            BitConverter.DoubleToUInt64Bits(ts.ToOADate()));
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(req);
        using var db = new WritableSqlFixture(fresh, exclusive: true);

        ActionOutcome c1 = ActionExecutor.Execute("CREATE TABLE TM (ID LONG CONSTRAINT PK_TM PRIMARY KEY, M MEMO)", db, options: 128);
        Assert.True(c1.Succeeded, $"CREATE TM ({expectedHandle}): {c1.Failure}");
        ActionOutcome c2 = ActionExecutor.Execute("CREATE INDEX IX_M ON TM (M)", db, options: 128);
        Assert.True(c2.Succeeded, $"CREATE IX_M ({expectedHandle}): {c2.Failure}");
        ActionOutcome c3 = ActionExecutor.Execute("CREATE TABLE TMU (ID LONG CONSTRAINT PK_TMU PRIMARY KEY, M MEMO)", db, options: 128);
        Assert.True(c3.Succeeded, $"CREATE TMU ({expectedHandle}): {c3.Failure}");
        ActionOutcome c4 = ActionExecutor.Execute("CREATE UNIQUE INDEX UX_M ON TMU (M)", db, options: 128);
        Assert.True(c4.Succeeded, $"CREATE UX_M ({expectedHandle}): {c4.Failure}");

        Assert.True(ActionExecutor.Execute("INSERT INTO TMU VALUES (1, String(260, 'a') & '1')", db, options: 128).Succeeded);
        ActionOutcome dup1 = ActionExecutor.Execute("INSERT INTO TMU VALUES (2, String(260, 'a') & '2')", db, options: 128);
        Assert.False(dup1.Succeeded);
        Assert.Equal(3022, dup1.Failure?.Number);
        if (insertShortRow)
        {
            Assert.True(ActionExecutor.Execute("INSERT INTO TMU VALUES (3, 'short')", db, options: 128).Succeeded);
            ActionOutcome dup2 = ActionExecutor.Execute("INSERT INTO TMU VALUES (4, 'SHORT')", db, options: 128);
            Assert.False(dup2.Succeeded);
            Assert.Equal(3022, dup2.Failure?.Number);
        }

        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (1, NULL)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (2, '')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (3, 'beta')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (4, 'Alpha')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (5, 'café')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (6, 'ßeta')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (7, 'sseta')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (8, String(255, 'x'))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (9, String(260, 'x') & 'A')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TM VALUES (10, String(260, 'x') & 'B')", db, options: 128).Succeeded);

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        NativeImageVerdict verdict = NativeImageComparison.Compare(snaps[expectedHandle], db.Image.Snapshot(), D);
        Assert.True(verdict.Findings.Count == 0, $"Indexed Memo setup structural findings ({expectedHandle}): {string.Join("; ", verdict.Findings)}");
    }

    [Fact]
    public void Gate4_unrecorded_neighbours_stay_refused_by_name()
    {
        Dictionary<string, byte[]> q109Snaps = ReadKeptSnapshots("r-q109-ready-gate", "vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb");
        using (var db = new WritableSqlFixture(q109Snaps["ha0"]))
        {
            // Finding 2: ForwardOnly mid-stream row >= 3 stays refused; UNION ALL row >= 3 & BOF stay refused.
            using (BoundSelect plan = Prepare(db, "SELECT ID, V FROM T ORDER BY ID"))
            using (SelectCursor cur = Open(plan, db, ResultKind.ForwardOnly))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(2, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.False(cur.TryRecordCount(out _, out string? fwdOpen, out _));
                Assert.Equal("NotModelled.QueryRecordCount.ForwardOnly", fwdOpen);
            }

            using (BoundSelect plan = Prepare(db, "SELECT ID, V FROM T UNION ALL SELECT ID, V FROM T"))
            using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
            {
                Assert.Equal(1, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.Equal(2, RecordCountOf(cur));
                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                Assert.False(cur.TryRecordCount(out _, out string? uOpen, out _));
                Assert.Equal("NotModelled.QueryRecordCount.UnionAll", uOpen);
                _ = cur.MoveFirst();
                _ = cur.MovePrevious();
                Assert.True(cur.Bof);
                Assert.False(cur.TryRecordCount(out _, out string? bofOpen, out _));
                Assert.Equal("NotModelled.QueryRecordCount.UnionAll", bofOpen);
            }

            // Finding 2: INNER JOIN 2-row BOF stays refused.
            using (BoundSelect plan = Prepare(db, "SELECT T.ID, T2.W FROM T INNER JOIN T2 ON T.ID = T2.FK"))
            using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
            {
                Assert.Equal(MoveOutcome.Moved, cur.MoveLast());
                Assert.Equal(2, RecordCountOf(cur));
                _ = cur.MoveFirst();
                _ = cur.MovePrevious();
                Assert.True(cur.Bof);
                Assert.False(cur.TryRecordCount(out _, out string? joinBofOpen, out _));
                Assert.Equal("NotModelled.QueryRecordCount.InnerJoinPartialMove", joinBofOpen);
            }
        }

        // Finding 3: French accented prefix ('cô*') and 1033/1 ANSI-92 ('ab%') stay refused as NotModelled.IndexedLike.
        Dictionary<string, byte[]> memoSnaps = ReadKeptSnapshots("r-q109-ready-gate", "sort-memo-indexing-and-collation-corners-accdb-mdb");
        using (var frDb = new WritableSqlFixture(memoSnaps["hfr"]))
        {
            Assert.Null(BoundSelect.Prepare("SELECT ID FROM T WHERE S LIKE 'cô*'", frDb, out SqlFailure? frFail));
            Assert.Equal("NotModelled.IndexedLike", frFail?.NotModelled);
        }
        using (var genDb = new WritableSqlFixture(memoSnaps["h256_2"]))
        {
            Assert.Null(BoundSelect.Prepare("SELECT ID FROM TA WHERE S ALIKE 'ab%'", genDb, out SqlFailure? alikeFail));
            Assert.Equal("NotModelled.IndexedLike", alikeFail?.NotModelled);
        }
    }
}
