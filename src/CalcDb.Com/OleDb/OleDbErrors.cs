using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.OleDb;

/// <summary>
/// Owned immutable OLE DB error record payload (II-14 §30; R-OLEDB-1 <c>OLE-ERROR</c>; <c>T-PLAT-56/57</c>).
/// Retains all strings, parameters, and optional custom error object independently of the failing command or rowset.
/// </summary>
internal sealed class OleDbErrorRecordEntry
{
    public OleDbErrorRecordEntry(
        int hrError,
        uint minor,
        Guid clsid,
        Guid iid,
        string source,
        string description,
        string? helpFile = null,
        uint helpContext = 0,
        int dispId = 0,
        uint lookupId = 0,
        uint dynamicErrorId = 0,
        nint customError = 0,
        NativeVariant[]? parameters = null)
    {
        Basic = new OleDbErrorInfoRecord
        {
            HrError = hrError,
            Minor = minor,
            Clsid = clsid,
            Iid = iid,
            DispId = dispId,
        };
        Source = source;
        Description = description;
        HelpFile = helpFile ?? string.Empty;
        HelpContext = helpContext;
        LookupId = lookupId;
        DynamicErrorId = dynamicErrorId;
        CustomError = customError;
        Parameters = parameters;
    }

    public OleDbErrorInfoRecord Basic { get; }
    public string Source { get; }
    public string Description { get; }
    public string HelpFile { get; }
    public uint HelpContext { get; }
    public uint LookupId { get; }
    public uint DynamicErrorId { get; }
    public nint CustomError { get; }
    public NativeVariant[]? Parameters { get; }

    public unsafe OleDbErrorRecordEntry CloneOwned()
    {
        if (CustomError == 0 && (Parameters is null || Parameters.Length == 0))
        {
            return this;
        }
        NativeVariant[]? copiedParams = null;
        if (Parameters is not null && Parameters.Length > 0)
        {
            copiedParams = new NativeVariant[Parameters.Length];
            int copied = 0;
            try
            {
                for (; copied < Parameters.Length; copied++)
                {
                    copiedParams[copied] = OleDbErrorObject.DeepCopyVariant(in Parameters[copied]);
                }
            }
            catch
            {
                for (int j = 0; j < copied; j++)
                {
                    NativeVariant tmp = copiedParams[j];
                    OleDbTaskMem.ClearVariant(&tmp);
                    copiedParams[j] = default;
                }
                throw;
            }
        }
        try
        {
            var clone = new OleDbErrorRecordEntry(
                hrError: Basic.HrError,
                minor: Basic.Minor,
                clsid: Basic.Clsid,
                iid: Basic.Iid,
                source: Source,
                description: Description,
                helpFile: HelpFile,
                helpContext: HelpContext,
                dispId: Basic.DispId,
                lookupId: LookupId,
                dynamicErrorId: DynamicErrorId,
                customError: CustomError,
                parameters: copiedParams);
            if (CustomError != 0)
            {
                ((delegate* unmanaged<nint, uint>)(*(nint**)CustomError)[1])(CustomError);
            }
            return clone;
        }
        catch
        {
            if (copiedParams is not null)
            {
                for (int j = 0; j < copiedParams.Length; j++)
                {
                    NativeVariant tmp = copiedParams[j];
                    OleDbTaskMem.ClearVariant(&tmp);
                    copiedParams[j] = default;
                }
            }
            throw;
        }
    }

    public unsafe void ReleaseOwnedResources()
    {
        if (CustomError != 0)
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)CustomError)[2])(CustomError);
        }
        if (Parameters is not null)
        {
            for (int i = 0; i < Parameters.Length; i++)
            {
                NativeVariant copy = Parameters[i];
                OleDbTaskMem.ClearVariant(&copy);
                Parameters[i] = default;
            }
        }
    }
}

/// <summary>
/// Standalone COM <c>IErrorInfo</c> object returned by <c>IErrorRecords::GetErrorInfo</c> (II-14 §30; <c>OLE-ERROR</c>).
/// Owns all its string metadata independently so it survives release of the originating command, rowset, or parent error object.
/// </summary>
internal sealed unsafe class OleDbSingleErrorInfo : ComObject
{
    private static readonly nint ErrorInfoVtable = BuildErrorInfoVtable();

    private readonly Guid _iid;
    private readonly string _source;
    private readonly string _description;
    private readonly string _helpFile;
    private readonly uint _helpContext;

    private OleDbSingleErrorInfo(Guid iid, string source, string description, string helpFile, uint helpContext)
        : base(ErrorInfoVtable)
    {
        try
        {
            _iid = iid;
            _source = source;
            _description = description;
            _helpFile = helpFile;
            _helpContext = helpContext;
        }
        catch
        {
            AbortConstruction();
            throw;
        }
    }

    public static int Create(Guid iid, string source, string description, string helpFile, uint helpContext, nint* outErrorInfo)
    {
        if (outErrorInfo is null)
        {
            return HResults.E_INVALIDARG;
        }
        *outErrorInfo = 0;
        var obj = new OleDbSingleErrorInfo(iid, source, description, helpFile, helpContext);
        return obj.Publish(OleDbIids.IErrorInfo, outErrorInfo);
    }

    protected override int HeadFor(in Guid iid) => iid == OleDbIids.IErrorInfo ? 0 : -1;

    private static nint AllocBstr(string text) =>
        Bstrs.FromUnits(text.Length, text, static (dst, src) => src.AsSpan().CopyTo(dst));

    private static nint BuildErrorInfoVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(8, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, Guid*, int>)&GetGuidEntry;
        table[4] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetSourceEntry;
        table[5] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetDescriptionEntry;
        table[6] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetHelpFileEntry;
        table[7] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetHelpContextEntry;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int GetGuidEntry(nint self, Guid* pGuid)
    {
        if (pGuid is null) return HResults.E_POINTER;
        try { *pGuid = Recover<OleDbSingleErrorInfo>(self)._iid; return HResults.S_OK; }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetSourceEntry(nint self, nint* pBstrSource)
    {
        if (pBstrSource is null) return HResults.E_POINTER;
        try { *pBstrSource = AllocBstr(Recover<OleDbSingleErrorInfo>(self)._source); return HResults.S_OK; }
        catch (Exception) { *pBstrSource = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetDescriptionEntry(nint self, nint* pBstrDescription)
    {
        if (pBstrDescription is null) return HResults.E_POINTER;
        try { *pBstrDescription = AllocBstr(Recover<OleDbSingleErrorInfo>(self)._description); return HResults.S_OK; }
        catch (Exception) { *pBstrDescription = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetHelpFileEntry(nint self, nint* pBstrHelpFile)
    {
        if (pBstrHelpFile is null) return HResults.E_POINTER;
        try
        {
            string help = Recover<OleDbSingleErrorInfo>(self)._helpFile;
            *pBstrHelpFile = string.IsNullOrEmpty(help) ? 0 : AllocBstr(help);
            return HResults.S_OK;
        }
        catch (Exception) { *pBstrHelpFile = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetHelpContextEntry(nint self, uint* pdwHelpContext)
    {
        if (pdwHelpContext is null) return HResults.E_POINTER;
        try { *pdwHelpContext = Recover<OleDbSingleErrorInfo>(self)._helpContext; return HResults.S_OK; }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }
}

/// <summary>
/// Full OLE DB extended error object implementing both Automation <c>IErrorInfo</c> and OLE DB <c>IErrorRecords</c>
/// (II-14 §30; R-OLEDB-1 <c>OLE-ERROR</c>; <c>T-PLAT-56/57</c>).
/// Retains all ordered error records independently so they survive after the failing command, rowset, or session
/// is released, with zero direct <c>oleaut32.dll</c> P/Invokes.
/// </summary>
internal sealed unsafe class OleDbErrorObject : ComObject
{
    private static readonly nint ErrorInfoVtable = BuildErrorInfoVtable();
    private static readonly nint ErrorRecordsVtable = BuildErrorRecordsVtable();

    private readonly List<OleDbErrorRecordEntry> _records = [];

    private OleDbErrorObject(ReadOnlySpan<OleDbErrorRecordEntry> initialRecords)
        : base(trackModuleLifetime: false, ErrorInfoVtable, ErrorRecordsVtable)
    {
        try
        {
            for (int i = 0; i < initialRecords.Length; i++)
            {
                _records.Add(initialRecords[i]);
            }
        }
        catch
        {
            AbortConstruction();
            throw;
        }
    }

    public static OleDbErrorObject CreateInstance(ReadOnlySpan<OleDbErrorRecordEntry> records) =>
        new(records);

    protected override int HeadFor(in Guid iid)
    {
        if (iid == OleDbIids.IErrorInfo) return 0;
        if (iid == OleDbIids.IErrorRecords) return 1;
        return -1;
    }

    internal bool IsReleased { get; private set; }

    protected override void OnFinalRelease()
    {
        IsReleased = true;
        for (int i = 0; i < _records.Count; i++)
        {
            _records[i].ReleaseOwnedResources();
        }
        _records.Clear();
    }

    private OleDbErrorRecordEntry? TopRecord => _records.Count > 0 ? _records[0] : null;

    private static nint AllocBstr(string text) =>
        Bstrs.FromUnits(text.Length, text, static (dst, src) => src.AsSpan().CopyTo(dst));

    internal static NativeVariant DeepCopyVariant(in NativeVariant source)
    {
        VarType vt = (VarType)source.Vt;
        if (vt == VarType.Bstr && source.Pointer != 0)
        {
            string s = new(Bstrs.Chars(source.Pointer));
            return OleDbVariantHelper.FromBstr(s);
        }
        if (vt is VarType.Unknown or VarType.Dispatch && source.Pointer != 0)
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)source.Pointer)[1])(source.Pointer);
            return source;
        }
        if ((vt & VarType.Array) != 0 && source.Pointer != 0)
        {
            if (vt == (VarType.Array | VarType.UI1))
            {
                (int Lower, int Count)[] shape = SafeArrays.Shape(source.Pointer);
                if (shape.Length == 1)
                {
                    int len = shape[0].Count;
                    nint copy = SafeArrays.Create(VarType.UI1, (shape[0].Lower, len));
                    if (len > 0)
                    {
                        new ReadOnlySpan<byte>(SafeArrays.ElementPointer(source.Pointer, shape[0].Lower), len)
                            .CopyTo(new Span<byte>(SafeArrays.ElementPointer(copy, shape[0].Lower), len));
                    }
                    NativeVariant dst = default;
                    dst.Vt = source.Vt;
                    dst.Pointer = copy;
                    return dst;
                }
            }
            return default;
        }
        return source;
    }

    // --- IErrorRecords ---

    private int AddErrorRecordCore(
        OleDbErrorInfoRecord* pErrorInfo,
        uint dwLookupId,
        OleDbDispParams* pDispParams,
        nint punkCustomError,
        uint dwDynamicErrorId)
    {
        if (pErrorInfo is null)
        {
            return HResults.E_INVALIDARG;
        }

        NativeVariant[]? copiedParams = null;
        if (pDispParams is not null && pDispParams->ArgCount > 0)
        {
            if (pDispParams->Args is null)
            {
                return HResults.E_INVALIDARG;
            }
            copiedParams = new NativeVariant[pDispParams->ArgCount];
            uint copied = 0;
            try
            {
                for (; copied < pDispParams->ArgCount; copied++)
                {
                    copiedParams[copied] = DeepCopyVariant(in pDispParams->Args[copied]);
                }
            }
            catch
            {
                for (uint j = 0; j < copied; j++)
                {
                    NativeVariant tmp = copiedParams[j];
                    OleDbTaskMem.ClearVariant(&tmp);
                    copiedParams[j] = default;
                }
                throw;
            }
        }

        if (punkCustomError != 0)
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)punkCustomError)[1])(punkCustomError);
        }

        string desc = $"OLE DB error 0x{pErrorInfo->HrError:X8} (minor {pErrorInfo->Minor}).";
        var entry = new OleDbErrorRecordEntry(
            hrError: pErrorInfo->HrError,
            minor: pErrorInfo->Minor,
            clsid: pErrorInfo->Clsid,
            iid: pErrorInfo->Iid,
            source: OleDbDataSourceObject.OwnProgId,
            description: desc,
            dispId: pErrorInfo->DispId,
            lookupId: dwLookupId,
            dynamicErrorId: dwDynamicErrorId,
            customError: punkCustomError,
            parameters: copiedParams);

        // OLE DB IErrorRecords::AddErrorRecord inserts the newest record at ordinal 0 (stack order).
        _records.Insert(0, entry);
        return HResults.S_OK;
    }

    private int GetBasicErrorInfoCore(uint ulRecordNum, OleDbErrorInfoRecord* pErrorInfo)
    {
        if (pErrorInfo is null)
        {
            return HResults.E_INVALIDARG;
        }
        if (ulRecordNum >= (uint)_records.Count)
        {
            return OleDbHResults.DB_E_BADRECORDNUM;
        }
        *pErrorInfo = _records[(int)ulRecordNum].Basic;
        return HResults.S_OK;
    }

    private int GetCustomErrorObjectCore(uint ulRecordNum, Guid* riid, nint* ppObject)
    {
        if (riid is null || ppObject is null)
        {
            if (ppObject is not null) *ppObject = 0;
            return HResults.E_INVALIDARG;
        }
        *ppObject = 0;
        if (ulRecordNum >= (uint)_records.Count)
        {
            return OleDbHResults.DB_E_BADRECORDNUM;
        }
        nint custom = _records[(int)ulRecordNum].CustomError;
        if (custom == 0)
        {
            return HResults.S_OK;
        }
        Guid wanted = *riid;
        return ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)custom)[0])(custom, &wanted, ppObject);
    }

    private int GetErrorInfoCore(uint ulRecordNum, uint lcid, nint* ppErrorInfo)
    {
        _ = lcid;
        if (ppErrorInfo is null)
        {
            return HResults.E_INVALIDARG;
        }
        *ppErrorInfo = 0;
        if (ulRecordNum >= (uint)_records.Count)
        {
            return OleDbHResults.DB_E_BADRECORDNUM;
        }
        OleDbErrorRecordEntry rec = _records[(int)ulRecordNum];
        return OleDbSingleErrorInfo.Create(rec.Basic.Iid, rec.Source, rec.Description, rec.HelpFile, rec.HelpContext, ppErrorInfo);
    }

    private int GetErrorParametersCore(uint ulRecordNum, OleDbDispParams* pDispParams)
    {
        if (pDispParams is null)
        {
            return HResults.E_INVALIDARG;
        }
        *pDispParams = default;
        if (ulRecordNum >= (uint)_records.Count)
        {
            return OleDbHResults.DB_E_BADRECORDNUM;
        }
        NativeVariant[]? src = _records[(int)ulRecordNum].Parameters;
        if (src is null || src.Length == 0)
        {
            return HResults.S_OK;
        }
        NativeVariant* outArgs = OleDbTaskMem.AllocZeroed<NativeVariant>((nuint)src.Length);
        if (outArgs is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }
        int copied = 0;
        try
        {
            for (; copied < src.Length; copied++)
            {
                outArgs[copied] = DeepCopyVariant(in src[copied]);
            }
        }
        catch
        {
            for (int j = 0; j < copied; j++)
            {
                OleDbTaskMem.ClearVariant(&outArgs[j]);
            }
            OleDbTaskMem.CoTaskMemFree(outArgs);
            throw;
        }
        pDispParams->Args = outArgs;
        pDispParams->ArgCount = (uint)src.Length;
        return HResults.S_OK;
    }

    private int GetRecordCountCore(uint* pcRecords)
    {
        if (pcRecords is null)
        {
            return HResults.E_INVALIDARG;
        }
        *pcRecords = (uint)_records.Count;
        return HResults.S_OK;
    }

    // --- Hand-laid-out x64 COM vtables ---

    private static nint BuildErrorInfoVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(8, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, Guid*, int>)&GetGuidEntry;
        table[4] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetSourceEntry;
        table[5] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetDescriptionEntry;
        table[6] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetHelpFileEntry;
        table[7] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetHelpContextEntry;
        return (nint)table;
    }

    private static nint BuildErrorRecordsVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(9, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, OleDbErrorInfoRecord*, uint, OleDbDispParams*, nint, uint, int>)&AddErrorRecordEntry;
        table[4] = (nint)(delegate* unmanaged<nint, uint, OleDbErrorInfoRecord*, int>)&GetBasicErrorInfoEntry;
        table[5] = (nint)(delegate* unmanaged<nint, uint, Guid*, nint*, int>)&GetCustomErrorObjectEntry;
        table[6] = (nint)(delegate* unmanaged<nint, uint, uint, nint*, int>)&GetErrorInfoEntry;
        table[7] = (nint)(delegate* unmanaged<nint, uint, OleDbDispParams*, int>)&GetErrorParametersEntry;
        table[8] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetRecordCountEntry;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int GetGuidEntry(nint self, Guid* pGuid)
    {
        if (pGuid is null) return HResults.E_POINTER;
        try { *pGuid = Recover<OleDbErrorObject>(self).TopRecord?.Basic.Iid ?? Guid.Empty; return HResults.S_OK; }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetSourceEntry(nint self, nint* pBstrSource)
    {
        if (pBstrSource is null) return HResults.E_POINTER;
        try { *pBstrSource = AllocBstr(Recover<OleDbErrorObject>(self).TopRecord?.Source ?? OleDbDataSourceObject.OwnProgId); return HResults.S_OK; }
        catch (Exception) { *pBstrSource = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetDescriptionEntry(nint self, nint* pBstrDescription)
    {
        if (pBstrDescription is null) return HResults.E_POINTER;
        try { *pBstrDescription = AllocBstr(Recover<OleDbErrorObject>(self).TopRecord?.Description ?? string.Empty); return HResults.S_OK; }
        catch (Exception) { *pBstrDescription = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetHelpFileEntry(nint self, nint* pBstrHelpFile)
    {
        if (pBstrHelpFile is null) return HResults.E_POINTER;
        try
        {
            string help = Recover<OleDbErrorObject>(self).TopRecord?.HelpFile ?? string.Empty;
            *pBstrHelpFile = string.IsNullOrEmpty(help) ? 0 : AllocBstr(help);
            return HResults.S_OK;
        }
        catch (Exception) { *pBstrHelpFile = 0; return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetHelpContextEntry(nint self, uint* pdwHelpContext)
    {
        if (pdwHelpContext is null) return HResults.E_POINTER;
        try { *pdwHelpContext = Recover<OleDbErrorObject>(self).TopRecord?.HelpContext ?? 0; return HResults.S_OK; }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int AddErrorRecordEntry(nint self, OleDbErrorInfoRecord* pErrorInfo, uint dwLookupId, OleDbDispParams* pDispParams, nint punkCustomError, uint dwDynamicErrorId)
    {
        try { return Recover<OleDbErrorObject>(self).AddErrorRecordCore(pErrorInfo, dwLookupId, pDispParams, punkCustomError, dwDynamicErrorId); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetBasicErrorInfoEntry(nint self, uint ulRecordNum, OleDbErrorInfoRecord* pErrorInfo)
    {
        try { return Recover<OleDbErrorObject>(self).GetBasicErrorInfoCore(ulRecordNum, pErrorInfo); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetCustomErrorObjectEntry(nint self, uint ulRecordNum, Guid* riid, nint* ppObject)
    {
        try { return Recover<OleDbErrorObject>(self).GetCustomErrorObjectCore(ulRecordNum, riid, ppObject); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetErrorInfoEntry(nint self, uint ulRecordNum, uint lcid, nint* ppErrorInfo)
    {
        try { return Recover<OleDbErrorObject>(self).GetErrorInfoCore(ulRecordNum, lcid, ppErrorInfo); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetErrorParametersEntry(nint self, uint ulRecordNum, OleDbDispParams* pDispParams)
    {
        try { return Recover<OleDbErrorObject>(self).GetErrorParametersCore(ulRecordNum, pDispParams); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }

    [UnmanagedCallersOnly]
    private static int GetRecordCountEntry(nint self, uint* pcRecords)
    {
        try { return Recover<OleDbErrorObject>(self).GetRecordCountCore(pcRecords); }
        catch (Exception) { return HResults.E_UNEXPECTED; }
    }
}

/// <summary>
/// Thread-slot publication helper for OLE DB extended errors (<see cref="OleDbErrorObject"/>) and shared
/// <c>ISupportErrorInfo</c> vtable builder (II-14 §30; <c>OLE-ERROR</c>).
/// Retains immutable managed <see cref="OleDbErrorRecordEntry"/> payloads in a provider thread-local slot (zero
/// native COM refcount leaks on thread exit and zero direct <c>oleaut32.dll</c> P/Invokes) and materializes a
/// genuine COM <c>IErrorInfo</c> + <c>IErrorRecords</c> object on retrieval with transfer-and-clear semantics.
/// </summary>
internal static unsafe class OleDbErrorPublisher
{
    [ThreadStatic]
    private static OleDbErrorRecordEntry[]? t_pendingRecords;

    [ThreadStatic]
    private static OleDbErrorObject? t_osPublished;

    private static void ReleasePendingRecords()
    {
        OleDbErrorRecordEntry[]? prev = t_pendingRecords;
        t_pendingRecords = null;
        if (prev is not null)
        {
            for (int i = 0; i < prev.Length; i++)
            {
                prev[i].ReleaseOwnedResources();
            }
        }
    }

    public static void Clear()
    {
        t_osPublished = null;
        ReleasePendingRecords();
        _ = ErrorPublication.SetRawErrorInfo(0);
    }

    /// <summary>
    /// Retrieves and clears the current thread's full OLE DB error object (<c>IErrorInfo</c> + <c>IErrorRecords</c>),
    /// matching COM <c>GetErrorInfo(0, ppErrorInfo)</c> ownership transfer semantics (<c>S_OK</c> with AddRef'd pointer,
    /// or <c>S_FALSE</c> with 0 if no error is pending or an external consumer already consumed the OS slot via
    /// <c>oleaut32!GetErrorInfo(0)</c>).
    /// </summary>
    public static int GetThreadErrorInfo(out nint errorInfo)
    {
        errorInfo = 0;
        OleDbErrorObject? osPublished = t_osPublished;
        t_osPublished = null;
        bool wasLiveBeforeClear = osPublished is not null && !osPublished.IsReleased;
        _ = ErrorPublication.SetRawErrorInfo(0);
        // When an OS error object was published to OLEAUT32's TLS slot, SetErrorInfo(0, 0) drops its sole
        // TLS reference (IsReleased: false -> true) iff no external caller already transferred it via GetErrorInfo(0).
        // If already transferred (still live under caller's ref or already released), discard the shadow copy and return S_FALSE.
        if (osPublished is not null && !(wasLiveBeforeClear && osPublished.IsReleased))
        {
            ReleasePendingRecords();
            return OleDbHResults.S_FALSE;
        }
        OleDbErrorRecordEntry[]? pending = t_pendingRecords;
        t_pendingRecords = null;
        if (pending is null || pending.Length == 0)
        {
            return OleDbHResults.S_FALSE;
        }
        OleDbErrorObject err = OleDbErrorObject.CreateInstance(pending);
        nint errInfoHead = 0;
        int hr = err.Publish(OleDbIids.IErrorInfo, &errInfoHead);
        if (hr != HResults.S_OK || errInfoHead == 0)
        {
            return hr < 0 ? hr : OleDbHResults.S_FALSE;
        }
        errorInfo = errInfoHead;
        return HResults.S_OK;
    }

    public static void Publish(ReadOnlySpan<OleDbErrorRecordEntry> records)
    {
        if (records.IsEmpty)
        {
            return;
        }
        try
        {
            // Clear any prior OS TLS slot first so an exception below never leaves a stale prior error published.
            t_osPublished = null;
            _ = ErrorPublication.SetRawErrorInfo(0);

            OleDbErrorRecordEntry[] copy = records.ToArray();
            ReleasePendingRecords();
            t_pendingRecords = copy;

            // Publish an independent OleDbErrorObject (IErrorInfo + IErrorRecords, trackModuleLifetime=false) to the
            // thread's COM error slot via CalcDb.Com.Core ErrorPublication.SetRawErrorInfo -> CalcDb.Values.OleAut.SetErrorInfo
            // (II-14 §30; OLE-ERROR; zero direct oleaut32.dll P/Invokes in CalcDb.Com).
            var osEntries = new OleDbErrorRecordEntry[copy.Length];
            int cloned = 0;
            bool ownershipTransferredToOsObject = false;
            try
            {
                for (; cloned < copy.Length; cloned++)
                {
                    osEntries[cloned] = copy[cloned].CloneOwned();
                }
                OleDbErrorObject osError = OleDbErrorObject.CreateInstance(osEntries);
                ownershipTransferredToOsObject = true;
                nint errInfoHead = 0;
                int hr = osError.Publish(OleDbIids.IErrorInfo, &errInfoHead);
                if (hr == HResults.S_OK && errInfoHead != 0)
                {
                    int setHr = ErrorPublication.SetRawErrorInfo(errInfoHead);
                    ((delegate* unmanaged<nint, uint>)(*(nint**)errInfoHead)[2])(errInfoHead);
                    if (setHr == HResults.S_OK)
                    {
                        t_osPublished = osError;
                    }
                }
            }
            catch
            {
                if (!ownershipTransferredToOsObject)
                {
                    for (int j = 0; j < cloned; j++)
                    {
                        osEntries[j].ReleaseOwnedResources();
                    }
                }
                throw;
            }
        }
        catch (Exception)
        {
            // T-PLAT-56: diagnostic publication failure never corrupts or replays an already-settled effect.
        }
    }

    public static void PublishSingle(
        int hrError,
        in Guid iid,
        string description,
        uint minor = 0,
        Guid? clsid = null,
        string? source = null)
    {
        var entry = new OleDbErrorRecordEntry(
            hrError: hrError,
            minor: minor,
            clsid: clsid ?? OleDbDataSourceObject.OwnClsid,
            iid: iid,
            source: source ?? OleDbDataSourceObject.OwnProgId,
            description: description);
        Publish([entry]);
    }

    public static nint BuildSupportErrorInfoVtable(delegate* unmanaged<nint, Guid*, int> interfaceSupportsErrorInfo)
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)interfaceSupportsErrorInfo;
        return (nint)table;
    }
}
