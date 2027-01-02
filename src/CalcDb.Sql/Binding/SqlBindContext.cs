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
    internal sealed class SqlBindContext
    {
        public const int MaxRecursionDepth = 50;

        public bool AllowViewExpansion { get; }
        public HashSet<string>? ExpandingViews { get; }
        public int RecursionDepth { get; }

        public SqlBindContext(bool allowViewExpansion = true, HashSet<string>? expandingViews = null, int recursionDepth = 0)
        {
            AllowViewExpansion = allowViewExpansion;
            ExpandingViews = expandingViews;
            RecursionDepth = recursionDepth;
        }

        public SqlBindContext Nested(bool? allowViewExpansion = null, HashSet<string>? expandingViews = null) =>
            new(
                allowViewExpansion ?? AllowViewExpansion,
                expandingViews ?? ExpandingViews,
                RecursionDepth + 1);
    }

    /// <summary>
    /// The scope of the input row: the FROM sources; a declared parameter, outer correlated column, or a name the
    /// sources do not resolve is a slot (R-SQL-1 SQL-B: unresolved names are implicit Text parameters).
    /// </summary>
    internal sealed class SourceScope(
        IReadOnlyList<SourceSlot> sources,
        HashSet<string> aliases,
        List<QueryParameter> parameters,
        string source,
        OuterScopeChain? outerChain = null,
        Func<SyntaxNode, ExpressionSchema, OperandContract, (SubqueryBinding? Binding, ExpressionFailure? Failure)>? bindSubquery = null,
        Func<SyntaxNode, SlotBinding?>? bindComplexProperty = null,
        IReadOnlyList<ComplexValueExpansion>? complexExpansions = null,
        Func<SyntaxNode, ExpressionSchema, OperandContract, bool, bool, bool, (SubqueryBinding? Binding, ExpressionFailure? Failure)>? bindSubqueryWithOptions = null) : ExpressionSchema
    {
        /// <summary>
        /// Whether the WHERE is being bound: only there can a source's index decide the rows (R-SORT-3 LIKE-RANGE-01/05), so
        /// only there do the index-dependent predicate cases apply; a projection reads the row's own value.
        /// </summary>
        public bool InWhere { get; set; }

        public override bool IsWhereContext => InWhere;

        public bool TreatAliasesAsParameters { get; set; }

        public bool AllowBangTableQualifier { get; set; }

        public bool AllowDerivedDistinctBinaryGuid { get; set; }

        private HashSet<int>? _foreignParameterMarkerOffsets;

        private Dictionary<int, int>? _questionParameterMarkerParams;

        public bool HasNonWhereQuestionParameterMarker { get; private set; }

        public int ForeignParameterMarkerCount => _foreignParameterMarkerOffsets?.Count ?? 0;

        public int QuestionParameterMarkerCount => _questionParameterMarkerParams?.Count ?? 0;

        internal OuterScopeChain? OuterChain => outerChain;

        internal bool CanResolve(string name) =>
            Column(name, out _) is not null
            || TryDerivedColumn(name, out _, out _, out _, out _)
            || (outerChain is not null && outerChain.CanResolve(name));

        internal bool IsAmbiguous(string name)
        {
            ColumnBinding? col = Column(name, out bool localAmbiguous);
            bool hasDerived = TryDerivedColumn(name, out _, out _, out _, out bool derivedAmbiguous);
            if (localAmbiguous || derivedAmbiguous || (col is not null && hasDerived))
            {
                return true;
            }
            if (col is not null || hasDerived)
            {
                return false;
            }
            return outerChain is not null && outerChain.IsAmbiguous(name);
        }

        internal (VarType Declared, bool IsExtendedDateTime, bool IsGuid, bool AllowBareBinary, bool AllowBareGuid) SlotMetadata(int slot)
        {
            if (slot >= ParameterSlot0)
            {
                QueryParameter p = parameters[slot - ParameterSlot0];
                bool isGuidParam = p.DaoType == 15;
                return (p.Declaring, p.DaoType is 20 or 26, isGuidParam, p.DaoType is 9 or 11, isGuidParam);
            }
            if (slot >= DerivedSlot0 && slot < ComplexSlot0)
            {
                (int srcIdx, int colIdx) = DecodeDerivedSlot(slot);
                ResultColumn col = sources[srcIdx].Subquery!.Columns[colIdx];
                bool isBool = col.FieldType == 1 || col.Program.Type == StaticType.Boolean;
                return (isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(col.FieldType), col.FieldType == 26, col.FieldType == 15, false, false);
            }
            if (slot >= ComplexSlot0 && slot < ParameterSlot0 && complexExpansions is not null)
            {
                ColumnDescriptor vc = complexExpansions[slot - ComplexSlot0].ValueColumn;
                int? ft = ColumnFacts.DaoType(vc);
                bool isBool = ft == 1;
                return (isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(ft), ft == 26, ft == 15, false, false);
            }
            if (slot >= OuterSlot0 && outerChain is not null)
            {
                return outerChain.SlotMetadata(slot);
            }
            return (VarType.Variant, false, false, false, false);
        }

        public override SubqueryBinding? BindSubquery(SyntaxNode node, OperandContract leftContract, out ExpressionFailure? failure)
        {
            if (bindSubquery is null)
            {
                return base.BindSubquery(node, leftContract, out failure);
            }
            (SubqueryBinding? binding, ExpressionFailure? err) = bindSubquery(node, this, leftContract);
            failure = err;
            return binding;
        }

        public override SubqueryBinding? BindSubquery(
            SyntaxNode node,
            OperandContract leftContract,
            bool leftIsGuid,
            bool leftIsExtendedDateTime,
            bool allowGuidScalar,
            out ExpressionFailure? failure)
        {
            if (bindSubqueryWithOptions is not null)
            {
                (SubqueryBinding? binding, ExpressionFailure? err) = bindSubqueryWithOptions(
                    node, this, leftContract, leftIsGuid, leftIsExtendedDateTime, allowGuidScalar);
                failure = err;
                return binding;
            }
            return BindSubquery(node, leftContract, out failure);
        }

        public bool IsDeclaredParameter(string name) => parameters.Any(p => p.Declared && p.Is(name));

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            if (node.Kind != SyntaxKind.Name || node.Text is not { } name)
            {
                return null;
            }
            if (node.IsParameterMarker)
            {
                if (name == "?")
                {
                    // evidence/r-q102-ready-gate/querydef-mvf-join-delimited-and-params-accdb (3ecc609562.a1
                    // calls 197..274 & 316..375): each '?' at a distinct syntax offset binds as a distinct
                    // positional undeclared parameter (even alongside other '?' markers, named params, or PARAMETERS).
                    if (!InWhere)
                    {
                        HasNonWhereQuestionParameterMarker = true;
                    }
                    _questionParameterMarkerParams ??= [];
                    if (!_questionParameterMarkerParams.TryGetValue(node.Offset, out int qIdx))
                    {
                        parameters.Add(new QueryParameter("?", 10, Declared: false));
                        qIdx = parameters.Count - 1;
                        _questionParameterMarkerParams[node.Offset] = qIdx;
                    }
                    QueryParameter qp = parameters[qIdx];
                    qp.Used = true;
                    return new SlotBinding(ParameterSlot0 + qIdx, qp.Declaring, StaticType.Value, OperandOrigin.Parameter, false);
                }
                // r-def-expr-sql/sql-foreign-identifier-quoting calls 42, 49, 63, 70, 77, 84,
                // r-q129-expr-funcs/param-markers-contexts-{accdb,mdb}:
                // @ID, :ID, @p, :p bind to a matching declared PARAMETER if present, else as implicit unresolved parameters.
                (_foreignParameterMarkerOffsets ??= []).Add(node.Offset);
                int markerIndex = parameters.FindIndex(p => p.Is(name));
                if (markerIndex < 0)
                {
                    parameters.Add(new QueryParameter(name, 10, Declared: false));
                    markerIndex = parameters.Count - 1;
                }
                QueryParameter mp = parameters[markerIndex];
                mp.Used = true;
                bool isGuidMarker = mp.Declared && mp.DaoType == 15;
                return new SlotBinding(
                    ParameterSlot0 + markerIndex,
                    mp.Declaring,
                    mp.Declared && mp.DaoType == 1 ? StaticType.Boolean : StaticType.Value,
                    OperandOrigin.Parameter,
                    IsExtendedDateTime: mp.Declared && mp.DaoType is 20 or 26,
                    IsGuid: isGuidMarker,
                    AllowBareBinary: mp.Declared && mp.DaoType is 9 or 11,
                    IsDeclaredParameter: mp.Declared,
                    AllowBareGuid: isGuidMarker);
            }
            int declaredIdx = parameters.FindIndex(p => p.Declared && p.Is(name));
            if (declaredIdx >= 0)
            {
                QueryParameter dp = parameters[declaredIdx];
                dp.Used = true;
                bool isGuidParam = dp.DaoType == 15;
                return new SlotBinding(
                    ParameterSlot0 + declaredIdx,
                    dp.Declaring,
                    dp.DaoType == 1 ? StaticType.Boolean : StaticType.Value,
                    OperandOrigin.Parameter,
                    IsExtendedDateTime: dp.DaoType is 20 or 26,
                    IsGuid: isGuidParam,
                    AllowBareBinary: dp.DaoType is 9 or 11,
                    IsDeclaredParameter: true,
                    AllowBareGuid: isGuidParam);
            }
            if (Column(name, out _) is not null || (!TreatAliasesAsParameters && aliases.Contains(name)))
            {
                return null;
            }
            bool hasDerived = TryDerivedColumn(name, out int sourceIndex, out int colIndex, out ResultColumn? col, out bool derivedAmbiguous);
            if (derivedAmbiguous)
            {
                return null;
            }
            if (hasDerived)
            {
                sources[sourceIndex].ReferencedColumns![colIndex] = true;
                bool isBool = col!.FieldType == 1 || col.Program.Type == StaticType.Boolean;
                bool isDerivedBaseColumn = col.Origin == ColumnOrigin.BaseColumn && col.SourceColumn?.Column.CalculatedResultType is null;
                return new SlotBinding(
                    EncodeDerivedSlot(sourceIndex, colIndex),
                    isBool ? VarType.Bool : DeclaredVarTypeOfFieldType(col.FieldType),
                    isBool ? StaticType.Boolean : StaticType.Value,
                    OperandOrigin.Derived,
                    col.FieldType == 26,
                    IsGuid: col.FieldType == 15,
                    AllowBareBinary: AllowDerivedDistinctBinaryGuid && isDerivedBaseColumn && col.FieldType == 9,
                    AllowBareGuid: AllowDerivedDistinctBinaryGuid && isDerivedBaseColumn && col.FieldType == 15);
            }
            if (bindComplexProperty?.Invoke(node) is { } complexSlot)
            {
                return complexSlot;
            }
            if (outerChain is not null)
            {
                if (outerChain.TryResolve(node, out bool outerAmbiguous, out ExpressionFailure? outerFailure) is { } outerSlot)
                {
                    return outerSlot;
                }
                if (outerAmbiguous || outerFailure is not null)
                {
                    return null;
                }
            }
            if (!node.Bracketed && node.RawText is null
                && (name.Equals("Now", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Rnd", StringComparison.OrdinalIgnoreCase)))
            {
                // evidence/r-def-expr-sql/params-undeclared-host-names (80b9661c4f.a1 calls 225.count, 227, 249.count, 251):
                // unresolved bare unbracketed Now and Rnd bind as zero-arg functions rather than implicit parameters.
                return null;
            }
            if (IsInvalidBracketedDottedName(node))
            {
                // evidence/r-def-expr-sql/params-undeclared-host-names (80b9661c4f.a1 calls 33.count, 35: WHERE ID = [x.y]):
                // keep Substitute side-effect-free (do not create an implicit parameter); Resolve(SyntaxNode, ...) reports DAO 3126
                // directly from node.RawText at the node's own offset, while a valid qualified column like [Dm.ID] resolves above.
                return null;
            }
            int index = parameters.FindIndex(p => !p.Declared && p.Is(name));
            if (index < 0)
            {
                // evidence/r-def-expr-sql/params-undeclared-host-names (80b9661c4f.a1 calls 57, 81, 105, 129, 189, 369, 381):
                // preserve the written per-segment bracket spelling (e.g. [Forms]![F]![C], [Forms]![F]!C, Reports![R]![C],
                // [Me].x, [NoSuch].[ID], [Dm]![NoSuch]) on implicit parameters.
                string paramName = node.RawText is { } raw && raw.Contains('[') && !raw.Contains('`')
                    ? raw
                    : (node.Offset >= 0 && node.Offset < source.Length && source[node.Offset] == '[' ? $"[{name}]" : name);
                parameters.Add(new QueryParameter(paramName, 10, Declared: false));
                index = parameters.Count - 1;
            }
            QueryParameter p = parameters[index];
            p.Used = true;
            return new SlotBinding(ParameterSlot0 + index, p.Declaring, p.DaoType == 1 ? StaticType.Boolean : StaticType.Value, OperandOrigin.Parameter, p.DaoType == 20);
        }

        /// <summary>The slot of a field reference, or null; an ambiguous name sets <paramref name="ambiguous"/>.</summary>
        public int? Slot(string name)
        {
            ColumnBinding? c = Column(name, out bool ambiguous);
            bool hasDerived = TryDerivedColumn(name, out int derivedSource, out _, out _, out bool derivedAmbiguous);
            if (ambiguous || derivedAmbiguous || (c is not null && hasDerived))
            {
                return -1;
            }
            if (c is not null)
            {
                return c.Value.Source;
            }
            return hasDerived ? derivedSource : null;
        }

        internal bool TryDerivedColumn(string name, out int sourceIndex, out int colIndex, out ResultColumn? col, out bool ambiguous)
        {
            sourceIndex = -1;
            colIndex = -1;
            col = null;
            ambiguous = false;
            int dot = name.LastIndexOf('.');
            if (dot > 0)
            {
                string qualifier = name[..dot], field = name[(dot + 1)..];
                foreach (SourceSlot s in sources)
                {
                    if (s.Subquery is not { } sub || s.ScopeName.Length == 0 || !string.Equals(s.ScopeName, qualifier, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    int idx = s.SubqueryColumn(field, out bool slotAmbiguous);
                    if (slotAmbiguous)
                    {
                        ambiguous = true;
                        return false;
                    }
                    if (idx >= 0)
                    {
                        sourceIndex = s.Index;
                        colIndex = idx;
                        col = sub.Columns[idx];
                        return true;
                    }
                }
                return false;
            }
            bool found = false;
            foreach (SourceSlot s in sources)
            {
                if (s.Subquery is not { } sub)
                {
                    continue;
                }
                int idx = s.SubqueryColumn(name, out bool slotAmbiguous);
                if (slotAmbiguous)
                {
                    ambiguous = true;
                    continue;
                }
                if (idx >= 0)
                {
                    if (found)
                    {
                        ambiguous = true;
                        continue;
                    }
                    found = true;
                    sourceIndex = s.Index;
                    colIndex = idx;
                    col = sub.Columns[idx];
                }
            }
            return found;
        }

        internal ColumnBinding? ResolveLocalColumn(string name, out bool ambiguous) => Column(name, out ambiguous);

        private ColumnBinding? Column(string name, out bool ambiguous)
        {
            ambiguous = false;
            int sep = name.LastIndexOf('.');
            if (sep < 0 && AllowBangTableQualifier)
            {
                int bang = name.IndexOf('!');
                if (bang > 0 && name.IndexOf('!', bang + 1) < 0)
                {
                    // r-def-expr-sql/sql-foreign-identifier-quoting calls 126, 133: [Dm]![ID] and Dm!ID resolve in single-table SELECT list.
                    sep = bang;
                }
            }
            if (sep > 0)
            {
                string qualifier = name[..sep], field = name[(sep + 1)..];
                foreach (SourceSlot s in sources)
                {
                    if (string.Equals(s.ScopeName, qualifier, StringComparison.OrdinalIgnoreCase) && s.Column(field) is { } column)
                    {
                        return new ColumnBinding(s.Index, column);
                    }
                }
                return null;
            }
            ColumnBinding? found = null;
            foreach (SourceSlot s in sources)
            {
                if (s.Column(name) is { } column)
                {
                    ambiguous |= found is not null;
                    found ??= new ColumnBinding(s.Index, column);
                }
            }
            return found;
        }

        internal static bool IsInvalidBracketedDottedName(SyntaxNode node) =>
            node.RawText is { } raw
            && raw.Length >= 3
            && raw[0] == '['
            && raw[^1] == ']'
            && raw.IndexOf(']', 1) == raw.Length - 1
            && raw.IndexOf('.', 1) > 0;

        public override ColumnBinding? Resolve(SyntaxNode node, out ExpressionFailure? failure)
        {
            ColumnBinding? resolved = Resolve(node.Text!, out failure);
            if (resolved is null && failure is null && IsInvalidBracketedDottedName(node))
            {
                failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3126, $"Invalid bracketing of name '{node.RawText!}'.");
            }
            return resolved;
        }

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            int sep = name.LastIndexOf('.');
            if (sep < 0 && AllowBangTableQualifier)
            {
                int bang = name.IndexOf('!');
                if (bang > 0 && name.IndexOf('!', bang + 1) < 0)
                {
                    sep = bang;
                }
            }
            if (sep > 0)
            {
                string qualifier = name[..sep], field = name[(sep + 1)..];
                foreach (SourceSlot s in sources)
                {
                    if (string.Equals(s.ScopeName, qualifier, StringComparison.OrdinalIgnoreCase) && s.Column(field) is { } column)
                    {
                        return new ColumnBinding(s.Index, column);
                    }
                }
                TryDerivedColumn(name, out _, out _, out _, out bool qualifiedDerivedAmbiguous);
                if (qualifiedDerivedAmbiguous)
                {
                    // evidence/r-q77-lab-ready-gate/sql-replace-default-dt2-forms-and-guid-where (c92cc58be8.a1 call 182):
                    // qualified reference to an ambiguous column of a derived table (SELECT sub.Id FROM (SELECT T1.Id, T2.Id ...) AS sub) fails 3079.
                    failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3079, $"The specified field '{name}' could refer to more than one table listed in the FROM clause of your SQL statement.") with { Subject = name };
                    return null;
                }
            }
            else
            {
                ColumnBinding? found = null;
                foreach (SourceSlot s in sources)
                {
                    if (s.Column(name) is { } column)
                    {
                        if (found is not null)
                        {
                            // qualified.md R-SQL-1 SQL-B: an ambiguous name fails 3079.
                            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3079, $"The specified field '{name}' could refer to more than one table listed in the FROM clause of your SQL statement.") with { Subject = name };
                            return null;
                        }
                        found = new ColumnBinding(s.Index, column);
                    }
                }
                bool hasDerived = TryDerivedColumn(name, out _, out _, out _, out bool derivedAmbiguous);
                if (derivedAmbiguous || (found is not null && hasDerived))
                {
                    failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3079, $"The specified field '{name}' could refer to more than one table listed in the FROM clause of your SQL statement.") with { Subject = name };
                    return null;
                }
                if (found is not null)
                {
                    return found;
                }
            }
            if (!TreatAliasesAsParameters && aliases.Contains(name))
            {
                failure = ExpressionFailure.Open(ExpressionPhase.Bind, "NotModelled.AliasReference", $"'{name}' names a result alias: alias precedence is R-SQL-1/3's question (II-11 §2)");
                return null;
            }
            if (outerChain is not null)
            {
                if (outerChain.IsAmbiguous(name))
                {
                    failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3079, $"The specified field '{name}' could refer to more than one table listed in the FROM clause of your SQL statement.") with { Subject = name };
                    return null;
                }
                if (outerChain.TryGetFailure(name, out ExpressionFailure? outerFailure))
                {
                    failure = outerFailure;
                    return null;
                }
            }
            // A name no source resolves is substituted as a parameter before it is resolved.
            return null;
        }

        public override bool LeadsIndex(ColumnBinding field) => InWhere && sources[field.Source].IndexLeaders.Contains(field.Column.PhysicalNumber);

        public override IndexedTextLikeKind QueryIndexedLike(ColumnBinding field) =>
            InWhere ? sources[field.Source].QueryIndexedLike(field.Column) : IndexedTextLikeKind.None;
    }

    /// <summary>
    /// The scope of a grouped SELECT's output (II-11 §13): a GROUP BY key or an aggregate is a slot of the group row; a
    /// field outside both is 3122 (r-sql-1: "Your query does not include the specified expression 'g' as part of an
    /// aggregate function.").
    /// </summary>
    internal sealed class GroupScope(
        List<SyntaxNode> keys,
        List<bool> keyReferenced,
        List<AggregateSpec> aggregates,
        List<(VarType Declared, StaticType Type)> keyTypes,
        List<ColumnBinding?> keyFields,
        List<StaticTypeResult> keyStaticTypes,
        SourceScope input,
        Func<SyntaxNode, ExpressionSchema, OperandContract, (SubqueryBinding? Binding, ExpressionFailure? Failure)>? bindSubquery = null) : ExpressionSchema
    {
        private HashSet<string>? _complexNames;
        public string? Item { get; set; }

        private int FindKeySlot(string name)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i] is { Kind: SyntaxKind.Name, Text: { } kt } && string.Equals(kt, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            if (input.Resolve(name, out _) is { } resolved)
            {
                for (int i = 0; i < keyFields.Count; i++)
                {
                    if (keyFields[i] is { } kf && kf.Source == resolved.Source && kf.Column.PhysicalNumber == resolved.Column.PhysicalNumber)
                    {
                        return i;
                    }
                }
            }
            return -1;
        }

        internal bool CanResolve(string name) =>
            FindKeySlot(name) >= 0 || (input.OuterChain is not null && input.OuterChain.CanResolve(name));

        internal bool IsAmbiguous(string name) =>
            FindKeySlot(name) < 0
            && input.OuterChain is not null
            && input.OuterChain.IsAmbiguous(name);

        internal (VarType Declared, bool IsExtendedDateTime, bool IsGuid, bool AllowBareBinary, bool AllowBareGuid) SlotMetadata(int slot)
        {
            if (slot < keys.Count)
            {
                bool isGuid = IsGuidKey(slot);
                bool isBinary = IsBinaryKey(slot);
                return (keyTypes[slot].Declared, IsExtendedDateTimeKey(slot), isGuid, isBinary, isGuid);
            }
            if (slot < OuterSlot0)
            {
                AggregateSpec agg = aggregates[slot - keys.Count];
                bool isGuidAgg = agg.FieldType == 15;
                bool isBinaryAgg = agg.FieldType == 9;
                return (agg.Result, agg.FieldType == 26, isGuidAgg, isBinaryAgg, isGuidAgg);
            }
            return input.SlotMetadata(slot);
        }

        public override SubqueryBinding? BindSubquery(SyntaxNode node, OperandContract leftContract, out ExpressionFailure? failure)
        {
            if (bindSubquery is null)
            {
                return base.BindSubquery(node, leftContract, out failure);
            }
            (SubqueryBinding? binding, ExpressionFailure? err) = bindSubquery(node, this, leftContract);
            failure = err;
            return binding;
        }

        public ColumnDescriptor? KeyColumn(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    return keyFields[i]?.Column;
                }
            }
            return null;
        }

        public StaticTypeResult? KeyStaticType(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    return keyStaticTypes[i];
                }
            }
            return null;
        }

        public AggregateSpec? Aggregate(SyntaxNode node)
        {
            for (int i = 0; i < aggregates.Count; i++)
            {
                if (ReferenceEquals(aggregates[i].Node, node))
                {
                    return aggregates[i];
                }
            }
            return null;
        }

        private bool IsExtendedDateTimeKey(int slot) =>
            keyFields[slot]?.Column.TypeCode == NativeTypes.ExtendedDateTime
            || keyStaticTypes[slot].FieldType == 26;

        private bool IsBinaryKey(int slot) =>
            keyFields[slot]?.Column.TypeCode == NativeTypes.Binary
            || keyStaticTypes[slot].FieldType == 9;

        private bool IsGuidKey(int slot) =>
            keyFields[slot]?.Column.TypeCode == NativeTypes.Guid
            || keyStaticTypes[slot].FieldType == 15;

        private SlotBinding GroupKeySlot(int slot)
        {
            bool isGuid = IsGuidKey(slot);
            bool isBinary = IsBinaryKey(slot);
            return new SlotBinding(
                slot,
                keyTypes[slot].Declared,
                keyTypes[slot].Type,
                OperandOrigin.Field,
                IsExtendedDateTime: IsExtendedDateTimeKey(slot),
                IsGuid: isGuid,
                AllowBareBinary: isBinary,
                AllowBareGuid: isGuid);
        }

        public bool IsBareBinarySlot(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    return IsBinaryKey(i);
                }
            }
            if (node is { Kind: SyntaxKind.Name, Text: { } keyName } && FindKeySlot(keyName) is int keySlot and >= 0)
            {
                return IsBinaryKey(keySlot);
            }
            for (int i = 0; i < aggregates.Count; i++)
            {
                if (ReferenceEquals(aggregates[i].Node, node))
                {
                    return aggregates[i].FieldType == 9;
                }
            }
            return false;
        }

        public bool IsBareGuidSlot(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    return IsGuidKey(i);
                }
            }
            if (node is { Kind: SyntaxKind.Name, Text: { } keyName } && FindKeySlot(keyName) is int keySlot and >= 0)
            {
                return IsGuidKey(keySlot);
            }
            for (int i = 0; i < aggregates.Count; i++)
            {
                if (ReferenceEquals(aggregates[i].Node, node))
                {
                    return aggregates[i].FieldType == 15;
                }
            }
            return false;
        }

        public override SlotBinding? Substitute(SyntaxNode node)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (SameExpression(node, keys[i]))
                {
                    keyReferenced[i] = true;
                    return GroupKeySlot(i);
                }
            }
            if (node is { Kind: SyntaxKind.Name, Text: { } keyName } && FindKeySlot(keyName) is int keySlot and >= 0)
            {
                // r-sql-13b/sub-correlated-select-list #740: qualified outer reference (JA.g) to an unqualified GROUP BY key (g).
                keyReferenced[keySlot] = true;
                return GroupKeySlot(keySlot);
            }
            for (int i = 0; i < aggregates.Count; i++)
            {
                if (ReferenceEquals(aggregates[i].Node, node))
                {
                    bool isGuidAgg = aggregates[i].FieldType == 15;
                    bool isBinaryAgg = aggregates[i].FieldType == 9;
                    return new SlotBinding(keys.Count + i, aggregates[i].Result, StaticType.Value, OperandOrigin.Field, aggregates[i].FieldType == 26, IsGuid: isGuidAgg, AllowBareBinary: isBinaryAgg, AllowBareGuid: isGuidAgg);
                }
            }
            if (node is { Kind: SyntaxKind.Name, Text: { } name } && input.TryDerivedColumn(name, out _, out _, out _, out _))
            {
                return null;
            }
            if (input.Substitute(node) is { } innerBinding)
            {
                if (innerBinding.Slot >= ComplexSlot0 && innerBinding.Slot < ParameterSlot0)
                {
                    if (node.Text is { } complexName)
                    {
                        (_complexNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(complexName);
                    }
                    return null;
                }
                return innerBinding;
            }
            return null;
        }

        /// <summary>
        /// A field outside the keys and aggregates is 3122; any other name is resolved by the input scope, so an unresolved
        /// one is a parameter (r-sql-13b: <c>GROUP BY g ORDER BY n</c> with <c>n</c> an alias fails 3061).
        /// </summary>
        public override ColumnBinding? Resolve(SyntaxNode node, out ExpressionFailure? failure)
        {
            string name = node.Text!;
            failure = null;
            if (_complexNames?.Contains(name) != true)
            {
                ColumnBinding? resolved = input.Resolve(node, out failure);
                if (failure is not null)
                {
                    return null;
                }
                if (resolved is null && !input.TryDerivedColumn(name, out _, out _, out _, out _))
                {
                    return null;
                }
            }
            string quoted = CompactExpressionQuote(Item ?? name);
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3122, $"Your query does not include the specified expression '{quoted}' as part of an aggregate function.") with { Subject = name };
            return null;
        }

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            if (_complexNames?.Contains(name) != true)
            {
                ColumnBinding? resolved = input.Resolve(name, out failure);
                if (failure is not null)
                {
                    return null;
                }
                if (resolved is null && !input.TryDerivedColumn(name, out _, out _, out _, out _))
                {
                    return null;
                }
            }
            string quoted = CompactExpressionQuote(Item ?? name);
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3122, $"Your query does not include the specified expression '{quoted}' as part of an aggregate function.") with { Subject = name };
            return null;
        }
    }

    /// <summary>
    /// Compacts spaces around operator and delimiter punctuation outside quotes/brackets to match ACE's re-rendered
    /// expression excerpts in 3122, 3096, 3098, and 3351 messages (r-q53-conv-abspos-subq-loc/groupby-expr-decagg-dao-*,
    /// r-sql-13b/group-aggregate-placement, r-sql-13b/union-order-by-forms).
    /// </summary>
    internal static string CompactExpressionQuote(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                sb.Append(c);
                if ((quote == '[' && c == ']') || (quote != '[' && c == quote))
                {
                    quote = '\0';
                }
                continue;
            }
            if (c is '\'' or '"' or '[')
            {
                quote = c;
                sb.Append(c);
                continue;
            }
            if (c == ' ')
            {
                char prev = sb.Length > 0 ? sb[^1] : '\0';
                int nextIdx = i + 1;
                while (nextIdx < text.Length && text[nextIdx] == ' ')
                {
                    nextIdx++;
                }
                char next = nextIdx < text.Length ? text[nextIdx] : '\0';
                if (prev is ',' or '=' or '<' or '>' or '+' or '-' or '*' or '/' or '('
                    || next is ',' or '=' or '<' or '>' or '+' or '-' or '*' or '/' or ')')
                {
                    i = nextIdx - 1;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>The scope of one star column: the name is the field.</summary>
    private sealed class FixedField(ColumnBinding field) : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return field;
        }
    }

    private sealed class FixedDerivedSlot(SlotBinding slot) : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) => node.Kind == SyntaxKind.Name ? slot : null;

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = null;
            return null;
        }
    }
}
