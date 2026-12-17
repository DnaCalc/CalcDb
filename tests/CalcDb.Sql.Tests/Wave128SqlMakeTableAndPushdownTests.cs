using CalcDb.Catalog;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Sql.LinkedSource;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 128 Track 2 SQL regression tests covering:
/// <list type="bullet">
///   <item><c>BUG-CRB-009</c> item 3 (<c>R-SQL-2</c>, <c>SQL-ACT-MAKE</c>, <c>r-q52-ddl-make-domain/maketable-*</c>):
///     <see cref="ActionExecutor"/> pre-converts materialized <c>SELECT ... INTO</c> rows before calling
///     <see cref="SchemaWriter.CreateTable"/> so <c>NotModelled</c> refusals and row conversion errors never leave
///     an empty orphan table committed on disk, and <c>FormatMakeTableSchemaError</c> formats ACE <c>3380</c> cleanly.</item>
///   <item><c>BUG-CRB-016</c> items 1–2 (<c>II-14 §17</c>, <c>F-170(a)/(b)</c>, <c>T-PLAT-32</c>):
///     <see cref="PushdownEquivalenceChecker"/> detects text-producing operands (<c>&amp;</c>, <c>Chr</c>/<c>ChrW</c>/
///     <c>Str</c>/<c>Format</c>/<c>Space</c>/<c>String</c>/<c>Trim</c>/<c>LTrim</c>/<c>RTrim</c> and <c>$</c>-suffixed
///     variants, plus <see cref="BoundExpression"/> text fields and positional <c>ORDER BY</c>), checks all operands
///     and <c>SupportedComparisons</c> on <c>IN</c>/<c>BETWEEN</c>, and treats domain-checked built-ins and checked
///     arithmetic (<c>+</c>, <c>-</c>, <c>*</c>, unary <c>-</c>) over non-constant operands as potentially erroring
///     when <c>PreservesShortCircuitAndErrorOrder</c> is false.</item>
/// </list>
/// </summary>
public sealed class Wave128SqlMakeTableAndPushdownTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string REncLinkLinkedSha = "71871f1208eafe91bc87a34e249585fe670567ff3718d44f829471df00e2e70e";

    private static readonly SourceSchema TestSchema = new(
        schemaGeneration: 1,
        sourceTableName: "SRC",
        columns:
        [
            new SourceColumnSchema(1, "ID", new SourceSqlTypeDescriptor("LONG", 4, Nullable: false), NativeTypes.Long, VarType.I4, IsUpdatable: true),
            new SourceColumnSchema(2, "D", new SourceSqlTypeDescriptor("LONG", 4, Nullable: true), NativeTypes.Long, VarType.I4, IsUpdatable: true),
            new SourceColumnSchema(3, "V", new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 50, Nullable: true), NativeTypes.Text, VarType.Bstr, CollationIdentity: "1033/1", IsUpdatable: true),
            new SourceColumnSchema(4, "Amount", new SourceSqlTypeDescriptor("DOUBLE", 8, Nullable: true), NativeTypes.Double, VarType.R8, IsUpdatable: true),
        ],
        keys:
        [
            new SourceKeyDeclaration("PK_SRC", IsPrimary: true, DeclaredUnique: true, SourceVerifiedUnique: true, AllowsNulls: false, ["ID"]),
        ],
        comparisonEvidence: "General case-insensitive",
        typeMapEvidence: "Access-16-to-SQL");

    private static ExpressionContext QueryContext() =>
        new(1033, TextCompareMode.Database, DatabaseCollation.For(new TextSortOrder(0x0409, 0, 1)), ExpressionUse.Query);

    private static SourceBinding CreateOdbcBinding(
        string? remoteCollation = "Latin1_General_CS_AS",
        bool caseSensitive = true,
        bool preservesErrorOrder = false,
        IReadOnlySet<ScalarOperation>? supportedComparisons = null,
        IReadOnlySet<string>? qualifiedScalarFunctions = null)
    {
        SourceCapabilities caps = SourceCapabilities.ConservativeOdbc(
            capabilityGeneration: 1,
            remoteCollationIdentity: remoteCollation,
            caseSensitiveTextComparison: caseSensitive,
            preservesShortCircuitAndErrorOrder: preservesErrorOrder);

        CandidateFilterCapability filter = caps.Filter;
        if (supportedComparisons is not null)
        {
            filter = filter with { SupportedComparisons = supportedComparisons };
        }
        if (qualifiedScalarFunctions is not null)
        {
            filter = filter with { QualifiedScalarFunctions = qualifiedScalarFunctions };
        }
        caps = caps with { Filter = filter };

        return new SourceBinding(
            bindingGeneration: 1,
            SourceAdapterFamily.Odbc,
            "odbc-driver-adapter",
            "odbc://server/db#SRC",
            sourceIncarnation: 10,
            sessionIncarnation: 20,
            definitionGeneration: 1,
            caps,
            TestSchema);
    }

    // -------------------------------------------------------------------------
    // 1. BUG-CRB-009 item 3: ExecuteMakeTable pre-conversion atomicity & 3380 formatting
    // -------------------------------------------------------------------------

    [Fact]
    public void ExecuteMakeTable_preconverts_rows_before_CreateTable_so_NotModelled_or_conversion_failure_leaves_zero_orphan_table()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TSrc (ID LONG CONSTRAINT PK_TSrc PRIMARY KEY, S TEXT(20))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TSrc (ID, S) VALUES (1, 'ok')", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TSrc (ID, S) VALUES (2, 'not-binary')", db, options: 128).Succeeded);

        byte[] snapshotBeforeNotModelled = db.Image.Snapshot();

        // Binary-typed parameter column receiving VT_I4 passes BindMakeTable (NewFieldType.VarBinary) and
        // SelectCursor.Read, then fails ConvertForColumn with NotModelled.ActionConversion. Because pre-conversion
        // runs before writer.CreateTable, zero bytes are written and no empty orphan table is committed on disk.
        ActionOutcome notModelledOutcome = ActionExecutor.Execute(
            "PARAMETERS p Binary; SELECT ID, p AS B INTO MT_OrphanNotModelled FROM TSrc ORDER BY ID",
            db,
            options: 128,
            parameters: [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 42 }]);
        Assert.False(notModelledOutcome.Succeeded);
        Assert.Equal("NotModelled.ActionConversion", notModelledOutcome.Failure!.NotModelled);
        Assert.Null(db.Table("MT_OrphanNotModelled"));
        Assert.Equal(snapshotBeforeNotModelled, db.Image.Snapshot());

        // Long-typed parameter column receiving non-numeric BSTR ('not-binary') fails ConvertForColumn with
        // ACE 3464 before writer.CreateTable and leaves zero orphan table on disk.
        using OwnedVariant badTextParam = OwnedVariant.FromText("not-binary");
        ActionOutcome aceConvFail;
        unsafe
        {
            aceConvFail = ActionExecutor.Execute(
                "PARAMETERS p Long; SELECT ID, p AS Num INTO MT_OrphanAce3464 FROM TSrc ORDER BY ID",
                db,
                options: 128,
                parameters: [*badTextParam.Pointer]);
        }
        Assert.False(aceConvFail.Succeeded);
        Assert.Equal(3464, aceConvFail.Failure!.Number);
        Assert.Null(db.Table("MT_OrphanAce3464"));
        Assert.Equal(snapshotBeforeNotModelled, db.Image.Snapshot());

        // Without dbFailOnError (options: 0), an ACE conversion error refuses honestly as
        // NotModelled.MakeTableExpressionErrorWithoutFailOnError and leaves zero orphan table on disk.
        ActionOutcome noFailConv;
        unsafe
        {
            noFailConv = ActionExecutor.Execute(
                "PARAMETERS p Long; SELECT ID, p AS Num INTO MT_OrphanNoFail FROM TSrc ORDER BY ID",
                db,
                options: 0,
                parameters: [*badTextParam.Pointer]);
        }
        Assert.False(noFailConv.Succeeded);
        Assert.Equal("NotModelled.MakeTableExpressionErrorWithoutFailOnError", noFailConv.Failure!.NotModelled);
        Assert.Null(db.Table("MT_OrphanNoFail"));
        Assert.Equal(snapshotBeforeNotModelled, db.Image.Snapshot());

        // Duplicate output column on ADO route refuses honestly as NotModelled.MakeTableAdoDuplicateField
        // before calling writer.CreateTable (zero bytes written; r-q52-ddl-make-domain/maketable-ado-*).
        ActionOutcome adoDupMake = ActionExecutor.Execute(
            "SELECT ID, S AS ID INTO MT_AdoDup FROM TSrc",
            db,
            options: 128,
            source: ActionErrorSource.Ado);
        Assert.False(adoDupMake.Succeeded);
        Assert.Equal("NotModelled.MakeTableAdoDuplicateField", adoDupMake.Failure!.NotModelled);
        Assert.Null(db.Table("MT_AdoDup"));
        Assert.Equal(snapshotBeforeNotModelled, db.Image.Snapshot());

        // Positive control: valid SELECT ... INTO still creates and populates the table cleanly
        // (r-q52-ddl-make-domain/maketable-basic-dao-accdb).
        ActionOutcome okMake = ActionExecutor.Execute(
            "SELECT ID, S INTO MT_ValidCopy FROM TSrc ORDER BY ID",
            db,
            options: 128);
        Assert.True(okMake.Succeeded, okMake.Failure?.ToString());
        Assert.Equal(2, okMake.RecordsAffected);
        Assert.NotNull(db.Table("MT_ValidCopy"));

        // Empty-source SELECT ... INTO still creates the empty table cleanly (r-q52-ddl-make-domain/maketable-basic-dao-accdb).
        ActionOutcome okEmpty = ActionExecutor.Execute(
            "SELECT ID, S INTO MT_EmptyCopy FROM TSrc WHERE 1 = 0",
            db,
            options: 128);
        Assert.True(okEmpty.Succeeded, okEmpty.Failure?.ToString());
        Assert.Equal(0, okEmpty.RecordsAffected);
        Assert.NotNull(db.Table("MT_EmptyCopy"));
    }

    [Fact]
    public void FormatMakeTableSchemaError_formats_3380_with_duplicate_field_name()
    {
        NewField[] dupFields =
        [
            new NewField("ID", NewFieldType.Long),
            new NewField("id", NewFieldType.Long),
        ];
        string formatted = ActionExecutor.FormatMakeTableSchemaError(3380, "MT_Dup", dupFields, new TextSortOrder(0x0409, 0, 1));
        Assert.Equal(SqlMessages.FieldAlreadyExists("id", "MT_Dup"), formatted);

        NewField[] formCDupFields =
        [
            new NewField("F\u00E9", NewFieldType.Long),
            new NewField("Fe\u0301", NewFieldType.Long),
        ];
        string formCFormatted = ActionExecutor.FormatMakeTableSchemaError(3380, "MT_FormC", formCDupFields, new TextSortOrder(0x0409, 0, 1));
        Assert.Equal(SqlMessages.FieldAlreadyExists("Fe\u0301", "MT_FormC"), formCFormatted);

        string fallback = ActionExecutor.FormatMakeTableSchemaError(3380, "MT_Fallback");
        Assert.Equal("Field already exists in table 'MT_Fallback'.", fallback);
    }

    // -------------------------------------------------------------------------
    // 2. BUG-CRB-016 item 1: F-170(a) text-producing operands, BoundExpression text, and IN/BETWEEN checks
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("ID & '' = '1'")]
    [InlineData("Chr(ID) = 'A'")]
    [InlineData("Chr$(ID) = 'A'")]
    [InlineData("ChrW(ID) = 'A'")]
    [InlineData("ChrW$(ID) = 'A'")]
    [InlineData("Str(ID) = ' 1'")]
    [InlineData("Str$(ID) = ' 1'")]
    [InlineData("Format(ID, '0') = '1'")]
    [InlineData("Format$(ID, '0') = '1'")]
    [InlineData("Space(ID) = ' '")]
    [InlineData("Space$(ID) = ' '")]
    [InlineData("String(ID, 65) = 'A'")]
    [InlineData("String$(ID, 65) = 'A'")]
    [InlineData("Trim(V) = 'a'")]
    [InlineData("Trim$(V) = 'a'")]
    [InlineData("LTrim(V) = 'a'")]
    [InlineData("LTrim$(V) = 'a'")]
    [InlineData("RTrim(V) = 'a'")]
    [InlineData("RTrim$(V) = 'a'")]
    [InlineData("UCase$(V) = 'A'")]
    [InlineData("LCase$(V) = 'a'")]
    [InlineData("Left$(V, 1) = 'a'")]
    [InlineData("Right$(V, 1) = 'a'")]
    [InlineData("Mid$(V, 1, 1) = 'a'")]
    public void F170a_InvolvesTextOperand_catches_concatenation_and_all_text_producing_functions(string predicateSql)
    {
        // II-14 §17, F-170(a), T-PLAT-32: case-sensitive/mismatched remote collation cannot delegate comparisons
        // over concatenation (&) or text-producing functions even if the function itself is source-qualified.
        var allScalarFns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Chr", "Chr$", "ChrW", "ChrW$", "Str", "Str$", "Format", "Format$",
            "Space", "Space$", "String", "String$", "Trim", "Trim$", "LTrim", "LTrim$", "RTrim", "RTrim$",
            "UCase$", "LCase$", "Left$", "Right$", "Mid$",
        };
        using SourceBinding odbc = CreateOdbcBinding(
            remoteCollation: "Latin1_General_CS_AS",
            caseSensitive: true,
            preservesErrorOrder: true,
            qualifiedScalarFunctions: allScalarFns);

        using ExpressionSyntax syntax = ExpressionSyntax.Parse(predicateSql);
        Assert.Null(syntax.Failure);
        CandidateProof proof = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("TextProducerFilter", QueryContext(), FilterSyntax: syntax.Root),
            odbc);

        Assert.False(proof.IsDelegated);
        Assert.Equal(CandidateProofKind.LocalOnly, proof.Kind);
        Assert.Contains(PushdownDiscriminator.CollationMismatch, proof.RejectedDiscriminators);
    }

    [Fact]
    public void F170a_In_and_Between_check_all_operands_for_text_and_verify_SupportedComparisons()
    {
        ExpressionContext ctx = QueryContext();
        using SourceBinding odbcCs = CreateOdbcBinding(remoteCollation: "Latin1_General_CS_AS", caseSensitive: true, preservesErrorOrder: true);

        // Text operand inside IN items (with non-text Left operand ID) must trigger CollationMismatch (F-170(a)).
        using (ExpressionSyntax inTextItems = ExpressionSyntax.Parse("ID IN ('1', '2')"))
        {
            Assert.Null(inTextItems.Failure);
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("InTextItems", ctx, FilterSyntax: inTextItems.Root), odbcCs);
            Assert.False(p.IsDelegated);
            Assert.Contains(PushdownDiscriminator.CollationMismatch, p.RejectedDiscriminators);
        }

        // Text operand inside BETWEEN bounds (with non-text Left operand ID) must trigger CollationMismatch (F-170(a)).
        using (ExpressionSyntax betweenTextItems = ExpressionSyntax.Parse("ID BETWEEN '1' AND '2'"))
        {
            Assert.Null(betweenTextItems.Failure);
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("BetweenTextItems", ctx, FilterSyntax: betweenTextItems.Root), odbcCs);
            Assert.False(p.IsDelegated);
            Assert.Contains(PushdownDiscriminator.CollationMismatch, p.RejectedDiscriminators);
        }

        // IN without ScalarOperation.Equal in SupportedComparisons must refuse with UnsupportedSourceCapability (II-14 §17).
        var noEqual = new HashSet<ScalarOperation>
        {
            ScalarOperation.NotEqual, ScalarOperation.Less, ScalarOperation.LessOrEqual, ScalarOperation.Greater, ScalarOperation.GreaterOrEqual,
        };
        using (SourceBinding odbcNoEqual = CreateOdbcBinding(remoteCollation: "1033/1", caseSensitive: false, preservesErrorOrder: true, supportedComparisons: noEqual))
        using (ExpressionSyntax inNums = ExpressionSyntax.Parse("ID IN (1, 2)"))
        {
            Assert.Null(inNums.Failure);
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("InNoEqual", ctx, FilterSyntax: inNums.Root), odbcNoEqual);
            Assert.False(p.IsDelegated);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, p.RejectedDiscriminators);
        }

        // BETWEEN without GreaterOrEqual or LessOrEqual in SupportedComparisons must refuse with UnsupportedSourceCapability.
        var noGte = new HashSet<ScalarOperation>
        {
            ScalarOperation.Equal, ScalarOperation.NotEqual, ScalarOperation.Less, ScalarOperation.LessOrEqual, ScalarOperation.Greater,
        };
        var noLte = new HashSet<ScalarOperation>
        {
            ScalarOperation.Equal, ScalarOperation.NotEqual, ScalarOperation.Less, ScalarOperation.Greater, ScalarOperation.GreaterOrEqual,
        };
        using (ExpressionSyntax betweenNums = ExpressionSyntax.Parse("ID BETWEEN 1 AND 5"))
        {
            Assert.Null(betweenNums.Failure);
            using SourceBinding odbcNoGte = CreateOdbcBinding(remoteCollation: "1033/1", caseSensitive: false, preservesErrorOrder: true, supportedComparisons: noGte);
            CandidateProof pGte = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("BetweenNoGte", ctx, FilterSyntax: betweenNums.Root), odbcNoGte);
            Assert.False(pGte.IsDelegated);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, pGte.RejectedDiscriminators);

            using SourceBinding odbcNoLte = CreateOdbcBinding(remoteCollation: "1033/1", caseSensitive: false, preservesErrorOrder: true, supportedComparisons: noLte);
            CandidateProof pLte = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("BetweenNoLte", ctx, FilterSyntax: betweenNums.Root), odbcNoLte);
            Assert.False(pLte.IsDelegated);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, pLte.RejectedDiscriminators);

            // With matching comparisons and numeric operands, BETWEEN delegates cleanly.
            using SourceBinding odbcFull = CreateOdbcBinding(remoteCollation: "1033/1", caseSensitive: false, preservesErrorOrder: true);
            CandidateProof pOk = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("BetweenOk", ctx, FilterSyntax: betweenNums.Root), odbcFull);
            Assert.True(pOk.IsDelegated);
            Assert.Equal(CandidateProofKind.ExactDelegation, pOk.Kind);
        }
    }

    [Fact]
    public void F170a_positional_OrderBy_and_BoundExpression_text_fields_enforce_collation_check()
    {
        // II-14 §17, F-170(a)/(c), T-PLAT-32: SELECT V FROM L ORDER BY 1 and SELECT ID & '' AS S FROM L ORDER BY 1
        // have numeric literal syntax '1' in ORDER BY, yet sort text via BoundExpression / ProjectedSyntaxes.
        var db = new SqlFixture(REncLinkLinkedSha);
        using var mismatchedNative = new SourceBinding(
            bindingGeneration: 1,
            SourceAdapterFamily.NativeAccess,
            "native-access-adapter",
            "src.accdb#SRC",
            1,
            1,
            1,
            SourceCapabilities.NativeAccess(1, collationIdentity: "1031/1", ansi92Like: db.Context.Ansi92Like, conversionLcid: db.Context.Lcid),
            TestSchema);

        using (BoundSelect? orderPosText = BoundSelect.Prepare("SELECT V FROM L ORDER BY 1", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            CandidateProof p = PushdownEquivalenceChecker.EvaluateSelect(orderPosText!, mismatchedNative);
            Assert.False(p.IsDelegated);
            Assert.Contains(PushdownDiscriminator.TopOrderTieOrCollationUnproven, p.RejectedDiscriminators);
        }

        using (BoundSelect? orderPosConcat = BoundSelect.Prepare("SELECT ID & '' AS S FROM L ORDER BY 1", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            CandidateProof p = PushdownEquivalenceChecker.EvaluateSelect(orderPosConcat!, mismatchedNative);
            Assert.False(p.IsDelegated);
            Assert.Contains(PushdownDiscriminator.TopOrderTieOrCollationUnproven, p.RejectedDiscriminators);
        }

        using (BoundSelect? distinctConcat = BoundSelect.Prepare("SELECT DISTINCT ID & '' AS S FROM L", db, out SqlFailure? f3))
        {
            Assert.Null(f3);
            CandidateProof p = PushdownEquivalenceChecker.EvaluateSelect(distinctConcat!, mismatchedNative);
            Assert.False(p.IsDelegated);
            Assert.Contains(PushdownDiscriminator.CollationMismatch, p.RejectedDiscriminators);
        }
    }

    // -------------------------------------------------------------------------
    // 3. BUG-CRB-016 item 2: F-170(b) domain-checked built-ins & non-constant checked arithmetic
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Left(V, D) = 'a'")]
    [InlineData("Left$(V, D) = 'a'")]
    [InlineData("Right(V, D) = 'a'")]
    [InlineData("Right$(V, D) = 'a'")]
    [InlineData("Mid(V, D, 2) = 'a'")]
    [InlineData("Mid$(V, D, 2) = 'a'")]
    [InlineData("Chr(ID) = 'A'")]
    [InlineData("Chr$(ID) = 'A'")]
    [InlineData("ChrW(ID) = 'A'")]
    [InlineData("ChrW$(ID) = 'A'")]
    [InlineData("DateSerial(ID, 1, 1) > #2020-01-01#")]
    [InlineData("TimeSerial(ID, 0, 0) > #00:00:00#")]
    [InlineData("Round(Amount, ID) > 0")]
    [InlineData("Abs(ID) > 5")]
    [InlineData("Space(ID) = ' '")]
    [InlineData("Space$(ID) = ' '")]
    [InlineData("String(ID, 65) = 'A'")]
    [InlineData("String$(ID, 65) = 'A'")]
    [InlineData("UCase$(V) = 'A'")]
    [InlineData("LCase$(V) = 'a'")]
    [InlineData("Trim$(V) = 'a'")]
    [InlineData("LTrim$(V) = 'a'")]
    [InlineData("RTrim$(V) = 'a'")]
    [InlineData("Int(V) > 0")]
    [InlineData("Fix(V) > 0")]
    [InlineData("Sgn(V) > 0")]
    [InlineData("ID + 1 > 10")]
    [InlineData("ID - 1 > 0")]
    [InlineData("ID * 2 > 10")]
    [InlineData("-ID > 0")]
    public void F170b_domain_checked_builtins_and_non_constant_checked_arithmetic_refuse_when_error_order_unproven(string predicateSql)
    {
        // II-14 §17, F-170(b), T-PLAT-32: domain-checked built-ins and checked arithmetic (+, -, *, unary -) over
        // non-constant operands can raise runtime errors; without PreservesShortCircuitAndErrorOrder, pushdown must
        // refuse with ExpressionDemandAndErrorOrder.
        var allScalarFns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Left", "Left$", "Right", "Right$", "Mid", "Mid$",
            "Chr", "Chr$", "ChrW", "ChrW$",
            "DateSerial", "TimeSerial", "Round", "Abs", "Int", "Fix", "Sgn",
            "Space", "Space$", "String", "String$",
            "UCase$", "LCase$", "Trim$", "LTrim$", "RTrim$",
        };
        using SourceBinding odbcUnprovenOrder = CreateOdbcBinding(
            remoteCollation: "1033/1",
            caseSensitive: false,
            preservesErrorOrder: false,
            qualifiedScalarFunctions: allScalarFns);

        using ExpressionSyntax syntax = ExpressionSyntax.Parse(predicateSql);
        Assert.Null(syntax.Failure);
        CandidateProof proof = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("ErrorSensitiveFilter", QueryContext(), FilterSyntax: syntax.Root),
            odbcUnprovenOrder);

        Assert.False(proof.IsDelegated);
        Assert.Equal(CandidateProofKind.LocalOnly, proof.Kind);
        Assert.Contains(PushdownDiscriminator.ExpressionDemandAndErrorOrder, proof.RejectedDiscriminators);
    }

    [Fact]
    public void F170b_constant_arithmetic_and_proven_error_order_sources_still_delegate_cleanly()
    {
        ExpressionContext ctx = QueryContext();
        var qualifiedFns = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Abs", "Left" };

        // Constant literals (-1, 1 + 2) are NOT flagged as non-constant checked arithmetic when error order is unproven.
        using (SourceBinding odbcUnprovenOrder = CreateOdbcBinding(remoteCollation: "1033/1", caseSensitive: false, preservesErrorOrder: false))
        {
            using ExpressionSyntax negLit = ExpressionSyntax.Parse("ID = -1");
            Assert.Null(negLit.Failure);
            CandidateProof pNegLit = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("NegLit", ctx, FilterSyntax: negLit.Root), odbcUnprovenOrder);
            Assert.True(pNegLit.IsDelegated);
            Assert.Equal(CandidateProofKind.ExactDelegation, pNegLit.Kind);

            using ExpressionSyntax constAdd = ExpressionSyntax.Parse("ID > 1 + 2");
            Assert.Null(constAdd.Failure);
            CandidateProof pConstAdd = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("ConstAdd", ctx, FilterSyntax: constAdd.Root), odbcUnprovenOrder);
            Assert.True(pConstAdd.IsDelegated);
            Assert.Equal(CandidateProofKind.ExactDelegation, pConstAdd.Kind);
        }

        // When PreservesShortCircuitAndErrorOrder == true (and collation + scalar functions are qualified),
        // non-constant arithmetic and qualified domain-checked built-ins delegate cleanly.
        using (SourceBinding odbcProvenOrder = CreateOdbcBinding(
            remoteCollation: "1033/1",
            caseSensitive: false,
            preservesErrorOrder: true,
            qualifiedScalarFunctions: qualifiedFns))
        {
            foreach (string sql in new[] { "ID + 1 > 10", "-ID > 0", "Abs(ID) > 5", "Left(V, 2) = 'ab'" })
            {
                using ExpressionSyntax syn = ExpressionSyntax.Parse(sql);
                Assert.Null(syn.Failure);
                CandidateProof p = PushdownEquivalenceChecker.Evaluate(new DemandDescriptor("ProvenOrder", ctx, FilterSyntax: syn.Root), odbcProvenOrder);
                Assert.True(p.IsDelegated, $"{sql}: {string.Join("; ", p.Reasons)}");
                Assert.Equal(CandidateProofKind.ExactDelegation, p.Kind);
            }
        }
    }

    [Fact]
    public void F170b_dollar_string_functions_block_unsafe_3VL_superset_and_positional_OrderBy_checks_projected_errors()
    {
        // Gate 4 Finding #1 (F-170(b), r-q47-bigint-expr-edges/meta-dollar-str-dao-ado-accdb):
        // Nullable D = 5 AND LTrim$(V) = 'a' must NOT delegate D = 5 as SupersetCandidate on unproven error-order
        // sources because Access 3VL evaluates LTrim$(V) on D IS NULL rows (raising ACE 3464 on Null).
        using (SourceBinding defaultOdbc = CreateOdbcBinding(preservesErrorOrder: false))
        {
            using ExpressionSyntax supersetDollar = ExpressionSyntax.Parse("D = 5 AND LTrim$(V) = 'a'");
            Assert.Null(supersetDollar.Failure);
            CandidateProof p = PushdownEquivalenceChecker.Evaluate(
                new DemandDescriptor("DollarSuperset3VL", QueryContext(), FilterSyntax: supersetDollar.Root),
                defaultOdbc);
            Assert.Equal(CandidateProofKind.LocalOnly, p.Kind);
            Assert.False(p.IsDelegated);
        }

        // Gate 4 Finding #2 (F-170(b)/(d), II-14 §17): positional ORDER BY 1 must inspect the referenced
        // projected syntax for potentially-erroring evaluations and conversions even when there is no WHERE clause.
        var db = new SqlFixture(REncLinkLinkedSha);
        string dbCollation = db.Context.SortOrderIdentity ?? "1033/1";
        SourceCapabilities baseNative = SourceCapabilities.NativeAccess(1, dbCollation, db.Context.Ansi92Like, db.Context.Lcid);
        using var noErrorOrderNative = new SourceBinding(
            bindingGeneration: 1,
            SourceAdapterFamily.NativeAccess,
            "native-access-adapter",
            "src.accdb#SRC",
            1,
            1,
            1,
            baseNative with
            {
                Filter = baseNative.Filter with { PreservesShortCircuitAndErrorOrder = false },
                Projection = baseNative.Projection with { QualifiedConversionLcids = new HashSet<uint>() },
            },
            TestSchema);

        using (BoundSelect? orderPosDiv = BoundSelect.Prepare("SELECT 1 / Amount AS Ratio FROM L ORDER BY 1", db, out SqlFailure? f1))
        {
            Assert.Null(f1);
            CandidateProof p = PushdownEquivalenceChecker.EvaluateSelect(orderPosDiv!, noErrorOrderNative);
            Assert.Equal(CandidateProofKind.LocalOnly, p.Kind);
            Assert.Contains(PushdownDiscriminator.ExpressionDemandAndErrorOrder, p.RejectedDiscriminators);
        }

        using (BoundSelect? orderPosAdd = BoundSelect.Prepare("SELECT ID + 1 AS X FROM L ORDER BY 1", db, out SqlFailure? f2))
        {
            Assert.Null(f2);
            CandidateProof p = PushdownEquivalenceChecker.EvaluateSelect(orderPosAdd!, noErrorOrderNative);
            Assert.Equal(CandidateProofKind.LocalOnly, p.Kind);
            Assert.Contains(PushdownDiscriminator.ExpressionDemandAndErrorOrder, p.RejectedDiscriminators);
        }
    }
}
