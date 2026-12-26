using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Values.Scalar;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Byte-exact and 0-finding <see cref="NativeImageComparison"/> replay for W-07/ddl-full-coverage (R-CAT-1, BUG-HRV-145):
/// <c>evidence/r-q85-ready-gate/alter-column-chained-on-populated-table-accdb/r-q85-ready-gate.alter-column-chained-on-populated-table-accdb.9356c52093.a1.json</c>.
/// Covers chained <c>ALTER TABLE Migrate ALTER COLUMN</c> on a populated ACCDB table across all four snapshots
/// (<c>p1</c> <c>[Note] MEMO</c>, <c>p2</c> <c>Amt DOUBLE</c>, <c>p3</c> <c>Code TEXT(30) NOT NULL</c>,
/// <c>p4</c> <c>Amt DOUBLE NOT NULL</c> with existing Null row 3), field metadata and row readback, subsequent
/// <c>Required</c> enforcement on <c>INSERT</c>, and negative-boundary refusals for unrecorded neighbours.
/// </summary>
public sealed class Wave143R85ChainedAlterColumnTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";
    private const string RecordRelPath =
        "evidence/r-q85-ready-gate/alter-column-chained-on-populated-table-accdb/" +
        "r-q85-ready-gate.alter-column-chained-on-populated-table-accdb.9356c52093.a1.json";

    [Fact]
    public void R_q85_chained_alter_column_on_populated_accdb_matches_ace_byte_exact_and_zero_structural_findings()
    {
        Dictionary<string, byte[]> handles = ReadKeptHandles();
        byte[] p0 = handles["p0"];
        byte[] p1 = handles["p1"];
        byte[] p2 = handles["p2"];
        byte[] p3 = handles["p3"];
        byte[] p4 = handles["p4"];

        (string Label, string Sql, byte[] Expected)[] steps =
        [
            ("p1:after-alter1-note-memo", "ALTER TABLE Migrate ALTER COLUMN [Note] MEMO", p1),
            ("p2:after-alter2-amt-double", "ALTER TABLE Migrate ALTER COLUMN Amt DOUBLE", p2),
            ("p3:after-alter3-code-notnull", "ALTER TABLE Migrate ALTER COLUMN Code TEXT(30) NOT NULL", p3),
            ("p4:after-alter4-amt-notnull", "ALTER TABLE Migrate ALTER COLUMN Amt DOUBLE NOT NULL", p4),
        ];

        byte[] currentImage = (byte[])p0.Clone();
        foreach ((string label, string sql, byte[] expected) in steps)
        {
            using var db = new WritableSqlFixture((byte[])currentImage.Clone());
            ulong stepDate = ReadTableDateUpdate(expected, "Migrate");
            db.DateBitsProvider = () => stepDate;

            ActionOutcome outcome = ActionExecutor.Execute(sql, db, source: ActionErrorSource.Database);
            Assert.True(outcome.Succeeded, $"{label} `{sql}` failed: {outcome.Failure}");

            if (db.Workspace.NeedsCloseCommit(db.Cache))
            {
                Assert.Equal(MutationOpen.None, db.Workspace.PublishCloseCommit(db.Cache).Open);
            }

            byte[] actual = db.Image.Snapshot();

            // 1. 0-finding NativeImageComparison structural check (II-15 §14).
            NativeImageVerdict verdict = NativeImageComparison.Compare(expected, actual, D);
            Assert.True(
                verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
                $"{label}: NativeImageComparison status={verdict.Status}, findings:\n" +
                string.Join("\n", verdict.Findings.Select(f => $"  [{f.View}] {f.Code} ({f.Path}): {f.Message}")));

            // 2. Byte-for-byte parity with ACE 16's kept snapshot.
            AssertImagesEqual(label, expected, actual);

            currentImage = actual;
        }

        // Verify post-alter TableDef + MSysObjects.LvProp metadata matching 9356c52093.a1 events 53..82:
        // ID (Type=4, Size=4, Required=false, Ord=0), Code (Type=10, Size=30, Required=true, Ord=1),
        // Amt (Type=7, Size=8, Required=true, Ord=2), Note (Type=12, Size=0, Required=false, Ord=3).
        using (var file = new MemoryDatabaseFile(currentImage, D.PageSize))
        {
            var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
            CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? catFail, readProperties: true)!;
            Assert.Null(catFail);
            CatalogEntry entry = cat.LocalTables(D).Single(e => e.Name == "Migrate");
            Assert.NotNull(entry.Properties);
            PropertyBlob props = PropertyBlob.Read(entry.Properties!, out string? propFail)!;
            Assert.Null(propFail);

            TableDefSegmentView stream = TableDefSegmentView.Open((uint)entry.Id, p => CopyPage(cache, p), D, 8, out string? streamFail)!;
            Assert.Null(streamFail);
            TableDefinition td = TableDefDecoder.Decode(stream, (uint)entry.Id, D, out string? tdFail)!;
            Assert.Null(tdFail);

            Assert.Equal(4, td.Columns.Count);
            AssertFieldMeta(td.Columns[0], props, "ID", NativeTypes.Long, expectedLength: 4, expectedRequired: false, expectedOrdinal: 0);
            AssertFieldMeta(td.Columns[1], props, "Code", NativeTypes.Text, expectedLength: 60, expectedRequired: true, expectedOrdinal: 1);
            AssertFieldMeta(td.Columns[2], props, "Amt", NativeTypes.Double, expectedLength: 8, expectedRequired: true, expectedOrdinal: 2);
            AssertFieldMeta(td.Columns[3], props, "Note", NativeTypes.Memo, expectedLength: 0, expectedRequired: false, expectedOrdinal: 3);
        }

        // Verify SELECT ID, Code, Amt, [Note] FROM Migrate ORDER BY ID matches 9356c52093.a1 events 86..160:
        using (var roDb = new WritableSqlFixture(currentImage, readOnly: true))
        {
            List<List<(string Name, object? Value)>> rows = RunSelect(roDb, "SELECT ID, Code, Amt, [Note] FROM Migrate ORDER BY ID");
            Assert.Equal(3, rows.Count);
            AssertRow(rows[0], ("ID", 1), ("Code", "A"), ("Amt", 100.0), ("Note", "hi"));
            AssertRow(rows[1], ("ID", 2), ("Code", "B"), ("Amt", 200.0), ("Note", "there"));
            AssertRow(rows[2], ("ID", 3), ("Code", "C"), ("Amt", null), ("Note", null));
        }

        // Verify Required = true on Code and Amt is enforced on subsequent INSERT with dbFailOnError (128 -> ACE 3314),
        // while a valid row with non-null Code/Amt and Memo Note succeeds and reads back cleanly.
        using (var rwDb = new WritableSqlFixture((byte[])currentImage.Clone()))
        {
            ActionOutcome nullCode = ActionExecutor.Execute("INSERT INTO Migrate (ID, Code, Amt, [Note]) VALUES (4, Null, 300, 'ok')", rwDb, options: 128);
            Assert.False(nullCode.Succeeded);
            Assert.Equal(3314, nullCode.Failure?.Number);

            ActionOutcome nullAmt = ActionExecutor.Execute("INSERT INTO Migrate (ID, Code, Amt, [Note]) VALUES (4, 'D', Null, 'ok')", rwDb, options: 128);
            Assert.False(nullAmt.Succeeded);
            Assert.Equal(3314, nullAmt.Failure?.Number);

            ActionOutcome validIns = ActionExecutor.Execute("INSERT INTO Migrate (ID, Code, Amt, [Note]) VALUES (4, 'ABCDEFGHIJKLMNOPQRSTUVWX', 300.5, 'longer memo text')", rwDb, options: 128);
            Assert.True(validIns.Succeeded, validIns.Failure?.ToString());

            List<List<(string Name, object? Value)>> rows = RunSelect(rwDb, "SELECT ID, Code, Amt, [Note] FROM Migrate ORDER BY ID");
            Assert.Equal(4, rows.Count);
            AssertRow(rows[3], ("ID", 4), ("Code", "ABCDEFGHIJKLMNOPQRSTUVWX"), ("Amt", 300.5), ("Note", "longer memo text"));
        }
    }

    [Fact]
    public void Unrecorded_alter_column_memo_double_notnull_and_widen_notnull_neighbours_refuse_without_writing()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, Code TEXT(10), Amt LONG, D DOUBLE, [Note] TEXT(20), M MEMO, LongName TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID, Code, Amt, D, [Note], M, LongName) VALUES (1, 'A', 100, 1.5, 'hi', 'memo', 'x')", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TBig (ID LONG CONSTRAINT PK_TB PRIMARY KEY, BigTxt TEXT(100))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TBig (ID, BigTxt) VALUES (1, '123456789012345678901234567890123')", db).Succeeded); // 33 chars = 66 raw UTF-16 bytes > 64 inline bound
        Assert.True(ActionExecutor.Execute("CREATE TABLE TComp (ID LONG CONSTRAINT PK_TC PRIMARY KEY, C TEXT(20) WITH COMPRESSION)", db, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TChk (ID LONG CONSTRAINT PK_TK PRIMARY KEY, V LONG, D DOUBLE, Code TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("ALTER TABLE TChk ADD CONSTRAINT CK_V CHECK (V >= 0)", db, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TIdx (ID LONG CONSTRAINT PK_TI PRIMARY KEY, D DOUBLE, Code TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_D ON TIdx (D)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TLv (ID LONG CONSTRAINT PK_TL PRIMARY KEY, V LONG NOT NULL, Code TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TAuto (ID COUNTER CONSTRAINT PK_TA PRIMARY KEY, S TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TNullCode (ID LONG CONSTRAINT PK_TN PRIMARY KEY, Code TEXT(10))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TNullCode (ID, Code) VALUES (1, Null)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TFixedTxt (ID LONG CONSTRAINT PK_TF PRIMARY KEY, FixCode NCHAR(10))", db, source: ActionErrorSource.Ado).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TDelMap (ID LONG CONSTRAINT PK_TD PRIMARY KEY, K LONG, [Note] TEXT(20))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON TDelMap (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("DROP INDEX IX_K ON TDelMap", db).Succeeded);
        byte[] accdbSnap = db.Image.Snapshot();

        void ExpectRefused(WritableSqlFixture target, string sql, string expectedPrefix, ActionErrorSource src = ActionErrorSource.Database)
        {
            ActionOutcome r = ActionExecutor.Execute(sql, target, source: src);
            Assert.False(r.Succeeded, $"expected refusal {expectedPrefix} for `{sql}`, but succeeded");
            Assert.NotNull(r.Failure);
            Assert.True(r.Failure!.IsNotModelled, $"expected NotModelled for `{sql}`, got ACE {r.Failure.Number}: {r.Failure.Message}");
            Assert.StartsWith(expectedPrefix, r.Failure.NotModelled!, StringComparison.Ordinal);
        }

        // Unrecorded Memo conversions (MEMO -> TEXT is now admitted per evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb):
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN M TEXT(20)", "NotModelled.SchemaWriter", ActionErrorSource.Ado); // ADO route MEMO -> TEXT
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN M LONG", "NotModelled.SchemaWriter"); // MEMO -> LONG
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN M DOUBLE", "NotModelled.SchemaWriter"); // MEMO -> DOUBLE on non-numeric 'memo'
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN M MEMO", "NotModelled.DdlAlterTable"); // MEMO -> MEMO no-op
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN M MEMO NOT NULL", "NotModelled.SchemaWriter"); // MEMO SetRequired
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN M MEMO NULL", "NotModelled.SchemaWriter"); // MEMO ClearRequired
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN Amt MEMO", "NotModelled.SchemaWriter"); // LONG -> MEMO
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN D MEMO", "NotModelled.SchemaWriter"); // DOUBLE -> MEMO
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN [Note] MEMO NOT NULL", "NotModelled.DdlAlterTable"); // TEXT -> MEMO NOT NULL
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN [Note] MEMO NULL", "NotModelled.DdlAlterTable"); // TEXT -> MEMO NULL
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN [Note] MEMO", "NotModelled.SchemaWriter", ActionErrorSource.Ado); // ADO route TEXT -> MEMO
        ExpectRefused(db, "ALTER TABLE TComp ALTER COLUMN C MEMO", "NotModelled.SchemaWriter"); // compressed TEXT -> MEMO
        ExpectRefused(db, "ALTER TABLE TBig ALTER COLUMN BigTxt MEMO", "NotModelled.SchemaWriter"); // >64 raw bytes TEXT -> off-page LVAL MEMO
        // ColumnValues-only LvProp + TEXT -> MEMO is now recorded in evidence/r-q90-ready-gate/ddl-alter-long-null-and-surrogate-tilde-accdb (f9cdda17fc.a1 p2->p3);
        // ObjectValues LvProp (CHECK constraint) + TEXT -> MEMO stays refused by name.
        ExpectRefused(db, "ALTER TABLE TChk ALTER COLUMN Code MEMO", "NotModelled.SchemaWriter"); // existing ObjectValues LvProp + TEXT -> MEMO
        ExpectRefused(db, "ALTER TABLE TFixedTxt ALTER COLUMN FixCode MEMO", "NotModelled.SchemaWriter"); // fixed-width NCHAR -> MEMO
        ExpectRefused(db, "ALTER TABLE TDelMap ALTER COLUMN [Note] MEMO", "NotModelled.SchemaWriter"); // map page with deleted slot + TEXT -> MEMO

        // Unrecorded narrowing / combined NOT NULL / LvProp-boundary neighbours (SQL DOUBLE -> LONG is admitted per
        // evidence/r-q100-ready-gate/ddl-alter-and-multidrop-edges-accdb-mdb; SQL TEXT narrow + NOT NULL, ADO TEXT widen + NOT NULL,
        // and existing Required-only LvProp / Null rows on TEXT widen + NOT NULL are admitted per
        // evidence/r-q107-ready-gate/ddl-alter-column-and-constraint-edges-accdb-mdb 12d4695c51.a1):
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN D LONG", "NotModelled.SchemaWriter", ActionErrorSource.Ado); // ADO DOUBLE -> LONG
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN Code TEXT(30) NULL", "NotModelled.DdlAlterTable"); // TEXT widen + NULL
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN Code TEXT(5) NULL", "NotModelled.SchemaWriter", ActionErrorSource.Ado); // ADO non-overflowing TEXT narrow + NULL
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN LongName TEXT(30) NOT NULL", "NotModelled.SchemaWriter"); // 8-char column name => 65-byte LvProp (> inline 64)
        ExpectRefused(db, "ALTER TABLE TLv ALTER COLUMN Code TEXT(30) NOT NULL", "NotModelled.SchemaWriter"); // existing LvProp for another column + widen NOT NULL
        ExpectRefused(db, "ALTER TABLE TChk ALTER COLUMN Code TEXT(30) NOT NULL", "NotModelled.SchemaWriter"); // existing ObjectValues (CHECK) LvProp + widen NOT NULL
        ExpectRefused(db, "ALTER TABLE TFixedTxt ALTER COLUMN FixCode TEXT(30) NOT NULL", "NotModelled.DdlAlterTable"); // fixed-width NCHAR + widen NOT NULL (Finding #3)

        // Unrecorded DOUBLE NOT NULL neighbours:
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN D DOUBLE NOT NULL", "NotModelled.SchemaWriter", ActionErrorSource.Ado); // ADO route
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN D DOUBLE NULL", "NotModelled.SchemaWriter"); // DOUBLE ClearRequired
        ExpectRefused(db, "ALTER TABLE TChk ALTER COLUMN D DOUBLE NOT NULL", "NotModelled.SchemaWriter"); // LvProp holds ObjectValues (CheckConstraints)
        ExpectRefused(db, "ALTER TABLE TIdx ALTER COLUMN D DOUBLE NOT NULL", "NotModelled.SchemaWriter"); // indexed DOUBLE NOT NULL
        ExpectRefused(db, "ALTER TABLE T ALTER COLUMN ID DOUBLE", "NotModelled.SchemaWriter"); // PK column
        ExpectRefused(db, "ALTER TABLE TAuto ALTER COLUMN ID DOUBLE", "NotModelled.SchemaWriter"); // AutoNumber column

        Assert.Equal(accdbSnap, db.Image.Snapshot());

        // 8-char DOUBLE column name produces 65-byte LvProp (unrecorded band between 64 inline and 66 LVAL):
        using (var db65 = new WritableSqlFixture(EmptyAccdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE T65 (ID LONG CONSTRAINT PK_T65 PRIMARY KEY, EightChr DOUBLE)", db65).Succeeded);
            byte[] before65 = db65.Image.Snapshot();
            ExpectRefused(db65, "ALTER TABLE T65 ALTER COLUMN EightChr DOUBLE NOT NULL", "NotModelled.SchemaWriter");
            Assert.Equal(before65, db65.Image.Snapshot());
        }

        // Jet 4 MDB neighbours stay cleanly refused (SQL TEXT -> MEMO is recorded by r-q100 calls 269, 279;
        // shared MDB SQL/ADO TEXT widen + NOT NULL is recorded by r-q107 12d4695c51.a1; ADO non-overflowing TEXT narrow stays refused):
        using (var mdb = new WritableSqlFixture(EmptyMdbSha))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TM (ID LONG CONSTRAINT PK_TM PRIMARY KEY, Code TEXT(10), Amt DOUBLE, [Note] TEXT(20))", mdb).Succeeded);
            byte[] mdbSnap = mdb.Image.Snapshot();
            ExpectRefused(mdb, "ALTER TABLE TM ALTER COLUMN [Note] MEMO", "NotModelled.SchemaWriter", ActionErrorSource.Ado);
            ExpectRefused(mdb, "ALTER TABLE TM ALTER COLUMN Code TEXT(5) NOT NULL", "NotModelled.SchemaWriter", ActionErrorSource.Ado);
            ExpectRefused(mdb, "ALTER TABLE TM ALTER COLUMN Amt DOUBLE NOT NULL", "NotModelled.SchemaWriter");
            Assert.Equal(mdbSnap, mdb.Image.Snapshot());
        }

        // Exclusive-session ACCDB neighbours stay cleanly refused (9356c52093.a1 records shared sessions only):
        using (var excl = new WritableSqlFixture(EmptyAccdbSha, exclusive: true))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TE (ID LONG CONSTRAINT PK_TE PRIMARY KEY, Code TEXT(10), Amt DOUBLE, [Note] TEXT(20))", excl).Succeeded);
            byte[] exclSnap = excl.Image.Snapshot();
            ExpectRefused(excl, "ALTER TABLE TE ALTER COLUMN [Note] MEMO", "NotModelled.SchemaWriter");
            ExpectRefused(excl, "ALTER TABLE TE ALTER COLUMN Code TEXT(30) NOT NULL", "NotModelled.SchemaWriter");
            ExpectRefused(excl, "ALTER TABLE TE ALTER COLUMN Amt DOUBLE NOT NULL", "NotModelled.SchemaWriter");
            Assert.Equal(exclSnap, excl.Image.Snapshot());
        }
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static Dictionary<string, byte[]> ReadKeptHandles()
    {
        string path = Path.Combine(SqlFixture.Root(), RecordRelPath);
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        Dictionary<string, byte[]> result = new(StringComparer.Ordinal);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.GetProperty("event").GetString() == "handle"
                && ev.TryGetProperty("op", out JsonElement op) && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handleEl)
                && ev.TryGetProperty("bytes", out JsonElement bytesEl))
            {
                result[handleEl.GetString()!] = Convert.FromHexString(bytesEl.GetString()!);
            }
        }
        return result;
    }

    private static ulong ReadTableDateUpdate(byte[] image, string tableName)
    {
        using var file = new MemoryDatabaseFile(image, D.PageSize);
        var cache = new PageCache(file, file.Incarnation, D.PageSize, 64);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, file.PageCount, out CatalogFailure? fail, readProperties: false)!;
        Assert.Null(fail);
        CatalogEntry entry = cat.LocalTables(D).Single(e => string.Equals(e.Name, tableName, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(entry.DateUpdateBits);
        return entry.DateUpdateBits!.Value;
    }

    private static byte[]? CopyPage(PageCache cache, uint pageNumber)
    {
        using PagePin? pin = cache.Pin(pageNumber).Pin;
        return pin?.Bytes.ToArray();
    }

    private static void AssertFieldMeta(
        ColumnDescriptor col,
        PropertyBlob props,
        string expectedName,
        byte expectedTypeCode,
        int expectedLength,
        bool expectedRequired,
        int expectedOrdinal)
    {
        Assert.Equal(expectedName, col.Name);
        Assert.Equal(expectedTypeCode, col.TypeCode);
        Assert.Equal(expectedLength, col.Length);
        Assert.Equal(expectedOrdinal, col.ColumnId);
        PropertyMap? colMap = props.Map(PropertySectionKind.ColumnValues, expectedName);
        StoredProperty? reqProp = colMap?.Properties.FirstOrDefault(p => string.Equals(p.Name, "Required", StringComparison.Ordinal));
        bool actualRequired = reqProp is not null && PropertyBlob.Decode(reqProp).Boolean;
        Assert.Equal(expectedRequired, actualRequired);
    }

    private static List<List<(string Name, object? Value)>> RunSelect(ISqlDatabase db, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? fail);
        Assert.Null(fail);
        Assert.NotNull(plan);
        using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Snapshot, [], out SqlFailure? openFail);
        Assert.Null(openFail);
        Assert.NotNull(cursor);

        List<List<(string Name, object? Value)>> rows = [];
        while (!cursor!.Eof)
        {
            var row = new List<(string Name, object? Value)>(plan!.Columns.Count);
            for (int i = 0; i < plan.Columns.Count; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                object? obj = v.Type switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.Bool => (short)v.Int64 != 0,
                    VarType.I2 => (int)(short)v.Int64,
                    VarType.I4 => (int)v.Int64,
                    VarType.I8 => v.Int64,
                    VarType.R8 => v.Double,
                    VarType.Date => v.Double,
                    VarType.Bstr => v.Pointer == 0 ? "" : new string(Bstrs.Chars(v.Pointer)),
                    _ => v.Type.ToString(),
                };
                row.Add((plan.Columns[i].Name, obj));
            }
            rows.Add(row);
            cursor.MoveNext();
        }
        return rows;
    }

    private static void AssertRow(List<(string Name, object? Value)> actual, params (string Name, object? Value)[] expected)
    {
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Name, actual[i].Name);
            Assert.Equal(expected[i].Value, actual[i].Value);
        }
    }

    private static void AssertImagesEqual(string context, byte[] expected, byte[] actual)
    {
        Assert.True(
            expected.Length == actual.Length,
            $"{context}: file length ours {actual.Length} ({actual.Length / D.PageSize}p), ACE {expected.Length} ({expected.Length / D.PageSize}p)");
        List<string> diffs = [];
        int pages = expected.Length / D.PageSize;
        for (long page = 0; page < pages; page++)
        {
            int baseOff = (int)(page * D.PageSize);
            for (int i = 0; i < D.PageSize; i++)
            {
                if (actual[baseOff + i] != expected[baseOff + i])
                {
                    diffs.Add($"page {page} +{i} (0x{i:X3}): ours {actual[baseOff + i]:X2}, ACE {expected[baseOff + i]:X2}");
                }
            }
        }
        Assert.True(diffs.Count == 0, $"{context}: {diffs.Count} byte differences:\n" + string.Join("\n", diffs.Take(40)));
    }
}
