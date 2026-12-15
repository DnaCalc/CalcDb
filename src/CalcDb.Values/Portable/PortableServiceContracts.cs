using System.Diagnostics.CodeAnalysis;
using CalcDb.Foundation;

namespace CalcDb.Values.Portable;

/// <summary>
/// Explicit 32-bit Automation/COM HRESULT codes and well-known DISPIDs used by the portable service layer
/// (W-02/portable-services; II-13 §§6–14, F-142). No Windows runtime dependency is required.
/// </summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Platform Automation/COM names.")]
public static class PortableHResults
{
    public const int S_OK = 0;
    public const int S_FALSE = 1;

    public const int E_NOTIMPL = unchecked((int)0x80004001);
    public const int E_NOINTERFACE = unchecked((int)0x80004002);
    public const int E_POINTER = unchecked((int)0x80004003);
    public const int E_FAIL = unchecked((int)0x80004005);
    public const int E_UNEXPECTED = unchecked((int)0x8000FFFF);
    public const int E_OUTOFMEMORY = unchecked((int)0x8007000E);
    public const int E_INVALIDARG = unchecked((int)0x80070057);

    public const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);
    public const int CLASS_E_CLASSNOTAVAILABLE = unchecked((int)0x80040111);

    public const int CONNECT_E_NOCONNECTION = unchecked((int)0x80040200);
    public const int CONNECT_E_ADVISELIMIT = unchecked((int)0x80040201);
    public const int CONNECT_E_CANNOTCONNECT = unchecked((int)0x80040202);

    public const int DISP_E_UNKNOWNINTERFACE = unchecked((int)0x80020001);
    public const int DISP_E_MEMBERNOTFOUND = unchecked((int)0x80020003);
    public const int DISP_E_PARAMNOTFOUND = unchecked((int)0x80020004);
    public const int DISP_E_TYPEMISMATCH = unchecked((int)0x80020005);
    public const int DISP_E_UNKNOWNNAME = unchecked((int)0x80020006);
    public const int DISP_E_NONAMEDARGS = unchecked((int)0x80020007);
    public const int DISP_E_BADVARTYPE = unchecked((int)0x80020008);
    public const int DISP_E_EXCEPTION = unchecked((int)0x80020009);
    public const int DISP_E_OVERFLOW = unchecked((int)0x8002000A);
    public const int DISP_E_BADINDEX = unchecked((int)0x8002000B);
    public const int DISP_E_ARRAYISLOCKED = unchecked((int)0x8002000D);
    public const int DISP_E_BADPARAMCOUNT = unchecked((int)0x8002000E);
    public const int DISP_E_PARAMNOTOPTIONAL = unchecked((int)0x8002000F);

    public const int TYPE_E_ELEMENTNOTFOUND = unchecked((int)0x8002802B);

    public const int DISPID_VALUE = 0;
    public const int DISPID_UNKNOWN = -1;
    public const int DISPID_PROPERTYPUT = -3;
    public const int DISPID_NEWENUM = -4;

    /// <summary>Standard <c>IID_IUnknown</c> (<c>00000000-0000-0000-C000-000000000046</c>).</summary>
    public static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");

    /// <summary>Standard <c>IID_IDispatch</c> (<c>00020400-0000-0000-C000-000000000046</c>).</summary>
    public static readonly Guid IidIDispatch = new("00020400-0000-0000-C000-000000000046");
}

/// <summary>
/// Honest provenance attached to every portable service instance (W-02/portable-services; II-13 §33, II-14 §1).
/// Constructed-model / portable-provider instances always carry <see cref="IsObservedPortableRuntime"/> = <c>false</c>
/// so unit tests never claim live <c>wasm32</c> or non-Windows <c>CalcVBA</c> <c>I-FOUNDATION-1</c>/<c>I-HOST-1</c> qualification.
/// </summary>
public sealed record PortableServiceProvenance
{
    public required TargetDeclaration TargetDeclaration { get; init; }

    /// <summary>
    /// <c>false</c> for constructed-model / in-process portable-provider instances; becomes <c>true</c> only when
    /// backed by an actually observed live <c>wasm32</c> or non-Windows native <c>CalcVBA</c> runtime (<c>I-FOUNDATION-1</c>, <c>T-INT-56/57</c>).
    /// </summary>
    public required bool IsObservedPortableRuntime { get; init; }

    public required string ScopeDescription { get; init; }

    public static PortableServiceProvenance ConstructedModel(TargetDeclaration target, string? scopeNote = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new PortableServiceProvenance
        {
            TargetDeclaration = target,
            IsObservedPortableRuntime = false,
            ScopeDescription = scopeNote ??
                $"Constructed-model portable Automation services for target '{target.Target}' (W-02/portable-services; pending live CalcVBA I-FOUNDATION-1/I-HOST-1 observation).",
        };
    }
}

/// <summary>Typed failure detail returned by portable services without throwing across ABI boundaries.</summary>
public sealed record PortableServiceFailure(
    int HResult,
    string Code,
    string Message,
    int? ArgErr = null,
    DomainTransferRefusal? DomainRefusal = null,
    string? Source = null,
    string? HelpFile = null,
    uint HelpContext = 0);

/// <summary>Outcome of one portable service operation.</summary>
public readonly record struct PortableServiceResult<T>(
    int HResult,
    T? Value,
    PortableServiceFailure? Failure)
{
    public bool Succeeded => HResult >= 0 && Failure is null;
}

/// <summary>Factory helpers for <see cref="PortableServiceResult{T}"/>.</summary>
public static class PortableServiceResult
{
    public static PortableServiceResult<T> Ok<T>(T value, int hresult = PortableHResults.S_OK) =>
        new(hresult, value, null);

    public static PortableServiceResult<T> Fail<T>(
        int hresult,
        string code,
        string message,
        int? argErr = null,
        DomainTransferRefusal? domainRefusal = null,
        string? source = null,
        string? helpFile = null,
        uint helpContext = 0) =>
        new(hresult, default, new PortableServiceFailure(hresult, code, message, argErr, domainRefusal, source, helpFile, helpContext));

    public static PortableServiceResult<T> Fail<T>(PortableServiceFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return new(failure.HResult, default, failure);
    }
}
