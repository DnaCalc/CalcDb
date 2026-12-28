using System.Runtime.Versioning;
using CalcDb.Storage.Linux;
using CalcDb.Storage.Windows;

namespace CalcDb.Storage.Tests;

/// <summary>
/// Wave 211 Track 1 (<c>W-13/large-file-com-and-lock</c>, Book v1.2 Extension Addendum A-04 §4.3, <c>D-LARGE-4</c>,
/// <c>RQ-LARGE-05</c>, <c>T-LARGE-11</c>, <c>T-LARGE-18</c>):
/// <list type="bullet">
///   <item>Low-band (<c>page &lt; 524,288</c>) ACE 16 exact 32-bit lock offsets unchanged across <see cref="CompanionLockOffsets"/>,
///     <see cref="LockFile"/>, and <see cref="PosixLockFile"/>.</item>
///   <item>High-band (<c>524,288 &lt;= page &lt;= 16,777,215</c>, up to 64 GiB - 4 KiB) disjoint 64-bit offsets with
///     zero collision against low bands, zero inter-band collision, page-vs-row mutual exclusion, and strict bound
///     below <c>PosixFile.SentinelBase</c>.</item>
///   <item>Per-slot CalcDb identity sentinel (<c>0x6000_0100 + slot</c>) non-interference with ACE 16 slots and
///     <c>dbDenyWrite</c> locks, plus <see cref="ICompanionLockFile.IsSlotHeldByCalcDb"/> and sealed Page 0 header sniffing.</item>
///   <item>Real OS 64-bit byte-range lock exclusion on high-band pages (<c>524,288</c>, <c>8,388,608</c> [32 GiB],
///     <c>16,777,215</c> [64 GiB - 4 KiB]).</item>
/// </list>
/// </summary>
public sealed class Wave211SplitBandLockTests
{
    [Fact]
    public void Low_band_offsets_below_524288_stay_100_percent_ACE_exact_across_Windows_and_Linux()
    {
        Assert.Equal(524_288UL, CompanionLockOffsets.HighBandThresholdPage);
        Assert.Equal(16_777_215UL, CompanionLockOffsets.MaxLockablePageNumber);
        Assert.Equal(CompanionLockOffsets.HighBandThresholdPage, LockFile.HighBandThresholdPage);
        Assert.Equal(CompanionLockOffsets.HighBandThresholdPage, PosixLockFile.HighBandThresholdPage);

        // Near-2G ACE 16 probe page from evidence/r-large-1/lfm-lock-near2g-accdb (69cab90338.a1):
        // tdef = 507,125 (0x7BCF5), dpage = 507,128 (0x7BCF8), plus exact upper low-band page 524,287 (0x7FFFF).
        ulong[] lowPages = [2UL, 42UL, 507_125UL, 507_128UL, 524_286UL, 524_287UL];
        foreach (ulong page in lowPages)
        {
            Assert.False(CompanionLockOffsets.IsHighBandPage(page));
            Assert.Equal(0x2000_0000UL + (page << 9) + 1UL, CompanionLockOffsets.PageLockOffset(page));
            Assert.Equal(0x2000_0000UL + (page << 9) + 1UL + 7UL, CompanionLockOffsets.RowLockOffset(page, 7));
            Assert.Equal(0x4000_0000UL + (page << 9) + 1UL, CompanionLockOffsets.TableReadLockOffset(page, 1));
            Assert.Equal(0x5000_0000UL + (page << 9) + 1UL, CompanionLockOffsets.TableWriteIntentLockOffset(page, 1));
            Assert.Equal(0x6000_0000UL + (page << 9) + 1UL, CompanionLockOffsets.TableDenyWriteLockOffset(page, 1));
            Assert.Equal(0x4000_0000UL + (page << 9) + 1UL, CompanionLockOffsets.TableExclusiveRangeOffset(page));

            // Exact Windows/Linux mirror parity.
            Assert.Equal(CompanionLockOffsets.PageLockOffset(page), LockFile.PageLockOffset(page));
            Assert.Equal(CompanionLockOffsets.PageLockOffset(page), PosixLockFile.PageLockOffset(page));
            Assert.Equal(CompanionLockOffsets.RowLockOffset(page, 7), LockFile.RowLockOffset(page, 7));
            Assert.Equal(CompanionLockOffsets.RowLockOffset(page, 7), PosixLockFile.RowLockOffset(page, 7));
            Assert.Equal(CompanionLockOffsets.TableReadLockOffset(page, 3), LockFile.TableReadLockOffset(page, 3));
            Assert.Equal(CompanionLockOffsets.TableReadLockOffset(page, 3), PosixLockFile.TableReadLockOffset(page, 3));
            Assert.Equal(CompanionLockOffsets.TableDenyWriteLockOffset(page, 3), LockFile.TableDenyWriteLockOffset(page, 3));
            Assert.Equal(CompanionLockOffsets.TableDenyWriteLockOffset(page, 3), PosixLockFile.TableDenyWriteLockOffset(page, 3));
        }

        // Verify exact hex values from lfm-lock-near2g-accdb (69cab90338.a1):
        Assert.Equal(0x2F79_F001UL, CompanionLockOffsets.PageLockOffset(507_128UL));
        Assert.Equal(0x4F79_EA01UL, CompanionLockOffsets.TableReadLockOffset(507_125UL, 1));
        Assert.Equal(0x5F79_EA01UL, CompanionLockOffsets.TableWriteIntentLockOffset(507_125UL, 1));

        // Highest low-band page 524,287 stays strictly inside each 32-bit band (no collision with next band).
        Assert.True(CompanionLockOffsets.PageLockOffset(524_287UL) + CompanionLockOffsets.PageLockLength < CompanionLockOffsets.TableReadLockBase);
        Assert.True(CompanionLockOffsets.TableExclusiveRangeOffset(524_287UL) + CompanionLockOffsets.TableExclusiveRangeLength < CompanionLockOffsets.TableWriteIntentLockBase);
        Assert.True(CompanionLockOffsets.TableWriteIntentExclusiveRangeOffset(524_287UL) + CompanionLockOffsets.TableExclusiveRangeLength < CompanionLockOffsets.TableDenyWriteLockBase);
    }

    [Fact]
    public void High_band_64bit_offsets_from_524288_to_16777215_are_pairwise_disjoint_and_below_posix_sentinel()
    {
        ulong[] highPages = [524_288UL, 524_289UL, 1_048_576UL, 8_388_608UL, 16_777_214UL, 16_777_215UL];
        foreach (ulong page in highPages)
        {
            Assert.True(CompanionLockOffsets.IsHighBandPage(page));

            ulong pageOff = CompanionLockOffsets.PageLockOffset(page);
            ulong pageEnd = pageOff + CompanionLockOffsets.PageLockLength;
            ulong row0Off = CompanionLockOffsets.RowLockOffset(page, 0);
            ulong row255Off = CompanionLockOffsets.RowLockOffset(page, 255);
            ulong sentinelOff = CompanionLockOffsets.PageLockSentinelOffset(page);

            // High-band page & row locks share the 0x0001_0000_0000 band so page locks exclude row locks cleanly.
            Assert.Equal(0x0001_0000_0000UL + (page << 9) + 1UL, pageOff);
            Assert.Equal(pageOff, row0Off);
            Assert.Equal(pageOff + 255UL, row255Off);
            Assert.Equal(pageOff + 256UL, sentinelOff);
            Assert.True(pageOff >= 0x0001_0000_0000UL && pageEnd < 0x0003_0000_0000UL);

            ulong tblRead = CompanionLockOffsets.TableReadLockOffset(page, 1);
            ulong tblReadEnd = CompanionLockOffsets.TableExclusiveRangeOffset(page) + CompanionLockOffsets.TableExclusiveRangeLength;
            Assert.Equal(0x0005_0000_0000UL + (page << 9) + 1UL, tblRead);
            Assert.True(tblRead >= 0x0005_0000_0000UL && tblReadEnd < 0x0007_0000_0000UL);

            ulong tblIntent = CompanionLockOffsets.TableWriteIntentLockOffset(page, 1);
            ulong tblIntentEnd = CompanionLockOffsets.TableWriteIntentExclusiveRangeOffset(page) + CompanionLockOffsets.TableExclusiveRangeLength;
            Assert.Equal(0x0007_0000_0000UL + (page << 9) + 1UL, tblIntent);
            Assert.True(tblIntent >= 0x0007_0000_0000UL && tblIntentEnd < 0x0009_0000_0000UL);

            ulong tblDeny = CompanionLockOffsets.TableDenyWriteLockOffset(page, 1);
            ulong tblDenyEnd = CompanionLockOffsets.TableDenyWriteExclusiveRangeOffset(page) + CompanionLockOffsets.TableExclusiveRangeLength;
            Assert.Equal(0x0009_0000_0000UL + (page << 9) + 1UL, tblDeny);
            Assert.True(tblDeny >= 0x0009_0000_0000UL && tblDenyEnd < 0x000B_0000_0000UL);

            // Strictly above all 32-bit ACE bands and strictly below Linux PosixFile.SentinelBase.
            Assert.True(pageOff > 0xFFFF_FFFFUL);
            Assert.True(tblDenyEnd < (ulong)PosixFile.SentinelBase);

            // Windows and Linux wrappers mirror identically.
            Assert.Equal(pageOff, LockFile.PageLockOffset(page));
            Assert.Equal(pageOff, PosixLockFile.PageLockOffset(page));
            Assert.Equal(tblRead, LockFile.TableReadLockOffset(page, 1));
            Assert.Equal(tblRead, PosixLockFile.TableReadLockOffset(page, 1));
            Assert.Equal(tblIntent, LockFile.TableWriteIntentLockOffset(page, 1));
            Assert.Equal(tblIntent, PosixLockFile.TableWriteIntentLockOffset(page, 1));
            Assert.Equal(tblDeny, LockFile.TableDenyWriteLockOffset(page, 1));
            Assert.Equal(tblDeny, PosixLockFile.TableDenyWriteLockOffset(page, 1));
        }

        // Pages above the 64 GiB (24-bit RowLocator) ceiling refuse explicitly rather than overflowing into neighboring bands.
        Assert.Throws<ArgumentOutOfRangeException>(() => CompanionLockOffsets.PageLockOffset(16_777_216UL));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompanionLockOffsets.TableReadLockOffset(16_777_216UL, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompanionLockOffsets.TableExclusiveRangeOffset(16_777_216UL));
    }

    [Fact]
    public void CalcDb_identity_sentinels_and_seal_mutex_never_collide_with_ACE_slots_or_real_table_locks()
    {
        Assert.Equal(0x6000_0003UL, CompanionLockOffsets.LargeFileSealMutexOffset);
        Assert.Equal(0x6000_0100UL, CompanionLockOffsets.CalcDbIdentitySentinelBase);
        Assert.Equal(0x6000_0101UL, CompanionLockOffsets.CalcDbIdentitySentinelOffset(1));
        Assert.Equal(0x6000_01FFUL, CompanionLockOffsets.CalcDbIdentitySentinelOffset(255));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompanionLockOffsets.CalcDbIdentitySentinelOffset(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CompanionLockOffsets.CalcDbIdentitySentinelOffset(256));

        // Lowest real TableDef in any Jet/ACE database is MSysObjects (page 2 -> 0x6000_0401).
        ulong lowestRealDenyWrite = CompanionLockOffsets.TableDenyWriteLockOffset(2UL, 1);
        Assert.Equal(0x6000_0401UL, lowestRealDenyWrite);
        Assert.True(CompanionLockOffsets.LargeFileSealMutexOffset < CompanionLockOffsets.CalcDbIdentitySentinelOffset(1));
        Assert.True(CompanionLockOffsets.CalcDbIdentitySentinelOffset(255) < lowestRealDenyWrite);
    }

    [Fact]
    public void Sealed_accdb_page0_headers_sniff_as_accdb_not_jet4_and_reject_sealed_jet4()
    {
        byte[] MakeHeader(string sig, byte version)
        {
            byte[] h = new byte[24];
            h[1] = 0x01;
            System.Text.Encoding.ASCII.GetBytes(sig).CopyTo(h, 4);
            h[20] = version;
            return h;
        }

        foreach (byte v in new byte[] { 0x02, 0x03, 0x05, 0x06, 0x82, 0x83, 0x85, 0x86 })
        {
            Assert.True(CompanionLockOffsets.TrySniffIsJet4Header(MakeHeader("Standard ACE DB\0", v), out bool isJet4));
            Assert.False(isJet4);
        }

        Assert.True(CompanionLockOffsets.TrySniffIsJet4Header(MakeHeader("Standard Jet DB\0", 0x01), out bool mdbIsJet4));
        Assert.True(mdbIsJet4);
        // 0x81 on Jet 4 is refused (Large-File Mode is ACCDB-only).
        Assert.False(CompanionLockOffsets.TrySniffIsJet4Header(MakeHeader("Standard Jet DB\0", 0x81), out _));
    }

    [WindowsOnlyFact]
    [SupportedOSPlatform("windows")]
    public void Windows_LockFile_acquires_CalcDb_identity_sentinels_distinguishes_ACE_peers_and_excludes_high_band_64bit_locks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "calcdb-w211-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, "large.accdb");
        File.WriteAllBytes(dbPath, new byte[4096]);
        try
        {
            using LockFile a = LockFile.Join(dbPath, "CALC-A", "alice", out int? errA)!;
            Assert.Null(errA);
            Assert.Equal(1, a.Slot);
            Assert.True(a.IsSlotHeldByCalcDb(1));
            Assert.False(a.IsSlotHeldByCalcDb(2));

            // Simulate an ACE 16 peer taking slot 2 directly (holds 0x1000_0002 ONLY, no 0x6000_0102 CalcDb sentinel!).
            OpenResult rawOpen = WindowsFile.Open(a.Path, Admission.SharedReadWrite);
            Assert.True(rawOpen.Succeeded);
            using WindowsFile aceSim = rawOpen.File!;
            LockReceipt aceSlot2 = aceSim.Lock(LockFile.SlotLockBase + 2UL, 1UL, exclusive: true, failImmediately: true);
            Assert.Equal(LockOutcome.Granted, aceSlot2.Outcome);
            try
            {
                // Slot 2 is held by ACE, NOT CalcDb -> IsSlotHeldByCalcDb(2) MUST be false!
                Assert.False(a.IsSlotHeldByCalcDb(2));

                // A second CalcDb session joining MUST skip ACE-occupied slot 2 (without leaking 0x6000_0102) and take slot 3!
                using LockFile b = LockFile.Join(dbPath, "CALC-B", "bob", out int? errB)!;
                Assert.Null(errB);
                Assert.Equal(3, b.Slot);
                Assert.True(a.IsSlotHeldByCalcDb(3));
                Assert.True(b.IsSlotHeldByCalcDb(1));
                Assert.False(b.IsSlotHeldByCalcDb(2));

                // Real OS 64-bit high-band page & row exclusion at 2 GiB (524,288), 32 GiB (8,388,608), and 64 GiB - 4 KiB (16,777,215).
                foreach (ulong highPage in new[] { 524_288UL, 8_388_608UL, 16_777_215UL })
                {
                    LockReceipt aPageLock = a.File.Lock(LockFile.PageLockOffset(highPage), LockFile.PageLockLength, exclusive: true, failImmediately: true);
                    Assert.Equal(LockOutcome.Granted, aPageLock.Outcome);
                    try
                    {
                        // Peer B blocked on same high-band page AND on row 0 / row 255 inside that high-band page.
                        Assert.Equal(LockOutcome.Denied, b.File.Lock(LockFile.PageLockOffset(highPage), LockFile.PageLockLength, exclusive: true, failImmediately: true).Outcome);
                        Assert.Equal(LockOutcome.Denied, b.File.Lock(LockFile.RowLockOffset(highPage, 0), 1UL, exclusive: true, failImmediately: true).Outcome);
                        Assert.Equal(LockOutcome.Denied, b.File.Lock(LockFile.RowLockOffset(highPage, 255), 1UL, exclusive: true, failImmediately: true).Outcome);

                        // Low-band page 0 and adjacent high-band page do NOT collide.
                        LockReceipt bLow = b.File.Lock(LockFile.PageLockOffset(0UL), LockFile.PageLockLength, exclusive: true, failImmediately: true);
                        Assert.Equal(LockOutcome.Granted, bLow.Outcome);
                        b.File.Unlock(bLow);
                    }
                    finally
                    {
                        a.File.Unlock(aPageLock);
                    }

                    // Distinct rows on same high-band page succeed concurrently; same row collides.
                    LockReceipt aRow3 = a.File.Lock(LockFile.RowLockOffset(highPage, 3), 1UL, exclusive: true, failImmediately: true);
                    LockReceipt bRow4 = b.File.Lock(LockFile.RowLockOffset(highPage, 4), 1UL, exclusive: true, failImmediately: true);
                    Assert.Equal(LockOutcome.Granted, aRow3.Outcome);
                    Assert.Equal(LockOutcome.Granted, bRow4.Outcome);
                    Assert.Equal(LockOutcome.Denied, b.File.Lock(LockFile.RowLockOffset(highPage, 3), 1UL, exclusive: true, failImmediately: true).Outcome);
                    a.File.Unlock(aRow3);
                    b.File.Unlock(bRow4);

                    // High-band table-lock holder attribution via TryFindTableLockHolder.
                    LockReceipt aTbl = a.File.Lock(LockFile.TableReadLockOffset(highPage, a.Slot), 1UL, exclusive: true, failImmediately: true);
                    Assert.Equal(LockOutcome.Granted, aTbl.Outcome);
                    try
                    {
                        Assert.True(b.TryFindTableLockHolder(highPage, out string? holderUser, out string? holderMachine));
                        Assert.Equal(("alice", "CALC-A"), (holderUser, holderMachine));
                    }
                    finally
                    {
                        a.File.Unlock(aTbl);
                    }
                }
            }
            finally
            {
                aceSim.Unlock(aceSlot2);
            }

            // After b disposed, slot 3 identity sentinel is released.
            Assert.False(a.IsSlotHeldByCalcDb(3));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [LinuxOnlyFact]
    public void Linux_PosixLockFile_acquires_CalcDb_identity_sentinels_and_excludes_high_band_64bit_locks()
    {
        string dir = Path.Combine(Path.GetTempPath(), "calcdb-w211-posix-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, "large.accdb");
        File.WriteAllBytes(dbPath, new byte[4096]);
        try
        {
            using PosixLockFile a = PosixLockFile.Join(dbPath, "CALC-A", "alice", out int? errA)!;
            using PosixLockFile b = PosixLockFile.Join(dbPath, "CALC-B", "bob", out int? errB)!;
            Assert.Null(errA);
            Assert.Null(errB);
            Assert.True(a.IsSlotHeldByCalcDb(a.Slot));
            Assert.True(a.IsSlotHeldByCalcDb(b.Slot));
            Assert.False(a.IsSlotHeldByCalcDb(10));

            foreach (ulong highPage in new[] { 524_288UL, 8_388_608UL, 16_777_215UL })
            {
                PosixLockReceipt aPage = a.File.TryLock(PosixLockFile.PageLockOffset(highPage), PosixLockFile.PageLockLength, exclusive: true, wait: false);
                Assert.Equal(PosixLockOutcome.Granted, aPage.Outcome);
                try
                {
                    Assert.Equal(PosixLockOutcome.Denied, b.File.TryLock(PosixLockFile.PageLockOffset(highPage), PosixLockFile.PageLockLength, exclusive: true, wait: false).Outcome);
                    Assert.Equal(PosixLockOutcome.Denied, b.File.TryLock(PosixLockFile.RowLockOffset(highPage, 9), 1UL, exclusive: true, wait: false).Outcome);
                }
                finally
                {
                    a.File.Unlock(aPage);
                }

                PosixLockReceipt aTbl = a.File.TryLock(PosixLockFile.TableReadLockOffset(highPage, a.Slot), 1UL, exclusive: true, wait: false);
                Assert.Equal(PosixLockOutcome.Granted, aTbl.Outcome);
                try
                {
                    Assert.True(b.TryFindTableLockHolder(highPage, out string? u, out string? m));
                    Assert.Equal(("alice", "CALC-A"), (u, m));
                }
                finally
                {
                    a.File.Unlock(aTbl);
                }
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
