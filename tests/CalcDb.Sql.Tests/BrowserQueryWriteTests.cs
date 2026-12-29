using System.Globalization;
using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Catalog.Browser;
using CalcDb.Evidence;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Portable;
using CalcDb.Sql.Browser;
using CalcDb.Storage;
using CalcDb.Storage.Browser;
using CalcDb.Values;
using CalcDb.Values.Portable;
using CalcDb.Values.Scalar;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Book Construction Slice <c>W-08/browser-query-write</c> (<c>stzj</c>, <c>II-16 §24</c> F-221 line 690 &amp;
/// conditional inputs lines 744, 752, 759–761; <c>II-14 §§4–12</c>):
/// verifies writable browser opens (<c>WASM-OPEN</c>), dynamic ACCDB/MDB creation (<c>WASM-CREATE</c>,
/// <c>T-PLAT-65</c>), Access SQL SELECT/JOIN/GROUP BY/ORDER BY/saved QueryDef parity against native
/// <c>CalcDb.Sql</c>, bounded relational spill &amp; <c>F-165</c> joint memory accounting (<c>WASM-SPILL</c>,
/// <c>WASM-MEMORY</c>, <c>T-PLAT-06/15/16</c>), DML/DDL &amp; live <c>TransactionCoordinator</c> rollback
/// (<c>W-05/resolution-live-rollback</c>, <c>W-07/ddl-full-coverage</c>), and deterministic crash / quota /
/// broker-loss cuts (<c>WASM-CRASH</c>, <c>WASM-BROKER-LOSS</c>, <c>WASM-CANCEL</c>, <c>WASM-CLOSE</c>,
/// <c>R-CRASH-1: CRASH-RELATION</c>, <c>T-PLAT-13/17/20/65</c>).
/// Always exercises honest constructed-model provenance (<c>IsObservedBrowserRuntime = false</c>).
/// </summary>
public sealed unsafe class BrowserQueryWriteTests
{
    private const string BigSha = "37cb1596da09f7b6ba43f90571a8d381a057852eb7d762c73044c0a839134012";
    private const string RSql13bMainSha = "930a84695c32fb2984135ed60e828bf6f54288bcac39ced94ff8abeeb401100a";
    private const string CatQdAccdbSha = "54d09662048f566a7c2de5f0128cf3b8891a6e0452d18f60ec7a6f247b552616";
    private const string Sort3CorpusMdbSha = "3e2357003d810aa2065a6ce8ab49034dae83b23885abdeeacca3619087bccc0c";
    private const string ActAccdbSha = "a9991effea1dc52b7f857ef9a05a68573df00212d4f79e3ff2c21c01c8f674cd";

    private const string DbLangGeneral = ";LANGID=0x0409;CP=1252;COUNTRY=0";
    private const int DbVersion40 = 64;
    private const int DbVersion120 = 128;

    private static readonly ulong FixedCreationDateBits =
        BitConverter.DoubleToUInt64Bits(new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Unspecified).ToOADate());

    // ---- Shared Test Harness Helpers ----------------------------------------------------------------------------------

    private sealed class BrowserTestHarness : IDisposable
    {
        public BrowserTestHarness(
            BrowserDynamicCohortOptions? cohortOptions = null,
            BrowserQueryWriteOptions? queryWriteOptions = null,
            bool attachQueryWriteSeam = true,
            bool allowCreate = true,
            bool prestagedOnly = false,
            BrowserMemoryBudget? memoryBudget = null)
        {
            MemoryBudget = memoryBudget;
            LockCoordinator = cohortOptions?.LockCoordinator ?? new CooperatingWebLockCoordinator("opfs:default");
            Mount = new BrowserMount(
                mountId: "opfs-w90",
                hostAuthority: "opfs:default",
                rootLocator: "/db",
                mountIncarnation: 1,
                allowsDynamicAcquisition: !prestagedOnly,
                allowsCreate: allowCreate);
            NamespaceBackend = new InMemoryBrowserNamespaceBackend(Mount);

            BrowserDynamicCohortOptions effectiveCohortOpts = (cohortOptions ?? new BrowserDynamicCohortOptions()) with
            {
                LockCoordinator = LockCoordinator,
                MemoryBudget = memoryBudget ?? cohortOptions?.MemoryBudget,
            };
            Cohort = new BrowserDynamicBrokerCohort(Mount, NamespaceBackend, effectiveCohortOpts);
            Acquirer = new BrowserDynamicRouteAcquirer(Cohort, ownsCohort: false);
            RouteProvider = new BrowserDynamicPathRouteProvider(Acquirer, ownsAcquirer: false);

            if (attachQueryWriteSeam)
            {
                Func<BrowserDynamicBrokerCohort?> defaultProvider = () => Acquirer.Cohort;
                BrowserQueryWriteOptions effectiveQwOpts = (queryWriteOptions ?? new BrowserQueryWriteOptions()) with
                {
                    SpillBrokerCohortProvider = queryWriteOptions?.SpillBrokerCohortProvider ?? defaultProvider,
                    DateBitsProvider = queryWriteOptions?.DateBitsProvider ?? (() => FixedCreationDateBits),
                };
                QueryWriteSeam = new BrowserQueryWriteSeam(effectiveQwOpts);
            }

            ActiveDeploymentBinding binding = BuildBrowserBinding(prestagedOnly);
            PortableServiceResult<BrowserPortableCallerRuntime> rtRes = BrowserPortableCallerRuntime.TryCreateForBrowser(
                binding,
                RouteProvider,
                queryWriteSeam: QueryWriteSeam);
            Assert.True(rtRes.Succeeded, rtRes.Failure?.ToString());
            Runtime = rtRes.Value!;
            CallerDomain = Runtime.RuntimeDomain;

            PortableServiceResult<PortableObjectHandle> engHandleRes = Runtime.ActivateDbEngine(CallerDomain);
            Assert.True(engHandleRes.Succeeded, engHandleRes.Failure?.ToString());
            DbEngineHandle = engHandleRes.Value;
            DbEngine = Runtime.ResolveHandle<PortableDaoDbEngine>(DbEngineHandle, CallerDomain).Value!;
        }

        public BrowserMemoryBudget? MemoryBudget { get; }
        public CooperatingWebLockCoordinator LockCoordinator { get; }
        public BrowserMount Mount { get; }
        public InMemoryBrowserNamespaceBackend NamespaceBackend { get; }
        public BrowserDynamicBrokerCohort Cohort { get; }
        public BrowserDynamicRouteAcquirer Acquirer { get; }
        public BrowserDynamicPathRouteProvider RouteProvider { get; }
        public BrowserQueryWriteSeam? QueryWriteSeam { get; }
        public BrowserPortableCallerRuntime Runtime { get; }
        public DomainParticipantContext CallerDomain { get; }
        public PortableObjectHandle DbEngineHandle { get; }
        public PortableDaoDbEngine DbEngine { get; }

        public void RegisterFixture(string relativePath, string sha256, BrowserAccessRights rights = BrowserAccessRights.ReadWrite)
        {
            byte[] bytes = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(sha256);
            NamespaceBackend.RegisterFile(relativePath, bytes, rights);
        }

        public void Dispose()
        {
            Runtime.ReleaseHandle(DbEngineHandle, CallerDomain);
            Runtime.Dispose();
            RouteProvider.Dispose();
            Acquirer.Dispose();
            Cohort.Dispose();
        }
    }

    private static readonly AllocatorDomainDescriptor WasmAllocators = new(
        "wasm-bstr-alloc",
        "wasm-safearray-alloc",
        "wasm-taskmem-alloc",
        "wasm-internal-alloc");

    private static ActiveDeploymentBinding BuildBrowserBinding(bool prestagedOnly = false)
    {
        StorageRouteKind effectiveRoute = prestagedOnly ? StorageRouteKind.PrestagedDirectOnly : StorageRouteKind.BrokerOwnedHandle;
        return new ActiveDeploymentBinding
        {
            HostBinding = new HostBindingId(9001),
            ProgramGeneration = new ProgramGenerationId(1),
            TargetKind = DeploymentTargetKind.Wasm32Browser,
            TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
            MemoryDomain = new MemoryDomainId("wasm32-linear-1"),
            CallDomain = new CallDomainId("wasm32-call-1"),
            Allocators = WasmAllocators,
            RuntimeOwner = new RuntimeOwnerId("calcvba-wasm32-w90"),
            ExecutionProfile = new BrowserExecutionProfile
            {
                CallerWorkerId = "caller-worker-1",
                LifecycleSupervisorId = "window-supervisor",
                StorageBrokerId = prestagedOnly ? null : "storage-broker-1",
                StorageBrokerCanInvokeRuntime = false,
                SuspensionPolicy = SuspensionPolicy.BlockedCallerLocal,
                IsPrestagedOnly = prestagedOnly,
                DefaultDatabaseRoute = effectiveRoute,
            },
            StorageProfile = new StorageProfileDescriptor
            {
                RouteKind = effectiveRoute,
                ByteTransfers = ByteTransferSemantics.PositionedReadWriteWithProvedPrefix,
                LockAdmission = LockAdmissionSemantics.BrowserExclusiveSyncHandle,
                IncarnationIdentity = IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation,
                Enumeration = prestagedOnly
                    ? NamespaceEnumerationSemantics.FixedPrestagedSetOnly
                    : NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
                Updates = UpdateMutationSemantics.CreateAndInPlaceWrite,
                TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
                ObservedDurability = ObservedDurabilitySemantics.CloseDoesNotFlush,
                SupportsTruncate = true,
                EvidenceProvenance = "ConstructedModel:W-08/browser-query-write",
            },
            RetainedOwners = ["wasm-linear-mem", "opfs-w90-broker"],
        };
    }

    private static PortableDispParams PositionalArgs(params OwnedVariant[] values)
    {
        var args = new PortableDispatchArgument[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            args[i] = PortableDispatchArgument.FromValue(values[i]);
        }
        return PortableDispParams.FromLogicalOrder(positional: args);
    }

    private static PortableDispParams PropertyPutArg(OwnedVariant value) =>
        PortableDispParams.FromLogicalOrder(named: [(PortableHResults.DISPID_PROPERTYPUT, PortableDispatchArgument.FromValue(value))]);

    private static string CanonicalKey(BrowserTestHarness harness, string relativePath) =>
        harness.Mount.ResolvePath(relativePath, forCreate: true).CanonicalEntryKey!;

    private static List<string[]> DrainBrowserRecordset(PortableDaoRecordset rs)
    {
        List<string[]> rows = [];
        if (rs.Bof && rs.Eof)
        {
            return rows;
        }
        while (!rs.Eof)
        {
            string[] row = new string[rs.FieldCount];
            for (int c = 0; c < rs.FieldCount; c++)
            {
                PortableServiceResult<OwnedVariant?> valRes = rs.ReadFieldValue(c);
                Assert.True(valRes.Succeeded, valRes.Failure?.ToString());
                using OwnedVariant? owned = valRes.Value;
                row[c] = FormatOwnedVariant(owned);
            }
            rows.Add(row);
            PortableServiceFailure? moveFail = rs.MoveNext();
            Assert.Null(moveFail);
        }
        return rows;
    }

    private static List<string[]> DrainNativeSql(SqlFixture fixture, string sql)
    {
        using BoundSelect? plan = BoundSelect.Prepare(sql, fixture, out SqlFailure? bindFail);
        Assert.Null(bindFail);
        using SelectCursor? cursor = SelectCursor.Open(plan!, fixture, ResultKind.Snapshot, null, out SqlFailure? openFail);
        Assert.Null(openFail);

        List<string[]> rows = [];
        for (MoveOutcome m = cursor!.MoveFirst(); m == MoveOutcome.Moved; m = cursor.MoveNext())
        {
            string[] row = new string[cursor.Columns.Count];
            for (int c = 0; c < cursor.Columns.Count; c++)
            {
                Assert.True(cursor.Read(c, out NativeVariant v, out SqlFailure? readFail), readFail?.ToString());
                row[c] = FormatNativeVariant(in v);
            }
            rows.Add(row);
        }
        Assert.Null(cursor.FetchFailure);
        return rows;
    }

    private static string FormatOwnedVariant(OwnedVariant? v)
    {
        if (v is null || v.Type is VarType.Empty or VarType.Null)
        {
            return "<NULL>";
        }
        if (v.Type == (VarType.Array | VarType.UI1))
        {
            return PortableNativeValueCodec.TryReadByteArray(v, out byte[] b) ? "BIN:" + Convert.ToHexString(b) : "<BADBIN>";
        }
        return FormatNativeVariant(in *v.Pointer);
    }

    private static string FormatNativeVariant(in NativeVariant v)
    {
        return (VarType)v.Vt switch
        {
            VarType.Empty or VarType.Null => "<NULL>",
            VarType.Bool => ((short)v.Int64 != 0) ? "True" : "False",
            VarType.UI1 => ((byte)v.Int64).ToString(CultureInfo.InvariantCulture),
            VarType.I2 => ((short)v.Int64).ToString(CultureInfo.InvariantCulture),
            VarType.I4 => ((int)v.Int64).ToString(CultureInfo.InvariantCulture),
            VarType.I8 => v.Int64.ToString(CultureInfo.InvariantCulture),
            VarType.R4 => BitConverter.Int32BitsToSingle((int)v.Int64).ToString("R", CultureInfo.InvariantCulture),
            VarType.R8 => v.Double.ToString("R", CultureInfo.InvariantCulture),
            VarType.Date => "DATE:" + v.Int64.ToString("X16", CultureInfo.InvariantCulture),
            VarType.Currency => "CUR:" + v.Int64.ToString(CultureInfo.InvariantCulture),
            VarType.Bstr => v.Pointer == 0 ? string.Empty : new string(Bstrs.Chars(v.Pointer)),
            VarType.Decimal => FormatNativeDecimal(in v),
            _ => $"VT({v.Vt})",
        };
    }

    private static string FormatNativeDecimal(in NativeVariant v)
    {
        fixed (NativeVariant* ptr = &v)
        {
            byte* b = (byte*)ptr;
            DecimalLayout d = TargetDeclarations.WindowsX64.Decimal;
            byte scale = b[d.ScaleOffset];
            bool neg = (b[d.SignOffset] & 0x80) != 0;
            uint hi = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(b + d.High32Offset, 4));
            ulong lo = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(new ReadOnlySpan<byte>(b + d.Low64Offset, 8));
            return FormatDecimal(new DecimalValue(scale, neg, hi, lo));
        }
    }

    private static string FormatDecimal(DecimalValue dec) =>
        $"DEC:{(dec.Negative ? "-" : "+")}{dec.High32:X8}{dec.Low64:X16}s{dec.Scale}";

    // ---- 1. WASM-CREATE (T-PLAT-65) + DDL + DML + SELECT + Native Inspector.Inspect -----------------------------------

    [Theory]
    [InlineData("fresh.accdb", DbVersion120, FileFormat.Ace2007, "12.0", NewDatabaseSynthesizer.Accdb2007PageCount)]
    [InlineData("fresh.mdb", DbVersion40, FileFormat.Jet4, "4.0", NewDatabaseSynthesizer.Jet4MdbPageCount)]
    public void W08_WASM_CREATE_accdb_and_mdb_ddl_dml_select_and_native_inspector_zero_problems(
        string fileName,
        int versionOption,
        FileFormat expectedFormat,
        string expectedVersionText,
        int expectedInitialPages)
    {
        using var harness = new BrowserTestHarness();

        // Honest constructed-model provenance (R-WASM-1).
        Assert.False(harness.QueryWriteSeam!.IsObservedBrowserRuntime);
        Assert.False(harness.Runtime.IsObservedBrowserRuntime);
        Assert.False(harness.Cohort.IsObservedBrowserRuntime);

        // 1. CreateDatabase over F-161 mailbox via IDispatch (T-PLAT-05, T-PLAT-65, W-07/new-database-image).
        using OwnedVariant nameArg = OwnedVariant.FromText(fileName);
        using OwnedVariant locArg = OwnedVariant.FromText(DbLangGeneral);
        using OwnedVariant optArg = OwnedVariant.FromInt32(versionOption);
        PortableDispatchInvokeResult createDispatch = harness.Runtime.InvokeDispatchByName(
            harness.DbEngineHandle,
            harness.CallerDomain,
            "CreateDatabase",
            PortableInvokeKind.Method,
            PositionalArgs(nameArg, locArg, optArg));
        Assert.True(createDispatch.Succeeded, createDispatch.Failure?.ToString());
        Assert.NotNull(harness.DbEngine.LastCreationAttempt);
        Assert.True(harness.DbEngine.LastCreationAttempt!.PublicBindingPublished);
        Assert.True(harness.DbEngine.LastCreationAttempt.ImageWritesCompleted);
        Assert.True(harness.DbEngine.LastCreationAttempt.RequiredFlushCompleted);
        Assert.Equal(expectedInitialPages, harness.DbEngine.LastCreationAttempt.PreparedPageCount);

        using OwnedVariant dbHandleVar = createDispatch.ReturnValue!;
        PortableDaoDatabase db = harness.Runtime.ResolveHandleFromVariant<PortableDaoDatabase>(dbHandleVar, harness.CallerDomain).Value!;
        try
        {
            Assert.True(db.IsWritable);
            Assert.Equal(expectedFormat, db.Reader.Profile.Format);

            // Verify Database.Updatable = True and Database.Version via IDispatch.
            PortableDispatchInvokeResult updRes = harness.Runtime.InvokeDispatchByName(db.Handle, harness.CallerDomain, "Updatable", PortableInvokeKind.PropertyGet);
            Assert.True(updRes.Succeeded);
            using (updRes.ReturnValue)
            {
                Assert.True(PortableNativeValueCodec.TryReadBoolean(updRes.ReturnValue!, out bool upd) && upd);
            }

            PortableDispatchInvokeResult verRes = harness.Runtime.InvokeDispatchByName(db.Handle, harness.CallerDomain, "Version", PortableInvokeKind.PropertyGet);
            Assert.True(verRes.Succeeded);
            using (verRes.ReturnValue)
            {
                Assert.True(PortableNativeValueCodec.TryReadString(verRes.ReturnValue!, out string ver));
                Assert.Equal(expectedVersionText, ver);
            }

            // 2. Execute DDL (CREATE TABLE, CREATE INDEX) & DML (INSERT, UPDATE, DELETE) through Database.Execute (W-07/ddl-full-coverage).
            Assert.True(db.Execute("CREATE TABLE Items (ID LONG CONSTRAINT PK_Items PRIMARY KEY, Name TEXT(50), Qty LONG)").Succeeded);
            Assert.True(db.Execute("CREATE INDEX IX_Items_Name ON Items (Name)").Succeeded);
            Assert.Contains(db.VisibleTableEntries(), e => string.Equals(e.Name, "Items", StringComparison.OrdinalIgnoreCase));

            BrowserSqlExecuteResult ins1 = db.Execute("INSERT INTO Items (ID, Name, Qty) VALUES (1, 'Alpha', 10)");
            Assert.True(ins1.Succeeded, ins1.Failure?.ToString());
            Assert.Equal(1, ins1.RecordsAffected);
            Assert.Equal(1, db.RecordsAffected);

            Assert.True(db.Execute("INSERT INTO Items (ID, Name, Qty) VALUES (2, 'Beta', 20)").Succeeded);
            Assert.True(db.Execute("INSERT INTO Items (ID, Name, Qty) VALUES (3, 'Gamma', 30)").Succeeded);

            // Execute via IDispatch (Database.Execute).
            using OwnedVariant updSql = OwnedVariant.FromText("UPDATE Items SET Qty = Qty + 5 WHERE ID >= 2");
            PortableDispatchInvokeResult execDisp = harness.Runtime.InvokeDispatchByName(
                db.Handle,
                harness.CallerDomain,
                "Execute",
                PortableInvokeKind.Method,
                PositionalArgs(updSql));
            Assert.True(execDisp.Succeeded, execDisp.Failure?.ToString());
            Assert.Equal(2, db.RecordsAffected);

            BrowserSqlExecuteResult del = db.Execute("DELETE FROM Items WHERE ID = 1");
            Assert.True(del.Succeeded, del.Failure?.ToString());
            Assert.Equal(1, del.RecordsAffected);

            // 3. Query created/mutated table via OpenRecordset(SQL).
            PortableServiceResult<PortableDaoRecordset> rsRes = db.OpenRecordset(
                "SELECT ID, Name, Qty FROM Items ORDER BY ID",
                PortableDaoTypeCatalog.DbOpenSnapshot);
            Assert.True(rsRes.Succeeded, rsRes.Failure?.ToString());
            PortableDaoRecordset rs = rsRes.Value!;
            try
            {
                List<string[]> rows = DrainBrowserRecordset(rs);
                Assert.Equal(2, rows.Count);
                Assert.Equal(["2", "Beta", "25"], rows[0]);
                Assert.Equal(["3", "Gamma", "35"], rows[1]);
            }
            finally
            {
                rs.Close();
                rs.Release();
            }

            // 4. Export physical bytes & verify before close.
            db.Close();
        }
        finally
        {
            db.Release();
        }

        // 5. Verify exported native bytes with Inspector.Inspect (zero problems!) AND reopen in native WritableSqlFixture!
        Assert.True(harness.NamespaceBackend.TrySnapshotEntryBytes(fileName, out byte[]? exportedBytes));
        Assert.NotNull(exportedBytes);
        InspectionReport report = Inspector.Inspect(exportedBytes!);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Equal(expectedFormat, report.Profile!.Format);
        Assert.Equal(0, report.TrailingBytes);
        Assert.Empty(report.Problems);

        using var nativeVerify = new WritableSqlFixture(exportedBytes!);
        List<CapturedValue[]> nativeRows = nativeVerify.ReadSelect("SELECT ID, Name, Qty FROM Items ORDER BY ID");
        Assert.Equal(2, nativeRows.Count);
        Assert.Equal("2", nativeRows[0][0].Integer);
        Assert.Equal("25", nativeRows[0][2].Integer);
        Assert.Equal("3", nativeRows[1][0].Integer);
        Assert.Equal("35", nativeRows[1][2].Integer);

        // 6. Verify CreateDatabase refuses overwriting existing entry with DAO 3204 (T-PLAT-65).
        PortableServiceResult<PortableDaoDatabase> dupRes = harness.DbEngine.CreateDatabase(fileName, DbLangGeneral, versionOption);
        Assert.False(dupRes.Succeeded);
        Assert.Equal(PortableDaoErrorBridge.DaoHResult(3204), dupRes.Failure!.HResult);

        // Existing bytes remain completely untouched!
        Assert.True(harness.NamespaceBackend.TrySnapshotEntryBytes(fileName, out byte[]? afterDupBytes));
        Assert.Equal(exportedBytes, afterDupBytes);
        Assert.Equal(0, harness.Cohort.HandleTable.ActiveCount);
        Assert.False(harness.LockCoordinator.HasExclusiveHolder(CanonicalKey(harness, fileName)));
        Assert.Equal(0, harness.LockCoordinator.ActiveSharedCount(CanonicalKey(harness, fileName)));
    }

    [Fact]
    public void W08_WASM_CREATE_refuses_in_transaction_bad_locales_encrypted_and_without_seam()
    {
        // 1. With QueryWriteSeam attached: exact ACE error rules before touching namespace.
        using (var harness = new BrowserTestHarness())
        {
            // Active transaction -> DAO 3246 (r-cat-1/create-accdb-in-transaction).
            Assert.Null(harness.DbEngine.BeginTrans());
            PortableServiceResult<PortableDaoDatabase> inTxn = harness.DbEngine.CreateDatabase("intxn.accdb", DbLangGeneral, DbVersion120);
            Assert.False(inTxn.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3246), inTxn.Failure!.HResult);
            Assert.False(harness.NamespaceBackend.EntryExists("intxn.accdb"));
            Assert.Null(harness.DbEngine.Rollback());

            // Locale validation (r-sort-3/create-locale-spellings, r-q62-ready-gate).
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3001), harness.DbEngine.CreateDatabase("bad1.accdb", "", DbVersion120).Failure!.HResult);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3170), harness.DbEngine.CreateDatabase("bad2.accdb", "LANGID=0x0409", DbVersion120).Failure!.HResult);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3424), harness.DbEngine.CreateDatabase("bad3.accdb", ";", DbVersion120).Failure!.HResult);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3228), harness.DbEngine.CreateDatabase("bad4.accdb", ";LANGID=0x0000;CP=1252;COUNTRY=0", DbVersion120).Failure!.HResult);

            // Encrypted create refused honestly by name (W-L1 later slice).
            PortableServiceResult<PortableDaoDatabase> enc = harness.DbEngine.CreateDatabase("enc.accdb", ";LANGID=0x0409;CP=1252;COUNTRY=0;PWD=secret", DbVersion120);
            Assert.False(enc.Succeeded);
            Assert.Equal("NotModelled.BrowserEncryptedCreate", enc.Failure!.Code);
            Assert.False(harness.NamespaceBackend.EntryExists("enc.accdb"));
        }

        // 2. Without QueryWriteSeam (null): read-only refusals stay 100% intact for backwards compatibility.
        using (var roHarness = new BrowserTestHarness(attachQueryWriteSeam: false))
        {
            roHarness.RegisterFixture("ro.accdb", RSql13bMainSha, BrowserAccessRights.ReadOnly);
            Assert.Equal("NotImplemented.BrowserWritableOpen", roHarness.DbEngine.OpenDatabase("ro.accdb", readOnly: false).Failure!.Code);
            Assert.Equal("NotImplemented.BrowserCreateDatabase", roHarness.DbEngine.CreateDatabase("new.accdb", DbLangGeneral).Failure!.Code);

            PortableDaoDatabase roDb = roHarness.DbEngine.OpenDatabase("ro.accdb", readOnly: true).Value!;
            try
            {
                Assert.Equal("NotModelled.BrowserQueryOrWrite", roDb.OpenRecordset("SELECT * FROM GA", PortableDaoTypeCatalog.DbOpenSnapshot).Failure!.Code);
                Assert.Equal("NotImplemented.BrowserSqlExecute", roDb.Execute("DELETE FROM GA").Failure!.Code);
            }
            finally
            {
                roDb.Close();
                roDb.Release();
            }
        }
    }

    // ---- 2. Browser SQL Queries & Saved QueryDefs Parity vs Native CalcDb.Sql -----------------------------------------

    [Fact]
    public void W08_browser_sql_select_join_groupby_orderby_aggregates_and_saved_querydefs_match_native()
    {
        using var harness = new BrowserTestHarness();
        harness.RegisterFixture("main.accdb", RSql13bMainSha, BrowserAccessRights.ReadOnly);
        harness.RegisterFixture("qd.accdb", CatQdAccdbSha, BrowserAccessRights.ReadOnly);
        harness.RegisterFixture("sort3.mdb", Sort3CorpusMdbSha, BrowserAccessRights.ReadOnly);

        // A. Joins, GROUP BY, ORDER BY, aggregates over real frozen ACCDB (RSql13bMainSha).
        var nativeMain = new SqlFixture(RSql13bMainSha);
        PortableDaoDatabase browserMain = harness.DbEngine.OpenDatabase("main.accdb", readOnly: true).Value!;
        try
        {
            string[] queries =
            [
                "SELECT id, g, v FROM GA WHERE id <= 5 ORDER BY id",
                "SELECT g, Count(*) AS Cnt, Sum(v) AS Total, Min(v) AS MinV, Max(v) AS MaxV FROM GA GROUP BY g ORDER BY g",
                "SELECT DISTINCT g FROM GA ORDER BY g",
                "SELECT A.id, A.g, B.v FROM GA AS A INNER JOIN GA AS B ON A.id = B.id WHERE A.id <= 4 ORDER BY A.id",
            ];

            foreach (string sql in queries)
            {
                List<string[]> expected = DrainNativeSql(nativeMain, sql);
                PortableServiceResult<PortableDaoRecordset> rsRes = browserMain.OpenRecordset(sql, PortableDaoTypeCatalog.DbOpenSnapshot);
                Assert.True(rsRes.Succeeded, $"{sql}: {rsRes.Failure}");
                PortableDaoRecordset rs = rsRes.Value!;
                try
                {
                    List<string[]> actual = DrainBrowserRecordset(rs);
                    Assert.Equal(expected.Count, actual.Count);
                    for (int i = 0; i < expected.Count; i++)
                    {
                        Assert.Equal(expected[i], actual[i]);
                    }
                }
                finally
                {
                    rs.Close();
                    rs.Release();
                }
            }
        }
        finally
        {
            browserMain.Close();
            browserMain.Release();
        }

        // B. Saved QueryDef opened by name over real frozen ACCDB (CatQdAccdbSha).
        PortableDaoDatabase browserQd = harness.DbEngine.OpenDatabase("qd.accdb", readOnly: true).Value!;
        try
        {
            // Verify saved SELECT QueryDefs exist in CatQdAccdbSha and match native SqlFixture.
            byte[] qdBytes = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(CatQdAccdbSha);
            using var nativeQd = new WritableSqlFixture(qdBytes, readOnly: true);
            SavedQuery? selectQuery = nativeQd.CurrentSavedSelect();
            Assert.NotNull(selectQuery);

            string renderedSql = QuerySql.Render(selectQuery!).Text!;
            List<string[]> expectedQd = DrainNativeSql(new SqlFixture(CatQdAccdbSha), renderedSql);

            PortableServiceResult<PortableDaoRecordset> qdRsRes = browserQd.OpenRecordset(selectQuery!.Name, PortableDaoTypeCatalog.DbOpenSnapshot);
            Assert.True(qdRsRes.Succeeded, qdRsRes.Failure?.ToString());
            PortableDaoRecordset qdRs = qdRsRes.Value!;
            try
            {
                List<string[]> actualQd = DrainBrowserRecordset(qdRs);
                Assert.Equal(expectedQd.Count, actualQd.Count);
                for (int i = 0; i < expectedQd.Count; i++)
                {
                    Assert.Equal(expectedQd[i], actualQd[i]);
                }
            }
            finally
            {
                qdRs.Close();
                qdRs.Release();
            }
        }
        finally
        {
            browserQd.Close();
            browserQd.Release();
        }

        // C. Real frozen Jet 4 MDB query parity (Sort3CorpusMdbSha).
        var nativeMdb = new SqlFixture(Sort3CorpusMdbSha);
        PortableDaoDatabase browserMdb = harness.DbEngine.OpenDatabase("sort3.mdb", readOnly: true).Value!;
        try
        {
            CatalogEntry firstUserTable = browserMdb.VisibleTableEntries().First(e => (e.Flags & unchecked((int)0x80000000)) == 0);
            string mdbSql = $"SELECT TOP 5 * FROM [{firstUserTable.Name}]";
            List<string[]> expectedMdb = DrainNativeSql(nativeMdb, mdbSql);

            PortableServiceResult<PortableDaoRecordset> mdbRsRes = browserMdb.OpenRecordset(mdbSql, PortableDaoTypeCatalog.DbOpenSnapshot);
            Assert.True(mdbRsRes.Succeeded, mdbRsRes.Failure?.ToString());
            PortableDaoRecordset mdbRs = mdbRsRes.Value!;
            try
            {
                List<string[]> actualMdb = DrainBrowserRecordset(mdbRs);
                Assert.Equal(expectedMdb.Count, actualMdb.Count);
                for (int i = 0; i < expectedMdb.Count; i++)
                {
                    Assert.Equal(expectedMdb[i], actualMdb[i]);
                }
            }
            finally
            {
                mdbRs.Close();
                mdbRs.Release();
            }
        }
        finally
        {
            browserMdb.Close();
            browserMdb.Release();
        }
    }

    // ---- 3. WASM-OPEN Writable, WASM-IDENTITY Writer Exclusion, Recordset Edit & Live Rollback ------------------------

    [Fact]
    public void W08_WASM_OPEN_writer_exclusion_recordset_addnew_edit_delete_and_live_transaction_rollback()
    {
        using var harness = new BrowserTestHarness();
        harness.RegisterFixture("act.accdb", ActAccdbSha, BrowserAccessRights.ReadWrite);

        // 1. Open writable (ReadOnly=false) and verify WASM-IDENTITY writer exclusion: no concurrent reader/writer allowed.
        PortableServiceResult<PortableDaoDatabase> openRes = harness.DbEngine.OpenDatabase("act.accdb", exclusive: false, readOnly: false);
        Assert.True(openRes.Succeeded, openRes.Failure?.ToString());
        PortableDaoDatabase db = openRes.Value!;
        try
        {
            Assert.True(db.IsWritable);

            // Concurrent reader while writer is open MUST be refused cleanly without leaking broker handles.
            int handlesBefore = harness.Cohort.HandleTable.ActiveCount;
            PortableServiceResult<PortableDaoDatabase> overlapReader = harness.DbEngine.OpenDatabase("act.accdb", exclusive: false, readOnly: true);
            Assert.False(overlapReader.Succeeded);
            Assert.Equal(handlesBefore, harness.Cohort.HandleTable.ActiveCount);

            // Create clean test table for recordset & transaction tests.
            Assert.True(db.Execute("CREATE TABLE Ledger (ID LONG CONSTRAINT PK_Ledger PRIMARY KEY, Label TEXT(40), Amount LONG)").Succeeded);

            // 2. Recordset AddNew / Field.Value put (IDispatch + C#) / Update / Edit / Delete outside transaction.
            PortableServiceResult<PortableDaoRecordset> rsRes = db.OpenRecordset("Ledger", PortableDaoTypeCatalog.DbOpenTable);
            Assert.True(rsRes.Succeeded, rsRes.Failure?.ToString());
            PortableDaoRecordset rs = rsRes.Value!;
            try
            {
                Assert.True(rs.Updatable);
                Assert.Equal(0, rs.EditMode);

                // AddNew row 1 via C# API.
                Assert.Null(rs.AddNew());
                Assert.Equal(2, rs.EditMode);
                using (OwnedVariant vId = OwnedVariant.FromInt32(1))
                using (OwnedVariant vLbl = OwnedVariant.FromText("Initial"))
                using (OwnedVariant vAmt = OwnedVariant.FromInt32(100))
                {
                    Assert.Null(rs.WriteFieldValue("ID", vId));
                    Assert.Null(rs.WriteFieldValue("Label", vLbl));
                    Assert.Null(rs.WriteFieldValue("Amount", vAmt));
                }
                Assert.Null(rs.Update());
                Assert.Equal(0, rs.EditMode);

                // AddNew row 2 via IDispatch (AddNew, Fields("...").Value put, Update).
                Assert.True(harness.Runtime.InvokeDispatchByName(rs.Handle, harness.CallerDomain, "AddNew", PortableInvokeKind.Method).Succeeded);
                PortableDispatchInvokeResult fieldsRes = harness.Runtime.InvokeDispatchByName(rs.Handle, harness.CallerDomain, "Fields", PortableInvokeKind.PropertyGet);
                Assert.True(fieldsRes.Succeeded);
                using OwnedVariant fieldsHandleVar = fieldsRes.ReturnValue!;
                PortableDaoFields fieldsObj = harness.Runtime.ResolveHandleFromVariant<PortableDaoFields>(fieldsHandleVar, harness.CallerDomain).Value!;
                try
                {
                    PutFieldViaDispatch(harness, fieldsObj.Handle, "ID", OwnedVariant.FromInt32(2));
                    PutFieldViaDispatch(harness, fieldsObj.Handle, "Label", OwnedVariant.FromText("Second"));
                    PutFieldViaDispatch(harness, fieldsObj.Handle, "Amount", OwnedVariant.FromInt32(200));
                }
                finally
                {
                    fieldsObj.Release();
                }
                Assert.True(harness.Runtime.InvokeDispatchByName(rs.Handle, harness.CallerDomain, "Update", PortableInvokeKind.Method).Succeeded);

                // Edit row 1 -> Amount = 150.
                Assert.Null(rs.MoveFirst());
                Assert.Null(rs.Edit());
                Assert.Equal(1, rs.EditMode);
                using (OwnedVariant v150 = OwnedVariant.FromInt32(150))
                {
                    Assert.Null(rs.WriteFieldValue("Amount", v150));
                }
                Assert.Null(rs.Update());

                // 3. BeginTrans -> mutate via Recordset + SQL -> verify visible inside txn -> Rollback -> verify reverted!
                Assert.Null(harness.DbEngine.BeginTrans());
                Assert.Equal(1, harness.DbEngine.TransactionDepth);

                Assert.Null(rs.AddNew());
                using (OwnedVariant v3 = OwnedVariant.FromInt32(3))
                using (OwnedVariant vTmp = OwnedVariant.FromText("TempRolledBack"))
                using (OwnedVariant v999 = OwnedVariant.FromInt32(999))
                {
                    Assert.Null(rs.WriteFieldValue("ID", v3));
                    Assert.Null(rs.WriteFieldValue("Label", vTmp));
                    Assert.Null(rs.WriteFieldValue("Amount", v999));
                }
                Assert.Null(rs.Update());

                Assert.True(db.Execute("UPDATE Ledger SET Amount = 777 WHERE ID = 2").Succeeded);

                // Inside transaction: 3 rows visible, row 2 has Amount = 777!
                PortableDaoRecordset inTxnRs = db.OpenRecordset("SELECT ID, Label, Amount FROM Ledger ORDER BY ID", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
                try
                {
                    List<string[]> inTxnRows = DrainBrowserRecordset(inTxnRs);
                    Assert.Equal(3, inTxnRows.Count);
                    Assert.Equal(["2", "Second", "777"], inTxnRows[1]);
                    Assert.Equal(["3", "TempRolledBack", "999"], inTxnRows[2]);
                }
                finally
                {
                    inTxnRs.Close();
                    inTxnRs.Release();
                }

                // Live Rollback (W-05/resolution-live-rollback)!
                Assert.Null(harness.DbEngine.Rollback());
                Assert.Equal(0, harness.DbEngine.TransactionDepth);

                // After Rollback: only rows 1 (150) and 2 (200) exist!
                PortableDaoRecordset postRbRs = db.OpenRecordset("SELECT ID, Label, Amount FROM Ledger ORDER BY ID", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
                try
                {
                    List<string[]> postRbRows = DrainBrowserRecordset(postRbRs);
                    Assert.Equal(2, postRbRows.Count);
                    Assert.Equal(["1", "Initial", "150"], postRbRows[0]);
                    Assert.Equal(["2", "Second", "200"], postRbRows[1]);
                }
                finally
                {
                    postRbRs.Close();
                    postRbRs.Release();
                }

                // 4. BeginTrans -> Delete row 2 & AddNew row 4 -> CommitTrans(dbForceOSFlush = 1) (T-PLAT-17)!
                Assert.Null(harness.DbEngine.BeginTrans());
                Assert.Null(rs.MoveFirst());
                Assert.Null(rs.MoveNext()); // Row 2
                Assert.Null(rs.Delete());

                Assert.Null(rs.AddNew());
                using (OwnedVariant v4 = OwnedVariant.FromInt32(4))
                using (OwnedVariant vCommitted = OwnedVariant.FromText("Committed"))
                using (OwnedVariant v400 = OwnedVariant.FromInt32(400))
                {
                    Assert.Null(rs.WriteFieldValue("ID", v4));
                    Assert.Null(rs.WriteFieldValue("Label", vCommitted));
                    Assert.Null(rs.WriteFieldValue("Amount", v400));
                }
                Assert.Null(rs.Update());

                Assert.Null(harness.DbEngine.CommitTrans(options: 1)); // dbForceOSFlush
                Assert.Equal(0, harness.DbEngine.TransactionDepth);
            }
            finally
            {
                rs.Close();
                rs.Release();
            }

            db.Close();
        }
        finally
        {
            db.Release();
        }

        // 5. Writer closed -> fresh reader opens cleanly, sees committed rows, and Inspector.Inspect reports 0 problems!
        Assert.False(harness.LockCoordinator.HasExclusiveHolder(CanonicalKey(harness, "act.accdb")));
        Assert.Equal(0, harness.LockCoordinator.ActiveSharedCount(CanonicalKey(harness, "act.accdb")));
        Assert.True(harness.NamespaceBackend.TrySnapshotEntryBytes("act.accdb", out byte[]? persisted));
        InspectionReport report = Inspector.Inspect(persisted!);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);

        PortableDaoDatabase readerDb = harness.DbEngine.OpenDatabase("act.accdb", exclusive: false, readOnly: true).Value!;
        try
        {
            Assert.False(readerDb.IsWritable);
            PortableDaoRecordset checkRs = readerDb.OpenRecordset("SELECT ID, Label, Amount FROM Ledger ORDER BY ID", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
            try
            {
                List<string[]> finalRows = DrainBrowserRecordset(checkRs);
                Assert.Equal(2, finalRows.Count);
                Assert.Equal(["1", "Initial", "150"], finalRows[0]);
                Assert.Equal(["4", "Committed", "400"], finalRows[1]);
            }
            finally
            {
                checkRs.Close();
                checkRs.Release();
            }
        }
        finally
        {
            readerDb.Close();
            readerDb.Release();
        }
    }

    private static void PutFieldViaDispatch(BrowserTestHarness harness, PortableObjectHandle fieldsHandle, string fieldName, OwnedVariant value)
    {
        using (value)
        using (OwnedVariant nameVar = OwnedVariant.FromText(fieldName))
        {
            PortableDispatchInvokeResult itemRes = harness.Runtime.InvokeDispatchByName(
                fieldsHandle,
                harness.CallerDomain,
                "Item",
                PortableInvokeKind.PropertyGet,
                PositionalArgs(nameVar));
            Assert.True(itemRes.Succeeded, itemRes.Failure?.ToString());
            using OwnedVariant fieldHandleVar = itemRes.ReturnValue!;
            PortableDaoField fieldObj = harness.Runtime.ResolveHandleFromVariant<PortableDaoField>(fieldHandleVar, harness.CallerDomain).Value!;
            try
            {
                PortableDispatchInvokeResult putRes = harness.Runtime.InvokeDispatchByName(
                    fieldObj.Handle,
                    harness.CallerDomain,
                    "Value",
                    PortableInvokeKind.PropertyPut,
                    PropertyPutArg(value));
                Assert.True(putRes.Succeeded, putRes.Failure?.ToString());
            }
            finally
            {
                fieldObj.Release();
            }
        }
    }

    // ---- 4. WASM-SPILL & F-165 BrowserMemoryBudget Enforcement & Reclamation (T-PLAT-06/15/16) ------------------------

    [Fact]
    public void W08_WASM_SPILL_and_F165_memory_budget_spill_to_broker_pool_and_reclaim_100_percent()
    {
        // Tight joint F-165 budget + tight 2048-byte SQL operator budget forcing ExternalMergeSort / SpillableHashDistinct
        // to spill through BrowserSpillBackingPool over the F-161 mailbox!
        var budget = new BrowserMemoryBudget(new BrowserMemoryLimits
        {
            MaxLinearBytes = 2 * 1024 * 1024,
            MaxHostBytes = 512 * 1024,
            PageSize = 4096,
        });

        var qwOptions = new BrowserQueryWriteOptions
        {
            SqlOrdinaryBudgetBytes = 16 * 1024,
            SqlCleanupReserveBytes = 8192,
            QueryStateReservationBytes = 16 * 1024,
            MaxDynamicSpillBackings = 16,
        };

        using var harness = new BrowserTestHarness(
            queryWriteOptions: qwOptions,
            memoryBudget: budget);
        harness.RegisterFixture("big.accdb", BigSha, BrowserAccessRights.ReadOnly);

        BrowserSpillBackingPool spillPool = harness.QueryWriteSeam!.ActiveSpillPool!;
        Assert.Equal(0, spillPool.ActiveCheckedOut);

        var nativeBig = new SqlFixture(BigSha);
        PortableDaoDatabase db = harness.DbEngine.OpenDatabase("big.accdb", readOnly: true).Value!;
        try
        {
            long baselineQueryStateBytes = budget.Snapshot().QueryStateBytes;

            // 1. Unbounded ORDER BY query over BigSha spills to broker-backed spill pool and matches native CalcDb.Sql
            //    (W-14 TopNHeapOp keeps small TOP k queries within 16 KB without spilling; full ORDER BY exercises spill).
            const string orderSql = "SELECT ID, V FROM Big ORDER BY V, ID";
            List<string[]> expectedOrder = DrainNativeSql(nativeBig, orderSql);

            PortableServiceResult<PortableDaoRecordset> rsRes = db.OpenRecordset(orderSql, PortableDaoTypeCatalog.DbOpenSnapshot);
            Assert.True(rsRes.Succeeded, rsRes.Failure?.ToString());
            PortableDaoRecordset rs = rsRes.Value!;
            try
            {
                // Budget charged QueryState while cursor is open (F-165, T-PLAT-16).
                Assert.True(budget.Snapshot().QueryStateBytes >= baselineQueryStateBytes + 16 * 1024);

                // Verified actual spill to BrowserSpillBackingPool!
                Assert.True(rs.SpillBackingsUsed > 0, "Expected ORDER BY under 2048-byte budget to spill to BrowserSpillBackingPool.");
                Assert.True(rs.SpillBytesWritten > 0, "Expected non-zero spill bytes written over F-161.");

                List<string[]> actualOrder = DrainBrowserRecordset(rs);
                Assert.Equal(expectedOrder.Count, actualOrder.Count);
                for (int i = 0; i < expectedOrder.Count; i++)
                {
                    Assert.Equal(expectedOrder[i], actualOrder[i]);
                }
            }
            finally
            {
                rs.Close();
                rs.Release();
            }

            // 100% spill-pool & linear QueryState reclamation on cursor Close() (WASM-SPILL, WASM-MEMORY)!
            Assert.Equal(0, spillPool.ActiveCheckedOut);
            Assert.Equal(0, spillPool.AllocatedTotal);
            Assert.True(spillPool.ReleasedTotal > 0);
            Assert.Equal(baselineQueryStateBytes, budget.Snapshot().QueryStateBytes);

            // 2. SELECT DISTINCT over BigSha transitions through hash-to-spill and matches native CalcDb.Sql!
            const string distinctSql = "SELECT DISTINCT ID, V FROM Big ORDER BY V, ID";
            List<string[]> expectedDistinct = DrainNativeSql(nativeBig, distinctSql);

            PortableServiceResult<PortableDaoRecordset> distRes = db.OpenRecordset(distinctSql, PortableDaoTypeCatalog.DbOpenSnapshot);
            Assert.True(distRes.Succeeded, distRes.Failure?.ToString());
            PortableDaoRecordset distRs = distRes.Value!;
            try
            {
                Assert.True(distRs.SpillBackingsUsed > 0);
                List<string[]> actualDistinct = DrainBrowserRecordset(distRs);
                Assert.Equal(expectedDistinct.Count, actualDistinct.Count);
                for (int i = 0; i < expectedDistinct.Count; i++)
                {
                    Assert.Equal(expectedDistinct[i], actualDistinct[i]);
                }
            }
            finally
            {
                distRs.Close();
                distRs.Release();
            }

            Assert.Equal(0, spillPool.ActiveCheckedOut);
            Assert.Equal(0, spillPool.AllocatedTotal);
            Assert.Equal(baselineQueryStateBytes, budget.Snapshot().QueryStateBytes);

            // 3. Cancellation (WASM-CANCEL) aborts cleanly and reclaims 100% of spill & linear memory budget!
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            PortableServiceResult<PortableDaoRecordset> cancelledRes = db.OpenRecordset(
                orderSql,
                PortableDaoTypeCatalog.DbOpenSnapshot,
                cancellation: cts.Token);
            Assert.False(cancelledRes.Succeeded);
            Assert.Equal("BrowserQuery.Cancelled", cancelledRes.Failure!.Code);
            Assert.Equal(0, spillPool.ActiveCheckedOut);
            Assert.Equal(baselineQueryStateBytes, budget.Snapshot().QueryStateBytes);
        }
        finally
        {
            db.Close();
            db.Release();
        }

        // 4. Exhausted spill pool refuses honestly with ACE 3035 / BrowserSpill.PoolLimitExhausted (T-PLAT-06).
        var zeroSpillPool = new BrowserSpillBackingPool(preparedBacking: [], maxTotalBackings: 0, brokerGrowthAllocator: null);
        using var exhaustedHarness = new BrowserTestHarness(
            queryWriteOptions: new BrowserQueryWriteOptions
            {
                SpillBackingPool = zeroSpillPool,
                SqlOrdinaryBudgetBytes = 512,
                SqlCleanupReserveBytes = 4096,
            });
        exhaustedHarness.RegisterFixture("big.accdb", BigSha, BrowserAccessRights.ReadOnly);

        PortableDaoDatabase exDb = exhaustedHarness.DbEngine.OpenDatabase("big.accdb", readOnly: true).Value!;
        try
        {
            PortableServiceResult<PortableDaoRecordset> exRes = exDb.OpenRecordset(
                "SELECT ID, V FROM Big ORDER BY V",
                PortableDaoTypeCatalog.DbOpenSnapshot);
            Assert.False(exRes.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3035), exRes.Failure!.HResult);
            Assert.Equal("BrowserSpill.PoolLimitExhausted", exRes.Failure.Code);
            Assert.Equal(0, zeroSpillPool.ActiveCheckedOut);
        }
        finally
        {
            exDb.Close();
            exDb.Release();
        }
    }

    // ---- 5. WASM-CRASH, CRASH-RELATION, WASM-BROKER-LOSS, WASM-CREATE Fault Cuts (T-PLAT-13/17/20/65) -----------------

    [Fact]
    public void W08_WASM_CRASH_mid_create_quota_fault_leaves_no_half_published_placeholder()
    {
        using var harness = new BrowserTestHarness();

        // Inject QuotaExceededError on page 10 during CreateDatabase (T-PLAT-11, T-PLAT-65, II-14 §5.1).
        harness.NamespaceBackend.OnBackendCreated = (key, backend) =>
        {
            if (key.Contains("quota_fail.accdb", StringComparison.OrdinalIgnoreCase))
            {
                int writesSeen = 0;
                backend.WriteFaultHook = (offset, payload) =>
                {
                    writesSeen++;
                    if (writesSeen >= 10)
                    {
                        return BrowserPrimitiveResult.Failure(
                            BrowserReceiptTranslator.CauseQuotaExceeded,
                            "QuotaExceededError",
                            "Simulated OPFS quota exhaustion on page 10 of CreateDatabase.");
                    }
                    return null;
                };
            }
        };

        PortableServiceResult<PortableDaoDatabase> res = harness.DbEngine.CreateDatabase("quota_fail.accdb", DbLangGeneral, DbVersion120);
        Assert.False(res.Succeeded);
        Assert.Equal("BrowserCreate.QuotaExceeded", res.Failure!.Code);
        Assert.Equal(PortableHResults.E_OUTOFMEMORY, res.Failure.HResult);

        // CreationAttempt recorded exact failure point; owned placeholder removed cleanly; zero leaked handles/locks!
        Assert.NotNull(harness.DbEngine.LastCreationAttempt);
        Assert.Equal(CreationFailurePoint.NewEntryAcquiredImageIncomplete, harness.DbEngine.LastCreationAttempt!.FailurePoint);
        Assert.False(harness.DbEngine.LastCreationAttempt.PublicBindingPublished);
        Assert.False(harness.NamespaceBackend.EntryExists("quota_fail.accdb"));
        Assert.Equal(0, harness.Cohort.HandleTable.ActiveCount);
        Assert.False(harness.LockCoordinator.HasExclusiveHolder(CanonicalKey(harness, "quota_fail.accdb")));
        Assert.Equal(0, harness.LockCoordinator.ActiveSharedCount(CanonicalKey(harness, "quota_fail.accdb")));

        // Subsequent clean CreateDatabase at the same path succeeds without wedging!
        harness.NamespaceBackend.OnBackendCreated = null;
        PortableServiceResult<PortableDaoDatabase> retry = harness.DbEngine.CreateDatabase("quota_fail.accdb", DbLangGeneral, DbVersion120);
        Assert.True(retry.Succeeded, retry.Failure?.ToString());
        retry.Value!.Close();
        retry.Value.Release();
        Assert.True(harness.NamespaceBackend.EntryExists("quota_fail.accdb"));
    }

    [Fact]
    public void W08_CRASH_RELATION_and_WASM_BROKER_LOSS_preserve_committed_state_and_reopen_cleanly_in_fresh_cohort()
    {
        var budget = new BrowserMemoryBudget(new BrowserMemoryLimits
        {
            MaxLinearBytes = 4 * 1024 * 1024,
            MaxHostBytes = 1024 * 1024,
            PageSize = 4096,
        });

        using var harness = new BrowserTestHarness(
            queryWriteOptions: new BrowserQueryWriteOptions
            {
                SqlOrdinaryBudgetBytes = 2048,
                QueryStateReservationBytes = 8192,
            },
            memoryBudget: budget);

        // 1. Create database, seed baseline table + row 1 at depth 0 (so page-1 extent reservation is
        //    not consumed inside BeginTrans, which CalcDb.Isam honestly refuses per r-q42-field-rule-and),
        //    then commit row 2 inside BeginTrans via dbForceOSFlush.
        PortableDaoDatabase db = harness.DbEngine.CreateDatabase("crash_rel.accdb", DbLangGeneral, DbVersion120).Value!;
        Assert.True(db.Execute("CREATE TABLE Accounts (ID LONG CONSTRAINT PK_Acc PRIMARY KEY, Bal LONG)").Succeeded);
        BrowserSqlExecuteResult ins1 = db.Execute("INSERT INTO Accounts (ID, Bal) VALUES (1, 500)");
        Assert.True(ins1.Succeeded, ins1.Failure?.ToString());
        Assert.Null(harness.DbEngine.BeginTrans());
        BrowserSqlExecuteResult ins2 = db.Execute("INSERT INTO Accounts (ID, Bal) VALUES (2, 800)");
        Assert.True(ins2.Succeeded, ins2.Failure?.ToString());
        Assert.Null(harness.DbEngine.CommitTrans(options: 1)); // dbForceOSFlush

        // 2. Start a SECOND uncommitted transaction + open a spilling SQL cursor, then KILL the storage broker (WASM-BROKER-LOSS)!
        Assert.Null(harness.DbEngine.BeginTrans());
        Assert.True(db.Execute("UPDATE Accounts SET Bal = 9999 WHERE ID = 1").Succeeded);
        Assert.True(db.Execute("INSERT INTO Accounts (ID, Bal) VALUES (3, 1234)").Succeeded);

        PortableDaoRecordset liveRs = db.OpenRecordset("SELECT ID, Bal FROM Accounts ORDER BY ID", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
        Assert.Equal(3, DrainBrowserRecordset(liveRs).Count);

        // Deterministic broker loss (T-PLAT-13, WASM-BROKER-LOSS)!
        SupervisorFailureRecord loss = harness.Cohort.SimulateBrokerLoss(
            FailureObservationKind.TerminateDecision,
            "Simulated storage broker worker kill during uncommitted transaction (T-PLAT-13 / CRASH-RELATION).");
        Assert.NotNull(loss);
        Assert.True(db.IsFaulted);
        Assert.True(liveRs.IsFaulted);

        // Subsequent operations on faulted DB/Recordset/Workspace refuse honestly (never silently succeed!).
        BrowserSqlExecuteResult postCrashExec = db.Execute("INSERT INTO Accounts (ID, Bal) VALUES (4, 1)");
        Assert.False(postCrashExec.Succeeded);
        Assert.StartsWith("BrowserRead.Broker", postCrashExec.Failure!.Code, StringComparison.Ordinal);

        PortableServiceFailure? postCrashCommit = harness.DbEngine.CommitTrans();
        Assert.NotNull(postCrashCommit);
        Assert.StartsWith("BrowserRead.Broker", postCrashCommit!.Code, StringComparison.Ordinal);

        liveRs.Release();
        db.Release();

        // Spill pool & cohort Web Locks are completely released — no wedged recovery!
        Assert.Equal(0, harness.QueryWriteSeam!.ActiveSpillPool!.ActiveCheckedOut);
        Assert.False(harness.LockCoordinator.HasExclusiveHolder(CanonicalKey(harness, "crash_rel.accdb")));
        Assert.Equal(0, harness.LockCoordinator.ActiveSharedCount(CanonicalKey(harness, "crash_rel.accdb")));

        // 3. Provision a brand-new replacement cohort (II-14 §§6, 8; never recycles failed mailbox) and reopen the database!
        using BrowserDynamicBrokerCohort freshCohort = harness.Cohort.CreateFreshReplacementCohort();
        Assert.NotEqual(harness.Cohort.SessionGeneration, freshCohort.SessionGeneration);
        Assert.NotEqual(harness.Cohort.SessionNonce, freshCohort.SessionNonce);
        Assert.False(freshCohort.Mailbox.IsRetired);

        harness.Acquirer.AttachFreshCohort(freshCohort);

        // Verify CRASH-RELATION: fresh cohort reopens WRITABLE, Inspector.Inspect reports 0 problems, ONLY committed
        // rows (ID=1 Bal=500, ID=2 Bal=800) survive (uncommitted UPDATE 9999 & INSERT 3 are completely absent),
        // AND the workspace transaction & dynamic spill pool recover cleanly on the fresh replacement cohort!
        Assert.Equal(0, harness.DbEngine.TransactionDepth);
        Assert.True(harness.NamespaceBackend.TrySnapshotEntryBytes("crash_rel.accdb", out byte[]? postCrashBytes));
        InspectionReport report = Inspector.Inspect(postCrashBytes!);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);

        PortableServiceResult<PortableDaoDatabase> reopenedRes = harness.DbEngine.OpenDatabase("crash_rel.accdb", exclusive: true, readOnly: false);
        Assert.True(reopenedRes.Succeeded, reopenedRes.Failure?.ToString());
        PortableDaoDatabase reopened = reopenedRes.Value!;
        try
        {
            PortableDaoRecordset verifyRs = reopened.OpenRecordset("SELECT ID, Bal FROM Accounts ORDER BY ID", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
            try
            {
                List<string[]> survived = DrainBrowserRecordset(verifyRs);
                Assert.Equal(2, survived.Count);
                Assert.Equal(["1", "500"], survived[0]);
                Assert.Equal(["2", "800"], survived[1]);
            }
            finally
            {
                verifyRs.Close();
                verifyRs.Release();
            }

            // Prove fresh replacement cohort supports writable BeginTrans/CommitTrans + dynamic spill growth!
            Assert.Null(harness.DbEngine.BeginTrans());
            BrowserSqlExecuteResult postReopenInsert = reopened.Execute("INSERT INTO Accounts (ID, Bal) VALUES (4, 999)");
            Assert.True(postReopenInsert.Succeeded, postReopenInsert.Failure?.ToString());
            Assert.Null(harness.DbEngine.CommitTrans(options: 1));

            PortableDaoRecordset verifyAfterWrite = reopened.OpenRecordset("SELECT ID, Bal FROM Accounts ORDER BY ID", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
            try
            {
                List<string[]> afterWrite = DrainBrowserRecordset(verifyAfterWrite);
                Assert.Equal(3, afterWrite.Count);
                Assert.Equal(["4", "999"], afterWrite[2]);
            }
            finally
            {
                verifyAfterWrite.Close();
                verifyAfterWrite.Release();
            }
        }
        finally
        {
            reopened.Close();
            reopened.Release();
        }
    }

    [Fact]
    public void W08_CRASH_RELATION_mid_commit_flush_fault_reports_failure_honestly_and_does_not_wedge_recovery()
    {
        using var harness = new BrowserTestHarness();
        bool injectFlushFailure = false;
        harness.NamespaceBackend.OnBackendCreated = (key, backend) =>
        {
            if (key.Contains("flush_cut.accdb", StringComparison.OrdinalIgnoreCase))
            {
                backend.FlushFaultHook = () => injectFlushFailure
                    ? BrowserPrimitiveResult.Failure(
                        BrowserReceiptTranslator.CauseQuotaExceeded,
                        "QuotaExceededError",
                        "Simulated flush failure during dbForceOSFlush CommitTrans (T-PLAT-17).")
                    : null;
            }
        };

        PortableDaoDatabase db = harness.DbEngine.CreateDatabase("flush_cut.accdb", DbLangGeneral, DbVersion120).Value!;
        try
        {
            Assert.True(db.Execute("CREATE TABLE T (ID LONG CONSTRAINT PK_T PRIMARY KEY, V LONG)").Succeeded);
            Assert.True(db.Execute("INSERT INTO T (ID, V) VALUES (1, 10)").Succeeded);

            // Inject flush failure on dbForceOSFlush commit (T-PLAT-17): failure MUST be surfaced, never swallowed!
            Assert.Null(harness.DbEngine.BeginTrans());
            Assert.True(db.Execute("INSERT INTO T (ID, V) VALUES (2, 20)").Succeeded);
            injectFlushFailure = true;
            PortableServiceFailure? commitFail = harness.DbEngine.CommitTrans(options: 1);
            Assert.NotNull(commitFail);
            injectFlushFailure = false;
        }
        finally
        {
            db.Close();
            db.Release();
        }

        // Locks & broker handles released cleanly; database remains inspectable!
        Assert.False(harness.LockCoordinator.HasExclusiveHolder(CanonicalKey(harness, "flush_cut.accdb")));
        Assert.Equal(0, harness.LockCoordinator.ActiveSharedCount(CanonicalKey(harness, "flush_cut.accdb")));
        Assert.Equal(0, harness.Cohort.HandleTable.ActiveCount);
        Assert.True(harness.NamespaceBackend.TrySnapshotEntryBytes("flush_cut.accdb", out byte[]? bytes));
        InspectionReport report = Inspector.Inspect(bytes!);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
    }

    [Fact]
    public void W08_WASM_DDL_alter_table_drop_table_and_mid_create_cancellation_cleanup()
    {
        using var harness = new BrowserTestHarness();

        // 1. Cancelled CreateDatabase leaves no placeholder in namespace or mount and releases all locks/handles (WASM-CANCEL / WASM-CREATE).
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            PortableServiceResult<PortableDaoDatabase> cancelledCreate = harness.DbEngine.CreateDatabase(
                "cancelled.accdb",
                DbLangGeneral,
                DbVersion120,
                cancellation: cts.Token);
            Assert.False(cancelledCreate.Succeeded);
            Assert.False(harness.NamespaceBackend.EntryExists("cancelled.accdb"));
            Assert.False(harness.LockCoordinator.HasExclusiveHolder(CanonicalKey(harness, "cancelled.accdb")));
            Assert.Equal(0, harness.Cohort.HandleTable.ActiveCount);
        }

        // 2. CreateDatabase -> CREATE TABLE -> ALTER TABLE ADD COLUMN -> INSERT -> ALTER TABLE DROP COLUMN -> DROP TABLE
        //    with full catalog refresh and Inspector.Inspect zero problems!
        PortableDaoDatabase db = harness.DbEngine.CreateDatabase("ddl_life.accdb", DbLangGeneral, DbVersion120).Value!;
        try
        {
            Assert.True(db.Execute("CREATE TABLE Widgets (ID LONG CONSTRAINT PK_W PRIMARY KEY, Name TEXT(40))").Succeeded);
            Assert.True(db.Execute("ALTER TABLE Widgets ADD COLUMN Tag TEXT(20)").Succeeded);
            Assert.True(db.Execute("INSERT INTO Widgets (ID, Name, Tag) VALUES (1, 'Gear', 'metal')").Succeeded);

            PortableDaoRecordset rsAdded = db.OpenRecordset("SELECT ID, Name, Tag FROM Widgets", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
            try
            {
                List<string[]> rowsAdded = DrainBrowserRecordset(rsAdded);
                Assert.Single(rowsAdded);
                Assert.Equal(["1", "Gear", "metal"], rowsAdded[0]);
            }
            finally
            {
                rsAdded.Close();
                rsAdded.Release();
            }

            Assert.True(db.Execute("ALTER TABLE Widgets DROP COLUMN Tag").Succeeded);
            PortableDaoRecordset rs = db.OpenRecordset("SELECT ID, Name FROM Widgets", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
            try
            {
                List<string[]> rows = DrainBrowserRecordset(rs);
                Assert.Single(rows);
                Assert.Equal(["1", "Gear"], rows[0]);
            }
            finally
            {
                rs.Close();
                rs.Release();
            }

            Assert.True(db.Execute("CREATE TABLE Scratch (K LONG)").Succeeded);
            Assert.Contains(db.VisibleTableEntries(), e => string.Equals(e.Name, "Scratch", StringComparison.OrdinalIgnoreCase));
            Assert.True(db.Execute("DROP TABLE Scratch").Succeeded);
            Assert.DoesNotContain(db.VisibleTableEntries(), e => string.Equals(e.Name, "Scratch", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            db.Close();
            db.Release();
        }

        Assert.True(harness.NamespaceBackend.TrySnapshotEntryBytes("ddl_life.accdb", out byte[]? ddlBytes));
        InspectionReport report = Inspector.Inspect(ddlBytes!);
        Assert.Equal(ProfileRefusal.None, report.Refusal);
        Assert.Empty(report.Problems);
    }

    [Fact]
    public void W08_gate4_regression_witnesses_semantics_lifetime_table_in_use_create_options_tableless_sql_export_and_active_spill_loss()
    {
        // 1. Exact ACE CreateDatabase option rules (DbEngine.cs:2077-2147):
        //    0 -> NotModelled.CreateOption, 2 -> 3001, 32 -> 3170, 12345 -> 3001, VT_NULL via IDispatch -> 3421.
        using (var optHarness = new BrowserTestHarness())
        {
            Assert.Equal("NotModelled.CreateOption", optHarness.DbEngine.CreateDatabase("opt0.accdb", DbLangGeneral, 0).Failure!.Code);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3001), optHarness.DbEngine.CreateDatabase("opt2.accdb", DbLangGeneral, 2).Failure!.HResult);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3170), optHarness.DbEngine.CreateDatabase("opt32.mdb", DbLangGeneral, 32).Failure!.HResult);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3001), optHarness.DbEngine.CreateDatabase("opt12345.accdb", DbLangGeneral, 12345).Failure!.HResult);

            using OwnedVariant vName = OwnedVariant.FromText("optnull.accdb");
            using OwnedVariant vLoc = OwnedVariant.FromText(DbLangGeneral);
            using OwnedVariant vNull = OwnedVariant.Null();
            PortableDispatchInvokeResult nullOptRes = optHarness.Runtime.InvokeDispatchByName(
                optHarness.DbEngineHandle,
                optHarness.CallerDomain,
                "CreateDatabase",
                PortableInvokeKind.Method,
                PositionalArgs(vName, vLoc, vNull));
            Assert.False(nullOptRes.Succeeded);
            Assert.Equal(PortableDaoErrorBridge.DaoHResult(3421), nullOptRes.Failure!.HResult);
        }

        // 2. Deferred MutationSemantics disposal across CommitTrans/Rollback, IsTableInUse (DAO 3211),
        //    DDL Rollback, tableless SELECT, Recordset.Indexes via IDispatch, and ExportPhysicalBytes (T-PLAT-20)!
        using (var harness = new BrowserTestHarness())
        {
            PortableDaoDatabase db = harness.DbEngine.CreateDatabase("gate4.accdb", DbLangGeneral, DbVersion120).Value!;
            try
            {
                // DAO DDL honestly rejects ANSI-92 DEFAULT in CREATE TABLE with DAO 3290 (DdlTests.cs:511).
                BrowserSqlExecuteResult ansiDefault = db.Execute("CREATE TABLE BadDef (X LONG DEFAULT 1)");
                Assert.False(ansiDefault.Succeeded);
                Assert.Equal(PortableDaoErrorBridge.DaoHResult(3290), ansiDefault.Failure!.HResult);

                Assert.True(db.Execute("CREATE TABLE Checked (ID LONG CONSTRAINT PK_C PRIMARY KEY, Score LONG NOT NULL)").Succeeded);
                Assert.True(db.Execute("INSERT INTO Checked (ID, Score) VALUES (1, 25)").Succeeded);

                // Open writable table cursor while Checked has active compiled PK + NOT NULL MutationSemantics.
                PortableDaoRecordset rs = db.OpenRecordset("Checked", PortableDaoTypeCatalog.DbOpenTable).Value!;
                try
                {
                    // Recordset.Indexes via IDispatch works on writable table-type cursors!
                    PortableDispatchInvokeResult idxRes = harness.Runtime.InvokeDispatchByName(
                        rs.Handle,
                        harness.CallerDomain,
                        "Indexes",
                        PortableInvokeKind.PropertyGet);
                    Assert.True(idxRes.Succeeded, idxRes.Failure?.ToString());
                    using (OwnedVariant idxHandleVar = idxRes.ReturnValue!)
                    {
                        PortableDaoIndexes idxs = harness.Runtime.ResolveHandleFromVariant<PortableDaoIndexes>(idxHandleVar, harness.CallerDomain).Value!;
                        idxs.Release();
                    }

                    // DROP TABLE while cursor is open MUST fail with DAO 3211 (table in use)!
                    BrowserSqlExecuteResult dropWhileOpen = db.Execute("DROP TABLE Checked");
                    Assert.False(dropWhileOpen.Succeeded);
                    Assert.Equal(PortableDaoErrorBridge.DaoHResult(3211), dropWhileOpen.Failure!.HResult);

                    // BeginTrans -> CommitTrans triggers RefreshCatalog/ReloadCatalogCore while rs is still open;
                    // subsequent AddNew+Update using rs's EditFrame MUST NOT crash with use-after-free of MutationSemantics!
                    Assert.Null(harness.DbEngine.BeginTrans());
                    Assert.True(db.Execute("INSERT INTO Checked (ID, Score) VALUES (2, 30)").Succeeded);
                    Assert.Null(harness.DbEngine.CommitTrans());

                    Assert.Null(rs.AddNew());
                    using (OwnedVariant vId3 = OwnedVariant.FromInt32(3))
                    using (OwnedVariant vScore3 = OwnedVariant.FromInt32(40))
                    {
                        Assert.Null(rs.WriteFieldValue("ID", vId3));
                        Assert.Null(rs.WriteFieldValue("Score", vScore3));
                    }
                    Assert.Null(rs.Update());
                }
                finally
                {
                    rs.Close();
                    rs.Release();
                }

                // Verify ID=3 persisted cleanly via the still-open EditFrame after CommitTrans catalog reload.
                PortableDaoRecordset checkDefault = db.OpenRecordset("SELECT ID, Score FROM Checked WHERE ID = 3", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
                try
                {
                    List<string[]> r = DrainBrowserRecordset(checkDefault);
                    Assert.Single(r);
                    Assert.Equal(["3", "40"], r[0]);
                }
                finally
                {
                    checkDefault.Close();
                    checkDefault.Release();
                }

                // Tableless SELECT expression via OpenRecordset!
                PortableDaoRecordset exprRs = db.OpenRecordset("SELECT (1 + 2) AS Total, True AS Flag", PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
                try
                {
                    List<string[]> er = DrainBrowserRecordset(exprRs);
                    Assert.Single(er);
                    Assert.Equal(["3", "-1"], er[0]);
                }
                finally
                {
                    exprRs.Close();
                    exprRs.Release();
                }

                // BeginTrans -> CREATE TABLE -> Rollback reverts catalog cleanly!
                Assert.Null(harness.DbEngine.BeginTrans());
                Assert.True(db.Execute("CREATE TABLE RolledBackTbl (K LONG)").Succeeded);
                Assert.Contains(db.VisibleTableEntries(), e => string.Equals(e.Name, "RolledBackTbl", StringComparison.OrdinalIgnoreCase));
                Assert.Null(harness.DbEngine.Rollback());
                Assert.DoesNotContain(db.VisibleTableEntries(), e => string.Equals(e.Name, "RolledBackTbl", StringComparison.OrdinalIgnoreCase));

                // ExportPhysicalBytes (T-PLAT-20) returns a valid ACCDB image passing Inspector.Inspect!
                PortableServiceResult<byte[]> exported = db.ExportPhysicalBytes();
                Assert.True(exported.Succeeded, exported.Failure?.ToString());
                InspectionReport exportReport = Inspector.Inspect(exported.Value!);
                Assert.Equal(ProfileRefusal.None, exportReport.Refusal);
                Assert.Empty(exportReport.Problems);
            }
            finally
            {
                db.Close();
                db.Release();
            }
        }

        // 3. WASM-CREATE CompleteFileAcceptedReplyLost (II-14 §5.1 row 4, T-PLAT-65):
        //    if the cohort fails right after Flush completes (accepted image, lost reply), the accepted database MUST be preserved!
        using (var replyLossHarness = new BrowserTestHarness())
        {
            replyLossHarness.NamespaceBackend.OnBackendCreated = (key, backend) =>
            {
                if (key.Contains("reply_lost.accdb", StringComparison.OrdinalIgnoreCase))
                {
                    backend.FlushFaultHook = () =>
                    {
                        // Simulate cohort loss AFTER storage accepted the complete flushed image, before reply delivery.
                        replyLossHarness.Cohort.SimulateBrokerLoss(
                            FailureObservationKind.TerminateDecision,
                            "Simulated broker crash after complete flush before reply delivery (T-PLAT-65).",
                            requestedExit: BrowserFailureExitKind.ReturnError);
                        return null;
                    };
                }
            };

            Assert.Throws<BrowserCohortAbandonedException>(() =>
                replyLossHarness.DbEngine.CreateDatabase("reply_lost.accdb", DbLangGeneral, DbVersion120));
            // Accepted complete database image MUST NOT be silently deleted!
            Assert.True(replyLossHarness.NamespaceBackend.TrySnapshotEntryBytes("reply_lost.accdb", out byte[]? acceptedBytes));
            Assert.Equal(42 * 4096, acceptedBytes!.Length);
            InspectionReport acceptedReport = Inspector.Inspect(acceptedBytes);
            Assert.Equal(ProfileRefusal.None, acceptedReport.Refusal);
            Assert.Empty(acceptedReport.Problems);
        }

        // 4. Broker loss while a SQL cursor actively holds broker spill backings (SpillBackingsUsed > 0)
        //    reclaims 100% of spill backings & linear QueryState memory budget, and fresh cohort spills cleanly!
        var spillBudget = new BrowserMemoryBudget(new BrowserMemoryLimits
        {
            MaxLinearBytes = 2 * 1024 * 1024,
            MaxHostBytes = 512 * 1024,
            PageSize = 4096,
        });
        using (var spillLossHarness = new BrowserTestHarness(
            queryWriteOptions: new BrowserQueryWriteOptions
            {
                SqlOrdinaryBudgetBytes = 16 * 1024,
                SqlCleanupReserveBytes = 8192,
                QueryStateReservationBytes = 8192,
                MaxDynamicSpillBackings = 16,
            },
            memoryBudget: spillBudget))
        {
            spillLossHarness.RegisterFixture("big.accdb", BigSha, BrowserAccessRights.ReadOnly);
            long baseQueryBytes = spillBudget.Snapshot().QueryStateBytes;

            PortableDaoDatabase bigDb = spillLossHarness.DbEngine.OpenDatabase("big.accdb", readOnly: true).Value!;
            PortableDaoRecordset spillingRs = bigDb.OpenRecordset(
                "SELECT ID, V FROM Big ORDER BY V, ID",
                PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
            Assert.True(spillingRs.SpillBackingsUsed > 0);

            _ = spillLossHarness.Cohort.SimulateBrokerLoss(
                FailureObservationKind.TerminateDecision,
                "Broker killed while SQL cursor held active spill backings.");
            Assert.True(spillingRs.IsFaulted);
            spillingRs.Release();
            bigDb.Release();

            // 100% spill-pool & linear QueryState reclamation even on broker crash!
            Assert.Equal(0, spillLossHarness.QueryWriteSeam!.ActiveSpillPool!.ActiveCheckedOut);
            Assert.Equal(baseQueryBytes, spillBudget.Snapshot().QueryStateBytes);

            // Attach fresh cohort and prove dynamic spill growth works through the replacement cohort!
            using BrowserDynamicBrokerCohort replacement = spillLossHarness.Cohort.CreateFreshReplacementCohort();
            spillLossHarness.Acquirer.AttachFreshCohort(replacement);

            PortableDaoDatabase recoveredDb = spillLossHarness.DbEngine.OpenDatabase("big.accdb", readOnly: true).Value!;
            try
            {
                PortableDaoRecordset recoveredRs = recoveredDb.OpenRecordset(
                    "SELECT TOP 500 ID, V FROM Big ORDER BY V, ID",
                    PortableDaoTypeCatalog.DbOpenSnapshot).Value!;
                try
                {
                    Assert.True(recoveredRs.SpillBackingsUsed > 0);
                    Assert.Equal(500, DrainBrowserRecordset(recoveredRs).Count);
                }
                finally
                {
                    recoveredRs.Close();
                    recoveredRs.Release();
                }
            }
            finally
            {
                recoveredDb.Close();
                recoveredDb.Release();
            }
            Assert.Equal(0, spillLossHarness.QueryWriteSeam!.ActiveSpillPool!.ActiveCheckedOut);
            Assert.Equal(baseQueryBytes, spillBudget.Snapshot().QueryStateBytes);
        }
    }
}

file static class BrowserQueryWriteTestExtensions
{
    public static SavedQuery? CurrentSavedSelect(this WritableSqlFixture fixture)
    {
        var catalog = CatalogBootstrap.Open(fixture.Cache, FormatDescriptor.Jet4Family, fixture.PageCount, out _)!;
        QueryCatalog? qc = QueryCatalog.Read(fixture.Cache, FormatDescriptor.Jet4Family, catalog, fixture.PageCount, out _);
        return qc?.Queries.FirstOrDefault(q => q.Family == QueryFamily.Select && QuerySql.Render(q).Text is not null);
    }
}
