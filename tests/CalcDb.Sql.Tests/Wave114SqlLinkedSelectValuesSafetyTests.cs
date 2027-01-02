using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Sql.LinkedSource;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Storage;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 114 Track 1 deterministic safety tests for <c>BUG-CRB-053</c> (ODBC braced connect-string secret redaction,
/// <see cref="SourceParameterBinding.TryBindValue"/> Currency/Decimal/Date safety,
/// <see cref="PushdownEquivalenceChecker"/> GROUP BY/HAVING/ORDER BY coverage, and nested
/// <see cref="MultiParticipantOutcomeLedger.RollbackAll"/> scoping) and <c>BUG-CRB-064</c>
/// (<see cref="SelectValues"/> null/odd-byte BSTR and SAFEARRAY/COM interface lifetime safety, and
/// <see cref="DomainEvaluator"/> aggregate DLookup, FEFF criteria, static Text/Memo zero-row checks, bare GUID
/// <c>DMin</c>/<c>DMax</c>, and <c>DCount</c> overflow guard).
/// Cites Book IDs I-02, II-02 §§3-4, I-10, II-10 §27, I-11, II-11 §§10-15, I-14, II-14 §§16-18,
/// R-LINK-1, R-EXPR-1, T-INT-35/36, T-PLAT-30/32/34/35.
/// </summary>
public sealed class Wave114SqlLinkedSelectValuesSafetyTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string RQ52AccdbSha = "e896a8fe5c7979f0b7cde9a9ae0cc3667220b55c0b407054068b7a478d462afd";
    private const string REncLinkLinkedSha = "71871f1208eafe91bc87a34e249585fe670567ff3718d44f829471df00e2e70e";

    // =================================================================================================================
    // Bundle 1: BUG-CRB-053 (LinkedSource ConnectStringParser, SourceParameterBinding, PushdownEquivalence, Nested Rollback)
    // =================================================================================================================

    [Fact]
    public void Bundle1_ConnectStringParser_BracedOdbcSecrets_PreserveEscapesAndRedactCompletely()
    {
        // II-14 §§16, 18 (R-LINK-1, T-PLAT-30, T-PLAT-35, r-enc-link/link-credentials):
        // ODBC braced values containing ';' or '=' stay inside a single token and redact completely.
        const string connect = "ODBC;DRIVER={SQL Server};PWD={s3cr;et=1};DATABASE=app";
        ParsedConnectString parsed = ConnectStringParser.Parse(connect);

        Assert.Equal("ODBC", parsed.DatabaseTypePrefix);
        Assert.Equal(4, parsed.Tokens.Count);
        Assert.True(parsed.TryGetOption("PWD", out ConnectStringToken pwd));
        Assert.True(pwd.IsSecretBearing);
        Assert.Equal("PWD", pwd.Key);
        Assert.Equal("{s3cr;et=1}", pwd.Value);
        Assert.Equal("PWD={s3cr;et=1}", pwd.RawSegment);
        Assert.Equal(connect.IndexOf("PWD=", StringComparison.Ordinal), pwd.StartOffset);
        Assert.Equal("PWD={s3cr;et=1}".Length, pwd.Length);

        string redacted = parsed.ToRedactedDiagnostic();
        Assert.Equal("ODBC;DRIVER={SQL Server};PWD=[REDACTED];DATABASE=app", redacted);
        Assert.DoesNotContain("s3cr", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("et=1", redacted, StringComparison.Ordinal);

        var linkDef = new LinkDefinition("host.accdb", 42, "LkOdbc", connect, "dbo.Orders");
        string defString = linkDef.ToString();
        Assert.DoesNotContain("s3cr", defString, StringComparison.Ordinal);
        Assert.DoesNotContain("et=1", defString, StringComparison.Ordinal);
        Assert.Contains("PWD=[REDACTED]", defString, StringComparison.Ordinal);

        // SourceOperation.RedactedInputs recorded by LinkedSourceBinder must not leak braced secret suffixes.
        BindLinkedSourceOutcome outcome = LinkedSourceBinder.BindLinkedSource(new BindLinkedSourceRequest(
            OperationId: 1,
            Definition: linkDef,
            HostAuthority: new StubHostAuthority(latchHeld: true),
            AdapterProvider: new StubAdapterProvider(),
            ReadCurrentDefinitionGeneration: () => linkDef.DefinitionGeneration));
        Assert.False(outcome.Succeeded);
        Assert.DoesNotContain("s3cr", outcome.Attempt.RedactedInputs, StringComparison.Ordinal);
        Assert.DoesNotContain("et=1", outcome.Attempt.RedactedInputs, StringComparison.Ordinal);
        Assert.Contains("PWD=[REDACTED]", outcome.Attempt.RedactedInputs, StringComparison.Ordinal);

        // Doubled closing braces ('}}') inside braced values stay inside the secret token.
        const string escapedBraces = "ODBC;PWD={a}}b;c=d}};e=f};DATABASE=app";
        ParsedConnectString escapedParsed = ConnectStringParser.Parse(escapedBraces);
        Assert.Equal(3, escapedParsed.Tokens.Count);
        Assert.True(escapedParsed.TryGetOption("PWD", out ConnectStringToken escapedPwd));
        Assert.Equal("{a}}b;c=d}};e=f}", escapedPwd.Value);
        Assert.Equal("ODBC;PWD=[REDACTED];DATABASE=app", escapedParsed.ToRedactedDiagnostic());

        // Leading whitespace before '{' and empty braced secret '{}' parse and redact cleanly.
        const string spaced = "ODBC;PWD= {x;y=z};DATABASE=app;";
        ParsedConnectString spacedParsed = ConnectStringParser.Parse(spaced);
        Assert.Equal("ODBC;PWD=[REDACTED];DATABASE=app;", spacedParsed.ToRedactedDiagnostic());

        const string emptyBraced = "ODBC;PWD={};DATABASE=app";
        Assert.Equal("ODBC;PWD=[REDACTED];DATABASE=app", ConnectStringParser.Parse(emptyBraced).ToRedactedDiagnostic());

        // Unclosed brace fails closed to end-of-string so trailing secret text never leaks.
        const string unclosed = "ODBC;PWD={unclosed;secret=tail;DATABASE=app";
        string unclosedRedacted = ConnectStringParser.Parse(unclosed).ToRedactedDiagnostic();
        Assert.Equal("ODBC;PWD=[REDACTED]", unclosedRedacted);
        Assert.DoesNotContain("unclosed", unclosedRedacted, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", unclosedRedacted, StringComparison.Ordinal);
    }

    [Fact]
    public unsafe void Bundle1_SourceParameterBinding_CurrencyScaling_DecimalPrecision_And_TimePrecisionGuard()
    {
        // II-02 / II-14 §17: VT_CY stores amount * 10,000; VT_DECIMAL preserves exact 96-bit DecimalValue
        // without double truncation or throwing on malformed Scale > 28; TimePrecision == 0 only checks VT_DATE.
        ExpressionContext ctx = new(1033, TextCompareMode.Database, null, ExpressionUse.Query);

        var r8Param = new SourceParameterBinding(0, "@r8", new SourceSqlTypeDescriptor("DOUBLE", 8), VarType.Currency, NativeTypes.Currency, VarType.R8);
        var r4Param = new SourceParameterBinding(0, "@r4", new SourceSqlTypeDescriptor("REAL", 7), VarType.Currency, NativeTypes.Currency, VarType.R4);
        var i2Param = new SourceParameterBinding(0, "@i2", new SourceSqlTypeDescriptor("SMALLINT", 5), VarType.Currency, NativeTypes.Currency, VarType.I2);
        var i4Param = new SourceParameterBinding(0, "@i4", new SourceSqlTypeDescriptor("INTEGER", 4), VarType.Currency, NativeTypes.Currency, VarType.I4);
        var i8Param = new SourceParameterBinding(0, "@i8", new SourceSqlTypeDescriptor("BIGINT", -5), VarType.Currency, NativeTypes.Currency, VarType.I8);
        var cyParam = new SourceParameterBinding(0, "@cy", new SourceSqlTypeDescriptor("MONEY", 3), VarType.Currency, NativeTypes.Currency, VarType.Currency, Scale: 1);
        var decParam = new SourceParameterBinding(0, "@dec", new SourceSqlTypeDescriptor("DECIMAL", 3), VarType.Decimal, NativeTypes.Numeric, VarType.Decimal);
        var varParam = new SourceParameterBinding(0, "@var", new SourceSqlTypeDescriptor("SQL_VARIANT", 0), VarType.Variant, null, VarType.Variant);

        // $12.50 -> raw VT_CY = 125_000.
        using OwnedVariant cyFrac = OwnedVariant.FromCurrency(125_000L);
        Assert.True(r8Param.TryBindValue(*cyFrac.Pointer, ctx, out BoundSourceParameter? cyToR8, out SqlFailure? f1), f1?.ToString());
        Assert.Equal(12.5d, cyToR8!.DoubleBits);

        Assert.True(r4Param.TryBindValue(*cyFrac.Pointer, ctx, out BoundSourceParameter? cyToR4, out SqlFailure? f2), f2?.ToString());
        Assert.Equal(12.5d, cyToR4!.DoubleBits);

        // Fractional cents MUST be rejected on I2/I4/I8 targets (ACE 3464), never passed as 125_000!
        Assert.False(i2Param.TryBindValue(*cyFrac.Pointer, ctx, out _, out SqlFailure? fracI2));
        Assert.Equal(3464, fracI2!.Number);
        Assert.False(i4Param.TryBindValue(*cyFrac.Pointer, ctx, out _, out SqlFailure? fracI4));
        Assert.Equal(3464, fracI4!.Number);
        Assert.False(i8Param.TryBindValue(*cyFrac.Pointer, ctx, out _, out SqlFailure? fracI8));
        Assert.Equal(3464, fracI8!.Number);

        // Exact whole Currency $42.00 (420_000) unscales to 42 for I2/I4/I8; -$7.00 (-70_000) unscales to -7.
        using OwnedVariant cyWhole = OwnedVariant.FromCurrency(420_000L);
        Assert.True(i2Param.TryBindValue(*cyWhole.Pointer, ctx, out BoundSourceParameter? wholeI2, out _));
        Assert.Equal(42L, wholeI2!.Int64Bits);
        Assert.True(i4Param.TryBindValue(*cyWhole.Pointer, ctx, out BoundSourceParameter? wholeI4, out _));
        Assert.Equal(42L, wholeI4!.Int64Bits);
        Assert.True(i8Param.TryBindValue(*cyWhole.Pointer, ctx, out BoundSourceParameter? wholeI8, out _));
        Assert.Equal(42L, wholeI8!.Int64Bits);

        using OwnedVariant cyNegWhole = OwnedVariant.FromCurrency(-70_000L);
        Assert.True(i4Param.TryBindValue(*cyNegWhole.Pointer, ctx, out BoundSourceParameter? negWholeI4, out _));
        Assert.Equal(-7L, negWholeI4!.Int64Bits);

        // Out-of-range whole Currency $40,000.00 overflows I2 (3464) but fits I4.
        using OwnedVariant cyTooBigI2 = OwnedVariant.FromCurrency(400_000_000L);
        Assert.False(i2Param.TryBindValue(*cyTooBigI2.Pointer, ctx, out _, out SqlFailure? overI2));
        Assert.Equal(3464, overI2!.Number);
        Assert.True(i4Param.TryBindValue(*cyTooBigI2.Pointer, ctx, out BoundSourceParameter? okI4, out _));
        Assert.Equal(40_000L, okI4!.Int64Bits);

        // Currency -> Currency preserves raw scaled Int64Bits and checks normalized scale ($12.50 has effective scale 1; $12.55 has scale 2).
        Assert.True(cyParam.TryBindValue(*cyFrac.Pointer, ctx, out BoundSourceParameter? cySelf, out _));
        Assert.Equal(VarType.Currency, cySelf!.TransferVarType);
        Assert.Equal(125_000L, cySelf.Int64Bits);

        using OwnedVariant cyScale2 = OwnedVariant.FromCurrency(125_500L);
        Assert.False(cyParam.TryBindValue(*cyScale2.Pointer, ctx, out _, out SqlFailure? scaleFail));
        Assert.Equal(3464, scaleFail!.Number);

        // Currency -> Decimal carries exact normalized DecimalValue.
        Assert.True(decParam.TryBindValue(*cyFrac.Pointer, ctx, out BoundSourceParameter? cyToDec, out _));
        Assert.Equal(VarType.Decimal, cyToDec!.TransferVarType);
        Assert.Equal(new DecimalValue(1, Negative: false, High32: 0, Low64: 125), cyToDec.DecimalValue);

        // Exact 96-bit VT_DECIMAL preserves full 28-digit precision without double truncation.
        DecimalValue max96 = DecimalValue.FromDecimal(decimal.MaxValue); // 79228162514264337593543950335
        using OwnedVariant ovMaxDec = OwnedVariant.FromDecimal(max96);
        Assert.True(decParam.TryBindValue(*ovMaxDec.Pointer, ctx, out BoundSourceParameter? boundMaxDec, out SqlFailure? decFail), decFail?.ToString());
        Assert.Equal(max96, boundMaxDec!.DecimalValue);
        Assert.Equal(decimal.MaxValue, boundMaxDec.DecimalValue!.Value.ToDecimal());

        DecimalValue highPrec = DecimalValue.FromDecimal(12345678901234567890.12345678m);
        using OwnedVariant ovHighPrec = OwnedVariant.FromDecimal(highPrec);
        Assert.True(varParam.TryBindValue(*ovHighPrec.Pointer, ctx, out BoundSourceParameter? boundVarDec, out _));
        Assert.Equal(VarType.Decimal, boundVarDec!.TransferVarType);
        Assert.Equal(highPrec, boundVarDec.DecimalValue);

        // Malformed VT_DECIMAL with Scale > 28 rejects cleanly with ACE 3464 (no ArgumentOutOfRangeException/OverflowException).
        NativeVariant badScaleDec = default;
        byte* badBytes = (byte*)&badScaleDec;
        DecimalLayout dl = TargetDeclarations.WindowsX64.Decimal;
        badBytes[dl.ScaleOffset] = 29;
        badBytes[dl.SignOffset] = 0;
        *(uint*)(badBytes + dl.High32Offset) = 0;
        *(ulong*)(badBytes + dl.Low64Offset) = 1;
        badScaleDec.Vt = (ushort)VarType.Decimal;
        Assert.False(decParam.TryBindValue(badScaleDec, ctx, out _, out SqlFailure? badScaleFail));
        Assert.Equal(3464, badScaleFail!.Number);

        // TimePrecision == 0 never reads localValue.Double on a VT_BSTR (which aliases the 64-bit BSTR pointer).
        var dt0Param = new SourceParameterBinding(
            1,
            "@dt0",
            new SourceSqlTypeDescriptor("DATE", 91, TimePrecision: 0),
            VarType.Date,
            NativeTypes.DateTime,
            VarType.Date,
            TimePrecision: 0);
        using OwnedVariant bstrVal = OwnedVariant.FromText("2026-12-17");
        Assert.False(dt0Param.TryBindValue(*bstrVal.Pointer, ctx, out _, out SqlFailure? bstrDtFail));
        Assert.Equal(3464, bstrDtFail!.Number);
        Assert.Null(bstrDtFail.NotModelled);

        // SourceSqlType.TimePrecision == 0 fallback when binding.TimePrecision is null still guards fractional VT_DATE.
        var dt0FromSqlType = new SourceParameterBinding(
            2,
            "@dt0Sql",
            new SourceSqlTypeDescriptor("DATE", 91, TimePrecision: 0),
            VarType.Date,
            NativeTypes.DateTime,
            VarType.Date,
            TimePrecision: null);
        var fracDate = new NativeVariant { Vt = (ushort)VarType.Date, Double = 46174.25 };
        Assert.False(dt0FromSqlType.TryBindValue(fracDate, ctx, out _, out SqlFailure? fracDateFail));
        Assert.Equal("NotModelled.LinkedSource.SubDayTimePrecisionTruncation", fracDateFail!.NotModelled);
    }

    [Fact]
    public void Bundle1_PushdownEquivalence_GroupBy_Having_OrderBy_And_DemandDescriptorFromSelect()
    {
        // II-14 §17 (F-170, T-PLAT-32, r-enc-link/pushdown-link-vs-local):
        // EvaluateSelect and DemandDescriptor.FromSelect capture and inspect GROUP BY, HAVING, and ORDER BY.
        var db = new SqlFixture(REncLinkLinkedSha);
        string dbCollation = db.Context.SortOrderIdentity ?? "1033/1";

        using SourceBinding matchingNative = CreateLinkedNativeBinding(dbCollation, db.Context.Ansi92Like, db.Context.Lcid);
        using SourceBinding mismatchedCollationNative = CreateLinkedNativeBinding("1031/1", db.Context.Ansi92Like, db.Context.Lcid);
        using SourceBinding noErrorOrderNative = new(
            bindingGeneration: 1,
            SourceAdapterFamily.NativeAccess,
            "native-access-adapter",
            "src.accdb#SRC",
            1,
            1,
            1,
            matchingNative.Capabilities with
            {
                Filter = matchingNative.Capabilities.Filter with { PreservesShortCircuitAndErrorOrder = false },
                Projection = matchingNative.Capabilities.Projection with { QualifiedConversionLcids = new HashSet<uint>() },
            },
            matchingNative.Schema);

        // 1. Text column ONLY in GROUP BY (projected expression is Count(ID)): mismatched collation MUST refuse pushdown!
        using (BoundSelect? grpText = BoundSelect.Prepare("SELECT Count(ID) FROM L GROUP BY V", db, out SqlFailure? f))
        {
            Assert.Null(f);
            DemandDescriptor demand = DemandDescriptor.FromSelect(grpText!);
            Assert.NotNull(demand.GroupBySyntaxes);
            Assert.Single(demand.GroupBySyntaxes!);
            Assert.NotNull(demand.GroupByBounds);
            Assert.Single(demand.GroupByBounds!);

            CandidateProof matched = PushdownEquivalenceChecker.EvaluateSelect(grpText!, matchingNative);
            Assert.Equal(CandidateProofKind.ExactDelegation, matched.Kind);

            CandidateProof mismatched = PushdownEquivalenceChecker.EvaluateSelect(grpText!, mismatchedCollationNative);
            Assert.Equal(CandidateProofKind.LocalOnly, mismatched.Kind);
            Assert.Contains(PushdownDiscriminator.CollationMismatch, mismatched.RejectedDiscriminators);
        }

        // 2. Text comparison ONLY in HAVING: mismatched collation MUST refuse pushdown; matching native delegates!
        using (BoundSelect? havingText = BoundSelect.Prepare("SELECT ID FROM L GROUP BY ID HAVING Max(V) = 'a'", db, out SqlFailure? f))
        {
            Assert.Null(f);
            DemandDescriptor demand = DemandDescriptor.FromSelect(havingText!);
            Assert.NotNull(demand.HavingSyntax);
            Assert.NotNull(demand.HavingBound);

            CandidateProof matched = PushdownEquivalenceChecker.EvaluateSelect(havingText!, matchingNative);
            Assert.Equal(CandidateProofKind.ExactDelegation, matched.Kind);

            CandidateProof mismatched = PushdownEquivalenceChecker.EvaluateSelect(havingText!, mismatchedCollationNative);
            Assert.Equal(CandidateProofKind.LocalOnly, mismatched.Kind);
            Assert.Contains(PushdownDiscriminator.CollationMismatch, mismatched.RejectedDiscriminators);
        }

        // 3. Domain / host function in GROUP BY, HAVING, and ORDER BY MUST be rejected with HostFunctionNonDelegable (F-170(e)).
        using (BoundSelect? grpDomain = BoundSelect.Prepare("SELECT Count(ID) FROM L GROUP BY DLookup('V', 'L')", db, out SqlFailure? f))
        {
            Assert.Null(f);
            CandidateProof proof = PushdownEquivalenceChecker.EvaluateSelect(grpDomain!, matchingNative);
            Assert.Equal(CandidateProofKind.LocalOnly, proof.Kind);
            Assert.Contains(PushdownDiscriminator.HostFunctionNonDelegable, proof.RejectedDiscriminators);
        }

        using (BoundSelect? havingDomain = BoundSelect.Prepare("SELECT ID FROM L GROUP BY ID HAVING DLookup('V', 'L') = 'a'", db, out SqlFailure? f))
        {
            Assert.Null(f);
            CandidateProof proof = PushdownEquivalenceChecker.EvaluateSelect(havingDomain!, matchingNative);
            Assert.Equal(CandidateProofKind.LocalOnly, proof.Kind);
            Assert.Contains(PushdownDiscriminator.HostFunctionNonDelegable, proof.RejectedDiscriminators);
        }

        using (BoundSelect? orderDomain = BoundSelect.Prepare("SELECT ID FROM L ORDER BY DLookup('V', 'L')", db, out SqlFailure? f))
        {
            Assert.Null(f);
            CandidateProof proof = PushdownEquivalenceChecker.EvaluateSelect(orderDomain!, matchingNative);
            Assert.Equal(CandidateProofKind.LocalOnly, proof.Kind);
            Assert.Contains(PushdownDiscriminator.HostFunctionNonDelegable, proof.RejectedDiscriminators);
        }

        // 4. Conversion (F-170(d)) in GROUP BY and erroring division (F-170(b)) in HAVING stay local when unproven.
        using (BoundSelect? grpConv = BoundSelect.Prepare("SELECT Count(ID) FROM L GROUP BY CStr(ID)", db, out SqlFailure? f))
        {
            Assert.Null(f);
            CandidateProof proof = PushdownEquivalenceChecker.EvaluateSelect(grpConv!, noErrorOrderNative);
            Assert.Equal(CandidateProofKind.LocalOnly, proof.Kind);
            Assert.Contains(PushdownDiscriminator.TextConversionLocaleOrPrecision, proof.RejectedDiscriminators);
        }

        using (BoundSelect? havingDiv = BoundSelect.Prepare("SELECT ID FROM L GROUP BY ID HAVING ID <> 0 AND 1 / ID > 0", db, out SqlFailure? f))
        {
            Assert.Null(f);
            CandidateProof proof = PushdownEquivalenceChecker.EvaluateSelect(havingDiv!, noErrorOrderNative);
            Assert.Equal(CandidateProofKind.LocalOnly, proof.Kind);
            Assert.Contains(PushdownDiscriminator.ExpressionDemandAndErrorOrder, proof.RejectedDiscriminators);
        }

        // 5. Unsupported native column type referenced inside aggregate arguments (HAVING Max(V) / SELECT Max(V))
        // MUST be caught via DemandDescriptor.AggregateArgumentBounds.
        using SourceBinding onlyLongNative = new(
            bindingGeneration: 1,
            SourceAdapterFamily.NativeAccess,
            "native-access-adapter",
            "src.accdb#SRC",
            1,
            1,
            1,
            matchingNative.Capabilities with
            {
                Filter = matchingNative.Capabilities.Filter with
                {
                    SupportedNativeTypes = new HashSet<byte> { NativeTypes.Long },
                },
            },
            matchingNative.Schema);

        using (BoundSelect? havingAggUnsupported = BoundSelect.Prepare("SELECT ID FROM L GROUP BY ID HAVING Max(V) > ''", db, out SqlFailure? f))
        {
            Assert.Null(f);
            DemandDescriptor demand = DemandDescriptor.FromSelect(havingAggUnsupported!);
            Assert.NotNull(demand.AggregateArgumentBounds);
            Assert.Single(demand.AggregateArgumentBounds!);

            CandidateProof proof = PushdownEquivalenceChecker.EvaluateSelect(havingAggUnsupported!, onlyLongNative);
            Assert.Equal(CandidateProofKind.LocalOnly, proof.Kind);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, proof.RejectedDiscriminators);
        }

        using (BoundSelect? selectAggUnsupported = BoundSelect.Prepare("SELECT Max(V) FROM L", db, out SqlFailure? f))
        {
            Assert.Null(f);
            CandidateProof proof = PushdownEquivalenceChecker.EvaluateSelect(selectAggUnsupported!, onlyLongNative);
            Assert.Equal(CandidateProofKind.LocalOnly, proof.Kind);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, proof.RejectedDiscriminators);
        }
    }

    [Fact]
    public void Bundle1_MultiParticipantOutcomeLedger_NestedRollback_ScopesToInnerLevelAndNeverTurnsRolledBackIntoAllCommitted()
    {
        // II-14 §18 (T-PLAT-34): nested transaction rollback scopes to participants enlisted/submitted at the
        // rolled-back level, preserves outer-level participants, and never reports AllCommitted when rolled-back work exists.
        var ws1 = new SourceSessionKey(SourceAdapterFamily.NativeAccess, "src.accdb", isolateOdbcTrans: false, "ws1", "admin");
        var ws2 = new SourceSessionKey(SourceAdapterFamily.NativeAccess, "src2.accdb", isolateOdbcTrans: false, "ws1", "admin");

        // Case 1: Outer participant stays untouched during inner RollbackAll, then rolls back on outer RollbackAll.
        using (var localTxn = new TransactionCoordinator(new LockerId(10)))
        using (SourceBinding nativeBinding = CreateLinkedNativeBinding("1033/1", ansi92Like: false, lcid: 1033))
        {
            var ledger = new MultiParticipantOutcomeLedger(localTxn);
            ledger.EnlistParticipant("pOuter", nativeBinding, ws1);

            Assert.True(ledger.TryBeginTransaction(out SqlFailure? f1), f1?.ToString());
            Assert.Equal(1, ledger.NestingDepth);
            ledger.MarkSubmitted("pOuter", acceptedOperationId: 101, provisionalRowsAffected: 1);

            Assert.True(ledger.TryBeginTransaction(out SqlFailure? f2), f2?.ToString());
            Assert.Equal(2, ledger.NestingDepth);
            ledger.EnlistParticipant("pInner", nativeBinding, ws2);
            ledger.MarkSubmitted("pInner", acceptedOperationId: 202, provisionalRowsAffected: 1);

            var innerRolled = new List<string>();
            MultiParticipantLedgerReceipt innerRb = ledger.RollbackAll(id =>
            {
                innerRolled.Add(id);
                return true;
            });

            Assert.Equal(1, ledger.NestingDepth);
            Assert.Equal(["pInner"], innerRolled);
            Assert.Equal(MultiParticipantCommitOutcome.AllRolledBack, innerRb.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.SubmittedWithAcceptedIdentity, innerRb.LinkedParticipants[0].Outcome);
            Assert.Equal(SourceParticipantOutcome.Succeeded, innerRb.LinkedParticipants[1].Outcome);

            var outerRolled = new List<string>();
            MultiParticipantLedgerReceipt outerRb = ledger.RollbackAll(id =>
            {
                outerRolled.Add(id);
                return true;
            });

            Assert.Equal(0, ledger.NestingDepth);
            Assert.Equal(["pOuter"], outerRolled);
            Assert.Equal(MultiParticipantCommitOutcome.AllRolledBack, outerRb.OverallOutcome);
        }

        // Case 2: Inner participant rolled back at depth 2, outer participant commits at depth 1 -> SettleCommit MUST NOT return AllCommitted.
        using (var localTxn = new TransactionCoordinator(new LockerId(11)))
        using (SourceBinding nativeBinding = CreateLinkedNativeBinding("1033/1", ansi92Like: false, lcid: 1033))
        {
            var ledger = new MultiParticipantOutcomeLedger(localTxn);
            ledger.EnlistParticipant("pOuter", nativeBinding, ws1);
            Assert.True(ledger.TryBeginTransaction(out _));
            ledger.MarkSubmitted("pOuter", acceptedOperationId: 301, provisionalRowsAffected: 1);

            Assert.True(ledger.TryBeginTransaction(out _));
            ledger.EnlistParticipant("pInner", nativeBinding, ws2);
            ledger.MarkSubmitted("pInner", acceptedOperationId: 302, provisionalRowsAffected: 1);

            MultiParticipantLedgerReceipt innerRb = ledger.RollbackAll(_ => true);
            Assert.Equal(MultiParticipantCommitOutcome.AllRolledBack, innerRb.OverallOutcome);

            ledger.RecordCommitSuccess("pOuter", rowsAffected: 1);
            MultiParticipantLedgerReceipt outerCommit = ledger.SettleCommit();
            Assert.Equal(MultiParticipantCommitOutcome.PartialOrMixedOutcome, outerCommit.OverallOutcome);
            Assert.Equal(0, ledger.NestingDepth);
        }

        // Case 3: Outer participant already committed at depth 1 is NOT degraded to FailedWithKnownEffect by inner level-2 rollback.
        using (SourceBinding nativeBinding = CreateLinkedNativeBinding("1033/1", ansi92Like: false, lcid: 1033))
        {
            var ledger = new MultiParticipantOutcomeLedger();
            ledger.EnlistParticipant("pOuter", nativeBinding, ws1);
            Assert.True(ledger.TryBeginTransaction(out _));
            ledger.MarkSubmitted("pOuter", acceptedOperationId: 401, provisionalRowsAffected: 1);
            ledger.RecordCommitSuccess("pOuter", rowsAffected: 1);

            Assert.True(ledger.TryBeginTransaction(out _));
            ledger.EnlistParticipant("pInner", nativeBinding, ws2);
            ledger.MarkSubmitted("pInner", acceptedOperationId: 402, provisionalRowsAffected: 1);

            MultiParticipantLedgerReceipt innerRb = ledger.RollbackAll(_ => true);
            Assert.Equal(MultiParticipantCommitOutcome.AllRolledBack, innerRb.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.Succeeded, innerRb.LinkedParticipants[0].Outcome);
        }

        // Case 4: Empty inner level rollback leaves outer participant untouched so outer commit still settles AllCommitted.
        using (var localTxn = new TransactionCoordinator(new LockerId(12)))
        using (SourceBinding nativeBinding = CreateLinkedNativeBinding("1033/1", ansi92Like: false, lcid: 1033))
        {
            var ledger = new MultiParticipantOutcomeLedger(localTxn);
            ledger.EnlistParticipant("pOuter", nativeBinding, ws1);
            Assert.True(ledger.TryBeginTransaction(out _));
            ledger.MarkSubmitted("pOuter", acceptedOperationId: 501, provisionalRowsAffected: 1);

            Assert.True(ledger.TryBeginTransaction(out _));
            var rolledIds = new List<string>();
            MultiParticipantLedgerReceipt innerRb = ledger.RollbackAll(id =>
            {
                rolledIds.Add(id);
                return true;
            });
            Assert.Empty(rolledIds);
            Assert.Equal(MultiParticipantCommitOutcome.AllRolledBack, innerRb.OverallOutcome);

            ledger.RecordCommitSuccess("pOuter", rowsAffected: 1);
            MultiParticipantLedgerReceipt outerCommit = ledger.SettleCommit();
            Assert.Equal(MultiParticipantCommitOutcome.AllCommitted, outerCommit.OverallOutcome);
        }
    }

    // =================================================================================================================
    // Bundle 2: BUG-CRB-064 (SelectValues BSTR/SAFEARRAY/COM UAF safety + DomainEvaluator divergences)
    // =================================================================================================================

    [Fact]
    public unsafe void Bundle2_SelectValues_PreservesNullAndOddByteBstr_AndDeepCopiesMultiDimArraysAndComInterfaces()
    {
        // 1. Null BSTR (Pointer == 0) stays null rather than allocating an empty BSTR (II-02 §3, T-INT-36).
        var nullBstr = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = 0 };
        NativeVariant nullCopy = SelectValues.Copy(nullBstr);
        Assert.Equal((ushort)VarType.Bstr, nullCopy.Vt);
        Assert.Equal((nint)0, nullCopy.Pointer);
        SelectValues.Clear(ref nullCopy);
        Assert.Equal((ushort)VarType.Empty, nullCopy.Vt);

        // 2. Empty allocated BSTR allocates a distinct non-null empty copy.
        nint emptySrcPtr = Bstrs.FromBytes([]);
        var emptySrc = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = emptySrcPtr };
        NativeVariant emptyCopy = SelectValues.Copy(emptySrc);
        try
        {
            Assert.NotEqual((nint)0, emptyCopy.Pointer);
            Assert.NotEqual(emptySrcPtr, emptyCopy.Pointer);
            Assert.Empty(Bstrs.Bytes(emptyCopy.Pointer).ToArray());
        }
        finally
        {
            SelectValues.Clear(ref emptySrc);
            SelectValues.Clear(ref emptyCopy);
        }

        // 3. Odd-byte BSTR payload (StrConv(..., 128), T-INT-35/36) survives byte-for-byte across Copy and original Clear.
        byte[] oddPayload = [0x41, 0x42, 0x43];
        var oddSrc = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = Bstrs.FromBytes(oddPayload) };
        NativeVariant oddCopy = SelectValues.Copy(oddSrc);
        SelectValues.Clear(ref oddSrc);
        try
        {
            Assert.Equal((ushort)VarType.Bstr, oddCopy.Vt);
            Assert.Equal(oddPayload, Bstrs.Bytes(oddCopy.Pointer).ToArray());
        }
        finally
        {
            SelectValues.Clear(ref oddCopy);
        }

        // 4. Multi-dimensional 2-D VT_ARRAY | VT_UI1 copies cleanly without throwing and stays independent of source.
        nint sa2d = SafeArrays.Create(VarType.UI1, (0, 2), (1, 3));
        byte fill = 10;
        for (int r = 0; r < 2; r++)
        {
            for (int c = 1; c <= 3; c++)
            {
                *(byte*)SafeArrays.ElementPointer(sa2d, r, c) = fill++;
            }
        }
        var sa2dSrc = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = sa2d };
        NativeVariant sa2dCopy = SelectValues.Copy(sa2dSrc);
        SelectValues.Clear(ref sa2dSrc);
        try
        {
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), sa2dCopy.Vt);
            Assert.NotEqual((nint)0, sa2dCopy.Pointer);
            Assert.Equal([(0, 2), (1, 3)], SafeArrays.Shape(sa2dCopy.Pointer));
            byte expected = 10;
            for (int r = 0; r < 2; r++)
            {
                for (int c = 1; c <= 3; c++)
                {
                    Assert.Equal(expected++, *(byte*)SafeArrays.ElementPointer(sa2dCopy.Pointer, r, c));
                }
            }
        }
        finally
        {
            SelectValues.Clear(ref sa2dCopy);
        }

        // 5. Direct VT_UNKNOWN and VT_DISPATCH ref-count cleanly through Automation VariantCopy / VariantClear.
        using (var comObj = new RefCountedComObject())
        {
            Assert.Equal(1, comObj.RefCount);
            var unkSrc = new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = comObj.Pointer };
            NativeVariant unkCopy = SelectValues.Copy(unkSrc);
            Assert.Equal(2, comObj.RefCount);
            SelectValues.Clear(ref unkCopy);
            Assert.Equal(1, comObj.RefCount);

            var dispSrc = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = comObj.Pointer };
            NativeVariant dispCopy = SelectValues.Copy(dispSrc);
            Assert.Equal(2, comObj.RefCount);
            SelectValues.Clear(ref dispCopy);
            Assert.Equal(1, comObj.RefCount);
        }

        // 6. General VT_ARRAY | VT_VARIANT holding a BSTR and VT_UNKNOWN deep-copies and destroys without UAF or ref leak.
        using (var innerCom = new RefCountedComObject())
        {
            nint varArr = SafeArrays.Create(VarType.Variant, (0, 2));
            var elem0 = (NativeVariant*)SafeArrays.ElementPointer(varArr, 0);
            elem0->Vt = (ushort)VarType.Bstr;
            elem0->Pointer = Bstrs.FromBytes("hi"u8);

            var elem1 = (NativeVariant*)SafeArrays.ElementPointer(varArr, 1);
            // Transfer one AddRef'd reference into the SAFEARRAY element.
            innerCom.AddRefManual();
            elem1->Vt = (ushort)VarType.Unknown;
            elem1->Pointer = innerCom.Pointer;
            Assert.Equal(2, innerCom.RefCount);

            var arrSrc = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.Variant), Pointer = varArr };
            NativeVariant arrCopy = SelectValues.Copy(arrSrc);
            Assert.NotEqual(arrSrc.Pointer, arrCopy.Pointer);
            Assert.Equal(3, innerCom.RefCount);

            // Clearing source destroys original SAFEARRAY and releases its ref (3 -> 2), leaving copy completely live!
            SelectValues.Clear(ref arrSrc);
            Assert.Equal(2, innerCom.RefCount);
            try
            {
                var copiedElem0 = (NativeVariant*)SafeArrays.ElementPointer(arrCopy.Pointer, 0);
                Assert.Equal((ushort)VarType.Bstr, copiedElem0->Vt);
                Assert.Equal("hi"u8.ToArray(), Bstrs.Bytes(copiedElem0->Pointer).ToArray());

                var copiedElem1 = (NativeVariant*)SafeArrays.ElementPointer(arrCopy.Pointer, 1);
                Assert.Equal((ushort)VarType.Unknown, copiedElem1->Vt);
                Assert.Equal(innerCom.Pointer, copiedElem1->Pointer);
            }
            finally
            {
                SelectValues.Clear(ref arrCopy);
            }
            Assert.Equal(1, innerCom.RefCount);
        }

        // 7. VT_BYREF | VT_I4 copies indirectly to by-value VT_I4; Clear on borrowed VT_BYREF | VT_BSTR does not free referent.
        int targetInt = 77;
        var byRefInt = new NativeVariant { Vt = (ushort)(VarType.ByRef | VarType.I4), Pointer = (nint)(&targetInt) };
        NativeVariant derefCopy = SelectValues.Copy(byRefInt);
        Assert.Equal((ushort)VarType.I4, derefCopy.Vt);
        Assert.Equal(77, (int)derefCopy.Int64);
        SelectValues.Clear(ref derefCopy);

        nint ownedBstr = Bstrs.FromBytes("keep"u8);
        try
        {
            var borrowedByRefBstr = new NativeVariant { Vt = (ushort)(VarType.ByRef | VarType.Bstr), Pointer = (nint)(&ownedBstr) };
            SelectValues.Clear(ref borrowedByRefBstr);
            Assert.Equal((ushort)VarType.Empty, borrowedByRefBstr.Vt);
            Assert.Equal("keep"u8.ToArray(), Bstrs.Bytes(ownedBstr).ToArray());
        }
        finally
        {
            Bstrs.Free(ownedBstr);
        }

        // 8. Empty VT_RECORD (null pvRecord/pRecInfo) clears safely via Automation VariantClear without leaking or throwing.
        var emptyRecord = new NativeVariant { Vt = (ushort)VarType.Record };
        SelectValues.Clear(ref emptyRecord);
        Assert.Equal((ushort)VarType.Empty, emptyRecord.Vt);
    }

    [Fact]
    public void Bundle2_DomainEvaluator_AggregateDLookup_BracketTable_Ansi92_CriteriaTruthiness_And_Feff()
    {
        // II-10 §27 (R-EXPR-1, r-def-expr-sql/expr-domain-criteria-and-failures #98, #147, #154):
        // Aggregate DLookup supports tables containing ']' without re-parsing SQL, preserves Ansi92Like,
        // and evaluates criteria using TryIsTruthy (matching ScanAndAggregate).
        ISqlDatabase baseDb = new SqlFixture(RQ52AccdbSha);
        ISqlDatabase bracketDb = new AliasedDomainDatabase(baseDb, "Tbl]Bracket", "Items", ansi92Like: false);
        ISqlDatabase ansiBracketDb = new AliasedDomainDatabase(baseDb, "Tbl]Bracket", "Items", ansi92Like: true);

        Assert.Equal("6", ReadSingleText(bracketDb, "SELECT DLookup('Count(*)', 'Tbl]Bracket') FROM Groups WHERE Gid = 1"));
        Assert.Equal("3", ReadSingleText(bracketDb, "SELECT DLookup('Count(*)', 'Tbl]Bracket', 'Cat = ''A''') FROM Groups WHERE Gid = 1"));

        // Ansi92Like propagation inside DLookup('Count(*)', ...).
        Assert.Equal("1", ReadSingleText(bracketDb, "SELECT DLookup('Count(*)', 'Tbl]Bracket', 'Name LIKE ''A*''') FROM Groups WHERE Gid = 1"));
        Assert.Equal("0", ReadSingleText(bracketDb, "SELECT DLookup('Count(*)', 'Tbl]Bracket', 'Name LIKE ''A%''') FROM Groups WHERE Gid = 1"));
        Assert.Equal("1", ReadSingleText(ansiBracketDb, "SELECT DLookup('Count(*)', 'Tbl]Bracket', 'Name LIKE ''A%''') FROM Groups WHERE Gid = 1"));
        Assert.Equal("0", ReadSingleText(ansiBracketDb, "SELECT DLookup('Count(*)', 'Tbl]Bracket', 'Name LIKE ''A*''') FROM Groups WHERE Gid = 1"));

        // Criteria truthiness parity with ScanAndAggregate: Double non-zero/zero, 'True'/'False', invalid text -> 3464.
        Assert.Equal("6", ReadSingleText(bracketDb, "SELECT DLookup('Count(*)', 'Items', '1.5') FROM Groups WHERE Gid = 1"));
        Assert.Equal("0", ReadSingleText(bracketDb, "SELECT DLookup('Count(*)', 'Items', '0.0') FROM Groups WHERE Gid = 1"));
        Assert.Equal("6", ReadSingleText(bracketDb, "SELECT DLookup('Count(*)', 'Items', '''True''') FROM Groups WHERE Gid = 1"));
        Assert.Equal("0", ReadSingleText(bracketDb, "SELECT DLookup('Count(*)', 'Items', '''False''') FROM Groups WHERE Gid = 1"));
        AssertOpenAce(bracketDb, "SELECT DLookup('Count(*)', 'Items', '''notabool''') FROM Groups WHERE Gid = 1", 3464);

        // r-q2-wire/feff-compare-copy #22: domain criteria reads raw stored Text (QueryTextRoundTrip = false)
        // while domain result expression projects with QueryTextRoundTrip = true.
        using var feffDb = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE W (ID LONG CONSTRAINT PK_W PRIMARY KEY, T TEXT(255))", feffDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, T) VALUES (1, ChrW(65279))", feffDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, T) VALUES (2, ChrW(65279) & 'ab')", feffDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, T) VALUES (3, ChrW(65279) & ChrW(8364))", feffDb).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO W (ID, T) VALUES (4, 'ab')", feffDb).Succeeded);

        // Raw stored Len(T) = 2 matches rows 3 and 4 only (row 2 is '\uFEFFab', raw length 3).
        Assert.Equal(2, ReadSingleInt(feffDb, "SELECT DCount('*', 'W', 'Len(T) = 2')"));
        Assert.Equal("2", ReadSingleText(feffDb, "SELECT DLookup('Count(*)', 'W', 'Len(T) = 2')"));
        // Projected expression on row 2 still applies QueryTextRoundTrip = true -> Len(T) = 2.
        Assert.Equal("2", ReadSingleText(feffDb, "SELECT DLookup('Len(T)', 'W', 'ID = 2')"));
    }

    [Fact]
    public void Bundle2_DomainEvaluator_NonBareStaticTextMemoZeroRows_BareGuidDMinDMax_And_DCountOverflow()
    {
        // 1. Static Text / Memo expressions in DSum / DAvg / DStDev / DMin fail consistently even when 0 rows match
        // (II-10 §27, r-q52-ddl-make-domain/domain-null-empty-errors-dao-accdb, r-def-expr-sql/expr-domain-aggregate-values).
        var db = new SqlFixture(RQ52AccdbSha);

        AssertOpenAce(db, "SELECT DSum('Name & ''''', 'Items', '1 = 0') FROM Groups WHERE Gid = 1", 3464);
        AssertOpenAce(db, "SELECT DAvg('CStr(Qty)', 'Items', '1 = 0') FROM Groups WHERE Gid = 1", 3464);
        AssertOpenAce(db, "SELECT DSum('''abc''', 'EmptyTbl') FROM Groups WHERE Gid = 1", 3464);
        // r-q129-expr-funcs/domain-functions-core-{accdb,mdb} (ty_DStDev_CTxtNum, ty_DStDev_CTxt):
        // DStDev evaluates Text row-by-row via CDbl (Null on 0 rows, 3464 on non-numeric text rows).
        AssertSingleNull(db, "SELECT DStDev('UCase(Name)', 'Items', '1 = 0') FROM Groups WHERE Gid = 1");
        AssertOpenAce(db, "SELECT DStDev('UCase(Name)', 'Items') FROM Groups WHERE Gid = 1", 3464);

        // r-expr-1b/meta-memo-functions: UCase(Memo) and Left(Memo, 5) statically produce DAO Field.Type 10 (Text),
        // so DSum/DAvg fail 3464 even on 0 matching rows while DMin returns Null; bare/parenthesized Memo still
        // refuses NotModelled.DomainMemoAggregate on 0 rows.
        AssertOpenAce(db, "SELECT DSum('UCase(Descr)', 'Items', '1 = 0') FROM Groups WHERE Gid = 1", 3464);
        AssertOpenAce(db, "SELECT DAvg('Left(Descr, 5)', 'Items', '1 = 0') FROM Groups WHERE Gid = 1", 3464);
        AssertSingleNull(db, "SELECT DMin('UCase(Descr)', 'Items', '1 = 0') FROM Groups WHERE Gid = 1");
        AssertOpenNotModelled(db, "SELECT DSum('(Descr)', 'Items', '1 = 0') FROM Groups WHERE Gid = 1", "NotModelled.DomainMemoAggregate");
        AssertOpenAce(db, "SELECT DMin('Descr', 'Items', '1 = 0') FROM Groups WHERE Gid = 1", 3115);

        // Numeric non-bare expression on 0 rows still yields Null cleanly.
        AssertSingleNull(db, "SELECT DSum('Qty * 2', 'Items', '1 = 0') FROM Groups WHERE Gid = 1");

        // Mixed-arm IIf / CVar / nested DLookup where InnerMatchesDao == false MUST NOT false-positive with 3464.
        Assert.Equal(105.0, ReadSingleDouble(db, "SELECT DSum('CVar(Qty)', 'Items') FROM Groups WHERE Gid = 1"), 12);
        Assert.Equal(105.0, ReadSingleDouble(db, "SELECT DSum('IIf(Qty > 0, Qty, ''x'')', 'Items', 'Qty > 0') FROM Groups WHERE Gid = 1"), 12);
        Assert.Equal(60.0, ReadSingleDouble(db, "SELECT DSum('DLookup(''Qty'', ''Items'', ''ID = 1'')', 'Items') FROM Groups WHERE Gid = 1"), 12);

        // 2. Bare GUID column binds in domain functions (allowBareGuid: true) and ranks via TryCompareGuid
        // matching SQL Min(U)/Max(U) (r-q54-excl-ddl-ix-cmd/field-meta-and-lockwait-accdb; ScalarCodecs.GuidTextOrder).
        using var guidDb = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE G (ID LONG CONSTRAINT PK_G PRIMARY KEY, U GUID)", guidDb).Succeeded);
        // ScalarCodecs.GuidTextOrder orders big-endian Data1, Data2, Data3, then Data4:
        //   gMin (00000001-...) < gMid (88888888-...) < gMax (FFFFFFFF-...).
        const string gMin = "{guid {00000001-0000-0000-0000-000000000003}}";
        const string gMid = "{guid {88888888-0000-0000-0000-000000000002}}";
        const string gMax = "{guid {FFFFFFFF-0000-0000-0000-000000000001}}";
        Assert.True(ActionExecutor.Execute($"INSERT INTO G (ID, U) VALUES (1, {gMid})", guidDb).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO G (ID, U) VALUES (2, {gMax})", guidDb).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO G (ID, U) VALUES (3, {gMin})", guidDb).Succeeded);

        const string gMinBare = "{00000001-0000-0000-0000-000000000003}";
        const string gMidBare = "{88888888-0000-0000-0000-000000000002}";
        const string gMaxBare = "{FFFFFFFF-0000-0000-0000-000000000001}";
        Assert.Equal(3, ReadSingleInt(guidDb, "SELECT DCount('U', 'G')"));
        Assert.Equal(gMidBare, ReadSingleText(guidDb, "SELECT DLookup('U', 'G', 'ID = 1')"), ignoreCase: true);
        Assert.Equal(gMin, ReadSingleText(guidDb, "SELECT Min(U) FROM G"), ignoreCase: true);
        Assert.Equal(gMax, ReadSingleText(guidDb, "SELECT Max(U) FROM G"), ignoreCase: true);
        Assert.Equal(gMinBare, ReadSingleText(guidDb, "SELECT DMin('U', 'G')"), ignoreCase: true);
        Assert.Equal(gMaxBare, ReadSingleText(guidDb, "SELECT DMax('U', 'G')"), ignoreCase: true);

        // Arithmetic DSum/DAvg over bare GUID stay NotModelled.DomainGuidAggregate;
        // DStDev over GUID fails ACE 3600 ("Aggregation expressions cannot use GUIDs.", r-q129 ty_DStDev_CGuid).
        AssertOpenNotModelled(guidDb, "SELECT DSum('U', 'G', '1 = 0')", "NotModelled.DomainGuidAggregate");
        AssertOpenNotModelled(guidDb, "SELECT DAvg('U', 'G')", "NotModelled.DomainGuidAggregate");
        AssertOpenAce(guidDb, "SELECT DStDev('U', 'G', '1 = 0')", 3600);

        // 3. DCount Int32 overflow guard rejects > int.MaxValue with ACE 6 (Overflow) rather than silent wrap.
        Assert.True(DomainEvaluator.TryMakeDCountResult(int.MaxValue, site: 0, out NativeVariant maxOk, out ExpressionFailure? okFail));
        Assert.Null(okFail);
        Assert.Equal((ushort)VarType.I4, maxOk.Vt);
        Assert.Equal(int.MaxValue, (int)maxOk.Int64);

        Assert.False(DomainEvaluator.TryMakeDCountResult((long)int.MaxValue + 1L, site: 0, out _, out ExpressionFailure? overFail));
        Assert.NotNull(overFail);
        Assert.Equal(AceError.Overflow, overFail!.Number);

        Assert.False(DomainEvaluator.TryMakeDCountResult(-1L, site: 0, out _, out ExpressionFailure? negFail));
        Assert.NotNull(negFail);
        Assert.Equal(AceError.Overflow, negFail!.Number);
    }

    // =================================================================================================================
    // Helpers
    // =================================================================================================================

    private static SourceBinding CreateLinkedNativeBinding(string collationIdentity, bool ansi92Like, uint lcid)
    {
        var schema = new SourceSchema(
            schemaGeneration: 1,
            sourceTableName: "SRC",
            columns:
            [
                new SourceColumnSchema(1, "ID", new SourceSqlTypeDescriptor("INTEGER", 4, Nullable: false), NativeTypes.Long, VarType.I4),
                new SourceColumnSchema(2, "V", new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 255), NativeTypes.Text, VarType.Bstr, CollationIdentity: collationIdentity),
                new SourceColumnSchema(3, "D", new SourceSqlTypeDescriptor("DOUBLE", 8), NativeTypes.Double, VarType.R8),
                new SourceColumnSchema(4, "N", new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 50), NativeTypes.Text, VarType.Bstr, CollationIdentity: collationIdentity),
            ]);
        return new SourceBinding(
            bindingGeneration: 1,
            SourceAdapterFamily.NativeAccess,
            "native-access-adapter",
            "src.accdb#SRC",
            sourceIncarnation: 1,
            sessionIncarnation: 1,
            definitionGeneration: 1,
            SourceCapabilities.NativeAccess(1, collationIdentity, ansi92Like, lcid),
            schema);
    }

    private sealed class StubHostAuthority(bool latchHeld) : ILinkedSourceHostAuthority
    {
        public string AuthorityIdentity => "test-host";
        public bool IsEngineLatchHeld => latchHeld;
        public SourceCredentialLease? AcquireCredentialLease(LinkDefinition link, out SqlFailure? failure)
        {
            failure = null;
            return null;
        }
    }

    private sealed class StubAdapterProvider : ILinkedSourceAdapterProvider
    {
        public SourceAdapterFamily Family => SourceAdapterFamily.Odbc;
        public string AdapterIdentity => "stub-odbc";
        public bool TryResolveAndInspectSchema(
            LinkDefinition link,
            SourceCredentialLease? credentialLease,
            out string? resolvedSourceIdentity,
            out long sourceIncarnation,
            out long sessionIncarnation,
            out SourceCapabilities? capabilities,
            out SourceSchema? schema,
            out SqlFailure? failure)
        {
            resolvedSourceIdentity = null;
            sourceIncarnation = 0;
            sessionIncarnation = 0;
            capabilities = null;
            schema = null;
            failure = SqlFailure.Open(SqlPhase.Open, "NotModelled.Stub", "stub");
            return false;
        }
    }

    private sealed class AliasedDomainDatabase(ISqlDatabase inner, string aliasName, string realName, bool ansi92Like) : ISqlDatabase
    {
        public ExpressionContext Context { get; } = ansi92Like ? inner.Context.WithAnsi92Like(true) : inner.Context;

        public TableDefinition? Table(string name) =>
            string.Equals(name, aliasName, StringComparison.OrdinalIgnoreCase)
                ? inner.Table(realName)
                : inner.Table(name);

        public bool IsQuery(string name) => inner.IsQuery(name);
        public string? SavedSelectSql(string name) => inner.SavedSelectSql(name);
        public RowReader? OpenRows(TableDefinition table, out string? failure) => inner.OpenRows(table, out failure);
        public IndexNavigator? OpenIndex(TableDefinition table, PhysicalIndex index, out string? failure) => inner.OpenIndex(table, index, out failure);
    }

    /// <summary>Minimal pinned unmanaged IUnknown/IDispatch vtable for deterministic ref-count testing.</summary>
    private sealed unsafe class RefCountedComObject : IDisposable
    {
        private readonly nint* _vtable;
        private readonly ComInstance* _instance;
        private bool _disposed;

        [StructLayout(LayoutKind.Sequential)]
        private struct ComInstance
        {
            public nint* Vtable;
            public int RefCount;
        }

        public RefCountedComObject()
        {
            _vtable = (nint*)NativeMemory.AllocZeroed(3, (nuint)sizeof(nint));
            _vtable[0] = (nint)(delegate* unmanaged<nint, nint, nint*, int>)&QueryInterface;
            _vtable[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRef;
            _vtable[2] = (nint)(delegate* unmanaged<nint, uint>)&Release;

            _instance = (ComInstance*)NativeMemory.AllocZeroed(1, (nuint)sizeof(ComInstance));
            _instance->Vtable = _vtable;
            _instance->RefCount = 1;
        }

        public nint Pointer => (nint)_instance;

        public int RefCount => Volatile.Read(ref _instance->RefCount);

        public void AddRefManual() => Interlocked.Increment(ref _instance->RefCount);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            NativeMemory.Free(_instance);
            NativeMemory.Free(_vtable);
        }

        [UnmanagedCallersOnly]
        private static int QueryInterface(nint self, nint riid, nint* ppv)
        {
            if (ppv is not null)
            {
                *ppv = 0;
            }
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        [UnmanagedCallersOnly]
        private static uint AddRef(nint self)
        {
            var inst = (ComInstance*)self;
            return (uint)Interlocked.Increment(ref inst->RefCount);
        }

        [UnmanagedCallersOnly]
        private static uint Release(nint self)
        {
            var inst = (ComInstance*)self;
            return (uint)Interlocked.Decrement(ref inst->RefCount);
        }
    }

    private static unsafe string ReadSingleText(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.False(cur!.Eof);
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
        Assert.Equal((ushort)VarType.Bstr, v.Vt);
        return Bstrs.Chars(v.Pointer).ToString();
    }

    private static double ReadSingleDouble(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.False(cur!.Eof);
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
        Assert.Equal((ushort)VarType.R8, v.Vt);
        return v.Double;
    }

    private static int ReadSingleInt(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.False(cur!.Eof);
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
        Assert.Equal((ushort)VarType.I4, v.Vt);
        return (int)v.Int64;
    }

    private static void AssertSingleNull(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.False(cur!.Eof);
        Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
        Assert.Equal((ushort)VarType.Null, v.Vt);
    }

    private static void AssertOpenAce(ISqlDatabase db, string sql, int number)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(cur);
        Assert.NotNull(openFail);
        Assert.Equal(number, openFail!.Number);
    }

    private static void AssertOpenNotModelled(ISqlDatabase db, string sql, string notModelled)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? openFail);
        Assert.Null(cur);
        Assert.NotNull(openFail);
        Assert.Equal(notModelled, openFail!.NotModelled);
    }
}
