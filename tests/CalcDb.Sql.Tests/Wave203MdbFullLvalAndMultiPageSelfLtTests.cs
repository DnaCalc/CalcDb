using System.Buffers.Binary;
using System.Text.Json;

using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;
using System.Globalization;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 203 Track 1 (R-CRASH-1 / R-FMT-2 / R-TXN-1 / R-SORT-3 / R-SQL-1):
/// <list type="bullet">
/// <item><b>Deliverable 1</b> (<c>evidence/r-q112-ready-gate/mdb-lv-replace-full-page-committed-mdb</c>,
/// <c>r-q112-mdb-lv-replace.a1.json</c>): Jet 4 MDB non-emptying <c>NativeTypes.Memo</c> single-row LVAL deletion from
/// a full (<c>!inFreeMap</c>) LVAL page returning the page to LV <c>FreeMap</c> when <c>remainingFree &gt;= 264</c>,
/// replaying implicit autocommit, explicit <c>BeginTrans</c>+<c>CommitTrans</c>, and explicit
/// <c>BeginTrans</c>+<c>Rollback</c>, plus strict refusals for unrecorded neighbours (<c>NativeTypes.Ole</c>, emptying
/// full LVAL page, <c>remainingFree &lt; 264</c>, and <c>clearedInSameOp</c>).</item>
/// <item><b>Deliverable 2</b> (<c>evidence/r-q112-ready-gate/len-series-sharp-s-owned-map-and-order-accdb</c>,
/// <c>r-q112-len-series-sharp-s-v2.a1.json</c>;
/// <c>evidence/r-q111-ready-gate/sort-multipage-len-series-and-memo-alter-keep-pages-accdb-mdb</c>;
/// <c>evidence/r-q2-fmt-sort/collide-bracket-sharp-s-accdb</c>): multi-page (&lt;= 3 pages, &lt;= 24 rows/side)
/// Snapshot self-<c>INNER JOIN</c> <c>ON A.K &lt; B.K WHERE A.&lt;pk&gt; + 1 = B.&lt;pk&gt;</c> emitting ascending
/// physical <c>OwnedMap</c> scan order (even when <c>OwnedMap</c> order diverges from PK order), plus strict
/// <c>NotModelled.RowOrder</c> refusals for unrecorded neighbours.</item>
/// </list>
/// </summary>
public sealed class Wave203MdbFullLvalAndMultiPageSelfLtTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string EmptyMdbSha = "99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4";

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

    private static (int, int)[] ReadIntPairs(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor cur = Open(plan, db, kind);
        var pairs = new List<(int, int)>();
        while (!cur.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? f0), f0?.ToString());
            Assert.True(cur.Read(1, out NativeVariant v1, out SqlFailure? f1), f1?.ToString());
            pairs.Add(((int)v0.Int64, (int)v1.Int64));
            if (cur.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
        }
        return [.. pairs];
    }

    private static int[] ReadInts(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor cur = Open(plan, db, kind);
        var rows = new List<int>();
        while (!cur.Eof)
        {
            Assert.True(cur.Read(0, out NativeVariant v0, out SqlFailure? f0), f0?.ToString());
            rows.Add((int)v0.Int64);
            if (cur.MoveNext() != MoveOutcome.Moved)
            {
                break;
            }
        }
        return [.. rows];
    }

    private static void AssertRowOrderRefused(ISqlDatabase db, string sql, ResultKind kind)
    {
        using BoundSelect plan = Prepare(db, sql);
        using SelectCursor cur = Open(plan, db, kind);
        Assert.False(cur.Read(0, out _, out SqlFailure? readFail), $"Expected NotModelled.RowOrder for ({kind}): {sql}");
        Assert.Equal("NotModelled.RowOrder", readFail?.NotModelled);
    }

    private static void AssertPageBytesEqual(byte[] expectedImage, byte[] actualImage, int page, int ignoreStart = -1, int ignoreLength = 0)
    {
        int pageOffset = page * D.PageSize;
        ReadOnlySpan<byte> exp = expectedImage.AsSpan(pageOffset, D.PageSize);
        ReadOnlySpan<byte> act = actualImage.AsSpan(pageOffset, D.PageSize);
        for (int i = 0; i < D.PageSize; i++)
        {
            if (ignoreStart >= 0 && i >= ignoreStart && i < ignoreStart + ignoreLength)
            {
                continue;
            }
            if (exp[i] != act[i])
            {
                Assert.Fail($"Page {page} offset {i}: expected 0x{exp[i]:X2}, actual 0x{act[i]:X2}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 1: Jet 4 MDB full-LVAL-page (!inFreeMap) Memo removal & FreeMap return
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q112_mdb_lv_replace_implicit_commit_and_rollback_match_ace_bytes()
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q112-ready-gate", "mdb-lv-replace-full-page-committed-mdb");
        byte[] beforeOpen = snaps["h0"];
        byte[] afterExecBeforeClose = snaps["h1"];
        byte[] afterClose = snaps["h2"];
        byte[] commitInTxn = snaps["h3"];
        byte[] commitAfterClose = snaps["h4"];
        byte[] rollbackInTxn = snaps["h5"];
        byte[] rollbackAfterClose = snaps["h6"];

        const string sql = "UPDATE T SET M = String(40000, 'L') WHERE ID = 1";

        // 1. Implicit autocommit: after-exec-before-close (h1) and after-close (h2).
        using (var db = new WritableSqlFixture(beforeOpen))
        {
            ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
            Assert.True(res.Succeeded, res.Failure?.ToString());

            byte[] beforeCloseActual = db.Image.Snapshot();
            NativeImageVerdict vBeforeClose = NativeImageComparison.Compare(afterExecBeforeClose, beforeCloseActual, D);
            Assert.True(vBeforeClose.Findings.Count == 0, $"h1 findings: {string.Join("; ", vBeforeClose.Findings)}");

            // Exact page/slot/FreeMap/OwnedMap/TableDef assertions matching r-q112-mdb-lv-replace.a1.json:
            // - Page 23: free 74 -> 1074 (0x0432), slot 0 = 0xD000, slots 1..3 = [0x0C18, 0x0830, 0x0448].
            ReadOnlySpan<byte> p23 = beforeCloseActual.AsSpan(23 * D.PageSize, D.PageSize);
            Assert.Equal((ushort)1074, BinaryPrimitives.ReadUInt16LittleEndian(p23[2..4]));
            Assert.Equal((ushort)0xD000, BinaryPrimitives.ReadUInt16LittleEndian(p23[14..16]));
            Assert.Equal((ushort)0x0C18, BinaryPrimitives.ReadUInt16LittleEndian(p23[16..18]));
            Assert.Equal((ushort)0x0830, BinaryPrimitives.ReadUInt16LittleEndian(p23[18..20]));
            Assert.Equal((ushort)0x0448, BinaryPrimitives.ReadUInt16LittleEndian(p23[20..22]));
            // - Page 20: LV FreeMap offset 3758 = 0x80 (page 23 returned), LV OwnedMap offset 3831..3833 = FF FF 1F (pages 49..68 added).
            ReadOnlySpan<byte> p20 = beforeCloseActual.AsSpan(20 * D.PageSize, D.PageSize);
            Assert.Equal((byte)0x80, p20[3758]);
            Assert.Equal((byte)0xFF, p20[3831]);
            Assert.Equal((byte)0xFF, p20[3832]);
            Assert.Equal((byte)0x1F, p20[3833]);
            // - Page 19 (TableDef) untouched.
            AssertPageBytesEqual(beforeOpen, beforeCloseActual, 19);

            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            byte[] afterCloseActual = db.Image.Snapshot();
            NativeImageVerdict vAfterClose = NativeImageComparison.Compare(afterClose, afterCloseActual, D);
            Assert.True(vAfterClose.Findings.Count == 0, $"h2 findings: {string.Join("; ", vAfterClose.Findings)}");
            Assert.Equal(afterClose.Length, afterCloseActual.Length);

            // Verify byte-for-byte equality on Page 1, TableDef (19), Maps (20), LVAL (23), Data (24 minus 4B LVAL cookie),
            // chain head (49 minus matching 4B LVAL cookie at offset 8..11), and chain tail pages (50..68).
            AssertPageBytesEqual(afterClose, afterCloseActual, 1);
            AssertPageBytesEqual(afterClose, afterCloseActual, 19);
            AssertPageBytesEqual(afterClose, afterCloseActual, 20);
            AssertPageBytesEqual(afterClose, afterCloseActual, 23);
            AssertPageBytesEqual(afterClose, afterCloseActual, 24, ignoreStart: 4083, ignoreLength: 4);
            AssertPageBytesEqual(afterClose, afterCloseActual, 49, ignoreStart: 8, ignoreLength: 4);
            Assert.True(
                afterCloseActual.AsSpan(24 * D.PageSize + 4083, 4).SequenceEqual(afterCloseActual.AsSpan(49 * D.PageSize + 8, 4)),
                "Data-row LVAL cookie (page 24 offset 4083..4086) must match chain-head cookie (page 49 offset 8..11).");
            for (int p = 50; p <= 68; p++)
            {
                AssertPageBytesEqual(afterClose, afterCloseActual, p);
            }
        }

        // 2. Explicit BeginTrans + CommitTrans: commit-in-txn (h3) and commit-after-close (h4).
        using (var db = new WritableSqlFixture(beforeOpen))
        {
            Assert.Null(db.Workspace.BeginTrans());
            ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
            Assert.True(res.Succeeded, res.Failure?.ToString());

            // In-txn on-disk image must remain byte-identical to commit-in-txn (0 bytes changed on disk).
            Assert.Equal(commitInTxn, db.Image.Snapshot());

            ResolutionOutcome commit = db.Workspace.CommitTrans();
            Assert.True(commit.Succeeded, commit.ToString());
            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            byte[] commitAfterActual = db.Image.Snapshot();
            NativeImageVerdict vCommit = NativeImageComparison.Compare(commitAfterClose, commitAfterActual, D);
            Assert.True(vCommit.Findings.Count == 0, $"h4 findings: {string.Join("; ", vCommit.Findings)}");
            Assert.Equal(commitAfterClose.Length, commitAfterActual.Length);
            AssertPageBytesEqual(commitAfterClose, commitAfterActual, 1);
            AssertPageBytesEqual(commitAfterClose, commitAfterActual, 19);
            AssertPageBytesEqual(commitAfterClose, commitAfterActual, 20);
            AssertPageBytesEqual(commitAfterClose, commitAfterActual, 23);
            AssertPageBytesEqual(commitAfterClose, commitAfterActual, 24, ignoreStart: 4083, ignoreLength: 4);
            AssertPageBytesEqual(commitAfterClose, commitAfterActual, 49, ignoreStart: 8, ignoreLength: 4);
            Assert.True(
                commitAfterActual.AsSpan(24 * D.PageSize + 4083, 4).SequenceEqual(commitAfterActual.AsSpan(49 * D.PageSize + 8, 4)),
                "Data-row LVAL cookie (page 24 offset 4083..4086) must match chain-head cookie (page 49 offset 8..11).");
            for (int p = 50; p <= 68; p++)
            {
                AssertPageBytesEqual(commitAfterClose, commitAfterActual, p);
            }
        }

        // 3. Explicit BeginTrans + Rollback: rollback-in-txn (h5) and rollback-after-close (h6).
        using (var db = new WritableSqlFixture(beforeOpen))
        {
            Assert.Null(db.Workspace.BeginTrans());
            ActionOutcome res = ActionExecutor.Execute(sql, db, options: 128);
            Assert.True(res.Succeeded, res.Failure?.ToString());

            Assert.Equal(rollbackInTxn, db.Image.Snapshot());

            ResolutionOutcome rb = db.Workspace.Rollback();
            Assert.True(rb.Succeeded, rb.ToString());
            (MutationOpen closeOpen, string? closeDetail) = db.Workspace.PublishCloseCommit(db.Cache);
            Assert.Equal(MutationOpen.None, closeOpen);
            Assert.Null(closeDetail);

            byte[] rollbackActual = db.Image.Snapshot();
            NativeImageVerdict vRb = NativeImageComparison.Compare(rollbackAfterClose, rollbackActual, D);
            Assert.True(vRb.Findings.Count == 0, $"h6 findings: {string.Join("; ", vRb.Findings)}");
            Assert.Equal(beforeOpen.Length, rollbackActual.Length);
            for (int p = 1; p < beforeOpen.Length / D.PageSize; p++)
            {
                AssertPageBytesEqual(beforeOpen, rollbackActual, p);
            }
        }
    }

    [Fact]
    public unsafe void Jet4_mdb_full_lval_unrecorded_neighbours_stay_refused_by_name()
    {
        byte[] emptyMdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyMdbSha);

        // 1. Jet 4 MDB NativeTypes.Ole (LONGBINARY) !inFreeMap removal stays refused by name.
        using (var db = new WritableSqlFixture(emptyMdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TOle (ID LONG CONSTRAINT PK_TOle PRIMARY KEY, B LONGBINARY)", db, options: 128).Succeeded);
            TableDefinition tbl = db.Table("TOle")!;
            TableEditContext ctx = db.EditContext("TOle", out string? ctxFail)!;
            Assert.Null(ctxFail);
            using TableCursor cur = db.OpenCursor(tbl, out string? curFail)!;
            Assert.Null(curFail);
            // Four 1000-byte OLE single-row slots fill one Jet 4 LVAL page to 74B free (leaves LV FreeMap).
            for (int id = 1; id <= 4; id++)
            {
                using var frame = new EditFrame(ctx, cur, db.Workspace);
                Assert.True(frame.AddNew().Succeeded);
                NativeVariant idVar = new() { Vt = (ushort)VarType.I4, Int64 = id };
                Assert.True(frame.Assign(tbl.Columns[0], idVar).Succeeded);
                nint psa = SafeArrays.Create(VarType.UI1, (Lower: 0, Count: 1000));
                new Span<byte>((void*)SafeArrays.ElementPointer(psa, 0), 1000).Fill((byte)('A' + id));
                using OwnedVariant bv = OwnedVariant.TakeArray(psa, VarType.UI1);
                Assert.True(frame.Assign(tbl.Columns[1], *bv.Pointer).Succeeded);
                Assert.True(frame.Update().Succeeded);
            }
            // Confirm page left LV FreeMap.
            IReadOnlyList<uint> oleFree = UsageMaps.Pages(new PageSource(db.Cache), D, tbl.LongValueMaps[0].FreeMap, db.Image.PageCount, out _)!;
            Assert.Empty(oleFree);

            ActionOutcome res = ActionExecutor.Execute("UPDATE TOle SET B = NULL WHERE ID = 1", db, options: 128);
            Assert.False(res.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, res.Failure?.Kind);
            Assert.Contains("not in the long-value free map", res.Failure!.Message, StringComparison.Ordinal);
        }

        // 2. Jet 4 MDB emptying a full (!inFreeMap) Memo LVAL page stays refused by name.
        using (var db = new WritableSqlFixture(emptyMdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TEmpty (ID LONG CONSTRAINT PK_TEmpty PRIMARY KEY, M MEMO)", db, options: 128).Succeeded);
            // 1900 CJK chars = 3800 B (<= SingleRowPayloadMax 3816 B) -> SingleRow LVAL as sole live slot on its LVAL page.
            string sole = new('\u4E00', 1900);
            Assert.True(ActionExecutor.Execute($"INSERT INTO TEmpty VALUES (1, '{sole}')", db, options: 128).Succeeded);
            TableDefinition tbl = db.Table("TEmpty")!;
            IReadOnlyList<uint> freePages = UsageMaps.Pages(new PageSource(db.Cache), D, tbl.LongValueMaps[0].FreeMap, db.Image.PageCount, out _)!;
            Assert.Single(freePages);
            uint lvalPage = freePages[0];
            // Clear lvalPage from LV FreeMap (simulating a full !inFreeMap page with one remaining live slot)
            // and reopen a fresh fixture over those bytes so the cache reflects !inFreeMap.
            byte[] img = db.Image.Snapshot();
            RowLocator freeRef = tbl.LongValueMaps[0].FreeMap;
            Span<byte> mapPage = img.AsSpan((int)freeRef.Page * D.PageSize, D.PageSize);
            var mapSlot = DataPages.CheckedSlot(mapPage, freeRef.Row, D, out string? mapFail)!.Value;
            Assert.Null(mapFail);
            Assert.Equal((byte)0x00, mapPage[mapSlot.Start]); // inline map
            uint firstPage = BinaryPrimitives.ReadUInt32LittleEndian(mapPage.Slice(mapSlot.Start + 1, 4));
            int bitIndex = checked((int)(lvalPage - firstPage));
            mapPage[mapSlot.Start + 5 + (bitIndex >> 3)] &= (byte)~(1 << (bitIndex & 7));

            using var dbFullEmpty = new WritableSqlFixture(img);
            TableDefinition tbl2 = dbFullEmpty.Table("TEmpty")!;
            Assert.Empty(UsageMaps.Pages(new PageSource(dbFullEmpty.Cache), D, tbl2.LongValueMaps[0].FreeMap, dbFullEmpty.Image.PageCount, out _)!);

            ActionOutcome delRes = ActionExecutor.Execute("DELETE FROM TEmpty WHERE ID = 1", dbFullEmpty, options: 128);
            Assert.False(delRes.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, delRes.Failure?.Kind);
            Assert.Contains("not in the long-value free map", delRes.Failure!.Message, StringComparison.Ordinal);

            ActionOutcome updRes = ActionExecutor.Execute("UPDATE TEmpty SET M = String(40000, 'L') WHERE ID = 1", dbFullEmpty, options: 128);
            Assert.False(updRes.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, updRes.Failure?.Kind);
            Assert.Contains("empties", updRes.Failure!.Message, StringComparison.Ordinal);
        }

        // 2b. Gate 4 Findings 1 & 2 on r-q112-mdb-lv-replace before-open (page 23 full !inFreeMap):
        //     - DELETE, non-chain UPDATE (NULL, inline, single-to-single), and non-top slot UPDATE (ID = 2, slot 1) stay refused.
        {
            Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q112-ready-gate", "mdb-lv-replace-full-page-committed-mdb");
            byte[] beforeOpen = snaps["h0"];
            foreach (string unrecordedSql in new[]
            {
                "DELETE FROM T WHERE ID = 1",
                "UPDATE T SET M = NULL WHERE ID = 1",
                "UPDATE T SET M = 'short inline' WHERE ID = 1",
                "UPDATE T SET M = String(500, 's') WHERE ID = 1",
            })
            {
                using var db = new WritableSqlFixture(beforeOpen);
                ActionOutcome r = ActionExecutor.Execute(unrecordedSql, db, options: 128);
                Assert.False(r.Succeeded, $"Expected refusal for: {unrecordedSql}");
                Assert.Equal(SqlFailureKind.NotModelled, r.Failure?.Kind);
                Assert.Contains("not in the long-value free map", r.Failure!.Message, StringComparison.Ordinal);
            }

            // Non-top slot (ID = 2 -> slot 1 on full page 23, target.End != 4096) stays refused by name.
            using (var dbNonTop = new WritableSqlFixture(beforeOpen))
            {
                ActionOutcome r = ActionExecutor.Execute("UPDATE T SET M = String(40000, 'L') WHERE ID = 2", dbNonTop, options: 128);
                Assert.False(r.Succeeded);
                Assert.Equal(SqlFailureKind.NotModelled, r.Failure?.Kind);
                Assert.Contains("not the top row", r.Failure!.Message, StringComparison.Ordinal);
            }
        }

        // 3. Jet 4 MDB !inFreeMap Memo removal leaving remainingFree < 264 (both <= 228 and 229..263) stays refused by name.
        foreach (int smallChars in new[] { 40, 80 }) // CJK '\u4E00' is uncompressed 2B/char: 80B -> ~156B free (<= 228); 160B -> ~236B free (229..263)
        {
            using var db = new WritableSqlFixture(emptyMdb);
            Assert.True(ActionExecutor.Execute("CREATE TABLE TSmall (ID LONG CONSTRAINT PK_TSmall PRIMARY KEY, M MEMO)", db, options: 128).Succeeded);
            // Insert one small SingleRow Memo (> 64 B so not inline) plus two SingleRow fillers (<= 3816 B each)
            // so all three share one LVAL page that drops out of LV FreeMap with ~76 B free, and deleting row 1 leaves < 264 B free.
            string s1 = new('\u4E00', smallChars); // 80 B or 160 B
            string s2 = new('\u4E00', 1000);       // 2000 B
            int fill2Chars = (4000 - smallChars * 2 - 2000) / 2;
            string s3 = new('\u4E00', fill2Chars); // 1920 B or 1840 B (all <= 3816 B SingleRowPayloadMax)
            Assert.True(ActionExecutor.Execute($"INSERT INTO TSmall VALUES (1, '{s1}')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO TSmall VALUES (2, '{s2}')", db, options: 128).Succeeded);
            Assert.True(ActionExecutor.Execute($"INSERT INTO TSmall VALUES (3, '{s3}')", db, options: 128).Succeeded);

            TableDefinition tbl = db.Table("TSmall")!;
            IReadOnlyList<uint> ownedPages = UsageMaps.Pages(new PageSource(db.Cache), D, tbl.LongValueMaps[0].OwnedMap, db.Image.PageCount, out _)!;
            Assert.Single(ownedPages);
            IReadOnlyList<uint> freePages = UsageMaps.Pages(new PageSource(db.Cache), D, tbl.LongValueMaps[0].FreeMap, db.Image.PageCount, out _)!;
            Assert.Empty(freePages);

            ActionOutcome res = ActionExecutor.Execute("UPDATE TSmall SET M = String(40000, 'L') WHERE ID = 1", db, options: 128);
            Assert.False(res.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, res.Failure?.Kind);
            Assert.Contains("fewer than 264 free bytes", res.Failure!.Message, StringComparison.Ordinal);
        }

        // 4. Jet 4 MDB clearedInSameOp on !inFreeMap stays refused by name:
        //    page starts IN FreeMap (~1074B free), UPDATE writes a ~980B single-row Memo onto that same page
        //    (clearing it from FreeMap in the same op) while removing row 1's old single-row slot on that same page.
        using (var db = new WritableSqlFixture(emptyMdb))
        {
            Assert.True(ActionExecutor.Execute("CREATE TABLE TClear (ID LONG CONSTRAINT PK_TClear PRIMARY KEY, M MEMO)", db, options: 128).Succeeded);
            string slot1000 = new('\u4E00', 500); // 1000 B uncompressed UTF-16LE
            for (int id = 1; id <= 3; id++)
            {
                Assert.True(ActionExecutor.Execute($"INSERT INTO TClear VALUES ({id}, '{slot1000}')", db, options: 128).Succeeded);
            }
            TableDefinition tbl = db.Table("TClear")!;
            IReadOnlyList<uint> freeBefore = UsageMaps.Pages(new PageSource(db.Cache), D, tbl.LongValueMaps[0].FreeMap, db.Image.PageCount, out _)!;
            Assert.Single(freeBefore);

            string replacement = new('\u4E00', 490); // 980 B -> fits on the same page, dropping remaining free <= 228 (clearedInSameOp)
            ActionOutcome res = ActionExecutor.Execute($"UPDATE TClear SET M = '{replacement}' WHERE ID = 1", db, options: 128);
            Assert.False(res.Succeeded);
            Assert.Equal(SqlFailureKind.NotModelled, res.Failure?.Kind);
            Assert.Contains("not in the long-value free map", res.Failure!.Message, StringComparison.Ordinal);
        }
    }

    // -------------------------------------------------------------------------
    // Deliverable 2: Multi-page Snapshot self-INNER JOIN ON A.K < B.K WHERE A.ID + 1 = B.ID
    // -------------------------------------------------------------------------

    [Fact]
    public void R_q112_len_series_sharp_s_both_owned_map_layouts_match_ace_order_verbatim()
    {
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q112-ready-gate", "len-series-sharp-s-owned-map-and-order-accdb");
        const string ltSql = "SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K < B.K WHERE A.ID + 1 = B.ID";
        const string scanSql = "SELECT ID FROM LD";

        // 1. full-after-close (hf1): non-monotonic OwnedMap = {65, 66, 71} -> [52..72, 73..83, 11..51], (51, 52) LAST.
        using (var dbFull = new WritableSqlFixture(snaps["hf1"]))
        {
            TableDefinition ld = dbFull.Table("LD")!;
            IReadOnlyList<uint> owned = UsageMaps.Pages(new PageSource(dbFull.Cache), D, ld.OwnedMap, dbFull.Image.PageCount, out _)!;
            Assert.Equal([65u, 66u, 71u], owned);

            int[] expectedFullScan =
            [
                52, 53, 61, 62, 63, 71, 72, 73, 81, 82, 83,
                11, 12, 13, 21, 22, 23, 31, 32, 33, 41, 42, 43, 51,
            ];
            Assert.Equal(expectedFullScan, ReadInts(dbFull, scanSql, ResultKind.Snapshot));

            // Verbatim match to r-q112-len-series-sharp-s-v2.a1.json seq 511 (fh1_lt) and seq 526 (fh2_lt).
            (int, int)[] expectedFullLt =
            [
                (52, 53), (61, 62), (62, 63), (71, 72), (72, 73), (81, 82), (82, 83),
                (11, 12), (12, 13), (21, 22), (22, 23), (31, 32), (32, 33), (41, 42), (42, 43), (51, 52),
            ];
            Assert.Equal(expectedFullLt, ReadIntPairs(dbFull, ltSql, ResultKind.Snapshot));
        }

        // 2. lcld-after-close (hl1): monotonic OwnedMap = {57, 60, 61} -> [11..51, 52..72, 73..83].
        using (var dbLcld = new WritableSqlFixture(snaps["hl1"]))
        {
            TableDefinition ld = dbLcld.Table("LD")!;
            IReadOnlyList<uint> owned = UsageMaps.Pages(new PageSource(dbLcld.Cache), D, ld.OwnedMap, dbLcld.Image.PageCount, out _)!;
            Assert.Equal([57u, 60u, 61u], owned);

            int[] expectedLcldScan =
            [
                11, 12, 13, 21, 22, 23, 31, 32, 33, 41, 42, 43, 51,
                52, 53, 61, 62, 63, 71, 72, 73, 81, 82, 83,
            ];
            Assert.Equal(expectedLcldScan, ReadInts(dbLcld, scanSql, ResultKind.Snapshot));

            // Verbatim match to r-q112-len-series-sharp-s-v2.a1.json seq 800 (lh1_lt) and seq 815 (lh2_lt).
            (int, int)[] expectedLcldLt =
            [
                (11, 12), (12, 13), (21, 22), (22, 23), (31, 32), (32, 33), (41, 42), (42, 43),
                (51, 52), (52, 53), (61, 62), (62, 63), (71, 72), (72, 73), (81, 82), (82, 83),
            ];
            Assert.Equal(expectedLcldLt, ReadIntPairs(dbLcld, ltSql, ResultKind.Snapshot));
        }
    }

    [Fact]
    public void R_q2_collide_bracket_sharp_s_3page_L_and_L0_match_ace_verbatim()
    {
        string recPath = Path.Combine(
            SqlFixture.Root(),
            "evidence",
            "r-q2-fmt-sort",
            "collide-bracket-sharp-s-accdb",
            "r-q2-fmt-sort.collide-bracket-sharp-s-accdb.8db2821ae3.a1.json");
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recPath);
        Assert.NotNull(rec.Capture);

        IReadOnlyList<InvokeEvent> invokes = [.. rec.Capture!.Events.OfType<InvokeEvent>()];
        var rows = new List<(int Id, string K)>();
        for (int i = 0; i + 3 < invokes.Count; i++)
        {
            if (invokes[i].Member == "AddNew"
                && invokes[i + 1].Member == "Value"
                && invokes[i + 2].Member == "Value"
                && invokes[i + 3].Member == "Update"
                && invokes[i + 1].Args.Count == 1
                && invokes[i + 2].Args.Count == 1
                && invokes[i + 1].Args[0].Integer is string idText
                && invokes[i + 2].Args[0].Text is string kText)
            {
                rows.Add((int.Parse(idText, CultureInfo.InvariantCulture), kText));
            }
        }
        Assert.Equal(18, rows.Count);

        byte[] accdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using var db = new WritableSqlFixture(accdb);
        Assert.True(ActionExecutor.Execute("CREATE TABLE L (ID LONG CONSTRAINT PK_L PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE INDEX IX_K ON L (K)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE L0 (ID LONG CONSTRAINT PK_L0 PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
        foreach ((int id, string k) in rows)
        {
            string lit = k.Replace("'", "''", StringComparison.Ordinal);
            Assert.True(ActionExecutor.Execute($"INSERT INTO L (ID, K) VALUES ({id}, '{lit}')", db, options: 128).Succeeded);
        }
        Assert.True(ActionExecutor.Execute("INSERT INTO L0 (ID, K) SELECT ID, K FROM L", db, options: 128).Succeeded);

        // Verify both L and L0 span 3 data pages.
        Assert.Equal(3, UsageMaps.Pages(new PageSource(db.Cache), D, db.Table("L")!.OwnedMap, db.Image.PageCount, out _)!.Count);
        Assert.Equal(3, UsageMaps.Pages(new PageSource(db.Cache), D, db.Table("L0")!.OwnedMap, db.Image.PageCount, out _)!.Count);

        (int, int)[] expected = [(1, 2), (3, 4), (5, 6), (7, 8), (9, 10), (11, 12), (13, 14), (15, 16), (17, 18)];
        foreach (string tableName in new[] { "L", "L0" })
        {
            string sql = $"SELECT A.ID, B.ID FROM {tableName} AS A INNER JOIN {tableName} AS B ON A.K < B.K WHERE A.ID + 1 = B.ID";
            Assert.Equal(expected, ReadIntPairs(db, sql, ResultKind.Snapshot));
        }
    }

    [Fact]
    public void Multi_page_self_text_lt_unrecorded_neighbours_stay_not_modelled_row_order()
    {
        // Book v1.3 RC-66 (SemanticContract): previously refused non-equi self-join neighbours execute deterministically
        // with exact row-multiset completeness.
        Dictionary<string, byte[]> snaps = ReadKeptSnapshots("r-q112-ready-gate", "len-series-sharp-s-owned-map-and-order-accdb");
        using (var dbFull = new WritableSqlFixture(snaps["hf1"]))
        {
            const string ltSql = "SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K < B.K WHERE A.ID + 1 = B.ID";
            (int, int)[] expectedSnap = ReadIntPairs(dbFull, ltSql, ResultKind.Snapshot).Order().ToArray();
            Assert.NotEmpty(expectedSnap);
            // 1. Non-Snapshot cursors (Dynaset, ForwardOnly) return the exact same multiset as Snapshot.
            Assert.Equal(expectedSnap, ReadIntPairs(dbFull, ltSql, ResultKind.Dynaset).Order().ToArray());
            Assert.Equal(expectedSnap, ReadIntPairs(dbFull, ltSql, ResultKind.ForwardOnly).Order().ToArray());
            // 2. Non-(A.ID + 1 = B.ID) WHERE predicates succeed cleanly with non-empty results.
            Assert.NotEmpty(ReadIntPairs(dbFull, "SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K < B.K WHERE A.ID < B.ID", ResultKind.Snapshot));
            Assert.NotEmpty(ReadIntPairs(dbFull, "SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K < B.K WHERE A.ID + 2 = B.ID", ResultKind.Snapshot));
            Assert.NotEmpty(ReadIntPairs(dbFull, "SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K < B.K", ResultKind.Snapshot));
            // 3. Non-'<' operators (<=, <>) succeed cleanly.
            Assert.True(ReadIntPairs(dbFull, "SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K <= B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot).Length >= expectedSnap.Length);
            Assert.True(ReadIntPairs(dbFull, "SELECT A.ID, B.ID FROM LD AS A INNER JOIN LD AS B ON A.K <> B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot).Length >= expectedSnap.Length);
        }

        byte[] accdb = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        using var db = new WritableSqlFixture(accdb);
        (int, int)[] expectedFour = [(1, 2), (2, 3), (3, 4), (4, 5)];
        // 3b. Non-'<' operators (>, >=) on descending-K table succeed with exact 4 pairs.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TDesc (ID LONG CONSTRAINT PK_TD PRIMARY KEY, K TEXT(50))", db, options: 128).Succeeded);
        for (int i = 1; i <= 5; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TDesc VALUES ({i}, '{(char)('e' - i + 1)}')", db, options: 128).Succeeded);
        }
        Assert.Equal(expectedFour, ReadIntPairs(db, "SELECT A.ID, B.ID FROM TDesc AS A INNER JOIN TDesc AS B ON A.K > B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot).Order().ToArray());
        Assert.Equal(expectedFour, ReadIntPairs(db, "SELECT A.ID, B.ID FROM TDesc AS A INNER JOIN TDesc AS B ON A.K >= B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot).Order().ToArray());
        // 4. Non-Text '<' (LONG < LONG) succeeds with exact 4 pairs.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TNum (ID LONG CONSTRAINT PK_TN PRIMARY KEY, N LONG)", db, options: 128).Succeeded);
        for (int i = 1; i <= 5; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TNum VALUES ({i}, {i * 10})", db, options: 128).Succeeded);
        }
        Assert.Equal(expectedFour, ReadIntPairs(db, "SELECT A.ID, B.ID FROM TNum AS A INNER JOIN TNum AS B ON A.N < B.N WHERE A.ID + 1 = B.ID", ResultKind.Snapshot).Order().ToArray());

        // 5. Composite PK and non-Long PK (SHORT PK) succeed with exact 4 pairs.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TComp (ID LONG, G LONG, K TEXT(50), CONSTRAINT PK_TC PRIMARY KEY (ID, G))", db, options: 128).Succeeded);
        for (int i = 1; i <= 5; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TComp VALUES ({i}, 1, '{(char)('a' + i - 1)}')", db, options: 128).Succeeded);
        }
        Assert.Equal(expectedFour, ReadIntPairs(db, "SELECT A.ID, B.ID FROM TComp AS A INNER JOIN TComp AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot).Order().ToArray());

        Assert.True(ActionExecutor.Execute("CREATE TABLE TShortPk (ID SHORT CONSTRAINT PK_TSP PRIMARY KEY, K TEXT(50))", db, options: 128).Succeeded);
        for (int i = 1; i <= 5; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TShortPk VALUES ({i}, '{(char)('a' + i - 1)}')", db, options: 128).Succeeded);
        }
        Assert.Equal(expectedFour, ReadIntPairs(db, "SELECT A.ID, B.ID FROM TShortPk AS A INNER JOIN TShortPk AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot).Order().ToArray());

        // 6. > 24 rows (within 1 page) AND > 3 pages (within <= 24 rows) both succeed with exact pair multisets.
        Assert.True(ActionExecutor.Execute("CREATE TABLE T25 (ID LONG CONSTRAINT PK_T25 PRIMARY KEY, K TEXT(20))", db, options: 128).Succeeded);
        for (int i = 1; i <= 25; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO T25 VALUES ({i}, 'k{i:00}')", db, options: 128).Succeeded);
        }
        Assert.Single(UsageMaps.Pages(new PageSource(db.Cache), D, db.Table("T25")!.OwnedMap, db.Image.PageCount, out _)!);
        Assert.Equal(Enumerable.Range(1, 24).Select(i => (i, i + 1)).ToArray(), ReadIntPairs(db, "SELECT A.ID, B.ID FROM T25 AS A INNER JOIN T25 AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot).Order().ToArray());

        Assert.True(ActionExecutor.Execute("CREATE TABLE T4P (ID LONG CONSTRAINT PK_T4P PRIMARY KEY, K TEXT(255))", db, options: 128).Succeeded);
        string pad4p = new('a', 250);
        for (int i = 1; i <= 24; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO T4P VALUES ({i}, '{pad4p}{i:00}')", db, options: 128).Succeeded);
        }
        Assert.True(UsageMaps.Pages(new PageSource(db.Cache), D, db.Table("T4P")!.OwnedMap, db.Image.PageCount, out _)!.Count > 3);
        Assert.Equal(Enumerable.Range(1, 23).Select(i => (i, i + 1)).ToArray(), ReadIntPairs(db, "SELECT A.ID, B.ID FROM T4P AS A INNER JOIN T4P AS B ON A.K < B.K WHERE A.ID + 1 = B.ID", ResultKind.Snapshot).Order().ToArray());

        // 7. INSERT INTO ... SELECT succeeds with exact 4 rows inserted.
        Assert.True(ActionExecutor.Execute("CREATE TABLE TInsSrc (ID LONG CONSTRAINT PK_TIS PRIMARY KEY, K TEXT(50))", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE TInsDst (A LONG, B LONG)", db, options: 128).Succeeded);
        for (int i = 1; i <= 5; i++)
        {
            Assert.True(ActionExecutor.Execute($"INSERT INTO TInsSrc VALUES ({i}, '{(char)('a' + i - 1)}')", db, options: 128).Succeeded);
        }
        ActionOutcome insRes = ActionExecutor.Execute(
            "INSERT INTO TInsDst (A, B) SELECT A.ID, B.ID FROM TInsSrc AS A INNER JOIN TInsSrc AS B ON A.K < B.K WHERE A.ID + 1 = B.ID",
            db,
            options: 128);
        Assert.True(insRes.Succeeded, insRes.Failure?.ToString());
        Assert.Equal(4, insRes.RecordsAffected);
        Assert.Equal(expectedFour, ReadIntPairs(db, "SELECT A, B FROM TInsDst ORDER BY A", ResultKind.Snapshot));
    }
}
