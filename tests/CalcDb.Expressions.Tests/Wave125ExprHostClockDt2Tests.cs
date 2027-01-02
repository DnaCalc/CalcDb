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
/// Wave 125 Track 1 expression safety &amp; host/DATETIME2 regression tests (<c>BUG-CRB-086</c>, Wave 122 Track 2
/// Gate 4 follow-up, <c>II-10 §§21–27</c>, <c>T-EXPR-52</c>, <c>T-EXPR-57</c>, <c>T-EXPR-59</c>, <c>R-EXPR-1</c>):
/// <list type="bullet">
///   <item>Top-level <see cref="HostOperationScope.HasWaitingExclusiveLockRequest"/> queue-precedence blocking in
///     <see cref="HostInvocation.PrepareAndExecute"/> (<c>NotModelled.QueuePrecedenceBlocked</c>, <c>T-EXPR-59</c>).</item>
///   <item><see cref="BoundExpression"/> <c>Op.HostCall</c> binding-scope / <c>RegistryIncarnation</c> pinning,
///     <see cref="SandboxPolicyPublisher.TryClaimEntryPermit"/> null-registry refusal when pinned, and
///     <see cref="HostFunctionRegistry.IsDescriptorCurrent"/> descriptor-identity check across swapped registries.</item>
///   <item><see cref="DomainCallPlan.InspectNode"/> zero-arg host <see cref="HostMemberKind.PropertyGet"/> tracking
///     and nested domain-function catalog/dynamic portability inspection.</item>
///   <item>Safe <see cref="OwnedVariant.TryReadDecimal"/> in <c>Str</c>/<c>Partition</c> and
///     <see cref="SafeArrays.TryGetShape"/> in <c>TryReadExtendedDateTimeBytes</c> for forged inputs.</item>
///   <item>Paren-less host-clock <c>DefaultValue</c> expressions (<c>Date</c>, <c>Now</c>, <c>Time</c>, <c>Date + 1</c>)
///     refused honestly in <see cref="ExpressionRuleBinder.BindDefault"/> as <c>NotModelled.DefaultHostFunction</c>
///     (or <c>NotModelled.ExtendedDateTimeClockDefault</c> on <c>DATETIME2</c>).</item>
///   <item><c>DATETIME2</c> (<c>ExtendedDateTimeTag</c>) guards in <c>Format</c>, <c>Format$</c>, <c>FormatNumber</c>,
///     <c>FormatCurrency</c>, <c>FormatPercent</c>, <c>FormatDateTime</c>, <c>DateValue</c>, <c>TimeValue</c>,
///     <c>IsNumeric</c>, and <c>Op.DomainCall</c> input/output propagation
///     (<c>evidence/r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb</c>).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave125ExprHostClockDt2Tests
{
    private static ExpressionContext QueryContext(uint lcid = 1033) =>
        new(
            lcid,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Query,
            OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid));

    // -------------------------------------------------------------------------
    // 1. Top-level HasWaitingExclusiveLockRequest queue-precedence blocking (T-EXPR-59)
    // -------------------------------------------------------------------------

    [Fact]
    public void HostInvocation_top_level_call_yields_to_waiting_exclusive_lock_request_without_entering_provider()
    {
        var scope = new HostOperationScope
        {
            HasWaitingExclusiveLockRequest = true,
        };

        int invokeCount = 0;
        using var registry = new HostFunctionRegistry();
        using var owner = new DelegateInvokerOwner("P", 1, _ =>
        {
            invokeCount++;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(42));
        });
        FunctionDescriptor desc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "TopLevelUdf",
            ProviderIdentity = "P",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.p.toplevel",
            InvokerOwner = owner,
        });
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.p.toplevel"]));

        using HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope, [], HostExpressionRoute.OptInDnaHost, 1033);

        Assert.False(outcome.Succeeded);
        Assert.Equal("NotModelled.QueuePrecedenceBlocked", outcome.Failure?.NotModelled);
        Assert.Contains("QueuePrecedenceBlocked", outcome.Failure!.Message, StringComparison.Ordinal);
        Assert.Equal(ExternalEntryState.NotEntered, outcome.EntryState);
        Assert.Equal(0, invokeCount);

        // Once the waiting exclusive lock request clears, the same top-level call enters cleanly.
        scope.HasWaitingExclusiveLockRequest = false;
        using HostInvocationOutcome okOutcome = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope, [], HostExpressionRoute.OptInDnaHost, 1033);
        Assert.True(okOutcome.Succeeded, okOutcome.Failure?.ToString());
        Assert.Equal(1, invokeCount);
    }

    // -------------------------------------------------------------------------
    // 2. Op.HostCall RegistryIncarnation / swapped-registry & null-registry pinning
    // -------------------------------------------------------------------------

    [Fact]
    public void HostFunctionRegistry_and_SandboxPolicyPublisher_reject_swapped_registry_and_null_registry_when_pinned()
    {
        using var reg1 = new HostFunctionRegistry(registryIncarnation: 1);
        using var reg2 = new HostFunctionRegistry(registryIncarnation: 1);
        using var owner1 = new DelegateInvokerOwner("P", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(1)));
        using var owner2 = new DelegateInvokerOwner("P", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(2)));

        FunctionDescriptor desc1 = reg1.Register(new FunctionRegistration
        {
            CanonicalName = "HostVal",
            ProviderIdentity = "P",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.p.val",
            InvokerOwner = owner1,
        });
        _ = reg2.Register(new FunctionRegistration
        {
            CanonicalName = "HostVal",
            ProviderIdentity = "P",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.p.val",
            InvokerOwner = owner2,
        });

        // Same default RegistryIncarnation (1) and FunctionIdentity (1) on a different registry instance must NOT pass.
        Assert.True(reg1.IsDescriptorCurrent(desc1, pinnedRegistryIncarnation: 1, out _, out _));
        Assert.False(reg2.IsDescriptorCurrent(desc1, pinnedRegistryIncarnation: 1, out _, out _));
        Assert.False(reg1.IsDescriptorCurrent(desc1, pinnedRegistryIncarnation: 2, out _, out _));

        // Null registry with pinnedRegistryIncarnation must be denied as EntryRevokedOrChanged.
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.p.val"]));
        PolicyEntryClaimResult nullRegClaim = publisher.TryClaimEntryPermit(
            desc1, HostExpressionRoute.OptInDnaHost, registry: null, pinnedRegistryIncarnation: 1);
        Assert.False(nullRegClaim.Granted);
        Assert.Equal(SandboxAdmissionCause.EntryRevokedOrChanged, nullRegClaim.Cause);

        // Swapped registry with matching incarnation must also be denied at entry-permit claim.
        PolicyEntryClaimResult swappedClaim = publisher.TryClaimEntryPermit(
            desc1, HostExpressionRoute.OptInDnaHost, registry: reg2, pinnedRegistryIncarnation: 1);
        Assert.False(swappedClaim.Granted);
        Assert.Equal(SandboxAdmissionCause.EntryRevokedOrChanged, swappedClaim.Cause);

        // BoundExpression Op.HostCall pins RegistryIncarnation and refuses once unregistered/replaced.
        var hostCtx = new ExpressionHostContext(
            HostExpressionRoute.OptInDnaHost,
            publisher,
            registry: reg1,
            bindingScopeIdentity: "scope-A",
            bindingScopeGeneration: 7);
        using ExpressionSyntax syn = ExpressionSyntax.Parse("HostVal()");
        using BoundExpression? expr = BoundExpression.Bind(syn, new EmptySchema(), QueryContext(), hostCtx, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(expr);
        Assert.Single(expr!.BoundHostFunctions);
        Assert.Equal("scope-A", expr.BoundHostFunctions[0].BindingScopeIdentity);
        Assert.Equal(7, expr.BoundHostFunctions[0].BindingScopeGeneration);
        Assert.Equal(1, expr.BoundHostFunctions[0].RegistryIncarnation);

        Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal(1, (int)expr.Value.Int64);

        // Unregistering revokes currency so the bound expression is denied before entering the stale provider.
        Assert.True(reg1.UnregisterByIdentity(desc1.FunctionIdentity));
        Assert.False(expr.Evaluate(EmptyRow.Instance));
        Assert.Equal(SandboxAdmissionCause.EntryRevokedOrChanged, expr.LastAdmissionCause);
    }

    // -------------------------------------------------------------------------
    // 3. DomainCallPlan.InspectNode PropertyGet & nested domain inspection
    // -------------------------------------------------------------------------

    [Fact]
    public void DomainCallPlan_tracks_zero_arg_PropertyGet_and_nested_domain_catalog_and_dynamic_targets()
    {
        using var registry = new HostFunctionRegistry();
        using var propOwner = new DelegateInvokerOwner("DnaHost", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(99)));
        using var udfOwner = new DelegateInvokerOwner("DnaHost", 1, _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(7)));

        FunctionDescriptor propDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "CurrentTenantId",
            ProviderIdentity = "DnaHost",
            MemberKind = HostMemberKind.PropertyGet,
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.dnahost.tenant",
            InvokerOwner = propOwner,
        });
        FunctionDescriptor udfDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "NestedBoost",
            ProviderIdentity = "DnaHost",
            MemberKind = HostMemberKind.Function,
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.dnahost.boost",
            ArgumentContracts = [ArgumentContract.ByValVariant("x", 0)],
            InvokerOwner = udfOwner,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.dnahost.*"]));
        var dbBinding = new DomainDatabaseBinding("db-1", "ws-1", CatalogGeneration: 1, HostExpressionRoute.OptInDnaHost);
        var hostCtx = new ExpressionHostContext(
            HostExpressionRoute.OptInDnaHost,
            publisher,
            registry: registry,
            databaseBinding: dbBinding);

        var nestedSavedPort = PortabilityRequirements.FromDependencies([
            PortabilityDependency.OptInDnaHost("SavedProvider", "dna.host.saved.fn", PortabilityOrigin.HostCall("SavedFn")),
        ]);
        var catalog = new FakeDomainCatalogSource(new Dictionary<string, DomainCatalogResolution>(StringComparer.OrdinalIgnoreCase)
        {
            ["Orders"] = new(Exists: true, DomainSourceKind.Table, "Orders"),
            ["QSaved"] = new(
                Exists: true,
                DomainSourceKind.SavedQuery,
                "QSaved",
                NestedQueryPortability: nestedSavedPort,
                ImportedQueryDependencies: ["QLeaf"]),
        });

        // 3a. Zero-arg host PropertyGet inside criteria is tracked as a host dependency (not Portable).
        bool okProp = DomainCallPlan.TryCreate(
            DomainFunction.DLookup,
            "owner-1",
            dbBinding,
            projectionText: "Amount",
            rawDomainName: "Orders",
            criteriaText: "TenantId = CurrentTenantId",
            ExpressionUse.Query,
            hostCtx,
            catalog,
            out DomainCallPlan? propPlan,
            out ExpressionFailure? propFail,
            out _);
        Assert.True(okProp, propFail?.ToString());
        using (propPlan)
        {
            Assert.NotNull(propPlan);
            Assert.True(propPlan!.Portability.IsNonPortable);
            Assert.Contains(propPlan.Portability.Dependencies, d => d.Kind == PortabilityKind.OptInDnaHostRequired && d.HostIdentity == "DnaHost");
            Assert.Contains(propPlan.FunctionDependencies, d => d.FunctionIdentity == propDesc.FunctionIdentity);
        }

        // 3b. Nested domain call targeting a saved query resolves through catalogSource and inspects nested literals.
        bool okNested = DomainCallPlan.TryCreate(
            DomainFunction.DLookup,
            "owner-2",
            dbBinding,
            projectionText: "DLookup('NestedBoost(Amt)', 'QSaved', 'Id = 1')",
            rawDomainName: "Orders",
            criteriaText: null,
            ExpressionUse.Query,
            hostCtx,
            catalog,
            out DomainCallPlan? nestedPlan,
            out ExpressionFailure? nestedFail,
            out _);
        Assert.True(okNested, nestedFail?.ToString());
        using (nestedPlan)
        {
            Assert.NotNull(nestedPlan);
            Assert.True(nestedPlan!.Portability.IsNonPortable);
            Assert.Contains("QSaved", nestedPlan.ImportedQueryDependencies, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("QLeaf", nestedPlan.ImportedQueryDependencies, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(nestedPlan.FunctionDependencies, d => d.FunctionIdentity == udfDesc.FunctionIdentity);
            Assert.Contains(nestedPlan.Portability.Dependencies, d => d.HostIdentity == "SavedProvider");
        }

        // 3c. Nested domain call with non-literal dynamic domain name marks HasUnresolvedDynamicDependency.
        bool okDynamic = DomainCallPlan.TryCreate(
            DomainFunction.DLookup,
            "owner-3",
            dbBinding,
            projectionText: "DLookup('Amt', DynamicTableName)",
            rawDomainName: "Orders",
            criteriaText: null,
            ExpressionUse.Query,
            hostCtx,
            catalog,
            out DomainCallPlan? dynamicPlan,
            out ExpressionFailure? dynFail,
            out _);
        Assert.True(okDynamic, dynFail?.ToString());
        using (dynamicPlan)
        {
            Assert.NotNull(dynamicPlan);
            Assert.True(dynamicPlan!.Portability.IsNonPortable);
            Assert.True(dynamicPlan.Portability.HasUnresolvedDynamicDependency);
            Assert.Contains(dynamicPlan.Portability.Dependencies, d => d.Kind == PortabilityKind.UnresolvedDynamic);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Forged Scale > 28 VT_DECIMAL & 0-dim SAFEARRAY safety (Wave 122 follow-up)
    // -------------------------------------------------------------------------

    [Fact]
    public void Str_Partition_and_DateTime2_decoder_return_structured_TypeMismatch_on_forged_Decimal_and_SafeArray()
    {
        ExpressionContext ctx = QueryContext();

        // Forge a VT_DECIMAL with invalid Scale = 29 (> 28).
        NativeVariant forgedDecimal = default;
        forgedDecimal.Vt = (ushort)VarType.Decimal;
        ((byte*)&forgedDecimal)[2] = 29; // DECIMAL.scale byte
        ((ulong*)&forgedDecimal)[1] = 123;

        var decSchema = new SingleSlotSchema("X", new SlotBinding(0, VarType.Decimal, StaticType.Value, OperandOrigin.Field));
        var decRow = new SingleSlotRow(forgedDecimal);

        using (BoundExpression? strExpr = BoundExpression.Compile("Str(X)", decSchema, ctx, out ExpressionFailure? bfStr))
        {
            Assert.Null(bfStr);
            Assert.False(strExpr!.Evaluate(decRow));
            Assert.False(strExpr.LastFailure!.IsNotModelled);
            Assert.Equal(AceError.TypeMismatch, strExpr.LastFailure.Number);
        }

        using (BoundExpression? partExpr = BoundExpression.Compile("Partition(X, 0, 100, 10)", decSchema, ctx, out ExpressionFailure? bfPart))
        {
            Assert.Null(bfPart);
            Assert.False(partExpr!.Evaluate(decRow));
            Assert.False(partExpr.LastFailure!.IsNotModelled);
            Assert.Equal(AceError.TypeMismatch, partExpr.LastFailure.Number);
        }

        // Forge a 2D SAFEARRAY (not 1D 42-byte payload) and a 0-dim-like/2D array on a DATETIME2 slot.
        nint twoDim = SafeArrays.Create(VarType.UI1, (0, 6), (0, 7));
        using OwnedVariant forgedArr = OwnedVariant.TakeArray(twoDim, VarType.UI1);
        var dt2Schema = new SingleSlotSchema("D", new SlotBinding(0, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true));
        var dt2Row = new SingleSlotRow(*forgedArr.Pointer);

        using (BoundExpression? yearExpr = BoundExpression.Compile("Year(D)", dt2Schema, ctx, out ExpressionFailure? bfYear))
        {
            Assert.Null(bfYear);
            Assert.False(yearExpr!.Evaluate(dt2Row));
            Assert.False(yearExpr.LastFailure!.IsNotModelled);
            Assert.Equal(AceError.TypeMismatch, yearExpr.LastFailure.Number);
        }

        // Corrupt SAFEARRAY cDims == 0 returns structured TypeMismatch via SafeArrays.TryGetShape (no exception).
        nint zeroDim = SafeArrays.Create(VarType.UI1, (0, ExtendedDateTimeCodec.PayloadBytes));
        using OwnedVariant zeroDimOwner = OwnedVariant.TakeArray(zeroDim, VarType.UI1);
        ushort* pDims = (ushort*)zeroDim;
        ushort savedDims = *pDims;
        *pDims = 0;
        try
        {
            using BoundExpression? yearZero = BoundExpression.Compile("Year(D)", dt2Schema, ctx, out ExpressionFailure? bfZ);
            Assert.Null(bfZ);
            Assert.False(yearZero!.Evaluate(new SingleSlotRow(*zeroDimOwner.Pointer)));
            Assert.False(yearZero.LastFailure!.IsNotModelled);
            Assert.Equal(AceError.TypeMismatch, yearZero.LastFailure.Number);
        }
        finally
        {
            *pDims = savedDims;
        }
    }

    // -------------------------------------------------------------------------
    // 5. Paren-less Date / Now / Time clock defaults in ExpressionRuleBinder
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Date + 1")]
    [InlineData("Now + 0.5")]
    [InlineData("Date() + Date")]
    public void ExpressionRuleBinder_BindDefault_refuses_parenless_clock_defaults_honestly(string defaultExpr)
    {
        var binder = new ExpressionRuleBinder(QueryContext());
        ColumnDescriptor dtCol = MakeCol(0, "Dt", NativeTypes.DateTime, 8);
        ColumnDescriptor textCol = MakeCol(1, "Txt", NativeTypes.Text, 50, isFixed: false);
        ColumnDescriptor longCol = MakeCol(2, "N", NativeTypes.Long, 4);
        ColumnDescriptor dt2Col = MakeCol(3, "ExtD", NativeTypes.ExtendedDateTime, 42);
        TableDefinition table = MakeMinimalTable(dtCol, textCol, longCol, dt2Col);

        foreach (ColumnDescriptor col in new[] { dtCol, textCol, longCol })
        {
            using IFieldDefault? def = binder.BindDefault(table, col, defaultExpr, out string? notAdmitted);
            Assert.Null(def);
            Assert.NotNull(notAdmitted);
            Assert.StartsWith("NotModelled.DefaultHostFunction:", notAdmitted, StringComparison.Ordinal);
        }

        using IFieldDefault? dt2Def = binder.BindDefault(table, dt2Col, defaultExpr, out string? dt2Reason);
        Assert.Null(dt2Def);
        Assert.NotNull(dt2Reason);
        Assert.StartsWith("NotModelled.ExtendedDateTimeClockDefault:", dt2Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpressionRuleBinder_BindDefault_bare_Now_Date_Time_match_r_q129()
    {
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (clk_dt_bare_d, clk_dt_bare_n, clk_txt_bare_t, after_dt2_bare_date_def, tval_row2):
        var binder = new ExpressionRuleBinder(QueryContext());
        ColumnDescriptor dtCol = MakeCol(0, "Dt", NativeTypes.DateTime, 8);
        ColumnDescriptor textCol = MakeCol(1, "Txt", NativeTypes.Text, 50, isFixed: false);
        ColumnDescriptor dt2Col = MakeCol(2, "ExtD", NativeTypes.ExtendedDateTime, 42);
        TableDefinition table = MakeMinimalTable(dtCol, textCol, dt2Col);

        // Bare Now binds as Now() on DateTime and ExtendedDateTime.
        using (IFieldDefault? nowDt = binder.BindDefault(table, dtCol, "Now", out string? nowErr))
        {
            Assert.Null(nowErr);
            Assert.NotNull(nowDt);
            Assert.True(nowDt!.Sample(out NativeVariant v, out string? sErr), sErr);
            Assert.Equal((ushort)VarType.Date, v.Vt);
        }

        // Bare Time on Text evaluates as literal string "Time".
        using (IFieldDefault? timeTxt = binder.BindDefault(table, textCol, "Time", out string? tErr))
        {
            Assert.Null(tErr);
            Assert.NotNull(timeTxt);
            Assert.True(timeTxt!.Sample(out NativeVariant v, out string? sErr), sErr);
            Assert.Equal((ushort)VarType.Bstr, v.Vt);
            Assert.Equal("Time", Bstrs.Chars(v.Pointer).ToString());
        }

        // Bare Date on DateTime and ExtendedDateTime fails ACE 13 ("Type mismatch").
        using (IFieldDefault? dateDt = binder.BindDefault(table, dtCol, "Date", out string? dErr))
        {
            Assert.Null(dateDt);
            Assert.Contains("Type mismatch", dErr, StringComparison.Ordinal);
        }
        using (IFieldDefault? dateDt2 = binder.BindDefault(table, dt2Col, "Date", out string? d2Err))
        {
            Assert.Null(dateDt2);
            Assert.Contains("Type mismatch", d2Err, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ExpressionRuleBinder_BindDefault_preserves_bracketed_name_and_parenful_clock_behavior()
    {
        var binder = new ExpressionRuleBinder(QueryContext());
        ColumnDescriptor dtCol = MakeCol(0, "Dt", NativeTypes.DateTime, 8);
        ColumnDescriptor longCol = MakeCol(1, "N", NativeTypes.Long, 4);
        ColumnDescriptor intCol = MakeCol(2, "S", NativeTypes.Integer, 2);
        TableDefinition table = MakeMinimalTable(dtCol, longCol, intCol);

        // Bracketed [Date] is a field reference, not a paren-less host clock call.
        using (IFieldDefault? bracketed = binder.BindDefault(table, dtCol, "[Date]", out string? bracketErr))
        {
            Assert.Null(bracketed);
            Assert.Contains("NotModelled.DefaultName", bracketErr, StringComparison.Ordinal);
        }

        // Paren-ful Date() binds on DateTime, Long (r-q93 calls 184..195, 225..231), and Integer (r-q95 bf094a5daa.a1 calls 153..203)
        // and refuses NotModelled.Function on unprobed Byte.
        using (IFieldDefault? okDt = binder.BindDefault(table, dtCol, "Date()", out string? okErr))
        {
            Assert.Null(okErr);
            Assert.NotNull(okDt);
        }
        using (IFieldDefault? okLong = binder.BindDefault(table, longCol, "Date()", out string? longErr))
        {
            Assert.Null(longErr);
            Assert.NotNull(okLong);
        }
        using (IFieldDefault? okInt = binder.BindDefault(table, intCol, "Date()", out string? intErr))
        {
            Assert.Null(intErr);
            Assert.NotNull(okInt);
        }
        // evidence/r-q99-ready-gate/expr-clock-default-and-find-accdb (c68b9d07f5.a1 calls 138..149):
        // Byte binds Date() and overflows 6 on Sample; unrecorded Binary stays NotModelled.Function.
        ColumnDescriptor byteCol = intCol with { Name = "B", TypeCode = NativeTypes.Byte, Length = 1 };
        using (IFieldDefault? okByte = binder.BindDefault(table, byteCol, "Date()", out string? byteErr))
        {
            Assert.Null(byteErr);
            Assert.NotNull(okByte);
            Assert.False(okByte!.Sample(out _, out string? ovfErr));
            Assert.Contains("Overflow", ovfErr, StringComparison.Ordinal);
        }
        // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (clk_bin_date, clk_guid_date):
        // Binary admits Date() (sampling 8 little-endian OA Date bytes); GUID fails ACE 13 ("Type mismatch").
        ColumnDescriptor binCol = intCol with { Name = "Bin", TypeCode = NativeTypes.Binary, Length = 8 };
        using (IFieldDefault? okBin = binder.BindDefault(table, binCol, "Date()", out string? binErr))
        {
            Assert.Null(binErr);
            Assert.NotNull(okBin);
            Assert.True(okBin!.Sample(out NativeVariant bv, out string? sampleErr), sampleErr);
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), bv.Vt);
        }
        ColumnDescriptor guidCol = intCol with { Name = "G", TypeCode = NativeTypes.Guid, Length = 16 };
        using (IFieldDefault? badGuid = binder.BindDefault(table, guidCol, "Date()", out string? guidErr))
        {
            Assert.Null(badGuid);
            Assert.Contains("Type mismatch", guidErr, StringComparison.Ordinal);
        }
    }

    // -------------------------------------------------------------------------
    // 6. DATETIME2 guards in Format/FormatDateTime/DateValue/TimeValue/IsNumeric & Op.DomainCall
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Format(D, 'yyyy-mm-dd')", "NotModelled.ExtendedDateTimeFormat")]
    [InlineData("Format$(D, 'yyyy')", "NotModelled.ExtendedDateTimeFormat")]
    [InlineData("Format(1, D)", "NotModelled.ExtendedDateTimeFormat")]
    [InlineData("FormatNumber(D)", "NotModelled.ExtendedDateTimeFormat")]
    [InlineData("FormatCurrency(D)", "NotModelled.ExtendedDateTimeFormat")]
    [InlineData("FormatPercent(D)", "NotModelled.ExtendedDateTimeFormat")]
    [InlineData("FormatDateTime(D, 2)", "NotModelled.ExtendedDateTimeFormatDateTime")]
    [InlineData("DateValue(D)", "NotModelled.ExtendedDateTimeDateValue")]
    [InlineData("TimeValue(D)", "NotModelled.ExtendedDateTimeTimeValue")]
    [InlineData("DLookup(D, 'T')", "NotModelled.ExtendedDateTimeDomainArg")]
    public void ExtendedDateTime_refuses_unrecorded_Format_DateValue_TimeValue_IsNumeric_and_DomainArg_without_leaking_UI1(
        string exprText,
        string expectedNotModelled)
    {
        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-03-05 13:45:01.1234567", out ExtendedDateTimeValue dtVal));
        byte[] encoded = ExtendedDateTimeCodec.Encode(dtVal, ExtendedDateTimeWriteMode.SqlInsert);
        nint arr = SafeArrays.Create(VarType.UI1, (0, encoded.Length));
        encoded.CopyTo(new Span<byte>(SafeArrays.ElementPointer(arr, 0), encoded.Length));
        using OwnedVariant dt2Variant = OwnedVariant.TakeArray(arr, VarType.UI1);

        var schema = new SingleSlotSchema("D", new SlotBinding(0, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true));
        ExpressionContext ctx = QueryContext();

        using BoundExpression? expr = BoundExpression.Compile(exprText, schema, ctx, out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(expr);

        // Non-Null DATETIME2 refuses explicitly with the named NotModelled code (never leaking UI1 array).
        Assert.False(expr!.Evaluate(new SingleSlotRow(*dt2Variant.Pointer)));
        Assert.Equal(expectedNotModelled, expr.LastFailure?.NotModelled);
        Assert.DoesNotContain("UI1", expr.LastFailure!.Message, StringComparison.OrdinalIgnoreCase);

        // Null DATETIME2 also refuses explicitly with the named NotModelled code.
        Assert.False(expr.Evaluate(new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.Null })));
        Assert.Equal(expectedNotModelled, expr.LastFailure?.NotModelled);
    }

    [Fact]
    public void ExtendedDateTime_IsNumeric_fails_3071_on_non_null_and_returns_0_on_null()
    {
        // evidence/r-q129-expr-funcs/info-instr-replace-bounds-accdb (ac_IsNumeric_CDt2_nn, ac_IsNumeric_CDt2_n):
        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-03-05 13:45:01.1234567", out ExtendedDateTimeValue dtVal));
        byte[] encoded = ExtendedDateTimeCodec.Encode(dtVal, ExtendedDateTimeWriteMode.SqlInsert);
        nint arr = SafeArrays.Create(VarType.UI1, (0, encoded.Length));
        encoded.CopyTo(new Span<byte>(SafeArrays.ElementPointer(arr, 0), encoded.Length));
        using OwnedVariant dt2Variant = OwnedVariant.TakeArray(arr, VarType.UI1);

        var schema = new SingleSlotSchema("D", new SlotBinding(0, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true));
        using BoundExpression expr = BoundExpression.Compile("IsNumeric(D)", schema, QueryContext(), out ExpressionFailure? bf)!;
        Assert.Null(bf);

        Assert.False(expr.Evaluate(new SingleSlotRow(*dt2Variant.Pointer)));
        Assert.False(expr.LastFailure!.IsNotModelled);
        Assert.Equal(3071, expr.LastFailure.Number);

        Assert.True(expr.Evaluate(new SingleSlotRow(new NativeVariant { Vt = (ushort)VarType.Null })));
        Assert.Equal((short)0, (short)expr.Value.Int64);
    }

    [Fact]
    public void Op_DomainCall_propagates_ExtendedDateTimeTag_from_EvaluateDomain()
    {
        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-03-05 13:45:01.1234567", out ExtendedDateTimeValue dtVal));
        byte[] encoded = ExtendedDateTimeCodec.Encode(dtVal, ExtendedDateTimeWriteMode.SqlInsert);
        ExpressionContext ctx = QueryContext();
        var row = new DomainDt2Row(encoded);

        // Year(DLookup('D', 'T')) decodes the propagated ExtendedDateTimeTag -> 2026 (r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb).
        using (BoundExpression? yearExpr = BoundExpression.Compile("Year(DLookup('D', 'T'))", new EmptySchema(), ctx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(yearExpr!.Evaluate(row), yearExpr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.I2, yearExpr.Value.Vt);
            Assert.Equal((short)2026, (short)yearExpr.Value.Int64);
        }

        // VarType(DLookup('D', 'T')) sees ExtendedDateTimeTag -> ACE 3071 (r-q49-dt2-draftprops/dt2-select-funcs-convert-dao-ado-accdb).
        using (BoundExpression? vtExpr = BoundExpression.Compile("VarType(DLookup('D', 'T'))", new EmptySchema(), ctx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(vtExpr!.Evaluate(row));
            Assert.Equal(AceError.ExpressionTooComplex, vtExpr.LastFailure?.Number);
        }

        // Format(DLookup('D', 'T'), 'yyyy') sees ExtendedDateTimeTag -> NotModelled.ExtendedDateTimeFormat.
        using (BoundExpression? fmtExpr = BoundExpression.Compile("Format(DLookup('D', 'T'), 'yyyy')", new EmptySchema(), ctx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(fmtExpr!.Evaluate(row));
            Assert.Equal("NotModelled.ExtendedDateTimeFormat", fmtExpr.LastFailure?.NotModelled);
        }

        // Bare DLookup('D', 'T') exposes ValueIsExtendedDateTime == true.
        using (BoundExpression? bareExpr = BoundExpression.Compile("DLookup('D', 'T')", new EmptySchema(), ctx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(bareExpr!.Evaluate(row), bareExpr.LastFailure?.ToString());
            Assert.True(bareExpr.ValueIsExtendedDateTime);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static ColumnDescriptor MakeCol(int ordinal, string name, byte typeCode, ushort length, bool isFixed = true) =>
        new()
        {
            Ordinal = ordinal,
            Name = name,
            TypeCode = typeCode,
            PhysicalNumber = (ushort)ordinal,
            VariableIndex = isFixed ? (ushort)0 : (ushort)ordinal,
            ColumnId = (ushort)ordinal,
            TypeInfo = 0,
            Flags = (byte)(isFixed ? 0x03 : 0x02),
            ExtendedFlags = 0,
            FixedOffset = 0,
            IsFixed = isFixed,
            Length = length,
        };

    private static TableDefinition MakeMinimalTable(params ColumnDescriptor[] columns) =>
        new()
        {
            FirstPage = 42,
            Segments = [],
            RowCount = 0,
            TableType = 0x4E,
            MaxColumns = columns.Length,
            VariableColumns = columns.Count(c => !c.IsFixed),
            ColumnCount = columns.Length,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = default,
            FreeMap = default,
            Columns = columns,
        };

    private sealed class DelegateInvokerOwner(string provider, long incarnation, Func<HostInvokeRequest, HostInvokeOutcome> callback) : IHostInvokerOwner
    {
        public string ProviderIdentity => provider;
        public long ProviderIncarnation => incarnation;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;
        public IHostInvokerOwner Retain() => this;
        public HostInvokeOutcome Invoke(HostInvokeRequest request) => callback(request);
        public void Dispose() { }
    }

    private sealed class EmptySchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }
    }

    private sealed class SingleSlotSchema(string name, SlotBinding slot) : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string fieldName, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }

        public override SlotBinding? Substitute(SyntaxNode node) =>
            node is { Kind: SyntaxKind.Name, Text: { } t } && t.Equals(name, StringComparison.OrdinalIgnoreCase)
                ? slot
                : null;
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SingleSlotRow(NativeVariant s0) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => slot == 0 ? s0 : default;
    }

    private sealed class DomainDt2Row(byte[] encodedDt2) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out bool isExtendedDateTime, out ExpressionFailure? failure)
        {
            nint arr = SafeArrays.Create(VarType.UI1, (0, encodedDt2.Length));
            encodedDt2.CopyTo(new Span<byte>(SafeArrays.ElementPointer(arr, 0), encodedDt2.Length));
            result = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };
            isExtendedDateTime = true;
            failure = null;
            return true;
        }
    }

    private sealed class FakeDomainCatalogSource(Dictionary<string, DomainCatalogResolution> map) : IDomainCatalogSource
    {
        public DomainCatalogResolution ResolveDomain(string normalizedName) =>
            map.TryGetValue(normalizedName, out DomainCatalogResolution? res)
                ? res
                : new DomainCatalogResolution(Exists: false, DomainSourceKind.Table, normalizedName);
    }
}
