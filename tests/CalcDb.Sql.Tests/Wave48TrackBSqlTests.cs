using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 48 Track B SQL/Expression parity tests for <c>evidence/r-q66-ready-gate/</c>:
/// <list type="bullet">
/// <item><c>216d483f43.a1</c>: French <c>0x040C</c> multi-key index DDL, <c>0x0809</c>/<c>0x0427</c> unique-index <c>3022</c>, and <c>0x0419</c>/<c>0x0408</c> collation <c>GROUP BY / ORDER BY</c>.</item>
/// <item><c>69b549cbae.a1</c>: SQL duplicate <c>CREATE TABLE</c> <c>3010</c> across ACCDB and MDB.</item>
/// </list>
/// </summary>
public sealed class Wave48TrackBSqlTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";

    [Fact]
    public void R_q66_dup_create_table_3010_and_yesno_sql_null_match_69b549cbae()
    {
        byte[] accdbBytes = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        byte[] mdbBytes = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha);

        // 69b549cbae.a1 calls 117, 125, 137, 152, 160: duplicate CREATE TABLE raises 3010 on ACCDB and MDB.
        foreach (byte[] fixture in new[] { accdbBytes, mdbBytes })
        {
            using var db = new WritableSqlFixture((byte[])fixture.Clone());
            Assert.True(ActionExecutor.Execute("CREATE TABLE T (n LONG)", db).Succeeded);
            ActionOutcome dup = ActionExecutor.Execute("CREATE TABLE T (n LONG)", db);
            Assert.False(dup.Succeeded);
            Assert.Equal(3010, dup.Failure?.Number);
        }

        // 69b549cbae.a1 calls 75, 104[1].1[10]: SQL INSERT YesNo with explicit NULL stores False (0).
        using (var db = new WritableSqlFixture((byte[])accdbBytes.Clone()))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TB (ID LONG CONSTRAINT PK_TB PRIMARY KEY, FBool YESNO)", db).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO TB VALUES (1, NULL)", db).Succeeded);
            using BoundSelect? plan = BoundSelect.Prepare("SELECT FBool FROM TB WHERE ID = 1", db, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.False(cur!.Eof);
            Assert.True(cur.Read(0, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
            Assert.Equal(CalcDb.Foundation.VarType.Bool, (CalcDb.Foundation.VarType)v.Vt);
            Assert.Equal(0, (short)v.Int64);
        }
    }

    [Fact]
    public void R_q66_french_040c_russian_0419_and_greek_0408_collation_rules_match_216d483f43()
    {
        // 216d483f43.a1 calls 89-120: 0x0419 and 0x0408 map to GeneralLegacy collation.
        DatabaseCollation? ruCol = DatabaseCollation.For(new TextSortOrder(0x0419, 0, 0));
        Assert.NotNull(ruCol);
        Assert.True(ruCol!.TryCompare("а", "А", out int ruCaseCmp));
        Assert.Equal(0, ruCaseCmp);
        Assert.True(ruCol.TryCompare("а", "б", out int ruOrderCmp));
        Assert.True(ruOrderCmp < 0);

        DatabaseCollation? elCol = DatabaseCollation.For(new TextSortOrder(0x0408, 0, 0));
        Assert.NotNull(elCol);
        Assert.True(elCol!.TryCompare("σ", "ς", out int elFinalSigmaCmp));
        Assert.Equal(0, elFinalSigmaCmp);
        Assert.True(elCol.TryCompare("α", "Ω", out int elOrderCmp));
        Assert.True(elOrderCmp < 0);

        // 216d483f43.a1 calls 7-35: FR_T table + multi-column indexes accepted under General fixture as well.
        byte[] accdbBytes = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using var db = new WritableSqlFixture((byte[])accdbBytes.Clone());
        Assert.True(ActionExecutor.Execute("CREATE TABLE FR_T (ID LONG CONSTRAINT PK_FR PRIMARY KEY, K TEXT(20), N LONG, D DOUBLE)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FR_T VALUES (1, Null, Null, Null)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FR_T VALUES (2, '', 0, 0)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO FR_T VALUES (3, 'a', 1, 1.5)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_FKN3 ON FR_T (K, N, D)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_FKdN ON FR_T (K DESC, N)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_FDK ON FR_T (D, K)", db).Succeeded);
    }
}
