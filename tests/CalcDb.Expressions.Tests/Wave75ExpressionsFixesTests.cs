using System.Runtime.InteropServices;

using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 75 expression &amp; host-extension regression tests (<c>BUG-CRB-132</c>, <c>BUG-CRB-123</c>, and Wave 74 Part C follow-ups):
/// <list type="bullet">
///   <item>Parameterized <see cref="HostMemberKind.PropertyGet"/> admission in <c>BoundExpression</c> &amp; <c>DomainCallPlan</c>
///     while keeping 0-arg <c>Prop()</c> rejected as <see cref="SandboxAdmissionCause.BindingTypeFailure"/>.</item>
///   <item>Atomic <see cref="HostFunctionRegistry.RegisterBatch"/> (intra-batch duplicate checks, mid-batch <c>Retain</c> failure,
///     and non-destructive <c>replaceExisting: true</c> failure).</item>
///   <item>ACCDB <c>DATETIME2</c> carrier guards in <c>IIf</c>, <c>Switch</c>, <c>Choose</c>, <c>LIKE</c>, and
///     <see cref="ExpressionRuleBinder.BindDefault"/> (<c>NotModelled.ExtendedDateTimeClockDefault</c>).</item>
///   <item><see cref="SubqueryBinding.IsExtendedDateTime"/> propagation through <c>Op.Subquery</c> / value-returning <c>Op.SubqueryWithLeft</c>.</item>
///   <item>Opt-in derived/slot <c>GUID</c> admission (<see cref="SlotBinding.AllowBareGuid"/>) and <c>IsGuidFieldNode</c>.</item>
///   <item>Calculated-column subquery forms reaching ACE <c>3859</c> via <c>CompileCalculated</c>.</item>
///   <item><see cref="HostResolutionStatus.WrongMemberKind"/> mapped to <see cref="SandboxAdmissionCause.BindingTypeFailure"/>
///     across <c>Builder.Field</c>, <c>BindHostNamespaceOrProperty</c>, and <c>BindHostCall</c>.</item>
///   <item>Wave 74 follow-ups: <c>_active.Lcid</c> passed into <c>ScalarFormat.Format*</c> / <c>WeekdayName</c> / <c>MonthName</c>
///     and atomic <see cref="ExpressionContext.NextRndState"/> in <c>EvalRnd</c>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave75ExpressionsFixesTests
{
    [DllImport("kernel32.dll")]
    private static extern uint GetUserDefaultLCID();

    private static uint ActiveUserLcid() =>
        OperatingSystem.IsWindows() ? GetUserDefaultLCID() : 1033u;

    private static ExpressionContext QueryContext(uint? lcid = null)
    {
        uint effective = lcid ?? ActiveUserLcid();
        return new(
            effective,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Query,
            OperatingSystem.IsWindows() ? WindowsTextCollation.For(effective) : PortableTextCollation.For(effective));
    }

    // -------------------------------------------------------------------------
    // 1. Parameterized PropertyGet & WrongMemberKind -> BindingTypeFailure
    // -------------------------------------------------------------------------

    [Fact]
    public void Parameterized_PropertyGet_admits_arguments_and_propagates_DomainCallPlan_portability_while_0arg_call_fails_BindingTypeFailure()
    {
        using var registry = new HostFunctionRegistry();
        var itemInvoker = new DelegateInvoker("Host.Props", req =>
        {
            Assert.Equal(HostMemberKind.PropertyGet, req.MemberKind);
            int sum = 0;
            for (int i = 0; i < req.Arguments.Count; i++)
            {
                NativeVariant arg = req.Arguments[i].ReadBorrowedVariant();
                if (arg.Vt == (ushort)VarType.I4)
                {
                    sum += (int)arg.Int64;
                }
                else if (arg.Vt == (ushort)VarType.I2)
                {
                    sum += (short)arg.Int64;
                }
            }
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(sum * 10));
        });
        var variadicInvoker = new DelegateInvoker("Host.Props", req =>
        {
            Assert.Equal(HostMemberKind.PropertyGet, req.MemberKind);
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(req.Arguments.Count));
        });
        var zeroArgPropInvoker = new DelegateInvoker("Host.Props", _ =>
            HostInvokeOutcome.Success(OwnedVariant.FromInt32(42)));
        var fnInvoker = new DelegateInvoker("Host.Props", req =>
        {
            Assert.Equal(HostMemberKind.Function, req.MemberKind);
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(99));
        });

        _ = registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostItem",
            ProviderIdentity = "Host.Props",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            MemberKind = HostMemberKind.PropertyGet,
            ArgumentContracts =
            [
                ArgumentContract.ByValTyped("index", 0, VarType.I4),
                ArgumentContract.OptionalTyped("offset", 1, VarType.I4, 0),
            ],
            PolicyCapabilityIdentity = "dna.host.props.hostitem",
            InvokerOwner = itemInvoker,
        });
        _ = registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostLookup",
            ProviderIdentity = "Host.Props",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            MemberKind = HostMemberKind.PropertyGet,
            ArgumentContracts = [ArgumentContract.ByValVariant("args", 0)],
            IsVariadic = true,
            PolicyCapabilityIdentity = "dna.host.props.hostlookup",
            InvokerOwner = variadicInvoker,
        });
        _ = registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostVersion",
            ProviderIdentity = "Host.Props",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            MemberKind = HostMemberKind.PropertyGet,
            ArgumentContracts = [],
            PolicyCapabilityIdentity = "dna.host.props.hostversion",
            InvokerOwner = zeroArgPropInvoker,
        });
        _ = registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostFunc",
            ProviderIdentity = "Host.Props",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            MemberKind = HostMemberKind.Function,
            ArgumentContracts = [ArgumentContract.ByValTyped("x", 0, VarType.I4)],
            PolicyCapabilityIdentity = "dna.host.props.hostfunc",
            InvokerOwner = fnInvoker,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.props.*"]));
        var hostOptIn = ExpressionHostContext.OptInDnaHost(registry, publisher);
        var hostEval = ExpressionHostContext.AccessApplicationEval(registry, publisher);
        var schema = new ParameterlessSchema();
        ExpressionContext ctx = QueryContext();

        // Parameterized PropertyGet with 1 and 2 arguments binds & passes all arguments (not forced to 0).
        using (BoundExpression? expr1 = BoundExpression.Compile("HostItem(3)", schema, ctx, hostOptIn, out ExpressionFailure? f1, out SandboxAdmissionCause c1))
        {
            Assert.Null(f1);
            Assert.Equal(SandboxAdmissionCause.Allowed, c1);
            Assert.True(expr1!.Evaluate(EmptyRow.Instance), expr1.LastFailure?.ToString());
            Assert.Equal(30, (int)expr1.Value.Int64);
        }
        using (BoundExpression? expr2 = BoundExpression.Compile("HostItem(3, 4)", schema, ctx, hostOptIn, out ExpressionFailure? f2, out SandboxAdmissionCause c2))
        {
            Assert.Null(f2);
            Assert.Equal(SandboxAdmissionCause.Allowed, c2);
            Assert.True(expr2!.Evaluate(EmptyRow.Instance), expr2.LastFailure?.ToString());
            Assert.Equal(70, (int)expr2.Value.Int64);
        }

        // Variadic PropertyGet passes all supplied arguments.
        using (BoundExpression? varExpr = BoundExpression.Compile("HostLookup(1, 2, 3)", schema, ctx, hostOptIn, out ExpressionFailure? fv, out SandboxAdmissionCause cv))
        {
            Assert.Null(fv);
            Assert.Equal(SandboxAdmissionCause.Allowed, cv);
            Assert.True(varExpr!.Evaluate(EmptyRow.Instance), varExpr.LastFailure?.ToString());
            Assert.Equal(3, (int)varExpr.Value.Int64);
        }

        // Bare 0-arg PropertyGet still succeeds.
        using (BoundExpression? bareProp = BoundExpression.Compile("HostVersion", schema, ctx, hostOptIn, out ExpressionFailure? fbp, out SandboxAdmissionCause cbp))
        {
            Assert.Null(fbp);
            Assert.Equal(SandboxAdmissionCause.Allowed, cbp);
            Assert.True(bareProp!.Evaluate(EmptyRow.Instance), bareProp.LastFailure?.ToString());
            Assert.Equal(42, (int)bareProp.Value.Int64);
        }

        // 0-arg call syntax on PropertyGet (both parameterized and 0-arg) stays rejected as WrongMemberKind -> BindingTypeFailure.
        using (BoundExpression? bad0 = BoundExpression.Compile("HostItem()", schema, ctx, hostOptIn, out ExpressionFailure? fb0, out SandboxAdmissionCause cb0))
        {
            Assert.Null(bad0);
            Assert.NotNull(fb0);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, cb0);
        }
        using (BoundExpression? badVer0 = BoundExpression.Compile("HostVersion()", schema, ctx, hostOptIn, out ExpressionFailure? fbv0, out SandboxAdmissionCause cbv0))
        {
            Assert.Null(badVer0);
            Assert.NotNull(fbv0);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, cbv0);
        }
        using (BoundExpression? badVer1 = BoundExpression.Compile("HostVersion(1)", schema, ctx, hostOptIn, out ExpressionFailure? fbv1, out SandboxAdmissionCause cbv1))
        {
            Assert.Null(badVer1);
            Assert.NotNull(fbv1);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, cbv1);
        }

        // WrongMemberKind across Builder.Field (AllowImplicitSqlParameters == true) and BindHostNamespaceOrProperty (AllowImplicitSqlParameters == false):
        // bare Function name must fail BindingTypeFailure and NEVER silently degrade to a Null implicit SQL parameter.
        using (BoundExpression? bareFnOptIn = BoundExpression.Compile("HostFunc", schema, ctx, hostOptIn, out ExpressionFailure? fbf1, out SandboxAdmissionCause cbf1))
        {
            Assert.Null(bareFnOptIn);
            Assert.NotNull(fbf1);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, cbf1);
        }
        using (BoundExpression? bareFnEval = BoundExpression.Compile("HostFunc", schema, ctx, hostEval, out ExpressionFailure? fbf2, out SandboxAdmissionCause cbf2))
        {
            Assert.Null(bareFnEval);
            Assert.NotNull(fbf2);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, cbf2);
        }

        // DomainCallPlan resolves parameterized PropertyGet inside domain fragments and propagates non-portable dependencies.
        var dbBinding = new DomainDatabaseBinding("db-test", "ws-test", 1, HostExpressionRoute.OptInDnaHost);
        bool okPlan = DomainCallPlan.TryCreate(
            DomainFunction.DLookup,
            "owner",
            dbBinding,
            "HostItem(2)",
            "T",
            "HostLookup(1, 2) > 0",
            ExpressionUse.Query,
            hostOptIn,
            catalogSource: null,
            out DomainCallPlan? plan,
            out ExpressionFailure? planFail,
            out SandboxAdmissionCause planCause);
        Assert.True(okPlan, planFail?.ToString());
        Assert.Equal(SandboxAdmissionCause.Allowed, planCause);
        Assert.NotNull(plan);
        using (plan)
        {
            Assert.Contains(plan!.FunctionDependencies, d => d.CanonicalName == "HostItem");
            Assert.Contains(plan.FunctionDependencies, d => d.CanonicalName == "HostLookup");
            Assert.True(plan.Portability.IsNonPortable);
        }
    }

    // -------------------------------------------------------------------------
    // 2. HostFunctionRegistry.RegisterBatch atomicity
    // -------------------------------------------------------------------------

    [Fact]
    public void HostFunctionRegistry_RegisterBatch_is_atomic_on_duplicate_keys_conflicts_and_midbatch_Retain_failure()
    {
        using var registry = new HostFunctionRegistry();
        var origA = new CountingInvoker("P.Orig");
        var origB = new CountingInvoker("P.Orig");

        FunctionDescriptor dA = registry.Register(MakeReg("FnA", "P.Orig", origA));
        FunctionDescriptor dB = registry.Register(MakeReg("FnB", "P.Orig", origB));
        long genBefore = registry.BindingGeneration;
        Assert.Equal(1, origA.ActiveRetains);
        Assert.Equal(1, origB.ActiveRetains);

        // 1. Intra-batch duplicate key with replaceExisting: true fails BEFORE displacing existing FnA.
        var dup1 = new CountingInvoker("P.New");
        var dup2 = new CountingInvoker("P.New");
        Assert.Throws<InvalidOperationException>(() => registry.RegisterBatch(
            [MakeReg("FnA", "P.New", dup1), MakeReg("fna", "P.New", dup2)],
            replaceExisting: true));
        Assert.Equal(0, dup1.RetainCalls);
        Assert.Equal(0, dup2.RetainCalls);
        Assert.Equal(1, origA.ActiveRetains);
        Assert.Equal(genBefore, registry.BindingGeneration);
        Assert.True(registry.IsDescriptorCurrent(dA, registry.RegistryIncarnation, out _, out _));

        // 2. Mid-batch Retain() failure on item 2 with replaceExisting: true leaves existing FnA intact and releases item 1.
        var okNew = new CountingInvoker("P.New");
        var failingNew = new CountingInvoker("P.New", throwOnRetain: true);
        Assert.Throws<InvalidOperationException>(() => registry.RegisterBatch(
            [MakeReg("FnA", "P.New", okNew), MakeReg("FnB", "P.New", failingNew)],
            replaceExisting: true));
        Assert.Equal(1, okNew.RetainCalls);
        Assert.Equal(0, okNew.ActiveRetains);
        Assert.Equal(1, origA.ActiveRetains);
        Assert.Equal(1, origB.ActiveRetains);
        Assert.Equal(genBefore, registry.BindingGeneration);
        Assert.True(registry.IsDescriptorCurrent(dA, registry.RegistryIncarnation, out _, out _));
        Assert.True(registry.IsDescriptorCurrent(dB, registry.RegistryIncarnation, out _, out _));

        // 3. Conflict with existing entry when replaceExisting: false leaves FnC unregistered and FnB intact.
        var newC = new CountingInvoker("P.New");
        var conflictB = new CountingInvoker("P.New");
        Assert.Throws<InvalidOperationException>(() => registry.RegisterBatch(
            [MakeReg("FnC", "P.New", newC), MakeReg("FnB", "P.New", conflictB)],
            replaceExisting: false));
        Assert.Equal(0, newC.ActiveRetains);
        Assert.Equal(0, conflictB.ActiveRetains);
        Assert.Equal(2, registry.GetRegisteredDescriptors().Count);
        Assert.Equal(genBefore, registry.BindingGeneration);

        // 4. Valid replaceExisting: true batch atomically replaces FnA + adds FnC, releasing displaced origA outside _sync.
        var repA = new CountingInvoker("P.New");
        var addC = new CountingInvoker("P.New");
        IReadOnlyList<FunctionDescriptor> installed = registry.RegisterBatch(
            [MakeReg("FnA", "P.New", repA), MakeReg("FnC", "P.New", addC)],
            replaceExisting: true);
        Assert.Equal(2, installed.Count);
        Assert.Equal(0, origA.ActiveRetains);
        Assert.Equal(1, origB.ActiveRetains);
        Assert.Equal(1, repA.ActiveRetains);
        Assert.Equal(1, addC.ActiveRetains);
        Assert.Equal(genBefore + 1, registry.BindingGeneration);
        Assert.False(registry.IsDescriptorCurrent(dA, registry.RegistryIncarnation, out _, out _));
        Assert.True(registry.IsDescriptorCurrent(installed[0], registry.RegistryIncarnation, out _, out _));
    }

    // -------------------------------------------------------------------------
    // 3. ACCDB DATETIME2 carrier guards in IIf, Switch, Choose, LIKE & BindDefault
    // -------------------------------------------------------------------------

    [Fact]
    public void ExtendedDateTime_slot_refuses_IIf_Switch_Choose_Like_and_BindDefault_without_leaking_UI1_Array()
    {
        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-03-05 13:45:01.1234567", out ExtendedDateTimeValue dtVal));
        byte[] encodedDt2 = ExtendedDateTimeCodec.Encode(dtVal, ExtendedDateTimeWriteMode.SqlInsert);

        nint dt2Array = SafeArrays.Create(VarType.UI1, (0, encodedDt2.Length));
        encodedDt2.CopyTo(new Span<byte>(SafeArrays.ElementPointer(dt2Array, 0), encodedDt2.Length));
        using OwnedVariant dt2Variant = OwnedVariant.TakeArray(dt2Array, VarType.UI1);

        var schema = new SingleSlotSchema(
            "D",
            new SlotBinding(0, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true),
            extraSlotName: "P",
            extraSlot: new SlotBinding(1, VarType.Bstr, StaticType.Value, OperandOrigin.Field));
        ExpressionContext ctx = QueryContext();

        using OwnedVariant pat = OwnedVariant.FromText("2026*");
        var nonNullRow = new TwoSlotRow(*dt2Variant.Pointer, *pat.Pointer);
        var nullRow = new TwoSlotRow(new NativeVariant { Vt = (ushort)VarType.Null }, *pat.Pointer);

        // IIf, Switch, Choose refuse explicitly as NotModelled.ExtendedDateTimeCondition on both non-Null and Null DATETIME2.
        foreach (string exprText in new[] { "IIf(D, 1, 2)", "Switch(D, 1, True, 2)", "Choose(D, 'a', 'b')" })
        {
            using BoundExpression? expr = BoundExpression.Compile(exprText, schema, ctx, out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.NotNull(expr);

            Assert.False(expr!.Evaluate(nonNullRow));
            Assert.Equal("NotModelled.ExtendedDateTimeCondition", expr.LastFailure?.NotModelled);
            Assert.DoesNotContain("UI1", expr.LastFailure!.Message, StringComparison.OrdinalIgnoreCase);

            Assert.False(expr.Evaluate(nullRow));
            Assert.Equal("NotModelled.ExtendedDateTimeCondition", expr.LastFailure?.NotModelled);
        }

        // LIKE (constant pattern, runtime pattern, and DATETIME2 as pattern) refuses explicitly as NotModelled.ExtendedDateTimeLike.
        foreach (string likeExpr in new[] { "D Like '2026*'", "D Like P", "P Like D" })
        {
            using BoundExpression? expr = BoundExpression.Compile(likeExpr, schema, ctx, out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.NotNull(expr);

            Assert.False(expr!.Evaluate(nonNullRow));
            Assert.Equal("NotModelled.ExtendedDateTimeLike", expr.LastFailure?.NotModelled);

            Assert.False(expr.Evaluate(nullRow));
            Assert.Equal("NotModelled.ExtendedDateTimeLike", expr.LastFailure?.NotModelled);
        }

        // ExpressionRuleBinder.BindDefault classifies NativeTypes.ExtendedDateTime explicitly as NotModelled.ExtendedDateTimeClockDefault.
        var dt2Col = new ColumnDescriptor
        {
            Ordinal = 0,
            Name = "ExtD",
            TypeCode = NativeTypes.ExtendedDateTime,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = 0,
            Flags = 0x03,
            ExtendedFlags = 0,
            FixedOffset = 0,
            IsFixed = true,
            Length = 42,
        };
        var longCol = new ColumnDescriptor
        {
            Ordinal = 1,
            Name = "N",
            TypeCode = NativeTypes.Long,
            PhysicalNumber = 1,
            VariableIndex = 0,
            ColumnId = 1,
            TypeInfo = 0,
            Flags = 0x03,
            ExtendedFlags = 0,
            FixedOffset = 42,
            IsFixed = true,
            Length = 4,
        };
        var intCol = new ColumnDescriptor
        {
            Ordinal = 2,
            Name = "S",
            TypeCode = NativeTypes.Integer,
            PhysicalNumber = 2,
            VariableIndex = 0,
            ColumnId = 2,
            TypeInfo = 0,
            Flags = 0x03,
            ExtendedFlags = 0,
            FixedOffset = 46,
            IsFixed = true,
            Length = 2,
        };
        TableDefinition table = MakeMinimalTable(dt2Col, longCol, intCol);
        var binder = new ExpressionRuleBinder(ctx);

        // evidence/r-q129-expr-funcs/func-availability-contexts-accdb (after_dt2_now_def):
        // Now() in DefaultValue is admitted on DATETIME2.
        using IFieldDefault? dt2Def = binder.BindDefault(table, dt2Col, "Now()", out string? dt2NotAdmitted);
        Assert.NotNull(dt2Def);
        Assert.Null(dt2NotAdmitted);

        // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 188..190, 230..231) &
        // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 153..203):
        // Now() in DefaultValue binds on Long and Integer, while unprobed Byte stays NotModelled.Function.
        using IFieldDefault? longDef = binder.BindDefault(table, longCol, "Now()", out string? longNotAdmitted);
        Assert.NotNull(longDef);
        Assert.Null(longNotAdmitted);

        using IFieldDefault? intDef = binder.BindDefault(table, intCol, "Now()", out string? intNotAdmitted);
        Assert.NotNull(intDef);
        Assert.Null(intNotAdmitted);

        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 198..209):
        // Now() binds on Byte and overflows 6 on Sample; unrecorded Binary stays NotModelled.Function.
        ColumnDescriptor byteCol = intCol with { Name = "B", TypeCode = NativeTypes.Byte, Length = 1 };
        using (IFieldDefault? byteDef = binder.BindDefault(table, byteCol, "Now()", out string? byteNotAdmitted))
        {
            Assert.NotNull(byteDef);
            Assert.Null(byteNotAdmitted);
            Assert.False(byteDef!.Sample(out _, out string? sampleFail));
            Assert.Contains("Overflow", sampleFail, StringComparison.Ordinal);
        }

        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (clk_bin_date, clk_ole_now):
        // Binary admits Now() default binding and samples 8 little-endian OA Date bytes.
        ColumnDescriptor binCol = intCol with { Name = "Bin", TypeCode = NativeTypes.Binary, Length = 8 };
        using IFieldDefault? binDef = binder.BindDefault(table, binCol, "Now()", out string? binNotAdmitted);
        Assert.NotNull(binDef);
        Assert.Null(binNotAdmitted);
        Assert.True(binDef!.Sample(out NativeVariant bv, out string? binSampleErr), binSampleErr);
        Assert.Equal((ushort)(VarType.Array | VarType.UI1), bv.Vt);
    }

    // -------------------------------------------------------------------------
    // 4. SubqueryBinding.IsExtendedDateTime propagation
    // -------------------------------------------------------------------------

    [Fact]
    public void SubqueryBinding_IsExtendedDateTime_propagates_ExtendedDateTimeTag_on_Op_Subquery_and_value_SubqueryWithLeft()
    {
        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-03-05 13:45:01.1234567", out ExtendedDateTimeValue dtVal));
        byte[] encodedDt2 = ExtendedDateTimeCodec.Encode(dtVal, ExtendedDateTimeWriteMode.SqlInsert);

        var schema = new SubqueryTestSchema(isBooleanResult: false, isExtendedDateTime: true);
        ExpressionContext ctx = QueryContext();
        var row = new SubqueryDt2Row(encodedDt2);

        // Op.Subquery: Year((SELECT D FROM T)) decodes the 42-byte DATETIME2 carrier using ExtendedDateTimeTag.
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("Year((SELECT D FROM T))", StubSubqueryParser))
        {
            Assert.Null(syn.Failure);
            using BoundExpression? expr = BoundExpression.Bind(syn, schema, ctx, out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.True(expr!.Evaluate(row), expr.LastFailure?.ToString());
            Assert.Equal((short)2026, (short)expr.Value.Int64);
        }

        // Op.Subquery chronological comparison against ISO string literal.
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("(SELECT D FROM T) = '2026-03-05 13:45:01.1234567'", StubSubqueryParser))
        {
            Assert.Null(syn.Failure);
            using BoundExpression? expr = BoundExpression.Bind(syn, schema, ctx, out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.True(expr!.Evaluate(row), expr.LastFailure?.ToString());
            Assert.Equal((short)-1, (short)expr.Value.Int64);
        }

        // Op.Subquery into IIf refuses as NotModelled.ExtendedDateTimeCondition (proving tag survived).
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("IIf((SELECT D FROM T), 1, 0)", StubSubqueryParser))
        {
            Assert.Null(syn.Failure);
            using BoundExpression? expr = BoundExpression.Bind(syn, schema, ctx, out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.False(expr!.Evaluate(row));
            Assert.Equal("NotModelled.ExtendedDateTimeCondition", expr.LastFailure?.NotModelled);
        }

        // Value-returning Op.SubqueryWithLeft (IsBooleanResult: false, IsExtendedDateTime: true) also sets ExtendedDateTimeTag.
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("Year(1 IN (SELECT D FROM T))", StubSubqueryParser))
        {
            Assert.Null(syn.Failure);
            using BoundExpression? expr = BoundExpression.Bind(syn, schema, ctx, out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.True(expr!.Evaluate(row), expr.LastFailure?.ToString());
            Assert.Equal((short)2026, (short)expr.Value.Int64);
        }

        // Boolean Op.SubqueryWithLeft (IsBooleanResult: true) does NOT tag a Boolean result as ExtendedDateTime.
        var boolSchema = new SubqueryTestSchema(isBooleanResult: true, isExtendedDateTime: true);
        var boolRow = new SubqueryBoolRow(-1);
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("IIf(1 IN (SELECT D FROM T), 11, 22)", StubSubqueryParser))
        {
            Assert.Null(syn.Failure);
            using BoundExpression? expr = BoundExpression.Bind(syn, boolSchema, ctx, out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.True(expr!.Evaluate(boolRow), expr.LastFailure?.ToString());
            Assert.Equal(11, (int)expr.Value.Int64);
        }
    }

    // -------------------------------------------------------------------------
    // 5. Derived/slot GUID admission (SlotBinding.AllowBareGuid + IsGuidFieldNode)
    // -------------------------------------------------------------------------

    [Fact]
    public void Derived_slot_Guid_honors_AllowBareGuid_and_IsGuidFieldNode_for_Guid_literal_comparison()
    {
        const string guidText = "{guid {00112233-4455-6677-8899-AABBCCDDEEFF}}";
        using OwnedVariant guidVal = OwnedVariant.FromText(guidText);
        var row = new TwoSlotRow(*guidVal.Pointer, default);
        ExpressionContext ctx = QueryContext();

        var optedInSchema = new SingleSlotSchema(
            "G",
            new SlotBinding(0, VarType.Bstr, StaticType.Value, OperandOrigin.Derived, IsGuid: true, AllowBareGuid: true));
        var defaultRefusedSchema = new SingleSlotSchema(
            "G",
            new SlotBinding(0, VarType.Bstr, StaticType.Value, OperandOrigin.Derived, IsGuid: true));

        // 1. AllowBareGuid: true + allowBareGuid: true succeeds and preserves ValueIsGuid on non-Null (false on Null, matching LoadField).
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("G"))
        {
            using BoundExpression? expr = BoundExpression.Bind(syn.Root!, optedInSchema, ctx, allowBareBinary: false, out ExpressionFailure? bf, allowBareGuid: true);
            Assert.Null(bf);
            Assert.NotNull(expr);
            Assert.True(expr!.Evaluate(row), expr.LastFailure?.ToString());
            Assert.True(expr.ValueIsGuid);
            Assert.Equal(guidText, new string(Bstrs.Chars(expr.Value.Pointer)));

            var nullGuidRow = new TwoSlotRow(new NativeVariant { Vt = (ushort)VarType.Null }, default);
            Assert.True(expr.Evaluate(nullGuidRow), expr.LastFailure?.ToString());
            Assert.False(expr.ValueIsGuid);
        }

        // 2. AllowBareGuid: true + allowBareGuid: false stays refused as NotModelled.FieldType.
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("G"))
        {
            using BoundExpression? expr = BoundExpression.Bind(syn.Root!, optedInSchema, ctx, allowBareBinary: false, out ExpressionFailure? bf, allowBareGuid: false);
            Assert.Null(expr);
            Assert.Equal("NotModelled.FieldType", bf?.NotModelled);
        }

        // 3. AllowBareGuid: false (default) + allowBareGuid: true stays refused as NotModelled.FieldType (preserves unprobed SQL derived GUID refusal).
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("G"))
        {
            using BoundExpression? expr = BoundExpression.Bind(syn.Root!, defaultRefusedSchema, ctx, allowBareBinary: false, out ExpressionFailure? bf, allowBareGuid: true);
            Assert.Null(expr);
            Assert.Equal("NotModelled.FieldType", bf?.NotModelled);
        }

        // 4. IsGuidFieldNode recognizes AllowBareGuid: true GUID slots in equality/inequality against {guid {...}} literal.
        using (BoundExpression? eqExpr = BoundExpression.Compile($"G = {guidText}", optedInSchema, ctx, out ExpressionFailure? bfEq))
        {
            Assert.Null(bfEq);
            Assert.True(eqExpr!.Evaluate(row), eqExpr.LastFailure?.ToString());
            Assert.Equal((short)-1, (short)eqExpr.Value.Int64);
        }
        using (BoundExpression? neExpr = BoundExpression.Compile("G <> {guid {11111111-2222-3333-4444-555555555555}}", optedInSchema, ctx, out ExpressionFailure? bfNe))
        {
            Assert.Null(bfNe);
            Assert.True(neExpr!.Evaluate(row), neExpr.LastFailure?.ToString());
            Assert.Equal((short)-1, (short)neExpr.Value.Int64);
        }
    }

    // -------------------------------------------------------------------------
    // 6. Calculated-column subquery forms reach ACE 3859
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("(SELECT 1 FROM T)")]
    [InlineData("[A] + (SELECT 1 FROM T)")]
    [InlineData("EXISTS (SELECT 1 FROM T)")]
    [InlineData("[A] IN (SELECT ID FROM T)")]
    [InlineData("[A] NOT IN (SELECT ID FROM T)")]
    [InlineData("[A] = ANY (SELECT ID FROM T)")]
    [InlineData("[A] > ALL (SELECT ID FROM T)")]
    [InlineData("(SELECT ')' FROM T WHERE [X] = '(a)')")]
    public void Calculated_column_subquery_forms_reach_ACE_3859_instead_of_NotModelled_Subquery(string expression)
    {
        var aCol = new ColumnDescriptor
        {
            Ordinal = 0,
            Name = "A",
            TypeCode = NativeTypes.Long,
            PhysicalNumber = 0,
            VariableIndex = 0,
            ColumnId = 0,
            TypeInfo = 0,
            Flags = 0x03,
            ExtendedFlags = 0,
            FixedOffset = 0,
            IsFixed = true,
            Length = 4,
        };
        var calcCol = new ColumnDescriptor
        {
            Ordinal = 1,
            Name = "C",
            TypeCode = NativeTypes.Long,
            PhysicalNumber = 1,
            VariableIndex = 0,
            ColumnId = 1,
            TypeInfo = 0,
            Flags = 0x02,
            ExtendedFlags = 0xC0,
            FixedOffset = 0,
            IsFixed = false,
            Length = 39,
            CalculatedResultType = NativeTypes.Long,
        };
        TableDefinition table = MakeMinimalTable(aCol, calcCol);
        var binder = new ExpressionRuleBinder(QueryContext());

        using ICalculatedExpression? bound = binder.BindCalculated(table, calcCol, expression, admissionOnly: true, out CalculatedBindStatus status, out string? detail);
        Assert.Null(bound);
        Assert.Equal(CalculatedBindStatus.Disallowed, status);
        Assert.NotNull(detail);
        Assert.DoesNotContain("NotModelled", detail, StringComparison.OrdinalIgnoreCase);

        // Standalone non-calculated ExpressionSyntax.Parse still keeps subqueries as NotModelled.Subquery.
        using ExpressionSyntax plain = ExpressionSyntax.Parse(expression);
        Assert.Null(plain.Root);
        Assert.Equal("NotModelled.Subquery", plain.Failure?.NotModelled);
    }

    // -------------------------------------------------------------------------
    // 7. Wave 74 Part C follow-ups: LCID guard on Format*/WeekdayName/MonthName & atomic EvalRnd
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Format(1234.5, '0.00')")]
    [InlineData("Format$(1234.5, '0.00')")]
    [InlineData("FormatNumber(1234.5, 2)")]
    [InlineData("FormatCurrency(1234.5, 2)")]
    [InlineData("FormatPercent(0.25, 0)")]
    [InlineData("FormatDateTime(#2026-03-05#, 2)")]
    [InlineData("WeekdayName(1)")]
    [InlineData("MonthName(1)")]
    public void PartC_format_and_date_name_functions_forward_ExpressionContext_Lcid_to_ScalarFormat(string expression)
    {
        uint active = ActiveUserLcid();
        // Off Windows, StandIns profiles common Western LCIDs (1031, 1036, ...), so use unprofiled 0x0411 (ja-JP).
        uint mismatched = OperatingSystem.IsWindows()
            ? (active == 1031u ? 1036u : 1031u)
            : 0x0411u;
        ExpressionContext mismatchCtx = QueryContext(mismatched);

        using BoundExpression? expr = BoundExpression.Compile(expression, new ParameterlessSchema(), mismatchCtx, out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(expr);
        Assert.False(expr!.Evaluate(EmptyRow.Instance));
        Assert.Equal("NotModelled.Scalar.FormatLocale", expr.LastFailure?.NotModelled);
    }

    [Fact]
    public void EvalRnd_uses_atomic_NextRndState_without_losing_advances_across_concurrent_evaluators()
    {
        ExpressionContext sharedCtx = QueryContext();
        const int threadCount = 4;
        const int stepsPerThread = 64;

        var startBarrier = new ManualResetEventSlim(false);
        var threads = new Thread[threadCount];
        Exception? failure = null;

        for (int t = 0; t < threadCount; t++)
        {
            bool usePositiveArg = (t & 1) == 1;
            threads[t] = new Thread(() =>
            {
                try
                {
                    using BoundExpression? expr = BoundExpression.Compile(
                        usePositiveArg ? "Rnd(1)" : "Rnd()",
                        new ParameterlessSchema(),
                        sharedCtx,
                        out ExpressionFailure? bf);
                    Assert.Null(bf);
                    startBarrier.Wait();
                    for (int i = 0; i < stepsPerThread; i++)
                    {
                        Assert.True(expr!.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
                        Assert.Equal((ushort)VarType.R4, expr.Value.Vt);
                    }
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref failure, ex);
                }
            });
            threads[t].Start();
        }

        startBarrier.Set();
        foreach (Thread th in threads)
        {
            th.Join();
        }
        Assert.Null(failure);

        // Compare final shared state against exact deterministic sequential LCG of threadCount * stepsPerThread steps.
        uint expected = 0x50000u;
        for (int i = 0; i < threadCount * stepsPerThread; i++)
        {
            expected = (uint)(((ulong)expected * 1140671485UL + 12820163UL) & 0xFFFFFFUL);
        }
        Assert.Equal(expected, sharedCtx.GetRndState());
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static FunctionRegistration MakeReg(string name, string provider, IHostInvokerOwner owner) => new()
    {
        CanonicalName = name,
        ProviderIdentity = provider,
        SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
        MemberKind = HostMemberKind.Function,
        PolicyCapabilityIdentity = $"dna.host.{provider.ToLowerInvariant()}.{name.ToLowerInvariant()}",
        InvokerOwner = owner,
    };

    private static TableDefinition MakeMinimalTable(params ColumnDescriptor[] cols) => new()
    {
        FirstPage = 42,
        Segments = [],
        RowCount = 0,
        TableType = 0x4E,
        MaxColumns = cols.Length,
        VariableColumns = cols.Count(c => !c.IsFixed),
        ColumnCount = cols.Length,
        LogicalIndexCount = 0,
        RealIndexCount = 0,
        OwnedMap = default,
        FreeMap = default,
        Columns = cols,
    };

    private static bool StubSubqueryParser(string source, int start, out object? subquery, out int end, out ExpressionFailure? failure)
    {
        int depth = 0;
        for (int i = start; i < source.Length; i++)
        {
            if (source[i] == '(')
            {
                depth++;
            }
            else if (source[i] == ')')
            {
                if (depth == 0)
                {
                    subquery = source[start..i];
                    end = i;
                    failure = null;
                    return true;
                }
                depth--;
            }
        }
        subquery = null;
        end = source.Length;
        failure = ExpressionFailure.Ace(ExpressionPhase.Parse, 3077, ExpressionMessages.MissingParenthesis);
        return false;
    }

    private sealed class ParameterlessSchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }
    }

    private sealed class SingleSlotSchema(string name, SlotBinding binding, string? extraSlotName = null, SlotBinding? extraSlot = null) : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string n, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Name && string.Equals(node.Text, name, StringComparison.OrdinalIgnoreCase))
            {
                return binding;
            }
            if (extraSlotName is not null && extraSlot is { } extra
                && node.Kind == SyntaxKind.Name && string.Equals(node.Text, extraSlotName, StringComparison.OrdinalIgnoreCase))
            {
                return extra;
            }
            return null;
        }
    }

    private sealed class SubqueryTestSchema(bool isBooleanResult, bool isExtendedDateTime) : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }

        public override SubqueryBinding? BindSubquery(SyntaxNode node, OperandContract leftContract, out ExpressionFailure? failure)
        {
            failure = null;
            return new SubqueryBinding(
                Id: 0,
                Declared: isBooleanResult ? VarType.Bool : (VarType.Array | VarType.UI1),
                Type: isBooleanResult ? StaticType.Boolean : StaticType.Value,
                IsBooleanResult: isBooleanResult,
                IsExtendedDateTime: isExtendedDateTime);
        }
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class TwoSlotRow(NativeVariant slot0, NativeVariant slot1) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => slot == 0 ? slot0 : slot1;
    }

    private sealed class SubqueryDt2Row(byte[] payload) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;

        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure)
        {
            nint array = SafeArrays.Create(VarType.UI1, (0, payload.Length));
            payload.CopyTo(new Span<byte>(SafeArrays.ElementPointer(array, 0), payload.Length));
            result = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = array };
            failure = null;
            return true;
        }
    }

    private sealed class SubqueryBoolRow(short boolI2) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;

        public bool EvaluateSubquery(int subqueryId, in NativeVariant leftOperand, out NativeVariant result, out ExpressionFailure? failure)
        {
            result = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = (ushort)boolI2 };
            failure = null;
            return true;
        }
    }

    private sealed class DelegateInvoker(string provider, Func<HostInvokeRequest, HostInvokeOutcome> callback) : IHostInvokerOwner
    {
        public string ProviderIdentity => provider;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;
        public IHostInvokerOwner Retain() => this;
        public HostInvokeOutcome Invoke(HostInvokeRequest request) => callback(request);
        public void Dispose() { }
    }

    private sealed class CountingInvoker(string provider, bool throwOnRetain = false) : IHostInvokerOwner
    {
        private int _retains;
        private int _active;

        public int RetainCalls => Volatile.Read(ref _retains);
        public int ActiveRetains => Volatile.Read(ref _active);

        public string ProviderIdentity => provider;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;

        public IHostInvokerOwner Retain()
        {
            Interlocked.Increment(ref _retains);
            if (throwOnRetain)
            {
                throw new InvalidOperationException("Simulated mid-batch Retain() failure.");
            }
            Interlocked.Increment(ref _active);
            return new RetainedChild(this);
        }

        public HostInvokeOutcome Invoke(HostInvokeRequest request) =>
            HostInvokeOutcome.Success(OwnedVariant.FromInt32(1));

        public void Dispose() { }

        private sealed class RetainedChild(CountingInvoker parent) : IHostInvokerOwner
        {
            private int _disposed;

            public string ProviderIdentity => parent.ProviderIdentity;
            public long ProviderIncarnation => parent.ProviderIncarnation;
            public HostApartmentContext ApartmentContext => parent.ApartmentContext;
            public IHostInvokerOwner Retain() => parent.Retain();
            public HostInvokeOutcome Invoke(HostInvokeRequest request) => parent.Invoke(request);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref parent._active);
                }
            }
        }
    }
}
