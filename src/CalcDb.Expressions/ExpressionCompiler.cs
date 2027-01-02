using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions;

public sealed unsafe partial class ExpressionProgram
{
    /// <summary>
    /// Bind a parsed expression to a schema (II-10 §2). Names resolve to fields case-insensitively; a name that is not
    /// one is 3070; functions resolve through <see cref="FunctionInventory"/>; a literal Null right of &lt;&gt; reads
    /// as Is Not Null (qualified.md "W-06 binder"). Failures are ACE's errors or named not-modelled cases.
    /// </summary>
    public static ExpressionProgram? Bind(ExpressionSyntax syntax, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        Bind(syntax, schema, context, hostContext: null, out failure, out _);

    /// <summary>
    /// Bind a parsed expression to a schema with an explicit opt-in <see cref="ExpressionHostContext"/> (II-10 §§22–23, F-92).
    /// When <paramref name="hostContext"/> is null, behavior is identical to standalone binding.
    /// </summary>
    public static ExpressionProgram? Bind(
        ExpressionSyntax syntax,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure) =>
        Bind(syntax, schema, context, hostContext, out failure, out _);

    /// <summary>
    /// Bind a parsed expression with an explicit opt-in <see cref="ExpressionHostContext"/>, exposing the distinct
    /// internal <see cref="SandboxAdmissionCause"/> alongside any public <paramref name="failure"/>.
    /// </summary>
    public static ExpressionProgram? Bind(
        ExpressionSyntax syntax,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause)
    {
        failure = syntax.Failure;
        admissionCause = SandboxAdmissionCause.None;
        if (syntax.Root is not { } root)
        {
            return null;
        }
        var b = new Builder(schema, context.Use, context.DatabaseOrder, context.Ansi92Like, calculatedColumn: false, hostContext);
        StaticType type;
        try
        {
            b.PrepareDagMemoization(root);
            type = b.Bind(root, 0).Type;
        }
        catch (BindError e)
        {
            b.DisposePending();
            failure = e.Failure;
            admissionCause = b.AdmissionCause;
            return null;
        }
        failure = null;
        admissionCause = hostContext is not null ? SandboxAdmissionCause.Allowed : SandboxAdmissionCause.None;
        return new ExpressionProgram(b, context, type, hostContext);
    }

    /// <summary>
    /// Bind one node of a parsed expression (a SQL clause, an aggregate's argument; W-06/parser-binder-scan).
    /// Literal texts are copied into immutable managed <see cref="ConstantEntry"/> payloads, so the resulting
    /// <see cref="ExpressionProgram"/> owns zero unmanaged handles and does not depend on the syntax outliving it.
    /// </summary>
    public static ExpressionProgram? Bind(SyntaxNode root, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure) =>
        Bind(root, schema, context, allowBareBinary: false, out failure);

    /// <summary>
    /// Bind one node of a parsed expression, optionally admitting a bare top-level reference to a stored Binary (native
    /// type 9) or OLE / Long Binary (native type 11) column (evidence/r-wire/read-dao, r-wire/read-sql,
    /// r-wire/ado-getrows-tags, r-ado-1b/view-sort-grammar), and/or a bare top-level reference to a stored GUID (native
    /// type 15) column (evidence/r-q54-excl-ddl-ix-cmd/field-meta-and-lockwait-accdb, field-meta-and-lockwait-mdb
    /// calls 135-152) for SELECT projection. Any expression over such a column stays refused as NotModelled.FieldType.
    /// </summary>
    public static ExpressionProgram? Bind(SyntaxNode root, ExpressionSchema schema, ExpressionContext context, bool allowBareBinary, out ExpressionFailure? failure, bool allowBareGuid = false, bool allowBareComplex = false) =>
        Bind(root, schema, context, hostContext: null, out failure, allowBareBinary, allowBareGuid, allowBareComplex);

    /// <summary>Bind one node of a parsed expression with an optional <see cref="ExpressionHostContext"/>.</summary>
    public static ExpressionProgram? Bind(
        SyntaxNode root,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        bool allowBareBinary = false,
        bool allowBareGuid = false,
        bool allowBareComplex = false)
    {
        var b = new Builder(schema, context.Use, context.DatabaseOrder, context.Ansi92Like, calculatedColumn: false, hostContext);
        StaticType type;
        try
        {
            b.PrepareDagMemoization(root);
            type = b.Bind(root, 0, allowBareBinary, allowBareGuid, allowBareComplex).Type;
        }
        catch (BindError e)
        {
            b.DisposePending();
            failure = e.Failure;
            return null;
        }
        failure = null;
        return new ExpressionProgram(b, context, type, hostContext);
    }

    /// <summary>Parse and bind <paramref name="source"/>.</summary>
    public static ExpressionProgram? Compile(ReadOnlySpan<char> source, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(source, null, allowAtColonNames: context.Use == ExpressionUse.Find);
        return Bind(syntax, schema, context, out failure);
    }

    /// <summary>Parse and bind <paramref name="source"/> with an optional <see cref="ExpressionHostContext"/>.</summary>
    public static ExpressionProgram? Compile(
        ReadOnlySpan<char> source,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure) =>
        Compile(source, schema, context, hostContext, out failure, out _);

    /// <summary>Parse and bind <paramref name="source"/> with an optional <see cref="ExpressionHostContext"/>, returning distinct admission cause.</summary>
    public static ExpressionProgram? Compile(
        ReadOnlySpan<char> source,
        ExpressionSchema schema,
        ExpressionContext context,
        ExpressionHostContext? hostContext,
        out ExpressionFailure? failure,
        out SandboxAdmissionCause admissionCause)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.Parse(source, null, allowAtColonNames: context.Use == ExpressionUse.Find);
        return Bind(syntax, schema, context, hostContext, out failure, out admissionCause);
    }

    /// <summary>Parse and bind <paramref name="source"/> as a calculated-column expression (r-q59, calc-dependency-accdb).</summary>
    internal static ExpressionProgram? CompileCalculated(ReadOnlySpan<char> source, ExpressionSchema schema, ExpressionContext context, out ExpressionFailure? failure)
    {
        using ExpressionSyntax syntax = ExpressionSyntax.ParseCalculated(source);
        failure = syntax.Failure;
        if (syntax.Root is not { } root)
        {
            return null;
        }
        var b = new Builder(schema, context.Use, context.DatabaseOrder, context.Ansi92Like, calculatedColumn: true);
        StaticType type;
        try
        {
            b.PrepareDagMemoization(root);
            type = b.Bind(root, 0).Type;
        }
        catch (BindError e)
        {
            b.DisposePending();
            failure = e.Failure;
            return null;
        }
        failure = null;
        return new ExpressionProgram(b, context, type);
    }

    private sealed class BindError(ExpressionFailure failure) : Exception(failure.Message)
    {
        public ExpressionFailure Failure { get; } = failure;
    }

    /// <summary>A bound node's result: its static type, its operand contract and the stack depth it needs.</summary>
    private readonly record struct Bound(StaticType Type, OperandContract Contract, int Depth);

    private sealed partial class Builder(ExpressionSchema schema, ExpressionUse use, TextCollation? databaseOrder, bool ansi92Like = false, bool calculatedColumn = false, ExpressionHostContext? hostContext = null)
    {
        public List<Instruction> Program { get; } = [];

        public List<ConstantEntry> Constants { get; } = [];

        public List<ReadOnlyMemory<byte>> ByteConstants { get; } = [];

        public List<LikePattern?> Patterns { get; } = [];

        public List<string> CollationLikePrefixes { get; } = [];

        public List<ScalarDescriptor> Descriptors { get; } = [];

        public List<ColumnBinding> Fields { get; } = [];

        public List<BoundFunction> HostFunctions { get; } = [];

        public List<PortabilityDependency> PortabilityDependencies { get; } = [];

        public SandboxAdmissionCause AdmissionCause { get; private set; } = SandboxAdmissionCause.None;

        public void DisposePending()
        {
            foreach (BoundFunction bf in HostFunctions)
            {
                bf.Dispose();
            }
            HostFunctions.Clear();
        }

        public bool UsesSlots { get; private set; }

        public bool UsesSubqueries { get; private set; }

        public bool UsesDomainFunctions { get; private set; }

        public int MaxDepth { get; private set; }

        public int TempCount { get; private set; }

        private HashSet<SyntaxNode>? _sharedNodes;
        private Dictionary<SyntaxNode, bool>? _pureDagMemo;
        private Dictionary<(SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex), (int TempIndex, Bound Bound)>? _memoizedTemps;

        private sealed class DagMemoKeyComparer : IEqualityComparer<(SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex)>
        {
            public static readonly DagMemoKeyComparer Instance = new();

            public bool Equals(
                (SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex) x,
                (SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex) y) =>
                ReferenceEquals(x.Node, y.Node)
                && x.AllowBinary == y.AllowBinary
                && x.AllowGuid == y.AllowGuid
                && x.AllowComplex == y.AllowComplex;

            public int GetHashCode((SyntaxNode Node, bool AllowBinary, bool AllowGuid, bool AllowComplex) obj) =>
                HashCode.Combine(
                    System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Node),
                    obj.AllowBinary,
                    obj.AllowGuid,
                    obj.AllowComplex);
        }

        /// <summary>
        /// O(V + E) single-pass DAG scan detecting shared AST subexpressions produced by sibling alias expansion
        /// (<c>SqlBinder.ExpandPriorAliases</c>; EXPR-01 / SQL-15, W-01/perf Wave 10). Does not re-traverse already
        /// visited nodes so even exponentially nested alias DAGs analyze in linear time.
        /// </summary>
        public void PrepareDagMemoization(SyntaxNode root)
        {
            if (root.Left is null && root.Right is null && root.Items.Count == 0)
            {
                return;
            }
            var visited = new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance);
            HashSet<SyntaxNode>? shared = null;
            var stack = new Stack<SyntaxNode>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                SyntaxNode cur = stack.Pop();
                if (!visited.Add(cur))
                {
                    if (cur.Kind != SyntaxKind.Literal)
                    {
                        (shared ??= new HashSet<SyntaxNode>(ReferenceEqualityComparer.Instance)).Add(cur);
                    }
                    continue;
                }
                if (cur.Right is not null)
                {
                    stack.Push(cur.Right);
                }
                if (cur.Left is not null)
                {
                    stack.Push(cur.Left);
                }
                for (int i = cur.Items.Count - 1; i >= 0; i--)
                {
                    stack.Push(cur.Items[i]);
                }
            }
            if (shared is not null)
            {
                _sharedNodes = shared;
                _pureDagMemo = new Dictionary<SyntaxNode, bool>(ReferenceEqualityComparer.Instance);
                _memoizedTemps = new Dictionary<(SyntaxNode, bool, bool, bool), (int, Bound)>(DagMemoKeyComparer.Instance);
            }
        }

        private bool IsPureForDagMemo(SyntaxNode node)
        {
            if (_pureDagMemo!.TryGetValue(node, out bool cached))
            {
                return cached;
            }
            // Iterative postorder traversal to prevent stack overflow on deeply chained shared binary ASTs (M3).
            var work = new Stack<(SyntaxNode Cur, bool Expanded)>();
            work.Push((node, false));
            while (work.Count > 0)
            {
                (SyntaxNode cur, bool expanded) = work.Pop();
                if (_pureDagMemo.ContainsKey(cur))
                {
                    continue;
                }
                if (!expanded)
                {
                    bool kindPure = cur.Kind switch
                    {
                        SyntaxKind.Literal => true,
                        SyntaxKind.Name => hostContext is null
                            && !(Query && !cur.Bracketed && cur.RawText is null && cur.Text is not null
                                && (cur.Text.Equals("Now", StringComparison.OrdinalIgnoreCase)
                                    || cur.Text.Equals("Rnd", StringComparison.OrdinalIgnoreCase))),
                        SyntaxKind.Unary or SyntaxKind.Binary or SyntaxKind.IsNull or SyntaxKind.Between or SyntaxKind.In or SyntaxKind.Like => true,
                        _ => false,
                    };
                    if (!kindPure)
                    {
                        _pureDagMemo[cur] = false;
                        continue;
                    }
                    work.Push((cur, true));
                    if (cur.Right is not null && !_pureDagMemo.ContainsKey(cur.Right))
                    {
                        work.Push((cur.Right, false));
                    }
                    if (cur.Left is not null && !_pureDagMemo.ContainsKey(cur.Left))
                    {
                        work.Push((cur.Left, false));
                    }
                    for (int i = cur.Items.Count - 1; i >= 0; i--)
                    {
                        SyntaxNode child = cur.Items[i];
                        if (!_pureDagMemo.ContainsKey(child))
                        {
                            work.Push((child, false));
                        }
                    }
                }
                else
                {
                    bool pure = true;
                    if (cur.Left is not null && !_pureDagMemo[cur.Left])
                    {
                        pure = false;
                    }
                    if (pure && cur.Right is not null && !_pureDagMemo[cur.Right])
                    {
                        pure = false;
                    }
                    if (pure && cur.Items.Count > 0)
                    {
                        for (int i = 0; i < cur.Items.Count; i++)
                        {
                            if (!_pureDagMemo[cur.Items[i]])
                            {
                                pure = false;
                                break;
                            }
                        }
                    }
                    _pureDagMemo[cur] = pure;
                }
            }
            return _pureDagMemo[node];
        }

        private bool Query => use == ExpressionUse.Query;

        private bool Find => use == ExpressionUse.Find;

        private static BindError Fail(int number, string message) => new(ExpressionFailure.Ace(ExpressionPhase.Bind, number, message));

        private static BindError Open(string name, string detail) => new(ExpressionFailure.Open(ExpressionPhase.Bind, name, detail));

        /// <summary>Bind <paramref name="node"/>, its value landing at stack position <paramref name="at"/>.</summary>
        public Bound Bind(SyntaxNode node, int at, bool allowBinary = false, bool allowGuid = false, bool allowComplex = false)
        {
            if (schema.Substitute(node) is { } slot)
            {
                if (((!allowBinary || !slot.AllowBareBinary) && slot.Declared == (VarType.Array | VarType.UI1) && !slot.IsExtendedDateTime)
                    || ((!allowGuid || !slot.AllowBareGuid) && slot.IsGuid))
                {
                    throw Open("NotModelled.FieldType", $"derived or slot field {node.Text} of {(slot.IsGuid ? "GUID" : "binary")} type in an expression");
                }
                Op loadOp = slot.Arena switch
                {
                    SlotArenaKind.TupleColumn => Op.LoadTupleColumn,
                    SlotArenaKind.Param => Op.LoadParam,
                    SlotArenaKind.Outer => Op.LoadOuter,
                    SlotArenaKind.Complex => Op.LoadComplex,
                    SlotArenaKind.GroupSlot => Op.LoadGroupSlot,
                    _ => Op.LoadLegacySlot,
                };
                int arenaIndex = slot.ArenaIndex >= 0 ? slot.ArenaIndex : slot.Slot;
                Program.Add(new Instruction(loadOp, slot.Slot, arenaIndex, Flag: slot.IsExtendedDateTime, GuidFlag: slot.IsGuid));
                UsesSlots = true;
                MaxDepth = Math.Max(MaxDepth, at + 1);
                return new Bound(slot.Type, new OperandContract(slot.Origin, slot.Declared), 1);
            }
            if (_memoizedTemps is not null)
            {
                var memoKey = (node, allowBinary, allowGuid, allowComplex);
                if (_memoizedTemps.TryGetValue(memoKey, out (int TempIndex, Bound Bound) cached))
                {
                    Program.Add(new Instruction(Op.LoadTemp, cached.TempIndex, 0));
                    MaxDepth = Math.Max(MaxDepth, at + 1);
                    return new Bound(cached.Bound.Type, cached.Bound.Contract, 1);
                }
            }
            int startPc = Program.Count;
            Bound result = node.Kind switch
            {
                SyntaxKind.Literal => Literal(node),
                SyntaxKind.Name => Field(node, allowBinary, allowGuid, allowComplex, at),
                SyntaxKind.Unary => Unary(node, at),
                SyntaxKind.Binary => Binary(node, at),
                SyntaxKind.Call => Call(node, at),
                SyntaxKind.Like => Like(node, at),
                SyntaxKind.IsNull => IsNull(node.Left!, node.Negated, node.Offset, at),
                SyntaxKind.In => In(node, at),
                SyntaxKind.Between => Between(node, at),
                SyntaxKind.Subquery or SyntaxKind.Exists => calculatedColumn
                    ? throw Fail(3859, "Subqueries cannot be used in a calculated column.")
                    : BindSubquery(node, hasLeft: false, at),
                SyntaxKind.InSubquery or SyntaxKind.QuantifiedComparison => calculatedColumn
                    ? throw Fail(3859, "Subqueries cannot be used in a calculated column.")
                    : BindSubquery(node, hasLeft: true, at),
                _ => throw Open("NotModelled.Star", "* outside Count(*)"),
            };
            if (_iifDepth == 0
                && _sharedNodes is not null
                && _sharedNodes.Contains(node)
                && IsPureForDagMemo(node)
                && Program.Count > startPc)
            {
                bool safeToMemo = true;
                for (int pi = startPc; pi < Program.Count; pi++)
                {
                    if (Program[pi].Op is Op.Jump or Op.JumpIfFalse or Op.HostCall or Op.Subquery or Op.SubqueryWithLeft or Op.DomainCall or Op.CallFunction)
                    {
                        safeToMemo = false;
                        break;
                    }
                }
                if (safeToMemo)
                {
                    int tempIdx = TempCount++;
                    Program.Add(new Instruction(Op.StoreTemp, tempIdx, 0));
                    _memoizedTemps![(node, allowBinary, allowGuid, allowComplex)] = (tempIdx, result);
                }
            }
            MaxDepth = Math.Max(MaxDepth, at + Math.Max(result.Depth, 1));
            return result;
        }

        private Bound Literal(SyntaxNode node)
        {
            if (node.Literal == LiteralKind.Bytes && node.Bytes is { } rawBytes)
            {
                Program.Add(new Instruction(Op.LoadBytes, ByteConstants.Count, 0));
                ByteConstants.Add(rawBytes.Length == 0 ? ReadOnlyMemory<byte>.Empty : rawBytes.ToArray());
                return new Bound(StaticType.Value, OperandContract.Literal, 1);
            }
            bool isGuid = node.Literal == LiteralKind.Guid;
            ColumnSemanticFlags flags = isGuid ? ColumnSemanticFlags.Guid : ColumnSemanticFlags.None;
            Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0, Flag: isGuid));
            Constants.Add(ConstantEntry.FromVariant(node.Value, flags));
            return node.Literal switch
            {
                LiteralKind.Boolean => new Bound(StaticType.Boolean, OperandContract.BooleanLiteral, 1),
                LiteralKind.Null => new Bound(StaticType.Null, OperandContract.Literal, 1),
                _ => new Bound(StaticType.Value, OperandContract.Literal, 1),
            };
        }

        /// <summary>
        /// A field by name, as the schema resolves it (the table scope: case-insensitive, a qualified name such as F.N is not
        /// resolved: 3070 with the name as written). A name the scope takes as a parameter binds as a Null placeholder.
        /// </summary>
        private Bound Field(SyntaxNode node, bool allowBinary, bool allowGuid, bool allowComplex, int at)
        {
            if (schema.Resolve(node, out ExpressionFailure? failure) is not { } binding)
            {
                if (failure is not null)
                {
                    if (failure.Number != 3126 && hostContext is not null && DomainCallPlan.IsHostNamespaceReference(node.Text!))
                    {
                        return BindHostNamespaceOrProperty(node);
                    }
                    throw new BindError(failure with { Site = node.Offset });
                }
                if (Query && !node.Bracketed && node.RawText is null
                    && (node.Text!.Equals("Now", StringComparison.OrdinalIgnoreCase)
                        || node.Text.Equals("Rnd", StringComparison.OrdinalIgnoreCase)))
                {
                    // evidence/r-def-expr-sql/params-undeclared-host-names (80b9661c4f.a1 calls 225.count, 227, 249.count, 251):
                    // bare unbracketed Now and Rnd bind as zero-arg Now()/Rnd() in SQL queries when no column or declared
                    // parameter shadows them, while [Now]/[Rnd] and bare Date/CurrentUser stay implicit parameters.
                    return Call(new SyntaxNode { Kind = SyntaxKind.Call, Text = node.Text, Offset = node.Offset, Items = [] }, at);
                }
                if (hostContext is not null)
                {
                    if (DomainCallPlan.IsHostNamespaceReference(node.Text!) || !hostContext.AllowImplicitSqlParameters)
                    {
                        return BindHostNamespaceOrProperty(node);
                    }
                    if (hostContext.Registry is { } reg)
                    {
                        HostResolutionResult propRes = reg.Resolve(node.Text!, use, hostContext.Route, out HostInvokerLease? propLease, HostMemberKind.PropertyGet);
                        if (propRes.Status == HostResolutionStatus.Resolved)
                        {
                            return AdmitAndBindHostFunction(node, propRes, propLease!, at: 0, isPropertyGet: true);
                        }
                        propLease?.Dispose();
                        if (propRes.Status == HostResolutionStatus.WrongMemberKind)
                        {
                            AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                            throw new BindError(HostInvocation.MapAdmissionDenial(node.Text!, AdmissionCause, hostContext.Route, propRes.Detail, use) with { Site = node.Offset });
                        }
                    }
                }
                Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0, Flag: node.Literal == LiteralKind.Guid));
                Constants.Add(ConstantEntry.Null);
                return new Bound(StaticType.Unknown, OperandContract.Parameter(VarType.Empty), 1);
            }
            ColumnDescriptor column = binding.Column;
            // A calculated column declares its result type (II-04 §5.6, CAT-P ResultType), not its own type code
            // (evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb 60435d744e.a1: CM stores TypeCode=10 Text, ResultType=12 Memo).
            byte type = column.CalculatedResultType ?? column.TypeCode;
            VarType declared = type switch
            {
                NativeTypes.Boolean => VarType.Bool,
                NativeTypes.Byte => VarType.UI1,
                NativeTypes.Integer => VarType.I2,
                NativeTypes.Long => VarType.I4,
                NativeTypes.BigInt => VarType.I8,
                NativeTypes.Currency => VarType.Currency,
                NativeTypes.Single => VarType.R4,
                NativeTypes.Double => VarType.R8,
                NativeTypes.DateTime => VarType.Date,
                NativeTypes.Text or NativeTypes.Memo => VarType.Bstr,
                NativeTypes.Numeric => VarType.Decimal,
                NativeTypes.ExtendedDateTime when column.CalculatedResultType is null => VarType.Array | VarType.UI1,
                NativeTypes.Binary or NativeTypes.Ole when allowBinary && column.CalculatedResultType is null => VarType.Array | VarType.UI1,
                NativeTypes.Guid when allowGuid && column.CalculatedResultType is null => VarType.Bstr,
                NativeTypes.Complex when allowComplex && column.CalculatedResultType is null => VarType.I4,
                _ => throw Open("NotModelled.FieldType", $"field {column.Name} of native type {column.TypeCode} in an expression (W-04/private-codecs)"),
            };
            int index = Fields.IndexOf(binding);
            if (index < 0)
            {
                index = Fields.Count;
                Fields.Add(binding);
            }
            Program.Add(new Instruction(Op.LoadField, index, 0));
            return new Bound(declared == VarType.Bool ? StaticType.Boolean : StaticType.Value, OperandContract.Field(declared), 1);
        }

        private int Descriptor(ScalarOperation op, int site, int arity, OperandContract first, OperandContract second)
        {
            if (!ScalarDescriptor.TryBind(op, site, arity, first, second, out ScalarDescriptor d, out _))
            {
                throw WrongArity(op.ToString(), arity, site);
            }
            Descriptors.Add(d);
            return Descriptors.Count - 1;
        }

        /// <summary>
        /// A call with an argument count its function does not take: in a query 3075 "Wrong number of arguments used with
        /// function in query expression" (r-expr-1b, r-fix-expr-sql cdec-argument-forms: one-argument CDec, IIf(), Choose(1));
        /// in a Find criteria Timer(1) fails 3077 (0x800A0C05, r-q72-polish-ready-gate/timer-find-ado-dao-defaults-accdb #45);
        /// other functions in Find stay NotModelled.FunctionArity.
        /// </summary>
        private BindError WrongArity(string name, int arity, int site) => Query
            ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3075, ExpressionMessages.WrongArgumentCount) with { Site = site, Subject = name })
            : use == ExpressionUse.Find
                && (name.Equals("Timer", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("CDec", StringComparison.OrdinalIgnoreCase))
                ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3077, ExpressionMessages.WrongArgumentCount) with { Site = site, Subject = name })
                : use == ExpressionUse.ValidationRule && name.Equals("CDec", StringComparison.OrdinalIgnoreCase)
                    ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3320, "Wrong number of arguments used with function in table-level validation expression.") with { Site = site, Subject = name })
                    : Open("NotModelled.FunctionArity", $"{name} with {arity} arguments in a criteria (ACE's message there is not recorded)");

        private static readonly OperandContract BooleanExpression = OperandContract.BooleanExpression;

        private Bound Unary(SyntaxNode node, int at)
        {
            if (Query && node.Operation == ScalarOperation.Not)
            {
                SyntaxNode? inner = node.Left;
                if (inner is { Kind: SyntaxKind.Like, Left: { Kind: SyntaxKind.Name } likeName }
                    && Indexed(likeName) is { } indexedCol
                    && schema.QueryIndexedLike(indexedCol) is var queryIndexed
                    && queryIndexed != IndexedTextLikeKind.None)
                {
                    // evidence/r-q107-ready-gate/expr-indexed-like-memo-and-unique-accdb-mdb (4d1cb69a5a.a1 calls 58, 106, 150, 190,
                    // 252, 349, 496, 548, 568): single NOT (<indexed Text/Memo> LIKE '<ascii-prefix>*'/'<ascii-prefix>%')
                    // on TU, TC, TI, TM under GeneralLegacy (1033/0) and General (1033/1).
                    bool recordedNotPrefixLike = !inner.Negated
                        && !inner.Alike
                        && queryIndexed is IndexedTextLikeKind.AscendingSingleUnique
                            or IndexedTextLikeKind.AscendingCompoundNonUnique
                            or IndexedTextLikeKind.AscendingNonUniqueIgnoreNulls
                            or IndexedTextLikeKind.AscendingSingleNonUniqueMemo
                        && databaseOrder is DatabaseCollation { Sort.Family: TextSortFamily.GeneralLegacy or TextSortFamily.General }
                        && inner.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } innerText }
                        && System.Text.Ascii.IsValid(innerText)
                        && IsCollationPrefixPattern(innerText, ansi92Like, out _);
                    if (!recordedNotPrefixLike)
                    {
                        throw Open("NotModelled.IndexedLike", "NOT (<indexed Text/Memo> LIKE ...) is not recorded, in a query");
                    }
                }
                else
                {
                    while (inner is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Not })
                    {
                        inner = inner.Left;
                    }
                    if (inner is { Kind: SyntaxKind.Like, Left: { Kind: SyntaxKind.Name } nestedLikeName }
                        && Indexed(nestedLikeName) is { } nestedIndexedCol
                        && schema.QueryIndexedLike(nestedIndexedCol) != IndexedTextLikeKind.None)
                    {
                        throw Open("NotModelled.IndexedLike", "NOT (<indexed Text/Memo> LIKE ...) is not recorded, in a query");
                    }
                }
            }
            if (node.Operation == ScalarOperation.Negate
                && node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number, Value.Vt: (ushort)VarType.Decimal, Text: { } text }
                && ScalarLiterals.TryNegateInt32Min(text, out NativeVariant minInt32))
            {
                // Folded at bind time via ScalarLiterals.TryNegateInt32Min so Syntax keeps Unary(Negate, Literal(2147483648))
                // and SqlBinder.StaticNegate uses the same rule.
                Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0, Flag: node.Literal == LiteralKind.Guid));
                Constants.Add(ConstantEntry.FromScalar(minInt32));
                return new Bound(StaticType.Value, OperandContract.Literal, 1);
            }
            Bound operand = Bind(node.Left!, at);
            Program.Add(new Instruction(Op.Unary, 0, Descriptor(node.Operation, node.Offset, 1, operand.Contract, default)));
            bool isNot = node.Operation == ScalarOperation.Not;
            OperandContract contract = isNot ? BooleanExpression : OperandContract.Expression;
            return new Bound(isNot ? StaticType.Boolean : StaticType.Value, contract, operand.Depth);
        }

        private bool CanFlattenLeftBinary(SyntaxNode cur) =>
            cur.Left is { Kind: SyntaxKind.Binary } left
            && (_sharedNodes is null || (!_sharedNodes.Contains(cur) && !_sharedNodes.Contains(left)))
            && schema.Substitute(left) is null
            && !(cur.Operation == ScalarOperation.NotEqual && cur.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
            && !(cur.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual && IsGuidFieldNode(cur.Right!));

        private Bound Binary(SyntaxNode node, int at)
        {
            if (CanFlattenLeftBinary(node))
            {
                // Flatten deep left-associative binary chains (e.g. 300+ OR/AND/+ /& terms) iteratively so
                // binding stays O(1) in call-stack depth while emitting the exact same instructions and MaxDepth.
                var chain = new List<SyntaxNode>();
                SyntaxNode current = node;
                while (CanFlattenLeftBinary(current))
                {
                    chain.Add(current);
                    current = current.Left!;
                }
                Bound left = BinarySingle(current, at);
                MaxDepth = Math.Max(MaxDepth, at + Math.Max(left.Depth, 1));
                for (int i = chain.Count - 1; i >= 0; i--)
                {
                    SyntaxNode step = chain[i];
                    Bound right = Bind(step.Right!, at + 1);
                    Program.Add(new Instruction(Op.Binary, 0, Descriptor(step.Operation, step.Offset, 2, left.Contract, right.Contract)));
                    bool comparison = step.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual;
                    bool logical = step.Operation is >= ScalarOperation.And and <= ScalarOperation.Imp;
                    OperandContract contract = comparison || logical ? BooleanExpression : OperandContract.Expression;
                    left = new Bound(comparison || logical ? StaticType.Boolean : StaticType.Value, contract, Math.Max(left.Depth, right.Depth + 1));
                    MaxDepth = Math.Max(MaxDepth, at + Math.Max(left.Depth, 1));
                }
                return left;
            }
            return BinarySingle(node, at);
        }

        private Bound BinarySingle(SyntaxNode node, int at)
        {
            if (node.Operation == ScalarOperation.NotEqual && node.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Null })
            {
                // qualified.md "W-06 binder": a literal Null right of <> reads as Is Not Null (1 <> Null is -1, Null <> Null
                // 0; Find Q <> Null finds the rows where Q is not Null).
                return IsNull(node.Left!, negated: true, node.Offset, at);
            }
            if (Find && node.Operation == ScalarOperation.Equal && !schema.IsSnapshotFind)
            {
                (SyntaxNode? eqField, SyntaxNode? eqLit) = (node.Left, node.Right) switch
                {
                    ({ Kind: SyntaxKind.Name }, { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text }) => (node.Left, node.Right),
                    ({ Kind: SyntaxKind.Literal, Literal: LiteralKind.Text }, { Kind: SyntaxKind.Name }) => (node.Right, node.Left),
                    _ => ((SyntaxNode?)null, (SyntaxNode?)null),
                };
                if (eqField is not null
                    && eqLit is not null
                    && Indexed(eqField) is { } eqCol
                    && IsIndexedText(eqCol)
                    && (eqLit.DoubledDelimiter || (eqLit.Text is "" && eqCol.Column.TypeCode == NativeTypes.Text)))
                {
                    // r-cursor-1b/find-text-quotes calls 60/69 (`S = 'O''Brien'`), 132/141 (`S = "a""b"`),
                    // evidence/r-q89-ready-gate/timer-and-find-indexed-text-accdb (calls 127..130 `S = ''`), and
                    // evidence/r-q119-dao-find-seek-recovery/find-indexed-text-accdb, find-indexed-text-mdb:
                    // on a dynaset whose Text column leads an index, equality (in either operand order) against '' or a
                    // doubled-delimiter literal returns NoMatch (-1); all non-equality comparisons (<>, <, <=, >, >=),
                    // cross-quoted literals, trailing spaces, case folding, non-ASCII, and snapshots evaluate normally.
                    return FalseBooleanLiteral();
                }
            }
            if (node.Operation is ScalarOperation.Equal or ScalarOperation.NotEqual)
            {
                bool leftGuid = IsGuidFieldNode(node.Left!);
                bool rightGuid = IsGuidFieldNode(node.Right!);
                if (node.Operation == ScalarOperation.Equal && leftGuid && rightGuid && schema.IsWhereContext)
                {
                    // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                    // calls 1414 ACCDB & 2503 MDB): correlated WHERE TSub2.G = TSub.G inside EXISTS compares a local
                    // GUID field against an outer-correlated GUID slot; same-table R = R stays NotModelled.FieldType.
                    bool localVsOuterGuid =
                        (HasFieldTypeCode(node.Left!, NativeTypes.Guid)
                            && schema.Substitute(node.Right!) is { IsGuid: true, AllowBareGuid: true, IsOuterCorrelated: true })
                        || (HasFieldTypeCode(node.Right!, NativeTypes.Guid)
                            && schema.Substitute(node.Left!) is { IsGuid: true, AllowBareGuid: true, IsOuterCorrelated: true });
                    if (localVsOuterGuid)
                    {
                        Bound leftG = Bind(node.Left!, at, allowGuid: true);
                        Bound rightG = Bind(node.Right!, at + 1, allowGuid: true);
                        Program.Add(new Instruction(Op.Binary, 0, Descriptor(ScalarOperation.Equal, node.Offset, 2, leftG.Contract, rightG.Contract)));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftG.Depth, rightG.Depth + 1));
                    }
                }
                if (leftGuid != rightGuid)
                {
                    SyntaxNode guidNode = leftGuid ? node.Left! : node.Right!;
                    SyntaxNode other = leftGuid ? node.Right! : node.Left!;
                    if (schema.IsWhereContext && node.Operation == ScalarOperation.Equal && other is { Kind: SyntaxKind.Subquery })
                    {
                        // evidence/r-q108-ready-gate/sql-aggregates-mixed-order-and-subquery-types-accdb-mdb (3ea204a5af.a1
                        // calls 1406, 1410 ACCDB & 2495, 2499 MDB): WHERE G = (SELECT Min(G)/TOP 1 G ...) opens cleanly
                        // and returns 0 rows.
                        bool leftSubIsGuid = false;
                        bool rightSubIsGuid = false;
                        Bound leftG = leftGuid
                            ? Bind(node.Left!, at, allowGuid: true)
                            : BindSubquery(node.Left!, hasLeft: false, at, allowGuidScalar: true, out leftSubIsGuid);
                        Bound rightG = rightGuid
                            ? Bind(node.Right!, at + 1, allowGuid: true)
                            : BindSubquery(node.Right!, hasLeft: false, at + 1, allowGuidScalar: true, out rightSubIsGuid);
                        bool subIsGuid = leftGuid ? rightSubIsGuid : leftSubIsGuid;
                        if (!subIsGuid)
                        {
                            throw Open("NotModelled.FieldType", "comparing a GUID column against a non-GUID scalar subquery in WHERE");
                        }
                        Program.Add(new Instruction(Op.GuidScalarSubqueryEqual, 0, -1));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftG.Depth, rightG.Depth + 1));
                    }
                    if (other is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Guid })
                    {
                        Bound leftG = Bind(node.Left!, at, allowGuid: true);
                        Bound rightG = Bind(node.Right!, at + 1, allowGuid: true);
                        Program.Add(new Instruction(Op.Binary, 0, Descriptor(node.Operation, node.Offset, 2, leftG.Contract, rightG.Contract)));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftG.Depth, rightG.Depth + 1));
                    }
                    if (schema.IsWhereContext && other is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { } guidText })
                    {
                        if (Guid.TryParseExact(guidText, "B", out Guid bracedGuid))
                        {
                            // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 128, 132):
                            // WHERE R = '{xxxxxxxx-...}' returns 0 rows (`"{guid {...}}"` != `"{...}"`), whereas
                            // WHERE R <> '{xxxxxxxx-...}' excludes the matching GUID row (returning all other non-null rows).
                            if (node.Operation == ScalarOperation.Equal)
                            {
                                Bound leftEq = Bind(node.Left!, at, allowGuid: true);
                                Bound rightEq = Bind(node.Right!, at + 1, allowGuid: true);
                                Program.Add(new Instruction(Op.Binary, 0, Descriptor(ScalarOperation.Equal, node.Offset, 2, leftEq.Contract, rightEq.Contract)));
                                return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftEq.Depth, rightEq.Depth + 1));
                            }
                            string canonical = "{guid " + bracedGuid.ToString("B").ToUpperInvariant() + "}";
                            Bound leftNe;
                            Bound rightNe;
                            if (leftGuid)
                            {
                                leftNe = Bind(guidNode, at, allowGuid: true);
                                Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0, Flag: true));
                                Constants.Add(ConstantEntry.FromText(canonical, ColumnSemanticFlags.Guid));
                                rightNe = new Bound(StaticType.Value, OperandContract.Literal, 1);
                            }
                            else
                            {
                                Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0, Flag: true));
                                Constants.Add(ConstantEntry.FromText(canonical, ColumnSemanticFlags.Guid));
                                leftNe = new Bound(StaticType.Value, OperandContract.Literal, 1);
                                rightNe = Bind(guidNode, at + 1, allowGuid: true);
                            }
                            Program.Add(new Instruction(Op.Binary, 0, Descriptor(ScalarOperation.NotEqual, node.Offset, 2, leftNe.Contract, rightNe.Contract)));
                            return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftNe.Depth, rightNe.Depth + 1));
                        }
                        if (ExpressionEvaluator.IsRecordedNonMatchingGuidWhereText(guidText))
                        {
                            // evidence/r-q73-lab-ready-gate/guid-literal-coercion-and-dt2-put-accdb (r-q73-q5b.a1 call 46) &
                            // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 112..127, 136..151):
                            // WHERE R = '...' / <> '...' with '{guid {...}}', 'hello', '', or unbraced '1111...' returns
                            // False for = and True for <> on every non-null GUID row (Null stays Null).
                            Bound first = Bind(guidNode, at, allowGuid: true);
                            Bound second = Bind(guidNode, at + 1, allowGuid: true);
                            ScalarOperation cmpOp = node.Operation == ScalarOperation.Equal ? ScalarOperation.NotEqual : ScalarOperation.Equal;
                            Program.Add(new Instruction(Op.Binary, 0, Descriptor(cmpOp, node.Offset, 2, first.Contract, second.Contract)));
                            return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(first.Depth, second.Depth + 1));
                        }
                    }
                    if (schema.IsWhereContext
                        && node.Operation == ScalarOperation.Equal
                        && schema.Substitute(other) is { Origin: OperandOrigin.Parameter, Declared: VarType.Bstr, IsDeclaredParameter: true, IsGuid: false })
                    {
                        // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 calls 152..165):
                        // PARAMETERS R Text(50); WHERE TG.R = R returns 0 rows (without matching formatted "{guid {...}}" strings).
                        Bound leftParam = Bind(node.Left!, at, allowGuid: true);
                        Bound rightParam = Bind(node.Right!, at + 1, allowGuid: true);
                        Program.Add(new Instruction(Op.GuidTextParamEqual, 0, -1, Flag: !leftGuid));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftParam.Depth, rightParam.Depth + 1));
                    }
                }
            }
            if (schema.IsWhereContext && node.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual)
            {
                bool leftLongField = HasFieldTypeCode(node.Left!, NativeTypes.Long);
                bool rightLongField = !leftLongField && HasFieldTypeCode(node.Right!, NativeTypes.Long);
                if (leftLongField || rightLongField)
                {
                    SyntaxNode other = leftLongField ? node.Right! : node.Left!;
                    if (schema.Substitute(other) is { Origin: OperandOrigin.Parameter, IsDeclaredParameter: false })
                    {
                        // evidence/r-sql-1/b-parameters (f46d9b1572.a1 calls 44, 47): WHERE ... OR id = pC with undeclared
                        // parameter pC assigned VT_I4 3 (adapted via CStr to VT_BSTR "3") matches id = 3 cleanly.
                        // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1 calls 222, 246):
                        // WHERE Cat = [p1] AND Amt >= [p2] (and ? / [p2]) with undeclared Long-compared parameter [p2]
                        // assigned VT_I4 15 (adapted via CStr to VT_BSTR "15") evaluates ordered comparisons numerically.
                        ScalarOperation effectiveOp = leftLongField
                            ? node.Operation
                            : node.Operation switch
                            {
                                ScalarOperation.Less => ScalarOperation.Greater,
                                ScalarOperation.LessOrEqual => ScalarOperation.GreaterOrEqual,
                                ScalarOperation.Greater => ScalarOperation.Less,
                                ScalarOperation.GreaterOrEqual => ScalarOperation.LessOrEqual,
                                _ => node.Operation,
                            };
                        Bound leftParam = Bind(node.Left!, at);
                        Bound rightParam = Bind(node.Right!, at + 1);
                        Program.Add(new Instruction(Op.LongUndeclaredParamEqual, (int)effectiveOp, -1, Flag: !leftLongField));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftParam.Depth, rightParam.Depth + 1));
                    }
                }
            }
            if (node.Operation == ScalarOperation.Equal)
            {
                bool leftNumLit = node.Left is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number };
                bool rightNumLit = !leftNumLit && node.Right is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number };
                if (leftNumLit || rightNumLit)
                {
                    SyntaxNode other = leftNumLit ? node.Right! : node.Left!;
                    if (schema.Substitute(other) is { Origin: OperandOrigin.Parameter, IsDeclaredParameter: false })
                    {
                        // evidence/r-expr-1/b-floating-fidelity (b3769829ab.a1 #95..#155):
                        // SELECT [u] AS v, [u] = 0 AS z FROM One parses undeclared parameter text via CDbl for numeric comparison.
                        Bound leftParam = Bind(node.Left!, at);
                        Bound rightParam = Bind(node.Right!, at + 1);
                        int desc = Descriptor(ScalarOperation.Equal, node.Offset, 2, OperandContract.Expression, OperandContract.Expression);
                        Program.Add(new Instruction(Op.NumericLiteralUndeclaredParamEqual, 0, desc, Flag: leftNumLit));
                        return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(leftParam.Depth, rightParam.Depth + 1));
                    }
                }
            }
            bool correlatedDt2NullPropagate = schema.IsWhereContext
                && node.Operation == ScalarOperation.Equal
                && ((HasFieldTypeCode(node.Left!, NativeTypes.ExtendedDateTime)
                        && schema.Substitute(node.Right!) is { IsExtendedDateTime: true, IsOuterCorrelated: true })
                    || (HasFieldTypeCode(node.Right!, NativeTypes.ExtendedDateTime)
                        && schema.Substitute(node.Left!) is { IsExtendedDateTime: true, IsOuterCorrelated: true }));
            Bound left = Bind(node.Left!, at);
            Bound right = Bind(node.Right!, at + 1);
            Program.Add(new Instruction(Op.Binary, 0, Descriptor(node.Operation, node.Offset, 2, left.Contract, right.Contract), Flag: correlatedDt2NullPropagate));
            bool comparison = node.Operation is >= ScalarOperation.Equal and <= ScalarOperation.GreaterOrEqual;
            bool logical = node.Operation is >= ScalarOperation.And and <= ScalarOperation.Imp;
            OperandContract contract = comparison || logical ? BooleanExpression : OperandContract.Expression;
            return new Bound(comparison || logical ? StaticType.Boolean : StaticType.Value, contract, Math.Max(left.Depth, right.Depth + 1));
        }

        private bool IsGuidFieldNode(SyntaxNode node) =>
            HasFieldTypeCode(node, NativeTypes.Guid)
            || schema.Substitute(node) is { IsGuid: true, AllowBareGuid: true, Origin: not OperandOrigin.Parameter };

        private bool HasFieldTypeCode(SyntaxNode node, byte typeCode) =>
            schema.Substitute(node) is null
            && node is { Kind: SyntaxKind.Name, Text: { } name }
            && schema.Resolve(name, out _)?.Column.TypeCode == typeCode;

        private Bound IsNull(SyntaxNode operand, bool negated, int site, int at)
        {
            // r-q-fmt-sort/binary-bytes-accdb #100: bare Binary / LongBinary columns admit IS NULL / IS NOT NULL.
            Bound value = Bind(operand, at, allowBinary: true);
            Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.IsNull, site, 1, value.Contract, default)));
            if (negated)
            {
                Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.Not, site, 1, OperandContract.FunctionResult, default)));
            }
            return new Bound(StaticType.Boolean, BooleanExpression, value.Depth);
        }

        private Bound In(SyntaxNode node, int at)
        {
            Bound x = Bind(node.Left!, at);
            int depth = x.Depth;
            var contracts = new List<OperandContract>();
            for (int i = 0; i < node.Items.Count; i++)
            {
                Bound v = Bind(node.Items[i], at + 1 + i);
                contracts.Add(v.Contract);
                depth = Math.Max(depth, v.Depth + 1 + i);
            }
            int first = Descriptors.Count;
            foreach (OperandContract c in contracts)
            {
                Descriptor(ScalarOperation.Equal, node.Offset, 2, x.Contract, c);
            }
            Program.Add(new Instruction(Op.In, node.Items.Count, first));
            if (node.Negated)
            {
                Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.Not, node.Offset, 1, OperandContract.Expression, default)));
            }
            return new Bound(StaticType.Boolean, BooleanExpression, depth);
        }

        private Bound Between(SyntaxNode node, int at)
        {
            Bound x = Bind(node.Left!, at);
            Bound low = Bind(node.Items[0], at + 1);
            Bound high = Bind(node.Items[1], at + 2);
            int first = Descriptors.Count;
            Descriptor(ScalarOperation.GreaterOrEqual, node.Offset, 2, x.Contract, low.Contract);
            Descriptor(ScalarOperation.LessOrEqual, node.Offset, 2, x.Contract, high.Contract);
            Descriptor(ScalarOperation.And, node.Offset, 2, OperandContract.Expression, OperandContract.Expression);
            Descriptor(ScalarOperation.GreaterOrEqual, node.Offset, 2, x.Contract, high.Contract);
            Descriptor(ScalarOperation.LessOrEqual, node.Offset, 2, x.Contract, low.Contract);
            Descriptor(ScalarOperation.And, node.Offset, 2, OperandContract.Expression, OperandContract.Expression);
            Descriptor(ScalarOperation.Or, node.Offset, 2, OperandContract.Expression, OperandContract.Expression);
            Program.Add(new Instruction(Op.Between, 0, first));
            if (node.Negated)
            {
                Program.Add(new Instruction(Op.Unary, 0, Descriptor(ScalarOperation.Not, node.Offset, 1, OperandContract.Expression, default)));
            }
            return new Bound(StaticType.Boolean, BooleanExpression, Math.Max(x.Depth, Math.Max(low.Depth + 1, high.Depth + 2)));
        }

        private Bound BindSubquery(SyntaxNode node, bool hasLeft, int at) =>
            BindSubquery(node, hasLeft, at, allowGuidScalar: false, out _);

        private Bound BindSubquery(SyntaxNode node, bool hasLeft, int at, bool allowGuidScalar, out bool isGuidResult)
        {
            OperandContract leftContract = default;
            int depth = 1;
            bool leftIsGuid = false;
            bool leftIsExtendedDateTime = false;
            if (hasLeft)
            {
                bool allowLeftGuid = node.Kind == SyntaxKind.InSubquery && !node.Negated && IsGuidFieldNode(node.Left!);
                leftIsGuid = allowLeftGuid;
                leftIsExtendedDateTime = node.Kind == SyntaxKind.InSubquery
                    && !node.Negated
                    && HasFieldTypeCode(node.Left!, NativeTypes.ExtendedDateTime);
                Bound left = Bind(node.Left!, at, allowGuid: allowLeftGuid);
                leftContract = left.Contract;
                depth = Math.Max(depth, left.Depth);
            }
            if (schema.BindSubquery(node, leftContract, leftIsGuid, leftIsExtendedDateTime, allowGuidScalar, out ExpressionFailure? failure) is not { } binding)
            {
                throw new BindError((failure ?? ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.Subquery", "subquery binding failed")) with { Site = node.Offset });
            }
            isGuidResult = binding.IsGuid;
            UsesSubqueries = true;
            Program.Add(new Instruction(
                hasLeft ? Op.SubqueryWithLeft : Op.Subquery,
                binding.Id,
                node.Offset,
                Flag: binding.IsBooleanResult,
                ExtendedDateTimeFlag: binding.IsExtendedDateTime));
            OperandContract contract = binding.IsBooleanResult
                ? BooleanExpression
                : new OperandContract(OperandOrigin.Expression, binding.Declared);
            return new Bound(binding.Type, contract, depth);
        }

        private Bound BindDomainCall(SyntaxNode node, int at)
        {
            int n = node.Items.Count;
            if (n is < 2 or > 3)
            {
                int aritySite = node.CloseOffset > node.Offset ? node.CloseOffset : node.Offset;
                throw WrongArity(node.Text!, n, aritySite);
            }
            DomainFunction fn = node.Text!.ToUpperInvariant() switch
            {
                "DLOOKUP" => DomainFunction.DLookup,
                "DCOUNT" => DomainFunction.DCount,
                "DSUM" => DomainFunction.DSum,
                "DMIN" => DomainFunction.DMin,
                "DMAX" => DomainFunction.DMax,
                "DAVG" => DomainFunction.DAvg,
                "DFIRST" => DomainFunction.DFirst,
                "DLAST" => DomainFunction.DLast,
                "DSTDEV" => DomainFunction.DStDev,
                "DSTDEVP" => DomainFunction.DStDevP,
                "DVAR" => DomainFunction.DVar,
                "DVARP" => DomainFunction.DVarP,
                _ => throw Open("NotModelled.DomainFunction", $"{node.Text}: unsupported domain aggregate function"),
            };
            int depth = 1;
            for (int i = 0; i < n; i++)
            {
                Bound arg = Bind(node.Items[i], at + i);
                depth = Math.Max(depth, arg.Depth + i);
            }
            UsesDomainFunctions = true;
            if (hostContext is not null)
            {
                bool isDynamicArg = false;
                for (int i = 0; i < n; i++)
                {
                    if (node.Items[i].Kind is not (SyntaxKind.Literal))
                    {
                        isDynamicArg = true;
                    }
                }
                if (isDynamicArg)
                {
                    PortabilityDependencies.Add(PortabilityDependency.UnresolvedDynamic(
                        PortabilityOrigin.DomainCall(node.Text!, node.Offset),
                        $"{fn}: dynamic domain expression/target/criteria argument"));
                }
                else
                {
                    if (hostContext.DatabaseBinding?.IsAccessHostSelected == true || hostContext.Route == HostExpressionRoute.AccessApplicationEval)
                    {
                        PortabilityDependencies.Add(PortabilityDependency.AccessHost(
                            "Access.Host",
                            HostCapabilityIds.Domain(fn.ToString()),
                            PortabilityOrigin.DomainCall(node.Text!, node.Offset)));
                    }
                    InspectLiteralDomainFragmentPortability(node, fn);
                }
            }
            Program.Add(new Instruction(Op.DomainCall, n, node.Offset, Domain: fn));
            StaticType staticType = fn is DomainFunction.DCount or DomainFunction.DSum or DomainFunction.DAvg
                ? StaticType.Value
                : StaticType.Unknown;
            return new Bound(staticType, OperandContract.FunctionResult, depth);
        }

        private void InspectLiteralDomainFragmentPortability(SyntaxNode node, DomainFunction fn)
        {
            string domainLabel = node.Items[1] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { Length: > 0 } domText }
                ? domText
                : fn.ToString();

            if (node.Items[0] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { Length: > 0 } projText }
                && !(fn == DomainFunction.DCount && projText.AsSpan().Trim().SequenceEqual("*")))
            {
                InspectLiteralFragment(projText, domainLabel);
            }

            if (node.Items.Count == 3
                && node.Items[2] is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text, Text: { Length: > 0 } critText }
                && !string.IsNullOrWhiteSpace(critText))
            {
                InspectLiteralFragment(critText, domainLabel);
            }
        }

        private void InspectLiteralFragment(string text, string domainLabel)
        {
            using ExpressionSyntax fragSyntax = ExpressionSyntax.Parse(text);
            if (fragSyntax.Failure is not null || fragSyntax.Root is null)
            {
                return;
            }
            List<string> referencedFunctions = [];
            List<FunctionDescriptor> resolvedHostFunctions = [];
            List<string> hostNamespaces = [];
            DomainCallPlan.InspectNode(
                fragSyntax.Root,
                domainLabel,
                use,
                hostContext,
                referencedFunctions,
                resolvedHostFunctions,
                hostNamespaces,
                PortabilityDependencies);
        }

        private int _iifDepth;

        private BindError TooComplex(string name, int site, string openName, string openDetail) => Query
            ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3075, ExpressionMessages.ExpressionTooComplex) with { Site = site, Subject = name })
            : Open(openName, openDetail);

        private static bool IsDisallowedCalculatedFunction(string name) => name.ToUpperInvariant() switch
        {
            // Non-deterministic / host-state functions refused 3859 (calc-admission: Now(); calc-text-date: Date()).
            "NOW" or "DATE" or "TIME" or "TIMER" or "RND" or "GENGUID" => true,
            // Locale / formatting / string-conversion / calendar-arithmetic / conditional-branching functions refused 3859
            // (r-q59, calc-dependency-accdb, calc-types-accdb, calc-text-date-accdb: CStr, Format, DateAdd;
            // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete call 41: CCur;
            // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb 1e75b79cd3.a1 calls 355, 371: Switch, Replace;
            // evidence/r-q129-expr-funcs/func-availability-contexts-accdb cc_ime, cc_ismis, cc_isobj: IMEStatus, IsMissing, IsObject).
            "CCUR" or "CSTR" or "FORMAT" or "FORMAT$" or "FORMATNUMBER" or "FORMATCURRENCY" or "FORMATPERCENT"
                or "FORMATDATETIME" or "DATEADD" or "DATEDIFF" or "DATEPART" or "SWITCH" or "REPLACE"
                or "IMESTATUS" or "ISMISSING" or "ISOBJECT" => true,
            _ => false,
        };

        private static bool IsSqlAggregateName(string name) => name.ToUpperInvariant() switch
        {
            "SUM" or "AVG" or "COUNT" or "MIN" or "MAX" or "FIRST" or "LAST" or "STDEV" or "STDEVP" or "VAR" or "VARP" => true,
            _ => false,
        };

        private BindError UnknownFunctionInRuleOrDefault(string display, int site) =>
            new(ExpressionFailure.Ace(ExpressionPhase.Bind, 3388, $"Unknown function '{display}' in validation expression or default value.") with { Site = site, Subject = display });

        private Bound Call(SyntaxNode node, int at)
        {
            if (calculatedColumn && IsDisallowedCalculatedFunction(node.Text!))
            {
                throw Fail(3859, $"Function '{node.Text}' cannot be used in a calculated column.");
            }
            if (hostContext is null && (node.Bracketed || node.Text!.Contains('.')))
            {
                // r-fix-expr-sql/cdec-argument-forms (952cd70a13.a1 calls 128..282),
                // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1), &
                // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (sel_brk_*, sel_vba*, sel_bt_*,
                // FindFirst [Len]/VBA.Abs, vr_brk_abs, dv_brk_abs, cc_brk_abs):
                // bracketed, backticked, and dot-qualified function calls fail 3859 (Calculated), 3085 (Query with raw spelling),
                // 3072 Unknown function name (Find), and 3388 (ValidationRule / DefaultValue with raw spelling).
                string display = node.RawText ?? node.Text!;
                if (calculatedColumn)
                {
                    throw Fail(3859, $"Function '{display}' cannot be used in a calculated column.");
                }
                if (Query)
                {
                    throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(display)) with { Site = node.Offset, Subject = display });
                }
                if (use is ExpressionUse.ValidationRule or ExpressionUse.DefaultValue)
                {
                    throw UnknownFunctionInRuleOrDefault(display, node.Offset);
                }
                throw Fail(3072, ExpressionMessages.UnknownFunction);
            }
            FunctionInventory.Entry? maybeEntry = FunctionInventory.Resolve(node.Text!);
            if (hostContext is not null)
            {
                if (maybeEntry is { Availability: FunctionAvailability.Available } availEntry)
                {
                    FunctionInventory.FunctionMetadata? meta = FunctionInventory.ResolveMetadata(node.Text!);
                    if (meta is { } m)
                    {
                        SandboxAdmissionCause builtinCause = hostContext.PolicyPublisher.Current.EvaluateCapability(
                            m.PolicyCapabilityIdentity, FunctionSemanticFamily.Builtin, hostContext.Route);
                        if (builtinCause != SandboxAdmissionCause.Allowed)
                        {
                            AdmissionCause = builtinCause;
                            throw new BindError(HostInvocation.MapAdmissionDenial(node.Text!, builtinCause, hostContext.Route, use: use) with { Site = node.Offset });
                        }
                    }
                }
                else if (maybeEntry is null || maybeEntry.Value.Availability is FunctionAvailability.Unknown or FunctionAvailability.NotAvailableInQuery
                    || (maybeEntry.Value.Availability == FunctionAvailability.Domain && hostContext.Route == HostExpressionRoute.AccessApplicationEval))
                {
                    return BindHostCall(node, at, maybeEntry);
                }
                else if (maybeEntry.Value.Availability == FunctionAvailability.Domain && Query)
                {
                    FunctionInventory.FunctionMetadata? domMeta = FunctionInventory.ResolveMetadata(node.Text!);
                    if (domMeta is { } dm)
                    {
                        SandboxAdmissionCause domCause = hostContext.PolicyPublisher.Current.EvaluateCapability(
                            dm.PolicyCapabilityIdentity, FunctionSemanticFamily.Database, hostContext.Route);
                        if (domCause != SandboxAdmissionCause.Allowed)
                        {
                            AdmissionCause = domCause;
                            throw new BindError(HostInvocation.MapAdmissionDenial(node.Text!, domCause, hostContext.Route, use: use) with { Site = node.Offset });
                        }
                    }
                    return BindDomainCall(node, at);
                }
            }
            if (maybeEntry is null)
            {
                // evidence/r-def-expr-sql/expr-nonjet-function-names, evidence/r-q63-ready-gate,
                // evidence/r-q93-ready-gate, & evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb}
                // (sel_unknown, FindFirst UPPER/GETDATE/NoSuchFunc/TotallyUnknownFn, vr_*/dv_* ColumnHistory/COALESCE/UPPER/TotallyUnknownFn,
                // cc_colhist/cc_coalesce/cc_unknown): unknown functions fail 3859 (Calculated), 3085 (Query), 3072 (Find),
                // and 3388 (ValidationRule / DefaultValue). SQL aggregate names in ValidationRule stay NotModelled.Function
                // so DAO FieldValidationRuleValidator can check multiple-column CHECK refusal (3783) first (r-q42/put-refusals).
                if (calculatedColumn)
                {
                    throw Fail(3859, $"Function '{node.Text}' cannot be used in a calculated column.");
                }
                if (Query)
                {
                    CheckNestedWrongArityInUnknownCall(node);
                    throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(node.Text!)) with { Site = node.Offset, Subject = node.Text });
                }
                if (use == ExpressionUse.ValidationRule && IsSqlAggregateName(node.Text!))
                {
                    throw Open("NotModelled.Function", $"SQL aggregate function {node.Text} in ValidationRule is not recorded");
                }
                if (use is ExpressionUse.ValidationRule or ExpressionUse.DefaultValue)
                {
                    throw UnknownFunctionInRuleOrDefault(node.Text!, node.Offset);
                }
                throw Fail(3072, ExpressionMessages.UnknownFunction);
            }
            FunctionInventory.Entry entry = maybeEntry.Value;
            if (calculatedColumn && entry.Availability != FunctionAvailability.Available)
            {
                throw Fail(3859, $"Function '{node.Text}' cannot be used in a calculated column.");
            }
            switch (entry.Availability)
            {
                case FunctionAvailability.Unknown when Query:
                    // r-def-expr-sql/expr-clnglng-clngptr calls 161, 168: CLngLng(CDec(2.5)) reports inner CDec wrong arity (3075)
                    // before outer undefined function (3085).
                    CheckNestedWrongArityInUnknownCall(node);
                    // qualified.md "function availability": in a query 3085 "Undefined function 'Nz' in expression."
                    throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(node.Text!)) with { Site = node.Offset, Subject = node.Text });
                case FunctionAvailability.Unknown when use is ExpressionUse.ValidationRule or ExpressionUse.DefaultValue:
                    // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (vr_nz, dv_nz):
                    // unknown functions such as Nz in Field.ValidationRule or Field.DefaultValue fail 3388.
                    throw UnknownFunctionInRuleOrDefault(node.Text!, node.Offset);
                case FunctionAvailability.Unknown:
                    throw Fail(3072, ExpressionMessages.UnknownFunction);
                case FunctionAvailability.Domain when Query:
                    return BindDomainCall(node, at);
                case FunctionAvailability.Domain when use is ExpressionUse.ValidationRule or ExpressionUse.DefaultValue:
                    // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (vr_dfirst, dv_dfirst):
                    // domain functions in Field.ValidationRule or Field.DefaultValue fail 3388.
                    throw UnknownFunctionInRuleOrDefault(node.Text!, node.Offset);
                case FunctionAvailability.Domain:
                    throw Fail(3072, ExpressionMessages.FunctionNotAvailable);
                case FunctionAvailability.NotAvailableInQuery when Query || use is ExpressionUse.Find or ExpressionUse.DefaultValue:
                    // r-def-expr-sql/expr-filehandle-functions-unopened & evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb}
                    // (sel_input, FindFirst Input(1,1), dv_input): Input(...) fails 3072 "Function is not available in expressions".
                    throw Fail(3072, ExpressionMessages.FunctionNotAvailable);
                case FunctionAvailability.NotAvailableInQuery:
                    throw Open("NotModelled.Function", $"{node.Text}: enforcement in {use} is not recorded");
            }
            ExprFunction fn = FunctionInventory.ResolveExpressionFunction(node.Text!);
            if (fn == ExprFunction.GenGUID && use != ExpressionUse.DefaultValue)
            {
                if (use == ExpressionUse.ValidationRule)
                {
                    // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (vr_genguid):
                    // GenGUID() in Field.ValidationRule fails 3313 "Cannot place this validation expression on this field."
                    throw Fail(3313, "Cannot place this validation expression on this field.");
                }
                throw Query
                    ? new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 3085, ExpressionMessages.UndefinedFunction(node.Text!)) with { Site = node.Offset, Subject = node.Text })
                    : Fail(3072, ExpressionMessages.UnknownFunction);
            }
            if (fn == ExprFunction.IIf)
            {
                return BindIIf(node, at);
            }
            if (fn != ExprFunction.None)
            {
                return BindExpressionFunction(fn, node, entry, at);
            }
            int n = node.Items.Count;
            ScalarOperation op = entry.Operation!.Value;
            if (op == ScalarOperation.CDec)
            {
                if (calculatedColumn)
                {
                    // evidence/r-q76-lab-ready-gate/calc-decimal00-avg-currency-and-joined-delete (6e2891041b.a1 call 26):
                    // CDec(12) in a calculated column fails TableDefs.Append with 3950 ("Syntax error in expression.").
                    throw Fail(3950, "Syntax error in expression.");
                }
                if (n != 2)
                {
                    throw WrongArity(node.Text!, n, node.Offset);
                }
                // r-fix-expr-sql/cdec-argument-forms, r-q78, r-q93, & evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb}
                // (FindFirst CDec(CLng, 2) = 0, vr_cdec2, dv_cdec2):
                // standalone 2-arg CDec(arg1, arg2) is admitted in Query, Find, ValidationRule, and DefaultValue,
                // validates arg1 numeric (Null -> 94, non-numeric -> 3464), ignores arg2, and returns VT_I4 0.
            }
            var contracts = new OperandContract[Math.Max(n, 2)];
            int depth = 1;
            // evidence/r-q79-ready-gate/guid-wrapper-and-sql-literal (a17424bd21.a1 calls 10, 64) &
            // evidence/r-q99-ready-gate/expr-null-args-and-val-nz-date-accdb (fdba6a3bc4.a1 calls 198-199):
            // CStr(U) and Val(G) over a bare GUID column are admitted in SQL queries.
            bool allowGuidArg = Query && !calculatedColumn && op is ScalarOperation.CStr or ScalarOperation.Val && n == 1 && HasFieldTypeCode(node.Items[0], NativeTypes.Guid);
            // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1 call 93):
            // IsNull(B) over a bare LONGBINARY (NativeTypes.Ole) column is admitted in SQL queries; fixed BINARY(n) stays refused.
            bool allowBinaryArg = Query && !calculatedColumn && op == ScalarOperation.IsNull && n == 1 && HasFieldTypeCode(node.Items[0], NativeTypes.Ole);
            for (int i = 0; i < n; i++)
            {
                Bound arg = Bind(node.Items[i], at + i, allowBinary: allowBinaryArg, allowGuid: allowGuidArg);
                contracts[i] = arg.Contract;
                depth = Math.Max(depth, arg.Depth + i);
            }
            if (n is < 1 or > 3)
            {
                throw WrongArity(node.Text!, n, node.Offset);
            }
            int d = Descriptor(op, node.Offset, n, contracts[0], contracts[1]);
            bool booleanTag = n == 1 && op is ScalarOperation.CBool or ScalarOperation.IsNull or ScalarOperation.IsEmpty or ScalarOperation.IsError;
            Program.Add(new Instruction(n switch { 1 => Op.Unary, 2 => Op.Binary, _ => Op.Ternary }, 0, d, booleanTag));
            OperandContract contract = booleanTag
                ? OperandContract.BooleanFunctionResult
                : op == ScalarOperation.CInt
                    ? OperandContract.CIntFunctionResult
                    : OperandContract.FunctionResult;
            return new Bound(entry.Type, contract, depth);
        }

        private void CheckNestedWrongArityInUnknownCall(SyntaxNode callNode)
        {
            foreach (SyntaxNode arg in callNode.Items)
            {
                CheckNestedWrongArityNode(arg);
            }
        }

        private void CheckNestedWrongArityNode(SyntaxNode node)
        {
            if (node.Kind == SyntaxKind.Call && node.Text is { } name)
            {
                foreach (SyntaxNode arg in node.Items)
                {
                    CheckNestedWrongArityNode(arg);
                }
                FunctionInventory.Entry? maybe = node.Bracketed ? null : FunctionInventory.Resolve(name);
                if (maybe is { Availability: FunctionAvailability.Available, Operation: ScalarOperation.CDec } && node.Items.Count != 2)
                {
                    // r-def-expr-sql/expr-clnglng-clngptr calls 161, 168: 1-arg CDec inside an unknown function fails 3075.
                    throw WrongArity(name, node.Items.Count, node.Offset);
                }
                return;
            }
            if (node.Left is not null)
            {
                CheckNestedWrongArityNode(node.Left);
            }
            if (node.Right is not null)
            {
                CheckNestedWrongArityNode(node.Right);
            }
            foreach (SyntaxNode item in node.Items)
            {
                CheckNestedWrongArityNode(item);
            }
        }

        private Bound BindHostNamespaceOrProperty(SyntaxNode node)
        {
            string name = node.Text!;
            if (hostContext!.Registry is { } reg)
            {
                HostResolutionResult propRes = reg.Resolve(name, use, hostContext.Route, out HostInvokerLease? lease, HostMemberKind.PropertyGet);
                if (propRes.Status == HostResolutionStatus.Resolved)
                {
                    return AdmitAndBindHostFunction(node, propRes, lease!, at: 0, isPropertyGet: true);
                }
                lease?.Dispose();
                if (propRes.Status is HostResolutionStatus.InvalidQualification or HostResolutionStatus.WrongMemberKind)
                {
                    AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, propRes.Detail, use) with { Site = node.Offset });
                }
                if (propRes.Status is HostResolutionStatus.UnsupportedUse or HostResolutionStatus.UnsupportedRoute)
                {
                    AdmissionCause = propRes.Descriptor?.SemanticFamily == FunctionSemanticFamily.AccessHost
                        && hostContext.Route is HostExpressionRoute.StandaloneDao or HostExpressionRoute.AdmittedAdo
                        ? SandboxAdmissionCause.MissingHostContext
                        : SandboxAdmissionCause.HostUnavailableOrUnsupportedRoute;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, propRes.Detail, use) with { Site = node.Offset });
                }
            }

            if (DomainCallPlan.IsHostNamespaceReference(name))
            {
                AdmissionCause = hostContext.Route is HostExpressionRoute.StandaloneDao or HostExpressionRoute.AdmittedAdo
                    ? SandboxAdmissionCause.MissingHostContext
                    : SandboxAdmissionCause.MissingOrAmbiguousIdentity;
                throw new BindError(ExpressionFailure.Ace(
                    ExpressionPhase.Bind,
                    hostContext.Route == HostExpressionRoute.AccessApplicationEval ? 2425 : 3061,
                    ExpressionMessages.UnknownName(name)) with
                { Site = node.Offset, Subject = name });
            }

            AdmissionCause = SandboxAdmissionCause.MissingOrAmbiguousIdentity;
            throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, use: use) with { Site = node.Offset });
        }

        private Bound BindHostCall(SyntaxNode node, int at, FunctionInventory.Entry? maybeEntry)
        {
            string name = node.Text!;
            if (hostContext!.Registry is { } reg)
            {
                HostResolutionResult res = reg.Resolve(name, use, hostContext.Route, out HostInvokerLease? lease, HostMemberKind.Function);
                if (res.Status == HostResolutionStatus.Resolved)
                {
                    if (use is ExpressionUse.DefaultValue or ExpressionUse.ValidationRule
                        && hostContext.Route != HostExpressionRoute.OptInDnaHost)
                    {
                        // evidence/r-access-host/udf-callbacks-groupby-orderby-and-reentrancy-accdb (833ba76187.a1 calls 45, 47):
                        // Access/DAO host UDFs cannot be used in Field.DefaultValue or Field.ValidationRule; ACE fails 3388
                        // ("Unknown function ..."), while CalcDb's OptInDnaHost route continues to admit DNA extensions.
                        lease?.Dispose();
                        AdmissionCause = SandboxAdmissionCause.HostUnavailableOrUnsupportedRoute;
                        throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, res.Detail, use) with { Site = node.Offset });
                    }
                    return AdmitAndBindHostFunction(node, res, lease!, at, isPropertyGet: false);
                }
                lease?.Dispose();
                if (res.Status is HostResolutionStatus.WrongMemberKind or HostResolutionStatus.UnsupportedRoute
                    && node.Items.Count > 0)
                {
                    HostResolutionResult propRes = reg.Resolve(name, use, hostContext.Route, out HostInvokerLease? propLease, HostMemberKind.PropertyGet);
                    if (propRes.Status == HostResolutionStatus.Resolved
                        && propRes.Descriptor is { } propDesc
                        && (propDesc.MaximumArguments > 0 || propDesc.IsVariadic))
                    {
                        return AdmitAndBindHostFunction(node, propRes, propLease!, at, isPropertyGet: true);
                    }
                    propLease?.Dispose();
                    if (res.Status == HostResolutionStatus.WrongMemberKind
                        && res.Descriptor is { MemberKind: HostMemberKind.PropertyGet } wrongProp
                        && (wrongProp.MaximumArguments > 0 || wrongProp.IsVariadic))
                    {
                        res = propRes;
                    }
                }
                if (res.Status == HostResolutionStatus.WrongMemberKind)
                {
                    AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, res.Detail, use) with { Site = node.Offset });
                }
                if (res.Status == HostResolutionStatus.InvalidQualification)
                {
                    AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                    int errNum = hostContext.Route == HostExpressionRoute.AccessApplicationEval
                        ? HostInvocation.AccessProcedureNotFound
                        : (Query ? 3085 : 3072);
                    throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, errNum, res.Detail ?? ExpressionMessages.UndefinedFunction(name)) with { Site = node.Offset, Subject = name });
                }
                if (res.Status is HostResolutionStatus.UnsupportedUse or HostResolutionStatus.UnsupportedRoute)
                {
                    AdmissionCause = res.Descriptor?.SemanticFamily == FunctionSemanticFamily.AccessHost
                        && hostContext.Route is HostExpressionRoute.StandaloneDao or HostExpressionRoute.AdmittedAdo
                        ? SandboxAdmissionCause.MissingHostContext
                        : SandboxAdmissionCause.HostUnavailableOrUnsupportedRoute;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, res.Detail, use) with { Site = node.Offset });
                }
                if (res.Status == HostResolutionStatus.Ambiguous)
                {
                    AdmissionCause = SandboxAdmissionCause.MissingOrAmbiguousIdentity;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, res.Detail, use) with { Site = node.Offset });
                }
            }

            FunctionInventory.FunctionMetadata? meta = FunctionInventory.ResolveMetadata(name);
            if (meta is { IsSandboxBlockedInExpressionService: true } && hostContext.PolicyPublisher.Current.IsSandboxActive)
            {
                AdmissionCause = SandboxAdmissionCause.PolicyDenied;
            }
            else if ((meta is { RequiresHostContext: true } || maybeEntry is { Availability: FunctionAvailability.Domain })
                && hostContext.Route is HostExpressionRoute.StandaloneDao or HostExpressionRoute.AdmittedAdo)
            {
                AdmissionCause = SandboxAdmissionCause.MissingHostContext;
            }
            else if (maybeEntry is { Availability: FunctionAvailability.Domain } && hostContext.Route == HostExpressionRoute.AccessApplicationEval)
            {
                AdmissionCause = SandboxAdmissionCause.MissingHostContext;
            }
            else if (use is ExpressionUse.DefaultValue or ExpressionUse.ValidationRule
                && hostContext.Route != HostExpressionRoute.OptInDnaHost
                && maybeEntry is { Availability: FunctionAvailability.NotAvailableInQuery })
            {
                if (use == ExpressionUse.DefaultValue)
                {
                    // evidence/r-q129-expr-funcs/func-availability-contexts-{accdb,mdb} (dv_input): Input(1,1) fails 3072.
                    throw Fail(3072, ExpressionMessages.FunctionNotAvailable);
                }
                throw Open("NotModelled.Function", $"{name}: enforcement in {use} is not recorded");
            }
            else
            {
                AdmissionCause = SandboxAdmissionCause.MissingOrAmbiguousIdentity;
            }

            throw new BindError(HostInvocation.MapAdmissionDenial(name, AdmissionCause, hostContext.Route, use: use) with { Site = node.Offset });
        }

        private Bound AdmitAndBindHostFunction(SyntaxNode node, HostResolutionResult res, HostInvokerLease lease, int at, bool isPropertyGet)
        {
            bool transferred = false;
            try
            {
                FunctionDescriptor desc = res.Descriptor!;
                string name = node.Text!;
                int n = node.Items.Count;

                if (n < desc.MinimumRequiredArguments || (!desc.IsVariadic && n > desc.MaximumArguments))
                {
                    AdmissionCause = SandboxAdmissionCause.BindingTypeFailure;
                    if (hostContext!.Route == HostExpressionRoute.AccessApplicationEval)
                    {
                        throw new BindError(ExpressionFailure.Ace(ExpressionPhase.Bind, 2439, "The expression you entered has a function containing the wrong number of arguments.") with { Site = node.Offset, Subject = name });
                    }
                    throw WrongArity(name, n, node.Offset);
                }

                SandboxAdmissionCause capCause = hostContext!.PolicyPublisher.Current.EvaluateCapability(
                    desc.PolicyCapabilityIdentity,
                    desc.SemanticFamily,
                    hostContext.Route);
                if (capCause != SandboxAdmissionCause.Allowed)
                {
                    AdmissionCause = capCause;
                    throw new BindError(HostInvocation.MapAdmissionDenial(name, capCause, hostContext.Route, use: use) with { Site = node.Offset });
                }

                int depth = 1;
                for (int i = 0; i < n; i++)
                {
                    Bound arg = Bind(node.Items[i], at + i);
                    depth = Math.Max(depth, arg.Depth + i);
                }

                int bfIndex = HostFunctions.Count;
                var bf = new BoundFunction(
                    desc,
                    lease,
                    node.Offset,
                    hostContext.BindingScopeIdentity,
                    hostContext.BindingScopeGeneration,
                    res.RegistryIncarnation,
                    res.BindingGeneration,
                    hostContext.PolicyPublisher.Current.PolicyGeneration);
                HostFunctions.Add(bf);
                transferred = true;

                if (desc.PortabilityRequirement.MakesNonPortable)
                {
                    PortabilityDependencies.Add(desc.PortabilityRequirement with
                    {
                        Origin = PortabilityOrigin.HostCall(name, node.Offset),
                    });
                }

                if (name.Equals("Eval", StringComparison.OrdinalIgnoreCase)
                    && (n != 1 || node.Items[0] is not { Kind: SyntaxKind.Literal, Literal: LiteralKind.Text }))
                {
                    PortabilityDependencies.Add(PortabilityDependency.UnresolvedDynamic(
                        PortabilityOrigin.DynamicEval(name, node.Offset),
                        "Dynamic Eval argument cannot be statically resolved.",
                        desc.ProviderIdentity));
                }

                Program.Add(new Instruction(Op.HostCall, n, bfIndex, Flag: isPropertyGet));
                return new Bound(StaticType.Unknown, OperandContract.FunctionResult, depth);
            }
            finally
            {
                if (!transferred)
                {
                    lease.Dispose();
                }
            }
        }

        private Bound BindIIf(SyntaxNode node, int at)
        {
            int n = node.Items.Count;
            if (n is < 2 or > 3)
            {
                throw WrongArity(node.Text!, n, node.Offset);
            }
            if (_iifDepth == 0)
            {
                int maxNested = MaxIIfDepth(node);
                // evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 calls 8..45):
                // SQL Query IIf nesting succeeds up to depth 14 and fails ACE 3075 ("Expression too complex") at depth >= 15.
                // Non-Query and CalculatedColumn contexts remain capped at the prior recorded depth 10.
                bool allowQueryIIf14 = Query && !calculatedColumn;
                if (allowQueryIIf14)
                {
                    if (maxNested >= 15)
                    {
                        throw TooComplex(node.Text!, node.Offset, "NotModelled.IIfNestingDepth", $"IIf nested {maxNested} deep in a criteria");
                    }
                }
                else
                {
                    if (maxNested >= 20)
                    {
                        throw TooComplex(node.Text!, node.Offset, "NotModelled.IIfNestingDepth", $"IIf nested {maxNested} deep in a criteria");
                    }
                    if (maxNested > 10)
                    {
                        throw Open("NotModelled.IIfNestingDepth", $"IIf nested {maxNested} deep (10 succeeds in criteria/non-query; 14 succeeds and 15 fails 3075 in SQL Query per r-q114 97bcd163cb.a1)");
                    }
                }
            }
            _iifDepth++;
            try
            {
                Bound cond = Bind(node.Items[0], at);
                int jumpFalseAt = Program.Count;
                Program.Add(default);
                Bound trueBranch = Bind(node.Items[1], at);
                int jumpEndAt = Program.Count;
                Program.Add(default);
                int falseStart = Program.Count;
                Program[jumpFalseAt] = new Instruction(Op.JumpIfFalse, falseStart, Descriptor(ScalarOperation.CDbl, node.Offset, 1, cond.Contract, default));
                int falseDepth;
                if (n == 3)
                {
                    falseDepth = Bind(node.Items[2], at).Depth;
                }
                else if ((Query || use is ExpressionUse.Find or ExpressionUse.DefaultValue or ExpressionUse.ValidationRule) && !calculatedColumn)
                {
                    // evidence/r-q93-ready-gate/expr-financial-math-bitexact-and-notmodelled-accdb (b4ce3ced09.a1 calls 154..157, 173..175) &
                    // evidence/r-q95-ready-gate/calcvba-shared-values-format-coercion-and-errors-accdb (bf094a5daa.a1 calls 122..152):
                    // 2-argument IIf(False, x) and IIf(Null, x) return VT_NULL in SQL Query, Find criteria, DefaultValue, and ValidationRule.
                    Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0));
                    Constants.Add(ConstantEntry.Null);
                    falseDepth = 1;
                }
                else
                {
                    Program.Add(new Instruction(Op.IIfMissingFalse, 0, 0));
                    falseDepth = 1;
                }
                Program[jumpEndAt] = new Instruction(Op.Jump, Program.Count, 0);
                return new Bound(StaticType.Unknown, OperandContract.FunctionResult, Math.Max(cond.Depth, Math.Max(trueBranch.Depth, falseDepth)));
            }
            finally
            {
                _iifDepth--;
            }
        }

        private static int MaxIIfDepth(SyntaxNode? node)
        {
            if (node is null)
            {
                return 0;
            }
            int child = Math.Max(MaxIIfDepth(node.Left), MaxIIfDepth(node.Right));
            for (int i = 0; i < node.Items.Count; i++)
            {
                child = Math.Max(child, MaxIIfDepth(node.Items[i]));
            }
            return node.Kind == SyntaxKind.Call && node.Text!.Equals("IIf", StringComparison.OrdinalIgnoreCase)
                ? 1 + child
                : child;
        }

        private Bound BindExpressionFunction(ExprFunction fn, SyntaxNode node, FunctionInventory.Entry entry, int at)
        {
            int n = node.Items.Count;
            switch (fn)
            {
                case ExprFunction.Switch:
                    if (n == 0)
                    {
                        // r-expr-1/e-conditional-selection: Switch() fails 5 (Invalid procedure call) at evaluation.
                        Program.Add(new Instruction(Op.CallFunction, 0, 0, Function: fn));
                        return new Bound(entry.Type, OperandContract.FunctionResult, 1);
                    }
                    if ((n & 1) != 0)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    // evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 calls 82..105):
                    // SQL Query Switch admits up to 14 pairs (28 args) and fails ACE 3075 ("Expression too complex")
                    // at >= 15 pairs (>= 30 args); non-Query contexts stay capped at 6 args (3 pairs).
                    bool allowExpandedSwitch = Query && !calculatedColumn;
                    if (allowExpandedSwitch)
                    {
                        if (n >= 30)
                        {
                            throw TooComplex(node.Text!, node.Offset, "NotModelled.SwitchArityLimit", $"Switch with {n} arguments in a criteria");
                        }
                    }
                    else
                    {
                        if (n >= 40)
                        {
                            throw TooComplex(node.Text!, node.Offset, "NotModelled.SwitchArityLimit", $"Switch with {n} arguments in a criteria");
                        }
                        if (n > 6)
                        {
                            throw Open("NotModelled.SwitchArityLimit", $"Switch with {n} arguments in criteria (up to 6 succeeds in r-expr-1b/cond-switch-choose-forms)");
                        }
                    }
                    break;
                case ExprFunction.Choose:
                    if (n < 2)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    // evidence/r-q114-engine-edges/expr-nesting-and-getstring-accdb (97bcd163cb.a1 calls 68..81, 106..111):
                    // SQL Query Choose admits up to 28 choices (29 args) and fails ACE 3075 ("Expression too complex")
                    // at >= 29 choices (>= 30 args); non-Query contexts stay capped at 21 args.
                    bool allowExpandedChoose = Query && !calculatedColumn;
                    if (allowExpandedChoose)
                    {
                        if (n >= 30)
                        {
                            throw TooComplex(node.Text!, node.Offset, "NotModelled.ChooseArityLimit", $"Choose with {n} arguments in a criteria");
                        }
                    }
                    else
                    {
                        if (n >= 101)
                        {
                            throw TooComplex(node.Text!, node.Offset, "NotModelled.ChooseArityLimit", $"Choose with {n} arguments in a criteria");
                        }
                        if (n > 21)
                        {
                            throw Open("NotModelled.ChooseArityLimit", $"Choose with {n} arguments (up to 21 succeeds in criteria/non-query; 29 succeeds and 30 fails 3075 in SQL Query per r-q114 97bcd163cb.a1)");
                        }
                    }
                    break;
                case ExprFunction.InStr or ExprFunction.InStrB or ExprFunction.InStrRev:
                    if (n is < 2 or > 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.StrComp or ExprFunction.MidDollar or ExprFunction.MidB:
                    if (n is < 2 or > 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.String or ExprFunction.StringDollar or ExprFunction.LeftDollar or ExprFunction.RightDollar or ExprFunction.LeftB or ExprFunction.RightB:
                    if (n != 2)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Replace:
                    if (n is < 3 or > 6)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Format or ExprFunction.FormatDollar:
                    if (n is < 1 or > 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.FormatNumber or ExprFunction.FormatCurrency or ExprFunction.FormatPercent:
                    if (n is < 1 or > 5)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.FormatDateTime or ExprFunction.Weekday or ExprFunction.MonthName:
                    if (n is < 1 or > 2)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.WeekdayName:
                    if (n is < 1 or > 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.DateAdd or ExprFunction.TimeSerial or ExprFunction.RGB:
                    if (n != 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.DateDiff:
                    if (n is < 3 or > 5)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.DatePart:
                    if (n is < 2 or > 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.StrConv:
                    if (n is < 2 or > 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.IMEStatus or ExprFunction.GenGUID
                    or ExprFunction.Date or ExprFunction.Now or ExprFunction.Time or ExprFunction.Timer:
                    if (n != 0)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Rnd:
                    if (n > 1)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.PPmt or ExprFunction.IPmt or ExprFunction.Rate:
                    // r-def-expr-sql/expr-financial-ppmt-ipmt-pmt, r-expr-1/inv-number-conversion-financial: >6 fails 3075 at bind.
                    if (n > 6)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Pmt or ExprFunction.FV or ExprFunction.PV or ExprFunction.NPer or ExprFunction.DDB:
                    if (n > 5)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.SLN:
                    if (n > 3)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.SYD:
                    if (n > 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                case ExprFunction.Partition:
                    if (n != 4)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
                default:
                    if (n != 1)
                    {
                        throw WrongArity(node.Text!, n, node.Offset);
                    }
                    break;
            }
            var contracts = new OperandContract[Math.Max(n, 2)];
            int depth = 1;
            bool isInfoFn = fn is ExprFunction.VarType or ExprFunction.TypeName or ExprFunction.IsDate or ExprFunction.IsNumeric;
            for (int i = 0; i < n; i++)
            {
                // evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb (f242ae3412.a1):
                // LenB(B) over a bare LONGBINARY (NativeTypes.Ole) column is admitted in SQL queries.
                // evidence/r-q129-expr-funcs/info-instr-replace-bounds-{accdb,mdb} (vt_CBin, vt_CLongBin, vt_CGuid, rs_p_bin_*, rs_p_lbin_*):
                // VarType/TypeName/IsDate/IsNumeric admit Binary, LongBinary, and GUID columns/parameters in SQL queries.
                bool allowArgBinary = i == 0 && Query && !calculatedColumn
                    && (isInfoFn || (fn == ExprFunction.LenB && HasFieldTypeCode(node.Items[0], NativeTypes.Ole)));
                bool allowArgGuid = i == 0 && Query && !calculatedColumn && isInfoFn;
                Bound arg = Bind(node.Items[i], at + i, allowBinary: allowArgBinary, allowGuid: allowArgGuid);
                contracts[i] = arg.Contract;
                depth = Math.Max(depth, arg.Depth + i);
            }
            int first = Descriptors.Count;
            switch (fn)
            {
                case ExprFunction.InStr or ExprFunction.InStrB:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[0] : default, default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[n >= 3 ? 1 : 0], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[n >= 3 ? 2 : 1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 4 ? contracts[3] : default, default);
                    break;
                case ExprFunction.InStrRev:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[2] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 4 ? contracts[3] : default, default);
                    break;
                case ExprFunction.StrComp:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 3 ? contracts[2] : default, default);
                    break;
                case ExprFunction.Switch:
                    for (int i = 0; i < n; i += 2)
                    {
                        Descriptor(ScalarOperation.CBool, node.Offset, 1, contracts[i], default);
                    }
                    break;
                case ExprFunction.Choose:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.String or ExprFunction.StringDollar:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    break;
                case ExprFunction.VarType or ExprFunction.TypeName:
                    break;
                case ExprFunction.Space or ExprFunction.SpaceDollar or ExprFunction.ChrW or ExprFunction.ChrWDollar or ExprFunction.ChrDollar:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.Trim or ExprFunction.TrimDollar or ExprFunction.LTrim or ExprFunction.LTrimDollar or ExprFunction.RTrim or ExprFunction.RTrimDollar
                    or ExprFunction.Asc or ExprFunction.AscW or ExprFunction.LCase or ExprFunction.LCaseDollar or ExprFunction.LenB or ExprFunction.StrReverse:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.Sqr or ExprFunction.Exp or ExprFunction.Log or ExprFunction.Sin or ExprFunction.Cos or ExprFunction.Tan or ExprFunction.Atn
                    or ExprFunction.Hex or ExprFunction.HexDollar or ExprFunction.Oct or ExprFunction.OctDollar or ExprFunction.IsNumeric:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.IsDate:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.CVDate:
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.LeftDollar:
                    Descriptor(ScalarOperation.Left, node.Offset, 2, contracts[0], contracts[1]);
                    break;
                case ExprFunction.RightDollar:
                    Descriptor(ScalarOperation.Right, node.Offset, 2, contracts[0], contracts[1]);
                    break;
                case ExprFunction.MidDollar:
                    Descriptor(ScalarOperation.Mid, node.Offset, n, contracts[0], contracts[1]);
                    break;
                case ExprFunction.UCaseDollar:
                    Descriptor(ScalarOperation.UCase, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.LeftB or ExprFunction.RightB:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    break;
                case ExprFunction.MidB:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 3 ? contracts[2] : default, default);
                    break;
                case ExprFunction.Replace:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[2], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 4 ? contracts[3] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 5 ? contracts[4] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 6 ? contracts[5] : default, default);
                    break;
                case ExprFunction.Format or ExprFunction.FormatDollar:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, n >= 2 ? contracts[1] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[2] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 4 ? contracts[3] : default, default);
                    break;
                case ExprFunction.FormatNumber or ExprFunction.FormatCurrency or ExprFunction.FormatPercent:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 2 ? contracts[1] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[2] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 4 ? contracts[3] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 5 ? contracts[4] : default, default);
                    break;
                case ExprFunction.FormatDateTime:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 2 ? contracts[1] : default, default);
                    break;
                case ExprFunction.DateAdd:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[2], default);
                    break;
                case ExprFunction.DateDiff:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CDate, node.Items[1].Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CDate, node.Items[2].Offset, 1, contracts[2], default);
                    Descriptor(ScalarOperation.CLng, n >= 4 ? node.Items[3].Offset : node.Offset, 1, n >= 4 ? contracts[3] : default, default);
                    Descriptor(ScalarOperation.CLng, n == 5 ? node.Items[4].Offset : node.Offset, 1, n == 5 ? contracts[4] : default, default);
                    break;
                case ExprFunction.DatePart:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n >= 3 ? contracts[2] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 4 ? contracts[3] : default, default);
                    break;
                case ExprFunction.Weekday:
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 2 ? contracts[1] : default, default);
                    break;
                case ExprFunction.WeekdayName:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CBool, node.Offset, 1, n >= 2 ? contracts[1] : default, default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 3 ? contracts[2] : default, default);
                    break;
                case ExprFunction.MonthName:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CBool, node.Offset, 1, n == 2 ? contracts[1] : default, default);
                    break;
                case ExprFunction.Year or ExprFunction.Month or ExprFunction.Day or ExprFunction.Hour or ExprFunction.Minute or ExprFunction.Second:
                    Descriptor(ScalarOperation.CDate, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.DateValue or ExprFunction.TimeValue or ExprFunction.AscB:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.TimeSerial:
                    Descriptor(ScalarOperation.CInt, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CInt, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CInt, node.Offset, 1, contracts[2], default);
                    break;
                case ExprFunction.Rnd:
                    Descriptor(ScalarOperation.CSng, node.Offset, 1, n == 1 ? contracts[0] : default, default);
                    break;
                case ExprFunction.StrConv:
                    Descriptor(ScalarOperation.CStr, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, n == 3 ? contracts[2] : default, default);
                    break;
                case ExprFunction.Str or ExprFunction.StrDollar:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.PPmt or ExprFunction.IPmt or ExprFunction.Pmt
                    or ExprFunction.FV or ExprFunction.PV or ExprFunction.NPer or ExprFunction.Rate
                    or ExprFunction.DDB or ExprFunction.SLN or ExprFunction.SYD:
                    for (int i = 0; i < n; i++)
                    {
                        Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[i], default);
                    }
                    break;
                case ExprFunction.Partition:
                    Descriptor(ScalarOperation.CDbl, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[2], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[3], default);
                    break;
                case ExprFunction.RGB:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[1], default);
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[2], default);
                    break;
                case ExprFunction.QBColor:
                    Descriptor(ScalarOperation.CLng, node.Offset, 1, contracts[0], default);
                    break;
                case ExprFunction.IMEStatus
                    or ExprFunction.IsMissing or ExprFunction.IsObject
                    or ExprFunction.Date or ExprFunction.Now or ExprFunction.Time or ExprFunction.Timer:
                    break;
            }
            Program.Add(new Instruction(Op.CallFunction, n, first, Function: fn));
            OperandContract resultContract = fn is ExprFunction.IsNumeric or ExprFunction.IsDate or ExprFunction.IsMissing or ExprFunction.IsObject
                ? OperandContract.BooleanFunctionResult
                : OperandContract.FunctionResult;
            return new Bound(entry.Type, resultContract, depth);
        }

        private bool IsIndexedText(ColumnBinding field) => field.Column.TypeCode is NativeTypes.Text or NativeTypes.Memo && schema.LeadsIndex(field);

        /// <summary>The field a name resolves to, without raising its failure (the indexed-Text checks only look).</summary>
        private bool IsSnapshotTextSubject(SyntaxNode subject)
        {
            if (subject.Kind != SyntaxKind.Name || subject.Text is null)
            {
                return false;
            }
            if (schema.Substitute(subject) is { } slot)
            {
                return slot.Declared == VarType.Bstr && !slot.IsExtendedDateTime;
            }
            return schema.Resolve(subject, out _) is { } col
                && col.Column.TypeCode is NativeTypes.Text or NativeTypes.Memo;
        }

        private ColumnBinding? Indexed(SyntaxNode name) => schema.Substitute(name) is null ? schema.Resolve(name.Text!, out _) : null;

        private Bound FalseBooleanLiteral()
        {
            Program.Add(new Instruction(Op.LoadConstant, Constants.Count, 0));
            Constants.Add(ConstantEntry.FromScalar(ScalarLiterals.Boolean(false)));
            return new Bound(StaticType.Boolean, OperandContract.BooleanLiteral, 1);
        }
    }
}
