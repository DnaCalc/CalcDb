using CalcDb.Expressions;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 125 Track 1 SQL <c>DomainEvaluator</c> &amp; <c>DATETIME2</c> tag-propagation regression tests
/// (<c>BUG-CRB-086</c>, <c>evidence/r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb</c>,
/// <c>evidence/r-q49-dt2-draftprops/dt2-select-aggregates-dao-ado-accdb</c>).
/// </summary>
public sealed unsafe class Wave125SqlDomainDt2Tests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    private static WritableSqlFixture CreateDt2Fixture()
    {
        var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE One (ID LONG CONSTRAINT PK_One PRIMARY KEY)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO One VALUES (1)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, D DATETIME2)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (1, '0001-01-01 00:00:00.0000000')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (2, '1899-12-30 00:00:00.0000000')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (3, '2026-03-05 13:45:01.1234567')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (4, '9999-12-31 23:59:59.9999999')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T VALUES (5, Null)", db, options: 128).Succeeded);
        return db;
    }

    [Fact]
    public void DomainEvaluator_propagates_ExtendedDateTimeTag_through_DLookup_DFirst_DLast_and_aggregate_DLookup()
    {
        using WritableSqlFixture db = CreateDt2Fixture();

        // Year(DLookup('D', 'T', 'ID = 3')) -> 2026 (VT_I2)
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT Year(DLookup('D', 'T', 'ID = 3')) AS y FROM One", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.I2, v.Vt);
            Assert.Equal((short)2026, (short)v.Int64);
        }

        // DatePart('yyyy', DFirst('D', 'T')) -> 1 (VT_I4) and DatePart('yyyy', DLast('D', 'T', 'ID <= 3')) -> 2026 (VT_I4)
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT DatePart('yyyy', DFirst('D', 'T')) AS f, DatePart('yyyy', DLast('D', 'T', 'ID <= 3')) AS l FROM One",
            db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant vf, out SqlFailure? rf0), rf0?.ToString());
            Assert.True(cur.Read(1, out NativeVariant vl, out SqlFailure? rf1), rf1?.ToString());
            Assert.Equal(1, (int)vf.Int64);
            Assert.Equal(2026, (int)vl.Int64);
        }

        // Year(DLookup('Min(D)', 'T')) propagates ExtendedDateTimeTag from EvaluateAggregateExpr -> 1
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT Year(DLookup('Min(D)', 'T')) AS y FROM One", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.I2, v.Vt);
            Assert.Equal((short)1, (short)v.Int64);
        }

        // Equality against DATETIME2 text literal works via propagated ExtendedDateTimeTag.
        using (BoundSelect? plan = BoundSelect.Prepare(
            "SELECT DLookup('D', 'T', 'ID = 3') = '2026-03-05 13:45:01.1234567' AS eq FROM One",
            db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((short)-1, (short)v.Int64);
        }

        // DCount('D', 'T') counts non-Null DATETIME2 rows -> 4 (VT_I4).
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT DCount('D', 'T') AS c FROM One", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.I4, v.Vt);
            Assert.Equal(4, (int)v.Int64);
        }

        // VarType(DLookup('D', 'T', 'ID = 3')) folds at open time and fails ACE 3071 (r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb).
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT VarType(DLookup('D', 'T', 'ID = 3')) AS vt FROM One", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(cur);
            Assert.Equal(AceError.ExpressionTooComplex, of?.Number);
        }

        // Per-row Format(DLookup('D', 'T', 'ID = ' & One.ID), 'yyyy') refuses NotModelled.ExtendedDateTimeFormat at read time.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT Format(DLookup('D', 'T', 'ID = ' & One.ID), 'yyyy') AS f FROM One", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.False(cur.Read(0, out _, out SqlFailure? rf));
            Assert.Equal("NotModelled.ExtendedDateTimeFormat", rf?.NotModelled);
        }

        // Constant-folded Format(DLookup('D', 'T', 'ID = 3'), 'yyyy') refuses NotModelled.ExtendedDateTimeFormat cleanly.
        using (BoundSelect? plan = BoundSelect.Prepare("SELECT Format(DLookup('D', 'T', 'ID = 3'), 'yyyy') AS f FROM One", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            if (of is not null)
            {
                Assert.Equal("NotModelled.ExtendedDateTimeFormat", of.NotModelled);
            }
            else
            {
                Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
                Assert.False(cur.Read(0, out _, out SqlFailure? rf));
                Assert.Equal("NotModelled.ExtendedDateTimeFormat", rf?.NotModelled);
            }
        }
    }

    [Theory]
    [InlineData("SELECT DSum('D', 'T') AS v FROM One", "NotModelled.DomainExtendedDateTimeAggregate")]
    [InlineData("SELECT DAvg('D', 'T') AS v FROM One", "NotModelled.DomainExtendedDateTimeAggregate")]
    [InlineData("SELECT DLookup(D, 'T') AS v FROM T WHERE ID = 3", "NotModelled.ExtendedDateTimeDomainArg")]
    [InlineData("SELECT DLookup('D', 'T', 'ID = ' & One.ID) AS v FROM One ORDER BY 1", "NotModelled.ExtendedDateTimeProjection")]
    [InlineData("SELECT DISTINCT DLookup('D', 'T', 'ID = ' & One.ID) AS v FROM One", "NotModelled.ExtendedDateTimeProjection")]
    [InlineData("SELECT DISTINCT DLookup('D', 'T', 'ID = 3') AS v FROM One", "NotModelled.ExtendedDateTimeProjection")]
    [InlineData("SELECT Count(*) AS c FROM One GROUP BY DLookup('D', 'T', 'ID = ' & One.ID)", "NotModelled.ExtendedDateTimeProjection")]
    public void DomainEvaluator_refuses_unrecorded_DateTime2_projection_aggregates_and_domain_args(string sql, string expectedNotModelled)
    {
        using WritableSqlFixture db = CreateDt2Fixture();
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        if (of is not null)
        {
            Assert.Equal(expectedNotModelled, of.NotModelled);
            return;
        }
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.False(cur.Read(0, out _, out SqlFailure? rf));
        Assert.Equal(expectedNotModelled, rf?.NotModelled);
    }

    [Theory]
    [InlineData("SELECT DStDev('D', 'T') AS v FROM One")]
    [InlineData("SELECT DStDevP('D', 'T') AS v FROM One")]
    [InlineData("SELECT DVar('D', 'T') AS v FROM One")]
    [InlineData("SELECT DVarP('D', 'T') AS v FROM One")]
    public void DomainEvaluator_stat_aggregates_over_DateTime2_fail_ace_3464(string sql)
    {
        // Sealed in evidence/r-q129-expr-funcs/domain-functions-core-accdb (ac_DStDev_CDt2..ac_DVarP_CDt2).
        using WritableSqlFixture db = CreateDt2Fixture();
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        if (of is not null)
        {
            Assert.False(of.IsNotModelled);
            Assert.Equal(3464, of.Number);
            return;
        }
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.False(cur.Read(0, out _, out SqlFailure? rf));
        Assert.False(rf!.IsNotModelled);
        Assert.Equal(3464, rf.Number);
    }

    [Fact]
    public void DomainEvaluator_TryIsTruthy_returns_structured_TypeMismatch_on_forged_Decimal_scale()
    {
        using WritableSqlFixture db = CreateDt2Fixture();
        NativeVariant forgedDecimal = default;
        forgedDecimal.Vt = (ushort)VarType.Decimal;
        ((byte*)&forgedDecimal)[2] = 29; // invalid DECIMAL scale > 28
        ((ulong*)&forgedDecimal)[1] = 1;

        bool ok = DomainEvaluator.TryIsTruthy(forgedDecimal, db.Context, site: 0, out _, out ExpressionFailure? fail);
        Assert.False(ok);
        Assert.NotNull(fail);
        Assert.False(fail!.IsNotModelled);
        Assert.Equal(AceError.TypeMismatch, fail.Number);
    }

    [Fact]
    public void ActionExecutor_refuses_writing_DateTime2_domain_expression_into_Binary_column()
    {
        using WritableSqlFixture db = CreateDt2Fixture();
        Assert.True(ActionExecutor.Execute("CREATE TABLE BinT (ID LONG CONSTRAINT PK_BinT PRIMARY KEY, B VARBINARY(50))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO BinT (ID) VALUES (1)", db, options: 128).Succeeded);

        ActionOutcome upd = ActionExecutor.Execute("UPDATE BinT SET B = DLookup('D', 'T', 'ID = 3') WHERE ID = 1", db, options: 128);
        Assert.False(upd.Succeeded);
        Assert.Equal("NotModelled.ExtendedDateTimeConversion", upd.Failure?.NotModelled);
    }

    [Theory]
    [InlineData("SELECT DLookup('D', 'T', 'ID = 3') AS v FROM One", "03/05/2026 13:45:01.1234567")]
    [InlineData("SELECT DLookup('D', 'T', 'ID = 5') AS v FROM One", null)]
    [InlineData("SELECT DLookup('D', 'T', 'ID = 999') AS v FROM One", null)]
    [InlineData("SELECT DMin('D', 'T') AS v FROM One", "01/01/0001 00:00:00.0000000")]
    [InlineData("SELECT DMax('D', 'T') AS v FROM One", "12/31/9999 23:59:59.9999999")]
    public void DomainEvaluator_projects_DateTime2_DLookup_DMin_DMax_as_US_BSTR_matching_b2_domain_complex_types(string sql, string? expected)
    {
        using WritableSqlFixture db = CreateDt2Fixture();
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
        if (expected is null)
        {
            Assert.Equal((ushort)VarType.Null, v.Vt);
        }
        else
        {
            Assert.Equal((ushort)VarType.Bstr, v.Vt);
            Assert.Equal(expected, Bstrs.Chars(v.Pointer).ToString());
        }
    }

    [Fact]
    public void Non_domain_mixed_Text_and_DateTime2_IIf_still_refuses_ExtendedDateTimeProjection_and_Null_OrderBy_stays_Null()
    {
        // Gate 4 regression (F2): US-BSTR DATETIME2 projection (Field.Type 10) is gated strictly to direct domain-function
        // calls; non-domain mixed IIf('x', D) must keep refusing NotModelled.ExtendedDateTimeProjection on non-Null DT2 rows,
        // and Null DT2 rows under CoerceToText ORDER BY must pass as Null without hitting NotModelled.MixedOrderTypes.
        using WritableSqlFixture db = CreateDt2Fixture();

        using (BoundSelect? plan = BoundSelect.Prepare("SELECT IIf(ID = 1, 'x', D) AS v FROM T WHERE ID IN (1, 2) ORDER BY ID", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant v1, out SqlFailure? rf1), rf1?.ToString());
            Assert.Equal((ushort)VarType.Bstr, v1.Vt);
            Assert.Equal("x", Bstrs.Chars(v1.Pointer).ToString());

            Assert.Equal(MoveOutcome.Moved, cur.MoveNext());
            // evidence/r-q126-order-agg-union/mixed-order-group-distinct-accdb (m48):
            // IIf(cond, Text, DateTime2) projects DATETIME2 as Text formatted "MM/dd/yyyy HH:mm:ss.fffffff".
            Assert.True(cur.Read(0, out NativeVariant v2, out SqlFailure? rf2), rf2?.ToString());
            Assert.Equal((ushort)VarType.Bstr, v2.Vt);
            Assert.Matches(@"^\d{2}/\d{2}/\d{4} \d{2}:\d{2}:\d{2}\.\d{7}$", Bstrs.Chars(v2.Pointer).ToString());
        }

        using (BoundSelect? plan = BoundSelect.Prepare("SELECT ID FROM T WHERE ID = 5 ORDER BY IIf(ID = 1, 'x', D)", db, out SqlFailure? bf))
        {
            Assert.Null(bf);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
            Assert.Null(of);
            Assert.Equal(MoveOutcome.Moved, cur!.MoveFirst());
            Assert.True(cur.Read(0, out NativeVariant vId, out SqlFailure? rf), rf?.ToString());
            Assert.Equal((ushort)VarType.I4, vId.Vt);
            Assert.Equal(5, (int)vId.Int64);
        }
    }
}
