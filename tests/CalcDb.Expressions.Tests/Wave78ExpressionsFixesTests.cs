using System.Runtime.CompilerServices;

using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 78 Track 2 expression &amp; host-extension regression tests (<c>II-10</c>, <c>F-93</c>, <c>R-EXPR-1</c>,
/// <c>R-SORT-3</c>, <c>I-HOST-1</c>; <c>BUG-CRB-114</c>, <c>BUG-CRB-105</c>):
/// <list type="bullet">
///   <item><c>DATETIME2</c> (<c>ExtendedDateTimeTag</c>) handling across <c>CVDate</c>, <c>CVar</c>, and
///     <c>Op.HostCall</c> (<c>NotModelled.ExtendedDateTimeConversion</c>, <c>NotModelled.ExtendedDateTimeHostCall</c>).</item>
///   <item><c>TypeName(VT_EMPTY)</c> = <c>"Empty"</c> (<c>evidence/r-access-host/generated-module</c> call 24) while
///     <c>VarType(VT_EMPTY)</c> stays named <c>NotModelled.VarTypeTag</c>.</item>
///   <item><c>InStr</c> and <c>Replace</c> variable-length collation refusal (<c>NotModelled.InStrVariableLengthCollation</c>,
///     <c>NotModelled.ReplaceVariableLengthCollation</c>) and <c>Replace</c> width-fold refusal (<c>NotModelled.ReplaceWidthFold</c>,
///     <c>evidence/r-def-expr-sql/str-stored-case-trim-reverse</c> call 3407) while preserving all recorded cases.</item>
///   <item><c>~BoundExpression()</c> GC finalizer thread safety (skips managed <c>Slot.OwnedResource</c> and
///     <c>_hostFunctions</c> COM/STA leases on the finalizer thread).</item>
///   <item><see cref="HostInvocation"/> <c>ByRef</c> <see cref="ByRefAliasCell"/> under <see cref="ArgumentAliasPolicy.TemporaryCellOnly"/> /
///     <see cref="ArgumentAliasPolicy.IndependentSnapshot"/> emitting <see cref="CallFrameArgumentKind.ByRefTemporary"/>.</item>
///   <item><see cref="HostInvocation.PrepareAndExecute"/> <c>NamedDispid</c> binding and <see cref="DispparamsMapper"/>
///     duplicate-index guards.</item>
///   <item><c>BoundExpression.Load</c> materializing non-Null 0-byte <see cref="NativeKind.Binary"/> and
///     <see cref="NativeKind.LongBinary"/> as 0-element <c>VT_ARRAY|VT_UI1</c>
///     (<c>evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb</c> calls 125 &amp; 129; call 221 for DAO).</item>
///   <item><see cref="HostFunctionRegistry"/> <c>'!'</c> qualification parity and <see cref="HostMemberKind"/> /
///     <c>AdmittedRoutes</c> coexistence and filtering before <see cref="HostResolutionStatus.Ambiguous"/>.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave78ExpressionsFixesTests
{
    private static ExpressionContext QueryContext(uint lcid = 1033, TextCollation? textOrder = null) =>
        new(
            lcid,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Query,
            textOrder ?? (OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid)));

    // -------------------------------------------------------------------------
    // 1. BUG-CRB-114: DATETIME2 CVDate, CVar, Op.HostCall & TypeName(Empty)
    // -------------------------------------------------------------------------

    [Fact]
    public void ExtendedDateTime_CVDate_and_CVar_refuse_non_null_and_preserve_tag_on_Null()
    {
        var schema = new Dt2PairSchema();
        using OwnedVariant dt2 = CreateDt2Variant(2026, 3, 5, 13, 45, 1, 1_234_567);
        var nonNullRow = new ArrayRow(*dt2.Pointer, *dt2.Pointer);
        var nullAndNonNullRow = new ArrayRow(ScalarLiterals.Null, *dt2.Pointer);

        // Non-Null CVDate(D) refuses explicitly instead of feeding raw 42-byte SAFEARRAY into CDate.
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("CVDate(D)"))
        using (BoundExpression? expr = BoundExpression.Bind(syn.Root!, schema, QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(expr!.Evaluate(nonNullRow));
            Assert.NotNull(expr.LastFailure);
            Assert.True(expr.LastFailure!.IsNotModelled);
            Assert.Equal("NotModelled.ExtendedDateTimeConversion", expr.LastFailure.NotModelled);

            // Null DATETIME2 still yields VT_NULL (matching CVDate(Null) and r-q49 Null behavior).
            Assert.True(expr.Evaluate(nullAndNonNullRow), expr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.Null, expr.Value.Vt);
        }

        // Non-Null CVar(D) refuses explicitly instead of falling into ScalarKernel.Identity UnsupportedOperandType.
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("CVar(D)"))
        using (BoundExpression? expr = BoundExpression.Bind(syn.Root!, schema, QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(expr!.Evaluate(nonNullRow));
            Assert.NotNull(expr.LastFailure);
            Assert.True(expr.LastFailure!.IsNotModelled);
            Assert.Equal("NotModelled.ExtendedDateTimeConversion", expr.LastFailure.NotModelled);

            // Null DATETIME2 succeeds with VT_NULL...
            Assert.True(expr.Evaluate(nullAndNonNullRow), expr.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.Null, expr.Value.Vt);
        }

        // ...and CVar(Null_DT2) preserves ExtendedDateTimeTag so two-DATETIME2 Null comparison still fails 3464
        // (matching evidence/r-q49-dt2-draftprops/dt2-select-compare-accdb).
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("CVar(D) = D2"))
        using (BoundExpression? expr = BoundExpression.Bind(syn.Root!, schema, QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(expr!.Evaluate(nullAndNonNullRow));
            Assert.NotNull(expr.LastFailure);
            Assert.False(expr.LastFailure!.IsNotModelled);
            Assert.Equal(3464, expr.LastFailure.Number);
        }
    }

    [Fact]
    public void HostCall_refuses_ExtendedDateTime_without_invoking_provider_or_leaking_42_byte_array()
    {
        int invokeCount = 0;
        using var registry = new HostFunctionRegistry();
        var invoker = new DelegateInvoker("Host.Dt2", _ =>
        {
            invokeCount++;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(1));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostEcho",
            ProviderIdentity = "Host.Dt2",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByValVariant("x", 0)],
            PolicyCapabilityIdentity = "dna.host.dt2.echo",
            InvokerOwner = invoker,
        });
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.dt2.echo"]));
        ExpressionHostContext hostCtx = ExpressionHostContext.OptInDnaHost(registry, publisher);
        var schema = new Dt2PairSchema();
        using OwnedVariant dt2 = CreateDt2Variant(2026, 3, 5, 13, 45, 1, 1_234_567);

        // Direct DATETIME2 (both non-Null and Null) refuses with NotModelled.ExtendedDateTimeHostCall before invoking.
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("HostEcho(D)"))
        using (BoundExpression? expr = BoundExpression.Bind(syn.Root!, schema, QueryContext(), hostCtx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(expr!.Evaluate(new ArrayRow(*dt2.Pointer, *dt2.Pointer)));
            Assert.Equal("NotModelled.ExtendedDateTimeHostCall", expr.LastFailure!.NotModelled);
            Assert.False(expr.Evaluate(new ArrayRow(ScalarLiterals.Null, *dt2.Pointer)));
            Assert.Equal("NotModelled.ExtendedDateTimeHostCall", expr.LastFailure!.NotModelled);
        }

        // CVar(Null_DT2) preserves ExtendedDateTimeTag, so HostEcho(CVar(D)) also refuses cleanly.
        using (ExpressionSyntax syn = ExpressionSyntax.Parse("HostEcho(CVar(D))"))
        using (BoundExpression? expr = BoundExpression.Bind(syn.Root!, schema, QueryContext(), hostCtx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(expr!.Evaluate(new ArrayRow(ScalarLiterals.Null, *dt2.Pointer)));
            Assert.Equal("NotModelled.ExtendedDateTimeHostCall", expr.LastFailure!.NotModelled);
        }

        Assert.Equal(0, invokeCount);
    }

    [Fact]
    public void TypeName_of_host_Empty_returns_Empty_while_VarType_of_Empty_stays_refused()
    {
        // evidence/r-access-host/generated-module (access-smoke-generated-module.a1.json call 24):
        // TypeName(VT_EMPTY) = "Empty"; VarType(VT_EMPTY) has no retained record and stays NotModelled.VarTypeTag.
        using var registry = new HostFunctionRegistry();
        var emptyInvoker = new DelegateInvoker("Host.Empty", _ => HostInvokeOutcome.Success(OwnedVariant.Empty()));
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "ReturnEmpty",
            ProviderIdentity = "Host.Empty",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.empty.ret",
            InvokerOwner = emptyInvoker,
        });
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.empty.ret"]));
        ExpressionHostContext hostCtx = ExpressionHostContext.OptInDnaHost(registry, publisher);
        var schema = new EmptySchema();

        using (BoundExpression? tn = BoundExpression.Compile("TypeName(ReturnEmpty())", schema, QueryContext(), hostCtx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(tn!.Evaluate(EmptyRow.Instance), tn.LastFailure?.ToString());
            Assert.Equal((ushort)VarType.Bstr, tn.Value.Vt);
            Assert.Equal("Empty", Bstrs.Chars(tn.Value.Pointer).ToString());
        }

        using (BoundExpression? vt = BoundExpression.Compile("VarType(ReturnEmpty())", schema, QueryContext(), hostCtx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(vt!.Evaluate(EmptyRow.Instance));
            Assert.Equal("NotModelled.VarTypeTag", vt.LastFailure!.NotModelled);
        }
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-114: InStr & Replace variable-length collation & width folding
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("InStr(1, 'strasse', 'ß', 1)")]
    [InlineData("InStr(1, 'cœur', 'oe', 1)")]
    [InlineData("InStr(1, 'o\uFB03ce', 'ffi', 1)")]
    [InlineData("InStr(1, 'e\u0301', 'é', 1)")]
    [InlineData("InStr(1, 'é', 'e\u0301', 1)")]
    [InlineData("InStr(1, 'e\u0301', 'e', 1)")]
    [InlineData("InStr(1, 'a\u00ADb', 'ab', 1)")]
    [InlineData("InStr(1, 'ab', 'a\u00ADb', 1)")]
    [InlineData("InStr(1, 'a\uFEFFb', 'ab', 1)")]
    [InlineData("InStr(1, 'ab', '\u00AD', 1)")]
    [InlineData("InStr(1, 'ab', '\uFEFF', 1)")]
    public void InStr_text_compare_refuses_unrecorded_variable_length_collation_equivalences(string expression)
    {
        using BoundExpression? expr = BoundExpression.Compile(expression, new EmptySchema(), QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.False(expr!.Evaluate(EmptyRow.Instance));
        Assert.NotNull(expr.LastFailure);
        Assert.True(expr.LastFailure!.IsNotModelled);
        Assert.Equal("NotModelled.InStrVariableLengthCollation", expr.LastFailure.NotModelled);
    }

    [Fact]
    public void InStr_compare_3_does_not_expand_sharp_s_per_r_q129()
    {
        // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (is_sharp_c3): InStr(1, 'aß', 'ss', 3) = 0.
        using BoundExpression? expr = BoundExpression.Compile("InStr(1, 'Straße', 'ss', 3)", new EmptySchema(), QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.True(expr!.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal(0, (int)expr.Value.Int64);
    }

    [Theory]
    [InlineData("Replace('Straße', 'ss', 'X', 1, -1, 3)")]
    [InlineData("Replace('strasse', 'ß', 'X', 1, -1, 1)")]
    [InlineData("Replace('aæb', 'ae', 'X', 1, -1, 1)")]
    [InlineData("Replace('e\u0301', 'é', 'X', 1, -1, 1)")]
    [InlineData("Replace('é', 'e\u0301', 'X', 1, -1, 1)")]
    [InlineData("Replace('a\u00ADb', 'ab', 'X', 1, -1, 1)")]
    [InlineData("Replace('ab', '\u00AD', 'X', 1, -1, 1)")]
    public void Replace_text_compare_refuses_unrecorded_variable_length_collation_equivalences(string expression)
    {
        using BoundExpression? expr = BoundExpression.Compile(expression, new EmptySchema(), QueryContext(), out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.False(expr!.Evaluate(EmptyRow.Instance));
        Assert.NotNull(expr.LastFailure);
        Assert.True(expr.LastFailure!.IsNotModelled);
        Assert.Equal("NotModelled.ReplaceVariableLengthCollation", expr.LastFailure.NotModelled);
    }

    [Fact]
    public void InStr_and_Replace_refuse_variable_length_contraction_collation_equivalences()
    {
        ExpressionContext contractionCtx = QueryContext(lcid: 1030, textOrder: new AaRingContractionCollation());

        foreach (string instrExpr in new[] { "InStr(1, 'Ålborg', 'aa', 1)", "InStr(1, 'aalborg', 'å', 1)" })
        {
            using BoundExpression? expr = BoundExpression.Compile(instrExpr, new EmptySchema(), contractionCtx, out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.False(expr!.Evaluate(EmptyRow.Instance));
            Assert.Equal("NotModelled.InStrVariableLengthCollation", expr.LastFailure!.NotModelled);
        }

        foreach (string replExpr in new[] { "Replace('Ålborg', 'aa', 'X', 1, -1, 1)", "Replace('aalborg', 'å', 'X', 1, -1, 1)" })
        {
            using BoundExpression? expr = BoundExpression.Compile(replExpr, new EmptySchema(), contractionCtx, out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.False(expr!.Evaluate(EmptyRow.Instance));
            Assert.Equal("NotModelled.ReplaceVariableLengthCollation", expr.LastFailure!.NotModelled);
        }
    }

    [Fact]
    public void Replace_text_compare_refuses_fullwidth_and_preserves_recorded_cases_and_binary_mode()
    {
        // r-def-expr-sql/str-stored-case-trim-reverse call 50[19] (line 3407): Replace('\uFF21', 'a', 'X') -> '\uFF21' (no width fold).
        using (BoundExpression? fw = BoundExpression.Compile("Replace('\uFF21', 'a', 'X')", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(fw!.Evaluate(EmptyRow.Instance), fw.LastFailure?.ToString());
            Assert.Equal("\uFF21", Bstrs.Chars(fw.Value.Pointer).ToString());
        }

        // Unprobed fullwidth-to-fullwidth case fold still refuses honestly with NotModelled.ReplaceWidthFold.
        using (BoundExpression? fwSame = BoundExpression.Compile("Replace('\uFF21', '\uFF41', 'X')", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.False(fwSame!.Evaluate(EmptyRow.Instance));
            Assert.Equal("NotModelled.ReplaceWidthFold", fwSame.LastFailure!.NotModelled);
        }

        // Recorded non-matching fullwidth Replace queries still succeed (r-def-expr-sql/str-stored-case-trim-reverse).
        foreach (string nonMatchExpr in new[]
        {
            "Replace('\uFF21', ' ', '_')",
            "Replace('\uFF21', Chr(0), '_')",
            "Replace('\uFF21', ChrW(769), '')",
        })
        {
            using BoundExpression? nm = BoundExpression.Compile(nonMatchExpr, new EmptySchema(), QueryContext(), out ExpressionFailure? bf);
            Assert.Null(bf);
            Assert.True(nm!.Evaluate(EmptyRow.Instance), nm.LastFailure?.ToString());
            Assert.Equal("\uFF21", Bstrs.Chars(nm.Value.Pointer).ToString());
        }

        // Exact ordinal match containing a trailing ignorable succeeds without false-positive VariableLengthCollation refusal.
        using (BoundExpression? exactIgn = BoundExpression.Compile("InStr(1, 'a\u00AD', 'a\u00AD', 1)", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(exactIgn!.Evaluate(EmptyRow.Instance), exactIgn.LastFailure?.ToString());
            Assert.Equal(1, (int)exactIgn.Value.Int64);
        }

        // Binary compare (compare = 0) still evaluates fullwidth and ß/ss deterministically.
        using (BoundExpression? fwBin = BoundExpression.Compile("Replace('\uFF21', 'a', 'X', 1, -1, 0)", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(fwBin!.Evaluate(EmptyRow.Instance), fwBin.LastFailure?.ToString());
            Assert.Equal("\uFF21", Bstrs.Chars(fwBin.Value.Pointer).ToString());
        }
        using (BoundExpression? instrBin = BoundExpression.Compile("InStr(1, 'Straße', 'ss', 0)", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(instrBin!.Evaluate(EmptyRow.Instance), instrBin.LastFailure?.ToString());
            Assert.Equal(0, (int)instrBin.Value.Int64);
        }

        // Recorded cases remain intact:
        // r-def-expr-sql/str-stored-case-trim-reverse calls 4868 & 4883
        using (BoundExpression? stripAccent = BoundExpression.Compile("Replace('e\u0301', '\u0301', '')", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(stripAccent!.Evaluate(EmptyRow.Instance), stripAccent.LastFailure?.ToString());
            Assert.Equal("e", Bstrs.Chars(stripAccent.Value.Pointer).ToString());
        }
        using (BoundExpression? precomposed = BoundExpression.Compile("Replace('é', '\u0301', '')", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(precomposed!.Evaluate(EmptyRow.Instance), precomposed.LastFailure?.ToString());
            Assert.Equal("é", Bstrs.Chars(precomposed.Value.Pointer).ToString());
        }
        // r-expr-1b/str-instr-compare-modes call 248
        using (BoundExpression? recordedAe = BoundExpression.Compile("InStr(1, 'aæb', 'ae', 1)", new EmptySchema(), QueryContext(), out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(recordedAe!.Evaluate(EmptyRow.Instance), recordedAe.LastFailure?.ToString());
            Assert.Equal(0, (int)recordedAe.Value.Int64);
        }
    }

    // -------------------------------------------------------------------------
    // 3. BUG-CRB-114: ~BoundExpression() GC finalizer thread safety
    // -------------------------------------------------------------------------

    [Fact]
    public void BoundExpression_finalizer_does_not_dispose_host_leases_on_GC_finalizer_thread()
    {
        int callerThreadId = Environment.CurrentManagedThreadId;
        var invoker = new ThreadTrackingInvoker("Host.Fin");
        using var registry = new HostFunctionRegistry();
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "MakeText",
            ProviderIdentity = "Host.Fin",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.fin.maketext",
            InvokerOwner = invoker,
        });
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.fin.maketext"]));
        ExpressionHostContext hostCtx = ExpressionHostContext.OptInDnaHost(registry, publisher);

        // Unregister so the abandoned BoundExpression is the ONLY remaining holder of the registry handle;
        // then drop and finalize it without calling Dispose() so the GC finalizer runs on the finalizer thread.
        WeakReference weak = CreateAndAbandonHostBoundExpression(hostCtx);
        registry.Unregister("MakeText");
        Assert.Equal(1, invoker.ActiveRetains);

        for (int attempt = 0; attempt < 5 && weak.IsAlive; attempt++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);

        // Finalizer must NOT have invoked foreign Dispose() on the GC finalizer thread.
        Assert.Equal(1, invoker.ActiveRetains);
        Assert.Equal(0, invoker.ForeignThreadDisposeCalls);

        // Explicit Dispose() on a fresh expression DOES decrement and release on the caller thread.
        var explicitInvoker = new ThreadTrackingInvoker("Host.Explicit");
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "ExplicitFn",
            ProviderIdentity = "Host.Explicit",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.fin.maketext",
            InvokerOwner = explicitInvoker,
        });
        using (BoundExpression? explicitExpr = BoundExpression.Compile("ExplicitFn()", new EmptySchema(), QueryContext(), hostCtx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(explicitExpr!.Evaluate(EmptyRow.Instance), explicitExpr.LastFailure?.ToString());
            Assert.Equal(1, explicitInvoker.ActiveRetains);
        }
        registry.Unregister("ExplicitFn");
        Assert.Equal(0, explicitInvoker.ActiveRetains);
        Assert.Equal(callerThreadId, explicitInvoker.LastDisposeThreadId);
        Assert.Equal(0, explicitInvoker.ForeignThreadDisposeCalls);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndAbandonHostBoundExpression(ExpressionHostContext hostCtx)
    {
        BoundExpression? expr = BoundExpression.Compile("MakeText()", new EmptySchema(), QueryContext(), hostCtx, out ExpressionFailure? bf);
        Assert.Null(bf);
        Assert.True(expr!.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
        Assert.Equal("hello", Bstrs.Chars(expr.Value.Pointer).ToString());
        return new WeakReference(expr);
    }

    // -------------------------------------------------------------------------
    // 4. BUG-CRB-105: HostInvocation ByRef AliasCell under TemporaryCellOnly / IndependentSnapshot
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(ArgumentAliasPolicy.TemporaryCellOnly)]
    [InlineData(ArgumentAliasPolicy.IndependentSnapshot)]
    public void HostInvocation_ByRef_AliasCell_under_non_Preserve_policy_emits_ByRefTemporary_without_mutating_caller_cell(
        ArgumentAliasPolicy policy)
    {
        using var registry = new HostFunctionRegistry();
        CallFrameArgumentKind observedKind = default;
        bool observedIsByRef = false;
        ByRefAliasCell? observedAliasCell = null;
        int tempValueAfterWriteBack = 0;

        using var invoker = new DelegateInvoker("Host.ByRef", req =>
        {
            CallFrameArgument arg = req.Arguments[0];
            observedKind = arg.Kind;
            observedIsByRef = arg.IsByRef;
            observedAliasCell = arg.AliasCell;
            // WriteBack must succeed on ByRefTemporary without throwing InvalidOperationException.
            arg.WriteBack(OwnedVariant.FromInt32(99));
            NativeVariant updated = arg.ReadBorrowedVariant();
            tempValueAfterWriteBack = (int)updated.Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(tempValueAfterWriteBack));
        });

        FunctionDescriptor desc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "MutateTemp",
            ProviderIdentity = "Host.ByRef",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByRefParameter("x", 0, VarType.I4, policy)],
            PolicyCapabilityIdentity = "dna.host.byref.mutatetemp",
            InvokerOwner = invoker,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.byref.mutatetemp"]));
        var scope = new HostOperationScope();
        using var callerCell = new ByRefAliasCell(1, "v", VarType.I4, OwnedVariant.FromInt32(7));

        using HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [HostCallInput.Alias(callerCell, expressionNodeId: 11)],
            HostExpressionRoute.OptInDnaHost,
            1033);

        Assert.True(outcome.Succeeded, outcome.Failure?.ToString());
        Assert.Equal(CallFrameArgumentKind.ByRefTemporary, observedKind);
        Assert.True(observedIsByRef);
        Assert.Null(observedAliasCell);
        Assert.Equal(99, tempValueAfterWriteBack);
        // Caller's alias cell remains completely untouched.
        Assert.Equal(7, callerCell.CurrentValue.AsInt32());
        Assert.Equal(0, callerCell.WriteCount);
    }

    [Fact]
    public void HostInvocation_AliasCell_non_Preserve_enforces_typed_coercion_Null_and_Exact_contracts()
    {
        using var registry = new HostFunctionRegistry();
        bool observedCoerced = false;
        CallFrameArgumentKind observedKind = default;
        int observedValue = 0;

        using var invoker = new DelegateInvoker("Host.AliasCoerce", req =>
        {
            observedCoerced = req.Arguments[0].WasCoerced;
            observedKind = req.Arguments[0].Kind;
            observedValue = (int)req.Arguments[0].ReadBorrowedVariant().Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(observedValue));
        });

        FunctionDescriptor byRefTemp = registry.Register(new FunctionRegistration
        {
            CanonicalName = "AliasCoerceByRef",
            ProviderIdentity = "Host.AliasCoerce",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByRefParameter("x", 0, VarType.I4, ArgumentAliasPolicy.TemporaryCellOnly)],
            PolicyCapabilityIdentity = "dna.host.alias.coerce",
            InvokerOwner = invoker,
        });
        FunctionDescriptor byValExact = registry.Register(new FunctionRegistration
        {
            CanonicalName = "AliasExactByVal",
            ProviderIdentity = "Host.AliasCoerce",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts =
            [
                new ArgumentContract(
                    "x",
                    0,
                    VarType.I4,
                    ArgumentDirection.ByVal,
                    IsOptional: false,
                    DefaultKind: OptionalDefaultKind.None,
                    DefaultValue: null,
                    CoercionRule: ArgumentCoercionRule.Exact),
            ],
            PolicyCapabilityIdentity = "dna.host.alias.coerce",
            InvokerOwner = invoker,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.alias.coerce"]));
        var scope = new HostOperationScope();

        // 1. Numeric BSTR "7" in AliasCell coerces to I4 under TemporaryCellOnly (ByRefTemporary), leaving caller cell untouched.
        using (var numericCell = new ByRefAliasCell(1, "s", VarType.Bstr, OwnedVariant.FromText("7")))
        using (HostInvocationOutcome ok = HostInvocation.PrepareAndExecute(
            byRefTemp, registry, publisher, scope,
            [HostCallInput.Alias(numericCell, expressionNodeId: 21)],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.True(ok.Succeeded, ok.Failure?.ToString());
            Assert.True(observedCoerced);
            Assert.Equal(CallFrameArgumentKind.ByRefTemporary, observedKind);
            Assert.Equal(7, observedValue);
            Assert.Equal(0, numericCell.WriteCount);
        }

        // 2. Non-numeric BSTR "abc" in AliasCell fails TypeMismatch (3464) before entering provider.
        using (var badCell = new ByRefAliasCell(2, "s", VarType.Bstr, OwnedVariant.FromText("abc")))
        using (HostInvocationOutcome bad = HostInvocation.PrepareAndExecute(
            byRefTemp, registry, publisher, scope,
            [HostCallInput.Alias(badCell, expressionNodeId: 22)],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(bad.Succeeded);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, bad.AdmissionCause);
            Assert.Equal(ExternalEntryState.NotEntered, bad.EntryState);
            Assert.Equal(AceError.TypeMismatch, bad.Failure!.Number);
        }

        // 3. VT_NULL in AliasCell fails TypeMismatch (3464) on typed non-Variant I4 contract.
        using (var nullCell = new ByRefAliasCell(3, "s", VarType.Null, OwnedVariant.Null()))
        using (HostInvocationOutcome nullRes = HostInvocation.PrepareAndExecute(
            byRefTemp, registry, publisher, scope,
            [HostCallInput.Alias(nullCell, expressionNodeId: 23)],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(nullRes.Succeeded);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, nullRes.AdmissionCause);
            Assert.Equal(ExternalEntryState.NotEntered, nullRes.EntryState);
            Assert.Equal(AceError.TypeMismatch, nullRes.Failure!.Number);
        }

        // 4. Exact contract rejects BSTR "7" in AliasCell even when ByVal.
        using (var exactCell = new ByRefAliasCell(4, "s", VarType.Bstr, OwnedVariant.FromText("7")))
        using (HostInvocationOutcome exactFail = HostInvocation.PrepareAndExecute(
            byValExact, registry, publisher, scope,
            [HostCallInput.Alias(exactCell, expressionNodeId: 24)],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(exactFail.Succeeded);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, exactFail.AdmissionCause);
            Assert.Equal(ExternalEntryState.NotEntered, exactFail.EntryState);
            Assert.Equal(AceError.TypeMismatch, exactFail.Failure!.Number);
        }
    }

    // -------------------------------------------------------------------------
    // 5. BUG-CRB-105: NamedDispid binding & DispparamsMapper duplicate-index checks
    // -------------------------------------------------------------------------

    [Fact]
    public void DispparamsMapper_rejects_duplicate_DispparamsIndex_and_duplicate_LogicalSourceIndex()
    {
        Assert.Throws<ArgumentException>(() => new DispparamsMapper(
        [
            new DispparamsArgumentMapping(DispparamsIndex: 0, LogicalSourceIndex: 0, ParameterIndex: 0, ExpressionNodeId: 1, IsNamed: false),
            new DispparamsArgumentMapping(DispparamsIndex: 0, LogicalSourceIndex: 1, ParameterIndex: 1, ExpressionNodeId: 2, IsNamed: false),
        ]));

        Assert.Throws<ArgumentException>(() => new DispparamsMapper(
        [
            new DispparamsArgumentMapping(DispparamsIndex: 0, LogicalSourceIndex: 1, ParameterIndex: 0, ExpressionNodeId: 1, IsNamed: false),
            new DispparamsArgumentMapping(DispparamsIndex: 1, LogicalSourceIndex: 1, ParameterIndex: 1, ExpressionNodeId: 2, IsNamed: false),
        ]));
    }

    [Fact]
    public void HostInvocation_PrepareAndExecute_binds_NamedDispid_fills_optionals_and_rejects_invalid_named_forms()
    {
        using var registry = new HostFunctionRegistry();
        int[] observedDispparamsIndices = [];
        using var invoker = new DelegateInvoker("Host.Named", req =>
        {
            observedDispparamsIndices = [.. req.Arguments.Select(a => a.DispparamsIndex)];
            int a = (int)req.Arguments[0].ReadBorrowedVariant().Int64;
            int b = (int)req.Arguments[1].ReadBorrowedVariant().Int64;
            int c = (int)req.Arguments[2].ReadBorrowedVariant().Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromText($"{a},{b},{c}"));
        });

        FunctionDescriptor desc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "NamedThree",
            ProviderIdentity = "Host.Named",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts =
            [
                ArgumentContract.ByValTyped("a", 0, VarType.I4),
                ArgumentContract.OptionalTyped("b", 1, VarType.I4, 20),
                ArgumentContract.OptionalTyped("c", 2, VarType.I4, 30),
            ],
            PolicyCapabilityIdentity = "dna.host.named.three",
            InvokerOwner = invoker,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.named.three"]));
        var scope = new HostOperationScope();

        // 1. Positional a=1 + Named c:=99 -> b receives default 20, DispparamsIndex is [2, 1, 0].
        using (HostInvocationOutcome ok = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, expressionNodeId: 100),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 99 }, expressionNodeId: 200, isNamed: true, namedDispid: 2),
            ],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.True(ok.Succeeded, ok.Failure?.ToString());
            Assert.Equal("1,20,99", Bstrs.Chars(ok.Value!.Pointer->Pointer).ToString());
            Assert.Equal([2, 1, 0], observedDispparamsIndices);
        }

        // 2. All-named out-of-order (c:=300, a:=100) -> b gets default 20.
        using (HostInvocationOutcome ok2 = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 300 }, expressionNodeId: 10, isNamed: true, namedDispid: 2),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 100 }, expressionNodeId: 20, isNamed: true, namedDispid: 0),
            ],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.True(ok2.Succeeded, ok2.Failure?.ToString());
            Assert.Equal("100,20,300", Bstrs.Chars(ok2.Value!.Pointer->Pointer).ToString());
        }

        // 3. Coercion failure on named arg c:="bad" at source index 1 maps back to LogicalSourceIndex=1, ExpressionNodeId=202, ParameterIndex=2.
        using (OwnedVariant badText = OwnedVariant.FromText("bad"))
        using (HostInvocationOutcome badCoerce = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, expressionNodeId: 101),
                HostCallInput.Value(*badText.Pointer, expressionNodeId: 202, isNamed: true, namedDispid: 2),
            ],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(badCoerce.Succeeded);
            Assert.Equal(1, badCoerce.MappedLogicalErrorArgumentIndex);
            Assert.Equal(202, badCoerce.MappedErrorArgument!.Value.ExpressionNodeId);
            Assert.Equal(2, badCoerce.MappedErrorArgument!.Value.ParameterIndex);
            Assert.True(badCoerce.MappedErrorArgument!.Value.IsNamed);
        }

        // 4. Reject positional after named.
        using (HostInvocationOutcome posAfterNamed = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 }, isNamed: true, namedDispid: 2),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }),
            ],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(posAfterNamed.Succeeded);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, posAfterNamed.AdmissionCause);
            Assert.Equal("NotModelled.InvalidNamedArgument", posAfterNamed.Failure!.NotModelled);
            Assert.Equal(ExternalEntryState.NotEntered, posAfterNamed.EntryState);
        }

        // 5. Reject unknown NamedDispid.
        using (HostInvocationOutcome unknownDispid = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 9 }, isNamed: true, namedDispid: 99),
            ],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(unknownDispid.Succeeded);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, unknownDispid.AdmissionCause);
            Assert.Equal("NotModelled.InvalidNamedArgument", unknownDispid.Failure!.NotModelled);
        }

        // 6. Reject duplicate target parameter (positional + named targeting param 0, and two named targeting param 2).
        using (HostInvocationOutcome dupPosNamed = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }, isNamed: true, namedDispid: 0),
            ],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(dupPosNamed.Succeeded);
            Assert.Equal("NotModelled.InvalidNamedArgument", dupPosNamed.Failure!.NotModelled);
        }
        using (HostInvocationOutcome dupNamed = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, isNamed: true, namedDispid: 0),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }, isNamed: true, namedDispid: 2),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 }, isNamed: true, namedDispid: 2),
            ],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(dupNamed.Succeeded);
            Assert.Equal("NotModelled.InvalidNamedArgument", dupNamed.Failure!.NotModelled);
        }

        // 7. Reject missing required parameter 'a' when only optional 'c' is passed by name.
        using (HostInvocationOutcome missingReq = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope,
            [HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 99 }, isNamed: true, namedDispid: 2)],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(missingReq.Succeeded);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, missingReq.AdmissionCause);
            Assert.Equal(AceError.WrongArgumentCount, missingReq.Failure!.Number);
        }

        // 8. Managed provider returning non-reversed ParameterIndex=2 on (a=1, c:=99) maps back to caller LogicalSourceIndex=1 (c), not omitted b.
        using var failingInvoker = new DelegateInvoker("Host.NamedFail", _ =>
            HostInvokeOutcome.Failure(
                hResult: unchecked((int)0x80020005),
                entryState: ExternalEntryState.Entered,
                argumentErrorIndex: 2,
                argumentIndexIsReversedDispparams: false,
                mappedFailure: ExpressionFailure.Ace(ExpressionPhase.Evaluate, AceError.InvalidProcedureCall, "bad param c")));
        FunctionDescriptor failDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "NamedThreeFail",
            ProviderIdentity = "Host.NamedFail",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts =
            [
                ArgumentContract.ByValTyped("a", 0, VarType.I4),
                ArgumentContract.OptionalTyped("b", 1, VarType.I4, 20),
                ArgumentContract.OptionalTyped("c", 2, VarType.I4, 30),
            ],
            PolicyCapabilityIdentity = "dna.host.named.three",
            InvokerOwner = failingInvoker,
        });
        using (HostInvocationOutcome provFail = HostInvocation.PrepareAndExecute(
            failDesc, registry, publisher, scope,
            [
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, expressionNodeId: 100),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 99 }, expressionNodeId: 200, isNamed: true, namedDispid: 2),
            ],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(provFail.Succeeded);
            Assert.Equal(1, provFail.MappedLogicalErrorArgumentIndex);
            Assert.Equal(2, provFail.MappedErrorArgument!.Value.ParameterIndex);
            Assert.Equal(200, provFail.MappedErrorArgument!.Value.ExpressionNodeId);
            Assert.True(provFail.MappedErrorArgument!.Value.IsNamed);
        }
    }

    // -------------------------------------------------------------------------
    // 6. BUG-CRB-105: BoundExpression.Load non-Null 0-byte Binary & LongBinary
    // -------------------------------------------------------------------------

    [Fact]
    public void BoundExpression_Load_materializes_zero_byte_Binary_and_LongBinary_as_non_Null_empty_SafeArray()
    {
        // evidence/r-q74-lab-ready-gate/empty-binary-ado-write-and-orderby-accdb (39636e482a.a1 calls 125 & 129 ADO; call 221 DAO):
        // Non-Null 0-byte Binary and LongBinary project as 0-element VT_ARRAY|VT_UI1 and evaluate IS NULL = 0, IS NOT NULL = -1.
        TableDefinition table = BinaryTable();
        var schema = new ExpressionSchema(table);

        var emptyBinCursor = new SingleRowCursor(
            table,
            [
                new NativeValue(NativeKind.Binary) { Bytes = [] },
                new NativeValue(NativeKind.LongBinary) { Bytes = [] },
            ]);
        var nullBinCursor = new SingleRowCursor(
            table,
            [
                new NativeValue(NativeKind.Null),
                new NativeValue(NativeKind.Null),
            ]);

        var emptyRow = new CursorRow(emptyBinCursor);
        var nullRow = new CursorRow(nullBinCursor);

        foreach (string col in new[] { "B", "O" })
        {
            // Bare column projection -> 0-element VT_ARRAY|VT_UI1 (NOT VT_NULL).
            using (ExpressionSyntax syn = ExpressionSyntax.Parse(col))
            using (BoundExpression? bare = BoundExpression.Bind(syn.Root!, schema, QueryContext(), allowBareBinary: true, out ExpressionFailure? bf))
            {
                Assert.Null(bf);
                Assert.True(bare!.Evaluate(emptyRow), bare.LastFailure?.ToString());
                Assert.Equal((ushort)(VarType.Array | VarType.UI1), bare.Value.Vt);
                Assert.NotEqual(0, bare.Value.Pointer);
                (int Lower, int Count)[] shape = SafeArrays.Shape(bare.Value.Pointer);
                Assert.Single(shape);
                Assert.Equal((0, 0), shape[0]);

                Assert.True(bare.Evaluate(nullRow), bare.LastFailure?.ToString());
                Assert.Equal((ushort)VarType.Null, bare.Value.Vt);
            }

            // IS NULL -> 0 (False) on 0-byte, -1 (True) on SQL Null.
            using (BoundExpression? isNull = BoundExpression.Compile($"{col} IS NULL", schema, QueryContext(), out ExpressionFailure? bf))
            {
                Assert.Null(bf);
                Assert.True(isNull!.Evaluate(emptyRow), isNull.LastFailure?.ToString());
                Assert.Equal((short)0, (short)isNull.Value.Int64);

                Assert.True(isNull.Evaluate(nullRow), isNull.LastFailure?.ToString());
                Assert.Equal((short)-1, (short)isNull.Value.Int64);
            }

            // IS NOT NULL -> -1 (True) on 0-byte, 0 (False) on SQL Null.
            using (BoundExpression? isNotNull = BoundExpression.Compile($"{col} IS NOT NULL", schema, QueryContext(), out ExpressionFailure? bf))
            {
                Assert.Null(bf);
                Assert.True(isNotNull!.Evaluate(emptyRow), isNotNull.LastFailure?.ToString());
                Assert.Equal((short)-1, (short)isNotNull.Value.Int64);

                Assert.True(isNotNull.Evaluate(nullRow), isNotNull.LastFailure?.ToString());
                Assert.Equal((short)0, (short)isNotNull.Value.Int64);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 7. BUG-CRB-105: HostFunctionRegistry '!' qualification & MemberKind/Route filtering
    // -------------------------------------------------------------------------

    [Fact]
    public void HostFunctionRegistry_supports_bang_qualification_and_filters_by_MemberKind_and_Route_before_Ambiguous()
    {
        using var registry = new HostFunctionRegistry();
        using var fnInv = new DelegateInvoker("P.Fn", _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(1)));
        using var propInv = new DelegateInvoker("P.Prop", _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(2)));
        using var evalInv = new DelegateInvoker("P.Eval", _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(3)));
        using var dnaInv = new DelegateInvoker("P.Dna", _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(4)));
        using var unqualInv = new DelegateInvoker("P.Unqual", _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(5)));

        // 1. QualifiedOnly with ModuleQualifier = "Mod" resolves both "Mod.QualFn" and "Mod!QualFn".
        FunctionDescriptor qualDesc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "QualFn",
            ProviderIdentity = "P.Fn",
            ModuleQualifier = "Mod",
            QualificationPolicy = NameQualificationPolicy.QualifiedOnly,
            PolicyCapabilityIdentity = "cap.qual",
            InvokerOwner = fnInv,
        });
        HostResolutionResult dotRes = registry.Resolve("Mod.QualFn", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? dotLease);
        HostResolutionResult bangRes = registry.Resolve("Mod!QualFn", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? bangLease);
        using (dotLease)
        using (bangLease)
        {
            Assert.Equal(HostResolutionStatus.Resolved, dotRes.Status);
            Assert.Equal(qualDesc.FunctionIdentity, dotRes.Descriptor!.FunctionIdentity);
            Assert.Equal(HostResolutionStatus.Resolved, bangRes.Status);
            Assert.Equal(qualDesc.FunctionIdentity, bangRes.Descriptor!.FunctionIdentity);
        }

        // 2. UnqualifiedOnly rejects both "Mod.OnlyBare" and "Mod!OnlyBare" as InvalidQualification (not NotFound).
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "OnlyBare",
            ProviderIdentity = "P.Unqual",
            QualificationPolicy = NameQualificationPolicy.UnqualifiedOnly,
            PolicyCapabilityIdentity = "cap.bare",
            InvokerOwner = unqualInv,
        });
        HostResolutionResult badDot = registry.Resolve("Mod.OnlyBare", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? badDotLease);
        HostResolutionResult badBang = registry.Resolve("Mod!OnlyBare", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? badBangLease);
        Assert.Null(badDotLease);
        Assert.Null(badBangLease);
        Assert.Equal(HostResolutionStatus.InvalidQualification, badDot.Status);
        Assert.Equal(HostResolutionStatus.InvalidQualification, badBang.Status);

        // 3. Same-named Function and PropertyGet coexist and resolve cleanly by MemberKind without Ambiguous.
        FunctionDescriptor sharedFn = registry.Register(new FunctionRegistration
        {
            CanonicalName = "SharedMember",
            ProviderIdentity = "P.Fn",
            MemberKind = HostMemberKind.Function,
            PolicyCapabilityIdentity = "cap.shared.fn",
            InvokerOwner = fnInv,
        });
        FunctionDescriptor sharedProp = registry.Register(new FunctionRegistration
        {
            CanonicalName = "SharedMember",
            ProviderIdentity = "P.Prop",
            MemberKind = HostMemberKind.PropertyGet,
            PolicyCapabilityIdentity = "cap.shared.prop",
            InvokerOwner = propInv,
        });
        HostResolutionResult resFn = registry.Resolve("SharedMember", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? leaseFn, HostMemberKind.Function);
        HostResolutionResult resProp = registry.Resolve("SharedMember", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? leaseProp, HostMemberKind.PropertyGet);
        using (leaseFn)
        using (leaseProp)
        {
            Assert.Equal(HostResolutionStatus.Resolved, resFn.Status);
            Assert.Equal(sharedFn.FunctionIdentity, resFn.Descriptor!.FunctionIdentity);
            Assert.Equal(HostResolutionStatus.Resolved, resProp.Status);
            Assert.Equal(sharedProp.FunctionIdentity, resProp.Descriptor!.FunctionIdentity);
        }

        // Replacing SharedMember Function leaves SharedMember PropertyGet intact.
        FunctionDescriptor sharedFnV2 = registry.Replace(new FunctionRegistration
        {
            CanonicalName = "SharedMember",
            ProviderIdentity = "P.Fn",
            MemberKind = HostMemberKind.Function,
            PolicyCapabilityIdentity = "cap.shared.fn",
            InvokerOwner = fnInv,
        });
        Assert.NotEqual(sharedFn.FunctionIdentity, sharedFnV2.FunctionIdentity);
        Assert.True(registry.IsDescriptorCurrent(sharedProp, registry.RegistryIncarnation, out _, out _));

        // 4. Same-named Functions with disjoint AdmittedRoutes coexist and resolve by route without Ambiguous.
        FunctionDescriptor evalOnly = registry.Register(new FunctionRegistration
        {
            CanonicalName = "RouteScoped",
            ProviderIdentity = "P.Eval",
            MemberKind = HostMemberKind.Function,
            AdmittedRoutes = new HashSet<HostExpressionRoute> { HostExpressionRoute.AccessApplicationEval },
            PolicyCapabilityIdentity = "cap.route.eval",
            InvokerOwner = evalInv,
        });
        FunctionDescriptor dnaOnly = registry.Register(new FunctionRegistration
        {
            CanonicalName = "RouteScoped",
            ProviderIdentity = "P.Dna",
            MemberKind = HostMemberKind.Function,
            AdmittedRoutes = new HashSet<HostExpressionRoute> { HostExpressionRoute.OptInDnaHost },
            PolicyCapabilityIdentity = "cap.route.dna",
            InvokerOwner = dnaInv,
        });
        HostResolutionResult rEval = registry.Resolve("RouteScoped", ExpressionUse.Query, HostExpressionRoute.AccessApplicationEval, out HostInvokerLease? lEval);
        HostResolutionResult rDna = registry.Resolve("RouteScoped", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? lDna);
        HostResolutionResult rNone = registry.Resolve("RouteScoped", ExpressionUse.Query, HostExpressionRoute.StandaloneDao, out HostInvokerLease? lNone);
        HostResolutionResult rWrongKindUnsupportedRoute = registry.Resolve("RouteScoped", ExpressionUse.Query, HostExpressionRoute.StandaloneDao, out HostInvokerLease? lWkUr, HostMemberKind.PropertyGet);
        HostResolutionResult rUnqualWrongKind = registry.Resolve("Tbl.OnlyBare", ExpressionUse.Query, HostExpressionRoute.OptInDnaHost, out HostInvokerLease? lUwk, HostMemberKind.PropertyGet);
        using (lEval)
        using (lDna)
        {
            Assert.Equal(HostResolutionStatus.Resolved, rEval.Status);
            Assert.Equal(evalOnly.FunctionIdentity, rEval.Descriptor!.FunctionIdentity);
            Assert.Equal(HostResolutionStatus.Resolved, rDna.Status);
            Assert.Equal(dnaOnly.FunctionIdentity, rDna.Descriptor!.FunctionIdentity);
            Assert.Null(lNone);
            Assert.Equal(HostResolutionStatus.UnsupportedRoute, rNone.Status);
            Assert.Null(lWkUr);
            Assert.Equal(HostResolutionStatus.UnsupportedRoute, rWrongKindUnsupportedRoute.Status);
            Assert.Null(lUwk);
            Assert.Equal(HostResolutionStatus.NotFound, rUnqualWrongKind.Status);
        }

        // 5. BoundExpression.BindHostCall falls back to parameterized PropertyGet when Function lookup returns UnsupportedRoute.
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "RouteSplit",
            ProviderIdentity = "P.Eval",
            MemberKind = HostMemberKind.Function,
            ArgumentContracts = [ArgumentContract.ByValTyped("x", 0, VarType.I4)],
            AdmittedRoutes = new HashSet<HostExpressionRoute> { HostExpressionRoute.AccessApplicationEval },
            PolicyCapabilityIdentity = "cap.routesplit",
            InvokerOwner = evalInv,
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "RouteSplit",
            ProviderIdentity = "P.Dna",
            MemberKind = HostMemberKind.PropertyGet,
            ArgumentContracts = [ArgumentContract.ByValTyped("x", 0, VarType.I4)],
            AdmittedRoutes = new HashSet<HostExpressionRoute> { HostExpressionRoute.OptInDnaHost },
            PolicyCapabilityIdentity = "cap.routesplit",
            InvokerOwner = dnaInv,
        });
        var splitPublisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["cap.routesplit"]));
        ExpressionHostContext splitHostCtx = ExpressionHostContext.OptInDnaHost(registry, splitPublisher);
        using (BoundExpression? splitExpr = BoundExpression.Compile("RouteSplit(5)", new EmptySchema(), QueryContext(), splitHostCtx, out ExpressionFailure? bf))
        {
            Assert.Null(bf);
            Assert.True(splitExpr!.Evaluate(EmptyRow.Instance), splitExpr.LastFailure?.ToString());
            Assert.Equal(4, (int)splitExpr.Value.Int64);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static OwnedVariant CreateDt2Variant(int year, int month, int day, int hour, int minute, int second, int frac7)
    {
        long ticks = new DateTime(year, month, day).Ticks;
        long days = ticks / ExtendedDateTimeValue.TicksPerDay;
        long timeTicks = ((hour * 3600L + minute * 60L + second) * ExtendedDateTimeValue.TicksPerSecond) + frac7;
        var val = new ExtendedDateTimeValue(days, timeTicks);
        nint psa = SafeArrays.Create(VarType.UI1, (0, ExtendedDateTimeCodec.PayloadBytes));
        byte* dst = (byte*)SafeArrays.ElementPointer(psa, 0);
        ExtendedDateTimeCodec.Encode(val, ExtendedDateTimeWriteMode.DaoTable, new Span<byte>(dst, ExtendedDateTimeCodec.PayloadBytes));
        return OwnedVariant.TakeArray(psa, VarType.UI1);
    }

    private static TableDefinition BinaryTable() => new()
    {
        FirstPage = 42,
        Segments = [],
        RowCount = 0,
        TableType = 0x4E,
        MaxColumns = 2,
        VariableColumns = 2,
        ColumnCount = 2,
        LogicalIndexCount = 0,
        RealIndexCount = 0,
        OwnedMap = default,
        FreeMap = default,
        Columns =
        [
            new ColumnDescriptor { Ordinal = 0, Name = "B", TypeCode = NativeTypes.Binary, PhysicalNumber = 0, VariableIndex = 0, ColumnId = 0, TypeInfo = 0, Flags = 0x02, ExtendedFlags = 0, FixedOffset = 0, IsFixed = false, Length = 20 },
            new ColumnDescriptor { Ordinal = 1, Name = "O", TypeCode = NativeTypes.Ole, PhysicalNumber = 1, VariableIndex = 1, ColumnId = 1, TypeInfo = 0, Flags = 0x02, ExtendedFlags = 0, FixedOffset = 0, IsFixed = false, Length = 0 },
        ],
    };

    private sealed class Dt2PairSchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Name && node.Text is not null)
            {
                if (node.Text.Equals("D", StringComparison.OrdinalIgnoreCase))
                {
                    return new SlotBinding(0, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true);
                }
                if (node.Text.Equals("D2", StringComparison.OrdinalIgnoreCase))
                {
                    return new SlotBinding(1, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Field, IsExtendedDateTime: true);
                }
            }
            return null;
        }
    }

    private sealed class EmptySchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class ArrayRow(params NativeVariant[] slots) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => slots[slot];
    }

    private sealed class CursorRow(IRecordCursor cursor) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => source == 0 ? cursor : null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SingleRowCursor(TableDefinition table, NativeValue[] values) : IRecordCursor
    {
        public TableDefinition Table => table;
        public bool Bof => false;
        public bool Eof => false;
        public bool NoMatch => false;
        public long RecordCount => 1;
        public MoveOutcome MoveFirst() => MoveOutcome.NotSupported;
        public MoveOutcome MoveLast() => MoveOutcome.NotSupported;
        public MoveOutcome MoveNext() => MoveOutcome.NotSupported;
        public MoveOutcome MovePrevious() => MoveOutcome.NotSupported;
        public MoveOutcome Move(long rows) => MoveOutcome.NotSupported;
        public byte[]? GetBookmark(out CursorFailure? failure) { failure = CursorFailure.NotObserved; return null; }
        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => CursorFailure.NotObserved;
        public FieldResult Read(ColumnDescriptor column) => FieldResult.Of(values[column.PhysicalNumber]);
        public TextFieldRead ReadText(ColumnDescriptor column) => new(Read(column));
        public void Dispose() { }
    }

    private sealed class DelegateInvoker(string providerIdentity, Func<HostInvokeRequest, HostInvokeOutcome> callback) : IHostInvokerOwner
    {
        public string ProviderIdentity { get; } = providerIdentity;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;
        public IHostInvokerOwner Retain() => this;
        public HostInvokeOutcome Invoke(HostInvokeRequest request) => callback(request);
        public void Dispose() { }
    }

    private sealed class AaRingContractionCollation : TextCollation
    {
        public override string Identity => "test-aa-aring";

        public override int Compare(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
        {
            string normL = left.ToString().ToLowerInvariant().Replace("aa", "å", StringComparison.Ordinal);
            string normR = right.ToString().ToLowerInvariant().Replace("aa", "å", StringComparison.Ordinal);
            return string.CompareOrdinal(normL, normR);
        }
    }

    private sealed class ThreadTrackingInvoker(string providerIdentity) : IHostInvokerOwner
    {
        private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
        private int _activeRetains;
        private int _foreignThreadDisposeCalls;
        private int _lastDisposeThreadId;

        public string ProviderIdentity { get; } = providerIdentity;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext => HostApartmentContext.CurrentSta("test-sta");
        public int ActiveRetains => Volatile.Read(ref _activeRetains);
        public int ForeignThreadDisposeCalls => Volatile.Read(ref _foreignThreadDisposeCalls);
        public int LastDisposeThreadId => Volatile.Read(ref _lastDisposeThreadId);

        public IHostInvokerOwner Retain()
        {
            Interlocked.Increment(ref _activeRetains);
            return this;
        }

        public HostInvokeOutcome Invoke(HostInvokeRequest request) =>
            HostInvokeOutcome.Success(OwnedVariant.FromText("hello"));

        public void Dispose()
        {
            int tid = Environment.CurrentManagedThreadId;
            Volatile.Write(ref _lastDisposeThreadId, tid);
            Interlocked.Decrement(ref _activeRetains);
            if (tid != _ownerThreadId)
            {
                Interlocked.Increment(ref _foreignThreadDisposeCalls);
            }
        }
    }
}
