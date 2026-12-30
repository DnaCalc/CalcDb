using System.Runtime.InteropServices;
using CalcDb.Com.Declarations;
using CalcDb.Values;

namespace CalcDb.Com.Com;

/// <summary>
/// CalcDb's own type information (II-13 §§2, 11, 16; docs/work/libid-architecture.md): dual-pair type libraries built
/// through ICreateTypeLib2 from the generated declarations, saved as deployment images beside the module by
/// <see cref="SaveImages"/> (run at publish by the CalcDbSaveTypeLibraries export) and loaded from disk, never
/// registered by default:
/// <list type="bullet">
/// <item>Own standalone pair (<c>CalcDb.Dao.tlb</c> = <c>CalcDbDAO</c>, <c>CalcDb.Adodb.tlb</c> = <c>CalcDbADODB</c>):
/// CalcDb's own deterministic LIBIDs and coclass CLSIDs sharing 100% identical Microsoft interface IIDs, safe to
/// register under HKCU side-by-side with Office/ACE/MDAC.</item>
/// <item>Compatibility pair (<c>CalcDb.Dao.compat.tlb</c> = <c>DAO</c>, <c>CalcDb.Adodb.compat.tlb</c> = <c>ADODB</c>):
/// Microsoft's compatibility LIBIDs (DAO 12.0, ADODB 6.1), reference coclass CLSIDs, and identical interface IIDs.
/// In-process <see cref="TypeInfoOf"/> loads the compatibility image so <c>IDispatch::GetTypeInfo</c> and
/// <c>ITypeLib::GetLibAttr</c> keep exact ACE 16 parity.</item>
/// </list>
/// Dual interfaces are created as TKIND_INTERFACE with their captured flags on IDispatch (stdole2), so each has its
/// dispatch view and, through GetRefTypeOfImplType(-1), its vtable view. Each is loaded once, on first use, and
/// retained for the module's lifetime.
/// <para>
/// R-ACT-1 ACT-META (77wt): in an x64 process ACE's DAO library reports SYS_WIN32 and ADO's SYS_WIN64, both with
/// LIBFLAG_FHASDISKIMAGE (r-str-ado-act act-dao120, ado-describe, act-ado-classes); the image takes the system kind,
/// flags, help strings and type order the capture gives (<see cref="LibraryImage"/>). Measured on the reference machine
/// (TypeLibraryTests): a library used in memory reports LIBFLAGS 0 whatever SetLibFlags asked, and a SYS_WIN32 one its
/// vtable offsets in 4-byte units; loaded from its saved image it reports the flags, and oleaut32 scales a SYS_WIN32
/// image's offsets and sizes to the process's 8 bytes, giving exactly the captured x64 offsets. So a library is built
/// with the captured offsets in its system kind's pointer units, saved, and only ever used as loaded from its image.
/// </para>
/// </summary>
public static unsafe partial class TypeLibrary
{
    /// <summary>CalcDb's own deterministic LIBID for <c>CalcDbDAO</c> (<c>CalcDb.Dao.tlb</c>, 12.0).</summary>
    public static readonly Guid OwnDaoLibId = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E601");

    /// <summary>CalcDb's own deterministic LIBID for <c>CalcDbADODB</c> (<c>CalcDb.Adodb.tlb</c>, 6.1).</summary>
    public static readonly Guid OwnAdodbLibId = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E602");

    /// <summary>CalcDb's own creatable coclass CLSIDs (shared with ActivationProfile as the single source of truth).</summary>
    public static readonly Guid OwnDBEngineClsid = new("D44A3A3E-4FD9-4426-A7B7-8351E8421EBF");

    public static readonly Guid OwnConnectionClsid = new("B29F5595-8BF1-4AA8-9397-1F2F10F3A101");

    public static readonly Guid OwnRecordsetClsid = new("892D19AC-84CA-4F73-8A3E-00B7C066245A");

    public static readonly Guid OwnCommandClsid = new("7AF35BF5-1686-4FB7-AA3E-9DC4EF68ECD5");

    public static readonly Guid OwnStreamClsid = new("95C5FB19-3B72-4FFA-868F-12A68495FF37");

    public static readonly Guid OwnRecordClsid = new("2CA37905-9986-469E-8E8D-8E14E85E606E");

    private static readonly Dictionary<string, Guid> OwnDaoCoclassClsids = new(StringComparer.Ordinal)
    {
        ["DBEngine"] = OwnDBEngineClsid,
        ["TableDef"] = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E611"),
        ["Field"] = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E612"),
        ["Index"] = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E613"),
        ["QueryDef"] = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E614"),
        ["Relation"] = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E615"),
        ["User"] = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E616"),
        ["Group"] = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E617"),
        ["PrivDBEngine"] = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E618"),
    };

    private static readonly Dictionary<string, Guid> OwnAdodbCoclassClsids = new(StringComparer.Ordinal)
    {
        ["Connection"] = OwnConnectionClsid,
        ["Record"] = OwnRecordClsid,
        ["Stream"] = OwnStreamClsid,
        ["Command"] = OwnCommandClsid,
        ["Recordset"] = OwnRecordsetClsid,
        ["Parameter"] = new("8F1A6C2E-9D41-4E53-B712-3A94D0C8E621"),
    };

    private static readonly Lock Gate = new();
    private static readonly Dictionary<LibraryDecl, (nint Library, int Failure)> Loaded = new(ReferenceEqualityComparer.Instance);

    /// <summary>The step that failed when a library could not be built, saved or loaded (diagnostics), or null.</summary>
    public static string? BuildFailureStep { get; private set; }

    /// <summary>
    /// Where the images are: the directory of CalcDb.dll, the deployment image (II-13 §16). A managed test host sets
    /// it to where it saved them, before the first use.
    /// </summary>
    public static string ImageDirectory { get; set; } = ModuleDirectory();

    /// <summary>The own standalone image file of a library: <c>CalcDb.Dao.tlb</c>, <c>CalcDb.Adodb.tlb</c>.</summary>
    public static string OwnImageFile(LibraryDecl decl) => decl.Name switch
    {
        "DAO" or "CalcDbDAO" => "CalcDb.Dao.tlb",
        "ADODB" or "CalcDbADODB" => "CalcDb.Adodb.tlb",
        _ => "CalcDb." + decl.Name + ".tlb",
    };

    /// <summary>The compatibility image file of a library: <c>CalcDb.Dao.compat.tlb</c>, <c>CalcDb.Adodb.compat.tlb</c>.</summary>
    public static string CompatImageFile(LibraryDecl decl) => decl.Name switch
    {
        "DAO" or "CalcDbDAO" => "CalcDb.Dao.compat.tlb",
        "ADODB" or "CalcDbADODB" => "CalcDb.Adodb.compat.tlb",
        _ => "CalcDb." + decl.Name + ".compat.tlb",
    };

    /// <summary>The default (own standalone) image file of a library: <c>CalcDb.Dao.tlb</c>, <c>CalcDb.Adodb.tlb</c>.</summary>
    public static string ImageFile(LibraryDecl decl) => OwnImageFile(decl);

    /// <summary>
    /// Derives CalcDb's own standalone <see cref="LibraryDecl"/> (<c>CalcDbDAO</c> / <c>CalcDbADODB</c>) from a
    /// compatibility declaration: fresh deterministic CalcDb LIBID and coclass CLSIDs while preserving 100% identical
    /// Microsoft interface IIDs, vtable layouts, enums, aliases, modules, metadata, flags, and type order.
    /// </summary>
    public static LibraryDecl OwnDeclaration(LibraryDecl compat)
    {
        (string ownName, Guid ownLibId, string ownHelp, Dictionary<string, Guid> coclassMap, IReadOnlyList<(string Type, string HelpString)> ownTypeHelp) = compat.Name switch
        {
            "DAO" => (
                "CalcDbDAO",
                OwnDaoLibId,
                "CalcDb 1.4 DAO Object Library",
                OwnDaoCoclassClsids,
                new (string Type, string HelpString)[]
                {
                    ("DBEngine", "CalcDb 1.4 DAO Database Engine"),
                    ("PrivDBEngine", "CalcDb 1.4 DAO Private Database Engine"),
                }),
            "ADODB" => (
                "CalcDbADODB",
                OwnAdodbLibId,
                "CalcDb 1.4 ActiveX Data Objects Library",
                OwnAdodbCoclassClsids,
                new (string Type, string HelpString)[]
                {
                    ("Connection", "CalcDb 1.4 ADO Connection"),
                    ("Recordset", "CalcDb 1.4 ADO Recordset"),
                    ("Command", "CalcDb 1.4 ADO Command"),
                    ("Stream", "CalcDb 1.4 ADO Stream"),
                    ("Record", "CalcDb 1.4 ADO Record"),
                }),
            _ => throw new ArgumentException($"Library '{compat.Name}' does not have an own standalone identity.", nameof(compat)),
        };
        var ownCoclasses = new CoclassDecl[compat.Coclasses.Count];
        for (int i = 0; i < compat.Coclasses.Count; i++)
        {
            CoclassDecl c = compat.Coclasses[i];
            if (!coclassMap.TryGetValue(c.Name, out Guid ownClsid))
            {
                throw new InvalidOperationException($"Missing own coclass CLSID mapping for '{compat.Name}.{c.Name}'.");
            }
            ownCoclasses[i] = c with { Guid = ownClsid };
        }
        return compat with
        {
            Name = ownName,
            Guid = ownLibId,
            Image = compat.Image with { HelpString = ownHelp, TypeHelp = ownTypeHelp },
            Coclasses = ownCoclasses,
        };
    }

    /// <summary>
    /// Build and save both the own standalone (<c>CalcDb.Dao.tlb</c>, <c>CalcDb.Adodb.tlb</c>) and compatibility
    /// (<c>CalcDb.Dao.compat.tlb</c>, <c>CalcDb.Adodb.compat.tlb</c>) images of every primary library into
    /// <paramref name="directory"/>; returns the first failure, or S_OK.
    /// </summary>
    public static int SaveImages(string directory)
    {
        var written = new List<string>();
        foreach (LibraryDecl compat in DeclarationIndex.Libraries)
        {
            (LibraryDecl Decl, string FileName)[] pair =
            [
                (OwnDeclaration(compat), OwnImageFile(compat)),
                (compat, CompatImageFile(compat)),
            ];
            foreach ((LibraryDecl decl, string fileName) in pair)
            {
                string targetPath = Path.Combine(directory, fileName);
                bool existedBefore = File.Exists(targetPath);
                int hr = Build(decl, targetPath, out nint built);
                if (hr < 0)
                {
                    if (!existedBefore && File.Exists(targetPath))
                    {
                        TryDeleteFile(targetPath);
                    }
                    foreach (string prior in written)
                    {
                        TryDeleteFile(prior);
                    }
                    return hr;
                }
                if (!existedBefore)
                {
                    written.Add(targetPath);
                }
                Release(built);
            }
        }
        return HResults.S_OK;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The ITypeInfo of an interface's dispatch view, retained for the caller, or the failure HRESULT.</summary>
    public static int TypeInfoOf(InterfaceDecl declaration, nint* result)
    {
        *result = 0;
        nint library = Library(DeclarationIndex.LibraryOf(declaration), out int failure);
        if (library == 0)
        {
            return failure;
        }
        Guid iid = declaration.Iid;
        return ((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(library)[6])(library, &iid, result); // ITypeLib::GetTypeInfoOfGuid
    }

    private static nint Library(LibraryDecl decl, out int failure)
    {
        lock (Gate)
        {
            if (Loaded.TryGetValue(decl, out (nint Library, int Failure) cached) && cached.Library != 0)
            {
                failure = cached.Failure;
                return cached.Library;
            }
            bool isCompanion = !DeclarationIndex.Libraries.Contains(decl);
            // In-process IDispatch::GetTypeInfo always loads the compatibility image for primary libraries so
            // ITypeLib::GetLibAttr matches Microsoft's DAO 12.0 / ADODB 6.1 identity (r-str-ado-act, r-dao-1-err-1).
            string imageFile = isCompanion ? ImageFile(decl) : CompatImageFile(decl);
            string path = Path.Combine(ImageDirectory, imageFile);
            int hr = OleAut.LoadTypeLibEx(path, 2 /* REGKIND_NONE */, out nint library);
            if ((hr < 0 || library == 0) && isCompanion)
            {
                hr = LoadOrBuildCompanion(decl, out library);
            }
            if (hr < 0 || library == 0)
            {
                if (!isCompanion)
                {
                    BuildFailureStep = $"LoadTypeLibEx {path} failed with 0x{hr:X8}";
                }
                failure = hr < 0 ? hr : HResults.E_UNEXPECTED;
                return 0;
            }
            Loaded[decl] = (library, hr);
            failure = hr;
            return library;
        }
    }

    /// <summary>
    /// Materializes a companion library (e.g. ADOX; BUG-CRB-031, II-13 §11) into a process-scoped temporary image,
    /// releases the <c>ICreateTypeLib2</c> creator, and loads the saved disk image via <c>LoadTypeLibEx</c> so
    /// <c>TLIBATTR.wLibFlags</c> reports <c>LIBFLAG_FHASDISKIMAGE</c> (<c>8</c>;
    /// <c>evidence/r-oledb-odbc/act-describe-companion-libraries</c> <c>e074bad337.a1</c> call 3), without
    /// modifying <see cref="BuildFailureStep"/> or the primary deployment directory.
    /// </summary>
    private static int LoadOrBuildCompanion(LibraryDecl decl, out nint library)
    {
        library = 0;
        string tempDir = Path.Combine(Path.GetTempPath(), "calcdb-companion-" + Environment.ProcessId);
        string tempPath = Path.Combine(tempDir, ImageFile(decl));
        try
        {
            Directory.CreateDirectory(tempDir);
        }
        catch (Exception)
        {
            tempPath = Path.Combine(Path.GetTempPath(), $"CalcDb.{decl.Name}.{Environment.ProcessId}.tlb");
        }
        int hr = Build(decl, tempPath, out nint built, recordFailureStep: false, fallbackMissingTypesToDispatch: true);
        if (hr < 0 || built == 0)
        {
            TryDeleteFile(tempPath);
            return hr < 0 ? hr : HResults.E_UNEXPECTED;
        }
        // Release the ICreateTypeLib2 creator before LoadTypeLibEx so oleaut32 loads the saved disk image
        // with LIBFLAG_FHASDISKIMAGE (8) instead of reusing/falling back to the in-memory creator (flags 0;
        // evidence/r-oledb-odbc/act-describe-companion-libraries e074bad337.a1 call 3).
        Release(built);
        int loadHr = OleAut.LoadTypeLibEx(tempPath, 2 /* REGKIND_NONE */, out nint loaded);
        if (loadHr >= 0 && loaded != 0)
        {
            library = loaded;
            return loadHr;
        }
        TryDeleteFile(tempPath);
        return loadHr < 0 ? loadHr : HResults.E_UNEXPECTED;
    }

    /// <summary>The directory of the native CalcDb.dll; under a managed host, the application's base directory.</summary>
    private static string ModuleDirectory() => NativeModule.File is { } file ? Path.GetDirectoryName(file)! : AppContext.BaseDirectory;

    private static nint* Vt(nint unknown) => *(nint**)unknown;

    private static void Check(int hr, string step)
    {
        if (hr < 0)
        {
            throw new TypeLibraryException(step, hr);
        }
    }

    /// <summary>
    /// Build a library from its declarations in its captured system kind and save it to <paramref name="saveAs"/>. The
    /// result is the in-memory library, whose offsets are in that kind's units: callers use the loaded image.
    /// </summary>
    internal static int Build(LibraryDecl decl, string saveAs, out nint library) =>
        Build(decl, saveAs, out library, recordFailureStep: true, fallbackMissingTypesToDispatch: false);

    private static int Build(
        LibraryDecl decl,
        string saveAs,
        out nint library,
        bool recordFailureStep,
        bool fallbackMissingTypesToDispatch)
    {
        library = 0;
        nint create = 0;
        nint stdole = 0;
        var infos = new Dictionary<string, nint>(StringComparer.Ordinal);
        try
        {
            LibraryImage image = decl.Image;
            int pointerBytes = image.SysKind == 1 /* SYS_WIN32 */ ? 4 : 8;
            Check(OleAut.CreateTypeLib2(image.SysKind, saveAs, out create), "CreateTypeLib2");
            Guid guid = decl.Guid;
            Check(Call(create, 6, &guid), "SetGuid");
            Check(CallText(create, 4, decl.Name), "SetName");
            Check(((delegate* unmanaged<nint, ushort, ushort, int>)Vt(create)[5])(create, decl.Major, decl.Minor), "SetVersion");
            Check(((delegate* unmanaged<nint, uint, int>)Vt(create)[10])(create, (uint)decl.Lcid), "SetLcid");
            Check(((delegate* unmanaged<nint, uint, int>)Vt(create)[11])(create, (uint)image.Flags), "SetLibFlags");
            if (image.HelpString is { } libraryHelp)
            {
                Check(CallText(create, 7, libraryHelp), "SetDocString");
            }
            Check(OleAut.LoadTypeLibEx("stdole2.tlb", 2 /* REGKIND_NONE */, out stdole), "LoadTypeLibEx stdole2");
            Guid dispatchIid = ComIids.IDispatch;
            nint dispatchInfo = 0;
            Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(stdole)[6])(stdole, &dispatchIid, &dispatchInfo), "stdole IDispatch");
            infos["IDispatch"] = dispatchInfo;
            Guid unknownIid = ComIids.IUnknown;
            nint unknownInfo = 0;
            Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(stdole)[6])(stdole, &unknownIid, &unknownInfo), "stdole IUnknown");
            infos["IUnknown"] = unknownInfo;

            // Pass 1: every type exists, so any can be referenced; created in the captured order, which gives each its
            // ITypeLib::GetTypeInfo index.
            var kinds = new Dictionary<string, (int Kind, Guid Guid, int Flags)>(StringComparer.Ordinal);
            foreach (EnumDecl e in decl.Enums)
            {
                kinds.Add(e.Name, (0 /* TKIND_ENUM */, e.Guid, 0));
            }
            foreach (ModuleDecl m in decl.ModuleList)
            {
                kinds.Add(m.Name, (2 /* TKIND_MODULE */, m.Guid, m.TypeFlags));
            }
            foreach (InterfaceDecl i in decl.Interfaces)
            {
                kinds.Add(i.Name, (3 /* TKIND_INTERFACE */, i.Iid, i.VtableFlags));
            }
            foreach (MetadataDecl m in decl.MetadataList)
            {
                kinds.Add(m.Name, (m.Kind, m.Guid, m.TypeFlags));
            }
            foreach (CoclassDecl c in decl.Coclasses)
            {
                kinds.Add(c.Name, (5 /* TKIND_COCLASS */, c.Guid, c.TypeFlags));
            }
            foreach (AliasDecl a in decl.AliasList)
            {
                kinds.Add(a.Name, (6 /* TKIND_ALIAS */, a.Guid, a.TypeFlags));
            }
            if (image.TypeOrder.Count != kinds.Count || image.TypeOrder.Any(n => !kinds.ContainsKey(n)))
            {
                throw new TypeLibraryException(decl.Name + " type order does not list every declared type", HResults.E_UNEXPECTED);
            }
            foreach (string name in image.TypeOrder)
            {
                (int kind, Guid typeGuid, int flags) = kinds[name];
                infos[name] = NewType(create, name, kind, typeGuid, flags);
            }
            foreach ((string type, string help) in image.TypeHelp)
            {
                Check(CallText(infos[type], 5, help), type + " SetDocString");
            }

            // Pass 2: members and relations.
            foreach (AliasDecl a in decl.AliasList)
            {
                nint ti = infos[a.Name];
                var arena = new List<nint>();
                try
                {
                    TypeDesc target = TypeOf(a.Target, ti, infos, bytes =>
                    {
                        nint block = (nint)NativeMemory.AllocZeroed((nuint)bytes);
                        arena.Add(block);
                        return block;
                    }, fallbackMissingTypesToDispatch);
                    Check(((delegate* unmanaged<nint, TypeDesc*, int>)Vt(ti)[17])(ti, &target), a.Name + " SetTypeDescAlias");
                }
                finally
                {
                    foreach (nint block in arena)
                    {
                        NativeMemory.Free((void*)block);
                    }
                }
            }
            foreach (EnumDecl e in decl.Enums)
            {
                nint ti = infos[e.Name];
                for (int k = 0; k < e.Constants.Count; k++)
                {
                    AddConstant(ti, k, e.Constants[k].MemberId, e.Constants[k].Name, e.Constants[k].Value, e.Constants[k].Flags);
                }
            }
            foreach (ModuleDecl m in decl.ModuleList)
            {
                nint ti = infos[m.Name];
                for (int k = 0; k < m.Constants.Count; k++)
                {
                    AddTextConstant(ti, k, m.Constants[k].MemberId, m.Constants[k].Name, m.Constants[k].Text);
                }
            }
            foreach (InterfaceDecl i in decl.Interfaces)
            {
                nint ti = infos[i.Name];
                uint baseRef = Reference(ti, infos[i.BaseName]);
                Check(((delegate* unmanaged<nint, uint, uint, int>)Vt(ti)[10])(ti, 0, baseRef), $"{i.Name} AddImplType");
                for (int k = 0; k < i.Entries.Count; k++)
                {
                    AddFunction(ti, k, i.Entries[k], infos, i.Name, pointerBytes, 1 /* FUNC_PUREVIRTUAL */, fallbackMissingTypesToDispatch);
                }
            }
            foreach (MetadataDecl m in decl.MetadataList)
            {
                nint ti = infos[m.Name];
                uint baseRef = Reference(ti, infos[m.BaseName]);
                Check(((delegate* unmanaged<nint, uint, uint, int>)Vt(ti)[10])(ti, 0, baseRef), $"{m.Name} AddImplType");
                for (int k = 0; k < m.Functions.Count; k++)
                {
                    AddFunction(ti, k, m.Functions[k], infos, m.Name, pointerBytes, m.Kind == 4 ? 4 /* FUNC_DISPATCH */ : 1, fallbackMissingTypesToDispatch);
                }
            }
            foreach (CoclassDecl c in decl.Coclasses)
            {
                nint ti = infos[c.Name];
                for (int k = 0; k < c.Implements.Count; k++)
                {
                    uint href = Reference(ti, infos[c.Implements[k].Interface]);
                    Check(((delegate* unmanaged<nint, uint, uint, int>)Vt(ti)[10])(ti, (uint)k, href), $"{c.Name} AddImplType");
                    Check(((delegate* unmanaged<nint, uint, int, int>)Vt(ti)[11])(ti, (uint)k, c.Implements[k].ImplFlags), $"{c.Name} SetImplTypeFlags");
                }
            }

            // Lay out bases before the interfaces derived from them.
            var laidOut = new HashSet<string>(StringComparer.Ordinal) { "IDispatch", "IUnknown" };
            foreach (EnumDecl e in decl.Enums)
            {
                LayOut(infos[e.Name], e.Name, laidOut);
            }
            foreach (ModuleDecl m in decl.ModuleList)
            {
                LayOut(infos[m.Name], m.Name, laidOut);
            }
            foreach (AliasDecl a in decl.AliasList)
            {
                LayOutAlias(a, decl, infos, laidOut);
            }
            var bases = decl.Interfaces.Select(i => (i.Name, i.BaseName)).Concat(decl.MetadataList.Select(m => (m.Name, m.BaseName)))
                .ToDictionary(t => t.Name, t => t.BaseName, StringComparer.Ordinal);
            foreach (string name in bases.Keys)
            {
                LayOutInterface(name, bases, infos, laidOut);
            }
            foreach (CoclassDecl c in decl.Coclasses)
            {
                LayOut(infos[c.Name], c.Name, laidOut);
            }
            Check(((delegate* unmanaged<nint, int>)Vt(create)[12])(create), "SaveAllChanges " + saveAs);

            Guid typeLibIid = new("00020402-0000-0000-C000-000000000046");
            nint lib = 0;
            Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(create)[0])(create, &typeLibIid, &lib), "QueryInterface ITypeLib");
            library = lib;
            return HResults.S_OK;
        }
        catch (TypeLibraryException e)
        {
            if (recordFailureStep)
            {
                BuildFailureStep = e.Message;
            }
            return e.HResult;
        }
        finally
        {
            foreach (nint ti in infos.Values)
            {
                Release(ti);
            }
            if (stdole != 0)
            {
                Release(stdole);
            }
            if (create != 0)
            {
                Release(create);
            }
        }
    }

    /// <summary>An interface after its base (<paramref name="bases"/>: each interface's base, IDispatch and IUnknown laid out).</summary>
    private static void LayOutInterface(string name, Dictionary<string, string> bases, Dictionary<string, nint> infos, HashSet<string> laidOut)
    {
        if (laidOut.Contains(name))
        {
            return;
        }
        if (!laidOut.Contains(bases[name]))
        {
            LayOutInterface(bases[name], bases, infos, laidOut);
        }
        LayOut(infos[name], name, laidOut);
    }

    /// <summary>An alias after the alias it names (ADO: PositionEnum_Param names ADO_LONGPTR).</summary>
    private static void LayOutAlias(AliasDecl a, LibraryDecl decl, Dictionary<string, nint> infos, HashSet<string> laidOut)
    {
        if (laidOut.Contains(a.Name))
        {
            return;
        }
        if (a.Target.StartsWith("USERDEFINED ", StringComparison.Ordinal) && decl.AliasList.FirstOrDefault(x => x.Name == a.Target[12..]) is { } inner)
        {
            LayOutAlias(inner, decl, infos, laidOut);
        }
        LayOut(infos[a.Name], a.Name, laidOut);
    }

    private static void LayOut(nint createInfo, string name, HashSet<string> laidOut)
    {
        Check(((delegate* unmanaged<nint, int>)Vt(createInfo)[25])(createInfo), name + " LayOut");
        laidOut.Add(name);
    }

    /// <summary>A new type; the result is its ITypeInfo (the ICreateTypeInfo is queried for it when referenced).</summary>
    private static nint NewType(nint create, string name, int kind, Guid guid, int flags)
    {
        nint ti = 0;
        fixed (char* n = name)
        {
            Check(((delegate* unmanaged<nint, char*, int, nint*, int>)Vt(create)[3])(create, n, kind, &ti), name + " CreateTypeInfo");
        }
        Check(Call(ti, 3, &guid), name + " SetGuid");
        if (flags != 0)
        {
            Check(((delegate* unmanaged<nint, uint, int>)Vt(ti)[4])(ti, (uint)flags), name + " SetTypeFlags");
        }
        return ti;
    }

    /// <summary>The href of <paramref name="target"/> as seen from <paramref name="from"/> (ICreateTypeInfo::AddRefTypeInfo).</summary>
    private static uint Reference(nint from, nint target)
    {
        Guid typeInfoIid = new("00020401-0000-0000-C000-000000000046");
        nint info = 0;
        Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Vt(target)[0])(target, &typeInfoIid, &info), "QueryInterface ITypeInfo");
        try
        {
            uint href = 0;
            Check(((delegate* unmanaged<nint, nint, uint*, int>)Vt(from)[8])(from, info, &href), "AddRefTypeInfo");
            return href;
        }
        finally
        {
            Release(info);
        }
    }

    /// <summary>An enum constant: declared VT_INT, its value a VT_I4, as ACE's libraries declare them.</summary>
    private static void AddConstant(nint ti, int index, int memberId, string name, int value, int flags)
    {
        var desc = (VarDesc*)NativeMemory.AllocZeroed((nuint)sizeof(VarDesc));
        var cell = (Values.NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(Values.NativeVariant));
        try
        {
            cell->Vt = 3; // VT_I4
            *(int*)&cell->Int64 = value;
            desc->MemberId = memberId;
            desc->Value = (nint)cell;
            desc->Element.Type.Vt = 22; // VT_INT
            desc->VarFlags = (ushort)flags;
            desc->VarKind = 2; // VAR_CONST
            Check(((delegate* unmanaged<nint, uint, VarDesc*, int>)Vt(ti)[14])(ti, (uint)index, desc), name + " AddVarDesc");
            fixed (char* n = name)
            {
                Check(((delegate* unmanaged<nint, uint, char*, int>)Vt(ti)[16])(ti, (uint)index, n), name + " SetVarName");
            }
        }
        finally
        {
            NativeMemory.Free(cell);
            NativeMemory.Free(desc);
        }
    }

    /// <summary>A string constant of a module: declared VT_LPSTR, its value a VT_BSTR (as DAO's LanguageConstants).</summary>
    private static void AddTextConstant(nint ti, int index, int memberId, string name, string text)
    {
        var desc = (VarDesc*)NativeMemory.AllocZeroed((nuint)sizeof(VarDesc));
        var cell = (Values.NativeVariant*)NativeMemory.AllocZeroed((nuint)sizeof(Values.NativeVariant));
        nint bstr = Values.OwnedVariant.FromText(text).TransferBstr();
        try
        {
            cell->Vt = 8; // VT_BSTR
            cell->Pointer = bstr;
            desc->MemberId = memberId;
            desc->Value = (nint)cell;
            desc->Element.Type.Vt = 30; // VT_LPSTR
            desc->VarKind = 2; // VAR_CONST
            Check(((delegate* unmanaged<nint, uint, VarDesc*, int>)Vt(ti)[14])(ti, (uint)index, desc), name + " AddVarDesc");
            fixed (char* n = name)
            {
                Check(((delegate* unmanaged<nint, uint, char*, int>)Vt(ti)[16])(ti, (uint)index, n), name + " SetVarName");
            }
        }
        finally
        {
            Marshal.FreeBSTR(bstr);
            NativeMemory.Free(cell);
            NativeMemory.Free(desc);
        }
    }

    private static void AddFunction(nint ti, int index, VtableEntryDecl entry, Dictionary<string, nint> infos, string owner, int pointerBytes, int funcKind, bool fallbackMissingTypesToDispatch)
    {
        var arena = new List<nint>();
        nint Alloc(int bytes)
        {
            nint p = (nint)NativeMemory.AllocZeroed((nuint)bytes);
            arena.Add(p);
            return p;
        }
        var bstrs = new List<nint>();
        try
        {
            int count = entry.Parameters.Count;
            var desc = (FuncDesc*)Alloc(sizeof(FuncDesc));
            var parameters = count == 0 ? null : (ElemDesc*)Alloc(sizeof(ElemDesc) * count);
            for (int k = 0; k < count; k++)
            {
                ParamDecl p = entry.Parameters[k];
                parameters[k].Type = TypeOf(p.Type, ti, infos, Alloc, fallbackMissingTypesToDispatch);
                parameters[k].Param.Flags = (ushort)p.Flags;
                if (p.Default is { } d)
                {
                    var ex = (ParamDescEx*)Alloc(sizeof(ParamDescEx));
                    ex->Size = (uint)sizeof(ParamDescEx);
                    ex->Default.Vt = (ushort)d.Vt;
                    if (d.Text is { } text)
                    {
                        nint b = Values.OwnedVariant.FromText(text).TransferBstr();
                        bstrs.Add(b);
                        ex->Default.Pointer = b;
                    }
                    else if (d.Bits is { } bits)
                    {
                        ex->Default.Int64 = (long)bits;
                    }
                    else if (d.Integer is { } integer)
                    {
                        ex->Default.Int64 = integer;
                    }
                    parameters[k].Param.Extension = (nint)ex;
                }
            }
            desc->MemberId = entry.MemberId;
            desc->Parameters = (nint)parameters;
            desc->FuncKind = funcKind;
            desc->InvokeKind = (int)entry.Kind;
            desc->CallConv = 4; // CC_STDCALL
            desc->ParameterCount = (short)count;
            desc->OptionalCount = (short)entry.OptionalCount;
            desc->VtableOffset = (short)(entry.VtableOffset / 8 * pointerBytes); // captured in x64 bytes
            desc->Result.Type = TypeOf(entry.ReturnType, ti, infos, Alloc, fallbackMissingTypesToDispatch);
            desc->FuncFlags = (ushort)entry.FuncFlags;
            Check(((delegate* unmanaged<nint, uint, FuncDesc*, int>)Vt(ti)[9])(ti, (uint)index, desc), $"{owner}.{entry.Name} AddFuncDesc");

            // Names: the function, then its parameters up to the first unnamed one. A property put's value parameter
            // takes no name (SetFuncAndParamNames).
            bool put = entry.Kind is InvokeKind.PropertyPut or InvokeKind.PropertyPutRef;
            var names = new List<string> { entry.Name };
            names.AddRange(entry.Parameters.Take(put ? count - 1 : count).Select(p => p.Name).TakeWhile(n => n.Length > 0));
            var handles = names.Select(n => GCHandle.Alloc(n, GCHandleType.Pinned)).ToArray();
            try
            {
                nint* pointers = stackalloc nint[names.Count];
                for (int k = 0; k < names.Count; k++)
                {
                    pointers[k] = handles[k].AddrOfPinnedObject();
                }
                Check(((delegate* unmanaged<nint, uint, nint*, uint, int>)Vt(ti)[15])(ti, (uint)index, pointers, (uint)names.Count), $"{owner}.{entry.Name} SetFuncAndParamNames");
            }
            finally
            {
                foreach (GCHandle h in handles)
                {
                    h.Free();
                }
            }
        }
        finally
        {
            foreach (nint b in bstrs)
            {
                Marshal.FreeBSTR(b);
            }
            foreach (nint p in arena)
            {
                NativeMemory.Free((void*)p);
            }
        }
    }

    /// <summary>A TYPEDESC for the captured type text: "PTR …", "SAFEARRAY …", "USERDEFINED name" or a VT name.</summary>
    private static TypeDesc TypeOf(string text, nint ti, Dictionary<string, nint> infos, Func<int, nint> alloc, bool fallbackMissingTypesToDispatch)
    {
        if (text.StartsWith("PTR ", StringComparison.Ordinal) || text.StartsWith("SAFEARRAY ", StringComparison.Ordinal))
        {
            bool pointer = text[0] == 'P';
            var inner = (TypeDesc*)alloc(sizeof(TypeDesc));
            *inner = TypeOf(text[(pointer ? 4 : 10)..], ti, infos, alloc, fallbackMissingTypesToDispatch);
            return new TypeDesc { Inner = (nint)inner, Vt = (ushort)(pointer ? 26 : 27) };
        }
        if (text.StartsWith("USERDEFINED ", StringComparison.Ordinal))
        {
            string name = text[12..];
            if (!infos.TryGetValue(name, out nint target))
            {
                if (!fallbackMissingTypesToDispatch)
                {
                    throw new TypeLibraryException("unknown type " + name, HResults.TYPE_E_ELEMENTNOTFOUND);
                }
                target = infos["IDispatch"];
            }
            uint href = Reference(ti, target);
            return new TypeDesc { Inner = (nint)href, Vt = 29 };
        }
        return new TypeDesc { Vt = VarTypeNamed(text) };
    }

    private static ushort VarTypeNamed(string name) => name switch
    {
        "VT_EMPTY" => 0,
        "VT_NULL" => 1,
        "VT_I2" => 2,
        "VT_I4" => 3,
        "VT_R4" => 4,
        "VT_R8" => 5,
        "VT_CY" => 6,
        "VT_DATE" => 7,
        "VT_BSTR" => 8,
        "VT_DISPATCH" => 9,
        "VT_ERROR" => 10,
        "VT_BOOL" => 11,
        "VT_VARIANT" => 12,
        "VT_UNKNOWN" => 13,
        "VT_DECIMAL" => 14,
        "VT_I1" => 16,
        "VT_UI1" => 17,
        "VT_UI2" => 18,
        "VT_UI4" => 19,
        "VT_I8" => 20,
        "VT_UI8" => 21,
        "VT_INT" => 22,
        "VT_UINT" => 23,
        "VT_VOID" => 24,
        "VT_HRESULT" => 25,
        "VT_LPSTR" => 30,
        "VT_LPWSTR" => 31,
        _ => throw new TypeLibraryException("unknown type " + name, HResults.TYPE_E_ELEMENTNOTFOUND),
    };

    private static int Call(nint unknown, int slot, Guid* guid) => ((delegate* unmanaged<nint, Guid*, int>)Vt(unknown)[slot])(unknown, guid);

    private static int CallText(nint unknown, int slot, string text)
    {
        fixed (char* t = text)
        {
            return ((delegate* unmanaged<nint, char*, int>)Vt(unknown)[slot])(unknown, t);
        }
    }

    private static void Release(nint unknown) => ((delegate* unmanaged<nint, uint>)Vt(unknown)[2])(unknown);

    [StructLayout(LayoutKind.Sequential)]
    private struct TypeDesc
    {
        public nint Inner;
        public ushort Vt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ParamDesc
    {
        public nint Extension;
        public ushort Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ElemDesc
    {
        public TypeDesc Type;
        public ParamDesc Param;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ParamDescEx
    {
        public uint Size;
        public Values.NativeVariant Default;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FuncDesc
    {
        public int MemberId;
        public nint Scodes;
        public nint Parameters;
        public int FuncKind;
        public int InvokeKind;
        public int CallConv;
        public short ParameterCount;
        public short OptionalCount;
        public short VtableOffset;
        public short ScodeCount;
        public ElemDesc Result;
        public ushort FuncFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VarDesc
    {
        public int MemberId;
        public nint Schema;
        public nint Value;
        public ElemDesc Element;
        public ushort VarFlags;
        public int VarKind;
    }
}

/// <summary>A failed step of building the type library: the step and its HRESULT, published as the GetTypeInfo failure.</summary>
internal sealed class TypeLibraryException(string step, int hresult) : Exception($"{step} failed with 0x{hresult:X8}")
{
    public new int HResult { get; } = hresult;
}