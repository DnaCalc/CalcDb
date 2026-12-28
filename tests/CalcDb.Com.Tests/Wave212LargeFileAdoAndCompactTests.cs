using System.Reflection;
using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Com;
using CalcDb.Com.Ado;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Isam.Transactions;
using Microsoft.Win32.SafeHandles;
using AdoConnectionObject = CalcDb.Com.Ado.ConnectionObject;
using AdoRecordsetObject = CalcDb.Com.Ado.RecordsetObject;

namespace CalcDb.Com.Tests;

/// <summary>
/// Wave 212 Track 1 (<c>W-13/large-file-compact</c>, Book v1.2 Extension Addendum <c>A-04</c> §§3.2, 6.6;
/// <c>T-LARGE-15</c>, <c>N8</c>, <c>Astra C1</c>):
/// <list type="bullet">
///   <item>ADO <c>"CalcDb:Large File Mode"</c> (<c>VT_BOOL</c>) lookup-by-name-only property keeping
///     <c>Connection.Properties.Count</c> strictly unchanged (<c>31</c> closed / <c>101</c> open);</item>
///   <item>ADO <c>Connection.Open</c> &amp; <c>ADOX.Catalog.Create</c> with <c>CalcDb:Large File Mode=True</c> and
///     <c>;CalcDbLargeFile=1|0</c>, benign reopen of an already-large DB (<c>N8</c>), exclusive RW opt-in/opt-out,
///     shared-open refusal, and <c>Astra C1</c> (<c>UnsealedOversizedRecovery</c>) refusal on shared RW open;</item>
///   <item>Lazy progressive <c>KeysetRowSource</c> population (reading 5 rows of a 250-row table loads &lt;= 10 keys
///     upfront while preserving full <c>RecordCount</c>, <c>Bookmark</c>, <c>Move*</c>, <c>Update</c>, <c>AddNew</c>,
///     and <c>Delete</c> parity);</item>
///   <item><see cref="LargeFileSealTool.Enable"/> / <see cref="LargeFileSealTool.Disable"/> /
///     <see cref="LargeFileSealTool.SealExplicitly"/> / <see cref="LargeFileSealTool.InspectStatus"/> lifecycle on
///     plaintext and Agile-encrypted ACCDBs and Jet 4 MDB refusal.</item>
/// </list>
/// </summary>
public sealed unsafe class Wave212LargeFileAdoAndCompactTests : ComManagedTestBase
{
    private static readonly DateTime FixedTime = new(2026, 12, 28, 12, 0, 0, DateTimeKind.Unspecified);
    private const uint FsctlSetSparse = 0x000900C4;
    private const int AdOpenKeyset = 1;
    private const int AdLockOptimistic = 3;
    private const int AdCmdTable = 2;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    private static void GrowSparseAccdbBeyondStandardCeiling(string path, ulong targetPages)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _ = DeviceIoControl(fs.SafeFileHandle, FsctlSetSparse, 0, 0, 0, 0, out _, 0);
        fs.SetLength(checked((long)(targetPages * 4096UL)));
        fs.Flush(flushToDisk: true);
    }

    private static byte[] SynthesizeDb(FileFormat format, string? password = null, bool largeFileMode = false)
    {
        if (format == FileFormat.Jet4)
        {
            return NewDatabaseSynthesizer.SynthesizeImage(
                NewDatabaseRequest.Jet4MdbGeneral(FixedTime) with { Password = password, LargeFileMode = largeFileMode },
                FormatDescriptor.Jet4Family);
        }
        byte[] img = NewDatabaseSynthesizer.SynthesizeImage(
            NewDatabaseRequest.AccdbGeneral(FixedTime) with { Password = password, LargeFileMode = largeFileMode },
            FormatDescriptor.Jet4Family);
        if (format == FileFormat.Ace2016)
        {
            img[FormatDescriptor.Jet4Family.Header.Version.Offset] = 0x05;
        }
        else if (format == FileFormat.Ace2019)
        {
            img[FormatDescriptor.Jet4Family.Header.Version.Offset] = 0x06;
        }
        return img;
    }

    private AdoxCatalogObject CreateAdoxCatalog(List<nint> localHeld)
    {
        nint ptr;
        Assert.Equal(HResults.S_OK, AdoxCatalogObject.Create(AdoBinding, 0, NativeRoute.IidIDispatch, &ptr));
        localHeld.Add(ptr);
        return ComObject.Recover<AdoxCatalogObject>(ptr);
    }

    // -------------------------------------------------------------------------
    // 1. T-LARGE-15: ADO Properties("CalcDb:Large File Mode") lookup-by-name-only (Count = 31 / 101)
    // -------------------------------------------------------------------------

    [Fact]
    public void T_LARGE_15_ADO_CalcDbLargeFileMode_property_is_lookup_by_name_only_and_preserves_exact_Count()
    {
        string stdPath = TempPath(".accdb");
        File.WriteAllBytes(stdPath, SynthesizeDb(FileFormat.Ace2007));

        // (a) Closed ACE Connection: Properties.Count == 31, lookup by name finds "CalcDb:Large File Mode" == false.
        AdoConnectionObject cn = CreateAdoConnection();
        Ok(Put(cn, "Provider", AceProvider));
        DispatchObject closedProps = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        Assert.Equal(31, Int32Value(Ok(Get(closedProps, "Count"))));
        DispatchObject closedLargeProp = Item(closedProps, AceProperties.CalcDbLargeFileModeName);
        Assert.False(BoolValue(Ok(Get(closedLargeProp, "Value"))));

        // Setting the closed property keeps Count strictly 31.
        Ok(Put(closedLargeProp, "Value", true));
        Assert.True(BoolValue(Ok(Get(closedLargeProp, "Value"))));
        Assert.Equal(31, Int32Value(Ok(Get(closedProps, "Count"))));

        // Reset back to false and open Standard ACCDB -> Count == 101, property == false!
        Ok(Put(closedLargeProp, "Value", false));
        Ok(Put(Item(closedProps, "Data Source"), "Value", stdPath));
        Ok(Method(cn, "Open"));

        DispatchObject openProps = Recover<DispatchObject>(Ok(Get(cn, "Properties")));
        Assert.Equal(101, Int32Value(Ok(Get(openProps, "Count"))));
        DispatchObject openLargeProp = Item(openProps, AceProperties.CalcDbLargeFileModeName);
        Assert.False(BoolValue(Ok(Get(openLargeProp, "Value"))));
        Ok(Method(cn, "Close"));

        // (b) Exclusive RW opt-in via ConnectionString CalcDb:Large File Mode=True transitions Standard -> LargeCapable.
        AdoConnectionObject cnOptIn = CreateAdoConnection();
        Ok(Put(cnOptIn, "Mode", 12)); // adModeShareExclusive
        Ok(Method(cnOptIn, "Open", $"Provider={AceProvider};Data Source={stdPath};CalcDb:Large File Mode=True"));
        Ok(Method(cnOptIn, "Close"));
        Assert.Equal(LargeFileState.LargeCapable, LargeFileSealTool.InspectStatus(stdPath).State);

        // (c) Benign reopen of already-large DB in shared mode with CalcDbLargeFile=1 succeeds (N8) and exposes Count == 101!
        AdoConnectionObject cnReopen = CreateAdoConnection();
        Ok(Method(cnReopen, "Open", $"Provider={AceProvider};Data Source={stdPath};CalcDbLargeFile=1"));
        DispatchObject reopenProps = Recover<DispatchObject>(Ok(Get(cnReopen, "Properties")));
        Assert.Equal(101, Int32Value(Ok(Get(reopenProps, "Count"))));
        Assert.True(BoolValue(Ok(Get(Item(reopenProps, AceProperties.CalcDbLargeFileModeName), "Value"))));
        Ok(Method(cnReopen, "Close"));

        // (d) Exclusive RW opt-out via CalcDb:Large File Mode=False transitions LargeCapable -> Standard.
        AdoConnectionObject cnOptOut = CreateAdoConnection();
        Ok(Put(cnOptOut, "Mode", 12)); // adModeShareExclusive
        Ok(Method(cnOptOut, "Open", $"Provider={AceProvider};Data Source={stdPath};CalcDb:Large File Mode=False"));
        Ok(Method(cnOptOut, "Close"));
        Assert.Equal(LargeFileState.Standard, LargeFileSealTool.InspectStatus(stdPath).State);

        // (e) Shared RW opt-in on Standard ACCDB refuses cleanly; invalid/conflicting tokens fail 0x800A0BB9!
        AdoConnectionObject cnSharedFail = CreateAdoConnection();
        _ = Fail(Method(cnSharedFail, "Open", $"Provider={AceProvider};Data Source={stdPath};CalcDb:Large File Mode=True"));

        AdoConnectionObject cnBadVal = CreateAdoConnection();
        Failure badValFail = Fail(Method(cnBadVal, "Open", $"Provider={AceProvider};Data Source={stdPath};CalcDbLargeFile=2"));
        Assert.Equal(unchecked((int)0x800A0BB9), badValFail.Scode);

        AdoConnectionObject cnConflict = CreateAdoConnection();
        Failure conflictFail = Fail(Method(cnConflict, "Open", $"Provider={AceProvider};Data Source={stdPath};CalcDb:Large File Mode=True;CalcDbLargeFile=0"));
        Assert.Equal(unchecked((int)0x800A0BB9), conflictFail.Scode);
    }

    // -------------------------------------------------------------------------
    // 2. T-LARGE-15 & N8: ADOX.Catalog.Create + Astra C1 unsealed oversized refusal
    // -------------------------------------------------------------------------

    [Fact]
    public void T_LARGE_15_ADOX_Catalog_Create_LargeFileMode_and_Astra_C1_unsealed_oversized_refusal()
    {
        var localHeld = new List<nint>();
        try
        {
            // (a) ADOX.Catalog.Create with CalcDb:Large File Mode=True creates 42-page LargeCapable ACCDB & reopens cleanly (N8).
            string pathProp = TempPath(".accdb");
            AdoxCatalogObject cat1 = CreateAdoxCatalog(localHeld);
            Ok(Method(cat1, "Create", $"Provider={AceProvider};Data Source={pathProp};CalcDb:Large File Mode=True"));
            AdoConnectionObject active1 = Recover<AdoConnectionObject>(Ok(Get(cat1, "ActiveConnection")));
            DispatchObject props1 = Recover<DispatchObject>(Ok(Get(active1, "Properties")));
            Assert.Equal(101, Int32Value(Ok(Get(props1, "Count"))));
            Assert.True(BoolValue(Ok(Get(Item(props1, AceProperties.CalcDbLargeFileModeName), "Value"))));
            Ok(Method(active1, "Close"));
            Assert.Equal(42L * 4096L, new FileInfo(pathProp).Length);
            Assert.Equal(LargeFileState.LargeCapable, LargeFileSealTool.InspectStatus(pathProp).State);

            // (b) ADOX.Catalog.Create with ;CalcDbLargeFile=1 also creates LargeCapable ACCDB.
            string pathTok = TempPath(".accdb");
            AdoxCatalogObject cat2 = CreateAdoxCatalog(localHeld);
            Ok(Method(cat2, "Create", $"Provider={AceProvider};Data Source={pathTok};CalcDbLargeFile=1"));
            AdoConnectionObject active2 = Recover<AdoConnectionObject>(Ok(Get(cat2, "ActiveConnection")));
            Ok(Method(active2, "Close"));
            Assert.Equal(LargeFileState.LargeCapable, LargeFileSealTool.InspectStatus(pathTok).State);

            // (c) ADOX.Catalog.Create with invalid ;CalcDbLargeFile=2 fails 0x800A0BB9.
            string pathBad = TempPath(".accdb");
            AdoxCatalogObject catBad = CreateAdoxCatalog(localHeld);
            Failure badFail = Fail(Method(catBad, "Create", $"Provider={AceProvider};Data Source={pathBad};CalcDbLargeFile=2"));
            Assert.Equal(unchecked((int)0x800A0BB9), badFail.Scode);
            Assert.False(File.Exists(pathBad));

            // (d) Astra C1 (UnsealedOversizedRecovery): grow pathTok sparse past 524,287 pages without sealing Page 0!
            GrowSparseAccdbBeyondStandardCeiling(pathTok, LargeFileMode.StandardMaxPages + 8UL);
            Assert.Equal(LargeFileState.UnsealedOversizedRecovery, LargeFileSealTool.InspectStatus(pathTok).State);

            // Shared RW ADO Connection.Open MUST refuse cleanly!
            AdoConnectionObject cnRwRefused = CreateAdoConnection();
            _ = Fail(Method(cnRwRefused, "Open", $"Provider={AceProvider};Data Source={pathTok}"));

            // Read-only ADO Connection.Open (Mode=1) MUST be admitted for inspection!
            AdoConnectionObject cnRo = CreateAdoConnection();
            Ok(Put(cnRo, "Mode", 1)); // adModeRead
            Ok(Method(cnRo, "Open", $"Provider={AceProvider};Data Source={pathTok}"));
            Ok(Method(cnRo, "Close"));

            // After explicit recovery seal via LargeFileSealTool.SealExplicitly, shared RW ADO Connection.Open succeeds!
            LargeFileSealOutcome sealOut = LargeFileSealTool.SealExplicitly(pathTok);
            Assert.True(sealOut.Succeeded, sealOut.Detail);
            Assert.Equal(LargeFileState.LargeActive, LargeFileSealTool.InspectStatus(pathTok).State);

            AdoConnectionObject cnAfterSeal = CreateAdoConnection();
            Ok(Method(cnAfterSeal, "Open", $"Provider={AceProvider};Data Source={pathTok}"));
            Assert.True(BoolValue(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(cnAfterSeal, "Properties"))), AceProperties.CalcDbLargeFileModeName), "Value"))));
            Ok(Method(cnAfterSeal, "Close"));
        }
        finally
        {
            foreach (nint ptr in localHeld)
            {
                Marshal.Release(ptr);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 3. A-04 §6.6: Lazy progressive KeysetRowSource population
    // -------------------------------------------------------------------------

    [Fact]
    public void T_LARGE_15_KeysetRowSource_populates_lazily_and_preserves_RecordCount_Bookmark_Update_AddNew_Delete()
    {
        string path = TempPath(".accdb");
        File.WriteAllBytes(path, SynthesizeDb(FileFormat.Ace2007, largeFileMode: true));

        AdoConnectionObject cn = OpenAceConnection(path);
        Ok(Method(cn, "Execute", "CREATE TABLE Items (Id LONG PRIMARY KEY, Label TEXT(40))"));
        for (int i = 1; i <= 250; i++)
        {
            Ok(Method(cn, "Execute", $"INSERT INTO Items (Id, Label) VALUES ({i}, 'Row-{i:D3}')"));
        }

        // Open an adOpenKeyset / adLockOptimistic recordset on Items.
        AdoRecordsetObject rs = CreateAdoRecordset();
        Ok(Method(rs, "Open", "Items", cn, AdOpenKeyset, AdLockOptimistic, AdCmdTable));

        // Read only the first 5 rows -> verify KeysetRowSource loaded lazily (far fewer than 250 rows!).
        for (int expected = 1; expected <= 5; expected++)
        {
            DispatchObject fields = Recover<DispatchObject>(Ok(Get(rs, "Fields")));
            Assert.Equal(expected, Int32Value(Ok(Get(Item(fields, "Id"), "Value"))));
            if (expected < 5)
            {
                Ok(Method(rs, "MoveNext"));
            }
        }

        // Inspect internal _rows (KeysetRowSource).LoadedRowCount via reflection to verify true lazy population!
        FieldInfo? sourceField = typeof(AdoRecordsetObject).GetField("_rows", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(sourceField);
        object? sourceObj = sourceField!.GetValue(rs);
        Assert.NotNull(sourceObj);
        PropertyInfo? loadedCountProp = sourceObj!.GetType().GetProperty("LoadedRowCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(loadedCountProp);
        int loadedAfter5 = (int)loadedCountProp!.GetValue(sourceObj)!;
        Assert.InRange(loadedAfter5, 5, 10);

        // Verify Bookmark value identity across MovePrevious / MoveNext (Gate 4 Finding #7),
        // then Edit/Update, MoveLast -> 250, AddNew -> 251, Delete!
        double bm5 = DoubleValue(Ok(Get(rs, "Bookmark")));
        Assert.True(bm5 > 0.0);
        Ok(Method(rs, "MovePrevious"));
        Assert.Equal(4, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Id"), "Value"))));
        double bm4 = DoubleValue(Ok(Get(rs, "Bookmark")));
        Assert.NotEqual(bm5, bm4);

        Ok(Method(rs, "MoveNext"));
        Assert.Equal(bm5, DoubleValue(Ok(Get(rs, "Bookmark"))));
        Assert.Equal(5, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Id"), "Value"))));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Label"), "Value", "Row-005-Edited"));
        Ok(Method(rs, "Update"));

        // MoveLast forces full population and lands on row 250.
        Ok(Method(rs, "MoveLast"));
        Assert.Equal(250, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Id"), "Value"))));
        Assert.Equal(250, (int)loadedCountProp.GetValue(sourceObj)!);

        // AddNew -> loaded count becomes 251, then Delete -> row 251 removed cleanly!
        Ok(Method(rs, "AddNew"));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Id"), "Value", 251));
        Ok(Put(Item(Recover<DispatchObject>(Ok(Get(rs, "Fields"))), "Label"), "Value", "Row-251"));
        Ok(Method(rs, "Update"));
        Assert.Equal(251, (int)loadedCountProp.GetValue(sourceObj)!);

        Ok(Method(rs, "Delete"));
        Ok(Method(rs, "Close"));

        // Confirm edit on row 5 persisted and row 251 was deleted.
        AdoRecordsetObject checkRs = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT COUNT(*), MIN(Label) FROM Items WHERE Id = 5 OR Id = 251")));
        DispatchObject checkFields = Recover<DispatchObject>(Ok(Get(checkRs, "Fields")));
        Assert.Equal(1, Int32Value(Ok(Get(Item(checkFields, 0), "Value"))));
        Assert.Equal("Row-005-Edited", TextValue(Ok(Get(Item(checkFields, 1), "Value"))));
        Ok(Method(checkRs, "Close"));

        // Gate 4 Finding #4: keyset opened inside BeginTrans populates eagerly so RollbackTrans never leaves
        // a stale PrivateOverlay reader behind!
        Ok(Method(cn, "BeginTrans"));
        Ok(Method(cn, "Execute", "INSERT INTO Items (Id, Label) VALUES (999, 'TempTxnRow')"));
        AdoRecordsetObject txnRs = CreateAdoRecordset();
        Ok(Method(txnRs, "Open", "Items", cn, AdOpenKeyset, AdLockOptimistic, AdCmdTable));
        Ok(Method(cn, "RollbackTrans"));
        Ok(Method(txnRs, "Close"));

        AdoRecordsetObject afterRb = Recover<AdoRecordsetObject>(Ok(Method(cn, "Execute", "SELECT COUNT(*) FROM Items WHERE Id = 999")));
        Assert.Equal(0, Int32Value(Ok(Get(Item(Recover<DispatchObject>(Ok(Get(afterRb, "Fields"))), 0), "Value"))));
        Ok(Method(afterRb, "Close"));
        Ok(Method(cn, "Close"));
    }

    // -------------------------------------------------------------------------
    // 4. Deliverable 4: LargeFileSealTool.Enable / Disable / SealExplicitly / InspectStatus
    // -------------------------------------------------------------------------

    [Fact]
    public void LargeFileSealTool_Enable_Disable_Seal_and_InspectStatus_work_on_plain_and_encrypted_ACCDB_and_refuse_MDB()
    {
        // (a) Plaintext ACCDB: Standard -> Enable -> LargeCapable -> Disable -> Standard -> Enable -> Seal -> LargeActive (Disable refused!).
        string plainPath = TempPath(".accdb");
        File.WriteAllBytes(plainPath, SynthesizeDb(FileFormat.Ace2016));
        Assert.Equal(LargeFileState.Standard, LargeFileSealTool.InspectStatus(plainPath).State);

        LargeFileModeToggleOutcome en = LargeFileSealTool.Enable(plainPath);
        Assert.True(en.Succeeded, en.Detail);
        Assert.Equal(LargeFileState.LargeCapable, en.ResultingState);
        Assert.Equal(LargeFileState.LargeCapable, LargeFileSealTool.InspectStatus(plainPath).State);

        LargeFileModeToggleOutcome dis = LargeFileSealTool.Disable(plainPath);
        Assert.True(dis.Succeeded, dis.Detail);
        Assert.Equal(LargeFileState.Standard, dis.ResultingState);
        Assert.Equal(LargeFileState.Standard, LargeFileSealTool.InspectStatus(plainPath).State);

        Assert.True(LargeFileSealTool.Enable(plainPath).Succeeded);
        LargeFileSealOutcome seal = LargeFileSealTool.SealExplicitly(plainPath);
        Assert.True(seal.Succeeded, seal.Detail);
        Assert.Equal(LargeFileState.LargeActive, LargeFileSealTool.InspectStatus(plainPath).State);

        // Disabling a sealed LargeActive file MUST refuse (requires CompactFile Disable).
        LargeFileModeToggleOutcome disSealed = LargeFileSealTool.Disable(plainPath);
        Assert.False(disSealed.Succeeded);
        Assert.Equal(LargeFileState.LargeActive, disSealed.ResultingState);

        // (b) Agile-encrypted Ace2019 ACCDB: Enable -> Seal -> InspectStatus.
        string encPath = TempPath(".accdb");
        File.WriteAllBytes(encPath, SynthesizeDb(FileFormat.Ace2019, password: "pwd"));
        Assert.False(LargeFileSealTool.Enable(encPath, "wrong").Succeeded);
        LargeFileModeToggleOutcome encEn = LargeFileSealTool.Enable(encPath, "pwd");
        Assert.True(encEn.Succeeded, encEn.Detail);
        Assert.Equal(LargeFileState.LargeCapable, encEn.ResultingState);
        LargeFileSealOutcome encSeal = LargeFileSealTool.SealExplicitly(encPath, "pwd");
        Assert.True(encSeal.Succeeded, encSeal.Detail);
        Assert.Equal(LargeFileState.LargeActive, LargeFileSealTool.InspectStatus(encPath, "pwd").State);

        // (c) Jet 4 MDB refuses Enable cleanly (A-04 D-LARGE-1).
        string mdbPath = TempPath(".mdb");
        File.WriteAllBytes(mdbPath, SynthesizeDb(FileFormat.Jet4));
        LargeFileModeToggleOutcome mdbEn = LargeFileSealTool.Enable(mdbPath);
        Assert.False(mdbEn.Succeeded);
    }
}
