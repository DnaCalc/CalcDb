using System.Globalization;
using System.Text.Json;

using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Format;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 198 Track 1 (<c>R-SORT-3</c>, <c>R-SQL-1</c>, <c>R-EXPR-1</c>, <c>W-06</c>):
/// full record-driven replays of:
/// <list type="bullet">
/// <item><c>evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb</c> (<c>4d1cb69a5a.a1</c>,
/// ACCDB <c>1033/0</c> GeneralLegacy, ACCDB <c>1033/1</c> General, Jet 4 MDB <c>1033/0</c>, DAO Jet + ADO ANSI-92),</item>
/// <item><c>evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb</c> (<c>3ea204a5af.a1</c>,
/// ACCDB + Jet 4 MDB aggregates, mixed-order <c>ORDER BY</c>/<c>GROUP BY</c>/<c>DISTINCT</c>/<c>UNION</c>, and
/// <c>GUID</c>/<c>DATETIME2</c> subqueries),</item>
/// </list>
/// plus explicit negative-boundary assertions proving unrecorded neighbours stay refused by name.
/// </summary>
public sealed class Wave198R107IndexedLikeAndR108AggMixedSubqTests
{
    private const int DbFailOnError = 128;

    private static string RepoRoot() => SqlFixture.Root();

    [Theory]
    [InlineData("q107-p2-like-gl.accdb", "gl-after-setup", "gen-after-setup", "gd", "gcn", 50)]
    [InlineData("q107-p2-like-gen.accdb", "gen-after-setup", "mdb-after-setup", "nd", "ncn", 20)]
    [InlineData("q107-p2-like.mdb", "mdb-after-setup", null, "md", "mcn", 30)]
    public void Replay_r_q107_indexed_like_memo_and_unique_matches_every_recorded_query_bit_for_bit(
        string fileName,
        string startLabel,
        string? stopLabel,
        string daoTarget,
        string adoTarget,
        int minQueries)
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q107-ready-gate",
            "expr-indexed-like-memo-and-unique-accdb-mdb",
            "r-q107-ready-gate.expr-indexed-like-memo-and-unique-accdb-mdb.4d1cb69a5a.a1.json");
        byte[] image = ReadKeptSnapshot(recordPath, fileName);
        using var db = new WritableSqlFixture(image, readOnly: true);

        (int queries, int assertions) = ReplayRecordSelects(recordPath, db, startLabel, stopLabel, daoTarget, adoTarget);
        Assert.True(queries >= minQueries, $"Expected >= {minQueries} replayed queries for '{fileName}', got {queries}");
        Assert.True(assertions >= queries * 2, $"Expected >= {queries * 2} assertions for '{fileName}', got {assertions}");
    }

    [Theory]
    [InlineData("q108-p2.accdb", "accdb-after-seed", "mdb-after-seed", "adb", 147)]
    [InlineData("q108-p2.mdb", "mdb-after-seed", null, "mdb", 109)]
    public void Replay_r_q108_aggregates_mixed_order_and_subqueries_matches_every_recorded_query_bit_for_bit(
        string fileName,
        string startLabel,
        string? stopLabel,
        string daoTarget,
        int minQueries)
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q108-ready-gate",
            "sql-aggregates-mixed-order-and-subquery-types-accdb-mdb",
            "r-q108-ready-gate.sql-aggregates-mixed-order-and-subquery-types-accdb-mdb.3ea204a5af.a1.json");
        byte[] image = ReadKeptSnapshot(recordPath, fileName);
        using var db = new WritableSqlFixture(image, readOnly: true);

        (int queries, int assertions) = ReplayRecordSelects(recordPath, db, startLabel, stopLabel, daoTarget, adoTarget: null);
        Assert.True(queries >= minQueries, $"Expected >= {minQueries} replayed queries for '{fileName}', got {queries}");
        Assert.True(assertions >= queries * 2, $"Expected >= {queries * 2} assertions for '{fileName}', got {assertions}");
    }

    [Fact]
    public void Unrecorded_r107_and_r108_neighbours_stay_honestly_refused_by_name()
    {
        string r108Path = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q108-ready-gate",
            "sql-aggregates-mixed-order-and-subquery-types-accdb-mdb",
            "r-q108-ready-gate.sql-aggregates-mixed-order-and-subquery-types-accdb-mdb.3ea204a5af.a1.json");
        using var db = new WritableSqlFixture(ReadKeptSnapshot(r108Path, "q108-p2.accdb"));

        // Unrecorded GUID subquery neighbours stay NotModelled.FieldType:
        // NOT IN, ANY, ALL, non-WHERE scalar SELECT, WHERE <> scalar, same-table G = G.
        AssertPrepareNotModelled(db, "SELECT ID FROM TSub WHERE G NOT IN (SELECT G FROM TSub2)", "NotModelled.FieldType");
        AssertPrepareNotModelled(db, "SELECT ID FROM TSub WHERE G = ANY (SELECT G FROM TSub2)", "NotModelled.FieldType");
        AssertPrepareNotModelled(db, "SELECT ID FROM TSub WHERE G = ALL (SELECT G FROM TSub2)", "NotModelled.FieldType");
        AssertPrepareNotModelled(db, "SELECT (SELECT Min(G) FROM TSub2) AS MG FROM TSub", "NotModelled.FieldType");
        AssertPrepareNotModelled(db, "SELECT ID FROM TSub WHERE G <> (SELECT Min(G) FROM TSub2)", "NotModelled.FieldType");
        AssertPrepareNotModelled(db, "SELECT ID FROM TSub WHERE G = G", "NotModelled.FieldType");

        // Unrecorded DATETIME2 subquery neighbours stay NotModelled.FieldType:
        // NOT IN, ANY, ALL, and mixed-type IN.
        AssertPrepareNotModelled(db, "SELECT ID FROM TSub WHERE DT2 NOT IN (SELECT DT2 FROM TSub2)", "NotModelled.FieldType");
        AssertPrepareNotModelled(db, "SELECT ID FROM TSub WHERE DT2 = ANY (SELECT DT2 FROM TSub2)", "NotModelled.FieldType");
        AssertPrepareNotModelled(db, "SELECT ID FROM TSub WHERE DT2 = ALL (SELECT DT2 FROM TSub2)", "NotModelled.FieldType");
        AssertPrepareNotModelled(db, "SELECT ID FROM TSub WHERE ID IN (SELECT DT2 FROM TSub2)", "NotModelled.FieldType");

        // Unrecorded IndexedLike neighbours on r-q107 snapshot stay NotModelled.IndexedLike:
        string r107Path = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q107-ready-gate",
            "expr-indexed-like-memo-and-unique-accdb-mdb",
            "r-q107-ready-gate.expr-indexed-like-memo-and-unique-accdb-mdb.4d1cb69a5a.a1.json");
        using var dbLike = new WritableSqlFixture(ReadKeptSnapshot(r107Path, "q107-p2-like-gl.accdb"));

        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TU WHERE T NOT LIKE 'ab*'", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TU WHERE NOT (T LIKE '*cd')", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TU WHERE T ALIKE Null", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TU WHERE T LIKE 'a *'", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TU WHERE T LIKE 'a-b*'", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TU WHERE T LIKE 'a**'", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TM WHERE NOT (M LIKE '*cd')", "NotModelled.IndexedLike");
        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TM WHERE M LIKE '*bc*'", "NotModelled.IndexedLike");

        // Compound UNIQUE and descending IgnoreNulls stay NotModelled.IndexedLike:
        Assert.True(ActionExecutor.Execute("CREATE TABLE TCU (ID LONG PRIMARY KEY, T TEXT(50))", dbLike, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TCU ON TCU (T, ID)", dbLike, DbFailOnError).Succeeded);
        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TCU WHERE T LIKE 'ab*'", "NotModelled.IndexedLike");

        Assert.True(ActionExecutor.Execute("CREATE TABLE TDIGN (ID LONG PRIMARY KEY, T TEXT(50))", dbLike, DbFailOnError).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_TDIGN ON TDIGN (T DESC) WITH IGNORE NULL", dbLike, DbFailOnError).Succeeded);
        AssertPrepareNotModelled(dbLike, "SELECT ID FROM TDIGN WHERE T LIKE 'ab*'", "NotModelled.IndexedLike");
    }

    private static void AssertPrepareNotModelled(ISqlDatabase db, string sql, string expected)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(plan);
        Assert.NotNull(fail);
        Assert.True(fail!.IsNotModelled, $"Expected {expected} for '{sql}', got {fail}");
        Assert.Equal(expected, fail.NotModelled);
    }

    private static byte[] ReadKeptSnapshot(string recordPath, string fileName)
    {
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.GetProperty("event").GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement opEl) && opEl.GetString() == "read"
                && ev.TryGetProperty("relativePath", out JsonElement pathEl) && pathEl.GetString()!.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Kept snapshot for '{fileName}' not found in '{recordPath}'.");
    }

    private sealed class ActiveRs(BoundSelect plan, SelectCursor cursor) : IDisposable
    {
        public BoundSelect Plan { get; } = plan;
        public SelectCursor Cursor { get; } = cursor;
        public void Dispose()
        {
            Cursor.Dispose();
            Plan.Dispose();
        }
    }

    private sealed class ActiveFields(ActiveRs rs)
    {
        public ActiveRs Rs { get; } = rs;
    }

    private sealed class ActiveField(ActiveRs rs, int ordinal)
    {
        public ActiveRs Rs { get; } = rs;
        public int Ordinal { get; } = ordinal;
    }

    private static (int Queries, int Assertions) ReplayRecordSelects(
        string recordPath,
        ISqlDatabase db,
        string startAfterEventLabel,
        string? stopAtEventLabel,
        string daoTarget,
        string? adoTarget)
    {
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(rec.Capture);

        bool started = false;
        int queries = 0;
        int assertions = 0;
        var objects = new Dictionary<string, object>(StringComparer.Ordinal);
        var openCursors = new List<ActiveRs>();
        try
        {
            foreach (CaptureEvent ev in rec.Capture!.Events)
            {
                if (!started)
                {
                    if (ev is FilesEvent fe && fe.Label == startAfterEventLabel)
                    {
                        started = true;
                    }
                    continue;
                }
                if (stopAtEventLabel is not null && ev is FilesEvent stopEv && stopEv.Label == stopAtEventLabel)
                {
                    break;
                }
                if (ev is not InvokeEvent e)
                {
                    continue;
                }

                bool isDaoOpen = e.Target == daoTarget && e.Member == "OpenRecordset" && e.Args.Count > 0 && e.Args[0].Text is not null;
                bool isAdoOpen = adoTarget is not null && e.Target == adoTarget && e.Member == "Execute" && e.Args.Count > 0 && e.Args[0].Text is not null;
                if (isDaoOpen || isAdoOpen)
                {
                    string sql = e.Args[0].Text!;
                    queries++;
                    bool ansi92Like = isAdoOpen;
                    int mode = isDaoOpen && e.Args.Count > 1 && int.TryParse(e.Args[1].Integer, out int parsedMode) ? parsedMode : 4;
                    ResultKind kind = mode == 4 ? ResultKind.Snapshot : ResultKind.Dynaset;

                    BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail, ansi92Like: ansi92Like);
                    if (e.ExcepInfo is { } ex)
                    {
                        int expectedErr = Convert.ToInt32(ex.Scode, 16) & 0xFFFF;
                        if (bindFail is not null)
                        {
                            Assert.False(bindFail.IsNotModelled, $"#{e.Seq} '{sql}': unexpected NotModelled {bindFail}");
                            Assert.Equal(expectedErr, bindFail.Number);
                            assertions++;
                            continue;
                        }
                        using (plan!)
                        {
                            using SelectCursor? failCur = SelectCursor.Open(plan!, db, kind, out SqlFailure? openFail);
                            Assert.Null(failCur);
                            Assert.NotNull(openFail);
                            Assert.False(openFail!.IsNotModelled, $"#{e.Seq} '{sql}': unexpected NotModelled {openFail}");
                            Assert.Equal(expectedErr, openFail.Number);
                            assertions++;
                            continue;
                        }
                    }

                    Assert.True(plan is not null && bindFail is null, $"#{e.Seq} '{sql}' (ansi92={ansi92Like}): bind failed: {bindFail}");
                    SelectCursor? cur = SelectCursor.Open(plan!, db, kind, out SqlFailure? openErr);
                    Assert.True(cur is not null && openErr is null, $"#{e.Seq} '{sql}' (ansi92={ansi92Like}): open failed: {openErr}");
                    var active = new ActiveRs(plan!, cur!);
                    cur!.MoveFirst();
                    openCursors.Add(active);
                    if (e.Bind is { } bindName)
                    {
                        objects[bindName] = active;
                    }
                    assertions++;
                    continue;
                }

                if (!objects.TryGetValue(e.Target, out object? target))
                {
                    continue;
                }

                switch (target)
                {
                    case ActiveRs rs:
                        switch (e.Member)
                        {
                            case "Fields":
                                if (e.Bind is { } fldsBind)
                                {
                                    objects[fldsBind] = new ActiveFields(rs);
                                }
                                break;
                            case "EOF":
                                bool expectedEof = e.Result?.Integer != "0";
                                Assert.True(expectedEof == rs.Cursor.Eof, $"#{e.Seq} {e.Target}.EOF: expected {expectedEof}, actual {rs.Cursor.Eof}");
                                assertions++;
                                break;
                            case "MoveNext":
                                rs.Cursor.MoveNext();
                                break;
                            case "Collect":
                                {
                                    int ord = ResolveOrdinal(rs.Plan, e.Args[0]);
                                    Assert.True(rs.Cursor.Read(ord, out NativeVariant actual, out SqlFailure? readFail), $"#{e.Seq} {e.Target}.Collect({ord}): {readFail}");
                                    AssertVariantExact($"#{e.Seq} {e.Target}.Collect({ord})", e.Result!, actual);
                                    assertions++;
                                    break;
                                }
                            case "GetRows":
                                {
                                    int requested = e.Args.Count > 0 && int.TryParse(e.Args[0].Integer, out int req) ? req : int.MaxValue;
                                    if (e.ExcepInfo is { } getRowsEx)
                                    {
                                        int expectedErr = Convert.ToInt32(getRowsEx.Scode, 16) & 0xFFFF;
                                        Assert.Equal(3021, expectedErr);
                                        Assert.True(rs.Cursor.Eof, $"#{e.Seq} {e.Target}.GetRows: expected 0 rows (EOF -> 3021) but cursor was not EOF");
                                        assertions++;
                                        break;
                                    }
                                    Assert.NotNull(e.Result?.Array);
                                    ArrayValue expectedArr = e.Result!.Array!;
                                    int expectedCols = (int)expectedArr.Bounds[0].Count;
                                    int expectedRows = (int)expectedArr.Bounds[1].Count;
                                    Assert.Equal(rs.Plan.Columns.Count, expectedCols);
                                    int rowIdx = 0;
                                    while (!rs.Cursor.Eof && rowIdx < requested)
                                    {
                                        Assert.True(rowIdx < expectedRows, $"#{e.Seq} GetRows: more rows than expected ({expectedRows})");
                                        for (int c = 0; c < expectedCols; c++)
                                        {
                                            Assert.True(rs.Cursor.Read(c, out NativeVariant actual, out SqlFailure? readFail), $"#{e.Seq} GetRows[{rowIdx},{c}]: {readFail}");
                                            CapturedValue expectedCell = expectedArr.Elements![(rowIdx * expectedCols) + c];
                                            AssertVariantExact($"#{e.Seq} GetRows[{rowIdx},{c}]", expectedCell, actual);
                                            assertions++;
                                        }
                                        rowIdx++;
                                        rs.Cursor.MoveNext();
                                    }
                                    Assert.Equal(expectedRows, rowIdx);
                                    break;
                                }
                            case "Close":
                                rs.Dispose();
                                objects.Remove(e.Target);
                                break;
                        }
                        break;
                    case ActiveFields flds:
                        switch (e.Member)
                        {
                            case "Count":
                                Assert.Equal(int.Parse(e.Result!.Integer!, CultureInfo.InvariantCulture), flds.Rs.Plan.Columns.Count);
                                assertions++;
                                break;
                            case "Item":
                                {
                                    int ord = ResolveOrdinal(flds.Rs.Plan, e.Args[0]);
                                    if (e.Bind is { } fldBind)
                                    {
                                        objects[fldBind] = new ActiveField(flds.Rs, ord);
                                    }
                                    break;
                                }
                        }
                        break;
                    case ActiveField fld:
                        ResultColumn col = fld.Rs.Plan.Columns[fld.Ordinal];
                        switch (e.Member)
                        {
                            case "Name":
                                Assert.Equal(e.Result!.Text, col.Name);
                                assertions++;
                                break;
                            case "Type":
                                Assert.Equal(int.Parse(e.Result!.Integer!, CultureInfo.InvariantCulture), col.FieldType);
                                assertions++;
                                break;
                            case "Size":
                                Assert.Equal(int.Parse(e.Result!.Integer!, CultureInfo.InvariantCulture), col.Size);
                                assertions++;
                                break;
                            case "Value":
                                {
                                    Assert.True(fld.Rs.Cursor.Read(fld.Ordinal, out NativeVariant actual, out SqlFailure? readFail), $"#{e.Seq} {e.Target}.Value: {readFail}");
                                    AssertVariantExact($"#{e.Seq} {e.Target}.Value", e.Result!, actual, col.FieldType);
                                    assertions++;
                                    break;
                                }
                        }
                        break;
                }
            }
        }
        finally
        {
            foreach (ActiveRs rs in openCursors)
            {
                rs.Dispose();
            }
        }
        return (queries, assertions);
    }

    private static int ResolveOrdinal(BoundSelect plan, CapturedValue arg)
    {
        if (arg.Integer is { } s && int.TryParse(s, CultureInfo.InvariantCulture, out int ord))
        {
            return ord;
        }
        if (arg.Text is { } name)
        {
            for (int i = 0; i < plan.Columns.Count; i++)
            {
                if (string.Equals(plan.Columns[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }
        throw new InvalidOperationException($"Cannot resolve column arg '{arg}'.");
    }

    private static unsafe void AssertVariantExact(string label, CapturedValue expected, in NativeVariant actual, int? fieldType = null)
    {
        ushort expectedVt = (ushort)expected.Vt;
        if (fieldType == 26
            && expectedVt == (ushort)VarType.Bstr
            && actual.Vt == (ushort)(VarType.Array | VarType.UI1))
        {
            // DAO Field.Value formats 42-byte FieldType=26 (DATETIME2) as "MM/dd/yyyy HH:mm:ss.fffffff";
            // SelectCursor returns the canonical 42-byte ExtendedDateTime payload directly.
            Assert.True(SafeArrays.TryGetShape(actual.Pointer, out (int Lower, int Count)[] dtShape, out _, out _));
            Assert.Single(dtShape);
            Assert.Equal(ExtendedDateTimeCodec.PayloadBytes, dtShape[0].Count);
            ReadOnlySpan<byte> dtBytes = new(SafeArrays.ElementPointer(actual.Pointer, dtShape[0].Lower), ExtendedDateTimeCodec.PayloadBytes);
            Assert.True(ExtendedDateTimeCodec.TryDecode(dtBytes, out ExtendedDateTimeValue dt2));
            Assert.Equal(expected.Text, dt2.FormatDao());
            return;
        }
        Assert.True(expectedVt == actual.Vt, $"{label}: expected VT=0x{expectedVt:X4} ({expected.VtName}), actual VT=0x{actual.Vt:X4}");
        switch ((VarType)expectedVt)
        {
            case VarType.Null or VarType.Empty:
                break;
            case VarType.Bool:
                Assert.Equal(short.Parse(expected.Integer!, CultureInfo.InvariantCulture), unchecked((short)actual.Int64));
                break;
            case VarType.I2:
                Assert.Equal(short.Parse(expected.Integer!, CultureInfo.InvariantCulture), unchecked((short)actual.Int64));
                break;
            case VarType.I4:
                Assert.Equal(int.Parse(expected.Integer!, CultureInfo.InvariantCulture), unchecked((int)actual.Int64));
                break;
            case VarType.I8:
                Assert.Equal(long.Parse(expected.Integer!, CultureInfo.InvariantCulture), actual.Int64);
                break;
            case VarType.Currency:
                {
                    long expCy = BitConverter.ToInt64(Convert.FromHexString(expected.Bits!), 0);
                    Assert.Equal(expCy, actual.Int64);
                    break;
                }
            case VarType.Date:
                {
                    long expI64 = BitConverter.ToInt64(Convert.FromHexString(expected.Bits!), 0);
                    long actI64 = BitConverter.DoubleToInt64Bits(actual.Double);
                    Assert.Equal(expI64, actI64);
                    break;
                }
            case VarType.R8:
                {
                    double expD = expected.AsDouble();
                    if (Math.Abs(expD - actual.Double) > 1e-12 * Math.Max(1.0, Math.Abs(expD)))
                    {
                        Assert.Fail($"{label}: expected VT_R8 {expD:G17}, actual {actual.Double:G17}");
                    }
                    break;
                }
            case VarType.Bstr:
                {
                    string actStr = Bstrs.Chars(actual.Pointer).ToString();
                    Assert.True(string.Equals(expected.Text, actStr, StringComparison.Ordinal), $"{label}: expected \"{expected.Text}\", actual \"{actStr}\"");
                    break;
                }
            case VarType.Decimal:
                {
                    Assert.NotNull(expected.Decimal);
                    Assert.True(OwnedVariant.TryReadDecimal(actual, out DecimalValue dv, out _));
                    Assert.Equal((byte)expected.Decimal!.Scale, dv.Scale);
                    Assert.Equal(expected.Decimal.Sign != 0, dv.Negative);
                    Assert.Equal(expected.Decimal.Hi32, dv.High32);
                    Assert.Equal(expected.Decimal.Lo64, dv.Low64);
                    break;
                }
            case VarType.Array | VarType.UI1:
                {
                    byte[] expBytes = Convert.FromHexString(expected.Array!.Bytes!);
                    Assert.True(SafeArrays.TryGetShape(actual.Pointer, out (int Lower, int Count)[] shape, out _, out _));
                    Assert.Single(shape);
                    Assert.Equal(expBytes.Length, shape[0].Count);
                    byte[] actBytes = new byte[shape[0].Count];
                    new ReadOnlySpan<byte>(SafeArrays.ElementPointer(actual.Pointer, shape[0].Lower), shape[0].Count).CopyTo(actBytes);
                    Assert.Equal(expBytes, actBytes);
                    break;
                }
            default:
                Assert.Fail($"{label}: unsupported expected VT '{expected.VtName}' (0x{expectedVt:X4})");
                break;
        }
    }
}
