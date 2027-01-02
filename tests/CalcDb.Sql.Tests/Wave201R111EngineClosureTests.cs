using System.Text.Json;

using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using CalcDb.Evidence;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 201 Track 1 (R-SORT-3 / R-FMT-2 / R-CAT-1 / R-TXN-1 / R-CRASH-1):
/// replays the sealed ready-gate records:
/// <list type="bullet">
/// <item><c>evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb</c> (<c>63802b5fea.a1</c>)</item>
/// <item><c>evidence/r-q111-ready-gate/allocator-lval-replace-and-txn-rollback-pages-accdb-mdb</c> (<c>f242ae3412.a1</c>)</item>
/// <item><c>evidence/r-crash-1-kill/mdb-kill-lv-replace-ace-first</c> (<c>8df8a49cec.a1</c>)</item>
/// <item><c>evidence/r-q110-ready-gate/ddl-compact-and-field-properties-edges-accdb-mdb</c> (<c>ac089f671a.a1</c>, <c>q110-fp.mdb</c>)</item>
/// </list>
/// </summary>
public sealed class Wave201R111EngineClosureTests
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

    private static ActionOutcome ExecuteAdoDdl(string sql, WritableSqlFixture db)
    {
        BoundDdl? plan = DdlBinder.Prepare(sql, db, out SqlFailure? bindFail, SchemaRoute.Ado);
        if (plan is null)
        {
            return new ActionOutcome(0, bindFail);
        }
        return DdlExecutor.Execute(plan, db, source: ActionErrorSource.Ado);
    }

    private static BoundSelect Prepare(ISqlDatabase db, string sql)
    {
        BoundSelect? plan = BoundSelect.Prepare(sql, db, out SqlFailure? failure);
        Assert.True(failure is null, $"Bind failed for '{sql}': {failure}");
        Assert.NotNull(plan);
        return plan!;
    }

    private static SelectCursor Open(BoundSelect plan, ISqlDatabase db, ResultKind kind)
    {
        SelectCursor? cur = SelectCursor.Open(plan, db, kind, parameters: null, out SqlFailure? failure);
        Assert.True(failure is null, $"Open failed ({kind}): {failure}");
        Assert.NotNull(cur);
        return cur!;
    }

    private static List<object?[]> Drain(SelectCursor cursor)
    {
        var rows = new List<object?[]>();
        while (!cursor.Eof)
        {
            var row = new object?[cursor.Columns.Count];
            for (int i = 0; i < row.Length; i++)
            {
                Assert.True(cursor.Read(i, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[i] = (VarType)v.Vt switch
                {
                    VarType.Null or VarType.Empty => null,
                    VarType.I2 => (short)v.Int64,
                    VarType.I4 => (int)v.Int64,
                    VarType.Bstr => v.Pointer == 0 ? "" : Bstrs.Chars(v.Pointer).ToString(),
                    VarType.Bool => v.Int64 != 0,
                    _ => v.Int64,
                };
            }
            rows.Add(row);
            if (cursor.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
        }
        return rows;
    }

    // -------------------------------------------------------------------------
    // Deliverable 3: q110-fp.mdb 6-field exclusive Jet 4 MDB TableDefs.Append
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q110_exclusive_jet4_mdb_6field_tabledefs_append_tfp_matches_ace_structurally()
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q110-ready-gate", "ddl-compact-and-field-properties-edges-accdb-mdb");
        DateTime ts = new(2026, 12, 26, 11, 15, 22, DateTimeKind.Utc);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(ts));

        using var db = new WritableSqlFixture(fresh, exclusive: true);
        var req = new CreateTableRequest(
            "TFp",
            [
                new NewField("ID", NewFieldType.Long),
                new NewField("TReq", NewFieldType.Text, Size: 20, Required: true, AllowZeroLength: false, DefaultValue: "'def'", ValidationRule: "<>'bad'", ValidationText: "no bad"),
                new NewField("TAllowZ", NewFieldType.Text, Size: 20, Required: false, AllowZeroLength: true),
                new NewField("NumC", NewFieldType.Currency, DefaultValue: "12.5"),
                new NewField("DtF", NewFieldType.DateTime, DefaultValue: "#2026-01-15#"),
                new NewField("TNoComp", NewFieldType.Text, Size: 20),
            ],
            SchemaRoute.Dao);
        SchemaOutcome created = db.OpenSchemaWriter(out _)!.CreateTable(db.Workspace, req, dateBits, dateBits);
        Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
        db.OnSchemaPublished(created.ExtentPages);

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        NativeImageVerdict verdict = NativeImageComparison.Compare(snaps["hfpm0"], db.Image.Snapshot(), D);
        Assert.True(verdict.Findings.Count == 0, $"q110-fp.mdb TFp structural findings: {string.Join("; ", verdict.Findings)}");
    }

    // -------------------------------------------------------------------------
    // Deliverable 1 Part B: Memo->Text(255) & Indexed Text(200)->Text(100)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("hma0", "hma1", "hma2")]
    [InlineData("hmm0", "hmm1", "hmm2")]
    public void R_q111_partB_memo_alter_and_indexed_text_narrow_dao_vs_ado_match_ace_structurally(
        string beforeHandle,
        string afterDaoHandle,
        string afterAdoHandle)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q111-ready-gate", "sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb");

        // 1. DAO route: truncate Memo >8KB chains -> Text(255), create IX_MK2_D, narrow indexed Text(200) -> Text(100).
        using (var db = new WritableSqlFixture(snaps[beforeHandle]))
        {
            ActionOutcome altMemo = ActionExecutor.Execute("ALTER TABLE MM2_Dao ALTER COLUMN MK TEXT(255)", db, options: 128);
            Assert.True(altMemo.Succeeded, $"MM2_Dao ALTER COLUMN ({beforeHandle}): {altMemo.Failure}");

            ActionOutcome ixMk2 = ActionExecutor.Execute("CREATE INDEX IX_MK2_D ON MM2_Dao (MK)", db, options: 128);
            Assert.True(ixMk2.Succeeded, $"CREATE IX_MK2_D ({beforeHandle}): {ixMk2.Failure}");

            using (BoundSelect plan = Prepare(db, "SELECT ID, Len(MK), Left(MK, 4), Right(MK, 4) FROM MM2_Dao ORDER BY ID"))
            using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
            {
                List<object?[]> rows = Drain(cur);
                Assert.Equal(4, rows.Count);
                Assert.Equal(5, rows[0][1]);
                Assert.Equal(255, rows[1][1]);
                Assert.Equal(255, rows[2][1]);
                Assert.Equal(255, rows[3][1]);
            }

            ActionOutcome altTk = ActionExecutor.Execute("ALTER TABLE MM_Dao ALTER COLUMN TK TEXT(100)", db, options: 128);
            Assert.True(altTk.Succeeded, $"MM_Dao ALTER COLUMN ({beforeHandle}): {altTk.Failure}");

            using (BoundSelect plan = Prepare(db, "SELECT ID, Len(TK), Left(TK, 4), Right(TK, 4) FROM MM_Dao ORDER BY ID"))
            using (SelectCursor cur = Open(plan, db, ResultKind.Snapshot))
            {
                List<object?[]> rows = Drain(cur);
                Assert.Equal(4, rows.Count);
                Assert.Equal(5, rows[0][1]);
                Assert.Equal(100, rows[1][1]);
                Assert.Equal(100, rows[2][1]);
                Assert.Equal(100, rows[3][1]);
            }

            // Verify rebuilt IX_TK_D index walk order matches calls 207-211 (1, 2, 3, 4).
            TableDefinition mmDao = db.Table("MM_Dao")!;
            using (TableCursor tc = TableCursor.Open(db.Cache, D, mmDao, db.Image.PageCount, 0, out _)!)
            {
                Assert.Equal(IndexRefusal.None, tc.SetIndex("IX_TK_D"));
                List<int> walked = [];
                for (tc.MoveFirst(); !tc.Eof; tc.MoveNext())
                {
                    walked.Add((int)tc.Read(mmDao.Columns[0]).Value.Integer);
                }
                Assert.Equal([1, 2, 3, 4], walked);
            }

            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            NativeImageVerdict daoVerdict = NativeImageComparison.Compare(snaps[afterDaoHandle], db.Image.Snapshot(), D);
            Assert.True(daoVerdict.Findings.Count == 0, $"Part B after-DAO ({afterDaoHandle}) findings: {string.Join("; ", daoVerdict.Findings)}");
        }

        // 2. ADO route: MM2_Ado -> ACE 3163 (0 bytes), CREATE INDEX IX_MK2_A succeeds, MM_Ado -> ACE 3163 (0 bytes).
        using (var db = new WritableSqlFixture(snaps[afterDaoHandle]))
        {
            byte[] preAdo = db.Image.Snapshot();
            ActionOutcome adoMemo = ExecuteAdoDdl("ALTER TABLE MM2_Ado ALTER COLUMN MK TEXT(255)", db);
            Assert.False(adoMemo.Succeeded);
            Assert.Equal(3163, adoMemo.Failure?.Number);
            Assert.Equal(preAdo, db.Image.Snapshot());

            ActionOutcome adoIx = ExecuteAdoDdl("CREATE INDEX IX_MK2_A ON MM2_Ado (MK)", db);
            Assert.True(adoIx.Succeeded, $"ADO CREATE IX_MK2_A ({afterAdoHandle}): {adoIx.Failure}");

            byte[] afterIx = db.Image.Snapshot();
            ActionOutcome adoTk = ExecuteAdoDdl("ALTER TABLE MM_Ado ALTER COLUMN TK TEXT(100)", db);
            Assert.False(adoTk.Succeeded);
            Assert.Equal(3163, adoTk.Failure?.Number);
            Assert.Equal(afterIx, db.Image.Snapshot());

            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            NativeImageVerdict adoVerdict = NativeImageComparison.Compare(snaps[afterAdoHandle], db.Image.Snapshot(), D);
            Assert.True(adoVerdict.Findings.Count == 0, $"Part B after-ADO ({afterAdoHandle}) findings: {string.Join("; ", adoVerdict.Findings)}");
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 1 Part C: 2-col mixed-type CREATE INDEX & non-PK UNIQUE FK
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false, "hxa")]
    [InlineData(true, "hxm")]
    public void R_q111_partC_2col_mixed_type_create_index_and_nonpk_unique_fk_match_ace_structurally(bool isMdb, string handle)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q111-ready-gate", "sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb");
        DateTime ts = new(2026, 12, 26, 12, 40, 58, DateTimeKind.Utc);
        byte[] fresh = NewDatabaseSynthesizer.SynthesizeImage(
            isMdb ? NewDatabaseRequest.Jet4MdbGeneral(ts) : NewDatabaseRequest.AccdbGeneral(ts));

        using var db = new WritableSqlFixture(fresh, exclusive: true);

        Assert.True(ActionExecutor.Execute("CREATE TABLE TMixEmp (ID LONG CONSTRAINT PK_TME PRIMARY KEY, T TEXT(20), D DOUBLE, C CURRENCY, DT DATETIME, G GUID, YN YESNO)", db, options: 128).Succeeded);
        foreach (string idxSql in new[]
        {
            "CREATE INDEX IX_TD_E ON TMixEmp (T, D)",
            "CREATE INDEX IX_TC_E ON TMixEmp (T, C)",
            "CREATE INDEX IX_TDT_E ON TMixEmp (T, DT)",
            "CREATE INDEX IX_TG_E ON TMixEmp (T, G)",
            "CREATE INDEX IX_TYN_E ON TMixEmp (T, YN)",
        })
        {
            ActionOutcome r = ActionExecutor.Execute(idxSql, db, options: 128);
            Assert.True(r.Succeeded, $"{idxSql} ({handle}): {r.Failure}");
        }

        Assert.True(ActionExecutor.Execute("CREATE TABLE TMix (ID LONG CONSTRAINT PK_TM PRIMARY KEY, T TEXT(20), D DOUBLE, C CURRENCY, DT DATETIME, G GUID, YN YESNO)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix VALUES (1, 'b', 2.5, 10.50, #2026-01-15#, '{11111111-1111-1111-1111-111111111111}', True)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix VALUES (2, 'b', -1.25, -5.25, #2025-12-31#, '{22222222-2222-2222-2222-222222222222}', False)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix VALUES (3, 'a', 0.0, 0.00, #2026-06-01 12:30:00#, '{00000001-2222-3333-4444-555555555555}', True)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix VALUES (4, 'a', NULL, NULL, NULL, NULL, False)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO TMix VALUES (5, NULL, 1.0, 1.00, #2026-01-01#, '{FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF}', True)", db, options: 128).Succeeded);

        foreach (string idxSql in new[]
        {
            "CREATE INDEX IX_TD ON TMix (T, D)",
            "CREATE INDEX IX_TC ON TMix (T, C)",
            "CREATE INDEX IX_TDT ON TMix (T, DT)",
            "CREATE INDEX IX_TG ON TMix (T, G)",
            "CREATE INDEX IX_TYN ON TMix (T, YN)",
        })
        {
            ActionOutcome r = ActionExecutor.Execute(idxSql, db, options: 128);
            Assert.True(r.Succeeded, $"{idxSql} ({handle}): {r.Failure}");
        }

        // Verify exact index walk order across all 5 mixed-type 2-column indexes (calls 340-354 of 63802b5fea.a1).
        TableDefinition tMix = db.Table("TMix")!;
        (string IndexName, int[] ExpectedIds)[] expectedWalks =
        [
            ("IX_TD", [5, 4, 3, 2, 1]),
            ("IX_TC", [5, 4, 3, 2, 1]),
            ("IX_TDT", [5, 4, 3, 2, 1]),
            ("IX_TG", [5, 4, 3, 1, 2]),
            ("IX_TYN", [5, 3, 4, 1, 2]),
        ];
        using (TableCursor tc = TableCursor.Open(db.Cache, D, tMix, db.Image.PageCount, 0, out _)!)
        {
            foreach ((string indexName, int[] expectedIds) in expectedWalks)
            {
                Assert.Equal(IndexRefusal.None, tc.SetIndex(indexName));
                List<int> actual = [];
                for (tc.MoveFirst(); !tc.Eof; tc.MoveNext())
                {
                    actual.Add((int)tc.Read(tMix.Columns[0]).Value.Integer);
                }
                Assert.Equal(expectedIds, actual);
            }
        }

        // Non-PK UNIQUE FK (PUq.Code -> CSub.PCode)
        ActionOutcome cPuq = ActionExecutor.Execute("CREATE TABLE PUq (ID LONG CONSTRAINT PK_PUq PRIMARY KEY, Code LONG CONSTRAINT UQ_Code UNIQUE)", db, options: 128);
        Assert.True(cPuq.Succeeded, $"CREATE PUq ({handle}): {cPuq.Failure}");
        ActionOutcome cCSub = ActionExecutor.Execute("CREATE TABLE CSub (ID LONG CONSTRAINT PK_CSub PRIMARY KEY, PCode LONG CONSTRAINT FK_NSC REFERENCES PUq(Code))", db, options: 128);
        Assert.True(cCSub.Succeeded, $"CREATE CSub ({handle}): {cCSub.Failure}");

        Assert.True(ActionExecutor.Execute("INSERT INTO PUq VALUES (1, 100)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO PUq VALUES (2, 200)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO CSub VALUES (10, 100)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO CSub VALUES (11, NULL)", db, options: 128).Succeeded);

        ActionOutcome orphan = ActionExecutor.Execute("INSERT INTO CSub VALUES (12, 999)", db, options: 128);
        Assert.False(orphan.Succeeded);
        Assert.Equal(3201, orphan.Failure?.Number);

        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        NativeImageVerdict verdict = NativeImageComparison.Compare(snaps[handle], db.Image.Snapshot(), D);
        Assert.True(verdict.Findings.Count == 0, $"Part C ({handle}) structural findings: {string.Join("; ", verdict.Findings)}");
    }

    // -------------------------------------------------------------------------
    // Deliverable 1 Part A: Inspect kept 3-page LD / LD_A snapshots
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("hsa", 46u, 49u, 50u)]
    [InlineData("hsm", 23u, 26u, 27u)]
    public void R_q111_partA_ld_3page_layout_equality_join_and_ix_kd_walk_match_ace(
        string handle,
        uint p1,
        uint p2,
        uint p3)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q111-ready-gate", "sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb");
        using var db = new WritableSqlFixture(snaps[handle]);
        TableDefinition ld = db.Table("LD")!;
        IReadOnlyList<uint> pages = UsageMaps.Pages(new PageSource(db.Cache), D, ld.OwnedMap, db.Image.PageCount, out _)!;
        Assert.Equal([p1, p2, p3], pages);

        // Verify exact row distribution across the 3 pages (Page 2 starts at ID 52, explaining len-series-sharp-s-accdb q751's [Page 2, Page 3, Page 1] rotation).
        int[][] expectedPageIds =
        [
            [11, 12, 13, 21, 22, 23, 31, 32, 33, 41, 42, 43, 51],
            [52, 53, 61, 62, 63, 71, 72],
            [73, 81, 82, 83],
        ];
        for (int i = 0; i < 3; i++)
        {
            using PagePin pin = db.Cache.Pin(pages[i]).Pin!;
            int rows = (int)D.DataPage.RowCount.Read(pin.Bytes);
            var ids = new List<int>(rows);
            for (int s = 0; s < rows; s++)
            {
                using RowView? rv = RowResolver.Resolve(new PageSource(db.Cache), D, new RowId(pages[i], (byte)s), out _);
                if (rv is { } resolved)
                {
                    ids.Add((int)FieldDecoder.Read(resolved, ld, ld.Columns[0], new PageSource(db.Cache), D).Integer);
                }
            }
            Assert.Equal(expectedPageIds[i], ids);
        }

        // A.K = B.K WHERE A.ID < B.ID returns (81, 82) on LD (254*'ß'+'x'/'y' shortened-key collision) and empty on LD_A.
        using (BoundSelect eqPlan = Prepare(db, "SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K = B.K WHERE A.ID < B.ID"))
        using (SelectCursor eqCur = Open(eqPlan, db, ResultKind.Snapshot))
        {
            List<object?[]> eqRows = Drain(eqCur);
            Assert.Single(eqRows);
            Assert.Equal(81, eqRows[0][0]);
            Assert.Equal(82, eqRows[0][1]);
        }
        using (BoundSelect eqPlanA = Prepare(db, "SELECT A.ID, B.ID FROM LD_A AS A INNER JOIN LD_A AS B ON A.K = B.K WHERE A.ID < B.ID"))
        using (SelectCursor eqCurA = Open(eqPlanA, db, ResultKind.Snapshot))
        {
            Assert.Empty(Drain(eqCurA));
        }

        // IX_KD walk on LD puts 82 before 81 (CRC16 trailer inversion), then 71, 72, ..., 11, 12, 13, 23, ..., 83.
        using (TableCursor tc = db.OpenCursor(ld, out _)!)
        {
            Assert.Equal(IndexRefusal.None, tc.SetIndex("IX_KD"));
            Assert.Equal(MoveOutcome.Moved, tc.MoveFirst());
            var walkIds = new List<int>();
            while (!tc.Eof)
            {
                walkIds.Add((int)tc.Read(ld.Columns[0]).Value.Integer);
                if (tc.MoveNext() != MoveOutcome.Moved)
                {
                    break;
                }
            }
            Assert.Equal([82, 81, 71, 72, 61, 62, 51, 52, 41, 42, 31, 32, 21, 22, 11, 12, 13, 23, 33, 43, 53, 63, 73, 83], walkIds);
        }

        // Multi-page A.K < B.K WHERE A.ID + 1 = B.ID emits ascending physical OwnedMap scan order on both LD and LD_A
        // (evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb 63802b5fea.a1 calls
        // 61/70/302/306 and evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb).
        (int, int)[] expectedLt =
        [
            (11, 12), (12, 13), (21, 22), (22, 23), (31, 32), (32, 33), (41, 42), (42, 43),
            (51, 52), (52, 53), (61, 62), (62, 63), (71, 72), (72, 73), (81, 82), (82, 83),
        ];
        foreach (string tblName in new[] { "LD", "LD_A" })
        {
            using BoundSelect ltPlan = Prepare(db, $"SELECT A.ID, B.ID FROM {tblName} AS A INNER JOIN {tblName} AS B ON A.K < B.K WHERE A.ID + 1 = B.ID");
            using SelectCursor ltCur = Open(ltPlan, db, ResultKind.Snapshot);
            (int, int)[] actualLt = [.. Drain(ltCur).Select(r => ((int)r[0]!, (int)r[1]!))];
            Assert.Equal(expectedLt, actualLt);
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 2: mdb-kill-lv-replace seq 12 + f242ae3412.a1 Phases 1, 2, 3
    // -------------------------------------------------------------------------

    [Fact]
    public void R_crash_1_kill_mdb_lv_replace_seq12_matches_r_q112_committed_bytes()
    {
        // evidence/r-q112-ready-gate/mdb-lv-replace-full-page-committed-mdb (r-q112-mdb-lv-replace.a1.json):
        // committed Jet 4 MDB full-LVAL-page (!inFreeMap) Memo replacement removes slot 0 from page 23
        // (free 74 -> 1074 >= 264), returns page 23 to LV FreeMap (page 20 offset 3758: 00 -> 80), and
        // chains pages 49..68 into LV OwnedMap.
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q112-ready-gate", "mdb-lv-replace-full-page-committed-mdb");
        using var db = new WritableSqlFixture(snaps["h0"]);
        string big = new('L', 40000);
        ActionOutcome res = ActionExecutor.Execute($"UPDATE T SET M = '{big}' WHERE ID = 1", db, options: 128);
        Assert.True(res.Succeeded, res.Failure?.ToString());
        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        NativeImageVerdict verdict = NativeImageComparison.Compare(snaps["h2"], db.Image.Snapshot(), D);
        Assert.True(verdict.Findings.Count == 0, $"r-q112-mdb-lv-replace h2 findings: {string.Join("; ", verdict.Findings)}");
    }

    [Theory]
    [InlineData("hla0", "hla1", "hla2", "hla3", "hla4")]
    [InlineData("hlm0", "hlm1", "hlm2", "hlm3", "hlm4")]
    public unsafe void R_q111_allocator_phase1_lval_replace_matches_ace_structurally(
        string h0,
        string h1,
        string h2,
        string h3,
        string h4)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q111-ready-gate", "allocator-lval-replace-and-txn-rollback-pages-accdb-mdb");

        // Phase 1 Step 1 (10KB -> 100B): SQL UPDATE row 2 + Edit/Update row 3
        using (var db = new WritableSqlFixture(snaps[h0]))
        {
            ActionOutcome u1 = ActionExecutor.Execute("UPDATE TLv SET M = String(100, 's'), B = String(50, 's') WHERE ID = 2", db, options: 128);
            Assert.True(u1.Succeeded, $"P1-100b SQL ({h1}): {u1.Failure}");

            TableDefinition tbl = db.Table("TLv")!;
            TableEditContext ctx = db.EditContext("TLv", out string? ctxFail)!;
            Assert.Null(ctxFail);
            using TableCursor cur = db.OpenCursor(tbl, out string? curFail)!;
            Assert.Null(curFail);
            Assert.Equal(IndexRefusal.None, cur.SetIndex("PK_TLv"));
            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 3))], out bool found1));
            Assert.True(found1);
            using var frame = new EditFrame(ctx, cur, db.Workspace);
            Assert.True(frame.Edit().Succeeded);
            using OwnedVariant mv = OwnedVariant.FromText(new string('s', 100));
            nint psa = SafeArrays.Create(VarType.UI1, (Lower: 0, Count: 100));
            new Span<byte>((void*)SafeArrays.ElementPointer(psa, 0), 100).Fill((byte)'S');
            using OwnedVariant bv = OwnedVariant.TakeArray(psa, VarType.UI1);
            Assert.True(frame.Assign(tbl.Columns[1], *mv.Pointer).Succeeded);
            Assert.True(frame.Assign(tbl.Columns[2], *bv.Pointer).Succeeded);
            UpdateOutcome upd = frame.Update();
            Assert.True(upd.Succeeded, $"P1-100b DAO ({h1}): {upd}");

            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            NativeImageVerdict v1 = NativeImageComparison.Compare(snaps[h1], db.Image.Snapshot(), D);
            Assert.True(v1.Findings.Count == 0, $"P1-100b ({h1}) findings: {string.Join("; ", v1.Findings)}");
        }

        // Phase 1 Step 2 (100B -> 14KB)
        using (var db = new WritableSqlFixture(snaps[h1]))
        {
            ActionOutcome u1 = ActionExecutor.Execute("UPDATE TLv SET M = String(14336, 'L'), B = String(7168, 'L') WHERE ID = 2", db, options: 128);
            Assert.True(u1.Succeeded, $"P1-14kb SQL row2 ({h2}): {u1.Failure}");
            ActionOutcome u2 = ActionExecutor.Execute("UPDATE TLv SET M = String(14336, 'L'), B = String(7168, 'L') WHERE ID = 3", db, options: 128);
            Assert.True(u2.Succeeded, $"P1-14kb SQL row3 ({h2}): {u2.Failure}");

            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            NativeImageVerdict v2 = NativeImageComparison.Compare(snaps[h2], db.Image.Snapshot(), D);
            Assert.True(v2.Findings.Count == 0, $"P1-14kb ({h2}) findings: {string.Join("; ", v2.Findings)}");
        }

        // Phase 1 Step 3 (14KB -> NULL)
        using (var db = new WritableSqlFixture(snaps[h2]))
        {
            ActionOutcome u1 = ActionExecutor.Execute("UPDATE TLv SET M = NULL, B = NULL WHERE ID = 2", db, options: 128);
            Assert.True(u1.Succeeded, $"P1-null SQL ({h3}): {u1.Failure}");

            TableDefinition tbl = db.Table("TLv")!;
            TableEditContext ctx = db.EditContext("TLv", out string? ctxFail)!;
            Assert.Null(ctxFail);
            using TableCursor cur = db.OpenCursor(tbl, out string? curFail)!;
            Assert.Null(curFail);
            Assert.Equal(IndexRefusal.None, cur.SetIndex("PK_TLv"));
            Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 3))], out bool found3));
            Assert.True(found3);
            using var frame = new EditFrame(ctx, cur, db.Workspace);
            Assert.True(frame.Edit().Succeeded);
            NativeVariant nullVar = new() { Vt = (ushort)VarType.Null };
            Assert.True(frame.Assign(tbl.Columns[1], nullVar).Succeeded);
            Assert.True(frame.Assign(tbl.Columns[2], nullVar).Succeeded);
            UpdateOutcome upd = frame.Update();
            Assert.True(upd.Succeeded, $"P1-null DAO ({h3}): {upd}");

            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            NativeImageVerdict v3 = NativeImageComparison.Compare(snaps[h3], db.Image.Snapshot(), D);
            Assert.True(v3.Findings.Count == 0, $"P1-null ({h3}) findings: {string.Join("; ", v3.Findings)}");
        }

        // Phase 1 Step 4 (NULL -> 6KB)
        using (var db = new WritableSqlFixture(snaps[h3]))
        {
            ActionOutcome u1 = ActionExecutor.Execute("UPDATE TLv SET M = String(6144, 'R'), B = String(3072, 'R') WHERE ID = 2", db, options: 128);
            Assert.True(u1.Succeeded, $"P1-6kb SQL row2 ({h4}): {u1.Failure}");
            ActionOutcome u2 = ActionExecutor.Execute("UPDATE TLv SET M = String(6144, 'R'), B = String(3072, 'R') WHERE ID = 3", db, options: 128);
            Assert.True(u2.Succeeded, $"P1-6kb SQL row3 ({h4}): {u2.Failure}");

            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            NativeImageVerdict v4 = NativeImageComparison.Compare(snaps[h4], db.Image.Snapshot(), D);
            Assert.True(v4.Findings.Count == 0, $"P1-6kb ({h4}) findings: {string.Join("; ", v4.Findings)}");
        }
    }

    [Theory]
    [InlineData("hba0", "hba1", "hba2")]
    [InlineData("hbm0", "hbm1", "hbm2")]
    public void R_q111_allocator_phase2_bulk_delete_reinsert_matches_ace_structurally(string h0, string h1, string h2)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q111-ready-gate", "allocator-lval-replace-and-txn-rollback-pages-accdb-mdb");

        using (var db = new WritableSqlFixture(snaps[h0]))
        {
            ActionOutcome del = ActionExecutor.Execute("DELETE FROM TBulk WHERE ID <= 150", db, options: 128);
            Assert.True(del.Succeeded, $"P2-del150 ({h1}): {del.Failure}");
            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            NativeImageVerdict v1 = NativeImageComparison.Compare(snaps[h1], db.Image.Snapshot(), D);
            Assert.True(v1.Findings.Count == 0, $"P2-del150 ({h1}) findings: {string.Join("; ", v1.Findings)}");
        }

        using (var db = new WritableSqlFixture(snaps[h1]))
        {
            ActionOutcome i1 = ActionExecutor.Execute("INSERT INTO TBulk (ID, Pad1, Pad2) SELECT ID + 850, String(240, 'R'), String(240, 'S') FROM TBulk WHERE ID BETWEEN 151 AND 200", db, options: 128);
            Assert.True(i1.Succeeded, $"P2-reins50 ({h2}): {i1.Failure}");
            ActionOutcome i2 = ActionExecutor.Execute("INSERT INTO TBulk (ID, Pad1, Pad2) SELECT ID + 900, String(240, 'T'), String(240, 'U') FROM TBulk WHERE ID BETWEEN 151 AND 180", db, options: 128);
            Assert.True(i2.Succeeded, $"P2-reins30 ({h2}): {i2.Failure}");
            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            NativeImageVerdict v2 = NativeImageComparison.Compare(snaps[h2], db.Image.Snapshot(), D);
            Assert.True(v2.Findings.Count == 0, $"P2-reins80 ({h2}) findings: {string.Join("; ", v2.Findings)}");
        }
    }

    [Theory]
    [InlineData("hra0", "hra1", "hra2")]
    [InlineData("hrm0", "hrm1", "hrm2")]
    public void R_q111_allocator_phase3_begintrans_100rows_rollback_matches_ace_structurally(string h0, string h1, string h2)
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q111-ready-gate", "allocator-lval-replace-and-txn-rollback-pages-accdb-mdb");

        using var db = new WritableSqlFixture(snaps[h0]);
        Assert.Null(db.Workspace.BeginTrans());
        foreach (string sql in new[]
        {
            "INSERT INTO TRb (ID, Pad1, Pad2) SELECT ID + 1, Pad1, Pad2 FROM TRb",
            "INSERT INTO TRb (ID, Pad1, Pad2) SELECT ID + 2, Pad1, Pad2 FROM TRb",
            "INSERT INTO TRb (ID, Pad1, Pad2) SELECT ID + 4, Pad1, Pad2 FROM TRb",
            "INSERT INTO TRb (ID, Pad1, Pad2) SELECT ID + 8, Pad1, Pad2 FROM TRb",
            "INSERT INTO TRb (ID, Pad1, Pad2) SELECT ID + 16, Pad1, Pad2 FROM TRb",
            "INSERT INTO TRb (ID, Pad1, Pad2) SELECT ID + 32, Pad1, Pad2 FROM TRb",
            "INSERT INTO TRb (ID, Pad1, Pad2) SELECT ID + 64, Pad1, Pad2 FROM TRb WHERE ID <= 37",
        })
        {
            ActionOutcome r = ActionExecutor.Execute(sql, db, options: 128);
            Assert.True(r.Succeeded, $"P3 in-txn '{sql}' ({h1}): {r.Failure}");
        }

        NativeImageVerdict vInTxn = NativeImageComparison.Compare(snaps[h1], db.Image.Snapshot(), D);
        Assert.True(vInTxn.Findings.Count == 0, $"P3 in-txn ({h1}) findings: {string.Join("; ", vInTxn.Findings)}");

        ResolutionOutcome rbOutcome = db.Workspace.Rollback();
        Assert.True(rbOutcome.Succeeded, rbOutcome.ToString());
        (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
        Assert.Equal(MutationOpen.None, closeOpen);
        Assert.Null(closeDetail);

        NativeImageVerdict vAfter = NativeImageComparison.Compare(snaps[h2], db.Image.Snapshot(), D);
        Assert.True(vAfter.Findings.Count == 0, $"P3 after-rollback ({h2}) findings: {string.Join("; ", vAfter.Findings)}");
    }

    // -------------------------------------------------------------------------
    // Entry 101: Negative-boundary assertions for unrecorded neighbours
    // -------------------------------------------------------------------------

    [Fact]
    public unsafe void Wave201_unrecorded_neighbours_stay_refused_by_name()
    {
        DateTime ts = new(2026, 12, 26, 12, 40, 58, DateTimeKind.Utc);
        ulong dateBits = BitConverter.DoubleToUInt64Bits(ts.ToOADate());

        // 1. Exclusive Jet 4 MDB DAO TableDefs.Append refuses Currency without DefaultValue or with a draft index.
        byte[] freshMdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(ts));
        using (var db = new WritableSqlFixture(freshMdb, exclusive: true))
        {
            SchemaOutcome noDefaultCurrency = db.OpenSchemaWriter(out _)!.CreateTable(
                db.Workspace,
                new CreateTableRequest(
                    "TBadCurr",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("C1", NewFieldType.Currency),
                    ],
                    SchemaRoute.Dao),
                dateBits,
                dateBits);
            Assert.False(noDefaultCurrency.Succeeded);
            Assert.NotNull(noDefaultCurrency.Refused);
            Assert.Null(noDefaultCurrency.Refused.Value.Error);

            SchemaOutcome withDraftIndex = db.OpenSchemaWriter(out _)!.CreateTable(
                db.Workspace,
                new CreateTableRequest(
                    "TBadIdx",
                    [
                        new NewField("ID", NewFieldType.Long),
                        new NewField("T1", NewFieldType.Text, Size: 40),
                    ],
                    SchemaRoute.Dao,
                    Indexes: [new NewIndex("PK_TBadIdx", ["ID"], PrimaryKey: true, Unique: true, DisallowNull: true)]),
                dateBits,
                dateBits);
            Assert.False(withDraftIndex.Succeeded);
            Assert.NotNull(withDraftIndex.Refused);
            Assert.Null(withDraftIndex.Refused.Value.Error);
        }

        // 2. Shared ACCDB: ADO non-overflowing Memo->Text / indexed Text narrow, UNIQUE/DESC indexed Text narrow,
        //    2-col mixed-type DESC / UNIQUE / ADO, single-column YESNO, and ALTER TABLE non-PK Long FK stay refused.
        byte[] freshAccdb = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts));
        byte[] sharedSeed;
        using (var init = new WritableSqlFixture(freshAccdb, exclusive: true))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TNeg (ID LONG CONSTRAINT PK_TNeg PRIMARY KEY, MK MEMO, TK TEXT(200), TK_U TEXT(200), TK_D TEXT(200), D DOUBLE, C CURRENCY, YN YESNO)", init, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_TK ON TNeg (TK)", init, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TKU ON TNeg (TK_U)", init, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE INDEX IX_TKD ON TNeg (TK_D DESC)", init, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("INSERT INTO TNeg VALUES (1, 'short', 'short', 'u1', 'd1', 1.5, 2.5, True)", init, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE PUqN (ID LONG CONSTRAINT PK_PUqN PRIMARY KEY, Code LONG CONSTRAINT UQ_CodeN UNIQUE)", init, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute("CREATE TABLE CAltN (ID LONG CONSTRAINT PK_CAltN PRIMARY KEY, PCode LONG)", init, options: 128).Succeeded);
            (MutationOpen closeOpen, _) = init.Workspace.PublishCloseCommit(init.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            sharedSeed = init.Image.Snapshot();
        }

        using (var db = new WritableSqlFixture(sharedSeed, exclusive: false))
        {
            ActionOutcome adoNonOverflowMemo = ExecuteAdoDdl("ALTER TABLE TNeg ALTER COLUMN MK TEXT(255)", db);
            Assert.False(adoNonOverflowMemo.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, adoNonOverflowMemo.Failure?.Kind);

            ActionOutcome adoNonOverflowTk = ExecuteAdoDdl("ALTER TABLE TNeg ALTER COLUMN TK TEXT(100)", db);
            Assert.False(adoNonOverflowTk.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, adoNonOverflowTk.Failure?.Kind);

            ActionOutcome sqlUniqueTk = ActionExecutor.Execute("ALTER TABLE TNeg ALTER COLUMN TK_U TEXT(100)", db, options: 128);
            Assert.False(sqlUniqueTk.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, sqlUniqueTk.Failure?.Kind);

            ActionOutcome sqlDescTk = ActionExecutor.Execute("ALTER TABLE TNeg ALTER COLUMN TK_D TEXT(100)", db, options: 128);
            Assert.False(sqlDescTk.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, sqlDescTk.Failure?.Kind);

            ActionOutcome mixDesc = ActionExecutor.Execute("CREATE INDEX IX_TD_DESC ON TNeg (TK, D DESC)", db, options: 128);
            Assert.False(mixDesc.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, mixDesc.Failure?.Kind);

            // evidence/r-q128-ddl-targeted/unique-create-and-alter-* now records 1-3 col ascending UNIQUE over Long/Text/DateTime/Currency/Double/Guid;
            // UNIQUE involving YesNo/Boolean remains refused by name.
            ActionOutcome mixUniqueYn = ActionExecutor.Execute("CREATE UNIQUE INDEX UX_TYN ON TNeg (TK, YN)", db, options: 128);
            Assert.False(mixUniqueYn.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, mixUniqueYn.Failure?.Kind);

            ActionOutcome singleYn = ActionExecutor.Execute("CREATE INDEX IX_YN ON TNeg (YN)", db, options: 128);
            Assert.False(singleYn.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, singleYn.Failure?.Kind);

            ActionOutcome mixAdo = ExecuteAdoDdl("CREATE INDEX IX_TC_ADO ON TNeg (TK, C)", db);
            Assert.False(mixAdo.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, mixAdo.Failure?.Kind);

            // evidence/r-q128-ddl-targeted/fk-create-and-alter-* now records ALTER TABLE FK targeting non-PK UNIQUE;
            // unnamed ALTER TABLE ADD FOREIGN KEY stays refused by name.
            ActionOutcome altFkUnnamed = ActionExecutor.Execute("ALTER TABLE CAltN ADD FOREIGN KEY (PCode) REFERENCES PUqN(Code)", db, options: 128);
            Assert.False(altFkUnnamed.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, altFkUnnamed.Failure?.Kind);
        }

        // 3. Gate 4 LVAL & ActionExecutor negative boundaries:
        //    (a) empty BSTR '' into LONGBINARY stays refused by name (only non-empty BSTR is recorded in f242ae3412.a1);
        //    (b) allocating chain-freeing SQL UPDATE over interior free pages (hla2) refuses by name;
        //    (c) SQL UPDATE replacing sole single-row LVAL with NULL (emptying LVAL page without chain) refuses by name;
        //    (d) non-SQL DAO Edit/Update replacing sole single-row LVAL with 14KB chain (outside inStatement) refuses by name.
        Dictionary<string, byte[]> lvSnaps = ReadKeptSnapshots("r-q111-ready-gate", "allocator-lval-replace-and-txn-rollback-pages-accdb-mdb");
        using (var db = new WritableSqlFixture(lvSnaps["hla2"]))
        {
            ActionOutcome emptyBstrOle = ActionExecutor.Execute("UPDATE TLv SET B = '' WHERE ID = 2", db, options: 128);
            Assert.False(emptyBstrOle.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, emptyBstrOle.Failure?.Kind);

            ActionOutcome allocChainOverInterior = ActionExecutor.Execute("UPDATE TLv SET M = String(14336, 'Z') WHERE ID = 2", db, options: 128);
            Assert.False(allocChainOverInterior.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, allocChainOverInterior.Failure?.Kind);
            Assert.Contains("interior free page", allocChainOverInterior.Failure!.Message, StringComparison.Ordinal);
        }

        // Emptying single-row LVAL page 102/103 without chain replacement (SQL -> NULL) or via DAO Edit/Update stays refused.
        using (var db = new WritableSqlFixture(lvSnaps["hla1"]))
        {
            // First empty slot 0 (ID=2) via SQL UPDATE -> chain so only ID=3 remains on pages 102/103.
            Assert.True(ActionExecutor.Execute("UPDATE TLv SET M = String(14336, 'L'), B = String(7168, 'L') WHERE ID = 2", db, options: 128).Succeeded);

            // (c) SQL UPDATE setting ID=3 to NULL empties pages 102/103 without replacing by a chain -> refused by name.
            ActionOutcome nullEmpty = ActionExecutor.Execute("UPDATE TLv SET M = NULL, B = NULL WHERE ID = 3", db, options: 128);
            Assert.False(nullEmpty.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, nullEmpty.Failure?.Kind);
            Assert.Contains("empties LVAL page", nullEmpty.Failure!.Message, StringComparison.Ordinal);

            // (d) Non-SQL DAO Edit/Update setting ID=3 to 14KB chain empties pages 102/103 outside inStatement -> refused by name.
            TableDefinition tlv = db.Table("TLv")!;
            TableEditContext ctx = db.EditContext("TLv", out string? ctxFail)!;
            Assert.Null(ctxFail);
            using (ctx.Semantics)
            using (TableCursor cur = db.OpenCursor(tlv, out string? curFail)!)
            using (var frame = new EditFrame(ctx, cur, db.Workspace))
            {
                Assert.Null(curFail);
                Assert.Equal(IndexRefusal.None, cur.SetIndex("PK_TLv"));
                Assert.Equal(IndexRefusal.None, cur.Seek(SeekOperator.Equal, [new SeekKey(new KeyValue(KeyValueKind.Integer, Integer: 3))], out bool found));
                Assert.True(found);
                Assert.True(frame.Edit().Succeeded);
                using OwnedVariant mv = OwnedVariant.FromText(new string('Q', 14336));
                Assert.True(frame.Assign(tlv.Columns[1], *mv.Pointer).Succeeded);
                UpdateOutcome daoEmpty = frame.Update();
                Assert.False(daoEmpty.Succeeded);
                Assert.Equal(MutationOpen.Publication, daoEmpty.Open);
                Assert.Contains("empties LVAL page", daoEmpty.Detail, StringComparison.Ordinal);
                Assert.True(frame.CancelUpdate().Succeeded);
            }
        }
    }

}
