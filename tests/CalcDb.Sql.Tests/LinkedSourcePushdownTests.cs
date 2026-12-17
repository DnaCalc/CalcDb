using System.Buffers.Binary;

using CalcDb.Expressions;
using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Transactions;
using CalcDb.Sql.LinkedSource;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using Xunit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Portable verification for <c>W-L2/pushdown-source-outcomes</c> (<c>r66q</c>, II-14 §§16–18, Figures <c>F-169</c> &amp; <c>F-170</c>,
/// <c>T-PLAT-32..36</c>, <c>R-LINK-1</c>): lossless <c>Connect</c> parsing, <c>BindLinkedSource</c> lifecycle,
/// all six <c>F-170</c> pushdown discriminators, bounded batch streaming &amp; non-restart, row identity over keyless
/// duplicates, attributable multi-participant transactions &amp; <c>IsolateODBCTrans</c>, credential redaction &amp; revocation,
/// browser/missing-driver <c>NotSupported</c> routes, and cancelled LV fetch/update receipt retention.
/// </summary>
public sealed class LinkedSourcePushdownTests
{
    private static readonly SourceSchema SrcSchema = new(
        schemaGeneration: 1,
        sourceTableName: "SRC",
        columns:
        [
            new SourceColumnSchema(1, "ID", new SourceSqlTypeDescriptor("LONG", 4, Nullable: false), NativeTypes.Long, VarType.I4, IsUpdatable: true),
            new SourceColumnSchema(2, "V", new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 50, Nullable: true), NativeTypes.Text, VarType.Bstr, CollationIdentity: "1033/1", IsUpdatable: true),
            new SourceColumnSchema(3, "N", new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 50, Nullable: true), NativeTypes.Text, VarType.Bstr, CollationIdentity: "1033/1", IsUpdatable: true),
            new SourceColumnSchema(4, "D", new SourceSqlTypeDescriptor("LONG", 4, Nullable: true), NativeTypes.Long, VarType.I4, IsUpdatable: true),
            new SourceColumnSchema(5, "Amount", new SourceSqlTypeDescriptor("DOUBLE", 8, Nullable: true), NativeTypes.Double, VarType.R8, IsUpdatable: true),
            new SourceColumnSchema(6, "M", new SourceSqlTypeDescriptor("LONGVARCHAR", -1, Nullable: true), NativeTypes.Memo, VarType.Bstr, CollationIdentity: "1033/1", IsLongValue: true, IsUpdatable: true),
        ],
        keys:
        [
            new SourceKeyDeclaration("PK_SRC", IsPrimary: true, DeclaredUnique: true, SourceVerifiedUnique: true, AllowsNulls: false, ["ID"]),
        ],
        comparisonEvidence: "General case-insensitive",
        typeMapEvidence: "Access-16-to-SQL");

    private static SourceSchema SchemaWithGen(long schemaGen) =>
        schemaGen == 1
            ? SrcSchema
            : new SourceSchema(
                schemaGen,
                SrcSchema.SourceTableName,
                SrcSchema.Columns,
                SrcSchema.Keys,
                SrcSchema.ComparisonEvidence,
                SrcSchema.TypeMapEvidence);

    private static ExpressionContext QueryContext(uint lcid = 1033, bool ansi92Like = false) =>
        new(lcid, TextCompareMode.Database, DatabaseCollation.For(new TextSortOrder(0x0409, 0, 1)), ExpressionUse.Query, textOrder: null, ansi92Like: ansi92Like);

    private static SourceBinding CreateNativeBinding(long capGen = 1, long schemaGen = 1, long defGen = 1, SourceCredentialLease? lease = null)
    {
        SourceSchema schema = SchemaWithGen(schemaGen);
        return new SourceBinding(
            bindingGeneration: 1,
            SourceAdapterFamily.NativeAccess,
            "native-access-adapter",
            "src.accdb#SRC",
            sourceIncarnation: 10,
            sessionIncarnation: 20,
            definitionGeneration: defGen,
            SourceCapabilities.NativeAccess(capGen, "1033/1", ansi92Like: false, conversionLcid: 1033),
            schema,
            lease);
    }

    private static SourceBinding CreateConservativeOdbcBinding(
        long capGen = 1,
        long schemaGen = 1,
        string? collation = "Latin1_General_CS_AS",
        bool caseSensitive = true,
        bool preservesErrorOrder = false,
        bool supportsTransactions = true,
        bool supportsNesting = false)
    {
        SourceSchema schema = SchemaWithGen(schemaGen);
        return new SourceBinding(
            bindingGeneration: 1,
            SourceAdapterFamily.Odbc,
            "odbc-driver-adapter",
            "odbc://server/db#SRC",
            sourceIncarnation: 30,
            sessionIncarnation: 40,
            definitionGeneration: 1,
            SourceCapabilities.ConservativeOdbc(
                capabilityGeneration: capGen,
                remoteCollationIdentity: collation,
                caseSensitiveTextComparison: caseSensitive,
                supportsTransactions: supportsTransactions,
                supportsNesting: supportsNesting,
                preservesShortCircuitAndErrorOrder: preservesErrorOrder),
            schema);
    }

    // -------------------------------------------------------------------------
    // Lossless ConnectStringParser & LINK-META (r-enc-link/relink-bad-targets, r-enc-link/link-credentials)
    // -------------------------------------------------------------------------

    [Fact]
    public void ConnectStringParser_preserves_unknown_options_order_offsets_and_credential_casing()
    {
        // r-enc-link/relink-bad-targets: ";FOO=bar;DATABASE=inputs\r-enc-link-src.accdb"
        // succeeds and Connect is stored verbatim without reordering or stripping unknown options.
        const string unknownOptionConnect = ";FOO=bar;DATABASE=inputs\\r-enc-link-src.accdb";
        ParsedConnectString parsed = ConnectStringParser.Parse(unknownOptionConnect);

        Assert.Equal(unknownOptionConnect, parsed.RawText);
        Assert.True(parsed.HasLeadingSemicolon);
        Assert.Null(parsed.DatabaseTypePrefix);
        Assert.Equal(2, parsed.Tokens.Count);

        ConnectStringToken foo = parsed.Tokens[0];
        Assert.Equal("FOO", foo.Key);
        Assert.Equal("bar", foo.Value);
        Assert.Equal(1, foo.StartOffset);
        Assert.Equal(7, foo.Length);
        Assert.True(foo.HasLeadingDelimiter);

        ConnectStringToken dbTok = parsed.Tokens[1];
        Assert.Equal("DATABASE", dbTok.Key);
        Assert.Equal("inputs\\r-enc-link-src.accdb", dbTok.Value);
        Assert.Equal(9, dbTok.StartOffset);

        Assert.Single(parsed.UnknownOptions);
        Assert.Equal("inputs\\r-enc-link-src.accdb", parsed.DatabasePath);
        Assert.Equal(unknownOptionConnect, parsed.ToRedactedDiagnostic());

        // r-enc-link/link-credentials: preserve prefix, order, and exact password case; redact diagnostics only.
        const string pwdConnect = "MS Access;PWD=CaseSensitiveSecret1;DATABASE=inputs\\r-enc-link-srcpwd.accdb";
        ParsedConnectString pwdParsed = ConnectStringParser.Parse(pwdConnect);
        Assert.Equal("MS Access", pwdParsed.DatabaseTypePrefix);
        Assert.True(pwdParsed.HasCredentials);
        Assert.True(pwdParsed.HasSecret);
        Assert.True(pwdParsed.TryGetOption("pwd", out ConnectStringToken pwdToken));
        Assert.Equal("PWD", pwdToken.Key);
        Assert.Equal("CaseSensitiveSecret1", pwdToken.Value);

        string redacted = pwdParsed.ToRedactedDiagnostic();
        Assert.DoesNotContain("CaseSensitiveSecret1", redacted, StringComparison.Ordinal);
        Assert.Equal("MS Access;PWD=[REDACTED];DATABASE=inputs\\r-enc-link-srcpwd.accdb", redacted);

        // r-enc-link/link-credentials: RefreshLink with explicit PWD keeps dbAttachSavePWD (1073872896);
        // setting Attributes = 0 later clears dbAttachSavePWD while keeping dbAttachedTable (1073741824).
        var def = new LinkDefinition(
            "host.accdb",
            -2147483648,
            "LKP",
            pwdConnect,
            "SRC",
            LinkDefinition.DbAttachedTable | LinkDefinition.DbAttachSavePwd);
        Assert.True(def.HasAttachedTableAttribute);
        Assert.True(def.HasSavePwdAttribute);
        Assert.DoesNotContain("CaseSensitiveSecret1", def.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", def.ToString(), StringComparison.Ordinal);

        LinkDefinition afterRefreshWithPwd = def.WithRelinkApplied(pwdConnect, clearSavePwdBit: false);
        Assert.True(afterRefreshWithPwd.HasSavePwdAttribute);
        Assert.Equal(LinkDefinition.DbAttachedTable | LinkDefinition.DbAttachSavePwd, afterRefreshWithPwd.LinkAttributes);

        LinkDefinition clearedAttributes = afterRefreshWithPwd.WithRelinkApplied(pwdConnect, clearSavePwdBit: true);
        Assert.Equal(LinkDefinition.DbAttachedTable, clearedAttributes.LinkAttributes);
        Assert.False(clearedAttributes.HasSavePwdAttribute);
        Assert.Equal(3, clearedAttributes.DefinitionGeneration);
    }

    // -------------------------------------------------------------------------
    // T-PLAT-32: All 6 F-170 counterexamples + proven pushdown + non-restart (r-enc-link/pushdown-link-vs-local)
    // -------------------------------------------------------------------------

    [Fact]
    public void T_PLAT_32_F170_all_six_counterexamples_refuse_unqualified_pushdown()
    {
        using SourceBinding odbc = CreateConservativeOdbcBinding();
        ExpressionContext ctx = QueryContext();

        // (a) Text equality on 'a' and 'A' with case-sensitive remote collation (r-enc-link/pushdown-link-vs-local q0_LK vs ODBC).
        using ExpressionSyntax eqSyntax = ExpressionSyntax.Parse("V = 'a'");
        Assert.Null(eqSyntax.Failure);
        CandidateProof pA = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("TextEquality", ctx, FilterSyntax: eqSyntax.Root),
            odbc);
        Assert.False(pA.IsDelegated);
        Assert.Equal(CandidateProofKind.LocalOnly, pA.Kind);
        Assert.Contains(PushdownDiscriminator.CollationMismatch, pA.RejectedDiscriminators);

        // (b) Expression demand / error ordering: Amount <> 0 AND 1/Amount > 2.
        using ExpressionSyntax divSyntax = ExpressionSyntax.Parse("Amount <> 0 AND 1/Amount > 2");
        Assert.Null(divSyntax.Failure);
        CandidateProof pB = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("DemandOrder", ctx, FilterSyntax: divSyntax.Root),
            odbc);
        Assert.False(pB.IsDelegated);
        Assert.Contains(PushdownDiscriminator.ExpressionDemandAndErrorOrder, pB.RejectedDiscriminators);

        // Also (b) when a SELECT expression has CLng(N) that fails on row 2 (r-enc-link/pushdown-link-vs-local q5_LK)
        // and a remote filter lacks error-order proof so filtering remotely could drop an observable evaluation.
        using ExpressionSyntax clngProj = ExpressionSyntax.Parse("CLng(N)");
        using ExpressionSyntax idFilter = ExpressionSyntax.Parse("ID > 1");
        CandidateProof pBProj = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("SelectClngWithFilter", ctx, FilterSyntax: idFilter.Root, ProjectedSyntaxes: [clngProj.Root!]),
            odbc);
        Assert.False(pBProj.IsDelegated);
        Assert.Contains(PushdownDiscriminator.ExpressionDemandAndErrorOrder, pBProj.RejectedDiscriminators);

        // (c) TOP ... ORDER BY Name cutoff & ties under unproven collation / Null order / tie behavior.
        using ExpressionSyntax nameOrder = ExpressionSyntax.Parse("V");
        CandidateProof pC = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor(
                "TopOrderBy",
                ctx,
                Top: new TopClause(2, Percent: false, "2"),
                OrderBy: [new OrderKeyDemand(nameOrder.Root, null, Descending: false, "V")]),
            odbc);
        Assert.False(pC.IsDelegated);
        Assert.Contains(PushdownDiscriminator.TopOrderTieOrCollationUnproven, pC.RejectedDiscriminators);

        // (c2) DISTINCT and GROUP BY / HAVING against conservative ODBC refuse unqualified pushdown (II-14 §17, q6_LK/q7_LK).
        using ExpressionSyntax vProj = ExpressionSyntax.Parse("V");
        CandidateProof distinctOdbc = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("DistinctV", ctx, ProjectedSyntaxes: [vProj.Root!], Predicate: SelectPredicate.Distinct),
            odbc);
        Assert.False(distinctOdbc.IsDelegated);
        Assert.Contains(PushdownDiscriminator.CollationMismatch, distinctOdbc.RejectedDiscriminators);

        CandidateProof groupedOdbc = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("GroupByV", ctx, ProjectedSyntaxes: [vProj.Root!], IsGrouped: true),
            odbc);
        Assert.False(groupedOdbc.IsDelegated);
        Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, groupedOdbc.RejectedDiscriminators);
        Assert.Contains(PushdownDiscriminator.CollationMismatch, groupedOdbc.RejectedDiscriminators);

        // Multi-source join or expression projection on ConservativeOdbc (SupportsExpressionProjection=false) refuses pushdown.
        using ExpressionSyntax exprProj = ExpressionSyntax.Parse("ID + 1");
        CandidateProof exprProjOdbc = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("ExprProj", ctx, ProjectedSyntaxes: [exprProj.Root!]),
            odbc);
        Assert.False(exprProjOdbc.IsDelegated);
        Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, exprProjOdbc.RejectedDiscriminators);

        CandidateProof multiSource = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("JoinedRead", ctx, SourceCount: 2),
            CreateNativeBinding());
        Assert.False(multiSource.IsDelegated);
        Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, multiSource.RejectedDiscriminators);

        // SupersetCandidate: safe left-prefix conjunct (ID = 5) delegates while trailing text equality stays local (II-14 §17).
        using ExpressionSyntax andSyntax = ExpressionSyntax.Parse("ID = 5 AND V = 'a'");
        CandidateProof supersetProof = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("SupersetPrefix", ctx, FilterSyntax: andSyntax.Root, CandidateTextForDiagnostics: "ID = 5 AND V = 'a'"),
            odbc);
        Assert.True(supersetProof.IsDelegated);
        Assert.Equal(CandidateProofKind.SupersetCandidate, supersetProof.Kind);
        Assert.Contains("LocalResidualConjunct[1]", supersetProof.RetainedLocalResiduals[0], StringComparison.Ordinal);

        // (d) Projecting a text conversion (CStr / Format) keeps conversion local unless locale & precision qualified.
        using ExpressionSyntax cstrProj = ExpressionSyntax.Parse("CStr(Amount)");
        CandidateProof pD = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("ProjectTextConversion", ctx, ProjectedSyntaxes: [cstrProj.Root!]),
            odbc);
        Assert.False(pD.IsDelegated);
        Assert.Contains(PushdownDiscriminator.TextConversionLocaleOrPrecision, pD.RejectedDiscriminators);

        // (e) Filter with a host function / non-portable PortabilityRequirements stays on local admitted caller.
        var hostPortability = PortabilityRequirements.FromDependency(
            PortabilityDependency.OptInDnaHost(
                "dna-calc",
                HostCapabilityIds.OptInDnaHost("excel", "XLOOKUP"),
                PortabilityOrigin.HostCall("CustomRate")));
        using ExpressionSyntax hostFilter = ExpressionSyntax.Parse("CustomRate(ID) > 5");
        CandidateProof pE = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("HostFunctionFilter", ctx, Portability: hostPortability, FilterSyntax: hostFilter.Root),
            CreateNativeBinding());
        Assert.False(pE.IsDelegated);
        Assert.Contains(PushdownDiscriminator.HostFunctionNonDelegable, pE.RejectedDiscriminators);

        // (f) Updating a joined result where duplicate result occurrences refer to one source row (UpdateMap).
        var joinedMap = new LinkedUpdateMap(
            FieldOrigins:
            [
                new LinkedOutputFieldOrigin(LinkedOutputFieldOriginKind.Direct, SourceSlot: 0, BindingIncarnation: 1, ColumnId: 2, "CompanyName", "CompanyName", IsWritableOrigin: true),
                new LinkedOutputFieldOrigin(LinkedOutputFieldOriginKind.Direct, SourceSlot: 1, BindingIncarnation: 1, ColumnId: 1, "ChildId", "Id", IsWritableOrigin: true),
            ],
            TargetSourceSlots: [0],
            HasJoinedDuplicateSourceOccurrences: true,
            IsConsistentPolicy: true,
            HasNullableJoinSide: false,
            SchemaGeneration: 1,
            CapabilityGeneration: 1);
        CandidateProof pF = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("JoinedUpdate", ctx, IsWriteAction: true, UpdateMap: joinedMap),
            CreateNativeBinding());
        Assert.False(pF.IsDelegated);
        Assert.Contains(PushdownDiscriminator.JoinedUpdateProvenance, pF.RejectedDiscriminators);
    }

    [Fact]
    public void T_PLAT_32_proven_safe_native_pushdown_parameter_binding_batch_lifetime_and_non_restart()
    {
        // r-enc-link/pushdown-link-vs-local: native Access link with General collation proves safe pushdown
        // for V = 'a', IS NULL, LIKE 'a*', TOP 2 ... ORDER BY D, DISTINCT, and GROUP BY.
        using SourceBinding nativeBinding = CreateNativeBinding(capGen: 7, schemaGen: 3, defGen: 5);
        ExpressionContext ctx = QueryContext();

        using ExpressionSyntax eqSyntax = ExpressionSyntax.Parse("V = 'a'");
        CandidateProof proven = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("NativeEquality", ctx, FilterSyntax: eqSyntax.Root, CandidateTextForDiagnostics: "V = 'a'"),
            nativeBinding);
        Assert.True(proven.IsDelegated);
        Assert.Equal(CandidateProofKind.ExactDelegation, proven.Kind);
        Assert.Equal(7, proven.CapabilityGeneration);
        Assert.Equal(3, proven.SchemaGeneration);
        Assert.Equal(5, proven.DefinitionGeneration);
        Assert.True(proven.IsCurrentFor(nativeBinding));

        using ExpressionSyntax isNullSyntax = ExpressionSyntax.Parse("V IS NULL");
        Assert.Equal(CandidateProofKind.ExactDelegation, PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("NativeIsNull", ctx, FilterSyntax: isNullSyntax.Root), nativeBinding).Kind);

        using ExpressionSyntax likeSyntax = ExpressionSyntax.Parse("V LIKE 'a*'");
        Assert.Equal(CandidateProofKind.ExactDelegation, PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor("NativeLike", ctx, FilterSyntax: likeSyntax.Root), nativeBinding).Kind);

        using ExpressionSyntax dOrder = ExpressionSyntax.Parse("D");
        Assert.Equal(CandidateProofKind.ExactDelegation, PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor(
                "NativeTop2",
                ctx,
                Top: new TopClause(2, Percent: false, "2"),
                OrderBy: [new OrderKeyDemand(dOrder.Root, null, Descending: false, "D")]),
            nativeBinding).Kind);

        // BoundSelect bridge (EvaluateSelect) on real BoundSelect plans from r-enc-link-linked.accdb (L).
        const string rEncLinkLinkedSha = "71871f1208eafe91bc87a34e249585fe670567ff3718d44f829471df00e2e70e";
        var db = new SqlFixture(rEncLinkLinkedSha);
        using SourceBinding odbcCheck = CreateConservativeOdbcBinding();
        using var nativeForDb = new SourceBinding(
            bindingGeneration: 1,
            SourceAdapterFamily.NativeAccess,
            "native-access-adapter",
            "src.accdb#SRC",
            sourceIncarnation: 10,
            sessionIncarnation: 20,
            definitionGeneration: 5,
            SourceCapabilities.NativeAccess(7, db.Context.SortOrderIdentity ?? "1033/1", db.Context.Ansi92Like, db.Context.Lcid),
            SchemaWithGen(3));

        using (BoundSelect? distinctSelect = BoundSelect.Prepare("SELECT DISTINCT V FROM L", db, out SqlFailure? distinctFail))
        {
            Assert.Null(distinctFail);
            Assert.Equal(CandidateProofKind.LocalOnly, PushdownEquivalenceChecker.EvaluateSelect(distinctSelect!, odbcCheck).Kind);
            Assert.Equal(CandidateProofKind.ExactDelegation, PushdownEquivalenceChecker.EvaluateSelect(distinctSelect!, nativeForDb).Kind);
        }
        using (BoundSelect? topSelect = BoundSelect.Prepare("SELECT TOP 2 ID, D FROM L ORDER BY D", db, out SqlFailure? topFail))
        {
            Assert.Null(topFail);
            Assert.Equal(CandidateProofKind.LocalOnly, PushdownEquivalenceChecker.EvaluateSelect(topSelect!, odbcCheck).Kind);
            Assert.Equal(CandidateProofKind.ExactDelegation, PushdownEquivalenceChecker.EvaluateSelect(topSelect!, nativeForDb).Kind);
        }

        // Stale generation check: bumping schema generation invalidates old CandidateProof without driver whitelist.
        using SourceBinding newerSchema = CreateNativeBinding(capGen: 7, schemaGen: 4, defGen: 5);
        Assert.False(proven.IsCurrentFor(newerSchema));

        // Typed SourceParameterBinding: negative narrow scalars sign-extend cleanly, R4 widens without subnormal corruption,
        // Bool preserves VARIANT_TRUE (-1), Variant preserves BSTR text, and Precision/TimePrecision reject truncation.
        var intParam = new SourceParameterBinding(
            Index: 0,
            Name: "@pId",
            SourceSqlType: new SourceSqlTypeDescriptor("INTEGER", 4, Nullable: true),
            LocalExpressionType: VarType.I4,
            LocalNativeType: NativeTypes.Long,
            TransferVarType: VarType.I4);
        using OwnedVariant ovNegI2 = OwnedVariant.FromInt16(-5);
        using OwnedVariant ovNegI4 = OwnedVariant.FromInt32(-42);
        using OwnedVariant ovBoolTrue = OwnedVariant.FromBoolean(true);
        using OwnedVariant ovSingle = OwnedVariant.FromSingle(-1.5f);
        using OwnedVariant ovText = OwnedVariant.FromText("hello-odbc");
        unsafe
        {
            Assert.True(intParam.TryBindValue(*ovNegI2.Pointer, ctx, out BoundSourceParameter? boundNegI2, out SqlFailure? fNeg2));
            Assert.Null(fNeg2);
            Assert.Equal(-5L, boundNegI2!.Int64Bits);

            Assert.True(intParam.TryBindValue(*ovNegI4.Pointer, ctx, out BoundSourceParameter? boundNegI4, out SqlFailure? fNeg4));
            Assert.Null(fNeg4);
            Assert.Equal(-42L, boundNegI4!.Int64Bits);

            Assert.True(intParam.TryBindValue(*ovBoolTrue.Pointer, ctx, out BoundSourceParameter? boundBool, out SqlFailure? fBool));
            Assert.Null(fBool);
            Assert.Equal(-1L, boundBool!.Int64Bits);

            var dblParam = new SourceParameterBinding(0, "@pAmt", new SourceSqlTypeDescriptor("DOUBLE", 8, Nullable: true), VarType.R4, NativeTypes.Single, VarType.R8);
            Assert.True(dblParam.TryBindValue(*ovSingle.Pointer, ctx, out BoundSourceParameter? boundSingle, out SqlFailure? fSingle));
            Assert.Null(fSingle);
            Assert.Equal(-1.5d, boundSingle!.DoubleBits);

            var varParam = new SourceParameterBinding(0, "@pAny", new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 20, Nullable: true), VarType.Bstr, NativeTypes.Text, VarType.Variant);
            Assert.True(varParam.TryBindValue(*ovText.Pointer, ctx, out BoundSourceParameter? boundVarText, out SqlFailure? fVarText));
            Assert.Null(fVarText);
            Assert.Equal("hello-odbc", boundVarText!.TextValue);
        }
        var nv42 = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 42 };
        Assert.True(intParam.TryBindValue(nv42, ctx, out BoundSourceParameter? boundInt, out SqlFailure? intFail));
        Assert.Null(intFail);
        Assert.False(boundInt!.FormattedAsLocaleString);
        Assert.Equal(42, boundInt.Int64Bits);

        var precParam = new SourceParameterBinding(0, "@pPrec", new SourceSqlTypeDescriptor("INTEGER", 4, Nullable: true), VarType.I4, NativeTypes.Long, VarType.I4, Precision: 1);
        Assert.False(precParam.TryBindValue(nv42, ctx, out _, out SqlFailure? precFail));
        Assert.Equal(3464, precFail!.Number);

        // DateTime2 (ExtendedDateTime) parameter rejects VT_DECIMAL coercion with 3061 (r-q49-dt2-draftprops/dt2-params-dao-querydef-accdb).
        var dt2Param = new SourceParameterBinding(
            Index: 1,
            Name: "@pDt2",
            SourceSqlType: new SourceSqlTypeDescriptor("DATETIME2", 93, TimePrecision: 7, Nullable: true),
            LocalExpressionType: VarType.Date,
            LocalNativeType: NativeTypes.ExtendedDateTime,
            TransferVarType: VarType.Date);
        var nvDec = new NativeVariant { Vt = (ushort)VarType.Decimal };
        Assert.False(dt2Param.TryBindValue(nvDec, ctx, out _, out SqlFailure? dt2Fail));
        Assert.Equal(3061, dt2Fail!.Number);

        // Implicit locale stringification to BSTR from numeric type is refused rather than blindly stringified.
        var strParam = new SourceParameterBinding(
            Index: 2,
            Name: "@pName",
            SourceSqlType: new SourceSqlTypeDescriptor("VARCHAR", 12, MaxLength: 20, Nullable: true),
            LocalExpressionType: VarType.Bstr,
            LocalNativeType: NativeTypes.Text,
            TransferVarType: VarType.Bstr);
        Assert.False(strParam.TryBindValue(nv42, ctx, out _, out SqlFailure? strFail));
        Assert.Equal("NotModelled.LinkedSource.ImplicitStringParameterFormat", strFail!.NotModelled);

        // Bounded batch streaming, lazy field decode, explicit batch-owner lifetime, and SourceCostCounters.
        var counters = new SourceCostCounters();
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 1024);
        using var batchOwner = new SourceBatchOwner(maxBatchRows: 2, maxBatchBytes: 512, budget: budget);

        var row1 = new SourceBatchRow(
            SourceRowToken.FromStableKey(10, 20, BitConverter.GetBytes(1)),
            [
                new SourceEncodedCell(0, VarType.I4, false, 1, 0, null, 4),
                new SourceEncodedCell(1, VarType.Bstr, false, 0, 0, "a", 2),
                new SourceEncodedCell(2, VarType.Bstr, false, 0, 0, "12", 4),
            ]);
        var row2 = new SourceBatchRow(
            SourceRowToken.FromStableKey(10, 20, BitConverter.GetBytes(2)),
            [
                new SourceEncodedCell(0, VarType.I4, false, 2, 0, null, 4),
                new SourceEncodedCell(1, VarType.Bstr, false, 0, 0, "A", 2),
                new SourceEncodedCell(2, VarType.Bstr, false, 0, 0, "x", 2),
            ]);

        Assert.True(batchOwner.TryLoadNextBatch([row1, row2], batchBytes: 128, counters, out SourceBatchLease? batch1, out _));
        Assert.True(batch1!.IsLive);
        // Decode only column 0 and 1 (column 2 stays undecoded until demanded).
        Assert.Equal(1, batch1.DemandField(0, 0, counters).Int64Bits);
        Assert.False(row1.IsFieldDecoded(2));
        Assert.Equal(1, counters.Conversions);
        Assert.Equal(2, counters.RowsTransferred);
        Assert.Equal(128, counters.BytesTransferred);
        Assert.Equal(128, counters.PeakBatchResidency);

        // Next destructive batch fetch invalidates batch1 lease; stale borrow throws cleanly.
        var row3 = new SourceBatchRow(
            SourceRowToken.FromStableKey(10, 20, BitConverter.GetBytes(3)),
            [new SourceEncodedCell(0, VarType.I4, false, 3, 0, null, 4)]);
        Assert.True(batchOwner.TryLoadNextBatch([row3], batchBytes: 64, counters, out SourceBatchLease? batch2, out _));
        Assert.False(batch1.IsLive);
        Assert.True(batch2!.IsLive);
        Assert.Throws<ObjectDisposedException>(() => batch1.DemandField(0, 0, counters));
        Assert.Throws<ObjectDisposedException>(() => batch1.ReadRowToken(0));

        // SourceScanPlan & non-restart rule after mid-stream failure (r-enc-link/pushdown-link-vs-local q5_LK row 2 CLng('x') -> 3464).
        var scanPlan = new SourceScanPlan(
            nativeBinding,
            proven,
            [
                new SourceProjectedField("ID", 1, VarType.I4, NativeTypes.Long, IsHiddenForIdentity: true),
                new SourceProjectedField("V", 2, VarType.Bstr, NativeTypes.Text),
                new SourceProjectedField("N", 3, VarType.Bstr, NativeTypes.Text, IsHiddenForResidual: true),
            ],
            "V = 'a'",
            ["LocalCLng(N)"],
            [intParam],
            "OrderBy(ID)");
        Assert.Contains("ID*", scanPlan.VisiblePlanText, StringComparison.Ordinal);

        var opPre = new SourceOperation(1, "SourceScan", "Table=LK");
        var execPre = new SourceScanExecutor(scanPlan, opPre, counters);
        execPre.RecordPreExecutionNoEffectRejection(SqlFailure.Open(SqlPhase.Open, "NotModelled.LinkedSource.RejectedPreExec", "rejected before cursor open"));
        Assert.True(execPre.TryFallbackToLocal(out _));

        var opMid = new SourceOperation(2, "SourceScan", "Table=LK");
        var execMid = new SourceScanExecutor(scanPlan, opMid, counters);
        execMid.BeginRemoteExecution();
        execMid.AcceptPrefixRow(row1, 32);
        execMid.RecordMidStreamFailure(SqlFailure.Ace(SqlPhase.Read, 3464, SqlMessages.DataTypeMismatch));
        Assert.Single(execMid.EmittedPrefix);
        Assert.Equal(3464, execMid.MidStreamFailure!.Number);
        Assert.False(execMid.TryFallbackToLocal(out string? restartRefusal));
        Assert.Contains("NonRestartAfterExecutionStarted", restartRefusal!, StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // T-PLAT-33: Keyless duplicate rows & source row identity (r-q-ado-misc/link-identity-duplicates, r-fix-cat-txn/link-keyless-duplicate-rows)
    // -------------------------------------------------------------------------

    [Fact]
    public void T_PLAT_33_keyless_duplicate_rows_use_source_row_identity_never_display_row_number()
    {
        // r-q-ado-misc/link-identity-duplicates & r-fix-cat-txn/link-keyless-duplicate-rows:
        // Keyless source ND(A, B) with rows (1,'x'), (2,'y'), (2,'y'), (2,'z').
        // Display row numbers cannot serve as update identity; PhysicalNativeRowId distinguishes the second (2,'y').
        Assert.False(SourceRowToken.TryCreateFromDisplayRowNumber(3, out SourceRowToken? rowNumToken, out string rowNumRefusal));
        Assert.Null(rowNumToken);
        Assert.Contains("DisplayRowNumberNotIdentity", rowNumRefusal, StringComparison.Ordinal);

        SourceRowToken empty = SourceRowToken.Empty(sourceIncarnation: 1, sessionIncarnation: 1);
        Assert.False(empty.IsUsableForUpdate(1, 1, sameRowset: true, out string? missingRefusal));
        Assert.Contains("MissingRowIdentity", missingRefusal!, StringComparison.Ordinal);

        // Rowset-only bookmark cannot survive cross-rowset or cross-session update.
        SourceRowToken rowsetBookmark = SourceRowToken.FromProviderBookmark(1, 1, BookmarkValidityDomain.RowsetOnly, [1, 0, 0, 0]);
        Assert.True(rowsetBookmark.IsUsableForUpdate(1, 1, sameRowset: true, out _));
        Assert.False(rowsetBookmark.IsUsableForUpdate(1, 1, sameRowset: false, out string? rowsetRefusal));
        Assert.Contains("RowsetBookmarkExpired", rowsetRefusal!, StringComparison.Ordinal);

        // Keyless duplicate rows (2,'y') #1 and (2,'y') #2 carry distinct physical source row identities.
        byte[] physRow2Bytes = new byte[4];
        byte[] physRow3Bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(physRow2Bytes, 1002);
        BinaryPrimitives.WriteInt32LittleEndian(physRow3Bytes, 1003);

        var origValues = new SourceOriginalValue[]
        {
            SourceOriginalValue.Int32("A", 2),
            SourceOriginalValue.Text("B", "y"),
        };

        SourceRowToken dup1 = SourceRowToken.FromPhysicalNativeRowId(10, 20, physRow2Bytes, origValues);
        SourceRowToken dup2 = SourceRowToken.FromPhysicalNativeRowId(10, 20, physRow3Bytes, origValues);
        Assert.False(dup1.OwnedIdentityBytes.Span.SequenceEqual(dup2.OwnedIdentityBytes.Span));
        Assert.True(dup2.IsUsableForUpdate(currentSourceIncarnation: 10, currentSessionIncarnation: 20, sameRowset: true, out _));

        // Source row movement / incarnation change invalidates the retained token cleanly.
        Assert.False(dup2.IsUsableForUpdate(currentSourceIncarnation: 11, currentSessionIncarnation: 20, sameRowset: true, out string? movedRefusal));
        Assert.Contains("incarnation changed", movedRefusal!, StringComparison.OrdinalIgnoreCase);

        // Original-value witness compares typed Null-aware values, not display strings.
        SourceOriginalValue nullVal = SourceOriginalValue.Null("B", VarType.Bstr, NativeTypes.Text);
        SourceOriginalValue emptyText = SourceOriginalValue.Text("B", string.Empty);
        Assert.False(nullVal.MatchesTyped(emptyText, caseInsensitiveText: true));
        Assert.True(SourceOriginalValue.Text("B", "y").MatchesTyped(SourceOriginalValue.Text("B", "Y"), caseInsensitiveText: true));
    }

    // -------------------------------------------------------------------------
    // T-PLAT-34: Mixed local+linked txn outcomes, IsolateODBCTrans, no 2PC, no lost-reply retry
    // -------------------------------------------------------------------------

    [Fact]
    public void T_PLAT_34_multi_participant_outcomes_and_IsolateODBCTrans_session_keying()
    {
        // IsolateODBCTrans session keying (r-q-ado-misc/link-session-two-workspaces-own, r-enc-link/session-two-workspaces):
        // - Native Access links isolate per Workspace regardless of IsolateODBCTrans (0 or 1).
        var nativeWs1Iso0 = new SourceSessionKey(SourceAdapterFamily.NativeAccess, "src.accdb", isolateOdbcTrans: false, "ws1", "cred-admin");
        var nativeWs2Iso0 = new SourceSessionKey(SourceAdapterFamily.NativeAccess, "src.accdb", isolateOdbcTrans: false, "ws2", "cred-admin");
        Assert.NotEqual(nativeWs1Iso0, nativeWs2Iso0);

        // - ODBC with IsolateODBCTrans = false shares across Workspaces when source + credential identity match,
        //   never pooling different credential identities, and separating when IsolateODBCTrans = true.
        var odbcWs1Iso0CredA = new SourceSessionKey(SourceAdapterFamily.Odbc, "DSN=Orders", isolateOdbcTrans: false, "ws1", "cred-alice");
        var odbcWs2Iso0CredA = new SourceSessionKey(SourceAdapterFamily.Odbc, "DSN=Orders", isolateOdbcTrans: false, "ws2", "cred-alice");
        var odbcWs2Iso0CredB = new SourceSessionKey(SourceAdapterFamily.Odbc, "DSN=Orders", isolateOdbcTrans: false, "ws2", "cred-bob");
        var odbcWs2Iso1CredA = new SourceSessionKey(SourceAdapterFamily.Odbc, "DSN=Orders", isolateOdbcTrans: true, "ws2", "cred-alice");
        Assert.Equal(odbcWs1Iso0CredA, odbcWs2Iso0CredA);
        Assert.NotEqual(odbcWs1Iso0CredA, odbcWs2Iso0CredB);
        Assert.NotEqual(odbcWs1Iso0CredA, odbcWs2Iso1CredA);

        // 1. Mixed local TransactionCoordinator + native Access linked participant: commit & rollback parity (r-q2-ado-misc/link-txn-xproc).
        using (var localTxn = new TransactionCoordinator(new LockerId(1)))
        {
            using SourceBinding nativeBinding = CreateNativeBinding();
            var ledger = new MultiParticipantOutcomeLedger(localTxn);
            ledger.EnlistParticipant("lk", nativeBinding, nativeWs1Iso0);

            Assert.True(ledger.TryBeginTransaction(out SqlFailure? beginFail));
            Assert.Null(beginFail);
            ledger.MarkSubmitted("lk", acceptedOperationId: 1001, provisionalRowsAffected: 1);
            ledger.RecordCommitSuccess("lk", rowsAffected: 1);

            MultiParticipantLedgerReceipt committed = ledger.SettleCommit();
            Assert.Equal(MultiParticipantCommitOutcome.AllCommitted, committed.OverallOutcome);
            Assert.Equal(LocalParticipantDisposition.Committed, committed.LocalDisposition);
            Assert.False(committed.IsDistributedAtomicityInferred);
            Assert.False(committed.LinkedParticipants[0].SupportsDistributedAtomicity);
        }

        // 2. Nontransactional source: local rollback does NOT declare nontransactional mutation rolled back.
        using (var localTxn2 = new TransactionCoordinator(new LockerId(2)))
        {
            using SourceBinding nonTxnOdbc = CreateConservativeOdbcBinding(supportsTransactions: false, supportsNesting: false);
            var ledger2 = new MultiParticipantOutcomeLedger(localTxn2);
            ledger2.EnlistParticipant("ext", nonTxnOdbc, odbcWs1Iso0CredA);
            Assert.True(ledger2.TryBeginTransaction(out _));
            ledger2.MarkSubmitted("ext", acceptedOperationId: 2001, provisionalRowsAffected: 3);

            MultiParticipantLedgerReceipt rolled = ledger2.RollbackAll();
            Assert.Equal(LocalParticipantDisposition.RolledBack, rolled.LocalDisposition);
            Assert.Equal(MultiParticipantCommitOutcome.PartialOrMixedOutcome, rolled.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.FailedWithKnownEffect, rolled.LinkedParticipants[0].Outcome);
            Assert.Contains("LocalRollbackCannotUndoNontransactionalSource", rolled.LinkedParticipants[0].SettlementNote!, StringComparison.Ordinal);

            // Second RollbackAll still retains FailedWithKnownEffect (never downgrades to AllRolledBack).
            MultiParticipantLedgerReceipt secondRoll = ledger2.RollbackAll();
            Assert.Equal(MultiParticipantCommitOutcome.PartialOrMixedOutcome, secondRoll.OverallOutcome);
        }

        // 3. Lost commit reply after accepted submission + disconnect: Unresolved, no retry/replay, settles only via observation.
        using (SourceBinding txnOdbc = CreateConservativeOdbcBinding(supportsTransactions: true, supportsNesting: false))
        {
            var ledger3 = new MultiParticipantOutcomeLedger();
            ledger3.EnlistParticipant("odbcB", txnOdbc, odbcWs1Iso0CredA);
            Assert.True(ledger3.TryBeginTransaction(out _));
            // Nesting restriction when ODBC participant has SupportsNesting == false (II-14 §18).
            Assert.False(ledger3.TryBeginTransaction(out SqlFailure? nestFail));
            Assert.Equal("NotModelled.LinkedSource.NestedTransactionUnsupported", nestFail!.NotModelled);

            ledger3.MarkSubmitted("odbcB", acceptedOperationId: 3001, provisionalRowsAffected: 1);
            ledger3.RecordLostReply("odbcB", "socket EOF waiting for commit reply");

            Assert.True(ledger3.HasUnresolvedParticipant);
            Assert.False(ledger3.TryRetryLostReply("odbcB", out string retryRefusal));
            Assert.Contains("NoAutomaticReplayAfterLostReply", retryRefusal, StringComparison.Ordinal);

            MultiParticipantLedgerReceipt unsettled = ledger3.SettleCommit(LocalParticipantDisposition.RolledBack);
            Assert.Equal(MultiParticipantCommitOutcome.UnresolvedRequiresObservation, unsettled.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.Unresolved, unsettled.LinkedParticipants[0].Outcome);

            Assert.True(ledger3.TrySettleUnresolvedFromObservation("odbcB", observedCommitted: true, "Verified row committed via source status query."));
            Assert.False(ledger3.HasUnresolvedParticipant);
        }

        // 4. Disconnected source cannot be declared rolled back because wrapper closed.
        using (SourceBinding discOdbc = CreateConservativeOdbcBinding(supportsTransactions: true, supportsNesting: true))
        {
            var ledger4 = new MultiParticipantOutcomeLedger();
            ledger4.EnlistParticipant("odbcD", discOdbc, odbcWs2Iso1CredA);
            Assert.True(ledger4.TryBeginTransaction(out _));
            ledger4.MarkSubmitted("odbcD", acceptedOperationId: 4001, provisionalRowsAffected: 1);
            ledger4.RecordDisconnect("odbcD", "transport disconnected during transaction");

            MultiParticipantLedgerReceipt receipt = ledger4.RollbackAll();
            Assert.Equal(MultiParticipantCommitOutcome.UnresolvedRequiresObservation, receipt.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.Unresolved, receipt.LinkedParticipants[0].Outcome);
            Assert.True(receipt.LinkedParticipants[0].IsDisconnected);

            // Post-commit disconnect preserves Succeeded (BUG-CRB-084/093); in-flight disconnect reports UnresolvedRequiresObservation.
            var ledger5 = new MultiParticipantOutcomeLedger();
            ledger5.EnlistParticipant("odbcD2", discOdbc, odbcWs2Iso1CredA);
            Assert.True(ledger5.TryBeginTransaction(out _));
            ledger5.MarkSubmitted("odbcD2", acceptedOperationId: 4002, provisionalRowsAffected: 1);
            ledger5.RecordCommitSuccess("odbcD2", 1);
            ledger5.RecordDisconnect("odbcD2", "socket closed after remote commit");
            MultiParticipantLedgerReceipt discCommit = ledger5.SettleCommit(LocalParticipantDisposition.Committed);
            Assert.Equal(MultiParticipantCommitOutcome.AllCommitted, discCommit.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.Succeeded, discCommit.LinkedParticipants[0].Outcome);
            Assert.True(discCommit.LinkedParticipants[0].IsDisconnected);

            var ledger6 = new MultiParticipantOutcomeLedger();
            ledger6.EnlistParticipant("odbcD3", discOdbc, odbcWs2Iso1CredA);
            Assert.True(ledger6.TryBeginTransaction(out _));
            ledger6.MarkSubmitted("odbcD3", acceptedOperationId: 4003, provisionalRowsAffected: 1);
            ledger6.RecordDisconnect("odbcD3", "socket closed while submitted commit in flight");
            MultiParticipantLedgerReceipt inFlightDiscCommit = ledger6.SettleCommit(LocalParticipantDisposition.Committed);
            Assert.Equal(MultiParticipantCommitOutcome.UnresolvedRequiresObservation, inFlightDiscCommit.OverallOutcome);
            Assert.Equal(SourceParticipantOutcome.Unresolved, inFlightDiscCommit.LinkedParticipants[0].Outcome);
            Assert.True(inFlightDiscCommit.LinkedParticipants[0].IsDisconnected);
        }
    }

    // -------------------------------------------------------------------------
    // T-PLAT-35: Credential redaction, revocation, BindLinkedSource lifecycle, browser/missing driver
    // -------------------------------------------------------------------------

    private sealed class StubHostAuthority(
        bool latchHeld,
        SourceCredentialLease? leaseToIssue) : ILinkedSourceHostAuthority
    {
        public string AuthorityIdentity => "test-host-authority";
        public bool IsEngineLatchHeld => latchHeld;
        public SourceCredentialLease? AcquireCredentialLease(LinkDefinition link, out SqlFailure? failure)
        {
            failure = null;
            return leaseToIssue;
        }
    }

    private sealed class StubAdapterProvider(
        SourceAdapterFamily family,
        Func<LinkDefinition, (bool Ok, SourceCapabilities? Caps, SourceSchema? Schema, SqlFailure? Fail)> resolve) : ILinkedSourceAdapterProvider
    {
        public SourceAdapterFamily Family => family;
        public string AdapterIdentity => "stub-adapter";
        public bool TryResolveAndInspectSchema(
            LinkDefinition link,
            SourceCredentialLease? credentialLease,
            out string? resolvedSourceIdentity,
            out long sourceIncarnation,
            out long sessionIncarnation,
            out SourceCapabilities? capabilities,
            out SourceSchema? schema,
            out SqlFailure? failure)
        {
            (bool ok, SourceCapabilities? caps, SourceSchema? sc, SqlFailure? fail) = resolve(link);
            resolvedSourceIdentity = ok ? link.ParsedConnect.DatabasePath ?? link.LocalTableName : null;
            sourceIncarnation = 1;
            sessionIncarnation = 1;
            capabilities = caps;
            schema = sc;
            failure = fail;
            return ok;
        }
    }

    [Fact]
    public void T_PLAT_35_credential_revocation_bind_lifecycle_and_browser_missing_driver_refusals()
    {
        // Credential redaction & revocation: blocks new admission while accepted operations keep settlement grant.
        using var lease = new SourceCredentialLease(99, "host-auth", "cred-sa", secretMaterial: "SuperSecretPwd99!");
        Assert.DoesNotContain("SuperSecretPwd99!", lease.ToDiagnosticString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", lease.ToDiagnosticString(), StringComparison.Ordinal);

        Assert.True(lease.TryAdmitNewOperation(out SourceSettlementGrant? acceptedGrant, out _));
        Assert.NotNull(acceptedGrant);
        Assert.False(acceptedGrant!.Settled);

        lease.Revoke();
        Assert.False(lease.TryAdmitNewOperation(out _, out string? revokedReason));
        Assert.Equal("CredentialRevoked", revokedReason);

        var link = new LinkDefinition("host.accdb", -2147483647, "LKP", ";DATABASE=src.accdb;PWD=SuperSecretPwd99!", "SRC");
        LinkedSourceAdmissionResult revokedAdmission = LinkedSourceRouteAdmission.Admit(
            link,
            SourceCapabilities.NativeAccess(),
            lease,
            HostTransportEnvironment.DesktopNative);
        Assert.False(revokedAdmission.Admitted);
        Assert.Equal("NotModelled.LinkedSource.CredentialRevoked", revokedAdmission.Failure!.NotModelled);

        // Accepted operation still holds its settlement grant until drained/settled.
        var acceptedOp = new SourceOperation(77, "LvUpdate", link.ParsedConnect.ToRedactedDiagnostic(), acceptedGrant);
        acceptedOp.MarkSucceeded(1);
        Assert.True(acceptedGrant.Settled);

        // Browser wasm32 without host broker -> truthful NotSupported / BrowserBrokerRequired.
        LinkedSourceAdmissionResult browserRefusal = LinkedSourceRouteAdmission.Admit(
            link,
            SourceCapabilities.ConservativeOdbc(),
            credentialLease: null,
            HostTransportEnvironment.BrowserWasm32);
        Assert.False(browserRefusal.Admitted);
        Assert.True(browserRefusal.IsUnsupportedCapability);
        Assert.Equal("NotModelled.LinkedSource.BrowserBrokerRequired", browserRefusal.Failure!.NotModelled);
        Assert.IsType<NotSupportedException>(browserRefusal.ToNotSupportedException());

        // Missing desktop driver -> truthful MissingDriver NotSupported.
        SourceCapabilities missingDriverCaps = SourceCapabilities.Unavailable(
            SourceAdapterFamily.Odbc,
            SourceAdapterAvailability.MissingDriver,
            "ODBC Driver 18 not installed.");
        LinkedSourceAdmissionResult missingDriver = LinkedSourceRouteAdmission.Admit(
            link,
            missingDriverCaps,
            credentialLease: null,
            HostTransportEnvironment.DesktopWithOdbc);
        Assert.False(missingDriver.Admitted);
        Assert.True(missingDriver.IsUnsupportedCapability);
        Assert.Equal("NotModelled.LinkedSource.MissingDriver", missingDriver.Failure!.NotModelled);
        Assert.IsType<NotSupportedException>(missingDriver.ToNotSupportedException());

        // DesktopNative refuses ODBC routes when host environment lacks ODBC transport (II-14 §18, T-PLAT-35).
        LinkedSourceAdmissionResult odbcInNativeEnv = LinkedSourceRouteAdmission.Admit(
            link,
            SourceCapabilities.ConservativeOdbc(),
            credentialLease: null,
            HostTransportEnvironment.DesktopNative);
        Assert.False(odbcInNativeEnv.Admitted);
        Assert.True(odbcInNativeEnv.IsUnsupportedCapability);
        Assert.Equal("NotModelled.LinkedSource.OdbcRequiresDesktopWithOdbc", odbcInNativeEnv.Failure!.NotModelled);

        // SourceRowToken rejects empty identity arrays cleanly; SourceOriginalValue equates -0.0 and +0.0.
        Assert.Throws<ArgumentException>(() => SourceRowToken.FromStableKey(1, 1, Array.Empty<byte>()));
        var negZero = new SourceOriginalValue("Amount", VarType.R8, NativeTypes.Double, false, 0, -0.0d, null, default);
        var posZero = new SourceOriginalValue("Amount", VarType.R8, NativeTypes.Double, false, 0, +0.0d, null, default);
        Assert.True(negZero.MatchesTyped(posZero, caseInsensitiveText: false));

        // BindLinkedSource lifecycle: latch held refuses before calling provider; failed relink keeps prior binding intact.
        using SourceBinding priorBinding = CreateNativeBinding();
        var latchRequest = new BindLinkedSourceRequest(
            OperationId: 500,
            Definition: link,
            HostAuthority: new StubHostAuthority(latchHeld: true, leaseToIssue: null),
            AdapterProvider: new StubAdapterProvider(SourceAdapterFamily.NativeAccess, _ => throw new InvalidOperationException("Must not call provider under latch")),
            ReadCurrentDefinitionGeneration: () => link.DefinitionGeneration,
            ExistingBinding: priorBinding);
        BindLinkedSourceOutcome latchOutcome = LinkedSourceBinder.BindLinkedSource(latchRequest);
        Assert.False(latchOutcome.Succeeded);
        Assert.Equal("NotModelled.LinkedSource.LatchHeldAcrossExternalBind", latchOutcome.Failure!.NotModelled);
        Assert.Same(priorBinding, latchOutcome.RetainedPriorBinding);

        // 'garbage' Connect fails 3170 and preserves prior binding (r-enc-link/relink-bad-targets).
        LinkDefinition garbageLink = link.WithConnect("garbage");
        BindLinkedSourceOutcome garbageOutcome = LinkedSourceBinder.BindLinkedSource(new BindLinkedSourceRequest(
            OperationId: 501,
            Definition: garbageLink,
            HostAuthority: new StubHostAuthority(latchHeld: false, leaseToIssue: null),
            AdapterProvider: new StubAdapterProvider(SourceAdapterFamily.NativeAccess, _ => (true, SourceCapabilities.NativeAccess(), SrcSchema, null)),
            ReadCurrentDefinitionGeneration: () => garbageLink.DefinitionGeneration,
            ExistingBinding: priorBinding));
        Assert.False(garbageOutcome.Succeeded);
        Assert.Equal(3170, garbageOutcome.Failure!.Number);
        Assert.Same(priorBinding, garbageOutcome.RetainedPriorBinding);

        // Concurrent definition change before install releases candidate cleanly and refuses stale install.
        using var freshLease = new SourceCredentialLease(100, "host-auth", "cred-ok", "secret1");
        long observedDefGen = link.DefinitionGeneration;
        BindLinkedSourceOutcome staleInstall = LinkedSourceBinder.BindLinkedSource(new BindLinkedSourceRequest(
            OperationId: 502,
            Definition: link,
            HostAuthority: new StubHostAuthority(latchHeld: false, leaseToIssue: freshLease),
            AdapterProvider: new StubAdapterProvider(SourceAdapterFamily.NativeAccess, _ =>
            {
                observedDefGen++; // simulate concurrent RefreshLink before install
                return (true, SourceCapabilities.NativeAccess(), SrcSchema, null);
            }),
            ReadCurrentDefinitionGeneration: () => observedDefGen,
            ExistingBinding: priorBinding));
        Assert.False(staleInstall.Succeeded);
        Assert.Null(staleInstall.InstalledBinding);
        Assert.True(freshLease.IsDisposed);
        Assert.Same(priorBinding, staleInstall.RetainedPriorBinding);
    }

    // -------------------------------------------------------------------------
    // T-PLAT-36: Mid-stream LV fetch/update cancel retains accepted receipt & blocks replay
    // -------------------------------------------------------------------------

    [Fact]
    public void T_PLAT_36_cancelled_lv_fetch_or_update_retains_session_until_drain_and_blocks_replay()
    {
        using var lease = new SourceCredentialLease(700, "host-auth", "cred-lv", "secret1");
        Assert.True(lease.TryAdmitNewOperation(out SourceSettlementGrant? grant, out _));

        var op = new SourceOperation(9001, "LvUpdate", "Table=LK;Column=M", grant);
        var lvOp = new CancellableSourceOperation(op, "src.accdb#SRC", isWriteMutation: true);

        lvOp.BeginLvStream();
        lvOp.RecordAcceptedLvEffect(bytesTransferred: 4096, chunksAccepted: 2, externalMutationIdentity: "lv-chain-page-42");

        // Caller cancels mid-stream after partial external effect; host also revokes credential concurrently.
        lvOp.RequestCancel("caller canceled long-value update");
        lease.Revoke();

        // Late draining progress after cancel does not clear CanceledRetainingReceipt.
        lvOp.RecordAcceptedLvEffect(bytesTransferred: 512, chunksAccepted: 3, externalMutationIdentity: "lv-chain-page-42");

        // Session is NOT disposed on cancel; receipt survives and replay is blocked.
        Assert.True(lvOp.CancellationRequested);
        Assert.True(lvOp.SessionRetained);
        Assert.False(lvOp.IsDrained);
        Assert.Equal(SourceLvStreamState.CanceledRetainingReceipt, lvOp.LvState);
        Assert.NotNull(lvOp.RetainedLvReceipt);
        Assert.Equal(4608, lvOp.RetainedLvReceipt!.BytesTransferred);
        Assert.Equal(3, lvOp.RetainedLvReceipt.ChunksAccepted);
        Assert.Equal("lv-chain-page-42", lvOp.RetainedLvReceipt.ExternalMutationIdentity);
        Assert.True(lvOp.IsReplayBlocked);

        Assert.False(lvOp.TryPrepareReplay(out string? replayRefusal));
        Assert.Contains("ReplayBlockedAfterExternalEffect", replayRefusal!, StringComparison.Ordinal);

        // Drain completes cleanly outside latches and settles the retained grant despite lease revocation.
        Assert.False(lvOp.DrainAndRelease(externalDrainCompleted: false));
        Assert.True(lvOp.SessionRetained);
        Assert.True(lvOp.DrainAndRelease(externalDrainCompleted: true));
        Assert.False(lvOp.SessionRetained);
        Assert.True(lvOp.IsDrained);
        Assert.True(grant!.Settled);
    }

    [Fact]
    public void BUG_CRB_101_order_by_pushdown_checks_and_source_batch_bounds_guards()
    {
        ExpressionContext ctx = QueryContext();
        using SourceBinding nativeBinding = CreateNativeBinding(capGen: 7, schemaGen: 3, defGen: 5);
        using SourceBinding odbcBinding = CreateConservativeOdbcBinding(capGen: 7, schemaGen: 3);

        // 1. OrderBy with domain function, conversion (CStr), scalar subquery, or unsupported native type refuses pushdown.
        using ExpressionSyntax domOrder = ExpressionSyntax.Parse("DCount('*', 'SRC')");
        CandidateProof domOrderProof = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor(
                "OrderDomain",
                ctx,
                OrderBy: [new OrderKeyDemand(domOrder.Root, null, Descending: false, "DCount('*', 'SRC')")]),
            nativeBinding);
        Assert.False(domOrderProof.IsDelegated);
        Assert.Contains(PushdownDiscriminator.HostFunctionNonDelegable, domOrderProof.RejectedDiscriminators);

        using ExpressionSyntax cstrOrder = ExpressionSyntax.Parse("CStr(ID)");
        CandidateProof cstrOrderProof = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor(
                "OrderConv",
                ctx,
                OrderBy: [new OrderKeyDemand(cstrOrder.Root, null, Descending: false, "CStr(ID)")]),
            odbcBinding);
        Assert.False(cstrOrderProof.IsDelegated);
        Assert.Contains(PushdownDiscriminator.TextConversionLocaleOrPrecision, cstrOrderProof.RejectedDiscriminators);

        var subqOrderNode = new SyntaxNode { Kind = SyntaxKind.Subquery };
        CandidateProof subqOrderProof = PushdownEquivalenceChecker.Evaluate(
            new DemandDescriptor(
                "OrderSubq",
                ctx,
                OrderBy: [new OrderKeyDemand(subqOrderNode, null, Descending: false, "(SELECT COUNT(*) FROM SRC)")]),
            nativeBinding);
        Assert.False(subqOrderProof.IsDelegated);
        Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, subqOrderProof.RejectedDiscriminators);

        SourceCapabilities baseCaps = SourceCapabilities.NativeAccess(7, "1033/1", ansi92Like: false, conversionLcid: 1033);
        var restrictedCaps = baseCaps with
        {
            Filter = baseCaps.Filter with { SupportedNativeTypes = new HashSet<byte> { NativeTypes.Long } },
        };
        const string rEncLinkLinkedSha = "71871f1208eafe91bc87a34e249585fe670567ff3718d44f829471df00e2e70e";
        var sqlDb = new SqlFixture(rEncLinkLinkedSha);
        using var noDoubleBinding = new SourceBinding(
            bindingGeneration: 1,
            SourceAdapterFamily.NativeAccess,
            "native-access-adapter",
            "src.accdb#SRC",
            sourceIncarnation: 10,
            sessionIncarnation: 20,
            definitionGeneration: 5,
            restrictedCaps with
            {
                Scan = restrictedCaps.Scan with
                {
                    SupportedSortCollations = [sqlDb.Context.SortOrderIdentity ?? "1033/1"],
                },
                Filter = restrictedCaps.Filter with
                {
                    ComparisonCollationIdentity = sqlDb.Context.SortOrderIdentity ?? "1033/1",
                },
            },
            SchemaWithGen(3));
        using (BoundSelect? orderTextSelect = BoundSelect.Prepare("SELECT ID FROM L ORDER BY V", sqlDb, out SqlFailure? selFail))
        {
            Assert.Null(selFail);
            CandidateProof typedTextOrderProof = PushdownEquivalenceChecker.EvaluateSelect(orderTextSelect!, noDoubleBinding);
            Assert.False(typedTextOrderProof.IsDelegated);
            Assert.Contains(PushdownDiscriminator.UnsupportedSourceCapability, typedTextOrderProof.RejectedDiscriminators);
        }

        // 2. SourceBatchOwner / SourceBatchLease bounds & disposed/generation-0 guards.
        var counters = new SourceCostCounters();
        using var batchOwner = new SourceBatchOwner(maxBatchRows: 2, maxBatchBytes: 512, budget: new SqlExecutionBudget(1024));
        var row = new SourceBatchRow(
            SourceRowToken.FromStableKey(1, 1, BitConverter.GetBytes(1)),
            [new SourceEncodedCell(0, VarType.I4, false, 1, 0, null, 4)]);
        Assert.True(batchOwner.TryLoadNextBatch([row], 16, counters, out SourceBatchLease? lease, out _));
        Assert.Throws<ObjectDisposedException>(() => lease!.DemandField(-1, 0, counters));
        Assert.Throws<ObjectDisposedException>(() => lease!.DemandField(1, 0, counters));
        Assert.Throws<ObjectDisposedException>(() => lease!.DemandField(0, -1, counters));
        Assert.Throws<ObjectDisposedException>(() => lease!.DemandField(0, 1, counters));
        Assert.Throws<ObjectDisposedException>(() => lease!.ReadRowToken(1));

        batchOwner.Dispose();
        Assert.False(lease!.IsLive);
        Assert.Throws<ObjectDisposedException>(() => lease.DemandField(0, 0, counters));
    }
}
