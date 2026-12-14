using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 83 Track 1 SQL replay and wire parameter tests (W-06/W-07/R-EXPR-1/R-WIRE-1):
/// replays the frozen <c>r-expr-1-main2.accdb</c> fixture against sealed records for
/// <c>pat-01-wildcard-modes</c>, <c>pat-02-bracket-classes</c>, <c>pat-04-05-structural-diagnostics</c>,
/// <c>pat-10-13-character-boundaries</c>, <c>pat-15-strcomp-selector</c>, <c>d-predicate-consumers</c>,
/// <c>inv-date-and-info</c>, <c>inv-number-conversion-financial</c>, and <c>b-integer-conversion</c>,
/// plus <c>SqlParameters.Adapt</c> / <c>SelectCursor</c> / <c>ActionExecutor</c> replay for
/// <c>r-wire/param-select-binary</c>, <c>r-wire/param-select-money-date-bool-decimal</c>, and <c>r-wire/create-param</c>.
/// </summary>
public sealed unsafe class Wave83SqlWireAndExprTests
{
    private const string ExprMain2Sha = "7ed546fef3762795c4ed1383d2003850dce1c42fee8be0e38d8072a0e7158df0";
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    [Fact]
    public void Replay_pat_01_pat_02_pat_04_05_pat_10_13_pat_15_on_r_expr_1_main2()
    {
        using var db = new WritableSqlFixture(ExprMain2Sha);

        // r-expr-1/pat-01-wildcard-modes (8a80744779.a1 #7, #11): DAO LIKE vs ALIKE on Pat WHERE G='p01'.
        Assert.Equal([-1, -1, -1, -1, -1, -1, -1], ReadInt16Col(db, "SELECT Id, S LIKE 'Q*' AS m0 FROM Pat WHERE G = 'p01' ORDER BY Id", 1));
        Assert.Equal([0, -1, 0, 0, 0, 0, 0], ReadInt16Col(db, "SELECT Id, S ALIKE 'Q*' AS m0 FROM Pat WHERE G = 'p01' ORDER BY Id", 1));
        Assert.Equal([-1, -1, -1, -1, -1, -1, -1], ReadInt16Col(db, "SELECT Id, S ALIKE 'Q%' AS m1 FROM Pat WHERE G = 'p01' ORDER BY Id", 1));
        Assert.Equal([0, -1, 0, 0, -1, 0, 0], ReadInt16Col(db, "SELECT Id, S ALIKE 'Q*%' AS m2 FROM Pat WHERE G = 'p01' ORDER BY Id", 1));
        Assert.Equal([0, 0, 0, 0, 0, 0, 0], ReadInt16Col(db, "SELECT Id, S ALIKE 'Q?' AS m3 FROM Pat WHERE G = 'p01' ORDER BY Id", 1));
        Assert.Equal([0, -1, -1, -1, 0, 0, 0], ReadInt16Col(db, "SELECT Id, S ALIKE 'Q_' AS m4 FROM Pat WHERE G = 'p01' ORDER BY Id", 1));

        // r-expr-1/pat-02-bracket-classes (1040bfba7a.a1 #49..#85): ALIKE bracket classes on Pat WHERE G='p02'.
        Assert.Equal([-1, 0, 0, 0, 0, 0, 0, 0, 0], ReadInt16Col(db, "SELECT Id, S ALIKE '[[]' AS m FROM Pat WHERE G = 'p02' ORDER BY Id", 1));
        Assert.Equal([0, 0, 0, 0, 0, 0, -1, 0, 0], ReadInt16Col(db, "SELECT Id, S ALIKE '[^]' AS m FROM Pat WHERE G = 'p02' ORDER BY Id", 1));
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, -1, 0], ReadInt16Col(db, "SELECT Id, S ALIKE '[]' AS m FROM Pat WHERE G = 'p02' ORDER BY Id", 1));
        Assert.Equal([0, -1, 0, 0, 0, 0, 0, 0, 0], ReadInt16Col(db, "SELECT Id, S ALIKE '[]]' AS m FROM Pat WHERE G = 'p02' ORDER BY Id", 1));

        // r-expr-1/pat-04-05-structural-diagnostics (7cb5b6d540.a1 #17, #21, #25, #29): lazy 93 on rows 1 ("qx") and 6 ("qabc").
        foreach (string sql in new[]
        {
            "SELECT Id, S, S LIKE 'q*[' AS m FROM Pat WHERE G = 'p04' ORDER BY Id",
            "SELECT Id, S, S LIKE 'q*[C-A]' AS m FROM Pat WHERE G = 'p04' ORDER BY Id",
            "SELECT Id, S, S ALIKE 'q%[' AS m FROM Pat WHERE G = 'p04' ORDER BY Id",
            "SELECT Id, S, S ALIKE 'q%[C-A]' AS m FROM Pat WHERE G = 'p04' ORDER BY Id",
        })
        {
            using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? pf);
            Assert.Null(pf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            var outcomes = new List<string>();
            for (MoveOutcome mv = cur!.MoveFirst(); mv == MoveOutcome.Moved; mv = cur.MoveNext())
            {
                bool ok = cur.Read(2, out NativeVariant v, out SqlFailure? rf);
                outcomes.Add(ok ? $"OK:{(short)v.Int64}" : $"ERR:{rf?.Number}");
            }
            Assert.Equal(["OK:0", "ERR:93", "OK:0", "OK:0", "OK:0", "OK:0", "ERR:93"], outcomes);
        }

        // r-expr-1/pat-10-13-character-boundaries (6a181bed64.a1 #13, #21): ALIKE '_' / '__' on p10 and p13.
        Assert.Equal([0, -1, -1, 0, 0, 0], ReadInt16Col(db, "SELECT Id, S ALIKE '_' AS m0 FROM Pat WHERE G = 'p10' ORDER BY Id", 1));
        Assert.Equal([-1, 0, 0, -1, 0, -1], ReadInt16Col(db, "SELECT Id, S ALIKE '__' AS m1 FROM Pat WHERE G = 'p10' ORDER BY Id", 1));
        Assert.Equal([-1, -1, -1, -1, -1, -1, 0], ReadInt16Col(db, "SELECT Id, S ALIKE '_' AS m0 FROM Pat WHERE G = 'p13' ORDER BY Id", 1));

        // r-expr-1/pat-15-strcomp-selector (4b2b4ebea3.a1 #9..#73).
        Assert.Equal((short)0, EvalSingleInt16(db, "SELECT StrComp('a', 'A') FROM One"));
        Assert.Equal((short)1, EvalSingleInt16(db, "SELECT StrComp('a', 'A', 0) FROM One"));
        Assert.Equal((short)0, EvalSingleInt16(db, "SELECT StrComp('a', 'A', 1) FROM One"));
        Assert.Equal((short)0, EvalSingleInt16(db, "SELECT StrComp('a', 'A', 3) FROM One"));
        Assert.Equal((short)1, EvalSingleInt16(db, "SELECT StrComp('a', 'A', 0.5) FROM One"));
        Assert.Equal(5, ExpectOpenError(db, "SELECT StrComp('a', 'A', 2) FROM One"));
        Assert.Equal(5, ExpectOpenError(db, "SELECT StrComp('a', 'A', -1) FROM One"));
        Assert.Equal(3464, ExpectOpenError(db, "SELECT StrComp('a', 'A', Null) FROM One"));
        Assert.Equal(3464, ExpectOpenError(db, "SELECT StrComp('a', 'A', 'x') FROM One"));
        Assert.Equal(5, ExpectOpenError(db, "SELECT StrComp('a', 'A', 1.5) FROM One"));
        Assert.Equal(11, ExpectOpenError(db, "SELECT StrComp('a', 'A', 1/0) FROM One"));
    }

    [Fact]
    public void Replay_d_predicate_consumers_inv_date_inv_number_and_b_integer_on_r_expr_1_main2()
    {
        using var db = new WritableSqlFixture(ExprMain2Sha);

        // r-expr-1/d-predicate-consumers (cac6cb9e52.a1 #9..#97).
        Assert.Equal([], ReadInt32Col(db, "SELECT ID FROM One WHERE Null", 0));
        Assert.Equal([], ReadInt32Col(db, "SELECT ID FROM One WHERE 0", 0));
        Assert.Equal([1], ReadInt32Col(db, "SELECT ID FROM One WHERE 1", 0));
        Assert.Equal([1], ReadInt32Col(db, "SELECT ID FROM One WHERE -1", 0));
        Assert.Equal([1], ReadInt32Col(db, "SELECT ID FROM One WHERE 2", 0));
        Assert.Equal([1], ReadInt32Col(db, "SELECT ID FROM One WHERE 2.5", 0));
        Assert.Equal([1], ReadInt32Col(db, "SELECT ID FROM One WHERE ''", 0));
        Assert.Equal([1], ReadInt32Col(db, "SELECT ID FROM One WHERE '1'", 0));
        Assert.Equal([], ReadInt32Col(db, "SELECT ID FROM One WHERE '0'", 0));
        Assert.Equal([1], ReadInt32Col(db, "SELECT ID FROM One WHERE 'q'", 0));
        Assert.Equal([1], ReadInt32Col(db, "SELECT ID FROM One WHERE 'True'", 0));
        Assert.Equal(3085, ExpectPrepareError(db, "SELECT ID FROM One WHERE CVErr(5)"));

        // r-expr-1/inv-date-and-info (0b749c27ea.a1 #9..#177) — full call sweep.
        Assert.Equal(45352.0, EvalSingleDouble(db, "SELECT DateSerial(2024, 2, 30) FROM One"));
        Assert.Equal(45658.0, EvalSingleDouble(db, "SELECT DateSerial(2024, 13, 1) FROM One"));
        Assert.Equal(36161.0, EvalSingleDouble(db, "SELECT DateSerial(99, 1, 1) FROM One"));
        Assert.Equal(5, ExpectOpenError(db, "SELECT DateSerial(10000, 1, 1) FROM One"));
        Assert.Equal(1.0416666666666667, EvalSingleDouble(db, "SELECT TimeSerial(25, 0, 0) FROM One"), 12);
        Assert.Equal(45351.0, EvalSingleDouble(db, "SELECT DateAdd('m', 1, #2024-01-31#) FROM One"));
        Assert.Equal(45716.0, EvalSingleDouble(db, "SELECT DateAdd('yyyy', 1, #2024-02-29#) FROM One"));
        Assert.Equal(45351.0, EvalSingleDouble(db, "SELECT DateAdd('q', -1, #2024-05-31#) FROM One"));
        Assert.Equal(5, ExpectOpenError(db, "SELECT DateAdd('x', 1, #2024-01-01#) FROM One"));
        Assert.Equal(365, EvalSingleInt32(db, "SELECT DateDiff('d', #2024-01-01#, #2024-12-31#) FROM One"));
        Assert.Equal(52, EvalSingleInt32(db, "SELECT DateDiff('ww', #2024-01-01#, #2024-12-31#) FROM One"));
        Assert.Equal(52, EvalSingleInt32(db, "SELECT DateDiff('ww', #2024-01-01#, #2024-12-31#, 2) FROM One"));
        Assert.Equal(1, EvalSingleInt32(db, "SELECT DateDiff('yyyy', #2024-12-31#, #2025-01-01#) FROM One"));
        Assert.Equal(1, EvalSingleInt32(db, "SELECT DatePart('ww', #2021-01-01#) FROM One"));
        Assert.Equal(53, EvalSingleInt32(db, "SELECT DatePart('ww', #2021-01-01#, 2, 2) FROM One"));
        Assert.Equal(52, EvalSingleInt32(db, "SELECT DatePart('ww', #2021-01-01#, 2, 3) FROM One"));
        Assert.Equal((short)2, EvalSingleInt16(db, "SELECT Weekday(#2024-01-01#) FROM One"));
        Assert.Equal((short)1, EvalSingleInt16(db, "SELECT Weekday(#2024-01-01#, 2) FROM One"));
        Assert.Equal((short)2024, EvalSingleInt16(db, "SELECT Year(#2024-02-29#) FROM One"));
        Assert.Equal((short)30, EvalSingleInt16(db, "SELECT Day(-0.25) FROM One"));
        Assert.Equal((short)6, EvalSingleInt16(db, "SELECT Hour(-0.25) FROM One"));
        Assert.Equal("February", EvalSingleString(db, "SELECT MonthName(2) FROM One"));
        Assert.Equal("Sunday", EvalSingleString(db, "SELECT WeekdayName(1) FROM One"));
        Assert.Equal((short)0, EvalSingleInt16(db, "SELECT IsDate('2024-02-30') FROM One"));
        Assert.Equal((short)-1, EvalSingleInt16(db, "SELECT IsDate('2024-02-29') FROM One"));
        Assert.Equal((short)-1, EvalSingleInt16(db, "SELECT IsNumeric('1e3') FROM One"));
        Assert.Equal((short)-1, EvalSingleInt16(db, "SELECT IsNumeric('&H10') FROM One"));
        Assert.Equal((short)0, EvalSingleInt16(db, "SELECT IsNumeric('') FROM One"));
        Assert.Equal((short)0, EvalSingleInt16(db, "SELECT IsNumeric(Null) FROM One"));
        Assert.Equal(1, EvalSingleInt32(db, "SELECT VarType(Null) FROM One"));
        Assert.Equal(3, EvalSingleInt32(db, "SELECT VarType(1) FROM One"));
        Assert.Equal(3, EvalSingleInt32(db, "SELECT VarType(32768) FROM One"));
        Assert.Equal(14, EvalSingleInt32(db, "SELECT VarType(2147483648) FROM One"));
        Assert.Equal(14, EvalSingleInt32(db, "SELECT VarType(1.5) FROM One"));
        Assert.Equal(8, EvalSingleInt32(db, "SELECT VarType('a') FROM One"));
        Assert.Equal(7, EvalSingleInt32(db, "SELECT VarType(#2024-01-01#) FROM One"));
        Assert.Equal(2, EvalSingleInt32(db, "SELECT VarType(True) FROM One"));
        Assert.Equal("Long", EvalSingleString(db, "SELECT TypeName(1) FROM One"));
        Assert.Equal((short)0, EvalSingleInt16(db, "SELECT IsObject(1) FROM One"));
        Assert.Equal(3085, ExpectPrepareError(db, "SELECT IsArray(1) FROM One"));
        Assert.Equal(3075, ExpectPrepareError(db, "SELECT TypeName(CDec(1)) FROM One"));

        // r-expr-1/inv-number-conversion-financial (723a60fdb5.a1 #9..#201) — full call sweep.
        Assert.Equal(2147483648.0, EvalSingleDouble(db, "SELECT Abs(-2147483648) FROM One"));
        Assert.Equal(32768.0, EvalSingleDouble(db, "SELECT Abs(CInt(-32768)) FROM One"));
        Assert.Equal((short)-1, EvalSingleInt16(db, "SELECT Sgn(-0.5) FROM One"));
        {
            using BoundSelect? plan = BoundSelect.Prepare("SELECT Sgn(Null) FROM One", db, out SqlFailure? pf);
            Assert.Null(pf);
            Assert.Equal(3, plan!.Columns[0].FieldType);
            using SelectCursor? cur = SelectCursor.Open(plan, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.Null, v.Vt);
        }
        Assert.Equal(-1.0, EvalSingleDouble(db, "SELECT Int(-0.5) FROM One"));
        Assert.Equal(0.0, EvalSingleDouble(db, "SELECT Fix(-0.5) FROM One"));
        Assert.Equal(0.0, EvalSingleDouble(db, "SELECT Round(0.5) FROM One"));
        Assert.Equal(2.0, EvalSingleDouble(db, "SELECT Round(1.5) FROM One"));
        Assert.Equal(2.68, EvalSingleDouble(db, "SELECT Round(2.675, 2) FROM One"), 12);
        Assert.Equal(1.2, EvalSingleDouble(db, "SELECT Round(1.25, 1) FROM One"), 12);
        Assert.Equal(5, ExpectOpenError(db, "SELECT Round(2.5, -1) FROM One"));
        Assert.Equal(5, ExpectOpenError(db, "SELECT Sqr(-1) FROM One"));
        Assert.Equal(6, ExpectOpenError(db, "SELECT Exp(710) FROM One"));
        Assert.Equal(5, ExpectOpenError(db, "SELECT Log(0) FROM One"));
        Assert.Equal(440, ExpectReadError(db, "SELECT (-8) ^ (1/3) FROM One"));
        Assert.Equal(1.0, EvalSingleDouble(db, "SELECT 0 ^ 0 FROM One"));
        Assert.Equal(150.0, EvalSingleDouble(db, "SELECT Val('1.5e2x') FROM One"));
        Assert.Equal(16.0, EvalSingleDouble(db, "SELECT Val('&H10') FROM One"));
        Assert.Equal("FF", EvalSingleString(db, "SELECT Hex(255) FROM One"));
        Assert.Equal("FFFFFFFF", EvalSingleString(db, "SELECT Hex(-1) FROM One"));
        Assert.Equal("10", EvalSingleString(db, "SELECT Oct(8) FROM One"));
        Assert.Equal(" 1.5", EvalSingleString(db, "SELECT Str(1.5) FROM One"));
        Assert.Equal("1.5", EvalSingleString(db, "SELECT CStr(1.5) FROM One"));
        Assert.Equal("-1", EvalSingleString(db, "SELECT CStr(True) FROM One"));
        Assert.Equal(94, ExpectOpenError(db, "SELECT CStr(Null) FROM One"));
        Assert.Equal((short)-1, EvalSingleInt16(db, "SELECT CBool('True') FROM One"));
        Assert.Equal(3464, ExpectOpenError(db, "SELECT CBool('yes') FROM One"));
        Assert.Equal((short)-1, EvalSingleInt16(db, "SELECT CBool(2) FROM One"));
        Assert.Equal(6, ExpectOpenError(db, "SELECT CDbl('1e400') FROM One"));
        Assert.Equal(6, ExpectOpenError(db, "SELECT CSng(1e39) FROM One"));
        Assert.Equal("1", EvalSingleString(db, "SELECT CVar(1) FROM One"));
        Assert.Equal(3075, ExpectPrepareError(db, "SELECT CDec(1) FROM One"));
        Assert.Equal(-83.33333333333333, EvalSingleDouble(db, "SELECT Pmt(0, 12, 1000) FROM One"), 12);
        Assert.Equal(-88.84878867834166, EvalSingleDouble(db, "SELECT Pmt(0.01, 12, 1000) FROM One"), 12);
        Assert.Equal(1268.2503013196979, EvalSingleDouble(db, "SELECT FV(0.01, 12, -100) FROM One"), 12);
        Assert.Equal(1125.5077473484637, EvalSingleDouble(db, "SELECT PV(0.01, 12, -100) FROM One"), 12);
        Assert.Equal(10.588644459423275, EvalSingleDouble(db, "SELECT NPer(0.01, -100, 1000) FROM One"), 12);
        Assert.Equal(5, ExpectOpenError(db, "SELECT NPer(0, 0, 1000) FROM One"));
        Assert.Equal(0.02922854076913396, EvalSingleDouble(db, "SELECT Rate(12, -100, 1000) FROM One"), 12);
        Assert.Equal(5, ExpectOpenError(db, "SELECT Rate(1, 0, 0) FROM One"));
        Assert.Equal(-10.0, EvalSingleDouble(db, "SELECT IPmt(0.01, 1, 12, 1000) FROM One"), 12);
        Assert.Equal(400.0, EvalSingleDouble(db, "SELECT DDB(1000, 100, 5, 1) FROM One"), 12);
        Assert.Equal(180.0, EvalSingleDouble(db, "SELECT SLN(1000, 100, 5) FROM One"), 12);
        Assert.Equal(300.0, EvalSingleDouble(db, "SELECT SYD(1000, 100, 5, 1) FROM One"), 12);

        // r-expr-1/b-integer-conversion (4a417fa48a.a1 #97): circular alias 'd' fails 3103.
        Assert.Equal(3103, ExpectPrepareError(db, "SELECT CInt(D) AS a, CLng(D) AS b, CInt(-D) AS c, CByte(D) AS d FROM Vals"));
    }

    [Fact]
    public void Wire_Bit_Binary_and_LongBinary_parameters_match_r_wire_records()
    {
        // r-wire/param-select-money-date-bool-decimal (d8946002a3.a1 #154..#210),
        // r-wire/param-select-binary (a1ca51f2e2.a1 #9..#99),
        // r-wire/create-param (deb6f0bf2e.a1 #388..#474) & r-wire/read-param (88facdf1cb.a1 71[0..7], 78[0..4], 85[0..8]).
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO One (ID) VALUES (1)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE W (ID LONG CONSTRAINT PK_W PRIMARY KEY, FBin BINARY(255), FOle LONGBINARY, FBool YESNO)", db).Succeeded);

        // 1. Bit parameter: VT_BOOL 0 -> VT_I2 0, selects VT_BOOL 0; "True" -> -1; "0" -> 0; VT_UI1 255 -> -1.
        using (BoundSelect? bitPlan = BoundSelect.Prepare("PARAMETERS pV Bit; SELECT pV AS V FROM One;", db, out SqlFailure? pf))
        {
            Assert.Null(pf);
            QueryParameter qp = bitPlan!.Parameters[0];

            NativeVariant adapted = default;
            try
            {
                Assert.Null(SqlParameters.Adapt(qp, new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0 }, db.Context, out adapted));
                Assert.Equal((ushort)VarType.I2, adapted.Vt);
                Assert.Equal(0, (short)adapted.Int64);

                using SelectCursor? cur = SelectCursor.Open(bitPlan, db, ResultKind.Snapshot, [adapted], out SqlFailure? of);
                Assert.Null(of);
                Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
                Assert.True(cur.Read(0, out NativeVariant v, out _));
                Assert.Equal((ushort)VarType.Bool, v.Vt);
                Assert.Equal(0, (short)v.Int64);
            }
            finally
            {
                SqlParameters.Release(ref adapted);
            }

            using OwnedVariant trueStr = OwnedVariant.FromText("True");
            Assert.Null(SqlParameters.Adapt(qp, *trueStr.Pointer, db.Context, out adapted));
            Assert.Equal((ushort)VarType.I2, adapted.Vt);
            Assert.Equal(-1, (short)adapted.Int64);
            SqlParameters.Release(ref adapted);

            using OwnedVariant zeroStr = OwnedVariant.FromText("0");
            Assert.Null(SqlParameters.Adapt(qp, *zeroStr.Pointer, db.Context, out adapted));
            Assert.Equal((ushort)VarType.I2, adapted.Vt);
            Assert.Equal(0, (short)adapted.Int64);
            SqlParameters.Release(ref adapted);
        }

        // 2. Binary & LongBinary parameters in SELECT and INSERT:
        nint emptyArr = SafeArrays.Create(VarType.UI1, (0, 0));
        nint arr256 = SafeArrays.Create(VarType.UI1, (0, 256));
        try
        {
            Span<byte> s256 = new((byte*)SafeArrays.ElementPointer(arr256, 0), 256);
            for (int i = 0; i < 256; i++) s256[i] = (byte)i;

            // Binary SELECT with empty [0+0] -> null SAFEARRAY VT_ARRAY|VT_UI1.
            using (BoundSelect? binSel = BoundSelect.Prepare("PARAMETERS pV Binary; SELECT pV AS V FROM One;", db, out SqlFailure? pf))
            {
                Assert.Null(pf);
                Assert.Null(SqlParameters.Adapt(binSel!.Parameters[0], new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = emptyArr }, db.Context, out NativeVariant adapted));
                try
                {
                    Assert.Equal((ushort)(VarType.Array | VarType.UI1), adapted.Vt);
                    Assert.Equal(0, adapted.Pointer);
                    using SelectCursor? cur = SelectCursor.Open(binSel, db, ResultKind.Snapshot, [adapted], out SqlFailure? of);
                    Assert.Null(of);
                    Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
                    Assert.True(cur.Read(0, out NativeVariant v, out _));
                    Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
                    Assert.Equal(0, v.Pointer);
                }
                finally
                {
                    SqlParameters.Release(ref adapted);
                }
            }

            // LongBinary SELECT with empty [0+0] -> null SAFEARRAY, OpenRecordset fails 3061.
            using (BoundSelect? oleSel = BoundSelect.Prepare("PARAMETERS pV LongBinary; SELECT pV AS V FROM One;", db, out SqlFailure? pf))
            {
                Assert.Null(pf);
                Assert.Null(SqlParameters.Adapt(oleSel!.Parameters[0], new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = emptyArr }, db.Context, out NativeVariant adapted));
                try
                {
                    Assert.Equal((ushort)(VarType.Array | VarType.UI1), adapted.Vt);
                    Assert.Equal(0, adapted.Pointer);
                    using SelectCursor? cur = SelectCursor.Open(oleSel, db, ResultKind.Snapshot, [adapted], out SqlFailure? of);
                    Assert.Null(cur);
                    Assert.Equal(3061, of?.Number);
                }
                finally
                {
                    SqlParameters.Release(ref adapted);
                }
            }

            // INSERT Binary parameter: empty [0+0] writes 255 zero bytes; 256-byte array truncates to 255; "AB" writes 41 00 42 00 padded to 255.
            using (BoundAction? insBin = BoundAction.Prepare("PARAMETERS pI Long, pV Binary; INSERT INTO W (ID, FBin) VALUES (pI, pV);", db, out SqlFailure? pf))
            {
                Assert.Null(pf);
                Assert.Null(SqlParameters.Adapt(insBin!.Parameters[1], new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = emptyArr }, db.Context, out NativeVariant p0));
                Assert.Null(SqlParameters.Adapt(insBin.Parameters[1], new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr256 }, db.Context, out NativeVariant p256));
                using OwnedVariant abStr = OwnedVariant.FromText("AB");
                Assert.Null(SqlParameters.Adapt(insBin.Parameters[1], *abStr.Pointer, db.Context, out NativeVariant pAb));
                try
                {
                    Assert.True(ActionExecutor.Execute(insBin, db, parameters: [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1000 }, p0]).Succeeded);
                    Assert.True(ActionExecutor.Execute(insBin, db, parameters: [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1004 }, p256]).Succeeded);
                    Assert.True(ActionExecutor.Execute(insBin, db, parameters: [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1005 }, pAb]).Succeeded);
                }
                finally
                {
                    SqlParameters.Release(ref p0);
                    SqlParameters.Release(ref p256);
                    SqlParameters.Release(ref pAb);
                }
            }

            // INSERT LongBinary parameter: empty [0+0] fails 3061 ("Too few parameters. Expected 2."); 256 bytes succeeds.
            using (BoundAction? insOle = BoundAction.Prepare("PARAMETERS pI Long, pV LongBinary; INSERT INTO W (ID, FOle) VALUES (pI, pV);", db, out SqlFailure? pf))
            {
                Assert.Null(pf);
                Assert.Null(SqlParameters.Adapt(insOle!.Parameters[1], new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = emptyArr }, db.Context, out NativeVariant p0));
                Assert.Null(SqlParameters.Adapt(insOle.Parameters[1], new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr256 }, db.Context, out NativeVariant p256));
                try
                {
                    ActionOutcome fail = ActionExecutor.Execute(insOle, db, parameters: [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1100 }, p0]);
                    Assert.False(fail.Succeeded);
                    Assert.Equal(3061, fail.Failure?.Number);
                    Assert.Equal("Too few parameters. Expected 2.", fail.Failure?.Message);

                    Assert.True(ActionExecutor.Execute(insOle, db, parameters: [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1102 }, p256]).Succeeded);
                }
                finally
                {
                    SqlParameters.Release(ref p0);
                    SqlParameters.Release(ref p256);
                }
            }

            // Verify persisted bytes match r-wire/read-param 71[0], 71[4], 71[5], 78[1].
            using (BoundSelect? readBin = BoundSelect.Prepare("SELECT ID, FBin FROM W WHERE ID IN (1000, 1004, 1005) ORDER BY ID", db, out SqlFailure? pf))
            {
                Assert.Null(pf);
                using SelectCursor? cur = SelectCursor.Open(readBin!, db, ResultKind.Snapshot, out SqlFailure? of);
                Assert.Null(of);

                Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
                Assert.Equal(new byte[255], ReadBytes(cur, 1));

                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                byte[] b1004 = ReadBytes(cur, 1);
                Assert.Equal(255, b1004.Length);
                Assert.Equal(0, b1004[0]);
                Assert.Equal(254, b1004[254]);

                Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
                byte[] b1005 = ReadBytes(cur, 1);
                Assert.Equal(255, b1005.Length);
                Assert.Equal([0x41, 0x00, 0x42, 0x00], b1005[..4]);
            }

            using (BoundSelect? readOle = BoundSelect.Prepare("SELECT ID, FOle FROM W WHERE ID = 1102", db, out SqlFailure? pf))
            {
                Assert.Null(pf);
                using SelectCursor? cur = SelectCursor.Open(readOle!, db, ResultKind.Snapshot, out SqlFailure? of);
                Assert.Null(of);
                Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
                byte[] b1102 = ReadBytes(cur, 1);
                Assert.Equal(256, b1102.Length);
                Assert.Equal(255, b1102[255]);
            }
        }
        finally
        {
            using OwnedVariant o0 = OwnedVariant.TakeArray(emptyArr, VarType.UI1);
            using OwnedVariant o256 = OwnedVariant.TakeArray(arr256, VarType.UI1);
        }
    }

    private static short[] ReadInt16Col(ISqlDatabase db, string sql, int col)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? pf);
        Assert.Null(pf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var list = new List<short>();
        for (MoveOutcome mv = cur!.MoveFirst(); mv == MoveOutcome.Moved; mv = cur.MoveNext())
        {
            Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            list.Add((short)v.Int64);
        }
        return [.. list];
    }

    private static int[] ReadInt32Col(ISqlDatabase db, string sql, int col)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? pf);
        Assert.Null(pf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        var list = new List<int>();
        for (MoveOutcome mv = cur!.MoveFirst(); mv == MoveOutcome.Moved; mv = cur.MoveNext())
        {
            Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            list.Add((int)v.Int64);
        }
        return [.. list];
    }

    private static short EvalSingleInt16(ISqlDatabase db, string sql)
    {
        short[] rows = ReadInt16Col(db, sql, 0);
        Assert.Single(rows);
        return rows[0];
    }

    private static int EvalSingleInt32(ISqlDatabase db, string sql)
    {
        int[] rows = ReadInt32Col(db, sql, 0);
        Assert.Single(rows);
        return rows[0];
    }

    private static string EvalSingleString(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? pf);
        Assert.Null(pf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        Assert.Equal((ushort)VarType.Bstr, v.Vt);
        return new string(Bstrs.Chars(v.Pointer));
    }

    private static int ExpectReadError(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? pf);
        Assert.Null(pf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.False(cur.Read(0, out _, out SqlFailure? rf));
        Assert.NotNull(rf);
        Assert.False(rf!.IsNotModelled, rf.ToString());
        return rf.Number;
    }

    private static double EvalSingleDouble(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? pf);
        Assert.Null(pf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        return v.Double;
    }

    private static int ExpectOpenError(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? pf);
        Assert.Null(pf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(cur);
        Assert.NotNull(of);
        Assert.False(of!.IsNotModelled, of.ToString());
        return of.Number;
    }

    private static int ExpectPrepareError(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? pf);
        Assert.Null(plan);
        Assert.NotNull(pf);
        Assert.False(pf!.IsNotModelled, pf.ToString());
        return pf.Number;
    }

    private static byte[] ReadBytes(SelectCursor cur, int col)
    {
        Assert.True(cur.Read(col, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), v.Vt);
        (int lower, int count) = SafeArrays.Shape(v.Pointer)[0];
        return new ReadOnlySpan<byte>((byte*)SafeArrays.ElementPointer(v.Pointer, lower), count).ToArray();
    }
}
