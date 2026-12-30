using System.Runtime.InteropServices;
using CalcDb.Com.Declarations;
using CalcDb.Foundation;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Values;

namespace CalcDb.Com.Com;

/// <summary>
/// An operation's result: an owned value, an inline VARIANT, nothing, or a failure. Both adapters reach the same
/// operation (II-13 §3). An inline VARIANT is written to the caller's slot without an object: a scalar that owns no
/// resource (a number, a date, a Boolean, Null; task 6p9q), or a BSTR the result owns (task n7mw), which the adapter
/// moves into the slot or frees when the caller takes no result. Other values that own a resource (arrays, objects)
/// are an OwnedVariant.
/// </summary>
public readonly record struct CallResult(OwnedVariant? Value, Failure? Failure)
{
    public NativeVariant Scalar { get; private init; }

    public bool HasScalar { get; private init; }

    /// <summary>The inline VARIANT owns its BSTR or interface reference: whoever does not move it to the caller frees it.</summary>
    public bool OwnsScalar { get; private init; }

    public static CallResult Of(OwnedVariant value) => new(value, null);

    /// <summary>An inline VT_BSTR result that takes ownership of <paramref name="bstr"/>.</summary>
    public static CallResult OfOwnedBstr(nint bstr)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.Bstr;
        v.Pointer = bstr;
        return new CallResult(null, null) { Scalar = v, HasScalar = true, OwnsScalar = true };
    }

    /// <summary>An inline VT_DISPATCH result that takes ownership of one reference to <paramref name="dispatch"/> (task hdw6).</summary>
    public static CallResult OfOwnedObject(nint dispatch)
    {
        NativeVariant v = default;
        v.Vt = (ushort)VarType.Dispatch;
        v.Pointer = dispatch;
        return new CallResult(null, null) { Scalar = v, HasScalar = true, OwnsScalar = true };
    }

    /// <summary>Frees an owned inline result or <see cref="OwnedVariant"/> that was not moved to a caller.</summary>
    public unsafe void ReleaseUntaken()
    {
        Value?.Dispose();
        if (!OwnsScalar)
        {
            return;
        }
        nint p = Scalar.Pointer;
        if ((VarType)Scalar.Vt == VarType.Bstr)
        {
            Bstrs.Free(p);
        }
        else if (p != 0)
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)p)[2])(p);
        }
    }

    /// <summary>A scalar result; <paramref name="payload"/> must own no resource.</summary>
    public static CallResult OfScalar(VarType type, long payload)
    {
        NativeVariant v = default;
        v.Vt = (ushort)type;
        v.Int64 = payload;
        return new CallResult(null, null) { Scalar = v, HasScalar = true };
    }

    /// <summary>
    /// An inline scalar <see cref="NativeVariant"/> that owns no unmanaged resource (such as 16-byte <c>VT_DECIMAL</c>),
    /// copied verbatim into the caller's VARIANT slot without allocating an <see cref="OwnedVariant"/> (v1.3.1 Perf-4).
    /// </summary>
    public static CallResult OfInlineScalar(NativeVariant value) =>
        new(null, null) { Scalar = value, HasScalar = true, OwnsScalar = false };

    public static CallResult Fail(Failure failure) => new(null, failure);

    public static CallResult Nothing { get; } = new(null, null);
}

/// <summary>
/// A typed object operation. <paramref name="args"/> holds one borrowed VARIANT pointer per declared parameter, 0 when
/// an optional one was omitted. Parameters of declared scalar types arrive coerced to that type.
/// </summary>
public delegate CallResult Operation(ComObject self, ReadOnlySpan<nint> args);

/// <summary>DISPPARAMS, Windows x64 layout.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct DispParams
{
    public nint Args;
    public nint NamedArgs;
    public uint ArgCount;
    public uint NamedArgCount;
}

/// <summary>Why a declared scalar argument failed dispatch binding or coercion.</summary>
public enum ArgumentConversionReason
{
    /// <summary>A required scalar parameter was passed as Missing (VT_ERROR DISP_E_PARAMNOTFOUND).</summary>
    Missing,

    /// <summary>VariantChangeTypeEx failed with DISP_E_TYPEMISMATCH (0x80020005).</summary>
    TypeMismatch,

    /// <summary>VariantChangeTypeEx failed with DISP_E_OVERFLOW (0x8002000A).</summary>
    Overflow,

    /// <summary>VariantChangeTypeEx failed with another HRESULT.</summary>
    Other,
}

/// <summary>Context of a failed scalar-argument conversion in <see cref="DispatchObject.Invoke"/>.</summary>
public readonly record struct ArgumentConversion(int Parameter, VarType SourceType, ArgumentConversionReason Reason, int HResult)
{
    public bool Missing => Reason == ArgumentConversionReason.Missing;

    public static ArgumentConversion FromHResult(int parameter, VarType sourceType, int hresult) => new(
        parameter,
        sourceType,
        hresult switch
        {
            HResults.DISP_E_TYPEMISMATCH => ArgumentConversionReason.TypeMismatch,
            HResults.DISP_E_OVERFLOW => ArgumentConversionReason.Overflow,
            _ => ArgumentConversionReason.Other,
        },
        hresult);

    public static ArgumentConversion ForMissing(int parameter) =>
        new(parameter, VarType.Error, ArgumentConversionReason.Missing, HResults.DISP_E_PARAMNOTFOUND);
}

/// <summary>
/// A wrapper with a dual interface: its declaration, and the operations it implements by member. The dispatch adapter
/// binds and coerces arguments, the typed adapter (<see cref="TypedCall"/>) converts native arguments; both reach the
/// same operation. A declared member without an operation fails with the named not-implemented outcome.
/// </summary>
public abstract unsafe class DispatchObject : ComObject
{
    private readonly ConnectionPointHub? _connectionPoints;

    protected DispatchObject(InterfaceDecl declaration, nint vtable) : base(vtable, SupportErrorInfo.Vtable)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(declaration);
            Declaration = declaration;
        }
        catch
        {
            AbortConstruction();
            throw;
        }
    }

    protected DispatchObject(InterfaceDecl declaration, nint vtable, ConnectionPointHub connectionPoints)
        : base(vtable, SupportErrorInfo.Vtable, ConnectionPointContainerVtable.Vtable)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(declaration);
            ArgumentNullException.ThrowIfNull(connectionPoints);
            Declaration = declaration;
            _connectionPoints = connectionPoints;
            connectionPoints.AttachOwner(this);
        }
        catch
        {
            AbortConstruction();
            throw;
        }
    }

    public InterfaceDecl Declaration { get; }

    internal ConnectionPointHub? ConnectionPoints => _connectionPoints;

    /// <summary>The head of ISupportErrorInfo (head 1, after the dual interface).</summary>
    private const int SupportErrorInfoHead = 1;

    /// <summary>The head of IConnectionPointContainer (head 2, present only when a ConnectionPointHub is attached).</summary>
    private const int ConnectionPointContainerHead = 2;

    protected abstract Operation? Find(MemberDecl member);

    /// <summary>Called with every failure an operation returns, before it is published (DAO records it in Errors).</summary>
    protected virtual void OnFailure(Failure failure)
    {
    }

    /// <summary>
    /// The failure an Invoke with too many arguments or a missing required one publishes, or null for the standard
    /// DISP_E_BADPARAMCOUNT and DISP_E_PARAMNOTOPTIONAL. DAO's Database and Recordset answer with their own error.
    /// </summary>
    protected virtual Failure? ArgumentCountFailure(MemberDecl member) => null;

    /// <summary>
    /// Whether a declared scalar parameter admits one-level by-reference forms (<c>VT_BYREF|T</c> and
    /// <c>VT_BYREF|VT_VARIANT</c> holding a value of a type admitted by value), dereferencing before
    /// <see cref="ScalarArgumentRefusal"/> and coercion (R-ERR-1 ERR-BIND). False by default so unrecorded ByRef
    /// forms stay refused by name.
    /// </summary>
    protected virtual bool AdmitsByRefScalarArgument(MemberDecl member, int parameter, ReadOnlySpan<nint> args) => false;

    /// <summary>
    /// A named refusal for a passed, non-Missing declared scalar argument inspected with its original
    /// <paramref name="sourceType"/> (including ByRef flags unless <see cref="AdmitsByRefScalarArgument"/> dereferenced
    /// one level) before VariantChangeTypeEx runs, or null to proceed.
    /// Members whose records cover only a subset of source VarTypes use this to refuse unrecorded VarTypes by name
    /// instead of letting dispatch coerce them silently.
    /// </summary>
    protected virtual Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType) => null;

    /// <summary>
    /// Overload of <see cref="ScalarArgumentRefusal(MemberDecl, int, VarType)"/> that also distinguishes whether
    /// <paramref name="sourceType"/> was dereferenced from a <c>VT_BYREF</c> cell by
    /// <see cref="AdmitsByRefScalarArgument"/>, so a ByRef-only recorded form never silently widens an unrecorded
    /// by-value VarType.
    /// </summary>
    protected virtual Failure? ScalarArgumentRefusal(MemberDecl member, int parameter, VarType sourceType, bool fromByRef) =>
        ScalarArgumentRefusal(member, parameter, sourceType);

    /// <summary>
    /// The failure an Invoke publishes when a declared scalar argument does not coerce, or null for the standard HRESULT
    /// of VariantChangeType (DISP_E_TYPEMISMATCH, DISP_E_OVERFLOW). <see cref="ArgumentConversion.Missing"/> is a Missing
    /// argument for a required scalar parameter, which without a failure here reaches the operation as omitted. A DAO
    /// Recordset answers 3421, and 3001 for Missing; DAO Field.GetChunk also answers 3001 for DISP_E_OVERFLOW.
    /// </summary>
    protected virtual Failure? ArgumentConversionFailure(MemberDecl member, ArgumentConversion conversion) => null;

    /// <summary>
    /// Whether an argument-conversion failure published through EXCEPINFO (<see cref="ArgumentConversionFailure"/>) also
    /// writes the failing argument's rgvarg index into *puArgErr. DAO writes it across DbEngine, Database, Recordset, and
    /// Field for both 3421 and Missing/3001 (r-dao-1-err-1/err-bind-types seq 58, 84; r-cursor-1b/open-argument-shapes
    /// seq 204, seek-operator-spelling seq 138, 164; r-def-cursor-dao/chunk-read-offsets seq 27; r-wire/opt-createdatabase,
    /// opt-createworkspace, opt-seek). ADO leaves *puArgErr untouched (0) on conversion exceptions
    /// (r-ado-1b/conn-open-args seq 111: Connection.Open(Missing, Null, Null) fails at rgvarg[1] with argErr 0; zero
    /// non-zero argErr events exist in any ADO record).
    /// </summary>
    protected virtual bool WritesArgErrorOnConversionException => true;

    /// <summary>
    /// The VariantChangeType flags of a declared scalar parameter's coercion: 0, as DispInvoke coerces, unless a class
    /// knows otherwise. DAO's Find criteria reads a VT_BOOL True as the text "True" (VARIANT_ALPHABOOL), not "-1"
    /// (R-CURSOR-1 CUR-FIND: FindFirst(VT_BOOL -1) finds every row, while the criteria "-1" fails 3001).
    /// </summary>
    protected virtual ushort CoercionFlags(MemberDecl member, int parameter) => 0;

    /// <summary>
    /// Direct COM HRESULT returned when a named argument targets a parameter slot already filled by a positional
    /// argument or an earlier named argument, or null to fall back to <see cref="RepeatedNamedArgumentFailure"/>.
    /// ADO returns <c>DISP_E_PARAMNOTFOUND</c> (0x80020004) without EXCEPINFO or IErrorInfo
    /// (r-q2-ado-misc/ado-named-arguments #36, #54).
    /// </summary>
    protected virtual int? RepeatedNamedArgumentHResult(MemberDecl member) => null;

    /// <summary>
    /// The failure an Invoke publishes when a named argument targets a parameter slot already filled by a positional
    /// argument or an earlier named argument, or null to refuse by name. DAO Database.OpenRecordset fails 3001 with
    /// IErrorInfo and records in DBEngine.Errors (r-q2-cursor-dao/named-dao-refusals #37, named-dao-order-variants #45).
    /// </summary>
    protected virtual Failure? RepeatedNamedArgumentFailure(MemberDecl member) => null;

    /// <summary>
    /// Called when GetIDsOfNames resolves the member name but does not find a named parameter on it.
    /// DAO Recordset records 3265 from DAO.Fields in DBEngine.Errors (r-q2-cursor-dao/named-dao-refusals #50/#52).
    /// </summary>
    protected virtual void OnUnknownParameterName(MemberDecl member, ReadOnlySpan<char> parameterName) { }

    /// <summary>
    /// The failure an Invoke publishes when <paramref name="dispId"/> names a declared member on this interface under a
    /// different <see cref="InvokeKind"/> than <paramref name="flags"/>, or null for the standard
    /// <c>DISP_E_MEMBERNOTFOUND</c>. ACE's DAO publishes DAO 3001 or 3251 with IErrorInfo for recorded wrong-kind calls
    /// (r-dao-1b/eng-members-each, r-dao-1b/coll-newenum-get, r-dao-1-err-1/prop-enumerate-and-context,
    /// r-dao-1-err-1/err-bind-arity-member).
    /// </summary>
    protected virtual Failure? WrongInvokeKindFailure(int dispId, ushort flags) => null;

    /// <summary>
    /// The DISPID a class's live IDispatch gives a member where it differs from the captured type library, or null.
    /// ADO's Parameters answers Append 3 and Delete 4 although its library declares 1610809344 and 1610809345
    /// (every r-ado-1b, r-fix-wire-ado and r-str-ado-act record that appends a parameter). GetIDsOfNames returns it and
    /// Invoke accepts it; the declared DISPID is still accepted (not asked).
    /// </summary>
    protected virtual int? LiveDispatchId(MemberDecl member) => null;

    private int ArgumentCount(MemberDecl member, int standard, ExcepInfo* info)
    {
        if (ArgumentCountFailure(member) is not { } failure)
        {
            return standard;
        }
        OnFailure(failure);
        return ErrorPublication.ToExcepInfo(failure, info);
    }

    private int PublishConversionFailure(Failure failure, uint position, ExcepInfo* info, uint* argError)
    {
        if (argError is not null && WritesArgErrorOnConversionException)
        {
            *argError = position;
        }
        OnFailure(failure);
        return ErrorPublication.ToExcepInfo(failure, info);
    }

    /// <summary>Allow subclasses to answer additional legacy COM interface IIDs (e.g., Connection15_Deprecated) that share the primary vtable head.</summary>
    protected virtual bool SupportsExtraInterface(in Guid iid) => false;

    protected override int HeadFor(in Guid iid)
    {
        if (iid == ComIids.IDispatch)
        {
            return 0;
        }
        if (iid == ComIids.ISupportErrorInfo)
        {
            return SupportErrorInfoHead;
        }
        if (_connectionPoints is not null && iid == ComIids.IConnectionPointContainer)
        {
            return ConnectionPointContainerHead;
        }
        return DeclarationIndex.Chain(Declaration).AsSpan().Contains(iid) || SupportsExtraInterface(iid) ? 0 : -1;
    }

    protected override void OnFinalRelease()
    {
        _connectionPoints?.ReleaseAllSinks();
        base.OnFinalRelease();
    }

    /// <summary>
    /// ISupportErrorInfo (R-ACT-1 ACT-PROJECT; r-act-1-meta support-dao-objects, support-ado-objects: every ACE DAO and ADO
    /// object answers it). A runtime reads the IErrorInfo a failed call leaves only when the object says it supports error
    /// information for the interface called: without it the .NET marshaller dropped CalcDb's description. CalcDb answers
    /// S_OK for IDispatch and its dual interface chain, the interfaces whose failures publish IErrorInfo, and S_FALSE for
    /// any other IID; ACE's per-IID answers are not asked (the harness cannot call InterfaceSupportsErrorInfo).
    /// </summary>
    private static class SupportErrorInfo
    {
        public static readonly nint Vtable = Build();

        private static nint Build()
        {
            nint* table = (nint*)NativeMemory.AllocZeroed(4, (nuint)sizeof(nint));
            table[0] = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&DualEntries.QueryInterface;
            table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
            table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
            table[3] = (nint)(delegate* unmanaged<nint, Guid*, int>)&InterfaceSupportsErrorInfo;
            return (nint)table;
        }

        [UnmanagedCallersOnly]
        private static int InterfaceSupportsErrorInfo(nint self, Guid* iid)
        {
            if (iid is null)
            {
                return HResults.E_POINTER;
            }
            try
            {
                DispatchObject owner = Recover<DispatchObject>(self);
                return *iid == ComIids.IDispatch || DeclarationIndex.Chain(owner.Declaration).AsSpan().Contains(*iid) || owner.SupportsExtraInterface(*iid) ? HResults.S_OK : HResults.S_FALSE;
            }
            catch (Exception)
            {
                return HResults.E_UNEXPECTED;
            }
        }
    }

    public CallResult Run(MemberDecl member, ReadOnlySpan<nint> args)
    {
        CallResult result;
        if (Find(member) is not { } op)
        {
            result = CallResult.Fail(Failure.NotImplemented($"{Declaration.Name}.{member.Name}"));
        }
        else
        {
            try
            {
                result = op(this, args);
            }
            catch (Exception e)
            {
                result = CallResult.Fail(Failure.Defect(e));
            }
        }
        if (result.Failure is { } failure)
        {
            OnFailure(failure);
        }
        return result;
    }

    /// <summary>
    /// GetIDsOfNames: the member name (case-insensitive), then parameter names as their positions (R-ACT-1 ACT-ABI:
    /// DAO named arguments are numbered from 0). An unknown name gives -1 in its cell and DISP_E_UNKNOWNNAME.
    /// </summary>
    public int GetIds(char** names, uint count, int* ids)
    {
        if (count == 0)
        {
            return HResults.S_OK;
        }
        if (names is null || ids is null)
        {
            return HResults.E_POINTER;
        }
        MemberDecl[] members = Declaration.MembersNamed(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(names[0]));
        int hr = HResults.S_OK;
        ids[0] = members.Length == 0 ? -1 : LiveDispatchId(members[0]) ?? members[0].MemberId;
        if (members.Length == 0)
        {
            hr = HResults.DISP_E_UNKNOWNNAME;
        }
        for (uint i = 1; i < count; i++)
        {
            ReadOnlySpan<char> p = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(names[i]);
            int index = -1;
            foreach (MemberDecl m in members)
            {
                index = IndexOf(m.Parameters, p);
                if (index >= 0)
                {
                    break;
                }
            }
            ids[i] = index;
            if (index < 0)
            {
                hr = HResults.DISP_E_UNKNOWNNAME;
                if (members.Length > 0)
                {
                    OnUnknownParameterName(members[0], p);
                }
            }
        }
        return hr;
    }

    private static int IndexOf(IReadOnlyList<ParamDecl> parameters, ReadOnlySpan<char> name)
    {
        for (int k = 0; k < parameters.Count; k++)
        {
            if (name.Equals(parameters[k].Name, StringComparison.OrdinalIgnoreCase))
            {
                return k;
            }
        }
        return -1;
    }

    public int Invoke(int dispId, ushort flags, DispParams* parameters, NativeVariant* result, ExcepInfo* info, uint* argError)
    {
        MemberDecl? member = Choose(dispId, flags) ?? ChooseLive(dispId, flags);
        if (member is null)
        {
            if (flags == (ushort)InvokeKind.PropertyPut
                && Choose(dispId, (ushort)InvokeKind.PropertyGet) is { } getMember
                && IsCollectionPropertyPut(getMember))
            {
                uint putCount = parameters is null ? 0 : parameters->ArgCount;
                uint putNamed = parameters is null ? 0 : parameters->NamedArgCount;
                if (putNamed > putCount)
                {
                    return HResults.E_INVALIDARG;
                }
                if ((putCount > 0 && parameters->Args == 0) || (putNamed > 0 && parameters->NamedArgs == 0))
                {
                    return HResults.E_POINTER;
                }
                return Publish(RunCollectionItemPut(getMember, parameters, putCount, putNamed), result, info);
            }
            if (WrongInvokeKindFailure(dispId, flags) is { } wrongKind)
            {
                OnFailure(wrongKind);
                return ErrorPublication.ToExcepInfo(wrongKind, info);
            }
            return HResults.DISP_E_MEMBERNOTFOUND;
        }
        int declared = member.Parameters.Count;
        uint count = parameters is null ? 0 : parameters->ArgCount;
        uint named = parameters is null ? 0 : parameters->NamedArgCount;
        if (named > count)
        {
            return HResults.E_INVALIDARG;
        }
        if ((count > 0 && parameters->Args == 0) || (named > 0 && parameters->NamedArgs == 0))
        {
            return HResults.E_POINTER;
        }
        if (count > declared)
        {
            if (named == 0 && member.Kind == InvokeKind.PropertyGet)
            {
                if (ExtraArgumentGet(member) is { } extra)
                {
                    // The arguments go to the returned object's default member (DBEngine.Workspaces(0)); positional only.
                    Span<nint> extraArgs = stackalloc nint[(int)count];
                    NativeVariant* given = (NativeVariant*)parameters->Args;
                    for (uint i = 0; i < count; i++)
                    {
                        extraArgs[(int)i] = (nint)(given + (count - 1 - i));
                    }
                    return Publish(RunOperation(extra, extraArgs), result, info);
                }
                if (IsCollectionPropertyGet(member))
                {
                    return Publish(RunCollectionItemGet(member, parameters, count), result, info);
                }
            }
            return ArgumentCount(member, HResults.DISP_E_BADPARAMCOUNT, info);
        }
        Span<nint> args = stackalloc nint[declared];
        Span<uint> positions = stackalloc uint[declared]; // each argument's index in rgvarg, for puArgErr
        NativeVariant* rgvarg = count == 0 ? null : (NativeVariant*)parameters->Args;
        int* namedIds = named == 0 ? null : (int*)parameters->NamedArgs;
        uint positional = count - named;
        for (uint i = 0; i < positional; i++)
        {
            args[(int)i] = (nint)(rgvarg + (count - 1 - i));
            positions[(int)i] = count - 1 - i;
        }
        for (uint j = 0; j < named; j++)
        {
            // A property put's value is the named argument DISPID_PROPERTYPUT (-3): the last declared parameter.
            int target = namedIds[j] == -3 ? declared - 1 : namedIds[j];
            if (target < 0 || target >= declared)
            {
                if (argError is not null)
                {
                    *argError = j;
                }
                return HResults.DISP_E_PARAMNOTFOUND;
            }
            if (args[target] != 0)
            {
                if (RepeatedNamedArgumentHResult(member) is int repeatedHResult)
                {
                    return repeatedHResult;
                }
                // ACE fails a repeated or positional+named argument collision with DAO 3001 (R-ACT-1 ACT-ABI;
                // r-q2-cursor-dao/named-dao-refusals #37, r-q2-cursor-dao/named-dao-order-variants #45).
                if (RepeatedNamedArgumentFailure(member) is { } repeated)
                {
                    OnFailure(repeated);
                    return ErrorPublication.ToExcepInfo(repeated, info);
                }
                return ErrorPublication.ToExcepInfo(Failure.NotImplemented($"{Declaration.Name}.{member.Name} with a repeated named argument"), info);
            }
            args[target] = (nint)(rgvarg + j);
            positions[target] = j;
        }
        List<OwnedVariant>? coerced = null;
        try
        {
            for (int k = 0; k < declared; k++)
            {
                if (args[k] == 0 || TypedCall.IsMissing((NativeVariant*)args[k]))
                {
                    // A required parameter that was not passed fails; one passed as Missing reaches the operation as
                    // omitted (r-cursor-1/seek-arguments: Seek "=", Missing, 20 succeeds, Seek "=" alone is 3001).
                    bool passed = args[k] != 0;
                    // Missing for a required scalar parameter does not coerce: DAO answers 3001 with the argument's
                    // position (r-cursor-1b/move-argument-forms Move(Missing), seek-operator-spelling Seek(Missing, 4)).
                    if (passed && !member.Parameters[k].Optional && TypedCall.ScalarType(member.Parameters[k].Type) is not null
                        && ArgumentConversionFailure(member, ArgumentConversion.ForMissing(k)) is { } missingFailure)
                    {
                        return PublishConversionFailure(missingFailure, positions[k], info, argError);
                    }
                    args[k] = 0;
                    if (!passed && !member.Parameters[k].Optional)
                    {
                        return ArgumentCount(member, HResults.DISP_E_PARAMNOTOPTIONAL, info);
                    }
                    continue;
                }
                // Declared scalar parameters are inspected before coercion and coerced under the session LCID (R-EXPR-1 EXPR-LOCALE: never Invoke's lcid or the thread's).
                if (TypedCall.ScalarType(member.Parameters[k].Type) is { } vt)
                {
                    NativeVariant* raw = (NativeVariant*)args[k];
                    VarType rawType = (VarType)raw->Vt;
                    NativeVariant deref = default;
                    NativeVariant* source = raw;
                    VarType sourceType = rawType;
                    bool fromByRef = false;
                    if ((rawType & VarType.ByRef) != 0 && AdmitsByRefScalarArgument(member, k, args))
                    {
                        deref = ByRefValues.Dereference(raw);
                        source = &deref;
                        sourceType = (VarType)deref.Vt;
                        fromByRef = true;
                    }
                    if (ScalarArgumentRefusal(member, k, sourceType, fromByRef) is { } refused)
                    {
                        OnFailure(refused);
                        return ErrorPublication.ToExcepInfo(refused, info);
                    }
                    if (rawType != vt)
                    {
                        OwnedVariant? c = OwnedVariant.ChangeType(source, vt, SessionLocale.Lcid, CoercionFlags(member, k), out int hr);
                        if (c is null)
                        {
                            if (ArgumentConversionFailure(member, ArgumentConversion.FromHResult(k, sourceType, hr)) is { } conversion)
                            {
                                return PublishConversionFailure(conversion, positions[k], info, argError);
                            }
                            if (argError is not null)
                            {
                                *argError = positions[k];
                            }
                            return hr;
                        }
                        (coerced ??= []).Add(c);
                        args[k] = (nint)c.Pointer;
                    }
                }
            }
            return Publish(Run(member, args), result, info);
        }
        finally
        {
            foreach (OwnedVariant c in coerced ?? [])
            {
                c.Dispose();
            }
        }
    }

    /// <summary>
    /// The operation a property get answers when it is invoked with more arguments than it declares, or null for the
    /// standard DISP_E_BADPARAMCOUNT. ACE's DAO applies such arguments to the default member of the object the property
    /// returns (r-lock-1-2/*-inproc-*, r-q46-dao-ddl-multi/mh-*: <c>eng.Workspaces(VT_I4 0)</c> returns the default
    /// Workspace); the operation receives the positional arguments in declaration order, unconverted.
    /// </summary>
    protected virtual Operation? ExtraArgumentGet(MemberDecl member) => null;

    /// <summary>
    /// Whether <paramref name="member"/> is a zero-parameter collection property get (e.g., <c>Fields</c>,
    /// <c>TableDefs</c>, <c>Properties</c>) whose extra positional single argument forwards to the returned
    /// collection's <c>Item</c> member.
    /// </summary>
    protected virtual bool IsCollectionPropertyGet(MemberDecl member) => false;

    /// <summary>
    /// Whether <paramref name="member"/> (a zero-parameter collection property get, e.g., <c>Recordset.Fields</c>)
    /// also admits late-bound <c>DISPATCH_PROPERTYPUT</c> (<c>evidence/r-q92-ready-gate/dao-collect-put-table-and-select-accdb-mdb</c>):
    /// 2 arguments (<c>item, value</c>) forward to <c>collection.Item(item)</c> then the returned item's default
    /// <c>DISPID_VALUE</c> <c>PropertyPut</c>; 1 argument delegates to <see cref="CollectionPropertyPutSingleArgFailure"/>.
    /// </summary>
    protected virtual bool IsCollectionPropertyPut(MemberDecl member) => false;

    /// <summary>
    /// The failure returned when a collection property admitted by <see cref="IsCollectionPropertyPut"/> is invoked
    /// with <c>DISPATCH_PROPERTYPUT</c> and a single argument (no index), or null to refuse as unimplemented.
    /// </summary>
    protected virtual CallResult? CollectionPropertyPutSingleArgFailure(DispatchObject collection) => null;

    private CallResult RunCollectionItemPut(MemberDecl propertyMember, DispParams* parameters, uint count, uint named)
    {
        if (named > 1 || (named == 1 && ((int*)parameters->NamedArgs)[0] != -3))
        {
            Failure badNamed = Failure.NotModelled(
                "NotModelled.CollectionPropertyPutNamedArg",
                $"{Declaration.Name}.{propertyMember.Name} PropertyPut with non-PROPERTYPUT named arguments (not recorded)");
            OnFailure(badNamed);
            return CallResult.Fail(badNamed);
        }
        if (count is not (1 or 2))
        {
            Failure arity = Failure.NotImplemented($"{Declaration.Name}.{propertyMember.Name} PropertyPut with {count} arguments (only 1 or 2 are recorded)");
            OnFailure(arity);
            return CallResult.Fail(arity);
        }
        CallResult collectionResult;
        try
        {
            if (Find(propertyMember) is not { } getCollection)
            {
                Failure missing = Failure.NotImplemented($"{Declaration.Name}.{propertyMember.Name}");
                OnFailure(missing);
                return CallResult.Fail(missing);
            }
            collectionResult = getCollection(this, []);
        }
        catch (Exception e)
        {
            Failure defect = Failure.Defect(e);
            OnFailure(defect);
            return CallResult.Fail(defect);
        }
        if (collectionResult.Failure is { } getFailure)
        {
            OnFailure(getFailure);
            return collectionResult;
        }

        nint dispatch = 0;
        OwnedVariant? ownedCollection = collectionResult.Value;
        try
        {
            if (ownedCollection is not null)
            {
                if (ownedCollection.Type == VarType.Dispatch)
                {
                    dispatch = ownedCollection.Pointer->Pointer;
                }
            }
            else if (collectionResult.HasScalar && collectionResult.Scalar.Vt == (ushort)VarType.Dispatch)
            {
                dispatch = collectionResult.Scalar.Pointer;
            }
            if (dispatch == 0)
            {
                Failure notColl = Failure.NotImplemented($"{Declaration.Name}.{propertyMember.Name} did not return a Dispatch collection");
                OnFailure(notColl);
                return CallResult.Fail(notColl);
            }
            DispatchObject collection = Recover<DispatchObject>(dispatch);
            if (count == 1)
            {
                CallResult singleArg = CollectionPropertyPutSingleArgFailure(collection)
                    ?? CallResult.Fail(Failure.NotImplemented($"{Declaration.Name}.{propertyMember.Name} PropertyPut with 1 argument"));
                if (singleArg.Failure is { } singleFailure)
                {
                    collection.OnFailure(singleFailure);
                }
                return singleArg;
            }
            MemberDecl? itemMember = FindItemMember(collection.Declaration);
            if (itemMember is null || collection.Find(itemMember) is not { } itemOp)
            {
                Failure noItem = Failure.NotImplemented($"{collection.Declaration.Name}.Item");
                OnFailure(noItem);
                return CallResult.Fail(noItem);
            }
            NativeVariant* rgvarg = (NativeVariant*)parameters->Args;
            nint valueArg = (nint)rgvarg;
            nint itemArg = (nint)(rgvarg + 1);
            CallResult itemResult = collection.RunOperation(itemOp, [itemArg]);
            if (itemResult.Failure is not null)
            {
                return itemResult;
            }
            nint itemDispatch = 0;
            OwnedVariant? ownedItem = itemResult.Value;
            try
            {
                if (ownedItem is not null)
                {
                    if (ownedItem.Type == VarType.Dispatch)
                    {
                        itemDispatch = ownedItem.Pointer->Pointer;
                    }
                }
                else if (itemResult.HasScalar && itemResult.Scalar.Vt == (ushort)VarType.Dispatch)
                {
                    itemDispatch = itemResult.Scalar.Pointer;
                }
                if (itemDispatch == 0)
                {
                    Failure notItem = Failure.NotImplemented($"{collection.Declaration.Name}.Item did not return a Dispatch object");
                    OnFailure(notItem);
                    return CallResult.Fail(notItem);
                }
                DispatchObject itemObj = Recover<DispatchObject>(itemDispatch);
                MemberDecl? defaultPut = FindDefaultPutMember(itemObj.Declaration);
                if (defaultPut is null || itemObj.Find(defaultPut) is not { } putOp)
                {
                    Failure noPut = Failure.NotImplemented($"{itemObj.Declaration.Name} default PropertyPut");
                    OnFailure(noPut);
                    return CallResult.Fail(noPut);
                }
                nint normalizedValue = TypedCall.IsMissing((NativeVariant*)valueArg) ? 0 : valueArg;
                return itemObj.RunOperation(putOp, [normalizedValue]);
            }
            finally
            {
                ownedItem?.Dispose();
                if (ownedItem is null && itemResult.HasScalar)
                {
                    itemResult.ReleaseUntaken();
                }
            }
        }
        catch (Exception e)
        {
            Failure defect = Failure.Defect(e);
            OnFailure(defect);
            return CallResult.Fail(defect);
        }
        finally
        {
            ownedCollection?.Dispose();
            if (ownedCollection is null && collectionResult.HasScalar)
            {
                collectionResult.ReleaseUntaken();
            }
        }
    }

    private static MemberDecl? FindDefaultPutMember(InterfaceDecl declaration)
    {
        IReadOnlyList<MemberDecl> members = declaration.Members;
        for (int i = 0; i < members.Count; i++)
        {
            MemberDecl m = members[i];
            if (m.MemberId == 0 && m.Kind == InvokeKind.PropertyPut && m.Parameters.Count == 1)
            {
                return m;
            }
        }
        return null;
    }

    private CallResult RunCollectionItemGet(MemberDecl propertyMember, DispParams* parameters, uint count)
    {
        if (count != 1)
        {
            Failure arity = Failure.NotImplemented($"{Declaration.Name}.{propertyMember.Name} with {count} index arguments (only one is recorded)");
            OnFailure(arity);
            return CallResult.Fail(arity);
        }
        CallResult collectionResult;
        try
        {
            if (Find(propertyMember) is not { } getCollection)
            {
                Failure missing = Failure.NotImplemented($"{Declaration.Name}.{propertyMember.Name}");
                OnFailure(missing);
                return CallResult.Fail(missing);
            }
            collectionResult = getCollection(this, []);
        }
        catch (Exception e)
        {
            Failure defect = Failure.Defect(e);
            OnFailure(defect);
            return CallResult.Fail(defect);
        }
        if (collectionResult.Failure is { } getFailure)
        {
            OnFailure(getFailure);
            return collectionResult;
        }

        nint dispatch = 0;
        OwnedVariant? owned = collectionResult.Value;
        try
        {
            if (owned is not null)
            {
                if (owned.Type == VarType.Dispatch)
                {
                    dispatch = owned.Pointer->Pointer;
                }
            }
            else if (collectionResult.HasScalar && collectionResult.Scalar.Vt == (ushort)VarType.Dispatch)
            {
                dispatch = collectionResult.Scalar.Pointer;
            }
            if (dispatch == 0)
            {
                Failure notColl = Failure.NotImplemented($"{Declaration.Name}.{propertyMember.Name} did not return a Dispatch collection");
                OnFailure(notColl);
                return CallResult.Fail(notColl);
            }
            DispatchObject collection = Recover<DispatchObject>(dispatch);
            MemberDecl? itemMember = FindItemMember(collection.Declaration);
            if (itemMember is null || collection.Find(itemMember) is not { } itemOp)
            {
                Failure noItem = Failure.NotImplemented($"{collection.Declaration.Name}.Item");
                OnFailure(noItem);
                return CallResult.Fail(noItem);
            }
            nint indexArg = (nint)(NativeVariant*)parameters->Args;
            ReadOnlySpan<nint> itemArgs = [indexArg];
            return collection.RunOperation(itemOp, itemArgs);
        }
        catch (Exception e)
        {
            Failure defect = Failure.Defect(e);
            OnFailure(defect);
            return CallResult.Fail(defect);
        }
        finally
        {
            owned?.Dispose();
            if (owned is null && collectionResult.HasScalar)
            {
                collectionResult.ReleaseUntaken();
            }
        }
    }

    private static MemberDecl? FindItemMember(InterfaceDecl declaration)
    {
        IReadOnlyList<MemberDecl> members = declaration.Members;
        for (int i = 0; i < members.Count; i++)
        {
            MemberDecl m = members[i];
            if (string.Equals(m.Name, "Item", StringComparison.OrdinalIgnoreCase)
                && m.Kind is InvokeKind.PropertyGet or InvokeKind.Method)
            {
                return m;
            }
        }
        return null;
    }

    private CallResult RunOperation(Operation op, ReadOnlySpan<nint> args)
    {
        CallResult result;
        try
        {
            result = op(this, args);
        }
        catch (Exception e)
        {
            result = CallResult.Fail(Failure.Defect(e));
        }
        if (result.Failure is { } failure)
        {
            OnFailure(failure);
        }
        return result;
    }

    /// <summary>An operation's outcome as Invoke returns it: the failure through EXCEPINFO, else the result VARIANT.</summary>
    private static int Publish(CallResult outcome, NativeVariant* result, ExcepInfo* info)
    {
        if (outcome.Failure is { } failure)
        {
            return ErrorPublication.ToExcepInfo(failure, info);
        }
        if (outcome.HasScalar)
        {
            if (result is not null)
            {
                *result = outcome.Scalar;
                CostCounters.Current.ResultValues++;
            }
            else
            {
                outcome.ReleaseUntaken();
            }
        }
        else if (outcome.Value is { } value)
        {
            if (result is not null)
            {
                value.TransferTo(result);
                CostCounters.Current.ResultValues++;
            }
            value.Dispose();
        }
        return HResults.S_OK;
    }

    /// <summary>A member by its live DISPID (<see cref="LiveDispatchId"/>), searched only when the declared one names none.</summary>
    private MemberDecl? ChooseLive(int dispId, ushort flags)
    {
        foreach (InvokeKind kind in ChoiceOrder)
        {
            if ((flags & (ushort)kind) == 0)
            {
                continue;
            }
            foreach (MemberDecl m in Declaration.Members)
            {
                if (m.Kind == kind && LiveDispatchId(m) == dispId)
                {
                    return m;
                }
            }
        }
        return null;
    }

    private static ReadOnlySpan<InvokeKind> ChoiceOrder => [InvokeKind.Method, InvokeKind.PropertyGet, InvokeKind.PropertyPut, InvokeKind.PropertyPutRef];

    /// <summary>The member a DISPID and its invoke flags select: method first, then get, put, putref (no allocation per call).</summary>
    private MemberDecl? Choose(int dispId, ushort flags)
    {
        IReadOnlyList<MemberDecl> members = Declaration.Members;
        foreach (InvokeKind kind in ChoiceOrder)
        {
            if ((flags & (ushort)kind) == 0)
            {
                continue;
            }
            for (int i = 0; i < members.Count; i++)
            {
                if (members[i].MemberId == dispId && members[i].Kind == kind)
                {
                    return members[i];
                }
            }
        }
        return null;
    }
}

/// <summary>The IUnknown and IDispatch entries every dual wrapper shares, and vtable construction from a declaration.</summary>
public static unsafe class DualEntries
{
    /// <summary>The QueryInterface entry of every CalcDb vtable: a pointer whose vtable starts with it is a CalcDb wrapper.</summary>
    public static readonly nint QueryInterfaceEntry = (nint)(delegate* unmanaged<nint, Guid*, nint*, int>)&QueryInterface;

    /// <summary>
    /// The vtable of a dual interface: IUnknown and IDispatch, then the generated typed entry of every declared slot,
    /// each reaching its operation through <see cref="TypedCall"/>. Built once per interface, kept for the module's lifetime.
    /// </summary>
    public static nint Build(InterfaceDecl declaration)
    {
        nint* table = (nint*)NativeMemory.AllocZeroed((nuint)(declaration.SlotCount * sizeof(nint)));
        declaration.FillEntries(table);
        table[0] = QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&Release;
        table[3] = (nint)(delegate* unmanaged<nint, uint*, int>)&GetTypeInfoCount;
        table[4] = (nint)(delegate* unmanaged<nint, uint, uint, nint*, int>)&GetTypeInfo;
        table[5] = (nint)(delegate* unmanaged<nint, Guid*, char**, uint, uint, int*, int>)&GetIDsOfNames;
        table[6] = (nint)(delegate* unmanaged<nint, int, Guid*, uint, ushort, DispParams*, NativeVariant*, ExcepInfo*, uint*, int>)&Invoke;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    public static int QueryInterface(nint self, Guid* iid, nint* result)
    {
        if (result is null)
        {
            return HResults.E_POINTER;
        }
        if (iid is null)
        {
            *result = 0;
            return HResults.E_POINTER;
        }
        CostCounters.Current.QueryInterfaces++;
        try
        {
            return ComObject.Recover<ComObject>(self).QueryInterface(*iid, result);
        }
        catch (Exception)
        {
            *result = 0;
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    public static uint AddRef(nint self)
    {
        CostCounters.Current.AddRefs++;
        return ComObject.Recover<ComObject>(self).AddRefNative();
    }

    [UnmanagedCallersOnly]
    public static uint Release(nint self)
    {
        CostCounters.Current.Releases++;
        return ComObject.Recover<ComObject>(self).Release();
    }

    /// <summary>One type information: the dispatch view of the object's interface in CalcDb's type library.</summary>
    [UnmanagedCallersOnly]
    private static int GetTypeInfoCount(nint self, uint* count)
    {
        if (count is null)
        {
            return HResults.E_POINTER;
        }
        *count = 1;
        return HResults.S_OK;
    }

    [UnmanagedCallersOnly]
    private static int GetTypeInfo(nint self, uint index, uint lcid, nint* typeInfo)
    {
        if (typeInfo is null)
        {
            return HResults.E_POINTER;
        }
        *typeInfo = 0;
        if (index != 0)
        {
            return unchecked((int)0x8002000B); // DISP_E_BADINDEX
        }
        try
        {
            return TypeLibrary.TypeInfoOf(ComObject.Recover<DispatchObject>(self).Declaration, typeInfo);
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int GetIDsOfNames(nint self, Guid* iid, char** names, uint count, uint lcid, int* ids)
    {
        if (count > 0 && (names is null || ids is null))
        {
            return HResults.E_POINTER;
        }
        CostCounters.Current.DispatchNamesResolved += count;
        try
        {
            return ComObject.Recover<DispatchObject>(self).GetIds(names, count, ids);
        }
        catch (Exception)
        {
            return HResults.E_UNEXPECTED;
        }
    }

    [UnmanagedCallersOnly]
    private static int Invoke(nint self, int dispId, Guid* iid, uint lcid, ushort flags, DispParams* parameters, NativeVariant* result, ExcepInfo* info, uint* argError)
    {
        CostCounters.Current.DispatchInvokes++;
        try
        {
            return ComObject.Recover<DispatchObject>(self).Invoke(dispId, flags, parameters, result, info, argError);
        }
        catch (Exception e)
        {
            return ErrorPublication.ToExcepInfo(Failure.Defect(e), info);
        }
    }
}

/// <summary>
/// The typed (vtable) adapter: every generated slot entry passes its raw arguments here. Each argument is turned into a
/// borrowed VARIANT by its declared type, the operation runs, and the result is written to the retval cell by the
/// declared return type. The retval cell is cleared first, so a failure leaves a null output (II-13 §3).
/// </summary>
public static unsafe class TypedCall
{
    public static int Run(nint self, InterfaceDecl declaration, int slot, ulong* raw, int count, nint retval)
    {
        CostCounters.Current.VtableEntries++;
        try
        {
            MemberDecl? member = declaration.BySlot(slot);
            if (member is null)
            {
                return ErrorPublication.ToErrorInfo(Failure.NotImplemented($"{declaration.Name} slot {slot}"), declaration.Iid);
            }
            string returnType = DeclarationIndex.Scalar(declaration, member.ReturnType);
            if (returnType != "VT_VOID")
            {
                if (retval == 0)
                {
                    return HResults.E_POINTER;
                }
                Clear(returnType, retval);
            }
            if (count > 0 && raw is null)
            {
                return HResults.E_POINTER;
            }
            DispatchObject target = ComObject.Recover<DispatchObject>(self);
            NativeVariant* cells = stackalloc NativeVariant[Math.Max(count, 1)];
            Span<nint> args = stackalloc nint[member.Parameters.Count];
            for (int k = 0; k < count && k < args.Length; k++)
            {
                cells[k] = default;
                string type = DeclarationIndex.Scalar(declaration, member.Parameters[k].Type);
                if (type == "VT_VARIANT")
                {
                    if (raw[k] == 0)
                    {
                        return HResults.E_POINTER;
                    }
                    args[k] = IsMissing((NativeVariant*)raw[k]) ? 0 : (nint)raw[k];
                    continue;
                }
                if (type == "PTR VT_VARIANT")
                {
                    if (raw[k] == 0)
                    {
                        if (!member.Parameters[k].Optional)
                        {
                            return HResults.E_POINTER;
                        }
                        args[k] = 0;
                    }
                    else if (IsMissing((NativeVariant*)raw[k]))
                    {
                        args[k] = 0;
                    }
                    else if ((member.Parameters[k].Flags & 0x02) != 0)
                    {
                        // [out, optional] VARIANT* (e.g. ADODB Connection.Execute / Command.Execute / Recordset.NextRecordset
                        // RecordsAffected): present as VT_BYREF | VT_VARIANT so write-back matches late-bound IDispatch (II-13 §3).
                        cells[k].Vt = (ushort)(VarType.Variant | VarType.ByRef);
                        cells[k].Pointer = (nint)raw[k];
                        args[k] = (nint)(cells + k);
                    }
                    else
                    {
                        args[k] = (nint)raw[k];
                    }
                    continue;
                }
                if (type == "PTR SAFEARRAY VT_UI1")
                {
                    if (raw[k] == 0)
                    {
                        return HResults.E_POINTER;
                    }
                    cells[k].Vt = (ushort)(VarType.Array | VarType.UI1);
                    cells[k].Pointer = *(nint*)raw[k];
                    args[k] = (nint)(cells + k);
                    continue;
                }
                if (!Box(type, raw[k], cells + k))
                {
                    return ErrorPublication.ToErrorInfo(Failure.NotImplemented($"{declaration.Name}.{member.Name} with a {type} argument"), declaration.Iid);
                }
                args[k] = (nint)(cells + k);
            }
            CallResult outcome = target.Run(member, args);
            if (outcome.Failure is { } failure)
            {
                return ErrorPublication.ToErrorInfo(failure, declaration.Iid);
            }
            if (outcome.HasScalar)
            {
                if (retval != 0)
                {
                    StoreScalar(declaration, returnType, outcome, retval);
                    CostCounters.Current.ResultValues++;
                }
                else
                {
                    outcome.ReleaseUntaken();
                }
            }
            else if (outcome.Value is { } value)
            {
                using (value)
                {
                    if (retval != 0)
                    {
                        Store(declaration, returnType, value, retval);
                        CostCounters.Current.ResultValues++;
                    }
                }
            }
            return HResults.S_OK;
        }
        catch (Exception e)
        {
            return ErrorPublication.ToErrorInfo(Failure.Defect(e), declaration.Iid);
        }
    }

    /// <summary>A missing optional argument: VT_ERROR DISP_E_PARAMNOTFOUND.</summary>
    public static bool IsMissing(NativeVariant* v) => v->Vt == (ushort)VarType.Error && *(int*)&v->Int64 == HResults.DISP_E_PARAMNOTFOUND;

    /// <summary>The VARTYPE of a declared scalar parameter type, or null for VARIANT, object and pointer types.</summary>
    public static VarType? ScalarType(string type) => type switch
    {
        "VT_BSTR" => VarType.Bstr,
        "VT_I2" => VarType.I2,
        "VT_I4" => VarType.I4,
        "VT_BOOL" => VarType.Bool,
        "VT_R4" => VarType.R4,
        "VT_R8" => VarType.R8,
        "VT_DATE" => VarType.Date,
        "VT_CY" => VarType.Currency,
        "VT_UI1" => VarType.UI1,
        "VT_I8" => VarType.I8,
        _ => null,
    };

    private static bool Box(string type, ulong raw, NativeVariant* cell)
    {
        if (ScalarType(type) is { } vt)
        {
            cell->Vt = (ushort)vt;
            cell->Int64 = vt switch
            {
                VarType.I2 or VarType.Bool => (short)raw,
                VarType.I4 => (int)raw,
                VarType.UI1 => (byte)raw,
                VarType.R4 => (uint)raw, // float bits
                _ => (long)raw, // BSTR pointer, R8/DATE bits, CY
            };
            return true;
        }
        if (type.StartsWith("PTR USERDEFINED ", StringComparison.Ordinal) || type is "VT_DISPATCH" or "VT_UNKNOWN")
        {
            cell->Vt = (ushort)(type == "VT_UNKNOWN" ? VarType.Unknown : VarType.Dispatch);
            cell->Pointer = (nint)raw;
            return true;
        }
        return false;
    }

    private static void Clear(string returnType, nint retval)
    {
        switch (returnType)
        {
            case "VT_VOID":
                break;
            case "VT_VARIANT":
                *(NativeVariant*)retval = default;
                break;
            case "VT_I2" or "VT_BOOL" or "VT_UI2":
                *(short*)retval = 0;
                break;
            case "VT_UI1":
                *(byte*)retval = 0;
                break;
            case "VT_I4" or "VT_R4" or "VT_UI4" or "VT_INT" or "VT_UINT":
                *(int*)retval = 0;
                break;
            default:
                *(long*)retval = 0; // pointers, BSTR, 8-byte scalars
                break;
        }
    }

    /// <summary>
    /// An inline VARIANT written by the declared return type: a scalar is copied, an owned BSTR moves to the caller as a
    /// VARIANT or a BSTR (and is freed under any other declared type, which is then a defect).
    /// </summary>
    private static void StoreScalar(InterfaceDecl declaration, string returnType, in CallResult outcome, nint retval)
    {
        NativeVariant v = outcome.Scalar;
        if (outcome.OwnsScalar && returnType == "VT_BSTR" && (VarType)v.Vt == VarType.Bstr)
        {
            *(nint*)retval = v.Pointer;
            return;
        }
        if (outcome.OwnsScalar && returnType == "SAFEARRAY VT_UI1" && v.Vt == (ushort)(VarType.Array | VarType.UI1))
        {
            *(nint*)retval = v.Pointer;
            return;
        }
        if (returnType == "VT_VARIANT")
        {
            *(NativeVariant*)retval = v;
            return;
        }
        bool isObjectReturn = IsObjectReturnType(returnType);
        bool isObjectVariant = (VarType)v.Vt is VarType.Dispatch or VarType.Unknown;
        if (outcome.OwnsScalar && isObjectVariant && isObjectReturn)
        {
            // The declared interface is queried from the owned reference, which is then released.
            StoreInterface(declaration, returnType, v.Pointer, retval);
            outcome.ReleaseUntaken();
            return;
        }
        if (outcome.OwnsScalar)
        {
            outcome.ReleaseUntaken();
            throw new InvalidOperationException($"no typed return rule for an owned {(VarType)v.Vt} as {returnType}");
        }
        if (isObjectVariant && v.Pointer == 0 && isObjectReturn)
        {
            *(nint*)retval = 0; // a null object (Results.NullObject)
            return;
        }
        switch (returnType)
        {
            case "VT_I2" or "VT_BOOL":
                *(short*)retval = (short)v.Int64;
                return;
            case "VT_UI1":
                *(byte*)retval = (byte)v.Int64;
                return;
            case "VT_I4" or "VT_R4":
                *(int*)retval = (int)v.Int64;
                return;
            case "VT_R8" or "VT_DATE" or "VT_CY":
                Store8ByteRealOrCurrency(&v, returnType, retval);
                return;
            case "VT_I8":
                // An ADO_LONGPTR on Windows x64: an I4 result widens with its sign.
                *(long*)retval = (VarType)v.Vt == VarType.I4 ? (int)v.Int64 : v.Int64;
                return;
        }
        throw new InvalidOperationException($"no typed return rule for a scalar as {returnType}");
    }

    private static void Store(InterfaceDecl declaration, string returnType, OwnedVariant value, nint retval)
    {
        NativeVariant* v = value.Pointer;
        switch (returnType)
        {
            case "VT_VARIANT":
                value.TransferTo((NativeVariant*)retval);
                return;
            case "VT_BSTR":
                *(nint*)retval = value.TransferBstr();
                return;
            case "SAFEARRAY VT_UI1":
                *(nint*)retval = value.TransferSafeArray(VarType.UI1);
                return;
            case "VT_I2" or "VT_BOOL":
                *(short*)retval = (short)v->Int64;
                return;
            case "VT_UI1":
                *(byte*)retval = (byte)v->Int64;
                return;
            case "VT_I4" or "VT_R4":
                *(int*)retval = (int)v->Int64;
                return;
            case "VT_R8" or "VT_DATE" or "VT_CY":
                Store8ByteRealOrCurrency(v, returnType, retval);
                return;
            case "VT_I8":
                *(long*)retval = (VarType)v->Vt == VarType.I4 ? (int)v->Int64 : v->Int64;
                return;
        }
        if (IsObjectReturnType(returnType) && (VarType)v->Vt is VarType.Dispatch or VarType.Unknown)
        {
            StoreInterface(declaration, returnType, v->Pointer, retval);
            return;
        }
        throw new InvalidOperationException($"no typed return rule for {returnType}");
    }

    private static bool IsObjectReturnType(string returnType) =>
        returnType.StartsWith("PTR USERDEFINED ", StringComparison.Ordinal) || returnType is "VT_UNKNOWN" or "VT_DISPATCH";

    private static void Store8ByteRealOrCurrency(NativeVariant* v, string returnType, nint retval)
    {
        VarType targetVt = returnType switch
        {
            "VT_R8" => VarType.R8,
            "VT_DATE" => VarType.Date,
            _ => VarType.Currency,
        };
        if ((VarType)v->Vt == targetVt)
        {
            *(long*)retval = v->Int64;
            return;
        }
        using OwnedVariant? converted = OwnedVariant.ChangeType(v, targetVt, 1033u, 0, out _);
        if (converted is null)
        {
            throw new InvalidOperationException($"no typed return rule converting {(VarType)v->Vt} to {returnType}");
        }
        *(long*)retval = converted.Pointer->Int64;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<LibraryDecl, System.Collections.Concurrent.ConcurrentDictionary<string, InterfaceDecl?>> DeclaredReturns =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>The declared interface of a returned object (a coclass name stands for its default interface, or IUnknown/IDispatch), queried from <paramref name="unknown"/>.</summary>
    private static void StoreInterface(InterfaceDecl declaration, string returnType, nint unknown, nint retval)
    {
        if (unknown == 0)
        {
            *(nint*)retval = 0;
            return;
        }
        Guid iid;
        if (returnType == "VT_UNKNOWN")
        {
            iid = ComIids.IUnknown;
        }
        else if (returnType == "VT_DISPATCH")
        {
            iid = ComIids.IDispatch;
        }
        else
        {
            // Resolved once per declared return type in the declaring library, not per call (task hdw6).
            LibraryDecl library = DeclarationIndex.LibraryOf(declaration);
            InterfaceDecl? declared = DeclaredReturns.GetOrAdd(library, static _ => new(StringComparer.Ordinal))
                .GetOrAdd(returnType, static (t, l) => DeclarationIndex.Interface(l, t[16..]), library);
            iid = declared?.Iid ?? ComIids.IDispatch;
        }
        nint result = 0;
        int hr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)unknown)[0])(unknown, &iid, &result);
        *(nint*)retval = hr >= 0 ? result : 0;
    }
}