using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 117 Track 1 host invocation &amp; optional-default safety tests
/// (<c>W-06/host-extension</c>, <c>II-02 §§3–4</c>, <c>II-10 §§24–26</c>, <c>F-93</c>, <c>F-94</c>,
/// <c>T-INT-35/36</c>, <c>T-EXPR-53..56</c>, <c>R-UDF-1</c>, <c>BUG-CRB-067</c>).
/// </summary>
public sealed unsafe class Wave117HostInvocationSafetyTests
{
    private sealed class InspectingInvoker(Func<HostInvokeRequest, HostInvokeOutcome> handler) : IHostInvokerOwner
    {
        public string ProviderIdentity => "Wave117.Host";
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;
        public object? TypeMetadata => null;
        public IHostInvokerOwner Retain() => this;
        public HostInvokeOutcome Invoke(HostInvokeRequest request) => handler(request);
        public void Dispose() { }
    }

    private static (HostFunctionRegistry Registry, SandboxPolicyPublisher Publisher, HostOperationScope Scope, FunctionDescriptor Descriptor)
        RegisterSingle(string name, ArgumentContract[] contracts, Func<HostInvokeRequest, HostInvokeOutcome> handler)
    {
        var registry = new HostFunctionRegistry();
        var invoker = new InspectingInvoker(handler);
        string cap = $"dna.host.wave117.{name.ToLowerInvariant()}";
        FunctionDescriptor desc = registry.Register(new FunctionRegistration
        {
            CanonicalName = name,
            ProviderIdentity = "Wave117.Host",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = contracts,
            PolicyCapabilityIdentity = cap,
            InvokerOwner = invoker,
        });
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost([cap]));
        var scope = new HostOperationScope();
        return (registry, publisher, scope, desc);
    }

    [Fact]
    public void OptionalDefaultValue_preserves_exact_Com_VarTypes_and_raw_payloads()
    {
        // VT_CY exact scaled 64-bit units (not VT_DECIMAL)
        var cyDef = OptionalDefaultValue.FromCurrency(-123_4567L);
        Assert.Equal(VarType.Currency, cyDef.VarType);
        using (OwnedVariant v = cyDef.ToOwnedVariant())
        {
            Assert.Equal(VarType.Currency, v.Type);
            Assert.Equal(-123_4567L, v.Pointer->Int64);
        }

        // VT_DECIMAL exact 96-bit + scale + negative-zero sign
        var negZeroDec = new DecimalValue(Scale: 3, Negative: true, High32: 0, Low64: 0);
        var decDef = OptionalDefaultValue.FromDecimal(negZeroDec);
        Assert.Equal(VarType.Decimal, decDef.VarType);
        using (OwnedVariant v = decDef.ToOwnedVariant())
        {
            Assert.Equal(VarType.Decimal, v.Type);
            DecimalValue readBack = OwnedVariant.ReadDecimal(*v.Pointer);
            Assert.Equal(negZeroDec, readBack);
            Assert.True(readBack.Negative);
            Assert.Equal((byte)3, readBack.Scale);
        }

        // VT_DATE exact raw IEEE-754 double bits: -0.5 must NOT flip to +0.5, and out-of-range OADate must NOT throw.
        var negHalfDate = OptionalDefaultValue.FromDate(-0.5);
        using (OwnedVariant v = negHalfDate.ToOwnedVariant())
        {
            Assert.Equal(VarType.Date, v.Type);
            Assert.Equal(BitConverter.DoubleToInt64Bits(-0.5), v.Pointer->Int64);
        }

        var outOfRangeDate = OptionalDefaultValue.FromDate(1e12);
        using (OwnedVariant v = outOfRangeDate.ToOwnedVariant())
        {
            Assert.Equal(VarType.Date, v.Type);
            Assert.Equal(BitConverter.DoubleToInt64Bits(1e12), v.Pointer->Int64);
        }

        // VT_BSTR odd-byte payload, allocated empty BSTR, and null BSTR remain distinct (T-INT-35/36).
        byte[] oddPayload = [0x41, 0x00, 0x42];
        var oddBstrDef = OptionalDefaultValue.FromBstrBytes(oddPayload);
        using (OwnedVariant v = oddBstrDef.ToOwnedVariant())
        {
            Assert.Equal(VarType.Bstr, v.Type);
            Assert.NotEqual((nint)0, v.Pointer->Pointer);
            Assert.Equal(oddPayload, Bstrs.Bytes(v.Pointer->Pointer).ToArray());
        }

        var emptyBstrDef = OptionalDefaultValue.FromBstrBytes([]);
        using (OwnedVariant v = emptyBstrDef.ToOwnedVariant())
        {
            Assert.Equal(VarType.Bstr, v.Type);
            Assert.NotEqual((nint)0, v.Pointer->Pointer);
            Assert.Equal(0, Bstrs.Bytes(v.Pointer->Pointer).Length);
        }

        using (OwnedVariant v = OptionalDefaultValue.NullBstr.ToOwnedVariant())
        {
            Assert.Equal(VarType.Bstr, v.Type);
            Assert.Equal((nint)0, v.Pointer->Pointer);
        }

        // VT_EMPTY vs VT_NULL stay distinct.
        Assert.NotEqual(OptionalDefaultValue.Empty, OptionalDefaultValue.Null);
        using (OwnedVariant ve = OptionalDefaultValue.Empty.ToOwnedVariant())
        using (OwnedVariant vn = OptionalDefaultValue.Null.ToOwnedVariant())
        {
            Assert.Equal(VarType.Empty, ve.Type);
            Assert.Equal(VarType.Null, vn.Type);
        }

        // VT_ERROR (non-missing SCODE) preserved losslessly.
        var errDef = OptionalDefaultValue.FromError(unchecked((int)0x800A000B));
        using (OwnedVariant v = errDef.ToOwnedVariant())
        {
            Assert.Equal(VarType.Error, v.Type);
            Assert.Equal(unchecked((int)0x800A000B), unchecked((int)v.Pointer->Int64));
        }

        // Structural record equality across OptionalDefaultValue instances.
        Assert.Equal(OptionalDefaultValue.FromBstrBytes([1, 2, 3]), OptionalDefaultValue.FromBstrBytes([1, 2, 3]));
        Assert.NotEqual(OptionalDefaultValue.FromBstrBytes([]), OptionalDefaultValue.NullBstr);
        Assert.Equal(OptionalDefaultValue.FromDate(-0.5), OptionalDefaultValue.FromDateBits(BitConverter.DoubleToInt64Bits(-0.5)));
        Assert.NotEqual(OptionalDefaultValue.FromDate(-0.5), OptionalDefaultValue.FromDate(0.5));
    }

    [Fact]
    public void TryPrepareArgument_preserves_exact_OptionalDefaultValue_on_Variant_and_coerces_mismatched_TypedDefault_to_DeclaredType()
    {
        VarType[] observedVts = [];
        long[] observedRaw = [];
        bool[] observedCoerced = [];
        CallFrameArgumentKind[] observedKinds = [];

        ArgumentContract[] contracts =
        [
            // 0: Variant with VT_EMPTY default -> stays VT_EMPTY (ExplicitEmpty)
            new("vEmpty", 0, VarType.Variant, ArgumentDirection.ByVal, IsOptional: true,
                DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: OptionalDefaultValue.Empty),
            // 1: Variant with VT_NULL default -> stays VT_NULL (ExplicitNull)
            new("vNull", 1, VarType.Variant, ArgumentDirection.ByVal, IsOptional: true,
                DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: OptionalDefaultValue.Null),
            // 2: Variant with VT_CY default -> stays VT_CY
            new("vCy", 2, VarType.Variant, ArgumentDirection.ByVal, IsOptional: true,
                DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: OptionalDefaultValue.FromCurrency(425_000L)),
            // 3: Variant with negative-half VT_DATE -> exact -0.5 bits
            new("vDate", 3, VarType.Variant, ArgumentDirection.ByVal, IsOptional: true,
                DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: OptionalDefaultValue.FromDate(-0.5)),
            // 4: [in, out, optional, defaultvalue(10)] CURRENCY* with I4 default literal -> coerced to VT_CY (ByRefTemporary)
            new("pCy", 4, VarType.Currency, ArgumentDirection.ByRef, IsOptional: true,
                DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: 10,
                CoercionRule: ArgumentCoercionRule.OleAutomationCoerce, AliasPolicy: ArgumentAliasPolicy.PreserveByRefAlias),
            // 5: [in, out, optional, defaultvalue(5)] double* with I4 default literal -> coerced to VT_R8 (ByRefTemporary)
            new("pDbl", 5, VarType.R8, ArgumentDirection.ByRef, IsOptional: true,
                DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: 5,
                CoercionRule: ArgumentCoercionRule.OleAutomationCoerce, AliasPolicy: ArgumentAliasPolicy.PreserveByRefAlias),
            // 6: [in, optional, defaultvalue(Empty)] long -> VT_EMPTY coerces to VT_I4(0) (not VT_NULL!)
            new("iFromEmpty", 6, VarType.I4, ArgumentDirection.ByVal, IsOptional: true,
                DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: OptionalDefaultValue.Empty,
                CoercionRule: ArgumentCoercionRule.OleAutomationCoerce),
        ];

        (HostFunctionRegistry registry, SandboxPolicyPublisher publisher, HostOperationScope scope, FunctionDescriptor desc) =
            RegisterSingle("OptDefaults", contracts, req =>
            {
                observedVts = [.. req.Arguments.Select(a => (VarType)a.ReadBorrowedVariant().Vt)];
                observedRaw = [.. req.Arguments.Select(a => a.ReadBorrowedVariant().Int64)];
                observedCoerced = [.. req.Arguments.Select(a => a.WasCoerced)];
                observedKinds = [.. req.Arguments.Select(a => a.Kind)];
                return HostInvokeOutcome.Success(OwnedVariant.FromInt32(req.Arguments.Count));
            });

        using (registry)
        using (scope)
        using (HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope, [], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.True(outcome.Succeeded, outcome.Failure?.ToString());
            Assert.Equal(7, observedVts.Length);

            Assert.Equal(VarType.Empty, observedVts[0]);
            Assert.Equal(CallFrameArgumentKind.ExplicitEmpty, observedKinds[0]);
            Assert.False(observedCoerced[0]);

            Assert.Equal(VarType.Null, observedVts[1]);
            Assert.Equal(CallFrameArgumentKind.ExplicitNull, observedKinds[1]);
            Assert.False(observedCoerced[1]);

            Assert.Equal(VarType.Currency, observedVts[2]);
            Assert.Equal(425_000L, observedRaw[2]);
            Assert.False(observedCoerced[2]);

            Assert.Equal(VarType.Date, observedVts[3]);
            Assert.Equal(BitConverter.DoubleToInt64Bits(-0.5), observedRaw[3]);
            Assert.False(observedCoerced[3]);

            Assert.Equal(VarType.Currency, observedVts[4]);
            Assert.Equal(100_000L, observedRaw[4]); // 10 * 10,000
            Assert.Equal(CallFrameArgumentKind.ByRefTemporary, observedKinds[4]);
            Assert.True(observedCoerced[4]);

            Assert.Equal(VarType.R8, observedVts[5]);
            Assert.Equal(BitConverter.DoubleToInt64Bits(5.0), observedRaw[5]);
            Assert.Equal(CallFrameArgumentKind.ByRefTemporary, observedKinds[5]);
            Assert.True(observedCoerced[5]);

            Assert.Equal(VarType.I4, observedVts[6]);
            Assert.Equal(0L, observedRaw[6]);
            Assert.Equal(CallFrameArgumentKind.Scalar, observedKinds[6]);
            Assert.True(observedCoerced[6]);
        }
    }

    [Fact]
    public void TryPrepareArgument_rejects_Null_TypedDefault_and_Exact_mismatch_on_typed_optional()
    {
        // Typed I4 parameter with VT_NULL default must fail TypeMismatch (never pass VT_NULL to typed param).
        (HostFunctionRegistry reg1, SandboxPolicyPublisher pub1, HostOperationScope scope1, FunctionDescriptor desc1) =
            RegisterSingle("NullDefaultOnI4",
                [new ArgumentContract("x", 0, VarType.I4, ArgumentDirection.ByVal, IsOptional: true,
                    DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: OptionalDefaultValue.Null,
                    CoercionRule: ArgumentCoercionRule.OleAutomationCoerce)],
                _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(1)));

        using (reg1)
        using (scope1)
        using (HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
            desc1, reg1, pub1, scope1, [], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(outcome.Succeeded);
            Assert.Equal(AceError.TypeMismatch, outcome.Failure?.Number);
            Assert.Equal(ExternalEntryState.NotEntered, outcome.EntryState);
        }

        // Exact coercion rule with mismatched TypedDefault (I4 default for R8 param) must fail TypeMismatch.
        (HostFunctionRegistry reg2, SandboxPolicyPublisher pub2, HostOperationScope scope2, FunctionDescriptor desc2) =
            RegisterSingle("ExactMismatchDefault",
                [new ArgumentContract("x", 0, VarType.R8, ArgumentDirection.ByVal, IsOptional: true,
                    DefaultKind: OptionalDefaultKind.TypedDefault, DefaultValue: 5,
                    CoercionRule: ArgumentCoercionRule.Exact)],
                _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(1)));

        using (reg2)
        using (scope2)
        using (HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
            desc2, reg2, pub2, scope2, [], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(outcome.Succeeded);
            Assert.Equal(AceError.TypeMismatch, outcome.Failure?.Number);
            Assert.Equal(ExternalEntryState.NotEntered, outcome.EntryState);
        }
    }

    [Fact]
    public void ByVal_parameter_receiving_ByRefAliasCell_runs_standard_coercion_Exact_and_Null_pipeline_without_mutating_caller_cell()
    {
        // 1. OleAutomationCoerce: ByRefAliasCell holding BSTR "42" coerces to VT_I4(42) for ByVal Long param.
        int observedI4 = 0;
        bool observedCoerced = false;
        CallFrameArgumentKind observedKind = default;
        (HostFunctionRegistry reg1, SandboxPolicyPublisher pub1, HostOperationScope scope1, FunctionDescriptor desc1) =
            RegisterSingle("ByValCoerceAlias",
                [ArgumentContract.ByValTyped("n", 0, VarType.I4)],
                req =>
                {
                    CallFrameArgument arg = req.Arguments[0];
                    observedI4 = unchecked((int)arg.ReadBorrowedVariant().Int64);
                    observedCoerced = arg.WasCoerced;
                    observedKind = arg.Kind;
                    return HostInvokeOutcome.Success(OwnedVariant.FromInt32(observedI4 * 2));
                });

        using (reg1)
        using (scope1)
        using (var strAlias = new ByRefAliasCell(1, "vStr", VarType.Variant, OwnedVariant.FromText("42")))
        using (HostInvocationOutcome ok = HostInvocation.PrepareAndExecute(
            desc1, reg1, pub1, scope1, [HostCallInput.Alias(strAlias, expressionNodeId: 11)], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.True(ok.Succeeded, ok.Failure?.ToString());
            Assert.Equal(42, observedI4);
            Assert.True(observedCoerced);
            Assert.Equal(CallFrameArgumentKind.Scalar, observedKind);
            Assert.Equal(0, strAlias.WriteCount);
            Assert.Equal(VarType.Bstr, strAlias.CurrentValue.Type);
        }

        // 2. OleAutomationCoerce: ByRefAliasCell holding VT_NULL is rejected on typed ByVal Long param.
        using (var nullAlias = new ByRefAliasCell(2, "vNull", VarType.Variant, OwnedVariant.Null()))
        using (HostInvocationOutcome failNull = HostInvocation.PrepareAndExecute(
            desc1, reg1, pub1, scope1, [HostCallInput.Alias(nullAlias, expressionNodeId: 12)], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(failNull.Succeeded);
            Assert.Equal(AceError.TypeMismatch, failNull.Failure?.Number);
            Assert.Equal(ExternalEntryState.NotEntered, failNull.EntryState);
        }

        // 3. Exact rule: ByRefAliasCell holding VT_I4 is rejected for Exact VT_R8 ByVal param.
        (HostFunctionRegistry reg2, SandboxPolicyPublisher pub2, HostOperationScope scope2, FunctionDescriptor desc2) =
            RegisterSingle("ByValExactAlias",
                [new ArgumentContract("x", 0, VarType.R8, ArgumentDirection.ByVal, CoercionRule: ArgumentCoercionRule.Exact)],
                _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(1)));

        using (reg2)
        using (scope2)
        using (var i4Alias = new ByRefAliasCell(3, "vInt", VarType.I4, OwnedVariant.FromInt32(7)))
        using (HostInvocationOutcome failExact = HostInvocation.PrepareAndExecute(
            desc2, reg2, pub2, scope2, [HostCallInput.Alias(i4Alias, expressionNodeId: 13)], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(failExact.Succeeded);
            Assert.Equal(AceError.TypeMismatch, failExact.Failure?.Number);
            Assert.Equal(ExternalEntryState.NotEntered, failExact.EntryState);
        }
    }
}
