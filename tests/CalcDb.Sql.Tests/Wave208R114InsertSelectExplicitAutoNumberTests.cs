using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Sql;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 208 Track 2 SQL tests covering <c>evidence/r-q114-engine-edges/insert-select-explicit-autonumber-accdb</c>
/// (<c>5a57fa00d9.a1</c>): multi-row <c>INSERT INTO ... SELECT</c> with explicit AutoNumber values inside depth-1
/// <c>BeginTrans</c> updates the table's AutoNumber counter to <c>last_explicit</c> (next auto <c>last_explicit + 1</c>)
/// even below the prior counter, and persists that counter across both <c>CommitTrans</c> and <c>Rollback</c>.
/// </summary>
public sealed class Wave208R114InsertSelectExplicitAutoNumberTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const ulong FixedDateBits = 0x40E699A000000000UL;

    [Fact]
    public void Insert_select_explicit_autonumber_commit_and_rollback_matches_5a57fa00d9_exactly()
    {
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);
        using var db = new WritableSqlFixture(empty);

        ExecOk(db, "CREATE TABLE T (ID AUTOINCREMENT CONSTRAINT PK_T PRIMARY KEY, V LONG)");
        ExecOk(db, "CREATE TABLE SrcBelow (ID LONG CONSTRAINT PK_SB PRIMARY KEY, V LONG)");
        ExecOk(db, "CREATE TABLE SrcBelowRb (ID LONG CONSTRAINT PK_SBR PRIMARY KEY, V LONG)");
        ExecOk(db, "CREATE TABLE SrcMixed (ID LONG CONSTRAINT PK_SM PRIMARY KEY, V LONG)");

        // Seed T counter to 101 (next auto = 102).
        ExecOk(db, "INSERT INTO T (ID, V) VALUES (100, 1)");
        ExecOk(db, "INSERT INTO T (V) VALUES (2)");

        ExecOk(db, "INSERT INTO SrcBelow VALUES (10, 110)");
        ExecOk(db, "INSERT INTO SrcBelow VALUES (20, 120)");
        ExecOk(db, "INSERT INTO SrcBelow VALUES (30, 130)");

        ExecOk(db, "INSERT INTO SrcBelowRb VALUES (40, 140)");
        ExecOk(db, "INSERT INTO SrcBelowRb VALUES (50, 150)");
        ExecOk(db, "INSERT INTO SrcBelowRb VALUES (60, 160)");

        ExecOk(db, "INSERT INTO SrcMixed VALUES (15, 115)");
        ExecOk(db, "INSERT INTO SrcMixed VALUES (200, 2000)");
        ExecOk(db, "INSERT INTO SrcMixed VALUES (25, 125)");

        // Phase 1: committed multi-row INSERT...SELECT below prior counter (10, 20, 30 < 102) -> next auto = 31.
        Assert.Null(db.Workspace.BeginTrans());
        ExecOk(db, "INSERT INTO T (ID, V) SELECT ID, V FROM SrcBelow ORDER BY ID");
        Assert.True(db.Workspace.CommitTrans().Succeeded);
        ExecOk(db, "INSERT INTO T (V) VALUES (901)");

        // Phase 2: rolled-back multi-row INSERT...SELECT (40, 50, 60) -> rows rolled back, counter persists -> next auto = 61.
        Assert.Null(db.Workspace.BeginTrans());
        ExecOk(db, "INSERT INTO T (ID, V) SELECT ID, V FROM SrcBelowRb ORDER BY ID");
        Assert.True(db.Workspace.Rollback().Succeeded);
        ExecOk(db, "INSERT INTO T (V) VALUES (902)");

        // Phase 3: rolled-back mixed below+above INSERT...SELECT ORDER BY ID (15, 25, 200) -> counter persists at 200 -> next auto = 201.
        Assert.Null(db.Workspace.BeginTrans());
        ExecOk(db, "INSERT INTO T (ID, V) SELECT ID, V FROM SrcMixed ORDER BY ID");
        Assert.True(db.Workspace.Rollback().Succeeded);
        ExecOk(db, "INSERT INTO T (V) VALUES (903)");

        // Phase 4: committed mixed INSERT...SELECT ORDER BY ID (15, 25, 200 < 202) -> counter resets to 200 -> next auto tries 201 -> 3022!
        Assert.Null(db.Workspace.BeginTrans());
        ExecOk(db, "INSERT INTO T (ID, V) SELECT ID, V FROM SrcMixed ORDER BY ID");
        Assert.True(db.Workspace.CommitTrans().Succeeded);

        ActionOutcome dup904 = ActionExecutor.Execute("INSERT INTO T (V) VALUES (904)", db, options: 128);
        Assert.False(dup904.Succeeded);
        Assert.NotNull(dup904.Failure);
        Assert.False(dup904.Failure!.IsNotModelled);
        Assert.Equal(3022, dup904.Failure.Number);

        // Verify exact final rows in T ORDER BY ID matching 5a57fa00d9.a1 calls 41[0..10]:
        List<(int Id, int V)> actualRows = ReadTRows(db);
        List<(int Id, int V)> expectedRows =
        [
            (10, 110),
            (15, 115),
            (20, 120),
            (25, 125),
            (30, 130),
            (31, 901),
            (61, 902),
            (100, 1),
            (101, 2),
            (200, 2000),
            (201, 903),
        ];
        Assert.Equal(expectedRows, actualRows);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        InspectionReport report = Inspector.Inspect(db.Image.Snapshot(), D);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
    }

    [Fact]
    public void Insert_select_explicit_autonumber_below_counter_rollback_persists_downward_counter_on_disk()
    {
        // Companion check: rolled-back downward batch (10, 20, 30 when counter is 101) persists downward counter 30 -> next auto 31
        // (in 5a57fa00d9.a1, Phase 2 SrcBelowRb 40/50/60 ran above counter 31, while Phase 3 SrcMixed 15/25/200 exercised
        // downward reseed + outer Rollback, combining with r-q45 rb-exp-an-begintrans-rollback-accdb).
        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, 1252, FixedDateBits), D);
        using var db = new WritableSqlFixture(empty);

        ExecOk(db, "CREATE TABLE T (ID AUTOINCREMENT CONSTRAINT PK_T PRIMARY KEY, V LONG)");
        ExecOk(db, "CREATE TABLE Src (ID LONG CONSTRAINT PK_S PRIMARY KEY, V LONG)");
        ExecOk(db, "INSERT INTO T (ID, V) VALUES (100, 1)");
        ExecOk(db, "INSERT INTO T (V) VALUES (2)");
        ExecOk(db, "INSERT INTO Src VALUES (10, 110)");
        ExecOk(db, "INSERT INTO Src VALUES (20, 120)");
        ExecOk(db, "INSERT INTO Src VALUES (30, 130)");

        Assert.Null(db.Workspace.BeginTrans());
        ExecOk(db, "INSERT INTO T (ID, V) SELECT ID, V FROM Src ORDER BY ID");
        Assert.True(db.Workspace.Rollback().Succeeded);

        ExecOk(db, "INSERT INTO T (V) VALUES (999)");
        List<(int Id, int V)> rows = ReadTRows(db);
        Assert.Equal([(31, 999), (100, 1), (101, 2)], rows);
    }

    private static void ExecOk(WritableSqlFixture db, string sql)
    {
        ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
        Assert.True(res.Succeeded, $"{sql} failed: {res.Failure}");
    }

    private static List<(int Id, int V)> ReadTRows(WritableSqlFixture db)
    {
        TableDefinition t = db.Table("T")!;
        using TableCursor cur = db.OpenCursor(t, out string? err)!;
        Assert.Null(err);
        var rows = new List<(int, int)>();
        if (cur.MoveFirst() == MoveOutcome.Moved)
        {
            while (!cur.Eof)
            {
                rows.Add(((int)cur.Read(t.Columns[0]).Value.Integer, (int)cur.Read(t.Columns[1]).Value.Integer));
                if (cur.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
        }
        rows.Sort(static (a, b) => a.Item1.CompareTo(b.Item1));
        return rows;
    }
}
