using System.Runtime.InteropServices;
using CalcDb.Com.Com;

namespace CalcDb.Com.Host;

/// <summary>
/// The bootstrap offer, contract 1.0 (I-HOST-1 HOST-ABI): fixed-width fields only. The 16-byte header (size, version,
/// target ABI) is validated before anything after it is read; a later minor version may be longer, and only this
/// prefix is read.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct BootstrapOffer
{
    public uint Size;
    public ushort Major;
    public ushort Minor;
    public uint TargetAbi;
    public uint Reserved;
    public ulong HostIncarnation;
    public ulong OfferedCapabilities;
    public ulong RequiredCapabilities;
}

/// <summary>The bootstrap result; CalcDb writes only the fields that fit the caller's declared size.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct BootstrapResult
{
    public uint Size;
    public ushort Major;
    public ushort Minor;
    public ulong BindingIdentity;
    public ulong GrantedCapabilities;
}

/// <summary>
/// The process host anchor (I-HOST-1 HOST-BOOT): the host loads and pins the module, bootstraps outside DllMain, and
/// only then are compatibility identities served. The binding is built completely before it is published; nothing
/// foreign runs under the gate.
/// </summary>
internal static unsafe class HostAnchor
{
    public const ushort ContractMajor = HostBootstrapSpec.ContractMajor;
    public const ushort ContractMinor = HostBootstrapSpec.ContractMinor;

    /// <summary>The Windows x64 target (W-02/target-declarations, TargetDeclarations.WindowsX64).</summary>
    public const uint WindowsX64 = HostBootstrapSpec.WindowsX64;

    /// <summary>Capabilities this build can honour when a host requires them: none yet.</summary>
    public const ulong KnownCapabilities = 0;

    private static readonly Lock Gate = new();
    private static ulong _nextIdentity = 1;
    private static HostBinding? _active;
    private static HostBinding? _standalone;
    private static HostLifecycle _state = HostLifecycle.Absent;

    public static HostLifecycle State
    {
        get
        {
            lock (Gate)
            {
                return _state;
            }
        }
    }

    /// <summary>The Active binding, or null when the anchor is Absent or Stopping.</summary>
    public static HostBinding? Active
    {
        get
        {
            lock (Gate)
            {
                return _state == HostLifecycle.Active ? _active : null;
            }
        }
    }

    /// <summary>The explicit standalone binding of CalcDb's own class identities, with default configuration.</summary>
    public static HostBinding Standalone
    {
        get
        {
            lock (Gate)
            {
                return _standalone ??= new HostBinding(_nextIdentity++, true, 0, ContractMajor, ContractMinor, WindowsX64, 0);
            }
        }
    }

    public static int Bootstrap(BootstrapOffer* offer, BootstrapResult* result)
    {
        if (offer is null || result is null)
        {
            return HResults.E_POINTER;
        }
        uint size = offer->Size;
        uint resultSize = result->Size;
        if (size < HostBootstrapSpec.HeaderBytes || resultSize < 8)
        {
            return HostResults.HeaderTooSmall;
        }
        if (offer->Major != ContractMajor)
        {
            return HostResults.MajorMismatch;
        }
        if (offer->TargetAbi != WindowsX64)
        {
            return HostResults.TargetAbiMismatch;
        }
        if (size < (uint)sizeof(BootstrapOffer))
        {
            return HostResults.TailMissing;
        }
        BootstrapOffer prefix = *offer; // exactly the 1.0 prefix, whatever a newer minor appends
        if ((prefix.RequiredCapabilities & ~KnownCapabilities) != 0)
        {
            return HostResults.MissingCapability;
        }
        HostBinding binding;
        lock (Gate)
        {
            if (_state == HostLifecycle.Active)
            {
                return HostResults.AlreadyBound;
            }
            if (_state == HostLifecycle.Preparing)
            {
                return HostResults.AlreadyPreparing;
            }
            if (_state is HostLifecycle.Stopping or HostLifecycle.Settling or HostLifecycle.Residual or HostLifecycle.Detached)
            {
                return HostResults.HostStopping;
            }
            binding = new HostBinding(_nextIdentity++, false, prefix.HostIncarnation, prefix.Major, Math.Min(prefix.Minor, ContractMinor), WindowsX64, prefix.OfferedCapabilities & KnownCapabilities);
            _active = binding;
            _state = HostLifecycle.Active;
        }
        BootstrapResult answer = new() { Size = resultSize, Major = ContractMajor, Minor = ContractMinor, BindingIdentity = binding.Identity, GrantedCapabilities = binding.Capabilities };
        uint writable = Math.Min(resultSize, (uint)sizeof(BootstrapResult));
        Buffer.MemoryCopy(&answer, result, writable, writable);
        return HResults.S_OK;
    }

    /// <summary>Begin shutdown: new compatibility creation stops; issued factories and objects keep their captured binding.</summary>
    public static int Shutdown(ulong bindingIdentity)
    {
        lock (Gate)
        {
            if (_state != HostLifecycle.Active || _active?.Identity != bindingIdentity)
            {
                return HostResults.NotTheActiveBinding;
            }
            _state = HostLifecycle.Stopping;
            return HResults.S_OK;
        }
    }
}