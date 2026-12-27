using System.Buffers.Binary;
using System.Text.Json;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 192 Track 1 lower-layer attachment &amp; AppendOnly VersionHistory parity tests grounded in
/// <c>evidence/r-q103-ready-gate/attachment-blob-edge-and-complex-history-accdb</c> (<c>e8f4a78f50.a1</c>,
/// 3 kept snapshots: <c>after-att-add</c>, <c>after-att-edit-and-vh</c>, <c>after-compact</c>).
/// </summary>
public sealed class Wave192R103AttachmentBlobAndHistoryTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void R_q103_attachment_blobs_match_ace_bytes_for_empty_incomp_rep_and_uncompressed_zip()
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(
            "r-q103-ready-gate",
            "attachment-blob-edge-and-complex-history-accdb");
        Assert.True(snaps.ContainsKey("after-att-add"));
        Assert.True(snaps.ContainsKey("after-att-edit-and-vh"));
        Assert.True(snaps.ContainsKey("after-compact"));

        // All 3 kept snapshots pass standalone structural inspection cleanly.
        foreach ((string label, byte[] bytes) in snaps)
        {
            NativeImageReport rep = NativeImageInspector.VerifyStandalone(bytes, D);
            Assert.True(rep.Findings.Count == 0, $"[{label}] standalone findings: {string.Join("; ", rep.Findings.Select(f => f.Message))}");
        }

        NativeImageReport addReport = NativeImageInspector.VerifyStandalone(snaps["after-att-add"], D);
        InspectedTable attTable = addReport.UserTables.Single(t =>
            t.Entry.Name.StartsWith("f_", StringComparison.OrdinalIgnoreCase)
            && !t.Entry.Name.Contains("_VersionHistory_", StringComparison.OrdinalIgnoreCase));
        int fnIdx = attTable.Definition.Columns.ToList().FindIndex(c => c.Name == "FileName");
        int fdIdx = attTable.Definition.Columns.ToList().FindIndex(c => c.Name == "FileData");
        int ftIdx = attTable.Definition.Columns.ToList().FindIndex(c => c.Name == "FileType");

        var storedByName = new Dictionary<string, (byte[] Data, string Type)>(StringComparer.OrdinalIgnoreCase);
        foreach (InspectedRow row in attTable.Rows)
        {
            storedByName[row.Values[fnIdx].Text!] = (row.Values[fdIdx].Bytes!, row.Values[ftIdx].Text!);
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"calcdb-w192-att-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. raw.zip: uncompressed flag 0x00000000 + 4-byte uncompressed length (55) + 20-byte header + 35-byte raw zip.
            (byte[] aceZipBlob, string zipType) = storedByName["raw.zip"];
            Assert.Equal("zip", zipType);
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(aceZipBlob.AsSpan(0, 4)));
            uint zipPayloadLen = BinaryPrimitives.ReadUInt32LittleEndian(aceZipBlob.AsSpan(4, 4));
            Assert.Equal((uint)(aceZipBlob.Length - 8), zipPayloadLen);
            Assert.True(AttachmentBlobCodec.TryDecodeForDaoValue(aceZipBlob, out byte[]? decodedZip, out string? zipFail));
            Assert.Null(zipFail);
            Assert.Equal((int)zipPayloadLen, decodedZip!.Length);
            byte[] rawZipPayload = AttachmentBlobCodec.ExtractRawPayload(aceZipBlob);
            Assert.Equal(35, rawZipPayload.Length);

            string zipPath = Path.Combine(tempDir, "raw.zip");
            File.WriteAllBytes(zipPath, rawZipPayload);
            byte[] reencodedZip = HostEffectTestHelpers.EncodeAttachmentFromFile(zipPath, out string encZipName, out string encZipType);
            Assert.Equal("raw.zip", encZipName);
            Assert.Equal("zip", encZipType);
            Assert.Equal(aceZipBlob, reencodedZip);

            // 2. empty.bin (0B), incomp.bin (512B), rep.txt (512B): compressed flag 0x00000001 + zlib 0x78 0x5E.
            foreach (string fname in new[] { "empty.bin", "incomp.bin", "rep.txt" })
            {
                (byte[] aceBlob, _) = storedByName[fname];
                Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(aceBlob.AsSpan(0, 4)));
                Assert.Equal((byte)0x78, aceBlob[8]);
                Assert.Equal((byte)0x5E, aceBlob[9]);
                byte[] rawBytes = AttachmentBlobCodec.ExtractRawPayload(aceBlob);
                string filePath = Path.Combine(tempDir, fname);
                File.WriteAllBytes(filePath, rawBytes);
                byte[] reencoded = HostEffectTestHelpers.EncodeAttachmentFromFile(filePath, out string encName, out _);
                Assert.Equal(fname, encName);
                Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(reencoded.AsSpan(0, 4)));
                Assert.Equal((byte)0x78, reencoded[8]);
                Assert.Equal((byte)0x5E, reencoded[9]);
                Assert.Equal(rawBytes, AttachmentBlobCodec.ExtractRawPayload(reencoded));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void R_q103_appendonly_null_update_writes_inline_utf16_nul_matching_ace_history()
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(
            "r-q103-ready-gate",
            "attachment-blob-edge-and-complex-history-accdb");

        // Verify ACE 16's kept after-att-edit-and-vh and after-compact snapshots store "\0" (2-byte UTF-16LE NUL) for the Null edit in f_*_VersionHistory_*.
        Assert.Contains("\0", ReadVersionHistoryTexts(snaps["after-att-edit-and-vh"]));
        Assert.Contains("\0", ReadVersionHistoryTexts(snaps["after-compact"]));

        // Perform a live EditFrame update setting Hist = Null on a clone of after-att-add and verify "\0" is written!
        using var s = new TestSession((byte[])snaps["after-att-add"].Clone());
        CatalogSnapshot cat = s.OpenCatalog();
        CatalogEntry hostEntry = cat.LocalTables(D).Single(e => string.Equals(e.Name, "TAtt", StringComparison.OrdinalIgnoreCase));
        TableDefinition hostDef = s.DecodeTable(hostEntry);
        PropertyBlob hostBlob = PropertyBlob.Read(hostEntry.Properties!, out _)!;
        ColumnDescriptor histCol = hostDef.Columns.Single(c => c.Name == "Hist");

        using (MutationSemantics hostSem = MutationSemantics.Compile("TAtt", hostDef, hostBlob, NoRules.Instance, D.IndexDescriptor))
        {
            Assert.True(hostSem.HasAppendOnlyColumns);
            var hostCtx = new TableEditContext(hostSem, new StoredUniqueProbe(s.Cache, D, hostDef, s.Pages), 1033, false, new TableFootprints(s.Cache, D, hostDef, s.Pages))
            {
                AfterRowMutation = (ws, kind, newVals, oldVals) =>
                    ComplexVersionHistory.RecordIfNeeded(
                        s.Cache, D, cat, s.Pages, 1033, hostSem, hostEntry.Id, NoRules.Instance, ws, kind, newVals, oldVals,
                        nowDateBits: () => 0x40E699A000000000UL),
            };
            using PopulationCursor cur = PopulationCursor.Open(new PageSource(s.Cache, s.Workspace), D, hostDef, s.Pages, forwardOnly: false, out _)!;
            using var frame = new EditFrame(hostCtx, cur, s.Workspace);

            Assert.Equal(MoveOutcome.Moved, cur.MoveFirst());
            // First set Hist to a non-null text so the subsequent Null update is a real transition, then update to Null.
            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.AssignNative(histCol, new NativeValue(NativeKind.Text) { Text = "before-null" }).Succeeded);
            UpdateOutcome firstOut = frame.Update();
            Assert.True(firstOut.Succeeded, firstOut.Detail ?? firstOut.Error?.ToString());
            s.SyncPages();

            Assert.True(frame.Edit().Succeeded);
            Assert.True(frame.AssignNative(histCol, NativeValue.Null).Succeeded);
            UpdateOutcome updOut = frame.Update();
            Assert.True(updOut.Succeeded, updOut.Detail ?? updOut.Error?.ToString());
            s.SyncPages();
        }

        string?[] liveTexts = ReadVersionHistoryTexts(s.File.Snapshot());
        Assert.Equal("before-null", liveTexts[^2]);
        Assert.Equal("\0", liveTexts[^1]);
    }

    [Fact]
    public void R_q103_compact_database_after_att_edit_and_vh_matches_after_compact_zero_findings()
    {
        Dictionary<string, byte[]> snaps = ReadSnapshots(
            "r-q103-ready-gate",
            "attachment-blob-edge-and-complex-history-accdb");
        byte[] srcBytes = snaps["after-att-edit-and-vh"];
        byte[] aceCompacted = snaps["after-compact"];

        ulong dstDateBits = ReadCreationDateBits(aceCompacted);
        CompactResult result = DatabaseCompactor.Compact(
            srcBytes,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: dstDateBits),
            D);
        Assert.True(result.Succeeded, $"{result.FailureKind} {result.NotModelledTag} {result.Detail}");
        Assert.NotNull(result.Image);

        NativeImageVerdict verdict = NativeImageComparison.Compare(aceCompacted, result.Image!, D, maxFindings: 64);
        Assert.True(
            verdict.Status == ComparisonStatus.Matched && verdict.Findings.Count == 0,
            $"Expected 0 structural findings against e8f4a78f50.a1 after-compact, got {verdict.Status} ({verdict.Findings.Count}): "
            + string.Join(" | ", verdict.Findings.Take(10).Select(static f => $"{f.Code}@{f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
    }

    private static string?[] ReadVersionHistoryTexts(byte[] dbBytes)
    {
        NativeImageReport rep = NativeImageInspector.VerifyStandalone(dbBytes, D);
        InspectedTable vhTable = rep.UserTables.Single(t => t.Entry.Name.Contains("_VersionHistory_", StringComparison.OrdinalIgnoreCase) && t.Entry.Name.StartsWith("f_", StringComparison.OrdinalIgnoreCase));
        int memoIdx = vhTable.Definition.Columns.ToList().FindIndex(c => c.TypeCode == NativeTypes.Memo);
        return [.. vhTable.Rows.Select(r => r.Values[memoIdx].Kind == NativeKind.Null ? null : r.Values[memoIdx].Text)];
    }

    private static ulong ReadCreationDateBits(byte[] image)
    {
        byte[] decodedPage0 = HeaderMask.Decode(image.AsSpan(0, D.PageSize), D);
        return BinaryPrimitives.ReadUInt64LittleEndian(decodedPage0.AsSpan(DatabaseHeaderEncoder.CreationDateOffset, 8));
    }

    private static Dictionary<string, byte[]> ReadSnapshots(string folder, string question)
    {
        string dir = Path.Combine(RepoRoot(), "evidence", folder, question);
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
                byte[] bytes = Convert.FromHexString(bytesEl.GetString()!);
                if (bytes.Length >= D.PageSize)
                {
                    result[currentLabel] = bytes;
                    currentLabel = null;
                }
            }
        }
        return result;
    }

    private static string RepoRoot()
    {
        string? cur = AppContext.BaseDirectory;
        while (cur is not null && !File.Exists(Path.Combine(cur, "CalcDb.slnx")))
        {
            cur = Path.GetDirectoryName(cur);
        }
        return cur ?? throw new InvalidOperationException("CalcDb.slnx not found.");
    }

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "none"; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = "none"; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = "none"; return null; }
    }

    private sealed class ImmediateScheduler : ILockScheduler
    {
        public void Wait(LockerId waiter, LockConflict conflict, TimeSpan delay) { }
    }

    private sealed class SimpleTarget(IPositionedFile file) : IPublicationTarget
    {
        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure) { failure = null; return file; }
    }

    private sealed class TestSession : IDisposable
    {
        public MemoryDatabaseFile File { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public TestSession(byte[] image)
        {
            File = new MemoryDatabaseFile([.. image], D.PageSize);
            Pages = File.PageCount;
            Cache = new PageCache(File, File.Incarnation, D.PageSize, 256);
            Workspace = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = new SimpleTarget(File),
                Scheduler = new ImmediateScheduler(),
                Clock = static () => TimeSpan.Zero,
            };
        }

        public CatalogSnapshot OpenCatalog() =>
            CatalogBootstrap.Open(Cache, D, Math.Max(Pages, File.PageCount), out CatalogFailure? fail, readProperties: true)
            ?? throw new InvalidOperationException($"Catalog open failed: {fail}");

        public void SyncPages()
        {
            Cache.NoteExtent(File.PageCount);
            Pages = File.PageCount;
        }

        public TableDefinition DecodeTable(CatalogEntry entry)
        {
            var source = new PageSource(Cache, (PrivateOverlay?)null);
            uint tdefPage = (uint)entry.Id;
            TableDefSegmentView seg = TableDefSegmentView.Open(
                tdefPage,
                p =>
                {
                    using PagePin? pin = source.Pin(p).Pin;
                    return pin is null ? null : pin.Bytes.ToArray();
                },
                D,
                16,
                out string? segFail) ?? throw new InvalidOperationException($"TDEF open failed: {segFail}");
            return TableDefDecoder.Decode(seg, tdefPage, D, out string? decFail)
                ?? throw new InvalidOperationException($"TDEF decode failed: {decFail}");
        }

        public void Dispose() => Workspace.Dispose();
    }
}
