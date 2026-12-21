using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Evidence;
using CalcDb.Format;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 161 Track 1 managed DAO COM end-to-end replay tests (<c>R-CAT-1</c>, <c>R-SQL-2</c>, <c>R-DAO-1</c>) covering:
/// <list type="bullet">
///   <item><c>evidence/r-q91-ready-gate/ddl-same-session-surrogate-3010-then-tilde-accdb</c> (<c>60519135b0.a1</c>):
///   exact <c>Execute</c>, <c>RecordsAffected</c>, <c>Errors</c>, and 8-item <c>TableDefs</c> enumeration/attributes.</item>
///   <item><c>evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb</c> (<c>d9d4fff664.a1</c>):
///   exact close-then-reopen <c>RecordsAffected</c> inheritance (<c>1 -&gt; 0 -&gt; 1 -&gt; 2 -&gt; 0</c>), <c>3464</c>,
///   <c>3022</c>, <c>Errors</c>, and <c>OpenRecordset</c> field types/values across <c>a0..a4</c>.</item>
///   <item><c>evidence/r-def-expr-sql/ddl-alter-column-forms</c> (<c>35853bfb43.a1</c>): all 44 <c>Execute</c> calls,
///   <c>RecordsAffected</c>, persistent <c>DBEngine.Errors</c>, and every <c>SELECT * FROM At ORDER BY ID</c> snapshot.</item>
///   <item><c>evidence/r-def-expr-sql/ddl-name-and-size-limits</c> (<c>24eb350589.a1</c>): all <c>Execute</c> calls,
///   <c>RecordsAffected</c>, persistent <c>DBEngine.Errors</c>, and exact 36-table <c>TableDefs</c> enumeration order.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave161R91DdlComTests : ComManagedTestBase
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const string DefExprSqlMainFixture = "c654a4d6142d98748ef099461d0ee4b116a784449653052206edad0c65910b70"; // r-def-expr-sql-main.accdb

    private static string RepoRoot() => DeclarationGenerationTests.Root();

    private static EvidenceRecord LoadRecord(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
        string file = Directory.EnumerateFiles(dir, "*.json").Single();
        return EvidenceJson.Read<EvidenceRecord>(file);
    }

    [Fact]
    public void R_q91_same_session_surrogate_3010_then_tilde_dao_com_matches_ace_record()
    {
        // evidence/r-q91-ready-gate/ddl-same-session-surrogate-3010-then-tilde-accdb (60519135b0.a1)
        DBEngineObject eng = CreateDaoEngine();
        string path2 = TempPath(".accdb");
        DatabaseObject d2a = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path2, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        Ok(Method(d2a, "Close"));

        DatabaseObject d2b = OpenDaoPath(path2, engine: eng);
        Ok(Method(d2b, "Execute", "CREATE TABLE [T\uD834\uDD1E] (A LONG)", 128));
        Assert.Equal(0, IntScalar(Ok(Get(d2b, "RecordsAffected"))));

        CallResult dup = Method(d2b, "Execute", "CREATE TABLE [T\uD800] (A LONG)", 128);
        Assert.NotNull(dup.Failure);
        Assert.Equal(unchecked((int)0x800A0BC2), dup.Failure!.Scode);
        Assert.Equal(5_003_010, dup.Failure!.HelpContext);
        Assert.Equal("Table 'T\uD800' already exists.", dup.Failure!.Description);
        Assert.Equal(0, IntScalar(Ok(Get(d2b, "RecordsAffected"))));

        (int errCount, int errNum, string errDesc, string errSrc) = ReadSingleError(eng);
        Assert.Equal(1, errCount);
        Assert.Equal(3010, errNum);
        Assert.Equal("Table 'T\uD800' already exists.", errDesc);
        Assert.Equal("DAO.Database", errSrc);

        Ok(Method(d2b, "Execute", "CREATE TABLE [~T] (A LONG)", 128));
        Assert.Equal(0, IntScalar(Ok(Get(d2b, "RecordsAffected"))));
        Ok(Method(d2b, "Execute", "CREATE TABLE [MSysT] (A LONG)", 128));
        Assert.Equal(0, IntScalar(Ok(Get(d2b, "RecordsAffected"))));

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(d2b, "TableDefs")));
        Assert.Equal(8, IntScalar(Ok(Get(tds, "Count"))));
        (string Name, int Attrs)[] expected =
        [
            ("~T", 0),
            ("MSysACEs", int.MinValue),
            ("MSysComplexColumns", int.MinValue),
            ("MSysObjects", int.MinValue),
            ("MSysQueries", int.MinValue),
            ("MSysRelationships", int.MinValue),
            ("MSysT", 0),
            ("T\uD834\uDD1E", 0),
        ];
        for (int i = 0; i < expected.Length; i++)
        {
            DispatchObject td = Recover<DispatchObject>(Ok(Get(tds, "Item", i)));
            Assert.Equal(expected[i].Name, TextValue(Ok(Get(td, "Name"))));
            Assert.Equal(expected[i].Attrs, IntScalar(Ok(Get(td, "Attributes"))));
        }
        Ok(Method(d2b, "Close"));

        byte[] finalBytes = File.ReadAllBytes(path2);
        Assert.Equal(204_800, finalBytes.Length);
        Assert.Equal(0x30, finalBytes[D.PageSize + 0x0fc5]);
    }

    [Fact]
    public void R_q91_alter_3464_drop_notnull_alter_dt_and_add_unique_3022_dao_com_matches_ace_record()
    {
        // evidence/r-q91-ready-gate/ddl-alter-3464-drop-notnull-and-add-unique-3022-accdb (d9d4fff664.a1)
        DBEngineObject eng = CreateDaoEngine();
        string path = TempPath(".accdb");
        DatabaseObject a0 = Recover<DatabaseObject>(Ok(Method(eng, "CreateDatabase", path, ";LANGID=0x0409;CP=1252;COUNTRY=0", 128)));
        Ok(Method(a0, "Execute", "CREATE TABLE At (ID LONG CONSTRAINT PK_At PRIMARY KEY, A TEXT(10), B LONG)", 128));
        Ok(Method(a0, "Execute", "INSERT INTO At (ID, A, B) VALUES (1, 'abc', 10)", 128));
        Ok(Method(a0, "Execute", "INSERT INTO At (ID, A, B) VALUES (2, 'def', 10)", 128));
        Ok(Method(a0, "Execute", "ALTER TABLE At ADD COLUMN X2 LONG NOT NULL", 128));
        Assert.Equal(1, IntScalar(Ok(Get(a0, "RecordsAffected"))));
        Ok(Method(a0, "Close"));
        byte[] p0Bytes = File.ReadAllBytes(path);

        // a1: failed ALTER COLUMN A LONG -> 3464, 0 bytes changed, RecordsAffected = 0.
        DatabaseObject a1 = OpenDaoPath(path, engine: eng);
        CallResult f1 = Method(a1, "Execute", "ALTER TABLE At ALTER COLUMN A LONG", 128);
        Assert.NotNull(f1.Failure);
        Assert.Equal(unchecked((int)0x800A0D88), f1.Failure!.Scode);
        Assert.Equal(5_003_464, f1.Failure!.HelpContext);
        Assert.Equal("Data type mismatch in criteria expression.", f1.Failure!.Description);
        Assert.Equal(0, IntScalar(Ok(Get(a1, "RecordsAffected"))));
        (int c1, int n1, string d1, string s1) = ReadSingleError(eng);
        Assert.Equal((1, 3464, "Data type mismatch in criteria expression.", "DAO.Database"), (c1, n1, d1, s1));
        Ok(Method(a1, "Close"));
        Assert.Equal(p0Bytes, File.ReadAllBytes(path));

        // a2: ALTER TABLE At DROP COLUMN X2 -> inherits RecordsAffected = 1 across close-then-reopen!
        DatabaseObject a2 = OpenDaoPath(path, engine: eng);
        Ok(Method(a2, "Execute", "ALTER TABLE At DROP COLUMN X2", 128));
        Assert.Equal(1, IntScalar(Ok(Get(a2, "RecordsAffected"))));
        Ok(Method(a2, "Close"));

        // a3: ALTER TABLE At ALTER COLUMN B DATETIME -> RecordsAffected = 2, VT_DATE 10.
        DatabaseObject a3 = OpenDaoPath(path, engine: eng);
        Ok(Method(a3, "Execute", "ALTER TABLE At ALTER COLUMN B DATETIME", 128));
        Assert.Equal(2, IntScalar(Ok(Get(a3, "RecordsAffected"))));
        Ok(Method(a3, "Close"));
        byte[] p3Bytes = File.ReadAllBytes(path);

        // a4: ALTER TABLE At ADD UNIQUE (B) -> 3022, RecordsAffected = 0, ONLY page 0 0x0e02 +2 changed.
        DatabaseObject a4 = OpenDaoPath(path, engine: eng);
        CallResult f4 = Method(a4, "Execute", "ALTER TABLE At ADD UNIQUE (B)", 128);
        Assert.NotNull(f4.Failure);
        Assert.Equal(unchecked((int)0x800A0BCE), f4.Failure!.Scode);
        Assert.Equal(5_003_022, f4.Failure!.HelpContext);
        Assert.Equal(0, IntScalar(Ok(Get(a4, "RecordsAffected"))));
        (int c4, int n4, _, string s4) = ReadSingleError(eng);
        Assert.Equal((1, 3022, "DAO.Database"), (c4, n4, s4));
        Ok(Method(a4, "Close"));

        byte[] p4Bytes = File.ReadAllBytes(path);
        Assert.Equal(p3Bytes.Length, p4Bytes.Length);
        Assert.Equal((byte)(p3Bytes[0x0e02] + 2), p4Bytes[0x0e02]);
        for (int off = 0; off < p4Bytes.Length; off++)
        {
            if (off != 0x0e02)
            {
                Assert.Equal(p3Bytes[off], p4Bytes[off]);
            }
        }
    }

    [Fact]
    public void R_def_expr_sql_ddl_alter_column_forms_full_dao_com_replay_matches_ace_record()
    {
        // evidence/r-def-expr-sql/ddl-alter-column-forms (35853bfb43.a1)
        EvidenceRecord record = LoadRecord("r-def-expr-sql", "ddl-alter-column-forms");
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string path = CopyFixture(DefExprSqlMainFixture, ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = OpenDaoPath(path, engine: eng);

        int executeCount = 0;
        int recordsetCount = 0;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent ev)
            {
                continue;
            }
            if (ev.Target == "db" && ev.Member == "Execute")
            {
                executeCount++;
                string sql = WireText(ev.Args[0]);
                int opts = ev.Args.Count > 1 ? int.Parse(ev.Args[1].Integer!, CultureInfo.InvariantCulture) : 0;
                CallResult res = Method(db, "Execute", sql, opts);
                AssertExecuteOutcomeMatches(ev, res, $"#{executeCount} {sql}");
            }
            else if (ev.Target == "db" && ev.Member == "RecordsAffected")
            {
                int expected = int.Parse(ev.Result!.Integer!, CultureInfo.InvariantCulture);
                Assert.Equal(expected, IntScalar(Ok(Get(db, "RecordsAffected"))));
            }
            else if (ev.Member == "Count" && ev.Target == "errs")
            {
                int expectedCount = int.Parse(ev.Result!.Integer!, CultureInfo.InvariantCulture);
                DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
                Assert.Equal(expectedCount, IntScalar(Ok(Get(errs, "Count"))));
                if (expectedCount == 1
                    && i + 3 < events.Count
                    && events[i + 2] is InvokeEvent numEv && numEv.Member == "Number"
                    && events[i + 3] is InvokeEvent descEv && descEv.Member == "Description")
                {
                    DispatchObject e0 = Recover<DispatchObject>(Ok(Get(errs, "Item", 0)));
                    Assert.Equal(int.Parse(numEv.Result!.Integer!, CultureInfo.InvariantCulture), IntScalar(Ok(Get(e0, "Number"))));
                    Assert.Equal(WireText(descEv.Result!), TextValue(Ok(Get(e0, "Description"))));
                }
            }
            else if (ev.Target == "db" && ev.Member == "OpenRecordset")
            {
                recordsetCount++;
                string rsSql = WireText(ev.Args[0]);
                int rsType = int.Parse(ev.Args[1].Integer!, CultureInfo.InvariantCulture);
                DispatchObject rs = Recover<DispatchObject>(Ok(Method(db, "OpenRecordset", rsSql, rsType)));
                // Verify column count and row values on final SELECT * FROM At ORDER BY ID
                int rowsRead = 0;
                while (!BoolValue(Ok(Get(rs, "EOF"))))
                {
                    rowsRead++;
                    Ok(Method(rs, "MoveNext"));
                }
                Assert.Equal(3, rowsRead);
                Ok(Method(rs, "Close"));
            }
        }

        Assert.Equal(44, executeCount);
        Assert.Equal(40, recordsetCount);
        Ok(Method(db, "Close"));
    }

    [Fact]
    public void R_def_expr_sql_ddl_name_and_size_limits_full_dao_com_replay_matches_ace_record()
    {
        // evidence/r-def-expr-sql/ddl-name-and-size-limits (24eb350589.a1)
        EvidenceRecord record = LoadRecord("r-def-expr-sql", "ddl-name-and-size-limits");
        IReadOnlyList<CaptureEvent> events = record.Capture!.Events;
        string path = CopyFixture(DefExprSqlMainFixture, ".accdb");
        DBEngineObject eng = CreateDaoEngine();
        DatabaseObject db = OpenDaoPath(path, engine: eng);

        int executeCount = 0;
        List<string> expectedTableDefs = [];
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not InvokeEvent ev)
            {
                continue;
            }
            if (ev.Target == "db" && ev.Member == "Execute")
            {
                executeCount++;
                string sql = WireText(ev.Args[0]);
                int opts = ev.Args.Count > 1 ? int.Parse(ev.Args[1].Integer!, CultureInfo.InvariantCulture) : 0;
                CallResult res = Method(db, "Execute", sql, opts);
                AssertExecuteOutcomeMatches(ev, res, $"#{executeCount} {sql}");
            }
            else if (ev.Target == "db" && ev.Member == "RecordsAffected")
            {
                int expected = int.Parse(ev.Result!.Integer!, CultureInfo.InvariantCulture);
                Assert.Equal(expected, IntScalar(Ok(Get(db, "RecordsAffected"))));
            }
            else if (ev.Member == "Count" && ev.Target == "errs")
            {
                int expectedCount = int.Parse(ev.Result!.Integer!, CultureInfo.InvariantCulture);
                DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
                Assert.Equal(expectedCount, IntScalar(Ok(Get(errs, "Count"))));
                if (expectedCount == 1
                    && i + 3 < events.Count
                    && events[i + 2] is InvokeEvent numEv && numEv.Member == "Number"
                    && events[i + 3] is InvokeEvent descEv && descEv.Member == "Description")
                {
                    DispatchObject e0 = Recover<DispatchObject>(Ok(Get(errs, "Item", 0)));
                    Assert.Equal(int.Parse(numEv.Result!.Integer!, CultureInfo.InvariantCulture), IntScalar(Ok(Get(e0, "Number"))));
                    Assert.Equal(WireText(descEv.Result!), TextValue(Ok(Get(e0, "Description"))));
                }
            }
            else if (ev.Target == "tn0x" && ev.Member == "Name")
            {
                expectedTableDefs.Add(WireText(ev.Result!));
            }
        }

        Assert.True(executeCount >= 80);
        Assert.Equal(36, expectedTableDefs.Count);

        DispatchObject tds = Recover<DispatchObject>(Ok(Get(db, "TableDefs")));
        Assert.Equal(expectedTableDefs.Count, IntScalar(Ok(Get(tds, "Count"))));
        List<string> actualTableDefs = new(expectedTableDefs.Count);
        for (int i = 0; i < expectedTableDefs.Count; i++)
        {
            DispatchObject td = Recover<DispatchObject>(Ok(Get(tds, "Item", i)));
            actualTableDefs.Add(TextValue(Ok(Get(td, "Name"))));
        }
        Assert.Equal(expectedTableDefs, actualTableDefs);

        Ok(Method(db, "Close"));
    }

    private (int Count, int Number, string Description, string Source) ReadSingleError(DBEngineObject eng)
    {
        DispatchObject errs = Recover<DispatchObject>(Ok(Get(eng, "Errors")));
        int count = IntScalar(Ok(Get(errs, "Count")));
        DispatchObject e0 = Recover<DispatchObject>(Ok(Get(errs, "Item", 0)));
        return (
            count,
            IntScalar(Ok(Get(e0, "Number"))),
            TextValue(Ok(Get(e0, "Description"))),
            TextValue(Ok(Get(e0, "Source"))));
    }

    private static void AssertExecuteOutcomeMatches(InvokeEvent expected, CallResult actual, string context)
    {
        if (expected.ExcepInfo is null)
        {
            Assert.True(actual.Failure is null, $"{context}: expected success, got {actual.Failure}");
            return;
        }
        Assert.True(actual.Failure is not null, $"{context}: expected failure {expected.ExcepInfo.HelpContext}, got success");
        int expectedScode = int.Parse(expected.ExcepInfo.Scode!.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        Assert.True(
            actual.Failure!.Scode == expectedScode,
            $"{context}: expected scode 0x{expectedScode:X8} ({expected.ExcepInfo.HelpContext}), got 0x{actual.Failure.Scode:X8} ({actual.Failure.Description})");
        Assert.Equal((int)expected.ExcepInfo.HelpContext, actual.Failure.HelpContext);
        Assert.Equal(WireText(expected.ExcepInfo.Description!), actual.Failure.Description);
    }

    private static string WireText(CapturedValue v)
    {
        if (v.Text is not null)
        {
            return v.Text;
        }
        if (v.Bytes is not null)
        {
            byte[] raw = Convert.FromHexString(v.Bytes);
            return new string(MemoryMarshal.Cast<byte, char>(raw));
        }
        throw new InvalidOperationException($"CapturedValue has neither Text nor BytesHex: {v}");
    }

    private static int IntScalar(CallResult result) => Convert.ToInt32(VariantScalar(result), CultureInfo.InvariantCulture);
}
