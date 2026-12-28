using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CalcDb.Com.Ado;

/// <summary>
/// Lightweight Win32 <c>HWND_MESSAGE</c> dispatcher for STA-marshaled ADO async completion events
/// (<c>ConnectComplete(7)</c>, <c>ExecuteComplete(5)</c>, <c>FetchProgress(18)</c>, <c>FetchComplete(19)</c>;
/// <c>W-09/async-operation-semantics</c>, <c>P0.3</c>, <c>evidence/r-ado-async-pumped/</c>).
/// <para>
/// Created lazily on the owning STA thread only when an async operation starts with advised event sinks,
/// and destroyed deterministically on <c>Close()</c> / <c>OnFinalRelease()</c> with zero delegate marshalling
/// (NativeAOT-safe <see cref="UnmanagedCallersOnlyAttribute"/> <c>WndProc</c>).
/// </para>
/// </summary>
internal sealed unsafe partial class StaEventDispatcher : IDisposable
{
    private static readonly string WindowClassName = $"CalcDbAdoStaEventWindow_{Guid.NewGuid():N}";
    private static readonly nint HwndMessage = (nint)(-3);
    private const uint WmNcDestroy = 0x0082;
    private const uint WmApp = 0x8000;
    private const uint WmAppProbe = WmApp + 0;
    private const uint WmAppDispatch = WmApp + 1;
    private const uint WmAppDestroy = WmApp + 2;
    private const uint GetModuleHandleExFlagUnchangedRefcount = 0x00000002;
    private const uint GetModuleHandleExFlagFromAddress = 0x00000004;
    private const int ErrorClassAlreadyExists = 1410;

    private static readonly Lock ClassRegistrationGate = new();
    private static bool s_classRegistered;
    private static nint s_moduleInstance;
    private static readonly ConcurrentDictionary<nint, StaEventDispatcher> s_instances = new();

    private readonly Lock _hwndGate = new();
    private readonly nint _hwnd;
    private readonly uint _owningThreadId;
    private readonly ConcurrentQueue<Action> _queue = new();
    private int _hasPumpedMessages;
    private int _disposed;

    private StaEventDispatcher(nint hwnd, uint owningThreadId)
    {
        _hwnd = hwnd;
        _owningThreadId = owningThreadId;
    }

    /// <summary>
    /// True once the owning STA thread has pumped at least one Win32 message through this dispatcher's window
    /// (distinguishing Controls 2 &amp; 3 pumping STAs from Control 1 non-pumping STAs in <c>evidence/r-ado-async-pumped/</c>).
    /// </summary>
    public bool HasPumpedMessages => Volatile.Read(ref _hasPumpedMessages) != 0;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Number of live hidden dispatcher windows currently registered in this process (for leak tests).</summary>
    internal static int ActiveWindowCountForTest => s_instances.Count;

    /// <summary>
    /// Create a message-only dispatcher window bound to the current Windows thread, or <see langword="null"/>
    /// on non-Windows platforms or if window creation fails.
    /// </summary>
    public static StaEventDispatcher? TryCreateForCurrentThread()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        if (!EnsureWindowClassRegistered(out nint hInstance))
        {
            return null;
        }
        nint hwnd = CreateWindowExW(
            dwExStyle: 0,
            lpClassName: WindowClassName,
            lpWindowName: null,
            dwStyle: 0,
            x: 0,
            y: 0,
            nWidth: 0,
            nHeight: 0,
            hWndParent: HwndMessage,
            hMenu: 0,
            hInstance: hInstance,
            lpParam: 0);
        if (hwnd == 0)
        {
            return null;
        }
        var dispatcher = new StaEventDispatcher(hwnd, GetCurrentThreadId());
        s_instances[hwnd] = dispatcher;
        // Post a harmless probe message: on a pumping STA it flips HasPumpedMessages on the first pump cycle;
        // on a non-pumping STA (Control 1) it never dispatches and leaves HasPumpedMessages == false.
        _ = PostMessageW(hwnd, WmAppProbe, 0, 0);
        return dispatcher;
    }

    /// <summary>Enqueue <paramref name="callback"/> for execution on the owning STA thread when messages are pumped.</summary>
    public bool Post(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_hwndGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }
            _queue.Enqueue(callback);
            return PostMessageW(_hwnd, WmAppDispatch, 0, 0);
        }
    }

    public void Dispose()
    {
        lock (_hwndGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            ClearQueue();
            s_instances.TryRemove(_hwnd, out _);
            if (GetCurrentThreadId() == _owningThreadId)
            {
                _ = DestroyWindow(_hwnd);
            }
            else
            {
                _ = PostMessageW(_hwnd, WmAppDestroy, 0, 0);
            }
        }
    }

    private void ClearQueue()
    {
        while (_queue.TryDequeue(out _))
        {
        }
    }

    private void DrainQueue()
    {
        while (Volatile.Read(ref _disposed) == 0 && _queue.TryDequeue(out Action? callback))
        {
            try
            {
                callback();
            }
            catch
            {
                // WndProc runs across [UnmanagedCallersOnly] user32.dll boundary and must never throw.
            }
        }
    }

    private static bool EnsureWindowClassRegistered(out nint hInstance)
    {
        if (Volatile.Read(ref s_classRegistered))
        {
            hInstance = Volatile.Read(ref s_moduleInstance);
            return true;
        }
        lock (ClassRegistrationGate)
        {
            if (s_classRegistered)
            {
                hInstance = s_moduleInstance;
                return true;
            }
            // Resolve this module's own HMODULE (never colliding with host EXE or SxS copies of CalcDb.dll).
            nint wndProcAddr = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&WndProc;
            if (!GetModuleHandleExW(
                    GetModuleHandleExFlagFromAddress | GetModuleHandleExFlagUnchangedRefcount,
                    wndProcAddr,
                    out hInstance)
                || hInstance == 0)
            {
                hInstance = GetModuleHandleW(0);
            }
            fixed (char* classNamePtr = WindowClassName)
            {
                var wc = new WndClassExW
                {
                    cbSize = (uint)sizeof(WndClassExW),
                    lpfnWndProc = &WndProc,
                    hInstance = hInstance,
                    lpszClassName = classNamePtr,
                };
                ushort atom = RegisterClassExW(&wc);
                if (atom != 0 || Marshal.GetLastPInvokeError() == ErrorClassAlreadyExists)
                {
                    s_moduleInstance = hInstance;
                    Volatile.Write(ref s_classRegistered, true);
                    return true;
                }
            }
            return false;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WmAppDestroy)
        {
            _ = DestroyWindow(hwnd);
            return 0;
        }
        if (msg == WmNcDestroy)
        {
            s_instances.TryRemove(hwnd, out _);
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }
        if (msg == WmAppProbe)
        {
            if (s_instances.TryGetValue(hwnd, out StaEventDispatcher? probeTarget))
            {
                Volatile.Write(ref probeTarget._hasPumpedMessages, 1);
            }
            return 0;
        }
        if (msg == WmAppDispatch)
        {
            if (s_instances.TryGetValue(hwnd, out StaEventDispatcher? target))
            {
                Volatile.Write(ref target._hasPumpedMessages, 1);
                target.DrainQueue();
            }
            return 0;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public nint hIconSm;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")]
    private static partial nint GetModuleHandleW(nint lpModuleName);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleExW(uint dwFlags, nint lpModuleName, out nint phModule);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)]
    private static partial ushort RegisterClassExW(WndClassExW* lpwcx);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string? lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hWnd);
}
