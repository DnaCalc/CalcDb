using System.Runtime.InteropServices;

namespace CalcDb.Com.Com;

/// <summary>
/// The native CalcDb.dll that contains this code (II-13 §16, the deployment image): an export's address names it. Under
/// a managed host the export is a runtime stub in no CalcDb.dll, and there is no such module.
/// </summary>
public static unsafe partial class NativeModule
{
    private const int InitialBufferChars = 1024;
    private static readonly Lock Gate = new();
    private static bool _resolved;
    private static string? _file;

    /// <summary>The full path of the loaded CalcDb.dll, or null under a managed host.</summary>
    public static string? File
    {
        get
        {
            if (Volatile.Read(ref _resolved))
            {
                return _file;
            }
            lock (Gate)
            {
                if (!_resolved)
                {
                    _file = Find();
                    Volatile.Write(ref _resolved, true);
                }
                return _file;
            }
        }
    }

    internal static bool IsCalcDbModulePath(string? path) =>
        !string.IsNullOrEmpty(path) && string.Equals(Path.GetFileName(path), "CalcDb.dll", StringComparison.OrdinalIgnoreCase);

    internal static bool TryResolveModuleFromAddress(nint address, out string? filePath, out int win32Error)
    {
        filePath = null;
        win32Error = 0;
        if (address == 0)
        {
            return false;
        }

        nint module = 0;
        if (!GetModuleHandleExW(6 /* FROM_ADDRESS | UNCHANGED_REFCOUNT */, address, &module) || module == 0)
        {
            win32Error = Marshal.GetLastPInvokeError();
            return false;
        }

        char* stackBuffer = stackalloc char[InitialBufferChars];
        uint length = GetModuleFileNameW(module, stackBuffer, InitialBufferChars);
        if (length == 0)
        {
            win32Error = Marshal.GetLastPInvokeError();
            return false;
        }
        if (length < InitialBufferChars)
        {
            filePath = new string(stackBuffer, 0, (int)length);
            return true;
        }

        // Path exceeded stack buffer: grow up to 32k rather than silently returning a truncated or empty path.
        int cap = 32768;
        char[] heapBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(cap);
        try
        {
            fixed (char* pHeap = heapBuffer)
            {
                length = GetModuleFileNameW(module, pHeap, (uint)cap);
                if (length == 0 || length >= cap)
                {
                    win32Error = Marshal.GetLastPInvokeError();
                    return false;
                }
                filePath = new string(pHeap, 0, (int)length);
                return true;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(heapBuffer);
        }
    }

    private static string? Find()
    {
        nint inModule = DualEntries.QueryInterfaceEntry;
        return TryResolveModuleFromAddress(inModule, out string? file, out _) && IsCalcDbModulePath(file) ? file : null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleExW(uint flags, nint address, nint* module);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetModuleFileNameW(nint module, char* buffer, uint size);
}
