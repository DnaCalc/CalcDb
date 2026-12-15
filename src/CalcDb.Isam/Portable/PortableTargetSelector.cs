using CalcDb.Foundation;
using CalcDb.Storage.Browser;
using CalcDb.Values.Portable;

namespace CalcDb.Isam.Portable;

/// <summary>
/// Explicit target instantiation selector for <c>W-08/portable-caller</c> (<c>69q3</c>, <c>II-16 §24</c> p.545 &amp; p.757–758).
/// </summary>
public enum PortableCallerTargetKind
{
    /// <summary>
    /// Browser target (<c>Wasm32Browser</c> / <c>wasm32-ilp32</c>) instantiated over <c>W-02/portable-domain</c>,
    /// <c>W-02/portable-services</c>, and <c>W-04/browser-reader-cursor</c>.
    /// </summary>
    BrowserWasm32,

    /// <summary>
    /// Generic native non-Windows selector (<c>PortableNativeLp64</c>): explicitly refused until an actual qualified
    /// native non-Windows storage/pager/value/reader realization is expanded and checked (<c>II-16 §24</c> p.545 &amp; p.758).
    /// </summary>
    NativeNonWindowsLp64,
}

/// <summary>
/// Honest constructed-model provenance for <c>W-08/portable-caller</c>: never claims observed live <c>wasm32</c> or
/// non-Windows <c>CalcVBA</c> runtime execution (<c>R-WASM-1</c>, <c>I-FOUNDATION-1</c>, <c>I-HOST-1</c>, <c>T-INT-56/57</c>).
/// </summary>
public sealed record PortableCallerProvenance
{
    public required PortableCallerTargetKind TargetKind { get; init; }
    public required TargetDeclaration TargetDeclaration { get; init; }
    public required BrowserVerificationOrigin VerificationOrigin { get; init; }

    /// <summary><c>false</c> for constructed-model browser runs; never claims live wasm32 browser execution.</summary>
    public required bool IsObservedBrowserRuntime { get; init; }

    /// <summary><c>false</c> for constructed-model portable-provider runs; never claims live CalcVBA observation.</summary>
    public required bool IsObservedPortableRuntime { get; init; }

    public required string ScopeNote { get; init; }

    public static PortableCallerProvenance BrowserConstructedModel(string? scopeNote = null) => new()
    {
        TargetKind = PortableCallerTargetKind.BrowserWasm32,
        TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
        VerificationOrigin = BrowserVerificationOrigin.ConstructedModel,
        IsObservedBrowserRuntime = false,
        IsObservedPortableRuntime = false,
        ScopeNote = scopeNote ??
            "Constructed-model browser target of W-08/portable-caller (69q3) over W-02/portable-domain, W-02/portable-services, and W-04/browser-reader-cursor; pending live wasm32 CalcVBA R-WASM-1 / I-FOUNDATION-1 / I-HOST-1 observation.",
    };
}

/// <summary>Outcome of validating a <c>W-08/portable-caller</c> target selection or active deployment binding.</summary>
public sealed record PortableTargetQualificationResult(
    bool IsAdmitted,
    PortableCallerProvenance? Provenance,
    string? RefusalCode,
    string Detail);

/// <summary>
/// Enforces <c>II-16 §24</c> p.545 &amp; p.757–758 target-selection rules for <c>W-08/portable-caller</c> (<c>69q3</c>):
/// admits only the explicitly realized browser target (<c>Wasm32Browser</c> / <c>Wasm32Ilp32</c> over
/// <c>W-04/browser-reader-cursor</c>) and refuses the generic native non-Windows selector (<c>PortableNativeLp64</c>)
/// and Windows x64 lane by named refusal codes.
/// </summary>
public static class PortableTargetSelector
{
    public const string NativeNonWindowsRefusalCode = "NotModelled.PortableNativeNonWindowsTarget";
    public const string WindowsLaneRefusalCode = "NotModelled.WindowsTargetRequiresNativeComLane";

    /// <summary>
    /// Validates a requested <see cref="DeploymentTargetKind"/> and <see cref="TargetDeclaration"/> pair.
    /// Explicitly refuses <see cref="DeploymentTargetKind.PortableNativeNonWindows"/> (<c>II-16 §24</c> p.545 &amp; p.758)
    /// and <see cref="DeploymentTargetKind.WindowsX64"/>.
    /// </summary>
    public static PortableTargetQualificationResult SelectTarget(
        DeploymentTargetKind deploymentTarget,
        TargetDeclaration? actualTarget = null)
    {
        switch (deploymentTarget)
        {
            case DeploymentTargetKind.Wasm32Browser:
            {
                TargetDeclaration target = actualTarget ?? TargetDeclarations.Wasm32Ilp32;
                TargetCompatibilityResult compat = TargetDeclarationValidator.ValidateCompatibility(
                    TargetDeclarations.Wasm32Ilp32,
                    target);
                if (!compat.IsCompatible)
                {
                    TargetDeclarationMismatch first = compat.Mismatches[0];
                    return new PortableTargetQualificationResult(
                        false,
                        null,
                        "PortableTarget.WasmAbiMismatch",
                        $"Browser target requires wasm32-ilp32 declaration compatibility ({first.Field}: expected '{first.Expected}', actual '{first.Actual}').");
                }

                return new PortableTargetQualificationResult(
                    true,
                    PortableCallerProvenance.BrowserConstructedModel(),
                    null,
                    "Browser target W-08/portable-caller (Wasm32Browser / wasm32-ilp32) admitted over W-02/portable-domain + W-02/portable-services + W-04/browser-reader-cursor (IsObservedBrowserRuntime=false, IsObservedPortableRuntime=false).");
            }

            case DeploymentTargetKind.PortableNativeNonWindows:
                return new PortableTargetQualificationResult(
                    false,
                    null,
                    NativeNonWindowsRefusalCode,
                    "II-16 §24 p.545 & p.758: generic native non-Windows selector (PortableNativeLp64) is refused until expanded into an explicitly qualified native storage/pager/value/reader realization; browser storage is not a substitute.");

            case DeploymentTargetKind.WindowsX64:
                return new PortableTargetQualificationResult(
                    false,
                    null,
                    WindowsLaneRefusalCode,
                    "Windows x64 uses the native CalcDb.Com lane (W-08/factory-host-core & W-08/native-read), not W-08/portable-caller.");

            default:
                return new PortableTargetQualificationResult(
                    false,
                    null,
                    "NotModelled.UnknownPortableTarget",
                    $"Unknown deployment target '{deploymentTarget}'.");
        }
    }

    /// <summary>Validates a <see cref="PortableCallerTargetKind"/> selector directly.</summary>
    public static PortableTargetQualificationResult SelectTarget(
        PortableCallerTargetKind targetKind,
        TargetDeclaration? actualTarget = null) => targetKind switch
    {
        PortableCallerTargetKind.BrowserWasm32 => SelectTarget(DeploymentTargetKind.Wasm32Browser, actualTarget),
        PortableCallerTargetKind.NativeNonWindowsLp64 => SelectTarget(DeploymentTargetKind.PortableNativeNonWindows, actualTarget),
        _ => new PortableTargetQualificationResult(
            false,
            null,
            "NotModelled.UnknownPortableTarget",
            $"Unknown portable caller target kind '{targetKind}'."),
    };

    /// <summary>
    /// Validates an <see cref="ActiveDeploymentBinding"/> for the browser target of <c>W-08/portable-caller</c>,
    /// including <see cref="ExecutionModelPolicy"/>, <see cref="StorageOperationKind.PositionedRead"/>, and
    /// domain completeness (<c>F-158</c>, <c>F-160</c>, <c>T-PLAT-01/02</c>).
    /// </summary>
    public static PortableTargetQualificationResult ValidateBrowserBinding(ActiveDeploymentBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);

        PortableTargetQualificationResult targetCheck = SelectTarget(binding.TargetKind, binding.TargetDeclaration);
        if (!targetCheck.IsAdmitted)
        {
            return targetCheck;
        }

        if (!binding.HostBinding.IsValid || !binding.ProgramGeneration.IsValid ||
            !binding.MemoryDomain.IsValid || !binding.CallDomain.IsValid ||
            !binding.RuntimeOwner.IsValid || !binding.Allocators.IsComplete)
        {
            return new PortableTargetQualificationResult(
                false,
                null,
                "PortableTarget.IncompleteDeploymentBinding",
                "ActiveDeploymentBinding requires valid HostBinding, ProgramGeneration, MemoryDomain, CallDomain, RuntimeOwner, and complete Allocators (F-158).");
        }

        ExecutionPolicyValidationResult execCheck = ExecutionModelPolicy.ValidateProfile(
            binding.ExecutionProfile,
            binding.StorageProfile);
        if (!execCheck.IsAdmitted)
        {
            return new PortableTargetQualificationResult(
                false,
                null,
                execCheck.RefusalCode ?? "PortableTarget.ExecutionPolicyRefused",
                execCheck.Detail);
        }

        StorageOperationAdmission readCheck = binding.StorageProfile.EvaluateOperation(StorageOperationKind.PositionedRead);
        if (!readCheck.IsAdmitted)
        {
            return new PortableTargetQualificationResult(
                false,
                null,
                readCheck.RefusalReason ?? "PortableTarget.PositionedReadRefused",
                readCheck.Detail);
        }

        return targetCheck;
    }

    /// <summary>
    /// Validates that a <see cref="PortableServiceProvenance"/> is honest (constructed-model or matching target) and
    /// compatible with <see cref="TargetDeclarations.Wasm32Ilp32"/>.
    /// </summary>
    public static PortableTargetQualificationResult ValidateServiceProvenance(PortableServiceProvenance provenance)
    {
        ArgumentNullException.ThrowIfNull(provenance);
        return SelectTarget(DeploymentTargetKind.Wasm32Browser, provenance.TargetDeclaration);
    }
}
