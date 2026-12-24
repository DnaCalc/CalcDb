using System.Runtime.InteropServices;

using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Values.Windows;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave 108 Track 1 expression &amp; host-safety regression tests (<c>II-10</c> §§10, 14, 22–27, <c>W-06</c>,
/// <c>R-EXPR-1</c>, <c>F-92</c>/<c>F-93</c>/<c>F-94</c>, <c>BUG-CRB-017</c>, <c>BUG-CRB-030</c>, <c>BUG-CRB-048</c>).
/// </summary>
public sealed unsafe class Wave108ExpressionsSafetyTests
{
    private static ExpressionContext QueryContext(uint lcid = 1033) =>
        new(
            lcid,
            TextCompareMode.Database,
            DatabaseCollation.For(new TextSortOrder(0x0409, 0, 0)),
            ExpressionUse.Query,
            OperatingSystem.IsWindows() ? WindowsTextCollation.For(lcid) : PortableTextCollation.For(lcid));

    // -------------------------------------------------------------------------
    // Bundle 1 (BUG-CRB-017): HostOperationScope leak, ByRefAliasCell validation, indexed writebackHandler
    // -------------------------------------------------------------------------

    [Fact]
    public void BoundExpression_one_shot_Evaluate_does_not_leak_occurrences_while_explicit_occurrence_replays_and_disposes()
    {
        int callCount = 0;
        using var registry = new HostFunctionRegistry();
        using var invoker = new DelegateInvoker("Host.LeakCheck", _ =>
        {
            int n = ++callCount;
            return HostInvokeOutcome.Success(OwnedVariant.FromText($"val-{n}"));
        });
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "MakeStr",
            ProviderIdentity = "Host.LeakCheck",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.leakcheck.makestr",
            InvokerOwner = invoker,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.leakcheck.makestr"]));
        using var scope = new HostOperationScope();
        var hostCtx = new ExpressionHostContext(HostExpressionRoute.OptInDnaHost, publisher, registry, operationScope: scope);

        using BoundExpression expr = BoundExpression.Compile("MakeStr()", new EmptySchema(), QueryContext(), hostCtx, out ExpressionFailure? bf)!;
        Assert.Null(bf);

        // 1. One-shot Evaluate(row) must NOT retain accepted-occurrence clones in _acceptedOccurrences.
        for (int i = 0; i < 20; i++)
        {
            Assert.True(expr.Evaluate(EmptyRow.Instance), expr.LastFailure?.ToString());
            Assert.Equal($"val-{i + 1}", Bstrs.Chars(expr.Value.Pointer).ToString());
            Assert.Equal(0, scope.AcceptedOccurrenceCount);
        }
        Assert.Equal(20, callCount);

        // 2. Explicit occurrence ID retains one receipt, replays without re-invoking, and frees on AdvanceOperationIncarnation.
        Assert.True(expr.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 777), expr.LastFailure?.ToString());
        Assert.Equal("val-21", Bstrs.Chars(expr.Value.Pointer).ToString());
        Assert.Equal(21, callCount);
        Assert.Equal(1, scope.AcceptedOccurrenceCount);

        Assert.True(expr.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 777), expr.LastFailure?.ToString());
        Assert.Equal("val-21", Bstrs.Chars(expr.Value.Pointer).ToString());
        Assert.Equal(21, callCount); // Replayed, not re-executed.
        Assert.Equal(1, scope.AcceptedOccurrenceCount);

        scope.AdvanceOperationIncarnation();
        Assert.Equal(0, scope.AcceptedOccurrenceCount);

        // New incarnation re-invokes and retains again; ClearAcceptedOccurrences and Dispose drain deterministically.
        Assert.True(expr.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 777), expr.LastFailure?.ToString());
        Assert.Equal("val-22", Bstrs.Chars(expr.Value.Pointer).ToString());
        Assert.Equal(22, callCount);
        Assert.Equal(1, scope.AcceptedOccurrenceCount);

        scope.ClearAcceptedOccurrences();
        Assert.Equal(0, scope.AcceptedOccurrenceCount);

        Assert.True(expr.Evaluate(EmptyRow.Instance, explicitInputOccurrence: 778), expr.LastFailure?.ToString());
        Assert.Equal(1, scope.AcceptedOccurrenceCount);

        scope.Dispose();
        Assert.Equal(0, scope.AcceptedOccurrenceCount);
    }

    [Fact]
    public void HostOperationScope_RequestClose_drains_accepted_occurrences_and_prevents_new_retentions()
    {
        using var registry = new HostFunctionRegistry();
        using var invoker = new DelegateInvoker("Host.CloseDrain", _ => HostInvokeOutcome.Success(OwnedVariant.FromText("payload")));
        FunctionDescriptor desc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "CloseDrainFn",
            ProviderIdentity = "Host.CloseDrain",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.closedrain.fn",
            InvokerOwner = invoker,
        });
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.closedrain.fn"]));
        using var scope = new HostOperationScope();

        using (HostInvocationOutcome ok = HostInvocation.PrepareAndExecute(
            desc, registry, publisher, scope, [], HostExpressionRoute.OptInDnaHost, 1033,
            expressionNodeId: 1, inputOccurrence: 99, enableOccurrenceReplayProtection: true))
        {
            Assert.True(ok.Succeeded);
            Assert.Equal(1, scope.AcceptedOccurrenceCount);
        }

        Assert.Equal(CloseDisposition.Immediate, scope.RequestClose());
        Assert.Equal(0, scope.AcceptedOccurrenceCount);
    }

    [Fact]
    public void HostInvocation_TryPrepareArgument_refuses_incompatible_ByRefAliasCell_types_before_provider_entry()
    {
        int invokeCount = 0;
        using var registry = new HostFunctionRegistry();
        using var invoker = new DelegateInvoker("Host.AliasCheck", _ =>
        {
            invokeCount++;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(1));
        });

        FunctionDescriptor variantByRef = registry.Register(new FunctionRegistration
        {
            CanonicalName = "AcceptVarByRef",
            ProviderIdentity = "Host.AliasCheck",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByRefParameter("v", 0, VarType.Variant, ArgumentAliasPolicy.PreserveByRefAlias)],
            PolicyCapabilityIdentity = "dna.host.aliascheck.all",
            InvokerOwner = invoker,
        });
        FunctionDescriptor i4ByRef = registry.Register(new FunctionRegistration
        {
            CanonicalName = "AcceptI4ByRef",
            ProviderIdentity = "Host.AliasCheck",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByRefParameter("n", 0, VarType.I4, ArgumentAliasPolicy.PreserveByRefAlias)],
            PolicyCapabilityIdentity = "dna.host.aliascheck.all",
            InvokerOwner = invoker,
        });
        FunctionDescriptor mixedPair = registry.Register(new FunctionRegistration
        {
            CanonicalName = "AcceptMixedPair",
            ProviderIdentity = "Host.AliasCheck",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts =
            [
                ArgumentContract.ByRefParameter("v", 0, VarType.Variant, ArgumentAliasPolicy.PreserveByRefAlias),
                ArgumentContract.ByRefParameter("n", 1, VarType.I4, ArgumentAliasPolicy.PreserveByRefAlias),
            ],
            PolicyCapabilityIdentity = "dna.host.aliascheck.all",
            InvokerOwner = invoker,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.aliascheck.all"]));
        using var scope = new HostOperationScope();

        // 1. I4 alias cell passed to ByRef Variant refuses cleanly before entry.
        using (var i4Cell = new ByRefAliasCell(1, "i4Var", VarType.I4, OwnedVariant.FromInt32(5)))
        using (HostInvocationOutcome r1 = HostInvocation.PrepareAndExecute(
            variantByRef, registry, publisher, scope, [HostCallInput.Alias(i4Cell, 10)], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(r1.Succeeded);
            Assert.Equal(ExternalEntryState.NotEntered, r1.EntryState);
            Assert.Equal(SandboxAdmissionCause.BindingTypeFailure, r1.AdmissionCause);
            Assert.Equal("NotModelled.IncompatibleByRefAlias", r1.Failure!.NotModelled);
        }

        // 2. Variant alias cell (even holding runtime I4) passed to ByRef I4 refuses cleanly before entry.
        using (var varCell = new ByRefAliasCell(2, "varCell", VarType.Variant, OwnedVariant.FromInt32(5)))
        using (HostInvocationOutcome r2 = HostInvocation.PrepareAndExecute(
            i4ByRef, registry, publisher, scope, [HostCallInput.Alias(varCell, 11)], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(r2.Succeeded);
            Assert.Equal(ExternalEntryState.NotEntered, r2.EntryState);
            Assert.Equal("NotModelled.IncompatibleByRefAlias", r2.Failure!.NotModelled);
        }

        // 3. Same alias cell passed to (ByRef Variant, ByRef I4) refuses cleanly before entry.
        using (var varCell2 = new ByRefAliasCell(3, "sharedVar", VarType.Variant, OwnedVariant.FromInt32(5)))
        using (HostInvocationOutcome r3 = HostInvocation.PrepareAndExecute(
            mixedPair, registry, publisher, scope,
            [HostCallInput.Alias(varCell2, 12), HostCallInput.Alias(varCell2, 13)],
            HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(r3.Succeeded);
            Assert.Equal(ExternalEntryState.NotEntered, r3.EntryState);
            Assert.Equal("NotModelled.IncompatibleByRefAlias", r3.Failure!.NotModelled);
        }

        // 4. I4 alias cell holding runtime BSTR refuses cleanly before entry.
        using (var corruptCell = new ByRefAliasCell(4, "badRuntime", VarType.I4, OwnedVariant.FromText("oops")))
        using (HostInvocationOutcome r4 = HostInvocation.PrepareAndExecute(
            i4ByRef, registry, publisher, scope, [HostCallInput.Alias(corruptCell, 14)], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.False(r4.Succeeded);
            Assert.Equal(ExternalEntryState.NotEntered, r4.EntryState);
            Assert.Equal("NotModelled.IncompatibleByRefAlias", r4.Failure!.NotModelled);
        }

        Assert.Equal(0, invokeCount);

        // 5. Compatible Variant alias cell -> ByRef Variant succeeds.
        using (var okVarCell = new ByRefAliasCell(5, "okVar", VarType.Variant, OwnedVariant.FromText("hello")))
        using (HostInvocationOutcome ok = HostInvocation.PrepareAndExecute(
            variantByRef, registry, publisher, scope, [HostCallInput.Alias(okVarCell, 15)], HostExpressionRoute.OptInDnaHost, 1033))
        {
            Assert.True(ok.Succeeded, ok.Failure?.ToString());
        }
        Assert.Equal(1, invokeCount);
    }

    [Fact]
    public void HostInvocation_argumentWritebackHandler_receives_each_ByRef_CallFrameArgument_in_order()
    {
        using var registry = new HostFunctionRegistry();
        using var invoker = new DelegateInvoker("Host.Writeback", _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(42)));
        FunctionDescriptor desc = registry.Register(new FunctionRegistration
        {
            CanonicalName = "ThreeArgs",
            ProviderIdentity = "Host.Writeback",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts =
            [
                ArgumentContract.ByRefParameter("firstRef", 0, VarType.I4, ArgumentAliasPolicy.PreserveByRefAlias),
                ArgumentContract.ByValTyped("middleVal", 1, VarType.I4),
                ArgumentContract.ByRefParameter("lastRef", 2, VarType.I4, ArgumentAliasPolicy.PreserveByRefAlias),
            ],
            PolicyCapabilityIdentity = "dna.host.writeback.threeargs",
            InvokerOwner = invoker,
        });

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.writeback.threeargs"]));
        using var scope = new HostOperationScope();
        using var cell0 = new ByRefAliasCell(10, "a", VarType.I4, OwnedVariant.FromInt32(1));
        using var cell2 = new ByRefAliasCell(20, "c", VarType.I4, OwnedVariant.FromInt32(3));

        var observed = new List<(int LogicalIndex, string ParamName, long? AliasGroupId)>();
        int step = 0;

        using HostInvocationOutcome outcome = HostInvocation.PrepareAndExecute(
            desc,
            registry,
            publisher,
            scope,
            [
                HostCallInput.Alias(cell0, 1),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }, 2),
                HostCallInput.Alias(cell2, 3),
            ],
            HostExpressionRoute.OptInDnaHost,
            1033,
            argumentWritebackHandler: (_, arg, _) =>
            {
                observed.Add((arg.LogicalIndex, arg.ParameterName, arg.AliasCell?.AliasGroupId));
                return new WritebackReceipt(step++, arg.LogicalIndex, arg.AliasCell?.AliasGroupId, Completed: true, ReenteredAfterWriteback: false);
            });

        Assert.True(outcome.Succeeded, outcome.Failure?.ToString());
        Assert.Equal([(0, "firstRef", 10L), (2, "lastRef", 20L)], observed);
        Assert.Equal(2, outcome.WritebackReceipts.Count);
        Assert.Equal(0, outcome.WritebackReceipts[0].LogicalArgumentIndex);
        Assert.Equal(2, outcome.WritebackReceipts[1].LogicalArgumentIndex);

        // Passing both handlers simultaneously is rejected explicitly.
        Assert.Throws<ArgumentException>(() => HostInvocation.PrepareAndExecute(
            desc,
            registry,
            publisher,
            scope,
            [
                HostCallInput.Alias(cell0, 1),
                HostCallInput.Value(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 }, 2),
                HostCallInput.Alias(cell2, 3),
            ],
            HostExpressionRoute.OptInDnaHost,
            1033,
            writebackHandler: (_, _) => new WritebackReceipt(0, 0, null, true, false),
            argumentWritebackHandler: (_, arg, _) => new WritebackReceipt(0, arg.LogicalIndex, null, true, false)));
    }

    // -------------------------------------------------------------------------
    // Bundle 2 (BUG-CRB-030): Odd-byte BSTR byte functions, Replace width fold, DomainCallPlan, SandboxPolicy
    // -------------------------------------------------------------------------

    [Fact]
    public void Byte_string_functions_preserve_odd_byte_BSTRs_from_StrConv_128()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // evidence/r-q47-bigint-expr-edges/locale-strconv-lcid-matrix-accdb (#302, #324, #335):
        // StrConv('ABC', 128) yields a 3-byte odd-length BSTR; InStrB/LeftB/RightB/MidB read & slice all raw bytes.
        AssertInt32("InStrB(StrConv('XYZ', 128), StrConv('Q', 128))", 0);
        AssertInt32("InStrB(StrConv('ABC', 128), StrConv('BC', 128))", 2);
        AssertInt32("InStrB(StrConv('ABC', 128), StrConv('C', 128))", 3);
        AssertInt32("InStrB(2, StrConv('ABC', 128), StrConv('C', 128))", 3);
        AssertInt32("InStrB(4, StrConv('ABC', 128), StrConv('C', 128))", 0);

        AssertInt32("LenB(LeftB(StrConv('ABC', 128), 1))", 1);
        AssertText("StrConv(LeftB(StrConv('ABC', 128), 1), 64)", "A");
        AssertInt32("LenB(LeftB(StrConv('ABC', 128), 3))", 3);
        AssertText("StrConv(LeftB(StrConv('ABC', 128), 3), 64)", "ABC");

        AssertInt32("LenB(RightB(StrConv('ABC', 128), 1))", 1);
        AssertInt16("AscB(RightB(StrConv('ABC', 128), 1))", 67);
        AssertText("StrConv(RightB(StrConv('ABC', 128), 1), 64)", "C");

        AssertInt32("LenB(MidB(StrConv('ABC', 128), 2, 1))", 1);
        AssertText("StrConv(MidB(StrConv('ABC', 128), 2, 1), 64)", "B");
        AssertInt32("LenB(MidB(StrConv('ABC', 128), 3))", 1);
        AssertText("StrConv(MidB(StrConv('ABC', 128), 3), 64)", "C");

        // Recorded UTF-16LE Bstrs.Chars projections remain intact (r-def-expr-sql/expr-bytes-instrb-rightb, r-expr-1/inv-string-functions).
        AssertText("LeftB('aä', 3)", "a");
        AssertText("RightB('aä', 1)", "");
        AssertText("MidB('abcd', 2)", "戀挀搀");
    }

    [Fact]
    public void Replace_width_fold_guard_holds_across_compare_1_and_2()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // r-def-expr-sql/str-stored-case-trim-reverse call 50[19] (line 3407): fullwidth ASCII vs ASCII does not match.
        AssertText("Replace('\uFF21', 'a', 'X', 1, -1, 1)", "\uFF21");
        AssertText("Replace('\uFF21', 'a', 'X', 1, -1, 2)", "\uFF21");

        // Unprobed width-folding pairs (fullwidth case fold and halfwidth katakana) refuse honestly under compare 1 and 2.
        foreach (string expr in new[]
        {
            "Replace('\uFF21', '\uFF41', 'X', 1, -1, 1)",
            "Replace('\uFF21', '\uFF41', 'X', 1, -1, 2)",
            "Replace('\uFF71', '\u30A2', 'X', 1, -1, 1)",
            "Replace('\uFF71', '\u30A2', 'X', 1, -1, 2)",
        })
        {
            using BoundExpression compiled = BoundExpression.Compile(expr, new EmptySchema(), QueryContext(), out ExpressionFailure? bf)!;
            Assert.Null(bf);
            Assert.False(compiled.Evaluate(EmptyRow.Instance));
            Assert.Equal("NotModelled.ReplaceWidthFold", compiled.LastFailure!.NotModelled);
        }
    }

    [Theory]
    [InlineData("[MyTable]", "MyTable")]
    [InlineData(" [My Table] ", "My Table")]
    [InlineData("[A]]B]", "A]B")]
    [InlineData("[Db].[MyTable]", "[Db].[MyTable]")]
    [InlineData("[A]]B].[C]", "[A]]B].[C]")]
    [InlineData("`MyTable`", "MyTable")]
    [InlineData("`A``B`", "A`B")]
    [InlineData("`Db`.`MyTable`", "`Db`.`MyTable`")]
    [InlineData("PlainTable", "PlainTable")]
    public void DomainCallPlan_NormalizeDomainName_handles_single_and_multipart_quoted_names(string raw, string expected)
    {
        Assert.Equal(expected, DomainCallPlan.NormalizeDomainName(raw));
        Assert.Throws<ArgumentNullException>(() => DomainCallPlan.NormalizeDomainName(null!));
    }

    [Fact]
    public void DomainCallPlan_recognizes_Screen_and_TempVars_capabilities_and_inspects_literal_Eval()
    {
        Assert.True(DomainCallPlan.IsHostNamespaceReference("Forms!F!X"));
        Assert.True(DomainCallPlan.IsHostNamespaceReference("Forms.F"));
        Assert.True(DomainCallPlan.IsHostNamespaceReference("Reports!R!X"));
        Assert.True(DomainCallPlan.IsHostNamespaceReference("Reports.R"));
        Assert.True(DomainCallPlan.IsHostNamespaceReference("Screen!ActiveForm"));
        Assert.True(DomainCallPlan.IsHostNamespaceReference("Screen.ActiveForm"));
        Assert.True(DomainCallPlan.IsHostNamespaceReference("TempVars!UserId"));
        Assert.True(DomainCallPlan.IsHostNamespaceReference("TempVars.Item"));
        Assert.False(DomainCallPlan.IsHostNamespaceReference("Orders.Total"));

        using var registry = new HostFunctionRegistry();
        using var invoker = new DelegateInvoker("DnaProv", _ => HostInvokeOutcome.Success(OwnedVariant.FromInt32(1)));
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "MyDnaUdf",
            ProviderIdentity = "DnaProv",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            PolicyCapabilityIdentity = "dna.host.dnaprov.mydnaudf",
            InvokerOwner = invoker,
        });
        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost(["dna.host.dnaprov.mydnaudf"]));
        var hostCtx = ExpressionHostContext.OptInDnaHost(registry, publisher);
        var dbBinding = new DomainDatabaseBinding("db1", "ws1", 1, HostExpressionRoute.OptInDnaHost);

        // 1. Distinct capability IDs for Forms/Reports/Screen/TempVars.
        foreach ((string expr, string expectedCap) in new[]
        {
            ("Forms!F!X", "access.host.forms"),
            ("Reports.R", "access.host.reports"),
            ("Screen.ActiveForm", "access.host.screen"),
            ("TempVars!UserId", "access.host.tempvars"),
        })
        {
            Assert.True(DomainCallPlan.TryCreate(
                DomainFunction.DLookup, "owner", dbBinding, "Col", "[Items]", $"ID = {expr}",
                ExpressionUse.Query, hostCtx, catalogSource: null,
                out DomainCallPlan? plan, out ExpressionFailure? fail, out _), fail?.ToString());
            Assert.NotNull(plan);
            using (plan)
            {
                Assert.Contains(expr, plan.HostNamespaceDependencies);
                Assert.Contains(plan.Portability.Dependencies, d =>
                    d.Kind == PortabilityKind.AccessHostRequired && d.CapabilityIdentity == expectedCap);
            }
        }

        // 2. Standalone BoundExpression refuses Screen.ActiveForm and TempVars!UserId as MissingHostContext (never implicit SQL parameter).
        var standaloneHost = ExpressionHostContext.StandaloneDefault();
        foreach (string nsExpr in new[] { "Screen.ActiveForm", "TempVars!UserId", "TempVars.Item" })
        {
            Assert.Null(BoundExpression.Compile(nsExpr, new EmptySchema(), QueryContext(), standaloneHost, out ExpressionFailure? nsFail, out SandboxAdmissionCause nsCause));
            Assert.Equal(SandboxAdmissionCause.MissingHostContext, nsCause);
            Assert.Equal(3061, nsFail!.Number);
        }

        // 3. Literal Eval("MyDnaUdf() + TempVars!X") recursively inspects inner host UDF + TempVars namespace.
        Assert.True(DomainCallPlan.TryCreate(
            DomainFunction.DLookup, "owner", dbBinding, "Eval('MyDnaUdf() + TempVars!X')", "Items", null,
            ExpressionUse.Query, hostCtx, catalogSource: null,
            out DomainCallPlan? evalPlan, out ExpressionFailure? evalFail, out _), evalFail?.ToString());
        Assert.NotNull(evalPlan);
        using (evalPlan)
        {
            Assert.Contains(evalPlan.FunctionDependencies, f => f.CanonicalName == "MyDnaUdf");
            Assert.Contains("TempVars!X", evalPlan.HostNamespaceDependencies);
            Assert.Contains(evalPlan.Portability.Dependencies, d =>
                d.Kind == PortabilityKind.AccessHostRequired && d.CapabilityIdentity == "access.host.eval");
            Assert.Contains(evalPlan.Portability.Dependencies, d =>
                d.Kind == PortabilityKind.OptInDnaHostRequired && d.CapabilityIdentity == "dna.host.dnaprov.mydnaudf");
            Assert.Contains(evalPlan.Portability.Dependencies, d =>
                d.Kind == PortabilityKind.AccessHostRequired && d.CapabilityIdentity == "access.host.tempvars");
        }

        // 4. Literal Eval containing dynamic Eval(Col) or unparseable syntax records UnresolvedDynamic.
        Assert.True(DomainCallPlan.TryCreate(
            DomainFunction.DLookup, "owner", dbBinding, "Eval('Eval(Col)')", "Items", null,
            ExpressionUse.Query, hostCtx, catalogSource: null,
            out DomainCallPlan? nestedDyn, out _, out _));
        Assert.NotNull(nestedDyn);
        using (nestedDyn)
        {
            Assert.Contains(nestedDyn.Portability.Dependencies, d => d.Kind == PortabilityKind.UnresolvedDynamic);
        }

        Assert.True(DomainCallPlan.TryCreate(
            DomainFunction.DLookup, "owner", dbBinding, "Eval('1 + (')", "Items", null,
            ExpressionUse.Query, hostCtx, catalogSource: null,
            out DomainCallPlan? badEval, out _, out _));
        Assert.NotNull(badEval);
        using (badEval)
        {
            Assert.Contains(badEval.Portability.Dependencies, d => d.Kind == PortabilityKind.UnresolvedDynamic);
        }

        // 5. Deeply nested literal Eval stops cleanly at MaxEvalInspectionDepth with UnresolvedDynamic.
        string deep = "1";
        for (int i = 0; i < 10; i++)
        {
            deep = $"Eval(\"{deep.Replace("\"", "\"\"", StringComparison.Ordinal)}\")";
        }
        Assert.True(DomainCallPlan.TryCreate(
            DomainFunction.DLookup, "owner", dbBinding, deep, "Items", null,
            ExpressionUse.Query, hostCtx, catalogSource: null,
            out DomainCallPlan? deepPlan, out _, out _));
        Assert.NotNull(deepPlan);
        using (deepPlan)
        {
            Assert.Contains(deepPlan.Portability.Dependencies, d => d.Kind == PortabilityKind.UnresolvedDynamic);
        }
    }

    [Fact]
    public void SandboxPolicy_rejects_builtin_unknown_enforces_empty_allowlist_and_leaf_grant_precedence()
    {
        // 1. Default factories explicitly include builtin.* and reject builtin.unknown.*.
        foreach (SandboxPolicy policy in new[]
        {
            SandboxPolicy.CreateStandaloneDefault(),
            SandboxPolicy.CreateAccessHostDefault(),
            SandboxPolicy.CreateOptInDnaHost([]),
        })
        {
            Assert.Equal(SandboxAdmissionCause.Allowed,
                policy.EvaluateCapability(HostCapabilityIds.BuiltinScalar, FunctionSemanticFamily.Builtin, HostExpressionRoute.StandaloneDao));
            Assert.Equal(SandboxAdmissionCause.Allowed,
                policy.EvaluateCapability(HostCapabilityIds.BuiltinClock, FunctionSemanticFamily.Builtin, HostExpressionRoute.StandaloneDao));
            Assert.Equal(SandboxAdmissionCause.UnknownCapabilityMetadata,
                policy.EvaluateCapability("builtin.unknown.mystery", FunctionSemanticFamily.Builtin, HostExpressionRoute.StandaloneDao));
        }

        // 2. Empty allowlist blocks builtin.* instead of bypassing via StartsWith("builtin.").
        var emptyPolicy = new SandboxPolicy(
            SandboxMode.Mode2,
            "empty-builtins",
            1,
            HostKind.Standalone,
            allowedCapabilities: []);
        Assert.Equal(SandboxAdmissionCause.PolicyDenied,
            emptyPolicy.EvaluateCapability(HostCapabilityIds.BuiltinScalar, FunctionSemanticFamily.Builtin, HostExpressionRoute.StandaloneDao));
        Assert.Equal(SandboxAdmissionCause.UnknownCapabilityMetadata,
            emptyPolicy.EvaluateCapability("builtin.unknown.mystery", FunctionSemanticFamily.Builtin, HostExpressionRoute.StandaloneDao));

        // 3. RevokeCapability("domain.*") then GrantCapability("domain.dlookup") admits only domain.dlookup.
        var pub = new SandboxPolicyPublisher(SandboxPolicy.CreateStandaloneDefault());
        pub.RevokeCapability("domain.*");
        Assert.Equal(SandboxAdmissionCause.PolicyDenied,
            pub.Current.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));
        Assert.Equal(SandboxAdmissionCause.PolicyDenied,
            pub.Current.EvaluateCapability("domain.dsum", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));

        pub.GrantCapability("domain.dlookup");
        Assert.Equal(SandboxAdmissionCause.Allowed,
            pub.Current.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));
        Assert.Equal(SandboxAdmissionCause.PolicyDenied,
            pub.Current.EvaluateCapability("domain.dsum", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));

        // 4. Subsequent exact leaf revocation or wildcard revocation revokes domain.dlookup again (monotone).
        pub.RevokeCapability("domain.dlookup");
        Assert.Equal(SandboxAdmissionCause.PolicyDenied,
            pub.Current.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));

        // Exact leaf block wins even after wildcard grant.
        pub.GrantCapability("domain.*");
        Assert.Equal(SandboxAdmissionCause.PolicyDenied,
            pub.Current.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));
        Assert.Equal(SandboxAdmissionCause.Allowed,
            pub.Current.EvaluateCapability("domain.dsum", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));

        // Wildcard revoke wipes prior leaf overrides too.
        pub.GrantCapability("domain.dlookup");
        Assert.Equal(SandboxAdmissionCause.Allowed,
            pub.Current.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));
        pub.RevokeCapability("domain.*");
        Assert.Equal(SandboxAdmissionCause.PolicyDenied,
            pub.Current.EvaluateCapability("domain.dlookup", FunctionSemanticFamily.Database, HostExpressionRoute.StandaloneDao));
    }

    // -------------------------------------------------------------------------
    // Bundle 3 (BUG-CRB-048): IsObject/IsMissing, Partition precision/overflow, Choose NaN, EvalStr
    // -------------------------------------------------------------------------

    [Fact]
    public void IsObject_and_IsMissing_inspect_runtime_variant_tags()
    {
        var schema = new SingleVariantColumnSchema("V");

        using BoundExpression isObj = BoundExpression.Compile("IsObject(V)", schema, QueryContext(), out ExpressionFailure? f1)!;
        using BoundExpression isMiss = BoundExpression.Compile("IsMissing(V)", schema, QueryContext(), out ExpressionFailure? f2)!;
        Assert.Null(f1);
        Assert.Null(f2);

        // VT_DISPATCH and VT_UNKNOWN (null object pointer = Nothing, still an object variant tag) -> IsObject = -1, IsMissing = 0.
        AssertSlotPredicate(isObj, new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = 0 }, -1);
        AssertSlotPredicate(isObj, new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = 0 }, -1);
        AssertSlotPredicate(isObj, new NativeVariant { Vt = (ushort)(VarType.Array | VarType.Dispatch), Pointer = 0 }, 0);
        AssertSlotPredicate(isObj, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, 0);
        AssertSlotPredicate(isObj, new NativeVariant { Vt = (ushort)VarType.Null }, 0);

        // VT_ERROR with DISP_E_PARAMNOTFOUND (0x80020004) -> IsMissing = -1; other SCODE or scalar -> 0.
        AssertSlotPredicate(isMiss, new NativeVariant { Vt = (ushort)VarType.Error, Int64 = unchecked((uint)AutomationErrorProjection.MissingSCode) }, -1);
        AssertSlotPredicate(isMiss, new NativeVariant { Vt = (ushort)VarType.Error, Int64 = unchecked((uint)0x80020005) }, 0);
        AssertSlotPredicate(isMiss, new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 }, 0);
        AssertSlotPredicate(isMiss, new NativeVariant { Vt = (ushort)VarType.Null }, 0);
        AssertSlotPredicate(isMiss, new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = 0 }, 0);
    }

    [Fact]
    public void Partition_preserves_Int64_and_Decimal_precision_and_overflows_on_NaN_or_out_of_range()
    {
        var schema = new SingleVariantColumnSchema("N");
        using BoundExpression part = BoundExpression.Compile("Partition(N, 0, 10, 2)", schema, QueryContext(), out ExpressionFailure? bf)!;
        Assert.Null(bf);

        // VT_I8 Int64.MaxValue must NOT round to 2^63 and wrap to long.MinValue ("  :-1").
        Assert.True(part.Evaluate(new SingleVariantRow(new NativeVariant { Vt = (ushort)VarType.I8, Int64 = long.MaxValue })), part.LastFailure?.ToString());
        Assert.Equal("11:  ", Bstrs.Chars(part.Value.Pointer).ToString());

        Assert.True(part.Evaluate(new SingleVariantRow(new NativeVariant { Vt = (ushort)VarType.I8, Int64 = long.MinValue })), part.LastFailure?.ToString());
        Assert.Equal("  :-1", Bstrs.Chars(part.Value.Pointer).ToString());

        // VT_DECIMAL Int64.MaxValue and Int64.MinValue keep exact precision.
        using (OwnedVariant decMax = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(long.MaxValue)))
        {
            Assert.True(part.Evaluate(new SingleVariantRow(*decMax.Pointer)), part.LastFailure?.ToString());
            Assert.Equal("11:  ", Bstrs.Chars(part.Value.Pointer).ToString());
        }
        using (OwnedVariant decMin = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(long.MinValue)))
        {
            Assert.True(part.Evaluate(new SingleVariantRow(*decMin.Pointer)), part.LastFailure?.ToString());
            Assert.Equal("  :-1", Bstrs.Chars(part.Value.Pointer).ToString());
        }

        // Out-of-Int64-range VT_DECIMAL overflows with ACE 6.
        using (OwnedVariant decOver = OwnedVariant.FromDecimal(DecimalValue.FromDecimal((decimal)long.MaxValue + 1m)))
        {
            Assert.False(part.Evaluate(new SingleVariantRow(*decOver.Pointer)));
            Assert.Equal(AceError.Overflow, part.LastFailure!.Number);
        }

        // Double NaN, Infinity, 2^63, and -1E30 overflow with ACE 6 (never wrapping to long.MinValue).
        foreach (double bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 9223372036854775808.0, 1e30, -1e30 })
        {
            Assert.False(part.Evaluate(new SingleVariantRow(new NativeVariant { Vt = (ushort)VarType.R8, Double = bad })));
            Assert.Equal(AceError.Overflow, part.LastFailure!.Number);
        }

        // SQL-expression NaN from PPmt(1E-300, 1, 12, 10000) fails ACE Overflow 6 cleanly.
        AssertEvalAce("Partition(PPmt(1E-300, 1, 12, 10000), 0, 10, 2)", AceError.Overflow);
    }

    [Fact]
    public void Choose_with_NaN_index_returns_Null_without_IndexOutOfRangeException()
    {
        // PPmt(1E-300, 1, 12, 10000) yields NaN (r-def-expr-sql/expr-financial-ppmt-ipmt-pmt);
        // Choose(NaN, ...) must return Null instead of casting NaN to int.MinValue and throwing.
        AssertNull("Choose(PPmt(1E-300, 1, 12, 10000), 'a', 'b')");

        var schema = new SingleVariantColumnSchema("Idx");
        using BoundExpression expr = BoundExpression.Compile("Choose(Idx, 'a', 'b')", schema, QueryContext(), out ExpressionFailure? bf)!;
        Assert.Null(bf);
        Assert.True(expr.Evaluate(new SingleVariantRow(new NativeVariant { Vt = (ushort)VarType.R8, Double = double.NaN })), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Null, expr.Value.Vt);

        AssertText("Choose(1.5, 'a', 'b')", "a");
        AssertNull("Choose(0, 'a', 'b')");
        AssertNull("Choose(3, 'a', 'b')");
    }

    [Fact]
    public void EvalStr_canonicalizes_negative_zero_and_preserves_Decimal_Currency_Single_precision()
    {
        // 1. evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 call 26[14]/[15]):
        // Str on VT_R8 -0.0 preserves "-0", while Str(-0.0) literal (VT_I4 0), CSng(-0.0), and -0m Decimal return " 0".
        AssertText("Str(PPmt(0.05 / 12, 1, 12, 0))", "-0");
        AssertText("Str(-0.0)", " 0");
        AssertText("Str(CSng(-0.0))", " 0");

        var schema = new SingleVariantColumnSchema("X");
        using BoundExpression strExpr = BoundExpression.Compile("Str(X)", schema, QueryContext(), out ExpressionFailure? bf)!;
        Assert.Null(bf);

        AssertSlotText(strExpr, new NativeVariant { Vt = (ushort)VarType.R8, Double = -0.0 }, "-0");
        AssertSlotText(strExpr, new NativeVariant { Vt = (ushort)VarType.R8, Double = 0.0 }, " 0");
        AssertSlotText(strExpr, new NativeVariant { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToUInt32Bits(-0.0f) }, " 0");
        using (OwnedVariant negZeroDec = OwnedVariant.FromDecimal(new DecimalValue(Scale: 2, Negative: true, High32: 0, Low64: 0)))
        {
            AssertSlotText(strExpr, *negZeroDec.Pointer, " 0");
        }

        // 2. Single preserves 7-digit precision (not double-widened 0.100000001490116).
        AssertText("Str(CSng(0.1))", " 0.1");
        AssertText("Str(CSng(-0.1))", "-0.1");

        // 3. Currency preserves full 4-decimal precision up to max Currency.
        AssertText("Str(CCur(2.5))", " 2.5");
        AssertSlotText(strExpr, new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = decimal.ToOACurrency(922337203685477.5807m) }, " 922337203685477.5807");
        AssertSlotText(strExpr, new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = decimal.ToOACurrency(-922337203685477.5808m) }, "-922337203685477.5808");

        // 4. Decimal preserves full 28-digit precision without double scientific-notation loss.
        using (OwnedVariant bigDec = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(1234567890123456789012345678m)))
        {
            AssertSlotText(strExpr, *bigDec.Pointer, " 1234567890123456789012345678");
        }
        using (OwnedVariant negBigDec = OwnedVariant.FromDecimal(DecimalValue.FromDecimal(-1234567890123456789012345678m)))
        {
            AssertSlotText(strExpr, *negBigDec.Pointer, "-1234567890123456789012345678");
        }

        // 5. Recorded r-expr-1b/conv-cstr-forms cases stay verbatim.
        AssertText("Str(1)", " 1");
        AssertText("Str(-1)", "-1");
        AssertText("Str(0)", " 0");
        AssertText("Str(1E10)", " 10000000000");
        AssertText("Str(1.5)", " 1.5");
        AssertText("Str(True)", "-1");
        AssertText("Str('5')", " 5");
        AssertNull("Str(Null)");
        AssertEvalAce("Str('x')", AceError.TypeMismatch);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void AssertText(string expression, string expected)
    {
        using BoundExpression compiled = BoundExpression.Compile(expression, new EmptySchema(), QueryContext(), out ExpressionFailure? bf)!;
        Assert.Null(bf);
        Assert.True(compiled.Evaluate(EmptyRow.Instance), compiled.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Bstr, compiled.Value.Vt);
        Assert.Equal(expected, Bstrs.Chars(compiled.Value.Pointer).ToString());
    }

    private static void AssertInt32(string expression, int expected)
    {
        using BoundExpression compiled = BoundExpression.Compile(expression, new EmptySchema(), QueryContext(), out ExpressionFailure? bf)!;
        Assert.Null(bf);
        Assert.True(compiled.Evaluate(EmptyRow.Instance), compiled.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I4, compiled.Value.Vt);
        Assert.Equal(expected, (int)compiled.Value.Int64);
    }

    private static void AssertInt16(string expression, short expected)
    {
        using BoundExpression compiled = BoundExpression.Compile(expression, new EmptySchema(), QueryContext(), out ExpressionFailure? bf)!;
        Assert.Null(bf);
        Assert.True(compiled.Evaluate(EmptyRow.Instance), compiled.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I2, compiled.Value.Vt);
        Assert.Equal(expected, unchecked((short)compiled.Value.Int64));
    }

    private static void AssertNull(string expression)
    {
        using BoundExpression compiled = BoundExpression.Compile(expression, new EmptySchema(), QueryContext(), out ExpressionFailure? bf)!;
        Assert.Null(bf);
        Assert.True(compiled.Evaluate(EmptyRow.Instance), compiled.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Null, compiled.Value.Vt);
    }

    private static void AssertEvalAce(string expression, int expectedNumber)
    {
        using BoundExpression compiled = BoundExpression.Compile(expression, new EmptySchema(), QueryContext(), out ExpressionFailure? bf)!;
        Assert.Null(bf);
        Assert.False(compiled.Evaluate(EmptyRow.Instance));
        Assert.NotNull(compiled.LastFailure);
        Assert.False(compiled.LastFailure!.IsNotModelled);
        Assert.Equal(expectedNumber, compiled.LastFailure.Number);
    }

    private static void AssertSlotPredicate(BoundExpression expr, NativeVariant value, short expected)
    {
        Assert.True(expr.Evaluate(new SingleVariantRow(value)), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.I2, expr.Value.Vt);
        Assert.Equal(expected, unchecked((short)expr.Value.Int64));
    }

    private static void AssertSlotText(BoundExpression expr, NativeVariant value, string expected)
    {
        Assert.True(expr.Evaluate(new SingleVariantRow(value)), expr.LastFailure?.ToString());
        Assert.Equal((ushort)VarType.Bstr, expr.Value.Vt);
        Assert.Equal(expected, Bstrs.Chars(expr.Value.Pointer).ToString());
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
        public static EmptyRow Instance { get; } = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SingleVariantColumnSchema(string columnName) : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }

        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name
            && node.Text is not null
            && node.Text.Equals(columnName, StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, VarType.Variant, StaticType.Unknown)
                : null;
    }

    private sealed class SingleVariantRow(NativeVariant value) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => slot == 0 ? value : default;
    }

    private sealed class DelegateInvoker(string provider, Func<HostInvokeRequest, HostInvokeOutcome> invoke) : IHostInvokerOwner
    {
        public string ProviderIdentity => provider;
        public long ProviderIncarnation => 1;
        public HostApartmentContext ApartmentContext { get; } = HostApartmentContext.CurrentSta("wave108-sta");
        public object? TypeMetadata => null;
        public IHostInvokerOwner Retain() => this;
        public HostInvokeOutcome Invoke(HostInvokeRequest request) => invoke(request);
        public void Dispose() { }
    }
}
