using CalcDb.Catalog;
using CalcDb.Sql;
using Xunit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Unit tests for Wave 149 Track 1 SQL binder, parser, QueryDef compiler, and join order rules
/// (<c>evidence/r-def-expr-sql/params-undeclared-host-names</c>, <c>sql-join-syntax-forms</c>,
/// <c>sql-querydef-create-texts</c>; W-06, W-07).
/// </summary>
public sealed class Wave149SqlDefQueryDefJoinsParamsTests
{
    private const string RDefExprSqlMainSha = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70";

    [Fact]
    public void QueryDefinitionCompiler_admits_zero_source_select_drop_table_and_alter_table_and_refuses_neighbours()
    {
        QueryDefinitionCompilation selectOne = QueryDefinitionCompiler.Compile("SELECT 1");
        Assert.True(selectOne.Succeeded, selectOne.Failure?.ToString());
        Assert.Equal(QueryFamily.Select, selectOne.Family);
        Assert.Contains(selectOne.Rows!, r => r.Attribute == QueryAttributes.Output && r.Expression == "1");
        Assert.DoesNotContain(selectOne.Rows!, r => r.Attribute == QueryAttributes.Source);

        // Zero-source SELECT with clauses, aliases, or multiple outputs remains refused by name.
        QueryDefinitionCompilation selectDistinctOne = QueryDefinitionCompiler.Compile("SELECT DISTINCT 1");
        Assert.False(selectDistinctOne.Succeeded);
        Assert.Equal("NotModelled.NoFrom", selectDistinctOne.Failure?.NotModelled);

        QueryDefinitionCompilation selectParamOne = QueryDefinitionCompiler.Compile("PARAMETERS p Long; SELECT 1");
        Assert.False(selectParamOne.Succeeded);
        Assert.Equal("NotModelled.QueryDefMultipleSources", selectParamOne.Failure?.NotModelled);

        QueryDefinitionCompilation selectAliasedOne = QueryDefinitionCompiler.Compile("SELECT 1 AS X");
        Assert.False(selectAliasedOne.Succeeded);
        Assert.Equal("NotModelled.QueryDefMultipleSources", selectAliasedOne.Failure?.NotModelled);

        QueryDefinitionCompilation selectTwoOutputs = QueryDefinitionCompiler.Compile("SELECT 1, 2");
        Assert.False(selectTwoOutputs.Succeeded);
        Assert.Equal("NotModelled.QueryDefMultipleSources", selectTwoOutputs.Failure?.NotModelled);

        // DROP TABLE and ALTER TABLE compile to DataDefinition Type(Flag=7, Expression=sql).
        QueryDefinitionCompilation drop = QueryDefinitionCompiler.Compile("DROP TABLE Nope");
        Assert.True(drop.Succeeded, drop.Failure?.ToString());
        Assert.Equal(QueryFamily.DataDefinition, drop.Family);
        Assert.Contains(drop.Rows!, r => r.Attribute == QueryAttributes.Type && r.Flag == 7 && r.Expression == "DROP TABLE Nope");

        QueryDefinitionCompilation alter = QueryDefinitionCompiler.Compile("ALTER TABLE One ADD COLUMN X LONG");
        Assert.True(alter.Succeeded, alter.Failure?.ToString());
        Assert.Equal(QueryFamily.DataDefinition, alter.Family);
        Assert.Contains(alter.Rows!, r => r.Attribute == QueryAttributes.Type && r.Flag == 7 && r.Expression == "ALTER TABLE One ADD COLUMN X LONG");

        // Unrecorded DDL neighbours stay refused by name.
        Assert.Equal("NotModelled.QueryDefDdlStatement", QueryDefinitionCompiler.Compile("DROP INDEX IX ON One").Failure?.NotModelled);
        Assert.Equal("NotModelled.QueryDefDdlStatement", QueryDefinitionCompiler.Compile("CREATE INDEX IX ON One (ID)").Failure?.NotModelled);
        Assert.Equal("NotModelled.QueryDefDdlStatement", QueryDefinitionCompiler.Compile("GRANT SELECT ON One TO Admin").Failure?.NotModelled);
        Assert.Equal("NotModelled.QueryDefDdlStatement", QueryDefinitionCompiler.Compile("REVOKE SELECT ON One FROM Admin").Failure?.NotModelled);
    }

    [Theory]
    [InlineData("SELECT ID FROM Dm WHERE ID = [Forms]![F]![C];", "[Forms]![F]![C]")]
    [InlineData("SELECT ID FROM Dm WHERE ID = Forms!F!C;", "Forms!F!C")]
    [InlineData("SELECT ID FROM Dm WHERE ID = [Forms]![F]!C;", "[Forms]![F]!C")]
    [InlineData("SELECT ID FROM Dm WHERE ID = [TempVars]![x];", "[TempVars]![x]")]
    [InlineData("SELECT ID FROM Dm WHERE ID = Reports![R]![C];", "Reports![R]![C]")]
    [InlineData("SELECT ID FROM Dm WHERE ID = [Me].x;", "[Me].x")]
    [InlineData("SELECT ID FROM Dm WHERE ID = [NoSuch(1)];", "[NoSuch(1)]")]
    [InlineData("SELECT ID FROM Dm WHERE ID = [NoSuch].[ID];", "[NoSuch].[ID]")]
    [InlineData("SELECT ID FROM Dm WHERE ID = [Dm]![NoSuch];", "[Dm]![NoSuch]")]
    [InlineData("SELECT ID FROM Dm WHERE ID = [Now];", "[Now]")]
    [InlineData("SELECT ID FROM Dm WHERE ID = [Rnd];", "[Rnd]")]
    [InlineData("SELECT ID FROM Dm WHERE ID = Date;", "Date")]
    [InlineData("SELECT ID FROM Dm WHERE ID = CurrentUser;", "CurrentUser")]
    public void Implicit_parameters_preserve_written_per_segment_bracket_spelling(string sql, string expectedParamName)
    {
        var db = new SqlFixture(RDefExprSqlMainSha);

        using BoundSelect? bound = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(bound);
        Assert.Single(bound!.Parameters);
        Assert.Equal(expectedParamName, bound.Parameters[0].Name);
    }

    [Fact]
    public void Invalid_bracketing_and_bare_Now_Rnd_and_NoSuch_match_ace_binder_rules()
    {
        var db = new SqlFixture(RDefExprSqlMainSha);

        // Unresolved single-bracketed dotted name [x.y] fails 3126; resolved [Dm.ID] binds cleanly with 0 params.
        using (BoundSelect? bad = BoundSelect.Prepare("SELECT ID FROM Dm WHERE ID = [x.y];", db, out SqlFailure? badFail))
        {
            Assert.Null(bad);
            Assert.NotNull(badFail);
            Assert.Equal(3126, badFail!.Number);
            Assert.Equal("Invalid bracketing of name '[x.y]'.", badFail.Message);
        }

        using (BoundSelect? good = BoundSelect.Prepare("SELECT ID FROM Dm WHERE ID = [Dm.ID];", db, out SqlFailure? goodFail))
        {
            Assert.Null(goodFail);
            Assert.NotNull(good);
            Assert.Empty(good!.Parameters);
        }

        // Bare Now and Rnd bind as zero-arg functions (0 parameters), not implicit parameters.
        foreach (string fn in new[] { "Now", "Rnd" })
        {
            using BoundSelect? bound = BoundSelect.Prepare($"SELECT ID FROM Dm WHERE ID = {fn};", db, out SqlFailure? fnFail);
            Assert.Null(fnFail);
            Assert.NotNull(bound);
            Assert.Empty(bound!.Parameters);
        }

        // NoSuch(1) fails 3085 in query context.
        using (BoundSelect? undef = BoundSelect.Prepare("SELECT ID FROM Dm WHERE ID = NoSuch(1);", db, out SqlFailure? undefFail))
        {
            Assert.Null(undef);
            Assert.NotNull(undefFail);
            Assert.Equal(3085, undefFail!.Number);
            Assert.Equal("Undefined function 'NoSuch' in expression.", undefFail.Message);
        }
    }

    [Fact]
    public void Join_syntax_forms_errors_and_duplicate_alias_match_ace()
    {
        var db = new SqlFixture(RDefExprSqlMainSha);

        // Unparenthesised chained JOIN with AS alias preserves full ON + chained JOIN excerpt (not truncated at AS).
        using (SelectSyntax? p1 = SqlParser.Parse("SELECT Dm.ID FROM Dm INNER JOIN One ON Dm.ID = One.ID INNER JOIN Dm AS d2 ON d2.ID = Dm.ID", out SqlFailure? f1))
        {
            Assert.Null(p1);
            Assert.Equal(3075, f1?.Number);
            Assert.Equal("Syntax error (missing operator) in query expression 'Dm.ID = One.ID INNER JOIN Dm AS d2 ON d2.ID = Dm.I'.", f1?.Message);
        }

        // Subquery inside JOIN ON fails 3075 with trimmed ON excerpt.
        using (SelectSyntax? p2 = SqlParser.Parse("SELECT Dm.ID FROM Dm INNER JOIN One ON Dm.ID = (SELECT Max(ID) FROM One)", out SqlFailure? f2))
        {
            Assert.Null(p2);
            Assert.Equal(3075, f2?.Number);
            Assert.Equal("Syntax error in query expression 'Dm.ID = (SELECT Max(ID) FROM One'.", f2?.Message);
        }

        using (SelectSyntax? p3 = SqlParser.Parse("SELECT Dm.ID FROM Dm INNER JOIN One ON Dm.ID = One.ID AND (SELECT 1 FROM One) = 1", out SqlFailure? f3))
        {
            Assert.Null(p3);
            Assert.Equal(3075, f3?.Number);
            Assert.Equal("Syntax error in query expression 'Dm.ID = One.ID AND (SELECT 1 FROM One) = '.", f3?.Message);
        }

        // Duplicate alias in a JOIN fails 3135 ("Syntax error in JOIN operation."), while unaliased repeated table stays NotModelled.RepeatedSource.
        using (BoundSelect? dup = BoundSelect.Prepare("SELECT d.ID FROM Dm AS d INNER JOIN Dm AS d ON d.ID = d.ID", db, out SqlFailure? dupFail))
        {
            Assert.Null(dup);
            Assert.Equal(3135, dupFail?.Number);
            Assert.Equal("Syntax error in JOIN operation.", dupFail?.Message);
        }

        using (BoundSelect? unaliasedDup = BoundSelect.Prepare("SELECT Dm.ID FROM Dm INNER JOIN Dm ON Dm.ID = Dm.ID", db, out SqlFailure? unaliasedDupFail))
        {
            Assert.Null(unaliasedDup);
            Assert.Equal("NotModelled.RepeatedSource", unaliasedDupFail?.NotModelled);
        }
    }
}
