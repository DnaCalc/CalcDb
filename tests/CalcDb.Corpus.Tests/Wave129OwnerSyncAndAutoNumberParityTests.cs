using System.IO.Compression;
using CalcDb.Catalog;
using CalcDb.Corpus;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using Xunit;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 129 Track 2 corpus regression tests covering:
/// <list type="bullet">
///   <item>Agile-encrypted ACCDB <c>MSysObjects.Owner</c> / <c>MSysACEs.SID</c> keystream parity across all 5 CP35
///     wide-compare records (<c>r-enc-link/create-enc-accdb-pwd</c>, <c>create-enc-accdb-newpwd</c>,
///     <c>create-srcpwd</c>, <c>rekey-pwd-accdb</c>, and
///     <c>r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb</c>).</item>
///   <item><see cref="CallTraceComparison"/> ephemeral OS PID normalization inside <c>suspend</c>/<c>kill</c>
///     <see cref="SyncEvent.Name"/> (<c>r-q2-cat-txn-lock/ex-race-suspend-opener-mid-open-5ms</c> and <c>25ms</c>).</item>
///   <item><c>TableDef.ComplexAutoNumber</c> (<c>TDEF+28</c>) advancement on complex-column inserts and deletes
///     (<c>r-cplx-rebuild/create-cx-types</c> <c>MByte</c>, <c>create-cx-attach</c>, <c>create-cx-mv-text</c>).</item>
/// </list>
/// </summary>
public sealed class Wave129OwnerSyncAndAutoNumberParityTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private static readonly DateTime FixedTs = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ulong FixedTsBits = BitConverter.DoubleToUInt64Bits(FixedTs.ToOADate());

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir, "evidence")) && File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static byte[] LoadArtifactBySha(string sha256)
    {
        string gzPath = Path.Combine(FindRepoRoot(), "evidence", "artifacts", sha256 + ".gz");
        using FileStream fs = File.OpenRead(gzPath);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] ReadQ64Handle(string handle)
    {
        string q64Path = Path.Combine(
            FindRepoRoot(),
            "evidence",
            "r-q64-ready-gate",
            "database-newpassword-and-encryption-accdb-mdb",
            "r-q64-ready-gate.database-newpassword-and-encryption-accdb-mdb.a68320f3ea.a1.json");
        Capture cap = EvidenceJson.Deserialize<EvidenceRecord>(File.ReadAllText(q64Path))!.Capture!;
        HandleEvent ev = cap.Events.OfType<HandleEvent>()
            .First(h => h.Op == "read" && h.Handle == handle && h.Bytes is { Length: > 0 });
        return Convert.FromHexString(ev.Bytes!);
    }

    // -------------------------------------------------------------------------
    // 1. Agile-encrypted ACCDB MSysObjects.Owner & MSysACEs.SID parity (5 cases)
    // -------------------------------------------------------------------------

    [Fact]
    public void Agile_rekey_pwd_accdb_matches_sealed_ACE16_image_with_zero_owner_or_ace_mismatches()
    {
        // evidence/r-enc-link/rekey-pwd-accdb (2587772546.a1): CompactDatabase secret1 -> other1.
        byte[] srcPwd = LoadArtifactBySha("a600315c68381483bc92930fd03bec53617bea16c059f904e3132f298815b610");
        byte[] aceRekey = LoadArtifactBySha("66cafb98963bc1e1942cb1ee3d7b2aacd7d30b47ce63fd4404ecf64a926abbdc");

        CompactResult cand = DatabaseCompactor.Compact(
            srcPwd,
            new CompactRequest(FileFormat.Ace2007, SourcePassword: "secret1", TargetPassword: "other1", CreationDateBits: FixedTsBits),
            D);
        Assert.True(cand.Succeeded, cand.Detail);

        NativeImageVerdict verdict = NativeImageComparison.Compare(
            aceRekey,
            cand.Image!,
            D,
            options: new NativeImageInspectionOptions(Passwords: ["other1"]));
        Assert.True(
            verdict.Status == ComparisonStatus.Matched,
            string.Join("; ", verdict.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message} (exp={f.Expected}, act={f.Actual})")));
    }

    [Fact]
    public void Agile_create_srcpwd_and_create_enc_accdb_pwd_match_sealed_ACE16_security_descriptors()
    {
        // evidence/r-enc-link/create-srcpwd (bac013f138.a1): CreateDatabase(..., ";pwd=secret1") + CREATE TABLE SRC.
        byte[] aceSrcPwd = LoadArtifactBySha("ba1dede8f00e31c58d0a2c725758c1047398aa342e9c97755d138b9a412a4b5d");
        byte[] candSrcPwd = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(FixedTs) with { Password = "secret1" },
            D);
        using (var s = new EncryptedMemorySession(candSrcPwd, "secret1"))
        {
            Assert.True(s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest("SRC", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_SRC", ["ID"], PrimaryKey: true)]),
                FixedTsBits,
                FixedTsBits).Succeeded);
            s.Close();
            candSrcPwd = s.Snapshot();
        }
        NativeImageVerdict srcVerdict = NativeImageComparison.Compare(
            aceSrcPwd,
            candSrcPwd,
            D,
            options: new NativeImageInspectionOptions(Passwords: ["secret1"]));
        Assert.DoesNotContain(srcVerdict.Findings, f => f.Code is "SchemaObjectOwnerMismatch" or "SchemaMissingAce" or "SchemaExtraAce" or "SchemaAceMultiplicityMismatch");

        // evidence/r-enc-link/create-enc-accdb-pwd (662616842c.a1): CreateDatabase(..., ";pwd=secret1") + CREATE TABLE T.
        byte[] aceEncPwd = LoadArtifactBySha("a600315c68381483bc92930fd03bec53617bea16c059f904e3132f298815b610");
        byte[] candEncPwd = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(FixedTs) with { Password = "secret1" },
            D);
        using (var s = new EncryptedMemorySession(candEncPwd, "secret1"))
        {
            Assert.True(s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest("T", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                FixedTsBits,
                FixedTsBits).Succeeded);
            s.Close();
            candEncPwd = s.Snapshot();
        }
        NativeImageVerdict pwdVerdict = NativeImageComparison.Compare(
            aceEncPwd,
            candEncPwd,
            D,
            options: new NativeImageInspectionOptions(Passwords: ["secret1"]));
        Assert.DoesNotContain(pwdVerdict.Findings, f =>
            f.Code == "SchemaObjectOwnerMismatch"
            || (f.Code is "SchemaMissingAce" or "SchemaExtraAce" or "SchemaAceMultiplicityMismatch"
                && !f.Message.Contains("|U|", StringComparison.Ordinal)
                && !f.Message.Contains("|FK_U_T|", StringComparison.Ordinal)
                && !f.Message.Contains("|Q_T|", StringComparison.Ordinal)));
    }

    [Fact]
    public void Agile_create_enc_accdb_newpwd_and_q64_all_snapshots_match_sealed_ACE16_with_zero_owner_mismatches()
    {
        // 1. evidence/r-enc-link/create-enc-accdb-newpwd (9137038646.a1): plain CreateDatabase -> NewPassword("", "secret2").
        byte[] aceNewPwd = LoadArtifactBySha("a91330cdd819d5741f64ee83b1569ead8a15e3e5872294d45c837e86370f37c1");
        byte[] candNewPwd = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        using (var s = new EncryptedMemorySession(candNewPwd, null))
        {
            Assert.True(s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest("T", [new NewField("ID", NewFieldType.Long)], SchemaRoute.Sql, [new NewIndex("PK_T", ["ID"], PrimaryKey: true)]),
                FixedTsBits,
                FixedTsBits).Succeeded);
            s.Close();
            CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
            NewPasswordOutcome res = DatabasePasswordService.ChangePassword(
                s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "", "secret2", encryptedFile: s.EncryptedFile);
            Assert.True(res.Succeeded, res.NotModelledDetail ?? res.ErrorDescription ?? res.Accepted.Detail);
            s.Close();
            candNewPwd = s.Snapshot();
        }
        NativeImageVerdict newPwdVerdict = NativeImageComparison.Compare(
            aceNewPwd,
            candNewPwd,
            D,
            options: new NativeImageInspectionOptions(Passwords: ["secret2"]));
        Assert.DoesNotContain(newPwdVerdict.Findings, f =>
            f.Code == "SchemaObjectOwnerMismatch"
            || (f.Code is "SchemaMissingAce" or "SchemaExtraAce" or "SchemaAceMultiplicityMismatch"
                && !f.Message.Contains("|U|", StringComparison.Ordinal)
                && !f.Message.Contains("|FK_U_T|", StringComparison.Ordinal)
                && !f.Message.Contains("|Q_T|", StringComparison.Ordinal)));
        Assert.Contains(newPwdVerdict.Notes, n => n.StartsWith("oracle: ace-newpassword-stale-owner-delta(0x", StringComparison.Ordinal));

        // 2. evidence/r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb (a68320f3ea.a1):
        //    pga0 (plain) -> pga2 (NewPassword "" -> "pwl") -> pga3 (Compact "pwl" -> "pwn") -> pga4 (Compact "pwn" -> "") -> pga5 (NewPassword "pwl" -> "").
        byte[] acePga0 = ReadQ64Handle("pga0");
        byte[] acePga2 = ReadQ64Handle("pga2");
        byte[] acePga3 = ReadQ64Handle("pga3");
        byte[] acePga4 = ReadQ64Handle("pga4");
        byte[] acePga5 = ReadQ64Handle("pga5");

        byte[] candPga2;
        using (var s = new EncryptedMemorySession((byte[])acePga0.Clone(), null))
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
            NewPasswordOutcome res = DatabasePasswordService.ChangePassword(
                s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "", "pwl", encryptedFile: s.EncryptedFile);
            Assert.True(res.Succeeded, res.NotModelledDetail ?? res.ErrorDescription ?? res.Accepted.Detail);
            s.Close();
            candPga2 = s.Snapshot();
        }
        NativeImageVerdict vPga2 = NativeImageComparison.Compare(acePga2, candPga2, D, options: new NativeImageInspectionOptions(Passwords: ["pwl"]));
        // Between pga0 and pga2, q64 also updates row (2, "b") -> (2, "b2") via held dynaset; verify zero schema/owner/ACE diffs!
        Assert.DoesNotContain(vPga2.Findings, f => f.View == StructuralView.CatalogAndSchema);
        Assert.Contains(vPga2.Notes, n => n.StartsWith("oracle: ace-newpassword-stale-owner-delta(0x", StringComparison.Ordinal));

        CompactResult candPga3 = DatabaseCompactor.Compact(
            acePga2,
            new CompactRequest(FileFormat.Ace2007, SourcePassword: "pwl", TargetPassword: "pwn", CreationDateBits: FixedTsBits),
            D);
        Assert.True(candPga3.Succeeded, candPga3.Detail);
        NativeImageVerdict vPga3 = NativeImageComparison.Compare(acePga3, candPga3.Image!, D, options: new NativeImageInspectionOptions(Passwords: ["pwn"]));
        Assert.True(vPga3.Status == ComparisonStatus.Matched, string.Join("; ", vPga3.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        CompactResult candPga4 = DatabaseCompactor.Compact(
            candPga3.Image!,
            new CompactRequest(FileFormat.Ace2007, SourcePassword: "pwn", ClearPassword: true, CreationDateBits: FixedTsBits),
            D);
        Assert.True(candPga4.Succeeded, candPga4.Detail);
        NativeImageVerdict vPga4 = NativeImageComparison.Compare(acePga4, candPga4.Image!, D);
        Assert.True(vPga4.Status == ComparisonStatus.Matched, string.Join("; ", vPga4.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));

        byte[] candPga5;
        using (var s = new EncryptedMemorySession((byte[])candPga2.Clone(), "pwl"))
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
            NewPasswordOutcome res = DatabasePasswordService.ChangePassword(
                s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "pwl", "", encryptedFile: s.EncryptedFile);
            Assert.True(res.Succeeded, res.NotModelledDetail ?? res.ErrorDescription ?? res.Accepted.Detail);
            s.Close();
            candPga5 = s.Snapshot();
        }
        NativeImageVerdict vPga5 = NativeImageComparison.Compare(acePga5, candPga5, D);
        Assert.DoesNotContain(vPga5.Findings, f => f.View == StructuralView.CatalogAndSchema);

        // 3. q64 pg256a -> pg256b (Ace2010 dbVersion140 NewPassword "" -> "pw14").
        byte[] acePg256a = ReadQ64Handle("pg256a");
        byte[] acePg256b = ReadQ64Handle("pg256b");
        byte[] candPg256b;
        using (var s = new EncryptedMemorySession((byte[])acePg256a.Clone(), null))
        {
            CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
            NewPasswordOutcome res = DatabasePasswordService.ChangePassword(
                s.Cache, s.Workspace, cat, s.Pages, D, readOnly: false, exclusiveSession: true, "", "pw14", encryptedFile: s.EncryptedFile);
            Assert.True(res.Succeeded, res.NotModelledDetail ?? res.ErrorDescription ?? res.Accepted.Detail);
            s.Close();
            candPg256b = s.Snapshot();
        }
        NativeImageVerdict vPg256b = NativeImageComparison.Compare(acePg256b, candPg256b, D, options: new NativeImageInspectionOptions(Passwords: ["pw14"]));
        Assert.True(vPg256b.Status == ComparisonStatus.Matched, string.Join("; ", vPg256b.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
    }

    [Fact]
    public void Stale_owner_delta_normalization_still_catches_single_row_and_MSysACEs_mutations()
    {
        byte[] acePga2 = ReadQ64Handle("pga2");
        byte[] clean = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);

        // Mutate MSysObjects[MSysObjects].Owner alone on clean image -> anchor invariant fails -> SchemaObjectOwnerMismatch!
        NativeImageReport cleanRep = NativeImageInspector.VerifyStandalone(clean, D);
        InspectedTable objTable = cleanRep.SystemTables.Single(t => t.Entry.Name == "MSysObjects");
        int nameIdx = objTable.Definition.Columns.ToList().FindIndex(c => c.Name == "Name");
        ColumnDescriptor ownerCol = objTable.Definition.Columns.Single(c => c.Name == "Owner");
        InspectedRow msysObjRow = objTable.Rows.Single(r => r.Values[nameIdx].Text == "MSysObjects");

        byte[] mutatedObj = (byte[])clean.Clone();
        FlipVariableFieldByte(mutatedObj, objTable.Definition, msysObjRow.Root, ownerCol, D);
        NativeImageVerdict mutObjVerdict = NativeImageComparison.Compare(clean, mutatedObj, D);
        Assert.Equal(ComparisonStatus.Mismatched, mutObjVerdict.Status);
        Assert.Contains(mutObjVerdict.Findings, f => f.Code == "SchemaObjectOwnerMismatch" && f.Path == "MSysObjects[MSysObjects].Owner");

        // Mutate MSysObjects[MSysDb].Owner on clean image while comparing against ACE pga2 -> still caught!
        InspectedRow msysDbRow = objTable.Rows.Single(r => r.Values[nameIdx].Text == "MSysDb");
        byte[] mutatedDb = (byte[])clean.Clone();
        FlipVariableFieldByte(mutatedDb, objTable.Definition, msysDbRow.Root, ownerCol, D);
        NativeImageVerdict mutDbVerdict = NativeImageComparison.Compare(acePga2, mutatedDb, D, options: new NativeImageInspectionOptions(Passwords: ["pwl"]));
        Assert.Contains(mutDbVerdict.Findings, f => f.Code == "SchemaObjectOwnerMismatch" && f.Path == "MSysObjects[MSysDb].Owner");

        // Gate 4 Finding 1: uniformly shifting ALL 4 post-MSysComplexColumns anchors on candidate against a CLEAN
        // oracle must NOT be normalized away — candidate stale-delta normalization is gated on oracle having it.
        byte[] allFourShifted = (byte[])clean.Clone();
        foreach (string anchorName in new[] { "MSysObjects", "MSysQueries", "MSysRelationships", "MSysDb" })
        {
            InspectedRow row = objTable.Rows.Single(r => r.Values[nameIdx].Text == anchorName);
            FlipVariableFieldByte(allFourShifted, objTable.Definition, row.Root, ownerCol, D);
        }
        NativeImageVerdict uniformShiftVerdict = NativeImageComparison.Compare(clean, allFourShifted, D);
        Assert.Equal(ComparisonStatus.Mismatched, uniformShiftVerdict.Status);
        Assert.DoesNotContain(uniformShiftVerdict.Notes, n => n.StartsWith("candidate: ace-newpassword-stale-owner-delta", StringComparison.Ordinal));
        foreach (string anchorName in new[] { "MSysObjects", "MSysQueries", "MSysRelationships", "MSysDb" })
        {
            Assert.Contains(uniformShiftVerdict.Findings, f => f.Code == "SchemaObjectOwnerMismatch" && f.Path == $"MSysObjects[{anchorName}].Owner");
        }
    }

    // -------------------------------------------------------------------------
    // 2. SyncEvent OS PID normalization (r-q2-cat-txn-lock 5ms & 25ms)
    // -------------------------------------------------------------------------

    [Fact]
    public void SyncEvent_PID_normalization_matches_different_PIDs_and_still_flags_thread_count_or_timing_diffs()
    {
        // Replay exact SyncEvent shapes from evidence/r-q2-cat-txn-lock/ex-race-suspend-opener-mid-open-5ms (61d6c69ba2.a1)
        // and ex-race-suspend-opener-mid-open-25ms (e9579020cf.a1), participant b:4.
        Assert.Equal(
            "a after 5 ms: 9 threads of process <pid> suspended",
            CallTraceComparison.NormalizeSyncEventPid("a after 5 ms: 9 threads of process 7292 suspended"));
        Assert.Equal(
            "a after 25 ms: 9 threads of process <pid> suspended",
            CallTraceComparison.NormalizeSyncEventPid("a after 25 ms: 9 threads of process 29912 suspended"));
        Assert.Equal(
            "a after 25 ms: 9 threads of process <pid> suspended, 1 not",
            CallTraceComparison.NormalizeSyncEventPid("a after 25 ms: 9 threads of process 25508 suspended, 1 not"));
        Assert.Equal(
            "a after 5 ms: process <pid> had already exited",
            CallTraceComparison.NormalizeSyncEventPid("a after 5 ms: process 7292 had already exited"));
        Assert.Equal(
            "a after 10 ms: process <pid> had already exited (code 0)",
            CallTraceComparison.NormalizeSyncEventPid("a after 10 ms: process 7292 had already exited (code 0)"));
        Assert.Equal(
            "a after 10 ms: TerminateProcess(<pid>) succeeded; exit observed with code 0xDEAD",
            CallTraceComparison.NormalizeSyncEventPid("a after 10 ms: TerminateProcess(7292) succeeded; exit observed with code 0xDEAD"));
        Assert.Equal(
            "a after 10 ms: kill refused: process <pid> is not this attempt's worker",
            CallTraceComparison.NormalizeSyncEventPid("a after 10 ms: kill refused: process 7292 is not this attempt's worker"));
        Assert.Equal(
            "a after 5 ms: not performed: ArgumentException: Process with an Id of <pid> is not running.",
            CallTraceComparison.NormalizeSyncEventPid("a after 5 ms: not performed: ArgumentException: Process with an Id of 12345 is not running."));

        // Different PIDs -> Matched via CallTraceComparison.Compare.
        Capture ora = MakeSyncCapture("a1", "suspend", "a after 25 ms: 9 threads of process 29912 suspended");
        Capture candSame = MakeSyncCapture("a2", "suspend", "a after 25 ms: 9 threads of process 25508 suspended");
        ComparisonRecord matched = CallTraceComparison.Compare("sync-case", "a1", ora, "a2", candSame, candidateModule: null);
        Assert.Equal(ComparisonStatus.Matched, matched.Status);

        // Different thread count -> still Mismatched!
        Capture candWrongThreads = MakeSyncCapture("a3", "suspend", "a after 25 ms: 8 threads of process 25508 suspended");
        ComparisonRecord threadDiff = CallTraceComparison.Compare("sync-case", "a1", ora, "a3", candWrongThreads, candidateModule: null);
        Assert.Equal(ComparisonStatus.Mismatched, threadDiff.Status);

        // Different delay -> still Mismatched!
        Capture candWrongDelay = MakeSyncCapture("a4", "suspend", "a after 5 ms: 9 threads of process 25508 suspended");
        ComparisonRecord delayDiff = CallTraceComparison.Compare("sync-case", "a1", ora, "a4", candWrongDelay, candidateModule: null);
        Assert.Equal(ComparisonStatus.Mismatched, delayDiff.Status);

        // Different failed count -> still Mismatched!
        Capture candFailed = MakeSyncCapture("a5", "suspend", "a after 25 ms: 9 threads of process 25508 suspended, 1 not");
        ComparisonRecord failDiff = CallTraceComparison.Compare("sync-case", "a1", ora, "a5", candFailed, candidateModule: null);
        Assert.Equal(ComparisonStatus.Mismatched, failDiff.Status);

        // Non-suspend/kill SyncEvent (e.g. signal) must NOT be altered.
        Capture sigA = MakeSyncCapture("s1", "signal", "a after 25 ms: 9 threads of process 29912 suspended");
        Capture sigB = MakeSyncCapture("s2", "signal", "a after 25 ms: 9 threads of process 25508 suspended");
        Assert.Equal(ComparisonStatus.Mismatched, CallTraceComparison.Compare("sync-case", "s1", sigA, "s2", sigB, candidateModule: null).Status);
    }

    // -------------------------------------------------------------------------
    // 3. ComplexAutoNumber (TDEF+28) parity (r-cplx-rebuild/create-cx-types)
    // -------------------------------------------------------------------------

    [Fact]
    public void ComplexAutoNumber_advances_monotonically_and_matches_sealed_ACE16_create_cx_types_MByte()
    {
        // evidence/r-cplx-rebuild/create-cx-types (187b06d254.a1):
        // CREATE TABLE MByte (ID COUNTER PK, Name TEXT(20)), append complex field V (ComplexByte),
        // INSERT ('p1'), INSERT ('p2') -> MByte.ComplexAutoNumber == 2, V values == [1, 2].
        byte[] aceCxTypes = LoadArtifactBySha("8c339477e43749d38aab9cac9837171ce904fc5fbeb485e98944154edfa13053");
        NativeImageReport aceRep = NativeImageInspector.VerifyStandalone(aceCxTypes, D);
        InspectedTable aceMByte = aceRep.UserTables.Single(t => t.Entry.Name == "MByte");
        Assert.Equal(2u, aceMByte.Definition.ComplexAutoNumber);

        byte[] empty = NewDatabaseSynthesizer.SynthesizeImage(NewDatabaseRequest.AccdbGeneral(FixedTs), D);
        byte[] candImg;
        using (var s = new EncryptedMemorySession(empty, null))
        {
            Assert.True(s.Writer().CreateTable(
                s.Workspace,
                new CreateTableRequest(
                    "MByte",
                    [new NewField("ID", NewFieldType.Counter), new NewField("Name", NewFieldType.Text, Size: 20)],
                    SchemaRoute.Sql,
                    [new NewIndex("PK_MByte", ["ID"], PrimaryKey: true)]),
                FixedTsBits,
                FixedTsBits).Succeeded);
            s.Close();

            Assert.True(s.Writer().AddField(
                s.Workspace,
                new AddFieldRequest("MByte", new NewField("V", NewFieldType.ComplexByte), SchemaRoute.Dao),
                FixedTsBits).Succeeded);
            s.Close();

            InsertMByteRow(s, "p1");
            InsertMByteRow(s, "p2");
            s.Close();
            candImg = s.Snapshot();
        }

        NativeImageReport candRep = NativeImageInspector.VerifyStandalone(candImg, D);
        Assert.True(candRep.IsValid, string.Join("; ", candRep.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        InspectedTable candMByte = candRep.UserTables.Single(t => t.Entry.Name == "MByte");
        Assert.Equal(aceMByte.Definition.ComplexAutoNumber, candMByte.Definition.ComplexAutoNumber);
        Assert.Equal(2u, candMByte.Definition.ComplexAutoNumber);
        Assert.Equal(2u, candMByte.Definition.AutoNumber);

        NativeImageVerdict verdict = NativeImageComparison.Compare(aceCxTypes, candImg, D);
        Assert.DoesNotContain(verdict.Findings, f => f.Code == "SchemaComplexAutoNumberMismatch");
    }

    private static void InsertMByteRow(EncryptedMemorySession s, string name)
    {
        CatalogSnapshot cat = CatalogBootstrap.Open(s.Cache, D, s.Pages, out _, readProperties: true)!;
        CatalogEntry entry = cat.Entries.Single(e => string.Equals(e.Name, "MByte", StringComparison.OrdinalIgnoreCase));
        TableDefSegmentView view = TableDefSegmentView.Open((uint)entry.Id, pg =>
        {
            using PagePin? p = s.Cache.Pin(pg).Pin;
            return p?.Bytes.ToArray();
        }, D, (int)s.Pages, out _)!;
        TableDefinition def = TableDefDecoder.Decode(view, (uint)entry.Id, D, out _)!;
        var source = new PageSource(s.Cache, overlay: null);
        PropertyBlob? props = entry.Properties is { Length: > 0 } raw ? PropertyBlob.Read(raw, out _) : null;
        using MutationSemantics sem = MutationSemantics.Compile(entry.Name, def, props, NoRules.Instance, D.IndexDescriptor);
        var ctx = new TableEditContext(sem, new StoredUniqueProbe(s.Cache, D, def, s.Pages), 1033, hasRelationships: false, new TableFootprints(s.Cache, D, def, s.Pages));
        using TableCursor cursor = TableCursor.Open(source, D, def, s.Pages, 0, out _)!;
        using var frame = new EditFrame(ctx, cursor, s.Workspace);
        Assert.True(frame.AddNew().Succeeded);
        ColumnDescriptor nameCol = def.Columns.Single(c => c.Name == "Name");
        Assert.True(frame.AssignNative(nameCol, new NativeValue(NativeKind.Text) { Text = name }).Succeeded);
        UpdateOutcome upd = frame.Update();
        Assert.True(upd.Succeeded, upd.Detail ?? upd.Error?.ToString());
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

    private static Capture MakeSyncCapture(string attemptId, string kind, string name) => new()
    {
        AttemptId = attemptId,
        WorkerGeneration = 1,
        QuestionKey = "qk1-sync-test",
        Execution = "ReturnedSuccess",
        Artifacts = [],
        CaptureErrors = [],
        Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
            with
        { AttemptDirectory = @"C:\runs\" + attemptId },
        Events =
        [
            new SyncEvent
            {
                Seq = 1,
                ProgramPath = "4",
                Kind = kind,
                Name = name,
                AtUtc = DateTimeOffset.UtcNow,
            },
        ],
    };

    private sealed class NoRules : IMutationRuleBinder
    {
        public static NoRules Instance { get; } = new();
        public IFieldDefault? BindDefault(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindFieldRule(TableDefinition table, ColumnDescriptor column, string text, out string? notAdmitted) { notAdmitted = null; return null; }
        public IMutationRule? BindTableRule(TableDefinition table, string text, out string? notAdmitted) { notAdmitted = null; return null; }
    }

    private sealed class EncryptedMemorySession : IPublicationTarget, IDisposable
    {
        private readonly MemoryDatabaseFile _mem;
        public EncryptedDatabaseFile EncryptedFile { get; }
        public PageCache Cache { get; }
        public TransactionCoordinator Workspace { get; }
        public ulong Pages { get; private set; }

        public EncryptedMemorySession(byte[] image, string? password)
        {
            IFormatPageCipher cipher = IdentityFormatPageCipher.Instance;
            if (password is { Length: > 0 })
            {
                Assert.True(DatabaseProtection.TryAuthenticate(image.AsSpan(0, D.PageSize), password, out _, out cipher, out string? fail, D), fail);
            }
            _mem = new MemoryDatabaseFile([.. image], D.PageSize);
            EncryptedFile = new EncryptedDatabaseFile(_mem, _mem, D.PageSize, cipher);
            Cache = new PageCache(EncryptedFile, _mem.Incarnation, D.PageSize, 256);
            Pages = _mem.PageCount;
            Workspace = new TransactionCoordinator(new LockerId(1)) { Publisher = this, Clock = static () => TimeSpan.Zero };
        }

        public IPositionedFile? Writable(PageCache cache, IReadOnlyCollection<ulong> pages, out string? failure)
        {
            failure = null;
            return EncryptedFile;
        }

        public SchemaWriter Writer()
        {
            Pages = Math.Max(Pages, Math.Max(_mem.PageCount, Cache.KnownExtentPages));
            CatalogSnapshot cat = CatalogBootstrap.Open(Cache, D, Pages, out CatalogFailure? fail, readProperties: true)!;
            Assert.True(cat is not null, fail?.Detail);
            return new SchemaWriter(Cache, D, cat, Pages, NewDatabaseRequest.GeneralSort);
        }

        public void Close()
        {
            if (Workspace.NeedsCloseCommit(Cache))
            {
                Assert.Equal(MutationOpen.None, Workspace.PublishCloseCommit(Cache).Open);
            }
            Pages = Math.Max(Pages, Math.Max(_mem.PageCount, Cache.KnownExtentPages));
        }

        public byte[] Snapshot() => _mem.Snapshot();

        public void Dispose() => _mem.Dispose();
    }
}
