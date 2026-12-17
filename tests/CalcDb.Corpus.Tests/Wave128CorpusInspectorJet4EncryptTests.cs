using CalcDb.Catalog;
using CalcDb.Evidence;
using CalcDb.Format;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 128 Track 2 regression tests for <c>BUG-CRB-022</c> item 1 (<c>II-15 §14</c>, <c>R-ENC-1</c>):
/// passwordless Jet 4 <c>dbEncrypt</c> (<c>Option=66</c>, <see cref="DatabaseProtectionKind.Jet4Encrypted"/> with
/// <c>RequiresPassword == false</c>) decrypts pages <c>1..pageCount-1</c> with <c>suppliedPassword: null</c> in
/// <see cref="NativeImageInspector.VerifyStandalone"/> even when <see cref="NativeImageInspectionOptions.Passwords"/>
/// is null, empty, or <c>[""]</c>, while password-protected <c>Jet4Encrypted</c> continues to require its password.
/// </summary>
public sealed class Wave128CorpusInspectorJet4EncryptTests
{
    private const string Ado1bMdbSha = "4a447e7517e51e0ed2b734fd8a20d32ab22e83f427667a4f0e8fb2ff0b544bf7";

    private static readonly ArtifactStore Store = FindStore();

    private static ArtifactStore FindStore()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return ArtifactStore.ForRepository(dir);
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public void VerifyStandalone_decrypts_passwordless_Jet4Encrypted_mdb_across_all_4_views_without_passwords()
    {
        byte[] plainMdb = Store.ReadAll(Ado1bMdbSha);
        ulong creationDateBits = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc).ToOADate());

        CompactResult compacted = DatabaseCompactor.Compact(
            plainMdb,
            new CompactRequest(FileFormat.Jet4, CreationDateBits: creationDateBits, EncryptJet4: true));
        Assert.True(compacted.Succeeded, compacted.Detail);
        byte[] encryptedMdb = compacted.Image!;

        DatabaseProtectionInfo? prot = DatabaseProtection.Inspect(encryptedMdb.AsSpan(0, FormatDescriptor.Jet4Family.PageSize), FormatDescriptor.Jet4Family);
        Assert.NotNull(prot);
        Assert.Equal(DatabaseProtectionKind.Jet4Encrypted, prot!.Kind);
        Assert.False(prot.RequiresPassword);

        // Null options (Passwords == null), empty Passwords ([]), and [""] must all authenticate and pass all 4 views.
        NativeImageInspectionOptions?[] optionVariants =
        [
            null,
            NativeImageInspectionOptions.Default with { Passwords = [] },
            NativeImageInspectionOptions.Default with { Passwords = [""] },
            NativeImageInspectionOptions.Strict,
        ];
        foreach (NativeImageInspectionOptions? opts in optionVariants)
        {
            NativeImageReport report = NativeImageInspector.VerifyStandalone(encryptedMdb, FormatDescriptor.Jet4Family, opts);
            Assert.True(report.IsValid, string.Join("; ", report.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
            Assert.Empty(report.Findings);
            Assert.Contains("decrypted-image (Jet4Encrypted)", report.Notes);
            Assert.NotEmpty(report.UserTables);
            Assert.Contains(report.UserTables, t => t.Rows.Count > 0);
        }

        // Structural comparison between the plaintext MDB and the passwordless Jet4Encrypted MDB must match.
        NativeImageVerdict verdict = NativeImageComparison.Compare(plainMdb, encryptedMdb, FormatDescriptor.Jet4Family);
        Assert.Equal(ComparisonStatus.Matched, verdict.Status);
        Assert.Empty(verdict.Findings);
    }

    [Fact]
    public void VerifyStandalone_password_protected_Jet4Encrypted_still_requires_matching_password()
    {
        byte[] plainMdb = Store.ReadAll(Ado1bMdbSha);
        ulong creationDateBits = BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc).ToOADate());

        CompactResult compacted = DatabaseCompactor.Compact(
            plainMdb,
            new CompactRequest(FileFormat.Jet4, CreationDateBits: creationDateBits, TargetPassword: "wave128pw", EncryptJet4: true));
        Assert.True(compacted.Succeeded, compacted.Detail);
        byte[] protectedMdb = compacted.Image!;

        DatabaseProtectionInfo? prot = DatabaseProtection.Inspect(protectedMdb.AsSpan(0, FormatDescriptor.Jet4Family.PageSize), FormatDescriptor.Jet4Family);
        Assert.NotNull(prot);
        Assert.Equal(DatabaseProtectionKind.Jet4Encrypted, prot!.Kind);
        Assert.True(prot.RequiresPassword);

        // Without password or with wrong password: stays Unresolved NotModelled.Encryption.
        NativeImageReport withoutPwd = NativeImageInspector.VerifyStandalone(protectedMdb, FormatDescriptor.Jet4Family);
        Assert.False(withoutPwd.IsValid);
        Assert.Contains(withoutPwd.Findings, f => f.Code == "NotModelled.Encryption" && f.Severity == StructuralSeverity.Unresolved);

        NativeImageReport wrongPwd = NativeImageInspector.VerifyStandalone(
            protectedMdb,
            FormatDescriptor.Jet4Family,
            NativeImageInspectionOptions.Default with { Passwords = ["", "wrongpw"] });
        Assert.False(wrongPwd.IsValid);
        Assert.Contains(wrongPwd.Findings, f => f.Code == "NotModelled.Encryption" && f.Severity == StructuralSeverity.Unresolved);

        // With matching password: decrypts cleanly and passes all 4 views.
        NativeImageReport rightPwd = NativeImageInspector.VerifyStandalone(
            protectedMdb,
            FormatDescriptor.Jet4Family,
            NativeImageInspectionOptions.Default with { Passwords = ["", "wave128pw"] });
        Assert.True(rightPwd.IsValid, string.Join("; ", rightPwd.Findings.Select(f => $"{f.Code}@{f.Path}: {f.Message}")));
        Assert.Contains("decrypted-image (Jet4Encrypted)", rightPwd.Notes);
    }
}
