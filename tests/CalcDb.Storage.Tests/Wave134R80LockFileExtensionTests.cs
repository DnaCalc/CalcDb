using System.Runtime.Versioning;
using System.Text;
using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 134 Track 1 (<c>BUG-REV-006</c>, <c>R-LOCK-2</c>, <c>II-09 §3</c>):
/// companion lock-file naming is determined by the database file's page-0 format header (ACCDB/ACE12+ -&gt;
/// <c>.laccdb</c>, Jet 4 MDB/MDE -&gt; <c>.ldb</c>) regardless of filename extension, and each 64-byte slot holds
/// 32-byte machine name + 32-byte user name, each NUL-terminated (<c>0x00</c>) then space-padded (<c>0x20</c>)
/// (<c>evidence/r-q80-ready-gate/lockfile-extension-mde-accde-and-custom-ext</c>, <c>d3d754280a.a1</c>).
/// </summary>
public sealed class Wave134R80LockFileExtensionTests : IDisposable
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;
    private const ulong FixedDateBits = 0x40E699A000000000UL;
    private readonly string _dir;

    public Wave134R80LockFileExtensionTests()
    {
        _dir = Directory.CreateTempSubdirectory("calcdb-w134-lockext-").FullName;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [WindowsOnlyFact]
    [SupportedOSPlatform("windows")]
    public void PathFor_and_Join_select_lockfile_extension_from_page0_format_header_matching_d3d754280a()
    {
        // evidence/r-q80-ready-gate/lockfile-extension-mde-accde-and-custom-ext (d3d754280a.a1):
        //   sample-accde.accde -> sample-accde.laccdb
        //   sample-accdb.dat   -> sample-accdb.laccdb
        //   sample-mde.mde     -> sample-mde.ldb
        //   sample-mdb.dat     -> sample-mdb.ldb
        byte[] accdbImage = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Ace2007, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, FixedDateBits),
            D);
        byte[] mdbImage = NewDatabaseSynthesizer.SynthesizeImage(
            new NewDatabaseRequest(FileFormat.Jet4, NewDatabaseRequest.GeneralLegacySort, NewDatabaseRequest.WesternCodePage, FixedDateBits),
            D);

        string accdePath = Path.Combine(_dir, "sample-accde.accde");
        string accdbDatPath = Path.Combine(_dir, "sample-accdb.dat");
        string mdePath = Path.Combine(_dir, "sample-mde.mde");
        string mdbDatPath = Path.Combine(_dir, "sample-mdb.dat");
        string accdbWithMdbExt = Path.Combine(_dir, "disguised-accdb.mdb");
        string mdbWithAccdbExt = Path.Combine(_dir, "disguised-mdb.accdb");

        File.WriteAllBytes(accdePath, accdbImage);
        File.WriteAllBytes(accdbDatPath, accdbImage);
        File.WriteAllBytes(mdePath, mdbImage);
        File.WriteAllBytes(mdbDatPath, mdbImage);
        File.WriteAllBytes(accdbWithMdbExt, accdbImage);
        File.WriteAllBytes(mdbWithAccdbExt, mdbImage);

        Assert.Equal(Path.Combine(_dir, "sample-accde.laccdb"), LockFile.PathFor(accdePath));
        Assert.Equal(Path.Combine(_dir, "sample-accdb.laccdb"), LockFile.PathFor(accdbDatPath));
        Assert.Equal(Path.Combine(_dir, "sample-mde.ldb"), LockFile.PathFor(mdePath));
        Assert.Equal(Path.Combine(_dir, "sample-mdb.ldb"), LockFile.PathFor(mdbDatPath));
        // Header wins even when filename extension disagrees with page-0 format header.
        Assert.Equal(Path.Combine(_dir, "disguised-accdb.laccdb"), LockFile.PathFor(accdbWithMdbExt));
        Assert.Equal(Path.Combine(_dir, "disguised-mdb.ldb"), LockFile.PathFor(mdbWithAccdbExt));

        // Explicit overload matches header classification directly.
        Assert.Equal(Path.Combine(_dir, "sample-mdb.ldb"), LockFile.PathFor(mdbDatPath, isJet4: true));
        Assert.Equal(Path.Combine(_dir, "sample-accdb.laccdb"), LockFile.PathFor(accdbDatPath, isJet4: false));

        // Verify LockFile.Join creates, populates (64-byte slot), and cleans up the exact companion file.
        foreach ((string dbPath, string expectedExt) in new[]
        {
            (accdePath, ".laccdb"),
            (accdbDatPath, ".laccdb"),
            (mdePath, ".ldb"),
            (mdbDatPath, ".ldb"),
        })
        {
            string expectedLockPath = Path.ChangeExtension(dbPath, expectedExt);
            Assert.False(File.Exists(expectedLockPath));
            using (LockFile joined = LockFile.Join(dbPath, "WORKSTATION1", "Admin", out int? nativeErr)!)
            {
                Assert.Null(nativeErr);
                Assert.Equal(expectedLockPath, joined.Path);
                Assert.True(File.Exists(expectedLockPath));

                byte[] onDisk = ReadSharedBytes(expectedLockPath);
                Assert.Equal(64, onDisk.Length);
                AssertSlotLayout(onDisk, "WORKSTATION1", "Admin");
            }
            Assert.False(File.Exists(expectedLockPath));
        }
    }

    [Fact]
    public void PathFor_falls_back_to_extension_when_file_is_absent_and_Record_uses_NUL_plus_space_padding()
    {
        string missingMdb = Path.Combine(_dir, "missing.mdb");
        string missingMde = Path.Combine(_dir, "missing.mde");
        string missingAccdb = Path.Combine(_dir, "missing.accdb");
        string missingAccde = Path.Combine(_dir, "missing.accde");
        string missingDat = Path.Combine(_dir, "missing.dat");

        Assert.Equal(Path.Combine(_dir, "missing.ldb"), LockFile.PathFor(missingMdb));
        Assert.Equal(Path.Combine(_dir, "missing.ldb"), LockFile.PathFor(missingMde));
        Assert.Equal(Path.Combine(_dir, "missing.laccdb"), LockFile.PathFor(missingAccdb));
        Assert.Equal(Path.Combine(_dir, "missing.laccdb"), LockFile.PathFor(missingAccde));
        Assert.Equal(Path.Combine(_dir, "missing.laccdb"), LockFile.PathFor(missingDat));

        byte[] rec = LockFile.Record("HOST", "Admin");
        Assert.Equal(64, rec.Length);
        AssertSlotLayout(rec, "HOST", "Admin");
    }

    private static byte[] ReadSharedBytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] buf = new byte[fs.Length];
        fs.ReadExactly(buf);
        return buf;
    }

    private static void AssertSlotLayout(byte[] slot, string machine, string user)
    {
        Assert.Equal(64, slot.Length);
        AssertField(slot.AsSpan(0, 32), machine);
        AssertField(slot.AsSpan(32, 32), user);
    }

    private static void AssertField(ReadOnlySpan<byte> field, string expected)
    {
        byte[] expectedBytes = Encoding.Latin1.GetBytes(expected);
        Assert.True(field[..expectedBytes.Length].SequenceEqual(expectedBytes));
        Assert.Equal((byte)0x00, field[expectedBytes.Length]);
        for (int i = expectedBytes.Length + 1; i < field.Length; i++)
        {
            Assert.Equal((byte)0x20, field[i]);
        }
    }
}
