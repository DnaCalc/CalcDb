using CalcDb.Catalog;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Com.Dao;
using CalcDb.Com.Odbc;
using CalcDb.Com.OleDb;
using CalcDb.Format;
using CalcDb.Isam;
using CalcDb.Storage;
using CalcDb.Storage.Windows;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 206 Track 1 (<c>BUG-PEER-LOCK-ADMISSION</c> / <c>W-11</c> / <c>W-12</c> / <c>W-L5</c> / <c>W-L6</c> &amp;
/// <c>BUG-REKEY-RESTORE</c> session quarantine) tests covering:
/// <list type="bullet">
/// <item>OLE DB writable shared opens acquiring <c>.laccdb</c>/<c>.ldb</c> slots, respecting exclusive/locked
/// companion files, enforcing session-level peer page locks, and permitting read-only opens when the lock file is read-only.</item>
/// <item>ODBC writable shared opens acquiring <c>.laccdb</c>/<c>.ldb</c> slots, respecting exclusive/locked companion
/// files, enforcing session-level peer page locks, and permitting read-only opens when the lock file is read-only.</item>
/// <item>Paired conflicts and shared lock-file coordination across DAO, ADO, OLE DB, and ODBC.</item>
/// <item>Hardened <see cref="ComDatabaseSession"/> external-lock and write invariants + <see cref="SessionFile"/>
/// refusal of silent <see cref="Admission.SharedReadOnly"/> upgrades.</item>
/// <item>DAO and ADO <see cref="LockFile.Join"/> preceding <see cref="CatalogBootstrap.Open"/> and cleaning up slots
/// on catalog bootstrap failure.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave206PeerLockAdmissionTests : ComManagedTestBase
{
    private string CreateSampleDatabase(string ext, int version)
    {
        string path = TempPath(ext);
        DatabaseObject db = CreateDaoDatabase(path, version);
        Ok(Method(db, "Execute", "CREATE TABLE Items (ID LONG PRIMARY KEY, Name TEXT(40))", 128));
        Ok(Method(db, "Execute", "INSERT INTO Items VALUES (1, 'Alpha')", 128));
        Ok(Method(db, "Close"));
        return path;
    }

    private static int TryInitializeOleDb(string dbPath, out nint dataSourceOut, int? mode = null)
    {
        nint rawDso = 0;
        Assert.Equal(HResults.S_OK, OleDbDataSourceObject.CreateOwn(Host.HostAnchor.Standalone, 0, OleDbIids.IDBInitialize, &rawDso));
        dataSourceOut = rawDso;
        OleDbDataSourceObject dso = ComObject.Recover<OleDbDataSourceObject>(rawDso);
        nint props = dso.Head(1); // IDBProperties

        var propList = new List<DbProp>
        {
            new()
            {
                PropertyId = OleDbPropIds.InitDataSource,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = OleDbVariantHelper.FromBstr(dbPath),
            },
        };
        if (mode is { } m)
        {
            propList.Add(new DbProp
            {
                PropertyId = OleDbPropIds.InitMode,
                Options = OleDbConstants.DBPROPOPTIONS_REQUIRED,
                Value = OleDbVariantHelper.FromI4(m),
            });
        }
        DbProp[] propArr = [.. propList];
        try
        {
            fixed (DbProp* pProps = propArr)
            {
                var set = new DbPropSet { Properties = pProps, PropertyCount = (uint)propArr.Length, PropertySetGuid = OleDbPropSetGuids.DbInit };
                delegate* unmanaged[Stdcall]<nint, uint, DbPropSet*, int> setProps =
                    *(delegate* unmanaged[Stdcall]<nint, uint, DbPropSet*, int>*)((*(nint*)props) + 5 * sizeof(nint));
                int hr = setProps(props, 1, &set);
                if (hr != HResults.S_OK)
                {
                    return hr;
                }
            }
        }
        finally
        {
            fixed (DbProp* pProps = propArr)
            {
                for (int i = 0; i < propArr.Length; i++)
                {
                    OleDbTaskMem.ClearVariant(&pProps[i].Value);
                }
            }
        }

        delegate* unmanaged[Stdcall]<nint, int> initialize =
            *(delegate* unmanaged[Stdcall]<nint, int>*)((*(nint*)dataSourceOut) + 3 * sizeof(nint));
        return initialize(dataSourceOut);
    }

    private static void ComRelease(nint punk)
    {
        if (punk == 0)
        {
            return;
        }
        delegate* unmanaged[Stdcall]<nint, uint> release =
            *(delegate* unmanaged[Stdcall]<nint, uint>*)((*(nint*)punk) + 2 * sizeof(nint));
        _ = release(punk);
    }

    private static void CorruptCatalogPage2(string dbPath)
    {
        byte[] bytes = File.ReadAllBytes(dbPath);
        Assert.True(bytes.Length >= 4096 * 3);
        // Preserve the TDEF page-type header (0x02, 0x01) so CatalogBootstrap does not classify page 2 as NotPlaintext,
        // while zeroing the remainder of page 2 so CatalogBootstrap.Open fails after ProfileSelector & TryAuthenticate.
        Array.Clear(bytes, 4096 * 2, 4096);
        bytes[4096 * 2] = 0x02;
        bytes[4096 * 2 + 1] = 0x01;
        File.WriteAllBytes(dbPath, bytes);
    }

    // -------------------------------------------------------------------------
    // 1. OLE DB writable shared open acquires .laccdb/.ldb & respects locks
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void OleDb_WritableSharedOpen_AcquiresLockFile_RespectsExternalLocks_AndAllowsReadOnlyWithoutLockFile(string ext, int version)
    {
        string path = CreateSampleDatabase(ext, version);
        string lockPath = LockFile.PathFor(path);
        Assert.False(File.Exists(lockPath));

        // 1a. Writable shared open joins .laccdb/.ldb, exposes HasExternalLockFile, and removes lock file on close.
        int hr = TryInitializeOleDb(path, out nint dsoPtr, OleDbConstants.DB_MODE_READWRITE);
        try
        {
            Assert.Equal(HResults.S_OK, hr);
            Assert.True(File.Exists(lockPath));
            Assert.True(LockFile.TryReadActiveSharedHolder(path, out string? user, out string? machine));
            Assert.Equal("Admin", user);
            Assert.Equal(Environment.MachineName, machine);

            OleDbDataSourceObject dso = ComObject.Recover<OleDbDataSourceObject>(dsoPtr);
            ComDatabaseSession session = dso.Database!.Session;
            Assert.True(session.HasExternalLockFile);

            // External peer page lock at LockFile.PageLockOffset(10) MUST block OLE DB session's TryAcquireExternalPageLock!
            using (LockFile peer = LockFile.Join(path, "PEER-HOST", "peer", out _)!)
            {
                LockReceipt peerLock = peer.File.Lock(LockFile.PageLockOffset(10), LockFile.PageLockLength, exclusive: true, failImmediately: true);
                Assert.Equal(LockOutcome.Granted, peerLock.Outcome);
                try
                {
                    bool got = session.TryAcquireExternalPageLock(10, LockWaitPolicy.NoWait, out string holderUser, out string holderMachine, out ExternalPageLockConflict conflict);
                    Assert.False(got);
                    Assert.Equal(ExternalPageLockConflict.PageLocked, conflict);
                    Assert.Equal("peer", holderUser);
                    Assert.Equal("PEER-HOST", holderMachine);
                }
                finally
                {
                    peer.File.Unlock(peerLock);
                }
            }
        }
        finally
        {
            ComRelease(dsoPtr);
        }
        Assert.False(File.Exists(lockPath));

        // 1b. Exclusively locked .laccdb/.ldb blocks writable AND read-only OLE DB shared opens.
        File.WriteAllBytes(lockPath, []);
        using (WindowsFile exclusiveLock = WindowsFile.Open(lockPath, Admission.Exclusive).File!)
        {
            int wrHr = TryInitializeOleDb(path, out nint wrDso, OleDbConstants.DB_MODE_READWRITE);
            ComRelease(wrDso);
            Assert.Equal(OleDbHResults.E_FAIL, wrHr);

            int roHr = TryInitializeOleDb(path, out nint roDso, OleDbConstants.DB_MODE_READ);
            ComRelease(roDso);
            Assert.Equal(OleDbHResults.E_FAIL, roHr);
        }
        File.Delete(lockPath);

        // 1c. Read-only .laccdb/.ldb blocks writable OLE DB open, while shared read-only OLE DB still opens cleanly.
        File.WriteAllBytes(lockPath, []);
        File.SetAttributes(lockPath, FileAttributes.ReadOnly);
        try
        {
            int wrHr = TryInitializeOleDb(path, out nint wrDso, OleDbConstants.DB_MODE_READWRITE);
            ComRelease(wrDso);
            Assert.Equal(OleDbHResults.E_FAIL, wrHr);

            int roHr = TryInitializeOleDb(path, out nint roDso, OleDbConstants.DB_MODE_READ);
            try
            {
                Assert.Equal(HResults.S_OK, roHr);
                OleDbDataSourceObject dso = ComObject.Recover<OleDbDataSourceObject>(roDso);
                Assert.True(dso.Database!.IsReadOnly);
                Assert.False(dso.Database.Session.HasExternalLockFile);
            }
            finally
            {
                ComRelease(roDso);
            }
        }
        finally
        {
            File.SetAttributes(lockPath, FileAttributes.Normal);
            File.Delete(lockPath);
        }
    }

    // -------------------------------------------------------------------------
    // 2. ODBC writable shared open acquires .laccdb/.ldb & respects locks
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void Odbc_WritableSharedOpen_AcquiresLockFile_RespectsExternalLocks_AndAllowsReadOnlyWithoutLockFile(string ext, int version)
    {
        string path = CreateSampleDatabase(ext, version);
        string lockPath = LockFile.PathFor(path);
        Assert.False(File.Exists(lockPath));

        // 2a. Writable ODBC open joins .laccdb/.ldb, enforces external page lock conflicts, and cleans up on dispose.
        Assert.True(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? odbcDb, out _, out _, out _, out _));
        Assert.NotNull(odbcDb);
        using (odbcDb)
        {
            Assert.True(File.Exists(lockPath));
            Assert.True(odbcDb!.Session.HasExternalLockFile);
            Assert.True(LockFile.TryReadActiveSharedHolder(path, out string? user, out string? machine));
            Assert.Equal("Admin", user);
            Assert.Equal(Environment.MachineName, machine);

            using (LockFile peer = LockFile.Join(path, "ODBC-PEER", "odbcuser", out _)!)
            {
                LockReceipt peerLock = peer.File.Lock(LockFile.PageLockOffset(11), LockFile.PageLockLength, exclusive: true, failImmediately: true);
                Assert.Equal(LockOutcome.Granted, peerLock.Outcome);
                try
                {
                    bool got = odbcDb.Session.TryAcquireExternalPageLock(11, LockWaitPolicy.NoWait, out string holderUser, out string holderMachine, out ExternalPageLockConflict conflict);
                    Assert.False(got);
                    Assert.Equal(ExternalPageLockConflict.PageLocked, conflict);
                    Assert.Equal("odbcuser", holderUser);
                    Assert.Equal("ODBC-PEER", holderMachine);
                }
                finally
                {
                    peer.File.Unlock(peerLock);
                }
            }
        }
        Assert.False(File.Exists(lockPath));

        // 2b. Exclusively locked .laccdb/.ldb blocks writable AND read-only ODBC opens.
        File.WriteAllBytes(lockPath, []);
        using (WindowsFile exclusiveLock = WindowsFile.Open(lockPath, Admission.Exclusive).File!)
        {
            Assert.False(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? wrDb, out string wrState, out int wrErr, out _, out _));
            Assert.Null(wrDb);
            Assert.Equal("HY000", wrState);
            Assert.Equal(-1032, wrErr);

            Assert.False(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: true, isTableInUse: null, out OdbcOpenDatabase? roDb, out string roState, out int roErr, out _, out _));
            Assert.Null(roDb);
            Assert.Equal("HY000", roState);
            Assert.Equal(-1032, roErr);
        }
        File.Delete(lockPath);

        // 2c. Read-only .laccdb/.ldb blocks writable ODBC open, while ReadOnly=1 ODBC still succeeds cleanly.
        File.WriteAllBytes(lockPath, []);
        File.SetAttributes(lockPath, FileAttributes.ReadOnly);
        try
        {
            Assert.False(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? wrDb, out _, out int wrErr, out _, out _));
            Assert.Null(wrDb);
            Assert.Equal(-1032, wrErr);

            Assert.True(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: true, isTableInUse: null, out OdbcOpenDatabase? roDb, out _, out _, out _, out _));
            Assert.NotNull(roDb);
            using (roDb)
            {
                Assert.True(roDb!.IsReadOnly);
                Assert.False(roDb.Session.HasExternalLockFile);
            }
        }
        finally
        {
            File.SetAttributes(lockPath, FileAttributes.Normal);
            File.Delete(lockPath);
        }
    }

    // -------------------------------------------------------------------------
    // 3. Paired conflicts between DAO / ADO <-> OLE DB <-> ODBC
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void PairedConflicts_BetweenDaoAdoOleDbAndOdbc_RespectExclusiveAndSharedPageLocks(string ext, int version)
    {
        string path = CreateSampleDatabase(ext, version);
        DBEngineObject eng = CreateDaoEngine(fresh: true);

        // 3a. Live writable OLE DB blocks DAO exclusive and ADO exclusive, and coexists with ODBC on .laccdb/.ldb.
        Assert.Equal(HResults.S_OK, TryInitializeOleDb(path, out nint oleDso, OleDbConstants.DB_MODE_READWRITE));
        try
        {
            OleDbDataSourceObject oleObj = ComObject.Recover<OleDbDataSourceObject>(oleDso);

            // DAO exclusive open MUST fail (3704 on ACCDB via active .laccdb slot, 3045 on MDB).
            WorkspacesObject wss = Recover<WorkspacesObject>(Ok(Get(eng, "Workspaces")));
            WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(wss, "Item", 0)));
            CallResult daoExcl = Method(ws, "OpenDatabase", path, true, false);
            Assert.NotNull(daoExcl.Failure);
            Assert.Equal(ext == ".accdb" ? 3704 : 3045, daoExcl.Failure!.Number);

            // ADO Mode=12 (adModeShareExclusive) MUST fail.
            AdoConnectionObject adoExcl = CreateAdoConnection();
            Put(adoExcl, "Mode", 12);
            CallResult adoOpen = Method(adoExcl, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};");
            Assert.NotNull(adoOpen.Failure);

            // Writable ODBC coexists alongside OLE DB and sees OLE DB's external page lock!
            Assert.True(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? odbcDb, out _, out _, out _, out _));
            using (odbcDb!)
            {
                Assert.True(oleObj.Database!.Session.TryAcquireExternalPageLock(15, LockWaitPolicy.NoWait, out _, out _));
                try
                {
                    bool odbcGot = odbcDb!.Session.TryAcquireExternalPageLock(15, LockWaitPolicy.NoWait, out _, out _, out ExternalPageLockConflict conflict);
                    Assert.False(odbcGot);
                    Assert.Equal(ExternalPageLockConflict.PageLocked, conflict);
                }
                finally
                {
                    oleObj.Database.Session.ReleaseExternalPageLock(15);
                }
            }
        }
        finally
        {
            ComRelease(oleDso);
        }

        // 3b. Live writable ODBC blocks DAO exclusive, ADO exclusive, and OLE DB exclusive.
        Assert.True(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? liveOdbc, out _, out _, out _, out _));
        using (liveOdbc!)
        {
            WorkspacesObject wss = Recover<WorkspacesObject>(Ok(Get(eng, "Workspaces")));
            WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(wss, "Item", 0)));
            CallResult daoExcl = Method(ws, "OpenDatabase", path, true, false);
            Assert.NotNull(daoExcl.Failure);
            Assert.Equal(ext == ".accdb" ? 3704 : 3045, daoExcl.Failure!.Number);

            AdoConnectionObject adoExcl = CreateAdoConnection();
            Put(adoExcl, "Mode", 12);
            CallResult adoOpen = Method(adoExcl, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};");
            Assert.NotNull(adoOpen.Failure);

            int oleExclHr = TryInitializeOleDb(path, out nint oleExclDso, OleDbConstants.DB_MODE_SHARE_EXCLUSIVE);
            ComRelease(oleExclDso);
            Assert.Equal(OleDbHResults.E_FAIL, oleExclHr);
        }

        // 3c. Live OLE DB exclusive blocks DAO, ADO, and ODBC.
        Assert.Equal(HResults.S_OK, TryInitializeOleDb(path, out nint oleExclHolder, OleDbConstants.DB_MODE_SHARE_EXCLUSIVE));
        try
        {
            WorkspacesObject wss = Recover<WorkspacesObject>(Ok(Get(eng, "Workspaces")));
            WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(wss, "Item", 0)));
            CallResult daoShared = Method(ws, "OpenDatabase", path, false, false);
            Assert.NotNull(daoShared.Failure);
            Assert.Equal(3045, daoShared.Failure!.Number);

            AdoConnectionObject adoShared = CreateAdoConnection();
            CallResult adoOpen = Method(adoShared, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};");
            Assert.NotNull(adoOpen.Failure);

            Assert.False(OdbcOpenDatabase.TryOpen(path, "", isReadOnly: false, isTableInUse: null, out OdbcOpenDatabase? odbcBlocked, out _, out _, out _, out _));
            Assert.Null(odbcBlocked);
        }
        finally
        {
            ComRelease(oleExclHolder);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Hardened ComDatabaseSession, SessionFile, and recovery quarantine invariants
    // -------------------------------------------------------------------------

    [Fact]
    public void ComDatabaseSession_NullLockFile_NeverSilentlySucceedsForWritableShared_AndSessionFileRefusesSilentSharedReadOnlyUpgrade()
    {
        string path = CreateSampleDatabase(".accdb", DbVersion120);

        // 4a. SessionFile opened SharedReadOnly MUST refuse silent TakeWriterLease upgrade.
        using (SessionFile roFile = SessionFile.Open(path, Admission.SharedReadOnly, out _)!)
        {
            PageCache roCache = roFile.CreateCache(FormatDescriptor.Jet4Family.PageSize, 16);
            using (PagePin? p0 = roCache.Pin(0).Pin)
            {
                Assert.NotNull(p0);
            }
            string? leaseFail = roFile.TakeWriterLease(roCache, [0UL]);
            Assert.NotNull(leaseFail);
            Assert.Contains("SharedReadOnly", leaseFail, StringComparison.Ordinal);
            Assert.False(roFile.Writable);
        }

        // 4b. Writable shared ComDatabaseSession with lockFile: null MUST refuse external page/row/table locks & Writable().
        SessionFile rawFile = SessionFile.Open(path, Admission.SharedReadWrite, out _)!;
        byte[] header = new byte[4096];
        Assert.Equal(TransferStatus.Complete, rawFile.ReadAt(0, header).Status);
        Assert.Equal(ProfileRefusal.None, ProfileSelector.Select(header, out FileProfile? profile));
        FormatDescriptor fmt = profile!.Descriptor;
        Assert.True(DatabaseProtection.TryAuthenticate(header, null, out _, out IFormatPageCipher cipher, out _, fmt));
        ulong pages = rawFile.GetExtent() / (ulong)fmt.PageSize;
        PageCache cache = rawFile.CreateCache(fmt.PageSize, 16, null, cipher, out EncryptedDatabaseFile enc);
        CatalogSnapshot catalog = CatalogBootstrap.Open(cache, fmt, pages, out _, readProperties: true)!;

        var writableNoLock = new ComDatabaseSession(
            rawFile,
            lockFile: null,
            cache,
            profile,
            DatabaseHeader.Decode(header, fmt),
            pages,
            catalog,
            readOnly: false,
            "NoLockTest",
            exclusive: false,
            encryptedFile: enc);
        try
        {
            Assert.False(writableNoLock.TryAcquireExternalPageLock(2, LockWaitPolicy.NoWait, out _, out _, out ExternalPageLockConflict pageConflict));
            Assert.Equal(ExternalPageLockConflict.PageLocked, pageConflict);

            Assert.False(writableNoLock.TryAcquireExternalRowLock(2, 0, LockWaitPolicy.NoWait, out _, out _, out ExternalPageLockConflict rowConflict));
            Assert.Equal(ExternalPageLockConflict.PageLocked, rowConflict);

            Assert.False(writableNoLock.TryAcquireExternalTableDenyWriteLock(2, LockWaitPolicy.NoWait, out ExternalTableLockConflict dwConflict, out _, out _));
            Assert.Equal(ExternalTableLockConflict.InUse, dwConflict);

            Assert.False(writableNoLock.TryAcquireExternalTableExclusiveLock(2, LockWaitPolicy.NoWait, out bool acqExcl, out _, out _));
            Assert.False(acqExcl);

            Assert.False(writableNoLock.TryAcquireExternalTableOpenLock(2, LockWaitPolicy.NoWait, readOnly: false, isTableType: false, out _, out ExternalTableLockConflict openConflict, out _, out _));
            Assert.Equal(ExternalTableLockConflict.InUse, openConflict);

            Assert.False(writableNoLock.TryAcquireExternalTableOpenLock(2, LockWaitPolicy.NoWait, readOnly: true, isTableType: false, out _, out ExternalTableLockConflict roOpenConflict, out _, out _));
            Assert.Equal(ExternalTableLockConflict.InUse, roOpenConflict);

            Assert.False(writableNoLock.TryProbeExternalTableForWrite(2, LockWaitPolicy.NoWait, out ExternalTableLockConflict writeProbeConflict, out _, out _));
            Assert.Equal(ExternalTableLockConflict.InUse, writeProbeConflict);

            Assert.False(writableNoLock.TryProbeExternalTableNotExclusivelyLocked(2, LockWaitPolicy.NoWait, out _, out _));

            Assert.Null(writableNoLock.Writable([0UL], out string? writeFail));
            Assert.Contains("no companion lock file", writeFail, StringComparison.Ordinal);

            // AdmitWriter(null) on a non-exclusive session without a lock file must throw rather than leaving writable+no-lock.
            Assert.Throws<InvalidOperationException>(() => writableNoLock.AdmitWriter(null));

            // QuarantineUnresolvedRecovery closes ordinary admission on Cache and blocks Writable with the quarantine reason.
            writableNoLock.QuarantineUnresolvedRecovery("injected unresolved rekey rollback");
            Assert.True(writableNoLock.IsRecoveryQuarantined);
            Assert.Equal("injected unresolved rekey rollback", writableNoLock.RecoveryQuarantineReason);
            Assert.True(writableNoLock.Cache.IsOrdinaryAdmissionClosed);
            Assert.Null(writableNoLock.Writable([0UL], out string? qFail));
            Assert.Equal("injected unresolved rekey rollback", qFail);
        }
        finally
        {
            writableNoLock.DisposeAll();
            enc.Dispose();
        }

        // 4b-ii. AdmitWriter on a shared RO session with null lockFile promotes writerSlot into _lockFile/_nativeLocks,
        // and calling AdmitWriter after DisposeAll disposes writerSlot without leaking .laccdb.
        SessionFile roPromoteFile = SessionFile.Open(path, Admission.SharedReadWrite, out _)!;
        PageCache roPromoteCache = roPromoteFile.CreateCache(fmt.PageSize, 16, null, cipher, out EncryptedDatabaseFile roPromoteEnc);
        CatalogSnapshot roPromoteCat = CatalogBootstrap.Open(roPromoteCache, fmt, pages, out _, readProperties: true)!;
        var roPromoteSession = new ComDatabaseSession(
            roPromoteFile,
            lockFile: null,
            roPromoteCache,
            profile,
            DatabaseHeader.Decode(header, fmt),
            pages,
            roPromoteCat,
            readOnly: true,
            "PromoteTest",
            exclusive: false,
            encryptedFile: roPromoteEnc);
        try
        {
            Assert.False(roPromoteSession.HasExternalLockFile);
            LockFile promotedSlot = LockFile.Join(path, Environment.MachineName, "Admin", out _)!;
            roPromoteSession.AdmitWriter(promotedSlot);
            Assert.False(roPromoteSession.ReadOnly);
            Assert.True(roPromoteSession.HasExternalLockFile);
            Assert.True(roPromoteSession.TryAcquireExternalPageLock(7, LockWaitPolicy.NoWait, out _, out _));
            roPromoteSession.ReleaseExternalPageLock(7);
        }
        finally
        {
            roPromoteSession.DisposeAll();
            roPromoteEnc.Dispose();
        }
        Assert.False(File.Exists(LockFile.PathFor(path)));

        // Calling AdmitWriter on a disposed session disposes writerSlot cleanly and throws ObjectDisposedException.
        LockFile lateSlot = LockFile.Join(path, Environment.MachineName, "Admin", out _)!;
        Assert.Throws<ObjectDisposedException>(() => roPromoteSession.AdmitWriter(lateSlot));
        Assert.False(File.Exists(LockFile.PathFor(path)));

        // 4c. Genuinely exclusive session with lockFile: null skips external range locks cleanly.
        SessionFile exclFile = SessionFile.Open(path, Admission.Exclusive, out _)!;
        PageCache exclCache = exclFile.CreateCache(fmt.PageSize, 16, null, cipher, out EncryptedDatabaseFile exclEnc);
        CatalogSnapshot exclCat = CatalogBootstrap.Open(exclCache, fmt, pages, out _, readProperties: true)!;
        var exclSession = new ComDatabaseSession(
            exclFile,
            lockFile: null,
            exclCache,
            profile,
            DatabaseHeader.Decode(header, fmt),
            pages,
            exclCat,
            readOnly: false,
            "ExclTest",
            exclusive: true,
            encryptedFile: exclEnc);
        try
        {
            Assert.True(exclSession.TryAcquireExternalPageLock(2, LockWaitPolicy.NoWait, out _, out _));
            Assert.True(exclSession.TryAcquireExternalRowLock(2, 0, LockWaitPolicy.NoWait, out _, out _, out _));
            Assert.NotNull(exclSession.Writable([0UL], out string? exclWriteFail));
            Assert.Null(exclWriteFail);
        }
        finally
        {
            exclSession.DisposeAll();
            exclEnc.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // 5. DAO & ADO LockFile.Join precedes CatalogBootstrap.Open & cleans up on failure
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(".accdb", DbVersion120)]
    [InlineData(".mdb", DbVersion40)]
    public void DaoAndAdo_JoinPrecedesCatalogBootstrap_AndCleansUpLockSlotOnBootstrapFailure(string ext, int version)
    {
        string path = CreateSampleDatabase(ext, version);
        string lockPath = LockFile.PathFor(path);
        CorruptCatalogPage2(path);

        DBEngineObject eng = CreateDaoEngine(fresh: true);
        WorkspacesObject wss = Recover<WorkspacesObject>(Ok(Get(eng, "Workspaces")));
        WorkspaceObject ws = Recover<WorkspaceObject>(Ok(Get(wss, "Item", 0)));

        // 5a. With an exclusively locked .laccdb/.ldb AND a corrupted catalog, BOTH DAO and ADO MUST report
        // the lock-file join failure (proving LockFile.Join ran BEFORE CatalogBootstrap.Open).
        File.WriteAllBytes(lockPath, []);
        using (WindowsFile lockHolder = WindowsFile.Open(lockPath, Admission.Exclusive).File!)
        {
            CallResult daoLockFirst = Method(ws, "OpenDatabase", path, false, false);
            Assert.NotNull(daoLockFirst.Failure);
            Assert.Contains("lock file cannot be joined", daoLockFirst.Failure!.Description, StringComparison.OrdinalIgnoreCase);

            AdoConnectionObject adoCn = CreateAdoConnection();
            CallResult adoLockFirst = Method(adoCn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};");
            Assert.NotNull(adoLockFirst.Failure);
            Assert.Contains("lock file cannot be joined", adoLockFirst.Failure!.Description, StringComparison.OrdinalIgnoreCase);
        }
        File.Delete(lockPath);

        // 5b. With a read-only .laccdb/.ldb AND a corrupted catalog, DAO returns 3051 (RW) / 3050 (RO) before catalog failure.
        File.WriteAllBytes(lockPath, []);
        File.SetAttributes(lockPath, FileAttributes.ReadOnly);
        try
        {
            CallResult daoRw = Method(ws, "OpenDatabase", path, false, false);
            Assert.NotNull(daoRw.Failure);
            Assert.Equal(3051, daoRw.Failure!.Number);

            CallResult daoRo = Method(ws, "OpenDatabase", path, false, true);
            Assert.NotNull(daoRo.Failure);
            Assert.Equal(3050, daoRo.Failure!.Number);
        }
        finally
        {
            File.SetAttributes(lockPath, FileAttributes.Normal);
            File.Delete(lockPath);
        }

        // 5c. With a writable directory and corrupted catalog, DAO and ADO join then fail CatalogBootstrap.Open
        // and MUST cleanly dispose the joined lock slot (leaving zero orphaned .laccdb/.ldb on disk).
        Assert.False(File.Exists(lockPath));
        CallResult daoCatFail = Method(ws, "OpenDatabase", path, false, false);
        Assert.NotNull(daoCatFail.Failure);
        Assert.Contains("catalog cannot be read", daoCatFail.Failure!.Description, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(lockPath));

        AdoConnectionObject adoCatCn = CreateAdoConnection();
        CallResult adoCatFail = Method(adoCatCn, "Open", $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={path};");
        Assert.NotNull(adoCatFail.Failure);
        Assert.Contains("catalog cannot be read", adoCatFail.Failure!.Description, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(lockPath));

        // 5d. DAO linked-table target open (Database.cs:3067-3081) also joins .laccdb/.ldb before catalog bootstrap
        // and cleanly disposes the slot if the target's catalog bootstrap fails.
        string frontEndPath = TempPath(ext);
        DatabaseObject fe = CreateDaoDatabase(frontEndPath, version);
        try
        {
            // Create a valid linked table pointing to a live backend first, then corrupt the backend's page 2.
            string liveTarget = CreateSampleDatabase(ext, version);
            string liveTargetLock = LockFile.PathFor(liveTarget);
            DispatchObject td = Recover<DispatchObject>(Ok(Method(fe, "CreateTableDef", "LinkedItems")));
            Ok(Put(td, "Connect", $";DATABASE={liveTarget}"));
            Ok(Put(td, "SourceTableName", "Items"));
            DispatchObject tdfs = Recover<DispatchObject>(Ok(Get(fe, "TableDefs")));
            Ok(Method(tdfs, "Append", td));
            Ok(Method(fe, "Close"));

            CorruptCatalogPage2(liveTarget);
            DatabaseObject feReopen = OpenDaoPath(frontEndPath, exclusive: false, readOnly: false, engine: eng);
            try
            {
                // Exclusively locked .laccdb/.ldb (Win32 32) on linked target -> maps to DAO 3045 BEFORE catalog failure.
                File.WriteAllBytes(liveTargetLock, []);
                using (WindowsFile targetLockHolder = WindowsFile.Open(liveTargetLock, Admission.Exclusive).File!)
                {
                    CallResult linkedLockFail = Method(feReopen, "OpenRecordset", "LinkedItems", DbOpenDynaset);
                    Assert.NotNull(linkedLockFail.Failure);
                    Assert.Equal(3045, linkedLockFail.Failure!.Number);
                }
                File.Delete(liveTargetLock);

                // Read-only .laccdb/.ldb (Win32 5) on linked target -> lock-file join failure fires BEFORE catalog failure.
                File.WriteAllBytes(liveTargetLock, []);
                File.SetAttributes(liveTargetLock, FileAttributes.ReadOnly);
                try
                {
                    CallResult linkedRoLockFail = Method(feReopen, "OpenRecordset", "LinkedItems", DbOpenDynaset);
                    Assert.NotNull(linkedRoLockFail.Failure);
                    Assert.Contains("lock file could not be joined (Win32 5)", linkedRoLockFail.Failure!.Description, StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    File.SetAttributes(liveTargetLock, FileAttributes.Normal);
                    File.Delete(liveTargetLock);
                }

                // Writable directory + corrupted target catalog -> fails catalog bootstrap and leaves zero orphaned lock file.
                CallResult linkedCatFail = Method(feReopen, "OpenRecordset", "LinkedItems", DbOpenDynaset);
                Assert.NotNull(linkedCatFail.Failure);
                Assert.Contains("catalog unreadable", linkedCatFail.Failure!.Description, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(liveTargetLock));
            }
            finally
            {
                Ok(Method(feReopen, "Close"));
            }
        }
        finally
        {
            if (!fe.Session.Closed)
            {
                Ok(Method(fe, "Close"));
            }
        }
    }
}
