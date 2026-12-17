using System.Runtime.InteropServices;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 131 Track 1 regression tests for <c>CalcDb.Sql</c> review safety items:
/// <list type="bullet">
///   <item><c>BUG-REV-031</c>: <see cref="QueryDefinitionCompiler"/> <c>DISTINCT</c>/<c>DISTINCTROW</c> + <c>TOP</c>
///     (<c>evidence/r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb/r-q73-q3.a1.json</c>
///     <c>QGroupTop</c>) and <c>[ODBC;...].T</c> <c>ExternalConnect</c> refusal.</item>
///   <item><c>BUG-REV-032</c>: <see cref="SqlParser"/> <c>Source</c>/<c>Primary</c> error-path <see cref="SubquerySource"/> disposal.</item>
///   <item><c>BUG-REV-038</c>: <see cref="BoundSelect.OuterScopeChain.TryResolve"/> outer <c>Binary</c>/<c>GUID</c> and failure propagation without bogus <c>3061</c>.</item>
///   <item><c>BUG-REV-044</c>: <see cref="SelectCursor"/> width-exact <see cref="NativeVariant"/> <c>Same</c> comparison.</item>
///   <item><c>BUG-REV-047</c>: <see cref="TempCodecContext"/> <c>MaxChunkBytes</c> decoupling, <c>RegisterExistingChunkFile</c> refcounting, and <see cref="SortMergeCursor"/> <c>retireRunsOnDispose</c>.</item>
///   <item><c>BUG-REV-048</c>: <see cref="AggregateStateCodec.TryEncode"/> frame-cap rollback and <see cref="SpillableAggregateStore.TryDrainInKeyOrder"/> disposed/canceled guards.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave131SqlRevSafetyTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string CxAttachAccdbSha = "971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485";
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static DatabaseCollation GeneralCollation => DatabaseCollation.For(new TextSortOrder(1033, 0, 1))!;

    // =================================================================================================================
    // BUG-REV-031: QueryDefinitionCompiler predicate + TOP and ExternalConnect safety
    // =================================================================================================================

    [Fact]
    public void QueryDefinitionCompiler_DistinctRow_Top_matches_r_q73_q3_QGroupTop_and_roundtrips()
    {
        // evidence/r-q73-lab-ready-gate/querysql-attr4-aliases-multijoin-groupby-params-accdb/r-q73-q3.a1.json (call 25, QGroupTop)
        byte[] aceClosed = ReadSnapshot(
            Path.Combine("r-q73-lab-ready-gate", "querysql-attr4-aliases-multijoin-groupby-params-accdb"),
            "after-qdefs-close");
        QueryCatalog aceCat = ReadQueries(aceClosed);
        SavedQuery aceQuery = aceCat.Queries.Single(static q => q.Name.Equals("QGroupTop", StringComparison.OrdinalIgnoreCase));

        const string sql = "SELECT DISTINCTROW TOP 5 a.Bid, b.Cid, Sum(a.Qty) AS TotalQty, Count(*) AS Cnt FROM A AS a INNER JOIN B AS b ON a.Bid = b.ID GROUP BY a.Bid, b.Cid ORDER BY a.Bid";
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.True(compiled.Succeeded, compiled.Failure?.ToString());
        Assert.Equal(aceQuery.Family, compiled.Family);
        AssertRowsEqual(aceQuery.Rows, compiled.Rows!);

        // Round-trip through SchemaWriter + QuerySql.Render and verify exact ACE SQL text.
        byte[] emptyAccdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using var db = new WritableSqlFixture(emptyAccdb);
        SchemaWriter writer = db.OpenSchemaWriter(out _)!;
        SchemaOutcome outcome = writer.CreateQueryDef(
            db.Workspace,
            new CreateQueryDefRequest("QGroupTop", compiled.Family, compiled.Rows!),
            0x40E6A2B93C4A6224UL,
            0x40E6A2B93C4A6224UL,
            out _);
        Assert.True(outcome.Succeeded, outcome.Refused?.NotWritten ?? $"{outcome.Accepted.Open}: {outcome.Accepted.Detail}");
        db.OnSchemaPublished(outcome.ExtentPages);

        QueryCatalog roundTrippedCat = ReadQueries(db.Image.Snapshot());
        SavedQuery saved = roundTrippedCat.Queries.Single(static q => q.Name == "QGroupTop");
        RenderedSql rendered = QuerySql.Render(saved);
        Assert.Null(rendered.NotModelled);
        Assert.Equal(
            "SELECT DISTINCTROW TOP 5 a.Bid, b.Cid, Sum(a.Qty) AS TotalQty, Count(*) AS Cnt\r\nFROM A AS a INNER JOIN B AS b ON a.Bid = b.ID\r\nGROUP BY a.Bid, b.Cid\r\nORDER BY a.Bid;\r\n",
            rendered.Text);
    }

    [Theory]
    [InlineData("SELECT DISTINCT TOP 5 A FROM T", "NotModelled.QueryDefPredicateWithTop")]
    [InlineData("SELECT DISTINCT TOP 50 PERCENT A FROM T", "NotModelled.QueryDefPredicateWithTop")]
    [InlineData("SELECT DISTINCTROW TOP 50 PERCENT A FROM T", "NotModelled.QueryDefPredicateWithTop")]
    [InlineData("SELECT A FROM [ODBC;DSN=X].T", "NotModelled.QueryDefExternalSource")]
    [InlineData("SELECT e.A FROM [ODBC;DSN=X].T AS e INNER JOIN U ON e.A = U.A", "NotModelled.QueryDefExternalSource")]
    [InlineData("SELECT * FROM [ODBC;DSN=X].T", "NotModelled.QueryDefExternalSource")]
    [InlineData("SELECT * FROM [ODBC;DSN=X].T AS e", "NotModelled.QueryDefExternalSource")]
    [InlineData("SELECT A INTO Dst FROM [ODBC;DSN=X].T", "NotModelled.QueryDefExternalSource")]
    [InlineData("INSERT INTO Dst (A) SELECT A FROM [ODBC;DSN=X].T", "NotModelled.QueryDefExternalSource")]
    [InlineData("SELECT A FROM [ODBC;DSN=X].T UNION SELECT A FROM U", "NotModelled.QueryDefExternalSource")]
    [InlineData("SELECT A FROM U UNION SELECT A FROM [ODBC;DSN=X].T", "NotModelled.QueryDefExternalSource")]
    [InlineData("TRANSFORM Count(A) SELECT A FROM [ODBC;DSN=X].T GROUP BY A PIVOT B", "NotModelled.QueryDefExternalSource")]
    public void QueryDefinitionCompiler_refuses_unrecorded_predicate_with_top_and_external_from_sources(
        string sql,
        string expectedNotModelled)
    {
        QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile(sql);
        Assert.False(compiled.Succeeded, $"Expected refusal {expectedNotModelled} for: {sql}");
        Assert.NotNull(compiled.Failure);
        Assert.Equal(expectedNotModelled, compiled.Failure!.NotModelled);
    }

    // =================================================================================================================
    // BUG-REV-032: SqlParser Source/Primary SubquerySource BSTR disposal on error paths
    // =================================================================================================================

    [Theory]
    [InlineData("SELECT * FROM (SELECT 'left-bstr' AS x FROM T) AS a INNER JOIN", 3131)]
    [InlineData("SELECT * FROM (SELECT 'left-bstr' AS x FROM T) AS a INNER JOIN (SELECT 'right-bstr' AS y FROM U) AS b WHERE 1 = 1", 3131)]
    [InlineData("SELECT * FROM (SELECT 'left-bstr' AS x FROM T) AS a INNER JOIN (SELECT 'right-bstr' AS y FROM U) AS b ON (", 3075)]
    [InlineData("SELECT * FROM (SELECT 'left-bstr' AS x FROM T) AS a INNER JOIN (SELECT 'mid-bstr' AS y FROM U) AS b ON a.x = b.y INNER JOIN (SELECT 'right-bstr' AS z FROM V) AS c ON b.y = c.z", 3075)]
    [InlineData("SELECT * FROM ((SELECT 'paren-bstr' AS x FROM T) AS a INNER JOIN (SELECT 'rhs-bstr' AS y FROM U) AS b ON a.x = b.y", 3131)]
    public void SqlParser_disposes_subquery_sources_on_from_and_join_parse_errors(string sql, int expectedAceError)
    {
        for (int iter = 0; iter < 16; iter++)
        {
            using SelectSyntax? parsed = SqlParser.Parse(sql, out SqlFailure? failure);
            Assert.Null(parsed);
            Assert.NotNull(failure);
            Assert.Equal(expectedAceError, failure!.Number);
        }
    }

    [Fact]
    public void SelectSyntax_DisposeSource_recursively_disposes_nested_subquery_fragments()
    {
        using SelectSyntax? left = SqlParser.Parse("SELECT 'alpha' AS x FROM T", out SqlFailure? lf);
        using SelectSyntax? right = SqlParser.Parse("SELECT 'beta' AS y FROM U", out SqlFailure? rf);
        Assert.NotNull(left);
        Assert.NotNull(right);
        Assert.Null(lf);
        Assert.Null(rf);
        Assert.NotEmpty(left!.Fragments);
        Assert.NotEmpty(right!.Fragments);

        using SelectSyntax? onHost = SqlParser.Parse("SELECT 1 FROM T WHERE 1 = 1", out _);
        Assert.NotNull(onHost);
        var join = new JoinSource(
            JoinKind.Inner,
            new SubquerySource(left, "a", 0),
            new SubquerySource(right, "b", 1),
            onHost!.Where!,
            0);

        SelectSyntax.DisposeSource(join);
        Assert.Empty(left.Fragments);
        Assert.Empty(right.Fragments);
    }

    // =================================================================================================================
    // BUG-REV-038: OuterScopeChain.TryResolve Binary/GUID & failure propagation without bogus 3061
    // =================================================================================================================

    [Fact]
    public void OuterScopeChain_resolves_correlated_binary_and_guid_and_propagates_bind_failures_without_3061()
    {
        byte[] emptyAccdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using var db = new WritableSqlFixture(emptyAccdb);

        ExecuteDdlOrAction(db, "CREATE TABLE OuterT (ID LONG CONSTRAINT PK_OuterT PRIMARY KEY, B BINARY(4), G GUID)");
        ExecuteDdlOrAction(db, "CREATE TABLE InnerT (ID LONG CONSTRAINT PK_InnerT PRIMARY KEY)");
        ExecuteDdlOrAction(db, "INSERT INTO InnerT (ID) VALUES (1)");
        ExecuteDdlOrAction(db, "INSERT INTO OuterT (ID, B, G) VALUES (1, 0x01020304, {guid {11111111-1111-1111-1111-111111111111}})");
        ExecuteDdlOrAction(db, "INSERT INTO OuterT (ID, B, G) VALUES (2, NULL, {guid {22222222-2222-2222-2222-222222222222}})");

        // 1. Correlated outer Binary column in IS NOT NULL binds with AllowBareBinary (zero parameters) and filters rows accurately.
        using (BoundSelect? binPlan = BoundSelect.Prepare(
            "SELECT OuterT.ID FROM OuterT WHERE EXISTS (SELECT 1 FROM InnerT WHERE OuterT.B IS NOT NULL) ORDER BY OuterT.ID",
            db,
            out SqlFailure? binFail))
        {
            Assert.True(binPlan is not null, binFail?.ToString());
            Assert.Empty(binPlan!.Parameters);
            using SelectCursor? cur = SelectCursor.Open(binPlan, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.True(cur is not null, openFail?.ToString());
            var ids = new List<int>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? valFail), valFail?.ToString());
                ids.Add((int)v.Int64);
            }
            Assert.Equal([1], ids);
        }

        // 2. Correlated outer Binary column in an unsupported comparison refuses NotModelled.FieldType (never implicit parameter 3061).
        using (BoundSelect? binCmpPlan = BoundSelect.Prepare(
            "SELECT OuterT.ID FROM OuterT WHERE EXISTS (SELECT 1 FROM InnerT WHERE OuterT.B = 'x')",
            db,
            out SqlFailure? binCmpFail))
        {
            Assert.Null(binCmpPlan);
            Assert.NotNull(binCmpFail);
            Assert.Equal("NotModelled.FieldType", binCmpFail!.NotModelled);
        }

        // 3. Correlated outer GUID column in WHERE equality with GUID literal binds with AllowBareGuid (zero parameters) and matches row 1.
        using (BoundSelect? guidEqPlan = BoundSelect.Prepare(
            "SELECT OuterT.ID FROM OuterT WHERE EXISTS (SELECT 1 FROM InnerT WHERE OuterT.G = {guid {11111111-1111-1111-1111-111111111111}}) ORDER BY OuterT.ID",
            db,
            out SqlFailure? guidEqFail))
        {
            Assert.True(guidEqPlan is not null, guidEqFail?.ToString());
            Assert.Empty(guidEqPlan!.Parameters);
            using SelectCursor? cur = SelectCursor.Open(guidEqPlan, db, ResultKind.Snapshot, out SqlFailure? openFail);
            Assert.True(cur is not null, openFail?.ToString());
            var ids = new List<int>();
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? valFail), valFail?.ToString());
                ids.Add((int)v.Int64);
            }
            Assert.Equal([1], ids);
        }

        // 4. Correlated outer GUID column in IS NOT NULL refuses honestly with NotModelled.FieldType (never bogus 3061 parameter).
        using (BoundSelect? guidNullPlan = BoundSelect.Prepare(
            "SELECT OuterT.ID FROM OuterT WHERE EXISTS (SELECT 1 FROM InnerT WHERE OuterT.G IS NOT NULL)",
            db,
            out SqlFailure? guidNullFail))
        {
            Assert.Null(guidNullPlan);
            Assert.NotNull(guidNullFail);
            Assert.Equal("NotModelled.FieldType", guidNullFail!.NotModelled);
        }

        // 5. Correlated outer Complex column whose bind fails even with allowBareBinary/allowBareGuid propagates NotModelled.FieldType (never 3061).
        byte[] cxBytes = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(CxAttachAccdbSha);
        using var cxDb = new WritableSqlFixture(cxBytes);
        CatalogSnapshot cxCat = CatalogBootstrap.Open(cxDb.Cache, D, cxDb.PageCount, out _, readProperties: true)!;
        string? cxTable = null;
        string? cxCol = null;
        string? refTable = null;
        foreach (CatalogEntry entry in cxCat.Entries)
        {
            if (entry.Type != 1 || entry.Name.StartsWith("MSys", StringComparison.OrdinalIgnoreCase) || entry.Name.StartsWith("f_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            refTable ??= entry.Name;
            if (cxTable is null && cxDb.Table(entry.Name) is { } td)
            {
                ColumnDescriptor? c = td.Columns.FirstOrDefault(static col => col.TypeCode == NativeTypes.Complex);
                if (c is not null)
                {
                    cxTable = entry.Name;
                    cxCol = c.Name;
                }
            }
        }
        Assert.NotNull(cxTable);
        Assert.NotNull(cxCol);
        Assert.NotNull(refTable);
        using BoundSelect? cxPlan = BoundSelect.Prepare(
            $"SELECT [{cxTable}].ID FROM [{cxTable}] WHERE EXISTS (SELECT 1 FROM [{refTable}] WHERE [{cxTable}].[{cxCol}] IS NOT NULL)",
            cxDb,
            out SqlFailure? cxFail);
        Assert.Null(cxPlan);
        Assert.NotNull(cxFail);
        Assert.Equal("NotModelled.FieldType", cxFail!.NotModelled);

        // 6. Gate 4 F-2: when TreatAliasesAsParameters is true (ORDER BY), a SELECT alias sharing a name with an
        // unbindable outer column must surface the outer failure (NotModelled.FieldType), not NotModelled.AliasReference.
        using BoundSelect? aliasMaskPlan = BoundSelect.Prepare(
            $"SELECT [{cxTable}].ID FROM [{cxTable}] WHERE EXISTS (SELECT 1 AS [{cxCol}] FROM [{refTable}] ORDER BY [{cxCol}])",
            cxDb,
            out SqlFailure? aliasMaskFail);
        Assert.Null(aliasMaskPlan);
        Assert.NotNull(aliasMaskFail);
        Assert.Equal("NotModelled.FieldType", aliasMaskFail!.NotModelled);
    }

    // =================================================================================================================
    // BUG-REV-044: SelectCursor width-exact NativeVariant Same() comparison
    // =================================================================================================================

    [Fact]
    public void SelectCursor_AreVariantsSame_compares_width_exact_scalars_ignoring_unused_bits_and_reserved_words()
    {
        // VT_BOOL: 0x0000_0000_0000_FFFF (TempRecordCodec) vs 0xFFFF_FFFF_FFFF_FFFF (-1L) with dirty reserved words.
        var boolZeroExt = new NativeVariant { Vt = (ushort)VarType.Bool, Reserved1 = 0x1234, Reserved2 = 0x5678, Reserved3 = 0x9ABC, Int64 = 0x0000_0000_0000_FFFFL };
        var boolSignExt = new NativeVariant { Vt = (ushort)VarType.Bool, Reserved1 = 0, Reserved2 = 0, Reserved3 = 0, Int64 = -1L };
        var boolFalse = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0x1234_5678_9ABC_0000L };
        Assert.True(SelectCursor.AreVariantsSame(boolZeroExt, boolSignExt));
        Assert.False(SelectCursor.AreVariantsSame(boolZeroExt, boolFalse));

        // VT_UI1 / VT_I2 / VT_I4 / VT_R4: ignore upper bits and reserved words.
        var ui1A = new NativeVariant { Vt = (ushort)VarType.UI1, Reserved1 = 7, Int64 = 0x00FF_0000_0000_002AL };
        var ui1B = new NativeVariant { Vt = (ushort)VarType.UI1, Reserved2 = 9, Int64 = 0x2AL };
        var ui1C = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 0x2BL };
        Assert.True(SelectCursor.AreVariantsSame(ui1A, ui1B));
        Assert.False(SelectCursor.AreVariantsSame(ui1A, ui1C));

        var i2A = new NativeVariant { Vt = (ushort)VarType.I2, Reserved1 = 1, Int64 = 0x0000_0000_0000_FF9CL };
        var i2B = new NativeVariant { Vt = (ushort)VarType.I2, Reserved3 = 2, Int64 = -100L };
        Assert.True(SelectCursor.AreVariantsSame(i2A, i2B));

        var i4A = new NativeVariant { Vt = (ushort)VarType.I4, Reserved1 = 3, Int64 = 0x0000_0000_FFFF_FFEAL };
        var i4B = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = -22L };
        Assert.True(SelectCursor.AreVariantsSame(i4A, i4B));

        int fBits = BitConverter.SingleToInt32Bits(3.5f);
        var r4A = new NativeVariant { Vt = (ushort)VarType.R4, Reserved2 = 5, Int64 = unchecked((uint)fBits) | (0x7FFF_0000L << 32) };
        var r4B = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = unchecked((uint)fBits) };
        Assert.True(SelectCursor.AreVariantsSame(r4A, r4B));

        // VT_I8 / VT_CY / VT_R8 / VT_DATE: ignore Reserved1..3, compare exact 64 bits.
        var r8A = new NativeVariant { Vt = (ushort)VarType.R8, Reserved1 = 0xAAAA, Double = 12.25 };
        var r8B = new NativeVariant { Vt = (ushort)VarType.R8, Reserved3 = 0xBBBB, Double = 12.25 };
        Assert.True(SelectCursor.AreVariantsSame(r8A, r8B));

        // VT_NULL / VT_EMPTY: ignore payload and reserved words.
        var nullA = new NativeVariant { Vt = (ushort)VarType.Null, Reserved1 = 1, Int64 = 12345 };
        var nullB = new NativeVariant { Vt = (ushort)VarType.Null, Reserved2 = 2, Int64 = 0 };
        Assert.True(SelectCursor.AreVariantsSame(nullA, nullB));

        // VT_DECIMAL: compare exact (Scale, Negative, High32, Low64) ignoring trailing Pointer2.
        NativeVariant decA = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(1.0m));
        NativeVariant decB = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(1.0m));
        decA.Pointer2 = 0x12345678;
        decB.Pointer2 = 0;
        NativeVariant decDiffScale = OwnedVariant.DecimalCell(DecimalValue.FromDecimal(1.00m));
        Assert.True(SelectCursor.AreVariantsSame(decA, decB));
        Assert.False(SelectCursor.AreVariantsSame(decA, decDiffScale));

        // Gate 4 F-3: odd-byte-length BSTRs compare exact bytes, VT_UNKNOWN/VT_DISPATCH ignore Reserved1..3,
        // and multi-dimensional VT_ARRAY|VT_UI1 does not throw.
        using OwnedVariant oddA = OwnedVariant.FromBstrBytes([(byte)'a']);
        using OwnedVariant oddB = OwnedVariant.FromBstrBytes([(byte)'b']);
        using OwnedVariant oddA2 = OwnedVariant.FromBstrBytes([(byte)'a']);
        Assert.False(SelectCursor.AreVariantsSame(*oddA.Pointer, *oddB.Pointer));
        Assert.True(SelectCursor.AreVariantsSame(*oddA.Pointer, *oddA2.Pointer));

        var unkA = new NativeVariant { Vt = (ushort)VarType.Unknown, Reserved1 = 0x1111, Pointer = 0x1234 };
        var unkB = new NativeVariant { Vt = (ushort)VarType.Unknown, Reserved2 = 0x2222, Pointer = 0x1234 };
        var unkC = new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = 0x5678 };
        Assert.True(SelectCursor.AreVariantsSame(unkA, unkB));
        Assert.False(SelectCursor.AreVariantsSame(unkA, unkC));

        nint arr2dA = SafeArrays.Create(VarType.UI1, (0, 2), (0, 2));
        nint arr2dB = SafeArrays.Create(VarType.UI1, (0, 2), (0, 2));
        using OwnedVariant own2dA = OwnedVariant.TakeArray(arr2dA, VarType.UI1);
        using OwnedVariant own2dB = OwnedVariant.TakeArray(arr2dB, VarType.UI1);
        Assert.True(SelectCursor.AreVariantsSame(*own2dA.Pointer, *own2dA.Pointer));
        Assert.False(SelectCursor.AreVariantsSame(*own2dA.Pointer, *own2dB.Pointer));
    }

    [Fact]
    public void Spilled_boolean_group_by_and_union_do_not_trigger_spurious_representative_or_minmax_spelling_refusal()
    {
        byte[] emptyAccdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using var db = new WritableSqlFixture(emptyAccdb);

        ExecuteDdlOrAction(db, "CREATE TABLE Flags (ID LONG CONSTRAINT PK_Flags PRIMARY KEY, Grp LONG, F YESNO)");
        for (int i = 1; i <= 16; i++)
        {
            ExecuteDdlOrAction(db, $"INSERT INTO Flags (ID, Grp, F) VALUES ({i}, {i % 8}, {(i % 2 == 0 ? "True" : "False")})");
        }

        // Spilled GROUP BY (Grp, F) + Min(F) + Max(F) where evicted groups reload VT_BOOL as 0x0000_FFFF
        // and subsequent rows in the same group arrive with -1L (0xFFFF_FFFF_FFFF_FFFF).
        using (var grpStore = new MemorySqlTempStore())
        {
            var grpBudget = new SqlExecutionBudget(ordinaryLimitBytes: 1024, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 8192);
            var grpOpts = new SqlExecutionOptions { Budget = grpBudget, TempStore = grpStore, MaxMergeFanIn = 2 };
            using BoundSelect? grpPlan = BoundSelect.Prepare("SELECT Grp, F, Min(F) AS Mn, Max(F) AS Mx, Count(*) AS C FROM Flags GROUP BY Grp, F ORDER BY Grp, F", db, out SqlFailure? gf);
            Assert.True(grpPlan is not null, gf?.ToString());
            using SelectCursor? cur = SelectCursor.Open(grpPlan!, db, ResultKind.Snapshot, parameters: null, executionOptions: grpOpts, out SqlFailure? of);
            Assert.True(cur is not null, of?.ToString());
            int rows = 0;
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                rows++;
            }
            Assert.Equal(8, rows);
            Assert.True(grpStore.CreatedCount > 0, "Expected GROUP BY to spill under tight budget.");
        }

        // UNION distinct over VT_BOOL column under spill budget.
        using (var unionStore = new MemorySqlTempStore())
        {
            var unionBudget = new SqlExecutionBudget(ordinaryLimitBytes: 512, cleanupReserveBytes: 8192, residentDirectoryLimitBytes: 8192);
            var unionOpts = new SqlExecutionOptions { Budget = unionBudget, TempStore = unionStore, MaxMergeFanIn = 2 };
            using BoundSelect? unionPlan = BoundSelect.Prepare("SELECT F FROM Flags UNION SELECT F FROM Flags", db, out SqlFailure? uf);
            Assert.True(unionPlan is not null, uf?.ToString());
            using SelectCursor? cur = SelectCursor.Open(unionPlan!, db, ResultKind.Snapshot, parameters: null, executionOptions: unionOpts, out SqlFailure? of);
            Assert.True(cur is not null, of?.ToString());
            int rows = 0;
            for (MoveOutcome m = cur!.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
            {
                rows++;
            }
            Assert.Equal(2, rows);
            Assert.True(unionStore.CreatedCount > 0, "Expected UNION to spill under tight budget.");
        }
    }

    // =================================================================================================================
    // BUG-REV-047: TempCodecContext MaxChunkBytes, RegisterExistingChunkFile refcount, MergeRunBatch retireRunsOnDispose
    // =================================================================================================================

    [Fact]
    public void TempCodecContext_decouples_MaxChunkBytes_from_MaxRecordFrameBytes_and_enforces_symmetrically()
    {
        using var store = new MemorySqlTempStore();
        // MaxRecordFrameBytes (128) is smaller than the spilled 512-byte BSTR and 400-byte binary array,
        // while MaxChunkBytes (1024) permits both chunks symmetrically on write and read.
        var ctx = new TempCodecContext(tempStore: store, chunkThresholdBytes: 32, maxRecordFrameBytes: 128, maxChunkBytes: 1024);

        string bigText = new string('K', 256); // 512 UTF-16 bytes > MaxRecordFrameBytes (128)
        using OwnedVariant bstr = OwnedVariant.FromText(bigText);
        nint psa = SafeArrays.Create(VarType.UI1, (Lower: 0, Count: 400));
        using OwnedVariant arr = OwnedVariant.TakeArray(psa, VarType.UI1);
        Span<byte> arrBytes = new(SafeArrays.ElementPointer(psa, 0), 400);
        for (int i = 0; i < arrBytes.Length; i++)
        {
            arrBytes[i] = (byte)(i * 3);
        }

        Assert.True(TempRecordCodec.TryEncode([*bstr.Pointer, *arr.Pointer], 1, 0, 1, 0, out byte[] frame, out SqlFailure? encFail, ctx), encFail?.ToString());
        Assert.True(frame.Length <= 128);
        Assert.True(TempRecordCodec.TryDecode(frame, out _, out NativeVariant[] decoded, out _, out SqlFailure? decFail, context: ctx), decFail?.ToString());
        try
        {
            Assert.Equal(bigText, Bstrs.Chars(decoded[0].Pointer).ToString());
            Assert.Equal(arrBytes.ToArray(), new ReadOnlySpan<byte>(SafeArrays.ElementPointer(decoded[1].Pointer, 0), 400).ToArray());
        }
        finally
        {
            for (int i = 0; i < decoded.Length; i++)
            {
                SelectValues.Clear(ref decoded[i]);
            }
        }

        // Write-side MaxChunkBytes enforcement: payload > MaxChunkBytes (1024) fails cleanly with Resource.TempChunkTooLarge.
        string oversizedText = new string('Q', 600); // 1200 bytes > 1024
        using OwnedVariant oversizedBstr = OwnedVariant.FromText(oversizedText);
        Assert.False(TempRecordCodec.TryEncode([*oversizedBstr.Pointer], 2, 0, 1, 0, out _, out SqlFailure? writeCapFail, ctx));
        Assert.NotNull(writeCapFail);
        Assert.Equal(SqlFailureKind.ResourceLimit, writeCapFail!.Kind);
        Assert.Equal("Resource.TempChunkTooLarge", writeCapFail.FailureCode);

        // Read-side MaxChunkBytes enforcement: a reader context with tighter MaxChunkBytes (256) refuses the 512-byte chunk.
        var tightReaderCtx = new TempCodecContext(tempStore: store, chunkThresholdBytes: 32, maxRecordFrameBytes: 128, maxChunkBytes: 256);
        tightReaderCtx.RegisterExistingChunkFile(ctx.ChunkFileOwner!);
        Assert.False(TempRecordCodec.TryDecode(frame, out _, out _, out _, out SqlFailure? readCapFail, context: tightReaderCtx));
        Assert.NotNull(readCapFail);
        Assert.Equal("TempWork.ChunkOutOfBounds", readCapFail!.FailureCode);

        tightReaderCtx.ReleaseChunkFiles();
        ctx.ReleaseChunkFiles();
        Assert.Equal(store.CreatedCount, store.DeletedCount);
    }

    [Fact]
    public void TempCodecContext_RegisterExistingChunkFile_refcounts_without_double_increment_and_preserves_shared_file()
    {
        using var store = new MemorySqlTempStore();
        var primary = new TempCodecContext(tempStore: store, chunkThresholdBytes: 16);
        Assert.True(primary.TryWriteChunk(new byte[64], 0, CancellationToken.None, out TempChunkExtent extent, out SqlFailure? wf), wf?.ToString());
        TempFileOwner chunkOwner = primary.ChunkFileOwner!;
        Assert.Equal(1, chunkOwner.ActiveRunReferences);

        // Registering on a second context increments refcount once; repeated registration for same incarnation does not double-increment.
        var secondary = new TempCodecContext(tempStore: store, chunkThresholdBytes: 16);
        secondary.RegisterExistingChunkFile(chunkOwner);
        Assert.Equal(2, chunkOwner.ActiveRunReferences);
        secondary.RegisterExistingChunkFile(chunkOwner);
        Assert.Equal(2, chunkOwner.ActiveRunReferences);

        // Releasing secondary drops refcount to 1 without deleting the file; primary can still read the chunk!
        secondary.ReleaseChunkFiles();
        Assert.Equal(1, chunkOwner.ActiveRunReferences);
        Assert.Equal(0, store.DeletedCount);
        Assert.True(primary.TryReadChunk(extent, out byte[] payload, out SqlFailure? rf), rf?.ToString());
        Assert.Equal(64, payload.Length);

        // Releasing primary drops refcount to 0 and deletes the chunk file.
        primary.ReleaseChunkFiles();
        Assert.Equal(0, chunkOwner.ActiveRunReferences);
        Assert.Equal(store.CreatedCount, store.DeletedCount);
    }

    [Fact]
    public void SortMergeCursor_TryCreateFromRuns_with_retireRunsOnDispose_false_preserves_runs_and_chunk_files_on_dispose()
    {
        using var store = new MemorySqlTempStore();
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 16 * 1024, cleanupReserveBytes: 4096, residentDirectoryLimitBytes: 4096);
        var codecCtx = new TempCodecContext(tempStore: store, chunkThresholdBytes: 16, maxRecordFrameBytes: 256);

        // Write a published sort run referencing a chunked payload in codecCtx.
        TempFileOwner runFile = store.RegisterFile("sort-run-preserve");
        Assert.True(store.TryCreateFile(runFile, out SqlFailure? cf), cf?.ToString());
        var manifest = new TempRunManifest(1, runFile, TempRunKind.SortRun, 1, 1, 1);

        using OwnedVariant key = OwnedVariant.FromInt32(7);
        using OwnedVariant bigVal = OwnedVariant.FromText(new string('M', 64));
        var payloadBuf = new List<byte>();
        Assert.True(TempRecordCodec.TryEncode([*key.Pointer, *bigVal.Pointer], 0, 0, 1, 0, payloadBuf, out SqlFailure? ef, codecCtx), ef?.ToString());
        byte[] payloadBytes = [.. payloadBuf];
        ulong payloadStart = TempRunHeader.HeaderBytes;
        ulong payloadEnd = payloadStart + (ulong)payloadBytes.Length;
        Assert.True(TempStoreIo.TryWriteExact(store, runFile, payloadStart, payloadBytes, CancellationToken.None, out SqlFailure? wf1), wf1?.ToString());
        uint payloadCrc = TempCrc32.Compute(payloadBytes);
        byte[] hdrBytes = new byte[TempRunHeader.HeaderBytes];
        new TempRunHeader(
            TempRunHeader.ExpectedMagic,
            TempRunHeader.ExpectedFormatVersion,
            TempRecordCodec.CodecVersion,
            TempRunKind.SortRun,
            1, 1, 1, 1, 1, payloadStart, payloadEnd, payloadCrc, 0).Write(hdrBytes);
        Assert.True(TempStoreIo.TryWriteExact(store, runFile, 0, hdrBytes, CancellationToken.None, out SqlFailure? wf2), wf2?.ToString());
        manifest.Publish(1, payloadStart, payloadEnd, payloadCrc);

        Assert.NotNull(codecCtx.ChunkFileOwner);
        Assert.Equal(1, codecCtx.ChunkFileOwner!.ActiveRunReferences);
        Assert.Equal(1, runFile.ActiveRunReferences);

        // Create and dispose merge cursor with retireRunsOnDispose: false (as MergeRunBatch does from construction).
        Assert.True(SortMergeCursor.TryCreateFromRuns(
            new SqlKeyComparer(GeneralCollation),
            tieSign: 1,
            keyCount: 1,
            payloadCount: 1,
            keyDescriptorId: 1,
            schemaVersion: 1,
            executionIncarnation: 1,
            budget,
            store,
            codecCtx,
            [manifest],
            dirLeases: [],
            CancellationToken.None,
            out SortMergeCursor? mergeCursor,
            out SqlFailure? openFail,
            retireRunsOnDispose: false), openFail?.ToString());
        mergeCursor!.Dispose();

        // Input run and shared chunk file remain Published and alive!
        Assert.Equal(TempRunState.Published, manifest.State);
        Assert.Equal(1, runFile.ActiveRunReferences);
        Assert.Equal(1, codecCtx.ChunkFileOwner!.ActiveRunReferences);
        Assert.Equal(0, store.DeletedCount);

        // Clean up explicitly.
        manifest.Retire(store);
        codecCtx.ReleaseChunkFiles();
        Assert.Equal(store.CreatedCount, store.DeletedCount);
    }

    // =================================================================================================================
    // BUG-REV-048: AggregateStateCodec frame-cap rollback & SpillableAggregateStore TryDrainInKeyOrder guards
    // =================================================================================================================

    [Fact]
    public void AggregateStateCodec_TryEncode_enforces_maxFrame_including_envelope_and_rolls_back_destination()
    {
        // 1 key (I4 = 12 bytes) + 1 agg (Empty = 8 bytes): inner TempRecordCodec frame = 32 + 12 + 8 = 52 bytes.
        // Aggregate envelope = 24 + 69 + 52 = 145 bytes.
        // With MaxRecordFrameBytes = 100: inner TempRecordCodec (52) <= 100, but total aggregate envelope (145) > 100!
        var ctx = new TempCodecContext(maxRecordFrameBytes: 100);
        using var group = new AggregateGroupState(
            keys: [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 42 }],
            accumulators: [new SqlAggregateAccumulator { Count = 3, Sum = 15.0, Seen = true }],
            stateVersion: 1,
            descriptorVersion: 1,
            completedCellCount: 1,
            orderToken: 0);

        var dest = new List<byte> { 0xAA, 0xBB, 0xCC };
        Assert.False(AggregateStateCodec.TryEncode(group, keyDescriptorId: 1, dest, out SqlFailure? fail, ctx));
        Assert.NotNull(fail);
        Assert.Equal(SqlFailureKind.ResourceLimit, fail!.Kind);
        Assert.Equal("Resource.TempRecordFrameTooLarge", fail.FailureCode);
        // Destination rolled back to pre-call prefix!
        Assert.Equal([0xAA, 0xBB, 0xCC], dest);

        // Also verify when minTotalBytes <= maxFrame (e.g. maxFrame = 135) but envelope + cells (145) > 135!
        var tightCtx = new TempCodecContext(maxRecordFrameBytes: 135);
        Assert.False(AggregateStateCodec.TryEncode(group, keyDescriptorId: 1, dest, out SqlFailure? fail2, tightCtx));
        Assert.NotNull(fail2);
        Assert.Equal(SqlFailureKind.ResourceLimit, fail2!.Kind);
        Assert.Equal("Resource.TempRecordFrameTooLarge", fail2.FailureCode);
        Assert.Equal([0xAA, 0xBB, 0xCC], dest);

        // At exact fit (maxFrame = 145), TryEncode succeeds and TryDecode round-trips cleanly!
        var exactCtx = new TempCodecContext(maxRecordFrameBytes: 145);
        var okDest = new List<byte>();
        Assert.True(AggregateStateCodec.TryEncode(group, keyDescriptorId: 1, okDest, out SqlFailure? okFail, exactCtx), okFail?.ToString());
        Assert.Equal(145, okDest.Count);
        Assert.True(AggregateStateCodec.TryDecode(CollectionsMarshal.AsSpan(okDest), 1, 1, 1, 1, out AggregateGroupState? decoded, out int consumed, out SqlFailure? decFail, exactCtx), decFail?.ToString());
        using (decoded!)
        {
            Assert.Equal(145, consumed);
            Assert.Equal(3, decoded!.Accumulators[0].Count);
        }

        // Gate 4 F-1: when envelope + fixed accumulators + inner record exceeds maxFrame while inner record alone
        // fits maxFrame, COM TempOwnerTable handles/refcounts/budget leases must unwind atomically without leaking.
        using var comObj = new FakeComUnknown(initialRefCount: 1);
        var ownerBudget = new SqlExecutionBudget(ordinaryLimitBytes: 16 * 1024, cleanupReserveBytes: 4096);
        using var ownerTable = new TempOwnerTable(tableIncarnation: 11, maxEntries: 8, budget: ownerBudget);
        // 1 key (I4 = 12 bytes) + 1 agg (VT_UNKNOWN handle = 20 bytes): inner record = 32 + 12 + 20 = 64 bytes.
        // Total aggregate envelope = 24 + 69 + 64 = 157 bytes. Choose maxFrame = 150 (64 <= 150 < 157).
        var comCtx = new TempCodecContext(ownerTable: ownerTable, maxRecordFrameBytes: 150);
        using var comGroup = new AggregateGroupState(
            keys: [new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 9 }],
            accumulators: [new SqlAggregateAccumulator { Value = new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = comObj.Pointer }, Seen = true }],
            stateVersion: 1,
            descriptorVersion: 1,
            completedCellCount: 1,
            orderToken: 0);
        // AddRef once for comGroup's own Value disposal (SelectValues.Clear calls Release on Dispose).
        _ = SelectValues.AddRefUnknown(comObj.Pointer);
        Assert.Equal(2, comObj.RefCount);

        var comDest = new List<byte> { 0xDE, 0xAD };
        Assert.False(AggregateStateCodec.TryEncode(comGroup, keyDescriptorId: 1, comDest, out SqlFailure? comFail, comCtx));
        Assert.NotNull(comFail);
        Assert.Equal(SqlFailureKind.ResourceLimit, comFail!.Kind);
        Assert.Equal("Resource.TempRecordFrameTooLarge", comFail.FailureCode);
        Assert.Equal([0xDE, 0xAD], comDest);
        Assert.Equal(0, ownerTable.ActiveCount);
        Assert.Equal(0, ownerBudget.OrdinaryUsedBytes);
        Assert.Equal(2, comObj.RefCount); // Only caller + comGroup remain; TempOwnerTable handle was unwound.
    }

    [Fact]
    public void SpillableAggregateStore_TryDrainInKeyOrder_guards_disposed_and_cancellation()
    {
        var comparer = new SqlKeyComparer(GeneralCollation);

        // 1. Disposed store returns TempWork.AggregateStoreDisposed.
        var budget1 = new SqlExecutionBudget(ordinaryLimitBytes: 16 * 1024, cleanupReserveBytes: 4096);
        var disposedStore = new SpillableAggregateStore(comparer, keyCount: 1, aggregateCount: 1, budget1, tempStore: null);
        disposedStore.Dispose();
        Assert.False(disposedStore.TryDrainInKeyOrder(static _ => null, out SqlFailure? dispFail));
        Assert.NotNull(dispFail);
        Assert.Equal("TempWork.AggregateStoreDisposed", dispFail!.FailureCode);

        // 2. Pre-canceled token at entry settles resources and returns Canceled without invoking callback.
        using (var ctsPre = new CancellationTokenSource())
        {
            var budget2 = new SqlExecutionBudget(ordinaryLimitBytes: 16 * 1024, cleanupReserveBytes: 4096);
            using var store2 = new SpillableAggregateStore(comparer, keyCount: 1, aggregateCount: 1, budget2, tempStore: null, cancellation: ctsPre.Token);
            using OwnedVariant k1 = OwnedVariant.FromInt32(1);
            Assert.True(store2.TryGetOrCreateGroup([*k1.Pointer], out _, out _, out SqlFailure? gFail), gFail?.ToString());
            ctsPre.Cancel();

            int called = 0;
            Assert.False(store2.TryDrainInKeyOrder(_ => { called++; return null; }, out SqlFailure? cancelFail));
            Assert.NotNull(cancelFail);
            Assert.Equal(SqlFailureKind.Canceled, cancelFail!.Kind);
            Assert.Equal(0, called);
            Assert.Equal(0, budget2.OrdinaryUsedBytes);
        }

        // 3. Cancellation mid-drain inside resident loop stops immediately and settles all remaining groups cleanly.
        using (var ctsMid = new CancellationTokenSource())
        {
            var budget3 = new SqlExecutionBudget(ordinaryLimitBytes: 16 * 1024, cleanupReserveBytes: 4096);
            using var store3 = new SpillableAggregateStore(comparer, keyCount: 1, aggregateCount: 1, budget3, tempStore: null, cancellation: ctsMid.Token);
            for (int i = 1; i <= 3; i++)
            {
                using OwnedVariant k = OwnedVariant.FromInt32(i);
                Assert.True(store3.TryGetOrCreateGroup([*k.Pointer], out _, out _, out SqlFailure? gFail), gFail?.ToString());
            }

            var seenKeys = new List<int>();
            Assert.False(store3.TryDrainInKeyOrder(g =>
            {
                seenKeys.Add((int)g.Keys[0].Int64);
                ctsMid.Cancel();
                return null;
            }, out SqlFailure? midFail));
            Assert.NotNull(midFail);
            Assert.Equal(SqlFailureKind.Canceled, midFail!.Kind);
            Assert.Equal([1], seenKeys);
            Assert.Equal(0, budget3.OrdinaryUsedBytes);
        }
    }

    // =================================================================================================================
    // Helpers
    // =================================================================================================================

    private static void ExecuteDdlOrAction(WritableSqlFixture db, string sql)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(outcome.Succeeded, $"{sql} failed: {outcome.Failure}");
    }

    private static QueryCatalog ReadQueries(byte[] fileBytes)
    {
        using var file = new MemoryDatabaseFile(fileBytes, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 256);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail, readProperties: true)
            ?? throw new InvalidOperationException($"CatalogBootstrap.Open failed: {catFail}");
        return QueryCatalog.Read(cache, D, cat, file.PageCount, out string? qFail)
            ?? throw new InvalidOperationException($"QueryCatalog.Read failed: {qFail}");
    }

    private static byte[] ReadSnapshot(string probeRelativeDir, string snapshotLabel)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", probeRelativeDir);
        string recordPath = Directory.EnumerateFiles(dir, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel == snapshotLabel
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                return Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        throw new InvalidOperationException($"Snapshot '{snapshotLabel}' not found in {recordPath}.");
    }

    private static void AssertRowsEqual(IReadOnlyList<QueryRow> expected, IReadOnlyList<QueryRow> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            QueryRow e = expected[i];
            QueryRow a = actual[i];
            Assert.True(
                e.Attribute == a.Attribute
                && e.Flag == a.Flag
                && e.LvExtra == a.LvExtra
                && string.Equals(e.Name1, a.Name1, StringComparison.Ordinal)
                && string.Equals(e.Name2, a.Name2, StringComparison.Ordinal)
                && string.Equals(e.Expression, a.Expression, StringComparison.Ordinal)
                && e.Order.AsSpan().SequenceEqual(a.Order),
                $"Row {i} mismatch:\n  ACE:    Attr=0x{e.Attribute:X2} Flag={e.Flag} LvExtra={e.LvExtra} Name1={e.Name1 ?? "<null>"} Name2={e.Name2 ?? "<null>"} Expr={e.Expression ?? "<null>"}\n  CalcDb: Attr=0x{a.Attribute:X2} Flag={a.Flag} LvExtra={a.LvExtra} Name1={a.Name1 ?? "<null>"} Name2={a.Name2 ?? "<null>"} Expr={a.Expression ?? "<null>"}");
        }
    }
}
