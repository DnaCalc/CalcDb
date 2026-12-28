using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace CalcDb.Format;

/// <summary>
/// Protection mode detected on page 0 of an Access database (<c>R-ENC-1 ENC-PROFILE</c>, II-14 §13).
/// </summary>
public enum DatabaseProtectionKind : byte
{
    /// <summary>Unencrypted plaintext pages with empty header password.</summary>
    None = 0,

    /// <summary>Jet 4 MDB carrying a non-empty masked header password at <c>[0x42..0x6A)</c> and zero encoding key (pages 1..N are plaintext).</summary>
    Jet4PasswordOnly,

    /// <summary>Jet 4 MDB with non-zero 4-byte encoding key at decoded <c>[0x3E..0x42)</c> (<c>dbEncrypt</c>, RC4 per page 1..N; optional header password).</summary>
    Jet4Encrypted,

    /// <summary>ACE 12/14 ACCDB with Office 2006 Agile XML encryption descriptor at <c>0x299</c> (AES-CBC-256 / SHA-512 per page 1..N).</summary>
    AccdbAgileEncrypted,

    /// <summary>Recognized header carrying an unsupported or malformed encryption provider/descriptor.</summary>
    UnsupportedProvider,
}

/// <summary>
/// Explicit cryptographic material for ACE Agile encryption (<c>AES-256-CBC / SHA-512 / spinCount=100000</c>),
/// injectable for deterministic byte-exact replay tests.
/// </summary>
public sealed record AgileEncryptionMaterial(
    byte[] EncodingKey,
    byte[] KeyDataSalt,
    byte[] VerifierSalt,
    byte[] VerifierHashInput,
    byte[] DocumentKey)
{
    public static AgileEncryptionMaterial CreateRandom()
    {
        byte[] encodingKey = new byte[4];
        do
        {
            RandomNumberGenerator.Fill(encodingKey);
        }
        while (encodingKey[0] == 0 && encodingKey[1] == 0 && encodingKey[2] == 0 && encodingKey[3] == 0);

        byte[] keyDataSalt = new byte[16];
        byte[] verifierSalt = new byte[16];
        byte[] verifierHashInput = new byte[16];
        byte[] docKey = new byte[32];
        RandomNumberGenerator.Fill(keyDataSalt);
        RandomNumberGenerator.Fill(verifierSalt);
        RandomNumberGenerator.Fill(verifierHashInput);
        RandomNumberGenerator.Fill(docKey);
        return new AgileEncryptionMaterial(encodingKey, keyDataSalt, verifierSalt, verifierHashInput, docKey);
    }

    internal void Validate()
    {
        if (EncodingKey.Length != 4 || (EncodingKey[0] == 0 && EncodingKey[1] == 0 && EncodingKey[2] == 0 && EncodingKey[3] == 0))
            throw new ArgumentException("EncodingKey must be 4 non-zero bytes.", nameof(EncodingKey));
        if (KeyDataSalt.Length != 16) throw new ArgumentException("KeyDataSalt must be 16 bytes.", nameof(KeyDataSalt));
        if (VerifierSalt.Length != 16) throw new ArgumentException("VerifierSalt must be 16 bytes.", nameof(VerifierSalt));
        if (VerifierHashInput.Length != 16) throw new ArgumentException("VerifierHashInput must be 16 bytes.", nameof(VerifierHashInput));
        if (DocumentKey.Length != 32) throw new ArgumentException("DocumentKey must be 32 bytes.", nameof(DocumentKey));
    }
}

/// <summary>Parsed ACE Office 2006 Agile XML descriptor from page 0 offset <c>0x299</c>.</summary>
public sealed record AgileEncryptionDescriptor(
    int VersionMajor,
    int VersionMinor,
    int Flags,
    int SpinCount,
    byte[] KeyDataSalt,
    byte[] VerifierSalt,
    byte[] EncryptedVerifierHashInput,
    byte[] EncryptedVerifierHashValue,
    byte[] EncryptedKeyValue,
    byte[] EncodingKey);

/// <summary>Inspection outcome of a database file's page 0 header protection metadata.</summary>
public sealed record DatabaseProtectionInfo(
    FileProfile Profile,
    DatabaseProtectionKind Kind,
    string? Jet4Password = null,
    byte[]? EncodingKey = null,
    AgileEncryptionDescriptor? Agile = null,
    string? FailureDetail = null)
{
    public bool RequiresPassword =>
        Kind switch
        {
            DatabaseProtectionKind.Jet4PasswordOnly => true,
            DatabaseProtectionKind.Jet4Encrypted => Jet4Password is { Length: > 0 },
            DatabaseProtectionKind.AccdbAgileEncrypted => true,
            DatabaseProtectionKind.UnsupportedProvider => true,
            _ => false,
        };
}

/// <summary>
/// Minimal page-transformation interface matching <c>IPageCodec</c> shape inside <c>CalcDb.Format</c>
/// (so format/catalog codecs remain decoupled from <c>CalcDb.Storage</c>).
/// </summary>
public interface IFormatPageCipher
{
    bool Transforms(ulong pageNumber);
    void Decode(ulong pageNumber, ReadOnlySpan<byte> stored, Span<byte> decoded);
    void Encode(ulong pageNumber, ReadOnlySpan<byte> decoded, Span<byte> stored);
}

/// <summary>No-op cipher for unencrypted pages.</summary>
public sealed class IdentityFormatPageCipher : IFormatPageCipher
{
    public static IdentityFormatPageCipher Instance { get; } = new();
    public bool Transforms(ulong pageNumber) => false;
    public void Decode(ulong pageNumber, ReadOnlySpan<byte> stored, Span<byte> decoded) => stored.CopyTo(decoded);
    public void Encode(ulong pageNumber, ReadOnlySpan<byte> decoded, Span<byte> stored) => decoded.CopyTo(stored);
}

/// <summary>
/// Jet 4 MDB RC4 page cipher (<c>dbEncrypt</c>, II-14 §14 Figure F-168; <c>a68320f3ea.a1</c> <c>after-mdb-66-pwd-close</c>):
/// <c>pageKey = encodingKey XOR LE32(pageNumber)</c> for <c>pageNumber &gt; 0</c>, symmetric RC4 stream.
/// </summary>
public sealed class Jet4Rc4PageCipher : IFormatPageCipher
{
    private readonly byte[] _encodingKey;

    public Jet4Rc4PageCipher(ReadOnlySpan<byte> encodingKey)
    {
        if (encodingKey.Length != 4)
        {
            throw new ArgumentException("Jet 4 encoding key must be 4 bytes.", nameof(encodingKey));
        }
        _encodingKey = encodingKey.ToArray();
    }

    public bool Transforms(ulong pageNumber) => pageNumber > 0;

    public void Decode(ulong pageNumber, ReadOnlySpan<byte> stored, Span<byte> decoded) => Apply(pageNumber, stored, decoded);

    public void Encode(ulong pageNumber, ReadOnlySpan<byte> decoded, Span<byte> stored) => Apply(pageNumber, decoded, stored);

    private void Apply(ulong pageNumber, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (input.Overlaps(output))
        {
            throw new ArgumentException("A page is never transformed in place.", nameof(output));
        }
        if (pageNumber == 0)
        {
            input.CopyTo(output);
            return;
        }
        Span<byte> key = stackalloc byte[4];
        Span<byte> pgBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pgBytes, unchecked((uint)pageNumber));
        for (int i = 0; i < 4; i++)
        {
            key[i] = (byte)(_encodingKey[i] ^ pgBytes[i]);
        }
        Span<byte> keystream = output.Length <= 4096 ? stackalloc byte[output.Length] : new byte[output.Length];
        HeaderMask.Rc4(key, keystream);
        for (int i = 0; i < input.Length; i++)
        {
            output[i] = (byte)(input[i] ^ keystream[i]);
        }
    }
}

/// <summary>
/// ACE 12/14 ACCDB Agile AES-256-CBC + SHA-512 page cipher (II-14 §§13–14, MS-OFFCRYPTO Agile + Access page IV):
/// for <c>pageNumber &gt; 0</c>, <c>iv = SHA512(keyDataSalt || (encodingKey XOR LE32(pageNumber)))[0..16]</c>.
/// Pools initialized <see cref="Aes"/> key schedules across page operations (A-04 §6.1, P10).
/// </summary>
public sealed class AccdbAgilePageCipher : IFormatPageCipher, IDisposable
{
    private const int MaxPooledAesInstances = 16;

    private readonly byte[] _docKey;
    private readonly byte[] _encodingKey;
    private readonly byte[] _keyDataSalt;
    private readonly ConcurrentBag<Aes> _aesPool = [];
    private int _pooledCount;
    private int _disposed;

    public AccdbAgilePageCipher(ReadOnlySpan<byte> documentKey, ReadOnlySpan<byte> encodingKey, ReadOnlySpan<byte> keyDataSalt)
    {
        if (documentKey.Length != 32) throw new ArgumentException("Document key must be 32 bytes.", nameof(documentKey));
        if (encodingKey.Length != 4) throw new ArgumentException("Encoding key must be 4 bytes.", nameof(encodingKey));
        if (keyDataSalt.Length != 16) throw new ArgumentException("KeyDataSalt must be 16 bytes.", nameof(keyDataSalt));
        _docKey = documentKey.ToArray();
        _encodingKey = encodingKey.ToArray();
        _keyDataSalt = keyDataSalt.ToArray();
    }

    public bool Transforms(ulong pageNumber) => pageNumber > 0;

    public void Decode(ulong pageNumber, ReadOnlySpan<byte> stored, Span<byte> decoded)
    {
        if (stored.Overlaps(decoded))
        {
            throw new ArgumentException("A page is never transformed in place.", nameof(decoded));
        }
        if (pageNumber == 0)
        {
            stored.CopyTo(decoded);
            return;
        }
        Span<byte> iv = stackalloc byte[16];
        DerivePageIv(pageNumber, iv);
        Aes aes = RentAes();
        try
        {
            int written = aes.DecryptCbc(stored, iv, decoded, PaddingMode.None);
            if (written != stored.Length)
            {
                throw new CryptographicException($"Agile page {pageNumber} decrypt produced {written} of {stored.Length} bytes.");
            }
        }
        finally
        {
            ReturnAes(aes);
        }
    }

    public void Encode(ulong pageNumber, ReadOnlySpan<byte> decoded, Span<byte> stored)
    {
        if (decoded.Overlaps(stored))
        {
            throw new ArgumentException("A page is never transformed in place.", nameof(stored));
        }
        if (pageNumber == 0)
        {
            decoded.CopyTo(stored);
            return;
        }
        Span<byte> iv = stackalloc byte[16];
        DerivePageIv(pageNumber, iv);
        Aes aes = RentAes();
        try
        {
            int written = aes.EncryptCbc(decoded, iv, stored, PaddingMode.None);
            if (written != decoded.Length)
            {
                throw new CryptographicException($"Agile page {pageNumber} encrypt produced {written} of {decoded.Length} bytes.");
            }
        }
        finally
        {
            ReturnAes(aes);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        while (_aesPool.TryTake(out Aes? aes))
        {
            Interlocked.Decrement(ref _pooledCount);
            aes.Dispose();
        }
    }

    private Aes RentAes()
    {
        if (Volatile.Read(ref _disposed) == 0 && _aesPool.TryTake(out Aes? aes))
        {
            Interlocked.Decrement(ref _pooledCount);
            return aes;
        }
        return CreateAes(_docKey);
    }

    private void ReturnAes(Aes aes)
    {
        if (Volatile.Read(ref _disposed) == 0 && Interlocked.Increment(ref _pooledCount) <= MaxPooledAesInstances)
        {
            _aesPool.Add(aes);
            if (Volatile.Read(ref _disposed) != 0)
            {
                while (_aesPool.TryTake(out Aes? stray))
                {
                    Interlocked.Decrement(ref _pooledCount);
                    stray.Dispose();
                }
            }
            return;
        }
        if (Volatile.Read(ref _disposed) == 0)
        {
            Interlocked.Decrement(ref _pooledCount);
        }
        aes.Dispose();
    }

    private void DerivePageIv(ulong pageNumber, Span<byte> ivOut)
    {
        Span<byte> saltPlusPage = stackalloc byte[20];
        _keyDataSalt.CopyTo(saltPlusPage);
        Span<byte> pgBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pgBytes, unchecked((uint)pageNumber));
        for (int i = 0; i < 4; i++)
        {
            saltPlusPage[16 + i] = (byte)(_encodingKey[i] ^ pgBytes[i]);
        }
        Span<byte> digest = stackalloc byte[64];
        SHA512.HashData(saltPlusPage, digest);
        digest[..16].CopyTo(ivOut);
    }

    private static Aes CreateAes(byte[] key)
    {
        Aes aes = Aes.Create();
        aes.KeySize = 256;
        aes.BlockSize = 128;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        return aes;
    }
}

/// <summary>
/// Header password inspection, MS-OFFCRYPTO Agile key derivation, and Jet 4 / ACCDB password header synthesis
/// (<c>R-ENC-1</c>; <c>a68320f3ea.a1</c>; <c>II-14 §§13–15</c>).
/// </summary>
public static class DatabaseProtection
{
    public const int EncodingKeyOffset = 0x003E;
    public const int EncodingKeyBytes = 4;
    public const int CryptoInfoLengthOffset = 0x0299;
    public const int AgileVersionMajor = 4;
    public const int AgileVersionMinor = 4;
    public const int AgileFlags = 0x40;
    public const int AgileSpinCount = 100_000;
    public const int MaxPasswordLength = 20;

    private static ReadOnlySpan<byte> BlockKeyVerifierInput => [0xFE, 0xA7, 0xD2, 0x76, 0x3B, 0x4B, 0x9E, 0x79];
    private static ReadOnlySpan<byte> BlockKeyVerifierValue => [0xD7, 0xAA, 0x0F, 0x6D, 0x30, 0x61, 0x34, 0x4E];
    private static ReadOnlySpan<byte> BlockKeyEncryptedKey => [0x14, 0x6E, 0x0B, 0xE7, 0xAB, 0xAC, 0xD0, 0xD6];

    /// <summary>Validate a new password string per ACE rules (<c>R-ENC-1 ENC-PASSWORD</c>: length 0..20, no <c>';'</c> or NUL).</summary>
    public static bool IsValidNewPassword(string? password) =>
        password is not null
        && password.Length <= MaxPasswordLength
        && !password.Contains(';')
        && !password.Contains('\0');

    /// <summary>Generate a deterministic or random non-zero 4-byte Jet 4 <c>dbEncrypt</c> encoding key.</summary>
    public static byte[] CreateRandomEncodingKey()
    {
        byte[] key = new byte[4];
        do
        {
            RandomNumberGenerator.Fill(key);
        }
        while (key[0] == 0 && key[1] == 0 && key[2] == 0 && key[3] == 0);
        return key;
    }

    /// <summary>Inspect page 0 protection metadata without modifying <paramref name="storedPage0"/>.</summary>
    public static DatabaseProtectionInfo? Inspect(ReadOnlySpan<byte> storedPage0, FormatDescriptor? descriptor = null)
    {
        FormatDescriptor d = descriptor ?? FormatDescriptor.Jet4Family;
        if (storedPage0.Length < d.PageSize || ProfileSelector.Select(storedPage0, out FileProfile? profile, d) != ProfileRefusal.None || profile is null)
        {
            return null;
        }

        byte[] decoded = HeaderMask.Decode(storedPage0, d);
        ReadOnlySpan<byte> encKey = decoded.AsSpan(EncodingKeyOffset, EncodingKeyBytes);
        bool hasEncKey = (encKey[0] | encKey[1] | encKey[2] | encKey[3]) != 0;

        if (!profile.IsAce)
        {
            string? pwd = ReadJet4Password(decoded, out bool hasAnyNonEmptyBytes, out string? creationDateFailure);
            if (creationDateFailure is not null)
            {
                return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.UnsupportedProvider, FailureDetail: creationDateFailure);
            }
            if (!hasEncKey && !hasAnyNonEmptyBytes)
            {
                return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.None);
            }
            if (pwd is null)
            {
                return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.UnsupportedProvider, FailureDetail: "corrupt Jet 4 header password bytes");
            }
            return hasEncKey
                ? new DatabaseProtectionInfo(profile, DatabaseProtectionKind.Jet4Encrypted, Jet4Password: pwd, EncodingKey: encKey.ToArray())
                : new DatabaseProtectionInfo(profile, DatabaseProtectionKind.Jet4PasswordOnly, Jet4Password: pwd);
        }

        ushort cryptoLen = BinaryPrimitives.ReadUInt16LittleEndian(storedPage0[CryptoInfoLengthOffset..]);
        if (cryptoLen == 0)
        {
            if (hasEncKey)
            {
                return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.UnsupportedProvider, FailureDetail: "ACCDB has header key/password bytes without crypto descriptor");
            }
            if (!TryHasNonZeroPasswordBytes(decoded, out bool hasPasswordBytes))
            {
                return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.UnsupportedProvider, FailureDetail: "page 0 creation DATE is not a finite day number");
            }
            if (hasPasswordBytes)
            {
                return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.UnsupportedProvider, FailureDetail: "ACCDB has header key/password bytes without crypto descriptor");
            }
            return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.None);
        }

        if (cryptoLen < 8 || CryptoInfoLengthOffset + 2 + cryptoLen > d.PageSize)
        {
            return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.UnsupportedProvider, FailureDetail: $"crypto descriptor length {cryptoLen} out of bounds");
        }
        int verMaj = BinaryPrimitives.ReadUInt16LittleEndian(storedPage0[(CryptoInfoLengthOffset + 2)..]);
        int verMin = BinaryPrimitives.ReadUInt16LittleEndian(storedPage0[(CryptoInfoLengthOffset + 4)..]);
        int flags = BinaryPrimitives.ReadInt32LittleEndian(storedPage0[(CryptoInfoLengthOffset + 6)..]);
        if (verMaj != AgileVersionMajor || verMin != AgileVersionMinor || flags != AgileFlags || !hasEncKey)
        {
            return new DatabaseProtectionInfo(
                profile,
                DatabaseProtectionKind.UnsupportedProvider,
                FailureDetail: $"unsupported ACCDB crypto header version {verMaj}.{verMin} flags 0x{flags:X}");
        }

        ReadOnlySpan<byte> xmlBytes = storedPage0.Slice(CryptoInfoLengthOffset + 10, cryptoLen - 8);
        if (!TryParseAgileXml(xmlBytes, encKey.ToArray(), out AgileEncryptionDescriptor? agile, out string? parseFail))
        {
            return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.UnsupportedProvider, FailureDetail: parseFail);
        }
        return new DatabaseProtectionInfo(profile, DatabaseProtectionKind.AccdbAgileEncrypted, EncodingKey: encKey.ToArray(), Agile: agile);
    }

    /// <summary>
    /// Authenticate <paramref name="suppliedPassword"/> against <paramref name="storedPage0"/> and produce the active
    /// page cipher for reading/writing pages 1..N. Returns false (caller maps to DAO 3031 / ADO 0x80040E4D) when
    /// credentials do not match or provider is unsupported.
    /// </summary>
    public static bool TryAuthenticate(
        ReadOnlySpan<byte> storedPage0,
        string? suppliedPassword,
        out DatabaseProtectionInfo? info,
        out IFormatPageCipher cipher,
        out string? failure,
        FormatDescriptor? descriptor = null)
    {
        cipher = IdentityFormatPageCipher.Instance;
        failure = null;
        info = Inspect(storedPage0, descriptor);
        if (info is null)
        {
            failure = "unrecognized database header";
            return false;
        }

        switch (info.Kind)
        {
            case DatabaseProtectionKind.None:
                return true;

            case DatabaseProtectionKind.Jet4PasswordOnly:
                if (suppliedPassword is { Length: > 0 } && string.Equals(suppliedPassword, info.Jet4Password, StringComparison.Ordinal))
                {
                    return true;
                }
                failure = "Not a valid password.";
                return false;

            case DatabaseProtectionKind.Jet4Encrypted:
                if (info.Jet4Password is { Length: > 0 }
                    && (suppliedPassword is null || !string.Equals(suppliedPassword, info.Jet4Password, StringComparison.Ordinal)))
                {
                    failure = "Not a valid password.";
                    return false;
                }
                cipher = new Jet4Rc4PageCipher(info.EncodingKey);
                return true;

            case DatabaseProtectionKind.AccdbAgileEncrypted:
                if (suppliedPassword is not { Length: > 0 } || info.Agile is null)
                {
                    failure = "Not a valid password.";
                    return false;
                }
                if (!TryDecryptAgileDocumentKey(info.Agile, suppliedPassword, out byte[]? docKey))
                {
                    failure = "Not a valid password.";
                    return false;
                }
                cipher = new AccdbAgilePageCipher(docKey!, info.Agile.EncodingKey, info.Agile.KeyDataSalt);
                return true;

            default:
                failure = info.FailureDetail ?? "unsupported encryption provider";
                return false;
        }
    }

    /// <summary>
    /// Encode Jet 4 MDB password bytes and optional 4-byte <paramref name="encodingKey"/> into a decoded or stored page 0,
    /// returning the updated 2-byte SID keystream before applying the page-0 RC4 header mask.
    /// </summary>
    public static void ApplyJet4HeaderProtection(
        Span<byte> storedPage0,
        string? password,
        ReadOnlySpan<byte> encodingKey,
        FormatDescriptor d,
        Span<byte> sidKeystream)
    {
        if (password is not null && !IsValidNewPassword(password))
        {
            throw new ArgumentException("Invalid Jet 4 password.", nameof(password));
        }
        byte[] decoded = HeaderMask.Decode(storedPage0, d);
        if (encodingKey.Length == EncodingKeyBytes)
        {
            encodingKey.CopyTo(decoded.AsSpan(EncodingKeyOffset, EncodingKeyBytes));
        }
        else if (encodingKey.Length == 0)
        {
            decoded.AsSpan(EncodingKeyOffset, EncodingKeyBytes).Clear();
        }
        else
        {
            throw new ArgumentException("Jet 4 encoding key must be 0 or 4 bytes.", nameof(encodingKey));
        }

        Span<byte> dayMask = stackalloc byte[4];
        if (!TryGetCreationDayMask(decoded, dayMask))
        {
            throw new ArgumentException("Page 0 creation DATE is not a finite day number.", nameof(storedPage0));
        }
        Span<byte> pwRaw = stackalloc byte[DatabaseHeaderEncoder.PasswordBytes];
        pwRaw.Clear();
        if (password is { Length: > 0 })
        {
            Encoding.Unicode.GetBytes(password, pwRaw);
        }
        for (int i = 0; i < DatabaseHeaderEncoder.PasswordBytes; i++)
        {
            decoded[DatabaseHeaderEncoder.PasswordOffset + i] = (byte)(pwRaw[i] ^ dayMask[i & 3]);
        }
        DatabaseHeaderEncoder.DeriveSidKeystream(decoded, sidKeystream);
        HeaderMask.Encode(decoded, d).CopyTo(storedPage0);
    }

    /// <summary>
    /// Write or clear ACE Agile encryption metadata in <paramref name="storedPage0"/> and return the active page cipher
    /// (does not increment the page-0 commit counter or rewrite pages 1..N; because <c>decoded[0x42..0x6A)</c> changes
    /// to <c>EncodingKey[0] ^ dayMask</c>, the RC4 SID keystream derived by
    /// <see cref="DatabaseHeaderEncoder.DeriveSidKeystream"/> changes accordingly, as observed in
    /// <c>evidence/r-enc-link/create-enc-accdb-pwd</c>, <c>create-srcpwd</c>, <c>rekey-pwd-accdb</c>,
    /// <c>create-enc-accdb-newpwd</c>, and <c>evidence/r-q64-ready-gate/database-newpassword-and-encryption-accdb-mdb</c>).
    /// </summary>
    public static IFormatPageCipher ApplyAccdbAgileHeaderProtection(
        Span<byte> storedPage0,
        string? newPassword,
        FormatDescriptor d,
        AgileEncryptionMaterial? material = null,
        bool preserveModernVersion = false)
    {
        if (newPassword is not null && !IsValidNewPassword(newPassword))
        {
            throw new ArgumentException("Invalid ACCDB password.", nameof(newPassword));
        }

        byte[] decoded = HeaderMask.Decode(storedPage0, d);
        Span<byte> dayMask = stackalloc byte[4];
        if (!TryGetCreationDayMask(decoded, dayMask))
        {
            throw new ArgumentException("Page 0 creation DATE is not a finite day number.", nameof(storedPage0));
        }

        // Protecting or clearing an ACCDB ALWAYS preserves any Page 0 0x80 LargeActive safety seal (A-04 §2.3 D-LARGE-3).
        // Per evidence/r-large-1/lfm-encrypt-ver-accdb (cdb10b69b3.a1) & r-q76:
        // - In-place Database.NewPassword (preserveModernVersion: false) writes base 03 01 (0x03/0x83 + [21]=0x01);
        // - CompactDatabase(..., ";pwd=secret") (preserveModernVersion: true) preserves Ace2016 (05 00 / 85 00) and
        //   Ace2019 (06 00 / 86 00) via UpgradePreservingSeal.
        byte currentRawVersion = (byte)d.Header.Version.Read(decoded);
        byte targetVersion = preserveModernVersion
            ? LargeFileMode.UpgradePreservingSeal(currentRawVersion, 3)
            : (byte)((currentRawVersion & LargeFileMode.LargeSealBit) | 3);
        d.Header.Version.Write(decoded, targetVersion);
        if ((targetVersion & 0x7F) <= 3)
        {
            decoded[d.Header.Version.Offset + 1] = 0x01;
        }

        if (string.IsNullOrEmpty(newPassword))
        {
            decoded.AsSpan(EncodingKeyOffset, EncodingKeyBytes).Clear();
            for (int i = 0; i < DatabaseHeaderEncoder.PasswordBytes; i++)
            {
                decoded[DatabaseHeaderEncoder.PasswordOffset + i] = dayMask[i & 3];
            }
            HeaderMask.Encode(decoded, d).CopyTo(storedPage0);
            storedPage0[CryptoInfoLengthOffset..DatabaseHeaderEncoder.TrailingTableOffset].Clear();
            return IdentityFormatPageCipher.Instance;
        }

        AgileEncryptionMaterial mat = material ?? AgileEncryptionMaterial.CreateRandom();
        mat.Validate();

        mat.EncodingKey.CopyTo(decoded.AsSpan(EncodingKeyOffset, EncodingKeyBytes));
        byte pwFill = mat.EncodingKey[0];
        for (int i = 0; i < DatabaseHeaderEncoder.PasswordBytes; i++)
        {
            decoded[DatabaseHeaderEncoder.PasswordOffset + i] = (byte)(pwFill ^ dayMask[i & 3]);
        }
        HeaderMask.Encode(decoded, d).CopyTo(storedPage0);

        byte[] baseHash = DeriveAgilePasswordHash(mat.VerifierSalt, newPassword, AgileSpinCount);
        Span<byte> verKey = stackalloc byte[32];
        Span<byte> valKey = stackalloc byte[32];
        Span<byte> docWrapKey = stackalloc byte[32];
        DeriveAgileKey(baseHash, BlockKeyVerifierInput, verKey);
        DeriveAgileKey(baseHash, BlockKeyVerifierValue, valKey);
        DeriveAgileKey(baseHash, BlockKeyEncryptedKey, docWrapKey);

        byte[] verHashPlain = new byte[64];
        SHA512.HashData(mat.VerifierHashInput, verHashPlain);

        byte[] encVerInput = AesCbcEncrypt(verKey, mat.VerifierSalt, mat.VerifierHashInput);
        byte[] encVerValue = AesCbcEncrypt(valKey, mat.VerifierSalt, verHashPlain);
        byte[] encDocKey = AesCbcEncrypt(docWrapKey, mat.VerifierSalt, mat.DocumentKey);

        string xml = BuildAgileXml(
            Convert.ToBase64String(mat.KeyDataSalt),
            Convert.ToBase64String(mat.VerifierSalt),
            Convert.ToBase64String(encVerInput),
            Convert.ToBase64String(encVerValue),
            Convert.ToBase64String(encDocKey));
        byte[] xmlBytes = Encoding.UTF8.GetBytes(xml);
        int totalLen = 8 + xmlBytes.Length;
        if (CryptoInfoLengthOffset + 2 + totalLen > DatabaseHeaderEncoder.TrailingTableOffset)
        {
            throw new InvalidOperationException("Agile crypto XML exceeds page 0 header budget.");
        }

        storedPage0[CryptoInfoLengthOffset..DatabaseHeaderEncoder.TrailingTableOffset].Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(storedPage0[CryptoInfoLengthOffset..], (ushort)totalLen);
        BinaryPrimitives.WriteUInt16LittleEndian(storedPage0[(CryptoInfoLengthOffset + 2)..], AgileVersionMajor);
        BinaryPrimitives.WriteUInt16LittleEndian(storedPage0[(CryptoInfoLengthOffset + 4)..], AgileVersionMinor);
        BinaryPrimitives.WriteInt32LittleEndian(storedPage0[(CryptoInfoLengthOffset + 6)..], AgileFlags);
        xmlBytes.CopyTo(storedPage0[(CryptoInfoLengthOffset + 10)..]);

        return new AccdbAgilePageCipher(mat.DocumentKey, mat.EncodingKey, mat.KeyDataSalt);
    }

    private static string BuildAgileXml(
        string keyDataSaltB64,
        string verifierSaltB64,
        string encVerifierInputB64,
        string encVerifierValueB64,
        string encKeyValueB64) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\r\n"
        + "<encryption xmlns=\"http://schemas.microsoft.com/office/2006/encryption\" "
        + "xmlns:p=\"http://schemas.microsoft.com/office/2006/keyEncryptor/password\" "
        + "xmlns:c=\"http://schemas.microsoft.com/office/2006/keyEncryptor/certificate\">"
        + $"<keyData saltSize=\"16\" blockSize=\"16\" keyBits=\"256\" hashSize=\"64\" cipherAlgorithm=\"AES\" cipherChaining=\"ChainingModeCBC\" hashAlgorithm=\"SHA512\" saltValue=\"{keyDataSaltB64}\"/>"
        + "<keyEncryptors><keyEncryptor uri=\"http://schemas.microsoft.com/office/2006/keyEncryptor/password\">"
        + $"<p:encryptedKey spinCount=\"100000\" saltSize=\"16\" blockSize=\"16\" keyBits=\"256\" hashSize=\"64\" cipherAlgorithm=\"AES\" cipherChaining=\"ChainingModeCBC\" hashAlgorithm=\"SHA512\" saltValue=\"{verifierSaltB64}\" encryptedVerifierHashInput=\"{encVerifierInputB64}\" encryptedVerifierHashValue=\"{encVerifierValueB64}\" encryptedKeyValue=\"{encKeyValueB64}\"/>"
        + "</keyEncryptor></keyEncryptors></encryption>";

    private static bool TryParseAgileXml(
        ReadOnlySpan<byte> xmlBytes,
        byte[] encodingKey,
        out AgileEncryptionDescriptor? descriptor,
        out string? failure)
    {
        descriptor = null;
        failure = null;
        try
        {
            string xmlText = Encoding.UTF8.GetString(xmlBytes);
            using var stringReader = new StringReader(xmlText);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
                MaxCharactersInDocument = 8192,
            };
            using var reader = XmlReader.Create(stringReader, settings);
            byte[]? kdSalt = null;
            byte[]? ekSalt = null;
            byte[]? encVerIn = null;
            byte[]? encVerVal = null;
            byte[]? encKeyVal = null;
            int spinCount = 0;

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }
                if (reader.LocalName == "keyData")
                {
                    if (reader.GetAttribute("cipherAlgorithm") != "AES"
                        || reader.GetAttribute("cipherChaining") != "ChainingModeCBC"
                        || reader.GetAttribute("hashAlgorithm") != "SHA512"
                        || reader.GetAttribute("keyBits") != "256"
                        || reader.GetAttribute("hashSize") != "64"
                        || reader.GetAttribute("blockSize") != "16"
                        || reader.GetAttribute("saltSize") != "16")
                    {
                        failure = "unsupported Agile keyData cipher/hash parameters";
                        return false;
                    }
                    string? saltAttr = reader.GetAttribute("saltValue");
                    if (string.IsNullOrEmpty(saltAttr))
                    {
                        failure = "missing Agile keyData saltValue";
                        return false;
                    }
                    kdSalt = Convert.FromBase64String(saltAttr);
                }
                else if (reader.LocalName == "encryptedKey")
                {
                    if (reader.GetAttribute("cipherAlgorithm") != "AES"
                        || reader.GetAttribute("cipherChaining") != "ChainingModeCBC"
                        || reader.GetAttribute("hashAlgorithm") != "SHA512"
                        || reader.GetAttribute("keyBits") != "256"
                        || reader.GetAttribute("hashSize") != "64"
                        || reader.GetAttribute("blockSize") != "16"
                        || reader.GetAttribute("saltSize") != "16")
                    {
                        failure = "unsupported Agile encryptedKey parameters";
                        return false;
                    }
                    if (!int.TryParse(reader.GetAttribute("spinCount"), out spinCount) || spinCount is < 1 or > 10_000_000)
                    {
                        failure = "invalid or unbounded Agile spinCount";
                        return false;
                    }
                    string? s1 = reader.GetAttribute("saltValue");
                    string? s2 = reader.GetAttribute("encryptedVerifierHashInput");
                    string? s3 = reader.GetAttribute("encryptedVerifierHashValue");
                    string? s4 = reader.GetAttribute("encryptedKeyValue");
                    if (string.IsNullOrEmpty(s1) || string.IsNullOrEmpty(s2) || string.IsNullOrEmpty(s3) || string.IsNullOrEmpty(s4))
                    {
                        failure = "missing Agile encryptedKey verifier or key attributes";
                        return false;
                    }
                    ekSalt = Convert.FromBase64String(s1);
                    encVerIn = Convert.FromBase64String(s2);
                    encVerVal = Convert.FromBase64String(s3);
                    encKeyVal = Convert.FromBase64String(s4);
                }
            }

            if (kdSalt is not { Length: 16 } || ekSalt is not { Length: 16 }
                || encVerIn is not { Length: 16 } || encVerVal is not { Length: 64 } || encKeyVal is not { Length: 32 })
            {
                failure = "incomplete Agile XML descriptor";
                return false;
            }

            descriptor = new AgileEncryptionDescriptor(
                AgileVersionMajor,
                AgileVersionMinor,
                AgileFlags,
                spinCount,
                kdSalt,
                ekSalt,
                encVerIn,
                encVerVal,
                encKeyVal,
                encodingKey);
            return true;
        }
        catch (Exception ex) when (ex is XmlException or FormatException)
        {
            failure = $"malformed Agile crypto XML: {ex.Message}";
            return false;
        }
    }

    private static bool TryDecryptAgileDocumentKey(AgileEncryptionDescriptor desc, string password, out byte[]? docKey)
    {
        docKey = null;
        byte[] baseHash = DeriveAgilePasswordHash(desc.VerifierSalt, password, desc.SpinCount);
        Span<byte> verKey = stackalloc byte[32];
        Span<byte> valKey = stackalloc byte[32];
        DeriveAgileKey(baseHash, BlockKeyVerifierInput, verKey);
        DeriveAgileKey(baseHash, BlockKeyVerifierValue, valKey);

        byte[] verInPlain = AesCbcDecrypt(verKey, desc.VerifierSalt, desc.EncryptedVerifierHashInput);
        byte[] verValPlain = AesCbcDecrypt(valKey, desc.VerifierSalt, desc.EncryptedVerifierHashValue);
        Span<byte> expectedHash = stackalloc byte[64];
        SHA512.HashData(verInPlain, expectedHash);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, verValPlain))
        {
            return false;
        }

        Span<byte> docWrapKey = stackalloc byte[32];
        DeriveAgileKey(baseHash, BlockKeyEncryptedKey, docWrapKey);
        docKey = AesCbcDecrypt(docWrapKey, desc.VerifierSalt, desc.EncryptedKeyValue);
        return true;
    }

    private static byte[] DeriveAgilePasswordHash(ReadOnlySpan<byte> salt, string password, int spinCount)
    {
        int pwByteLen = Encoding.Unicode.GetByteCount(password);
        byte[] initial = new byte[salt.Length + pwByteLen];
        salt.CopyTo(initial);
        Encoding.Unicode.GetBytes(password, initial.AsSpan(salt.Length));

        byte[] h = new byte[64];
        SHA512.HashData(initial, h);

        Span<byte> iter = stackalloc byte[68];
        for (int i = 0; i < spinCount; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(iter, unchecked((uint)i));
            h.CopyTo(iter[4..]);
            SHA512.HashData(iter, h);
        }
        return h;
    }

    private static void DeriveAgileKey(ReadOnlySpan<byte> baseHash, ReadOnlySpan<byte> blockKey, Span<byte> keyOut)
    {
        Span<byte> buf = stackalloc byte[72];
        baseHash.CopyTo(buf);
        blockKey.CopyTo(buf[64..]);
        Span<byte> digest = stackalloc byte[64];
        SHA512.HashData(buf, digest);
        digest[..keyOut.Length].CopyTo(keyOut);
    }

    private static byte[] AesCbcEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> plain)
    {
        using Aes aes = Aes.Create();
        aes.KeySize = 256;
        aes.BlockSize = 128;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = key.ToArray();
        byte[] output = new byte[plain.Length];
        aes.EncryptCbc(plain, iv, output, PaddingMode.None);
        return output;
    }

    private static byte[] AesCbcDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> cipher)
    {
        using Aes aes = Aes.Create();
        aes.KeySize = 256;
        aes.BlockSize = 128;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = key.ToArray();
        byte[] output = new byte[cipher.Length];
        aes.DecryptCbc(cipher, iv, output, PaddingMode.None);
        return output;
    }

    private static bool TryGetCreationDayMask(ReadOnlySpan<byte> decodedHeader, Span<byte> dayMask)
    {
        ulong dateBits = BinaryPrimitives.ReadUInt64LittleEndian(decodedHeader[DatabaseHeaderEncoder.CreationDateOffset..]);
        double date = BitConverter.UInt64BitsToDouble(dateBits);
        if (!double.IsFinite(date) || date < int.MinValue || date > int.MaxValue)
        {
            dayMask.Clear();
            return false;
        }
        uint creationDay = unchecked((uint)(int)date);
        BinaryPrimitives.WriteUInt32LittleEndian(dayMask, creationDay);
        return true;
    }

    private static bool TryHasNonZeroPasswordBytes(ReadOnlySpan<byte> decodedHeader, out bool hasNonZeroBytes)
    {
        hasNonZeroBytes = false;
        Span<byte> dayMask = stackalloc byte[4];
        if (!TryGetCreationDayMask(decodedHeader, dayMask))
        {
            return false;
        }
        for (int i = 0; i < DatabaseHeaderEncoder.PasswordBytes; i++)
        {
            if ((decodedHeader[DatabaseHeaderEncoder.PasswordOffset + i] ^ dayMask[i & 3]) != 0)
            {
                hasNonZeroBytes = true;
                return true;
            }
        }
        return true;
    }

    private static string? ReadJet4Password(ReadOnlySpan<byte> decodedHeader, out bool hasAnyNonEmptyBytes, out string? creationDateFailure)
    {
        creationDateFailure = null;
        Span<byte> dayMask = stackalloc byte[4];
        if (!TryGetCreationDayMask(decodedHeader, dayMask))
        {
            hasAnyNonEmptyBytes = true;
            creationDateFailure = "page 0 creation DATE is not a finite day number";
            return null;
        }
        Span<byte> raw = stackalloc byte[DatabaseHeaderEncoder.PasswordBytes];
        for (int i = 0; i < DatabaseHeaderEncoder.PasswordBytes; i++)
        {
            raw[i] = (byte)(decodedHeader[DatabaseHeaderEncoder.PasswordOffset + i] ^ dayMask[i & 3]);
        }
        int endBytes = DatabaseHeaderEncoder.PasswordBytes;
        for (int i = 0; i < DatabaseHeaderEncoder.PasswordBytes; i += 2)
        {
            if (raw[i] == 0 && raw[i + 1] == 0)
            {
                endBytes = i;
                break;
            }
        }
        hasAnyNonEmptyBytes = endBytes > 0;
        return endBytes == 0 ? string.Empty : Encoding.Unicode.GetString(raw[..endBytes]);
    }
}
