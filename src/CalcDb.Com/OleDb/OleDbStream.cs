using System.Runtime.InteropServices;
using CalcDb.Com.Com;
using CalcDb.Foundation;

namespace CalcDb.Com.OleDb;

/// <summary>
/// Independent COM <c>ISequentialStream</c> returned by <c>IRowset::GetData</c> for <c>DBTYPE_IUNKNOWN</c>
/// long-value bindings (II-14 §28; R-OLEDB-1 <c>OLE-STREAM</c>; <c>T-PLAT-57</c>).
/// Owns its materialized payload copy directly and NEVER borrows a live page pin across <c>GetData</c> return,
/// so it remains safely readable after rowset navigation, HROW release, transaction transition, or rowset release.
/// </summary>
internal sealed unsafe class OleDbSequentialStreamObject : ComObject
{
    private static readonly nint SequentialStreamVtable = BuildSequentialStreamVtable();

    private readonly byte[] _data;
    private int _position;

    private OleDbSequentialStreamObject(byte[] data)
        : base(SequentialStreamVtable)
    {
        try
        {
            _data = data;
        }
        catch
        {
            AbortConstruction();
            throw;
        }
    }

    public static int Create(byte[] data, in Guid requestedIid, nint* streamOut)
    {
        if (streamOut is null)
        {
            return HResults.E_POINTER;
        }
        *streamOut = 0;
        if (requestedIid != ComIids.IUnknown && requestedIid != OleDbIids.ISequentialStream)
        {
            return HResults.E_NOINTERFACE;
        }
        var obj = new OleDbSequentialStreamObject(data);
        return obj.Publish(requestedIid, streamOut);
    }

    protected override int HeadFor(in Guid iid) => iid == OleDbIids.ISequentialStream ? 0 : -1;

    private int ReadCore(byte* pv, uint cb, uint* pcbRead)
    {
        if (pcbRead is not null)
        {
            *pcbRead = 0;
        }
        if (pv is null && cb > 0)
        {
            return OleDbHResults.STG_E_INVALIDPOINTER;
        }
        if (cb == 0)
        {
            return HResults.S_OK;
        }

        int remaining = _data.Length - _position;
        if (remaining <= 0)
        {
            return OleDbHResults.S_FALSE;
        }

        int toRead = (int)Math.Min((uint)remaining, cb);
        _data.AsSpan(_position, toRead).CopyTo(new Span<byte>(pv, toRead));
        _position += toRead;

        if (pcbRead is not null)
        {
            *pcbRead = (uint)toRead;
        }
        return (uint)toRead == cb ? HResults.S_OK : OleDbHResults.S_FALSE;
    }

    private static nint BuildSequentialStreamVtable()
    {
        nint* table = (nint*)NativeMemory.AllocZeroed(5, (nuint)sizeof(nint));
        table[0] = DualEntries.QueryInterfaceEntry;
        table[1] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.AddRef;
        table[2] = (nint)(delegate* unmanaged<nint, uint>)&DualEntries.Release;
        table[3] = (nint)(delegate* unmanaged<nint, byte*, uint, uint*, int>)&ReadEntry;
        table[4] = (nint)(delegate* unmanaged<nint, byte*, uint, uint*, int>)&WriteEntry;
        return (nint)table;
    }

    [UnmanagedCallersOnly]
    private static int ReadEntry(nint self, byte* pv, uint cb, uint* pcbRead)
    {
        try
        {
            return Recover<OleDbSequentialStreamObject>(self).ReadCore(pv, cb, pcbRead);
        }
        catch (Exception)
        {
            if (pcbRead is not null) *pcbRead = 0;
            return OleDbHResults.STG_E_READFAULT;
        }
    }

    [UnmanagedCallersOnly]
    private static int WriteEntry(nint self, byte* pv, uint cb, uint* pcbWritten)
    {
        _ = self;
        _ = pv;
        _ = cb;
        if (pcbWritten is not null) *pcbWritten = 0;
        return OleDbHResults.STG_E_ACCESSDENIED;
    }
}

/// <summary>
/// Latch-free deferred consumer of caller-supplied COM <c>ISequentialStream</c> input values
/// (II-14 §28; R-OLEDB-1 <c>OLE-STREAM</c>; <c>T-PLAT-54/57</c>).
/// Retains the stream interface via <c>QueryInterface</c>, reads bounded chunks strictly outside engine latches,
/// and releases in <c>finally</c> so mid-stream failures never leak interfaces or corrupt database state.
/// </summary>
internal static unsafe class OleDbStreamReader
{
    private const int ChunkBytes = 8192;
    private const int MaxStreamBytes = 64 * 1024 * 1024; // 64 MiB defensive cap

    public static bool TryReadAll(
        nint punkStream,
        ulong? maxLengthHint,
        out byte[] bytes,
        out int failureHr,
        out string? failureDetail)
    {
        bytes = [];
        failureHr = HResults.S_OK;
        failureDetail = null;

        if (punkStream == 0)
        {
            failureHr = OleDbHResults.DB_E_CANTCONVERTVALUE;
            failureDetail = "Input ISequentialStream pointer is null.";
            return false;
        }

        // Retain ISequentialStream via QueryInterface (which AddRefs the returned interface).
        Guid seqIid = OleDbIids.ISequentialStream;
        nint seqStream = 0;
        int qiHr = ((delegate* unmanaged<nint, Guid*, nint*, int>)(*(nint**)punkStream)[0])(punkStream, &seqIid, &seqStream);
        if (qiHr < 0 || seqStream == 0)
        {
            failureHr = qiHr < 0 ? qiHr : HResults.E_NOINTERFACE;
            failureDetail = $"Input storage object does not implement ISequentialStream (0x{failureHr:X8}).";
            return false;
        }

        try
        {
            using var ms = new MemoryStream();
            byte[] chunk = new byte[ChunkBytes];
            ulong remainingHint = maxLengthHint ?? ulong.MaxValue;

            while (remainingHint > 0)
            {
                uint request = (uint)Math.Min((ulong)chunk.Length, remainingHint);
                uint read = 0;
                int hr;
                fixed (byte* pChunk = chunk)
                {
                    hr = ((delegate* unmanaged<nint, byte*, uint, uint*, int>)(*(nint**)seqStream)[3])(seqStream, pChunk, request, &read);
                }

                if (hr < 0)
                {
                    failureHr = hr;
                    failureDetail = $"Input ISequentialStream::Read failed with HRESULT 0x{hr:X8} after {ms.Length} byte(s).";
                    return false;
                }

                if (read > request)
                {
                    failureHr = OleDbHResults.STG_E_READFAULT;
                    failureDetail = $"Input ISequentialStream::Read reported {read} bytes for a {request}-byte buffer.";
                    return false;
                }

                if (read > 0)
                {
                    if (ms.Length + read > MaxStreamBytes)
                    {
                        failureHr = OleDbHResults.DB_E_CANTCONVERTVALUE;
                        failureDetail = $"Input ISequentialStream exceeded maximum buffered size ({MaxStreamBytes} bytes).";
                        return false;
                    }
                    ms.Write(chunk, 0, (int)read);
                    if (remainingHint != ulong.MaxValue)
                    {
                        remainingHint -= read;
                    }
                }

                // S_FALSE or zero bytes read signals EOF per COM ISequentialStream contract.
                if (hr == OleDbHResults.S_FALSE || read == 0)
                {
                    break;
                }
            }

            bytes = ms.ToArray();
            return true;
        }
        finally
        {
            ((delegate* unmanaged<nint, uint>)(*(nint**)seqStream)[2])(seqStream);
        }
    }
}
