using System.Runtime.InteropServices;
using CalcDb.Com.Activation;
using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using CalcDb.Com.Host;
using Microsoft.Win32;
using System.Xml.Linq;

namespace CalcDb.Com.Tests;

/// <summary>
/// Dual-pair TypeLib generation, reversible HKCU-only registration switcher (<see cref="RegistrationMode"/>), and
/// standalone compatibility opt-in gate in <see cref="ActivationProfile.Resolve"/> (II-13 §§2, 11, 15–18; R-ACT-1
/// ACT-NAME, ACT-COEXIST, ACT-CLSID, ACT-SCOPE; T-INT-48; docs/work/libid-architecture.md).
/// Every registry test runs strictly inside an isolated sandbox key under <c>HKCU\Software\CalcDbTest</c> and deletes
/// it in <c>finally</c>, never touching real <c>HKCU\Software\Classes</c> or <c>HKCU\Software\CalcDb\Registration</c>.
/// </summary>
public sealed unsafe partial class DualTypeLibAndRegistrationSwitcherTests
{
    [LibraryImport("oleaut32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int LoadTypeLibEx(string szFile, int regKind, out nint pptlib);
    private static nint* Vt(nint unknown) => *(nint**)unknown;

    private static void Release(nint unknown)
    {
        if (unknown != 0)
        {
            ((delegate* unmanaged<nint, uint>)Vt(unknown)[2])(unknown);
        }
    }

    [Fact]
    public void SaveImages_writes_all_four_typelibs_with_distinct_own_identities_and_identical_interface_iids()
    {
        ComLibraries.EnsureRegistered();
        string dir = Directory.CreateTempSubdirectory("calcdb-dual-tlb-").FullName;
        try
        {
            Assert.Equal(HResults.S_OK, TypeLibrary.SaveImages(dir));

            string ownDaoPath = Path.Combine(dir, "CalcDb.Dao.tlb");
            string ownAdoPath = Path.Combine(dir, "CalcDb.Adodb.tlb");
            string compatDaoPath = Path.Combine(dir, "CalcDb.Dao.compat.tlb");
            string compatAdoPath = Path.Combine(dir, "CalcDb.Adodb.compat.tlb");

            Assert.True(File.Exists(ownDaoPath));
            Assert.True(File.Exists(ownAdoPath));
            Assert.True(File.Exists(compatDaoPath));
            Assert.True(File.Exists(compatAdoPath));

            VerifyPair(
                ownDaoPath,
                compatDaoPath,
                DaoTypes.Library,
                expectedOwnLibId: TypeLibrary.OwnDaoLibId,
                expectedOwnName: "CalcDbDAO",
                expectedOwnHelp: "CalcDb 1.3 DAO Object Library",
                expectedCompatHelp: "Microsoft Office 16.0 Access database engine Object Library",
                expectedOwnTypeHelp: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["DBEngine"] = "CalcDb 1.3 DAO Database Engine",
                    ["PrivDBEngine"] = "CalcDb 1.3 DAO Private Database Engine",
                },
                expectedCompatTypeHelp: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["PrivDBEngine"] = "DAO 3.0 DBEngine (private)",
                },
                expectedCreatableClsids: new Dictionary<string, Guid>(StringComparer.Ordinal)
                {
                    ["DBEngine"] = ActivationProfile.OwnDBEngine.Clsid,
                });

            VerifyPair(
                ownAdoPath,
                compatAdoPath,
                AdoTypes.Library,
                expectedOwnLibId: TypeLibrary.OwnAdodbLibId,
                expectedOwnName: "CalcDbADODB",
                expectedOwnHelp: "CalcDb 1.3 ActiveX Data Objects Library",
                expectedCompatHelp: "Microsoft ActiveX Data Objects 6.1 Library",
                expectedOwnTypeHelp: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Connection"] = "CalcDb 1.3 ADO Connection",
                    ["Recordset"] = "CalcDb 1.3 ADO Recordset",
                    ["Command"] = "CalcDb 1.3 ADO Command",
                    ["Stream"] = "CalcDb 1.3 ADO Stream",
                    ["Record"] = "CalcDb 1.3 ADO Record",
                },
                expectedCompatTypeHelp: new Dictionary<string, string>(StringComparer.Ordinal),
                expectedCreatableClsids: new Dictionary<string, Guid>(StringComparer.Ordinal)
                {
                    ["Connection"] = ActivationProfile.OwnConnection.Clsid,
                    ["Recordset"] = ActivationProfile.OwnRecordset.Clsid,
                    ["Command"] = ActivationProfile.OwnCommand.Clsid,
                    ["Stream"] = ActivationProfile.OwnStream.Clsid,
                    ["Record"] = ActivationProfile.OwnRecord.Clsid,
                });

            // In-process IDispatch::GetTypeInfo preserves compatibility LIBIDs (DAO 12.0 / ADODB 6.1).
            AssertInProcessLibId(DaoTypes.DBEngine, DaoTypes.Library.Guid, "DAO");
            AssertInProcessLibId(AdoTypes.Connection, AdoTypes.Library.Guid, "ADODB");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PerUserRegistration_Own_Compat_Own_Off_transitions_cleanly_on_ACE_present_sandbox()
    {
        ComLibraries.EnsureRegistered();
        using var sandbox = new RegistrySandbox();
        string dir = Directory.CreateTempSubdirectory("calcdb-reg-switcher-").FullName;
        try
        {
            Assert.Equal(HResults.S_OK, TypeLibrary.SaveImages(dir));
            string module = Path.Combine(dir, "CalcDb.dll");
            string otherModule = Path.Combine(dir, "other", "CalcDb.dll");

            // Populate merged view (simulated HKCR with HKLM ACE + MDAC installed).
            PopulateSimulatedAceMdac(sandbox.MergedRoot);

            // 1. Own mode: registers own CLSIDs/ProgIDs + own TypeLibs; zero compat keys, zero Interface keys, no CompatMode.
            Assert.Equal(HResults.S_OK, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Own));
            AssertRecord(sandbox.UserRoot, module, expectedMode: "own", expectedCompatMode: null);
            Assert.False(PerUserRegistration.IsCompatModeActive(sandbox.UserRoot, module));

            using (RegistryKey classes = sandbox.UserRoot.OpenSubKey(PerUserRegistration.Classes)!)
            {
                foreach (ClassDescriptor own in ActivationProfile.Classes.Where(c => c.Role == ActivationRole.Own))
                {
                    AssertClassRegistered(classes, own, module);
                }
                foreach (ClassDescriptor compat in ActivationProfile.Classes.Where(c => c.Role == ActivationRole.Compatibility))
                {
                    AssertClassAbsent(classes, compat);
                }
                foreach (LibraryDecl library in DeclarationIndex.Libraries)
                {
                    LibraryDecl ownLib = TypeLibrary.OwnDeclaration(library);
                    AssertTypeLibRegistered(classes, ownLib, Path.Combine(dir, TypeLibrary.OwnImageFile(library)));
                    AssertTypeLibAbsent(classes, library);
                }
                Assert.Null(classes.OpenSubKey("Interface"));
            }

            // 2. Switch directly Own -> Compat: registers Own + compat DAO/ADODB CLSIDs/ProgIDs + compat TypeLibs + CompatMode=1.
            Assert.Equal(HResults.S_OK, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Compat));
            AssertRecord(sandbox.UserRoot, module, expectedMode: "compat", expectedCompatMode: 1);
            Assert.True(PerUserRegistration.IsCompatModeActive(sandbox.UserRoot, module));
            Assert.False(PerUserRegistration.IsCompatModeActive(sandbox.UserRoot, otherModule));

            using (RegistryKey classes = sandbox.UserRoot.OpenSubKey(PerUserRegistration.Classes)!)
            {
                foreach (ClassDescriptor own in ActivationProfile.Classes.Where(c => c.Role == ActivationRole.Own))
                {
                    AssertClassRegistered(classes, own, module);
                }
                foreach (ClassDescriptor compat in PerUserRegistration.CompatSwitchClasses)
                {
                    AssertClassRegistered(classes, compat, module);
                }
                // Non-DAO/ADODB compatibility classes (ADOX.*, Microsoft.ACE.OLEDB.12.0) are not overridden by Compat switch.
                foreach (ClassDescriptor nonSwitch in ActivationProfile.Classes.Where(c => c.Role == ActivationRole.Compatibility && !PerUserRegistration.CompatSwitchClasses.Contains(c)))
                {
                    AssertClassAbsent(classes, nonSwitch);
                }
                foreach (LibraryDecl library in DeclarationIndex.Libraries)
                {
                    LibraryDecl ownLib = TypeLibrary.OwnDeclaration(library);
                    AssertTypeLibRegistered(classes, ownLib, Path.Combine(dir, TypeLibrary.OwnImageFile(library)));
                    AssertTypeLibRegistered(classes, library, Path.Combine(dir, TypeLibrary.CompatImageFile(library)));
                }
                // All DAO/ADODB Interface\{iid} existed in simulated HKCR so none were written to HKCU.
                Assert.Null(classes.OpenSubKey("Interface"));
            }

            // 3. Switch directly Compat -> Own: every compat CLSID/ProgID/TypeLib and CompatMode=1 is removed atomically.
            Assert.Equal(HResults.S_OK, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Own));
            AssertRecord(sandbox.UserRoot, module, expectedMode: "own", expectedCompatMode: null);
            Assert.False(PerUserRegistration.IsCompatModeActive(sandbox.UserRoot, module));

            using (RegistryKey classes = sandbox.UserRoot.OpenSubKey(PerUserRegistration.Classes)!)
            {
                foreach (ClassDescriptor own in ActivationProfile.Classes.Where(c => c.Role == ActivationRole.Own))
                {
                    AssertClassRegistered(classes, own, module);
                }
                foreach (ClassDescriptor compat in ActivationProfile.Classes.Where(c => c.Role == ActivationRole.Compatibility))
                {
                    AssertClassAbsent(classes, compat);
                }
                foreach (LibraryDecl library in DeclarationIndex.Libraries)
                {
                    LibraryDecl ownLib = TypeLibrary.OwnDeclaration(library);
                    AssertTypeLibRegistered(classes, ownLib, Path.Combine(dir, TypeLibrary.OwnImageFile(library)));
                    AssertTypeLibAbsent(classes, library);
                }
            }

            // 4. Switch Own -> Off: zero leftover keys under Software\Classes or Software\CalcDb.
            Assert.Equal(HResults.S_OK, PerUserRegistration.UnregisterCore(sandbox.UserRoot));
            Assert.Null(sandbox.UserRoot.OpenSubKey(PerUserRegistration.Root));
            Assert.Null(sandbox.UserRoot.OpenSubKey(PerUserRegistration.Record));
            using (RegistryKey classes = sandbox.UserRoot.OpenSubKey(PerUserRegistration.Classes)!)
            {
                Assert.Empty(classes.GetSubKeyNames());
            }
            Assert.Equal(HResults.S_FALSE, PerUserRegistration.UnregisterCore(sandbox.UserRoot));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PerUserRegistration_writes_absent_interface_marshaling_on_ACE_free_sandbox_and_removes_all_on_Off()
    {
        ComLibraries.EnsureRegistered();
        using var sandbox = new RegistrySandbox();
        string dir = Directory.CreateTempSubdirectory("calcdb-reg-acefree-").FullName;
        try
        {
            Assert.Equal(HResults.S_OK, TypeLibrary.SaveImages(dir));
            string module = Path.Combine(dir, "CalcDb.dll");

            // Empty mergedRoot simulates ACE-free Windows: Own writes Interface\{iid} referencing Own LIBIDs.
            Assert.Equal(HResults.S_OK, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Own));
            using (RegistryKey classes = sandbox.UserRoot.OpenSubKey(PerUserRegistration.Classes)!)
            {
                string dbEngineIid = DaoTypes.DBEngine.Iid.ToString("B").ToUpperInvariant();
                using RegistryKey? tlKey = classes.OpenSubKey($@"Interface\{dbEngineIid}\TypeLib");
                Assert.NotNull(tlKey);
                Assert.Equal(TypeLibrary.OwnDaoLibId.ToString("B").ToUpperInvariant(), tlKey.GetValue(""));
                Assert.Equal("c.0", tlKey.GetValue("Version"));
            }

            // Switch to Compat on ACE-free Windows: Interface\{iid} references Compat LIBIDs without duplicates.
            Assert.Equal(HResults.S_OK, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Compat));
            using (RegistryKey classes = sandbox.UserRoot.OpenSubKey(PerUserRegistration.Classes)!)
            {
                string dbEngineIid = DaoTypes.DBEngine.Iid.ToString("B").ToUpperInvariant();
                using RegistryKey? tlKey = classes.OpenSubKey($@"Interface\{dbEngineIid}\TypeLib");
                Assert.NotNull(tlKey);
                Assert.Equal(DaoTypes.Library.Guid.ToString("B").ToUpperInvariant(), tlKey.GetValue(""));
                Assert.Equal("c.0", tlKey.GetValue("Version"));
            }

            Assert.Equal(HResults.S_OK, PerUserRegistration.UnregisterCore(sandbox.UserRoot));
            Assert.Null(sandbox.UserRoot.OpenSubKey(PerUserRegistration.Root));
            using (RegistryKey classes = sandbox.UserRoot.OpenSubKey(PerUserRegistration.Classes)!)
            {
                Assert.Empty(classes.GetSubKeyNames());
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PerUserRegistration_refuses_missing_compat_tlb_and_foreign_HKCU_conflict_without_disturbing_state()
    {
        ComLibraries.EnsureRegistered();
        using var sandbox = new RegistrySandbox();
        string dir = Directory.CreateTempSubdirectory("calcdb-reg-guards-").FullName;
        try
        {
            Assert.Equal(HResults.S_OK, TypeLibrary.SaveImages(dir));
            string module = Path.Combine(dir, "CalcDb.dll");

            // Pre-existing foreign HKCU compat CLSID key (CLSID parent already exists): Own registers cleanly beside it.
            string foreignPath = $@"{PerUserRegistration.Classes}\CLSID\{ActivationProfile.CompatibilityDBEngine.Clsid.ToString("B").ToUpperInvariant()}";
            using (RegistryKey foreign = sandbox.UserRoot.CreateSubKey(foreignPath, writable: true))
            {
                foreign.SetValue("", "Foreign.Handler");
            }
            Assert.Equal(HResults.S_OK, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Own));

            // Remove compat tlb -> Compat fails ModuleNotFound and preserves the existing Own registration.
            File.Delete(Path.Combine(dir, "CalcDb.Dao.compat.tlb"));
            Assert.Equal(PerUserRegistration.ModuleNotFound, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Compat));
            AssertRecord(sandbox.UserRoot, module, expectedMode: "own", expectedCompatMode: null);

            // Restore all 4 images -> switching Own -> Compat detects the foreign HKCU compat CLSID key BEFORE
            // unregistering Own, returning AlreadyRegistered while preserving both Own and the foreign key!
            Assert.Equal(HResults.S_OK, TypeLibrary.SaveImages(dir));
            Assert.Equal(PerUserRegistration.AlreadyRegistered, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Compat));
            AssertRecord(sandbox.UserRoot, module, expectedMode: "own", expectedCompatMode: null);
            using (RegistryKey? stillForeign = sandbox.UserRoot.OpenSubKey(foreignPath))
            {
                Assert.NotNull(stillForeign);
                Assert.Equal("Foreign.Handler", stillForeign.GetValue(""));
            }

            // Unregister Own cleanly (returns S_OK, leaving the foreign key untouched), and verify Compat still refuses AlreadyRegistered.
            Assert.Equal(HResults.S_OK, PerUserRegistration.UnregisterCore(sandbox.UserRoot));
            Assert.Equal(PerUserRegistration.AlreadyRegistered, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Compat));
            using (RegistryKey? stillForeignAfterOff = sandbox.UserRoot.OpenSubKey(foreignPath))
            {
                Assert.NotNull(stillForeignAfterOff);
                Assert.Equal("Foreign.Handler", stillForeignAfterOff.GetValue(""));
            }
            Assert.Null(sandbox.UserRoot.OpenSubKey(PerUserRegistration.Record));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ActivationProfile_Resolve_gates_compatibility_classes_strictly_on_exact_module_CompatMode()
    {
        ComLibraries.EnsureRegistered();
        using var sandbox = new RegistrySandbox();
        string dir = Directory.CreateTempSubdirectory("calcdb-resolve-gate-").FullName;
        try
        {
            Assert.Equal(HResults.S_OK, TypeLibrary.SaveImages(dir));
            string module = Path.Combine(dir, "CalcDb.dll");
            string otherModule = Path.Combine(dir, "other", "CalcDb.dll");

            // T-INT-48 default: with no active host and no CompatMode opt-in, compatibility CLSIDs are refused.
            Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(ActivationProfile.CompatibilityDBEngine.Clsid, out _, out HostBinding? defaultBinding));
            Assert.Null(defaultBinding);
            Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(ActivationProfile.CompatibilityConnection.Clsid, out _, out HostBinding? defaultAdoBinding));
            Assert.Null(defaultAdoBinding);
            Assert.Equal(HResults.S_OK, ActivationProfile.Resolve(ActivationProfile.OwnDBEngine.Clsid, out _, out HostBinding? ownBinding));
            Assert.Same(HostAnchor.Standalone, ownBinding);

            // Hook Resolve to read the isolated sandbox for `module`.
            ActivationProfile.StandaloneCompatOptInOverride = () => PerUserRegistration.IsCompatModeActive(sandbox.UserRoot, module);

            // Absent registration -> refused.
            Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(ActivationProfile.CompatibilityDBEngine.Clsid, out _, out _));

            // Own mode -> CompatMode is absent -> still refused.
            Assert.Equal(HResults.S_OK, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Own));
            Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(ActivationProfile.CompatibilityDBEngine.Clsid, out _, out _));

            // Compat mode registered for a DIFFERENT module path -> refused for `module`!
            Assert.Equal(HResults.S_OK, PerUserRegistration.RegisterCore(module, sandbox.UserRoot, sandbox.MergedRoot, RegistrationMode.Compat));
            ActivationProfile.StandaloneCompatOptInOverride = () => PerUserRegistration.IsCompatModeActive(sandbox.UserRoot, otherModule);
            Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(ActivationProfile.CompatibilityDBEngine.Clsid, out _, out _));
            Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(ActivationProfile.CompatibilityConnection.Clsid, out _, out _));

            // Compat mode registered for this EXACT module path -> resolves to HostAnchor.Standalone.
            ActivationProfile.StandaloneCompatOptInOverride = () => PerUserRegistration.IsCompatModeActive(sandbox.UserRoot, module);
            Assert.Equal(HResults.S_OK, ActivationProfile.Resolve(ActivationProfile.CompatibilityDBEngine.Clsid, out ClassDescriptor? daoDesc, out HostBinding? daoBinding));
            Assert.Equal(ActivationProfile.CompatibilityDBEngine, daoDesc);
            Assert.Same(HostAnchor.Standalone, daoBinding);

            Assert.Equal(HResults.S_OK, ActivationProfile.Resolve(ActivationProfile.CompatibilityConnection.Clsid, out ClassDescriptor? adoDesc, out HostBinding? adoBinding));
            Assert.Equal(ActivationProfile.CompatibilityConnection, adoDesc);
            Assert.Same(HostAnchor.Standalone, adoBinding);

            // Non-DAO/ADODB compatibility identities (ADOX.*, Microsoft.ACE.OLEDB.12.0) stay strictly Active-host-only (T-INT-48).
            foreach (ClassDescriptor nonSwitch in new[]
            {
                ActivationProfile.CompatibilityCatalog,
                ActivationProfile.CompatibilityTable,
                ActivationProfile.CompatibilityColumn,
                ActivationProfile.CompatibilityOleDbProvider,
            })
            {
                Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(nonSwitch.Clsid, out _, out HostBinding? nonSwitchBinding));
                Assert.Null(nonSwitchBinding);
            }

            // Switching to Off immediately restores T-INT-48 refusal.
            Assert.Equal(HResults.S_OK, PerUserRegistration.UnregisterCore(sandbox.UserRoot));
            Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(ActivationProfile.CompatibilityDBEngine.Clsid, out _, out _));
            Assert.Equal(HResults.CLASS_E_CLASSNOTAVAILABLE, ActivationProfile.Resolve(ActivationProfile.CompatibilityConnection.Clsid, out _, out _));
        }
        finally
        {
            ActivationProfile.StandaloneCompatOptInOverride = null;
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void VerifyPair(
        string ownPath,
        string compatPath,
        LibraryDecl compatDecl,
        Guid expectedOwnLibId,
        string expectedOwnName,
        string expectedOwnHelp,
        string expectedCompatHelp,
        Dictionary<string, string> expectedOwnTypeHelp,
        Dictionary<string, string> expectedCompatTypeHelp,
        Dictionary<string, Guid> expectedCreatableClsids)
    {
        Assert.Equal(HResults.S_OK, LoadTypeLibEx(ownPath, 2 /* REGKIND_NONE */, out nint ownLib));
        Assert.Equal(HResults.S_OK, LoadTypeLibEx(compatPath, 2 /* REGKIND_NONE */, out nint compatLib));
        try
        {
            (Guid ownGuid, int ownSysKind, ushort ownMajor, ushort ownMinor, ushort ownFlags) = GetLibAttr(ownLib);
            (Guid compatGuid, int compatSysKind, ushort compatMajor, ushort compatMinor, ushort compatFlags) = GetLibAttr(compatLib);

            Assert.Equal(expectedOwnLibId, ownGuid);
            Assert.Equal(compatDecl.Guid, compatGuid);
            Assert.NotEqual(ownGuid, compatGuid);
            Assert.Equal((compatSysKind, compatMajor, compatMinor, compatFlags), (ownSysKind, ownMajor, ownMinor, ownFlags));

            Assert.Equal((expectedOwnName, expectedOwnHelp), GetDocumentation(ownLib, -1));
            Assert.Equal((compatDecl.Name, expectedCompatHelp), GetDocumentation(compatLib, -1));
            Assert.Equal(expectedCompatHelp, compatDecl.Image.HelpString);

            uint ownCount = ((delegate* unmanaged<nint, uint>)Vt(ownLib)[3])(ownLib);
            uint compatCount = ((delegate* unmanaged<nint, uint>)Vt(compatLib)[3])(compatLib);
            Assert.Equal(compatCount, ownCount);

            var ownCoclassGuids = new HashSet<Guid>();
            var compatCoclassGuids = new HashSet<Guid>();
            var seenOwnTypeHelp = new HashSet<string>(StringComparer.Ordinal);
            var seenCompatTypeHelp = new HashSet<string>(StringComparer.Ordinal);
            int interfaceCount = 0;
            int coclassCount = 0;

            for (uint k = 0; k < ownCount; k++)
            {
                (string? ownName, string? ownHelp) = GetDocumentation(ownLib, (int)k);
                (string? compatName, string? compatHelp) = GetDocumentation(compatLib, (int)k);
                Assert.Equal(compatName, ownName);

                string? expectedOwnDoc = ownName is not null && expectedOwnTypeHelp.TryGetValue(ownName, out string? oh) ? oh : null;
                if (expectedOwnDoc is not null && ownName is not null)
                {
                    seenOwnTypeHelp.Add(ownName);
                }
                Assert.Equal(expectedOwnDoc, ownHelp);

                string? expectedCompatDoc = compatName is not null && expectedCompatTypeHelp.TryGetValue(compatName, out string? ch) ? ch : null;
                if (expectedCompatDoc is not null && compatName is not null)
                {
                    seenCompatTypeHelp.Add(compatName);
                }
                Assert.Equal(expectedCompatDoc, compatHelp);

                (Guid ownTypeGuid, int ownKind) = GetTypeGuidAndKind(ownLib, k);
                (Guid compatTypeGuid, int compatKind) = GetTypeGuidAndKind(compatLib, k);
                Assert.Equal(compatKind, ownKind);

                if (ownKind == 5 /* TKIND_COCLASS */)
                {
                    coclassCount++;
                    Assert.NotEqual(Guid.Empty, ownTypeGuid);
                    Assert.NotEqual(compatTypeGuid, ownTypeGuid);
                    Assert.True(ownCoclassGuids.Add(ownTypeGuid), $"Duplicate own coclass CLSID {ownTypeGuid} on {ownName}");
                    compatCoclassGuids.Add(compatTypeGuid);
                    if (ownName is not null && expectedCreatableClsids.TryGetValue(ownName, out Guid expectedClsid))
                    {
                        Assert.Equal(expectedClsid, ownTypeGuid);
                    }
                }
                else if (ownKind is 3 /* TKIND_INTERFACE */ or 4 /* TKIND_DISPATCH */)
                {
                    interfaceCount++;
                    Assert.Equal(compatTypeGuid, ownTypeGuid);
                }
            }

            Assert.Equal(expectedOwnTypeHelp.Count, seenOwnTypeHelp.Count);
            Assert.Equal(expectedCompatTypeHelp.Count, seenCompatTypeHelp.Count);
            Assert.Equal(compatDecl.Coclasses.Count, coclassCount);
            Assert.Empty(ownCoclassGuids.Intersect(compatCoclassGuids));
            Assert.True(interfaceCount > 0);
        }
        finally
        {
            Release(compatLib);
            Release(ownLib);
        }
    }

    private static void AssertInProcessLibId(InterfaceDecl iface, Guid expectedLibId, string expectedName)
    {
        nint ti = 0;
        Assert.Equal(HResults.S_OK, TypeLibrary.TypeInfoOf(iface, &ti));
        nint lib = 0;
        uint index = 0;
        try
        {
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, uint*, int>)Vt(ti)[18])(ti, &lib, &index));
            (Guid guid, _, _, _, _) = GetLibAttr(lib);
            Assert.Equal(expectedLibId, guid);
            (string? name, _) = GetDocumentation(lib, -1);
            Assert.Equal(expectedName, name);
        }
        finally
        {
            Release(lib);
            Release(ti);
        }
    }

    private static (Guid Guid, int SysKind, ushort Major, ushort Minor, ushort Flags) GetLibAttr(nint lib)
    {
        nint attr = 0;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)Vt(lib)[7])(lib, &attr));
        try
        {
            return (*(Guid*)attr, *(int*)(attr + 20), *(ushort*)(attr + 24), *(ushort*)(attr + 26), *(ushort*)(attr + 28));
        }
        finally
        {
            ((delegate* unmanaged<nint, nint, void>)Vt(lib)[12])(lib, attr);
        }
    }

    private static (Guid Guid, int Kind) GetTypeGuidAndKind(nint lib, uint index)
    {
        nint ti = 0;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, uint, nint*, int>)Vt(lib)[4])(lib, index, &ti));
        try
        {
            nint ta = 0;
            Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, nint*, int>)Vt(ti)[3])(ti, &ta));
            try
            {
                return (*(Guid*)ta, *(int*)(ta + 44));
            }
            finally
            {
                ((delegate* unmanaged<nint, nint, void>)Vt(ti)[19])(ti, ta);
            }
        }
        finally
        {
            Release(ti);
        }
    }

    private static (string? Name, string? Help) GetDocumentation(nint lib, int index)
    {
        nint name = 0, help = 0;
        Assert.Equal(HResults.S_OK, ((delegate* unmanaged<nint, int, nint*, nint*, uint*, nint*, int>)Vt(lib)[9])(lib, index, &name, &help, null, null));
        try
        {
            return (name == 0 ? null : Marshal.PtrToStringBSTR(name), help == 0 ? null : Marshal.PtrToStringBSTR(help));
        }
        finally
        {
            Marshal.FreeBSTR(name);
            Marshal.FreeBSTR(help);
        }
    }

    private static void PopulateSimulatedAceMdac(RegistryKey mergedRoot)
    {
        foreach (ClassDescriptor compat in PerUserRegistration.CompatSwitchClasses)
        {
            string clsid = compat.Clsid.ToString("B").ToUpperInvariant();
            using (RegistryKey k = mergedRoot.CreateSubKey($@"CLSID\{clsid}\InprocServer32", writable: true))
            {
                k.SetValue("", @"C:\Program Files\Simulated\ACEDAO.DLL");
            }
            using (RegistryKey k = mergedRoot.CreateSubKey($@"{compat.ProgId}\CLSID", writable: true))
            {
                k.SetValue("", clsid);
            }
        }
        foreach (LibraryDecl library in DeclarationIndex.Libraries)
        {
            string libid = library.Guid.ToString("B").ToUpperInvariant();
            string ver = PerUserRegistration.VersionKey(library);
            using (RegistryKey k = mergedRoot.CreateSubKey($@"TypeLib\{libid}\{ver}\0\win64", writable: true))
            {
                k.SetValue("", @"C:\Program Files\Simulated\ACEDAO.DLL");
            }
            foreach ((string iid, string name, _) in PerUserRegistration.Iids(library))
            {
                using RegistryKey k = mergedRoot.CreateSubKey($@"Interface\{iid}", writable: true);
                k.SetValue("", name);
            }
        }
    }

    private static void AssertRecord(RegistryKey userRoot, string module, string expectedMode, int? expectedCompatMode)
    {
        using RegistryKey? record = userRoot.OpenSubKey(PerUserRegistration.Record);
        Assert.NotNull(record);
        Assert.Equal(module, record.GetValue(PerUserRegistration.ModuleValue));
        Assert.Equal(expectedMode, record.GetValue(PerUserRegistration.ModeValue));
        if (expectedCompatMode is int expected)
        {
            Assert.Equal(expected, Assert.IsType<int>(record.GetValue(PerUserRegistration.CompatModeValue)));
        }
        else
        {
            Assert.Null(record.GetValue(PerUserRegistration.CompatModeValue));
        }
    }

    private static void AssertClassRegistered(RegistryKey classes, ClassDescriptor c, string module)
    {
        string clsid = c.Clsid.ToString("B").ToUpperInvariant();
        using RegistryKey? clsidKey = classes.OpenSubKey($@"CLSID\{clsid}");
        Assert.NotNull(clsidKey);
        Assert.Equal(c.Description, clsidKey.GetValue(""));
        using RegistryKey? server = classes.OpenSubKey($@"CLSID\{clsid}\InprocServer32");
        Assert.NotNull(server);
        Assert.Equal(module, server.GetValue(""));
        Assert.Equal("Apartment", server.GetValue("ThreadingModel"));
        using RegistryKey? clsidProgId = classes.OpenSubKey($@"CLSID\{clsid}\ProgID");
        Assert.NotNull(clsidProgId);
        Assert.Equal(c.ProgId, clsidProgId.GetValue(""));
        using RegistryKey? progKey = classes.OpenSubKey(c.ProgId);
        Assert.NotNull(progKey);
        Assert.Equal(c.Description, progKey.GetValue(""));
        using RegistryKey? progClsid = classes.OpenSubKey($@"{c.ProgId}\CLSID");
        Assert.NotNull(progClsid);
        Assert.Equal(clsid, progClsid.GetValue(""));
    }

    private static void AssertClassAbsent(RegistryKey classes, ClassDescriptor c)
    {
        string clsid = c.Clsid.ToString("B").ToUpperInvariant();
        Assert.Null(classes.OpenSubKey($@"CLSID\{clsid}"));
        Assert.Null(classes.OpenSubKey(c.ProgId));
    }

    private static void AssertTypeLibRegistered(RegistryKey classes, LibraryDecl library, string expectedPath)
    {
        string libid = library.Guid.ToString("B").ToUpperInvariant();
        string ver = PerUserRegistration.VersionKey(library);
        using RegistryKey? win64 = classes.OpenSubKey($@"TypeLib\{libid}\{ver}\{library.Lcid:x}\win64");
        Assert.NotNull(win64);
        Assert.Equal(expectedPath, win64.GetValue(""));
    }

    private static void AssertTypeLibAbsent(RegistryKey classes, LibraryDecl library)
    {
        string libid = library.Guid.ToString("B").ToUpperInvariant();
        Assert.Null(classes.OpenSubKey($@"TypeLib\{libid}"));
    }

    private sealed class RegistrySandbox : IDisposable
    {
        private const string SandboxParent = @"Software\CalcDbTest";
        private readonly string _sandboxName = "Switcher_" + Guid.NewGuid().ToString("N");
        private readonly string _sandboxPath;

        public RegistryKey UserRoot { get; }

        public RegistryKey MergedRoot { get; }

        public RegistrySandbox()
        {
            _sandboxPath = $@"{SandboxParent}\{_sandboxName}";
            using RegistryKey root = Registry.CurrentUser.CreateSubKey(_sandboxPath, writable: true);
            UserRoot = root.CreateSubKey("HKCU", writable: true);
            MergedRoot = root.CreateSubKey("HKCR", writable: true);
        }

        public void Dispose()
        {
            UserRoot.Dispose();
            MergedRoot.Dispose();
            Registry.CurrentUser.DeleteSubKeyTree(_sandboxPath, throwOnMissingSubKey: false);
            using RegistryKey? parent = Registry.CurrentUser.OpenSubKey(SandboxParent);
            if (parent is { SubKeyCount: 0, ValueCount: 0 })
            {
                parent.Close();
                Registry.CurrentUser.DeleteSubKey(SandboxParent, throwOnMissingSubKey: false);
            }
        }
    }

    [Fact]
    public void Deployment_manifests_and_assembly_versions_match_v1_2_class_descriptions()
    {
        string root = DeclarationGenerationTests.Root();
        XNamespace asm = "urn:schemas-microsoft-com:asm.v1";

        XDocument ownDoc = XDocument.Load(Path.Combine(root, "src", "CalcDb.Com", "deploy", "CalcDb.Own.manifest"));
        XDocument compatDoc = XDocument.Load(Path.Combine(root, "src", "CalcDb.Com", "deploy", "CalcDb.Compat.manifest"));

        Assert.Equal("1.3.0.0", (string?)ownDoc.Root?.Element(asm + "assemblyIdentity")?.Attribute("version"));
        Assert.Equal("1.3.0.0", (string?)compatDoc.Root?.Element(asm + "assemblyIdentity")?.Attribute("version"));

        Dictionary<Guid, (string ProgId, string Description)> ownManifest = ownDoc
            .Descendants(asm + "comClass")
            .ToDictionary(
                e => Guid.Parse((string)e.Attribute("clsid")!),
                e => ((string)e.Attribute("progid")!, (string)e.Attribute("description")!));
        Dictionary<Guid, (string ProgId, string Description)> compatManifest = compatDoc
            .Descendants(asm + "comClass")
            .ToDictionary(
                e => Guid.Parse((string)e.Attribute("clsid")!),
                e => ((string)e.Attribute("progid")!, (string)e.Attribute("description")!));

        foreach (ClassDescriptor c in ActivationProfile.Classes)
        {
            Dictionary<Guid, (string ProgId, string Description)> map = c.Role == ActivationRole.Own ? ownManifest : compatManifest;
            Assert.True(map.TryGetValue(c.Clsid, out (string ProgId, string Description) entry), $"Missing manifest entry for {c.ProgId}");
            Assert.Equal(c.ProgId, entry.ProgId);
            Assert.Equal(c.Description, entry.Description);
        }

        Assert.Equal(new Version(1, 3, 0, 0), typeof(TypeLibrary).Assembly.GetName().Version);
        Assert.Equal(new Version(1, 3, 0, 0), typeof(ActivationProfile).Assembly.GetName().Version);
    }
}
