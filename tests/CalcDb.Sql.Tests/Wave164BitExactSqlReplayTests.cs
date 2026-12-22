using System.Buffers.Binary;

using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 164 Track 1 end-to-end SQL replay of
/// <c>evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb</c> (<c>b4ce3ced09.a1</c>):
/// asserts ALL 84 <c>VT_R8</c> IEEE-754 bit patterns (<see cref="BitConverter.DoubleToUInt64Bits"/>) directly against
/// the sealed ACE 16 JSON record, plus <c>Round</c> on <c>DECIMAL(10,4)</c>/<c>Currency</c>/<c>Double</c> columns
/// returning <c>dbDouble</c> (Type 7), 2-arg <c>CDec(1.234, N)</c> returning <c>dbLong</c> 0 across non-null and null rows,
/// 2-arg <c>IIf(False, 1)</c>/<c>IIf(Null, 1)</c> returning <c>dbLong</c> <c>VT_NULL</c>, and <c>FindFirst</c> 3072/match behavior.
/// </summary>
public sealed unsafe class Wave164BitExactSqlReplayTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string R93RelPath =
        "evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb/" +
        "r-q93-ready-gate.expr-financial-math-bitexact-and-notmodelled-accdb.b4ce3ced09.a1.json";

    [Fact]
    public void All_84_r93_VT_R8_bit_patterns_and_Round_CDec_IIf_Find_match_ACE16_100_percent()
    {
        List<ulong> expectedAll84 = ReadAll84Doubles(R93RelPath);
        Assert.Equal(84, expectedAll84.Count);

        using var db = new WritableSqlFixture(EmptyAccdbSha);
        AssertOk(DdlExecutor.Execute("CREATE TABLE T1 (ID LONG CONSTRAINT PK_T1 PRIMARY KEY, N LONG, D DOUBLE, C CURRENCY, S TEXT(20))", db));
        AssertOk(ActionExecutor.Execute("INSERT INTO T1 (ID, N, D, C, S) VALUES (1, 1, 2.5, 2.5, 'alpha')", db));
        AssertOk(ActionExecutor.Execute("INSERT INTO T1 (ID, N, D, C, S) VALUES (2, 2, 3.5, 3.5, 'beta')", db));
        AssertOk(ActionExecutor.Execute("INSERT INTO T1 (ID, N, D, C, S) VALUES (3, 0, -2.5, -2.5, 'gamma')", db));
        AssertOk(ActionExecutor.Execute("INSERT INTO T1 (ID, N, D, C, S) VALUES (4, NULL, NULL, NULL, NULL)", db));

        AssertOk(DdlExecutor.Execute("CREATE TABLE TDEC (ID LONG PRIMARY KEY, X DECIMAL(10,4))", db, source: ActionErrorSource.Ado));
        AssertOk(ActionExecutor.Execute("INSERT INTO TDEC (ID, X) VALUES (1, 2.5)", db));
        AssertOk(ActionExecutor.Execute("INSERT INTO TDEC (ID, X) VALUES (2, 3.5)", db));
        AssertOk(ActionExecutor.Execute("INSERT INTO TDEC (ID, X) VALUES (3, 2.55)", db));
        AssertOk(ActionExecutor.Execute("INSERT INTO TDEC (ID, X) VALUES (4, -2.5)", db));

        var actualAll84 = new List<ulong>(84);

        // #01..#06: FV (6 columns)
        CollectSingleRowDoubles(db,
            "SELECT FV(0.05, 10, -100) AS fv1, FV(0.05, 10, -100, -1000, 0) AS fv2, FV(0.05, 10, -100, -1000, 1) AS fv3, " +
            "FV(0.05, 10, 100, 1000, 0) AS fv4, FV(0, 10, -100, -1000, 0) AS fv5, FV(0, 10, -100, -1000, 1) AS fv6 FROM T1 WHERE ID = 1",
            actualAll84);

        // #07..#12: PV (6 columns)
        CollectSingleRowDoubles(db,
            "SELECT PV(0.05, 10, -100) AS pv1, PV(0.05, 10, -100, -1000, 0) AS pv2, PV(0.05, 10, -100, -1000, 1) AS pv3, " +
            "PV(0.05, 10, 100, 1000, 0) AS pv4, PV(0, 10, -100, -1000, 0) AS pv5, PV(0, 10, -100, -1000, 1) AS pv6 FROM T1 WHERE ID = 1",
            actualAll84);

        // #13..#17: Pmt (5 columns)
        CollectSingleRowDoubles(db,
            "SELECT Pmt(0.05, 10, 1000) AS p1, Pmt(0.05, 10, 1000, -500, 0) AS p2, Pmt(0.05, 10, 1000, -500, 1) AS p3, " +
            "Pmt(0.05, 10, -1000, 0, 0) AS p4, Pmt(0, 10, 1000, 0, 0) AS p5 FROM T1 WHERE ID = 1",
            actualAll84);

        // #18..#22: IPmt (5 columns, including -0.0)
        CollectSingleRowDoubles(db,
            "SELECT IPmt(0.05, 1, 10, 1000) AS i1, IPmt(0.05, 5, 10, 1000, -200, 0) AS i2, IPmt(0.05, 1, 10, 1000, 0, 1) AS i3, " +
            "IPmt(0.05, 5, 10, 1000, -200, 1) AS i4, IPmt(0, 3, 10, 1000, 0, 0) AS i5 FROM T1 WHERE ID = 1",
            actualAll84);

        // #23..#27: PPmt (5 columns)
        CollectSingleRowDoubles(db,
            "SELECT PPmt(0.05, 1, 10, 1000) AS pp1, PPmt(0.05, 5, 10, 1000, -200, 0) AS pp2, PPmt(0.05, 1, 10, 1000, 0, 1) AS pp3, " +
            "PPmt(0.05, 5, 10, 1000, -200, 1) AS pp4, PPmt(0, 3, 10, 1000, 0, 0) AS pp5 FROM T1 WHERE ID = 1",
            actualAll84);

        // #28..#31: NPer (4 columns)
        CollectSingleRowDoubles(db,
            "SELECT NPer(0.05, -100, 1000) AS n1, NPer(0.05, -100, 1000, 200, 0) AS n2, NPer(0.05, -100, 1000, 200, 1) AS n3, " +
            "NPer(0, -100, 1000, 0, 0) AS n4 FROM T1 WHERE ID = 1",
            actualAll84);

        // #32..#35: Rate (4 columns)
        CollectSingleRowDoubles(db,
            "SELECT Rate(10, -150, 1000) AS r1, Rate(10, -150, 1000, 0, 0, 0.1) AS r2, Rate(10, -150, 1000, 0, 1, 0.1) AS r3, " +
            "Rate(10, -150, 1000, -200, 0) AS r5 FROM T1 WHERE ID = 1",
            actualAll84);

        // #36..#43: DDB, SLN, SYD (8 columns)
        CollectSingleRowDoubles(db,
            "SELECT DDB(1000, 100, 5, 1) AS d1, DDB(1000, 100, 5, 5) AS d2, DDB(1000, 100, 5, 2, 1.5) AS d3, " +
            "SLN(1000, 100, 5) AS s1, SLN(1000, 1000, 5) AS s2, " +
            "SYD(1000, 100, 5, 1) AS y1, SYD(1000, 100, 5, 3) AS y2, SYD(1000, 100, 5, 5) AS y3 FROM T1 WHERE ID = 1",
            actualAll84);

        // #44: FV(..., type=2)
        CollectSingleRowDoubles(db, "SELECT FV(0.05, 10, -100, 0, 2) AS x FROM T1 WHERE ID = 1", actualAll84);

        // #45: DDB(-1000, 100, 5, 1) -> 0.0
        CollectSingleRowDoubles(db, "SELECT DDB(-1000, 100, 5, 1) AS x FROM T1 WHERE ID = 1", actualAll84);

        // #46..#58: Sqr, Exp, Log, Sin, Cos, Tan, Atn (13 columns)
        CollectSingleRowDoubles(db,
            "SELECT Sqr(2) AS m_sqr2, Exp(1) AS m_exp1, Exp(-0.5) AS m_expm05, Log(2) AS m_log2, Log(10) AS m_log10, " +
            "Sin(1) AS m_sin1, Sin(1.5707963267948966) AS m_sinpi2, Sin(100) AS m_sin100, " +
            "Cos(1) AS m_cos1, Cos(1.5707963267948966) AS m_cospi2, Tan(0.7853981633974483) AS m_tanpi4, " +
            "Atn(1) AS m_atn1, Atn(2) AS m_atn2 FROM T1 WHERE ID = 1",
            actualAll84);

        // #59..#70: Round on literals, CDbl, CCur (12 columns, all dbDouble = 7)
        CollectSingleRowDoubles(db,
            "SELECT Round(2.5) AS rl1, Round(3.5) AS rl2, Round(2.55, 1) AS rl3, Round(-2.5) AS rl4, " +
            "Round(CDbl(2.5)) AS rd1, Round(CDbl(3.5)) AS rd2, Round(CDbl(2.55), 1) AS rd3, Round(CDbl(-2.5)) AS rd4, " +
            "Round(CCur(2.5)) AS rc1, Round(CCur(3.5)) AS rc2, Round(CCur(2.55), 1) AS rc3, Round(CCur(-2.5)) AS rc4 FROM T1 WHERE ID = 1",
            actualAll84);

        // #71..#76: Round(D), Round(C) across T1 rows 1..4 (row 4 is NULL)
        using (BoundSelect plan = Prepare(db, "SELECT ID, Round(D) AS rd, Round(C) AS rc FROM T1 ORDER BY ID"))
        using (SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(7, plan.Columns[1].FieldType);
            Assert.Equal(7, plan.Columns[2].FieldType);
            int rowIndex = 0;
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            do
            {
                rowIndex++;
                Assert.True(cur.Read(1, out NativeVariant rd, out _));
                Assert.True(cur.Read(2, out NativeVariant rc, out _));
                if (rowIndex <= 3)
                {
                    Assert.Equal((ushort)VarType.R8, rd.Vt);
                    Assert.Equal((ushort)VarType.R8, rc.Vt);
                    actualAll84.Add(BitConverter.DoubleToUInt64Bits(rd.Double));
                    actualAll84.Add(BitConverter.DoubleToUInt64Bits(rc.Double));
                }
                else
                {
                    Assert.Equal((ushort)VarType.Null, rd.Vt);
                    Assert.Equal((ushort)VarType.Null, rc.Vt);
                }
            }
            while (cur.MoveNext() == MoveOutcome.Moved);
            Assert.Equal(4, rowIndex);
        }

        // #77..#84: Round(X), Round(X, 1) across TDEC DECIMAL(10,4) rows 1..4 (all dbDouble = 7)
        using (BoundSelect plan = Prepare(db, "SELECT ID, Round(X) AS r0, Round(X, 1) AS r1 FROM TDEC ORDER BY ID"))
        using (SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(4, plan.Columns[0].FieldType);
            Assert.Equal(7, plan.Columns[1].FieldType);
            Assert.Equal(7, plan.Columns[2].FieldType);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            int rows = 0;
            do
            {
                rows++;
                Assert.True(cur.Read(1, out NativeVariant r0, out _));
                Assert.True(cur.Read(2, out NativeVariant r1, out _));
                Assert.Equal((ushort)VarType.R8, r0.Vt);
                Assert.Equal((ushort)VarType.R8, r1.Vt);
                actualAll84.Add(BitConverter.DoubleToUInt64Bits(r0.Double));
                actualAll84.Add(BitConverter.DoubleToUInt64Bits(r1.Double));
            }
            while (cur.MoveNext() == MoveOutcome.Moved);
            Assert.Equal(4, rows);
        }

        Assert.Equal(84, actualAll84.Count);
        var diffs = new List<string>();
        for (int i = 0; i < 84; i++)
        {
            if (expectedAll84[i] != actualAll84[i])
            {
                long ulp = (long)actualAll84[i] - (long)expectedAll84[i];
                diffs.Add($"#{i + 1:D2}: ACE=0x{expectedAll84[i]:X16} ({BitConverter.UInt64BitsToDouble(expectedAll84[i]):R}) vs CalcDb=0x{actualAll84[i]:X16} ({BitConverter.UInt64BitsToDouble(actualAll84[i]):R}) ulp={ulp}");
            }
        }
        Assert.True(diffs.Count == 0, $"{diffs.Count}/84 mismatches:\n" + string.Join('\n', diffs));

        // CDec(1.234, N) non-literal 2nd arg (including row 4 N = NULL) -> dbLong (Type 4) VT_I4 0 (r-q93 calls 166..170)
        using (BoundSelect plan = Prepare(db, "SELECT ID, CDec(1.234, N) AS dyn2 FROM T1 ORDER BY ID"))
        using (SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(4, plan.Columns[1].FieldType);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            int rows = 0;
            do
            {
                rows++;
                Assert.True(cur.Read(1, out NativeVariant dyn2, out _));
                Assert.Equal((ushort)VarType.I4, dyn2.Vt);
                Assert.Equal(0L, dyn2.Int64);
            }
            while (cur.MoveNext() == MoveOutcome.Moved);
            Assert.Equal(4, rows);
        }

        // 2-arg IIf(False, 1), IIf(Null, 1), IIf(True, 1) -> dbLong (Type 4), VT_NULL / VT_NULL / VT_I4 1 (r-q93 calls 173..175)
        using (BoundSelect plan = Prepare(db, "SELECT IIf(False, 1) AS f2, IIf(Null, 1) AS n2, IIf(True, 1) AS t2 FROM T1 WHERE ID = 1"))
        using (SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail))
        {
            Assert.Null(fail);
            Assert.Equal(4, plan.Columns[0].FieldType);
            Assert.Equal(4, plan.Columns[1].FieldType);
            Assert.Equal(4, plan.Columns[2].FieldType);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant f2, out _));
            Assert.True(cur.Read(1, out NativeVariant n2, out _));
            Assert.True(cur.Read(2, out NativeVariant t2, out _));
            Assert.Equal((ushort)VarType.Null, f2.Vt);
            Assert.Equal((ushort)VarType.Null, n2.Vt);
            Assert.Equal((ushort)VarType.I4, t2.Vt);
            Assert.Equal(1L, t2.Int64);
        }

        // 1-arg CDec(2.5) and Round(CDec(2.5)) -> ACE 3075 (r-q93 calls 135, 139)
        foreach (string badSql in new[] { "SELECT CDec(2.5) AS c1 FROM T1 WHERE ID = 1", "SELECT Round(CDec(2.5)) AS rx1 FROM T1 WHERE ID = 1" })
        {
            using BoundSelect? bad = BoundSelect.Prepare(badSql, db, out SqlFailure? badFail);
            Assert.Null(bad);
            Assert.NotNull(badFail);
            Assert.False(badFail!.IsNotModelled, badFail.ToString());
            Assert.Equal(3075, badFail.Number);
        }

        // FindFirst criteria on T1 (r-q93 calls 144..157)
        TableDefinition? t1Def = db.Table("T1");
        Assert.NotNull(t1Def);
        var findCtx = new ExpressionContext(1033, TextCompareMode.Database, DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)), ExpressionUse.Find);
        foreach (string unknownFind in new[]
        {
            "ColumnHistory('T1', 'S', 'ID=1') = 'x'",
            "COALESCE(N, 1) = 1",
            "SQRT(N) = 1",
            "IRR(N) = 0",
            "NPV(0.1, N) = 0",
            "MIRR(N, 0.1, 0.1) = 0",
        })
        {
            using FindCriteria? crit = FindCriteria.Bind(unknownFind, new ExpressionSchema(t1Def!), findCtx, out ExpressionFailure? fFail);
            Assert.Null(crit);
            Assert.NotNull(fFail);
            Assert.False(fFail!.IsNotModelled, fFail.ToString());
            Assert.Equal(3072, fFail.Number);
            Assert.Equal(ExpressionMessages.UnknownFunction, fFail.Message);
        }
        using (TableCursor? cur = db.OpenCursor(t1Def!, out string? curErr))
        {
            Assert.Null(curErr);
            Assert.NotNull(cur);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.Equal(RowTest.NoMatch, FindFirstMatches(cur, t1Def!, findCtx, "CDec(1.234, 2) = 1.23"));
            Assert.Equal(RowTest.Match, FindFirstMatches(cur, t1Def!, findCtx, "CDec(1.234, 2) = 0"));
            Assert.Equal(RowTest.NoMatch, FindFirstMatches(cur, t1Def!, findCtx, "IIf(False, 1) = 1"));
            Assert.Equal(RowTest.NoMatch, FindFirstMatches(cur, t1Def!, findCtx, "IIf(Null, 1) = 1"));
        }
    }

    private static RowTest FindFirstMatches(IRecordCursor cur, TableDefinition def, ExpressionContext findCtx, string criteria)
    {
        using FindCriteria? fc = FindCriteria.Bind(criteria, new ExpressionSchema(def), findCtx, out ExpressionFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(fc);
        return fc!.Test(cur);
    }

    private static void CollectSingleRowDoubles(ISqlDatabase db, string sql, List<ulong> sink)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(cur);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        for (int i = 0; i < plan.Columns.Count; i++)
        {
            Assert.Equal(7, plan.Columns[i].FieldType);
            Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            Assert.Equal((ushort)VarType.R8, v.Vt);
            sink.Add(BitConverter.DoubleToUInt64Bits(v.Double));
        }
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(bound);
        return bound!;
    }

    private static void AssertOk(ActionOutcome outcome) => Assert.True(outcome.Succeeded, outcome.Failure?.ToString());

    private static List<ulong> ReadAll84Doubles(string relPath)
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), relPath));
        var bitsList = new List<ulong>(84);
        foreach (CaptureEvent ev in record.Capture!.Events)
        {
            if (ev is InvokeEvent inv && inv.Result is { Vt: 5, Bits: { } hex })
            {
                bitsList.Add(BinaryPrimitives.ReadUInt64LittleEndian(Convert.FromHexString(hex)));
            }
        }
        return bitsList;
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "evidence")))
            {
                return dir.FullName;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing evidence/.");
    }
}
