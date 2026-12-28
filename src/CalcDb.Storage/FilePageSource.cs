namespace CalcDb.Storage;

/// <summary>
/// Live, thread-safe maximum file-extent policy shared between a session and its <see cref="FilePageSource"/>
/// (Book v1.2 Extension Addendum A-04 §§6.2, 6.6, <c>W-13/large-file-com-and-lock</c>), allowing a session to start
/// at ACE's standard <c>524,287</c>-page ceiling (<c>2,147,479,552</c> B) and widen cleanly to <c>64 GiB</c> upon
/// <c>LargeCapable -&gt; LargeActive</c> sealing or peer-seal detection without replacing the <see cref="PageCache"/>.
/// </summary>
public sealed class FileExtentPolicy
{
    private long _maxExtentBytes;

    public FileExtentPolicy(ulong initialMaxExtentBytes)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(initialMaxExtentBytes, (ulong)long.MaxValue);
        _maxExtentBytes = (long)initialMaxExtentBytes;
    }

    public ulong CurrentMaxExtentBytes
    {
        get => (ulong)Volatile.Read(ref _maxExtentBytes);
        set
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, (ulong)long.MaxValue);
            Volatile.Write(ref _maxExtentBytes, (long)value);
        }
    }
}

/// <summary>
/// The native page source of W-03/read-cache: the common cache algorithms instantiated over a positioned file
/// (II-03 §4.1). Each load checks that the image belongs to this file incarnation (a wrong incarnation never enters the
/// cache, T-LOCK-05), computes the page range under the profile's bounds, checks it against the extent its permit
/// observes, and reads the full page through <see cref="PageReads.ReadFullPage"/>. A short page is a failed load, never
/// a zero-filled frame.
/// </summary>
public sealed class FilePageSource : IPageSource
{
    private readonly IPositionedFile _file;
    private readonly uint _pageSize;
    private readonly ulong _maximumPageNumber;
    private readonly ulong _fixedMaximumFileExtent;
    private readonly FileExtentPolicy? _extentPolicy;

    public FilePageSource(IPositionedFile file, uint pageSize, ulong maximumPageNumber, ulong maximumFileExtent)
    {
        _file = file;
        _pageSize = pageSize;
        _maximumPageNumber = maximumPageNumber;
        _fixedMaximumFileExtent = maximumFileExtent;
    }

    public FilePageSource(IPositionedFile file, uint pageSize, ulong maximumPageNumber, FileExtentPolicy extentPolicy)
    {
        _file = file;
        _pageSize = pageSize;
        _maximumPageNumber = maximumPageNumber;
        _extentPolicy = extentPolicy ?? throw new ArgumentNullException(nameof(extentPolicy));
    }

    public FileIdentity Identity => _file.Identity;

    public ulong CurrentMaximumFileExtent => _extentPolicy?.CurrentMaxExtentBytes ?? _fixedMaximumFileExtent;

    public PageLoad Load(ImageId image, Memory<byte> frame, CancellationToken unwanted)
    {
        if (image.Page.FileIncarnation != _file.Incarnation)
        {
            return new PageLoad(false, $"Image of file incarnation {image.Page.FileIncarnation}, not {_file.Incarnation}.");
        }
        ulong maxExtent = CurrentMaximumFileExtent;
        PageRangeRefusal refusal = PageReads.TryPageRange(image.Page.PageNumber, _pageSize, _maximumPageNumber, maxExtent, ulong.MaxValue, out ByteRange range);
        if (refusal != PageRangeRefusal.None)
        {
            return new PageLoad(false, $"Page {image.Page.PageNumber}: {refusal}.");
        }
        ulong extent = _file.GetExtent();
        if (range.End > extent)
        {
            return new PageLoad(false, $"Page {image.Page.PageNumber} {range} is beyond the file extent {extent}.");
        }
        PageReadResult read = PageReads.ReadFullPage(_file, range, frame, cancellation: unwanted);
        return read.Outcome == PageReadOutcome.FullPage
            ? new PageLoad(true, null, read)
            : new PageLoad(false, $"Page {image.Page.PageNumber}: {read.Outcome} after {read.BytesReceived} bytes.", read);
    }

    public bool TryGetExtentPages(out ulong pageCount)
    {
        try
        {
            pageCount = _file.GetExtent() / _pageSize;
            return true;
        }
        catch (IOException)
        {
            pageCount = 0;
            return false;
        }
    }
}
