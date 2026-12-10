using System.Security.Cryptography;
using System.Text.Json;
using CalcDb.Evidence;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 46 Track B (<c>R-ENC-1</c>, <c>R-CAT-1</c>) Format unit &amp; oracle-image tests:
/// <list type="bullet">
/// <item><c>database-newpassword-and-encryption-accdb-mdb</c> (<c>a68320f3ea.a1</c>): Jet 4 MDB masked header passwords
/// (<c>NewPassword</c> set/change/clear), <c>Option=66 dbEncrypt</c> RC4 page cipher, and ACE 12/14 ACCDB Agile
/// (<c>03 01</c>, <c>0x299</c> Office 2006 XML descriptor, AES-256-CBC / SHA-512 <c>spinCount="100000"</c> page cipher).</item>
/// <item><c>ddl-fieldnamepair-and-indexshape-remaining-accdb-mdb</c> (<c>7569501987.a1</c>): exact remaining
/// field-name &amp; constraint-name collision rules under <c>0x0809</c>, <c>0x0427</c>, <c>0x0405</c>, <c>0x0407</c>,
/// <c>0x041D</c>, and <c>0x040A</c>.</item>
/// </list>
/// </summary>
public sealed class DatabaseProtectionTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    private static byte[] ReadEncHandle(string handle)
    {
        string path = Path.Combine(
            NativeFixtureTests.Evidence(),
            "r-q64-ready-gate",
            "database-newpassword-and-encryption-accdb-mdb",
            "r-q64-ready-gate.database-newpassword-and-encryption-accdb-mdb.a68320f3ea.a1.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (JsonElement ev in doc.RootElement.GetProperty("capture").GetProperty("events").EnumerateArray())
        {
            if (ev.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.GetString() == "read"
                && ev.TryGetProperty("handle", out JsonElement h) && h.ValueKind == JsonValueKind.String && h.GetString() == handle
                && ev.TryGetProperty("bytes", out JsonElement hex))
            {
                byte[] bytes = Convert.FromHexString(hex.GetString()!);
                Assert.Equal(ev.GetProperty("bytesSha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
                return bytes;
            }
        }
        throw new InvalidOperationException($"Handle '{handle}' not found in a68320f3ea.a1.json");
    }

    [Fact]
    public void Oracle_Jet4_Mdb_protection_handles_inspect_and_decrypt_pages()
    {
        // a68320f3ea.a1: pgm0 (plain), pgm1 ("pw-a"), pgm2 ("pw-b"), pgm3 (cleared), pgm4 (Option=66 + "pw66").
        byte[] pgm0 = ReadEncHandle("pgm0");
        DatabaseProtectionInfo info0 = DatabaseProtection.Inspect(pgm0, D)!;
        Assert.Equal(DatabaseProtectionKind.None, info0.Kind);
        Assert.False(info0.RequiresPassword);

        foreach ((string handle, string pwd) in new[] { ("pgm1", "pw-a"), ("pgm2", "pw-b") })
        {
            byte[] img = ReadEncHandle(handle);
            DatabaseProtectionInfo info = DatabaseProtection.Inspect(img, D)!;
            Assert.Equal(DatabaseProtectionKind.Jet4PasswordOnly, info.Kind);
            Assert.Equal(pwd, info.Jet4Password);
            Assert.True(DatabaseProtection.TryAuthenticate(img, pwd, out _, out IFormatPageCipher cipher, out _, D));
            Assert.IsType<IdentityFormatPageCipher>(cipher);
            Assert.False(DatabaseProtection.TryAuthenticate(img, pwd.ToUpperInvariant(), out _, out _, out _, D));
            Assert.False(DatabaseProtection.TryAuthenticate(img, "", out _, out _, out _, D));
            Assert.False(DatabaseProtection.TryAuthenticate(img, null, out _, out _, out _, D));
        }

        byte[] pgm3 = ReadEncHandle("pgm3");
        DatabaseProtectionInfo info3 = DatabaseProtection.Inspect(pgm3, D)!;
        Assert.Equal(DatabaseProtectionKind.None, info3.Kind);

        byte[] pgm4 = ReadEncHandle("pgm4");
        DatabaseProtectionInfo info4 = DatabaseProtection.Inspect(pgm4, D)!;
        Assert.Equal(DatabaseProtectionKind.Jet4Encrypted, info4.Kind);
        Assert.Equal("pw66", info4.Jet4Password);
        Assert.True(DatabaseProtection.TryAuthenticate(pgm4, "pw66", out _, out IFormatPageCipher rc4, out _, D));
        Assert.IsType<Jet4Rc4PageCipher>(rc4);
        Assert.False(DatabaseProtection.TryAuthenticate(pgm4, "wrong", out _, out _, out _, D));

        // Decrypt page 2 (MSysObjects TDEF: page type 0x02, marker 0x01) and page 1 (0x01).
        byte[] plainPage2 = new byte[D.PageSize];
        rc4.Decode(2, pgm4.AsSpan(2 * D.PageSize, D.PageSize), plainPage2);
        Assert.Equal(0x02, plainPage2[0]);
        Assert.Equal(0x01, plainPage2[1]);
    }

    [Theory]
    [InlineData("pga2", "pwl", false)]
    [InlineData("pga3", "pwn", false)]
    [InlineData("pg256b", "pw14", false)]
    [InlineData("pga4", null, true)]
    [InlineData("pga5", null, true)]
    public void Oracle_Accdb_Agile_handles_authenticate_preserve_03_01_and_decrypt_page2(
        string handle,
        string? expectedPassword,
        bool cleared)
    {
        byte[] img = ReadEncHandle(handle);
        DatabaseProtectionInfo info = DatabaseProtection.Inspect(img, D)!;
        Assert.True(info.Profile.IsAce);
        Assert.Equal(3u, D.Header.Version.Read(img));
        Assert.Equal((byte)0x01, img[D.Header.Version.Offset + 1]);

        if (cleared)
        {
            Assert.Equal(DatabaseProtectionKind.None, info.Kind);
            Assert.True(DatabaseProtection.TryAuthenticate(img, null, out _, out IFormatPageCipher cipher, out _, D));
            Assert.IsType<IdentityFormatPageCipher>(cipher);
            Assert.Equal((byte)0x02, img[2 * D.PageSize]);
            Assert.Equal((byte)0x01, img[2 * D.PageSize + 1]);
            return;
        }

        Assert.Equal(DatabaseProtectionKind.AccdbAgileEncrypted, info.Kind);
        Assert.NotNull(info.Agile);
        Assert.Equal(DatabaseProtection.AgileVersionMajor, info.Agile.VersionMajor);
        Assert.Equal(DatabaseProtection.AgileVersionMinor, info.Agile.VersionMinor);
        Assert.Equal(DatabaseProtection.AgileFlags, info.Agile.Flags);
        Assert.Equal(DatabaseProtection.AgileSpinCount, info.Agile.SpinCount);

        Assert.False(DatabaseProtection.TryAuthenticate(img, null, out _, out _, out _, D));
        Assert.False(DatabaseProtection.TryAuthenticate(img, "", out _, out _, out _, D));
        Assert.False(DatabaseProtection.TryAuthenticate(img, expectedPassword!.ToUpperInvariant(), out _, out _, out _, D));
        Assert.True(DatabaseProtection.TryAuthenticate(img, expectedPassword, out _, out IFormatPageCipher aesCipher, out _, D));
        Assert.IsType<AccdbAgilePageCipher>(aesCipher);

        byte[] plainPage2 = new byte[D.PageSize];
        aesCipher.Decode(2, img.AsSpan(2 * D.PageSize, D.PageSize), plainPage2);
        Assert.Equal(0x02, plainPage2[0]);
        Assert.Equal(0x01, plainPage2[1]);

        byte[] reencoded = new byte[D.PageSize];
        aesCipher.Encode(2, plainPage2, reencoded);
        Assert.True(reencoded.AsSpan().SequenceEqual(img.AsSpan(2 * D.PageSize, D.PageSize)));
    }

    [Fact]
    public void Jet4_and_Accdb_protection_synthesis_roundtrips_and_validates_passwords()
    {
        Assert.True(DatabaseProtection.IsValidNewPassword(""));
        Assert.True(DatabaseProtection.IsValidNewPassword(new string('x', 20)));
        Assert.False(DatabaseProtection.IsValidNewPassword(new string('x', 21)));
        Assert.False(DatabaseProtection.IsValidNewPassword("pw;bad"));
        Assert.False(DatabaseProtection.IsValidNewPassword("pw\0bad"));
        Assert.False(DatabaseProtection.IsValidNewPassword(null));

        // Jet 4 MDB RC4 + password header synthesis + clear roundtrip
        byte[] mdb = ArtifactStore.ForRepository(Path.GetDirectoryName(NativeFixtureTests.Evidence())!)
            .ReadAll("99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4");
        byte[] encKey = [0x12, 0x34, 0x56, 0x78];
        Span<byte> sid = stackalloc byte[2];
        DatabaseProtection.ApplyJet4HeaderProtection(mdb.AsSpan(0, D.PageSize), "pw-jet4", encKey, D, sid);
        Assert.True(DatabaseProtection.TryAuthenticate(mdb, "pw-jet4", out DatabaseProtectionInfo? mdbInfo, out IFormatPageCipher mdbCipher, out _, D));
        Assert.Equal(DatabaseProtectionKind.Jet4Encrypted, mdbInfo!.Kind);
        byte[] pagePlain = mdb.AsSpan(2 * D.PageSize, D.PageSize).ToArray();
        byte[] pageCiphered = new byte[D.PageSize];
        byte[] pageDecrypted = new byte[D.PageSize];
        mdbCipher.Encode(2, pagePlain, pageCiphered);
        Assert.False(pageCiphered.SequenceEqual(pagePlain));
        mdbCipher.Decode(2, pageCiphered, pageDecrypted);
        Assert.True(pageDecrypted.SequenceEqual(pagePlain));

        DatabaseProtection.ApplyJet4HeaderProtection(mdb.AsSpan(0, D.PageSize), "", ReadOnlySpan<byte>.Empty, D, sid);
        Assert.Equal(DatabaseProtectionKind.None, DatabaseProtection.Inspect(mdb, D)!.Kind);

        // ACCDB Agile synthesis + clear roundtrip
        byte[] accdb = ArtifactStore.ForRepository(Path.GetDirectoryName(NativeFixtureTests.Evidence())!)
            .ReadAll("ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8");
        var material = new AgileEncryptionMaterial(
            [0xA1, 0xB2, 0xC3, 0xD4],
            Enumerable.Range(1, 16).Select(i => (byte)i).ToArray(),
            Enumerable.Range(21, 16).Select(i => (byte)i).ToArray(),
            Enumerable.Range(41, 16).Select(i => (byte)i).ToArray(),
            Enumerable.Range(61, 32).Select(i => (byte)i).ToArray());
        IFormatPageCipher agileCipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(accdb.AsSpan(0, D.PageSize), "Secret&20!", D, material);
        Assert.True(DatabaseProtection.TryAuthenticate(accdb, "Secret&20!", out DatabaseProtectionInfo? accInfo, out IFormatPageCipher authCipher, out _, D));
        Assert.Equal(DatabaseProtectionKind.AccdbAgileEncrypted, accInfo!.Kind);
        byte[] accPlain2 = accdb.AsSpan(2 * D.PageSize, D.PageSize).ToArray();
        byte[] accEnc2 = new byte[D.PageSize];
        byte[] accDec2 = new byte[D.PageSize];
        agileCipher.Encode(2, accPlain2, accEnc2);
        Assert.False(accEnc2.SequenceEqual(accPlain2));
        authCipher.Decode(2, accEnc2, accDec2);
        Assert.True(accDec2.SequenceEqual(accPlain2));

        IFormatPageCipher clearedCipher = DatabaseProtection.ApplyAccdbAgileHeaderProtection(accdb.AsSpan(0, D.PageSize), "", D);
        Assert.IsType<IdentityFormatPageCipher>(clearedCipher);
        Assert.Equal(DatabaseProtectionKind.None, DatabaseProtection.Inspect(accdb, D)!.Kind);
        Assert.Equal(3u, D.Header.Version.Read(accdb));
        Assert.Equal((byte)0x01, accdb[D.Header.Version.Offset + 1]);
    }

    [Theory]
    // 0x0809 UK English (7569501987.a1 calls 12-21)
    [InlineData(2057, "Aa", "aA", FieldNameClash.Duplicate)]
    [InlineData(2057, "ae", "\u00E6", FieldNameClash.Duplicate)]
    [InlineData(2057, "ss", "\u00DF", FieldNameClash.Duplicate)]
    [InlineData(2057, "F\u00E9", "Fe\u0301", FieldNameClash.Duplicate)]
    [InlineData(2057, "e", "\u00E9", FieldNameClash.None)]
    [InlineData(2057, "F\u00E9", "f\u00E9", FieldNameClash.Undecided)]
    // 0x0427 Lithuanian (calls 28-41)
    [InlineData(1063, "i", "y", FieldNameClash.None)]
    [InlineData(1063, "a", "\u0105", FieldNameClash.None)]
    [InlineData(1063, "c", "\u010D", FieldNameClash.None)]
    [InlineData(1063, "e", "\u0119", FieldNameClash.None)]
    [InlineData(1063, "e", "\u0117", FieldNameClash.None)]
    [InlineData(1063, "s", "\u0161", FieldNameClash.None)]
    [InlineData(1063, "u", "\u0173", FieldNameClash.None)]
    [InlineData(1063, "u", "\u016B", FieldNameClash.None)]
    [InlineData(1063, "z", "\u017E", FieldNameClash.None)]
    [InlineData(1063, "y", "Y", FieldNameClash.Duplicate)]
    [InlineData(1063, "a", "\u00E1", FieldNameClash.Undecided)]
    [InlineData(1063, "a", "\u012F", FieldNameClash.Undecided)]
    // 0x0405 Czech (calls 48-62)
    [InlineData(1029, "ch", "CH", FieldNameClash.Duplicate)]
    [InlineData(1029, "ss", "\u00DF", FieldNameClash.Duplicate)]
    [InlineData(1029, "c", "\u010D", FieldNameClash.None)]
    [InlineData(1029, "r", "\u0159", FieldNameClash.None)]
    [InlineData(1029, "s", "\u0161", FieldNameClash.None)]
    [InlineData(1029, "z", "\u017E", FieldNameClash.None)]
    [InlineData(1029, "u", "\u016F", FieldNameClash.None)]
    [InlineData(1029, "e", "\u011B", FieldNameClash.None)]
    [InlineData(1029, "d", "\u010F", FieldNameClash.None)]
    [InlineData(1029, "t", "\u0165", FieldNameClash.None)]
    [InlineData(1029, "n", "\u0148", FieldNameClash.None)]
    // 0x0407 German (calls 69-77)
    [InlineData(1031, "o", "\u00F6", FieldNameClash.None)]
    [InlineData(1031, "oe", "\u00F6", FieldNameClash.None)]
    [InlineData(1031, "u", "\u00FC", FieldNameClash.None)]
    [InlineData(1031, "ue", "\u00FC", FieldNameClash.None)]
    [InlineData(1031, "ae", "\u00C6", FieldNameClash.Duplicate)]
    // 0x041D Swedish (calls 84-93)
    [InlineData(1053, "v", "w", FieldNameClash.None)]
    [InlineData(1053, "a", "\u00E5", FieldNameClash.None)]
    [InlineData(1053, "a", "\u00E4", FieldNameClash.None)]
    [InlineData(1053, "o", "\u00F6", FieldNameClash.None)]
    [InlineData(1053, "y", "\u00FC", FieldNameClash.None)]
    [InlineData(1053, "ae", "\u00E6", FieldNameClash.Duplicate)]
    // 0x040A Spanish (calls 100-103)
    [InlineData(1034, "n", "\u00F1", FieldNameClash.None)]
    [InlineData(1034, "ll", "LL", FieldNameClash.Duplicate)]
    [InlineData(1034, "ch", "CH", FieldNameClash.Duplicate)]
    // 0x0414 Norwegian (r-q67-ready-gate ed7353154e.a1)
    [InlineData(1044, "a", "A", FieldNameClash.Duplicate)]
    [InlineData(1044, "a", "a ", FieldNameClash.Undecided)]
    [InlineData(1044, "\u00E6", "\u00F8", FieldNameClash.Undecided)]
    public void FieldNameComparison_matches_remaining_r_q64_locale_records(
        ushort lcid,
        string first,
        string second,
        FieldNameClash expected)
    {
        var order = new TextSortOrder(lcid, 0, 0);
        FieldNameClash actual = FieldNameComparison.FieldNameClashOf([first], second, order, out string? undecided);
        Assert.Equal(expected, actual);
        if (expected == FieldNameClash.Undecided)
        {
            Assert.NotNull(undecided);
        }
        else
        {
            Assert.Null(undecided);
        }
    }

    [Fact]
    public void ConstraintNameLookupClashOf_handles_0x0809_ASCII_and_keeps_non_ASCII_undecided()
    {
        var uk = new TextSortOrder(2057, 0, 0);
        Assert.Equal(FieldNameClash.Duplicate, FieldNameComparison.ConstraintNameLookupClashOf("PK_Uk", "pk_uk", uk, out _));
        Assert.Equal(FieldNameClash.None, FieldNameComparison.ConstraintNameLookupClashOf("PK_A", "PK_B", uk, out _));
        Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.ConstraintNameLookupClashOf("ae", "\u00E6", uk, out _));
    }

    [Fact]
    public void FieldNameComparison_turkish_1055_allows_non_i_case_folds_and_keeps_i_case_folds_undecided()
    {
        // BUG-CRB-134 (per-index Turkish 1055/0 'i'/'I' check in FieldNameComparison; extra-locale base rule in r-q60
        // locale-v256-and-extra-locales-accdb 6466730798.a1 / r-q61 b3dde04c73.a1): ASCII pairs whose differing positions do not involve 'i'/'I'
        // resolve deterministically as Duplicate instead of failing undecided.
        var turkish = new TextSortOrder(1055, 0, 0);
        Assert.Equal(FieldNameClash.Duplicate, FieldNameComparison.FieldNameLookupClashOf("Id", "ID", turkish, out string? u1));
        Assert.Null(u1);
        Assert.Equal(FieldNameClash.Duplicate, FieldNameComparison.FieldNameLookupClashOf("Price", "price", turkish, out string? u2));
        Assert.Null(u2);
        Assert.Equal(FieldNameClash.Duplicate, FieldNameComparison.ConstraintNameLookupClashOf("PK_Item", "pk_Item", turkish, out string? u3));
        Assert.Null(u3);

        // Pairs folding 'i' <-> 'I' stay Undecided under Turkish 1055/0.
        Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.FieldNameLookupClashOf("id", "ID", turkish, out string? u4));
        Assert.NotNull(u4);
        Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.FieldNameLookupClashOf("Title", "TITLE", turkish, out string? u5));
        Assert.NotNull(u5);
    }

    [Fact]
    public void FieldNameComparison_returns_Undecided_for_surrogates_without_throwing()
    {
        var general = new TextSortOrder(1033, 0, 1);
        var generalLegacy = new TextSortOrder(1033, 0, 0);
        var german = new TextSortOrder(1031, 0, 0);
        var uk = new TextSortOrder(2057, 0, 0);

        string loneSurrogate = "a\uD800";
        string differentLone = "b\uD800";
        string validPair = "a\uD83D\uDE00";
        string differentPair = "a\uD83D\uDE01";

        foreach (TextSortOrder order in new[] { general, generalLegacy, german, uk })
        {
            Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.FieldNameClashOf([loneSurrogate], differentLone, order, out string? uLone));
            Assert.NotNull(uLone);
            Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.FieldNameClashOf([validPair], differentPair, order, out string? uPair));
            Assert.NotNull(uPair);
            Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.ConstraintNameLookupClashOf(loneSurrogate, differentLone, order, out string? uConLone));
            Assert.NotNull(uConLone);
            Assert.Equal(FieldNameClash.Undecided, FieldNameComparison.ConstraintNameLookupClashOf(validPair, differentPair, order, out string? uConPair));
            Assert.NotNull(uConPair);
        }

        // Exact UTF-16 match still resolves to Duplicate before normalization.
        Assert.Equal(FieldNameClash.Duplicate, FieldNameComparison.FieldNameClashOf([loneSurrogate], loneSurrogate, general, out _));
        Assert.Equal(FieldNameClash.Duplicate, FieldNameComparison.ConstraintNameLookupClashOf(validPair, validPair, uk, out _));
    }

    [Fact]
    public void ReadJet4Password_treats_leading_nul_with_trailing_slack_as_unprotected()
    {
        byte[] mdb = ArtifactStore.ForRepository(Path.GetDirectoryName(NativeFixtureTests.Evidence())!)
            .ReadAll("99da59149c57559b5658a9a08625236a936808d2be0ead100da977bd3716bdb4");
        Span<byte> sid = stackalloc byte[2];
        DatabaseProtection.ApplyJet4HeaderProtection(mdb.AsSpan(0, D.PageSize), "", ReadOnlySpan<byte>.Empty, D, sid);

        // Write non-zero slack bytes past a leading UTF-16LE NUL in the Jet 4 masked header password slot.
        byte[] decoded = HeaderMask.Decode(mdb.AsSpan(0, D.PageSize), D);
        decoded[DatabaseHeaderEncoder.PasswordOffset + 2] ^= 0x41;
        decoded[DatabaseHeaderEncoder.PasswordOffset + 4] ^= 0x42;
        byte[] reencoded = HeaderMask.Encode(decoded, D);
        reencoded.CopyTo(mdb, 0);

        DatabaseProtectionInfo? info = DatabaseProtection.Inspect(mdb, D);
        Assert.NotNull(info);
        Assert.Equal(DatabaseProtectionKind.None, info.Kind);
        Assert.False(info.RequiresPassword);
        Assert.True(DatabaseProtection.TryAuthenticate(mdb, null, out _, out IFormatPageCipher cipher, out string? fail, D), fail);
        Assert.IsType<IdentityFormatPageCipher>(cipher);
    }
}
