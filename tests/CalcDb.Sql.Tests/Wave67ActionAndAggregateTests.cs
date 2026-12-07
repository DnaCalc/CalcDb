using System.Text.Json;

using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Values;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 67 parity tests for:
/// - Joined UPDATE and subquery DELETE (<c>evidence/r-q74-lab-ready-gate/joined-update-and-subquery-delete-accdb/*.a1.json</c>)
/// - <c>SUM(il.UnitPrice * il.Quantity)</c> Currency*Long and Double*Long/Double arithmetic inside aggregates.
/// </summary>
public sealed class Wave67ActionAndAggregateTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";

    [Fact]
    public void R_q74_joined_update_and_subquery_delete_match_ace_byte_exact()
    {
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots(
            Path.Combine("r-q74-lab-ready-gate", "joined-update-and-subquery-delete-accdb"));

        using var db = new WritableSqlFixture((byte[])snaps["after-setup-close"].Clone());

        ActionOutcome upd = ActionExecutor.Execute(
            "UPDATE C INNER JOIN P ON C.PId = P.Id SET C.Rate = C.Rate + 1 WHERE P.Flag <= 5",
            db,
            options: 128,
            source: ActionErrorSource.Database);
        Assert.True(upd.Succeeded, upd.Failure?.ToString());
        Assert.Equal(3, upd.RecordsAffected);

        var afterUpdRows = db.ReadSelect("SELECT Id, PId, Rate FROM C ORDER BY Id");
        Assert.Equal(4, afterUpdRows.Count);
        Assert.Equal(["10", "1", "11.5"], [afterUpdRows[0][0].Integer!, afterUpdRows[0][1].Integer!, afterUpdRows[0][2].Display!]);
        Assert.Equal(["11", "1", "21"], [afterUpdRows[1][0].Integer!, afterUpdRows[1][1].Integer!, afterUpdRows[1][2].Display!]);
        Assert.Equal(["12", "2", "31.25"], [afterUpdRows[2][0].Integer!, afterUpdRows[2][1].Integer!, afterUpdRows[2][2].Display!]);
        Assert.Equal(["13", "3", "40"], [afterUpdRows[3][0].Integer!, afterUpdRows[3][1].Integer!, afterUpdRows[3][2].Display!]);
        Assert.Equal(snaps["after-update"], db.Image.Snapshot());

        ActionOutcome del = ActionExecutor.Execute(
            "DELETE FROM C WHERE EXISTS (SELECT 1 FROM P WHERE P.Id = C.PId AND P.Id = (SELECT MIN(Id) FROM P))",
            db,
            options: 128,
            source: ActionErrorSource.Database);
        Assert.True(del.Succeeded, del.Failure?.ToString());
        Assert.Equal(2, del.RecordsAffected);

        var afterDelRows = db.ReadSelect("SELECT Id, PId, Rate FROM C ORDER BY Id");
        Assert.Equal(2, afterDelRows.Count);
        Assert.Equal(["12", "2", "31.25"], [afterDelRows[0][0].Integer!, afterDelRows[0][1].Integer!, afterDelRows[0][2].Display!]);
        Assert.Equal(["13", "3", "40"], [afterDelRows[1][0].Integer!, afterDelRows[1][1].Integer!, afterDelRows[1][2].Display!]);

        Assert.Equal(snaps["after-delete-open"], db.Image.Snapshot());
        Assert.Equal(snaps["after-close"], snaps["after-delete-open"]);
    }

    [Fact]
    public void Joined_update_zero_matches_aliases_and_in_subquery_delete_work()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE P (ID LONG CONSTRAINT PK_P PRIMARY KEY, Mult LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE C (ID LONG CONSTRAINT PK_C PRIMARY KEY, PId LONG, UnitPrice CURRENCY, Qty LONG)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO P VALUES (1, 2)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO P VALUES (2, 10)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO C VALUES (101, 1, 5.50, 3)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO C VALUES (102, 2, 2.00, 4)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO C VALUES (103, 99, 1.00, 1)", db).Succeeded);

        // Sum(il.UnitPrice * il.Quantity) binds Currency * Long -> Currency (Type 5).
        var totals = db.ReadSelect("SELECT P.ID, SUM(c.UnitPrice * c.Qty) AS Total FROM P INNER JOIN C AS c ON P.ID = c.PId GROUP BY P.ID ORDER BY P.ID");
        Assert.Equal(2, totals.Count);
        Assert.Equal(["1", "16.5"], [totals[0][0].Integer!, totals[0][1].Display!]);
        Assert.Equal(["2", "8"], [totals[1][0].Integer!, totals[1][1].Display!]);

        using (BoundSelect? curPlan = BoundSelect.Prepare("SELECT SUM(c.UnitPrice * c.Qty) AS Total FROM C AS c", db, out SqlFailure? curFail))
        {
            Assert.Null(curFail);
            Assert.Equal(5, curPlan!.Columns[0].FieldType);
        }

        // Non-matching joined UPDATE affects 0 rows cleanly.
        ActionOutcome zeroUpd = ActionExecutor.Execute(
            "UPDATE (C AS c INNER JOIN P AS p ON c.PId = p.ID) SET c.UnitPrice = c.UnitPrice + 1 WHERE p.Mult = 999",
            db,
            options: 128);
        Assert.True(zeroUpd.Succeeded, zeroUpd.Failure?.ToString());
        Assert.Equal(0, zeroUpd.RecordsAffected);

        // Aliased joined UPDATE modifies matching rows using RHS from joined table.
        ActionOutcome aliasedUpd = ActionExecutor.Execute(
            "UPDATE C AS c INNER JOIN P AS p ON c.PId = p.ID SET c.Qty = c.Qty + p.Mult WHERE c.ID >= 101",
            db,
            options: 128);
        Assert.True(aliasedUpd.Succeeded, aliasedUpd.Failure?.ToString());
        Assert.Equal(2, aliasedUpd.RecordsAffected);

        var rows = db.ReadSelect("SELECT ID, Qty FROM C ORDER BY ID");
        Assert.Equal(["5", "14", "1"], [rows[0][1].Integer!, rows[1][1].Integer!, rows[2][1].Integer!]);

        // IN (SELECT ...) DELETE deletes matching orphan / filtered rows cleanly.
        ActionOutcome delIn = ActionExecutor.Execute(
            "DELETE FROM C WHERE PId IN (SELECT ID FROM P WHERE Mult >= 10)",
            db,
            options: 128);
        Assert.True(delIn.Succeeded, delIn.Failure?.ToString());
        Assert.Equal(1, delIn.RecordsAffected);
        Assert.Equal(["101", "103"], db.ReadSelect("SELECT ID FROM C ORDER BY ID").Select(r => r[0].Integer!).ToArray());
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string evidenceRelDir)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", evidenceRelDir);
        string recordPath = Directory.EnumerateFiles(dir, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(recordPath));
        Dictionary<string, byte[]> result = new(StringComparer.Ordinal);
        string? currentLabel = null;
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            string kind = ev.GetProperty("event").GetString()!;
            if (kind == "files")
            {
                currentLabel = ev.GetProperty("label").GetString()!;
            }
            else if (kind == "handle"
                && currentLabel is not null
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[currentLabel] = Convert.FromHexString(bytesEl.GetString()!);
                currentLabel = null;
            }
        }
        return result;
    }
}
