using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Sql;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 218 Track 1 (<c>R-CAT-1</c>, <c>CAT-IDX</c>, <c>SQL-DDL</c>):
/// Standalone Text and Long <c>UNIQUE</c> DDL without <c>PRIMARY KEY</c> across DAO SQL and ADO SQL on both
/// ACCDB and Jet 4 MDB, replaying all 12 sealed records of <c>evidence/r-q122-standalone-unique-ddl/</c> with
/// structural image parity (<see cref="NativeImageComparison"/>, 0 findings), DML enforcement (<c>3022</c>,
/// <c>3314</c>, multi-<c>Null</c>, partial-<c>Null</c>, empty string), <c>DROP CONSTRAINT</c> / <c>DROP INDEX</c>,
/// non-probe generality checks, and negative-boundary guards.
/// </summary>
public sealed partial class Wave218StandaloneUniqueDdlTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const int DbFailOnError = 128;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";

    [GeneratedRegex("^Index_[0-9A-F]{8}_[0-9A-F]{4}_[0-9A-F]{4}$")]
    private static partial Regex GeneratedIndexNameRegex();

    [Theory]
    [InlineData("text-unique-ddl-dao-accdb", ActionErrorSource.Database)]
    [InlineData("text-unique-ddl-dao-mdb", ActionErrorSource.Database)]
    [InlineData("text-unique-ddl-ado-accdb", ActionErrorSource.Ado)]
    [InlineData("text-unique-ddl-ado-mdb", ActionErrorSource.Ado)]
    public void R_q122_text_standalone_unique_ddl_matches_ace_every_snapshot_with_zero_findings(
        string question,
        ActionErrorSource source)
    {
        // evidence/r-q122-standalone-unique-ddl/text-unique-ddl-dao-accdb (c249d3dcb3.a1)
        // evidence/r-q122-standalone-unique-ddl/text-unique-ddl-dao-mdb (2ee8eab8a8.a1)
        // evidence/r-q122-standalone-unique-ddl/text-unique-ddl-ado-accdb (8f2b82f1b1.a1)
        // evidence/r-q122-standalone-unique-ddl/text-unique-ddl-ado-mdb (dbe27d7048.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q122-standalone-unique-ddl", question);
        (string Table, string Label, string Sql, string? ExpectedIndexName, bool ExpectedRequired)[] steps =
        [
            ("T1", "create-t1", "CREATE TABLE T1 (id LONG, k TEXT(16) CONSTRAINT UQ_T1 UNIQUE)", "UQ_T1", false),
            ("T2", "create-t2", "CREATE TABLE T2 (id LONG, k TEXT(16) UNIQUE)", null, false),
            ("T3", "create-t3", "CREATE TABLE T3 (id LONG, k TEXT(16), CONSTRAINT UQ_T3 UNIQUE (k))", "UQ_T3", false),
            ("T4", "create-t4", "CREATE TABLE T4 (id LONG, k TEXT(16), UNIQUE (k))", null, false),
            ("T5", "create-t5", "CREATE TABLE T5 (k TEXT(16) CONSTRAINT UQ_T5 UNIQUE, id LONG)", "UQ_T5", false),
            ("T6", "create-t6", "CREATE TABLE T6 (id LONG, k TEXT(16) NOT NULL CONSTRAINT UQ_T6 UNIQUE)", "UQ_T6", true),
            ("T7", "create-t7", "CREATE TABLE T7 (id LONG, k TEXT(16) NOT NULL UNIQUE)", null, true),
            ("T8", "create-t8", "CREATE TABLE T8 (id LONG, k TEXT(16) NOT NULL, CONSTRAINT UQ_T8 UNIQUE (k))", "UQ_T8", true),
        ];

        using var db = new WritableSqlFixture((byte[])snaps["input"].Clone());
        foreach ((string tableName, string label, string sql, string? expectedName, bool expectedRequired) in steps)
        {
            db.DateBitsProvider = () => ReadObjectDateUpdate(snaps[label], tableName);
            ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError, source: source);
            Assert.True(res.Succeeded, $"{question}/{label}: {res.Failure}");

            TableDefinition tbl = db.Table(tableName)!;
            LogicalIndex li = Assert.Single(tbl.LogicalIndexes);
            if (expectedName is not null)
            {
                Assert.Equal(expectedName, li.Name);
            }
            else
            {
                Assert.Matches(GeneratedIndexNameRegex(), li.Name);
            }
            Assert.Equal((byte)0, li.IndexType);
            PhysicalIndex pi = tbl.PhysicalOf(li)!;
            Assert.Equal((byte)0x81, pi.Flags);
            Assert.Single(pi.Columns);
            ColumnDescriptor kCol = tbl.FindColumn("k")!;
            Assert.Equal(kCol.PhysicalNumber, pi.Columns[0].PhysicalNumber);
            Assert.True(pi.Columns[0].Ascending);

            TableEditContext ctx = db.EditContext(tableName, out string? ctxFail)!;
            Assert.Null(ctxFail);
            ColumnSemantics kSem = ctx.Semantics.Columns[kCol.Ordinal];
            Assert.Equal(expectedRequired, kSem.Required);
            Assert.Null(kSem.AllowZeroLength);

            AssertNativeImageMatched($"{question}/{label}", snaps[label], db.Image.Snapshot());
        }

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertNativeImageMatched($"{question}/closed", snaps["closed"], db.Image.Snapshot());
    }

    [Theory]
    [InlineData("long-unique-ddl-dao-accdb", ActionErrorSource.Database)]
    [InlineData("long-unique-ddl-dao-mdb", ActionErrorSource.Database)]
    [InlineData("long-unique-ddl-ado-accdb", ActionErrorSource.Ado)]
    [InlineData("long-unique-ddl-ado-mdb", ActionErrorSource.Ado)]
    public void R_q122_long_standalone_unique_ddl_matches_ace_every_snapshot_with_zero_findings(
        string question,
        ActionErrorSource source)
    {
        // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-accdb (80793e22c2.a1)
        // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-dao-mdb (8a343b0d0d.a1)
        // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-ado-accdb (c167a5fac7.a1)
        // evidence/r-q122-standalone-unique-ddl/long-unique-ddl-ado-mdb (c91aec7739.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q122-standalone-unique-ddl", question);
        (string Table, string Label, string Sql, string? ExpectedIndexName, string[] ExpectedCols, bool ExpectedRequired)[] steps =
        [
            ("L1", "create-l1", "CREATE TABLE L1 (id LONG, k LONG CONSTRAINT UQ_L1 UNIQUE)", "UQ_L1", ["k"], false),
            ("L2", "create-l2", "CREATE TABLE L2 (id LONG, k LONG UNIQUE)", null, ["k"], false),
            ("L3", "create-l3", "CREATE TABLE L3 (id LONG, k LONG, CONSTRAINT UQ_L3 UNIQUE (k))", "UQ_L3", ["k"], false),
            ("L4", "create-l4", "CREATE TABLE L4 (id LONG, k LONG, UNIQUE (k))", null, ["k"], false),
            ("L5", "create-l5", "CREATE TABLE L5 (k1 LONG, k2 LONG, CONSTRAINT UQ_L5 UNIQUE (k1, k2))", "UQ_L5", ["k1", "k2"], false),
            ("L6", "create-l6", "CREATE TABLE L6 (k1 LONG, k2 LONG, UNIQUE (k1, k2))", null, ["k1", "k2"], false),
            ("L7", "create-l7", "CREATE TABLE L7 (id LONG, k LONG NOT NULL CONSTRAINT UQ_L7 UNIQUE)", "UQ_L7", ["k"], true),
            ("L8", "create-l8", "CREATE TABLE L8 (id LONG, k LONG NOT NULL UNIQUE)", null, ["k"], true),
            ("L9", "create-l9", "CREATE TABLE L9 (id LONG, k LONG NOT NULL, CONSTRAINT UQ_L9 UNIQUE (k))", "UQ_L9", ["k"], true),
        ];

        using var db = new WritableSqlFixture((byte[])snaps["input"].Clone());
        foreach ((string tableName, string label, string sql, string? expectedName, string[] expectedCols, bool expectedRequired) in steps)
        {
            db.DateBitsProvider = () => ReadObjectDateUpdate(snaps[label], tableName);
            ActionOutcome res = ActionExecutor.Execute(sql, db, DbFailOnError, source: source);
            Assert.True(res.Succeeded, $"{question}/{label}: {res.Failure}");

            TableDefinition tbl = db.Table(tableName)!;
            LogicalIndex li = Assert.Single(tbl.LogicalIndexes);
            if (expectedName is not null)
            {
                Assert.Equal(expectedName, li.Name);
            }
            else
            {
                Assert.Matches(GeneratedIndexNameRegex(), li.Name);
            }
            Assert.Equal((byte)0, li.IndexType);
            PhysicalIndex pi = tbl.PhysicalOf(li)!;
            Assert.Equal((byte)0x81, pi.Flags);
            Assert.Equal(expectedCols.Length, pi.Columns.Count);
            for (int i = 0; i < expectedCols.Length; i++)
            {
                ColumnDescriptor c = tbl.FindColumn(expectedCols[i])!;
                Assert.Equal(c.PhysicalNumber, pi.Columns[i].PhysicalNumber);
                Assert.True(pi.Columns[i].Ascending);
            }

            TableEditContext ctx = db.EditContext(tableName, out string? ctxFail)!;
            Assert.Null(ctxFail);
            ColumnDescriptor checkCol = tbl.FindColumn(expectedCols[0])!;
            Assert.Equal(expectedRequired, ctx.Semantics.Columns[checkCol.Ordinal].Required);

            AssertNativeImageMatched($"{question}/{label}", snaps[label], db.Image.Snapshot());
        }

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertNativeImageMatched($"{question}/closed", snaps["closed"], db.Image.Snapshot());
    }

    [Theory]
    [InlineData("text-unique-dml-and-drop-accdb")]
    [InlineData("text-unique-dml-and-drop-mdb")]
    public void R_q122_text_standalone_unique_dml_and_drop_matches_ace(string question)
    {
        // evidence/r-q122-standalone-unique-ddl/text-unique-dml-and-drop-accdb (90a0d462ea.a1)
        // evidence/r-q122-standalone-unique-ddl/text-unique-dml-and-drop-mdb (1d61d2c77c.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q122-standalone-unique-ddl", question);
        using var db = new WritableSqlFixture((byte[])snaps["input"].Clone());

        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["created"], "TUq");
        AssertOk(ActionExecutor.Execute("CREATE TABLE TUq (id LONG, k TEXT(16) CONSTRAINT UQ_T UNIQUE)", db, DbFailOnError));
        AssertNativeImageMatched($"{question}/created", snaps["created"], db.Image.Snapshot());

        AssertOk(ActionExecutor.Execute("INSERT INTO TUq (id, k) VALUES (1, 'K2')", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TUq (id, k) VALUES (2, 'K1')", db, DbFailOnError));

        // Exact duplicate and case-folded duplicate both fail DAO 3022.
        AssertAceError(ActionExecutor.Execute("INSERT INTO TUq (id, k) VALUES (3, 'K2')", db, DbFailOnError), 3022);
        AssertAceError(ActionExecutor.Execute("INSERT INTO TUq (id, k) VALUES (4, 'k1')", db, DbFailOnError), 3022);

        // Multiple Nulls succeed; first empty string succeeds; duplicate empty string fails 3022.
        AssertOk(ActionExecutor.Execute("INSERT INTO TUq (id, k) VALUES (5, Null)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TUq (id, k) VALUES (6, Null)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TUq (id, k) VALUES (7, '')", db, DbFailOnError));
        AssertAceError(ActionExecutor.Execute("INSERT INTO TUq (id, k) VALUES (8, '')", db, DbFailOnError), 3022);

        Assert.Equal(
            [
                [1, "K2"],
                [2, "K1"],
                [5, null],
                [6, null],
                [7, ""],
            ],
            QueryRows(db, "SELECT id, k FROM TUq ORDER BY id"));
        Assert.Equal(
            [
                ["K2"],
                ["K1"],
                [""],
                [null],
            ],
            QueryRows(db, "SELECT DISTINCT k FROM TUq ORDER BY k DESC"));
        Assert.Equal(
            [
                [null, 2],
                ["", 1],
                ["K1", 1],
                ["K2", 1],
            ],
            QueryRows(db, "SELECT k, Count(*) AS C FROM TUq GROUP BY k ORDER BY k"));
        // Standard SQL SELECT DISTINCT collapses multiple Nulls to 1 (we intentionally do not replicate ACE's ASC index-shortcut bug).
        Assert.Equal(
            [
                [null],
                [""],
                ["K1"],
                ["K2"],
            ],
            QueryRows(db, "SELECT DISTINCT k FROM TUq ORDER BY k"));

        // ALTER TABLE DROP CONSTRAINT removes the index cleanly and admits subsequent duplicate 'K2'.
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["drop-constraint"], "TUq");
        AssertOk(ActionExecutor.Execute("ALTER TABLE TUq DROP CONSTRAINT UQ_T", db, DbFailOnError));
        Assert.Empty(db.Table("TUq")!.LogicalIndexes);
        AssertOpenSessionDropMatched($"{question}/drop-constraint", snaps["drop-constraint"], db.Image.Snapshot(), expectedPendingReleaseCount: 1);

        AssertOk(ActionExecutor.Execute("INSERT INTO TUq (id, k) VALUES (9, 'K2')", db, DbFailOnError));

        // DROP INDEX removes the standalone UNIQUE index cleanly.
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["created-drop-ix"], "TUqDrop");
        AssertOk(ActionExecutor.Execute("CREATE TABLE TUqDrop (id LONG, k TEXT(16) CONSTRAINT UQ_TD UNIQUE)", db, DbFailOnError));
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["drop-index"], "TUqDrop");
        AssertOk(ActionExecutor.Execute("DROP INDEX UQ_TD ON TUqDrop", db, DbFailOnError));
        Assert.Empty(db.Table("TUqDrop")!.LogicalIndexes);
        AssertOpenSessionDropMatched($"{question}/drop-index", snaps["drop-index"], db.Image.Snapshot(), expectedPendingReleaseCount: 2);

        // NOT NULL UNIQUE rejects Null with 3314 and case-folded duplicate 'a' with 3022.
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["created-nn"], "TUqNn");
        AssertOk(ActionExecutor.Execute("CREATE TABLE TUqNn (id LONG, k TEXT(16) NOT NULL CONSTRAINT UQ_TNN UNIQUE)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO TUqNn (id, k) VALUES (1, 'A')", db, DbFailOnError));
        AssertAceError(ActionExecutor.Execute("INSERT INTO TUqNn (id, k) VALUES (2, Null)", db, DbFailOnError), 3314);
        AssertAceError(ActionExecutor.Execute("INSERT INTO TUqNn (id, k) VALUES (3, 'a')", db, DbFailOnError), 3022);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertNativeImageMatched($"{question}/closed", snaps["closed"], db.Image.Snapshot());
    }

    [Theory]
    [InlineData("long-unique-dml-and-drop-accdb")]
    [InlineData("long-unique-dml-and-drop-mdb")]
    public void R_q122_long_standalone_unique_dml_and_drop_matches_ace(string question)
    {
        // evidence/r-q122-standalone-unique-ddl/long-unique-dml-and-drop-accdb (b31d0ba26e.a1)
        // evidence/r-q122-standalone-unique-ddl/long-unique-dml-and-drop-mdb (d7475f690e.a1)
        Dictionary<string, byte[]> snaps = ReadAllLabelSnapshots("r-q122-standalone-unique-ddl", question);
        using var db = new WritableSqlFixture((byte[])snaps["input"].Clone());

        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["created-l1"], "LUq");
        AssertOk(ActionExecutor.Execute("CREATE TABLE LUq (id LONG, k LONG CONSTRAINT UQ_L UNIQUE)", db, DbFailOnError));
        AssertNativeImageMatched($"{question}/created-l1", snaps["created-l1"], db.Image.Snapshot());

        AssertOk(ActionExecutor.Execute("INSERT INTO LUq (id, k) VALUES (1, -10)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq (id, k) VALUES (2, 0)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq (id, k) VALUES (3, 10)", db, DbFailOnError));
        AssertAceError(ActionExecutor.Execute("INSERT INTO LUq (id, k) VALUES (4, -10)", db, DbFailOnError), 3022);
        AssertAceError(ActionExecutor.Execute("INSERT INTO LUq (id, k) VALUES (5, 10)", db, DbFailOnError), 3022);
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq (id, k) VALUES (6, Null)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq (id, k) VALUES (7, Null)", db, DbFailOnError));
        AssertAceError(ActionExecutor.Execute("INSERT INTO LUq (id, k) VALUES (8, 0)", db, DbFailOnError), 3022);

        Assert.Equal(
            [
                [1, -10],
                [2, 0],
                [3, 10],
                [6, null],
                [7, null],
            ],
            QueryRows(db, "SELECT id, k FROM LUq ORDER BY id"));
        Assert.Equal(
            [
                [null, 2],
                [-10, 1],
                [0, 1],
                [10, 1],
            ],
            QueryRows(db, "SELECT k, Count(*) AS C FROM LUq GROUP BY k ORDER BY k"));

        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["drop-l1"], "LUq");
        AssertOk(ActionExecutor.Execute("ALTER TABLE LUq DROP CONSTRAINT UQ_L", db, DbFailOnError));
        Assert.Empty(db.Table("LUq")!.LogicalIndexes);
        AssertOpenSessionDropMatched($"{question}/drop-l1", snaps["drop-l1"], db.Image.Snapshot(), expectedPendingReleaseCount: 1);

        AssertOk(ActionExecutor.Execute("INSERT INTO LUq (id, k) VALUES (9, -10)", db, DbFailOnError));

        // 2-column composite Long UNIQUE permits repeated partial-Null and all-Null pairs while rejecting non-null duplicates with 3022.
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["created-l2"], "LUq2");
        AssertOk(ActionExecutor.Execute("CREATE TABLE LUq2 (id LONG, k1 LONG, k2 LONG, CONSTRAINT UQ_L2 UNIQUE (k1, k2))", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq2 (id, k1, k2) VALUES (1, 1, 10)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq2 (id, k1, k2) VALUES (2, 1, Null)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq2 (id, k1, k2) VALUES (3, 1, Null)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq2 (id, k1, k2) VALUES (4, Null, 10)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq2 (id, k1, k2) VALUES (5, Null, 10)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq2 (id, k1, k2) VALUES (6, Null, Null)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUq2 (id, k1, k2) VALUES (7, Null, Null)", db, DbFailOnError));
        AssertAceError(ActionExecutor.Execute("INSERT INTO LUq2 (id, k1, k2) VALUES (8, 1, 10)", db, DbFailOnError), 3022);

        Assert.Equal(
            [
                [1, 1, 10],
                [2, 1, null],
                [3, 1, null],
                [4, null, 10],
                [5, null, 10],
                [6, null, null],
                [7, null, null],
            ],
            QueryRows(db, "SELECT id, k1, k2 FROM LUq2 ORDER BY id"));

        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["drop-l2"], "LUq2");
        AssertOk(ActionExecutor.Execute("DROP INDEX UQ_L2 ON LUq2", db, DbFailOnError));
        Assert.Empty(db.Table("LUq2")!.LogicalIndexes);
        AssertOpenSessionDropMatched($"{question}/drop-l2", snaps["drop-l2"], db.Image.Snapshot(), expectedPendingReleaseCount: 2);

        // NOT NULL UNIQUE rejects Null with 3314 and duplicate -5 with 3022.
        db.DateBitsProvider = () => ReadObjectDateUpdate(snaps["created-lnn"], "LUqNn");
        AssertOk(ActionExecutor.Execute("CREATE TABLE LUqNn (id LONG, k LONG NOT NULL CONSTRAINT UQ_LNN UNIQUE)", db, DbFailOnError));
        AssertOk(ActionExecutor.Execute("INSERT INTO LUqNn (id, k) VALUES (1, -5)", db, DbFailOnError));
        AssertAceError(ActionExecutor.Execute("INSERT INTO LUqNn (id, k) VALUES (2, Null)", db, DbFailOnError), 3314);
        AssertAceError(ActionExecutor.Execute("INSERT INTO LUqNn (id, k) VALUES (3, -5)", db, DbFailOnError), 3022);

        Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
        AssertNativeImageMatched($"{question}/closed", snaps["closed"], db.Image.Snapshot());
    }

    [Theory]
    [InlineData(EmptyAccdbSha, ActionErrorSource.Database)]
    [InlineData(EmptyAccdbSha, ActionErrorSource.Ado)]
    [InlineData(EmptyMdbSha, ActionErrorSource.Database)]
    [InlineData(EmptyMdbSha, ActionErrorSource.Ado)]
    public void Standalone_unique_generalizes_widths_and_column_counts_while_refusing_unprobed_neighbours(
        string emptySha,
        ActionErrorSource source)
    {
        byte[] emptyImage = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(emptySha);
        using var db = new WritableSqlFixture(emptyImage);

        // Non-probe column widths (TEXT(1), TEXT(32), TEXT(255), bare TEXT, VARCHAR(40)), 1-col and 3-col tables,
        // and table-level named NOT NULL UNIQUE all succeed with flags=0x81 and logical type=0x00.
        AssertOk(ActionExecutor.Execute("CREATE TABLE W1 (k TEXT(1) UNIQUE)", db, DbFailOnError, source: source));
        AssertOk(ActionExecutor.Execute("CREATE TABLE W32 (a LONG, k TEXT(32) CONSTRAINT UQ_W32 UNIQUE, b DOUBLE)", db, DbFailOnError, source: source));
        AssertOk(ActionExecutor.Execute("CREATE TABLE W255 (k TEXT(255) NOT NULL, CONSTRAINT UQ_W255 UNIQUE (k))", db, DbFailOnError, source: source));
        AssertOk(ActionExecutor.Execute("CREATE TABLE WBare (id LONG, k TEXT UNIQUE)", db, DbFailOnError, source: source));
        AssertOk(ActionExecutor.Execute("CREATE TABLE WVarchar (id LONG, k VARCHAR(40) NOT NULL UNIQUE)", db, DbFailOnError, source: source));
        AssertOk(ActionExecutor.Execute("CREATE TABLE WComp3 (a LONG, b LONG, c TEXT(12), CONSTRAINT UQ_WC UNIQUE (a, b))", db, DbFailOnError, source: source));

        Assert.Equal((byte)0x81, db.Table("W32")!.PhysicalIndexes[0].Flags);
        Assert.Equal((byte)0, db.Table("W32")!.LogicalIndexes[0].IndexType);
        Assert.Equal("UQ_W255", db.Table("W255")!.LogicalIndexes[0].Name);
        Assert.Matches(GeneratedIndexNameRegex(), db.Table("WVarchar")!.LogicalIndexes[0].Name);

        // Unprobed DDL neighbours stay cleanly refused by name:
        // 1. 2-column Text or (Long, Text) standalone UNIQUE, 3-column UNIQUE, and 2 standalone UNIQUEs on one table.
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE Bad2Txt (a TEXT(10), b TEXT(10), UNIQUE (a, b))", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE Bad2Mix (a LONG, b TEXT(10), CONSTRAINT UQ_M UNIQUE (a, b))", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE Bad3Col (a LONG, b LONG, c LONG, CONSTRAINT UQ_3 UNIQUE (a, b, c))", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadTwoUq (a LONG UNIQUE, b TEXT(10) UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");

        // 2. Unprobed column types on standalone UNIQUE or non-trivial sibling columns (Single, Short, Byte, YesNo, Counter, Binary, VarBinary, TEXT(0), CHAR;
        // Double, DateTime, Currency, and Guid standalone UNIQUE are now recorded in evidence/r-q128-ddl-targeted/unique-create-and-alter-*).
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadSng (s SINGLE UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadByte (b BYTE UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadShort (s SHORT UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadYn (y YESNO UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadGuidComp (g GUID, k1 LONG, k2 LONG, CONSTRAINT UQ_GC UNIQUE (k1, k2))", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadCounterSib (id COUNTER, k TEXT(16) UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadBinSib (b BINARY(4), k LONG UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadVarBinSib (b VARBINARY(8), k LONG UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        if (source == ActionErrorSource.Database)
        {
            AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadText0Uq (k TEXT(0) UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
        }
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadChar (c CHAR(10) UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlFieldType");

        // 3. Unprobed NOT NULL shapes (table-level unnamed NOT NULL UNIQUE, sibling NOT NULL, 2-col composite NOT NULL, LvProp > 64B spill).
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadTblUnnNn (k TEXT(16) NOT NULL, UNIQUE (k))", db, DbFailOnError, source: source), "NotModelled.DdlColumnNotNull");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadSibNn (id LONG NOT NULL, k TEXT(16) UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlColumnNotNull");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE Bad2Nn (k1 LONG NOT NULL, k2 LONG, CONSTRAINT UQ_2N UNIQUE (k1, k2))", db, DbFailOnError, source: source), "NotModelled.DdlColumnNotNull");
        string longCol = new('X', 30);
        AssertNotModelled(ActionExecutor.Execute($"CREATE TABLE BadSpill ({longCol} TEXT(16) NOT NULL UNIQUE)", db, DbFailOnError, source: source), "NotModelled.SchemaWriter");

        // 4. Memo / LongBinary sibling column alongside standalone UNIQUE.
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadMemo (k TEXT(16) UNIQUE, m MEMO)", db, DbFailOnError, source: source), "NotModelled.DdlLvalWithInlineConstraint");
        AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadOle (k LONG UNIQUE, b LONGBINARY)", db, DbFailOnError, source: source), "NotModelled.DdlLvalWithInlineConstraint");

        if (source == ActionErrorSource.Ado)
        {
            // 5. ADO-only unprobed neighbours: WITH COMPRESSION, DEFAULT, CHECK, DECIMAL sibling, NCHAR sibling.
            AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadComp (id LONG, k TEXT(16) WITH COMPRESSION UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlWithCompression");
            AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadCompSib (id TEXT(16) WITH COMPRESSION, k LONG UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlWithCompression");
            AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadDef (id LONG, k TEXT(16) DEFAULT 'x' UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
            AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadDecSib (d DECIMAL(10, 2), k LONG UNIQUE)", db, DbFailOnError, source: source), "NotModelled.DdlUniqueConstraint");
            AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadChk (k LONG UNIQUE, CONSTRAINT CK_K CHECK (k > 0))", db, DbFailOnError, source: source), "NotModelled.SchemaWriter");
            if (emptySha == EmptyAccdbSha)
            {
                AssertNotModelled(ActionExecutor.Execute("CREATE TABLE BadNCharSib (k LONG UNIQUE, c NCHAR(10))", db, DbFailOnError, source: source), "NotModelled.SchemaWriter");
            }
        }
    }

    private static void AssertOk(ActionOutcome outcome) =>
        Assert.True(outcome.Succeeded, outcome.Failure?.ToString());

    private static void AssertAceError(ActionOutcome outcome, int expectedNumber)
    {
        Assert.False(outcome.Succeeded);
        Assert.NotNull(outcome.Failure);
        Assert.False(outcome.Failure!.IsNotModelled, outcome.Failure.ToString());
        Assert.Equal(expectedNumber, outcome.Failure.Number);
    }

    private static void AssertNotModelled(ActionOutcome outcome, string expectedNotModelled)
    {
        Assert.False(outcome.Succeeded);
        Assert.Equal(expectedNotModelled, outcome.Failure?.NotModelled);
    }

    private static List<object?[]> QueryRows(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bf);
        Assert.Null(bf);
        Assert.NotNull(plan);
        using SelectCursor? cur = SelectCursor.Open(plan!, db, ResultKind.Snapshot, out SqlFailure? of);
        Assert.Null(of);
        Assert.NotNull(cur);

        int count = cur!.Columns.Count;
        var rows = new List<object?[]>();
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            var r = new object?[count];
            for (int i = 0; i < count; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? rf), rf?.ToString());
                r[i] = (VarType)v.Vt switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.I4 => (int)v.Int64,
                    VarType.I8 => (int)v.Int64,
                    VarType.I2 => (int)(short)v.Int64,
                    VarType.Bstr => v.Pointer == 0 ? "" : Marshal.PtrToStringBSTR(v.Pointer),
                    _ => v.ToString(),
                };
            }
            rows.Add(r);
        }
        return rows;
    }

    private static void AssertNativeImageMatched(string context, byte[] oracleImage, byte[] candidateImage)
    {
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"{context}: NativeImageComparison {verdict.Status} ({verdict.Findings.Count} finding(s)): "
            + string.Join("; ", verdict.Findings.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
    }

    private static Dictionary<string, byte[]> ReadAllLabelSnapshots(string folder, string question)
    {
        string dir = Path.Combine(SqlFixture.Root(), "evidence", folder, question);
        string recordPath = Directory.GetFiles(dir, "*.json").OrderBy(f => f, StringComparer.Ordinal).First();
        using FileStream stream = File.OpenRead(recordPath);
        using JsonDocument doc = JsonDocument.Parse(stream);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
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

    private static ulong ReadObjectDateUpdate(byte[] image, string objectName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 128);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail)!;
        Assert.Null(fail);
        TableDefinition objs = cat.ObjectTable;
        ColumnDescriptor nameCol = objs.FindColumn("Name")!;
        ColumnDescriptor dateCol = objs.FindColumn("DateUpdate")!;
        using TableCursor cur = TableCursor.Open(new PageSource(cache), D, objs, file.PageCount, 0, out _)!;
        for (MoveOutcome m = cur.MoveFirst(); m == MoveOutcome.Moved; m = cur.MoveNext())
        {
            FieldResult name = cur.Read(nameCol);
            if (name.Succeeded && string.Equals(name.Value.Text, objectName, StringComparison.OrdinalIgnoreCase))
            {
                FieldResult dt = cur.Read(dateCol);
                Assert.True(dt.Succeeded && dt.Value.Kind == NativeKind.DateTime);
                return dt.Value.Bits;
            }
        }
        throw new InvalidOperationException($"MSysObjects row '{objectName}' not found.");
    }

    private static void AssertOpenSessionDropMatched(string context, byte[] oracleImage, byte[] candidateImage, int expectedPendingReleaseCount)
    {
        // Before Close, both ACE and CalcDb keep dropped single-page index root pages allocated on page 1 until Close.
        // Verify zero structural findings outside those exact symmetric pending-release pages.
        NativeImageVerdict verdict = NativeImageComparison.Compare(oracleImage, candidateImage, D);
        var unexpected = verdict.Findings.Where(f => f.Code != "AllocationUnreachableAllocatedPage").ToList();
        Assert.True(
            unexpected.Count == 0,
            $"{context}: unexpected structural findings ({unexpected.Count}): "
            + string.Join("; ", unexpected.Take(10).Select(f => $"{f.View}/{f.Code}@{f.Path}: {f.Message}")));
        string[] oraclePending = [.. verdict.Findings
            .Where(f => f.Code == "AllocationUnreachableAllocatedPage" && f.Path.StartsWith("oracle.", StringComparison.Ordinal))
            .Select(f => f.Path["oracle.".Length..])
            .OrderBy(p => p, StringComparer.Ordinal)];
        string[] candidatePending = [.. verdict.Findings
            .Where(f => f.Code == "AllocationUnreachableAllocatedPage" && f.Path.StartsWith("candidate.", StringComparison.Ordinal))
            .Select(f => f.Path["candidate.".Length..])
            .OrderBy(p => p, StringComparer.Ordinal)];
        Assert.Equal(expectedPendingReleaseCount, oraclePending.Length);
        Assert.Equal(oraclePending, candidatePending);
    }
}
