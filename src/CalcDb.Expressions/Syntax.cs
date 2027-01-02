using System.Text;

using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions;

/// <summary>The kinds of syntax node of the Access expression grammar (II-10 §2).</summary>
public enum SyntaxKind : byte
{
    /// <summary>A number, text, date, True/False or Null literal: <see cref="SyntaxNode.Value"/>.</summary>
    Literal,

    /// <summary>A name, as written (bracketed names without their brackets; a qualified name with its dots).</summary>
    Name,

    /// <summary>A unary operator (<see cref="ScalarOperation.Negate"/>, <see cref="ScalarOperation.Not"/>).</summary>
    Unary,

    /// <summary>A binary operator (arithmetic, <c>&amp;</c>, comparison, logical).</summary>
    Binary,

    /// <summary>A function call: <see cref="SyntaxNode.Text"/> and <see cref="SyntaxNode.Items"/>.</summary>
    Call,

    /// <summary><c>x [Not] Like p</c>.</summary>
    Like,

    /// <summary><c>x Is [Not] Null</c>.</summary>
    IsNull,

    /// <summary><c>x [Not] In (a, b, …)</c>.</summary>
    In,

    /// <summary><c>x [Not] Between a And b</c>.</summary>
    Between,

    /// <summary><c>*</c> as the whole argument list of a call (SQL <c>Count(*)</c>; W-06/parser-binder-scan).</summary>
    Star,

    /// <summary>A scalar subquery <c>(SELECT …)</c> in an expression (R-SQL-1 SQL-SUB-03/04).</summary>
    Subquery,

    /// <summary><c>EXISTS (SELECT …)</c> (R-SQL-1 SQL-SUB-03/04).</summary>
    Exists,

    /// <summary><c>x [NOT] IN (SELECT …)</c> (R-SQL-1 SQL-SUB-03/04).</summary>
    InSubquery,

    /// <summary><c>x &lt;cmp&gt; ANY|SOME|ALL (SELECT …)</c> (R-SQL-1 SQL-SUB-03/04).</summary>
    QuantifiedComparison,
}

/// <summary>
/// Callback supplied by <c>CalcDb.Sql</c> to parse a nested SQL <c>SELECT</c> inside an expression (subqueries
/// in <c>WHERE</c>, <c>SELECT</c>, <c>IN</c>, <c>EXISTS</c>, <c>ANY</c>/<c>ALL</c>). When null (Find criteria,
/// validation rules, action queries), subquery forms keep refusing with <c>NotModelled.Subquery</c>.
/// </summary>
public delegate bool SubqueryParser(string source, int start, out object? subquery, out int end, out ExpressionFailure? failure);

/// <summary>What a literal is, which decides its operand contract and its static type.</summary>
public enum LiteralKind : byte
{
    Number,
    Text,
    Date,
    Boolean,
    Null,
    Bytes,
    Guid,
}

/// <summary>
/// One node of a parsed expression (II-10 §2: the parse keeps the source; binding is separate). A literal keeps its value
/// (an owned BSTR for text, released by <see cref="ExpressionSyntax.Dispose"/>) and whether its spelling doubled its
/// delimiter (<c>'O''Brien'</c>), which an indexed Find answers differently (CUR-FIND indexed Text).
/// </summary>
public sealed class SyntaxNode
{
    public required SyntaxKind Kind { get; init; }

    public ScalarOperation Operation { get; init; }

    public LiteralKind Literal { get; init; }

    public NativeVariant Value { get; init; }

    public string? Text { get; init; }

    /// <summary>Raw source spelling of a bracketed or dot-qualified function call name (e.g. <c>[CDec]</c>, <c>VBA.CDec</c>, <c>[VBA].[CDec]</c>; <c>r-fix-expr-sql/cdec-argument-forms</c>).</summary>
    public string? RawText { get; init; }

    /// <summary>True when a name or call head was written with bracket/backtick quoting (<c>[CDec](1)</c>).</summary>
    public bool Bracketed { get; init; }

    /// <summary>True when a SQL expression name was lexed from a foreign parameter marker (<c>@id</c>, <c>:id</c>, or <c>?</c>; <c>r-def-expr-sql/sql-foreign-identifier-quoting</c>).</summary>
    public bool IsParameterMarker { get; init; }

    public byte[]? Bytes { get; init; }

    public bool Negated { get; init; }

    /// <summary>True when <see cref="Kind"/> is <see cref="SyntaxKind.Like"/> parsed from the <c>ALIKE</c> operator (always ANSI-92 wildcards; r-expr-1/pat-01-wildcard-modes).</summary>
    public bool Alike { get; init; }

    public bool DoubledDelimiter { get; init; }

    public SyntaxNode? Left { get; init; }

    public SyntaxNode? Right { get; init; }

    public IReadOnlyList<SyntaxNode> Items { get; init; } = [];

    /// <summary>The parsed SQL subquery AST for <see cref="SyntaxKind.Subquery"/>, <see cref="SyntaxKind.Exists"/>, <see cref="SyntaxKind.InSubquery"/>, or <see cref="SyntaxKind.QuantifiedComparison"/>.</summary>
    public object? Subquery { get; init; }

    /// <summary>True for <c>ALL</c> and false for <c>ANY</c>/<c>SOME</c> on <see cref="SyntaxKind.QuantifiedComparison"/>.</summary>
    public bool QuantifierAll { get; init; }

    /// <summary>The offset of the node's first unit in the source.</summary>
    public int Offset { get; init; }

    /// <summary>For parenthesized calls and subqueries, the offset of the closing <c>)</c> in the source (0 if unset).</summary>
    public int CloseOffset { get; init; }
}

/// <summary>A parsed expression: its root, or the syntax error ACE reports for the text (3077).</summary>
public sealed unsafe class ExpressionSyntax : IDisposable
{
    private readonly List<nint> _texts;
    private readonly List<IDisposable> _subqueries;

    internal ExpressionSyntax(SyntaxNode? root, ExpressionFailure? failure, List<nint> texts, List<IDisposable>? subqueries = null)
    {
        Root = root;
        Failure = failure;
        _texts = texts;
        _subqueries = subqueries ?? [];
    }

    public SyntaxNode? Root { get; }

    public ExpressionFailure? Failure { get; }

    /// <summary>
    /// Parse <paramref name="source"/> with the Access grammar (II-10 §2): an operator-precedence parser over a lexer that
    /// reads one token at a time, so the first error in reading order is the one reported (<c>S = 'O'Brien'</c> stops at
    /// <c>Brien</c>, a missing operator, before its unterminated string). Precedence, lowest first: Imp, Eqv, Xor, Or,
    /// And, Not, comparison (= &lt;&gt; &lt; &gt; &lt;= &gt;= Like Is In Between), &amp;, + -, Mod, \, * /, unary -, ^.
    /// </summary>
    public static ExpressionSyntax Parse(ReadOnlySpan<char> source) => Parse(source, null);

    private static readonly object s_calculatedSubqueryMarker = new();

    /// <summary>
    /// Parse <paramref name="source"/> for a calculated-column expression, recognizing parenthesized SQL subquery forms
    /// (<c>(SELECT …)</c>, <c>EXISTS (SELECT …)</c>, <c>x [NOT] IN (SELECT …)</c>, <c>x &lt;cmp&gt; ANY|SOME|ALL (SELECT …)</c>)
    /// so <see cref="ExpressionProgram.CompileCalculated"/> reaches ACE 3859 instead of failing <c>NotModelled.Subquery</c>
    /// during parsing.
    /// </summary>
    internal static ExpressionSyntax ParseCalculated(ReadOnlySpan<char> source) =>
        Parse(source, TrySkipBalancedSelectSubquery, allowForeignParameterMarkers: true);

    private static bool TrySkipBalancedSelectSubquery(string source, int start, out object? subquery, out int end, out ExpressionFailure? failure)
    {
        subquery = null;
        end = start;
        failure = null;

        int p = start;
        while (p < source.Length && char.IsWhiteSpace(source[p]))
        {
            p++;
        }

        if (p + 6 > source.Length
            || !source.AsSpan(p, 6).Equals("SELECT", StringComparison.OrdinalIgnoreCase)
            || (p + 6 < source.Length && (char.IsLetterOrDigit(source[p + 6]) || source[p + 6] == '_')))
        {
            failure = ExpressionFailure.Open(ExpressionPhase.Parse, "NotModelled.Subquery", "a subquery (EXISTS): R-SQL-1 SQL-SUB, W-06/relational-spill") with { Site = p };
            return false;
        }

        int depth = 0;
        while (p < source.Length)
        {
            char ch = source[p];
            if (ch is '\'' or '"')
            {
                char quote = ch;
                p++;
                bool closed = false;
                while (p < source.Length)
                {
                    if (source[p] == quote)
                    {
                        if (p + 1 < source.Length && source[p + 1] == quote)
                        {
                            p += 2;
                            continue;
                        }
                        p++;
                        closed = true;
                        break;
                    }
                    p++;
                }
                if (!closed)
                {
                    failure = ExpressionFailure.Ace(ExpressionPhase.Parse, 3077, ExpressionMessages.StringSyntax) with { Site = source.Length };
                    end = source.Length;
                    return false;
                }
                continue;
            }
            if (ch == '#')
            {
                int close = source.IndexOf('#', p + 1);
                if (close < 0)
                {
                    failure = ExpressionFailure.Ace(ExpressionPhase.Parse, 3077, ExpressionMessages.DateSyntax) with { Site = source.Length };
                    end = source.Length;
                    return false;
                }
                p = close + 1;
                continue;
            }
            if (ch is '[' or '`')
            {
                int close = source.IndexOf(ch == '[' ? ']' : '`', p + 1);
                if (close < 0)
                {
                    failure = ExpressionFailure.Ace(ExpressionPhase.Parse, 3077, ExpressionMessages.MissingParenthesis) with { Site = source.Length };
                    end = source.Length;
                    return false;
                }
                p = close + 1;
                continue;
            }
            if (ch == '(')
            {
                depth++;
                p++;
                continue;
            }
            if (ch == ')')
            {
                if (depth == 0)
                {
                    subquery = s_calculatedSubqueryMarker;
                    end = p;
                    return true;
                }
                depth--;
                p++;
                continue;
            }
            p++;
        }

        failure = ExpressionFailure.Ace(ExpressionPhase.Parse, 3077, ExpressionMessages.MissingParenthesis) with { Site = source.Length };
        end = source.Length;
        return false;
    }

    /// <summary>Parse <paramref name="source"/>, optionally parsing embedded SQL subqueries via <paramref name="parseSubquery"/>.</summary>
    public static ExpressionSyntax Parse(ReadOnlySpan<char> source, SubqueryParser? parseSubquery) =>
        Parse(source, parseSubquery, allowForeignParameterMarkers: false, allowAtColonNames: false);

    internal static ExpressionSyntax Parse(
        ReadOnlySpan<char> source,
        SubqueryParser? parseSubquery,
        bool allowForeignParameterMarkers = false,
        bool allowAtColonNames = false)
    {
        var parser = new Parser(source.ToString(), 0, parseSubquery, allowForeignParameterMarkers: allowForeignParameterMarkers, allowAtColonNames: allowAtColonNames);
        try
        {
            SyntaxNode root = parser.Expression();
            parser.ExpectEnd();
            return new ExpressionSyntax(root, null, parser.Texts, parser.Subqueries);
        }
        catch (SyntaxError e)
        {
            return parser.Failed(e);
        }
        catch (NotModelledSyntax e)
        {
            return parser.Failed(e);
        }
        catch (SubqueryError e)
        {
            return parser.Failed(e);
        }
    }

    /// <summary>
    /// Parse one expression of a larger text (W-06/parser-binder-scan, II-11 §2: the SQL grammar's expressions are this
    /// grammar), from <paramref name="start"/> up to the first token that cannot continue it: a SQL word such as
    /// <c>FROM</c> or <c>AS</c>, a comma, <c>;</c>, a closing parenthesis it did not open, or the end. <paramref name="end"/>
    /// is that token's offset. On a syntax error the failure is the Find context's 3077 with <see cref="ExpressionFailure.Site"/>
    /// at the offset where it was detected; the SQL layer reports it in its own words (3075).
    /// </summary>
    public static ExpressionSyntax ParseFragment(string source, int start, out int end) =>
        ParseFragment(source, start, null, out end);

    /// <summary>Parse one expression fragment of a larger SQL statement, optionally parsing embedded SQL subqueries.</summary>
    public static ExpressionSyntax ParseFragment(string source, int start, SubqueryParser? parseSubquery, out int end, bool allowForeignParameterMarkers = false)
    {
        var parser = new Parser(source, start, parseSubquery, isFragment: true, allowForeignParameterMarkers: allowForeignParameterMarkers);
        try
        {
            SyntaxNode root = parser.Expression();
            end = parser.Position;
            return new ExpressionSyntax(root, null, parser.Texts, parser.Subqueries);
        }
        catch (SyntaxError e)
        {
            end = parser.ErrorPosition;
            return parser.Failed(e);
        }
        catch (NotModelledSyntax e)
        {
            end = parser.ErrorPosition;
            return parser.Failed(e);
        }
        catch (SubqueryError e)
        {
            end = parser.ErrorPosition;
            return parser.Failed(e);
        }
    }

    /// <summary>
    /// Expands implied left operands and bare literals inside a field-level <c>ValidationRule</c>
    /// (<c>evidence/r-q42-field-rule-and/</c>, qualified.md <c>R-EXPR-1 EXPR-MUTATION r-q42</c>), using the same lexer
    /// and operator-precedence grammar as <see cref="Parse"/> without altering regular SQL or TableDef parsing.
    /// </summary>
    internal static string ExpandFieldRule(string rule, string field, out FieldRuleForm form)
    {
        var parser = new Parser(rule, 0);
        var edits = new List<SourceEdit>();
        var state = new FieldRuleState { AllClausesImpliedNotEqual = true };
        try
        {
            if (parser.TryLeadingAndNotEqual(field, edits, ref state))
            {
                form = FieldRuleForm.MultiClause;
                return ApplyEdits(rule, edits);
            }
            SyntaxNode root = parser.FieldExpression(field, edits, ref state, out _);
            parser.ExpectEnd();
            if (state.HasUnrecordedForm)
            {
                form = FieldRuleForm.UnrecordedMultiClause;
                return rule;
            }
            if (edits.Count == 0)
            {
                if (!state.HasLogical && !state.HasParen && !state.HasNotPrefix && root.Kind == SyntaxKind.Literal)
                {
                    form = FieldRuleForm.Literal;
                    return $"{field} = ({rule})";
                }
                if (!state.HasLogical && !state.HasParen && !state.HasNotPrefix
                    && root is { Kind: SyntaxKind.Call, Bracketed: false }
                    && string.Equals(root.Text, "Switch", StringComparison.OrdinalIgnoreCase)
                    && ReferencesFieldName(root, field))
                {
                    // evidence/r-q108-ready-gate/expr-functions-contexts-and-complex-edges-accdb-mdb (1e75b79cd3.a1 calls 179, 252, 256
                    // ACCDB & 723, 796, 800 MDB): bare field ValidationRule `Switch([X]>0, True, True, False)` with no top-level
                    // comparison operator and referencing its target field expands to `[X] = (Switch([X]>0, True, True, False))`
                    // (rejecting X=5 and X=-1 with 3317); 0-field bare Switch(True, 1) stays unexpanded so it refuses NotModelled.FieldRuleForm.
                    form = FieldRuleForm.SingleImplied;
                    return $"{field} = ({rule})";
                }
                form = FieldRuleForm.Direct;
                return rule;
            }
            if (!state.HasLogical && !state.HasParen && !state.HasNotPrefix)
            {
                form = state.AnyLiteralRewrite ? FieldRuleForm.Literal : FieldRuleForm.SingleImplied;
            }
            else if (state.HasLogical && !state.HasOtherLogical && !state.HasParen && !state.HasNotPrefix
                && state.AllClausesImpliedNotEqual && state.ClauseCount >= 2)
            {
                form = FieldRuleForm.AndNotEqualImplied;
            }
            else
            {
                form = FieldRuleForm.MultiClause;
            }
            return ApplyEdits(rule, edits);
        }
        catch (SyntaxError)
        {
            form = FieldRuleForm.Unparsed;
            return ApplyEdits(rule, edits);
        }
        catch (NotModelledSyntax)
        {
            form = FieldRuleForm.Unparsed;
            return ApplyEdits(rule, edits);
        }
        finally
        {
            parser.FreeTexts();
        }
    }

    private static bool ReferencesFieldName(SyntaxNode? node, string bracketedField)
    {
        if (node is null)
        {
            return false;
        }
        string bare = bracketedField.Length >= 2 && bracketedField[0] == '[' && bracketedField[^1] == ']'
            ? bracketedField[1..^1].Replace("]]", "]")
            : bracketedField;
        return ReferencesBareName(node, bare);

        static bool ReferencesBareName(SyntaxNode? n, string name)
        {
            if (n is null)
            {
                return false;
            }
            if (n.Kind == SyntaxKind.Name && n.Text is not null && string.Equals(n.Text, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (ReferencesBareName(n.Left, name) || ReferencesBareName(n.Right, name))
            {
                return true;
            }
            foreach (SyntaxNode item in n.Items)
            {
                if (ReferencesBareName(item, name))
                {
                    return true;
                }
            }
            return false;
        }
    }

    private readonly record struct SourceEdit(int Start, int Length, string Replacement);

    private struct FieldRuleState
    {
        public bool HasParen;
        public bool HasLogical;
        public bool HasOtherLogical;
        public bool HasNotPrefix;
        public bool AnyLiteralRewrite;
        public bool AllClausesImpliedNotEqual;
        public bool HasUnrecordedForm;
        public int ClauseCount;
    }

    private static string ApplyEdits(string rule, List<SourceEdit> edits)
    {
        if (edits.Count == 0)
        {
            return rule;
        }
        var sb = new StringBuilder(rule.Length + edits.Count * 16);
        int pos = 0;
        foreach (SourceEdit edit in edits)
        {
            if (edit.Start > pos)
            {
                sb.Append(rule, pos, edit.Start - pos);
            }
            sb.Append(edit.Replacement);
            pos = edit.Start + edit.Length;
        }
        if (pos < rule.Length)
        {
            sb.Append(rule, pos, rule.Length - pos);
        }
        return sb.ToString();
    }

    /// <summary>Free the text literals' BSTRs (a bound expression that keeps them takes them over: <see cref="TakeTexts"/>) and any parsed subqueries.</summary>
    public void Dispose()
    {
        foreach (nint b in _texts)
        {
            Bstrs.Free(b);
        }
        _texts.Clear();
        foreach (IDisposable sub in _subqueries)
        {
            sub.Dispose();
        }
        _subqueries.Clear();
    }

    /// <summary>Hand the text literals' BSTRs to a new owner.</summary>
    internal nint[] TakeTexts()
    {
        nint[] taken = [.. _texts];
        _texts.Clear();
        return taken;
    }

    internal sealed class SyntaxError(string message, int? site = null, bool exactExcerpt = false, bool fullClauseExcerpt = false) : Exception(message)
    {
        public int? Site { get; } = site;

        public bool ExactExcerpt { get; } = exactExcerpt;

        public bool FullClauseExcerpt { get; } = fullClauseExcerpt;
    }

    /// <summary>A form of the grammar CalcDb does not parse yet (a subquery, ALIKE, a parameter marker): named, never guessed.</summary>
    internal sealed class NotModelledSyntax(string name, string detail) : Exception(detail)
    {
        public string Name { get; } = name;
    }

    private sealed class SubqueryError(ExpressionFailure failure) : Exception(failure.Message)
    {
        public ExpressionFailure Failure { get; } = failure;
    }

    private enum TokenKind : byte
    {
        End,
        Number,
        MultiDotZero,
        Bytes,
        Text,
        Date,
        Guid,
        Name,
        Symbol,
        Keyword,
    }

    private readonly record struct Token(TokenKind Kind, int Start, int Length, string Text, bool Doubled = false, byte[]? Bytes = null, bool Bracketed = false, bool IsParameterMarker = false);

    /// <summary>The recursive-descent form of the precedence table; nesting depth is bounded by <see cref="MaxDepth"/>.</summary>
    private sealed class Parser(
        string source,
        int start,
        SubqueryParser? parseSubquery = null,
        bool isFragment = false,
        bool allowForeignParameterMarkers = false,
        bool allowAtColonNames = false)
    {
        private const int MaxDepth = 200;

        private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
        {
            // evidence/r-q82-ready-gate/yes-no-on-off-boolean-literals-accdb (ffb0ab8a4c.a1):
            // Yes, No, On, and Off are Jet/Access boolean literal keywords alongside True and False;
            // bracketed [Yes]/[No]/[On]/[Off] and qualified T.Yes/T.On stay TokenKind.Name in LexName.
            "And", "Or", "Not", "Xor", "Eqv", "Imp", "Mod", "Like", "Is", "Null", "In", "Between", "True", "False", "Yes", "No", "On", "Off",
        };

        private static bool IsBooleanLiteral(string text, out bool value)
        {
            if (text.Equals("True", StringComparison.OrdinalIgnoreCase)
                || text.Equals("Yes", StringComparison.OrdinalIgnoreCase)
                || text.Equals("On", StringComparison.OrdinalIgnoreCase))
            {
                value = true;
                return true;
            }
            if (text.Equals("False", StringComparison.OrdinalIgnoreCase)
                || text.Equals("No", StringComparison.OrdinalIgnoreCase)
                || text.Equals("Off", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
                return true;
            }
            value = false;
            return false;
        }

        private enum UnaryPrefixKind : byte
        {
            None,
            SingleMinus,
            OtherUnary,
        }

        private readonly int _start = start;
        private int _position = start;
        private int _lastTokenEnd = start;
        private UnaryPrefixKind _unaryPrefix;
        private int _unaryPrefixEnd = -1;
        private Token? _peeked;
        private int _depth;

        public List<nint> Texts { get; } = [];

        public List<IDisposable> Subqueries { get; } = [];

        /// <summary>The offset of the first token not consumed.</summary>
        public int Position => _peeked?.Start ?? SkipSpace(_position);

        /// <summary>Where the lexer stood when an error was raised: the end of the token it had read last.</summary>
        public int ErrorPosition => _peeked is { } t ? t.Start + t.Length : _position;

        private int SkipSpace(int p)
        {
            while (p < source.Length && char.IsWhiteSpace(source[p]))
            {
                p++;
            }
            return p;
        }

        public void FreeTexts()
        {
            foreach (nint b in Texts)
            {
                Bstrs.Free(b);
            }
            Texts.Clear();
            foreach (IDisposable sub in Subqueries)
            {
                sub.Dispose();
            }
            Subqueries.Clear();
        }

        public ExpressionSyntax Failed(SyntaxError e)
        {
            FreeTexts();
            return new ExpressionSyntax(null, ExpressionFailure.Ace(ExpressionPhase.Parse, 3077, e.Message) with { Site = e.Site ?? ErrorPosition, ExactExcerpt = e.ExactExcerpt, FullClauseExcerpt = e.FullClauseExcerpt }, []);
        }

        public ExpressionSyntax Failed(NotModelledSyntax e)
        {
            FreeTexts();
            return new ExpressionSyntax(null, ExpressionFailure.Open(ExpressionPhase.Parse, e.Name, e.Message) with { Site = ErrorPosition }, []);
        }

        public ExpressionSyntax Failed(SubqueryError e)
        {
            FreeTexts();
            return new ExpressionSyntax(null, e.Failure, []);
        }

        private object ParseSubqueryAt(int startOffset, string keyword)
        {
            if (parseSubquery is null)
            {
                throw new NotModelledSyntax("NotModelled.Subquery", $"a subquery ({keyword}): R-SQL-1 SQL-SUB, W-06/relational-spill");
            }
            if (!parseSubquery(source, startOffset, out object? sub, out int end, out ExpressionFailure? fail))
            {
                throw new SubqueryError(fail ?? ExpressionFailure.Open(ExpressionPhase.Parse, "NotModelled.Subquery", "subquery parse failed"));
            }
            if (sub is IDisposable disposable)
            {
                Subqueries.Add(disposable);
            }
            _position = end;
            _lastTokenEnd = end;
            _peeked = null;
            return sub!;
        }

        private Token Peek() => _peeked ??= Lex();

        private Token Next()
        {
            Token t = Peek();
            _peeked = null;
            _lastTokenEnd = t.Start + t.Length;
            return t;
        }

        private bool IsKeyword(string word) => Peek() is { Kind: TokenKind.Keyword } t && string.Equals(t.Text, word, StringComparison.OrdinalIgnoreCase);

        private bool IsSymbol(string symbol) => Peek() is { Kind: TokenKind.Symbol } t && t.Text == symbol;

        public void ExpectEnd()
        {
            Token t = Peek();
            if (t.Kind != TokenKind.End)
            {
                // r-def-expr-sql/expr-domain-criteria-and-failures call 231: DLookup('ID, N', 'Dm') -> 3075 "Syntax error (comma)".
                string message = t.Kind == TokenKind.Symbol && t.Text == ";"
                    ? ExpressionMessages.SyntaxError
                    : t.Kind == TokenKind.Symbol && t.Text == ","
                        ? ExpressionMessages.CommaSyntax
                        : ExpressionMessages.MissingOperator;
                throw new SyntaxError(message);
            }
        }

        public SyntaxNode Expression()
        {
            if (++_depth > MaxDepth)
            {
                throw new SyntaxError(ExpressionMessages.MissingOperator);
            }
            UnaryPrefixKind savedPrefix = _unaryPrefix;
            int savedPrefixEnd = _unaryPrefixEnd;
            _unaryPrefix = UnaryPrefixKind.None;
            _unaryPrefixEnd = -1;
            try
            {
                return Imp();
            }
            finally
            {
                _unaryPrefix = savedPrefix;
                _unaryPrefixEnd = savedPrefixEnd;
                _depth--;
            }
        }

        public bool TryLeadingAndNotEqual(string field, List<SourceEdit> edits, ref FieldRuleState state)
        {
            if (!IsKeyword("And"))
            {
                return false;
            }
            // r-q42-field-rule-and/put-refusals-accdb call 16, disc-text-forms-accdb R20, edge-forms-accdb E6/E7:
            // sole top-level "And <> <rhs>" parses the leading And as the bare text literal 'And' (so "And <> 5" on Long fails 3802).
            Token andToken = Next();
            if (Peek() is not { Kind: TokenKind.Symbol, Text: "<>" })
            {
                throw new SyntaxError(ExpressionMessages.MissingOperator);
            }
            state.AllClausesImpliedNotEqual = false;
            state.ClauseCount++;
            edits.Add(new SourceEdit(andToken.Start, andToken.Length, $"({field} = 'And')"));
            var synthetic = new SyntaxNode { Kind = SyntaxKind.Binary, Operation = ScalarOperation.Equal, Offset = andToken.Start };
            ComparisonSuffix(synthetic);
            if (Peek().Kind != TokenKind.End)
            {
                edits.Clear();
                throw new SyntaxError(ExpressionMessages.MissingOperator);
            }
            return true;
        }

        public SyntaxNode FieldExpression(string field, List<SourceEdit> edits, ref FieldRuleState state, out bool isBareLiteral)
        {
            Guard();
            try
            {
                return FieldImp(field, edits, ref state, out isBareLiteral);
            }
            finally
            {
                _depth--;
            }
        }

        private SyntaxNode FieldImp(string field, List<SourceEdit> edits, ref FieldRuleState state, out bool isBareLiteral) =>
            FieldLogical(field, edits, ref state, "Imp", ScalarOperation.Imp, isAnd: false, FieldEqv, out isBareLiteral);

        private SyntaxNode FieldEqv(string field, List<SourceEdit> edits, ref FieldRuleState state, out bool isBareLiteral) =>
            FieldLogical(field, edits, ref state, "Eqv", ScalarOperation.Eqv, isAnd: false, FieldXor, out isBareLiteral);

        private SyntaxNode FieldXor(string field, List<SourceEdit> edits, ref FieldRuleState state, out bool isBareLiteral) =>
            FieldLogical(field, edits, ref state, "Xor", ScalarOperation.Xor, isAnd: false, FieldOr, out isBareLiteral);

        private SyntaxNode FieldOr(string field, List<SourceEdit> edits, ref FieldRuleState state, out bool isBareLiteral) =>
            FieldLogical(field, edits, ref state, "Or", ScalarOperation.Or, isAnd: false, FieldAnd, out isBareLiteral);

        private SyntaxNode FieldAnd(string field, List<SourceEdit> edits, ref FieldRuleState state, out bool isBareLiteral) =>
            FieldLogical(field, edits, ref state, "And", ScalarOperation.And, isAnd: true, FieldNot, out isBareLiteral);

        private delegate SyntaxNode FieldLevel(string field, List<SourceEdit> edits, ref FieldRuleState state, out bool isBareLiteral);

        private SyntaxNode FieldLogical(
            string field,
            List<SourceEdit> edits,
            ref FieldRuleState state,
            string word,
            ScalarOperation operation,
            bool isAnd,
            FieldLevel next,
            out bool isBareLiteral)
        {
            SyntaxNode left = next(field, edits, ref state, out isBareLiteral);
            while (IsKeyword(word))
            {
                Token t = Next();
                state.HasLogical = true;
                if (!isAnd)
                {
                    state.HasOtherLogical = true;
                    state.AllClausesImpliedNotEqual = false;
                }
                isBareLiteral = false;
                SyntaxNode right = next(field, edits, ref state, out _);
                left = new SyntaxNode { Kind = SyntaxKind.Binary, Operation = operation, Left = left, Right = right, Offset = t.Start };
            }
            return left;
        }

        private SyntaxNode FieldNot(string field, List<SourceEdit> edits, ref FieldRuleState state, out bool isBareLiteral)
        {
            if (IsKeyword("Not"))
            {
                Token notToken = Next();
                isBareLiteral = false;
                state.AllClausesImpliedNotEqual = false;
                if (IsKeyword("Like") || IsKeyword("In") || IsKeyword("Between"))
                {
                    // Implied negated predicate: Not Like / Not In / Not Between (r-q42-field-rule-and/put-forms-accdb, disc-text-forms-accdb R06..R08).
                    state.ClauseCount++;
                    edits.Add(new SourceEdit(notToken.Start, 0, field + " "));
                    var syntheticField = new SyntaxNode { Kind = SyntaxKind.Name, Text = field, Offset = notToken.Start };
                    SyntaxNode predicate = ParsePredicateAfterNot(syntheticField, notToken.Start);
                    return ComparisonSuffix(predicate);
                }
                state.HasNotPrefix = true;
                Guard();
                try
                {
                    SyntaxNode operand = FieldNot(field, edits, ref state, out _);
                    return new SyntaxNode { Kind = SyntaxKind.Unary, Operation = ScalarOperation.Not, Left = operand, Offset = notToken.Start };
                }
                finally
                {
                    _depth--;
                }
            }
            return FieldClause(field, edits, ref state, out isBareLiteral);
        }

        private SyntaxNode FieldClause(string field, List<SourceEdit> edits, ref FieldRuleState state, out bool isBareLiteral)
        {
            isBareLiteral = false;
            if (IsSymbol("("))
            {
                int savedPosition = _position;
                int savedLastTokenEnd = _lastTokenEnd;
                Token? savedPeeked = _peeked;
                int savedEditCount = edits.Count;
                int savedTextCount = Texts.Count;
                FieldRuleState savedState = state;

                Next(); // (
                SyntaxNode inner = FieldExpression(field, edits, ref state, out bool innerBareLiteral);
                CloseParenthesis();

                if (IsTighterThanComparison() || (innerBareLiteral && IsComparisonStart()))
                {
                    _position = savedPosition;
                    _lastTokenEnd = savedLastTokenEnd;
                    _peeked = savedPeeked;
                    edits.RemoveRange(savedEditCount, edits.Count - savedEditCount);
                    for (int i = savedTextCount; i < Texts.Count; i++)
                    {
                        Bstrs.Free(Texts[i]);
                    }
                    Texts.RemoveRange(savedTextCount, Texts.Count - savedTextCount);
                    state = savedState;
                }
                else
                {
                    state.HasParen = true;
                    state.AllClausesImpliedNotEqual = false;
                    if (IsComparisonStart())
                    {
                        return ComparisonSuffix(inner);
                    }
                    isBareLiteral = innerBareLiteral;
                    return inner;
                }
            }

            if (IsImpliedComparisonStart())
            {
                Token first = Peek();
                state.ClauseCount++;
                edits.Add(new SourceEdit(first.Start, 0, field + " "));
                var syntheticField = new SyntaxNode { Kind = SyntaxKind.Name, Text = field, Offset = first.Start };
                SyntaxNode result = ComparisonSuffix(syntheticField);
                if (result is not { Kind: SyntaxKind.Binary, Operation: ScalarOperation.NotEqual } || !ReferenceEquals(result.Left, syntheticField))
                {
                    state.AllClausesImpliedNotEqual = false;
                }
                return result;
            }

            int clauseStart = Peek().Start;
            SyntaxNode expr = Comparison();
            state.ClauseCount++;
            state.AllClausesImpliedNotEqual = false;
            if (expr.Kind == SyntaxKind.Literal && expr.Literal is LiteralKind.Number or LiteralKind.Text or LiteralKind.Date)
            {
                int len = _lastTokenEnd - clauseStart;
                state.AnyLiteralRewrite = true;
                isBareLiteral = true;
                edits.Add(new SourceEdit(clauseStart, len, $"{field} = ({source.AsSpan(clauseStart, len)})"));
            }
            else if (IsNegatedNumericLiteral(expr))
            {
                // No ACE record decides bare negative numeric literals (-5, 1 Or -5, Not -5); refuse by name rather than
                // evaluating -5 as truthy inside a logical clause.
                isBareLiteral = true;
                state.HasUnrecordedForm = true;
            }
            return expr;
        }

        private static bool IsNegatedNumericLiteral(SyntaxNode node) =>
            node is { Kind: SyntaxKind.Unary, Operation: ScalarOperation.Negate, Left: { } inner }
            && (inner is { Kind: SyntaxKind.Literal, Literal: LiteralKind.Number } || IsNegatedNumericLiteral(inner));

        private bool IsTighterThanComparison() =>
            IsSymbol("&") || IsSymbol("+") || IsSymbol("-") || IsKeyword("Mod")
            || IsSymbol("\\") || IsSymbol("*") || IsSymbol("/") || IsSymbol("^");

        private bool IsImpliedComparisonStart()
        {
            Token t = Peek();
            if (t.Kind == TokenKind.Symbol && t.Text is "=" or "<>" or "<" or ">" or "<=" or ">=")
            {
                return true;
            }
            if (t.Kind == TokenKind.Name && !t.Bracketed && t.Text.Equals("ALike", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return IsKeyword("Is") || IsKeyword("Like") || IsKeyword("In") || IsKeyword("Between");
        }

        private bool IsComparisonStart() => IsImpliedComparisonStart() || IsKeyword("Not");

        private SyntaxNode Imp() => LeftAssociative(Eqv, ("Imp", ScalarOperation.Imp));

        private SyntaxNode Eqv() => LeftAssociative(Xor, ("Eqv", ScalarOperation.Eqv));

        private SyntaxNode Xor() => LeftAssociative(Or, ("Xor", ScalarOperation.Xor));

        private SyntaxNode Or() => LeftAssociative(And, ("Or", ScalarOperation.Or));

        private SyntaxNode And() => LeftAssociative(Not, ("And", ScalarOperation.And));

        private SyntaxNode LeftAssociative(Func<SyntaxNode> operand, (string Word, ScalarOperation Operation) op)
        {
            SyntaxNode left = operand();
            while (IsKeyword(op.Word))
            {
                Token t = Next();
                SyntaxNode right = operand();
                left = new SyntaxNode { Kind = SyntaxKind.Binary, Operation = op.Operation, Left = left, Right = right, Offset = t.Start };
            }
            return left;
        }

        private SyntaxNode Not()
        {
            if (IsKeyword("Not"))
            {
                Token t = Next();
                Guard();
                SyntaxNode operand = Not();
                _depth--;
                return new SyntaxNode { Kind = SyntaxKind.Unary, Operation = ScalarOperation.Not, Left = operand, Offset = t.Start };
            }
            return Comparison();
        }

        private void Guard()
        {
            if (++_depth > MaxDepth)
            {
                throw new SyntaxError(ExpressionMessages.MissingOperator);
            }
        }

        private SyntaxNode Comparison() => ComparisonSuffix(Concatenation());

        private SyntaxNode ComparisonSuffix(SyntaxNode left)
        {
            while (true)
            {
                Token t = Peek();
                if (t.Kind == TokenKind.Name && !t.Bracketed && t.Text.Equals("ALike", StringComparison.OrdinalIgnoreCase))
                {
                    // r-expr-1/pat-01-wildcard-modes (#11, #39), pat-02-bracket-classes (#49..#85),
                    // pat-04-05-structural-diagnostics (#25, #29), pat-10-13-character-boundaries (#13, #21):
                    // ALIKE always evaluates with ANSI-92 wildcards ('%', '_') regardless of DAO/ADO default mode.
                    Next();
                    left = new SyntaxNode { Kind = SyntaxKind.Like, Left = left, Right = Concatenation(), Negated = false, Alike = true, Offset = t.Start };
                    continue;
                }
                if (t.Kind == TokenKind.Symbol && t.Text is "=" or "<>" or "<" or ">" or "<=" or ">=")
                {
                    Next();
                    ScalarOperation op = t.Text switch
                    {
                        "=" => ScalarOperation.Equal,
                        "<>" => ScalarOperation.NotEqual,
                        "<" => ScalarOperation.Less,
                        ">" => ScalarOperation.Greater,
                        "<=" => ScalarOperation.LessOrEqual,
                        _ => ScalarOperation.GreaterOrEqual,
                    };
                    Token q = Peek();
                    if (q.Kind == TokenKind.Name
                        && !q.Bracketed
                        && (q.Text.Equals("ANY", StringComparison.OrdinalIgnoreCase)
                            || q.Text.Equals("SOME", StringComparison.OrdinalIgnoreCase)
                            || q.Text.Equals("ALL", StringComparison.OrdinalIgnoreCase)))
                    {
                        int afterQ = SkipSpace(q.Start + q.Length);
                        if (afterQ < source.Length && source[afterQ] == '(')
                        {
                            Next(); // ANY / SOME / ALL
                            Next(); // (
                            Token innerFirst = Peek();
                            if (innerFirst.Kind == TokenKind.Name && !innerFirst.Bracketed && innerFirst.Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                            {
                                object sub = ParseSubqueryAt(Position, q.Text);
                                CloseParenthesis(out int closeOffset);
                                left = new SyntaxNode
                                {
                                    Kind = SyntaxKind.QuantifiedComparison,
                                    Operation = op,
                                    Left = left,
                                    QuantifierAll = q.Text.Equals("ALL", StringComparison.OrdinalIgnoreCase),
                                    Subquery = sub,
                                    Offset = t.Start,
                                    CloseOffset = closeOffset,
                                };
                                continue;
                            }
                            if (innerFirst.Kind == TokenKind.Symbol && innerFirst.Text == ")")
                            {
                                throw new NotModelledSyntax("NotModelled.QuantifiedOperand", $"empty {q.Text}() operand (not recorded)");
                            }
                            // r-sql-13b/sub-quantified-operators call 185: a = ANY (1, 2) fails 3075 "Syntax error (comma)".
                            _ = Expression();
                            CloseParenthesis();
                            throw new NotModelledSyntax("NotModelled.QuantifiedOperand", $"non-subquery single-item {q.Text}(...) operand (not recorded)");
                        }
                    }
                    left = new SyntaxNode { Kind = SyntaxKind.Binary, Operation = op, Left = left, Right = Concatenation(), Offset = t.Start };
                    continue;
                }
                if (IsKeyword("Is"))
                {
                    Next();
                    bool negated = false;
                    if (IsKeyword("Not"))
                    {
                        Next();
                        negated = true;
                    }
                    if (!IsKeyword("Null"))
                    {
                        throw new SyntaxError(ExpressionMessages.MissingOperator);
                    }
                    Next();
                    left = new SyntaxNode { Kind = SyntaxKind.IsNull, Left = left, Negated = negated, Offset = t.Start };
                    continue;
                }
                if (IsKeyword("Not"))
                {
                    // x Not Like / Not In / Not Between: the Not belongs to the predicate.
                    Next();
                    left = ParsePredicateAfterNot(left, t.Start);
                    continue;
                }
                if (IsKeyword("Like"))
                {
                    Next();
                    left = new SyntaxNode { Kind = SyntaxKind.Like, Left = left, Right = Concatenation(), Negated = false, Offset = t.Start };
                    continue;
                }
                if (IsKeyword("In"))
                {
                    Next();
                    left = ParseIn(left, negated: false, t.Start);
                    continue;
                }
                if (IsKeyword("Between"))
                {
                    Next();
                    SyntaxNode low = Concatenation();
                    if (!IsKeyword("And"))
                    {
                        throw new SyntaxError(ExpressionMessages.MissingOperator);
                    }
                    Next();
                    SyntaxNode high = Concatenation();
                    left = new SyntaxNode { Kind = SyntaxKind.Between, Left = left, Items = [low, high], Negated = false, Offset = t.Start };
                    continue;
                }
                return left;
            }
        }

        private SyntaxNode ParsePredicateAfterNot(SyntaxNode left, int offset)
        {
            if (IsKeyword("Like"))
            {
                Next();
                return new SyntaxNode { Kind = SyntaxKind.Like, Left = left, Right = Concatenation(), Negated = true, Offset = offset };
            }
            Token afterNot = Peek();
            if (afterNot.Kind == TokenKind.Name && !afterNot.Bracketed && afterNot.Text.Equals("ALike", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotModelledSyntax("NotModelled.NotAlike", "NOT ALIKE is not recorded");
            }
            if (IsKeyword("In"))
            {
                Next();
                return ParseIn(left, negated: true, offset);
            }
            if (IsKeyword("Between"))
            {
                Next();
                SyntaxNode low = Concatenation();
                if (!IsKeyword("And"))
                {
                    throw new SyntaxError(ExpressionMessages.MissingOperator);
                }
                Next();
                SyntaxNode high = Concatenation();
                return new SyntaxNode { Kind = SyntaxKind.Between, Left = left, Items = [low, high], Negated = true, Offset = offset };
            }
            throw new SyntaxError(ExpressionMessages.MissingOperator);
        }

        private SyntaxNode ParseIn(SyntaxNode left, bool negated, int offset)
        {
            if (!IsSymbol("("))
            {
                // r-def-expr-sql/expr-nonjet-function-names call 196: POSITION('b' IN 'abc') -> 3075 "In operator without ()".
                throw new SyntaxError(ExpressionMessages.InOperatorWithoutParens, fullClauseExcerpt: true);
            }
            Token open = Next();
            Token first = Peek();
            if (first.Kind == TokenKind.Symbol && first.Text == ")")
            {
                // r-sql-13b/sub-in-list-null-forms call 35: a IN () fails 3075 "Syntax error (missing operator) in query expression 'a IN ('."
                throw new SyntaxError(ExpressionMessages.MissingOperator, open.Start + open.Length, exactExcerpt: true);
            }
            if (first.Kind == TokenKind.Name && !first.Bracketed && first.Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                object sub = ParseSubqueryAt(first.Start, "SELECT");
                CloseParenthesis(out int closeOffset);
                return new SyntaxNode { Kind = SyntaxKind.InSubquery, Left = left, Negated = negated, Subquery = sub, Offset = offset, CloseOffset = closeOffset };
            }
            var items = new List<SyntaxNode> { Expression() };
            while (IsSymbol(","))
            {
                Next();
                if (isFragment && items.Count == 1 && IsSymbol(")"))
                {
                    // r-def-expr-sql/expr-operator-spellings call 609: SELECT 1 In (1,) -> VT_I2 -1.
                    // Kept strictly scoped to single-item SQL IN lists; multi-item trailing commas and non-SQL routes stay refused.
                    break;
                }
                items.Add(Expression());
            }
            CloseParenthesis();
            return new SyntaxNode { Kind = SyntaxKind.In, Left = left, Items = items, Negated = negated, Offset = offset };
        }

        /// <summary>
        /// The closing parenthesis; at the end "Missing ), ], or Item", at a comma "Syntax error (comma)" (r-sql-13b/
        /// sub-in-list-null-forms: <c>(a, g) IN ((1, 'x'))</c>), else "missing operator".
        /// </summary>
        private void CloseParenthesis() => CloseParenthesis(out _);

        private void CloseParenthesis(out int closeOffset)
        {
            if (!IsSymbol(")"))
            {
                Token t = Peek();
                throw t.Kind == TokenKind.End ? new SyntaxError(ExpressionMessages.MissingParenthesis)
                    : t.Kind == TokenKind.Symbol && t.Text == "," ? new SyntaxError(ExpressionMessages.CommaSyntax)
                    : t.Kind == TokenKind.Symbol && t.Text == ";" ? new SyntaxError(ExpressionMessages.SyntaxError, exactExcerpt: true, fullClauseExcerpt: true)
                    // r-sql-13b/agg-distinct-forms #5..#55/#75/#115 (Sum(DISTINCT v), Count(ALL v), Count(DISTINCT g, h)),
                    // r-q25-nz-3141/alias-precedence-forms #35 (CAST(1 AS LONG)): quote the full clause expression.
                    : new SyntaxError(ExpressionMessages.MissingOperator, exactExcerpt: true, fullClauseExcerpt: true);
            }
            closeOffset = Next().Start;
        }

        private SyntaxNode Concatenation() => Binary(Additive, "&");

        private SyntaxNode Additive() => Binary(Modulo, "+", "-");

        private SyntaxNode Modulo()
        {
            SyntaxNode left = IntegerDivision();
            while (IsKeyword("Mod"))
            {
                Token t = Next();
                left = new SyntaxNode { Kind = SyntaxKind.Binary, Operation = ScalarOperation.Modulo, Left = left, Right = IntegerDivision(), Offset = t.Start };
            }
            return left;
        }

        private SyntaxNode IntegerDivision() => Binary(Multiplicative, "\\");

        private SyntaxNode Multiplicative() => Binary(Power, "*", "/");

        private SyntaxNode Binary(Func<SyntaxNode> operand, params ReadOnlySpan<string> symbols)
        {
            SyntaxNode left = operand();
            while (Peek() is { Kind: TokenKind.Symbol } t && symbols.Contains(t.Text))
            {
                Next();
                ScalarOperation op = t.Text switch
                {
                    "&" => ScalarOperation.Concatenate,
                    "+" => ScalarOperation.Add,
                    "-" => ScalarOperation.Subtract,
                    "\\" => ScalarOperation.IntegerDivide,
                    "*" => ScalarOperation.Multiply,
                    _ => ScalarOperation.Divide,
                };
                left = new SyntaxNode { Kind = SyntaxKind.Binary, Operation = op, Left = left, Right = operand(), Offset = t.Start };
            }
            return left;
        }

        /// <summary>
        /// ^ over unary operands: ACE binds unary minus tighter than ^, unlike VBA (qualified.md "R-EXPR-1 Branch B, EXPR-RUNTIME":
        /// <c>-2 ^ 2</c> is 4, r-expr-1b/op-precedence); <c>2 ^ -2</c> takes the minus on its right operand.
        /// </summary>
        private SyntaxNode Power()
        {
            SyntaxNode left = Negation();
            while (IsSymbol("^"))
            {
                Token t = Next();
                SyntaxNode right = Negation();
                left = new SyntaxNode { Kind = SyntaxKind.Binary, Operation = ScalarOperation.Power, Left = left, Right = right, Offset = t.Start };
            }
            return left;
        }

        /// <summary>Unary minus (and plus): <c>20 -- c</c> is 20 - (-c).</summary>
        private SyntaxNode Negation()
        {
            if (IsSymbol("-") || IsSymbol("+"))
            {
                Token t = Next();
                Guard();
                UnaryPrefixKind savedPrefix = _unaryPrefix;
                int savedPrefixEnd = _unaryPrefixEnd;
                _unaryPrefix = savedPrefix == UnaryPrefixKind.None && t.Text == "-"
                    ? UnaryPrefixKind.SingleMinus
                    : UnaryPrefixKind.OtherUnary;
                _unaryPrefixEnd = t.Start + t.Length;
                SyntaxNode operand;
                try
                {
                    operand = Negation();
                }
                finally
                {
                    _unaryPrefix = savedPrefix;
                    _unaryPrefixEnd = savedPrefixEnd;
                    _depth--;
                }
                return t.Text == "+" ? operand : new SyntaxNode { Kind = SyntaxKind.Unary, Operation = ScalarOperation.Negate, Left = operand, Offset = t.Start };
            }
            return Primary();
        }

        private unsafe SyntaxNode Primary()
        {
            int prevEnd = _lastTokenEnd;
            Token t = Next();
            switch (t.Kind)
            {
                case TokenKind.Number:
                    if (!ScalarLiterals.TryNumber(t.Text, out NativeVariant number))
                    {
                        // r-expr-1b/conv-range-edges (CDbl(1.8E308) -> 'CDbl(1.8E308'): exponent <= 308 overflows after last digit;
                        // r-expr-1b/cmp-cross-types calls 143, 147 (1E308 < 1E309 -> '1E308 < 1E30', -1E308 > -1E309 -> '-1E308 > -1E30'):
                        // exponent exceeding 308 stops at the overflowing exponent digit.
                        int? overflowSite = FindExponentOverflowSite(t.Text, t.Start);
                        throw new SyntaxError(ExpressionMessages.NumberSyntax, site: overflowSite, exactExcerpt: overflowSite.HasValue);
                    }
                    return new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Number, Value = number, Text = t.Text, Offset = t.Start };
                case TokenKind.MultiDotZero:
                    // evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb (753b8196ea.a1 calls 13..37)
                    // and evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix (4cbddc6477.a1 call 140):
                    // a 3-segment SQL numeric literal (0..11).(0..59).(0..59) evaluates as VT_I2 0 (Integer, Field.Type = 3).
                    return new SyntaxNode
                    {
                        Kind = SyntaxKind.Literal,
                        Literal = LiteralKind.Number,
                        Value = new NativeVariant { Vt = (ushort)CalcDb.Foundation.VarType.I2, Int64 = 0 },
                        Text = t.Text,
                        Offset = t.Start,
                    };
                case TokenKind.Bytes:
                    return new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Bytes, Bytes = t.Bytes, Text = t.Text, Offset = t.Start };
                case TokenKind.Text:
                case TokenKind.Guid:
                    {
                        string text = t.Text;
                        nint bstr = Bstrs.FromUnits(text.Length, text, static (span, s) => s.AsSpan().CopyTo(span));
                        Texts.Add(bstr);
                        return new SyntaxNode
                        {
                            Kind = SyntaxKind.Literal,
                            Literal = t.Kind == TokenKind.Guid ? LiteralKind.Guid : LiteralKind.Text,
                            Value = new NativeVariant { Vt = (ushort)CalcDb.Foundation.VarType.Bstr, Pointer = bstr },
                            Text = text,
                            DoubledDelimiter = t.Doubled,
                            Offset = t.Start,
                        };
                    }
                case TokenKind.Date:
                    if (!ScalarLiterals.TryDate(t.Text, out NativeVariant date))
                    {
                        // r-def-expr-sql/expr-literals-date-forms calls 7, 14, 21, 63, 119, 175, 182, 196, 203, 224, 231, 238, 245;
                        // r-def-expr-sql/expr-domain-per-row call 106[2].1[1].2 ('DT > ##' -> 'DT > #'):
                        // ACE quotes an invalid date literal up to (excluding) its closing '#'.
                        throw new SyntaxError(ExpressionMessages.DateSyntax, site: t.Start + t.Length - 1, exactExcerpt: true);
                    }
                    return new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Date, Value = date, Text = t.Text, Offset = t.Start };
                case TokenKind.Keyword when IsBooleanLiteral(t.Text, out bool boolValue):
                    return new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Boolean, Value = ScalarLiterals.Boolean(boolValue), Text = t.Text, Offset = t.Start };
                case TokenKind.Keyword when t.Text.Equals("Null", StringComparison.OrdinalIgnoreCase):
                    return new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Null, Value = ScalarLiterals.Null, Text = t.Text, Offset = t.Start };
                case TokenKind.Name:
                    if (t.IsParameterMarker)
                    {
                        if (IsSymbol("("))
                        {
                            // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (lx_at_call, lx_col_call, lx_q_call):
                            // @p(1), :p(1), ?(1) parse as calls and fail 3085 "Undefined function '<marker>' in expression." in SQL.
                            var markerCall = new SyntaxNode { Kind = SyntaxKind.Call, Text = t.Text, IsParameterMarker = true, Items = Arguments(out int markerClose), Offset = t.Start, CloseOffset = markerClose };
                            return markerCall;
                        }
                        return new SyntaxNode { Kind = SyntaxKind.Name, Text = t.Text, IsParameterMarker = true, Offset = t.Start };
                    }
                    if (isFragment && prevEnd > _start && !t.Bracketed && t.Text.Equals("AS", StringComparison.OrdinalIgnoreCase))
                    {
                        // r-def-expr-sql/expr-literals-numeric-suffix-radix calls 28, 63 (1& AS v, 1.5& AS v):
                        // unbracketed AS after a dangling binary operator ends the expression before AS -> '1&' / '1.5&'.
                        throw new SyntaxError(ExpressionMessages.MissingOperator, site: prevEnd, exactExcerpt: true);
                    }
                    if (!t.Bracketed && t.Text.Equals("EXISTS", StringComparison.OrdinalIgnoreCase) && IsSymbol("(") && parseSubquery is not null)
                    {
                        Next(); // (
                        object sub = ParseSubqueryAt(Position, t.Text);
                        CloseParenthesis(out int closeOffset);
                        return new SyntaxNode { Kind = SyntaxKind.Exists, Subquery = sub, Offset = t.Start, CloseOffset = closeOffset };
                    }
                    if (!t.Bracketed && (t.Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
                        || (IsSymbol("(") && (t.Text.Equals("EXISTS", StringComparison.OrdinalIgnoreCase) || t.Text.Equals("ANY", StringComparison.OrdinalIgnoreCase)
                            || t.Text.Equals("ALL", StringComparison.OrdinalIgnoreCase) || t.Text.Equals("SOME", StringComparison.OrdinalIgnoreCase)))))
                    {
                        throw new NotModelledSyntax("NotModelled.Subquery", $"a subquery ({t.Text}): R-SQL-1 SQL-SUB, W-06/relational-spill");
                    }
                    if (!t.Bracketed && t.Text.Equals("EXISTS", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new NotModelledSyntax("NotModelled.Subquery", "EXISTS: R-SQL-1 SQL-SUB, W-06/relational-spill");
                    }
                    if (IsSymbol("("))
                    {
                        string? rawCallText = t.Bracketed || t.Text.Contains('.') ? source[t.Start..(t.Start + t.Length)] : null;
                        var call = new SyntaxNode { Kind = SyntaxKind.Call, Text = t.Text, RawText = rawCallText, Bracketed = t.Bracketed, Items = Arguments(out int closeOffset), Offset = t.Start, CloseOffset = closeOffset };
                        if (IsSymbol("("))
                        {
                            // r-expr-1b/route-mdb-battery #131, route-ado-and-dao-battery #129/#273: Split('a b', ' ')(1).
                            // Consume the second argument list so ParseFragment's end spans the full expression.
                            _ = Arguments(out _);
                            throw new SyntaxError(ExpressionMessages.InvalidQualifier);
                        }
                        return call;
                    }
                    string? rawNameText = t.Bracketed || t.Text.Contains('.') || t.Text.Contains('!')
                        ? source[t.Start..(t.Start + t.Length)]
                        : null;
                    return new SyntaxNode { Kind = SyntaxKind.Name, Text = t.Text, RawText = rawNameText, Bracketed = t.Bracketed, Offset = t.Start };
                case TokenKind.Symbol when t.Text == "(":
                    {
                        Token innerFirst = Peek();
                        if (innerFirst.Kind == TokenKind.Name && !innerFirst.Bracketed && innerFirst.Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                        {
                            object sub = ParseSubqueryAt(innerFirst.Start, "SELECT");
                            CloseParenthesis(out int closeOffset);
                            return new SyntaxNode { Kind = SyntaxKind.Subquery, Subquery = sub, Offset = t.Start, CloseOffset = closeOffset };
                        }
                        SyntaxNode inner = Expression();
                        CloseParenthesis();
                        return inner;
                    }
                case TokenKind.Symbol when t.Text == ";":
                    throw new SyntaxError(ExpressionMessages.SyntaxError);
                case TokenKind.Symbol when t.Text == ")":
                    // r-sql-13b/agg-distinct-forms #65 (Count(DISTINCT *)), r-q25-nz-3141/alias-precedence-forms #5/#14/#17/#26 ((1 + )).
                    throw new SyntaxError(ExpressionMessages.ExtraParenthesis, exactExcerpt: true, fullClauseExcerpt: true);
                case TokenKind.Symbol when t.Text is "&" or "=" or "<" or ">" or "<=" or ">=" or "<>" or "/" or "*":
                    // r-wire/expr-literal-tags calls 279, 286, 290, 297, 301, 308 (&H...),
                    // r-def-expr-sql/expr-operator-spellings calls 21, 28, 35, 42, 56, 63, 105, 259, 280
                    // (1 ^= 2, 1 >< 2, 1 =< 2, 1 => 2, 1 == 1, 1 <=> 1, 1 && 1, 5 // 3, 5 ** 2), and
                    // r-def-expr-sql/expr-literals-numeric-suffix-radix calls 238, 245, 252, 259, 266, 273, 280 (&HFF#, &H, &HG, &O..., &B...):
                    // recorded unexpected operator symbols in primary position quote the full clause expression.
                    // Unrecorded primary symbols (e.g. ',', '!', '.', '\', '^') fall through without claiming FullClauseExcerpt.
                    throw new SyntaxError(ExpressionMessages.MissingOperator, fullClauseExcerpt: true);
                default:
                    throw new SyntaxError(ExpressionMessages.MissingOperator);
            }
        }

        /// <summary>A call's arguments: <c>()</c>, <c>(*)</c> (SQL Count; the binder admits it only there) or a list.</summary>
        private List<SyntaxNode> Arguments(out int closeOffset)
        {
            Next(); // (
            if (IsSymbol(")"))
            {
                closeOffset = Next().Start;
                return [];
            }
            if (IsSymbol("*"))
            {
                Token star = Next();
                CloseParenthesis(out closeOffset);
                return [new SyntaxNode { Kind = SyntaxKind.Star, Offset = star.Start }];
            }
            var items = new List<SyntaxNode> { Expression() };
            while (IsSymbol(","))
            {
                Next();
                items.Add(Expression());
            }
            CloseParenthesis(out closeOffset);
            return items;
        }

        // ---- Lexer ----

        private Token Lex()
        {
            while (_position < source.Length && char.IsWhiteSpace(source[_position]))
            {
                _position++;
            }
            int start = _position;
            if (_position >= source.Length)
            {
                return new Token(TokenKind.End, start, 0, "");
            }
            char c = source[_position];
            if (char.IsAsciiDigit(c) || (c == '.' && _position + 1 < source.Length && char.IsAsciiDigit(source[_position + 1])))
            {
                return LexNumber(start);
            }
            if (c is '\'' or '"')
            {
                return LexText(start, c);
            }
            if (c == '#')
            {
                int close = source.IndexOf('#', start + 1);
                if (close < 0)
                {
                    throw new SyntaxError(ExpressionMessages.DateSyntax);
                }
                int comma = source.IndexOf(',', start + 1, close - (start + 1));
                if (comma >= 0 && !ContainsClauseKeyword(start + 1, comma))
                {
                    // r-def-expr-sql/expr-literals-date-forms call 105: SELECT #March 5, 2024# ->
                    // 3075 "Syntax error in date in query expression '#March 5'."
                    // Only applies to closed #...# spans whose prefix before ',' contains no SQL clause keyword.
                    throw new SyntaxError(ExpressionMessages.DateSyntax, site: comma, exactExcerpt: true);
                }
                _position = close + 1;
                return new Token(TokenKind.Date, start, _position - start, source[(start + 1)..close]);
            }
            if (c == '%')
            {
                // r-def-expr-sql/expr-literals-numeric-suffix-radix calls 35, 70 (1%, 1.5%);
                // r-def-expr-sql/expr-operator-spellings call 252 (5 % 3):
                // '%' outside strings/brackets fails 3075 "Syntax error in query expression '<expr>'."
                throw new SyntaxError(ExpressionMessages.SyntaxError, fullClauseExcerpt: true);
            }
            if (c is '[' or '`' || IsNameStart(c))
            {
                return LexName(start);
            }
            if (c == '|' && _position + 1 < source.Length && source[_position + 1] == '|')
            {
                // r-def-expr-sql/expr-nonjet-function-names call 210: 'a' || 'b' -> 3075 "Invalid use of vertical bars".
                throw new SyntaxError(ExpressionMessages.InvalidVerticalBars, fullClauseExcerpt: true);
            }
            if (c == '@' && ((isFragment && _position + 1 < source.Length && source[_position + 1] == '@') || IsRecordedDoubleAtGlobal(start)))
            {
                // r-def-expr-sql/expr-nonjet-function-names calls 553..574 (@@ROWCOUNT/@@VERSION/@@ERROR/@@SPID) &
                // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (lx_at2_foo: SELECT @@FOO FROM One):
                // double-at globals in SQL fail 3075 "Syntax error (missing operator)".
                throw new SyntaxError(ExpressionMessages.MissingOperator, fullClauseExcerpt: true);
            }
            if (isFragment && c == '$')
            {
                // r-def-expr-sql/sql-foreign-identifier-quoting call 56: SELECT $ID FROM Dm -> 3075 "Syntax error in query expression '$ID'."
                throw new SyntaxError(ExpressionMessages.SyntaxError, fullClauseExcerpt: true);
            }
            if (allowForeignParameterMarkers && c == '?')
            {
                if (_position + 1 < source.Length && IsNamePart(source[_position + 1]))
                {
                    // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (lx_qabc: SELECT ?abc FROM One):
                    // '?' followed by identifier characters fails 3075 "Syntax error (missing operator)".
                    throw new SyntaxError(ExpressionMessages.MissingOperator, fullClauseExcerpt: true);
                }
                // r-def-expr-sql/sql-foreign-identifier-quoting calls 63, 70 & r-q129 (qd_sel_q, qd_w_q, cc_q):
                // '?' lexes as a parameter marker name.
                _position++;
                return new Token(TokenKind.Name, start, 1, "?", IsParameterMarker: true);
            }
            if ((allowForeignParameterMarkers || allowAtColonNames) && c is '@' or ':'
                && (start == 0 || !char.IsAsciiDigit(source[start - 1])))
            {
                if (_position + 1 < source.Length && IsNameStart(source[_position + 1]))
                {
                    // r-def-expr-sql/sql-foreign-identifier-quoting calls 42, 49, 77, 84 &
                    // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (sq_2at*, qd_*_at/col, FindFirst CLng=@p/:p, cc_at/col):
                    // @name and :name lex as parameter marker names.
                    _position += 2;
                    while (_position < source.Length && IsNamePart(source[_position]))
                    {
                        _position++;
                    }
                    return new Token(TokenKind.Name, start, _position - start, source[start.._position], IsParameterMarker: true);
                }
                if (allowForeignParameterMarkers && !(c == '@' && _position + 1 < source.Length && source[_position + 1] == '@'))
                {
                    // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (lx_bare_at, lx_bare_col):
                    // SELECT @ FROM One and SELECT : FROM One fail 3061 ("Too few parameters. Expected 1.").
                    _position++;
                    return new Token(TokenKind.Name, start, 1, c.ToString(), IsParameterMarker: true);
                }
            }
            if (c is '?' or '@' or ':')
            {
                throw new NotModelledSyntax("NotModelled.ParameterMarker", $"'{c}' in an expression (r-def-expr-sql/sql-foreign-identifier-quoting)");
            }
            if (c == '{' && TryLexGuid(start, out Token guidToken))
            {
                return guidToken;
            }
            if (c is '<' or '>')
            {
                _position++;
                if (_position < source.Length && (source[_position] == '=' || (c == '<' && source[_position] == '>')))
                {
                    _position++;
                }
                return new Token(TokenKind.Symbol, start, _position - start, source[start.._position]);
            }
            _position++;
            return new Token(TokenKind.Symbol, start, 1, c.ToString());
        }

        private bool TryLexGuid(int start, out Token token)
        {
            int p = start + 1;
            while (p < source.Length && char.IsWhiteSpace(source[p]))
            {
                p++;
            }
            if (p + 4 > source.Length || !source.AsSpan(p, 4).Equals("guid", StringComparison.OrdinalIgnoreCase))
            {
                token = default;
                return false;
            }
            p += 4;
            if (p < source.Length && (IsNameStart(source[p]) || char.IsAsciiDigit(source[p])))
            {
                token = default;
                return false;
            }
            while (p < source.Length && char.IsWhiteSpace(source[p]))
            {
                p++;
            }
            if (p >= source.Length || source[p] != '{')
            {
                throw new SyntaxError(ExpressionMessages.SyntaxError);
            }
            int closeInner = source.IndexOf('}', p + 1);
            if (closeInner < 0)
            {
                throw new SyntaxError(ExpressionMessages.SyntaxError);
            }
            ReadOnlySpan<char> inner = source.AsSpan(p, closeInner - p + 1);
            p = closeInner + 1;
            while (p < source.Length && char.IsWhiteSpace(source[p]))
            {
                p++;
            }
            if (p >= source.Length || source[p] != '}')
            {
                throw new SyntaxError(ExpressionMessages.SyntaxError);
            }
            p++;
            if (!Guid.TryParseExact(inner, "B", out Guid parsed))
            {
                throw new SyntaxError(ExpressionMessages.SyntaxError);
            }
            _position = p;
            string canonical = "{guid " + parsed.ToString("B").ToUpperInvariant() + "}";
            token = new Token(TokenKind.Guid, start, p - start, canonical);
            return true;
        }

        private Token LexNumber(int start)
        {
            if (source[start] == '0' && _position + 1 < source.Length && source[_position + 1] is 'x' or 'X')
            {
                _position += 2;
                int hexStart = _position;
                while (_position < source.Length && char.IsAsciiHexDigit(source[_position]))
                {
                    _position++;
                }
                int hexLen = _position - hexStart;
                if (hexLen == 0)
                {
                    // evidence/r-fix-wire-ado/create-sql-extra #16, #36: bare '0x' fails 3075 "Syntax error in query expression '0x'."
                    throw new SyntaxError(ExpressionMessages.SyntaxError, site: _position);
                }
                if ((hexLen & 1) != 0)
                {
                    throw new NotModelledSyntax("NotModelled.HexLiteralOddLength", $"odd-length hex literal '{source[start.._position]}'");
                }
                byte[] bytes = Convert.FromHexString(source.AsSpan(hexStart, hexLen));
                return new Token(TokenKind.Bytes, start, _position - start, source[start.._position], Bytes: bytes);
            }
            int seg1Start = _position;
            while (_position < source.Length && char.IsAsciiDigit(source[_position]))
            {
                _position++;
            }
            int seg1End = _position;
            bool sawDot = false;
            int seg2Start = -1;
            int seg2End = -1;
            if (_position < source.Length && source[_position] == '.')
            {
                sawDot = true;
                _position++;
                seg2Start = _position;
                while (_position < source.Length && char.IsAsciiDigit(source[_position]))
                {
                    _position++;
                }
                seg2End = _position;
            }
            if (sawDot && _position < source.Length && source[_position] == '.')
            {
                if (!isFragment)
                {
                    // Multi-dot numeric literals are probed only in SQL queries
                    // (evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb);
                    // keep non-SQL contexts (Find, ValidationRule, DefaultValue, CalculatedColumn) refused by name.
                    throw new NotModelledSyntax(
                        "NotModelled.MultiDotNumericLiteral",
                        $"multi-dot numeric literal starting at '{source[start..Math.Min(source.Length, _position + 1)]}' is not modelled outside SQL queries (r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb)");
                }
                return LexSqlMultiDotNumber(start, seg1Start, seg1End, seg2Start, seg2End, secondDot: _position);
            }
            if (_position < source.Length && source[_position] is 'e' or 'E')
            {
                int p = _position + 1;
                bool hasSign = false;
                if (p < source.Length && source[p] is '+' or '-')
                {
                    hasSign = true;
                    p++;
                }
                if (p < source.Length && char.IsAsciiDigit(source[p]))
                {
                    while (p < source.Length && char.IsAsciiDigit(source[p]))
                    {
                        p++;
                    }
                    _position = p;
                }
                else if (hasSign)
                {
                    // r-def-expr-sql/expr-literals-numeric-suffix-radix call 133: 1E+ -> "Syntax error in number in query expression '1E'."
                    throw new SyntaxError(ExpressionMessages.NumberSyntax, site: _position + 1, exactExcerpt: true);
                }
                else if (p >= source.Length || !IsNamePart(source[p]))
                {
                    // r-def-expr-sql/expr-literals-numeric-suffix-radix call 126: 1E -> "Syntax error in number in query expression '1'."
                    throw new SyntaxError(ExpressionMessages.NumberSyntax, site: _position, exactExcerpt: true);
                }
            }
            if (_position < source.Length)
            {
                char trailing = source[_position];
                if (trailing == '#' && (_position + 1 >= source.Length || !char.IsLetterOrDigit(source[_position + 1])))
                {
                    // r-def-expr-sql/expr-literals-numeric-suffix-radix calls 7, 56: 1#, 1.5# ->
                    // 3075 "Syntax error in date in query expression '1#'." / "'1.5#'."
                    throw new SyntaxError(ExpressionMessages.DateSyntax, site: _position + 1, exactExcerpt: true);
                }
                if (isFragment && trailing is '@' or ':')
                {
                    // r-def-expr-sql/expr-literals-numeric-suffix-radix calls 21, 42 (1@, 1.5@) &
                    // evidence/r-q129-expr-funcs/param-markers-contexts-{accdb,mdb} (lx_1atp, lx_1colp: 1@p, 1:p):
                    // 3075 "Syntax error (missing operator) in query expression '...'."
                    // Scoped to SQL fragments so non-SQL Parse("1@") routes preserve NotModelled.ParameterMarker.
                    throw new SyntaxError(ExpressionMessages.MissingOperator, fullClauseExcerpt: true);
                }
                if (trailing == '_')
                {
                    // r-def-expr-sql/expr-literals-numeric-suffix-radix call 147: 1_000 ->
                    // 3075 "Syntax error in query expression '1_000'."
                    throw new SyntaxError(ExpressionMessages.SyntaxError, fullClauseExcerpt: true);
                }
            }
            return new Token(TokenKind.Number, start, _position - start, source[start.._position]);
        }

        private Token LexSqlMultiDotNumber(int start, int seg1Start, int seg1End, int seg2Start, int seg2End, int secondDot)
        {
            // evidence/r-q86-ready-gate/multi-dot-numeric-and-float-decimal-compare-accdb (753b8196ea.a1 calls 13..49)
            // and evidence/r-def-expr-sql/expr-literals-numeric-suffix-radix (4cbddc6477.a1 call 140):
            // 3-segment ASCII-digit literals (0..11).(0..59).(0..59) (leading zeros allowed, no direct unary prefix)
            // evaluate as VT_I2 0; single adjacent '-1.2.3' (call 44) and other recorded malformed/out-of-range forms
            // fail 3075 "Syntax error in number" at the recorded site. Unprobed unary prefix forms (+1.2.3, - 1.2.3,
            // --1.2.3, +-1.2.3, -+1.2.3) and trailing identifier/suffix characters stay refused by name.
            bool hasSingleAdjacentUnaryMinus = _unaryPrefix == UnaryPrefixKind.SingleMinus && _unaryPrefixEnd == start;
            if (_unaryPrefix != UnaryPrefixKind.None && !hasSingleAdjacentUnaryMinus)
            {
                throw new NotModelledSyntax(
                    "NotModelled.MultiDotNumericLiteral",
                    $"unary-prefixed multi-dot numeric literal starting at '{source[start..Math.Min(source.Length, secondDot + 1)]}' is not modelled");
            }
            if (hasSingleAdjacentUnaryMinus
                || !TryParseBoundedSegment(source.AsSpan(seg1Start, seg1End - seg1Start), max: 11)
                || !TryParseBoundedSegment(source.AsSpan(seg2Start, seg2End - seg2Start), max: 59))
            {
                // Calls 41 (12.0.0 -> '12.0.'), 42 (11.60.0 -> '11.60.'), 44 (-1.2.3 -> '-1.2.'),
                // 47 (1..2 -> '1..'), 49 (.1.2 -> '.1.').
                throw new SyntaxError(ExpressionMessages.NumberSyntax, site: secondDot + 1, exactExcerpt: true);
            }

            int p = secondDot + 1;
            if (p >= source.Length || !char.IsAsciiDigit(source[p]))
            {
                // Call 48 (1.2. -> '1.2'): trailing second '.' with no following digits stops before the second '.'.
                throw new SyntaxError(ExpressionMessages.NumberSyntax, site: secondDot, exactExcerpt: true);
            }

            int seg3 = 0;
            while (p < source.Length && char.IsAsciiDigit(source[p]))
            {
                int next = (seg3 * 10) + (source[p] - '0');
                if (next > 59)
                {
                    // Call 43 (11.59.60 -> '11.59.6'): stops before the digit that overflows 59.
                    throw new SyntaxError(ExpressionMessages.NumberSyntax, site: p, exactExcerpt: true);
                }
                seg3 = next;
                p++;
            }

            if (p < source.Length && (source[p] == '.' || source[p] is 'e' or 'E'))
            {
                // Calls 45 (1.2.3E1 -> '1.2.3E'), 46 (1.2.3.4 -> '1.2.3.').
                throw new SyntaxError(ExpressionMessages.NumberSyntax, site: p + 1, exactExcerpt: true);
            }

            if (p < source.Length && (source[p] is '#' or '@' or '_' || IsNamePart(source[p])))
            {
                throw new NotModelledSyntax(
                    "NotModelled.MultiDotNumericLiteral",
                    $"multi-dot numeric literal with trailing '{source[p]}' at '{source[start..Math.Min(source.Length, p + 1)]}' is not modelled");
            }

            _position = p;
            return new Token(TokenKind.MultiDotZero, start, _position - start, source[start.._position]);
        }

        private static bool TryParseBoundedSegment(ReadOnlySpan<char> digits, int max)
        {
            if (digits.IsEmpty)
            {
                return false;
            }
            int value = 0;
            foreach (char ch in digits)
            {
                value = (value * 10) + (ch - '0');
                if (value > max)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>A string in either quote, the delimiter doubled inside; unterminated is "Syntax error in string".</summary>
        private Token LexText(int start, char quote)
        {
            var text = new System.Text.StringBuilder();
            bool doubled = false;
            int p = start + 1;
            while (true)
            {
                if (p >= source.Length)
                {
                    // r-expr-1/bind-names-and-literals call 49 ('A\0B' -> ''A') and
                    // r-err-1b/sql-unterminated-string calls 7, 15 (Code = 'abc -> 'Code = 'abc'):
                    // ACE quotes through the end of the unterminated string.
                    throw new SyntaxError(ExpressionMessages.StringSyntax, site: p, exactExcerpt: true);
                }
                char ch = source[p];
                if (ch == quote)
                {
                    if (p + 1 < source.Length && source[p + 1] == quote)
                    {
                        text.Append(quote);
                        doubled = true;
                        p += 2;
                        continue;
                    }
                    _position = p + 1;
                    return new Token(TokenKind.Text, start, _position - start, text.ToString(), doubled);
                }
                text.Append(ch);
                p++;
            }
        }

        private static int? FindExponentOverflowSite(string text, int tokenStart)
        {
            int eIdx = text.IndexOfAny(['e', 'E']);
            if (eIdx < 0)
            {
                return null;
            }
            int i = eIdx + 1;
            if (i < text.Length && text[i] is '+' or '-')
            {
                i++;
            }
            int exp = 0;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                exp = (exp * 10) + (text[i] - '0');
                if (exp > 308)
                {
                    return tokenStart + i;
                }
                i++;
            }
            return null;
        }

        private bool IsRecordedDoubleAtGlobal(int start)
        {
            if (start + 2 >= source.Length || source[start] != '@' || source[start + 1] != '@')
            {
                return false;
            }
            int end = start + 2;
            while (end < source.Length && IsNamePart(source[end]))
            {
                end++;
            }
            ReadOnlySpan<char> ident = source.AsSpan(start + 2, end - (start + 2));
            return ident.Equals("ROWCOUNT", StringComparison.OrdinalIgnoreCase)
                || ident.Equals("VERSION", StringComparison.OrdinalIgnoreCase)
                || ident.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
                || ident.Equals("SPID", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsNameStart(char c) =>
            char.IsLetter(c) || c == '_' || (c > 0x7F && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.CurrencySymbol);

        private static bool IsNamePart(char c) =>
            char.IsLetterOrDigit(c) || c == '_' || (c > 0x7F && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.CurrencySymbol);

        /// <summary>
        /// A name: letters, digits and _, or a quoted name in brackets or backticks (qualified.md R-SQL-1 SQL-B, corrected:
        /// backticks quote names as brackets do, r-q3-sql/backtick-names); parts joined by '.' form one qualified name.
        /// </summary>
        private Token LexName(int start)
        {
            var name = new System.Text.StringBuilder();
            bool bracketed = false;
            while (true)
            {
                if (_position < source.Length && source[_position] is '[' or '`')
                {
                    int close = source.IndexOf(source[_position] == '[' ? ']' : '`', _position + 1);
                    if (close < 0)
                    {
                        throw new SyntaxError(ExpressionMessages.MissingParenthesis);
                    }
                    name.Append(source, _position + 1, close - _position - 1);
                    _position = close + 1;
                    bracketed = true;
                }
                else
                {
                    int s = _position;
                    while (_position < source.Length && IsNamePart(source[_position]))
                    {
                        _position++;
                    }
                    if (_position == s)
                    {
                        throw new SyntaxError(ExpressionMessages.MissingOperator);
                    }
                    if (_position < source.Length && source[_position] == '$')
                    {
                        _position++; // VBA's string form of a function name (Left$, Mid$, ChrW$)
                    }
                    name.Append(source, s, _position - s);
                }
                if (_position + 1 < source.Length && source[_position] is '.' or '!' && (source[_position + 1] is '[' or '`' || IsNameStart(source[_position + 1])))
                {
                    // T.F, and the bang form Forms!F!x, which a query takes as one name (r-expr-1b/sandbox-access-hosted-names: 3061).
                    name.Append(source[_position]);
                    _position++;
                    bracketed = false;
                    continue;
                }
                break;
            }
            string text = name.ToString();
            TokenKind kind = !bracketed && !text.Contains('.') && Keywords.Contains(text) ? TokenKind.Keyword : TokenKind.Name;
            return new Token(kind, start, _position - start, text, Bracketed: bracketed);
        }

        private bool ContainsClauseKeyword(int from, int to)
        {
            int p = from;
            while (p < to)
            {
                if (char.IsLetter(source[p]) && (p == from || (!IsNamePart(source[p - 1]) && source[p - 1] is not ('.' or '!'))))
                {
                    int wEnd = p;
                    while (wEnd < to && IsNamePart(source[wEnd]))
                    {
                        wEnd++;
                    }
                    ReadOnlySpan<char> word = source.AsSpan(p, wEnd - p);
                    if (word.Equals("AS", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("FROM", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("WHERE", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("GROUP", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("HAVING", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("ORDER", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("UNION", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("INTO", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("WITH", StringComparison.OrdinalIgnoreCase)
                        || word.Equals("PIVOT", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    p = wEnd;
                    continue;
                }
                p++;
            }
            return false;
        }
    }
}