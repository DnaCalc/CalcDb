using System.Runtime.InteropServices;
using CalcDb.Values;

namespace CalcDb.Com.Com;

/// <summary>Which kind of failure an operation produced; the two adapters publish them through their own channels.</summary>
public enum FailureKind
{
    /// <summary>An ACE-equivalent DAO error: its number, source and text as the oracle gives them.</summary>
    Dao,

    /// <summary>An ACE-equivalent ADO error: its HRESULT, ADODB source, text and ADO help context as the oracle gives them.</summary>
    Ado,

    /// <summary>A declared member CalcDb has not implemented yet: a named gap, counted as a failure, never a native match.</summary>
    NotImplemented,

    /// <summary>
    /// A route outside CalcDb's scope, refused by name (NotModelled.AdoProvider: II-12 §15, II-16 W-09). Counted apart
    /// from native-matching errors and from not-implemented gaps; it never matches ACE and has no ACE HRESULT.
    /// </summary>
    NotModelled,

    /// <summary>A CalcDb defect caught at the boundary (an exception that must not cross a native entry, II-13 §3).</summary>
    Defect,
}

/// <summary>
/// An operation's failure, independent of the caller's representation (II-12 owned error). <see cref="PublishesErrorInfo"/>
/// is the dispatch lane's IErrorInfo policy as R-ERR-1 ERR-EXCEP qualified it on ACE: only Field.Value failures and
/// argument-count failures of Database and Recordset members publish one (GUID zero); every other DAO failure carries
/// EXCEPINFO alone.
/// </summary>
public sealed record Failure(FailureKind Kind, int Scode, string Source, string Description, string? HelpFile = null, int HelpContext = 0)
{
    public bool PublishesErrorInfo { get; init; }

    /// <summary>
    /// An error DAO's Errors lists before this one, which EXCEPINFO carries (r-dao-1-err-1/coll-tabledefs-index-variants:
    /// TableDefs.Item(Database) is 3421 with Errors 3001 then 3421); null for a single error.
    /// </summary>
    public Failure? Preceding { get; init; }

    /// <summary>The GUID of the IErrorInfo the dispatch lane publishes: zero for DAO, the interface's IID for ADO.</summary>
    public Guid ErrorInfoIid { get; init; }

    /// <summary>
    /// When true, <see cref="ErrorPublication.ToExcepInfo"/> leaves <c>bstrSource</c> and <c>bstrDescription</c> as null
    /// pointers (<c>0</c>) instead of allocating empty BSTRs (evidence/r-q49-dt2-draftprops/dt2-update-invalid-accdb
    /// calls 196/216/236/256/276 and dt2-dao-createfield-addnew-accdb call 146).
    /// </summary>
    public bool NullExcepStrings { get; init; }

    /// <summary>When true, <see cref="ErrorPublication.ToExcepInfo"/> leaves <c>bstrSource</c> as null (<c>0</c>) while keeping <c>bstrDescription</c> (e.g. ADOX.Catalog.Create 0x80040E73).</summary>
    public bool NullExcepSource { get; init; }

    /// <summary>
    /// When non-zero and <see cref="PublishesErrorInfo"/> is true (without <see cref="NullExcepStrings"/>),
    /// <see cref="ErrorPublication.ToErrorInfo"/> publishes a custom <c>IErrorInfo</c> whose <c>GetGUID</c> and
    /// <c>GetDescription</c> return <c>S_OK</c> while <c>GetSource</c>, <c>GetHelpFile</c>, and <c>GetHelpContext</c>
    /// return this HRESULT (e.g. <c>0x80040E41</c> <c>DB_E_NOLOCALE</c> on <c>ADODB.Record.Open</c> <c>0x80040E19</c>,
    /// <c>evidence/r-ado-stream-record-adox/ado-record-and-mspersist-edges-accdb</c> <c>0aa3112f59.a1</c> seq 20).
    /// </summary>
    public int ErrorInfoMissingGetterHResult { get; init; }

    /// <summary>The DAO error number (Error.Number): the scode's low word.</summary>
    public int Number => Scode & 0xFFFF;

    /// <summary>
    /// A DAO error as ACE publishes it: scode 0x800A0000 | number, help file jeterr40.chm, context 5000000 + number; a
    /// VBA runtime error of an expression (a number below 3000: 5, 6, 11) has no help file and context -1, from
    /// DAO.Database, DAO.Field and DAO.Recordset alike (r-q3-sql/constant-phase, r-par-1/err-snapshot-last-bad-row).
    /// </summary>
    public static Failure Dao(int number, string source, string description) => number < 3000
        ? new(FailureKind.Dao, unchecked((int)0x800A0000) | number, source, description, null, -1)
        : new(FailureKind.Dao, unchecked((int)0x800A0000) | number, source, description, "jeterr40.chm", 5000000 + number);

    public static Failure NotImplemented(string member) =>
        new(FailureKind.NotImplemented, HResults.E_NOTIMPL, "CalcDb", $"CalcDb has not implemented {member} yet.");

    /// <summary>A named refusal of a route outside scope: <paramref name="name"/> is its disposition key, such as NotModelled.AdoProvider.</summary>
    public static Failure NotModelled(string name, string detail) =>
        new(FailureKind.NotModelled, HResults.E_NOTIMPL, "CalcDb", $"{name}: {detail}");

    public static Failure Defect(Exception e) =>
        new(FailureKind.Defect, HResults.E_UNEXPECTED, "CalcDb defect", e.GetType().Name + ": " + e.Message);
}

/// <summary>EXCEPINFO, Windows x64 layout (64 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct ExcepInfo
{
    public ushort Code;
    public ushort Reserved;
    public nint Source;
    public nint Description;
    public nint HelpFile;
    public uint HelpContext;
    public nint ReservedPointer;
    public nint DeferredFillIn;
    public int Scode;
}

/// <summary>
/// The channels a failure is published through (II-13 §13). Dispatch fills EXCEPINFO, returns DISP_E_EXCEPTION and
/// sets an IErrorInfo only under the failure's <see cref="Failure.PublishesErrorInfo"/> policy. The vtable channel returns
/// the scode and sets IErrorInfo; what ACE does there is not yet observed (a native vtable caller is open in ACT-ABI).
/// </summary>
public static unsafe partial class ErrorPublication
{
    private const int EFail = unchecked((int)0x80004005);
    private const int EOutOfMemory = unchecked((int)0x8007000E);

    public static int ToExcepInfo(Failure failure, ExcepInfo* info)
    {
        if (failure.PublishesErrorInfo)
        {
            ToErrorInfo(failure, failure.ErrorInfoIid);
        }
        if (info is not null)
        {
            *info = default;
            info->Source = failure.NullExcepStrings || failure.NullExcepSource ? 0 : Bstr(failure.Source);
            info->Description = failure.NullExcepStrings ? 0 : Bstr(failure.Description);
            info->HelpFile = failure.HelpFile is null ? 0 : Bstr(failure.HelpFile);
            info->HelpContext = (uint)failure.HelpContext;
            info->Scode = failure.Scode;
        }
        return HResults.DISP_E_EXCEPTION;
    }

    public static int ToErrorInfo(Failure failure, in Guid iid)
    {
        if (failure.NullExcepStrings)
        {
            // r-ado-1b/persist-overwrite-flags #31, r-fix-wire-ado/persist-save-two-parameter #39/#47/#55:
            // STG_E_FILEALREADYEXISTS publishes an IErrorInfo whose GetGUID returns S_OK (Guid.Empty) and whose
            // GetSource, GetDescription, GetHelpFile, and GetHelpContext return E_FAIL (0x80004005).
            nint custom = NullStringsErrorInfo.Create(iid, description: null, EFail);
            _ = OleAut.SetErrorInfo(0, custom);
            OleAutRelease(custom);
            return failure.Scode;
        }
        if (failure.ErrorInfoMissingGetterHResult != 0)
        {
            // evidence/r-ado-stream-record-adox/ado-record-and-mspersist-edges-accdb (0aa3112f59.a1 seq 20):
            // ADODB.Record.Open(missing path) 0x80040E19 publishes an IErrorInfo whose GetGUID and GetDescription
            // return S_OK while GetSource, GetHelpFile, and GetHelpContext return 0x80040E41 (DB_E_NOLOCALE).
            nint custom = NullStringsErrorInfo.Create(iid, failure.Description, failure.ErrorInfoMissingGetterHResult);
            _ = OleAut.SetErrorInfo(0, custom);
            OleAutRelease(custom);
            return failure.Scode;
        }
        if (OleAut.CreateErrorInfo(out nint create) >= 0 && create != 0)
        {
            nint** vt = (nint**)create;
            Guid g = iid;
            ((delegate* unmanaged<nint, Guid*, int>)(*vt)[3])(create, &g);
            fixed (char* s = failure.Source)
            {
                ((delegate* unmanaged<nint, char*, int>)(*vt)[4])(create, s);
            }
            fixed (char* d = failure.Description)
            {
                ((delegate* unmanaged<nint, char*, int>)(*vt)[5])(create, d);
            }
            if (failure.HelpFile is { } file)
            {
                fixed (char* h = file)
                {
                    ((delegate* unmanaged<nint, char*, int>)(*vt)[6])(create, h);
                }
            }
            ((delegate* unmanaged<nint, uint, int>)(*vt)[7])(create, (uint)failure.HelpContext);
            Guid errorInfo = ComIids.IErrorInfo;
            nint info = 0;
            if (((delegate* unmanaged<nint, Guid*, nint*, int>)(*vt)[0])(create, &errorInfo, &info) >= 0 && info != 0)
            {
                // A failed SetErrorInfo leaves no IErrorInfo; the failure's own HRESULT is still returned below.
                _ = OleAut.SetErrorInfo(0, info);
                OleAutRelease(info);
            }
            OleAutRelease(create);
        }
        return failure.Scode;
    }

    /// <summary>
    /// Publishes (or clears when <paramref name="errorInfo"/> is 0) a raw COM <c>IErrorInfo</c> pointer
    /// into the calling thread's Automation error slot via <see cref="OleAut.SetErrorInfo"/>
    /// (II-14 §30; <c>OLE-ERROR</c>; zero direct <c>oleaut32.dll</c> P/Invokes outside <c>CalcDb.Values</c>).
    /// </summary>
    public static int SetRawErrorInfo(nint errorInfo) => OleAut.SetErrorInfo(0, errorInfo);

    private static nint Bstr(string text) => OwnedVariant.FromText(text).TransferBstr();

    private static void OleAutRelease(nint unknown) => ((delegate* unmanaged<nint, uint>)(*(nint**)unknown)[2])(unknown);

    /// <summary>
    /// Minimal native COM <c>IErrorInfo</c> for failures with <see cref="Failure.NullExcepStrings"/> (all string/context
    /// getters return <c>E_FAIL</c> <c>0x80004005</c>; r-ado-1b/persist-overwrite-flags #31,
    /// r-fix-wire-ado/persist-save-two-parameter #39/#47/#55) or <see cref="Failure.ErrorInfoMissingGetterHResult"/>
    /// (<c>GetGUID</c> and <c>GetDescription</c> return <c>S_OK</c> while <c>GetSource</c>, <c>GetHelpFile</c>, and
    /// <c>GetHelpContext</c> return the configured HRESULT such as <c>0x80040E41</c> <c>DB_E_NOLOCALE</c>;
    /// <c>evidence/r-ado-stream-record-adox/ado-record-and-mspersist-edges-accdb</c> <c>0aa3112f59.a1</c> seq 20).
    /// Allocated as an unmanaged COM block rather than a <see cref="ComObject"/> so thread-local OLEAUT32
    /// <c>SetErrorInfo</c> ownership does not keep <see cref="ModuleLifetime.Objects"/> incremented.
    /// </summary>
    private static class NullStringsErrorInfo
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Block
        {
            public nint Vtable;
            public int RefCount;
            public Guid Guid;
            public nint DescriptionBstr;
            public int MissingGetterHResult;
        }

        private static readonly nint Vtable = BuildVtable();

        public static nint Create(in Guid guid, string? description, int missingGetterHResult)
        {
            nint descriptionBstr = description is not null ? Bstr(description) : 0;
            Block* block = (Block*)NativeMemory.AllocZeroed((nuint)sizeof(Block));
            block->Vtable = Vtable;
            block->RefCount = 1;
            block->Guid = guid;
            block->DescriptionBstr = descriptionBstr;
            block->MissingGetterHResult = missingGetterHResult;
            return (nint)block;
        }

        private static nint BuildVtable()
        {
            nint* table = (nint*)NativeMemory.AllocZeroed(8, (nuint)sizeof(nint));
            table[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterfaceEntry;
            table[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRefEntry;
            table[2] = (nint)(delegate* unmanaged<nint, uint>)&ReleaseEntry;
            table[3] = (nint)(delegate* unmanaged<nint, Guid*, int>)&GetGuidEntry;
            table[4] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetBstrFailEntry;
            table[5] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetDescriptionEntry;
            table[6] = (nint)(delegate* unmanaged<nint, nint*, int>)&GetBstrFailEntry;
            table[7] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetHelpContextFailEntry;
            return (nint)table;
        }

        [UnmanagedCallersOnly]
        private static int QueryInterfaceEntry(nint self, Guid* iid, nint* result)
        {
            if (result is null)
            {
                return HResults.E_POINTER;
            }
            if (iid is not null && (*iid == ComIids.IUnknown || *iid == ComIids.IErrorInfo))
            {
                _ = Interlocked.Increment(ref ((Block*)self)->RefCount);
                *result = self;
                return HResults.S_OK;
            }
            *result = 0;
            return HResults.E_NOINTERFACE;
        }

        [UnmanagedCallersOnly]
        private static uint AddRefEntry(nint self) =>
            (uint)Interlocked.Increment(ref ((Block*)self)->RefCount);

        [UnmanagedCallersOnly]
        private static uint ReleaseEntry(nint self)
        {
            Block* block = (Block*)self;
            int left = Interlocked.Decrement(ref block->RefCount);
            if (left == 0)
            {
                if (block->DescriptionBstr != 0)
                {
                    Bstrs.Free(block->DescriptionBstr);
                }
                NativeMemory.Free(block);
            }
            return (uint)left;
        }

        [UnmanagedCallersOnly]
        private static int GetGuidEntry(nint self, Guid* pGuid)
        {
            if (pGuid is null)
            {
                return HResults.E_POINTER;
            }
            *pGuid = ((Block*)self)->Guid;
            return HResults.S_OK;
        }

        [UnmanagedCallersOnly]
        private static int GetDescriptionEntry(nint self, nint* pBstr)
        {
            if (pBstr is null)
            {
                return HResults.E_POINTER;
            }
            Block* block = (Block*)self;
            if (block->DescriptionBstr == 0)
            {
                *pBstr = 0;
                return block->MissingGetterHResult;
            }
            try
            {
                *pBstr = Bstrs.FromBytes(Bstrs.Bytes(block->DescriptionBstr));
                return HResults.S_OK;
            }
            catch
            {
                *pBstr = 0;
                return EOutOfMemory;
            }
        }

        [UnmanagedCallersOnly]
        private static int GetBstrFailEntry(nint self, nint* pBstr)
        {
            if (pBstr is not null)
            {
                *pBstr = 0;
            }
            return ((Block*)self)->MissingGetterHResult;
        }

        [UnmanagedCallersOnly]
        private static int GetHelpContextFailEntry(nint self, uint* pdwHelpContext)
        {
            if (pdwHelpContext is not null)
            {
                *pdwHelpContext = 0;
            }
            return ((Block*)self)->MissingGetterHResult;
        }
    }
}