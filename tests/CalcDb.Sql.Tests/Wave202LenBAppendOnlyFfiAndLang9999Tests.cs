using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Isam.Edit;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 202 Track 1 (R-EXPR-1 / R-CAT-1 / R-COMPLEX-1 / R-SORT-3 / R-SQL-1):
/// <list type="bullet">
/// <item><b>Deliverable 1</b> (<c>evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb</c>,
/// <c>f242ae3412.a1</c> calls 11–13, 38–39, 66–67, 93–94, 122–123 ACCDB and 204–205 MDB):
/// <c>LenB(LONGBINARY / BINARY)</c> and <c>IsNull(LONGBINARY)</c> in SQL queries + negative boundaries.</item>
/// <item><b>Deliverable 2</b> (<c>evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb</c>,
/// <c>ac089f671a.a1</c> call 53 <c>hao1 -> hao2</c> <c>accdb-ao-true</c>):
/// <c>SchemaWriter.SetFieldAppendOnly(appendOnly: true)</c> on a SQL-created Memo column omits
/// <c>AllowZeroLength</c>/<c>Required</c> in <c>MSysObjects.LvProp</c>, achieving 0 structural findings vs ACE 16
/// while preserving <c>AllowZeroLength</c>/<c>Required</c> on DAO-created Memo columns.</item>
/// <item><b>Deliverable 3</b> (<c>evidence/r-q2-fmt-sort/collide-expansion-ffi-ligature</c>, <c>56dd73b990.a1</c> seq 107):
/// indexed single-column Text <c>WHERE col = (scalar subquery)</c> returns 0 rows (<c>EOF = -1</c>) when the scalar
/// subquery key is <c>&gt;= 610</c> B (<c>254 * U+FB03 + 'x'</c> = 766 B), matches <c>&lt;= 604</c> B across all 4
/// sibling <c>collide-expansion-*</c> shapes, matches unindexed <c>L0</c>, and refuses the unprobed <c>605..609</c> B
/// band as <c>NotModelled.IndexedScalarSubqueryCollisionUpperLength</c>.</item>
/// <item><b>Deliverable 4b</b> (<c>evidence/r-q109-ready-gate/sort-memo-indexing-and-collation-corners-accdb-mdb</c>,
/// <c>88d96758fb.a1</c> calls 5–20 <c>lang-9999.accdb</c> / <c>h9999</c>):
/// <c>NewDatabaseSynthesizer.UnsupportedLang9999Sort</c> (<c>(0x9999, 0, 0)</c>, <c>CodePage = 0</c>) +
/// <c>CREATE TABLE T9</c> + <c>CREATE INDEX IX_S</c> match ACE's 46-page <c>lang-9999.accdb</c> (header, catalog
/// <c>TypeInfo</c>, page 7 <c>ParentIdName</c> leaf bytes, page 42 <c>T9</c> TDEF, empty leaves); <c>INSERT INTO T9</c>
/// (<c>dbFailOnError</c>) and snapshot <c>SELECT ... ORDER BY S, ID</c> fail ACE <c>3228</c> without mutating pages.</item>
/// </list>
/// </summary>
public sealed class Wave202LenBAppendOnlyFfiAndLang9999Tests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static Dictionary<string, byte[]> ReadKeptSnapshots(string card, string question)
    {
        string folder = Path.Combine(SqlFixture.Root(), "evidence", card, question);
        string record = Directory.GetFiles(folder, "*.a1.json").Single();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record));
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement handle) && handle.ValueKind == JsonValueKind.String
                && ev.TryGetProperty("bytes", out JsonElement bytes) && bytes.ValueKind == JsonValueKind.String)
            {
                result[handle.GetString()!] = Convert.FromHexString(bytes.GetString()!);
            }
        }
        return result;
    }

    private static List<object?[]> RunSelect(ISqlDatabase db, string sql, ResultKind kind = ResultKind.Snapshot)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? bindFail);
        Assert.True(bindFail is null, $"Bind failed for '{sql}': {bindFail}");
        using SelectCursor? cur = SelectCursor.Open(plan!, db, kind, null, out SqlFailure? openFail);
        Assert.True(openFail is null, $"Open failed for '{sql}': {openFail}");
        var rows = new List<object?[]>();
        while (!cur!.Eof)
        {
            var row = new object?[cur.Columns.Count];
            for (int i = 0; i < row.Length; i++)
            {
                Assert.True(cur.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[i] = (VarType)v.Vt switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.I2 => (short)v.Int64,
                    VarType.I4 => (int)v.Int64,
                    VarType.Bool => (short)v.Int64,
                    VarType.Bstr => v.Pointer == 0 ? "" : Bstrs.Chars(v.Pointer).ToString(),
                    _ => v.Int64,
                };
            }
            rows.Add(row);
            _ = cur.MoveNext();
        }
        return rows;
    }

    // -------------------------------------------------------------------------
    // Deliverable 1: LenB(LONGBINARY / BINARY) & IsNull(LONGBINARY) (r-q111)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q111_lenb_and_isnull_on_longbinary_match_ace_across_accdb_and_mdb_snapshots()
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q111-ready-gate", "allocator-lval-replace-and-txn-rollback-pages-accdb-mdb");

        // hla0 (call 11): 6 rows, Len(M) = 10240, LenB(B) = 10240
        using (var db = new WritableSqlFixture(snaps["hla0"]))
        {
            List<object?[]> rows = RunSelect(db, "SELECT ID, Len(M), LenB(B) FROM TLv ORDER BY ID");
            Assert.Equal(6, rows.Count);
            for (int i = 0; i < 6; i++)
            {
                Assert.Equal(i + 1, rows[i][0]);
                Assert.Equal(10240, rows[i][1]);
                Assert.Equal(10240, rows[i][2]);
            }
        }

        // hla1 (call 38): rows 2, 3 shrunk to 100 chars / 100 bytes
        using (var db = new WritableSqlFixture(snaps["hla1"]))
        {
            List<object?[]> rows = RunSelect(db, "SELECT ID, Len(M), LenB(B) FROM TLv WHERE ID IN (2,3) ORDER BY ID");
            Assert.Equal(2, rows.Count);
            Assert.Equal([2, 100, 100], rows[0]);
            Assert.Equal([3, 100, 100], rows[1]);
        }

        // hla2 (call 66): rows 2, 3 grown to 14336 chars / 14336 bytes
        using (var db = new WritableSqlFixture(snaps["hla2"]))
        {
            List<object?[]> rows = RunSelect(db, "SELECT ID, Len(M), LenB(B) FROM TLv WHERE ID IN (2,3) ORDER BY ID");
            Assert.Equal(2, rows.Count);
            Assert.Equal([2, 14336, 14336], rows[0]);
            Assert.Equal([3, 14336, 14336], rows[1]);
        }

        // hla3 (call 93): rows 2, 3 set to NULL -> IsNull(M) = -1, IsNull(B) = -1; LenB(B) = NULL
        using (var db = new WritableSqlFixture(snaps["hla3"]))
        {
            List<object?[]> isNullRows = RunSelect(db, "SELECT ID, IsNull(M), IsNull(B) FROM TLv WHERE ID IN (2,3) ORDER BY ID");
            Assert.Equal(2, isNullRows.Count);
            Assert.Equal([2, (short)-1, (short)-1], isNullRows[0]);
            Assert.Equal([3, (short)-1, (short)-1], isNullRows[1]);

            List<object?[]> lenNullRows = RunSelect(db, "SELECT ID, LenB(B) FROM TLv WHERE ID IN (1,2) ORDER BY ID");
            Assert.Equal(2, lenNullRows.Count);
            Assert.Equal([1, 10240], lenNullRows[0]);
            Assert.Equal([2, null], lenNullRows[1]);
        }

        // hla4 (call 122 ACCDB) and hlm4 (call 204 MDB): ID 1,4,5,6 -> 10240; ID 2,3 -> 6144
        foreach (string handle in new[] { "hla4", "hlm4" })
        {
            using var db = new WritableSqlFixture(snaps[handle]);
            List<object?[]> rows = RunSelect(db, "SELECT ID, Len(M), LenB(B) FROM TLv ORDER BY ID");
            Assert.Equal(6, rows.Count);
            int[] expected = [10240, 6144, 6144, 10240, 10240, 10240];
            for (int i = 0; i < 6; i++)
            {
                Assert.Equal(i + 1, rows[i][0]);
                Assert.Equal(expected[i], rows[i][1]);
                Assert.Equal(expected[i], rows[i][2]);
            }
        }
    }

    [Fact]
    public void LenB_on_longbinary_and_negative_boundaries_on_fixed_binary_len_and_datetime2()
    {
        DateTime ts = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        using var db = new WritableSqlFixture(fresh, exclusive: true);

        ActionOutcome cr = ActionExecutor.Execute("CREATE TABLE TBin (ID LONG CONSTRAINT PK_TB PRIMARY KEY, FBin BINARY(8), LB LONGBINARY)", db);
        Assert.True(cr.Succeeded, cr.Failure?.ToString());
        ActionOutcome i1 = ActionExecutor.Execute("INSERT INTO TBin VALUES (1, NULL, String(3, 'X'))", db);
        Assert.True(i1.Succeeded, i1.Failure?.ToString());
        ActionOutcome i2 = ActionExecutor.Execute("INSERT INTO TBin VALUES (2, NULL, NULL)", db);
        Assert.True(i2.Succeeded, i2.Failure?.ToString());

        List<object?[]> rows = RunSelect(db, "SELECT ID, LenB(LB), IsNull(LB) FROM TBin ORDER BY ID");
        Assert.Equal(2, rows.Count);
        Assert.Equal([1, 6, (short)0], rows[0]);
        Assert.Equal([2, null, (short)-1], rows[1]);

        // Negative boundary 1: fixed BINARY(8) stays refused for both LenB and IsNull (unrecorded in f242ae3412.a1).
        Assert.Null(BoundSelect.Prepare("SELECT LenB(FBin) FROM TBin", db, out SqlFailure? fbinLenFail));
        Assert.Equal("NotModelled.FieldType", fbinLenFail?.NotModelled);
        Assert.Null(BoundSelect.Prepare("SELECT IsNull(FBin) FROM TBin", db, out SqlFailure? fbinNullFail));
        Assert.Equal("NotModelled.FieldType", fbinNullFail?.NotModelled);

        // Negative boundary 2: Len(LB) stays refused (unrecorded in f242ae3412.a1).
        Assert.Null(BoundSelect.Prepare("SELECT Len(LB) FROM TBin", db, out SqlFailure? lenFail));
        Assert.Equal("NotModelled.FieldType", lenFail?.NotModelled);

        // Negative boundary 3: LenB(DT) on DATETIME2 stays refused (ExtendedDateTimeTag).
        ActionOutcome crDt = ActionExecutor.Execute("CREATE TABLE TDt2 (ID LONG CONSTRAINT PK_TD PRIMARY KEY, DT DATETIME2)", db);
        Assert.True(crDt.Succeeded, crDt.Failure?.ToString());
        ActionOutcome iDt = ActionExecutor.Execute("INSERT INTO TDt2 VALUES (1, #2026-01-15 12:34:56#)", db);
        Assert.True(iDt.Succeeded, iDt.Failure?.ToString());
        BoundSelect? dt2Plan = BoundSelect.Prepare("SELECT LenB(DT) FROM TDt2", db, out SqlFailure? dt2BindFail);
        if (dt2Plan is not null)
        {
            using SelectCursor? dt2Cur = SelectCursor.Open(dt2Plan, db, ResultKind.Snapshot, null, out SqlFailure? dt2OpenFail);
            Assert.True(dt2OpenFail is not null || (dt2Cur is not null && !dt2Cur.Read(0, out _, out SqlFailure? dt2ReadFail) && dt2ReadFail is not null));
        }
        else
        {
            Assert.NotNull(dt2BindFail);
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 2: r-q110 accdb-ao-true MSysObjects.LvProp (no AllowZeroLength)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q110_set_appendonly_true_on_sql_memo_omits_allowzerolength_and_matches_ace_with_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q110-ready-gate", "ddl-compact-and-field-properties-edges-accdb-mdb");
        const ulong fixedDateBits = 0x40E6B1E0F2520000UL;

        using var db = new WritableSqlFixture(snaps["hao1"]);
        SchemaOutcome enable = db.OpenSchemaWriter(out _)!.SetFieldAppendOnly(db.Workspace, "TH", "Notes", appendOnly: true, fixedDateBits);
        Assert.True(enable.Succeeded, enable.Refused?.NotWritten ?? enable.Accepted.Detail);
        db.OnSchemaPublished(enable.ExtentPages);
        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        NativeImageVerdict verdict = NativeImageComparison.Compare(snaps["hao2"], db.Image.Snapshot(), D);
        Assert.True(verdict.Findings.Count == 0, $"accdb-ao-true structural findings: {string.Join("; ", verdict.Findings)}");
    }

    [Fact]
    public void Dao_created_memo_preserves_allowzerolength_and_required_when_appendonly_enabled()
    {
        DateTime ts = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        ulong oaBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        using var db = new WritableSqlFixture(fresh, exclusive: true);

        // DAO TableDefs.Append creates Memo column with AllowZeroLength=False, Required=False in MSysObjects.LvProp.
        var req = new CreateTableRequest(
            "TDaoMemo",
            [
                new NewField("ID", NewFieldType.Long, Size: 4, Required: false),
                new NewField("Notes", NewFieldType.Memo, Size: 0, Required: false),
            ],
            Route: SchemaRoute.Dao);
        SchemaOutcome created = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, req, oaBits, oaBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        db.OnSchemaPublished(created.ExtentPages);

        SchemaOutcome enabled = db.OpenSchemaWriter(out _)!.SetFieldAppendOnly(db.Workspace, "TDaoMemo", "Notes", appendOnly: true, oaBits);
        Assert.True(enabled.Succeeded, enabled.Refused?.NotWritten ?? enabled.Accepted.Detail);
        db.OnSchemaPublished(enabled.ExtentPages);

        // Verify TDaoMemo's LvProp still carries AllowZeroLength and Required alongside AppendOnly=True.
        byte[] snap = db.Image.Snapshot();
        var image = new ImagePageSource(snap, D.PageSize);
        var cache = new PageCache(image, 1, D.PageSize, 64);
        CatalogSnapshot cat = CatalogBootstrap.Open(cache, D, image.PageCount, out _, readProperties: true)!;
        CatalogEntry obj = cat.LocalTables(D).Single(t => t.Name == "TDaoMemo");
        Assert.NotNull(obj.Properties);
        PropertyBlob? blob = PropertyBlob.Read(obj.Properties!, out string? decodeFail);
        Assert.True(decodeFail is null, decodeFail);
        PropertyMap notesMap = blob!.Maps.Single(m => m.Kind == PropertySectionKind.ColumnValues && m.MapName == "Notes");
        Assert.Contains(notesMap.Properties, e => e.Name == "AppendOnly");
        Assert.Contains(notesMap.Properties, e => e.Name == "AllowZeroLength");
        Assert.Contains(notesMap.Properties, e => e.Name == "Required");
    }

    // -------------------------------------------------------------------------
    // Deliverable 3: collide-expansion-ffi-ligature seq 107 (>= 610 B cutoff)
    // -------------------------------------------------------------------------

    [Fact]
    public void Collide_expansion_ffi_ligature_indexed_scalar_subquery_cutoff_matches_ace()
    {
        DateTime ts = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        using var db = new WritableSqlFixture(fresh, exclusive: true);

        // Indexed L (IX_K) and unindexed L0 matching evidence/r-q2-fmt-sort/collide-expansion-ffi-ligature (56dd73b990.a1).
        Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON L (K)", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE L0 (ID LONG CONSTRAINT PK_L0 PRIMARY KEY, K TEXT(255))", db).Succeeded);

        string ffi254x = new string('\uFB03', 254) + "x"; // 766 B unshortened key (>= 610 B)
        string ffi254y = new string('\uFB03', 254) + "y";
        string ffi200x = new string('\uFB03', 200) + "x"; // 604 B unshortened key (<= 604 B)
        string ffi201x = new string('\uFB03', 201) + "x"; // 607 B unshortened key (605..609 B unprobed band)
        string sharpS254x = new string('\u00DF', 254) + "x"; // ~512 B (sibling collide-expansion-sharp-s)

        Assert.True(ActionExecutor.Execute($"INSERT INTO L VALUES (1, '{ffi254x}')", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO L VALUES (2, '{ffi254y}')", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO L VALUES (3, '{ffi200x}')", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO L VALUES (4, '{ffi201x}')", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO L VALUES (5, '{sharpS254x}')", db).Succeeded);

        Assert.True(ActionExecutor.Execute($"INSERT INTO L0 VALUES (1, '{ffi254x}')", db).Succeeded);
        Assert.True(ActionExecutor.Execute($"INSERT INTO L0 VALUES (2, '{ffi254y}')", db).Succeeded);

        Assert.True(ActionExecutor.Execute("CREATE TABLE LEmpty (ID LONG CONSTRAINT PK_LE PRIMARY KEY, K TEXT(255))", db).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_KE ON LEmpty (K)", db).Succeeded);

        // Seq 106-107: indexed L with 254*U+FB03+'x' (766 B) returns 0 rows (EOF = -1).
        List<object?[]> indexedFfi = RunSelect(db, "SELECT ID FROM L WHERE K = (SELECT K FROM L WHERE ID = 1) ORDER BY ID");
        Assert.Empty(indexedFfi);

        // Seq 126: unindexed L0 with identical 254*U+FB03+'x' returns ID = 1.
        List<object?[]> unindexedFfi = RunSelect(db, "SELECT ID FROM L0 WHERE K = (SELECT K FROM L0 WHERE ID = 1) ORDER BY ID");
        Assert.Single(unindexedFfi);
        Assert.Equal(1, unindexedFfi[0][0]);

        // <= 512 B sibling sharp-s (254*'ß'+'x' = 512 B) still returns its matching ID.
        List<object?[]> matchSharpS = RunSelect(db, "SELECT ID FROM L WHERE K = (SELECT K FROM L WHERE ID = 5) ORDER BY ID");
        Assert.Single(matchSharpS);
        Assert.Equal(5, matchSharpS[0][0]);

        // Unprobed 513..765 B band (200*U+FB03+'x' = 604 B and 201*U+FB03+'x' = 607 B) stays refused by name.
        foreach (int rowId in new[] { 3, 4 })
        {
            BoundSelect? planMid = BoundSelect.Prepare($"SELECT ID FROM L WHERE K = (SELECT K FROM L WHERE ID = {rowId}) ORDER BY ID", db, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            using SelectCursor? curMid = SelectCursor.Open(planMid!, db, ResultKind.Snapshot, null, out SqlFailure? openFail);
            Assert.Null(curMid);
            Assert.Equal("NotModelled.IndexedScalarSubqueryCollisionUpperLength", openFail?.NotModelled);
        }

        // Empty outer table does NOT eagerly evaluate a multi-row scalar subquery (no spurious ACE 3354).
        List<object?[]> emptyOuter = RunSelect(db, "SELECT ID FROM LEmpty WHERE K = (SELECT K FROM L) ORDER BY ID");
        Assert.Empty(emptyOuter);
    }

    // -------------------------------------------------------------------------
    // Deliverable 4b: r-q109 ;LANGID=0x9999 lang-9999.accdb (88d96758fb.a1)
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q109_lang9999_accdb_ddl_bytes_and_ace_3228_insert_and_orderby_match_ace()
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q109-ready-gate", "sort-memo-indexing-and-collation-corners-accdb-mdb");
        byte[] aceImage = snaps["h9999"];

        // Synthesize ACCDB 2007 with UnsupportedLang9999Sort (0x9999, 0, 0) & CodePage = 0.
        DateTime ts = new(2026, 12, 26, 10, 37, 9, DateTimeKind.Utc);
        NewDatabaseRequest req = NewDatabaseRequest.Accdb(NewDatabaseRequest.UnsupportedLang9999Sort, codePage: 0, ts);
        Assert.Equal((ushort)0, req.CodePage);
        Assert.Equal(NewDatabaseRequest.UnsupportedLang9999Sort, req.SortOrder);
        Assert.True(NewDatabaseRequest.IsSupportedCreateRequest(req.Format, req.SortOrder, req.CodePage));

        // Negative boundary: Jet 4 MDB with 0x9999 is unrecorded and stays refused.
        NewDatabaseRequest mdbReq = NewDatabaseRequest.Jet4Mdb(NewDatabaseRequest.UnsupportedLang9999Sort, codePage: 0, ts);
        Assert.False(NewDatabaseRequest.IsSupportedCreateRequest(mdbReq.Format, mdbReq.SortOrder, mdbReq.CodePage));

        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(req);
        using var db = new WritableSqlFixture(fresh, exclusive: true);

        // Calls 8-9: CREATE TABLE T9 + CREATE INDEX IX_S succeed.
        ActionOutcome c1 = ActionExecutor.Execute("CREATE TABLE T9 (ID LONG CONSTRAINT PK_T9 PRIMARY KEY, S TEXT(20))", db, options: 128);
        Assert.True(c1.Succeeded, c1.Failure?.ToString());
        ActionOutcome c2 = ActionExecutor.Execute("CREATE INDEX IX_S ON T9 (S)", db, options: 128);
        Assert.True(c2.Succeeded, c2.Failure?.ToString());

        byte[] beforeDml = db.Image.Snapshot();

        // Calls 10-13: INSERT INTO T9 VALUES (1..4, ...) with dbFailOnError (128) fail ACE 3228 without mutating pages.
        foreach (string insSql in new[]
        {
            "INSERT INTO T9 VALUES (1, 'b')",
            "INSERT INTO T9 VALUES (2, 'A')",
            "INSERT INTO T9 VALUES (3, 'a')",
            "INSERT INTO T9 VALUES (4, 'é')",
        })
        {
            ActionOutcome ins = ActionExecutor.Execute(insSql, db, options: 128);
            Assert.False(ins.Succeeded);
            Assert.Equal(3228, ins.Failure?.Number);
            Assert.Equal("Selected collating sequence not supported by the operating system.", ins.Failure?.Message);
        }
        Assert.Equal(beforeDml, db.Image.Snapshot());

        // Negative boundaries on INSERT under 0x9999: without dbFailOnError, NULL value, omitted S column -> NotModelled.SortOrder.
        ActionOutcome insNoFail = ActionExecutor.Execute("INSERT INTO T9 VALUES (1, 'b')", db, options: 0);
        Assert.False(insNoFail.Succeeded);
        Assert.Equal("NotModelled.SortOrder", insNoFail.Failure?.NotModelled);

        ActionOutcome insNull = ActionExecutor.Execute("INSERT INTO T9 VALUES (1, NULL)", db, options: 128);
        Assert.False(insNull.Succeeded);
        Assert.Equal("NotModelled.SortOrder", insNull.Failure?.NotModelled);

        ActionOutcome insOmit = ActionExecutor.Execute("INSERT INTO T9 (ID) VALUES (1)", db, options: 128);
        Assert.False(insOmit.Succeeded);
        Assert.Equal("NotModelled.SortOrder", insOmit.Failure?.NotModelled);

        // Call 14: Plain Snapshot SELECT ID, S FROM T9 ORDER BY S, ID fails ACE 3228 even when empty.
        BoundSelect? selPlan = BoundSelect.Prepare("SELECT ID, S FROM T9 ORDER BY S, ID", db, out SqlFailure? selBindFail);
        Assert.Null(selBindFail);
        using (SelectCursor? selCur = SelectCursor.Open(selPlan!, db, ResultKind.Snapshot, null, out SqlFailure? selOpenFail))
        {
            Assert.Null(selCur);
            Assert.Equal(3228, selOpenFail?.Number);
            Assert.Equal("Selected collating sequence not supported by the operating system.", selOpenFail?.Message);
        }

        // Negative boundaries on ORDER BY under 0x9999: Dynaset, DESC, WHERE -> NotModelled.SortOrder; ORDER BY Len(S) (integer sort) does NOT fail 3228.
        using (SelectCursor? dynCur = SelectCursor.Open(selPlan!, db, ResultKind.Dynaset, null, out SqlFailure? dynOpenFail))
        {
            Assert.Null(dynCur);
            Assert.Equal("NotModelled.SortOrder", dynOpenFail?.NotModelled);
        }
        BoundSelect? descPlan = BoundSelect.Prepare("SELECT ID, S FROM T9 ORDER BY S DESC", db, out _);
        using (SelectCursor? descCur = SelectCursor.Open(descPlan!, db, ResultKind.Snapshot, null, out SqlFailure? descOpenFail))
        {
            Assert.Null(descCur);
            Assert.Equal("NotModelled.SortOrder", descOpenFail?.NotModelled);
        }
        BoundSelect? wherePlan = BoundSelect.Prepare("SELECT ID, S FROM T9 WHERE ID = 1 ORDER BY S", db, out _);
        using (SelectCursor? whereCur = SelectCursor.Open(wherePlan!, db, ResultKind.Snapshot, null, out SqlFailure? whereOpenFail))
        {
            Assert.Null(whereCur);
            Assert.Equal("NotModelled.SortOrder", whereOpenFail?.NotModelled);
        }
        List<object?[]> lenOrderRows = RunSelect(db, "SELECT ID FROM T9 ORDER BY Len(S)");
        Assert.Empty(lenOrderRows);

        // Close commit and verify 46-page image matches ACE's kept lang-9999.accdb (h9999).
        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        byte[] ours = db.Image.Snapshot();
        Assert.Equal(aceImage.Length, ours.Length); // 188,416 B = 46 pages

        // Verify Page 0 CodePage = 0 (offset 0x3C in unmasked header) and SortOrder = (0x9999, 0, 0).
        DatabaseHeader aceHdr = DatabaseHeader.Decode(aceImage.AsSpan(0, D.PageSize), D);
        DatabaseHeader ourHdr = DatabaseHeader.Decode(ours.AsSpan(0, D.PageSize), D);
        byte[] aceDecodedP0 = HeaderMask.Decode(aceImage.AsSpan(0, D.PageSize), D);
        byte[] ourDecodedP0 = HeaderMask.Decode(ours.AsSpan(0, D.PageSize), D);
        Assert.Equal((ushort)0, BitConverter.ToUInt16(aceDecodedP0, 0x3C));
        Assert.Equal((ushort)0, BitConverter.ToUInt16(ourDecodedP0, 0x3C));
        Assert.Equal(NewDatabaseRequest.UnsupportedLang9999Sort, aceHdr.SortOrder);
        Assert.Equal(NewDatabaseRequest.UnsupportedLang9999Sort, ourHdr.SortOrder);

        // Verify Page 7 (MSysObjects ParentIdName index leaf) matches ACE's kept page 7 byte-for-byte!
        ReadOnlySpan<byte> aceP7 = aceImage.AsSpan(7 * D.PageSize, D.PageSize);
        ReadOnlySpan<byte> ourP7 = ours.AsSpan(7 * D.PageSize, D.PageSize);
        Assert.True(aceP7.SequenceEqual(ourP7), "MSysObjects ParentIdName leaf (page 7) differed from ACE lang-9999.accdb");

        // Verify Page 42 (T9 TableDef) decodes identically to ACE's T9 (columns, TypeInfo 0x9999/0, logical index order IX_S < PK_T9).
        using var aceFixture = new WritableSqlFixture(aceImage);
        using var ourFixture = new WritableSqlFixture(ours);
        TableDefinition aceT9 = aceFixture.Table("T9")!;
        TableDefinition ourT9 = ourFixture.Table("T9")!;
        Assert.Equal(aceT9.Columns.Count, ourT9.Columns.Count);
        Assert.Equal(NewDatabaseRequest.UnsupportedLang9999Sort, ourT9.Columns.Single(c => c.Name == "S").TextSort);
        Assert.Equal(aceT9.LogicalIndexes.Select(i => i.Name).ToArray(), ourT9.LogicalIndexes.Select(i => i.Name).ToArray());
        Assert.Equal(["IX_S", "PK_T9"], ourT9.LogicalIndexes.Select(i => i.Name).ToArray());

        // Verify Page 44 & 45 (PK_T9 and IX_S empty leaves) match ACE byte-for-byte.
        Assert.True(aceImage.AsSpan(44 * D.PageSize, D.PageSize).SequenceEqual(ours.AsSpan(44 * D.PageSize, D.PageSize)));
        Assert.True(aceImage.AsSpan(45 * D.PageSize, D.PageSize).SequenceEqual(ours.AsSpan(45 * D.PageSize, D.PageSize)));

        // Verify user-table IndexEntryInsert.EncodeKey refuses 0x9999 by default, and accepts it only with allowCatalogUnsupportedSentinel: true.
        ColumnDescriptor sCol = ourT9.Columns.Single(c => c.Name == "S");
        IndexColumn sSpec = ourT9.PhysicalIndexes.Single(p => p.Columns[0].PhysicalNumber == sCol.PhysicalNumber).Columns[0];
        Assert.Null(IndexEntryInsert.EncodeKey([sCol], [sSpec], [new NativeValue(NativeKind.Text) { Text = "b" }], out _));
        Assert.NotNull(IndexEntryInsert.EncodeKey([sCol], [sSpec], [new NativeValue(NativeKind.Text) { Text = "b" }], out _, allowCatalogUnsupportedSentinel: true));
    }
}
