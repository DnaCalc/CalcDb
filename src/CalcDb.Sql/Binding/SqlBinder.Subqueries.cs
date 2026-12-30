using System.Globalization;

using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql;

public sealed partial class BoundSelect
{
    /// <summary>
    /// Captures outer correlated column/slot references from an enclosing query scope into <see cref="OuterSlot0"/>
    /// slots for an embedded subquery (supports arbitrary nesting depth and shadowing; R-SQL-1 SQL-SUB-03/04).
    /// </summary>
    internal sealed class OuterScopeChain(ExpressionSchema outerScope, ExpressionContext context, List<OuterBinding> bindings, ExpressionHostContext? hostContext = null)
    {
        private readonly Dictionary<string, (int Slot, VarType Declared, StaticType Type, bool IsExtendedDateTime, bool IsGuid, bool AllowBareBinary, bool AllowBareGuid)> _cache =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ExpressionFailure> _failures =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<SyntaxNode, int> _resolvedNodes =
            new(ReferenceEqualityComparer.Instance);

        internal IReadOnlyDictionary<SyntaxNode, int> ResolvedNodes => _resolvedNodes;

        public bool CanResolve(string name) => outerScope switch
        {
            SourceScope ss => ss.CanResolve(name),
            GroupScope gs => gs.CanResolve(name),
            _ => false,
        };

        public bool IsAmbiguous(string name) => outerScope switch
        {
            SourceScope ss => ss.IsAmbiguous(name),
            GroupScope gs => gs.IsAmbiguous(name),
            _ => false,
        };

        public (VarType Declared, bool IsExtendedDateTime, bool IsGuid, bool AllowBareBinary, bool AllowBareGuid) SlotMetadata(int slot)
        {
            OuterBinding b = bindings[slot - OuterSlot0];
            return (b.Declared, b.IsExtendedDateTime, b.IsGuid, b.AllowBareBinary, b.AllowBareGuid);
        }

        internal OuterBinding Binding(int slot) => bindings[slot - OuterSlot0];

        internal bool TryGetFailure(string name, out ExpressionFailure? failure) =>
            _failures.TryGetValue(name, out failure);

        public SlotBinding? TryResolve(SyntaxNode node, out bool ambiguous, out ExpressionFailure? failure)
        {
            ambiguous = false;
            failure = null;
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name)
            {
                return null;
            }
            if (_cache.TryGetValue(name, out var cached))
            {
                _resolvedNodes[node] = cached.Slot - OuterSlot0;
                return new SlotBinding(
                    cached.Slot,
                    cached.Declared,
                    cached.Type,
                    OperandOrigin.Field,
                    cached.IsExtendedDateTime,
                    IsGuid: cached.IsGuid,
                    AllowBareBinary: cached.AllowBareBinary,
                    AllowBareGuid: cached.AllowBareGuid,
                    IsOuterCorrelated: true);
            }
            if (_failures.TryGetValue(name, out ExpressionFailure? cachedFailure))
            {
                failure = cachedFailure;
                return null;
            }
            if (IsAmbiguous(name))
            {
                ambiguous = true;
                return null;
            }
            if (!CanResolve(name))
            {
                return null;
            }
#pragma warning disable CS0618 // TEMPORARY_W14B_SHIM: migrated to ExpressionProgram in Wave R5
            BoundExpression? expr = BoundExpression.Bind(
                new SyntaxNode { Kind = SyntaxKind.Name, Text = name, Offset = node.Offset },
                outerScope,
                context,
                hostContext,
                out ExpressionFailure? err,
                allowBareBinary: true,
                allowBareGuid: true);
#pragma warning restore CS0618
            if (expr is null || err is not null)
            {
                expr?.Dispose();
                ExpressionFailure resolvedFailure = err
                    ?? ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.OuterColumn", $"outer correlated reference '{name}' could not be bound");
                _failures[name] = resolvedFailure;
                failure = resolvedFailure;
                return null;
            }
            VarType declared = VarType.Variant;
            bool isExtDt = false;
            bool isGuid = false;
            bool allowBareBinary = false;
            bool allowBareGuid = false;
            if (expr.BareField is { } bf)
            {
                byte eff = EffectiveType(bf.Column);
                bool isBinary = eff is NativeTypes.Binary or NativeTypes.Ole && bf.Column.CalculatedResultType is null;
                declared = isBinary ? (VarType.Array | VarType.UI1) : DeclaredVarTypeOfColumn(bf.Column);
                isExtDt = bf.Column.TypeCode == NativeTypes.ExtendedDateTime;
                isGuid = bf.Column.TypeCode == NativeTypes.Guid && bf.Column.CalculatedResultType is null;
                allowBareBinary = isBinary;
                allowBareGuid = isGuid;
            }
            else if (expr.BareSlot is int outerSlot)
            {
                (declared, isExtDt, isGuid, allowBareBinary, allowBareGuid) = outerScope switch
                {
                    SourceScope ss => ss.SlotMetadata(outerSlot),
                    GroupScope gs => gs.SlotMetadata(outerSlot),
                    _ => (VarType.Variant, false, false, false, false),
                };
            }
            int slot = OuterSlot0 + bindings.Count;
            _resolvedNodes[node] = bindings.Count;
            bindings.Add(new OuterBinding(expr, declared, expr.Type, isExtDt, isGuid, allowBareBinary, allowBareGuid));
            _cache[name] = (slot, declared, expr.Type, isExtDt, isGuid, allowBareBinary, allowBareGuid);
            return new SlotBinding(
                slot,
                declared,
                expr.Type,
                OperandOrigin.Field,
                isExtDt,
                IsGuid: isGuid,
                AllowBareBinary: allowBareBinary,
                AllowBareGuid: allowBareGuid,
                IsOuterCorrelated: true);
        }
    }

    private sealed partial class Binder
    {
        private (SubqueryBinding? Binding, ExpressionFailure? Failure) BindEmbeddedSubquery(SyntaxNode node, ExpressionSchema enclosingScope, OperandContract leftContract) =>
            BindEmbeddedSubquery(node, enclosingScope, leftContract, leftIsGuid: false, leftIsExtendedDateTime: false, allowGuidScalar: false);

        private (SubqueryBinding? Binding, ExpressionFailure? Failure) BindEmbeddedSubquery(
            SyntaxNode node,
            ExpressionSchema enclosingScope,
            OperandContract leftContract,
            bool leftIsGuid,
            bool leftIsExtendedDateTime,
            bool allowGuidScalar)
        {
            CorrelatedExistsTopPlacement existsTopPlacement =
                _topLevelWhereExists is { } target && ReferenceEquals(target.Node, node)
                    ? target.Placement
                    : CorrelatedExistsTopPlacement.None;
            return BindEmbeddedSubqueryCore(
                node,
                enclosingScope,
                leftContract,
                bound.ParameterList,
                bound.Subqueries,
                database,
                _context.Ansi92Like,
                _hostContext,
                _bindContext,
                existsTopPlacement,
                leftIsGuid,
                leftIsExtendedDateTime,
                allowGuidScalar);
        }
    }

    internal static (SubqueryBinding? Binding, ExpressionFailure? Failure) BindEmbeddedSubqueryCore(
        SyntaxNode node,
        ExpressionSchema enclosingScope,
        OperandContract leftContract,
        List<QueryParameter> parameters,
        List<BoundSubquery> subqueries,
        ISqlDatabase database,
        bool ansi92Like = false,
        ExpressionHostContext? hostContext = null,
        SqlBindContext? bindContext = null,
        CorrelatedExistsTopPlacement existsTopPlacement = CorrelatedExistsTopPlacement.None,
        bool leftIsGuid = false,
        bool leftIsExtendedDateTime = false,
        bool allowGuidScalar = false)
    {
        if (node.Subquery is not SelectSyntax subSyntax)
        {
            return (null, ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.Subquery", "missing parsed subquery syntax"));
        }
        if (subSyntax.IsUnion)
        {
            // r-sql-13b/sub-in-list-null-forms #487, union-syntax-forms #503, #520: UNION inside an embedded subquery fails 3787.
            return (null, ExpressionFailure.Ace(ExpressionPhase.Bind, 3787, "This operation is not allowed in subqueries.") with { Site = node.Offset });
        }
        SubqueryKind kind = node.Kind switch
        {
            SyntaxKind.Subquery => SubqueryKind.Scalar,
            SyntaxKind.Exists => SubqueryKind.Exists,
            SyntaxKind.InSubquery => node.Negated ? SubqueryKind.NotIn : SubqueryKind.In,
            SyntaxKind.QuantifiedComparison => node.QuantifierAll ? SubqueryKind.All : SubqueryKind.Any,
            _ => SubqueryKind.Scalar,
        };
        var outerBindings = new List<OuterBinding>();
        ExpressionContext chainCtx = ansi92Like ? database.Context.WithAnsi92Like(true) : database.Context;
        ExpressionHostContext? effectiveHostContext = hostContext ?? database.HostContext;
        var chain = new OuterScopeChain(enclosingScope, chainCtx, outerBindings, effectiveHostContext);
        BoundSelect? subPlan = BindSubquery(subSyntax, database, parameters, chain, out SqlFailure? subFailure, ansi92Like: ansi92Like, hostContext: effectiveHostContext, bindContext: bindContext?.Nested());
        if (subPlan is null)
        {
            foreach (OuterBinding ob in outerBindings)
            {
                ob.Expression.Dispose();
            }
            ExpressionFailure ef = subFailure!.IsNotModelled
                ? ExpressionFailure.Open(ExpressionPhase.Bind, subFailure.NotModelled!, subFailure.Message) with { Site = node.Offset }
                : ExpressionFailure.Ace(ExpressionPhase.Bind, subFailure.Number, subFailure.Message) with { Site = node.Offset };
            return (null, ef);
        }
        if (kind != SubqueryKind.Exists && subPlan.Columns.Count != 1)
        {
            subPlan.Dispose();
            foreach (OuterBinding ob in outerBindings)
            {
                ob.Expression.Dispose();
            }
            // r-q53-conv-abspos-subq-loc/subq-in-exists-dao-*, r-sql-1/sub-scalar: non-EXISTS subquery with >1 column fails 3306.
            return (null, ExpressionFailure.Ace(ExpressionPhase.Bind, 3306, SqlMessages.SubqueryMultipleColumns) with { Site = node.Offset });
        }
        if (kind != SubqueryKind.Exists
            && (subPlan.Columns[0].FieldType is 11 or 12
                || (subPlan.Columns[0].SourceColumn?.Column is { } subCol && EffectiveType(subCol) is NativeTypes.Memo or NativeTypes.Ole)))
        {
            string colName = subPlan.Columns[0].Name;
            subPlan.Dispose();
            foreach (OuterBinding ob in outerBindings)
            {
                ob.Expression.Dispose();
            }
            // r-sql-13b/memo-compare-scope #612, #629: Memo/OLE column in non-EXISTS subquery fails 3342.
            return (null, ExpressionFailure.Ace(ExpressionPhase.Bind, 3342, $"Invalid Memo, OLE, or Hyperlink Object in subquery '{colName}'.") with { Site = node.Offset });
        }
        bool subIsGuid = kind != SubqueryKind.Exists
            && (subPlan.Columns[0].FieldType == 15
                || subPlan.Columns[0].SourceColumn?.Column.TypeCode == NativeTypes.Guid);
        if (subIsGuid)
        {
            // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
            // calls 1398..1414 ACCDB & 2487..2503 MDB): admit GUID IN (SELECT G ...) when left is a GUID field,
            // and GUID scalar subquery strictly inside WHERE <guid> = (<scalar>); NOT IN, ANY, ALL, and non-WHERE
            // GUID scalar subqueries stay NotModelled.FieldType.
            bool admittedGuidSubquery = (kind == SubqueryKind.In && leftIsGuid)
                || (kind == SubqueryKind.Scalar && allowGuidScalar);
            if (!admittedGuidSubquery)
            {
                string colName = subPlan.Columns[0].Name;
                subPlan.Dispose();
                foreach (OuterBinding ob in outerBindings)
                {
                    ob.Expression.Dispose();
                }
                return (null, ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.FieldType", $"GUID field '{colName}' in a subquery") with { Site = node.Offset });
            }
        }
        else if (leftIsGuid && kind != SubqueryKind.Exists)
        {
            string colName = subPlan.Columns[0].Name;
            subPlan.Dispose();
            foreach (OuterBinding ob in outerBindings)
            {
                ob.Expression.Dispose();
            }
            return (null, ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.FieldType", $"GUID left operand against non-GUID column '{colName}' in a {kind} subquery") with { Site = node.Offset });
        }
        bool subIsDt2 = kind != SubqueryKind.Exists && subPlan.Columns[0].FieldType == 26;
        if (kind is SubqueryKind.In or SubqueryKind.NotIn or SubqueryKind.Any or SubqueryKind.All
            && (subIsDt2 || leftContract.Declared == (VarType.Array | VarType.UI1)))
        {
            // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1 call 1416 ACCDB):
            // admit DATETIME2 IN (SELECT DT2 ...) when both sides are DATETIME2; NOT IN, ANY, ALL, and mixed types stay refused.
            bool admittedDt2In = kind == SubqueryKind.In && subIsDt2 && leftIsExtendedDateTime;
            if (!admittedDt2In)
            {
                string colName = subPlan.Columns[0].Name;
                subPlan.Dispose();
                foreach (OuterBinding ob in outerBindings)
                {
                    ob.Expression.Dispose();
                }
                return (null, ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.FieldType", $"DATETIME2 operand or column '{colName}' in a {kind} subquery") with { Site = node.Offset });
            }
        }
        DecorrelatedExistsTop? decorrelatedTop = null;
        if (kind == SubqueryKind.Exists && outerBindings.Count > 0 && subPlan.Top is not null)
        {
            ExpressionFailure? existsTopFailure = TryBindCorrelatedExistsTop(
                subSyntax,
                subPlan,
                outerBindings,
                chain,
                parameters,
                effectiveHostContext,
                existsTopPlacement,
                node.Offset,
                out decorrelatedTop);
            if (existsTopFailure is not null)
            {
                subPlan.Dispose();
                foreach (OuterBinding ob in outerBindings)
                {
                    ob.Expression.Dispose();
                }
                return (null, existsTopFailure);
            }
        }
        ScalarOperation comparison = kind switch
        {
            SubqueryKind.In or SubqueryKind.NotIn => ScalarOperation.Equal,
            SubqueryKind.Any or SubqueryKind.All => node.Operation,
            _ => default,
        };
        OperandContract rightContract = OperandContract.Expression;
        if (kind is SubqueryKind.In or SubqueryKind.NotIn or SubqueryKind.Any or SubqueryKind.All)
        {
            ResultColumn c0 = subPlan.Columns[0];
            if (c0.Origin == ColumnOrigin.BaseColumn && c0.SourceColumn is { Column: { } col })
            {
                rightContract = new OperandContract(OperandOrigin.Field, DeclaredVarTypeOfColumn(col));
            }
            else if (c0.FieldType is int ft)
            {
                rightContract = new OperandContract(OperandOrigin.Expression, DeclaredVarTypeOfFieldType(ft));
            }
        }
        int id = subqueries.Count;
        subqueries.Add(new BoundSubquery(kind, subPlan, comparison, leftContract, rightContract, node.Offset, outerBindings, decorrelatedTop));
        bool isScalarBool = kind == SubqueryKind.Scalar && subPlan.Columns[0].FieldType == 1;
        bool isBooleanResult = kind != SubqueryKind.Scalar || isScalarBool;
        VarType resultDeclared = kind == SubqueryKind.Scalar
            ? DeclaredVarTypeOfFieldType(subPlan.Columns[0].FieldType)
            : VarType.I2;
        StaticType staticType = kind == SubqueryKind.Scalar
            ? (isScalarBool ? StaticType.Boolean : StaticType.Value)
            : StaticType.Value;
        bool isScalarDt2 = kind == SubqueryKind.Scalar && subPlan.Columns[0].FieldType == 26;
        bool isScalarGuid = kind == SubqueryKind.Scalar && subIsGuid;
        return (new SubqueryBinding(id, resultDeclared, staticType, isBooleanResult, IsExtendedDateTime: isScalarDt2, IsGuid: isScalarGuid), null);
    }

    /// <summary>
    /// Classifies and binds a correlated <c>EXISTS (SELECT TOP …)</c> subquery against the ACE 16 discriminator matrix
    /// (<c>evidence/r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb</c> <c>6aafb0903c.a1</c> calls 22..90,
    /// <c>evidence/r-q-expr-sql/sub-corr-shapes</c> <c>e9e8b6b82d.a1</c> call 51):
    /// <list type="bullet">
    /// <item>Positive top-level <c>WHERE EXISTS (SELECT TOP k [PERCENT] … FROM t WHERE inner.col = outer.col [AND local] [ORDER BY …])</c>
    /// decorrelates into a semi-join against <c>SELECT TOP k [PERCENT] inner.col FROM t [WHERE local] [ORDER BY …]</c>
    /// so <c>TOP</c> runs BEFORE the equality semi-join (calls 22, 26, 30, 34, 62, 66, 70, 78, 90; call 51).</item>
    /// <item>Positive top-level <c>WHERE EXISTS</c> with non-equality bare-column correlation (<c>&gt;</c>, <c>&lt;</c>;
    /// calls 38, 42, 46) or equality against an outer expression (<c>x.Grp = Ev.Id * 10</c>; call 74) stays correlated per outer row.</item>
    /// <item>Top-level <c>WHERE NOT EXISTS (SELECT TOP k … WHERE inner.col = outer.col [ORDER BY …])</c> (calls 50, 54, 58)
    /// stays correlated per outer row.</item>
    /// <item>Unrecorded neighbours (non-top-level outer placement, derived tables, saved views, action/domain queries,
    /// <c>OR</c>-combined correlation, multi-column correlation, <c>&gt;=</c>/<c>&lt;=</c>/<c>&lt;&gt;</c>,
    /// <c>GROUP BY</c>/<c>DISTINCT</c>/<c>JOIN</c>, inner-side expressions, positional <c>ORDER BY</c>, outer references
    /// outside inner <c>WHERE</c>, unrecorded <c>PERCENT</c>/local-<c>AND</c>/<c>NOT EXISTS</c> combinations,
    /// exotic equality types) stay refused as <c>NotModelled.CorrelatedExistsTop</c>.</item>
    /// </list>
    /// </summary>
    private static ExpressionFailure? TryBindCorrelatedExistsTop(
        SelectSyntax subSyntax,
        BoundSelect subPlan,
        List<OuterBinding> outerBindings,
        OuterScopeChain chain,
        List<QueryParameter> parameters,
        ExpressionHostContext? effectiveHostContext,
        CorrelatedExistsTopPlacement placement,
        int site,
        out DecorrelatedExistsTop? decorrelatedTop)
    {
        decorrelatedTop = null;
        ExpressionFailure Refuse(string detail) =>
            ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.CorrelatedExistsTop", detail) with { Site = site };

        if (placement == CorrelatedExistsTopPlacement.None)
        {
            return Refuse("correlated EXISTS with TOP outside top-level single-table SELECT WHERE [NOT] EXISTS (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }
        if (subPlan.IsUnion
            || subPlan.Grouped
            || subPlan.Predicate != SelectPredicate.All
            || subPlan.Tree is not null
            || subPlan.Sources.Count != 1
            || subPlan.Sources[0].Subquery is not null
            || subPlan.ComplexExpansionList.Count != 0
            || subPlan.Subqueries.Count != 0
            || subSyntax.Where?.Syntax.Root is not { } whereRoot
            || subPlan.Order.Any(static o => o.OutputColumnIndex >= 0)
            || chain.ResolvedNodes.Count == 0)
        {
            return Refuse("correlated EXISTS with TOP over grouped, DISTINCT, joined, nested, positional-ORDER-BY, or WHERE-less subquery (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        var whereNodes = new HashSet<SyntaxNode>(Walk(whereRoot), ReferenceEqualityComparer.Instance);
        if (!whereNodes.IsSupersetOf(chain.ResolvedNodes.Keys))
        {
            return Refuse("correlated EXISTS with TOP referencing an outer column outside the inner WHERE clause (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        var conjuncts = new List<SyntaxNode>();
        CollectAndConjuncts(whereRoot, conjuncts);
        var localConjuncts = new List<SyntaxNode>();
        SyntaxNode? corrConjunct = null;
        foreach (SyntaxNode c in conjuncts)
        {
            bool hasOuter = Walk(c).Any(n => chain.ResolvedNodes.ContainsKey(n));
            if (!hasOuter)
            {
                localConjuncts.Add(c);
            }
            else if (corrConjunct is null)
            {
                corrConjunct = c;
            }
            else
            {
                return Refuse("correlated EXISTS with TOP and multiple correlated predicates (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
            }
        }
        if (corrConjunct is not { Kind: SyntaxKind.Binary, Left: { } leftNode, Right: { } rightNode }
            || corrConjunct.Operation is not (ScalarOperation.Equal
                or ScalarOperation.Greater
                or ScalarOperation.Less))
        {
            return Refuse("correlated EXISTS with TOP and unrecorded correlation operator or non-conjunctive predicate (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        bool leftHasOuter = Walk(leftNode).Any(n => chain.ResolvedNodes.ContainsKey(n));
        bool rightHasOuter = Walk(rightNode).Any(n => chain.ResolvedNodes.ContainsKey(n));
        if (leftHasOuter == rightHasOuter)
        {
            return Refuse("correlated EXISTS with TOP and outer references on both sides of comparison (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        bool outerOnLeft = leftHasOuter;
        SyntaxNode outerSide = outerOnLeft ? leftNode : rightNode;
        SyntaxNode innerSide = outerOnLeft ? rightNode : leftNode;

        foreach (SyntaxNode n in Walk(outerSide))
        {
            if (n.Kind == SyntaxKind.Name && !chain.ResolvedNodes.ContainsKey(n))
            {
                return Refuse("correlated EXISTS with TOP and mixed inner/outer expression on the outer comparison side (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
            }
        }

        SourceSlot innerSlot = subPlan.SourceList[0];
        var innerScope = new SourceScope([innerSlot], [], parameters, subSyntax.Source);
        if (innerSide is not { Kind: SyntaxKind.Name, Text: { } innerName, IsParameterMarker: false }
            || parameters.Any(p => p.Declared && p.Is(innerName))
            || innerScope.ResolveLocalColumn(innerName, out bool innerAmbiguous) is not { Source: 0, Column: { } innerCol }
            || innerAmbiguous)
        {
            return Refuse("correlated EXISTS with TOP and non-bare-column inner comparison operand (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        bool isPercent = subPlan.Top!.Value.Percent;

        // Top-level WHERE NOT EXISTS (SELECT TOP k ... WHERE inner.col = outer.col [ORDER BY ...]):
        // ACE evaluates correlated per outer row (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb calls 50, 54, 58).
        if (placement == CorrelatedExistsTopPlacement.TopLevelWhereNegated)
        {
            if (corrConjunct.Operation != ScalarOperation.Equal
                || outerSide.Kind != SyntaxKind.Name
                || !chain.ResolvedNodes.ContainsKey(outerSide)
                || localConjuncts.Count != 0
                || isPercent)
            {
                return Refuse("correlated NOT EXISTS with TOP outside recorded bare-column equality without PERCENT or local AND (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb calls 50, 54, 58)");
            }
            return null;
        }

        // Positive WHERE EXISTS with non-equality bare-column comparison (x.Id > Ev.Id, x.Id < Ev.Id):
        // ACE evaluates correlated per outer row (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb calls 38, 42, 46).
        if (corrConjunct.Operation != ScalarOperation.Equal)
        {
            if (outerOnLeft
                || outerSide.Kind != SyntaxKind.Name
                || !chain.ResolvedNodes.ContainsKey(outerSide)
                || localConjuncts.Count != 0
                || isPercent)
            {
                return Refuse("correlated EXISTS with TOP non-equality outside recorded inner.col >|< outer.col without PERCENT or local AND (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb calls 38, 42, 46)");
            }
            return null;
        }

        // Positive WHERE EXISTS with equality against a non-bare outer expression (e.g. x.Grp = Ev.Id * 10):
        // ACE evaluates correlated per outer row (r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb call 74).
        if (outerSide.Kind != SyntaxKind.Name || !chain.ResolvedNodes.TryGetValue(outerSide, out int outerBindingIndex))
        {
            if (outerOnLeft || localConjuncts.Count != 0 || isPercent || subPlan.Order.Count != 0)
            {
                return Refuse("correlated EXISTS with TOP outer-expression equality combined with PERCENT, ORDER BY, local AND, or reversed operands (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb call 74)");
            }
            return null;
        }

        // Positive decorrelated equality boundaries: q11 records TOP p PERCENT alone (no local AND / ORDER BY);
        // q12 records one local AND conjunct without PERCENT or ORDER BY.
        if (localConjuncts.Count > 1
            || (isPercent && (localConjuncts.Count > 0 || subPlan.Order.Count > 0))
            || (localConjuncts.Count > 0 && subPlan.Order.Count > 0))
        {
            return Refuse("correlated EXISTS with TOP combining multiple local AND predicates, PERCENT with local AND/ORDER BY, or local AND with ORDER BY (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        byte innerEff = EffectiveType(innerCol);
        if (innerEff is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary or NativeTypes.Guid or NativeTypes.ExtendedDateTime)
        {
            return Refuse($"correlated EXISTS with TOP decorrelated equality on inner native type {innerEff} (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }
        OuterBinding outerBinding = outerBindings[outerBindingIndex];
        if (outerBinding.IsExtendedDateTime
            || outerBinding.IsGuid
            || outerBinding.AllowBareBinary
            || outerBinding.AllowBareGuid
            || (outerBinding.Expression.BareField is { Column: { } outerCol }
                && EffectiveType(outerCol) is NativeTypes.Memo or NativeTypes.Ole or NativeTypes.Binary or NativeTypes.Guid or NativeTypes.ExtendedDateTime))
        {
            return Refuse("correlated EXISTS with TOP decorrelated equality on exotic outer column type (not recorded in r-q88-ready-gate/sub-corr-exists-top-discriminator-accdb)");
        }

        // Positive WHERE EXISTS (SELECT TOP k [PERCENT] ... FROM t WHERE inner.col = outer.col [AND local] [ORDER BY ...]):
        // ACE decorrelates into a semi-join against SELECT TOP k [PERCENT] inner.col FROM t [WHERE local] [ORDER BY ...]
        // evaluating TOP BEFORE the equality semi-join (calls 22, 26, 30, 34, 62, 66, 70, 78, 90; sub-corr-shapes call 51).
        var decorrelatedPlan = new BoundSelect(subSyntax, subPlan.Context, parameters, ownsSyntax: false, effectiveHostContext);
        decorrelatedPlan.SourceList.Add(innerSlot);
        try
        {
#pragma warning disable CS0618 // TEMPORARY_W14B_SHIM: migrated to ExpressionProgram in Wave R5
            BoundExpression? keyExpr = BoundExpression.Bind(
                innerSide,
                innerScope,
                subPlan.Context,
                effectiveHostContext,
                out ExpressionFailure? keyErr,
                allowBareBinary: false,
                allowBareGuid: false);
#pragma warning restore CS0618
            if (keyExpr is null || keyErr is not null)
            {
                keyExpr?.Dispose();
                decorrelatedPlan.Dispose();
                return keyErr ?? Refuse("failed to bind decorrelated EXISTS TOP inner key column");
            }
            int? keyFieldType = ColumnFacts.DaoType(innerCol);
            var keyColumn = new ResultColumn(innerCol.Name, keyExpr, innerSide)
            {
                Origin = ColumnOrigin.BaseColumn,
                SourceColumn = new ColumnSource(0, innerSlot.TableName, innerSlot.Table, innerCol),
                TypeRule = keyFieldType is null ? ColumnTypeRule.NotModelled : ColumnTypeRule.Bound,
                FieldType = keyFieldType,
                TypeOpen = keyFieldType is null ? "NotModelled.FieldType" : null,
                Size = ColumnFacts.Size(innerCol),
                SourceTable = innerSlot.TableName,
                SourceField = innerCol.Name,
            };
            decorrelatedPlan.ColumnList.Add(keyColumn);

            if (localConjuncts.Count > 0)
            {
                SyntaxNode localWhereRoot = localConjuncts[0];
                for (int i = 1; i < localConjuncts.Count; i++)
                {
                    localWhereRoot = new SyntaxNode
                    {
                        Kind = SyntaxKind.Binary,
                        Operation = ScalarOperation.And,
                        Left = localWhereRoot,
                        Right = localConjuncts[i],
                        Offset = localConjuncts[i].Offset,
                    };
                }
                innerScope.InWhere = true;
                innerScope.TreatAliasesAsParameters = true;
                BoundExpression? localWhereExpr;
                ExpressionFailure? whereErr;
                try
                {
#pragma warning disable CS0618 // TEMPORARY_W14B_SHIM: migrated to ExpressionProgram in Wave R5
                    localWhereExpr = BoundExpression.Bind(
                        localWhereRoot,
                        innerScope,
                        subPlan.Context,
                        effectiveHostContext,
                        out whereErr,
                        allowBareBinary: false,
                        allowBareGuid: false);
#pragma warning restore CS0618
                }
                finally
                {
                    innerScope.TreatAliasesAsParameters = false;
                    innerScope.InWhere = false;
                }
                if (localWhereExpr is null || whereErr is not null)
                {
                    localWhereExpr?.Dispose();
                    decorrelatedPlan.Dispose();
                    return whereErr ?? Refuse("failed to bind decorrelated EXISTS TOP local WHERE predicate");
                }
                decorrelatedPlan.SetWhere(localWhereExpr);
            }

            if (subSyntax.OrderBy.Count != subPlan.Order.Count)
            {
                decorrelatedPlan.Dispose();
                return Refuse("decorrelated EXISTS TOP ORDER BY count mismatch");
            }
            for (int i = 0; i < subSyntax.OrderBy.Count; i++)
            {
                OrderItem orderItem = subSyntax.OrderBy[i];
                OrderKey boundOrder = subPlan.Order[i];
                SyntaxNode orderRoot = orderItem.Expression.Syntax.Root!;
                bool allowOrderBinary = boundOrder.Program.BareField?.Column.TypeCode == NativeTypes.Binary;
                bool allowOrderGuid = boundOrder.IsGuid || boundOrder.Program.BareField?.Column.TypeCode == NativeTypes.Guid;
                innerScope.TreatAliasesAsParameters = true;
                BoundExpression? orderExpr;
                ExpressionFailure? orderErr;
                try
                {
#pragma warning disable CS0618 // TEMPORARY_W14B_SHIM: migrated to ExpressionProgram in Wave R5
                    orderExpr = BoundExpression.Bind(
                        orderRoot,
                        innerScope,
                        subPlan.Context,
                        effectiveHostContext,
                        out orderErr,
                        allowBareBinary: allowOrderBinary,
                        allowBareGuid: allowOrderGuid);
#pragma warning restore CS0618
                }
                finally
                {
                    innerScope.TreatAliasesAsParameters = false;
                }
                if (orderExpr is null || orderErr is not null)
                {
                    orderExpr?.Dispose();
                    decorrelatedPlan.Dispose();
                    return orderErr ?? Refuse("failed to bind decorrelated EXISTS TOP ORDER BY key");
                }
                decorrelatedPlan.Order.Add(new OrderKey(orderExpr, boundOrder.Descending, boundOrder.MemoPrefix, boundOrder.CoerceToText, boundOrder.IsGuid, OutputColumnIndex: -1));
            }

            decorrelatedPlan.Portability = decorrelatedPlan.ComputePortability();
            var innerContract = new OperandContract(OperandOrigin.Field, DeclaredVarTypeOfColumn(innerCol));
            var outerContract = new OperandContract(OperandOrigin.Field, outerBinding.Declared);
            decorrelatedTop = new DecorrelatedExistsTop(decorrelatedPlan, outerBindingIndex, outerContract, innerContract, outerOnLeft);
            return null;
        }
        catch
        {
            decorrelatedPlan.Dispose();
            throw;
        }

        static void CollectAndConjuncts(SyntaxNode root, List<SyntaxNode> output)
        {
            if (root is { Kind: SyntaxKind.Binary, Operation: ScalarOperation.And, Left: { } l, Right: { } r })
            {
                CollectAndConjuncts(l, output);
                CollectAndConjuncts(r, output);
            }
            else
            {
                output.Add(root);
            }
        }
    }
}
