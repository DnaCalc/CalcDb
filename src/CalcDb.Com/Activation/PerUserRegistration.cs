using CalcDb.Com.Com;
using CalcDb.Com.Declarations;
using Microsoft.Win32;

namespace CalcDb.Com.Activation;

/// <summary>Per-user HKCU registration mode for CalcDb (docs/work/libid-architecture.md; R-ACT-1 ACT-COEXIST).</summary>
internal enum RegistrationMode
{
    Off = 0,
    Own = 1,
    Compat = 2,
}

/// <summary>
/// Per-user HKCU-only registration switcher for CalcDb (R-ACT-1 ACT-COEXIST, ACT-NAME, ACT-CLSID;
/// W-08/activation-route-matrix, task gs33; docs/work/libid-architecture.md). Never writes to HKLM.
/// <list type="bullet">
/// <item><see cref="RegistrationMode.Own"/> (default): writes CalcDb's own classes (<c>CalcDb.DBEngine</c>,
/// <c>CalcDb.Connection</c>, ..., <c>CalcDb.OLEDB.12.0</c>) and CalcDb's own type libraries (<c>CalcDb.Dao.tlb</c> =
/// <c>CalcDbDAO</c>, <c>CalcDb.Adodb.tlb</c> = <c>CalcDbADODB</c> with CalcDb's own LIBIDs), plus <c>Interface\{iid}</c>
/// marshaling keys only where absent in HKCR. Safe side-by-side with Office/ACE/MDAC; never writes compatibility
/// CLSIDs, ProgIDs, LIBIDs, or <c>CompatMode</c>.</item>
/// <item><see cref="RegistrationMode.Compat"/> (explicit opt-in test switcher): writes everything in <c>Own</c> plus
/// <c>HKCU\Software\Classes</c> overrides for compatibility DAO and ADODB CLSIDs/ProgIDs (<c>DAO.DBEngine.120</c>,
/// <c>ADODB.Connection</c>/.<c>Recordset</c>/.<c>Command</c>/.<c>Stream</c>/.<c>Record</c>) and compatibility type
/// libraries (<c>CalcDb.Dao.compat.tlb</c>, <c>CalcDb.Adodb.compat.tlb</c>), recording <c>Mode = "compat"</c> and
/// <c>CompatMode = 1</c> under <c>HKCU\Software\CalcDb\Registration</c>.</item>
/// <item><see cref="RegistrationMode.Off"/>: deletes every recorded HKCU key created by either <c>Own</c> or
/// <c>Compat</c> (including <c>CompatMode</c>), restoring prior user state cleanly.</item>
/// </list>
/// Every key CalcDb creates carries <see cref="Marker"/> (the registration's id) and is listed, in creation order, under
/// <c>HKCU\Software\CalcDb\Registration</c> before its values are written; unregister deletes exactly the listed keys
/// that still carry the marker and have no subkeys, and nothing else. A key CalcDb did not create is never written or
/// deleted.
/// </summary>
internal static class PerUserRegistration
{
    public const string Classes = @"Software\Classes";

    public const string Root = @"Software\CalcDb";

    public const string Record = Root + @"\Registration";

    /// <summary>The value on every key CalcDb created: the registration's id.</summary>
    public const string Marker = "CalcDb.Registration";

    /// <summary>The record's values: id, module, mode, compat-mode marker, created keys (REG_MULTI_SZ, relative to HKCU\Software\Classes), skips.</summary>
    public const string IdValue = "Id";

    public const string ModuleValue = "Module";

    public const string ModeValue = "Mode";

    public const string CompatModeValue = "CompatMode";

    public const string KeysValue = "Keys";

    public const string SkippedValue = "Skipped";

    /// <summary>1 when the registration created HKCU\Software\CalcDb itself.</summary>
    public const string CreatedRootValue = "CreatedRoot";

    /// <summary>The type-library marshaler (oleaut32's PSOAInterface) and the dispinterface marshaler (PSDispatch).</summary>
    public const string TypeLibraryMarshaler = "{00020424-0000-0000-C000-000000000046}";

    public const string DispatchMarshaler = "{00020420-0000-0000-C000-000000000046}";

    /// <summary>A class or typelib key exists that CalcDb did not create (HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)).</summary>
    public const int AlreadyRegistered = unchecked((int)0x800700B7);

    /// <summary>No native CalcDb.dll or no required type-library image beside it (HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND)).</summary>
    public const int ModuleNotFound = unchecked((int)0x80070002);

    /// <summary>Unregister left a listed key: no longer CalcDb's, or with subkeys CalcDb did not write (ERROR_DIR_NOT_EMPTY).</summary>
    public const int KeysLeft = unchecked((int)0x80070091);

    /// <summary>Compatibility DAO and ADODB classes overridden in HKCU when <see cref="RegistrationMode.Compat"/> is explicitly opted into.</summary>
    internal static readonly ClassDescriptor[] CompatSwitchClasses =
    [
        ActivationProfile.CompatibilityDBEngine,
        ActivationProfile.CompatibilityConnection,
        ActivationProfile.CompatibilityRecordset,
        ActivationProfile.CompatibilityCommand,
        ActivationProfile.CompatibilityStream,
        ActivationProfile.CompatibilityRecord,
    ];

    /// <summary>True iff <paramref name="descriptor"/> is one of the DAO/ADODB classes covered by the HKCU <c>Compat</c> switcher.</summary>
    internal static bool IsCompatSwitchClass(ClassDescriptor descriptor) =>
        CompatSwitchClasses.Contains(descriptor);

    /// <summary>One key CalcDb creates, relative to HKCU\Software\Classes, and its values (a null name is the default value).</summary>
    public sealed record PlannedKey(string Path, IReadOnlyList<(string? Name, string Value)> Values);

    /// <summary>What a registration writes and what it leaves to the registration already present, with the reason.</summary>
    public sealed record Plan(IReadOnlyList<PlannedKey> Keys, IReadOnlyList<string> Skipped, IReadOnlyList<string> Conflicts);

    /// <summary>The library version key: hexadecimal major.minor, as the registry spells it (DAO 12.0 is "c.0").</summary>
    public static string VersionKey(LibraryDecl library) => $"{library.Major:x}.{library.Minor:x}";

    /// <summary>
    /// The <see cref="RegistrationMode.Own"/> plan for <paramref name="module"/> against the merged view
    /// <paramref name="merged"/> (HKCR). Pure: reads only.
    /// </summary>
    public static Plan For(string module, RegistryKey merged) =>
        For(module, merged, RegistrationMode.Own, userClasses: null);

    /// <summary>
    /// The plan for <paramref name="module"/> against the merged view <paramref name="merged"/> (HKCR) and
    /// <paramref name="userClasses"/> (<c>HKCU\Software\Classes</c>, null only if that key does not exist yet). Pure:
    /// reads only. In <see cref="RegistrationMode.Own"/>, conflicts are own class keys present in <paramref name="merged"/>.
    /// In <see cref="RegistrationMode.Compat"/>, compatibility overrides intentionally supersede HKLM entries in
    /// <paramref name="merged"/>, so conflicts for compatibility keys are checked against <paramref name="userClasses"/>.
    /// </summary>
    public static Plan For(string module, RegistryKey merged, RegistrationMode mode, RegistryKey? userClasses)
    {
        if (mode is not (RegistrationMode.Own or RegistrationMode.Compat))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Plan requires RegistrationMode.Own or RegistrationMode.Compat.");
        }
        ComLibraries.EnsureRegistered();
        var keys = new List<PlannedKey>();
        var skipped = new List<string>();
        var conflicts = new List<string>();

        foreach (ClassDescriptor c in ActivationProfile.Classes.Where(c => c.Role == ActivationRole.Own))
        {
            PlanClass(c, module, conflictScope: merged, keys, conflicts);
        }

        if (mode == RegistrationMode.Compat)
        {
            foreach (ClassDescriptor c in CompatSwitchClasses)
            {
                PlanClass(c, module, conflictScope: userClasses, keys, conflicts);
            }
        }

        string directory = Path.GetDirectoryName(module)!;
        var plannedInterfaceIids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (LibraryDecl compatLibrary in DeclarationIndex.Libraries)
        {
            LibraryDecl ownLibrary = TypeLibrary.OwnDeclaration(compatLibrary);
            string ownLibId = ownLibrary.Guid.ToString("B").ToUpperInvariant();
            string ownVersion = VersionKey(ownLibrary);
            string ownTypeLib = @"TypeLib\" + ownLibId;
            string? ownRegistered = SameMajor(merged, ownTypeLib, ownLibrary.Major);
            bool ownPlanned = false;

            if (ownRegistered is not null)
            {
                skipped.Add($@"{ownTypeLib}\{ownVersion}: {ownTypeLib}\{ownRegistered} is registered; LoadRegTypeLib would choose between them, so CalcDb's would shadow it");
            }
            else
            {
                if (userClasses is not null && Exists(userClasses, ownTypeLib))
                {
                    conflicts.Add(ownTypeLib);
                }
                PlanTypeLib(ownLibrary, ownLibId, ownVersion, ownTypeLib, Path.Combine(directory, TypeLibrary.OwnImageFile(compatLibrary)), directory, keys);
                ownPlanned = true;
            }

            if (mode == RegistrationMode.Compat)
            {
                string compatLibId = compatLibrary.Guid.ToString("B").ToUpperInvariant();
                string compatVersion = VersionKey(compatLibrary);
                string compatTypeLib = @"TypeLib\" + compatLibId;
                if (userClasses is not null && Exists(userClasses, compatTypeLib))
                {
                    conflicts.Add(compatTypeLib);
                }
                PlanTypeLib(compatLibrary, compatLibId, compatVersion, compatTypeLib, Path.Combine(directory, TypeLibrary.CompatImageFile(compatLibrary)), directory, keys);
                PlanInterfaces(compatLibrary, compatLibId, compatVersion, merged, plannedInterfaceIids, keys, skipped);
            }
            else if (ownPlanned)
            {
                PlanInterfaces(ownLibrary, ownLibId, ownVersion, merged, plannedInterfaceIids, keys, skipped);
            }
            else
            {
                foreach (string iid in Iids(ownLibrary).Select(i => i.Iid).Where(iid => !Exists(merged, @"Interface\" + iid)))
                {
                    skipped.Add($@"Interface\{iid}: not registered, and its library {ownLibId} {ownVersion} is the one registered, not CalcDb's");
                }
            }
        }

        return new(keys, skipped, conflicts);
    }

    private static void PlanClass(ClassDescriptor c, string module, RegistryKey? conflictScope, List<PlannedKey> keys, List<string> conflicts)
    {
        string clsid = c.Clsid.ToString("B").ToUpperInvariant();
        if (conflictScope is not null)
        {
            foreach (string path in new[] { @"CLSID\" + clsid, c.ProgId })
            {
                if (Exists(conflictScope, path))
                {
                    conflicts.Add(path);
                }
            }
        }
        keys.Add(new(@"CLSID\" + clsid, [(null, c.Description)]));
        keys.Add(new(@"CLSID\" + clsid + @"\InprocServer32", [(null, module), ("ThreadingModel", "Apartment")]));
        keys.Add(new(@"CLSID\" + clsid + @"\ProgID", [(null, c.ProgId)]));
        keys.Add(new(c.ProgId, [(null, c.Description)]));
        keys.Add(new(c.ProgId + @"\CLSID", [(null, clsid)]));
    }

    private static void PlanTypeLib(LibraryDecl library, string libid, string version, string typeLib, string tlbPath, string directory, List<PlannedKey> keys)
    {
        keys.Add(new(typeLib, []));
        keys.Add(new($@"{typeLib}\{version}", [(null, library.Image.HelpString ?? library.Name)]));
        keys.Add(new($@"{typeLib}\{version}\{library.Lcid:x}", []));
        keys.Add(new($@"{typeLib}\{version}\{library.Lcid:x}\win64", [(null, tlbPath)]));
        keys.Add(new($@"{typeLib}\{version}\FLAGS", [(null, library.Image.Flags.ToString("x"))]));
        keys.Add(new($@"{typeLib}\{version}\HELPDIR", [(null, directory)]));
    }

    private static void PlanInterfaces(LibraryDecl library, string libid, string version, RegistryKey merged, HashSet<string> plannedIids, List<PlannedKey> keys, List<string> skipped)
    {
        foreach ((string iid, string name, string? marshaler) in Iids(library))
        {
            if (!plannedIids.Add(iid))
            {
                continue;
            }
            string path = @"Interface\" + iid;
            if (Exists(merged, path))
            {
                skipped.Add($"{path} ({name}): registered; it marshals through the registered proxy/stub");
                continue;
            }
            if (marshaler is null)
            {
                skipped.Add($"{path} ({name}): a vtable interface that is not oleautomation, which the type-library marshaler cannot serve");
                continue;
            }
            keys.Add(new(path, [(null, name)]));
            keys.Add(new(path + @"\ProxyStubClsid", [(null, marshaler)]));
            keys.Add(new(path + @"\ProxyStubClsid32", [(null, marshaler)]));
            keys.Add(new(path + @"\TypeLib", [(null, libid), ("Version", version)]));
        }
    }

    /// <summary>
    /// Register the loaded CalcDb.dll for this user in <paramref name="mode"/> (default <see cref="RegistrationMode.Own"/>).
    /// A registration already recorded is removed first, so switching between <c>Own</c> and <c>Compat</c> or moving
    /// paths leaves no stale keys. On failure everything this call wrote is removed again.
    /// </summary>
    public static int Register(RegistrationMode mode = RegistrationMode.Own)
    {
        if (mode == RegistrationMode.Off)
        {
            return Unregister();
        }
        if (mode is not (RegistrationMode.Own or RegistrationMode.Compat))
        {
            return HResults.E_INVALIDARG;
        }
        if (NativeModule.File is not { } module)
        {
            return ModuleNotFound;
        }
        return RegisterCore(module, Registry.CurrentUser, Registry.ClassesRoot, mode);
    }

    internal static int RegisterCore(string module, RegistryKey userRoot, RegistryKey mergedClasses, RegistrationMode mode)
    {
        if (mode == RegistrationMode.Off)
        {
            return UnregisterCore(userRoot);
        }
        if (mode is not (RegistrationMode.Own or RegistrationMode.Compat))
        {
            return HResults.E_INVALIDARG;
        }
        ComLibraries.EnsureRegistered();
        string? directory = Path.GetDirectoryName(module);
        if (string.IsNullOrEmpty(directory) || !HasRequiredImages(directory, mode))
        {
            return ModuleNotFound;
        }
        if (mode == RegistrationMode.Compat && HasForeignCompatConflict(userRoot))
        {
            return AlreadyRegistered;
        }
        int previous = UnregisterCore(userRoot);
        if (previous < 0)
        {
            return previous;
        }
        using RegistryKey? userClasses = userRoot.OpenSubKey(Classes);
        Plan plan = For(module, mergedClasses, mode, userClasses);
        if (plan.Conflicts.Count > 0)
        {
            return AlreadyRegistered;
        }
        try
        {
            Write(userRoot, module, mode, plan);
            return HResults.S_OK;
        }
        catch (Exception e)
        {
            _ = UnregisterCore(userRoot);
            if (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                return e.HResult < 0 ? e.HResult : HResults.E_UNEXPECTED;
            }
            throw;
        }
    }

    private static bool HasForeignCompatConflict(RegistryKey userRoot)
    {
        using RegistryKey? userClasses = userRoot.OpenSubKey(Classes);
        if (userClasses is null)
        {
            return false;
        }
        string? currentId;
        using (RegistryKey? existingRecord = userRoot.OpenSubKey(Record))
        {
            currentId = existingRecord?.GetValue(IdValue) as string;
        }
        foreach (ClassDescriptor c in CompatSwitchClasses)
        {
            string clsid = c.Clsid.ToString("B").ToUpperInvariant();
            if (IsForeignKey(userClasses, @"CLSID\" + clsid, currentId) || IsForeignKey(userClasses, c.ProgId, currentId))
            {
                return true;
            }
        }
        foreach (LibraryDecl compatLibrary in DeclarationIndex.Libraries)
        {
            string compatTypeLib = @"TypeLib\" + compatLibrary.Guid.ToString("B").ToUpperInvariant();
            if (IsForeignKey(userClasses, compatTypeLib, currentId))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsForeignKey(RegistryKey root, string path, string? currentId)
    {
        using RegistryKey? key = root.OpenSubKey(path);
        if (key is null)
        {
            return false;
        }
        return string.IsNullOrEmpty(currentId) || key.GetValue(Marker) as string != currentId;
    }

    private static bool HasRequiredImages(string directory, RegistrationMode mode)
    {
        foreach (LibraryDecl l in DeclarationIndex.Libraries)
        {
            if (!File.Exists(Path.Combine(directory, TypeLibrary.OwnImageFile(l))))
            {
                return false;
            }
            if (mode == RegistrationMode.Compat && !File.Exists(Path.Combine(directory, TypeLibrary.CompatImageFile(l))))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Remove what the recorded registration created: S_OK when all of it is gone (or nothing was registered, S_FALSE);
    /// <see cref="KeysLeft"/> when a listed key is no longer CalcDb's or has subkeys, which stay listed.
    /// </summary>
    public static int Unregister() => UnregisterCore(Registry.CurrentUser);

    internal static int UnregisterCore(RegistryKey userRoot)
    {
        using RegistryKey? record = userRoot.OpenSubKey(Record, writable: true);
        if (record is null)
        {
            return HResults.S_FALSE;
        }
        // Always disarm CompatMode before removing keys so no partially-unregistered state can retain CompatMode = 1.
        record.DeleteValue(CompatModeValue, throwOnMissingValue: false);
        string id = record.GetValue(IdValue) as string ?? "";
        string[] created = record.GetValue(KeysValue) as string[] ?? [];
        var left = new List<string>();
        if (created.Length > 0)
        {
            using RegistryKey classes = userRoot.OpenSubKey(Classes, writable: true)
                ?? throw new IOException(@"HKCU\Software\Classes is missing");
            for (int i = created.Length - 1; i >= 0; i--)
            {
                string path = created[i];
                using (RegistryKey? key = classes.OpenSubKey(path))
                {
                    if (key is null)
                    {
                        continue; // already gone
                    }
                    if (id.Length == 0 || key.GetValue(Marker) as string != id || key.SubKeyCount > 0)
                    {
                        left.Insert(0, path);
                        continue;
                    }
                }
                classes.DeleteSubKey(path, throwOnMissingSubKey: false);
            }
        }
        if (left.Count > 0)
        {
            record.SetValue(ModeValue, "off");
            record.SetValue(KeysValue, left.ToArray(), RegistryValueKind.MultiString);
            return KeysLeft;
        }
        bool createdRoot = record.GetValue(CreatedRootValue) is int flag && flag == 1;
        record.Close();
        userRoot.DeleteSubKey(Record, throwOnMissingSubKey: false);
        if (createdRoot)
        {
            using RegistryKey? root = userRoot.OpenSubKey(Root);
            bool empty = root is { SubKeyCount: 0, ValueCount: 0 };
            root?.Close();
            if (empty)
            {
                userRoot.DeleteSubKey(Root, throwOnMissingSubKey: false);
            }
        }
        return HResults.S_OK;
    }

    /// <summary>
    /// True iff HKCU\Software\CalcDb\Registration records <c>CompatMode = 1</c> for the exact loaded native
    /// <c>CalcDb.dll</c> full path (never true under a managed host where <see cref="NativeModule.File"/> is null).
    /// </summary>
    internal static bool IsCompatModeActiveForLoadedModule()
    {
        string? module = NativeModule.File;
        return !string.IsNullOrEmpty(module) && IsCompatModeActive(Registry.CurrentUser, module);
    }

    /// <summary>
    /// True iff <paramref name="userRoot"/>\<see cref="Record"/> has <c>CompatMode == 1</c> AND its recorded
    /// <c>Module</c> full path matches <paramref name="modulePath"/> (case-insensitive full path comparison).
    /// </summary>
    internal static bool IsCompatModeActive(RegistryKey userRoot, string? modulePath)
    {
        if (string.IsNullOrWhiteSpace(modulePath))
        {
            return false;
        }
        string normalizedModule;
        try
        {
            normalizedModule = Path.GetFullPath(modulePath);
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return false;
        }
        try
        {
            using RegistryKey? record = userRoot.OpenSubKey(Record, writable: false);
            if (record is null)
            {
                return false;
            }
            if (record.GetValue(CompatModeValue) is not int compat || compat != 1)
            {
                return false;
            }
            if (record.GetValue(ModuleValue) is not string registered || string.IsNullOrWhiteSpace(registered))
            {
                return false;
            }
            string normalizedRegistered = Path.GetFullPath(registered);
            return string.Equals(normalizedRegistered, normalizedModule, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException or ArgumentException or PathTooLongException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The record first, then each key: created segment by segment, marked and listed before its values.</summary>
    private static void Write(RegistryKey userRoot, string module, RegistrationMode mode, Plan plan)
    {
        bool createdRoot = !Exists(userRoot, Root);
        using RegistryKey record = userRoot.CreateSubKey(Record, writable: true);
        string id = Guid.NewGuid().ToString("B").ToUpperInvariant();
        record.SetValue(CreatedRootValue, createdRoot ? 1 : 0, RegistryValueKind.DWord);
        record.SetValue(IdValue, id);
        record.SetValue(ModuleValue, module);
        record.SetValue(ModeValue, mode == RegistrationMode.Compat ? "compat" : "own");
        record.DeleteValue(CompatModeValue, throwOnMissingValue: false);
        record.SetValue(SkippedValue, plan.Skipped.ToArray(), RegistryValueKind.MultiString);
        var created = new List<string>();
        record.SetValue(KeysValue, Array.Empty<string>(), RegistryValueKind.MultiString);
        using RegistryKey classes = userRoot.CreateSubKey(Classes, writable: true);
        foreach (PlannedKey planned in plan.Keys)
        {
            using RegistryKey key = Ensure(classes, planned.Path, id, created, record);
            foreach ((string? name, string value) in planned.Values)
            {
                key.SetValue(name ?? "", value);
            }
        }
        if (mode == RegistrationMode.Compat)
        {
            record.SetValue(CompatModeValue, 1, RegistryValueKind.DWord);
        }
    }

    /// <summary>Open the key, creating each missing segment; a segment CalcDb creates is marked and listed at once.</summary>
    private static RegistryKey Ensure(RegistryKey classes, string path, string id, List<string> created, RegistryKey record)
    {
        string[] segments = path.Split('\\');
        RegistryKey current = classes;
        string sofar = "";
        try
        {
            for (int i = 0; i < segments.Length; i++)
            {
                sofar = i == 0 ? segments[0] : sofar + @"\" + segments[i];
                RegistryKey? next = current.OpenSubKey(segments[i], writable: true);
                bool last = i == segments.Length - 1;
                if (next is null)
                {
                    next = current.CreateSubKey(segments[i], writable: true);
                    try
                    {
                        next.SetValue(Marker, id);
                        created.Add(sofar);
                        record.SetValue(KeysValue, created.ToArray(), RegistryValueKind.MultiString);
                    }
                    catch
                    {
                        next.Dispose();
                        try
                        {
                            current.DeleteSubKey(segments[i], throwOnMissingSubKey: false);
                        }
                        catch
                        {
                        }
                        if (created.Count > 0 && created[^1] == sofar)
                        {
                            created.RemoveAt(created.Count - 1);
                            try
                            {
                                record.SetValue(KeysValue, created.ToArray(), RegistryValueKind.MultiString);
                            }
                            catch
                            {
                            }
                        }
                        throw;
                    }
                }
                else if (last && next.GetValue(Marker) as string != id)
                {
                    next.Dispose();
                    throw new IOException($@"HKCU\{Classes}\{sofar} exists and is not CalcDb's: it is never written");
                }
                if (!ReferenceEquals(current, classes))
                {
                    current.Dispose();
                }
                current = next;
            }
            return current;
        }
        catch
        {
            if (!ReferenceEquals(current, classes))
            {
                current.Dispose();
            }
            throw;
        }
    }

    private static bool Exists(RegistryKey root, string path)
    {
        using RegistryKey? key = root.OpenSubKey(path);
        return key is not null;
    }

    /// <summary>A registered version of the library with the same major, or null.</summary>
    private static string? SameMajor(RegistryKey merged, string typeLib, ushort major)
    {
        using RegistryKey? key = merged.OpenSubKey(typeLib);
        if (key is null)
        {
            return null;
        }
        foreach (string version in key.GetSubKeyNames())
        {
            int dot = version.IndexOf('.', StringComparison.Ordinal);
            if (dot > 0 && ushort.TryParse(version.AsSpan(0, dot), System.Globalization.NumberStyles.HexNumber, null, out ushort m) && m == major)
            {
                return version;
            }
        }
        return null;
    }

    /// <summary>
    /// Each interface of the library, by IID, with its marshaler: the type-library marshaler for a dual or oleautomation
    /// interface, PSDispatch for a dispinterface, none for another vtable interface.
    /// </summary>
    public static IEnumerable<(string Iid, string Name, string? Marshaler)> Iids(LibraryDecl library)
    {
        const int Dual = 0x40;
        const int OleAutomation = 0x100;
        foreach (InterfaceDecl i in library.Interfaces)
        {
            yield return (i.Iid.ToString("B").ToUpperInvariant(), i.Name, (i.VtableFlags & (Dual | OleAutomation)) != 0 ? TypeLibraryMarshaler : null);
        }
        foreach (MetadataDecl m in library.MetadataList)
        {
            string? marshaler = m.Kind == 4 ? DispatchMarshaler : (m.TypeFlags & (Dual | OleAutomation)) != 0 ? TypeLibraryMarshaler : null;
            yield return (m.Guid.ToString("B").ToUpperInvariant(), m.Name, marshaler);
        }
    }
}