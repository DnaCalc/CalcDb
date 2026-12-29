using System.Globalization;

namespace CalcDb.Probes.Cards;

/// <summary>
/// W-14 / RC-66 / R-SQL-1 / R-DAO-1 — Wave 220 synthesized live ACE 16 accepted-drift witness
/// (<c>r-q123-rc66-accepted-drift</c>).
/// Builds identical ACCDB (<c>dbVersion120 = 128</c>) and Jet 4 MDB (<c>dbVersion40 = 64</c>) fixtures
/// (<c>r-q123-rc66-drift-accdb</c>, <c>r-q123-rc66-drift-mdb</c>) and captures live ACE 16 DAO Snapshot
/// and Dynaset outputs for all six Book v1.3 RC-66 order/representative-freedom domains:
/// (1) <c>FeedOrderIndex</c>: multi-page filtered indexed <c>GROUP BY</c> float cancellation + <c>FIRST</c>/<c>LAST</c>;
/// (2) <c>FeedOrderJoin</c>: <c>INNER JOIN</c> and <c>RIGHT JOIN</c> (&gt; 16 rows) float cancellation + <c>FIRST</c>/<c>LAST</c>;
/// (3) <c>FeedOrderDerived</c>: derived <c>ORDER BY Seq ASC/DESC</c> feeding outer <c>SUM(Double)</c> &amp; <c>FIRST</c>/<c>LAST</c>;
/// (4) <c>RowOrder</c>: tied joined <c>ORDER BY</c> with &gt; 20 tied rows per bucket;
/// (5) <c>JoinTop</c>: unordered <c>TOP 5</c> over join;
/// (6) <c>RepresentativeSpelling</c>: 24-row joined <c>GROUP BY</c> &amp; <c>DISTINCT</c> over differing ASCII/umlaut casing.
/// </summary>
public sealed class RQ123Rc66AcceptedDrift : ICard
{
    private const string Card = "r-q123-rc66-accepted-drift";
    private const string FixturePrefix = "r-q123-rc66-drift";
    private static readonly string[] Refs = ["W-14", "RC-66", "R-SQL-1", "R-DAO-1"];

    private const string Pos2To53 = "9007199254740992.0";
    private const string Neg2To53 = "-9007199254740992.0";

    public IEnumerable<Probe> Probes()
    {
        yield return CreateFixture("accdb", Dao.Version120);
        yield return CreateFixture("mdb", Dao.Version40);
        yield return DriftWitness("accdb");
        yield return DriftWitness("mdb");
    }

    // -----------------------------------------------------------------------------------------------
    // Fixture creation (ACCDB dbVersion120 = 128 and Jet 4 MDB dbVersion40 = 64)

    private static Probe CreateFixture(string format, int version) =>
        new(Card, "create-drift-" + format, Refs,
            $"RC-66 accepted-drift witness fixture in {format.ToUpperInvariant()} (dbVersion={version}): " +
            "multi-page FactF (66 rows, 180-char Pad, IX_Grp, IX_TagSeq, +/-2^53 float-cancellation groups 1..2 + control group 3 + 50 Tag='B' noise rows), " +
            "DimG (20 rows, Bucket = GId MOD 3), FactJ (60 rows, IX_JGId, IX_JSeq, +/-2^53 physical-vs-Seq cancellation), " +
            "RightDim (25 rows matching DimG with +/-2^53 cancellation), and SpellA/SpellB (24-row 1:1 join with mixed ASCII/umlaut casing).",
            p =>
            {
                p.Modules("before-create").Create().Modules("after-create").Get("eng", "Version")
                    .CallBind("db", "eng", "CreateDatabase", A.Out($"{FixturePrefix}-{format}.{format}"), A.Str(Dao.LangGeneral), A.I4(version))
                    .Get("db", "Version");
                PopulateFixture(p);
                p.Call("db", "Close").Release("db").Release("eng").Modules("after-close").Files("after-close", keep: true);
            })
        { CreatesFixture = true };

    private static void PopulateFixture(P p)
    {
        // 1. FactF: 66 rows with 180-char Pad spanning > 3 data pages; Tag='A' selective (16/66 rows)
        Exec(p, "CREATE TABLE FactF (Id LONG CONSTRAINT PK_FactF PRIMARY KEY, Tag TEXT(8), Grp LONG, Seq LONG, Val DOUBLE, Label TEXT(16), Pad TEXT(200))");
        Exec(p, "CREATE INDEX IX_Grp ON FactF (Grp)");
        Exec(p, "CREATE INDEX IX_TagSeq ON FactF (Tag, Seq)");

        int id = 1;
        string Pad(int rowId) => $"r{rowId:D3}-" + new string('p', 175); // 180 chars

        // Grp = 1, Tag = 'A': physical (+2^53, -2^53, 1.0) => sum 1.0; IX_TagSeq Seq(1,2,3) (+2^53, 1.0, -2^53) => sum 0.0
        Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'A', 1, 1, {Pos2To53}, 'g1-pos', '{Pad(id)}')"); id++;
        Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'A', 1, 3, {Neg2To53}, 'g1-neg', '{Pad(id)}')"); id++;
        Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'A', 1, 2, 1.0, 'g1-one', '{Pad(id)}')"); id++;

        // Interleave first 17 Tag='B' noise rows so FactF Tag='A' groups span distinct data pages
        int noise = 1;
        for (int k = 0; k < 17; k++, noise++, id++)
        {
            int grp = 10 + ((noise - 1) % 10);
            string val = (noise * 10.5).ToString("0.0", CultureInfo.InvariantCulture);
            Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'B', {grp}, {noise}, {val}, 'noise-{noise:D2}', '{Pad(id)}')");
        }

        // Grp = 2, Tag = 'A': physical (+2^53, 1.0, -2^53) => sum 0.0; IX_TagSeq Seq(1,2,3) (+2^53, -2^53, 1.0) => sum 1.0
        Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'A', 2, 1, {Pos2To53}, 'g2-pos', '{Pad(id)}')"); id++;
        Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'A', 2, 3, 1.0, 'g2-one', '{Pad(id)}')"); id++;
        Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'A', 2, 2, {Neg2To53}, 'g2-neg', '{Pad(id)}')"); id++;

        // Next 17 Tag='B' noise rows
        for (int k = 0; k < 17; k++, noise++, id++)
        {
            int grp = 10 + ((noise - 1) % 10);
            string val = (noise * 10.5).ToString("0.0", CultureInfo.InvariantCulture);
            Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'B', {grp}, {noise}, {val}, 'noise-{noise:D2}', '{Pad(id)}')");
        }

        // Grp = 3, Tag = 'A': 10 normal positive financial Double rows (exact dyadic fractions, sum = 5111111110.0)
        string[] controlVals =
        [
            "123456789.25",
            "987654321.50",
            "111111111.125",
            "222222222.375",
            "333333333.50",
            "444444444.75",
            "555555555.25",
            "666666666.50",
            "777777777.125",
            "888888888.625",
        ];
        for (int k = 0; k < controlVals.Length; k++, id++)
        {
            Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'A', 3, {k + 1}, {controlVals[k]}, 'g3-{k + 1:D2}', '{Pad(id)}')");
        }

        // Final 16 Tag='B' noise rows (total 50 noise + 16 Tag='A' = 66 rows)
        for (int k = 0; k < 16; k++, noise++, id++)
        {
            int grp = 10 + ((noise - 1) % 10);
            string val = (noise * 10.5).ToString("0.0", CultureInfo.InvariantCulture);
            Exec(p, $"INSERT INTO FactF (Id, Tag, Grp, Seq, Val, Label, Pad) VALUES ({id}, 'B', {grp}, {noise}, {val}, 'noise-{noise:D2}', '{Pad(id)}')");
        }

        // 2. DimG + FactJ + RightDim
        Exec(p, "CREATE TABLE DimG (GId LONG CONSTRAINT PK_DimG PRIMARY KEY, GName TEXT(16), Bucket LONG)");
        for (int g = 1; g <= 20; g++)
        {
            Exec(p, $"INSERT INTO DimG (GId, GName, Bucket) VALUES ({g}, 'dim-{g:D2}', {g % 3})");
        }

        Exec(p, "CREATE TABLE FactJ (FId LONG CONSTRAINT PK_FactJ PRIMARY KEY, GId LONG, Seq LONG, Val DOUBLE, Tag TEXT(16))");
        Exec(p, "CREATE INDEX IX_JGId ON FactJ (GId)");
        Exec(p, "CREATE INDEX IX_JSeq ON FactJ (Seq)");

        int fid = 1;
        for (int g = 1; g <= 10; g++)
        {
            // Physical order: (+2^53, -2^53, 1.0) => 1.0; Seq order: (+2^53, 1.0, -2^53) => 0.0
            Exec(p, $"INSERT INTO FactJ (FId, GId, Seq, Val, Tag) VALUES ({fid++}, {g}, {100 + g}, {Pos2To53}, 'j-{g:D2}-1')");
            Exec(p, $"INSERT INTO FactJ (FId, GId, Seq, Val, Tag) VALUES ({fid++}, {g}, {300 + g}, {Neg2To53}, 'j-{g:D2}-2')");
            Exec(p, $"INSERT INTO FactJ (FId, GId, Seq, Val, Tag) VALUES ({fid++}, {g}, {200 + g}, 1.0, 'j-{g:D2}-3')");
        }
        for (int g = 11; g <= 20; g++)
        {
            // Physical order: (+2^53, 1.0, -2^53) => 0.0; Seq order: (+2^53, -2^53, 1.0) => 1.0
            Exec(p, $"INSERT INTO FactJ (FId, GId, Seq, Val, Tag) VALUES ({fid++}, {g}, {100 + g}, {Pos2To53}, 'j-{g:D2}-1')");
            Exec(p, $"INSERT INTO FactJ (FId, GId, Seq, Val, Tag) VALUES ({fid++}, {g}, {300 + g}, 1.0, 'j-{g:D2}-2')");
            Exec(p, $"INSERT INTO FactJ (FId, GId, Seq, Val, Tag) VALUES ({fid++}, {g}, {200 + g}, {Neg2To53}, 'j-{g:D2}-3')");
        }

        Exec(p, "CREATE TABLE RightDim (RId LONG CONSTRAINT PK_RightDim PRIMARY KEY, GId LONG, RVal DOUBLE)");
        int rid = 1;
        for (int g = 1; g <= 4; g++)
        {
            Exec(p, $"INSERT INTO RightDim (RId, GId, RVal) VALUES ({rid++}, {g}, {Pos2To53})");
            Exec(p, $"INSERT INTO RightDim (RId, GId, RVal) VALUES ({rid++}, {g}, {Neg2To53})");
            Exec(p, $"INSERT INTO RightDim (RId, GId, RVal) VALUES ({rid++}, {g}, 1.0)");
        }
        for (int g = 5; g <= 8; g++)
        {
            Exec(p, $"INSERT INTO RightDim (RId, GId, RVal) VALUES ({rid++}, {g}, {Pos2To53})");
            Exec(p, $"INSERT INTO RightDim (RId, GId, RVal) VALUES ({rid++}, {g}, 1.0)");
            Exec(p, $"INSERT INTO RightDim (RId, GId, RVal) VALUES ({rid++}, {g}, {Neg2To53})");
        }
        Exec(p, $"INSERT INTO RightDim (RId, GId, RVal) VALUES ({rid++}, 9, 42.5)");

        // 3. SpellA + SpellB (24 rows, 1:1 join with reverse SId order in SpellB)
        Exec(p, "CREATE TABLE SpellA (Id LONG CONSTRAINT PK_SpellA PRIMARY KEY, Code TEXT(16), Amt LONG)");
        Exec(p, "CREATE TABLE SpellB (Id LONG CONSTRAINT PK_SpellB PRIMARY KEY, SId LONG, Flag LONG)");

        (string Code, int Amt)[] spellRows =
        [
            ("alpha", 10),
            ("BETA", 15),
            ("\u00e4pfel", 5),
            ("ALPHA", 20),
            ("beta", 25),
            ("\u00c4PFEL", 15),
            ("Alpha", 30),
            ("Beta", 35),
            ("\u00c4pfel", 25),
            ("ALPHA", 40),
            ("beta", 45),
            ("\u00e4pfel", 35),
            ("alpha", 50),
            ("BETA", 55),
            ("\u00c4PFEL", 45),
            ("Alpha", 60),
            ("beta", 65),
            ("\u00e4pfel", 55),
            ("ALPHA", 70),
            ("BETA", 75),
            ("\u00c4PFEL", 65),
            ("alpha", 80),
            ("beta", 85),
            ("\u00c4pfel", 75),
        ];

        for (int i = 0; i < spellRows.Length; i++)
        {
            int sid = i + 1;
            Exec(p, $"INSERT INTO SpellA (Id, Code, Amt) VALUES ({sid}, '{spellRows[i].Code}', {spellRows[i].Amt})");
        }
        for (int i = 0; i < spellRows.Length; i++)
        {
            int bid = i + 1;
            int sid = spellRows.Length - i; // Reverse SId order so SpellB scan sees opposite first spellings
            Exec(p, $"INSERT INTO SpellB (Id, SId, Flag) VALUES ({bid}, {sid}, {bid % 2})");
        }
    }

    // -----------------------------------------------------------------------------------------------
    // Read-only DAO Snapshot + Dynaset drift witness queries

    private static Probe DriftWitness(string format) =>
        new(Card, "rc66-accepted-drift-" + format, Refs,
            $"Live ACE 16 RC-66 accepted-drift witness ({format.ToUpperInvariant()}): read-only DAO Snapshot & Dynaset GetRows(100) across Q1 FeedOrderIndex, Q2 FeedOrderJoin (INNER + RIGHT on FactJ & RightDim), Q3 FeedOrderDerived (Seq ASC/DESC), Q4 RowOrder (>20 tied joined rows per bucket), Q5 JoinTop (unordered TOP 5 over join), and Q6 RepresentativeSpelling (24-row joined GROUP BY & DISTINCT with ASCII/umlaut casing).",
            p =>
            {
                p.Engine().Get("eng", "Version")
                    .OpenDb(readOnly: true)
                    .Get("db", "Version");

                // Q1: FeedOrderIndex — filtered multi-page indexed GROUP BY float cancellation + First/Last (Snapshot & Dynaset)
                const string q1 = "SELECT Grp, SUM(Val) AS S, FIRST(Val) AS F, LAST(Val) AS L FROM FactF WHERE Tag = 'A' GROUP BY Grp ORDER BY Grp";
                QueryGetRows(p, "q1_snap", q1, Dao.OpenSnapshot);
                QueryGetRows(p, "q1_dyna", q1, Dao.OpenDynaset);

                // Q2: FeedOrderJoin — INNER JOIN > 16 rows + RIGHT JOIN float cancellation + First/Last
                const string q2a = "SELECT D.GId, SUM(F.Val) AS S, FIRST(F.Val) AS F, LAST(F.Val) AS L FROM DimG AS D INNER JOIN FactJ AS F ON D.GId = F.GId GROUP BY D.GId ORDER BY D.GId";
                const string q2b = "SELECT D.Bucket, SUM(F.Val) AS S FROM DimG AS D INNER JOIN FactJ AS F ON D.GId = F.GId GROUP BY D.Bucket ORDER BY D.Bucket";
                const string q2c = "SELECT F.GId, SUM(F.Val) AS S FROM DimG AS D RIGHT JOIN FactJ AS F ON D.GId = F.GId GROUP BY F.GId ORDER BY F.GId";
                const string q2d = "SELECT R.GId, SUM(R.RVal) AS S, FIRST(R.RVal) AS F, LAST(R.RVal) AS L FROM DimG AS D RIGHT JOIN RightDim AS R ON D.GId = R.GId GROUP BY R.GId ORDER BY R.GId";
                QueryGetRows(p, "q2a_snap", q2a, Dao.OpenSnapshot);
                QueryGetRows(p, "q2a_dyna", q2a, Dao.OpenDynaset);
                QueryGetRows(p, "q2b_snap", q2b, Dao.OpenSnapshot);
                QueryGetRows(p, "q2c_snap", q2c, Dao.OpenSnapshot);
                QueryGetRows(p, "q2d_snap", q2d, Dao.OpenSnapshot);

                // Q3: FeedOrderDerived — derived ORDER BY feeding outer SUM(Double) & First/Last
                const string q3a = "SELECT Grp, SUM(Val) AS S, FIRST(Val) AS F, LAST(Val) AS L FROM (SELECT Grp, Seq, Val FROM FactF WHERE Tag = 'A' ORDER BY Seq ASC) AS sub GROUP BY Grp ORDER BY Grp";
                const string q3b = "SELECT Grp, SUM(Val) AS S, FIRST(Val) AS F, LAST(Val) AS L FROM (SELECT Grp, Seq, Val FROM FactF WHERE Tag = 'A' ORDER BY Seq DESC) AS sub GROUP BY Grp ORDER BY Grp";
                QueryGetRows(p, "q3a_snap", q3a, Dao.OpenSnapshot);
                QueryGetRows(p, "q3a_dyna", q3a, Dao.OpenDynaset);
                QueryGetRows(p, "q3b_snap", q3b, Dao.OpenSnapshot);
                QueryGetRows(p, "q3b_dyna", q3b, Dao.OpenDynaset);

                // Q4: RowOrder — tied joined ORDER BY with > 20 tied rows (60 total rows)
                const string q4 = "SELECT D.Bucket, D.GId, F.FId FROM DimG AS D INNER JOIN FactJ AS F ON D.GId = F.GId ORDER BY D.Bucket ASC";
                QueryGetRows(p, "q4_snap", q4, Dao.OpenSnapshot);
                QueryGetRows(p, "q4_dyna", q4, Dao.OpenDynaset);

                // Q5: JoinTop — unordered TOP 5 over join
                const string q5 = "SELECT TOP 5 D.GId, F.FId FROM DimG AS D INNER JOIN FactJ AS F ON D.GId = F.GId";
                QueryGetRows(p, "q5_snap", q5, Dao.OpenSnapshot);
                QueryGetRows(p, "q5_dyna", q5, Dao.OpenDynaset);

                // Q6: RepresentativeSpelling — 24-row joined GROUP BY & DISTINCT with differing case/umlaut
                const string q6a = "SELECT A.Code, SUM(A.Amt) AS TotalAmt FROM SpellA AS A INNER JOIN SpellB AS B ON A.Id = B.SId GROUP BY A.Code ORDER BY A.Code";
                const string q6b = "SELECT DISTINCT A.Code FROM SpellA AS A INNER JOIN SpellB AS B ON A.Id = B.SId ORDER BY A.Code";
                QueryGetRows(p, "q6a_snap", q6a, Dao.OpenSnapshot);
                QueryGetRows(p, "q6a_dyna", q6a, Dao.OpenDynaset);
                QueryGetRows(p, "q6b_snap", q6b, Dao.OpenSnapshot);
                QueryGetRows(p, "q6b_dyna", q6b, Dao.OpenDynaset);

                p.Finish("db");
            })
        { Fixtures = [("main", $"{FixturePrefix}-{format}")] };

    private static void Exec(P p, string sql) =>
        p.Call("db", "Execute", A.Str(sql), A.I4(Dao.FailOnError));

    private static void QueryGetRows(P p, string rs, string sql, int rsType) =>
        p.OpenRs(rs, "db", sql, rsType)
            .Call(rs, "GetRows", A.I4(100))
            .Call(rs, "Close").Release(rs);
}
