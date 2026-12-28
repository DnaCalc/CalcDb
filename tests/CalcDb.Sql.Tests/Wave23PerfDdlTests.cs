using CalcDb.Catalog;
using CalcDb.Format;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Regression tests for Round 3 Wave 23A/23B/23C: parser-owned <see cref="DdlParseResult"/> dialect safety (M4),
/// <see cref="ActionExecutor"/>/<see cref="DdlExecutor"/> signature parity (m4), and bulk index construction
/// ordering, prefix compression, <c>IGNORE NULL</c>, and 3058-vs-3022 error precedence.
/// </summary>
public sealed class Wave23PerfDdlTests
{
    private const int DbFailOnError = 128;

    private static WritableSqlFixture CreateEmptyAccdb()
    {
        NewDatabaseRequest request = NewDatabaseRequest.AccdbGeneral(new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Unspecified));
        byte[][] pages = NewDatabaseSynthesizer.SynthesizePages(request, FormatDescriptor.Jet4Family);
        byte[] image = new byte[pages.Length * FormatDescriptor.Jet4Family.PageSize];
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i].CopyTo(image, i * FormatDescriptor.Jet4Family.PageSize);
        }
        return new WritableSqlFixture(image);
    }

    private static void Exec(WritableSqlFixture db, string sql)
    {
        ActionOutcome outcome = ActionExecutor.Execute(sql, db, options: DbFailOnError);
        Assert.True(outcome.Succeeded, $"{sql}: {outcome.Failure}");
    }

    [Fact]
    public void DdlParseResult_DialectMismatch_ThrowsBeforeDatabaseEffects()
    {
        using WritableSqlFixture db = CreateEmptyAccdb();
        DdlParseResult adoParsed = DdlParser.ParseResult("CREATE TABLE ShouldNotExist (ID LONG)", allowAdoCheck: true);
        Assert.NotNull(adoParsed.Statement);
        Assert.Null(adoParsed.Failure);

        Assert.Throws<ArgumentException>(() =>
            ActionExecutor.Execute(adoParsed, db, options: DbFailOnError, source: ActionErrorSource.Database));
        Assert.Throws<ArgumentException>(() =>
            DdlExecutor.Execute(adoParsed, db, options: DbFailOnError, source: ActionErrorSource.Database));
        Assert.Null(db.Table("ShouldNotExist"));

        DdlParseResult daoParsed = DdlParser.ParseResult("CREATE TABLE ShouldNotExist (ID LONG)", allowAdoCheck: false);
        Assert.Throws<ArgumentException>(() =>
            ActionExecutor.Execute(daoParsed, db, options: DbFailOnError, source: ActionErrorSource.Ado));
        Assert.Null(db.Table("ShouldNotExist"));
    }

    [Fact]
    public void DdlParseResult_ValidAndSyntaxFailure_MatchStringOverload()
    {
        using WritableSqlFixture db = CreateEmptyAccdb();
        DdlParseResult createParsed = DdlParser.ParseResult("CREATE TABLE W23T (ID LONG CONSTRAINT PK_W23T PRIMARY KEY, Name TEXT(40))", allowAdoCheck: false);
        ActionOutcome createOutcome = ActionExecutor.Execute(createParsed, db, options: DbFailOnError, source: ActionErrorSource.Database);
        Assert.True(createOutcome.Succeeded, createOutcome.Failure?.ToString());
        Assert.NotNull(db.Table("W23T"));

        DdlParseResult badParsed = DdlParser.ParseResult("CREATE TABLE BadSyntax (", allowAdoCheck: false);
        Assert.Null(badParsed.Statement);
        Assert.NotNull(badParsed.Failure);
        ActionOutcome badFromParsed = ActionExecutor.Execute(badParsed, db, options: DbFailOnError, source: ActionErrorSource.Database);
        ActionOutcome badFromString = ActionExecutor.Execute("CREATE TABLE BadSyntax (", db, options: DbFailOnError, source: ActionErrorSource.Database);
        Assert.False(badFromParsed.Succeeded);
        Assert.Equal(badFromString.Failure!.Number, badFromParsed.Failure!.Number);
    }

    [Fact]
    public void BulkIndexBuild_OrderedUnorderedDuplicateAndNullPrecedence()
    {
        using WritableSqlFixture db = CreateEmptyAccdb();
        Exec(db, "CREATE TABLE T_Ord (ID LONG, K TEXT(30))");
        for (int i = 1; i <= 40; i++)
        {
            Exec(db, $"INSERT INTO T_Ord (ID, K) VALUES ({i}, 'prefix_key_{i:D4}')");
        }
        // Ascending input exercises the alreadySorted fast path + prefix compression.
        Exec(db, "CREATE UNIQUE INDEX IX_Ord_K ON T_Ord (K)");

        // Reverse-ordered with equal keys and distinct RowIds.
        Exec(db, "CREATE TABLE T_Rev (ID LONG, G LONG)");
        for (int i = 20; i >= 1; i--)
        {
            Exec(db, $"INSERT INTO T_Rev (ID, G) VALUES ({i}, {i % 5})");
        }
        Exec(db, "CREATE INDEX IX_Rev_G ON T_Rev (G)");

        // 3058 must win over 3022 regardless of whether duplicate precedes NULL or NULL precedes duplicate.
        Exec(db, "CREATE TABLE T_DupThenNull (K LONG)");
        Exec(db, "INSERT INTO T_DupThenNull (K) VALUES (10)");
        Exec(db, "INSERT INTO T_DupThenNull (K) VALUES (10)");
        Exec(db, "INSERT INTO T_DupThenNull (K) VALUES (NULL)");
        ActionOutcome dupThenNull = ActionExecutor.Execute("CREATE UNIQUE INDEX IX_DN ON T_DupThenNull (K) WITH DISALLOW NULL", db, options: DbFailOnError);
        Assert.False(dupThenNull.Succeeded);
        Assert.Equal(3058, dupThenNull.Failure!.Number);

        Exec(db, "CREATE TABLE T_NullThenDup (K LONG)");
        Exec(db, "INSERT INTO T_NullThenDup (K) VALUES (NULL)");
        Exec(db, "INSERT INTO T_NullThenDup (K) VALUES (10)");
        Exec(db, "INSERT INTO T_NullThenDup (K) VALUES (10)");
        ActionOutcome nullThenDup = ActionExecutor.Execute("CREATE UNIQUE INDEX IX_ND ON T_NullThenDup (K) WITH DISALLOW NULL", db, options: DbFailOnError);
        Assert.False(nullThenDup.Succeeded);
        Assert.Equal(3058, nullThenDup.Failure!.Number);

        // Pure duplicate without NULL fails 3022 (recorded single-column ascending Text UNIQUE on keyed table).
        Exec(db, "CREATE TABLE T_DupOnly (ID LONG CONSTRAINT PK_DO PRIMARY KEY, K TEXT(20))");
        Exec(db, "INSERT INTO T_DupOnly (ID, K) VALUES (1, 'dup')");
        Exec(db, "INSERT INTO T_DupOnly (ID, K) VALUES (2, 'dup')");
        ActionOutcome dupOnly = ActionExecutor.Execute("CREATE UNIQUE INDEX IX_DO ON T_DupOnly (K)", db, options: DbFailOnError);
        Assert.False(dupOnly.Succeeded);
        Assert.Equal(3022, dupOnly.Failure!.Number);

        // Repeated NULLs succeed on nullable UNIQUE index.
        Exec(db, "CREATE TABLE T_Nulls (K LONG)");
        Exec(db, "INSERT INTO T_Nulls (K) VALUES (NULL)");
        Exec(db, "INSERT INTO T_Nulls (K) VALUES (NULL)");
        Exec(db, "INSERT INTO T_Nulls (K) VALUES (10)");
        Exec(db, "CREATE UNIQUE INDEX IX_Nulls ON T_Nulls (K)");
    }
}
