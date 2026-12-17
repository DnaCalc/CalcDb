using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Oracle.Runner;
using CalcDb.Storage;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 118 corpus &amp; oracle-runner verdict honesty and diagnostic safety tests
/// (I-15 / II-15 §§2–4, 12–14, 23; F-193; T-EVID-18; W-01/corpus-comparison; R-ORACLE-1 OR-SEAL/OR-REUSE):
/// <list type="bullet">
/// <item><see cref="NativeImageComparison.EncodeCanonicalRow"/> exact <see cref="NativeKind.CalculatedError"/> payload encoding and exhaustive switch guard.</item>
/// <item><see cref="NativeImageInspector"/> running <c>VerifyLongValueField</c> on calculated Memo columns.</item>
/// <item><see cref="NativeImageComparison"/> comparing <c>MSysCompactError</c> (non-core <c>TableType == 0x4E</c>) tables/rows and <c>MSysObjects.Owner</c> / <c>MSysACEs</c> descriptors across SID keystreams.</item>
/// <item><see cref="NativeImageComparison"/> normalizing linked-table attempt-work-dir prefixes (<c>r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages</c>).</item>
/// <item><see cref="AceClockFields"/> normalizing non-zero tick stamps on freed <c>0x09</c> compiled-plan LVAL pages.</item>
/// <item><see cref="CallTraceComparison.ExtractTracePasswords"/> handling <c>Jet OLEDB:New Database Password</c>, brace/quote-aware connect-string splitting, <c>VT_BYREF</c>/<c>ByRefAfter</c>, and <c>NewPassword</c>.</item>
/// <item><see cref="CallTraceComparison"/> never masking <see cref="ComparisonStatus.Unresolved"/> structural comparisons behind earlier valid-standalone diffs, and annotating pre-<see cref="FilesEvent"/> <see cref="HandleEvent"/> faults.</item>
/// <item><see cref="CompareSet"/> balanced 240-char rendering preserving structural stop markers, and consistent <c>&lt;participant&gt;:</c> stripping across <see cref="CompareSet.StopAt"/>, <see cref="FailureSignature"/>, and <see cref="CompareStops"/>.</item>
/// <item><see cref="CompareStops.FindCandidateAttempt"/> binary search skipping null midpoints without discarding valid newer attempts.</item>
/// <item><see cref="VerifyAceCommand"/>, <see cref="InspectImageCommand"/>, and <see cref="Program.FileCompare"/> trace-password extraction and extended ACE opener probe coverage.</item>
/// <item><see cref="ShowPages"/> per-handle/file point isolation and contiguous range stitching in <c>Covering</c>.</item>
/// <item><see cref="Program.SettleAbandoned"/> checking <c>receipts/session.json</c> for live pooled workers before <c>started.json</c>.</item>
/// </list>
/// </summary>
public sealed class Wave118CorpusRunnerVerdictSafetyTests : IDisposable
{
    private const string FmtEmptySha = "c1e6c777efb0a240a6929e3d9d410e7ef32152e60cd01e620b0b0cfa71d44559";
    private const string CatEmptySha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string Ado1bMdbSha = "4a447e7517e51e0ed2b734fd8a20d32ab22e83f427667a4f0e8fb2ff0b544bf7";
    private const string LinkedFixtureSha = "71871f1208eafe91bc87a34e249585fe670567ff3718d44f829471df00e2e70e";
    // Password-protected Agile-encrypted ACCDB (r-enc-link/create-enc-accdb-pwd): encrypted pages resolve as Unresolved without a supplied password.
    private const string EncryptedMdbSha = "a600315c68381483bc92930fd03bec53617bea16c059f904e3132f298815b610";
    private const string ModuleSha = "aaaa1111bbbb2222cccc3333dddd4444eeee5555ffff66660000111122223333";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "calcdb-w118-" + Guid.NewGuid().ToString("N"));
    private static readonly ArtifactStore Store = ArtifactStore.ForRepository(RepoRoot());

    public Wave118CorpusRunnerVerdictSafetyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static byte[] Bytes(string sha) => Store.ReadAll(sha);

    [Fact]
    public void EncodeCanonicalRow_distinguishes_CalculatedError_codes_and_throws_on_unknown_NativeKind()
    {
        // r-q61-ready-gate/calc-excl-and-eval-errors-accdb: 6 Overflow, 11 Division by zero, 13 Type mismatch.
        byte[] overflow = NativeImageComparison.EncodeCanonicalRow([NativeValue.OfCalculatedError(6)]);
        byte[] overflow2 = NativeImageComparison.EncodeCanonicalRow([NativeValue.OfCalculatedError(6)]);
        byte[] divZero = NativeImageComparison.EncodeCanonicalRow([NativeValue.OfCalculatedError(11)]);
        byte[] typeMismatch = NativeImageComparison.EncodeCanonicalRow([NativeValue.OfCalculatedError(13)]);

        Assert.Equal(overflow, overflow2);
        Assert.NotEqual(overflow, divZero);
        Assert.NotEqual(overflow, typeMismatch);
        Assert.NotEqual(divZero, typeMismatch);

        Assert.Throws<UnreachableException>(() =>
            NativeImageComparison.EncodeCanonicalRow([new NativeValue((NativeKind)255)]));
    }

    [Fact]
    public void NativeImageInspector_verifies_long_value_locators_on_calculated_Memo_columns()
    {
        // Replay retained ACE record evidence/r-q74-lab-ready-gate/calc-memo-decimal-empty-accdb (60435d744e.a1),
        // which has an ACE-authored calculated Memo column (TypeCode=0x0A Text, CalculatedResultType=0x0C Memo)
        // storing its calculated wrapper through LVAL pages.
        string recordPath = Directory.EnumerateFiles(
            Path.Combine(RepoRoot(), "evidence", "r-q74-lab-ready-gate", "calc-memo-decimal-empty-accdb"),
            "*.a1.json").Single();
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(recordPath);
        byte[] image = Convert.FromHexString(
            record.Capture!.Events.OfType<HandleEvent>().Last(h => h.Op == "read" && h.Success && h.Offset == 0 && h.Bytes is not null).Bytes!);

        FormatDescriptor d = FormatDescriptor.Jet4Family;
        NativeImageReport clean = NativeImageInspector.VerifyStandalone(image, d);
        Assert.True(clean.IsValid, string.Join("; ", clean.Findings));

        // Find a calculated Memo column row whose LVAL descriptor points to an off-row LVAL page,
        // corrupt the locator to out-of-range page 99999, and assert VerifyLongValueField catches LvalDanglingLocator.
        byte[] mutated = (byte[])image.Clone();
        bool corrupted = false;
        foreach (InspectedTable table in clean.UserTables)
        {
            foreach (ColumnDescriptor col in table.Definition.Columns)
            {
                if (!ScalarCodecs.IsCalculated(col, d.Payload) || !col.UsesLongValueStorage)
                {
                    continue;
                }
                foreach (InspectedRow r in table.Rows)
                {
                    int pageOff = (int)(r.Root.Page * (long)d.PageSize);
                    SlotView slot = DataPages.CheckedSlot(mutated.AsSpan(pageOff, d.PageSize), r.Root.Row, d, out _)!.Value;
                    Span<byte> body = mutated.AsSpan(pageOff + slot.Start, slot.Length);
                    if (!RowEnvelope.TryOpen(body, d, out RowEnvelope env, out _))
                    {
                        continue;
                    }
                    FieldRead fr = env.ReadField(col, table.Definition.KnownFixedEnd(env.ColumnCount, d));
                    if (fr.Outcome != FieldOutcome.Bytes)
                    {
                        continue;
                    }
                    LongValuePlan? plan = LongValuePlan.Inspect(body[fr.Start..fr.End], out _);
                    if (plan is { Form: LongValueForm.SingleRow or LongValueForm.Chain })
                    {
                        new RowLocator(99999, 0).Encode(body.Slice(fr.Start + 4, 4));
                        corrupted = true;
                        break;
                    }
                }
                if (corrupted)
                {
                    break;
                }
            }
            if (corrupted)
            {
                break;
            }
        }
        Assert.True(corrupted, "Expected a non-inline calculated Memo LVAL field in calc-memo-decimal-empty-accdb.");

        NativeImageReport bad = NativeImageInspector.VerifyStandalone(mutated, d);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Findings, f => f.View == StructuralView.AllocationAndOpaque && f.Code == "LvalDanglingLocator");
    }

    [Fact]
    public void NativeImageComparison_compares_MSysCompactError_table_and_rows_as_user_table()
    {
        // MDB -> ACCDB compaction synthesizes MSysCompactError (TableType=0x4E, Flags=0) with (-3831, ..., "MSysACEs")
        // (evidence/r-q51-codecs-props-compact/compact-mdb-to-accdb pages 52..55).
        byte[] mdb = Bytes(Ado1bMdbSha);
        ulong ts1 = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).ToOADate());
        ulong ts2 = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc).ToOADate());
        CompactResult c1 = DatabaseCompactor.Compact(mdb, new CompactRequest(FileFormat.Ace2007, CreationDateBits: ts1));
        CompactResult c2 = DatabaseCompactor.Compact(mdb, new CompactRequest(FileFormat.Ace2007, CreationDateBits: ts2));
        Assert.True(c1.Succeeded, c1.Detail);
        Assert.True(c2.Succeeded, c2.Detail);

        NativeImageReport r1 = NativeImageInspector.VerifyStandalone(c1.Image!);
        Assert.True(r1.IsValid, string.Join("; ", r1.Findings));
        InspectedTable compactErr = Assert.Single(r1.UserTables, t => t.Entry.Name == "MSysCompactError");
        Assert.Equal(0x4E, compactErr.Definition.TableType);
        Assert.Single(compactErr.Rows);

        // Two compacted images with different creation dates match cleanly (including MSysCompactError and MSysACEs).
        NativeImageVerdict matched = NativeImageComparison.Compare(c1.Image!, c2.Image!);
        Assert.Equal(ComparisonStatus.Matched, matched.Status);

        // Mutating ErrorCode inside MSysCompactError (-3831 -> -3830) must fail View 2 LogicalRows comparison.
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        byte[] mutated = (byte[])c2.Image!.Clone();
        RowId errRoot = compactErr.Rows[0].Root;
        int pageOff = (int)(errRoot.Page * (long)d.PageSize);
        SlotView slot = DataPages.CheckedSlot(mutated.AsSpan(pageOff, d.PageSize), errRoot.Row, d, out _)!.Value;
        Span<byte> body = mutated.AsSpan(pageOff + slot.Start, slot.Length);
        Assert.True(RowEnvelope.TryOpen(body, d, out RowEnvelope env, out _));
        ColumnDescriptor errCodeCol = compactErr.Definition.Columns.Single(c => c.Name == "ErrorCode");
        FieldRead fr = env.ReadField(errCodeCol, compactErr.Definition.KnownFixedEnd(env.ColumnCount, d));
        Assert.Equal(FieldOutcome.Bytes, fr.Outcome);
        int oldCode = BinaryPrimitives.ReadInt32LittleEndian(body[fr.Start..fr.End]);
        Assert.Equal(-3831, oldCode);
        BinaryPrimitives.WriteInt32LittleEndian(body[fr.Start..fr.End], -3830);

        NativeImageVerdict rowDiff = NativeImageComparison.Compare(c1.Image!, mutated);
        Assert.Equal(ComparisonStatus.Mismatched, rowDiff.Status);
        Assert.Contains(rowDiff.Findings, f => f.View == StructuralView.LogicalRows && f.Path == "table[MSysCompactError].rows");
    }

    [Fact]
    public void NativeImageComparison_checks_MSysObjects_Owner_and_MSysACEs_descriptors_across_SID_keystreams()
    {
        byte[] imgA = Bytes(FmtEmptySha);
        byte[] imgB = Bytes(CatEmptySha);
        FormatDescriptor d = FormatDescriptor.Jet4Family;

        // Different creation dates -> different RC4 SID keystreams, same unmasked SIDs -> Matched.
        NativeImageReport repA = NativeImageInspector.VerifyStandalone(imgA, d);
        NativeImageReport repB = NativeImageInspector.VerifyStandalone(imgB, d);
        Assert.NotNull(repA.SidKeystream);
        Assert.NotNull(repB.SidKeystream);
        Assert.False(repA.SidKeystream!.AsSpan().SequenceEqual(repB.SidKeystream));
        Assert.Equal(ComparisonStatus.Matched, NativeImageComparison.Compare(imgA, imgB, d).Status);

        // 1. Mutate MSysObjects.Owner on MSysDb -> SchemaObjectOwnerMismatch.
        byte[] mutatedOwner = (byte[])imgB.Clone();
        InspectedTable objTable = repB.SystemTables.Single(t => t.Entry.Name == "MSysObjects");
        ColumnDescriptor nameCol = objTable.Definition.Columns.Single(c => c.Name == "Name");
        ColumnDescriptor ownerCol = objTable.Definition.Columns.Single(c => c.Name == "Owner");
        int nameIdx = objTable.Definition.Columns.ToList().FindIndex(c => c.Name == "Name");
        InspectedRow msysDbRow = objTable.Rows.Single(r => r.Values[nameIdx].Text == "MSysDb");
        FlipVariableFieldByte(mutatedOwner, objTable.Definition, msysDbRow.Root, ownerCol, d);

        NativeImageVerdict ownerVerdict = NativeImageComparison.Compare(imgA, mutatedOwner, d);
        Assert.Equal(ComparisonStatus.Mismatched, ownerVerdict.Status);
        Assert.Contains(ownerVerdict.Findings, f => f.Code == "SchemaObjectOwnerMismatch" && f.Path == "MSysObjects[MSysDb].Owner");

        // 2. Mutate MSysACEs.ACM on a row -> SchemaMissingAce + SchemaExtraAce.
        byte[] mutatedAce = (byte[])imgB.Clone();
        InspectedTable acesTable = repB.SystemTables.Single(t => t.Entry.Name == "MSysACEs");
        ColumnDescriptor acmCol = acesTable.Definition.Columns.Single(c => c.Name == "ACM");
        InspectedRow aceRow = acesTable.Rows[0];
        int acePageOff = (int)(aceRow.Root.Page * (long)d.PageSize);
        SlotView aceSlot = DataPages.CheckedSlot(mutatedAce.AsSpan(acePageOff, d.PageSize), aceRow.Root.Row, d, out _)!.Value;
        mutatedAce[acePageOff + aceSlot.Start + d.Row.FixedBase + acmCol.FixedOffset] ^= 0x01;

        NativeImageVerdict aceVerdict = NativeImageComparison.Compare(imgA, mutatedAce, d);
        Assert.Equal(ComparisonStatus.Mismatched, aceVerdict.Status);
        Assert.Contains(aceVerdict.Findings, f => f.Code == "SchemaMissingAce" && f.Path == "MSysACEs");
        Assert.Contains(aceVerdict.Findings, f => f.Code == "SchemaExtraAce" && f.Path == "MSysACEs");
    }

    [Fact]
    public void NativeImageComparison_normalizes_linked_table_attempt_work_dir_prefixes_without_hiding_real_diffs()
    {
        // Unit checks on NormalizeLinkedPathText (r-q78-dao-inproc-ready-gate/link-clear-savepwd-pages).
        const string oraDbPath = @"C:\Work\DnaCalc\CalcDb-probe\.oracle-runs\attempts\r-q78-dao-inproc-ready-gate.link-clear-savepwd-pages.0509ce8de5.a1\inputs\r-enc-link-srcpwd.accdb";
        const string candDbPath = @"C:\Users\Dev\AppData\Local\CalcDb\compare-store\attempts\r-q78-dao-inproc-ready-gate.link-clear-savepwd-pages.0509ce8de5.calcdb.a1\inputs\r-enc-link-srcpwd.accdb";
        Assert.Equal(@"<inputs>\r-enc-link-srcpwd.accdb", NativeImageComparison.NormalizeLinkedPathText(oraDbPath));
        Assert.Equal(@"<inputs>\r-enc-link-srcpwd.accdb", NativeImageComparison.NormalizeLinkedPathText(candDbPath));

        const string oraWorkConnect = @"MS Access;PWD=secret1;DATABASE=C:\Work\runs\attempts\q1.a1\work\backend.accdb";
        const string candWorkConnect = @"MS Access;PWD=secret1;DATABASE=D:\tmp\store\attempts\q1.calcdb.a2\work\backend.accdb";
        Assert.Equal("MS Access;PWD=secret1;DATABASE=<work>\\backend.accdb", NativeImageComparison.NormalizeLinkedPathText(oraWorkConnect));
        Assert.Equal("MS Access;PWD=secret1;DATABASE=<work>\\backend.accdb", NativeImageComparison.NormalizeLinkedPathText(candWorkConnect));

        // Non-boundary siblings like \workspace or \work2 must never be corrupted by ReplaceAttemptSubdirs.
        Assert.Equal(
            @"C:\runs\a1\workspace\db.accdb",
            NativeImageComparison.NormalizeLinkedPathText(@"C:\runs\a1\workspace\db.accdb", @"C:\runs\a1\work"));
        Assert.Equal(
            @"<attempt>\workspace\db.accdb",
            NativeImageComparison.NormalizeLinkedPathText(@"C:\runs\a1\workspace\db.accdb", @"C:\runs\a1"));

        // Different filename, different password, or non-attempt paths MUST remain distinct.
        Assert.NotEqual(
            NativeImageComparison.NormalizeLinkedPathText(oraWorkConnect),
            NativeImageComparison.NormalizeLinkedPathText(@"MS Access;PWD=other;DATABASE=D:\tmp\store\attempts\q1.calcdb.a2\work\backend.accdb"));
        Assert.NotEqual(
            NativeImageComparison.NormalizeLinkedPathText(oraDbPath),
            NativeImageComparison.NormalizeLinkedPathText(@"C:\Users\Dev\AppData\Local\CalcDb\compare-store\attempts\q1.calcdb.a1\inputs\other.accdb"));
        Assert.NotEqual(
            NativeImageComparison.NormalizeLinkedPathText(@"C:\RealData\a.accdb"),
            NativeImageComparison.NormalizeLinkedPathText(@"D:\OtherData\a.accdb"));

        // Explicit attempt-directory normalization also matches when directory paths do not contain "\attempts\".
        Assert.Equal(
            @"<work>\sub\db.accdb",
            NativeImageComparison.NormalizeLinkedPathText(@"C:\runs\oracle-1\work\sub\db.accdb", @"C:\runs\oracle-1"));
        Assert.Equal(
            @"<work>\sub\db.accdb",
            NativeImageComparison.NormalizeLinkedPathText(@"D:\cand\run-2\work\sub\db.accdb", @"D:\cand\run-2"));

        // End-to-end NativeImageComparison on the retained linked-table fixture compacted under two different attempt directories.
        byte[] linkedFixture = Bytes(LinkedFixtureSha);
        ulong ts = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc).ToOADate());
        CompactResult compactedOra = DatabaseCompactor.Compact(
            linkedFixture,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: ts, WorkingDirectory: @"C:\Work\DnaCalc\CalcDb-probe\.oracle-runs\attempts\link.a1"));
        CompactResult compactedCand = DatabaseCompactor.Compact(
            linkedFixture,
            new CompactRequest(FileFormat.Ace2007, CreationDateBits: ts, WorkingDirectory: @"C:\Users\Dev\AppData\Local\CalcDb\compare-store\attempts\link.calcdb.a1"));
        Assert.True(compactedOra.Succeeded, compactedOra.Detail);
        Assert.True(compactedCand.Succeeded, compactedCand.Detail);

        NativeImageVerdict linkVerdict = NativeImageComparison.Compare(compactedOra.Image!, compactedCand.Image!);
        Assert.Equal(ComparisonStatus.Matched, linkVerdict.Status);
    }

    [Fact]
    public void AceClockFields_freed_0x09_compiled_plan_LVAL_normalizes_nonzero_tick_stamp_and_preserves_zero_stamp()
    {
        // Start from retained compiled-plan fixture evidence/r-q54-excl-ddl-ix-cmd/ado-cmd-exec-noparam-accdb (a1),
        // whose page 48 is a live 0x01 compiled-plan LVAL page. Convert page 48 to freed 0x09 (matching DataPages.MarkReleased)
        // with two different non-zero tick stamps at page[8..12] and verify AceClockFields normalizes page[8..12].
        string recPath = Path.Combine(
            RepoRoot(), "evidence", "r-q54-excl-ddl-ix-cmd", "ado-cmd-exec-noparam-accdb",
            "r-q54-excl-ddl-ix-cmd.ado-cmd-exec-noparam-accdb.e0519fa077.a1.json");
        EvidenceRecord rec = EvidenceJson.Read<EvidenceRecord>(recPath);
        byte[] full = Convert.FromHexString(
            rec.Capture!.Events.OfType<HandleEvent>().Last(h => h.Op == "read" && h.Success && h.Offset == 0 && h.Bytes is not null).Bytes!);

        FormatDescriptor d = FormatDescriptor.Jet4Family;
        const int planPage = 48;
        int pageOff = planPage * d.PageSize;
        Assert.Equal(0x01, full[pageOff]);
        Assert.True(DataPages.IsLvalPage(full.AsSpan(pageOff, d.PageSize), d));

        byte[] freedA = (byte[])full.Clone();
        DataPages.MarkReleased(freedA.AsSpan(pageOff, d.PageSize), d);
        BinaryPrimitives.WriteUInt16LittleEndian(freedA.AsSpan(pageOff + 2, 2), (ushort)(d.PageSize - 16));
        BinaryPrimitives.WriteUInt16LittleEndian(freedA.AsSpan(pageOff + 14, 2), 0xD000);
        BinaryPrimitives.WriteUInt32LittleEndian(freedA.AsSpan(pageOff + 8, 4), 0x11223344u);

        byte[] freedB = (byte[])freedA.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(freedB.AsSpan(pageOff + 8, 4), 0x55667788u);

        ClockFieldMap? mapA = AceClockFields.Find(freedA, out string? refusalA);
        Assert.Null(refusalA);
        Assert.NotNull(mapA);
        Assert.Contains(mapA!.Fields, f => f.Kind == ClockFieldKind.CompiledPlanLval && f.Offset == pageOff + 8 && f.Length == 4);
        Assert.True(FileImageComparison.Compare(freedA, freedB).EqualOutsideClock);

        // Zero stamp on freed 0x09 stays strictly compared (no stamp field added).
        byte[] freedZero = (byte[])freedA.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(freedZero.AsSpan(pageOff + 8, 4), 0u);
        ClockFieldMap? mapZero = AceClockFields.Find(freedZero, out string? refusalZero);
        Assert.Null(refusalZero);
        Assert.DoesNotContain(mapZero!.Fields, f => f.Kind == ClockFieldKind.CompiledPlanLval && f.Offset == pageOff + 8);
    }

    [Fact]
    public void CallTraceComparison_ExtractTracePasswords_handles_new_database_password_braces_quotes_and_byref()
    {
        var env = (EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt));
        var capture = new Capture
        {
            AttemptId = "pwd.a1",
            WorkerGeneration = 1,
            QuestionKey = "qk-pwd",
            Environment = env with { AttemptDirectory = @"C:\runs\pwd" },
            Events =
            [
                new InvokeEvent
                {
                    Seq = 1,
                    ProgramPath = "0",
                    Target = "conn",
                    Member = "Open",
                    Flags = 1,
                    Args =
                    [
                        new CapturedValue { Vt = 0x4008, VtName = "VT_BYREF|VT_BSTR", Text = "Provider=Microsoft.ACE.OLEDB.12.0;Data Source=a.accdb;Jet OLEDB:New Database Password={semi;eq=1};Jet OLEDB:Database Password='old''s;pwd'" },
                    ],
                    InvokeHresult = "0x00000000",
                },
                new InvokeEvent
                {
                    Seq = 2,
                    ProgramPath = "1",
                    Target = "eng",
                    Member = "OpenDatabase",
                    Flags = 1,
                    Args =
                    [
                        new CapturedValue { Vt = 8, Text = "a.accdb" },
                        new CapturedValue { Vt = 8, Text = "MS Access;PWD={br}}ace;2};Password=\"qt\"\"3;4\"" },
                    ],
                    ByRefAfter =
                    [
                        new ByRefWriteback(1, new CapturedValue { Vt = 8, Text = ";PWD=from_byref_after" }),
                    ],
                    InvokeHresult = "0x00000000",
                },
                new InvokeEvent
                {
                    Seq = 3,
                    ProgramPath = "2",
                    Target = "db",
                    Member = "NewPassword",
                    Flags = 1,
                    Args =
                    [
                        new CapturedValue { Vt = 0x4008, VtName = "VT_BYREF|VT_BSTR", Text = "old_np" },
                        new CapturedValue { Vt = 0x4008, VtName = "VT_BYREF|VT_BSTR", Text = "new_np" },
                    ],
                    InvokeHresult = "0x00000000",
                },
            ],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };

        IReadOnlyList<string> passwords = CallTraceComparison.ExtractTracePasswords(capture);
        Assert.Contains("semi;eq=1", passwords);
        Assert.Contains("old's;pwd", passwords);
        Assert.Contains("br}ace;2", passwords);
        Assert.Contains("qt\"3;4", passwords);
        Assert.Contains("from_byref_after", passwords);
        Assert.Contains("new_np", passwords);
        Assert.Contains("old_np", passwords);

        // Unquoted apostrophe in an earlier parameter and literal '{' inside '{...}' must not swallow subsequent parameters.
        var edgeSet = new HashSet<string>(StringComparer.Ordinal);
        var edgeList = new List<string>();
        CallTraceComparison.ExtractConnectStringPasswords(@"Data Source=C:\O'Brien\db.accdb;PWD=secret_obrien", edgeSet, edgeList);
        CallTraceComparison.ExtractConnectStringPasswords(@"PWD={a{b};DATABASE=foo.accdb", edgeSet, edgeList);
        Assert.Contains("secret_obrien", edgeList);
        Assert.Contains("a{b", edgeList);
    }

    [Fact]
    public void CallTraceComparison_never_masks_Unresolved_structural_behind_earlier_ValidStandalone_and_annotates_pre_FilesEvent_HandleEvent()
    {
        byte[] validDb = Bytes(FmtEmptySha);
        byte[] encMdb = Bytes(EncryptedMdbSha);
        byte[] encMdb2 = (byte[])encMdb.Clone();
        encMdb2[^1] ^= 0x01; // different SHA-256 on an encrypted MDB -> both sides present, NativeImageComparison returns Unresolved.

        string validSha = Hashing.Sha256Hex(validDb);
        string encSha1 = Hashing.Sha256Hex(encMdb);
        string encSha2 = Hashing.Sha256Hex(encMdb2);
        var env = (EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt));

        Capture MakeCap(string id, CaptureEvent[] events) => new()
        {
            AttemptId = id,
            WorkerGeneration = 1,
            QuestionKey = "qk-unresolved",
            Environment = env with { AttemptDirectory = @"C:\runs\" + id },
            Events = events,
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };

        // 1. Event 0: ValidStandalone (oracle unretained). Event 2: Unresolved (encrypted MDB on both sides).
        //    Must surface Status == ComparisonStatus.Unresolved (NEVER Mismatched / (valid-standalone)!).
        Capture ora1 = MakeCap("ora1",
        [
            new FilesEvent { Seq = 1, ProgramPath = "0", Label = "p1", Files = [new FileObservation { RelativePath = "work/a.accdb", Length = validDb.Length, Sha256 = new('1', 64) }] },
            new InvokeEvent { Seq = 2, ProgramPath = "1", Target = "db", Member = "Close", Flags = 1, Args = [], InvokeHresult = "0x00000000" },
            new FilesEvent { Seq = 3, ProgramPath = "2", Label = "p2", Files = [new FileObservation { RelativePath = "work/enc.mdb", Length = encMdb.Length, Sha256 = encSha1 }] },
        ]);
        Capture cand1 = MakeCap("cand1",
        [
            new FilesEvent { Seq = 1, ProgramPath = "0", Label = "p1", Files = [new FileObservation { RelativePath = "work/a.accdb", Length = validDb.Length, Sha256 = validSha }] },
            new InvokeEvent { Seq = 2, ProgramPath = "1", Target = "db", Member = "Close", Flags = 1, Args = [], InvokeHresult = "0x00000000" },
            new FilesEvent { Seq = 3, ProgramPath = "2", Label = "p2", Files = [new FileObservation { RelativePath = "work/enc.mdb", Length = encMdb2.Length, Sha256 = encSha2 }] },
        ]);

        ComparisonRecord unresolvedVerdict = CallTraceComparison.Compare(
            "f/valid-then-unresolved", "ora1", ora1, "cand1", cand1, candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == encSha1 ? encMdb : null,
            candidateFiles: sha => sha == validSha ? validDb : sha == encSha2 ? encMdb2 : null);

        Assert.Equal(ComparisonStatus.Unresolved, unresolvedVerdict.Status);
        Assert.True(CallTraceComparison.IsUnresolvedStructuralDifference(unresolvedVerdict.Differences[0]));
        Assert.Contains(unresolvedVerdict.Differences, CallTraceComparison.IsUnresolvedStructuralDifference);
        CompareSet.Entry unresolvedEntry = CompareSet.FromComparison("f", unresolvedVerdict, ora1);
        Assert.Equal(nameof(ComparisonStatus.Unresolved), unresolvedEntry.Status);
        Assert.False(unresolvedEntry.IsValidStandalone);
        Assert.NotEqual(CompareSet.ValidStandaloneStop, unresolvedEntry.Stop);

        // Mismatched + unresolved-structural first diff classifies as (file-diff:unresolved+other), and clipped
        // expected/actual rendering never leaks " actual " into Detail.
        string clippedRendered = CompareSet.Render(new Difference(
            "0 $.files[0].sha256",
            "\"unresolved-structural: NotModelled.Encryption at page[0]: " + new string('x', 120) + "; " + new string('a', 64) + "\"",
            "\"unresolved-structural: NotModelled.Encryption at page[0]: " + new string('y', 120) + "; " + new string('b', 64) + "\"",
            "files"));
        CompareStops.ParsedFirstDifference clippedParsed = CompareStops.ParseFirstDifference(clippedRendered)!;
        (string misUnresStop, string? misUnresDetail) = CompareStops.ClassifyFromInvokes(clippedParsed, [], clippedRendered, "files");
        Assert.Equal(CompareStops.FileDiffUnresolvedPlusOtherStop, misUnresStop);
        Assert.NotNull(misUnresDetail);
        Assert.DoesNotContain(" actual ", misUnresDetail, StringComparison.Ordinal);

        // 2. Pre-FilesEvent HandleEvent when FilesEvent has a structural fault must carry "structural-fault:"
        //    so FirstDifference is classified by CompareStops as (file-diff:structural-fault), not (unclassified:HandleEvent).
        byte[] faultyDb = new byte[validDb.Length];
        string faultySha = Hashing.Sha256Hex(faultyDb);
        byte[] oSlice = validDb[..4096];
        byte[] cSlice = faultyDb[..4096];
        Capture oraPre = MakeCap("oraPre",
        [
            new HandleEvent
            {
                Seq = 1, ProgramPath = "0", Handle = "h1", Op = "read", RelativePath = "work/a.accdb",
                Offset = 0, BytesRead = 4096, Bytes = Convert.ToHexStringLower(oSlice), BytesSha256 = Hashing.Sha256Hex(oSlice),
                Success = true, AtUtc = DateTimeOffset.UnixEpoch,
            },
            new FilesEvent { Seq = 2, ProgramPath = "1", Label = "p1", Files = [new FileObservation { RelativePath = "work/a.accdb", Length = validDb.Length, Sha256 = validSha }] },
        ]);
        Capture candPre = MakeCap("candPre",
        [
            new HandleEvent
            {
                Seq = 1, ProgramPath = "0", Handle = "h1", Op = "read", RelativePath = "work/a.accdb",
                Offset = 0, BytesRead = 4096, Bytes = Convert.ToHexStringLower(cSlice), BytesSha256 = Hashing.Sha256Hex(cSlice),
                Success = true, AtUtc = DateTimeOffset.UnixEpoch,
            },
            new FilesEvent { Seq = 2, ProgramPath = "1", Label = "p1", Files = [new FileObservation { RelativePath = "work/a.accdb", Length = faultyDb.Length, Sha256 = faultySha }] },
        ]);

        ComparisonRecord preFault = CallTraceComparison.Compare(
            "f/pre-handle-fault", "oraPre", oraPre, "candPre", candPre, candidateModule: null,
            CallTraceComparison.StructuralRule,
            oracleFiles: sha => sha == validSha ? validDb : null,
            candidateFiles: sha => sha == faultySha ? faultyDb : null);
        Assert.Equal(ComparisonStatus.Mismatched, preFault.Status);
        Assert.Contains("structural-fault:", preFault.FirstDifference!.Actual, StringComparison.Ordinal);

        CompareSet.Entry preEntry = CompareSet.FromComparison("f", preFault, oraPre);
        (string stop, _) = CompareStops.ClassifyFromInvokes(CompareStops.ParseFirstDifference(preEntry.First), [], preEntry.First, preEntry.Stop);
        Assert.Equal(CompareStops.FileDiffStructuralFaultStop, stop);
    }

    [Fact]
    public void CompareSet_Render_preserves_structural_markers_past_240_chars_for_CompareStops()
    {
        string hugeExpected = "\"oracle bytes not retained; " + new string('a', 260) + "\"";
        var cases = new (Difference Diff, string ExpectedStop)[]
        {
            (
                new Difference("12 $.files[0].sha256", hugeExpected, "\"candidate-valid-standalone; oracle bytes not retained; " + new string('b', 64) + "\"", "files"),
                CompareStops.FileDiffNoOracleBytesPlusOtherStop
            ),
            (
                new Difference("12 $.files[0].sha256", hugeExpected, "\"candidate-structural-fault: AllocationLivePageMarkedFree at page[42]: live page marked free; " + new string('b', 64) + "\"", "files"),
                CompareStops.FileDiffStructuralFaultStop
            ),
            (
                new Difference("12 $.files[0].sha256", hugeExpected, "\"candidate-unresolved-standalone: NotModelled.Encryption at page[0]: encrypted; oracle bytes not retained; " + new string('b', 64) + "\"", "files"),
                "NotModelled.Encryption"
            ),
        };

        foreach ((Difference diff, string expectedStop) in cases)
        {
            string rendered = CompareSet.Render(diff);
            (string stop, _) = CompareStops.ClassifyFromInvokes(CompareStops.ParseFirstDifference(rendered), [], rendered, entryStop: "files");
            Assert.Equal(expectedStop, stop);
        }
    }

    [Fact]
    public void Participant_prefixes_strip_cleanly_across_CompareStops_CompareSet_StopAt_and_Reducer()
    {
        var env = (EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt));
        var peerOracle = new Capture
        {
            AttemptId = "peer.a1",
            Participant = "b",
            WorkerGeneration = 1,
            QuestionKey = "qk-peer",
            Environment = env with { AttemptDirectory = @"C:\runs\peer" },
            Events =
            [
                new InvokeEvent { Seq = 1, ProgramPath = "7", Target = "rs", Member = "Edit", Flags = 1, Args = [] },
                new InvokeEvent { Seq = 2, ProgramPath = "3", Target = "db", Member = "OpenDatabase", Flags = 1, Args = [] },
            ],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
        var mainOracle = peerOracle with
        {
            Participant = "a",
            Events = [new InvokeEvent { Seq = 1, ProgramPath = "7", Target = "db", Member = "Close", Flags = 1, Args = [] }],
        };

        // 1. CompareSet.StopAt resolves peer capture via participant prefix and never confuses a's op 7 with b's op 7.
        var peerCallDiff = new Difference("b:7 $.invokeHresult", "\"0x00000000\"", "\"0x80020009\"", "call");
        var peerCountDiff = new Difference("b:event 3 (3)", "x", "(none)", "event-count");
        Assert.Equal("Edit", CompareSet.StopAt(peerCallDiff, mainOracle, new Dictionary<string, Capture> { ["b"] = peerOracle }));
        Assert.Equal("OpenDatabase", CompareSet.StopAt(peerCountDiff, mainOracle, new Dictionary<string, Capture> { ["b"] = peerOracle }));
        Assert.Equal("Edit", CompareSet.StopAt(peerCallDiff, peerOracle));
        Assert.Equal("call", CompareSet.StopAt(peerCallDiff, mainOracle)); // does NOT misattribute a's "Close" to b:7!

        // 2. Reducer FailureSignature.Of & TopLevelIndex strip "b:" and resolve peer's Program operation.
        Assert.Equal(7, FailureSignature.TopLevelIndex("b:7"));
        Assert.Equal(9, FailureSignature.TopLevelIndex("b:9[2].0"));
        var question = new Question
        {
            Probe = "f-lock/peer-stop",
            BookRefs = ["R-LOCK-1"],
            Description = "peer stop test",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 1033,
            ObservationRecipe = [],
            Program = [new ObserveModules("a0")],
            Participants =
            [
                new Participant("b",
                [
                    new ObserveModules("b0"),
                    new ObserveModules("b1"),
                    new ObserveModules("b2"),
                    new Invoke("db", "OpenDatabase", DispatchKind.Method, []),
                ]),
            ],
        };
        var peerVerdict = new ComparisonRecord
        {
            CaseId = "f-lock/peer-stop",
            OracleCapture = "ora",
            CandidateCapture = "cand",
            Rule = CallTraceComparison.Rule.Key,
            Status = ComparisonStatus.Mismatched,
            FirstDifference = peerCountDiff,
            Differences = [peerCountDiff],
        };
        (FailureSignature sig, int opIdx) = FailureSignature.Of(peerVerdict, question)!.Value;
        Assert.Equal(3, opIdx);
        Assert.Contains("OpenDatabase", sig.Operation, StringComparison.Ordinal);

        // 3. CompareStops.ParseFirstDifference strips "b:" and Analyze opens capture.b.json!
        CompareStops.ParsedFirstDifference parsedCall = CompareStops.ParseFirstDifference("b:7 $.invokeHresult [call]: expected \"0x00000000\" actual \"0x80020009\"");
        Assert.Equal("b", parsedCall.Participant);
        Assert.Equal("7", parsedCall.ProgramPath);
        Assert.Equal("$.invokeHresult", parsedCall.FieldPath);

        CompareStops.ParsedFirstDifference parsedCount = CompareStops.ParseFirstDifference("b:event 3 (3) [event-count]: expected a actual (none)");
        Assert.Equal("b", parsedCount.Participant);
        Assert.Equal("3", parsedCount.ProgramPath);

        var store = new JobStore(Path.Combine(_root, "peer-stops-store"));
        DateTimeOffset runAt = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);
        string attemptId = StageAttempt(store, "f-lock/peer-stop", ModuleSha, runAt.AddSeconds(-5),
            """{ "event": "invoke", "programPath": "7", "member": "Close", "invokeHresult": "0x00000000" }""");
        File.WriteAllText(Path.Combine(store.AttemptDirectory(attemptId), "capture.b.json"),
            $$"""
            {
              "schema": "calcdb.capture/1",
              "attemptId": "{{attemptId}}",
              "participant": "b",
              "workerGeneration": 1,
              "questionKey": "qk1-01234567890000000000000000000000000000000000000000000000000000",
              "environment": {},
              "events": [
                {
                  "event": "invoke",
                  "programPath": "7",
                  "member": "Edit",
                  "invokeHresult": "0x80020009",
                  "excepInfo": {
                    "scode": "0x80004001",
                    "source": { "text": "CalcDb" },
                    "description": { "text": "NotModelled.CrossProcessLock: peer lock refusal" }
                  }
                }
              ],
              "artifacts": [],
              "execution": "ReturnedFailure",
              "captureErrors": []
            }
            """);

        var run = new CompareSet.Run("peer-run", CallTraceComparison.Rule.Key, ModuleSha, "src", runAt,
            [new("f-lock", "f-lock/peer-stop", nameof(ComparisonStatus.Mismatched), 1, "Edit", "b:7 $.invokeHresult [call]: expected \"0x00000000\" actual \"0x80020009\"")]);
        CompareStops.Report report = CompareStops.Analyze(store, run);
        CompareStops.QuestionStop qStop = Assert.Single(report.Stops);
        Assert.Equal("NotModelled.CrossProcessLock", qStop.Stop);
    }

    [Fact]
    public void CompareStops_FindCandidateAttempt_skips_null_midpoint_without_discarding_newer_attempts()
    {
        var store = new JobStore(Path.Combine(_root, "bsearch-store"));
        DateTimeOffset runAt = new(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);
        const string oldSha = "0000000000000000000000000000000000000000000000000000000000000001";

        // Stage 10 attempts:
        //   a1..a6 are < runAt (tailFloor = 6, binary search over [0..5], mid = 2 -> a3!)
        //   a3 (index 2, mid!) has its attempt.json deleted so MetaOf(attempts[2]) == null!
        //   a5 (index 4, in (mid, hi]!) has the matching ModuleSha!
        //   a7..a10 are > runAt (tail scan skips them).
        for (int g = 1; g <= 10; g++)
        {
            DateTimeOffset ts = g <= 6 ? runAt.AddMinutes(-(10 - g)) : runAt.AddMinutes(g);
            string sha = g == 5 ? ModuleSha : oldSha;
            string aid = StageAttempt(store, "f-bs/q1", sha, ts, "", generation: g);
            if (g == 3)
            {
                File.Delete(Path.Combine(store.AttemptDirectory(aid), "attempt.json"));
            }
        }

        var run = new CompareSet.Run("bs-run", CallTraceComparison.Rule.Key, ModuleSha, "src", runAt, []);
        Dictionary<string, List<string>> jobs = CompareStops.IndexCalcDbJobs(store.Root);
        string? found = CompareStops.FindCandidateAttempt(store, run, "f-bs/q1", jobs);

        Assert.NotNull(found);
        Assert.EndsWith(".a5", found, StringComparison.Ordinal);
    }

    [Fact]
    public void VerifyAceCommand_InspectImageCommand_and_FileCompareCommand_extract_trace_passwords_and_extend_probe()
    {
        FormatDescriptor d = FormatDescriptor.Jet4Family;
        var ts = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        byte[] plain = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts), d);
        byte[] encryptedA = EncryptAgile(plain, "pw_w118", d);
        byte[] encryptedB = EncryptAgile(NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(ts.AddHours(1)), d), "pw_w118", d);

        var store = new JobStore(Path.Combine(_root, "pwd-commands-store"));
        string a1Dir = store.AttemptDirectory("enc.a1");
        string a2Dir = store.AttemptDirectory("enc.a2");
        Directory.CreateDirectory(Path.Combine(a1Dir, "artifacts"));
        Directory.CreateDirectory(Path.Combine(a2Dir, "artifacts"));
        string fileA = Path.Combine(a1Dir, "artifacts", "db.accdb");
        string fileB = Path.Combine(a2Dir, "artifacts", "db.accdb");
        File.WriteAllBytes(fileA, encryptedA);
        File.WriteAllBytes(fileB, encryptedB);

        WritePasswordCapture(a1Dir, "enc.a1", "pw_w118");
        WritePasswordCapture(a2Dir, "enc.a2", "pw_w118");
        WriteMinimalManifest(a1Dir, "enc.a1", "output:db.accdb", "output-file", "artifacts/db.accdb", encryptedA);
        WriteMinimalManifest(a2Dir, "enc.a2", "output:db.accdb", "output-file", "artifacts/db.accdb", encryptedB);

        // 1. VerifyAceCommand.ResolveProbeTargets verifies password against page 0 and BuildProbeQuestion exercises TDEF/QueryDef/data.
        var art = new VerifyAceCommand.CandidateDbArtifact("f", "f/q1", "enc.a1", "output:db.accdb", "output-file", "artifacts/db.accdb", Hashing.Sha256Hex(encryptedA), encryptedA.Length, fileA);
        VerifyAceCommand.ProbeTargets targets = VerifyAceCommand.ResolveProbeTargets(store, art);
        Assert.Equal("pw_w118", targets.Password);

        var input = new FixtureInput("db", "db.accdb", art.Sha256, art.Length);
        Question q = VerifyAceCommand.BuildProbeQuestion(input, art, targets.Password, userTableNames: ["T1"]);
        q.Validate();
        Invoke open = Assert.IsType<Invoke>(q.Program[1]);
        Assert.Equal(new BstrArg(";PWD=pw_w118"), open.Args[3]);
        ForEachItem tdLoop = Assert.Single(q.Program.OfType<ForEachItem>(), loop => loop.Target == "tdfs");
        Assert.DoesNotContain(tdLoop.Body.OfType<Invoke>(), i => i.Target == "td" && i.Member == "Indexes");
        Assert.Contains(q.Program.OfType<Invoke>(), i => i.Target == "tdfs" && i.Member == "Item" && i.Args.SequenceEqual([new BstrArg("T1")]));
        Assert.Contains(q.Program.OfType<Invoke>(), i => i.Target == "ltd" && i.Member == "Fields");
        Assert.Contains(q.Program.OfType<Invoke>(), i => i.Target == "tdFields" && i.Member == "Count");
        Assert.Contains(q.Program.OfType<Invoke>(), i => i.Target == "ltd" && i.Member == "Indexes");
        Assert.Contains(q.Program.OfType<Invoke>(), i => i.Target == "tdIndexes" && i.Member == "Count");
        ForEachItem qdLoop = Assert.Single(q.Program.OfType<ForEachItem>(), loop => loop.Target == "qdfs");
        Assert.Contains(qdLoop.Body.OfType<Invoke>(), i => i.Target == "qd" && i.Member == "SQL");
        Assert.Contains(q.Program.OfType<Invoke>(), i => i.Target == "db" && i.Member == "OpenRecordset" && i.Args.SequenceEqual([new BstrArg("T1"), new I4Arg(8)]));

        // Unpassworded Jet4Encrypted (dbEncrypt) must NOT pick up an unrelated trace password.
        byte[] jet4EncNoPwd = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.Jet4MdbGeneral(ts) with { EncryptJet4 = true }, d);
        Assert.Null(VerifyAceCommand.SelectMatchingPassword(jet4EncNoPwd, ["unrelated_pwd"]));

        // 2. InspectImageCommand.Run with --attempt decrypts using capture.json trace password and returns 0.
        int inspectRc = InspectImageCommand.Run(store, Options.Parse(["--attempt", "enc.a1", "--file", "db.accdb"]));
        Assert.Equal(0, inspectRc);

        // 3. FileCompareCommand --attempts enc.a1,enc.a2 --structural decrypts using capture.json trace passwords and returns 0.
        string emptyArtifacts = Path.Combine(_root, "empty-art");
        Directory.CreateDirectory(emptyArtifacts);
        int compareRc = Program.FileCompare(store, Options.Parse(["--attempts", "enc.a1,enc.a2", "--structural"]), emptyArtifacts);
        Assert.Equal(0, compareRc);
    }

    [Fact]
    public void ShowPages_isolates_interleaved_handles_and_stitches_contiguous_ranges_in_Covering()
    {
        var env = (EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt));
        byte[] aHalf1 = Enumerable.Repeat((byte)0x11, 2048).ToArray();
        byte[] aHalf2 = Enumerable.Repeat((byte)0x22, 2048).ToArray();
        byte[] bPage = Enumerable.Repeat((byte)0x99, 4096).ToArray();
        byte[] aFullModified = [.. aHalf1, .. aHalf2];
        aFullModified[3000] = 0x33;

        var capture = new Capture
        {
            AttemptId = "sp.a1",
            WorkerGeneration = 1,
            QuestionKey = "qk-sp",
            Environment = env with { AttemptDirectory = @"C:\runs\sp" },
            Events =
            [
                new FilesEvent { Seq = 1, ProgramPath = "0", Label = "p1", Files = [] },
                new HandleEvent { Seq = 2, ProgramPath = "1", Op = "open", Handle = "h1", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 3, ProgramPath = "2", Op = "open", Handle = "h2", RelativePath = "inputs/b.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 4, ProgramPath = "3", Op = "read", Handle = "h1", RelativePath = "inputs/a.accdb", Offset = 0, BytesRead = 2048, Bytes = Convert.ToHexStringLower(aHalf1), BytesSha256 = Hashing.Sha256Hex(aHalf1), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 5, ProgramPath = "4", Op = "read", Handle = "h2", RelativePath = "inputs/b.accdb", Offset = 0, BytesRead = 4096, Bytes = Convert.ToHexStringLower(bPage), BytesSha256 = Hashing.Sha256Hex(bPage), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 6, ProgramPath = "5", Op = "read", Handle = "h1", RelativePath = "inputs/a.accdb", Offset = 2048, BytesRead = 2048, Bytes = Convert.ToHexStringLower(aHalf2), BytesSha256 = Hashing.Sha256Hex(aHalf2), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 7, ProgramPath = "6", Op = "close", Handle = "h1", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 8, ProgramPath = "7", Op = "close", Handle = "h2", RelativePath = "inputs/b.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new FilesEvent { Seq = 9, ProgramPath = "8", Label = "p2", Files = [] },
                new HandleEvent { Seq = 10, ProgramPath = "9", Op = "open", Handle = "h3", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 11, ProgramPath = "10", Op = "read", Handle = "h3", RelativePath = "inputs/a.accdb", Offset = 0, BytesRead = 4096, Bytes = Convert.ToHexStringLower(aFullModified), BytesSha256 = Hashing.Sha256Hex(aFullModified), Success = true, AtUtc = DateTimeOffset.UnixEpoch },
                new HandleEvent { Seq = 12, ProgramPath = "11", Op = "close", Handle = "h3", RelativePath = "inputs/a.accdb", Success = true, AtUtc = DateTimeOffset.UnixEpoch },
            ],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };

        // 1. Interleaved h1 and h2 must produce TWO distinct points (p1 for h1, p1#2 for h2), never conflated!
        string hexDump = ShowPages.Render(capture, question: null, new PagesRequest(new HashSet<long> { 0 }, Diff: null), _ => null);
        Assert.Contains("== p1\n", hexDump.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("== p1#2\n", hexDump.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);

        // 2. Diff p2 (single 4096-byte read) against p1 (two contiguous 2048-byte reads stitched across interleaved h2)
        //    must stitch [0..2048) + [2048..4096) and report ONLY the 1 differing byte at offset 3000!
        string diff = ShowPages.Render(capture, question: null, new PagesRequest(new HashSet<long> { 0 }, Diff: "p1"), _ => null);
        Assert.Contains("== p2 against p1: 1 bytes differ", diff, StringComparison.Ordinal);
        Assert.Contains("page 0 offset 3000: 22 -> 33", diff, StringComparison.Ordinal);
        Assert.DoesNotContain("not kept in p1", diff, StringComparison.Ordinal);
    }

    [Fact]
    public void InspectAbandoned_refuses_to_seal_live_pooled_worker_from_session_json_before_started_json()
    {
        var store = new JobStore(Path.Combine(_root, "pooled-abandoned-store"));
        var question = new Question
        {
            Probe = "card/pooled-admitting",
            BookRefs = ["OR-SEAL", "OR-REUSE"],
            Description = "pooled worker admitting job before started.json",
            CallerSurface = "native-idispatch/x64",
            InvokeLcid = 0x0409,
            ObservationRecipe = [],
            Program = [new ObserveModules("m")],
        };
        string token = Program.TokenOf(question, PooledAdmission.NativeEnvironment);
        store.SubmitOrQuery(token, question, PooledAdmission.NativeEnvironment);
        AttemptRecord attempt = store.PrepareAttempt(token, "rev", "book");
        store.MarkRunning(token);

        string dir = store.AttemptDirectory(attempt.AttemptId);
        Directory.CreateDirectory(Path.Combine(dir, "receipts"));
        EvidenceJson.WriteAtomic(
            Path.Combine(dir, "receipts", "session.json"),
            new WorkerSession
            {
                SessionId = "pool.w1",
                ProcessId = 7777,
                Position = 0,
                Reset = WorkerReset.ReleaseBindings,
                Prehistory = [],
            });

        // While pooled worker PID 7777 is alive (and started.json does not exist yet), SettleAbandoned MUST refuse.
        int checkedPid = 0;
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            Program.SettleAbandoned(
                store,
                TextWriter.Null,
                isWorkerAlive: (pid, _) =>
                {
                    checkedPid = pid;
                    return pid == 7777;
                },
                isRunnerAlive: (_, _) => false));
        Assert.Equal(7777, checkedPid);
        Assert.Contains("7777", ex.Message, StringComparison.Ordinal);
        Assert.Null(store.GetManifest(attempt.AttemptId));

        // Once pooled worker PID 7777 exits, SettleAbandoned settles it cleanly as NotStarted with PID provenance preserved.
        IReadOnlyList<Program.SettledAttempt> settled = Program.SettleAbandoned(
            store,
            TextWriter.Null,
            isWorkerAlive: (_, _) => false,
            isRunnerAlive: (_, _) => false);
        Program.SettledAttempt item = Assert.Single(settled);
        Assert.Equal(Execution.NotStarted, item.Manifest.Execution);
        Assert.Equal(7777, item.Manifest.Owner.ProcessId);
    }

    private static void FlipVariableFieldByte(byte[] image, TableDefinition def, RowId root, ColumnDescriptor col, FormatDescriptor d)
    {
        int pageOff = (int)(root.Page * (long)d.PageSize);
        SlotView slot = DataPages.CheckedSlot(image.AsSpan(pageOff, d.PageSize), root.Row, d, out _)!.Value;
        Span<byte> body = image.AsSpan(pageOff + slot.Start, slot.Length);
        Assert.True(RowEnvelope.TryOpen(body, d, out RowEnvelope env, out _));
        FieldRead fr = env.ReadField(col, def.KnownFixedEnd(env.ColumnCount, d));
        Assert.Equal(FieldOutcome.Bytes, fr.Outcome);
        Assert.True(fr.End > fr.Start);
        body[fr.Start] ^= 0x01;
    }

    private static byte[] EncryptAgile(byte[] plain, string password, FormatDescriptor d)
    {
        byte[] encrypted = (byte[])plain.Clone();
        IFormatPageCipher cipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(encrypted.AsSpan(0, d.PageSize), password, d);
        int pages = encrypted.Length / d.PageSize;
        for (int p = 1; p < pages; p++)
        {
            int off = p * d.PageSize;
            cipher.Encode((uint)p, plain.AsSpan(off, d.PageSize), encrypted.AsSpan(off, d.PageSize));
        }
        return encrypted;
    }

    private static void WritePasswordCapture(string attemptDir, string attemptId, string password)
    {
        var env = new EnvironmentReceipt
        {
            WorkerPath = "worker.exe",
            WorkerSha256 = new string('0', 64),
            ToolingRevision = "test",
            BookRevision = "book-v1.1",
            Runtime = ".NET",
            RuntimeVersion = "11.0",
            OsDescription = "Windows",
            OsVersion = "10.0",
            ProcessArchitecture = "X64",
            ProcessId = 1,
            ThreadId = 1,
            ApartmentType = "STA",
            UserDefaultLcid = 1033,
            ThreadLocale = 1033,
            AnsiCodePage = 1252,
            OemCodePage = 437,
            CurrentCulture = "en-US",
            TempPath = attemptDir,
            AttemptDirectory = attemptDir,
            WindowStation = "WinSta0",
            Desktop = "Default",
            SessionId = 1,
            UserLabel = "u1",
            MachineLabel = "m1",
            Elevated = false,
        };
        var cap = new Capture
        {
            AttemptId = attemptId,
            WorkerGeneration = 1,
            QuestionKey = "qk-enc",
            Environment = env,
            Events =
            [
                new InvokeEvent
                {
                    Seq = 1,
                    ProgramPath = "0",
                    Target = "db",
                    Member = "NewPassword",
                    Flags = 1,
                    Args = [new CapturedValue { Vt = 8, Text = "" }, new CapturedValue { Vt = 8, Text = password }],
                    InvokeHresult = "0x00000000",
                },
            ],
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
        EvidenceJson.WriteAtomic(Path.Combine(attemptDir, "capture.json"), cap);
    }

    private static void WriteMinimalManifest(string attemptDir, string attemptId, string role, string kind, string relPath, byte[] bytes)
    {
        var manifest = new CaptureManifest
        {
            AttemptId = attemptId,
            Token = attemptId,
            QuestionKey = "qk-enc",
            WorkerGeneration = 1,
            Execution = Execution.ReturnedSuccess,
            Capture = "Complete",
            Problems = [],
            Artifacts = [new ArtifactRef(role, kind, relPath, bytes.Length, Hashing.Sha256Hex(bytes))],
            Owner = new OwnerReport { Ownership = "test" },
            SealedUtc = DateTimeOffset.UtcNow,
        };
        EvidenceJson.WriteAtomic(Path.Combine(attemptDir, "manifest.json"), manifest);
    }

    private static string StageAttempt(
        JobStore store,
        string caseId,
        string moduleSha,
        DateTimeOffset preparedUtc,
        string eventsJson,
        string keyPrefix = "0123456789",
        int generation = 1)
    {
        string token = $"{caseId.Replace('/', '.')}.{keyPrefix}.calcdb";
        string attemptId = $"{token}.a{generation}";
        string jobPath = Path.Combine(store.Root, "jobs", token + ".json");
        List<string> attempts = File.Exists(jobPath) ? CompareStops.ReadJobAttempts(jobPath) : [];
        attempts.Add(attemptId);
        string attemptsJson = string.Join(",", attempts.Select(a => $"\"{a}\""));
        File.WriteAllText(jobPath,
            $$"""
            {
              "schema": "calcdb.job/1",
              "token": "{{token}}",
              "questionKey": "qk1-{{keyPrefix}}000000000000000000000000000000000000000000000000000000",
              "requestedEnvironment": "windows-x64-calcdb-local",
              "acceptedUtc": "{{preparedUtc:O}}",
              "state": "complete",
              "attempts": [{{attemptsJson}}]
            }
            """);
        string attemptDir = store.AttemptDirectory(attemptId);
        Directory.CreateDirectory(attemptDir);
        File.WriteAllText(Path.Combine(attemptDir, "attempt.json"),
            $$"""
            {
              "schema": "calcdb.attempt/1",
              "attemptId": "{{attemptId}}",
              "token": "{{token}}",
              "questionKey": "qk1-{{keyPrefix}}000000000000000000000000000000000000000000000000000000",
              "workerGeneration": {{generation}},
              "toolingRevision": "test",
              "bookRevision": "book-v1.1",
              "preparedUtc": "{{preparedUtc:O}}",
              "implementation": {
                "name": "calcdb",
                "deploymentDirectory": "C:\\fake\\native",
                "moduleSha256": "{{moduleSha}}"
              }
            }
            """);
        File.WriteAllText(Path.Combine(attemptDir, "capture.json"),
            $$"""
            {
              "schema": "calcdb.capture/1",
              "attemptId": "{{attemptId}}",
              "workerGeneration": {{generation}},
              "questionKey": "qk1-{{keyPrefix}}000000000000000000000000000000000000000000000000000000",
              "environment": {},
              "events": [{{eventsJson}}],
              "artifacts": [],
              "execution": "ReturnedFailure",
              "captureErrors": []
            }
            """);
        return attemptId;
    }
}
